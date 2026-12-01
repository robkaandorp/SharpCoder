using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Regression tests for the dark-navy REPL input row. The raw output path keeps the darker
/// background and bright-white foreground active while the terminal echoes typed text. After
/// Enter, it resets those colours, clears the newly created row, and writes one blank line with
/// the default background. EOF, shutdown restoration, and plain hosts stay safe.
/// </summary>
public class UserInputLineTests
{
    private const string TrueColorDarkNavy = "\x1b[48;2;10;31;58m";
    private const string EightBitDarkNavy = "\x1b[48;5;17m";
    private const string BrightBlue = "\x1b[44m";
    private const string BrightGreenPrompt = "\x1b[92m❯ ";
    private const string BrightWhiteText = "\x1b[97m";
    private const string Reset = "\x1b[0m";
    private const string EraseToEndOfLine = "\x1b[0K";
    // Spectre renders line breaks as Environment.NewLine (CRLF on Windows, LF on Linux),
    // so the expected blank separator must not be hard-coded to Windows CRLF.
    private static readonly string ReplInputBlankLine = Environment.NewLine;
    private const string ClearSubmittedLine = Reset + EraseToEndOfLine;
    private static readonly string SubmittedLineSeparator = ClearSubmittedLine + ReplInputBlankLine;

    private static TestConsole InteractiveConsole(
        int width = 100,
        ColorSystem colorSystem = ColorSystem.TrueColor)
    {
        var console = TestConsoleFactory.Create(width);
        console.EmitAnsiSequences = true;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        console.Colors(colorSystem);
        return console;
    }

    private static ConsoleUi Ui(TestConsole console, MarkdownMode mode = MarkdownMode.Live) => new()
    {
        MarkdownMode = mode,
        RenderConsole = console,
        EnableCursorVisibility = false,
    };

    [Fact]
    public void WriteReplPrompt_TrueColorConsole_UsesDarkNavyAndBrightWhiteForTypedInput()
    {
        var console = InteractiveConsole(width: 40, colorSystem: ColorSystem.TrueColor);
        var ui = Ui(console);

        ui.WriteReplPrompt();
        var output = console.Output;

        Assert.True(output.Contains(TrueColorDarkNavy, StringComparison.Ordinal));
        Assert.Equal(-1, output.IndexOf(BrightBlue, StringComparison.Ordinal));
        Assert.Contains(new string(' ', 39), output); // width - 1, avoiding a deferred wrap
        Assert.Contains(BrightGreenPrompt, output);
        Assert.Contains("\r", output);
        Assert.DoesNotContain('\n', output);
        Assert.EndsWith(Reset + TrueColorDarkNavy + BrightWhiteText,
            output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ColorSystem.EightBit)]
    [InlineData(ColorSystem.Standard)]
    public void WriteReplPrompt_EightBitOrStandardConsole_Uses256ColorDarkNavy(ColorSystem colorSystem)
    {
        var console = InteractiveConsole(width: 40, colorSystem: colorSystem);
        var ui = Ui(console);

        ui.WriteReplPrompt();
        var output = console.Output;

        Assert.True(output.Contains(EightBitDarkNavy, StringComparison.Ordinal));
        Assert.Equal(-1, output.IndexOf(BrightBlue, StringComparison.Ordinal));
        Assert.EndsWith(Reset + EightBitDarkNavy + BrightWhiteText,
            output, StringComparison.Ordinal);
    }

    [Fact]
    public void EndReplInput_SubmittedLine_ClearsEchoedRowAndAddsBlankLineExactlyOnce()
    {
        var console = InteractiveConsole();
        var ui = Ui(console);

        ui.WriteReplPrompt();
        var beforeEnd = console.Output.Length;
        ui.EndReplInput(lineSubmitted: true);

        var separator = console.Output[beforeEnd..];
        Assert.Equal(SubmittedLineSeparator, separator);
        Assert.EndsWith(ReplInputBlankLine, separator, StringComparison.Ordinal);
        Assert.Equal(-1, separator.IndexOf(TrueColorDarkNavy, StringComparison.Ordinal));
        Assert.Equal(-1, separator.IndexOf(EightBitDarkNavy, StringComparison.Ordinal));

        var afterFirstEnd = console.Output.Length;
        ui.EndReplInput(lineSubmitted: true);
        Assert.Equal(afterFirstEnd, console.Output.Length);
    }

    [Fact]
    public void EndReplInput_EndOfInput_ClearsEchoedRowWithoutAddingBlankLine()
    {
        var console = InteractiveConsole();
        var ui = Ui(console);

        ui.WriteReplPrompt();
        var beforeEnd = console.Output.Length;
        ui.EndReplInput(lineSubmitted: false);

        var reset = console.Output[beforeEnd..];
        Assert.Equal(ClearSubmittedLine, reset);
        Assert.DoesNotContain('\n', reset);
    }

    [Fact]
    public void RestoreCursor_ResetsBackgroundWithoutErasingPartiallyTypedLine()
    {
        var console = InteractiveConsole();
        var ui = Ui(console);

        ui.WriteReplPrompt();
        var beforeRestore = console.Output.Length;
        ui.RestoreCursor();

        var reset = console.Output[beforeRestore..];
        Assert.Equal(Reset, reset);
        Assert.DoesNotContain('\n', reset);
        Assert.Equal(-1, console.Output.IndexOf(EraseToEndOfLine, StringComparison.Ordinal));
    }

    [Fact]
    public void EndReplInput_WithoutStyledPrompt_WritesNoAnsi()
    {
        var console = InteractiveConsole();
        var ui = Ui(console);

        ui.EndReplInput(lineSubmitted: true);

        Assert.Empty(console.Output);
    }

    [Fact]
    public void EndReplInput_RawMode_LeavesPlainPrompt()
    {
        var console = InteractiveConsole();
        var ui = Ui(console, MarkdownMode.Raw);

        ui.WriteReplPrompt();
        ui.EndReplInput(lineSubmitted: true);

        Assert.Equal("❯ ", console.Output);
        Assert.DoesNotContain('\u001B', console.Output);
        Assert.DoesNotContain('\n', console.Output);
    }

    [Fact]
    public void EndReplInput_NonInteractiveConsole_LeavesPlainPrompt()
    {
        var console = TestConsoleFactory.Create(width: 100);
        var ui = Ui(console);

        ui.WriteReplPrompt();
        ui.EndReplInput(lineSubmitted: true);

        Assert.Equal("❯ ", console.Output);
        Assert.DoesNotContain('\u001B', console.Output);
        Assert.DoesNotContain('\n', console.Output);
    }

    [Fact]
    public void WriteReplPrompt_RawMode_WritesPlainPrompt()
    {
        var console = InteractiveConsole();
        var ui = Ui(console, MarkdownMode.Raw);

        ui.WriteReplPrompt();

        Assert.Equal("❯ ", console.Output);
        Assert.DoesNotContain('\u001B', console.Output);
    }

    [Fact]
    public void WriteReplPrompt_NonInteractiveConsole_WritesPlainPrompt()
    {
        var console = TestConsoleFactory.Create(width: 100);
        var ui = Ui(console);

        ui.WriteReplPrompt();

        Assert.Equal("❯ ", console.Output);
        Assert.DoesNotContain('\u001B', console.Output);
    }

    [Fact]
    public void WriteReplPrompt_NoColorOrAnsiConsole_WritesPlainPrompt()
    {
        var noColors = InteractiveConsole();
        noColors.Colors(ColorSystem.NoColors);
        var noColorUi = Ui(noColors);
        noColorUi.WriteReplPrompt();
        Assert.Equal("❯ ", noColors.Output);
        Assert.DoesNotContain('\u001B', noColors.Output);

        var noAnsi = InteractiveConsole();
        noAnsi.Profile.Capabilities.Ansi = false;
        var noAnsiUi = Ui(noAnsi);
        noAnsiUi.WriteReplPrompt();
        Assert.Equal("❯ ", noAnsi.Output);
        Assert.DoesNotContain('\u001B', noAnsi.Output);
    }
}
