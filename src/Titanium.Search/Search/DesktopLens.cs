using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Point4DValue = System.Windows.Media.Media3D.Point4D;
using System.Windows.Threading;

namespace Foldwell.Search;

// The compositor omits Search from desktop copies while the lens runs.
// The two glass surfaces sample their own screen regions through a shared capture loop.
internal sealed class DesktopLens(FrameworkElement capsule, Image view, FrameworkElement? panel = null, Image? panelView = null,
    double radius = 30) : IDisposable
{
    private readonly bool searchSurface = panel is not null;
    private readonly Surface[] surfaces = panel is not null && panelView is not null
        ? [new(capsule, view, radius), new(panel, panelView, 22)] : [new(capsule, view, radius)];
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(30) };
    private CaptureSurface[]? capture;
    private Task<Frame[]>? pending;
    private nint captureWindow;
    private int frames;
    private int stableFrames;
    private double totalMs, maxMs;
    private bool exposed;
    private bool skipPanel;
    private Int32Rect previousPanel;
    private long activationStarted;
    private long suppressPanelUntil;

    internal void Prepare()
    {
        if (surfaces[0].Effect is not null) return;
        var start = Stopwatch.GetTimestamp();
        if (!RenderCapability.IsPixelShaderVersionSupported(3, 0)) return;
        try
        {
            var shader = LensEffect.LoadShader();
            foreach (var surface in surfaces) surface.Effect = new LensEffect(shader);
            if (searchSurface) SearchDiagnostics.Stage("Graphics capability and precompiled shader load", start);
        }
        catch (Exception error) when (error is System.IO.IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        { Fallback($"shader unavailable ({error.GetType().Name}, 0x{error.HResult:X8})"); }
    }

    internal void Start(nint window, long activation)
    {
        if (capture is not null) return;
        Prepare();
        if (surfaces[0].Effect is null)
        {
            Fallback($"pixel shader unavailable (tier {RenderCapability.Tier >> 16})");
            return;
        }
        var start = Stopwatch.GetTimestamp();
        if (!SetWindowDisplayAffinity(window, 0x11))
        {
            Fallback($"capture exclusion unavailable ({Marshal.GetLastWin32Error()})");
            return;
        }
        captureWindow = window;
        capture = surfaces.Length == 2 ? [new(), new()] : [new()];
        activationStarted = activation;
        frames = stableFrames = 0;
        timer.Interval = TimeSpan.FromMilliseconds(30);
        skipPanel = false;
        suppressPanelUntil = 0;
        previousPanel = Int32Rect.Empty;
        totalMs = maxMs = 0;
        if (searchSurface) SearchDiagnostics.Renderer = "Starting desktop capture";
        timer.Tick += Sample;
        timer.Start();
        if (searchSurface) SearchDiagnostics.Stage("Capture exclusion and setup", start);
        Sample(null, EventArgs.Empty);
    }

    internal void DeferPanel() => suppressPanelUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 12;

    private async void Sample(object? sender, EventArgs e)
    {
        if (capture is not { } session || pending is not null) return;
        var capsuleRegion = surfaces[0].Region();
        if (capsuleRegion.IsEmpty) return;
        var currentPanel = searchSurface ? surfaces[1].Region() : Int32Rect.Empty;
        var panelRegion = skipPanel || currentPanel != previousPanel || Stopwatch.GetTimestamp() < suppressPanelUntil
            ? Int32Rect.Empty : currentPanel;
        previousPanel = currentPanel;
        skipPanel = !skipPanel;
        var read = Task.Run(() => searchSurface
            ? new[] { session[0].Read(capsuleRegion), session[1].Read(panelRegion) }
            : [session[0].Read(capsuleRegion)]);
        pending = read;
        try
        {
            var captured = await read;
            if (capture != session || !timer.IsEnabled) return;
            if (captured[0].Pixels is null || (!panelRegion.IsEmpty && captured[1].Pixels is null))
            {
                Dispose();
                Fallback($"desktop capture failed ({(captured[0].Pixels is null ? captured[0].Error : captured[1].Error)})");
                return;
            }
            var start = Stopwatch.GetTimestamp();
            if (captured[0].Changed) surfaces[0].Draw(capsuleRegion, captured[0].Pixels!);
            if (!panelRegion.IsEmpty && captured[1].Changed) surfaces[1].Draw(panelRegion, captured[1].Pixels!);
            if (captured[0].Changed || (!panelRegion.IsEmpty && captured[1].Changed))
            {
                stableFrames = 0;
                if (timer.Interval.TotalMilliseconds != 30) timer.Interval = TimeSpan.FromMilliseconds(30);
            }
            else if (++stableFrames == 15) timer.Interval = TimeSpan.FromMilliseconds(90);
            if (!searchSurface) return;
            frames++;
            var ms = captured.Sum(sample => sample.Milliseconds) + Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            totalMs += ms;
            maxMs = Math.Max(maxMs, ms);
            if (frames == 1 || frames % 30 == 0) Report(stopped: false);
            if (frames == 1)
            {
                SearchDiagnostics.Stage("First glass upload", activationStarted);
                SearchDiagnostics.Log("Information", "Glass renderer", SearchDiagnostics.Renderer);
            }
        }
        finally { if (pending == read) pending = null; }
    }

    private void Report(bool stopped)
    {
        SearchDiagnostics.Renderer = $"Desktop refraction · {(stopped ? "capture stopped" : "capture active")} · " +
            $"{frames} frames · capture/upload {totalMs / frames:F2} ms average, {maxMs:F2} ms max";
    }

    private void Fallback(string reason)
    {
        var status = "Solid glass fallback · " + reason;
        if (searchSurface) SearchDiagnostics.Renderer = status;
        SearchDiagnostics.Log("Warning", searchSurface ? "Glass renderer" : "Assistant glass", status);
    }

    internal void Pause() => timer.Stop();

    // The isolated UI checks freeze the current real frame while taking a composited screenshot.
    internal bool ExposeForScreenshot(bool expose)
    {
        if (captureWindow == 0 || capture is null) return true;
        if (expose == exposed) return true;
        if (expose) timer.Stop();
        if (!SetWindowDisplayAffinity(captureWindow, expose ? 0u : 0x11u)) return false;
        exposed = expose;
        if (!expose) timer.Start();
        return true;
    }

    public void Dispose()
    {
        if (capture is not { } session) return;
        timer.Stop();
        timer.Tick -= Sample;
        capture = null;
        void Release() { foreach (var source in session) source.Dispose(); }
        if (pending is { } read) _ = read.ContinueWith(_ => Release(), TaskScheduler.Default);
        else Release();
        pending = null;
        foreach (var surface in surfaces) surface.Clear();
        if (captureWindow != 0) _ = SetWindowDisplayAffinity(captureWindow, 0);
        captureWindow = 0;
        exposed = false;
        if (!searchSurface) return;
        if (frames > 0)
        {
            Report(stopped: true);
            SearchDiagnostics.Log("Information", "Glass renderer", SearchDiagnostics.Renderer);
        }
        else SearchDiagnostics.Renderer = "Desktop refraction · capture stopped before first frame";
    }

    private readonly record struct Frame(byte[]? Pixels, int Error, double Milliseconds, bool Changed = false);

    private sealed class Surface(FrameworkElement target, Image view, double radius)
    {
        private WriteableBitmap? frame;
        internal LensEffect? Effect { get; set; }

        internal Int32Rect Region()
        {
            if (!target.IsVisible || target.ActualWidth < 2 || target.ActualHeight < 2) return Int32Rect.Empty;
            var origin = target.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(target);
            return new((int)origin.X, (int)origin.Y, (int)Math.Round(target.ActualWidth * dpi.DpiScaleX),
                (int)Math.Round(target.ActualHeight * dpi.DpiScaleY));
        }

        internal void Draw(Int32Rect region, byte[] pixels)
        {
            var (width, height) = (region.Width, region.Height);
            if (frame is null || frame.PixelWidth != width || frame.PixelHeight != height)
            {
                frame = new(width, height, 96, 96, PixelFormats.Bgr32, null);
                var corner = Math.Min(.5, radius / target.ActualHeight);
                Effect!.Parameters = new((double)width / height, 1d / width, 1d / height, corner);
                view.Effect = Effect;
            }
            frame.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
            if (view.Source != frame) view.Source = frame;
        }

        internal void Clear()
        {
            frame = null;
            view.Source = null;
            view.Effect = null;
        }
    }

    private sealed class CaptureSurface : IDisposable
    {
        private nint bitmap, memory, previous, pixels;
        private int width, height;
        private byte[]? buffer;
        private int lastX, lastY;

        internal unsafe Frame Read(Int32Rect region)
        {
            if (region.IsEmpty) return default;
            var (x, y, w, h) = (region.X, region.Y, region.Width, region.Height);
            var start = Stopwatch.GetTimestamp();
            var screen = GetDC(0);
            if (screen == 0) return new(null, Marshal.GetLastWin32Error(), 0);
            try
            {
                if (w != width || h != height)
                {
                    Dispose();
                    memory = CreateCompatibleDC(screen);
                    var info = new BitmapInfo { Size = 40, Width = w, Height = -h, Planes = 1, Bits = 32 };
                    bitmap = CreateDIBSection(screen, ref info, 0, out pixels, 0, 0);
                    if (bitmap == 0 || memory == 0 || pixels == 0) return new(null, Marshal.GetLastWin32Error(), 0);
                    previous = SelectObject(memory, bitmap);
                    if (previous == 0 || previous == -1)
                    {
                        previous = 0;
                        return new(null, Marshal.GetLastWin32Error(), 0);
                    }
                    width = w;
                    height = h;
                    buffer = new byte[width * height * 4];
                }
                if (!BitBlt(memory, 0, 0, width, height, screen, x, y, 0x40CC0020u))
                    return new(null, Marshal.GetLastWin32Error(), 0);
                GdiFlush();
                var contents = new ReadOnlySpan<byte>((void*)pixels, buffer!.Length);
                var changed = x != lastX || y != lastY || !contents.SequenceEqual(buffer);
                if (changed) contents.CopyTo(buffer);
                lastX = x;
                lastY = y;
                return new(buffer, 0, Stopwatch.GetElapsedTime(start).TotalMilliseconds, changed);
            }
            finally { ReleaseDC(0, screen); }
        }

        public void Dispose()
        {
            if (previous != 0) SelectObject(memory, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
            bitmap = memory = previous = pixels = 0;
            width = height = 0;
            buffer = null;
            lastX = lastY = int.MinValue;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height;
        public ushort Planes, Bits;
        public int Compression, ImageSize, XPixelsPerMeter, YPixelsPerMeter, ColorsUsed, ColorsImportant;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern nint GetDC(nint window);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint SelectObject(nint dc, nint item);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint item);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint op);
}

internal sealed class LensEffect : ShaderEffect
{
    private static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(LensEffect), 0, SamplingMode.Bilinear);
    private static readonly DependencyProperty ParametersProperty = DependencyProperty.Register(nameof(Parameters), typeof(Point4DValue),
        typeof(LensEffect), new UIPropertyMetadata(new Point4DValue(6, 1d / 600, 1d / 100, .5), PixelShaderConstantCallback(0)));

    internal Point4DValue Parameters
    {
        get => (Point4DValue)GetValue(ParametersProperty);
        set => SetValue(ParametersProperty, value);
    }

    internal static PixelShader LoadShader()
    {
        var shader = new PixelShader { UriSource = new("pack://application:,,,/Titanium.Search;component/Search/GlassLens.ps") };
        shader.Freeze();
        return shader;
    }

    internal LensEffect(PixelShader shader)
    {
        PixelShader = shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(ParametersProperty);
    }
}
