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

/// <summary>
/// Immutable snapshot of an approved SSH tool call bound to a single generation, profile revision,
/// generation cancellation token, and approval-time remote file metadata baseline.
/// </summary>
internal sealed record SshPreparedOperation(
    long GenerationId,
    long ProfileRevision,
    CancellationToken GenerationToken,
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
    int EffectiveTimeoutMs,
    string? RemotePath,
    int? Offset,
    int? Limit,
    int? MaxEntries,
    string? Content,
    string? OldString,
    string? NewString,
    short? TargetOriginalUnixMode = null,
    long? TargetOriginalSize = null,
    DateTime? TargetOriginalMtimeUtc = null,
    string? LocalPath = null,
    string? LocalOriginalSha256Hex = null,
    long? LocalOriginalSize = null,
    DateTime? LocalOriginalMtimeUtc = null,
    bool OverwriteRequested = false,
    bool IsWorkspaceInstructionTarget = false,
    string? StagedUploadTempPath = null);

/// <summary>Single-use execution lease issued by <see cref="SshAuthorizationGate"/> and consumed once by <see cref="SshTools"/>.</summary>
internal sealed record SshApprovedOperationLease(
    long LeaseId,
    long SlotId,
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
    string? ErrorDiagnostic = null,
    long? BytesTransferred = null,
    SshWriteIntent? WriteIntent = null,
    bool CommitOutcomeUnknown = false);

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
/// and <see cref="StreamingUpdateKind.ToolCallCompleted"/>; each slot allows at most one lease
/// issuance and one consumption, and overlapping calls permanently close the channel fail-closed.
/// </summary>
internal sealed class SshTurnChannel
{
    public const int DefaultTurnOutputBudgetBytes = 512 * 1024;
    public const long DefaultTurnTransferBudgetBytes = 150L * 1024 * 1024;

    private readonly object _slotLock = new();
    private readonly int _maxTurnOutputBytes;
    private readonly long _maxTurnTransferBytes;
    private long _nextLeaseId;
    private long _nextSlotId;
    private int _remainingOutputBytes;
    private long _remainingTransferBytes;
    private int _enumerated;

    private long _activeSlotId;
    private string? _activeCallId;
    private string? _activeToolName;
    private bool _issuedForSlot;
    private SshApprovedOperationLease? _lease;
    private bool _closedFaulted;
    private SshAuthorizationOutcome _authOutcome;
    private string? _authReason;
    private SshRenderFacts? _pendingFacts;

    public SshTurnChannel(
        string? turnId = null,
        string? sessionId = null,
        int maxTurnOutputBytes = DefaultTurnOutputBudgetBytes,
        long maxTurnTransferBytes = DefaultTurnTransferBudgetBytes)
    {
        TurnId = string.IsNullOrWhiteSpace(turnId) ? Guid.NewGuid().ToString("N") : turnId;
        SessionId = sessionId;
        _maxTurnOutputBytes = Math.Max(0, maxTurnOutputBytes);
        _remainingOutputBytes = _maxTurnOutputBytes;
        _maxTurnTransferBytes = Math.Max(0L, maxTurnTransferBytes);
        _remainingTransferBytes = _maxTurnTransferBytes;
    }

    public string TurnId { get; }
    public string? SessionId { get; }

    public bool HasActiveSlot
    {
        get
        {
            lock (_slotLock)
                return _activeSlotId != 0 || _lease is not null;
        }
    }

    public bool TryMarkEnumerated() => Interlocked.CompareExchange(ref _enumerated, 1, 0) == 0;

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

    public void RefundUnusedOutputBytes(int unusedBytes)
    {
        if (unusedBytes <= 0)
            return;
        while (true)
        {
            var current = Volatile.Read(ref _remainingOutputBytes);
            var next = Math.Min(_maxTurnOutputBytes, current + unusedBytes);
            if (Interlocked.CompareExchange(ref _remainingOutputBytes, next, current) == current)
                return;
        }
    }

    /// <summary>
    /// Atomically reserves <paramref name="requestedBytes"/> BEFORE issuing a streaming payload chunk
    /// read/write so the cumulative 150 MiB per-turn transfer ceiling can never be exceeded.
    /// </summary>
    public bool TryReserveTransferBytes(long requestedBytes)
    {
        if (requestedBytes <= 0)
            return true;

        while (true)
        {
            var current = Volatile.Read(ref _remainingTransferBytes);
            if (current < requestedBytes)
                return false;
            if (Interlocked.CompareExchange(ref _remainingTransferBytes, current - requestedBytes, current) == current)
                return true;
        }
    }

    public void RefundUnusedTransferBytes(long unusedBytes)
    {
        if (unusedBytes <= 0)
            return;

        while (true)
        {
            var current = Volatile.Read(ref _remainingTransferBytes);
            var next = Math.Min(_maxTurnTransferBytes, current + unusedBytes);
            if (Interlocked.CompareExchange(ref _remainingTransferBytes, next, current) == current)
                return;
        }
    }

    public void BeginToolCall(ToolCallUpdate? detail)
    {
        lock (_slotLock)
        {
            if (_closedFaulted)
                return;

            if (_activeSlotId != 0)
            {
                // Permanently fault/close channel on overlapping tool calls.
                _lease = null;
                _closedFaulted = true;
                _pendingFacts = null;
                return;
            }

            _activeSlotId = ++_nextSlotId;
            _activeCallId = !string.IsNullOrEmpty(detail?.CallId)
                ? detail.CallId
                : $"__ssh_call_{_activeSlotId}";
            _activeToolName = detail?.Name;
            _issuedForSlot = false;
            _lease = null;
            _authOutcome = SshAuthorizationOutcome.None;
            _authReason = null;
            _pendingFacts = null;
        }
    }

    /// <summary>Captures the active slot ID before any async work during authorization.</summary>
    public bool TryCaptureActiveSlot(string expectedToolName, out long slotId)
    {
        lock (_slotLock)
        {
            if (_closedFaulted || _activeSlotId == 0 || _issuedForSlot ||
                !string.Equals(_activeToolName, expectedToolName, StringComparison.Ordinal))
            {
                slotId = 0;
                return false;
            }

            slotId = _activeSlotId;
            return true;
        }
    }

    public bool TryIssueLease(
        long expectedSlotId,
        string toolName,
        SshPreparedOperation operation,
        out SshApprovedOperationLease? lease)
    {
        lock (_slotLock)
        {
            if (_closedFaulted || _activeSlotId == 0 || _activeSlotId != expectedSlotId || _issuedForSlot ||
                !string.Equals(_activeToolName, toolName, StringComparison.Ordinal))
            {
                lease = null;
                return false;
            }

            _issuedForSlot = true;
            lease = new SshApprovedOperationLease(
                Interlocked.Increment(ref _nextLeaseId),
                expectedSlotId,
                TurnId,
                SessionId,
                operation);
            _lease = lease;
            _authOutcome = SshAuthorizationOutcome.Allowed;
            _authReason = null;
            return true;
        }
    }

    public void RecordDenial(long expectedSlotId, string toolName, SshAuthorizationOutcome outcome, string? reason)
    {
        lock (_slotLock)
        {
            if (_activeSlotId == 0 || _activeSlotId != expectedSlotId ||
                !string.Equals(_activeToolName, toolName, StringComparison.Ordinal))
            {
                return;
            }

            _lease = null;
            _issuedForSlot = true;
            _authOutcome = outcome;
            _authReason = reason;
        }
    }

    /// <summary>
    /// Atomically consumes the single-use lease and runs <paramref name="admitCheck"/> under the
    /// slot lock against live stop-all, generation, and profile revision state.
    /// </summary>
    public bool TryConsumeLease(
        string expectedToolName,
        Func<SshApprovedOperationLease, (bool Allowed, string? Reason)> admitCheck,
        out SshApprovedOperationLease? lease,
        out string refusalReason)
    {
        ArgumentNullException.ThrowIfNull(admitCheck);

        lock (_slotLock)
        {
            var candidate = _lease;
            _lease = null;

            if (_closedFaulted || _activeSlotId == 0 || !string.Equals(_activeToolName, expectedToolName, StringComparison.Ordinal))
            {
                lease = null;
                refusalReason = "Missing or overlapping SSH serial invocation slot.";
                return false;
            }

            if (candidate is null || candidate.SlotId != _activeSlotId)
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
                _authOutcome = SshAuthorizationOutcome.Denied;
                _authReason = refusalReason;
                return false;
            }

            lease = candidate;
            refusalReason = string.Empty;
            return true;
        }
    }

    public void PublishFacts(SshRenderFacts facts)
    {
        lock (_slotLock)
        {
            if (_activeSlotId != 0 && !_closedFaulted)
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
            if (_activeSlotId == 0)
                return;

            // If an explicit CallId is present and does not match our active slot, do not corrupt or attach facts.
            if (detail is not null && !string.IsNullOrEmpty(detail.CallId) &&
                !string.Equals(detail.CallId, _activeCallId, StringComparison.Ordinal))
            {
                return;
            }

            _lease = null;
            factsToAttach = _pendingFacts;
            authOutcome = _authOutcome;
            authReason = _authReason;

            _activeSlotId = 0;
            _activeCallId = null;
            _activeToolName = null;
            _issuedForSlot = false;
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

    public void FaultAndClose()
    {
        lock (_slotLock)
        {
            _closedFaulted = true;
            _lease = null;
            _activeSlotId = 0;
            _activeCallId = null;
            _activeToolName = null;
            _issuedForSlot = false;
            _pendingFacts = null;
            _authOutcome = SshAuthorizationOutcome.None;
            _authReason = null;
        }
    }

    public void Reset()
    {
        lock (_slotLock)
        {
            _lease = null;
            _activeSlotId = 0;
            _activeCallId = null;
            _activeToolName = null;
            _issuedForSlot = false;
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
/// closes the serial invocation slot on <c>ToolCallStarted</c>/<c>ToolCallCompleted</c>, enforces
/// one enumeration per channel, and permanently closes the channel on stream faults or disposal.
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
            if (!channel.TryMarkEnumerated())
                throw new InvalidOperationException("SshTurnStream channel may only be enumerated once per turn.");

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
            catch
            {
                channel.FaultAndClose();
                throw;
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
                channel.FaultAndClose();
                await inner.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                linkedCts?.Dispose();
            }
        }
    }
}
