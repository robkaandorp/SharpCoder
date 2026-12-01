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
            : facts?.Refused == true
                ? ("[yellow]refused[/]", "refused")
                : facts?.ExitCode is { } code
                    ? (code == 0 ? "[green]exit 0[/]" : $"[red]exit {code}[/]", $"exit {code}")
                    : ("[dim]exit ?[/]", "exit ?");
        var glyph = Markup.Remove(status).Trim();
        var glyphAnsi = CompactLineLayout.PlainAnsi(status);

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
        var statusMarkup = "[yellow]" + Markup.Escape(glyph) + "[/]";
        return BuildLayout(
            glyph,
            "Bash",
            CompactSubject.Plain($"⏱ {timeout} timeout"),
            $"{elapsed} · {result}",
            $"{Markup.Escape(elapsed)} · [yellow]{Markup.Escape(result)}[/]",
            command,
            width,
            statusMarkup: statusMarkup,
            statusAnsi: CompactLineLayout.PlainAnsi(statusMarkup));
    }

    /// <summary>
    /// One measurement path for all output forms: the shared compact summary plus the indented
    /// command on the second line.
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
        var summary = CompactLineLayout.Build(
            glyph, label, subject, right, rightMarkup, width, statusMarkup, statusAnsi);
        var effectiveWidth = Math.Max(40, width);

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
            : "     \x1b[2m" + clippedCommandPlain + "\x1b[0m";
        var commandMarkup = string.IsNullOrWhiteSpace(command)
            ? string.Empty
            : "     [dim]" + clippedCommandMarkup + "[/]";

        return new Lines(
            summary.Plain,
            commandPlain,
            summary.Markup,
            commandMarkup,
            summary.Ansi,
            commandAnsi);
    }

    /// <summary>Whole seconds with no sub-second precision for the running preview.</summary>
    private static string WholeSeconds(TimeSpan value)
    {
        var seconds = value < TimeSpan.Zero ? 0L : (long)value.TotalSeconds;
        return seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + "s";
    }
}
