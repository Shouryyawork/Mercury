using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Foldwell.Storage;

internal static class LocalFiles
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    internal static readonly JsonSerializerOptions CompactJson = new(Json) { WriteIndented = false };

    internal static string LocalPath(string path)
    {
        var full = Path.GetFullPath(path);
        var drive = Path.GetPathRoot(full);
        if (drive is null || drive.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(drive).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("Choose a folder or file on a local drive.");
        return full;
    }

    internal static T Read<T>(string path) where T : class => Read<T>(path, out _);

    internal static T Read<T>(string path, out string text) where T : class
    {
        try
        {
            text = File.ReadAllText(path, Utf8);
            return JsonSerializer.Deserialize<T>(text, Json)
                ?? throw new InvalidDataException("The file is empty.");
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidDataException)
        {
            throw new InvalidDataException($"Could not read {Path.GetFileName(path)}. {ex.Message}", ex);
        }
    }

    internal static void Write<T>(string path, T value, bool replace = true) =>
        WriteText(path, JsonSerializer.Serialize(value, Json), replace);

    internal static void WriteText(string path, string value, bool replace = true) =>
        AtomicWrite(path, replace, stream =>
        {
            using var writer = new StreamWriter(stream, Utf8, leaveOpen: true);
            writer.Write(value);
        });

    internal static void AtomicWrite(string path, bool replace, Action<FileStream> write)
    {
        var directory = Path.GetDirectoryName(path) ?? throw new IOException("The destination has no folder.");
        var temporary = Path.Combine(directory, $".foldwell-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, replace);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    internal static bool IsWithin(string root, string path) =>
        Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) +
            Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static void RequirePlainPath(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Mercury cannot use a redirected workspace item. {path}");
    }

    internal static string CleanTitle(string? text, string fallback)
    {
        var name = string.Join(" ", (text ?? "").Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        return name.Length == 0 ? fallback : name.Length > 160 ? name[..160] : name;
    }

    internal static string FileName(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(title.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray())
            .Trim(' ', '.');
        return string.IsNullOrEmpty(safe) ? "Untitled" : safe.Length > 110 ? safe[..110].TrimEnd(' ', '.') : safe;
    }
}
