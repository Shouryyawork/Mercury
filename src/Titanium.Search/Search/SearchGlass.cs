using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Foldwell.Search;

internal static class SearchGlass
{
    internal static bool Apply(Window window, bool translucent)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        int noCorners = 1;
        int noBorder = unchecked((int)0xFFFFFFFE);
        DwmSetWindowAttribute(hwnd, 33, ref noCorners, sizeof(int));
        DwmSetWindowAttribute(hwnd, 34, ref noBorder, sizeof(int));
        var enabled = translucent && !SystemParameters.HighContrast &&
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "EnableTransparency", 1) is not 0;
        if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target) target.BackgroundColor = Colors.Transparent;
        return enabled;
    }

    internal static void Position(Window window, SearchPosition? saved, bool keepCurrent)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (!GetWindowRect(hwnd, out var current)) return;
        GetCursorPos(out var cursor);
        var point = keepCurrent ? new Point32 { X = current.Left, Y = current.Top } :
            saved is { } position ? new Point32 { X = position.X, Y = position.Y } : cursor;
        var monitor = MonitorFromPoint(point, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return;
        var work = info.Work;
        int width = current.Right - current.Left, height = current.Bottom - current.Top;
        // Reserve space for the result list where possible, so expansion stays anchored.
        var dpi = VisualTreeHelper.GetDpi(window);
        var extra = (int)(570 * dpi.DpiScaleY);
        var maxWidth = (work.Right - work.Left) / dpi.DpiScaleX;
        var maxHeight = (work.Bottom - work.Top) / dpi.DpiScaleY;
        if (window.MaxWidth != maxWidth) window.MaxWidth = maxWidth;
        if (window.MaxHeight != maxHeight) window.MaxHeight = maxHeight;
        width = Math.Min(width, work.Right - work.Left);
        var x = Math.Clamp(saved is null && !keepCurrent ? (work.Left + work.Right - width) / 2 : point.X,
            work.Left, Math.Max(work.Left, work.Right - width));
        var y = Math.Clamp(saved is null && !keepCurrent ? work.Top + (work.Bottom - work.Top) / 7 : point.Y,
            work.Top, Math.Max(work.Top, work.Bottom - (keepCurrent ? height : Math.Max(height, extra))));
        if (x != current.Left || y != current.Top) SetWindowPos(hwnd, 0, x, y, 0, 0, 0x0015);
    }

    internal static SearchPosition? ReadPosition(Window window) =>
        GetWindowRect(new WindowInteropHelper(window).Handle, out var rect) ? new(rect.Left, rect.Top) : null;

    internal static nint Foreground => GetForegroundWindow();
    internal static bool Focus(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return false;
        if (Foreground == hwnd || SetForegroundWindow(hwnd)) return true;
        var thread = GetCurrentThreadId();
        var foregroundThread = GetWindowThreadProcessId(Foreground, 0);
        if (foregroundThread == 0 || thread == foregroundThread || !AttachThreadInput(thread, foregroundThread, true))
            return false;
        try { return SetForegroundWindow(hwnd); }
        finally { AttachThreadInput(thread, foregroundThread, false); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect32 { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Point32 { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect32 Monitor, Work; public int Flags; }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect32 rect);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point32 point);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point32 point, int flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, nint process);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint thread, uint foregroundThread, bool attach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
