using Microsoft.Extensions.AI;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SharpCoder.Providers;

/// <summary>
/// Correlates Copilot chat-completions <c>reasoning_opaque</c> thought signatures and streaming
/// <c>finish_reason="error"</c> observations between <see cref="CopilotChatCompletionsClient"/>
/// (at the <see cref="IChatClient"/> layer) and <see cref="CopilotChatCompletionsBridgeHandler"/>
/// (at the HTTP transport layer).
/// </summary>
/// <remarks>
/// <para>
/// GitHub Copilot's Gemini 4 chat-completions models (such as <c>gemini-4-hydrogen</c>) return an
/// encrypted, model-bound <c>reasoning_opaque</c> field on assistant tool-call messages and SSE
/// deltas, and require that exact signature to be replayed on subsequent requests containing those
/// assistant <c>tool_calls</c>. The OpenAI .NET SDK discards <c>reasoning_opaque</c> during
/// deserialization and cannot emit it when serializing outbound <see cref="ChatMessage"/> items.
/// </para>
/// <para>
/// Additionally, Copilot can signal an explicit provider failure inside an HTTP 200 SSE stream via
/// <c>"finish_reason":"error"</c>. Because <see cref="ChatClientFactory.CopilotChoiceMergingHandler"/>
/// intentionally performs zero reads on <c>text/event-stream</c> responses so streaming headers are
/// never blocked, an SSE error chunk reaches the OpenAI SDK parser and throws an opaque
/// <c>ArgumentOutOfRangeException("Unknown ChatFinishReason value ... error")</c> with no retry.
/// </para>
/// <para>
/// This store bridges both gaps using an <see cref="AsyncLocal{T}"/> per-call scope so no custom
/// HTTP header is emitted on the wire, no request body bytes are perturbed when there is nothing to
/// inject/rewrite, and concurrent calls on a shared client stay strictly isolated.
/// </para>
/// </remarks>
internal sealed class CopilotChatCompletionsBridge
{
    /// <summary>
    /// <see cref="ChatMessage.AdditionalProperties"/> key storing the captured
    /// <c>reasoning_opaque</c> signature so it survives <c>AgentSession</c> JSON save/load/fork.
    /// </summary>
    internal const string ReasoningOpaqueProperty = "sharpcoder.copilot.reasoning_opaque";

    /// <summary>
    /// <see cref="ChatMessage.AdditionalProperties"/> key storing the Copilot model ID that issued
    /// <see cref="ReasoningOpaqueProperty"/>, preventing cross-model signature replay.
    /// </summary>
    internal const string ReasoningOpaqueModelProperty = "sharpcoder.copilot.reasoning_opaque_model";

    /// <summary>
    /// Represents a validated <c>reasoning_opaque</c> signature carried on a single assistant
    /// message with tool calls.
    /// </summary>
    internal sealed record MessageSignature(
        string ReasoningOpaque,
        string? ModelId,
        IReadOnlyList<string> ToolCallIds);

    /// <summary>
    /// Per-call state shared between <see cref="CopilotChatCompletionsClient"/> and
    /// <see cref="CopilotChatCompletionsBridgeHandler"/> via <see cref="AsyncLocal{T}"/>.
    /// </summary>
    internal sealed class CallContext
    {
        private readonly object _gate = new();
        private string? _capturedReasoningOpaque;
        private string? _capturedResponseModel;
        private bool _sawStreamingErrorFinishReason;

        internal CallContext(string targetModel, IReadOnlyList<MessageSignature> outboundSignatures)
        {
            TargetModel = targetModel;
            OutboundSignatures = outboundSignatures;
        }

        /// <summary>The Copilot model ID targeted by this call.</summary>
        internal string TargetModel { get; }

        /// <summary>
        /// Validated signatures extracted from the caller's <see cref="ChatMessage"/> history for
        /// this call, used by the HTTP handler to inject <c>reasoning_opaque</c> onto matching
        /// outbound assistant <c>tool_calls</c> messages.
        /// </summary>
        internal IReadOnlyList<MessageSignature> OutboundSignatures { get; }

        /// <summary>Records the <c>reasoning_opaque</c> signature observed in a response.</summary>
        internal void RecordCapturedReasoningOpaque(string reasoningOpaque, string? responseModel)
        {
            if (string.IsNullOrEmpty(reasoningOpaque)) return;
            lock (_gate)
            {
                _capturedReasoningOpaque = reasoningOpaque;
                if (!string.IsNullOrWhiteSpace(responseModel))
                    _capturedResponseModel = responseModel;
            }
        }

        /// <summary>Marks that the response stream emitted <c>finish_reason="error"</c>.</summary>
        internal void MarkStreamingErrorFinishReason()
        {
            lock (_gate)
            {
                _sawStreamingErrorFinishReason = true;
            }
        }

        /// <summary>Returns the captured <c>reasoning_opaque</c> and its issuing model, if any.</summary>
        internal (string? ReasoningOpaque, string? ModelId) GetCapturedSignature()
        {
            lock (_gate)
            {
                return (_capturedReasoningOpaque, _capturedResponseModel ?? TargetModel);
            }
        }

        /// <summary>Whether the HTTP response stream emitted <c>finish_reason="error"</c>.</summary>
        internal bool SawStreamingErrorFinishReason
        {
            get
            {
                lock (_gate)
                {
                    return _sawStreamingErrorFinishReason;
                }
            }
        }

        /// <summary>Clears response-side observations before a streaming retry attempt.</summary>
        internal void ResetForRetry()
        {
            lock (_gate)
            {
                _capturedReasoningOpaque = null;
                _capturedResponseModel = null;
                _sawStreamingErrorFinishReason = false;
            }
        }
    }

    private readonly AsyncLocal<CallContext?> _current = new();

    /// <summary>Gets the active call context for the current async flow, or <see langword="null"/>.</summary>
    internal CallContext? Current => _current.Value;

    /// <summary>Establishes <paramref name="context"/> as active for the current async flow.</summary>
    internal Scope Enter(CallContext context)
    {
        var previous = _current.Value;
        _current.Value = context;
        return new Scope(this, previous);
    }

    internal readonly struct Scope : IDisposable
    {
        private readonly CopilotChatCompletionsBridge _bridge;
        private readonly CallContext? _previous;

        internal Scope(CopilotChatCompletionsBridge bridge, CallContext? previous)
        {
            _bridge = bridge;
            _previous = previous;
        }

        public void Dispose() => _bridge._current.Value = _previous;
    }

    /// <summary>
    /// Reports whether <paramref name="model"/> is a Copilot Gemini 4 chat-completions model that
    /// enforces model-bound <c>reasoning_opaque</c> thought signatures on historical assistant
    /// <c>tool_calls</c> messages.
    /// </summary>
    internal static bool RequiresGeminiThoughtSignatures(string? model) =>
        !string.IsNullOrWhiteSpace(model)
        && model.StartsWith("gemini-4", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Extracts any persisted <c>reasoning_opaque</c> signatures attached to assistant messages (either
    /// on <see cref="ChatMessage.AdditionalProperties"/> or on a <see cref="FunctionCallContent"/>'s
    /// <see cref="AIContent.AdditionalProperties"/>) in <paramref name="messages"/>.
    /// </summary>
    internal static IReadOnlyList<MessageSignature> ExtractSignatures(IEnumerable<ChatMessage> messages)
    {
        List<MessageSignature>? signatures = null;
        foreach (var msg in messages)
        {
            if (msg is null || msg.Role != ChatRole.Assistant) continue;

            var functionCalls = msg.Contents.OfType<FunctionCallContent>().ToArray();
            if (functionCalls.Length == 0) continue;

            var callIds = functionCalls
                .Select(fc => fc.CallId)
                .Where(id => !string.IsNullOrEmpty(id))
                .ToArray();
            if (callIds.Length == 0) continue;

            string? opaque = null;
            string? sigModel = null;

            // Check FunctionCallContent.AdditionalProperties first (populated on both streaming and
            // non-streaming paths and preserved through ToChatResponse() and AgentSession JSON
            // serialization), then fall back to ChatMessage.AdditionalProperties.
            foreach (var fc in functionCalls)
            {
                if (TryReadStringProperty(fc.AdditionalProperties, ReasoningOpaqueProperty, out var fcOpaque)
                    && !string.IsNullOrEmpty(fcOpaque))
                {
                    opaque = fcOpaque;
                    TryReadStringProperty(fc.AdditionalProperties, ReasoningOpaqueModelProperty, out sigModel);
                    break;
                }
            }

            if (string.IsNullOrEmpty(opaque)
                && TryReadStringProperty(msg.AdditionalProperties, ReasoningOpaqueProperty, out var msgOpaque)
                && !string.IsNullOrEmpty(msgOpaque))
            {
                opaque = msgOpaque;
                TryReadStringProperty(msg.AdditionalProperties, ReasoningOpaqueModelProperty, out sigModel);
            }

            if (string.IsNullOrEmpty(opaque)) continue;

            signatures ??= new List<MessageSignature>();
            signatures.Add(new MessageSignature(opaque, sigModel, callIds));
        }

        return signatures is null ? Array.Empty<MessageSignature>() : signatures;
    }

    /// <summary>
    /// Attaches a captured <c>reasoning_opaque</c> signature to a <see cref="ChatMessage"/> and
    /// its first <see cref="FunctionCallContent"/> (if any), so it survives both direct inspection
    /// and <c>AgentSession</c> JSON save/load/fork.
    /// </summary>
    internal static void AttachSignature(ChatMessage message, string reasoningOpaque, string? modelId)
    {
        if (string.IsNullOrEmpty(reasoningOpaque)) return;

        message.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        message.AdditionalProperties[ReasoningOpaqueProperty] = reasoningOpaque;
        if (!string.IsNullOrWhiteSpace(modelId))
            message.AdditionalProperties[ReasoningOpaqueModelProperty] = modelId;

        if (message.Contents.OfType<FunctionCallContent>().FirstOrDefault() is { } fc)
            AttachSignature(fc, reasoningOpaque, modelId);
    }

    /// <summary>
    /// Attaches a captured <c>reasoning_opaque</c> signature to an <see cref="AIContent"/> item
    /// (such as a <see cref="FunctionCallContent"/>) so <c>ToChatResponse()</c> preserves it on the
    /// assembled assistant <see cref="ChatMessage"/> and <c>AgentSession</c> persists it in JSON.
    /// </summary>
    internal static void AttachSignature(AIContent content, string reasoningOpaque, string? modelId)
    {
        if (string.IsNullOrEmpty(reasoningOpaque)) return;

        content.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        content.AdditionalProperties[ReasoningOpaqueProperty] = reasoningOpaque;
        if (!string.IsNullOrWhiteSpace(modelId))
            content.AdditionalProperties[ReasoningOpaqueModelProperty] = modelId;
    }

    /// <summary>
    /// Attaches a captured <c>reasoning_opaque</c> signature to a <see cref="ChatResponseUpdate"/>'s
    /// <see cref="ChatResponseUpdate.AdditionalProperties"/>.
    /// </summary>
    internal static void AttachSignature(ChatResponseUpdate update, string reasoningOpaque, string? modelId)
    {
        if (string.IsNullOrEmpty(reasoningOpaque)) return;

        update.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        update.AdditionalProperties[ReasoningOpaqueProperty] = reasoningOpaque;
        if (!string.IsNullOrWhiteSpace(modelId))
            update.AdditionalProperties[ReasoningOpaqueModelProperty] = modelId;
    }

    /// <summary>
    /// Reads a string value from <see cref="AdditionalPropertiesDictionary"/>, handling both live
    /// <see cref="string"/> values and <see cref="JsonElement"/> strings produced after
    /// <c>AgentSession</c> JSON deserialization.
    /// </summary>
    internal static bool TryReadStringProperty(
        AdditionalPropertiesDictionary? properties, string key, out string? value)
    {
        value = null;
        if (properties is null || !properties.TryGetValue(key, out var raw) || raw is null)
            return false;

        switch (raw)
        {
            case string s:
                value = s;
                return true;
            case JsonElement { ValueKind: JsonValueKind.String } el:
                value = el.GetString();
                return value is not null;
            default:
                return false;
        }
    }
}

/// <summary>
/// <see cref="DelegatingChatClient"/> for Copilot's <c>/chat/completions</c> path that:
/// <list type="bullet">
/// <item>
/// Correlates outbound <c>reasoning_opaque</c> thought signatures from <see cref="ChatMessage.AdditionalProperties"/>
/// into the HTTP handler and attaches newly captured signatures back onto responses/streaming updates
/// so they persist across turns and <c>AgentSession</c> saves;
/// </item>
/// <item>
/// Intercepts HTTP 200 SSE <c>finish_reason="error"</c> failures (which otherwise surface as the
/// OpenAI SDK's <c>ArgumentOutOfRangeException("Unknown ChatFinishReason value ... error")</c>),
/// retries transparently when no content or tool calls have been yielded yet, and otherwise
/// surfaces a controlled <see cref="HttpRequestException"/> carrying
/// <see cref="ChatClientFactory.CopilotChoiceMergingHandler.ProviderErrorFinishReasonMessage"/>.
/// </item>
/// </list>
/// </summary>
internal sealed class CopilotChatCompletionsClient : DelegatingChatClient
{
    internal const int DefaultMaxStreamingErrorRetries = 3;
    internal static readonly TimeSpan DefaultStreamingRetryBaseDelay = TimeSpan.FromSeconds(1);

    private readonly string _model;
    private readonly CopilotChatCompletionsBridge _bridge;
    private readonly int _maxStreamingErrorRetries;
    private readonly TimeSpan _streamingRetryBaseDelay;

    internal CopilotChatCompletionsClient(
        IChatClient innerClient,
        string model,
        CopilotChatCompletionsBridge bridge,
        int maxStreamingErrorRetries = DefaultMaxStreamingErrorRetries,
        TimeSpan? streamingRetryBaseDelay = null)
        : base(innerClient)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _model = model ?? string.Empty;
        _bridge = bridge;
        _maxStreamingErrorRetries = Math.Max(0, maxStreamingErrorRetries);
        _streamingRetryBaseDelay = streamingRetryBaseDelay ?? DefaultStreamingRetryBaseDelay;
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var messageList = messages as IList<ChatMessage> ?? messages.ToList();
        var targetModel = !string.IsNullOrWhiteSpace(options?.ModelId) ? options!.ModelId! : _model;
        var context = new CopilotChatCompletionsBridge.CallContext(
            targetModel,
            CopilotChatCompletionsBridge.ExtractSignatures(messageList));

        using (_bridge.Enter(context))
        {
            var response = await base.GetResponseAsync(messageList, options, cancellationToken)
                .ConfigureAwait(false);

            var (opaque, sigModel) = context.GetCapturedSignature();
            if (!string.IsNullOrEmpty(opaque))
            {
                var targetMessage = response.Messages.LastOrDefault(m =>
                    m.Role == ChatRole.Assistant && m.Contents.OfType<FunctionCallContent>().Any())
                    ?? response.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant);

                if (targetMessage is not null)
                    CopilotChatCompletionsBridge.AttachSignature(targetMessage, opaque, sigModel);
            }

            return response;
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var messageList = messages as IList<ChatMessage> ?? messages.ToList();
        var targetModel = !string.IsNullOrWhiteSpace(options?.ModelId) ? options!.ModelId! : _model;
        var context = new CopilotChatCompletionsBridge.CallContext(
            targetModel,
            CopilotChatCompletionsBridge.ExtractSignatures(messageList));

        for (var attempt = 0; ; attempt++)
        {
            context.ResetForRetry();
            var yieldedVisibleContent = false;
            var shouldRetry = false;
            FunctionCallContent? firstFunctionCall = null;
            var attachedToFunctionCall = false;

            using var scope = _bridge.Enter(context);
            var enumerator = base.GetStreamingResponseAsync(messageList, options, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);

            try
            {
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsStreamingErrorFinishReasonFailure(ex, context))
                    {
                        if (!yieldedVisibleContent && attempt < _maxStreamingErrorRetries)
                        {
                            shouldRetry = true;
                            break;
                        }

                        throw new HttpRequestException(
                            ChatClientFactory.CopilotChoiceMergingHandler.ProviderErrorFinishReasonMessage,
                            ex);
                    }

                    if (!hasNext)
                        break;

                    var update = enumerator.Current;

                    // Track the first FunctionCallContent object reference yielded by the stream.
                    // Microsoft.Extensions.AI's ToChatResponse() keeps the exact FunctionCallContent
                    // instance inside the assembled assistant ChatMessage (whereas it moves
                    // ChatResponseUpdate.AdditionalProperties to ChatResponse, not ChatMessage), so
                    // attaching reasoning_opaque here ensures it survives ToChatResponse() AND
                    // AgentSession JSON serialization.
                    if (firstFunctionCall is null)
                        firstFunctionCall = update.Contents.OfType<FunctionCallContent>().FirstOrDefault();

                    if (!attachedToFunctionCall && firstFunctionCall is not null)
                    {
                        var (capturedOpaque, capturedModel) = context.GetCapturedSignature();
                        if (!string.IsNullOrEmpty(capturedOpaque))
                        {
                            CopilotChatCompletionsBridge.AttachSignature(firstFunctionCall, capturedOpaque, capturedModel);
                            attachedToFunctionCall = true;
                        }
                    }

                    if (HasVisibleUpdateContent(update))
                        yieldedVisibleContent = true;

                    yield return update;
                }
            }
            finally
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            if (shouldRetry)
            {
                var delay = ComputeRetryDelay(_streamingRetryBaseDelay, attempt);
                Console.Error.WriteLine(
                    $"[Resilience] SSE retry #{attempt} after {delay.TotalSeconds:F0}s — " +
                    ChatClientFactory.CopilotChoiceMergingHandler.ProviderErrorFinishReasonMessage);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // If reasoning_opaque arrived in a trailing SSE chunk after the FunctionCallContent
            // update was yielded, attach it to the retained FunctionCallContent instance now (before
            // the caller builds ChatResponse via ToChatResponse()).
            var (opaque, sigModel) = context.GetCapturedSignature();
            if (!string.IsNullOrEmpty(opaque))
            {
                if (!attachedToFunctionCall && firstFunctionCall is not null)
                    CopilotChatCompletionsBridge.AttachSignature(firstFunctionCall, opaque, sigModel);
            }

            yield break;
        }
    }

    private static bool HasVisibleUpdateContent(ChatResponseUpdate update)
    {
        if (!string.IsNullOrEmpty(update.Text))
            return true;

        foreach (var content in update.Contents)
        {
            if (content is TextContent { Text.Length: > 0 }
                or FunctionCallContent
                or TextReasoningContent { Text.Length: > 0 }
                or DataContent)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Identifies the OpenAI SDK's <c>ArgumentOutOfRangeException("Unknown ChatFinishReason value ... error")</c>
    /// or a stream failure accompanied by an observed SSE <c>finish_reason="error"</c> chunk.
    /// </summary>
    internal static bool IsStreamingErrorFinishReasonFailure(
        Exception ex, CopilotChatCompletionsBridge.CallContext context)
    {
        if (context.SawStreamingErrorFinishReason)
            return true;

        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is ArgumentOutOfRangeException aor
                && aor.Message.Contains("ChatFinishReason", StringComparison.OrdinalIgnoreCase)
                && string.Equals(aor.ActualValue?.ToString(),
                    ChatClientFactory.CopilotChoiceMergingHandler.ProviderErrorFinishReason,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static TimeSpan ComputeRetryDelay(TimeSpan baseDelay, int attempt)
    {
        if (baseDelay <= TimeSpan.Zero) return TimeSpan.Zero;
        var multiplier = 1 << Math.Min(attempt, 4);
        return TimeSpan.FromTicks(baseDelay.Ticks * multiplier);
    }
}

/// <summary>
/// Outermost transport handler for Copilot's <c>/chat/completions</c> path, placed above
/// <see cref="Microsoft.Extensions.Http.Resilience.ResilienceHandler"/> (matching
/// <see cref="OllamaCachedUsageSniffingHandler"/>) so it:
/// <list type="bullet">
/// <item>
/// Rewrites outbound <c>/chat/completions</c> request bodies once before Polly retries: injects
/// model-matching <c>reasoning_opaque</c> signatures onto historical assistant <c>tool_calls</c>
/// messages, and for Gemini 4 models losslessly flattens any remaining unsigned or foreign-model
/// historical <c>assistant(tool_calls)</c> + <c>tool</c> exchanges into plain-text messages so
/// Gemini 4 never rejects them with <c>finish_reason="error"</c>;
/// </item>
/// <item>
/// Observes the final response (both non-streaming JSON and streaming SSE via a zero-buffering
/// content wrapper) to capture <c>reasoning_opaque</c> and detect SSE <c>finish_reason="error"</c>
/// chunks without altering <see cref="ChatClientFactory.CopilotChoiceMergingHandler"/>'s zero-read
/// SSE contract.
/// </item>
/// </list>
/// </summary>
internal sealed class CopilotChatCompletionsBridgeHandler : DelegatingHandler
{
    private readonly CopilotChatCompletionsBridge _bridge;

    internal CopilotChatCompletionsBridgeHandler(
        CopilotChatCompletionsBridge bridge, HttpMessageHandler innerHandler)
        : base(innerHandler)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var context = _bridge.Current;
        if (context is not null && request.Content is not null && IsChatCompletionsUri(request.RequestUri))
        {
            var body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var rewritten = RewriteOutboundRequestBody(body, context.TargetModel, context.OutboundSignatures);
            if (!ReferenceEquals(rewritten, body))
                request.Content = new StringContent(rewritten, Encoding.UTF8, "application/json");
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (context is null || !response.IsSuccessStatusCode || response.Content is null)
            return response;

        if (!IsChatCompletionsUri(request.RequestUri))
            return response;

        if (string.Equals(
                response.Content.Headers.ContentType?.MediaType,
                "text/event-stream",
                StringComparison.OrdinalIgnoreCase))
        {
            response.Content = new SseObservingContent(response.Content, context);
            return response;
        }

        // Non-streaming JSON response: already buffered by CopilotChoiceMergingHandler.
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        ExtractNonStreamingSignature(responseBody, context);
        return response;
    }

    internal static bool IsChatCompletionsUri(Uri? uri)
    {
        if (uri is null) return false;
        var path = uri.IsAbsoluteUri ? uri.AbsolutePath : uri.OriginalString;
        return path.TrimEnd('/').EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Rewrites an outbound <c>/chat/completions</c> JSON body:
    /// <list type="number">
    /// <item>
    /// Replays any validated <c>reasoning_opaque</c> signature from <paramref name="signatures"/>
    /// onto matching historical assistant <c>tool_calls</c> messages whenever the signature's
    /// issuing model matches the target model (or when targeting a non-Gemini model, omits foreign
    /// Gemini signatures to keep payloads clean).
    /// </item>
    /// <item>
    /// When targeting a Gemini 4 model (<see cref="CopilotChatCompletionsBridge.RequiresGeminiThoughtSignatures"/>),
    /// any historical assistant <c>tool_calls</c> message that still lacks a valid same-model
    /// <c>reasoning_opaque</c> — along with its matching <c>role:"tool"</c> result messages — is
    /// losslessly converted into plain-text <c>assistant</c>/<c>user</c> transcript messages so
    /// Gemini 4 accepts the request without triggering <c>finish_reason="error"</c> or discarding
    /// conversation history.
    /// </item>
    /// </list>
    /// Returns the original <paramref name="requestBody"/> reference unchanged when no rewrite is needed.
    /// </summary>
    internal static string RewriteOutboundRequestBody(
        string requestBody,
        string? fallbackModel,
        IReadOnlyList<CopilotChatCompletionsBridge.MessageSignature> signatures)
    {
        if (string.IsNullOrEmpty(requestBody))
            return requestBody;

        try
        {
            var root = JsonNode.Parse(requestBody) as JsonObject;
            if (root?["messages"] is not JsonArray messages || messages.Count == 0)
                return requestBody;

            var model = root["model"] is JsonValue mv && mv.TryGetValue<string>(out var bodyModel)
                && !string.IsNullOrWhiteSpace(bodyModel)
                ? bodyModel
                : fallbackModel;

            var isGemini4 = CopilotChatCompletionsBridge.RequiresGeminiThoughtSignatures(model);
            if (!isGemini4 && signatures.Count == 0)
                return requestBody;

            // Index caller-supplied signatures by tool_call id. Only signatures produced by the SAME
            // model are eligible for replay (cross-model signatures fail 100% on Gemini 4, e.g.
            // gemini-4-neon -> gemini-4-hydrogen, and should not be replayed onto another model).
            Dictionary<string, string>? signatureByCallId = null;
            if (signatures.Count > 0)
            {
                foreach (var sig in signatures)
                {
                    if (string.IsNullOrEmpty(sig.ReasoningOpaque)) continue;
                    if (!ModelsMatch(sig.ModelId, model)) continue;

                    signatureByCallId ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var callId in sig.ToolCallIds)
                        signatureByCallId.TryAdd(callId, sig.ReasoningOpaque);
                }
            }

            var modified = false;
            HashSet<string>? flattenedCallIds = null;
            var flattenedCallNames = new Dictionary<string, string>(StringComparer.Ordinal);

            // Pass 1: inject matching reasoning_opaque onto assistant tool_calls messages, or mark
            // unsigned/foreign assistant tool_calls messages for lossless flattening on Gemini 4.
            for (var i = 0; i < messages.Count; i++)
            {
                if (messages[i] is not JsonObject msg) continue;
                if (!IsRole(msg, "assistant")) continue;
                if (msg["tool_calls"] is not JsonArray { Count: > 0 } toolCalls) continue;

                var hasExistingOpaque = msg["reasoning_opaque"] is JsonValue existingVal
                    && existingVal.TryGetValue<string>(out var existingStr)
                    && !string.IsNullOrEmpty(existingStr);

                if (!hasExistingOpaque && signatureByCallId is not null)
                {
                    var matched = FindSignatureForToolCalls(toolCalls, signatureByCallId);
                    if (!string.IsNullOrEmpty(matched))
                    {
                        msg["reasoning_opaque"] = matched;
                        hasExistingOpaque = true;
                        modified = true;
                    }
                }
                else if (isGemini4 && hasExistingOpaque && signatureByCallId is null && signatures.Count > 0)
                {
                    // Defensive: if a raw message carried a reasoning_opaque while caller metadata
                    // proves this call came from a different model, strip it so it gets flattened.
                    if (HasForeignModelSignature(toolCalls, signatures, model))
                    {
                        msg.Remove("reasoning_opaque");
                        hasExistingOpaque = false;
                        modified = true;
                    }
                }

                if (isGemini4 && !hasExistingOpaque)
                {
                    flattenedCallIds ??= new HashSet<string>(StringComparer.Ordinal);
                    var flattenedText = FormatAssistantToolCallsAsText(msg, toolCalls, flattenedCallIds, flattenedCallNames);
                    msg.Remove("tool_calls");
                    msg.Remove("reasoning_opaque");
                    msg["content"] = flattenedText;
                    modified = true;
                }
            }

            // Pass 2: for Gemini 4, convert tool result messages whose tool_call_id belonged to a
            // flattened assistant call (or any orphaned tool message) into plain user messages so the
            // API never receives a role:"tool" message without a preceding assistant tool_calls entry.
            if (isGemini4)
            {
                // Collect surviving valid tool_call IDs so we also catch genuinely orphaned tool messages.
                HashSet<string>? survivingCallIds = null;
                for (var i = 0; i < messages.Count; i++)
                {
                    if (messages[i] is not JsonObject msg || !IsRole(msg, "assistant")) continue;
                    if (msg["tool_calls"] is not JsonArray { Count: > 0 } toolCalls) continue;

                    survivingCallIds ??= new HashSet<string>(StringComparer.Ordinal);
                    foreach (var tc in toolCalls)
                    {
                        if (tc?["id"] is JsonValue idVal && idVal.TryGetValue<string>(out var id) && !string.IsNullOrEmpty(id))
                            survivingCallIds.Add(id);
                    }
                }

                var convertedAnyToolMessage = false;
                for (var i = 0; i < messages.Count; i++)
                {
                    if (messages[i] is not JsonObject msg || !IsRole(msg, "tool")) continue;

                    var callId = msg["tool_call_id"] is JsonValue cidVal && cidVal.TryGetValue<string>(out var cid)
                        ? cid
                        : null;

                    var belongsToFlattened = callId is not null && flattenedCallIds?.Contains(callId) == true;
                    var isOrphan = callId is null || survivingCallIds?.Contains(callId) != true;
                    if (!belongsToFlattened && !isOrphan) continue;

                    var toolContent = ExtractMessageContentText(msg["content"]);
                    var label = callId is not null && flattenedCallNames.TryGetValue(callId, out var fnName)
                        ? $"[Prior tool result for {fnName} (id={callId})]"
                        : callId is not null
                            ? $"[Prior tool result (id={callId})]"
                            : "[Prior tool result]";

                    msg["role"] = "user";
                    msg.Remove("tool_call_id");
                    msg.Remove("name");
                    msg["content"] = string.IsNullOrEmpty(toolContent)
                        ? label
                        : $"{label}\n{toolContent}";
                    convertedAnyToolMessage = true;
                    modified = true;
                }

                if (convertedAnyToolMessage)
                    CoalesceAdjacentUserMessages(messages);
            }

            return modified ? root.ToJsonString() : requestBody;
        }
        catch
        {
            return requestBody;
        }
    }

    private static bool ModelsMatch(string? signatureModel, string? targetModel)
    {
        if (string.IsNullOrWhiteSpace(signatureModel) || string.IsNullOrWhiteSpace(targetModel))
            return false;

        return string.Equals(signatureModel.Trim(), targetModel.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRole(JsonObject msg, string expectedRole) =>
        msg["role"] is JsonValue rv
        && rv.TryGetValue<string>(out var role)
        && string.Equals(role, expectedRole, StringComparison.OrdinalIgnoreCase);

    private static bool HasForeignModelSignature(
        JsonArray toolCalls,
        IReadOnlyList<CopilotChatCompletionsBridge.MessageSignature> signatures,
        string? targetModel)
    {
        foreach (var tc in toolCalls)
        {
            if (tc?["id"] is not JsonValue idVal || !idVal.TryGetValue<string>(out var id) || string.IsNullOrEmpty(id))
                continue;

            foreach (var sig in signatures)
            {
                if (sig.ToolCallIds.Contains(id, StringComparer.Ordinal) && !ModelsMatch(sig.ModelId, targetModel))
                    return true;
            }
        }

        return false;
    }

    private static string? FindSignatureForToolCalls(
        JsonArray toolCalls, Dictionary<string, string> signatureByCallId)
    {
        foreach (var tc in toolCalls)
        {
            if (tc?["id"] is JsonValue idVal
                && idVal.TryGetValue<string>(out var id)
                && !string.IsNullOrEmpty(id)
                && signatureByCallId.TryGetValue(id, out var opaque))
            {
                return opaque;
            }
        }

        return null;
    }

    private static string FormatAssistantToolCallsAsText(
        JsonObject msg,
        JsonArray toolCalls,
        HashSet<string> flattenedCallIds,
        Dictionary<string, string> flattenedCallNames)
    {
        var sb = new StringBuilder();
        var existingText = ExtractMessageContentText(msg["content"]);
        if (!string.IsNullOrWhiteSpace(existingText))
        {
            sb.Append(existingText.TrimEnd());
            sb.Append("\n\n");
        }

        for (var i = 0; i < toolCalls.Count; i++)
        {
            if (toolCalls[i] is not JsonObject tc) continue;

            var id = tc["id"] is JsonValue idVal && idVal.TryGetValue<string>(out var idStr)
                ? idStr
                : null;
            var fn = tc["function"] as JsonObject;
            var name = fn?["name"] is JsonValue nameVal && nameVal.TryGetValue<string>(out var nameStr)
                ? nameStr
                : "unknown_tool";
            var args = fn?["arguments"] is JsonValue argsVal && argsVal.TryGetValue<string>(out var argsStr)
                ? argsStr
                : fn?["arguments"]?.ToJsonString() ?? "{}";

            if (!string.IsNullOrEmpty(id))
            {
                flattenedCallIds.Add(id);
                flattenedCallNames[id] = name;
            }

            if (i > 0) sb.Append('\n');
            if (!string.IsNullOrEmpty(id))
                sb.Append($"[Prior tool call {name} (id={id}): {args}]");
            else
                sb.Append($"[Prior tool call {name}: {args}]");
        }

        return sb.ToString();
    }

    private static string ExtractMessageContentText(JsonNode? contentNode)
    {
        if (contentNode is null) return string.Empty;
        if (contentNode is JsonValue val && val.TryGetValue<string>(out var str))
            return str;

        if (contentNode is JsonArray parts)
        {
            var sb = new StringBuilder();
            foreach (var part in parts)
            {
                if (part is JsonObject obj
                    && obj["text"] is JsonValue tv
                    && tv.TryGetValue<string>(out var text))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(text);
                }
            }

            if (sb.Length > 0) return sb.ToString();
        }

        return contentNode.ToJsonString();
    }

    /// <summary>
    /// Merges consecutive plain-string <c>role:"user"</c> messages (for instance, multiple flattened
    /// tool results in a row, or a flattened tool result immediately followed by the next user turn)
    /// into a single <c>user</c> message so strict role-alternation backends stay happy.
    /// Multimodal array-content user messages are left intact.
    /// </summary>
    private static void CoalesceAdjacentUserMessages(JsonArray messages)
    {
        for (var i = messages.Count - 1; i > 0; i--)
        {
            if (messages[i] is not JsonObject curr || messages[i - 1] is not JsonObject prev)
                continue;
            if (!IsRole(curr, "user") || !IsRole(prev, "user"))
                continue;
            if (curr["content"] is not JsonValue currVal || !currVal.TryGetValue<string>(out var currText))
                continue;
            if (prev["content"] is not JsonValue prevVal || !prevVal.TryGetValue<string>(out var prevText))
                continue;

            prev["content"] = string.IsNullOrEmpty(prevText)
                ? currText
                : string.IsNullOrEmpty(currText)
                    ? prevText
                    : $"{prevText}\n\n{currText}";
            messages.RemoveAt(i);
        }
    }

    /// <summary>
    /// Extracts <c>reasoning_opaque</c> (and optional <c>model</c>) from a non-streaming JSON
    /// chat-completions response body. Never throws.
    /// </summary>
    internal static void ExtractNonStreamingSignature(
        string body, CopilotChatCompletionsBridge.CallContext context)
    {
        if (string.IsNullOrEmpty(body)) return;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            string? responseModel = null;
            if (root.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String)
                responseModel = modelEl.GetString();

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
                return;

            foreach (var choice in choices.EnumerateArray())
            {
                if (choice.ValueKind != JsonValueKind.Object) continue;
                if (choice.TryGetProperty("message", out var msg)
                    && msg.ValueKind == JsonValueKind.Object
                    && msg.TryGetProperty("reasoning_opaque", out var opaqueEl)
                    && opaqueEl.ValueKind == JsonValueKind.String)
                {
                    var opaque = opaqueEl.GetString();
                    if (!string.IsNullOrEmpty(opaque))
                        context.RecordCapturedReasoningOpaque(opaque, responseModel);
                }
            }
        }
        catch
        {
            // Transport-level observability must never break a response.
        }
    }

    /// <summary>
    /// Inspects a single SSE JSON payload (the text after <c>data:</c>) for
    /// <c>choices[].delta.reasoning_opaque</c> and <c>choices[].finish_reason == "error"</c>.
    /// Never throws.
    /// </summary>
    internal static void InspectSseDataPayload(
        string jsonPayload, CopilotChatCompletionsBridge.CallContext context)
    {
        if (string.IsNullOrWhiteSpace(jsonPayload) || jsonPayload == "[DONE]")
            return;

        if (ChatClientFactory.CopilotChoiceMergingHandler.HasProviderErrorFinishReason(jsonPayload))
            context.MarkStreamingErrorFinishReason();

        try
        {
            using var doc = JsonDocument.Parse(jsonPayload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            string? responseModel = null;
            if (root.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String)
                responseModel = modelEl.GetString();

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
                return;

            foreach (var choice in choices.EnumerateArray())
            {
                if (choice.ValueKind != JsonValueKind.Object) continue;
                if (choice.TryGetProperty("delta", out var delta)
                    && delta.ValueKind == JsonValueKind.Object
                    && delta.TryGetProperty("reasoning_opaque", out var opaqueEl)
                    && opaqueEl.ValueKind == JsonValueKind.String)
                {
                    var opaque = opaqueEl.GetString();
                    if (!string.IsNullOrEmpty(opaque))
                        context.RecordCapturedReasoningOpaque(opaque, responseModel);
                }
            }
        }
        catch
        {
            // Ignore malformed SSE chunks; the SDK remains authoritative for framing/parsing.
        }
    }

    /// <summary>
    /// Zero-buffering <see cref="HttpContent"/> wrapper that observes SSE <c>data:</c> lines as
    /// the OpenAI SDK reads them, preserving headers, length, streaming latency and disposal.
    /// </summary>
    private sealed class SseObservingContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly CopilotChatCompletionsBridge.CallContext _context;

        public SseObservingContent(HttpContent inner, CopilotChatCompletionsBridge.CallContext context)
        {
            _inner = inner;
            _context = context;

            foreach (var header in inner.Headers)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override Stream CreateContentReadStream(CancellationToken cancellationToken)
            => new SseObservingStream(_inner.ReadAsStream(cancellationToken), _context);

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => WrapAsync(_inner.ReadAsStreamAsync(cancellationToken));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await using var wrapped = await WrapAsync(_inner.ReadAsStreamAsync(cancellationToken)).ConfigureAwait(false);
            await wrapped.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            if (_inner.Headers.ContentLength is long contentLength)
            {
                length = contentLength;
                return true;
            }

            length = 0;
            return false;
        }

        private async Task<Stream> WrapAsync(Task<Stream> innerTask)
            => new SseObservingStream(await innerTask.ConfigureAwait(false), _context);

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class SseObservingStream : Stream
    {
        // reasoning_opaque blobs can be several KiB; 256 KiB comfortably fits any single SSE data line
        // while keeping memory bounded on pathological lines.
        private const int MaxObservedLineBytes = 256 * 1024;

        private readonly Stream _inner;
        private readonly CopilotChatCompletionsBridge.CallContext _context;
        private readonly MemoryStream _line = new();
        private bool _lineOverflowed;

        public SseObservingStream(Stream inner, CopilotChatCompletionsBridge.CallContext context)
        {
            _inner = inner;
            _context = context;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0) Observe(buffer.Span[..read]);
            else FlushRemainingLine();
            return read;
        }

        public override async Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            if (read > 0) Observe(buffer.AsSpan(offset, read));
            else FlushRemainingLine();
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            if (read > 0) Observe(buffer.AsSpan(offset, read));
            else FlushRemainingLine();
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = _inner.Read(buffer);
            if (read > 0) Observe(buffer[..read]);
            else FlushRemainingLine();
            return read;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override Task FlushAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private void Observe(ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                var newline = bytes.IndexOf((byte)'\n');
                var chunk = newline < 0 ? bytes : bytes[..newline];

                if (!_lineOverflowed)
                {
                    if (_line.Length + chunk.Length <= MaxObservedLineBytes)
                    {
                        _line.Write(chunk);
                    }
                    else
                    {
                        _lineOverflowed = true;
                        _line.SetLength(0);
                    }
                }

                if (newline < 0)
                    return;

                ProcessCompletedLine();
                bytes = bytes[(newline + 1)..];
            }
        }

        private void FlushRemainingLine()
        {
            if (_line.Length > 0 && !_lineOverflowed)
                ProcessCompletedLine();
        }

        private void ProcessCompletedLine()
        {
            if (_lineOverflowed)
            {
                _lineOverflowed = false;
                _line.SetLength(0);
                return;
            }

            if (_line.Length == 0)
                return;

            var text = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length).Trim();
            _line.SetLength(0);

            if (!text.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return;

            var payload = text.Substring(5).Trim();
            if (payload.Length > 0)
                InspectSseDataPayload(payload, _context);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _line.Dispose();
                _inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            await _line.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
