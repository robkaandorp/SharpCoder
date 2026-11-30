using System.Runtime.CompilerServices;
using SharpCoder;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Component;

/// <summary>
/// Composition tests for an async prompt pausing the shared terminal status. A pending answer is
/// an awaited TCS (no blocked worker); heartbeat ticks are explicit calls through a manual port.
/// </summary>
public class PromptPauseCompositionTests
{
    private const string Hide = "\x1b[?25l";
    private const string Show = "\x1b[?25h";

    [Fact]
    public async Task InteractivePrompt_ClearsToolStatusAndMutesHeartbeat()
    {
        var console = CompositionConsole.Interactive();
        var factory = new ManualStatusHeartbeatFactory();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            HeartbeatFactory = factory,
            StatusInteractiveOverride = true,
            StatusErrorWriter = new StringWriter(),
        };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var render = ui.RenderStreamAsync(
            StructuredToolScript(gate, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        var startedOutput = console.Output;
        Assert.Contains("Read", startedOutput);
        Assert.Contains("SlowTool.cs", startedOutput);
        Assert.Contains("running", startedOutput);

        var promptConsole = CompositionConsole.Recording();
        var promptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<char?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompter = new SpectreToolConfirmationPrompter(
            promptConsole,
            ct =>
            {
                promptEntered.TrySetResult();
                return new ValueTask<char?>(answer.Task.WaitAsync(ct));
            },
            ui.BeginInteractivePromptAction,
            ui.EndInteractivePromptAction);
        var beforePrompt = console.Output.Length;
        var prompt = prompter.AskAsync(
            AuthorizationContextFactory.Create(
                "execute_bash_command", ("command", "printf '%s\n' 'HEAD' && git log -3")),
            TestContext.Current.CancellationToken);
        await promptEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var pausedOutput = console.Output;

        Assert.Contains("tool authorization: execute_bash_command", promptConsole.Output);
        Assert.True(pausedOutput.Length > beforePrompt);
        Assert.Contains("Read", startedOutput);
        Assert.Contains("SlowTool.cs", startedOutput);
        Assert.EndsWith("\r", pausedOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("read_file: src/SlowTool.cs",
            pausedOutput[beforePrompt..], StringComparison.Ordinal);

        // Proof stronger than a wall-clock wait: explicit ticks while paused paint no bytes.
        for (var i = 0; i < 20; i++)
            await factory.Heartbeat.TickAsync();
        Assert.Equal(pausedOutput, console.Output);

        answer.SetResult('y');
        await prompt.WaitAsync(TestContext.Current.CancellationToken);
        gate.SetResult();
        await render.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AuthorizationPrompt_ShowsCursorForInputAndHidesItAfterAnswer()
    {
        var console = CompositionConsole.Interactive();
        var factory = new ManualStatusHeartbeatFactory();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            HeartbeatFactory = factory,
            StatusInteractiveOverride = true,
            EnableCursorVisibility = true,
            CursorVisibilityOverride = true,
        };
        var promptConsole = CompositionConsole.Recording();
        var promptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<char?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompter = new SpectreToolConfirmationPrompter(
            promptConsole,
            ct =>
            {
                promptEntered.TrySetResult();
                return new ValueTask<char?>(answer.Task.WaitAsync(ct));
            },
            ui.BeginInteractivePromptAction,
            ui.EndInteractivePromptAction);
        var policy = new ToolAuthorizationPolicy(prompter, ToolConfirmationMode.Always);

        var render = ui.RenderStreamAsync(
            AuthorizationScript(policy, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        await promptEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Contains(Hide, console.Output);
        Assert.Contains(Show, console.Output);

        answer.SetResult('y');
        await render.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, CountOccurrences(console.Output, Hide));
        Assert.Equal(2, CountOccurrences(console.Output, Show));
    }

    private static async IAsyncEnumerable<StreamingUpdate> StructuredToolScript(
        TaskCompletionSource gate,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return StreamingUpdate.ToolStarted(StreamingScript.ReadStarted());
        await gate.Task.WaitAsync(ct);
        yield return StreamingUpdate.ToolFinished(StreamingScript.ReadFinished());
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = string.Empty });
    }

    private static async IAsyncEnumerable<StreamingUpdate> AuthorizationScript(
        ToolAuthorizationPolicy policy,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return StreamingUpdate.TextDelta("Hello");
        var context = AuthorizationContextFactory.Create(
            "execute_bash_command", ("command", "sleep 10"));
        Assert.True((await policy.AuthorizeAsync(context, ct)).IsAllowed);
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = "Hello" });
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
