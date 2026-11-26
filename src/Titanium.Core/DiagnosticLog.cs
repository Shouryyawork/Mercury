using System.IO;
using System.Text.Json;
using Foldwell.Storage;

namespace Foldwell.Search;

internal sealed record DiagnosticEvent(DateTimeOffset Time, string Severity, string Category, string Event);
internal static class DiagnosticLog
{
    private static readonly object Gate = new();
    private static string? path;

    internal static void Initialize(string folder, bool workspace = false) => path = Path.Combine(folder, workspace ? "titanium-workspace-diagnostics.jsonl" : "titanium-diagnostics.jsonl");

    internal static void Log(string severity, string category, string message)
    {
        lock (Gate)
        {
            if (path is null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024)
                    File.Move(path, path + ".previous", true);
                string line = JsonSerializer.Serialize(new DiagnosticEvent(DateTimeOffset.UtcNow, severity, category, message),
                    LocalFiles.CompactJson);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static DiagnosticEvent[] Read()
    {
        lock (Gate)
        {
            if (path is null) return [];
            var entries = new List<DiagnosticEvent>();
            var other = Path.Combine(Path.GetDirectoryName(path)!, "titanium-workspace-diagnostics.jsonl");
            foreach (var file in new[] { path + ".previous", path, other + ".previous", other }.Distinct())
            {
                if (!File.Exists(file)) continue;
                try
                {
                    foreach (var line in File.ReadLines(file))
                    {
                        try
                        {
                            if (JsonSerializer.Deserialize<DiagnosticEvent>(line, LocalFiles.CompactJson) is { } entry)
                                entries.Add(entry);
                        }
                        catch (JsonException) { }
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            return entries.OrderByDescending(entry => entry.Time).Take(500).ToArray();
        }
    }
}
