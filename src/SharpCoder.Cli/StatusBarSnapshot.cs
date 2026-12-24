using System;
using SharpCoder;

namespace SharpCoder.Cli;

/// <summary>
/// Immutable, CLI-only state used by the inline status bar. The snapshot is refreshed by the
/// composition root at safe session-owning boundaries so session switches, token accounting,
/// model settings and activity changes are reflected without adding rendering hooks to the core
/// library or enumerating <see cref="AgentSession.MessageHistory"/> from a background heartbeat.
/// <see cref="Sandbox"/> is the effective sandbox mode: <see cref="SandboxMode.Off"/> when tools
/// run on the host (or when bash is disabled so no container is started), otherwise the
/// configured container mode.
/// </summary>
internal sealed record StatusBarSnapshot(
    string Model,
    string? Reasoning,
    string SessionName,
    long ContextTokens,
    int MaxContextTokens,
    double CompactionThreshold,
    SandboxMode Sandbox = SandboxMode.Off,
    string Activity = "idle",
    TimeSpan? ActivityElapsed = null,
    int RunningSubAgents = 0,
    SshStatusBarInfo? Ssh = null,
    int StagedAttachments = 0)
{
    /// <summary>Returns a copy with the current live activity and optional elapsed time.</summary>
    public StatusBarSnapshot WithActivity(string activity, TimeSpan? elapsed = null) =>
        this with { Activity = activity, ActivityElapsed = elapsed };
}

/// <summary>
/// Thread-safe snapshot cache for the CLI inline status bar. <see cref="Refresh"/> runs only on
/// the session-owning thread at safe turn/command boundaries; <see cref="Current"/> reads only the
/// published immutable entry and <see cref="AgentSession.LastKnownContextTokens"/> so 80 ms
/// heartbeat repaints never enumerate <see cref="AgentSession.MessageHistory"/>.
/// </summary>
internal sealed class StatusBarSnapshotCache
{
    private sealed record Entry(
        StatusBarSnapshot Baseline,
        AgentSession? Session,
        long BaselineEstimatedTokens);

    private volatile Entry? _entry;
    private volatile bool _dirty = true;
    private Func<int>? _runningSubAgents;
    private Func<int>? _stagedAttachments;
    private Func<SshStatusBarInfo?>? _sshStatusProvider;

    /// <summary>
    /// Live sub-agent count folded into <see cref="Current"/> without marking the baseline dirty.
    /// The count changes independently of sessions, so the heartbeat can read it on every repaint.
    /// </summary>
    public Func<int>? RunningSubAgentsProvider
    {
        get => _runningSubAgents;
        set => _runningSubAgents = value;
    }

    /// <summary>
    /// Live staged attachment count folded into <see cref="Current"/> without marking the baseline dirty.
    /// </summary>
    public Func<int>? StagedAttachmentsProvider
    {
        get => _stagedAttachments;
        set => _stagedAttachments = value;
    }

    /// <summary>
    /// Lock-free SSH status bar overlay folded into <see cref="Current"/> without blocking or
    /// enumerating session history.
    /// </summary>
    public Func<SshStatusBarInfo?>? SshStatusProvider
    {
        get => _sshStatusProvider;
        set => _sshStatusProvider = value;
    }

    /// <summary>Marks the cached baseline stale so the next eligible boundary recomputes it.</summary>
    public void MarkDirty() => _dirty = true;

    /// <summary>
    /// Refreshes the baseline snapshot only when the status bar is eligible to render and the
    /// cached entry is missing, dirty, or points at a different session. Disabled, raw, and
    /// redirected runs skip <see cref="AgentSession.EstimatedContextTokens"/> completely.
    /// </summary>
    public StatusBarSnapshot? RefreshIfEligible(
        bool eligible,
        CliOptions options,
        AgentSession? session,
        ManagedSessionInfo? info,
        string? resolvedModel = null,
        RuntimeModelSettings? settings = null)
    {
        if (!eligible)
            return null;

        var current = _entry;
        if (!_dirty && current is not null && ReferenceEquals(current.Session, session))
            return current.Baseline;

        return Refresh(options, session, info, resolvedModel, settings);
    }

    /// <summary>
    /// Computes and publishes a fresh baseline snapshot on the session-owning thread.
    /// </summary>
    public StatusBarSnapshot Refresh(
        CliOptions options,
        AgentSession? session,
        ManagedSessionInfo? info,
        string? resolvedModel = null,
        RuntimeModelSettings? settings = null)
    {
        var estimated = session?.EstimatedContextTokens ?? 0;
        var lastKnown = session?.LastKnownContextTokens ?? 0;
        var snapshot = Program.BuildStatusBarSnapshot(
            options,
            session,
            info,
            Math.Max(lastKnown, estimated),
            resolvedModel,
            settings);
        var ssh = _sshStatusProvider?.Invoke();
        if (ssh is not null)
            snapshot = snapshot with { Ssh = ssh };
        var stagedAttachments = _stagedAttachments?.Invoke() ?? 0;
        if (stagedAttachments > 0)
            snapshot = snapshot with { StagedAttachments = stagedAttachments };
        _entry = new Entry(snapshot, session, estimated);
        _dirty = false;
        return snapshot;
    }

    /// <summary>
    /// Updates the cached token baseline after compaction without enumerating
    /// <see cref="AgentSession.MessageHistory"/> from a background repaint.
    /// </summary>
    public void UpdateAfterCompaction(long tokensAfter)
    {
        var current = _entry;
        if (current is null)
            return;

        var clamped = Math.Max(0, tokensAfter);
        _entry = current with
        {
            Baseline = current.Baseline with { ContextTokens = clamped },
            BaselineEstimatedTokens = clamped,
        };
    }

    /// <summary>
    /// Returns the latest snapshot without enumerating <see cref="AgentSession.MessageHistory"/>.
    /// </summary>
    public StatusBarSnapshot? Current()
    {
        var entry = _entry;
        if (entry is null)
            return null;

        var lastKnown = entry.Session?.LastKnownContextTokens ?? 0;
        var contextTokens = Math.Max(lastKnown, entry.BaselineEstimatedTokens);
        var snapshot = contextTokens == entry.Baseline.ContextTokens
            ? entry.Baseline
            : entry.Baseline with { ContextTokens = contextTokens };
        var runningSubAgents = _runningSubAgents?.Invoke() ?? 0;
        if (runningSubAgents != snapshot.RunningSubAgents)
            snapshot = snapshot with { RunningSubAgents = runningSubAgents };
        var stagedAttachments = _stagedAttachments?.Invoke() ?? 0;
        if (stagedAttachments != snapshot.StagedAttachments)
            snapshot = snapshot with { StagedAttachments = stagedAttachments };
        var ssh = _sshStatusProvider?.Invoke();
        if (!Equals(ssh, snapshot.Ssh))
            snapshot = snapshot with { Ssh = ssh };
        return snapshot;
    }
}
