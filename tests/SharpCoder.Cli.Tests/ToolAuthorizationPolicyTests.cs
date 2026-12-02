using System.Reflection;
using SharpCoder;

namespace SharpCoder.Cli.Tests;

public class ToolAuthorizationPolicyTests
{
    private sealed class ScriptedPrompter : IToolConfirmationPrompter
    {
        private readonly Queue<ToolConfirmationAnswer> _answers = new();
        public int AskCount { get; private set; }

        public ScriptedPrompter(params ToolConfirmationAnswer[] answers)
        {
            foreach (var a in answers) _answers.Enqueue(a);
        }

        public Task<ToolConfirmationAnswer> AskAsync(ToolAuthorizationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            AskCount++;
            return Task.FromResult(_answers.Count > 0 ? _answers.Dequeue() : ToolConfirmationAnswer.No);
        }
    }

    /// <summary>A prompt that stays pending until the test completes a TCS; it blocks no thread.</summary>
    private sealed class PendingPrompter : IToolConfirmationPrompter
    {
        private readonly TaskCompletionSource<ToolConfirmationAnswer> _answer =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int AskCount { get; private set; }
        public Task Entered => _entered.Task;

        public Task<ToolConfirmationAnswer> AskAsync(ToolAuthorizationContext context, CancellationToken ct)
        {
            AskCount++;
            _entered.TrySetResult();
            return _answer.Task.WaitAsync(ct);
        }

        public void Answer(ToolConfirmationAnswer answer) => _answer.TrySetResult(answer);
    }

    [Theory]
    [InlineData("read_file")]
    [InlineData("glob")]
    [InlineData("grep")]
    [InlineData("load_skill")]
    [InlineData("list_skills")]
    [InlineData("list_session_artifacts")]
    [InlineData("read_session_artifact")]
    [InlineData("search_session_history")]
    public async Task ReadOnlyTools_AreAllowedWithoutPrompting(string toolName)
    {
        var prompter = new ScriptedPrompter();
        var policy = new ToolAuthorizationPolicy(prompter, ToolConfirmationMode.Always);

        var decision = await policy.AuthorizeAsync(toolName, null, TestContext.Current.CancellationToken);

        Assert.True(decision.IsAllowed);
        Assert.Equal(0, prompter.AskCount);
    }

    [Theory]
    [InlineData("write_file")]
    [InlineData("edit_file")]
    [InlineData("write_session_artifact")]
    [InlineData("edit_session_artifact")]
    [InlineData("delete_session_artifact")]
    [InlineData("execute_bash_command")]
    [InlineData("web_search")]
    [InlineData("web_fetch")]
    public async Task SensitiveTools_WithoutPromptContext_FailClosed(string toolName)
    {
        var prompter = new ScriptedPrompter(ToolConfirmationAnswer.Yes);
        var policy = new ToolAuthorizationPolicy(prompter, ToolConfirmationMode.Always);

        var decision = await policy.AuthorizeAsync(toolName, null, TestContext.Current.CancellationToken);

        // With a null context the policy fails closed (no human can be shown the arguments).
        Assert.False(decision.IsAllowed);
        Assert.Equal(0, prompter.AskCount);
    }

    [Fact]
    public async Task ModeNever_AllowsSensitiveToolsWithoutPrompting()
    {
        var prompter = new ScriptedPrompter();
        var policy = new ToolAuthorizationPolicy(prompter, ToolConfirmationMode.Never);

        var decision = await policy.AuthorizeAsync("write_file", null, TestContext.Current.CancellationToken);

        Assert.True(decision.IsAllowed);
        Assert.Equal(0, prompter.AskCount);
    }

    [Fact]
    public async Task AnswerNo_DeniesAndPromptsAgainOnNextCall()
    {
        var prompter = new ScriptedPrompter(ToolConfirmationAnswer.No, ToolConfirmationAnswer.Yes);
        var policy = new ToolAuthorizationPolicy(prompter, ToolConfirmationMode.Always);

        // The pure state-machine seam does not call a prompt; the full async path is exercised
        // below with a real (reflection-built) context and a TCS-backed prompt.
        var first = await policy.AuthorizeWithAnswerAsync("write_file", ToolConfirmationAnswer.No, TestContext.Current.CancellationToken);
        var second = await policy.AuthorizeWithAnswerAsync("edit_file", ToolConfirmationAnswer.Yes, TestContext.Current.CancellationToken);

        Assert.False(first.IsAllowed);
        Assert.Contains("declined this tool call", first.Reason);
        Assert.True(second.IsAllowed);
        Assert.Equal(0, prompter.AskCount);
    }

    [Fact]
    public async Task AnswerAlways_AllowsAllLaterSensitiveCalls()
    {
        var policy = new ToolAuthorizationPolicy(new ScriptedPrompter(), ToolConfirmationMode.Always);

        var first = await policy.AuthorizeWithAnswerAsync("write_file", ToolConfirmationAnswer.Always, TestContext.Current.CancellationToken);
        var later = await policy.AuthorizeWithAnswerAsync("execute_bash_command", ToolConfirmationAnswer.No, TestContext.Current.CancellationToken);

        Assert.True(first.IsAllowed);
        Assert.True(later.IsAllowed);
    }

    [Fact]
    public async Task AnswerNever_DeniesAllLaterSensitiveCalls()
    {
        var policy = new ToolAuthorizationPolicy(new ScriptedPrompter(), ToolConfirmationMode.Always);

        var first = await policy.AuthorizeWithAnswerAsync("write_file", ToolConfirmationAnswer.Never, TestContext.Current.CancellationToken);
        var later = await policy.AuthorizeWithAnswerAsync("execute_bash_command", ToolConfirmationAnswer.Yes, TestContext.Current.CancellationToken);
        var readAfter = await policy.AuthorizeWithAnswerAsync("read_file", ToolConfirmationAnswer.No, TestContext.Current.CancellationToken);

        Assert.False(first.IsAllowed);
        Assert.False(later.IsAllowed);
        Assert.Contains("declined all further", later.Reason);
        Assert.True(readAfter.IsAllowed); // read-only tools are never blocked by the deny-all latch
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var policy = new ToolAuthorizationPolicy(new ScriptedPrompter(), ToolConfirmationMode.Always);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            policy.AuthorizeAsync("write_file", null, cts.Token));
    }

    [Theory]
    [InlineData('y', true, false)]
    [InlineData('a', true, true)]
    [InlineData('s', false, true)]
    [InlineData('n', false, false)]
    public async Task AsyncPrompt_MapsAnswersThroughTheLibraryDelegate(
        char key, bool allowed, bool latched)
    {
        // The answer arrives through the real async prompter -> policy -> AuthorizeAsync chain.
        var console = TestConsoleFactory.Create();
        var prompter = new SpectreToolConfirmationPrompter(console, _ => new ValueTask<char?>(key));
        var policy = new ToolAuthorizationPolicy(prompter, ToolConfirmationMode.Always);

        var decision = await policy.AuthorizeAsync(
            AuthorizationContext("write_file"), TestContext.Current.CancellationToken);
        var later = await policy.AuthorizeAsync(
            AuthorizationContext("edit_file"), TestContext.Current.CancellationToken);

        Assert.Equal(allowed, decision.IsAllowed);
        Assert.Equal(allowed, later.IsAllowed);
        if (!allowed)
            Assert.Contains(latched ? "declined all further" : "declined this tool call", decision.Reason);
    }

    [Fact]
    public async Task AsyncPrompt_PendingAnswerDoesNotDrawASecondPrompt()
    {
        // A pending async answer must serialize access to allowAll/denyAll without blocking a
        // worker: the second call waits on the semaphore, then sees the first answer's latch.
        var prompter = new PendingPrompter();
        var policy = new ToolAuthorizationPolicy(prompter, ToolConfirmationMode.Always);
        var firstContext = AuthorizationContext("write_file");
        var secondContext = AuthorizationContext("edit_file");

        var first = policy.AuthorizeAsync(firstContext, TestContext.Current.CancellationToken);
        await prompter.Entered.WaitAsync(TestContext.Current.CancellationToken);
        var second = policy.AuthorizeAsync(secondContext, TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted, "the second authorization must wait for the first prompt");
        Assert.Equal(1, prompter.AskCount);

        prompter.Answer(ToolConfirmationAnswer.Always);
        var firstDecision = await first.WaitAsync(TestContext.Current.CancellationToken);
        var secondDecision = await second.WaitAsync(TestContext.Current.CancellationToken);

        Assert.True(firstDecision.IsAllowed);
        Assert.True(secondDecision.IsAllowed);
        Assert.Equal(1, prompter.AskCount);
        // allowAll is latched: a third call never prompts either.
        var third = await policy.AuthorizeAsync(
            AuthorizationContext("execute_bash_command"), TestContext.Current.CancellationToken);
        Assert.True(third.IsAllowed);
        Assert.Equal(1, prompter.AskCount);
    }

    [Fact]
    public async Task AsyncPrompt_ConcurrentDenyAllDoesNotCorruptState()
    {
        var prompter = new PendingPrompter();
        var policy = new ToolAuthorizationPolicy(prompter, ToolConfirmationMode.Always);

        var first = policy.AuthorizeAsync(AuthorizationContext("write_file"), TestContext.Current.CancellationToken);
        await prompter.Entered.WaitAsync(TestContext.Current.CancellationToken);
        var second = policy.AuthorizeAsync(AuthorizationContext("edit_file"), TestContext.Current.CancellationToken);

        prompter.Answer(ToolConfirmationAnswer.Never);
        var decisions = await Task.WhenAll(first, second).WaitAsync(TestContext.Current.CancellationToken);

        Assert.All(decisions, d => Assert.False(d.IsAllowed));
        Assert.Equal(1, prompter.AskCount);
        var later = await policy.AuthorizeAsync(
            AuthorizationContext("execute_bash_command"), TestContext.Current.CancellationToken);
        Assert.False(later.IsAllowed);
        Assert.Contains("declined all further", later.Reason);
    }

    [Fact]
    public async Task AsyncPrompt_CancellationPropagatesWithoutBlocking()
    {
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<char?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompter = new SpectreToolConfirmationPrompter(
            TestConsoleFactory.Create(),
            ct =>
            {
                entered.TrySetResult();
                return new ValueTask<char?>(pending.Task.WaitAsync(ct));
            },
            () => { },
            () => { });
        var policy = new ToolAuthorizationPolicy(prompter, ToolConfirmationMode.Always);

        var task = policy.AuthorizeAsync(AuthorizationContext("write_file"), cts.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    /// <summary>
    /// SharpCoder's context constructor is internal to the NuGet library; tests build it by
    /// reflection (existing test friction, deliberately out of scope for this refactor).
    /// </summary>
    private static ToolAuthorizationContext AuthorizationContext(string toolName)
    {
        var ctor = typeof(ToolAuthorizationContext).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            new[] { typeof(string), typeof(string), typeof(IReadOnlyDictionary<string, object?>) },
            modifiers: null)!;
        return (ToolAuthorizationContext)ctor.Invoke(new object?[]
        {
            toolName, "test-correlation", new Dictionary<string, object?>(),
        });
    }
}
