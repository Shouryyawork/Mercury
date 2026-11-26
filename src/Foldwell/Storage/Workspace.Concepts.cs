using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Foldwell.Storage;

internal readonly record struct ConceptSource(Guid Id, bool Transcript)
{
    [JsonIgnore]
    public string Key => $"{(Transcript ? "transcript" : "note")}:{Id:N}";

    public static ConceptSource? FromKey(string key)
    {
        var separator = key.IndexOf(':');
        if (separator < 0 || !Guid.TryParseExact(key.AsSpan(separator + 1), "N", out var id))
            return null;
        return key[..separator] switch
        {
            "note" => new(id, false),
            "transcript" => new(id, true),
            _ => null
        };
    }
}

internal sealed record ConceptDefinition(Guid Id, string Label, string[] Aliases);
internal enum ConceptDecision { Confirmed, Related, Rejected }
internal sealed record ConceptLink(ConceptSource Source, Guid ConceptId, ConceptDecision Decision, DateTimeOffset Reviewed);
internal sealed record ConceptRejection(ConceptSource Source, string Phrase, DateTimeOffset Reviewed);
internal sealed record ConceptState(int Version, ConceptDefinition[] Definitions, ConceptLink[] Links,
    ConceptRejection[] Rejections, DateTimeOffset PreferenceStart)
{
    internal static readonly ConceptState Empty = new(1, [], [], [], DateTimeOffset.MinValue);

    public ConceptDefinition? Find(string phrase) => Definitions.FirstOrDefault(concept =>
        ConceptText.Same(concept.Label, phrase) || concept.Aliases.Any(alias => ConceptText.Same(alias, phrase)));
}

internal sealed record ConceptSimilarity(string Id, double Score);
internal sealed record ConceptCandidate(string Phrase, double Score, ConceptSimilarity[] Related);
internal sealed record ConceptScanResult(ConceptCandidate[] Suggestions);
internal sealed record ConceptScan(int Version, ConceptSource Source, string DocumentHash, string AnalysisKey,
    Dictionary<string, string> ContextHashes, ConceptCandidate[] Suggestions);

internal static class ConceptText
{
    internal static string Phrase(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    internal static bool IsValidPhrase(string? text) => text is { Length: > 0 and <= 160 } &&
        text == Phrase(text) && text.Any(char.IsLetterOrDigit) && !text.Any(char.IsControl);
    internal static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'))));

    internal static Regex Matcher(string phrase)
    {
        var literal = string.Join(@"\s+", phrase.Split(' ').Select(Regex.Escape));
        return new Regex(@"(?<![\p{L}\p{M}\p{N}_])" + literal + @"(?![\p{L}\p{M}\p{N}_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}

internal sealed partial class Workspace
{
    private ConceptState? conceptState;
    private string? savedConceptText;
    private readonly Dictionary<ConceptSource, (DateTime Changed, long Size, ConceptScan? Scan)> conceptScans = new();
    private string ConceptStatePath => Path.Combine(Area("concepts"), "knowledge.json");
    private string ConceptScanPath(ConceptSource source) => Path.Combine(Area("concepts"), source.Key.Replace(':', '-') + ".json");

    public ConceptState Concepts
    {
        get
        {
            if (conceptState is not null)
                return conceptState;
            LocalFiles.RequirePlainPath(Area("concepts"));
            if (!File.Exists(ConceptStatePath))
                return conceptState = ConceptState.Empty;
            LocalFiles.RequirePlainPath(ConceptStatePath);
            var loaded = LocalFiles.Read<ConceptState>(ConceptStatePath, out var raw);
            ValidateConceptState(loaded);
            savedConceptText = raw;
            return conceptState = loaded;
        }
    }

    private static void ValidateConceptState(ConceptState state)
    {
        if (state.Version != 1 || state.Definitions is null || state.Links is null || state.Rejections is null)
            throw new InvalidDataException("This workspace uses an unsupported concept format.");
        var ids = new HashSet<Guid>();
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var concept in state.Definitions)
            if (concept is null || concept.Id == Guid.Empty || !ids.Add(concept.Id) ||
                !ConceptText.IsValidPhrase(concept.Label) || !labels.Add(concept.Label) || concept.Aliases is null ||
                concept.Aliases.Any(alias => !ConceptText.IsValidPhrase(alias) || !labels.Add(alias)))
                throw new InvalidDataException("The concept catalog contains an invalid concept.");
        if (state.Links.Any(link => link is null || link.Source.Id == Guid.Empty || !ids.Contains(link.ConceptId) ||
                !Enum.IsDefined(link.Decision)) || state.Links.DistinctBy(link => (link.Source, link.ConceptId)).Count() != state.Links.Length ||
            state.Rejections.Any(item => item is null || item.Source.Id == Guid.Empty || !ConceptText.IsValidPhrase(item.Phrase)))
            throw new InvalidDataException("The concept catalog contains an invalid decision.");
    }

    private void SaveConceptState(ConceptState next)
    {
        LocalFiles.RequirePlainPath(Area("concepts"));
        var path = ConceptStatePath;
        var exists = File.Exists(path);
        if (exists) LocalFiles.RequirePlainPath(path);
        if (exists != (savedConceptText is not null) || exists && File.ReadAllText(path) != savedConceptText)
            throw new IOException("Concepts changed outside Mercury. Reopen the workspace before editing them.");
        var raw = JsonSerializer.Serialize(next, LocalFiles.Json);
        LocalFiles.WriteText(path, raw, replace: exists);
        savedConceptText = raw;
        conceptState = next;
    }

    public void ReviewConcepts(ConceptSource source, IEnumerable<string> approved, IEnumerable<string> rejected,
        IEnumerable<string>? restored = null)
    {
        var current = Concepts;
        var definitions = current.Definitions.ToList();
        var links = current.Links.ToList();
        var rejections = current.Rejections.ToList();
        if (restored is not null)
        {
            string Key(string phrase) => current.Find(phrase)?.Label ?? phrase;
            var phrases = restored.Select(ConceptText.Phrase).Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            rejections.RemoveAll(item => item.Source == source && phrases.Contains(Key(item.Phrase)));
        }
        var now = DateTimeOffset.UtcNow;
        foreach (var phrase in approved.Select(ConceptText.Phrase).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!ConceptText.IsValidPhrase(phrase))
                throw new ArgumentException("Enter a concept with letters or numbers, up to 160 characters.");
            var concept = definitions.FirstOrDefault(item => ConceptText.Same(item.Label, phrase) ||
                item.Aliases.Any(alias => ConceptText.Same(alias, phrase)));
            if (concept is null)
            {
                concept = new ConceptDefinition(Guid.NewGuid(), phrase, []);
                definitions.Add(concept);
            }
            var previous = links.FindIndex(link => link.Source == source && link.ConceptId == concept.Id);
            if (previous < 0) links.Add(new ConceptLink(source, concept.Id, ConceptDecision.Confirmed, now));
            else if (links[previous].Decision != ConceptDecision.Confirmed)
                links[previous] = new ConceptLink(source, concept.Id, ConceptDecision.Confirmed, now);
            rejections.RemoveAll(item => item.Source == source && (ConceptText.Same(concept.Label, item.Phrase) ||
                concept.Aliases.Any(alias => ConceptText.Same(alias, item.Phrase))));
        }
        foreach (var phrase in rejected.Select(ConceptText.Phrase).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!ConceptText.IsValidPhrase(phrase)) continue;
            var concept = definitions.FirstOrDefault(item => ConceptText.Same(item.Label, phrase) ||
                item.Aliases.Any(alias => ConceptText.Same(alias, phrase)));
            if (concept is not null && links.Any(link => link.Source == source && link.ConceptId == concept.Id &&
                link.Decision != ConceptDecision.Rejected)) continue;
            if (!rejections.Any(item => item.Source == source && ConceptText.Same(item.Phrase, phrase)))
                rejections.Add(new ConceptRejection(source, phrase, now));
        }
        SaveConceptState(current with { Definitions = [.. definitions], Links = [.. links], Rejections = [.. rejections] });
    }

    public void SetConceptDecision(ConceptSource source, Guid id, ConceptDecision? decision)
    {
        var current = Concepts;
        if (!current.Definitions.Any(concept => concept.Id == id)) return;
        var links = current.Links.Where(link => link.Source != source || link.ConceptId != id).ToList();
        if (decision is ConceptDecision value)
            links.Add(new ConceptLink(source, id, value, DateTimeOffset.UtcNow));
        SaveConceptState(current with { Links = [.. links] });
    }

    public void ResetConceptPreferences()
    {
        var current = Concepts;
        SaveConceptState(current with { PreferenceStart = DateTimeOffset.UtcNow });
    }

    public void RenameConcept(Guid id, string label)
    {
        var current = Concepts;
        label = ConceptText.Phrase(label);
        if (!ConceptText.IsValidPhrase(label))
            throw new ArgumentException("Enter a concept with letters or numbers, up to 160 characters.");
        if (current.Find(label) is { } existing && existing.Id != id)
            throw new InvalidOperationException("That phrase already belongs to another concept. Use Merge to combine them.");
        var updated = current.Definitions.Select(concept => concept.Id == id ? concept with
        {
            Label = label,
            Aliases = concept.Aliases.Append(concept.Label).Where(alias => !ConceptText.Same(alias, label))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        } : concept).ToArray();
        SaveConceptState(current with { Definitions = updated });
    }

    public void MergeConcepts(Guid from, Guid into)
    {
        var current = Concepts;
        if (from == into || current.Definitions.FirstOrDefault(concept => concept.Id == from) is not { } source ||
            current.Definitions.FirstOrDefault(concept => concept.Id == into) is not { } target) return;
        var aliases = target.Aliases.Concat(source.Aliases).Append(source.Label)
            .Where(alias => !ConceptText.Same(alias, target.Label)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var links = current.Links.Select(link => link.ConceptId == from ? link with { ConceptId = into } : link)
            .GroupBy(link => (link.Source, link.ConceptId)).Select(group => group
                .OrderBy(link => link.Decision).ThenByDescending(link => link.Reviewed).First()).ToArray();
        SaveConceptState(current with
        {
            Definitions = current.Definitions.Where(item => item.Id != from)
                .Select(item => item.Id == into ? item with { Aliases = aliases } : item).ToArray(),
            Links = links
        });
    }

    public void RemoveConcept(Guid id)
    {
        var current = Concepts;
        SaveConceptState(current with { Definitions = current.Definitions.Where(item => item.Id != id).ToArray(),
            Links = current.Links.Where(item => item.ConceptId != id).ToArray() });
    }

    public ConceptScan? ReadConceptScan(ConceptSource source)
    {
        try
        {
            LocalFiles.RequirePlainPath(Area("concepts"));
            var info = new FileInfo(ConceptScanPath(source));
            if (!info.Exists) return null;
            LocalFiles.RequirePlainPath(info.FullName);
            if (conceptScans.TryGetValue(source, out var cached) && cached.Changed == info.LastWriteTimeUtc && cached.Size == info.Length)
                return cached.Scan;
            var scan = LocalFiles.Read<ConceptScan>(info.FullName);
            if (scan.Version != 1 || scan.Source != source || scan.DocumentHash is not { Length: 64 } ||
                scan.AnalysisKey is not { Length: 64 } || scan.ContextHashes is null || scan.Suggestions is null ||
                scan.Suggestions.Any(candidate => candidate is null || !ConceptText.IsValidPhrase(candidate.Phrase) ||
                    !double.IsFinite(candidate.Score) || candidate.Related is null || candidate.Related.Any(related =>
                        related is null || string.IsNullOrEmpty(related.Id) || !double.IsFinite(related.Score)))) return null;
            conceptScans[source] = (info.LastWriteTimeUtc, info.Length, scan);
            return scan;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    public void SaveConceptScan(ConceptScan scan)
    {
        LocalFiles.RequirePlainPath(Area("concepts"));
        var path = ConceptScanPath(scan.Source);
        if (File.Exists(path)) LocalFiles.RequirePlainPath(path);
        LocalFiles.Write(path, scan);
        conceptScans.Remove(scan.Source);
    }

    public void PurgeConceptSource(ConceptSource source)
    {
        try
        {
            LocalFiles.RequirePlainPath(Area("concepts"));
            var path = ConceptScanPath(source);
            if (File.Exists(path))
            {
                LocalFiles.RequirePlainPath(path);
                File.Delete(path);
            }
            conceptScans.Remove(source);
            var current = Concepts;
            if (current.Links.Any(link => link.Source == source) || current.Rejections.Any(item => item.Source == source))
                SaveConceptState(current with { Links = current.Links.Where(link => link.Source != source).ToArray(),
                    Rejections = current.Rejections.Where(item => item.Source != source).ToArray() });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            RecoveryMessages.Add($"Could not remove concept review data for a deleted item. {ex.Message}");
        }
    }
}
