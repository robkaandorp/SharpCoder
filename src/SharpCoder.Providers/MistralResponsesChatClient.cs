using System.ClientModel;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;

namespace SharpCoder.Providers;

/// <summary>
/// Stateless guard decorator over Mistral's <c>OpenAIResponsesChatClient</c>.
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><description>Rejects caller-supplied <see cref="ChatOptions.ConversationId"/> and
///   <see cref="ChatOptions.ContinuationToken"/> rather than silently stripping them.</description></item>
///   <item><description>Guarantees response and streaming update <c>ConversationId</c> and
///   <c>ContinuationToken</c> are always <see langword="null"/>.</description></item>
///   <item><description>Holds streaming <see cref="FunctionCallContent"/> updates until the stream
///   completes cleanly (a terminal response event with no error), so a failed, incomplete, or
///   truncated stream never causes the caller to execute a tool call.</description></item>
///   <item><description>Converts any leaked provider or transport exceptions into brand-new,
///   bounded, credential-free <see cref="MistralApiException"/>s without retaining raw inner
///   exception chains, and intercepts <see cref="ErrorContent"/> updates.</description></item>
/// </list>
/// </remarks>
internal sealed class MistralResponsesChatClient : DelegatingChatClient
{
    private const int MaxErrorMessageLength = 512;
    private readonly string _apiKey;

    internal MistralResponsesChatClient(IChatClient innerClient, string apiKey)
        : base(innerClient)
    {
        ArgumentNullException.ThrowIfNull(innerClient);
        _apiKey = apiKey ?? string.Empty;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfStatefulOptionsSupplied(options);

        var previousObservation = MistralResponseObservation.Current.Value;
        var observation = new MistralResponseObservation();
        MistralResponseObservation.Current.Value = observation;

        ChatResponse response;
        try
        {
            response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (MistralApiException)
        {
            throw;
        }
        catch (InvalidOperationException ex) when (IsStatelessRejection(ex))
        {
            throw;
        }
        catch (Exception ex) when (ex is ClientResultException or HttpRequestException or FormatException)
        {
            throw SanitizeException(ex);
        }
        finally
        {
            MistralResponseObservation.Current.Value = previousObservation;
        }

        // Check for any ErrorContent surfaced on a non-streaming response.
        var errorContent = response.Messages
            .SelectMany(m => m.Contents)
            .OfType<ErrorContent>()
            .FirstOrDefault();
        if (errorContent is not null)
        {
            throw BuildErrorContentException(errorContent);
        }

        if (response.FinishReason is null && observation.IncompleteReason is not null)
            response.FinishReason = MapIncompleteFinishReason(observation.IncompleteReason);

        response.ConversationId = null;
        response.ContinuationToken = null;
        return response;
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfStatefulOptionsSupplied(options);
        return StreamAsync(messages, options, cancellationToken);
    }

    private async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Re-validate at enumeration time in case caller mutated options after creating the enumerable.
        ThrowIfStatefulOptionsSupplied(options);

        var previousObservation = MistralResponseObservation.Current.Value;
        var observation = new MistralResponseObservation();
        MistralResponseObservation.Current.Value = observation;

        List<ChatResponseUpdate>? pendingToolCallUpdates = null;
        var sawFinishReason = false;

        try
        {
            var source = base.GetStreamingResponseAsync(messages, options, cancellationToken);
            await using var enumerator = source.GetAsyncEnumerator(cancellationToken);

            // Buffer updates carrying FunctionCallContent until the SSE stream reaches a clean terminal
            // response event. If the stream ends with response.failed, response.incomplete, an SSE error,
            // or premature EOF, MistralSseTimestampNormalizingStream throws before MoveNextAsync returns
            // false, ensuring zero tool calls are ever surfaced or executed.
            while (true)
            {
                bool moved;
                try
                {
                    moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (MistralApiException)
                {
                    throw;
                }
                catch (InvalidOperationException ex) when (IsStatelessRejection(ex))
                {
                    throw;
                }
                catch (Exception ex) when (ex is ClientResultException or HttpRequestException or FormatException)
                {
                    throw SanitizeException(ex);
                }

                if (!moved)
                    break;

                var update = enumerator.Current;
                update.ConversationId = null;
                update.ContinuationToken = null;
                if (update.FinishReason is not null)
                    sawFinishReason = true;

                var errorContent = update.Contents.OfType<ErrorContent>().FirstOrDefault();
                if (errorContent is not null)
                    throw BuildErrorContentException(errorContent);

                if (update.Contents.OfType<FunctionCallContent>().Any())
                {
                    pendingToolCallUpdates ??= [];
                    pendingToolCallUpdates.Add(update);
                    continue;
                }

                yield return update;
            }
        }
        finally
        {
            MistralResponseObservation.Current.Value = previousObservation;
        }

        if (observation.IncompleteReason is not null)
        {
            if (!sawFinishReason)
            {
                yield return new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    FinishReason = MapIncompleteFinishReason(observation.IncompleteReason),
                };
            }
            yield break;
        }

        if (pendingToolCallUpdates is not null)
        {
            foreach (var toolUpdate in pendingToolCallUpdates)
                yield return toolUpdate;
        }
    }

    private static ChatFinishReason MapIncompleteFinishReason(string reason)
        => reason.ToLowerInvariant() switch
        {
            "max_output_tokens" => ChatFinishReason.Length,
            "content_filter" => ChatFinishReason.ContentFilter,
            _ => new ChatFinishReason("incomplete"),
        };

    private static void ThrowIfStatefulOptionsSupplied(ChatOptions? options)
    {
        if (!string.IsNullOrEmpty(options?.ConversationId))
        {
            throw new InvalidOperationException(
                "Mistral's Responses API is stateless and does not support ConversationId. " +
                "Pass ConversationId = null and supply the full message history.");
        }

        if (options?.ContinuationToken is not null)
        {
            throw new InvalidOperationException(
                "Mistral's Responses API is stateless and does not support ContinuationToken.");
        }
    }

    private static bool IsStatelessRejection(InvalidOperationException ex)
        => ex.Message.Contains("stateless", StringComparison.OrdinalIgnoreCase);

    private MistralApiException BuildErrorContentException(ErrorContent error)
    {
        var code = MistralResponsesHandler.SanitizeAndRedact(error.ErrorCode, _apiKey, 64);
        var msg = MistralResponsesHandler.SanitizeAndRedact(error.Message, _apiKey, MaxErrorMessageLength);
        var sb = new StringBuilder("Mistral API error");
        if (!string.IsNullOrEmpty(code))
            sb.Append($" [{code}]");
        if (!string.IsNullOrEmpty(msg))
            sb.Append($": {msg}");
        else
            sb.Append('.');
        return new MistralApiException(sb.ToString());
    }

    private MistralApiException SanitizeException(Exception ex)
    {
        int? status = ex is ClientResultException cre && cre.Status > 0 ? cre.Status : null;

        // Walk the exception chain only for safe status/overflow detection, scrubbing _apiKey at
        // every level and NEVER attaching the raw exception as InnerException.
        var overflowDetected = false;
        string? primaryMessage = null;
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            var cleaned = MistralResponsesHandler.SanitizeAndRedact(cur.Message, _apiKey, MaxErrorMessageLength);
            if (cleaned.Contains("invalid_request_prompt_too_long", StringComparison.OrdinalIgnoreCase) ||
                cleaned.Contains("maximum context length", StringComparison.OrdinalIgnoreCase))
            {
                overflowDetected = true;
            }

            primaryMessage ??= string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
        }

        var sb = new StringBuilder();
        sb.Append(status is { } s ? $"Mistral API error (HTTP {s})" : "Mistral API error");
        if (overflowDetected && (primaryMessage is null ||
            (!primaryMessage.Contains("invalid_request_prompt_too_long", StringComparison.OrdinalIgnoreCase) &&
             !primaryMessage.Contains("maximum context length", StringComparison.OrdinalIgnoreCase))))
        {
            sb.Append(" [invalid_request_prompt_too_long]");
        }

        if (!string.IsNullOrEmpty(primaryMessage))
            sb.Append($": {primaryMessage}");
        else
            sb.Append('.');

        return new MistralApiException(sb.ToString(), status);
    }
}
