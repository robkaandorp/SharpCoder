using Microsoft.Extensions.AI;
using SharpCoder.Providers;
using Spectre.Console.Testing;
using static SharpCoder.Cli.Tests.FakeModelCatalog;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// The startup catalog fetch and model check (<c>AgentFactory.CreateAsync</c>): call order against the
/// container sandbox and the client, the 5 s deadline, warnings that never stop startup, errors that do,
/// and the hint and exit code the CLI derives from them. Uses a fake catalog: no network.
/// </summary>
[Collection("StatusBarEnvMutation")]
public class AgentFactoryStartupModelTests : IDisposable
{
    private readonly TimeSpan _savedTimeout = AgentFactory.StartupFetchTimeout;
    private readonly string? _savedProvider = Environment.GetEnvironmentVariable("LLM_PROVIDER");
    private readonly string _workDir = Path.Combine(Path.GetTempPath(), "sharpcoder-startup-" + Guid.NewGuid().ToString("N"));

    public AgentFactoryStartupModelTests()
    {
        Directory.CreateDirectory(_workDir);
        Environment.SetEnvironmentVariable("LLM_PROVIDER", null);
    }

    public void Dispose()
    {
        AgentFactory.StartupFetchTimeout = _savedTimeout;
        Environment.SetEnvironmentVariable("LLM_PROVIDER", _savedProvider);
        try { Directory.Delete(_workDir, recursive: true); } catch (IOException) { }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig
    {
        public TestConsole Console { get; } = TestConsoleFactory.Create(width: 200);
        public StringWriter Diagnostics { get; } = new();
        public FakeModelCatalog Catalog { get; } = new();
        public List<string> Order { get; } = [];
        public List<string?> BuiltModels { get; } = [];
        public ConsoleUi Ui { get; }
        public string Output => Console.Output;
        public string Warnings => Diagnostics.ToString();

        public Rig()
        {
            Ui = new ConsoleUi { RenderConsole = Console, StatusErrorWriter = Diagnostics };
            Catalog.OnCall = call => Order.Add(call);
        }

        public AgentFactory Create(CliOptions options, IContainerProcessRunner? runner = null)
            => new(options, Ui, new EnvironmentDigest((_, _, _, _) => null),
                clientFactory: model =>
                {
                    Order.Add("client");
                    BuiltModels.Add(model);
                    return new StubClient();
                },
                containerProcessRunner: runner,
                modelCatalog: Catalog);
    }

    private CliOptions Options(string? model, params string[] extra)
    {
        var args = new List<string> { "run", "--workdir", _workDir };
        if (model is not null)
        {
            args.Add("--model");
            args.Add(model);
        }

        args.AddRange(extra);
        args.Add("task");
        return CliOptions.Parse(args.ToArray())!;
    }

    // ── fetch behaviour ─────────────────────────────────────────────────────

    [Fact]
    public async Task Copilot_PrintsTheNoticeBeforeTheFetch_AndTheFetchPrecedesTheClient()
    {
        var rig = new Rig();
        rig.Catalog.Lists["copilot"] = [Chat("claude-sonnet-4.6")];
        rig.Catalog.OnCall = call =>
        {
            // The info line is already on the console when the request starts.
            Assert.Contains("fetching Copilot model catalog (5 s timeout)…", rig.Output);
            rig.Order.Add(call);
        };

        await using var factory = rig.Create(Options("copilot/claude-sonnet-4.6"));
        await factory.CreateAsync();

        Assert.Equal(["list:copilot", "client"], rig.Order);
        Assert.Equal(string.Empty, rig.Warnings);
    }

    [Fact]
    public async Task OllamaLocal_NamesTheServer_OllamaCloudDoesNot()
    {
        var rig = new Rig();
        rig.Catalog.Lists["ollama-local"] = [Chat("llama3:latest")];
        rig.Catalog.Lists["ollama-cloud"] = [Chat("gpt-oss:120b")];

        await using (var local = rig.Create(Options("ollama-local/llama3")))
            await local.CreateAsync();
        Assert.Contains("fetching ollama-local model list from http://localhost:11434 (5 s timeout)…", rig.Output);

        await using (var cloud = rig.Create(Options("ollama-cloud/gpt-oss:120b")))
            await cloud.CreateAsync();
        Assert.Contains("fetching ollama-cloud model list (5 s timeout)…", rig.Output);
    }

    [Fact]
    public async Task MissingCredentials_NoRequestAndNoLine_TheClientReportsIt()
    {
        var rig = new Rig();
        rig.Catalog.Credentialed.Remove("copilot");

        await using var factory = rig.Create(Options("copilot/anything"));
        await factory.CreateAsync();

        Assert.Empty(rig.Catalog.Calls);
        Assert.DoesNotContain("fetching", rig.Output);
        Assert.Equal(["client"], rig.Order);
    }

    [Fact]
    public async Task Timeout_WarnsOnce_StartupContinues_AndTheClientIsBuilt()
    {
        AgentFactory.StartupFetchTimeout = TimeSpan.FromMilliseconds(100);
        var rig = new Rig();
        rig.Catalog.HangListIgnoringCancellation = true; // even a catalog that ignores cancellation ends at the deadline

        await using var factory = rig.Create(Options("copilot/grok-4.7"));
        await factory.CreateAsync();

        var warning = Assert.Single(rig.Warnings.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(
            "warning: could not fetch the Copilot model catalog (timed out after 0.1 s); using name-based endpoint selection; could not check that 'grok-4.7' is available.",
            warning.TrimEnd('\r'));
        Assert.Equal(["copilot/grok-4.7"], rig.BuiltModels);
    }

    [Theory]
    [InlineData(typeof(HttpRequestException), "HTTP 500", "HTTP 500")]
    [InlineData(typeof(HttpRequestException), "connection refused", "connection refused")]
    [InlineData(typeof(InvalidOperationException), "unrecognised response", "unrecognised response")]
    public async Task FetchFailure_WarnsWithAShortReason_AndStartupContinues(Type type, string message, string expected)
    {
        var rig = new Rig();
        rig.Catalog.ListFailures["ollama-local"] = (Exception)Activator.CreateInstance(type, message)!;

        await using var factory = rig.Create(Options("ollama-local/llama3"));
        await factory.CreateAsync();

        Assert.Contains($"warning: could not fetch the ollama-local model list ({expected}); could not check that 'llama3' is available.", rig.Warnings);
        Assert.Equal(["ollama-local/llama3"], rig.BuiltModels);
    }

    [Fact]
    public async Task FetchFailure_NeverLeaksCredentialsOrControlCharacters()
    {
        var rig = new Rig();
        rig.Catalog.ListFailures["copilot"] = new HttpRequestException("HTTP 401\u001b[31m");

        await using var factory = rig.Create(Options("copilot/x"));
        await factory.CreateAsync();

        Assert.DoesNotContain('\u001b', rig.Warnings);
    }

    [Fact]
    public async Task ListWithNoChatEntries_IsTreatedAsUnfetched()
    {
        var rig = new Rig();
        rig.Catalog.Lists["copilot"] = [OfType("text-embedding-3-small", "embeddings")];

        await using var factory = rig.Create(Options("copilot/whatever"));
        await factory.CreateAsync();

        Assert.Contains("no chat models were listed", rig.Warnings);
        Assert.Equal(["copilot/whatever"], rig.BuiltModels);
    }

    // ── the model check ─────────────────────────────────────────────────────

    [Fact]
    public async Task Found_IsSilent_ForCopilotHiddenModels_OllamaToollessModels_AndTheLatestTag()
    {
        var rig = new Rig();
        rig.Catalog.Lists["copilot"] = [Chat("gpt-5.4-nano", hidden: true)];
        rig.Catalog.Lists["ollama-local"] = [Chat("llama3:latest", tools: false)];

        await using (var copilot = rig.Create(Options("copilot/GPT-5.4-NANO")))
            await copilot.CreateAsync();
        await using (var local = rig.Create(Options("ollama-local/llama3")))
            await local.CreateAsync();

        Assert.Equal(string.Empty, rig.Warnings);
        Assert.Equal(["copilot/GPT-5.4-NANO", "ollama-local/llama3"], rig.BuiltModels);
    }

    [Fact]
    public async Task OllamaLocal_NotFound_ThrowsWithTheServerAndClosestNames_AndBuildsNoClient()
    {
        var rig = new Rig();
        rig.Catalog.LocalEndpoint = "http://gpu-box:12345";
        rig.Catalog.Lists["ollama-local"] = [Chat("llama3:latest"), Chat("llama3.1:8b"), Chat("qwen3:8b")];

        await using var factory = rig.Create(Options("ollama-local/llama4"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync());

        Assert.StartsWith("model 'llama4' is not available on ollama-local (http://gpu-box:12345). Closest: ", ex.Message);
        Assert.Contains("llama3", ex.Message);
        Assert.DoesNotContain("@", ex.Message);
        Assert.Empty(rig.BuiltModels);
    }

    [Fact]
    public async Task OllamaCloud_NotFound_NamesTheCloudHost_AndOmitsClosestWhenNoneIsClose()
    {
        var rig = new Rig();
        rig.Catalog.Lists["ollama-cloud"] = [Chat("gpt-oss:120b")];

        await using var factory = rig.Create(Options("ollama-cloud/zzzzzzzzzzzzzzzz"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync());

        Assert.Equal("model 'zzzzzzzzzzzzzzzz' is not available on ollama-cloud (https://ollama.com).", ex.Message);
    }

    [Fact]
    public async Task Copilot_NotFound_ThrowsWithoutAHost_AndHiddenIdsDoNotMakeAMissingOneValid()
    {
        var rig = new Rig();
        rig.Catalog.Lists["copilot"] = [Chat("claude-sonnet-4.6"), Chat("gpt-5.2")];

        await using var factory = rig.Create(Options("copilot/gpt-5.3"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync());

        Assert.Equal("model 'gpt-5.3' is not available on copilot. Closest: gpt-5.2.", ex.Message);
        Assert.Empty(rig.BuiltModels);
    }

    [Fact]
    public async Task NotAChatModel_ThrowsItsOwnMessage_ForOllamaDecisionAndCopilotEmbeddings()
    {
        var rig = new Rig();
        rig.Catalog.Lists["ollama-cloud"] = [Chat("gpt-oss:120b"), OfType("clef:27b", "decision")];
        rig.Catalog.Lists["copilot"] = [Chat("claude-sonnet-4.6"), OfType("text-embedding-3-small", "embeddings")];

        await using (var cloud = rig.Create(Options("ollama-cloud/clef:27b")))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => cloud.CreateAsync());
            Assert.Equal("model 'clef:27b' is a decision model, not a chat model.", ex.Message);
        }

        await using (var copilot = rig.Create(Options("copilot/text-embedding-3-small")))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => copilot.CreateAsync());
            Assert.Equal("model 'text-embedding-3-small' is not a chat model (type: embeddings).", ex.Message);
        }

        Assert.Empty(rig.BuiltModels);
    }

    [Fact]
    public async Task NoModelConfigured_ChecksTheEffectiveDefault_FromTheProviderEnvironment()
    {
        Environment.SetEnvironmentVariable("LLM_PROVIDER", "ollama-local");
        var rig = new Rig();
        rig.Catalog.Defaults["ollama-local"] = "llama3";
        rig.Catalog.Lists["ollama-local"] = [Chat("qwen3:8b")];

        await using var factory = rig.Create(Options(null));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync());

        Assert.StartsWith("model 'llama3' is not available on ollama-local (http://localhost:11434).", ex.Message);

        rig.Catalog.Lists["ollama-local"] = [Chat("llama3:latest")];
        await using var ok = rig.Create(Options(null));
        await ok.CreateAsync();
        Assert.Equal([null], rig.BuiltModels);
    }

    [Fact]
    public async Task ModelFromTheConfigFile_IsCheckedLikeTheFlag()
    {
        // The file's model.name becomes CliOptions.Model exactly like --model (flag > env > config).
        var configPath = Path.Combine(_workDir, "config.yaml");
        File.WriteAllText(configPath, "model:\n  name: ollama-local/not-pulled\n");
        var loaded = ConfigFile.LoadFromCommandLine(["--config", configPath], _ => configPath)!;
        var options = CliOptions.Parse(
            [.. loaded.File!.ToCliArgs(), "run", "--workdir", _workDir, "task"], null, null, loaded)!;
        Assert.Equal("ollama-local/not-pulled", options.Model);

        var rig = new Rig();
        rig.Catalog.Lists["ollama-local"] = [Chat("llama3:latest")];
        await using var factory = rig.Create(options);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync());
        Assert.Contains("model 'not-pulled' is not available on ollama-local", ex.Message);
    }

    // ── order against the container sandbox (Q21c) ─────────────────────────

    [Fact]
    public async Task WrongModel_IsReportedBeforeAnyContainerIsStarted()
    {
        var rig = new Rig();
        rig.Catalog.Lists["ollama-local"] = [Chat("llama3:latest")];
        var runner = new RecordingRunner();

        await using var factory = rig.Create(Options("ollama-local/missing", "--bash", "--sandbox", "docker"), runner);
        await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync());

        Assert.Empty(runner.Calls);
        Assert.Empty(rig.BuiltModels);
    }

    [Fact]
    public async Task ValidModel_WithAnUnavailableRuntime_StillFailsClosedAfterTheFetch_AndBeforeTheClient()
    {
        var rig = new Rig();
        rig.Catalog.Lists["ollama-local"] = [Chat("llama3:latest")];
        var runner = new RecordingRunner();

        await using var factory = rig.Create(Options("ollama-local/llama3", "--bash", "--sandbox", "docker"), runner);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync());

        Assert.Contains("docker", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["list:ollama-local"], rig.Order);
        Assert.NotEmpty(runner.Calls);
        Assert.Empty(rig.BuiltModels);
    }

    [Fact]
    public async Task FetchHappensBeforeTheSandbox_WhichHappensBeforeTheClient()
    {
        var rig = new Rig();
        rig.Catalog.Lists["ollama-local"] = [Chat("llama3:latest")];
        var runner = new RecordingRunner { OnCall = () => rig.Order.Add("sandbox") };

        await using var factory = rig.Create(Options("ollama-local/llama3", "--bash", "--sandbox", "docker"), runner);
        await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync());

        Assert.Equal("list:ollama-local", rig.Order[0]);
        Assert.Equal("sandbox", rig.Order[1]);
        Assert.DoesNotContain("client", rig.Order);
    }

    // ── hint and exit code ──────────────────────────────────────────────────

    [Theory]
    [InlineData("model 'llama4' is not available on ollama-local (http://localhost:11434). Closest: llama3.")]
    [InlineData("model 'foo' is not available on ollama-cloud (https://ollama.com).")]
    [InlineData("model 'foo' is not available on copilot. Closest: foo-2.")]
    [InlineData("model 'clef:27b' is a decision model, not a chat model.")]
    [InlineData("model 'text-embedding-3-small' is not a chat model (type: embeddings).")]
    public void Hint_NamesTheFlagAndConfigKey_NotTheUrlRule(string message)
    {
        var hint = StartupErrorHints.For(message);

        Assert.NotNull(hint);
        Assert.Contains("--model", hint);
        Assert.Contains("model.name", hint);
        Assert.Contains("/models", hint);
        Assert.Contains("ollama list", hint);
        Assert.DoesNotContain("OLLAMA_URL", hint);
    }

    [Fact]
    public void Hint_DoesNotCaptureOtherMessagesThatMentionAModel()
    {
        Assert.Null(StartupErrorHints.For("connection refused while asking about model 'x'"));
        Assert.Contains("OLLAMA_API_KEY", StartupErrorHints.For("OLLAMA_API_KEY is required for ollama-cloud provider")!);
    }

    [Fact]
    public async Task Program_ReturnsExitCodeOne_WithTheErrorAndTheHint_ForARejectedModel()
    {
        var rig = new Rig();
        rig.Catalog.Lists["ollama-local"] = [Chat("llama3:latest")];
        await using var factory = rig.Create(Options("ollama-local/llama4"));

        // Program's startup catch block: error, hint, return 1.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync());
        rig.Ui.Error(ex.Message);
        if (StartupErrorHints.For(ex.Message) is { } hint)
            rig.Ui.Info($"hint: {hint}");

        Assert.Contains("error: model 'llama4' is not available on ollama-local", rig.Output);
        Assert.Contains("hint: Check --model", rig.Output);
    }

    // ── the Copilot endpoint rebuild on /model <active model> (D10, step 5) ──

    [Fact]
    public async Task SwitchToTheActiveModel_IsAnOpUnlessTheCopilotEndpointKindChanged()
    {
        var rig = new Rig();
        rig.Catalog.Lists["copilot"] = [Chat("grok-4.7")];
        await using var factory = rig.Create(Options("copilot/grok-4.7"));
        await factory.CreateAsync();
        Assert.Single(rig.BuiltModels);

        Assert.False(await factory.SwitchModelAsync("copilot/grok-4.7", Ct));
        Assert.Equal(2, rig.BuiltModels.Count); // the spare client is built, compared, and disposed

        // The catalog now says this model belongs on /responses: the same model must be rebuilt.
        rig.Catalog.EndpointKinds["grok-4.7"] = CopilotEndpointKind.Responses;
        Assert.True(await factory.SwitchModelAsync("copilot/grok-4.7", Ct));
        Assert.Equal(3, rig.BuiltModels.Count);

        // And once rebuilt, repeating the command is a no-op again.
        Assert.False(await factory.SwitchModelAsync("copilot/grok-4.7", Ct));
    }

    [Fact]
    public async Task SwitchToTheActiveModel_NonCopilot_StaysAnOp()
    {
        var rig = new Rig();
        rig.Catalog.Lists["ollama-local"] = [Chat("llama3:latest")];
        await using var factory = rig.Create(Options("ollama-local/llama3"));
        await factory.CreateAsync();

        Assert.False(await factory.SwitchModelAsync("ollama-local/llama3", Ct));
    }

    [Fact]
    public async Task Mistral_AbsentOrNonChatModel_FailsClosed_FetchFailureWarnsAndContinues()
    {
        var rigAbsent = new Rig();
        rigAbsent.Catalog.Credentialed.Add("mistral");
        rigAbsent.Catalog.Configured.Add("mistral");
        rigAbsent.Catalog.Lists["mistral"] = [Chat("mistral-5-flash"), OfType("mistral-embed", "embedding")];
        await using (var factoryAbsent = rigAbsent.Create(Options("mistral/no-such-model")))
        {
            var exAbsent = await Assert.ThrowsAsync<InvalidOperationException>(() => factoryAbsent.CreateAsync(null, Ct));
            Assert.Contains("is not available on mistral", exAbsent.Message, StringComparison.Ordinal);
        }

        var rigEmbed = new Rig();
        rigEmbed.Catalog.Credentialed.Add("mistral");
        rigEmbed.Catalog.Configured.Add("mistral");
        rigEmbed.Catalog.Lists["mistral"] = [Chat("mistral-5-flash"), OfType("mistral-embed", "embedding")];
        await using (var factoryEmbed = rigEmbed.Create(Options("mistral/mistral-embed")))
        {
            var exEmbed = await Assert.ThrowsAsync<InvalidOperationException>(() => factoryEmbed.CreateAsync(null, Ct));
            Assert.Contains("not a chat model", exEmbed.Message, StringComparison.Ordinal);
        }

        var rigFail = new Rig();
        rigFail.Catalog.Credentialed.Add("mistral");
        rigFail.Catalog.Configured.Add("mistral");
        rigFail.Catalog.ListFailures["mistral"] = new HttpRequestException("HTTP 503");
        await using (var factoryFail = rigFail.Create(Options("mistral/mistral-5-flash")))
        {
            await factoryFail.CreateAsync(null, Ct);
        }
        Assert.Contains("warning:", rigFail.Warnings, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("mistral", rigFail.Warnings, StringComparison.OrdinalIgnoreCase);

        // Empty suffix "mistral/" must still validate the default model ("mistral-5-flash").
        var rigEmptySuffix = new Rig();
        rigEmptySuffix.Catalog.Credentialed.Add("mistral");
        rigEmptySuffix.Catalog.Configured.Add("mistral");
        rigEmptySuffix.Catalog.Lists["mistral"] = [Chat("mistral-small-latest")];
        await using (var factoryEmpty = rigEmptySuffix.Create(Options("mistral/")))
        {
            var exEmpty = await Assert.ThrowsAsync<InvalidOperationException>(() => factoryEmpty.CreateAsync(null, Ct));
            Assert.Contains("model 'mistral-5-flash' is not available on mistral", exEmpty.Message, StringComparison.Ordinal);
        }

        // ResolveClientModel resolves "mistral/" via client metadata rather than keeping the bare prefix.
        var resolved = AgentFactory.ResolveClientModel(new MetadataStubClient("mistral-5-flash"), "mistral/");
        Assert.Equal("mistral/mistral-5-flash", resolved);
    }

    private sealed class MetadataStubClient(string defaultModel) : IChatClient
    {
        private readonly ChatClientMetadata _metadata = new("mistral", defaultModelId: defaultModel);
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? _metadata : null;
        public void Dispose() { }
    }

    // ── doubles ─────────────────────────────────────────────────────────────

    private sealed class StubClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    /// <summary>A container runner on a machine without any runtime: every executable is "not found".</summary>
    private sealed class RecordingRunner : IContainerProcessRunner
    {
        public List<string> Calls { get; } = [];

        public Action? OnCall { get; set; }

        public Task<ContainerProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, int timeoutMs, CancellationToken ct = default)
        {
            Calls.Add(fileName);
            OnCall?.Invoke();
            return Task.FromResult(new ContainerProcessResult(null, string.Empty, "not found", false, ExecutableNotFound: true));
        }

        public void TryRunSync(string fileName, IReadOnlyList<string> arguments, int timeoutMs) => Calls.Add(fileName);
    }
}
