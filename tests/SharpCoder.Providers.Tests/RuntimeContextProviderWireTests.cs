using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;
using SharpCoder.Providers;

namespace SharpCoder.Providers.Tests;

/// <summary>
/// HTTP-capture tests verifying runtime-context projection (user turn-start footers, tool-result
/// footers, and Gemini reasoning_opaque preservation across ToolCallNameSanitizingChatClient)
/// through real provider request pipelines: Copilot Chat Completions, Copilot Gemini 4 (signed
/// and unsigned), Copilot Responses, and Ollama.
/// </summary>
[Collection("EnvVarMutation")]
public sealed class RuntimeContextProviderWireTests : IDisposable
{
    private readonly string? _origGhToken = Environment.GetEnvironmentVariable("GH_TOKEN");

    public RuntimeContextProviderWireTests()
    {
        Environment.SetEnvironmentVariable("GH_TOKEN", "test-only-non-secret-token");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("GH_TOKEN", _origGhToken);
    }
    private static AgentOptions CreateAgentOptions(params AITool[] tools) => new()
    {
        WorkDirectory = Path.GetTempPath(),
        EnableBash = false,
        EnableFileOps = false,
        EnableSkills = false,
        AutoLoadWorkspaceInstructions = false,
        CustomTools = tools.ToList(),
        SystemPrompt = "Test provider wire prompt."
    };

    [Fact]
    public async Task CopilotChatCompletions_ReceivesProjectedUserAndToolFooters_WhileSessionStaysClean()
    {
        var toolCallJson = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-1",
            model = "gpt-4o",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new
                    {
                        role = "assistant",
                        tool_calls = new[]
                        {
                            new
                            {
                                id = "call_1",
                                type = "function",
                                function = new { name = "echo_tool", arguments = "{\"x\":\"hi\"}" }
                            }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        });
        var finalJson = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-2",
            model = "gpt-4o",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = "done" },
                    finish_reason = "stop"
                }
            }
        });

        var terminal = new CapturingTerminalHandler(
            (HttpStatusCode.OK, "application/json", toolCallJson),
            (HttpStatusCode.OK, "application/json", finalJson));

        using var client = ChatClientFactory.CreateCopilotClientForTest("gpt-4o", terminal);
        await using var agent = new CodingAgent(client, CreateAgentOptions(
            AIFunctionFactory.Create((string x) => $"echo:{x}", "echo_tool")));
        var session = AgentSession.Create("copilot-cc");

        var result = await agent.ExecuteAsync(session, "hello copilot", TestContext.Current.CancellationToken);
        Assert.Equal("Success", result.Status);
        Assert.Equal(2, terminal.Bodies.Count);

        var req2 = JsonNode.Parse(terminal.Bodies[1])!["messages"]!.AsArray();
        var wireUser = req2.First(m => m!["role"]!.GetValue<string>() == "user")!["content"]!.GetValue<string>();
        Assert.StartsWith("hello copilot\n\n[runtime: ", wireUser);
        Assert.EndsWith("]", wireUser);

        var wireTool = req2.First(m => m!["role"]!.GetValue<string>() == "tool")!["content"]!.GetValue<string>();
        Assert.StartsWith("echo:hi\n[took ", wireTool);
        Assert.EndsWith("]", wireTool);

        // Canonical session stays clean
        Assert.Equal("hello copilot", session.MessageHistory[0].Text);
        var storedResult = session.MessageHistory.Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single();
        Assert.Equal("echo:hi", storedResult.Result?.ToString());
    }

    [Fact]
    public async Task CopilotGemini4_SignedAndUnsignedToolExchanges_PreserveSignaturesAndProjectFooters()
    {
        // Pre-seed session with:
        // 1. An unsigned historical tool exchange (flattened by CopilotChatCompletionsBridge for Gemini 4)
        // 2. A signed Gemini exchange with an invalid tool name + reasoning_opaque (repaired by
        //    ToolCallNameSanitizingChatClient, which must preserve reasoning_opaque!).
        var session = AgentSession.Create("gemini-wire");
        var u1 = new ChatMessage(ChatRole.User, "first");
        var unsignedCall = new FunctionCallContent("c_unsigned", "echo_tool", new Dictionary<string, object?> { ["x"] = "1" });
        var unsignedRes = new FunctionResultContent("c_unsigned", "res1");

        var signedCall = new FunctionCallContent("c_signed", "functions.bad_tool", new Dictionary<string, object?> { ["x"] = "2" })
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [CopilotChatCompletionsBridge.ReasoningOpaqueProperty] = "opaque-sig-abc",
                [CopilotChatCompletionsBridge.ReasoningOpaqueModelProperty] = "gemini-4-hydrogen"
            }
        };
        var signedRes = new FunctionResultContent("c_signed", "res2");
        RuntimeContextMetadata.StampFunctionResult(signedRes, "[took 5ms]", 5);

        session.MessageHistory.Add(u1);
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, [unsignedCall]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Tool, [unsignedRes]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, [signedCall]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Tool, [signedRes]));

        var finalJson = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-gem",
            model = "gemini-4-hydrogen",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = "ok gemini" },
                    finish_reason = "stop"
                }
            }
        });
        var terminal = new CapturingTerminalHandler((HttpStatusCode.OK, "application/json", finalJson));

        using var client = ChatClientFactory.CreateCopilotClientForTest("gemini-4-hydrogen", terminal);
        await using var agent = new CodingAgent(client, CreateAgentOptions());

        var result = await agent.ExecuteAsync(session, "second turn", TestContext.Current.CancellationToken);
        Assert.Equal("Success", result.Status);

        var body = Assert.Single(terminal.Bodies);
        var wireJson = JsonNode.Parse(body)!;
        var messages = wireJson["messages"]!.AsArray();

        // Signed assistant message kept reasoning_opaque and had its bad tool name sanitized
        var signedWireAsst = messages.FirstOrDefault(m => m!["tool_calls"] is not null);
        Assert.NotNull(signedWireAsst);
        Assert.Equal("opaque-sig-abc", signedWireAsst!["reasoning_opaque"]!.GetValue<string>());
        Assert.Equal("functions_bad_tool", signedWireAsst["tool_calls"]![0]!["function"]!["name"]!.GetValue<string>());

        // Signed tool result kept projected footer on wire
        var wireTool = messages.First(m => m!["role"]!.GetValue<string>() == "tool")!["content"]!.GetValue<string>();
        Assert.Equal("res2\n[took 5ms]", wireTool);

        // New user message got turn-start runtime footer on wire
        var wireLastUser = messages.Last(m => m!["role"]!.GetValue<string>() == "user")!["content"]!.GetValue<string>();
        Assert.StartsWith("second turn\n\n[runtime: ", wireLastUser);
    }

    [Fact]
    public async Task CopilotResponses_ReceivesProjectedUserAndToolFooters()
    {
        var toolCallResponse = JsonSerializer.Serialize(new
        {
            id = "resp_1",
            status = "completed",
            output = new object[]
            {
                new
                {
                    type = "function_call",
                    id = "fc_1",
                    call_id = "call_r1",
                    name = "echo_tool",
                    arguments = "{\"x\":\"resp\"}"
                }
            }
        });
        var finalResponse = JsonSerializer.Serialize(new
        {
            id = "resp_2",
            status = "completed",
            output = new object[]
            {
                new
                {
                    type = "message",
                    id = "msg_1",
                    role = "assistant",
                    content = new[] { new { type = "output_text", text = "done responses" } }
                }
            }
        });

        var terminal = new CapturingTerminalHandler(
            (HttpStatusCode.OK, "application/json", toolCallResponse),
            (HttpStatusCode.OK, "application/json", finalResponse));

        using var client = ChatClientFactory.CreateCopilotClientForTest("gpt-5.3-codex", terminal);
        await using var agent = new CodingAgent(client, CreateAgentOptions(
            AIFunctionFactory.Create((string x) => $"r:{x}", "echo_tool")));
        var session = AgentSession.Create("copilot-resp");

        var result = await agent.ExecuteAsync(session, "hi responses", TestContext.Current.CancellationToken);
        Assert.Equal("Success", result.Status);
        Assert.Equal(2, terminal.Bodies.Count);

        var body2 = JsonNode.Parse(terminal.Bodies[1])!;
        var input = body2["input"]!.AsArray();
        var serializedInput = input.ToJsonString();
        Assert.Contains("hi responses\\n\\n[runtime: ", serializedInput);
        Assert.Contains("r:resp\\n[took ", serializedInput);
    }

    [Fact]
    public async Task Ollama_ReceivesProjectedUserAndToolFooters()
    {
        var round1 = JsonSerializer.Serialize(new
        {
            model = "gpt-oss:20b",
            message = new
            {
                role = "assistant",
                content = "",
                tool_calls = new[]
                {
                    new
                    {
                        function = new
                        {
                            name = "echo_tool",
                            arguments = new { x = "oll" }
                        }
                    }
                }
            },
            done = true
        });
        var round2 = JsonSerializer.Serialize(new
        {
            model = "gpt-oss:20b",
            message = new { role = "assistant", content = "done ollama" },
            done = true
        });

        var terminal = new CapturingTerminalHandler(
            (HttpStatusCode.OK, "application/json", round1),
            (HttpStatusCode.OK, "application/json", round2));

        using var client = ChatClientFactory.CreateOllamaClientForTest("gpt-oss:20b", terminal);
        await using var agent = new CodingAgent(client, CreateAgentOptions(
            AIFunctionFactory.Create((string x) => $"ol:{x}", "echo_tool")));
        var session = AgentSession.Create("ollama-wire");

        var result = await agent.ExecuteAsync(session, "hi ollama", TestContext.Current.CancellationToken);
        Assert.Equal("Success", result.Status);
        Assert.Equal(2, terminal.Bodies.Count);

        var body2 = JsonNode.Parse(terminal.Bodies[1])!;
        var messages = body2["messages"]!.AsArray();
        var wireUser = messages.First(m => m!["role"]!.GetValue<string>() == "user")!["content"]!.GetValue<string>();
        Assert.StartsWith("hi ollama\n\n[runtime: ", wireUser);

        var wireTool = messages.First(m => m!["role"]!.GetValue<string>() == "tool")!["content"]!.GetValue<string>();
        Assert.Contains("ol:oll\\n[took ", wireTool);
    }

    private sealed class CapturingTerminalHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string MediaType, string Body)> _responses;
        public List<string> Bodies { get; } = [];

        public CapturingTerminalHandler(params (HttpStatusCode Status, string MediaType, string Body)[] responses)
        {
            _responses = new Queue<(HttpStatusCode Status, string MediaType, string Body)>(responses);
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Bodies.Add(body);

            var next = _responses.Count > 0
                ? _responses.Dequeue()
                : (Status: HttpStatusCode.OK, MediaType: "application/json", Body: "{}");

            return new HttpResponseMessage(next.Status)
            {
                Content = new StringContent(next.Body, Encoding.UTF8, next.MediaType)
            };
        }
    }
}
