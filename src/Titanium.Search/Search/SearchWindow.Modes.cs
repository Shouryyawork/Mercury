using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Foldwell.Search;

internal partial class SearchWindow
{
    private enum SearchMode { Universal, Applications, Files, Clipboard }
    private sealed record ModeLink(SearchMode Mode, string Name, string Shortcut, string Icon);
    private static readonly ModeLink[] ModeLinks =
    [
        new(SearchMode.Applications, "Applications", "F1", "M1,1 H7 V7 H1 Z M11,1 H17 V7 H11 Z M1,11 H7 V17 H1 Z M11,11 H17 V17 H11 Z"),
        new(SearchMode.Files, "Files", "F2", "M1,4 H7 L9,6 H17 V15 Q17,17 15,17 H3 Q1,17 1,15 Z M1,8 H17"),
        new(SearchMode.Clipboard, "Clipboard", "F3", "M5,3 H3 Q2,3 2,4 V16 Q2,17 3,17 H15 Q16,17 16,16 V4 Q16,3 15,3 H13 M6,1 H12 V5 H6 Z M6,9 H12 M6,13 H12")
    ];

    private sealed record AppBand(Row[] Rows, int Columns, string? Heading = null, bool Divider = false)
    {
        public Visibility HeadingVisibility => Heading is null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility DividerVisibility => Divider ? Visibility.Visible : Visibility.Collapsed;
    }

    private SearchMode mode;
    private string category = "All";
    private double panelWidth;
    private int appColumns;
    private Row? selectedApp;
    private SearchItem[] recentFiles = [];
    private DateTimeOffset recentReadAt;
    private Row[] clipboardItems = [];
    private readonly ObservableCollection<Row> clipboardRows = [];
    private readonly HashSet<Row> clipboardPreviewed = [];
    private readonly SemaphoreSlim clipboardApi = new(1);
    private bool clipboardPreviewScheduled;
    private CancellationTokenSource? clipboardPreviewWork;
    private CancellationTokenSource? clipboardWork;
    private string clipboardStatus = "";
    private bool clipboardCanOpenSettings;
    private double PanelHeightLimit => Math.Max(110, Math.Min(447, MaxHeight - 127));

    private void InitializeModes()
    {
        Navigation.ItemsSource = ModeLinks;
        foreach (var name in ApplicationCategories.Names)
        {
            var filter = new Button
            {
                Content = name, Style = (Style)FindResource("PanelButton"), Tag = name,
                MinHeight = 29, FontSize = 11.5, Padding = new Thickness(9, 2, 9, 2),
                Margin = new Thickness(0, 0, 3, 0)
            };
            filter.Click += (_, _) =>
            {
                category = name;
                manualSelection = false;
                pendingEnter = false;
                RefreshResults(includeWindows: false);
                Input.Focus();
            };
            Categories.Children.Add(filter);
        }
    }

    private void ChangeMode(SearchMode next, bool opening = false)
    {
        if (!opening && next == mode) { Input.Focus(); return; }
        CancelQuery();
        ClearClipboard();
        StopWheel();
        mode = next;
        category = "All";
        manualSelection = pendingEnter = false;
        renderedInput = findQuery = null;
        selectedApp = null;
        Results.ItemsSource = Apps.ItemsSource = null;
        Results.Visibility = Apps.Visibility = CategoryStrip.Visibility = ResultStatus.Visibility = Visibility.Collapsed;
        ClipboardActions.Visibility = Visibility.Collapsed;
        var link = ModeLinks.FirstOrDefault(link => link.Mode == next);
        Hint.Text = next switch
        {
            SearchMode.Applications => "Search applications", SearchMode.Files => "Search files",
            SearchMode.Clipboard => "Search clipboard", _ => "Search Mercury"
        };
        ModeGlyph.Data = link is null ? null : Geometry.Parse(link.Icon);
        ModeGlyph.Visibility = link is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(Input, Hint.Text);
        AutomationProperties.SetName(Results, next switch
        {
            SearchMode.Files => "Files and folders", SearchMode.Clipboard => "Clipboard history", _ => "Search results"
        });
        var hadQuery = Input.Text.Length > 0;
        suppressInput = true;
        if (opening || next == SearchMode.Clipboard) Input.Clear();
        suppressInput = false;
        if (!opening) Input.Focus();
        UpdateSuggestion();
        UpdateHalo();
        RefreshResults(includeWindows: true);
        if (next == SearchMode.Clipboard) _ = LoadClipboard();
        if (next == SearchMode.Files && session is { } current && DateTimeOffset.UtcNow - recentReadAt > TimeSpan.FromMinutes(1))
            _ = LoadRecentFiles(current.Token);
        if (!opening && !reducedMotion && (hadQuery || next != SearchMode.Universal))
            ResultBody.BeginAnimation(OpacityProperty, new DoubleAnimation(.72, 1, TimeSpan.FromMilliseconds(145))
            { FillBehavior = FillBehavior.Stop });
    }

    private void NavigateClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SearchMode next }) ChangeMode(next);
    }

    private void CancelQuery()
    {
        queryWork?.Cancel();
        queryWork?.Dispose();
        queryWork = null;
    }

    private void SetPanelWidth()
    {
        Capsule.Width = Math.Max(1, Math.Min(450, MaxWidth - Surface.Margin.Left - Surface.Margin.Right));
        var desired = mode switch
        {
            SearchMode.Applications => 758,
            SearchMode.Files => 594,
            SearchMode.Clipboard => 528,
            _ => Input.Text.Trim().Length == 0 ? 450 : 552
        };
        var width = Math.Max(1, Math.Min(desired, MaxWidth - Surface.Margin.Left - Surface.Margin.Right));
        Apps.MaxHeight = Math.Max(70, PanelHeightLimit - (CategoryStrip.Visibility == Visibility.Visible ? 56 : 18));
        var listChrome = mode == SearchMode.Clipboard ? 63 : ResultCaption.Visibility == Visibility.Visible ? 47 : 22;
        Results.MaxHeight = Math.Max(54, Math.Min(345, PanelHeightLimit - listChrome));
        if (width == panelWidth) return;
        var previous = ResultPanel.ActualWidth;
        panelWidth = width;
        ResultPanel.BeginAnimation(WidthProperty, null);
        ResultPanel.Width = width;
        if (!reducedMotion && ResultPanel.IsVisible && previous > 0 && Math.Abs(previous - width) > 1)
            ResultPanel.BeginAnimation(WidthProperty, new DoubleAnimation(previous, width, TimeSpan.FromMilliseconds(165))
            { FillBehavior = FillBehavior.Stop, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private async void RenderApplications(string text, bool preserveSelection, CancellationToken token)
    {
        var browsing = text.Length == 0;
        CategoryStrip.Visibility = browsing || category != "All" ? Visibility.Visible : Visibility.Collapsed;
        SetPanelWidth();
        foreach (Button filter in Categories.Children)
        {
            var selected = Equals(filter.Tag, category);
            filter.Background = selected ? (Brush)FindResource("SearchSelection") : Brushes.Transparent;
            AutomationProperties.SetItemStatus(filter, selected ? "Selected" : "");
        }
        var columns = Math.Max(1, (int)((panelWidth - 22) / 91));
        var source = snapshot;
        var filterName = category;
        RankedItem[] library, frequent;
        try
        {
            (library, frequent) = await Task.Run(() =>
            {
                var apps = source.Where(item => item.Kind == SearchKind.Application &&
                    (filterName == "All" || ApplicationCategories.Classify(item) == filterName));
                if (!browsing) return (SearchRanker.Rank(apps, text, profile, int.MaxValue), []);
                var sorted = apps.OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(item => item.Id, StringComparer.Ordinal).Select(item => new RankedItem(item, 0, 0)).ToArray();
                var now = DateTimeOffset.UtcNow;
                var mostUsed = sorted.Select(item => (Item: item, Weight: Math.Max(profile.Frequency(item.Item.Id, now),
                        item.Item.PreviousId is { } previousId ? profile.Frequency(previousId, now) : 0)))
                    .Where(item => item.Weight > 0.05).OrderByDescending(item => item.Weight)
                    .Take(columns).Select(item => item.Item).ToArray();
                return (sorted, mostUsed);
            }, token);
        }
        catch (OperationCanceledException) { return; }
        if (token.IsCancellationRequested || !active || mode != SearchMode.Applications) return;
        var first = browsing ? selectedApp?.Ranked.Item.Id : null;
        var preserved = preserveSelection && manualSelection ? selectedApp?.Ranked.Item.Id : first;
        var previous = Apps.Items.OfType<AppBand>().ToArray();
        var bands = new List<AppBand>();
        var cachedLibrary = previous.Where(band => band.Heading is null).SelectMany(band => band.Rows).ToDictionary(row => row.Ranked.Item.Id);
        var cachedFrequent = previous.Where(band => band.Heading is not null).SelectMany(band => band.Rows).ToDictionary(row => row.Ranked.Item.Id);
        Row[] GetRows(IEnumerable<RankedItem> matches, Dictionary<string, Row> cachedRows) => matches.Select(item =>
            cachedRows.TryGetValue(item.Item.Id, out var row) && row.Ranked.Item == item.Item
                ? row : new Row(item, icons.GetValueOrDefault(item.Item.Id))).ToArray();

        if (frequent.Length > 0) bands.Add(new(GetRows(frequent, cachedFrequent), columns, "Frequently used"));
        foreach (var batch in library.Chunk(columns))
            bands.Add(new(GetRows(batch, cachedLibrary), columns, Divider: bands.Count == 1 && frequent.Length > 0));
        if (appColumns != columns || bands.Count != previous.Length || bands.Where((band, index) =>
                band.Heading != previous[index].Heading || band.Divider != previous[index].Divider ||
                !band.Rows.SequenceEqual(previous[index].Rows)).Any())
        {
            StopWheel();
            Apps.ItemsSource = bands;
            if (!preserveSelection) FindScrollViewer(Apps)?.ScrollToTop();
        }
        appColumns = columns;
        Apps.Visibility = bands.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        renderedInput = Input.Text;
        var available = bands.SelectMany(band => band.Rows);
        SelectApp(available.FirstOrDefault(row => row == selectedApp && row.Ranked.Item.Id == preserved) ??
            available.FirstOrDefault(row => row.Ranked.Item.Id == preserved) ??
            (browsing && frequent.Length == 0 ? null : available.FirstOrDefault()), scroll: false);
        if (bands.Count == 0)
        {
            Status(applicationsReady ? "No matching applications." : "Loading installed applications…");
            return;
        }
        ResultStatus.Visibility = Visibility.Collapsed;
        ShowPanel();
        if (pendingEnter && selectedApp is not null && applicationsReady)
        {
            pendingEnter = false;
            _ = Execute(selectedApp);
            return;
        }
        RequestAppIcons(FindScrollViewer(Apps), token);
    }

    private void SelectApp(Row? row, bool scroll)
    {
        selectedApp?.Select(false);
        selectedApp = row;
        selectedApp?.Select(true);
        if (scroll && row is not null)
        {
            StopWheel();
            if (Apps.Items.OfType<AppBand>().FirstOrDefault(band => band.Rows.Contains(row)) is { } band)
                Apps.ScrollIntoView(band);
        }
        UpdateSuggestion();
    }

    private void AppClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Row row } && !executing && mode == SearchMode.Applications && renderedInput == Input.Text)
            _ = Execute(row);
    }

    private void AppFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is Button { DataContext: Row row } && mode == SearchMode.Applications)
        {
            manualSelection = true;
            SelectApp(row, scroll: false);
        }
    }

    private void UpdateSuggestion()
    {
        var icon = mode == SearchMode.Applications && Input.Text.Length > 0 ? selectedApp?.Icon : null;
        SuggestionIcon.Source = icon;
        SuggestionIcon.Visibility = icon is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AppsScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0) lens.DeferPanel();
        if (mode == SearchMode.Applications && e.OriginalSource is ScrollViewer viewer && queryWork is { } work)
            RequestAppIcons(viewer, work.Token);
    }

    private void RequestAppIcons(ScrollViewer? viewer, CancellationToken token)
    {
        var band = Math.Max(0, (int)((viewer?.VerticalOffset ?? 0) / 77) - 2);
        var count = Math.Max(4, (int)Math.Ceiling((viewer?.ViewportHeight ?? 360) / 77) + 4);
        QueueIcons(Apps.Items.OfType<AppBand>().Skip(band).Take(count).SelectMany(row => row.Rows).ToArray(), token);
    }

    private void ScrollCategories(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer { ScrollableWidth: > 0 } viewer) return;
        viewer.ScrollToHorizontalOffset(viewer.HorizontalOffset - e.Delta * .65);
        e.Handled = true;
    }

    private SearchMode ModeForKey(Key key, ModifierKeys modifiers)
    {
        return modifiers == ModifierKeys.None ? key switch
        {
            Key.F1 => SearchMode.Applications, Key.F2 => SearchMode.Files, Key.F3 => SearchMode.Clipboard, _ => SearchMode.Universal
        } : modifiers == ModifierKeys.Control && profile.Options.ControlModeShortcuts ? key switch
        {
            Key.D1 => SearchMode.Applications, Key.D2 => SearchMode.Files, Key.D3 => SearchMode.Clipboard, _ => SearchMode.Universal
        } : SearchMode.Universal;
    }

    private bool HandleModeKeys(KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        var modeKey = ModeForKey(e.Key, modifiers);
        if (modeKey != SearchMode.Universal)
        {
            e.Handled = true;
            ChangeMode(modeKey);
            return true;
        }

        if (mode != SearchMode.Applications || modifiers != ModifierKeys.None || Apps.Items.Count == 0 ||
            e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return false;
        var bands = Apps.Items.OfType<AppBand>().ToArray();
        var rowIndex = Array.FindIndex(bands, band => band.Rows.Contains(selectedApp));
        var column = rowIndex < 0 ? 0 : Array.IndexOf(bands[rowIndex].Rows, selectedApp);
        if (rowIndex < 0) rowIndex = 0;
        else if (e.Key is Key.Up or Key.Down)
        {
            rowIndex = Math.Clamp(rowIndex + (e.Key == Key.Down ? 1 : -1), 0, bands.Length - 1);
            column = Math.Min(column, bands[rowIndex].Rows.Length - 1);
        }
        else column = Math.Clamp(column + (e.Key == Key.Right ? 1 : -1), 0, bands[rowIndex].Rows.Length - 1);
        e.Handled = true;
        manualSelection = true;
        Input.Focus();
        SelectApp(bands[rowIndex].Rows[column], scroll: true);
        return true;
    }

    private void Submit()
    {
        if (mode == SearchMode.Applications)
        {
            if (renderedInput == Input.Text && selectedApp is not null) _ = Execute(selectedApp);
            else if (Input.Text.Length > 0 && (renderedInput != Input.Text || !applicationsReady)) pendingEnter = true;
            return;
        }
        if (renderedInput == Input.Text && Results.SelectedItem is Row row && CanSubmit(row))
            _ = Execute(row);
        else if (mode != SearchMode.Clipboard && Input.Text.Length > 0 && (renderedInput != Input.Text || !catalogReady || queryWork is not null))
            pendingEnter = true;
    }

    private bool CanSubmit(Row row) => catalogReady || row.Clip is not null ||
        row.Ranked.Item.Kind is SearchKind.Command or SearchKind.Application;

    private async Task LoadRecentFiles(CancellationToken token)
    {
        try
        {
            var items = await Task.Run(() => WindowsCatalog.RecentFiles(token), token);
            token.ThrowIfCancellationRequested();
            recentFiles = items;
            recentReadAt = DateTimeOffset.UtcNow;
            if (active && mode == SearchMode.Files && !executing)
                RefreshResults(includeWindows: true, preserveSelection: true);
        }
        catch (OperationCanceledException) { }
    }

    private async Task LoadClipboard()
    {
        if (session is null) return;
        clipboardWork?.Cancel();
        clipboardWork?.Dispose();
        clipboardWork = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        var token = clipboardWork.Token;
        try
        {
            var start = Stopwatch.GetTimestamp();
            await clipboardApi.WaitAsync(token);
            (ClipboardEntry[] Items, string Status, bool ShowSettings) result;
            try { result = await Task.Run(() => WindowsClipboardHistory.Read(token), token); }
            finally { clipboardApi.Release(); }
            token.ThrowIfCancellationRequested();
            clipboardStatus = result.Status;
            clipboardCanOpenSettings = result.ShowSettings;
            clipboardItems = result.Items.Select(item => new Row(new RankedItem(new SearchItem("clipboard:" + item.Item.Id,
                item.Title, $"{item.Format}  ·  {item.Item.Timestamp.ToLocalTime():g}", SearchKind.Service, new OpenSetting("clipboard")), 0, 0),
                null, item)).ToArray();
            RenderClipboard(preserveSelection: true);
            SearchDiagnostics.Stage("Clipboard history to list update", start);
        }
        catch (OperationCanceledException) { }
    }

    private void RenderClipboard(bool preserveSelection)
    {
        SetPanelWidth();
        var term = Input.Text.Trim();
        var previous = preserveSelection ? Results.SelectedItem as Row : null;
        var rows = clipboardItems
            .Where(row => term.Length == 0 || (row.Clip!.Text?.Contains(term, StringComparison.CurrentCultureIgnoreCase) ?? false) ||
                row.Clip!.Format.Contains(term, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        if (Results.ItemsSource != clipboardRows) Results.ItemsSource = clipboardRows;
        var included = rows.ToHashSet();
        for (var i = clipboardRows.Count - 1; i >= 0; i--)
            if (!included.Contains(clipboardRows[i])) clipboardRows.RemoveAt(i);
        for (var i = 0; i < rows.Length; i++)
            if (i >= clipboardRows.Count || clipboardRows[i] != rows[i]) clipboardRows.Insert(i, rows[i]);
        Results.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Results.SelectedIndex = rows.Length == 0 ? -1 : Math.Max(0, Array.IndexOf(rows, previous));
        renderedInput = Input.Text;
        ClipboardActions.Visibility = Visibility.Visible;
        ClipboardSettings.Visibility = clipboardCanOpenSettings ? Visibility.Visible : Visibility.Collapsed;
        ClipboardPinHint.Visibility = clipboardCanOpenSettings ? Visibility.Collapsed : Visibility.Visible;
        DeleteClip.Visibility = clipboardItems.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DeleteClip.IsEnabled = Results.SelectedItem is Row { Clip: not null };
        if (rows.Length == 0)
            Status(clipboardStatus.Length == 0 ? "Loading Windows clipboard history…" :
                term.Length > 0 && clipboardItems.Length > 0 ? "No matching clipboard items." : clipboardStatus);
        else
        {
            ResultStatus.Visibility = Visibility.Collapsed;
            ShowPanel();
            ScheduleClipboardPreviews();
        }
    }

    private void ScheduleClipboardPreviews()
    {
        if (clipboardPreviewScheduled || clipboardWork is null) return;
        clipboardPreviewScheduled = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            clipboardPreviewScheduled = false;
            LoadClipboardPreviews();
        }, DispatcherPriority.Background);
    }

    private async void LoadClipboardPreviews()
    {
        if (!active || mode != SearchMode.Clipboard || clipboardWork is null || clipboardPreviewWork is not null) return;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(clipboardWork.Token);
        clipboardPreviewWork = work;
        var token = work.Token;
        try
        {
            while (clipboardRows.FirstOrDefault(row => row.Clip!.HasImage && !clipboardPreviewed.Contains(row) &&
                Results.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem) is { } row)
            {
                clipboardPreviewed.Add(row);
                var start = Stopwatch.GetTimestamp();
                var image = await Task.Run(() => WindowsClipboardHistory.Preview(row.Clip!, token), token);
                token.ThrowIfCancellationRequested();
                if (clipboardItems.Contains(row)) row.SetIcon(image);
                SearchDiagnostics.Stage("Clipboard preview decode", start);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (clipboardPreviewWork == work) clipboardPreviewWork = null;
            if (token.IsCancellationRequested && active && mode == SearchMode.Clipboard) ScheduleClipboardPreviews();
        }
    }

    private void ListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (mode == SearchMode.Clipboard) DeleteClip.IsEnabled = Results.SelectedItem is Row { Clip: not null };
    }

    private void ClearClipboard()
    {
        clipboardWork?.Cancel();
        clipboardWork?.Dispose();
        clipboardWork = null;
        clipboardItems = [];
        clipboardRows.Clear();
        clipboardPreviewed.Clear();
        clipboardStatus = "";
        clipboardCanOpenSettings = false;
        if (mode == SearchMode.Clipboard)
        {
            suppressInput = true;
            Input.Clear();
            suppressInput = false;
            Results.ItemsSource = null;
        }
    }

    private async void ClipboardDeleteClicked(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is not Row { Clip: { } clip } row || clipboardWork is not { } work) return;
        var deleted = await ChangeWindowsClipboard(() => WindowsClipboardHistory.Delete(clip), work.Token);
        if (clipboardWork != work || deleted is null) return;
        if (!deleted.Value) { Status("Windows could not delete that item. Check it with Win+V."); return; }
        clipboardItems = clipboardItems.Where(item => item != row).ToArray();
        clipboardPreviewed.Remove(row);
        clipboardStatus = "No items in Windows clipboard history.";
        Input.Focus();
        RenderClipboard(preserveSelection: true);
    }

    private async Task<bool?> ChangeWindowsClipboard(Func<bool> action, CancellationToken token)
    {
        try
        {
            await clipboardApi.WaitAsync(token);
            try { return await Task.Run(action, token); }
            finally { clipboardApi.Release(); }
        }
        catch (OperationCanceledException) { return null; }
    }

    private async void ClipboardSettingsClicked(object sender, RoutedEventArgs e)
    {
        var result = await tools.Execute(new OpenSetting("clipboard"));
        if (!active || mode != SearchMode.Clipboard) return;
        if (result.Success) Dismiss(restoreFocus: false);
        else Status("Open Windows Settings, then System › Clipboard.");
    }
}
