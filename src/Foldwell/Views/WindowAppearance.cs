using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Foldwell.Views;

internal static class WindowAppearance
{
    internal static Color AccentColor()
    {
        if (DwmGetColorizationColor(out var value, out _) != 0) return SystemParameters.WindowGlassColor;
        return Color.FromRgb((byte)(value >> 16), (byte)(value >> 8), (byte)value);
    }

    internal static void DisableSystemBackdrop(IntPtr hwnd)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)) TrySet(hwnd, 38, 1);
    }

    internal static unsafe bool ApplyGapBackdrop(IntPtr hwnd, bool dark)
    {
        TrySet(hwnd, 33, 3); // DWMWCP_ROUNDSMALL
        TrySet(hwnd, 34, unchecked((int)0xFFFFFFFE)); // DWMWA_COLOR_NONE
        var margins = new GlassMargins(-1, -1, -1, -1);
        if (DwmExtendFrameIntoClientArea(hwnd, ref margins) != 0) return false;

        // The system backdrop's inactive face is opaque on this non-activating window.
        const int accentPolicyAttribute = 19;
        const int acrylicBlur = 4;
        const int useGradientColor = 2;
        var policy = new AccentPolicy(acrylicBlur, useGradientColor, dark ? 0xAA202020u : 0xAAE8E8E8u, 0);
        var attribute = new CompositionAttribute(accentPolicyAttribute, (nint)(&policy), (uint)sizeof(AccentPolicy));
        try { return SetWindowCompositionAttribute(hwnd, ref attribute); }
        catch (EntryPointNotFoundException) { return false; }
    }

    internal static void Apply(Window window, bool dark, bool dialog = false)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        TrySet(hwnd, 20, dark && !SystemParameters.HighContrast ? 1 : 0); // DWMWA_USE_IMMERSIVE_DARK_MODE
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            TrySet(hwnd, 33, dialog ? 3 : 2); // DWMWA_WINDOW_CORNER_PREFERENCE
    }

    internal static void AttachDialog(Window window) => window.SourceInitialized += (_, _) =>
    {
        var dark = Application.Current.MainWindow is MainWindow { UsesDarkAppearance: true };
        Apply(window, dark, dialog: true);
    };

    internal static bool TrySet(IntPtr hwnd, int attribute, int value) =>
        DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)) == 0;

    [StructLayout(LayoutKind.Sequential)]
    private record struct GlassMargins(int Left, int Right, int Top, int Bottom);

    [StructLayout(LayoutKind.Sequential)]
    private record struct AccentPolicy(int State, int Flags, uint Color, int Animation);

    [StructLayout(LayoutKind.Sequential)]
    private record struct CompositionAttribute(int Attribute, nint Data, uint Size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowCompositionAttribute(IntPtr hwnd, ref CompositionAttribute attribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref GlassMargins margins);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int length);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetColorizationColor(out uint value, out int opaque);
}
