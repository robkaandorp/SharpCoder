using SharpCoder;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Unit tests for the two-row in-flight Bash preview and its final compact rendering. Each test
/// drives <see cref="TurnStatusIndicator.Tick"/> / <see cref="StructuredToolCallRenderer"/>
/// directly with a fake clock: no stream loop, heartbeat, timer, or blocking prompt is involved.
/// Stream ordering and authorization resumption are covered by the dispatcher and explicit
/// component smoke tests.
/// </summary>
public class BashTwoLineStatusTests
{
    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    }

    /// <summary>Mimics the production terminal profile: interactive, ANSI, true color.</summary>
    private static TestConsole InteractiveConsole(int width = 100)
    {
        var console = TestConsoleFactory.Create(width);
        console.EmitAnsiSequences = true;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        console.Colors(ColorSystem.TrueColor);
        return console;
    }

    private static ToolCallUpdate BashStarted(string command = "sleep 10", long? timeoutMs = null) =>
        new()
        {
            Name = "execute_bash_command",
            CallId = "bash-1",
            Arguments = timeoutMs is { } ms
                ? new Dictionary<string, object?> { ["command"] = command, ["timeout_ms"] = ms }
                : new Dictionary<string, object?> { ["command"] = command },
        };

    private static ToolCallUpdate BashFinished(
        string command = "sleep 10",
        long timeoutMs = 120000,
        bool timeoutIsDefault = true,
        int? exitCode = 0,
        bool timedOut = false,
        bool isError = false,
        int elapsedMs = 1400) =>
        new()
        {
            Name = "execute_bash_command",
            CallId = "bash-1",
            Arguments = new Dictionary<string, object?> { ["command"] = command },
            Result = "ok",
            IsError = isError,
            Elapsed = TimeSpan.FromMilliseconds(elapsedMs),
            Facts = new ToolCallFacts
            {
                TimeoutMs = timeoutMs,
                TimeoutIsDefault = timeoutIsDefault,
                ExitCode = exitCode,
                TimedOut = timedOut,
            },
        };

    [Fact]
    public void Busy_ReservesTwoAlignedRowsAndRepaintsWithoutAddingLines()
    {
        var console = InteractiveConsole();
        var clock = new FakeClock();
        var status = Status(console, clock);

        status.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 120000, true));
        var initial = console.Output;
        for (var i = 0; i < 10; i++)
        {
            clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
            status.Tick();
        }
        var afterTicks = console.Output;

        Assert.Equal(1, CountOccurrences(initial, "\n"));
        Assert.Equal(1, CountOccurrences(afterTicks, "\n"));
        Assert.Contains("Bash", initial);
        Assert.Contains("2m (default) timeout", initial);
        Assert.Contains("running", initial);
        Assert.Contains("sleep 10", initial);
        Assert.Contains("⠋", initial);
        Assert.Contains("⠋", afterTicks);
        Assert.Contains("⠙", afterTicks);
        var rows = initial.Split('\n');
        Assert.Equal(2, rows.Length);
        // The raw writer includes the ESC[K erase sequence; strip control codes before measuring.
        Assert.All(rows, row => Assert.True(
            ToolDisplayFormatters.CellWidth(StripCursorControls(row)) < console.Profile.Width,
            $"row exceeded width: {row}"));
    }

    [Fact]
    public void Busy_UsesWholeSecondsAndFinalResultStyling()
    {
        var console = InteractiveConsole();
        var clock = new FakeClock();
        var status = Status(console, clock);

        status.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 120000, true));
        clock.Now += TimeSpan.FromMilliseconds(1499);
        status.Tick();
        var initial = console.Output;
        status.Pause();
        var final = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, false);
        final.Finished(BashFinished());

        // The transient row has cyan/yellow/dim SGR codes like the permanent result; sub-second
        // elapsed time shows milliseconds (0ms), while >= 1s uses whole seconds without tenths.
        Assert.Contains("\x1b[38;5;11m", initial);
        Assert.Contains("\x1b[38;5;14mBash", initial);
        Assert.Contains("\x1b[2m", initial);
        Assert.Contains("0ms · ", initial);
        Assert.Contains("1s · ", initial);
        Assert.Contains("running", initial);
        Assert.DoesNotContain("1.4s", initial);
        Assert.DoesNotContain("1499ms", initial);
        Assert.Contains("✓", console.Output[initial.Length..]);
        Assert.Contains("\x1b[38;5;2m", console.Output[initial.Length..]);
        Assert.Contains("\x1b[38;5;14mBash", console.Output[initial.Length..]);
        Assert.Contains("\x1b[2m", console.Output[initial.Length..]);
    }

    [Fact]
    public void Completion_ClearsBusyRowsAndRendersFinalResultOnce()
    {
        var console = InteractiveConsole();
        var status = Status(console, new FakeClock());

        status.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 120000, true));
        var initial = console.Output;
        status.EndToolCall();
        var renderer = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, false);
        renderer.Finished(BashFinished());

        var final = console.Output[initial.Length..];
        Assert.Equal(2, CountOccurrences(final, "\x1b[2K")); // both transient rows erased without padding
        Assert.Contains("\x1b[1B", final);
        Assert.Contains("\x1b[1A", final);
        Assert.Equal(1, CountOccurrences(final, "✓"));
        Assert.Equal(1, CountOccurrences(final, "exit 0"));
        Assert.Equal(1, CountOccurrences(final, "1.4s"));
        Assert.Equal(1, CountOccurrences(final, "sleep 10"));
        Assert.DoesNotContain("running", final);
    }

    [Fact]
    public void PromptPause_ClearsBothRowsAndMutesHeartbeats()
    {
        var console = InteractiveConsole();
        var clock = new FakeClock();
        var status = Status(console, clock);

        status.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 120000, true));
        var beforePause = console.Output.Length;
        status.BeginPromptPause();
        var pausedOutput = console.Output;
        for (var i = 0; i < 10; i++)
        {
            clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
            status.Tick();
        }

        var pauseClear = pausedOutput[beforePause..];
        Assert.Equal(2, CountOccurrences(pauseClear, "\x1b[2K"));
        Assert.Contains("\x1b[1B", pauseClear);
        Assert.Contains("\x1b[1A", pauseClear);
        Assert.DoesNotContain(new string(' ', 20), pauseClear);
        Assert.Equal(pausedOutput, console.Output);

        status.EndPromptPause();
        // The first guarded call resumes immediately after "yes"/"all" is entered; it must not
        // wait up to a heartbeat before showing the colored running preview again.
        Assert.True(console.Output.Length > pausedOutput.Length);
        Assert.Contains("\x1b[38;5;11m", console.Output[pausedOutput.Length..]);
        Assert.Contains("running", console.Output[pausedOutput.Length..]);
    }

    [Fact]
    public void RawAndVerbose_FallBackToOneBoundedNoticeAndNoTwoRowRegion()
    {
        using var diagnostics = new StringWriter();
        var rawConsole = TestConsoleFactory.Create(width: 100);
        rawConsole.Profile.Capabilities.Interactive = false;
        var notices = new List<string>();
        var rawStatus = new TurnStatusIndicator(rawConsole)
        {
            InteractiveOverride = false,
            WriteToolNotice = notices.Add,
        };

        rawStatus.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 120000, true));
        rawStatus.EndToolCall();

        Assert.Equal(string.Empty, rawConsole.Output);
        Assert.Single(notices);
        Assert.Contains("execute_bash_command", notices[0]);
        Assert.DoesNotContain("running", string.Join("|", notices));
        Assert.DoesNotContain('\n', rawConsole.Output);
        _ = diagnostics; // raw-mode stderr is exercised by composition smoke tests

        var verboseConsole = TestConsoleFactory.Create(width: 100);
        var verboseRenderer = new StructuredToolCallRenderer(
            verboseConsole, ToolDisplayMode.Verbose, false, rawStatus);
        verboseRenderer.Started(BashStarted());
        Assert.Contains("running…", verboseConsole.Output);
        Assert.Contains("execute_bash_command", verboseConsole.Output);
        Assert.DoesNotContain("2m (default) timeout", verboseConsole.Output);
        Assert.Equal(1, CountOccurrences(verboseConsole.Output, "\n"));
    }

    [Fact]
    public void ExplicitTimeout_IsNotLabelledDefaultInBusyOrFinalLines()
    {
        var console = InteractiveConsole();
        var renderer = new StructuredToolCallRenderer(
            console, ToolDisplayMode.Compact, false, defaultBashTimeoutMs: 120000);

        renderer.Started(BashStarted(timeoutMs: 5000));
        var status = Status(console, new FakeClock());
        status.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 5000, false));
        status.EndToolCall();
        renderer.Finished(BashFinished(timeoutMs: 5000, timeoutIsDefault: false));

        Assert.Contains("5s timeout", console.Output);
        Assert.DoesNotContain("(default)", console.Output);
    }

    [Fact]
    public void CancellationOrIncompleteCall_ClearsBothRows()
    {
        var console = InteractiveConsole();
        var status = Status(console, new FakeClock());

        status.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 120000, true));
        var initial = console.Output.Length;
        status.Pause();
        var cleared = console.Output[initial..];

        Assert.DoesNotContain('\n', cleared);
        Assert.Equal(2, CountOccurrences(cleared, "\x1b[2K"));
        Assert.DoesNotContain(new string(' ', 20), cleared);
        Assert.Contains("\x1b[1B", cleared);
        Assert.Contains("\x1b[1A", cleared);
    }

    private static TurnStatusIndicator Status(TestConsole console, FakeClock clock) =>
        new(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
        };

    private static string StripCursorControls(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, "\x1b\\[[0-9;]*[A-Za-z]", string.Empty)
            .Replace("\r", string.Empty);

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
