using System.IO;

namespace Foldwell.Storage;

internal sealed record TranscriptSegment(double StartSeconds, double EndSeconds, string Text);
internal sealed record TranscriptData(string Text, TranscriptSegment[] Segments, DateTimeOffset Modified, string Model, bool Edited = false);

internal sealed partial class Workspace
{
    internal string TranscriptPath(Guid recording) => EntryPath("transcripts", recording);

    internal TranscriptData? ReadTranscript(Guid recording)
    {
        var path = TranscriptPath(recording);
        if (!File.Exists(path)) return null;
        LocalFiles.RequirePlainPath(path);
        var transcript = LocalFiles.Read<TranscriptData>(path);
        if (transcript.Text is null || transcript.Segments is null || transcript.Segments.Any(segment =>
            segment is null || !double.IsFinite(segment.StartSeconds) || !double.IsFinite(segment.EndSeconds) ||
            segment.StartSeconds < 0 || segment.EndSeconds < segment.StartSeconds || segment.Text is null))
            throw new InvalidDataException("This transcript contains invalid text or timing data.");
        return transcript;
    }

    internal void SaveTranscript(Guid recording, TranscriptData transcript, TranscriptData? expected)
    {
        if (!recordings.TryGetValue(recording, out var entry) || entry.State == EntryState.Trash || ProjectIsTrashed(entry.ProjectId))
            throw new InvalidOperationException("Restore the recording before editing its transcript.");
        var path = TranscriptPath(recording);
        LocalFiles.RequirePlainPath(Area("transcripts"));
        var disk = ReadTranscript(recording);
        if (disk is null ? expected is not null : expected is null ||
            disk.Text != expected.Text || disk.Modified != expected.Modified || disk.Model != expected.Model ||
            disk.Edited != expected.Edited || !disk.Segments.SequenceEqual(expected.Segments))
            throw new IOException("This transcript changed outside Mercury. Reopen the recording before saving.");
        LocalFiles.Write(path, transcript, replace: expected is not null);
    }
}
