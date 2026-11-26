using System.Security.Cryptography;
using System.Text;

namespace Foldwell.Storage;

internal static class TitaniumPaths
{
    internal static string SettingsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Foldwell");
    internal static string DefaultWorkspace => Path.Combine(SettingsFolder, "Workspace");
    internal static string PreferencesPath => Path.Combine(SettingsFolder, "preferences.json");
    internal const string WorkspaceMarker = ".foldwell.json";

    internal static string? IsolatedWorkspace(string[] args) =>
        args.Length >= 2 && args[0] == "--workspace" ? Path.GetFullPath(args[1]) : null;

    internal static string InstanceSuffix(string? isolatedPath) => isolatedPath is null ? "CurrentUser" :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(isolatedPath.ToUpperInvariant())))[..16];

    internal static string SearchSettings(string? isolatedPath) =>
        isolatedPath is null ? SettingsFolder : isolatedPath + ".titanium-test";
}
