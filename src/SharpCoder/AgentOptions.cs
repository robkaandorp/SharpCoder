using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.IO;
using SharpCoder.SubAgents;
using SharpCoder.Tools;

namespace SharpCoder;

/// <summary>Configures the tools, prompts, model behavior, and context management for a <see cref="CodingAgent"/>.</summary>
public sealed class AgentOptions
{
    private string _workDirectory = Directory.GetCurrentDirectory();

    /// <summary>
    /// The working directory for the agent. Must be a valid, existing directory.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when the value is null or whitespace.</exception>
    /// <exception cref="DirectoryNotFoundException">Thrown when the directory does not exist.</exception>
    public string WorkDirectory
    {
        get => _workDirectory;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException("WorkDirectory cannot be null or empty.", nameof(WorkDirectory));
            var fullPath = Path.GetFullPath(value);
            if (!Directory.Exists(fullPath))
                throw new DirectoryNotFoundException($"WorkDirectory does not exist: {fullPath}");
            _workDirectory = fullPath;
        }
    }

    /// <summary>
    /// Tool-call budget for the execution; enforcement depends on the execution path.
    /// The manual streaming tool loop (<see cref="ShowToolCallsInStream"/>) enforces <c>MaxSteps</c>
    /// per tool call without executing calls beyond the budget, then allows a final tool-free answer round;
    /// the <c>FunctionInvokingChatClient</c> path applies <c>MaxSteps</c> as <c>MaximumIterationsPerRequest</c>
    /// (up to <c>MaxSteps</c> SDK tool rounds plus a final model request).
    /// Defaults to 25; reaching the path's limit returns a result with status <c>MaxStepsReached</c>.
    /// </summary>
    public int MaxSteps { get; set; } = 25;

    /// <summary>
    /// Enables the bash/shell execution tool. Defaults to <c>false</c> for security.
    /// <para>
    /// <b>WARNING:</b> When enabled, the LLM can execute arbitrary shell commands on the
    /// host system with the same privileges as the running process. Apart from the best-effort
    /// <see cref="BashHomeGuard"/> (which blocks <c>$HOME</c> assignment and destructive home paths),
    /// there is no sandboxing, command filtering, or directory confinement — the agent has full
    /// shell access.
    /// Only enable this in trusted or sandboxed environments (e.g. containers, CI runners).
    /// </para>
    /// </summary>
    public bool EnableBash { get; set; } = false;

    /// <summary>
    /// Selects which shell <c>execute_bash_command</c> launches. Defaults to
    /// <see cref="SharpCoder.ShellPreference.Auto"/>: on Windows it prefers PowerShell 7+
    /// (<c>pwsh</c>) when found on PATH, then Windows PowerShell (<c>powershell.exe</c>),
    /// then <c>cmd.exe</c>; on Linux/macOS it prefers <c>bash</c> from PATH and falls back to
    /// <c>/bin/sh</c>. <see cref="SharpCoder.ShellPreference.PowerShell"/>,
    /// <see cref="SharpCoder.ShellPreference.Pwsh"/> and <see cref="SharpCoder.ShellPreference.Cmd"/>
    /// are Windows-only and throw <see cref="System.InvalidOperationException"/> elsewhere.
    /// <see cref="SharpCoder.ShellPreference.Bash"/> is valid on both platforms (bash from PATH on
    /// Windows, e.g. Git for Windows or WSL).
    /// <para>
    /// The shell is resolved once, when the agent is constructed, not per command.
    /// If the requested shell cannot be found, construction throws <see cref="System.InvalidOperationException"/>;
    /// a misconfigured <see cref="BashShell"/> fails fast at startup rather than on the first command.
    /// </para>
    /// In <see cref="SharpCoder.ShellPreference.Auto"/> on Unix, falling back to <c>/bin/sh</c> is only
    /// an option when no <c>bash</c> is found on PATH.
    /// Ignored when <see cref="BashShellPath"/> is set.
    /// </summary>
    public SharpCoder.ShellPreference BashShell { get; set; } = SharpCoder.ShellPreference.Auto;

    /// <summary>
    /// Optional shell executable override used by <c>execute_bash_command</c>. When set,
    /// this path is used instead of <see cref="BashShell"/>. Typical uses on Windows: <c>bash.exe</c> (WSL),
    /// <c>C:\Program Files\Git\bin\bash.exe</c> (Git Bash), or a fully pinned <c>pwsh.exe</c> path.
    /// <para>
    /// When overriding, also set <see cref="BashShellArgsFormat"/> if the shell's flag
    /// for passing a single command string is not <c>-c "..."</c>.
    /// </para>
    /// </summary>
    public string? BashShellPath { get; set; }

    /// <summary>
    /// Optional formatter that converts the LLM-supplied command string into the argument
    /// string passed to <see cref="BashShellPath"/>. The returned string is split on whitespace
    /// into individual arguments; runs of single- or double-quoted text are grouped into one
    /// argument (quote characters are dropped) and there is no escape processing —
    /// <c>\</c> is not special. When <see cref="BashShellPath"/> is set without this formatter,
    /// the command is passed as a single argument after <c>-c</c>.
    /// </summary>
    public Func<string, string>? BashShellArgsFormat { get; set; }

    /// <summary>
    /// Default whole-capture timeout for <c>execute_bash_command</c>, in milliseconds. The model can
    /// still override it per call with <c>timeout_ms</c>. Values less than or equal to zero use
    /// 120000. Defaults to <c>120000</c>, preserving the previous hard-coded behaviour. The
    /// effective value (and whether the default was used) is reported in
    /// <see cref="ToolCallFacts.TimeoutMs"/> / <see cref="ToolCallFacts.TimeoutIsDefault"/>.
    /// </summary>
    public int BashTimeoutMs { get; set; } = 120000;

    /// <summary>
    /// When <see langword="true"/> (the default), <c>execute_bash_command</c> refuses commands
    /// before launching a shell if they try to assign <c>$HOME</c> / <c>$home</c>,
    /// <c>$env:USERPROFILE</c> or another home-directory variable, or if they combine a destructive
    /// verb with a home-directory reference (<c>$HOME</c>, <c>~</c>, <c>%USERPROFILE%</c>, the
    /// literal profile path, or its parent). The refusal is returned to the model as a tool result so
    /// it can rewrite the command with an explicit path inside <see cref="WorkDirectory"/>.
    /// <para>
    /// This exists because PowerShell's <c>$HOME</c> is a read-only, AllScope automatic variable:
    /// <c>$HOME = 'C:\Temp\scratch'</c> fails with a <em>non-terminating</em> error while <c>$HOME</c>
    /// still resolves to the real user profile, so a following <c>Remove-Item -Recurse -Force
    /// $HOME</c> can delete the entire profile (SSH/PGP keys, credentials, documents). The check is
    /// text-level and best-effort, not a sandbox; the same rules are also injected into the system
    /// prompt and the bash tool description.
    /// </para>
    /// <para>
    /// Set this to <see langword="false"/> only in a disposable sandbox where the model legitimately
    /// manages the machine's home directory. <c>SharpCoder.Cli</c> never disables it, so the guard
    /// still applies with <c>--confirm-tools never</c> / <c>-y</c> or an "allow always" answer.
    /// </para>
    /// </summary>
    public bool BashHomeGuard { get; set; } = true;

    /// <summary>
    /// Optional external command executor for <c>execute_bash_command</c> (for example a Docker or
    /// Podman container sandbox). When set, <see cref="BashTools"/> delegates command execution to
    /// this instance instead of spawning a local host shell, while preserving pre-flight guards,
    /// timeout validation, output capping, and structured metrics. Sub-agents automatically inherit
    /// this executor.
    /// </summary>
    public ICommandExecutor? BashCommandExecutor { get; set; }

    /// <summary>
    /// Optional POSIX working directory path inside a sandbox (for example <c>/workspace</c>) that
    /// corresponds to <see cref="WorkDirectory"/> on the host. When set, <see cref="FileTools"/>
    /// transparently maps paths under this virtual root into <see cref="WorkDirectory"/> while still
    /// enforcing strict containment. Sub-agents automatically inherit this value.
    /// </summary>
    public string? VirtualWorkDirectory { get; set; }

    /// <summary>Registers tools for reading files and searching paths and contents. File paths are checked for containment within <see cref="WorkDirectory"/>, including rejecting symlinks and reparse points whose targets escape the workspace. Defaults to <see langword="true"/>.</summary>
    public bool EnableFileOps { get; set; } = true;
    /// <summary>Registers <c>write_file</c> and <c>edit_file</c> in addition to the read/search tools when <see cref="EnableFileOps"/> is enabled. Defaults to <see langword="true"/>.</summary>
    public bool EnableFileWrites { get; set; } = true;
    /// <summary>Registers tools for listing and loading workspace skills from <c>.github/skills</c>. Defaults to <see langword="true"/>.</summary>
    public bool EnableSkills { get; set; } = true;
    
    // System Prompt settings
    /// <summary>Replaces the built-in system prompt when non-empty; custom instructions and enabled workspace instructions are appended separately.</summary>
    public string? SystemPrompt { get; set; }

    /// <summary>Optional instructions appended under a <c>Custom Instructions</c> heading in the system prompt.</summary>
    public string? CustomInstructions { get; set; }

    /// <summary>When enabled (the default), appends workspace instruction files found under the work directory to the system prompt.</summary>
    public bool AutoLoadWorkspaceInstructions { get; set; } = true;

    // Tools
    /// <summary>Additional model tools registered alongside the enabled built-in tools.</summary>
    public IList<AITool> CustomTools { get; set; } = new List<AITool>();

    // Context management
    /// <summary>Maximum context window size in tokens for the model. Used for compaction decisions.</summary>
    public int MaxContextTokens { get; set; } = 100_000;

    /// <summary>Fraction of MaxContextTokens at which automatic compaction triggers (0.0–1.0).</summary>
    public double CompactionThreshold { get; set; } = 0.8;

    /// <summary>
    /// Minimum number of recent messages to keep verbatim during compaction — a floor, not a target.
    /// The token budget <see cref="CompactionRetainTokens"/> usually keeps more (or fewer large)
    /// messages; this value is only the lower bound. Defaults to 2.
    /// </summary>
    public int CompactionRetainRecent { get; set; } = 2;

    /// <summary>
    /// Token budget for the verbatim tail retained during compaction. The newest messages are kept
    /// until adding one more would exceed this budget (never fewer than <see cref="CompactionRetainRecent"/>
    /// messages are kept). The effective budget is further capped at half the compaction threshold
    /// (<see cref="MaxContextTokens"/> × <see cref="CompactionThreshold"/>), which guarantees a full
    /// context-half of headroom after compaction and prevents retain-and-recompact thrashing when
    /// recent messages are huge (e.g. large tool results). Defaults to 16,000 tokens.
    /// </summary>
    public int CompactionRetainTokens { get; set; } = 16_000;

    /// <summary>
    /// When enabled, compaction can first elide the most expensive content of messages older than
    /// the retained tail — tool-result bodies (replaced by a one-line stub naming the tool and the
    /// number of characters, so the model can re-run the tool to recover the data) and image/PDF
    /// attachments — before falling back to LLM summarization. Elision only short-circuits
    /// summarization when it buys a substantial amount of headroom; otherwise it would discard old
    /// tool data and re-trigger compaction a few turns later without ever producing a summary.
    /// Elision never touches the retained tail, user or assistant text. Defaults to
    /// <see langword="false"/> so a threshold-triggered compaction produces a durable summary.
    /// </summary>
    public bool EnableToolResultElision { get; set; }

    /// <summary>
    /// Optional async hook invoked when compaction removes or elides an image or PDF
    /// <see cref="DataContent"/> attachment (across cache-friendly summary, bounded summary, and
    /// elision-only compaction). The hook receives a detached copy of the attachment after the
    /// <see cref="CompactionCheckpointPhase.Before"/> checkpoint is recorded. Hosts can persist the
    /// bytes out-of-band (for example under a session artifacts folder) and return a safe relative
    /// display path to include deterministically in the replacement stub or summary footer. Returning
    /// <see langword="null"/>, whitespace, or an unsafe path falls back to the default stub.
    /// Exceptions (other than caller cancellation) are caught and logged so compaction never fails a turn.
    /// </summary>
    public Func<DataContent, CancellationToken, ValueTask<string?>>? OnElideAttachmentAsync { get; set; }

    /// <summary>Enable automatic context compaction when approaching token limits.</summary>
    public bool EnableAutoCompaction { get; set; } = true;

    /// <summary>
    /// Optional callback invoked immediately before context compaction begins (before the
    /// summarisation LLM call). Use to show a "compacting…" indicator in the UI.
    /// </summary>
    public Action? OnCompacting { get; set; }

    /// <summary>
    /// Optional callback invoked after context compaction completes.
    /// Receives the number of messages compacted, the message count remaining,
    /// and the estimated token count after compaction.
    /// </summary>
    public Action<CompactionResult>? OnCompacted { get; set; }

    /// <summary>
    /// Optional additive async hook fired by <see cref="ContextCompactor"/> for every compaction
    /// attempt on all paths (threshold, live-list mid-loop, context-overflow recovery, host-triggered
    /// and elision-only compaction). It receives a <see cref="CompactionCheckpointPhase.Before"/>
    /// snapshot with a deep copy of the authoritative, system-prompt-free history plus a detached
    /// <see cref="AgentSession"/>, and a matching <see cref="CompactionCheckpointPhase.After"/>
    /// snapshot carrying the compacted history and a <see cref="CompactionResult"/>. A failed or
    /// cancelled compaction produces an <c>After</c> snapshot with a null result and a bounded
    /// <see cref="CompactionCheckpoint.Error"/>.
    /// <para>
    /// Unlike the synchronous <see cref="OnCompacting"/>/<see cref="OnCompacted"/> UI callbacks,
    /// this hook carries the exact live history — including tool-loop messages not yet written back
    /// to <see cref="AgentSession.MessageHistory"/> — so a host can persist a complete
    /// pre-compaction checkpoint. Exceptions thrown by the hook are caught and logged; they never
    /// fail the agent turn. Handlers must be safe to call from a streaming loop, potentially several
    /// times in one turn.
    /// </para>
    /// </summary>
    public Func<CompactionCheckpoint, CancellationToken, ValueTask>? OnCompactionCheckpointAsync { get; set; }

    /// <summary>Logger used for agent, tool, and compaction diagnostics; defaults to <see cref="NullLogger.Instance"/>.</summary>
    public ILogger Logger { get; set; } = NullLogger.Instance;

    /// <summary>
    /// Clock and monotonic timestamp source used for runtime context (wall-clock timestamps,
    /// turn/tool durations, and sub-agent timeout enforcement/timing). Captured once when each
    /// <see cref="CodingAgent"/> is constructed. Defaults to <see cref="System.TimeProvider.System"/>.
    /// </summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Internal sub-agent execution timeout budget surfaced in the child's runtime context footers.
    /// </summary>
    internal TimeSpan? ExecutionTimeout { get; set; }

    /// <summary>
    /// Internal monotonic timestamp captured when the sub-agent's timeout cancellation source was armed.
    /// </summary>
    internal long? ExecutionTimeoutStartTimestamp { get; set; }

    /// <summary>
    /// Optional callback invoked exactly once for every model call the agent records, as soon as
    /// that call ends — however it ends (a completed response, a failure, or a stream disposed
    /// early; a call that reported no usage arrives with zero tokens). Use it to report usage live.
    /// <para>
    /// Events arrive from every source SharpCoder produces: agent-loop rounds
    /// (<see cref="UsageSource.Agent"/>) and context-compaction summary calls
    /// (<see cref="UsageSource.Compaction"/>) — including compaction a host triggers directly
    /// through <see cref="ContextCompactor.ForceCompactAsync(AgentSession, AgentOptions, CancellationToken)"/>, <see cref="ContextCompactor.CompactOldestPercentAsync(AgentSession, AgentOptions, int, CancellationToken)"/>
    /// or <see cref="ContextCompactor.CompactIfNeededAsync(AgentSession, AgentOptions, CancellationToken)"/>,
    /// and every chunk of chunked summarisation — plus every model call a sub-agent makes, which is
    /// forwarded live by <see cref="SubAgentManager"/> as <see cref="UsageSource.SubAgent"/>, or as
    /// <see cref="UsageSource.SubAgentCompaction"/> for a compaction call inside a sub-agent, with
    /// the sub-agent's id in <see cref="UsageEvent.SubAgentId"/>. Sub-agent events are recorded into
    /// the session and reported here whenever they arrive, including after the parent execution
    /// returned.
    /// </para>
    /// <para>
    /// <strong>Handlers must be thread-safe.</strong> Sub-agents run on background threads, so this
    /// callback can be invoked concurrently from several threads at once — from this agent's own
    /// execution and from every running sub-agent that has calls ending at the same moment — and an
    /// invocation can arrive after the enclosing <c>ExecuteAsync</c> call has already returned.
    /// Guard handler state accordingly.
    /// </para>
    /// <para>
    /// The callback is invoked outside any internal lock, and an exception it throws is caught and
    /// logged: it can never fail or otherwise alter the run.
    /// </para>
    /// </summary>
    public Action<UsageEvent>? OnUsage { get; set; }

    /// <summary>
    /// Optional async authorization callback invoked immediately before every locally invokable tool
    /// SharpCoder registers for the model — custom tools, <c>execute_bash_command</c>,
    /// <c>read_file</c>/<c>glob</c>/<c>grep</c>, <c>write_file</c>/<c>edit_file</c>,
    /// <c>load_skill</c>/<c>list_skills</c>, and the sub-agent tools (<c>start_sub_agent</c>,
    /// <c>await_sub_agents</c>, <c>get_sub_agent_status</c>, <c>list_sub_agent_models</c>).
    /// Return <see cref="ToolAuthorizationDecision.Allow"/> to let the call run, or
    /// <see cref="ToolAuthorizationDecision.Deny(string)"/> to refuse it before it produces any side
    /// effect.
    /// <para>
    /// <b>The captured pair is fixed for the agent's lifetime.</b> The delegate and
    /// <see cref="ToolAuthorizationCorrelationId"/> are captured when each
    /// <see cref="CodingAgent"/> is constructed. Later changes to this property — setting it,
    /// clearing it, or replacing it — and later changes to
    /// <see cref="ToolAuthorizationCorrelationId"/> affect only agents constructed afterwards; an
    /// existing agent (and every execution it runs) keeps the pair it captured.
    /// </para>
    /// <para>
    /// <b>Denials and faults.</b> A denial is never executed: the model receives a refusal message
    /// containing the <see cref="ToolAuthorizationDecision.Reason"/> you supplied — that reason is
    /// host-approved, <b>model-visible</b> text, so never put secrets, stack traces, or internal
    /// host state in it; when it is <c>null</c>/blank the model receives a fixed, host-neutral
    /// refusal. A callback that throws (or that returns <c>null</c>) fails <b>closed</b>: the tool
    /// does not run and the model receives a fixed refusal that never contains the exception's type,
    /// message, or stack trace — on both the manual streaming tool loop and the
    /// <c>FunctionInvokingChatClient</c> path (which is configured with
    /// <c>IncludeDetailedErrors = true</c>). Genuine invocation cancellation (an
    /// <see cref="OperationCanceledException"/> when the caller's token is cancelled) propagates
    /// as cancellation; a callback-local <see cref="OperationCanceledException"/> thrown while the
    /// caller's token is still live fails closed with the same fixed refusal so no private
    /// cancellation message is disclosed to the model. The caller's
    /// <see cref="System.Threading.CancellationToken"/> is passed to the callback and, on allow, to
    /// the tool unchanged.
    /// </para>
    /// <para>
    /// <b>Scope of the guarantee.</b> Only the tools SharpCoder itself registers in the model's
    /// <c>ChatOptions</c> pass through this boundary. These are <b>trusted host entry points</b>
    /// that this callback never sees, and that a host must authorize itself if it exposes them:
    /// <c>FileTools</c>/<c>BashTools</c>/<c>SkillTools</c> instances used directly, the original
    /// unwrapped custom tool instances a host keeps its own reference to, and the public
    /// <see cref="SubAgents.SubAgentManager.StartAsync(SubAgents.SubAgentRequest, System.Threading.CancellationToken)"/>.
    /// </para>
    /// <para>
    /// <b>Handlers must be thread-safe.</b> This callback can be invoked concurrently: a parent
    /// agent's tools and the tools of background sub-agents it started can call it at the same
    /// moment, from different threads. It is invoked outside any internal lock.
    /// </para>
    /// <para>
    /// When this property is <c>null</c> (the default) every tool is registered exactly as before —
    /// same names, schemas, descriptions and behavior, with no wrapper in the chain. When it is set,
    /// every custom tool in <see cref="CustomTools"/> must be an <see cref="AIFunction"/>: a
    /// non-invokable custom tool (for example an <see cref="AIFunctionDeclaration"/>, or a
    /// provider-executed tool) cannot be guarded locally, so building the model request fails closed
    /// by throwing <see cref="InvalidOperationException"/>.
    /// </para>
    /// </summary>
    public Func<ToolAuthorizationContext, CancellationToken, Task<ToolAuthorizationDecision>>? AuthorizeTool { get; set; }

    /// <summary>
    /// Optional immutable host correlation — typically a user, tenant, or conversation id — passed to
    /// <see cref="AuthorizeTool"/> on every guarded tool call through
    /// <see cref="ToolAuthorizationContext.CorrelationId"/>, so a host can authorize per user or per
    /// context rather than per tool name alone.
    /// <para>
    /// The value is captured when each <see cref="CodingAgent"/> is constructed (a
    /// <see cref="string"/> is immutable, so the captured reference cannot change afterwards), and it
    /// stays fixed for that agent's lifetime and all of its executions. Because
    /// <see cref="string"/> cannot be mutated in place, replacing this property after construction
    /// affects only agents constructed afterwards — an existing agent keeps the value it captured.
    /// </para>
    /// <para>
    /// The correlation is host metadata only: SharpCoder stores it but never interprets, parses, or
    /// logs it beyond a diagnostic message written when a call is refused.
    /// </para>
    /// </summary>
    public string? ToolAuthorizationCorrelationId { get; set; }

    /// <summary>
    /// Internal sub-agent identity stamped into <see cref="ToolAuthorizationContext.SubAgentId"/>
    /// for child tool calls. The parent agent leaves this null; <c>SubAgentManager</c> sets it on
    /// each child's options. It is deliberately separate from
    /// <see cref="ToolAuthorizationCorrelationId"/>, which is preserved for the whole agent family.
    /// </summary>
    internal string? ToolAuthorizationSubAgentId { get; set; }

    /// <summary>
    /// Optional reasoning effort level for models that support extended thinking.
    /// When set, the model will adjust its reasoning depth accordingly.
    /// When <c>null</c>, no reasoning configuration is sent (provider default).
    /// </summary>
    public ReasoningEffort? ReasoningEffort { get; set; }

    /// <summary>
    /// When <c>true</c>, tool calls are surfaced as markdown-formatted
    /// <see cref="StreamingUpdateKind.TextDelta"/> events during streaming,
    /// inserted at the correct position between LLM text chunks.
    /// <para>
    /// Each tool call appears as an inline-code line with the tool name and
    /// truncated arguments, followed by a blockquote with a one-line result summary.
    /// </para>
    /// Defaults to <c>false</c> (tool calls are invisible in the stream, handled by
    /// <c>FunctionInvokingChatClient</c> as a black box).
    /// </summary>
    public bool ShowToolCallsInStream { get; set; }

    /// <summary>
    /// When <c>true</c>, the manual streaming tool loop (<see cref="ShowToolCallsInStream"/>)
    /// additionally emits structured <see cref="StreamingUpdateKind.ToolCallStarted"/>,
    /// <see cref="StreamingUpdateKind.ToolCallCompleted"/> and
    /// <see cref="StreamingUpdateKind.RoundProgress"/> updates carrying full tool arguments,
    /// untruncated results, error state and elapsed time. The markdown-formatted text narration
    /// from <see cref="ShowToolCallsInStream"/> is still emitted unchanged, so existing hosts that
    /// only consume <see cref="StreamingUpdateKind.TextDelta"/> see exactly the same bytes.
    /// <para>
    /// Has no effect when <see cref="ShowToolCallsInStream"/> is <c>false</c>: on that path
    /// <c>FunctionInvokingChatClient</c> owns the tool loop and SharpCoder cannot observe individual
    /// invocations. Defaults to <c>false</c>.
    /// </para>
    /// </summary>
    public bool EmitStructuredToolUpdates { get; set; }

    /// <summary>
    /// Internal compatibility switch for host-managed sub-agents: rethrow
    /// <see cref="NotImplementedException"/>/<see cref="NotSupportedException"/> from a streaming
    /// model call instead of converting it into an <c>Error</c> result. The sub-agent runtime uses
    /// this to detect legacy clients that only implement non-streaming chat and retry them through
    /// the non-streaming path. Never exposed in the CLI; default false.
    /// </summary>
    internal bool RethrowStreamingNotImplemented { get; set; }

    /// <summary>
    /// Host hint: an explicit retain-token budget was configured, so compaction must use the
    /// bounded summary/tail strategy even when the compactor shares the agent's client.
    /// Cache-replay compaction cannot honor a token-budgeted tail. Defaults to false.
    /// </summary>
    /// <remarks>
    /// The library itself does not set this automatically because <see cref="CompactionRetainTokens"/>
    /// always has a default value. Hosts that expose a per-model/per-run retain override set it only
    /// when the user actually configured one. Sub-agents also set it for their child options when
    /// the selected model profile supplies <c>SubAgentModelInfo.CompactionRetainTokens</c>.
    /// </remarks>
    public bool ForceBoundedCompaction { get; set; }

    /// <summary>
    /// Optional <see cref="IChatClient"/> to use for context compaction summaries.
    /// <para>
    /// When <c>null</c> (the default), compaction uses the main agent client and reuses the
    /// provider's prompt cache: automatic compaction replays the whole session verbatim as the
    /// cached prefix, appends only a summary instruction, and stores the model's reply as the new
    /// history (an assistant summary followed by the original first user request). No flattened
    /// summary prompt, retained tail, chunking or tool-result elision is used, and the conversation
    /// plus the summary must fit in <see cref="MaxContextTokens"/> — normally the case because
    /// auto-compaction triggers at <see cref="CompactionThreshold"/>. This is cheaper and faster on
    /// providers with automatic prompt caching.
    /// </para>
    /// <para>
    /// Set this to a dedicated model to get the bounded, flattened summarization path instead
    /// (a dedicated model has no cached prefix to reuse). That path retains recent messages and
    /// supports chunking via <see cref="CompactionMaxTokens"/>.
    /// </para>
    /// <para>
    /// Regardless of this setting, explicit <c>ForceCompactAsync</c> calls and context-overflow
    /// recovery use the bounded path: an overflow proves the full context does not fit, so
    /// replaying it verbatim cannot help.
    /// </para>
    /// </summary>
    public IChatClient? CompactionClient { get; set; }

    /// <summary>
    /// Maximum context window size in tokens for the compaction model.
    /// When null (default), falls back to <see cref="MaxContextTokens"/>.
    /// Set this to the compaction model's actual context window to enable
    /// chunked compaction — if old messages exceed this budget, they are
    /// summarized in chunks that each fit within this limit.
    /// </summary>
    public int? CompactionMaxTokens { get; set; }

    /// <summary>
    /// Optional sub-agent configuration. When set, the agent gains start_sub_agent,
    /// await_sub_agents, get_sub_agent_status, and list_sub_agent_models tools that
    /// spawn background sub-sessions and return only their summaries.
    /// Sub-agents can never receive capabilities that are disabled on this parent
    /// options instance (bash, file ops, file writes, skills) — LLM-supplied
    /// overrides are clamped by the parent's enabled capabilities, snapshotted at
    /// manager creation.
    /// The configuration is defensively snapshotted the first time a sub-agent
    /// manager is created; later mutations of this property or the SubAgentOptions
    /// object have no effect on an already-established manager.
    /// Mutating this property concurrently with running executions is not supported
    /// (safe windows: before the first execution, or between executions).
    /// Hosts shut down sub-agents exclusively through <see cref="CodingAgent.DisposeAsync"/>;
    /// never dispose the manager obtained from <see cref="CodingAgent.ActiveSubAgentManager"/> directly.
    /// </summary>
    public SubAgentOptions? SubAgents { get; set; }
}
