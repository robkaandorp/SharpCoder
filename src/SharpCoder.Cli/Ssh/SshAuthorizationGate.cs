using System.Globalization;
using System.Text;
using SharpCoder;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Single SSH-aware <c>AgentOptions.AuthorizeTool</c> gate installed once before any
/// <see cref="CodingAgent"/> is created. Non-SSH tools pass straight through to
/// <see cref="ToolAuthorizationPolicy"/> while sharing one synchronized <c>_denyAll</c> stop-all
/// state; SSH tools are bound to an immutable <see cref=\"SshPreparedOperation\"/>, a live generation
/// and profile revision, lossless exact previews, and a single-use serial lease.
/// </summary>
internal sealed class SshAuthorizationGate
{
    public const int MaxExecPreviewChars = 16_384;
    public const int MaxExecPreviewLines = 200;
    public const int MaxWriteContentBytes = 1_048_576;
    public const int MaxRemotePathChars = 4_096;

    private static readonly IReadOnlySet<char> ConfirmKeys = new HashSet<char>(['y', 'n', 's']);
    private static readonly IReadOnlySet<char> FullKeys = new HashSet<char>(['y', 'a', 'n', 's']);

    private readonly ToolAuthorizationPolicy _localPolicy;
    private readonly SshConnectionManager _sshManager;
    private readonly IAnsiConsole _console;
    private readonly ISshAuthPrompter _prompter;
    private readonly bool _allowUnattendedSsh;
    private readonly Func<string?>? _activeSessionIdProvider;
    private readonly string? _workDirectory;
    private readonly Func<bool> _isContainerSandboxActive;
    private readonly Func<SshSensitivePathsContext?>? _sensitivePathsProvider;
    private readonly object _grantLock = new();

    private long _grantEpoch;
    private (long GenerationId, string? SessionId, long Epoch)? _sshFullBlanketGrant;

    public SshAuthorizationGate(
        ToolAuthorizationPolicy localPolicy,
        SshConnectionManager sshManager,
        IAnsiConsole console,
        ISshAuthPrompter prompter,
        bool allowUnattendedSsh,
        Func<string?>? activeSessionIdProvider = null,
        string? workDirectory = null,
        Func<bool>? isContainerSandboxActive = null,
        Func<SshSensitivePathsContext?>? sensitivePathsProvider = null)
    {
        _localPolicy = localPolicy ?? throw new ArgumentNullException(nameof(localPolicy));
        _sshManager = sshManager ?? throw new ArgumentNullException(nameof(sshManager));
        _console = console ?? throw new ArgumentNullException(nameof(console));
        _prompter = prompter ?? throw new ArgumentNullException(nameof(prompter));
        _allowUnattendedSsh = allowUnattendedSsh;
        _activeSessionIdProvider = activeSessionIdProvider;
        _workDirectory = workDirectory;
        _isContainerSandboxActive = isContainerSandboxActive ?? (() => false);
        _sensitivePathsProvider = sensitivePathsProvider;
    }

    public bool IsDenyAll => _localPolicy.IsDenyAll;

    /// <summary>
    /// Atomically clears any connection+session-scoped SSH blanket approval and advances the grant
    /// epoch so an in-flight prompt answer cannot reinstate a stale grant across a session switch
    /// or reconnect.
    /// </summary>
    public void ClearBlanketGrant()
    {
        lock (_grantLock)
        {
            _grantEpoch++;
            _sshFullBlanketGrant = null;
        }
    }

    public Task<ToolAuthorizationDecision> AuthorizeAsync(ToolAuthorizationContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!SshTools.IsSshToolName(context.ToolName))
            return _localPolicy.AuthorizeAsync(context, ct);

        return AuthorizeSshInternalAsync(context.ToolName, context.Arguments, context.SubAgentId, ct);
    }

    internal Task<ToolAuthorizationDecision> AuthorizeSshAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        string? subAgentId,
        CancellationToken ct) =>
        AuthorizeSshInternalAsync(toolName, arguments, subAgentId, ct);

    private async Task<ToolAuthorizationDecision> AuthorizeSshInternalAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        string? subAgentId,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 1. Sub-agents are unconditionally denied ANY non-null SubAgentId WITHOUT touching the parent slot!
        if (subAgentId is not null)
            return ToolAuthorizationDecision.Deny("SSH tools are not permitted for sub-agents.");

        var channel = SshTurnContext.Active;
        if (channel is null || !channel.TryCaptureActiveSlot(toolName, out var slotId))
            return ToolAuthorizationDecision.Deny("SSH tools require an active serial CLI turn slot.");

        ToolAuthorizationDecision DenyWithSlot(SshAuthorizationOutcome outcome, string reason)
        {
            channel.RecordDenial(slotId, toolName, outcome, reason);
            return ToolAuthorizationDecision.Deny(reason);
        }

        if (!SshTools.IsSshToolName(toolName))
            return DenyWithSlot(SshAuthorizationOutcome.Faulted, "Unknown SSH tool.");

        // 2. Fail fast on global stop-all BEFORE performing any remote LStat preparation!
        if (_localPolicy.IsDenyAll)
            return DenyWithSlot(SshAuthorizationOutcome.Denied, ToolAuthorizationPolicy.NoFurtherCallsReason);

        // 3. Snapshot manager state ONCE and check eligibility before remote preparation.
        var snapshot = _sshManager.Snapshot;
        if (snapshot.State != SshConnectionState.Connected || snapshot.Generation is not { } gen ||
            gen.IsRevoked || !gen.Session.IsConnected)
        {
            return DenyWithSlot(SshAuthorizationOutcome.Denied, "No active live SSH connection.");
        }

        if (!SshTools.IsToolPermittedForState(
                toolName,
                snapshot.EffectiveMode,
                gen.Session.SftpAvailable,
                snapshot.RemoteOnlyProfile,
                _isContainerSandboxActive(),
                snapshot.GlobalReadOnly))
        {
            return DenyWithSlot(
                SshAuthorizationOutcome.Denied,
                $"Tool '{toolName}' is not permitted in the active SSH/sandbox profile (mode={snapshot.EffectiveMode}, SFTP={gen.Session.SftpAvailable}).");
        }

        var buildResult = await PrepareOperationAsync(
            toolName, arguments, snapshot, gen, _workDirectory, _sensitivePathsProvider?.Invoke(), ct).ConfigureAwait(false);
        if (buildResult.Error is not null || buildResult.Operation is null)
            return DenyWithSlot(SshAuthorizationOutcome.Denied, buildResult.Error ?? "SSH operation validation failed.");
        var operation = buildResult.Operation;

        // 4. Evaluate under the synchronized policy gate shared with local and Host Git tools.
        return await _localPolicy.ExecuteUnderGateAsync(async () =>
        {
            if (_localPolicy.IsDenyAll)
                return DenyWithSlot(SshAuthorizationOutcome.Denied, ToolAuthorizationPolicy.NoFurtherCallsReason);

            var grantSessionId = channel.SessionId ?? _activeSessionIdProvider?.Invoke();
            var epochBeforePrompt = ReadGrantEpoch();
            var pendingGrantRequested = false;

            if (operation.SideEffect == SshOperationSideEffect.ReadOnly)
            {
                return IssueLeaseOrDeny(channel, slotId, snapshot, gen, operation, grantSessionId, epochBeforePrompt, commitBlanketGrant: false);
            }

            if (operation.SideEffect == SshOperationSideEffect.LocalDownload)
            {
                // Local downloads separate remote read (already permitted in ReadOnly/Confirm/Full) from local write:
                // - Actual local overwrites OR workspace-instruction targets ALWAYS require one-time interactive 'y'.
                // - CreateNew never inherits remote SSH full blanket grants; non-Confirm allows explicit CLI -y only.
                var requiresMandatoryInteractive =
                    operation.WriteIntent == SshWriteIntent.OverwriteExisting ||
                    operation.IsWorkspaceInstructionTarget ||
                    operation.EffectiveMode == SshAccessMode.Confirm ||
                    !_allowUnattendedSsh;

                if (requiresMandatoryInteractive)
                {
                    if (!_prompter.CanPrompt)
                    {
                        var reason = operation.WriteIntent == SshWriteIntent.OverwriteExisting
                            ? "SSH download overwrite requires an interactive terminal for one-time confirmation (never bypassed by -y)."
                            : operation.IsWorkspaceInstructionTarget
                                ? "SSH download to workspace instruction files requires an interactive terminal for one-time confirmation."
                                : $"SSH '{operation.ToolName}' in {operation.EffectiveMode.ToString().ToLowerInvariant()} mode requires an interactive terminal or explicit CLI '-y'.";
                        return DenyWithSlot(SshAuthorizationOutcome.Denied, reason);
                    }

                    IReadOnlyList<string> previewLines;
                    try
                    {
                        previewLines = BuildMandatoryPreviewLines(operation);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        return DenyWithSlot(
                            SshAuthorizationOutcome.Faulted,
                            $"SSH preview failed; refusing fail-closed: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}");
                    }

                    var answer = await PromptSshApprovalAsync(operation, previewLines, allowBlanketGrant: false, ct)
                        .ConfigureAwait(false);
                    if (answer == ToolConfirmationAnswer.Never)
                        return DenyWithSlot(SshAuthorizationOutcome.Denied, ToolAuthorizationPolicy.NoFurtherCallsReason);
                    if (answer != ToolConfirmationAnswer.Yes)
                    {
                        return DenyWithSlot(
                            SshAuthorizationOutcome.Denied,
                            "The user declined this SSH download. Ask what to do instead.");
                    }
                }

                return IssueLeaseOrDeny(channel, slotId, snapshot, gen, operation, grantSessionId, epochBeforePrompt, commitBlanketGrant: false);
            }

            if (operation.EffectiveMode == SshAccessMode.ReadOnly)
            {
                return DenyWithSlot(
                    SshAuthorizationOutcome.Denied,
                    $"Tool '{operation.ToolName}' is disabled in SSH read-only mode.");
            }

            if (operation.EffectiveMode == SshAccessMode.Confirm)
            {
                if (!_prompter.CanPrompt)
                {
                    return DenyWithSlot(
                        SshAuthorizationOutcome.Denied,
                        $"SSH '{operation.ToolName}' in confirm mode requires an interactive terminal.");
                }

                IReadOnlyList<string> previewLines;
                try
                {
                    previewLines = BuildMandatoryPreviewLines(operation);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return DenyWithSlot(
                        SshAuthorizationOutcome.Faulted,
                        $"SSH preview failed; refusing fail-closed: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}");
                }

                var answer = await PromptSshApprovalAsync(operation, previewLines, allowBlanketGrant: false, ct)
                    .ConfigureAwait(false);
                if (answer == ToolConfirmationAnswer.Never)
                    return DenyWithSlot(SshAuthorizationOutcome.Denied, ToolAuthorizationPolicy.NoFurtherCallsReason);
                if (answer != ToolConfirmationAnswer.Yes)
                {
                    return DenyWithSlot(
                        SshAuthorizationOutcome.Denied,
                        "The user declined this SSH tool call. Ask what to do instead.");
                }
            }
            else // SshAccessMode.Full
            {
                if (!_prompter.CanPrompt)
                {
                    // Unattended non-interactive remote execution/mutation requires explicit CLI -y / --confirm-tools never
                    // (derived strictly from CLI args, NOT YAML never and NOT redirected Auto!).
                    if (!_allowUnattendedSsh)
                    {
                        return DenyWithSlot(
                            SshAuthorizationOutcome.Denied,
                            $"Unattended SSH '{operation.ToolName}' in non-interactive mode requires explicit CLI '-y' or '--confirm-tools never'.");
                    }
                }
                else if (!_allowUnattendedSsh &&
                         !HasBlanketGrant(gen.GenerationId, grantSessionId))
                {
                    IReadOnlyList<string> previewLines;
                    try
                    {
                        previewLines = BuildMandatoryPreviewLines(operation);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        return DenyWithSlot(
                            SshAuthorizationOutcome.Faulted,
                            $"SSH preview failed; refusing fail-closed: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}");
                    }

                    var answer = await PromptSshApprovalAsync(operation, previewLines, allowBlanketGrant: true, ct)
                        .ConfigureAwait(false);
                    if (answer == ToolConfirmationAnswer.Never)
                        return DenyWithSlot(SshAuthorizationOutcome.Denied, ToolAuthorizationPolicy.NoFurtherCallsReason);
                    if (answer == ToolConfirmationAnswer.Always)
                        pendingGrantRequested = true;
                    else if (answer != ToolConfirmationAnswer.Yes)
                    {
                        return DenyWithSlot(
                            SshAuthorizationOutcome.Denied,
                            "The user declined this SSH tool call. Ask what to do instead.");
                    }
                }
            }

            return IssueLeaseOrDeny(channel, slotId, snapshot, gen, operation, grantSessionId, epochBeforePrompt, pendingGrantRequested);
        }, ct).ConfigureAwait(false);
    }

    private ToolAuthorizationDecision IssueLeaseOrDeny(
        SshTurnChannel channel,
        long slotId,
        SshProfileSnapshot approvedSnapshot,
        SshConnectionGeneration approvedGen,
        SshPreparedOperation operation,
        string? grantSessionId,
        long epochBeforePrompt,
        bool commitBlanketGrant)
    {
        if (_localPolicy.IsDenyAll)
        {
            channel.RecordDenial(slotId, operation.ToolName, SshAuthorizationOutcome.Denied, ToolAuthorizationPolicy.NoFurtherCallsReason);
            return ToolAuthorizationDecision.Deny(ToolAuthorizationPolicy.NoFurtherCallsReason);
        }

        var latest = _sshManager.Snapshot;
        if (latest.State != SshConnectionState.Connected ||
            latest.Generation?.GenerationId != approvedGen.GenerationId ||
            latest.ProfileRevision != approvedSnapshot.ProfileRevision ||
            !_sshManager.IsGenerationLive(approvedGen.GenerationId))
        {
            const string changedReason = "SSH connection state changed during approval; please retry.";
            channel.RecordDenial(slotId, operation.ToolName, SshAuthorizationOutcome.Denied, changedReason);
            return ToolAuthorizationDecision.Deny(changedReason);
        }

        if (!channel.TryIssueLease(slotId, operation.ToolName, operation, out _))
        {
            const string slotReason = "Missing or overlapping SSH serial invocation slot.";
            channel.RecordDenial(slotId, operation.ToolName, SshAuthorizationOutcome.Faulted, slotReason);
            return ToolAuthorizationDecision.Deny(slotReason);
        }

        // Only commit a blanket grant AFTER final liveness + lease issuance succeed AND epoch hasn't advanced!
        if (commitBlanketGrant)
        {
            lock (_grantLock)
            {
                if (_grantEpoch == epochBeforePrompt)
                    _sshFullBlanketGrant = (approvedGen.GenerationId, grantSessionId, epochBeforePrompt);
            }
        }

        return ToolAuthorizationDecision.Allow;
    }

    private long ReadGrantEpoch()
    {
        lock (_grantLock)
            return _grantEpoch;
    }

    private bool HasBlanketGrant(long generationId, string? activeSessionId)
    {
        lock (_grantLock)
        {
            return _sshFullBlanketGrant is { } grant &&
                   grant.Epoch == _grantEpoch &&
                   grant.GenerationId == generationId &&
                   string.Equals(grant.SessionId, activeSessionId, StringComparison.Ordinal);
        }
    }

    private static async Task<(SshPreparedOperation? Operation, string? Error)> PrepareOperationAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> args,
        SshProfileSnapshot snapshot,
        SshConnectionGeneration gen,
        string? workDirectory,
        SshSensitivePathsContext? sensitiveContext,
        CancellationToken ct)
    {
        CancellationToken genToken;
        try
        {
            genToken = gen.GenerationCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return (null, "SSH connection generation has been revoked.");
        }

        switch (toolName)
        {
            case "ssh_exec":
            {
                if (!TryGetStrictString(args, "command", out var command) || string.IsNullOrEmpty(command))
                    return (null, "ssh_exec requires a non-empty string 'command'.");
                if (command.Contains('\0', StringComparison.Ordinal))
                    return (null, "ssh_exec command must not contain NUL bytes.");
                var lineCount = CountLines(command);
                if (command.Length > MaxExecPreviewChars || lineCount > MaxExecPreviewLines)
                {
                    return (null,
                        $"ssh_exec command ({command.Length} chars, {lineCount} lines) exceeds the {MaxExecPreviewChars} char / {MaxExecPreviewLines} line approval limit — split the command or write a script via ssh_write_file.");
                }

                if (!TryGetStrictNullableInt(args, "timeout_ms", out var timeoutMs))
                    return (null, "timeout_ms must be an integer.");
                if (timeoutMs is <= 0)
                    return (null, "timeout_ms must be greater than zero.");

                // Normalize effective timeout ONCE so preview and execution match 100%!
                var effectiveTimeoutMs = timeoutMs ?? SshTools.DefaultExecTimeoutMs;
                if (effectiveTimeoutMs < SshTools.MinExecTimeoutMs)
                    effectiveTimeoutMs = SshTools.MinExecTimeoutMs;
                if (effectiveTimeoutMs > SshTools.MaxExecTimeoutMs)
                    effectiveTimeoutMs = SshTools.MaxExecTimeoutMs;

                return (new SshPreparedOperation(
                    gen.GenerationId, snapshot.ProfileRevision, genToken, gen.Session, gen.DisplayTarget,
                    snapshot.RemoteWorkDirectory, snapshot.ShellProfile, snapshot.EffectiveMode,
                    gen.Session.SftpAvailable, gen.Session.SftpSupportsPosixRename,
                    toolName, SshOperationSideEffect.RemoteExec, SshWriteIntent.None,
                    command, effectiveTimeoutMs, null, null, null, null, null, null, null), null);
            }

            case "ssh_read_file":
            {
                if (!TryGetValidatedRemotePath(args, out var rawPath, out var pathError))
                    return (null, pathError);
                var resolved = SshTools.ResolveRemotePath(snapshot.RemoteWorkDirectory, rawPath!);
                if (resolved.Length > MaxRemotePathChars)
                    return (null, $"Resolved remote path exceeds {MaxRemotePathChars} chars.");
                if (!TryGetStrictNullableInt(args, "offset", out var offset) ||
                    !TryGetStrictNullableInt(args, "limit", out var limit))
                    return (null, "offset and limit must be integers.");

                return (new SshPreparedOperation(
                    gen.GenerationId, snapshot.ProfileRevision, genToken, gen.Session, gen.DisplayTarget,
                    snapshot.RemoteWorkDirectory, snapshot.ShellProfile, snapshot.EffectiveMode,
                    gen.Session.SftpAvailable, gen.Session.SftpSupportsPosixRename,
                    toolName, SshOperationSideEffect.ReadOnly, SshWriteIntent.None,
                    null, 0, resolved, offset, limit, null, null, null, null), null);
            }

            case "ssh_list_dir":
            {
                string rawPath = ".";
                if (args.TryGetValue("path", out var pathObj) && pathObj is not null)
                {
                    if (!TryGetStrictString(args, "path", out var p) || p is null)
                        return (null, "path must be a string.");
                    if (!string.IsNullOrWhiteSpace(p))
                        rawPath = p;
                }
                if (rawPath.Contains('\0', StringComparison.Ordinal) || TerminalSanitizer.ContainsControlOrBidi(rawPath))
                    return (null, "Remote path contains disallowed control characters.");
                var resolved = SshTools.ResolveRemotePath(snapshot.RemoteWorkDirectory, rawPath);
                if (resolved.Length > MaxRemotePathChars)
                    return (null, $"Resolved remote path exceeds {MaxRemotePathChars} chars.");
                if (!TryGetStrictNullableInt(args, "max_entries", out var maxEntries))
                    return (null, "max_entries must be an integer.");

                return (new SshPreparedOperation(
                    gen.GenerationId, snapshot.ProfileRevision, genToken, gen.Session, gen.DisplayTarget,
                    snapshot.RemoteWorkDirectory, snapshot.ShellProfile, snapshot.EffectiveMode,
                    gen.Session.SftpAvailable, gen.Session.SftpSupportsPosixRename,
                    toolName, SshOperationSideEffect.ReadOnly, SshWriteIntent.None,
                    null, 0, resolved, null, null, maxEntries, null, null, null), null);
            }

            case "ssh_write_file":
            {
                if (!TryGetValidatedRemotePath(args, out var rawPath, out var pathError))
                    return (null, pathError);
                if (!TryGetStrictString(args, "content", out var content) || content is null)
                    return (null, "ssh_write_file requires string 'content'.");
                if (content.Contains('\0', StringComparison.Ordinal))
                    return (null, "ssh_write_file content must not contain NUL bytes.");
                if (Encoding.UTF8.GetByteCount(content) > MaxWriteContentBytes)
                    return (null, $"ssh_write_file content exceeds {MaxWriteContentBytes} byte limit.");

                var resolved = SshTools.ResolveRemotePath(snapshot.RemoteWorkDirectory, rawPath!);
                if (resolved.Length > MaxRemotePathChars)
                    return (null, $"Resolved remote path exceeds {MaxRemotePathChars} chars.");

                SshDirectoryEntry? existing;
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, genToken);
                    existing = await gen.Session.TrySftpLStatAsync(resolved, TimeSpan.FromSeconds(5), linked.Token)
                        .ConfigureAwait(false);
                }
                catch (SshOperationException ex)
                {
                    return (null, $"Unable to inspect remote target: {ex.Message}");
                }

                if (existing is not null)
                {
                    if (existing.IsDirectory || existing.IsSymbolicLink)
                        return (null, "Refusing to write to remote directory or symlink.");
                    if (!gen.Session.SftpSupportsPosixRename)
                    {
                        return (null,
                            "Remote SFTP server does not advertise atomic overwrite (posix-rename@openssh.com); refusing destructive overwrite.");
                    }
                }

                var intent = existing is null ? SshWriteIntent.CreateNew : SshWriteIntent.OverwriteExisting;
                return (new SshPreparedOperation(
                    gen.GenerationId, snapshot.ProfileRevision, genToken, gen.Session, gen.DisplayTarget,
                    snapshot.RemoteWorkDirectory, snapshot.ShellProfile, snapshot.EffectiveMode,
                    gen.Session.SftpAvailable, gen.Session.SftpSupportsPosixRename,
                    toolName, SshOperationSideEffect.RemoteWrite, intent,
                    null, 0, resolved, null, null, null, content, null, null,
                    TargetOriginalUnixMode: existing?.RawUnixMode,
                    TargetOriginalSize: existing?.Size,
                    TargetOriginalMtimeUtc: existing?.LastWriteTimeUtc), null);
            }

            case "ssh_edit_file":
            {
                if (!TryGetValidatedRemotePath(args, out var rawPath, out var pathError))
                    return (null, pathError);
                if (!TryGetStrictString(args, "oldString", out var oldString) || string.IsNullOrEmpty(oldString))
                    return (null, "ssh_edit_file requires a non-empty string 'oldString'.");
                if (!TryGetStrictString(args, "newString", out var newString) || newString is null)
                    return (null, "ssh_edit_file requires string 'newString'.");
                if (oldString.Contains('\0', StringComparison.Ordinal) || newString.Contains('\0', StringComparison.Ordinal))
                    return (null, "ssh_edit_file strings must not contain NUL bytes.");
                if (ContainsLoneCr(newString))
                    return (null, "ssh_edit_file newString must not contain lone CR characters.");
                if (Encoding.UTF8.GetByteCount(oldString) > MaxWriteContentBytes ||
                    Encoding.UTF8.GetByteCount(newString) > MaxWriteContentBytes)
                    return (null, $"ssh_edit_file strings exceed {MaxWriteContentBytes} byte limit.");

                var resolved = SshTools.ResolveRemotePath(snapshot.RemoteWorkDirectory, rawPath!);
                if (resolved.Length > MaxRemotePathChars)
                    return (null, $"Resolved remote path exceeds {MaxRemotePathChars} chars.");

                SshDirectoryEntry? existing;
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, genToken);
                    existing = await gen.Session.TrySftpLStatAsync(resolved, TimeSpan.FromSeconds(5), linked.Token)
                        .ConfigureAwait(false);
                }
                catch (SshOperationException ex)
                {
                    return (null, $"Unable to inspect remote target: {ex.Message}");
                }

                if (existing is null)
                    return (null, "Remote file not found.");
                if (existing.IsDirectory || existing.IsSymbolicLink)
                    return (null, "Refusing to edit remote directory or symlink.");
                if (!gen.Session.SftpSupportsPosixRename)
                {
                    return (null,
                        "Remote SFTP server does not advertise atomic overwrite (posix-rename@openssh.com); refusing destructive overwrite.");
                }

                return (new SshPreparedOperation(
                    gen.GenerationId, snapshot.ProfileRevision, genToken, gen.Session, gen.DisplayTarget,
                    snapshot.RemoteWorkDirectory, snapshot.ShellProfile, snapshot.EffectiveMode,
                    gen.Session.SftpAvailable, gen.Session.SftpSupportsPosixRename,
                    toolName, SshOperationSideEffect.RemoteWrite, SshWriteIntent.OverwriteExisting,
                    null, 0, resolved, null, null, null, null, oldString, newString,
                    TargetOriginalUnixMode: existing.RawUnixMode,
                    TargetOriginalSize: existing.Size,
                    TargetOriginalMtimeUtc: existing.LastWriteTimeUtc), null);
            }

            case "ssh_upload":
            {
                if (string.IsNullOrWhiteSpace(workDirectory))
                    return (null, "Working directory is required for ssh_upload.");
                if (!TryGetStrictString(args, "localPath", out var rawLocalPath) || string.IsNullOrWhiteSpace(rawLocalPath))
                    return (null, "ssh_upload requires a non-empty string 'localPath'.");
                if (!TryGetValidatedRemotePath(args, out var rawRemotePath, out var remotePathErr, "remotePath"))
                    return (null, remotePathErr);

                if (!SshLocalTransferPolicy.TryValidateLocalPath(
                        workDirectory, rawLocalPath, sensitiveContext, out var localFull, out var localRelPosix, out var localErr))
                {
                    return (null, localErr ?? "Invalid localPath.");
                }

                var (localDigest, isMissing, inspectErr) = await SshLocalTransferPolicy
                    .InspectRegularFileAsync(localFull, SshLocalTransferPolicy.MaxTransferBytes, ct)
                    .ConfigureAwait(false);
                if (isMissing)
                    return (null, $"Local file not found: '{localRelPosix}'.");
                if (localDigest is null)
                    return (null, inspectErr ?? "Unable to inspect local file for upload.");

                var resolvedRemote = SshTools.ResolveRemotePath(snapshot.RemoteWorkDirectory, rawRemotePath!);
                if (resolvedRemote.Length > MaxRemotePathChars)
                    return (null, $"Resolved remote path exceeds {MaxRemotePathChars} chars.");

                var (remoteDir, _) = SplitRemoteDirAndName(resolvedRemote);
                SshDirectoryEntry? existing;
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, genToken);
                    var parentStat = await gen.Session.SftpStatAsync(remoteDir, TimeSpan.FromSeconds(5), linked.Token)
                        .ConfigureAwait(false);
                    if (!parentStat.IsDirectory)
                        return (null, "Remote parent path is not a directory.");

                    existing = await gen.Session.TrySftpLStatAsync(resolvedRemote, TimeSpan.FromSeconds(5), linked.Token)
                        .ConfigureAwait(false);
                }
                catch (SshOperationException ex)
                {
                    return (null, $"Unable to inspect remote upload target: {ex.Message}");
                }

                if (existing is not null)
                {
                    if (existing.IsDirectory || existing.IsSymbolicLink || !existing.IsRegularFile)
                        return (null, "Refusing to upload over a remote directory, symlink, or special file.");
                    if (!gen.Session.SftpSupportsPosixRename)
                    {
                        return (null,
                            "Remote SFTP server does not advertise atomic overwrite (posix-rename@openssh.com); refusing destructive overwrite.");
                    }
                }

                var intent = existing is null ? SshWriteIntent.CreateNew : SshWriteIntent.OverwriteExisting;
                return (new SshPreparedOperation(
                    gen.GenerationId, snapshot.ProfileRevision, genToken, gen.Session, gen.DisplayTarget,
                    snapshot.RemoteWorkDirectory, snapshot.ShellProfile, snapshot.EffectiveMode,
                    gen.Session.SftpAvailable, gen.Session.SftpSupportsPosixRename,
                    toolName, SshOperationSideEffect.RemoteUpload, intent,
                    null, 0, resolvedRemote, null, null, null, null, null, null,
                    TargetOriginalUnixMode: existing?.RawUnixMode,
                    TargetOriginalSize: existing?.Size,
                    TargetOriginalMtimeUtc: existing?.LastWriteTimeUtc,
                    LocalPath: localFull,
                    LocalOriginalSha256Hex: localDigest.Sha256Hex,
                    LocalOriginalSize: localDigest.Length), null);
            }

            case "ssh_download":
            {
                if (string.IsNullOrWhiteSpace(workDirectory))
                    return (null, "Working directory is required for ssh_download.");
                if (!TryGetValidatedRemotePath(args, out var rawRemotePath, out var remotePathErr, "remotePath"))
                    return (null, remotePathErr);
                if (!TryGetStrictString(args, "localPath", out var rawLocalPath) || string.IsNullOrWhiteSpace(rawLocalPath))
                    return (null, "ssh_download requires a non-empty string 'localPath'.");
                if (!TryGetStrictBool(args, "overwrite", out var overwrite))
                    return (null, "overwrite must be a boolean.");

                if (!SshLocalTransferPolicy.TryValidateLocalPath(
                        workDirectory, rawLocalPath, sensitiveContext, out var localFull, out var localRelPosix, out var localErr))
                {
                    return (null, localErr ?? "Invalid localPath.");
                }

                var parentDir = Path.GetDirectoryName(localFull);
                if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
                    return (null, "Local destination parent directory does not exist.");

                SshWriteIntent intent;
                string? localSha256 = null;
                long? localSize = null;
                var (existingDigest, isMissing, inspectErr) = await SshLocalTransferPolicy
                    .InspectRegularFileAsync(localFull, 256L * 1024 * 1024, ct)
                    .ConfigureAwait(false);
                if (isMissing)
                {
                    intent = SshWriteIntent.CreateNew;
                }
                else
                {
                    if (existingDigest is null)
                        return (null, inspectErr ?? "Local destination exists and is not a safe regular file.");
                    if (!overwrite)
                        return (null, $"Local file '{localRelPosix}' already exists — pass overwrite=true to request confirmed replacement.");
                    intent = SshWriteIntent.OverwriteExisting;
                    localSha256 = existingDigest.Sha256Hex;
                    localSize = existingDigest.Length;
                }

                var resolvedRemote = SshTools.ResolveRemotePath(snapshot.RemoteWorkDirectory, rawRemotePath!);
                if (resolvedRemote.Length > MaxRemotePathChars)
                    return (null, $"Resolved remote path exceeds {MaxRemotePathChars} chars.");

                SshDirectoryEntry remoteStat;
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, genToken);
                    remoteStat = await gen.Session.SftpLStatAsync(resolvedRemote, TimeSpan.FromSeconds(5), linked.Token)
                        .ConfigureAwait(false);
                }
                catch (SshOperationException ex)
                {
                    return (null, $"Unable to inspect remote download source: {ex.Message}");
                }

                if (remoteStat.IsDirectory || remoteStat.IsSymbolicLink || !remoteStat.IsRegularFile)
                    return (null, "Refusing to download a remote directory, symlink, or special file.");
                if (remoteStat.Size > SshLocalTransferPolicy.MaxTransferBytes)
                    return (null, $"Remote file size ({remoteStat.Size:n0} bytes) exceeds the {SshLocalTransferPolicy.MaxTransferBytes:n0} byte transfer limit.");

                var isInstructionTarget = SshLocalTransferPolicy.IsWorkspaceInstructionPath(localRelPosix);
                return (new SshPreparedOperation(
                    gen.GenerationId, snapshot.ProfileRevision, genToken, gen.Session, gen.DisplayTarget,
                    snapshot.RemoteWorkDirectory, snapshot.ShellProfile, snapshot.EffectiveMode,
                    gen.Session.SftpAvailable, gen.Session.SftpSupportsPosixRename,
                    toolName, SshOperationSideEffect.LocalDownload, intent,
                    null, 0, resolvedRemote, null, null, null, null, null, null,
                    TargetOriginalUnixMode: remoteStat.RawUnixMode,
                    TargetOriginalSize: remoteStat.Size,
                    TargetOriginalMtimeUtc: remoteStat.LastWriteTimeUtc,
                    LocalPath: localFull,
                    LocalOriginalSha256Hex: localSha256,
                    LocalOriginalSize: localSize,
                    OverwriteRequested: overwrite,
                    IsWorkspaceInstructionTarget: isInstructionTarget), null);
            }

            default:
                return (null, $"Unsupported SSH tool '{toolName}'.");
        }
    }

    internal static IReadOnlyList<string> BuildMandatoryPreviewLines(SshPreparedOperation op)
    {
        // Show full unclipped target & destination (sanitized for controls without truncating!).
        var targetSafe = TerminalSanitizer.SanitizeForDisplay(op.TargetDisplay, preserveNewlines: false);
        var lines = new List<string>
        {
            $"  [dim]target:[/] [bold cyan]{Markup.Escape(targetSafe)}[/]",
            $"  [dim]ssh mode:[/] {Markup.Escape(op.EffectiveMode.ToString().ToLowerInvariant())}  [dim]shell:[/] {Markup.Escape(op.ShellProfile.ToString().ToLowerInvariant())}",
        };

        if (!string.IsNullOrWhiteSpace(op.RemoteWorkDirectory))
        {
            var wdSafe = TerminalSanitizer.RenderVisibleEscapes(op.RemoteWorkDirectory, out _);
            var wdScope = op.ToolName == "ssh_exec" && op.ShellProfile != SshShellProfile.Posix
                ? " (not applied to ssh_exec; shell=none)"
                : string.Empty;
            lines.Add($"  [dim]remote workdir:[/] {Markup.Escape(wdSafe)}{Markup.Escape(wdScope)}");
        }

        switch (op.ToolName)
        {
            case "ssh_exec":
            {
                if (string.IsNullOrEmpty(op.Command))
                    throw new InvalidOperationException("Missing ssh_exec command.");

                // Render command LOSSLESSLY via RenderVisibleEscapes + Markup.Escape — never pass through
                // ShellSyntaxHighlighter, which trims/collapses whitespace and could alter visual meaning!
                var visibleCmd = TerminalSanitizer.RenderVisibleEscapes(op.Command, out var hadControls);
                if (hadControls)
                    lines.Add("  [yellow]warning: command contains control/invisible characters (shown visibly; backslashes escaped as \\\\)[/]");

                lines.Add("  [dim]command (exact):[/]");
                foreach (var cmdLine in visibleCmd.Split('\n'))
                    lines.Add("  " + Markup.Escape(cmdLine));

                lines.Add($"  [dim]effective timeout:[/] {op.EffectiveTimeoutMs} ms");
                break;
            }

            case "ssh_write_file":
            {
                if (string.IsNullOrEmpty(op.RemotePath) || op.Content is null)
                    throw new InvalidOperationException("Missing ssh_write_file target or content.");

                var action = op.WriteIntent == SshWriteIntent.OverwriteExisting
                    ? "[yellow]OVERWRITE EXISTING FILE (atomic posix-rename)[/]"
                    : "[green]CREATE NEW FILE[/]";
                var pathVis = TerminalSanitizer.RenderVisibleEscapes(op.RemotePath, out _);
                lines.Add($"  [dim]remote path:[/] {Markup.Escape(pathVis)}");
                lines.Add($"  [dim]effect:[/] {action}");
                lines.Add($"  [dim]supplied bytes:[/] {Encoding.UTF8.GetByteCount(op.Content).ToString(CultureInfo.InvariantCulture)} (normalized to file BOM/line endings on write)");

                var preview = TerminalSanitizer.RenderVisibleEscapes(op.Content, out _);
                var previewLines = preview.Split('\n');
                lines.Add("  [dim]content preview:[/]");
                foreach (var l in previewLines.Take(20))
                    lines.Add("  " + Markup.Escape(l.Length > 200 ? l[..199] + "…" : l));
                if (previewLines.Length > 20)
                    lines.Add($"  [dim]… (+{previewLines.Length - 20} more lines)[/]");
                break;
            }

            case "ssh_edit_file":
            {
                if (string.IsNullOrEmpty(op.RemotePath) || op.OldString is null || op.NewString is null)
                    throw new InvalidOperationException("Missing ssh_edit_file arguments.");

                var pathVis = TerminalSanitizer.RenderVisibleEscapes(op.RemotePath, out _);
                lines.Add($"  [dim]remote path:[/] {Markup.Escape(pathVis)}");
                lines.Add("  [dim]effect:[/] [yellow]OVERWRITE EXISTING FILE VIA EDIT (atomic posix-rename)[/]");
                lines.Add($"  [dim]replace:[/] -{op.OldString.Length} chars / +{op.NewString.Length} chars");

                var oldVis = TerminalSanitizer.RenderVisibleEscapes(op.OldString, out _);
                var newVis = TerminalSanitizer.RenderVisibleEscapes(op.NewString, out _);
                lines.Add("  [dim]oldString:[/]");
                foreach (var l in oldVis.Split('\n').Take(10))
                    lines.Add("  [red]- " + Markup.Escape(l.Length > 180 ? l[..179] + "…" : l) + "[/]");
                lines.Add("  [dim]newString:[/]");
                foreach (var l in newVis.Split('\n').Take(10))
                    lines.Add("  [green]+ " + Markup.Escape(l.Length > 180 ? l[..179] + "…" : l) + "[/]");
                break;
            }

            case "ssh_upload":
            {
                if (string.IsNullOrEmpty(op.LocalPath) || string.IsNullOrEmpty(op.RemotePath))
                    throw new InvalidOperationException("Missing ssh_upload paths.");

                var localVis = TerminalSanitizer.RenderVisibleEscapes(op.LocalPath, out _);
                var remoteVis = TerminalSanitizer.RenderVisibleEscapes(op.RemotePath, out _);
                var effect = op.WriteIntent == SshWriteIntent.OverwriteExisting
                    ? $"[yellow]UPLOAD — OVERWRITE EXISTING REMOTE FILE ({op.TargetOriginalSize ?? 0:n0} bytes, atomic posix-rename)[/]"
                    : "[green]UPLOAD — CREATE NEW REMOTE FILE[/]";
                lines.Add($"  [dim]local source:[/] {Markup.Escape(localVis)} ({op.LocalOriginalSize ?? 0:n0} bytes)");
                lines.Add($"  [dim]remote path:[/] {Markup.Escape(remoteVis)}");
                lines.Add($"  [dim]effect:[/] {effect}");
                if (!string.IsNullOrEmpty(op.LocalOriginalSha256Hex))
                    lines.Add($"  [dim]sha256:[/] {Markup.Escape(op.LocalOriginalSha256Hex[..16])}…");
                break;
            }

            case "ssh_download":
            {
                if (string.IsNullOrEmpty(op.RemotePath) || string.IsNullOrEmpty(op.LocalPath))
                    throw new InvalidOperationException("Missing ssh_download paths.");

                var remoteVis = TerminalSanitizer.RenderVisibleEscapes(op.RemotePath, out _);
                var localVis = TerminalSanitizer.RenderVisibleEscapes(op.LocalPath, out _);
                var effect = op.WriteIntent == SshWriteIntent.OverwriteExisting
                    ? $"[yellow]DOWNLOAD — OVERWRITE EXISTING LOCAL FILE (local: {op.LocalOriginalSize ?? 0:n0} bytes → remote: {op.TargetOriginalSize ?? 0:n0} bytes)[/]"
                    : $"[green]DOWNLOAD — CREATE NEW LOCAL FILE ({op.TargetOriginalSize ?? 0:n0} bytes)[/]";
                lines.Add($"  [dim]remote source:[/] {Markup.Escape(remoteVis)} ({op.TargetOriginalSize ?? 0:n0} bytes)");
                lines.Add($"  [dim]local path:[/] {Markup.Escape(localVis)}");
                lines.Add($"  [dim]effect:[/] {effect}");
                if (op.IsWorkspaceInstructionTarget)
                    lines.Add("  [yellow]warning: target is a workspace instruction file (auto-loaded by SharpCoder on future turns)[/]");
                break;
            }
        }

        return lines;
    }

    private async Task<ToolConfirmationAnswer> PromptSshApprovalAsync(
        SshPreparedOperation op,
        IReadOnlyList<string> previewLines,
        bool allowBlanketGrant,
        CancellationToken ct)
    {
        var answer = ToolConfirmationAnswer.No;
        var allowed = allowBlanketGrant ? FullKeys : ConfirmKeys;

        await _prompter.PromptApprovalAsync(
            renderPreviewAndPrompt: () =>
            {
                SpectreWidgets.WriteBlankLine(_console);
                var friendly = ToolDisplayLabels.Plain(op.ToolName);
                var panel = new Panel(new Rows(previewLines.Select(l => new Markup(l))))
                {
                    Header = new PanelHeader(
                        $" \uD83D\uDD27 [yellow][[SSH]][/] [cyan]{Markup.Escape(friendly)}[/]  " +
                        $"[dim]tool authorization: {Markup.Escape(op.ToolName)}[/] ",
                        Justify.Left),
                    Border = BoxBorder.Rounded,
                    BorderStyle = new Style(Color.Yellow),
                    Padding = new Padding(1, 0),
                    Expand = true,
                };
                SpectreWidgets.WriteWidget(_console, panel);
                SpectreWidgets.WriteBlankLine(_console);

                var safeTarget = Markup.Escape(TerminalSanitizer.SanitizeForDisplay(op.TargetDisplay, preserveNewlines: false));
                var promptMarkup = op.SideEffect == SshOperationSideEffect.LocalDownload
                    ? $"[bold]Allow local file download from {safeTarget}?[/] [dim][[y]]es once  [[n]]o  [[s]]top-all  (default: no)[/] "
                    : allowBlanketGrant
                        ? $"[bold]Allow remote SSH action on {safeTarget}?[/] [dim][[y]]es  [[a]]lways (this SSH connection)  [[n]]o  [[s]]top-all  (default: no)[/] "
                        : $"[bold]Allow remote SSH action on {safeTarget}?[/] [dim][[y]]es once  [[n]]o  [[s]]top-all  (default: no)[/] " +
                          "\n[dim]mode: confirm — use /ssh mode full for connection-scoped approval[/]\n";
                SpectreWidgets.WriteMarkup(_console, promptMarkup);
            },
            allowed,
            'n',
            onAnswered: key =>
            {
                answer = key switch
                {
                    'y' => ToolConfirmationAnswer.Yes,
                    'a' when allowBlanketGrant => ToolConfirmationAnswer.Always,
                    's' => ToolConfirmationAnswer.Never,
                    _ => ToolConfirmationAnswer.No,
                };

                // Commit stop-all latch BEFORE best-effort UI output so an output failure cannot lose 's'!
                if (answer == ToolConfirmationAnswer.Never)
                    _localPolicy.SetDenyAllUnderLock();

                try
                {
                    SpectreWidgets.WriteMarkupLine(_console, answer switch
                    {
                        ToolConfirmationAnswer.Yes => "[green]allowed[/]",
                        ToolConfirmationAnswer.Always => "[green]allowed (this SSH connection)[/]",
                        ToolConfirmationAnswer.Never => "[red]denied (all further guarded calls)[/]",
                        _ => "[red]denied[/]",
                    });
                    SpectreWidgets.WriteBlankLine(_console);
                }
                catch
                {
                    // Never let terminal write failures drop a committed authorization decision.
                }
            },
            ct).ConfigureAwait(false);

        return answer;
    }

    private static bool TryGetValidatedRemotePath(
        IReadOnlyDictionary<string, object?> args,
        out string? path,
        out string? error,
        string key = "path")
    {
        path = null;
        error = null;
        if (!TryGetStrictString(args, key, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            error = "Remote path cannot be empty.";
            return false;
        }
        if (raw.Contains('\0', StringComparison.Ordinal) || TerminalSanitizer.ContainsControlOrBidi(raw))
        {
            error = "Remote path contains disallowed control or invisible characters.";
            return false;
        }
        // Preserve POSIX leading/trailing filename spaces (do not .Trim()!).
        path = raw;
        return true;
    }

    private static (string Dir, string Name) SplitRemoteDirAndName(string remotePath)
    {
        var idx = remotePath.LastIndexOf('/');
        if (idx < 0)
            return (".", remotePath);
        if (idx == 0)
            return ("/", remotePath[1..]);
        return (remotePath[..idx], remotePath[(idx + 1)..]);
    }

    private static bool TryGetStrictBool(IReadOnlyDictionary<string, object?> args, string key, out bool value)
    {
        value = false;
        if (!args.TryGetValue(key, out var obj) || obj is null)
            return true;
        switch (obj)
        {
            case bool b:
                value = b;
                return true;
            case System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Null:
                return true;
            case System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.True:
                value = true;
                return true;
            case System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.False:
                value = false;
                return true;
            default:
                return false;
        }
    }

    private static bool TryGetStrictString(IReadOnlyDictionary<string, object?> args, string key, out string? value)
    {
        value = null;
        if (!args.TryGetValue(key, out var obj) || obj is null)
            return false;
        if (obj is string s)
        {
            value = s;
            return true;
        }
        if (obj is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            value = je.GetString();
            return true;
        }
        return false;
    }

    private static bool TryGetStrictNullableInt(IReadOnlyDictionary<string, object?> args, string key, out int? value)
    {
        value = null;
        if (!args.TryGetValue(key, out var obj) || obj is null)
            return true;
        switch (obj)
        {
            case int i:
                value = i;
                return true;
            case long l when l >= int.MinValue && l <= int.MaxValue:
                value = (int)l;
                return true;
            case System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Null:
                return true;
            case System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Number && je.TryGetInt32(out var ji):
                value = ji;
                return true;
            default:
                return false;
        }
    }

    private static bool ContainsLoneCr(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && (i + 1 >= text.Length || text[i + 1] != '\n'))
                return true;
        }
        return false;
    }

    private static int CountLines(string text)
    {
        var count = 1;
        foreach (var c in text)
        {
            if (c == '\n')
                count++;
        }
        return count;
    }
}
