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
    /// True while the session's folder is being renamed or switched. New artifact mutations fail
    /// closed instead of racing a directory move or lock transfer.
    /// </summary>
    public bool IsTransitioning { get; set; }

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

    public void Dispose() => Lock?.Dispose();
}
