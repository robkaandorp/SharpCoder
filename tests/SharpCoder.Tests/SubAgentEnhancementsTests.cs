using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;
using SharpCoder.SubAgents;

namespace SharpCoder.Tests;

/// <summary>
/// Focused tests for the additive sub-agent enhancements: per-model overrides, child custom
/// tools, individual cancellation, sub-agent tool authorization identity, and the system-prompt
/// model catalog.
/// </summary>
public class SubAgentEnhancementsTests
{
    private sealed class CapturingClient : IChatClient
    {
        private readonly string _response;
        private readonly TaskCompletionSource<bool>? _gate;

        public CapturingClient(string response = "Done.", TaskCompletionSource<bool>? gate = null)
        {
            _response = response;
            _gate = gate;
        }

        public List<IList<ChatMessage>> ReceivedMessages { get; } = [];
        public List<ChatOptions?> ReceivedOptions { get; } = [];

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ReceivedMessages.Add(messages.ToList());
            ReceivedOptions.Add(options);
            if (_gate is not null)
            {
                var cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (cancellationToken.Register(() => cancelTcs.TrySetResult(true)))
                {
                    var finished = await Task.WhenAny(_gate.Task, cancelTcs.Task).ConfigureAwait(false);
                    if (ReferenceEquals(finished, cancelTcs.Task))
                        throw new OperationCanceledException(cancellationToken);
                }
            }

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, _response));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new System.NotImplementedException();

        public object? GetService(System.Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static AgentOptions ParentOptions()
    {
        var dir = Path.GetTempPath();
        return new AgentOptions
        {
            WorkDirectory = dir,
            EnableBash = true,
            EnableFileOps = true,
            EnableFileWrites = true,
            EnableSkills = true,
            AutoLoadWorkspaceInstructions = false,
            MaxSteps = 11,
            MaxContextTokens = 55_000,
            CompactionRetainTokens = 7_000,
            ReasoningEffort = ReasoningEffort.Medium
        };
    }

    private static SubAgentOptions OptionsWithModel(SubAgentModelInfo model, IChatClient client)
    {
        var options = new SubAgentOptions { MaxSteps = 25 };
        options.AvailableModels.Add(model);
        options.ClientFactory = _ => client;
        return options;
    }

    private static async Task<string> InvokeToolAsync(IList<AITool> tools, string name, Dictionary<string, object?>? args = null)
    {
        var tool = tools.OfType<AIFunction>().Single(f => f.Name == name);
        var result = await tool.InvokeAsync(new AIFunctionArguments(args ?? new Dictionary<string, object?>()));
        return result switch
        {
            null => string.Empty,
            string s => s,
            JsonElement je => je.ValueKind == JsonValueKind.String ? je.GetString() ?? string.Empty : je.GetRawText(),
            _ => result.ToString() ?? string.Empty
        };
    }

    [Fact]
    public async Task PerModelOverrides_Apply_To_Child_AgentOptions()
    {
        var parent = ParentOptions();
        var model = new SubAgentModelInfo("reviewer", "Review model", 200_000, supportsVision: true)
        {
            ReasoningEffort = ReasoningEffort.High,
            MaxSteps = 30,
            CompactionRetainTokens = 16_000
        };
        var client = new CapturingClient();
        await using var manager = new SubAgentManager(OptionsWithModel(model, client), new CapturingClient(), parent);

        AgentOptions? captured = null;
        manager.OnSubAgentOptionsCreated = o => captured = o;

        var info = await manager.StartAsync(
            new SubAgentRequest { Task = "review", Model = "reviewer" },
            TestContext.Current.CancellationToken);
        await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken);

        Assert.NotNull(captured);
        Assert.Equal(30, captured!.MaxSteps);
        Assert.Equal(200_000, captured.MaxContextTokens);
        Assert.Equal(16_000, captured.CompactionRetainTokens);
        Assert.Equal(ReasoningEffort.High, captured.ReasoningEffort);
        Assert.Equal("reviewer", info.Model);
    }

    [Fact]
    public async Task PerModelOverrides_Null_Inherits_Parent_Settings()
    {
        var parent = ParentOptions();
        var model = new SubAgentModelInfo("plain", "Plain model", contextWindow: null);
        var options = OptionsWithModel(model, new CapturingClient());
        options.MaxSteps = 25;
        await using var manager = new SubAgentManager(options, new CapturingClient(), parent);

        AgentOptions? captured = null;
        manager.OnSubAgentOptionsCreated = o => captured = o;

        var info = await manager.StartAsync(
            new SubAgentRequest { Task = "work", Model = "plain" },
            TestContext.Current.CancellationToken);
        await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken);

        Assert.NotNull(captured);
        Assert.Equal(25, captured!.MaxSteps);
        Assert.Equal(55_000, captured.MaxContextTokens);
        Assert.Equal(7_000, captured.CompactionRetainTokens);
        Assert.Equal(ReasoningEffort.Medium, captured.ReasoningEffort);
    }

    [Fact]
    public async Task PerModelOverrides_Invalid_Values_Are_Rejected_At_Manager_Construction()
    {
        var options = new SubAgentOptions();
        options.AvailableModels.Add(new SubAgentModelInfo("bad") { MaxSteps = 0 });
        Assert.Throws<ArgumentException>(() =>
            new SubAgentManager(options, new CapturingClient(), ParentOptions()));

        options = new SubAgentOptions();
        options.AvailableModels.Add(new SubAgentModelInfo("bad") { CompactionRetainTokens = -1 });
        Assert.Throws<ArgumentException>(() =>
            new SubAgentManager(options, new CapturingClient(), ParentOptions()));

        options = new SubAgentOptions();
        // ContextWindow is legacy metadata: 0 means "unspecified" for backwards compatibility
        // with catalogs built before per-model context overrides existed.
        options.AvailableModels.Add(new SubAgentModelInfo("legacy-unspecified", contextWindow: 0));
        await using var manager = new SubAgentManager(options, new CapturingClient(), ParentOptions());
        Assert.NotNull(manager);
    }

    [Fact]
    public async Task ContextWindowZero_Is_Legacy_Unspecified_And_Inherits_Parent()
    {
        var parent = ParentOptions();
        var model = new SubAgentModelInfo("legacy", contextWindow: 0);
        var options = OptionsWithModel(model, new CapturingClient());
        await using var manager = new SubAgentManager(options, new CapturingClient(), parent);

        AgentOptions? captured = null;
        manager.OnSubAgentOptionsCreated = o => captured = o;
        var info = await manager.StartAsync(
            new SubAgentRequest { Task = "work", Model = "legacy" },
            TestContext.Current.CancellationToken);
        await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken);

        Assert.NotNull(captured);
        Assert.Equal(parent.MaxContextTokens, captured!.MaxContextTokens);
    }

    [Fact]
    public async Task ChildCustomToolsFactory_Receives_Context_And_Registers_Tools()
    {
        var parent = ParentOptions();
        parent.EnableFileWrites = true;
        var options = new SubAgentOptions { DefaultEnableFileWrites = true };
        SubAgentChildContext? seen = null;
        options.ChildCustomToolsFactory = ctx =>
        {
            seen = ctx;
            return [AIFunctionFactory.Create(() => "child-tool-ran", "child_only_tool")];
        };
        options.AutoLoadWorkspaceInstructions = true;
        options.CustomInstructions = "child custom instructions";
        var client = new CapturingClient();
        await using var manager = new SubAgentManager(options, client, parent);

        AgentOptions? captured = null;
        manager.OnSubAgentOptionsCreated = o => captured = o;

        var info = await manager.StartAsync(new SubAgentRequest { Task = "work" }, TestContext.Current.CancellationToken);
        await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken);

        Assert.NotNull(seen);
        Assert.Equal(info.Id, seen!.SubAgentId);
        Assert.Equal(parent.WorkDirectory, seen.WorkDirectory);
        Assert.True(seen.EnableFileWrites);

        Assert.NotNull(captured);
        Assert.True(captured!.AutoLoadWorkspaceInstructions);
        Assert.Equal("child custom instructions", captured.CustomInstructions);
        Assert.Contains(captured.CustomTools.OfType<AIFunction>(), f => f.Name == "child_only_tool");

        var tools = client.ReceivedOptions.SelectMany(o => o?.Tools?.OfType<AIFunction>() ?? Enumerable.Empty<AIFunction>())
            .Select(f => f.Name)
            .ToList();
        Assert.Contains("child_only_tool", tools);
    }

    [Fact]
    public async Task ChildCustomToolsFactory_Reserved_Name_Fails_Run()
    {
        var options = new SubAgentOptions();
        options.ChildCustomToolsFactory = _ =>
            [AIFunctionFactory.Create(() => "x", "start_sub_agent")];
        var client = new CapturingClient();
        await using var manager = new SubAgentManager(options, client, ParentOptions());

        var info = await manager.StartAsync(new SubAgentRequest { Task = "work" }, TestContext.Current.CancellationToken);
        var results = await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken);

        Assert.Equal(SubAgentStatus.Failed, results[0].Status);
        Assert.Contains("start_sub_agent", results[0].Error);
        Assert.Contains("reserved name", results[0].Error);
    }

    [Fact]
    public async Task CancelAsync_Unknown_Or_Blank_Returns_Null()
    {
        await using var manager = new SubAgentManager(new SubAgentOptions(), new CapturingClient(), ParentOptions());
        Assert.Null(await manager.CancelAsync(null, TestContext.Current.CancellationToken));
        Assert.Null(await manager.CancelAsync("  ", TestContext.Current.CancellationToken));
        Assert.Null(await manager.CancelAsync("sub-999", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CancelAsync_Running_SubAgent_Reaches_Cancelled()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new CapturingClient("slow", gate);
        await using var manager = new SubAgentManager(new SubAgentOptions(), client, ParentOptions());

        var info = await manager.StartAsync(new SubAgentRequest { Task = "slow" }, TestContext.Current.CancellationToken);
        var result = await manager.CancelAsync(info.Id, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(SubAgentStatus.Cancelled, result!.Status);
        Assert.Equal(SubAgentStatus.Cancelled, manager.GetStatus(info.Id)[0].Status);

        // Cancelling an already-terminal sub-agent returns its final snapshot.
        var again = await manager.CancelAsync(info.Id, TestContext.Current.CancellationToken);
        Assert.Equal(SubAgentStatus.Cancelled, again!.Status);
        gate.TrySetResult(true);
    }

    [Fact]
    public async Task CancelSubAgent_Tool_Returns_Error_For_Unknown_And_Cancels_Running()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new SubAgentOptions { DefaultClient = new CapturingClient("slow", gate) };
        await using var manager = new SubAgentManager(options, new CapturingClient(), ParentOptions());
        var tools = SubAgentTools.BuildTools(manager, options, CancellationToken.None);

        var unknown = await InvokeToolAsync(tools, "cancel_sub_agent", new Dictionary<string, object?> { ["id"] = "sub-999" });
        using (var doc = JsonDocument.Parse(unknown))
            Assert.Contains("Unknown sub-agent id", doc.RootElement.GetProperty("error").GetString());

        var blank = await InvokeToolAsync(tools, "cancel_sub_agent", new Dictionary<string, object?> { ["id"] = " " });
        using (var doc = JsonDocument.Parse(blank))
            Assert.Contains("required", doc.RootElement.GetProperty("error").GetString());

        var started = await InvokeToolAsync(tools, "start_sub_agent", new Dictionary<string, object?> { ["task"] = "slow" });
        using var startedDoc = JsonDocument.Parse(started);
        var id = startedDoc.RootElement.GetProperty("id").GetString()!;

        var cancelled = await InvokeToolAsync(tools, "cancel_sub_agent", new Dictionary<string, object?> { ["id"] = id });
        using var cancelledDoc = JsonDocument.Parse(cancelled);
        Assert.Equal(id, cancelledDoc.RootElement.GetProperty("id").GetString());
        Assert.Equal("Cancelled", cancelledDoc.RootElement.GetProperty("status").GetString());
        gate.TrySetResult(true);
    }

    [Fact]
    public async Task ListModels_Includes_Optional_Overrides_When_Set()
    {
        var options = new SubAgentOptions();
        options.AvailableModels.Add(new SubAgentModelInfo("rich", "Rich", 200_000, supportsVision: true)
        {
            ReasoningEffort = ReasoningEffort.High,
            MaxSteps = 30,
            CompactionRetainTokens = 16_000
        });
        options.AvailableModels.Add(new SubAgentModelInfo("plain"));
        await using var manager = new SubAgentManager(options, new CapturingClient(), ParentOptions());
        var tools = SubAgentTools.BuildTools(manager, options, CancellationToken.None);

        var json = await InvokeToolAsync(tools, "list_sub_agent_models");
        using var doc = JsonDocument.Parse(json);
        var rich = doc.RootElement[0];
        Assert.Equal("high", rich.GetProperty("reasoning").GetString());
        Assert.Equal(30, rich.GetProperty("max_steps").GetInt32());
        Assert.Equal(16_000, rich.GetProperty("retain_tokens").GetInt32());
        Assert.True(rich.GetProperty("supports_vision").GetBoolean());

        var plain = doc.RootElement[1];
        Assert.False(plain.TryGetProperty("reasoning", out _));
        Assert.False(plain.TryGetProperty("max_steps", out _));
        Assert.False(plain.TryGetProperty("retain_tokens", out _));
    }

    [Fact]
    public async Task ToolAuthorizationContext_SubAgentId_Flows_Through_Guard_And_Correlation_Unchanged()
    {
        ToolAuthorizationContext? seen = null;
        var tool = ToolAuthorizationGuard.Wrap(
            AIFunctionFactory.Create((string id) => "ran:" + id, "child_tool"),
            (context, _) =>
            {
                seen = context;
                return Task.FromResult(ToolAuthorizationDecision.Allow);
            },
            correlationId: "tenant-abc",
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            subAgentId: "sub-1");

        await tool.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?> { ["id"] = "x" }),
            TestContext.Current.CancellationToken);

        Assert.NotNull(seen);
        Assert.Equal("tenant-abc", seen!.CorrelationId);
        Assert.Equal("sub-1", seen.SubAgentId);
        Assert.Equal("child_tool", seen.ToolName);
    }

    [Fact]
    public async Task Child_Options_Carry_SubAgentId_And_Preserve_Correlation()
    {
        var parent = ParentOptions();
        parent.ToolAuthorizationCorrelationId = "tenant-parent";
        parent.AuthorizeTool = (_, _) => Task.FromResult(ToolAuthorizationDecision.Allow);
        var client = new CapturingClient();
        await using var manager = new SubAgentManager(new SubAgentOptions(), client, parent);

        var info = await manager.StartAsync(new SubAgentRequest { Task = "work" }, TestContext.Current.CancellationToken);
        await manager.AwaitAsync([info.Id], TestContext.Current.CancellationToken);

        var child = manager.LastChildOptions;
        Assert.NotNull(child);
        Assert.Equal("tenant-parent", child!.ToolAuthorizationCorrelationId);
        Assert.Equal("sub-1", child.ToolAuthorizationSubAgentId);
    }

    [Fact]
    public async Task SystemPrompt_Includes_SubAgent_Guidance_And_Model_Catalog()
    {
        var options = ParentOptions();
        options.SubAgents = new SubAgentOptions { DefaultClient = new CapturingClient() };
        options.SubAgents.AvailableModels.Add(new SubAgentModelInfo(
            "reviewer", "Thorough code review,\nbug hunting.", 200_000, supportsVision: true)
        {
            ReasoningEffort = ReasoningEffort.High,
            MaxSteps = 30
        });
        var client = new CapturingClient("done");
        await using var agent = new CodingAgent(client, options);

        await agent.ExecuteAsync("hello", TestContext.Current.CancellationToken);

        var system = client.ReceivedMessages[0].First(m => m.Role == ChatRole.System).Text ?? string.Empty;
        Assert.Contains("delegate self-contained subtasks", system);
        Assert.Contains("cancel_sub_agent", system);
        Assert.Contains("reviewer", system);
        Assert.Contains("context=200000", system);
        Assert.Contains("reasoning=high", system);
        Assert.Contains("max_steps=30", system);
        Assert.Contains("vision", system);
        Assert.Contains("Thorough code review, bug hunting.", system);
        Assert.DoesNotContain("Thorough code review,\nbug hunting.", system);
    }

    [Fact]
    public async Task CodingAgent_Registers_Cancel_Sub_Agent_Tool()
    {
        var options = ParentOptions();
        options.SubAgents = new SubAgentOptions { DefaultClient = new CapturingClient() };
        var client = new CapturingClient("done");
        await using var agent = new CodingAgent(client, options);

        await agent.ExecuteAsync("hello", TestContext.Current.CancellationToken);

        var names = client.ReceivedOptions[^1]?.Tools?.OfType<AIFunction>().Select(f => f.Name).ToList() ?? [];
        Assert.Contains("cancel_sub_agent", names);
    }
}
