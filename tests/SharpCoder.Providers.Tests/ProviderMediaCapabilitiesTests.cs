#pragma warning disable OPENAI001 // ResponsesClient.AsIChatClient is experimental
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenAI;
using SharpCoder;
using SharpCoder.Providers;

namespace SharpCoder.Providers.Tests;

public class ProviderMediaCapabilitiesTests
{
    [Fact]
    public void ParseCopilot_ParsesVisionLimitsExplicitFalseAndMalformedValues()
    {
        var json = """
        {
          "data": [
            {
              "id": "claude-test",
              "name": "Claude Test",
              "vendor": "Anthropic",
              "capabilities": {
                "type": "chat",
                "supports": { "tool_calls": true, "vision": true },
                "limits": {
                  "max_context_window_tokens": 200000,
                  "vision": {
                    "max_prompt_images": 5,
                    "max_prompt_image_size": 3145728,
                    "supported_media_types": [
                      "IMAGE/PNG",
                      "image/jpeg",
                      "image/png",
                      "application/pdf",
                      "not-a-mime",
                      "bad/a/b",
                      "has space/type"
                    ]
                  }
                }
              }
            },
            {
              "id": "malformed-mime-pdf",
              "capabilities": {
                "type": "chat",
                "supports": { "vision": true },
                "limits": {
                  "vision": {
                    "supported_media_types": [
                      "application/p\u0000df",
                      "\u202Eapplication/pdf",
                      "application/pdf\n",
                      "image/png"
                    ]
                  }
                }
              }
            },
            {
              "id": "gemini-no-gif",
              "capabilities": {
                "type": "chat",
                "supports": { "tool_calls": true, "vision": true },
                "limits": {
                  "vision": {
                    "max_prompt_images": 10,
                    "max_prompt_image_size": 3145728,
                    "supported_media_types": ["image/jpeg", "image/png", "image/webp", "image/heic", "image/heif", "application/pdf"]
                  }
                }
              }
            },
            {
              "id": "text-only-omitted",
              "capabilities": {
                "type": "chat",
                "supports": { "tool_calls": true }
              }
            },
            {
              "id": "text-only-explicit-false",
              "capabilities": {
                "type": "chat",
                "supports": { "tool_calls": true, "vision": false }
              }
            },
            {
              "id": "malformed-vision-prop",
              "capabilities": {
                "type": "chat",
                "supports": { "tool_calls": true, "vision": "yes" }
              }
            },
            {
              "id": "unknown-caps"
            },
            {
              "id": "zero-limits",
              "capabilities": {
                "type": "chat",
                "supports": { "vision": true },
                "limits": {
                  "vision": {
                    "max_prompt_images": 0,
                    "max_prompt_image_size": -100,
                    "supported_media_types": ["image/png"]
                  }
                }
              }
            }
          ]
        }
        """;

        var models = ProviderModelCatalog.ParseCopilot(json);

        var claude = Assert.Single(models, m => m.Id == "claude-test");
        Assert.NotNull(claude.Media);
        Assert.True(claude.Media.SupportsVision);
        Assert.Equal(5, claude.Media.MaxPromptImages);
        Assert.Equal(3_145_728L, claude.Media.MaxPromptImageSizeBytes);
        Assert.Equal(["image/png", "image/jpeg", "application/pdf"], claude.Media.SupportedMediaTypes);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)claude.Media.SupportedMediaTypes!).Add("x/y"));
        Assert.True(claude.ExplicitlySupportsPdf);
        Assert.Equal(MediaSupportLevel.Supported, claude.EvaluateMediaSupport("image/png"));
        Assert.Equal(MediaSupportLevel.Supported, claude.EvaluateMediaSupport("APPLICATION/PDF"));
        Assert.Equal(MediaSupportLevel.Unsupported, claude.EvaluateMediaSupport("image/gif"));
        Assert.Equal(MediaSupportLevel.Unsupported, claude.EvaluateMediaSupport("image/heic"));
        Assert.Equal(MediaSupportLevel.Unsupported, claude.EvaluateMediaSupport("audio/wav"));

        // Malformed MIME tokens containing control/bidi/newline chars must be rejected, NEVER repaired into application/pdf.
        var malformedPdf = Assert.Single(models, m => m.Id == "malformed-mime-pdf");
        Assert.False(malformedPdf.ExplicitlySupportsPdf);
        Assert.Equal(["image/png"], malformedPdf.Media!.SupportedMediaTypes);
        Assert.Equal(MediaSupportLevel.Unsupported, malformedPdf.EvaluateMediaSupport("application/pdf"));
        Assert.Equal(MediaSupportLevel.Supported, malformedPdf.EvaluateMediaSupport("image/png"));

        var gemini = Assert.Single(models, m => m.Id == "gemini-no-gif");
        Assert.Equal(MediaSupportLevel.Supported, gemini.EvaluateMediaSupport("image/heic"));
        Assert.Equal(MediaSupportLevel.Supported, gemini.EvaluateMediaSupport("image/heif"));
        Assert.Equal(MediaSupportLevel.Unsupported, gemini.EvaluateMediaSupport("image/gif"));
        Assert.Equal(MediaSupportLevel.Supported, gemini.EvaluateMediaSupport("application/pdf"));

        var textOmitted = Assert.Single(models, m => m.Id == "text-only-omitted");
        Assert.False(textOmitted.Media!.SupportsVision);
        Assert.Equal(MediaSupportLevel.Unsupported, textOmitted.EvaluateMediaSupport("image/png"));
        Assert.Equal(MediaSupportLevel.Unsupported, textOmitted.EvaluateMediaSupport("application/pdf"));

        var textExplicitFalse = Assert.Single(models, m => m.Id == "text-only-explicit-false");
        Assert.False(textExplicitFalse.Media!.SupportsVision);
        Assert.Equal(MediaSupportLevel.Unsupported, textExplicitFalse.EvaluateMediaSupport("image/png"));

        // Malformed non-boolean "vision": "yes" must stay Unknown rather than being conflated with omission.
        var malformedVision = Assert.Single(models, m => m.Id == "malformed-vision-prop");
        Assert.Null(malformedVision.Media);
        Assert.Equal(MediaSupportLevel.Unknown, malformedVision.EvaluateMediaSupport("image/png"));
        Assert.Equal(MediaSupportLevel.Unsupported, malformedVision.EvaluateMediaSupport("application/pdf"));
        Assert.Equal(MediaSupportLevel.Unsupported, malformedVision.EvaluateMediaSupport("image/heic"));

        var unknown = Assert.Single(models, m => m.Id == "unknown-caps");
        Assert.Null(unknown.Media);
        Assert.False(unknown.ExplicitlySupportsPdf);
        Assert.Equal(MediaSupportLevel.Unknown, unknown.EvaluateMediaSupport("image/png"));
        Assert.Equal(MediaSupportLevel.Unsupported, unknown.EvaluateMediaSupport("image/heic"));
        Assert.Equal(MediaSupportLevel.Unsupported, unknown.EvaluateMediaSupport("application/pdf"));

        var zeroLimits = Assert.Single(models, m => m.Id == "zero-limits");
        Assert.NotNull(zeroLimits.Media);
        Assert.Null(zeroLimits.Media.MaxPromptImages);
        Assert.Null(zeroLimits.Media.MaxPromptImageSizeBytes);
        Assert.Equal(["image/png"], zeroLimits.Media.SupportedMediaTypes);
    }

    [Fact]
    public void ParseMistral_ParsesVisionFlagAndNeverAdvertisesPdfOrHeic()
    {
        var json = """
        {
          "data": [
            { "id": "pixtral", "capabilities": { "completion_chat": true, "vision": true } },
            { "id": "codestral", "capabilities": { "completion_chat": true, "vision": false } },
            { "id": "omitted", "capabilities": { "completion_chat": true } },
            { "id": "no-caps" }
          ]
        }
        """;

        var models = ProviderModelCatalog.ParseMistral(json);

        var pixtral = Assert.Single(models, m => m.Id == "pixtral");
        Assert.NotNull(pixtral.Media);
        Assert.True(pixtral.Media.SupportsVision);
        Assert.False(pixtral.ExplicitlySupportsPdf);
        Assert.Equal(MediaSupportLevel.Supported, pixtral.EvaluateMediaSupport("image/png"));
        Assert.Equal(MediaSupportLevel.Supported, pixtral.EvaluateMediaSupport("image/webp"));
        Assert.Equal(MediaSupportLevel.Unsupported, pixtral.EvaluateMediaSupport("image/heic"));
        Assert.Equal(MediaSupportLevel.Unsupported, pixtral.EvaluateMediaSupport("image/heif"));
        Assert.Equal(MediaSupportLevel.Unsupported, pixtral.EvaluateMediaSupport("application/pdf"));

        var codestral = Assert.Single(models, m => m.Id == "codestral");
        Assert.False(codestral.Media!.SupportsVision);
        Assert.Equal(MediaSupportLevel.Unsupported, codestral.EvaluateMediaSupport("image/png"));
        Assert.Equal(MediaSupportLevel.Unsupported, codestral.EvaluateMediaSupport("application/pdf"));

        var omitted = Assert.Single(models, m => m.Id == "omitted");
        Assert.Null(omitted.Media);
        Assert.Equal(MediaSupportLevel.Unknown, omitted.EvaluateMediaSupport("image/png"));
        Assert.Equal(MediaSupportLevel.Unsupported, omitted.EvaluateMediaSupport("application/pdf"));

        var noCaps = Assert.Single(models, m => m.Id == "no-caps");
        Assert.Null(noCaps.Media);
        Assert.Equal(MediaSupportLevel.Unknown, noCaps.EvaluateMediaSupport("image/png"));
        Assert.Equal(MediaSupportLevel.Unsupported, noCaps.EvaluateMediaSupport("application/pdf"));
    }

    [Fact]
    public void ParseOllama_AndMergeShow_HandlesVisionEvenBeyondDisplayCap()
    {
        var extraCaps = Enumerable.Range(0, 40).Select(i => $"\"cap{i}\"").Append("\"vision\"");
        var tagsJson = $$"""
        {
          "models": [
            { "name": "llava:latest", "capabilities": ["completion", "vision"] },
            { "name": "llama3:latest", "capabilities": ["completion", "tools"] },
            { "name": "many-caps:latest", "capabilities": [{{string.Join(",", extraCaps)}}] },
            { "name": "legacy:latest" }
          ]
        }
        """;

        var models = ProviderModelCatalog.ParseOllamaTags(tagsJson);

        var llava = Assert.Single(models, m => m.Id == "llava:latest");
        Assert.True(llava.Media!.SupportsVision);
        Assert.Equal(MediaSupportLevel.Supported, llava.EvaluateMediaSupport("image/jpeg"));
        Assert.Equal(MediaSupportLevel.Unsupported, llava.EvaluateMediaSupport("application/pdf"));

        var manyCaps = Assert.Single(models, m => m.Id == "many-caps:latest");
        Assert.True(manyCaps.Media!.SupportsVision);
        Assert.Equal(MediaSupportLevel.Supported, manyCaps.EvaluateMediaSupport("image/png"));

        var llama = Assert.Single(models, m => m.Id == "llama3:latest");
        Assert.False(llama.Media!.SupportsVision);
        Assert.Equal(MediaSupportLevel.Unsupported, llama.EvaluateMediaSupport("image/png"));
        Assert.Equal(MediaSupportLevel.Unsupported, llama.EvaluateMediaSupport("application/pdf"));

        var legacy = Assert.Single(models, m => m.Id == "legacy:latest");
        Assert.Null(legacy.Media);
        Assert.Equal(MediaSupportLevel.Unknown, legacy.EvaluateMediaSupport("image/png"));
        Assert.Equal(MediaSupportLevel.Unsupported, legacy.EvaluateMediaSupport("application/pdf"));

        var merged = ProviderModelCatalog.MergeOllamaShow(
            legacy,
            """{"capabilities":["completion","vision","tools"],"model_info":{"m.context_length":131072}}""");
        Assert.True(merged.Media!.SupportsVision);
        Assert.Equal(MediaSupportLevel.Supported, merged.EvaluateMediaSupport("image/png"));
        Assert.Equal(MediaSupportLevel.Unsupported, merged.EvaluateMediaSupport("application/pdf"));
    }

    [Fact]
    public async Task CopilotResponses_Hermetic_SerializesPdfDataContentWithExactBytesAndToolOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.7\nexact-payload-12345");
        var toolCallJson = JsonSerializer.Serialize(new
        {
            id = "resp-1",
            @object = "response",
            created_at = 1_700_000_000,
            status = "completed",
            model = "gpt-5.3-codex",
            output = new object[]
            {
                new
                {
                    id = "fc-1",
                    type = "function_call",
                    call_id = "call-1",
                    name = "inspect_attachment",
                    arguments = """{"path":"spec.pdf"}"""
                }
            }
        });
        var finalJson = JsonSerializer.Serialize(new
        {
            id = "resp-2",
            @object = "response",
            created_at = 1_700_000_001,
            status = "completed",
            model = "gpt-5.3-codex",
            output = new object[]
            {
                new
                {
                    id = "msg-2",
                    type = "message",
                    role = "assistant",
                    status = "completed",
                    content = new[] { new { type = "output_text", text = "read pdf", annotations = Array.Empty<object>() } }
                }
            }
        });

        var terminal = new CapturingPdfHandler(toolCallJson, finalJson);
        using var client = ChatClientFactory.CreateCopilotClientForTestFull(
            useResponsesApi: true,
            terminal,
            http => new OpenAIClient(
                new ApiKeyCredential("hermetic-test-token"),
                new OpenAIClientOptions
                {
                    Endpoint = ChatClientFactory.DefaultCopilotApiEndpoint,
                    Transport = new HttpClientPipelineTransport(http),
                    RetryPolicy = new ClientRetryPolicy(0),
                }).GetResponsesClient().AsIChatClient("gpt-5.3-codex"));

        var inspectTool = AIFunctionFactory.Create((string path) =>
        {
            ToolAttachmentInjection.Publish(new ImageAttachment
            {
                Data = pdfBytes,
                MediaType = "application/pdf",
                Name = path,
            });
            return $"Loaded {path}.";
        }, "inspect_attachment");

        await using var agent = new CodingAgent(client, new AgentOptions
        {
            EnableBash = false,
            EnableFileOps = false,
            EnableSkills = false,
            AutoLoadWorkspaceInstructions = false,
            CustomTools = [inspectTool],
        });

        var result = await agent.ExecuteAsync("summarize spec.pdf", ct);
        Assert.Equal("Success", result.Status);
        Assert.Equal(2, terminal.Bodies.Count);

        var req2 = JsonNode.Parse(terminal.Bodies[1])!;
        var input = req2["input"]!.AsArray();
        var toolOutputIdx = -1;
        var fileMessageIdx = -1;
        JsonNode? filePart = null;
        for (var i = 0; i < input.Count; i++)
        {
            var item = input[i];
            if (item?["type"]?.GetValue<string>() == "function_call_output")
                toolOutputIdx = i;
            if (item?["content"] is JsonArray contentArr)
            {
                var found = contentArr.FirstOrDefault(p => p?["type"]?.GetValue<string>() == "input_file");
                if (found is not null)
                {
                    fileMessageIdx = i;
                    filePart = found;
                }
            }
        }

        Assert.True(toolOutputIdx >= 0);
        Assert.True(fileMessageIdx > toolOutputIdx, "input_file must appear after function_call_output.");
        Assert.NotNull(filePart);
        Assert.Equal("spec.pdf", filePart!["filename"]?.GetValue<string>());
        var fileData = filePart["file_data"]?.GetValue<string>();
        Assert.NotNull(fileData);
        Assert.StartsWith("data:application/pdf;base64,", fileData, StringComparison.Ordinal);
        var decoded = Convert.FromBase64String(fileData!["data:application/pdf;base64,".Length..]);
        Assert.Equal(pdfBytes, decoded);
    }

    [Fact]
    public async Task CopilotChatCompletions_Hermetic_SerializesPdfDataContentWithExactBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        var responseJson = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-1",
            model = "gpt-4.1",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = "ok" },
                    finish_reason = "stop"
                }
            }
        });

        var terminal = new CapturingPdfHandler(responseJson);
        using var client = ChatClientFactory.CreateCopilotClientForTestFull(
            useResponsesApi: false,
            terminal,
            http => new OpenAIClient(
                new ApiKeyCredential("hermetic-test-token"),
                new OpenAIClientOptions
                {
                    Endpoint = ChatClientFactory.DefaultCopilotApiEndpoint,
                    Transport = new HttpClientPipelineTransport(http),
                    RetryPolicy = new ClientRetryPolicy(0),
                }).GetChatClient("gpt-4.1").AsIChatClient());

        var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.7\nchat-completions-bytes");
        var message = new ChatMessage(ChatRole.User,
        [
            new TextContent("summarize"),
            new DataContent(pdfBytes, "application/pdf") { Name = "spec.pdf" }
        ]);

        var response = await client.GetResponseAsync([message], new ChatOptions(), ct);
        Assert.Equal("ok", response.Text);
        var body = Assert.Single(terminal.Bodies);
        var root = JsonNode.Parse(body)!;
        var messages = root["messages"]!.AsArray();
        var userContent = messages[0]!["content"]!.AsArray();
        var filePart = Assert.Single(userContent, p => p!["type"]?.GetValue<string>() == "file");
        Assert.Equal("spec.pdf", filePart!["file"]!["filename"]?.GetValue<string>());
        var fileData = filePart["file"]!["file_data"]?.GetValue<string>();
        Assert.NotNull(fileData);
        Assert.StartsWith("data:application/pdf;base64,", fileData, StringComparison.Ordinal);
        var decoded = Convert.FromBase64String(fileData!["data:application/pdf;base64,".Length..]);
        Assert.Equal(pdfBytes, decoded);
    }

    private sealed class CapturingPdfHandler(params string[] responses) : HttpMessageHandler
    {
        private int _index;
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            var json = responses[Math.Min(_index++, responses.Length - 1)];
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
