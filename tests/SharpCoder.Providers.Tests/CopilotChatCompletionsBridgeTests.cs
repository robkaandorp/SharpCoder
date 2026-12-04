using Microsoft.Extensions.AI;
using OpenAI;
using SharpCoder.Providers;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SharpCoder.Providers.Tests;

/// <summary>
/// Unit and end-to-end tests for <see cref="CopilotChatCompletionsBridge"/>,
/// <see cref="CopilotChatCompletionsClient"/>, and <see cref="CopilotChatCompletionsBridgeHandler"/>:
/// <list type="bullet">
/// <item>Streaming SSE <c>finish_reason="error"</c> interception, transparent retry before any
/// visible output, and controlled <see cref="HttpRequestException"/> after retry exhaustion or
/// mid-stream failure;</item>
/// <item>Non-streaming and streaming <c>reasoning_opaque</c> capture, persistence across JSON
/// round-trips (matching <c>AgentSession</c>), and same-model replay;</item>
/// <item>Lossless outbound flattening of unsigned or foreign-model historical tool-call exchanges
/// for Copilot Gemini 4 models without mutating caller <see cref="ChatMessage"/> history.</item>
/// </list>
/// </summary>
public sealed class CopilotChatCompletionsBridgeTests
{
    private static readonly TimeSpan FastRetry = TimeSpan.FromMilliseconds(1);

    private const string SseErrorChunk =
        "data: {\"id\":\"chatcmpl-err\",\"model\":\"gemini-4-hydrogen\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"error\"}]}\n\n" +
        "data: [DONE]\n\n";

    private const string SseTextSuccess =
        "data: {\"id\":\"chatcmpl-ok\",\"model\":\"gemini-4-hydrogen\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"hello\"},\"finish_reason\":null}]}\n\n" +
        "data: {\"id\":\"chatcmpl-ok\",\"model\":\"gemini-4-hydrogen\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
        "data: [DONE]\n\n";

    private const string SseMidStreamError =
        "data: {\"id\":\"chatcmpl-mid\",\"model\":\"gemini-4-hydrogen\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"partial \"},\"finish_reason\":null}]}\n\n" +
        "data: {\"id\":\"chatcmpl-mid\",\"model\":\"gemini-4-hydrogen\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"error\"}]}\n\n" +
        "data: [DONE]\n\n";

    private static string SseToolCallWithOpaque(string model, string callId, string fnName, string argsJson, string opaque) =>
        "data: " + JsonSerializer.Serialize(new
        {
            id = "chatcmpl-tc",
            model,
            choices = new[]
            {
                new
                {
                    index = 0,
                    delta = new
                    {
                        role = "assistant",
                        reasoning_opaque = opaque,
                        tool_calls = new[]
                        {
                            new
                            {
                                index = 0,
                                id = callId,
                                type = "function",
                                function = new { name = fnName, arguments = argsJson }
                            }
                        }
                    },
                    finish_reason = (string?)null
                }
            }
        }) + "\n\n" +
        "data: " + JsonSerializer.Serialize(new
        {
            id = "chatcmpl-tc",
            model,
            choices = new[]
            {
                new
                {
                    index = 0,
                    delta = new { },
                    finish_reason = "tool_calls"
                }
            }
        }) + "\n\n" +
        "data: [DONE]\n\n";

    private static string SseToolCallThenTrailingOpaque(string model, string callId, string fnName, string argsJson, string opaque) =>
        "data: " + JsonSerializer.Serialize(new
        {
            id = "chatcmpl-tc",
            model,
            choices = new[]
            {
                new
                {
                    index = 0,
                    delta = new
                    {
                        role = "assistant",
                        tool_calls = new[]
                        {
                            new
                            {
                                index = 0,
                                id = callId,
                                type = "function",
                                function = new { name = fnName, arguments = argsJson }
                            }
                        }
                    },
                    finish_reason = (string?)null
                }
            }
        }) + "\n\n" +
        "data: " + JsonSerializer.Serialize(new
        {
            id = "chatcmpl-tc",
            model,
            choices = new[]
            {
                new
                {
                    index = 0,
                    delta = new { reasoning_opaque = opaque },
                    finish_reason = "tool_calls"
                }
            }
        }) + "\n\n" +
        "data: [DONE]\n\n";

    private static string NonStreamingToolCallWithOpaque(string model, string callId, string fnName, string argsJson, string opaque) =>
        JsonSerializer.Serialize(new
        {
            id = "chatcmpl-tc",
            model,
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new
                    {
                        role = "assistant",
                        content = (string?)null,
                        reasoning_opaque = opaque,
                        tool_calls = new[]
                        {
                            new
                            {
                                id = callId,
                                type = "function",
                                function = new { name = fnName, arguments = argsJson }
                            }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        });

    private static string NonStreamingTextSuccess(string model, string text) =>
        JsonSerializer.Serialize(new
        {
            id = "chatcmpl-ok",
            model,
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = text },
                    finish_reason = "stop"
                }
            }
        });

    // ── SSE finish_reason="error" handling & retry ──────────────────────────

    [Fact]
    public async Task StreamingSse_TransientErrorFinishReasonBeforeContent_RetriesAndSucceeds()
    {
        var terminal = new ScriptedTerminalHandler(
            (HttpStatusCode.OK, "text/event-stream", SseErrorChunk),
            (HttpStatusCode.OK, "text/event-stream", SseErrorChunk),
            (HttpStatusCode.OK, "text/event-stream", SseTextSuccess));

        using var client = CreateBridgedCopilotChatClient("gemini-4-hydrogen", terminal);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        Assert.Equal("hello", updates.ToChatResponse().Text);
        Assert.Equal(3, terminal.CapturedRequestBodies.Count);
    }

    [Fact]
    public async Task StreamingSse_PersistentErrorFinishReason_ExhaustsRetriesAndThrowsSafeHttpRequestException()
    {
        var terminal = new ScriptedTerminalHandler(
            (HttpStatusCode.OK, "text/event-stream", SseErrorChunk));

        using var client = CreateBridgedCopilotChatClient("gemini-4-hydrogen", terminal);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "hi")],
                cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(ChatClientFactory.CopilotChoiceMergingHandler.ProviderErrorFinishReasonMessage, ex.Message);
        // 1 initial attempt + 3 retries = 4 total requests.
        Assert.Equal(1 + CopilotChatCompletionsClient.DefaultMaxStreamingErrorRetries, terminal.CapturedRequestBodies.Count);
    }

    [Fact]
    public async Task StreamingSse_ErrorFinishReasonAfterVisibleText_DoesNotRetryAndThrowsSafeHttpRequestException()
    {
        var terminal = new ScriptedTerminalHandler(
            (HttpStatusCode.OK, "text/event-stream", SseMidStreamError),
            (HttpStatusCode.OK, "text/event-stream", SseTextSuccess));

        using var client = CreateBridgedCopilotChatClient("gemini-4-hydrogen", terminal);

        var receivedText = new StringBuilder();
        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "hi")],
                cancellationToken: TestContext.Current.CancellationToken))
            {
                if (!string.IsNullOrEmpty(update.Text))
                    receivedText.Append(update.Text);
            }
        });

        Assert.Equal("partial ", receivedText.ToString());
        Assert.Equal(ChatClientFactory.CopilotChoiceMergingHandler.ProviderErrorFinishReasonMessage, ex.Message);
        // Must NOT retry once visible text was already streamed to the caller.
        Assert.Single(terminal.CapturedRequestBodies);
    }

    // ── reasoning_opaque capture, persistence & replay ──────────────────────

    [Fact]
    public async Task StreamingSse_ReasoningOpaque_SurvivesToChatResponseAndJsonRoundTrip_AndReplaysOnTurn2()
    {
        const string model = "gemini-4-hydrogen";
        const string opaque = "ENC_HYDROGEN_SIG_ABC123";
        const string callId = "call_h1";

        var terminal = new ScriptedTerminalHandler(
            (HttpStatusCode.OK, "text/event-stream", SseToolCallWithOpaque(model, callId, "read_file", "{\"path\":\"a.txt\"}", opaque)),
            (HttpStatusCode.OK, "text/event-stream", SseTextSuccess));

        using var client = CreateBridgedCopilotChatClient(model, terminal);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "read a.txt")],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        var assistantMsg = Assert.Single(updates.ToChatResponse().Messages);

        // Round-trip through AIJsonUtilities.DefaultOptions (same serializer as AgentSession).
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "read a.txt"),
            assistantMsg,
            new(ChatRole.Tool, [new FunctionResultContent(callId, "file contents")]),
            new(ChatRole.User, "summarize")
        };
        var serialized = JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions);
        var reloaded = JsonSerializer.Deserialize<List<ChatMessage>>(serialized, AIJsonUtilities.DefaultOptions)!;

        var turn2Updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            reloaded,
            cancellationToken: TestContext.Current.CancellationToken))
        {
            turn2Updates.Add(update);
        }

        Assert.Equal("hello", turn2Updates.ToChatResponse().Text);
        Assert.Equal(2, terminal.CapturedRequestBodies.Count);

        var turn2Json = JsonNode.Parse(terminal.CapturedRequestBodies[1])!.AsObject();
        var messages = turn2Json["messages"]!.AsArray();
        var assistantWire = messages.First(m => m!["role"]!.GetValue<string>() == "assistant")!.AsObject();

        Assert.Equal(opaque, assistantWire["reasoning_opaque"]?.GetValue<string>());
        Assert.NotNull(assistantWire["tool_calls"]);
        Assert.Contains(messages, m => m!["role"]!.GetValue<string>() == "tool");
    }

    [Fact]
    public async Task StreamingSse_TrailingReasoningOpaqueChunk_StillAttachesToFunctionCallAndReplays()
    {
        const string model = "gemini-4-hydrogen";
        const string opaque = "ENC_TRAILING_SIG_999";
        const string callId = "call_trail";

        var terminal = new ScriptedTerminalHandler(
            (HttpStatusCode.OK, "text/event-stream", SseToolCallThenTrailingOpaque(model, callId, "glob", "{\"pattern\":\"*.cs\"}", opaque)),
            (HttpStatusCode.OK, "text/event-stream", SseTextSuccess));

        using var client = CreateBridgedCopilotChatClient(model, terminal);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "find cs files")],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        var assistantMsg = Assert.Single(updates.ToChatResponse().Messages);

        await foreach (var _ in client.GetStreamingResponseAsync(
            [
                new(ChatRole.User, "find cs files"),
                assistantMsg,
                new(ChatRole.Tool, [new FunctionResultContent(callId, "a.cs")]),
            ],
            cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var turn2Json = JsonNode.Parse(terminal.CapturedRequestBodies[1])!.AsObject();
        var assistantWire = turn2Json["messages"]!.AsArray()
            .First(m => m!["role"]!.GetValue<string>() == "assistant")!.AsObject();

        Assert.Equal(opaque, assistantWire["reasoning_opaque"]?.GetValue<string>());
        Assert.NotNull(assistantWire["tool_calls"]);
    }

    [Fact]
    public async Task NonStreaming_ReasoningOpaque_CapturedAndReplayedOnSubsequentTurn()
    {
        const string model = "gemini-4-hydrogen";
        const string opaque = "ENC_UNARY_SIG_42";
        const string callId = "call_u1";

        var terminal = new ScriptedTerminalHandler(
            (HttpStatusCode.OK, "application/json", NonStreamingToolCallWithOpaque(model, callId, "read_file", "{\"path\":\"b.txt\"}", opaque)),
            (HttpStatusCode.OK, "application/json", NonStreamingTextSuccess(model, "done")));

        using var client = CreateBridgedCopilotChatClient(model, terminal);

        var turn1 = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "read b.txt")],
            cancellationToken: TestContext.Current.CancellationToken);

        var assistantMsg = Assert.Single(turn1.Messages);
        var turn2 = await client.GetResponseAsync(
            [
                new(ChatRole.User, "read b.txt"),
                assistantMsg,
                new(ChatRole.Tool, [new FunctionResultContent(callId, "contents of b")]),
                new(ChatRole.User, "now explain")
            ],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("done", turn2.Text);

        var turn2Json = JsonNode.Parse(terminal.CapturedRequestBodies[1])!.AsObject();
        var messages = turn2Json["messages"]!.AsArray();
        var assistantWire = messages.First(m => m!["role"]!.GetValue<string>() == "assistant")!.AsObject();

        Assert.Equal(opaque, assistantWire["reasoning_opaque"]?.GetValue<string>());
        Assert.NotNull(assistantWire["tool_calls"]);
        Assert.Contains(messages, m => m!["role"]!.GetValue<string>() == "tool");
    }

    // ── Lossless outbound flattening for unsigned / foreign-model history ───

    [Fact]
    public async Task Gemini4_UnsignedHistoricalToolCall_IsFlattenedLosslesslyWithoutMutatingCallerMessages()
    {
        const string model = "gemini-4-hydrogen";
        const string callId = "call_old_1";

        var terminal = new ScriptedTerminalHandler(
            (HttpStatusCode.OK, "text/event-stream", SseTextSuccess));

        using var client = CreateBridgedCopilotChatClient(model, terminal);

        var originalAssistant = new ChatMessage(ChatRole.Assistant,
        [
            new TextContent("Let me inspect that."),
            new FunctionCallContent(callId, "read_file", new Dictionary<string, object?> { ["path"] = "README.md" })
        ]);
        var originalTool = new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, "# SharpCoder")]);
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "what is this repo?"),
            originalAssistant,
            originalTool,
            new(ChatRole.Assistant, "It is SharpCoder."),
            new(ChatRole.User, "list its projects")
        };

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync(history, cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(u);

        Assert.Equal("hello", updates.ToChatResponse().Text);

        // Verify caller's ChatMessage objects were NEVER mutated.
        Assert.Single(originalAssistant.Contents.OfType<FunctionCallContent>());
        Assert.Equal(ChatRole.Tool, originalTool.Role);

        // Verify outbound JSON flattened the unsigned assistant tool_calls + tool result losslessly.
        var wire = JsonNode.Parse(Assert.Single(terminal.CapturedRequestBodies))!.AsObject();
        var wireMessages = wire["messages"]!.AsArray();

        Assert.DoesNotContain(wireMessages, m => m!["role"]!.GetValue<string>() == "tool");
        Assert.DoesNotContain(wireMessages, m => m!["tool_calls"] is not null);

        var flattenedAssistant = wireMessages[1]!.AsObject();
        Assert.Equal("assistant", flattenedAssistant["role"]!.GetValue<string>());
        var assistantText = flattenedAssistant["content"]!.GetValue<string>();
        Assert.Contains("Let me inspect that.", assistantText);
        Assert.Contains("[Prior tool call read_file (id=call_old_1):", assistantText);
        Assert.Contains("README.md", assistantText);

        var flattenedToolResult = wireMessages[2]!.AsObject();
        Assert.Equal("user", flattenedToolResult["role"]!.GetValue<string>());
        var toolResultText = flattenedToolResult["content"]!.GetValue<string>();
        Assert.Contains("[Prior tool result for read_file (id=call_old_1)]", toolResultText);
        Assert.Contains("# SharpCoder", toolResultText);
    }

    [Fact]
    public async Task Gemini4_CrossModelSignature_FromNeonToHydrogen_IsNotReplayedAndIsFlattened()
    {
        const string callId = "call_neon_1";
        var neonAssistant = new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent(callId, "glob", new Dictionary<string, object?> { ["pattern"] = "*.cs" })]);
        CopilotChatCompletionsBridge.AttachSignature(neonAssistant, "ENC_NEON_SIG_XYZ", "gemini-4-neon");

        var terminal = new ScriptedTerminalHandler(
            (HttpStatusCode.OK, "text/event-stream", SseTextSuccess));

        using var client = CreateBridgedCopilotChatClient("gemini-4-hydrogen", terminal);

        await foreach (var _ in client.GetStreamingResponseAsync(
            [
                new(ChatRole.User, "find files"),
                neonAssistant,
                new(ChatRole.Tool, [new FunctionResultContent(callId, "Program.cs")]),
                new(ChatRole.User, "continue")
            ],
            cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var wire = JsonNode.Parse(Assert.Single(terminal.CapturedRequestBodies))!.AsObject();
        var wireMessages = wire["messages"]!.AsArray();

        Assert.DoesNotContain("ENC_NEON_SIG_XYZ", terminal.CapturedRequestBodies[0]);
        Assert.DoesNotContain(wireMessages, m => m!["role"]!.GetValue<string>() == "tool");
        Assert.DoesNotContain(wireMessages, m => m!["tool_calls"] is not null);

        // Adjacent flattened tool result + follow-up user turn are coalesced cleanly into one user message.
        var lastUser = wireMessages[^1]!.AsObject();
        Assert.Equal("user", lastUser["role"]!.GetValue<string>());
        var lastUserText = lastUser["content"]!.GetValue<string>();
        Assert.Contains("Program.cs", lastUserText);
        Assert.Contains("continue", lastUserText);
    }

    [Fact]
    public async Task Gemini4_MixedHistory_FlattensUnsignedPriorTurnWhilePreservingSignedCurrentModelTurn()
    {
        const string model = "gemini-4-hydrogen";
        const string oldCallId = "call_from_claude";
        const string newCallId = "call_from_hydrogen";
        const string hydrogenOpaque = "ENC_HYDROGEN_CURRENT";

        var oldAssistant = new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent(oldCallId, "read_file", new Dictionary<string, object?> { ["path"] = "old.txt" })]);

        var newAssistant = new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent(newCallId, "read_file", new Dictionary<string, object?> { ["path"] = "new.txt" })]);
        CopilotChatCompletionsBridge.AttachSignature(newAssistant, hydrogenOpaque, model);

        var terminal = new ScriptedTerminalHandler(
            (HttpStatusCode.OK, "text/event-stream", SseTextSuccess));

        using var client = CreateBridgedCopilotChatClient(model, terminal);

        await foreach (var _ in client.GetStreamingResponseAsync(
            [
                new(ChatRole.User, "first"),
                oldAssistant,
                new(ChatRole.Tool, [new FunctionResultContent(oldCallId, "old content")]),
                new(ChatRole.Assistant, "done with old"),
                new(ChatRole.User, "second"),
                newAssistant,
                new(ChatRole.Tool, [new FunctionResultContent(newCallId, "new content")]),
            ],
            cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var wire = JsonNode.Parse(Assert.Single(terminal.CapturedRequestBodies))!.AsObject();
        var wireMessages = wire["messages"]!.AsArray();

        // Old unsigned exchange is flattened; new signed exchange keeps structured tool_calls + tool + reasoning_opaque.
        var toolMessages = wireMessages.Where(m => m!["role"]!.GetValue<string>() == "tool").ToList();
        var singleTool = Assert.Single(toolMessages)!.AsObject();
        Assert.Equal(newCallId, singleTool["tool_call_id"]!.GetValue<string>());

        var signedAssistant = wireMessages.Single(m => m!["tool_calls"] is not null)!.AsObject();
        Assert.Equal(hydrogenOpaque, signedAssistant["reasoning_opaque"]!.GetValue<string>());

        // Old tool content is still present in plain text (lossless).
        Assert.Contains("old content", terminal.CapturedRequestBodies[0]);
        Assert.Contains("old.txt", terminal.CapturedRequestBodies[0]);
    }

    [Fact]
    public async Task NonGeminiModel_UnsignedHistoricalToolCall_IsLeftCompletelyUntouched()
    {
        const string callId = "call_claude_1";
        var assistant = new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent(callId, "read_file", new Dictionary<string, object?> { ["path"] = "a.txt" })]);

        var terminal = new ScriptedTerminalHandler(
            (HttpStatusCode.OK, "application/json", NonStreamingTextSuccess("claude-sonnet-4.6", "ok")));

        using var client = CreateBridgedCopilotChatClient("claude-sonnet-4.6", terminal);

        var response = await client.GetResponseAsync(
            [
                new(ChatRole.User, "read a.txt"),
                assistant,
                new(ChatRole.Tool, [new FunctionResultContent(callId, "hello world")]),
            ],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("ok", response.Text);

        var wire = JsonNode.Parse(Assert.Single(terminal.CapturedRequestBodies))!.AsObject();
        var wireMessages = wire["messages"]!.AsArray();
        Assert.Contains(wireMessages, m => m!["role"]!.GetValue<string>() == "tool");
        Assert.Contains(wireMessages, m => m!["tool_calls"] is not null);
    }

    [Fact]
    public void RequiresGeminiThoughtSignatures_MatchesOnlyGemini4Models()
    {
        Assert.True(CopilotChatCompletionsBridge.RequiresGeminiThoughtSignatures("gemini-4-hydrogen"));
        Assert.True(CopilotChatCompletionsBridge.RequiresGeminiThoughtSignatures("GEMINI-4-NEON"));
        Assert.True(CopilotChatCompletionsBridge.RequiresGeminiThoughtSignatures("gemini-4-argon"));
        Assert.True(CopilotChatCompletionsBridge.RequiresGeminiThoughtSignatures("gemini-4-carbon"));

        Assert.False(CopilotChatCompletionsBridge.RequiresGeminiThoughtSignatures("gemini-2.5-pro"));
        Assert.False(CopilotChatCompletionsBridge.RequiresGeminiThoughtSignatures("claude-sonnet-4.6"));
        Assert.False(CopilotChatCompletionsBridge.RequiresGeminiThoughtSignatures("gpt-5"));
        Assert.False(CopilotChatCompletionsBridge.RequiresGeminiThoughtSignatures(null));
        Assert.False(CopilotChatCompletionsBridge.RequiresGeminiThoughtSignatures(""));
    }

    [Fact]
    public async Task StreamingSse_CancellationDuringRetryDelay_PropagatesOperationCanceledException()
    {
        var terminal = new ScriptedTerminalHandler(
            (HttpStatusCode.OK, "text/event-stream", SseErrorChunk));

        var bridge = new CopilotChatCompletionsBridge();
        var httpClient = new HttpClient(
            new CopilotChatCompletionsBridgeHandler(
                bridge,
                ChatClientFactory.CreateResilientHandler(
                    ChatClientFactory.BuildHandlerChain(
                        new ChatClientFactory.CopilotChoiceMergingHandler(),
                        new ReasoningEffortMappingHandler(ChatClientFactory.CopilotExtraHighMapping),
                        terminal),
                    FastRetry)))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        var openAi = new OpenAIClient(
            new ApiKeyCredential("test-only-non-secret-token"),
            new OpenAIClientOptions
            {
                Endpoint = ChatClientFactory.DefaultCopilotApiEndpoint,
                Transport = new HttpClientPipelineTransport(httpClient),
                NetworkTimeout = TimeSpan.FromMinutes(30),
                RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            });

        // Use a long retry delay so cancelling during the backoff delay is deterministic.
        var inner = new CopilotChatCompletionsClient(
            openAi.GetChatClient("gemini-4-hydrogen").AsIChatClient(),
            "gemini-4-hydrogen",
            bridge,
            streamingRetryBaseDelay: TimeSpan.FromSeconds(30));

        using var client = new ChatClientFactory.OwnedCopilotChatClient(inner, httpClient);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "hi")],
                cancellationToken: cts.Token))
            {
            }
        });

        Assert.Single(terminal.CapturedRequestBodies);
    }

    [Fact]
    public void RewriteOutboundRequestBody_CoalescesMultipleFlattenedToolResultsAndLeavesMultimodalUserIntact()
    {
        var body = JsonSerializer.Serialize(new
        {
            model = "gemini-4-hydrogen",
            messages = new object[]
            {
                new { role = "user", content = "inspect both files" },
                new
                {
                    role = "assistant",
                    content = (string?)null,
                    tool_calls = new[]
                    {
                        new { id = "c1", type = "function", function = new { name = "read_file", arguments = "{\"path\":\"a.txt\"}" } },
                        new { id = "c2", type = "function", function = new { name = "read_file", arguments = "{\"path\":\"b.txt\"}" } }
                    }
                },
                new { role = "tool", tool_call_id = "c1", content = "alpha" },
                new { role = "tool", tool_call_id = "c2", content = "beta" },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = "compare them to this screenshot" }
                    }
                }
            }
        });

        var rewritten = CopilotChatCompletionsBridgeHandler.RewriteOutboundRequestBody(
            body, "gemini-4-hydrogen", Array.Empty<CopilotChatCompletionsBridge.MessageSignature>());

        var root = JsonNode.Parse(rewritten)!.AsObject();
        var msgs = root["messages"]!.AsArray();

        // Expected: [user("inspect both files"), assistant("[Prior tool call c1]\n[Prior tool call c2]"),
        //            user("[Prior tool result c1]...\n\n[Prior tool result c2]..."), user([multimodal array])]
        Assert.Equal(4, msgs.Count);
        Assert.Equal("assistant", msgs[1]!["role"]!.GetValue<string>());
        Assert.Contains("c1", msgs[1]!["content"]!.GetValue<string>());
        Assert.Contains("c2", msgs[1]!["content"]!.GetValue<string>());

        Assert.Equal("user", msgs[2]!["role"]!.GetValue<string>());
        var coalescedTools = msgs[2]!["content"]!.GetValue<string>();
        Assert.Contains("alpha", coalescedTools);
        Assert.Contains("beta", coalescedTools);

        // Multimodal array content user message must remain an array, not stringified.
        Assert.IsType<JsonArray>(msgs[3]!["content"]);
    }

    private static IChatClient CreateBridgedCopilotChatClient(string model, HttpMessageHandler terminal)
    {
        var bridge = new CopilotChatCompletionsBridge();
        var httpClient = new HttpClient(
            new CopilotChatCompletionsBridgeHandler(
                bridge,
                ChatClientFactory.CreateResilientHandler(
                    ChatClientFactory.BuildHandlerChain(
                        new ChatClientFactory.CopilotChoiceMergingHandler(),
                        new ReasoningEffortMappingHandler(ChatClientFactory.CopilotExtraHighMapping),
                        terminal),
                    FastRetry)))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        var openAi = new OpenAIClient(
            new ApiKeyCredential("test-only-non-secret-token"),
            new OpenAIClientOptions
            {
                Endpoint = ChatClientFactory.DefaultCopilotApiEndpoint,
                Transport = new HttpClientPipelineTransport(httpClient),
                NetworkTimeout = TimeSpan.FromMinutes(30),
                RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            });

        var inner = new CopilotChatCompletionsClient(
            openAi.GetChatClient(model).AsIChatClient(),
            model,
            bridge,
            streamingRetryBaseDelay: FastRetry);

        return new ChatClientFactory.OwnedCopilotChatClient(inner, httpClient);
    }

    private sealed class ScriptedTerminalHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string MediaType, string Body)> _responses;

        public ScriptedTerminalHandler(params (HttpStatusCode Status, string MediaType, string Body)[] responses)
        {
            _responses = new Queue<(HttpStatusCode, string, string)>(responses);
        }

        public List<string> CapturedRequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null)
                CapturedRequestBodies.Add(await request.Content.ReadAsStringAsync(ct));

            var (status, mediaType, body) = _responses.Count > 1
                ? _responses.Dequeue()
                : _responses.Peek();

            return new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new StringContent(body, Encoding.UTF8, mediaType)
            };
        }
    }
}

/// <summary>
/// End-to-end tests exercising the REAL <see cref="ChatClientFactory.CreateCopilotClientForTest(string, HttpMessageHandler, TimeSpan?, TimeSpan?)"/>
/// production factory path (token resolution + endpoint discovery + <see cref="CopilotChatCompletionsBridgeHandler"/>
/// + <see cref="CopilotChatCompletionsClient"/> + <see cref="ChatClientFactory.OwnedCopilotChatClient"/>).
/// Serialized via <c>EnvVarMutation</c> because it temporarily sets <c>GITHUB_TOKEN</c>.
/// </summary>
[Collection("EnvVarMutation")]
public sealed class CopilotChatCompletionsProductionFactoryTests : IDisposable
{
    private static readonly TimeSpan FastRetry = TimeSpan.FromMilliseconds(1);

    private readonly string? _origGhToken = Environment.GetEnvironmentVariable("GH_TOKEN");
    private readonly string? _origGithubToken = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
    private readonly HttpMessageHandler? _origLookupHandler = CopilotEndpointDiscovery.LookupHandler;

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("GH_TOKEN", _origGhToken);
        Environment.SetEnvironmentVariable("GITHUB_TOKEN", _origGithubToken);
        CopilotEndpointDiscovery.LookupHandler = _origLookupHandler;
        CopilotEndpointDiscovery.ResetCache();
    }

    [Fact]
    public async Task ProductionFactory_Gemini4Hydrogen_RetriesSseErrorAndReplaysReasoningOpaque()
    {
        Environment.SetEnvironmentVariable("GH_TOKEN", null);
        Environment.SetEnvironmentVariable("GITHUB_TOKEN", "ghu_test_copilot_bridge_token");
        CopilotEndpointDiscovery.ResetCache();
        CopilotEndpointDiscovery.LookupHandler = new StubLookupHandler();

        const string sseError =
            "data: {\"id\":\"e1\",\"model\":\"gemini-4-hydrogen\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"error\"}]}\n\n" +
            "data: [DONE]\n\n";
        const string sseToolCall =
            "data: {\"id\":\"tc1\",\"model\":\"gemini-4-hydrogen\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning_opaque\":\"PROD_SIG_777\",\"tool_calls\":[{\"index\":0,\"id\":\"call_prod_1\",\"type\":\"function\",\"function\":{\"name\":\"glob\",\"arguments\":\"{\\\"pattern\\\":\\\"*.cs\\\"}\"}}]},\"finish_reason\":null}]}\n\n" +
            "data: {\"id\":\"tc1\",\"model\":\"gemini-4-hydrogen\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n" +
            "data: [DONE]\n\n";
        const string sseDone =
            "data: {\"id\":\"ok1\",\"model\":\"gemini-4-hydrogen\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"all good\"},\"finish_reason\":null}]}\n\n" +
            "data: {\"id\":\"ok1\",\"model\":\"gemini-4-hydrogen\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: [DONE]\n\n";

        var terminal = new SequenceTerminalHandler(sseError, sseToolCall, sseDone);

        using var client = ChatClientFactory.CreateCopilotClientForTest(
            "gemini-4-hydrogen",
            terminal,
            retryDelay: FastRetry,
            streamingRetryBaseDelay: FastRetry);

        // Production factory still returns OwnedCopilotChatClient as the outermost wrapper.
        Assert.IsType<ChatClientFactory.OwnedCopilotChatClient>(client);

        // Turn 1: first SSE attempt fails with finish_reason="error", second succeeds with tool_call + reasoning_opaque.
        var turn1Updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "find cs")],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            turn1Updates.Add(u);
        }

        var turn1Assistant = Assert.Single(turn1Updates.ToChatResponse().Messages);
        Assert.Equal(2, terminal.Bodies.Count);

        // Turn 2: replaying Turn 1's assistant message includes reasoning_opaque on the wire.
        var turn2Updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync(
            [
                new(ChatRole.User, "find cs"),
                turn1Assistant,
                new(ChatRole.Tool, [new FunctionResultContent("call_prod_1", "Program.cs")]),
            ],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            turn2Updates.Add(u);
        }

        Assert.Equal("all good", turn2Updates.ToChatResponse().Text);
        Assert.Equal(3, terminal.Bodies.Count);
        Assert.Contains("\"reasoning_opaque\":\"PROD_SIG_777\"", terminal.Bodies[2]);
    }

    private sealed class StubLookupHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(
                    "{\"endpoints\":{\"api\":\"https://api.githubcopilot.com\"}}",
                    Encoding.UTF8,
                    "application/json")
            });
    }

    private sealed class SequenceTerminalHandler : HttpMessageHandler
    {
        private readonly Queue<string> _bodies;

        public SequenceTerminalHandler(params string[] sseBodies)
            => _bodies = new Queue<string>(sseBodies);

        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsStringAsync(ct));

            var body = _bodies.Count > 1 ? _bodies.Dequeue() : _bodies.Peek();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
