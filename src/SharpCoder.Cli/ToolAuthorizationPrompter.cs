using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharpCoder;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>The human's answer to one tool confirmation prompt.</summary>
internal enum ToolConfirmationAnswer
{
    /// <summary>Deny this one call.</summary>
    No,

    /// <summary>Allow this one call.</summary>
    Yes,

    /// <summary>Allow this call and all later guarded calls in this process.</summary>
    Always,

    /// <summary>Deny this call and all later guarded calls in this process (fail closed).</summary>
    Never,
}

/// <summary>Abstraction over the interactive prompt so authorization policy is unit-testable.</summary>
/// <remarks>
/// The library calls <c>AgentOptions.AuthorizeTool</c> asynchronously. Keeping this port async
/// all the way through means a pending human answer occupies no thread: a fake prompt can simply
/// await a <see cref="TaskCompletionSource"/> and production can await the real key read.
/// </remarks>
internal interface IToolConfirmationPrompter
{
    /// <summary>
    /// Asks one question. Implementations may complete immediately or await a human's answer;
    /// they must never synchronously block a thread.
    /// </summary>
    Task<ToolConfirmationAnswer> AskAsync(ToolAuthorizationContext context, CancellationToken ct);

}

/// <summary>
/// Implements <c>AgentOptions.AuthorizeTool</c> for the CLI. Only the side-effecting tools are
/// prompted; read/search tools are allowed immediately. Web tools are guarded because they disclose
/// a model-chosen query or URL to an external backend and return untrusted remote content.
/// Decisions are returned to SharpCoder's fail-closed authorization boundary, so a denial produces
/// a model-visible refusal without the tool running.
/// </summary>
/// <remarks>
/// The callback can be invoked concurrently (parent agent plus sub-agent tools), so a
/// <see cref="SemaphoreSlim"/> serializes each prompt together with the state transition it
/// causes. No monitor lock is ever held across an await.
/// </remarks>
internal sealed class ToolAuthorizationPolicy
{
    /// <summary>
    /// Tools whose calls can change the workspace or disclose data to / fetch content from an
    /// external backend, and therefore need consent. Session-artifact writes and deletes also
    /// change durable state; local reads, listing, history search and skills are never guarded.
    /// </summary>
    internal static readonly HashSet<string> SensitiveTools = new(StringComparer.Ordinal)
    {
        "write_file",
        "edit_file",
        "write_session_artifact",
        "edit_session_artifact",
        "delete_session_artifact",
        "execute_bash_command",
        "web_search",
        "web_fetch",
        "git_commit",
        "git_push",
        "git_fetch",
        "git_pull",
        "ssh_exec",
        "ssh_write_file",
        "ssh_edit_file",
        "ssh_upload",
        "ssh_download",
    };

    /// <summary>
    /// High-trust host tools that ALWAYS require interactive one-time confirmation (<c>y</c>/<c>n</c>)
    /// on every invocation — even when <c>--confirm-tools never</c> / <c>-y</c> is set or after an
    /// earlier <c>always</c> answer for other tools. Non-interactive runs fail closed.
    /// </summary>
    internal static readonly HashSet<string> AlwaysPromptTools = new(StringComparer.Ordinal)
    {
        "git_commit",
        "git_push",
        "git_fetch",
        "git_pull",
    };

    private readonly IToolConfirmationPrompter _prompter;
    private readonly ToolConfirmationMode _mode;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _allowAll;
    private volatile bool _denyAll;

    /// <summary>True once the user has chosen <c>[s]top-all</c> in this session.</summary>
    internal bool IsDenyAll => _denyAll;

    /// <summary>Configured CLI confirmation mode.</summary>
    internal ToolConfirmationMode Mode => _mode;

    /// <summary>Creates a policy.</summary>
    /// <param name="prompter">The injected prompt UI.</param>
    /// <param name="mode">Confirmation mode.</param>
    public ToolAuthorizationPolicy(IToolConfirmationPrompter prompter, ToolConfirmationMode mode)
    {
        _prompter = prompter;
        _mode = mode;
    }

    /// <summary>Marks <c>[s]top-all</c> under the shared policy gate.</summary>
    internal void SetDenyAllUnderLock() => _denyAll = true;

    /// <summary>
    /// Executes an SSH authorization evaluation serialized behind the exact same <see cref="_gate"/>
    /// used by local and host-Git confirmations so stop-all transitions are globally atomic.
    /// </summary>
    internal async Task<T> ExecuteUnderGateAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            return await action().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The delegate to assign to <c>AgentOptions.AuthorizeTool</c>.</summary>
    public Task<ToolAuthorizationDecision> AuthorizeAsync(ToolAuthorizationContext context, CancellationToken ct) =>
        AuthorizeAsync(context.ToolName, context, ct);

    /// <summary>
    /// Decision core. Split out so CLI tests can exercise the policy without needing to
    /// construct SharpCoder's internally-created <see cref="ToolAuthorizationContext"/>.
    /// </summary>
    /// <param name="toolName">Model-visible tool name.</param>
    /// <param name="promptContext">Context handed to the prompter, or null for non-interactive tests.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<ToolAuthorizationDecision> AuthorizeAsync(
        string toolName,
        ToolAuthorizationContext? promptContext,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var alwaysPrompt = AlwaysPromptTools.Contains(toolName);

        // Local reads never need consent — prompting for every read_file/glob/grep would make the
        // REPL unusable. Only workspace changes, shell execution and network-facing web tools are
        // guarded. Always-prompt host Git tools never bypass confirmation via mode=Never.
        if (!alwaysPrompt && !SensitiveTools.Contains(toolName))
            return ToolAuthorizationDecision.Allow;

        // Serialize both the prompt and the state transition: two concurrent "always" answers
        // would otherwise each draw a prompt. Check _denyAll FIRST so [s]top-all takes precedence
        // over both mode=Never and any earlier [a]lways blanket grant.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_denyAll)
                return ToolAuthorizationDecision.Deny(NoFurtherCallsReason);
            if (!alwaysPrompt && _mode == ToolConfirmationMode.Never)
                return ToolAuthorizationDecision.Allow;
            if (!alwaysPrompt && _allowAll)
                return ToolAuthorizationDecision.Allow;

            var answer = promptContext is null
                ? ToolConfirmationAnswer.No // fail closed when there is nothing to show/ask
                : await _prompter.AskAsync(promptContext, ct).ConfigureAwait(false);
            return Apply(answer, alwaysPrompt);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Resolves an answer directly, exercising the same state machine as
    /// <see cref="AuthorizeAsync(ToolAuthorizationContext, CancellationToken)"/> without requiring a
    /// <see cref="ToolAuthorizationContext"/> (whose constructor is internal to SharpCoder).
    /// It never waits on a prompt; the gate itself is awaited rather than blocking a thread.
    /// </summary>
    internal async Task<ToolAuthorizationDecision> AuthorizeWithAnswerAsync(
        string toolName,
        ToolConfirmationAnswer answer,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var alwaysPrompt = AlwaysPromptTools.Contains(toolName);
        if (!alwaysPrompt && !SensitiveTools.Contains(toolName)) return ToolAuthorizationDecision.Allow;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_denyAll) return ToolAuthorizationDecision.Deny(NoFurtherCallsReason);
            if (!alwaysPrompt && _mode == ToolConfirmationMode.Never) return ToolAuthorizationDecision.Allow;
            if (!alwaysPrompt && _allowAll) return ToolAuthorizationDecision.Allow;
            return Apply(answer, alwaysPrompt);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal const string NoFurtherCallsReason = "The user declined all further tool calls in this session.";

    private ToolAuthorizationDecision Apply(ToolConfirmationAnswer answer, bool alwaysPrompt)
    {
        switch (answer)
        {
            case ToolConfirmationAnswer.Yes:
                return ToolAuthorizationDecision.Allow;
            case ToolConfirmationAnswer.Always:
                // Always-prompt tools (host Git operations) can never grant blanket session approval;
                // treat an Always answer as a single-call Yes without toggling _allowAll.
                if (!alwaysPrompt)
                    _allowAll = true;
                return ToolAuthorizationDecision.Allow;
            case ToolConfirmationAnswer.Never:
                _denyAll = true;
                return ToolAuthorizationDecision.Deny(NoFurtherCallsReason);
            case ToolConfirmationAnswer.No:
            default:
                return ToolAuthorizationDecision.Deny("The user declined this tool call. Ask what to do instead.");
        }
    }
}

/// <summary>Spectre.Console-based prompt implementation used by the real CLI.</summary>
internal sealed class SpectreToolConfirmationPrompter : IToolConfirmationPrompter
{
    private readonly IAnsiConsole _console;
    private readonly Func<CancellationToken, ValueTask<char?>> _readKey;
    private readonly Action? _pauseStatus;
    private readonly Action? _resumeStatus;
    private readonly Func<ToolAuthorizationContext, CancellationToken, Task<IReadOnlyList<(string Label, IReadOnlyList<string> Lines)>>>? _extraPreviewProvider;
    private readonly Func<InputOwnershipGate?>? _inputOwnership;

    public SpectreToolConfirmationPrompter(
        IAnsiConsole console,
        Action? pauseStatus = null,
        Action? resumeStatus = null,
        Func<ToolAuthorizationContext, CancellationToken, Task<IReadOnlyList<(string Label, IReadOnlyList<string> Lines)>>>? extraPreviewProvider = null,
        Func<InputOwnershipGate?>? inputOwnership = null)
        : this(console, ct => ReadKeyAsync(console, ct), pauseStatus, resumeStatus, extraPreviewProvider, inputOwnership)
    {
    }

    /// <summary>Composition seam: supplies an asynchronous key reader, status callbacks, and optional extra preview provider.</summary>
    internal SpectreToolConfirmationPrompter(
        IAnsiConsole console,
        Func<CancellationToken, ValueTask<char?>> readKey,
        Action? pauseStatus = null,
        Action? resumeStatus = null,
        Func<ToolAuthorizationContext, CancellationToken, Task<IReadOnlyList<(string Label, IReadOnlyList<string> Lines)>>>? extraPreviewProvider = null,
        InputOwnershipGate? inputOwnership = null)
        : this(console, readKey, pauseStatus, resumeStatus, extraPreviewProvider,
            inputOwnership is null ? null : () => inputOwnership)
    {
    }

    /// <summary>
    /// Composition seam that resolves the terminal-input gate lazily, because the factory's
    /// <see cref="AgentFactory.InputOwnership"/> is assigned after the factory is constructed.
    /// </summary>
    internal SpectreToolConfirmationPrompter(
        IAnsiConsole console,
        Func<CancellationToken, ValueTask<char?>> readKey,
        Action? pauseStatus,
        Action? resumeStatus,
        Func<ToolAuthorizationContext, CancellationToken, Task<IReadOnlyList<(string Label, IReadOnlyList<string> Lines)>>>? extraPreviewProvider,
        Func<InputOwnershipGate?>? inputOwnership)
    {
        _console = console;
        _readKey = readKey;
        _pauseStatus = pauseStatus;
        _resumeStatus = resumeStatus;
        _extraPreviewProvider = extraPreviewProvider;
        _inputOwnership = inputOwnership;
    }

    public async Task<ToolConfirmationAnswer> AskAsync(ToolAuthorizationContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // A sub-agent runs on a background thread and must never steal a key from the REPL,
        // model picker or question prompt. If a foreground reader owns input, fail closed without
        // drawing a panel or touching the key stream.
        var ownership = _inputOwnership?.Invoke();
        var isSubAgent = !string.IsNullOrWhiteSpace(context.SubAgentId);
        IDisposable? inputLease;
        if (isSubAgent)
        {
            inputLease = ownership?.TryEnterBackground();
            if (ownership is not null && inputLease is null)
                return ToolConfirmationAnswer.No;
        }
        else
        {
            inputLease = ownership?.EnterForeground(ct);
        }

        // Clear the transient in-flight tool line before drawing the confirmation prompt.
        // The streaming heartbeat stays paused until the prompt has been answered. The pause is
        // always released, including on cancellation or a failing key reader.
        try
        {
            _pauseStatus?.Invoke();
            try
            {
                return await AskCoreAsync(context, ct).ConfigureAwait(false);
            }
            finally
            {
                _resumeStatus?.Invoke();
            }
        }
        finally
        {
            inputLease?.Dispose();
        }
    }

    private async Task<ToolConfirmationAnswer> AskCoreAsync(ToolAuthorizationContext context, CancellationToken ct)
    {
        var extraSections = _extraPreviewProvider is null
            ? Array.Empty<(string Label, IReadOnlyList<string> Lines)>()
            : await SafeGetExtraPreviewAsync(context, ct).ConfigureAwait(false);

        SpectreWidgets.WriteBlankLine(_console);
        var friendly = ToolDisplayLabels.Plain(context.ToolName);
        var subAgentBadge = string.IsNullOrWhiteSpace(context.SubAgentId)
            ? string.Empty
            : $"[yellow][[{Markup.Escape(context.SubAgentId)}]][/]  ";
        var panel = new Panel(new Rows(Describe(context, extraSections).Select(line => new Markup(line))))
        {
            Header = new PanelHeader(
                $" \uD83D\uDD27 {subAgentBadge}[cyan]{Markup.Escape(friendly)}[/]  " +
                $"[dim]tool authorization: {Markup.Escape(context.ToolName)}[/] ",
                Justify.Left),
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Cyan1),
            Padding = new Padding(1, 0),
            Expand = true,
        };
        SpectreWidgets.WriteWidget(_console, panel);
        SpectreWidgets.WriteBlankLine(_console);

        // Read a single key so no Enter is needed. EOF / non-interactive input fails closed.
        // Always-prompt tools (host Git operations) omit [a]lways so each call is explicitly confirmed.
        var alwaysPrompt = ToolAuthorizationPolicy.AlwaysPromptTools.Contains(context.ToolName);
        var promptLine = alwaysPrompt
            ? "[bold]Allow host Git action?[/] [dim][[y]]es once  [[n]]o  [[s]]top-all  (default: no)[/] "
            : "[bold]Allow?[/] [dim][[y]]es  [[n]]o  [[a]]lways  [[s]]top-all  (default: no)[/] ";
        SpectreWidgets.WriteMarkup(_console, promptLine);
        var key = await _readKey(ct).ConfigureAwait(false);
        var answer = key switch
        {
            'y' or 'Y' => ToolConfirmationAnswer.Yes,
            'a' or 'A' when !alwaysPrompt => ToolConfirmationAnswer.Always,
            's' or 'S' => ToolConfirmationAnswer.Never,
            _ => ToolConfirmationAnswer.No,
        };
        SpectreWidgets.WriteMarkupLine(_console, answer switch
        {
            ToolConfirmationAnswer.Yes => "[green]allowed[/]",
            ToolConfirmationAnswer.Always => "[green]allowed (always for this session)[/]",
            ToolConfirmationAnswer.Never => "[red]denied (all further calls)[/]",
            _ => "[red]denied[/]",
        });
        SpectreWidgets.WriteBlankLine(_console);
        return answer;
    }

    private async Task<IReadOnlyList<(string Label, IReadOnlyList<string> Lines)>> SafeGetExtraPreviewAsync(
        ToolAuthorizationContext context,
        CancellationToken ct)
    {
        try
        {
            return await _extraPreviewProvider!(context, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// Returns already-escaped markup lines describing the tool arguments. Bash commands get simple
    /// shell syntax highlighting; other values stay escaped and verbatim so brackets and Spectre
    /// markup in file contents remain visible. The surrounding <see cref="Panel"/> already frames
    /// the block, so no markdown-style code fences are emitted: Spectre renders <c>Markup</c>
    /// widgets, not markdown, and a literal <c>```</c> line would be printed as visible text.
    /// </summary>
    private static IReadOnlyList<string> Describe(
        ToolAuthorizationContext context,
        IReadOnlyList<(string Label, IReadOnlyList<string> Lines)> extraSections)
    {
        var lines = new List<string>();
        var isBash = context.ToolName == "execute_bash_command";
        foreach (var (name, value) in context.Arguments)
        {
            var text = ToolDisplayFormatters.FormatValue(value);
            if (text.Length > 600) text = text[..599] + "…";
            var contentLines = text.Replace("\r\n", "\n").Split('\n');
            lines.Add($"  [dim]{Markup.Escape(name)}:[/]");
            foreach (var line in contentLines.Take(20))
                lines.Add(isBash && name == "command"
                    ? "  " + ShellSyntaxHighlighter.Highlight(line)
                    : "  " + Markup.Escape(line));
            if (contentLines.Length > 20)
                lines.Add("  [dim]…[/]");
        }
        if (context.Arguments.Count == 0 && extraSections.Count == 0)
            lines.Add("  [dim](no arguments)[/]");

        foreach (var (label, sectionLines) in extraSections)
        {
            if (sectionLines.Count == 0)
                continue;
            lines.Add($"  [dim]{Markup.Escape(label)}:[/]");
            foreach (var sectionLine in sectionLines.Take(20))
            {
                var clipped = sectionLine.Length > 200 ? sectionLine[..199] + "…" : sectionLine;
                lines.Add("  " + Markup.Escape(clipped));
            }
        }
        return lines;
    }

    /// <summary>
    /// Production adapter around Spectre.Console's asynchronous
    /// <see cref="IAnsiConsoleInput.ReadKeyAsync"/> port. Only this composition-level method
    /// performs the real read; an injected reader may await instead.
    /// </summary>
    private static async ValueTask<char?> ReadKeyAsync(IAnsiConsole console, CancellationToken ct)
    {
        try
        {
            if (Console.IsInputRedirected)
                return null; // fail closed: no human to answer
            ct.ThrowIfCancellationRequested();
            var key = await console.Input.ReadKeyAsync(intercept: true, ct).ConfigureAwait(false);
            return key?.KeyChar;
        }
        catch (Exception ex) when (ex is InvalidOperationException or
                                   NotSupportedException or OperationCanceledException)
        {
            return null;
        }
    }
}
