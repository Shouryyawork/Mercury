using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Foldwell.Storage;
using Foldwell.Views;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.Win32;
using ShapePath = System.Windows.Shapes.Path;

namespace Foldwell;

public partial class MainWindow
{
    private const int MaxSpatialAddressLength = 4096;
    private static readonly Geometry AttachmentOutline = Geometry.Parse("M 6,1 H 22 L 33,12 V 40 Q 33,43 30,43 H 6 Q 2,43 2,40 V 5 Q 2,1 6,1 Z");
    private static readonly Geometry AttachmentFold = Geometry.Parse("M 22,1 V 9 Q 22,12 25,12 H 33");
    private readonly HashSet<(NoteMedia Media, Border Host)> spatialWebCards = [];
    private Guid? focusSpatialText;

    private FrameworkElement CreateSpatialCard(SpatialItem item, bool editable)
    {
        if (item.Kind == SpatialKind.Text) return CreateSpatialText(item, editable);
        var link = Knowledge.Links(item.Markdown).FirstOrDefault();
        try
        {
            return item.Kind switch
            {
                SpatialKind.Image when SpatialMedia(link) is { Image: true } image => CreateSpatialImage(image, editable),
                SpatialKind.Web when SpatialMedia(link) is { Image: false } web => CreateSpatialWeb(web),
                SpatialKind.Recording when Knowledge.LinkId(link?.Url, "audio") is Guid recording =>
                    SpatialScroll(CreateAudioNoteCard(recording, editable, item.Id)),
                SpatialKind.File when Knowledge.LinkId(link?.Url, "asset") is Guid asset =>
                    CreateSpatialFile(asset, LinkLabel(link, "Attachment")),
                SpatialKind.Note when Knowledge.LinkId(link?.Url, "note") is Guid note =>
                    CreateSpatialNote(note, link!.Url!, LinkLabel(link, "Linked note")),
                _ => SpatialLabel("Object content unavailable", 13, "Muted")
            };
        }
        catch (Exception ex) when (IsExpected(ex) || ex is FormatException)
        {
            return SpatialLabel("Object content unavailable", 13, "Muted");
        }
    }

    private FrameworkElement CreateSpatialText(SpatialItem item, bool editable)
    {
        if (editable)
        {
            var noteId = editorNote?.Info.Id;
            var origin = workspace;
            var input = new TextBox
            {
                Text = item.Markdown, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true,
                MaxLength = SpatialLayout.MaxItemMarkdownLength, VerticalContentAlignment = VerticalAlignment.Top,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                BorderBrush = Brushes.Transparent, Background = Brushes.Transparent, Padding = new Thickness(4), MinHeight = 0
            };
            input.SetResourceReference(Control.FontFamilyProperty, "TextFont");
            input.SetBinding(Control.FontSizeProperty, new Binding(nameof(FontSize)) { Source = BodyBox });
            InstallEditorMenu(input);
            AutomationProperties.SetName(input, "Text object");
            AutomationProperties.SetAutomationId(input, $"SpatialText-{item.Id:D}");
            input.TextChanged += (_, _) =>
            {
                if (ReferenceEquals(workspace, origin) && editorNote?.Info.Id == noteId)
                    UpdateSpatialItem(item.Id, input.Text, rebuildContent: false);
            };
            input.Loaded += (_, _) =>
            {
                if (focusSpatialText != item.Id) return;
                focusSpatialText = null;
                input.Focus();
            };
            return input;
        }

        var note = editorNote?.Info;
        var document = new MarkdownPreview(workspace, OpenMarkdownLink, null, OpenWikiLink,
            link => note is not null && workspace.ResolveWiki(note, link.Target) is not null)
            .Render(item.Markdown, NoteTextSize);
        document.PagePadding = new Thickness(4, 3, 4, 0);
        var viewer = new RichTextBox(document)
        {
            IsReadOnly = true, IsDocumentEnabled = true, Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Padding = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        AutomationProperties.SetName(viewer, "Text object");
        InstallEditorMenu(viewer);
        return viewer;
    }

    private FrameworkElement CreateSpatialImage(NoteMedia media, bool editable)
    {
        if (Knowledge.LinkId(media.Url, "asset") is not Guid asset || workspace.AttachmentPath(asset) is not { } path)
            return SpatialLabel("Original image unavailable", 13, "Muted");

        return new SpatialImageFrame(LoadNoteBitmap(path), media.Label, media.Layout,
            editable ? null : () => OpenMarkdownLink(media.Url));
    }

    private FrameworkElement CreateSpatialWeb(NoteMedia media)
    {
        if (!media.Layout.Preview)
        {
            var link = CreateSpatialOpenCard(media.Label, media.Label == media.Url ? null : media.Url,
                "Web link", () => OpenMarkdownLink(media.Url));
            link.ToolTip = media.Url;
            return link;
        }

        var host = new Border { Child = CreateSpatialWebPreview(media) };
        var entry = (media, host);
        host.Loaded += (_, _) => spatialWebCards.Add(entry);
        host.Unloaded += (_, _) => spatialWebCards.Remove(entry);
        return host;
    }

    private FrameworkElement CreateSpatialWebPreview(NoteMedia media)
    {
        var info = workspace.ReadWebPreview(media.Url);
        if (info.Host.Length == 0 && Uri.TryCreate(media.Url, UriKind.Absolute, out var uri))
            info = info with { Title = media.Label, Host = uri.Host };
        var preview = new WebPreviewCard(media.Url, info, () => OpenMarkdownLink(media.Url), media.Layout.Rich)
        {
            MaxWidth = double.PositiveInfinity, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top
        };
        return media.Layout.Rich ? SpatialScroll(preview) : preview;
    }

    private void RefreshSpatialWebPreviews(string url)
    {
        foreach (var (media, host) in spatialWebCards.ToArray())
            if (string.Equals(media.Url, url, StringComparison.Ordinal))
                host.Child = CreateSpatialWebPreview(media);
    }

    private FrameworkElement CreateSpatialFile(Guid id, string label)
    {
        var path = workspace.AttachmentPath(id);
        var available = path is not null && File.Exists(path);
        var name = available ? Path.GetFileName(path)! : label;
        var extension = Path.GetExtension(name).TrimStart('.').ToUpperInvariant();
        var glyph = new Grid
        {
            Width = 38, Height = 46, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6), IsHitTestVisible = false
        };
        AutomationProperties.SetAutomationId(glyph, "AttachmentIcon");
        var outline = new ShapePath { Data = AttachmentOutline, Stretch = Stretch.None, StrokeThickness = 1 };
        outline.SetResourceReference(ShapePath.FillProperty, "Selected");
        outline.SetResourceReference(ShapePath.StrokeProperty, "Accent");
        glyph.Children.Add(outline);
        var fold = new ShapePath { Data = AttachmentFold, StrokeThickness = 1, Stretch = Stretch.None };
        fold.SetResourceReference(ShapePath.StrokeProperty, "Accent");
        glyph.Children.Add(fold);
        if (extension.Length is > 0 and <= 5 && extension.All(char.IsAsciiLetterOrDigit))
        {
            var kind = SpatialLabel(extension, 9, "Accent");
            kind.FontWeight = FontWeights.SemiBold;
            kind.HorizontalAlignment = HorizontalAlignment.Center;
            kind.VerticalAlignment = VerticalAlignment.Bottom;
            kind.Margin = new Thickness(0, 0, 0, 8);
            glyph.Children.Add(kind);
        }
        var caption = SpatialLabel(name, 12, available ? "Ink" : "Muted");
        caption.TextAlignment = TextAlignment.Center;
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        caption.MaxHeight = 32;
        var content = new Grid { VerticalAlignment = VerticalAlignment.Center };
        content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetRow(caption, 1);
        content.Children.Add(glyph);
        content.Children.Add(caption);
        var button = SpatialOpenButton(available ? $"Open file, {name}" : $"File unavailable, {name}", () => OpenMarkdownLink($"asset:{id:N}"));
        button.SetResourceReference(StyleProperty, "Ghost");
        button.Padding = new Thickness(5, 1, 5, 1);
        button.VerticalAlignment = VerticalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.MinHeight = 0;
        button.IsEnabled = available;
        button.Content = content;
        return button;
    }

    private FrameworkElement CreateSpatialNote(Guid id, string url, string label)
    {
        if (!workspace.Notes.TryGetValue(id, out var note))
            return CreateSpatialOpenCard(label, "Linked note unavailable", "Note", null);
        var location = note.Info.State == EntryState.Trash || workspace.ProjectIsTrashed(note.Info.ProjectId)
            ? "In Trash" : Place(note.Info);
        return CreateSpatialOpenCard(note.Info.Title, location, "Note", () => OpenMarkdownLink(url));
    }

    private static FrameworkElement CreateSpatialOpenCard(string title, string? detail, string kind, Action? open)
    {
        var labels = new StackPanel();
        var heading = SpatialLabel(title, 14, open is null ? "Ink" : "Accent");
        heading.FontWeight = FontWeights.SemiBold;
        heading.TextWrapping = TextWrapping.NoWrap;
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        labels.Children.Add(heading);
        if (!string.IsNullOrWhiteSpace(detail))
        {
            var subtitle = SpatialLabel(detail, 12, "Muted");
            subtitle.TextWrapping = TextWrapping.NoWrap;
            subtitle.TextTrimming = TextTrimming.CharacterEllipsis;
            subtitle.Margin = new Thickness(0, 3, 0, 0);
            labels.Children.Add(subtitle);
        }

        if (open is null) return labels;
        var button = SpatialOpenButton($"Open {kind.ToLowerInvariant()}, {title}", open);
        button.Content = labels;
        return button;
    }

    private static Button SpatialOpenButton(string label, Action open)
    {
        var button = new Button
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top,
            Padding = new Thickness(9, 6, 9, 7), Cursor = Cursors.Hand, ToolTip = label
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => open();
        return button;
    }

    private static TextBlock SpatialLabel(string text, double size, string brush)
    {
        var label = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return label;
    }

    private static ScrollViewer SpatialScroll(FrameworkElement child) => new()
    {
        Content = child, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
    };

    private static NoteMedia? SpatialMedia(LinkInline? link) => link is null ? null : NoteMedia.FromLink(link);

    private static string LinkLabel(LinkInline? link, string fallback)
    {
        if (link is null) return fallback;
        var label = string.Concat(link.Descendants<LiteralInline>().Select(part => part.Content.ToString()));
        return string.IsNullOrWhiteSpace(label) ? fallback : label;
    }

    private (string Label, Action Action)[] SpatialCardCommands(SpatialItem item)
    {
        if (!CanEditSpatial) return [];
        var link = Knowledge.Links(item.Markdown).FirstOrDefault();
        if (link?.Url is not { } url) return [];
        var media = SpatialMedia(link);
        switch (item.Kind)
        {
            case SpatialKind.Image when media is { Image: true }:
                return
                [
                    ("Crop image…", () => CropSpatialImage(item.Id)),
                    ("Edit image description…", () => DescribeSpatialImage(item.Id)),
                    ("Open original image", () => OpenMarkdownLink(url))
                ];
            case SpatialKind.Web when media is { Image: false }:
                return SpatialWebCommands(item.Id, media);
            case SpatialKind.Recording when Knowledge.LinkId(url, "audio") is Guid:
                return [("Open recording", () => OpenMarkdownLink(url))];
            case SpatialKind.File when Knowledge.LinkId(url, "asset") is Guid:
                return [("Open original file", () => OpenMarkdownLink(url))];
            case SpatialKind.Note when Knowledge.LinkId(url, "note") is Guid:
                return [("Open linked note", () => OpenMarkdownLink(url))];
            default:
                return [];
        }
    }

    private (string Label, Action Action)[] SpatialWebCommands(Guid id, NoteMedia media)
    {
        var url = media.Url;
        var commands = new List<(string, Action)>
        {
            ("Open link", () => OpenMarkdownLink(url)),
            ("Copy link address", () => Run(() => Clipboard.SetText(url), "Copy link address")),
            ("Edit address…", () => AddSpatialWebLink(existing: id)),
            ("Show as link", () => SetSpatialWebMode(id, preview: false, rich: false)),
            ("Show as compact card", () => SetSpatialWebMode(id, preview: true, rich: false)),
            ("Show as rich preview", () => SetSpatialWebMode(id, preview: true, rich: true))
        };
        if (media.Layout.Preview && Workspace.IsWebPreviewUrl(url))
            commands.Add(("Refresh preview", () => FetchPreview(url, refresh: true)));
        return [.. commands];
    }

    private void SetSpatialWebMode(Guid id, bool preview, bool rich) => Run(() =>
    {
        if (FindSpatialMedia(id, SpatialKind.Web) is not { Image: false } media) return;
        UpdateSpatialItem(id, media.ToMarkdown(media.Layout with { Preview = preview, Rich = rich }));
        if (preview && Workspace.IsWebPreviewUrl(media.Url)) FetchPreview(media.Url);
    }, "Change link display");

    private NoteMedia? FindSpatialMedia(Guid id, SpatialKind kind) =>
        CanEditSpatial && FindSpatialItem(id) is { } item && item.Kind == kind
            ? SpatialMedia(Knowledge.Links(item.Markdown).FirstOrDefault()) : null;

    private void CropSpatialImage(Guid id) => Run(() =>
    {
        if (FindSpatialMedia(id, SpatialKind.Image) is not { Image: true } media ||
            Knowledge.LinkId(media.Url, "asset") is not Guid asset || workspace.AttachmentPath(asset) is not { } path)
            return;
        var crop = new ImageCropEditor(LoadNoteBitmap(path), media.Layout.Crop);
        var dialog = new LocalDialog(this, "Crop image", "Drag the crop edges or move the selected area. Mercury keeps the original image.");
        dialog.Width = Math.Min(730, SystemParameters.WorkArea.Width - 32);
        dialog.Add(crop);
        dialog.Buttons("Apply crop");
        if (dialog.ShowDialog() == true)
            UpdateSpatialItem(id, media.ToMarkdown(media.Layout with { Crop = crop.Region == ImageCrop.Full ? null : crop.Region }));
    }, "Crop image");

    private void DescribeSpatialImage(Guid id) => Run(() =>
    {
        if (FindSpatialMedia(id, SpatialKind.Image) is not { Image: true } media) return;
        if (TextPrompt("Edit image description", "Description", media.Label) is { } description)
            UpdateSpatialItem(id, (media with { Label = description }).ToMarkdown(media.Layout));
    }, "Edit image description");

    private (string Label, Action Action)[] SpatialAddCommands(Point? location = null) =>
    [
        ("Text", () => AddSpatialText(location)),
        ("Photos…", () => AddSpatialFiles(location, imagesOnly: true)),
        ("Website preview…", () => AddSpatialWebLink(location)),
        ("File…", () => AddSpatialFiles(location)),
        ("Recording…", () => AddSpatialRecording(location)),
        ("Note card…", () => AddSpatialNoteLink(location))
    ];

    private void AddSpatialText(Point? location = null)
    {
        if (InsertSpatialItem(SpatialKind.Text, "", 280, 152, location) is { } item)
            focusSpatialText = item.Id;
    }

    private void AddSpatialWebLink(Point? location = null, Guid? existing = null) => Run(() =>
    {
        if (!CanEditSpatial) return;
        var current = existing is Guid id ? FindSpatialMedia(id, SpatialKind.Web) : null;
        if (existing is not null && current is null) return;
        var address = TextPrompt(current is null ? "Add web link" : "Edit web link", "Address", current?.Url ?? "https://");
        if (address is null) return;
        if (!IsSpatialWebAddress(address))
        {
            Status("Enter a complete HTTP or HTTPS address.", error: true);
            return;
        }
        if (existing is not Guid itemId)
        {
            InsertSpatialWebLink(address, location);
            return;
        }
        if (current is null || current.Url == address) return;
        var media = current with { Url = address, Label = current.Label == current.Url ? address : current.Label };
        UpdateSpatialItem(itemId, media.ToMarkdown(media.Layout));
        if (media.Layout.Preview && Workspace.IsWebPreviewUrl(address)) FetchPreview(address);
    }, "Add web link");

    private static bool IsSpatialWebAddress(string address) =>
        address.Length <= MaxSpatialAddressLength && NoteMedia.IsWebAddress(address);

    private void InsertSpatialWebLink(string address, Point? location)
    {
        var preview = Workspace.IsWebPreviewUrl(address);
        var layout = MediaLayout.ForLink with { Preview = preview };
        var media = new NoteMedia(default, address, address, null, false, layout);
        if (InsertSpatialItem(SpatialKind.Web, media.ToMarkdown(layout), 305, 87, location) is not null && preview)
            FetchPreview(address);
    }

    private void AddSpatialNoteLink(Point? location = null) => Run(() =>
    {
        if (!CanEditSpatial || editorNote is not { } note) return;
        var choice = Choose("Link a note", "Note", NoteChoices(note.Info.Id));
        if (choice is null || editorNote?.Info.Id != note.Info.Id ||
            !workspace.Notes.TryGetValue(choice.Value, out var target)) return;
        InsertSpatialItem(SpatialKind.Note, Knowledge.MakeLink(target.Info.Title, $"note:{target.Info.Id:N}"), 290, 106, location);
    }, "Link a note");

    private void AddSpatialRecording(Point? location = null) => Run(() =>
    {
        if (!CanEditSpatial || editorNote is not { } note) return;
        var choice = Choose("Link a recording", "Recording", RecordingAttachmentChoices());
        if (choice is null || editorNote?.Info.Id != note.Info.Id ||
            !workspace.Recordings.TryGetValue(choice.Value, out var recording)) return;
        InsertSpatialItem(SpatialKind.Recording, AudioAttachment(recording),
            Workspace.RecordingCardWidth, Workspace.RecordingCardHeight, location);
    }, "Link a recording");

    private void AddSpatialFiles(Point? location = null, bool imagesOnly = false) => Run(() =>
    {
        if (!CanEditSpatial || !HasSpatialCapacity(1)) return;
        var picker = new OpenFileDialog { Title = imagesOnly ? "Add images" : "Attach local files", Multiselect = true };
        if (imagesOnly) picker.Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.ico";
        if (picker.ShowDialog(this) == true) _ = AttachSpatialFilesAsync(picker.FileNames, location);
    }, "Choose local files");

    private async Task AttachSpatialFilesAsync(string[] paths, Point? location)
    {
        if (!CanEditSpatial || editorNote is not { } note || !HasSpatialCapacity(paths.Length)) return;
        var origin = workspace;
        var errors = new List<string>();
        try
        {
            var files = await DoWork("Copying attachments…", () =>
            {
                var attached = new List<(Guid Id, string Name)>();
                foreach (var path in paths)
                    try { attached.Add(origin.Attach(path)); }
                    catch (Exception ex) when (IsExpected(ex)) { errors.Add(ex.Message); }
                return attached;
            });
            if (files is null || !ReferenceEquals(workspace, origin) || editorNote?.Info.Id != note.Info.Id) return;
            foreach (var file in files)
            {
                if (InsertSpatialAttachment(file.Id, file.Name, location) is { } item)
                    location = new Point(item.Bounds.X, item.Bounds.Y + item.Bounds.Height + 16);
            }
            if (errors.Count > 0) Status(errors[0], error: true);
        }
        catch (Exception ex) when (IsExpected(ex)) { ShowError("Attach local files", ex); }
    }

    private SpatialItem? InsertSpatialAttachment(Guid id, string name, Point? location)
    {
        var url = $"asset:{id:N}";
        if (!IsImageFile(name))
            return InsertSpatialItem(SpatialKind.File, Knowledge.MakeLink(name, url), 128, 98, location);

        var layout = MediaLayout.ForImage with { Border = "none" };
        var media = new NoteMedia(default, url, Path.GetFileNameWithoutExtension(name), null, true, layout);
        var width = 360d;
        var height = 245d;
        try
        {
            if (workspace.AttachmentPath(id) is { } path)
            {
                var image = LoadNoteBitmap(path);
                var aspect = image.PixelWidth / (double)Math.Max(1, image.PixelHeight);
                width = Math.Clamp(420 * aspect, 105, 360);
                height = Math.Clamp(width / aspect, 62, 420);
            }
        }
        catch (Exception ex) when (IsExpected(ex) || ex is FormatException) { }
        return InsertSpatialItem(SpatialKind.Image, media.ToMarkdown(layout), width, height, location);
    }

    private bool HasSpatialCapacity(int needed)
    {
        if (needed <= SpatialCapacity) return true;
        Status($"There is room for {SpatialCapacity} more objects in this note.", error: true);
        return false;
    }

    private bool TryPasteSpatialData(IDataObject data, Point? location = null, bool includeText = true)
    {
        if (!CanEditSpatial) return false;
        if (ReadSpatialClipboardUrl(data) is { } address)
        {
            InsertSpatialWebLink(address, location);
            return true;
        }
        if (data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            _ = AttachSpatialFilesAsync(files, location);
            return true;
        }
        if (data.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
        {
            if (HasSpatialCapacity(1))
            {
                var (id, name) = workspace.AttachClipboardImage(bitmap);
                InsertSpatialAttachment(id, name, location);
            }
            return true;
        }
        if (data.GetData(DataFormats.UnicodeText) is not string text || text.Length == 0) return false;
        var addressText = text.Trim();
        if (IsSpatialWebAddress(addressText))
        {
            InsertSpatialWebLink(addressText, location);
            return true;
        }
        if (!includeText) return false;
        if (text.Length > SpatialLayout.MaxItemMarkdownLength)
            Status($"A text object can contain up to {SpatialLayout.MaxItemMarkdownLength:N0} characters.", error: true);
        else
            InsertSpatialItem(SpatialKind.Text, text, 280, 152, location);
        return true;
    }

    private static string? ReadSpatialClipboardUrl(IDataObject data)
    {
        foreach (var format in new[] { "UniformResourceLocatorW", "UniformResourceLocator" })
        {
            if (!data.GetDataPresent(format, autoConvert: false)) continue;
            var value = data.GetData(format, autoConvert: false);
            var encoding = format == "UniformResourceLocator" ? Encoding.Latin1 : Encoding.Unicode;
            var text = value switch
            {
                string address => address,
                MemoryStream bytes when bytes.Length <= 2 * (MaxSpatialAddressLength + 1) => encoding.GetString(bytes.ToArray()),
                byte[] bytes when bytes.Length <= 2 * (MaxSpatialAddressLength + 1) => encoding.GetString(bytes),
                _ => null
            };
            if (text?.TrimEnd('\0').Trim() is { } addressText && IsSpatialWebAddress(addressText))
                return addressText;
        }
        return null;
    }
}
