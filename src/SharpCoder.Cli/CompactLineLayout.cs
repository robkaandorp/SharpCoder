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
    /// <remarks>
    /// This is a tokenizer, not a chain of string replacements. Dynamic content is escaped by
    /// <see cref="Markup.Escape"/> first, which turns a literal <c>[red]</c> into <c>[[red]]</c>;
    /// blindly replacing <c>[red]</c> would leave the first bracket and still emit an ANSI color
    /// sequence inside untrusted text. Escaped brackets are copied as literals and only the
    /// exact known style tags are converted.
    /// </remarks>
    internal static string PlainAnsi(string markup)
    {
        if (string.IsNullOrEmpty(markup))
            return string.Empty;

        var result = new System.Text.StringBuilder(markup.Length);
        for (var i = 0; i < markup.Length; i++)
        {
            var ch = markup[i];
            if (ch == '[' && i + 1 < markup.Length && markup[i + 1] == '[')
            {
                result.Append('[');
                i++;
                continue;
            }
            if (ch == ']' && i + 1 < markup.Length && markup[i + 1] == ']')
            {
                result.Append(']');
                i++;
                continue;
            }
            if (ch != '[')
            {
                result.Append(ch);
                continue;
            }

            var close = markup.IndexOf(']', i + 1);
            if (close < 0)
            {
                result.Append(ch);
                continue;
            }

            var tag = markup.Substring(i + 1, close - i - 1);
            var ansi = tag switch
            {
                "green" => "\x1b[32m",
                "red" => "\x1b[91m",
                "yellow" => "\x1b[93m",
                "cyan" => "\x1b[96m",
                "magenta" => "\x1b[95m",
                "dim" => "\x1b[2m",
                "bold" => "\x1b[1m",
                "/" => Reset,
                _ => null,
            };
            if (ansi is null)
            {
                // Unknown tag: copy the opening bracket literally and let the scanner continue
                // through its contents, so untrusted text can never gain an SGR sequence.
                result.Append('[');
                continue;
            }

            result.Append(ansi);
            i = close;
        }
        return result.ToString();
    }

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
