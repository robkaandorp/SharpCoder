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
    /// deltas and replay) by removing C0/C1 controls, bare <c>\r</c>, ANSI escape/control-string
    /// sequences, Unicode line/paragraph separators, and Unicode bidi-spoofing characters while
    /// normalizing <c>\r\n</c> to <c>\n</c> and preserving <c>\n</c> and <c>\t</c>.
    /// </summary>
    public static string SanitizePresentationText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        // Fast path when no control, ESC, bare CR, or bidi/line-separator characters are present.
        var needsSanitize = false;
        foreach (var ch in text)
        {
            if (ch == '\x1b' || ch == '\r' || ch == '\x7f' || (ch < ' ' && ch is not ('\n' or '\t')) ||
                (ch >= '\x80' && ch <= '\x9f') || IsBidiOrLineSeparator(ch))
            {
                needsSanitize = true;
                break;
            }
        }
        if (!needsSanitize)
            return text;

        var sanitizer = new StreamingPresentationSanitizer();
        return sanitizer.SanitizeChunk(text) + sanitizer.Flush();
    }

    /// <summary>
    /// O(1)-memory finite-state delta sanitizer for streaming output. Strips 7-bit/8-bit CSI,
    /// OSC/DCS/SOS/PM/APC control strings (of arbitrary length across arbitrary chunk boundaries
    /// without losing discard state), C0/C1 controls, bare <c>\r</c>, and Unicode bidi/line
    /// separators while normalizing <c>\r\n</c> → <c>\n</c> and preserving valid surrogate pairs.
    /// </summary>
    internal sealed class StreamingPresentationSanitizer
    {
        private enum State
        {
            Normal,
            Esc,
            EscIntermediate,
            Csi,
            ControlString,
            ControlStringEsc,
        }

        private State _state = State.Normal;
        private bool _allowBelTerminator;
        private bool _pendingCr;
        private char _pendingHighSurrogate;

        public string SanitizeChunk(string? chunk)
        {
            if (string.IsNullOrEmpty(chunk))
                return string.Empty;

            var sb = new StringBuilder(chunk.Length);
            for (var i = 0; i < chunk.Length; i++)
            {
                var c = chunk[i];

                // Resolve pending CR first: \r\n -> \n, bare \r -> dropped.
                if (_pendingCr)
                {
                    _pendingCr = false;
                    if (c == '\n')
                    {
                        sb.Append('\n');
                        continue;
                    }
                }

                // Resolve pending UTF-16 high surrogate if in Normal state.
                if (_pendingHighSurrogate != '\0')
                {
                    var hi = _pendingHighSurrogate;
                    _pendingHighSurrogate = '\0';
                    if (_state == State.Normal && char.IsLowSurrogate(c))
                    {
                        var rune = new Rune(hi, c);
                        if (!IsControlOrInvisibleFormat(rune))
                        {
                            sb.Append(hi);
                            sb.Append(c);
                        }
                        continue;
                    }
                    // Lone high surrogate dropped; fall through to process c normally.
                }

                switch (_state)
                {
                    case State.Normal:
                        ProcessNormal(c, sb);
                        break;

                    case State.Esc:
                        if (c == '[')
                        {
                            _state = State.Csi;
                        }
                        else if (c is ']' or 'P' or 'X' or '^' or '_')
                        {
                            _state = State.ControlString;
                            _allowBelTerminator = c == ']';
                        }
                        else if (c >= 0x20 && c <= 0x2F)
                        {
                            _state = State.EscIntermediate;
                        }
                        else
                        {
                            // Single final byte (or invalid char) completes the 2-byte escape.
                            _state = State.Normal;
                        }
                        break;

                    case State.EscIntermediate:
                        if (c >= 0x20 && c <= 0x2F)
                        {
                            // Stay in intermediate state.
                        }
                        else if (c >= 0x30 && c <= 0x7E)
                        {
                            _state = State.Normal;
                        }
                        else
                        {
                            _state = State.Normal;
                            ProcessNormal(c, sb);
                        }
                        break;

                    case State.Csi:
                        if (c >= 0x20 && c <= 0x3F)
                        {
                            // Parameter / intermediate byte.
                        }
                        else if (c >= 0x40 && c <= 0x7E)
                        {
                            _state = State.Normal;
                        }
                        else
                        {
                            _state = State.Normal;
                            ProcessNormal(c, sb);
                        }
                        break;

                    case State.ControlString:
                        if (_allowBelTerminator && c == '\x07')
                        {
                            _state = State.Normal;
                            _allowBelTerminator = false;
                        }
                        else if (c == '\x9c') // C1 ST
                        {
                            _state = State.Normal;
                            _allowBelTerminator = false;
                        }
                        else if (c == '\x1b')
                        {
                            _state = State.ControlStringEsc;
                        }
                        // Otherwise discard body char while remaining in ControlString indefinitely.
                        break;

                    case State.ControlStringEsc:
                        if (c == '\\')
                        {
                            _state = State.Normal;
                            _allowBelTerminator = false;
                        }
                        else if (_allowBelTerminator && c == '\x07')
                        {
                            _state = State.Normal;
                            _allowBelTerminator = false;
                        }
                        else if (c == '\x9c')
                        {
                            _state = State.Normal;
                            _allowBelTerminator = false;
                        }
                        else if (c == '\x1b')
                        {
                            // Stay in ControlStringEsc in case the next char is '\'.
                        }
                        else
                        {
                            _state = State.ControlString;
                        }
                        break;
                }
            }

            return sb.ToString();
        }

        public string Flush()
        {
            // Drop any dangling lone CR, lone high surrogate, or incomplete escape sequence.
            _pendingCr = false;
            _pendingHighSurrogate = '\0';
            _state = State.Normal;
            _allowBelTerminator = false;
            return string.Empty;
        }

        private void ProcessNormal(char c, StringBuilder sb)
        {
            if (c == '\x1b')
            {
                _state = State.Esc;
                return;
            }
            if (c == '\x9b')
            {
                _state = State.Csi;
                return;
            }
            if (c is '\x90' or '\x98' or '\x9d' or '\x9e' or '\x9f')
            {
                _state = State.ControlString;
                _allowBelTerminator = c == '\x9d';
                return;
            }
            if (c == '\r')
            {
                _pendingCr = true;
                return;
            }
            if (c is '\n' or '\t')
            {
                sb.Append(c);
                return;
            }
            if (c < ' ' || c == '\x7f' || (c >= '\x80' && c <= '\x9f') || IsBidiOrLineSeparator(c))
            {
                return;
            }
            if (char.IsHighSurrogate(c))
            {
                _pendingHighSurrogate = c;
                return;
            }
            if (char.IsLowSurrogate(c))
            {
                return;
            }

            var rune = new Rune(c);
            if (!IsControlOrInvisibleFormat(rune))
                sb.Append(c);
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
