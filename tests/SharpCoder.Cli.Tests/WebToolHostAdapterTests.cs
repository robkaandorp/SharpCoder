using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using SharpCoder.Providers.Web;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Contract tests for the CLI-owned adapter around the released Providers Web transport. They pin
/// the two tool names/schemas, fail-closed credentials, request-scoped authorization, and the
/// mandatory host transform without duplicating the Providers transport's exhaustive test suite.
/// </summary>
public class WebToolHostAdapterTests
{
    private const string Key = "abcDEF123-._~+/";

    [Fact]
    public void Create_RegistersSearchThenFetchWithRequiredArguments()
    {
        using var bundle = Bundle(() => Key, new RecordingHandler());

        Assert.Equal(["web_search", "web_fetch"], bundle.Tools.Select(tool => tool.Name));
        var search = Assert.IsAssignableFrom<AIFunction>(bundle.Tools[0]);
        var fetch = Assert.IsAssignableFrom<AIFunction>(bundle.Tools[1]);
        Assert.Contains("query", search.JsonSchema.ToString());
        Assert.Contains("max_results", search.JsonSchema.ToString());
        Assert.Contains("url", fetch.JsonSchema.ToString());
        Assert.Contains("max_lines", fetch.JsonSchema.ToString());
    }

    [Fact]
    public async Task SearchAsync_MissingCredential_DoesNotSendRequest()
    {
        var handler = new RecordingHandler();
        using var bundle = Bundle(() => null, handler);
        var tool = Assert.IsAssignableFrom<AIFunction>(bundle.Tools[0]);

        var result = await tool.InvokeAsync(new AIFunctionArguments(
            new Dictionary<string, object?> { ["query"] = "sharpcoder" }), TestContext.Current.CancellationToken);

        Assert.Equal(WebToolErrorMessages.CredentialUnavailable, result?.ToString());
        Assert.Equal(0, handler.SendCount);
    }

    [Fact]
    public async Task SearchAsync_SendsOnlyQueryAndRequestedCount_ToConfiguredBackend()
    {
        var handler = new RecordingHandler("{\"results\":[]}");
        using var bundle = Bundle(() => Key, handler, new Uri("https://web.example.test:8443/prefix/"));
        var tool = Assert.IsAssignableFrom<AIFunction>(bundle.Tools[0]);

        await tool.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["query"] = "sharpcoder",
            ["max_results"] = 2,
        }), TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://web.example.test:8443", request.Authority);
        Assert.Equal("/prefix/api/web_search", request.AbsolutePath);
        Assert.Equal("Bearer " + Key, request.Authorization);
        using var payload = JsonDocument.Parse(request.Body);
        Assert.Equal(2, payload.RootElement.EnumerateObject().Count());
        Assert.Equal("sharpcoder", payload.RootElement.GetProperty("query").GetString());
        Assert.Equal(2, payload.RootElement.GetProperty("max_results").GetInt32());
    }

    [Fact]
    public async Task FetchAsync_SanitizesRemoteTitleAndContentBeforeModelSeesThem()
    {
        // JsonSerializer escapes control bytes so the remote fixture remains valid JSON.
        var body = JsonSerializer.Serialize(new
        {
            title = "A\u001B[31mB",
            content = "C\u0007D",
            links = new[] { "https://example.test/\u001B[2J" },
        });
        var handler = new RecordingHandler(body);
        using var bundle = Bundle(() => Key, handler);
        var tool = Assert.IsAssignableFrom<AIFunction>(bundle.Tools[1]);

        var result = await tool.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["url"] = "https://example.test/page",
        }), TestContext.Current.CancellationToken);

        var text = result?.ToString() ?? string.Empty;
        Assert.Contains("Title: A[31mB", text);
        Assert.Contains("CD", text);
        Assert.False(text.Contains('\u001B'));
        Assert.False(text.Contains('\u0007'));
    }

    [Fact]
    public void Create_NonHttpsBaseUri_FailsAtStartup()
    {
        var handler = new RecordingHandler();

        Assert.Throws<ArgumentException>(() => Bundle(() => Key, handler, new Uri("http://web.example.test/")));
        Assert.Equal(0, handler.SendCount);
    }

    [Fact]
    public void Create_UserInfoOrQueryInBaseUri_FailsAtStartupWithoutSending()
    {
        var handler = new RecordingHandler();

        Assert.Throws<ArgumentException>(() => Bundle(
            () => Key, handler, new Uri("https://attacker@web.example.test/")));
        Assert.Throws<ArgumentException>(() => Bundle(
            () => Key, handler, new Uri("https://web.example.test/?next=elsewhere")));
        Assert.Equal(0, handler.SendCount);
    }

    private static OllamaWebToolBundle Bundle(
        Func<string?> accessor,
        HttpMessageHandler handler,
        Uri? baseUri = null) =>
        OllamaWebToolBundle.Create(accessor, baseUri ?? OllamaWebToolBundle.DefaultBaseUri, handler);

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
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}
