using System.Globalization;
using SharpCoder;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Single SSH-aware <c>AgentOptions.AuthorizeTool</c> gate installed once before any
/// <see cref="CodingAgent"/> is created. Non-SSH tools pass straight through to
/// <see cref="ToolAuthorizationPolicy"/> while sharing one synchronized <c>_denyAll</c> stop-all
/// state; SSH tools are bound to an immutable <see cref="SshPreparedOperation"/>, a live generation
/// and profile revision, exact untruncated previews, and a single-use serial lease.
/// </summary>
internal sealed class SshAuthorizationGate
{
    public const int MaxExecPreviewChars = 16_384;
    public const int MaxExecPreviewLines = 200;
    public const int MaxWriteContentBytes = 1_048_576;

    private static readonly IReadOnlySet<char> ConfirmKeys = new HashSet<char>(['y', 'n', 's']);
    private static readonly IReadOnlySet<char> FullKeys = new HashSet<char>(['y', 'a', 'n', 's']);

    private readonly ToolAuthorizationPolicy _localPolicy;
    private readonly SshConnectionManager _sshManager;
    private readonly IAnsiConsole _console;
    private readonly ISshAuthPrompter _prompter;
    private readonly bool _confirmToolsFromExplicitCli;
    private readonly Func<string?>? _activeSessionIdProvider;
    private readonly Func<InputOwnershipGate?>? _inputOwnership;
    private readonly Action? _pauseStatus;
    private readonly Action? _resumeStatus;

    private (long GenerationId, string? SessionId)? _sshFullBlanketGrant;

    public SshAuthorizationGate(
        ToolAuthorizationPolicy localPolicy,
        SshConnectionManager sshManager,
        IAnsiConsole console,
        ISshAuthPrompter prompter,
        bool confirmToolsFromExplicitCli,
        Func<string?>? activeSessionIdProvider = null,
        Func<InputOwnershipGate?>? inputOwnership = null,
        Action? pauseStatus = null,
        Action? resumeStatus = null)
    {
        _localPolicy = localPolicy ?? throw new ArgumentNullException(nameof(localPolicy));
        _sshManager = sshManager ?? throw new ArgumentNullException(nameof(sshManager));
        _console = console ?? throw new ArgumentNullException(nameof(console));
        _prompter = prompter ?? throw new ArgumentNullException(nameof(prompter));
        _confirmToolsFromExplicitCli = confirmToolsFromExplicitCli;
        _activeSessionIdProvider = activeSessionIdProvider;
        _inputOwnership = inputOwnership;
        _pauseStatus = pauseStatus;
        _resumeStatus = resumeStatus;
    }

    public bool IsDenyAll => _localPolicy.IsDenyAll;

    /// <summary>Clears any connection+session-scoped SSH blanket approval.</summary>
    public void ClearBlanketGrant() => _sshFullBlanketGrant = null;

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

        var channel = SshTurnContext.Active;
        ToolAuthorizationDecision DenyWithSlot(SshAuthorizationOutcome outcome, string reason)
        {
            channel?.RecordDenial(toolName, outcome, reason);
            return ToolAuthorizationDecision.Deny(reason);
        }

        // 1. Sub-agents are unconditionally denied all SSH tools even if ever accidentally registered.
        if (!string.IsNullOrWhiteSpace(subAgentId))
            return DenyWithSlot(SshAuthorizationOutcome.Denied, "SSH tools are not permitted for sub-agents.");

        if (!SshTools.IsSshToolName(toolName))
            return DenyWithSlot(SshAuthorizationOutcome.Faulted, "Unknown SSH tool.");

        if (channel is null)
            return ToolAuthorizationDecision.Deny("SSH tools require an active CLI turn stream.");

        // 2. Snapshot manager state ONCE and build an immutable SshPreparedOperation.
        var snapshot = _sshManager.Snapshot;
        if (snapshot.State != SshConnectionState.Connected || snapshot.Generation is not { } gen ||
            gen.IsRevoked || !gen.Session.IsConnected)
        {
            return DenyWithSlot(SshAuthorizationOutcome.Denied, "No active live SSH connection.");
        }

        if (!SshTools.IsToolPermittedForState(toolName, snapshot.EffectiveMode, gen.Session.SftpAvailable))
        {
            return DenyWithSlot(
                SshAuthorizationOutcome.Denied,
                $"Tool '{toolName}' is not permitted in SSH mode '{snapshot.EffectiveMode}' (SFTP={gen.Session.SftpAvailable}).");
        }

        var buildResult = await PrepareOperationAsync(toolName, arguments, snapshot, gen, ct).ConfigureAwait(false);
        if (buildResult.Error is not null || buildResult.Operation is null)
        {
            return DenyWithSlot(SshAuthorizationOutcome.Denied, buildResult.Error ?? "SSH operation validation failed.");
        }
        var operation = buildResult.Operation;

        // 3. Evaluate under the synchronized policy gate shared with local and Host Git tools.
        return await _localPolicy.ExecuteUnderGateAsync(async () =>
        {
            // Stop-all ALWAYS takes highest precedence!
            if (_localPolicy.IsDenyAll)
                return DenyWithSlot(SshAuthorizationOutcome.Denied, ToolAuthorizationPolicy.NoFurtherCallsReason);

            var activeSessionId = _activeSessionIdProvider?.Invoke();

            if (operation.SideEffect == SshOperationSideEffect.ReadOnly)
            {
                return IssueLeaseOrDeny(channel, snapshot, gen, operation);
            }

            if (operation.EffectiveMode == SshAccessMode.ReadOnly)
            {
                return DenyWithSlot(
                    SshAuthorizationOutcome.Denied,
                    $"Tool '{operation.ToolName}' is disabled in SSH read-only mode.");
            }

            if (operation.EffectiveMode == SshAccessMode.Confirm)
            {
                // In confirm mode, -y / Never / prior [a]lways NEVER bypass one-time approval!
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
                {
                    _localPolicy.SetDenyAllUnderLock();
                    return DenyWithSlot(SshAuthorizationOutcome.Denied, ToolAuthorizationPolicy.NoFurtherCallsReason);
                }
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
                    // (NOT YAML confirm-tools: never and NOT redirected Auto!).
                    if (!(_confirmToolsFromExplicitCli && _localPolicy.Mode == ToolConfirmationMode.Never))
                    {
                        return DenyWithSlot(
                            SshAuthorizationOutcome.Denied,
                            $"Unattended SSH '{operation.ToolName}' in non-interactive mode requires explicit CLI '-y' or '--confirm-tools never'.");
                    }
                }
                else if (_localPolicy.Mode != ToolConfirmationMode.Never &&
                         !HasBlanketGrant(gen.GenerationId, activeSessionId))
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
                    {
                        _localPolicy.SetDenyAllUnderLock();
                        return DenyWithSlot(SshAuthorizationOutcome.Denied, ToolAuthorizationPolicy.NoFurtherCallsReason);
                    }
                    if (answer == ToolConfirmationAnswer.Always)
                    {
                        _sshFullBlanketGrant = (gen.GenerationId, activeSessionId);
                    }
                    else if (answer != ToolConfirmationAnswer.Yes)
                    {
                        return DenyWithSlot(
                            SshAuthorizationOutcome.Denied,
                            "The user declined this SSH tool call. Ask what to do instead.");
                    }
                }
            }

            return IssueLeaseOrDeny(channel, snapshot, gen, operation);
        }, ct).ConfigureAwait(false);
    }

    private ToolAuthorizationDecision IssueLeaseOrDeny(
        SshTurnChannel channel,
        SshProfileSnapshot approvedSnapshot,
        SshConnectionGeneration approvedGen,
        SshPreparedOperation operation)
    {
        // Post-prompt liveness & state-unchanged check: refuse if connection dropped, mode/workdir
        // changed, or stop-all became active while waiting for the user!
        if (_localPolicy.IsDenyAll)
        {
            channel.RecordDenial(operation.ToolName, SshAuthorizationOutcome.Denied, ToolAuthorizationPolicy.NoFurtherCallsReason);
            return ToolAuthorizationDecision.Deny(ToolAuthorizationPolicy.NoFurtherCallsReason);
        }

        var latest = _sshManager.Snapshot;
        if (latest.State != SshConnectionState.Connected ||
            latest.Generation?.GenerationId != approvedGen.GenerationId ||
            latest.ProfileRevision != approvedSnapshot.ProfileRevision ||
            !_sshManager.IsGenerationLive(approvedGen.GenerationId))
        {
            const string changedReason = "SSH connection state changed during approval; please retry.";
            channel.RecordDenial(operation.ToolName, SshAuthorizationOutcome.Denied, changedReason);
            return ToolAuthorizationDecision.Deny(changedReason);
        }

        if (!channel.TryIssueLease(operation.ToolName, operation, out _))
        {
            const string slotReason = "Missing or overlapping SSH serial invocation slot.";
            channel.RecordDenial(operation.ToolName, SshAuthorizationOutcome.Faulted, slotReason);
            return ToolAuthorizationDecision.Deny(slotReason);
        }

        return ToolAuthorizationDecision.Allow;
    }

    private bool HasBlanketGrant(long generationId, string? activeSessionId) =>
        _sshFullBlanketGrant is { } grant &&
        grant.GenerationId == generationId &&
        string.Equals(grant.SessionId, activeSessionId, StringComparison.Ordinal);

    private static async Task<(SshPreparedOperation? Operation, string? Error)> PrepareOperationAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> args,
        SshProfileSnapshot snapshot,
        SshConnectionGeneration gen,
        CancellationToken ct)
    {
        switch (toolName)
        {
            case "ssh_exec":
            {
                if (!TryGetString(args, "command", out var command) || string.IsNullOrEmpty(command))
                    return (null, "ssh_exec requires a non-empty 'command'.");
                if (command.Contains('\0', StringComparison.Ordinal))
                    return (null, "ssh_exec command must not contain NUL bytes.");
                var lineCount = CountLines(command);
                if (command.Length > MaxExecPreviewChars || lineCount > MaxExecPreviewLines)
                {
                    return (null,
                        $"ssh_exec command ({command.Length} chars, {lineCount} lines) exceeds the {MaxExecPreviewChars} char / {MaxExecPreviewLines} line approval limit — split the command or write a script via ssh_write_file.");
                }

                var timeoutMs = TryGetNullableInt(args, "timeout_ms");
                if (timeoutMs is <= 0)
                    return (null, "timeout_ms must be greater than zero.");
                if (timeoutMs is > 600_000)
                    timeoutMs = 600_000;

                return (new SshPreparedOperation(
                    gen.GenerationId, snapshot.ProfileRevision, gen.Session, gen.DisplayTarget,
                    snapshot.RemoteWorkDirectory, snapshot.ShellProfile, snapshot.EffectiveMode,
                    gen.Session.SftpAvailable, gen.Session.SftpSupportsPosixRename,
                    toolName, SshOperationSideEffect.RemoteExec, SshWriteIntent.None,
                    command, timeoutMs, null, null, null, null, null, null, null), null);
            }

            case "ssh_read_file":
            {
                if (!TryGetValidatedRemotePath(args, out var rawPath, out var pathError))
                    return (null, pathError);
                var resolved = SshTools.ResolveRemotePath(snapshot.RemoteWorkDirectory, rawPath!);
                var offset = TryGetNullableInt(args, "offset");
                var limit = TryGetNullableInt(args, "limit");
                return (new SshPreparedOperation(
                    gen.GenerationId, snapshot.ProfileRevision, gen.Session, gen.DisplayTarget,
                    snapshot.RemoteWorkDirectory, snapshot.ShellProfile, snapshot.EffectiveMode,
                    gen.Session.SftpAvailable, gen.Session.SftpSupportsPosixRename,
                    toolName, SshOperationSideEffect.ReadOnly, SshWriteIntent.None,
                    null, null, resolved, offset, limit, null, null, null, null), null);
            }

            case "ssh_list_dir":
            {
                var rawPath = TryGetString(args, "path", out var p) && !string.IsNullOrWhiteSpace(p) ? p! : ".";
                if (rawPath.Contains('\0', StringComparison.Ordinal) || TerminalSanitizer.ContainsControlOrBidi(rawPath))
                    return (null, "Remote path contains disallowed control characters.");
                var resolved = SshTools.ResolveRemotePath(snapshot.RemoteWorkDirectory, rawPath);
                var maxEntries = TryGetNullableInt(args, "max_entries");
                return (new SshPreparedOperation(
                    gen.GenerationId, snapshot.ProfileRevision, gen.Session, gen.DisplayTarget,
                    snapshot.RemoteWorkDirectory, snapshot.ShellProfile, snapshot.EffectiveMode,
                    gen.Session.SftpAvailable, gen.Session.SftpSupportsPosixRename,
                    toolName, SshOperationSideEffect.ReadOnly, SshWriteIntent.None,
                    null, null, resolved, null, null, maxEntries, null, null, null), null);
            }

            case "ssh_write_file":
            {
                if (!TryGetValidatedRemotePath(args, out var rawPath, out var pathError))
                    return (null, pathError);
                if (!TryGetString(args, "content", out var content) || content is null)
                    return (null, "ssh_write_file requires 'content'.");
                if (System.Text.Encoding.UTF8.GetByteCount(content) > MaxWriteContentBytes)
                    return (null, $"ssh_write_file content exceeds {MaxWriteContentBytes} byte limit.");

                var resolved = SshTools.ResolveRemotePath(snapshot.RemoteWorkDirectory, rawPath!);
                SshDirectoryEntry? existing;
                try
                {
                    existing = await gen.Session.TrySftpLStatAsync(resolved, TimeSpan.FromSeconds(5), ct)
                        .ConfigureAwait(false);
                }
                catch (SshOperationException ex)
                {
                    return (null, $"Unable to inspect remote target '{TerminalSanitizer.SanitizeSingleLine(resolved, 160)}': {ex.Message}");
                }

                if (existing is not null)
                {
                    if (existing.IsDirectory || existing.IsSymbolicLink)
                        return (null, $"Refusing to write to remote directory or symlink '{TerminalSanitizer.SanitizeSingleLine(resolved, 160)}'.");
                    if (!gen.Session.SftpSupportsPosixRename)
                    {
                        return (null,
                            "Remote SFTP server does not advertise atomic overwrite (posix-rename@openssh.com); refusing destructive overwrite.");
                    }
                }

                var intent = existing is null ? SshWriteIntent.CreateNew : SshWriteIntent.OverwriteExisting;
                return (new SshPreparedOperation(
                    gen.GenerationId, snapshot.ProfileRevision, gen.Session, gen.DisplayTarget,
                    snapshot.RemoteWorkDirectory, snapshot.ShellProfile, snapshot.EffectiveMode,
                    gen.Session.SftpAvailable, gen.Session.SftpSupportsPosixRename,
                    toolName, SshOperationSideEffect.RemoteWrite, intent,
                    null, null, resolved, null, null, null, content, null, null,
                    TargetOriginalUnixMode: existing?.RawUnixMode), null);
            }

            case "ssh_edit_file":
            {
                if (!TryGetValidatedRemotePath(args, out var rawPath, out var pathError))
                    return (null, pathError);
                if (!TryGetString(args, "oldString", out var oldString) || string.IsNullOrEmpty(oldString))
                    return (null, "ssh_edit_file requires a non-empty 'oldString'.");
                if (!TryGetString(args, "newString", out var newString) || newString is null)
                    return (null, "ssh_edit_file requires 'newString'.");

                var resolved = SshTools.ResolveRemotePath(snapshot.RemoteWorkDirectory, rawPath!);
                SshDirectoryEntry? existing;
                try
                {
                    existing = await gen.Session.TrySftpLStatAsync(resolved, TimeSpan.FromSeconds(5), ct)
                        .ConfigureAwait(false);
                }
                catch (SshOperationException ex)
                {
                    return (null, $"Unable to inspect remote target '{TerminalSanitizer.SanitizeSingleLine(resolved, 160)}': {ex.Message}");
                }

                if (existing is null)
                    return (null, $"Remote file not found: '{TerminalSanitizer.SanitizeSingleLine(resolved, 160)}'.");
                if (existing.IsDirectory || existing.IsSymbolicLink)
                    return (null, $"Refusing to edit remote directory or symlink '{TerminalSanitizer.SanitizeSingleLine(resolved, 160)}'.");
                if (!gen.Session.SftpSupportsPosixRename)
                {
                    return (null,
                        "Remote SFTP server does not advertise atomic overwrite (posix-rename@openssh.com); refusing destructive overwrite.");
                }

                return (new SshPreparedOperation(
                    gen.GenerationId, snapshot.ProfileRevision, gen.Session, gen.DisplayTarget,
                    snapshot.RemoteWorkDirectory, snapshot.ShellProfile, snapshot.EffectiveMode,
                    gen.Session.SftpAvailable, gen.Session.SftpSupportsPosixRename,
                    toolName, SshOperationSideEffect.RemoteWrite, SshWriteIntent.OverwriteExisting,
                    null, null, resolved, null, null, null, null, oldString, newString,
                    TargetOriginalUnixMode: existing.RawUnixMode), null);
            }

            default:
                return (null, $"Unsupported SSH tool '{toolName}'.");
        }
    }

    internal static IReadOnlyList<string> BuildMandatoryPreviewLines(SshPreparedOperation op)
    {
        var lines = new List<string>
        {
            $"  [dim]target:[/] [bold cyan]{Markup.Escape(TerminalSanitizer.SanitizeSingleLine(op.TargetDisplay, 128))}[/]",
            $"  [dim]ssh mode:[/] {Markup.Escape(op.EffectiveMode.ToString().ToLowerInvariant())}  [dim]shell:[/] {Markup.Escape(op.ShellProfile.ToString().ToLowerInvariant())}",
        };

        if (!string.IsNullOrWhiteSpace(op.RemoteWorkDirectory))
        {
            lines.Add($"  [dim]remote workdir:[/] {Markup.Escape(TerminalSanitizer.SanitizeSingleLine(op.RemoteWorkDirectory, 160))}");
        }

        switch (op.ToolName)
        {
            case "ssh_exec":
            {
                if (string.IsNullOrEmpty(op.Command))
                    throw new InvalidOperationException("Missing ssh_exec command.");

                var visibleCmd = TerminalSanitizer.RenderVisibleEscapes(op.Command, out var hadControls);
                if (hadControls)
                    lines.Add("  [yellow]warning: command contains control/invisible characters (shown visibly as escapes)[/]");

                lines.Add("  [dim]command (exact):[/]");
                foreach (var cmdLine in visibleCmd.Split('\n'))
                {
                    lines.Add(hadControls
                        ? "  " + Markup.Escape(cmdLine)
                        : "  " + ShellSyntaxHighlighter.Highlight(cmdLine));
                }

                var timeoutLabel = op.TimeoutMs is { } ms ? $"{ms} ms" : "60000 ms (default)";
                lines.Add($"  [dim]timeout:[/] {Markup.Escape(timeoutLabel)}");
                break;
            }

            case "ssh_write_file":
            {
                if (string.IsNullOrEmpty(op.RemotePath) || op.Content is null)
                    throw new InvalidOperationException("Missing ssh_write_file target or content.");

                var action = op.WriteIntent == SshWriteIntent.OverwriteExisting
                    ? "[yellow]OVERWRITE EXISTING FILE (atomic posix-rename)[/]"
                    : "[green]CREATE NEW FILE[/]";
                lines.Add($"  [dim]remote path:[/] {Markup.Escape(TerminalSanitizer.SanitizeSingleLine(op.RemotePath, 200))}");
                lines.Add($"  [dim]effect:[/] {action}");
                lines.Add($"  [dim]bytes:[/] {System.Text.Encoding.UTF8.GetByteCount(op.Content).ToString(CultureInfo.InvariantCulture)}");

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

                lines.Add($"  [dim]remote path:[/] {Markup.Escape(TerminalSanitizer.SanitizeSingleLine(op.RemotePath, 200))}");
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
        }

        return lines;
    }

    private async Task<ToolConfirmationAnswer> PromptSshApprovalAsync(
        SshPreparedOperation op,
        IReadOnlyList<string> previewLines,
        bool allowBlanketGrant,
        CancellationToken ct)
    {
        var lease = _inputOwnership?.Invoke()?.EnterForeground(ct);
        try
        {
            _pauseStatus?.Invoke();
            try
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

                var safeTarget = Markup.Escape(TerminalSanitizer.SanitizeSingleLine(op.TargetDisplay, 64));
                var promptMarkup = allowBlanketGrant
                    ? $"[bold]Allow remote SSH action on {safeTarget}?[/] [dim][[y]]es  [[a]]lways (this SSH connection)  [[n]]o  [[s]]top-all  (default: no)[/] "
                    : $"[bold]Allow remote SSH action on {safeTarget}?[/] [dim][[y]]es once  [[n]]o  [[s]]top-all  (default: no)[/] " +
                      "\n[dim]mode: confirm — use /ssh mode full for connection-scoped approval[/]\n";
                SpectreWidgets.WriteMarkup(_console, promptMarkup);

                var allowed = allowBlanketGrant ? FullKeys : ConfirmKeys;
                var key = await _prompter.PromptSingleKeyAsync(allowed, 'n', ct).ConfigureAwait(false);

                var answer = key switch
                {
                    'y' => ToolConfirmationAnswer.Yes,
                    'a' when allowBlanketGrant => ToolConfirmationAnswer.Always,
                    's' => ToolConfirmationAnswer.Never,
                    _ => ToolConfirmationAnswer.No,
                };

                SpectreWidgets.WriteMarkupLine(_console, answer switch
                {
                    ToolConfirmationAnswer.Yes => "[green]allowed[/]",
                    ToolConfirmationAnswer.Always => "[green]allowed (this SSH connection)[/]",
                    ToolConfirmationAnswer.Never => "[red]denied (all further calls)[/]",
                    _ => "[red]denied[/]",
                });
                SpectreWidgets.WriteBlankLine(_console);
                return answer;
            }
            finally
            {
                _resumeStatus?.Invoke();
            }
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private static bool TryGetValidatedRemotePath(
        IReadOnlyDictionary<string, object?> args,
        out string? path,
        out string? error)
    {
        path = null;
        error = null;
        if (!TryGetString(args, "path", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            error = "Remote path cannot be empty.";
            return false;
        }
        if (raw.Contains('\0', StringComparison.Ordinal) || TerminalSanitizer.ContainsControlOrBidi(raw))
        {
            error = "Remote path contains disallowed control or invisible characters.";
            return false;
        }
        path = raw.Trim();
        return true;
    }

    private static bool TryGetString(IReadOnlyDictionary<string, object?> args, string key, out string? value)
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
        value = obj.ToString();
        return value is not null;
    }

    private static int? TryGetNullableInt(IReadOnlyDictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var obj) || obj is null)
            return null;
        return obj switch
        {
            int i => i,
            long l when l >= int.MinValue && l <= int.MaxValue => (int)l,
            System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Number && je.TryGetInt32(out var ji) => ji,
            string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var si) => si,
            _ => null,
        };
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
