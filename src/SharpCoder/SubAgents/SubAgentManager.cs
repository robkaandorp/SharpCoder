using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharpCoder;
using SharpCoder.Tools;

namespace SharpCoder.SubAgents;

/// <summary>
/// Runtime that starts, tracks and awaits sub-agents. Flat design: sub-agents cannot
/// spawn further sub-agents.
/// <para>
/// <strong>Usage forwarding.</strong> Every model call a sub-agent makes is forwarded — live, as the
/// call ends and exactly once — to the usage accounting of the parent execution whose
/// <c>start_sub_agent</c> tool call started it: the parent's execution summary, the parent session
/// when there is one, and the parent's <see cref="AgentOptions.OnUsage"/>. Forwarded events carry
/// <see cref="UsageSource.SubAgent"/> (or <see cref="UsageSource.SubAgentCompaction"/> for a
/// compaction call inside the sub-agent), the sub-agent's id in <see cref="UsageEvent.SubAgentId"/>,
/// the child client's model unchanged and the call's usage unchanged. Each sub-agent also accumulates
/// its own detached running total, exposed as <see cref="SubAgentInfo.Usage"/>.
/// </para>
/// <para>
/// The parent's recorder is captured when the sub-agent is accepted, so a sub-agent started by one
/// execution never records into another execution's summary; a manager started directly by a host
/// (with no execution) forwards to a fallback recorder that reaches the parent options'
/// <see cref="AgentOptions.OnUsage"/> only. Because a sub-agent runs in the background, events may
/// arrive after the parent execution returned — they still update the parent session and the host
/// callback, but they never change the <see cref="AgentResult.TokenUsage"/> snapshot that execution
/// already returned. Handlers must therefore be thread-safe.
/// </para>
/// </summary>
public sealed class SubAgentManager : IAsyncDisposable
{
    private const int MaxCompletedHistory = 100;

    /// <summary>
    /// Immutable per-run snapshot captured at acceptance time so later mutations of the
    /// caller's <see cref="SubAgentRequest"/> or <see cref="SubAgentOptions"/> cannot affect
    /// an already-started sub-agent.
    /// </summary>
    private sealed class RunSpec
    {
        public string Task = string.Empty;
        public TimeSpan Timeout;
        public string? SystemPrompt;
        public bool EnableBash;
        public bool EnableFileOps;
        public bool EnableFileWrites;
        public bool EnableSkills;
        public string? Model;
        public IChatClient Client = null!;
        public SubAgentModelInfo? SelectedModel;

        /// <summary>Client created by the manager's ClientFactory and owned by the manager, if any.</summary>
        public IChatClient? OwnedClientForDisposal;
        public int MaxSteps;
        public int CompactionRetainTokens;
        public int CompactionRetainRecent;
        public double CompactionThreshold;
        public bool ForceBoundedCompaction;
        public bool AutoLoadWorkspaceInstructions;
        public string? CustomInstructions;
        public Func<SubAgentChildContext, IReadOnlyList<AITool>>? ChildCustomToolsFactory;

        /// <summary>
        /// The usage sink this sub-agent's model calls are forwarded to: the parent execution's
        /// recorder, captured when the sub-agent was accepted, or the manager's fallback recorder
        /// when the manager was started directly by a host (no execution).
        /// </summary>
        public UsageRecorder UsageSink = null!;

        // Parent-agent configuration, captured at acceptance time so later mutation of the
        // parent AgentOptions cannot affect an already-started sub-agent.
        public string WorkDirectory = string.Empty;
        public int MaxContextTokens;
        public IChatClient? CompactionClient;
        public int? CompactionMaxTokens;
        public ReasoningEffort? ReasoningEffort;
        public ShellPreference BashShell;
        public string? BashShellPath;
        public Func<string, string>? BashShellArgsFormat;
        public bool BashHomeGuard;
        public ICommandExecutor? BashCommandExecutor;
        public string? VirtualWorkDirectory;
        public IReadOnlyList<ImageAttachment>? Images;
        public TimeProvider TimeProvider = TimeProvider.System;

        /// <summary>
        /// The tool-authorization pair this sub-agent was accepted with, copied from the manager's
        /// own fixed snapshot while the start request was being accepted — before the concurrency
        /// slot is awaited. The child <see cref="CodingAgent"/> is built from THIS value and never
        /// from the live options, so a policy change made after acceptance (enabling, disabling,
        /// replacing the callback, or re-correlating) can never reach an already-accepted run in
        /// either direction. <c>null</c> means the child registers its tools unguarded.
        /// </summary>
        public ToolAuthorizationCapture? ToolAuthorization;
    }

    private sealed class Entry
    {
        public string Id = string.Empty;
        public string RunKey = string.Empty;
        public string Task = string.Empty;
        public string? Model;
        public DateTimeOffset StartedAt;
        public DateTimeOffset? CompletedAt;
        public long? StartedTimestamp;
        public long? CompletedTimestamp;
        public TimeProvider TimeProvider = TimeProvider.System;
        public int Status; // SubAgentStatus as int
        public int Terminal; // 0 = running, 1 = terminal
        public string? Summary;
        public string? Error;
        public long? InputTokens;
        public long? OutputTokens;

        /// <summary>
        /// Running total of every forwarded call of this sub-agent, or <c>null</c> while none has
        /// been recorded. Mutated only under <c>lock (this)</c>, together with the snapshot reads.
        /// </summary>
        public TokenUsage? Usage;

        /// <summary>Fires when <see cref="CancelAllAsync"/> or disposal cancels this sub-agent.</summary>
        public CancellationTokenSource? CancelCts;

        public Task? Runner;
        public readonly TaskCompletionSource<bool> Completion =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Adds one forwarded call to this sub-agent's running total, creating the total on the
        /// first call. Never throws.
        /// </summary>
        public void AddUsage(UsageEvent usageEvent)
        {
            lock (this)
            {
                var total = Usage;
                if (total is null)
                {
                    total = new TokenUsage();
                    Usage = total;
                }

                total.Add(usageEvent.Usage);
            }
        }

        /// <summary>
        /// A detached snapshot of the current state. The token totals are the sub-agent's running
        /// sums over all forwarded calls when at least one call was recorded, so a running
        /// sub-agent's snapshot shows the totals recorded so far; <see cref="SubAgentInfo.Usage"/>
        /// stays <c>null</c> until the first call is recorded.
        /// </summary>
        public SubAgentInfo Snapshot()
        {
            lock (this)
            {
                var usage = Usage;
                TimeSpan? elapsed = null;
                if (StartedTimestamp is { } startedTs)
                {
                    try
                    {
                        elapsed = CompletedTimestamp is { } completedTs
                            ? TimeProvider.GetElapsedTime(startedTs, completedTs)
                            : TimeProvider.GetElapsedTime(startedTs);
                        if (elapsed < TimeSpan.Zero)
                            elapsed = TimeSpan.Zero;
                    }
                    catch
                    {
                        elapsed = null;
                    }
                }
                return new SubAgentInfo
                {
                    Id = Id,
                    RunKey = RunKey,
                    Task = Task,
                    Model = Model,
                    StartedAt = StartedAt,
                    CompletedAt = CompletedAt,
                    Elapsed = elapsed,
                    Status = (SubAgentStatus)Status,
                    Summary = Summary,
                    Error = Error,
                    // The running total wins whenever a call was recorded: it is the sum over ALL of
                    // this sub-agent's calls, not the final round's usage. Only when nothing was
                    // recorded does the snapshot keep the previous behaviour (the child result's own
                    // usage, which is null in every such case).
                    InputTokens = usage?.InputTokens ?? InputTokens,
                    OutputTokens = usage?.OutputTokens ?? OutputTokens,
                    Usage = usage?.Clone()
                };
            }
        }
    }

    private readonly SubAgentOptions _options;
    private readonly IChatClient _defaultClient;
    private readonly AgentOptions _parentOptions;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _slots;
    private readonly object _lifecycleSync = new();
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, Entry> _runnerTasks = new();
    private int _counter;
    private int _disposed;

    /// <summary>
    /// The sink used for a sub-agent started directly by a host through the public
    /// <see cref="StartAsync(SubAgentRequest, CancellationToken)"/> (no parent execution to bind
    /// to). It reaches the parent options' <see cref="AgentOptions.OnUsage"/> only — there is no
    /// session to update — so directly-started sub-agents still report their usage live.
    /// </summary>
    private readonly UsageRecorder _fallbackUsageSink;

    /// <summary>
    /// The tool-authorization pair this manager was created with, fixed for its whole lifetime —
    /// the same "snapshot at creation" discipline as the capability ceiling and
    /// <see cref="_fallbackUsageSink"/>. Every <see cref="RunSpec"/> copies THIS value at acceptance
    /// time, so neither later <see cref="AgentOptions"/> mutation nor a later change of the pair can
    /// reach an accepted child. <c>null</c> means this manager was created without authorization, so
    /// its children register their tools unguarded.
    /// </summary>
    private readonly ToolAuthorizationCapture? _toolAuthorizationSnapshot;

    /// <summary>
    /// Test seam: whether this manager has been disposed.
    /// Tests use this to verify that CodingAgent.DisposeAsync disposed the manager.
    /// </summary>
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    private int _pendingStarts;

    // Capability ceiling: snapshotted from the parent options at construction time.
    private readonly bool _parentEnableBashSnapshot;
    private readonly bool _parentEnableFileOpsSnapshot;
    private readonly bool _parentEnableFileWritesSnapshot;
    private readonly bool _parentEnableSkillsSnapshot;
    private readonly string _workDirectorySnapshot;
    private readonly string? _virtualWorkDirectorySnapshot;
    private readonly ICommandExecutor? _bashCommandExecutorSnapshot;
    private readonly string? _additionalImagesRootSnapshot;
    private readonly Func<string, CancellationToken, Task<ImageAttachment?>>? _attachmentSelectorLoaderSnapshot;

    // Sub-agent child-customization snapshots, fixed at manager construction.
    private readonly bool _autoLoadWorkspaceInstructionsSnapshot;
    private readonly string? _customInstructionsSnapshot;
    private readonly Func<SubAgentChildContext, IReadOnlyList<AITool>>? _childCustomToolsFactorySnapshot;

    /// <summary>
    /// Test seam: invoked with the freshly built <see cref="AgentOptions"/> for each sub-agent,
    /// immediately before the sub-agent's <see cref="CodingAgent"/> is constructed.
    /// </summary>
    internal Action<AgentOptions>? OnSubAgentOptionsCreated { get; set; }

    /// <summary>
    /// Test seam: invoked at the very start of a sub-agent's background task, before any
    /// per-run configuration is consumed. Used to prove the run uses acceptance-time
    /// snapshots rather than the live request/options objects.
    /// </summary>
    internal Action? OnSubAgentRunStarting { get; set; }

    /// <summary>
    /// Test seam: invoked after a concurrency slot has been acquired but before the entry is
    /// tracked and the runner scheduled. Used to exercise post-slot startup rollback.
    /// </summary>
    internal Action? OnSlotAcquiredBeforeStart { get; set; }

    private AgentOptions? _lastChildOptions;
    private AgentSession? _lastChildSession;
    private int _lastChildUsedStreaming;

    /// <summary>
    /// Test seam: the most recently built child <see cref="AgentOptions"/> — captured at the moment
    /// the child <see cref="CodingAgent"/> is constructed, so a test can read the exact options the
    /// child ran under (including its tool-authorization pair) without installing a hook before the
    /// run. <c>null</c> until the first child is constructed.
    /// </summary>
    internal AgentOptions? LastChildOptions => Volatile.Read(ref _lastChildOptions);

    /// <summary>
    /// Test seam: the isolated in-memory session the most recent child executed in. Sub-agents use
    /// the streaming tool loop when the client supports it, so mid-loop compaction honors their
    /// context-window and <see cref="AgentOptions.CompactionRetainTokens"/> overrides.
    /// </summary>
    internal AgentSession? LastChildSession => Volatile.Read(ref _lastChildSession);

    /// <summary>
    /// Test seam: true when the most recent child used the streaming tool loop; false when its
    /// client only implemented the non-streaming API and the compatibility path was used.
    /// </summary>
    internal bool LastChildUsedStreaming => Volatile.Read(ref _lastChildUsedStreaming) != 0;

    /// <summary>
    /// Test seam: the tool-authorization pair this manager fixed at creation, which every child is
    /// built from. <c>null</c> when this manager's children register their tools unguarded.
    /// </summary>
    internal ToolAuthorizationCapture? ToolAuthorizationSnapshot => _toolAuthorizationSnapshot;

    /// <summary>The logger resolved by the constructor (explicit logger, else parent options logger).</summary>
    internal ILogger ResolvedLogger => _logger;

    /// <summary>The working directory snapshotted at construction time, used for RunSpec creation and ImageLoader resolution.</summary>
    internal string WorkDirectory => _workDirectorySnapshot;

    /// <summary>Optional virtual POSIX working directory (e.g. <c>/workspace</c> in container sandboxes) snapshotted at construction time.</summary>
    internal string? VirtualWorkDirectory => _virtualWorkDirectorySnapshot;

    /// <summary>
    /// The canonicalized additional images root snapshotted at construction time, or null when
    /// <see cref="SubAgentOptions.AdditionalImagesRoot"/> was not configured. Image/PDF attachments
    /// may be loaded from this directory IN ADDITION to <see cref="WorkDirectory"/>. Fixed at
    /// construction: mutating the options afterwards cannot widen the accepted roots.
    /// </summary>
    public string? AdditionalImagesRoot => _additionalImagesRootSnapshot;

    /// <summary>Optional host attachment-selector loader snapshotted at construction time.</summary>
    internal Func<string, CancellationToken, Task<ImageAttachment?>>? AttachmentSelectorLoader => _attachmentSelectorLoaderSnapshot;

    /// <summary>
    /// Raised when a sub-agent transitions state — once when it starts (<see cref="SubAgentStatus.Running"/>)
    /// and once when it reaches a terminal status. The argument is a <strong>detached snapshot</strong>
    /// the manager will NOT mutate further, safe to read from any thread; a FRESH instance is passed
    /// to EACH handler, so a handler mutating its copy does not affect other handlers. Handlers are
    /// invoked synchronously in registration order; a throwing handler is caught and logged without
    /// affecting other handlers or the manager. No event fires for validation failures.
    /// <para>
    /// Handlers must NOT synchronously block on manager lifecycle methods
    /// (<see cref="AwaitAsync"/>, <see cref="CancelAllAsync"/>, <see cref="DisposeAsync"/>) —
    /// doing so from a start/terminal notification can deadlock.
    /// </para>
    /// </summary>
    public event Action<SubAgentInfo>? SubAgentChanged;

    /// <summary>Creates a new sub-agent manager.</summary>
    /// <param name="options">Configuration for available models, limits, defaults, and optional image root.</param>
    /// <param name="defaultClient">Fallback client used when no model-specific client is selected.</param>
    /// <param name="parentOptions">Parent agent configuration; its capabilities bound those available to sub-agents.</param>
    /// <param name="logger">Optional logger; null uses the parent logger, then a no-op logger.</param>
    /// <remarks>
    /// This overload is a <b>trusted host entry point</b>: the manager captures the
    /// <see cref="AgentOptions.AuthorizeTool"/> pair from <paramref name="parentOptions"/> ONCE, here,
    /// exactly like its capability ceiling. Every sub-agent this manager starts then inherits that
    /// fixed pair — including children started through the public
    /// <see cref="StartAsync(SubAgentRequest, CancellationToken)"/>, whose own guarantee boundary is
    /// documented rather than guarded. Later mutation of <paramref name="parentOptions"/> does not
    /// change the pair this manager already fixed.
    /// <para>
    /// A manager created by a <see cref="CodingAgent"/> does NOT use this overload: it is given the
    /// pair that agent captured at its own construction, so mutating the parent options after the
    /// agent was constructed — including before the first execution, when this manager is created
    /// lazily — cannot change the policy the agent's sub-agents run under.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when a required argument is null.</exception>
    /// <exception cref="ArgumentException">Thrown when the model catalog is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when limits or timeouts are invalid.</exception>
    public SubAgentManager(SubAgentOptions options, IChatClient defaultClient, AgentOptions parentOptions, ILogger? logger = null)
        : this(options, defaultClient, parentOptions, logger, ToolAuthorizationCapture.Capture(parentOptions))
    {
    }

    internal SubAgentManager(
        SubAgentOptions options,
        IChatClient defaultClient,
        AgentOptions parentOptions,
        ILogger? logger,
        ToolAuthorizationCapture? captureToolAuthorization,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _defaultClient = defaultClient ?? throw new ArgumentNullException(nameof(defaultClient));
        _parentOptions = parentOptions ?? throw new ArgumentNullException(nameof(parentOptions));
        _logger = logger ?? parentOptions.Logger ?? NullLogger.Instance;
        _timeProvider = timeProvider ?? parentOptions.TimeProvider ?? TimeProvider.System;

        _parentEnableBashSnapshot = parentOptions.EnableBash;
        _parentEnableFileOpsSnapshot = parentOptions.EnableFileOps;
        _parentEnableFileWritesSnapshot = parentOptions.EnableFileWrites;
        _parentEnableSkillsSnapshot = parentOptions.EnableSkills;
        _workDirectorySnapshot = parentOptions.WorkDirectory;
        _virtualWorkDirectorySnapshot = parentOptions.VirtualWorkDirectory;
        _bashCommandExecutorSnapshot = parentOptions.BashCommandExecutor;
        _additionalImagesRootSnapshot = CanonicalizeAdditionalImagesRoot(options.AdditionalImagesRoot);
        _attachmentSelectorLoaderSnapshot = options.AttachmentSelectorLoader;
        _autoLoadWorkspaceInstructionsSnapshot = options.AutoLoadWorkspaceInstructions;
        _customInstructionsSnapshot = options.CustomInstructions;
        _childCustomToolsFactorySnapshot = options.ChildCustomToolsFactory;

        // Fixed ONCE, at creation, exactly like the capability ceiling above. Every RunSpec copies
        // this value at acceptance time, so neither later AgentOptions mutation nor a later change of
        // the pair can reach an already-accepted child in either direction.
        _toolAuthorizationSnapshot = captureToolAuthorization;

        if (options.MaxConcurrentSubAgents < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrentSubAgents must be at least 1.");
        if (options.DefaultTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "DefaultTimeout must be positive.");
        if (options.MaxTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxTimeout must be positive.");
        if (options.DefaultTimeout > options.MaxTimeout)
            throw new ArgumentOutOfRangeException(nameof(options), "DefaultTimeout cannot exceed MaxTimeout.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in options.AvailableModels)
        {
            if (model is null || string.IsNullOrWhiteSpace(model.Id))
                throw new ArgumentException("AvailableModels contains an entry with a null or blank Id.", nameof(options));
            if (!seen.Add(model.Id))
                throw new ArgumentException($"Duplicate model id '{model.Id}' in AvailableModels.", nameof(options));
            if (model.MaxSteps is <= 0)
                throw new ArgumentException(
                    $"AvailableModels entry '{model.Id}' has MaxSteps {model.MaxSteps}; it must be greater than zero.",
                    nameof(options));
            if (model.CompactionRetainTokens is <= 0)
                throw new ArgumentException(
                    $"AvailableModels entry '{model.Id}' has CompactionRetainTokens {model.CompactionRetainTokens}; it must be greater than zero.",
                    nameof(options));
            // ContextWindow <= 0 is legacy metadata meaning "unspecified" (it was accepted before
                // per-model context overrides existed), matching the application branch below.
        }

        _slots = new SemaphoreSlim(options.MaxConcurrentSubAgents, options.MaxConcurrentSubAgents);
        _fallbackUsageSink = new UsageRecorder(parentOptions, session: null, _logger);
    }

    /// <summary>
    /// Validates and canonicalizes <see cref="SubAgentOptions.AdditionalImagesRoot"/>.
    /// Null means "not configured" and is returned as null without validation. Any non-null value
    /// must be a non-blank, fully-qualified absolute path to an existing directory.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when a non-null value is not a valid existing fully-qualified directory.</exception>
    private static string? CanonicalizeAdditionalImagesRoot(string? configured)
    {
        if (configured is null) return null;

        if (configured.Trim().Length == 0)
            throw new ArgumentException(
                "AdditionalImagesRoot must not be empty or whitespace when configured.", "options");

        // Path.IsPathRooted is NOT sufficient: on Windows it accepts drive-relative ("C:images")
        // and root-relative ("\images") forms, which the one-argument Path.GetFullPath would then
        // resolve against the process's current directory/drive — silently turning relative
        // configuration into an accepted root. Only fully-qualified paths are allowed.
        if (!Path.IsPathFullyQualified(configured))
            throw new ArgumentException(
                $"AdditionalImagesRoot must be a fully-qualified absolute path, but was '{configured}'.", "options");

        string canonical;
        try
        {
            canonical = Path.GetFullPath(configured);
        }
        catch (Exception ex)
        {
            throw new ArgumentException(
                $"AdditionalImagesRoot '{configured}' is not a valid path: {ex.Message}", "options", ex);
        }

        if (!Directory.Exists(canonical))
        {
            throw new ArgumentException(
                File.Exists(canonical)
                    ? $"AdditionalImagesRoot '{configured}' is a file, not a directory."
                    : $"AdditionalImagesRoot '{configured}' does not exist or is not a directory.",
                "options");
        }

        // Normalize a trailing separator away, except for a filesystem root ("/" or "C:\")
        // where the separator is part of the root itself.
        if (!string.Equals(Path.GetPathRoot(canonical), canonical, StringComparison.Ordinal))
        {
            canonical = canonical.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return canonical;
    }

    /// <summary>
    /// Starts a sub-agent. Blocks until a concurrency slot is available.
    /// Validation failures return a standalone failed <see cref="SubAgentInfo"/> with an empty Id.
    /// <para>
    /// This overload is for a host starting a sub-agent with no parent execution to bind to: the
    /// sub-agent's model calls are forwarded to the fallback sink, which reports them to the parent
    /// options' <see cref="AgentOptions.OnUsage"/> only (no session).
    /// </para>
    /// </summary>
    /// <param name="request">The requested task and optional model, capabilities, timeout, and attachments.</param>
    /// <param name="ct">Cancels waiting for a concurrency slot; it does not cancel an accepted sub-agent.</param>
    /// <returns>The accepted sub-agent snapshot, or a failed snapshot with an empty ID when validation fails.</returns>
    /// <exception cref="ArgumentNullException">Propagated through the returned task when <paramref name="request"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">Propagated through the returned task when the manager is disposed before or while a slot is acquired.</exception>
    /// <exception cref="OperationCanceledException">Propagated through the returned task when <paramref name="ct"/> cancels the wait for a concurrency slot.</exception>
    /// <exception cref="ArgumentException">Propagated through the returned task when a configured client factory or post-slot startup callback throws this exception.</exception>
    public Task<SubAgentInfo> StartAsync(SubAgentRequest request, CancellationToken ct = default)
        => StartAsync(request, _fallbackUsageSink, ct);

    /// <summary>
    /// Starts a sub-agent whose model calls are forwarded to <paramref name="usageSink"/>.
    /// <para>
    /// This is the overload <see cref="CodingAgent"/> uses: it passes the recorder of the execution
    /// whose <c>start_sub_agent</c> tool call started the sub-agent, so every sub-agent call lands in
    /// that execution's summary, in its session (when it has one) and in the host's
    /// <see cref="AgentOptions.OnUsage"/>. The sink is captured here, at acceptance time, exactly
    /// like the rest of the per-run snapshot, so a later execution can never adopt a sub-agent that
    /// was already started.
    /// </para>
    /// <para>
    /// Validation failures return a standalone failed <see cref="SubAgentInfo"/> with an empty Id and
    /// a <c>null</c> <see cref="SubAgentInfo.Usage"/>, and never touch the sink.
    /// </para>
    /// </summary>
    /// <param name="request">The sub-agent request; snapshotted at acceptance time.</param>
    /// <param name="usageSink">The recorder this sub-agent's model calls are forwarded to.</param>
    /// <param name="ct">Cancels the wait for a concurrency slot; it does NOT cancel the started sub-agent.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="request"/> or <paramref name="usageSink"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the manager has been disposed.</exception>
    internal async Task<SubAgentInfo> StartAsync(SubAgentRequest request, UsageRecorder usageSink, CancellationToken ct = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (usageSink is null) throw new ArgumentNullException(nameof(usageSink));
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(SubAgentManager));

        EvictHistory();

        if (string.IsNullOrWhiteSpace(request.Task))
            return ValidationFailure("Task is required.");

        // Capture the task text immediately so later mutation cannot affect the run.
        var taskText = request.Task;

        IChatClient client;
        IChatClient? ownedClient = null;
        string? modelId = null;
        SubAgentModelInfo? selectedModel = null;
        var requestedModel = request.Model;
        if (string.IsNullOrWhiteSpace(requestedModel))
        {
            client = _options.DefaultClient ?? _defaultClient;
        }
        else
        {
            var model = _options.AvailableModels.FirstOrDefault(
                m => string.Equals(m.Id, requestedModel, StringComparison.OrdinalIgnoreCase));
            if (model is null)
            {
                var valid = string.Join(", ", _options.AvailableModels.Select(m => m.Id));
                return ValidationFailure($"Unknown model '{requestedModel}'. Valid models: {valid}");
            }
            if (_options.ClientFactory is null)
                return ValidationFailure($"ClientFactory is required to resolve model '{model.Id}'");
            modelId = model.Id;
            selectedModel = model;
            // A throwing factory is a pre-slot failure: nothing was created, nothing to clean up.
            client = _options.ClientFactory(model.Id);
            ownedClient = client;
        }

        try
        {
            var timeout = _options.DefaultTimeout;
            var requestedTimeout = request.Timeout;
            if (requestedTimeout.HasValue)
            {
                if (requestedTimeout.Value <= TimeSpan.Zero)
                    return ValidationFailure("Timeout must be positive.");
                timeout = requestedTimeout.Value > _options.MaxTimeout ? _options.MaxTimeout : requestedTimeout.Value;
            }

            if (request.Images is { Count: > 0 } images)
            {
                if (images.Count > ImageLoader.MaxImageCount)
                    return ValidationFailure($"Too many images: {images.Count} exceeds the limit of {ImageLoader.MaxImageCount}.");
                long totalBytes = 0;
                foreach (var img in images)
                {
                    if (img is null)
                        return ValidationFailure("Images collection contains a null entry.");
                    if (img.Data is null || img.Data.Length == 0)
                        return ValidationFailure("An image attachment has empty Data.");
                    if (string.IsNullOrWhiteSpace(img.MediaType))
                        return ValidationFailure("An image attachment has a blank MediaType.");
                    totalBytes += img.Data.Length;
                }
                if (totalBytes > ImageLoader.MaxTotalBytes)
                    return ValidationFailure($"Total image size {totalBytes} bytes exceeds the limit of {ImageLoader.MaxTotalBytes} bytes.");
            }

            // Fully immutable snapshot of everything the run needs.
            var spec = new RunSpec
            {
                Task = taskText,
                Timeout = timeout,
                SystemPrompt = request.SystemPrompt,
                EnableBash = (request.EnableBash ?? _options.DefaultEnableBash) && _parentEnableBashSnapshot,
                EnableFileOps = (request.EnableFileOps ?? _options.DefaultEnableFileOps) && _parentEnableFileOpsSnapshot,
                EnableFileWrites = (request.EnableFileWrites ?? _options.DefaultEnableFileWrites) && _parentEnableFileWritesSnapshot,
                EnableSkills = (request.EnableSkills ?? _options.DefaultEnableSkills) && _parentEnableSkillsSnapshot,
                Model = modelId,
                Client = client,
                SelectedModel = selectedModel,
                OwnedClientForDisposal = ownedClient,
                MaxSteps = selectedModel?.MaxSteps ?? _options.MaxSteps,
                CompactionRetainTokens = selectedModel?.CompactionRetainTokens ?? _parentOptions.CompactionRetainTokens,
                CompactionRetainRecent = _parentOptions.CompactionRetainRecent,
                CompactionThreshold = _parentOptions.CompactionThreshold,
                ForceBoundedCompaction = _parentOptions.ForceBoundedCompaction,
                AutoLoadWorkspaceInstructions = _autoLoadWorkspaceInstructionsSnapshot,
                CustomInstructions = _customInstructionsSnapshot,
                ChildCustomToolsFactory = _childCustomToolsFactorySnapshot,
                UsageSink = usageSink,
                WorkDirectory = _workDirectorySnapshot,
                MaxContextTokens = selectedModel?.ContextWindow is > 0
                    ? selectedModel.ContextWindow.Value
                    : _parentOptions.MaxContextTokens,
                CompactionClient = _parentOptions.CompactionClient,
                CompactionMaxTokens = _parentOptions.CompactionMaxTokens,
                ReasoningEffort = selectedModel?.ReasoningEffort ?? _parentOptions.ReasoningEffort,
                BashShell = _parentOptions.BashShell,
                BashShellPath = _parentOptions.BashShellPath,
                BashShellArgsFormat = _parentOptions.BashShellArgsFormat,
                // Sub-agents must not get a weaker home-directory guard or escape the parent sandbox.
                BashHomeGuard = _parentOptions.BashHomeGuard,
                BashCommandExecutor = _bashCommandExecutorSnapshot,
                VirtualWorkDirectory = _virtualWorkDirectorySnapshot,
                Images = SnapshotImages(request.Images),
                TimeProvider = _timeProvider,

                // Copied from the manager's fixed creation-time pair while the request is being
                // accepted — BEFORE the concurrency slot is awaited — so this child runs under the
                // policy that was in force at acceptance no matter what the host does afterwards.
                ToolAuthorization = _toolAuthorizationSnapshot
            };

            Interlocked.Increment(ref _pendingStarts);
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    throw new ObjectDisposedException(nameof(SubAgentManager));

                await _slots.WaitAsync(ct).ConfigureAwait(false);

                if (Volatile.Read(ref _disposed) != 0)
                {
                    _slots.Release();
                    throw new ObjectDisposedException(nameof(SubAgentManager));
                }

                // Post-slot startup transaction: on any failure release the slot, dispose any
                // created CTSs and leave no orphaned entry behind.
                CancellationTokenSource? cancelCts = null;
                Entry? entry = null;
                try
                {
                    cancelCts = new CancellationTokenSource();

                    OnSlotAcquiredBeforeStart?.Invoke();

                    var id = "sub-" + Interlocked.Increment(ref _counter).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    entry = new Entry
                    {
                        Id = id,
                        // Manager-scoped ids are deliberately short for model-facing tools; this
                        // separate key keeps CLI observations distinct across manager generations.
                        RunKey = Guid.NewGuid().ToString("N"),
                        Task = SubAgentInfo.Truncate(spec.Task, 200),
                        Model = modelId,
                        StartedAt = _timeProvider.GetUtcNow(),
                        StartedTimestamp = _timeProvider.GetTimestamp(),
                        TimeProvider = _timeProvider,
                        Status = (int)SubAgentStatus.Running
                    };
                    entry.CancelCts = cancelCts;

                    // Capture the Running snapshot BEFORE the background task can transition it.
                    var initial = entry.Snapshot();

                    // Publish entry and runner atomically under _lifecycleSync while gating the
                    // runner body until RaiseSubAgentChanged(initial) completes. CancelAllCoreAsync
                    // reads _entries and _runnerTasks under the same lock, eliminating any window
                    // where a newly started runner could escape cancellation or draining.
                    var capturedEntry = entry;
                    var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Task runner;
                    lock (_lifecycleSync)
                    {
                        _entries[id] = entry;
                        runner = Task.Run(async () =>
                        {
                            await startGate.Task.ConfigureAwait(false);
                            await RunAsync(capturedEntry, spec).ConfigureAwait(false);
                        });
                        entry.Runner = runner;
                        _runnerTasks[runner] = capturedEntry;
                    }
                    _ = runner.ContinueWith(
                        static (completed, state) =>
                        {
                            var tasks = (ConcurrentDictionary<Task, Entry>)state!;
                            tasks.TryRemove(completed, out _);
                        },
                        _runnerTasks,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);

                    // Ownership handed to the runner before raising the start notification.
                    cancelCts = null;
                    ownedClient = null;

                    // Fire the start event BEFORE releasing startGate so RunAsync cannot race
                    // ahead of the start notification; always release startGate in finally so a
                    // runner can never stall waiting for it.
                    try
                    {
                        RaiseSubAgentChanged(initial);
                    }
                    finally
                    {
                        startGate.TrySetResult();
                    }

                    return initial;
                }
                catch
                {
                    try { cancelCts?.Dispose(); } catch (ObjectDisposedException) { }
                    if (entry != null)
                        _entries.TryRemove(entry.Id, out _);
                    try { _slots.Release(); } catch (ObjectDisposedException) { } catch (SemaphoreFullException) { }
                    throw;
                }
            }
            finally
            {
                Interlocked.Decrement(ref _pendingStarts);
            }
        }
        finally
        {
            if (ownedClient != null)
                await DisposeOwnedClientAsync(ownedClient).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs one child execution, preferring the streaming tool loop and falling back to the
    /// non-streaming API for legacy clients that do not implement streaming. The fallback is
    /// limited to NotImplementedException/NotSupportedException so real provider failures still
    /// surface through the normal child failure path.
    /// </summary>
    private async Task<AgentResult> ExecuteChildAsync(
        CodingAgent agent,
        AgentSession childSession,
        RunSpec spec,
        CancellationToken ct)
    {
        Volatile.Write(ref _lastChildUsedStreaming, 0);
        AgentResult? result = null;
        var streamingStarted = false;
        try
        {
            await foreach (var update in agent.ExecuteStreamingAsync(
                               childSession, spec.Task, spec.Images, ct).ConfigureAwait(false))
            {
                // Only a failure to start streaming may fall back to the legacy non-streaming
                // path. Once any update arrived (or a tool round ran), restarting would replay
                // side effects: a child could write the same artifact or run the same shell
                // command twice. After this boundary a streaming failure is a normal failure.
                streamingStarted = true;
                if (update.Kind == StreamingUpdateKind.Completed)
                    result = update.Result;
            }
        }
        catch (Exception ex) when (!streamingStarted && ex is NotImplementedException or NotSupportedException)
        {
            // Legacy clients may never have implemented GetStreamingResponseAsync. Route them
            // through the same session-backed manual tool loop (exact per-call MaxSteps budget,
            // tool authorization, mid-loop compaction and terminal-answer extraction) rather than
            // FunctionInvokingChatClient.
            return await agent.ExecuteManualToolLoopNonStreamingAsync(childSession, spec.Task, spec.Images, ct)
                .ConfigureAwait(false);
        }

        Volatile.Write(ref _lastChildUsedStreaming, 1);
        return result ?? new AgentResult
        {
            Status = "Error",
            Message = "Sub-agent produced no result.",
        };
    }

    /// <summary>Disposes a manager-owned client, never throwing and never blocking synchronously.</summary>
    private async ValueTask DisposeOwnedClientAsync(IChatClient? client)
    {
        if (client is null) return;
        try
        {
            if (client is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else if (client is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
        catch (Exception ex)
        {
            SafeLogWarning(ex, "Failed to dispose sub-agent client");
        }
    }

    private SubAgentInfo ValidationFailure(string message)
    {
        var now = _timeProvider.GetUtcNow();
        return new SubAgentInfo
        {
            Id = string.Empty,
            Task = string.Empty,
            Status = SubAgentStatus.Failed,
            Error = message,
            Summary = null,
            StartedAt = now,
            CompletedAt = now,
            Elapsed = TimeSpan.Zero
        };
    }

    private static IReadOnlyList<ImageAttachment>? SnapshotImages(IReadOnlyList<ImageAttachment>? source)
    {
        if (source is null) return null;
        var result = new List<ImageAttachment>(source.Count);
        foreach (var img in source)
        {
            var clonedData = new byte[img.Data.Length];
            Array.Copy(img.Data, clonedData, img.Data.Length);
            result.Add(new ImageAttachment
            {
                Data = clonedData,
                MediaType = img.MediaType,
                Name = img.Name
            });
        }
        return result;
    }

    private async Task RunAsync(Entry entry, RunSpec spec)
    {
        CancellationTokenSource? timeoutCts = null;
        var cancelCts = entry.CancelCts!;
        CancellationTokenSource? linked = null;
        var status = SubAgentStatus.Failed;
        string? summary = null;
        string? error = null;
        UsageDetails? usage = null;
        try
        {
            // Test seam: lets a test suspend the runner before it reads anything.
            OnSubAgentRunStarting?.Invoke();

            // The caller's token is intentionally NOT linked: once started, the sub-agent's
            // lifetime is governed solely by its own TimeProvider-backed timeout and CancelAllAsync.
            // Sample the monotonic origin immediately before arming the timer so scheduling jitter
            // never makes the displayed countdown more optimistic than the real deadline.
            var timeoutStartTimestamp = spec.TimeProvider.GetTimestamp();
            timeoutCts = new CancellationTokenSource(spec.Timeout, spec.TimeProvider);
            linked = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancelCts.Token);

            var childContext = new SubAgentChildContext
            {
                SubAgentId = entry.Id,
                ModelId = spec.Model,
                EnableBash = spec.EnableBash,
                EnableFileOps = spec.EnableFileOps,
                EnableFileWrites = spec.EnableFileWrites,
                EnableSkills = spec.EnableSkills,
                WorkDirectory = spec.WorkDirectory,
                VirtualWorkDirectory = spec.VirtualWorkDirectory
            };

            // Copy and validate exactly the list that is registered. A factory returning a mutable or
            // stateful list must not be able to change the tool surface between validation and use.
            var childCustomTools = spec.ChildCustomToolsFactory?.Invoke(childContext)?.ToList()
                                   ?? new List<AITool>();
            CodingAgent.ThrowOnReservedToolNames(childCustomTools);
            linked.Token.ThrowIfCancellationRequested();

            var subOptions = new AgentOptions
            {
                WorkDirectory = spec.WorkDirectory,
                MaxSteps = spec.MaxSteps,
                EnableBash = spec.EnableBash,
                EnableFileOps = spec.EnableFileOps,
                EnableFileWrites = spec.EnableFileWrites,
                EnableSkills = spec.EnableSkills,
                CustomTools = childCustomTools,
                AutoLoadWorkspaceInstructions = spec.AutoLoadWorkspaceInstructions,
                CustomInstructions = spec.CustomInstructions,
                ShowToolCallsInStream = true,
                RethrowStreamingNotImplemented = true,
                ForceBoundedCompaction = spec.ForceBoundedCompaction ||
                                         spec.SelectedModel?.CompactionRetainTokens is not null,
                MaxContextTokens = spec.MaxContextTokens,
                CompactionClient = spec.CompactionClient,
                CompactionMaxTokens = spec.CompactionMaxTokens,
                CompactionRetainTokens = spec.CompactionRetainTokens,
                CompactionRetainRecent = spec.CompactionRetainRecent,
                CompactionThreshold = spec.CompactionThreshold,
                ReasoningEffort = spec.ReasoningEffort,
                BashShell = spec.BashShell,
                BashShellPath = spec.BashShellPath,
                BashShellArgsFormat = spec.BashShellArgsFormat,
                BashHomeGuard = spec.BashHomeGuard,
                BashCommandExecutor = spec.BashCommandExecutor,
                VirtualWorkDirectory = spec.VirtualWorkDirectory,
                Logger = _logger,
                TimeProvider = spec.TimeProvider,
                ExecutionTimeout = spec.Timeout,
                ExecutionTimeoutStartTimestamp = timeoutStartTimestamp
            };
            if (spec.SystemPrompt != null)
                subOptions.SystemPrompt = spec.SystemPrompt;

            // The child's own usage reporting is forwarded to the parent execution's recorder, as
            // the child's calls end (live). The parent's OnUsage delegate is NEVER assigned to the
            // child: the child gets this forwarder, which stamps the sub-agent id, maps the source
            // and records into the bound sink.
            subOptions.OnUsage = usageEvent => ForwardUsage(entry, spec, usageEvent);

            // The child's tool authorization comes from the pair captured with THIS run's spec at
            // acceptance — never from the live parent options. That value is the manager's own
            // creation-time snapshot (the field is readonly and written once), so a host that
            // enables, disables, replaces or re-correlates authorization afterwards can neither
            // grant nor revoke it for an already-accepted child. When the accepted pair is null the
            // child captures no callback, so it registers its tools unguarded and its own
            // FileTools/BashTools/SkillTools keep the pre-authorization shape byte for byte.
            subOptions.AuthorizeTool = spec.ToolAuthorization?.AuthorizeTool;
            subOptions.ToolAuthorizationCorrelationId = spec.ToolAuthorization?.CorrelationId;
            subOptions.ToolAuthorizationSubAgentId = entry.Id;

            OnSubAgentOptionsCreated?.Invoke(subOptions);

            // Publish the exact options the child is about to be constructed from (test seam; a
            // plain reference write, so it cannot change what the child sees).
            Volatile.Write(ref _lastChildOptions, subOptions);

            var agent = new CodingAgent(spec.Client, subOptions);
            // Execute in an isolated in-memory session. The streaming tool loop is preferred because
            // it preserves the child's multi-round history and makes per-model
            // ContextWindow/CompactionRetainTokens overrides effective: the stateless
            // ExecuteAsync(task, ...) path skips both the initial and mid-loop compaction checks.
            //
            // Compatibility fallback: older/host-supplied IChatClient implementations may implement
            // only GetResponseAsync (their streaming method throws NotImplementedException). The
            // pre-0.9 child path was non-streaming for exactly those clients, so keep it working
            // while real provider clients use the streaming path.
            var childSession = AgentSession.Create();
            Volatile.Write(ref _lastChildSession, childSession);
            var result = await ExecuteChildAsync(agent, childSession, spec, linked.Token).ConfigureAwait(false);

            // A client that ignores cancellation can return normally after the token fired. Do
            // not let that turn a cancelled/timed-out run into a Completed one.
            linked.Token.ThrowIfCancellationRequested();

            if (!string.Equals(result.Status, "Success", StringComparison.Ordinal))
            {
                status = SubAgentStatus.Failed;
                summary = null;
                error = result.Message;
                usage = result.Usage;
            }
            else
            {
                status = SubAgentStatus.Completed;

                // Preserve the successful sub-agent's terminal tool-free answer verbatim: no
                // truncation, trimming or normalization. The parent receives the
                // complete text via AwaitAsync / await_sub_agents. Fall back to the
                // aggregate only for compatibility clients that do not populate the
                // internal terminal-text companion.
                summary = result.SubAgentTerminalText ?? result.Message ?? string.Empty;
                error = null;
                usage = result.Usage;
            }
        }
        catch (OperationCanceledException)
        {
            // Determine which source caused the cancellation. Timeout wins when both fired
            // only if the timeout source is the one that is cancelled; otherwise it is a
            // manager-initiated cancellation.
            if (timeoutCts?.IsCancellationRequested == true)
            {
                status = SubAgentStatus.TimedOut;
                error = "Sub-agent timed out.";
            }
            else
            {
                status = SubAgentStatus.Cancelled;
                error = "Sub-agent was cancelled.";
            }
            summary = null;
            usage = null;
        }
        catch (Exception ex)
        {
            SafeLogWarning(ex, "Sub-agent {Id} failed", entry.Id);
            status = SubAgentStatus.Failed;
            summary = null;
            error = ex.Message;
            usage = null;
        }
        finally
        {
            // Dispose the owned client BEFORE signalling completion so awaiters can rely on
            // "await returned ⇒ owned client already disposed". Nested try/finally blocks guarantee
            // that no observer, logger or client-disposal fault can ever strand Completion or leak
            // a concurrency slot.
            try
            {
                await DisposeOwnedClientAsync(spec.OwnedClientForDisposal).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                SafeLogWarning(ex, "Failed to dispose sub-agent client for {Id}", entry.Id);
            }
            finally
            {
                try
                {
                    Complete(entry, status, summary, error, usage);
                }
                catch (Exception ex)
                {
                    SafeLogWarning(ex, "Sub-agent {Id} completion bookkeeping failed", entry.Id);
                }
                finally
                {
                    entry.Completion.TrySetResult(true);
                    try { linked?.Dispose(); }
                    catch (ObjectDisposedException) { }
                    catch (Exception ex) { SafeLogWarning(ex, "Failed to dispose linked CTS for sub-agent {Id}", entry.Id); }
                    try { timeoutCts?.Dispose(); }
                    catch (ObjectDisposedException) { }
                    catch (Exception ex) { SafeLogWarning(ex, "Failed to dispose timeout CTS for sub-agent {Id}", entry.Id); }
                    try { cancelCts.Dispose(); }
                    catch (ObjectDisposedException) { }
                    catch (Exception ex) { SafeLogWarning(ex, "Failed to dispose cancel CTS for sub-agent {Id}", entry.Id); }
                    try { _slots.Release(); }
                    catch (ObjectDisposedException) { }
                    catch (SemaphoreFullException) { }
                    catch (Exception ex) { SafeLogWarning(ex, "Failed to release concurrency slot for sub-agent {Id}", entry.Id); }
                }
            }
        }
    }

    /// <summary>
    /// The child's <see cref="AgentOptions.OnUsage"/> handler: forwards ONE ended sub-agent model
    /// call to this sub-agent's bound parent recorder, exactly once, and adds it to the sub-agent's
    /// own running total.
    /// <para>
    /// The handler runs on the child's thread while the child execution records a call, so it can
    /// never throw: <see cref="UsageRecorder.Record"/> already contains host-handler, session and
    /// logging failures, and the sub-agent total is updated under the entry's own lock, but the
    /// whole body is guarded anyway so no forwarding failure — including a failure of the parent run
    /// — can ever escape into the child (or the parent) execution.
    /// </para>
    /// </summary>
    /// <param name="entry">The sub-agent whose call ended.</param>
    /// <param name="spec">The run snapshot holding the bound sink.</param>
    /// <param name="usageEvent">The child's recorded call; never <c>null</c>.</param>
    private void ForwardUsage(Entry entry, RunSpec spec, UsageEvent usageEvent)
    {
        try
        {
            entry.AddUsage(usageEvent);
            spec.UsageSink.Record(MapChildUsage(entry.Id, usageEvent));
        }
        catch (Exception ex)
        {
            // Deliberately swallowed (best effort, with its own guard): reporting a sub-agent's
            // usage must never fail the sub-agent's model call, nor the parent's run.
            try
            {
                _logger.LogWarning(ex, "Failed to forward usage of sub-agent {Id}.", entry.Id);
            }
            catch
            {
                // Swallowed deliberately; see above.
            }
        }
    }

    /// <summary>
    /// Maps one child-execution usage event onto the sub-agent event forwarded to the parent: the
    /// child's <see cref="UsageSource.Agent"/> becomes <see cref="UsageSource.SubAgent"/> and its
    /// <see cref="UsageSource.Compaction"/> becomes <see cref="UsageSource.SubAgentCompaction"/>; the
    /// child's model and the call's usage are copied unchanged (the child's recording client already
    /// resolved the model from the child client's <see cref="ChatClientMetadata"/>, falling back to
    /// the response model); and <see cref="UsageEvent.SubAgentId"/> is set to the sub-agent id.
    /// <para>
    /// Any other source is mapped to <see cref="UsageSource.SubAgent"/>: a child execution only
    /// produces <see cref="UsageSource.Agent"/> and <see cref="UsageSource.Compaction"/>.
    /// </para>
    /// </summary>
    /// <param name="subAgentId">The sub-agent id the call belongs to (for example <c>sub-1</c>).</param>
    /// <param name="usageEvent">The child's recorded call.</param>
    /// <returns>The event to record into the parent execution's recorder.</returns>
    internal static UsageEvent MapChildUsage(string subAgentId, UsageEvent usageEvent)
    {
        var source = usageEvent.Source switch
        {
            UsageSource.Compaction => UsageSource.SubAgentCompaction,
            _ => UsageSource.SubAgent
        };

        return new UsageEvent(source, usageEvent.Model, usageEvent.Usage, subAgentId);
    }

    /// <summary>
    /// Records the terminal outcome of a sub-agent. The first terminal transition wins and is
    /// never overwritten. Terminal fields and history eviction are applied BEFORE waiters are
    /// signalled so an <see cref="AwaitAsync"/> continuation always observes a consistent state.
    /// </summary>
    private void Complete(Entry entry, SubAgentStatus status, string? summary, string? error, UsageDetails? usage)
    {
        DateTimeOffset completedAt;
        long? completedTs;
        try
        {
            completedAt = _timeProvider.GetUtcNow();
            completedTs = _timeProvider.GetTimestamp();
        }
        catch (Exception ex)
        {
            SafeLogWarning(ex, "TimeProvider failed during completion of sub-agent {Id}", entry.Id);
            completedAt = DateTimeOffset.UtcNow;
            completedTs = null;
        }

        var transitioned = false;
        lock (entry)
        {
            if (entry.Terminal == 0)
            {
                // 1. Terminal fields first.
                entry.Summary = summary;
                entry.Error = error;
                entry.InputTokens = usage?.InputTokenCount;
                entry.OutputTokens = usage?.OutputTokenCount;
                entry.CompletedAt = completedAt;
                entry.CompletedTimestamp = completedTs;
                entry.Status = (int)status;

                // 2. Terminal flag (guarded transition).
                Interlocked.Exchange(ref entry.Terminal, 1);
                transitioned = true;
            }
        }

        if (!transitioned)
        {
            // Guarantee waiters wake even if a prior completion attempt somehow faulted after
            // setting the terminal bit.
            entry.Completion.TrySetResult(true);
            return;
        }

        try
        {
            // 3. Fire the terminal notification BEFORE waking waiters. A host may persist
            // usage/events in this callback; AwaitAsync/CancelAllAsync returning must mean that
            // notification has finished, not merely that the runner reached a terminal status.
            var terminalSnapshot = entry.Snapshot();
            RaiseSubAgentChanged(terminalSnapshot);
        }
        catch (Exception ex)
        {
            SafeLogWarning(ex, "Sub-agent {Id} terminal notification failed", entry.Id);
        }
        finally
        {
            // 4. Always enforce the history cap and wake AwaitAsync/CancelAllAsync waiters, even
            // when a handler or logger threw.
            try { EvictHistory(); } catch { }
            entry.Completion.TrySetResult(true);
        }
    }

    private void EvictHistory()
    {
        var completed = _entries.Values
            .Where(e => Volatile.Read(ref e.Terminal) == 1)
            .OrderBy(e => e.CompletedAt ?? DateTimeOffset.MaxValue)
            .ToList();

        var excess = completed.Count - MaxCompletedHistory;
        for (var i = 0; i < excess; i++)
        {
            _entries.TryRemove(completed[i].Id, out _);
        }
    }

    /// <summary>Returns a snapshot of one or all tracked sub-agents. Unknown IDs return an empty list.</summary>
    /// <param name="id">Sub-agent ID to look up; null returns all currently tracked sub-agents.</param>
    /// <returns>A list containing the matching snapshot, all snapshots, or an empty list for an unknown ID.</returns>
    public IReadOnlyList<SubAgentInfo> GetStatus(string? id = null)
    {
        if (id is null)
        {
            return _entries.Values
                .OrderBy(e => e.StartedAt)
                .Select(e => e.Snapshot())
                .ToList();
        }

        return _entries.TryGetValue(id, out var entry)
            ? new List<SubAgentInfo> { entry.Snapshot() }
            : new List<SubAgentInfo>();
    }

    /// <summary>
    /// Awaits the specified sub-agents (or all currently tracked ones) and returns their final snapshots.
    /// Never throws for failed or timed-out sub-agents.
    /// </summary>
    /// <param name="ids">IDs to await; null awaits all sub-agents tracked when the call begins. Unknown IDs are ignored.</param>
    /// <param name="ct">Cancels this wait without cancelling the sub-agents.</param>
    /// <returns>Final snapshots for the tracked sub-agents selected by <paramref name="ids"/>.</returns>
    /// <exception cref="OperationCanceledException">Propagated through the returned task when <paramref name="ct"/> cancels a wait that has not already completed.</exception>
    public async Task<IReadOnlyList<SubAgentInfo>> AwaitAsync(IEnumerable<string>? ids = null, CancellationToken ct = default)
    {
        List<Entry> targets;
        if (ids is null)
        {
            targets = _entries.Values.OrderBy(e => e.StartedAt).ToList();
        }
        else
        {
            targets = new List<Entry>();
            foreach (var id in ids)
            {
                if (id != null && _entries.TryGetValue(id, out var e))
                    targets.Add(e);
            }
        }

        foreach (var entry in targets)
        {
            await WaitForAsync(entry, ct).ConfigureAwait(false);
        }

        return targets.Select(e => e.Snapshot()).ToList();
    }

    private static async Task WaitForAsync(Entry entry, CancellationToken ct)
    {
        if (entry.Completion.Task.IsCompleted) return;
        if (!ct.CanBeCanceled)
        {
            await entry.Completion.Task.ConfigureAwait(false);
            return;
        }

        var cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (ct.Register(() => cancelTcs.TrySetCanceled(ct)))
        {
            var finished = await Task.WhenAny(entry.Completion.Task, cancelTcs.Task).ConfigureAwait(false);
            await finished.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Cancels one tracked sub-agent and waits for it to reach a terminal status. Unknown or blank
    /// ids return <see langword="null"/>. Cancelling a sub-agent that already completed is a no-op
    /// that returns its final snapshot.
    /// </summary>
    /// <param name="id">The sub-agent id to cancel.</param>
    /// <param name="ct">Cancels this wait without cancelling the sub-agent.</param>
    /// <returns>The sub-agent's final snapshot, or <see langword="null"/> when the id is unknown.</returns>
    public async Task<SubAgentInfo?> CancelAsync(string? id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (!_entries.TryGetValue(id, out var entry)) return null;

        if (Volatile.Read(ref entry.Terminal) == 0)
        {
            try { entry.CancelCts?.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { SafeLogWarning(ex, "Failed to cancel sub-agent {Id}", entry.Id); }
        }

        await WaitForAsync(entry, ct).ConfigureAwait(false);
        return entry.Snapshot();
    }

    /// <summary>
    /// Cancels the sub-agent with the given process-unique <see cref="SubAgentInfo.RunKey"/>.
    /// Unlike <see cref="CancelAsync(string?, CancellationToken)"/>, this cannot be ambiguous when
    /// more than one manager generation has used the same short id (for example <c>sub-1</c>).
    /// </summary>
    /// <param name="runKey">The run key shown by a host for the run to cancel.</param>
    /// <param name="ct">Cancels this wait without cancelling the sub-agent.</param>
    /// <returns>The final snapshot, or <c>null</c> when no tracked run has that key.</returns>
    public async Task<SubAgentInfo?> CancelByRunKeyAsync(string? runKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(runKey)) return null;

        Entry? match = null;
        var matchedPrefix = false;
        foreach (var entry in _entries.Values)
        {
            if (string.Equals(entry.RunKey, runKey, StringComparison.Ordinal))
            {
                match = entry;
                matchedPrefix = false;
                break;
            }

            if (entry.RunKey.StartsWith(runKey, StringComparison.Ordinal))
            {
                // A prefix is convenient because the CLI shows a short run handle, but it is
                // only safe when exactly one live run matches it.
                if (matchedPrefix)
                    return null;
                match = entry;
                matchedPrefix = true;
            }
        }

        if (match is null)
            return null;

        if (Volatile.Read(ref match.Terminal) == 0)
        {
            try { match.CancelCts?.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { SafeLogWarning(ex, "Failed to cancel sub-agent {Id}", match.Id); }
        }

        await WaitForAsync(match, ct).ConfigureAwait(false);
        return match.Snapshot();
    }

    /// <summary>Cancels all running sub-agents and waits until each has reached a terminal status.</summary>
    public Task CancelAllAsync() => CancelAllCoreAsync();

    private async Task CancelAllCoreAsync()
    {
        var snapshot = _entries.Values.ToList();

        foreach (var entry in snapshot)
        {
            if (Volatile.Read(ref entry.Terminal) == 1) continue;
            try { entry.CancelCts?.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { SafeLogWarning(ex, "Failed to cancel sub-agent {Id}", entry.Id); }
        }

        foreach (var entry in snapshot)
        {
            var runner = entry.Runner;
            if (runner != null)
            {
                try { await runner.ConfigureAwait(false); }
                catch (Exception ex)
                {
                    SafeLogDebug(ex, "Sub-agent {Id} ended with an exception", entry.Id);

                    // The runner Task itself faulted, so its own completion handler never
                    // ran and the entry would otherwise never reach a terminal status —
                    // making the await below hang forever. Record the fault here.
                    Complete(entry, SubAgentStatus.Failed, null, ex.Message, null);
                }
            }

            try { await entry.Completion.Task.ConfigureAwait(false); }
            catch (Exception ex) { SafeLogDebug(ex, "Sub-agent {Id} completion faulted", entry.Id); }
        }

        // Synchronize reading _entries and _runnerTasks with StartAsync publication so no
        // newly launched runner can slip past the empty check without being cancelled and joined.
        while (true)
        {
            Entry[] entriesNow;
            KeyValuePair<Task, Entry>[] activeRunners;
            lock (_lifecycleSync)
            {
                entriesNow = _entries.Values.ToArray();
                activeRunners = _runnerTasks.ToArray();
            }

            foreach (var entry in entriesNow)
            {
                if (Volatile.Read(ref entry.Terminal) == 1) continue;
                try { entry.CancelCts?.Cancel(); }
                catch (ObjectDisposedException) { }
                catch (Exception ex) { SafeLogWarning(ex, "Failed to cancel sub-agent {Id}", entry.Id); }
            }

            if (activeRunners.Length == 0)
                break;

            foreach (var (_, entry) in activeRunners)
            {
                if (Volatile.Read(ref entry.Terminal) == 1) continue;
                try { entry.CancelCts?.Cancel(); }
                catch (ObjectDisposedException) { }
                catch (Exception ex) { SafeLogWarning(ex, "Failed to cancel sub-agent {Id}", entry.Id); }
            }

            try { await Task.WhenAll(activeRunners.Select(kv => kv.Key)).ConfigureAwait(false); }
            catch (Exception ex) { SafeLogDebug(ex, "A sub-agent runner faulted during cancellation"); }
        }
    }

    private void RaiseSubAgentChanged(SubAgentInfo info)
    {
        Delegate[]? handlers;
        try
        {
            handlers = SubAgentChanged?.GetInvocationList();
        }
        catch (Exception ex)
        {
            SafeLogWarning(ex, "Failed to enumerate SubAgentChanged handlers.");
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
                SafeLogWarning(ex, "SubAgentChanged handler threw an exception.");
            }
        }
    }

    private void SafeLogWarning(Exception ex, string message, params object?[] args)
    {
        try { _logger.LogWarning(ex, message, args); }
        catch { /* Diagnostics must never break lifecycle bookkeeping or slot release. */ }
    }

    private void SafeLogDebug(Exception ex, string message, params object?[] args)
    {
        try { _logger.LogDebug(ex, message, args); }
        catch { /* Diagnostics must never break lifecycle bookkeeping or slot release. */ }
    }

    /// <summary>Cancels running sub-agents and releases resources.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try
        {
            // Cancel everything currently tracked; this frees concurrency slots so any
            // StartAsync still waiting for a slot can wake up and bail out.
            await CancelAllCoreAsync().ConfigureAwait(false);

            // Wait for in-flight StartAsync calls to observe the disposed flag and unwind.
            while (Volatile.Read(ref _pendingStarts) > 0)
            {
                await Task.Delay(1).ConfigureAwait(false);
            }

            // Anything that slipped in before the flag was observed is cancelled here.
            await CancelAllCoreAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SafeLogDebug(ex, "Error while cancelling sub-agents during dispose");
        }

        _slots.Dispose();
    }
}
