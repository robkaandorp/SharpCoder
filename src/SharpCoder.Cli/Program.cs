using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Entry point for the SharpCoder.Cli command-line tool. Two modes:
/// <list type="bullet">
/// <item><c>run &lt;task&gt;</c> — execute one task, print the result, exit with a status code.</item>
/// <item><c>chat</c> (default) — an interactive session with slash commands (<c>/help</c>).</item>
/// </list>
/// </summary>
internal static class Program
{
    // CTS of the turn or cancellable slash command currently in flight, or null when idle.
    // Synchronized with _activeTurnLock so CancelKeyPress can never race CTS disposal.
    private static readonly object ActiveTurnLock = new();
    private static CancellationTokenSource? _activeTurn;
    private static CancellationTokenSource? _shutdownCts;
    private static volatile bool _externalEditorRunning;

    private static bool TryCancelActiveTurn()
    {
        lock (ActiveTurnLock)
        {
            var turn = _activeTurn;
            if (turn is null || turn.IsCancellationRequested)
                return false;
            try
            {
                turn.Cancel();
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    private static void SetActiveTurn(CancellationTokenSource? cts)
    {
        lock (ActiveTurnLock)
            _activeTurn = cts;
    }

    private static void RequestShutdown()
    {
        try
        {
            // Cancelling the shutdown CTS immediately wakes plain-input ReadReplLineAsync and
            // cancellable InputOwnershipGate waits without blocking on Console.In's lock or
            // running persistence/quiescence inside the signal handler.
            _shutdownCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Shutdown already completed.
        }
    }

    private static async Task<int> Main(string[] args)
    {
        using var shutdownCts = new CancellationTokenSource();
        _shutdownCts = shutdownCts;
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var console = AnsiConsole.Console;

        CliOptions options;
        ConfigLoadResult? config = null;
        SharpCoderHome home = new(SharpCoderHome.DefaultPath, SharpCoderHomeSource.Default);
        var preDotenvSshAuthSock = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        var preDotenvUserProfile = EnvFile.ResolvePath("~");
        var preDotenvProcessBaseline = PreDotenvProcessBaseline.Capture(Environment.CurrentDirectory);
        SharpCoderHome preDotenvHome = home;
        try
        {
            // Capture pre-dotenv SSH_AUTH_SOCK, OS user profile (~), and trusted SharpCoder home
            // BEFORE any dotenv file is loaded so .env entries can never redirect OpenSSH config,
            // default identity keys, ssh-agent, or ssh_known_hosts.
            preDotenvHome = SharpCoderHome.Resolve(args);

            // A command-line env file can supply SHARPCODER_HOME, so apply it before resolving
            // the home and loading the default YAML config. Config env files are loaded below.
            var cliEnvPath = EnvFile.FindCommandLinePath(args);
            var cliEnvFile = cliEnvPath is null ? null : EnvFile.Load(cliEnvPath);
            home = SharpCoderHome.Resolve(args);
            config = ConfigFile.LoadFromCommandLine(
                args,
                path => ConfigFile.ResolveConfigPath(path, home.Path));

            // Config values become CLI defaults; explicit command-line flags later in the array win.
            var envFile = cliEnvFile ?? ConfigFile.LoadEnvironment(args, config);
            var noSessionHistory = SharpCoderHome.IsTruthy(
                Environment.GetEnvironmentVariable(SharpCoderHome.NoSessionHistoryVariable));
            var configArgs = config?.File?.ToCliArgs() ?? Array.Empty<string>();
            var combinedArgs = configArgs.Concat(args).ToArray();
            var parsed = CliOptions.Parse(
                combinedArgs,
                Environment.GetEnvironmentVariable(OllamaWebToolBundle.ApiKeyVariable),
                envFile,
                config,
                home,
                noSessionHistory,
                Environment.GetEnvironmentVariable(SharpCoderHome.SessionRetentionDaysVariable),
                Environment.GetEnvironmentVariable(SharpCoderHome.SessionMaxCheckpointsVariable),
                explicitCliArgStartIndex: configArgs.Count);
            if (parsed is null)
            {
                SpectreWidgets.WriteTextLine(console, CliOptions.HelpText);
                return 0;
            }
            options = parsed;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or
                                       UnauthorizedAccessException or NotSupportedException or
                                       System.Security.SecurityException)
        {
            SpectreWidgets.WriteMarkupLine(console, $"[red]error:[/] {Markup.Escape(ex.Message)}");
            if (StartupErrorHints.For(ex.Message) is { } hint)
                SpectreWidgets.WriteMarkupLine(console, $"[dim]hint: {Markup.Escape(hint)}[/]");
            SpectreWidgets.WriteMarkupLine(console, "[dim]Try 'SharpCoder.Cli --help'.[/]");
            return 2;
        }

        if (options.ShowVersion)
        {
            SpectreWidgets.WriteTextLine(console, $"SharpCoder.Cli {Version}");
            return 0;
        }

        var ui = new ConsoleUi
        {
            RenderConsole = console,
            MarkdownMode = options.Markdown,
            VerboseToolResults = options.VerboseToolResults,
            DefaultBashTimeoutMs = options.BashTimeoutMs ?? new SharpCoder.AgentOptions().BashTimeoutMs,
            EnableCursorVisibility = options.HideCursor,
            StatusBarEnabled = options.ShowStatusBar,
            // Only the outer composition owns real time: each turn gets a PeriodicTimer port.
            HeartbeatFactory = new PeriodicTimerHeartbeatFactory(TurnStatusIndicator.SpinnerFrameInterval),
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ui.RestoreCursor();
        ui.ShowBanner(Version);

        // Live model settings for the whole process: startup values first, then whatever
        // /model, /reasoning and /context-window change. Read by /config, the status bar and
        // /session; never written to config.yaml unless the user runs /config save.
        var modelSettings = new RuntimeModelSettings(options);
        // One terminal-input gate for the REPL prompt, model picker, structured questions,
        // single-key confirmations and sub-agent authorization prompts. A background child may
        // never read a key that belongs to the foreground UI.
        var inputOwnership = new InputOwnershipGate();
        ui.InputOwnership = inputOwnership;
        AgentFactory? factoryRef = null;
        var configManager = new ConfigManager(
            options,
            ui,
            config,
            args,
            path => ConfigFile.ResolveConfigPath(path, home.Path),
            settings: modelSettings,
            inputOwnership: inputOwnership,
            isRemoteOnlySsh: () => factoryRef?.IsRemoteOnlySshProfile == true);
        using var sessions = new SessionManager(home, options, Version)
        {
            WarningSink = ui.Warning,
            LiveModel = () => modelSettings.Current.DisplayModel,
            LiveModelSettings = () => modelSettings.Current,
        };
        var artifactTools = new SessionArtifactTools(sessions, options);
        // Publish immutable baselines on the session-owning thread so 80 ms heartbeat repaints
        // never enumerate AgentSession.MessageHistory; live LastKnownContextTokens updates and
        // compaction summaries are folded in without locking the session.
        var statusBarCache = new StatusBarSnapshotCache();
        var pendingAttachments = new PendingAttachments();
        ui.StatusBarSnapshotProvider = statusBarCache.Current;
        ui.StagedAttachmentsProvider = () => pendingAttachments.Count;
        ui.OnCompactedSnapshotUpdate = statusBarCache.UpdateAfterCompaction;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => sessions.Dispose();
        // One key source for the line editor, model picker, and mid-turn question prompts:
        // it owns the queue of pending keys.
        var keySource = new ConsoleReplKeySource();
        static void SetTreatControlCAsInput(bool value)
        {
            try { Console.TreatControlCAsInput = value; } catch { }
        }
        static bool IsInteractiveTerminal() =>
            !Console.IsInputRedirected && !Console.IsOutputRedirected;
        Task<ExternalEditorLauncher.EditResult> OpenExternalEditorAsync(string initial, CancellationToken ct) =>
            ExternalEditorLauncher.EditAsync(
                initial,
                options.Editor,
                beforeLaunch: () => _externalEditorRunning = true,
                afterExit: () => _externalEditorRunning = false,
                cancellationToken: ct);
        var questionPrompter = new TerminalQuestionPrompter(
            ui,
            keySource,
            openEditor: OpenExternalEditorAsync,
            setTreatControlCAsInput: SetTreatControlCAsInput,
            isTerminal: IsInteractiveTerminal,
            inputOwnership: inputOwnership);
        var questionTools = new UserQuestionTools(
            questionPrompter,
            recordEvent: sessions.RecordUserQuestionAsync,
            turnCancellationSource: () => _activeTurn);
        await using var factory = new AgentFactory(options, ui)
        {
            // The manager reads its active session on every notification, so REPL switches are
            // never followed by a checkpoint written into the previous session's folder.
            CompactionCheckpointHook = sessions.WriteCompactionCheckpointAsync,
            ArtifactTools = artifactTools,
            QuestionTools = questionTools,
            ModelSettings = modelSettings,
            SessionManager = sessions,
            InputOwnership = inputOwnership,
            SubAgentOriginSessionProvider = () => sessions.Active,
            PreDotenvSshAuthSock = preDotenvSshAuthSock,
            TrustedSshHomePath = preDotenvHome.Path,
            PreDotenvUserProfile = preDotenvUserProfile,
            RequestSshCancel = () => { TryCancelActiveTurn(); },
        };
        factoryRef = factory;
        factory.OnSubAgentEventsDrained = sessions.DrainPendingEventWritesAsync;
        var attachmentCommands = new AttachmentCommandHandler(
            ui,
            pendingAttachments,
            options.WorkDirectory,
            async ct =>
            {
                var model = string.IsNullOrWhiteSpace(factory.ResolvedModel)
                    ? modelSettings.Current.DisplayModel
                    : factory.ResolvedModel;
                var info = await factory.LookupModelInfoWithListFallbackAsync(model, ct).ConfigureAwait(false);
                return (model, info);
            },
            canUseClipboard: () => ui.CanUseInteractiveReplEditor &&
                                   !Console.IsInputRedirected &&
                                   !Console.IsOutputRedirected);
        var sessionCommands = new SessionCommandHandler(
            sessions,
            ui,
            options.ContextTokens,
            artifactTools,
            compactSession: (activeSession, ct) => factory.CompactAsync(activeSession, ct),
            settings: modelSettings,
            retireSubAgents: factory.QuiesceSubAgentsAsync,
            rebindAgent: factory.RebindAgentToActiveSessionAsync,
            inputOwnership: inputOwnership,
            prepareRebind: factory.PrepareRebindForSession,
            applySessionModelSettings: async (target, isNew, ct) =>
            {
                await factory.ApplySessionModelSettingsAsync(
                    target,
                    isNew,
                    configManager.ApplySessionModelSources,
                    sessions.RecordInitialModelAsync,
                    ct).ConfigureAwait(false);
                if (!isNew)
                {
                    await factory.OffloadActiveAttachmentsAsync(
                        target.Session, factory.ResolvedModel, CancellationToken.None, origin: target).ConfigureAwait(false);
                }
            },
            onAttachmentsReset: attachmentCommands.ClearForTransition);
        var subAgentCommands = new SubAgentCommandHandler(
            ui,
            () => options.SubAgents,
            () => factory.SubAgentTracker,
            () => factory.Agent.ActiveSubAgentManager,
            isSuppressedByRemoteOnlySsh: () => factory.IsRemoteOnlySshProfile);
        // The status bar reads the live running count, staged attachments, and lock-free SSH overlay on every repaint.
        statusBarCache.RunningSubAgentsProvider = () => factory.SubAgentTracker.RunningCount;
        statusBarCache.StagedAttachmentsProvider = () => pendingAttachments.Count;
        statusBarCache.SshStatusProvider = () => factory.SshManager.CurrentStatusBarInfo;
        // Completion notices and event logging are non-blocking observers of core transitions.
        factory.OnSubAgentChanged = (info, origin) =>
        {
            ui.ShowSubAgentNotice(info);
            var write = origin is null
                ? sessions.RecordSubAgentEventAsync(info)
                : sessions.RecordSubAgentEventAsync(origin, info);
            sessions.TrackBackgroundEventWrite(write);
        };
        var modelPicker = new ModelPicker(
            ui,
            keySource,
            setTreatControlCAsInput: SetTreatControlCAsInput,
            isTerminal: IsInteractiveTerminal,
            inputOwnership: inputOwnership);
        var modelCommands = new ModelCommandHandler(
            ui,
            modelSettings,
            switchModel: factory.SwitchModelAsync,
            setReasoning: factory.SetReasoning,
            setContextWindow: tokens => factory.SetContextWindow(tokens),
            currentContextTokens: () => sessions.Active?.Session is { } live
                ? Math.Max(live.LastKnownContextTokens, live.EstimatedContextTokens)
                : 0,
            compactionThreshold: () => factory.CompactionThreshold,
            retainTokens: () => factory.CompactionRetainTokens,
            recordChange: sessions.RecordSettingsChangeAsync,
            markLive: configManager.MarkLive,
            catalog: factory.Catalog,
            picker: modelPicker,
            onModelSwitched: async (model, _) =>
            {
                await factory.OffloadActiveAttachmentsAsync(
                    sessions.Active?.Session, model, CancellationToken.None).ConfigureAwait(false);
                if (pendingAttachments.Count > 0)
                {
                    var activeModel = string.IsNullOrWhiteSpace(model) ? factory.ResolvedModel : model;
                    var modelInfo = await factory.LookupModelInfoWithListFallbackAsync(activeModel, CancellationToken.None)
                        .ConfigureAwait(false);
                    attachmentCommands.WarnIfIncompatible(activeModel, modelInfo);
                }
            });
        using var localGitRunner = new SshLocalGitRunner(preDotenvProcessBaseline);
        var sshGitSync = new SshGitSyncService(
            factory.SshManager,
            localGitRunner,
            factory.SshPrompter,
            ui,
            options.WorkDirectory,
            isContainerSandboxActive: () => factory.IsContainerSandboxActive,
            canPromptInteractive: () => ui.CanPromptInteractive && !Console.IsInputRedirected && !Console.IsOutputRedirected,
            sensitivePathsProvider: factory.BuildSshSensitivePathsContext,
            syncProfile: ct => factory.SyncSshProfileAsync(ct),
            recordEvent: (kind, target, detail, reason, ct) => sessions.RecordSshEventAsync(kind, target, detail, reason, ct));
        var sshCommands = new SshCommandHandler(
            factory.SshManager,
            factory.SshConfigParser,
            ui,
            syncProfile: ct => factory.SyncSshProfileAsync(ct),
            canPromptInteractive: () => ui.CanPromptInteractive && !Console.IsInputRedirected && !Console.IsOutputRedirected,
            isContainerSandboxActive: () => factory.IsContainerSandboxActive,
            validateResolvedConfigForContainer: factory.ValidateResolvedConfigForContainer,
            clearBlanketGrant: () => factory.SshGate?.ClearBlanketGrant(),
            recordEvent: (kind, target, detail, reason, ct) => sessions.RecordSshEventAsync(kind, target, detail, reason, ct),
            gitSync: sshGitSync);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            factory.DisposeSandboxSyncBestEffort();
            factory.DisposeSshSyncBestEffort();
        };

        ManagedSession? activeTurnOrigin = null;
        var reconciledDropIds = new HashSet<long>();
        factory.SshManager.CaptureDropOrigin = () => Volatile.Read(ref activeTurnOrigin) ?? sessions.Active;

        // Ctrl+C requests cancellation. Register BEFORE LoadOrCreateAsync / CreateAsync / --ssh
        // so startup catalog calls, container setup, or SSH TOFU/auth prompts can cancel cleanly.
        var shutdownSignalled = 0;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true; // never let the runtime kill us mid-write
            if (_externalEditorRunning)
                return; // let the foreground external editor handle Ctrl+C
            if (TryCancelActiveTurn())
            {
                ui.RestoreCursor();
                ui.Info("cancelling…");
            }
            else if (Interlocked.Exchange(ref shutdownSignalled, 1) == 0)
            {
                ui.RestoreCursor();
                ui.Info("shutting down…");
                RequestShutdown();
            }
        };

        int exitCode;
        try
        {
            AgentSession session;
            ManagedSession active;
            using (var startupCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token))
            {
                SetActiveTurn(startupCts);
                try
                {
                    // Resolve managed state before any provider credentials or clients are touched.
                    active = await sessions.LoadOrCreateAsync(startupCts.Token).ConfigureAwait(false);
                    factory.SetSubAgentOriginSession(active);
                    var restoreFromSession = active.Info.Restored || options.ForkSessionRequested;
                    var startupModelSettings = SessionModelSettings.ResolveForStartup(
                        options,
                        active.Manifest,
                        restoreFromSession);
                    (_, session) = await factory.CreateAsync(active.Session, startupModelSettings, startupCts.Token)
                        .ConfigureAwait(false);
                    configManager.ApplySessionModelSources(
                        factory.StartupModelFromSession,
                        startupModelSettings.ReasoningFromSession,
                        startupModelSettings.ContextTokensFromSession);
                    if (!active.Info.Restored &&
                        active.Manifest is not null &&
                        string.IsNullOrWhiteSpace(active.Manifest.Model) &&
                        !string.IsNullOrWhiteSpace(factory.ResolvedModel))
                    {
                        await sessions.RecordInitialModelAsync(active, factory.ResolvedModel, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    if (restoreFromSession)
                    {
                        await factory.OffloadActiveAttachmentsAsync(
                            session, factory.ResolvedModel, startupCts.Token, origin: active).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (startupCts.IsCancellationRequested || shutdownCts.IsCancellationRequested)
                {
                    SpectreWidgets.WriteBlankLine(ui.RenderConsole);
                    ui.Info("cancelled.");
                    return 130;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ui.Error(ex.Message);
                    if (StartupErrorHints.For(ex.Message) is { } hint)
                        ui.Info($"hint: {hint}");
                    return 1;
                }
                finally
                {
                    SetActiveTurn(null);
                }
            }

            if (options.SshTarget is not null &&
                factory.SshManager.Snapshot is { State: SshConnectionState.Connected, Generation: { } startupGen } startupSnap)
            {
                var sftpState = startupGen.Session.SftpAvailable ? "sftp=on" : "sftp=off";
                var detail = $"mode={startupSnap.EffectiveMode.ToString().ToLowerInvariant()}; {sftpState}; sandbox={(startupSnap.RemoteOnlyProfile ? "on" : "off")}";
                await sessions.RecordSshEventAsync(active, "ssh_connected", startupGen.DisplayTarget, detail, "startup", CancellationToken.None)
                    .ConfigureAwait(false);
            }

            factory.ShowConfiguration(active.Info);
            ui.SessionActive(active.Info, session);
            SpectreWidgets.WriteBlankLine(ui.RenderConsole);

            var startupAttachments = new List<StagedAttachment>();
            string? initialTaskText = options.Task;
            IReadOnlyList<ImageAttachment>? initialAttachments = null;
            using (var attachPreflightCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token))
            {
                SetActiveTurn(attachPreflightCts);
                try
                {
                    if (options.Attachments.Count > 0)
                    {
                        var loadErrors = new List<string>();
                        var seenPaths = new HashSet<string>(
                            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                        var remainingCount = ImageAttachmentValidation.MaxAttachmentCount;
                        var remainingBytes = ImageAttachmentValidation.MaxTotalBytes;
                        foreach (var attachPath in options.Attachments)
                        {
                            attachPreflightCts.Token.ThrowIfCancellationRequested();
                            if (string.IsNullOrWhiteSpace(attachPath))
                            {
                                loadErrors.Add("Attachment path must not be empty.");
                                continue;
                            }
                            if (TerminalSanitizer.ContainsControlOrBidi(attachPath))
                            {
                                loadErrors.Add("Attachment path must not contain control or invisible formatting characters.");
                                continue;
                            }
                            string resolvedPath;
                            try
                            {
                                resolvedPath = AttachmentInputLoader.ResolveHumanPath(attachPath, options.WorkDirectory);
                            }
                            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                            {
                                loadErrors.Add($"Invalid attachment path '{TerminalSanitizer.SanitizeSingleLine(attachPath, 160)}': {TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}");
                                continue;
                            }

                            if (!seenPaths.Add(resolvedPath))
                                continue;

                            if (remainingCount <= 0)
                            {
                                loadErrors.Add($"Too many attachments: maximum is {ImageAttachmentValidation.MaxAttachmentCount} per message.");
                                break;
                            }

                            if (AttachmentInputLoader.TryLoadResolvedFile(
                                    resolvedPath,
                                    attachPath,
                                    remainingBytes,
                                    allowSignatureOnly: false,
                                    attachPreflightCts.Token,
                                    out var loaded,
                                    out var err) &&
                                loaded is not null)
                            {
                                startupAttachments.Add(loaded);
                                remainingCount--;
                                remainingBytes -= loaded.SizeBytes;
                            }
                            else
                            {
                                loadErrors.Add(err ?? $"Could not load attachment '{TerminalSanitizer.SanitizeSingleLine(attachPath, 160)}'.");
                                if (remainingBytes <= 0)
                                    break;
                            }
                        }
                        if (loadErrors.Count > 0)
                        {
                            foreach (var err in loadErrors)
                                ui.Error(err);
                            return 1;
                        }
                    }

                    if (options.Command == Command.Run || options.Task is { Length: > 0 })
                    {
                        var prepared = await PreparePromptAttachmentsAsync(
                            factory, options, options.Task!, startupAttachments, ui, attachPreflightCts.Token)
                            .ConfigureAwait(false);
                        if (!prepared.Succeeded)
                            return 1;
                        initialTaskText = prepared.PromptText;
                        initialAttachments = prepared.Attachments;
                    }
                    else if (startupAttachments.Count > 0)
                    {
                        var activeModel = string.IsNullOrWhiteSpace(factory.ResolvedModel)
                            ? modelSettings.Current.DisplayModel
                            : factory.ResolvedModel;
                        var modelInfo = await factory.LookupModelInfoWithListFallbackAsync(activeModel, attachPreflightCts.Token)
                            .ConfigureAwait(false);
                        var compat = AttachmentInputLoader.EvaluateCompatibility(startupAttachments, modelInfo, activeModel);
                        foreach (var warning in compat.Warnings)
                            ui.Warning(warning);
                        if (!compat.IsAllowed)
                        {
                            foreach (var err in compat.Errors)
                                ui.Error(err);
                            return 1;
                        }
                        pendingAttachments.AddRange(startupAttachments);
                        ui.Info($"staged {PendingAttachments.FormatCountLabel(startupAttachments.Count)} for your first prompt.");
                    }
                }
                catch (OperationCanceledException) when (attachPreflightCts.IsCancellationRequested || shutdownCts.IsCancellationRequested)
                {
                    SpectreWidgets.WriteBlankLine(ui.RenderConsole);
                    ui.Info("cancelled.");
                    return 130;
                }
                finally
                {
                    SetActiveTurn(null);
                }
            }

            exitCode = options.Command == Command.Run
                ? await RunOnceAsync(
                        factory, options, ui, sessions, statusBarCache,
                        setActiveTurnOrigin: o => Volatile.Write(ref activeTurnOrigin, o),
                        reconciledDropIds,
                        initialTaskText!,
                        initialAttachments)
                    .ConfigureAwait(false)
                : await ChatAsync(
                        factory, options, ui, configManager, sessions, sessionCommands,
                        modelCommands, subAgentCommands, sshCommands, attachmentCommands,
                        pendingAttachments, statusBarCache, keySource,
                        setActiveTurnOrigin: o => Volatile.Write(ref activeTurnOrigin, o),
                        reconciledDropIds, initialTaskText, initialAttachments, shutdownCts.Token)
                    .ConfigureAwait(false);
        }
        finally
        {
            _shutdownCts = null;
            // Reconcile any final SSH drops, quiesce sub-agents, save latest.json, and restore cursor;
            // `await using var factory` and `using var sessions` own final resource disposal once.
            try
            {
                await ReconcileSshDropsAsync(factory, sessions, ui, statusBarCache, reconciledDropIds)
                    .ConfigureAwait(false);
            }
            catch { }
            await QuiesceForShutdownAsync(factory, sessions).ConfigureAwait(false);
            SaveLatestToDisk(ui, sessions);
            try { ui.RestoreCursor(); } catch { }
        }
        return exitCode;
    }

    private static readonly string Version = (
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Program).Assembly.GetName().Version?.ToString()
        ?? "0.0.0").Split('+')[0];

    /// <summary>
    /// Stops and joins the active sub-agent manager, then drains its lifecycle writes, so the
    /// final save includes usage that children reported while winding down.
    /// </summary>
    private static async Task QuiesceForShutdownAsync(AgentFactory factory, SessionManager sessions)
    {
        try
        {
            await factory.RetireSubAgentsForSessionSwitchAsync(CancellationToken.None).ConfigureAwait(false);
            await sessions.DrainPendingEventWritesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Shutdown must remain best-effort: the session save still happens afterwards.
        }
    }

    /// <summary>Executes a single task (the <c>run</c> command). Returns the process exit code.</summary>
    private static async Task<int> RunOnceAsync(
        AgentFactory factory,
        CliOptions options,
        ConsoleUi ui,
        SessionManager sessions,
        StatusBarSnapshotCache statusBarCache,
        Action<ManagedSession?> setActiveTurnOrigin,
        HashSet<long> reconciledDropIds,
        string taskText,
        IReadOnlyList<ImageAttachment>? attachments = null)
    {
        var hideCursor = ui.BeginCursorHiddenTurn();
        int exitCode;
        try
        {
            await ReconcileSshDropsAsync(factory, sessions, ui, statusBarCache, reconciledDropIds)
                .ConfigureAwait(false);
            factory.RefreshCustomInstructions();
            if (!ui.IsStatusBarActive)
                ShowActiveSshReminder(factory.SshManager.Snapshot, ui);
            statusBarCache.RefreshIfEligible(
                ui.IsStatusBarActive, options, sessions.Active?.Session, sessions.Active?.Info, factory.ResolvedModel,
                factory.ModelSettings);
            setActiveTurnOrigin(sessions.Active);
            try
            {
                exitCode = await ExecuteTurnAsync(factory.Agent, sessions.Active!.Session, taskText, ui, attachments)
                    .ConfigureAwait(false);
            }
            finally
            {
                setActiveTurnOrigin(null);
            }
            await ReconcileSshDropsAsync(factory, sessions, ui, statusBarCache, reconciledDropIds)
                .ConfigureAwait(false);
            ui.FlushPendingSubAgentNotices();
            // Managed per-turn saves are silent; latest.json remains loadable if the run is interrupted.
            await SaveLatestAsync(ui, sessions, options.Task).ConfigureAwait(false);
        }
        finally
        {
            ui.EndCursorHiddenTurn(hideCursor);
        }
        return exitCode;
    }

    /// <summary>The interactive REPL.</summary>
    private static async Task<int> ChatAsync(
        AgentFactory factory,
        CliOptions options,
        ConsoleUi ui,
        ConfigManager config,
        SessionManager sessions,
        SessionCommandHandler sessionCommands,
        ModelCommandHandler modelCommands,
        SubAgentCommandHandler subAgentCommands,
        SshCommandHandler sshCommands,
        AttachmentCommandHandler attachmentCommands,
        PendingAttachments pendingAttachments,
        StatusBarSnapshotCache statusBarCache,
        ConsoleReplKeySource keySource,
        Action<ManagedSession?> setActiveTurnOrigin,
        HashSet<long> reconciledDropIds,
        string? initialTaskText,
        IReadOnlyList<ImageAttachment>? initialAttachments,
        CancellationToken shutdownToken)
    {
        // Show the trailing viewport of an existing conversation so resuming looks like where
        // the user left off (suppressed automatically in --raw / redirected output and empty sessions).
        ui.ShowRecentHistory(sessions.Active?.Session);

        // A bare `chat` with an initial task runs it first, then drops into the prompt.
        if (initialTaskText is { Length: > 0 } initial)
        {
            var hideCursor = ui.BeginCursorHiddenTurn();
            try
            {
                await ReconcileSshDropsAsync(factory, sessions, ui, statusBarCache, reconciledDropIds)
                    .ConfigureAwait(false);
                factory.RefreshCustomInstructions();
                if (!ui.IsStatusBarActive)
                    ShowActiveSshReminder(factory.SshManager.Snapshot, ui);
                statusBarCache.RefreshIfEligible(
                    ui.IsStatusBarActive, options, sessions.Active?.Session, sessions.Active?.Info, factory.ResolvedModel,
                    factory.ModelSettings);
                setActiveTurnOrigin(sessions.Active);
                try
                {
                    await ExecuteTurnAsync(factory.Agent, sessions.Active!.Session, initial, ui, initialAttachments)
                        .ConfigureAwait(false);
                }
                finally
                {
                    setActiveTurnOrigin(null);
                }
                await ReconcileSshDropsAsync(factory, sessions, ui, statusBarCache, reconciledDropIds)
                    .ConfigureAwait(false);
                statusBarCache.MarkDirty();
                await SaveLatestAsync(ui, sessions, options.Task ?? initial).ConfigureAwait(false);
            }
            finally
            {
                ui.EndCursorHiddenTurn(hideCursor);
            }
        }

        ui.Info("Interactive session — /help for commands, /exit to quit.");
        SpectreWidgets.WriteBlankLine(ui.RenderConsole);

        var replHistory = new ReplHistory();
        replHistory.SeedFromSession(sessions.Active?.Session);
        var activeSessionId = sessions.Active?.Session.SessionId;
        var sshSwitchReminderPending = false;
        var inputOwnership = ui.InputOwnership;
        Task<ExternalEditorLauncher.EditResult> OpenExternalEditorAsync(string initial, CancellationToken ct) =>
            ExternalEditorLauncher.EditAsync(
                initial,
                options.Editor,
                beforeLaunch: () => _externalEditorRunning = true,
                afterExit: () => _externalEditorRunning = false,
                cancellationToken: ct);
        var interactiveReader = new InteractiveReplReader(
            ui,
            keySource,
            replHistory,
            OpenExternalEditorAsync,
            setTreatControlCAsInput: v =>
            {
                try { Console.TreatControlCAsInput = v; } catch { }
            },
            workDirectory: options.WorkDirectory,
            tryStageDroppedPaths: attachmentCommands.TryStagePathsAsync,
            tryPasteClipboardImage: attachmentCommands.TryStageClipboardImageAsync,
            onAttachmentPillRemoved: attachmentCommands.UnstageById);
        string? pendingDraft = null;

        while (!shutdownToken.IsCancellationRequested)
        {
            await ReconcileSshDropsAsync(factory, sessions, ui, statusBarCache, reconciledDropIds)
                .ConfigureAwait(false);
            statusBarCache.RefreshIfEligible(
                ui.IsStatusBarActive, options, sessions.Active?.Session, sessions.Active?.Info, factory.ResolvedModel,
                factory.ModelSettings);
            var useInteractiveEditor = ui.CanUseInteractiveReplEditor &&
                                       !Console.IsInputRedirected &&
                                       !Console.IsOutputRedirected;
            if (useInteractiveEditor)
            {
                // Prime .NET's console input mode (disables Unix ECHO/ICRNL) BEFORE printing "❯ "
                // so keystrokes arriving immediately at the prompt are not echoed by the kernel or
                // translated from CR ('\r') to LF ('\n').
                try { _ = Console.KeyAvailable; } catch { }
            }
            // Own terminal input from just before the prompt is painted until the submitted line is
            // fully rendered. Background sub-agent authorization prompts can then never steal a
            // keystroke from the prompt; completion notices are queued and flushed below.
            string? line = null;
            string? displayLine = null;
            var endedWithNewline = false;
            int? renderedRows = null;
            var readSucceeded = false;
            IDisposable? promptInputLease;
            try
            {
                promptInputLease = inputOwnership?.EnterForeground(shutdownToken);
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
            {
                break;
            }
            try
            {
                if (shutdownToken.IsCancellationRequested)
                    break;
                ui.WriteReplPrompt();
                ui.BeginReplInput();
                try
                {
                    if (useInteractiveEditor)
                    {
                        var draft = pendingDraft;
                        pendingDraft = null;
                        var result = await interactiveReader.ReadAsync(draft, shutdownToken).ConfigureAwait(false);
                        line = result.Line;
                        displayLine = result.DisplayText;
                        endedWithNewline = result.EndedWithNewline;
                        renderedRows = result.RenderedRows;
                    }
                    else
                    {
                        (line, endedWithNewline) = await ReadReplLineAsync(Console.In, shutdownToken)
                            .ConfigureAwait(false);
                        displayLine = line;
                    }
                    readSucceeded = true;
                }
                catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
                {
                    line = null;
                    readSucceeded = false;
                }
                finally
                {
                    if (readSucceeded)
                        ui.EndReplInput(line is not null, displayLine, endedWithNewline, renderedRows);
                    else
                        ui.EndReplInputNonDestructively();
                }
            }
            finally
            {
                promptInputLease?.Dispose();
            }
            ui.FlushPendingSubAgentNotices();
            if (shutdownToken.IsCancellationRequested)
                break;
            if (line is null) // Ctrl+D / empty-prompt Ctrl+C / end of redirected input
            {
                SpectreWidgets.WriteBlankLine(ui.RenderConsole);
                break;
            }

            var input = line.Trim();
            if (shutdownToken.IsCancellationRequested)
                break;
            var hideCursor = ui.BeginCursorHiddenTurn();
            try
            {
                if (input.Length == 0)
                    continue;

                // Intercept /ssh (including multiline, tab-separated, or malformed submissions)
                // BEFORE replHistory.Record and BEFORE model dispatch!
                if (SshCommandHandler.IsSshSlashCommand(input))
                {
                    var recordHistory = false;
                    await DispatchCancellableCommandAsync(ui, async token =>
                    {
                        recordHistory = await sshCommands.HandleAsync(input, token).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    if (recordHistory && !SshCommandHandler.ContainsSshUriUserinfoPassword(input))
                        replHistory.Record(input);
                    await ReconcileSshDropsAsync(factory, sessions, ui, statusBarCache, reconciledDropIds)
                        .ConfigureAwait(false);
                    statusBarCache.MarkDirty();
                    sshSwitchReminderPending = false;
                    ui.FlushPendingSubAgentNotices();
                    continue;
                }

                replHistory.Record(input);

                if (input.StartsWith('/') && !input.Contains('\n', StringComparison.Ordinal))
                {
                    if (TryParseEditCommand(input, out var editArg))
                    {
                        if (!useInteractiveEditor)
                        {
                            ui.Error("/edit requires an interactive terminal.");
                            continue;
                        }

                        ui.BeginReplInput();
                        IDisposable? editorInputLease;
                        try
                        {
                            editorInputLease = inputOwnership?.EnterForeground(shutdownToken);
                        }
                        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
                        {
                            break;
                        }
                        ExternalEditorLauncher.EditResult editResult;
                        try
                        {
                            editResult = await OpenExternalEditorAsync(
                                editArg ?? string.Empty, CancellationToken.None).ConfigureAwait(false);
                        }
                        finally
                        {
                            editorInputLease?.Dispose();
                        }
                        if (!editResult.Succeeded)
                            ui.Warning(editResult.ErrorMessage ?? "External editor failed.");
                        else if (!string.IsNullOrWhiteSpace(editResult.Content))
                            pendingDraft = editResult.Content;
                        continue;
                    }

                    if (TryParseCodeCommand(input, out var codePath))
                    {
                        await HandleCodeCommandAsync(options.WorkDirectory, codePath, ui).ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        if (await HandleSlashCommandCoreAsync(
                                    input, ui, config, sessionCommands, modelCommands, subAgentCommands, attachmentCommands)
                                .ConfigureAwait(false))
                            break;
                    }
                    finally
                    {
                        ui.FlushPendingSubAgentNotices();
                    }
                    var currentSessionId = sessions.Active?.Session.SessionId;
                    if (!string.Equals(currentSessionId, activeSessionId, StringComparison.Ordinal))
                    {
                        activeSessionId = currentSessionId;
                        replHistory.SeedFromSession(sessions.Active?.Session);
                        if (factory.SshManager.Snapshot.State != SshConnectionState.Disconnected)
                            sshSwitchReminderPending = true;
                    }
                    if (SlashCommandMayAffectStatusBar(input))
                        statusBarCache.MarkDirty();
                    continue;
                }

                // Session switches replace the active AgentSession and artifact folder; refresh
                // both before the next model turn.
                await ReconcileSshDropsAsync(factory, sessions, ui, statusBarCache, reconciledDropIds)
                    .ConfigureAwait(false);
                factory.RefreshCustomInstructions();
                var preTurnSsh = factory.SshManager.Snapshot;
                if (preTurnSsh.State != SshConnectionState.Disconnected &&
                    (sshSwitchReminderPending || !ui.IsStatusBarActive))
                {
                    ShowActiveSshReminder(preTurnSsh, ui);
                    sshSwitchReminderPending = false;
                }
                PreparedPromptAttachments preparedPrompt;
                using (var preflightCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken))
                {
                    SetActiveTurn(preflightCts);
                    try
                    {
                        preparedPrompt = await PreparePromptAttachmentsAsync(
                            factory, options, input, pendingAttachments.Snapshot(), ui, preflightCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (preflightCts.IsCancellationRequested)
                    {
                        if (!shutdownToken.IsCancellationRequested)
                        {
                            SpectreWidgets.WriteBlankLine(ui.RenderConsole);
                            ui.Info("cancelled.");
                        }
                        continue;
                    }
                    finally
                    {
                        SetActiveTurn(null);
                    }
                }
                if (!preparedPrompt.Succeeded)
                    continue;

                statusBarCache.RefreshIfEligible(
                    ui.IsStatusBarActive, options, sessions.Active?.Session, sessions.Active?.Info, factory.ResolvedModel,
                    factory.ModelSettings);
                setActiveTurnOrigin(sessions.Active);
                int turnExitCode;
                var turnProgressed = false;
                var activeSession = sessions.Active!.Session;
                try
                {
                    turnExitCode = await ExecuteTurnAsync(
                        factory.Agent,
                        activeSession,
                        preparedPrompt.PromptText,
                        ui,
                        preparedPrompt.Attachments,
                        onTurnProgressed: () => turnProgressed = true)
                        .ConfigureAwait(false);
                }
                finally
                {
                    setActiveTurnOrigin(null);
                }
                if (pendingAttachments.Count > 0 && (turnExitCode is 0 or 2 || turnProgressed))
                {
                    pendingAttachments.Clear();
                }
                await ReconcileSshDropsAsync(factory, sessions, ui, statusBarCache, reconciledDropIds)
                    .ConfigureAwait(false);
                statusBarCache.MarkDirty();
                // Managed per-turn saves are silent; /save is gone because persistence is automatic.
                await SaveLatestAsync(ui, sessions, input).ConfigureAwait(false);
            }
            finally
            {
                ui.FlushPendingSubAgentNotices();
                ui.EndCursorHiddenTurn(hideCursor);
            }
        }

        await SaveLatestAsync(ui, sessions).ConfigureAwait(false);
        return 0;
    }

    internal static async Task ReconcileSshDropsAsync(
        AgentFactory factory,
        SessionManager sessions,
        ConsoleUi ui,
        StatusBarSnapshotCache statusBarCache,
        HashSet<long> reconciledDropIds)
    {
        var notices = factory.SshManager.DrainPendingDropNotices();

        // Always verify committed profile revision against live SSH state independently of the
        // drop queue so a stale agent can never be admitted for the next turn.
        await factory.EnsureSshProfileSyncedAsync(CancellationToken.None).ConfigureAwait(false);

        if (notices.Count == 0)
            return;

        statusBarCache.MarkDirty();

        foreach (var notice in notices)
        {
            if (!reconciledDropIds.Add(notice.GenerationId))
                continue;

            var msg = notice.LockedOutLocalTools
                ? $"SSH connection to '{notice.Target}' lost ({notice.Reason}). Remote-only lock active — run /ssh disconnect or /ssh sandbox off to restore local tools."
                : $"SSH connection to '{notice.Target}' lost ({notice.Reason}).";
            ui.Warning(msg);

            if (notice.OriginSession is { } capturedOrigin)
            {
                await sessions.RecordSshEventAsync(
                    capturedOrigin,
                    "ssh_lost",
                    notice.Target,
                    notice.Reason,
                    notice.LockedOutLocalTools ? "locked" : "disconnected",
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static void ShowActiveSshReminder(SshProfileSnapshot snap, ConsoleUi ui)
    {
        if (snap.State == SshConnectionState.LostLocked)
        {
            ui.Warning("SSH connection lost — remote-only lock active until /ssh disconnect or /ssh sandbox off.");
        }
        else if (snap.State == SshConnectionState.Connected && snap.Generation is { } gen)
        {
            var mode = snap.EffectiveMode.ToString().ToLowerInvariant();
            var profile = snap.RemoteOnlyProfile ? "remote-only" : "side-by-side";
            ui.Info($"SSH active: {gen.DisplayTarget} [{mode}, {profile}]");
        }
    }

    /// <summary>Runs one agent turn with streaming output. Returns a process exit code (0 success, 1 error, 2 max steps, 130 cancelled).</summary>
    private static async Task<int> ExecuteTurnAsync(
        CodingAgent agent,
        AgentSession session,
        string input,
        ConsoleUi ui,
        IReadOnlyList<ImageAttachment>? attachments = null,
        Action? onTurnProgressed = null)
    {
        using var turnCts = new CancellationTokenSource();
        SetActiveTurn(turnCts);
        try
        {
            var sshChannel = new SshTurnChannel(sessionId: session.SessionId);
            var rawStream = onTurnProgressed is null
                ? agent.ExecuteStreamingAsync(session, input, attachments, turnCts.Token)
                : ObserveTurnProgressAsync(
                    agent.ExecuteStreamingAsync(session, input, attachments, turnCts.Token),
                    onTurnProgressed,
                    turnCts.Token);
            var stream = SshTurnStream.Wrap(
                SessionArtifactFactsStream.Wrap(rawStream, turnCts.Token),
                sshChannel,
                turnCts.Token);
            var result = await ui.RenderStreamAsync(stream, turnCts.Token).ConfigureAwait(false);
            if (result is null)
            {
                ui.Error("the agent produced no result.");
                return 1;
            }

            ui.ShowResult(result, session);
            return result.Status switch
            {
                "Success" => 0,
                "MaxStepsReached" => 2,
                _ => 1,
            };
        }
        catch (OperationCanceledException)
        {
            SpectreWidgets.WriteBlankLine(ui.RenderConsole);
            ui.Info("cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            ui.Error(ex.Message);
            return 1;
        }
        finally
        {
            SetActiveTurn(null);
        }
    }

    internal static bool TryParseEditCommand(string input, out string? initialText)
    {
        var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0 && string.Equals(parts[0], "/edit", StringComparison.OrdinalIgnoreCase))
        {
            initialText = parts.Length > 1 ? parts[1].Trim() : null;
            return true;
        }
        initialText = null;
        return false;
    }

    /// <summary>Recognizes <c>/code</c> and <c>/code &lt;path&gt;</c> (case-insensitive command).</summary>
    internal static bool TryParseCodeCommand(string input, out string? path)
    {
        var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0 && string.Equals(parts[0], "/code", StringComparison.OrdinalIgnoreCase))
        {
            path = parts.Length > 1 ? parts[1].Trim() : null;
            return true;
        }
        path = null;
        return false;
    }

    /// <summary>Handles /code [path]: opens VS Code on the workdir (host-side, even when sandboxed).</summary>
    private static async Task HandleCodeCommandAsync(string workDirectory, string? path, ConsoleUi ui)
    {
        ui.Info($"opening VS Code: {(string.IsNullOrWhiteSpace(path) ? workDirectory : path)}");
        var result = await VsCodeLauncher.LaunchAsync(workDirectory, path).ConfigureAwait(false);
        if (!result.Succeeded)
            ui.Error(result.ErrorMessage ?? "Could not open VS Code.");
    }

    /// <summary>Handles a /command. Returns true when the REPL should exit.</summary>
    private static Task<bool> HandleSlashCommandAsync(
        string input,
        ConsoleUi ui,
        ConfigManager config,
        SessionCommandHandler sessionCommands,
        ModelCommandHandler? modelCommands = null,
        SubAgentCommandHandler? subAgentCommands = null) =>
        HandleSlashCommandCoreAsync(
            input, ui, config, sessionCommands, modelCommands, subAgentCommands, attachmentCommands: null);

    private static async Task<bool> HandleSlashCommandCoreAsync(
        string input,
        ConsoleUi ui,
        ConfigManager config,
        SessionCommandHandler sessionCommands,
        ModelCommandHandler? modelCommands,
        SubAgentCommandHandler? subAgentCommands,
        AttachmentCommandHandler? attachmentCommands)
    {
        var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1].Trim() : null;

        switch (cmd)
        {
            case "/exit":
            case "/quit":
            case "/q":
                return true;

            case "/help":
                ui.ShowReplHelp();
                return false;

            case "/clear":
                ui.Clear();
                return false;

            case "/new":
                await DispatchCancellableCommandAsync(
                    ui, token => sessionCommands.HandleNewAsync(arg, token)).ConfigureAwait(false);
                return false;

            case "/fork":
                await DispatchCancellableCommandAsync(
                    ui, token => sessionCommands.HandleForkAsync(arg, token)).ConfigureAwait(false);
                return false;

            case "/compact":
                await DispatchCancellableCommandAsync(
                    ui, token => sessionCommands.HandleCompactAsync(arg, token)).ConfigureAwait(false);
                return false;

            case "/session":
                await DispatchCancellableCommandAsync(
                    ui, token => sessionCommands.HandleSessionAsync(arg, token)).ConfigureAwait(false);
                return false;

            case "/subagents":
                if (subAgentCommands is null)
                {
                    ui.Error("/subagents is not available in this session.");
                    return false;
                }
                await DispatchCancellableCommandAsync(
                    ui, token => subAgentCommands.HandleAsync(arg, token)).ConfigureAwait(false);
                return false;

            case "/model":
                await DispatchModelCommandAsync(
                    modelCommands, ui, "/model", (c, token) => c.HandleModelAsync(arg, token)).ConfigureAwait(false);
                return false;

            case "/models":
                await DispatchModelCommandAsync(
                    modelCommands, ui, "/models", (c, token) => c.HandleModelsAsync(arg, token)).ConfigureAwait(false);
                return false;

            case "/reasoning":
                await DispatchModelCommandAsync(
                    modelCommands, ui, "/reasoning", (c, token) => c.HandleReasoningAsync(arg, token)).ConfigureAwait(false);
                return false;

            case "/context-window":
                await DispatchModelCommandAsync(
                    modelCommands, ui, "/context-window", (c, token) => c.HandleContextWindowAsync(arg, token)).ConfigureAwait(false);
                return false;

            case "/attach":
                if (attachmentCommands is null)
                {
                    ui.Error("/attach is not available in this session.");
                    return false;
                }
                await DispatchCancellableCommandAsync(
                    ui, token => attachmentCommands.HandleAsync(arg, token)).ConfigureAwait(false);
                return false;

            case "/config":
                return HandleConfigCommand(arg, ui, config);

            case "/markdown":
                return HandleMarkdownCommand(arg, ui, config);

            case "/verbose":
                return HandleVerboseCommand(arg, ui, config);

            case "/statusbar":
                return HandleStatusBarCommand(arg, ui, config);

            case "/save":
                ui.Error("/save was removed — managed sessions are saved automatically; see /session");
                return false;

            default:
                ui.Error($"unknown command '{cmd}' — /help lists available commands");
                return false;
        }
    }

    /// <summary>
    /// Runs an async slash command under the REPL's active-turn cancellation slot so Ctrl+C can
    /// cancel pre-commit work without requesting process shutdown.
    /// </summary>
    private static async Task DispatchCancellableCommandAsync(
        ConsoleUi ui,
        Func<CancellationToken, Task> invoke)
    {
        using var cts = new CancellationTokenSource();
        SetActiveTurn(cts);
        try
        {
            await invoke(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            SpectreWidgets.WriteBlankLine(ui.RenderConsole);
            ui.Info("cancelled.");
        }
        finally
        {
            SetActiveTurn(null);
        }
    }

    /// <summary>
    /// Runs one model-settings command under the REPL's active-turn slot so Ctrl+C can
    /// cancel it like a turn. Without a handler (not a REPL run) the command is reported
    /// as unavailable.
    /// </summary>
    private static async Task DispatchModelCommandAsync(
        ModelCommandHandler? handler,
        ConsoleUi ui,
        string command,
        Func<ModelCommandHandler, CancellationToken, Task> invoke)
    {
        if (handler is null)
        {
            ui.Error($"{command} is not available in this session.");
            return;
        }

        await DispatchCancellableCommandAsync(ui, token => invoke(handler, token)).ConfigureAwait(false);
    }

    /// <summary>Handles /config and /config save [file].</summary>
    private static bool HandleConfigCommand(string? arg, ConsoleUi ui, ConfigManager config)
    {
        var parts = arg?.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries) ?? [];
        var verb = parts.Length > 0 ? parts[0].ToLowerInvariant() : null;
        var filename = parts.Length > 1 ? parts[1].Trim() : null;
        try
        {
            if (verb is null)
            {
                config.Show();
                return false;
            }
            if (verb == "save")
            {
                config.Save(string.IsNullOrWhiteSpace(filename) ? null : filename);
                return false;
            }
            ui.Error($"unknown /config command '{verb}' — use /config or /config save [file]");
            return false;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                                   IOException or UnauthorizedAccessException or NotSupportedException or
                                   YamlDotNet.Core.YamlException)
        {
            ui.Error(ex.Message);
            return false;
        }
    }

    /// <summary>Handles /markdown [auto|live|full|raw].</summary>
    private static bool HandleMarkdownCommand(string? arg, ConsoleUi ui, ConfigManager config)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            ui.Info($"markdown mode: {ui.MarkdownMode.ToString().ToLowerInvariant()} (auto|live|full|raw)");
            return false;
        }

        switch (arg.Trim().ToLowerInvariant())
        {
            case "auto": ui.MarkdownMode = MarkdownMode.Auto; break;
            case "live": ui.MarkdownMode = MarkdownMode.Live; break;
            case "full": ui.MarkdownMode = MarkdownMode.Full; break;
            case "raw":
            case "off":
            case "none": ui.MarkdownMode = MarkdownMode.Raw; break;
            default:
                ui.Error($"unknown markdown mode '{arg}' — use auto, live, full or raw");
                return false;
        }

        config.MarkLive("markdown");
        ui.Info($"markdown mode: {ui.MarkdownMode.ToString().ToLowerInvariant()}");
        return false;
    }

    /// <summary>Handles /verbose [on|off]: compact one-liners vs full tool-call panels.</summary>
    private static bool HandleVerboseCommand(string? arg, ConsoleUi ui, ConfigManager config)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            ui.Info($"tool display: {(ui.VerboseToolResults ? "verbose" : "compact")} (on|off)");
            return false;
        }

        switch (arg.Trim().ToLowerInvariant())
        {
            case "on" or "true" or "yes":
                ui.ToolDisplay = ToolDisplayMode.Verbose;
                break;
            case "off" or "false" or "no":
                ui.ToolDisplay = ToolDisplayMode.Compact;
                break;
            default:
                ui.Error($"unknown verbose setting '{arg}' — use on or off");
                return false;
        }

        config.MarkLive("verbose");
        ui.Info($"tool display: {(ui.VerboseToolResults ? "verbose (full panels)" : "compact (one line)")}");
        return false;
    }

    /// <summary>Handles /statusbar [on|off]: the inline status bar toggle.</summary>
    private static bool HandleStatusBarCommand(string? arg, ConsoleUi ui, ConfigManager? config)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            ui.Info($"status bar: {(ui.StatusBarEnabled ? "on" : "off")} (on|off)");
            return false;
        }

        switch (arg.Trim().ToLowerInvariant())
        {
            case "on" or "true" or "yes":
                ui.StatusBarEnabled = true;
                break;
            case "off" or "false" or "no":
                ui.StatusBarEnabled = false;
                break;
            default:
                ui.Error($"unknown status bar setting '{arg}' — use on or off");
                return false;
        }

        config?.MarkLive("status-bar");
        ui.Info($"status bar: {(ui.StatusBarEnabled ? "on" : "off")} (interactive ANSI terminals only)");
        return false;
    }

    /// <summary>
    /// Wakeable wrapper around <see cref="ReadReplLine"/> so Ctrl+C on a plain/dumb PTY immediately
    /// unblocks the REPL loop and lets <see cref="Main"/> run orderly shutdown (child quiescence,
    /// final save, lock release) without hanging on a kernel <c>read(0)</c> syscall.
    /// </summary>
    internal static async Task<(string? Line, bool EndedWithNewline)> ReadReplLineAsync(
        TextReader reader,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (cancellationToken.IsCancellationRequested)
            return (null, false);

        var readTask = Task.Run(() => ReadReplLine(reader));
        try
        {
            return await readTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (null, false);
        }
    }

    /// <summary>
    /// Reads one line from <paramref name="reader"/> while distinguishing Enter-terminated lines
    /// (<c>\n</c>, <c>\r\n</c>, or <c>\r</c>) from pending input flushed by EOF/Ctrl+D without a
    /// trailing newline.
    /// </summary>
    internal static (string? Line, bool EndedWithNewline) ReadReplLine(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        StringBuilder? sb = null;
        while (true)
        {
            var ch = reader.Read();
            if (ch == -1)
                return sb is null ? (null, false) : (sb.ToString(), false);

            if (ch == '\n')
                return (sb?.ToString() ?? string.Empty, true);

            if (ch == '\r')
            {
                if (reader.Peek() == '\n')
                    reader.Read();
                return (sb?.ToString() ?? string.Empty, true);
            }

            sb ??= new StringBuilder();
            sb.Append((char)ch);
        }
    }

    private static bool SlashCommandMayAffectStatusBar(string input)
    {
        var space = input.IndexOf(' ');
        var cmd = (space < 0 ? input : input[..space]).ToLowerInvariant();
        return cmd is "/new" or "/fork" or "/compact" or "/session" or "/statusbar" or "/markdown"
            or "/model" or "/reasoning" or "/context-window" or "/attach";
    }

    private readonly record struct PreparedPromptAttachments(
        bool Succeeded,
        string PromptText,
        IReadOnlyList<ImageAttachment>? Attachments);

    private static async IAsyncEnumerable<StreamingUpdate> ObserveTurnProgressAsync(
        IAsyncEnumerable<StreamingUpdate> source,
        Action onTurnProgressed,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var signaled = false;
        await foreach (var update in source.WithCancellation(ct).ConfigureAwait(false))
        {
            if (!signaled &&
                (update.Kind is StreamingUpdateKind.TextDelta
                    or StreamingUpdateKind.ToolCallStarted
                    or StreamingUpdateKind.ToolCallCompleted
                    or StreamingUpdateKind.RoundProgress ||
                 (update.Kind == StreamingUpdateKind.Completed &&
                  update.Result?.Status is "Success" or "MaxStepsReached")))
            {
                signaled = true;
                onTurnProgressed();
            }
            yield return update;
        }
    }

    private static async Task<PreparedPromptAttachments> PreparePromptAttachmentsAsync(
        AgentFactory factory,
        CliOptions options,
        string input,
        IReadOnlyList<StagedAttachment> preStaged,
        ConsoleUi ui,
        CancellationToken ct)
    {
        var alreadyStagedPaths = preStaged.Select(p => p.SourcePath).ToArray();
        var remainingCount = Math.Max(0, ImageAttachmentValidation.MaxAttachmentCount - preStaged.Count);
        var remainingBytes = Math.Max(0, ImageAttachmentValidation.MaxTotalBytes - preStaged.Sum(p => p.SizeBytes));

        var parsed = PromptAttachmentParser.Parse(
            input,
            options.WorkDirectory,
            alreadyStagedPaths,
            remainingCount,
            remainingBytes,
            ct);
        if (!parsed.Succeeded)
        {
            foreach (var err in parsed.Errors)
                ui.Error(err);
            return new PreparedPromptAttachments(false, input, null);
        }

        if (preStaged.Count == 0 && parsed.Attachments.Count == 0)
            return new PreparedPromptAttachments(true, input, null);

        var combined = new List<StagedAttachment>(preStaged.Count + parsed.Attachments.Count);
        combined.AddRange(preStaged);
        combined.AddRange(parsed.Attachments);

        var activeModel = string.IsNullOrWhiteSpace(factory.ResolvedModel)
            ? factory.ModelSettings?.Current.DisplayModel
            : factory.ResolvedModel;
        var modelInfo = await factory.LookupModelInfoWithListFallbackAsync(activeModel, ct).ConfigureAwait(false);
        var compat = AttachmentInputLoader.EvaluateCompatibility(combined, modelInfo, activeModel);
        foreach (var warning in compat.Warnings)
            ui.Warning(warning);
        if (!compat.IsAllowed)
        {
            foreach (var err in compat.Errors)
                ui.Error(err);
            return new PreparedPromptAttachments(false, input, null);
        }

        var images = combined.Select(a => a.Attachment).ToArray();
        return new PreparedPromptAttachments(true, parsed.PromptText, images);
    }

    /// <summary>Builds a fresh CLI-only snapshot for the inline status bar.</summary>
    internal static StatusBarSnapshot BuildStatusBarSnapshot(
        CliOptions options,
        AgentSession? session,
        ManagedSessionInfo? info,
        string? resolvedModel = null,
        RuntimeModelSettings? settings = null)
    {
        var contextTokens = session is null
            ? 0
            : Math.Max(session.LastKnownContextTokens, session.EstimatedContextTokens);
        return BuildStatusBarSnapshot(options, session, info, contextTokens, resolvedModel, settings);
    }

    /// <summary>Builds a fresh CLI-only snapshot using a precomputed context token count.</summary>
    internal static StatusBarSnapshot BuildStatusBarSnapshot(
        CliOptions options,
        AgentSession? session,
        ManagedSessionInfo? info,
        long contextTokens,
        string? resolvedModel = null,
        RuntimeModelSettings? settings = null)
    {
        _ = session;
        var provider = Environment.GetEnvironmentVariable("LLM_PROVIDER");
        var model = !string.IsNullOrWhiteSpace(resolvedModel)
            ? resolvedModel.Trim()
            : !string.IsNullOrWhiteSpace(options.Model)
                ? options.Model.Trim()
                : string.IsNullOrWhiteSpace(provider) ? "default" : provider.Trim() + "/default";
        // Live REPL settings (which /model, /reasoning and /context-window may have changed)
        // win over the startup options.
        var live = settings?.Current;
        if (live?.DisplayModel is { } liveModel && !string.IsNullOrWhiteSpace(liveModel))
            model = liveModel;
        var sessionName = info?.HistoryEnabled == true
            ? info?.Name ?? "session"
            : "ephemeral";
        return new StatusBarSnapshot(
            model,
            // With live settings a null level means "provider default" (set by /reasoning
            // default) and must win over the startup option.
            live is null
                ? options.ReasoningEffort?.ToString().ToLowerInvariant()
                : live.Reasoning?.ToString().ToLowerInvariant(),
            sessionName,
            Math.Max(0, contextTokens),
            live?.MaxContextTokens ?? options.ContextTokens ?? CliOptions.DefaultContextTokens,
            ConsoleUi.DefaultCompactionThreshold,
            // No bash tool means no container is ever started, so the bar reports host execution.
            options.EnableBash ? options.Sandbox : SandboxMode.Off);
    }

    /// <summary>
    /// Silently replaces the managed session's <c>latest.json</c> after a completed turn and
    /// appends a bounded turn event. Errors are reported through widgets but never turn a
    /// successful agent response into a crash. Finalizers pass no user input and only save state,
    /// leaving the session's recorded model unchanged because no turn ran.
    /// </summary>
    private static async Task SaveLatestAsync(
        ConsoleUi ui,
        SessionManager sessions,
        string? userInput = null)
    {
        var session = sessions.Active?.Session;
        if (session is null)
            return;
        try
        {
            await sessions.SaveLatestAsync(session, recordLiveModel: userInput is not null).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsSessionWriteError(ex))
        {
            ui.Error($"failed to save managed session: {ex.Message}");
        }

        if (userInput is not null)
        {
            // RecordTurnAsync reports its own non-fatal event I/O warnings through the UI.
            await sessions.RecordTurnAsync(session, userInput).ConfigureAwait(false);
        }
    }

    /// <summary>Synchronous variant used from the Ctrl+C handler and process-exit finalizer.</summary>
    private static void SaveLatestToDisk(ConsoleUi ui, SessionManager sessions)
    {
        var session = sessions.Active?.Session;
        if (session is null)
            return;
        try
        {
            sessions.SaveLatestAsync(session).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (IsSessionWriteError(ex))
        {
            ui.Error($"failed to save managed session: {ex.Message}");
        }
    }

    private static bool IsSessionWriteError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or
            InvalidOperationException or ArgumentException or System.Text.Json.JsonException or
            System.Security.SecurityException;
}
