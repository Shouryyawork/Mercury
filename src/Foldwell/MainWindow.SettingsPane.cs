using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Foldwell.Audio;
using Foldwell.Views;

namespace Foldwell;

public partial class MainWindow
{
    private static readonly string[] RibbonItems = ["Search", "Graph view"];
    private IInputElement? settingsReturnFocus;

    private void SettingsClick(object sender, RoutedEventArgs e) => OpenSettings();
    private void OpenHotkeysClick(object sender, RoutedEventArgs e) => OpenSettings("Hotkeys");

    private void OpenSettings() => OpenSettings(null);

    private void OpenSettings(string? section)
    {
        if (busy) return;
        if (separateSettings is not null) { separateSettings.Activate(); return; }
        if (SettingsHost.IsVisible) return;
        HideWikiSuggestions();
        settingsReturnFocus = Keyboard.FocusedElement;
        var pane = CreateSettingsPane(section);
        if (!Ui.SeparateSettings)
        {
            var backdrop = new Grid();
            backdrop.SetResourceReference(Panel.BackgroundProperty, "OverlayScrim");
            var dialog = new Border
            {
                Child = pane, MaxWidth = 850, MaxHeight = 610, Margin = new Thickness(16),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12)
            };
            dialog.SetResourceReference(Border.BorderBrushProperty, "Line");
            dialog.SetResourceReference(Border.BackgroundProperty, "Paper");
            dialog.SizeChanged += (_, e) => dialog.Clip = new RectangleGeometry(new Rect(e.NewSize), 12, 12);
            backdrop.Children.Add(dialog);
            WorkspaceLayout.IsEnabled = DesktopMenu.IsEnabled = PlayerDock.IsEnabled = false;
            SettingsHost.Content = backdrop;
            SettingsHost.Visibility = Visibility.Visible;
            UpdateNavigationButtons();
            Motion.Reveal(dialog, offsetY: 6);
            return;
        }

        var settings = new Window
        {
            Title = "Mercury settings", Owner = this, Content = pane, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, MinWidth = 380, MinHeight = 345,
            Width = Math.Min(820, SystemParameters.WorkArea.Width - 30),
            Height = Math.Min(650, SystemParameters.WorkArea.Height - 30),
            UseLayoutRounding = true, SnapsToDevicePixels = true
        };
        settings.SetResourceReference(FontFamilyProperty, "InterfaceFont");
        settings.SetResourceReference(BackgroundProperty, "Paper");
        settings.SetResourceReference(ForegroundProperty, "Ink");
        WindowAppearance.AttachDialog(settings);
        settings.FontSize = FontSize;
        settings.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && capturingHotkey is null && e.OriginalSource is not ComboBox { IsDropDownOpen: true })
            {
                e.Handled = true;
                settings.Close();
            }
        };
        settings.Closed += (_, _) =>
        {
            separateSettings = null;
            UpdateNavigationButtons();
            capturingHotkey = null;
            RestoreSettingsFocus();
        };
        separateSettings = settings;
        UpdateNavigationButtons();
        settings.ContentRendered += (_, _) => Motion.Reveal(pane, offsetY: 4);
        settings.Show();
    }

    private void CloseSettings()
    {
        if (separateSettings is not null) { separateSettings.Close(); return; }
        if (!SettingsHost.IsVisible) return;
        capturingHotkey = null;
        SettingsHost.Visibility = Visibility.Collapsed;
        SettingsHost.Content = null;
        WorkspaceLayout.IsEnabled = DesktopMenu.IsEnabled = PlayerDock.IsEnabled = true;
        UpdateNavigationButtons();
        RestoreSettingsFocus();
    }

    private void RestoreSettingsFocus()
    {
        var target = settingsReturnFocus;
        settingsReturnFocus = null;
        if (target is UIElement { IsVisible: true, IsEnabled: true } element && element.Focus()) return;
        WorkspaceMenuButton.Focus();
    }

    private static void FadeInSettings(UIElement element) => Motion.Reveal(element);

    private FrameworkElement CreateSettingsPane(string? section)
    {
        var panel = new DockPanel { LastChildFill = true };
        panel.SetResourceReference(Panel.BackgroundProperty, "Paper");
        KeyboardNavigation.SetTabNavigation(panel, KeyboardNavigationMode.Cycle);
        var titleBar = new DockPanel { Margin = new Thickness(18, 8, 9, 8) };
        DockPanel.SetDock(titleBar, Dock.Top);
        panel.Children.Add(titleBar);
        var close = SettingButton("Done", CloseSettings, "Ghost");
        AutomationProperties.SetName(close, "Close settings");
        DockPanel.SetDock(close, Dock.Right);
        titleBar.Children.Add(close);
        var title = new TextBlock { Text = "Mercury Settings", FontSize = 17, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        titleBar.Children.Add(title);

        var nav = new WrapPanel { Orientation = Orientation.Vertical, Margin = new Thickness(9) };
        var navScroll = new ScrollViewer
        {
            Content = nav, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var navBorder = new Border { Child = navScroll, BorderThickness = new Thickness(0, 1, 1, 0) };
        navBorder.SetResourceReference(Border.BackgroundProperty, "Sidebar");
        navBorder.SetResourceReference(Border.BorderBrushProperty, "Line");
        DockPanel.SetDock(navBorder, Dock.Left);
        panel.Children.Add(navBorder);
        var body = new StackPanel { Margin = new Thickness(24, 20, 24, 18), MaxWidth = 800 };
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        var bodyBorder = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = scroll };
        bodyBorder.SetResourceReference(Border.BorderBrushProperty, "Line");
        panel.Children.Add(bodyBorder);
        var sections = new (string Label, Action<StackPanel> Add)[]
        {
            ("Appearance", AppearanceSettings), ("Interface", InterfaceSettings), ("Hotkeys", HotkeySettings),
            ("Core plugins", CoreSettings), ("Workspace", WorkspaceSettings), ("Recording", RecordingSettings), ("Playback", PlaybackSettings),
#if MERCURY_FULL
            ("Mercury Core", LocalAiSettings),
#endif
            ("Search", SearchSection)
        };
        Button? first = null;
        string? selectedSection = null;
        foreach (var (label, add) in sections)
        {
            var button = SettingButton(label, () =>
            {
                if (selectedSection == label) return;
                selectedSection = label;
                foreach (var candidate in nav.Children.OfType<Button>()) Mark(candidate, Equals(candidate.Content, label));
                body.Children.Clear();
                var heading = new TextBlock { Text = label, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
                AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
                body.Children.Add(heading);
                add(body);
                scroll.ScrollToTop();
                if (panel.IsLoaded) FadeInSettings(body);
            }, "Nav");
            nav.Children.Add(button);
            if (first is null || label == section) first = button;
        }
        panel.SizeChanged += (_, e) =>
        {
            var shortPanel = e.NewSize.Height < 330;
            var compact = e.NewSize.Width < 610 || shortPanel;
            DockPanel.SetDock(navBorder, compact ? Dock.Top : Dock.Left);
            nav.Orientation = compact ? Orientation.Horizontal : Orientation.Vertical;
            navScroll.VerticalScrollBarVisibility = compact ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            navScroll.HorizontalScrollBarVisibility = compact ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            navBorder.Width = compact ? double.NaN : 162;
            navBorder.BorderThickness = compact ? new Thickness(0, 1, 0, 0) : new Thickness(0, 1, 1, 0);
            body.Margin = compact ? new Thickness(15, 12, 15, 14) : new Thickness(24, 20, 24, 18);
        };
        first!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        panel.Loaded += (_, _) => close.Focus();
        return panel;
    }

    private void AppearanceSettings(StackPanel body)
    {
        SettingRow(body, "Base color scheme", "Use the Windows app setting or choose a fixed appearance.",
            SettingChoice("Base color scheme", ["System", "Light", "Dark"], Ui.Scheme, value => ChangeUi(Ui with { Scheme = value })));
        var accent = new TextBox { Text = IsHexColor(AccentPreference) ? AccentPreference : "", MaxLength = 7, Width = 88, ToolTip = "#RRGGBB" };
        AutomationProperties.SetName(accent, "Accent color hex");
        var accentEditor = new StackPanel();
        var accentInput = new WrapPanel();
        var message = SettingHint("");
        message.Visibility = Visibility.Collapsed;
        var accentSwatches = new List<(string Color, Button Button, TextBlock Check)>();
        var useWindowsAccent = new Button { Content = "Use Windows color" };
        useWindowsAccent.SetResourceReference(StyleProperty, "Segment");
        useWindowsAccent.Click += (_, _) => SelectAccent("System");
        useWindowsAccent.Margin = new Thickness(0, 0, 0, 7);
        useWindowsAccent.HorizontalAlignment = HorizontalAlignment.Left;
        accentEditor.Children.Add(useWindowsAccent);
        void UpdateSwatches()
        {
            var followsWindows = AccentPreference == "System";
            Mark(useWindowsAccent, followsWindows);
            AutomationProperties.SetItemStatus(useWindowsAccent, followsWindows ? "Selected" : "");
            foreach (var (color, button, check) in accentSwatches)
            {
                var selected = string.Equals(color, AccentPreference, StringComparison.OrdinalIgnoreCase);
                check.Visibility = selected ? Visibility.Visible : Visibility.Hidden;
                Mark(button, selected);
                AutomationProperties.SetItemStatus(button, selected ? "Selected" : "");
            }
        }
        void SelectAccent(string color)
        {
            accent.Text = IsHexColor(color) ? color : "";
            ChangeUi(Ui with { Accent = color, FollowWindowsAccent = color == "System" });
            UpdateSwatches();
            message.Visibility = Visibility.Collapsed;
        }
        var apply = SettingButton("Apply", () =>
        {
            var value = accent.Text.Trim().ToUpperInvariant();
            if (!IsHexColor(value))
            {
                message.Text = "Enter a color such as #B6A4D4.";
                message.Visibility = Visibility.Visible;
                return;
            }
            SelectAccent(value);
        });
        AutomationProperties.SetName(apply, "Apply custom accent");
        apply.Margin = new Thickness(6, 0, 0, 0);
        accentInput.Children.Add(accent);
        accentInput.Children.Add(apply);
        accentEditor.Children.Add(accentInput);
        var swatches = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var (label, color) in new[] { ("Lavender", "#B6A4D4"), ("Sage", "#9FB8A2"), ("Slate", "#9AB1C9"), ("Rose", "#C7A2AA"), ("Sand", "#BEAE8F") })
        {
            var fill = ParseColor(color);
            var check = new TextBlock
            {
                Text = "✓", Foreground = Contrast(fill, Colors.White) >= 4.5 ? Brushes.White : Brushes.Black,
                FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var swatch = SettingButton("", () => SelectAccent(color), "Segment");
            swatch.Content = new Border
            {
                Background = FrozenBrush(fill), Width = 17, Height = 17, CornerRadius = new CornerRadius(3), Child = check
            };
            swatch.Padding = new Thickness(5);
            swatch.MinHeight = 30;
            swatch.ToolTip = label;
            AutomationProperties.SetName(swatch, $"{label} accent");
            swatches.Children.Add(swatch);
            accentSwatches.Add((color, swatch, check));
        }
        UpdateSwatches();
        accentEditor.Children.Add(swatches);
        accentEditor.Children.Add(message);
        SettingRow(body, "Accent and tint", "Follow Windows or choose the color used on controls and window surfaces.", accentEditor);
        var sizes = Enumerable.Range(12, 21).Select(size => size.ToString(CultureInfo.InvariantCulture)).ToArray();
        SettingRow(body, "Text size", "Changes note text in Edit and Read.",
            SettingChoice("Text size", sizes, NoteTextSize.ToString("0", CultureInfo.InvariantCulture),
                value => ChangeUi(Ui with { TextSize = int.Parse(value, CultureInfo.InvariantCulture) })));
        var previewText = new TextBlock { Text = "A note starts here.", TextWrapping = TextWrapping.Wrap };
        previewText.SetResourceReference(TextBlock.FontFamilyProperty, "TextFont");
        previewText.SetBinding(TextBlock.FontSizeProperty, new Binding(nameof(BodyBox.FontSize)) { Source = BodyBox });
        var previewContent = new StackPanel();
        previewContent.Children.Add(SettingHint("Note text preview"));
        previewContent.Children.Add(previewText);
        var preview = new Border
        {
            BorderThickness = new Thickness(1), Padding = new Thickness(12, 6, 12, 10),
            Margin = new Thickness(0, 0, 0, 12), Child = previewContent
        };
        preview.SetResourceReference(Border.BackgroundProperty, "Subtle");
        preview.SetResourceReference(Border.BorderBrushProperty, "Line");
        body.Children.Add(preview);
        SettingToggle(body, "Quick font adjustment", "Use Ctrl and the mouse wheel over a note.", Ui.QuickFontAdjustment,
            value => ChangeUi(Ui with { QuickFontAdjustment = value }));
        SettingToggle(body, "Reduce motion", "Skip interface fades and keep the graph still.", Ui.ReducedMotion, value =>
        {
            ChangeUi(Ui with { ReducedMotion = value });
            if (!Motion.Enabled)
            {
                body.BeginAnimation(OpacityProperty, null);
                if (SettingsHost.Content is UIElement backdrop) backdrop.BeginAnimation(OpacityProperty, null);
                if (separateSettings?.Content is UIElement pane) pane.BeginAnimation(OpacityProperty, null);
            }
        });
    }

    private void InterfaceSettings(StackPanel body)
    {
        SettingToggle(body, "Show tab titles", "Keep open documents visible in the tab bar.", Ui.ShowTabTitles,
            value => ChangeUi(Ui with { ShowTabTitles = value }));
        SettingToggle(body, "Show ribbon", "Show the vertical command strip.", Ui.ShowRibbon, value => ChangeUi(Ui with { ShowRibbon = value }));
        var ribbonCommands = new StackPanel();
        foreach (var command in RibbonItems)
        {
            var toggle = new CheckBox { Content = command, IsChecked = RibbonHas(command), Margin = new Thickness(0, 3, 0, 3) };
            toggle.Click += (_, _) => ChangeUi(Ui with
            {
                RibbonCommands = RibbonItems.Where(item => item == command ? toggle.IsChecked == true : RibbonHas(item)).ToArray()
            });
            ribbonCommands.Children.Add(toggle);
        }
        SettingRow(body, "Ribbon commands", "Choose the shortcuts to show on the ribbon.", ribbonCommands);
        var zooms = new[] { "80%", "90%", "100%", "110%", "120%", "130%", "140%" };
        SettingRow(body, "Zoom level", "Scale the workspace and its controls.",
            SettingChoice("Zoom level", zooms, $"{UiScale * 100:0}%",
                value => ChangeUi(Ui with { Zoom = int.Parse(value[..^1], CultureInfo.InvariantCulture) / 100d })));
        SettingToggle(body, "Show native menu", "Show the desktop File and View menus.", Ui.NativeMenu, value => ChangeUi(Ui with { NativeMenu = value }));
        SettingRow(body, "Window frame", "Use the Mercury caption or the standard Windows frame.",
            SettingChoice("Window frame", ["Mercury", "Windows"], Ui.NativeFrame ? "Windows" : "Mercury",
                value => ChangeUi(Ui with { NativeFrame = value == "Windows" })));
        SettingToggle(body, "Open settings in a new window", "Applies the next time you open Settings.", Ui.SeparateSettings,
            value => ChangeUi(Ui with { SeparateSettings = value }));
    }

    private void SearchSection(StackPanel body)
    {
        SettingRow(body, "Mercury Search", "Configure activation, service shortcuts, glass and personalized rankings.",
            SettingButton("Search settings", () =>
            {
                CloseSettings();
                (Application.Current as App)?.ShowSearchSettings();
            }));
    }

    private void CoreSettings(StackPanel body)
    {
        SettingToggle(body, "Graph view", "Browse links between notes on a canvas.", Ui.Graph, value => ChangeUi(Ui with { Graph = value }));
        SettingToggle(body, "Backlinks", "Show incoming and outgoing links in the right sidebar.", Ui.Backlinks,
            value => ChangeUi(Ui with { Backlinks = value }));
    }

    private void WorkspaceSettings(StackPanel body)
    {
        SettingRow(body, "Workspace location", workspace.Root,
            SettingButton("Open folder", () => Run(() => ShellOpen(workspace.Root), "Open workspace folder")));
#if MERCURY_FULL
        AddKnowledgeSetting(body);
#endif
        void ActionRow(string label, string description, string button, Action action) =>
            SettingRow(body, label, description, SettingButton(button, () => { CloseSettings(); action(); }));
        ActionRow("Switch workspace", "Open an existing workspace or an empty local folder.", "Choose folder", SwitchWorkspace);
        ActionRow("Backup", "Save a copy of the workspace as a ZIP.", "Create backup", MakeBackup);
        ActionRow("Restore", "Open a backup in a new local workspace.", "Restore backup", RestoreBackup);
        ActionRow("Export", "Save notes, linked attachments, and recordings in portable formats.", "Export Markdown", ExportAllNotes);
        AddTrashSetting(body);
    }

    private void PlaybackSettings(StackPanel body)
    {
        var volume = new Slider { Width = 160, Minimum = 0, Maximum = 1, SmallChange = .05, LargeChange = .1, Value = player.Volume };
        volume.SetResourceReference(StyleProperty, "VolumeTrack");
        AutomationProperties.SetName(volume, "Playback volume");
        volume.ValueChanged += (_, e) =>
        {
            player.Volume = e.NewValue;
            preferences = preferences with { Volume = e.NewValue };
        };
        volume.LostKeyboardFocus += (_, _) => Remember(preferences);
        SettingRow(body, "Playback volume", "", volume);

    }

    private void RecordingSettings(StackPanel body)
    {
        try
        {
            var inputs = Audio.CaptureSession.Microphones();
            var input = new ComboBox { ItemsSource = inputs, MaxWidth = 260, MaxDropDownHeight = 240,
                SelectedItem = inputs.FirstOrDefault(microphone => microphone.Id == preferences.MicrophoneId) ?? inputs[0] };
            AutomationProperties.SetName(input, "Recording microphone");
            input.SelectionChanged += (_, _) =>
            {
                if (input.SelectedItem is Audio.Microphone microphone) Remember(preferences with { MicrophoneId = microphone.Id });
            };
            SettingRow(body, "Microphone", "This input is used when you start a recording.", input);
        }
        catch (Exception error) when (IsExpected(error)) { body.Children.Add(SettingHint(error.Message)); }
    }

    private static TextBlock SettingHint(string text)
    {
        var hint = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
        hint.SetResourceReference(StyleProperty, "MutedText");
        return hint;
    }

    private static Button SettingButton(string label, Action action, string? style = null)
    {
        var button = new Button { Content = label };
        if (style is not null) button.SetResourceReference(StyleProperty, style);
        button.Click += (_, _) => action();
        return button;
    }

    private static ComboBox SettingChoice(string label, string[] choices, string selected, Action<string> change)
    {
        var picker = new ComboBox
        {
            Width = 180, MaxDropDownHeight = 270, IsTextSearchEnabled = true,
            ItemsSource = choices, SelectedItem = choices.Contains(selected) ? selected : choices.FirstOrDefault()
        };
        AutomationProperties.SetName(picker, label);
        picker.SelectionChanged += (_, _) => { if (picker.SelectedItem is string value) change(value); };
        return picker;
    }

    private static void SettingToggle(StackPanel body, string label, string description, bool value, Action<bool> change)
    {
        var toggle = new CheckBox { IsChecked = value };
        toggle.SetResourceReference(StyleProperty, "SettingSwitch");
        AutomationProperties.SetName(toggle, label);
        toggle.Checked += (_, _) => change(true);
        toggle.Unchecked += (_, _) => change(false);
        SettingRow(body, label, description, toggle);
    }

    private static void SettingRow(StackPanel body, string label, string description, FrameworkElement control)
    {
        var separator = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 12, 0, 12) };
        separator.SetResourceReference(Border.BorderBrushProperty, "Line");
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        details.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(description)) details.Children.Add(SettingHint(description));
        control.VerticalAlignment = VerticalAlignment.Center;
        control.HorizontalAlignment = HorizontalAlignment.Left;
        row.Children.Add(details);
        row.Children.Add(control);
        row.SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < 430;
            Grid.SetColumnSpan(details, compact ? 2 : 1);
            Grid.SetRow(control, compact ? 1 : 0);
            Grid.SetColumn(control, compact ? 0 : 1);
            control.Margin = compact ? new Thickness(0, 7, 0, 0) : new Thickness(20, 0, 0, 0);
        };
        Grid.SetColumn(control, 1);
        control.Margin = new Thickness(20, 0, 0, 0);
        separator.Child = row;
        body.Children.Add(separator);
    }
}
