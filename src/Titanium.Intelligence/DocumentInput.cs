using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Titanium.Intelligence;

internal static class DocumentInput
{
    private const int MaxCharacters = 100_000;

    internal static async Task<PdfSource[]> ReadAsync(string file, CancellationToken cancellation)
    {
        var path = Validate(file, maxBytes: 50 * 1024 * 1024);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".md" or ".txt")
        {
            using var reader = new StreamReader(path, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            return [new(null, await ReadBoundedAsync(reader, MaxCharacters, cancellation).ConfigureAwait(false))];
        }
        if (extension is not (".docx" or ".pdf" or ".eml")) throw new IOException("Choose a local PDF, DOCX, Markdown, text or EML file.");
        var settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Foldwell", "Models");
        var converter = Environment.GetEnvironmentVariable("TITANIUM_DOCLING") ?? Path.Combine(settings, "Docling", "docling-rs.exe");
        if (!File.Exists(converter)) throw new IOException("Install the local Docling runtime before analyzing PDF or DOCX files.");
        var start = new ProcessStartInfo(Path.GetFullPath(converter))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(converter))!
        };
        var pdf = extension == ".pdf";
        var models = Environment.GetEnvironmentVariable("DOCLING_RS_MODELS_DIR") ?? Path.Combine(start.WorkingDirectory, ".models");
        var richPdf = pdf && (File.Exists(Path.Combine(models, "layout_heron.onnx")) ||
            File.Exists(Path.Combine(models, "layout_heron_int8.onnx")) || File.Exists(Environment.GetEnvironmentVariable("DOCLING_LAYOUT_ONNX")));
        start.Environment["HF_HUB_OFFLINE"] = "1";
        foreach (var argument in new[] { "--no-url-fetch", "--no-progress", "--image-sources", "none", "--to", pdf ? "json" : "md" })
            start.ArgumentList.Add(argument);
        if (pdf && !richPdf) start.ArgumentList.Add("--text-layer-only");
        start.ArgumentList.Add(path);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(richPdf ? 8 : 2));
        using var job = NativeJob.Create();
        using var process = Process.Start(start) ?? throw new IOException("Docling could not start.");
        if (!NativeJob.AssignProcessToJobObject(job, process.SafeHandle))
        {
            var code = Marshal.GetLastWin32Error();
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
                throw new Win32Exception(code, "Mercury could not attach Docling to its Windows cleanup job.");
            }
        }
        using var cancelled = deadline.Token.Register(job.Dispose);
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
        try
        {
            var text = await ReadBoundedAsync(process.StandardOutput, pdf ? 12_000_000 : MaxCharacters, deadline.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException($"Docling could not convert the document (exit {process.ExitCode}). Check the local runtime and its OCR models.");
            if (string.IsNullOrWhiteSpace(text)) throw new IOException("Docling found no document content.");
            return pdf ? PdfSource.Read(text, richPdf, MaxCharacters) : [new(null, text)];
        }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        { throw new IOException("Local document conversion timed out.", error); }
    }

    internal static string Validate(string file, int maxBytes)
    {
        var path = Path.GetFullPath(file);
        var drive = Path.GetPathRoot(path);
        if (drive is null || drive.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(drive).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("Choose a file on a local drive.");
        var details = new FileInfo(path);
        if (!details.Exists || details.Length is 0 || details.Length > maxBytes)
            throw new IOException($"Select a nonempty file smaller than {maxBytes / (1024 * 1024)} MiB.");
        if ((details.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Choose the original local file.");
        for (var parent = details.Directory; parent is not null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Choose a file in a local folder without redirects.");
        return path;
    }

    private static async Task<string> ReadBoundedAsync(TextReader reader, int limit, CancellationToken cancellation)
    {
        var buffer = new char[4096];
        var result = new StringBuilder();
        while (await reader.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false) is var count && count > 0)
        {
            if (result.Length + count > limit) throw new IOException("The converted document exceeds the local analysis limit. Split it before analysis.");
            result.Append(buffer, 0, count);
        }
        return result.ToString();
    }
}
