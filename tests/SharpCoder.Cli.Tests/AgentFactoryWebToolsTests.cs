using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using SharpCoder.Providers.Web;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// End-to-end CLI wiring: OLLAMA_API_KEY gates registration, the tools are guarded by the same
/// authorization boundary as other side-effecting tools, and an actual model-driven call reaches
/// the configured HTTPS backend with a fresh bearer credential and sanitized output.
/// </summary>
public class AgentFactoryWebToolsTests
{
    // RFC 6750 b64token: no internal '=' padding before the final padding run.
    private const string WebKey = "abcDEF123-._~+/";

    [Fact]
    public async Task CreateAsync_WithoutKey_DoesNotRegisterWebTools()
    {
        var client = new CapturingClient();
        var options = CliOptions.Parse(new[] { "run", "task" }, null)!;
        await using var factory = Factory(options, client);

        var (agent, _) = await factory.CreateAsync();
        await agent.ExecuteAsync(AgentSession.Create(), "hello", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("web_search", client.ToolNames);
        Assert.DoesNotContain("web_fetch", client.ToolNames);
        Assert.Contains("read_file", client.ToolNames);
        Assert.Contains("list_skills", client.ToolNames);
    }

    [Fact]
    public async Task CreateAsync_WithKey_RegistersBothWebTools()
    {
        var client = new CapturingClient();
        var options = CliOptions.Parse(new[] { "run", "-y", "task" }, WebKey)!;
        var handler = new RecordingHandler();
        await using var factory = Factory(options, client, handler);

        var (agent, _) = await factory.CreateAsync();
        await agent.ExecuteAsync(AgentSession.Create(), "hello", TestContext.Current.CancellationToken);

        Assert.Contains("web_search", client.ToolNames);
        Assert.Contains("web_fetch", client.ToolNames);
        Assert.Equal(0, handler.SendCount);
    }

    [Fact]
    public async Task CreateAsync_NoWebToolsFlag_DoesNotRegisterWebTools()
    {
        var client = new CapturingClient();
        var options = CliOptions.Parse(new[] { "run", "--no-web-tools", "task" }, WebKey)!;
        await using var factory = Factory(options, client);

        var (agent, _) = await factory.CreateAsync();
        await agent.ExecuteAsync(AgentSession.Create(), "hello", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("web_search", client.ToolNames);
        Assert.DoesNotContain("web_fetch", client.ToolNames);
    }

    [Fact]
    public async Task CreateAsync_WebSearch_DeniedByAuthorization_DoesNotSendRequest()
    {
        var handler = new RecordingHandler();
        var client = new ScriptedClient(new ScriptedClient.Round
        {
            ToolName = "web_search",
            ToolArgs = new Dictionary<string, object?> { ["query"] = "sharpcoder", ["max_results"] = 1 },
        });
        var options = CliOptions.Parse(new[] { "run", "--confirm-tools", "always", "task" }, WebKey)!;
        await using var factory = Factory(options, client, handler, new DenyingPrompter());

        var (agent, _) = await factory.CreateAsync();
        await agent.ExecuteAsync(AgentSession.Create(), "search", TestContext.Current.CancellationToken);

        Assert.Equal(0, handler.SendCount);
        Assert.Contains("declined this tool call", string.Join(" | ", client.ToolResults));
    }

    [Fact]
    public async Task CreateAsync_WebSearch_InvokesBackendWithBearerAndSanitizesOutput()
    {
        // An ANSI escape sequence in the backend title must not reach the model or the terminal.
        // JsonSerializer emits the ESC as \u001b, keeping the response fixture valid JSON.
        var body = JsonSerializer.Serialize(new
        {
            results = new[]
            {
                new { title = "A\u001B[31mB", url = "https://example.test/p", content = "snippet" },
            },
        });
        var handler = new RecordingHandler(body);
        var key = WebKey;
        var client = new ScriptedClient(
            new ScriptedClient.Round
            {
                ToolName = "web_search",
                ToolArgs = new Dictionary<string, object?> { ["query"] = "sharpcoder", ["max_results"] = 1 },
            },
            new ScriptedClient.Round { Text = "Done." });
        var options = CliOptions.Parse(new[] { "run", "-y", "task" }, WebKey)!;
        await using var factory = Factory(options, client, handler, keyAccessor: () => key);

        var (agent, _) = await factory.CreateAsync();
        await agent.ExecuteAsync(AgentSession.Create(), "search", TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/web_search", request.AbsolutePath);
        Assert.Equal("https://ollama.com", request.Authority);
        Assert.Equal("Bearer " + WebKey, request.Authorization);
        using var payload = JsonDocument.Parse(request.Body);
        Assert.Equal("sharpcoder", payload.RootElement.GetProperty("query").GetString());
        Assert.Equal(1, payload.RootElement.GetProperty("max_results").GetInt32());
        Assert.Contains("Title: A[31mB", client.ToolResults[0]);
        Assert.False(client.ToolResults[0].Contains('\u001B'));
    }

    [Fact]
    public async Task CreateAsync_RotatedAndRemovedCredential_AreHandledFailClosed()
    {
        var handler = new RecordingHandler("{\"results\":[]}");
        var key = WebKey;
        var client = new ScriptedClient(
            new ScriptedClient.Round
            {
                ToolName = "web_search",
                ToolArgs = new Dictionary<string, object?> { ["query"] = "one" },
            },
            new ScriptedClient.Round
            {
                ToolName = "web_search",
                ToolArgs = new Dictionary<string, object?> { ["query"] = "two" },
            },
            new ScriptedClient.Round { Text = "Done." });
        var options = CliOptions.Parse(new[] { "run", "-y", "task" }, WebKey)!;
        await using var factory = Factory(options, client, handler, keyAccessor: () =>
        {
            // Read freshly on every web request. After the first call remove the key so the
            // second model-selected call exercises the transport's fail-closed path.
            var current = key;
            key = " ";
            return current;
        });

        var (agent, _) = await factory.CreateAsync();
        key = "rotated-key";
        await agent.ExecuteAsync(AgentSession.Create(), "search", TestContext.Current.CancellationToken);

        // The first call uses the rotated key; the second sees it removed and returns the fixed
        // CredentialUnavailable message without sending another request. A direct invocation with
        // a blank key exercises the same host boundary through the bundle's per-call accessor.
        Assert.Equal(1, handler.SendCount);
        Assert.Equal("Bearer rotated-key", handler.Requests[0].Authorization);
        Assert.Equal(2, client.ToolResults.Count);
        AssertProjectedToolResult(client.ToolResults[0], "No results found.");
        AssertProjectedToolResult(client.ToolResults[1], WebToolErrorMessages.CredentialUnavailable);

        key = " ";
        using var bundle = OllamaWebToolBundle.Create(() => key, OllamaWebToolBundle.DefaultBaseUri, handler);
        var tool = Assert.IsAssignableFrom<AIFunction>(bundle.Tools.Single(t => t.Name == "web_search"));
        var result = await tool.InvokeAsync(new AIFunctionArguments(
            new Dictionary<string, object?> { ["query"] = "three" }), TestContext.Current.CancellationToken);
        Assert.Equal(WebToolErrorMessages.CredentialUnavailable, result?.ToString());
        Assert.Equal(1, handler.SendCount);
    }

    [Fact]
    public async Task CreateAsync_WebBackendOverride_UsesIt()
    {
        var handler = new RecordingHandler("{\"results\":[]}");
        var client = new ScriptedClient(new ScriptedClient.Round
        {
            ToolName = "web_search",
            ToolArgs = new Dictionary<string, object?> { ["query"] = "sharpcoder" },
        });
        var options = CliOptions.Parse(new[] { "run", "-y", "task" }, WebKey)!;
        await using var factory = Factory(options, client, handler,
            webBaseUrl: "https://web.example.test:8443/proxy/");

        var (agent, _) = await factory.CreateAsync();
        await agent.ExecuteAsync(AgentSession.Create(), "search", TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://web.example.test:8443", request.Authority);
        Assert.Equal("/proxy/api/web_search", request.AbsolutePath);
    }

    [Theory]
    [InlineData("http://web.example.test")]
    [InlineData("https://web.example.test?next=elsewhere")]
    [InlineData("https://user@web.example.test")]
    [InlineData("https://web.example.test/ ")]
    public async Task CreateAsync_MalformedWebBackendOverride_FailsStartup(string malformedUrl)
    {
        var client = new CapturingClient();
        var options = CliOptions.Parse(new[] { "run", "-y", "task" }, WebKey)!;
        await using var factory = Factory(options, client, webBaseUrl: malformedUrl);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(factory.CreateAsync);
        Assert.Contains("OLLAMA_WEB_URL", error.Message);
        Assert.Equal(
            "Set OLLAMA_WEB_URL to an absolute HTTPS URL, or unset it to use https://ollama.com/.",
            StartupErrorHints.For(error.Message));
        Assert.Empty(client.ToolNames);
    }

    private static AgentFactory Factory(
        CliOptions options,
        IChatClient client,
        HttpMessageHandler? handler = null,
        IToolConfirmationPrompter? prompter = null,
        Func<string?>? keyAccessor = null,
        string? webBaseUrl = null) =>
        new(options,
            new ConsoleUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => client,
            prompter,
            keyAccessor ?? (() => WebKey),
            handler,
            webBaseUrl);

    private sealed class DenyingPrompter : IToolConfirmationPrompter
    {
        public Task<ToolConfirmationAnswer> AskAsync(ToolAuthorizationContext context, CancellationToken ct) =>
            Task.FromResult(ToolConfirmationAnswer.No);
    }

    private sealed class CapturingClient : IChatClient
    {
        public List<string> ToolNames { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ToolNames.AddRange((options?.Tools ?? []).Select(tool => tool.Name));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ScriptedClient(params ScriptedClient.Round[] rounds) : IChatClient
    {
        private int _index;

        public List<string> ToolResults { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            // Tool results accumulate across rounds. Keep only the latest snapshot of each call id.
            var latest = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var content in messages.SelectMany(message => message.Contents))
                if (content is FunctionResultContent result)
                    latest[result.CallId] = result.Result?.ToString() ?? "(null)";
            ToolResults.Clear();
            ToolResults.AddRange(latest.Values);

            // The tool loop continues until the fake model returns a plain text response. Once all
            // scripted rounds are consumed, always finish with text rather than repeating a tool call.
            var round = _index < rounds.Length ? rounds[_index++] : new Round { Text = "Done." };
            if (round.ToolName is not null)
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    [new FunctionCallContent($"call_{_index}", round.ToolName, round.ToolArgs ?? new())]))
                { FinishReason = ChatFinishReason.ToolCalls });
            }

            return Task.FromResult(new ChatResponse(
                new ChatMessage(ChatRole.Assistant, round.Text ?? string.Empty))
            { FinishReason = ChatFinishReason.Stop });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            await Task.Yield();
            foreach (var update in response.ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }

        internal sealed class Round
        {
            public string? ToolName;
            public Dictionary<string, object?>? ToolArgs;
            public string? Text;
        }
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Authority,
        string AbsolutePath,
        string? Authorization,
        string Body);

    private sealed class RecordingHandler(string body = "{\"results\":[]}") : HttpMessageHandler
    {
        private readonly List<RecordedRequest> _requests = [];
        private int _sendCount;

        public IReadOnlyList<RecordedRequest> Requests => _requests.ToArray();
        public int SendCount => Volatile.Read(ref _sendCount);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendCount);
            var requestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            _requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped),
                request.RequestUri.AbsolutePath,
                request.Headers.Authorization?.ToString(),
                requestBody));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }

    private static void AssertProjectedToolResult(string actual, string expectedPayload)
    {
        var idx = actual.LastIndexOf("\n[took ", StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Expected projected runtime footer in tool result: {actual}");
        Assert.Equal(expectedPayload, actual[..idx]);
        Assert.EndsWith("]", actual[(idx + 1)..], StringComparison.Ordinal);
    }
}
