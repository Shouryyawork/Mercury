using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Titanium.Intelligence;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Foldwell.Views;

internal sealed partial class AskTitaniumWindow
{
    private void AttachmentMenu() => OpenMenu(attach,
        ("Choose document or image…", () =>
        {
            var dialog = new OpenFileDialog
            {
                CheckFileExists = true,
                Filter = "Supported files|*.pdf;*.docx;*.md;*.txt;*.eml;*.png;*.jpg;*.jpeg;*.bmp;*.webp|Documents|*.pdf;*.docx;*.md;*.txt;*.eml|Images|*.png;*.jpg;*.jpeg;*.bmp;*.webp"
            };
            if (dialog.ShowDialog(this) == true)
            {
                attachment = dialog.FileName;
                ClearScreen();
                UpdateControls();
                question.Focus();
            }
            return Task.CompletedTask;
        }),
        ("Analyze a PDF page as an image…", ChooseVisualPageAsync),
        ("Remove attachment", attachment is null ? null : () =>
        {
            attachment = null;
            UpdateControls();
            return Task.CompletedTask;
        }));

    private async Task<IntelligenceReply> AnalyzeAttachmentAsync(string file, string prompt, string label, QwenProfile profile, int residency,
        Action<string> partial, Action<IntelligenceStage> progress, CancellationToken token)
    {
        var extension = Path.GetExtension(file).ToLowerInvariant();
        var request = new IntelligenceRequest(IntelligenceOperation.AnalyzeScreenshot, root,
            Question: prompt, Quiet: quiet, Attachment: file, Profile: profile, ResidencySeconds: residency,
            Thread: thread, Project: project, StoreAttachmentTurn: true, AttachmentLabel: label);
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp"))
            return await IntelligenceChannel.StreamReplyAsync(request with { Operation = IntelligenceOperation.AnalyzeDocument }, partial, token, progress);
        if (extension == ".png")
            return await IntelligenceChannel.StreamReplyAsync(request, partial, token, progress);
        var temporary = TemporaryImage();
        try
        {
            await Task.Run(() =>
            {
                var local = DocumentInput.Validate(file, 20 * 1024 * 1024);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 1700;
                using var input = File.OpenRead(local);
                image.StreamSource = input;
                image.EndInit();
                token.ThrowIfCancellationRequested();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var output = File.Open(temporary, FileMode.CreateNew);
                encoder.Save(output);
            }, token);
            return await IntelligenceChannel.StreamReplyAsync(request with { Attachment = temporary }, partial, token, progress);
        }
        finally { DeleteImage(temporary); }
    }

    private async Task ChooseVisualPageAsync()
    {
        if (work is not null || closed) return;
        var select = new OpenFileDialog { Filter = "PDF files (*.pdf)|*.pdf", CheckFileExists = true };
        if (select.ShowDialog(this) != true) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        using var activity = IntelligenceChannel.ObserveStopAll(cancel);
        var selectedProfile = profile;
        work = cancel;
        UpdateControls();
        var temporary = TemporaryImage();
        try
        {
            var local = DocumentInput.Validate(select.FileName, 50 * 1024 * 1024);
            var file = await StorageFile.GetFileFromPathAsync(local).AsTask(cancel.Token);
            var pdf = await PdfDocument.LoadFromFileAsync(file).AsTask(cancel.Token);
            if (closed || pdf.PageCount == 0) return;
            var pageNumber = ChoosePage(pdf.PageCount);
            if (pageNumber is not { } number || closed) return;
            SetStatus($"Rendering page {number}…");
            using var page = pdf.GetPage(number - 1);
            using var rendered = new InMemoryRandomAccessStream();
            var scale = 1700 / Math.Max(page.Size.Width, page.Size.Height);
            await page.RenderToStreamAsync(rendered, new PdfPageRenderOptions
            {
                DestinationWidth = Math.Max(1, (uint)(page.Size.Width * scale)),
                DestinationHeight = Math.Max(1, (uint)(page.Size.Height * scale)),
                BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId
            }).AsTask(cancel.Token);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            using (var input = rendered.GetInputStreamAt(0).AsStreamForRead())
                await input.CopyToAsync(output, cancel.Token);
            if (!closed)
            {
                var text = question.Text.Trim();
                question.Clear();
                await PresentReplyAsync(text.Length == 0 ? $"Analyze {Path.GetFileName(local)}, page {number}." : text,
                    temporary, null, selectedProfile, cancel.Token);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error) when (IsAssistantError(error)) { if (!closed) SetStatus(error.Message); }
        finally
        {
            DeleteImage(temporary);
            if (attachment == temporary) attachment = null;
            work = null;
            if (!closed) UpdateControls();
        }
    }

    private uint? ChoosePage(uint pages)
    {
        var entry = new TextBox { Text = "1", MaxLength = 9, MinWidth = 150, Padding = new(7), Margin = new(0, 6, 0, 10) };
        System.Windows.Automation.AutomationProperties.SetName(entry, "Page number");
        var accept = TextButton("Analyze page");
        accept.IsDefault = true;
        var panel = new StackPanel { Margin = new(18) };
        panel.Children.Add(Label($"Choose page 1–{pages}", 15));
        panel.Children.Add(entry);
        panel.Children.Add(accept);
        var dialog = new Window { Owner = this, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            Title = "PDF page", Background = surface, Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        entry.TextChanged += (_, _) => accept.IsEnabled = uint.TryParse(entry.Text, out var number) && number >= 1 && number <= pages;
        accept.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { entry.Focus(); entry.SelectAll(); };
        return dialog.ShowDialog() == true ? uint.Parse(entry.Text) : null;
    }

    private void ScreenMenu(Button anchor) => OpenMenu(anchor,
        ("Use window, pointer and selected text", () => SelectScreenAsync("context")),
        ("Analyze the active window image", () => SelectScreenAsync("window")),
        ("Analyze the region around the pointer", () => SelectScreenAsync("region")),
        ("Highlight the selected control", screenTarget is null ? null : () => MarkScreenAsync("highlight")),
        ("Circle the selected control", screenTarget is null ? null : () => MarkScreenAsync("circle")),
        ("Point to the selected control", screenTarget is null ? null : () => MarkScreenAsync("arrow")),
        ("Confirm one button action…", screenTarget is { CanInvoke: true } ? InvokeScreenAsync : null),
        ("Remove screen context", !useScreen ? null : () => { ClearScreen(); UpdateControls(); return Task.CompletedTask; }));

    private async Task SelectScreenAsync(string mode)
    {
        if (work is not null || choosingScreen || closed) return;
        choosingScreen = true;
        UpdateControls();
        var token = lifetime.Token;
        var file = mode == "context" ? null : TemporaryImage();
        try
        {
            await ScreenCountdownAsync(token);
            var target = await Task.Run(() =>
            {
                var inspection = ScreenTarget.Inspect();
                if (file is not null) inspection.Capture(file, mode == "region");
                return inspection;
            }, token);
            token.ThrowIfCancellationRequested();
            ClearScreen();
            attachment = null;
            screenTarget = target;
            screenImage = file;
            file = null;
            useScreen = true;
            ActivateAssistant();
            SetStatus("Screen context attached for the next reply.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsAssistantError(error)) { if (!closed) { ActivateAssistant(); SetStatus(error.Message); } }
        finally
        {
            DeleteImage(file);
            choosingScreen = false;
            if (!closed)
            {
                UpdateControls();
                question.Focus();
            }
        }
    }

    private Task MarkScreenAsync(string mode)
    {
        if (screenTarget is { Bounds.IsEmpty: false } target) ScreenGuidanceWindow.ShowMarker(target.Bounds, mode);
        return Task.CompletedTask;
    }

    private async Task InvokeScreenAsync()
    {
        if (screenTarget is not { CanInvoke: true } selected || choosingScreen || work is not null) return;
        if (MessageBox.Show(this, $"Invoke this button in {selected.Title}?\n\n{selected.Control}\n\nReturn to that window and point at the same button.",
            "Confirm one button action", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        choosingScreen = true;
        UpdateControls();
        try
        {
            await ScreenCountdownAsync(lifetime.Token);
            await Task.Run(() => selected.Invoke(lifetime.Token), lifetime.Token);
            if (!closed) SetStatus("Button invoked through Windows UI Automation.");
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception error) when (IsAssistantError(error)) { if (!closed) SetStatus(error.Message); }
        finally { choosingScreen = false; if (!closed) UpdateControls(); }
    }

    private async Task ScreenCountdownAsync(CancellationToken token)
    {
        for (var seconds = 4; seconds > 0; seconds--)
        {
            SetStatus($"Switch to the target app and point at a control. Selecting in {seconds}…");
            await Task.Delay(1000, token);
        }
    }

    private void ClearScreen()
    {
        DeleteImage(screenImage);
        screenImage = null;
        screenTarget = null;
        useScreen = false;
    }

    private static string TemporaryImage() => Path.Combine(Path.GetTempPath(), $"Titanium-screen-{Guid.NewGuid():N}.png");
    private static void DeleteImage(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
