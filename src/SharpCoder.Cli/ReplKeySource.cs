using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace SharpCoder.Cli;

/// <summary>A single logical input event delivered to <see cref="InteractiveReplReader"/>.</summary>
internal readonly record struct ReplKeyEvent
{
    public ReplKeyEventKind Kind { get; init; }
    public ConsoleKeyInfo Key { get; init; }
    public string? PasteText { get; init; }

    public static ReplKeyEvent Eof => new() { Kind = ReplKeyEventKind.Eof };

    public static ReplKeyEvent FromKey(ConsoleKeyInfo key) => new()
    {
        Kind = ReplKeyEventKind.Key,
        Key = key,
    };

    public static ReplKeyEvent FromPaste(string text) => new()
    {
        Kind = ReplKeyEventKind.Paste,
        PasteText = text,
    };
}

internal enum ReplKeyEventKind
{
    Key,
    Paste,
    Eof,
}

/// <summary>Port for reading decoded key and paste events so the REPL reader is deterministic in tests.</summary>
internal interface IReplKeySource
{
    ReplKeyEvent ReadNext();
}

/// <summary>
/// Low-level raw key reader abstraction over <see cref="Console.ReadKey(bool)"/> and
/// <see cref="Console.KeyAvailable"/> so escape-sequence, bracketed-paste, and burst-paste decoding
/// can be unit-tested deterministically without a real TTY.
/// </summary>
internal interface IRawConsoleKeyReader
{
    bool KeyAvailable { get; }
    bool TryReadKey(out ConsoleKeyInfo key);
    bool WaitForKey(TimeSpan timeout);
}

/// <summary>Production <see cref="IRawConsoleKeyReader"/> backed by <see cref="System.Console"/>.</summary>
internal sealed class SystemRawConsoleKeyReader : IRawConsoleKeyReader
{
    public bool KeyAvailable
    {
        get
        {
            try
            {
                return Console.KeyAvailable;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    public bool TryReadKey(out ConsoleKeyInfo key)
    {
        try
        {
            key = Console.ReadKey(intercept: true);
            return true;
        }
        catch (InvalidOperationException)
        {
            key = default;
            return false;
        }
        catch (System.IO.EndOfStreamException)
        {
            key = default;
            return false;
        }
    }

    public bool WaitForKey(TimeSpan timeout)
    {
        if (KeyAvailable)
            return true;
        if (timeout <= TimeSpan.Zero)
            return false;

        var deadline = Environment.TickCount64 + (long)Math.Ceiling(timeout.TotalMilliseconds);
        while (Environment.TickCount64 < deadline)
        {
            Thread.Sleep(2);
            if (KeyAvailable)
                return true;
        }
        return KeyAvailable;
    }
}

/// <summary>
/// Decodes raw <see cref="ConsoleKeyInfo"/> streams into logical <see cref="ReplKeyEvent"/>s:
/// <list type="bullet">
/// <item>Bracketed paste (<c>ESC[200~</c> … <c>ESC[201~</c>), handling both Windows ConPTY
/// (<c>Escape</c> + <c>[200~</c>) and Unix .NET <c>StdInReader</c> (<c>Alt+[</c> + <c>200~</c>).</item>
/// <item>Modified CSI / CSI-u sequences (<c>Shift+Enter</c>, <c>Alt+Enter</c>, <c>Ctrl+Backspace</c>,
/// <c>Ctrl+Left/Right</c>, <c>Alt+Left/Right</c>, <c>Ctrl+Delete</c>).</item>
/// <item>Burst-paste fallback when a terminal ignores bracketed paste mode, without ever turning
/// single-line Enter-terminated input into a paste.</item>
/// </list>
/// </summary>
internal sealed class ConsoleReplKeySource : IReplKeySource
{
    internal const int MaxPasteChars = 1_048_576;
    private const int BurstSingleLinePasteThreshold = 20;

    private readonly IRawConsoleKeyReader _raw;
    private readonly TimeSpan _escapeTimeout;
    private readonly TimeSpan _pasteChunkTimeout;
    private readonly TimeSpan _burstCoalesceTimeout;

    private readonly Queue<ConsoleKeyInfo> _pendingRaw = new();
    private readonly Queue<ReplKeyEvent> _pendingEvents = new();

    public ConsoleReplKeySource(
        IRawConsoleKeyReader? raw = null,
        TimeSpan? escapeTimeout = null,
        TimeSpan? pasteChunkTimeout = null,
        TimeSpan? burstCoalesceTimeout = null)
    {
        _raw = raw ?? new SystemRawConsoleKeyReader();
        _escapeTimeout = escapeTimeout ?? TimeSpan.FromMilliseconds(25);
        _pasteChunkTimeout = pasteChunkTimeout ?? TimeSpan.FromSeconds(2);
        _burstCoalesceTimeout = burstCoalesceTimeout ?? TimeSpan.FromMilliseconds(15);
    }

    public ReplKeyEvent ReadNext()
    {
        while (true)
        {
            if (_pendingEvents.Count > 0)
                return _pendingEvents.Dequeue();

            if (!TryReadRaw(out var key))
                return ReplKeyEvent.Eof;

            // 1. Escape or Unix StdInReader's Alt+'[' fallback for unknown CSI sequences.
            if (key.Key == ConsoleKey.Escape && key.Modifiers == 0)
            {
                if (TryHandleEscapeSequence(out var escEvent))
                    return escEvent;
                continue; // Unknown escape sequence cleanly discarded.
            }

            if (key.KeyChar == '[' && key.Modifiers == ConsoleModifiers.Alt)
            {
                if (TryHandleCsiSequence(out var csiEvent))
                    return csiEvent;
                continue;
            }

            // 2. Burst-paste fallback when multiple characters are already queued.
            if (IsBurstPasteCandidate(key) && HasRawKeyAvailable())
            {
                if (TryHandleBurstPaste(key, out var burstEvent))
                    return burstEvent;
                continue;
            }

            return ReplKeyEvent.FromKey(key);
        }
    }

    private bool HasRawKeyAvailable() => _pendingRaw.Count > 0 || _raw.KeyAvailable;

    private bool TryReadRaw(out ConsoleKeyInfo key)
    {
        if (_pendingRaw.Count > 0)
        {
            key = _pendingRaw.Dequeue();
            return true;
        }
        return _raw.TryReadKey(out key);
    }

    private bool WaitForRawKey(TimeSpan timeout) =>
        _pendingRaw.Count > 0 || _raw.WaitForKey(timeout);

    private bool TryHandleEscapeSequence(out ReplKeyEvent evt)
    {
        if (!WaitForRawKey(_escapeTimeout) || !TryReadRaw(out var next))
        {
            evt = ReplKeyEvent.FromKey(new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false));
            return true;
        }

        if (next.KeyChar == '[' && next.Modifiers == 0)
            return TryHandleCsiSequence(out evt);

        // Two-byte ESC + key sequences (Alt+key on terminals that send Meta as ESC prefix).
        if (next.Key == ConsoleKey.Enter || next.KeyChar is '\r' or '\n')
        {
            evt = ReplKeyEvent.FromKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, alt: true, false));
            return true;
        }

        if (next.Key == ConsoleKey.Backspace || next.KeyChar is '\x7f' or '\b')
        {
            evt = ReplKeyEvent.FromKey(new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, alt: true, false));
            return true;
        }

        if (next.KeyChar is 'b' or 'B')
        {
            evt = ReplKeyEvent.FromKey(new ConsoleKeyInfo('b', ConsoleKey.B, false, alt: true, false));
            return true;
        }

        if (next.KeyChar is 'f' or 'F')
        {
            evt = ReplKeyEvent.FromKey(new ConsoleKeyInfo('f', ConsoleKey.F, false, alt: true, false));
            return true;
        }

        if (next.KeyChar is 'd' or 'D')
        {
            evt = ReplKeyEvent.FromKey(new ConsoleKeyInfo('d', ConsoleKey.D, false, alt: true, false));
            return true;
        }

        if (next.KeyChar is 'v' or 'V')
        {
            evt = ReplKeyEvent.FromKey(new ConsoleKeyInfo('v', ConsoleKey.V, false, alt: true, false));
            return true;
        }

        // Preserve any unrelated following key after a genuine Escape press.
        _pendingRaw.Enqueue(next);
        evt = ReplKeyEvent.FromKey(new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false));
        return true;
    }

    private bool TryHandleCsiSequence(out ReplKeyEvent evt)
    {
        var seq = new StringBuilder();
        while (seq.Length < 32 && WaitForRawKey(_escapeTimeout) && TryReadRaw(out var chKey))
        {
            var ch = chKey.KeyChar;
            if (ch == '\0')
                break;

            seq.Append(ch);
            if (ch >= '@' && ch <= '~')
                break;
        }

        var csi = seq.ToString();
        if (csi == "200~")
        {
            evt = ReadBracketedPaste();
            return true;
        }

        if (TryMapCsiKey(csi, out var mapped))
        {
            evt = ReplKeyEvent.FromKey(mapped);
            return true;
        }

        // Discard unrecognized CSI noise (including stray end-of-paste markers 201~).
        evt = default;
        return false;
    }

    private ReplKeyEvent ReadBracketedPaste()
    {
        var sb = new StringBuilder();
        while (sb.Length < MaxPasteChars)
        {
            if (!WaitForRawKey(_pasteChunkTimeout) || !TryReadRaw(out var k))
                break;

            if (k.Key == ConsoleKey.Escape && k.Modifiers == 0)
            {
                if (TryConsumeBracketedPasteEnd(prefixHasBracket: false, out var unmatched))
                    break;
                AppendUnmatchedEscape(sb, '\x1b', unmatched);
                continue;
            }

            if (k.KeyChar == '[' && k.Modifiers == ConsoleModifiers.Alt)
            {
                if (TryConsumeBracketedPasteEnd(prefixHasBracket: true, out var unmatched))
                    break;
                AppendUnmatchedEscape(sb, '[', unmatched);
                continue;
            }

            AppendRawPasteKey(sb, k);
        }

        return ReplKeyEvent.FromPaste(ReplInputBuffer.NormalizeLineEndings(sb.ToString()));
    }

    private bool TryConsumeBracketedPasteEnd(bool prefixHasBracket, out List<ConsoleKeyInfo> consumed)
    {
        consumed = [];
        ReadOnlySpan<char> expected = prefixHasBracket ? "201~" : "[201~";

        for (var i = 0; i < expected.Length; i++)
        {
            if (!WaitForRawKey(_escapeTimeout) || !TryReadRaw(out var k))
                return false;
            consumed.Add(k);
            if (k.KeyChar != expected[i])
                return false;
        }

        return true;
    }

    private static void AppendUnmatchedEscape(StringBuilder sb, char prefix, List<ConsoleKeyInfo> consumed)
    {
        if (prefix != '\x1b')
            sb.Append(prefix);
        for (var i = 0; i < consumed.Count; i++)
            AppendRawPasteKey(sb, consumed[i]);
    }

    private static void AppendRawPasteKey(StringBuilder sb, ConsoleKeyInfo k)
    {
        if (k.KeyChar == '\r' || k.KeyChar == '\n' || k.KeyChar == '\t')
        {
            sb.Append(k.KeyChar);
            return;
        }

        if (k.Key == ConsoleKey.Enter)
        {
            sb.Append('\n');
            return;
        }

        if (k.Key == ConsoleKey.Tab)
        {
            sb.Append('\t');
            return;
        }

        if (k.KeyChar != '\0' && !char.IsControl(k.KeyChar))
            sb.Append(k.KeyChar);
    }

    private bool TryHandleBurstPaste(ConsoleKeyInfo first, out ReplKeyEvent evt)
    {
        var rawKeys = new List<ConsoleKeyInfo> { first };
        var sb = new StringBuilder();
        AppendRawPasteKey(sb, first);
        var sawNewline = first.Key == ConsoleKey.Enter || first.KeyChar is '\r' or '\n';

        while (sb.Length < MaxPasteChars)
        {
            var available = HasRawKeyAvailable();
            if (!available)
            {
                // Coalesce multi-chunk clipboard pastes once we already have strong paste evidence
                // (an internal newline or a long burst), without adding latency to short typing.
                if (!sawNewline && rawKeys.Count < 8)
                    break;
                if (!WaitForRawKey(_burstCoalesceTimeout))
                    break;
            }

            if (!TryReadRaw(out var next))
                break;

            if (!IsBurstPasteChar(next))
            {
                _pendingRaw.Enqueue(next);
                break;
            }

            rawKeys.Add(next);
            AppendRawPasteKey(sb, next);
            if (next.Key == ConsoleKey.Enter || next.KeyChar is '\r' or '\n')
                sawNewline = true;
        }

        var normalized = ReplInputBuffer.NormalizeLineEndings(sb.ToString());
        var firstNewline = normalized.IndexOf('\n');
        var hasContentAfterNewline = firstNewline >= 0 && firstNewline < normalized.Length - 1;
        var isLongSingleLinePaste = firstNewline < 0 && normalized.Length > BurstSingleLinePasteThreshold;

        if (hasContentAfterNewline || isLongSingleLinePaste)
        {
            evt = ReplKeyEvent.FromPaste(normalized);
            return true;
        }

        // Fast typing or a scripted single-line Enter-terminated command (e.g. "/statusbar on\n").
        for (var i = 1; i < rawKeys.Count; i++)
            _pendingEvents.Enqueue(ReplKeyEvent.FromKey(rawKeys[i]));

        evt = ReplKeyEvent.FromKey(first);
        return true;
    }

    private static bool IsBurstPasteCandidate(ConsoleKeyInfo key) =>
        key.Modifiers is 0 or ConsoleModifiers.Shift &&
        ((key.KeyChar != '\0' && !char.IsControl(key.KeyChar)) ||
         key.Key == ConsoleKey.Tab ||
         key.KeyChar == '\t');

    private static bool IsBurstPasteChar(ConsoleKeyInfo key)
    {
        if (key.Key == ConsoleKey.Escape)
            return false;
        if (key.KeyChar == '[' && key.Modifiers == ConsoleModifiers.Alt)
            return false;
        if (key.Modifiers.HasFlag(ConsoleModifiers.Control) || key.Modifiers.HasFlag(ConsoleModifiers.Alt))
            return false;

        return key.Key == ConsoleKey.Enter ||
               key.Key == ConsoleKey.Tab ||
               key.KeyChar is '\r' or '\n' or '\t' ||
               (key.KeyChar != '\0' && !char.IsControl(key.KeyChar));
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="key"/> represents a multiline newline
    /// shortcut (<c>Shift+Enter</c>, <c>Alt+Enter</c>, <c>Ctrl+Enter</c>, or <c>Ctrl+J</c>).
    /// <c>Ctrl+J</c> sends ASCII LF (<c>'\n'</c> / <c>0x0A</c>), which Unix .NET <c>StdInReader</c>
    /// and Windows ConPTY VT frequently decode as <see cref="ConsoleKey.Enter"/> + <c>'\n'</c>
    /// (with or without <see cref="ConsoleModifiers.Control"/>), whereas physical <c>Enter</c>
    /// sends CR (<c>'\r'</c> / <c>0x0D</c>).
    /// </summary>
    internal static bool IsMultilineNewlineKey(ConsoleKeyInfo key)
    {
        var ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
        var alt = (key.Modifiers & ConsoleModifiers.Alt) != 0;
        var shift = (key.Modifiers & ConsoleModifiers.Shift) != 0;
        var isEnterKey = key.Key == ConsoleKey.Enter || (key.Key == ConsoleKey.None && key.KeyChar == '\r');

        return (isEnterKey && (shift || alt || ctrl || key.KeyChar == '\n')) ||
               (ctrl && !alt && (key.Key == ConsoleKey.J || key.KeyChar == '\n')) ||
               (!alt && key.KeyChar == '\n');
    }

    internal static bool TryMapCsiKey(string csi, out ConsoleKeyInfo key)
    {
        switch (csi)
        {
            case "13;2u":
            case "27;2;13~":
                key = new ConsoleKeyInfo('\r', ConsoleKey.Enter, shift: true, alt: false, control: false);
                return true;

            case "13;3u":
            case "27;3;13~":
                key = new ConsoleKeyInfo('\r', ConsoleKey.Enter, shift: false, alt: true, control: false);
                return true;

            case "13;5u":
            case "27;5;13~":
                key = new ConsoleKeyInfo('\n', ConsoleKey.Enter, shift: false, alt: false, control: true);
                return true;

            case "127;5u":
            case "8;5u":
            case "27;5;127~":
            case "27;5;8~":
                key = new ConsoleKeyInfo('\b', ConsoleKey.Backspace, shift: false, alt: false, control: true);
                return true;

            case "127;3u":
            case "8;3u":
                key = new ConsoleKeyInfo('\b', ConsoleKey.Backspace, shift: false, alt: true, control: false);
                return true;

            case "1;5D":
            case "5D":
                key = new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, shift: false, alt: false, control: true);
                return true;

            case "1;5C":
            case "5C":
                key = new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, shift: false, alt: false, control: true);
                return true;

            case "1;3D":
            case "3D":
                key = new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, shift: false, alt: true, control: false);
                return true;

            case "1;3C":
            case "3C":
                key = new ConsoleKeyInfo('\0', ConsoleKey.RightArrow, shift: false, alt: true, control: false);
                return true;

            case "3;5~":
                key = new ConsoleKeyInfo('\0', ConsoleKey.Delete, shift: false, alt: false, control: true);
                return true;

            case "3;3~":
                key = new ConsoleKeyInfo('\0', ConsoleKey.Delete, shift: false, alt: true, control: false);
                return true;

            default:
                key = default;
                return false;
        }
    }
}
