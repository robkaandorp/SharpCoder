using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Unit tests for cursor ownership. Each test calls one short, synchronous UI method with a
/// recording console; the composed streaming loop and interactive prompts are covered by
/// explicit component tests. No async waits, timers, or threads are used here.
/// </summary>
public class TerminalCursorVisibilityTests
{
    private const string Hide = "\x1b[?25l";
    private const string Show = "\x1b[?25h";

    [Fact]
    public void CliOptions_HideCursorIsEnabledByDefaultAndCanBeDisabled()
    {
        Assert.True(CliOptions.Parse(new[] { "run", "task" })!.HideCursor);
        Assert.False(CliOptions.Parse(new[] { "run", "--show-cursor", "task" })!.HideCursor);
        Assert.Contains("--show-cursor", CliOptions.HelpText);
    }

    [Fact]
    public void BeginCursorHiddenTurn_HidesAndReleasesCursor()
    {
        var console = InteractiveConsole();
        var ui = Ui(console);

        var acquired = ui.BeginCursorHiddenTurn();
        Assert.True(acquired);
        Assert.Equal(1, CountOccurrences(console.Output, Hide));
        ui.EndCursorHiddenTurn(acquired);
        Assert.Equal(1, CountOccurrences(console.Output, Show));
    }

    [Fact]
    public void ReplInput_ShowsCursorWhileReadingAndHidesItAfterward()
    {
        var console = InteractiveConsole();
        var ui = Ui(console);

        // A REPL prompt always starts from a visible cursor.
        ui.BeginReplInput();
        Assert.DoesNotContain(Hide, console.Output);
        Assert.DoesNotContain(Show, console.Output);
        ui.EndReplInput();

        // ReadLine has returned, so hide for the action and show it again at the next input focus.
        var acquired = ui.BeginCursorHiddenTurn();
        Assert.True(acquired);
        Assert.Contains(Hide, console.Output);
        ui.BeginReplInput();
        Assert.Contains(Show, console.Output);
        ui.EndReplInput();
        Assert.Equal(2, CountOccurrences(console.Output, Hide));
        ui.EndCursorHiddenTurn(acquired);
        Assert.Equal(2, CountOccurrences(console.Output, Show));
        ui.RestoreCursor();
        Assert.Equal(2, CountOccurrences(console.Output, Show));
    }

    [Fact]
    public void InteractivePromptCallbacks_ShowCursorForInputAndHideItAfterAnswer()
    {
        var console = InteractiveConsole();
        var ui = Ui(console);
        var acquired = ui.BeginCursorHiddenTurn();
        Assert.True(acquired);
        Assert.Contains(Hide, console.Output);

        // The prompt's synchronous pause/resume callbacks own the terminal while its async
        // key read is pending (the composed case is covered by a component smoke test).
        ui.BeginInteractivePromptAction();
        Assert.Contains(Show, console.Output);
        ui.EndInteractivePromptAction();
        Assert.Equal(2, CountOccurrences(console.Output, Hide));
        ui.EndCursorHiddenTurn(acquired);
        Assert.Equal(2, CountOccurrences(console.Output, Show));
    }

    [Fact]
    public void RawModeAndDisabledOption_EmitNoCursorControls()
    {
        var rawConsole = InteractiveConsole();
        var rawUi = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Raw,
            RenderConsole = rawConsole,
            EnableCursorVisibility = true,
            CursorVisibilityOverride = true,
        };
        Assert.False(rawUi.BeginCursorHiddenTurn());
        rawUi.RestoreCursor();

        var liveConsole = InteractiveConsole();
        var disabledUi = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = liveConsole,
            EnableCursorVisibility = false,
            CursorVisibilityOverride = true,
        };
        Assert.False(disabledUi.BeginCursorHiddenTurn());
        disabledUi.RestoreCursor();

        Assert.DoesNotContain(Hide, rawConsole.Output);
        Assert.DoesNotContain(Show, rawConsole.Output);
        Assert.DoesNotContain(Hide, liveConsole.Output);
        Assert.DoesNotContain(Show, liveConsole.Output);
    }

    [Fact]
    public void NonInteractiveConsole_EmitsNoCursorControls()
    {
        var console = TestConsoleFactory.Create();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            EnableCursorVisibility = true,
        };

        ui.BeginReplInput();
        ui.EndReplInput();
        ui.RestoreCursor();

        Assert.DoesNotContain(Hide, console.Output);
        Assert.DoesNotContain(Show, console.Output);
    }

    private static ConsoleUi Ui(TestConsole console) => new()
    {
        MarkdownMode = MarkdownMode.Live,
        RenderConsole = console,
        EnableCursorVisibility = true,
        CursorVisibilityOverride = true,
    };

    private static TestConsole InteractiveConsole()
    {
        var console = TestConsoleFactory.Create(width: 100);
        console.EmitAnsiSequences = true;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        return console;
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
