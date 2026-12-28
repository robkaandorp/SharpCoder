using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;
using SharpCoder.Providers;
using SharpCoder.SubAgents;

namespace SharpCoder.Cli;

internal enum AgentCapabilityProfile
{
    LocalOnly,
    SideBySideSsh,
    RemoteOnlySsh,
    RemoteOnlyLostLocked,
}

/// <summary>
/// Builds the <see cref="CodingAgent"/> and <see cref="AgentSession"/> for a run, wiring the
/// provider client, tool configuration, and the UI callbacks that drive the console output.
/// </summary>
public sealed class AgentFactory : IAsyncDisposable
{
    private const string RemoteOnlySystemPrompt =
        """
        You are a helpful autonomous coding agent operating on a remote host over SSH.
        Local workspace tools, local bash, local skills, local workspace instructions, and sub-agents are disabled in remote-only SSH mode.
        Use the available ssh_* tools to inspect and modify the remote host as authorized by the user.
        When you are completely finished, provide a final summary of what you did.
        Some user messages and tool results end with a bracketed runtime status snapshot (local wall-clock time, elapsed duration, estimated context usage, and remaining step/timeout budget); treat it as informational timing/budget context and wrap up cleanly before hitting limits.
        """;

    private const string RemoteOnlyLostLockedSystemPrompt =
        """
        You are a helpful autonomous coding agent.
        The remote SSH connection was lost while remote-only SSH mode is active. All SSH tools and local workspace tools are locked out until the user runs `/ssh disconnect` or `/ssh sandbox off`.
        Do not attempt to access local or remote workspace files until the user reconnects or unlocks local tools.
        """;

    private sealed record LocalCapabilityBaseline(
        string WorkDirectory,
        string? VirtualWorkDirectory,
        int MaxSteps,
        bool EnableBash,
        bool EnableFileWrites,
        ShellPreference BashShell,
        Tools.ICommandExecutor? BashCommandExecutor,
        int BashTimeoutMs,
        int MaxContextTokens,
        int CompactionRetainTokens,
        bool ForceBoundedCompaction,
        ReasoningEffort? ReasoningEffort,
        SubAgentOptions? SubAgentOptions,
        HostGitTools? HostGitTools,
        string? BaseCustomInstructions,
        string? SubAgentEnvironmentDigest);

    private readonly CliOptions _options;
    private readonly ConsoleUi _ui;
    private readonly EnvironmentDigest _environmentDigest;
    private readonly Func<string?, IChatClient> _clientFactory;
    private readonly IModelCatalog _catalog;
    private readonly IToolConfirmationPrompter _confirmationPrompter;
    private readonly Func<string?> _webCredentialAccessor;
    private readonly HttpMessageHandler? _webHandler;
    private readonly string? _webBaseUrl;
    private readonly ISshTransport? _sshTransportOverride;
    private readonly SshConfigParser? _sshConfigParserOverride;
    private readonly IKnownHostsStore? _knownHostsStoreOverride;
    private readonly ISshAgentClient? _sshAgentClientOverride;
    private readonly ISshAuthPrompter? _sshPrompterOverride;

    private readonly SemaphoreSlim _profileSyncGate = new(1, 1);
    private readonly object _agentPublishLock = new();

    private IChatClient? _client;
    private CodingAgent? _agent;
    private AgentOptions? _agentOptions;
    private LocalCapabilityBaseline? _baseline;
    private AgentCapabilityProfile _activeProfile = AgentCapabilityProfile.LocalOnly;
    private long _committedProfileRevision;
    private long _clientVersion;
    private bool _liveReasoningSet;
    private ReasoningEffort? _liveReasoning;
    private int? _liveMaxContextTokens;
    private int _disposed;
    private OllamaWebToolBundle? _webTools;
    private string? _webBackend;
    private string? _baseCustomInstructions;
    private string? _subAgentEnvironmentDigest;
    private string? _resolvedShell;
    private string? _resolvedModel;
    private string? _effectiveStartupModel;
    private ReasoningEffort? _effectiveStartupReasoning;
    private int? _effectiveStartupContextTokens;
    private bool _effectiveStartupCaptured;
    private CopilotEndpointKind? _activeEndpointKind;
    private ContainerSandbox? _sandbox;
    private HostGitTools? _hostGitTools;
    private readonly IContainerProcessRunner? _containerProcessRunner;
    private readonly IHostGitRunner? _hostGitRunner;
    private readonly Dictionary<CodingAgent, Action<SubAgentInfo>> _subAgentHandlers = new();

    private SshConfigParser? _sshConfigParser;
    private IKnownHostsStore? _sshKnownHostsStore;
    private ISshAgentClient? _sshAgentClient;
    private ISshAuthPrompter? _sshPrompter;
    private SshConnectionManager? _sshManager;
    private ToolAuthorizationPolicy? _localPolicy;
    private SshAuthorizationGate? _sshGate;
    private SshTools? _sshTools;
    private ProviderModelInfo? _activeModelInfo;

    /// <summary>
    /// Active model identity resolved from explicit CLI configuration or the constructed
    /// <see cref="IChatClient"/>'s <see cref="ChatClientMetadata"/>, without duplicating provider
    /// defaults in the CLI.
    /// </summary>
    internal string? ResolvedModel => _resolvedModel;

    /// <summary>
    /// True when <see cref="CreateAsync(AgentSession?, ResolvedSessionModelSettings?, CancellationToken)"/>
    /// actually started with the resumed session's saved model (false when it used CLI/config/default
    /// or fell back because the saved model was unavailable).
    /// </summary>
    internal bool StartupModelFromSession { get; private set; }

    /// <summary>Overall deadline of the startup model-list fetch (D11); tests shorten it.</summary>
    internal static TimeSpan StartupFetchTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The model-list source shared with the REPL commands, so both use one cache.</summary>
    internal IModelCatalog Catalog => _catalog;

    /// <summary>
    /// Active managed session coordinator used for attachment offloading during compaction and
    /// <c>/model</c> switches, and for resolving per-session sub-agent <c>AdditionalImagesRoot</c>.
    /// </summary>
    internal SessionManager? SessionManager { get; set; }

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

    /// <summary>The current agent options snapshot (used by diagnostics and tests).</summary>
    internal AgentOptions? CurrentAgentOptions => _agentOptions;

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
    /// <summary>Pre-dotenv <c>SSH_AUTH_SOCK</c> captured before <c>EnvFile.Load</c>.</summary>
    internal string? PreDotenvSshAuthSock { get; set; }

    /// <summary>Pre-dotenv SharpCoder home resolved before <c>EnvFile.Load</c> for <c>ssh_known_hosts</c>.</summary>
    internal string? TrustedSshHomePath { get; set; }

    /// <summary>Pre-dotenv OS user profile (<c>~</c>) captured before <c>EnvFile.Load</c> for OpenSSH config/keys.</summary>
    internal string? PreDotenvUserProfile { get; set; }

    /// <summary>Optional interactive prompt-eligibility override for SSH prompts.</summary>
    internal Func<bool>? CanPromptSshInteractive { get; set; }

    /// <summary>Optional cancellation callback invoked when raw Ctrl+C is pressed during an SSH prompt.</summary>
    internal Action? RequestSshCancel { get; set; }

    internal SshConnectionManager SshManager => EnsureSshInitialized();
    internal SshConfigParser SshConfigParser => _sshConfigParser ?? throw new InvalidOperationException("SSH is not initialized.");
    internal IKnownHostsStore SshKnownHostsStore => _sshKnownHostsStore ?? throw new InvalidOperationException("SSH is not initialized.");
    internal SshAuthorizationGate? SshGate => _sshGate;
    internal ISshAuthPrompter SshPrompter
    {
        get
        {
            EnsureSshInitialized();
            return _sshPrompter!;
        }
    }
    internal bool IsContainerSandboxActive => _sandbox is not null || (_options.Sandbox != SandboxMode.Off && _options.EnableBash);
    internal bool IsRemoteOnlySshProfile
    {
        get
        {
            lock (_agentPublishLock)
                return _activeProfile is AgentCapabilityProfile.RemoteOnlySsh or AgentCapabilityProfile.RemoteOnlyLostLocked;
        }
    }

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
            resolved = ResolveClientModel(newClient, requested, _catalog);
        }
        catch
        {
            (newClient as IDisposable)?.Dispose();
            throw;
        }

        // Fetch catalog metadata for the target model BEFORE the no-op check and commit point,
        // honoring cancellation while the previous model is still active.
        ProviderModelInfo? newModelInfo;
        try
        {
            newModelInfo = await LookupModelInfoWithListFallbackAsync(resolved, ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            (newClient as IDisposable)?.Dispose();
            throw;
        }

        // The same model is a no-op, unless the Copilot catalog has since changed which endpoint it
        // is sent to OR refreshed capability metadata changes inspect_attachment eligibility.
        var isSameModel = IsSameModel(_resolvedModel, requested ?? resolved, _catalog) &&
                          newEndpointKind == _activeEndpointKind;
        var hasInspectToolNow = _agentOptions.CustomTools.Any(t => t.Name == AttachmentTools.InspectAttachmentToolName);
        var wantsInspectTool = ShouldRegisterAttachmentTools(IsRemoteOnlySshProfile, newModelInfo);
        if (isSameModel && hasInspectToolNow == wantsInspectTool)
        {
            (newClient as IDisposable)?.Dispose();
            if (requested is null && ModelSettings?.Current.ConfiguredModel is not null)
                ModelSettings.SetModel(null, _resolvedModel);
            return false;
        }

        // Honor cancellation while waiting for the profile gate; stop honoring it once publication begins.
        try
        {
            await _profileSyncGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            (newClient as IDisposable)?.Dispose();
            throw;
        }
        CodingAgent? previousAgent = null;
        IChatClient? previousClient = null;
        try
        {
            var sshManager = EnsureSshInitialized();
            var snapshot = sshManager.Snapshot;

            while (true)
            {
                var candidateOptions = BuildAgentOptions(
                    snapshot,
                    modelInfoOverride: newModelInfo,
                    useModelInfoOverride: true);
                var candidateAgent = new CodingAgent(newClient, candidateOptions);
                var committed = false;
                try
                {
                    lock (_agentPublishLock)
                    {
                        var published = sshManager.ReadSnapshotUnderLock(liveSnapshot =>
                        {
                            if (liveSnapshot.ProfileRevision != snapshot.ProfileRevision)
                            {
                                snapshot = liveSnapshot;
                                return false;
                            }

                            SubscribeSubAgentEvents(candidateAgent);
                            previousAgent = _agent!;
                            previousClient = _client;
                            _client = newClient;
                            _clientVersion++;
                            _agent = candidateAgent;
                            _agentOptions = candidateOptions;
                            _activeProfile = ResolveCapabilityProfile(liveSnapshot);
                            _committedProfileRevision = liveSnapshot.ProfileRevision;
                            _resolvedModel = resolved;
                            _activeModelInfo = newModelInfo;
                            _activeEndpointKind = newEndpointKind;
                            _resolvedShell = candidateAgent.ResolvedBashShell ?? _options.Shell.ToString();
                            RefreshCustomInstructionsCore(liveSnapshot);
                            ModelSettings?.SetModel(requested, resolved);
                            return true;
                        });
                        if (published)
                        {
                            committed = true;
                            break;
                        }
                    }
                }
                finally
                {
                    if (!committed)
                        await candidateAgent.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _profileSyncGate.Release();
        }

        if (previousAgent is not null)
        {
            await previousAgent.DisposeAsync().ConfigureAwait(false);
            UnsubscribeSubAgentEvents(previousAgent);
        }
        if (previousClient is IDisposable disposable && !ReferenceEquals(disposable, newClient))
            disposable.Dispose();
        return true;
    }

    /// <summary>Sets the reasoning effort for the next turn; <see langword="null"/> is the provider default.</summary>
    internal void SetReasoning(ReasoningEffort? level)
    {
        lock (_agentPublishLock)
        {
            if (_agentOptions is null)
                throw new InvalidOperationException("Agent has not been created yet.");
            _liveReasoningSet = true;
            _liveReasoning = level;
            _agentOptions.ReasoningEffort = level;
            ModelSettings?.SetReasoning(level);
        }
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
        private readonly long _expectedProfileRevision;
        private readonly long _expectedClientVersion;
        private CodingAgent? _replacement;
        private AgentOptions? _replacementOptions;
        private CodingAgent? _previous;
        private CodingAgent? _staleToDispose;
        private bool _committed;
        private bool _needsPostCommitSync;
        private bool _housekeepingDone;

        internal PreparedAgentRebind(
            AgentFactory factory,
            CodingAgent replacement,
            AgentOptions replacementOptions,
            long expectedProfileRevision,
            long expectedClientVersion,
            ManagedSession? targetOrigin)
        {
            _factory = factory;
            _replacement = replacement;
            _replacementOptions = replacementOptions;
            _expectedProfileRevision = expectedProfileRevision;
            _expectedClientVersion = expectedClientVersion;
            _targetOrigin = targetOrigin;
        }

        /// <summary>
        /// Infallibly activates the session origin and prebuilt replacement agent under
        /// <c>_agentPublishLock</c> → <c>_sshManager._snapshotLock</c>. Never constructs a new
        /// <see cref="CodingAgent"/> inside <see cref="SessionManager"/>'s post-publication callback:
        /// if the SSH profile revision or active model client changed since preparation, defers the
        /// rebuild cleanly to <see cref="FinishHousekeepingAsync"/> while immediately clearing SSH
        /// blanket grants and binding the new session origin.
        /// </summary>
        internal void Commit(ManagedSession? committedOrigin = null)
        {
            if (_committed)
                return;

            lock (_factory._agentPublishLock)
            {
                var replacement = _replacement
                                  ?? throw new ObjectDisposedException(nameof(PreparedAgentRebind));
                var replacementOptions = _replacementOptions
                                         ?? throw new ObjectDisposedException(nameof(PreparedAgentRebind));

                var origin = committedOrigin
                             ?? _targetOrigin
                             ?? _factory._originSessionProvider?.Invoke()
                             ?? _factory.SubAgentOriginSession;
                _factory.SubAgentOriginSession = origin;
                _factory._sshGate?.ClearBlanketGrant();

                var originChangedSincePrepare = !ReferenceEquals(origin, _targetOrigin);
                var sshManager = _factory._sshManager;
                var swapped = false;

                if (!originChangedSincePrepare && sshManager is not null)
                {
                    swapped = sshManager.ReadSnapshotUnderLock(liveSnapshot =>
                    {
                        if (liveSnapshot.ProfileRevision != _expectedProfileRevision ||
                            _factory._clientVersion != _expectedClientVersion)
                        {
                            return false;
                        }

                        _factory.SubscribeSubAgentEvents(replacement, origin);
                        _previous = _factory._agent;
                        _factory._agent = replacement;
                        _factory._agentOptions = replacementOptions;
                        _factory._activeProfile = ResolveCapabilityProfile(liveSnapshot);
                        _factory._committedProfileRevision = liveSnapshot.ProfileRevision;
                        _factory.RefreshCustomInstructionsCore(liveSnapshot);
                        return true;
                    });
                }
                else if (!originChangedSincePrepare && _factory._clientVersion == _expectedClientVersion)
                {
                    _factory.SubscribeSubAgentEvents(replacement, origin);
                    _previous = _factory._agent;
                    _factory._agent = replacement;
                    _factory._agentOptions = replacementOptions;
                    _factory.RefreshCustomInstructionsCore(null);
                    swapped = true;
                }

                if (!swapped)
                {
                    // Either SSH state, active model client, or target session origin (e.g. /new
                    // or /fork, where the destination folder did not exist at Prepare time) changed:
                    // keep Commit() 100% infallible and rebuild cleanly in FinishHousekeepingAsync().
                    _staleToDispose = replacement;
                    _needsPostCommitSync = true;
                }

                _replacement = null;
                _replacementOptions = null;
                _committed = true;
            }
        }

        /// <summary>
        /// Post-commit housekeeping: disposes the previous/stale agent, runs a clean profile/client
        /// rebuild if state drifted between preparation and commit, and resets tracker run history.
        /// Never throws.
        /// </summary>
        internal async Task FinishHousekeepingAsync()
        {
            if (!_committed || _housekeepingDone)
                return;
            _housekeepingDone = true;

            var stale = _staleToDispose;
            _staleToDispose = null;
            if (stale is not null)
            {
                try { await stale.DisposeAsync().ConfigureAwait(false); } catch { }
            }

            if (_needsPostCommitSync)
            {
                try
                {
                    await _factory.SyncSshProfileAsync(CancellationToken.None, forceRebuild: true)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Post-commit housekeeping must never invalidate an already-committed switch.
                }
            }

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
            _replacementOptions = null;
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
            var stale = Interlocked.Exchange(ref _staleToDispose, null);
            if (stale is not null)
            {
                try { await stale.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (_committed && !_housekeepingDone)
                await FinishHousekeepingAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds a replacement <see cref="CodingAgent"/> over the existing client and live SSH profile
    /// before a session switch commits. Does not mutate <see cref="Agent"/> or retire children until
    /// <see cref="PreparedAgentRebind.Commit"/> is called.
    /// </summary>
    internal PreparedAgentRebind PrepareRebindForSession(ManagedSession? targetOrigin = null)
    {
        lock (_agentPublishLock)
        {
            if (_agent is null || _agentOptions is null || _client is null || _baseline is null)
                throw new InvalidOperationException("Agent has not been created yet.");

            var effectivePreparedOrigin = targetOrigin
                ?? (_originSessionProvider is not null ? _originSessionProvider() : SubAgentOriginSession);
            var snapshot = _sshManager?.Snapshot;
            var options = snapshot is not null
                ? BuildAgentOptions(snapshot, effectivePreparedOrigin)
                : _agentOptions;
            var replacement = new CodingAgent(_client, options);
            return new PreparedAgentRebind(
                this,
                replacement,
                options,
                snapshot?.ProfileRevision ?? 0,
                _clientVersion,
                effectivePreparedOrigin);
        }
    }

    /// <summary>
    /// Offloads any inline image/PDF attachments in <paramref name="session"/> that are unsupported
    /// by <paramref name="modelDisplay"/> into <c>&lt;session&gt;/artifacts/attachments/</c> (or
    /// removes them with a warning in <c>--no-session-history</c> mode). Fast-exits with zero
    /// network lookups when the session contains no inline images or PDFs.
    /// </summary>
    internal async Task<AttachmentOffloadResult> OffloadActiveAttachmentsAsync(
        AgentSession? session,
        string? modelDisplay,
        CancellationToken ct = default,
        ManagedSession? origin = null)
    {
        if (session is null || SessionManager is null || !SessionAttachmentOffloader.HasAnyImageOrPdf(session))
            return AttachmentOffloadResult.Empty;

        // Capture origin BEFORE any async catalog lookup so a concurrent switch cannot redirect writes.
        var capturedOrigin = origin ?? SessionManager.Active;
        var activeModel = string.IsNullOrWhiteSpace(modelDisplay) ? _resolvedModel : modelDisplay.Trim();
        ProviderModelInfo? modelInfo = await LookupModelInfoWithListFallbackAsync(activeModel, ct)
            .ConfigureAwait(false);

        var result = await SessionAttachmentOffloader.OffloadIncompatibleAsync(
            SessionManager,
            session,
            activeModel,
            modelInfo,
            ct,
            origin: capturedOrigin).ConfigureAwait(false);

        if (result.Count > 0 || result.HasFailures)
        {
            var notice = SessionAttachmentOffloader.FormatNotice(result, activeModel);
            if (!string.IsNullOrWhiteSpace(notice))
            {
                if (result.HasFailures && result.Count == 0)
                    _ui.Error(notice);
                else
                    _ui.Warning(notice);
            }
        }

        if (result.UnknownImagesRetained)
        {
            var safeModel = SessionAttachmentOffloader.SanitizeSingleLine(activeModel, 120);
            _ui.Warning($"Could not verify vision capabilities for '{(safeModel.Length == 0 ? "active model" : safeModel)}'; standard images were kept inline.");
        }

        return result;
    }

    /// <summary>
    /// Looks up model capability metadata with a hard timeout (<c>WaitAsync</c>). When a detailed
    /// lookup (such as Ollama <c>/api/show</c>) fails, falls back to the cached provider list so
    /// list-level evidence (e.g., <c>SupportsVision == false</c>) is never discarded.
    /// </summary>
    internal async Task<ProviderModelInfo?> LookupModelInfoWithListFallbackAsync(string? activeModel, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(activeModel))
            return null;

        var (provider, modelId) = _catalog.ParseProviderAndModel(activeModel);
        if (string.IsNullOrWhiteSpace(provider) || !_catalog.CanList(provider))
            return null;

        modelId ??= _catalog.GetDefaultModel(provider);
        if (string.IsNullOrWhiteSpace(modelId))
            return null;

        try
        {
            using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lookupCts.CancelAfter(ModelCommandHandler.LookupTimeout);
            return await _catalog.GetAsync(provider, modelId, refresh: false, lookupCts.Token)
                .WaitAsync(ModelCommandHandler.LookupTimeout, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall back to list-level capabilities (e.g. Ollama /api/tags when /api/show fails).
            try
            {
                using var listCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                listCts.CancelAfter(ModelCommandHandler.LookupTimeout);
                var list = await _catalog.ListAsync(provider, refresh: false, listCts.Token)
                    .WaitAsync(ModelCommandHandler.LookupTimeout, ct)
                    .ConfigureAwait(false);
                return ProviderModelInfo.Find(list, provider, modelId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Checks live SSH profile revision independently of the drop notification queue and rebuilds
    /// the active agent if the committed revision lags behind <see cref="SshConnectionManager"/>.
    /// </summary>
    internal Task EnsureSshProfileSyncedAsync(CancellationToken ct = default)
    {
        if (_sshManager is null || _agent is null || _baseline is null)
            return Task.CompletedTask;
        var liveRev = _sshManager.Snapshot.ProfileRevision;
        long committedRev;
        lock (_agentPublishLock)
            committedRev = _committedProfileRevision;
        return liveRev == committedRev
            ? Task.CompletedTask
            : SyncSshProfileAsync(ct);
    }

    /// <summary>
    /// Synchronizes the active <see cref="CodingAgent"/> and <see cref="AgentOptions"/> with the
    /// current <see cref="SshConnectionManager.Snapshot"/>. Retires any running local sub-agents
    /// BEFORE entering remote-only mode, and publishes atomically under
    /// <c>_agentPublishLock</c> → <c>_sshManager._snapshotLock</c>.
    /// </summary>
    internal async Task SyncSshProfileAsync(CancellationToken ct = default, bool forceRebuild = false)
    {
        if (_agent is null || _agentOptions is null || _client is null || _baseline is null)
            return;

        await _profileSyncGate.WaitAsync(ct).ConfigureAwait(false);
        CodingAgent? previousAgent = null;
        try
        {
            var sshManager = EnsureSshInitialized();
            var snapshot = sshManager.Snapshot;
            var targetProfile = ResolveCapabilityProfile(snapshot);

            if (targetProfile is AgentCapabilityProfile.RemoteOnlySsh or AgentCapabilityProfile.RemoteOnlyLostLocked)
            {
                // Retire and drain running sub-agents BEFORE swapping into remote-only mode!
                await RetireSubAgentsForSessionSwitchAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (snapshot.State != SshConnectionState.Connected || snapshot.EffectiveMode != SshAccessMode.Full)
                _sshGate?.ClearBlanketGrant();

            while (true)
            {
                IChatClient clientForBuild;
                long clientVersionForBuild;
                lock (_agentPublishLock)
                {
                    clientForBuild = _client!;
                    clientVersionForBuild = _clientVersion;
                }

                var candidateOptions = BuildAgentOptions(snapshot);
                var candidateAgent = new CodingAgent(clientForBuild, candidateOptions);
                var committed = false;
                var retryNeeded = false;
                try
                {
                    lock (_agentPublishLock)
                    {
                        if (_clientVersion != clientVersionForBuild)
                        {
                            retryNeeded = true;
                        }
                        else
                        {
                            var status = sshManager.ReadSnapshotUnderLock(liveSnapshot =>
                            {
                                if (liveSnapshot.ProfileRevision != snapshot.ProfileRevision)
                                {
                                    snapshot = liveSnapshot;
                                    targetProfile = ResolveCapabilityProfile(liveSnapshot);
                                    return 1; // retry
                                }

                                if (!forceRebuild &&
                                    _committedProfileRevision == liveSnapshot.ProfileRevision &&
                                    _activeProfile == targetProfile &&
                                    _agent is not null)
                                {
                                    RefreshCustomInstructionsCore(liveSnapshot);
                                    return 2; // already up to date
                                }

                                previousAgent = _agent;
                                SubscribeSubAgentEvents(candidateAgent);
                                _agent = candidateAgent;
                                _agentOptions = candidateOptions;
                                _activeProfile = targetProfile;
                                _committedProfileRevision = liveSnapshot.ProfileRevision;
                                RefreshCustomInstructionsCore(liveSnapshot);
                                return 0; // committed
                            });

                            if (status == 0)
                                committed = true;
                            else if (status == 1)
                                retryNeeded = true;
                        }
                    }
                }
                finally
                {
                    if (!committed)
                        await candidateAgent.DisposeAsync().ConfigureAwait(false);
                }

                if (!retryNeeded)
                    break;
            }
        }
        finally
        {
            _profileSyncGate.Release();
        }

        if (previousAgent is not null)
        {
            try { await previousAgent.DisposeAsync().ConfigureAwait(false); } catch { }
            UnsubscribeSubAgentEvents(previousAgent);
        }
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
    internal void SetContextWindow(int tokens, bool isDefault = false)
    {
        if (tokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(tokens));
        lock (_agentPublishLock)
        {
            if (_agentOptions is null)
                throw new InvalidOperationException("Agent has not been created yet.");
            _liveMaxContextTokens = tokens;
            _agentOptions.MaxContextTokens = tokens;
            ModelSettings?.SetContextWindow(tokens, isDefault);
        }
    }

    /// <summary>
    /// Applies model settings after a REPL session switch (<c>/session open</c> restores the target
    /// session's saved model, reasoning and context window; <c>/new</c> resets to the process's
    /// startup/config defaults). Failures to switch models only warn and keep the working active model.
    /// </summary>
    internal async Task ApplySessionModelSettingsAsync(
        ManagedSession target,
        bool isNewSession,
        Action<bool, bool, bool, bool>? updateConfigSources = null,
        Func<ManagedSession, string?, CancellationToken, Task>? recordInitialModel = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var resolved = SessionModelSettings.ResolveForSwitch(_options, target.Manifest, isNewSession);
        foreach (var warning in resolved.Warnings)
            _ui.Warning(warning);

        var before = ModelSettings?.Current;
        var beforeModel = before?.DisplayModel ?? _resolvedModel;
        var beforeReasoning = before is not null
            ? before.Reasoning
            : (_liveReasoningSet ? _liveReasoning : _options.ReasoningEffort);
        var beforeContext = before?.MaxContextTokens
            ?? _liveMaxContextTokens
            ?? (_options.ContextTokens ?? CliOptions.DefaultContextTokens);

        var modelSwitchFailed = false;
        var modelChanged = false;
        var targetModel = resolved.Model;

        if (!IsSameModel(_resolvedModel, targetModel, _catalog) && !string.IsNullOrWhiteSpace(targetModel))
        {
            var unavailableReason = await CheckSwitchModelUnavailableAsync(targetModel, ct).ConfigureAwait(false);
            if (unavailableReason is not null)
            {
                var sourceLabel = resolved.ModelFromSession ? "saved session model" : "configured model";
                _ui.Warning(
                    $"{sourceLabel} '{ModelListFormatter.Clean(targetModel)}' is unavailable ({unavailableReason}); " +
                    $"keeping current model '{ModelListFormatter.Clean(beforeModel ?? "default")}'.");
                modelSwitchFailed = true;
            }
        }

        if (!modelSwitchFailed)
        {
            try
            {
                modelChanged = await SwitchModelAsync(targetModel, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
            {
                var label = string.IsNullOrWhiteSpace(targetModel)
                    ? "configured default model"
                    : $"model '{ModelListFormatter.Clean(targetModel)}'";
                _ui.Warning(
                    $"could not switch to {label} ({ex.Message}); " +
                    $"keeping current model '{ModelListFormatter.Clean(beforeModel ?? "default")}'.");
                modelSwitchFailed = true;
            }
        }

        var reasoningChanged = beforeReasoning != resolved.Reasoning;
        SetReasoning(resolved.Reasoning);

        var contextChanged = beforeContext != resolved.MaxContextTokens;
        SetContextWindow(resolved.MaxContextTokens, resolved.ContextTokensIsDefault);

        updateConfigSources?.Invoke(
            !modelSwitchFailed && resolved.ModelFromSession,
            resolved.ReasoningFromSession,
            resolved.ContextTokensFromSession,
            modelSwitchFailed);

        if (isNewSession &&
            recordInitialModel is not null &&
            string.IsNullOrWhiteSpace(target.Manifest?.Model) &&
            !string.IsNullOrWhiteSpace(_resolvedModel))
        {
            await recordInitialModel(target, _resolvedModel, CancellationToken.None).ConfigureAwait(false);
        }

        var afterModel = ModelSettings?.Current.DisplayModel ?? _resolvedModel ?? targetModel ?? "default";
        if (modelChanged || reasoningChanged || contextChanged)
        {
            var prefix = isNewSession ? "model settings reset to defaults" : "model settings restored from session";
            _ui.Info(
                $"{prefix}: {afterModel} · reasoning: {RuntimeModelSettings.FormatReasoning(resolved.Reasoning)} · " +
                $"context: {resolved.MaxContextTokens:n0}");
        }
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
    /// REPL session switch or SSH transition so the model sees the committed profile and session.
    /// </summary>
    internal void RefreshCustomInstructions()
    {
        lock (_agentPublishLock)
            RefreshCustomInstructionsCore(_sshManager?.Snapshot);
    }

    private void RefreshCustomInstructionsCore(SshProfileSnapshot? sshSnapshot)
    {
        if (_agentOptions is null)
            return;
        var profile = sshSnapshot is null ? _activeProfile : ResolveCapabilityProfile(sshSnapshot);
        var isRemoteOnly = profile is AgentCapabilityProfile.RemoteOnlySsh or AgentCapabilityProfile.RemoteOnlyLostLocked;
        var composed = ComposeCustomInstructions(isRemoteOnly ? null : _baseCustomInstructions, sshSnapshot);
        _agentOptions.CustomInstructions = isRemoteOnly ? composed : ReplaceShellPlaceholder(composed);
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

    /// <summary>Best-effort synchronous SSH cleanup hook for <c>AppDomain.ProcessExit</c>.</summary>
    internal void DisposeSshSyncBestEffort() => _sshManager?.DisposeSyncBestEffort();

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
        IModelCatalog? modelCatalog = null,
        ISshTransport? sshTransport = null,
        SshConfigParser? sshConfigParser = null,
        IKnownHostsStore? knownHostsStore = null,
        ISshAgentClient? sshAgentClient = null,
        ISshAuthPrompter? sshPrompter = null)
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
        _sshTransportOverride = sshTransport;
        _sshConfigParserOverride = sshConfigParser;
        _knownHostsStoreOverride = knownHostsStore;
        _sshAgentClientOverride = sshAgentClient;
        _sshPrompterOverride = sshPrompter;
    }

    /// <summary>Creates the chat client and agent with a fresh, in-memory session.</summary>
    public Task<(CodingAgent Agent, AgentSession Session)> CreateAsync() => CreateAsync(null, CancellationToken.None);

    /// <summary>
    /// Creates the chat client and agent around an already-loaded managed session. The factory
    /// never reads a raw session file itself; <c>SessionManager</c> owns all session I/O.
    /// </summary>
    public Task<(CodingAgent Agent, AgentSession Session)> CreateAsync(AgentSession? session) =>
        CreateAsync(session, CancellationToken.None);

    /// <summary>
    /// Creates the chat client and agent around an already-loaded managed session with startup
    /// cancellation support across catalog checks, container startup, and optional <c>--ssh</c>.
    /// </summary>
    public Task<(CodingAgent Agent, AgentSession Session)> CreateAsync(AgentSession? session, CancellationToken ct) =>
        CreateAsync(session, startupModelSettings: null, ct);

    /// <summary>
    /// Creates the chat client and agent around an already-loaded managed session, applying any
    /// per-session model settings resolved at startup (with fallback to the configured default
    /// model if a saved session model is unavailable).
    /// </summary>
    internal async Task<(CodingAgent Agent, AgentSession Session)> CreateAsync(
        AgentSession? session,
        ResolvedSessionModelSettings? startupModelSettings,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        session ??= AgentSession.Create();

        var effectiveModel = startupModelSettings is not null ? startupModelSettings.Model : _options.Model;
        var modelFromSession = startupModelSettings?.ModelFromSession == true;
        var effectiveReasoning = startupModelSettings is not null ? startupModelSettings.Reasoning : _options.ReasoningEffort;
        var effectiveContextTokens = startupModelSettings is not null
            ? startupModelSettings.MaxContextTokens
            : (_options.ContextTokens ?? CliOptions.DefaultContextTokens);
        var contextTokensIsDefault = startupModelSettings is not null
            ? startupModelSettings.ContextTokensIsDefault
            : _options.ContextTokens is null;

        if (startupModelSettings is not null)
        {
            foreach (var warning in startupModelSettings.Warnings)
                _ui.Warning(warning);
        }

        var sshManager = EnsureSshInitialized();

        // First step (Q21c): learn what the provider offers and reject a configured model it does not
        // know, before a container is started for a configuration that cannot work. When the model
        // came from a saved session manifest, warn and fall back to the configured default instead
        // of locking the user out of resuming their workspace.
        var checkedModel = effectiveModel;
        if (modelFromSession)
        {
            try
            {
                await CheckStartupModelAsync(effectiveModel, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                _ui.Warning(
                    $"saved session model '{ModelListFormatter.Clean(effectiveModel!)}' is unavailable ({ex.Message}); falling back to configured default model.");
                effectiveModel = _options.Model;
                modelFromSession = false;
                checkedModel = effectiveModel;
                await CheckStartupModelAsync(effectiveModel, ct).ConfigureAwait(false);
            }
        }
        else
        {
            await CheckStartupModelAsync(effectiveModel, ct).ConfigureAwait(false);
        }
        await CheckStartupSubAgentModelsAsync(ct).ConfigureAwait(false);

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
                if (CheckFixedContainerSshOverlap() is { } fixedOverlapError)
                    throw new InvalidOperationException(fixedOverlapError);

                if (_options.SshTarget is not null &&
                    CheckContainerSshOverlap(_options.SshTarget, _options.SshPort, _options.SshIdentityFiles) is { } overlapError)
                {
                    throw new InvalidOperationException(overlapError);
                }

                _sandbox = await ContainerSandbox.StartAsync(
                    _options,
                    onStatus: _ui.Info,
                    onWarning: _ui.Warning,
                    runner: _containerProcessRunner,
                    ct: ct).ConfigureAwait(false);
            }
        }

        ct.ThrowIfCancellationRequested();

        try
        {
            _client = _clientFactory(effectiveModel);
        }
        catch (Exception ex) when (modelFromSession && ex is InvalidOperationException or ArgumentException)
        {
            _ui.Warning(
                $"saved session model '{ModelListFormatter.Clean(effectiveModel!)}' could not be initialized ({ex.Message}); falling back to configured default model.");
            effectiveModel = _options.Model;
            modelFromSession = false;
            if (!string.Equals(checkedModel, effectiveModel, StringComparison.Ordinal))
                await CheckStartupModelAsync(effectiveModel, ct).ConfigureAwait(false);
            _client = _clientFactory(effectiveModel);
        }

        StartupModelFromSession = modelFromSession;
        _effectiveStartupModel = effectiveModel;
        _effectiveStartupReasoning = effectiveReasoning;
        _effectiveStartupContextTokens = contextTokensIsDefault ? null : effectiveContextTokens;
        _effectiveStartupCaptured = true;
        _activeEndpointKind = EndpointKindFor(effectiveModel);
        _resolvedModel = ResolveClientModel(_client, effectiveModel, _catalog);
        // Resolve detailed media capabilities (Ollama /api/show) when startup list lookup
        // carried no Media metadata so tool registration matches runtime inspection gating.
        // Copilot and Mistral already return full capabilities from ListAsync.
        var (resolvedProvider, _) = _catalog.ParseProviderAndModel(_resolvedModel);
        var isOllama = resolvedProvider is not null &&
                       resolvedProvider.StartsWith("ollama-", StringComparison.OrdinalIgnoreCase);
        bool needsDetailLookup;
        lock (_agentPublishLock)
            needsDetailLookup = isOllama && _activeModelInfo?.Media is null;
        if (needsDetailLookup)
        {
            var detailedInfo = await LookupModelInfoWithListFallbackAsync(_resolvedModel, ct)
                .ConfigureAwait(false);
            if (detailedInfo is not null)
            {
                lock (_agentPublishLock)
                    _activeModelInfo = detailedInfo;
            }
        }
        ModelSettings?.Publish(_ => new ModelSettingsSnapshot(
            ConfiguredModel: string.IsNullOrWhiteSpace(effectiveModel) ? null : effectiveModel.Trim(),
            ResolvedModel: string.IsNullOrWhiteSpace(_resolvedModel) ? null : _resolvedModel.Trim(),
            Reasoning: effectiveReasoning,
            MaxContextTokens: effectiveContextTokens,
            ContextTokensIsDefault: contextTokensIsDefault));

        // Host-side guarded Git tools are enabled only when a container sandbox is active on a
        // writable Git workspace.
        var enableHostGitTools = _sandbox is not null
            && !_options.ReadOnly
            && HostGitTools.IsGitWorkspace(_options.WorkDirectory);

        _baseCustomInstructions = _options.NoEnvContext
            ? null
            : _environmentDigest.Build(
                _options,
                EnvironmentDigest.ShellPlaceholder,
                _sandbox?.Info,
                containerProbe: _sandbox is null ? null : (cmd, probeCt) => _sandbox.RunProbeSync(cmd, 5_000, probeCt),
                hostGitToolsEnabled: enableHostGitTools);
        _subAgentEnvironmentDigest = _options.NoEnvContext
            ? null
            : _environmentDigest.BuildForSubAgent(
                _options,
                EnvironmentDigest.ShellPlaceholder,
                _sandbox?.Info,
                enableBash: _options.EnableBash,
                enableFileWrites: !_options.ReadOnly);

        if (_options.WebToolsEnabled)
        {
            var webBaseUri = ResolveWebBaseUri(_webBaseUrl);
            _webBackend = GetWebBackend(webBaseUri);
            _webTools = OllamaWebToolBundle.Create(_webCredentialAccessor, webBaseUri, _webHandler);
        }

        if (enableHostGitTools)
        {
            _hostGitTools = new HostGitTools(
                _options.WorkDirectory,
                _sandbox?.WorkspaceFolder,
                _hostGitRunner,
                _ui.BeginInteractivePromptAction,
                _ui.EndInteractivePromptAction);
        }

        SubAgentOptions? baselineSubAgents = null;
        if (_options.SubAgents.Enabled)
        {
            var subAgentConfig = _options.SubAgents;
            var catalog = SubAgentConfigParser.BuildModelCatalog(subAgentConfig);
            var byId = subAgentConfig.Models.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
            baselineSubAgents = new SubAgentOptions
            {
                MaxConcurrentSubAgents = subAgentConfig.MaxConcurrent,
                DefaultTimeout = subAgentConfig.DefaultTimeout,
                MaxTimeout = subAgentConfig.MaxTimeout,
                MaxSteps = subAgentConfig.MaxSteps,
                DefaultClient = null,
                ClientFactory = id => _clientFactory(byId[id].ModelName),
                AutoLoadWorkspaceInstructions = true,
                CustomInstructions = BuildSubAgentCustomInstructions(),
                ChildCustomToolsFactory = BuildChildCustomTools
            };
            foreach (var model in catalog)
                baselineSubAgents.AvailableModels.Add(model);
        }

        _baseline = new LocalCapabilityBaseline(
            WorkDirectory: _options.WorkDirectory,
            VirtualWorkDirectory: _sandbox?.WorkspaceFolder,
            MaxSteps: _options.MaxSteps,
            EnableBash: _options.EnableBash,
            EnableFileWrites: !_options.ReadOnly,
            BashShell: _options.Shell,
            BashCommandExecutor: _sandbox,
            BashTimeoutMs: _options.BashTimeoutMs ?? new SharpCoder.AgentOptions().BashTimeoutMs,
            MaxContextTokens: effectiveContextTokens,
            CompactionRetainTokens: _options.RetainTokens ?? new SharpCoder.AgentOptions().CompactionRetainTokens,
            ForceBoundedCompaction: _options.RetainTokens is not null,
            ReasoningEffort: effectiveReasoning,
            SubAgentOptions: baselineSubAgents,
            HostGitTools: _hostGitTools,
            BaseCustomInstructions: _baseCustomInstructions,
            SubAgentEnvironmentDigest: _subAgentEnvironmentDigest);

        var initialSnapshot = sshManager.Snapshot;
        var initialOptions = BuildAgentOptions(initialSnapshot);
        var initialAgent = new CodingAgent(_client, initialOptions);
        _resolvedShell = initialAgent.ResolvedBashShell ?? _options.Shell.ToString();
        if (baselineSubAgents is not null)
        {
            var expanded = ReplaceShellPlaceholder(baselineSubAgents.CustomInstructions);
            if (!string.Equals(expanded, baselineSubAgents.CustomInstructions, StringComparison.Ordinal))
            {
                baselineSubAgents.CustomInstructions = expanded;
                await initialAgent.DisposeAsync().ConfigureAwait(false);
                initialOptions = BuildAgentOptions(initialSnapshot);
                initialAgent = new CodingAgent(_client, initialOptions);
            }
        }

        lock (_agentPublishLock)
        {
            _agentOptions = initialOptions;
            _agent = initialAgent;
            _activeProfile = ResolveCapabilityProfile(initialSnapshot);
            _committedProfileRevision = initialSnapshot.ProfileRevision;
            SubscribeSubAgentEvents(initialAgent);
            RefreshCustomInstructionsCore(initialSnapshot);
        }

        if (_options.SshTarget is not null)
        {
            await ConnectStartupSshAsync(ct).ConfigureAwait(false);
        }

        return (_agent!, session);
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
        if (IsRemoteOnlySshProfile)
            return $"[yellow]disabled (remote-only SSH profile)[/] [dim](configured: {models}, max {sub.MaxConcurrent} concurrent)[/]";
        return $"[green]enabled[/] [dim]({models}, max {sub.MaxConcurrent} concurrent)[/]";
    }

    private string? FormatSshConfiguration()
    {
        var snap = _sshManager?.Snapshot;
        if (snap is null || snap.State == SshConnectionState.Disconnected)
            return null;
        if (snap.State == SshConnectionState.LostLocked)
            return "[red]lost (remote-only lock active)[/] [dim](run /ssh disconnect or /ssh sandbox off)[/]";
        var target = Spectre.Console.Markup.Escape(snap.Generation?.DisplayTarget ?? "ssh");
        var mode = snap.EffectiveMode.ToString().ToLowerInvariant();
        var profile = snap.RemoteOnlyProfile ? "remote-only" : "side-by-side";
        var sftp = snap.Generation?.Session.SftpAvailable == true ? "sftp on" : "exec-only";
        return $"[green]connected[/] [dim]({target}, mode: {mode}, {profile}, {sftp})[/]";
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

    internal static bool ShouldRegisterAttachmentTools(bool isRemoteOnly, ProviderModelInfo? modelInfo) =>
        !isRemoteOnly && modelInfo?.Media?.SupportsVision != false;

    private bool HasVisionSubAgent =>
        _options.SubAgents.Enabled && _options.SubAgents.Models.Any(m => m.SupportsVision);

    private string? ComposeCustomInstructions(
        string? baseInstructions,
        SshProfileSnapshot? sshSnapshot = null,
        ProviderModelInfo? modelInfoOverride = null,
        bool useModelInfoOverride = false,
        ManagedSession? targetOrigin = null)
    {
        var parts = new List<string>(5);
        if (!string.IsNullOrWhiteSpace(baseInstructions))
            parts.Add(baseInstructions);
        var sshInstructions = sshSnapshot is null ? null : SshTools.BuildCustomInstructions(sshSnapshot, IsContainerSandboxActive);
        if (!string.IsNullOrWhiteSpace(sshInstructions))
            parts.Add(sshInstructions);
        if (!string.IsNullOrWhiteSpace(ArtifactTools?.CustomInstructions))
            parts.Add(ArtifactTools.CustomInstructions);
        if (!string.IsNullOrWhiteSpace(QuestionTools?.CustomInstructions))
            parts.Add(QuestionTools.CustomInstructions);
        var isRemoteOnly = sshSnapshot is not null &&
            ResolveCapabilityProfile(sshSnapshot) is AgentCapabilityProfile.RemoteOnlySsh or AgentCapabilityProfile.RemoteOnlyLostLocked;
        ProviderModelInfo? effectiveModelInfo;
        if (useModelInfoOverride)
        {
            effectiveModelInfo = modelInfoOverride;
        }
        else
        {
            lock (_agentPublishLock)
                effectiveModelInfo = _activeModelInfo;
        }
        if (!_options.NoEnvContext && ShouldRegisterAttachmentTools(isRemoteOnly, effectiveModelInfo))
        {
            var effectiveOrigin = targetOrigin ?? (_originSessionProvider is not null ? _originSessionProvider() : SubAgentOriginSession);
            var hasManagedAttachments = SessionManager is { HistoryEnabled: true } && effectiveOrigin is not null;
            parts.Add(AttachmentTools.BuildCustomInstructions(hasManagedAttachments));
        }
        return parts.Count == 0
            ? baseInstructions
            : string.Join(Environment.NewLine + Environment.NewLine, parts);
    }

    private static AgentCapabilityProfile ResolveCapabilityProfile(SshProfileSnapshot snapshot)
    {
        if (snapshot.State == SshConnectionState.LostLocked ||
            (snapshot.RemoteOnlyProfile && snapshot.State != SshConnectionState.Connected))
            return AgentCapabilityProfile.RemoteOnlyLostLocked;
        if (snapshot.State == SshConnectionState.Connected && snapshot.RemoteOnlyProfile)
            return AgentCapabilityProfile.RemoteOnlySsh;
        if (snapshot.State == SshConnectionState.Connected)
            return AgentCapabilityProfile.SideBySideSsh;
        return AgentCapabilityProfile.LocalOnly;
    }

    private SshConnectionManager EnsureSshInitialized()
    {
        if (_sshManager is not null)
            return _sshManager;

        lock (_agentPublishLock)
        {
            if (_sshManager is not null)
                return _sshManager;

            var trustedHome = string.IsNullOrWhiteSpace(TrustedSshHomePath)
                ? _options.HomePath
                : TrustedSshHomePath;
            var trustedUserHome = string.IsNullOrWhiteSpace(PreDotenvUserProfile)
                ? EnvFile.ResolvePath("~")
                : PreDotenvUserProfile;
            var effectiveAuthMode = _options.ConfirmTools == ToolConfirmationMode.Auto &&
                                    (Console.IsInputRedirected || Console.IsOutputRedirected)
                ? ToolConfirmationMode.Never
                : _options.ConfirmTools;
            _localPolicy ??= new ToolAuthorizationPolicy(_confirmationPrompter, effectiveAuthMode);

            _sshConfigParser = _sshConfigParserOverride ?? new SshConfigParser(userHome: trustedUserHome);
            _sshKnownHostsStore = _knownHostsStoreOverride ??
                new AppOwnedKnownHostsStore(trustedHome, canSave: !_options.NoSessionHistory);
            _sshAgentClient = _sshAgentClientOverride ??
                new OpenSshAgentClient(PreDotenvSshAuthSock);
            _sshPrompter = _sshPrompterOverride ?? new TerminalSshAuthPrompter(
                _ui.RenderConsole,
                CanPromptSshInteractive ?? (() => _ui.CanPromptInteractive && !Console.IsInputRedirected && !Console.IsOutputRedirected),
                () => InputOwnership,
                pauseStatus: _ui.BeginInteractivePromptAction,
                resumeStatus: _ui.EndInteractivePromptAction,
                requestOperationCancel: RequestSshCancel);
            var transport = _sshTransportOverride ?? new SshNetTransport();
            _sshManager = new SshConnectionManager(
                transport,
                _sshConfigParser,
                _sshKnownHostsStore,
                _sshAgentClient,
                _sshPrompter,
                globalReadOnly: _options.ReadOnly);
            _sshGate = new SshAuthorizationGate(
                _localPolicy,
                _sshManager,
                _ui.RenderConsole,
                _sshPrompter,
                allowUnattendedSsh: _options.ConfirmToolsFromExplicitCli && _options.ConfirmTools == ToolConfirmationMode.Never,
                activeSessionIdProvider: () => SubAgentOriginSession?.Session.SessionId,
                workDirectory: _options.WorkDirectory,
                isContainerSandboxActive: () => IsContainerSandboxActive,
                sensitivePathsProvider: BuildSshSensitivePathsContext);
            _sshTools = new SshTools(
                _sshManager,
                _sshGate,
                workDirectory: _options.WorkDirectory,
                isContainerSandboxActive: () => IsContainerSandboxActive,
                sensitivePathsProvider: BuildSshSensitivePathsContext);
            return _sshManager;
        }
    }

    internal SshSensitivePathsContext BuildSshSensitivePathsContext()
    {
        var trustedHome = string.IsNullOrWhiteSpace(TrustedSshHomePath) ? _options.HomePath : TrustedSshHomePath;
        var resolvedConfig = _sshManager?.Snapshot.Generation?.Config;
        return new SshSensitivePathsContext(
            TrustedSshHomePath: trustedHome,
            EffectiveSharpCoderHomePath: _options.HomePath,
            ActiveConfigPath: _options.ConfigPath,
            ActiveDotenvPath: _options.EnvFilePath,
            ExplicitIdentityFiles: _options.SshIdentityFiles,
            ResolvedIdentityFiles: resolvedConfig?.IdentityFiles,
            KnownHostsPaths: resolvedConfig?.KnownHostsPaths);
    }

    private AgentOptions BuildAgentOptions(
        SshProfileSnapshot sshSnapshot,
        ManagedSession? targetOrigin = null,
        ProviderModelInfo? modelInfoOverride = null,
        bool useModelInfoOverride = false)
    {
        var baseline = _baseline ?? throw new InvalidOperationException("Baseline has not been captured.");
        var profile = ResolveCapabilityProfile(sshSnapshot);
        var isRemoteOnly = profile is AgentCapabilityProfile.RemoteOnlySsh or AgentCapabilityProfile.RemoteOnlyLostLocked;

        var effectiveOrigin = targetOrigin
            ?? (_originSessionProvider is not null ? _originSessionProvider() : SubAgentOriginSession);
        ProviderModelInfo? effectiveModelInfo;
        if (useModelInfoOverride)
        {
            effectiveModelInfo = modelInfoOverride;
        }
        else
        {
            lock (_agentPublishLock)
                effectiveModelInfo = _activeModelInfo;
        }

        var customInstructions = ComposeCustomInstructions(
            isRemoteOnly ? null : baseline.BaseCustomInstructions,
            sshSnapshot,
            effectiveModelInfo,
            useModelInfoOverride: true,
            targetOrigin: effectiveOrigin);
        if (!isRemoteOnly)
            customInstructions = ReplaceShellPlaceholder(customInstructions);

        ReasoningEffort? effectiveReasoning;
        int effectiveContextTokens;
        lock (_agentPublishLock)
        {
            effectiveReasoning = _liveReasoningSet ? _liveReasoning : baseline.ReasoningEffort;
            effectiveContextTokens = _liveMaxContextTokens ?? baseline.MaxContextTokens;
        }

        var sessions = SessionManager;
        var hasManagedOrigin = sessions is { HistoryEnabled: true } && effectiveOrigin is not null;

        SubAgentOptions? subAgents = null;
        if (!isRemoteOnly && baseline.SubAgentOptions is not null)
        {
            Func<string, CancellationToken, Task<ImageAttachment?>>? selectorLoader = null;
            if (hasManagedOrigin)
            {
                var capturedSessions = sessions!;
                var capturedOrigin = effectiveOrigin!;
                selectorLoader = (selector, ct) =>
                    capturedSessions.LoadOriginAttachmentSelectorAsync(capturedOrigin, selector, includeHeif: false, ct);
            }

            subAgents = CloneSubAgentOptions(baseline.SubAgentOptions, selectorLoader);
        }

        Func<DataContent, CancellationToken, ValueTask<string?>>? compactionOffloadHook = null;
        if (hasManagedOrigin)
        {
            var capturedSessions = sessions!;
            var capturedOrigin = effectiveOrigin!;
            compactionOffloadHook = async (dataContent, ct) =>
                await capturedSessions.SaveOffloadedAttachmentAsync(
                    capturedOrigin,
                    ContextCompactor.CurrentCompactingSessionId,
                    dataContent,
                    ct).ConfigureAwait(false);
        }

        var agentOptions = new AgentOptions
        {
            WorkDirectory = baseline.WorkDirectory,
            VirtualWorkDirectory = isRemoteOnly ? null : baseline.VirtualWorkDirectory,
            MaxSteps = baseline.MaxSteps,
            EnableBash = !isRemoteOnly && baseline.EnableBash,
            EnableFileOps = !isRemoteOnly,
            EnableFileWrites = !isRemoteOnly && baseline.EnableFileWrites,
            EnableSkills = !isRemoteOnly,
            AutoLoadWorkspaceInstructions = !isRemoteOnly,
            BashShell = baseline.BashShell,
            BashCommandExecutor = isRemoteOnly ? null : baseline.BashCommandExecutor,
            BashHomeGuard = true,
            ShowToolCallsInStream = true,
            EmitStructuredToolUpdates = true,
            ReasoningEffort = effectiveReasoning,
            MaxContextTokens = effectiveContextTokens,
            CompactionRetainTokens = baseline.CompactionRetainTokens,
            ForceBoundedCompaction = baseline.ForceBoundedCompaction,
            BashTimeoutMs = baseline.BashTimeoutMs,
            SystemPrompt = profile switch
            {
                AgentCapabilityProfile.RemoteOnlySsh => RemoteOnlySystemPrompt,
                AgentCapabilityProfile.RemoteOnlyLostLocked => RemoteOnlyLostLockedSystemPrompt,
                _ => null,
            },
            CustomInstructions = customInstructions,
            AuthorizeTool = _sshGate!.AuthorizeAsync,
            ToolAuthorizationCorrelationId = "SharpCoder.Cli",
            OnCompacting = _ui.Compacting,
            OnCompacted = _ui.Compacted,
            OnCompactionCheckpointAsync = CompactionCheckpointHook,
            OnElideAttachmentAsync = compactionOffloadHook,
            SubAgents = subAgents,
        };

        // Retained per Q7 across all profiles: web tools, session artifacts, interactive questions.
        if (_webTools is not null)
        {
            foreach (var tool in _webTools.Tools)
                agentOptions.CustomTools.Add(tool);
        }
        if (ArtifactTools is not null)
        {
            foreach (var tool in ArtifactTools.Tools)
                agentOptions.CustomTools.Add(tool);
        }
        if (QuestionTools is not null)
        {
            foreach (var tool in QuestionTools.Tools)
                agentOptions.CustomTools.Add(tool);
        }
        if (ShouldRegisterAttachmentTools(isRemoteOnly, effectiveModelInfo))
        {
            var attachmentTools = new AttachmentTools(
                baseline.WorkDirectory,
                baseline.VirtualWorkDirectory,
                hasManagedOrigin ? sessions : null,
                hasManagedOrigin ? effectiveOrigin : null,
                async ct =>
                {
                    var model = string.IsNullOrWhiteSpace(_resolvedModel)
                        ? ModelSettings?.Current.DisplayModel
                        : _resolvedModel;
                    var info = await LookupModelInfoWithListFallbackAsync(model, ct).ConfigureAwait(false);
                    return (model, info);
                },
                HasVisionSubAgent);
            foreach (var tool in attachmentTools.Tools)
                agentOptions.CustomTools.Add(tool);
        }
        if (!isRemoteOnly && baseline.HostGitTools is not null)
        {
            foreach (var tool in baseline.HostGitTools.Tools)
                agentOptions.CustomTools.Add(tool);
        }
        if (sshSnapshot.State == SshConnectionState.Connected && _sshTools is not null)
        {
            foreach (var tool in _sshTools.GetPermittedTools(sshSnapshot, IsContainerSandboxActive))
                agentOptions.CustomTools.Add(tool);
        }

        return agentOptions;
    }

    private static SubAgentOptions CloneSubAgentOptions(
        SubAgentOptions source,
        Func<string, CancellationToken, Task<ImageAttachment?>>? attachmentSelectorLoader)
    {
        var copy = new SubAgentOptions
        {
            MaxConcurrentSubAgents = source.MaxConcurrentSubAgents,
            DefaultTimeout = source.DefaultTimeout,
            MaxTimeout = source.MaxTimeout,
            ClientFactory = source.ClientFactory,
            DefaultClient = source.DefaultClient,
            DefaultEnableBash = source.DefaultEnableBash,
            DefaultEnableFileOps = source.DefaultEnableFileOps,
            DefaultEnableFileWrites = source.DefaultEnableFileWrites,
            DefaultEnableSkills = source.DefaultEnableSkills,
            MaxSteps = source.MaxSteps,
            AutoLoadWorkspaceInstructions = source.AutoLoadWorkspaceInstructions,
            CustomInstructions = source.CustomInstructions,
            ChildCustomToolsFactory = source.ChildCustomToolsFactory,
            AdditionalImagesRoot = source.AdditionalImagesRoot,
            AttachmentSelectorLoader = attachmentSelectorLoader,
        };
        foreach (var model in source.AvailableModels)
            copy.AvailableModels.Add(model);
        return copy;
    }

    private async Task ConnectStartupSshAsync(CancellationToken ct)
    {
        var sshManager = EnsureSshInitialized();
        var isInteractive = CanPromptSshInteractive?.Invoke()
            ?? (_ui.CanPromptInteractive && !Console.IsInputRedirected && !Console.IsOutputRedirected);
        var spec = new SshConnectSpec(
            RawTarget: _options.SshTarget!,
            PortOverride: _options.SshPort,
            ExplicitIdentityFiles: _options.SshIdentityFiles,
            RequestedMode: _options.SshMode,
            InitialWorkDirectory: _options.SshWorkDirectory,
            ShellProfile: _options.SshShell,
            DisableAgent: _options.SshNoAgent,
            RemoteOnlyProfile: _options.SshSandbox,
            IsInteractive: isInteractive,
            ValidateResolvedConfig: IsContainerSandboxActive
                ? cfg => ValidateResolvedConfigForContainer(cfg, _options.SshIdentityFiles)
                : null);

        var result = await sshManager.ConnectAsync(spec, ct).ConfigureAwait(false);
        if (result.WasCancelled && ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.ErrorMessage ?? "SSH connection failed.");

        if (result.Warnings is { Count: > 0 })
        {
            foreach (var w in result.Warnings)
                _ui.Warning(w);
        }
        if (!string.IsNullOrWhiteSpace(result.Notice))
            _ui.Info(result.Notice);

        await SyncSshProfileAsync(ct).ConfigureAwait(false);

        // Verify the COMMITTED generation still has at least one effectively usable SSH tool!
        var snap = sshManager.Snapshot;
        if (snap.State != SshConnectionState.Connected || snap.Generation is not { } gen || gen.IsRevoked)
        {
            throw new InvalidOperationException("SSH connection dropped before startup completed.");
        }

        var permittedTools = _sshTools!.GetPermittedTools(snap);
        var canPrompt = isInteractive && (_sshPrompter?.CanPrompt ?? false);
        var unattendedFull = _options.ConfirmToolsFromExplicitCli && _options.ConfirmTools == ToolConfirmationMode.Never;
        var hasUsableTool = permittedTools.Any(t =>
            t.Name is "ssh_read_file" or "ssh_list_dir" ||
            canPrompt ||
            (snap.EffectiveMode == SshAccessMode.Full && unattendedFull));

        if (!hasUsableTool)
        {
            await sshManager.DisconnectAsync("startup_no_usable_tools", CancellationToken.None).ConfigureAwait(false);
            await SyncSshProfileAsync(CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException(
                "SSH connection succeeded, but no usable SSH tools can run in this mode and environment " +
                "(SFTP is unavailable or non-interactive authorization denies all permitted mutating tools).");
        }
    }

    /// <summary>
    /// Verifies that the container workspace mount does not overlap fixed host SSH security roots
    /// (pre-dotenv <c>~/.ssh</c>, trusted/active SharpCoder home, pre-dotenv <c>SSH_AUTH_SOCK</c>).
    /// </summary>
    internal string? CheckFixedContainerSshOverlap()
    {
        var sensitive = BuildFixedContainerSshRoots();
        return CheckSensitivePathsOverlap(sensitive);
    }

    /// <summary>
    /// Validates one already-resolved <see cref="SshResolvedConfig"/> (the exact config passed to
    /// the transport) against the container workspace bind mount.
    /// </summary>
    internal string? ValidateResolvedConfigForContainer(
        SshResolvedConfig resolved,
        IReadOnlyList<string>? explicitIdentityFiles = null)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        var sensitive = BuildFixedContainerSshRoots();
        if (explicitIdentityFiles is not null)
        {
            foreach (var keyPath in explicitIdentityFiles)
            {
                if (!string.IsNullOrWhiteSpace(keyPath))
                    sensitive.Add(("SSH identity key", ResolveUserTilde(keyPath)));
            }
        }
        foreach (var id in resolved.IdentityFiles)
            sensitive.Add(("SSH identity file", id));
        foreach (var kh in resolved.KnownHostsPaths)
            sensitive.Add(("SSH known_hosts file", kh));

        return CheckSensitivePathsOverlap(sensitive);
    }

    /// <summary>
    /// Verifies that the container sandbox's host bind mount does not overlap ~/.ssh, explicit or
    /// configured SSH keys/known_hosts, trusted/active SharpCoder home, or pre-dotenv SSH_AUTH_SOCK
    /// using the exact <paramref name="portOverride"/> for the target being connected.
    /// </summary>
    internal string? CheckContainerSshOverlap(
        string rawTarget,
        int? portOverride = null,
        IReadOnlyList<string>? explicitIdentityFiles = null)
    {
        var fixedError = CheckFixedContainerSshOverlap();
        if (fixedError is not null)
            return fixedError;

        var parser = _sshConfigParser ?? _sshConfigParserOverride ??
                     new SshConfigParser(userHome: GetTrustedUserProfile());
        SshResolvedConfig resolved;
        try
        {
            var parsed = SshTargetParser.Parse(rawTarget, portOverride);
            resolved = parser.Resolve(parsed, explicitIdentityFiles);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return $"Refusing SSH connection while container --sandbox is active: could not resolve SSH target/config safely ({ex.Message}).";
        }

        return ValidateResolvedConfigForContainer(resolved, explicitIdentityFiles);
    }

    private List<(string Label, string Path)> BuildFixedContainerSshRoots()
    {
        var sensitive = new List<(string Label, string Path)>();
        var userProfile = GetTrustedUserProfile();
        var userSshDir = Path.Combine(userProfile, ".ssh");
        sensitive.Add(("~/.ssh", userSshDir));

        var trustedHome = string.IsNullOrWhiteSpace(TrustedSshHomePath) ? _options.HomePath : TrustedSshHomePath;
        sensitive.Add(("trusted SharpCoder home", trustedHome));
        sensitive.Add(("SharpCoder home", _options.HomePath));

        if (!string.IsNullOrWhiteSpace(PreDotenvSshAuthSock) && Path.IsPathRooted(PreDotenvSshAuthSock.Trim()))
            sensitive.Add(("SSH_AUTH_SOCK", PreDotenvSshAuthSock.Trim()));

        return sensitive;
    }

    private string GetTrustedUserProfile() =>
        !string.IsNullOrWhiteSpace(PreDotenvUserProfile)
            ? PreDotenvUserProfile
            : _sshConfigParser?.UserHome ?? _sshConfigParserOverride?.UserHome ?? EnvFile.ResolvePath("~");

    private string ResolveUserTilde(string rawPath)
    {
        var trimmed = rawPath.Trim();
        if (trimmed == "~")
            return GetTrustedUserProfile();
        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
            return Path.GetFullPath(Path.Combine(GetTrustedUserProfile(), trimmed[2..]));
        return Path.GetFullPath(trimmed);
    }

    private string? CheckSensitivePathsOverlap(List<(string Label, string Path)> sensitive)
    {
        var workDirRaw = Path.GetFullPath(_options.WorkDirectory);
        var workDirResolved = ResolveAllSymlinkComponents(workDirRaw, out var workDirAmbiguous);
        if (workDirAmbiguous)
        {
            return $"Refusing SSH connection while container --sandbox is active: workspace '{workDirRaw}' could not be canonically resolved.";
        }

        foreach (var (label, candidateRaw) in sensitive)
        {
            string candidateFull;
            try
            {
                candidateFull = Path.GetFullPath(candidateRaw);
            }
            catch
            {
                return $"Refusing SSH connection while container --sandbox is active: {label} path could not be validated.";
            }

            var candidateResolved = ResolveAllSymlinkComponents(candidateFull, out var candidateAmbiguous);
            if (candidateAmbiguous ||
                PathsOverlap(workDirRaw, candidateFull) ||
                PathsOverlap(workDirResolved, candidateResolved) ||
                PathsOverlap(workDirRaw, candidateResolved) ||
                PathsOverlap(workDirResolved, candidateFull))
            {
                return $"Refusing SSH connection while container --sandbox is active: workspace '{workDirRaw}' overlaps {label} ('{candidateFull}').";
            }
        }

        return null;
    }

    private static bool PathsOverlap(string a, string b) =>
        WorkspacePaths.IsAtOrUnder(a, b) || WorkspacePaths.IsAtOrUnder(b, a);

    /// <summary>
    /// Walks every segment of <paramref name="fullPath"/> from root to leaf, resolving symlinks and
    /// junctions at every existing component (including intermediate directories), failing closed
    /// (<paramref name="ambiguous"/> = true) if an existing component cannot be safely resolved.
    /// </summary>
    private static string ResolveAllSymlinkComponents(string fullPath, out bool ambiguous)
    {
        ambiguous = false;
        try
        {
            var normalized = Path.GetFullPath(fullPath);
            var root = Path.GetPathRoot(normalized);
            if (string.IsNullOrEmpty(root))
            {
                ambiguous = true;
                return normalized;
            }

            var remainder = normalized[root.Length..];
            var parts = remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var current = root;

            for (var i = 0; i < parts.Length; i++)
            {
                current = Path.Combine(current, parts[i]);
                if (File.Exists(current))
                {
                    var target = new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                    if (target is not null)
                        current = Path.GetFullPath(target.FullName);
                }
                else if (Directory.Exists(current))
                {
                    var target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                    if (target is not null)
                        current = Path.GetFullPath(target.FullName);
                }
            }

            return Path.GetFullPath(current);
        }
        catch
        {
            ambiguous = true;
            return fullPath;
        }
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
        var (provider, parsed) = _catalog.ParseProviderAndModel(requested);
        var effective = string.IsNullOrWhiteSpace(parsed) ? _catalog.GetDefaultModel(provider) : parsed;
        return string.IsNullOrWhiteSpace(effective) ? null : _catalog.GetCopilotEndpointKind(provider, effective);
    }

    /// <summary>
    /// Startup catalog fetch and model check (D11). Fetches the selected provider's model list with one
    /// overall deadline, warns and continues when it cannot be fetched, and throws when a fetched list
    /// proves the configured model unusable (the CLI turns that into an error, a hint and exit code 1).
    /// </summary>
    private async Task CheckStartupModelAsync(string? configuredModel, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_agentPublishLock)
            _activeModelInfo = null;
        var (provider, parsed) = _catalog.ParseProviderAndModel(configuredModel);
        if (!ModelListFormatter.IsListableProvider(provider) || !_catalog.CanList(provider))
            return;

        // No model configured (or empty suffix like "mistral/"): check the provider's default model.
        var model = string.IsNullOrWhiteSpace(parsed) ? _catalog.GetDefaultModel(provider) : parsed;
        var label = provider == "copilot" ? "Copilot model catalog" : $"{provider} model list";
        var endpoint = provider == "ollama-local" ? _catalog.DescribeEndpoint(provider) : null;
        var seconds = StartupFetchTimeout.TotalSeconds.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        _ui.Info($"fetching {label}{(endpoint is null ? string.Empty : " from " + endpoint)} ({seconds} s timeout)…");

        IReadOnlyList<ProviderModelInfo> list;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(StartupFetchTimeout);
            try
            {
                // WaitAsync as well as the token: a catalog that ignores cancellation still ends at the deadline.
                list = await _catalog.ListAsync(provider, false, deadline.Token)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException(ct);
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
                lock (_agentPublishLock)
                    _activeModelInfo = ProviderModelInfo.Find(list, provider, model);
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
    /// Fail-open catalog check used when switching models during <c>/session open</c> or <c>/new</c>.
    /// Returns a human-readable unavailability reason only when a fetched provider list proves the
    /// model absent or non-chat; fetch failures, timeouts and unconfigured/non-listable providers
    /// return <see langword="null"/> so the switch proceeds.
    /// </summary>
    private async Task<string?> CheckSwitchModelUnavailableAsync(string requestedModel, CancellationToken ct)
    {
        var (provider, parsed) = _catalog.ParseProviderAndModel(requestedModel);
        if (!ModelListFormatter.IsListableProvider(provider) || !_catalog.CanList(provider))
            return null;

        var model = string.IsNullOrWhiteSpace(parsed) ? _catalog.GetDefaultModel(provider) : parsed;
        if (string.IsNullOrWhiteSpace(model))
            return null;

        IReadOnlyList<ProviderModelInfo> list;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(ModelCommandHandler.LookupTimeout);
            try
            {
                list = await _catalog.ListAsync(provider, false, deadline.Token)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        }

        var verdict = ModelAvailability.Evaluate(provider, model, list);
        return verdict.Kind switch
        {
            ModelAvailabilityKind.NotChat => "model " + ModelAvailability.NotChatMessage(verdict.Model!),
            ModelAvailabilityKind.NotFound =>
                $"model '{ModelListFormatter.Clean(model)}' is not available on " +
                (provider == "copilot"
                    ? "copilot"
                    : _catalog.DescribeEndpoint(provider) is { } url ? $"{provider} ({url})" : provider) +
                (verdict.Closest.Count == 0 ? "." : ". Closest: " + string.Join(", ", verdict.Closest) + "."),
            _ => null,
        };
    }

    /// <summary>
    /// Non-blocking startup validation of the configured sub-agent model catalog. It reuses the
    /// same <see cref="IModelCatalog"/> cache as the main-model check, so a provider fetched for
    /// the main model is not fetched again. Missing credentials, fetch failures and absent or
    /// non-chat models only warn: the main agent must always start.
    /// </summary>
    internal async Task CheckStartupSubAgentModelsAsync(CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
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
                .GroupBy(m => _catalog.ParseProviderAndModel(m.ModelName).Provider,
                    StringComparer.OrdinalIgnoreCase);

            // One overall budget across all providers, not one per provider: several configured
            // providers must not multiply the worst-case startup delay.
            using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            overall.CancelAfter(StartupFetchTimeout);

            foreach (var group in groups)
            {
                ct.ThrowIfCancellationRequested();
                var provider = group.Key;
                if (!ModelListFormatter.IsListableProvider(provider) ||
                    !_catalog.CanList(provider))
                {
                    if (ModelListFormatter.IsListableProvider(provider))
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
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (ct.IsCancellationRequested)
                        throw new OperationCanceledException(ct);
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
                    var (_, modelId) = _catalog.ParseProviderAndModel(model.ModelName);
                    var effective = string.IsNullOrWhiteSpace(modelId) ? _catalog.GetDefaultModel(provider) : modelId;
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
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
    internal static string? ResolveClientModel(IChatClient? client, string? configuredModel, IModelCatalog? catalog = null)
    {
        var (provider, parsed) = catalog is not null
            ? catalog.ParseProviderAndModel(configuredModel)
            : ChatClientFactory.ParseProviderAndModel(configuredModel);
        if (!string.IsNullOrWhiteSpace(parsed))
            return configuredModel!.Trim();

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
            return string.IsNullOrWhiteSpace(configuredModel) ? null : configuredModel.Trim();

        var trimmedModel = clientModel.Trim();
        return trimmedModel.StartsWith(provider + "/", StringComparison.OrdinalIgnoreCase)
            ? trimmedModel
            : $"{provider}/{trimmedModel}";
    }

    /// <summary>
    /// Whether a <c>/model</c> request names the model that is already active. Both sides are
    /// resolved to a provider and a model id exactly as <see cref="ChatClientFactory.Create"/>
    /// would: a recognized prefix wins, otherwise the catalog's default provider (or
    /// <c>LLM_PROVIDER</c>) applies. The provider is compared case-insensitively (the factory
    /// lowercases it); the model id is kept as given, including any further slashes, because
    /// providers may treat ids as case-sensitive.
    /// </summary>
    internal static bool IsSameModel(string? active, string? requested, IModelCatalog? catalog = null)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return active is null;
        var (activeProvider, activeModel) = catalog is not null
            ? catalog.ParseProviderAndModel(active)
            : ChatClientFactory.ParseProviderAndModel(active);
        var (requestedProvider, requestedModel) = catalog is not null
            ? catalog.ParseProviderAndModel(requested)
            : ChatClientFactory.ParseProviderAndModel(requested);
        return string.Equals(activeProvider, requestedProvider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(activeModel, requestedModel, StringComparison.Ordinal);
    }

    internal static bool IsSameModel(string? active, string? requested, string? defaultProvider)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return active is null;
        var (activeProvider, activeModel) = ChatClientFactory.ParseProviderAndModel(active, defaultProvider);
        var (requestedProvider, requestedModel) = ChatClientFactory.ParseProviderAndModel(requested, defaultProvider);
        return string.Equals(activeProvider, requestedProvider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(activeModel, requestedModel, StringComparison.Ordinal);
    }

    /// <summary>Prints the resolved configuration table, including managed-session details.</summary>
    public void ShowConfiguration(ManagedSessionInfo? managedSession = null)
    {
        var remoteOnly = IsRemoteOnlySshProfile;
        var live = ModelSettings?.Current;
        var displayModel = live is not null
            ? live.ConfiguredModel
            : (_effectiveStartupCaptured ? _effectiveStartupModel : _options.Model);
        var displayReasoning = live is not null
            ? live.Reasoning
            : (_liveReasoningSet ? _liveReasoning : (_effectiveStartupCaptured ? _effectiveStartupReasoning : _options.ReasoningEffort));
        int? displayContextTokens = live is not null
            ? (live.ContextTokensIsDefault ? null : live.MaxContextTokens)
            : (_liveMaxContextTokens ?? (_effectiveStartupCaptured ? _effectiveStartupContextTokens : _options.ContextTokens));
        _ui.Configuration(
            model: displayModel,
            workDirectory: _options.WorkDirectory,
            maxSteps: _options.MaxSteps,
            enableBash: !remoteOnly && _options.EnableBash,
            readOnly: remoteOnly || _options.ReadOnly,
            noEnvContext: remoteOnly || _options.NoEnvContext,
            confirmTools: _options.ConfirmTools,
            shell: _options.Shell,
            reasoning: displayReasoning,
            contextTokens: displayContextTokens,
            managedSession: managedSession,
            resolvedShell: remoteOnly ? null : _agent?.ResolvedBashShell,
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
            sandbox: remoteOnly ? null : _sandbox?.Info,
            statusBar: _options.ShowStatusBar,
            subAgents: FormatSubAgentsConfiguration(),
            ssh: FormatSshConfiguration());
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_agent is not null)
        {
            try { await _agent.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        if (_sshManager is not null)
        {
            try { await _sshManager.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        if (_sandbox is not null)
        {
            try { await _sandbox.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        if (_client is IDisposable disposable)
        {
            try { disposable.Dispose(); } catch { }
        }
        try { _hostGitTools?.Dispose(); } catch { }
        try { _webTools?.Dispose(); } catch { }
    }
}
