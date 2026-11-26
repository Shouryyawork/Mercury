using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Clipboard = Windows.ApplicationModel.DataTransfer.Clipboard;

namespace Foldwell.Search;

internal sealed record ClipboardEntry(ClipboardHistoryItem Item, string? Text, bool HasImage, string Format)
{
    internal string Title
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Text)) return Format;
            var preview = Text.AsSpan().TrimStart();
            var end = preview.IndexOfAny('\r', '\n');
            if (end >= 0) preview = preview[..end];
            return preview.Length > 180 ? preview[..180].ToString() + "…" : preview.ToString();
        }
    }
}

internal static class WindowsClipboardHistory
{
    internal static async Task<(ClipboardEntry[] Items, string Status, bool ShowSettings)> Read(CancellationToken token)
    {
        try
        {
            if (!Clipboard.IsHistoryEnabled())
                return ([], "Clipboard history is off. Turn it on in Windows Clipboard settings to see copied items.", true);
            var start = Stopwatch.GetTimestamp();
            var history = await Clipboard.GetHistoryItemsAsync().AsTask(token);
            SearchDiagnostics.Stage("Windows clipboard history API", start);
            token.ThrowIfCancellationRequested();
            if (history.Status != ClipboardHistoryItemsResultStatus.Success)
                return ([], "Windows clipboard history is unavailable. Press Win+V to check it in Windows.", false);

            var entries = new List<ClipboardEntry>(history.Items.Count);
            foreach (var item in history.Items.OrderByDescending(item => item.Timestamp))
            {
                token.ThrowIfCancellationRequested();
                var content = item.Content;
                var hasImage = content.Contains(StandardDataFormats.Bitmap);
                var hasText = content.Contains(StandardDataFormats.Text);
                string? text = null;
                try
                {
                    if (hasText) text = await content.GetTextAsync().AsTask(token);
                    token.ThrowIfCancellationRequested();
                }
                catch (Exception error) when (Unavailable(error) || error is IOException or FormatException or NotSupportedException or ArgumentException) { }
                var format = hasImage ? "Image" : hasText ? "Text" : content.Contains(StandardDataFormats.Html) ? "Formatted text" : "Clipboard item";
                entries.Add(new(item, text, hasImage, format));
            }
            token.ThrowIfCancellationRequested();
            return (entries.ToArray(), "No items in Windows clipboard history.", false);
        }
        catch (Exception error) when (Unavailable(error))
        {
            return ([], "Windows clipboard history is unavailable. Press Win+V to check it in Windows.", false);
        }
    }

    internal static async Task<BitmapSource?> Preview(ClipboardEntry entry, CancellationToken token)
    {
        try
        {
            var reference = await entry.Item.Content.GetBitmapAsync().AsTask(token);
            using var stream = await reference.OpenReadAsync().AsTask(token);
            using var source = stream.AsStreamForRead();
            token.ThrowIfCancellationRequested();
            var frame = BitmapDecoder.Create(source, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
            source.Position = 0;
            var preview = new BitmapImage();
            preview.BeginInit();
            preview.CacheOption = BitmapCacheOption.OnLoad;
            if (width >= height) preview.DecodePixelWidth = Math.Min(96, width);
            else preview.DecodePixelHeight = Math.Min(96, height);
            preview.StreamSource = source;
            preview.EndInit();
            preview.Freeze();
            return preview;
        }
        catch (Exception error) when (Unavailable(error) || error is IOException or FormatException or NotSupportedException or ArgumentException)
        { return null; }
    }

    internal static bool Restore(ClipboardEntry entry)
    {
        try { return Clipboard.SetHistoryItemAsContent(entry.Item) == SetHistoryItemAsContentStatus.Success; }
        catch (Exception error) when (Unavailable(error)) { return false; }
    }

    internal static bool Delete(ClipboardEntry entry)
    {
        try { return Clipboard.DeleteItemFromHistory(entry.Item); }
        catch (Exception error) when (Unavailable(error)) { return false; }
    }

    private static bool Unavailable(Exception error) =>
        error is COMException or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException;
}
