using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Foldwell.Views;

internal sealed class ScreenTarget
{
    private readonly nint hwnd;
    private readonly uint pid;
    private readonly AutomationElement? element;
    internal string Title { get; }
    internal string Control { get; }
    internal string SelectedText { get; }
    internal Point Cursor { get; }
    internal Rect Bounds { get; }
    internal bool CanInvoke { get; }

    private ScreenTarget(nint hwnd, uint pid, AutomationElement? element, string title, string control,
        string selectedText, Point cursor, Rect bounds, bool canInvoke)
    {
        this.hwnd = hwnd;
        this.pid = pid;
        this.element = element;
        Title = title;
        Control = control;
        SelectedText = selectedText;
        Cursor = cursor;
        Bounds = bounds;
        CanInvoke = canInvoke;
    }

    internal static ScreenTarget Inspect()
    {
        var hwnd = GetForegroundWindow();
        GetWindowThreadProcessId(hwnd, out var pid);
        if (hwnd == 0 || pid == 0 || pid == Environment.ProcessId || !GetCursorPos(out var point))
            throw new IOException("Switch to the app you want Mercury to inspect.");
        var cursor = new Point(point.X, point.Y);
        var window = AutomationElement.FromHandle(hwnd);
        var title = window.Current.Name;
        var windowBounds = WindowBounds(hwnd);
        var pointed = AutomationElement.FromPoint(cursor);
        if (!windowBounds.Contains(cursor) || !Belongs(pointed, hwnd, pid)) pointed = null;
        var button = pointed;
        for (var i = 0; button is not null && i < 6; i++)
        {
            if (button.Current.ControlType == ControlType.Button) break;
            button = TreeWalker.ControlViewWalker.GetParent(button);
        }
        if (!Belongs(button, hwnd, pid) || button!.Current.ControlType != ControlType.Button) button = null;
        var target = button ?? pointed;
        var control = target is null ? "No accessible control at the pointer." :
            $"{target.Current.ControlType.LocalizedControlType} · {(target.Current.IsPassword ? "(protected)" : target.Current.Name)}";
        var bounds = target?.Current.BoundingRectangle ?? Rect.Empty;
        bounds.Intersect(windowBounds);
        var selectedText = "";
        var focus = AutomationElement.FocusedElement;
        if (Belongs(focus, hwnd, pid) && !focus!.Current.IsPassword && focus.TryGetCurrentPattern(TextPattern.Pattern, out var pattern))
            selectedText = string.Join("\n", ((TextPattern)pattern).GetSelection().Take(4).Select(range => range.GetText(1000))).Trim();
        var canInvoke = button is not null && button.Current.Name.Length > 0 && button.Current.IsEnabled &&
            !button.Current.IsOffscreen && !bounds.IsEmpty && button.TryGetCurrentPattern(InvokePattern.Pattern, out _);
        Verify(hwnd, pid);
        return new(hwnd, pid, canInvoke ? button : null, title, control, selectedText, cursor, bounds, canInvoke);
    }

    internal void Invoke(CancellationToken cancellation = default)
    {
        Verify(hwnd, pid);
        if (element is null || !Belongs(element, hwnd, pid) || !element.Current.IsEnabled || element.Current.IsOffscreen ||
            !element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
            throw new IOException("The selected button is no longer available.");
        if (!GetCursorPos(out var cursor) || !element.Current.BoundingRectangle.Contains(new Point(cursor.X, cursor.Y)))
            throw new IOException("Keep the pointer on the same button during the confirmation countdown.");
        Verify(hwnd, pid);
        cancellation.ThrowIfCancellationRequested();
        ((InvokePattern)pattern).Invoke();
    }

    internal void Capture(string path, bool region)
    {
        Verify(hwnd, pid);
        var bounds = WindowBounds(hwnd);
        if (region)
        {
            var target = Bounds.IsEmpty ? new Rect(Cursor.X - 200, Cursor.Y - 140, 400, 280) : Bounds;
            target.Inflate(32, 32);
            bounds.Intersect(target);
        }
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0 || bounds.Width * bounds.Height > 10_000_000)
            throw new IOException("Choose a visible screen region of ten megapixels or less.");
        var width = (int)bounds.Width;
        var height = (int)bounds.Height;
        var screen = GetDC(0);
        if (screen == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        nint memory = 0, bitmap = 0, original = 0;
        try
        {
            memory = CreateCompatibleDC(screen);
            bitmap = CreateCompatibleBitmap(screen, width, height);
            if (memory == 0 || bitmap == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            original = SelectObject(memory, bitmap);
            if (original == 0 || original == -1 ||
                !BitBlt(memory, 0, 0, width, height, screen, (int)bounds.X, (int)bounds.Y, 0x40CC0020))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            Verify(hwnd, pid);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions())));
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            encoder.Save(output);
        }
        finally
        {
            if (original != 0 && original != -1) SelectObject(memory, original);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
            ReleaseDC(0, screen);
        }
    }

    private static void Verify(nint expected, uint process)
    {
        var foreground = GetForegroundWindow();
        GetWindowThreadProcessId(foreground, out var pid);
        if (foreground != expected || pid != process) throw new IOException("The active window changed. Select the target again.");
    }

    private static bool Belongs(AutomationElement? element, nint hwnd, uint pid)
    {
        for (var i = 0; element is not null && i < 45; i++)
        {
            var current = element.Current;
            if (current.NativeWindowHandle != 0 && new nint(current.NativeWindowHandle) == hwnd)
                return current.ProcessId == pid;
            element = TreeWalker.RawViewWalker.GetParent(element);
        }
        return false;
    }

    private static Rect WindowBounds(nint hwnd)
    {
        if (!GetWindowRect(hwnd, out var box)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var left = Math.Max(box.Left, GetSystemMetrics(76));
        var top = Math.Max(box.Top, GetSystemMetrics(77));
        var right = Math.Min(box.Right, GetSystemMetrics(76) + GetSystemMetrics(78));
        var bottom = Math.Min(box.Bottom, GetSystemMetrics(77) + GetSystemMetrics(79));
        if (right <= left || bottom <= top) throw new IOException("The active window is outside the visible desktop.");
        return new(left, top, right - left, bottom - top);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Position { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Frame { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint handle, out uint pid);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out Position point);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint window, out Frame bounds);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern nint GetDC(nint handle);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint handle, nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(nint dest, int x, int y, int width, int height, nint src, int sourceX, int sourceY, uint operation);
}
