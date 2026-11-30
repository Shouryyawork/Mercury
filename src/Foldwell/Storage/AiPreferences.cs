namespace Foldwell.AI;

// Retain the stored Full settings when Lite updates the shared preferences.
internal sealed record AiPreferences(bool ConceptSuggestions = false, bool Fast = false)
{
    public string Mode => Fast ? "fast" : "quiet";
}
