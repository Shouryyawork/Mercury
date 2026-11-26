using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Titanium.Intelligence;

internal sealed record KnowledgeStatus(int Pending, int Indexed, int Findings);
internal sealed record KnowledgeCitation(string Id, string Kind, Guid Entry, string Title, string? Project, Guid? ProjectId = null);
internal sealed record ConversationTurn(string Question, string Answer, KnowledgeCitation[] Sources,
    DateTimeOffset Created = default, Guid Thread = default, Guid Id = default, Guid? Project = null,
    bool Interrupted = false, bool HadAttachment = false);
internal sealed record KnowledgeFinding(string Kind, string[] Topic, string Text, string Evidence,
    string? Subject = null, string? Relation = null, string? Object = null);
internal sealed record KnowledgeItem(KnowledgeCitation Source, int PassageOffset, KnowledgeFinding Finding);
internal sealed record KnowledgePassage(int Offset, string Text, KnowledgeFinding[] Findings, float[]? Vector);
internal sealed record KnowledgeSource(KnowledgeCitation Citation, string Revision, string Text);
internal sealed record IndexedSource(KnowledgeCitation Citation, string Revision, string ContentHash,
    KnowledgePassage[] Passages);
internal sealed record KnowledgeDatabase(int Version, string? EmbeddingModel, IndexedSource[] Sources, ConversationTurn[] Conversation);
internal sealed record KnowledgeIndex(string DatabaseRevision, KnowledgeIndexEntry[] Sources);
internal sealed record KnowledgeIndexEntry(string Id, string Revision, int Findings);

internal sealed class KnowledgeStore
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex Word = new(@"[\p{L}\p{Nd}]{3,}", RegexOptions.Compiled);
    private readonly string root;
    private readonly string directory;
    private readonly string database;
    private readonly string index;

    internal KnowledgeStore(string root)
    {
        this.root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var drive = Path.GetPathRoot(this.root);
        if (drive is null || drive.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(drive).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("Choose a workspace on a local drive.");
        for (var parent = new DirectoryInfo(this.root); parent is not null; parent = parent.Parent) RequirePlain(parent.FullName);
        var marker = Path.Combine(this.root, ".foldwell.json");
        RequirePlain(marker);
        using var identity = ReadDocument(marker);
        if (identity.RootElement.GetProperty("version").GetInt32() != 1)
            throw new IOException("Unsupported Mercury workspace format.");
        directory = Path.Combine(this.root, ".intelligence");
        database = Path.Combine(directory, "knowledge-v1.json");
        index = Path.Combine(directory, "status-v1.json");
    }

    internal KnowledgeStatus Status()
    {
        var indexed = ReadIndex();
        var sources = Scan();
        var current = sources.ToDictionary(source => source.Citation.Id, source => source.Revision);
        var matching = indexed.Where(source => current.GetValueOrDefault(source.Id) == source.Revision).ToArray();
        return new(sources.Length - matching.Length + indexed.Count(source => !current.ContainsKey(source.Id)),
            matching.Length, matching.Sum(source => source.Findings));
    }

    private KnowledgeIndexEntry[] ReadIndex()
    {
        if (Directory.Exists(directory)) RequirePlain(directory);
        if (!File.Exists(database)) return [];
        if (File.Exists(index))
        {
            RequirePlain(index);
            try
            {
                using var stream = Open(index);
                var status = JsonSerializer.Deserialize<KnowledgeIndex>(stream, Json);
                if (status is { Sources: not null } && status.DatabaseRevision == Revision(database)) return status.Sources;
            }
            catch (Exception error) when (error is IOException or JsonException) { }
        }
        return BuildIndex(Read());
    }

    internal KnowledgeDatabase Read()
    {
        if (Directory.Exists(directory)) RequirePlain(directory);
        if (!File.Exists(database)) return new(1, null, [], []);
        RequirePlain(database);
        using var stream = Open(database);
        var state = JsonSerializer.Deserialize<KnowledgeDatabase>(stream, Json);
        return state is { Version: 1, Sources: not null, Conversation: not null }
            ? state : throw new IOException("The derived intelligence database has an unsupported format.");
    }

    internal void Save(KnowledgeDatabase state)
    {
        Directory.CreateDirectory(directory);
        RequirePlain(directory);
        AtomicWrite(database, state);
        try { AtomicWrite(index, new KnowledgeIndex(Revision(database), BuildIndex(state))); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static KnowledgeIndexEntry[] BuildIndex(KnowledgeDatabase state) => state.Sources
        .Select(source => new KnowledgeIndexEntry(source.Citation.Id, source.Revision, source.Passages.Sum(passage => passage.Findings.Length))).ToArray();

    private void AtomicWrite<T>(string target, T value)
    {
        var staging = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(staging, target, overwrite: true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }

    internal KnowledgeSource LoadText(KnowledgeSource source, int? maxCharacters = null)
    {
        var id = source.Citation.Entry.ToString("N");
        if (source.Citation.Kind == "project") return source;
        if (source.Citation.Kind == "recording")
        {
            var path = Path.Combine(root, "transcripts", id + ".json");
            RequirePlain(path);
            using var transcript = ReadDocument(path);
            var text = String(transcript.RootElement, "text");
            return source with { Text = maxCharacters is { } max ? text[..Math.Min(text.Length, max)] : text };
        }
        var note = Path.Combine(root, "notes", id + ".md");
        RequirePlain(note);
        using var reader = new StreamReader(Open(note), Encoding.UTF8, true);
        if (reader.ReadLine() != "---" || reader.ReadLine() is null || reader.ReadLine() != "---")
            throw new InvalidDataException("A note is missing its Mercury metadata header.");
        if (maxCharacters is not { } limit) return source with { Text = reader.ReadToEnd() };
        var buffer = new char[limit];
        var count = reader.ReadBlock(buffer);
        if (count > 0 && char.IsHighSurrogate(buffer[count - 1])) count--;
        return source with { Text = new string(buffer, 0, count) };
    }

    internal KnowledgeSource[] Scan(CancellationToken token = default)
    {
        var projects = new Dictionary<Guid, (string Name, string Description, string Revision, bool Trashed)>();
        foreach (var path in Files("projects", "*.json"))
        {
            token.ThrowIfCancellationRequested();
            using var document = ReadDocument(path);
            var row = document.RootElement;
            projects.Add(Id(row, path), (String(row, "name"), String(row, "description"), Revision(path),
                row.TryGetProperty("trashedAt", out var trashed) && trashed.ValueKind != JsonValueKind.Null));
        }

        var result = new List<KnowledgeSource>();
        foreach (var (id, info) in projects)
            if (!info.Trashed && !string.IsNullOrWhiteSpace(info.Description))
                result.Add(new(new($"project/{id:N}", "project", id, info.Name, info.Name, id), info.Revision, info.Description));

        foreach (var path in Files("notes", "*.md"))
        {
            token.ThrowIfCancellationRequested();
            var revision = Revision(path);
            using var reader = new StreamReader(Open(path), Encoding.UTF8, true);
            if (reader.ReadLine() != "---" || reader.ReadLine() is not { } header || reader.ReadLine() != "---")
                throw new InvalidDataException("A note is missing its Mercury metadata header.");
            using var document = JsonDocument.Parse(header);
            Add(path, revision, document.RootElement, "note");
        }

        var transcripts = Files("transcripts", "*.json").ToDictionary(path => Path.GetFileNameWithoutExtension(path)!,
            StringComparer.OrdinalIgnoreCase);
        foreach (var path in Files("recordings", "*.json"))
        {
            token.ThrowIfCancellationRequested();
            if (!transcripts.TryGetValue(Path.GetFileNameWithoutExtension(path), out var transcript)) continue;
            using var document = ReadDocument(path);
            Add(path, $"{Revision(path)}/{Revision(transcript)}", document.RootElement, "recording");
        }
        return result.OrderBy(source => source.Citation.Id, StringComparer.Ordinal).ToArray();

        void Add(string path, string revision, JsonElement row, string kind)
        {
            var projectId = OptionalId(row, "projectId");
            var project = projects.GetValueOrDefault(projectId);
            if (project.Trashed || String(row, "state").Equals("trash", StringComparison.OrdinalIgnoreCase)) return;
            var id = Id(row, path);
            result.Add(new(new($"{kind}/{id:N}", kind, id, String(row, "title"), project.Name, projectId == Guid.Empty ? null : projectId),
                $"{revision}/{project.Revision}", ""));
        }
    }

    internal static string Hash(KnowledgeSource source) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(source.Citation, Json) + "\n" + source.Text)));

    internal static IEnumerable<(int Offset, string Text)> Split(string text)
    {
        const int size = 3400;
        const int overlap = 220;
        for (var start = 0; start < text.Length;)
        {
            var end = Math.Min(start + size, text.Length);
            if (end < text.Length)
            {
                var line = text.LastIndexOf('\n', end - 1, size / 3);
                if (line > start) end = line + 1;
                if (char.IsLowSurrogate(text[end])) end--;
            }
            var value = text[start..end];
            if (!string.IsNullOrWhiteSpace(value)) yield return (start, value);
            if (end == text.Length) break;
            start = end - overlap;
            if (char.IsLowSurrogate(text[start])) start--;
        }
    }

    internal static HashSet<string> Terms(string value) => Word.Matches(value).Select(match => match.Value.ToLowerInvariant())
        .Where(word => word is not ("about" or "and" or "are" or "for" or "from" or "the" or "that" or "what" or "with" or "which" or "would" or "should" or "based" or "give"))
        .Select(word => word is "projects" or "recordings" or "documents" or "notes" ? word[..^1] : word)
        .ToHashSet(StringComparer.Ordinal);

    private IEnumerable<string> Files(string area, string pattern)
    {
        var folder = Path.Combine(root, area);
        if (!Directory.Exists(folder)) yield break;
        RequirePlain(folder);
        foreach (var path in Directory.EnumerateFiles(folder, pattern, SearchOption.TopDirectoryOnly))
        {
            RequirePlain(path);
            yield return path;
        }
    }

    private static void RequirePlain(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The intelligence database requires a workspace without redirected files or folders.");
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    private static JsonDocument ReadDocument(string path) { using var file = Open(path); return JsonDocument.Parse(file); }
    private static string Revision(string path) { var file = new FileInfo(path); return $"{file.LastWriteTimeUtc.Ticks}:{file.Length}"; }
    private static string String(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    private static Guid OptionalId(JsonElement row, string property) => Guid.TryParse(String(row, property), out var id) ? id : Guid.Empty;
    private static Guid Id(JsonElement row, string path)
    {
        var id = OptionalId(row, "id");
        if (id == Guid.Empty || !Guid.TryParse(Path.GetFileNameWithoutExtension(path), out var fileId) || fileId != id)
            throw new InvalidDataException("A workspace source has an invalid identifier.");
        return id;
    }
}
