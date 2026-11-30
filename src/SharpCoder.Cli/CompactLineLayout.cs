using System;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Shared two-column measurement and rendering for compact tool lines. The transient in-flight
/// previews and the permanent completed lines use this one layout so icon/label/subject stay flush
/// left and the metrics stay flush right at the terminal margin. Plain, Spectre-markup and ANSI
/// forms are all derived from the same clipped subject and gap.
/// </summary>
internal static class CompactLineLayout
{
    private const string Reset = "\x1b[0m";

    internal readonly record struct Summary(string Plain, string Markup, string Ansi);

    /// <summary>Builds the one-line summary shared by Bash and non-Bash compact tool lines.</summary>
    internal static Summary Build(
        string glyph,
        string label,
        CompactSubject subject,
        string right,
        string rightMarkup,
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

        var plain = prefixPlain + clipped.Plain + new string(' ', gap) + rightText;

        var renderedRight = rightText == right ? rightMarkup : Markup.Escape(rightText);
        var cyanLabel = "[cyan]" + Markup.Escape(label) + "[/]";
        var cyanLabelAnsi = "\x1b[96m" + Markup.Escape(label) + Reset;
        var markup = statusMarkup is null
            ? Markup.Escape(plain)
            : $"  \uD83D\uDD27 {statusMarkup} {cyanLabel}  "
                + clipped.Markup + new string(' ', gap) + renderedRight;

        var renderedRightAnsi = rightText == right ? PlainAnsi(rightMarkup) : Markup.Escape(rightText);
        var ansi = statusAnsi is null
            ? Markup.Escape(plain)
            : $"  \uD83D\uDD27 {statusAnsi} {cyanLabelAnsi}  "
                + PlainAnsi(clipped.Markup) + new string(' ', gap) + renderedRightAnsi;

        return new Summary(plain, markup, ansi);
    }

    /// <summary>
    /// Converts the small Spectre markup vocabulary used by compact lines to ANSI SGR sequences,
    /// so raw transient frames emit colors without leaving markup tags on the terminal.
    /// </summary>
    internal static string PlainAnsi(string markup) =>
        markup.Replace("[green]", "\x1b[32m", StringComparison.Ordinal)
            .Replace("[red]", "\x1b[91m", StringComparison.Ordinal)
            .Replace("[yellow]", "\x1b[93m", StringComparison.Ordinal)
            .Replace("[cyan]", "\x1b[96m", StringComparison.Ordinal)
            .Replace("[magenta]", "\x1b[95m", StringComparison.Ordinal)
            .Replace("[dim]", "\x1b[2m", StringComparison.Ordinal)
            .Replace("[bold]", "\x1b[1m", StringComparison.Ordinal)
            .Replace("[/]", Reset, StringComparison.Ordinal);

    /// <summary>Drops whole leading metric segments until the right column fits.</summary>
    internal static string TrimMetrics(string right, int maxWidth)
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
}
