using System;
using System.Collections.Generic;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Builds the two compact Bash lines shared by the transient in-flight preview and the
/// permanent completed result. Plain lines are used for measurement and fallback raw repaints;
/// ANSI lines carry the same colors and styling as the final Spectre-rendered result.
/// </summary>
internal static class BashToolLineFormatter
{
    private const string Reset = "\x1b[0m";

    /// <summary>The plain, visible and ANSI/visible forms of the two compact lines.</summary>
    internal readonly record struct Lines(
        string SummaryPlain,
        string CommandPlain,
        string SummaryMarkup,
        string CommandMarkup,
        string SummaryAnsi,
        string CommandAnsi);

    /// <summary>
    /// Builds a running preview. Elapsed time is truncated to whole seconds so a ticking
    /// display changes once per second rather than showing tenths or milliseconds.
    /// </summary>
    internal static Lines Busy(TimeSpan elapsed, long? timeoutMs, bool timeoutIsDefault,
        string? command, int width, string spinnerGlyph) =>
        Build(
            spinnerGlyph,
            WholeSeconds(elapsed),
            timeoutMs,
            timeoutIsDefault,
            "running",
            command,
            width - 1);

    /// <summary>Builds the completed result lines from the existing structured tool facts.</summary>
    internal static Lines Completed(
        string status,
        string label,
        ToolCallFacts? facts,
        IReadOnlyDictionary<string, object?> args,
        string elapsed,
        int width)
    {
        var timeout = facts?.TimeoutMs is { } ms
            ? ToolDisplayFormatters.Timeout(ms) + (facts.TimeoutIsDefault == true ? " (default)" : string.Empty)
            : "unknown";
        var (exitMarkup, exitPlain) = facts?.TimedOut == true
            ? ("[red]timed out[/]", "timed out")
            : facts?.ExitCode is { } code
                ? (code == 0 ? "[green]exit 0[/]" : $"[red]exit {code}[/]", $"exit {code}")
                : ("[dim]exit ?[/]", "exit ?");
        var glyph = Markup.Remove(status).Trim();
        var glyphAnsi = PlainAnsi(status);

        return BuildLayout(
            glyph,
            label,
            CompactSubject.Plain($"⏱ {timeout} timeout"),
            $"{elapsed} · {exitPlain}",
            $"{Markup.Escape(elapsed)} · {exitMarkup}",
            ToolDisplayFormatters.Argument(args, "command"),
            width,
            statusMarkup: status,
            statusAnsi: glyphAnsi);
    }

    private static Lines Build(
        string glyph,
        string elapsed,
        long? timeoutMs,
        bool timeoutIsDefault,
        string result,
        string? command,
        int width)
    {
        var timeout = timeoutMs is { } ms
            ? ToolDisplayFormatters.Timeout(ms) + (timeoutIsDefault ? " (default)" : string.Empty)
            : "unknown";
        return BuildLayout(
            glyph,
            "Bash",
            CompactSubject.Plain($"⏱ {timeout} timeout"),
            $"{elapsed} · {result}",
            $"{Markup.Escape(elapsed)} · [yellow]{Markup.Escape(result)}[/]",
            command,
            width,
            statusMarkup: "[yellow]" + Markup.Escape(glyph) + "[/]",
            statusAnsi: PlainAnsi("[yellow]" + Markup.Escape(glyph) + "[/]"));
    }

    /// <summary>
    /// One measurement path for all output forms: icon/label/subject left, metrics right at the
    /// terminal margin, then the indented command on the second line.
    /// </summary>
    private static Lines BuildLayout(
        string glyph,
        string label,
        CompactSubject subject,
        string right,
        string rightMarkup,
        string? command,
        int width,
        string? statusMarkup = null,
        string? statusAnsi = null)
    {
        var effectiveWidth = Math.Max(40, width);
        var prefixPlain = $"  \uD83D\uDD27 {glyph} {label}  ";
        var prefixWidth = ToolDisplayFormatters.CellWidth(prefixPlain);

        const int MinSubjectWidth = 12;
        var maxRightWidth = Math.Max(1, effectiveWidth - prefixWidth - MinSubjectWidth - 1);
        var rightText = TrimMetrics(right, maxRightWidth);
        var rightWidth = ToolDisplayFormatters.CellWidth(rightText);

        var budget = Math.Max(0, effectiveWidth - prefixWidth - rightWidth - 1);
        var clipped = subject.Clip(budget);
        var leftWidth = prefixWidth + ToolDisplayFormatters.CellWidth(clipped.Plain);
        var gap = Math.Max(0, effectiveWidth - leftWidth - rightWidth);

        var summaryPlain = prefixPlain + clipped.Plain + new string(' ', gap) + rightText;
        var renderedRight = rightText == right
            ? rightMarkup
            : Markup.Escape(rightText);
        var cyanLabel = "[cyan]" + Markup.Escape(label) + "[/]";
        var cyanLabelAnsi = "\x1b[96m" + Markup.Escape(label) + Reset;
        var summaryMarkup = statusMarkup is null
            ? Markup.Escape(summaryPlain)
            : $"  \uD83D\uDD27 {statusMarkup} {cyanLabel}  "
                + clipped.Markup + new string(' ', gap) + renderedRight;
        var renderedRightAnsi = rightText == right
            ? PlainAnsi(rightMarkup)
            : Markup.Escape(rightText);
        var summaryAnsi = statusAnsi is null
            ? Markup.Escape(summaryPlain)
            : $"  \uD83D\uDD27 {statusAnsi} {cyanLabelAnsi}  "
                + PlainAnsi(clipped.Markup) + new string(' ', gap) + renderedRightAnsi;

        var commandWidth = Math.Max(20, effectiveWidth - 14);
        // Clip escapes its text for Spectre markup. Keep that escaped form for MarkupLine while
        // unwrapping it once for the raw ANSI writer; both paths then show the same plain command.
        var clippedCommandMarkup = ToolDisplayFormatters.Clip(command, commandWidth);
        var clippedCommandPlain = Markup.Remove(clippedCommandMarkup);
        var commandPlain = string.IsNullOrWhiteSpace(command)
            ? string.Empty
            : "     " + clippedCommandPlain;
        var commandAnsi = string.IsNullOrWhiteSpace(command)
            ? string.Empty
            : "     \x1b[2m" + clippedCommandPlain + Reset;

        var commandMarkup = string.IsNullOrWhiteSpace(command)
            ? string.Empty
            : "     [dim]" + clippedCommandMarkup + "[/]";

        return new Lines(
            summaryPlain,
            commandPlain,
            summaryMarkup,
            commandMarkup,
            summaryAnsi,
            commandAnsi);
    }

    /// <summary>
    /// Converts the formatter's small Spectre markup vocabulary to ANSI SGR sequences, so the
    /// transient raw writer emits colors without leaving markup tags on the terminal.
    /// </summary>
    private static string PlainAnsi(string markup) =>
        markup.Replace("[green]", "\x1b[32m", StringComparison.Ordinal)
            .Replace("[red]", "\x1b[91m", StringComparison.Ordinal)
            .Replace("[yellow]", "\x1b[93m", StringComparison.Ordinal)
            .Replace("[cyan]", "\x1b[96m", StringComparison.Ordinal)
            .Replace("[dim]", "\x1b[2m", StringComparison.Ordinal)
            .Replace("[bold]", "\x1b[1m", StringComparison.Ordinal)
            .Replace("[/]", Reset, StringComparison.Ordinal);

    /// <summary>Drops whole leading metric segments until the right column fits.</summary>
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

    /// <summary>Whole seconds with no sub-second precision for the running preview.</summary>
    private static string WholeSeconds(TimeSpan value)
    {
        var seconds = value < TimeSpan.Zero ? 0L : (long)value.TotalSeconds;
        return seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + "s";
    }
}
