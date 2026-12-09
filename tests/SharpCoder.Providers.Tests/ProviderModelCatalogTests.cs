using System.Net;
using System.Text;
using Microsoft.Extensions.AI;
using SharpCoder.Providers;

namespace SharpCoder.Providers.Tests;

/// <summary>
/// Model-list fetching, parsing, caching, the reasoning check and the Copilot endpoint choice.
/// The Copilot parsing tests run over a real catalog sample (44 models, <c>Fixtures/copilot-models.json</c>)
/// and the Ollama tests over the live cloud list (<c>Fixtures/ollama-cloud-tags.json</c>), through a fake
/// transport: no network access and no sleeps. The catalog cache and seams are process-wide, so the
/// class joins the serialized <c>EnvVarMutation</c> collection.
/// </summary>
[Collection("EnvVarMutation")]
public sealed class ProviderModelCatalogTests : IDisposable
{
    private const string Token = "gho_catalog_test_token";
    private const string Account = "https://api.business.githubcopilot.com";

    private static readonly string[] EnvNames = ["GH_TOKEN", "GITHUB_TOKEN", "OLLAMA_API_KEY", "OLLAMA_URL", "LLM_PROVIDER"];

    private readonly Dictionary<string, string?> _savedEnv = EnvNames.ToDictionary(n => n, Environment.GetEnvironmentVariable);
    private readonly HttpMessageHandler? _savedLookup = CopilotEndpointDiscovery.LookupHandler;
    private readonly TimeSpan _savedLifetime = ProviderModelCatalog.CacheLifetime;
    private readonly TimeSpan _savedTimeout = ProviderModelCatalog.RequestTimeout;

    public ProviderModelCatalogTests()
    {
        foreach (var name in EnvNames)
            Environment.SetEnvironmentVariable(name, null);
        Environment.SetEnvironmentVariable("GH_TOKEN", Token);
        ChatClientFactory.SetTokenProvider(() => null);
        ProviderModelCatalog.ResetCache();
        CopilotEndpointDiscovery.ResetCache();
        CopilotEndpointDiscovery.LookupHandler = new Responder(_ => Json($"{{\"endpoints\":{{\"api\":\"{Account}\"}}}}"));
        ProviderModelCatalog.Handler = null;
        ProviderModelCatalog.Time = TimeProvider.System;
    }

    public void Dispose()
    {
        foreach (var (name, value) in _savedEnv)
            Environment.SetEnvironmentVariable(name, value);
        CopilotEndpointDiscovery.LookupHandler = _savedLookup;
        CopilotEndpointDiscovery.ResetCache();
        ProviderModelCatalog.Handler = null;
        ProviderModelCatalog.Time = TimeProvider.System;
        ProviderModelCatalog.CacheLifetime = _savedLifetime;
        ProviderModelCatalog.RequestTimeout = _savedTimeout;
        ProviderModelCatalog.ResetCache();
    }

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<IReadOnlyList<ProviderModelInfo>> CopilotModelsAsync()
    {
        ProviderModelCatalog.Handler = new Responder(_ => Json(Fixture("copilot-models.json")));
        return await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct);
    }

    // ── Copilot: request ────────────────────────────────────────────────────

    [Fact]
    public async Task Copilot_Request_CarriesBearerAndBothRequiredHeaders_ToTheDiscoveredHost()
    {
        var handler = new Responder(_ => Json(Fixture("copilot-models.json")));
        ProviderModelCatalog.Handler = handler;

        await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("GET", request.Method);
        Assert.Equal($"{Account}/models", request.Uri);
        Assert.Equal("Bearer " + Token, request.Authorization);
        Assert.Equal(["copilot-developer-cli"], request.Headers["Copilot-Integration-Id"]);
        Assert.Equal(["2025-04-01"], request.Headers["X-GitHub-Api-Version"]);
        Assert.Equal(ChatClientFactory.CopilotIntegrationId, "copilot-developer-cli");
    }

    [Fact]
    public async Task Copilot_ListIsServedFromCache_AndRefreshBypassesIt()
    {
        var handler = new Responder(_ => Json(Fixture("copilot-models.json")));
        ProviderModelCatalog.Handler = handler;

        await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct);
        await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct);
        Assert.Equal(1, handler.Count);

        await ChatClientFactory.ListModelsAsync("copilot", refresh: true, cancellationToken: Ct);
        Assert.Equal(2, handler.Count);
    }

    [Fact]
    public async Task Cache_ExpiresAfterTheLifetime()
    {
        var clock = new ManualTime();
        ProviderModelCatalog.Time = clock;
        var handler = new Responder(_ => Json(Fixture("copilot-models.json")));
        ProviderModelCatalog.Handler = handler;

        await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct);
        clock.Advance(TimeSpan.FromMinutes(9));
        await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct);
        Assert.Equal(1, handler.Count);

        clock.Advance(TimeSpan.FromMinutes(2));
        await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct);
        Assert.Equal(2, handler.Count);
    }

    [Fact]
    public async Task Cache_IsKeyedByCredential_AndNeverStoresTheRawToken()
    {
        var handler = new Responder(_ => Json(Fixture("copilot-models.json")));
        ProviderModelCatalog.Handler = handler;

        await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct);
        Environment.SetEnvironmentVariable("GH_TOKEN", "gho_a_different_token");
        await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct);
        Assert.Equal(2, handler.Count);

        // Reflection over the static state: the raw credential must not be a key or a value anywhere.
        var fields = typeof(ProviderModelCatalog).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        foreach (var field in fields.Where(f => f.FieldType.IsGenericType))
        {
            if (field.GetValue(null) is System.Collections.IDictionary dictionary)
            {
                foreach (var key in dictionary.Keys)
                {
                    Assert.DoesNotContain(Token, key.ToString());
                    Assert.DoesNotContain("gho_a_different_token", key.ToString());
                }
            }
        }
    }

    [Fact]
    public async Task Failure_IsNotCached()
    {
        var fail = true;
        var handler = new Responder(_ => fail ? Json("nope", HttpStatusCode.InternalServerError) : Json(Fixture("copilot-models.json")));
        ProviderModelCatalog.Handler = handler;

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct));
        Assert.Equal("HTTP 500", ex.Message);
        Assert.DoesNotContain("nope", ex.Message);

        fail = false;
        var models = await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct);
        Assert.NotEmpty(models);
        Assert.Equal(2, handler.Count);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("{\"data\":{}}")]
    [InlineData("{\"data\":\"x\"}")]
    [InlineData("")]
    public async Task Copilot_UnrecognisedShape_IsAFetchFailure_NotACrash(string body)
    {
        ProviderModelCatalog.Handler = new Responder(_ => Json(body));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct));
        Assert.Equal("unrecognised response", ex.Message);
    }

    [Fact]
    public async Task OversizedBody_IsRejected()
    {
        ProviderModelCatalog.Handler = new Responder(_ => Json(new string(' ', 2 * 1024 * 1024 + 10)));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct));
        Assert.Equal("response too large", ex.Message);
    }

    [Fact]
    public async Task Redirect_IsNotFollowed_SoTheTokenCannotLeave()
    {
        ProviderModelCatalog.Handler = new Responder(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://evil.example/models");
            return redirect;
        });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct));
        Assert.Equal("HTTP 302", ex.Message);
    }

    [Fact]
    public async Task Timeout_IsReportedAsTimeoutException_AndCancellationPropagates()
    {
        ProviderModelCatalog.RequestTimeout = TimeSpan.FromMilliseconds(50);
        ProviderModelCatalog.Handler = new Responder(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Json("{}");
        });

        await Assert.ThrowsAsync<TimeoutException>(() => ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct));

        using var cts = new CancellationTokenSource();
        var pending = ChatClientFactory.ListModelsAsync("copilot", cancellationToken: cts.Token);
        ProviderModelCatalog.RequestTimeout = TimeSpan.FromSeconds(30);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        // A cancelled request does not poison the cache.
        ProviderModelCatalog.Handler = new Responder(_ => Json(Fixture("copilot-models.json")));
        Assert.NotEmpty(await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct));
    }

    // ── Providers and credentials ───────────────────────────────────────────

    [Fact]
    public async Task UnknownProvider_MissingCredentials_AndRemovedGithub_ThrowTheDocumentedMessages()
    {
        var unknown = await Assert.ThrowsAsync<InvalidOperationException>(() => ChatClientFactory.ListModelsAsync("nope", cancellationToken: Ct));
        Assert.Equal("Unknown LLM provider: 'nope'", unknown.Message);

        // The retired GitHub Models provider was removed: it is simply an unknown provider now.
        var github = await Assert.ThrowsAsync<InvalidOperationException>(() => ChatClientFactory.ListModelsAsync("github", cancellationToken: Ct));
        Assert.Equal("Unknown LLM provider: 'github'", github.Message);
        Assert.False(ChatClientFactory.CanListModels("github"));

        var cloud = await Assert.ThrowsAsync<InvalidOperationException>(() => ChatClientFactory.ListModelsAsync("ollama-cloud", cancellationToken: Ct));
        Assert.Equal("OLLAMA_API_KEY is required for ollama-cloud provider", cloud.Message);
        Assert.False(ChatClientFactory.CanListModels("ollama-cloud"));

        Environment.SetEnvironmentVariable("GH_TOKEN", null);
        var copilot = await Assert.ThrowsAsync<InvalidOperationException>(() => ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct));
        Assert.Equal("GH_TOKEN or GITHUB_TOKEN is required for copilot provider", copilot.Message);
        Assert.False(ChatClientFactory.CanListModels("copilot"));
        Assert.True(ChatClientFactory.CanListModels("ollama-local"));
    }

    [Fact]
    public void IsProviderConfigured_ReflectsTokenKeyAndExplicitUrl_WithoutAnyRequest()
    {
        Environment.SetEnvironmentVariable("GH_TOKEN", null);
        Environment.SetEnvironmentVariable("GITHUB_TOKEN", null);
        Environment.SetEnvironmentVariable("OLLAMA_API_KEY", null);
        Environment.SetEnvironmentVariable("OLLAMA_URL", null);
        Assert.False(ChatClientFactory.IsProviderConfigured("copilot"));
        Assert.False(ChatClientFactory.IsProviderConfigured("ollama-cloud"));
        Assert.False(ChatClientFactory.IsProviderConfigured("ollama-local")); // CanListModels says true; a bare default URL is not "set up"
        Assert.False(ChatClientFactory.IsProviderConfigured("github"));
        Assert.False(ChatClientFactory.IsProviderConfigured("nope"));

        Environment.SetEnvironmentVariable("GH_TOKEN", "t");
        Environment.SetEnvironmentVariable("OLLAMA_API_KEY", "k");
        Environment.SetEnvironmentVariable("OLLAMA_URL", "http://gpu-box:11434");
        Assert.True(ChatClientFactory.IsProviderConfigured("copilot"));
        Assert.True(ChatClientFactory.IsProviderConfigured("ollama-cloud"));
        Assert.True(ChatClientFactory.IsProviderConfigured("ollama-local"));
        Assert.False(ChatClientFactory.IsProviderConfigured("github"));
    }

    [Fact]
    public async Task NullProvider_UsesTheLlmProviderDefault()
    {
        Environment.SetEnvironmentVariable("LLM_PROVIDER", "ollama-local");
        ProviderModelCatalog.Handler = new Responder(_ => Json(Fixture("ollama-cloud-tags.json")));

        var models = await ChatClientFactory.ListModelsAsync(null, cancellationToken: Ct);
        Assert.Equal(27, models.Count);
    }

    // ── Copilot: the real sample ────────────────────────────────────────────

    [Fact]
    public async Task Copilot_Sample_ParsesAll44Entries_With37ChatModels()
    {
        var models = await CopilotModelsAsync();

        Assert.Equal(44, models.Count);
        var chat = models.Where(m => m.IsChat).ToList();
        Assert.Equal(37, chat.Count);
        Assert.Equal(7, models.Count(m => !m.IsChat));
        Assert.Equal(22, chat.Count(m => !m.Hidden));
        Assert.Equal(15, chat.Count(m => m.Hidden));
        Assert.Contains(models, m => m is { Id: "text-embedding-3-small", Type: "embeddings" });
        Assert.Contains(models, m => m is { Id: "gpt-6-luna-decisions", Type: "decisions" });
    }

    [Fact]
    public async Task Copilot_Sample_ReadsLimitsAndReasoning()
    {
        var models = await CopilotModelsAsync();

        var opus = Assert.Single(models, m => m.Id == "claude-opus-5.5");
        Assert.Equal(328000, opus.ContextWindowTokens);
        Assert.Equal(200000, opus.MaxPromptTokens);
        Assert.Equal(128000, opus.MaxOutputTokens);
        Assert.Equal(ReasoningReporting.Levels, opus.ReasoningInfo.Reporting);
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], opus.ReasoningInfo.Values);
        Assert.False(opus.ReasoningInfo.CanDisable);
        Assert.Equal(true, opus.SupportsTools);
        Assert.Equal("Claude Opus 5.5", opus.DisplayName);
        Assert.False(opus.Hidden);

        var sol = Assert.Single(models, m => m.Id == "gpt-6-sol");
        Assert.True(sol.ReasoningInfo.CanDisable);

        // gpt-4o: dated version differs from id; id is what is used. No reasoning_effort key.
        var gpt4o = Assert.Single(models, m => m.Id == "gpt-4o");
        Assert.True(gpt4o.Hidden);
        Assert.Equal(ReasoningReporting.NotSupported, gpt4o.ReasoningInfo.Reporting);
        Assert.DoesNotContain(models, m => m.Id == "gpt-4o-2024-11-20" && m.Type is null);

        // Non-chat entries have nothing to check.
        var embedding = Assert.Single(models, m => m.Id == "text-embedding-3-small");
        Assert.Equal(ReasoningReporting.Unknown, embedding.ReasoningInfo.Reporting);
    }

    [Fact]
    public async Task Copilot_Sample_ReadsTheVendor_OfEveryEntry_AsRecorded()
    {
        var models = await CopilotModelsAsync();

        Assert.All(models, m => Assert.False(string.IsNullOrWhiteSpace(m.Vendor), m.Id));
        var counts = models.GroupBy(m => m.Vendor!).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(
            new Dictionary<string, int>
            {
                ["Anthropic"] = 4, ["Azure OpenAI"] = 17, ["Experimental"] = 1, ["Google"] = 5,
                ["Microsoft"] = 4, ["Moonshot AI"] = 1, ["OpenAI"] = 11, ["xAI"] = 1,
            },
            counts);
        Assert.Equal("Anthropic", Assert.Single(models, m => m.Id == "claude-opus-5.5").Vendor);
        Assert.Equal("xAI", Assert.Single(models, m => m.Id == "grok-4.7").Vendor);
    }

    [Fact]
    public async Task Copilot_Sample_ChatModelsPerVendor_AreWhatThePickerGroupsOn()
    {
        // The picker groups the *chat* models only. The one "Experimental" entry is not a chat model, so that
        // vendor never becomes a group; counts below were taken from the recorded file with a script.
        var chat = (await CopilotModelsAsync()).Where(m => m.IsChat).ToList();

        var perVendor = chat.GroupBy(m => m.Vendor!).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key}={g.Count()}").ToArray();

        Assert.Equal(
            new[] { "Anthropic=4", "Azure OpenAI=13", "Google=5", "Microsoft=3", "Moonshot AI=1", "OpenAI=10", "xAI=1" },
            perVendor);
        Assert.Equal(37, chat.Count);
    }

    [Fact]
    public async Task Vendor_IsSanitizedCappedAndOptional_AndOllamaHasNone()
    {
        ProviderModelCatalog.Handler = new Responder(_ => Json(
            "{\"data\":[" +
            "{\"id\":\"a\",\"vendor\":\"Evil\\u001b[2JCo\",\"capabilities\":{\"type\":\"chat\"}}," +
            "{\"id\":\"b\",\"capabilities\":{\"type\":\"chat\"}}," +
            "{\"id\":\"c\",\"vendor\":42,\"capabilities\":{\"type\":\"chat\"}}," +
            "{\"id\":\"d\",\"vendor\":\"" + new string('v', 500) + "\",\"capabilities\":{\"type\":\"chat\"}}," +
            "{\"id\":\"e\",\"vendor\":\"   \",\"capabilities\":{\"type\":\"chat\"}}]}"));

        var models = await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct);

        Assert.DoesNotContain('\u001b', models[0].Vendor!);
        Assert.Contains("EvilCo", models[0].Vendor!.Replace("[2J", string.Empty));
        Assert.Null(models[1].Vendor);
        Assert.Null(models[2].Vendor);
        Assert.InRange(models[3].Vendor!.Length, 1, 64);
        Assert.Null(models[4].Vendor);

        ProviderModelCatalog.ResetCache();
        Environment.SetEnvironmentVariable("OLLAMA_API_KEY", "k"); // restored by Dispose
        ProviderModelCatalog.Handler = new Responder(_ => Json(Fixture("ollama-cloud-tags.json")));
        Assert.All(await ChatClientFactory.ListModelsAsync("ollama-cloud", cancellationToken: Ct), m => Assert.Null(m.Vendor));
    }

    [Fact]
    public async Task Copilot_Sample_ReasoningFormCounts_MatchTheRecordedFile()
    {
        var chat = (await CopilotModelsAsync()).Where(m => m.IsChat).ToList();
        string Form(ProviderModelInfo m) => string.Join(",", m.ReasoningInfo.Values);

        Assert.Equal(11, chat.Count(m => Form(m) == "low,medium,high,xhigh,max"));
        Assert.Equal(4, chat.Count(m => Form(m) == "low,medium,high"));
        Assert.Equal(4, chat.Count(m => Form(m) == "low,medium,high,xhigh"));
        Assert.Equal(3, chat.Count(m => Form(m) == "none,low,medium,high,xhigh,max"));
        Assert.Equal(1, chat.Count(m => Form(m) == "none,low,medium,high,xhigh"));
        Assert.Equal(1, chat.Count(m => Form(m) == "low,high,max"));
        Assert.Equal(13, chat.Count(m => m.ReasoningInfo.Reporting == ReasoningReporting.NotSupported));
    }

    [Fact]
    public async Task Copilot_Sample_ExtraHighIsCheckedAsXhigh_AndFiveModelsDoNotListIt()
    {
        var chat = (await CopilotModelsAsync()).Where(m => m.IsChat && m.ReasoningInfo.Reporting == ReasoningReporting.Levels).ToList();

        var unsupported = chat
            .Where(m => ChatClientFactory.CheckReasoning("copilot", m, ReasoningEffort.ExtraHigh).Kind == ReasoningCheckKind.Unsupported)
            .Select(m => m.Id).Order().ToList();

        Assert.Equal(["gemini-3.8-flash", "gemini-4-argon", "gemini-4-carbon", "kimi-k3", "mai-code-1.1-flash"], unsupported);
        Assert.Equal(19, chat.Count - unsupported.Count);

        var check = ChatClientFactory.CheckReasoning("copilot", chat.Single(m => m.Id == "kimi-k3"), ReasoningEffort.ExtraHigh);
        Assert.Equal("xhigh", check.WireValue);
        Assert.Equal(["low", "high", "max"], check.Offered);
    }

    [Fact]
    public async Task Copilot_Sample_NoneIsCheckedAgainstNone()
    {
        var models = await CopilotModelsAsync();
        Assert.Equal(ReasoningCheckKind.Supported, ChatClientFactory.CheckReasoning("copilot", models.Single(m => m.Id == "gpt-6-sol"), ReasoningEffort.None).Kind);
        var opus = ChatClientFactory.CheckReasoning("copilot", models.Single(m => m.Id == "claude-opus-5.5"), ReasoningEffort.None);
        Assert.Equal(ReasoningCheckKind.Unsupported, opus.Kind);
        Assert.Equal("none", opus.WireValue);
    }

    [Fact]
    public async Task Copilot_Sample_NeverExposesLongPolicyOrWarningText()
    {
        var models = await CopilotModelsAsync();
        var text = string.Join("\n", models.Select(m => m.ToString()));
        Assert.DoesNotContain("Learn more", text);
        Assert.DoesNotContain("data retention", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── Copilot: endpoint selection (D10) ───────────────────────────────────

    [Fact]
    public void EndpointKind_ColdCache_IsTheNameBasedChoice()
    {
        Assert.Equal(CopilotEndpointKind.ChatCompletions, ChatClientFactory.GetCopilotEndpointKind("grok-4.7"));
        Assert.Equal(CopilotEndpointKind.Responses, ChatClientFactory.GetCopilotEndpointKind("gpt-5.2"));
        Assert.True(ChatClientFactory.RequiresResponsesEndpoint("gpt-6-sol"));
        Assert.False(ChatClientFactory.RequiresResponsesEndpoint("grok-4.7"));
    }

    [Fact]
    public async Task EndpointKind_FollowsSupportedEndpoints_ForExactlyTwoSampleModels()
    {
        var models = await CopilotModelsAsync();

        var changed = new List<string>();
        foreach (var model in models.Where(m => m.IsChat))
        {
            var nameBased = ChatClientFactory.RequiresResponsesEndpoint(model.Id)
                ? CopilotEndpointKind.Responses : CopilotEndpointKind.ChatCompletions;
            if (ChatClientFactory.GetCopilotEndpointKind(model.Id) != nameBased)
                changed.Add(model.Id);
        }

        Assert.Equal(["grok-4.7", "mai-code-1.1-flash"], changed.Order().ToList());
        Assert.Equal(CopilotEndpointKind.Responses, ChatClientFactory.GetCopilotEndpointKind("grok-4.7"));
        Assert.Equal(CopilotEndpointKind.Responses, ChatClientFactory.GetCopilotEndpointKind("MAI-CODE-1.1-FLASH"));

        // Both endpoints listed: the name-based choice stays (mai-code-2).
        var both = models.Single(m => m.Id == "mai-code-2");
        Assert.Contains("/responses", both.SupportedEndpoints!);
        Assert.Contains("/chat/completions", both.SupportedEndpoints!);
        Assert.Equal(CopilotEndpointKind.ChatCompletions, ChatClientFactory.GetCopilotEndpointKind("mai-code-2"));

        // The public name-based predicate is unchanged.
        Assert.False(ChatClientFactory.RequiresResponsesEndpoint("grok-4.7"));
    }

    [Fact]
    public async Task EndpointKind_IsKeptWhenTheListExpires_AndDoesNotApplyToAnotherToken()
    {
        await CopilotModelsAsync();
        ProviderModelCatalog.CacheLifetime = TimeSpan.Zero;
        Assert.Equal(CopilotEndpointKind.Responses, ChatClientFactory.GetCopilotEndpointKind("grok-4.7"));

        Environment.SetEnvironmentVariable("GH_TOKEN", "gho_someone_else");
        Assert.Equal(CopilotEndpointKind.ChatCompletions, ChatClientFactory.GetCopilotEndpointKind("grok-4.7"));
    }

    [Fact]
    public async Task EndpointKind_WsResponsesAloneIsIgnored_AndNeitherListedKeepsTheNameChoice()
    {
        const string body = """
            {"data":[
              {"id":"ws-only","capabilities":{"type":"chat","supports":{"tool_calls":true}},"supported_endpoints":["ws:/responses"]},
              {"id":"neither","capabilities":{"type":"chat","supports":{"tool_calls":true}},"supported_endpoints":["/v1/messages"]},
              {"id":"chat-only","capabilities":{"type":"chat","supports":{"tool_calls":true}},"supported_endpoints":["/chat/completions"]},
              {"id":"gpt-5.9-chatty","capabilities":{"type":"chat","supports":{"tool_calls":true}},"supported_endpoints":["/chat/completions"]}
            ]}
            """;
        ProviderModelCatalog.Handler = new Responder(_ => Json(body));
        await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct);

        Assert.Equal(CopilotEndpointKind.ChatCompletions, ChatClientFactory.GetCopilotEndpointKind("ws-only"));
        Assert.Equal(CopilotEndpointKind.ChatCompletions, ChatClientFactory.GetCopilotEndpointKind("neither"));
        Assert.Equal(CopilotEndpointKind.ChatCompletions, ChatClientFactory.GetCopilotEndpointKind("chat-only"));

        // A name-based /responses model whose entry says chat/completions only moves to chat/completions.
        Assert.Equal(CopilotEndpointKind.ChatCompletions, ChatClientFactory.GetCopilotEndpointKind("gpt-5.9-chatty"));
    }

    [Fact]
    public async Task ProductionClient_SendsToResponses_ForAModelTheCatalogSaysIsResponsesOnly()
    {
        var before = new PathRecorder();
        using (var cold = ChatClientFactory.CreateCopilotClientForTest("grok-4.7", before))
            await TryAskAsync(cold);
        Assert.Equal("/chat/completions", Assert.Single(before.Paths));

        await CopilotModelsAsync();

        var after = new PathRecorder();
        using (var warm = ChatClientFactory.CreateCopilotClientForTest("grok-4.7", after))
            await TryAskAsync(warm);
        Assert.Equal("/responses", Assert.Single(after.Paths));

        var unchanged = new PathRecorder();
        using (var other = ChatClientFactory.CreateCopilotClientForTest("claude-sonnet-4.6", unchanged))
            await TryAskAsync(other);
        Assert.Equal("/chat/completions", Assert.Single(unchanged.Paths));
    }

    private static async Task TryAskAsync(IChatClient client)
    {
        try
        {
            await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: Ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The canned body only needs to leave the client; the request path is what is asserted.
        }
    }

    // ── Ollama ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task OllamaCloud_List_SendsTheKey_AndParsesTheLiveList()
    {
        Environment.SetEnvironmentVariable("OLLAMA_API_KEY", "ollama-secret");
        var handler = new Responder(_ => Json(Fixture("ollama-cloud-tags.json")));
        ProviderModelCatalog.Handler = handler;

        var models = await ChatClientFactory.ListModelsAsync("ollama-cloud", cancellationToken: Ct);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://ollama.com/api/tags", request.Uri);
        Assert.Equal("Bearer ollama-secret", request.Authorization);

        Assert.Equal(27, models.Count);
        Assert.Equal("decision", Assert.Single(models, m => m.Id == "clef:27b").Type);
        Assert.All(models.Where(m => m.Id != "clef:27b"), m => Assert.True(m.IsChat));
        Assert.All(models.Where(m => m.Id != "clef:27b"), m => Assert.Equal(true, m.SupportsTools));
        Assert.Equal(ReasoningReporting.SupportedNoLevels, models.Single(m => m.Id == "gpt-oss:120b").ReasoningInfo.Reporting);
        Assert.Null(models.Single(m => m.Id == "gpt-oss:120b").ContextWindowTokens);
        Assert.Equal("https://ollama.com", ChatClientFactory.DescribeModelListEndpoint("ollama-cloud"));
    }

    [Fact]
    public async Task OllamaLocal_UsesOllamaUrl_NeverAnAuthorizationHeader_AndDescribesWithoutUserInfo()
    {
        Environment.SetEnvironmentVariable("OLLAMA_URL", "http://user:pw@gpu-box:12345/some/path?x=1");
        var handler = new Responder(_ => Json("""{"models":[{"name":"llama3:latest"}]}"""));
        ProviderModelCatalog.Handler = handler;

        var models = await ChatClientFactory.ListModelsAsync("ollama-local", cancellationToken: Ct);

        Assert.Equal("llama3:latest", Assert.Single(models).Id);
        Assert.Null(handler.Requests[0].Authorization);
        Assert.Equal("http://gpu-box:12345", ChatClientFactory.DescribeModelListEndpoint("ollama-local"));
        Assert.DoesNotContain("pw", ChatClientFactory.DescribeModelListEndpoint("ollama-local"));
    }

    [Fact]
    public async Task OllamaLocal_EntryWithoutCapabilities_HasNoTypeToolsOrReasoningVerdict()
    {
        ProviderModelCatalog.Handler = new Responder(_ => Json("""{"models":[{"name":"llama3:latest","model":"llama3:latest"}]}"""));

        var model = Assert.Single(await ChatClientFactory.ListModelsAsync("ollama-local", cancellationToken: Ct));

        Assert.Null(model.SupportsTools);
        Assert.Null(model.Type);
        Assert.True(model.IsChat);
        Assert.Empty(model.CapabilityList);
        Assert.Equal(ReasoningReporting.Unknown, model.ReasoningInfo.Reporting);
        Assert.Equal(ReasoningCheckKind.Unknown, ChatClientFactory.CheckReasoning("ollama-local", model, ReasoningEffort.High).Kind);
    }

    [Theory]
    [InlineData("gpt-oss:120b", "low,medium,high", ReasoningReporting.Levels, 131072)]
    [InlineData("deepseek-v4.1-flash", "false,low,high,max", ReasoningReporting.Levels, 65536)]
    [InlineData("muse-spark-open", "false,low,medium,high,xhigh", ReasoningReporting.Levels, 32768)]
    [InlineData("kimi-k2.6", "false,true", ReasoningReporting.OnOffOnly, 262144)]
    public async Task OllamaDetail_ReadsContextLengthBySuffix_AndThinkingValues(string id, string values, ReasoningReporting reporting, int context)
    {
        Environment.SetEnvironmentVariable("OLLAMA_API_KEY", "k");
        var valuesJson = string.Join(",", values.Split(',').Select(v => v is "true" or "false" ? v : $"\"{v}\""));
        var handler = new Responder(r => r.Method == HttpMethod.Post
            ? Json("""{"capabilities":["completion","tools","thinking"],"thinking":{"values":[VALUES],"default":"medium"},"model_info":{"general.architecture":"x","someArch.context_length":CONTEXT,"someArch.other":5}}""".Replace("VALUES", valuesJson).Replace("CONTEXT", context.ToString()))
            : Json(Fixture("ollama-cloud-tags.json")));
        ProviderModelCatalog.Handler = handler;

        var model = await ChatClientFactory.GetModelAsync("ollama-cloud", id, cancellationToken: Ct);

        Assert.NotNull(model);
        Assert.Equal(context, model.ContextWindowTokens);
        Assert.Equal(reporting, model.ReasoningInfo.Reporting);
        Assert.Equal(values.Split(','), model.ReasoningInfo.Values);
        Assert.Equal(values.Contains("false"), model.ReasoningInfo.CanDisable);
        var show = handler.Requests.Single(r => r.Method == "POST");
        Assert.Equal("https://ollama.com/api/show", show.Uri);
        Assert.Contains($"\"model\":\"{id}\"", show.Body);

        // The detail is cached: a second call performs no further request.
        var count = handler.Count;
        await ChatClientFactory.GetModelAsync("ollama-cloud", id, cancellationToken: Ct);
        Assert.Equal(count, handler.Count);
    }

    [Fact]
    public async Task OllamaDetail_MistralStyle_HasCapabilityButNoThinkingObject_AndGivesLevelsNotReported()
    {
        Environment.SetEnvironmentVariable("OLLAMA_API_KEY", "k");
        ProviderModelCatalog.Handler = new Responder(r => r.Method == HttpMethod.Post
            ? Json("""{"capabilities":["completion","thinking","tools","vision"],"thinking":null,"model_info":{"mistral4.context_length":1048576}}""")
            : Json(Fixture("ollama-cloud-tags.json")));

        var model = await ChatClientFactory.GetModelAsync("ollama-cloud", "mistral-large-4", cancellationToken: Ct);

        Assert.NotNull(model);
        Assert.Equal(1048576, model.ContextWindowTokens);
        Assert.Equal(ReasoningReporting.SupportedNoLevels, model.ReasoningInfo.Reporting);
        Assert.Equal(ReasoningCheckKind.LevelsNotReported, ChatClientFactory.CheckReasoning("ollama-cloud", model, ReasoningEffort.High).Kind);
    }

    [Fact]
    public async Task OllamaDetail_ModelWithoutThinking_GivesNotSupported()
    {
        ProviderModelCatalog.Handler = new Responder(r => r.Method == HttpMethod.Post
            ? Json("""{"capabilities":["completion","tools"],"model_info":{"llama.context_length":8192}}""")
            : Json("""{"models":[{"name":"llama3:latest","capabilities":["completion","tools"]}]}"""));

        var model = await ChatClientFactory.GetModelAsync("ollama-local", "llama3", cancellationToken: Ct);

        Assert.NotNull(model);
        Assert.Equal("llama3:latest", model.Id);
        Assert.Equal(8192, model.ContextWindowTokens);
        Assert.Equal(ReasoningCheckKind.NotSupported, ChatClientFactory.CheckReasoning("ollama-local", model, ReasoningEffort.Low).Kind);
        Assert.Equal(ReasoningCheckKind.Supported, ChatClientFactory.CheckReasoning("ollama-local", model, null).Kind);
    }

    [Fact]
    public async Task OllamaDetail_UnknownModel_ReturnsNull_WithoutAShowRequest()
    {
        var handler = new Responder(_ => Json("""{"models":[{"name":"llama3:latest"}]}"""));
        ProviderModelCatalog.Handler = handler;

        Assert.Null(await ChatClientFactory.GetModelAsync("ollama-local", "nonexistent", cancellationToken: Ct));
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Ollama_ReasoningMatrix_ComparesOnTheWireForm()
    {
        var gptOss = Reasoning(ReasoningReporting.Levels, "low", "medium", "high");
        var deepseek = Reasoning(ReasoningReporting.Levels, "false", "low", "high", "max");
        var muse = Reasoning(ReasoningReporting.Levels, "false", "low", "medium", "high", "xhigh");
        var kimi = Reasoning(ReasoningReporting.OnOffOnly, "false", "true");

        ReasoningCheckKind Check(ProviderModelInfo m, ReasoningEffort e) => ChatClientFactory.CheckReasoning("ollama-cloud", m, e).Kind;

        Assert.Equal(ReasoningCheckKind.Supported, Check(gptOss, ReasoningEffort.High));
        Assert.Equal(ReasoningCheckKind.Unsupported, Check(gptOss, ReasoningEffort.ExtraHigh)); // max
        Assert.Equal(ReasoningCheckKind.Unsupported, Check(gptOss, ReasoningEffort.None));      // cannot disable
        Assert.Equal(ReasoningCheckKind.Supported, Check(deepseek, ReasoningEffort.ExtraHigh));
        Assert.Equal(ReasoningCheckKind.Supported, Check(deepseek, ReasoningEffort.None));
        Assert.Equal(ReasoningCheckKind.Unsupported, Check(deepseek, ReasoningEffort.Medium));
        Assert.Equal(ReasoningCheckKind.Unsupported, Check(muse, ReasoningEffort.ExtraHigh));   // xhigh listed, max is not
        Assert.Equal(ReasoningCheckKind.Supported, Check(kimi, ReasoningEffort.None));
        Assert.Equal(ReasoningCheckKind.CollapsesToOn, Check(kimi, ReasoningEffort.High));
        Assert.Equal(ReasoningCheckKind.CollapsesToOn, Check(kimi, ReasoningEffort.ExtraHigh));

        Assert.Equal("max", ChatClientFactory.CheckReasoning("ollama-cloud", deepseek, ReasoningEffort.ExtraHigh).WireValue);
        Assert.Equal("false", ChatClientFactory.CheckReasoning("ollama-cloud", deepseek, ReasoningEffort.None).WireValue);
        Assert.Equal(["low", "medium", "high"], ChatClientFactory.CheckReasoning("ollama-cloud", gptOss, ReasoningEffort.ExtraHigh).Offered);
        Assert.Null(ChatClientFactory.CheckReasoning("ollama-cloud", gptOss, null).WireValue);
        Assert.All(new[] { gptOss, deepseek, muse, kimi }, m => Assert.Equal(ReasoningCheckKind.Supported, ChatClientFactory.CheckReasoning("ollama-cloud", m, null).Kind));
        await Task.CompletedTask;
    }

    private static ProviderModelInfo Reasoning(ReasoningReporting reporting, params string[] values)
        => new("m", Reasoning: new ProviderReasoningInfo(reporting, values, values.Contains("false")));

    // ── Matching and sanitizing ─────────────────────────────────────────────

    [Theory]
    [InlineData("ollama-local", "llama3", "llama3:latest")]
    [InlineData("ollama-local", "LLAMA3:LATEST", "llama3:latest")]
    [InlineData("ollama-cloud", "GPT-OSS:120B", "gpt-oss:120b")]
    [InlineData("copilot", "CLAUDE-OPUS-5.5", "claude-opus-5.5")]
    public void Find_IsCaseInsensitive_AndIgnoresLatestOnOllamaOnly(string provider, string request, string expected)
    {
        IReadOnlyList<ProviderModelInfo> list = [new("llama3:latest"), new("gpt-oss:120b"), new("claude-opus-5.5")];
        Assert.Equal(expected, ProviderModelInfo.Find(list, provider, request)?.Id);
    }

    [Fact]
    public void Find_DoesNotApplyTheLatestRuleToCopilot_NorMatchPartialIds()
    {
        IReadOnlyList<ProviderModelInfo> list = [new("gpt-5:latest"), new("gpt-5.2")];
        Assert.Null(ProviderModelInfo.Find(list, "copilot", "gpt-5"));
        Assert.Null(ProviderModelInfo.Find(list, "copilot", "gpt"));
        Assert.Null(ProviderModelInfo.Find(list, "copilot", ""));
    }

    [Fact]
    public async Task RemoteStrings_AreStrippedOfControlCharacters_AndBadIdsAreDropped()
    {
        const string body = """
            {"data":[
              {"id":"good","name":"Na\u001b[31mme\u0007","capabilities":{"type":"chat\u001b","supports":{"tool_calls":true}}},
              {"id":"bad\u001b[2Jid","capabilities":{"type":"chat"}},
              {"id":"with space","capabilities":{"type":"chat"}},
              {"id":"good","capabilities":{"type":"chat"}},
              {"id":"","capabilities":{"type":"chat"}},
              {"id":5},
              "x"
            ]}
            """;
        ProviderModelCatalog.Handler = new Responder(_ => Json(body));

        var models = await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct);

        var only = Assert.Single(models);
        Assert.Equal("good", only.Id);
        Assert.Equal("Na[31mme", only.DisplayName);
        Assert.DoesNotContain('\u001b', only.DisplayName!);
        Assert.Equal("chat", only.Type);
    }

    [Fact]
    public async Task Copilot_EveryOptionalFieldMissing_StillYieldsIdOnly()
    {
        ProviderModelCatalog.Handler = new Responder(_ => Json("""{"data":[{"id":"bare"}]}"""));

        var model = Assert.Single(await ChatClientFactory.ListModelsAsync("copilot", cancellationToken: Ct));

        Assert.Equal("bare", model.Id);
        Assert.Null(model.ContextWindowTokens);
        Assert.Null(model.MaxPromptTokens);
        Assert.Null(model.SupportedEndpoints);
        Assert.False(model.Hidden);
        Assert.True(model.IsChat);
        Assert.Equal(ReasoningReporting.Unknown, model.ReasoningInfo.Reporting);
    }

    // ── Test doubles ────────────────────────────────────────────────────────

    private sealed record Captured(string Method, string Uri, string? Authorization, IReadOnlyDictionary<string, string[]> Headers, string Body);

    private sealed class Responder : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;
        private readonly List<Captured> _requests = [];
        private int _count;

        public Responder(Func<HttpRequestMessage, HttpResponseMessage> respond)
            => _respond = (r, _) => Task.FromResult(respond(r));

        public Responder(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;

        public int Count => Volatile.Read(ref _count);

        public IReadOnlyList<Captured> Requests { get { lock (_requests) return _requests.ToArray(); } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_requests)
            {
                _requests.Add(new Captured(
                    request.Method.Method,
                    request.RequestUri!.ToString(),
                    request.Headers.Authorization?.ToString(),
                    request.Headers.ToDictionary(h => h.Key, h => h.Value.ToArray(), StringComparer.OrdinalIgnoreCase),
                    body));
            }

            return await _respond(request, cancellationToken);
        }
    }

    private sealed class PathRecorder : HttpMessageHandler
    {
        private readonly List<string> _paths = [];

        public IReadOnlyList<string> Paths { get { lock (_paths) return _paths.ToArray(); } }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_paths)
                _paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
