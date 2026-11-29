using System.Runtime.CompilerServices;
using SharpCoder;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public class BashTwoLineStatusTests
{
    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    }

    /// <summary>
    /// Mimics the production terminal profile. The real CLI must opt into two-row regions from
    /// these capabilities without an internal test-only switch.
    /// </summary>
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
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
        };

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
        var status = new TurnStatusIndicator(console, () => clock.Now)
        {
            InteractiveOverride = true,
        };

        status.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 120000, true));
        clock.Now += TimeSpan.FromMilliseconds(1499);
        status.Tick();
        var initial = console.Output;
        status.Pause();
        var final = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, false);
        final.Finished(BashFinished());

        // The transient row has cyan/yellow/dim SGR codes like the permanent result, and its
        // running clock never exposes milliseconds or tenths.
        Assert.Contains("\x1b[38;5;11m", initial);
        Assert.Contains("\x1b[38;5;14mBash", initial);
        Assert.Contains("\x1b[2m", initial);
        Assert.Contains("0s · ", initial);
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
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            StatusInteractiveOverride = true,
        };

        ui.StatusForTests.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 120000, true));
        var initial = console.Output;
        ui.StatusForTests.EndToolCall();
        var renderer = new StructuredToolCallRenderer(console, ToolDisplayMode.Compact, false);
        renderer.Finished(BashFinished());

        var final = console.Output[initial.Length..];
        Assert.Contains(new string(' ', 40), final); // both transient rows were erased
        Assert.Equal(1, CountOccurrences(final, "✓"));
        Assert.Equal(1, CountOccurrences(final, "exit 0"));
        Assert.Equal(1, CountOccurrences(final, "1.4s"));
        Assert.Equal(1, CountOccurrences(final, "sleep 10"));
        Assert.DoesNotContain("running", final);
    }

    [Fact]
    public async Task Stream_BashStartAndFinishPreserveProseOrdering()
    {
        var console = InteractiveConsole();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            StatusInteractiveOverride = true,
        };

        await ui.RenderStreamAsync(
            BashScript(TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        var output = console.Output;
        var before = output.LastIndexOf("Before.", StringComparison.Ordinal);
        var busy = output.IndexOf("running", StringComparison.Ordinal);
        var result = output.LastIndexOf("exit 0", StringComparison.Ordinal);
        var after = output.LastIndexOf("After.", StringComparison.Ordinal);
        Assert.True(before >= 0 && busy > before, "busy preview must follow preceding prose");
        Assert.True(result > busy, "final exit state must follow the busy preview");
        Assert.True(after > result, "following prose must follow the final tool result");
        Assert.Equal(1, CountOccurrences(StripCursorControls(output), "✓ Bash"));
        Assert.Equal(1, CountOccurrences(output, "exit 0"));
        Assert.Contains("\x1b[1A", output); // exactly the two reserved rows were repainted
        Assert.Equal(1, CountOccurrences(output, "running"));
    }

    [Theory]
    [InlineData('y')]
    [InlineData('a')]
    public async Task FirstGuardedBashCall_RestoresColoredPreviewAfterAnswer(char answerKey)
    {
        var console = InteractiveConsole();
        var clock = new FakeClock();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            StatusInteractiveOverride = true,
            StatusClock = () => clock.Now,
            StatusRefreshInterval = TimeSpan.FromSeconds(1),
        };
        var promptConsole = TestConsoleFactory.Create();
        var promptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<char>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompter = new SpectreToolConfirmationPrompter(
            promptConsole,
            ct =>
            {
                promptEntered.TrySetResult();
                return answer.Task.WaitAsync(ct).GetAwaiter().GetResult();
            },
            ui.BeginInteractivePromptAction,
            ui.EndInteractivePromptAction);
        var policy = new ToolAuthorizationPolicy(prompter, ToolConfirmationMode.Always);

        async Task AuthorizeAsync()
        {
            var decision = await BlockingPromptTestHelpers.AuthorizeOnDedicatedThreadAsync(
                policy,
                AuthorizationContext("execute_bash_command", ("command", "sleep 10")),
                TestContext.Current.CancellationToken);
            Assert.True(decision.IsAllowed);
        }

        var render = ui.RenderStreamAsync(
            AuthorizationScript(AuthorizeAsync, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        await promptEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var pausedOutput = console.Output;

        Assert.Contains("tool authorization: execute_bash_command", promptConsole.Output);
        Assert.Contains("\x1b[38;5;11m", pausedOutput); // initial spinner/running state was colored
        Assert.Contains(new string(' ', 40), pausedOutput); // both rows were erased for the prompt
        await Task.Delay(250, TestContext.Current.CancellationToken);
        Assert.Equal(pausedOutput, console.Output); // no heartbeat while the prompt is open

        answer.SetResult(answerKey);
        await render;

        var resumed = console.Output[pausedOutput.Length..];
        Assert.Contains("\x1b[38;5;11m", resumed);
        Assert.Contains("running", resumed);
        Assert.DoesNotContain("execute_bash_command: sleep 10", resumed);
        Assert.Contains("exit 0", resumed);
    }

    [Fact]
    public void PromptPause_ClearsBothRowsAndMutesHeartbeats()
    {
        var console = InteractiveConsole();
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
        };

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

        Assert.Contains(new string(' ', 40), pausedOutput[beforePause..]);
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
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Raw,
            RenderConsole = rawConsole,
            StatusErrorWriter = diagnostics,
        };
        ui.StatusForTests.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 120000, true));
        ui.StatusForTests.EndToolCall();

        Assert.Equal(string.Empty, rawConsole.Output);
        Assert.Equal(1, CountOccurrences(diagnostics.ToString(), "execute_bash_command"));
        Assert.DoesNotContain("running", diagnostics.ToString());
        Assert.DoesNotContain('\n', rawConsole.Output);

        var verboseConsole = TestConsoleFactory.Create(width: 100);
        var verboseStatus = new TurnStatusIndicator(verboseConsole)
        {
            InteractiveOverride = true,
        };
        var renderer = new StructuredToolCallRenderer(
            verboseConsole, ToolDisplayMode.Verbose, false, verboseStatus);
        renderer.Started(BashStarted());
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
        var clock = new FakeClock();
        var status = new TurnStatusIndicator(console, () => clock.Now, TimeSpan.FromSeconds(1))
        {
            InteractiveOverride = true,
        };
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
        var status = new TurnStatusIndicator(console)
        {
            InteractiveOverride = true,
        };

        status.BeginToolCall("execute_bash_command: sleep 10",
            new BashToolStart("sleep 10", 120000, true));
        var initial = console.Output.Length;
        status.Pause();
        var cleared = console.Output[initial..];

        Assert.DoesNotContain('\n', cleared);
        Assert.Contains(new string(' ', 40), cleared);
        Assert.Contains("\x1b[1B", cleared);
        Assert.Contains("\x1b[1A", cleared);
    }

    private static ToolAuthorizationContext AuthorizationContext(
        string toolName,
        params (string Name, object? Value)[] args)
    {
        var ctor = typeof(ToolAuthorizationContext).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            new[] { typeof(string), typeof(string), typeof(IReadOnlyDictionary<string, object?>) },
            modifiers: null)!;
        var dictionary = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in args)
            dictionary[name] = value;
        return (ToolAuthorizationContext)ctor.Invoke(new object?[]
        {
            toolName, "test-correlation", dictionary,
        });
    }

    private static async IAsyncEnumerable<StreamingUpdate> AuthorizationScript(
        Func<Task> authorize,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return StreamingUpdate.ToolStarted(BashStarted());
        await authorize().WaitAsync(ct);
        yield return StreamingUpdate.ToolFinished(BashFinished(elapsedMs: 10_000));
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = string.Empty });
    }

    private static async IAsyncEnumerable<StreamingUpdate> BashScript(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return StreamingUpdate.TextDelta("Before.\n");
        yield return StreamingUpdate.ToolStarted(BashStarted());
        yield return StreamingUpdate.ToolFinished(BashFinished());
        yield return StreamingUpdate.TextDelta("\nAfter.\n");
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = "After." });
    }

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
