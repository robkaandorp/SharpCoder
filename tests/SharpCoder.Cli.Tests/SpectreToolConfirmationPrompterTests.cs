using System.Reflection;
using SharpCoder;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Unit tests for the interactive prompt. Every key read is injected and completes immediately
/// or awaits a <see cref="TaskCompletionSource"/>; no test reads stdin, blocks a thread, or waits
/// on wall-clock time.
/// </summary>
public class SpectreToolConfirmationPrompterTests
{
    private static ToolAuthorizationContext Context(params (string Name, object? Value)[] args) =>
        ContextFor("write_file", args);

    private static ToolAuthorizationContext ContextFor(
        string toolName, params (string Name, object? Value)[] args)
    {
        var ctor = typeof(ToolAuthorizationContext).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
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

    private static ValueTask<char?> Key(char? key) => new(key);

    [Fact]
    public async Task AskAsync_PausesStatusForTheWholePromptAndResumesOnExit()
    {
        var console = TestConsoleFactory.Create();
        var paused = false;
        var resumed = false;
        var duringPrompt = false;
        var prompter = new SpectreToolConfirmationPrompter(
            console,
            _ =>
            {
                duringPrompt = paused && !resumed;
                return Key(null);
            },
            () => paused = true,
            () => resumed = true);

        var answer = await prompter.AskAsync(Context(), TestContext.Current.CancellationToken);

        Assert.True(duringPrompt, "the prompt must be drawn while the status channel is paused");
        Assert.True(resumed, "the status channel must be released in finally");
        Assert.Equal(ToolConfirmationAnswer.No, answer);
    }

    [Theory]
    [InlineData('y', "Yes")]
    [InlineData('Y', "Yes")]
    [InlineData('a', "Always")]
    [InlineData('s', "Never")]
    [InlineData('n', "No")]
    [InlineData(null, "No")]
    public async Task AskAsync_MapsImmediateKeysAndEof(char? key, string expected)
    {
        var console = TestConsoleFactory.Create();
        var prompter = new SpectreToolConfirmationPrompter(console, _ => Key(key));

        var answer = await prompter.AskAsync(
            Context(("filePath", "src/a.cs")), TestContext.Current.CancellationToken);

        Assert.Equal(expected, answer.ToString());
    }

    [Fact]
    public async Task AskAsync_DoesNotPrintLiteralSpectreMarkupTags()
    {
        var console = TestConsoleFactory.Create();
        var prompter = new SpectreToolConfirmationPrompter(console, _ => Key(null));
        // The injected key reader returns EOF immediately, so the answer fails closed without
        // blocking; that is exactly the branch we want to inspect.
        var answer = await prompter.AskAsync(
            Context(("filePath", "src/a.cs"), ("content", "hello")),
            TestContext.Current.CancellationToken);

        Assert.Equal(ToolConfirmationAnswer.No, answer);
        Assert.DoesNotContain("[dim]", console.Output);
        Assert.DoesNotContain("[green]", console.Output);
        Assert.DoesNotContain("[red]", console.Output);
        Assert.DoesNotContain("[bold]", console.Output);
        Assert.DoesNotContain("[yellow]", console.Output);
        Assert.DoesNotContain("[cyan]", console.Output);
        Assert.DoesNotContain("[magenta]", console.Output);
        Assert.Contains("denied", console.Output);
    }

    [Fact]
    public async Task AskAsync_ShowsToolNameAndEscapedArguments()
    {
        var console = TestConsoleFactory.Create();
        var prompter = new SpectreToolConfirmationPrompter(console, _ => Key(null));

        await prompter.AskAsync(Context(("filePath", "src/[red]a.cs[/]")), TestContext.Current.CancellationToken);

        Assert.Contains("tool authorization: write_file", console.Output);
        Assert.Contains("Write", console.Output);
        Assert.DoesNotContain("```", console.Output);
        Assert.Contains("filePath:", console.Output);
        // Markup.Escape doubles the brackets and MarkupLine parses them back to literal
        // characters, so the argument must be visible as the original verbatim value.
        Assert.Contains("src/[red]a.cs[/]", console.Output);
        Assert.DoesNotContain("[[", console.Output);
    }

    [Fact]
    public async Task AskAsync_PendingKeyAwaitsWithoutBlockingAndResumesInFinally()
    {
        var console = TestConsoleFactory.Create();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answerKey = new TaskCompletionSource<char?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = 0;
        var resumed = 0;
        var prompter = new SpectreToolConfirmationPrompter(
            console,
            ct =>
            {
                entered.TrySetResult();
                return new ValueTask<char?>(answerKey.Task.WaitAsync(ct));
            },
            () => paused++,
            () => resumed++);

        // Start the async prompt. A pending answer occupies no thread: the test can inspect the
        // paused state and then complete the TCS that stands in for the human's keystroke.
        var prompt = prompter.AskAsync(Context(), TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(prompt.IsCompleted);
        Assert.Equal(1, paused);
        Assert.Equal(0, resumed);

        answerKey.SetResult('y');
        Assert.Equal(ToolConfirmationAnswer.Yes,
            await prompt.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, resumed);
        Assert.Contains("allowed", console.Output);
    }

    [Fact]
    public async Task AskAsync_CancellationResumesStatusInFinally()
    {
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answerKey = new TaskCompletionSource<char?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = 0;
        var prompter = new SpectreToolConfirmationPrompter(
            TestConsoleFactory.Create(),
            ct =>
            {
                entered.TrySetResult();
                return new ValueTask<char?>(answerKey.Task.WaitAsync(ct));
            },
            () => { },
            () => resumed++);

        var prompt = prompter.AskAsync(Context(), cts.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prompt);
        Assert.Equal(1, resumed);
    }

    [Fact]
    public async Task AskAsync_KeyReaderExceptionResumesStatusInFinally()
    {
        var resumed = 0;
        var prompter = new SpectreToolConfirmationPrompter(
            TestConsoleFactory.Create(),
            _ => throw new InvalidOperationException("key reader failed"),
            () => { },
            () => resumed++);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            prompter.AskAsync(Context(), TestContext.Current.CancellationToken));

        Assert.Equal(1, resumed);
    }

    [Fact]
    public async Task AskAsync_KeyReaderExceptionDoesNotCorruptPolicyState()
    {
        var policy = new ToolAuthorizationPolicy(
            new ThrowingPrompter(), ToolConfirmationMode.Always);

        // The library's ToolAuthorizationGuard turns an exception into a fail-closed refusal.
        // Here the policy must propagate the fault without latching allowAll/denyAll or leaking
        // its semaphore, so both calls fail the same way.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            policy.AuthorizeAsync(Context(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            policy.AuthorizeAsync(Context(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AskAsync_RendersFriendlyHeaderAndHighlightedBashWithoutMarkdownFences()
    {
        var console = TestConsoleFactory.Create();
        var prompter = new SpectreToolConfirmationPrompter(console, _ => Key(null));

        await prompter.AskAsync(
            ContextFor("execute_bash_command", ("command", "git status --short && echo \"ok\"")),
            TestContext.Current.CancellationToken);

        Assert.Contains("tool authorization: execute_bash_command", console.Output);
        Assert.Contains("Bash", console.Output);
        // The preview is a Spectre panel, not rendered markdown: code fences must not leak as text.
        Assert.DoesNotContain("```", console.Output);
        // The command is still shown and highlighted (ShellSyntaxHighlighterTests covers the styles).
        Assert.Contains("command:", console.Output);
        Assert.Contains("git", console.Output);
        Assert.Contains("--short", console.Output);
        Assert.Contains("echo", console.Output);
        Assert.DoesNotContain("[dim]", console.Output);
        Assert.DoesNotContain("[yellow]", console.Output);
        Assert.DoesNotContain("[magenta]", console.Output);
    }

    [Fact]
    public async Task AskAsync_NoArguments_ShowsPlaceholderWithoutMarkdownFences()
    {
        var console = TestConsoleFactory.Create();
        var prompter = new SpectreToolConfirmationPrompter(console, _ => Key(null));

        await prompter.AskAsync(Context(), TestContext.Current.CancellationToken);

        Assert.Contains("(no arguments)", console.Output);
        Assert.DoesNotContain("```", console.Output);
    }

    [Fact]
    public async Task AskAsync_ArgumentValueContainingTripleTicks_IsPreservedVerbatim()
    {
        // Only the synthetic fences are gone; triple ticks that are part of an actual argument
        // (for example a markdown file being written) must still be visible to the human.
        var console = TestConsoleFactory.Create();
        var prompter = new SpectreToolConfirmationPrompter(console, _ => Key(null));

        await prompter.AskAsync(
            Context(("content", "```\nhello\n```")),
            TestContext.Current.CancellationToken);

        Assert.Contains("content:", console.Output);
        Assert.Contains("hello", console.Output);
        // Exactly the two fences from the argument value. With the old synthetic fences this was
        // four (opening "```text" + closing "```" + the two real ones).
        var fenceCount = console.Output.Split("```", StringSplitOptions.None).Length - 1;
        Assert.Equal(2, fenceCount);
    }

    [Fact]
    public async Task AskAsync_ArtifactEdit_ShowsFullArgumentsWithoutRedaction()
    {
        var console = TestConsoleFactory.Create();
        var prompter = new SpectreToolConfirmationPrompter(console, _ => Key(null));

        await prompter.AskAsync(
            ContextFor(
                SessionArtifactTools.EditToolName,
                ("path", "notes.md"),
                ("oldString", "BEFORE_TEXT"),
                ("newString", "AFTER_TEXT")),
            TestContext.Current.CancellationToken);

        Assert.Contains("notes.md", console.Output, StringComparison.Ordinal);
        Assert.Contains("BEFORE_TEXT", console.Output, StringComparison.Ordinal);
        Assert.Contains("AFTER_TEXT", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubAgentPrompt_ForegroundOwnsInput_FailsClosedWithoutReadingOrDrawing()
    {
        var gate = new InputOwnershipGate();
        using var foreground = gate.EnterForeground(TestContext.Current.CancellationToken);
        var console = TestConsoleFactory.Create();
        var keyReads = 0;
        var prompter = new SpectreToolConfirmationPrompter(
            console,
            _ => { keyReads++; return Key('y'); },
            inputOwnership: gate);
        var ctx = SubAgentAuthorizationContextFactory.Create("write_file", "sub-7", ("filePath", "a.cs"));

        var answer = await prompter.AskAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal(ToolConfirmationAnswer.No, answer);
        Assert.Equal(0, keyReads);
        Assert.Equal(string.Empty, console.Output);
    }

    [Fact]
    public async Task SubAgentPrompt_NoForegroundOwner_CanUseBackgroundLease()
    {
        var gate = new InputOwnershipGate();
        var console = TestConsoleFactory.Create();
        var prompter = new SpectreToolConfirmationPrompter(
            console,
            _ => Key('y'),
            inputOwnership: gate);
        var ctx = SubAgentAuthorizationContextFactory.Create("write_file", "sub-7", ("filePath", "a.cs"));

        var answer = await prompter.AskAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal(ToolConfirmationAnswer.Yes, answer);
        Assert.False(gate.IsOwned);
    }

    [Fact]
    public async Task ParentPrompt_InSameFlow_IsReentrantAndStillReadsAnswer()
    {
        var gate = new InputOwnershipGate();
        var console = TestConsoleFactory.Create();
        var prompter = new SpectreToolConfirmationPrompter(
            console,
            _ => Key('y'),
            inputOwnership: gate);
        using var foreground = gate.EnterForeground(TestContext.Current.CancellationToken);

        var answer = await prompter.AskAsync(Context(), TestContext.Current.CancellationToken);

        Assert.Equal(ToolConfirmationAnswer.Yes, answer);
        Assert.True(gate.IsOwned);
    }

    private sealed class ThrowingPrompter : IToolConfirmationPrompter
    {
        public Task<ToolConfirmationAnswer> AskAsync(ToolAuthorizationContext context, CancellationToken ct) =>
            throw new InvalidOperationException("key reader failed");
    }
}
