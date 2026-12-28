using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SharpCoder.SubAgents;
using SharpCoder.Tools;

namespace SharpCoder;

/// <summary>
/// Internal marker used only to distinguish a legacy-streaming failure that happened after the
/// provider emitted a raw update. The sub-agent manager must not replay such a request.
/// </summary>
internal sealed class StreamingCompatibilityException : Exception
{
    public StreamingCompatibilityException(Exception inner)
        : base("Streaming failed after the provider accepted the request.", inner)
    {
    }
}

/// <summary>Runs model-backed coding tasks with configured tools, sessions, streaming, and context management.</summary>
public sealed class CodingAgent : IAsyncDisposable
{
    private int _disposed;

    private readonly IChatClient _client;

    /// <summary>
    /// <see cref="_client"/> wrapped in <see cref="ToolCallNameSanitizingChatClient"/>. Every
    /// model request must go through this instance, while <see cref="_client"/> stays the raw
    /// client so callers that need the original (sub-agent manager, context compactor, tests)
    /// keep seeing exactly what was injected.
    /// </summary>
    private readonly IChatClient _sanitizingClient;

    private readonly AgentOptions _options;
    private readonly ILogger _logger;
    private readonly ContextCompactor _compactor;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// The host tool-authorization pair captured ONCE at construction, or <c>null</c> when the agent
    /// was constructed without an <see cref="AgentOptions.AuthorizeTool"/> callback. Never re-read
    /// from <see cref="_options"/>: a later enable/disable/replace of
    /// <see cref="AgentOptions.AuthorizeTool"/>, or a later change of
    /// <see cref="AgentOptions.ToolAuthorizationCorrelationId"/>, affects only agents constructed
    /// afterwards, never this one.
    /// </summary>
    private readonly ToolAuthorizationCapture? _toolAuthorization;

    /// <summary>
    /// The authorization pair this agent captured at construction, exposed so the sub-agent runtime
    /// can receive exactly this pair (rather than re-reading the live options) when it is created
    /// lazily during an execution. A read-only accessor over <see cref="_toolAuthorization"/>: it
    /// adds no state and changes no behavior. <c>null</c> when authorization is off for this agent.
    /// </summary>
    internal ToolAuthorizationCapture? CapturedToolAuthorization => _toolAuthorization;

    private SubAgentManager? _subAgentManager;
    private SubAgentOptions? _subAgentSnapshot;
    private readonly object _subAgentLock = new();

    /// <summary>
    /// The single <see cref="BashTools"/> instance backing the bash tool, created once in the
    /// constructor. Creating it eagerly means the shell is resolved (and an unresolvable
    /// configuration fails) at agent construction, not on the first execution.
    /// </summary>
    private readonly BashTools? _bashTools;

    /// <summary>Human-readable description of the resolved bash shell, or null when bash is disabled.</summary>
    private readonly string? _resolvedBashShell;

    /// <summary>
    /// Human-readable description of the shell <c>execute_bash_command</c> will actually launch
    /// (e.g. <c>pwsh (auto: C:\path\to\pwsh.exe)</c>, <c>cmd.exe</c> or <c>/bin/bash</c>).
    /// Resolved once at construction. <c>null</c> when bash is disabled.
    /// </summary>
    public string? ResolvedBashShell => _resolvedBashShell;
    private int _subAgentManagerCreateCount;

    /// <summary>Test seam: how many times a sub-agent manager was created for this instance.</summary>
    internal int SubAgentManagerCreateCount => Volatile.Read(ref _subAgentManagerCreateCount);

    private bool IsSubAgentManagerCreated => Volatile.Read(ref _subAgentManagerCreateCount) > 0;

    private bool SubAgentsEffectivelyEnabled => _options.SubAgents != null || IsSubAgentManagerCreated;

    /// <summary>Tool names reserved by the sub-agent tool namespace.</summary>
    private static readonly HashSet<string> ReservedSubAgentToolNames =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "start_sub_agent", "await_sub_agents", "get_sub_agent_status", "list_sub_agent_models",
            "cancel_sub_agent"
        };

    internal static void ThrowOnReservedToolNames(IEnumerable<AITool> tools)
    {
        foreach (var tool in tools)
        {
            // Check AITool.Name on EVERY tool, not just invokable AIFunction instances:
            // non-invokable subtypes (e.g. AIFunctionDeclaration) also carry a Name.
            if (tool != null && ReservedSubAgentToolNames.Contains(tool.Name))
                throw new ArgumentException(
                    $"CustomTools contains a reserved name '{tool.Name}' that conflicts with the sub-agent tool namespace. Remove it or rename it.");
        }
    }

    /// <summary>
    /// Returns the shared sub-agent manager, creating it once (thread-safe) from a defensive
    /// snapshot of <see cref="AgentOptions.SubAgents"/>.
    /// </summary>
    private SubAgentManager? GetOrCreateSubAgentManager()
    {
        if (IsSubAgentManagerCreated) return _subAgentManager;
        lock (_subAgentLock)
        {
            if (IsSubAgentManagerCreated) return _subAgentManager;
            if (Volatile.Read(ref _disposed) != 0) return null;
            var source = _options.SubAgents;
            if (source is null) return null;

            var snapshot = new SubAgentOptions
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
                AttachmentSelectorLoader = source.AttachmentSelectorLoader
            };
            foreach (var model in source.AvailableModels)
                snapshot.AvailableModels.Add(model);

            _subAgentSnapshot = snapshot;
            // Hand over the pair captured at THIS agent's construction, not the live options: the
            // manager is created lazily during an execution, so reading _options here would let a
            // host change made after construction (but before the first execution) reach every
            // sub-agent this agent starts. Passing null here means "authorization off for this
            // agent", so a later enable on the live options cannot retro-guard its children either.
            _subAgentManager = new SubAgentManager(
                snapshot,
                _client,
                _options,
                _logger,
                CapturedToolAuthorization,
                _timeProvider);
            _subAgentManager.SubAgentChanged += OnSubAgentChanged;
            Interlocked.Increment(ref _subAgentManagerCreateCount);
            return _subAgentManager;
        }
    }

    /// <summary>
    /// Raised for every sub-agent lifecycle transition on this agent's sub-session manager,
    /// equivalent to <see cref="SubAgentManager.SubAgentChanged"/>. Subscribe here to observe
    /// sub-agents from the very first Running event without accessing the manager (created lazily;
    /// <see cref="ActiveSubAgentManager"/> may still be null).
    /// </summary>
    public event Action<SubAgentInfo>? SubAgentChanged;

    /// <summary>
    /// The shared sub-agent manager, when one has been created; otherwise null.
    /// Read-only, for host inspection only — hosts must shut down sub-agents via
    /// <see cref="DisposeAsync"/>, never by disposing this manager directly.
    /// Once created, the manager remains exposed here for the agent's lifetime,
    /// regardless of later mutations to AgentOptions.SubAgents (configuration is
    /// snapshotted at first creation).
    /// </summary>
    public SubAgentManager? ActiveSubAgentManager => IsSubAgentManagerCreated ? _subAgentManager : null;

    /// <summary>
    /// Shuts down the agent, cancelling and awaiting any running sub-agents. Idempotent.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        SubAgentManager? managerToDispose = null;
        lock (_subAgentLock)
        {
            if (IsSubAgentManagerCreated)
                managerToDispose = _subAgentManager;
        }

        if (managerToDispose is not null)
        {
            await managerToDispose.DisposeAsync().ConfigureAwait(false);
            // Unsubscribe only AFTER disposal completes so disposal-triggered
            // Cancelled terminal events are still forwarded to agent-level subscribers.
            managerToDispose.SubAgentChanged -= OnSubAgentChanged;
        }
    }

    /// <summary>Creates an agent using the supplied model client and options.</summary>
    /// <param name="client">The chat client used for agent responses.</param>
    /// <param name="options">Tool, prompt, and context-management configuration for the agent.</param>
    public CodingAgent(IChatClient client, AgentOptions options)
    {
        _client = client;
        _sanitizingClient = new ToolCallNameSanitizingChatClient(client);
        _options = options;
        _timeProvider = options.TimeProvider ?? TimeProvider.System;
        _logger = options.Logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        // When no dedicated compaction client is configured, the compactor shares the main client
        // and ALWAYS uses cache-friendly auto-compaction (replay the session verbatim as the
        // provider's cached prefix). The flag is captured at construction, so later mutations of
        // options.CompactionClient cannot change the compaction strategy.
        _compactor = new ContextCompactor(
            options.CompactionClient ?? client,
            _logger,
            sharesClientWithAgent: options.CompactionClient is null && !options.ForceBoundedCompaction);

        // Capture the authorization pair ONCE. Both members are read here (in
        // ToolAuthorizationCapture.Capture) and never again, so enabling, disabling, replacing or
        // re-correlating the options afterwards can only affect agents constructed later.
        _toolAuthorization = ToolAuthorizationCapture.Capture(options);

        if (SubAgentsEffectivelyEnabled)
            ThrowOnReservedToolNames(options.CustomTools);

        // Resolve the shell once, here, so a misconfigured bash tool fails at construction
        // rather than on the first command (or never surfaces on a code path that never runs).
        if (options.EnableBash)
        {
            _bashTools = new BashTools(
                options.WorkDirectory,
                timeoutMs: options.BashTimeoutMs,
                logger: _logger,
                shellPathOverride: options.BashShellPath,
                shellArgsFormat: options.BashShellArgsFormat,
                shell: options.BashShell,
                protectHomeDirectory: options.BashHomeGuard,
                commandExecutor: options.BashCommandExecutor);
            _resolvedBashShell = _bashTools.ResolvedShellDescription;
        }
    }

    /// <summary>
    /// Returns <paramref name="tool"/> wrapped in the single authorization boundary when this agent
    /// captured an authorization callback, or exactly <paramref name="tool"/> unchanged when it did
    /// not — so the no-callback tool surface (instances, names, schemas, usage bindings) is
    /// byte-identical to what SharpCoder registered before authorization existed.
    /// </summary>
    private AITool Guard(AITool tool)
    {
        var capture = _toolAuthorization;
        if (capture is null) return tool;

        if (tool is not AIFunction function)
        {
            // Fail closed: a custom tool that is not locally invokable (for example an
            // AIFunctionDeclaration, or a provider-executed tool) cannot pass the authorization
            // boundary, so an agent that promises a check for every tool must not offer it at all.
            throw new InvalidOperationException(
                $"CustomTools contains the tool '{tool?.Name}', which is a {tool?.GetType().Name} and not an invokable AIFunction. " +
                $"When {nameof(AgentOptions.AuthorizeTool)} is set, every custom tool must be an invokable AIFunction so it can be authorized before it runs.");
        }

        return ToolAuthorizationGuard.Wrap(
            function,
            capture.AuthorizeTool,
            capture.CorrelationId,
            _logger,
            _options.ToolAuthorizationSubAgentId);
    }

    private void OnSubAgentChanged(SubAgentInfo info)
    {
        Delegate[]? handlers;
        try
        {
            handlers = SubAgentChanged?.GetInvocationList();
        }
        catch (Exception ex)
        {
            try { _logger.LogWarning(ex, "Failed to enumerate CodingAgent.SubAgentChanged handlers."); }
            catch { }
            return;
        }
        if (handlers is null || handlers.Length == 0) return;
        foreach (var handler in handlers)
        {
            try
            {
                var fresh = new SubAgentInfo
                {
                    Id = info.Id,
                    RunKey = info.RunKey,
                    Task = info.Task,
                    Status = info.Status,
                    StartedAt = info.StartedAt,
                    CompletedAt = info.CompletedAt,
                    Elapsed = info.Elapsed,
                    Model = info.Model,
                    Summary = info.Summary,
                    Error = info.Error,
                    InputTokens = info.InputTokens,
                    OutputTokens = info.OutputTokens,
                    Usage = info.Usage?.Clone()
                };
                ((Action<SubAgentInfo>)handler)(fresh);
            }
            catch (Exception ex)
            {
                try { _logger.LogWarning(ex, "CodingAgent.SubAgentChanged handler threw an exception."); }
                catch { /* A faulting logger must never skip subsequent observers. */ }
            }
        }
    }

    /// <summary>
    /// Execute a task as a single-turn (stateless) conversation.
    /// For multi-turn, use the overload that accepts an <see cref="AgentSession"/>.
    /// </summary>
    /// <param name="taskDescription">The task to perform in a stateless single-turn conversation.</param>
    /// <param name="ct">Cancels the execution.</param>
    /// <returns>The execution result, with status <c>Success</c>, <c>MaxStepsReached</c>, or <c>Error</c>.</returns>
    /// <exception cref="ObjectDisposedException">Thrown on call when the agent is already disposed; if disposal occurs after the wrapper guard, raised through the returned task by the async overload's disposal checks.</exception>
    /// <exception cref="OperationCanceledException">Propagated through the returned task when execution is cancelled.</exception>
    /// <exception cref="HttpRequestException">Propagated through the returned task when a model request fails with an HTTP error.</exception>
    public Task<AgentResult> ExecuteAsync(string taskDescription, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(CodingAgent));
        return ExecuteAsync(null, taskDescription, images: null, ct);
    }

    /// <summary>
    /// Execute a task as a single-turn (stateless) conversation with optional image attachments.
    /// For multi-turn, use the overload that accepts an <see cref="AgentSession"/>.
    /// </summary>
    /// <param name="taskDescription">The task to perform in a stateless single-turn conversation.</param>
    /// <param name="images">Optional image attachments included with the user message; null or empty sends no images.</param>
    /// <param name="ct">Cancels the execution.</param>
    /// <returns>The execution result, with status <c>Success</c>, <c>MaxStepsReached</c>, or <c>Error</c>.</returns>
    /// <exception cref="ObjectDisposedException">Thrown on call when the agent is already disposed; if disposal occurs after the wrapper guard, raised through the returned task by the async overload's disposal checks.</exception>
    /// <exception cref="OperationCanceledException">Propagated through the returned task when execution is cancelled.</exception>
    /// <exception cref="HttpRequestException">Propagated through the returned task when a model request fails with an HTTP error.</exception>
    public Task<AgentResult> ExecuteAsync(string taskDescription, IReadOnlyList<ImageAttachment>? images, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(CodingAgent));
        return ExecuteAsync(null, taskDescription, images, ct);
    }

    /// <summary>
    /// Execute a task within a session, preserving conversation history across calls.
    /// Pass null for a stateless single-turn execution.
    /// </summary>
    /// <param name="session">Conversation state to preserve across calls; null runs statelessly.</param>
    /// <param name="userMessage">The message to send to the model.</param>
    /// <param name="ct">Cancels the execution.</param>
    /// <returns>The execution result, with status <c>Success</c>, <c>MaxStepsReached</c>, or <c>Error</c>.</returns>
    /// <exception cref="ObjectDisposedException">Thrown on call when the agent is already disposed; if disposal occurs after the wrapper guard, raised through the returned task by the async overload's disposal checks.</exception>
    /// <exception cref="OperationCanceledException">Propagated through the returned task when execution is cancelled.</exception>
    /// <exception cref="HttpRequestException">Propagated through the returned task when a model request fails with an HTTP error.</exception>
    /// <remarks>
    /// If the provider rejects the request with a context-overflow error, the session is force-compacted
    /// and the request retried once before any error is reported, mirroring the streaming path.
    /// </remarks>
    public Task<AgentResult> ExecuteAsync(AgentSession? session, string userMessage, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(CodingAgent));
        return ExecuteAsync(session, userMessage, images: null, ct);
    }

    /// <summary>
    /// Execute a task within a session, preserving conversation history across calls,
    /// with optional image attachments.
    /// Pass null for a stateless single-turn execution.
    /// </summary>
    /// <param name="session">Conversation state to preserve across calls; null runs statelessly.</param>
    /// <param name="userMessage">The message to send to the model.</param>
    /// <param name="images">Optional image attachments included with the user message; null or empty sends no images.</param>
    /// <param name="ct">Cancels the execution.</param>
    /// <returns>The execution result, with status <c>Success</c>, <c>MaxStepsReached</c>, or <c>Error</c>; handled failures are returned with status <c>Error</c>.</returns>
    /// <exception cref="ObjectDisposedException">Thrown through the returned task when this agent is disposed before or during execution.</exception>
    /// <exception cref="OperationCanceledException">Propagated through the returned task when execution is cancelled.</exception>
    /// <exception cref="HttpRequestException">Propagated through the returned task when a model request fails with an HTTP error.</exception>
    public async Task<AgentResult> ExecuteAsync(AgentSession? session, string userMessage, IReadOnlyList<ImageAttachment>? images, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(CodingAgent));
        _logger.LogInformation("Starting coding agent task in {Dir}", _options.WorkDirectory);

        var turnStartedUtc = _timeProvider.GetUtcNow();
        var turnStartTimestamp = _timeProvider.GetTimestamp();
        var turnStartLocalDate = TimeZoneInfo.ConvertTime(turnStartedUtc, _timeProvider.LocalTimeZone).Date;

        // Execution-local recording: created before anything can call a model, so the usage of this
        // execution can never mix with a concurrent execution on the same agent.
        var recorder = new UsageRecorder(_options, session, _logger);

        // Build the request options first: the cache-friendly compaction path reproduces them
        // (system instructions and tool definitions) so the replayed prefix can be served from the
        // provider's prompt cache.
        var chatOptions = BuildChatOptions(recorder, ct);

        // Auto-compact before building messages if session is large. The compaction's summary
        // call is recorded into this execution's summary (UsageSource.Compaction).
        if (session != null)
        {
            await _compactor.CompactIfNeededAsync(
                session, _options, recorder, chatOptions, BuildSystemPrompt(), ct);
        }

        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(CodingAgent));

        var messages = BuildMessages(session, userMessage, images);
        var activeUserMessage = messages[messages.Count - 1];
        StampTurnStartUserMessage(activeUserMessage, session, messages, turnStartedUtc, RuntimeBudgetMode.SdkRounds);

        var attemptState = CreateSdkAttemptState(session, messages, turnStartTimestamp, turnStartLocalDate);
        var (wrappedClient, recordingClient) = BuildWrappedClientWithRecord(recorder, attemptState);

        // Capture diagnostics before the LLM call so they're available even on failure
        var diagnostics = BuildDiagnostics(messages, chatOptions, userMessage, session);

        try
        {
            // One overflow retry: when the provider rejects the prompt as too large, compact the
            // session and retry the request once with the reduced history — mirroring the
            // streaming path. If compaction is impossible (too few messages) or the retry also
            // fails, the exception flows to the handlers below unchanged.
            var overflowRetried = false;
            ChatResponse response;
            while (true)
            {
                try
                {
                    response = await wrappedClient.GetResponseAsync(messages, chatOptions, ct);
                    break;
                }
                catch (Exception overflow) when (!overflowRetried
                    && session != null
                    && ContextCompactor.IsContextOverflowError(overflow))
                {
                    overflowRetried = true;
                    _logger.LogWarning(overflow, "Context overflow — compacting and retrying");
                    if (!await _compactor.ForceCompactAsync(
                            session, _options, recorder, CompactionCheckpointReason.Overflow, ct))
                        throw;
                    messages = BuildMessages(session, userMessage, images);
                    activeUserMessage = messages[messages.Count - 1];
                    StampTurnStartUserMessage(activeUserMessage, session, messages, turnStartedUtc, RuntimeBudgetMode.SdkRounds);
                    attemptState.Reset(initialAnchorTokens: 0, initialAccountedCount: 0);
                    recordingClient.ResetRoundInputTokens();
                    diagnostics = BuildDiagnostics(messages, chatOptions, userMessage, session);
                }
            }
            attemptState.CaptureFinalRoundTokens(recordingClient);
            ct.ThrowIfCancellationRequested();
            var toolCalls = AgentResult.CountToolCalls(response.Messages);
            var finalText = response.Text ?? "No text response.";

            // Log token usage (always, even without a session)
            if (response.Usage != null)
            {
                _logger.LogInformation(
                    "Usage: inputTokens={InputTokens}, outputTokens={OutputTokens}, totalTokens={TotalTokens}",
                    response.Usage.InputTokenCount, response.Usage.OutputTokenCount, response.Usage.TotalTokenCount);
            }

            // Build the committed transcript once so both AgentSession.MessageHistory and
            // AgentResult.Messages contain the exact same stamped tool results and any
            // tool-injected attachment messages (including for stateless session == null runs).
            var committedMessages = attemptState.BuildCommittedResponseMessages(response.Messages);

            // Update session with new messages. Cumulative token counters and session.Usage were
            // already updated by the recorder as each model call ended.
            if (session != null)
            {
                UpdateSession(session, activeUserMessage, response, recordingClient, attemptState, turnStartedUtc, committedMessages);
            }

            if (response.FinishReason == ChatFinishReason.ToolCalls)
            {
                _logger.LogWarning(
                    "Agent reached MaxSteps limit ({MaxSteps}) with {ToolCalls} tool calls. Task may be incomplete.",
                    _options.MaxSteps, toolCalls);
                return BuildResult("MaxStepsReached", finalText, response, toolCalls, diagnostics, recorder, committedMessages);
            }

            _logger.LogInformation("Task complete ({ToolCalls} tool calls).", toolCalls);
            return BuildResult("Success", finalText, response, toolCalls, diagnostics, recorder, committedMessages);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArgumentOutOfRangeException ex)
        {
            _logger.LogError(ex, "SDK ArgumentOutOfRangeException — likely a malformed LLM response. Messages sent: {Count}", messages.Count);
            return new AgentResult
            {
                Status = "Error",
                Message = $"SDK error (malformed LLM response): {ex.Message}",
                Diagnostics = diagnostics,
                TokenUsage = recorder.Summary.Snapshot()
            };
        }
        catch (HttpRequestException)
        {
            throw; // Propagate HTTP errors so callers can retry
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent execution failed.");
            return new AgentResult
            {
                Status = "Error",
                Message = ex.Message,
                Diagnostics = diagnostics,
                TokenUsage = recorder.Summary.Snapshot()
            };
        }
    }

    /// <summary>
    /// Execute a task with streaming, yielding incremental text updates as they arrive.
    /// The final update has <see cref="StreamingUpdateKind.Completed"/> with the full <see cref="AgentResult"/>.
    /// </summary>
    /// <param name="session">Conversation state to preserve across calls; null runs statelessly.</param>
    /// <param name="userMessage">The message to send to the model.</param>
    /// <param name="ct">Cancels stream enumeration and execution.</param>
    /// <returns>An update sequence whose final update is <see cref="StreamingUpdateKind.Completed"/> with the complete <see cref="AgentResult"/>.</returns>
    /// <exception cref="ObjectDisposedException">Raised by the first <see cref="IAsyncEnumerator{T}.MoveNextAsync"/> when the agent is disposed before enumeration begins or is disposed during execution.</exception>
    /// <exception cref="OperationCanceledException">Propagated by <see cref="IAsyncEnumerator{T}.MoveNextAsync"/> during enumeration when execution is cancelled, potentially after earlier updates were yielded.</exception>
    /// <exception cref="HttpRequestException">Propagated by <see cref="IAsyncEnumerator{T}.MoveNextAsync"/> during enumeration when a model request fails with an HTTP error, potentially after earlier updates were yielded.</exception>
    public IAsyncEnumerable<StreamingUpdate> ExecuteStreamingAsync(
        AgentSession? session,
        string userMessage,
        CancellationToken ct = default)
    {
        return ExecuteStreamingAsync(session, userMessage, images: null, ct);
    }

    /// <summary>
    /// Manually compacts <paramref name="session"/> using this agent's configured compaction
    /// strategy (provider-cache replay when sharing the main client, or bounded summarization when a
    /// dedicated <see cref="AgentOptions.CompactionClient"/> is configured), bypassing threshold and
    /// <see cref="AgentOptions.EnableAutoCompaction"/> checks.
    /// </summary>
    /// <param name="session">The session whose conversation history should be compacted.</param>
    /// <param name="ct">Cancels the compaction summary request.</param>
    /// <returns>
    /// <c>true</c> if history was compacted; <c>false</c> when there are too few messages to
    /// compact, summarization returned no content, or a handled summarization error occurred.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="session"/> is <c>null</c>.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the agent has already been disposed.</exception>
    /// <exception cref="OperationCanceledException">Propagated when <paramref name="ct"/> cancels the summary request.</exception>
    public Task<bool> CompactAsync(AgentSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(CodingAgent));

        var recorder = new UsageRecorder(_options, session, _logger);
        var chatOptions = BuildChatOptions(recorder, ct);
        return _compactor.CompactIfNeededAsync(
            session,
            _options,
            recorder,
            chatOptions,
            BuildSystemPrompt(),
            force: true,
            CompactionCheckpointReason.Manual,
            ct);
    }

    /// <summary>
    /// Execute a task with streaming, yielding incremental text updates as they arrive,
    /// with optional image attachments.
    /// The final update has <see cref="StreamingUpdateKind.Completed"/> with the full <see cref="AgentResult"/>.
    /// </summary>
    /// <param name="session">Conversation state to preserve across calls; null runs statelessly.</param>
    /// <param name="userMessage">The message to send to the model.</param>
    /// <param name="images">Optional image attachments included with the user message; null or empty sends no images.</param>
    /// <param name="ct">Cancels stream enumeration and execution.</param>
    /// <returns>An update sequence whose final update is <see cref="StreamingUpdateKind.Completed"/> with the complete <see cref="AgentResult"/>.</returns>
    /// <exception cref="ObjectDisposedException">Raised on the first <see cref="IAsyncEnumerator{T}.MoveNextAsync"/> when the agent is disposed before enumeration begins or is disposed during execution.</exception>
    /// <exception cref="OperationCanceledException">Propagated by <see cref="IAsyncEnumerator{T}.MoveNextAsync"/> during enumeration when execution is cancelled, potentially after earlier updates were yielded.</exception>
    /// <exception cref="HttpRequestException">Propagated by <see cref="IAsyncEnumerator{T}.MoveNextAsync"/> during enumeration when a model request fails with an HTTP error; it may occur after earlier updates were yielded.</exception>
    public async IAsyncEnumerable<StreamingUpdate> ExecuteStreamingAsync(
        AgentSession? session,
        string userMessage,
        IReadOnlyList<ImageAttachment>? images,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(CodingAgent));
        _logger.LogInformation("Starting streaming coding agent task in {Dir}", _options.WorkDirectory);

        var turnStartedUtc = _timeProvider.GetUtcNow();
        var turnStartTimestamp = _timeProvider.GetTimestamp();
        var turnStartLocalDate = TimeZoneInfo.ConvertTime(turnStartedUtc, _timeProvider.LocalTimeZone).Date;

        // Execution-local recording: created before anything can call a model, so the usage of this
        // execution can never mix with a concurrent execution on the same agent.
        var recorder = new UsageRecorder(_options, session, _logger);

        // One ChatOptions instance for the WHOLE execution. The cache-friendly compaction path
        // reproduces it (system instructions and tool definitions), so it must be the exact object
        // used by every model request of this execution — including the streaming tool loop.
        var chatOptions = BuildChatOptions(recorder, ct);

        if (session != null)
        {
            // Compaction usage is recorded into this execution's summary (UsageSource.Compaction).
            await _compactor.CompactIfNeededAsync(
                session, _options, recorder, chatOptions, BuildSystemPrompt(), ct);
        }

        // When ShowToolCallsInStream is enabled, handle the tool loop manually
        // so we can inject markdown-formatted tool call text at the right position.
        if (_options.ShowToolCallsInStream)
        {
            await foreach (var update in StreamWithToolCallsAsync(
                session, userMessage, images, recorder, chatOptions, useStreaming: true,
                turnStartedUtc, turnStartTimestamp, turnStartLocalDate, ct))
                yield return update;
            yield break;
        }

        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(CodingAgent));

        var messages = BuildMessages(session, userMessage, images);
        var activeUserMessage = messages[messages.Count - 1];
        StampTurnStartUserMessage(activeUserMessage, session, messages, turnStartedUtc, RuntimeBudgetMode.SdkRounds);

        var attemptState = CreateSdkAttemptState(session, messages, turnStartTimestamp, turnStartLocalDate);
        var (wrappedClient, recordingClient) = BuildWrappedClientWithRecord(recorder, attemptState);
        var diagnostics = BuildDiagnostics(messages, chatOptions, userMessage, session);

        var updates = new List<ChatResponseUpdate>();
        Exception? streamError = null;

        // Manually iterate the stream so we can catch errors from MoveNextAsync
        // while still yielding text deltas (yield is not allowed inside try-catch,
        // but IS allowed inside try-finally).
        var enumerator = wrappedClient.GetStreamingResponseAsync(messages, chatOptions, ct)
            .GetAsyncEnumerator(ct);
        try
        {
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (HttpRequestException)
                {
                    throw; // Propagate HTTP errors so callers can retry
                }
                catch (Exception ex) when (_options.RethrowStreamingNotImplemented &&
                                               ex is NotImplementedException or NotSupportedException)
                {
                    // Host-managed sub-agent compatibility path: let the manager detect a
                    // legacy non-streaming client before the stream turns this into an Error.
                    throw;
                }
                catch (Exception ex)
                {
                    streamError = ex;
                    break;
                }

                if (!hasNext) break;

                var update = enumerator.Current;
                updates.Add(update);

                if (!string.IsNullOrEmpty(update.Text))
                {
                    yield return StreamingUpdate.TextDelta(update.Text);
                }
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }

        if (streamError != null)
        {
            _logger.LogError(streamError, "Streaming agent execution failed.");
            yield return StreamingUpdate.Completed(new AgentResult
            {
                Status = "Error",
                Message = streamError.Message,
                Diagnostics = diagnostics,
                TokenUsage = recorder.Summary.Snapshot(),
            });
            yield break;
        }

        // Build a ChatResponse from the accumulated stream updates for session tracking
        var response = BuildResponseFromUpdates(updates);
        attemptState.CaptureFinalRoundTokens(recordingClient);
        ct.ThrowIfCancellationRequested();
        var toolCalls = AgentResult.CountToolCalls(response.Messages);
        var finalText = BuildDisplayText(updates);
        if (string.IsNullOrEmpty(finalText)) finalText = "No text response.";

        if (response.Usage != null)
        {
            _logger.LogInformation(
                "Usage: inputTokens={InputTokens}, outputTokens={OutputTokens}, totalTokens={TotalTokens}",
                response.Usage.InputTokenCount, response.Usage.OutputTokenCount, response.Usage.TotalTokenCount);
        }

        var committedMessages = attemptState.BuildCommittedResponseMessages(response.Messages);

        if (session != null)
        {
            UpdateSession(session, activeUserMessage, response, recordingClient, attemptState, turnStartedUtc, committedMessages);
        }

        if (response.FinishReason == ChatFinishReason.ToolCalls)
        {
            _logger.LogWarning(
                "Agent reached MaxSteps limit ({MaxSteps}) with {ToolCalls} tool calls. Task may be incomplete.",
                _options.MaxSteps, toolCalls);
            yield return StreamingUpdate.Completed(
                BuildResult("MaxStepsReached", finalText, response, toolCalls, diagnostics, recorder, committedMessages));
        }
        else
        {
            _logger.LogInformation("Streaming task complete ({ToolCalls} tool calls).", toolCalls);
            yield return StreamingUpdate.Completed(
                BuildResult("Success", finalText, response, toolCalls, diagnostics, recorder, committedMessages));
        }
    }

    /// <summary>
    /// Internal compatibility entry point used by <see cref="SubAgents.SubAgentManager"/> for legacy
    /// non-streaming clients that throw <see cref="NotImplementedException"/> or
    /// <see cref="NotSupportedException"/> from <c>GetStreamingResponseAsync</c>. Feeds
    /// <c>GetResponseAsync</c> responses through the same manual session-backed tool dispatcher,
    /// per-call <c>MaxSteps</c> budget, overflow recovery, mid-loop compaction and terminal-answer
    /// extraction as the streaming path (never <see cref="FunctionInvokingChatClient"/>).
    /// </summary>
    internal async Task<AgentResult> ExecuteManualToolLoopNonStreamingAsync(
        AgentSession? session,
        string userMessage,
        IReadOnlyList<ImageAttachment>? images,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(CodingAgent));
        _logger.LogInformation("Starting legacy non-streaming manual tool loop in {Dir}", _options.WorkDirectory);

        var turnStartedUtc = _timeProvider.GetUtcNow();
        var turnStartTimestamp = _timeProvider.GetTimestamp();
        var turnStartLocalDate = TimeZoneInfo.ConvertTime(turnStartedUtc, _timeProvider.LocalTimeZone).Date;

        var recorder = new UsageRecorder(_options, session, _logger);
        var chatOptions = BuildChatOptions(recorder, ct);
        if (session != null)
        {
            await _compactor.CompactIfNeededAsync(
                session, _options, recorder, chatOptions, BuildSystemPrompt(), ct).ConfigureAwait(false);
        }

        AgentResult? completed = null;
        await foreach (var update in StreamWithToolCallsAsync(
            session, userMessage, images, recorder, chatOptions, useStreaming: false,
            turnStartedUtc, turnStartTimestamp, turnStartLocalDate, ct).ConfigureAwait(false))
        {
            if (update.Kind == StreamingUpdateKind.Completed)
                completed = update.Result;
        }

        return completed ?? new AgentResult
        {
            Status = "Error",
            Message = "Agent produced no result.",
            TokenUsage = recorder.Summary.Snapshot(),
        };
    }

    /// <summary>
    /// Streaming (or legacy non-streaming) path that handles the tool invocation loop manually,
    /// injecting markdown-formatted tool call info into the text stream.
    /// Every round (including one that fails with a context overflow and is retried) goes through a
    /// recording client, so this execution records each round's usage exactly once.
    /// </summary>
    private async IAsyncEnumerable<StreamingUpdate> StreamWithToolCallsAsync(
        AgentSession? session,
        string userMessage,
        IReadOnlyList<ImageAttachment>? images,
        UsageRecorder recorder,
        ChatOptions chatOptions,
        bool useStreaming,
        DateTimeOffset turnStartedUtc,
        long turnStartTimestamp,
        DateTime turnStartLocalDate,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(CodingAgent));

        var messages = BuildMessages(session, userMessage, images);
        var activeUserMessage = messages[messages.Count - 1];
        StampTurnStartUserMessage(activeUserMessage, session, messages, turnStartedUtc, RuntimeBudgetMode.ManualSteps);
        var diagnostics = BuildDiagnostics(messages, chatOptions, userMessage, session);

        long lastReportedInputTokens = session is not null && session.LastKnownContextTokens > 0
            ? session.LastKnownContextTokens
            : 0;
        int accountedMessageCount = lastReportedInputTokens > 0
            ? RuntimeContextFormatter.ComputeInitialAccountedCount(messages, session)
            : 0;

        // Outbound stack: RuntimeContextProjectingChatClient -> UsageRecordingChatClient ->
        // ToolCallNameSanitizingChatClient -> _client.
        var recordingClient = new UsageRecordingChatClient(
            _sanitizingClient,
            recorder,
            ignoreUnsupportedStreaming: useStreaming && _options.RethrowStreamingNotImplemented);
        var outboundClient = new RuntimeContextProjectingChatClient(recordingClient);

        var allResponseMessages = new List<ChatMessage>();
        int totalToolCalls = 0;
        int steps = 0;
        int round = 0;
        var budgetExhausted = false;
        var overflowRetriedThisRound = false;
        // Synthetic user messages carrying tool-loaded attachments that have not yet been consumed
        // by a successful provider round; protected from mid-loop compaction & overflow recovery.
        List<ChatMessage>? unconsumedAttachmentMessages = null;
        string? lastModelId = null;
        // Terminal tool-free round text is tracked separately from the aggregate narration.
        // Sub-agents return this value so a progress sentence from an earlier tool round is
        // never mistaken for their final answer.
        string? terminalResponseText = null;
        UsageDetails? lastUsage = null;
        var structured = _options.EmitStructuredToolUpdates;

        while (steps <= _options.MaxSteps)
        {
            // Run one round from the raw client (no FunctionInvokingChatClient).
            var streamUpdates = useStreaming ? new List<ChatResponseUpdate>() : null;
            ChatResponse? nonStreamResponse = null;
            Exception? streamError = null;

            // This wrapper is reused across rounds. Do not let a round that reports no usage
            // carry the previous round's exact prompt size forward.
            recordingClient.ResetRoundInputTokens();
            var sentMessageCount = messages.Count;
            if (useStreaming)
            {
                var enumerator = outboundClient.GetStreamingResponseAsync(messages, chatOptions, ct)
                    .GetAsyncEnumerator(ct);
                try
                {
                    while (true)
                    {
                        bool hasNext;
                        try { hasNext = await enumerator.MoveNextAsync(); }
                        catch (OperationCanceledException) { throw; }
                        catch (HttpRequestException ex) when (!ContextCompactor.IsContextOverflowError(ex)) { throw; }
                        catch (Exception ex) when (_options.RethrowStreamingNotImplemented &&
                                                   ex is NotImplementedException or NotSupportedException)
                        {
                            // Host-managed sub-agent compatibility path: the manager may retry a
                            // legacy non-streaming client only while the provider has not produced
                            // any raw update. A usage-only update is invisible publicly but proves
                            // the request was accepted; replaying it could duplicate work/billing.
                            if (recordingClient.ReceivedAnyUpdate)
                                throw new StreamingCompatibilityException(ex);
                            throw;
                        }
                        catch (StreamingCompatibilityException)
                        {
                            throw;
                        }
                        catch (Exception ex) { streamError = ex; break; }

                        if (!hasNext) break;

                        var update = enumerator.Current;
                        streamUpdates!.Add(update);

                        if (!string.IsNullOrEmpty(update.Text))
                            yield return StreamingUpdate.TextDelta(update.Text);
                    }
                }
                finally
                {
                    await enumerator.DisposeAsync();
                }
            }
            else
            {
                try
                {
                    nonStreamResponse = await outboundClient.GetResponseAsync(messages, chatOptions, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (HttpRequestException ex) when (!ContextCompactor.IsContextOverflowError(ex)) { throw; }
                catch (Exception ex) { streamError = ex; }
            }

            if (streamError != null)
            {
                if (!overflowRetriedThisRound && ContextCompactor.IsContextOverflowError(streamError))
                {
                    _logger.LogWarning(streamError, "Context overflow — compacting and retrying once");
                    var beforeTokens = UsageEstimator.EstimateMessagesTokens(
                        messages.Skip(messages.Count > 0 && messages[0].Role == ChatRole.System ? 1 : 0));
                    var protectedForOverflow = BuildProtectedMessages(activeUserMessage, unconsumedAttachmentMessages);
                    if (await _compactor.ForceCompactLiveAsync(
                            session, messages, _options, recorder, protectedForOverflow,
                            CompactionCheckpointReason.Overflow, ct).ConfigureAwait(false))
                    {
                        var afterTokens = UsageEstimator.EstimateMessagesTokens(
                            messages.Skip(messages.Count > 0 && messages[0].Role == ChatRole.System ? 1 : 0));
                        // Retry only when compaction actually reduced the prompt size. Replacing
                        // several short messages with a longer summary reduces message count while
                        // increasing prompt tokens, which must never be retried.
                        if (afterTokens < beforeTokens)
                        {
                            overflowRetriedThisRound = true;
                            lastReportedInputTokens = 0;
                            accountedMessageCount = 0;
                            // The live list is authoritative after mid-loop compaction: it holds
                            // the in-flight assistant/tool exchanges that are not in
                            // session.MessageHistory yet. Retrying from a rebuilt session would
                            // drop those rounds.
                            activeUserMessage = messages.LastOrDefault(m => ReferenceEquals(m, activeUserMessage))
                                ?? messages[messages.Count - 1];
                            continue;
                        }

                        _logger.LogWarning(
                            "Context overflow compaction did not reduce the live prompt ({Before} -> {After} estimated tokens); not retrying the same request.",
                            beforeTokens, afterTokens);
                    }
                }

                _logger.LogError(streamError, "Streaming agent execution failed.");
                yield return StreamingUpdate.Completed(new AgentResult
                {
                    Status = "Error",
                    Message = streamError.Message,
                    Diagnostics = diagnostics,
                    TokenUsage = recorder.Summary.Snapshot(),
                });
                yield break;
            }

            // A successful model response starts a new logical round, so the next overflow may be
            // retried once and any tool-loaded attachments from the prior round have now been
            // consumed by the provider. The flag stays set across a retry of the SAME failing request.
            overflowRetriedThisRound = false;
            unconsumedAttachmentMessages = null;

            // Reconstruct the response from streaming updates or use the legacy non-streaming response.
            var response = useStreaming ? streamUpdates!.ToChatResponse() : nonStreamResponse!;
            if (response.ModelId != null) lastModelId = response.ModelId;
            if (response.Usage != null) lastUsage = response.Usage;

            var roundInputTokens = recordingClient.LastRoundInputTokens ?? response.Usage?.InputTokenCount;
            if (roundInputTokens is > 0)
            {
                lastReportedInputTokens = roundInputTokens.Value;
                accountedMessageCount = sentMessageCount;
                if (session != null)
                {
                    session.LastKnownContextTokens = roundInputTokens.Value;
                    var sysOffset = messages.Count > 0 && messages[0].Role == ChatRole.System ? 1 : 0;
                    session.LastKnownContextMessageCount = Math.Max(0, sentMessageCount - sysOffset);
                }
            }

            // Reconstruct the response from streaming updates
            if (response.Messages.Any(m => m.Contents.OfType<FunctionCallContent>().Any()))
            {
                // A tool-call round is followed by another model call. Any final answer
                // belongs to that later tool-free round.
                terminalResponseText = null;
            }
            else
            {
                terminalResponseText = string.Join("\n\n",
                    response.Messages
                        .Where(m => m.Role == ChatRole.Assistant)
                        .Select(m => m.Text)
                        .Where(t => !string.IsNullOrEmpty(t)));
            }

            // Track response messages for session
            foreach (var msg in response.Messages)
                allResponseMessages.Add(msg);

            // Extract tool calls from the response
            var functionCalls = response.Messages
                .SelectMany(m => m.Contents)
                .OfType<FunctionCallContent>()
                .ToList();

            if (functionCalls.Count == 0)
            {
                // No tool calls — final text response. Add to messages before breaking.
                foreach (var msg in response.Messages)
                    messages.Add(msg);
                break;
            }

            // Add assistant response (containing tool calls) to the conversation
            foreach (var msg in response.Messages)
                messages.Add(msg);

            // Process each tool call, but never exceed the step budget. A model can return a
            // batch containing more calls than the remaining budget allows; the calls beyond the
            // budget are not executed and do not get to run side effects. Every skipped call still
            // gets a durable error result so the persisted transcript remains a valid protocol
            // exchange (each assistant tool call has one matching tool result) when the session is
            // resumed on the next turn.
            var processedInBatch = 0;
            var executedBatch = new List<(FunctionResultContent Frc, TimeSpan Elapsed, long FinishedTimestamp, DateTimeOffset FinishedUtc)>(functionCalls.Count);
            List<(string ToolName, IReadOnlyList<ImageAttachment> Attachments)>? batchAttachments = null;
            var batchAttachmentBudget = new ToolAttachmentInjection.BatchBudget();
            foreach (var fc in functionCalls)
            {
                if (steps >= _options.MaxSteps)
                {
                    budgetExhausted = true;
                    break;
                }

                steps++;
                totalToolCalls++;
                processedInBatch++;

                var arguments = fc.Arguments ?? new Dictionary<string, object?>();
                // A defensive snapshot keeps the structured payload stable even if a tool mutates
                // the argument dictionary while running.
                var argumentSnapshot = new Dictionary<string, object?>(arguments, StringComparer.Ordinal);

                if (structured)
                {
                    yield return StreamingUpdate.ToolStarted(new ToolCallUpdate
                    {
                        Name = fc.Name,
                        CallId = fc.CallId,
                        Arguments = argumentSnapshot,
                    });
                }

                // Yield formatted tool call as markdown (unchanged for existing hosts).
                var argsStr = FormatToolCallArgs(fc.Arguments);
                yield return StreamingUpdate.TextDelta($"\n\n`🔧 {fc.Name}({argsStr})`\n");

                // Find and invoke the matching tool
                var tool = chatOptions.Tools?.OfType<AIFunction>().FirstOrDefault(f => f.Name == fc.Name);
                object? result = null;
                var isError = false;
                var toolStartTimestamp = _timeProvider.GetTimestamp();
                ToolCallFacts? facts = null;
                if (tool != null)
                {
                    try
                    {
                        // Built-in tools publish structured metrics into this async-local scope;
                        // hosts consume ToolCallUpdate.Facts instead of scraping the result text.
                        var invokeArgs = new AIFunctionArguments(fc.Arguments ?? new Dictionary<string, object?>());
                        IReadOnlyList<ImageAttachment>? publishedAttachments = null;
                        facts = await ToolCallMetrics.CaptureAsync(async () =>
                        {
                            publishedAttachments = await ToolAttachmentInjection.CaptureAsync(async () =>
                            {
                                result = await tool.InvokeAsync(invokeArgs, ct);
                            }, batchAttachmentBudget).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                        if (publishedAttachments is { Count: > 0 })
                        {
                            batchAttachments ??= new List<(string, IReadOnlyList<ImageAttachment>)>();
                            batchAttachments.Add((fc.Name, publishedAttachments));
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException ex)
                    {
                        // Authorization callback-local cancellations are converted into the fixed
                        // authorization refusal inside ToolAuthorizationGuard. An
                        // OperationCanceledException reaching here while the turn token is live
                        // came from the tool body itself (for example an internal timeout).
                        _logger.LogWarning(ex, "Tool {ToolName} was cancelled before completing", fc.Name);
                        result = $"Error: tool '{fc.Name}' was cancelled before completing.";
                        isError = true;
                    }
                    catch (Exception ex)
                    {
                        // A non-cancellation failure reported by the tool.
                        _logger.LogWarning(ex, "Tool {ToolName} failed", fc.Name);
                        result = $"Error: {ex.Message}";
                        isError = true;
                    }
                }
                else
                {
                    result = $"Unknown tool: {fc.Name}";
                    isError = true;
                }

                // Measure immediately after invocation completes — before yielding preview or updates.
                var finishedTimestamp = _timeProvider.GetTimestamp();
                var finishedUtc = _timeProvider.GetUtcNow();
                var toolElapsed = _timeProvider.GetElapsedTime(toolStartTimestamp, finishedTimestamp);
                if (toolElapsed < TimeSpan.Zero)
                    toolElapsed = TimeSpan.Zero;

                // Add tool result to conversation for the next round.
                var frc = new FunctionResultContent(fc.CallId, result);
                var resultMessage = new ChatMessage(ChatRole.Tool, new AIContent[] { frc });
                messages.Add(resultMessage);
                allResponseMessages.Add(resultMessage);
                executedBatch.Add((frc, toolElapsed, finishedTimestamp, finishedUtc));

                // Yield formatted result (first line, truncated)
                var resultStr = SafeResultToString(result);
                var firstLine = TruncateFirstLine(resultStr, 120);
                yield return StreamingUpdate.TextDelta($"> {firstLine}\n");

                if (structured)
                {
                    yield return StreamingUpdate.ToolFinished(new ToolCallUpdate
                    {
                        Name = fc.Name,
                        CallId = fc.CallId,
                        Arguments = argumentSnapshot,
                        Result = resultStr,
                        IsError = isError,
                        Elapsed = toolElapsed,
                        Facts = facts,
                    });
                }
            }

            if (budgetExhausted)
            {
                foreach (var skipped in functionCalls.Skip(processedInBatch))
                {
                    var skippedResult = new ChatMessage(ChatRole.Tool,
                        new AIContent[]
                        {
                            new FunctionResultContent(
                                skipped.CallId,
                                "Error: this tool call was not executed because the agent reached its MaxSteps budget.")
                        });
                    messages.Add(skippedResult);
                    allResponseMessages.Add(skippedResult);
                }
            }

            // Inject any attachments published by tools that executed in this batch BEFORE stamping
            // the batch's full runtime footer so the context estimate reflects the new attachments
            // (and so attachments loaded before budget exhaustion are still persisted consistently).
            if (batchAttachments is { Count: > 0 })
            {
                unconsumedAttachmentMessages ??= new List<ChatMessage>(batchAttachments.Count);
                foreach (var (sourceToolName, injected) in batchAttachments)
                {
                    var syntheticMsg = ToolAttachmentInjection.BuildSyntheticUserMessage(injected, sourceToolName);
                    messages.Add(syntheticMsg);
                    allResponseMessages.Add(syntheticMsg);
                    unconsumedAttachmentMessages.Add(syntheticMsg);
                }
            }

            if (executedBatch.Count > 0)
            {
                // Place the full footer on the final projectable executed call (unless budgetExhausted
                // stopped the batch with no subsequent model call) so a trailing POCO does not hide
                // turn, wall-clock, context pressure, and budget cues from the model.
                var fullFooterIdx = -1;
                if (!budgetExhausted)
                {
                    fullFooterIdx = executedBatch.Count - 1;
                    for (var idx = executedBatch.Count - 1; idx >= 0; idx--)
                    {
                        if (RuntimeContextProjection.TryExtractProjectableString(executedBatch[idx].Frc.Result, out _))
                        {
                            fullFooterIdx = idx;
                            break;
                        }
                    }
                }

                var batchEnd = executedBatch[executedBatch.Count - 1];
                for (var idx = 0; idx < executedBatch.Count; idx++)
                {
                    var item = executedBatch[idx];
                    var footer = idx == fullFooterIdx
                        ? RuntimeContextFormatter.FormatToolFullFooter(
                            _options,
                            messages,
                            lastReportedInputTokens,
                            accountedMessageCount,
                            item.Elapsed,
                            turnStartTimestamp,
                            turnStartLocalDate,
                            steps,
                            RuntimeBudgetMode.ManualSteps,
                            _timeProvider,
                            completedTimestamp: batchEnd.FinishedTimestamp,
                            completedUtc: batchEnd.FinishedUtc)
                        : RuntimeContextFormatter.FormatToolShortFooter(item.Elapsed);
                    RuntimeContextMetadata.StampFunctionResult(item.Frc, footer, (long)item.Elapsed.TotalMilliseconds);
                }
            }

            if (structured)
            {
                yield return StreamingUpdate.RoundProgress(new RoundProgressUpdate
                {
                    Round = round,
                    ToolCallsSoFar = totalToolCalls,
                    MaxSteps = _options.MaxSteps,
                });
            }
            round++;

            if (budgetExhausted)
                break;

            // Mid-loop compaction: check before next API call. Its summary calls are recorded
            // into this execution's summary (UsageSource.Compaction); with a null session the
            // recorder reports them to OnUsage only.
            // The active user message and any unconsumed tool-loaded attachments must survive
            // mid-loop summarization so the next provider round can still inspect them.
            var countBeforeCompaction = messages.Count;
            var firstNonSystemIdx = messages.Count > 0 && messages[0].Role == ChatRole.System ? 1 : 0;
            var firstNonSystemBefore = firstNonSystemIdx < messages.Count ? messages[firstNonSystemIdx] : null;
            var protectedForMidLoop = BuildProtectedMessages(activeUserMessage, unconsumedAttachmentMessages);
            var compacted = await _compactor.CompactIfNeededAsync(
                session, messages, _options, recorder, protectedForMidLoop, chatOptions, ct);
            var firstNonSystemAfter = firstNonSystemIdx < messages.Count ? messages[firstNonSystemIdx] : null;
            if (compacted
                || messages.Count != countBeforeCompaction
                || !ReferenceEquals(firstNonSystemBefore, firstNonSystemAfter)
                || (session is not null && session.LastKnownContextTokens == 0))
            {
                lastReportedInputTokens = 0;
                accountedMessageCount = 0;
            }
        }

        ct.ThrowIfCancellationRequested();

        // Update session from the authoritative messages list.
        // messages contains: [system prompt, (compacted summary OR full history), user message, tool calls/results...]
        // We strip the system prompt to get the session history.
        if (session != null)
        {
            var startIdx = messages.Count > 0 && messages[0].Role == ChatRole.System ? 1 : 0;
            session.MessageHistory = new List<ChatMessage>(messages.Skip(startIdx));

            session.TotalToolCalls += totalToolCalls;
            session.LastTurnStartedAt = turnStartedUtc;
            session.LastActivityAt = _timeProvider.GetUtcNow();
            // Cumulative token counters and session.Usage were already updated by the recorder as
            // each round ended; no usage is added here any more (that would double-count).
        }

        // The aggregate text is preserved for hosts that render the whole execution. A sub-agent's
        // own summary, however, must be the terminal tool-free answer: an intermediate "I will
        // inspect..." from a tool round is not its final result. When no tool-free round ever
        // arrived (for example MaxSteps), keep the historical aggregate fallback so the caller
        // still gets useful partial output.
        var finalText = string.Join("\n\n",
            allResponseMessages
                .Where(m => m.Role == ChatRole.Assistant && !string.IsNullOrEmpty(m.Text))
                .Select(m => m.Text));
        if (finalText.Length == 0) finalText = "No text response.";
        var terminalText = terminalResponseText ?? finalText;

        // MaxStepsReached only when the budget actually prevented a requested tool call. If the
        // final allowed action was followed by a normal tool-free answer, the turn succeeded.
        var status = budgetExhausted ? "MaxStepsReached" : "Success";
        if (status == "MaxStepsReached")
        {
            _logger.LogWarning("Agent reached MaxSteps limit ({MaxSteps}) with {ToolCalls} tool calls.",
                _options.MaxSteps, totalToolCalls);
        }
        else
        {
            _logger.LogInformation("Streaming task complete ({ToolCalls} tool calls).", totalToolCalls);
        }

        var completed = new AgentResult
        {
            Status = status,
            Message = finalText,
            Messages = allResponseMessages,
            ModelId = lastModelId,
            FinishReason = budgetExhausted ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop,
            Usage = lastUsage,
            TokenUsage = recorder.Summary.Snapshot(),
            ToolCallCount = totalToolCalls,
            Diagnostics = diagnostics,
            // Internal companion value consumed by SubAgentManager. Public AgentResult surface
            // is unchanged; hosts continue to see the aggregate final response in Message.
            SubAgentTerminalText = terminalText,
        };
        yield return StreamingUpdate.Completed(completed);
    }

    /// <summary>Formats tool call arguments as a truncated key=value string.</summary>
    internal static string FormatToolCallArgs(IDictionary<string, object?>? args, int maxLength = 100)
    {
        if (args == null || args.Count == 0) return "";
        var parts = args.Select(a =>
        {
            var val = a.Value?.ToString() ?? "null";
            if (val.Length > 40) val = val.Substring(0, 39) + "…";
            return $"{a.Key}={FormatArgValue(val)}";
        });
        var joined = string.Join(", ", parts);
        if (joined.Length > maxLength)
            joined = joined.Substring(0, maxLength - 1) + "…";
        return joined;
    }

    private static string FormatArgValue(string val)
    {
        // Wrap string values in quotes for readability
        if (val == "null" || val == "true" || val == "false") return val;
        if (int.TryParse(val, out _) || double.TryParse(val, out _)) return val;
        return "\"" + val + "\"";
    }

    /// <summary>Returns the first line of text, truncated to maxLength.</summary>
    internal static string TruncateFirstLine(string text, int maxLength)
    {
        var newline = text.IndexOfAny(new[] { '\n', '\r' });
        var line = newline >= 0 ? text.Substring(0, newline) : text;
        if (line.Length > maxLength)
            line = line.Substring(0, maxLength - 1) + "…";
        return line;
    }

    /// <summary>
    /// Builds the options for one model request of one execution.
    /// </summary>
    /// <param name="recorder">
    /// The calling execution's usage recorder. It is bound to the sub-agent tools built here, so
    /// every sub-agent those tools start forwards its model calls into THIS execution's usage
    /// accounting (summary, session and <see cref="AgentOptions.OnUsage"/>).
    /// </param>
    /// <param name="ct">The execution's cancellation token, passed to the sub-agent tools.</param>
    private ChatOptions BuildChatOptions(UsageRecorder recorder, CancellationToken ct)
    {
        var customTools = new List<AITool>(_options.CustomTools);

        // Catches post-construction mutation of CustomTools too. It runs on the RAW custom tools,
        // before they are wrapped, so the reserved-name diagnostic keeps exactly the precedence and
        // wording it had before the authorization boundary existed.
        if (SubAgentsEffectivelyEnabled)
            ThrowOnReservedToolNames(customTools);

        // Every tool SharpCoder registers for the model then goes through Guard(): it is either the
        // exact instance that was always registered (no authorization callback captured) or the same
        // function behind the single authorization boundary.
        var chatOptions = new ChatOptions
        {
            ToolMode = ChatToolMode.Auto
        };
        var tools = new List<AITool>(customTools.Count + 12);
        foreach (var customTool in customTools)
            tools.Add(Guard(customTool));

        chatOptions.Tools = tools;

        if (_options.ReasoningEffort.HasValue)
        {
            chatOptions.Reasoning = new ReasoningOptions { Effort = _options.ReasoningEffort.Value };
        }

        if (_bashTools is not null)
        {
            // Register the timeout-aware overload explicitly: the LLM-facing schema exposes the
            // optional timeout_ms parameter (the CancellationToken is injected, not part of the schema).
            Func<string, CancellationToken, int?, Task<string>> bashInvoke = _bashTools.execute_bash_command;
            tools.Add(Guard(AIFunctionFactory.Create(bashInvoke)));
        }

        if (_options.EnableFileOps)
        {
            var fileTools = new FileTools(_options.WorkDirectory, _options.VirtualWorkDirectory, _logger);
            tools.Add(Guard(AIFunctionFactory.Create(fileTools.read_file)));
            tools.Add(Guard(AIFunctionFactory.Create(fileTools.glob)));
            tools.Add(Guard(AIFunctionFactory.Create(fileTools.grep)));

            if (_options.EnableFileWrites)
            {
                tools.Add(Guard(AIFunctionFactory.Create(fileTools.write_file)));
                tools.Add(Guard(AIFunctionFactory.Create(fileTools.edit_file)));
            }
        }

        if (_options.EnableSkills)
        {
            var skillTools = new SkillTools(_options.WorkDirectory);
            tools.Add(Guard(AIFunctionFactory.Create(skillTools.load_skill)));
            tools.Add(Guard(AIFunctionFactory.Create(skillTools.list_skills)));
        }

        if (SubAgentsEffectivelyEnabled)
        {
            var manager = GetOrCreateSubAgentManager();
            if (manager is null && Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(CodingAgent));
            if (manager != null && _subAgentSnapshot != null)
            {
                foreach (var tool in SubAgentTools.BuildTools(manager, _subAgentSnapshot, ct, recorder))
                    tools.Add(Guard(tool));
            }
        }

        return chatOptions;
    }

    /// <summary>
    /// Builds the per-execution client chain: FunctionInvokingChatClient →
    /// <see cref="SdkToolLoopRuntimeStampingClient"/> → <see cref="RuntimeContextProjectingChatClient"/> →
    /// recording client → sanitizer → raw client.
    /// </summary>
    private (IChatClient Wrapped, UsageRecordingChatClient Recording) BuildWrappedClientWithRecord(
        UsageRecorder recorder,
        SdkToolLoopRuntimeAttemptState attemptState)
    {
        var recording = new UsageRecordingChatClient(_sanitizingClient, recorder);
        var projecting = new RuntimeContextProjectingChatClient(recording);
        var stamping = new SdkToolLoopRuntimeStampingClient(projecting, attemptState, recording);
        var wrapped = new ChatClientBuilder(stamping)
            .UseFunctionInvocation(configure: fic =>
            {
                fic.MaximumIterationsPerRequest = _options.MaxSteps;
                fic.IncludeDetailedErrors = true;
                fic.FunctionInvoker = async (context, callCt) =>
                {
                    var startedAt = _timeProvider.GetTimestamp();
                    try
                    {
                        object? result = null;
                        var publishedAttachments = await ToolAttachmentInjection.CaptureAsync(async () =>
                        {
                            result = await context.Function.InvokeAsync(context.Arguments, callCt).ConfigureAwait(false);
                        }, attemptState.CurrentBatchBudget).ConfigureAwait(false);
                        if (publishedAttachments is { Count: > 0 })
                            attemptState.RecordToolAttachments(context.Function.Name, publishedAttachments);
                        // Clone any tool-returned FunctionResultContent so neither M.E.AI nor SharpCoder
                        // can mutate or cross-contaminate a tool-owned singleton instance across invocations.
                        return result is FunctionResultContent returnedFrc
                            ? SdkToolLoopRuntimeAttemptState.CloneToolReturnedResult(returnedFrc)
                            : result;
                    }
                    finally
                    {
                        var elapsed = _timeProvider.GetElapsedTime(startedAt);
                        attemptState.RecordToolTiming(context.FunctionCallIndex, elapsed);
                    }
                };
            })
            .Build();
        return (wrapped, recording);
    }

    private SdkToolLoopRuntimeAttemptState CreateSdkAttemptState(
        AgentSession? session,
        IReadOnlyList<ChatMessage> messages,
        long turnStartTimestamp,
        DateTime turnStartLocalDate)
    {
        var anchor = session is not null && session.LastKnownContextTokens > 0
            ? session.LastKnownContextTokens
            : 0;
        var accounted = anchor > 0 ? RuntimeContextFormatter.ComputeInitialAccountedCount(messages, session) : 0;
        return new SdkToolLoopRuntimeAttemptState(
            _options,
            _timeProvider,
            anchor,
            accounted,
            turnStartTimestamp,
            turnStartLocalDate);
    }

    private void StampTurnStartUserMessage(
        ChatMessage activeUserMessage,
        AgentSession? session,
        IReadOnlyList<ChatMessage> messages,
        DateTimeOffset turnStartedUtc,
        RuntimeBudgetMode budgetMode)
    {
        var footer = RuntimeContextFormatter.FormatTurnStartFooter(
            _options,
            session,
            messages,
            turnStartedUtc,
            _timeProvider,
            budgetMode);
        RuntimeContextMetadata.StampMessage(activeUserMessage, footer);
    }

    private List<ChatMessage> BuildMessages(AgentSession? session, string userMessage, IReadOnlyList<ImageAttachment>? images = null)
    {
        var messages = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.System, BuildSystemPrompt())
        };

        // Replay session history if present
        if (session?.MessageHistory.Count > 0)
        {
            messages.AddRange(session.MessageHistory);
        }

        messages.Add(BuildUserMessage(userMessage, images));
        return messages;
    }


    private static ChatMessage BuildUserMessage(string userMessage, IReadOnlyList<ImageAttachment>? images)
    {
        if (images == null || images.Count == 0)
            return new ChatMessage(ChatRole.User, userMessage);

        var contents = new List<AIContent>(images.Count + 1)
        {
            new TextContent(userMessage)
        };

        foreach (var image in images)
        {
            contents.Add(new DataContent(image.Data, image.MediaType)
            {
                Name = ImageAttachmentValidation.SanitizeDisplayName(image.Name),
            });
        }

        return new ChatMessage(ChatRole.User, contents);
    }

    private static IReadOnlyList<ChatMessage> BuildProtectedMessages(
        ChatMessage activeUserMessage,
        List<ChatMessage>? unconsumedAttachmentMessages)
    {
        if (unconsumedAttachmentMessages is null || unconsumedAttachmentMessages.Count == 0)
            return new[] { activeUserMessage };

        var list = new List<ChatMessage>(1 + unconsumedAttachmentMessages.Count) { activeUserMessage };
        list.AddRange(unconsumedAttachmentMessages);
        return list;
    }

    private void UpdateSession(
        AgentSession session,
        ChatMessage activeUserMessage,
        ChatResponse response,
        UsageRecordingChatClient? recordingClient,
        SdkToolLoopRuntimeAttemptState? attemptState,
        DateTimeOffset turnStartedUtc,
        IList<ChatMessage>? committedResponseMessages = null)
    {
        // Append the canonical stamped user message and response messages (with loop-produced
        // tool results replaced by fresh stamped copies so tool/SDK objects are never mutated).
        session.MessageHistory.Add(activeUserMessage);
        if (committedResponseMessages is not null)
        {
            foreach (var msg in committedResponseMessages)
                session.MessageHistory.Add(msg);
        }
        else if (attemptState is not null)
        {
            foreach (var msg in attemptState.BuildCommittedResponseMessages(response.Messages))
                session.MessageHistory.Add(msg);
        }
        else
        {
            foreach (var msg in response.Messages)
            {
                if (msg.Role != ChatRole.System)
                    session.MessageHistory.Add(msg);
            }
        }

        session.TotalToolCalls += AgentResult.CountToolCalls(response.Messages);
        session.LastTurnStartedAt = turnStartedUtc;
        session.LastActivityAt = _timeProvider.GetUtcNow();

        // Cumulative token counters (InputTokensUsed/OutputTokensUsed) and session.Usage were
        // already updated as each model call ended by the execution's UsageRecorder; adding them
        // here as well would double-count.
        var roundInputTokens = recordingClient?.LastRoundInputTokens is > 0
            ? recordingClient.LastRoundInputTokens
            : (attemptState?.LastReportedInputTokens is > 0 ? attemptState.LastReportedInputTokens : (long?)null);
        if (roundInputTokens.HasValue)
        {
            session.LastKnownContextTokens = roundInputTokens.Value;
            session.LastKnownContextMessageCount = attemptState?.LastReportedNonSystemCount ?? 0;
        }

        _logger.LogDebug(
            "Session {SessionId}: {MessageCount} messages, ~{Tokens} context tokens, {TotalTools} total tool calls",
            session.SessionId, session.MessageHistory.Count, session.EstimatedContextTokens, session.TotalToolCalls);
    }

    private static string SafeResultToString(object? result)
    {
        if (result is null)
            return "(no result)";
        if (result is string s)
            return s;
        try
        {
            return result.ToString() ?? "(no result)";
        }
        catch
        {
            return $"({result.GetType().Name})";
        }
    }

    private static AgentResult BuildResult(string status, string message, ChatResponse response, int toolCalls,
        SessionDiagnostics? diagnostics, UsageRecorder recorder, IList<ChatMessage>? committedMessages = null)
    {
        return new AgentResult
        {
            Status = status,
            Message = message,
            Messages = committedMessages ?? response.Messages,
            ModelId = response.ModelId,
            FinishReason = response.FinishReason,
            Usage = response.Usage,
            TokenUsage = recorder.Summary.Snapshot(),
            ToolCallCount = toolCalls,
            Diagnostics = diagnostics,
        };
    }

    private string BuildSystemPrompt()
    {
        var sb = new StringBuilder();
        
        if (!string.IsNullOrWhiteSpace(_options.SystemPrompt))
        {
            sb.AppendLine(_options.SystemPrompt);
        }
        else
        {
            sb.AppendLine("You are a helpful autonomous coding agent.");
            sb.AppendLine("You have access to tools to execute bash commands and manipulate the file system.");
            sb.AppendLine("Execute the user's task by running commands, reading files, and making changes.");
            sb.AppendLine("When you are completely finished, provide a final summary of what you did.");
            sb.AppendLine("Some user messages and tool results end with a bracketed runtime status snapshot (local wall-clock time, elapsed duration, estimated context usage, and remaining step/timeout budget); treat it as informational timing/budget context and wrap up cleanly before hitting limits.");
        }

        if (!string.IsNullOrWhiteSpace(_options.CustomInstructions))
        {
            sb.AppendLine("\n# Custom Instructions");
            sb.AppendLine(_options.CustomInstructions);
        }

        if (_options.AutoLoadWorkspaceInstructions)
        {
            var workspaceInstructions = GetWorkspaceInstructions();
            if (!string.IsNullOrWhiteSpace(workspaceInstructions))
            {
                sb.AppendLine("\n# Workspace Instructions");
                sb.AppendLine(workspaceInstructions);
            }
        }

        if (_options.EnableSkills)
        {
            var skillTools = new SkillTools(_options.WorkDirectory);
            var skillSummary = skillTools.ListSkillsSummary();
            if (!string.IsNullOrWhiteSpace(skillSummary))
            {
                sb.AppendLine("\n# Project Skills");
                sb.AppendLine(skillSummary);
                sb.AppendLine("IMPORTANT: Before building or testing, load the relevant skill first with load_skill.");
            }
        }

        if (_options.EnableBash)
        {
            // Defense in depth: the hard refusal lives in BashTools/ShellCommandGuard, but the model
            // should never generate the command in the first place. A host that replaces SystemPrompt
            // still gets these rules, and the bash tool description carries a short version too.
            sb.AppendLine();
            sb.AppendLine("# Shell safety");
            sb.AppendLine(SharpCoder.Tools.ShellCommandGuard.SystemPromptGuidance);
            if (_options.BashHomeGuard)
                sb.AppendLine(SharpCoder.Tools.ShellCommandGuard.EnforcementNote);
        }

        if (SubAgentsEffectivelyEnabled)
        {
            sb.AppendLine();
            sb.AppendLine("You can delegate self-contained subtasks (codebase analysis, large text summarization, parallel research) to background sub-sessions using start_sub_agent. Their full output never enters this conversation — only a summary returns when you call await_sub_agents. Sub-sessions run read-only by default and cannot exceed your own tool capabilities.");
            sb.AppendLine("Start independent subtasks in parallel with start_sub_agent, then collect them with await_sub_agents. Use get_sub_agent_status to inspect a running sub-agent and cancel_sub_agent to stop one that is no longer needed.");

            var catalog = _options.SubAgents?.AvailableModels;
            if (catalog is { Count: > 0 })
            {
                sb.AppendLine("Configured sub-agent models (pass the id as start_sub_agent's model argument):");
                foreach (var model in catalog)
                {
                    if (model is null || string.IsNullOrWhiteSpace(model.Id)) continue;

                    var details = new List<string>();
                    if (model.ContextWindow is > 0) details.Add("context=" + model.ContextWindow.Value);
                    if (model.ReasoningEffort.HasValue)
                        details.Add("reasoning=" + model.ReasoningEffort.Value.ToString().ToLowerInvariant());
                    if (model.MaxSteps.HasValue) details.Add("max_steps=" + model.MaxSteps.Value);
                    if (model.SupportsVision) details.Add("vision");

                    sb.Append("- ").Append(model.Id);
                    if (details.Count > 0)
                        sb.Append(" [").Append(string.Join(", ", details)).Append(']');

                    var description = SingleLine(model.Description, 300);
                    if (!string.IsNullOrWhiteSpace(description))
                        sb.Append(": ").Append(description);
                    sb.AppendLine();
                }
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Collapses whitespace/newlines to single spaces and truncates to <paramref name="maxLength"/>
    /// characters. Used for untrusted model descriptions embedded in the system prompt.
    /// </summary>
    private static string SingleLine(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var collapsed = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length <= maxLength) return collapsed;
        return collapsed.Substring(0, maxLength - 1) + "…";
    }

    private SessionDiagnostics BuildDiagnostics(
        List<ChatMessage> messages,
        ChatOptions chatOptions,
        string userMessage,
        AgentSession? session)
    {
        var systemPrompt = messages.Count > 0 && messages[0].Role == ChatRole.System
            ? messages[0].Text ?? string.Empty
            : string.Empty;

        return new SessionDiagnostics
        {
            SystemPrompt = systemPrompt,
            UserMessage = userMessage,
            SessionHistoryCount = session?.MessageHistory.Count ?? 0,
            TotalMessageCount = messages.Count,
            ToolNames = chatOptions.Tools?.Select(t => t is AIFunction f ? f.Name : t.GetType().Name).ToList()
                        ?? new List<string>(),
            WorkDirectory = _options.WorkDirectory,
            EnableBash = _options.EnableBash,
            BashShell = _resolvedBashShell ?? _options.BashShell.ToString(),
            BashHomeGuard = _options.BashHomeGuard,
            EnableFileWrites = _options.EnableFileWrites,
            AutoLoadedWorkspaceInstructions = _options.AutoLoadWorkspaceInstructions,
            SkillsEnabled = _options.EnableSkills,
            ReasoningEffort = _options.ReasoningEffort?.ToString(),
            MaxSteps = _options.MaxSteps,
        };
    }

    /// <summary>
    /// Aggregates streaming updates into a <see cref="ChatResponse"/>, preserving the
    /// full message structure — assistant text, reasoning content, tool calls and tool
    /// results produced by the function invocation loop. This is what gets appended to
    /// the session history, so dropping any of it would erase the agent's memory of the
    /// tools it invoked (and zero out <see cref="AgentResult.ToolCallCount"/>).
    /// </summary>
    private static ChatResponse BuildResponseFromUpdates(List<ChatResponseUpdate> updates)
        => updates.ToChatResponse();

    /// <summary>
    /// Builds the human-readable text for the final result from the raw stream updates.
    /// Rounds are separated by a blank line: when <see cref="FunctionInvokingChatClient"/>
    /// handles tool calls, each round ends with a FinishReason, so text arriving after one
    /// belongs to a new round and must not be glued onto the previous round's text.
    /// </summary>
    private static string BuildDisplayText(List<ChatResponseUpdate> updates)
    {
        var textBuilder = new StringBuilder();
        bool hasText = false;
        bool needsSeparator = false;

        foreach (var update in updates)
        {
            if (update.FinishReason is not null && hasText)
            {
                needsSeparator = true;
            }

            if (!string.IsNullOrEmpty(update.Text))
            {
                if (needsSeparator)
                {
                    textBuilder.Append("\n\n");
                    needsSeparator = false;
                }
                textBuilder.Append(update.Text);
                hasText = true;
            }
        }

        return textBuilder.ToString();
    }

    private string GetWorkspaceInstructions()
    {
        var sb = new StringBuilder();
        var dir = _options.WorkDirectory;

        var agentsPath = Path.Combine(dir, "AGENTS.md");
        try
        {
            if (File.Exists(agentsPath))
            {
                sb.AppendLine($"--- AGENTS.md ---");
                sb.AppendLine(File.ReadAllText(agentsPath));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read {File}", agentsPath);
        }

        var githubDir = Path.Combine(dir, ".github");
        var copilotInstructionsPath = Path.Combine(githubDir, "copilot-instructions.md");
        try
        {
            if (File.Exists(copilotInstructionsPath))
            {
                sb.AppendLine($"--- .github/copilot-instructions.md ---");
                sb.AppendLine(File.ReadAllText(copilotInstructionsPath));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read {File}", copilotInstructionsPath);
        }

        var instructionsDir = Path.Combine(githubDir, "instructions");
        if (Directory.Exists(instructionsDir))
        {
            try
            {
                var files = Directory.GetFiles(instructionsDir, "*.instructions.md", SearchOption.AllDirectories);
                foreach (var file in files)
                {
                    try
                    {
                        var relPath = Path.GetRelativePath(dir, file).Replace('\\', '/');
                        sb.AppendLine($"--- {relPath} ---");
                        sb.AppendLine(File.ReadAllText(file));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to read instruction file {File}", file);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to enumerate instruction files in {Dir}", instructionsDir);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Test seam: maps an arbitrary model-produced tool-call name onto a provider-accepted one.
    /// Null/empty becomes <c>invalid_tool_name</c>, every character outside <c>[a-zA-Z0-9_-]</c>
    /// becomes <c>'_'</c>, and the result is cut to 64 characters.
    /// </summary>
    internal static string SanitizeToolCallName(string? name)
        => ToolCallNameSanitizingChatClient.SanitizeToolName(name);

    /// <summary>
    /// Test seam: true when <paramref name="name"/> is a provider-accepted tool-call name —
    /// 1-64 characters, every one from <c>[a-zA-Z0-9_-]</c>. Null and empty names are NOT valid,
    /// and neither is a name with a trailing newline (the check is strict end-of-string).
    /// </summary>
    internal static bool IsValidToolCallName(string? name)
        => ToolCallNameSanitizingChatClient.IsValidToolName(name);

    /// <summary>
    /// Test seam: applies the outbound tool-call name sanitizer to a message sequence. Messages
    /// with only valid names are returned as the same instances, and the input sequence is never
    /// mutated.
    /// </summary>
    internal static IReadOnlyList<ChatMessage> SanitizeOutboundToolCallNames(IEnumerable<ChatMessage> messages)
        => ToolCallNameSanitizingChatClient.SanitizeMessages(messages).ToList();

    /// <summary>
    /// Outbound guard that repairs tool-call names that providers reject. A model can emit a
    /// <see cref="FunctionCallContent"/> whose <see cref="FunctionCallContent.Name"/> contains
    /// characters outside <c>[a-zA-Z0-9_-]</c> (for example <c>functions.x</c> or
    /// <c>multi_tool_use.parallel</c>). OpenAI/Copilot and Anthropic reject any request whose
    /// history contains such a name with <c>HTTP 400 invalid_request_body</c>, which fails the
    /// rest of the run and every later resume of a saved session.
    /// <para>
    /// The name is repaired on the way OUT only: the stored conversation (and therefore
    /// <see cref="AgentSession.MessageHistory"/>) keeps the name the model really produced, and
    /// sessions that were already saved are repaired as well. Call ids are never touched, so
    /// every <see cref="FunctionResultContent"/> still matches its call.
    /// </para>
    /// <para>
    /// Because this wrapper sits below function invocation, tool dispatch still sees the raw
    /// name; only the bytes sent to the provider are repaired.
    /// </para>
    /// </summary>
    internal sealed class ToolCallNameSanitizingChatClient : DelegatingChatClient
    {
        private static readonly Regex InvalidToolNameChars = new Regex("[^a-zA-Z0-9_-]", RegexOptions.Compiled);

        /// <summary>Fallback used when the model produced no name at all.</summary>
        internal const string FallbackToolName = "invalid_tool_name";

        /// <summary>Maximum provider-accepted tool-call name length.</summary>
        internal const int MaxToolNameLength = 64;

        public ToolCallNameSanitizingChatClient(IChatClient inner) : base(inner) { }

        /// <summary>
        /// True when <paramref name="name"/> is a valid provider-side tool-call name: 1-64 characters,
        /// every one from <c>[a-zA-Z0-9_-]</c>. Null and empty names are NOT valid.
        /// <para>
        /// This checks every character explicitly instead of using the regex
        /// <c>^[a-zA-Z0-9_-]{1,64}$</c>. In .NET, <c>$</c> also matches immediately before a final
        /// <c>'\n'</c>, so that regex accepts <c>"good\n"</c> (and even a 64-valid-character name
        /// followed by a newline, whose 65-character total length must be rejected). Providers reject
        /// such names, which is exactly what this guard exists to prevent, so neither <c>$</c> nor
        /// <c>\Z</c> is used; <c>\z</c> would work but a character check cannot regress to anchor
        /// semantics at all.
        /// </para>
        /// </summary>
        internal static bool IsValidToolName(string? name)
        {
            if (name is null || name.Length == 0 || name.Length > MaxToolNameLength) return false;

            foreach (var c in name)
            {
                if (!IsValidToolNameChar(c)) return false;
            }

            return true;
        }

        /// <summary>True for the characters providers accept in a tool-call name.</summary>
        private static bool IsValidToolNameChar(char c)
            => (c >= 'a' && c <= 'z')
            || (c >= 'A' && c <= 'Z')
            || (c >= '0' && c <= '9')
            || c == '_'
            || c == '-';

        /// <summary>
        /// Maps an arbitrary model-produced name onto a provider-accepted one, in this order:
        /// (a) null/empty becomes <see cref="FallbackToolName"/>; (b) every character outside
        /// <c>[a-zA-Z0-9_-]</c> becomes <c>'_'</c>; (c) the result is cut to 64 characters.
        /// </summary>
        internal static string SanitizeToolName(string? name)
        {
            if (string.IsNullOrEmpty(name)) return FallbackToolName;

            var replaced = InvalidToolNameChars.Replace(name, "_");
            return replaced.Length <= MaxToolNameLength
                ? replaced
                : replaced.Substring(0, MaxToolNameLength);
        }

        /// <summary>
        /// Returns a list safe to hand to the inner client. Messages whose function-call names are
        /// all valid are passed through as the SAME instances; otherwise a new sequence of messages
        /// is produced with the invalid calls rewritten. The input sequence, its message objects and
        /// <see cref="AgentSession.MessageHistory"/> are never mutated.
        /// </summary>
        internal static IEnumerable<ChatMessage> SanitizeMessages(IEnumerable<ChatMessage> messages)
        {
            var rewritten = new List<ChatMessage>();
            bool anyRewritten = false;

            foreach (var message in messages)
            {
                var hasInvalidCall = false;
                foreach (var content in message.Contents)
                {
                    if (content is FunctionCallContent call && !IsValidToolName(call.Name))
                    {
                        hasInvalidCall = true;
                        break;
                    }
                }

                if (!hasInvalidCall)
                {
                    rewritten.Add(message);
                    continue;
                }

                anyRewritten = true;
                rewritten.Add(RewriteMessage(message));
            }

            return anyRewritten ? rewritten : messages;
        }

        /// <summary>
        /// Builds a copy of <paramref name="message"/> with every invalid function-call name
        /// repaired. Role, <see cref="ChatMessage.AuthorName"/>, <see cref="ChatMessage.MessageId"/>
        /// and all other contents (in order) are preserved. RawRepresentation is deliberately NOT
        /// copied onto the new message or the new function-call content: the OpenAI adapter honors
        /// raw representations, and forwarding them would re-send the original bad name.
        /// </summary>
        private static ChatMessage RewriteMessage(ChatMessage message)
        {
            var contents = new List<AIContent>(message.Contents.Count);
            foreach (var content in message.Contents)
            {
                if (content is FunctionCallContent call && !IsValidToolName(call.Name))
                {
                    // Same call id so the paired FunctionResultContent still matches; the
                    // arguments dictionary is shared (this type never mutates it either).
                    // Preserve semantic metadata and unrelated AdditionalProperties (e.g. Gemini reasoning_opaque).
                    contents.Add(new FunctionCallContent(call.CallId, SanitizeToolName(call.Name), call.Arguments)
                    {
                        InformationalOnly = call.InformationalOnly,
                        Exception = call.Exception,
                        Annotations = call.Annotations,
                        AdditionalProperties = RuntimeContextMetadata.CopyAllAdditionalProperties(call.AdditionalProperties)
                    });
                }
                else
                {
                    contents.Add(content);
                }
            }

            var copy = new ChatMessage(message.Role, contents)
            {
                AuthorName = message.AuthorName,
                MessageId = message.MessageId,
                CreatedAt = message.CreatedAt,
                AdditionalProperties = RuntimeContextMetadata.CopyAllAdditionalProperties(message.AdditionalProperties)
            };
            return copy;
        }

        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? chatOptions, CancellationToken ct = default)
            => InnerClient.GetResponseAsync(SanitizeMessages(messages), chatOptions, ct);

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? chatOptions,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var update in InnerClient
                .GetStreamingResponseAsync(SanitizeMessages(messages), chatOptions, ct)
                .WithCancellation(ct))
            {
                yield return update;
            }
        }
    }
}
