namespace Foldwell.Storage;

internal enum EntryState { Active, Archived, Trash }

internal sealed record Project(Guid Id, string Name, string Description, string Color, bool Archived,
    bool Favorite = false, DateTimeOffset? TrashedAt = null);

internal sealed record Recording(Guid Id, string Title, Guid? ProjectId, Guid[] NoteIds, EntryState State,
    DateTimeOffset Created, long Frames, int SampleRate, bool Recovered = false, Guid? SessionId = null, int Part = 1,
    DateTimeOffset? TrashedAt = null)
{
    public TimeSpan Duration => TimeSpan.FromSeconds((double)Frames / SampleRate);
}
