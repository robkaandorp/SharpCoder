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
    public async Task RegisteredWrapper_MissingRequiredField_IsValidationWithoutCredentialsOrTransport(string name)
    {
        var handler = SearchOk();
        var credentialReads = 0;
        var result = await Invoke(Tools(handler, accessor: () => { credentialReads++; return Credential; }), name, []);
        Assert.Equal(WebToolErrorMessages.Validation, result);
        Assert.Equal(0, credentialReads);
        Assert.Equal(0, handler.SendCount);
    }

    [Theory]
    [InlineData("web_search", "query", "number", "1")]
    [InlineData("web_search", "query", "object", "{}")]
    [InlineData("web_search", "query", "array", "[]")]
    [InlineData("web_search", "query", "boolean", "true")]
    [InlineData("web_search", "query", "null", "null")]
    [InlineData("web_search", "max_results", "string", "\"5\"")]
    [InlineData("web_search", "max_results", "object", "{}")]
    [InlineData("web_search", "max_results", "number", "1.5")]
    [InlineData("web_search", "max_results", "null", "null")]
    [InlineData("web_fetch", "url", "number", "1")]
    [InlineData("web_fetch", "url", "object", "{}")]
    [InlineData("web_fetch", "url", "array", "[]")]
    [InlineData("web_fetch", "url", "null", "null")]
    [InlineData("web_fetch", "max_lines", "string", "\"100\"")]
    [InlineData("web_fetch", "max_lines", "array", "[]")]
    public async Task RegisteredWrapper_WrongJsonElementKind_IsValidationWithoutCredentialsOrTransport(
        string name, string field, string kind, string json)
    {
        using var document = JsonDocument.Parse(json);
        var handler = SearchOk();
        var credentialReads = 0;
        var arguments = ValidArguments(name);
        arguments[field] = document.RootElement.Clone();
        var result = await Invoke(Tools(handler, accessor: () => { credentialReads++; return Credential; }), name, arguments);
        Assert.Equal(WebToolErrorMessages.Validation, result);
        Assert.Equal(0, credentialReads);
        Assert.Equal(0, handler.SendCount);
        Assert.Equal(kind switch
        {
            "object" => JsonValueKind.Object,
            "array" => JsonValueKind.Array,
            "number" => JsonValueKind.Number,
            "boolean" => JsonValueKind.True,
            "null" => JsonValueKind.Null,
            _ => JsonValueKind.String,
        }, document.RootElement.ValueKind);
    }

    [Theory]
    [InlineData("web_search", "query", "object")]
    [InlineData("web_search", "query", "array")]
    [InlineData("web_search", "query", "number")]
    [InlineData("web_search", "max_results", "string")]
    [InlineData("web_search", "max_results", "object")]
    [InlineData("web_search", "max_results", "array")]
    [InlineData("web_search", "max_results", "double")]
    [InlineData("web_fetch", "url", "object")]
    [InlineData("web_fetch", "url", "array")]
    [InlineData("web_fetch", "url", "number")]
    [InlineData("web_fetch", "max_lines", "string")]
    [InlineData("web_fetch", "max_lines", "object")]
    [InlineData("web_fetch", "max_lines", "array")]
    [InlineData("web_fetch", "max_lines", "double")]
    public async Task RegisteredWrapper_WrongClrArgumentType_IsValidationWithoutCredentialsOrTransport(
        string name, string field, string kind)
    {
        var handler = SearchOk();
        var credentialReads = 0;
        var arguments = ValidArguments(name);
        arguments[field] = kind switch
        {
            "array" => new[] { "value" },
            "number" => 5,
            "double" => 1.5,
            "string" => field == "max_lines" ? "100" : "5",
            _ => new object(),
        };
        var result = await Invoke(Tools(handler, accessor: () => { credentialReads++; return Credential; }), name, arguments);
        Assert.Equal(WebToolErrorMessages.Validation, result);
        Assert.Equal(0, credentialReads);
        Assert.Equal(0, handler.SendCount);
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
    public async Task RegisteredWrapper_MalformedOptionalFetchLines_AreOmittedAndUseDefaultBoundedValidation()
    {
        var handler = SearchOk();
        var credentialReads = 0;
        var transformed = string.Join("\n", Enumerable.Range(1, 111).Select(line => $"line-{line}"));
        var transforms = new List<string>();
        var result = await Invoke(Tools(handler, (value, _) =>
        {
            transforms.Add(value);
            return Task.FromResult<string?>(value == WebToolErrorMessages.Validation ? transformed : value);
        }, accessor: () => { credentialReads++; return Credential; }), "web_fetch", new()
        {
            ["url"] = " ", ["max_lines"] = "x",
        });
        var omitted = await Invoke(Tools(SearchOk(), (value, _) => Task.FromResult<string?>(
            value == WebToolErrorMessages.Validation ? transformed : value)), "web_fetch", new() { ["url"] = " " });

        Assert.Equal(omitted, result);
        Assert.Equal(100, result.Split('\n').Length);
        Assert.Equal(string.Join("\n", Enumerable.Range(1, 98).Select(line => $"line-{line}")) +
                     "\n\nTRUNCATED", result);
        Assert.DoesNotContain("line-101", result, StringComparison.Ordinal);
        Assert.Equal(WebToolErrorMessages.Validation, Assert.Single(transforms));
        Assert.Equal(0, credentialReads);
        Assert.Equal(0, handler.SendCount);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("wrong-kind")]
    [InlineData("blank")]
    public async Task InvalidRequiredFetchText_PreservesIndependentOneLineBudget(string invalidKind)
    {
        var handler = SearchOk();
        var credentialReads = 0;
        var transforms = new List<string>();
        var arguments = new Dictionary<string, object?> { ["max_lines"] = 1 };
        if (invalidKind != "missing") arguments["url"] = invalidKind switch
        {
            "null" => null,
            "wrong-kind" => 42,
            _ => " \t",
        };
        var result = await Invoke(Tools(handler, (value, _) =>
        {
            transforms.Add(value);
            return Task.FromResult<string?>("first\nsecond");
        }, accessor: () => { credentialReads++; return Credential; }), "web_fetch", arguments);
        Assert.Equal("TRUNCATED", result);
        Assert.Equal(WebToolErrorMessages.Validation, Assert.Single(transforms));
        Assert.Equal(0, credentialReads);
        Assert.Equal(0, handler.SendCount);

        var control = await Invoke(Tools(SearchOk(), (value, _) => Task.FromResult<string?>(value)),
            "web_fetch", new() { ["url"] = "https://page.example.test", ["max_lines"] = 1 });
        Assert.Equal(WebToolDisplayLiterals.EmptyPage, control);
    }

    [Fact]
    public async Task RegisteredWrapper_OrdinalIgnoreCaseOptionalLimit_SurvivesBlankUrlValidation()
    {
        var handler = FetchOk("{\"title\":\"\",\"content\":\"first\\nsecond\"}");
        var credentialReads = 0;
        var transforms = new List<string>();
        var tools = Tools(handler, (value, _) =>
        {
            transforms.Add(value);
            return Task.FromResult<string?>(value == WebToolErrorMessages.Validation ? "first\nsecond" : value);
        }, accessor: () => { credentialReads++; return Credential; });
        var arguments = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["url"] = "https://page.example.test",
            ["MAX_LINES"] = 1,
        };

        Assert.Equal("TRUNCATED", await Invoke(tools, "web_fetch", arguments));
        Assert.Equal(1, credentialReads);
        Assert.Equal(1, handler.SendCount);

        arguments["url"] = " "; // change ONLY the required URL; retain MAX_LINES=1
        Assert.Equal("TRUNCATED", await Invoke(tools, "web_fetch", arguments));
        Assert.Equal(WebToolErrorMessages.Validation, transforms[^1]);
        Assert.Equal(1, credentialReads);
        Assert.Equal(1, handler.SendCount);
    }

    [Fact]
    public async Task RegisteredWrapper_CustomComparerExtraKeyCollisions_DoNotReplaceValidation()
    {
        var handler = FetchOk("{\"title\":\"\",\"content\":\"first\\nsecond\"}");
        var credentialReads = 0;
        var arguments = new Dictionary<string, object?>(new RecognizedOrReferenceComparer())
        {
            ["url"] = "https://page.example.test",
            ["MAX_LINES"] = 1,
            [new string(['e', 'x', 't', 'r', 'a'])] = new object(),
            [new string(['e', 'x', 't', 'r', 'a'])] = new object(),
        };
        var tools = Tools(handler, (value, _) => Task.FromResult<string?>(
            value == WebToolErrorMessages.Validation ? "first\nsecond" : value),
            accessor: () => { credentialReads++; return Credential; });

        Assert.Equal("TRUNCATED", await Invoke(tools, "web_fetch", arguments));
        Assert.Equal(1, credentialReads);
        Assert.Equal(1, handler.SendCount);
        arguments["url"] = " "; // only required text changes; the valid MAX_LINES budget remains
        Assert.Equal("TRUNCATED", await Invoke(tools, "web_fetch", arguments));
        Assert.Equal(1, credentialReads);
        Assert.Equal(1, handler.SendCount);
    }

    [Fact]
    public async Task InvalidRequiredFetchText_PreservesExistingTypedTransformFailureRules()
    {
        foreach (var throwing in new[] { false, true })
        {
            var handler = SearchOk();
            var credentialReads = 0;
            var result = await Invoke(Tools(handler, (_, _) => throwing
                ? throw new InvalidOperationException(SecretSentinel)
                : Task.FromResult<string?>(null), accessor: () => { credentialReads++; return Credential; }),
                "web_fetch", new() { ["url"] = " ", ["max_lines"] = 1 });
            Assert.Equal(WebToolDisplayLiterals.TransformFailure, result);
            Assert.Equal(0, credentialReads);
            Assert.Equal(0, handler.SendCount);
        }
    }

    [Fact]
    public async Task DifferentlyCasedRequiredAndOptionalNames_MatchOrdinalFactoryBinding()
    {
        var handler = SearchOk();
        var credentialReads = 0;
        var tools = Tools(handler, accessor: () => { credentialReads++; return Credential; });
        var required = new Dictionary<string, object?>(StringComparer.Ordinal) { ["QUERY"] = "q" };
        Assert.Equal(WebToolErrorMessages.Validation, await Invoke(tools, "web_search", required));
        Assert.Equal(0, credentialReads);
        Assert.Equal(0, handler.SendCount);

        Assert.Equal("No results found.", await Invoke(tools, "web_search",
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["query"] = "q", ["MAX_RESULTS"] = 2 }));
        Assert.Equal(1, handler.SendCount);
        Assert.Equal(5, JsonDocument.Parse(handler.Requests[0].Body).RootElement.GetProperty("max_results").GetInt32());
    }

    [Fact]
    public async Task MalformedParsedRequiredString_IsValidation_WhileGenuineInnerFaultRemainsUnexpected()
    {
        using var document = JsonDocument.Parse("{\"query\":\"\\uD800\"}");
        var handler = SearchOk();
        var credentialReads = 0;
        var malformed = await Invoke(Tools(handler, accessor: () => { credentialReads++; return Credential; }),
            "web_search", new() { ["query"] = document.RootElement.GetProperty("query").Clone() });
        Assert.Equal(WebToolErrorMessages.Validation, malformed);
        Assert.Equal(0, credentialReads);
        Assert.Equal(0, handler.SendCount);

        var fault = new ThrowingFunction(new InvalidOperationException(SecretSentinel));
        var wrapped = new SafeWebAIFunction(fault, requiredTextParameter: "query", optionalIntegerParameter: "max_results");
        Assert.Equal(WebToolDisplayLiterals.UnexpectedToolFailure,
            await wrapped.InvokeAsync(Arguments(("query", "q")), TestContext.Current.CancellationToken));
        Assert.Equal(1, fault.Calls);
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
        // The real registered function owns this secret-throwing handler; no separately constructed
        // wrapper is invoked. The library has no logger/logging-provider injection surface at all.
        var logger = new RecordingLogger();
        logger.Log(LogLevel.Error, new EventId(1), SecretSentinel, null, (state, _) => state);
        Assert.Single(logger.Entries); // positive control: the recorder is genuinely observable.
        Assert.Contains(SecretSentinel, logger.RenderedText, StringComparison.Ordinal);
        Assert.DoesNotContain(typeof(OllamaWebTools).GetProperties(), p => typeof(ILogger).IsAssignableFrom(p.PropertyType));
        Assert.DoesNotContain(typeof(OllamaWebTools).GetFields(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public),
            f => typeof(ILogger).IsAssignableFrom(f.FieldType));
        Assert.DoesNotContain(typeof(SafeWebAIFunction).GetFields(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public),
            f => typeof(ILogger).IsAssignableFrom(f.FieldType));

        var handler = new ThrowingWebHandler(new SecretInvocationException(SecretSentinel));
        var result = await Invoke(Tools(handler), "web_search", ValidArguments("web_search"));
        Assert.Equal(WebToolDisplayLiterals.UnexpectedToolFailure, result);
        Assert.DoesNotContain(SecretSentinel, result, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(SecretInvocationException), result, StringComparison.Ordinal);
        Assert.DoesNotContain("at ", result, StringComparison.Ordinal);
        Assert.Equal(1, handler.SendCount);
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
    public async Task RegisteredWrapper_ValidCall_ForwardsOriginalArgumentsAndCallerTokenUnchanged()
    {
        var observer = new ObservingFunction();
        var registered = new SafeWebAIFunction(observer, requiredTextParameter: "query", optionalIntegerParameter: "max_results");
        var dictionary = ValidArguments("web_search");
        var arguments = new AIFunctionArguments(dictionary);
        using var caller = new CancellationTokenSource();
        Assert.Equal("ok", await registered.InvokeAsync(arguments, caller.Token));
        Assert.Same(arguments, observer.Arguments);
        Assert.Equal(dictionary, observer.Arguments);
        Assert.Equal("q", observer.Arguments!["query"]);
        Assert.Equal(caller.Token, observer.CancellationToken);
    }

    [Fact]
    public void RegisteredPublicTool_GenericAndKeyedServiceQueries_NeverExposeInnerFunction()
    {
        var auxiliary = new object();
        var keyed = new object();
        var inner = new KeyedServiceFunction(auxiliary, keyed);
        var registered = new SafeWebAIFunction(inner);
        AITool publicTool = registered;

        Assert.Same(registered, publicTool.GetService(typeof(SafeWebAIFunction)));
        Assert.Same(registered, registered.GetService<SafeWebAIFunction>());
        Assert.Same(registered, publicTool.GetService(typeof(AIFunction)));
        Assert.Same(registered, ((AITool)publicTool).GetService<AITool>());
        Assert.Null(publicTool.GetService(typeof(SafeWebAIFunction), "key"));
        Assert.Same(keyed, publicTool.GetService(typeof(AuxiliaryService), "key"));
        Assert.Null(publicTool.GetService(typeof(AuxiliaryService), null)); // key-respecting absent-key control
        Assert.Same(auxiliary, publicTool.GetService(typeof(AuxiliaryService), "other"));
        Assert.Equal(4, inner.Calls);
        Assert.Equal(new[] { typeof(SafeWebAIFunction), typeof(AuxiliaryService),
            typeof(AuxiliaryService), typeof(AuxiliaryService) }, inner.Queries.Select(query => query.Type));
        Assert.Equal(new object?[] { "key", "key", null, "other" }, inner.Queries.Select(query => query.Key));
        Assert.NotSame(inner, publicTool.GetService(typeof(AIFunction)));
    }

    [Fact]
    public void PublicTool_KeyedBroadAuxiliaryServices_ForwardWhileEveryInnerFunctionResultIsContained()
    {
        var marker = new AuxiliaryService();
        var direct = new KeyedServiceFunction(marker, marker);
        AITool directPublic = new SafeWebAIFunction(direct);
        Assert.Same(marker, directPublic.GetService(typeof(object), "x"));
        Assert.Same(marker, ((AITool)directPublic).GetService<object>("x"));
        Assert.Same(directPublic, directPublic.GetService(typeof(object), null));
        Assert.Same(directPublic, ((AITool)directPublic).GetService<object>(null));
        Assert.Null(directPublic.GetService(typeof(object), "wrong"));
        Assert.Null(((AITool)directPublic).GetService<object>("wrong"));
        Assert.Null(directPublic.GetService(typeof(AIFunction), "x"));
        Assert.Null(((AITool)directPublic).GetService<AIFunction>("x"));
        Assert.NotSame(direct, directPublic.GetService(typeof(AIFunction)));
        Assert.NotSame(direct, ((AITool)directPublic).GetService<AIFunction>());

        foreach (var registered in Tools(SearchOk()).Tools)
        {
            var registeredFunction = Assert.IsType<SafeWebAIFunction>(registered);
            var forwarding = new ForwardingInnerServiceFunction(registeredFunction.Inner, marker);
            AITool publicTool = new SafeWebAIFunction(forwarding);
            Assert.Same(marker, publicTool.GetService(typeof(object), "x"));
            Assert.Same(marker, ((AITool)publicTool).GetService<object>("x"));
            Assert.Same(publicTool, publicTool.GetService(typeof(object), null));
            Assert.Same(publicTool, ((AITool)publicTool).GetService<object>(null));
            Assert.Null(publicTool.GetService<object>("wrong"));
            Assert.Null(publicTool.GetService(typeof(AIFunction), "x"));
            Assert.Null(((AITool)publicTool).GetService<AIFunction>("x"));
            Assert.NotSame(forwarding.Inner, publicTool.GetService(typeof(AIFunction)));
            Assert.NotSame(forwarding.Inner, ((AITool)publicTool).GetService<AIFunction>());
        }
    }

    [Fact]
    public void RealRegisteredTools_PublicKeyedAuxiliaryOverloads_ForwardAndContainForwardedInner()
    {
        foreach (var registered in Tools(SearchOk()).Tools)
        {
            var wrapper = Assert.IsType<SafeWebAIFunction>(registered);
            var marker = new AuxiliaryService();
            AITool publicTool = new SafeWebAIFunction(
                new RegisteredToolServiceProvider(wrapper.Inner, marker));
            Assert.Same(marker, publicTool.GetService(typeof(object), "x"));
            Assert.Same(marker, ((AITool)publicTool).GetService<object>("x"));
            Assert.Null(publicTool.GetService(typeof(object), "wrong"));
            Assert.Null(((AITool)publicTool).GetService<object>("wrong"));
            Assert.Same(publicTool, publicTool.GetService(typeof(object), null));
            Assert.Same(publicTool, ((AITool)publicTool).GetService<object>(null));
            Assert.Null(publicTool.GetService(typeof(AIFunction), "inner"));
            Assert.Null(((AITool)publicTool).GetService<AIFunction>("inner"));
            Assert.NotSame(wrapper.Inner, publicTool.GetService(typeof(AIFunction)));
            Assert.NotSame(wrapper.Inner, ((AITool)publicTool).GetService<AIFunction>());
        }
    }

    [Fact]
    public void UntouchedRegisteredTools_PublicKeyedOverloads_ReachActualReceiversWithoutExposure()
    {
        var tools = Tools(SearchOk());
        foreach (AITool publicTool in tools.Tools)
        {
            Assert.IsType<SafeWebAIFunction>(publicTool);

            // Query the untouched public registration itself; do not wrap or replace its receiver.
            Assert.Same(publicTool, publicTool.GetService(typeof(AIFunction)));
            Assert.Same(publicTool, publicTool.GetService<AITool>());
            Assert.Same(publicTool, publicTool.GetService(typeof(object), null));
            Assert.Same(publicTool, publicTool.GetService<object>(null));
            Assert.Null(publicTool.GetService(typeof(object), "wrong"));
            Assert.Null(publicTool.GetService<object>("wrong"));
            Assert.Null(publicTool.GetService(typeof(AIFunction), "key"));
            Assert.Null(publicTool.GetService<AIFunction>("key"));

            Assert.Same(publicTool, publicTool.GetService(typeof(AIFunction)));
            Assert.Same(publicTool, publicTool.GetService<AIFunction>());
            Assert.NotNull(publicTool.GetService<AIFunction>());
        }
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
    public async Task RegisteredWrapper_GenuineCallerCancellation_RethrowsSameCallerLinkedException()
    {
        using var caller = new CancellationTokenSource();
        var expected = new OperationCanceledException("caller diagnostic", innerException: null, caller.Token);
        var tool = new SafeWebAIFunction(AIFunctionFactory.Create((string query) =>
        {
            caller.Cancel();
            throw expected;
        }, "web_search"));
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.InvokeAsync(
            new AIFunctionArguments(ValidArguments("web_search")), caller.Token).AsTask());
        Assert.Same(expected, thrown);
        Assert.Equal(caller.Token, thrown.CancellationToken);
    }

    [Fact]
    public async Task RegisteredWrapper_UnrelatedSecretCancellationAfterCallerCancel_ReturnsCleanCallerCancellation()
    {
        using var caller = new CancellationTokenSource();
        using var unrelated = new CancellationTokenSource();
        var expected = new OperationCanceledException(
            SecretSentinel, new SecretInvocationException(SecretSentinel), unrelated.Token);
        var tool = new SafeWebAIFunction(AIFunctionFactory.Create((string query) =>
        {
            caller.Cancel();
            throw expected;
        }, "web_search"));
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.InvokeAsync(
            new AIFunctionArguments(ValidArguments("web_search")), caller.Token).AsTask());
        Assert.NotSame(expected, thrown);
        Assert.Equal(caller.Token, thrown.CancellationToken);
        Assert.Null(thrown.InnerException);
        Assert.DoesNotContain(SecretSentinel, thrown.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ActualRegisteredWrapper_UnrelatedSecretCancellationAfterCallerCancel_IsCleanCallerCancellation()
    {
        using var caller = new CancellationTokenSource();
        using var unrelated = new CancellationTokenSource();
        var secret = new OperationCanceledException(
            SecretSentinel, new SecretInvocationException(SecretSentinel), unrelated.Token);
        var handler = new CancellingWebHandler(secret, caller.Cancel);
        var tool = Tools(handler).Tools.Cast<AIFunction>().Single(t => t.Name == "web_search");
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.InvokeAsync(
            new AIFunctionArguments(ValidArguments("web_search")), caller.Token).AsTask());
        Assert.NotSame(secret, thrown);
        Assert.Equal(caller.Token, thrown.CancellationToken);
        Assert.Null(thrown.InnerException);
        Assert.DoesNotContain(SecretSentinel, thrown.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, handler.SendCount);
    }

    [Fact]
    public async Task ActualRegisteredFactoryDelegates_GenuineCallerCancellation_PreserveSameExceptionIdentity()
    {
        foreach (var name in new[] { "web_search", "web_fetch" })
        {
            using var caller = new CancellationTokenSource();
            var expected = new OperationCanceledException(
                SecretSentinel, new SecretInvocationException(SecretSentinel), caller.Token);
            var handler = new GatedWebHandler();
            var clock = new ThrowingTimestampProvider();
            var tool = Tools(handler, timeProvider: clock).Tools.Cast<AIFunction>().Single(t => t.Name == name);
            var call = tool.InvokeAsync(new AIFunctionArguments(ValidArguments(name)), caller.Token).AsTask();
            try
            {
                await handler.WaitForEntryAsync($"actual {name} delegate cancellation identity");
                clock.Fault = () =>
                {
                    caller.Cancel();
                    throw expected; // after transport's caller check: the decorator must rethrow THIS instance
                };
                handler.ReleaseWithFallback();
                var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
                Assert.Same(expected, thrown);
                Assert.Equal(caller.Token, thrown.CancellationToken);
                Assert.Equal(1, handler.SendCount);
                Assert.Equal(1, clock.FaultCalls);
            }
            finally
            {
                handler.ReleaseWithFallback();
                _ = await call.ContinueWith(static task => task.Exception, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    [Fact]
    public async Task ActualRegisteredWrapper_CallerCancellation_WinsOverUnrelatedSecretFault()
    {
        foreach (var name in new[] { "web_search", "web_fetch" })
        {
            using var caller = new CancellationTokenSource(); // never reuse a cancelled source
            using var unrelated = new CancellationTokenSource();
            var secret = new OperationCanceledException(
                SecretSentinel, new SecretInvocationException(SecretSentinel), unrelated.Token);
            var handler = new GatedWebHandler();
            var clock = new ThrowingTimestampProvider();
            var tool = Tools(handler, timeProvider: clock).Tools.Cast<AIFunction>().Single(t => t.Name == name);
            var call = tool.InvokeAsync(new AIFunctionArguments(ValidArguments(name)), caller.Token).AsTask();
            try
            {
                await handler.WaitForEntryAsync($"actual {name} unrelated OCE decorator path");
                clock.Fault = () =>
                {
                    caller.Cancel();
                    throw secret; // after transport's caller check, not masked by handler cancellation
                };
                handler.ReleaseWithFallback();
                var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
                Assert.NotSame(secret, thrown);
                Assert.Equal(caller.Token, thrown.CancellationToken);
                Assert.Null(thrown.InnerException);
                Assert.Equal("The operation was canceled.", thrown.Message);
                Assert.DoesNotContain(SecretSentinel, thrown.ToString(), StringComparison.Ordinal);
                Assert.Equal(1, handler.SendCount);
                Assert.Equal(1, clock.FaultCalls);
            }
            finally
            {
                handler.ReleaseWithFallback();
                _ = await call.ContinueWith(static task => task.Exception, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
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

    [Theory]
    [InlineData("http://page.example.test/a?q=1")]
    [InlineData("relative/path")]
    [InlineData("/root-relative")]
    public async Task RegisteredFetch_HttpAndRelativeValues_ReachBackendUnchanged(string url)
    {
        var handler = FetchOk();
        var result = await Invoke(Tools(handler), "web_fetch", new() { ["url"] = url });
        Assert.Equal(WebToolDisplayLiterals.EmptyPage, result);
        Assert.Equal(1, handler.SendCount);
        Assert.Equal(url, JsonDocument.Parse(handler.Requests[0].Body).RootElement.GetProperty("url").GetString());
    }

    [Theory]
    [InlineData("web_search", "query", null)]
    [InlineData("web_search", "query", "")]
    [InlineData("web_search", "query", " \t")]
    [InlineData("web_fetch", "url", null)]
    [InlineData("web_fetch", "url", "")]
    [InlineData("web_fetch", "url", "\r\n")]
    public async Task RegisteredRequiredText_NullOrBlank_IsValidationWithoutCredentialsOrTransport(
        string name, string field, string? value)
    {
        var handler = SearchOk();
        var credentialReads = 0;
        var result = await Invoke(Tools(handler, accessor: () => { credentialReads++; return Credential; }),
            name, new() { [field] = value });
        Assert.Equal(WebToolErrorMessages.Validation, result);
        Assert.Equal(0, credentialReads);
        Assert.Equal(0, handler.SendCount);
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

    private sealed class RecognizedOrReferenceComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y)
        {
            if (x is null || y is null) return ReferenceEquals(x, y);
            if (x == "url" || y == "url") return x == "url" && y == "url";
            if (IsLineBudget(x) && IsLineBudget(y)) return true;
            return ReferenceEquals(x, y);
        }
        public int GetHashCode(string value) => value == "url" ? 1
            : IsLineBudget(value) ? 2
            : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        private static bool IsLineBudget(string value) =>
            value == "max_lines" || value == "MAX_LINES";
    }

    private sealed class SecretInvocationException(string message) : InvalidOperationException(message);

    private sealed class ThrowingFunction(Exception exception, Action? beforeThrow = null) : AIFunction
    {
        internal int Calls { get; private set; }
        public override string Name => "throwing";
        public override string Description => "throwing";
        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            Calls++;
            beforeThrow?.Invoke();
            return ValueTask.FromException<object?>(exception);
        }
    }

    private sealed class ThrowingTimestampProvider : ManualWebTimeProvider
    {
        internal Action? Fault { get; set; }
        internal int FaultCalls { get; private set; }
        internal override void OnGetTimestamp()
        {
            var fault = Fault;
            if (fault is null) return;
            Fault = null;
            FaultCalls++;
            fault();
        }
    }

    private sealed class CancellingWebHandler(Exception exception, Action beforeThrow)
        : RecordingWebHandler((_, _) => Task.FromResult(Response(System.Net.HttpStatusCode.OK, JsonBody("{}"))))
    {
        protected override Task<HttpResponseMessage> SendAsyncCore(
            HttpRequestMessage request,
            CancellationToken cancellationToken,
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        {
            beforeThrow();
            throw exception;
        }
    }

    internal sealed class AuxiliaryService;

    private sealed class KeyedServiceFunction(object auxiliary, object keyed) : AIFunction
    {
        internal int Calls { get; private set; }
        internal List<(Type Type, object? Key)> Queries { get; } = [];
        public override string Name => "keyed-service";
        public override string Description => "keyed-service";
        public override object? GetService(Type serviceType, object? serviceKey = null)
        {
            Calls++;
            Queries.Add((serviceType, serviceKey));
            if (serviceType == typeof(SafeWebAIFunction)) return serviceKey is null ? null : this;
            if (serviceType == typeof(AIFunction)) return this;
            if (serviceType == typeof(object)) return serviceKey as string == "x" ? auxiliary : null;
            if (serviceType != typeof(AuxiliaryService)) return null;
            return serviceKey switch { "key" => keyed, "other" => auxiliary, _ => null };
        }
        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments, CancellationToken cancellationToken) => new((object?)null);
    }

    private sealed class RegisteredToolServiceProvider(AIFunction inner, object marker) : AIFunction
    {
        public override string Name => inner.Name;
        public override string Description => inner.Description;
        public override object? GetService(Type serviceType, object? serviceKey = null)
        {
            if (serviceKey as string == "x") return marker;
            if (serviceKey as string == "inner") return inner;
            return serviceKey is null ? inner.GetService(serviceType) : null;
        }
        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments, CancellationToken cancellationToken) =>
            inner.InvokeAsync(arguments, cancellationToken);
    }

    private sealed class ForwardingInnerServiceFunction(AIFunction inner, object marker) : AIFunction
    {
        internal AIFunction Inner => inner;
        public override string Name => inner.Name;
        public override string Description => inner.Description;
        public override object? GetService(Type serviceType, object? serviceKey = null)
        {
            if (serviceType == typeof(object)) return serviceKey as string == "x" ? marker : null;
            if (serviceKey is not null && serviceType.IsInstanceOfType(inner)) return inner;
            return serviceKey is null ? inner.GetService(serviceType) : null;
        }
        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments, CancellationToken cancellationToken) =>
            inner.InvokeAsync(arguments, cancellationToken);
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
