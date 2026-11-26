namespace Titanium.Intelligence;

internal enum AiFeature { Concepts, NoteAssistant, KnowledgeDatabase, Speech }

// The application owner starts, cancels, and releases jobs from its UI dispatcher.
// Only the job's cancellation token crosses into background work.
internal sealed class IntelligenceJobs
{
    private Job? active;

    public bool IsBusy => active is not null;

    public Job? TryStart(AiFeature feature)
    {
        if (active is not null) return null;
        active = new Job(this, feature);
        return active;
    }

    public void Cancel(AiFeature? feature = null)
    {
        if (active is { } job && (feature is null || job.Feature == feature))
            job.Cancel();
    }

    internal sealed class Job(IntelligenceJobs owner, AiFeature feature) : IDisposable
    {
        private readonly CancellationTokenSource cancellation = new();

        internal AiFeature Feature { get; } = feature;
        public CancellationToken Token => cancellation.Token;
        public bool CanReport => owner.active == this && !cancellation.IsCancellationRequested;

        internal void Cancel() => cancellation.Cancel();

        public void Dispose()
        {
            if (owner.active != this) return;
            owner.active = null;
            cancellation.Dispose();
        }
    }
}
