using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Foldwell.Search;


internal sealed record SearchItem(string Id, string Title, string Detail, SearchKind Kind, ToolRequest Action,
    string Keywords = "", string Content = "", Guid? Project = null, DateTime? Modified = null,
    string[]? Aliases = null, string? Glyph = null, string? PreviousId = null);
internal sealed record RankedItem(SearchItem Item, int Relevance, int Personalization, string Match = "",
    int Category = 0, int QueryAffinity = 0, int PrefixAffinity = 0, int Frequency = 0, int Skips = 0)
{
    public string Title => Item.Title;
    public string Detail => Item.Detail;
    public int Score => Relevance + Personalization + Category;
}

internal static class SearchRanker
{
    private static readonly Regex CamelBoundary = new(@"(?<=[\p{Ll}\p{Nd}])(?=\p{Lu})|(?<=\p{Lu})(?=\p{Lu}\p{Ll})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    internal static string Normalize(string value) =>
        string.Join(' ', value.Normalize(NormalizationForm.FormKC).ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal static RankedItem[] Rank(IEnumerable<SearchItem> items, string query, SearchProfile profile, int limit = 12)
    {
        query = Normalize(query);
        if (query.Length == 0) return [];
        var words = query.Split(' ');
        var now = DateTimeOffset.UtcNow;
        return items.Select(item =>
            {
                var (relevance, match) = Relevance(item, query, words);
                if (relevance == 0) return new RankedItem(item, 0, 0);
                var affinity = profile.Contributions(query, item.Id, now);
                if (item.PreviousId is { } previous)
                {
                    var legacy = profile.Contributions(query, previous, now);
                    if (Boost(legacy) > Boost(affinity)) affinity = legacy;
                }
                var category = query.Length <= 3 && item.Kind is SearchKind.Application or SearchKind.Setting or SearchKind.Service &&
                    match is not ("keyword" or "content" or "typo") ? 18 : 0;
                return new RankedItem(item, relevance, Boost(affinity), match, category,
                    affinity.Query, affinity.Prefix, affinity.Frequency, affinity.Skips);
            })
            .Where(item => item.Relevance > 0)
            .OrderByDescending(item => item.Score)
            .ThenByDescending(item => item.Relevance)
            .ThenBy(item => item.Title, StringComparer.Create(CultureInfo.CurrentUICulture, true))
            .ThenBy(item => item.Item.Id, StringComparer.Ordinal)
            .Take(limit).ToArray();

        static int Boost((int Query, int Prefix, int Frequency, int Skips) parts) =>
            parts.Query + parts.Prefix + parts.Frequency - parts.Skips;
    }

    private static (int Score, string Match) Relevance(SearchItem item, string query, string[] words)
    {
        var title = Normalize(item.Title);
        if (item.Kind == SearchKind.Command && item.Keywords == query) return (650, "command");
        if (title == query) return (item.Kind is SearchKind.File or SearchKind.Folder ? 565 : 500, "exact title");
        if (item.Aliases?.Any(alias => Normalize(alias) == query) == true) return (420, "alias");
        if (item.Action is OpenApplication app && app.AppId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            Normalize(System.IO.Path.GetFileNameWithoutExtension(app.AppId)) == query) return (435, "executable");
        if (title.StartsWith(query, StringComparison.Ordinal)) return (345, "title prefix");
        var tokens = title.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Any(word => word == query)) return (375, "whole word");
        var isAction = item.Kind is SearchKind.Application or SearchKind.Setting or SearchKind.Service;
        if (query.Length >= 2 && isAction)
        {
            var components = Normalize(CamelBoundary.Replace(item.Title, " ")).Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
            if (Acronym(tokens, query) || Acronym(components, query)) return (365, "acronym");
        }
        if (words.All(word => tokens.Any(token => token.StartsWith(word, StringComparison.Ordinal)))) return (332, "word prefix");
        if (title.Contains(query, StringComparison.Ordinal)) return (245, "substring");
        if (words.All(word => item.Keywords.Contains(word, StringComparison.OrdinalIgnoreCase))) return (225, "keyword");
        if (query.Length >= 3 && item.Content.Length > 0 &&
            words.All(word => item.Content.Contains(word, StringComparison.OrdinalIgnoreCase))) return (145, "content");
        if (query.Length is >= 4 and <= 48 && words.Length == 1 &&
            tokens.Any(token => OneEdit(query, token))) return (190, "typo");
        return (0, "");
    }

    private static bool Acronym(string[] words, string query)
    {
        if (query.Length > words.Length) return false;
        for (var start = 0; start <= words.Length - query.Length; start++)
        {
            var offset = 0;
            while (offset < query.Length && words[start + offset][0] == query[offset]) offset++;
            if (offset == query.Length) return true;
        }
        return false;
    }

    private static bool OneEdit(string query, string word)
    {
        if (Math.Abs(query.Length - word.Length) > 1) return false;
        if (query.Length > word.Length) (query, word) = (word, query);
        for (var i = 0; i < query.Length; i++)
        {
            if (query[i] == word[i]) continue;
            return query.Length != word.Length
                ? query.AsSpan(i).SequenceEqual(word.AsSpan(i + 1))
                : query.AsSpan(i + 1).SequenceEqual(word.AsSpan(i + 1)) ||
                  (i + 1 < query.Length && query[i] == word[i + 1] && query[i + 1] == word[i] &&
                   query.AsSpan(i + 2).SequenceEqual(word.AsSpan(i + 2)));
        }
        return true;
    }
}
