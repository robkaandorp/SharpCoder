using System.Buffers;
using System.Globalization;
using System.Text;

namespace SharpCoder.Cli;

/// <summary>
/// Sanitizes untrusted remote SSH strings before terminal rendering or persistence, and provides
/// unambiguous visible-escape formatting for mandatory human command-approval previews.
/// </summary>
internal static class TerminalSanitizer
{
    /// <summary>
    /// Strips C0/C1 control characters, 7-bit and 8-bit ANSI CSI/OSC/DCS/APC/PM/SOS sequences,
    /// Unicode line/paragraph separators, and Unicode bidirectional/format spoofing characters.
    /// </summary>
    public static string SanitizeForDisplay(string? text, bool preserveNewlines = false)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];

            if (c == '\x1b')
            {
                i = Skip7BitEscapeSequence(text, i);
                continue;
            }

            if (c == '\x9b') // C1 CSI
            {
                i = SkipCsiBody(text, i + 1);
                continue;
            }

            if (c is '\x90' or '\x98' or '\x9d' or '\x9e' or '\x9f') // C1 DCS / SOS / OSC / PM / APC
            {
                i = SkipControlStringBody(text, i + 1, allowBelTerminator: c == '\x9d');
                continue;
            }

            if (c is '\r' or '\n' or '\u2028' or '\u2029')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                sb.Append(preserveNewlines ? '\n' : ' ');
                i++;
                continue;
            }

            if (c == '\t')
            {
                sb.Append(' ');
                i++;
                continue;
            }

            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed) == OperationStatus.Done)
            {
                if (!IsControlOrInvisibleFormat(rune))
                    sb.Append(text, i, consumed);
                i += consumed;
            }
            else
            {
                i++;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Sanitizes to a single line and clips cleanly to at most <paramref name="maxChars"/> UTF-16
    /// code units without ever splitting a surrogate pair.
    /// </summary>
    public static string SanitizeSingleLine(string? text, int maxChars)
    {
        if (maxChars <= 0)
            return string.Empty;
        var cleaned = SanitizeForDisplay(text, preserveNewlines: false).Trim();
        if (cleaned.Length <= maxChars)
            return cleaned;
        if (maxChars == 1)
            return "…";

        var limit = maxChars - 1;
        if (limit > 0 && char.IsHighSurrogate(cleaned[limit - 1]))
            limit--;
        return string.Concat(cleaned.AsSpan(0, limit), "…");
    }

    /// <summary>
    /// Sanitizes untrusted or model-generated presentation text (including assistant Markdown
    /// deltas and replay) by removing C0/C1 controls, ANSI escape/control-string sequences,
    /// Unicode line/paragraph separators, and Unicode bidi-spoofing characters while preserving
    /// <c>\n</c>, <c>\r</c>, and <c>\t</c>.
    /// </summary>
    public static string SanitizePresentationText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        // Fast path when no control, ESC, or bidi/line-separator characters are present.
        var needsSanitize = false;
        foreach (var ch in text)
        {
            if (ch == '\x1b' || ch == '\x7f' || (ch < ' ' && ch is not ('\n' or '\r' or '\t')) ||
                (ch >= '\x80' && ch <= '\x9f') || IsBidiOrLineSeparator(ch))
            {
                needsSanitize = true;
                break;
            }
        }
        if (!needsSanitize)
            return text;

        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\x1b')
            {
                i = Skip7BitEscapeSequence(text, i);
                continue;
            }
            if (c == '\x9b')
            {
                i = SkipCsiBody(text, i + 1);
                continue;
            }
            if (c is '\x90' or '\x98' or '\x9d' or '\x9e' or '\x9f')
            {
                i = SkipControlStringBody(text, i + 1, allowBelTerminator: c == '\x9d');
                continue;
            }
            if (c is '\n' or '\r' or '\t')
            {
                sb.Append(c);
                i++;
                continue;
            }
            if (c < ' ' || c == '\x7f' || (c >= '\x80' && c <= '\x9f') || IsBidiOrLineSeparator(c))
            {
                i++;
                continue;
            }

            if (Rune.DecodeFromUtf16(text.AsSpan(i), out _, out var consumed) == OperationStatus.Done)
            {
                sb.Append(text, i, consumed);
                i += consumed;
            }
            else
            {
                i++;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Stateful delta sanitizer for raw streaming output so escape sequences split across two
    /// deltas (e.g. <c>\x1b</c> followed by <c>[31m</c>) are stripped cleanly without leaking
    /// partial fragments or altering normal prose bytes.
    /// </summary>
    internal sealed class StreamingPresentationSanitizer
    {
        private const int MaxPendingSequenceChars = 256;
        private readonly StringBuilder _pending = new();

        public string SanitizeChunk(string? chunk)
        {
            if (string.IsNullOrEmpty(chunk))
                return string.Empty;

            var input = _pending.Length > 0 ? _pending.ToString() + chunk : chunk;
            _pending.Clear();

            var tailStart = FindIncompleteSequenceTailStart(input);
            if (tailStart >= 0)
            {
                var tailLen = input.Length - tailStart;
                if (tailLen <= MaxPendingSequenceChars)
                {
                    _pending.Append(input, tailStart, tailLen);
                    input = input[..tailStart];
                }
            }

            return SanitizePresentationText(input);
        }

        public string Flush()
        {
            if (_pending.Length == 0)
                return string.Empty;
            var remaining = _pending.ToString();
            _pending.Clear();
            return SanitizePresentationText(remaining);
        }

        private static int FindIncompleteSequenceTailStart(string s)
        {
            // Scan backwards a bounded window for a dangling ESC or C1 introducer whose terminator
            // has not arrived yet.
            var startSearch = Math.Max(0, s.Length - MaxPendingSequenceChars);
            for (var i = s.Length - 1; i >= startSearch; i--)
            {
                var c = s[i];
                if (c == '\x1b')
                {
                    var end = Skip7BitEscapeSequence(s, i);
                    // Incomplete if Skip7BitEscapeSequence ran to end-of-string without seeing a
                    // valid terminator.
                    if (end >= s.Length && IsIncomplete7BitEscape(s, i))
                        return i;
                    return -1;
                }
                if (c == '\x9b')
                {
                    if (IsIncompleteCsi(s, i + 1))
                        return i;
                    return -1;
                }
                if (c is '\x90' or '\x98' or '\x9d' or '\x9e' or '\x9f')
                {
                    if (IsIncompleteControlString(s, i + 1, allowBelTerminator: c == '\x9d'))
                        return i;
                    return -1;
                }
            }
            return -1;
        }

        private static bool IsIncomplete7BitEscape(string s, int escIndex)
        {
            var i = escIndex + 1;
            if (i >= s.Length)
                return true;
            var next = s[i];
            if (next == '[')
                return IsIncompleteCsi(s, i + 1);
            if (next is ']' or 'P' or 'X' or '^' or '_')
                return IsIncompleteControlString(s, i + 1, allowBelTerminator: next == ']');
            while (i < s.Length && s[i] >= 0x20 && s[i] <= 0x2F)
                i++;
            return i >= s.Length;
        }

        private static bool IsIncompleteCsi(string s, int start)
        {
            var i = start;
            while (i < s.Length && s[i] >= 0x20 && s[i] <= 0x3F)
                i++;
            return i >= s.Length;
        }

        private static bool IsIncompleteControlString(string s, int start, bool allowBelTerminator)
        {
            var i = start;
            while (i < s.Length)
            {
                if (allowBelTerminator && s[i] == '\x07')
                    return false;
                if (s[i] == '\x9c')
                    return false;
                if (s[i] == '\x1b')
                {
                    if (i + 1 >= s.Length)
                        return true;
                    if (s[i + 1] == '\\')
                        return false;
                }
                i++;
            }
            return true;
        }
    }

    private static bool IsBidiOrLineSeparator(char c) =>
        c is '\u061c' or '\u200e' or '\u200f' or '\u2028' or '\u2029' or
            (>= '\u202a' and <= '\u202e') or (>= '\u2066' and <= '\u2069');

    /// <summary>
    /// Formats a command or argument string for mandatory human approval without silently
    /// stripping control characters. When <paramref name="text"/> contains no controls, line
    /// separators, or invisible format characters, it is returned unchanged with
    /// <paramref name="hadControlsOrBidi"/> set to <see langword="false"/>. When any such
    /// character is present, literal backslashes are escaped as <c>\\</c> and every control /
    /// invisible / line-separator character (except LF) is rendered visibly (<c>\x1b</c>,
    /// <c>\r</c>, <c>\t</c>, <c>\u202e</c>, etc.) so the preview is unambiguous and lossless.
    /// </summary>
    public static string RenderVisibleEscapes(string? text, out bool hadControlsOrBidi)
    {
        hadControlsOrBidi = false;
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        // First scan to see if any non-LF control/invisible character or invalid surrogate exists.
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\n')
            {
                i++;
                continue;
            }
            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed) != OperationStatus.Done ||
                IsControlOrInvisibleFormat(rune) ||
                rune.Value is 0x2028 or 0x2029)
            {
                hadControlsOrBidi = true;
                break;
            }
            i += consumed;
        }

        if (!hadControlsOrBidi)
            return text;

        var sb = new StringBuilder(text.Length + 16);
        i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\n')
            {
                sb.Append('\n');
                i++;
                continue;
            }

            if (c == '\\')
            {
                // Escape literal backslashes whenever visible-escape mode is active so literal
                // "\x1b" renders as "\\x1b" and is unmistakable from a real ESC byte ("\x1b").
                sb.Append("\\\\");
                i++;
                continue;
            }

            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed) == OperationStatus.Done)
            {
                if (IsControlOrInvisibleFormat(rune) || rune.Value is 0x2028 or 0x2029)
                    AppendVisibleEscape(sb, rune);
                else
                    sb.Append(text, i, consumed);
                i += consumed;
            }
            else
            {
                sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                i++;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Returns true if <paramref name="text"/> contains any C0/C1 control, Unicode line/paragraph
    /// separator, invisible format/bidi spoofing character, or lone UTF-16 surrogate.
    /// </summary>
    public static bool ContainsControlOrBidi(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        var i = 0;
        while (i < text.Length)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed) != OperationStatus.Done)
                return true;
            if (IsControlOrInvisibleFormat(rune) || rune.Value is 0x2028 or 0x2029)
                return true;
            i += consumed;
        }
        return false;
    }

    private static bool IsControlOrInvisibleFormat(Rune rune)
    {
        var v = rune.Value;
        if (v <= 0x1F || v == 0x7F || (v >= 0x80 && v <= 0x9F))
            return true;

        var cat = Rune.GetUnicodeCategory(rune);
        if (cat is UnicodeCategory.Control or UnicodeCategory.Format)
            return true;

        return false;
    }

    private static void AppendVisibleEscape(StringBuilder sb, Rune rune)
    {
        switch (rune.Value)
        {
            case '\r': sb.Append("\\r"); break;
            case '\t': sb.Append("\\t"); break;
            case '\0': sb.Append("\\0"); break;
            default:
                if (rune.Value <= 0xFF)
                    sb.Append("\\x").Append(rune.Value.ToString("x2", CultureInfo.InvariantCulture));
                else if (rune.Value <= 0xFFFF)
                    sb.Append("\\u").Append(rune.Value.ToString("x4", CultureInfo.InvariantCulture));
                else
                    sb.Append("\\U").Append(rune.Value.ToString("x8", CultureInfo.InvariantCulture));
                break;
        }
    }

    private static int Skip7BitEscapeSequence(string s, int escIndex)
    {
        var i = escIndex + 1;
        if (i >= s.Length)
            return i;

        var next = s[i];
        if (next == '[') // CSI
            return SkipCsiBody(s, i + 1);

        if (next is ']' or 'P' or 'X' or '^' or '_') // OSC / DCS / SOS / PM / APC
            return SkipControlStringBody(s, i + 1, allowBelTerminator: next == ']');

        while (i < s.Length && s[i] >= 0x20 && s[i] <= 0x2F)
            i++;
        if (i < s.Length && s[i] >= 0x30 && s[i] <= 0x7E)
            i++;
        return i;
    }

    private static int SkipControlStringBody(string s, int start, bool allowBelTerminator)
    {
        var i = start;
        while (i < s.Length)
        {
            if (allowBelTerminator && s[i] == '\x07')
                return i + 1;
            if (s[i] == '\x9c') // C1 ST
                return i + 1;
            if (s[i] == '\x1b' && i + 1 < s.Length && s[i + 1] == '\\') // 7-bit ST
                return i + 2;
            i++;
        }
        return i;
    }

    private static int SkipCsiBody(string s, int start)
    {
        var i = start;
        while (i < s.Length && s[i] >= 0x20 && s[i] <= 0x3F)
            i++;
        if (i < s.Length && s[i] >= 0x40 && s[i] <= 0x7E)
            i++;
        return i;
    }
}
