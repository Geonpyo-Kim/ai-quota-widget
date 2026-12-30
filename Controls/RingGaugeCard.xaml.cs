using System;
using System.Text;
using System.Windows;
using System.Windows.Media;
using AIUsageWidget.Models;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace AIUsageWidget.Controls;

public partial class RingGaugeCard : System.Windows.Controls.UserControl
{
    private ServiceUsage? _current;

    public event Action<string>? LoginRequested;

    public RingGaugeCard()
    {
        InitializeComponent();
    }

    public void Bind(ServiceUsage usage)
    {
        _current = usage;

        ServiceNameText.Text = usage.DisplayName;
        LoginButton.Visibility = usage.NeedsLogin ? Visibility.Visible : Visibility.Collapsed;

        var outerBrush = PickRingBrush(usage.Weekly.RemainingPercent, usage.OuterColorHex);
        var innerBrush = PickRingBrush(usage.FiveHour.RemainingPercent, usage.InnerColorHex);

        OuterArc.Stroke = outerBrush;
        InnerArc.Stroke = innerBrush;
        WeeklyDot.Fill = outerBrush;
        FiveHourDot.Fill = innerBrush;

        // Outer ring: Weekly remaining % (Ellipse 100x100 at 9,9 with StrokeThickness 9.5 -> center 59,59, radius 45.25)
        OuterArc.Data = BuildArcGeometry(59, 59, 45.25, usage.Weekly.RemainingPercent);
        // Inner ring: 5-Hour remaining % (Ellipse 74x74 at 22,22 with StrokeThickness 8.5 -> center 59,59, radius 32.75)
        InnerArc.Data = BuildArcGeometry(59, 59, 32.75, usage.FiveHour.RemainingPercent);

        if (usage.HeadlineRemainingPercent.HasValue)
        {
            var rounded = (int)Math.Round(usage.HeadlineRemainingPercent.Value);
            CenterPercentText.Text = $"{rounded}%";
            CenterPercentText.Foreground = PickHeadlineBrush(usage.HeadlineRemainingPercent.Value);
        }
        else
        {
            CenterPercentText.Text = "--";
            CenterPercentText.Foreground = FreezeBrush("#94A3B8");
        }

        CenterSubLabel.Text = usage.HeadlineLabel;

        WeeklyPercentText.Text = usage.Weekly.RemainingPercent.HasValue
            ? $"{(int)Math.Round(usage.Weekly.ClampedRemaining)}%"
            : "--";

        FiveHourPercentText.Text = usage.FiveHour.RemainingPercent.HasValue
            ? $"{(int)Math.Round(usage.FiveHour.ClampedRemaining)}%"
            : "--";

        WeeklyResetText.Text = FormatShortReset(usage.Weekly.ResetAt, isWeekly: true, usage.Weekly.RemainingPercent);
        FiveHourResetText.Text = FormatShortReset(usage.FiveHour.ResetAt, isWeekly: false, usage.FiveHour.RemainingPercent);

        CardBorder.ToolTip = BuildTooltipText(usage);
    }

    private void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current != null)
            LoginRequested?.Invoke(_current.Id);
    }

    private static Geometry? BuildArcGeometry(double cx, double cy, double radius, double? remainingPercent)
    {
        if (!remainingPercent.HasValue || remainingPercent.Value <= 0.01)
            return null;

        var clamped = Math.Clamp(remainingPercent.Value, 0.0, 100.0);
        // Clamp below 360° so 100% renders a clean closed full ring instead of a degenerate zero-length arc
        var sweepAngle = Math.Clamp(clamped * 3.6, 5.0, 359.85);

        const double startAngleDeg = -90.0;
        var endAngleDeg = startAngleDeg + sweepAngle;

        var startRad = startAngleDeg * Math.PI / 180.0;
        var endRad = endAngleDeg * Math.PI / 180.0;

        var startPoint = new Point(cx + radius * Math.Cos(startRad), cy + radius * Math.Sin(startRad));
        var endPoint = new Point(cx + radius * Math.Cos(endRad), cy + radius * Math.Sin(endRad));

        var figure = new PathFigure
        {
            StartPoint = startPoint,
            IsClosed = false,
            IsFilled = false
        };
        figure.Segments.Add(new ArcSegment
        {
            Point = endPoint,
            Size = new Size(radius, radius),
            IsLargeArc = sweepAngle > 180.0,
            SweepDirection = SweepDirection.Clockwise
        });

        var geo = new PathGeometry();
        geo.Figures.Add(figure);
        geo.Freeze();
        return geo;
    }

    private static Brush PickRingBrush(double? remainingPercent, string defaultHex)
    {
        if (remainingPercent.HasValue)
        {
            if (remainingPercent.Value <= 10.0) return FreezeBrush("#EF4444");
            if (remainingPercent.Value <= 20.0) return FreezeBrush("#F59E0B");
        }
        return FreezeBrush(defaultHex);
    }

    private static Brush PickHeadlineBrush(double remainingPercent)
    {
        if (remainingPercent <= 10.0) return FreezeBrush("#FCA5A5");
        if (remainingPercent <= 20.0) return FreezeBrush("#FDE68A");
        return FreezeBrush("#F8FAFC");
    }

    private static Brush FreezeBrush(string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static string FormatShortReset(DateTimeOffset? resetAt, bool isWeekly, double? remainingPercent)
    {
        if (!resetAt.HasValue)
        {
            if (remainingPercent.HasValue && remainingPercent.Value >= 99.95)
                return "여유";
            return "--";
        }

        var local = resetAt.Value.ToLocalTime();
        var now = DateTimeOffset.Now;
        var diff = local - now;

        if (diff.TotalSeconds <= 30)
            return "곧 리셋";

        if (!isWeekly)
        {
            if (local.Date == now.Date)
                return $"오늘 {local:HH:mm}";
            if (local.Date == now.Date.AddDays(1))
                return $"내일 {local:HH:mm}";
            return $"{local:MM'/'dd HH:mm}";
        }

        return $"{local:MM'/'dd HH:mm}";
    }

    private static string BuildTooltipText(ServiceUsage u)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{u.DisplayName} ({u.Subtitle})");
        sb.AppendLine($"• 주간(바깥 링): {FormatWindowDetail(u.Weekly)}");
        sb.AppendLine($"• 5시간(안쪽 링): {FormatWindowDetail(u.FiveHour)}");
        if (!string.IsNullOrWhiteSpace(u.StatusNote))
            sb.AppendLine($"• 상태: {u.StatusNote}");
        if (u.UpdatedAt.HasValue)
            sb.Append($"• 마지막 확인: {u.UpdatedAt.Value.ToLocalTime():HH:mm:ss}");
        return sb.ToString().TrimEnd();
    }

    private static string FormatWindowDetail(QuotaWindow w)
    {
        var pctStr = w.RemainingPercent.HasValue
            ? $"{w.ClampedRemaining:0.0}% 남음 ({100.0 - w.ClampedRemaining:0.0}% 사용)"
            : "정보 없음";
        if (!w.ResetAt.HasValue)
            return pctStr;

        var local = w.ResetAt.Value.ToLocalTime();
        var diff = local - DateTimeOffset.Now;
        var remain = diff.TotalMinutes < 1
            ? "곧 리셋"
            : diff.TotalDays >= 1
                ? $"{(int)diff.TotalDays}일 {diff.Hours}시간 후"
                : diff.TotalHours >= 1
                    ? $"{(int)diff.TotalHours}시간 {diff.Minutes}분 후"
                    : $"{diff.Minutes}분 후";

        return $"{pctStr} · 리셋 {local:yyyy-MM-dd HH:mm} ({remain})";
    }
}
