using System;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;
using SharpCoder.Providers;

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
    private string? _resolvedShell;
    private string? _resolvedModel;
    private CopilotEndpointKind? _activeEndpointKind;
    private ContainerSandbox? _sandbox;
    private HostGitTools? _hostGitTools;
    private readonly IContainerProcessRunner? _containerProcessRunner;
    private readonly IHostGitRunner? _hostGitRunner;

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
    /// <see cref="CreateAsync(AgentSession?)"/>; the tools read the active session dynamically so
    /// REPL switches remain reflected in their paths.
    /// </summary>
    internal SessionArtifactTools? ArtifactTools { get; set; }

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
                BuildToolAuthorizationPreviewAsync);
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
            OnCompactionCheckpointAsync = CompactionCheckpointHook,
        };
        // The CLI defaults to a 1M-token window (the library keeps a conservative 100k default).
        agentOptions.MaxContextTokens = _options.ContextTokens ?? CliOptions.DefaultContextTokens;
        if (_options.RetainTokens is { } retainTokens)
            agentOptions.CompactionRetainTokens = retainTokens;
        if (_options.BashTimeoutMs is { } bashTimeoutMs)
            agentOptions.BashTimeoutMs = bashTimeoutMs;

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

        // Substitute the shell the agent actually resolved, so the model knows which command
        // syntax to emit for execute_bash_command. Falls back to the preference if bash is off.
        // RefreshCustomInstructions uses the same resolved value after REPL session switches.
        _resolvedShell = _agent.ResolvedBashShell ?? _options.Shell.ToString();
        agentOptions.CustomInstructions = ReplaceShellPlaceholder(customInstructions);

        return (_agent, session);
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
            statusBar: _options.ShowStatusBar);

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
