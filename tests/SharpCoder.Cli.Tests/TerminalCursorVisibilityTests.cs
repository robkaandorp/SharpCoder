using System.Runtime.CompilerServices;
using SharpCoder;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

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
    public async Task RenderStream_HidesCursorDuringTurnAndRestoresItAfterward()
    {
        var console = InteractiveConsole();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            EnableCursorVisibility = true,
            CursorVisibilityOverride = true,
        };

        await ui.RenderStreamAsync(
            OneTextUpdate(TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        Assert.Contains(Hide, console.Output);
        Assert.Contains(Show, console.Output);
        Assert.True(console.Output.IndexOf(Hide, StringComparison.Ordinal) <
                    console.Output.IndexOf("Hello", StringComparison.Ordinal));
        Assert.True(console.Output.LastIndexOf(Show, StringComparison.Ordinal) >
                    console.Output.LastIndexOf("Hello", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RenderStream_ExceptionStillRestoresCursor()
    {
        var console = InteractiveConsole();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            EnableCursorVisibility = true,
            CursorVisibilityOverride = true,
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ui.RenderStreamAsync(
                ThrowingStream(TestContext.Current.CancellationToken),
                TestContext.Current.CancellationToken));

        Assert.Contains(Hide, console.Output);
        Assert.Contains(Show, console.Output);
    }

    [Fact]
    public void ReplInput_ShowsCursorWhileReadingAndHidesItAfterward()
    {
        var console = InteractiveConsole();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            EnableCursorVisibility = true,
            CursorVisibilityOverride = true,
        };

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
    public async Task AuthorizationPrompt_ShowsCursorForInputAndHidesItAfterAnswer()
    {
        var console = InteractiveConsole();
        var ui = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = console,
            EnableCursorVisibility = true,
            CursorVisibilityOverride = true,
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

        var render = ui.RenderStreamAsync(
            AuthorizationScript(policy, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        await promptEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Contains(Hide, console.Output);
        Assert.Contains(Show, console.Output);
        answer.SetResult('y');
        await render;

        Assert.Contains(Show, console.Output);
        Assert.Equal(2, CountOccurrences(console.Output, Hide));
        Assert.Equal(2, CountOccurrences(console.Output, Show));
    }

    [Fact]
    public async Task RawModeAndDisabledOption_EmitNoCursorControls()
    {
        using var diagnostics = new StringWriter();
        var rawConsole = InteractiveConsole();
        var rawUi = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Raw,
            RenderConsole = rawConsole,
            StatusErrorWriter = diagnostics,
            EnableCursorVisibility = true,
            CursorVisibilityOverride = true,
        };
        await rawUi.RenderStreamAsync(
            OneTextUpdate(TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        var liveConsole = InteractiveConsole();
        var disabledUi = new ConsoleUi
        {
            MarkdownMode = MarkdownMode.Live,
            RenderConsole = liveConsole,
            EnableCursorVisibility = false,
            CursorVisibilityOverride = true,
        };
        await disabledUi.RenderStreamAsync(
            OneTextUpdate(TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        Assert.DoesNotContain(Hide, rawConsole.Output);
        Assert.DoesNotContain(Show, rawConsole.Output);
        // Raw model text may be surrounded by the existing bounded spinner/status frames, but no
        // DECTCEM controls are added and the model text itself remains byte-for-byte unchanged.
        Assert.Contains("Hello", rawConsole.Output);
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

    private static TestConsole InteractiveConsole()
    {
        var console = TestConsoleFactory.Create(width: 100);
        console.EmitAnsiSequences = true;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        return console;
    }

    private static async IAsyncEnumerable<StreamingUpdate> OneTextUpdate(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return StreamingUpdate.TextDelta("Hello");
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = "Hello" });
    }

    private static async IAsyncEnumerable<StreamingUpdate> ThrowingStream(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return StreamingUpdate.TextDelta("Hello");
        throw new InvalidOperationException("stream failed");
    }

    private static async IAsyncEnumerable<StreamingUpdate> AuthorizationScript(
        ToolAuthorizationPolicy policy,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return StreamingUpdate.TextDelta("Hello");
        var context = AuthorizationContext();
        Assert.True((await BlockingPromptTestHelpers.AuthorizeOnDedicatedThreadAsync(
            policy, context, ct)).IsAllowed);
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = "Hello" });
    }

    private static ToolAuthorizationContext AuthorizationContext()
    {
        var ctor = typeof(ToolAuthorizationContext).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            new[] { typeof(string), typeof(string), typeof(IReadOnlyDictionary<string, object?>) },
            modifiers: null)!;
        return (ToolAuthorizationContext)ctor.Invoke(new object?[]
        {
            "execute_bash_command", "test-correlation",
            new Dictionary<string, object?> { ["command"] = "sleep 10" },
        });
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
