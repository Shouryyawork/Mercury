using System.IO;
using Foldwell.Storage;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static void Stage2StorageChecks(string temp)
    {
        using var workspace = new Workspace(Path.Combine(temp, "stage2"));
        var note = workspace.CreateNote("Robotics", "LiDAR mapping helps warehouse navigation.", null, null);
        var originalNote = File.ReadAllBytes(workspace.NotePath(note.Info.Id));
        var draft = workspace.BeginCapture("Field sample", null, note.Info.Id);
        using (var wav = workspace.OpenCapturePart(draft)) wav.Append(new byte[32_000], 32_000);
        var recording = workspace.CompleteCapture(draft)!;
        var originalWav = File.ReadAllBytes(workspace.AudioPath(recording.Id));
        var recognized = new TranscriptData("Lidar mapping", [new TranscriptSegment(0, 1, "Lidar mapping")], DateTimeOffset.UtcNow, "Parakeet");
        workspace.SaveTranscript(recording.Id, recognized, expected: null);
        var corrected = recognized with { Text = "LiDAR mapping", Modified = DateTimeOffset.UtcNow, Edited = true };
        workspace.SaveTranscript(recording.Id, corrected, recognized);
        Throws<IOException>(() => workspace.SaveTranscript(recording.Id, recognized, recognized), "Stale transcript save preserves corrections");

        var noteSource = new ConceptSource(note.Info.Id, false);
        var transcriptSource = new ConceptSource(recording.Id, true);
        workspace.ReviewConcepts(noteSource, ["LiDAR mapping"], ["college"]);
        workspace.ReviewConcepts(transcriptSource, ["lidar mapping"], []);
        Check(workspace.Concepts.Definitions.Length == 1 && workspace.Concepts.Links.Length == 2 &&
            workspace.Concepts.Rejections.Single().Phrase == "college", "Concept approvals reuse the node and record explicit rejections");
        Check(File.ReadAllBytes(workspace.NotePath(note.Info.Id)).SequenceEqual(originalNote), "Review preserves original Markdown bytes");
        Check(File.ReadAllBytes(workspace.AudioPath(recording.Id)).SequenceEqual(originalWav), "Transcript edits preserve original WAV bytes");

        var backup = Path.Combine(temp, "stage2.zip");
        workspace.Backup(backup);
        using var restored = new Workspace(Workspace.RestoreBackup(backup, temp));
        Check(restored.ReadTranscript(recording.Id) is { Text: "LiDAR mapping", Edited: true }, "Backup keeps transcript corrections");
        Check(restored.Concepts.Links.Any(link => link.Source == transcriptSource) && restored.Notes.ContainsKey(note.Info.Id),
            "Backup keeps concept relationships and notes");
        restored.SaveRecording(restored.Recordings[recording.Id] with { State = EntryState.Trash });
        Check(restored.ReadTranscript(recording.Id) is not null, "Trash keeps a recording's transcript");
        restored.PurgeRecording(recording.Id);
        Check(restored.ReadTranscript(recording.Id) is null && restored.Concepts.Links.All(link => link.Source != transcriptSource),
            "Permanent recording deletion clears its transcript and concept links");
    }
}
