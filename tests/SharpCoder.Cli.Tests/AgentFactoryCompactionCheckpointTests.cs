using System.Reflection;
using Microsoft.Extensions.AI;

namespace SharpCoder.Cli.Tests;

public class AgentFactoryCompactionCheckpointTests
{
    [Fact]
    public async Task CreateAsync_WiresHostCompactionCheckpointHook()
    {
        using var root = new SessionTestRoot();
        Func<CompactionCheckpoint, CancellationToken, ValueTask> hook =
            (_, _) => ValueTask.CompletedTask;
        var client = new StubClient();
        await using var factory = new AgentFactory(
            root.Options(),
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => client)
        {
            CompactionCheckpointHook = hook,
        };

        await factory.CreateAsync();

        var agentOptions = (AgentOptions?)typeof(AgentFactory)
            .GetField("_agentOptions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(factory);
        Assert.NotNull(agentOptions);
        Assert.Same(hook, agentOptions!.OnCompactionCheckpointAsync);
    }

    private sealed class StubClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
