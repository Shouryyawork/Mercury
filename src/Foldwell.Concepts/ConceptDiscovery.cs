using System.Text;
using System.Text.RegularExpressions;

namespace Foldwell.Concepts;

internal static partial class ConceptDiscovery
{
    // Smaller natural passages leave room for CPU-friendly batching. The original note is never sliced at 8,192.
    private const int PassageTokenBudget = 194;
    private const int PreferenceLimit = 64;
    private const float SuggestionFloor = 0.53f;
    private const float RelatedSourceFloor = 0.795f;
    private const float RelatedConceptFloor = 0.825f;

    private static readonly HashSet<string> FunctionWords = new("""
        a about above across actually after again against all almost along already also although am an and any are
        around as at back be became because been before being below between both but by can cannot could did do does
        doing done down during each either else enough even ever every example far few first for former from further
        get gets getting give given gives go goes going got had has have having he hence her here hers herself him
        himself his how however i if in inside into is it its itself just last later least less let like likely many
        may me might mine more most much must my myself near neither never next no nobody none nor not nothing now
        of off often on once one only onto or other others ought our ours ourselves out outside over own per perhaps
        please rather really same second several shall she should since so some somehow someone something soon still
        such sure than that the their theirs them themselves then there therefore these they this those though through
        thus till to today together too toward towards tried try trying under unless until up upon us use used uses
        using very via was way we well were what whatever when whenever where whereas wherever whether which while
        who whoever whom whose why will with within without would yes yet you your yours yourself yourselves
        added affect affects become captures consider considered describes discover discovered discussed feel felt
        find found fuses help helped helps improve improved including know knew learn learned look looked make
        makes making measures mention mentioned need needed noted put records remember researched researching
        saw say saying said see seem seems showed speak spoke started stopped taking talked tell think thought told
        took want wanted went worked wrote
        http https www com
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ConceptSuggestion> Discover(ConceptRequest request, GraniteEncoder encoder)
    {
        if (string.IsNullOrWhiteSpace(request.Document))
            return [];

        Console.WriteLine("Preparing local note and transcript passages.");
        var approved = (request.Approved ?? [])
            .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Label))
            .DistinctBy(item => Key(item.Label), StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var approvedKeys = Keys(approved.Select(item => item.Label));
        var preferredKeys = Keys(request.Preferred ?? []);
        var rejectedKeys = Keys(request.Rejected ?? []);
        var deprioritizedKeys = Keys(request.Deprioritized ?? []);
        var knownLabels = preferredKeys.Concat(approved.Select(item => item.Label))
            .Where(label => label.Length is >= 2 and <= 120 && FindPhrase(request.Document, label) >= 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var passages = SplitPassages(request.Document, encoder);
        var candidates = CollectCandidates(passages, knownLabels, preferredKeys, approvedKeys, rejectedKeys);
        if (candidates.Length == 0)
            return [];

        var contexts = (request.Contexts ?? []).Select((context, index) => (context, index))
            .Where(item => item.context is not null && !string.IsNullOrWhiteSpace(item.context.Id)
                && !string.IsNullOrWhiteSpace(item.context.Text))
            .Select(item => new ContextPassages(item.context.Id, Key(item.context.Text),
                SplitPassages(item.context.Text, encoder), item.index < request.ProjectContextCount))
            .DistinctBy(context => context.Id, StringComparer.Ordinal).ToArray();
        var passageVectors = encoder.Embed(passages.Concat(contexts.SelectMany(context => context.Passages))
            .Select(passage => passage.Tokens).ToArray());
        var offset = passages.Length;
        var contextVectors = new List<ContextVectors>(contexts.Length);
        foreach (var context in contexts)
        {
            contextVectors.Add(new ContextVectors(context.Id, context.Text,
                passageVectors.AsSpan(offset, context.Passages.Length).ToArray(), context.InProject));
            offset += context.Passages.Length;
        }

        var sourceCenter = Center(passageVectors.Take(passages.Length).Distinct().ToArray());
        var knowledge = approved.Where(item => item.Label.Length <= 120)
            .OrderByDescending(item => preferredKeys.Contains(Key(item.Label)))
            .Take(PreferenceLimit).ToArray();
        var preferenceLabels = preferredKeys.Where(label => label.Length <= 120).Concat(knowledge.Select(item => Key(item.Label)))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(PreferenceLimit).ToArray();

        Console.WriteLine($"Ranking {candidates.Length} local concept candidates.");
        var vectors = encoder.Embed(candidates.Select(item => encoder.Tokenize(item.Phrase))
            .Concat(preferenceLabels.Select(label => encoder.Tokenize(label))).ToArray());
        var preferences = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < preferenceLabels.Length; index++)
            preferences.Add(preferenceLabels[index], vectors[candidates.Length + index]);
        var established = knowledge
            .Where(item => !string.IsNullOrWhiteSpace(item.Id) && preferences.ContainsKey(Key(item.Label)))
            .Select(item => new KnowledgeVector(item.Id, Key(item.Label), preferences[Key(item.Label)])).ToArray();

        var ranked = new List<RankedCandidate>(candidates.Length);
        for (var index = 0; index < candidates.Length; index++)
        {
            var candidate = candidates[index];
            var vector = vectors[index];
            var passageRelevance = candidate.PassageIndices.Max(passage => GraniteEncoder.Cosine(vector, passageVectors[passage]));
            var documentRelevance = GraniteEncoder.Cosine(vector, sourceCenter);
            var semantic = 0.83f * passageRelevance + 0.17f * documentRelevance;
            var score = (semantic - 0.56f) / 0.40f + candidate.Shape;
            score += Math.Min(3, candidate.Occurrences - 1) * 0.018f;
            if (deprioritizedKeys.Contains(candidate.Key))
                score -= 0.11f;
            if (approvedKeys.Contains(candidate.Key))
                score += 0.08f;
            if (preferredKeys.Contains(candidate.Key))
                score += 0.10f;

            var preferredAffinity = preferences.Values.Select(item => GraniteEncoder.Cosine(item, vector))
                .DefaultIfEmpty(0).Max();
            score += Math.Clamp((preferredAffinity - 0.78f) * 0.24f, 0, 0.045f);

            var related = FindRelated(candidate, vector, contextVectors, established, out var projectEvidence);
            score += projectEvidence;
            if (score >= SuggestionFloor)
                ranked.Add(new RankedCandidate(candidate, vector, score, related));
        }

        return SelectSuggestions(ranked, passages.Length);
    }

    private static List<RelatedConcept> FindRelated(Candidate candidate, float[] vector,
        IReadOnlyList<ContextVectors> contexts, IReadOnlyList<KnowledgeVector> knowledge, out float evidence)
    {
        var matches = new List<(string Id, float Similarity, bool InProject)>();
        var projectAffinity = 0f;
        var recurrence = 0;
        foreach (var context in contexts)
        {
            var similarity = context.Vectors.Select(item => GraniteEncoder.Cosine(vector, item))
                .DefaultIfEmpty(0).Max();
            if (FindPhrase(context.Text, candidate.Key) >= 0)
                recurrence++;
            else if (similarity >= RelatedSourceFloor)
                matches.Add((context.Id, similarity, context.InProject));
            var affinity = (similarity - 0.76f) * (context.InProject ? 0.46f : 0.20f);
            projectAffinity = Math.Max(projectAffinity, affinity);
        }

        evidence = Math.Min(3, recurrence) * 0.03f + projectAffinity;
        var related = matches.OrderByDescending(item => item.Similarity + (item.InProject ? 0.015f : 0))
            .Take(3).Select(item => new RelatedConcept(item.Id, Math.Clamp(item.Similarity, 0, 1))).ToList();
        related.AddRange(knowledge.Where(item => !item.Label.Equals(candidate.Key, StringComparison.OrdinalIgnoreCase))
            .Select(item => new RelatedConcept("concept:" + item.Id, Math.Clamp(GraniteEncoder.Cosine(vector, item.Vector), 0, 1)))
            .Where(item => item.Score >= RelatedConceptFloor).OrderByDescending(item => item.Score).Take(2));
        return related;
    }

    private static IReadOnlyList<ConceptSuggestion> SelectSuggestions(List<RankedCandidate> ranked, int passageCount)
    {
        var selected = new List<RankedCandidate>();
        var coveredPassages = new HashSet<int>();
        var limit = passageCount >= 8 ? 8 : 6;
        while (selected.Count < limit && ranked.Count > 0)
        {
            var best = ranked.MaxBy(item =>
            {
                var similarity = selected.Select(previous => GraniteEncoder.Cosine(previous.Vector, item.Vector))
                    .DefaultIfEmpty(0).Max();
                var diversityBonus = passageCount > 1 && item.Candidate.PassageIndices.Any(passage => !coveredPassages.Contains(passage))
                    ? passageCount >= 8 ? 0.10f : 0.035f
                    : 0;
                return item.Score - Math.Max(0, similarity - 0.85f) * 0.55f + diversityBonus;
            })!;
            selected.Add(best);
            coveredPassages.UnionWith(best.Candidate.PassageIndices);
            ranked.RemoveAll(item =>
                FindPhrase(item.Candidate.Key, best.Candidate.Key) >= 0 ||
                FindPhrase(best.Candidate.Key, item.Candidate.Key) >= 0);
        }

        return selected.Select(item =>
            new ConceptSuggestion(item.Candidate.Phrase, Math.Clamp(item.Score, 0, 1), item.Related)).ToArray();
    }

    private static Candidate[] CollectCandidates(IReadOnlyList<Passage> passages, string[] knownLabels,
        HashSet<string> preferred, HashSet<string> approved, HashSet<string> rejected)
    {
        var all = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < passages.Count; index++)
        {
            var text = passages[index].Text;
            var local = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
            var words = Words().Matches(text);
            for (var start = 0; start < words.Count; start++)
            {
                var first = words[start];
                var identifier = false;
                for (var end = start; end < words.Count && end - start < 3; end++)
                {
                    var word = words[end];
                    if (!IsContentWord(word.Value) || end > start && !IsInlineGap(text, words[end - 1], word))
                        break;
                    identifier |= LooksTechnical(word.Value);
                    var count = end - start + 1;
                    if (count == 1 && word.Length < 3 && !identifier)
                        continue;
                    var phrase = text[first.Index..(word.Index + word.Length)];
                    AddCandidate(local, phrase, count, identifier, rejected);
                }
            }

            foreach (var label in knownLabels)
            {
                var start = FindPhrase(text, label);
                if (start >= 0 && !local.ContainsKey(Key(label)))
                    AddCandidate(local, text.Substring(start, label.Length), Words().Count(label), LooksTechnical(label), rejected);
            }

            // Prune each passage independently so candidate processing never favors the beginning of a long note.
            var top = local.Values.GroupBy(item => item.WordCount)
                .SelectMany(group => group.OrderByDescending(item =>
                        (preferred.Contains(item.Key) ? 1f : 0) + (approved.Contains(item.Key) ? 0.5f : 0)
                        + Math.Min(3, item.Occurrences - 1) * 0.045f + item.Shape)
                    .Take(group.Key switch { 1 => 13, 2 => 26, 3 => 12, _ => 6 }));
            foreach (var item in top)
            {
                if (!all.TryGetValue(item.Key, out var candidate))
                {
                    candidate = new Candidate(item.Phrase, item.Key, item.WordCount, item.Shape);
                    all.Add(item.Key, candidate);
                }
                candidate.Occurrences += item.Occurrences;
                candidate.PassageIndices.Add(index);
            }
        }

        return all.Values.ToArray();
    }

    private static void AddCandidate(Dictionary<string, Candidate> candidates, string phrase, int count,
        bool identifier, HashSet<string> rejected)
    {
        if (phrase.Length > 120)
            return;
        var key = Key(phrase);
        if (rejected.Contains(key))
            return;
        if (!candidates.TryGetValue(key, out var candidate))
        {
            var shape = count switch { 1 => -0.055f, 2 => 0.07f, _ => 0.035f };
            candidate = new Candidate(phrase, key, count, shape + (identifier ? 0.04f : 0));
            candidates.Add(key, candidate);
        }
        candidate.Occurrences++;
    }

    private static Passage[] SplitPassages(string text, GraniteEncoder encoder)
    {
        var passages = new List<Passage>();
        foreach (var paragraph in ParagraphBreaks().Split(text))
        {
            var value = paragraph.Trim();
            if (value.Length == 0)
                continue;
            var tokens = encoder.Tokenize(value);
            if (tokens.Length <= PassageTokenBudget)
            {
                passages.Add(new Passage(value, tokens));
                continue;
            }

            // In a long paragraph, a short change of topic can be obscured by several unrelated sentences.
            // Keep each sentence in the analysis, then split exceptionally long sentences again by token count.
            foreach (var sentence in SentenceBreaks().Split(value))
                AddPassages(sentence, encoder, passages);
        }
        return passages.ToArray();
    }

    private static void AddPassages(string text, GraniteEncoder encoder, List<Passage> passages)
    {
        text = text.Trim();
        if (text.Length == 0)
            return;
        var tokens = encoder.Tokenize(text);
        if (tokens.Length <= PassageTokenBudget)
        {
            passages.Add(new Passage(text, tokens));
            return;
        }

        var middle = text.Length / 2;
        var radius = text.Length / 3;
        var split = FindSplit(text, middle, radius, natural: true);
        if (split < 0)
            split = FindSplit(text, middle, radius, natural: false);
        if (split < 0)
            split = middle + (char.IsHighSurrogate(text[middle - 1]) && char.IsLowSurrogate(text[middle]) ? 1 : 0);
        AddPassages(text[..split], encoder, passages);
        AddPassages(text[split..], encoder, passages);
    }

    private static int FindSplit(string text, int middle, int radius, bool natural)
    {
        for (var distance = 0; distance <= radius; distance++)
        {
            var before = middle - distance;
            var after = middle + distance;
            if (IsSplit(text, before, natural))
                return before;
            if (IsSplit(text, after, natural))
                return after;
        }
        return -1;
    }

    private static bool IsSplit(string text, int index, bool natural)
    {
        return index > 0 && index < text.Length && char.IsWhiteSpace(text[index]) &&
            (!natural || text[index] == '\n' || text[index - 1] is '.' or '?' or '!' or ';');
    }

    private static float[] Center(ReadOnlySpan<float[]> vectors)
    {
        var center = new float[vectors[0].Length];
        foreach (var vector in vectors)
            for (var index = 0; index < vector.Length; index++)
                center[index] += vector[index];
        return GraniteEncoder.Normalize(center) ? center : vectors[0];
    }

    private static bool IsInlineGap(string text, Match previous, Match current)
    {
        var start = previous.Index + previous.Length;
        if (start == current.Index)
            return false;
        for (var index = start; index < current.Index; index++)
            if (text[index] is not (' ' or '\t'))
                return false;
        return true;
    }

    private static bool IsContentWord(string word)
    {
        return word.Length is >= 2 and <= 40 && word.Any(char.IsLetter) && !FunctionWords.Contains(word);
    }

    private static bool LooksTechnical(string word)
    {
        return word.Skip(1).Any(char.IsUpper) || word.Any(char.IsDigit) || word.Contains('+') || word.Contains('#');
    }

    private static string Key(string text) => Whitespace().Replace(text.Trim().Normalize(NormalizationForm.FormC), " ");

    private static HashSet<string> Keys(IEnumerable<string> words)
    {
        return words.Where(word => !string.IsNullOrWhiteSpace(word)).Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static int FindPhrase(string text, string phrase)
    {
        var start = 0;
        while (start < text.Length)
        {
            var index = text.IndexOf(phrase, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
                return -1;
            var end = index + phrase.Length;
            if ((index == 0 || !char.IsLetterOrDigit(text[index - 1])) &&
                (end == text.Length || !char.IsLetterOrDigit(text[end])))
                return index;
            start = index + 1;
        }
        return -1;
    }

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{M}\p{N}]*(?:[-'’][\p{L}\p{N}][\p{L}\p{M}\p{N}]*)*(?:\+\+|#)?")]
    private static partial Regex Words();

    [GeneratedRegex(@"(?:\r?\n[ \t]*){2,}")]
    private static partial Regex ParagraphBreaks();

    [GeneratedRegex(@"(?<=[.!?])[ \t\r\n]+|\r?\n")]
    private static partial Regex SentenceBreaks();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private sealed record Passage(string Text, uint[] Tokens);
    private sealed record ContextPassages(string Id, string Text, Passage[] Passages, bool InProject);
    private sealed record ContextVectors(string Id, string Text, float[][] Vectors, bool InProject);
    private sealed record KnowledgeVector(string Id, string Label, float[] Vector);
    private sealed record RankedCandidate(Candidate Candidate, float[] Vector, float Score, List<RelatedConcept> Related);

    private sealed record Candidate(string Phrase, string Key, int WordCount, float Shape)
    {
        public int Occurrences { get; set; }
        public List<int> PassageIndices { get; } = [];
    }
}
