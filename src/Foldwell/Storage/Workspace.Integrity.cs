using System.IO;

namespace Foldwell.Storage;

internal sealed partial class Workspace
{
    internal static string InspectIntegrity(string root)
    {
        var marker = Path.Combine(root, Marker);
        LocalFiles.RequirePlainPath(marker);
        var header = LocalFiles.Read<WorkspaceInfo>(marker);
        if (header.Version != 1 || header.Id == Guid.Empty) throw new InvalidDataException("Unsupported workspace marker.");
        var count = 0;
        foreach (var area in new[] { "notes", "projects", "recordings", "folders" })
        {
            var directory = Path.Combine(root, area);
            LocalFiles.RequirePlainPath(directory);
            foreach (var file in Directory.EnumerateFiles(directory, area == "notes" ? "*.md" : "*.json"))
            {
                LocalFiles.RequirePlainPath(file);
                var id = area switch
                {
                    "notes" => ReadNote(File.ReadAllText(file), file, out _).Info.Id,
                    "projects" => LocalFiles.Read<Project>(file).Id,
                    "folders" => LocalFiles.Read<Folder>(file).Id,
                    _ => LocalFiles.Read<Recording>(file).Id
                };
                CheckId(file, id);
                if (area == "recordings" && !File.Exists(Path.ChangeExtension(file, ".wav")))
                    throw new InvalidDataException("A recording is missing its WAV file.");
                count++;
            }
        }
        return $"Workspace v{header.Version} · {count} entries parsed · identifiers and recording file presence verified";
    }
}
