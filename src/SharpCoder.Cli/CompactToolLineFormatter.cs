using System;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Builds the transient one-row preview for compact non-Bash tool calls. It uses the shared
/// two-column layout so the running line looks exactly like the permanent result, except for a
/// yellow spinner in place of the success glyph and <c>{elapsed} · running</c> in the right column.
/// </summary>
internal static class CompactToolLineFormatter
{
    internal readonly record struct Line(string Plain, string Markup, string Ansi);

    internal static Line Busy(TimeSpan elapsed, CompactToolStart start, int width, string spinnerGlyph)
    {
        var formatted = ToolDisplayFormatters.Elapsed(elapsed);
        var right = $"{formatted} · running";
        var rightMarkup = $"{Markup.Escape(formatted)} · [yellow]running[/]";
        var statusMarkup = "[yellow]" + Markup.Escape(spinnerGlyph) + "[/]";
        var statusAnsi = CompactLineLayout.PlainAnsi(statusMarkup);

        // Leave one cell of margin, exactly like the two-row Bash preview, so a trailing
        // carriage return cannot wrap the transient frame on a full-width terminal.
        var summary = CompactLineLayout.Build(
            spinnerGlyph,
            start.Label,
            start.Subject,
            right,
            rightMarkup,
            width - 1,
            statusMarkup,
            statusAnsi);
        return new Line(summary.Plain, summary.Markup, summary.Ansi);
    }
}
