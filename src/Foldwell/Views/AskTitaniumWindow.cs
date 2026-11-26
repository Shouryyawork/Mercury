using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Foldwell.Search;
using Microsoft.Win32;
using Titanium.Intelligence;

namespace Foldwell.Views;

internal sealed partial class AskTitaniumWindow : Window
{
    private readonly string root;
    private readonly bool quiet;
    private readonly Guid? project;
    private readonly string? contextTitle;
    private readonly Func<KnowledgeCitation, Task<string?>> openSource;
    private readonly Func<string, string, Task<string?>>? saveNote;
    private readonly Func<string, CancellationToken, Task<string?>>? launchApp;
    private readonly Action? returnToSearch;
    private readonly TextBox question = new()
    {
        MaxLength = 1500, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        MinHeight = 36, MaxHeight = 112, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel messages = new();
    private readonly ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Grid layers = new();
    private readonly Grid textPage = new();
    private readonly Border frame = new();
    private readonly List<ConversationTurn> turns = [];
    private readonly List<ConversationTurn> history = [];
    private readonly string? initialQuestion;
    private readonly DesktopLens? lens;
    private readonly bool qaScreen;
    private readonly Brush ink, softInk, surface, well, line, hover, active, activeInk, danger;
    private readonly bool reduceMotion;
    private Button send = null!, stop = null!, attach = null!, screen = null!, historyButton = null!, newButton = null!;
    private TextBlock attachmentLabel = null!;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? work;
    private Guid thread;
    private bool closed;
    private string? attachment;
    private string? screenImage;
    private ScreenTarget? screenTarget;
    private bool useScreen;
    private bool choosingScreen;
    private bool followReply;
    private Task? historyLoaded;
    private TextBlock composerHint = null!;
    private Button modelChoice = null!;
    private QwenProfile profile = AssistantPreferences.Read().DefaultProfile;

    internal AskTitaniumWindow(string root, bool quiet, Func<KnowledgeCitation, Task<string?>> openSource,
        string? initialQuestion = null, bool submitOnOpen = false,
        Func<string, string, Task<string?>>? saveNote = null, Func<string, CancellationToken, Task<string?>>? launchApp = null,
        bool reduceMotion = false, bool translucent = true, Action? returnToSearch = null, bool qaScreen = false,
        Guid? project = null, string? contextTitle = null, bool? darkTheme = null)
    {
        this.root = root;
        this.quiet = quiet;
        this.project = project;
        this.contextTitle = contextTitle;
        this.openSource = openSource;
        this.saveNote = saveNote;
        this.launchApp = launchApp;
        this.initialQuestion = initialQuestion;
        this.returnToSearch = returnToSearch;
        this.qaScreen = qaScreen;
        this.reduceMotion = reduceMotion || !SystemParameters.ClientAreaAnimation;
        var highContrast = SystemParameters.HighContrast;
        var dark = darkTheme ?? MercuryMaterial.SystemDark;
        var transparent = translucent && !highContrast && Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "EnableTransparency", 1) is not 0;
        ink = highContrast ? SystemColors.WindowTextBrush : MercuryMaterial.Solid(MercuryMaterial.Ink(dark));
        softInk = highContrast ? ink : MercuryMaterial.Solid(MercuryMaterial.Muted(dark));
        surface = highContrast ? SystemColors.WindowBrush : MercuryMaterial.Solid(MercuryMaterial.Base(dark));
        well = highContrast ? SystemColors.ControlBrush : MercuryMaterial.Solid(MercuryMaterial.Raised(dark));
        line = highContrast ? ink : MercuryMaterial.Solid(MercuryMaterial.Line(dark));
        hover = highContrast ? SystemColors.ControlBrush : MercuryMaterial.Solid(MercuryMaterial.Hover(dark));
        active = highContrast ? SystemColors.HighlightBrush : MercuryMaterial.Solid(MercuryMaterial.Ink(dark));
        activeInk = highContrast ? SystemColors.HighlightTextBrush : MercuryMaterial.Solid(MercuryMaterial.Base(dark));
        danger = highContrast ? active : ColorBrush("#9F4141");

        Title = "Ask Mercury";
        AutomationProperties.SetName(this, Title);
        Width = 680;
        Height = 650;
        MinWidth = 320;
        MinHeight = 375;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = ink;
        FontFamily = new(MercuryMaterial.InterfaceFont);
        FontSize = 14;
        UseLayoutRounding = SnapsToDevicePixels = true;
        var buttonStyle = CreateButtonStyle();
        Resources[typeof(Button)] = buttonStyle;
        Resources["ScrollThumb"] = softInk;
        Resources["Muted"] = ink;
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/Titanium.Search;component/Search/MercuryScrollbars.xaml", UriKind.Relative)
        });
        Content = frame;
        frame.Margin = new(12);
        frame.Background = highContrast ? surface : MercuryMaterial.NavigationBrush(MercuryMaterial.Base(dark), dark, 255);
        frame.BorderBrush = highContrast ? ink : MercuryMaterial.Rim(dark);
        frame.BorderThickness = new(1);
        frame.CornerRadius = new(MercuryMaterial.PanelRadius);
        if (!highContrast) frame.Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = Colors.Black, BlurRadius = 22, ShadowDepth = 4, Opacity = .28,
            RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance
        };
        var material = new Grid();
        frame.Child = material;
        if (transparent)
        {
            var glass = new Image { Stretch = Stretch.Fill, Opacity = dark ? .54 : .10, IsHitTestVisible = false };
            material.Children.Add(glass);
            lens = new(material, glass, radius: MercuryMaterial.PanelRadius - 1);
        }
        if (!highContrast) material.Children.Add(MercuryMaterial.Atmosphere(dark, MercuryMaterial.PanelRadius - 1));
        material.Children.Add(layers);
        layers.Children.Add(textPage);
        BuildText(dark);
        SourceInitialized += (_, _) =>
        {
            CenterOnPointerMonitor();
            if (qaScreen) HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(QaMessage);
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) { lens?.Dispose(); return; }
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (IsVisible && !closed) lens?.Start(new WindowInteropHelper(this).Handle, 0);
            }, System.Windows.Threading.DispatcherPriority.Background);
        };
        Loaded += async (_, _) =>
        {
            historyLoaded = LoadHistoryAsync();
            Reveal();
            question.Focus();
            if (!string.IsNullOrWhiteSpace(initialQuestion))
                question.Text = initialQuestion[..Math.Min(initialQuestion.Length, question.MaxLength)];
            await historyLoaded;
            if (submitOnOpen && !closed && question.Text.Trim().Length > 0)
                await SubmitAsync();
        };
        PreviewKeyDown += HandleKeys;
        Closed += (_, _) =>
        {
            closed = true;
            lifetime.Cancel();
            work?.Cancel();
            lens?.Dispose();
            ClearScreen();
        };
        UpdateControls();
    }

    private void CenterOnPointerMonitor()
    {
        var handle = new WindowInteropHelper(this).Handle;
        AssistantPlacement.Center(handle, this);
    }

    private void BuildText(bool dark)
    {
        textPage.RowDefinitions.Add(new() { Height = GridLength.Auto });
        textPage.RowDefinitions.Add(new());
        textPage.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var header = new DockPanel { Margin = new(20, 15, 20, 11), LastChildFill = true };
        var controls = new StackPanel { Orientation = Orientation.Horizontal };
        if (returnToSearch is not null)
        {
            var back = IconButton("back", "Return to Mercury Search (Alt+Left)");
            back.Click += (_, _) => returnToSearch();
            DockPanel.SetDock(back, Dock.Left);
            header.Children.Add(back);
        }
        DockPanel.SetDock(controls, Dock.Right);
        header.Children.Add(controls);
        historyButton = IconButton("history", "Conversation history");
        historyButton.Click += async (_, _) => await ShowHistoryAsync();
        newButton = IconButton("new", "New conversation");
        newButton.Click += (_, _) => SelectThread(Guid.NewGuid());
        var options = IconButton("more", "More options");
        options.Click += (_, _) => OpenMenu(options,
            ("Browse workspace knowledge", () => BrowseKnowledgeAsync()),
            ("Stop all AI activity", StopAllAsync),
            ("Windows controls", () => ShowUtility(new SystemControlsWindow(dark))),
            ("Gmail", () => ShowUtility(new GmailWindow(quiet, dark))));
        var close = IconButton("close", "Close assistant");
        close.Click += (_, _) => Close();
        foreach (var item in new[] { historyButton, newButton, options, close }) controls.Children.Add(item);
        var heading = new Border { Background = Brushes.Transparent,
            Child = Label(contextTitle is null ? "Ask Mercury" : $"Ask Mercury · {contextTitle}", 19, FontWeights.SemiBold) };
        heading.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        header.Children.Add(heading);
        textPage.Children.Add(header);

        scroll.Content = messages;
        scroll.Focusable = true;
        scroll.Margin = new(12, 0, 12, 0);
        messages.Margin = new(13, 10, 13, 10);
        scroll.ScrollChanged += (_, e) =>
        {
            if (e.ExtentHeightChange == 0) followReply = scroll.ScrollableHeight - scroll.VerticalOffset < 28;
        };
        AutomationProperties.SetName(scroll, "Conversation");
        Grid.SetRow(scroll, 1);
        textPage.Children.Add(scroll);

        var footer = new StackPanel { Margin = new(22, 6, 22, 18) };
        Grid.SetRow(footer, 2);
        textPage.Children.Add(footer);

        status.Foreground = softInk;
        status.FontSize = 12;
        status.Margin = new(5, 0, 5, 6);
        status.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        footer.Children.Add(status);

        var composer = new Border
        {
            BorderBrush = line, BorderThickness = new(1), Background = well,
            CornerRadius = new(18), Padding = new(9, 8, 9, 7)
        };
        composer.AllowDrop = true;
        composer.PreviewDragOver += (_, e) =>
        {
            e.Effects = work is null && DroppedAttachment(e.Data) is not null ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        composer.PreviewDrop += (_, e) =>
        {
            if (work is null && DroppedAttachment(e.Data) is { } file)
            {
                ClearScreen();
                attachment = file;
                UpdateControls();
                question.Focus();
            }
            e.Handled = true;
        };
        footer.Children.Add(composer);
        var composerBody = new StackPanel();
        composer.Child = composerBody;
        var input = new Grid { Margin = new(7, 3, 7, 2) };
        composerBody.Children.Add(input);
        composerHint = Label("Message Mercury", 15, foreground: softInk);
        composerHint.IsHitTestVisible = false;
        composerHint.VerticalAlignment = VerticalAlignment.Center;
        input.Children.Add(composerHint);
        question.Style = null;
        question.FontSize = 15;
        question.Foreground = question.CaretBrush = ink;
        question.Background = Brushes.Transparent;
        question.BorderThickness = new(0);
        question.Padding = new(0);
        question.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(question, "Message Mercury");
        input.Children.Add(question);
        question.TextChanged += (_, _) => UpdateControls();
        question.GotKeyboardFocus += (_, _) => composer.BorderBrush = softInk;
        question.LostKeyboardFocus += (_, _) => composer.BorderBrush = line;

        attachmentLabel = Label("", 12, foreground: softInk);
        attachmentLabel.Margin = new(7, 3, 7, 3);
        composerBody.Children.Add(attachmentLabel);
        var toolbar = new DockPanel { LastChildFill = false };
        composerBody.Children.Add(toolbar);

        attach = IconButton("attach", "Attach a document or image");
        attach.Click += (_, _) => AttachmentMenu();
        screen = IconButton("screen", "Screen context");
        screen.Click += (_, _) => ScreenMenu(screen);
        send = IconButton("send", "Send message", primary: true, size: 38);
        send.Click += async (_, _) => await SubmitAsync();
        stop = IconButton("stop", "Stop generating", primary: true, size: 38);
        stop.Click += (_, _) => work?.Cancel();
        foreach (var item in new[] { send, stop }) { DockPanel.SetDock(item, Dock.Right); toolbar.Children.Add(item); }
        modelChoice = TextButton("");
        modelChoice.Margin = new(0, 0, 4, 0);
        modelChoice.Click += (_, _) => ShowProfiles();
        DockPanel.SetDock(modelChoice, Dock.Right);
        toolbar.Children.Add(modelChoice);
        toolbar.Children.Add(attach);
        toolbar.Children.Add(screen);
        RenderHistory();
    }

    private static string? DroppedAttachment(IDataObject data)
    {
        if (data.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } paths) return null;
        return Path.GetExtension(paths[0]).ToLowerInvariant() is
            ".pdf" or ".docx" or ".md" or ".txt" or ".eml" or ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" ? paths[0] : null;
    }

    private void ShowProfiles()
    {
        var menu = AssistantMenu(modelChoice, PlacementMode.Custom);
        menu.MaxWidth = 260;
        menu.CustomPopupPlacementCallback = (popup, target, _) =>
            [new CustomPopupPlacement(new Point(target.Width - popup.Width, -popup.Height - 5), PopupPrimaryAxis.Horizontal)];
        Add(QwenProfile.Fast, "Qwen Fast", "Quick replies and everyday analysis", "↗");
        Add(QwenProfile.Thinking, "Qwen Thinking", "Extended reasoning for complex questions", "◇");
        modelChoice.ContextMenu = menu;
        menu.IsOpen = true;

        void Add(QwenProfile option, string title, string summary, string glyph)
        {
            var labels = new StackPanel { Margin = new(0, 0, 3, 0) };
            var heading = new DockPanel();
            if (profile == option)
            {
                var check = Label("✓", 13);
                DockPanel.SetDock(check, Dock.Right);
                heading.Children.Add(check);
            }
            heading.Children.Add(Label($"{glyph}  {title}", 14, FontWeights.SemiBold));
            labels.Children.Add(heading);
            labels.Children.Add(Label(summary, 12, foreground: softInk));
            var row = new MenuItem { Header = labels, IsCheckable = true, IsChecked = profile == option,
                Foreground = ink, Template = ProfileItemTemplate() };
            AutomationProperties.SetName(row, $"{title}. {summary}");
            row.Click += (_, _) => { profile = option; UpdateControls(); };
            menu.Items.Add(row);
        }
    }

    private async Task StopAllAsync()
    {
        work?.Cancel();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await IntelligenceChannel.StopAllAsync(timeout.Token);
            if (!closed) SetStatus("Stopped Mercury AI activity.");
        }
        catch (OperationCanceledException) when (!closed) { SetStatus("Mercury Core did not confirm the stop request."); }
        catch (OperationCanceledException) when (closed) { }
    }

    private void HandleKeys(object sender, KeyEventArgs e)
    {
        if (returnToSearch is not null && e.Key == Key.System && e.SystemKey == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt)
        { e.Handled = true; returnToSearch(); return; }
        if (e.Key == Key.Escape) { e.Handled = true; Close(); return; }
        if (e.Key != Key.Enter || !question.IsKeyboardFocusWithin ||
            Keyboard.Modifiers == ModifierKeys.Shift || System.Windows.Input.InputMethod.Current.ImeState == InputMethodState.On &&
            Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        _ = SubmitAsync();
    }

    internal void OpenText(bool submit, string? input)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) { Show(); Reveal(); }
        ActivateAssistant();
        question.Focus();
        if (string.IsNullOrWhiteSpace(input)) return;
        question.Text = input[..Math.Min(input.Length, question.MaxLength)];
        if (submit && work is null) _ = SubmitAsync();
    }

    internal void ActivateAssistant()
    {
        Activate();
        SearchGlass.Focus(new WindowInteropHelper(this).Handle);
    }

    internal void SuspendForSearch()
    {
        if (!IsVisible) return;
        Hide();
    }

    private nint QaMessage(nint window, int message, nint wparam, nint lparam, ref bool handled)
    {
        if (message != 0x8011) return 0;
        handled = true;
        return lens?.ExposeForScreenshot(wparam == 1) == false ? 0 : 1;
    }

    private void Reveal()
    {
        if (reduceMotion) return;
        layers.BeginAnimation(OpacityProperty, new DoubleAnimation(.52, 1, TimeSpan.FromMilliseconds(140))
        { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
    }

    private void SetStatus(string text)
    {
        status.Text = text;
        status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateControls()
    {
        var ready = work is null && !choosingScreen;
        composerHint.Visibility = question.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        send.IsEnabled = ready && (question.Text.Trim().Length > 0 || attachment is not null || useScreen);
        send.Visibility = work is null ? Visibility.Visible : Visibility.Collapsed;
        stop.Visibility = work is null ? Visibility.Collapsed : Visibility.Visible;
        modelChoice.Content = $"Qwen {profile}  ⌄";
        AutomationProperties.SetName(modelChoice, $"Model profile, Qwen {profile}");
        attach.IsEnabled = screen.IsEnabled = historyButton.IsEnabled = newButton.IsEnabled = ready;
        var context = useScreen ? screenImage is not null ? "Screen image attached" : "Screen context attached" : "";
        attachmentLabel.Text = string.Join("   ·   ", new[] { attachment is null ? "" : Path.GetFileName(attachment), context }
            .Where(label => label.Length > 0));
        attachmentLabel.Visibility = attachmentLabel.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        screen.Background = useScreen ? hover : Brushes.Transparent;
    }

    private async Task LoadHistoryAsync(bool showErrors = true)
    {
        try
        {
            var response = await IntelligenceChannel.SendAsync(new(IntelligenceOperation.History, root, Project: project), lifetime.Token);
            if (closed) return;
            history.Clear();
            history.AddRange(response.Conversation ?? []);
            if (turns.Count == 0 && thread == Guid.Empty)
            {
                thread = history.LastOrDefault()?.Thread ?? Guid.Empty;
                turns.AddRange(history.Where(turn => turn.Thread == thread));
                RenderHistory();
            }
        }
        catch (OperationCanceledException) when (closed) { }
        catch (IOException error) { if (!closed && showErrors) SetStatus(error.Message); }
    }

    private async Task ShowHistoryAsync()
    {
        await LoadHistoryAsync();
        if (closed || work is not null) return;
        var entries = history.GroupBy(turn => turn.Thread).Reverse().Select<IGrouping<Guid, ConversationTurn>, (string, Func<Task>?)>(group =>
        {
            var first = group.First().Question.ReplaceLineEndings(" ");
            var label = first[..Math.Min(first.Length, 52)] + (first.Length > 52 ? "…" : "");
            return (label, () => { SelectThread(group.Key); return Task.CompletedTask; });
        }).ToArray();
        OpenMenu(historyButton, entries.Length == 0 ? [("No saved conversations", null)] : entries);
    }

    private void SelectThread(Guid next)
    {
        if (work is not null || closed) return;
        thread = next;
        turns.Clear();
        turns.AddRange(history.Where(turn => turn.Thread == thread));
        ClearScreen();
        attachment = null;
        SetStatus("");
        RenderHistory();
        UpdateControls();
        question.Focus();
    }

    private void RenderHistory()
    {
        messages.Children.Clear();
        if (turns.Count == 0)
        {
            var empty = new StackPanel { Margin = new(7, 48, 7, 18) };
            var title = Label("How can I help?", 30, FontWeights.SemiBold);
            title.Margin = new(0, 0, 0, 9);
            empty.Children.Add(title);
            empty.Children.Add(Label("Ask a question, find something in your notes, or add a file.", 15, foreground: softInk));
            messages.Children.Add(empty);
        }
        foreach (var turn in turns)
        {
            AddUserMessage(turn.Question);
            var reply = AddAssistantMessage();
            RenderMarkdown(reply, turn.Answer);
            if (turn.Interrupted) reply.Children.Add(Label("Interrupted", 12, foreground: softInk));
            AddReplyActions(reply, turn);
        }
        followReply = true;
        ScrollToEnd();
    }

    private void AddUserMessage(string text)
    {
        var bubble = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = Math.Max(180, ActualWidth * .76),
            Margin = new(30, 7, 0, 17), Padding = new(13, 8, 13, 9),
            Background = well, CornerRadius = new(13), Child = Label(text, 15)
        };
        AutomationProperties.SetName(bubble, "You");
        messages.Children.Add(bubble);
    }

    private StackPanel AddAssistantMessage()
    {
        var content = new StackPanel { Margin = new(3, 0, 12, 15) };
        var author = Label("Mercury", 12, FontWeights.SemiBold, softInk);
        author.Margin = new(0, 0, 0, 7);
        var wrapper = new StackPanel();
        wrapper.Children.Add(author);
        wrapper.Children.Add(content);
        messages.Children.Add(wrapper);
        return content;
    }

    private void AddReplyActions(Panel reply, ConversationTurn turn)
    {
        var actions = new WrapPanel { Margin = new(-4, 6, 0, 0) };
        var copy = IconButton("copy", "Copy reply");
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(turn.Answer); SetStatus("Copied reply."); }
            catch (System.Runtime.InteropServices.ExternalException) { SetStatus("The clipboard is busy. Try copying again."); }
        };
        actions.Children.Add(copy);
        if (turn.Id != Guid.Empty && !turn.Interrupted && !turn.HadAttachment &&
            ReferenceEquals(turn, turns.LastOrDefault()) && !IsNative(turn.Question))
        {
            var retry = IconButton("retry", "Regenerate reply");
            retry.Click += async (_, _) => { if (work is null) await SubmitAsync(turn); };
            actions.Children.Add(retry);
        }
        if (saveNote is not null)
        {
            var save = IconButton("note", "Save reply to a note");
            save.Click += async (_, _) =>
            {
                if (work is not null) return;
                save.IsEnabled = false;
                try
                {
                    var title = turn.Question.ReplaceLineEndings(" ");
                    var error = await saveNote(title[..Math.Min(100, title.Length)], turn.Answer);
                    if (!closed) SetStatus(error ?? "Saved to Mercury Notes.");
                }
                finally { save.IsEnabled = true; }
            };
            actions.Children.Add(save);
        }
        if (turn.Sources.Length > 0)
        {
            var source = TextButton($"Sources ({turn.Sources.Length})");
            source.Click += (_, _) => OpenMenu(source, turn.Sources.Select<KnowledgeCitation, (string, Func<Task>?)>(citation =>
                (citation.Title, async () =>
                {
                    var error = await openSource(citation);
                    if (error is null) Close(); else SetStatus(error);
                })).ToArray());
            actions.Children.Add(source);
        }
        reply.Children.Add(actions);
    }

    private async Task SubmitAsync(ConversationTurn? replace = null)
    {
        if (closed || work is not null || choosingScreen) return;
        var text = replace?.Question ?? question.Text.Trim();
        var selected = replace is null ? attachment : null;
        if (text.Length == 0 && selected is null && !useScreen) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        using var activity = IntelligenceChannel.ObserveStopAll(cancellation);
        work = cancellation;
        if (replace is null) { question.Clear(); attachment = null; }
        UpdateControls();
        try
        {
            await PresentReplyAsync(text, selected, replace, profile, cancellation.Token);
            if (!closed && IsVisible) question.Focus();
        }
        finally
        {
            work = null;
            if (!closed) UpdateControls();
        }
    }

    private async Task<string?> PresentReplyAsync(string text, string? selected, ConversationTurn? replace, QwenProfile selectedProfile,
        CancellationToken token)
    {
        try
        {
            if (historyLoaded is { IsCompleted: false } loading) await loading.WaitAsync(token);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            if (!closed && replace is null)
            {
                if (question.Text.Length == 0) question.Text = text;
                attachment ??= selected;
                SetStatus("Request interrupted.");
            }
            return null;
        }
        var label = text.Length > 0 ? text : selected is not null ? $"Analyze {Path.GetFileName(selected)}" : "Explain what is on my screen.";
        if (turns.Count == 0) messages.Children.Clear();
        AddUserMessage(label);
        var replyBody = AddAssistantMessage();
        var draft = Label("", 15, foreground: ink);
        replyBody.Children.Add(draft);
        followReply = true;
        ScrollToEnd();
        SetStatus("");
        var pending = new System.Text.StringBuilder();
        var update = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        update.Tick += (_, _) =>
        {
            lock (pending) if (pending.Length > 0 && draft.Text.Length != pending.Length)
            {
                draft.Text = pending.ToString();
                draft.Foreground = ink;
                if (followReply) ScrollToEnd();
            }
        };
        update.Start();
        var screenData = replace is null && useScreen ? screenTarget : null;
        var image = replace is null && useScreen ? screenImage : null;
        try
        {
            void Stream(string delta) { lock (pending) pending.Append(delta); }
            void Progress(IntelligenceStage stage) => _ = Dispatcher.InvokeAsync(() =>
            {
                if (closed || token.IsCancellationRequested) return;
                SetStatus(stage switch
                {
                    IntelligenceStage.Queued => "Waiting for Mercury Core…",
                    IntelligenceStage.Retrieving => "Retrieving relevant notes…",
                    IntelligenceStage.Preparing => "Preparing context…",
                    IntelligenceStage.Connecting => "Connecting to Ollama…",
                    IntelligenceStage.Loading => "Loading Qwen…",
                    IntelligenceStage.Evaluating => "Evaluating the prompt…",
                    IntelligenceStage.Thinking => "Thinking…",
                    IntelligenceStage.Generating => "Generating response…",
                    IntelligenceStage.ReadingDocument => "Analyzing document…",
                    IntelligenceStage.ReadingImage => "Reading image…",
                    IntelligenceStage.Finalizing => "Finalizing the answer…",
                    _ => ""
                });
            });
            var options = AssistantPreferences.Read();
            var result = selected is not null ? await AnalyzeAttachmentAsync(selected, text, label, selectedProfile, options.ResidencySeconds, Stream, Progress, token)
                : image is not null ? await IntelligenceChannel.StreamReplyAsync(new(IntelligenceOperation.AnalyzeScreenshot,
                    root, Question: text.Length == 0 ? label : text, Quiet: quiet, Attachment: image, Profile: selectedProfile,
                    ResidencySeconds: options.ResidencySeconds), Stream, token, Progress)
                : await RequestReplyAsync(label, screenData, replace, selectedProfile, options.ResidencySeconds, Stream, Progress, token);
            var response = result.Generation?.Text ?? result.Turn?.Answer ?? throw new IOException("Mercury returned an empty reply.");
            var turn = result.Turn ?? new ConversationTurn(label, response, result.Sources ?? [], DateTimeOffset.UtcNow, thread);
            if (replace is not null && result.Turn is not null)
            {
                turns.Remove(replace);
                history.Remove(replace);
            }
            turns.Add(turn);
            if (result.Turn is not null) history.Add(turn);
            RenderHistory();
            SetStatus("");
            if (result.Generation?.ReachedOutputLimit == true) SetStatus("This reply reached the model’s output limit.");
            if (selected is not null || screenData is not null || image is not null) SetStatus("This context was used for one reply.");
            return response;
        }
        catch (OperationCanceledException)
        {
            if (!closed)
            {
                string partial;
                lock (pending) partial = pending.ToString().Trim();
                if (partial.Length > 0)
                {
                    turns.Add(new(label, partial, [], DateTimeOffset.UtcNow, thread, Interrupted: true));
                    if (screenData is null && image is null)
                        _ = SaveInterruptedAsync(label, partial, thread);
                }
                else if (replace is null && question.Text.Length == 0) question.Text = text;
                attachment ??= selected;
                RenderHistory();
                SetStatus("Response interrupted.");
            }
            return null;
        }
        catch (Exception error) when (IsAssistantError(error))
        {
            if (!closed)
            {
                RenderHistory();
                SetStatus(error.Message);
                if (replace is null && question.Text.Length == 0) question.Text = text;
                if (attachment is null) attachment = selected;
            }
            return null;
        }
        finally
        {
            update.Stop();
            if ((image is not null || screenData is not null) && ReferenceEquals(screenData, screenTarget) && image == screenImage)
                ClearScreen();
        }
    }

    private async Task SaveInterruptedAsync(string label, string reply, Guid currentThread)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var saved = await IntelligenceChannel.SendAsync(new(IntelligenceOperation.RecordTurn, root, Question: label,
                Thread: currentThread, Project: project, NativeAnswer: reply, Interrupted: true), timeout.Token);
            if (!closed && saved.Turn is { } turn) history.Add(turn);
        }
        catch (Exception error) when (IsAssistantError(error) || error is OperationCanceledException) { }
    }

    private async Task<IntelligenceReply> RequestReplyAsync(string text, ScreenTarget? target, ConversationTurn? replace,
        QwenProfile selectedProfile, int residency, Action<string> partial, Action<IntelligenceStage> progress,
        CancellationToken token)
    {
        string? native = null;
        token.ThrowIfCancellationRequested();
        if (target is null)
        {
            var commandText = text.Trim().TrimEnd('.', '?', '!');
            if (WindowsSystem.Parse(commandText) is { } command)
                native = await WindowsSystem.ExecuteAsync(command, token);
            else if (launchApp is not null && IsAppLaunch(commandText))
                native = await launchApp(commandText[5..].Trim(), token);
            else if (commandText.Equals("what time is it", StringComparison.OrdinalIgnoreCase) ||
                commandText.Equals("current time", StringComparison.OrdinalIgnoreCase))
                native = $"It’s {DateTime.Now:t}.";
        }
        if (native is not null)
        {
            if (token.IsCancellationRequested) return new(Generation: new(native, false));
            // Keep deterministic controls functional even if the conversation store is unavailable.
            try
            {
                return await IntelligenceChannel.SendAsync(new(IntelligenceOperation.RecordTurn, root,
                    Question: text, Thread: thread, NativeAnswer: native, Project: project), token);
            }
            catch (IOException) { return new(Generation: new(native, false)); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(Generation: new(native, false)); }
        }
        token.ThrowIfCancellationRequested();
        var context = target is null ? null : $"Window: {target.Title}\nControl: {target.Control}\nSelected text: {target.SelectedText}";
        var routeTools = target is null && (text.Contains("database status", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("local time", StringComparison.OrdinalIgnoreCase));
        return await IntelligenceChannel.StreamReplyAsync(new(IntelligenceOperation.Ask, root,
            Question: text, Quiet: quiet, Thread: thread, ReplaceTurn: replace?.Id ?? Guid.Empty,
            ScreenContext: context, UseTools: routeTools, Project: project, Profile: selectedProfile,
            ResidencySeconds: residency), partial, token, progress);
    }

    private bool IsNative(string text) => WindowsSystem.Parse(text.Trim().TrimEnd('.', '?', '!')) is not null ||
        IsAppLaunch(text) || text.StartsWith("what time is it", StringComparison.OrdinalIgnoreCase);
    private static bool IsAppLaunch(string text) => text.StartsWith("open ", StringComparison.OrdinalIgnoreCase) && text.Length > 5;

    private static bool IsAssistantError(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException or
        InvalidOperationException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or ElementNotAvailableException;

    private Task ShowUtility(Window utility)
    {
        utility.Owner = this;
        utility.ShowDialog();
        return Task.CompletedTask;
    }

    private async Task BrowseKnowledgeAsync()
    {
        if (work is not null) return;
        try
        {
            var response = await IntelligenceChannel.SendAsync(new(IntelligenceOperation.BrowseKnowledge, root, Project: project), lifetime.Token);
            if (closed) return;
            var rows = response.Knowledge ?? [];
            if (rows.Length == 0) { SetStatus("Update the intelligence database in Mercury Desktop to browse source findings."); return; }
            var menu = new ContextMenu { MaxHeight = 440, Placement = PlacementMode.MousePoint };
            foreach (var group in rows.GroupBy(row => row.Source).Take(20))
            {
                var item = new MenuItem { Header = group.Key.Title, ToolTip = group.First().Finding.Text };
                item.Click += async (_, _) =>
                {
                    var error = await openSource(group.Key);
                    if (error is null) Close(); else SetStatus(error);
                };
                menu.Items.Add(item);
            }
            var leads = new MenuItem { Header = "Find research leads" };
            leads.Click += async (_, _) =>
            {
                if (work is not null || closed) return;
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                work = cancel;
                UpdateControls();
                SetStatus("Looking for research leads…");
                try
                {
                    var result = await IntelligenceChannel.SendAsync(new(IntelligenceOperation.ResearchLeads, root,
                        Question: question.Text.Trim(), Quiet: quiet, Thread: thread, Project: project), cancel.Token);
                    if (!closed && result.Turn is { } saved) { turns.Add(saved); history.Add(saved); RenderHistory(); SetStatus(""); }
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { if (!closed) SetStatus(""); }
                catch (Exception error) when (IsAssistantError(error)) { if (!closed) SetStatus(error.Message); }
                finally { work = null; if (!closed) UpdateControls(); }
            };
            menu.Items.Add(leads);
            menu.IsOpen = true;
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception error) when (IsAssistantError(error)) { if (!closed) SetStatus(error.Message); }
    }

    private void ScrollToEnd() => Dispatcher.BeginInvoke(new Action(scroll.ScrollToEnd), System.Windows.Threading.DispatcherPriority.Loaded);

    internal static SearchKind Kind(KnowledgeCitation source) => source.Kind switch
    {
        "note" => SearchKind.Note,
        "project" => SearchKind.Project,
        "recording" => SearchKind.Recording,
        _ => throw new ArgumentException("Unknown source type.")
    };
}
