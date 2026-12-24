using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Pure extraction, viewport-budgeted selection, and live-style rendering of recent chat history
/// from <see cref="AgentSession.MessageHistory"/> when resuming an interactive session (startup
/// or <c>/session open</c>). Reconstructs user prompts, compact tool-call rows, rendered Markdown
/// replies, and compaction dividers without touching core <c>SharpCoder</c> or <c>latest.json</c>.
/// </summary>
internal static partial class SessionHistoryReplay
{
    internal const int MinTargetRows = 24;
    internal const int MaxTargetRows = 120;
    internal const int MaxSelectedTurns = 12;
    internal const int MaxUserPromptLines = 12;
    internal const int TruncatedUserPromptHeadLines = 10;
    internal const int ToolBurstCollapseThreshold = 15;
    internal const int ToolBurstTailCount = 12;
    internal const string CompactionSummaryPrefix = "[CONTEXT SUMMARY";

    private static readonly IReadOnlyDictionary<string, object?> EmptyArguments =
        new Dictionary<string, object?>();

    internal abstract record ReplayStep;

    internal sealed record ReplayTextStep(string Markdown) : ReplayStep;

    internal sealed record ReplayToolStep(
        string Name,
        IReadOnlyDictionary<string, object?> Arguments,
        string? ResultText,
        bool HasException,
        bool HasUniqueCallIdMatch = false) : ReplayStep;

    internal sealed record ReplayTurn(
        string? UserText,
        int ImageCount,
        IReadOnlyList<ReplayStep> Steps,
        bool IsCompactionSummary = false,
        string? CompactionLabel = null,
        int PdfCount = 0,
        IReadOnlyList<string>? AttachmentNames = null)
    {
        public int AttachmentCount => ImageCount + PdfCount;
    }

    internal sealed record ReplayPlan(
        IReadOnlyList<ReplayTurn> SelectedTurns,
        int ShownConversationTurns,
        int TotalConversationTurns);

    internal readonly record struct UserPromptLine(string Text, bool IsDimNote);

    internal readonly record struct FormattedToolCall(
        string StatusMarkup,
        string Glyph,
        string Label,
        CompactSubject Subject,
        string RightPlain,
        string RightMarkup,
        string? SecondLineMarkup);

    private readonly record struct ToolResultInfo(string? Text, bool HasException, int MessageIndex);

    /// <summary>
    /// Groups <paramref name="history"/> into displayable turns, pairing assistant
    /// <see cref="FunctionCallContent"/> calls with their subsequent <see cref="ChatRole.Tool"/>
    /// <see cref="FunctionResultContent"/> outcomes and separating compaction summaries.
    /// </summary>
    internal static IReadOnlyList<ReplayTurn> ExtractTurns(IList<ChatMessage>? history)
    {
        if (history is null || history.Count == 0)
            return [];

        var resultsByCallId = new Dictionary<string, ToolResultInfo>(StringComparer.Ordinal);
        var resultCountsByCallId = new Dictionary<string, int>(StringComparer.Ordinal);
        var callCountsByCallId = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var idx = 0; idx < history.Count; idx++)
        {
            var message = history[idx];
            if (message is null)
                continue;
            foreach (var content in message.Contents)
            {
                if (message.Role == ChatRole.Assistant &&
                    content is FunctionCallContent call && !string.IsNullOrEmpty(call.CallId))
                {
                    callCountsByCallId[call.CallId] = callCountsByCallId.GetValueOrDefault(call.CallId) + 1;
                }
                else if (message.Role == ChatRole.Tool &&
                         content is FunctionResultContent result && !string.IsNullOrEmpty(result.CallId))
                {
                    resultCountsByCallId[result.CallId] = resultCountsByCallId.GetValueOrDefault(result.CallId) + 1;
                    resultsByCallId[result.CallId] = new ToolResultInfo(
                        FormatResultPayload(result.Result),
                        result.Exception is not null,
                        idx);
                }
            }
        }

        var turns = new List<ReplayTurn>();
        string? pendingUserText = null;
        var pendingImages = 0;
        var pendingPdfs = 0;
        List<string>? pendingAttachmentNames = null;
        List<ReplayStep>? pendingSteps = null;

        void FlushPending()
        {
            if (pendingUserText is null && pendingImages == 0 && pendingPdfs == 0 &&
                (pendingSteps is null || pendingSteps.Count == 0))
                return;

            turns.Add(new ReplayTurn(
                pendingUserText,
                pendingImages,
                pendingSteps is null ? [] : pendingSteps,
                PdfCount: pendingPdfs,
                AttachmentNames: pendingAttachmentNames is { Count: > 0 } ? pendingAttachmentNames : null));
            pendingUserText = null;
            pendingImages = 0;
            pendingPdfs = 0;
            pendingAttachmentNames = null;
            pendingSteps = null;
        }

        for (var idx = 0; idx < history.Count; idx++)
        {
            var message = history[idx];
            if (message is null)
                continue;

            if (message.Role == ChatRole.System || message.Role == ChatRole.Tool)
                continue;

            if (message.Role == ChatRole.User)
            {
                if (ToolAttachmentInjection.IsSyntheticAttachmentMessage(message))
                    continue;

                FlushPending();
                var text = ExtractText(message);
                var (images, pdfs, names) = ExtractAttachments(message);
                if (string.IsNullOrWhiteSpace(text) && images == 0 && pdfs == 0)
                    continue;

                pendingUserText = string.IsNullOrWhiteSpace(text) ? null : text;
                pendingImages = images;
                pendingPdfs = pdfs;
                pendingAttachmentNames = names;
                pendingSteps = [];
                continue;
            }

            if (message.Role == ChatRole.Assistant)
            {
                var combinedText = ExtractText(message);
                if (IsCompactionSummaryText(combinedText))
                {
                    FlushPending();
                    turns.Add(new ReplayTurn(
                        UserText: null,
                        ImageCount: 0,
                        Steps: [],
                        IsCompactionSummary: true,
                        CompactionLabel: ExtractCompactionLabel(combinedText)));
                    continue;
                }

                var steps = ExtractAssistantSteps(message, idx, resultsByCallId, callCountsByCallId, resultCountsByCallId);
                if (steps.Count == 0)
                    continue;

                pendingSteps ??= [];
                pendingSteps.AddRange(steps);
            }
        }

        FlushPending();
        return turns;
    }

    /// <summary>Computes the target visual row budget (~1.5 terminal screens, clamped).</summary>
    internal static int ComputeTargetRows(int viewportHeight)
    {
        var effectiveHeight = viewportHeight > 0 ? viewportHeight : 24;
        var scaled = (int)Math.Round(effectiveHeight * 1.5, MidpointRounding.AwayFromZero);
        return Math.Clamp(scaled, MinTargetRows, MaxTargetRows);
    }

    /// <summary>
    /// Selects the trailing turns that fit within <paramref name="targetRows"/>, always including
    /// at least the most recent turn regardless of its height.
    /// </summary>
    internal static ReplayPlan SelectTurns(IReadOnlyList<ReplayTurn> turns, int width, int targetRows)
    {
        if (turns.Count == 0)
            return new ReplayPlan([], 0, 0);

        var effectiveWidth = Math.Max(40, width);
        var effectiveTarget = Math.Max(1, targetRows);
        var totalConversationTurns = turns.Count(t => !t.IsCompactionSummary);

        var selected = new List<ReplayTurn>();
        var usedRows = 2; // top rule + blank line

        for (var i = turns.Count - 1; i >= 0; i--)
        {
            var turn = turns[i];
            var rows = EstimateTurnRows(turn, effectiveWidth);
            if (selected.Count > 0 && (selected.Count >= MaxSelectedTurns || usedRows + rows > effectiveTarget))
                break;

            selected.Add(turn);
            usedRows += rows;
        }

        selected.Reverse();
        var shownConversationTurns = selected.Count(t => !t.IsCompactionSummary);
        return new ReplayPlan(selected, shownConversationTurns, totalConversationTurns);
    }

    /// <summary>Estimates how many terminal rows <paramref name="turn"/> will occupy.</summary>
    internal static int EstimateTurnRows(ReplayTurn turn, int width)
    {
        var effectiveWidth = Math.Max(40, width);
        if (turn.IsCompactionSummary)
            return string.IsNullOrWhiteSpace(turn.CompactionLabel) ? 2 : 3;

        var rows = 0;
        if (!string.IsNullOrWhiteSpace(turn.UserText) || turn.AttachmentCount > 0)
        {
            var promptLines = LayoutUserPromptLines(
                turn.UserText ?? string.Empty, turn.ImageCount, turn.PdfCount, turn.AttachmentNames, effectiveWidth);
            rows += promptLines.Count + 1; // prompt rows + blank separator
        }

        var i = 0;
        var lastWasTools = false;
        while (i < turn.Steps.Count)
        {
            if (turn.Steps[i] is ReplayToolStep)
            {
                var start = i;
                while (i < turn.Steps.Count && turn.Steps[i] is ReplayToolStep)
                    i++;

                var count = i - start;
                var visibleStart = start;
                if (count > ToolBurstCollapseThreshold)
                {
                    rows += 1; // collapsed count line
                    visibleStart = i - ToolBurstTailCount;
                }

                for (var j = visibleStart; j < i; j++)
                {
                    var tool = (ReplayToolStep)turn.Steps[j];
                    rows += (tool.Name == "execute_bash_command" || tool.Name == "ssh_exec") &&
                            !string.IsNullOrWhiteSpace(TryGetStringArg(tool.Arguments, "command"))
                        ? 2
                        : 1;
                }

                lastWasTools = true;
                continue;
            }

            if (turn.Steps[i] is ReplayTextStep textStep)
            {
                if (lastWasTools)
                    rows += 1;
                rows += EstimateMarkdownRows(textStep.Markdown, effectiveWidth);
                lastWasTools = false;
            }

            i++;
        }

        rows += 1; // trailing blank separator
        return Math.Max(1, rows);
    }

    /// <summary>
    /// Wraps and bounds a historical user prompt to fit inside <paramref name="width"/> columns
    /// with a 2-cell prefix (<c>❯ </c> / <c>  </c>) and a 1-cell safety margin against deferred wrap.
    /// Control characters are stripped so stored history cannot inject terminal escapes.
    /// </summary>
    internal static IReadOnlyList<UserPromptLine> LayoutUserPromptLines(string text, int imageCount, int width) =>
        LayoutUserPromptLines(text, imageCount, pdfCount: 0, attachmentNames: null, width);

    internal static IReadOnlyList<UserPromptLine> LayoutUserPromptLines(
        string text,
        int imageCount,
        int pdfCount,
        IReadOnlyList<string>? attachmentNames,
        int width)
    {
        var effectiveWidth = Math.Max(16, width);
        var maxTextWidth = Math.Max(10, effectiveWidth - 3);
        var sanitized = SanitizeMultiline(text);
        var logicalLines = sanitized.Split('\n');

        // Trim leading/trailing empty lines only while keeping internal blank lines intact.
        var first = 0;
        while (first < logicalLines.Length && logicalLines[first].Length == 0)
            first++;
        var last = logicalLines.Length - 1;
        while (last >= first && logicalLines[last].Length == 0)
            last--;

        var wrapped = new List<string>();
        for (var i = first; i <= last; i++)
        {
            WrapLine(logicalLines[i], maxTextWidth, wrapped);
        }

        var result = new List<UserPromptLine>();
        if (wrapped.Count > MaxUserPromptLines)
        {
            var omitted = wrapped.Count - TruncatedUserPromptHeadLines;
            for (var i = 0; i < TruncatedUserPromptHeadLines; i++)
                result.Add(new UserPromptLine(wrapped[i], IsDimNote: false));

            var suffix = $"… (+{omitted} more {(omitted == 1 ? "line" : "lines")})";
            var counts = FormatAttachmentCounts(imageCount, pdfCount);
            if (counts.Length > 0)
                suffix += $" · {counts}";
            result.Add(new UserPromptLine(ClipToWidth(suffix, maxTextWidth), IsDimNote: true));
            return result;
        }

        foreach (var line in wrapped)
            result.Add(new UserPromptLine(line, IsDimNote: false));

        if (imageCount > 0 || pdfCount > 0)
        {
            var note = FormatAttachmentSummary(imageCount, pdfCount, attachmentNames);
            result.Add(new UserPromptLine(ClipToWidth(note, maxTextWidth), IsDimNote: true));
        }

        if (result.Count == 0)
            result.Add(new UserPromptLine(string.Empty, IsDimNote: false));

        return result;
    }

    internal static string FormatAttachmentSummary(int imageCount, int pdfCount, IReadOnlyList<string>? attachmentNames)
    {
        var counts = FormatAttachmentCounts(imageCount, pdfCount);
        if (counts.Length == 0)
            return string.Empty;

        if (attachmentNames is not { Count: > 0 })
            return $"[{counts}]";

        var sanitizedNames = new List<string>(Math.Min(attachmentNames.Count, 4));
        var shown = Math.Min(attachmentNames.Count, 4);
        for (var i = 0; i < shown; i++)
        {
            var clean = SanitizeSingleLine(attachmentNames[i]);
            if (!string.IsNullOrEmpty(clean))
                sanitizedNames.Add(clean);
        }

        if (sanitizedNames.Count == 0)
            return $"[{counts}]";

        var remainder = attachmentNames.Count - shown;
        var namesText = remainder > 0
            ? $"{string.Join(", ", sanitizedNames)}, +{remainder} more"
            : string.Join(", ", sanitizedNames);
        return $"[{counts}: {namesText}]";
    }

    private static string FormatAttachmentCounts(int imageCount, int pdfCount)
    {
        if (imageCount > 0 && pdfCount > 0)
            return $"+{imageCount} {(imageCount == 1 ? "image" : "images")}, +{pdfCount} {(pdfCount == 1 ? "PDF" : "PDFs")}";
        if (imageCount > 0)
            return $"+{imageCount} {(imageCount == 1 ? "image" : "images")}";
        if (pdfCount > 0)
            return $"+{pdfCount} {(pdfCount == 1 ? "PDF" : "PDFs")}";
        return string.Empty;
    }

    /// <summary>Builds the compact display line(s) for a replayed tool call.</summary>
    internal static FormattedToolCall FormatToolCall(ReplayToolStep step, int width)
    {
        var args = step.Arguments;
        var label = ToolDisplayLabels.Plain(step.Name);
        var effectiveWidth = Math.Max(40, width);

        if (step.Name == "execute_bash_command")
            return FormatBashToolCall(step, label, effectiveWidth);

        if (SshTools.IsSshToolName(step.Name))
            return FormatSshToolCall(step, label, effectiveWidth);

        if (step.Name == UserQuestionTools.AskUserToolName)
            return FormatQuestionToolCall(step, label);

        var isError = step.HasException || IsErrorPayload(step.ResultText);
        var glyph = isError ? "✗" : "✓";
        var statusMarkup = isError ? "[red]✗[/]" : "[green]✓[/]";

        var (subject, rightPlain) = step.Name switch
        {
            "read_file" => (
                CompactSubject.Path(TryGetStringArg(args, "filePath")),
                FormatReadRangeIfSpecified(args, defaultLimit: 2000, maxLimit: int.MaxValue)),
            "edit_file" or "write_file" => (
                CompactSubject.Path(TryGetStringArg(args, "filePath")),
                string.Empty),
            "read_session_artifact" => (
                CompactSubject.Path(TryGetStringArg(args, "path")),
                FormatReadRangeIfSpecified(args, defaultLimit: SessionArtifactTools.DefaultReadLines, maxLimit: SessionArtifactTools.MaxReadLines)),
            "edit_session_artifact" or "write_session_artifact" or "delete_session_artifact" => (
                CompactSubject.Path(TryGetStringArg(args, "path")),
                string.Empty),
            AttachmentTools.InspectAttachmentToolName => (
                CompactSubject.Path(TryGetStringArg(args, "path")),
                string.Empty),
            "list_session_artifacts" or "list_skills" => (
                CompactSubject.Plain(string.Empty),
                string.Empty),
            "search_session_history" => (
                CompactSubject.Plain(SanitizeSingleLine(TryGetStringArg(args, "query")) ?? "?"),
                string.Empty),
            "glob" => (
                CompactSubject.Bold(SanitizeSingleLine(TryGetStringArg(args, "pattern")) ?? "?"),
                string.Empty),
            "grep" => (
                CompactSubject.Bold(FormatGrepSubject(args)),
                string.Empty),
            "load_skill" => (
                CompactSubject.Bold(SanitizeSingleLine(TryGetStringArg(args, "name")) ?? "?"),
                string.Empty),
            "web_search" => (
                CompactSubject.Plain(SanitizeSingleLine(TryGetStringArg(args, "query")) ?? "?"),
                string.Empty),
            "web_fetch" => (
                CompactSubject.Plain(SanitizeSingleLine(TryGetStringArg(args, "url")) ?? "?"),
                string.Empty),
            _ => (
                CompactSubject.Plain(FormatGenericArgs(args)),
                string.Empty),
        };

        var rightMarkup = string.IsNullOrEmpty(rightPlain) ? string.Empty : Markup.Escape(rightPlain);
        return new FormattedToolCall(statusMarkup, glyph, label, subject, rightPlain, rightMarkup, SecondLineMarkup: null);
    }

    /// <summary>Renders the selected replay plan to <paramref name="console"/>.</summary>
    internal static void Render(
        IAnsiConsole console,
        ReplayPlan plan,
        Action<IReadOnlyList<UserPromptLine>> writeUserPrompt)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(writeUserPrompt);

        if (plan.SelectedTurns.Count == 0)
            return;

        var width = Math.Max(40, console.Profile.Width);
        var headerTitle = BuildHeaderTitle(plan);
        SpectreWidgets.WriteWidget(console, new Rule
        {
            Title = $"[dim]{Markup.Escape(headerTitle)}[/]",
            Justification = Justify.Center,
            Style = new Style(Color.Grey),
        });
        SpectreWidgets.WriteBlankLine(console);

        foreach (var turn in plan.SelectedTurns)
        {
            if (turn.IsCompactionSummary)
            {
                SpectreWidgets.WriteWidget(console, new Rule
                {
                    Title = "[cyan]↻ context compacted[/]",
                    Justification = Justify.Center,
                    Style = new Style(Color.Cyan1),
                });
                if (!string.IsNullOrWhiteSpace(turn.CompactionLabel))
                    SpectreWidgets.WriteMarkupLine(console, $"[dim]{Markup.Escape(turn.CompactionLabel)}[/]");
                SpectreWidgets.WriteBlankLine(console);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(turn.UserText) || turn.AttachmentCount > 0)
            {
                var lines = LayoutUserPromptLines(
                    turn.UserText ?? string.Empty, turn.ImageCount, turn.PdfCount, turn.AttachmentNames, width);
                writeUserPrompt(lines);
            }

            var i = 0;
            var lastWasTools = false;
            var wroteAnyStep = false;
            while (i < turn.Steps.Count)
            {
                if (turn.Steps[i] is ReplayToolStep)
                {
                    var start = i;
                    while (i < turn.Steps.Count && turn.Steps[i] is ReplayToolStep)
                        i++;

                    var count = i - start;
                    var visibleStart = start;
                    if (count > ToolBurstCollapseThreshold)
                    {
                        var hidden = count - ToolBurstTailCount;
                        SpectreWidgets.WriteMarkupLine(
                            console,
                            $"  [dim]… +{hidden} earlier tool {(hidden == 1 ? "call" : "calls")}[/]");
                        visibleStart = i - ToolBurstTailCount;
                    }

                    for (var j = visibleStart; j < i; j++)
                        RenderToolCall(console, (ReplayToolStep)turn.Steps[j], width);

                    lastWasTools = true;
                    wroteAnyStep = true;
                    continue;
                }

                if (turn.Steps[i] is ReplayTextStep textStep)
                {
                    if (lastWasTools)
                        SpectreWidgets.WriteBlankLine(console);

                    MarkdownRenderer.RenderMarkdown(console, textStep.Markdown);

                    lastWasTools = false;
                    wroteAnyStep = true;
                }

                i++;
            }

            if (wroteAnyStep)
                SpectreWidgets.WriteBlankLine(console);
        }
    }

    internal static string BuildHeaderTitle(ReplayPlan plan)
    {
        if (plan.TotalConversationTurns == 0)
            return "resumed · compacted context";

        if (plan.ShownConversationTurns < plan.TotalConversationTurns)
        {
            return $"resumed · last {plan.ShownConversationTurns} of {plan.TotalConversationTurns} turns";
        }

        return plan.ShownConversationTurns == 1
            ? "resumed · 1 turn"
            : $"resumed · {plan.ShownConversationTurns} turns";
    }

    private static void RenderToolCall(IAnsiConsole console, ReplayToolStep step, int width)
    {
        var formatted = FormatToolCall(step, width);
        if (string.IsNullOrEmpty(formatted.RightPlain))
        {
            var prefixPlain = $"  \uD83D\uDD27 {formatted.Glyph} {formatted.Label}  ";
            var prefixWidth = ToolDisplayFormatters.CellWidth(prefixPlain);
            var budget = Math.Max(0, width - prefixWidth - 1);
            var clipped = formatted.Subject.Clip(budget);
            var prefixMarkup = $"  \uD83D\uDD27 {formatted.StatusMarkup} [cyan]{Markup.Escape(formatted.Label)}[/]  ";
            SpectreWidgets.WriteMarkupLine(console, prefixMarkup + clipped.Markup);
        }
        else
        {
            var summary = CompactLineLayout.Build(
                formatted.Glyph,
                formatted.Label,
                formatted.Subject,
                formatted.RightPlain,
                formatted.RightMarkup,
                width,
                statusMarkup: formatted.StatusMarkup);
            SpectreWidgets.WriteMarkupLine(console, summary.Markup);
        }

        if (!string.IsNullOrEmpty(formatted.SecondLineMarkup))
            SpectreWidgets.WriteMarkupLine(console, formatted.SecondLineMarkup);
    }

    private static FormattedToolCall FormatBashToolCall(ReplayToolStep step, string label, int width)
    {
        var args = step.Arguments;
        var command = SanitizeSingleLine(TryGetStringArg(args, "command"));
        var timeoutText = TryParsePositiveLongArg(args, "timeout_ms", out var timeoutMs)
            ? $"⏱ {ToolDisplayFormatters.Timeout(timeoutMs)} timeout"
            : string.Empty;

        var (isError, rightPlain, rightMarkup) = ParseBashOutcome(step.ResultText, step.HasException);
        var glyph = isError ? "✗" : "✓";
        var statusMarkup = isError ? "[red]✗[/]" : "[green]✓[/]";

        string? secondLineMarkup = null;
        if (!string.IsNullOrWhiteSpace(command))
        {
            var commandWidth = Math.Max(20, width - 14);
            var clipped = ToolDisplayFormatters.Clip(command, commandWidth);
            secondLineMarkup = "     [dim]" + clipped + "[/]";
        }

        return new FormattedToolCall(
            statusMarkup,
            glyph,
            label,
            CompactSubject.Plain(timeoutText),
            rightPlain,
            rightMarkup,
            secondLineMarkup);
    }

    private static (bool IsError, string RightPlain, string RightMarkup) ParseBashOutcome(
        string? resultText,
        bool hasException)
    {
        if (hasException)
            return (true, "error", "[red]error[/]");

        if (string.IsNullOrWhiteSpace(resultText))
            return (false, string.Empty, string.Empty);

        var exitMatch = ExitCodePattern().Match(resultText);
        if (exitMatch.Success &&
            int.TryParse(exitMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
        {
            return code == 0
                ? (false, "exit 0", "[green]exit 0[/]")
                : (true, $"exit {code}", $"[red]exit {code}[/]");
        }

        if (resultText.Contains("TIMED OUT", StringComparison.OrdinalIgnoreCase) ||
            resultText.Contains("timed out", StringComparison.OrdinalIgnoreCase))
        {
            return (true, "timed out", "[red]timed out[/]");
        }

        if (resultText.Contains("COMMAND REFUSED BEFORE EXECUTION", StringComparison.OrdinalIgnoreCase) ||
            (resultText.Contains("Refused", StringComparison.OrdinalIgnoreCase) &&
             resultText.Contains("BashHomeGuard", StringComparison.OrdinalIgnoreCase)))
        {
            return (true, "refused", "[yellow]refused[/]");
        }

        if (IsErrorPayload(resultText))
            return (true, "error", "[red]error[/]");

        return (false, string.Empty, string.Empty);
    }

    private static FormattedToolCall FormatQuestionToolCall(ReplayToolStep step, string label)
    {
        var subject = QuestionSubjectFromArgs(step.Arguments) ?? "?";
        var (cancelled, isError, summary) = ParseQuestionOutcome(step.ResultText, step.HasException);
        var failed = cancelled || isError;
        var glyph = failed ? "✗" : "✓";
        var statusMarkup = failed ? "[red]✗[/]" : "[green]✓[/]";
        var rightMarkup = string.IsNullOrEmpty(summary) ? string.Empty : Markup.Escape(summary);

        return new FormattedToolCall(
            statusMarkup,
            glyph,
            label,
            CompactSubject.Plain(subject),
            summary,
            rightMarkup,
            SecondLineMarkup: null);
    }

    private static (bool Cancelled, bool IsError, string Summary) ParseQuestionOutcome(
        string? resultText,
        bool hasException)
    {
        if (hasException)
            return (false, true, "error");

        if (string.IsNullOrWhiteSpace(resultText))
            return (false, false, string.Empty);

        try
        {
            using var doc = JsonDocument.Parse(resultText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, false, string.Empty);

            var root = doc.RootElement;
            var status = root.TryGetProperty("status", out var statusEl) && statusEl.ValueKind == JsonValueKind.String
                ? statusEl.GetString()
                : null;

            if (string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase))
                return (true, false, "cancelled");

            if (string.Equals(status, "error", StringComparison.OrdinalIgnoreCase))
                return (false, true, "error");

            if (root.TryGetProperty("is_other", out var isOtherEl) &&
                isOtherEl.ValueKind == JsonValueKind.True &&
                root.TryGetProperty("custom_text", out var customEl) &&
                customEl.ValueKind == JsonValueKind.String)
            {
                var custom = SanitizeSingleLine(customEl.GetString());
                return (false, false, ClipSummary(string.IsNullOrWhiteSpace(custom) ? "Other" : custom));
            }

            if (root.TryGetProperty("labels", out var labelsEl) && labelsEl.ValueKind == JsonValueKind.Array)
            {
                var labels = labelsEl.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => SanitizeSingleLine(e.GetString()))
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();
                if (labels.Count > 0)
                    return (false, false, ClipSummary(string.Join(", ", labels)));
            }

            if (root.TryGetProperty("label", out var labelEl) && labelEl.ValueKind == JsonValueKind.String)
            {
                var labelText = SanitizeSingleLine(labelEl.GetString());
                if (!string.IsNullOrWhiteSpace(labelText))
                    return (false, false, ClipSummary(labelText));
            }

            if (root.TryGetProperty("value", out var valueEl))
            {
                var val = valueEl.ValueKind switch
                {
                    JsonValueKind.String => SanitizeSingleLine(valueEl.GetString()),
                    JsonValueKind.True => "yes",
                    JsonValueKind.False => "no",
                    _ => SanitizeSingleLine(valueEl.GetRawText()),
                };
                if (!string.IsNullOrWhiteSpace(val))
                    return (false, false, ClipSummary(val));
            }
        }
        catch (JsonException)
        {
            // Non-JSON result: render cleanly without summary.
        }

        return (false, false, string.Empty);
    }

    private static string ClipSummary(string text)
    {
        const int MaxLength = 40;
        var trimmed = text.Trim();
        return trimmed.Length <= MaxLength ? trimmed : trimmed[..(MaxLength - 1)] + "…";
    }

    private static string? QuestionSubjectFromArgs(IReadOnlyDictionary<string, object?> args)
    {
        var title = TryGetStringArg(args, "title");
        if (!string.IsNullOrWhiteSpace(title))
            return QuestionRequestValidator.SanitizeSingleLine(title, 80).Trim();

        var question = TryGetStringArg(args, "question");
        if (string.IsNullOrWhiteSpace(question))
            return null;

        var firstLine = question.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', 2)[0];
        return QuestionRequestValidator.SanitizeSingleLine(firstLine, 80).Trim();
    }

    private static string FormatReadRangeIfSpecified(
        IReadOnlyDictionary<string, object?> args,
        int defaultLimit,
        int maxLimit)
    {
        var hasOffset = TryParseIntArg(args, "offset", out var rawOffset);
        var hasLimit = TryParseIntArg(args, "limit", out var rawLimit);
        if (!hasOffset && !hasLimit)
            return string.Empty;

        var start = hasOffset ? Math.Max(1, rawOffset) : 1;
        var take = hasLimit
            ? (rawLimit <= 0 ? 1 : Math.Min(rawLimit, maxLimit))
            : defaultLimit;
        var end = (long)start + take - 1;
        return $"{start}–{end}";
    }

    private static string FormatGrepSubject(IReadOnlyDictionary<string, object?> args)
    {
        var pattern = SanitizeSingleLine(TryGetStringArg(args, "pattern")) ?? "?";
        var include = SanitizeSingleLine(TryGetStringArg(args, "include"));
        return string.IsNullOrEmpty(include) ? pattern : $"{pattern}  {include}";
    }

    private static string FormatGenericArgs(IReadOnlyDictionary<string, object?> args)
    {
        if (args.Count == 0)
            return string.Empty;

        var parts = args.Take(3)
            .Select(a => $"{a.Key}={SanitizeSingleLine(ToolDisplayFormatters.FormatValue(a.Value))}");
        return string.Join(", ", parts);
    }

    private static IReadOnlyList<ReplayStep> ExtractAssistantSteps(
        ChatMessage message,
        int messageIndex,
        IReadOnlyDictionary<string, ToolResultInfo> resultsByCallId,
        IReadOnlyDictionary<string, int> callCountsByCallId,
        IReadOnlyDictionary<string, int> resultCountsByCallId)
    {
        var steps = new List<ReplayStep>();
        var textBuffer = new StringBuilder();

        void FlushText()
        {
            if (textBuffer.Length == 0)
                return;

            var text = textBuffer.ToString();
            textBuffer.Clear();
            if (!string.IsNullOrWhiteSpace(text))
                steps.Add(new ReplayTextStep(text));
        }

        if (message.Contents.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(message.Text))
                steps.Add(new ReplayTextStep(message.Text));
            return steps;
        }

        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent textContent when !string.IsNullOrEmpty(textContent.Text):
                    textBuffer.Append(textContent.Text);
                    break;
                case FunctionCallContent call:
                    FlushText();
                    var callId = call.CallId ?? string.Empty;
                    ToolResultInfo result = default;
                    var hasResult = !string.IsNullOrEmpty(callId) &&
                        resultsByCallId.TryGetValue(callId, out result) &&
                        result.MessageIndex > messageIndex;
                    var hasUniqueMatch = hasResult &&
                        callCountsByCallId.TryGetValue(callId, out var cc) && cc == 1 &&
                        resultCountsByCallId.TryGetValue(callId, out var rc) && rc == 1;
                    var toolName = call.Name ?? "tool";
                    var useResult = SshTools.IsSshToolName(toolName) ? hasUniqueMatch : hasResult;
                    var args = call.Arguments is not null
                        ? new Dictionary<string, object?>(call.Arguments, StringComparer.Ordinal)
                        : EmptyArguments;
                    steps.Add(new ReplayToolStep(
                        toolName,
                        args,
                        useResult ? result.Text : null,
                        useResult && result.HasException,
                        hasUniqueMatch));
                    break;
            }
        }

        FlushText();
        return steps;
    }

    private static string ExtractText(ChatMessage message)
    {
        if (message.Contents.Count == 0)
            return message.Text ?? string.Empty;

        StringBuilder? sb = null;
        foreach (var content in message.Contents)
        {
            if (content is TextContent textContent && !string.IsNullOrEmpty(textContent.Text))
            {
                sb ??= new StringBuilder();
                sb.Append(textContent.Text);
            }
        }

        return sb?.ToString() ?? string.Empty;
    }

    private static (int Images, int Pdfs, List<string>? Names) ExtractAttachments(ChatMessage message)
    {
        var images = 0;
        var pdfs = 0;
        List<string>? names = null;
        foreach (var content in message.Contents)
        {
            if (content is DataContent dc)
            {
                var mediaType = ImageAttachmentValidation.NormalizeBaseMediaType(dc.MediaType);
                if (mediaType == "application/pdf")
                    pdfs++;
                else
                    images++;

                var cleanName = ImageAttachmentValidation.SanitizeDisplayName(dc.Name);
                if (cleanName is not null)
                {
                    names ??= [];
                    names.Add(cleanName);
                }
            }
        }

        return (images, pdfs, names);
    }

    private static bool IsCompactionSummaryText(string text) =>
        !string.IsNullOrWhiteSpace(text) &&
        text.TrimStart().StartsWith(CompactionSummaryPrefix, StringComparison.Ordinal);

    private static string? ExtractCompactionLabel(string text)
    {
        var trimmed = text.TrimStart();
        var endBracket = trimmed.IndexOf(']');
        if (endBracket <= CompactionSummaryPrefix.Length)
            return null;

        var header = trimmed[CompactionSummaryPrefix.Length..endBracket].Trim();
        header = header.TrimStart('—', '–', '-', ':').Trim();
        return string.IsNullOrWhiteSpace(header) ? null : SanitizeSingleLine(header);
    }

    private static string? FormatResultPayload(object? result) => result switch
    {
        null => null,
        string s => s,
        JsonElement je => je.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => je.GetString(),
            _ => je.GetRawText(),
        },
        _ => result.ToString(),
    };

    private static bool IsErrorPayload(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var trimmed = text.TrimStart();
        return trimmed.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Error ", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryGetStringArg(IReadOnlyDictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var value) || value is null)
            return null;

        return value switch
        {
            string s => s,
            JsonElement je => je.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.String => je.GetString(),
                _ => je.GetRawText(),
            },
            _ => value.ToString(),
        };
    }

    private static bool TryParseIntArg(IReadOnlyDictionary<string, object?> args, string key, out int value)
    {
        value = 0;
        var raw = TryGetStringArg(args, key);
        return raw is not null &&
               int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParsePositiveLongArg(IReadOnlyDictionary<string, object?> args, string key, out long value)
    {
        value = 0;
        var raw = TryGetStringArg(args, key);
        return raw is not null &&
               long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
               value > 0;
    }

    private static int EstimateMarkdownRows(string markdown, int width)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return 0;

        var usableWidth = Math.Max(20, width - 2);
        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd();
        var lines = normalized.Split('\n');
        var total = 0;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                total += 1;
                continue;
            }

            var cellWidth = ToolDisplayFormatters.CellWidth(line);
            total += Math.Max(1, (cellWidth + usableWidth - 1) / usableWidth);
            if (trimmed.StartsWith('#') || trimmed.StartsWith("```", StringComparison.Ordinal))
                total += 1;
        }

        return Math.Max(1, total);
    }

    /// <summary>Strips terminal control sequences, C0/C1 controls, and bidi overrides while preserving newlines.</summary>
    internal static string SanitizeMultiline(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var sanitized = TerminalSanitizer.SanitizePresentationText(normalized);
        return sanitized.Replace("\t", "    ", StringComparison.Ordinal);
    }

    private static FormattedToolCall FormatSshToolCall(ReplayToolStep step, string label, int width)
    {
        var args = step.Arguments;
        var host = string.Empty;
        var outcome = string.Empty;
        var code = string.Empty;
        var hasEnvelope = step.HasUniqueCallIdMatch && !step.HasException &&
            TryParseSshEnvelope(step.ResultText, step.Name, out host, out outcome, out code);

        string glyph;
        string statusMarkup;
        string rightPlain;
        string rightMarkup;

        if (step.HasException)
        {
            glyph = "✗";
            statusMarkup = "[red]✗[/]";
            rightPlain = "error";
            rightMarkup = "[red]error[/]";
        }
        else if (!hasEnvelope)
        {
            glyph = "?";
            statusMarkup = "[dim]?[/]";
            rightPlain = "outcome unknown";
            rightMarkup = "[dim]outcome unknown[/]";
        }
        else
        {
            (glyph, statusMarkup, rightPlain, rightMarkup) = MapSshEnvelopeOutcome(outcome, code);
        }

        if (step.Name == "ssh_exec")
        {
            var command = SanitizeSingleLine(TryGetStringArg(args, "command"));
            string? secondLineMarkup = null;
            if (!string.IsNullOrWhiteSpace(command))
            {
                var commandWidth = Math.Max(20, width - 14);
                var clipped = ToolDisplayFormatters.Clip(command, commandWidth);
                secondLineMarkup = "     [dim]" + clipped + "[/]";
            }

            var subjectText = hasEnvelope && !string.IsNullOrWhiteSpace(host) ? host : "ssh";
            return new FormattedToolCall(
                statusMarkup,
                glyph,
                label,
                CompactSubject.Plain(subjectText),
                rightPlain,
                rightMarkup,
                secondLineMarkup);
        }

        if (step.Name is "ssh_upload" or "ssh_download")
        {
            var lp = SanitizeSingleLine(TryGetStringArg(args, "localPath"));
            var rp = SanitizeSingleLine(TryGetStringArg(args, "remotePath"));
            var transferSubject = step.Name == "ssh_upload"
                ? (!string.IsNullOrEmpty(lp) && !string.IsNullOrEmpty(rp) ? $"{lp} -> {rp}" : lp ?? rp)
                : (!string.IsNullOrEmpty(rp) && !string.IsNullOrEmpty(lp) ? $"{rp} -> {lp}" : rp ?? lp);
            return new FormattedToolCall(
                statusMarkup,
                glyph,
                label,
                CompactSubject.RemotePath(transferSubject),
                rightPlain,
                rightMarkup,
                SecondLineMarkup: null);
        }

        var pathSubject = step.Name == "ssh_list_dir"
            ? CompactSubject.RemotePath(SanitizeSingleLine(TryGetStringArg(args, "path")) ?? ".")
            : CompactSubject.RemotePath(SanitizeSingleLine(TryGetStringArg(args, "path")));

        return new FormattedToolCall(
            statusMarkup,
            glyph,
            label,
            pathSubject,
            rightPlain,
            rightMarkup,
            SecondLineMarkup: null);
    }

    private static (string Glyph, string StatusMarkup, string RightPlain, string RightMarkup) MapSshEnvelopeOutcome(
        string outcome, string code)
    {
        return outcome switch
        {
            "ok" => ("✓", "[green]✓[/]", string.Empty, string.Empty),
            "created" or "written" or "edited" or "noop" or "uploaded" or "downloaded" => ("✓", "[green]✓[/]", outcome, $"[green]{Markup.Escape(outcome)}[/]"),
            "exited" when code == "0" => ("✓", "[green]✓[/]", "exit 0", "[green]exit 0[/]"),
            "exited" when int.TryParse(code, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exitCode) =>
                ("✗", "[red]✗[/]", $"exit {exitCode}", $"[red]exit {exitCode}[/]"),
            "timed_out" => ("✗", "[red]✗[/]", "timed out", "[red]timed out[/]"),
            "cancelled" => ("✗", "[yellow]✗[/]", "cancelled", "[yellow]cancelled[/]"),
            "transport_lost" => ("✗", "[red]✗[/]", "transport lost", "[red]transport lost[/]"),
            "unknown_exit" or "unknown_exit_status" => ("✗", "[yellow]✗[/]", "exit ?", "[yellow]exit ?[/]"),
            "refused" => ("✗", "[yellow]✗[/]", "refused", "[yellow]refused[/]"),
            "error" => ("✗", "[red]✗[/]", "error", "[red]error[/]"),
            _ => ("?", "[dim]?[/]", "outcome unknown", "[dim]outcome unknown[/]"),
        };
    }

    private static bool TryParseSshEnvelope(
        string? resultText,
        string expectedToolName,
        out string host,
        out string outcome,
        out string code)
    {
        host = string.Empty;
        outcome = string.Empty;
        code = string.Empty;
        if (string.IsNullOrWhiteSpace(resultText))
            return false;

        var firstLine = resultText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', 2)[0];
        var match = SshEnvelopePattern().Match(firstLine);
        if (!match.Success)
            return false;

        var tool = match.Groups[1].Value;
        if (!string.Equals(tool, expectedToolName, StringComparison.Ordinal))
            return false;

        host = TerminalSanitizer.SanitizeSingleLine(match.Groups[2].Value, 96);
        outcome = TerminalSanitizer.SanitizeSingleLine(match.Groups[3].Value, 32);
        code = TerminalSanitizer.SanitizeSingleLine(match.Groups[4].Value, 16);
        return true;
    }

    [GeneratedRegex(@"^\[SHARPCODER_SSH v1 tool=([^\s\]]+) host=([^\s\]]+) outcome=([^\s\]]+) code=([^\s\]]+)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex SshEnvelopePattern();

    private static string? SanitizeSingleLine(string? text)
    {
        if (text is null)
            return null;
        var multi = SanitizeMultiline(text);
        var firstLine = multi.Split('\n', 2)[0];
        return firstLine.Trim();
    }

    private static void WrapLine(string line, int maxWidth, List<string> output)
    {
        if (line.Length == 0)
        {
            output.Add(string.Empty);
            return;
        }

        var remaining = line;
        while (ToolDisplayFormatters.CellWidth(remaining) > maxWidth)
        {
            var splitIndex = FindWrapSplitIndex(remaining, maxWidth);
            var chunk = remaining[..splitIndex].TrimEnd();
            output.Add(chunk);
            remaining = remaining[splitIndex..].TrimStart();
            if (remaining.Length == 0)
                return;
        }

        output.Add(remaining);
    }

    private static int FindWrapSplitIndex(string text, int maxWidth)
    {
        var width = 0;
        var lastSpace = -1;
        var i = 0;
        while (i < text.Length)
        {
            var chWidth = text[i].GetCellWidth();
            if (width + chWidth > maxWidth)
                break;

            if (text[i] == ' ')
                lastSpace = i;

            width += chWidth;
            i++;
        }

        if (i == 0)
            return 1; // Guarantee forward progress even for a wide char on a tiny width.

        // Prefer breaking at whitespace when it keeps at least half the line filled.
        if (lastSpace > 0 && lastSpace >= i / 2)
            return lastSpace;

        return i;
    }

    private static string ClipToWidth(string text, int maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0)
            return string.Empty;
        if (ToolDisplayFormatters.CellWidth(text) <= maxWidth)
            return text;

        var budget = Math.Max(1, maxWidth - 1);
        var width = 0;
        var i = 0;
        while (i < text.Length)
        {
            var cw = text[i].GetCellWidth();
            if (width + cw > budget)
                break;
            width += cw;
            i++;
        }

        return text[..i] + "…";
    }

    [GeneratedRegex(@"---\s*EXIT CODE:\s*(-?\d+)\s*---", RegexOptions.CultureInvariant)]
    private static partial Regex ExitCodePattern();
}
