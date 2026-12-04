using Microsoft.Extensions.AI;

namespace SharpCoder.Providers.Tests;

/// <summary>A minimal <see cref="IChatClient"/> that records what it was handed.</summary>
internal sealed class RecordingChatClient : IChatClient
{
    public ChatOptions? LastOptions { get; private set; }
    public bool Disposed { get; private set; }
    public (Type, object?)? LastServiceRequest { get; private set; }
    public ChatClientMetadata Metadata { get; } = new("recording", new Uri("https://example.invalid"), "test-model");

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        LastOptions = options;
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        LastOptions = options;
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        LastServiceRequest = (serviceType, serviceKey);
        if (serviceKey is not null) return null;
        if (serviceType == typeof(ChatClientMetadata)) return Metadata;
        if (serviceType == typeof(RecordingChatClient)) return this;
        return null;
    }

    public void Dispose() => Disposed = true;
}
