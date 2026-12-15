using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// REPL <c>/ssh</c> slash-command parser, tokenizer, and dispatcher.
/// Enforces live interactive prompt eligibility for state-changing commands, quote-aware Windows
/// backslash preservation, strict URI-userinfo redaction, container overlap checks, and two-phase
/// <see cref="AgentFactory.SyncSshProfileAsync"/> profile updates.
/// </summary>
internal sealed partial class SshCommandHandler
{
    private readonly SshConnectionManager _sshManager;
    private readonly SshConfigParser _configParser;
    private readonly ConsoleUi _ui;
    private readonly Func<CancellationToken, Task> _syncProfile;
    private readonly Func<bool> _canPromptInteractive;
    private readonly Func<bool> _isContainerSandboxActive;
    private readonly Func<SshResolvedConfig, IReadOnlyList<string>?, string?> _validateResolvedConfigForContainer;
    private readonly Action? _clearBlanketGrant;
    private readonly Func<string, string, string?, string?, CancellationToken, Task>? _recordEvent;
    private readonly SshGitSyncService? _gitSync;

    public SshCommandHandler(
        SshConnectionManager sshManager,
        SshConfigParser configParser,
        ConsoleUi ui,
        Func<CancellationToken, Task> syncProfile,
        Func<bool>? canPromptInteractive = null,
        Func<bool>? isContainerSandboxActive = null,
        Func<SshResolvedConfig, IReadOnlyList<string>?, string?>? validateResolvedConfigForContainer = null,
        Action? clearBlanketGrant = null,
        Func<string, string, string?, string?, CancellationToken, Task>? recordEvent = null,
        SshGitSyncService? gitSync = null)
    {
        _sshManager = sshManager ?? throw new ArgumentNullException(nameof(sshManager));
        _configParser = configParser ?? throw new ArgumentNullException(nameof(configParser));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _syncProfile = syncProfile ?? throw new ArgumentNullException(nameof(syncProfile));
        _canPromptInteractive = canPromptInteractive ??
            (() => ui.CanPromptInteractive && !Console.IsInputRedirected && !Console.IsOutputRedirected);
        _isContainerSandboxActive = isContainerSandboxActive ?? (() => false);
        _validateResolvedConfigForContainer = validateResolvedConfigForContainer ?? ((_, _) => null);
        _clearBlanketGrant = clearBlanketGrant;
        _recordEvent = recordEvent;
        _gitSync = gitSync;
    }

    /// <summary>
    /// Unambiguous pre-history and pre-model gate: matches any input whose trimmed text starts
    /// with <c>/ssh</c> followed by space, tab, newline, or EOF.
    /// </summary>
    public static bool IsSshSlashCommand(string? trimmedInput)
    {
        if (string.IsNullOrEmpty(trimmedInput))
            return false;
        if (!trimmedInput.StartsWith("/ssh", StringComparison.OrdinalIgnoreCase))
            return false;
        return trimmedInput.Length == 4 || trimmedInput[4] is ' ' or '\t' or '\r' or '\n';
    }

    /// <summary>
    /// Executes one <c>/ssh ...</c> submission. Returns <see langword="true"/> only when the
    /// command parsed cleanly and contained no rejected URI credentials so callers never store
    /// secrets or malformed lines in <see cref="ReplHistory"/>.
    /// </summary>
    public async Task<bool> HandleAsync(string rawInput, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            ShowStatus();
            return true;
        }

        if (ContainsSshUriUserinfoPassword(rawInput))
        {
            _ui.Error("Inline passwords in ssh:// URLs are not allowed — omit the password and enter it at the masked prompt.");
            return false;
        }

        List<string> tokens;
        try
        {
            tokens = Tokenize(rawInput);
        }
        catch (ArgumentException ex)
        {
            _ui.Error(ex.Message);
            return false;
        }

        // Also scan reconstructed tokens so passwords split across adjacent quoted segments
        // (e.g. ssh://alice":secret"@prod) are caught and never echoed in diagnostics or history!
        if (tokens.Any(ContainsSshUriUserinfoPassword))
        {
            _ui.Error("Inline passwords in ssh:// URLs are not allowed — omit the password and enter it at the masked prompt.");
            return false;
        }

        if (tokens.Count == 0 || !string.Equals(tokens[0], "/ssh", StringComparison.OrdinalIgnoreCase))
        {
            _ui.Error("Usage: /ssh [connect|status|disconnect|mode|sandbox|workdir|hosts|help]");
            return false;
        }

        if (tokens.Count == 1)
        {
            ShowStatus();
            return true;
        }

        var sub = tokens[1];
        if (sub is "-h" or "--help" || string.Equals(sub, "help", StringComparison.OrdinalIgnoreCase) || sub == "?")
        {
            if (tokens.Count > 2)
            {
                _ui.Error("Usage: /ssh help");
                return false;
            }
            ShowHelp();
            return true;
        }

        if (string.Equals(sub, "status", StringComparison.OrdinalIgnoreCase))
        {
            if (tokens.Count > 2)
            {
                _ui.Error("Usage: /ssh status");
                return false;
            }
            ShowStatus();
            return true;
        }

        if (string.Equals(sub, "hosts", StringComparison.OrdinalIgnoreCase))
        {
            if (tokens.Count > 2)
            {
                _ui.Error("Usage: /ssh hosts");
                return false;
            }
            ShowHosts();
            return true;
        }

        if (string.Equals(sub, "disconnect", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sub, "close", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sub, "off", StringComparison.OrdinalIgnoreCase))
        {
            if (tokens.Count > 2)
            {
                _ui.Error($"Usage: /ssh {sub.ToLowerInvariant()}");
                return false;
            }
            if (!RequireInteractiveStateChange(sub.ToLowerInvariant()))
                return false;
            await HandleDisconnectAsync().ConfigureAwait(false);
            return true;
        }

        if (string.Equals(sub, "mode", StringComparison.OrdinalIgnoreCase))
            return await HandleModeAsync(tokens, ct).ConfigureAwait(false);

        if (string.Equals(sub, "sandbox", StringComparison.OrdinalIgnoreCase))
            return await HandleSandboxAsync(tokens, ct).ConfigureAwait(false);

        if (string.Equals(sub, "workdir", StringComparison.OrdinalIgnoreCase))
            return await HandleWorkdirAsync(tokens, ct).ConfigureAwait(false);

        if (string.Equals(sub, "shell", StringComparison.OrdinalIgnoreCase))
            return await HandleShellAsync(tokens, ct).ConfigureAwait(false);

        if (string.Equals(sub, "push", StringComparison.OrdinalIgnoreCase))
            return await HandlePushAsync(tokens.Skip(2).ToList(), ct).ConfigureAwait(false);

        if (string.Equals(sub, "pull", StringComparison.OrdinalIgnoreCase))
            return await HandlePullAsync(tokens.Skip(2).ToList(), ct).ConfigureAwait(false);

        if (string.Equals(sub, "connect", StringComparison.OrdinalIgnoreCase))
        {
            if (!RequireInteractiveStateChange("connect"))
                return false;
            return await HandleConnectAsync(tokens.Skip(2).ToList(), ct).ConfigureAwait(false);
        }

        if (sub.StartsWith('-'))
        {
            _ui.Error($"Unknown /ssh option or missing target '{TerminalSanitizer.SanitizeSingleLine(sub, 48)}'. Usage: /ssh connect <target> [options]");
            return false;
        }

        // Shorthand: /ssh <non-reserved-target> [options...]
        if (!RequireInteractiveStateChange("connect"))
            return false;
        return await HandleConnectAsync(tokens.Skip(1).ToList(), ct).ConfigureAwait(false);
    }

    private bool RequireInteractiveStateChange(string verb)
    {
        if (_canPromptInteractive())
            return true;
        _ui.Error($"/ssh {verb} requires an interactive terminal.");
        return false;
    }

    private async Task<bool> HandleConnectAsync(List<string> args, CancellationToken ct)
    {
        string? rawTarget = null;
        int? port = null;
        var keys = new List<string>();
        var mode = _sshManager.Snapshot.GlobalReadOnly ? SshAccessMode.ReadOnly : SshAccessMode.Confirm;
        var modeExplicit = false;
        string? workdir = null;
        var shell = SshShellProfile.None;
        var noAgent = false;
        var sandbox = false;

        try
        {
            for (var i = 0; i < args.Count; i++)
            {
                var arg = args[i];
                switch (arg)
                {
                    case "-p":
                    case "--port":
                        SetPort(ref port, RequireOptionValue(args, ref i, arg), arg);
                        break;
                    case "-i":
                    case "--key":
                        AddKey(keys, RequireOptionValue(args, ref i, arg), arg);
                        break;
                    case "--mode":
                        mode = CliOptions.ParseSshMode(RequireOptionValue(args, ref i, arg));
                        modeExplicit = true;
                        break;
                    case "--workdir":
                        SetWorkdir(ref workdir, RequireOptionValue(args, ref i, arg), arg);
                        break;
                    case "--shell":
                        shell = CliOptions.ParseSshShell(RequireOptionValue(args, ref i, arg));
                        break;
                    case "--no-agent":
                        noAgent = true;
                        break;
                    case "--sandbox":
                        sandbox = true;
                        break;
                    default:
                        if (arg.StartsWith("--port=", StringComparison.Ordinal))
                        {
                            SetPort(ref port, arg["--port=".Length..], "--port=<n>");
                            break;
                        }
                        if (arg.StartsWith("--key=", StringComparison.Ordinal))
                        {
                            AddKey(keys, arg["--key=".Length..], "--key=<path>");
                            break;
                        }
                        if (arg.StartsWith("--mode=", StringComparison.Ordinal))
                        {
                            mode = CliOptions.ParseSshMode(arg["--mode=".Length..]);
                            modeExplicit = true;
                            break;
                        }
                        if (arg.StartsWith("--workdir=", StringComparison.Ordinal))
                        {
                            SetWorkdir(ref workdir, arg["--workdir=".Length..], "--workdir=<path>");
                            break;
                        }
                        if (arg.StartsWith("--shell=", StringComparison.Ordinal))
                        {
                            shell = CliOptions.ParseSshShell(arg["--shell=".Length..]);
                            break;
                        }
                        if (arg.StartsWith('-'))
                            throw new ArgumentException($"Unknown /ssh connect option: {TerminalSanitizer.SanitizeSingleLine(arg, 48)}");
                        if (rawTarget is not null)
                            throw new ArgumentException($"Unexpected extra argument '{TerminalSanitizer.SanitizeSingleLine(arg, 48)}' in /ssh connect.");
                        rawTarget = arg;
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(rawTarget))
                throw new ArgumentException("Usage: /ssh connect <target> [-p <port>] [-i <key>] [--mode read-only|confirm|full] [--workdir <path>] [--shell none|posix] [--sandbox] [--no-agent]");

            _ = SshTargetParser.Parse(rawTarget, port);
        }
        catch (ArgumentException ex)
        {
            _ui.Error(ex.Message);
            return false;
        }

        if (_sshManager.Snapshot.GlobalReadOnly && modeExplicit && mode != SshAccessMode.ReadOnly)
        {
            _ui.Error("Cannot connect in 'confirm' or 'full' SSH mode while global --read-only is active.");
            return true;
        }

        var containerActive = _isContainerSandboxActive();
        if (containerActive && sandbox)
        {
            _ui.Error("Cannot enable remote-only /ssh sandbox while container --sandbox is active.");
            return true;
        }

        var spec = new SshConnectSpec(
            RawTarget: rawTarget,
            PortOverride: port,
            ExplicitIdentityFiles: keys,
            RequestedMode: mode,
            InitialWorkDirectory: workdir,
            ShellProfile: shell,
            DisableAgent: noAgent,
            RemoteOnlyProfile: sandbox,
            IsInteractive: _canPromptInteractive(),
            ValidateResolvedConfig: containerActive
                ? cfg => _validateResolvedConfigForContainer(cfg, keys)
                : null);

        var result = await _sshManager.ConnectAsync(spec, ct).ConfigureAwait(false);
        if (result.WasCancelled && ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        if (!result.Succeeded)
        {
            _ui.Error(result.ErrorMessage ?? "SSH connection failed.");
            return true;
        }

        // Commit point: synchronize the agent profile and log the lifecycle event without honouring ct.
        _clearBlanketGrant?.Invoke();
        await _syncProfile(CancellationToken.None).ConfigureAwait(false);

        if (result.Warnings is { Count: > 0 })
        {
            foreach (var warning in result.Warnings)
                _ui.Warning(warning);
        }
        if (!string.IsNullOrWhiteSpace(result.Notice))
            _ui.Info(result.Notice);

        var snap = _sshManager.Snapshot;
        var target = snap.Generation?.DisplayTarget ?? rawTarget;
        var sftpState = snap.Generation?.Session.SftpAvailable == true ? "sftp=on" : "sftp=off";
        var detail = $"mode={snap.EffectiveMode.ToString().ToLowerInvariant()}; {sftpState}; sandbox={(snap.RemoteOnlyProfile ? "on" : "off")}";
        if (_recordEvent is not null)
            await _recordEvent("ssh_connected", target, detail, null, CancellationToken.None).ConfigureAwait(false);

        SpectreWidgets.WriteMarkupLine(_ui.RenderConsole,
            $"[green]✓[/] Connected to [bold]{Markup.Escape(target)}[/] " +
            $"[dim](mode: {snap.EffectiveMode.ToString().ToLowerInvariant()}, " +
            $"{(snap.RemoteOnlyProfile ? "remote-only" : "side-by-side")}, {sftpState})[/]");

        if (snap.EffectiveMode == SshAccessMode.ReadOnly && snap.Generation?.Session.SftpAvailable == false)
            _ui.Warning("SSH is connected in read-only mode, but SFTP is unavailable — zero remote SSH tools are permitted.");

        return true;
    }

    private async Task HandleDisconnectAsync()
    {
        var before = _sshManager.Snapshot;
        var target = before.Generation?.DisplayTarget ?? before.StatusBarInfo?.Target ?? "ssh";
        var wasActive = before.State != SshConnectionState.Disconnected || before.RemoteOnlyProfile;

        var res = await _sshManager.DisconnectAsync("user", CancellationToken.None).ConfigureAwait(false);
        _clearBlanketGrant?.Invoke();
        await _syncProfile(CancellationToken.None).ConfigureAwait(false);

        if (!wasActive)
        {
            _ui.Info(res.Notice ?? "SSH is not connected.");
            return;
        }

        if (_recordEvent is not null)
            await _recordEvent("ssh_disconnected", target, null, "user", CancellationToken.None).ConfigureAwait(false);

        SpectreWidgets.WriteMarkupLine(_ui.RenderConsole,
            before.State == SshConnectionState.LostLocked
                ? "[green]✓[/] SSH remote-only lock cleared and local tools restored."
                : $"[green]✓[/] Disconnected from [bold]{Markup.Escape(target)}[/].");
    }

    private async Task<bool> HandleModeAsync(List<string> tokens, CancellationToken ct)
    {
        if (tokens.Count == 2)
        {
            var current = _sshManager.Snapshot;
            _ui.Info($"SSH mode: {current.EffectiveMode.ToString().ToLowerInvariant()}" +
                     (current.GlobalReadOnly ? " (capped by --read-only)" : string.Empty));
            return true;
        }

        if (tokens.Count > 3)
        {
            _ui.Error("Usage: /ssh mode [read-only|confirm|full]");
            return false;
        }

        if (!RequireInteractiveStateChange("mode"))
            return false;

        SshAccessMode newMode;
        try
        {
            newMode = CliOptions.ParseSshMode(tokens[2]);
        }
        catch (ArgumentException ex)
        {
            _ui.Error(ex.Message);
            return false;
        }

        var res = await _sshManager.SetModeAsync(newMode, ct).ConfigureAwait(false);
        if (!res.Succeeded)
        {
            _ui.Error(res.ErrorMessage ?? "Failed to update SSH mode.");
            return true;
        }

        if (newMode != SshAccessMode.Full)
            _clearBlanketGrant?.Invoke();
        await _syncProfile(CancellationToken.None).ConfigureAwait(false);

        var snap = _sshManager.Snapshot;
        var target = snap.Generation?.DisplayTarget ?? "ssh";
        if (_recordEvent is not null)
            await _recordEvent("ssh_mode_changed", target, snap.EffectiveMode.ToString().ToLowerInvariant(), null, CancellationToken.None).ConfigureAwait(false);

        _ui.Info($"SSH mode set to {snap.EffectiveMode.ToString().ToLowerInvariant()}.");
        return true;
    }

    private async Task<bool> HandleSandboxAsync(List<string> tokens, CancellationToken ct)
    {
        if (tokens.Count == 2)
        {
            var snap = _sshManager.Snapshot;
            _ui.Info($"SSH remote-only sandbox: {(snap.RemoteOnlyProfile ? "on" : "off")}");
            return true;
        }

        if (tokens.Count > 3)
        {
            _ui.Error("Usage: /ssh sandbox [on|off]");
            return false;
        }

        if (!RequireInteractiveStateChange("sandbox"))
            return false;

        bool enabled;
        switch (tokens[2].Trim().ToLowerInvariant())
        {
            case "on" or "true" or "yes":
                enabled = true;
                break;
            case "off" or "false" or "no":
                enabled = false;
                break;
            default:
                _ui.Error("Usage: /ssh sandbox [on|off]");
                return false;
        }

        if (enabled && _isContainerSandboxActive())
        {
            _ui.Error("Cannot enable remote-only /ssh sandbox while container --sandbox is active.");
            return true;
        }

        var prev = _sshManager.Snapshot;
        var target = prev.Generation?.DisplayTarget ?? prev.StatusBarInfo?.Target ?? "ssh";
        var res = await _sshManager.SetRemoteOnlyProfileAsync(enabled, ct).ConfigureAwait(false);
        if (!res.Succeeded)
        {
            _ui.Error(res.ErrorMessage ?? "Failed to update SSH sandbox profile.");
            return true;
        }

        await _syncProfile(CancellationToken.None).ConfigureAwait(false);
        if (_recordEvent is not null)
            await _recordEvent("ssh_sandbox_changed", target, enabled ? "on" : "off", null, CancellationToken.None).ConfigureAwait(false);

        _ui.Info(enabled
            ? "SSH remote-only profile enabled (local workspace tools, skills, and sub-agents hidden)."
            : prev.State == SshConnectionState.LostLocked
                ? "SSH remote-only lock cleared and local tools restored."
                : "SSH remote-only profile disabled (local tools restored alongside SSH).");
        return true;
    }

    private async Task<bool> HandleWorkdirAsync(List<string> tokens, CancellationToken ct)
    {
        if (tokens.Count == 2)
        {
            var currentSnap = _sshManager.Snapshot;
            _ui.Info($"SSH remote workdir: {(string.IsNullOrWhiteSpace(currentSnap.RemoteWorkDirectory) ? "(remote login default)" : currentSnap.RemoteWorkDirectory)}");
            return true;
        }

        if (tokens.Count > 3)
        {
            _ui.Error("Usage: /ssh workdir [<path>|--clear]");
            return false;
        }

        if (!RequireInteractiveStateChange("workdir"))
            return false;

        var rawPath = string.Equals(tokens[2], "--clear", StringComparison.OrdinalIgnoreCase)
            ? null
            : tokens[2];
        if (rawPath is not null && TerminalSanitizer.ContainsControlOrBidi(rawPath))
        {
            _ui.Error("Remote workdir contains disallowed control or invisible characters.");
            return false;
        }

        var res = await _sshManager.SetRemoteWorkdirAsync(rawPath, ct).ConfigureAwait(false);
        if (!res.Succeeded)
        {
            _ui.Error(res.ErrorMessage ?? "Failed to update remote workdir.");
            return true;
        }

        await _syncProfile(CancellationToken.None).ConfigureAwait(false);
        if (res.Warnings is { Count: > 0 })
        {
            foreach (var warning in res.Warnings)
                _ui.Warning(warning);
        }

        var snap = _sshManager.Snapshot;
        var target = snap.Generation?.DisplayTarget ?? "ssh";
        var displayDir = string.IsNullOrWhiteSpace(snap.RemoteWorkDirectory) ? "(default)" : snap.RemoteWorkDirectory;
        if (_recordEvent is not null)
            await _recordEvent("ssh_workdir_changed", target, displayDir, null, CancellationToken.None).ConfigureAwait(false);

        _ui.Info($"SSH remote workdir: {displayDir}");
        return true;
    }

    private async Task<bool> HandleShellAsync(List<string> tokens, CancellationToken ct)
    {
        if (tokens.Count == 2)
        {
            var cur = _sshManager.Snapshot.ShellProfile.ToString().ToLowerInvariant();
            _ui.Info($"SSH exec shell profile: {cur} (applies remote workdir prefixing to ssh_exec only when 'posix').");
            return true;
        }

        if (tokens.Count > 3)
        {
            _ui.Error("Usage: /ssh shell [none|posix]");
            return false;
        }

        if (!RequireInteractiveStateChange("shell"))
            return false;

        SshShellProfile parsed;
        try
        {
            parsed = CliOptions.ParseSshShell(tokens[2]);
        }
        catch (ArgumentException ex)
        {
            _ui.Error(ex.Message);
            return false;
        }

        var res = await _sshManager.SetShellProfileAsync(parsed, ct).ConfigureAwait(false);
        if (!res.Succeeded)
        {
            _ui.Error(res.ErrorMessage ?? "Failed to update SSH shell profile.");
            return true;
        }

        await _syncProfile(CancellationToken.None).ConfigureAwait(false);
        var snap = _sshManager.Snapshot;
        var target = snap.Generation?.DisplayTarget ?? "ssh";
        if (_recordEvent is not null)
            await _recordEvent("ssh_shell_changed", target, parsed.ToString().ToLowerInvariant(), null, CancellationToken.None).ConfigureAwait(false);

        _ui.Info($"SSH exec shell profile: {parsed.ToString().ToLowerInvariant()}");
        return true;
    }

    private async Task<bool> HandlePushAsync(List<string> args, CancellationToken ct)
    {
        if (!RequireInteractiveStateChange("push"))
            return false;
        if (_gitSync is null)
        {
            _ui.Error("/ssh push is not configured in this host.");
            return false;
        }

        string? remoteDir = null;
        var headOnly = false;
        var force = false;
        var endOfOptions = false;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!endOfOptions && arg == "--")
            {
                endOfOptions = true;
                continue;
            }
            if (!endOfOptions && arg.StartsWith('-'))
            {
                switch (arg)
                {
                    case "--head-only":
                        if (headOnly) { _ui.Error("Duplicate --head-only option."); return false; }
                        headOnly = true;
                        break;
                    case "--force":
                        if (force) { _ui.Error("Duplicate --force option."); return false; }
                        force = true;
                        break;
                    default:
                        _ui.Error($"Unknown /ssh push option '{TerminalSanitizer.SanitizeSingleLine(arg, 48)}'. Usage: /ssh push [remote-dir] [--head-only] [--force]");
                        return false;
                }
                continue;
            }

            if (remoteDir is not null)
            {
                _ui.Error("Too many positional arguments. Usage: /ssh push [remote-dir] [--head-only] [--force]");
                return false;
            }
            remoteDir = arg;
        }

        var res = await _gitSync.PushAsync(new SshPushOptions(remoteDir, headOnly, force), ct).ConfigureAwait(false);
        if (res.WasCancelled)
            _ui.Info(res.Message);
        else if (!res.Succeeded)
            _ui.Error(res.Message);
        else
            _ui.Info(res.Message);
        return true;
    }

    private async Task<bool> HandlePullAsync(List<string> args, CancellationToken ct)
    {
        if (!RequireInteractiveStateChange("pull"))
            return false;
        if (_gitSync is null)
        {
            _ui.Error("/ssh pull is not configured in this host.");
            return false;
        }

        string? remoteDir = null;
        var fromInitial = false;
        var noAdvance = false;
        var forceOverwrite = false;
        string? saveDir = null;
        var endOfOptions = false;

        try
        {
            for (var i = 0; i < args.Count; i++)
            {
                var arg = args[i];
                if (!endOfOptions && arg == "--")
                {
                    endOfOptions = true;
                    continue;
                }
                if (!endOfOptions && arg.StartsWith('-'))
                {
                    if (arg == "--from-initial")
                    {
                        if (fromInitial) { _ui.Error("Duplicate --from-initial option."); return false; }
                        fromInitial = true;
                        continue;
                    }
                    if (arg == "--no-advance")
                    {
                        if (noAdvance) { _ui.Error("Duplicate --no-advance option."); return false; }
                        noAdvance = true;
                        continue;
                    }
                    if (arg == "--force-overwrite")
                    {
                        if (forceOverwrite) { _ui.Error("Duplicate --force-overwrite option."); return false; }
                        forceOverwrite = true;
                        continue;
                    }
                    if (arg == "--save")
                    {
                        if (saveDir is not null) { _ui.Error("Duplicate --save option."); return false; }
                        saveDir = RequireOptionValue(args, ref i, "--save");
                        continue;
                    }
                    if (arg.StartsWith("--save=", StringComparison.Ordinal))
                    {
                        if (saveDir is not null) { _ui.Error("Duplicate --save option."); return false; }
                        saveDir = arg["--save=".Length..];
                        if (string.IsNullOrWhiteSpace(saveDir))
                            throw new ArgumentException("--save requires a directory path.");
                        continue;
                    }

                    _ui.Error($"Unknown /ssh pull option '{TerminalSanitizer.SanitizeSingleLine(arg, 48)}'.");
                    return false;
                }

                if (remoteDir is not null)
                {
                    _ui.Error("Too many positional arguments. Usage: /ssh pull [remote-dir] [--from-initial] [--no-advance] [--force-overwrite] [--save <dir>]");
                    return false;
                }
                remoteDir = arg;
            }
        }
        catch (ArgumentException ex)
        {
            _ui.Error(ex.Message);
            return false;
        }

        var res = await _gitSync.PullAsync(
            new SshPullOptions(remoteDir, fromInitial, noAdvance, forceOverwrite, saveDir),
            ct).ConfigureAwait(false);
        if (res.WasCancelled)
            _ui.Info(res.Message);
        else if (!res.Succeeded)
            _ui.Error(res.Message);
        else
            _ui.Info(res.Message);
        return true;
    }

    private void ShowStatus()
    {
        var snap = _sshManager.Snapshot;
        var table = new Table().Border(TableBorder.Rounded).AddColumn("[dim]SSH Field[/]").AddColumn("[dim]Value[/]");
        table.AddRow("State", snap.State switch
        {
            SshConnectionState.Connected => "[green]connected[/]",
            SshConnectionState.LostLocked => "[red]lost (remote-only lock active)[/]",
            _ => "[dim]disconnected[/]",
        });
        if (snap.Generation is { } gen)
        {
            table.AddRow("Target", Markup.Escape(gen.DisplayTarget));
            table.AddRow("Endpoint", $"{Markup.Escape(TerminalSanitizer.SanitizeSingleLine(gen.Config.HostName, 128))}:{gen.Config.Port}");
            table.AddRow("User", Markup.Escape(TerminalSanitizer.SanitizeSingleLine(gen.Config.User, 64)));
            table.AddRow("Auth method", Markup.Escape(gen.AuthMethod.ToString()));
            table.AddRow("Host key", $"{Markup.Escape(gen.PinnedHostKey.KeyType)} {Markup.Escape(gen.PinnedHostKey.FingerprintSha256)}");
            table.AddRow("SFTP", gen.Session.SftpAvailable
                ? gen.Session.SftpSupportsPosixRename ? "[green]available[/] [dim](posix-rename supported)[/]" : "[green]available[/] [dim](create-new only; no posix-rename)[/]"
                : "[yellow]unavailable[/] [dim](exec-only)[/]");
        }
        else if (snap.StatusBarInfo is { } lostBar)
        {
            table.AddRow("Last target", Markup.Escape(TerminalSanitizer.SanitizeSingleLine(lostBar.Target, 128)));
        }

        table.AddRow("Access mode", snap.EffectiveMode.ToString().ToLowerInvariant() +
                                    (snap.GlobalReadOnly ? " [dim](capped by --read-only)[/]" : string.Empty));
        table.AddRow("Profile", snap.RemoteOnlyProfile ? "[cyan]remote-only (--ssh-sandbox)[/]" : "side-by-side");
        table.AddRow("Shell profile", snap.ShellProfile.ToString().ToLowerInvariant());
        table.AddRow("Remote workdir", string.IsNullOrWhiteSpace(snap.RemoteWorkDirectory)
            ? "[dim](remote login default)[/]"
            : Markup.Escape(TerminalSanitizer.SanitizeSingleLine(snap.RemoteWorkDirectory, 160)));
        if (snap.SyncedWorkspace is { } sw)
        {
            var shortSha = sw.BaseCommitSha.Length >= 12 ? sw.BaseCommitSha[..12] : sw.BaseCommitSha;
            table.AddRow("Synced workspace", $"{Markup.Escape(TerminalSanitizer.SanitizeSingleLine(sw.RemoteDir, 140))} [dim](base {Markup.Escape(shortSha)})[/]");
        }

        SpectreWidgets.WriteWidget(_ui.RenderConsole, table);
    }

    private void ShowHosts()
    {
        IReadOnlyList<SshHostAliasEntry> aliases;
        try
        {
            aliases = _configParser.ListAliases();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _ui.Error(ex.Message);
            return;
        }

        if (aliases.Count == 0)
        {
            _ui.Info($"No non-wildcard Host aliases found in {_configParser.ConfigPath}.");
            return;
        }

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("[dim]Alias[/]")
            .AddColumn("[dim]HostName[/]")
            .AddColumn("[dim]User[/]")
            .AddColumn("[dim]Port[/]")
            .AddColumn("[dim]Identity[/]")
            .AddColumn("[dim]Notes[/]");

        foreach (var entry in aliases)
        {
            var note = entry.UnsupportedDirective is null
                ? "[green]supported[/]"
                : $"[yellow]blocked: {Markup.Escape(TerminalSanitizer.SanitizeSingleLine(entry.UnsupportedDirective, 64))}[/]";
            table.AddRow(
                Markup.Escape(TerminalSanitizer.SanitizeSingleLine(entry.Alias, 64)),
                Markup.Escape(TerminalSanitizer.SanitizeSingleLine(entry.HostName ?? "-", 128)),
                Markup.Escape(TerminalSanitizer.SanitizeSingleLine(entry.User ?? "-", 64)),
                entry.Port?.ToString(CultureInfo.InvariantCulture) ?? "[dim]22[/]",
                Markup.Escape(TerminalSanitizer.SanitizeSingleLine(entry.IdentityFile ?? "-", 96)),
                note);
        }

        SpectreWidgets.WriteWidget(_ui.RenderConsole, table);
    }

    private void ShowHelp()
    {
        var table = new Table().Border(TableBorder.Rounded).AddColumn("[dim]Command[/]").AddColumn("[dim]Description[/]");
        table.AddRow("/ssh [[status]]", "Show current SSH connection, host key fingerprint, mode, and profile");
        table.AddRow("/ssh connect <target> [[opts]]", "Connect via SSH (-p/--port, -i/--key, --mode, --workdir, --shell, --sandbox, --no-agent)");
        table.AddRow("/ssh <target> [[opts]]", "Shorthand for /ssh connect <target> when <target> is not a subcommand");
        table.AddRow("/ssh disconnect | close | off", "Disconnect SSH and restore local tools if remote-only lock was active");
        table.AddRow("/ssh mode [[read-only|confirm|full]]", "Show or switch SSH tool authorization mode");
        table.AddRow("/ssh sandbox [[on|off]]", "Toggle remote-only tool profile (hides local Bash/files/skills/host Git/sub-agents)");
        table.AddRow("/ssh workdir [[<path>|--clear]]", "Show, set, or clear the starting remote working directory");
        table.AddRow("/ssh shell [[none|posix]]", "Show or switch whether ssh_exec starts in the remote workdir");
        table.AddRow("/ssh push [[<dir>]] [[--head-only]] [[--force]]", "Push local Git working tree snapshot (no commit history) to remote");
        table.AddRow("/ssh pull [[<dir>]] [[--from-initial]] [[--no-advance]] [[--force-overwrite]] [[--save <dir>]]", "Pull remote workspace changes as uncommitted local edits");
        table.AddRow("/ssh hosts", "List Host aliases from ~/.ssh/config and flag unsupported directives");
        SpectreWidgets.WriteWidget(_ui.RenderConsole, table);
    }

    /// <summary>
    /// Quote-aware tokenizer that preserves Windows backslashes inside double quotes (treating only
    /// <c>\"</c> as an escaped quote inside <c>"..."</c>, and treating <c>'...'</c> literally).
    /// </summary>
    internal static List<string> Tokenize(string input)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        var i = 0;

        while (i < input.Length)
        {
            var c = input[i];
            if (c is ' ' or '\t' or '\r' or '\n')
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
                i++;
                continue;
            }

            if (c == '\'')
            {
                inToken = true;
                i++;
                var closed = false;
                while (i < input.Length)
                {
                    if (input[i] == '\'')
                    {
                        closed = true;
                        i++;
                        break;
                    }
                    current.Append(input[i]);
                    i++;
                }
                if (!closed)
                    throw new ArgumentException("Unterminated single quote in /ssh command.");
                continue;
            }

            if (c == '"')
            {
                inToken = true;
                i++;
                var closed = false;
                while (i < input.Length)
                {
                    if (input[i] == '\\')
                    {
                        var slashCount = 0;
                        while (i < input.Length && input[i] == '\\')
                        {
                            slashCount++;
                            i++;
                        }

                        if (i < input.Length && input[i] == '"')
                        {
                            // Windows CommandLineToArgvW rule: 2N backslashes before '"' emit N
                            // backslashes and close the quote; 2N+1 emit N backslashes + literal '"'.
                            current.Append('\\', slashCount / 2);
                            if ((slashCount & 1) == 1)
                            {
                                current.Append('"');
                                i++;
                                continue;
                            }
                            closed = true;
                            i++;
                            break;
                        }

                        // Backslashes not preceding '"' are preserved verbatim (e.g. C:\Users\... or \\server\share).
                        current.Append('\\', slashCount);
                        continue;
                    }
                    if (input[i] == '"')
                    {
                        closed = true;
                        i++;
                        break;
                    }
                    current.Append(input[i]);
                    i++;
                }
                if (!closed)
                    throw new ArgumentException("Unterminated double quote in /ssh command.");
                continue;
            }

            inToken = true;
            current.Append(c);
            i++;
        }

        if (inToken)
            tokens.Add(current.ToString());

        return tokens;
    }

    internal static bool ContainsSshUriUserinfoPassword(string raw) =>
        SshUriUserinfoPasswordPattern().IsMatch(raw);

    /// <summary>
    /// Masks inline password characters in <c>ssh://user:pass@host</c> inside an interactive
    /// <c>/ssh</c> draft 1:1 with <c>*</c> so live rendering and submitted echo preserve exact
    /// cursor column coordinates while never displaying raw password characters.
    /// </summary>
    internal static string MaskSshDraftForDisplay(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        var trimmed = text.TrimStart();
        if (!IsSshSlashCommand(trimmed) || !trimmed.Contains("ssh://", StringComparison.OrdinalIgnoreCase))
            return text;

        return SshUriUserinfoPasswordPattern().Replace(text, match =>
        {
            var val = match.Value;
            var schemeEnd = val.IndexOf("://", StringComparison.Ordinal) + 3;
            var colon = val.IndexOf(':', schemeEnd);
            var at = val.LastIndexOf('@');
            if (colon < 0 || at <= colon)
                return val;
            return val[..(colon + 1)] + new string('*', at - colon - 1) + val[at..];
        });
    }

    private static string RequireOptionValue(List<string> args, ref int i, string flag)
    {
        if (i + 1 >= args.Count)
            throw new ArgumentException($"Missing value for {flag}.");
        return args[++i];
    }

    private static void SetPort(ref int? current, string value, string flag)
    {
        if (current is not null)
            throw new ArgumentException("--port may be specified only once.");
        if (!int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
            parsed < 1 || parsed > 65535)
        {
            throw new ArgumentException($"{flag} expects a port between 1 and 65535, got '{TerminalSanitizer.SanitizeSingleLine(value, 32)}'.");
        }
        current = parsed;
    }

    private static void AddKey(List<string> keys, string value, string flag)
    {
        if (string.IsNullOrWhiteSpace(value) || TerminalSanitizer.ContainsControlOrBidi(value))
            throw new ArgumentException($"{flag} requires a valid key path without control characters.");
        if (keys.Count >= SshConfigParser.MaxIdentityFiles)
            throw new ArgumentException($"Too many identity keys (maximum {SshConfigParser.MaxIdentityFiles}).");
        keys.Add(value.Trim());
    }

    private static void SetWorkdir(ref string? current, string value, string flag)
    {
        if (current is not null)
            throw new ArgumentException("--workdir may be specified only once.");
        if (string.IsNullOrWhiteSpace(value) || TerminalSanitizer.ContainsControlOrBidi(value))
            throw new ArgumentException($"{flag} requires a valid directory path without control characters.");
        current = value.Trim();
    }

    [GeneratedRegex(@"ssh://[^/\s:@]+:[^/\s@]*@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SshUriUserinfoPasswordPattern();
}
