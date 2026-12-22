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
///   <item><description>Retries transient HTTP 200 SSE stream errors (such as Mistral's gateway
///   reporting <c>The downstream completion stream was invalid or interrupted.</c> or premature EOF)
///   with exponential backoff when no visible assistant output has been yielded yet, matching
///   <see cref="CopilotChatCompletionsClient"/>.</description></item>
///   <item><description>Converts any leaked provider or transport exceptions into brand-new,
///   bounded, credential-free <see cref="MistralApiException"/>s without retaining raw inner
///   exception chains, and intercepts <see cref="ErrorContent"/> updates.</description></item>
/// </list>
/// </remarks>
internal sealed class MistralResponsesChatClient : DelegatingChatClient
{
    internal const int DefaultMaxStreamingErrorRetries = 3;
    internal static readonly TimeSpan DefaultStreamingRetryBaseDelay = TimeSpan.FromSeconds(1);

    private const int MaxErrorMessageLength = 512;
    private const int MaxBufferedPreVisibleUpdates = 4096;
    private const int MaxBufferedContentChars = 256 * 1024;

    private readonly string _apiKey;
    private readonly int _maxStreamingErrorRetries;
    private readonly TimeSpan _streamingRetryBaseDelay;

    internal MistralResponsesChatClient(
        IChatClient innerClient,
        string apiKey,
        int maxStreamingErrorRetries = DefaultMaxStreamingErrorRetries,
        TimeSpan? streamingRetryBaseDelay = null)
        : base(innerClient)
    {
        ArgumentNullException.ThrowIfNull(innerClient);
        _apiKey = apiKey ?? string.Empty;
        _maxStreamingErrorRetries = Math.Max(0, maxStreamingErrorRetries);
        _streamingRetryBaseDelay = streamingRetryBaseDelay ?? DefaultStreamingRetryBaseDelay;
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

        // Materialize once so a transient SSE retry can re-enumerate the same message sequence.
        var messageList = messages as IList<ChatMessage> ?? messages.ToList();

        for (var attempt = 0; ; attempt++)
        {
            var previousObservation = MistralResponseObservation.Current.Value;
            var observation = new MistralResponseObservation();
            MistralResponseObservation.Current.Value = observation;

            List<ChatResponseUpdate>? pendingPreVisibleUpdates = null;
            List<ChatResponseUpdate>? pendingToolSuffixUpdates = null;
            var bufferingToolSuffix = false;
            var bufferedContentChars = 0;
            var yieldedVisibleContent = false;
            var sawFinishReason = false;
            MistralApiException? retryableFailure = null;

            try
            {
                var source = base.GetStreamingResponseAsync(messageList, options, cancellationToken);
                await using var enumerator = source.GetAsyncEnumerator(cancellationToken);

                // Hold pre-visible updates (empty lifecycle/metadata + bounded reasoning deltas) until
                // the first visible output arrives or the stream completes cleanly, and ALWAYS hold
                // FunctionCallContent updates until clean stream completion. This lets transient HTTP 200
                // SSE failures retry cleanly without duplicating output or executing partial tool calls.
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
                    catch (MistralApiException ex)
                    {
                        if (ex.IsTransientStreamError && !yieldedVisibleContent && attempt < _maxStreamingErrorRetries)
                        {
                            retryableFailure = ex;
                            break;
                        }
                        throw;
                    }
                    catch (InvalidOperationException ex) when (IsStatelessRejection(ex))
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is ClientResultException or HttpRequestException or IOException or FormatException)
                    {
                        // The SDK can wrap the handler's sanitized exception or a transport
                        // failure. Retry only the former's explicit transient marker or a
                        // status-less transport failure; never replay a deterministic HTTP error.
                        var mistralEx = FindMistralException(ex);
                        if (mistralEx is not null)
                        {
                            if (mistralEx.IsTransientStreamError && !yieldedVisibleContent &&
                                attempt < _maxStreamingErrorRetries)
                            {
                                retryableFailure = mistralEx;
                                break;
                            }
                            throw mistralEx;
                        }

                        // Only retry unwrapped transport failures that occurred AFTER HTTP 200 SSE
                        // headers arrived. Pre-response transport failures were already retried by
                        // Polly; retrying them here would multiply attempts (4 x 4 = 16).
                        var isPost200Transport = observation.ReceivedHttp200Stream &&
                                                 ContainsTransportException(ex) &&
                                                 ex is not ClientResultException { Status: > 0 };
                        if (isPost200Transport)
                        {
                            var transportEx = SanitizeException(ex, isTransientStreamError: true);
                            if (!yieldedVisibleContent && attempt < _maxStreamingErrorRetries)
                            {
                                retryableFailure = transportEx;
                                break;
                            }
                            throw transportEx;
                        }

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
                    {
                        var errorEx = BuildErrorContentException(errorContent, isFromSseStream: true);
                        if (errorEx.IsTransientStreamError && !yieldedVisibleContent && attempt < _maxStreamingErrorRetries)
                        {
                            retryableFailure = errorEx;
                            break;
                        }
                        throw errorEx;
                    }

                    if (update.Contents.OfType<FunctionCallContent>().Any())
                    {
                        // Once a tool call is seen, buffer the complete suffix in original order.
                        // Yielding later text while holding the call would reorder the assembled
                        // response, and releasing the call before a clean terminal event is unsafe.
                        bufferingToolSuffix = true;
                        pendingToolSuffixUpdates ??= [];
                        if (pendingPreVisibleUpdates is not null)
                        {
                            pendingToolSuffixUpdates.AddRange(pendingPreVisibleUpdates);
                            pendingPreVisibleUpdates = null;
                        }
                        pendingToolSuffixUpdates.Add(update);
                        bufferedContentChars += CountBufferedContentChars(update);
                        ThrowIfToolSuffixBufferExceeded(pendingToolSuffixUpdates.Count, bufferedContentChars);
                        continue;
                    }

                    if (bufferingToolSuffix)
                    {
                        pendingToolSuffixUpdates!.Add(update);
                        bufferedContentChars += CountBufferedContentChars(update);
                        ThrowIfToolSuffixBufferExceeded(pendingToolSuffixUpdates.Count, bufferedContentChars);
                        continue;
                    }

                    if (!yieldedVisibleContent)
                    {
                        if (HasVisibleOutput(update))
                        {
                            if (pendingPreVisibleUpdates is not null)
                            {
                                foreach (var buffered in pendingPreVisibleUpdates)
                                    yield return buffered;
                                pendingPreVisibleUpdates = null;
                                bufferedContentChars = 0;
                            }

                            yieldedVisibleContent = true;
                            yield return update;
                            continue;
                        }

                        bufferedContentChars += CountBufferedContentChars(update);
                        pendingPreVisibleUpdates ??= [];
                        pendingPreVisibleUpdates.Add(update);

                        if (pendingPreVisibleUpdates.Count >= MaxBufferedPreVisibleUpdates ||
                            bufferedContentChars >= MaxBufferedContentChars)
                        {
                            foreach (var buffered in pendingPreVisibleUpdates)
                                yield return buffered;
                            pendingPreVisibleUpdates = null;
                            bufferedContentChars = 0;
                            // Once anything has been yielded, a retry could duplicate output.
                            yieldedVisibleContent = true;
                        }

                        continue;
                    }

                    yield return update;
                }
            }
            finally
            {
                MistralResponseObservation.Current.Value = previousObservation;
            }

            if (retryableFailure is not null)
            {
                var delay = ComputeRetryDelay(_streamingRetryBaseDelay, attempt);
                Console.Error.WriteLine(
                    $"[Resilience] Mistral SSE retry #{attempt} after {delay.TotalSeconds:F0}s — {retryableFailure.Message}");
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (observation.IncompleteReason is not null)
            {
                // The handler normally rejects this case itself. Keep a second fail-closed
                // check here so a malformed/incomplete terminal event can never release a
                // buffered function call.
                if (bufferingToolSuffix)
                {
                    throw new MistralApiException(
                        "Mistral stream ended with status 'incomplete' while emitting tool call(s).");
                }

                if (pendingPreVisibleUpdates is not null)
                {
                    foreach (var buffered in pendingPreVisibleUpdates)
                        yield return buffered;
                }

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

            if (pendingToolSuffixUpdates is not null)
            {
                foreach (var toolUpdate in pendingToolSuffixUpdates)
                    yield return toolUpdate;
            }
            else if (pendingPreVisibleUpdates is not null)
            {
                foreach (var buffered in pendingPreVisibleUpdates)
                    yield return buffered;
            }

            yield break;
        }
    }

    private static bool HasVisibleOutput(ChatResponseUpdate update)
    {
        if (!string.IsNullOrEmpty(update.Text))
            return true;

        foreach (var content in update.Contents)
        {
            if (content is TextContent { Text.Length: > 0 } or DataContent)
                return true;
        }

        return false;
    }

    private static int CountBufferedContentChars(ChatResponseUpdate update)
    {
        var count = 0;
        foreach (var content in update.Contents)
        {
            count += content switch
            {
                TextContent text => text.Text.Length,
                TextReasoningContent reasoning => reasoning.Text.Length,
                DataContent data => data.Data.Length,
                _ => 0,
            };
        }
        return count;
    }

    private static void ThrowIfToolSuffixBufferExceeded(int updateCount, int contentChars)
    {
        if (updateCount >= MaxBufferedPreVisibleUpdates || contentChars >= MaxBufferedContentChars)
        {
            // Failing closed is preferable to unbounded buffering or executing a call from a
            // stream whose terminal event has not been validated.
            throw new MistralApiException("Mistral streaming tool-call buffer limit exceeded.");
        }
    }

    private static TimeSpan ComputeRetryDelay(TimeSpan baseDelay, int attempt)
    {
        if (baseDelay <= TimeSpan.Zero) return TimeSpan.Zero;
        var multiplier = 1 << Math.Min(attempt, 4);
        return TimeSpan.FromTicks(baseDelay.Ticks * multiplier);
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

    private MistralApiException BuildErrorContentException(ErrorContent error, bool isFromSseStream = false)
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

        var isTransient = isFromSseStream &&
                          MistralResponsesHandler.IsTransientStreamError(code, code, msg);
        return new MistralApiException(sb.ToString(), isTransientStreamError: isTransient);
    }

    private static MistralApiException? FindMistralException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is MistralApiException mistralEx)
                return mistralEx;
        }
        return null;
    }

    private static bool ContainsTransportException(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException or IOException)
                return true;
        }
        return false;
    }

    private MistralApiException SanitizeException(Exception ex, bool isTransientStreamError = false)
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

        return new MistralApiException(sb.ToString(), status, isTransientStreamError);
    }
}
