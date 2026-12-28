using System.Runtime.CompilerServices;

namespace SharpCoder.Cli;

/// <summary>
/// Wraps an agent update stream for one CLI turn, attaching <see cref="SessionArtifactRenderFacts"/>
/// published by <see cref="SessionArtifactTools"/> to matching <see cref="ToolCallUpdate"/> events.
/// </summary>
internal static class SessionArtifactFactsStream
{
    public static IAsyncEnumerable<StreamingUpdate> Wrap(
        IAsyncEnumerable<StreamingUpdate> updates,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(updates);
        return new WrappedStream(updates, ct);
    }

    private sealed class WrappedStream(
        IAsyncEnumerable<StreamingUpdate> inner,
        CancellationToken ct) : IAsyncEnumerable<StreamingUpdate>
    {
        public IAsyncEnumerator<StreamingUpdate> GetAsyncEnumerator(
            CancellationToken cancellationToken = default)
        {
            var effectiveCt = cancellationToken.CanBeCanceled
                ? ct.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken)
                    : null
                : null;
            var token = effectiveCt?.Token ?? (ct.CanBeCanceled ? ct : cancellationToken);
            return new WrappedEnumerator(inner.GetAsyncEnumerator(token), effectiveCt);
        }
    }

    private sealed class WrappedEnumerator(
        IAsyncEnumerator<StreamingUpdate> inner,
        CancellationTokenSource? linkedCts) : IAsyncEnumerator<StreamingUpdate>
    {
        private readonly SessionArtifactFactsChannel _channel = new();

        public StreamingUpdate Current { get; private set; } = null!;

        public async ValueTask<bool> MoveNextAsync()
        {
            // AsyncLocal mutations inside an `async IAsyncEnumerable` iterator are undone at every
            // `yield return` by the iterator's ExecutionContext restore. Installing our channel on
            // each inner MoveNextAsync() call (and restoring the outer value in finally) keeps it
            // visible across awaits inside the agent stream without leaking to callers.
            var previous = SessionArtifactFactsContext.EnterTurn(_channel);
            bool hasNext;
            try
            {
                hasNext = await inner.MoveNextAsync().ConfigureAwait(false);
            }
            finally
            {
                SessionArtifactFactsContext.ExitTurn(previous);
            }

            if (!hasNext)
                return false;

            var update = inner.Current;
            if (update.Kind == StreamingUpdateKind.ToolCallStarted)
                _channel.BeginToolCall(update.ToolCall);
            else if (update.Kind == StreamingUpdateKind.ToolCallCompleted)
                _channel.CompleteToolCall(update.ToolCall);
            else if (update.Kind == StreamingUpdateKind.RoundProgress)
                _channel.ResetBatchAttachmentCount();

            Current = update;
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await inner.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                linkedCts?.Dispose();
            }
        }
    }
}
