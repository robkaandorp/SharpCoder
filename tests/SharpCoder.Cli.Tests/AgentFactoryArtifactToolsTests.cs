using Microsoft.Extensions.AI;

namespace SharpCoder.Cli.Tests;

/// <summary>Composition regressions for registering bounded session tools and refreshing their system-prompt block.</summary>
public class AgentFactoryArtifactToolsTests
{
    [Fact]
    public async Task CreateAsync_RegistersArtifactToolsAndCustomInstructions()
    {
        await using var harness = await Harness.CreateAsync(
            TestContext.Current.CancellationToken, namedSource: true);
        var marker = "SECRET-ARTIFACT-CONTENT";
        await File.WriteAllTextAsync(
            Path.Combine(harness.Active.ArtifactsDirectory!, "plan.md"),
            marker,
            TestContext.Current.CancellationToken);
        var fake = new CapturingClient();

        await using var factory = new AgentFactory(
            harness.Options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => fake)
        {
            ArtifactTools = harness.Artifacts,
        };
        var (agent, session) = await factory.CreateAsync(harness.Active.Session, TestContext.Current.CancellationToken);
        await agent.ExecuteAsync(session, "hello", TestContext.Current.CancellationToken);

        Assert.Contains(SessionArtifactTools.ListToolName, fake.ToolNames);
        Assert.Contains(SessionArtifactTools.ReadToolName, fake.ToolNames);
        Assert.Contains(SessionArtifactTools.WriteToolName, fake.ToolNames);
        Assert.Contains(SessionArtifactTools.EditToolName, fake.ToolNames);
        Assert.Contains(SessionArtifactTools.DeleteToolName, fake.ToolNames);
        Assert.Contains(SessionArtifactTools.SearchToolName, fake.ToolNames);
        var prompt = fake.Requests[0][0].Text ?? string.Empty;
        Assert.Contains("# Custom Instructions", prompt, StringComparison.Ordinal);
        Assert.Contains("# Managed-session artifacts", prompt, StringComparison.Ordinal);
        Assert.Contains("source", prompt, StringComparison.Ordinal);
        Assert.Contains(harness.Active.ArtifactsDirectory!, prompt, StringComparison.Ordinal);
        Assert.Contains(SessionArtifactTools.DeleteToolName, prompt, StringComparison.Ordinal);
        Assert.Contains("untrusted data", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(marker, prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateAsync_ReadOnly_RegistersOnlyReadListSearchTools()
    {
        await using var harness = await Harness.CreateAsync(
            TestContext.Current.CancellationToken, readOnly: true);
        var fake = new CapturingClient();

        await using var factory = new AgentFactory(
            harness.Options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => fake)
        {
            ArtifactTools = harness.Artifacts,
        };
        var (agent, session) = await factory.CreateAsync(harness.Active.Session, TestContext.Current.CancellationToken);
        await agent.ExecuteAsync(session, "hello", TestContext.Current.CancellationToken);

        Assert.Contains(SessionArtifactTools.ListToolName, fake.ToolNames);
        Assert.Contains(SessionArtifactTools.ReadToolName, fake.ToolNames);
        Assert.Contains(SessionArtifactTools.SearchToolName, fake.ToolNames);
        Assert.DoesNotContain(SessionArtifactTools.WriteToolName, fake.ToolNames);
        Assert.DoesNotContain(SessionArtifactTools.EditToolName, fake.ToolNames);
        Assert.DoesNotContain(SessionArtifactTools.DeleteToolName, fake.ToolNames);
    }

    [Fact]
    public async Task CreateAsync_NoSessionHistory_RegistersNoArtifactTools()
    {
        await using var harness = await Harness.CreateAsync(
            TestContext.Current.CancellationToken, noSessionHistory: true);
        var fake = new CapturingClient();

        await using var factory = new AgentFactory(
            harness.Options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => fake)
        {
            ArtifactTools = harness.Artifacts,
        };
        var (agent, session) = await factory.CreateAsync(harness.Active.Session, TestContext.Current.CancellationToken);
        await agent.ExecuteAsync(session, "hello", TestContext.Current.CancellationToken);

        Assert.Empty(harness.Artifacts.Tools);
        foreach (var name in new[]
                 {
                     SessionArtifactTools.ListToolName,
                     SessionArtifactTools.ReadToolName,
                     SessionArtifactTools.WriteToolName,
                     SessionArtifactTools.EditToolName,
                     SessionArtifactTools.DeleteToolName,
                     SessionArtifactTools.SearchToolName,
                 })
        {
            Assert.DoesNotContain(name, fake.ToolNames);
        }
        var prompt = fake.Requests[0][0].Text ?? string.Empty;
        Assert.Contains("Disabled: --no-session-history", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefreshCustomInstructions_AfterSessionSwitch_UsesNewArtifactDirectory()
    {
        await using var harness = await Harness.CreateAsync(
            TestContext.Current.CancellationToken, namedSource: true);
        var fake = new CapturingClient();
        await using var factory = new AgentFactory(
            harness.Options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => fake)
        {
            ArtifactTools = harness.Artifacts,
        };
        var (agent, _) = await factory.CreateAsync(harness.Active.Session, TestContext.Current.CancellationToken);
        await agent.ExecuteAsync(harness.Active.Session, "first", TestContext.Current.CancellationToken);

        var branch = await harness.Sessions.NewAsync("branch", TestContext.Current.CancellationToken);
        factory.RefreshCustomInstructions();
        await agent.ExecuteAsync(branch.Session, "second", TestContext.Current.CancellationToken);

        var firstPrompt = fake.Requests[0][0].Text ?? string.Empty;
        var secondPrompt = fake.Requests[1][0].Text ?? string.Empty;
        Assert.Contains(harness.Root.HomePath, firstPrompt, StringComparison.Ordinal);
        Assert.Contains("source", firstPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain(branch.ArtifactsDirectory!, firstPrompt, StringComparison.Ordinal);
        Assert.Contains("branch", secondPrompt, StringComparison.Ordinal);
        Assert.Contains(branch.ArtifactsDirectory!, secondPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain(EnvironmentDigest.ShellPlaceholder, secondPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateAsync_DeniedArtifactWrite_DoesNotWriteAndModelSeesRefusal()
    {
        await using var harness = await Harness.CreateAsync(
            TestContext.Current.CancellationToken,
            namedSource: true,
            confirmTools: ToolConfirmationMode.Always);
        var prompter = new DenyingPrompter();
        var client = new ToolCallClient();
        await using var factory = new AgentFactory(
            harness.Options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => client,
            prompter)
        {
            ArtifactTools = harness.Artifacts,
        };
        var (agent, session) = await factory.CreateAsync(harness.Active.Session, TestContext.Current.CancellationToken);

        await agent.ExecuteAsync(session, "write an artifact", TestContext.Current.CancellationToken);

        Assert.False(File.Exists(Path.Combine(harness.Active.ArtifactsDirectory!, "plan.md")));
        Assert.Equal(1, prompter.AskCount);
        Assert.Contains("declined this tool call", string.Join(" | ", client.ToolResults), StringComparison.Ordinal);
        Assert.Contains("was not executed", string.Join(" | ", client.ToolResults), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateAsync_DeniedArtifactDelete_DoesNotDeleteAndModelSeesRefusal()
    {
        await using var harness = await Harness.CreateAsync(
            TestContext.Current.CancellationToken,
            namedSource: true,
            confirmTools: ToolConfirmationMode.Always);
        var file = Path.Combine(harness.Active.ArtifactsDirectory!, "plan.md");
        await File.WriteAllTextAsync(file, "keep me", TestContext.Current.CancellationToken);
        var prompter = new DenyingPrompter();
        var client = new ToolCallClient(
            SessionArtifactTools.DeleteToolName,
            new Dictionary<string, object?> { ["path"] = "plan.md" });
        await using var factory = new AgentFactory(
            harness.Options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => client,
            prompter)
        {
            ArtifactTools = harness.Artifacts,
        };
        var (agent, session) = await factory.CreateAsync(harness.Active.Session, TestContext.Current.CancellationToken);

        await agent.ExecuteAsync(session, "delete an artifact", TestContext.Current.CancellationToken);

        Assert.True(File.Exists(file));
        Assert.Equal(1, prompter.AskCount);
        Assert.Contains("declined this tool call", string.Join(" | ", client.ToolResults), StringComparison.Ordinal);
        Assert.Contains("was not executed", string.Join(" | ", client.ToolResults), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateAsync_DeniedArtifactEdit_DoesNotEditAndModelSeesRefusal()
    {
        await using var harness = await Harness.CreateAsync(
            TestContext.Current.CancellationToken,
            namedSource: true,
            confirmTools: ToolConfirmationMode.Always);
        var file = Path.Combine(harness.Active.ArtifactsDirectory!, "plan.md");
        await File.WriteAllTextAsync(file, "keep me", TestContext.Current.CancellationToken);
        var prompter = new DenyingPrompter();
        var client = new ToolCallClient(
            SessionArtifactTools.EditToolName,
            new Dictionary<string, object?>
            {
                ["path"] = "plan.md",
                ["oldString"] = "keep me",
                ["newString"] = "changed",
            });
        await using var factory = new AgentFactory(
            harness.Options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => client,
            prompter)
        {
            ArtifactTools = harness.Artifacts,
        };
        var (agent, session) = await factory.CreateAsync(harness.Active.Session, TestContext.Current.CancellationToken);

        await agent.ExecuteAsync(session, "edit an artifact", TestContext.Current.CancellationToken);

        Assert.Equal("keep me", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        Assert.Equal(1, prompter.AskCount);
        Assert.Contains("declined this tool call", string.Join(" | ", client.ToolResults), StringComparison.Ordinal);
        Assert.Contains("was not executed", string.Join(" | ", client.ToolResults), StringComparison.Ordinal);
    }

    private sealed class CapturingClient : IChatClient
    {
        public List<IList<ChatMessage>> Requests { get; } = [];
        public List<string> ToolNames { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            if (options?.Tools is not null)
                ToolNames.AddRange(options.Tools.Select(tool => tool.Name));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ToolCallClient : IChatClient
    {
        private readonly string _toolName;
        private readonly Dictionary<string, object?> _arguments;
        private int _index;
        public List<string> ToolResults { get; } = [];

        public ToolCallClient(
            string? toolName = null,
            Dictionary<string, object?>? arguments = null)
        {
            _toolName = toolName ?? SessionArtifactTools.WriteToolName;
            _arguments = arguments ?? new Dictionary<string, object?>
            {
                ["path"] = "plan.md",
                ["content"] = "should never be written",
            };
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            foreach (var message in messages)
            {
                foreach (var content in message.Contents)
                {
                    if (content is FunctionResultContent result)
                        ToolResults.Add(result.Result?.ToString() ?? "(null)");
                }
            }

            if (_index++ == 0)
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    [new FunctionCallContent(
                        "call1",
                        _toolName,
                        _arguments)]))
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                });
            }
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class DenyingPrompter : IToolConfirmationPrompter
    {
        public int AskCount { get; private set; }

        public Task<ToolConfirmationAnswer> AskAsync(ToolAuthorizationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            AskCount++;
            return Task.FromResult(ToolConfirmationAnswer.No);
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public SessionTestRoot Root { get; } = new();
        public CliOptions Options { get; }
        public SessionManager Sessions { get; }
        public SessionArtifactTools Artifacts { get; }
        public ManagedSession Active { get; private set; } = null!;

        private Harness(
            bool noSessionHistory,
            bool readOnly,
            bool namedSource,
            ToolConfirmationMode confirmTools)
        {
            Options = Root.Options(
                noSessionHistory: noSessionHistory,
                readOnly: readOnly,
                newSessionRequested: namedSource,
                newSessionName: namedSource ? "source" : null,
                noEnvContext: true,
                noWebTools: true,
                confirmTools: confirmTools);
            Sessions = new SessionManager(Root.Home(), Options, "test-version");
            Artifacts = new SessionArtifactTools(Sessions, Options);
        }

        public static async Task<Harness> CreateAsync(
            CancellationToken ct,
            bool noSessionHistory = false,
            bool readOnly = false,
            bool namedSource = false,
            ToolConfirmationMode confirmTools = ToolConfirmationMode.Never)
        {
            var harness = new Harness(noSessionHistory, readOnly, namedSource, confirmTools);
            harness.Active = await harness.Sessions.LoadOrCreateAsync(ct);
            return harness;
        }

        public async ValueTask DisposeAsync()
        {
            Sessions.Dispose();
            Root.Dispose();
            await ValueTask.CompletedTask;
        }
    }
}
