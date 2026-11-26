using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Foldwell.Search;

internal partial class SearchWindow : Window
{
    private readonly SearchProfile profile;
    private readonly Tools tools;
    private readonly Func<string> workspace;
    private readonly Func<string> intelligenceWorkspace;
    private readonly Func<bool> reduceMotion;
    private readonly SearchCatalog catalog = new();
    private readonly SemaphoreSlim catalogGate = new(1);
    private readonly SemaphoreSlim fileGate = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer lostFocus = new() { Interval = TimeSpan.FromMilliseconds(65) };
    private readonly DispatcherTimer focusRetry = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
    private CancellationTokenSource? session;
    private CancellationTokenSource? queryWork;
    private SearchItem[] snapshot = [];
    private string? snapshotRoot;
    private SearchOptions? snapshotOptions;
    private long snapshotTime;
    private bool warming;
    private readonly Dictionary<string, ImageSource?> icons = new(StringComparer.OrdinalIgnoreCase);
    private (Row[] Rows, CancellationToken Token)? iconBatch;
    private bool readingIcons;
    private string? findQuery;
    private string? renderedInput;
    private readonly Dictionary<string, (SearchItem[] Items, DateTimeOffset Time)> fileResults = new(StringComparer.OrdinalIgnoreCase);
    private enum OverlayState { Hidden, Open, Closing }
    private OverlayState state;
    private bool active => state == OverlayState.Open;
    private bool dragging, executing, initialized;
    private bool catalogReady, applicationsReady, manualSelection, pendingEnter;
    private bool suppressInput;
    private bool reducedMotion;
    private readonly DesktopLens lens;
    private readonly bool qaScreen;
    private nint previousForeground;
    private nint hwnd;
    private ScrollViewer? wheelViewer;
    private long wheelFrame;
    private TimeSpan? previousWheelRender;
    private readonly List<double> wheelFrameTimes = new(64);
    private bool needsInputFocus;
    private double wheelTarget;
    private double haloX = double.NaN;
    private (bool HighContrast, bool Dark)? appearanceApplied;
    private long activationStarted;
    private bool coldOpen;
    private bool translucent;
    internal bool IsPrepared { get; private set; }
    internal long ToggleTimestamp { get; private set; }

    internal SearchWindow(SearchProfile profile, Func<ToolRequest, Task<ToolResult>> openWorkspace,
        Func<LauncherAction, Task<ToolResult>> control, Func<string> workspace, Func<bool> reduceMotion, Action hidden, bool qaScreen,
        Func<string>? intelligenceWorkspace = null, Func<string, string, string, Task<string?>>? saveAssistantNote = null)
    {
        this.profile = profile;
        this.workspace = workspace;
        this.intelligenceWorkspace = intelligenceWorkspace ?? workspace;
        this.saveAssistantNote = saveAssistantNote;
        this.reduceMotion = reduceMotion;
        this.qaScreen = qaScreen;
        tools = new(openWorkspace, control, workspace, () => snapshot, profile);
        InitializeComponent();
        Resources["AskGlyph"] = Geometry.Parse(MercuryMaterial.AskGlyph);
        Resources["CloseGlyph"] = Geometry.Parse(MercuryMaterial.CloseGlyph);
        lens = new(Capsule, LiveGlass, ResultPanel, PanelGlass);
        InitializeModes();
        initialized = true;
        FocusManager.SetFocusedElement(this, Input);
        Activated += (_, _) =>
        {
            if (!needsInputFocus) return;
            var opening = session;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (needsInputFocus && opening == session) FocusSearchInput();
            }, DispatcherPriority.Input);
        };
        focusRetry.Tick += (_, _) => FocusSearchInput();
        Deactivated += (_, _) => { if (!dragging && active) lostFocus.Start(); };
        lostFocus.Tick += (_, _) =>
        {
            lostFocus.Stop();
            if (!dragging && active && SearchGlass.Foreground != hwnd) Dismiss(restoreFocus: false);
        };
        SizeChanged += (_, _) => { if (active && !dragging) UpdateBounds(); };
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(() =>
        {
            if (!active || dragging) return;
            UpdateBounds();
            SetPanelWidth();
            RefreshResults(includeWindows: true, preserveSelection: true);
        }, DispatcherPriority.Loaded);
        PreviewKeyDown += HandleKeys;
        IsVisibleChanged += (_, _) => { if (!IsVisible) hidden(); };
        Closing += (_, e) =>
        {
            if (!IsVisible || Application.Current is not SearchApp { KeepsSearchResident: true }) return;
            e.Cancel = true;
            _ = Dispatcher.InvokeAsync(() => { if (IsVisible) Dismiss(immediate: true); });
        };
        Closed += (_, _) => { lifetime.Cancel(); lostFocus.Stop(); StopInputFocus(); CancelWork(); ClearClipboard(); lens.Dispose(); };
    }

    private void CloseSearchClicked(object sender, RoutedEventArgs e) => Dismiss(immediate: true);

    private nint QaMessage(nint window, int message, nint wparam, nint lparam, ref bool handled)
    {
        if (message != 0x8011) return 0;
        handled = true;
        var expose = wparam == 1;
        if (!lens.ExposeForScreenshot(expose)) return 0;
        if (expose) CaretHalo.BeginAnimation(OpacityProperty, null);
        else { haloX = double.NaN; UpdateHalo(); }
        return 1;
    }

    internal void Prepare()
    {
        if (IsPrepared) return;
        var start = Stopwatch.GetTimestamp();
        hwnd = new WindowInteropHelper(this).EnsureHandle();
        if (qaScreen) HwndSource.FromHwnd(hwnd)?.AddHook(QaMessage);
        ApplyAppearance();
        ResultPanel.Visibility = Visibility.Visible;
        Navigation.Visibility = Visibility.Visible;
        Surface.Measure(new Size(Math.Max(1, Width - Surface.Margin.Left - Surface.Margin.Right), double.PositiveInfinity));
        Input.ApplyTemplate();
        IsPrepared = true;
        SearchDiagnostics.Stage("WPF hidden HWND and layout", start);
    }

    internal async void WarmResources()
    {
        if (warming || lifetime.IsCancellationRequested) return;
        warming = true;
        try
        {
            if (!active && profile.Options.Translucent && !SystemParameters.HighContrast) lens.Prepare();
            var root = workspace();
            var options = profile.Options;
            if (snapshotRoot != root || snapshotOptions?.Services != options.Services || snapshotTime == 0 ||
                Stopwatch.GetElapsedTime(snapshotTime) >= TimeSpan.FromSeconds(30))
            {
                await RefreshCatalog(lifetime.Token);
                if (!active && !lifetime.IsCancellationRequested)
                {
                    var now = DateTimeOffset.UtcNow;
                    var frequent = await Task.Run(() => snapshot.Where(item => item.Action is OpenApplication)
                        .OrderByDescending(item => profile.Frequency(item.Id, now)).Take(20).ToArray(), lifetime.Token);
                    foreach (var item in frequent)
                    {
                        if (active || lifetime.IsCancellationRequested) break;
                        await ReadIcons([new(new(item, 0, 0), null)], lifetime.Token);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        finally { warming = false; }
    }

    internal bool Toggle(long received = 0, bool cold = false)
    {
        ToggleTimestamp = Stopwatch.GetTimestamp();
        lostFocus.Stop();
        if (active) { Dismiss(); return false; }
        SuspendAssistant();
        activationStarted = received == 0 ? ToggleTimestamp : received;
        coldOpen = cold;
        Prepare();
        var foreground = SearchGlass.Foreground;
        if (foreground != hwnd) previousForeground = foreground;
        if (qaScreen) SearchDiagnostics.Log("Information", "Focus QA", $"Captured {previousForeground:X}");
        lens.Dispose();
        CancelWork();
        session = new();
        ResultPanel.BeginAnimation(WidthProperty, null);
        ResultPanel.Visibility = Visibility.Collapsed;
        state = OverlayState.Open;
        needsInputFocus = true;
        FocusManager.SetFocusedElement(this, Input);
        reducedMotion = reduceMotion();
        ApplyAppearance();
        Topmost = true;
        SearchGlass.Position(this, profile.Options.Position, keepCurrent: false);
        ChangeMode(SearchMode.Universal, opening: true);
        Animate(opening: true);
        CompositionTarget.Rendering += FirstRender;
        if (!IsVisible) Show();
        SearchDiagnostics.Stage(cold ? "Cold visible HWND" : "Warm visible HWND", activationStarted);
        SearchGlass.Focus(hwnd);
        FocusSearchInput();
        if (needsInputFocus) focusRetry.Start();
        return true;
    }

    private void FirstRender(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= FirstRender;
        var label = coldOpen ? "Cold" : "Warm";
        SearchDiagnostics.RecordActivation(coldOpen, Stopwatch.GetElapsedTime(activationStarted).TotalMilliseconds);
        SearchDiagnostics.Stage($"{label} first WPF render", activationStarted);
        var opening = session;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!active || session != opening) return;
            if (translucent) lens.Start(hwnd, activationStarted);
        }, DispatcherPriority.Background);
    }

    private void ApplyAppearance()
    {
        translucent = SearchGlass.Apply(this, profile.Options.Translucent);
        var highContrast = SystemParameters.HighContrast;
        var dark = MercuryMaterial.SystemDark;
        if (appearanceApplied != (highContrast, dark))
        {
            appearanceApplied = (highContrast, dark);
            Resources["SearchText"] = highContrast ? SystemColors.WindowTextBrush : MercuryMaterial.Solid(MercuryMaterial.Ink(dark));
            Resources["SearchMuted"] = highContrast ? SystemColors.WindowTextBrush : MercuryMaterial.Solid(MercuryMaterial.Muted(dark));
            Resources["SearchSelection"] = highContrast ? SystemColors.ControlLightBrush :
                MercuryMaterial.Solid(dark ? Color.FromArgb(0x61, 0x75, 0x75, 0x75) : MercuryMaterial.Selected(false));
            Resources["SearchHover"] = highContrast ? SystemColors.ControlLightBrush :
                MercuryMaterial.Solid(dark ? Color.FromArgb(0x26, 0xE2, 0xE2, 0xE2) : MercuryMaterial.Hover(false));
            Resources["SearchPressed"] = highContrast ? SystemColors.ControlDarkBrush : MercuryMaterial.Solid(MercuryMaterial.Pressed(dark));
            Resources["SearchRim"] = highContrast ? SystemColors.WindowTextBrush : MercuryMaterial.Rim(dark);
            Resources["SearchCapsuleRim"] = highContrast ? SystemColors.WindowTextBrush : MercuryMaterial.CapsuleRim(dark);
            Resources["PanelFace"] = highContrast ? SystemColors.WindowBrush : dark ?
                MercuryMaterial.Solid(Color.FromArgb(0xF5, 0x1C, 0x1C, 0x1C)) :
                MercuryMaterial.NavigationBrush(MercuryMaterial.Base(dark), dark, 255);
            Glass.Background = highContrast ? SystemColors.WindowBrush : MercuryMaterial.Capsule(dark);
            LiveGlass.Opacity = dark ? .76 : .12;
            PanelGlass.Opacity = dark ? .48 : .09;
            Shadow.Visibility = highContrast ? Visibility.Hidden : Visibility.Visible;
            Recess.Visibility = highContrast ? Visibility.Hidden : Visibility.Visible;
        }
        if (!translucent) SearchDiagnostics.Renderer = highContrast ? "Solid glass · high contrast" : "Solid glass · transparency disabled";
    }

    private void FocusSearchInput()
    {
        if (!active || !needsInputFocus) return;
        var foreground = SearchGlass.Foreground;
        if (foreground != hwnd && (foreground == previousForeground || foreground == 0))
            SearchGlass.Focus(hwnd);
        if (SearchGlass.Foreground == hwnd)
        {
            Keyboard.Focus(Input);
            if (Input.IsKeyboardFocused)
            {
                StopInputFocus();
                UpdateHalo();
                SearchDiagnostics.Stage(coldOpen ? "Cold input ready" : "Warm input ready", activationStarted);
                SearchDiagnostics.Log("Information", "Overlay",
                    $"Input focused after {Stopwatch.GetElapsedTime(ToggleTimestamp).TotalMilliseconds:F1} ms");
                return;
            }
        }

        // The shell can finish activating its windows after delivering the shortcut.
        // Retry only during opening, and never retake focus from a different app.
        if (Stopwatch.GetElapsedTime(ToggleTimestamp) >= TimeSpan.FromMilliseconds(180) ||
            (foreground != hwnd && foreground != previousForeground && foreground != 0))
        {
            StopInputFocus();
            SearchDiagnostics.Log("Warning", "Overlay", "Search opened without keyboard focus");
        }
    }

    private void StopInputFocus()
    {
        needsInputFocus = false;
        focusRetry.Stop();
    }

    private async Task RefreshCatalog(CancellationToken token)
    {
        var root = workspace();
        if (snapshotRoot is not null && !string.Equals(root, snapshotRoot, StringComparison.OrdinalIgnoreCase))
        {
            snapshot = snapshot.Where(item => item.Kind == SearchKind.Application).ToArray();
            catalogReady = false;
        }
        var options = profile.Options;
        try
        {
            await catalogGate.WaitAsync(token);
            try
            {
                var refreshed = await Task.Run(() => catalog.Build(root, options, token), token);
                token.ThrowIfCancellationRequested();
                snapshot = refreshed;
                snapshotRoot = root;
                snapshotTime = Stopwatch.GetTimestamp();
                snapshotOptions = options;
                catalogReady = applicationsReady = true;
            }
            finally { catalogGate.Release(); }
            if (!token.IsCancellationRequested && active && !executing && mode != SearchMode.Clipboard &&
                (mode != SearchMode.Universal || Input.Text.Trim().Length > 0) &&
                Results.SelectedItem is not Row { Ranked.Item.Action: MoveFile { Confirmed: true } })
                RefreshResults(includeWindows: true, preserveSelection: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or InvalidOperationException or System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            SearchDiagnostics.Log("Warning", "Index refresh", error.GetType().Name);
            if (active && !token.IsCancellationRequested && mode != SearchMode.Clipboard)
            {
                catalogReady = true;
                applicationsReady = true;
                pendingEnter = false;
                if (Results.Items.Count == 0 && Apps.Items.Count == 0 && (mode != SearchMode.Universal || Input.Text.Length > 0))
                    Status("Some local sources could not be read.");
            }
        }
    }

    internal void Dismiss(bool immediate = false, bool restoreFocus = true)
    {
        if (state == OverlayState.Hidden || state == OverlayState.Closing && !immediate) return;
        state = OverlayState.Closing;
        CompositionTarget.Rendering -= FirstRender;
        lostFocus.Stop();
        StopInputFocus();
        CancelWork();
        StopWheel();
        ClearClipboard();
        CaretHalo.BeginAnimation(OpacityProperty, null);
        lens.Pause();
        if (restoreFocus)
        {
            var sent = SearchGlass.Focus(previousForeground);
            SearchDiagnostics.Log(sent ? "Information" : "Warning", "Overlay", $"Previous focus request accepted {sent}");
            if (qaScreen) SearchDiagnostics.Log("Information", "Focus QA", $"Restored {previousForeground:X}");
        }
        if (immediate || reducedMotion || !IsVisible)
        {
            Surface.BeginAnimation(OpacityProperty, null);
            FinishDismissal();
        }
        else Animate(opening: false);
    }

    private void FinishDismissal()
    {
        if (state != OverlayState.Closing) return;
        state = OverlayState.Hidden;
        Hide();
        Topmost = false;
        lens.Dispose();
    }

    private void CancelWork()
    {
        CancelQuery();
        iconBatch = null;
        session?.Cancel();
        session?.Dispose();
        session = null;
    }

    private void Animate(bool opening)
    {
        Surface.BeginAnimation(OpacityProperty, null);
        RevealScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        RevealScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        if (reducedMotion) return;
        var duration = TimeSpan.FromMilliseconds(opening ? 100 : 95);
        var ease = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn };
        var fade = new DoubleAnimation(opening ? .83 : 1, opening ? 1 : 0, duration) { EasingFunction = ease };
        if (!opening) fade.Completed += (_, _) => FinishDismissal();
        Surface.BeginAnimation(OpacityProperty, fade);
        var scale = new DoubleAnimation(opening ? .984 : 1, opening ? 1 : .99, duration) { EasingFunction = ease };
        RevealScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        RevealScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    private void QueryChanged(object sender, TextChangedEventArgs e)
    {
        if (!initialized || suppressInput) return;
        UpdateHalo();
        findQuery = null;
        manualSelection = false;
        pendingEnter = false;
        RefreshResults(includeWindows: true);
    }

    private void CaretChanged(object sender, RoutedEventArgs e) => UpdateHalo();

    private void UpdateHalo()
    {
        if (!initialized) return;
        var caret = Input.GetRectFromCharacterIndex(Input.CaretIndex);
        var visible = active && Input.IsKeyboardFocused && Input.SelectionLength == 0 && !SystemParameters.HighContrast &&
            !caret.IsEmpty && caret.X >= 0 && caret.X < Input.ActualWidth - 1;
        if (!visible)
        {
            CaretHalo.Visibility = Visibility.Collapsed;
            CaretHalo.BeginAnimation(OpacityProperty, null);
            Input.SetResourceReference(TextBox.CaretBrushProperty, "SearchText");
            haloX = double.NaN;
            return;
        }
        if (haloX == caret.X && CaretHalo.Visibility == Visibility.Visible) return;
        haloX = caret.X;
        HaloPosition.X = caret.X;
        Input.CaretBrush = Brushes.Transparent;
        CaretHalo.Visibility = Visibility.Visible;
        CaretHalo.BeginAnimation(OpacityProperty, null);
        var interval = GetCaretBlinkTime();
        if (reducedMotion || interval is 0 or uint.MaxValue) return;
        var halfCycle = TimeSpan.FromMilliseconds(interval);
        var cycle = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        cycle.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        cycle.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(halfCycle * .72)));
        cycle.KeyFrames.Add(new EasingDoubleKeyFrame(.18, KeyTime.FromTimeSpan(halfCycle), new QuadraticEase()));
        cycle.KeyFrames.Add(new DiscreteDoubleKeyFrame(.18, KeyTime.FromTimeSpan(halfCycle * 1.62)));
        cycle.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(halfCycle * 2), new QuadraticEase()));
        CaretHalo.BeginAnimation(OpacityProperty, cycle);
    }

    [DllImport("user32.dll")] private static extern uint GetCaretBlinkTime();

    private async void RefreshResults(bool includeWindows, bool preserveSelection = false)
    {
        CancelQuery();
        var text = Input.Text.Trim();
        var queryStarted = Stopwatch.GetTimestamp();
        Hint.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultCaption.Visibility = Visibility.Collapsed;
        if (!active || session is null) return;
        if (!preserveSelection) renderedInput = null;
        var isDefault = mode == SearchMode.Universal && text.Length == 0;
        Navigation.Visibility = isDefault ? Visibility.Visible : Visibility.Collapsed;
        if (isDefault)
        {
            StopWheel();
            Results.ItemsSource = null;
            Results.Visibility = Visibility.Collapsed;
            ResultStatus.Visibility = Visibility.Collapsed;
            SetPanelWidth();
            ShowPanel();
            return;
        }
        if (mode == SearchMode.Clipboard)
        {
            RenderClipboard(preserveSelection);
            return;
        }
        queryWork = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        var token = queryWork.Token;
        var requestedMode = mode;
        if (requestedMode == SearchMode.Applications)
        {
            RenderApplications(text, preserveSelection, token);
            return;
        }
        SetPanelWidth();
        try
        {
            if (requestedMode == SearchMode.Files && text.Length == 0)
            {
                var recent = recentFiles.Length > 0 ? recentFiles :
                    snapshot.Where(item => item.Action is OpenPath path && !path.Folder)
                        .OrderByDescending(item => item.Modified).Take(30).ToArray();
                ResultCaption.Text = recentFiles.Length > 0 ? "Recent files" : "Recently modified";
                ResultCaption.Visibility = recent.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                SetPanelWidth();
                RenderList(recent.Select(item => new RankedItem(item, 0, 0)).ToArray(), preserveSelection,
                    catalogReady ? "No recent files found. Type a name to search." : "Loading recent files…", token);
                return;
            }
            var parsed = requestedMode == SearchMode.Universal && findQuery is null ? Tools.Parse(text) : null;
            var query = requestedMode == SearchMode.Files ? text : findQuery ?? Tools.LookupText(text);
            var baseItems = requestedMode == SearchMode.Files || findQuery is not null
                ? snapshot.Concat(recentFiles).Where(item => item.Kind is SearchKind.File or SearchKind.Folder)
                    .DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
                : catalogReady ? snapshot : snapshot.Concat(Tools.BuiltIns);
            var includeIndex = includeWindows && (parsed is null || parsed.Action is OpenPath) && query.Length >= 2;
            if (includeIndex && fileResults.TryGetValue(query, out var cached) && DateTimeOffset.UtcNow - cached.Time < TimeSpan.FromSeconds(15))
            {
                await Render(baseItems, query, parsed, preserveSelection, "No matching results", token, cached.Items, queryStarted);
                return;
            }
            await Render(baseItems, query, parsed, preserveSelection,
                includeIndex ? "Searching local sources…" : "No matching results", token, queryStarted: queryStarted);
            token.ThrowIfCancellationRequested();
            if (includeIndex) await QueryFiles(query, parsed, baseItems, token, queryStarted);
        }
        catch (OperationCanceledException) { }
    }

    private async Task QueryFiles(string query, SearchItem? parsed, IEnumerable<SearchItem> baseItems, CancellationToken token,
        long queryStarted)
    {
        try
        {
            await Task.Delay(22, token);
            await fileGate.WaitAsync(token);
            (SearchItem[] Items, string Status, double Milliseconds) result;
            try { result = await Task.Run(() => WindowsCatalog.IndexedFiles(SearchRanker.Normalize(query), token), token); }
            finally { fileGate.Release(); }
            if (!active || executing || token.IsCancellationRequested) return;
            SearchDiagnostics.Metrics = SearchDiagnostics.Metrics with
            {
                WindowsResults = result.Items.Length, WindowsMs = result.Milliseconds, WindowsStatus = result.Status
            };
            if (result.Status == "Available")
            {
                if (fileResults.Count >= 32) fileResults.Remove(fileResults.MinBy(entry => entry.Value.Time).Key);
                fileResults[query] = (result.Items, DateTimeOffset.UtcNow);
            }
            await Render(baseItems, query, parsed, preserveSelection: true,
                result.Status == "Available" ? "No matching results" : "Windows Search is unavailable.", token, result.Items, queryStarted);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or InvalidOperationException or System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            SearchDiagnostics.Log("Warning", "Windows Search", error.GetType().Name);
            if (!token.IsCancellationRequested && active && Results.Items.Count == 0) Status("Windows Search is unavailable.");
        }
    }

    private async Task Render(IEnumerable<SearchItem> source, string query, SearchItem? command, bool preserveSelection,
        string emptyMessage, CancellationToken token, SearchItem[]? indexed = null, long queryStarted = 0)
    {
        var limit = mode == SearchMode.Files ? 80 : 32;
        var (ranked, rankMs) = await Task.Run(() =>
        {
            var watch = Stopwatch.StartNew();
            if (indexed is not null)
            {
                var index = indexed.ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
                source = source.Select(item => index.TryGetValue(item.Id, out var entry) && entry.Content.Length > 0
                        ? item with { Content = entry.Content, Detail = entry.Detail } : item)
                    .Concat(indexed).DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase);
            }
            var matches = SearchRanker.Rank(source, query, profile, limit);
            if (command is not null)
                matches = matches.Where(item => item.Item.Id != command.Id).Prepend(new(command, 650, 0)).Take(limit).ToArray();
            return (matches, watch.Elapsed.TotalMilliseconds);
        }, token);
        token.ThrowIfCancellationRequested();
        if (!active || executing) return;
        SearchDiagnostics.Metrics = SearchDiagnostics.Metrics with
        {
            RankMs = rankMs,
            RankSummary = string.Join(Environment.NewLine, ranked.Take(12).Select(item =>
                $"{item.Title} · {item.Item.Kind} · {item.Match} · base {item.Relevance} · category {item.Category} · query {item.QueryAffinity} · prefix {item.PrefixAffinity} · decayed frequency {item.Frequency} · skips −{item.Skips} · total {item.Score}"))
        };
        RenderList(ranked, preserveSelection, emptyMessage, token);
        if (qaScreen && queryStarted != 0) SearchDiagnostics.Stage(indexed is null ? "Local query to list update" : "Windows indexed query to list update", queryStarted);
    }

    private void RenderList(RankedItem[] ranked, bool preserveSelection, string emptyMessage, CancellationToken token)
    {
        var selected = preserveSelection && manualSelection ? (Results.SelectedItem as Row)?.Ranked.Item.Id : null;
        if (!Results.Items.OfType<Row>().Select(row => row.Ranked.Item).SequenceEqual(ranked.Select(item => item.Item)))
        {
            StopWheel();
            Results.ItemsSource = ranked.Select(item => new Row(item, icons.GetValueOrDefault(item.Item.Id))).ToArray();
            Results.SelectedIndex = selected is null ? 0 : Math.Max(0, Array.FindIndex(ranked, item => item.Item.Id == selected));
        }
        else if (selected is null && ranked.Length > 0) Results.SelectedIndex = 0;
        renderedInput = Input.Text;
        Results.Visibility = ranked.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (ranked.Length == 0)
        {
            Status(emptyMessage);
            return;
        }
        ResultStatus.Visibility = Visibility.Collapsed;
        ShowPanel();
        if (pendingEnter && Results.SelectedItem is Row row && CanSubmit(row))
        {
            pendingEnter = false;
            _ = Execute(row);
            return;
        }
        QueueIcons(Results.Items.OfType<Row>().Take(22).ToArray(), token);
    }

    private void QueueIcons(Row[] rows, CancellationToken token)
    {
        iconBatch = (rows, token);
        if (!readingIcons) _ = ReadIconBatches();
    }

    private async Task ReadIconBatches()
    {
        readingIcons = true;
        try
        {
            while (iconBatch is { } batch)
            {
                iconBatch = null;
                try { await ReadIcons(batch.Rows, batch.Token); }
                catch (OperationCanceledException) { }
            }
        }
        finally { readingIcons = false; }
    }

    private async Task ReadIcons(Row[] items, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var shell = items.Select(row => row.Ranked.Item)
            .Where(item => item.Kind is SearchKind.File or SearchKind.Folder or SearchKind.Application or SearchKind.Setting)
            .DistinctBy(item => item.Id).ToArray();
        var requested = shell.Where(item => !icons.ContainsKey(item.Id)).ToArray();
        SearchDiagnostics.IconHits += shell.Length - requested.Length;
        SearchDiagnostics.IconMisses += requested.Length;
        if (requested.Length > 0)
        {
            var start = Stopwatch.GetTimestamp();
            var images = await Task.Run(() => requested.TakeWhile(_ => !token.IsCancellationRequested).Select(item =>
            {
                try { return (item.Id, Image: WindowsCatalog.Icon(item)); }
                catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException)
                { return (item.Id, Image: null); }
            }).ToArray(), token);
            foreach (var (id, image) in images)
            {
                if (icons.Count >= 768) icons.Remove(icons.Keys.First());
                icons[id] = image;
            }
            SearchDiagnostics.CachedIcons = icons.Values.Count(image => image is not null);
            SearchDiagnostics.Stage($"Shell icon extraction ({images.Length})", start);
        }
        if (!active || token.IsCancellationRequested) return;
        foreach (var row in items)
            if (icons.TryGetValue(row.Ranked.Item.Id, out var image)) row.SetIcon(image);
        UpdateSuggestion();
    }

    private void ShowPanel()
    {
        var wasVisible = ResultPanel.Visibility == Visibility.Visible;
        ResultPanel.MaxHeight = PanelHeightLimit;
        ResultPanel.MinHeight = mode == SearchMode.Applications ? Math.Min(390, PanelHeightLimit) : 0;
        ResultPanel.Visibility = Visibility.Visible;
        if (!wasVisible && !reducedMotion)
            ResultPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130))
                { FillBehavior = FillBehavior.Stop });
    }

    private void ResultPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
        var radius = Math.Min(e.NewSize.Height / 2, ResultPanel.CornerRadius.TopLeft);
        ResultPanel.Clip = new RectangleGeometry(new Rect(e.NewSize), radius, radius);
    }

    private void ResultsScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer viewer) return;
        if (e.VerticalChange == 0 && e.ViewportHeightChange == 0) return;
        if (e.VerticalChange != 0) lens.DeferPanel();
        if (mode == SearchMode.Clipboard) ScheduleClipboardPreviews();
        if (mode is SearchMode.Universal or SearchMode.Files && queryWork is { } work)
        {
            var start = Math.Max(0, (int)(viewer.VerticalOffset / 50) - 2);
            QueueIcons(Results.Items.OfType<Row>().Skip(start).Take(18).ToArray(), work.Token);
        }
    }

    private void ScrollWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not DependencyObject control || FindScrollViewer(control) is not { ScrollableHeight: > 0 } viewer) return;
        e.Handled = true;
        var step = Math.Max(1, SystemParameters.WheelScrollLines) * 26d * e.Delta / 120;
        if (reducedMotion || Math.Abs(e.Delta) < 120)
        {
            StopWheel();
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset - step);
            return;
        }
        var initial = wheelViewer is null;
        wheelTarget = Math.Clamp((initial ? viewer.VerticalOffset : wheelTarget) - step, 0, viewer.ScrollableHeight);
        if (!initial) return;
        wheelViewer = viewer;
        wheelFrame = Stopwatch.GetTimestamp();
        previousWheelRender = null;
        wheelFrameTimes.Clear();
        CompositionTarget.Rendering += ScrollFrame;
    }

    private void ScrollFrame(object? sender, EventArgs e)
    {
        if (wheelViewer is not { } viewer) return;
        if (qaScreen && e is RenderingEventArgs rendering && rendering.RenderingTime != previousWheelRender)
        {
            if (previousWheelRender is { } previous) wheelFrameTimes.Add((rendering.RenderingTime - previous).TotalMilliseconds);
            previousWheelRender = rendering.RenderingTime;
        }
        var now = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(wheelFrame, now).TotalSeconds;
        wheelFrame = now;
        wheelTarget = Math.Clamp(wheelTarget, 0, viewer.ScrollableHeight);
        var difference = wheelTarget - viewer.VerticalOffset;
        if (Math.Abs(difference) < 1)
        {
            viewer.ScrollToVerticalOffset(wheelTarget);
            StopWheel();
            return;
        }
        var step = difference * (1 - Math.Exp(-25 * elapsed));
        viewer.ScrollToVerticalOffset(viewer.VerticalOffset + Math.CopySign(Math.Min(Math.Abs(difference), Math.Max(Math.Abs(step), 1)), step));
    }

    private void StopWheel()
    {
        if (wheelViewer is null) return;
        CompositionTarget.Rendering -= ScrollFrame;
        wheelViewer = null;
        if (qaScreen && wheelFrameTimes.Count > 0)
        {
            wheelFrameTimes.Sort();
            SearchDiagnostics.Log("Information", "Performance", $"{mode} scroll · WPF render intervals n={wheelFrameTimes.Count} " +
                $"median {wheelFrameTimes[wheelFrameTimes.Count / 2]:F2} ms · max {wheelFrameTimes[^1]:F2} ms · " +
                $"intervals over 17 ms {wheelFrameTimes.Count(ms => ms > 17)}");
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject visual)
    {
        if (visual is ScrollViewer viewer) return viewer;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(visual, i)) is { } child) return child;
        return null;
    }

    private void Status(string message)
    {
        ResultStatus.Text = message;
        ResultStatus.Visibility = Visibility.Visible;
        ShowPanel();
    }

    private void HandleKeys(object sender, KeyEventArgs e)
    {
        if (!active || !IsKeyboardFocusWithin) return;
        if (HandleModeKeys(e)) return;
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                Dismiss();
                break;
            case Key.Down or Key.Up when Results.Items.Count > 0:
                e.Handled = true;
                StopWheel();
                manualSelection = true;
                var delta = e.Key == Key.Down ? 1 : -1;
                Results.SelectedIndex = (Results.SelectedIndex + delta + Results.Items.Count) % Results.Items.Count;
                Results.ScrollIntoView(Results.SelectedItem);
                break;
            case Key.Enter when !executing && mode == SearchMode.Universal && Input.IsKeyboardFocused &&
                Keyboard.Modifiers == ModifierKeys.Control:
                e.Handled = true;
                OpenAssistant(submit: true, Input.Text);
                break;
            case Key.Enter when !executing && (Input.IsKeyboardFocused || e.OriginalSource is ListBoxItem):
                e.Handled = true;
                Submit();
                break;
        }
    }

    private void ResultClicked(object sender, MouseButtonEventArgs e)
    {
        if (!executing && renderedInput == Input.Text && e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(Results, source) is ListBoxItem { Content: Row row })
        {
            e.Handled = true;
            _ = Execute(row);
        }
    }

    private async Task Execute(Row row)
    {
        if (row.Clip is { } clip)
        {
            if (clipboardWork is not { } work || executing) return;
            executing = true;
            bool? restored;
            try { restored = await ChangeWindowsClipboard(() => WindowsClipboardHistory.Restore(clip), work.Token); }
            finally { executing = false; }
            if (clipboardWork != work || restored is null) return;
            if (restored.Value) Dismiss();
            else Status("Windows could not restore that item. Check it with Win+V.");
            return;
        }
        executing = true;
        var currentSession = session;
        var raw = mode is SearchMode.Applications or SearchMode.Files ? Input.Text.Trim() :
            findQuery ?? Tools.LookupText(Input.Text.Trim());
        var item = row.Ranked.Item;
        var top = (mode == SearchMode.Applications
            ? Apps.Items.OfType<AppBand>().SelectMany(band => band.Rows).FirstOrDefault()
            : Results.Items.OfType<Row>().FirstOrDefault())?.Ranked.Item.Id;
        queryWork?.Cancel();
        try
        {
            if (item.Action is OpenSystemControls)
            {
                ShowSystemControls();
                return;
            }
            var result = await tools.Execute(item.Action);
            if (result.Success && result.FollowUp is null && item.Kind != SearchKind.Command)
            {
                try { profile.Record(raw, item.Id, manualSelection || top != item.Id ? top : null); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { SearchDiagnostics.Log("Warning", "Personalization", error.GetType().Name); }
            }
            if (!active || currentSession != session) return;
            if (result.FollowUp is FindItems find)
            {
                findQuery = find.Query;
                RefreshResults(includeWindows: true);
                return;
            }
            if (result.FollowUp is MoveFile move)
            {
                Results.ItemsSource = new[] { new Row(new(item with
                    { Title = "Confirm move", Detail = move.Destination, Action = move }, 650, 0), null) };
                Results.SelectedIndex = 0;
            }
            if (result.Message is not null) Status(result.Message);
            if (!result.KeepOpen) Dismiss(restoreFocus: SearchGlass.Foreground == hwnd);
        }
        finally { executing = false; }
    }

    private void DragSearch(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        dragging = true;
        try { DragMove(); }
        finally { dragging = false; }
        UpdateBounds();
        SetPanelWidth();
        if (SearchGlass.ReadPosition(this) is { } position)
        {
            try { profile.Update(options => options with { Position = position }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { SearchDiagnostics.Log("Warning", "Overlay position", error.GetType().Name); }
        }
        Input.Focus();
    }

    private void UpdateBounds()
    {
        SearchGlass.Position(this, null, keepCurrent: true);
    }

    private sealed class Row(RankedItem ranked, ImageSource? icon, ClipboardEntry? clip = null) : System.ComponentModel.INotifyPropertyChanged
    {
        public RankedItem Ranked => ranked;
        public ClipboardEntry? Clip { get; } = clip;
        public string Title => ranked.Title;
        public string Detail => ranked.Detail;
        public string? Location => ranked.Item.Action is OpenPath path ? path.Path : null;
        public bool IsSelected { get; private set; }
        public ImageSource? Icon { get; private set; } = icon;
        public Visibility IconVisibility => Icon is null ? Visibility.Collapsed : Visibility.Visible;
        public string Glyph => Icon is not null ? "" : Clip is not null ? (Clip.HasImage ? "\uEB9F" : "\uE77F") : ranked.Item.Glyph ?? ranked.Item.Kind switch
        {
            SearchKind.Application => "\uE7F4", SearchKind.Folder or SearchKind.Project => "\uE8B7",
            SearchKind.Note or SearchKind.File => "\uE8A5", SearchKind.Recording => "\uE720",
            SearchKind.Setting => "\uE713", SearchKind.Service => "\uE71B", _ => "\uE945"
        };
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        internal void Select(bool selected)
        {
            if (IsSelected == selected) return;
            IsSelected = selected;
            PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
        }
        internal void SetIcon(ImageSource? next)
        {
            if (next == Icon) return;
            Icon = next;
            foreach (var name in new[] { nameof(Icon), nameof(IconVisibility), nameof(Glyph) })
                PropertyChanged?.Invoke(this, new(name));
        }
    }
}
