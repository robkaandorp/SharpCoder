using System.Runtime.CompilerServices;

namespace SharpCoder.Cli;

/// <summary>Authorization outcome observed by <see cref="SshAuthorizationGate"/> for the current serial call.</summary>
internal enum SshAuthorizationOutcome
{
    None,
    Allowed,
    Denied,
    Faulted,
}

/// <summary>Immutable snapshot of an approved SSH tool call bound to a single generation and profile revision.</summary>
internal sealed record SshPreparedOperation(
    long GenerationId,
    long ProfileRevision,
    ISshSession PinnedSession,
    string TargetDisplay,
    string? RemoteWorkDirectory,
    SshShellProfile ShellProfile,
    SshAccessMode EffectiveMode,
    bool SftpAvailable,
    bool SftpSupportsPosixRename,
    string ToolName,
    SshOperationSideEffect SideEffect,
    SshWriteIntent WriteIntent,
    string? Command,
    int? TimeoutMs,
    string? RemotePath,
    int? Offset,
    int? Limit,
    int? MaxEntries,
    string? Content,
    string? OldString,
    string? NewString,
    short? TargetOriginalUnixMode = null);

/// <summary>Single-use execution lease issued by <see cref="SshAuthorizationGate"/> and consumed once by <see cref="SshTools"/>.</summary>
internal sealed record SshApprovedOperationLease(
    long LeaseId,
    string TurnId,
    string? SessionId,
    SshPreparedOperation Operation);

/// <summary>CLI-only structured render metrics attached per <see cref="ToolCallUpdate"/> for SSH tool rows.</summary>
internal sealed record SshRenderFacts(
    string ToolName,
    string Target,
    string Subject,
    SshCommandOutcome? CommandOutcome = null,
    int? ExitCode = null,
    int? StdoutLines = null,
    int? StderrLines = null,
    int? Chars = null,
    int? EntryCount = null,
    int? StartLine = null,
    int? EndLine = null,
    int? TotalLines = null,
    int? RemovedChars = null,
    int? AddedChars = null,
    bool Truncated = false,
    bool Denied = false,
    string? DeniedReason = null,
    bool Cancelled = false,
    string? ErrorDiagnostic = null);

/// <summary>Weak per-update store for <see cref="SshRenderFacts"/> (never modifies core <see cref="ToolCallFacts"/>).</summary>
internal static class SshRenderFactsStore
{
    private static readonly ConditionalWeakTable<ToolCallUpdate, SshRenderFacts> Store = new();

    public static void Attach(ToolCallUpdate update, SshRenderFacts facts) =>
        Store.AddOrUpdate(update, facts);

    public static bool TryGet(ToolCallUpdate update, out SshRenderFacts? facts) =>
        Store.TryGetValue(update, out facts);
}

/// <summary>
/// Host-owned serial invocation slot and per-turn SSH output budget for one wrapped agent turn.
/// Only one SSH tool call may occupy the slot between <see cref="StreamingUpdateKind.ToolCallStarted"/>
/// and <see cref="StreamingUpdateKind.ToolCallCompleted"/>; overlapping calls or missing slots fail closed.
/// </summary>
internal sealed class SshTurnChannel
{
    public const int DefaultTurnOutputBudgetBytes = 512 * 1024;

    private readonly object _slotLock = new();
    private readonly int _maxTurnOutputBytes;
    private long _nextLeaseId;
    private int _remainingOutputBytes;
    private string? _activeCallId;
    private string? _activeToolName;
    private SshApprovedOperationLease? _lease;
    private bool _overlapFault;
    private SshAuthorizationOutcome _authOutcome;
    private string? _authReason;
    private SshRenderFacts? _pendingFacts;

    public SshTurnChannel(string? turnId = null, string? sessionId = null, int maxTurnOutputBytes = DefaultTurnOutputBudgetBytes)
    {
        TurnId = string.IsNullOrWhiteSpace(turnId) ? Guid.NewGuid().ToString("N") : turnId;
        SessionId = sessionId;
        _maxTurnOutputBytes = Math.Max(0, maxTurnOutputBytes);
        _remainingOutputBytes = _maxTurnOutputBytes;
    }

    public string TurnId { get; }
    public string? SessionId { get; }

    public bool HasActiveSlot
    {
        get
        {
            lock (_slotLock)
                return _activeCallId is not null || _lease is not null;
        }
    }

    public bool TryReserveOutputBytes(int requestedBytes, out int grantedBytes)
    {
        if (requestedBytes <= 0)
        {
            grantedBytes = 0;
            return true;
        }

        while (true)
        {
            var current = Volatile.Read(ref _remainingOutputBytes);
            if (current <= 0)
            {
                grantedBytes = 0;
                return false;
            }
            var grant = Math.Min(current, requestedBytes);
            if (Interlocked.CompareExchange(ref _remainingOutputBytes, current - grant, current) == current)
            {
                grantedBytes = grant;
                return true;
            }
        }
    }

    public void BeginToolCall(ToolCallUpdate? detail)
    {
        lock (_slotLock)
        {
            if (_activeCallId is not null)
            {
                // Fail closed if two tool calls ever overlap on the same serial slot.
                _lease = null;
                _overlapFault = true;
                _pendingFacts = null;
                return;
            }

            _activeCallId = !string.IsNullOrEmpty(detail?.CallId)
                ? detail.CallId
                : $"__ssh_call_{Interlocked.Increment(ref _nextLeaseId)}";
            _activeToolName = detail?.Name;
            _lease = null;
            _overlapFault = false;
            _authOutcome = SshAuthorizationOutcome.None;
            _authReason = null;
            _pendingFacts = null;
        }
    }

    public bool TryIssueLease(
        string toolName,
        SshPreparedOperation operation,
        out SshApprovedOperationLease? lease)
    {
        lock (_slotLock)
        {
            if (_overlapFault || _activeCallId is null || !string.Equals(_activeToolName, toolName, StringComparison.Ordinal))
            {
                lease = null;
                _authOutcome = SshAuthorizationOutcome.Faulted;
                _authReason = "SSH invocation slot is not active for this tool call.";
                return false;
            }

            lease = new SshApprovedOperationLease(
                Interlocked.Increment(ref _nextLeaseId),
                TurnId,
                SessionId,
                operation);
            _lease = lease;
            _authOutcome = SshAuthorizationOutcome.Allowed;
            _authReason = null;
            return true;
        }
    }

    public void RecordDenial(string toolName, SshAuthorizationOutcome outcome, string? reason)
    {
        lock (_slotLock)
        {
            _lease = null;
            if (_activeCallId is not null && string.Equals(_activeToolName, toolName, StringComparison.Ordinal))
            {
                _authOutcome = outcome;
                _authReason = reason;
            }
        }
    }

    /// <summary>
    /// Atomically consumes the single-use lease and runs <paramref name="admitCheck"/> as one
    /// decision against live generation, profile revision, and stop-all policy state.
    /// </summary>
    public bool TryConsumeLease(
        string expectedToolName,
        Func<SshApprovedOperationLease, (bool Allowed, string? Reason)> admitCheck,
        out SshApprovedOperationLease? lease,
        out string refusalReason)
    {
        ArgumentNullException.ThrowIfNull(admitCheck);

        SshApprovedOperationLease? candidate;
        lock (_slotLock)
        {
            candidate = _lease;
            _lease = null;

            if (_overlapFault || _activeCallId is null || !string.Equals(_activeToolName, expectedToolName, StringComparison.Ordinal))
            {
                lease = null;
                refusalReason = "Missing or overlapping SSH serial invocation slot.";
                return false;
            }
        }

        if (candidate is null)
        {
            lease = null;
            refusalReason = "Missing SSH authorization lease for this invocation.";
            return false;
        }

        if (!string.Equals(candidate.TurnId, TurnId, StringComparison.Ordinal) ||
            !string.Equals(candidate.Operation.ToolName, expectedToolName, StringComparison.Ordinal))
        {
            lease = null;
            refusalReason = "SSH authorization lease does not match this invocation.";
            return false;
        }

        var (allowed, reason) = admitCheck(candidate);
        if (!allowed)
        {
            lease = null;
            refusalReason = reason ?? "SSH operation is no longer authorized.";
            return false;
        }

        lease = candidate;
        refusalReason = string.Empty;
        return true;
    }

    public void PublishFacts(SshRenderFacts facts)
    {
        lock (_slotLock)
        {
            if (_activeCallId is not null)
                _pendingFacts = facts;
        }
    }

    public void CompleteToolCall(ToolCallUpdate? detail)
    {
        SshRenderFacts? factsToAttach;
        SshAuthorizationOutcome authOutcome;
        string? authReason;

        lock (_slotLock)
        {
            _lease = null;
            factsToAttach = _pendingFacts;
            authOutcome = _authOutcome;
            authReason = _authReason;

            _activeCallId = null;
            _activeToolName = null;
            _overlapFault = false;
            _pendingFacts = null;
            _authOutcome = SshAuthorizationOutcome.None;
            _authReason = null;
        }

        if (detail is null || !SshTools.IsSshToolName(detail.Name))
            return;

        if (factsToAttach is null && authOutcome is SshAuthorizationOutcome.Denied or SshAuthorizationOutcome.Faulted)
        {
            factsToAttach = new SshRenderFacts(
                ToolName: detail.Name,
                Target: string.Empty,
                Subject: SshTools.ExtractSubjectFromArgs(detail.Name, detail.Arguments),
                Denied: true,
                DeniedReason: authReason);
        }

        if (factsToAttach is not null)
            SshRenderFactsStore.Attach(detail, factsToAttach);
    }

    public void Reset()
    {
        lock (_slotLock)
        {
            _lease = null;
            _activeCallId = null;
            _activeToolName = null;
            _overlapFault = false;
            _pendingFacts = null;
            _authOutcome = SshAuthorizationOutcome.None;
            _authReason = null;
        }
    }
}

/// <summary>Async-local ambient scope carrying the active <see cref="SshTurnChannel"/> across <c>MoveNextAsync</c>.</summary>
internal static class SshTurnContext
{
    private static readonly AsyncLocal<SshTurnChannel?> Current = new();

    internal static SshTurnChannel? Active => Current.Value;

    internal static SshTurnChannel? EnterTurn(SshTurnChannel channel)
    {
        var previous = Current.Value;
        Current.Value = channel;
        return previous;
    }

    internal static IDisposable EnterTurnScope(SshTurnChannel channel)
    {
        var previous = EnterTurn(channel);
        return new TurnScope(previous);
    }

    internal static void ExitTurn(SshTurnChannel? previous) =>
        Current.Value = previous;

    private sealed class TurnScope(SshTurnChannel? previous) : IDisposable
    {
        public void Dispose() => ExitTurn(previous);
    }
}

/// <summary>
/// Wraps one <c>CodingAgent.ExecuteStreamingAsync</c> stream so <see cref="SshTurnChannel"/>
/// stays visible across <see cref="ToolAuthorizationGuard"/> and <see cref="SshTools"/>, opens and
/// closes the serial invocation slot on <c>ToolCallStarted</c>/<c>ToolCallCompleted</c>, and
/// invalidates any unconsumed lease on binder errors, cancellation, or stream disposal.
/// </summary>
internal static class SshTurnStream
{
    public static IAsyncEnumerable<StreamingUpdate> Wrap(
        IAsyncEnumerable<StreamingUpdate> updates,
        SshTurnChannel channel,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(updates);
        ArgumentNullException.ThrowIfNull(channel);
        return new WrappedStream(updates, channel, ct);
    }

    private sealed class WrappedStream(
        IAsyncEnumerable<StreamingUpdate> inner,
        SshTurnChannel channel,
        CancellationToken ct) : IAsyncEnumerable<StreamingUpdate>
    {
        public IAsyncEnumerator<StreamingUpdate> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            var effectiveCt = cancellationToken.CanBeCanceled && ct.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken)
                : null;
            var token = effectiveCt?.Token ?? (ct.CanBeCanceled ? ct : cancellationToken);
            return new WrappedEnumerator(inner.GetAsyncEnumerator(token), channel, effectiveCt);
        }
    }

    private sealed class WrappedEnumerator(
        IAsyncEnumerator<StreamingUpdate> inner,
        SshTurnChannel channel,
        CancellationTokenSource? linkedCts) : IAsyncEnumerator<StreamingUpdate>
    {
        public StreamingUpdate Current { get; private set; } = null!;

        public async ValueTask<bool> MoveNextAsync()
        {
            var previous = SshTurnContext.EnterTurn(channel);
            bool hasNext;
            try
            {
                hasNext = await inner.MoveNextAsync().ConfigureAwait(false);
            }
            finally
            {
                SshTurnContext.ExitTurn(previous);
            }

            if (!hasNext)
            {
                channel.Reset();
                return false;
            }

            var update = inner.Current;
            if (update.Kind == StreamingUpdateKind.ToolCallStarted)
                channel.BeginToolCall(update.ToolCall);
            else if (update.Kind == StreamingUpdateKind.ToolCallCompleted)
                channel.CompleteToolCall(update.ToolCall);

            Current = update;
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                channel.Reset();
                await inner.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                linkedCts?.Dispose();
            }
        }
    }
}
