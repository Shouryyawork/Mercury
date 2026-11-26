using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Foldwell.Storage;

namespace Foldwell.Views;

internal sealed class WebPreviewCard : Button
{
    private static readonly Geometry LinkGlyph = Geometry.Parse("M6,12 L11,7 M8.5,14 L7,15.5 A3.2,3.2 0 0 1 2.5,11 L5,8.5 M9.5,4 L11,2.5 A3.2,3.2 0 0 1 15.5,7 L13,9.5");
    private static readonly Geometry VideoGlyph = Geometry.Parse("M6,3 L14,9 L6,15 Z");
    private static readonly Geometry GlobeGlyph = Geometry.Parse("M16,8 A7,7 0 1 1 2,8 A7,7 0 1 1 16,8 M9,1 C5,4 5,12 9,15 M9,1 C13,4 13,12 9,15 M2.2,8 H15.8");

    internal WebPreviewCard(string url, WebPreviewInfo info, Action open, bool rich = false)
    {
        SetResourceReference(StyleProperty, "LinkPreviewButton");
        SetResourceReference(FontFamilyProperty, "InterfaceFont");
        HorizontalAlignment = HorizontalAlignment.Left;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Center;
        Padding = new Thickness(8, 7, 8, 7);
        MaxWidth = 365;
        SnapsToDevicePixels = true;
        Cursor = Cursors.Hand;
        ToolTip = url;
        AutomationProperties.SetName(this, info.Host.Length == 0 ? $"Open {info.Title}" : $"Open {info.Title}, {info.Host}");
        if (info.Description is { } description)
            AutomationProperties.SetHelpText(this, description);
        Click += (_, _) => open();

        if (rich)
        {
            HorizontalAlignment = HorizontalAlignment.Stretch;
            VerticalAlignment = VerticalAlignment.Top;
            MaxWidth = double.PositiveInfinity;
            Content = MakeRichContent(info, url);
            return;
        }

        var contents = new Grid();
        contents.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        contents.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        contents.Children.Add(MakeArt(info));

        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 0, 0) };
        var title = MakeLabel(info.Title, 13, "Ink");
        title.FontWeight = FontWeights.SemiBold;
        labels.Children.Add(title);
        if (info.Description is { } text)
        {
            var snippet = MakeLabel(text, 11, "Muted");
            snippet.Margin = new Thickness(0, 2, 0, 0);
            labels.Children.Add(snippet);
        }
        labels.Children.Add(MakeSource(info, url));
        Grid.SetColumn(labels, 1);
        contents.Children.Add(labels);
        Content = contents;
    }

    private static StackPanel MakeRichContent(WebPreviewInfo info, string url)
    {
        var content = new StackPanel();
        if (info.Thumbnail is { } thumbnail)
        {
            var art = new Border
            {
                Height = 124, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 0, 9),
                Background = new ImageBrush(thumbnail) { Stretch = Stretch.UniformToFill }
            };
            content.Children.Add(art);
        }
        var title = MakeLabel(info.Title, 15, "Ink");
        title.FontWeight = FontWeights.SemiBold;
        title.TextWrapping = TextWrapping.Wrap;
        content.Children.Add(title);
        if (info.Description is { } description)
        {
            var details = MakeLabel(description, 12, "Muted");
            details.TextWrapping = TextWrapping.Wrap;
            details.Margin = new Thickness(0, 4, 0, 0);
            content.Children.Add(details);
        }
        content.Children.Add(MakeSource(info, url));
        return content;
    }

    private static DockPanel MakeSource(WebPreviewInfo info, string url)
    {
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var globe = new Path
        {
            Data = GlobeGlyph, Width = 13, Height = 13, Margin = new Thickness(6, 0, 0, 0),
            Stretch = Stretch.Uniform, StrokeThickness = 1.2, VerticalAlignment = VerticalAlignment.Center
        };
        globe.SetResourceReference(Shape.StrokeProperty, "Muted");
        AutomationProperties.SetName(globe, "Web preview");
        DockPanel.SetDock(globe, Dock.Right);
        row.Children.Add(globe);
        row.Children.Add(MakeLabel(info.Host.Length == 0 ? url : info.Host, 11, "Muted"));
        return row;
    }

    private static FrameworkElement MakeArt(WebPreviewInfo info)
    {
        if (info.Thumbnail is { } image)
            return new Rectangle
            {
                Width = 54, Height = 44, RadiusX = 5, RadiusY = 5, VerticalAlignment = VerticalAlignment.Center,
                Fill = new ImageBrush(image) { Stretch = Stretch.UniformToFill }
            };

        var glyph = new Path
        {
            Width = 16, Height = 16, Stretch = Stretch.Uniform,
            Data = info.IsYouTube ? VideoGlyph : LinkGlyph,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            StrokeThickness = 1.25, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        };
        glyph.SetResourceReference(info.IsYouTube ? Shape.FillProperty : Shape.StrokeProperty, "Muted");
        var face = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(6), Child = glyph, VerticalAlignment = VerticalAlignment.Center };
        face.SetResourceReference(Border.BackgroundProperty, "Subtle");
        return face;
    }

    private static TextBlock MakeLabel(string text, double size, string brush)
    {
        var label = new TextBlock { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return label;
    }
}
