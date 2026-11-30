using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Foldwell.Storage;
using Foldwell.Views;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Foldwell;

public partial class MainWindow
{
    private const string NoteMediaDragFormat = "Foldwell.NoteMedia";
    private static readonly DependencyProperty NoteMediaProperty = DependencyProperty.RegisterAttached(
        "NoteMedia", typeof(NoteMedia), typeof(MainWindow));
    private readonly Dictionary<string, CancellationTokenSource> previewRequests = new(StringComparer.Ordinal);
    private readonly List<(FrameworkElement Card, MediaLayout Layout)> editCards = [];
    private readonly List<(FrameworkElement Card, MediaLayout Layout)> readCards = [];
    private readonly Dictionary<string, BitmapSource> noteBitmaps = new(StringComparer.OrdinalIgnoreCase);
    private Point mediaPressPoint;
    private FrameworkElement? pressedMedia;
    private NoteImageCard? selectedImage;
    private string? mediaDragToken;
    private bool reprojectingNote;

    private bool CanEditMedia => !busy && editorNote is { Info.State: not EntryState.Trash };

    private void InitializeNoteMedia()
    {
        InitializeVisualEditor();
        DataObject.AddPastingHandler(BodyBox, PasteFromEditor);
        DataObject.AddPastingHandler(VisualBody, PasteFromEditor);
        foreach (var target in new Control[] { BodyBox, VisualBody })
            target.CommandBindings.Add(new CommandBinding(ApplicationCommands.Paste, (_, e) =>
            {
                e.Handled = true;
                Run(() =>
                {
                    var data = Clipboard.GetDataObject();
                    if (data is null) return;
                    var (offset, length) = NoteSelection;
                    if (!PasteEditorObjects(data) &&
                        !(showMarkdown && PasteNoteMedia(data, offset, length, inline: false)) &&
                        data.GetData(DataFormats.UnicodeText) is string text)
                        ReplaceNoteRange(offset, length, text);
                }, "Paste into note");
            }, (_, e) => { e.CanExecute = CanEditMedia; e.Handled = true; }));
        VisualBody.PreviewMouseLeftButtonDown += MediaMouseDown;
        VisualBody.PreviewMouseMove += MediaMouseMove;
        VisualBody.PreviewMouseLeftButtonUp += (_, _) => { if (mediaDragToken is null) pressedMedia = null; };
        VisualBody.PreviewDragOver += MediaDragOver;
        VisualBody.PreviewDrop += MediaDrop;
        VisualBody.PreviewKeyDown += ImageKeyDown;
        VisualBody.SelectionChanged += (_, _) =>
        {
            if (reprojectingNote || selectedImage is null) return;
            if (VisualBody.EmbeddedSpan(selectedImage) is not { } span || VisualBody.SourceSelection != (span.Start, span.Length))
                ClearImageSelection();
        };
        VisualBody.SizeChanged += (_, _) => ResizeNoteCards(VisualBody, editCards);
        ReadViewer.SizeChanged += (_, _) => ResizeNoteCards(ReadViewer, readCards);
        EditorPane.IsVisibleChanged += (_, _) => { if (!EditorPane.IsVisible) ReleaseNoteMedia(); };
        Closed += (_, _) => CancelWebPreviews();

        InstallEditorMenu(TitleBox);
        InstallEditorMenu(TranscriptBox);
        InstallEditorMenu(BodyBox);
        InstallEditorMenu(ReadViewer);
        InstallEditorMenu(VisualBody, e =>
            e.CursorLeft >= 0 && VisualBody.GetPositionFromPoint(Mouse.GetPosition(VisualBody), false) is { } point &&
            FindNoteMedia(VisualBody.SourceOffset(point)) is { } media && CanEditMedia ? MediaCommands(media) : []);
    }

    private void InstallEditorMenu(TextBoxBase editor, Func<ContextMenuEventArgs, (string Label, Action Action)[]>? extras = null)
    {
        var menu = BuildMenu();
        editor.ContextMenu = menu;
        editor.ContextMenuOpening += (_, e) =>
        {
            if (editor == VisualBody && FindMediaCard(e.OriginalSource as DependencyObject) is { ContextMenu: not null }) return;
            menu.Items.Clear();
            if (extras?.Invoke(e) is { Length: > 0 } commands) AddMenuItems(menu, commands);
            var pointer = e.CursorLeft >= 0 && e.CursorTop >= 0;
            PlaceMenuInWindow(menu, editor, alignRight: false,
                atPointer: pointer ? editor.PointToScreen(Mouse.GetPosition(editor)) : null);
            var history = menu.Items.Count;
            if (!editor.IsReadOnly)
            {
                AddEditCommand("Undo", ApplicationCommands.Undo);
                AddEditCommand("Redo", ApplicationCommands.Redo);
            }
            if (history > 0 && menu.Items.Count > history) AddSeparator(history);
            var edit = menu.Items.Count;
            if (!editor.IsReadOnly) AddEditCommand("Cut", ApplicationCommands.Cut);
            AddEditCommand("Copy", ApplicationCommands.Copy);
            if (!editor.IsReadOnly) AddEditCommand("Paste", ApplicationCommands.Paste);
            AddEditCommand("Select all", ApplicationCommands.SelectAll);
            if (edit > 0 && menu.Items.Count > edit) AddSeparator(edit);
            e.Handled = menu.Items.Count == 0;
        };

        void AddEditCommand(string label, RoutedCommand command)
        {
            if (!command.CanExecute(null, editor)) return;
            var item = new MenuItem { Header = label, Command = command, CommandTarget = editor };
            item.SetResourceReference(StyleProperty, "MenuItemStyle");
            menu.Items.Add(item);
        }

        void AddSeparator(int position)
        {
            var separator = new Separator();
            separator.SetResourceReference(StyleProperty, "MenuSeparatorStyle");
            menu.Items.Insert(position, separator);
        }
    }

    private void PasteFromEditor(object sender, DataObjectPastingEventArgs e)
    {
        if (!CanEditMedia) return;
        try
        {
            var (offset, length) = NoteSelection;
            if (PasteEditorObjects(e.DataObject) || showMarkdown && PasteNoteMedia(e.DataObject, offset, length, inline: false))
                e.CancelCommand();
            else if (ReferenceEquals(sender, VisualBody))
            {
                e.CancelCommand();
                if (e.DataObject.GetData(DataFormats.UnicodeText) is string text)
                    ReplaceNoteRange(offset, length, text);
            }
        }
        catch (Exception ex) when (IsExpected(ex)) { e.CancelCommand(); ShowError("Paste into note", ex); }
    }

    private bool PasteEditorObjects(IDataObject data) =>
        !showMarkdown && CanEditSpatial && (data.GetDataPresent(SpatialClipboardFormat, false)
            ? PasteSpatialObjects(data, null) : TryPasteSpatialData(data, includeText: false));

    private bool PasteNoteMedia(IDataObject data, int offset, int selected, bool inline)
    {
        string markup;
        string? previewUrl = null;
        if (data.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
        {
            var (id, _) = workspace.AttachClipboardImage(bitmap);
            markup = new NoteMedia(default, $"asset:{id:N}", "Pasted image", null, true, MediaLayout.ForImage)
                .ToMarkdown(MediaLayout.ForImage);
        }
        else if (data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files && files.All(IsImageFile))
        {
            markup = string.Join("\n", files.Select(file =>
            {
                var (id, name) = workspace.Attach(file);
                return new NoteMedia(default, $"asset:{id:N}", Path.GetFileNameWithoutExtension(name), null, true, MediaLayout.ForImage)
                    .ToMarkdown(MediaLayout.ForImage);
            }));
            inline = inline && files.Length == 1;
        }
        else if ((ReadSpatialClipboardUrl(data) ?? (data.GetData(DataFormats.UnicodeText) as string)?.Trim()) is { } address &&
                 IsSpatialWebAddress(address))
        {
            var layout = MediaLayout.ForLink with { Preview = Workspace.IsWebPreviewUrl(address) };
            if (layout.Preview) previewUrl = address;
            markup = new NoteMedia(default, address, address, null, false, layout).ToMarkdown(layout);
        }
        else return false;

        var raw = BodyBox.Text.Remove(offset, selected);
        var updated = InsertMedia(raw, offset, markup, inline);
        if (SaveMediaText(updated, offset + updated.Length - raw.Length) && previewUrl is not null) FetchPreview(previewUrl);
        return true;
    }

    private static bool IsImageFile(string file) => Path.GetExtension(file).ToLowerInvariant() is
        ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".ico";

    private void ReleaseNoteMedia()
    {
        formatTimer?.Stop();
        editCards.Clear();
        readCards.Clear();
        noteBitmaps.Clear();
        ClearImageSelection();
        pressedMedia = null;
#if MERCURY_FULL
        markedPreview = null;
#endif
        ReadViewer.Document = new FlowDocument();
        reprojectingNote = true;
        try { VisualBody.LoadMarkdown(""); }
        finally { reprojectingNote = false; }
    }

    private void RefreshNoteProjection()
    {
        formatTimer?.Stop();
        if (editorNote is null) return;
        if (ReadViewer.Visibility == Visibility.Visible)
        {
            var scroll = loadingEditor ? 0 : ReadViewer.VerticalOffset;
            readCards.Clear();
            var preview = new MarkdownPreview(workspace, OpenMarkdownLink,
                editorNote.Info.State == EntryState.Trash ? null : ToggleChecklist,
                OpenWikiLink, link => workspace.ResolveWiki(editorNote.Info, link.Target) is not null,
                media => CreateNoteMedia(media, editing: false), id => CreateAudioNoteCard(id, editable: false))
                .Render(BodyBox.Text, NoteTextSize);
            ReadViewer.Document = preview;
            RestoreScroll(ReadViewer, preview, scroll);
        }
        else if (!showMarkdown)
        {
            var scroll = loadingEditor ? 0 : VisualBody.VerticalOffset;
            var (start, length) = VisualBody.SourceSelection;
            editCards.Clear();
            ClearImageSelection();
            reprojectingNote = true;
            try
            {
                VisualBody.LoadMarkdown(BodyBox.Text, media => CreateNoteMedia(media, editing: true),
                    id => CreateAudioNoteCard(id, editable: true));
                SelectNoteSource(start, length, focus: false);
                RestoreScroll(VisualBody, VisualBody.Document, scroll);
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                showMarkdown = true;
                SetEditSurfaceVisibility(reading: false);
                SelectNoteSource(start, length, focus: false);
                Status("The visual editor could not load this note. Markdown source is available.", error: true);
            }
            finally { reprojectingNote = false; }
        }
        QueueJournalLayout();
    }

    private void RestoreScroll(RichTextBox editor, FlowDocument document, double scroll)
    {
        if (scroll <= 0) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (ReferenceEquals(editor.Document, document)) editor.ScrollToVerticalOffset(scroll);
        }));
    }

    private double AvailableCardWidth(RichTextBox editor, MediaLayout layout)
    {
        var available = Math.Max(72, (editor.ActualWidth > 0 ? editor.ActualWidth : EditorPane.ActualWidth) - 32);
        return layout.Flow != MediaFlow.Inline && available > 276 ? available - 180 : available;
    }

    private void ResizeNoteCards(RichTextBox editor, List<(FrameworkElement Card, MediaLayout Layout)> cards)
    {
        foreach (var (card, layout) in cards)
        {
            var width = AvailableCardWidth(editor, layout);
            if (card is NoteImageCard image) image.SetAvailableWidth(width);
            else card.MaxWidth = Math.Min(layout.Width, width);
        }
    }

    private BitmapSource LoadNoteBitmap(string path)
    {
        if (noteBitmaps.TryGetValue(path, out var bitmap)) return bitmap;
        if (noteBitmaps.Count >= 6) noteBitmaps.Clear();
        bitmap = NoteImageCard.Decode(path);
        noteBitmaps.Add(path, bitmap);
        return bitmap;
    }

    private FrameworkElement? CreateNoteMedia(NoteMedia media, bool editing)
    {
        try
        {
            var width = AvailableCardWidth(editing ? VisualBody : ReadViewer, media.Layout);
            FrameworkElement card;
            if (media.Image)
            {
                if (Knowledge.LinkId(media.Url, "asset") is not Guid id || workspace.AttachmentPath(id) is not { } path) return null;
                NoteImageCard? image = null;
                image = new NoteImageCard(LoadNoteBitmap(path), media.Label, media.Layout, width, editing ? newWidth =>
                {
                    if (image is null || ResolveMedia(image) is not { } current) return;
                    ChangeMediaLayout(current, current.Layout with { Width = newWidth }, reselect: true,
                        focusResize: image.ResizeHasFocus);
                } : null);
                card = image;
            }
            else
            {
                card = new WebPreviewCard(media.Url, workspace.ReadWebPreview(media.Url), () => OpenMarkdownLink(media.Url), media.Layout.Rich);
                card.MaxWidth = Math.Min(media.Layout.Width, width);
            }
            (editing ? editCards : readCards).Add((card, media.Layout));
            if (editing)
            {
                card.SetValue(NoteMediaProperty, media);
                AttachContextMenu(card, () => ResolveMedia(card) is { } current ? MediaCommands(current) : []);
            }
            return card;
        }
        catch (Exception ex) when (IsExpected(ex) || ex is FormatException) { return null; }
    }

    private NoteMedia? FindNoteMedia(int position) => Knowledge.Links(BodyBox.Text)
        .Where(link => link.Span.Start <= position && link.Span.End >= position)
        .Select(NoteMedia.FromLink).FirstOrDefault(media => media is not null);

    private NoteMedia? ResolveMedia(FrameworkElement card)
    {
        if (card.GetValue(NoteMediaProperty) is not NoteMedia media || VisualBody.EmbeddedSpan(card) is not { } span)
            return null;
        return media with { Span = span };
    }

    private (string Label, Action Action)[] MediaCommands(NoteMedia media)
    {
        var layout = media.Layout;
        var entries = new List<(string, Action)>();
        if (CanEditSpatial)
            entries.Add(("Make freely movable", () => DetachInlineMedia(media)));
        if (media.Image)
        {
            entries.Add(("Edit image…", () => EditImage(media)));
            entries.Add(("Open original image", () => OpenMarkdownLink(media.Url)));
        }
        else
        {
            entries.Add((layout.Preview ? "Show link only" : "Show preview",
                () => ChangeMediaLayout(media, layout with { Preview = !layout.Preview })));
            if (layout.Preview) entries.Add(("Refresh preview", () => FetchPreview(media.Url, refresh: true)));
        }
        if (layout.Preview)
        {
            entries.Add(("Place inline", () => ChangeMediaLayout(media, layout with { Flow = MediaFlow.Inline })));
            entries.Add(("Wrap text on the right", () => ChangeMediaLayout(media, layout with { Flow = MediaFlow.Left })));
            entries.Add(("Wrap text on the left", () => ChangeMediaLayout(media, layout with { Flow = MediaFlow.Right })));
            if (!media.Image)
            {
                entries.Add(("Small width", () => ChangeMediaLayout(media, layout with { Width = 240 })));
                entries.Add(("Medium width", () => ChangeMediaLayout(media, layout with { Width = 360 })));
                entries.Add(("Wide", () => ChangeMediaLayout(media, layout with { Width = 580 })));
            }
        }
        if (media.Image)
        {
            entries.Add(("No border", () => ChangeMediaLayout(media, layout with { Border = "none" })));
            entries.Add(("Thin border", () => ChangeMediaLayout(media, layout with { Border = "line" })));
            entries.Add(("Rounded border", () => ChangeMediaLayout(media, layout with { Border = "rounded" })));
            entries.Add(("Accent border", () => ChangeMediaLayout(media, layout with { Border = "accent" })));
        }
        entries.Add(("Move to start of note", () => MoveMedia(media, 0, inline: false)));
        entries.Add(("Move to end of note", () => MoveMedia(media, BodyBox.Text.Length, inline: false)));
        if (media.Image) entries.Add(("Remove image from note", () => RemoveMedia(media)));
        return [.. entries];
    }

    private void ChangeMediaLayout(NoteMedia media, MediaLayout layout, bool reselect = false, bool focusResize = false) => Run(() =>
    {
        if (!CanEditMedia || !CurrentMediaSpan(media) || layout == media.Layout) return;
        layout = layout with { Width = Math.Clamp(layout.Width, NoteImageCard.MinimumWidth, NoteImageCard.MaximumWidth) };
        var updated = BodyBox.Text.Remove(media.Span.Start, media.Span.Length).Insert(media.Span.Start, media.ToMarkdown(layout));
        if (SaveMediaText(updated, media.Span.Start) && !media.Image && layout.Preview && !media.Layout.Preview)
            FetchPreview(media.Url);
        if (reselect) SelectImageAt(media.Span.Start, focusResize);
    }, "Update note media");

    private void EditImage(NoteMedia media) => Run(() =>
    {
        if (!CanEditMedia || !CurrentMediaSpan(media) || Knowledge.LinkId(media.Url, "asset") is not Guid id ||
            workspace.AttachmentPath(id) is not { } path)
            return;
        var crop = new ImageCropEditor(LoadNoteBitmap(path), media.Layout.Crop);
        var dialog = new LocalDialog(this, "Edit image", "Drag the crop edges or move the selected area. The original image stays attached.");
        dialog.Width = Math.Min(730, SystemParameters.WorkArea.Width - 32);
        dialog.Add(crop);
        dialog.Buttons("Apply crop");
        if (dialog.ShowDialog() == true)
            ChangeMediaLayout(media, media.Layout with { Crop = crop.Region == ImageCrop.Full ? null : crop.Region }, reselect: true);
    }, "Edit image");

    private bool CurrentMediaSpan(NoteMedia media)
    {
        var body = BodyBox.Text;
        return media.Span.Start >= 0 && media.Span.End < body.Length && media.Span.Length > 0 &&
            Knowledge.Links(body).Any(link => link.Span.Equals(media.Span) && link.Url == media.Url);
    }

    private bool SaveMediaText(string text, int offset)
    {
        if (!CanEditMedia || text == BodyBox.Text) return false;
        ReplaceNoteBody(text, offset);
        if (ActiveEditor.IsVisible) ActiveEditor.Focus();
        return TrySaveNote(showDialog: true);
    }

    private static string InsertMedia(string text, int offset, string markdown, bool inline)
    {
        var before = offset == 0 ? "" : inline ? " " : "\n\n";
        var after = offset == text.Length ? "" : inline ? " " : "\n\n";
        return text.Insert(offset, before + markdown + after);
    }

    private static FrameworkElement? FindMediaCard(DependencyObject? source)
    {
        for (var item = source; item is not null; item = MediaParent(item))
        {
            if (item is FrameworkElement card && card.GetValue(NoteMediaProperty) is NoteMedia) return card;
            if (item is RichTextBox) break;
        }
        return null;
    }

    private static DependencyObject? MediaParent(DependencyObject item) => item switch
    {
        Visual visual => VisualTreeHelper.GetParent(visual) ?? LogicalTreeHelper.GetParent(visual),
        FrameworkContentElement content => content.Parent,
        _ => LogicalTreeHelper.GetParent(item)
    };

    private void MediaMouseDown(object sender, MouseButtonEventArgs e)
    {
        pressedMedia = null;
        if (!CanEditMedia || Keyboard.Modifiers != ModifierKeys.None) return;
        for (var item = e.OriginalSource as DependencyObject; item is not null && item != VisualBody; item = MediaParent(item))
        {
            if (item is Thumb) return;
            if (item is not FrameworkElement card || ResolveMedia(card) is not { } media) continue;
            pressedMedia = card;
            mediaPressPoint = e.GetPosition(VisualBody);
            if (card is NoteImageCard image)
            {
                SelectImage(image, media.Span);
                e.Handled = true;
            }
            return;
        }
        ClearImageSelection();
    }

    private void SelectImageAt(int offset, bool focusResize = false)
    {
        foreach (var (card, _) in editCards)
            if (card is NoteImageCard image && VisualBody.EmbeddedSpan(image) is { } span && span.Start == offset)
            {
                SelectImage(image, span);
                if (focusResize) image.FocusResizeHandle();
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(image.BringIntoView));
                break;
            }
    }

    private void SelectImage(NoteImageCard image, SourceSpan span)
    {
        ClearImageSelection();
        VisualBody.SelectSource(span.Start, span.Length);
        selectedImage = image;
        image.Selected = true;
        VisualBody.SelectionOpacity = 0;
        image.Focus();
    }

    private void ClearImageSelection()
    {
        if (selectedImage is not null) selectedImage.Selected = false;
        selectedImage = null;
        VisualBody.ClearValue(TextBoxBase.SelectionOpacityProperty);
    }

    private void ImageKeyDown(object sender, KeyEventArgs e)
    {
        if (!CanEditMedia || Keyboard.FocusedElement is not NoteImageCard image || ResolveMedia(image) is not { } media)
            return;
        switch (e.Key)
        {
            case Key.Delete:
            case Key.Back:
                RemoveMedia(media);
                break;
            case Key.Enter:
                EditImage(media);
                break;
            case Key.Escape:
                ClearImageSelection();
                SelectNoteSource(media.Span.End + 1);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void RemoveMedia(NoteMedia media) => Run(() =>
    {
        if (CurrentMediaSpan(media))
            SaveMediaText(BodyBox.Text.Remove(media.Span.Start, media.Span.Length), media.Span.Start);
    }, "Remove image from note");

    private void MediaMouseMove(object sender, MouseEventArgs e)
    {
        if (pressedMedia is null || mediaDragToken is not null || e.LeftButton != MouseButtonState.Pressed) return;
        var travel = e.GetPosition(VisualBody) - mediaPressPoint;
        if (Math.Abs(travel.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(travel.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        formatTimer?.Stop();
        e.Handled = true;
        mediaDragToken = Guid.NewGuid().ToString("N");
        try { DragDrop.DoDragDrop(VisualBody, new DataObject(NoteMediaDragFormat, mediaDragToken), DragDropEffects.Move); }
        finally { pressedMedia = null; mediaDragToken = null; }
    }

    private bool IsNoteMediaDrag(DragEventArgs e) => CanEditMedia && pressedMedia is not null && mediaDragToken is not null &&
        e.Data.GetDataPresent(NoteMediaDragFormat) && Equals(e.Data.GetData(NoteMediaDragFormat), mediaDragToken);

    private void MediaDragOver(object sender, DragEventArgs e)
    {
        var move = IsNoteMediaDrag(e);
        var files = CanEditSpatial && HasSpatialDropData(e.Data);
        if (!move && !files) return;
        var position = e.GetPosition(VisualBody);
        if (position.Y < 28) VisualBody.ScrollToVerticalOffset(Math.Max(0, VisualBody.VerticalOffset - 15));
        else if (position.Y > VisualBody.ActualHeight - 28)
            VisualBody.ScrollToVerticalOffset(VisualBody.VerticalOffset + 15);
        e.Effects = move ? DragDropEffects.Move : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void MediaDrop(object sender, DragEventArgs e)
    {
        var move = IsNoteMediaDrag(e);
        if (!CanEditMedia || !move && (!CanEditSpatial || !HasSpatialDropData(e.Data))) return;
        e.Handled = true;
        var location = SpatialDropPosition(e);
        if (move && pressedMedia is not null && ResolveMedia(pressedMedia) is { } media)
            DetachInlineMedia(media, location);
        else if (!move)
            Run(() => TryPasteSpatialData(e.Data, location, includeText: false), "Insert note objects");
    }

    private void DetachInlineMedia(NoteMedia media, Point? location = null) => Run(() =>
    {
        if (!CanEditSpatial || !CurrentMediaSpan(media)) return;
        var markdown = media.ToMarkdown(media.Layout with { Flow = MediaFlow.Inline });
        var width = Math.Clamp(media.Layout.Width, 160, 660);
        var height = media.Image ? width * .66 + 28 : 150;
        if (InsertSpatialItem(media.Image ? SpatialKind.Image : SpatialKind.Web, markdown, width, height, location) is null)
            return;
        ReplaceNoteBody(BodyBox.Text.Remove(media.Span.Start, media.Span.Length), media.Span.Start);
        TrySaveNote(showDialog: true);
    }, "Move note media");

    private void MoveMedia(NoteMedia media, int offset, bool inline) => Run(() =>
    {
        if (!CanEditMedia || !CurrentMediaSpan(media) || offset >= media.Span.Start && offset <= media.Span.End + 1) return;
        var body = BodyBox.Text;
        var markup = body.Substring(media.Span.Start, media.Span.Length);
        var rest = body.Remove(media.Span.Start, media.Span.Length);
        if (offset > media.Span.End) offset -= media.Span.Length;
        if (SaveMediaText(InsertMedia(rest, offset, markup, inline), offset) && media.Image)
            SelectImageAt(offset + (offset == 0 ? 0 : inline ? 1 : 2));
    }, "Move note media");

    private async void FetchPreview(string url, bool refresh = false)
    {
        if (previewRequests.ContainsKey(url)) return;
        if (previewRequests.Count >= 3) { Status("Finish a link preview before refreshing another one."); return; }
        var origin = workspace;
        var source = editorNote?.Info.Id;
        using var request = new CancellationTokenSource();
        previewRequests[url] = request;
        try
        {
            await origin.FetchWebPreviewAsync(url, request.Token, refresh);
            if (IsLoaded && ReferenceEquals(workspace, origin) && EditorPane.IsVisible)
            {
                RefreshSpatialWebPreviews(url);
                if (editorNote?.Info.Id == source && editCards.Concat(readCards)
                    .Any(item => item.Card is WebPreviewCard { ToolTip: string address } && address == url))
                {
                    RefreshNoteProjection();
#if MERCURY_FULL
                    RefreshNoteConceptHighlights();
#endif
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsExpected(ex) || ex is HttpRequestException)
        {
            if (IsLoaded && ReferenceEquals(workspace, origin)) Status("Preview unavailable. The link is saved in your note.");
        }
        finally { previewRequests.Remove(url); }
    }

    private void CancelWebPreviews()
    {
        foreach (var request in previewRequests.Values) request.Cancel();
    }
}
