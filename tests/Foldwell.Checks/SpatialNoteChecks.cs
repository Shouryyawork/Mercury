using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Foldwell.Storage;
using Foldwell.Views;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static void SpatialNoteChecks(string temp, string shots)
    {
        Directory.CreateDirectory(shots);
        var app = CreateTestApplication();
        var vault = Path.Combine(temp, "journal");
        const string line = "I tested the robot in a quiet room and recorded the battery reading before each run.";
        var body = $"# Robotics journal\r\nFirst line of the entry.\nSecond line remains separate.\n\n{string.Join(" ", Enumerable.Repeat(line, 22))}\n\nEnd of the entry.";
        Guid noteId, photoId, targetId;
        var photoBounds = new SpatialBounds(21.375, 148.625, 235.5, 136.25);
        using (var workspace = new Workspace(vault))
        {
            var target = workspace.CreateNote("Route notes", "Sensor calibration.", null, null);
            targetId = target.Info.Id;
            var note = workspace.CreateNote("A day in the lab", body, null, null);
            noteId = note.Info.Id;
            var pixels = Enumerable.Range(0, 120 * 78).Select(i =>
                i % 120 is > 42 and < 80 && i / 120 is > 19 and < 55 ? 0xFFA2B2B9u : i / 120 > 60 ? 0xFF3C484Eu : 0xFF61717Du).ToArray();
            var bitmap = BitmapSource.Create(120, 78, 96, 96, PixelFormats.Bgra32, null, pixels, 120 * 4);
            var (asset, _) = workspace.AttachClipboardImage(bitmap);
            photoId = Guid.NewGuid();
            var media = new NoteMedia(default, $"asset:{asset:N}", "Field photograph", null, true, MediaLayout.ForImage);
            var layout = SpatialLayout.Create(showCanvas: false);
            layout = layout with
            {
                Items = [.. layout.Items, new(photoId, SpatialKind.Image, photoBounds, media.ToMarkdown(media.Layout)),
                    new(Guid.NewGuid(), SpatialKind.Web, new(468.75, 410.5, 260, 108), "[Research reference](https://example.com/research)"),
                    new(Guid.NewGuid(), SpatialKind.Note, new(475, 550, 252, 105), $"[Route notes](note:{targetId:N})")]
            };
            workspace.SaveNote(note with { Info = note.Info with { Spatial = layout } });
            var window = new MainWindow(workspace, new Preferences(Ui: new InterfacePreferences(Scheme: "Dark")), isolated: true)
            {
                Width = 1160, Height = 770, ShowInTaskbar = false
            };
            app.MainWindow = window;
            window.Show();
            Pump();
            Click(Buttons(window).First(button => System.Windows.Automation.AutomationProperties.GetName(button) == note.Info.Title && button.IsVisible));
            Pump(350);
            var edit = Get<VisualNoteEditor>(window, "VisualBody");
            var read = Get<RichTextBox>(window, "ReadViewer");
            var planMode = Get<Button>(window, "PlanModeButton");
            var board = (SpatialCanvas)Get<ScrollViewer>(window, "JournalScroll").Content;
            Check(edit.IsVisible && edit.Markdown == body && HasExclusion(edit), "Journal Edit wraps around an independently positioned photo without rewriting the Markdown");
            Check(board.CardBounds(photoId) == new Rect(photoBounds.X, photoBounds.Y, photoBounds.Width, photoBounds.Height),
                "Journal holds the photo's exact fractional coordinates");
            Check(edit.CaretBrush is SolidColorBrush { Color.R: > 230 } &&
                Get<TextBox>(window, "BodyBox").CaretBrush == edit.CaretBrush, "Dark editing surfaces use a visible light caret");
            Check(SourceEdit.Between("a🦊\r\nz", "a🦉\r\nz") == new SourceEdit(1, "🦊", "🦉"),
                "Rust returns a complete UTF-16 change through the Windows editor bridge");
            var firstWrap = Exclusions(edit).First();
            edit.WrapAround([board.VisualCardBounds(photoId),
                new Rect(468.75, 410.5, 260, 108), new Rect(475, 550, 252, 105)], page: true);
            Check(ReferenceEquals(firstWrap, Exclusions(edit).First()), "An unchanged wrap keeps the native text layout");
            edit.SelectSource(body.IndexOf("Second", StringComparison.Ordinal), 0);
            edit.Selection.Text = "Edited ";
            Pump(800);
            Check(edit.Markdown.Contains("Edited Second line", StringComparison.Ordinal) &&
                workspace.Notes[noteId].Body == body.Replace("Second line", "Edited Second line", StringComparison.Ordinal),
                "Typing with wrapped cards keeps exact Markdown and saves the edit");
            Shot(window, shots, "journal-edit-dark", 1160, 770);
            Click(Get<Button>(window, "ReadTab"));
            Pump(340);
            Check(read.IsVisible && HasExclusion(read), "Read uses the same object placement and exclusion");
            var plain = new TextRange(read.Document.ContentStart, read.Document.ContentEnd).Text;
            Check(plain.Contains("First line of the entry.\r\nEdited Second line", StringComparison.Ordinal),
                "Read keeps intentional line breaks in a continuous writing surface");
            Shot(window, shots, "journal-read-dark", 1160, 770);
            Click(Get<Button>(window, "EditTab"));
            Pump();
            board.Select(photoId);
            var copies = typeof(MainWindow).GetMethod("DuplicateSpatialSelection", BindingFlags.Instance | BindingFlags.NonPublic)!;
            copies.Invoke(window, null);
            Pump(800);
            var duplicate = workspace.Notes[noteId].Info.Spatial!.Items.Last();
            Check(duplicate.Id != photoId && duplicate.Bounds.X == photoBounds.X + 24 && duplicate.Markdown == media.ToMarkdown(media.Layout),
                "Duplicate gives a selected object an independent position with the same original attachment");
            board.DeleteSelection();
            Pump(800);
            var prior = workspace.Notes[noteId];
            Click(planMode);
            Pump(320);
            var plan = workspace.Notes.Values.Single(candidate => candidate.Info.Plan is not null);
            Check(plan.Info.Id != noteId && plan.Info.Plan!.SourceNote == noteId &&
                plan.Body == prior.Body && plan.Info.Spatial!.Items.Single(item => item.Id == photoId).Bounds == photoBounds &&
                workspace.Notes[noteId] == prior, "Plan Mode copies the original text and card placement into a new note");
            Check(Get<Grid>(window, "SpatialHost").IsVisible && Get<FrameworkElement>(window, "PlanTools").IsVisible &&
                !Get<Button>(window, "JournalAddButton").IsVisible && board.Drawing.IsHitTestVisible &&
                board.PlanPageBounds.Contains(board.CardBounds(photoId)), "Plan tools open on a bounded copy with the original media");
            Shot(window, shots, "plan-edit-dark", 1160, 770);
            Click(Get<Button>(window, "ReadTab"));
            Pump(250);
            Check(!Get<FrameworkElement>(window, "PlanTools").IsVisible && !board.Drawing.IsHitTestVisible &&
                Get<Button>(window, "PlanDrawButton").IsVisible, "Done returns to a readable saved plan");
            Click(Get<Button>(window, "PlanReturnButton"));
            Pump(180);
            Check(!Get<Grid>(window, "SpatialHost").IsVisible && edit.IsVisible && workspace.Notes[noteId] == prior,
                "The original note reopens in its regular editor");
            window.Close();
            Pump();
        }
        using (var reopened = new Workspace(vault))
        {
            var saved = reopened.Notes[noteId];
            Check(saved.Info.Spatial!.Items.Single(item => item.Id == photoId).Bounds == photoBounds &&
                saved.Body.Contains("Edited Second line", StringComparison.Ordinal), "Reopening restores both text and exact coordinates");
            Check(reopened.LinkedNotes(saved).Contains(targetId), "Spatial note references reach the graph and backlinks");
            var output = Knowledge.Export(reopened, [saved, reopened.Notes[targetId]], temp, "Markdown");
            var file = Directory.GetFiles(output, "*.md").Select(File.ReadAllText).Single(text => text.Contains("Field photograph", StringComparison.Ordinal));
            Check(file.Contains("https://example.com/research", StringComparison.Ordinal) &&
                file.Contains("Edited Second line", StringComparison.Ordinal) && Directory.GetFiles(output, "*.png", SearchOption.AllDirectories).Length == 1,
                "Portable Markdown export keeps the text, URL and original photo file");
        }
        using (var restored = new Workspace(vault))
        {
            var plan = restored.Notes.Values.Single(note => note.Info.Plan is not null);
            var stroke = new InkStroke(InkTool.Pen, InkColor.Blue, 3, [new(35, 65, .3f), new(80, 100, .8f)]);
            plan = restored.SaveNote(plan with { Info = plan.Info with { Plan = plan.Info.Plan! with { Strokes = [stroke] } } });
            var exported = Knowledge.Export(restored, [plan], temp, "Plan export");
            var drawingPath = Directory.GetFiles(Path.Combine(exported, "files"), "*.svg").Single();
            var doc = System.Xml.Linq.XDocument.Load(drawingPath);
            var path = doc.Root?.Elements().Single(element => element.Name.LocalName == "path");
            Check(path?.Attribute("d") is { Value.Length: > 16 } data && data.Value.TrimStart().StartsWith("M", StringComparison.Ordinal) &&
                File.ReadAllText(Directory.GetFiles(exported, "*.md").Single()).Contains("![Plan drawing](files/", StringComparison.Ordinal),
                "Markdown export includes the Rust-generated ink as a linked vector drawing");
            var window = new MainWindow(restored, new Preferences(Ui: new InterfacePreferences(Scheme: "Light")), isolated: true)
            {
                Width = 1160, Height = 770, ShowInTaskbar = false
            };
            app.MainWindow = window;
            window.Show();
            Pump();
            Click(Buttons(window).First(button => System.Windows.Automation.AutomationProperties.GetName(button) == plan.Info.Title));
            Pump(230);
            var pane = Get<Grid>(window, "SpatialHost");
            var page = (SpatialCanvas)Get<Border>(window, "SpatialViewport").Child;
            var ink = Descendants<PlanInkLayer>(pane).Single();
            var toolbar = Get<Grid>(window, "NoteToolbar");
            Check(pane.IsVisible && !ink.IsHitTestVisible && Get<Button>(window, "PlanDrawButton").IsVisible &&
                !Get<FrameworkElement>(window, "PlanTools").IsVisible, "A saved plan opens in Read with its drawing controls one click away");
            Shot(window, shots, "plan-read-light", 1160, 770);
            Click(Get<Button>(window, "PlanDrawButton"));
            Pump(180);
            Shot(window, shots, "plan-edit-light-compact", 391, 651);
            Check(toolbar.ActualWidth < 468 && Grid.GetRow(Get<FrameworkElement>(window, "NoteToolbarRight")) == 1 &&
                Get<FrameworkElement>(window, "PlanTools").ActualWidth <= pane.ActualWidth &&
                page.ToScreen(page.PlanPageBounds.TopLeft).X >= 0 && page.ToScreen(page.PlanPageBounds.BottomRight).X <= page.ActualWidth,
                "The note toolbar and drawing tools fit a compact window");
            window.Close();
            Pump();
        }
        AttachmentPreviewChecks(temp, shots);
        app.Shutdown();
    }

    private static void AttachmentPreviewChecks(string temp, string shots)
    {
        using var workspace = new Workspace(Path.Combine(temp, "attachments-and-previews"));
        const string prose = "Research notes from the field.";
        const string address = "https://www.wikipedia.org/";
        var filename = Path.Combine(temp, "Field measurements.csv");
        File.WriteAllText(filename, "measurement,value\nrange,25");
        var (asset, name) = workspace.Attach(filename);
        var item = new SpatialItem(Guid.NewGuid(), SpatialKind.File, new(20, 100, 128, 98), Knowledge.MakeLink(name, $"asset:{asset:N}"));
        var layout = SpatialLayout.Create(showCanvas: false);
        var original = workspace.CreateNote("Field measurements", prose, null, null);
        var note = workspace.SaveNote(original with { Info = original.Info with { Spatial = layout with { Items = [.. layout.Items, item] } } });
        const string snippet = "A short cached summary from the source website.";
        var cache = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address))) + ".json";
        LocalFiles.Write(Path.Combine(workspace.Root, Workspace.WebPreviewArea, cache), new WebPreviewSnapshot("Wikipedia", snippet, null));

        var window = new MainWindow(workspace, new Preferences(Ui: new InterfacePreferences(Scheme: "Dark")), isolated: true)
        {
            Width = 1160, Height = 710, ShowInTaskbar = false
        };
        window.Show();
        window.Width = 1160;
        window.Height = 710;
        try
        {
            Pump(140);
            Click(Buttons(window).First(button => AutomationProperties.GetName(button) == note.Info.Title));
            Pump(260);
            var title = Get<TextBox>(window, "TitleBox");
            var editor = Get<VisualNoteEditor>(window, "VisualBody");
            Check(title.ContextMenu?.Style == window.FindResource("MenuStyle") && editor.ContextMenu?.Style == title.ContextMenu.Style &&
                Get<TextBox>(window, "BodyBox").ContextMenu?.Style == title.ContextMenu.Style,
                "Title, visual editor, and Markdown source share the theme-aware context menu");
            Check(window.FindName("NotePhotoButton") is null, "The note toolbar has no separate photos button");
            Check(FindMenuLabels(window, "JournalAddButton").Contains("Photos…"), "Photos are available inside the plus menu");

            editor.SelectSource(prose.Length, 0);
            var data = new DataObject(DataFormats.UnicodeText, address);
            var paste = new DataObjectPastingEventArgs(data, false, DataFormats.UnicodeText) { RoutedEvent = DataObject.PastingEvent };
            editor.RaiseEvent(paste);
            Pump(850);
            var saved = workspace.Notes[note.Info.Id];
            var webItem = saved.Info.Spatial!.Items.Single(card => card.Kind == SpatialKind.Web);
            var runtime = (SpatialCanvas)Get<ScrollViewer>(window, "JournalScroll").Content;
            var web = Descendants<WebPreviewCard>(runtime).Single();
            Check(NoteMedia.FromLink(Knowledge.Links(webItem.Markdown).Single()) is { Layout: { Preview: true, Rich: false }, Url: address } &&
                saved.Body == prose && web.ToolTip as string == address,
                "Pasting a URL creates a compact preview without altering note prose or the original address");
            var viewport = Get<ScrollViewer>(window, "JournalScroll");
            var lastPixel = web.TranslatePoint(new Point(web.ActualWidth, 0), viewport);
            Check(web.ActualWidth >= 160 && lastPixel.X <= Get<FrameworkElement>(window, "EditorPane").ActualWidth + 1,
                "A newly pasted preview fits inside the note viewport");
            Check(Descendants<TextBlock>(web).Any(label => label.Text == snippet) &&
                Descendants<System.Windows.Shapes.Path>(web).Any(glyph => AutomationProperties.GetName(glyph) == "Web preview"),
                "Compact preview renders the cached snippet and globe");
            var file = Buttons(runtime).Single(button => AutomationProperties.GetName(button) == $"Open file, {name}");
            var icon = Descendants<Grid>(file).Single(element => AutomationProperties.GetAutomationId(element) == "AttachmentIcon");
            var fileLabel = Descendants<TextBlock>(file).Single(label => label.Text == name);
            Check(icon.TranslatePoint(default, file).Y + icon.ActualHeight <= fileLabel.TranslatePoint(default, file).Y,
                "The file icon sits above its filename");
            runtime.Select(item.Id);
            Shot(window, shots, "attachment-and-web-dark", 1160, 710);
            Check(web.TranslatePoint(new Point(web.ActualWidth, 0), viewport).X <= Get<FrameworkElement>(window, "EditorPane").ActualWidth + 1,
                "Preview remains within the visible page after layout settles");
            Click(Get<Button>(window, "ReadTab"));
            Pump(250);
            Check(Descendants<WebPreviewCard>(runtime).Any() &&
                Buttons(runtime).Any(button => AutomationProperties.GetName(button) == $"Open file, {name}"),
                "Read displays the same preview and file attachment");
        }
        finally
        {
            window.Close();
            Pump();
        }
    }

    private static bool HasExclusion(RichTextBox box) => Exclusions(box).Any();

    private static IEnumerable<Floater> Exclusions(RichTextBox box) =>
        box.Document.Blocks.OfType<Paragraph>().SelectMany(paragraph => paragraph.Inlines)
            .OfType<Floater>().Where(SpatialTextFlow.IsLayoutOnly);
}
