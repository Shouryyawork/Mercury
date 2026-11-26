using System.Diagnostics;
using System.Threading.Channels;

namespace Foldwell.Search;

internal sealed record IndexMetrics(int Apps, int Workspace, int LocalFiles, long SourceBytes, double BuildMs,
    int WindowsResults, double WindowsMs, string WindowsStatus, double RankMs, string RankSummary);
internal static class SearchDiagnostics
{
    private static double? coldMs, warmMs;
    private static readonly Channel<(string Severity, string Category, string Message)> Events =
        Channel.CreateBounded<(string, string, string)>(new BoundedChannelOptions(256)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });

    static SearchDiagnostics() => _ = Task.Run(async () =>
    {
        await foreach (var entry in Events.Reader.ReadAllAsync())
            DiagnosticLog.Log(entry.Severity, entry.Category, entry.Message);
    });
    internal static int CachedIcons { get; set; }
    internal static int IconHits { get; set; }
    internal static int IconMisses { get; set; }
    internal static string Renderer { get; set; } = "Glass capture has yet to start";
    internal static string Timings =>
        $"Search startup to open {Format(coldMs)} · warm open {Format(warmMs)}";
    private static string Format(double? milliseconds) => milliseconds is { } value ? $"{value:F1} ms" : "no sample";
    internal static void RecordActivation(bool cold, double milliseconds)
    {
        if (cold) coldMs = milliseconds;
        else warmMs = milliseconds;
    }
    internal static IndexMetrics Metrics { get; set; } = new(0, 0, 0, 0, 0, 0, 0, "Not queried", 0, "");
    internal static void Stage(string stage, long start) => Log("Information", "Performance",
        $"{stage}: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms");
    internal static void Log(string severity, string category, string message) => Events.Writer.TryWrite((severity, category, message));
    internal static DiagnosticEvent[] Read() => DiagnosticLog.Read();
}
