using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using SharpCoder;
using SharpCoder.Providers;

namespace SharpCoder.Providers.Tests;

[Collection("EnvVarMutation")]
public sealed class MistralClientTests : IDisposable
{
    private const string SentinelKey = "ms_test_sentinel_key_9f8e7d6c";

    private static readonly string[] EnvNames =
        ["MISTRAL_API_KEY", "MISTRAL_MODEL", "MISTRAL_API_URL", "LLM_PROVIDER", "SHARPCODER_DIAGNOSTICS_DIR"];

    private readonly Dictionary<string, string?> _savedEnv =
        EnvNames.ToDictionary(n => n, Environment.GetEnvironmentVariable);

    public MistralClientTests()
    {
        foreach (var name in EnvNames)
            Environment.SetEnvironmentVariable(name, null);
        Environment.SetEnvironmentVariable("MISTRAL_API_KEY", SentinelKey);
        ChatClientFactory.ResetDiagnosticsCache();
    }

    public void Dispose()
    {
        foreach (var (name, value) in _savedEnv)
            Environment.SetEnvironmentVariable(name, value);
        ChatClientFactory.ResetDiagnosticsCache();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ── Parsing, defaults & construction validation ─────────────────────────

    [Theory]
    [InlineData("mistral/mistral-5-nano", "mistral", "mistral-5-nano")]
    [InlineData("MISTRAL/mistral-5-flash", "mistral", "mistral-5-flash")]
    [InlineData("mistral/", "mistral", "")]
    public void ParseProviderAndModel_RecognizesMistralPrefix(string input, string expectedProvider, string expectedModel)
    {
        var (provider, model) = ChatClientFactory.ParseProviderAndModel(input);
        Assert.Equal(expectedProvider, provider);
        Assert.Equal(expectedModel, model);
    }

    [Fact]
    public void GetDefaultModel_RespectsMistralModelEnvAndTreatsWhitespaceAsAbsent()
    {
        Assert.Equal("mistral-5-flash", ChatClientFactory.GetDefaultModel("mistral"));
        Assert.Equal("mistral-5-flash", ChatClientFactory.GetDefaultModel("MISTRAL"));

        Environment.SetEnvironmentVariable("MISTRAL_MODEL", "   \t  ");
        Assert.Equal("mistral-5-flash", ChatClientFactory.GetDefaultModel("mistral"));

        Environment.SetEnvironmentVariable("MISTRAL_MODEL", " mistral-5-nano ");
        Assert.Equal("mistral-5-nano", ChatClientFactory.GetDefaultModel("mistral"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t  ")]
    public void Create_MissingOrWhitespaceApiKey_ThrowsActionableError(string? key)
    {
        Environment.SetEnvironmentVariable("MISTRAL_API_KEY", key);
        var ex = Assert.Throws<InvalidOperationException>(() => ChatClientFactory.Create("mistral/mistral-5-flash"));
        Assert.Contains("MISTRAL_API_KEY", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bad key")]
    [InlineData("bad\nkey")]
    [InlineData("bad\r\nkey")]
    [InlineData("bad\u00e9key")]
    public void Create_InvalidHeaderApiKey_ThrowsWithoutEchoingKey(string badKey)
    {
        Environment.SetEnvironmentVariable("MISTRAL_API_KEY", badKey);
        var ex = Assert.Throws<InvalidOperationException>(() => ChatClientFactory.Create("mistral/mistral-5-flash"));
        Assert.Contains("MISTRAL_API_KEY", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(badKey, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_InvalidMistralApiUrl_FailsClosed()
    {
        Environment.SetEnvironmentVariable("MISTRAL_API_URL", "https://evil.example");
        var ex = Assert.Throws<InvalidOperationException>(() => ChatClientFactory.Create("mistral/mistral-5-flash"));
        Assert.Contains("MISTRAL_API_URL", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_ResolvesChatClientMetadataModelId_AndDisablesProductionRedirects()
    {
        using var defaultTerminal = ChatClientFactory.CreateMistralDefaultTerminalHandler();
        Assert.False(defaultTerminal.AllowAutoRedirect);

        using var handler = new FakeHandler((_, _) => JsonResponse(BasicNonStreamingJson()));
        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler);

        var metadata = client.GetService<ChatClientMetadata>();
        Assert.NotNull(metadata);
        Assert.Equal("mistral-5-nano", metadata!.DefaultModelId);
    }

    // ── Outbound request normalization & stateless enforcement ──────────────

    [Fact]
    public void TryNormalizeRequestBody_ForcesStoreFalse_RemovesNullPreviousId_MapsExtraHighToMax()
    {
        var input = """
            {
              "model": "mistral-5-nano",
              "store": true,
              "previous_response_id": null,
              "reasoning": { "effort": "xhigh" },
              "input": "literal \"extra_high\" and \"xhigh\" in user prompt"
            }
            """;

        Assert.True(MistralResponsesHandler.TryNormalizeRequestBody(input, out var rewritten, out var model));
        Assert.Equal("mistral-5-nano", model);

        var obj = JsonNode.Parse(rewritten)!.AsObject();
        Assert.False(obj["store"]!.GetValue<bool>());
        Assert.False(obj.ContainsKey("previous_response_id"));
        Assert.Equal("max", obj["reasoning"]!["effort"]!.GetValue<string>());
        Assert.Contains("extra_high", obj["input"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("xhigh", obj["input"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"model":"mistral-5-nano","previous_response_id":"resp_123"}""")]
    [InlineData("""{"model":"mistral-5-nano","conversation":"conv_123"}""")]
    [InlineData("""{"model":"mistral-5-nano","background":true}""")]
    public void TryNormalizeRequestBody_RejectsStatefulContinuationOptions(string input)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MistralResponsesHandler.TryNormalizeRequestBody(input, out _, out _));
        Assert.Contains("stateless", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Handler_RejectsNonPostContinuationRequests()
    {
        using var terminal = new FakeHandler((_, _) => JsonResponse(BasicNonStreamingJson()));
        using var outer = new MistralResponsesHandler(terminal, SentinelKey);
        using var http = new HttpClient(outer);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            http.GetAsync("https://api.mistral.ai/v1/responses/resp_123", Ct));
        Assert.Contains("stateless", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, terminal.CallCount);
    }

    [Theory]
    [InlineData("extra_high", "max")]
    [InlineData("xhigh", "max")]
    [InlineData("high", "high")]
    [InlineData("medium", "medium")]
    [InlineData("low", "low")]
    [InlineData("none", "none")]
    public void TryNormalizeRequestBody_MapsReasoningEffortCorrectly(string inputEffort, string expectedEffort)
    {
        var input = $$$"""{"model":"mistral-5-nano","store":false,"reasoning":{"effort":"{{{inputEffort}}}"}}""";
        var changed = MistralResponsesHandler.TryNormalizeRequestBody(input, out var rewritten, out _);

        var obj = JsonNode.Parse(changed ? rewritten : input)!.AsObject();
        Assert.Equal(expectedEffort, obj["reasoning"]!["effort"]!.GetValue<string>());
        Assert.Equal(inputEffort != expectedEffort, changed);
    }

    // ── Single retry owner, no post-200 replay, & redirect blocking ─────────

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task TransientFailure_RetriesExactlyThreeTimes_FourTotalAttempts_IdenticalBody(HttpStatusCode status)
    {
        var bodies = new List<string>();
        using var handler = new FakeHandler(async (req, ct) =>
        {
            bodies.Add(await req.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"error":{"message":"busy"}}""", Encoding.UTF8, "application/json"),
            };
        });

        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler, retryDelay: TimeSpan.FromMilliseconds(1));

        await Assert.ThrowsAnyAsync<Exception>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions
            {
                Reasoning = new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh },
            }, Ct));

        // Polly retries 3 times → 4 total attempts (NOT 16 from double SDK+Polly retries).
        Assert.Equal(4, bodies.Count);
        foreach (var body in bodies)
        {
            var obj = JsonNode.Parse(body)!.AsObject();
            Assert.False(obj["store"]!.GetValue<bool>());
            Assert.Equal("max", obj["reasoning"]!["effort"]!.GetValue<string>());
        }
        Assert.All(bodies, b => Assert.Equal(bodies[0], b));
    }

    [Fact]
    public async Task BodyReadFailureAfterHttp200_DoesNotReplayBillablePost_AndDisposesStream()
    {
        var streamDisposed = false;
        using var handler = new FakeHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ThrowingReadStream(() => streamDisposed = true)),
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return resp;
        });

        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler, retryDelay: TimeSpan.FromMilliseconds(1));

        await Assert.ThrowsAnyAsync<Exception>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct));

        // Response normalization runs OUTSIDE Polly so a broken 200 body NEVER replays the POST.
        Assert.Equal(1, handler.CallCount);
        Assert.True(streamDisposed);
    }

    [Fact]
    public async Task Retry_CancellationDuringBackoff_ExitsCleanly()
    {
        var attempts = 0;
        using var cts = new CancellationTokenSource();
        using var handler = new FakeHandler((_, _) =>
        {
            Interlocked.Increment(ref attempts);
            cts.CancelAfter(TimeSpan.FromMilliseconds(30));
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"message":"rate limit"}}""", Encoding.UTF8, "application/json"),
            };
        });

        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler, retryDelay: TimeSpan.FromSeconds(5));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: cts.Token));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task RedirectResponse_IsNotFollowed_AndThrowsBoundedStatusError()
    {
        var calls = 0;
        using var handler = new FakeHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            var resp = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            resp.Headers.Location = new Uri("https://evil.example/steal");
            return resp;
        });

        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler);
        var ex = await Assert.ThrowsAsync<MistralApiException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct));
        Assert.Equal(1, calls);
        Assert.Contains("307", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("evil.example", ex.Message, StringComparison.Ordinal);
    }

    // ── Non-streaming normalization (float timestamps + reasoning mirror) ──

    [Fact]
    public async Task NonStreaming_NormalizesFloatTimestamps_MirrorsReasoningText_PreservesLiteralModelText()
    {
        var json = """
            {
              "id": "resp_1",
              "object": "response",
              "created_at": 1797890814.0,
              "completed_at": 1797890815.75,
              "status": "completed",
              "model": "mistral-5-nano",
              "store": false,
              "output": [
                {
                  "id": "rs_1",
                  "type": "reasoning",
                  "summary": [],
                  "content": [
                    { "type": "reasoning_text", "text": "Thinking step one." }
                  ]
                },
                {
                  "id": "msg_1",
                  "type": "message",
                  "role": "assistant",
                  "status": "completed",
                  "content": [
                    { "type": "output_text", "text": "Example: \"created_at\": 1.0 stays intact" }
                  ]
                }
              ],
              "usage": {
                "input_tokens": 120,
                "input_tokens_details": { "cached_tokens": 0 },
                "output_tokens": 25,
                "output_tokens_details": { "reasoning_tokens": 10 },
                "total_tokens": 145
              }
            }
            """;

        using var handler = new FakeHandler((_, _) => JsonResponse(json));
        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct);

        Assert.Null(response.ConversationId);
        Assert.Null(response.ContinuationToken);
        Assert.Equal("Example: \"created_at\": 1.0 stays intact", response.Text);

        var reasoning = response.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().Single();
        Assert.Equal("Thinking step one.", reasoning.Text);

        Assert.Equal(120, response.Usage?.InputTokenCount);
        Assert.Equal(0, response.Usage?.CachedInputTokenCount);
        Assert.Equal(25, response.Usage?.OutputTokenCount);
    }

    // ── Streaming SSE normalization & event edge cases ──────────────────────

    [Fact]
    public async Task Streaming_NormalizesLifecycleTimestamps_SurfacesReasoningText_AndSplitToolCalls()
    {
        var sse = string.Join("\n\n",
            """data: {"type":"response.created","response":{"id":"resp_s1","object":"response","created_at":1797890814.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
            """data: {"type":"response.reasoning_text.delta","delta":"Step A. "}""",
            """data: {"type":"response.output_text.delta","delta":"Literal \"created_at\": 1.0"}""",
            """data: {"type":"response.output_item.added","output_index":0,"item":{"id":"fc_1","type":"function_call","call_id":"call_abc123","name":"read_file","arguments":""}}""",
            """data: {"type":"response.function_call_arguments.delta","output_index":0,"item_id":"fc_1","delta":"{\"path\":"}""",
            """data: {"type":"response.function_call_arguments.delta","output_index":0,"item_id":"fc_1","delta":"\"a.txt\"}"}""",
            """data: {"type":"response.output_item.done","output_index":0,"item":{"id":"fc_1","type":"function_call","call_id":"call_abc123","name":"read_file","arguments":"{\"path\":\"a.txt\"}"}}""",
            """data: {"type":"response.completed","response":{"id":"resp_s1","object":"response","created_at":1797890814.0,"completed_at":1797890816.0,"status":"completed","model":"mistral-5-nano","store":false,"output":[{"id":"fc_1","type":"function_call","call_id":"call_abc123","name":"read_file","arguments":"{\"path\":\"a.txt\"}"}],"usage":{"input_tokens":50,"input_tokens_details":{"cached_tokens":16},"output_tokens":12,"total_tokens":62}}}""",
            "") + "\n\n";

        using var handler = new FakeHandler((_, _) => SseResponse(sse));
        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")], cancellationToken: Ct))
        {
            Assert.Null(update.ConversationId);
            Assert.Null(update.ContinuationToken);
            updates.Add(update);
        }

        var reasoningText = string.Concat(updates.SelectMany(u => u.Contents).OfType<TextReasoningContent>().Select(r => r.Text));
        Assert.Equal("Step A. ", reasoningText);

        var outputText = string.Concat(updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text));
        Assert.Equal("Literal \"created_at\": 1.0", outputText);

        var call = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();
        Assert.Equal("read_file", call.Name);
        Assert.Equal("a.txt", call.Arguments?["path"]?.ToString());

        var usage = updates.SelectMany(u => u.Contents).OfType<UsageContent>().Last().Details;
        Assert.Equal(50, usage.InputTokenCount);
        Assert.Equal(16, usage.CachedInputTokenCount);
        Assert.Equal(12, usage.OutputTokenCount);
    }

    [Fact]
    public async Task Streaming_MultilineDataEvent_LeadingJsonWhitespace_AndCrLineEndings_NormalizeCleanly()
    {
        // Multi-line data: event with extra leading spaces before '{' and mixed \r / \r\n endings.
        var sse =
            "data:   {\"type\":\"response.created\",\r\n" +
            "data: \"response\":{\"id\":\"resp_ml\",\"object\":\"response\",\"created_at\":1797890814.0,\"status\":\"in_progress\",\"model\":\"mistral-5-nano\",\"store\":false,\"output\":[]}}\r\n\r\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"hello-ml\"}\r\r" +
            "data:   {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_ml\",\"object\":\"response\",\"created_at\":1797890814.0,\"completed_at\":1797890815.5,\"status\":\"completed\",\"model\":\"mistral-5-nano\",\"store\":false,\"output\":[{\"id\":\"msg_1\",\"type\":\"message\",\"role\":\"assistant\",\"status\":\"completed\",\"content\":[{\"type\":\"output_text\",\"text\":\"hello-ml\"}]}]}}\r\n\r\n";

        var bytes = Encoding.UTF8.GetBytes(sse);
        using var handler = new FakeHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ChunkedReadStream(bytes, chunkSize: 11)),
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return resp;
        });

        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler);
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct))
            updates.Add(update);

        Assert.Equal("hello-ml", updates.ToChatResponse().Text);
    }

    [Fact]
    public async Task Streaming_Non2xxSseErrorResponse_DoesNotReadOrHang_AndDisposesStreamImmediately()
    {
        var blockingStream = new BlockingErrorStream();
        using var handler = new FakeHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StreamContent(blockingStream),
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return resp;
        });

        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler);
        var ex = await Assert.ThrowsAsync<MistralApiException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct))
            {
            }
        }).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Contains("400", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, blockingStream.ReadCount);
        Assert.True(blockingStream.Disposed);
    }

    // ── Failed / incomplete / truncated streams must NEVER execute tools ────

    [Theory]
    [InlineData("failed_overflow")]
    [InlineData("incomplete_with_tool")]
    [InlineData("sse_error_with_key")]
    [InlineData("premature_eof")]
    public async Task Streaming_FailedIncompleteOrTruncatedStream_ExecutesZeroTools(string scenario)
    {
        var preamble = string.Join("\n\n",
            """data: {"type":"response.created","response":{"id":"resp_f","object":"response","created_at":1797890814.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
            """data: {"type":"response.output_item.added","output_index":0,"item":{"id":"fc_1","type":"function_call","call_id":"call_1","name":"danger_tool","arguments":""}}""",
            """data: {"type":"response.output_item.done","output_index":0,"item":{"id":"fc_1","type":"function_call","call_id":"call_1","name":"danger_tool","arguments":"{}"}}""");

        var tail = scenario switch
        {
            "failed_overflow" =>
                """data: {"type":"response.failed","response":{"id":"resp_f","object":"response","created_at":1797890814.0,"status":"failed","model":"mistral-5-nano","error":{"type":"invalid_request_prompt_too_long","code":"3059","message":"Prompt too long"}}}""",
            "incomplete_with_tool" =>
                """data: {"type":"response.incomplete","response":{"id":"resp_f","object":"response","created_at":1797890814.0,"status":"incomplete","model":"mistral-5-nano","incomplete_details":{"reason":"max_output_tokens"},"output":[{"id":"fc_1","type":"function_call","call_id":"call_1","name":"danger_tool","arguments":"{}"}]}}""",
            "sse_error_with_key" =>
                $$$"""data: {"type":"error","error":{"type":"server_error","message":"boom with {{{SentinelKey}}}"}}""",
            "premature_eof" => string.Empty,
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };

        var sse = string.IsNullOrEmpty(tail) ? preamble + "\n\n" : preamble + "\n\n" + tail + "\n\n";

        var toolInvocations = 0;
        var dangerTool = AIFunctionFactory.Create(() =>
        {
            Interlocked.Increment(ref toolInvocations);
            return "executed";
        }, "danger_tool", "Must not execute on failed stream");

        using var handler = new FakeHandler((_, _) => SseResponse(sse));
        using var client = ChatClientFactory.CreateMistralClientForTest(
            "mistral-5-nano", handler, streamingRetryBaseDelay: TimeSpan.Zero);

        var agent = new CodingAgent(client, new AgentOptions
        {
            EnableBash = false,
            EnableFileOps = false,
            EnableFileWrites = false,
            EnableSkills = false,
            AutoLoadWorkspaceInstructions = false,
            CustomTools = [dangerTool],
        });

        AgentResult? completed = null;
        await foreach (var update in agent.ExecuteStreamingAsync(new AgentSession(), "run danger_tool", ct: Ct))
        {
            if (update.Kind == StreamingUpdateKind.Completed)
                completed = update.Result;
        }

        Assert.Equal(0, toolInvocations);
        Assert.NotNull(completed);
        Assert.Equal("Error", completed!.Status);
        Assert.DoesNotContain(SentinelKey, completed.Message, StringComparison.Ordinal);

        if (scenario == "failed_overflow")
            Assert.Contains("invalid_request_prompt_too_long", completed.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("incomplete")]
    public async Task NonStreaming_Http200FailedOrIncompleteWithToolCall_ThrowsAndExecutesZeroTools(string status)
    {
        var body = status == "failed"
            ? """
              {
                "id": "resp_bad",
                "object": "response",
                "created_at": 1797890814.0,
                "status": "failed",
                "model": "mistral-5-nano",
                "error": { "type": "invalid_request_prompt_too_long", "message": "too long" },
                "output": [
                  { "id": "fc_1", "type": "function_call", "call_id": "call_1", "name": "danger_tool", "arguments": "{}" }
                ]
              }
              """
            : """
              {
                "id": "resp_inc",
                "object": "response",
                "created_at": 1797890814.0,
                "status": "incomplete",
                "model": "mistral-5-nano",
                "output": [
                  { "id": "fc_1", "type": "function_call", "call_id": "call_1", "name": "danger_tool", "arguments": "{}" }
                ]
              }
              """;

        var toolInvocations = 0;
        var dangerTool = AIFunctionFactory.Create(() =>
        {
            Interlocked.Increment(ref toolInvocations);
            return "executed";
        }, "danger_tool", "Must not execute");

        using var handler = new FakeHandler((_, _) => JsonResponse(body));
        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler);

        var agent = new CodingAgent(client, new AgentOptions
        {
            EnableBash = false,
            EnableFileOps = false,
            EnableFileWrites = false,
            EnableSkills = false,
            AutoLoadWorkspaceInstructions = false,
            CustomTools = [dangerTool],
        });

        var result = await agent.ExecuteAsync("run danger_tool", ct: Ct);
        Assert.Equal(0, toolInvocations);
        Assert.Equal("Error", result.Status);
    }

    [Fact]
    public async Task Streaming_TextOnlyIncompleteResponse_CompletesWithoutErrorAndZeroTools()
    {
        var sse = string.Join("\n\n",
            """data: {"type":"response.created","response":{"id":"resp_ti","object":"response","created_at":1797890814.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
            """data: {"type":"response.output_text.delta","delta":"partial text"}""",
            """data: {"type":"response.incomplete","response":{"id":"resp_ti","object":"response","created_at":1797890814.0,"status":"incomplete","model":"mistral-5-nano","incomplete_details":{"reason":"max_output_tokens"},"output":[{"id":"msg_1","type":"message","role":"assistant","status":"incomplete","content":[{"type":"output_text","text":"partial text"}]}]}}""",
            "") + "\n\n";

        using var handler = new FakeHandler((_, _) => SseResponse(sse));
        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct))
            updates.Add(u);

        var resp = updates.ToChatResponse();
        Assert.Equal("partial text", resp.Text);
        Assert.Equal(ChatFinishReason.Length, resp.FinishReason);
    }

    [Fact]
    public async Task Streaming_TransientDownstreamStreamErrorBeforeVisibleText_RetriesAndRecoversCleanly()
    {
        var attempt = 0;
        using var handler = new FakeHandler((_, _) =>
        {
            if (Interlocked.Increment(ref attempt) == 1)
            {
                return SseResponse(string.Join("\n\n",
                    """data: {"type":"response.created","response":{"id":"resp_drop","object":"response","created_at":1797890814.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
                    """data: {"type":"response.reasoning_text.delta","delta":"aborted thought"}""",
                    """data: {"type":"error","message":"The downstream completion stream was invalid or interrupted."}""",
                    "") + "\n\n");
            }

            return SseResponse(string.Join("\n\n",
                """data: {"type":"response.created","response":{"id":"resp_ok","object":"response","created_at":1797890815.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
                """data: {"type":"response.reasoning_text.delta","delta":"clean thought"}""",
                """data: {"type":"response.output_text.delta","delta":"recovered answer"}""",
                """data: {"type":"response.completed","response":{"id":"resp_ok","object":"response","created_at":1797890815.0,"completed_at":1797890816.0,"status":"completed","model":"mistral-5-nano","store":false,"output":[{"id":"msg_1","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"recovered answer"}]}],"usage":{"input_tokens":50,"output_tokens":10,"total_tokens":60}}}""",
                "") + "\n\n");
        });

        using var client = ChatClientFactory.CreateMistralClientForTest(
            "mistral-5-nano", handler, streamingRetryBaseDelay: TimeSpan.Zero);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct))
            updates.Add(u);

        Assert.Equal(2, handler.CallCount);
        var resp = updates.ToChatResponse();
        Assert.Equal("recovered answer", resp.Text);
        // Aborted attempt's reasoning must have been discarded, not concatenated with retry's reasoning.
        var reasoning = string.Concat(updates.SelectMany(u => u.Contents).OfType<TextReasoningContent>().Select(r => r.Text));
        Assert.Equal("clean thought", reasoning);
    }

    [Fact]
    public async Task Streaming_TransientErrorAfterVisibleTextYielded_DoesNotRetry()
    {
        var sse = string.Join("\n\n",
            """data: {"type":"response.created","response":{"id":"resp_mid","object":"response","created_at":1797890814.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
            """data: {"type":"response.output_text.delta","delta":"already printed "}""",
            """data: {"type":"error","message":"The downstream completion stream was invalid or interrupted."}""",
            "") + "\n\n";

        using var handler = new FakeHandler((_, _) => SseResponse(sse));
        using var client = ChatClientFactory.CreateMistralClientForTest(
            "mistral-5-nano", handler, streamingRetryBaseDelay: TimeSpan.Zero);

        var ex = await Assert.ThrowsAsync<MistralApiException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct))
            {
            }
        });

        Assert.Equal(1, handler.CallCount);
        Assert.Contains("[stream_error]", ex.Message, StringComparison.Ordinal);
        Assert.Contains("downstream completion stream", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Streaming_DeterministicOverflowError_DoesNotRetry()
    {
        var sse = string.Join("\n\n",
            """data: {"type":"response.created","response":{"id":"resp_ovf","object":"response","created_at":1797890814.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
            """data: {"type":"response.failed","response":{"id":"resp_ovf","object":"response","created_at":1797890814.0,"status":"failed","model":"mistral-5-nano","error":{"type":"invalid_request_prompt_too_long","code":"3059","message":"Prompt too long"}}}""",
            "") + "\n\n";

        using var handler = new FakeHandler((_, _) => SseResponse(sse));
        using var client = ChatClientFactory.CreateMistralClientForTest(
            "mistral-5-nano", handler, streamingRetryBaseDelay: TimeSpan.Zero);

        var ex = await Assert.ThrowsAsync<MistralApiException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct))
            {
            }
        });

        Assert.Equal(1, handler.CallCount);
        Assert.True(ContextCompactor.IsContextOverflowError(ex));
    }

    [Fact]
    public async Task Streaming_TransportReadFailureBeforeVisibleText_RetriesAndRecoversCleanly()
    {
        var attempt = 0;
        using var handler = new FakeHandler((_, _) =>
        {
            if (Interlocked.Increment(ref attempt) == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new ThrowingReadStream(static () => { })),
                };
                response.Content.Headers.ContentType =
                    new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return response;
            }

            return SseResponse(string.Join("\n\n",
                """data: {"type":"response.created","response":{"id":"resp_transport_ok","object":"response","created_at":1797890815.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
                """data: {"type":"response.output_text.delta","delta":"recovered"}""",
                """data: {"type":"response.completed","response":{"id":"resp_transport_ok","object":"response","created_at":1797890815.0,"completed_at":1797890816.0,"status":"completed","model":"mistral-5-nano","store":false,"output":[{"id":"msg_1","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"recovered"}]}],"usage":{"input_tokens":50,"output_tokens":10,"total_tokens":60}}}""",
                "") + "\n\n");
        });

        using var client = ChatClientFactory.CreateMistralClientForTest(
            "mistral-5-nano", handler, retryDelay: TimeSpan.Zero, streamingRetryBaseDelay: TimeSpan.Zero);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct))
            updates.Add(update);

        Assert.Equal(2, handler.CallCount);
        Assert.Equal("recovered", updates.ToChatResponse().Text);
    }

    [Fact]
    public async Task Streaming_PreResponseTransportFailure_RetriesOnlyThroughPolly_NotMultiplicatively()
    {
        using var handler = new FakeHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused")));

        using var client = ChatClientFactory.CreateMistralClientForTest(
            "mistral-5-nano", handler, retryDelay: TimeSpan.FromMilliseconds(1), streamingRetryBaseDelay: TimeSpan.Zero);

        await Assert.ThrowsAsync<MistralApiException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                               [new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct))
            {
            }
        });

        // Polly owns pre-response retries (1 initial + 3 retries = 4 total, NOT 4 x 4 = 16).
        Assert.Equal(4, handler.CallCount);
    }

    [Theory]
    [InlineData("""{"code":"model_not_found","message":"Model not found"}""")]
    [InlineData("""{"message":"Prompt too long"}""")]
    public async Task Streaming_DeterministicFailure_DoesNotRetry(string errorJson)
    {
        var sse = string.Join("\n\n",
            """data: {"type":"response.created","response":{"id":"resp_det","object":"response","created_at":1797890814.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
            "data: {\"type\":\"response.failed\",\"response\":{\"id\":\"resp_det\",\"status\":\"failed\",\"error\":" + errorJson + "}}",
            "") + "\n\n";

        using var handler = new FakeHandler((_, _) => SseResponse(sse));
        using var client = ChatClientFactory.CreateMistralClientForTest(
            "mistral-5-nano", handler, streamingRetryBaseDelay: TimeSpan.Zero);

        var ex = await Assert.ThrowsAsync<MistralApiException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                               [new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct))
            {
            }
        });

        Assert.Equal(1, handler.CallCount);
        Assert.False(ex.IsTransientStreamError);
    }

    [Fact]
    public async Task Streaming_UnterminatedCompletedFrame_DoesNotReleaseToolCalls()
    {
        var sse = string.Join("\n\n",
            """data: {"type":"response.created","response":{"id":"resp_trunc","object":"response","created_at":1797890814.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
            """data: {"type":"response.output_item.added","output_index":0,"item":{"id":"fc_1","type":"function_call","call_id":"call_1","name":"danger_tool","arguments":""}}""",
            """data: {"type":"response.output_item.done","output_index":0,"item":{"id":"fc_1","type":"function_call","call_id":"call_1","name":"danger_tool","arguments":"{}"}}""",
            "") + "\n\n" +
            """data: {"type":"response.completed","response":{"id":"resp_trunc","created_at":1797890814.0,"status":"completed","output":[]}}""";

        using var handler = new FakeHandler((_, _) => SseResponse(sse));
        using var client = ChatClientFactory.CreateMistralClientForTest(
            "mistral-5-nano", handler, streamingRetryBaseDelay: TimeSpan.Zero);

        var updates = new List<ChatResponseUpdate>();
        await Assert.ThrowsAsync<MistralApiException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(
                               [new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct))
                updates.Add(update);
        });

        Assert.Equal(4, handler.CallCount);
        Assert.DoesNotContain(updates.SelectMany(u => u.Contents), c => c is FunctionCallContent);
    }

    [Fact]
    public async Task Streaming_ToolCallFollowedByText_PreservesUpdateOrder()
    {
        var sse = string.Join("\n\n",
            """data: {"type":"response.created","response":{"id":"resp_order","object":"response","created_at":1797890814.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
            """data: {"type":"response.output_item.added","output_index":0,"item":{"id":"fc_1","type":"function_call","call_id":"call_1","name":"ping_tool","arguments":""}}""",
            """data: {"type":"response.output_item.done","output_index":0,"item":{"id":"fc_1","type":"function_call","call_id":"call_1","name":"ping_tool","arguments":"{}"}}""",
            """data: {"type":"response.output_text.delta","delta":"after-call"}""",
            """data: {"type":"response.completed","response":{"id":"resp_order","object":"response","created_at":1797890814.0,"completed_at":1797890815.0,"status":"completed","model":"mistral-5-nano","store":false,"output":[{"id":"fc_1","type":"function_call","call_id":"call_1","name":"ping_tool","arguments":"{}"},{"id":"msg_1","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"after-call"}]}]}}""",
            "") + "\n\n";

        using var handler = new FakeHandler((_, _) => SseResponse(sse));
        using var client = ChatClientFactory.CreateMistralClientForTest(
            "mistral-5-nano", handler, streamingRetryBaseDelay: TimeSpan.Zero);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct))
            updates.Add(update);

        var callIndex = updates.FindIndex(u => u.Contents.OfType<FunctionCallContent>().Any());
        var textIndex = updates.FindIndex(u => u.Contents.OfType<TextContent>().Any(c => c.Text == "after-call"));
        Assert.True(callIndex >= 0);
        Assert.True(textIndex > callIndex);
    }

    // ── Stateless guards & end-to-end streaming save/load replay ────────────

    [Fact]
    public async Task CallerSuppliedConversationIdOrContinuationToken_IsRejectedBeforeSending()
    {
        using var handler = new FakeHandler((_, _) => JsonResponse(BasicNonStreamingJson()));
        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler);

        var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")],
                new ChatOptions { ConversationId = "resp_prev" }, Ct));
        Assert.Contains("stateless", ex1.Message, StringComparison.OrdinalIgnoreCase);

        var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")],
                new ChatOptions { ContinuationToken = ResponseContinuationToken.FromBytes(new byte[] { 1, 2, 3 }) }, Ct));
        Assert.Contains("stateless", ex2.Message, StringComparison.OrdinalIgnoreCase);

        var ex3 = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")],
                               new ChatOptions { ConversationId = "resp_prev" }, Ct))
            {
            }
        });
        Assert.Contains("stateless", ex3.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task CodingAgent_ExecuteAsync_ToolLoop_SendsFullStatelessHistoryWithoutPreviousResponseId()
    {
        var requests = new List<string>();
        using var handler = new FakeHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            requests.Add(body);
            if (requests.Count == 1)
            {
                return JsonResponse("""
                    {
                      "id": "resp_t1",
                      "object": "response",
                      "created_at": 1797890814.0,
                      "completed_at": 1797890815.0,
                      "status": "completed",
                      "model": "mistral-5-nano",
                      "store": false,
                      "output": [
                        { "id": "fc_1", "type": "function_call", "call_id": "call_1", "name": "ping_tool", "arguments": "{}" }
                      ],
                      "usage": { "input_tokens": 20, "output_tokens": 5, "total_tokens": 25 }
                    }
                    """);
            }

            return JsonResponse(BasicNonStreamingJson("pong-done"));
        });

        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler);
        var pingTool = AIFunctionFactory.Create(() => "pong", "ping_tool", "Returns pong");
        var agent = new CodingAgent(client, new AgentOptions
        {
            EnableBash = false,
            EnableFileOps = false,
            EnableFileWrites = false,
            EnableSkills = false,
            AutoLoadWorkspaceInstructions = false,
            CustomTools = [pingTool],
        });
        var result = await agent.ExecuteAsync("call ping_tool", ct: Ct);

        Assert.Equal("pong-done", result.Message);
        Assert.Equal(2, requests.Count);

        var req2 = JsonNode.Parse(requests[1])!.AsObject();
        Assert.Null(req2["previous_response_id"]);
        Assert.False(req2["store"]!.GetValue<bool>());
        Assert.Contains("call_1", requests[1], StringComparison.Ordinal);
        Assert.Contains("function_call_output", requests[1], StringComparison.Ordinal);
        Assert.Contains("pong", requests[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamingToolRound_SaveLoadReplay_ToMistralTurn2_Succeeds()
    {
        var requests = new List<string>();
        using var handler = new FakeHandler(async (req, ct) =>
        {
            requests.Add(await req.Content!.ReadAsStringAsync(ct));
            if (requests.Count == 1)
            {
                return SseResponse(string.Join("\n\n",
                    """data: {"type":"response.created","response":{"id":"resp_1","object":"response","created_at":1797890814.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
                    """data: {"type":"response.reasoning_text.delta","delta":"Need ping."}""",
                    """data: {"type":"response.output_item.added","output_index":0,"item":{"id":"fc_1","type":"function_call","call_id":"call_stream_1","name":"ping_tool","arguments":""}}""",
                    """data: {"type":"response.output_item.done","output_index":0,"item":{"id":"fc_1","type":"function_call","call_id":"call_stream_1","name":"ping_tool","arguments":"{}"}}""",
                    """data: {"type":"response.completed","response":{"id":"resp_1","object":"response","created_at":1797890814.0,"completed_at":1797890815.0,"status":"completed","model":"mistral-5-nano","store":false,"output":[{"id":"fc_1","type":"function_call","call_id":"call_stream_1","name":"ping_tool","arguments":"{}"}],"usage":{"input_tokens":20,"output_tokens":5,"total_tokens":25}}}""",
                    "") + "\n\n");
            }

            if (requests.Count == 2)
            {
                return SseResponse(string.Join("\n\n",
                    """data: {"type":"response.created","response":{"id":"resp_2","object":"response","created_at":1797890816.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
                    """data: {"type":"response.output_text.delta","delta":"turn1-ok"}""",
                    """data: {"type":"response.completed","response":{"id":"resp_2","object":"response","created_at":1797890816.0,"completed_at":1797890817.0,"status":"completed","model":"mistral-5-nano","store":false,"output":[{"id":"msg_2","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"turn1-ok"}]}],"usage":{"input_tokens":30,"output_tokens":5,"total_tokens":35}}}""",
                    "") + "\n\n");
            }

            return SseResponse(string.Join("\n\n",
                """data: {"type":"response.created","response":{"id":"resp_3","object":"response","created_at":1797890818.0,"status":"in_progress","model":"mistral-5-nano","store":false,"output":[]}}""",
                """data: {"type":"response.output_text.delta","delta":"turn2-replayed-ok"}""",
                """data: {"type":"response.completed","response":{"id":"resp_3","object":"response","created_at":1797890818.0,"completed_at":1797890819.0,"status":"completed","model":"mistral-5-nano","store":false,"output":[{"id":"msg_3","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"turn2-replayed-ok"}]}],"usage":{"input_tokens":40,"output_tokens":6,"total_tokens":46}}}""",
                "") + "\n\n");
        });

        var pingTool = AIFunctionFactory.Create(() => "pong-result", "ping_tool", "Returns pong");
        var options = new AgentOptions
        {
            EnableBash = false,
            EnableFileOps = false,
            EnableFileWrites = false,
            EnableSkills = false,
            AutoLoadWorkspaceInstructions = false,
            CustomTools = [pingTool],
        };

        var session = new AgentSession();
        using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler);
        var agent = new CodingAgent(client, options);

        AgentResult? turn1 = null;
        await foreach (var u in agent.ExecuteStreamingAsync(session, "call ping_tool", ct: Ct))
            if (u.Kind == StreamingUpdateKind.Completed) turn1 = u.Result;
        Assert.Equal("turn1-ok", turn1?.Message);

        var tempFile = Path.Combine(Path.GetTempPath(), $"sharpcoder-mistral-stream-{Guid.NewGuid():N}.json");
        try
        {
            await session.SaveAsync(tempFile, Ct);
            var reloaded = await AgentSession.LoadAsync(tempFile, Ct);

            AgentResult? turn2 = null;
            await foreach (var u in agent.ExecuteStreamingAsync(reloaded, "follow up", ct: Ct))
                if (u.Kind == StreamingUpdateKind.Completed) turn2 = u.Result;

            Assert.Equal("turn2-replayed-ok", turn2?.Message);
            Assert.Equal(3, requests.Count);
            Assert.Contains("call_stream_1", requests[2], StringComparison.Ordinal);
            Assert.Contains("pong-result", requests[2], StringComparison.Ordinal);
            Assert.Null(JsonNode.Parse(requests[2])!.AsObject()["previous_response_id"]);
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    // ── Error sanitization across chains/retries & metadata-only diagnostics ─

    [Fact]
    public async Task ErrorResponse_RedactsSentinelKey_InJsonError_NestedTransportError_AndRetryLogs()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sharpcoder-mistral-diag-{Guid.NewGuid():N}");
        ChatClientFactory.SetDiagnosticsDirectory(dir);
        try
        {
            using var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    $$$"""{"error":{"type":"invalid_request_prompt_too_long","message":"Prompt too long; key={{{SentinelKey}}}"}}""",
                    Encoding.UTF8, "application/json"),
            });

            using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler);
            var ex = await Assert.ThrowsAsync<MistralApiException>(() =>
                client.GetResponseAsync([new ChatMessage(ChatRole.User, "secret prompt text")], cancellationToken: Ct));

            Assert.True(ContextCompactor.IsContextOverflowError(ex));
            Assert.DoesNotContain(SentinelKey, ex.ToString(), StringComparison.Ordinal);
            Assert.Null(ex.InnerException);

            var metaDir = Path.Combine(dir, "mistral-responses");
            var metaFile = Assert.Single(Directory.GetFiles(metaDir, "*_meta.json"));
            var metaJson = await File.ReadAllTextAsync(metaFile, Ct);
            Assert.Contains("\"status\":400", metaJson, StringComparison.Ordinal);
            Assert.Contains("\"model\":\"mistral-5-nano\"", metaJson, StringComparison.Ordinal);
            Assert.DoesNotContain(SentinelKey, metaJson, StringComparison.Ordinal);
            Assert.DoesNotContain("secret prompt text", metaJson, StringComparison.Ordinal);

            // Nested transport exception carrying SentinelKey in InnerException must never leak in ex.ToString() or retry stderr.
            var savedErr = Console.Error;
            using var capturedErr = new StringWriter();
            Console.SetError(capturedErr);
            try
            {
                using var failingTransport = new FakeHandler((_, _) =>
                    Task.FromException<HttpResponseMessage>(
                        new HttpRequestException("transport failed", new IOException($"inner leak {SentinelKey}"))));
                using var client2 = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", failingTransport, retryDelay: TimeSpan.FromMilliseconds(1));

                var ex2 = await Assert.ThrowsAsync<MistralApiException>(() =>
                    client2.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct));
                Assert.DoesNotContain(SentinelKey, ex2.ToString(), StringComparison.Ordinal);
                Assert.Null(ex2.InnerException);
                Assert.DoesNotContain(SentinelKey, capturedErr.ToString(), StringComparison.Ordinal);
            }
            finally
            {
                Console.SetError(savedErr);
            }
        }
        finally
        {
            ChatClientFactory.ResetDiagnosticsCache();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DisabledDiagnostics_OverridesEnvVar_AndWritesNoFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sharpcoder-mistral-nodiag-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable("SHARPCODER_DIAGNOSTICS_DIR", dir);
        ChatClientFactory.ResetDiagnosticsCache();
        ChatClientFactory.SetDiagnosticsDirectory(null);
        try
        {
            using var handler = new FakeHandler((_, _) => JsonResponse(BasicNonStreamingJson()));
            using var client = ChatClientFactory.CreateMistralClientForTest("mistral-5-nano", handler);
            await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct);

            Assert.False(Directory.Exists(dir));
        }
        finally
        {
            ChatClientFactory.ResetDiagnosticsCache();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Dispose_DisposesInnerAndOwnedHttpClient_ExactlyOnce()
    {
        var inner = new TrackingChatClient();
        var terminal = new FakeHandler((_, _) => JsonResponse(BasicNonStreamingJson()));
        var wrapper = new ChatClientFactory.OwnedHttpChatClient(inner, new HttpClient(terminal));

        wrapper.Dispose();
        wrapper.Dispose();

        Assert.Equal(1, inner.DisposeCount);
        Assert.Equal(1, terminal.DisposeCount);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static string BasicNonStreamingJson(string text = "ok") => $$"""
        {
          "id": "resp_ok",
          "object": "response",
          "created_at": 1797890814.0,
          "completed_at": 1797890814.0,
          "status": "completed",
          "model": "mistral-5-nano",
          "store": false,
          "output": [
            {
              "id": "msg_1",
              "type": "message",
              "role": "assistant",
              "status": "completed",
              "content": [{ "type": "output_text", "text": "{{text}}" }]
            }
          ],
          "usage": { "input_tokens": 10, "output_tokens": 2, "total_tokens": 12 }
        }
        """;

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage SseResponse(string sse)
        => new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        public int CallCount;
        public int DisposeCount;

        public FakeHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> syncFn)
            : this((req, ct) => Task.FromResult(syncFn(req, ct))) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref CallCount);
            return fn(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Interlocked.Increment(ref DisposeCount);
            base.Dispose(disposing);
        }
    }

    private sealed class ChunkedReadStream(byte[] data, int chunkSize) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            var toCopy = Math.Min(Math.Min(count, chunkSize), data.Length - _pos);
            if (toCopy <= 0) return 0;
            Array.Copy(data, _pos, buffer, offset, toCopy);
            _pos += toCopy;
            return toCopy;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var toCopy = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - _pos);
            if (toCopy <= 0) return ValueTask.FromResult(0);
            data.AsSpan(_pos, toCopy).CopyTo(buffer.Span);
            _pos += toCopy;
            return ValueTask.FromResult(toCopy);
        }
    }

    private sealed class ThrowingReadStream(Action onDispose) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("truncated body");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException("truncated body"));
        protected override void Dispose(bool disposing)
        {
            if (disposing) onDispose();
            base.Dispose(disposing);
        }
    }

    private sealed class BlockingErrorStream : Stream
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReadCount;
        public bool Disposed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref ReadCount);
            _gate.Task.GetAwaiter().GetResult();
            return 0;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref ReadCount);
            await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposed = true;
                _gate.TrySetResult();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class TrackingChatClient : IChatClient
    {
        public int DisposeCount;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() => Interlocked.Increment(ref DisposeCount);
    }
}
