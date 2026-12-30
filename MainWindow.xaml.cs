using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AIUsageWidget.Controls;
using AIUsageWidget.Models;
using AIUsageWidget.Services;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace AIUsageWidget;

public partial class MainWindow : Window
{
    private const double LowQuotaAlertThreshold = 15.0;
    private const double CardSlotWidth = 208.0;
    private const double ShellHorizontalPadding = 36.0;

    private readonly UsageFetcher _fetcher = new();
    private readonly WidgetConfig _config;
    private readonly DispatcherTimer _scheduledRefreshTimer;
    private readonly DispatcherTimer _postResetTimer;
    private readonly DispatcherTimer _clockTimer;
    private readonly Dictionary<string, RingGaugeCard> _cards = new();
    private readonly Dictionary<string, ServiceUsage> _latestById = new();
    private readonly List<string> _orderedServiceIds = new();
    private readonly HashSet<string> _notifiedLowKeys = new();
    private readonly HashSet<string> _triggeredResetKeys = new();
    private readonly string? _previewOutputPath;

    private Forms.NotifyIcon? _trayIcon;
    private IntPtr _trayIconHandle = IntPtr.Zero;
    private CancellationTokenSource? _fetchCts;
    private DateTimeOffset _nextRefreshAt;
    private DateTimeOffset _lastPeekEndedAt = DateTimeOffset.MinValue;
    private string? _pendingResetKey;
    private bool _isRefreshing;
    private bool _hasCompletedInitialFetch;
    private bool _isPeeking;
    private bool _isContextMenuOpen;
    private bool _hotkeyRegistered;

    public MainWindow(string? previewOutputPath = null)
    {
        _previewOutputPath = previewOutputPath;
        InitializeComponent();

        _config = ConfigStore.Load();
        _config.HiddenServiceIds ??= new HashSet<string>();

        var defaults = _fetcher.GetAllPlaceholders();
        foreach (var svc in defaults)
        {
            _orderedServiceIds.Add(svc.Id);
            _latestById[svc.Id] = svc;
        }

        foreach (var cached in _config.CachedServices)
        {
            if (_latestById.TryGetValue(cached.Id, out var def))
            {
                cached.ProviderId = def.ProviderId;
                cached.DisplayName = def.DisplayName;
                cached.Subtitle = def.Subtitle;
                cached.OuterColorHex = def.OuterColorHex;
                cached.InnerColorHex = def.InnerColorHex;
                _latestById[cached.Id] = cached;
            }
        }

        RebuildCardRow();
        RenderAllCards();

        // 1) Clock-aligned auto-refresh timer (:00 and :30 of every hour)
        _scheduledRefreshTimer = new DispatcherTimer();
        _scheduledRefreshTimer.Tick += async (_, _) =>
        {
            ScheduleNextHalfHourRefresh();
            await RefreshAsync();
        };

        // 2) Automatic single post-reset refresh (~75s after any bucket's ResetAt)
        _postResetTimer = new DispatcherTimer();
        _postResetTimer.Tick += async (_, _) =>
        {
            _postResetTimer.Stop();
            if (!string.IsNullOrEmpty(_pendingResetKey))
                _triggeredResetKeys.Add(_pendingResetKey);
            _pendingResetKey = null;
            await RefreshAsync();
        };

        // 3) 1-minute lightweight timer for reset countdowns & safety checks
        _clockTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(1)
        };
        _clockTimer.Tick += (_, _) =>
        {
            RenderAllCards();
            UpdateHeaderStatus();
            if (_config.SnapTopRight)
                SnapToPrimaryTopRight();
            ScheduleNextPostResetRefresh();
        };

        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && _config.PinToDesktop)
            {
                WindowState = WindowState.Normal;
                ApplyPinMode();
            }
        };

        Deactivated += (_, _) =>
        {
            if (_isPeeking && !_isContextMenuOpen && !_config.AlwaysOnTop)
                EndPeek();
        };

        if (_previewOutputPath == null)
        {
            SetupTrayIcon();
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }
    }

    private List<string> GetVisibleServiceIds()
    {
        var activeProviderIds = _fetcher.GetActiveProviders(_config.AutoDetectProviders)
            .Select(p => p.ProviderId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var visible = _orderedServiceIds
            .Where(id =>
                _latestById.TryGetValue(id, out var svc) &&
                activeProviderIds.Contains(svc.ProviderId) &&
                !_config.HiddenServiceIds.Contains(id))
            .ToList();

        // Ensure at least one card is always visible
        if (visible.Count == 0 && _orderedServiceIds.Count > 0)
            visible.Add(_orderedServiceIds[0]);

        return visible;
    }

    private void RebuildCardRow()
    {
        var visibleIds = GetVisibleServiceIds();
        CardsRow.Children.Clear();
        _cards.Clear();
        CardsRow.Columns = Math.Max(1, visibleIds.Count);

        foreach (var id in visibleIds)
        {
            var card = new RingGaugeCard();
            card.LoginRequested += OnCardLoginRequested;
            _cards[id] = card;
            CardsRow.Children.Add(card);
        }

        // Dynamic single-row width tailored to the number of visible cards
        Width = Math.Max(460.0, visibleIds.Count * CardSlotWidth + ShellHorizontalPadding);
        if (IsLoaded && _config.SnapTopRight)
            SnapToPrimaryTopRight();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_previewOutputPath != null)
        {
            RenderPreviewAndExit(_previewOutputPath);
            return;
        }

        ApplyWindowPosition();

        DesktopHelper.HideFromAltTab(this);
        DesktopHelper.AttachWindowHooks(
            this,
            shouldStayAtBottom: () => _config.PinToDesktop && !_isPeeking,
            onPeekHotkey: TogglePeek);
        _hotkeyRegistered = DesktopHelper.RegisterPeekHotKey(this);
        ApplyPinMode();

        ScheduleNextHalfHourRefresh();
        _clockTimer.Start();

        await RefreshAsync();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            if (_config.SnapTopRight)
                SnapToPrimaryTopRight();
            ApplyPinMode();
        });
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;

        Dispatcher.InvokeAsync(async () =>
        {
            if (_config.SnapTopRight)
                SnapToPrimaryTopRight();
            ApplyPinMode();
            ScheduleNextHalfHourRefresh();

            LastUpdatedText.Text = "절전 복귀 · 연결 대기...";
            await Task.Delay(TimeSpan.FromSeconds(5));
            await RefreshAsync();
        });
    }

    private void ApplyWindowPosition()
    {
        if (_config.SnapTopRight)
        {
            SnapToPrimaryTopRight();
            return;
        }

        var workArea = SystemParameters.WorkArea;
        if (_config.Left.HasValue && _config.Top.HasValue &&
            _config.Left.Value > workArea.Left - Width + 80 && _config.Left.Value < workArea.Right - 80 &&
            _config.Top.Value > workArea.Top - 40 && _config.Top.Value < workArea.Bottom - 60)
        {
            Left = _config.Left.Value;
            Top = _config.Top.Value;
        }
        else
        {
            SnapToPrimaryTopRight();
        }
    }

    private void SnapToPrimaryTopRight()
    {
        var workArea = SystemParameters.WorkArea;
        var w = Width > 0 ? Width : ActualWidth;
        Left = workArea.Right - w + 6;
        Top = workArea.Top - 6;
    }

    private void ScheduleNextHalfHourRefresh()
    {
        _scheduledRefreshTimer.Stop();

        var now = DateTimeOffset.Now;
        var baseHour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, now.Offset);
        var nextBoundary = now.Minute < 30
            ? baseHour.AddMinutes(30)
            : baseHour.AddHours(1);

        if ((nextBoundary - now).TotalSeconds <= 2)
            nextBoundary = nextBoundary.AddMinutes(30);

        _nextRefreshAt = nextBoundary;
        var delay = nextBoundary.AddSeconds(2) - now;
        if (delay < TimeSpan.FromSeconds(5))
            delay = TimeSpan.FromSeconds(5);

        _scheduledRefreshTimer.Interval = delay;
        _scheduledRefreshTimer.Start();
        UpdateHeaderStatus();
    }

    private void ScheduleNextPostResetRefresh()
    {
        var now = DateTimeOffset.Now;
        DateTimeOffset? earliestTarget = null;
        string? earliestKey = null;

        foreach (var id in _cards.Keys)
        {
            if (!_latestById.TryGetValue(id, out var svc)) continue;
            ConsiderReset(svc.Id, "weekly", svc.Weekly.ResetAt);
            ConsiderReset(svc.Id, "5h", svc.FiveHour.ResetAt);
        }

        void ConsiderReset(string svcId, string winName, DateTimeOffset? resetAt)
        {
            if (!resetAt.HasValue) return;
            var key = $"{svcId}:{winName}:{resetAt.Value.ToUnixTimeSeconds()}";
            if (_triggeredResetKeys.Contains(key)) return;

            var fireAt = resetAt.Value.AddSeconds(75);
            if (fireAt < now.AddMinutes(-10)) return;
            if (fireAt < now.AddSeconds(5))
                fireAt = now.AddSeconds(5);

            if (!earliestTarget.HasValue || fireAt < earliestTarget.Value)
            {
                earliestTarget = fireAt;
                earliestKey = key;
            }
        }

        if (!earliestTarget.HasValue || string.IsNullOrEmpty(earliestKey))
        {
            _postResetTimer.Stop();
            _pendingResetKey = null;
            return;
        }

        if (_pendingResetKey == earliestKey && _postResetTimer.IsEnabled)
            return;

        _postResetTimer.Stop();
        _pendingResetKey = earliestKey;
        var delay = earliestTarget.Value - now;
        if (delay < TimeSpan.FromSeconds(5))
            delay = TimeSpan.FromSeconds(5);
        if (delay <= TimeSpan.FromHours(12))
        {
            _postResetTimer.Interval = delay;
            _postResetTimer.Start();
        }
    }

    private void ApplyPinMode()
    {
        if (_config.AlwaysOnTop)
        {
            _isPeeking = false;
            DesktopHelper.SetDesktopOwner(this, attachToDesktop: false);
            Topmost = true;
            UpdateShellBorder(isPeek: false);
            PinBtn.Content = "📍";
            PinBtn.ToolTip = "현재: 항상 위 (클릭하면 바탕화면 고정으로 전환)";
        }
        else if (_isPeeking)
        {
            DesktopHelper.SetDesktopOwner(this, attachToDesktop: false);
            Topmost = true;
            UpdateShellBorder(isPeek: true);
            PinBtn.Content = "↓";
            PinBtn.ToolTip = "잠깐 위로 띄움 · 클릭 / ESC / Ctrl+Alt+U / 바깥 클릭으로 뒤로 보내기";
        }
        else
        {
            Topmost = false;
            DesktopHelper.SetDesktopOwner(this, attachToDesktop: _config.PinToDesktop);
            if (_config.PinToDesktop)
                DesktopHelper.SendToDesktopBottom(this);
            UpdateShellBorder(isPeek: false);
            PinBtn.Content = "📌";
            PinBtn.ToolTip = "현재: 바탕화면 고정 (Ctrl+Alt+U 또는 트레이 클릭으로 잠깐 위로 띄우기)";
        }
    }

    private void UpdateShellBorder(bool isPeek)
    {
        var hex = isPeek ? "#8838BDF8" : "#2CFFFFFF";
        var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        var brush = new System.Windows.Media.SolidColorBrush(color);
        brush.Freeze();
        OuterShellBorder.BorderBrush = brush;
    }

    private void TogglePeek()
    {
        if (_config.AlwaysOnTop)
        {
            if (IsVisible) Hide();
            else { Show(); ApplyPinMode(); }
            return;
        }

        if (_isPeeking && IsVisible)
        {
            EndPeek();
            return;
        }

        StartPeek();
    }

    private void StartPeek()
    {
        _isPeeking = true;
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        if (_config.SnapTopRight)
            SnapToPrimaryTopRight();
        ApplyPinMode();
        Activate();
        DesktopHelper.BringToForeground(this);
    }

    private void EndPeek()
    {
        if (!_isPeeking) return;
        _isPeeking = false;
        _lastPeekEndedAt = DateTimeOffset.UtcNow;
        ApplyPinMode();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isPeeking)
        {
            EndPeek();
            e.Handled = true;
        }
    }

    private async Task RefreshAsync()
    {
        if (_isRefreshing) return;
        _isRefreshing = true;
        RefreshBtn.IsEnabled = false;
        LastUpdatedText.Text = "한도 확인 중...";

        try
        {
            _fetchCts?.Cancel();
            _fetchCts = new CancellationTokenSource();

            var prevSnapshot = _latestById.ToDictionary(
                kv => kv.Key,
                kv => (
                    connected: kv.Value.IsConnected,
                    weeklyRem: kv.Value.Weekly.RemainingPercent,
                    weeklyReset: kv.Value.Weekly.ResetAt,
                    fiveRem: kv.Value.FiveHour.RemainingPercent,
                    fiveReset: kv.Value.FiveHour.ResetAt
                ));

            var results = await _fetcher.FetchActiveAsync(_config.AutoDetectProviders, _fetchCts.Token);
            foreach (var fresh in results)
            {
                if (!fresh.IsConnected && !fresh.NeedsLogin &&
                    _latestById.TryGetValue(fresh.Id, out var prev) && prev.IsConnected)
                {
                    prev.StatusNote = fresh.StatusNote;
                    continue;
                }
                _latestById[fresh.Id] = fresh;

                if (_hasCompletedInitialFetch && _config.EnableNotifications && fresh.IsConnected &&
                    prevSnapshot.TryGetValue(fresh.Id, out var old) && old.connected)
                {
                    CheckNotificationsForWindow(fresh.Id, fresh.DisplayName, "주간", old.weeklyRem, old.weeklyReset, fresh.Weekly);
                    CheckNotificationsForWindow(fresh.Id, fresh.DisplayName, "5시간", old.fiveRem, old.fiveReset, fresh.FiveHour);
                }
            }

            _hasCompletedInitialFetch = true;
            _config.LastRefreshUtc = DateTimeOffset.UtcNow;
            _config.CachedServices = _latestById.Values.ToList();
            ConfigStore.Save(_config);

            RebuildCardRow();
            RenderAllCards();
            UpdateHeaderStatus();
            ScheduleNextPostResetRefresh();
        }
        catch
        {
            LastUpdatedText.Text = $"일부 확인 실패 · 다음 {_nextRefreshAt:HH:mm}";
        }
        finally
        {
            _isRefreshing = false;
            RefreshBtn.IsEnabled = true;
        }
    }

    private void CheckNotificationsForWindow(
        string svcId, string displayName, string windowLabel,
        double? prevRem, DateTimeOffset? prevReset, QuotaWindow current)
    {
        if (!current.RemainingPercent.HasValue) return;
        var curr = current.ClampedRemaining;

        var resetKey = current.ResetAt?.ToUnixTimeSeconds().ToString() ?? "none";
        var lowKey = $"{svcId}:{windowLabel}:{resetKey}";
        if (curr <= LowQuotaAlertThreshold && (!prevRem.HasValue || prevRem.Value > LowQuotaAlertThreshold))
        {
            if (_notifiedLowKeys.Add(lowKey))
            {
                var resetHint = current.ResetAt.HasValue
                    ? $" (리셋 {current.ResetAt.Value.ToLocalTime():HH:mm})"
                    : "";
                ShowTrayToast(
                    $"{displayName} 한도 부족",
                    $"{windowLabel} 남은 한도가 {(int)Math.Round(curr)}%입니다.{resetHint}",
                    Forms.ToolTipIcon.Warning);
            }
        }

        if (prevRem.HasValue && prevRem.Value < 90.0 && curr >= 98.0)
        {
            var resetRolled = !prevReset.HasValue || !current.ResetAt.HasValue || current.ResetAt != prevReset;
            if (resetRolled)
            {
                ShowTrayToast(
                    $"{displayName} 한도 리셋 완료",
                    $"{windowLabel} 한도가 {(int)Math.Round(curr)}%로 복구되었습니다.",
                    Forms.ToolTipIcon.Info);
            }
        }
    }

    private void ShowTrayToast(string title, string message, Forms.ToolTipIcon icon)
    {
        try
        {
            _trayIcon?.ShowBalloonTip(5000, title, message, icon);
        }
        catch
        {
            // Ignore balloon tip errors
        }
    }

    private void RenderAllCards()
    {
        foreach (var (id, card) in _cards)
        {
            if (_latestById.TryGetValue(id, out var usage))
                card.Bind(usage);
        }
    }

    private void UpdateHeaderStatus()
    {
        var updatedStr = _config.LastRefreshUtc.HasValue
            ? _config.LastRefreshUtc.Value.ToLocalTime().ToString("HH:mm")
            : "--:--";

        var nextStr = _nextRefreshAt != default
            ? _nextRefreshAt.ToLocalTime().ToString("HH:mm")
            : "--:--";

        LastUpdatedText.Text = $"{updatedStr} 갱신 · 다음 {nextStr}";
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        if (_config.SnapTopRight) return;

        DragMove();
        _config.Left = Left;
        _config.Top = Top;
        ConfigStore.Save(_config);
    }

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    private void PinBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isPeeking)
        {
            EndPeek();
            return;
        }

        _config.AlwaysOnTop = !_config.AlwaysOnTop;
        _config.PinToDesktop = !_config.AlwaysOnTop;
        ConfigStore.Save(_config);
        ApplyPinMode();
    }

    private void HideBtn_Click(object sender, RoutedEventArgs e)
    {
        _isPeeking = false;
        Hide();
    }

    private void MenuBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        _isContextMenuOpen = true;
        menu.Closed += (_, _) => _isContextMenuOpen = false;

        var peekItem = new MenuItem
        {
            Header = _isPeeking ? "↓  바탕화면 뒤로 보내기 (Ctrl+Alt+U)" : "↑  잠깐 위로 띄우기 (Ctrl+Alt+U)"
        };
        peekItem.Click += (_, _) => TogglePeek();
        menu.Items.Add(peekItem);

        var refreshItem = new MenuItem { Header = "↻  지금 새로고침" };
        refreshItem.Click += async (_, _) => await RefreshAsync();
        menu.Items.Add(refreshItem);
        menu.Items.Add(new Separator());

        // Dynamic provider login actions
        foreach (var provider in _fetcher.Providers)
        {
            var loginItem = new MenuItem { Header = $"🔑  {provider.DisplayName} 로그인" };
            var providerId = provider.ProviderId;
            loginItem.Click += (_, _) => OnCardLoginRequested(providerId);
            menu.Items.Add(loginItem);
        }

        // Dynamic card visibility submenu
        var servicesMenu = new MenuItem { Header = "👁  표시할 카드 선택" };
        var autoDetectItem = new MenuItem
        {
            Header = "설치된 AI 자동 감지",
            IsCheckable = true,
            IsChecked = _config.AutoDetectProviders
        };
        autoDetectItem.Click += async (_, _) =>
        {
            _config.AutoDetectProviders = autoDetectItem.IsChecked;
            ConfigStore.Save(_config);
            RebuildCardRow();
            RenderAllCards();
            await RefreshAsync();
        };
        servicesMenu.Items.Add(autoDetectItem);
        servicesMenu.Items.Add(new Separator());

        foreach (var id in _orderedServiceIds)
        {
            if (!_latestById.TryGetValue(id, out var svc)) continue;
            var svcItem = new MenuItem
            {
                Header = svc.DisplayName,
                IsCheckable = true,
                IsChecked = !_config.HiddenServiceIds.Contains(id)
            };
            var capturedId = id;
            svcItem.Click += (_, _) =>
            {
                if (svcItem.IsChecked)
                    _config.HiddenServiceIds.Remove(capturedId);
                else
                    _config.HiddenServiceIds.Add(capturedId);
                ConfigStore.Save(_config);
                RebuildCardRow();
                RenderAllCards();
            };
            servicesMenu.Items.Add(svcItem);
        }
        menu.Items.Add(servicesMenu);

        menu.Items.Add(new Separator());

        var notifyItem = new MenuItem
        {
            Header = "한도 부족(15% 이하) · 리셋 완료 알림",
            IsCheckable = true,
            IsChecked = _config.EnableNotifications
        };
        notifyItem.Click += (_, _) =>
        {
            _config.EnableNotifications = notifyItem.IsChecked;
            ConfigStore.Save(_config);
        };
        menu.Items.Add(notifyItem);

        var snapItem = new MenuItem
        {
            Header = "주 화면 오른쪽 위 끝 고정",
            IsCheckable = true,
            IsChecked = _config.SnapTopRight
        };
        snapItem.Click += (_, _) =>
        {
            _config.SnapTopRight = snapItem.IsChecked;
            ConfigStore.Save(_config);
            if (_config.SnapTopRight)
                SnapToPrimaryTopRight();
        };
        menu.Items.Add(snapItem);

        var autoStartItem = new MenuItem
        {
            Header = "Windows 시작 시 자동 실행",
            IsCheckable = true,
            IsChecked = DesktopHelper.IsAutoStartEnabled()
        };
        autoStartItem.Click += (_, _) => DesktopHelper.SetAutoStart(autoStartItem.IsChecked);
        menu.Items.Add(autoStartItem);

        var pinItem = new MenuItem
        {
            Header = "항상 다른 창 위에 표시",
            IsCheckable = true,
            IsChecked = _config.AlwaysOnTop
        };
        pinItem.Click += (_, _) =>
        {
            _config.AlwaysOnTop = pinItem.IsChecked;
            _config.PinToDesktop = !pinItem.IsChecked;
            ConfigStore.Save(_config);
            ApplyPinMode();
        };
        menu.Items.Add(pinItem);

        menu.Items.Add(new Separator());

        var exitItem = new MenuItem { Header = "✕  위젯 종료" };
        exitItem.Click += (_, _) => ExitApplication();
        menu.Items.Add(exitItem);

        menu.PlacementTarget = MenuBtn;
        menu.IsOpen = true;
    }

    private async void OnCardLoginRequested(string serviceOrProviderId)
    {
        var provider = _fetcher.FindProviderForService(serviceOrProviderId);
        if (provider == null) return;

        if (!provider.TryLaunchLogin(out var loginTask, out var errorMessage))
        {
            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                System.Windows.MessageBox.Show(
                    errorMessage, "AI Quota Widget", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return;
        }

        await loginTask;
        await RefreshAsync();
    }

    private void SetupTrayIcon()
    {
        var (icon, hIcon) = CreateRingTrayIcon();
        _trayIconHandle = hIcon;

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = icon,
            Text = "AI Quota Widget (클릭 / Ctrl+Alt+U: 잠깐 위로 띄우기)",
            Visible = true
        };

        var trayMenu = new Forms.ContextMenuStrip();
        trayMenu.Items.Add("잠깐 위로 띄우기 / 뒤로 보내기 (Ctrl+Alt+U)", null, (_, _) => Dispatcher.Invoke(TogglePeek));
        trayMenu.Items.Add("위젯 표시 / 숨기기", null, (_, _) => Dispatcher.Invoke(ToggleVisibility));
        trayMenu.Items.Add("지금 새로고침", null, async (_, _) => await Dispatcher.InvokeAsync(RefreshAsync));
        trayMenu.Items.Add("우측 상단으로 정렬", null, (_, _) => Dispatcher.Invoke(() =>
        {
            _config.SnapTopRight = true;
            ConfigStore.Save(_config);
            SnapToPrimaryTopRight();
            Show();
        }));
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        var trayNotify = new Forms.ToolStripMenuItem("한도 부족 · 리셋 알림")
        {
            Checked = _config.EnableNotifications,
            CheckOnClick = true
        };
        trayNotify.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            _config.EnableNotifications = trayNotify.Checked;
            ConfigStore.Save(_config);
        });
        trayMenu.Items.Add(trayNotify);
        trayMenu.Items.Add("바탕화면 고정 모드", null, (_, _) => Dispatcher.Invoke(() =>
        {
            _config.AlwaysOnTop = false;
            _config.PinToDesktop = true;
            ConfigStore.Save(_config);
            ApplyPinMode();
            Show();
        }));
        trayMenu.Items.Add("항상 위 모드", null, (_, _) => Dispatcher.Invoke(() =>
        {
            _config.AlwaysOnTop = true;
            _config.PinToDesktop = false;
            ConfigStore.Save(_config);
            ApplyPinMode();
            Show();
        }));
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        trayMenu.Items.Add("종료", null, (_, _) => Dispatcher.Invoke(ExitApplication));

        _trayIcon.ContextMenuStrip = trayMenu;
        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button != Forms.MouseButtons.Left) return;
            Dispatcher.Invoke(() =>
            {
                if ((DateTimeOffset.UtcNow - _lastPeekEndedAt).TotalMilliseconds < 350)
                    return;
                TogglePeek();
            });
        };
    }

    private void ToggleVisibility()
    {
        if (IsVisible)
            Hide();
        else
        {
            Show();
            WindowState = WindowState.Normal;
            if (_config.SnapTopRight)
                SnapToPrimaryTopRight();
            ApplyPinMode();
        }
    }

    private void RenderPreviewAndExit(string outputPath)
    {
        var now = DateTimeOffset.Now;
        var sample = _fetcher.GetAllPlaceholders();
        sample[0].Weekly.RemainingPercent = 91.4;
        sample[0].Weekly.ResetAt = now.AddDays(3).AddHours(6);
        sample[0].FiveHour.RemainingPercent = 79.5;
        sample[0].FiveHour.ResetAt = now.AddMinutes(42);
        sample[0].IsConnected = true;

        sample[1].Weekly.RemainingPercent = 100.0;
        sample[1].FiveHour.RemainingPercent = 100.0;
        sample[1].IsConnected = true;

        sample[2].Weekly.RemainingPercent = 88.0;
        sample[2].Weekly.ResetAt = now.AddDays(1).AddHours(14);
        sample[2].FiveHour.RemainingPercent = 64.0;
        sample[2].FiveHour.ResetAt = now.AddHours(2).AddMinutes(15);
        sample[2].IsConnected = true;

        sample[3].Weekly.RemainingPercent = 90.0;
        sample[3].Weekly.ResetAt = now.AddDays(5);
        sample[3].FiveHour.RemainingPercent = 88.0;
        sample[3].FiveHour.ResetAt = now.AddHours(3).AddMinutes(50);
        sample[3].IsConnected = true;

        _config.AutoDetectProviders = false;
        _config.HiddenServiceIds.Clear();
        foreach (var s in sample)
            _latestById[s.Id] = s;

        _config.LastRefreshUtc = DateTimeOffset.UtcNow;
        var baseHour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, now.Offset);
        _nextRefreshAt = now.Minute < 30 ? baseHour.AddMinutes(30) : baseHour.AddHours(1);

        RebuildCardRow();
        RenderAllCards();
        UpdateHeaderStatus();
        UpdateLayout();

        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            var dir = System.IO.Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);

            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)Math.Ceiling(ActualWidth * 1.5),
                (int)Math.Ceiling(ActualHeight * 1.5),
                144, 144,
                System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(this);

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var fs = System.IO.File.Create(outputPath);
            encoder.Save(fs);
            System.Windows.Application.Current.Shutdown();
        });
    }

    private void CleanupResources()
    {
        if (_hotkeyRegistered)
        {
            DesktopHelper.UnregisterPeekHotKey(this);
            _hotkeyRegistered = false;
        }
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        if (_trayIconHandle != IntPtr.Zero)
        {
            DesktopHelper.DestroyIcon(_trayIconHandle);
            _trayIconHandle = IntPtr.Zero;
        }
    }

    private void ExitApplication()
    {
        CleanupResources();
        System.Windows.Application.Current.Shutdown();
    }

    protected override void OnClosed(EventArgs e)
    {
        CleanupResources();
        base.OnClosed(e);
    }

    private static (System.Drawing.Icon icon, IntPtr handle) CreateRingTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(System.Drawing.Color.Transparent);

        using var bg = new SolidBrush(System.Drawing.Color.FromArgb(245, 17, 22, 34));
        g.FillEllipse(bg, 1, 1, 30, 30);

        using var outerPen = new Pen(System.Drawing.Color.FromArgb(78, 154, 241), 3.2f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        g.DrawArc(outerPen, 5, 5, 22, 22, -90, 270);

        using var innerPen = new Pen(System.Drawing.Color.FromArgb(248, 250, 252), 2.8f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        g.DrawArc(innerPen, 10, 10, 12, 12, -90, 210);

        var hIcon = bmp.GetHicon();
        return (System.Drawing.Icon.FromHandle(hIcon), hIcon);
    }
}
