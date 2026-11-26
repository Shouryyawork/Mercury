using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Foldwell.Views;

internal sealed class LocalDialog : Window
{
    private readonly StackPanel content = new();
    private readonly DockPanel frame = new() { LastChildFill = true };
    private readonly StackPanel footer = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };

    public LocalDialog(Window owner, string title, string? description = null)
    {
        Owner = owner;
        Title = title;
        Icon = owner.Icon;
        Width = Math.Min(466, SystemParameters.WorkArea.Width - 32);
        MaxHeight = Math.Min(620, SystemParameters.WorkArea.Height - 32);
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        UseLayoutRounding = SnapsToDevicePixels = true;
        FontSize = 13;
        SetResourceReference(BackgroundProperty, "Paper");
        SetResourceReference(ForegroundProperty, "Ink");
        SetResourceReference(FontFamilyProperty, "InterfaceFont");
        WindowAppearance.AttachDialog(this);
        var outer = new StackPanel { Margin = new Thickness(22, 18, 22, 17) };
        var heading = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap };
        heading.SetResourceReference(StyleProperty, "SectionTitle");
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        outer.Children.Add(heading);
        if (description is not null)
        {
            var details = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };
            details.SetResourceReference(StyleProperty, "MutedText");
            outer.Children.Add(details);
        }
        outer.Children.Add(content);
        var actionBar = new Border { Child = footer, Padding = new Thickness(18, 10, 18, 12),
            BorderThickness = new Thickness(0, 1, 0, 0) };
        actionBar.SetResourceReference(Border.BackgroundProperty, "Toolbar");
        actionBar.SetResourceReference(Border.BorderBrushProperty, "Line");
        DockPanel.SetDock(actionBar, Dock.Bottom);
        frame.Children.Add(actionBar);
        frame.Children.Add(new ScrollViewer { Content = outer, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        KeyboardNavigation.SetTabNavigation(frame, KeyboardNavigationMode.Cycle);
        Content = frame;
        ContentRendered += (_, _) => Motion.Reveal(outer, offsetY: 3);
    }

    public void Add(FrameworkElement element, string? label = null)
    {
        if (label is not null)
        {
            var caption = new Label { Content = label, Target = element, Margin = new Thickness(0, 8, 0, 4), Padding = new Thickness(0) };
            caption.SetResourceReference(Control.ForegroundProperty, "Muted");
            content.Children.Add(caption);
            AutomationProperties.SetLabeledBy(element, caption);
            AutomationProperties.SetName(element, label);
        }
        else
            element.Margin = new Thickness(0, 7, 0, 0);
        content.Children.Add(element);
    }

    public void Buttons(string confirm, Func<bool>? validate = null, bool safeDefault = false, bool cancel = true)
    {
        if (cancel)
        {
            var dismiss = new Button { Content = "Cancel", IsCancel = true, IsDefault = safeDefault, MinWidth = 76,
                Height = 34, Margin = new Thickness(0, 0, 8, 0) };
            footer.Children.Add(dismiss);
            if (safeDefault) FocusOn(dismiss);
        }
        var accept = new Button { Content = confirm, IsDefault = !safeDefault, IsCancel = !cancel, MinWidth = 76, Height = 34, MinHeight = 34 };
        accept.SetResourceReference(StyleProperty, "Primary");
        accept.Click += (_, _) =>
        {
            if (validate?.Invoke() != false)
                DialogResult = true;
        };
        footer.Children.Add(accept);
    }

    public void FocusOn(Control control) => ContentRendered += (_, _) =>
    {
        Keyboard.Focus(control);
        if (control is TextBox input)
            input.SelectAll();
    };

    internal static void Notice(Window owner, string title, string message)
    {
        var dialog = new LocalDialog(owner, title, message);
        dialog.Buttons("OK", cancel: false);
        dialog.ShowDialog();
    }

    internal static bool Confirm(Window owner, string title, string message, string action)
    {
        var dialog = new LocalDialog(owner, title, message);
        dialog.Buttons(action, safeDefault: true);
        return dialog.ShowDialog() == true;
    }
}
