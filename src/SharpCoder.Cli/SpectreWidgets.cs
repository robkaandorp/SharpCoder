using System.Text;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace SharpCoder.Cli;

/// <summary>
/// Central adapters that keep every CLI write on a Spectre.Console <see cref="IRenderable"/>.
/// Tables, panels, rules, markdown, plain text and markup all use the injected console's render
/// pipeline. Raw terminal frames are also renderables: an ANSI-capable host receives the frame
/// verbatim, while a genuinely non-ANSI host receives a plain segment with escape sequences
/// removed. Plain diagnostics use a dedicated no-ANSI console over stderr so piped stdout
/// stays byte-pure.
///
/// High-level <c>AnsiConsole.Ask</c>/<c>Confirm</c>/<c>Prompt</c> helpers are intentionally
/// not used: they redraw their own prompt, reprompt on invalid answers, and cannot preserve
/// the REPL's piped-stdin/EOF behavior or its custom ANSI input row. Single-key prompts use
/// <see cref="IAnsiConsoleInput"/> directly instead.
/// </summary>
internal static class SpectreWidgets
{
    /// <summary>Creates a plain, non-interactive widget console over an arbitrary text writer.</summary>
    public static IAnsiConsole CreatePlainTextConsole(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new PlainTextOutput(writer),
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            EnvironmentVariables = new Dictionary<string, string>(),
        });
        // Diagnostic lines must not wrap even when the host has a narrow terminal.
        console.Profile.Width = 4096;
        return console;
    }

    /// <summary>Writes one renderable widget.</summary>
    public static void WriteWidget(IAnsiConsole console, IRenderable renderable)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(renderable);
        console.Write(renderable);
    }

    /// <summary>Writes one renderable widget followed by a line-break widget.</summary>
    public static void WriteWidgetLine(IAnsiConsole console, IRenderable renderable)
    {
        WriteWidget(console, renderable);
        WriteBlankLine(console);
    }

    /// <summary>Writes a blank line as a <see cref="Text"/> widget.</summary>
    public static void WriteBlankLine(IAnsiConsole console)
    {
        ArgumentNullException.ThrowIfNull(console);
        console.Write(Text.NewLine);
    }

    /// <summary>Writes literal text without interpreting Spectre markup.</summary>
    public static void WriteText(IAnsiConsole console, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        WriteWidget(console, new Text(text, Style.Plain));
    }

    /// <summary>Writes literal text as a widget followed by one line break.</summary>
    public static void WriteTextLine(IAnsiConsole console, string text)
    {
        WriteText(console, text);
        WriteBlankLine(console);
    }

    /// <summary>Writes literal, unstyled text as a widget, escaping any Spectre markup.</summary>
    public static void WritePlainLine(IAnsiConsole console, string text) =>
        WriteMarkupLine(console, Markup.Escape(text));

    /// <summary>Writes a markup renderable without adding a line break.</summary>
    public static void WriteMarkup(IAnsiConsole console, string markup) =>
        WriteWidget(console, new Markup(markup));

    /// <summary>Writes a markup renderable followed by one line break.</summary>
    public static void WriteMarkupLine(IAnsiConsole console, string markup)
    {
        WriteMarkup(console, markup);
        WriteBlankLine(console);
    }

    /// <summary>
    /// Writes an exact terminal frame through a widget. Control bytes remain intact on
    /// ANSI-capable hosts; genuinely non-ANSI hosts receive the frame with CSI escape sequences
    /// stripped. A normal segment, rather than a control-code segment, avoids Spectre's CRLF
    /// normalization and keeps one-line carriage-return repaints byte-exact.
    /// </summary>
    public static void WriteRaw(IAnsiConsole console, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        WriteWidget(console, new RawOutput(text, stripControlSequences: !console.Profile.Capabilities.Ansi));
        console.Profile.Out.Writer.Flush();
    }

    private sealed class PlainTextOutput(TextWriter writer) : IAnsiConsoleOutput
    {
        public TextWriter Writer => writer;

        public bool IsTerminal => false;

        public int Width => 4096;

        public int Height => 1;

        public void SetEncoding(Encoding encoding)
        {
            // The original stderr writer already owns its encoding.
        }
    }

    private sealed class RawOutput(string text, bool stripControlSequences) : IRenderable
    {
        public Measurement Measure(RenderOptions options, int maxWidth) => new(0, 0);

        public IEnumerable<Segment> Render(RenderOptions options, int maxWidth) =>
            [new Segment(stripControlSequences ? StripControlSequences(text) : text)];
    }

    /// <summary>Removes CSI escape sequences while preserving visible text and terminal framing.</summary>
    private static string StripControlSequences(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '[')
            {
                i += 2;
                while (i < text.Length && !IsCsiFinalByte(text[i]))
                    i++;
                // The loop's own increment skips the final byte when one was present.
                continue;
            }

            result.Append(text[i]);
        }
        return result.ToString();
    }

    private static bool IsCsiFinalByte(char value) => value is >= '@' and <= '~';
}
