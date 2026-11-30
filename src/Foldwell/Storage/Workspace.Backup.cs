using System.IO;
using System.IO.Compression;

namespace Foldwell.Storage;

internal sealed partial class Workspace
{
    public void Backup(string destination)
    {
        destination = LocalFiles.LocalPath(destination);
        if (LocalFiles.IsWithin(Root, destination))
            throw new IOException("Save the backup outside the workspace.");
        LocalFiles.AtomicWrite(destination, false, stream =>
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
            zip.CreateEntryFromFile(Path.Combine(Root, Marker), Marker);
            foreach (var area in DataFolders)
                AddFolder(zip, Area(area));
        });
    }

    private void AddFolder(ZipArchive zip, string directory)
    {
        LocalFiles.RequirePlainPath(directory);
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            if (Path.GetFileName(file).StartsWith(".foldwell-", StringComparison.Ordinal) &&
                file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            LocalFiles.RequirePlainPath(file);
            zip.CreateEntryFromFile(file, Path.GetRelativePath(Root, file).Replace('\\', '/'),
                file.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
        }
        foreach (var child in Directory.EnumerateDirectories(directory))
            if (!string.Equals(child, Path.Combine(Area("concepts"), "embeddings"), StringComparison.OrdinalIgnoreCase))
                AddFolder(zip, child);
    }

    public static string RestoreBackup(string archive, string parent)
    {
        parent = LocalFiles.LocalPath(parent);
        archive = LocalFiles.LocalPath(archive);
        LocalFiles.RequirePlainPath(parent);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var target = Path.Combine(parent, $"Mercury restored {DateTime.Now:yyyy-MM-dd} {suffix}");
        var staging = Path.Combine(parent, $".foldwell-restore-{suffix}");
        Directory.CreateDirectory(staging);
        try
        {
            using (var zip = ZipFile.OpenRead(archive))
            {
                if (zip.GetEntry(Marker) is null)
                    throw new InvalidDataException("This ZIP does not contain a Mercury workspace.");
                foreach (var entry in zip.Entries)
                {
                    var parts = entry.FullName.Split('/');
                    if (parts.Length == 0 || parts.Any(InvalidZipPart) ||
                        (parts.Length == 1 ? parts[0] != Marker : !DataFolders.Contains(parts[0])))
                        throw new InvalidDataException("This backup contains an unsupported path.");
                    var destination = Path.Combine(staging, Path.Combine(parts));
                    if (!LocalFiles.IsWithin(staging, destination))
                        throw new InvalidDataException("A backup entry points outside the restore folder.");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: false);
                }
            }

            using (var restored = new Workspace(staging, recover: false))
            {
#if MERCURY_FULL
                _ = restored.Concepts;
#endif
                foreach (var recording in restored.Recordings.Values)
                    if (recording.State != EntryState.Trash && !File.Exists(restored.AudioPath(recording.Id)))
                        throw new InvalidDataException($"The backup is missing the WAV for “{recording.Title}”.");
            }
            Directory.Move(staging, target);
            return target;
        }
        finally
        {
            if (LocalFiles.IsWithin(parent, staging) && Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static bool InvalidZipPart(string name) =>
        string.IsNullOrEmpty(name) || name is "." or ".." || name.EndsWith(' ') || name.EndsWith('.') ||
        name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
        name.Split('.')[0].ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" or
            "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9" or
            "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9";
}
