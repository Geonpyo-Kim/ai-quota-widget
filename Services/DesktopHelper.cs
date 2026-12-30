using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AIUsageWidget.Services;

public static class DesktopHelper
{
    private const int GWL_EXSTYLE = -20;
    private const int GWLP_HWNDPARENT = -8;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    public const int WM_HOTKEY = 0x0312;
    public const int HotkeyIdPeek = 0xA101;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_U = 0x55;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_BOTTOM = new(1);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public static bool RegisterPeekHotKey(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;
        return RegisterHotKey(hwnd, HotkeyIdPeek, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_U);
    }

    public static void UnregisterPeekHotKey(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        UnregisterHotKey(hwnd, HotkeyIdPeek);
    }

    public static void BringToForeground(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        SetForegroundWindow(hwnd);
    }

    public static void HideFromAltTab(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW);
    }

    public static void SendToDesktopBottom(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>
    /// Attaches or detaches the desktop shell window (Progman / WorkerW hosting SHELLDLL_DefView)
    /// as the Win32 owner so the widget survives Win+D (Show Desktop) while keeping AllowsTransparency intact.
    /// </summary>
    public static void SetDesktopOwner(Window window, bool attachToDesktop)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        var owner = attachToDesktop ? FindDesktopShellHost() : IntPtr.Zero;
        if (IntPtr.Size == 8)
            SetWindowLongPtr64(hwnd, GWLP_HWNDPARENT, owner);
        else
            SetWindowLong(hwnd, GWLP_HWNDPARENT, owner.ToInt32());
    }

    private static IntPtr FindDesktopShellHost()
    {
        var progman = FindWindow("Progman", null);
        if (progman != IntPtr.Zero && FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            return progman;

        IntPtr found = IntPtr.Zero;
        EnumWindows((topHandle, _) =>
        {
            var shellView = FindWindowEx(topHandle, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (shellView != IntPtr.Zero)
            {
                found = topHandle;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return found != IntPtr.Zero ? found : progman;
    }

    public static void AttachWindowHooks(Window window, Func<bool> shouldStayAtBottom, Action onPeekHotkey)
    {
        var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        if (source == null) return;

        source.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyIdPeek)
            {
                onPeekHotkey();
                handled = true;
                return IntPtr.Zero;
            }

            if (msg == WM_WINDOWPOSCHANGING && shouldStayAtBottom() && !window.Topmost)
            {
                var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                pos.hwndInsertAfter = HWND_BOTTOM;
                Marshal.StructureToPtr(pos, lParam, false);
            }
            return IntPtr.Zero;
        });
    }

    public static string StartupShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "AIUsageWidget.lnk");

    public static bool IsAutoStartEnabled() => File.Exists(StartupShortcutPath);

    public static void SetAutoStart(bool enable)
    {
        try
        {
            if (!enable)
            {
                if (File.Exists(StartupShortcutPath)) File.Delete(StartupShortcutPath);
                return;
            }

            var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(exePath)) return;
            CreateShortcut(StartupShortcutPath, exePath, Path.GetDirectoryName(exePath) ?? "");
        }
        catch
        {
            // Ignore shortcut errors
        }
    }

    public static void CreateShortcut(string shortcutPath, string targetPath, string workingDir)
    {
        var script =
            $"$ws = New-Object -ComObject WScript.Shell; " +
            $"$s = $ws.CreateShortcut('{shortcutPath.Replace("'", "''")}'); " +
            $"$s.TargetPath = '{targetPath.Replace("'", "''")}'; " +
            $"$s.WorkingDirectory = '{workingDir.Replace("'", "''")}'; " +
            $"$s.Save()";

        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -WindowStyle Hidden -Command \"{script}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        proc?.WaitForExit(5000);
    }

    public static Task LaunchLoginTerminalAsync(string title, string command)
    {
        var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -Command \"$Host.UI.RawUI.WindowTitle='{title}'; {command}; Write-Host ''; Write-Host '창을 닫아도 됩니다. (3초 후 자동 닫힘)' -ForegroundColor Green; Start-Sleep -Seconds 3\"",
            UseShellExecute = true
        });
        return proc != null ? proc.WaitForExitAsync() : Task.CompletedTask;
    }
}
