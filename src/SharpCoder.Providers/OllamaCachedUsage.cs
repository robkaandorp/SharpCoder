using Microsoft.Extensions.AI;
using OllamaSharp;
using OllamaSharp.Models;
using OllamaSharp.Models.Chat;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SharpCoder.Providers;

/// <summary>
/// Correlates Ollama's native <c>prompt_eval_cached_count</c> response field with the
/// <see cref="IChatClient"/> call that caused it.
/// </summary>
/// <remarks>
/// OllamaSharp 5.5.2 (the latest stable release) still discards that field: it is not represented
/// on <see cref="ChatDoneResponseStream"/>, and the mapper therefore cannot put it in
/// <see cref="UsageDetails.CachedInputTokenCount"/> (see OllamaSharp PR #406). The transport handler
/// sees the raw NDJSON but cannot mutate the <see cref="ChatResponse"/> that OllamaSharp returns.
/// A per-call marker carried in an HTTP header bridges the two without adding anything to the
/// request body: the handler publishes the observed count to this process-wide store and the
/// decorator consumes it. A derived Ollama request carries the marker in a JSON-ignored property,
/// and the transport adds it as an ordinary HTTP header. The bridge leaves the body unchanged, so
/// an unchanged conversation prefix can still hit the provider's prompt cache.
/// </remarks>
internal sealed class OllamaCachedUsageStore
{
    /// <summary>The HTTP header carrying the per-call correlation ID.</summary>
    internal const string CallIdHeader = "X-SharpCoder-Ollama-Call";

    private readonly Dictionary<string, Observation> _pending = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>
    /// Records the observation for a call. Because the sniffer only sees the response returned by
    /// resilience, this is the successful response that produced the model result.
    /// </summary>
    internal void Publish(string callId, long? cachedInputTokens)
    {
        lock (_gate)
        {
            _pending[callId] = new Observation(cachedInputTokens);
        }
    }

    /// <summary>Removes and returns the observation for a completed or abandoned call.</summary>
    internal long? Take(string callId)
    {
        lock (_gate)
        {
            return _pending.Remove(callId, out var observation) ? observation.CachedInputTokens : null;
        }
    }

    /// <summary>
    /// Removes the observation without reporting a measurement. Cancellation, failure or an early
    /// stream break must not leave entries behind or let a later call inherit stale usage.
    /// </summary>
    internal void Discard(string callId)
    {
        lock (_gate)
        {
            _pending.Remove(callId);
        }
    }

    private readonly record struct Observation(long? CachedInputTokens);
}

/// <summary>
/// An Ollama request representation whose correlation ID is carried ONLY as an HTTP header.
/// </summary>
/// <remarks>
/// The per-call marker must not be placed in either <see cref="OllamaRequest.CustomHeaders"/> or a
/// serialized property on this request: OllamaSharp 5.5.2 serializes <c>CustomHeaders</c> into the
/// JSON body, so a fresh ID would change the prompt bytes on every call and defeat provider prefix
/// caching. This derived request has the runtime type expected by OllamaSharp's mapper, while its
/// marker property is ignored by JSON serialization. A small <see cref="OllamaApiClient"/> subclass
/// applies the marker directly to the outgoing <see cref="HttpRequestMessage"/>.
/// </remarks>
internal sealed class OllamaCachedUsageRequest : ChatRequest
{
    /// <summary>The per-call correlation ID, never serialized into the request body.</summary>
    [JsonIgnore]
    public string? CallId { get; set; }
}

/// <summary>
/// Applies the non-serialized correlation ID from <see cref="OllamaCachedUsageRequest"/> directly
/// as an HTTP header. Existing default headers are replayed so they remain on the request even
/// though the derived class must act before OllamaSharp's base send method.
/// </summary>
internal sealed class OllamaCachedUsageApiClient : OllamaApiClient
{
    private readonly HttpClient _httpClient;

    public OllamaCachedUsageApiClient(HttpClient httpClient) : base(httpClient)
    {
        _httpClient = httpClient;
    }

    /// <summary>Exposes the injected transport to internal tests without changing client ownership.</summary>
    internal HttpClient HttpClientForTest => _httpClient;

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendToOllamaAsync(
        HttpRequestMessage requestMessage, OllamaRequest? ollamaRequest,
        HttpCompletionOption completionOption, CancellationToken cancellationToken)
    {
        if (ollamaRequest is OllamaCachedUsageRequest { CallId: { Length: > 0 } callId })
        {
            // The base implementation applies OllamaSharp's DefaultRequestHeaders and the request's
            // CustomHeaders INSIDE its SendToOllamaAsync, so replay them here before adding the
            // marker for the outermost transport handler. OllamaSharp 5.5.2 also serializes
            // CustomHeaders into the JSON body; accepting that pre-existing behavior is safe for
            // caller headers, but the per-call ID is deliberately kept out of that dictionary.
            foreach (var (name, value) in DefaultRequestHeaders)
            {
                requestMessage.Headers.Remove(name);
                requestMessage.Headers.TryAddWithoutValidation(name, value);
            }

            foreach (var (name, value) in ollamaRequest.CustomHeaders)
            {
                if (string.Equals(name, OllamaCachedUsageStore.CallIdHeader, StringComparison.OrdinalIgnoreCase))
                    continue;
                requestMessage.Headers.Remove(name);
                requestMessage.Headers.TryAddWithoutValidation(name, value);
            }

            requestMessage.Headers.Remove(OllamaCachedUsageStore.CallIdHeader);
            requestMessage.Headers.Add(OllamaCachedUsageStore.CallIdHeader, callId);
        }

        return await base.SendToOllamaAsync(requestMessage, ollamaRequest, completionOption, cancellationToken)
            .ConfigureAwait(false);
    }
}

/// <summary>
/// Adds Ollama's native cached-prompt token count to <see cref="UsageDetails"/> for both
/// non-streaming and streaming chat calls.
/// </summary>
internal sealed class OllamaCachedUsageAugmentingChatClient : DelegatingChatClient
{
    /// <summary>
    /// An internal key in <see cref="ChatOptions.AdditionalProperties"/> carrying the correlation ID.
    /// OllamaSharp only reads keys matching known Ollama options, so this key is ignored during
    /// request serialization and never changes the prompt bytes.
    /// </summary>
    internal const string CallIdProperty = "sharpcoder.ollama.cached-usage.call-id";

    private readonly OllamaCachedUsageStore _store;

    public OllamaCachedUsageAugmentingChatClient(IChatClient inner, OllamaCachedUsageStore store)
        : base(inner)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>Exposes the wrapped client to internal tests without changing disposal ownership.</summary>
    internal IChatClient WrappedClient => InnerClient;

    /// <summary>
    /// Returns a clone of <paramref name="options"/> containing a fresh correlation ID and a
    /// composed <see cref="ChatOptions.RawRepresentationFactory"/>. The original instance, its
    /// additional properties and its factory are left untouched; an existing raw
    /// <see cref="ChatRequest"/> — including <c>Think = "max"</c> supplied by the ExtraHigh wrapper —
    /// is copied into a request whose correlation ID is an ignored, non-body property.
    /// </summary>
    internal ChatOptions PrepareOptions(ChatOptions? options)
    {
        var prepared = options?.Clone() ?? new ChatOptions();
        var callId = Guid.NewGuid().ToString("N");
        var originalFactory = prepared.RawRepresentationFactory;

        prepared.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        prepared.AdditionalProperties[CallIdProperty] = callId;
        prepared.RawRepresentationFactory = chatClient =>
            AddCallIdHeader(originalFactory?.Invoke(chatClient), callId);
        return prepared;
    }

    private static object AddCallIdHeader(object? raw, string callId)
    {
        var marked = new OllamaCachedUsageRequest { CallId = callId };
        if (raw is not ChatRequest request) return marked;

        marked.Model = request.Model;
        marked.Messages = request.Messages;
        marked.Options = request.Options;
        marked.Template = request.Template;
        marked.KeepAlive = request.KeepAlive;
        marked.Format = request.Format;
        marked.Stream = request.Stream;
        marked.Think = request.Think;
        marked.Tools = request.Tools;

        // Preserve any caller-supplied headers without letting them collide with the marker.
        foreach (var (name, value) in request.CustomHeaders)
        {
            if (!string.Equals(name, OllamaCachedUsageStore.CallIdHeader, StringComparison.OrdinalIgnoreCase))
                marked.CustomHeaders[name] = value;
        }
        return marked;
    }

    private static string? GetCallId(ChatOptions options) =>
        options.AdditionalProperties?.TryGetValue(CallIdProperty, out string? callId) == true
            ? callId
            : null;

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var prepared = PrepareOptions(options);
        var callId = GetCallId(prepared)!;

        try
        {
            var response = await base.GetResponseAsync(messages, prepared, cancellationToken).ConfigureAwait(false);
            var cached = _store.Take(callId);
            if (cached is not null)
            {
                response.Usage ??= new UsageDetails();
                response.Usage.CachedInputTokenCount = cached;
            }
            return response;
        }
        finally
        {
            // A failed call or a race between the transport and the response must not leak a marker.
            _store.Discard(callId);
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var prepared = PrepareOptions(options);
        var callId = GetCallId(prepared)!;

        try
        {
            long? cached = null;
            var augmented = false;

            await foreach (var update in base
                .GetStreamingResponseAsync(messages, prepared, cancellationToken)
                .WithCancellation(cancellationToken)
                .ConfigureAwait(false))
            {
                // The handler publishes when OllamaSharp reads the final `done: true` NDJSON line.
                // That happens before the final usage update is emitted, but Take is retried on
                // each update and once more at the end to cover adapters that emit usage first.
                cached ??= _store.Take(callId);

                if (cached is long count && !augmented
                    && update.Contents.OfType<UsageContent>().FirstOrDefault() is { } usage)
                {
                    // Attach the per-call total exactly once. CallUsageAccumulator sums every
                    // UsageContent it receives, so putting it on each item would double-count.
                    usage.Details.CachedInputTokenCount = count;
                    augmented = true;
                }

                yield return update;
            }

            cached ??= _store.Take(callId);

            // Emit exactly one usage update when OllamaSharp supplied none. Adding a second one
            // after augmenting an existing one would double-count in SharpCoder's accumulator.
            if (!augmented && cached is long finalCount)
            {
                yield return new ChatResponseUpdate
                {
                    Contents = [new UsageContent(new UsageDetails { CachedInputTokenCount = finalCount })],
                };
            }
        }
        finally
        {
            // Normal completion, cancellation, an inner error, and early disposal of the async
            // iterator all reach this cleanup. An unobserved transport result never leaks.
            _store.Discard(callId);
        }
    }
}

/// <summary>
/// The outermost handler in the Ollama transport chain. It reads the per-call header added by
/// <see cref="OllamaCachedUsageAugmentingChatClient"/> and scans the native response for the final
/// <c>prompt_eval_cached_count</c> value.
/// </summary>
/// <remarks>
/// <para>
/// The handler is outermost so it sees only the final response returned after any inner retries;
/// failed attempts are never inspected and cannot publish usage. Responses to unmarked Ollama
/// endpoints (model listing, version checks, embeddings, …) pass through untouched.
/// </para>
/// <para>
/// Streaming requests use <see cref="HttpCompletionOption.ResponseHeadersRead"/>, so a streaming
/// content wrapper observes each NDJSON line as OllamaSharp reads it. The decision comes from the
/// request's <c>stream</c> flag, which remains authoritative even when a proxy labels the response
/// as generic JSON. Headers, disposition and cancellation are forwarded to the original content;
/// the response body itself is never buffered. Non-streaming responses are already fully buffered by
/// HttpClient and can be scanned directly.
/// </para>
/// </remarks>
internal sealed class OllamaCachedUsageSniffingHandler : DelegatingHandler
{
    private const string CachedCountProperty = "prompt_eval_cached_count";
    private const string DoneProperty = "done";

    private readonly OllamaCachedUsageStore _store;

    public OllamaCachedUsageSniffingHandler(OllamaCachedUsageStore store, HttpMessageHandler innerHandler)
        : base(innerHandler)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var callId = GetCallId(request);
        var response = await base.SendAsync(request, ct).ConfigureAwait(false);
        if (callId is null || !response.IsSuccessStatusCode || response.Content is null)
            return response;

        if (request.Content is not null && IsChatRequest(request.RequestUri))
        {
            // Chat requests created by OllamaSharp always set `stream` explicitly. Reading its
            // pre-buffered JSON request content is cheap and lets us distinguish true streaming
            // (ResponseHeadersRead, live NDJSON) from non-streaming (ResponseContentRead, one JSON
            // object) without relying on a proxy's possibly generic response Content-Type.
            var requestBody = await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var isStreamingRequest = IsStreamingChatRequest(requestBody);

            if (isStreamingRequest)
            {
                response.Content = new NdjsonUsageObservingContent(
                    response.Content, value => _store.Publish(callId, value));
            }
            else
            {
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                _store.Publish(callId, ReadCachedCount(body));
            }
        }

        return response;
    }

    private static string? GetCallId(HttpRequestMessage request) =>
        request.Headers.TryGetValues(OllamaCachedUsageStore.CallIdHeader, out var values)
            ? values.FirstOrDefault()
            : null;

    // Native Ollama chat requests use a relative "api/chat" URI that HttpClient resolves against
    // the client's BaseAddress. Checking the final segment works for both /api/chat and hosts that
    // mount Ollama under a path prefix, while leaving unrelated endpoints (tags, version, embeddings)
    // alone. Relative URIs from injected handlers are tolerated by checking the original string too.
    private static bool IsChatRequest(Uri? uri)
    {
        if (uri is null) return false;
        var path = uri.IsAbsoluteUri
            ? uri.AbsolutePath
            : uri.OriginalString;
        return path.TrimEnd('/').EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase)
            || path.TrimEnd('/').Equals("api/chat", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStreamingChatRequest(string requestBody)
    {
        try
        {
            using var json = JsonDocument.Parse(requestBody);
            return json.RootElement.TryGetProperty("stream", out var stream)
                && stream.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns the cached count from a final <c>done: true</c> line, or <see langword="null"/> when
    /// the provider omitted the field. A present zero is preserved (it is a real cache miss), while
    /// malformed or non-final lines are ignored without failing the request.
    /// </summary>
    internal static long? ReadCachedCount(string body)
    {
        if (string.IsNullOrEmpty(body)) return null;

        long? result = null;
        foreach (var line in body.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;

            try
            {
                using var json = JsonDocument.Parse(trimmed);
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty(DoneProperty, out var done)
                    || done.ValueKind != JsonValueKind.True)
                {
                    continue;
                }

                if (root.TryGetProperty(CachedCountProperty, out var cached)
                    && cached.ValueKind == JsonValueKind.Number
                    && cached.TryGetInt64(out var count)
                    && count >= 0)
                {
                    result = count;
                }
            }
            catch (JsonException)
            {
                // Transport-level observability must never break a model response.
            }
        }

        return result;
    }

    /// <summary>
    /// Wraps the original <see cref="HttpContent"/> so its content headers, length, disposal and
    /// stream lifetime remain unchanged while the bytes flowing through the stream are inspected.
    /// </summary>
    private sealed class NdjsonUsageObservingContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly Action<long?> _publish;

        public NdjsonUsageObservingContent(HttpContent inner, Action<long?> publish)
        {
            _inner = inner;
            _publish = publish;

            foreach (var header in inner.Headers)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => WrapAsync(_inner.ReadAsStreamAsync(cancellationToken));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new NotSupportedException("The wrapped response content is only read as a stream.");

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

        private async Task<Stream> WrapAsync(Task<Stream> innerTask) =>
            new NdjsonUsageObservingStream(await innerTask.ConfigureAwait(false), _publish);

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Passes every read through unchanged while accumulating NDJSON lines and publishing the final
    /// cached-token count as soon as its line is observed.
    /// </summary>
    private sealed class NdjsonUsageObservingStream : Stream
    {
        private const int MaxObservedLineBytes = 64 * 1024;

        private readonly Stream _inner;
        private readonly Action<long?> _publish;
        private readonly MemoryStream _line = new();

        public NdjsonUsageObservingStream(Stream inner, Action<long?> publish)
        {
            _inner = inner;
            _publish = publish;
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

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0) Observe(buffer.Span[..read]);
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            if (read > 0) Observe(buffer.AsSpan(offset, read));
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = _inner.Read(buffer);
            if (read > 0) Observe(buffer[..read]);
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

                if (_line.Length + chunk.Length <= MaxObservedLineBytes)
                    _line.Write(chunk);

                if (newline < 0)
                {
                    if (_line.Length > MaxObservedLineBytes) _line.SetLength(0);
                    return;
                }

                var text = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length).Trim();
                _line.SetLength(0);

                if (text.Length > 0 && text.Length <= MaxObservedLineBytes
                    && ReadCachedCount(text) is long cached)
                {
                    _publish(cached);
                }

                bytes = bytes[(newline + 1)..];
            }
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
