using System.Globalization;
using System.Text;

namespace SharpCoder.Cli;

/// <summary>
/// Sanitizes untrusted remote SSH strings before terminal rendering or persistence, and provides
/// lossless visible-escape formatting for mandatory human command-approval previews.
/// </summary>
internal static class TerminalSanitizer
{
    /// <summary>
    /// Strips C0/C1 control characters, ANSI CSI/OSC/DCS/APC/PM/SOS sequences, and Unicode
    /// bidirectional / directional-override spoofing characters for safe display or log previews.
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
                i = SkipAnsiEscapeSequence(text, i);
                continue;
            }

            if (c == '\x9b') // C1 CSI
            {
                i = SkipCsiBody(text, i + 1);
                continue;
            }

            if (c is '\r' or '\n')
            {
                if (preserveNewlines)
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                        i++;
                    sb.Append('\n');
                }
                else
                {
                    sb.Append(' ');
                }
                i++;
                continue;
            }

            if (c == '\t')
            {
                sb.Append(' ');
                i++;
                continue;
            }

            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed) == System.Buffers.OperationStatus.Done)
            {
                if (!IsControlOrBidi(rune))
                    sb.Append(text, i, consumed);
                i += consumed;
            }
            else
            {
                // Skip lone surrogate
                i++;
            }
        }

        return sb.ToString();
    }

    /// <summary>Sanitizes to a single line and clips cleanly to <paramref name="maxChars"/>.</summary>
    public static string SanitizeSingleLine(string? text, int maxChars)
    {
        if (maxChars <= 0)
            return string.Empty;
        var cleaned = SanitizeForDisplay(text, preserveNewlines: false).Trim();
        if (cleaned.Length <= maxChars)
            return cleaned;
        return maxChars <= 1 ? "…" : string.Concat(cleaned.AsSpan(0, maxChars - 1), "…");
    }

    /// <summary>
    /// Formats a command or argument string for mandatory human approval without silently
    /// stripping control characters: LF is preserved for multi-line layout, while CR, TAB, ESC,
    /// other C0/C1 controls, and Unicode bidi overrides are rendered visibly (for example
    /// <c>\x1b</c>, <c>\r</c>, <c>\u202e</c>) so what the user sees matches what executes.
    /// </summary>
    public static string RenderVisibleEscapes(string? text, out bool hadControlsOrBidi)
    {
        hadControlsOrBidi = false;
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\n')
            {
                sb.Append('\n');
                i++;
                continue;
            }

            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed) == System.Buffers.OperationStatus.Done)
            {
                if (IsControlOrBidi(rune))
                {
                    hadControlsOrBidi = true;
                    AppendVisibleEscape(sb, rune);
                }
                else
                {
                    sb.Append(text, i, consumed);
                }
                i += consumed;
            }
            else
            {
                hadControlsOrBidi = true;
                sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                i++;
            }
        }

        return sb.ToString();
    }

    /// <summary>Returns true if <paramref name="text"/> contains any C0/C1 control or bidi-spoofing character.</summary>
    public static bool ContainsControlOrBidi(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        var i = 0;
        while (i < text.Length)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed) != System.Buffers.OperationStatus.Done)
                return true;
            if (IsControlOrBidi(rune))
                return true;
            i += consumed;
        }
        return false;
    }

    private static bool IsControlOrBidi(Rune rune)
    {
        var v = rune.Value;
        if (v <= 0x1F || v == 0x7F || (v >= 0x80 && v <= 0x9F))
            return true;

        // Unicode bidirectional formatting / override / isolate spoofing characters
        if ((v >= 0x202A && v <= 0x202E) ||
            (v >= 0x2066 && v <= 0x2069) ||
            v is 0x200E or 0x200F or 0x061C)
            return true;

        // Zero-width / directional format characters often abused in spoofing
        if (v is 0x200B or 0x200C or 0x200D or 0xFEFF)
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

    private static int SkipAnsiEscapeSequence(string s, int escIndex)
    {
        var i = escIndex + 1;
        if (i >= s.Length)
            return i;

        var next = s[i];
        if (next == '[') // CSI: ESC [ ... final byte 0x40..0x7E
            return SkipCsiBody(s, i + 1);

        if (next is ']' or 'P' or 'X' or '^' or '_') // OSC / DCS / SOS / PM / APC terminated by BEL or ST (ESC \)
        {
            i++;
            while (i < s.Length)
            {
                if (s[i] == '\x07')
                    return i + 1;
                if (s[i] == '\x1b' && i + 1 < s.Length && s[i + 1] == '\\')
                    return i + 2;
                i++;
            }
            return i;
        }

        // Two-character or Fe/Fp/nF escape: skip intermediate bytes 0x20..0x2F and one final byte 0x30..0x7E
        while (i < s.Length && s[i] >= 0x20 && s[i] <= 0x2F)
            i++;
        if (i < s.Length && s[i] >= 0x30 && s[i] <= 0x7E)
            i++;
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
