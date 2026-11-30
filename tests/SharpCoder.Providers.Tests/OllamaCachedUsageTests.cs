using Microsoft.Extensions.AI;
using OllamaSharp;
using OllamaSharp.Models.Chat;
using SharpCoder.Providers;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;

namespace SharpCoder.Providers.Tests;

/// <summary>
/// Regression tests for the always-on native Ollama cached-token bridge: HTTP handler → per-call
/// store → IChatClient usage decorator. The tests drive the real production-style client stack
/// (OllamaSharp, resilience, ExtraHigh wrapper, augmented decorator) with offline terminal handlers.
/// </summary>
[Collection("EnvVarMutation")]
public sealed class OllamaCachedUsageTests
{
    private const string CallHeader = OllamaCachedUsageStore.CallIdHeader;

    private static ChatMessage[] Prompt() =>
        [new ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "hello")];

    /// <summary>The native final NDJSON line carries the count; the decorator adds it to UsageDetails.</summary>
    [Fact]
    public async Task GetResponseAsync_FinalDoneLine_ReportsCachedInputTokens()
    {
        var terminal = new OllamaTerminal(promptEvalCachedCount: 2560);
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);

        var response = await client.GetResponseAsync(Prompt(), null, TestContext.Current.CancellationToken);

        Assert.Equal(2048, response.Usage?.InputTokenCount);
        Assert.Equal(2560, response.Usage?.CachedInputTokenCount);
        Assert.Equal(3, response.Usage?.OutputTokenCount);
        Assert.NotNull(terminal.CallId);
        Assert.DoesNotContain(CallHeader, terminal.LastBody!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("hello", JsonNode.Parse(terminal.LastBody!)!["messages"]![0]!["content"]!.GetValue<string>());
    }

    /// <summary>A reported zero is a cache miss and must be distinguishable from a missing field.</summary>
    [Fact]
    public async Task GetResponseAsync_ZeroCachedTokens_IsReportedAsZero()
    {
        var terminal = new OllamaTerminal(promptEvalCachedCount: 0);
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);

        var response = await client.GetResponseAsync(Prompt(), null, TestContext.Current.CancellationToken);

        Assert.Equal(0, response.Usage?.CachedInputTokenCount);
    }

    /// <summary>When Ollama omits the field, the provider's usage is left unchanged.</summary>
    [Fact]
    public async Task GetResponseAsync_MissingCachedTokenField_LeavesUsageUnreported()
    {
        var terminal = new OllamaTerminal(promptEvalCachedCount: null);
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);

        var response = await client.GetResponseAsync(Prompt(), null, TestContext.Current.CancellationToken);

        Assert.Null(response.Usage?.CachedInputTokenCount);
        Assert.Equal(2048, response.Usage?.InputTokenCount);
    }

    /// <summary>Streaming mutates the usage update OllamaSharp emits rather than adding a duplicate.</summary>
    [Fact]
    public async Task GetStreamingResponseAsync_FinalDoneLine_ReportsCachedTokensExactlyOnce()
    {
        var terminal = new OllamaTerminal(promptEvalCachedCount: 3072, chunks: 3);
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);
        var usage = new List<UsageDetails>();

        await foreach (var update in client.GetStreamingResponseAsync(
            Prompt(), null, TestContext.Current.CancellationToken))
        {
            usage.AddRange(update.Contents.OfType<UsageContent>().Select(c => c.Details));
        }

        Assert.Single(usage);
        Assert.Equal(2048, usage[0].InputTokenCount);
        Assert.Equal(3072, usage[0].CachedInputTokenCount);
        Assert.Equal(3, usage[0].OutputTokenCount);
    }

    /// <summary>Proxies sometimes label streaming NDJSON as generic JSON; the request flag wins.</summary>
    [Fact]
    public async Task GetStreamingResponseAsync_GenericJsonResponseType_StillReportsCachedTokens()
    {
        var terminal = new OllamaTerminal(promptEvalCachedCount: 2048, chunks: 2) { StreamingMediaType = "application/json" };
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);
        var usage = new List<UsageDetails>();

        await foreach (var update in client.GetStreamingResponseAsync(
            Prompt(), null, TestContext.Current.CancellationToken))
        {
            usage.AddRange(update.Contents.OfType<UsageContent>().Select(c => c.Details));
        }

        Assert.Single(usage);
        Assert.Equal(2048, usage[0].CachedInputTokenCount);
    }

    /// <summary>The sniffed final line may be split across stream reads; the count still arrives.</summary>
    [Fact]
    public async Task GetStreamingResponseAsync_FinalLineSplitAcrossReads_ReportsCachedTokens()
    {
        var terminal = new OllamaTerminal(promptEvalCachedCount: 1024, chunks: 3) { ReadChunkSize = 7 };
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);
        var usage = new List<UsageDetails>();

        await foreach (var update in client.GetStreamingResponseAsync(
            Prompt(), null, TestContext.Current.CancellationToken))
        {
            usage.AddRange(update.Contents.OfType<UsageContent>().Select(c => c.Details));
        }

        Assert.Single(usage);
        Assert.Equal(1024, usage[0].CachedInputTokenCount);
    }

    /// <summary>
    /// A client that emits no UsageContent still gets exactly one synthetic usage update, preserving
    /// SharpCoder's cached-token accounting without double-counting input/output tokens.
    /// </summary>
    [Fact]
    public async Task GetStreamingResponseAsync_NoExistingUsage_EmitsOneAugmentedUpdate()
    {
        var store = new OllamaCachedUsageStore();
        var inner = new StreamingWithoutUsageClient(store);
        using var client = new OllamaCachedUsageAugmentingChatClient(inner, store);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            Prompt(), null, TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        Assert.Equal(2, updates.Count);
        Assert.Single(updates[0].Contents);
        var usage = Assert.IsType<UsageContent>(Assert.Single(updates[1].Contents));
        Assert.Equal(777, usage.Details.CachedInputTokenCount);
        Assert.Null(usage.Details.InputTokenCount);
    }

    /// <summary>The caller's shared options are never mutated and their raw factory is composed.</summary>
    [Fact]
    public async Task GetResponseAsync_ReusedOptions_AreNotMutatedAndPreserveRawRepresentation()
    {
        var terminal = new OllamaTerminal(promptEvalCachedCount: 99);
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);
        var factoryCalls = 0;
        var options = new ChatOptions
        {
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh },
            MaxOutputTokens = 7,
            AdditionalProperties = new AdditionalPropertiesDictionary { ["top_k"] = 40 },
            RawRepresentationFactory = _ =>
            {
                factoryCalls++;
                return new OllamaSharp.Models.Chat.ChatRequest { KeepAlive = "9m" };
            },
        };

        var first = await client.GetResponseAsync(Prompt(), options, TestContext.Current.CancellationToken);
        var second = await client.GetResponseAsync(Prompt(), options, TestContext.Current.CancellationToken);

        Assert.Equal(99, first.Usage?.CachedInputTokenCount);
        Assert.Equal(99, second.Usage?.CachedInputTokenCount);
        Assert.NotEqual(terminal.FirstCallId, terminal.CallId);
        Assert.Equal(2, factoryCalls);
        Assert.False(options.AdditionalProperties!.ContainsKey(
            OllamaCachedUsageAugmentingChatClient.CallIdProperty));
        Assert.Single(options.AdditionalProperties);
        Assert.Equal("max", JsonNode.Parse(terminal.LastBody!)!["think"]!.GetValue<string>());
        Assert.Equal("9m", JsonNode.Parse(terminal.LastBody!)!["keep_alive"]!.GetValue<string>());
        Assert.Equal(40, JsonNode.Parse(terminal.LastBody!)!["options"]!["top_k"]!.GetValue<int>());
        Assert.Equal(40, options.AdditionalProperties["top_k"]);
    }

    /// <summary>The unchanged conversation and tool definitions are byte-identical between calls.</summary>
    [Fact]
    public async Task GetResponseAsync_ConsecutiveCalls_RequestBodyRemainsCacheFriendly()
    {
        var terminal = new OllamaTerminal(promptEvalCachedCount: 128);
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);

        await client.GetResponseAsync(Prompt(), null, TestContext.Current.CancellationToken);
        var first = terminal.LastBody;
        var firstCall = terminal.CallId;
        await client.GetResponseAsync(Prompt(), null, TestContext.Current.CancellationToken);

        Assert.Equal(first, terminal.LastBody);
        Assert.NotEqual(firstCall, terminal.CallId);
        Assert.DoesNotContain(CallHeader, terminal.LastBody!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(firstCall!, terminal.LastBody!, StringComparison.Ordinal);
        Assert.DoesNotContain(terminal.CallId!, terminal.LastBody!, StringComparison.Ordinal);
    }

    /// <summary>ExtraHigh's `think: max` and a caller's explicit raw think value both survive.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetResponseAsync_ExplicitThink_IsPreserved(bool explicitRawThink)
    {
        var terminal = new OllamaTerminal(promptEvalCachedCount: 42);
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);
        var options = new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh } };
        if (explicitRawThink)
        {
            options.RawRepresentationFactory = _ => new OllamaSharp.Models.Chat.ChatRequest
            {
                Think = new ThinkValue("low"),
            };
        }

        await client.GetResponseAsync(Prompt(), options, TestContext.Current.CancellationToken);

        Assert.Equal(explicitRawThink ? "low" : "max", JsonNode.Parse(terminal.LastBody!)!["think"]!.GetValue<string>());
        Assert.Equal(42, (await client.GetResponseAsync(Prompt(), null, TestContext.Current.CancellationToken))
            .Usage?.CachedInputTokenCount);
    }

    /// <summary>Concurrent calls use distinct markers and report their own cached-token counts.</summary>
    [Fact]
    public async Task GetResponseAsync_ConcurrentCalls_AreCorrelatedIndependently()
    {
        var terminal = new ConcurrentOllamaTerminal();
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ =>
                client.GetResponseAsync(Prompt(), null, TestContext.Current.CancellationToken)));

        for (var i = 0; i < responses.Length; i++)
            Assert.Equal(terminal.CachedByCall[terminal.CallIds[i]], responses[i].Usage?.CachedInputTokenCount);
        Assert.Equal(8, terminal.CallIds.Distinct().Count());
    }

    /// <summary>
    /// The header-only marker must not disturb Ollama Cloud's bearer token or caller-supplied
    /// custom headers, and none of those values may leak into the cache-sensitive JSON body.
    /// </summary>
    [Fact]
    public async Task GetResponseAsync_CloudStyleHeaders_PreservesAuthorizationAndCustomHeaders()
    {
        var terminal = new OllamaTerminal(promptEvalCachedCount: 32);
        var store = new OllamaCachedUsageStore();
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal, store);
        var apiClient = (OllamaCachedUsageApiClient)((OllamaExtraHighReasoningClient)
            ((OllamaCachedUsageAugmentingChatClient)client).WrappedClient).InnerClient;
        var httpClient = apiClient.HttpClientForTest;
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-key");
        httpClient.DefaultRequestHeaders.Add("X-Default-Header", "default-value");
        apiClient.DefaultRequestHeaders.Add("X-Client-Header", "client-value");
        var options = new ChatOptions
        {
            RawRepresentationFactory = _ =>
            {
                var request = new ChatRequest();
                request.CustomHeaders["X-Caller-Header"] = "caller-value";
                return request;
            },
        };

        var response = await client.GetResponseAsync(Prompt(), options, TestContext.Current.CancellationToken);

        Assert.Equal(32, response.Usage?.CachedInputTokenCount);
        Assert.Equal("Bearer", terminal.LastAuthorization?.Scheme);
        Assert.Equal("test-key", terminal.LastAuthorization?.Parameter);
        Assert.Equal("caller-value", terminal.LastCustomHeader);
        Assert.Equal(new[] { "caller-value" }, terminal.LastCallerHeaders);
        Assert.Equal("default-value", terminal.LastDefaultHeader);
        Assert.Equal(new[] { "client-value" }, terminal.LastClientHeaders);
        Assert.DoesNotContain("test-key", terminal.LastBody!, StringComparison.Ordinal);
        Assert.DoesNotContain(CallHeader, terminal.LastBody!, StringComparison.Ordinal);
        Assert.Null(store.Take(terminal.CallId!));
    }

    /// <summary>Content headers and disposal flow through the streaming wrapper to the original content.</summary>
    [Fact]
    public async Task GetStreamingResponseAsync_WrappedContent_PreservesHeadersAndDisposesInnerContent()
    {
        var terminal = new OllamaTerminal(promptEvalCachedCount: 9, chunks: 2);
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);

        await foreach (var _ in client.GetStreamingResponseAsync(
            Prompt(), null, TestContext.Current.CancellationToken)) { }

        Assert.Equal("application/x-ndjson", terminal.LastContentType?.MediaType);
        Assert.Equal("utf-8", terminal.LastContentType?.CharSet);
        Assert.True(terminal.ContentDisposed);
    }

    /// <summary>Only the final `done:true` record contributes; intermediate malformed lines are ignored.</summary>
    [Fact]
    public void ReadCachedCount_DoneAndMalformedLines_UsesFinalDoneRecord()
    {
        Assert.Equal(0, OllamaCachedUsageSniffingHandler.ReadCachedCount("""
            {"done":false,"message":{"content":"hi"}}
            {"done":true,"prompt_eval_cached_count":0}
            not json
            """));

        Assert.Equal(512, OllamaCachedUsageSniffingHandler.ReadCachedCount("""
            {"done":true,"prompt_eval_cached_count":128}
            {"done":true,"prompt_eval_cached_count":512}
            """));

        Assert.Null(OllamaCachedUsageSniffingHandler.ReadCachedCount("""
            {"done":true}
            {"done":false,"prompt_eval_cached_count":512}
            """));
    }

    /// <summary>Unmarked non-chat endpoints and non-success responses are never inspected.</summary>
    [Fact]
    public async Task SendAsync_UnmarkedAndFailedResponses_ArePassedThrough()
    {
        var store = new OllamaCachedUsageStore();
        var terminal = new OllamaTerminal(promptEvalCachedCount: 100);
        using var handler = new OllamaCachedUsageSniffingHandler(store, terminal);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:11434") };

        using var unmarked = new HttpRequestMessage(HttpMethod.Post, "http://localhost:11434/api/chat")
        {
            Content = new StringContent("""{"stream":false}""", Encoding.UTF8, "application/json"),
        };
        using var ok = await client.SendAsync(unmarked, TestContext.Current.CancellationToken);
        Assert.Equal("application/json", ok.Content.Headers.ContentType?.MediaType);
        Assert.Equal("{\"stream\":false}", terminal.LastBody);

        using var marked = new HttpRequestMessage(HttpMethod.Post, "http://localhost:11434/api/tags")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        marked.Headers.Add(CallHeader, "ignored");
        using var tags = await client.SendAsync(marked, TestContext.Current.CancellationToken);
        Assert.NotNull(tags.Content);
        Assert.Null(store.Take("ignored"));

        terminal.FailNext = true;
        using var failed = new HttpRequestMessage(HttpMethod.Post, "http://localhost:11434/api/chat")
        {
            Content = new StringContent("""{"stream":false}""", Encoding.UTF8, "application/json"),
        };
        failed.Headers.Add(CallHeader, "failed");
        using var failure = await client.SendAsync(failed, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.InternalServerError, failure.StatusCode);
        Assert.Null(store.Take("failed"));
    }

    /// <summary>A retried failure cannot publish usage; the final successful response supplies it.</summary>
    [Fact]
    public async Task GetResponseAsync_AfterRetries_UsesSuccessfulResponseObservation()
    {
        var terminal = new OllamaTerminal(promptEvalCachedCount: 321);
        terminal.FailNext = true;
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);

        var response = await client.GetResponseAsync(Prompt(), null, TestContext.Current.CancellationToken);

        Assert.Equal(321, response.Usage?.CachedInputTokenCount);
        Assert.Equal(2, terminal.Requests);
    }

    /// <summary>Production clients for both Ollama variants expose the enabled-by-default bridge.</summary>
    [Fact]
    public void Create_OllamaCloudAndLocal_AreWrappedInCachedUsageDecorator()
    {
        var originalKey = Environment.GetEnvironmentVariable("OLLAMA_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("OLLAMA_API_KEY", "test-key");
            using var cloud = ChatClientFactory.Create("ollama-cloud/test-model");
            using var local = ChatClientFactory.Create("ollama-local/test-model");

            Assert.IsType<OllamaCachedUsageAugmentingChatClient>(cloud);
            Assert.IsType<OllamaCachedUsageAugmentingChatClient>(local);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OLLAMA_API_KEY", originalKey);
        }
    }

    /// <summary>Cancellation and failed calls remove their correlation entries; later calls stay isolated.</summary>
    [Fact]
    public async Task GetResponseAsync_CancelledAndFailedCalls_DoNotLeakObservations()
    {
        var store = new OllamaCachedUsageStore();
        store.Publish("cancelled", 999);
        store.Discard("cancelled");
        Assert.Null(store.Take("cancelled"));

        var failing = new FailingChatClient();
        using var client = new OllamaCachedUsageAugmentingChatClient(failing, store);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetResponseAsync(Prompt(), null, TestContext.Current.CancellationToken));
        Assert.DoesNotContain(failing.CallIds.Select(store.Take), v => v is not null);

        var terminal = new OllamaTerminal(promptEvalCachedCount: 0);
        using var next = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);
        var response = await next.GetResponseAsync(Prompt(), null, TestContext.Current.CancellationToken);
        Assert.Equal(0, response.Usage?.CachedInputTokenCount);
    }

    /// <summary>The reported usage flows into SharpCoder's exact cached-token accumulator.</summary>
    [Fact]
    public async Task ReportedUsage_IsCountedBySharpCoderTokenUsage()
    {
        var terminal = new OllamaTerminal(promptEvalCachedCount: 2048);
        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);
        var response = await client.GetResponseAsync(Prompt(), null, TestContext.Current.CancellationToken);

        var usage = SharpCoder.TokenUsage.FromSingleCall(response.Usage);

        Assert.Equal(2048, usage.CachedInputTokens);
        Assert.Equal(1, usage.CachedInputReportedCalls);
        Assert.Equal(1, usage.Calls);
    }

    private sealed class OllamaTerminal(long? promptEvalCachedCount, int chunks = 1) : HttpMessageHandler
    {
        public string? LastBody { get; private set; }
        public string? CallId { get; private set; }
        public string? FirstCallId { get; private set; }
        public MediaTypeHeaderValue? LastContentType { get; private set; }
        public AuthenticationHeaderValue? LastAuthorization { get; private set; }
        public string? LastCustomHeader { get; private set; }
        public IReadOnlyList<string> LastCallerHeaders { get; private set; } = Array.Empty<string>();
        public string? LastDefaultHeader { get; private set; }
        public IReadOnlyList<string> LastClientHeaders { get; private set; } = Array.Empty<string>();
        public bool ContentDisposed { get; private set; }
        public bool FailNext { get; set; }
        public int Requests { get; private set; }
        public int ReadChunkSize { get; set; } = int.MaxValue;
        public string StreamingMediaType { get; set; } = "application/x-ndjson";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            if (request.Content is not null)
                LastBody = await request.Content.ReadAsStringAsync(ct);

            LastAuthorization = request.Headers.Authorization;
            LastCallerHeaders = request.Headers.TryGetValues("X-Caller-Header", out var custom)
                ? custom.ToArray()
                : Array.Empty<string>();
            LastCustomHeader = LastCallerHeaders.Count == 1 ? LastCallerHeaders[0] : null;
            LastDefaultHeader = request.Headers.TryGetValues("X-Default-Header", out var defaults) ? defaults.Single() : null;
            LastClientHeaders = request.Headers.TryGetValues("X-Client-Header", out var clientHeaders)
                ? clientHeaders.ToArray()
                : Array.Empty<string>();
            FirstCallId ??= request.Headers.TryGetValues(CallHeader, out var ids) ? ids.FirstOrDefault() : null;
            CallId = request.Headers.TryGetValues(CallHeader, out var values) ? values.FirstOrDefault() : null;

            if (FailNext)
            {
                FailNext = false;
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("transient", Encoding.UTF8, "text/plain"),
                };
            }

            var stream = LastBody is not null
                && JsonNode.Parse(LastBody)?["stream"]?.GetValue<bool>() == true;
            var json = BuildResponse(stream);
            HttpContent content = stream
                ? new TrackingStreamContent(json, StreamingMediaType, ReadChunkSize, () => ContentDisposed = true)
                : new StringContent(json, Encoding.UTF8, "application/json");
            LastContentType = content.Headers.ContentType;

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }

        private string BuildResponse(bool stream)
        {
            static string Chunk(int index, string text) =>
                $$"""{"model":"gpt-oss:20b","created_at":"2024-01-01T00:00:00Z","message":{"role":"assistant","content":"{{text}}"},"done":false}""";

            var cached = promptEvalCachedCount is long value
                ? $",\"prompt_eval_cached_count\":{value}"
                : string.Empty;
            var done = $$"""
                {"model":"gpt-oss:20b","created_at":"2024-01-01T00:00:00Z","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":2048,"eval_count":3{{cached}}}
                """;

            if (!stream) return done;
            return string.Concat(Enumerable.Range(0, chunks).Select(i => Chunk(i, "token") + "\n")) + done + "\n";
        }
    }

    /// <summary>Returns a different cached count per correlation ID to prove concurrent isolation.</summary>
    private sealed class ConcurrentOllamaTerminal : HttpMessageHandler
    {
        private readonly object _gate = new();

        public List<string> CallIds { get; } = [];
        public Dictionary<string, int> CachedByCall { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            var stream = JsonNode.Parse(body)?["stream"]?.GetValue<bool>() == true;
            var callId = request.Headers.GetValues(CallHeader).Single();
            int cached;
            lock (_gate)
            {
                CallIds.Add(callId);
                cached = 100 + CallIds.Count;
                CachedByCall[callId] = cached;
            }

            var done = $$"""
                {"model":"gpt-oss:20b","created_at":"2024-01-01T00:00:00Z","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":2048,"eval_count":3,"prompt_eval_cached_count":{{cached}}}
                """;
            HttpContent content = stream
                ? new TrackingStreamContent(done + "\n", "application/x-ndjson", int.MaxValue, () => { })
                : new StringContent(done, Encoding.UTF8, "application/json");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    /// <summary>Exercises a stream whose bytes arrive in small chunks, with disposal tracking.</summary>
    private sealed class TrackingStreamContent : HttpContent
    {
        private readonly byte[] _bytes;
        private readonly int _maxReadSize;
        private readonly Action _onDispose;

        public TrackingStreamContent(string body, string mediaType, int maxReadSize, Action onDispose)
        {
            _bytes = Encoding.UTF8.GetBytes(body);
            _maxReadSize = maxReadSize;
            _onDispose = onDispose;
            Headers.ContentType = new MediaTypeHeaderValue(mediaType) { CharSet = "utf-8" };
        }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new ChunkedReadStream(_bytes, _maxReadSize, _onDispose));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_bytes, 0, _bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }

        private sealed class ChunkedReadStream(byte[] bytes, int maxReadSize, Action onDispose) : Stream
        {
            private int _position;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => bytes.Length;
            public override long Position { get => _position; set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count) =>
                Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                var count = Math.Min(Math.Min(buffer.Length, maxReadSize), bytes.Length - _position);
                if (count <= 0) return 0;
                bytes.AsSpan(_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                ValueTask.FromResult(Read(buffer.Span));

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing)
            {
                if (disposing) onDispose();
                base.Dispose(disposing);
            }
        }
    }

    /// <summary>Cancelling a partially enumerated stream removes its observation and inner stream.</summary>
    [Fact]
    public async Task GetStreamingResponseAsync_EarlyBreak_DoesNotLeakObservation()
    {
        var store = new OllamaCachedUsageStore();
        var inner = new EndlessStreamingClient(store);
        using var client = new OllamaCachedUsageAugmentingChatClient(inner, store);
        var callId = "";

        await foreach (var _ in client.GetStreamingResponseAsync(
            Prompt(), null, TestContext.Current.CancellationToken))
        {
            callId = inner.LastCallId!;
            break;
        }

        Assert.False(string.IsNullOrEmpty(callId));
        Assert.Null(store.Take(callId));
        Assert.True(inner.EnumeratorDisposed);
    }

    /// <summary>A streaming inner client with no usage update, for the synthetic-update regression.</summary>
    private sealed class StreamingWithoutUsageClient(OllamaCachedUsageStore store) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var callId = options?.AdditionalProperties?.TryGetValue(
                OllamaCachedUsageAugmentingChatClient.CallIdProperty, out string? id) == true ? id : null;
            if (callId is not null) store!.Publish(callId, 777);
            yield return new ChatResponseUpdate
            {
                Contents = [new TextContent("hello")],
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class EndlessStreamingClient(OllamaCachedUsageStore store) : IChatClient
    {
        public string? LastCallId { get; private set; }
        public bool EnumeratorDisposed { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastCallId = options?.AdditionalProperties?.TryGetValue(
                OllamaCachedUsageAugmentingChatClient.CallIdProperty, out string? id) == true ? id : null;
            store.Publish(LastCallId!, 555);

            try
            {
                while (true)
                {
                    await Task.Yield();
                    yield return new ChatResponseUpdate { Contents = [new TextContent("token")] };
                }
            }
            finally
            {
                EnumeratorDisposed = true;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class FailingChatClient : IChatClient
    {
        public List<string> CallIds { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var callId = options?.AdditionalProperties?.TryGetValue(
                OllamaCachedUsageAugmentingChatClient.CallIdProperty, out string? id) == true ? id : null;
            if (callId is not null) CallIds.Add(callId);
            throw new InvalidOperationException("provider failed");
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
