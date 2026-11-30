using System.IO;
using Foldwell.Audio;

namespace Foldwell.Storage;

internal sealed partial class Workspace
{
    internal const double RecordingCardWidth = 360;
    internal const double RecordingCardHeight = 152;

    public CaptureDraft BeginCapture(string? title, Guid? projectId, Guid? noteId, bool attachToJournal = false)
    {
        ValidatePlacement(projectId, null);
        if (ProjectIsTrashed(projectId))
            throw new IOException("Restore the project before starting a recording there.");
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        return new CaptureDraft(new Recording(id,
            LocalFiles.CleanTitle(title, $"Voice note · {now.LocalDateTime:MMM d, HH:mm}"),
            projectId, noteId is Guid note ? [note] : [], EntryState.Active, now, 0, PcmWave.SampleRate, SessionId: id),
            attachToJournal ? noteId : null);
    }

    internal PcmWave OpenCapturePart(CaptureDraft draft)
    {
        lock (captureJournalGate)
        {
            ValidatePlacement(draft.Info.ProjectId, null);
            LocalFiles.Write(EntryPath(".pending", draft.Info.Id), draft, replace: false);
            return new PcmWave(PendingAudio(draft.Info.Id));
        }
    }

    public Recording? CompleteCapture(CaptureDraft draft, bool recovered = false,
        Func<Guid, Recording, bool>? attachJournalPart = null)
    {
        Recording? recording;
        var id = draft.Info.Id;
        var metadata = EntryPath(".pending", id);
        lock (captureJournalGate)
        {
            var pending = PendingAudio(id);
            var audio = AudioPath(id);
            if (recordings.TryGetValue(id, out var existing) && File.Exists(audio) && !File.Exists(pending))
                recording = existing;
            else
            {
                if (File.Exists(pending) && File.Exists(audio))
                    throw new IOException("A WAV with this recording identity already exists. Both files were kept.");
                var path = File.Exists(pending) ? pending : audio;
                if (!File.Exists(path))
                {
                    File.Delete(metadata);
                    return null;
                }
                LocalFiles.RequirePlainPath(path);
                var frames = PcmWave.Repair(path, draft.Info.SampleRate);
                if (frames == 0 && path == pending)
                {
                    File.Delete(pending);
                    File.Delete(metadata);
                    return null;
                }
                if (path == pending)
                    File.Move(pending, audio);
                recording = SaveRecording(draft.Info with { Frames = frames, Recovered = recovered });
            }
        }
        // Keep the pending metadata until both the WAV and its note attachment have been saved.
        if (draft.JournalNoteId is Guid note && recording.State != EntryState.Trash)
        {
            if (attachJournalPart is null)
                AttachRecoveredJournalPart(note, recording);
            else if (!attachJournalPart(note, recording))
            {
                throw new IOException("The WAV is in Recordings. Mercury will retry the note attachment when the workspace reopens.");
            }
        }
        File.Delete(metadata);
        return recording;
    }

    private void AttachRecoveredJournalPart(Guid noteId, Recording recording)
    {
        if (!notes.TryGetValue(noteId, out var note)) return;
        var updated = AddJournalRecording(note, recording);
        if (updated != note) SaveNote(updated);
    }

    internal NoteFile AddJournalRecording(NoteFile note, Recording recording, SpatialBounds? placement = null)
    {
        if (Knowledge.HasAudioReference(note, recording.Id, Knowledge.AudioAttachmentKind)) return note;
        var markdown = Knowledge.AudioAttachment(recording);
        var layout = note.Info.Spatial ?? SpatialLayout.Create(showCanvas: false);
        if (HasUnavailableCanvas(note.Info.Id) || layout.Items.Length >= SpatialLayout.MaxItems)
            return note with { Body = Knowledge.AppendAudioBlock(note.Body, markdown, recording.Id, Knowledge.AudioAttachmentKind) };

        var card = new SpatialItem(Guid.NewGuid(), SpatialKind.Recording, placement ?? JournalRecordingBounds(layout), markdown);
        return note with { Info = note.Info with { Spatial = layout with { Items = [.. layout.Items, card] } } };
    }

    private static SpatialBounds JournalRecordingBounds(SpatialLayout layout)
    {
        const double gap = 18;
        var body = layout.Items.Single(item => item.Kind == SpatialKind.Body).Bounds;
        var x = body.X + (layout.ShowCanvas ? body.Width + gap : Math.Max(0, body.Width - RecordingCardWidth));
        var y = body.Y + (layout.ShowCanvas ? 0 : 48);
        foreach (var item in layout.Items.Where(item => item.Kind != SpatialKind.Body).OrderBy(item => item.Bounds.Y))
        {
            var other = item.Bounds;
            if (x < other.X + other.Width + gap && x + RecordingCardWidth + gap > other.X &&
                y < other.Y + other.Height + gap && y + RecordingCardHeight + gap > other.Y)
                y = other.Y + other.Height + gap;
        }
        return new SpatialBounds(Math.Min(SpatialLayout.MaxCoordinate, x), Math.Min(SpatialLayout.MaxCoordinate, y),
            RecordingCardWidth, RecordingCardHeight);
    }

    private void RecoverCaptures()
    {
        foreach (var path in Directory.EnumerateFiles(Area(".pending"), "*.json"))
        {
            try
            {
                LocalFiles.RequirePlainPath(path);
                var draft = LocalFiles.Read<CaptureDraft>(path);
                if (draft.Info is null)
                    throw new InvalidDataException("The recording journal is missing its session metadata.");
                CheckId(path, draft.Info.Id);
                if (CompleteCapture(draft, recovered: true) is { } saved)
                    RecoveryMessages.Add($"Recovered recording “{saved.Title}”.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                RecoveryMessages.Add($"Could not recover {Path.GetFileName(path)}. {ex.Message}");
            }
        }
    }

    public Recording SaveRecording(Recording entry)
    {
        ValidatePlacement(entry.ProjectId, null);
        var previous = recordings.GetValueOrDefault(entry.Id);
        var updated = entry with
        {
            Title = LocalFiles.CleanTitle(entry.Title, "Untitled recording"),
            TrashedAt = TrashDate(entry.State, previous?.State, previous?.TrashedAt, DateTimeOffset.UtcNow)
        };
        WriteObject(EntryPath("recordings", updated.Id), updated);
        recordings[updated.Id] = updated;
        return updated;
    }

    public void PurgeRecording(Guid id)
    {
        if (recordings[id].State != EntryState.Trash)
            throw new InvalidOperationException("Move the recording to Trash before deleting it permanently.");
        var metadata = EntryPath("recordings", id);
        var audio = AudioPath(id);
        RequireUnchangedObject(metadata);
        // Keep the metadata writable and protected from edits while deleting the WAV.
        using (var stream = new FileStream(metadata, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete))
        {
            using var reader = new StreamReader(stream);
            if (reader.ReadToEnd() != savedObjectText[metadata])
                throw new IOException("This recording changed outside Mercury. Reopen the workspace before deleting it.");
            try { LocalFiles.RequirePlainPath(audio); }
            catch (FileNotFoundException) { }
            File.Delete(audio);
            File.Delete(metadata);
        }
        savedObjectText.Remove(metadata);
        recordings.Remove(id);
        try
        {
            var transcript = TranscriptPath(id);
            if (File.Exists(transcript))
            {
                LocalFiles.RequirePlainPath(Area("transcripts"));
                LocalFiles.RequirePlainPath(transcript);
                File.Delete(transcript);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RecoveryMessages.Add($"Could not remove the transcript for a deleted recording. {ex.Message}");
        }
#if MERCURY_FULL
        PurgeConceptSource(new ConceptSource(id, true));
#endif
    }

    public (Guid Id, string Name) Attach(string source)
    {
        source = LocalFiles.LocalPath(source);
        var name = Path.GetFileName(source);
        var id = Guid.NewGuid();
        var directory = Path.Combine(Area("attachments"), id.ToString("N"));
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, name);
        try
        {
            LocalFiles.AtomicWrite(destination, false, output =>
            {
                using var input = File.OpenRead(source);
                input.CopyTo(output);
            });
        }
        catch
        {
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
            throw;
        }
        return (id, name);
    }

    public string? AttachmentPath(Guid id)
    {
        var directory = Path.Combine(Area("attachments"), id.ToString("N"));
        if (!Directory.Exists(directory))
            return null;
        LocalFiles.RequirePlainPath(directory);
        var path = Directory.EnumerateFiles(directory).FirstOrDefault(file => !file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
        if (path is not null)
            LocalFiles.RequirePlainPath(path);
        return path;
    }

    public static void ExportFile(string source, string destination)
    {
        destination = LocalFiles.LocalPath(destination);
        LocalFiles.AtomicWrite(destination, false, output =>
        {
            using var input = File.OpenRead(source);
            input.CopyTo(output);
        });
    }
}
