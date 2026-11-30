extern alias MercurySearch;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Foldwell.Storage;
using Foldwell.Views;
using Microsoft.Win32;
using MercuryMaterial = MercurySearch::Foldwell.Search.MercuryMaterial;

namespace Foldwell;

public partial class MainWindow
{
    private ResourceDictionary? appearanceResources;
    private bool isDark;
    private bool highContrast;
    private bool useTransparency;
    private Color appliedAccentColor;
    private bool appearanceRefreshPending;
    private DispatcherOperation? appearanceUpdate;
    private Window? separateSettings;
    internal bool UsesDarkAppearance => isDark;
    private InterfacePreferences Ui => preferences.Ui ?? new();
    private double UiScale => Bounded(Ui.Zoom, 1, .8, 1.4);
    private double NoteTextSize => Bounded(Ui.TextSize, 16, 12, 32);
    private static double Bounded(double value, double fallback, double min, double max) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
    private static Visibility VisibleWhen(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void InitializeAppearance()
    {
        ApplyTheme();
        ApplyNoteTextSize();
        ApplyInterface();
        SystemEvents.UserPreferenceChanged += SystemAppearanceChanged;
        SystemParameters.StaticPropertyChanged += SystemParameterChanged;
        PreviewMouseWheel += QuickAdjustTextSize;
        Closed += (_, _) =>
        {
            SystemEvents.UserPreferenceChanged -= SystemAppearanceChanged;
            SystemParameters.StaticPropertyChanged -= SystemParameterChanged;
            appearanceUpdate?.Abort();
            if (appearanceResources is not null) Application.Current.Resources.MergedDictionaries.Remove(appearanceResources);
        };
    }

    private void SystemAppearanceChanged(object sender, UserPreferenceChangedEventArgs e) => QueueAppearanceUpdate();

    private void SystemParameterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.HighContrast) or nameof(SystemParameters.WindowGlassColor))
            QueueAppearanceUpdate();
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
            Dispatcher.BeginInvoke(new Action(() => graphPane?.RefreshMotion()));
    }

    private void QueueAppearanceUpdate(bool refreshMaterial = false)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => QueueAppearanceUpdate(refreshMaterial)));
            return;
        }
        appearanceRefreshPending |= refreshMaterial;
        if (appearanceUpdate?.Status == DispatcherOperationStatus.Pending) return;
        appearanceUpdate = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            var refresh = appearanceRefreshPending;
            appearanceRefreshPending = false;
            if (!IsLoaded) return;
            if (isDark == ResolveDark() && highContrast == SystemParameters.HighContrast &&
                useTransparency == WindowsAllowsTransparency() && appliedAccentColor == ResolveAccentColor())
            {
                if (refresh) ApplyCaptionMaterial();
                return;
            }
            ApplyTheme();
            RefreshThemeContent();
        }));
    }

    private bool ResolveDark() => Ui.Scheme == "Dark" || Ui.Scheme == "System" && WindowsPrefersDark();

    // Earlier profiles stored lavender even when the user had never picked an accent.
    private string AccentPreference => (Ui.FollowWindowsAccent ?? string.Equals(Ui.Accent, "#B6A4D4", StringComparison.OrdinalIgnoreCase)) ||
        !IsHexColor(Ui.Accent) ? "System" : Ui.Accent;

    private Color ResolveAccentColor() => AccentPreference == "System" ? WindowAppearance.AccentColor() : ParseColor(AccentPreference);

    private static bool WindowsPrefersDark() => ReadPersonalize("AppsUseLightTheme", 1) == 0;
    private static bool WindowsAllowsTransparency() => ReadPersonalize("EnableTransparency", 1) != 0;

    private static int ReadPersonalize(string value, int fallback)
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                value, fallback) is int setting ? setting : fallback;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return fallback;
        }
    }

    private void ChangeUi(InterfacePreferences updated)
    {
        var previous = Ui;
        if (updated == previous) return;
        Remember(preferences with { Ui = updated, Dark = updated.Scheme == "Dark" || updated.Scheme == "System" && WindowsPrefersDark() });
        var paletteChanged = previous.Scheme != updated.Scheme || previous.Accent != updated.Accent ||
            previous.FollowWindowsAccent != updated.FollowWindowsAccent;
        if (paletteChanged || previous.InterfaceFont != updated.InterfaceFont ||
            previous.TextFont != updated.TextFont || previous.MonoFont != updated.MonoFont)
        {
            ApplyTheme();
            if (paletteChanged)
                RefreshThemeContent();
        }
        if (previous.TextSize != updated.TextSize)
            ApplyNoteTextSize();
        ApplyInterface();
    }

    private void ApplyNoteTextSize()
    {
        var size = NoteTextSize;
        BodyBox.FontSize = size;
        if (ReadViewer.Document is { } document)
            MarkdownPreview.ApplyTextSize(document, size);
        QueueJournalLayout();
    }

    private void RefreshThemeContent()
    {
        RebuildTree();
        RefreshLibrary();
#if MERCURY_FULL
        RefreshConceptHighlights();
#endif
        if (graphActive) RefreshGraph();
    }

    private void ApplyTheme()
    {
        var ui = Ui;
        isDark = ResolveDark();
        highContrast = SystemParameters.HighContrast;
        useTransparency = WindowsAllowsTransparency();
        Color Tone(string dark, string light) => ParseColor(isDark ? dark : light);
        appliedAccentColor = ResolveAccentColor();
        var tint = appliedAccentColor;
        var paper = highContrast ? SystemColors.WindowColor : MercuryMaterial.Base(isDark);
        var ink = highContrast ? SystemColors.WindowTextColor : MercuryMaterial.Ink(isDark);
        var sidebar = highContrast ? paper : Tone("#1B1B1B", "#EFEFEF");
        if (!highContrast && AccentPreference != "System") sidebar = Blend(sidebar, tint, .10);
        var surface = highContrast ? paper : MercuryMaterial.Raised(isDark);
        var hover = highContrast ? Blend(paper, ink, .15) : MercuryMaterial.Hover(isDark);
        var pressed = highContrast ? Blend(paper, ink, .28) : MercuryMaterial.Pressed(isDark);
        var line = highContrast ? ink : MercuryMaterial.Line(isDark);
        var muted = highContrast ? ink : MercuryMaterial.Muted(isDark);
        var caption = highContrast ? paper : Tone("#202020", "#F1F1F1");
        var toolbar = highContrast ? paper : Tone("#222222", "#F6F6F6");
        var planPaper = highContrast ? paper : Tone("#212121", "#FAFAFA");
        var planDot = highContrast ? Blend(planPaper, ink, .28) : Tone("#454545", "#C9C9C6");
        var resources = new ResourceDictionary
        {
            ["Paper"] = FrozenBrush(paper), ["Ink"] = FrozenBrush(ink), ["Sidebar"] = FrozenBrush(sidebar),
            ["EditorCaret"] = FrozenBrush(highContrast ? SystemColors.WindowTextColor : Tone("#F5F5F3", "#2A2A28")),
            ["Surface"] = FrozenBrush(surface), ["Hover"] = FrozenBrush(hover), ["Pressed"] = FrozenBrush(pressed),
            ["Line"] = FrozenBrush(line), ["Muted"] = FrozenBrush(muted),
            ["Caption"] = FrozenBrush(caption), ["Toolbar"] = FrozenBrush(toolbar),
            ["MaterialRim"] = highContrast ? FrozenBrush(line) : MercuryMaterial.Rim(isDark),
            ["Collection"] = FrozenBrush(highContrast ? paper : Tone("#202020", "#F0F0F0")),
            ["MenuMaterial"] = highContrast || !useTransparency ? FrozenBrush(surface) : MercuryMaterial.NavigationBrush(surface, isDark, 255),
            ["Panel"] = FrozenBrush(highContrast ? paper : Tone("#272727", "#EFEFEF")),
            ["Subtle"] = FrozenBrush(highContrast ? hover : Tone("#303030", "#EAEAEA")),
            ["Danger"] = FrozenBrush(highContrast ? ink : Tone("#E5A6B3", "#943E53")),
            ["RecordingRim"] = FrozenBrush(highContrast ? ink : Tone("#66414B", "#D8A1AE")),
            ["CloseHover"] = FrozenBrush(highContrast ? hover : Tone("#50313C", "#F0DBE2")),
            ["ClosePressed"] = FrozenBrush(highContrast ? pressed : Tone("#683846", "#E7C2CF")),
            ["ScrollThumb"] = FrozenBrush(highContrast ? ink : Tone("#777774", "#999995")),
            ["GraphBackground"] = FrozenBrush(paper), ["GraphNode"] = FrozenBrush(muted),
            ["GraphEdge"] = FrozenBrush(highContrast ? muted : Tone("#626262", "#B2B2AE")),
            ["OverlayScrim"] = FrozenBrush(Color.FromArgb(highContrast ? (byte)160 : (byte)92, 0, 0, 0))
        };
        resources["PlanPageBrush"] = PlanPaper(FrozenBrush(planPaper), FrozenBrush(planDot));
        resources["PlanPageBorder"] = FrozenBrush(highContrast ? ink : Tone("#57575D", "#BDBDBF"));
        resources["PlanSurround"] = FrozenBrush(highContrast ? paper : Tone("#111113", "#EDEDEB"));

        var accent = EnsureContrast(highContrast ? SystemColors.HighlightColor : tint, pressed, ink, 4.5);
        var fill = highContrast ? SystemColors.HighlightColor :
            EnsureContrast(Blend(paper, accent, isDark ? .29 : .84), Colors.White, Colors.Black, 4.5);
        var hoverFill = highContrast ? fill : EnsureContrast(Blend(fill, accent, .14), Colors.White, Colors.Black, 4.5);
        var selected = highContrast ? hover : MercuryMaterial.Selected(isDark);
        resources["Accent"] = FrozenBrush(accent);
        resources["AccentFill"] = FrozenBrush(fill);
        resources["AccentHover"] = FrozenBrush(hoverFill);
        resources["AccentPressed"] = FrozenBrush(highContrast ? fill : Blend(fill, Colors.Black, .14));
        resources["OnAccent"] = FrozenBrush(highContrast ? SystemColors.HighlightTextColor : Colors.White);
        resources["Selected"] = FrozenBrush(selected);
        resources["SelectedPressed"] = FrozenBrush(highContrast ? pressed : Blend(selected, accent, .10));
        resources["Trace"] = FrozenBrush(Blend(accent, ink, .18));
        resources["InterfaceFont"] = new FontFamily(string.IsNullOrWhiteSpace(ui.InterfaceFont) ? MercuryMaterial.InterfaceFont : ui.InterfaceFont);
        resources["TextFont"] = new FontFamily(string.IsNullOrWhiteSpace(ui.TextFont) ? "Segoe UI" : ui.TextFont);
        resources["MonoFont"] = new FontFamily(string.IsNullOrWhiteSpace(ui.MonoFont) ? "Consolas" : ui.MonoFont);
        resources[SystemColors.WindowBrushKey] = FrozenBrush(paper);
        resources[SystemColors.WindowTextBrushKey] = resources[SystemColors.ControlTextBrushKey] = FrozenBrush(ink);
        resources[SystemColors.ControlBrushKey] = FrozenBrush(sidebar);
        resources[SystemColors.ControlLightBrushKey] = FrozenBrush(hover);
        resources[SystemColors.ControlLightLightBrushKey] = FrozenBrush(surface);
        resources[SystemColors.ControlDarkBrushKey] = FrozenBrush(line);
        resources[SystemColors.GrayTextBrushKey] = FrozenBrush(muted);
        resources[SystemColors.HighlightBrushKey] = resources["AccentFill"];
        resources[SystemColors.HighlightTextBrushKey] = resources["OnAccent"];
        resources[SystemColors.MenuBrushKey] = FrozenBrush(surface);
        resources[SystemColors.MenuTextBrushKey] = FrozenBrush(ink);
        var merged = Application.Current.Resources.MergedDictionaries;
        var index = appearanceResources is null ? -1 : merged.IndexOf(appearanceResources);
        if (index >= 0) merged[index] = resources;
        else merged.Add(resources);
        appearanceResources = resources;
        resources["CaptionMaterial"] = FrozenBrush(caption);
        resources["SidebarMaterial"] = FrozenBrush(sidebar);
        resources["ToolbarMaterial"] = highContrast || !useTransparency ? FrozenBrush(toolbar) :
            MercuryMaterial.NavigationBrush(toolbar, isDark, 255);
        RefreshPlanPen();
        SetTitleBarTheme();
        foreach (Window window in Application.Current.Windows)
            if (window != this) WindowAppearance.Apply(window, isDark, dialog: true);
        PositionSlider.InvalidateVisual();
    }

    private void ApplyInterface()
    {
        var ui = Ui;
        Motion.Reduced = ui.ReducedMotion;
        graphPane?.RefreshMotion();
        ConfigureWindowFrame(ui.NativeFrame);
        WindowContent.LayoutTransform = UiScale == 1 ? Transform.Identity : new ScaleTransform(UiScale, UiScale);
        TabsScroll.Visibility = VisibleWhen(ui.ShowTabTitles);
        if (!ui.Backlinks && overlay == Overlay.Inspector) overlay = Overlay.None;
        if (!ui.Graph && graphActive) ShowLibrary();
        LayoutPanes();
        ShowInspectorPage();
    }

    private bool RibbonHas(string name) => Ui.RibbonCommands?.Contains(name) ?? true;

    private void QuickAdjustTextSize(object sender, MouseWheelEventArgs e)
    {
        if (SettingsHost.IsVisible || !EditorPane.IsVisible || ShowingPlan || !Ui.QuickFontAdjustment ||
            Keyboard.Modifiers != ModifierKeys.Control || !(BodyBox.IsMouseOver || VisualBody.IsMouseOver || ReadViewer.IsMouseOver)) return;
        ChangeUi(Ui with { TextSize = Math.Clamp(NoteTextSize + Math.Sign(e.Delta), 12, 32) });
        e.Handled = true;
    }

    private void SetTitleBarTheme()
    {
        WindowAppearance.Apply(this, isDark);
        ApplyCaptionMaterial();
    }

    private static bool IsHexColor(string? input) =>
        input is { Length: 7 } && input[0] == '#' && input.Skip(1).All(Uri.IsHexDigit);
    private static Color ParseColor(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    private static SolidColorBrush TranslucentBrush(Color color, byte opacity) =>
        FrozenBrush(Color.FromArgb(opacity, color.R, color.G, color.B));
    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color Blend(Color first, Color second, double amount) => Color.FromRgb(
        (byte)Math.Round(first.R + (second.R - first.R) * amount),
        (byte)Math.Round(first.G + (second.G - first.G) * amount),
        (byte)Math.Round(first.B + (second.B - first.B) * amount));

    private static double Contrast(Color first, Color second)
    {
        static double Linear(byte channel)
        {
            var srgb = channel / 255d;
            return srgb <= .04045 ? srgb / 12.92 : Math.Pow((srgb + .055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => .2126 * Linear(c.R) + .7152 * Linear(c.G) + .0722 * Linear(c.B);
        var a = Luminance(first);
        var b = Luminance(second);
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
    }

    private static Color EnsureContrast(Color color, Color background, Color fallback, double ratio)
    {
        for (var step = 0; step <= 10; step++)
        {
            var candidate = Blend(color, fallback, step / 10d);
            if (Contrast(candidate, background) >= ratio) return candidate;
        }
        return fallback;
    }
}
