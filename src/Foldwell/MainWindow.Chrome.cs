using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using Foldwell.Storage;
using Foldwell.Views;
using Path = System.Windows.Shapes.Path;

namespace Foldwell;

public partial class MainWindow
{
    private const double CaptionHeight = 42;
    private const double ResizeBorder = 6;
    private const double FallbackCaptionWidth = 45;
    private const double DefaultSystemCaptionWidth = 150;
    private const uint NearestMonitor = 2;
    private const uint PreserveZOrderAndActivation = 0x0014;
    private const uint RecalculateFrame = 0x0020;
    private const int HitMaximizeButton = 9;
    private const int HitClient = 1;
    private DockPanel? windowShell;
    private Border? windowCaption;
    private DockPanel? captionContent;
    private FrameworkElement? systemCaptionSpace;
    private StackPanel? fallbackCaptionButtons;
    private Button? minimizeCaptionButton, closeCaptionButton;
    private Button? maximizeCaptionButton;
    private Path? maximizeCaptionGlyph;
    private HwndSource? placementSource;
    private DispatcherOperation? frameLayoutUpdate;
    private WindowBounds? normalWindowBounds;
    private bool nativeWindowFrame;
    private bool restoringWindow;
    private bool restoredWindow;
    private bool lastWindowMaximized;
    private bool captionMaterial;
    private bool systemCaptions;
    private bool maximizeCaptionPressed;
    private static string PlacementPath => System.IO.Path.Combine(App.SettingsFolder, "window-placement.json");

    // Call once, immediately after InitializeComponent. The workspace stays a single native WPF tree.
    private void InitializeWindowChrome()
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        if (!isolated && File.Exists(PlacementPath))
        {
            try { normalWindowBounds = LocalFiles.Read<WindowBounds>(PlacementPath); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // A damaged position preference must never prevent access to the workspace.
                normalWindowBounds = null;
            }
            if (WindowPlacementGeometry.IsMinimizedPlaceholder(normalWindowBounds)) normalWindowBounds = null;
        }

        var body = (UIElement)Content;
        Content = null;
        windowShell = new DockPanel { LastChildFill = true };
        windowCaption = BuildWindowCaption();
        DockPanel.SetDock(windowCaption, Dock.Top);
        windowShell.Children.Add(windowCaption);
        windowShell.Children.Add(body);
        Content = windowShell;
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            placementSource = HwndSource.FromHwnd(handle);
            RestoreWindowBounds();
        };
        ConfigureWindowFrame(Ui.NativeFrame);
        SourceInitialized += (_, _) => AttachPlacementHook();
        Loaded += (_, _) =>
        {
            // WPF may negotiate a new size during first layout on a monitor with another DPI.
            if (!restoredWindow) RestoreWindowBounds();
            KeepWindowOnMonitor();
            UpdateChromeLayout();
        };
        LocationChanged += (_, _) => { RememberNormalWindowBounds(); QueueCaptionRefraction(); };
        SizeChanged += (_, _) => { RememberNormalWindowBounds(); QueueCaptionRefraction(); };
        IsVisibleChanged += (_, _) => QueueCaptionRefraction();
        Activated += (_, _) => QueueCaptionRefraction();
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized)
                lastWindowMaximized = WindowState == WindowState.Maximized;
            UpdateCaptionState();
            QueueChromeLayout();
            RememberNormalWindowBounds();
            QueueCaptionRefraction();
        };
        Deactivated += (_, _) => ClearNativeCaptionHover();
        Closing += SaveWindowBounds;
        Closed += (_, _) =>
        {
            frameLayoutUpdate?.Abort();
            placementSource?.RemoveHook(PlacementWindowMessage);
            captionRefresh?.Stop();
            captionExposure?.Stop();
            captionLens?.Dispose();
        };
    }

    private Border BuildWindowCaption()
    {
        var caption = new Border { Height = CaptionHeight, BorderThickness = new Thickness(0, 0, 0, 1) };
        caption.SetResourceReference(Border.BackgroundProperty, "Caption");
        caption.SetResourceReference(Border.BorderBrushProperty, "Line");
        var content = new DockPanel();
        captionContent = content;
        var layers = new Grid();
        captionReflection = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        layers.Children.Add(captionReflection);
        layers.Children.Add(content);
        caption.Child = layers;
        var reserve = new FrameworkElement { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        systemCaptionSpace = reserve;
        DockPanel.SetDock(reserve, Dock.Right);
        content.Children.Add(reserve);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, ResizeBorder, 0) };
        fallbackCaptionButtons = controls;
        DockPanel.SetDock(controls, Dock.Right);
        minimizeCaptionButton = CaptionButton("Minimize", "M1,6 L11,6", () => SystemCommands.MinimizeWindow(this));
        maximizeCaptionButton = CaptionButton("Maximize", "M1,1 L11,1 11,11 1,11 Z", () =>
            ToggleMaximize());
        maximizeCaptionGlyph = (Path)maximizeCaptionButton.Content;
        closeCaptionButton = CaptionButton("Close Mercury", "M1,1 L11,11 M11,1 L1,11", Close, close: true);
        controls.Children.Add(minimizeCaptionButton);
        controls.Children.Add(maximizeCaptionButton);
        controls.Children.Add(closeCaptionButton);
        content.Children.Add(controls);
        return caption;
    }

    private void PlaceTitleToolbar(bool native)
    {
        if (captionContent is null) return;
        if (native)
        {
            captionContent.Children.Remove(TitleToolbar);
            NativeNavigation.Child = TitleToolbar;
        }
        else
        {
            NativeNavigation.Child = null;
            captionContent.Children.Add(TitleToolbar);
        }
        NativeNavigation.Visibility = VisibleWhen(native);
    }

    private Button CaptionButton(string title, string geometry, Action action, bool close = false)
    {
        var glyph = new Path
        {
            Data = Geometry.Parse(geometry), Width = 11, Height = 11,
            Stretch = Stretch.Uniform, StrokeThickness = 1,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, IsHitTestVisible = false
        };
        glyph.SetResourceReference(Shape.StrokeProperty, "Ink");
        var button = new Button
        {
            Width = FallbackCaptionWidth, Height = CaptionHeight - 1, Content = glyph, ToolTip = title,
            Tag = close ? "Close" : null
        };
        button.SetResourceReference(StyleProperty, "CaptionButton");
        AutomationProperties.SetName(button, title);
        WindowChrome.SetIsHitTestVisibleInChrome(button, true);
        button.Click += (_, _) => action();
        return button;
    }

    private void ConfigureWindowFrame(bool native)
    {
        if (windowCaption is null) return;
        var alreadyConfigured = WindowChrome.GetWindowChrome(this) is not null;
        if (nativeWindowFrame == native && (native || alreadyConfigured)) return;
        nativeWindowFrame = native;
        PlaceTitleToolbar(native);
        var handle = new WindowInteropHelper(this).Handle;
        NativeRect before = default;
        var preserveBounds = handle != IntPtr.Zero && GetWindowRect(handle, out before) && WindowState == WindowState.Normal;
        WindowStyle = WindowStyle.SingleBorderWindow;
        WindowChrome.SetWindowChrome(this, native ? null : new WindowChrome
        {
            CaptionHeight = CaptionHeight - ResizeBorder, ResizeBorderThickness = new Thickness(ResizeBorder),
            CornerRadius = new CornerRadius(0), GlassFrameThickness = new Thickness(0), UseAeroCaptionButtons = false
        });
        AttachPlacementHook();
        windowCaption.Visibility = native ? Visibility.Collapsed : Visibility.Visible;
        ApplyCaptionMaterial();
        if (preserveBounds)
            SetWindowPos(handle, IntPtr.Zero, before.Left, before.Top, before.Right - before.Left, before.Bottom - before.Top,
                PreserveZOrderAndActivation | RecalculateFrame);
        UpdateCaptionState();
        UpdateChromeLayout();
    }

    private void AttachPlacementHook()
    {
        if (placementSource is null) return;
        // HwndSource runs the most recently attached hook first.
        placementSource.RemoveHook(PlacementWindowMessage);
        placementSource.AddHook(PlacementWindowMessage);
    }

    private void ApplyCaptionMaterial()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || windowCaption is null) return;
        var chrome = WindowChrome.GetWindowChrome(this);
        var dwmCaptions = chrome is not null && SystemParameters.IsGlassEnabled &&
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
        var useMaterial = dwmCaptions && !highContrast && useTransparency;
        captionMaterial = useMaterial;
        systemCaptions = dwmCaptions && !captionMaterial;
        WindowAppearance.DisableSystemBackdrop(hwnd);
        windowCaption.SetResourceReference(Border.BackgroundProperty, captionMaterial ? "CaptionMaterial" : "Caption");
        FilesPane.SetResourceReference(Border.BackgroundProperty, captionMaterial ? "SidebarMaterial" : "Sidebar");
        InspectPane.SetResourceReference(Border.BackgroundProperty, captionMaterial ? "SidebarMaterial" : "Sidebar");
        WorkspaceTabs.SetResourceReference(Border.BackgroundProperty, "ToolbarMaterial");
        UpdateChromeLayout();
        QueueCaptionRefraction();
    }

    private void QueueChromeLayout()
    {
        if (frameLayoutUpdate?.Status == DispatcherOperationStatus.Pending) return;
        frameLayoutUpdate = Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(UpdateChromeLayout));
    }

    private void UpdateChromeLayout()
    {
        if (windowShell is null) return;
        var chrome = WindowChrome.GetWindowChrome(this);
        var insets = new Thickness();
        if (chrome is not null && WindowState == WindowState.Maximized && placementSource?.CompositionTarget is { } target)
        {
            var handle = placementSource.Handle;
            var origin = new NativePoint();
            if (GetClientRect(handle, out var client) && ClientToScreen(handle, ref origin))
            {
                // A maximized resizable HWND still extends past the work area. WPF clips its region
                // there, so keep the actual controls and body inside that same visible rectangle.
                var work = MonitorInformation(MonitorFromWindow(handle, NearestMonitor)).Work;
                var transform = target.TransformFromDevice;
                insets = new Thickness(
                    Math.Max(0, work.Left - origin.X) * transform.M11,
                    Math.Max(0, work.Top - origin.Y) * transform.M22,
                    Math.Max(0, origin.X + client.Right - work.Right) * transform.M11,
                    Math.Max(0, origin.Y + client.Bottom - work.Bottom) * transform.M22);
            }
        }

        windowShell.Margin = insets;
        if (chrome is not null)
        {
            chrome.CaptionHeight = CaptionHeight + insets.Top - ResizeBorder;
            chrome.UseAeroCaptionButtons = systemCaptions;
            chrome.ResizeBorderThickness = new Thickness(ResizeBorder);
            chrome.GlassFrameThickness = systemCaptions ? new Thickness(0, CaptionHeight + insets.Top, 0, 0) : new Thickness(0);
        }
        if (systemCaptionSpace is { } reserve)
        {
            reserve.Width = systemCaptions ? SystemCaptionWidth(insets.Right) : 0;
            reserve.Visibility = VisibleWhen(systemCaptions);
        }
        if (fallbackCaptionButtons is { } fallback) fallback.Visibility = VisibleWhen(!systemCaptions);
        if (ready) ArrangeWorkspaceToolbar();
    }

    private double SystemCaptionWidth(double rightInset)
    {
        if (placementSource?.CompositionTarget is not { } target || WindowState == WindowState.Minimized)
            return DefaultSystemCaptionWidth;
        var hwnd = placementSource.Handle;
        var origin = new NativePoint();
        if (!GetWindowRect(hwnd, out var window) || !GetClientRect(hwnd, out var client) || !ClientToScreen(hwnd, ref origin) ||
            DwmGetWindowAttribute(hwnd, 5, out var buttons, Marshal.SizeOf<NativeRect>()) != 0 ||
            buttons.Left <= 0 || buttons.Right <= buttons.Left || buttons.Right > window.Right - window.Left)
            return DefaultSystemCaptionWidth;
        return Math.Max(0, Math.Ceiling((origin.X + client.Right - window.Left - buttons.Left) * target.TransformFromDevice.M11 - rightInset)) + 5;
    }

    private void UpdateCaptionState()
    {
        if (maximizeCaptionButton is null || maximizeCaptionGlyph is null) return;
        var maximized = WindowState == WindowState.Maximized;
        maximizeCaptionGlyph.Data = Geometry.Parse(maximized ? "M3,1 L11,1 11,9 M1,3 L9,3 9,11 1,11 Z" : "M1,1 L11,1 11,11 1,11 Z");
        var title = maximized ? "Restore window" : "Maximize";
        maximizeCaptionButton.ToolTip = title;
        AutomationProperties.SetName(maximizeCaptionButton, title);
    }

    private void ToggleMaximize()
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void RestoreWindowBounds()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || restoredWindow) return;
        restoringWindow = true;
        try
        {
            var saved = normalWindowBounds;
            IntPtr monitor;
            if (saved is not null)
            {
                var rect = new NativeRect { Left = saved.X, Top = saved.Y,
                    Right = (int)Math.Clamp((long)saved.X + Math.Max(1, saved.Width), int.MinValue, int.MaxValue),
                    Bottom = (int)Math.Clamp((long)saved.Y + Math.Max(1, saved.Height), int.MinValue, int.MaxValue) };
                monitor = MonitorFromRect(ref rect, NearestMonitor);
            }
            else
            {
                GetCursorPos(out var point);
                monitor = MonitorFromPoint(point, NearestMonitor);
            }
            var info = MonitorInformation(monitor);
            var dpi = Math.Max(96u, GetDpiForWindow(handle)) / 96d;
            var fit = WindowPlacementGeometry.Fit(saved, info.Work.Bounds, (int)Math.Ceiling(MinWidth * dpi), (int)Math.Ceiling(MinHeight * dpi));
            SetWindowPos(handle, IntPtr.Zero, fit.X, fit.Y, fit.Width, fit.Height, PreserveZOrderAndActivation);
            normalWindowBounds = fit with { Maximized = false };
            restoredWindow = true;
            lastWindowMaximized = fit.Maximized;
            if (fit.Maximized) WindowState = WindowState.Maximized;
        }
        finally { restoringWindow = false; }
    }

    private void RememberNormalWindowBounds()
    {
        if (!restoredWindow || restoringWindow || WindowState != WindowState.Normal || !IsVisible) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero && !IsIconic(handle) && !IsZoomed(handle) && GetWindowRect(handle, out var rect) &&
            rect.Right > rect.Left && rect.Bottom > rect.Top && !WindowPlacementGeometry.IsMinimizedPlaceholder(rect.Bounds))
            normalWindowBounds = rect.Bounds;
    }

    private void SaveWindowBounds(object? sender, CancelEventArgs e)
    {
        if (isolated || !restoredWindow) return;
        RememberNormalWindowBounds();
        if (normalWindowBounds is not { } bounds) return;
        try
        {
            Directory.CreateDirectory(App.SettingsFolder);
            LocalFiles.Write(PlacementPath, bounds with { Maximized = lastWindowMaximized });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status($"Window position could not be remembered. {ex.Message}", error: true);
        }
    }

    private void KeepWindowOnMonitor()
    {
        if (WindowState != WindowState.Normal || !restoredWindow) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var rect)) return;
        var work = MonitorInformation(MonitorFromWindow(handle, NearestMonitor)).Work.Bounds;
        var dpi = Math.Max(96u, GetDpiForWindow(handle)) / 96d;
        var fit = WindowPlacementGeometry.Fit(rect.Bounds, work, (int)Math.Ceiling(MinWidth * dpi), (int)Math.Ceiling(MinHeight * dpi));
        if (fit != rect.Bounds)
            SetWindowPos(handle, IntPtr.Zero, fit.X, fit.Y, fit.Width, fit.Height, PreserveZOrderAndActivation);
        RememberNormalWindowBounds();
    }

    private IntPtr PlacementWindowMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message is 0x001A or 0x0320) QueueAppearanceUpdate(); // WM_SETTINGCHANGE, WM_DWMCOLORIZATIONCOLORCHANGED
        if (message == 0x031E) QueueAppearanceUpdate(refreshMaterial: true); // WM_DWMCOMPOSITIONCHANGED
        if (message == 0x007E) // WM_DISPLAYCHANGE: a display was removed or its resolution changed.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(KeepWindowOnMonitor));
        if (!nativeWindowFrame && (WindowState == WindowState.Maximized || systemCaptions) &&
            message is 0x0047 or 0x007E or 0x02E0) // WM_WINDOWPOSCHANGED, WM_DISPLAYCHANGE, WM_DPICHANGED
            QueueChromeLayout();
        if (nativeWindowFrame || systemCaptions ||
            maximizeCaptionButton is not { IsVisible: true, IsEnabled: true } button)
            return IntPtr.Zero;

        if (message == 0x0084 && IsLoaded) // WM_NCHITTEST, before WindowChrome handles the other caption areas.
        {
            var screen = lParam.ToInt64();
            var point = new Point(unchecked((short)screen), unchecked((short)(screen >> 16)));
            if (HitsCaptionButton(closeCaptionButton, point) || HitsCaptionButton(minimizeCaptionButton, point))
            {
                handled = true;
                return new IntPtr(HitClient);
            }
            if (HitsCaptionButton(button, point))
            {
                handled = true;
                return new IntPtr(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? HitMaximizeButton : HitClient);
            }
        }
        // Windows gets a genuine HTMAXBUTTON for Snap Layouts. WPF owns the visible button,
        // so route the associated non-client click back to our caption command.
        if (message == 0x00A1 && wParam.ToInt32() == HitMaximizeButton) // WM_NCLBUTTONDOWN
        {
            maximizeCaptionPressed = true;
            SetCapture(handle);
            handled = true;
            return IntPtr.Zero;
        }
        if (maximizeCaptionPressed && message is 0x0202 or 0x00A2) // WM_LBUTTONUP, WM_NCLBUTTONUP
        {
            maximizeCaptionPressed = false;
            ReleaseCapture();
            if (GetCursorPos(out var cursor) && HitsCaptionButton(button, new Point(cursor.X, cursor.Y)))
                ToggleMaximize();
            handled = true;
            return IntPtr.Zero;
        }
        if (maximizeCaptionPressed && message is 0x001F or 0x0215) // WM_CANCELMODE, WM_CAPTURECHANGED
        {
            maximizeCaptionPressed = false;
            if (message == 0x001F) ReleaseCapture();
        }
        if (message == 0x00A0 && wParam.ToInt32() == HitMaximizeButton) // WM_NCMOUSEMOVE
        {
            if (!Equals(button.Tag, "NativeHover"))
            {
                button.Tag = "NativeHover";
                var tracking = new MouseTracking { Size = Marshal.SizeOf<MouseTracking>(), Flags = 0x12, Window = handle };
                TrackMouseEvent(ref tracking);
            }
        }
        else if (message is 0x00A0 or 0x02A2 or 0x0200) // Other non-client area, non-client leave, or client move.
            ClearNativeCaptionHover();
        return IntPtr.Zero;
    }

    private bool HitsCaptionButton(Button? button, Point screen)
    {
        if (button is not { IsVisible: true, IsEnabled: true }) return false;
        var point = button.PointFromScreen(screen);
        var top = WindowState == WindowState.Normal ? ResizeBorder : 0;
        return point.X >= 0 && point.X < button.ActualWidth && point.Y >= top && point.Y < button.ActualHeight;
    }

    private void ClearNativeCaptionHover()
    {
        if (maximizeCaptionButton is { Tag: "NativeHover" } button)
            button.Tag = null;
    }

    private static MonitorInfo MonitorInformation(IntPtr monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(monitor, ref info)) return info;
        // This fallback is only reached if Windows cannot supply a monitor during a display change.
        info.Work = info.Monitor = new NativeRect { Left = 0, Top = 0, Right = 1024, Bottom = 720 };
        return info;
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly WindowBounds Bounds => new(Left, Top, Right - Left, Bottom - Top);
    }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseTracking { public int Size; public uint Flags; public IntPtr Window; public uint HoverTime; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsZoomed(IntPtr window);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeRect value, int size);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref NativeRect rect, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TrackMouseEvent(ref MouseTracking tracking);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
