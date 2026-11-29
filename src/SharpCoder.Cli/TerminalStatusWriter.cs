using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Writes raw, one-line status frames to an <see cref="IAnsiConsole"/>'s underlying output.
///
/// <see cref="AnsiConsoleExtensions"/> renders strings through Spectre's line renderer, which
/// turns carriage returns into newlines. Spinner and status frames
/// must instead be sent verbatim so a terminal returns to column zero and repaints the same line.
/// Callers must hold their console's output lock before writing.
/// </summary>
internal static class TerminalStatusWriter
{
    /// <summary>
    /// Writes a carriage-return-prefixed frame without adding a line break. A trailing
    /// carriage return leaves the cursor at column zero for the next in-place repaint.
    /// </summary>
    public static void WriteFrame(IAnsiConsole console, string frame)
    {
        var value = frame.EndsWith('\r') ? frame : frame + "\r";
        WriteRaw(console, "\r" + value);
    }

    /// <summary>Writes one raw, already-framed status payload without adding a line break.</summary>
    public static void WriteRaw(IAnsiConsole console, string text)
    {
        var writer = console.Profile.Out.Writer;
        writer.Write(text);
        writer.Flush();
    }

    /// <summary>
    /// Erases the current frame and leaves the cursor at column zero. The next normal renderable
    /// overwrites the blank line; no line terminator is emitted here.
    /// </summary>
    public static void ClearLine(IAnsiConsole console, int length)
    {
        var writer = console.Profile.Out.Writer;
        writer.Write($"\r{new string(' ', Math.Max(1, length))}\r");
        writer.Flush();
    }
}
