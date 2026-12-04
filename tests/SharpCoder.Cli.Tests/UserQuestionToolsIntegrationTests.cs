using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Integration and policy tests for <see cref="UserQuestionTools"/>, <see cref="AgentFactory"/>,
/// <see cref="ToolAuthorizationPolicy"/>, <see cref="StructuredToolCallRenderer"/>, and
/// <see cref="SessionManager.RecordUserQuestionAsync"/>.
/// </summary>
public class UserQuestionToolsIntegrationTests
{
    private sealed class FakePrompter(
        bool available,
        Func<UserQuestionRequest, CancellationToken, Task<UserQuestionResult>>? onAsk = null) : IUserQuestionPrompter
    {
        public bool IsAvailable => available;
        public List<UserQuestionRequest> Seen { get; } = [];

        public Task<UserQuestionResult> AskAsync(UserQuestionRequest request, CancellationToken ct)
        {
            Seen.Add(request);
            return onAsk is not null
                ? onAsk(request, ct)
                : Task.FromResult(UserQuestionResult.Confirm(true));
        }
    }

    private sealed class FakeToolConfirmationPrompter : IToolConfirmationPrompter
    {
        public int Calls { get; private set; }

        public Task<ToolConfirmationAnswer> AskAsync(ToolAuthorizationContext context, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(ToolConfirmationAnswer.No);
        }
    }

    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Queue<IReadOnlyList<ChatResponseUpdate>> _turns;
        public List<ChatOptions?> SeenOptions { get; } = [];
        public List<IReadOnlyList<ChatMessage>> SeenMessages { get; } = [];

        public ScriptedChatClient(params IReadOnlyList<ChatResponseUpdate>[] turns)
        {
            _turns = new Queue<IReadOnlyList<ChatResponseUpdate>>(turns);
        }

        public ChatClientMetadata Metadata => new("fake", null, "fake-model");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            SeenOptions.Add(options);
            SeenMessages.Add(messages.ToList());
            var updates = _turns.Dequeue();
            foreach (var update in updates)
            {
                await Task.Yield();
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task ToolAuthorizationPolicy_AllowsAskUserWithoutPrompting_EvenUnderAlwaysMode()
    {
        var fakePrompter = new FakeToolConfirmationPrompter();
        var policy = new ToolAuthorizationPolicy(fakePrompter, ToolConfirmationMode.Always);

        var decision = await policy.AuthorizeAsync(
            UserQuestionTools.AskUserToolName,
            promptContext: null,
            TestContext.Current.CancellationToken);

        Assert.True(decision.IsAllowed);
        Assert.Equal(0, fakePrompter.Calls);
        Assert.DoesNotContain(UserQuestionTools.AskUserToolName, ToolAuthorizationPolicy.SensitiveTools);
    }

    [Fact]
    public void UserQuestionTools_OmitsToolsAndInstructions_WhenUnavailable()
    {
        var tools = new UserQuestionTools(new FakePrompter(available: false));

        Assert.False(tools.Enabled);
        Assert.Empty(tools.Tools);
        Assert.Equal(string.Empty, tools.CustomInstructions);
    }

    [Theory]
    [InlineData(Command.Chat, false)]
    [InlineData(Command.Run, false)]
    [InlineData(Command.Chat, true)]
    public async Task AgentFactory_RegistersAskUserInChatRunAndReadOnly_AndOmitsWhenUnavailable(Command command, bool readOnly)
    {
        var console = new TestConsole();
        var ui = new ConsoleUi { RenderConsole = console };
        var options = new CliOptions
        {
            Command = command,
            ReadOnly = readOnly,
            NoEnvContext = true,
            ConfirmTools = ToolConfirmationMode.Always,
        };

        var client = new ScriptedChatClient([new ChatResponseUpdate(ChatRole.Assistant, "done")]);
        var enabledTools = new UserQuestionTools(new FakePrompter(available: true));
        await using var factory = new AgentFactory(options, ui, EnvironmentDigest.CreateDefault(), _ => client)
        {
            QuestionTools = enabledTools,
        };

        var (agent, session) = await factory.CreateAsync();
        factory.RefreshCustomInstructions();
        await foreach (var _ in agent.ExecuteStreamingAsync(session, "hi", TestContext.Current.CancellationToken))
        {
        }

        var sentOptions = Assert.Single(client.SeenOptions);
        Assert.NotNull(sentOptions?.Tools);
        Assert.Contains(sentOptions!.Tools, t => t.Name == UserQuestionTools.AskUserToolName);
        var systemPrompt = client.SeenMessages[0].First(m => m.Role == ChatRole.System).Text;
        Assert.Contains("ask_user", systemPrompt);

        // Unavailable prompter registers no ask_user tool and injects no instructions.
        var client2 = new ScriptedChatClient([new ChatResponseUpdate(ChatRole.Assistant, "done")]);
        var disabledTools = new UserQuestionTools(new FakePrompter(available: false));
        await using var factory2 = new AgentFactory(options, ui, EnvironmentDigest.CreateDefault(), _ => client2)
        {
            QuestionTools = disabledTools,
        };
        var (agent2, session2) = await factory2.CreateAsync();
        await foreach (var _ in agent2.ExecuteStreamingAsync(session2, "hi", TestContext.Current.CancellationToken))
        {
        }
        var sentOptions2 = Assert.Single(client2.SeenOptions);
        Assert.DoesNotContain(sentOptions2!.Tools!, t => t.Name == UserQuestionTools.AskUserToolName);
    }

    [Fact]
    public async Task StreamingTurn_RendersCompactQuestionRow_ForAnsweredAndCancelled()
    {
        var console = new TestConsole();
        console.Profile.Width = 100;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.Ansi = true;
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            MarkdownMode = MarkdownMode.Live,
            ToolDisplay = ToolDisplayMode.Compact,
            EnableCursorVisibility = false,
        };

        var answers = new Queue<UserQuestionResult>([
            UserQuestionResult.SingleOption(new("sqlite", "SQLite", null, true, false)),
            UserQuestionResult.Cancelled(UserQuestionKind.Confirm),
        ]);
        var prompter = new FakePrompter(available: true, (_, _) => Task.FromResult(answers.Dequeue()));
        var questionTools = new UserQuestionTools(prompter);

        var call1 = new FunctionCallContent("call_1", UserQuestionTools.AskUserToolName, new Dictionary<string, object?>
        {
            ["type"] = "single_select",
            ["title"] = "Storage backend",
            ["question"] = "Pick a backend",
            ["options"] = JsonSerializer.SerializeToElement(new object[]
            {
                new { id = "sqlite", label = "SQLite", recommended = true },
                new { id = "redis", label = "Redis" },
            }),
        });
        var call2 = new FunctionCallContent("call_2", UserQuestionTools.AskUserToolName, new Dictionary<string, object?>
        {
            ["type"] = "confirm",
            ["title"] = "Reset database",
            ["question"] = "Drop all tables?",
        });

        var client = new ScriptedChatClient(
            [new ChatResponseUpdate(ChatRole.Assistant, [call1, call2])],
            [new ChatResponseUpdate(ChatRole.Assistant, "Understood, using SQLite without resetting.")]);

        var options = new CliOptions
        {
            Command = Command.Chat,
            NoEnvContext = true,
            ConfirmTools = ToolConfirmationMode.Always,
        };
        await using var factory = new AgentFactory(options, ui, EnvironmentDigest.CreateDefault(), _ => client)
        {
            QuestionTools = questionTools,
        };

        var (agent, session) = await factory.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var wrapped = SessionArtifactFactsStream.Wrap(agent.ExecuteStreamingAsync(session, "configure storage", ct), ct);
        var result = await ui.RenderStreamAsync(wrapped, ct);

        Assert.NotNull(result);
        Assert.Equal("Success", result!.Status);
        Assert.Equal(2, prompter.Seen.Count);

        var output = console.Output;
        Assert.Contains("✓ Question", output);
        Assert.Contains("Storage backend", output);
        Assert.Contains("SQLite", output);
        Assert.Contains("✗ Question", output);
        Assert.Contains("Reset database", output);
        Assert.Contains("cancelled", output);

        // Model received structured JSON tool results for both calls.
        var secondTurnToolResults = client.SeenMessages[1]
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .ToList();
        Assert.Equal(2, secondTurnToolResults.Count);
        Assert.Contains("\"value\":\"sqlite\"", secondTurnToolResults[0].Result?.ToString());
        Assert.Contains("\"status\":\"cancelled\"", secondTurnToolResults[1].Result?.ToString());
    }

    [Fact]
    public async Task SessionManager_RecordUserQuestionAsync_WritesBoundedSanitizedEvent()
    {
        var tempHome = Path.Combine(Path.GetTempPath(), "sharpcoder-q-event-" + Guid.NewGuid().ToString("N"));
        var tempWork = Path.Combine(Path.GetTempPath(), "sharpcoder-q-work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempHome);
        Directory.CreateDirectory(tempWork);

        try
        {
            var home = new SharpCoderHome(tempHome, SharpCoderHomeSource.CommandLine);
            var options = new CliOptions { WorkDirectory = tempWork, Command = Command.Chat };
            using var sessions = new SessionManager(home, options, "1.0.0");
            var active = await sessions.LoadOrCreateAsync(TestContext.Current.CancellationToken);

            var (req, _) = QuestionRequestValidator.TryValidate(
                "text", "What should the module be named?", title: "Module name");
            var answer = UserQuestionResult.Text("SharpCoder.Questions\u001b[31m");

            await sessions.RecordUserQuestionAsync(req!, answer, TestContext.Current.CancellationToken);

            var lines = await SessionEventLog.ReadAllLinesAsync(active.EventsPath!, TestContext.Current.CancellationToken);
            var qLine = Assert.Single(lines, l => l.Contains("\"user_question\"", StringComparison.Ordinal));
            using var doc = JsonDocument.Parse(qLine);
            Assert.Equal("user_question", doc.RootElement.GetProperty("kind").GetString());
            Assert.Equal("Module name", doc.RootElement.GetProperty("name").GetString());
            Assert.Equal("text:answered", doc.RootElement.GetProperty("detail").GetString());
            Assert.DoesNotContain("\u001b", doc.RootElement.GetProperty("userInput").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempHome, recursive: true); } catch { }
            try { Directory.Delete(tempWork, recursive: true); } catch { }
        }
    }
}
