using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using SharpCoder.Providers.Web;

namespace SharpCoder.Providers.Tests.Web;

/// <summary>Small representative suite for the public Ollama web-tool behavior.</summary>
public sealed class OllamaWebToolsPublicBehaviorTests
{
    private const string Endpoint = "https://web.example.test";
    private const string Credential = "abcDEF123-._~+/=";
    private const string Secret = "SENTINEL_SECRET_DO_NOT_LEAK_7f31";

    [Theory]
    [InlineData("search", "q", 3, "/api/web_search")]
    [InlineData("fetch", "https://page.example.test/a?b=1#c", null, "/api/web_fetch")]
    [InlineData("path-prefix", "q", 5, "/prefix/api/web_search")]
    public async Task Requests_UsePostRoutesPayloadsAndRequestScopedAuthentication(
        string scenario, string input, int? maxResults, string expectedPath)
    {
        var handler = Handler.Json(scenario == "fetch" ? "{}" : "{\"results\":[]}");
        var options = Options(handler, baseUri: scenario == "path-prefix" ? Endpoint + "/prefix" : Endpoint);
        var client = new OllamaWebClient(options);

        if (scenario == "fetch")
        {
            var fetch = await client.FetchAsync(input, TestContext.Current.CancellationToken);
            Assert.True(fetch.IsSuccess);
        }
        else
        {
            var search = await client.SearchAsync(input, maxResults!.Value, TestContext.Current.CancellationToken);
            Assert.True(search.IsSuccess);
        }

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(expectedPath, request.AbsolutePath);
        Assert.Equal("Bearer " + Credential, request.Authorization);
        Assert.StartsWith("application/json", request.ContentType, StringComparison.Ordinal);
        Assert.DoesNotContain("INHERITED", request.Authorization, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(request.Body);
        if (scenario == "fetch")
        {
            Assert.Single(json.RootElement.EnumerateObject());
            Assert.Equal(input, json.RootElement.GetProperty("url").GetString());
        }
        else
        {
            Assert.Equal(2, json.RootElement.EnumerateObject().Count());
            Assert.Equal(input, json.RootElement.GetProperty("query").GetString());
            Assert.Equal(maxResults, json.RootElement.GetProperty("max_results").GetInt32());
        }
    }

    [Theory]
    [InlineData("search", "{\"results\":[{\"title\":\"T\",\"url\":\"U\",\"content\":\"C\"}]}")]
    [InlineData("fetch", "{\"title\":\"T\",\"content\":\"C\",\"links\":[\"L\"]}")]
    public async Task OrdinarySuccesses_RetainUsableResponseFields(string operation, string body)
    {
        var client = new OllamaWebClient(Options(Handler.Json(body)));
        if (operation == "search")
        {
            var result = await client.SearchAsync("q", cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.IsSuccess);
            var row = Assert.Single(result.GetRawData()!.GetRawResults());
            Assert.Equal("T", row.GetRawTitle());
            Assert.Equal("U", row.GetRawUrl());
            Assert.Equal("C", row.GetRawContent());
        }
        else
        {
            var result = await client.FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
            Assert.True(result.IsSuccess);
            Assert.Equal("T", result.GetRawData()!.GetRawTitle());
            Assert.Equal("C", result.GetRawData()!.GetRawContent());
            Assert.Equal(new[] { "L" }, result.GetRawData()!.GetRawLinks());
        }
    }

    [Theory]
    [InlineData("search", "{\"results\":[]}", null)]
    [InlineData("fetch", "{}", null)]
    [InlineData("search", "not json", WebToolErrorKind.MalformedResponse)]
    [InlineData("fetch", "{\"title\":42}", WebToolErrorKind.MalformedResponse)]
    public async Task OrdinaryEmptyAndMalformedResponses_UseExpectedOutcomes(
        string operation, string body, WebToolErrorKind? errorKind)
    {
        var client = new OllamaWebClient(Options(Handler.Json(body)));
        if (operation == "search")
        {
            var result = await client.SearchAsync("q", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(errorKind is null, result.IsSuccess);
            Assert.Equal(errorKind, result.ErrorKind);
            Assert.Equal(errorKind is null ? string.Empty : WebToolErrorMessages.For(errorKind.Value), result.DisplayMessage);
            if (errorKind is null) Assert.Empty(result.GetRawData()!.GetRawResults());
        }
        else
        {
            var result = await client.FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
            Assert.Equal(errorKind is null, result.IsSuccess);
            Assert.Equal(errorKind, result.ErrorKind);
            Assert.Equal(errorKind is null ? string.Empty : WebToolErrorMessages.For(errorKind.Value), result.DisplayMessage);
            if (errorKind is null) Assert.Empty(result.GetRawData()!.GetRawLinks());
        }
    }

    [Theory]
    [InlineData("http-failure", WebToolErrorKind.HttpFailure)]
    [InlineData("missing-credential", WebToolErrorKind.CredentialUnavailable)]
    public async Task OrdinaryFailures_AreTypedAndSafe(string scenario, WebToolErrorKind expected)
    {
        var handler = scenario == "http-failure"
            ? Handler.Json("{}", HttpStatusCode.BadGateway)
            : Handler.Json("{}");
        var options = Options(handler, credential: scenario == "http-failure" ? Credential : null);
        var result = await new OllamaWebClient(options)
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);

        AssertFailure(result, expected);
        Assert.DoesNotContain(Secret, result.DisplayMessage, StringComparison.Ordinal);
        Assert.Equal(scenario == "http-failure" ? 1 : 0, handler.SendCount);
    }

    [Theory]
    [InlineData("search-transform", "Title: XT\nURL: XU\nContent: XC")]
    [InlineData("fetch-transform", "Title: T\nContent: C\nLinks:\nL")]
    [InlineData("redaction", "Title: \nURL: \nContent: ")]
    public async Task RegisteredRendering_TransformsBeforeRedaction(string scenario, string expected)
    {
        var body = scenario switch
        {
            "search-transform" => "{\"results\":[{\"title\":\"T\",\"url\":\"U\",\"content\":\"C\"}]}",
            "fetch-transform" => "{\"title\":\"t\",\"content\":\"c\",\"links\":[\"l\"]}",
            _ => "{\"results\":[{\"title\":\"T\",\"url\":\"U\",\"content\":\"C\"}]}",
        };
        var handler = Handler.Json(body);
        var tools = Tools(handler, transform: (value, _) => scenario switch
        {
            "search-transform" => Task.FromResult<string?>("X" + value),
            "fetch-transform" => Task.FromResult<string?>(value.ToUpperInvariant()),
            _ => Task.FromResult<string?>(string.Empty),
        });
        var isSearch = scenario is "search-transform" or "redaction";
        var invocation = isSearch
            ? await Invoke(tools, "web_search", new() { ["query"] = "q" })
            : await Invoke(tools, "web_fetch", new() { ["url"] = "https://page.example.test" });

        Assert.Equal(expected, invocation);
        Assert.Equal(1, handler.SendCount);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(99, 10)]
    public async Task SearchResultCount_UsesRepresentativeRules(int requested, int expected)
    {
        var handler = Handler.Json("{\"results\":[]}");
        var tools = Tools(handler);
        Assert.Equal("No results found.",
            await tools.SearchAsync("q", requested, TestContext.Current.CancellationToken));
        using var json = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal(expected, json.RootElement.GetProperty("max_results").GetInt32());
    }

    [Fact]
    public async Task SearchSnippet_UsesRepresentativeTransformBeforeRuneClip()
    {
        var raw = new string('B', 501);
        var body = "{\"results\":[{\"title\":\"T\",\"url\":\"U\",\"content\":\"" + raw + "\"}]}";
        var tools = Tools(Handler.Json(body));
        var output = await tools.SearchAsync("q", cancellationToken: TestContext.Current.CancellationToken);
        var snippet = Assert.Single(output.Split('\n'), line => line.StartsWith("Content: ", StringComparison.Ordinal))["Content: ".Length..];
        Assert.Equal(new string('B', 500), snippet);
    }

    [Theory]
    [InlineData(null, 100)]
    [InlineData(4, 4)]
    [InlineData(999, 5)]
    public async Task FetchMaxLines_UsesRepresentativeLimits(int? requested, int expectedLines)
    {
        var content = string.Join("\\n", Enumerable.Range(0, 120));
        var tools = Tools(Handler.Json("{\"title\":\"T\",\"content\":\"" + content + "\"}"), maxFetchLines: 5);
        var output = await tools.FetchAsync("https://page.example.test", requested, TestContext.Current.CancellationToken);
        Assert.Equal(expectedLines, output.Split('\n').Length);
        Assert.EndsWith("\nTRUNCATED", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FetchByteTruncation_UsesRepresentativeRegisteredRendering()
    {
        var tools = Tools(
            Handler.Json("{\"title\":\"T\",\"content\":\"C\",\"links\":[\"" + new string('L', 100) + "\",\"L\"]}"),
            displayBytes: 64,
            maxFetchLines: 10);
        var tool = Assert.IsAssignableFrom<AIFunction>(tools.Tools.Single(t => t.Name == "web_fetch"));
        var result = await tool.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["url"] = "https://page.example.test",
            ["max_lines"] = 10,
        }), TestContext.Current.CancellationToken);
        Assert.Equal("Title: T\nContent: C\nLinks:\n\nTRUNCATED",
            Assert.IsType<JsonElement>(result).GetString());
    }

    [Fact]
    public async Task CallerCancellation_PropagatesBeforeCredentialOrTransport()
    {
        var handler = Handler.Json("{}");
        var accessorCalls = 0;
        var options = Options(handler, accessor: () =>
        {
            accessorCalls++;
            return Credential;
        });
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new OllamaWebClient(options).FetchAsync("https://page.example.test", caller.Token));
        Assert.Equal(0, accessorCalls);
        Assert.Equal(0, handler.SendCount);
    }

    [Fact]
    public async Task OneOrdinaryLibraryDeadline_UsesHostClock()
    {
        var clock = new OrdinaryTimeProvider();
        var result = await new OllamaWebClient(Options(
                Handler.Json("{}"),
                timeProvider: clock,
                deadline: TimeSpan.FromSeconds(42)))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess);
        var timer = Assert.Single(clock.Timers);
        Assert.Equal(TimeSpan.FromSeconds(42), timer.DueTime);
        Assert.True(timer.Disposed);
    }

    [Fact]
    public void RegisteredTools_HaveExpectedNamesAndSchemas()
    {
        var tools = Tools(Handler.Json("{}")).Tools.Cast<AIFunction>().ToArray();
        Assert.Equal(new[] { "web_search", "web_fetch" }, tools.Select(tool => tool.Name));
        Assert.All(tools, tool => Assert.Equal(JsonValueKind.Object, tool.JsonSchema.ValueKind));

        var search = tools[0].JsonSchema.GetProperty("properties");
        Assert.Equal(new[] { "query", "max_results" }, search.EnumerateObject().Select(property => property.Name));
        Assert.Equal(5, search.GetProperty("max_results").GetProperty("default").GetInt32());
        Assert.Equal("query", Assert.Single(tools[0].JsonSchema.GetProperty("required").EnumerateArray()).GetString());

        var fetch = tools[1].JsonSchema.GetProperty("properties");
        Assert.Equal(new[] { "url", "max_lines" }, fetch.EnumerateObject().Select(property => property.Name));
        Assert.Equal(JsonValueKind.Null, fetch.GetProperty("max_lines").GetProperty("default").ValueKind);
        Assert.Equal("url", Assert.Single(tools[1].JsonSchema.GetProperty("required").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task RegisteredTool_UnexpectedException_UsesSafeOutput()
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException(Secret));
        var tools = Tools(handler);
        var output = await Invoke(tools, "web_search", new() { ["query"] = "q" });
        Assert.Equal("Unexpected tool failure.", output);
        Assert.DoesNotContain(Secret, output, StringComparison.Ordinal);
    }

    private static void AssertFailure<T>(WebToolResult<T> result, WebToolErrorKind kind)
        where T : class
    {
        Assert.False(result.IsSuccess);
        Assert.Null(result.GetRawData());
        Assert.Equal(kind, result.ErrorKind);
        Assert.Equal(WebToolErrorMessages.For(kind), result.DisplayMessage);
        Assert.DoesNotContain(Secret, result.DisplayMessage, StringComparison.Ordinal);
    }

    private static OllamaWebClientOptions Options(
        HttpMessageHandler handler,
        string? credential = Credential,
        Func<string?>? accessor = null,
        string baseUri = Endpoint,
        TimeProvider? timeProvider = null,
        TimeSpan? deadline = null)
    {
        var httpClient = new HttpClient(handler);
        httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer INHERITED_SENTINEL");
        return new OllamaWebClientOptions
        {
            BaseUri = new Uri(baseUri),
            HttpClient = httpClient,
            CredentialAccessor = accessor ?? (() => credential),
            TimeProvider = timeProvider,
            Deadline = deadline ?? OllamaWebClientOptions.DefaultDeadline,
        };
    }

    private static OllamaWebTools Tools(
        HttpMessageHandler handler,
        Func<string, CancellationToken, Task<string?>>? transform = null,
        int displayBytes = OllamaWebTools.DefaultDisplayBytes,
        int maxFetchLines = OllamaWebTools.MaximumMaxLines,
        Func<string?>? accessor = null)
    {
        return new OllamaWebTools(new OllamaWebClient(Options(handler, accessor: accessor)), new OllamaWebToolsOptions
        {
            OutputTransform = transform ?? ((value, _) => Task.FromResult<string?>(value)),
            DisplayBytes = displayBytes,
            MaxFetchLines = maxFetchLines,
        });
    }

    private static async Task<string> Invoke(
        OllamaWebTools tools, string name, Dictionary<string, object?> arguments)
    {
        var tool = Assert.IsAssignableFrom<AIFunction>(tools.Tools.Single(candidate => candidate.Name == name));
        var result = await tool.InvokeAsync(
            new AIFunctionArguments(arguments), TestContext.Current.CancellationToken);
        return result switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString()!,
            _ => throw new Xunit.Sdk.XunitException($"Unexpected invocation result type: {result?.GetType()}"),
        };
    }

    private sealed record WebRequest(
        HttpMethod Method,
        string AbsolutePath,
        string? Authorization,
        string ContentType,
        string Body);

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        private readonly List<WebRequest> _requests = [];
        private int _sendCount;

        internal static Handler Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new((_, _) => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            }));

        internal IReadOnlyList<WebRequest> Requests => _requests.ToArray();
        internal int SendCount => Volatile.Read(ref _sendCount);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendCount);
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            _requests.Add(new WebRequest(
                request.Method,
                request.RequestUri?.AbsolutePath ?? string.Empty,
                request.Headers.Authorization?.ToString(),
                request.Content?.Headers.ContentType?.ToString() ?? string.Empty,
                body));
            return await respond(request, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class OrdinaryTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;

        internal List<OrdinaryTimer> Timers { get; } = [];

        public override long GetTimestamp() => (DateTimeOffset.UtcNow - _start).Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _start + TimeSpan.FromTicks(GetTimestamp());

        public override ITimer CreateTimer(
            TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new OrdinaryTimer(dueTime);
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class OrdinaryTimer(TimeSpan dueTime) : ITimer
    {
        internal TimeSpan DueTime { get; } = dueTime;
        internal bool Disposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
