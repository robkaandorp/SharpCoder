using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Regression tests for the dark-blue REPL input row. The raw output path must keep the
/// background active while the terminal echoes typed text, then reset it exactly once.
/// Raw/redirected, non-interactive, non-ANSI and no-color hosts stay plain.
/// </summary>
public class UserInputLineTests
{
    private const string DarkBlue = "\x1b[44m";
    private const string BrightGreenPrompt = "\x1b[92m❯ ";
    private const string Reset = "\x1b[0m";

    private static TestConsole InteractiveConsole(int width = 100)
    {
        var console = TestConsoleFactory.Create(width);
        console.EmitAnsiSequences = true;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        console.Colors(ColorSystem.TrueColor);
        return console;
    }

    private static ConsoleUi Ui(TestConsole console, MarkdownMode mode = MarkdownMode.Live) => new()
    {
        MarkdownMode = mode,
        RenderConsole = console,
        EnableCursorVisibility = false,
    };

    [Fact]
    public void WriteReplPrompt_InteractiveAnsi_HighlightsFullRowAndLeavesBackgroundForTypedInput()
    {
        var console = InteractiveConsole(width: 40);
        var ui = Ui(console);

        ui.WriteReplPrompt();
        var output = console.Output;

        Assert.Contains(DarkBlue, output);
        Assert.Contains(new string(' ', 39), output); // width - 1, avoiding a deferred wrap
        Assert.Contains(BrightGreenPrompt, output);
        Assert.Contains("\r", output);
        Assert.DoesNotContain('\n', output);
        Assert.True(output.EndsWith(Reset + DarkBlue, StringComparison.Ordinal),
            "The background must remain active for Console.ReadLine's echoed input.");
    }

    [Fact]
    public void EndReplInput_ResetsBackgroundExactlyOnce()
    {
        var console = InteractiveConsole();
        var ui = Ui(console);

        ui.WriteReplPrompt();
        var beforeEnd = console.Output.Length;
        ui.EndReplInput();

        Assert.Equal(Reset, console.Output[beforeEnd..]);

        var afterFirstEnd = console.Output.Length;
        ui.EndReplInput();
        Assert.Equal(afterFirstEnd, console.Output.Length);
    }

    [Fact]
    public void RestoreCursor_ResetsBackgroundAfterInterruptedInput()
    {
        var console = InteractiveConsole();
        var ui = Ui(console);

        ui.WriteReplPrompt();
        var beforeRestore = console.Output.Length;
        ui.RestoreCursor();

        Assert.Equal(Reset, console.Output[beforeRestore..]);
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
