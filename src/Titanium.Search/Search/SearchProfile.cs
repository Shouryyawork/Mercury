using System.IO;
using System.Security.Cryptography;
using System.Text;
using Foldwell.Storage;

namespace Foldwell.Search;

internal sealed record ServiceShortcut(string Name, string Address, string Keywords = "");
internal sealed record SearchPosition(int X, int Y);
internal sealed record SearchOptions(string Shortcut = "Ctrl+Alt+Space", bool Personalization = true,
    SearchPosition? Position = null, ServiceShortcut[]? Services = null, bool Translucent = true, bool ControlModeShortcuts = true);
internal sealed record SearchUse(double Weight, DateTimeOffset Updated);
internal sealed record SearchHistory(Dictionary<string, SearchUse> Queries, Dictionary<string, SearchUse> Global,
    Dictionary<string, SearchUse>? Prefixes = null, Dictionary<string, SearchUse>? Skips = null);

internal sealed class SearchProfile
{
    internal static readonly ServiceShortcut[] DefaultServices = [new("Gmail", "https://mail.google.com/", "mail email")];
    private readonly object gate = new();
    private readonly string configPath;
    private readonly string historyPath;
    private SearchOptions options;
    private SearchHistory? history;
    internal SearchOptions Options { get { lock (gate) return options; } }
    internal SearchProfile(string directory)
    {
        configPath = Path.Combine(directory, "titanium-search.json");
        historyPath = Path.Combine(directory, "titanium-search-history.json");
        options = Read<SearchOptions>(configPath) ?? new();
    }

    private static T? Read<T>(string file) where T : class
    {
        try { return File.Exists(file) ? LocalFiles.Read<T>(file) : null; }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            SearchDiagnostics.Log("Warning", "Search storage", error.GetType().Name);
            return null;
        }
    }

    internal void Update(Func<SearchOptions, SearchOptions> change)
    {
        lock (gate)
        {
            var updated = change(options);
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            LocalFiles.Write(configPath, updated);
            options = updated;
        }
    }

    private SearchHistory History => history ??= Read<SearchHistory>(historyPath) is
        { Queries: not null, Global: not null } loaded ? loaded : new([], []);
    private static string Key(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static double Decay(SearchUse? use, DateTimeOffset now) => use is null ? 0 :
        Math.Clamp(use.Weight, 0, 100) * Math.Pow(.5, Math.Max(0, (now - use.Updated).TotalDays) / 28);

    internal int Boost(string normalizedQuery, string item, DateTimeOffset now)
    {
        var (query, prefix, frequency, skips) = Contributions(normalizedQuery, item, now);
        return query + prefix + frequency - skips;
    }

    internal (int Query, int Prefix, int Frequency, int Skips) Contributions(string normalizedQuery, string item, DateTimeOffset now)
    {
        lock (gate)
        {
            if (!options.Personalization || History.Global.Count == 0) return default;
            var key = Key(normalizedQuery + "\0" + item);
            var queryScore = Decay(History.Queries.GetValueOrDefault(key), now);
            var globalScore = Decay(History.Global.GetValueOrDefault(Key(item)), now);
            var prefixScore = Decay(History.Prefixes?.GetValueOrDefault(key), now);
            var skipScore = Decay(History.Skips?.GetValueOrDefault(key), now);
            return ((int)Math.Min(82, 27 * Math.Log2(1 + queryScore)),
                (int)Math.Min(24, 13 * Math.Log2(1 + prefixScore)),
                (int)Math.Min(18, 5 * Math.Log2(1 + globalScore)),
                (int)Math.Min(12, 5 * Math.Log2(1 + skipScore)));
        }
    }

    internal double Frequency(string item, DateTimeOffset now)
    {
        lock (gate)
            return options.Personalization && History.Global.Count != 0
                ? Decay(History.Global.GetValueOrDefault(Key(item)), now) : 0;
    }

    internal void Record(string rawQuery, string item, string? skippedTop = null)
    {
        lock (gate)
        {
            if (!options.Personalization) return;
            var now = DateTimeOffset.UtcNow;
            var query = SearchRanker.Normalize(rawQuery);
            if (query.Length != 0) Add(History.Queries, Key(query + "\0" + item), 4096, now);
            Add(History.Global, Key(item), 2048, now);
            if (History.Prefixes is null || History.Skips is null)
                history = History with { Prefixes = History.Prefixes ?? [], Skips = History.Skips ?? [] };
            var firstWordLength = query.IndexOf(' ');
            if (firstWordLength < 0) firstWordLength = query.Length;
            for (var length = 2; length <= Math.Min(8, firstWordLength) && length < query.Length; length++)
                Add(History.Prefixes!, Key(query[..length] + "\0" + item), 4096, now, .35);
            if (query.Length > 0 && skippedTop is not null && skippedTop != item)
                Add(History.Skips!, Key(query + "\0" + skippedTop), 2048, now, .35);
            Directory.CreateDirectory(Path.GetDirectoryName(historyPath)!);
            LocalFiles.Write(historyPath, History);
        }
    }

    private static void Add(Dictionary<string, SearchUse> entries, string key, int max, DateTimeOffset now, double increment = 1)
    {
        entries[key] = new(Math.Min(100, Decay(entries.GetValueOrDefault(key), now) + increment), now);
        if (entries.Count > max) entries.Remove(entries.MinBy(pair => pair.Value.Updated).Key);
    }

    internal (int QueryMappings, int Items, long Bytes) Inspect()
    {
        lock (gate)
            return (History.Queries.Count, History.Global.Count,
                File.Exists(historyPath) ? new FileInfo(historyPath).Length : 0);
    }

    internal void Reset()
    {
        lock (gate)
        {
            if (File.Exists(historyPath)) File.Delete(historyPath);
            history = new([], []);
        }
    }
}
