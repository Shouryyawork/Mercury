using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Foldwell.Storage;

namespace Foldwell.Views;

internal sealed class NoteImageCard : Grid
{
    internal const int MinimumWidth = 96;
    internal const int MaximumWidth = 1200;
    private const int MaximumPreviewPixels = 2048;
    private const double MaximumDisplayHeight = 1050;
    private readonly Border outline;
    private readonly double aspect;
    private Border? handle;
    private Thumb? resizeThumb;
    private double availableWidth;
    private double requestedWidth;
    private bool selected;

    internal NoteImageCard(BitmapSource original, string alt, MediaLayout layout, double available, Action<int>? resize)
    {
        var bitmap = Crop(original, layout.Crop);
        aspect = (double)bitmap.PixelWidth / bitmap.PixelHeight;
        requestedWidth = layout.Width;
        Focusable = resize is not null;
        Cursor = resize is null ? Cursors.Arrow : Cursors.SizeAll;
        HorizontalAlignment = HorizontalAlignment.Left;
        UseLayoutRounding = true;
        ClipToBounds = true;
        var label = string.IsNullOrWhiteSpace(alt) ? "Note image" : alt;
        AutomationProperties.SetName(this, label);
        if (resize is not null)
            AutomationProperties.SetHelpText(this, "Drag the image to move it. Enter opens the crop editor.");

        var image = new Image { Source = bitmap, Stretch = Stretch.Uniform };
        AutomationProperties.SetName(image, label);
        Children.Add(image);
        var rounded = layout.Border == "rounded";
        if (rounded)
            SizeChanged += (_, e) => Clip = new RectangleGeometry(new Rect(e.NewSize), 7, 7);
        if (layout.Border is "line" or "accent" or "rounded")
        {
            var frame = new Border { BorderThickness = new Thickness(layout.Border == "accent" ? 2 : 1),
                CornerRadius = new CornerRadius(rounded ? 7 : 0), IsHitTestVisible = false };
            frame.SetResourceReference(Border.BorderBrushProperty, layout.Border == "accent" ? "Accent" : "Line");
            Children.Add(frame);
        }

        outline = new Border
        {
            CornerRadius = new CornerRadius(rounded ? 7 : 0), BorderThickness = new Thickness(2),
            IsHitTestVisible = false, Visibility = Visibility.Hidden
        };
        outline.SetResourceReference(Border.BorderBrushProperty, "Accent");
        Children.Add(outline);
        if (resize is not null) AddResizeHandle(resize);
        SetAvailableWidth(available);
        MouseEnter += (_, _) => UpdateControls();
        MouseLeave += (_, _) => UpdateControls();
        IsKeyboardFocusWithinChanged += (_, _) => UpdateControls();
    }

    internal bool Selected
    {
        get => selected;
        set { selected = value; UpdateControls(); }
    }

    internal bool ResizeHasFocus => resizeThumb?.IsKeyboardFocused == true;

    internal void FocusResizeHandle() => resizeThumb?.Focus();

    internal void SetAvailableWidth(double width)
    {
        availableWidth = Math.Max(1, width);
        UpdateWidth(requestedWidth);
    }

    private void UpdateWidth(double requested)
    {
        requestedWidth = requested;
        var width = Math.Min(requestedWidth, Math.Min(availableWidth, MaximumDisplayHeight * aspect));
        MaxWidth = Width = width;
        Height = width / aspect;
    }

    private void UpdateControls()
    {
        if (handle is null) return;
        outline.Visibility = selected || IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Hidden;
        handle.Visibility = selected || IsMouseOver || IsKeyboardFocusWithin || resizeThumb?.IsDragging == true
            ? Visibility.Visible : Visibility.Hidden;
    }

    private void AddResizeHandle(Action<int> resize)
    {
        var thumb = resizeThumb = new Thumb
        {
            Cursor = Cursors.SizeNWSE, Focusable = true,
            ToolTip = "Drag to resize. Arrow keys also adjust the width."
        };
        thumb.SetResourceReference(StyleProperty, "PaneGrip");
        AutomationProperties.SetName(thumb, "Resize image");
        AutomationProperties.SetHelpText(thumb, "Use Left and Right to adjust the image width.");
        var grip = new Border
        {
            Width = 9, Height = 9, CornerRadius = new CornerRadius(2),
            BorderThickness = new Thickness(1), IsHitTestVisible = false
        };
        grip.SetResourceReference(Border.BackgroundProperty, "Surface");
        grip.SetResourceReference(Border.BorderBrushProperty, "Accent");
        var content = new Grid();
        content.Children.Add(thumb);
        content.Children.Add(grip);
        handle = new Border
        {
            Child = content, Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Hidden
        };
        Children.Add(handle);

        double pointerStart = 0, visibleWidth = 0, initialWidth = 0;
        double PointerX() => thumb.PointToScreen(Mouse.GetPosition(thumb)).X / VisualTreeHelper.GetDpi(this).DpiScaleX;
        double Limit(double width) => Math.Clamp(Math.Round(width), Math.Min(availableWidth, MinimumWidth),
            Math.Min(availableWidth, MaximumWidth));
        thumb.DragStarted += (_, _) =>
        {
            thumb.Focus();
            pointerStart = PointerX();
            visibleWidth = ActualWidth;
            initialWidth = requestedWidth;
            UpdateControls();
        };
        thumb.DragDelta += (_, _) =>
        {
            var change = Math.Round(PointerX() - pointerStart);
            UpdateWidth(change == 0 ? initialWidth : Limit(visibleWidth + change));
        };
        thumb.DragCompleted += (_, e) =>
        {
            if (e.Canceled)
                UpdateWidth(initialWidth);
            else if (requestedWidth != initialWidth)
                resize(Math.Clamp((int)requestedWidth, MinimumWidth, MaximumWidth));
            UpdateControls();
        };
        thumb.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && thumb.IsDragging)
                thumb.CancelDrag();
            else if (!thumb.IsDragging && e.Key is Key.Left or Key.Right)
            {
                var next = Limit(ActualWidth + (e.Key == Key.Left ? -16 : 16));
                if (next != ActualWidth) resize(Math.Clamp((int)next, MinimumWidth, MaximumWidth));
            }
            else return;
            e.Handled = true;
        };
    }

    internal static BitmapSource Crop(BitmapSource source, ImageCrop? region)
    {
        if (region is not { Valid: true } crop || crop == ImageCrop.Full) return source;
        var result = new CroppedBitmap(source, crop.Pixels(source.PixelWidth, source.PixelHeight));
        result.Freeze();
        return result;
    }

    internal static BitmapSource Decode(string path)
    {
        using var stream = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        if (decoder.Frames.FirstOrDefault() is not { } frame)
            throw new InvalidDataException("The attachment contains no image.");

        var pixelWidth = frame.PixelWidth;
        var pixelHeight = frame.PixelHeight;
        stream.Position = 0;
        var bitmap = new BitmapImage();
        Exception? failure = null;
        EventHandler<ExceptionEventArgs> recordFailure = (_, e) => failure = e.ErrorException;
        bitmap.DecodeFailed += recordFailure;
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        if (pixelWidth > MaximumPreviewPixels && pixelWidth >= pixelHeight)
            bitmap.DecodePixelWidth = MaximumPreviewPixels;
        else if (pixelHeight > MaximumPreviewPixels)
            bitmap.DecodePixelHeight = MaximumPreviewPixels;
        bitmap.EndInit();
        bitmap.DecodeFailed -= recordFailure;
        if (failure is not null)
            throw new InvalidDataException("The attachment could not be decoded as an image.", failure);
        bitmap.Freeze();
        return bitmap;
    }
}
