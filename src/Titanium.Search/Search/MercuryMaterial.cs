using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Foldwell.Search;

internal static class MercuryMaterial
{
    internal const string InterfaceFont = "Segoe UI Variable Text, Segoe UI";
    internal const double PanelRadius = 22;
    internal const string AskGlyph = "M19,9 A8,7 0 1 0 5,14 L4,18 L9,16 A8,7 0 0 0 19,9 Z";
    internal const string CloseGlyph = "M1,1 L11,11 M11,1 L1,11";

    internal static bool SystemDark => Registry.GetValue(
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
        "AppsUseLightTheme", 1) is 0;

    private static Color Parse(string color) => (Color)ColorConverter.ConvertFromString(color);
    private static Color Tone(bool dark, string night, string day) => Parse(dark ? night : day);

    internal static Color Ink(bool dark) => Tone(dark, "#F6F6F6", "#1F1F1F");
    internal static Color Muted(bool dark) => Tone(dark, "#C8C8C8", "#595959");
    internal static Color Base(bool dark) => Tone(dark, "#1C1C1C", "#F5F5F5");
    internal static Color Raised(bool dark) => Tone(dark, "#1F1F1F", "#FFFFFF");
    internal static Color Hover(bool dark) => Tone(dark, "#383838", "#E8E8E8");
    internal static Color Pressed(bool dark) => Tone(dark, "#4C4C4C", "#D5D5D5");
    internal static Color Line(bool dark) => Tone(dark, "#4C4C4C", "#C8C8C8");
    internal static Color Selected(bool dark) => Tone(dark, "#454545", "#E0E0E0");

    internal static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    internal static Brush NavigationBrush(Color surface, bool dark, byte opacity, Color? ambient = null)
    {
        var reflection = Tone(dark, "#383838", "#FCFCFC");
        var bounce = Tone(dark, "#1F1F1F", "#E8E8E8");
        if (ambient is { } backdrop)
        {
            reflection = Mix(reflection, backdrop, dark ? .22 : .17);
            bounce = Mix(bounce, backdrop, .12);
        }
        return Gradient(
            (WithAlpha(reflection, opacity), 0),
            (WithAlpha(surface, opacity), .72),
            (WithAlpha(bounce, opacity), 1));
    }

    private static Color Mix(Color from, Color to, double weight) => Color.FromRgb(
        (byte)(from.R + (to.R - from.R) * weight), (byte)(from.G + (to.G - from.G) * weight),
        (byte)(from.B + (to.B - from.B) * weight));

    internal static Brush Rim(bool dark) => dark
        ? Gradient(new Point(0, 0), new Point(1, 1), (Parse("#72A9A9A9"), 0), (Parse("#25A9A9A9"), .5), (Parse("#639E9E9E"), 1))
        : Gradient((Colors.White, 0), (Parse("#61A9A9A9"), .56), (Parse("#909E9E9E"), 1));

    internal static Brush CapsuleRim(bool dark) => dark
        ? Gradient(new Point(.15, 0), new Point(.86, 1), (Parse("#92EBEBEB"), 0), (Parse("#4EA9A9A9"), .24), (Parse("#22C3C3C3"), .46),
            (Parse("#61A3A3A3"), .78), (Parse("#B5E2E2E2"), 1))
        : Rim(false);

    internal static Brush Capsule(bool dark) => dark
        ? Gradient(new Point(0, 0), new Point(0, 1), (Parse("#131313"), 0), (Raised(true), .4), (Parse("#4C4C4C"), 1))
        : NavigationBrush(Raised(false), false, 255);

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Brush Gradient(params (Color Color, double Offset)[] stops) =>
        Gradient(new(.12, 0), new(.84, 1), stops);

    private static Brush Gradient(Point start, Point end, params (Color Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = start, EndPoint = end };
        foreach (var (color, offset) in stops) brush.GradientStops.Add(new(color, offset));
        brush.Freeze();
        return brush;
    }

    internal static void ApplyUtility(Window window, bool? darkTheme = null)
    {
        window.FontFamily = new(InterfaceFont);
        window.FontSize = 14;
        window.UseLayoutRounding = true;
        if (SystemParameters.HighContrast) return;
        var dark = darkTheme ?? SystemDark;
        var ink = Solid(Ink(dark));
        var raised = Solid(Raised(dark));
        var rim = Solid(Line(dark));
        window.Background = NavigationBrush(Base(dark), dark, 255);
        window.Foreground = ink;
        foreach (var type in new[] { typeof(Button), typeof(TextBox), typeof(ListBox), typeof(ComboBox) })
        {
            var style = new Style(type);
            style.Setters.Add(new Setter(Control.BackgroundProperty, raised));
            style.Setters.Add(new Setter(Control.ForegroundProperty, ink));
            style.Setters.Add(new Setter(Control.BorderBrushProperty, rim));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 5, 8, 5)));
            window.Resources[type] = style;
        }
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            var useDark = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
        };
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    internal static Border Atmosphere(bool dark, double radius)
    {
        var fog = new RadialGradientBrush
        {
            Center = new Point(.24, 0), GradientOrigin = new Point(.16, 0),
            RadiusX = .78, RadiusY = .52,
            GradientStops =
            {
                new GradientStop(Color.FromArgb(dark ? (byte)36 : (byte)102, 235, 235, 235), 0),
                new GradientStop(Color.FromArgb(dark ? (byte)12 : (byte)38, 235, 235, 235), .48),
                new GradientStop(Color.FromArgb(0, 235, 235, 235), 1)
            }
        };
        fog.Freeze();
        return new Border { Background = fog, CornerRadius = new CornerRadius(radius), IsHitTestVisible = false };
    }
}
