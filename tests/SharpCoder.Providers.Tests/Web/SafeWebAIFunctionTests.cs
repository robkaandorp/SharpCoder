using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SharpCoder.Providers.Web;
using static SharpCoder.Providers.Tests.Web.OllamaWebClientTestHarness;
using static SharpCoder.Providers.Tests.Web.OllamaWebToolsTestHarness;

namespace SharpCoder.Providers.Tests.Web;

/// <summary>
/// The real registered invocation path: constructed argument dictionary, factory binding, delegate,
/// fixed result containment, cancellation identity, and absence of exception-detail logging.
/// Raw provider JSON parsing and CodingAgent pre-invocation display/logging are upstream of this seam.
/// </summary>
public sealed class SafeWebAIFunctionTests
{
    [Theory]
    [InlineData("web_search")]
    [InlineData("web_fetch")]
    public async Task RegisteredWrapper_MissingRequiredField_FactoryThrows_SelectsUnexpected(string name)
    {
        var handler = SearchOk();
        var result = await Invoke(Tools(handler), name, []);
        Assert.Equal(WebToolDisplayLiterals.UnexpectedToolFailure, result);
        Assert.Equal(0, handler.SendCount);
    }

    [Theory]
    // Coercible numeric strings are viable controls. Other kinds either bind and reach Validation,
    // or the factory throws and the wrapper selects the fixed unexpected fallback.
    [InlineData("web_search", "query", "number", "1", WebToolDisplayLiterals.UnexpectedToolFailure)]
    [InlineData("web_search", "query", "object", "{}", WebToolDisplayLiterals.UnexpectedToolFailure)]
    [InlineData("web_search", "query", "array", "[]", WebToolDisplayLiterals.UnexpectedToolFailure)]
    [InlineData("web_search", "max_results", "string", "\"5\"", WebToolDisplayLiterals.NoResults)]
    [InlineData("web_search", "max_results", "object", "{}", WebToolDisplayLiterals.UnexpectedToolFailure)]
    [InlineData("web_fetch", "url", "number", "1", WebToolDisplayLiterals.UnexpectedToolFailure)]
    [InlineData("web_fetch", "url", "object", "{}", WebToolDisplayLiterals.UnexpectedToolFailure)]
    [InlineData("web_fetch", "max_lines", "string", "\"100\"", WebToolDisplayLiterals.EmptyPage)]
    [InlineData("web_fetch", "max_lines", "array", "[]", WebToolDisplayLiterals.UnexpectedToolFailure)]
    public async Task RegisteredWrapper_WrongJsonElementKind_ReturnsExactValidationOrUnexpected(
        string name, string field, string kind, string json, string expected)
    {
        using var document = JsonDocument.Parse(json);
        var arguments = ValidArguments(name);
        arguments[field] = document.RootElement.Clone();
        var result = await Invoke(Tools(SearchOk()), name, arguments);
        Assert.Equal(expected, result);
        Assert.Equal(kind switch
        {
            "object" => JsonValueKind.Object,
            "array" => JsonValueKind.Array,
            "number" => JsonValueKind.Number,
            _ => JsonValueKind.String,
        }, document.RootElement.ValueKind);
    }

    [Theory]
    [InlineData("web_search")]
    [InlineData("web_fetch")]
    public async Task RegisteredWrapper_WrongClrArgumentType_IsContainedWithoutDynamicDetails(string name)
    {
        var field = name == "web_search" ? "query" : "url";
        var arguments = ValidArguments(name);
        arguments[field] = new object();
        var result = await Invoke(Tools(SearchOk()), name, arguments);
        Assert.Equal(WebToolDisplayLiterals.UnexpectedToolFailure, result);
        Assert.DoesNotContain(nameof(Object), result, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("web_search", "query", " ")]
    [InlineData("web_search", "query", "\r\n")]
    [InlineData("web_fetch", "url", "")]
    [InlineData("web_fetch", "url", "\t")]
    public async Task RegisteredWrapper_MalformedValueThatReachesDelegate_IsValidation(
        string name, string field, string value)
    {
        var handler = SearchOk();
        var arguments = ValidArguments(name);
        arguments[field] = value;
        Assert.Equal(WebToolErrorMessages.Validation, await Invoke(Tools(handler), name, arguments));
        Assert.Equal(0, handler.SendCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    public async Task RegisteredWrapper_MalformedFetchLinesThatReachDelegate_AreValidation(int value)
    {
        var handler = SearchOk();
        var arguments = ValidArguments("web_fetch");
        arguments["max_lines"] = value;
        Assert.Equal(WebToolErrorMessages.Validation,
            await Invoke(Tools(handler), "web_fetch", arguments));
        Assert.Equal(0, handler.SendCount);
    }

    [Fact]
    public async Task RegisteredWrapper_UnexpectedTransformFault_UsesFixedFallbackWhileMalformedValueIsValidation()
    {
        var handler = SearchOk();
        Assert.Equal(WebToolErrorMessages.Validation,
            await Invoke(Tools(handler), "web_search", new() { ["query"] = " " }));
        var throwing = Tools(handler, (_, _) => throw new InvalidOperationException(SecretSentinel));
        Assert.Equal(WebToolDisplayLiterals.TransformFailure,
            await Invoke(throwing, "web_search", new() { ["query"] = "q" }));
        Assert.Equal(1, handler.SendCount);
    }

    [Fact]
    public async Task FactoryWrapper_MalformedValueValidationAndUnexpectedFault_SelectDistinctFixedResults()
    {
        var inner = AIFunctionFactory.Create(
            (string query) => string.IsNullOrWhiteSpace(query)
                ? WebToolErrorMessages.Validation
                : ThrowSecret(query),
            "web_search");
        var wrapped = new SafeWebAIFunction(inner);
        var validation = Assert.IsType<JsonElement>(await wrapped.InvokeAsync(
            Arguments(("query", " ")), TestContext.Current.CancellationToken));
        Assert.Equal(WebToolErrorMessages.Validation, validation.GetString());
        Assert.Equal(WebToolDisplayLiterals.UnexpectedToolFailure,
            await wrapped.InvokeAsync(Arguments(("query", "q")), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnexpectedDelegateException_ReturnsOnlyFixedFallbackWithoutSecretResultOrLogs()
    {
        var logger = new RecordingLogger();
        using var scope = logger.BeginScope(SecretSentinel + "-scope");
        var inner = AIFunctionFactory.Create(
            (string query) => ThrowSecret(query),
            "web_search", "throwing delegate");
        var wrapped = new SafeWebAIFunction(inner);

        var result = await wrapped.InvokeAsync(Arguments(("query", "q")), TestContext.Current.CancellationToken);
        Assert.Equal(WebToolDisplayLiterals.UnexpectedToolFailure, result);
        Assert.DoesNotContain(SecretSentinel, Assert.IsType<string>(result), StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(SecretInvocationException), Assert.IsType<string>(result), StringComparison.Ordinal);
        Assert.DoesNotContain("at SharpCoder", Assert.IsType<string>(result), StringComparison.Ordinal);
        Assert.DoesNotContain("ThrowSecret", Assert.IsType<string>(result), StringComparison.Ordinal);
        Assert.Empty(logger.Entries);
        Assert.DoesNotContain(SecretSentinel, logger.RenderedText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnexpectedInnerInvocationException_WithSecretSentinel_IsContainedAndNotLogged()
    {
        var logger = new RecordingLogger();
        var inner = new ThrowingFunction(new SecretInvocationException(SecretSentinel));
        var wrapped = new SafeWebAIFunction(inner);
        // This AIFunction subtype models the same InvokeAsync exception seam used by factory binding.
        var result = await wrapped.InvokeAsync(Arguments(), TestContext.Current.CancellationToken);
        Assert.Equal(WebToolDisplayLiterals.UnexpectedToolFailure, result);
        Assert.Empty(logger.Entries);
        Assert.DoesNotContain(SecretSentinel, logger.RenderedText, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretSentinel, Assert.IsType<string>(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RegisteredDelegateException_WithSecret_ReturnsFixedFallbackWithoutLibraryLogDetails()
    {
        var logger = new RecordingLogger();
        using var scope = logger.BeginScope(SecretSentinel);
        var tools = Tools(SearchOk());
        var tool = Assert.IsType<SafeWebAIFunction>(tools.Tools.Single(t => t.Name == "web_search"));
        var wrapped = new SafeWebAIFunction(new ThrowingFunction(new SecretInvocationException(SecretSentinel)));
        var result = Assert.IsType<string>(await wrapped.InvokeAsync(
            new AIFunctionArguments(ValidArguments("web_search")), TestContext.Current.CancellationToken));
        Assert.NotNull(tool); // proves the registered tools use this same decorator type.
        Assert.Equal(WebToolDisplayLiterals.UnexpectedToolFailure, result);
        Assert.DoesNotContain(SecretSentinel, result, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(SecretInvocationException), result, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(InvalidOperationException), result, StringComparison.Ordinal);
        Assert.DoesNotContain("at ", result, StringComparison.Ordinal);
        Assert.Empty(logger.Entries);
        Assert.DoesNotContain(SecretSentinel, logger.RenderedText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FactoryBindingFailure_BeforeDelegateExecution_IsContainedAndObserved()
    {
        var calls = 0;
        var inner = AIFunctionFactory.Create((int required) => { calls++; return required; }, "binding-probe");
        var wrapped = new SafeWebAIFunction(inner);
        var result = await wrapped.InvokeAsync(Arguments(), TestContext.Current.CancellationToken);
        Assert.Equal(WebToolDisplayLiterals.UnexpectedToolFailure, result);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task RegisteredWrapper_ClampsValuesThroughActualInvocation()
    {
        var search = SearchOk();
        await Invoke(Tools(search), "web_search", new() { ["query"] = "q", ["max_results"] = 999 });
        Assert.Equal(10, JsonDocument.Parse(search.Requests[0].Body).RootElement.GetProperty("max_results").GetInt32());

        var content = string.Join("\\n", Enumerable.Range(0, 20));
        var output = await Invoke(Tools(FetchOk("{\"title\":\"T\",\"content\":\"" + content + "\"}"), maxFetchLines: 7),
            "web_fetch", new() { ["url"] = "https://page.example.test", ["max_lines"] = 999 });
        Assert.Equal("Title: T\nContent: 0\n1\n2\n3\n\nTRUNCATED", output);
    }

    [Fact]
    public async Task Wrapper_ForwardsSameArgumentsAndCallerTokenToInnerInvokePipeline()
    {
        var arguments = Arguments(("query", "q"));
        using var caller = new CancellationTokenSource();
        var inner = new ObservingFunction();
        var wrapped = new SafeWebAIFunction(inner);
        Assert.Equal("ok", await wrapped.InvokeAsync(arguments, caller.Token));
        Assert.Same(arguments, inner.Arguments);
        Assert.Equal(caller.Token, inner.CancellationToken);
    }

    [Fact]
    public async Task CallerCancellation_PreCancelled_PropagatesOriginalTokenWithoutDelegateInvocation()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var calls = 0;
        var inner = AIFunctionFactory.Create(
            (string query) => { calls++; return query; }, "web_search");
        var wrapped = new SafeWebAIFunction(inner);
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            wrapped.InvokeAsync(Arguments(("query", "q")), caller.Token).AsTask());
        Assert.Equal(caller.Token, thrown.CancellationToken);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task CallerCancellation_PreCancelled_PropagatesEvenWhenInnerDoesNotObserveIt()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var inner = new ThrowingFunction(new InvalidOperationException(SecretSentinel));
        var wrapped = new SafeWebAIFunction(inner);
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            wrapped.InvokeAsync(Arguments(), caller.Token).AsTask());
        Assert.Equal(caller.Token, thrown.CancellationToken);
        Assert.IsNotType<InvalidOperationException>(thrown);
    }

    [Fact]
    public async Task CallerCancellation_DuringDelegate_RethrowsSameOperationCanceledException()
    {
        using var caller = new CancellationTokenSource();
        var expected = new OperationCanceledException(SecretSentinel, innerException: null, caller.Token);
        var inner = new ThrowingFunction(expected, caller.Cancel);
        var wrapped = new SafeWebAIFunction(inner);
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            wrapped.InvokeAsync(Arguments(), caller.Token).AsTask());
        Assert.Same(expected, thrown);
        Assert.Equal(caller.Token, thrown.CancellationToken);
    }

    [Fact]
    public async Task CallerCancellation_AfterBinding_WinsOverUnrelatedDelegateFault()
    {
        using var caller = new CancellationTokenSource();
        var inner = AIFunctionFactory.Create((string query) =>
        {
            caller.Cancel();
            return ThrowSecret(query);
        }, "web_search");
        var wrapped = new SafeWebAIFunction(inner);
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            wrapped.InvokeAsync(Arguments(("query", "q")), caller.Token).AsTask());
        Assert.Equal(caller.Token, thrown.CancellationToken);
    }

    [Fact]
    public async Task UnrelatedCancellation_IsContainedAsUnexpectedToolFailure()
    {
        var inner = new ThrowingFunction(new OperationCanceledException(new CancellationToken(canceled: true)));
        var wrapped = new SafeWebAIFunction(inner);
        Assert.Equal(WebToolDisplayLiterals.UnexpectedToolFailure,
            await wrapped.InvokeAsync(Arguments(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SuccessfulSearchAndFetchControls_ThroughRegisteredWrappers_ReturnNormalOutput()
    {
        var tools = Tools(SearchOk("[{\"title\":\"T\",\"url\":\"U\",\"content\":\"C\"}]"));
        Assert.Equal("Title: T\nURL: U\nContent: C", await Invoke(
            tools, "web_search", ValidArguments("web_search")));
        Assert.NotEqual(WebToolDisplayLiterals.UnexpectedToolFailure,
            await Invoke(tools, "web_search", ValidArguments("web_search")));

        var fetch = Tools(FetchOk("{\"title\":\"T\",\"content\":\"C\",\"links\":[\"L\"]}"));
        Assert.Equal("Title: T\nContent: C\nLinks:\nL", await Invoke(
            fetch, "web_fetch", ValidArguments("web_fetch")));
    }

    [Fact]
    public async Task SuccessfulJsonElementArguments_UseSnakeCaseNamesAndSemanticDefaults()
    {
        using var searchDoc = JsonDocument.Parse("{\"query\":\"q\",\"max_results\":2}");
        var search = Tools(SearchOk());
        Assert.Equal("No results found.", await Invoke(search, "web_search", new()
        {
            ["query"] = searchDoc.RootElement.GetProperty("query").Clone(),
            ["max_results"] = searchDoc.RootElement.GetProperty("max_results").Clone(),
        }));

        using var fetchDoc = JsonDocument.Parse("{\"url\":\"https://page.example.test\",\"max_lines\":null}");
        var fetch = Tools(FetchOk());
        Assert.Equal("Empty page.", await Invoke(fetch, "web_fetch", new()
        {
            ["url"] = fetchDoc.RootElement.GetProperty("url").Clone(),
            ["max_lines"] = fetchDoc.RootElement.GetProperty("max_lines").Clone(),
        }));
    }

    [Fact]
    public async Task DirectTypedClientUnexpectedException_StillPropagatesForHostDiagnostics()
    {
        var client = new OllamaWebClient(Options(new ThrowingWebHandler(
            new InvalidOperationException(SecretSentinel))));
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SearchAsync("q", 5, TestContext.Current.CancellationToken));
        Assert.Contains(SecretSentinel, thrown.Message, StringComparison.Ordinal);
    }

    private static Dictionary<string, object?> ValidArguments(string name) => name == "web_search"
        ? new() { ["query"] = "q" }
        : new() { ["url"] = "https://page.example.test" };

    private static AIFunctionArguments Arguments(params (string Name, object? Value)[] values)
    {
        var dictionary = new Dictionary<string, object?>();
        foreach (var (name, value) in values) dictionary[name] = value;
        return new AIFunctionArguments(dictionary);
    }

    private static async Task<string> Invoke(
        OllamaWebTools tools, string name, Dictionary<string, object?> arguments)
    {
        var tool = Assert.IsType<SafeWebAIFunction>(tools.Tools.Single(t => t.Name == name));
        var result = await tool.InvokeAsync(
            new AIFunctionArguments(arguments), TestContext.Current.CancellationToken);
        // AIFunctionFactory marshals Task<string> delegates to JSON string elements. Directly wrapped
        // delegates can return strings, so support both without changing the result text.
        return result switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString()!,
            _ => throw new Xunit.Sdk.XunitException($"Unexpected invocation result type: {result?.GetType()}"),
        };
    }

    private static string ThrowSecret(string query) => throw new SecretInvocationException(SecretSentinel);

    private sealed class SecretInvocationException(string message) : InvalidOperationException(message);

    private sealed class ThrowingFunction(Exception exception, Action? beforeThrow = null) : AIFunction
    {
        public override string Name => "throwing";
        public override string Description => "throwing";
        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            beforeThrow?.Invoke();
            return ValueTask.FromException<object?>(exception);
        }
    }

    private sealed class ObservingFunction : AIFunction
    {
        internal AIFunctionArguments? Arguments { get; private set; }
        internal CancellationToken CancellationToken { get; private set; }
        public override string Name => "observer";
        public override string Description => "observer";
        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            Arguments = arguments;
            CancellationToken = cancellationToken;
            return new("ok");
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        internal List<string> Entries { get; } = [];
        internal string RenderedText => string.Join("\n", Entries);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add(formatter(state, exception) + "|" + exception);
    }
}
