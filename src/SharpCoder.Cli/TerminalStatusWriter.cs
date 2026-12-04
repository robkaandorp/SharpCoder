using System;
using System.Collections.Generic;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Writes raw status frames as <see cref="Spectre.Console.Rendering.IRenderable"/> widgets.
///
/// Ordinary string renderables go through Spectre's line renderer, which turns carriage
/// returns into newlines. Spinner and status frames must instead be sent verbatim so a terminal
/// returns to column zero and repaints the same line. <see cref="SpectreWidgets.WriteRaw"/>
/// emits a byte-preserving raw segment on ANSI-capable consoles and a stripped plain segment
/// on genuinely non-ANSI consoles.
/// Multi-row regions use a bounded cursor protocol: each operation starts at row zero,
/// writes/erases each row, and returns to row zero. Callers must hold their console's output
/// lock before writing.
/// </summary>
internal static class TerminalStatusWriter
{
    private const string EraseEntireLine = "\x1b[2K";
    private const string AnsiReset = "\x1b[0m";

    /// <summary>
    /// Writes a carriage-return-prefixed frame without adding a line break. On ANSI consoles each
    /// frame erases the line first so shrinking widths never require space padding that could wrap;
    /// a trailing carriage return leaves the cursor at column zero for the next in-place repaint.
    /// </summary>
    public static void WriteFrame(IAnsiConsole console, string frame,
        ColorSystem colorSystem = ColorSystem.Standard)
    {
        var value = frame.EndsWith('\r') ? frame[..^1] : frame;
        var prefix = console.Profile.Capabilities.Ansi ? "\r" + EraseEntireLine : "\r";
        WriteRaw(console, prefix + NormalizeAnsi(value, colorSystem) + "\r");
    }

    /// <summary>
    /// Writes one already-framed status payload through a raw-output widget without adding a
    /// line break. The widget preserves exact carriage returns on ANSI consoles and strips escape
    /// sequences on plain consoles.
    /// </summary>
    public static void WriteRaw(IAnsiConsole console, string text) =>
        SpectreWidgets.WriteRaw(console, text);

    /// <summary>Erases one frame and leaves the cursor at column zero.</summary>
    public static void ClearLine(IAnsiConsole console, int length)
    {
        // Legacy one-line frames may be used without ANSI cursor support; overwrite their widest
        // prior value with spaces and return to column zero.
        SpectreWidgets.WriteRaw(console, $"\r{new string(' ', Math.Max(1, length))}\r");
    }

    /// <summary>
    /// Reserves a bounded multi-row transient region. This is the only region operation that
    /// emits linefeeds: exactly <c>lines.Count - 1</c> to create the rows. It leaves the cursor
    /// at column zero of the region's first row.
    /// </summary>
    public static void BeginRegion(IAnsiConsole console, IReadOnlyList<string> lines,
        ColorSystem colorSystem)
    {
        if (lines.Count == 0)
            return;
        if (lines.Count == 1)
        {
            WriteFrame(console, lines[0], colorSystem);
            return;
        }

        WriteRegion(console, lines, reserveRows: true, colorSystem);
    }

    /// <summary>
    /// Repaints every row of an already-reserved region using cursor movement, without emitting
    /// another linefeed. It begins at the region's first row, erases each entire line to remove
    /// fragments from longer frames, then returns to the first row.
    /// </summary>
    public static void RepaintRegion(IAnsiConsole console, IReadOnlyList<string> lines,
        int previousWidth, ColorSystem colorSystem)
    {
        if (lines.Count == 0)
            return;
        if (lines.Count == 1)
        {
            WriteFrame(console, lines[0], colorSystem);
            return;
        }
        WriteRegion(console, lines, reserveRows: false, colorSystem);
        _ = previousWidth; // ANSI erase-entire-line makes explicit width padding unnecessary.
    }

    /// <summary>
    /// Blanks every row and leaves the cursor at column zero of the first row, ready for normal
    /// Spectre output to replace the region. It begins at the first row and emits no linefeed.
    /// ANSI consoles always use padding-free ANSI erase-entire-line and SGR reset (even when no
    /// status-bar footer is active) so shrinking terminal widths never wrap space-padding runs;
    /// only non-ANSI consoles fall back to clamped space overwriting.
    /// </summary>
    public static void ClearRegion(
        IAnsiConsole console,
        int rowCount,
        int previousWidth,
        bool eraseWithAnsi = false)
    {
        _ = eraseWithAnsi; // ANSI consoles always erase without space padding to stay resize-safe.
        var useAnsiErase = console.Profile.Capabilities.Ansi;
        var clampedWidth = Math.Max(1, Math.Min(previousWidth, Math.Max(1, console.Profile.Width - 1)));
        if (rowCount <= 1)
        {
            if (useAnsiErase)
                SpectreWidgets.WriteRaw(console, $"\r{AnsiReset}{EraseEntireLine}\r");
            else
                ClearLine(console, clampedWidth);
            return;
        }

        var blank = useAnsiErase
            ? AnsiReset
            : new string(' ', clampedWidth);
        var rows = new string[rowCount];
        Array.Fill(rows, blank);
        WriteRegion(console, rows, reserveRows: false, ColorSystem.Standard);
    }

    private static void WriteRegion(IAnsiConsole console, IReadOnlyList<string> lines,
        bool reserveRows, ColorSystem colorSystem)
    {
        var payload = string.Empty;
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0)
                payload += reserveRows ? "\n" : MoveDown(1);
            payload += "\r" + EraseEntireLine + NormalizeAnsi(lines[i], colorSystem);
        }
        // Every operation starts and ends at column zero of the region's first row. This lets a
        // repaint move down through the rows, and lets normal two-line output replace the region.
        payload += MoveUp(lines.Count - 1) + "\r";
        WriteRaw(console, payload);
    }

    /// <summary>
    /// Maps the formatter's standard-color SGR codes to the injected console's color system,
    /// and drops color codes when the console has no colors while preserving dim/reset styling.
    /// </summary>
    private static string NormalizeAnsi(string text, ColorSystem colorSystem)
    {
        if (colorSystem == ColorSystem.Standard)
            return text; // Input SGR codes already match Spectre's standard palette.
        if (colorSystem is ColorSystem.EightBit or ColorSystem.TrueColor)
        {
            return text
                .Replace("\x1b[91m", "\x1b[38;5;9m", StringComparison.Ordinal)
                .Replace("\x1b[32m", "\x1b[38;5;2m", StringComparison.Ordinal)
                .Replace("\x1b[93m", "\x1b[38;5;11m", StringComparison.Ordinal)
                .Replace("\x1b[96m", "\x1b[38;5;14m", StringComparison.Ordinal);
        }
        if (colorSystem == ColorSystem.NoColors)
        {
            return text
                .Replace("\x1b[91m", string.Empty, StringComparison.Ordinal)
                .Replace("\x1b[32m", string.Empty, StringComparison.Ordinal)
                .Replace("\x1b[93m", string.Empty, StringComparison.Ordinal)
                .Replace("\x1b[96m", string.Empty, StringComparison.Ordinal);
        }
        return text;
    }

    private static string MoveUp(int rows) =>
        rows <= 0 ? string.Empty : $"\x1b[{rows}A";

    private static string MoveDown(int rows) =>
        rows <= 0 ? string.Empty : $"\x1b[{rows}B";
}
