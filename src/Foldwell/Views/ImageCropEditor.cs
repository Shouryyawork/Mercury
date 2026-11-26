using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Foldwell.Storage;

namespace Foldwell.Views;

internal sealed class ImageCropEditor : Grid
{
    [Flags]
    private enum Boundary { Move = 0, Left = 1, Top = 2, Right = 4, Bottom = 8 }

    private const int MinimumSide = 80;
    private static readonly ControlTemplate HandleTemplate = CreateHandleTemplate();
    private readonly BitmapSource original;
    private readonly Canvas canvas = new() { ClipToBounds = true, Background = Brushes.Transparent };
    private readonly Image photo;
    private readonly Image result;
    private readonly TextBlock dimensions = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly CropOverlay overlay = new();
    private readonly Dictionary<Boundary, Thumb> handles = new();
    private Rect photoBounds;
    internal ImageCrop Region { get; private set; }

    internal ImageCropEditor(BitmapSource bitmap, ImageCrop? region)
    {
        original = bitmap;
        Region = region is { Valid: true } value ? value : ImageCrop.Full;
        photo = new Image { Source = bitmap, Stretch = Stretch.Fill, IsHitTestVisible = false };
        result = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(10), IsHitTestVisible = false };
        AutomationProperties.SetName(result, "Cropped image preview");

        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.25, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var height = Math.Clamp(SystemParameters.WorkArea.Height - 270, 170, 338);

        var left = Panel("Original", canvas, height);
        var right = Panel("Crop preview", result, height);
        right.Margin = new Thickness(12, 0, 0, 0);
        Children.Add(left);
        Children.Add(right);
        SetColumn(right, 1);

        canvas.Children.Add(photo);
        canvas.Children.Add(overlay);
        AddHandle(Boundary.Move, "Move crop area", Cursors.SizeAll);
        AddHandle(Boundary.Left, "Left crop edge", Cursors.SizeWE);
        AddHandle(Boundary.Top, "Top crop edge", Cursors.SizeNS);
        AddHandle(Boundary.Right, "Right crop edge", Cursors.SizeWE);
        AddHandle(Boundary.Bottom, "Bottom crop edge", Cursors.SizeNS);
        canvas.SizeChanged += (_, _) => ArrangeCrop();

        var controls = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var reset = new Button { Content = "Reset crop", HorizontalAlignment = HorizontalAlignment.Left };
        reset.SetResourceReference(StyleProperty, "Ghost");
        reset.Click += (_, _) => SetRegion(ImageCrop.Full);
        DockPanel.SetDock(reset, Dock.Left);
        controls.Children.Add(reset);
        dimensions.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        dimensions.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(dimensions, Dock.Right);
        controls.Children.Add(dimensions);
        controls.LastChildFill = false;
        SetRow(controls, 1);
        SetColumnSpan(controls, 2);
        Children.Add(controls);
        ShowResult();
    }

    private static StackPanel Panel(string label, FrameworkElement content, double height)
    {
        var panel = new StackPanel();
        var title = new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 7) };
        title.SetResourceReference(StyleProperty, "Label");
        panel.Children.Add(title);
        var frame = new Border
        {
            Child = content, Height = height, CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1), Padding = new Thickness(8)
        };
        frame.SetResourceReference(Border.BackgroundProperty, "Subtle");
        frame.SetResourceReference(Border.BorderBrushProperty, "Line");
        panel.Children.Add(frame);
        return panel;
    }

    private void AddHandle(Boundary edge, string label, Cursor cursor)
    {
        var handle = new Thumb { Focusable = true, Cursor = cursor, ToolTip = label, Template = HandleTemplate };
        handle.SetResourceReference(FocusVisualStyleProperty, "KeyboardOutline");
        AutomationProperties.SetName(handle, label);
        AutomationProperties.SetHelpText(handle, "Use arrow keys to adjust the crop. Hold Shift for a larger adjustment.");
        ImageCrop start = default;
        Point pointer = default;
        handle.DragStarted += (_, _) =>
        {
            handle.Focus();
            pointer = Mouse.GetPosition(canvas);
            start = Region;
        };
        handle.DragDelta += (_, _) =>
        {
            if (photoBounds.Width <= 0 || photoBounds.Height <= 0) return;
            var delta = Mouse.GetPosition(canvas) - pointer;
            Adjust(start, edge, (int)Math.Round(delta.X * ImageCrop.Units / photoBounds.Width),
                (int)Math.Round(delta.Y * ImageCrop.Units / photoBounds.Height));
        };
        handle.DragCompleted += (_, e) => { if (e.Canceled) SetRegion(start); };
        handle.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && handle.IsDragging)
                handle.CancelDrag();
            else if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            {
                var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 500 : 100;
                Adjust(Region, edge, e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0,
                    e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0);
            }
            else return;
            e.Handled = true;
        };
        handles.Add(edge, handle);
        canvas.Children.Add(handle);
    }

    private static ControlTemplate CreateHandleTemplate()
    {
        var target = new FrameworkElementFactory(typeof(Border));
        target.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        return new ControlTemplate(typeof(Thumb)) { VisualTree = target };
    }

    private void Adjust(ImageCrop start, Boundary edge, int x, int y)
    {
        if (edge == Boundary.Move)
        {
            x = Math.Clamp(x, -start.Left, ImageCrop.Units - start.Right);
            y = Math.Clamp(y, -start.Top, ImageCrop.Units - start.Bottom);
            SetRegion(new ImageCrop(start.Left + x, start.Top + y, start.Right + x, start.Bottom + y));
            return;
        }
        var minWidth = Math.Min(MinimumSide, start.Right - start.Left);
        var minHeight = Math.Min(MinimumSide, start.Bottom - start.Top);
        SetRegion(new ImageCrop(
            edge == Boundary.Left ? Math.Clamp(start.Left + x, 0, start.Right - minWidth) : start.Left,
            edge == Boundary.Top ? Math.Clamp(start.Top + y, 0, start.Bottom - minHeight) : start.Top,
            edge == Boundary.Right ? Math.Clamp(start.Right + x, start.Left + minWidth, ImageCrop.Units) : start.Right,
            edge == Boundary.Bottom ? Math.Clamp(start.Bottom + y, start.Top + minHeight, ImageCrop.Units) : start.Bottom));
    }

    private void SetRegion(ImageCrop value)
    {
        if (value == Region) return;
        Region = value;
        ArrangeCrop();
        ShowResult();
    }

    private void ShowResult()
    {
        var pixels = Region.Pixels(original.PixelWidth, original.PixelHeight);
        dimensions.Text = $"Preview area  ·  {pixels.Width * 100d / original.PixelWidth:0.#}% wide  ×  {pixels.Height * 100d / original.PixelHeight:0.#}% high";
        result.Source = NoteImageCard.Crop(original, Region);
    }

    private void ArrangeCrop()
    {
        const double inset = 8;
        var availableWidth = Math.Max(1, canvas.ActualWidth - 2 * inset);
        var availableHeight = Math.Max(1, canvas.ActualHeight - 2 * inset);
        var scale = Math.Min(availableWidth / original.PixelWidth, availableHeight / original.PixelHeight);
        var width = original.PixelWidth * scale;
        var height = original.PixelHeight * scale;
        photoBounds = new Rect((canvas.ActualWidth - width) / 2, (canvas.ActualHeight - height) / 2, width, height);
        Place(photo, photoBounds);
        var crop = new Rect(
            photoBounds.X + width * Region.Left / ImageCrop.Units,
            photoBounds.Y + height * Region.Top / ImageCrop.Units,
            width * (Region.Right - Region.Left) / ImageCrop.Units,
            height * (Region.Bottom - Region.Top) / ImageCrop.Units);
        overlay.Width = canvas.ActualWidth;
        overlay.Height = canvas.ActualHeight;
        overlay.SetBounds(photoBounds, crop);
        var middleX = crop.X + crop.Width / 2;
        var middleY = crop.Y + crop.Height / 2;
        Place(handles[Boundary.Move], crop);
        Place(handles[Boundary.Left], new Rect(crop.Left - 8, middleY - 17, 16, 34));
        Place(handles[Boundary.Top], new Rect(middleX - 17, crop.Top - 8, 34, 16));
        Place(handles[Boundary.Right], new Rect(crop.Right - 8, middleY - 17, 16, 34));
        Place(handles[Boundary.Bottom], new Rect(middleX - 17, crop.Bottom - 8, 34, 16));
    }

    private static void Place(FrameworkElement element, Rect bounds)
    {
        Canvas.SetLeft(element, bounds.Left);
        Canvas.SetTop(element, bounds.Top);
        element.Width = bounds.Width;
        element.Height = bounds.Height;
    }

    private sealed class CropOverlay : FrameworkElement
    {
        private static readonly Brush Dim = Frozen(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)));
        private static readonly Pen Outline = Frozen(new Pen(Brushes.White, 1.2));
        private static readonly Pen Thirds = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(142, 255, 255, 255)), .8));
        private Rect photo;
        private Rect crop;

        internal CropOverlay() => IsHitTestVisible = false;

        internal void SetBounds(Rect image, Rect area)
        {
            photo = image;
            crop = area;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (photo.Width <= 0 || photo.Height <= 0) return;
            dc.DrawRectangle(Dim, null, new Rect(photo.Left, photo.Top, photo.Width, Math.Max(0, crop.Top - photo.Top)));
            dc.DrawRectangle(Dim, null, new Rect(photo.Left, crop.Bottom, photo.Width, Math.Max(0, photo.Bottom - crop.Bottom)));
            dc.DrawRectangle(Dim, null, new Rect(photo.Left, crop.Top, Math.Max(0, crop.Left - photo.Left), crop.Height));
            dc.DrawRectangle(Dim, null, new Rect(crop.Right, crop.Top, Math.Max(0, photo.Right - crop.Right), crop.Height));
            dc.DrawRectangle(null, Outline, crop);
            for (var index = 1; index < 3; index++)
            {
                var x = crop.X + crop.Width * index / 3;
                var y = crop.Y + crop.Height * index / 3;
                dc.DrawLine(Thirds, new Point(x, crop.Top), new Point(x, crop.Bottom));
                dc.DrawLine(Thirds, new Point(crop.Left, y), new Point(crop.Right, y));
            }
            var middleX = crop.X + crop.Width / 2;
            var middleY = crop.Y + crop.Height / 2;
            var halfWidth = Math.Min(13, crop.Width / 2);
            var halfHeight = Math.Min(13, crop.Height / 2);
            dc.DrawRoundedRectangle(Brushes.White, null, new Rect(middleX - halfWidth, crop.Top - 2, halfWidth * 2, 4), 2, 2);
            dc.DrawRoundedRectangle(Brushes.White, null, new Rect(middleX - halfWidth, crop.Bottom - 2, halfWidth * 2, 4), 2, 2);
            dc.DrawRoundedRectangle(Brushes.White, null, new Rect(crop.Left - 2, middleY - halfHeight, 4, halfHeight * 2), 2, 2);
            dc.DrawRoundedRectangle(Brushes.White, null, new Rect(crop.Right - 2, middleY - halfHeight, 4, halfHeight * 2), 2, 2);
        }

        private static T Frozen<T>(T item) where T : Freezable { item.Freeze(); return item; }
    }
}
