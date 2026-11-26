using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Foldwell.Storage;

namespace Foldwell.Views;

public sealed partial class SpatialCanvas
{
    private sealed class SpatialCard : Grid
    {
        private readonly TranslateTransform offset = new();
        private readonly AdornerDecorator body = new() { ClipToBounds = true, Margin = new Thickness(12, 8, 12, 10) };
        private readonly Border outline = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        private readonly Border[] handles;
        private readonly bool editable;
        // Older notes store a letterboxed photo. Keep its visible rectangle until
        // the first resize commits the exact dimensions of the image itself.
        private Rect fittedImage = Rect.Empty;

        internal SpatialItem Item { get; private set; }
        internal Rect DisplayBounds { get; private set; } = Rect.Empty;
        internal Rect VisualBounds { get; private set; } = Rect.Empty;
        internal bool ResizingImage { get; private set; }
        internal bool HasImage => Content is SpatialImageFrame;
        internal bool UsesDirectDrag => Item.Kind is SpatialKind.File or SpatialKind.Web;
        internal Border? Grip { get; }
        internal Button? Actions { get; }
        internal FrameworkElement? Content
        {
            get => body.Child as FrameworkElement;
            set
            {
                body.Child = value;
                FitImage();
                Position(DisplayBounds);
            }
        }

        internal SpatialCard(SpatialItem item, bool editable, Action<SpatialCard>? showActions, bool journal)
        {
            Item = item;
            ClipToBounds = true;
            RenderTransform = offset;
            this.editable = editable;
            var isWriting = item.Id == Guid.Empty;
            var isPhoto = item.Kind == SpatialKind.Image;
            Focusable = editable;
            KeyboardNavigation.SetIsTabStop(this, editable);
            SetResourceReference(FocusVisualStyleProperty, "KeyboardOutline");
            var label = item.Kind switch
            {
                SpatialKind.Body => "Note body",
                SpatialKind.Web => "Web link",
                SpatialKind.Note => "Linked note",
                _ => item.Kind.ToString()
            };
            AutomationProperties.SetName(this, label);
            AutomationProperties.SetAutomationId(this, $"SpatialCard-{item.Id:D}");

            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition());
            if (isWriting || isPhoto || UsesDirectDrag)
            {
                body.Margin = new Thickness(0);
                if (isWriting && editable)
                {
                    Grip = new Border
                    {
                        Width = 10, HorizontalAlignment = HorizontalAlignment.Right,
                        Background = Brushes.Transparent, Cursor = Cursors.SizeAll, ToolTip = "Drag the writing block"
                    };
                    SetRow(Grip, 1);
                }
                if (isPhoto && editable)
                {
                    Background = Brushes.Transparent;
                    Cursor = Cursors.SizeAll;
                    AutomationProperties.SetHelpText(this, "Drag the photo to move it. Drag an edge or corner to resize. Right-click to crop.");
                }
                if (UsesDirectDrag && editable)
                {
                    Background = Brushes.Transparent;
                    AutomationProperties.SetHelpText(this, "Drag to move. Double-click or press Enter to open.");
                }
            }
            else
            {
                var face = new Border { BorderThickness = new Thickness(1) };
                face.SetResourceReference(Border.BackgroundProperty, "Surface");
                face.SetResourceReference(Border.BorderBrushProperty, "Line");
                face.SetResourceReference(Border.CornerRadiusProperty, "ControlCorner");
                SetRowSpan(face, 2);
                Children.Add(face);
                if (editable)
                {
                    Grip = new Border
                    {
                        Height = 27, Padding = new Thickness(9, 0, 4, 0), Margin = new Thickness(1, 1, 1, 0),
                        BorderThickness = new Thickness(0, 0, 0, 1), Background = Brushes.Transparent, Cursor = Cursors.SizeAll,
                        ToolTip = "Drag to move. Ctrl-click to select multiple cards."
                    };
                    Grip.SetResourceReference(Border.BorderBrushProperty, "Line");
                    var header = new DockPanel();
                    Grip.Child = header;
                    if (showActions is not null)
                    {
                        Actions = new Button { Content = "⋯", Cursor = Cursors.Arrow, Width = 27, MinHeight = 0, Padding = new Thickness(0) };
                        Actions.SetResourceReference(StyleProperty, "Ghost");
                        AutomationProperties.SetName(Actions, $"{label} actions");
                        Actions.ToolTip = $"{label} actions";
                        Actions.Click += (_, _) => showActions(this);
                        DockPanel.SetDock(Actions, Dock.Right);
                        header.Children.Add(Actions);
                    }
                    var glyph = new System.Windows.Shapes.Path
                    {
                        Data = Geometry.Parse("M 0,1 H 10 M 0,5 H 10"), StrokeThickness = 1,
                        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), IsHitTestVisible = false
                    };
                    glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Muted");
                    header.Children.Add(glyph);
                    var caption = new TextBlock
                    {
                        Text = label, FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false
                    };
                    caption.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                    header.Children.Add(caption);
                    Children.Add(Grip);
                }
            }

            SetRow(body, 1);
            Children.Add(body);
            if (isWriting && Grip is not null) Children.Add(Grip);

            outline.SetResourceReference(Border.BorderBrushProperty, "Accent");
            if (!isPhoto) outline.SetResourceReference(Border.CornerRadiusProperty, "ControlCorner");
            SetRowSpan(outline, 2);
            Children.Add(outline);
            handles = editable ?
            [
                AddHandle(HorizontalAlignment.Left, VerticalAlignment.Top),
                AddHandle(HorizontalAlignment.Right, VerticalAlignment.Top),
                AddHandle(HorizontalAlignment.Left, VerticalAlignment.Bottom),
                AddHandle(HorizontalAlignment.Right, VerticalAlignment.Bottom)
            ] : [];
            if (isPhoto && editable)
                handles =
                [
                    .. handles,
                    AddHandle(HorizontalAlignment.Left, VerticalAlignment.Center),
                    AddHandle(HorizontalAlignment.Right, VerticalAlignment.Center),
                    AddHandle(HorizontalAlignment.Center, VerticalAlignment.Top),
                    AddHandle(HorizontalAlignment.Center, VerticalAlignment.Bottom)
                ];
            SetWritingMode(journal);
            Position(ToRect(item.Bounds));
        }

        internal void SetWritingMode(bool journal)
        {
            if (Item.Id != Guid.Empty) return;
            Focusable = editable && !journal;
            KeyboardNavigation.SetIsTabStop(this, Focusable);
            body.Margin = new Thickness(0, 0, journal ? 0 : 10, 0);
            if (Grip is not null) Grip.Visibility = journal ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetHelpText(this, editable && !journal ? "Drag the right edge or Alt-drag to move the writing block." : "");
        }

        private Border AddHandle(HorizontalAlignment horizontal, VerticalAlignment vertical)
        {
            var handle = new Border
            {
                HorizontalAlignment = horizontal, VerticalAlignment = vertical, CornerRadius = new CornerRadius(1),
                IsHitTestVisible = false, Visibility = Visibility.Collapsed
            };
            handle.SetResourceReference(Border.BackgroundProperty, "Accent");
            SetRowSpan(handle, 2);
            Children.Add(handle);
            return handle;
        }

        internal void ShowSelection(bool selected, double zoom)
        {
            outline.BorderThickness = new Thickness(1.5 / zoom);
            outline.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            foreach (var handle in handles)
            {
                handle.Width = (handle.HorizontalAlignment == HorizontalAlignment.Center ? 12 : 5) / zoom;
                handle.Height = (handle.VerticalAlignment == VerticalAlignment.Center ? 12 : 5) / zoom;
                handle.Margin = new Thickness(2 / zoom);
                handle.Visibility = selected && zoom >= .16 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        internal void UpdateItem(SpatialItem item)
        {
            Item = item;
            FitImage();
            Position(ToRect(item.Bounds));
        }

        private void FitImage()
        {
            fittedImage = Content is SpatialImageFrame photo && !Item.ExactImageBounds
                ? SpatialGeometry.FitImage(new Rect(0, 0, Item.Bounds.Width, Item.Bounds.Height), photo.Aspect, photo.BorderThickness.Left)
                : Rect.Empty;
        }

        internal void Position(Rect bounds, bool resizingImage = false)
        {
            DisplayBounds = bounds;
            ResizingImage = resizingImage;
            if (bounds.IsEmpty) return;
            if (!fittedImage.IsEmpty && !resizingImage)
                bounds = new Rect(bounds.X + fittedImage.X, bounds.Y + fittedImage.Y, fittedImage.Width, fittedImage.Height);
            if (bounds == VisualBounds) return;
            if (bounds.Width != VisualBounds.Width) Width = bounds.Width;
            if (bounds.Height != VisualBounds.Height) Height = bounds.Height;
            offset.X = bounds.X;
            offset.Y = bounds.Y;
            VisualBounds = bounds;
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new CanvasAutomationPeer(this);
    }
}
