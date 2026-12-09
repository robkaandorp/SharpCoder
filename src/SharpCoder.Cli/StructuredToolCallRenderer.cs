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
            SpectreWidgets.WriteMarkupLine(_console, $"[dim]⏳ {Markup.Escape(detail.Name)} — running…[/]");
            return;
        }

        var subject = detail.Name switch
        {
            "read_file" or "write_file" or "edit_file" => ToolDisplayFormatters.Argument(detail.Arguments, "filePath"),
            "read_session_artifact" or "write_session_artifact" or "edit_session_artifact" or "delete_session_artifact" =>
                ToolDisplayFormatters.Argument(detail.Arguments, "path"),
            "search_session_history" => ToolDisplayFormatters.Argument(detail.Arguments, "query"),
            "glob" or "grep" => ToolDisplayFormatters.Argument(detail.Arguments, "pattern"),
            "load_skill" => ToolDisplayFormatters.Argument(detail.Arguments, "name"),
            "execute_bash_command" => ToolDisplayFormatters.Argument(detail.Arguments, "command"),
            "web_search" => ToolDisplayFormatters.Argument(detail.Arguments, "query"),
            "web_fetch" => ToolDisplayFormatters.Argument(detail.Arguments, "url"),
            "ask_user" => QuestionSubjectFromArgs(detail.Arguments),
            _ when SubAgentToolDisplay.IsSubAgentTool(detail.Name) =>
                SubAgentToolDisplay.StartSubject(detail.Name, detail.Arguments).Clip(_width).Plain,
            _ => null,
        };
        // Keep the status label as plain text: TurnStatusIndicator writes transient frames raw
        // (and ConsoleUi escapes recorded notices), so Spectre markup here would be shown verbatim.
        // Compact finished lines escape dynamic subjects separately through CompactSubject.
        var label = string.IsNullOrWhiteSpace(subject) ? detail.Name : $"{detail.Name}: {subject}";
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

        // Sub-agent tools report failures inside their JSON payload rather than via IsError.
        // Parse once here so the glyph reflects the true outcome.
        SubAgentToolDisplayResult? subAgentResult = null;
        if (SubAgentToolDisplay.IsSubAgentTool(detail.Name))
        {
            var parsed = SubAgentToolDisplay.Result(detail.Name, detail.Arguments, detail.Result);
            subAgentResult = new SubAgentToolDisplayResult(parsed.Subject, parsed.Metrics, parsed.Failed);
        }

        var status = detail.IsError || WasRefused(detail) || questionFacts?.Cancelled == true ||
                     subAgentResult?.Failed == true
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
            UserQuestionTools.AskUserToolName => QuestionParts(args, questionFacts),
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
        var glyph = status.Contains("✗") ? "✗" : "✓";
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
        var status = detail.IsError ? "[red]✗ error[/]"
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
                var text = ToolDisplayFormatters.FormatValue(value);
                if (text.Length > 600) text = text[..599] + "…";
                foreach (var line in text.Replace("\r\n", "\n").Split('\n').Take(8))
                    grid.AddRow(new Markup($"  [dim]{Markup.Escape(key)}:[/] {Markup.Escape(line)}"));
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

        grid.AddRow(new Markup("[dim]RESULT[/]"));
        var result = detail.Result ?? "(no result)";
        var resultLines = result.Replace("\r\n", "\n").Split('\n');
        foreach (var line in resultLines.Take(40))
            grid.AddRow(new Markup("  " + Markup.Escape(line)));
        if (resultLines.Length > 40)
            grid.AddRow(new Markup($"  [dim]… {resultLines.Length - 40} more lines[/]"));

        var panel = new Panel(grid)
        {
            Header = new PanelHeader($" 🔧 {Label(detail.Name)}  {status}  {Markup.Escape(elapsed)} "),
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(detail.IsError || WasRefused(detail) ? Color.Red : Color.Cyan1),
            Expand = true,
        };
        SpectreWidgets.WriteWidget(_console, panel);
    }
}
