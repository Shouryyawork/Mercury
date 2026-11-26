using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Foldwell.Storage;

namespace Foldwell.Views;

internal sealed class SpatialImageFrame : Border
{
    internal double Aspect { get; }

    internal SpatialImageFrame(BitmapSource original, string label, MediaLayout layout, Action? open)
    {
        var bitmap = NoteImageCard.Crop(original, layout.Crop);
        Aspect = bitmap.Width / bitmap.Height;
        var picture = new Image { Source = bitmap, Stretch = Stretch.Fill };
        AutomationProperties.SetName(picture, label);
        if (open is null) Child = picture;
        else
        {
            var button = new Button
            {
                Content = picture, Cursor = Cursors.Hand, BorderThickness = new Thickness(0), Padding = new Thickness(0), MinHeight = 0,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
                ToolTip = "Open original image"
            };
            button.SetResourceReference(StyleProperty, "Ghost");
            AutomationProperties.SetName(button, $"Open original image, {label}");
            button.Click += (_, _) => open();
            Child = button;
        }
        if (layout.Border == "none") return;
        BorderThickness = new Thickness(layout.Border == "accent" ? 2 : 1);
        SetResourceReference(BorderBrushProperty, layout.Border == "accent" ? "Accent" : "Line");
        if (layout.Border == "rounded")
        {
            CornerRadius = new CornerRadius(7);
            var clip = new RectangleGeometry { RadiusX = 7, RadiusY = 7 };
            Clip = clip;
            SizeChanged += (_, e) => clip.Rect = new Rect(e.NewSize);
        }
    }
}
