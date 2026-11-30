using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Foldwell;

public partial class MainWindow
{
    private enum AppCommand { NewNote, Search, Save, CloseTab, NextTab, Graph, Settings }
    private sealed record Hotkey(AppCommand Command, string Label, Key Key, ModifierKeys Modifiers = ModifierKeys.Control);
    private static readonly Hotkey[] DefaultHotkeys =
    [
        new(AppCommand.NewNote, "New note", Key.N),
        new(AppCommand.Search, "Search", Key.K),
        new(AppCommand.Save, "Save note", Key.S),
        new(AppCommand.CloseTab, "Close tab", Key.W),
        new(AppCommand.NextTab, "Next tab", Key.Tab),
        new(AppCommand.Graph, "Open graph", Key.G, ModifierKeys.Control | ModifierKeys.Shift),
        new(AppCommand.Settings, "Open settings", Key.OemComma)
    ];
    private static readonly KeyGestureConverter GestureConverter = new();
    private Button? capturingHotkey;
    private Dictionary<AppCommand, KeyGesture> hotkeys = new();

    private void LoadHotkeys()
    {
        hotkeys = DefaultHotkeys.ToDictionary(item => item.Command, item => new KeyGesture(item.Key, item.Modifiers));
        if (Ui.Hotkeys is not { } saved) return;
        foreach (var item in DefaultHotkeys)
        {
            if (!saved.TryGetValue(item.Command.ToString(), out var text) || string.IsNullOrEmpty(text)) continue;
            try
            {
                if (GestureConverter.ConvertFromInvariantString(text) is KeyGesture gesture && CanAssign(gesture.Key, gesture.Modifiers))
                    hotkeys[item.Command] = gesture;
            }
            catch (Exception ex) when (ex is NotSupportedException or FormatException or ArgumentException) { }
        }
        if (hotkeys.Values.DistinctBy(gesture => (gesture.Key, gesture.Modifiers)).Count() != hotkeys.Count)
            hotkeys = DefaultHotkeys.ToDictionary(item => item.Command, item => new KeyGesture(item.Key, item.Modifiers));
    }

    private static bool CanAssign(Key key, ModifierKeys modifiers)
    {
        if (key is Key.Escape or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt
            or Key.LWin or Key.RWin or Key.None or Key.System or Key.ImeProcessed or Key.DeadCharProcessed)
            return false;
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0 || modifiers.HasFlag(ModifierKeys.Windows))
            return false;
        if (modifiers == ModifierKeys.Control && key is Key.A or Key.C or Key.V or Key.X or Key.Y or Key.Z)
            return false;
        return (modifiers & ModifierKeys.Alt) == 0 || key is not (Key.F4 or Key.Tab or Key.Space);
    }

    private void HotkeySettings(StackPanel body)
    {
        var hint = SettingHint("Select a shortcut, then press a combination with Ctrl or Alt. Escape cancels.");
        hint.Margin = new Thickness(0, 0, 0, 14);
        body.Children.Add(hint);
        var buttons = new Dictionary<AppCommand, Button>();
        foreach (var item in DefaultHotkeys)
        {
            var button = new Button { MinWidth = 138, Content = HotkeyText(item.Command) };
            buttons[item.Command] = button;
            AutomationProperties.SetName(button, $"Change shortcut for {item.Label}");
            button.Click += (_, _) =>
            {
                capturingHotkey = button;
                button.Content = "Press keys…";
                hint.Text = $"Press a shortcut for {item.Label.ToLowerInvariant()}.";
            };
            button.LostKeyboardFocus += (_, _) => FinishCapture();
            button.PreviewKeyDown += (_, e) =>
            {
                if (capturingHotkey != button) return;
                e.Handled = true;
                if (e.Key == Key.Escape) { FinishCapture(); return; }
                var key = e.Key == Key.System ? e.SystemKey : e.Key;
                if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt) return;
                var modifiers = Keyboard.Modifiers;
                if (!CanAssign(key, modifiers)) { hint.Text = "Choose an available combination with Ctrl or Alt."; return; }
                var conflict = DefaultHotkeys.FirstOrDefault(other => other.Command != item.Command &&
                    hotkeys[other.Command].Key == key && hotkeys[other.Command].Modifiers == modifiers);
                if (conflict is not null) { hint.Text = $"Already assigned to {conflict.Label.ToLowerInvariant()}."; return; }
                try { hotkeys[item.Command] = new KeyGesture(key, modifiers); }
                catch (NotSupportedException) { hint.Text = "This key combination is unavailable."; return; }
                ChangeUi(Ui with { Hotkeys = hotkeys.ToDictionary(entry => entry.Key.ToString(),
                    entry => GestureConverter.ConvertToInvariantString(entry.Value)!) });
                FinishCapture();
                hint.Text = $"Saved {item.Label.ToLowerInvariant()} shortcut.";
            };
            void FinishCapture()
            {
                if (capturingHotkey != button) return;
                capturingHotkey = null;
                button.Content = HotkeyText(item.Command);
                hint.Text = "Select a shortcut, then press a combination with Ctrl or Alt. Escape cancels.";
            }
            SettingRow(body, item.Label, "", button);
        }
        SettingRow(body, "Default shortcuts", "Restore all original combinations.", SettingButton("Reset shortcuts", () =>
        {
            ChangeUi(Ui with { Hotkeys = null });
            LoadHotkeys();
            foreach (var (command, button) in buttons) button.Content = HotkeyText(command);
            hint.Text = "Default shortcuts restored.";
        }));
    }

    private string HotkeyText(AppCommand command) => hotkeys[command].GetDisplayStringForCulture(System.Globalization.CultureInfo.CurrentCulture);

    private void Shortcut(object sender, KeyEventArgs e)
    {
        if (capturingHotkey is not null) return;
#if MERCURY_FULL
        if (NoteAssistantHost.IsVisible)
        {
            if (e.Key == Key.Escape && e.OriginalSource is not ComboBox { IsDropDownOpen: true })
            {
                CloseNoteAssistant();
                e.Handled = true;
            }
            return;
        }
#endif
        if (SettingsHost.IsVisible)
        {
            if (e.Key == Key.Escape && e.OriginalSource is not ComboBox { IsDropDownOpen: true })
            {
                CloseSettings();
                e.Handled = true;
            }
            return;
        }
        if (HandleWikiShortcut(e)) { e.Handled = true; return; }
        if (e.Key == Key.Escape && overlay != Overlay.None && !PositionSlider.IsScrubbing)
        {
            CloseOverlay();
            e.Handled = true;
            return;
        }
        if (busy) return;
        foreach (var (command, gesture) in hotkeys)
        {
            if (!gesture.Matches(sender, e)) continue;
            switch (command)
            {
                case AppCommand.NewNote: CreateNote(); break;
                case AppCommand.Search: BeginSearch(); break;
                case AppCommand.Save: TrySaveNote(showDialog: true); break;
                case AppCommand.CloseTab:
                    if (document is not null) CloseTab(document);
                    break;
                case AppCommand.NextTab:
                    if (document is null && tabs.Count != 0) OpenDocument(tabs[0]);
                    else if (document is not null && tabs.IndexOf(document) + 1 < tabs.Count) OpenDocument(tabs[tabs.IndexOf(document) + 1]);
                    else ShowLibrary();
                    break;
                case AppCommand.Graph: OpenGraph(); break;
                case AppCommand.Settings: OpenSettings(); break;
            }
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Alt && e.SystemKey is Key.Left or Key.Right)
        {
            NavigateHistory(e.SystemKey == Key.Left ? -1 : 1);
            e.Handled = true;
        }
    }
}
