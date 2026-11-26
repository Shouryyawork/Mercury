using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Foldwell.Search;

namespace Foldwell.Views;

internal sealed class SystemControlsWindow : Window
{
    private readonly DockPanel body = new() { Margin = new Thickness(14) };
    private readonly StackPanel actions = new();
    private readonly TextBox result = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 125, MinHeight = 46 };

    internal SystemControlsWindow(bool? darkTheme = null)
    {
        Title = "Windows system controls";
        MercuryMaterial.ApplyUtility(this, darkTheme);
        SizeToContent = SizeToContent.Height;
        Width = 520;
        MaxHeight = Math.Max(350, SystemParameters.WorkArea.Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Content = body;
        AutomationProperties.SetName(result, "Windows control result");
        AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
        DockPanel.SetDock(result, Dock.Bottom);
        body.Children.Add(result);
        body.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = actions });
        var apps = new ComboBox { MinWidth = 140 };
        AutomationProperties.SetName(apps, "App with an audio session");
        var refresh = new Button { Content = "Find audio apps" };
        refresh.Click += async (_, _) => await Run(async () =>
        {
            apps.ItemsSource = await Task.Run(WindowsSystem.AudioApps);
            apps.SelectedIndex = 0;
            return apps.Items.Count > 0 ? "Select an app and set its volume." : "Start audio playback and refresh the app list.";
        });
        Level("System volume", SystemOperation.Volume);
        Level("Panel brightness", SystemOperation.Brightness);
        Row(refresh, apps);
        Level("App volume", SystemOperation.AppVolume, () => apps.SelectedItem as string);
        Row(Command("Dark mode", SystemOperation.Theme, "dark"), Command("Light mode", SystemOperation.Theme, "light"));
        Row(Command("Wi-Fi on", SystemOperation.Radio, "Wi-Fi", 1), Command("Wi-Fi off", SystemOperation.Radio, "Wi-Fi", 0),
            Command("Bluetooth on", SystemOperation.Radio, "Bluetooth", 1), Command("Bluetooth off", SystemOperation.Radio, "Bluetooth", 0));
        Row(Command("Play", SystemOperation.Media, "play"), Command("Pause", SystemOperation.Media, "pause"),
            Command("Previous", SystemOperation.Media, "previous"), Command("Next", SystemOperation.Media, "next"),
            Command("Now playing", SystemOperation.Media, "status"));
        Row(Command("Power mode", SystemOperation.Power), Command("Balanced", SystemOperation.Power, "balanced"),
            Command("Best efficiency", SystemOperation.Power, "efficiency"), Command("Best performance", SystemOperation.Power, "performance"));
        Row(Command("System information", SystemOperation.Status), Command("Display settings", SystemOperation.Setting, "display"),
            Command("Volume mixer settings", SystemOperation.Setting, "apps-volume"));
        var minutes = new TextBox { Text = "5", Width = 55, MaxLength = 4 };
        var start = new Button { Content = "Start timer" };
        AutomationProperties.SetName(minutes, "Timer length in minutes");
        start.Click += async (_, _) => await Run(() => int.TryParse(minutes.Text, out var duration)
            ? WindowsSystem.ExecuteAsync(new(SystemOperation.Timer, Value: duration))
            : Task.FromResult("Enter the timer length in minutes."));
        Row(new TextBlock { Text = "Minutes", VerticalAlignment = VerticalAlignment.Center }, minutes, start);
        var when = new TextBox { Width = 60, MaxLength = 5 };
        var reminder = new TextBox { Width = 155, MaxLength = 150 };
        var schedule = new Button { Content = "Set reminder" };
        AutomationProperties.SetName(when, "Reminder time in 24-hour HH:mm format");
        AutomationProperties.SetName(reminder, "Reminder message");
        schedule.Click += async (_, _) => await Run(() => WindowsSystem.Parse($"remind me at {when.Text} to {reminder.Text.Trim()}")
            is { } command ? WindowsSystem.ExecuteAsync(command) : Task.FromResult("Enter a 24-hour time such as 18:30 and a reminder message."));
        Row(new TextBlock { Text = "Time (HH:mm)", VerticalAlignment = VerticalAlignment.Center }, when, reminder, schedule);
    }

    private void Level(string label, SystemOperation operation, Func<string?>? getTarget = null)
    {
        var slider = new Slider { Minimum = 0, Maximum = 100, TickFrequency = 1, IsSnapToTickEnabled = true,
            Width = 105, VerticalAlignment = VerticalAlignment.Center, Value = 50 };
        var percentage = new TextBlock { Text = "50%", Width = 35, VerticalAlignment = VerticalAlignment.Center };
        slider.ValueChanged += (_, _) => percentage.Text = $"{slider.Value:0}%";
        AutomationProperties.SetName(slider, label);
        var read = new Button { Content = $"Read {label.ToLowerInvariant()}" };
        var apply = new Button { Content = $"Set {label.ToLowerInvariant()}" };
        read.Click += async (_, _) => await Change(null);
        apply.Click += async (_, _) => await Change((int)slider.Value);
        Row(read, slider, percentage, apply);

        Task Change(int? level) => Run(() => getTarget is null || getTarget() is { Length: > 0 }
            ? WindowsSystem.ExecuteAsync(new(operation, getTarget?.Invoke() ?? "", level))
            : Task.FromResult("Select an app with an audio session."));
    }

    private Button Command(string label, SystemOperation operation, string target = "", int? value = null)
    {
        var button = new Button { Content = label };
        button.Click += async (_, _) => await Run(() => WindowsSystem.ExecuteAsync(new(operation, target, value)));
        return button;
    }

    private async Task Run(Func<Task<string>> operation)
    {
        actions.IsEnabled = false;
        result.Text = "Working…";
        try { result.Text = await operation(); }
        catch (Exception error) when (error is IOException or COMException or Win32Exception or ArgumentException or UnauthorizedAccessException)
        { result.Text = error.Message; }
        finally { actions.IsEnabled = true; }
    }

    private void Row(params FrameworkElement[] items)
    {
        var panel = new WrapPanel { Margin = new Thickness(0, 0, 0, 7) };
        foreach (var item in items)
        {
            item.Margin = new Thickness(0, 0, 6, 0);
            item.MinHeight = 28;
            panel.Children.Add(item);
        }
        actions.Children.Add(panel);
    }
}
