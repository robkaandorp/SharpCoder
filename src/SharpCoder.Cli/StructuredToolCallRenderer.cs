using SharpCoder;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Renders structured tool-call updates. Two modes:
/// <list type="bullet">
/// <item><b>Compact</b> (default): one line per call (two for bash), driven entirely by
/// <see cref="ToolCallFacts"/> — never by parsing <see cref="ToolCallUpdate.Result"/> text.</item>
/// <item><b>Verbose</b>: a Spectre panel per call with arguments, the full result and status.</item>
/// </list>
/// Raw mode (redirected output) writes nothing, so stdout stays plain model text.
/// </summary>
internal sealed class StructuredToolCallRenderer
{
    private readonly IAnsiConsole _console;
    private readonly TurnStatusIndicator? _status;
    private readonly ToolDisplayMode _mode;
    private readonly bool _raw;
    private readonly int _width;
    private readonly int _defaultBashTimeoutMs;

    /// <summary>Number of completed tool calls rendered this turn.</summary>
    public int CompletedCount { get; private set; }

    public StructuredToolCallRenderer(IAnsiConsole console, ToolDisplayMode mode, bool raw,
        TurnStatusIndicator? status = null, int? defaultBashTimeoutMs = null)
    {
        _console = console;
        _status = status;
        _mode = mode;
        _raw = raw;
        _width = Math.Max(40, console.Profile.Width);
        _defaultBashTimeoutMs = defaultBashTimeoutMs ?? new SharpCoder.AgentOptions().BashTimeoutMs;
    }

    /// <summary>
    /// Shows the current tool call immediately in every display mode. Compact Bash calls use a
    /// transient two-line preview of their final result; other compact calls use a styled
    /// one-line preview shaped like their finished result. Verbose output keeps its in-flight
    /// panel shell.
    /// </summary>
    public void Started(ToolCallUpdate detail)
    {
        // Raw/redirected stdout is reserved for model text. Even verbose in-flight panels go
        // elsewhere (or are suppressed when no status channel is supplied).
        if (_raw)
        {
            _status?.BeginToolCall(detail.Name);
            return;
        }

        if (_mode == ToolDisplayMode.Verbose)
        {
            SpectreWidgets.WriteMarkupLine(_console, $"[dim]⏳ {Markup.Escape(TerminalSanitizer.SanitizeSingleLine(detail.Name, 80))} — running…[/]");
            return;
        }

        var subject = detail.Name switch
        {
            "read_file" or "write_file" or "edit_file" => ToolDisplayFormatters.Argument(detail.Arguments, "filePath"),
            "read_session_artifact" or "write_session_artifact" or "edit_session_artifact" or "delete_session_artifact" =>
                ToolDisplayFormatters.Argument(detail.Arguments, "path"),
            AttachmentTools.InspectAttachmentToolName =>
                ToolDisplayFormatters.Argument(detail.Arguments, "path"),
            "search_session_history" => ToolDisplayFormatters.Argument(detail.Arguments, "query"),
            "glob" or "grep" => ToolDisplayFormatters.Argument(detail.Arguments, "pattern"),
            "load_skill" => ToolDisplayFormatters.Argument(detail.Arguments, "name"),
            "execute_bash_command" => ToolDisplayFormatters.Argument(detail.Arguments, "command"),
            "web_search" => ToolDisplayFormatters.Argument(detail.Arguments, "query"),
            "web_fetch" => ToolDisplayFormatters.Argument(detail.Arguments, "url"),
            "ask_user" => QuestionSubjectFromArgs(detail.Arguments),
            "ssh_exec" => TerminalSanitizer.SanitizeSingleLine(ToolDisplayFormatters.Argument(detail.Arguments, "command"), 120),
            "ssh_read_file" or "ssh_list_dir" or "ssh_write_file" or "ssh_edit_file" =>
                TerminalSanitizer.SanitizeSingleLine(ToolDisplayFormatters.Argument(detail.Arguments, "path"), 120),
            "ssh_upload" or "ssh_download" => SshTools.ExtractSubjectFromArgs(detail.Name, detail.Arguments),
            _ when SubAgentToolDisplay.IsSubAgentTool(detail.Name) =>
                SubAgentToolDisplay.StartSubject(detail.Name, detail.Arguments).Clip(_width).Plain,
            _ => null,
        };
        // Keep the status label as plain text: TurnStatusIndicator writes transient frames raw
        // (and ConsoleUi escapes recorded notices), so Spectre markup here would be shown verbatim.
        // Compact finished lines escape dynamic subjects separately through CompactSubject.
        var sanitizedSubject = string.IsNullOrWhiteSpace(subject)
            ? null
            : TerminalSanitizer.SanitizeSingleLine(subject, 120);
        var label = string.IsNullOrWhiteSpace(sanitizedSubject)
            ? detail.Name
            : $"{detail.Name}: {sanitizedSubject}";
        if (detail.Name == "execute_bash_command")
        {
            var command = ToolDisplayFormatters.Argument(detail.Arguments, "command") ?? string.Empty;
            var explicitTimeout = ParseTimeoutMs(ToolDisplayFormatters.Argument(detail.Arguments, "timeout_ms"));
            var bash = new BashToolStart(
                command,
                explicitTimeout ?? _defaultBashTimeoutMs,
                explicitTimeout is null);
            _status?.BeginToolCall(label, bash);
        }
        else
        {
            _status?.BeginToolCall(label, CompactStart(detail));
        }
    }

    public void Finished(ToolCallUpdate detail)
    {
        CompletedCount++;
        _status?.EndToolCall();
        if (_raw)
            return;

        if (_mode == ToolDisplayMode.Verbose)
        {
            RenderPanel(detail);
            return;
        }

        RenderCompact(detail);
    }

    /// <summary>Round progress is suppressed in compact mode.</summary>
    public void Progress(RoundProgressUpdate progress)
    {
        if (_raw || _mode == ToolDisplayMode.Compact)
            return;
        SpectreWidgets.WriteMarkupLine(_console, $"[dim]  … round {progress.Round + 1}, {progress.ToolCallsSoFar}/{progress.MaxSteps} steps[/]");
    }

    // ---------------------------------------------------------------- compact

    private void RenderCompact(ToolCallUpdate detail)
    {
        // A hard guard refusal (or cancelled question) is not an exception, but it is not a
        // successful call either: show the failure glyph so a human reads it accurately.
        UserQuestionRenderFacts? questionFacts = null;
        if (detail.Name == UserQuestionTools.AskUserToolName)
            UserQuestionRenderFactsStore.TryGet(detail, out questionFacts);

        AttachmentRenderFacts? attachmentFacts = null;
        if (detail.Name == AttachmentTools.InspectAttachmentToolName)
            AttachmentRenderFactsStore.TryGet(detail, out attachmentFacts);

        // Sub-agent tools report failures inside their JSON payload rather than via IsError.
        // Parse once here so the glyph reflects the true outcome.
        SubAgentToolDisplayResult? subAgentResult = null;
        if (SubAgentToolDisplay.IsSubAgentTool(detail.Name))
        {
            var parsed = SubAgentToolDisplay.Result(detail.Name, detail.Arguments, detail.Result);
            subAgentResult = new SubAgentToolDisplayResult(parsed.Subject, parsed.Metrics, parsed.Failed);
        }

        SshRenderFacts? sshFacts = null;
        var isSsh = SshTools.IsSshToolName(detail.Name);
        if (isSsh)
            SshRenderFactsStore.TryGet(detail, out sshFacts);

        var sshKind = isSsh ? ClassifySshOutcome(detail, sshFacts) : SshDisplayOutcomeKind.Ok;
        var status = isSsh
            ? sshKind switch
            {
                SshDisplayOutcomeKind.Ok => "[green]✓[/]",
                SshDisplayOutcomeKind.Unknown => "[dim]?[/]",
                _ => "[red]✗[/]",
            }
            : detail.IsError || WasRefused(detail) || questionFacts?.Cancelled == true ||
              attachmentFacts?.Failed == true || subAgentResult?.Failed == true
                ? "[red]✗[/]"
                : "[green]✓[/]";
        var label = Label(detail.Name);
        var facts = detail.Facts;
        var args = detail.Arguments;
        var elapsed = ToolDisplayFormatters.Duration(detail.Elapsed);

        if (detail.Name == "execute_bash_command")
        {
            RenderBash(status, label, facts, args, elapsed);
            return;
        }

        if (detail.Name == "ssh_exec")
        {
            RenderSshExec(status, label, sshFacts, args, elapsed);
            return;
        }

        // Compact layout is two columns: icon + label + the primary subject (a filename,
        // pattern or skill name) on the LEFT, and metrics + elapsed time flush RIGHT.
        // Padding is computed against the console width so the right column always ends
        // at the same margin, which makes a stream of tool calls easy to scan.
        var (subject, metrics) = detail.Name switch
        {
            "read_file" => ReadFileParts(args, facts),
            "edit_file" => EditFileParts(args, facts),
            "write_file" => WriteFileParts(args, facts),
            "read_session_artifact" => ArtifactReadParts(args, facts),
            "edit_session_artifact" => ArtifactEditParts(args, facts),
            "write_session_artifact" => ArtifactWriteParts(args, facts),
            "delete_session_artifact" => ArtifactDeleteParts(args, facts),
            "list_session_artifacts" => ArtifactListParts(facts),
            "search_session_history" => HistorySearchParts(args, facts),
            "load_skill" => SkillParts(args, facts),
            "list_skills" => SkillsParts(facts),
            "glob" => GlobParts(args, facts),
            "grep" => GrepParts(args, facts),
            "web_search" => WebSearchParts(args),
            "web_fetch" => WebFetchParts(args),
            "ssh_read_file" => SshReadParts(args, sshFacts),
            "ssh_list_dir" => SshListParts(args, sshFacts),
            "ssh_write_file" => SshWriteParts(args, sshFacts),
            "ssh_edit_file" => SshEditParts(args, sshFacts),
            "ssh_upload" => SshTransferParts("ssh_upload", args, sshFacts),
            "ssh_download" => SshTransferParts("ssh_download", args, sshFacts),
            UserQuestionTools.AskUserToolName => QuestionParts(args, questionFacts),
            AttachmentTools.InspectAttachmentToolName => InspectAttachmentParts(args, attachmentFacts),
            _ when subAgentResult is { } sub => (sub.Subject, sub.Metrics),
            _ => GenericParts(detail),
        };

        var right = string.IsNullOrEmpty(metrics) ? elapsed : $"{metrics} · {elapsed}";
        RenderColumns(status, label, subject, right);
    }

    /// <summary>
    /// Writes one compact line: the icon, label and subject flush LEFT, and the metrics
    /// flush RIGHT at the terminal margin. Widths are measured on the plain fragments
    /// (markup tags are zero-width), so the padding is exact and the line never wraps —
    /// even with the wide 🔧 emoji in the prefix.
    /// </summary>
    private void RenderColumns(string status, string label, CompactSubject subject,
        string right, string? rightMarkup = null)
    {
        var glyph = status.Contains("✗") ? "✗" : status.Contains("?") ? "?" : "✓";
        var prefixWidth = ToolDisplayFormatters.CellWidth($"  🔧 {glyph} {label}  ");

        // Give the subject at least a short visible slice (the tail of a filename) before
        // sacrificing anything else. On very narrow consoles drop whole leading metric
        // segments at the " · " boundaries, keeping at least the elapsed time; that avoids
        // nonsense like "…2 chars" while still landing the right column flush right.
        const int MinSubjectWidth = 12;
        var maxRightWidth = Math.Max(1, _width - prefixWidth - MinSubjectWidth - 1);
        var rightText = TrimMetrics(right, maxRightWidth);
        var rightWidth = ToolDisplayFormatters.CellWidth(rightText);

        var budget = Math.Max(0, _width - prefixWidth - rightWidth - 1);
        var clipped = subject.Clip(budget);

        var leftWidth = prefixWidth + ToolDisplayFormatters.CellWidth(clipped.Plain);
        var gap = Math.Max(0, _width - leftWidth - rightWidth);

        // Use the caller's coloured markup only when nothing was clipped; otherwise escape
        // the (possibly shortened) plain text so the visible width stays exact.
        var renderedRight = rightMarkup is not null && rightText == right
            ? rightMarkup
            : Markup.Escape(rightText);
        var prefix = $"  🔧 {status} [cyan]{label}[/]  ";
        SpectreWidgets.WriteMarkupLine(_console, prefix + clipped.Markup + new string(' ', gap) + renderedRight);
    }

    /// <summary>
    /// Drops whole leading "segment · " chunks until the metrics fit; if even a single
    /// segment is too wide, it is clipped from the left as a last resort. Never returns
    /// an empty string, so the right column always has something to render.
    /// </summary>
    private static string TrimMetrics(string right, int maxWidth)
    {
        if (ToolDisplayFormatters.CellWidth(right) <= maxWidth) return right;

        var text = right;
        while (ToolDisplayFormatters.CellWidth(text) > maxWidth)
        {
            var separator = text.IndexOf(" · ", StringComparison.Ordinal);
            if (separator < 0) break;
            var next = text[(separator + 3)..];
            if (next.Length == 0) break;
            text = next;
        }

        return ToolDisplayFormatters.CellWidth(text) <= maxWidth
            ? text
            : ToolDisplayFormatters.ClipStart(text, maxWidth);
    }

    private void RenderBash(string status, string label,
        ToolCallFacts? facts, IReadOnlyDictionary<string, object?> args, string elapsed)
    {
        var lines = BashToolLineFormatter.Completed(status, label, facts, args, elapsed, _width);
        SpectreWidgets.WriteMarkupLine(_console, lines.SummaryMarkup);
        if (lines.CommandPlain.Length > 0)
            SpectreWidgets.WriteMarkupLine(_console, lines.CommandMarkup);
    }

    /// <summary>
    /// Parses the optional display-only timeout argument. Execution validation remains in
    /// <c>BashTools</c>; an unusable value simply falls back to the resolved default for the preview.
    /// </summary>
    private static long? ParseTimeoutMs(string? value) =>
        long.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms > 0
            ? ms
            : null;

    /// <summary>File and artifact read/edit/write share the same subject formatting and metrics.</summary>
    private static (CompactSubject, string) ReadFileParts(
        IReadOnlyDictionary<string, object?> args, ToolCallFacts? facts) =>
        ReadParts(
            ToolDisplayFormatters.Argument(args, "filePath"),
            args,
            facts,
            defaultLimit: 2000,
            maxLimit: int.MaxValue);

    private static (CompactSubject, string) ArtifactReadParts(
        IReadOnlyDictionary<string, object?> args, ToolCallFacts? facts) =>
        ReadParts(
            ToolDisplayFormatters.Argument(args, "path"),
            args,
            facts,
            defaultLimit: SessionArtifactTools.DefaultReadLines,
            maxLimit: SessionArtifactTools.MaxReadLines);

    private static (CompactSubject, string) ReadParts(
        string? path,
        IReadOnlyDictionary<string, object?> args,
        ToolCallFacts? facts,
        int defaultLimit,
        int maxLimit)
    {
        var range = FormatReadRange(args, facts, defaultLimit, maxLimit);
        var chars = facts?.CharactersRead is { } n ? $"{n:n0} chars" : "? chars";
        return (CompactSubject.Path(path), $"{range} · {chars}");
    }

    private static string FormatReadRange(
        IReadOnlyDictionary<string, object?> args,
        ToolCallFacts? facts,
        int defaultLimit,
        int maxLimit)
    {
        if (facts?.StartLine is { } start && facts.EndLine is { } end)
            return $"{start}–{end}";

        var hasOffset = TryParseIntArgument(args, "offset", out var rawOffset);
        var hasLimit = TryParseIntArgument(args, "limit", out var rawLimit);
        if (!hasOffset && !hasLimit)
            return "?";

        var fallbackStart = hasOffset ? Math.Max(1, rawOffset) : 1;
        var take = hasLimit
            ? (rawLimit <= 0 ? 1 : Math.Min(rawLimit, maxLimit))
            : defaultLimit;
        var fallbackEnd = (long)fallbackStart + take - 1;
        return $"{fallbackStart}–{fallbackEnd}";
    }

    private static bool TryParseIntArgument(IReadOnlyDictionary<string, object?> args, string key, out int value)
    {
        value = 0;
        var raw = ToolDisplayFormatters.Argument(args, key);
        return raw is not null &&
               int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                   System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static (CompactSubject, string) EditFileParts(
        IReadOnlyDictionary<string, object?> args, ToolCallFacts? facts) =>
        EditParts(ToolDisplayFormatters.Argument(args, "filePath"), facts);

    private static (CompactSubject, string) ArtifactEditParts(
        IReadOnlyDictionary<string, object?> args, ToolCallFacts? facts) =>
        EditParts(ToolDisplayFormatters.Argument(args, "path"), facts);

    private static (CompactSubject, string) EditParts(string? path, ToolCallFacts? facts)
    {
        var occurrences = facts?.OccurrencesReplaced is { } n ? $"{n}×" : "?×";
        var removed = facts?.CharactersRemoved is { } r ? $"−{r:n0}" : "−?";
        var added = facts?.CharactersAdded is { } a ? $"+{a:n0}" : "+?";
        return (CompactSubject.Path(path), $"{occurrences} · {removed}/{added} chars");
    }

    private static (CompactSubject, string) WriteFileParts(
        IReadOnlyDictionary<string, object?> args, ToolCallFacts? facts)
    {
        var chars = facts?.CharactersWritten is { } n ? $"{n:n0} chars" : "? chars";
        return (CompactSubject.Path(ToolDisplayFormatters.Argument(args, "filePath")), chars);
    }

    private static (CompactSubject, string) ArtifactWriteParts(
        IReadOnlyDictionary<string, object?> args, ToolCallFacts? facts)
    {
        var count = facts?.CharactersWritten ?? facts?.CharactersAdded;
        var chars = count is { } n ? $"{n:n0} chars" : "? chars";
        return (CompactSubject.Path(ToolDisplayFormatters.Argument(args, "path")), chars);
    }

    private static (CompactSubject, string) ArtifactDeleteParts(
        IReadOnlyDictionary<string, object?> args, ToolCallFacts? facts)
    {
        var metric = facts?.MatchCount is { } n
            ? (n == 1 ? "1 file" : $"{n:n0} files")
            : "? files";
        return (CompactSubject.Path(ToolDisplayFormatters.Argument(args, "path")), metric);
    }

    private static (CompactSubject, string) ArtifactListParts(ToolCallFacts? facts) =>
        (CompactSubject.Plain(string.Empty),
            facts?.MatchCount is { } n ? $"{n:n0} artifacts" : "? artifacts");

    private static (CompactSubject, string) HistorySearchParts(
        IReadOnlyDictionary<string, object?> args, ToolCallFacts? facts)
    {
        var count = facts?.MatchCount is { } n ? $"{n:n0} hits" : "? hits";
        return (CompactSubject.Plain(ToolDisplayFormatters.Argument(args, "query") ?? "?"), count);
    }

    private static (CompactSubject, string) SkillParts(
        IReadOnlyDictionary<string, object?> args, ToolCallFacts? facts)
    {
        var name = ToolDisplayFormatters.Argument(args, "name") ?? facts?.SkillName ?? "?";
        return (CompactSubject.Bold(name), string.Empty);
    }

    private static (CompactSubject, string) SkillsParts(ToolCallFacts? facts) =>
        (CompactSubject.Plain(string.Empty), facts?.SkillCount is { } n ? $"{n} available" : "? available");

    private static (CompactSubject, string) GlobParts(
        IReadOnlyDictionary<string, object?> args, ToolCallFacts? facts)
    {
        var count = facts?.MatchCount is { } n ? $"{n:n0} matches" : "? matches";
        return (CompactSubject.Bold(ToolDisplayFormatters.Argument(args, "pattern") ?? "?"), count);
    }

    private static (CompactSubject, string) GrepParts(
        IReadOnlyDictionary<string, object?> args, ToolCallFacts? facts)
    {
        var pattern = ToolDisplayFormatters.Argument(args, "pattern") ?? "?";
        var include = ToolDisplayFormatters.Argument(args, "include");
        var subject = string.IsNullOrEmpty(include) ? pattern : $"{pattern}  {include}";
        var count = facts?.MatchCount is { } m ? $"{m:n0} matches" : "? matches";
        var files = facts?.FileCount is { } f ? $" in {f:n0} files" : string.Empty;
        return (CompactSubject.Bold(subject), $"{count}{files}");
    }

    // CompactSubject escapes and clips both forms, so a query/URL containing Spectre brackets
    // stays literal in the finished compact line.
    private static (CompactSubject, string) WebSearchParts(IReadOnlyDictionary<string, object?> args) =>
        (CompactSubject.Plain(ToolDisplayFormatters.Argument(args, "query") ?? "?"), string.Empty);

    private static (CompactSubject, string) WebFetchParts(IReadOnlyDictionary<string, object?> args) =>
        (CompactSubject.Plain(ToolDisplayFormatters.Argument(args, "url") ?? "?"), string.Empty);

    private static (CompactSubject, string) QuestionParts(
        IReadOnlyDictionary<string, object?> args,
        UserQuestionRenderFacts? facts)
    {
        var subject = facts?.Subject ?? QuestionSubjectFromArgs(args) ?? "?";
        var metric = facts?.AnswerSummary ?? string.Empty;
        return (CompactSubject.Plain(subject), metric);
    }

    private static (CompactSubject, string) InspectAttachmentParts(
        IReadOnlyDictionary<string, object?> args,
        AttachmentRenderFacts? facts)
    {
        var path = facts?.DisplayPath ?? ToolDisplayFormatters.Argument(args, "path");
        var subject = CompactSubject.Path(TerminalSanitizer.SanitizeSingleLine(path, 160));
        if (facts is null || facts.Failed || string.IsNullOrEmpty(facts.MediaType) || facts.Bytes <= 0)
            return (subject, string.Empty);

        return (subject, $"{facts.MediaType} · {AttachmentInputLoader.FormatBytes(facts.Bytes)}");
    }

    private static string? QuestionSubjectFromArgs(IReadOnlyDictionary<string, object?> args)
    {
        var title = ToolDisplayFormatters.Argument(args, "title");
        if (!string.IsNullOrWhiteSpace(title))
            return QuestionRequestValidator.SanitizeSingleLine(title, 80).Trim();

        var question = ToolDisplayFormatters.Argument(args, "question");
        if (string.IsNullOrWhiteSpace(question))
            return null;

        var firstLine = question.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', 2)[0];
        return QuestionRequestValidator.SanitizeSingleLine(firstLine, 80).Trim();
    }

    private static (CompactSubject, string) GenericParts(ToolCallUpdate detail)
    {
        var parts = detail.Arguments.Take(3)
            .Select(a => $"{a.Key}={ToolDisplayFormatters.FormatValue(a.Value)}");
        return (CompactSubject.Plain(string.Join(", ", parts)), string.Empty);
    }

    private enum SshDisplayOutcomeKind
    {
        Ok,
        Refused,
        Cancelled,
        Error,
        Unknown,
    }

    private static SshDisplayOutcomeKind ClassifySshOutcome(ToolCallUpdate detail, SshRenderFacts? facts)
    {
        if (detail.IsError)
            return SshDisplayOutcomeKind.Error;
        if (facts is null || facts.CommitOutcomeUnknown)
            return SshDisplayOutcomeKind.Unknown;
        if (facts.Denied)
            return SshDisplayOutcomeKind.Refused;
        if (facts.Cancelled || facts.CommandOutcome == SshCommandOutcome.Cancelled)
            return SshDisplayOutcomeKind.Cancelled;
        if (facts.ErrorDiagnostic is not null ||
            facts.CommandOutcome is SshCommandOutcome.TimedOut or SshCommandOutcome.TransportLost or SshCommandOutcome.UnknownExitStatus ||
            (facts.ExitCode is { } ec && ec != 0))
            return SshDisplayOutcomeKind.Error;
        return SshDisplayOutcomeKind.Ok;
    }

    private void RenderSshExec(string status, string label, SshRenderFacts? facts,
        IReadOnlyDictionary<string, object?> args, string elapsed)
    {
        var (outcomePlain, outcomeMarkup) = FormatSshExecOutcome(facts);
        var subjectText = !string.IsNullOrWhiteSpace(facts?.Target)
            ? facts.Target
            : "ssh";
        var rightPlain = $"{outcomePlain} · {elapsed}";
        var rightMarkup = $"{outcomeMarkup} · {Markup.Escape(elapsed)}";
        RenderColumns(status, label, CompactSubject.Plain(subjectText), rightPlain, rightMarkup);

        var cmd = TerminalSanitizer.SanitizeSingleLine(ToolDisplayFormatters.Argument(args, "command"), 400);
        if (!string.IsNullOrWhiteSpace(cmd))
        {
            var commandWidth = Math.Max(20, _width - 14);
            var clipped = ToolDisplayFormatters.Clip(cmd, commandWidth);
            SpectreWidgets.WriteMarkupLine(_console, "     [dim]" + clipped + "[/]");
        }
    }

    private static (string Plain, string Markup) FormatSshExecOutcome(SshRenderFacts? facts)
    {
        if (facts is null)
            return ("outcome unknown", "[dim]outcome unknown[/]");
        if (facts.Denied)
            return ("refused", "[yellow]refused[/]");
        if (facts.Cancelled || facts.CommandOutcome == SshCommandOutcome.Cancelled)
            return ("cancelled", "[yellow]cancelled[/]");
        if (facts.CommandOutcome == SshCommandOutcome.TimedOut)
            return ("timed out", "[red]timed out[/]");
        if (facts.CommandOutcome == SshCommandOutcome.TransportLost)
            return ("transport lost", "[red]transport lost[/]");
        if (facts.CommandOutcome == SshCommandOutcome.UnknownExitStatus)
            return ("exit ?", "[yellow]exit ?[/]");
        if (facts.ExitCode is { } code)
            return code == 0 ? ("exit 0", "[green]exit 0[/]") : ($"exit {code}", $"[red]exit {code}[/]");
        if (facts.ErrorDiagnostic is not null)
            return ("error", "[red]error[/]");
        return ("done", "[dim]done[/]");
    }

    private static (CompactSubject, string) SshReadParts(
        IReadOnlyDictionary<string, object?> args, SshRenderFacts? facts)
    {
        var path = !string.IsNullOrWhiteSpace(facts?.Subject) ? facts.Subject : ToolDisplayFormatters.Argument(args, "path");
        if (facts is null)
            return (CompactSubject.RemotePath(path), "outcome unknown");
        if (facts.Denied)
            return (CompactSubject.RemotePath(path), "refused");
        if (facts.ErrorDiagnostic is not null)
            return (CompactSubject.RemotePath(path), "error");
        if (facts.StartLine is { } s && facts.EndLine is { } e)
        {
            var chars = facts.Chars is { } c ? $" · {c:n0} chars" : string.Empty;
            return (CompactSubject.RemotePath(path), $"{s}–{e}{chars}");
        }
        return (CompactSubject.RemotePath(path), facts.Chars is { } n ? $"{n:n0} chars" : string.Empty);
    }

    private static (CompactSubject, string) SshListParts(
        IReadOnlyDictionary<string, object?> args, SshRenderFacts? facts)
    {
        var path = !string.IsNullOrWhiteSpace(facts?.Subject)
            ? facts.Subject
            : ToolDisplayFormatters.Argument(args, "path") ?? ".";
        if (facts is null)
            return (CompactSubject.RemotePath(path), "outcome unknown");
        if (facts.Denied)
            return (CompactSubject.RemotePath(path), "refused");
        if (facts.ErrorDiagnostic is not null)
            return (CompactSubject.RemotePath(path), "error");
        if (facts.EntryCount is { } n)
        {
            var suffix = facts.Truncated ? " (truncated)" : string.Empty;
            return (CompactSubject.RemotePath(path), $"{n:n0} {(n == 1 ? "entry" : "entries")}{suffix}");
        }
        return (CompactSubject.RemotePath(path), string.Empty);
    }

    private static (CompactSubject, string) SshWriteParts(
        IReadOnlyDictionary<string, object?> args, SshRenderFacts? facts)
    {
        var path = !string.IsNullOrWhiteSpace(facts?.Subject) ? facts.Subject : ToolDisplayFormatters.Argument(args, "path");
        if (facts is null)
            return (CompactSubject.RemotePath(path), "outcome unknown");
        if (facts.Denied)
            return (CompactSubject.RemotePath(path), "refused");
        if (facts.ErrorDiagnostic is not null)
            return (CompactSubject.RemotePath(path), "error");
        return (CompactSubject.RemotePath(path), facts.Chars is { } n ? $"{n:n0} chars" : string.Empty);
    }

    private static (CompactSubject, string) SshEditParts(
        IReadOnlyDictionary<string, object?> args, SshRenderFacts? facts)
    {
        var path = !string.IsNullOrWhiteSpace(facts?.Subject) ? facts.Subject : ToolDisplayFormatters.Argument(args, "path");
        if (facts is null)
            return (CompactSubject.RemotePath(path), "outcome unknown");
        if (facts.Denied)
            return (CompactSubject.RemotePath(path), "refused");
        if (facts.ErrorDiagnostic is not null)
            return (CompactSubject.RemotePath(path), "error");
        if (facts.RemovedChars is { } r && facts.AddedChars is { } a)
            return (CompactSubject.RemotePath(path), $"−{r:n0}/+{a:n0} chars");
        return (CompactSubject.RemotePath(path), string.Empty);
    }

    private static (CompactSubject, string) SshTransferParts(
        string toolName, IReadOnlyDictionary<string, object?> args, SshRenderFacts? facts)
    {
        var subject = !string.IsNullOrWhiteSpace(facts?.Subject)
            ? facts.Subject
            : SshTools.ExtractSubjectFromArgs(toolName, args);
        if (facts is null || facts.CommitOutcomeUnknown)
            return (CompactSubject.RemotePath(subject), "outcome unknown");
        if (facts.Denied)
            return (CompactSubject.RemotePath(subject), "refused");
        if (facts.Cancelled)
            return (CompactSubject.RemotePath(subject), "cancelled");
        if (facts.ErrorDiagnostic is not null)
            return (CompactSubject.RemotePath(subject), "error");
        if (facts.BytesTransferred is { } b)
        {
            var intentSuffix = facts.WriteIntent == SshWriteIntent.OverwriteExisting ? " (overwrite)" : string.Empty;
            return (CompactSubject.RemotePath(subject), $"{b:n0} bytes{intentSuffix}");
        }
        return (CompactSubject.RemotePath(subject), string.Empty);
    }

    /// <summary>
    /// Builds the start-time data for a compact non-Bash preview. It reuses the finished
    /// line's friendly label and styled subject, so the in-flight row looks like the result.
    /// </summary>
    private static CompactToolStart CompactStart(ToolCallUpdate detail) =>
        new(ToolDisplayLabels.Plain(detail.Name), StartSubject(detail));

    private static CompactSubject StartSubject(ToolCallUpdate detail)
    {
        var args = detail.Arguments;
        return detail.Name switch
        {
            "read_file" or "edit_file" or "write_file" =>
                CompactSubject.Path(ToolDisplayFormatters.Argument(args, "filePath")),
            "read_session_artifact" or "edit_session_artifact" or "write_session_artifact" or "delete_session_artifact" =>
                CompactSubject.Path(ToolDisplayFormatters.Argument(args, "path")),
            "list_session_artifacts" => CompactSubject.Plain(string.Empty),
            "search_session_history" => CompactSubject.Plain(ToolDisplayFormatters.Argument(args, "query") ?? "?"),
            "glob" => CompactSubject.Bold(ToolDisplayFormatters.Argument(args, "pattern") ?? "?"),
            "grep" => CompactSubject.Bold(GrepStartSubject(args)),
            "load_skill" => CompactSubject.Bold(ToolDisplayFormatters.Argument(args, "name") ?? "?"),
            "list_skills" => CompactSubject.Plain(string.Empty),
            "web_search" => CompactSubject.Plain(ToolDisplayFormatters.Argument(args, "query") ?? "?"),
            "web_fetch" => CompactSubject.Plain(ToolDisplayFormatters.Argument(args, "url") ?? "?"),
            "ssh_exec" => CompactSubject.Plain(TerminalSanitizer.SanitizeSingleLine(ToolDisplayFormatters.Argument(args, "command"), 120)),
            "ssh_read_file" or "ssh_write_file" or "ssh_edit_file" =>
                CompactSubject.RemotePath(ToolDisplayFormatters.Argument(args, "path")),
            "ssh_list_dir" =>
                CompactSubject.RemotePath(ToolDisplayFormatters.Argument(args, "path") ?? "."),
            "ssh_upload" or "ssh_download" =>
                CompactSubject.RemotePath(SshTools.ExtractSubjectFromArgs(detail.Name, args)),
            UserQuestionTools.AskUserToolName => CompactSubject.Plain(QuestionSubjectFromArgs(args) ?? "?"),
            _ when SubAgentToolDisplay.IsSubAgentTool(detail.Name) =>
                SubAgentToolDisplay.StartSubject(detail.Name, args),
            _ => CompactSubject.Plain(string.Join(", ", args.Take(3)
                .Select(a => $"{a.Key}={ToolDisplayFormatters.FormatValue(a.Value)}"))),
        };
    }

    private static string GrepStartSubject(IReadOnlyDictionary<string, object?> args)
    {
        var pattern = ToolDisplayFormatters.Argument(args, "pattern") ?? "?";
        var include = ToolDisplayFormatters.Argument(args, "include");
        return string.IsNullOrEmpty(include) ? pattern : $"{pattern}  {include}";
    }

    private static string Label(string name) => ToolDisplayLabels.Markup(name);

    /// <summary>True when a built-in tool refused the call before producing any side effect.</summary>
    private static bool WasRefused(ToolCallUpdate detail) => detail.Facts?.Refused == true;

    // ---------------------------------------------------------------- verbose

    private void RenderPanel(ToolCallUpdate detail)
    {
        var questionCancelled = detail.Name == UserQuestionTools.AskUserToolName &&
            UserQuestionRenderFactsStore.TryGet(detail, out var qFacts) &&
            qFacts?.Cancelled == true;
        SshRenderFacts? sshFacts = null;
        var isSsh = SshTools.IsSshToolName(detail.Name);
        if (isSsh)
            SshRenderFactsStore.TryGet(detail, out sshFacts);
        AttachmentRenderFacts? attachmentFacts = null;
        if (detail.Name == AttachmentTools.InspectAttachmentToolName)
            AttachmentRenderFactsStore.TryGet(detail, out attachmentFacts);

        var sshKind = isSsh ? ClassifySshOutcome(detail, sshFacts) : SshDisplayOutcomeKind.Ok;
        var status = isSsh
            ? sshKind switch
            {
                SshDisplayOutcomeKind.Ok => "[green]✓ ok[/]",
                SshDisplayOutcomeKind.Refused => "[yellow]✗ refused[/]",
                SshDisplayOutcomeKind.Cancelled => "[yellow]✗ cancelled[/]",
                SshDisplayOutcomeKind.Unknown => "[yellow]? unknown[/]",
                _ => "[red]✗ error[/]",
            }
            : detail.IsError || attachmentFacts?.Failed == true ? "[red]✗ error[/]"
            : WasRefused(detail) ? "[yellow]✗ refused[/]"
            : questionCancelled ? "[yellow]✗ cancelled[/]"
            : "[green]✓ ok[/]";
        var elapsed = ToolDisplayFormatters.Duration(detail.Elapsed);
        var grid = new Grid().AddColumn();

        grid.AddRow(new Markup($"[dim]ARGUMENTS[/]"));
        if (detail.Arguments.Count == 0)
        {
            grid.AddRow(new Markup("  [dim](none)[/]"));
        }
        else
        {
            foreach (var (key, value) in detail.Arguments)
            {
                var safeKey = TerminalSanitizer.SanitizeSingleLine(key, 80);
                var text = TerminalSanitizer.SanitizePresentationText(ToolDisplayFormatters.FormatValue(value));
                if (text.Length > 600) text = text[..599] + "…";
                foreach (var line in text.Split('\n').Take(8))
                    grid.AddRow(new Markup($"  [dim]{Markup.Escape(safeKey)}:[/] {Markup.Escape(line)}"));
            }
        }

        if (detail.Facts is { } facts)
        {
            var metrics = new List<string>();
            if (facts.StartLine is { } s && facts.EndLine is { } e) metrics.Add($"lines {s}–{e}");
            if (facts.CharactersRead is { } cr) metrics.Add($"{cr:n0} chars read");
            if (facts.OccurrencesReplaced is { } o) metrics.Add($"{o}× replaced");
            if (facts.CharactersRemoved is { } r) metrics.Add($"−{r:n0} chars");
            if (facts.CharactersAdded is { } a) metrics.Add($"+{a:n0} chars");
            if (facts.CharactersWritten is { } w) metrics.Add($"{w:n0} chars written");
            if (facts.MatchCount is { } m) metrics.Add($"{m:n0} matches");
            if (facts.FileCount is { } f) metrics.Add($"{f:n0} files");
            if (facts.SkillCount is { } sc) metrics.Add($"{sc:n0} skills");
            if (facts.TimeoutMs is { } t) metrics.Add($"timeout {ToolDisplayFormatters.Timeout(t)}{(facts.TimeoutIsDefault == true ? " (default)" : string.Empty)}");
            if (facts.ExitCode is { } ec) metrics.Add($"exit {ec}");
            if (facts.Refused == true) metrics.Add("refused");
            if (metrics.Count > 0)
                grid.AddRow(new Markup($"  [dim]{Markup.Escape(string.Join(" · ", metrics))}[/]"));
        }
        else if (sshFacts is not null)
        {
            var metrics = new List<string>();
            if (!string.IsNullOrWhiteSpace(sshFacts.Target))
                metrics.Add($"host {TerminalSanitizer.SanitizeSingleLine(sshFacts.Target, 80)}");
            if (sshFacts.StartLine is { } s && sshFacts.EndLine is { } e) metrics.Add($"lines {s}–{e}");
            if (sshFacts.EntryCount is { } entries) metrics.Add($"{entries:n0} entries");
            if (sshFacts.Chars is { } chars) metrics.Add($"{chars:n0} chars");
            if (sshFacts.BytesTransferred is { } bytes) metrics.Add($"{bytes:n0} bytes");
            if (sshFacts.RemovedChars is { } r && sshFacts.AddedChars is { } a) metrics.Add($"−{r:n0}/+{a:n0} chars");
            if (sshFacts.WriteIntent is { } wi && wi != SshWriteIntent.None)
                metrics.Add(wi == SshWriteIntent.OverwriteExisting ? "overwrite" : "create-new");
            if (sshFacts.ExitCode is { } ec) metrics.Add($"exit {ec}");
            if (sshFacts.Truncated) metrics.Add("truncated");
            if (sshFacts.Denied) metrics.Add("refused");
            if (!string.IsNullOrWhiteSpace(sshFacts.ErrorDiagnostic))
                metrics.Add(TerminalSanitizer.SanitizeSingleLine(sshFacts.ErrorDiagnostic, 120));
            if (metrics.Count > 0)
                grid.AddRow(new Markup($"  [dim]{Markup.Escape(string.Join(" · ", metrics))}[/]"));
        }

        grid.AddRow(new Markup("[dim]RESULT[/]"));
        var sanitizedResult = TerminalSanitizer.SanitizePresentationText(detail.Result ?? "(no result)");
        var resultLines = sanitizedResult.Split('\n');
        foreach (var line in resultLines.Take(40))
            grid.AddRow(new Markup("  " + Markup.Escape(line)));
        if (resultLines.Length > 40)
            grid.AddRow(new Markup($"  [dim]… {resultLines.Length - 40} more lines[/]"));

        var borderColor = isSsh
            ? sshKind switch
            {
                SshDisplayOutcomeKind.Ok => Color.Cyan1,
                SshDisplayOutcomeKind.Unknown => Color.Yellow,
                _ => Color.Red,
            }
            : detail.IsError || WasRefused(detail) ? Color.Red : Color.Cyan1;
        var panel = new Panel(grid)
        {
            Header = new PanelHeader($" 🔧 {Label(detail.Name)}  {status}  {Markup.Escape(elapsed)} "),
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(borderColor),
            Expand = true,
        };
        SpectreWidgets.WriteWidget(_console, panel);
    }
}
