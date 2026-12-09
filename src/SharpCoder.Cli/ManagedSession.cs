namespace SharpCoder.Cli;

/// <summary>Active session state, folder paths, metadata and owned lock for one CLI process.</summary>
internal sealed class ManagedSession : IDisposable
{
    public required AgentSession Session { get; init; }

    /// <summary>
    /// Display details for the active folder. Settable so a rename can point the same live
    /// session at its new name/path without replacing the <see cref="AgentSession"/>.
    /// </summary>
    public required ManagedSessionInfo Info { get; set; }

    public SessionManifest? Manifest { get; set; }

    public SessionLock? Lock { get; set; }

    /// <summary>
    /// True while the session's folder is being renamed or switched. New artifact mutations and
    /// lifecycle event writes wait/fail closed instead of racing a directory move or lock transfer.
    /// Access is synchronized by <see cref="TransitionSync"/>.
    /// </summary>
    public bool IsTransitioning { get; set; }

    /// <summary>
    /// True once this session has been retired or disposed and its owner lock is being released.
    /// Synchronized by <see cref="TransitionSync"/>; new artifact mutations and lifecycle writes
    /// fail closed or skip writing once set.
    /// </summary>
    internal bool IsRetired { get; set; }

    /// <summary>Synchronizes folder-transition admission with artifact and lifecycle writes.</summary>
    internal object TransitionSync { get; } = new();

    /// <summary>
    /// Number of artifact mutations and lifecycle event writes currently admitted for this session.
    /// Shared across both writer kinds under <see cref="TransitionSync"/> so a rename can never
    /// observe a path-key mismatch and begin moving the folder while a write is still active.
    /// </summary>
    internal int ActiveFolderWrites;

    /// <summary>Signalled when <see cref="ActiveFolderWrites"/> reaches zero.</summary>
    internal TaskCompletionSource? FolderWritesIdleSignal;

    /// <summary>Signalled when <see cref="IsTransitioning"/> returns to false.</summary>
    internal TaskCompletionSource? TransitionReleasedSignal;

    public string? Directory => Info.Directory;

    public string? LatestPath => Directory is null ? null : Path.Combine(Directory, "latest.json");

    public string? ManifestPath => Directory is null ? null : Path.Combine(Directory, "session.json");

    public string? ContextDirectory => Directory is null ? null : Path.Combine(Directory, "context");

    public string? ArtifactsDirectory => Directory is null ? null : Path.Combine(Directory, "artifacts");

    public string? CheckpointsPath => Directory is null ? null : Path.Combine(Directory, "checkpoints.jsonl");

    public string? EventsPath => Directory is null ? null : Path.Combine(Directory, "events.jsonl");

    /// <summary>Creates an in-memory session for <c>--no-session-history</c>; no files are touched.</summary>
    public static ManagedSession Ephemeral(SharpCoderHome home, AgentSession session) => new()
    {
        Session = session,
        Info = new ManagedSessionInfo(
            Name: null,
            Directory: null,
            HomePath: home.Path,
            HomeSource: home.Source,
            HistoryEnabled: false,
            Restored: false,
            Warning: null),
    };

    public void Dispose()
    {
        TaskCompletionSource? transitionReleased;
        Task? pendingWrites = null;
        lock (TransitionSync)
        {
            IsRetired = true;
            transitionReleased = TransitionReleasedSignal;
            TransitionReleasedSignal = null;
            if (ActiveFolderWrites > 0)
            {
                FolderWritesIdleSignal ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                pendingWrites = FolderWritesIdleSignal.Task;
            }
        }
        transitionReleased?.TrySetResult();
        if (pendingWrites is not null)
        {
            // Never release the owner lock while an already-admitted writer still holds its
            // folder-write lease. IsRetired=true above already rejects all new writers, so the
            // remaining bounded local I/O drains cleanly before the lock is freed.
            pendingWrites.GetAwaiter().GetResult();
        }

        var ownedLock = Lock;
        Lock = null;
        ownedLock?.Dispose();
    }
}
