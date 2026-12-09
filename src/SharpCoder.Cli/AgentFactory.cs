using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;
using SharpCoder.Providers;
using SharpCoder.SubAgents;

namespace SharpCoder.Cli;

/// <summary>
/// Builds the <see cref="CodingAgent"/> and <see cref="AgentSession"/> for a run, wiring the
/// provider client, tool configuration, and the UI callbacks that drive the console output.
/// </summary>
public sealed class AgentFactory : IAsyncDisposable
{
    private readonly CliOptions _options;
    private readonly ConsoleUi _ui;
    private readonly EnvironmentDigest _environmentDigest;
    private readonly Func<string?, IChatClient> _clientFactory;
    private readonly IModelCatalog _catalog;
    private readonly IToolConfirmationPrompter _confirmationPrompter;
    private readonly Func<string?> _webCredentialAccessor;
    private readonly HttpMessageHandler? _webHandler;
    private readonly string? _webBaseUrl;

    private IChatClient? _client;
    private CodingAgent? _agent;
    private AgentOptions? _agentOptions;
    private OllamaWebToolBundle? _webTools;
    private string? _webBackend;
    private string? _baseCustomInstructions;
    private string? _subAgentEnvironmentDigest;
    private string? _resolvedShell;
    private string? _resolvedModel;
    private CopilotEndpointKind? _activeEndpointKind;
    private ContainerSandbox? _sandbox;
    private HostGitTools? _hostGitTools;
    private readonly IContainerProcessRunner? _containerProcessRunner;
    private readonly IHostGitRunner? _hostGitRunner;
    private readonly Dictionary<CodingAgent, Action<SubAgentInfo>> _subAgentHandlers = new();

    /// <summary>
    /// Active model identity resolved from explicit CLI configuration or the constructed
    /// <see cref="IChatClient"/>'s <see cref="ChatClientMetadata"/>, without duplicating provider
    /// defaults in the CLI.
    /// </summary>
    internal string? ResolvedModel => _resolvedModel;

    /// <summary>Overall deadline of the startup model-list fetch (D11); tests shorten it.</summary>
    internal static TimeSpan StartupFetchTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The model-list source shared with the REPL commands, so both use one cache.</summary>
    internal IModelCatalog Catalog => _catalog;

    /// <summary>
    /// Live model settings shared with the REPL commands, <c>/config</c> and the status
    /// bar. Program sets this before <see cref="CreateAsync(AgentSession?)"/>; the factory
    /// publishes the resolved model and every later <c>/model</c> switch into it.
    /// </summary>
    internal RuntimeModelSettings? ModelSettings { get; set; }

    /// <summary>
    /// The current agent. Reads it before every turn so a <c>/model</c> switch (which
    /// rebuilds the agent) is never followed by a turn on a disposed instance.
    /// </summary>
    internal CodingAgent Agent => _agent ?? throw new InvalidOperationException("Agent has not been created yet.");

    /// <summary>CLI-only live view of sub-agent state for the status bar and /subagents.</summary>
    internal SubAgentTracker SubAgentTracker { get; } = new();

    /// <summary>
    /// Optional callback invoked for every sub-agent lifecycle transition after the tracker is
    /// updated. The CLI uses it for completion notices and session event logging.
    /// </summary>
    internal Action<SubAgentInfo, ManagedSession?>? OnSubAgentChanged { get; set; }

    /// <summary>Verbatim-tail token budget of the active agent options (0 before creation).</summary>
    internal int CompactionRetainTokens => _agentOptions?.CompactionRetainTokens ?? 0;

    /// <summary>Compaction threshold fraction of the active agent options.</summary>
    internal double CompactionThreshold => _agentOptions?.CompactionThreshold ?? ConsoleUi.DefaultCompactionThreshold;

    /// <summary>
    /// Switches the model for the rest of the process. The new client is built first so an
    /// unknown provider or missing credentials fail before anything changes; the agent is
    /// then rebuilt over the same <see cref="AgentOptions"/>, so tools, sandbox, custom
    /// instructions and callbacks are preserved. The model name itself is accepted as given:
    /// a model id the provider rejects surfaces as a provider error on the next turn.
    /// Returns <see langword="false"/> when the request names the model that is already
    /// active (compared by provider and model id, so an equivalent spelling such as a bare
    /// name under the current <c>LLM_PROVIDER</c> is a no-op) and nothing was rebuilt.
    /// </summary>
    internal async Task<bool> SwitchModelAsync(string? model, CancellationToken ct = default)
    {
        if (_agent is null || _agentOptions is null)
            throw new InvalidOperationException("Agent has not been created yet.");

        var requested = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        var newClient = _clientFactory(requested);
        var newEndpointKind = EndpointKindFor(requested);
        string? resolved;
        try
        {
            // Cancellation is honoured only up to here: nothing has been replaced yet, so the
            // caller still holds a usable agent and the spare client is released.
            ct.ThrowIfCancellationRequested();
            resolved = ResolveClientModel(newClient, requested);
        }
        catch
        {
            (newClient as IDisposable)?.Dispose();
            throw;
        }

        // The same model is a no-op, unless the Copilot catalog has since changed which endpoint it
        // is sent to (a startup fetch that failed, then a /models that succeeded): the active client
        // would otherwise stay on the wrong endpoint while the command reports "unchanged".
        if (IsSameModel(_resolvedModel, requested) && newEndpointKind == _activeEndpointKind)
        {
            (newClient as IDisposable)?.Dispose();
            return false;
        }

        // Commit point: from here the new model is live and the cancellation token is ignored,
        // so Ctrl+C cannot leave the process between two models.
        // Build the replacement before disposing the current pair: nothing after this line
        // can fail, so the REPL is never left without a usable agent.
        var newAgent = new CodingAgent(newClient, _agentOptions);
        // Subscribe the replacement BEFORE disposing the previous agent so cancellation
        // transitions of still-running children are still reported to the tracker.
        SubscribeSubAgentEvents(newAgent);
        var previousAgent = _agent;
        var previousClient = _client;

        _client = newClient;
        _agent = newAgent;
        _resolvedModel = resolved;
        _activeEndpointKind = newEndpointKind;
        _resolvedShell = newAgent.ResolvedBashShell ?? _options.Shell.ToString();
        RefreshCustomInstructions();
        ModelSettings?.SetModel(requested, resolved);

        await previousAgent.DisposeAsync().ConfigureAwait(false);
        // Unsubscribe only after disposal, matching CodingAgent.DisposeAsync semantics.
        UnsubscribeSubAgentEvents(previousAgent);
        if (previousClient is IDisposable disposable && !ReferenceEquals(disposable, newClient))
            disposable.Dispose();
        return true;
    }

    /// <summary>Sets the reasoning effort for the next turn; <see langword="null"/> is the provider default.</summary>
    internal void SetReasoning(ReasoningEffort? level)
    {
        if (_agentOptions is null)
            throw new InvalidOperationException("Agent has not been created yet.");
        _agentOptions.ReasoningEffort = level;
        ModelSettings?.SetReasoning(level);
    }

    /// <summary>
    /// Cancels and awaits every active child sub-agent and drains accepted lifecycle event writes,
    /// without clearing the CLI tracker yet. Used before a session-switch commit so a pre-commit
    /// failure never wipes tracker state prematurely.
    /// </summary>
    internal async Task QuiesceSubAgentsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var agent = _agent;
        if (agent?.ActiveSubAgentManager is { } manager)
            await manager.CancelAllAsync().ConfigureAwait(false);

        // The lifecycle observer tracks event appends globally so they can be drained even after
        // the manager has gone. Program wires that callback through SessionManager.
        if (OnSubAgentEventsDrained is { } drain)
            await drain(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Retires the active agent's sub-agent manager before a managed-session switch or shutdown:
    /// cancels and awaits every child, waits for accepted lifecycle writes, and drops the tracker's
    /// run history. The old session's lock must not be released until this has completed; otherwise
    /// a child could finish into the newly active session or into a released lock owner.
    /// </summary>
    internal async Task RetireSubAgentsForSessionSwitchAsync(CancellationToken ct = default)
    {
        await QuiesceSubAgentsAsync(ct).ConfigureAwait(false);
        SubAgentTracker.ResetRuns();
    }

    /// <summary>
    /// Optional drain for asynchronously appended sub-agent lifecycle events. Program wires this
    /// to <see cref="SessionManager.DrainPendingEventWritesAsync"/> so a session switch does not
    /// release the old lock while a started/completed row is still being written.
    /// </summary>
    internal Func<CancellationToken, Task>? OnSubAgentEventsDrained { get; set; }

    /// <summary>
    /// Prebuilt replacement <see cref="CodingAgent"/> for a two-phase session switch. Constructing
    /// the replacement before retiring children or committing <see cref="SessionManager.Active"/>
    /// guarantees that a construction failure leaves the current session and children untouched,
    /// while <see cref="Commit"/> performs an infallible swap at the exact commit boundary.
    /// </summary>
    internal sealed class PreparedAgentRebind : IAsyncDisposable
    {
        private readonly AgentFactory _factory;
        private readonly ManagedSession? _targetOrigin;
        private CodingAgent? _replacement;
        private CodingAgent? _previous;
        private bool _committed;
        private bool _housekeepingDone;

        internal PreparedAgentRebind(AgentFactory factory, CodingAgent replacement, ManagedSession? targetOrigin)
        {
            _factory = factory;
            _replacement = replacement;
            _targetOrigin = targetOrigin;
        }

        /// <summary>
        /// Atomically activates the prebuilt replacement agent and binds its lifecycle handler to
        /// <paramref name="committedOrigin"/> (or the prepared target). Infallible once reached.
        /// </summary>
        internal void Commit(ManagedSession? committedOrigin = null)
        {
            if (_committed)
                return;
            var replacement = _replacement
                              ?? throw new ObjectDisposedException(nameof(PreparedAgentRebind));
            var origin = committedOrigin
                         ?? _targetOrigin
                         ?? _factory._originSessionProvider?.Invoke()
                         ?? _factory.SubAgentOriginSession;
            _factory.SubAgentOriginSession = origin;
            _factory.SubscribeSubAgentEvents(replacement, origin);
            _previous = _factory._agent;
            _factory._agent = replacement;
            _replacement = null;
            _committed = true;
            _factory.RefreshCustomInstructions();
        }

        /// <summary>
        /// Post-commit housekeeping: disposes the previous agent, unsubscribes its events, and
        /// resets per-session run history in the tracker. Never throws.
        /// </summary>
        internal async Task FinishHousekeepingAsync()
        {
            if (!_committed || _housekeepingDone)
                return;
            _housekeepingDone = true;

            var previous = _previous;
            _previous = null;
            if (previous is not null)
            {
                try
                {
                    await previous.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Post-commit housekeeping must never invalidate an already-committed switch.
                }
                finally
                {
                    _factory.UnsubscribeSubAgentEvents(previous);
                }
            }

            _factory.SubAgentTracker.ResetRuns();
        }

        public async ValueTask DisposeAsync()
        {
            var unused = Interlocked.Exchange(ref _replacement, null);
            if (unused is not null)
            {
                try
                {
                    await unused.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort cleanup of an uncommitted replacement agent.
                }
            }
            if (_committed && !_housekeepingDone)
                await FinishHousekeepingAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds a replacement <see cref="CodingAgent"/> over the existing client and options before
    /// a session switch commits. Does not mutate <see cref="Agent"/> or retire children until
    /// <see cref="PreparedAgentRebind.Commit"/> is called.
    /// </summary>
    internal PreparedAgentRebind PrepareRebindForSession(ManagedSession? targetOrigin = null)
    {
        if (_agent is null || _agentOptions is null || _client is null)
            throw new InvalidOperationException("Agent has not been created yet.");

        var replacement = new CodingAgent(_client, _agentOptions);
        return new PreparedAgentRebind(this, replacement, targetOrigin);
    }

    /// <summary>
    /// Rebuilds the current agent over the existing client and agent options after a session
    /// switch. A fresh sub-agent manager is created lazily by the next turn, so its child tools
    /// and lifecycle events are bound to <see cref="SubAgentOriginSession"/> rather than to the
    /// session that was active before the switch.
    /// </summary>
    internal async Task RebindAgentToActiveSessionAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await using var prepared = PrepareRebindForSession(_originSessionProvider?.Invoke());
        prepared.Commit();
        await prepared.FinishHousekeepingAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Records the managed session that the current (and next rebuilt) agent belongs to. Child
    /// artifact tools and lifecycle events use this origin, so a later REPL switch cannot redirect
    /// a still-running child into the newly active session.
    /// </summary>
    internal void SetSubAgentOriginSession(ManagedSession? session)
        => SubAgentOriginSession = session;

    /// <summary>Sets the context window used by the next compaction check.</summary>
    internal void SetContextWindow(int tokens)
    {
        if (tokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(tokens));
        if (_agentOptions is null)
            throw new InvalidOperationException("Agent has not been created yet.");
        _agentOptions.MaxContextTokens = tokens;
        ModelSettings?.SetContextWindow(tokens);
    }

    /// <summary>
    /// Optional host hook wired to <see cref="AgentOptions.OnCompactionCheckpointAsync"/>. The CLI
    /// composition sets this to <c>SessionManager.WriteCompactionCheckpointAsync</c> so compaction
    /// checkpoints are written under the active session's lock.
    /// </summary>
    public Func<CompactionCheckpoint, CancellationToken, ValueTask>? CompactionCheckpointHook { get; set; }

    /// <summary>
    /// Optional CLI-only managed-session artifact/history tools. Program sets this before
    /// <see cref="CreateAsync(AgentSession?)"/>; the parent tools read the active session
    /// dynamically so REPL switches remain reflected in their paths.
    /// </summary>
    internal SessionArtifactTools? ArtifactTools { get; set; }

    /// <summary>
    /// Terminal-input ownership shared with the CLI's foreground readers. Production wires the
    /// confirmation prompter so a background sub-agent prompt fails closed instead of reading a
    /// key from the user's active prompt.
    /// </summary>
    internal InputOwnershipGate? InputOwnership { get; set; }

    /// <summary>
    /// Session that an agent created by this factory belongs to. Children started by that agent
    /// receive origin-bound artifact tools and lifecycle events for this session, so a later
    /// REPL switch cannot redirect their writes. Set by the CLI when the active session changes.
    /// </summary>
    private Func<ManagedSession?>? _originSessionProvider;

    internal ManagedSession? SubAgentOriginSession { get; set; }

    /// <summary>
    /// Resolves the currently active managed session whenever the agent is rebound after a
    /// <c>/new</c>, <c>/fork</c> or <c>/session open</c>. Program wires this to
    /// <c>() => sessions.Active</c>; when unset the explicit <see cref="SubAgentOriginSession"/>
    /// value is preserved.
    /// </summary>
    internal Func<ManagedSession?>? SubAgentOriginSessionProvider
    {
        get => _originSessionProvider;
        set
        {
            _originSessionProvider = value;
            if (value is not null)
                SubAgentOriginSession = value();
        }
    }

    /// <summary>
    /// Optional CLI-only structured user question tools (<c>ask_user</c>). Registered only when an
    /// interactive terminal is available; omitted in redirected, piped, or <c>--raw</c> runs.
    /// </summary>
    internal UserQuestionTools? QuestionTools { get; set; }

    /// <summary>
    /// Recomputes the system-prompt custom instructions before a turn. Program calls this after any
    /// REPL session switch so the model sees the current session name and artifact directory.
    /// </summary>
    internal void RefreshCustomInstructions()
    {
        if (_agentOptions is null || (ArtifactTools is null && QuestionTools is null))
            return;
        _agentOptions.CustomInstructions = ReplaceShellPlaceholder(
            ComposeCustomInstructions(_baseCustomInstructions));
    }

    /// <summary>
    /// Manually compacts <paramref name="session"/> through the active agent after refreshing
    /// custom instructions so any REPL session switch is reflected in the replayed system prompt.
    /// </summary>
    internal Task<bool> CompactAsync(AgentSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (_agent is null)
            throw new InvalidOperationException("Agent has not been created yet.");
        RefreshCustomInstructions();
        return _agent.CompactAsync(session, ct);
    }

    public AgentFactory(CliOptions options, ConsoleUi ui)
        : this(options, ui, EnvironmentDigest.CreateDefault(), ChatClientFactory.Create,
            modelCatalog: ProviderModelCatalogClient.Instance)
    {
    }

    /// <summary>Best-effort synchronous cleanup hook for <c>AppDomain.ProcessExit</c>.</summary>
    internal void DisposeSandboxSyncBestEffort() => _sandbox?.DisposeSyncBestEffort();

    /// <summary>Test seam: allows injecting a deterministic digest builder and chat client factory.</summary>
    internal AgentFactory(
        CliOptions options,
        ConsoleUi ui,
        EnvironmentDigest environmentDigest,
        Func<string?, IChatClient>? clientFactory = null,
        IToolConfirmationPrompter? confirmationPrompter = null,
        Func<string?>? webCredentialAccessor = null,
        HttpMessageHandler? webHandler = null,
        string? webBaseUrl = null,
        IContainerProcessRunner? containerProcessRunner = null,
        IHostGitRunner? hostGitRunner = null,
        IModelCatalog? modelCatalog = null)
    {
        _options = options;
        // Test seams default to "no model lists" so the existing factory tests never reach the network.
        _catalog = modelCatalog ?? NullModelCatalog.Instance;
        _ui = ui;
        _environmentDigest = environmentDigest;
        _clientFactory = clientFactory ?? ChatClientFactory.Create;
        _confirmationPrompter = confirmationPrompter
            ?? new SpectreToolConfirmationPrompter(
                ui.RenderConsole,
                ui.BeginInteractivePromptAction,
                ui.EndInteractivePromptAction,
                BuildToolAuthorizationPreviewAsync,
                () => InputOwnership);
        _webCredentialAccessor = webCredentialAccessor
            ?? (() => Environment.GetEnvironmentVariable(OllamaWebToolBundle.ApiKeyVariable));
        _webHandler = webHandler;
        _webBaseUrl = webBaseUrl;
        _containerProcessRunner = containerProcessRunner;
        _hostGitRunner = hostGitRunner;
    }

    /// <summary>Creates the chat client and agent with a fresh, in-memory session.</summary>
    public Task<(CodingAgent Agent, AgentSession Session)> CreateAsync() => CreateAsync(null);

    /// <summary>
    /// Creates the chat client and agent around an already-loaded managed session. The factory
    /// never reads a raw session file itself; <c>SessionManager</c> owns all session I/O.
    /// </summary>
    public async Task<(CodingAgent Agent, AgentSession Session)> CreateAsync(AgentSession? session)
    {
        session ??= AgentSession.Create();

        // First step (Q21c): learn what the provider offers and reject a configured model it does not
        // know, before a container is started for a configuration that cannot work. This is a
        // read-only provider call from this process, like the chat calls. It does not weaken the
        // sandbox rule: an explicit --sandbox is still started, and still fatal on failure, before the
        // client is built and before any model call.
        await CheckStartupModelAsync().ConfigureAwait(false);
        await CheckStartupSubAgentModelsAsync().ConfigureAwait(false);

        // Start the container sandbox before the provider client is constructed so a
        // missing/unhealthy Docker/Podman fails before any model call is attempted.
        if (_options.Sandbox != SandboxMode.Off)
        {
            if (!_options.EnableBash)
            {
                _ui.Warning($"--sandbox {_options.Sandbox.ToString().ToLowerInvariant()} was specified, but --bash is disabled; no container was started.");
            }
            else
            {
                _sandbox = await ContainerSandbox.StartAsync(
                    _options,
                    onStatus: _ui.Info,
                    onWarning: _ui.Warning,
                    runner: _containerProcessRunner).ConfigureAwait(false);
            }
        }

        _client = _clientFactory(_options.Model);
        _activeEndpointKind = EndpointKindFor(_options.Model);
        _resolvedModel = ResolveClientModel(_client, _options.Model);
        ModelSettings?.SetModel(_options.Model, _resolvedModel);

        // Host-side guarded Git tools are enabled only when a container sandbox is active on a
        // writable Git workspace. Inside the sandbox the container has no host credentials or PGP
        // keys; these tools run git on the host using ~/.gitconfig while always requiring one-time
        // interactive consent and disabling repo-local hooks.
        var enableHostGitTools = _sandbox is not null
            && !_options.ReadOnly
            && HostGitTools.IsGitWorkspace(_options.WorkDirectory);

        // The digest is appended under CodingAgent's "Custom Instructions" heading. It is built
        // before construction, with a placeholder token for the shell; the token is substituted
        // from CodingAgent.ResolvedBashShell afterwards. BuildSystemPrompt reads these options live
        // on every turn, so the enriched value is what the model sees.
        _baseCustomInstructions = _options.NoEnvContext
            ? null
            : _environmentDigest.Build(
                _options,
                EnvironmentDigest.ShellPlaceholder,
                _sandbox?.Info,
                containerProbe: _sandbox is null ? null : (cmd, ct) => _sandbox.RunProbeSync(cmd, 5_000, ct),
                hostGitToolsEnabled: enableHostGitTools);
        _subAgentEnvironmentDigest = _options.NoEnvContext
            ? null
            : _environmentDigest.BuildForSubAgent(
                _options,
                EnvironmentDigest.ShellPlaceholder,
                _sandbox?.Info,
                enableBash: _options.EnableBash,
                enableFileWrites: !_options.ReadOnly);
        var customInstructions = ComposeCustomInstructions(_baseCustomInstructions);

        // In Auto mode a redirected stdin/stdout means no human can answer, so prompting would
        // hang a scripted run. --confirm-tools always overrides this by choosing Always directly.
        var effectiveMode = _options.ConfirmTools == ToolConfirmationMode.Auto
                            && (Console.IsInputRedirected || Console.IsOutputRedirected)
            ? ToolConfirmationMode.Never
            : _options.ConfirmTools;
        var authorization = new ToolAuthorizationPolicy(_confirmationPrompter, effectiveMode);

        var agentOptions = new AgentOptions
        {
            WorkDirectory = _options.WorkDirectory,
            VirtualWorkDirectory = _sandbox?.WorkspaceFolder,
            MaxSteps = _options.MaxSteps,
            EnableBash = _options.EnableBash,
            EnableFileWrites = !_options.ReadOnly,
            BashShell = _options.Shell,
            BashCommandExecutor = _sandbox,
            // The CLI has no opt-out flag: $HOME assignment and destructive home paths are always
            // refused, even with --confirm-tools never / -y or an "always" confirmation answer.
            BashHomeGuard = true,
            ShowToolCallsInStream = true,
            EmitStructuredToolUpdates = true,
            ReasoningEffort = _options.ReasoningEffort,
            CustomInstructions = customInstructions,
            AuthorizeTool = authorization.AuthorizeAsync,
            ToolAuthorizationCorrelationId = "SharpCoder.Cli",
            OnCompacting = _ui.Compacting,
            OnCompacted = _ui.Compacted,
            ForceBoundedCompaction = _options.RetainTokens is not null,
            OnCompactionCheckpointAsync = CompactionCheckpointHook,
        };
        // The CLI defaults to a 1M-token window (the library keeps a conservative 100k default).
        agentOptions.MaxContextTokens = _options.ContextTokens ?? CliOptions.DefaultContextTokens;
        if (_options.RetainTokens is { } retainTokens)
            agentOptions.CompactionRetainTokens = retainTokens;
        if (_options.BashTimeoutMs is { } bashTimeoutMs)
            agentOptions.BashTimeoutMs = bashTimeoutMs;

        if (_options.SubAgents.Enabled)
        {
            var subAgentConfig = _options.SubAgents;
            var catalog = SubAgentConfigParser.BuildModelCatalog(subAgentConfig);
            var byId = subAgentConfig.Models.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
            agentOptions.SubAgents = new SubAgentOptions
            {
                MaxConcurrentSubAgents = subAgentConfig.MaxConcurrent,
                DefaultTimeout = subAgentConfig.DefaultTimeout,
                MaxTimeout = subAgentConfig.MaxTimeout,
                MaxSteps = subAgentConfig.MaxSteps,
                // The active main client is always the fallback; a fresh per-run client is
                // created for each explicit catalog selection and disposed by SubAgentManager.
                DefaultClient = null,
                ClientFactory = id => _clientFactory(byId[id].ModelName),
                AutoLoadWorkspaceInstructions = true,
                CustomInstructions = BuildSubAgentCustomInstructions(),
                ChildCustomToolsFactory = BuildChildCustomTools
            };
            foreach (var model in catalog)
                agentOptions.SubAgents.AvailableModels.Add(model);
        }

        // Web tools are independent of the selected chat provider: OLLAMA_API_KEY is the key for
        // Ollama's cloud web API. Registration is a startup decision; the credential accessor is
        // called once per invocation, so removing/rotating the variable takes effect immediately.
        if (_options.WebToolsEnabled)
        {
            var webBaseUri = ResolveWebBaseUri(_webBaseUrl);
            _webBackend = GetWebBackend(webBaseUri);
            _webTools = OllamaWebToolBundle.Create(_webCredentialAccessor, webBaseUri, _webHandler);
            foreach (var tool in _webTools.Tools)
                agentOptions.CustomTools.Add(tool);
        }

        // Session artifacts are CLI-only and never relax the workdir confinement of FileTools.
        if (ArtifactTools is not null)
        {
            foreach (var tool in ArtifactTools.Tools)
                agentOptions.CustomTools.Add(tool);
        }

        // Structured user question tools are CLI-only and omitted when non-interactive/raw.
        if (QuestionTools is not null)
        {
            foreach (var tool in QuestionTools.Tools)
                agentOptions.CustomTools.Add(tool);
        }

        // Guarded host-side Git tools (commit/push/fetch/pull) for sandboxed Git workspaces.
        if (enableHostGitTools)
        {
            _hostGitTools = new HostGitTools(
                _options.WorkDirectory,
                _sandbox?.WorkspaceFolder,
                _hostGitRunner,
                _ui.BeginInteractivePromptAction,
                _ui.EndInteractivePromptAction);
            foreach (var tool in _hostGitTools.Tools)
                agentOptions.CustomTools.Add(tool);
        }

        _agentOptions = agentOptions;
        _agent = new CodingAgent(_client, agentOptions);
        SubscribeSubAgentEvents(_agent);

        // Substitute the shell the agent actually resolved, so the model knows which command
        // syntax to emit for execute_bash_command. Falls back to the preference if bash is off.
        // RefreshCustomInstructions uses the same resolved value after REPL session switches.
        _resolvedShell = _agent.ResolvedBashShell ?? _options.Shell.ToString();
        agentOptions.CustomInstructions = ReplaceShellPlaceholder(customInstructions);
        if (agentOptions.SubAgents is { } subAgents)
            subAgents.CustomInstructions = ReplaceShellPlaceholder(subAgents.CustomInstructions);

        return (_agent, session);
    }

    private IReadOnlyList<AITool> BuildChildCustomTools(SubAgentChildContext context)
        {
            var tools = new List<AITool>();
            // Bind to the agent's origin session at child creation time. A child that outlives a
            // /session switch must never write artifacts or events into the newly active session.
            var artifacts = ArtifactTools?.ForOrigin(SubAgentOriginSession);
            if (artifacts?.Enabled == true)
            {
                var childCanWrite = context.EnableFileWrites && !_options.ReadOnly;
                foreach (var tool in childCanWrite ? artifacts.Tools : artifacts.ReadOnlyTools)
                    tools.Add(tool);
            }
            return tools;
        }

    private string? BuildSubAgentCustomInstructions()
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(_subAgentEnvironmentDigest))
            parts.Add(_subAgentEnvironmentDigest);
        if (ArtifactTools?.Enabled == true)
            parts.Add(ArtifactTools.BuildChildCustomInstructions());
        if (QuestionTools is not null)
        {
            // Never expose ask_user to sub-agents: the child prompt intentionally omits it.
        }
        return parts.Count == 0 ? null : string.Join(Environment.NewLine + Environment.NewLine, parts);
    }

    private string FormatSubAgentsConfiguration()
    {
        var sub = _options.SubAgents;
        if (!sub.Enabled)
            return "[dim]disabled[/]";

        var models = sub.Models.Count == 0
            ? "main model"
            : $"{sub.Models.Count} model{(sub.Models.Count == 1 ? string.Empty : "s")}";
        return $"[green]enabled[/] [dim]({models}, max {sub.MaxConcurrent} concurrent)[/]";
    }

    /// <summary>
    /// Creates a lifecycle handler bound to the origin of the agent generation that produced it.
    /// A late terminal transition from an old agent is therefore persisted to the old session
    /// even if the factory has already rebound to a new one.
    /// </summary>
    private Action<SubAgentInfo> CreateBoundSubAgentHandler(ManagedSession? origin)
    {
        return info =>
        {
            SubAgentTracker.OnSubAgentChanged(info);
            try
            {
                OnSubAgentChanged?.Invoke(info, origin);
            }
            catch
            {
                // A UI/event-log failure must never escape into the sub-agent runtime.
            }
        };
    }

    private void SubscribeSubAgentEvents(CodingAgent agent)
    {
        var origin = _originSessionProvider is not null
            ? _originSessionProvider()
            : SubAgentOriginSession;
        SubAgentOriginSession = origin;
        SubscribeSubAgentEvents(agent, origin);
    }

    private void SubscribeSubAgentEvents(CodingAgent agent, ManagedSession? origin)
    {
        var handler = CreateBoundSubAgentHandler(origin);
        _subAgentHandlers[agent] = handler;
        agent.SubAgentChanged += handler;
    }

    private void UnsubscribeSubAgentEvents(CodingAgent agent)
    {
        if (!_subAgentHandlers.Remove(agent, out var handler))
            return;
        agent.SubAgentChanged -= handler;
    }

    private Task<IReadOnlyList<(string Label, IReadOnlyList<string> Lines)>> BuildToolAuthorizationPreviewAsync(
        ToolAuthorizationContext context,
        CancellationToken ct) =>
        _hostGitTools is null
            ? Task.FromResult<IReadOnlyList<(string Label, IReadOnlyList<string> Lines)>>([])
            : _hostGitTools.BuildAuthorizationPreviewAsync(context, ct);

    private string? ComposeCustomInstructions(string? baseInstructions)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(baseInstructions))
            parts.Add(baseInstructions);
        if (!string.IsNullOrWhiteSpace(ArtifactTools?.CustomInstructions))
            parts.Add(ArtifactTools.CustomInstructions);
        if (!string.IsNullOrWhiteSpace(QuestionTools?.CustomInstructions))
            parts.Add(QuestionTools.CustomInstructions);
        return parts.Count == 0
            ? baseInstructions
            : string.Join(Environment.NewLine + Environment.NewLine, parts);
    }

    private string? ReplaceShellPlaceholder(string? instructions) =>
        instructions is null || _resolvedShell is null
            ? instructions
            : instructions.Replace(
                EnvironmentDigest.ShellPlaceholder, _resolvedShell, StringComparison.Ordinal);

    /// <summary>
    /// Resolves the host-selected web backend. A malformed override fails startup with an
    /// actionable message rather than silently falling back to the public endpoint.
    /// </summary>
    private static Uri ResolveWebBaseUri(string? webBaseUrl)
    {
        var raw = webBaseUrl ?? Environment.GetEnvironmentVariable(OllamaWebToolBundle.BaseUriVariable);
        if (string.IsNullOrWhiteSpace(raw)) return OllamaWebToolBundle.DefaultBaseUri;
        // Reject raw whitespace, non-HTTPS spellings, queries, fragments and noncanonical
        // authority spellings before Uri silently discards or rewrites them. The bundle performs
        // an independent component-level validation before any request can be sent.
        if (raw != raw.Trim() ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            uri.UserInfo.Length != 0 ||
            uri.GetComponents(UriComponents.UserInfo | UriComponents.Host | UriComponents.Port,
                UriFormat.UriEscaped).Contains('@', StringComparison.Ordinal) ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            // Never echo the raw environment value: it could carry user info, a query token or
            // terminal escapes. StartupErrorHints names the variable and the required URL shape.
            throw new InvalidOperationException(
                $"{OllamaWebToolBundle.BaseUriVariable} must be a canonical absolute HTTPS URL.");
        }
        return uri;
    }

    /// <summary>
    /// Derives the display authority from parsed URI components only. <c>OriginalString</c> may
    /// contain parser-discarded trailing whitespace which must never reach the configuration table.
    /// </summary>
    private static string GetWebBackend(Uri baseUri)
    {
        var host = baseUri.HostNameType == UriHostNameType.IPv6
            ? "[" + baseUri.DnsSafeHost + "]"
            : baseUri.DnsSafeHost;
        var port = baseUri.IsDefaultPort
            ? string.Empty
            : ":" + baseUri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return "https://" + host + port;
    }

    /// <summary>
    /// The Copilot endpoint a client for <paramref name="requested"/> is built with right now, or
    /// <see langword="null"/> for any other provider.
    /// </summary>
    private CopilotEndpointKind? EndpointKindFor(string? requested)
    {
        var (provider, parsed) = ChatClientFactory.ParseProviderAndModel(requested);
        var effective = parsed ?? _catalog.GetDefaultModel(provider);
        return string.IsNullOrWhiteSpace(effective) ? null : _catalog.GetCopilotEndpointKind(provider, effective);
    }

    /// <summary>
    /// Startup catalog fetch and model check (D11). Fetches the selected provider's model list with one
    /// overall deadline, warns and continues when it cannot be fetched, and throws when a fetched list
    /// proves the configured model unusable (the CLI turns that into an error, a hint and exit code 1).
    /// </summary>
    private async Task CheckStartupModelAsync()
    {
        var (provider, parsed) = ChatClientFactory.ParseProviderAndModel(_options.Model);
        if (provider is not ("copilot" or "ollama-cloud" or "ollama-local") || !_catalog.CanList(provider))
            return;

        // No model configured: the one the provider would use is checked the same way (Q21b).
        var model = parsed ?? _catalog.GetDefaultModel(provider);
        var label = provider == "copilot" ? "Copilot model catalog" : $"{provider} model list";
        var endpoint = provider == "ollama-local" ? _catalog.DescribeEndpoint(provider) : null;
        var seconds = StartupFetchTimeout.TotalSeconds.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        _ui.Info($"fetching {label}{(endpoint is null ? string.Empty : " from " + endpoint)} ({seconds} s timeout)…");

        IReadOnlyList<ProviderModelInfo> list;
        using (var deadline = new CancellationTokenSource(StartupFetchTimeout))
        {
            try
            {
                // WaitAsync as well as the token: a catalog that ignores cancellation still ends at the deadline.
                list = await _catalog.ListAsync(provider, false, deadline.Token)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var reason = deadline.IsCancellationRequested || ex is OperationCanceledException
                    ? $"timed out after {seconds} s"
                    : DescribeFetchFailure(ex);
                WarnUnchecked(provider, label, model, reason);
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(model))
            return;

        var verdict = ModelAvailability.Evaluate(provider, model, list);
        switch (verdict.Kind)
        {
            case ModelAvailabilityKind.Available:
                return;

            case ModelAvailabilityKind.Unverifiable:
                WarnUnchecked(provider, label, model, "no chat models were listed");
                return;

            case ModelAvailabilityKind.NotChat:
                throw new InvalidOperationException("model " + ModelAvailability.NotChatMessage(verdict.Model!));

            default:
                var where = provider == "copilot"
                    ? "copilot"
                    : _catalog.DescribeEndpoint(provider) is { } url ? $"{provider} ({url})" : provider;
                var closest = verdict.Closest.Count == 0 ? string.Empty : " Closest: " + string.Join(", ", verdict.Closest) + ".";
                throw new InvalidOperationException(
                    $"model '{ModelListFormatter.Clean(model)}' is not available on {where}.{closest}");
        }
    }

    /// <summary>
    /// Non-blocking startup validation of the configured sub-agent model catalog. It reuses the
    /// same <see cref="IModelCatalog"/> cache as the main-model check, so a provider fetched for
    /// the main model is not fetched again. Missing credentials, fetch failures and absent or
    /// non-chat models only warn: the main agent must always start.
    /// </summary>
    internal async Task CheckStartupSubAgentModelsAsync()
    {
        try
        {
            // An explicit --no-sub-agents must not trigger provider model-list traffic: the
            // catalog is preserved for /config save and a later opt-in, but this run will never
            // start a child.
            if (!_options.SubAgents.Enabled)
                return;

            var models = _options.SubAgents.Models;
            if (models.Count == 0)
                return;

            var health = new List<SubAgentModelHealthInfo>();
            var groups = models
                .GroupBy(m => ChatClientFactory.ParseProviderAndModel(m.ModelName).provider,
                    StringComparer.OrdinalIgnoreCase);

            // One overall budget across all providers, not one per provider: several configured
            // providers must not multiply the worst-case startup delay.
            using var overall = new CancellationTokenSource(StartupFetchTimeout);

            foreach (var group in groups)
            {
                var provider = group.Key;
                if (provider is not ("copilot" or "ollama-cloud" or "ollama-local") ||
                    !_catalog.CanList(provider))
                {
                    if (provider is "copilot" or "ollama-cloud" or "ollama-local")
                    {
                        _ui.Warning(
                            $"sub-agent model check skipped for {provider}: provider is not configured; " +
                            "configured sub-agent models are not verified.");
                        foreach (var model in group)
                            health.Add(new SubAgentModelHealthInfo(model.Id, SubAgentModelHealth.Warning,
                                "provider not configured"));
                    }
                    else
                    {
                        foreach (var model in group)
                            health.Add(new SubAgentModelHealthInfo(model.Id, SubAgentModelHealth.Unchecked,
                                "provider does not expose a model list"));
                    }
                    continue;
                }

                IReadOnlyList<ProviderModelInfo> list;
                try
                {
                    list = await _catalog.ListAsync(provider, false, overall.Token)
                        .WaitAsync(overall.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    var timedOut = overall.IsCancellationRequested || ex is OperationCanceledException;
                    var reason = timedOut
                        ? $"timed out after {StartupFetchTimeout.TotalSeconds:0.##} s"
                        : DescribeFetchFailure(ex);
                    _ui.Warning($"could not verify sub-agent models on {provider} ({reason}).");
                    foreach (var model in group)
                        health.Add(new SubAgentModelHealthInfo(model.Id,
                            SubAgentModelHealth.Unchecked, reason));
                    continue;
                }

                foreach (var model in group)
                {
                    var (_, modelId) = ChatClientFactory.ParseProviderAndModel(model.ModelName);
                    var effective = modelId ?? _catalog.GetDefaultModel(provider);
                    if (string.IsNullOrWhiteSpace(effective))
                    {
                        health.Add(new SubAgentModelHealthInfo(model.Id,
                            SubAgentModelHealth.Unchecked, "no model id"));
                        continue;
                    }

                    var verdict = ModelAvailability.Evaluate(provider, effective, list);
                    switch (verdict.Kind)
                    {
                        case ModelAvailabilityKind.Available:
                            health.Add(new SubAgentModelHealthInfo(model.Id, SubAgentModelHealth.Ok, null));
                            break;
                        case ModelAvailabilityKind.Unverifiable:
                            health.Add(new SubAgentModelHealthInfo(model.Id,
                                SubAgentModelHealth.Unchecked, "no chat models were listed"));
                            break;
                        case ModelAvailabilityKind.NotChat:
                            _ui.Warning(
                                $"sub-agent model '{model.Id}' ({ModelListFormatter.Clean(model.ModelName)}) " +
                                $"is not a chat model; {ModelAvailability.NotChatMessage(verdict.Model!)}");
                            health.Add(new SubAgentModelHealthInfo(model.Id,
                                SubAgentModelHealth.Unavailable, "not a chat model"));
                            break;
                        default:
                            _ui.Warning(
                                $"sub-agent model '{model.Id}' ({ModelListFormatter.Clean(model.ModelName)}) " +
                                $"is not available on {provider}; it will fail if used.");
                            health.Add(new SubAgentModelHealthInfo(model.Id,
                                SubAgentModelHealth.Unavailable, "not available"));
                            break;
                    }
                }
            }

            SubAgentTracker.SetModelHealth(health);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Fail open: sub-agent validation must never block main-agent startup.
            _ui.Warning($"sub-agent model validation failed: {DescribeFetchFailure(ex)}");
        }
    }

    private void WarnUnchecked(string provider, string label, string? model, string reason)
    {
        var tail = provider == "copilot" ? "; using name-based endpoint selection" : string.Empty;
        var check = string.IsNullOrWhiteSpace(model)
            ? string.Empty
            : $"; could not check that '{ModelListFormatter.Clean(model)}' is available";
        _ui.Warning($"could not fetch the {label} ({reason}){tail}{check}.");
    }

    /// <summary>A short, credential-free reason for a failed fetch; never a response body.</summary>
    private static string DescribeFetchFailure(Exception ex)
    {
        var text = ModelListFormatter.Clean(ex.Message).Trim();
        if (text.Length == 0)
            return "request failed";
        return text.Length > 100 ? text[..100] + "…" : text;
    }

    /// <summary>
    /// Derives the active model display label from an explicit <paramref name="configuredModel"/>
    /// or the constructed client's <see cref="ChatClientMetadata.DefaultModelId"/> combined with
    /// the provider parsed by <see cref="ChatClientFactory.ParseProviderAndModel"/>.
    /// </summary>
    internal static string? ResolveClientModel(IChatClient? client, string? configuredModel)
    {
        if (!string.IsNullOrWhiteSpace(configuredModel))
            return configuredModel.Trim();

        string? clientModel = null;
        try
        {
            clientModel = (client?.GetService(typeof(ChatClientMetadata)) as ChatClientMetadata)?.DefaultModelId;
        }
        catch
        {
            // Best-effort metadata lookup only; fall back cleanly if a custom client faults.
        }

        if (string.IsNullOrWhiteSpace(clientModel))
            return null;

        var (provider, _) = ChatClientFactory.ParseProviderAndModel(configuredModel);
        var trimmedModel = clientModel.Trim();
        return trimmedModel.StartsWith(provider + "/", StringComparison.OrdinalIgnoreCase)
            ? trimmedModel
            : $"{provider}/{trimmedModel}";
    }

    /// <summary>
    /// Whether a <c>/model</c> request names the model that is already active. Both sides are
    /// resolved to a provider and a model id exactly as <see cref="ChatClientFactory.Create"/>
    /// would: a recognized prefix wins, otherwise <c>LLM_PROVIDER</c> applies. The provider is
    /// compared case-insensitively (the factory lowercases it); the model id is kept as given,
    /// including any further slashes, because providers may treat ids as case-sensitive.
    /// </summary>
    internal static bool IsSameModel(string? active, string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return active is null;
        var (activeProvider, activeModel) = ChatClientFactory.ParseProviderAndModel(active);
        var (requestedProvider, requestedModel) = ChatClientFactory.ParseProviderAndModel(requested);
        return string.Equals(activeProvider, requestedProvider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(activeModel, requestedModel, StringComparison.Ordinal);
    }

    /// <summary>Prints the resolved configuration table, including managed-session details.</summary>
    public void ShowConfiguration(ManagedSessionInfo? managedSession = null) =>
        _ui.Configuration(
            model: _options.Model,
            workDirectory: _options.WorkDirectory,
            maxSteps: _options.MaxSteps,
            enableBash: _options.EnableBash,
            readOnly: _options.ReadOnly,
            noEnvContext: _options.NoEnvContext,
            confirmTools: _options.ConfirmTools,
            shell: _options.Shell,
            reasoning: _options.ReasoningEffort,
            contextTokens: _options.ContextTokens,
            managedSession: managedSession,
            resolvedShell: _agent?.ResolvedBashShell,
            compactionThreshold: _agentOptions?.CompactionThreshold,
            bashTimeoutMs: _options.BashTimeoutMs,
            bashHomeGuard: _agentOptions?.BashHomeGuard ?? true,
            webToolsEnabled: _options.WebToolsEnabled,
            webBackend: _webBackend,
            envFilePath: _options.EnvFilePath,
            envFileAppliedVariables: _options.EnvFileAppliedVariables,
            envFileSkippedVariables: _options.EnvFileSkippedVariables,
            configPath: _options.ConfigPath,
            configFileLoaded: _options.ConfigFileLoaded,
            sandbox: _sandbox?.Info,
            statusBar: _options.ShowStatusBar,
            subAgents: FormatSubAgentsConfiguration());

    public async ValueTask DisposeAsync()
    {
        if (_agent is not null)
            await _agent.DisposeAsync().ConfigureAwait(false);
        if (_sandbox is not null)
            await _sandbox.DisposeAsync().ConfigureAwait(false);
        if (_client is IDisposable disposable)
            disposable.Dispose();
        _hostGitTools?.Dispose();
        _webTools?.Dispose();
    }
}
