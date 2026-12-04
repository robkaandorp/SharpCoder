using System.Runtime.CompilerServices;
using SharpCoder;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Component;

/// <summary>
/// Composition tests for the two-row Bash preview across the render loop and the async
/// authorization prompt. Every gate is an awaited TCS; no prompt blocks a thread and no test
/// waits on wall-clock time.
/// </summary>
public class BashPreviewCompositionTests
{
    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    }

    [Fact]
    public async Task Stream_BashStartAndFinishPreserveProseOrdering()
    {
        var console = CompositionConsole.Interactive();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            HeartbeatFactory = NoOpStatusHeartbeatFactory.Instance,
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
        Assert.Contains("\x1b[1A", output);
        Assert.Equal(1, CountOccurrences(output, "running"));
    }

    [Theory]
    [InlineData('y')]
    [InlineData('a')]
    public async Task FirstGuardedBashCall_RestoresColoredPreviewAfterAnswer(char answerKey)
    {
        var console = CompositionConsole.Interactive();
        var clock = new FakeClock();
        var factory = new ManualStatusHeartbeatFactory();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            HeartbeatFactory = factory,
            StatusInteractiveOverride = true,
            StatusClock = () => clock.Now,
            StatusRefreshInterval = TimeSpan.FromSeconds(1),
        };
        var promptConsole = CompositionConsole.Recording();
        var promptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<char>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompter = new SpectreToolConfirmationPrompter(
            promptConsole,
            ct =>
            {
                promptEntered.TrySetResult();
                return new ValueTask<char?>(ReadAnswer(answer, ct));
            },
            ui.BeginInteractivePromptAction,
            ui.EndInteractivePromptAction);
        var policy = new ToolAuthorizationPolicy(prompter, ToolConfirmationMode.Always);
        var context = AuthorizationContextFactory.Create(
            "execute_bash_command", ("command", "sleep 10"));

        var render = ui.RenderStreamAsync(
            AuthorizationScript(policy, context, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        await promptEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var pausedOutput = console.Output;

        Assert.Contains("tool authorization: execute_bash_command", promptConsole.Output);
        Assert.Contains("\x1b[38;5;11m", pausedOutput); // initial busy state was colored
        Assert.Contains("\x1b[2K\x1b[0m\x1b[1B\r\x1b[2K\x1b[0m\x1b[1A\r", pausedOutput); // both rows erased for the prompt

        // Explicit ticks while the prompt is open must not repaint the reserved rows.
        for (var i = 0; i < 10; i++)
        {
            clock.Now += TurnStatusIndicator.SpinnerFrameInterval;
            await factory.Heartbeat.TickAsync();
        }
        Assert.Equal(pausedOutput, console.Output);

        answer.SetResult(answerKey);
        await render.WaitAsync(TestContext.Current.CancellationToken);

        var resumed = console.Output[pausedOutput.Length..];
        Assert.Contains("\x1b[38;5;11m", resumed);
        Assert.Contains("running", resumed);
        Assert.DoesNotContain("execute_bash_command: sleep 10", resumed);
        Assert.Contains("exit 0", resumed);
    }

    private static async Task<char?> ReadAnswer(
        TaskCompletionSource<char> answer, CancellationToken ct) =>
        await answer.Task.WaitAsync(ct);

    private static ToolCallUpdate BashStarted(string command = "sleep 10") => new()
    {
        Name = "execute_bash_command",
        CallId = "bash-1",
        Arguments = new Dictionary<string, object?> { ["command"] = command },
    };

    private static ToolCallUpdate BashFinished(int elapsedMs = 1400) => new()
    {
        Name = "execute_bash_command",
        CallId = "bash-1",
        Arguments = new Dictionary<string, object?> { ["command"] = "sleep 10" },
        Result = "ok",
        Elapsed = TimeSpan.FromMilliseconds(elapsedMs),
        Facts = new ToolCallFacts
        {
            TimeoutMs = 120000,
            TimeoutIsDefault = true,
            ExitCode = 0,
            TimedOut = false,
        },
    };

    private static async IAsyncEnumerable<StreamingUpdate> AuthorizationScript(
        ToolAuthorizationPolicy policy,
        ToolAuthorizationContext context,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return StreamingUpdate.ToolStarted(BashStarted());
        var decision = await policy.AuthorizeAsync(context, ct);
        Assert.True(decision.IsAllowed);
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
