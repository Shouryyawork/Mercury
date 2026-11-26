using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Foldwell.Views;

/// <summary>A native Slider with an audio envelope and one seek per pointer gesture.</summary>
public sealed class PlaybackWaveform : Slider
{
    private double[] peaks = [];
    private double originalValue;
    public bool IsScrubbing { get; private set; }
    public event EventHandler? SeekRequested;

    static PlaybackWaveform()
    {
        ValueProperty.OverrideMetadata(typeof(PlaybackWaveform), new FrameworkPropertyMetadata(0.0,
            FrameworkPropertyMetadataOptions.AffectsRender));
    }

    public PlaybackWaveform()
    {
        // Keep Slider's keyboard and UI Automation range semantics, without a second native track.
        Template = new ControlTemplate(typeof(Slider));
        MinHeight = 36;
        Cursor = Cursors.Hand;
        SmallChange = 5;
        LargeChange = 30;
        Focusable = true;
        ToolTip = "Drag to seek · Arrow keys: 5 seconds · Home / End";
        SetResourceReference(ForegroundProperty, "Accent");
        SetResourceReference(BackgroundProperty, "Surface");
        IsKeyboardFocusWithinChanged += (_, _) => InvalidateVisual();
    }

    public void SetPeaks(double[] values)
    {
        peaks = values;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        if (ActualWidth < 1 || ActualHeight < 1) return;
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        context.DrawRoundedRectangle(Background, null, bounds, 3, 3);
        var center = ActualHeight / 2;
        var usable = Math.Max(1, ActualWidth - 8);
        var progress = (Value - Minimum) / Math.Max(.001, Maximum - Minimum);
        var x = 4 + Math.Clamp(progress, 0, 1) * usable;
        var rest = (Brush)FindResource("Muted");
        var played = Foreground;
        var outline = (Brush)FindResource("Line");
        context.DrawLine(new Pen(outline, 1), new Point(4, center), new Point(ActualWidth - 4, center));
        if (peaks.Length > 0)
        {
            var bars = Math.Max(1, Math.Min(peaks.Length, (int)(usable / 3)));
            var restPen = new Pen(rest, 1.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            var playedPen = new Pen(played, 1.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            for (var bar = 0; bar < bars; bar++)
            {
                var start = bar * peaks.Length / bars;
                var end = Math.Max(start + 1, (bar + 1) * peaks.Length / bars);
                var peak = 0.0;
                for (var sample = start; sample < end; sample++) peak = Math.Max(peak, peaks[sample]);
                var height = Math.Max(.5, Math.Sqrt(peak) * Math.Max(0, center - 5));
                var bx = 4 + (bar + .5) * usable / bars;
                context.PushOpacity(bx <= x ? .9 : .52);
                context.DrawLine(bx <= x ? playedPen : restPen, new Point(bx, center - height), new Point(bx, center + height));
                context.Pop();
            }
        }
        context.DrawLine(new Pen(played, 1.5), new Point(x, 3), new Point(x, ActualHeight - 3));
        if (IsKeyboardFocusWithin || IsScrubbing)
            context.DrawRoundedRectangle(null, new Pen(played, 1), new Rect(.5, .5, ActualWidth - 1, ActualHeight - 1), 3, 3);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        originalValue = Value;
        IsScrubbing = true;
        CaptureMouse();
        SetPointer(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        if (!IsScrubbing) return;
        SetPointer(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsScrubbing) return;
        SetPointer(e.GetPosition(this).X);
        IsScrubbing = false;
        ReleaseMouseCapture();
        InvalidateVisual();
        SeekRequested?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (IsScrubbing)
        {
            // Cancellation (for example Alt+Tab) keeps the prior playback position.
            SetCurrentValue(ValueProperty, originalValue);
            IsScrubbing = false;
            InvalidateVisual();
        }
        base.OnLostMouseCapture(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsScrubbing)
        {
            SetCurrentValue(ValueProperty, originalValue);
            IsScrubbing = false;
            ReleaseMouseCapture();
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (IsScrubbing) return;
        var value = e.Key switch
        {
            Key.Left or Key.Down => Value - SmallChange,
            Key.Right or Key.Up => Value + SmallChange,
            Key.PageDown => Value - LargeChange,
            Key.PageUp => Value + LargeChange,
            Key.Home => Minimum,
            Key.End => Maximum,
            _ => double.NaN
        };
        if (!double.IsNaN(value))
        {
            SetCurrentValue(ValueProperty, Math.Clamp(value, Minimum, Maximum));
            e.Handled = true;
        }
        else base.OnPreviewKeyDown(e);
    }

    private void SetPointer(double x) => SetCurrentValue(ValueProperty,
        Minimum + Math.Clamp((x - 4) / Math.Max(1, ActualWidth - 8), 0, 1) * (Maximum - Minimum));
}
