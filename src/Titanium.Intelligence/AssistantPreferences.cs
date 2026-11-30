using System.Text.Json;

namespace Titanium.Intelligence;

internal sealed record AssistantPreferences(QwenProfile DefaultProfile = QwenProfile.Fast, int ResidencySeconds = 30)
{
    private static string PathName => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Foldwell", "mercury-core-settings.json");

    internal static AssistantPreferences Read()
    {
        try
        {
            var settings = JsonSerializer.Deserialize<AssistantPreferences>(File.ReadAllText(PathName), KnowledgeStore.Json);
            return settings is not null && Enum.IsDefined(settings.DefaultProfile) && settings.ResidencySeconds is >= 0 and <= 600
                ? settings : new();
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    internal void Save()
    {
        var path = PathName;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(staging, JsonSerializer.Serialize(this, KnowledgeStore.Json));
            File.Move(staging, path, overwrite: true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }
}
