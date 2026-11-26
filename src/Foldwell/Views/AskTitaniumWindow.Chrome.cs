using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Foldwell.Search;

namespace Foldwell.Views;

internal sealed partial class AskTitaniumWindow
{
    private static SolidColorBrush ColorBrush(string value)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        brush.Freeze();
        return brush;
    }

    private TextBlock Label(string value, double size, FontWeight? weight = null, Brush? foreground = null) => new()
    {
        Text = value, FontSize = size, FontWeight = weight ?? FontWeights.Normal, Foreground = foreground ?? ink,
        TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
    };

    private Button TextButton(string text) => new() { Content = text, Foreground = ink, Padding = new(9, 3, 9, 3), MinHeight = 34 };

    private Button IconButton(string glyph, string name, bool primary = false, double size = 36)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Width = size >= 48 ? 22 : 17, Height = size >= 48 ? 22 : 17, Data = Geometry.Parse(Glyph(glyph)),
            Stretch = Stretch.Uniform, StrokeThickness = 1.55, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round, IsHitTestVisible = false
        };
        icon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Foreground))
        { RelativeSource = new(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1) });
        var button = new Button
        {
            Content = icon, ToolTip = name, Width = size, Height = size,
            Foreground = primary ? activeInk : ink, Background = primary ? active : Brushes.Transparent,
            Tag = new CornerRadius(primary ? size / 2 : 10)
        };
        if (glyph == "stop")
        {
            icon.Data = new RectangleGeometry(new Rect(0, 0, 12, 12), 2, 2);
            icon.Width = icon.Height = 12;
            icon.StrokeThickness = 0;
            icon.Fill = activeInk;
        }
        AutomationProperties.SetName(button, name);
        ToolTipService.SetShowsToolTipOnKeyboardFocus(button, false);
        return button;
    }

    private Style CreateButtonStyle()
    {
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.ForegroundProperty, ink));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(FrameworkElement.TagProperty, new CornerRadius(9)));
        style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
        var border = new FrameworkElementFactory(typeof(Border), "Face");
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        border.SetValue(Border.CornerRadiusProperty, new TemplateBindingExtension(FrameworkElement.TagProperty));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        var body = new FrameworkElementFactory(typeof(ContentPresenter));
        body.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        body.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(body);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        AddTrigger(UIElement.IsMouseOverProperty, Border.BorderBrushProperty, line, "Face");
        AddTrigger(UIElement.IsMouseOverProperty, Border.BackgroundProperty, hover, "Face", onlyNeutral: true);
        AddTrigger(UIElement.IsKeyboardFocusedProperty, Border.BorderBrushProperty, softInk, "Face");
        AddTrigger(ButtonBase.IsPressedProperty, UIElement.OpacityProperty, .72, "Face");
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, .43, "Face"));
        template.Triggers.Add(disabled);
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;

        void AddTrigger(DependencyProperty when, DependencyProperty property, object value, string element, bool onlyNeutral = false)
        {
            if (onlyNeutral)
            {
                var trigger = new MultiTrigger();
                trigger.Conditions.Add(new System.Windows.Condition(when, true));
                trigger.Conditions.Add(new System.Windows.Condition(Control.BackgroundProperty, Brushes.Transparent));
                trigger.Setters.Add(new Setter(property, value, element));
                template.Triggers.Add(trigger);
            }
            else
            {
                var trigger = new Trigger { Property = when, Value = true };
                trigger.Setters.Add(new Setter(property, value, element));
                template.Triggers.Add(trigger);
            }
        }
    }

    private void OpenMenu(FrameworkElement anchor, params (string Label, Func<Task>? Action)[] entries)
    {
        var menu = AssistantMenu(anchor, PlacementMode.Bottom);
        foreach (var (label, action) in entries)
        {
            var item = new MenuItem { Header = label, IsEnabled = action is not null, Foreground = ink, MinHeight = 29 };
            if (action is not null) item.Click += async (_, _) =>
            {
                try { await action(); }
                catch (Exception error) when (IsAssistantError(error)) { if (!closed) SetStatus(error.Message); }
            };
            menu.Items.Add(item);
        }
        anchor.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private ContextMenu AssistantMenu(FrameworkElement anchor, PlacementMode placement)
    {
        var face = new FrameworkElementFactory(typeof(Border));
        face.SetValue(Border.CornerRadiusProperty, new CornerRadius(13));
        face.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        face.SetValue(Border.BorderBrushProperty, line);
        face.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        face.SetValue(Border.PaddingProperty, new Thickness(5));
        var scroll = new FrameworkElementFactory(typeof(ScrollViewer));
        scroll.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        scroll.SetValue(KeyboardNavigation.DirectionalNavigationProperty, KeyboardNavigationMode.Cycle);
        scroll.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        face.AppendChild(scroll);
        return new ContextMenu
        {
            PlacementTarget = anchor, Placement = placement, MaxHeight = 420, HasDropShadow = false,
            Background = SystemParameters.HighContrast ? SystemColors.MenuBrush : surface, Foreground = ink,
            Template = new ControlTemplate(typeof(ContextMenu)) { VisualTree = face }
        };
    }

    private ControlTemplate ProfileItemTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border), "Face");
        border.SetValue(Border.PaddingProperty, new Thickness(9, 6, 9, 6));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.ContentSourceProperty, "Header");
        border.AppendChild(presenter);
        var template = new ControlTemplate(typeof(MenuItem)) { VisualTree = border };
        var hoverState = new Trigger { Property = MenuItem.IsHighlightedProperty, Value = true };
        hoverState.Setters.Add(new Setter(Border.BackgroundProperty, hover, "Face"));
        template.Triggers.Add(hoverState);
        var focusState = new Trigger { Property = IsKeyboardFocusedProperty, Value = true };
        focusState.Setters.Add(new Setter(Border.BorderBrushProperty, softInk, "Face"));
        template.Triggers.Add(focusState);
        return template;
    }

    private static string Glyph(string name) => name switch
    {
        "history" => "M4,8 A8,8 0 1 1 4,17 M4,4 L4,8 8,8 M12,8 L12,12 15,14",
        "back" => "M19,12 L5,12 M11,6 L5,12 11,18",
        "new" => "M5,6 L19,6 19,20 5,20 Z M12,9 L12,17 M8,13 L16,13",
        "more" => "M5,12 L5.2,12 M12,12 L12.2,12 M19,12 L19.2,12",
        "close" => MercuryMaterial.CloseGlyph,
        "attach" => "M8,12 L14,6 A3,3 0 0 1 18,10 L10,18 A4,4 0 0 1 4,12 L13,3 M8,12 A1.6,1.6 0 0 0 10,14 L16,8",
        "screen" => "M3,5 L21,5 21,17 3,17 Z M9,21 L15,21 M12,17 L12,21",
        "send" => "M12,19 L12,5 M6,11 L12,5 18,11",
        "stop" => "M6,6 L18,6 18,18 6,18 Z",
        "copy" => "M8,8 L20,8 20,20 8,20 Z M16,4 L4,4 4,16",
        "retry" => "M19,10 A7,7 0 1 0 18,17 M19,5 L19,10 14,10",
        "note" => "M5,4 L17,4 19,6 19,20 5,20 Z M8,11 L16,11 M8,15 L14,15",
        _ => throw new ArgumentException("Unknown assistant icon.", nameof(name))
    };

    private void RenderMarkdown(Panel destination, string value)
    {
        var document = Markdown.Parse(value);
        RenderBlocks(destination, document);
    }

    private void RenderBlocks(Panel destination, ContainerBlock blocks)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case CodeBlock code:
                    var blockText = new TextBox
                    {
                        Text = code.Lines.ToString(), IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                        BorderThickness = new(0), Style = null, Background = well, Foreground = ink,
                        FontFamily = new("Cascadia Mono, Consolas"), Padding = new(12), Margin = new(0, 1, 0, 11)
                    };
                    AutomationProperties.SetName(blockText, "Code block");
                    destination.Children.Add(blockText);
                    break;
                case ListBlock list:
                    var index = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        var row = new DockPanel { LastChildFill = true, Margin = new(7, 0, 0, 0) };
                        var marker = Label(list.IsOrdered ? $"{index++}." : "•", 15, foreground: softInk);
                        marker.VerticalAlignment = VerticalAlignment.Top;
                        marker.Width = 29;
                        DockPanel.SetDock(marker, Dock.Left);
                        row.Children.Add(marker);
                        var body = new StackPanel();
                        RenderBlocks(body, item);
                        row.Children.Add(body);
                        destination.Children.Add(row);
                    }
                    break;
                case QuoteBlock quote:
                    var quoteBody = new StackPanel();
                    RenderBlocks(quoteBody, quote);
                    destination.Children.Add(new Border { Child = quoteBody, BorderBrush = line, BorderThickness = new(2, 0, 0, 0),
                        Padding = new(10, 3, 0, 0), Margin = new(3, 0, 0, 8) });
                    break;
                case LeafBlock { Inline: { } inline }:
                    var text = Label("", block is HeadingBlock ? 19 : 15, block is HeadingBlock ? FontWeights.SemiBold : null);
                    text.Margin = new(0, 0, 0, 9);
                    text.LineHeight = block is HeadingBlock ? 24 : 23;
                    text.Inlines.AddRange(RenderInlines(inline));
                    destination.Children.Add(text);
                    break;
                case ThematicBreakBlock:
                    destination.Children.Add(new Border { Height = 1, Background = line, Margin = new(0, 6, 0, 10) });
                    break;
            }
        }
    }

    private IEnumerable<System.Windows.Documents.Inline> RenderInlines(ContainerInline items)
    {
        foreach (var item in items)
        {
            switch (item)
            {
                case LiteralInline text: yield return new System.Windows.Documents.Run(text.Content.ToString()); break;
                case CodeInline code: yield return new System.Windows.Documents.Run(code.Content) { FontFamily = new("Cascadia Mono, Consolas"), Background = well }; break;
                case LineBreakInline br: yield return br.IsHard ? new System.Windows.Documents.LineBreak() : new System.Windows.Documents.Run(" "); break;
                case EmphasisInline emphasis:
                    var span = emphasis.DelimiterCount >= 2 ? (System.Windows.Documents.Span)new System.Windows.Documents.Bold() : new System.Windows.Documents.Italic();
                    span.Inlines.AddRange(RenderInlines(emphasis));
                    yield return span;
                    break;
                case ContainerInline container:
                    foreach (var child in RenderInlines(container)) yield return child;
                    break;
            }
        }
    }

    private static class AssistantPlacement
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Point { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo { public int Size; public Rect Bounds, Work; public int Flags; }

        internal static void Center(nint handle, Window window)
        {
            GetCursorPos(out var point);
            var display = MonitorFromPoint(point, 2);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(display, ref info)) return;
            var work = info.Work;
            var dpi = GetDpiForMonitor(display, 0, out var dpiX, out var dpiY) == 0
                ? new DpiScale(dpiX / 96d, dpiY / 96d) : VisualTreeHelper.GetDpi(window);
            window.MaxWidth = Math.Max(window.MinWidth, (work.Right - work.Left) / dpi.DpiScaleX - 16);
            window.MaxHeight = Math.Max(window.MinHeight, (work.Bottom - work.Top) / dpi.DpiScaleY - 16);
            var width = (int)(Math.Min(window.Width, window.MaxWidth) * dpi.DpiScaleX);
            var height = (int)(Math.Min(window.Height, window.MaxHeight) * dpi.DpiScaleY);
            SetWindowPos(handle, 0, work.Left + (work.Right - work.Left - width) / 2,
                work.Top + (work.Bottom - work.Top - height) / 2, width, height, 0x0014);
        }
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    }
}
