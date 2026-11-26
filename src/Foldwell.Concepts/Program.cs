using System.Text.Json;

namespace Foldwell.Concepts;

internal sealed record ConceptContext(string Id, string Text);
internal sealed record ApprovedConcept(string Id, string Label);
internal sealed record RelatedConcept(string Id, float Score);
internal sealed record ConceptSuggestion(string Phrase, float Score, IReadOnlyList<RelatedConcept> Related);
internal sealed record ConceptResponse(IReadOnlyList<ConceptSuggestion> Suggestions);

internal sealed class ConceptRequest
{
    public required string ModelDirectory { get; init; }
    public string? Mode { get; init; }
    public bool Probe { get; init; }
    public string? Document { get; init; }
    public ConceptContext[]? Contexts { get; init; }
    public ApprovedConcept[]? Approved { get; init; }
    public string[]? Rejected { get; init; }
    public string[]? Preferred { get; init; }
    public string[]? Deprioritized { get; init; }
    public int ProjectContextCount { get; init; }
    public string? CacheDirectory { get; init; }
}

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["--check-runtime"]) return 0;
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Foldwell.Concepts requires a request file and a response file.");
            return 2;
        }

        try
        {
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            using var input = File.OpenRead(args[0]);
            var request = JsonSerializer.Deserialize<ConceptRequest>(input, json)
                ?? throw new InvalidDataException("The concept request is empty.");
            if (string.IsNullOrWhiteSpace(request.ModelDirectory))
                throw new InvalidDataException("The Granite model directory is missing.");

            var fast = string.Equals(request.Mode, "fast", StringComparison.OrdinalIgnoreCase);
            using var encoder = new GraniteEncoder(request.ModelDirectory, fast,
                request.Probe ? null : request.CacheDirectory);
            ConceptResponse response;
            if (request.Probe)
            {
                encoder.Embed([encoder.Tokenize("Titanium verifies Granite English concept discovery.")]);
                response = new ConceptResponse([]);
            }
            else
            {
                response = new ConceptResponse(ConceptDiscovery.Discover(request, encoder));
            }

            using var output = File.Create(args[1]);
            JsonSerializer.Serialize(output, response, json);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
}
