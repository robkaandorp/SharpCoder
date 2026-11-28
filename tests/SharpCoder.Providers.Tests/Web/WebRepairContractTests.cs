using System.Net;
using System.Text;
using System.Text.Json;
using SharpCoder.Providers.Web;
using static SharpCoder.Providers.Tests.Web.OllamaWebClientTestHarness;

namespace SharpCoder.Providers.Tests.Web;

/// <summary>Named regression rows for the iteration-1 review repairs.</summary>
public sealed class WebRepairContractTests
{
    [Fact]
    public void RawDtoSentinels_AreAbsentFromResultAndPayloadPublicPropertyTraversal()
    {
        var search = new WebSearchResult(SecretSentinel, "url", "content");
        var searchResult = WebToolResult<WebSearchData>.Success(new WebSearchData([search]));
        var fetchResult = WebToolResult<WebFetchData>.Success(
            new WebFetchData(SecretSentinel, "content", [SecretSentinel]));

        var traversed = PublicPropertyTraversal.SerializePublicProperties(searchResult) +
                        PublicPropertyTraversal.SerializePublicProperties(fetchResult);
        Assert.DoesNotContain(SecretSentinel, traversed, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretSentinel, JsonSerializer.Serialize(searchResult), StringComparison.Ordinal);
        Assert.DoesNotContain(SecretSentinel, JsonSerializer.Serialize(fetchResult), StringComparison.Ordinal);
        Assert.DoesNotContain(SecretSentinel, searchResult.ToString(), StringComparison.Ordinal);

        // Explicit host access still returns COMPLETE untruncated values.
        Assert.Same(search, Assert.Single(searchResult.GetRawData()!.GetRawResults()));
        Assert.Equal(SecretSentinel, search.GetRawTitle());
        Assert.Equal(SecretSentinel, fetchResult.GetRawData()!.GetRawTitle());
        Assert.Equal(SecretSentinel, Assert.Single(fetchResult.GetRawData()!.GetRawLinks()));
    }

    [Theory]
    [InlineData("title", "\\uD800")]
    [InlineData("title", "\\uDFFF")]
    [InlineData("url", "\\uD800")]
    [InlineData("content", "\\uD800")]
    public async Task Search_UnpairedEscapedSurrogate_ReturnsMalformedResponse(string field, string surrogate)
    {
        var json = "{\"results\":[{\"" + field + "\":\"" + surrogate + "\"}]}";
        var result = await Create(Options(RecordingWebHandler.Json(json)))
            .SearchAsync("q", cancellationToken: TestContext.Current.CancellationToken);
        AssertFailure(result, WebToolErrorKind.MalformedResponse);
        AssertSafeMessage(result);
    }

    [Theory]
    [InlineData("title")]
    [InlineData("url")]
    [InlineData("content")]
    public async Task Search_InvalidUtf8InsideQuotedField_ReturnsMalformedResponse(string field)
    {
        var prefix = "{\"results\":[{\"" + field + "\":\"";
        const string suffix = "\"}]}";
        var body = Encoding.ASCII.GetBytes(prefix)
            .Concat(new byte[] { 0xC0, 0xAF }) // invalid overlong UTF-8 inside the actual JSON string
            .Concat(Encoding.ASCII.GetBytes(suffix))
            .ToArray();
        var result = await Create(Options(RecordingWebHandler.With(
                HttpStatusCode.OK, new ByteArrayContent(body))))
            .SearchAsync("q", cancellationToken: TestContext.Current.CancellationToken);
        AssertFailure(result, WebToolErrorKind.MalformedResponse);
        AssertSafeMessage(result);
    }

    [Theory]
    [InlineData("title")]
    [InlineData("content")]
    public async Task Fetch_UnpairedEscapedSurrogate_ReturnsMalformedResponse(string field)
    {
        var json = "{\"" + field + "\":\"\\uDFFF\"}";
        var result = await Create(Options(RecordingWebHandler.Json(json)))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(result, WebToolErrorKind.MalformedResponse);
        AssertSafeMessage(result);
    }

    [Theory]
    [InlineData("title")]
    [InlineData("content")]
    [InlineData("links")]
    public async Task Fetch_InvalidUtf8InsideEveryStringField_ReturnsMalformedResponse(string field)
    {
        var body = field == "links"
            ? Encoding.ASCII.GetBytes("{\"title\":\"T\",\"content\":\"C\",\"links\":[\"")
                .Concat(new byte[] { 0xFF })
                .Concat(Encoding.ASCII.GetBytes("\"]}"))
                .ToArray()
            : Encoding.ASCII.GetBytes("{\"title\":\"T\",\"content\":\"C\",")
                .Concat(Encoding.ASCII.GetBytes("\"" + field + "\":\""))
                .Concat(new byte[] { 0xFF })
                .Concat(Encoding.ASCII.GetBytes("\"}"))
                .ToArray();
        var result = await Create(Options(RecordingWebHandler.With(
                HttpStatusCode.OK, new ByteArrayContent(body))))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(result, WebToolErrorKind.MalformedResponse);
        AssertSafeMessage(result);
    }

    [Fact]
    public async Task Fetch_LinksWithUnpairedEscapedSurrogate_ReturnsMalformedResponse()
    {
        var result = await Create(Options(RecordingWebHandler.Json("{\"title\":\"T\",\"content\":\"C\",\"links\":[\"\\uD800\"]}")))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(result, WebToolErrorKind.MalformedResponse);
        AssertSafeMessage(result);
    }

    [Fact]
    public async Task Search_InvalidUtf8InsideQuotedContent_ReturnsMalformedResponse()
    {
        var body = new byte[] { (byte)'{', (byte)'\"', (byte)'r', (byte)'e', (byte)'s', (byte)'u', (byte)'l', (byte)'t', (byte)'s', (byte)'\"', (byte)':', (byte)'[', (byte)'{', (byte)'\"', (byte)'c', (byte)'o', (byte)'n', (byte)'t', (byte)'e', (byte)'n', (byte)'t', (byte)'\"', (byte)':', (byte)'\"', 0xFF, (byte)'\"', (byte)'}', (byte)']', (byte)'}' };
        var handler = RecordingWebHandler.With(HttpStatusCode.OK, new ByteArrayContent(body));
        var result = await Create(Options(handler))
            .SearchAsync("q", cancellationToken: TestContext.Current.CancellationToken);
        AssertFailure(result, WebToolErrorKind.MalformedResponse);
    }

    [Fact]
    public async Task Fetch_InvalidUtf8InsideQuotedTitle_ReturnsMalformedResponse()
    {
        var body = new byte[] { (byte)'{', (byte)'\"', (byte)'t', (byte)'i', (byte)'t', (byte)'l', (byte)'e', (byte)'\"', (byte)':', (byte)'\"', 0xC0, 0xAF, (byte)'\"', (byte)'}' };
        var handler = RecordingWebHandler.With(HttpStatusCode.OK, new ByteArrayContent(body));
        var result = await Create(Options(handler))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(result, WebToolErrorKind.MalformedResponse);
    }

    [Fact]
    public async Task Search_InvalidUtf8InUnknownField_ReturnsMalformedResponseBeforeUnknownFieldIsIgnored()
    {
        var body = Encoding.ASCII.GetBytes("{\"unknown\":\"")
            .Concat(new byte[] { 0xFF })
            .Concat(Encoding.ASCII.GetBytes("\",\"results\":[{\"title\":\"T\"}]}"))
            .ToArray();
        var result = await Create(Options(RecordingWebHandler.With(
            HttpStatusCode.OK, new ByteArrayContent(body))))
            .SearchAsync("q", cancellationToken: TestContext.Current.CancellationToken);
        AssertFailure(result, WebToolErrorKind.MalformedResponse);
        AssertSafeMessage(result);
    }

    [Fact]
    public async Task Search_InvalidUtf8InSkippedNonObjectEntry_ReturnsMalformedResponse()
    {
        var body = Encoding.ASCII.GetBytes("{\"results\":[\"")
            .Concat(new byte[] { 0xC0, 0xAF })
            .Concat(Encoding.ASCII.GetBytes("\",{\"title\":\"T\"}]}"))
            .ToArray();
        var result = await Create(Options(RecordingWebHandler.With(
            HttpStatusCode.OK, new ByteArrayContent(body))))
            .SearchAsync("q", cancellationToken: TestContext.Current.CancellationToken);
        AssertFailure(result, WebToolErrorKind.MalformedResponse);
        AssertSafeMessage(result);
    }

    [Fact]
    public async Task Fetch_InvalidUtf8InUnknownField_ReturnsMalformedResponseBeforeUnknownFieldIsIgnored()
    {
        var body = Encoding.ASCII.GetBytes("{\"title\":\"T\",\"unknown\":\"")
            .Concat(new byte[] { 0xFF })
            .Concat(Encoding.ASCII.GetBytes("\"}"))
            .ToArray();
        var result = await Create(Options(RecordingWebHandler.With(
            HttpStatusCode.OK, new ByteArrayContent(body))))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(result, WebToolErrorKind.MalformedResponse);
        AssertSafeMessage(result);
    }

    [Fact]
    public async Task ValidUtf8UnknownFieldsAndSkippedEntries_RemainSuccessfulPositiveControls()
    {
        var search = await Create(Options(SearchOk("[\"é\",{\"title\":\"T\",\"unknown\":\"😀\"}]")))
            .SearchAsync("q", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(search.IsSuccess);
        Assert.Equal("T", Assert.Single(search.GetRawData()!.GetRawResults()).GetRawTitle());
        var fetch = await Create(Options(FetchOk("{\"title\":\"T\",\"unknown\":\"é😀\"}")))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        Assert.True(fetch.IsSuccess);
        Assert.Equal("T", fetch.GetRawData()!.GetRawTitle());
    }

    [Fact]
    public async Task ValidUnicode_PreservesEveryAffectedFieldFamily()
    {
        const string unicode = "A\u00E9\U0001F600\u4E2D";
        var search = await Create(Options(RecordingWebHandler.Json(
                "{\"results\":[{\"title\":\"" + unicode + "\",\"url\":\"" + unicode + "\",\"content\":\"" + unicode + "\"}]}")))
            .SearchAsync("q", cancellationToken: TestContext.Current.CancellationToken);
        var row = Assert.Single(search.GetRawData()!.GetRawResults());
        Assert.Equal(unicode, row.GetRawTitle());
        Assert.Equal(unicode, row.GetRawUrl());
        Assert.Equal(unicode, row.GetRawContent());

        var escapedPairJson = JsonSerializer.Serialize(unicode);
        var fetch = await Create(Options(RecordingWebHandler.Json(
                "{\"title\":" + escapedPairJson + ",\"content\":" + escapedPairJson + ",\"links\":[" + escapedPairJson + "]}")))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        Assert.True(fetch.IsSuccess);
        Assert.Equal(unicode, fetch.GetRawData()!.GetRawTitle());
        Assert.Equal(unicode, fetch.GetRawData()!.GetRawContent());
        Assert.Equal(unicode, Assert.Single(fetch.GetRawData()!.GetRawLinks()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("=")]
    [InlineData("abcDEF123-._~+/=")] // valid credential: cancellation still wins before any send
    public async Task CallerCancellation_AfterEveryCredentialAccessorOutcome_Propagates(string? credential)
    {
        using var caller = new CancellationTokenSource();
        var handler = FetchOk();
        var client = Create(Options(handler, accessor: () =>
        {
            caller.Cancel();
            return credential;
        }));
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.FetchAsync("https://page.example.test", caller.Token));
        Assert.Equal(caller.Token, thrown.CancellationToken);
        Assert.Equal(0, handler.SendCount);
    }

    [Fact]
    public async Task CallerCancellation_AfterThrowingAccessor_PropagatesWithoutSecret()
    {
        using var caller = new CancellationTokenSource();
        var handler = FetchOk();
        var client = Create(Options(handler, accessor: () =>
        {
            caller.Cancel();
            throw new InvalidOperationException(SecretSentinel);
        }));
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.FetchAsync("https://page.example.test", caller.Token));
        Assert.Equal(caller.Token, thrown.CancellationToken);
        Assert.Equal(0, handler.SendCount);
    }

    [Fact]
    public async Task TimerCallback_ContainsRegistrationAggregateFaults_AndStillDisposesTimer()
    {
        var clock = new ManualWebTimeProvider();
        var handler = new GatedWebHandler();
        var client = Create(Options(handler, timeProvider: clock));
        var call = client.FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        try
        {
            await handler.WaitForEntryAsync("timer callback containment");
            var timer = await clock.WaitForTimerAsync();
            // Register the throwing callback on the timer's CTS while it is still owned by production.
            var state = Assert.IsType<CancellationTokenSource>(timer.State);
            var throwingRegistrationCalls = 0;
            var selectedCallbackThrows = 0;
            state.Token.Register(() =>
            {
                throwingRegistrationCalls++;
                try
                {
                    throw new InvalidOperationException(SecretSentinel);
                }
                catch (InvalidOperationException)
                {
                    selectedCallbackThrows++; // independent observation at the actual throw boundary
                    throw;
                }
            });

            timer.Fire(); // Callback must not throw AggregateException back into the host.
            Assert.True(timer.Fired);
            Assert.Equal(1, throwingRegistrationCalls);
            Assert.Equal(1, selectedCallbackThrows); // removing only the throw must fail this row
            handler.ReleaseWithFallback(); // release after firing, then join the parked send
            var result = await call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            AssertFailure(result, WebToolErrorKind.Timeout);
            Assert.True(timer.Disposed);
        }
        finally
        {
            handler.ReleaseWithFallback();
            try { await call.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); }
            catch { }
        }
    }

    [Theory]
    [InlineData("request")]
    [InlineData("response")]
    [InlineData("content")]
    [InlineData("timer")]
    public async Task CleanupFault_DoesNotReplaceHttpFailure_AndOwnedResourcesAreReleased(string thrower)
    {
        var resources = new CleanupProbeResources();
        var clock = new FaultingCleanupTimeProvider();
        var handler = resources.CreateGatedHandler(HttpStatusCode.ServiceUnavailable);
        var client = Create(Options(handler, timeProvider: clock));
        var call = client.FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        try
        {
            await handler.WaitForEntryAsync("cleanup fault");
            resources.ArmCleanupFault(thrower);
            clock.ThrowOnTimerDispose = thrower == "timer";
            handler.ReleaseWith(HttpStatusCode.ServiceUnavailable);
            await resources.ResponseCreated.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            var result = await call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            AssertFailure(result, WebToolErrorKind.HttpFailure);
            AssertSafeMessage(result);
            Assert.Equal(1, resources.RequestDisposeCalls);
            var response = Assert.IsType<ThrowingResponse>(resources.Response);
            var content = Assert.IsType<ThrowingContent>(resources.Content);
            Assert.Equal(1, response.DisposeCalls);
            Assert.Equal(1, content.DisposeCalls);
            Assert.NotNull(resources.Stream);
            Assert.Equal(0, resources.Stream.DisposeCalls); // non-success never reads/disposes its body stream
            Assert.Equal(0, resources.Stream.DisposeFaults);
            Assert.Equal(1, clock.TimerDisposeCalls);
            var observedFaults = thrower switch
            {
                "request" => resources.RequestDisposeFaults,
                "response" => response.DisposeFaults,
                "content" => content.DisposeFaults,
                "timer" => clock.TimerDisposeFaults,
                _ => throw new ArgumentOutOfRangeException(nameof(thrower)),
            };
            Assert.Equal(1, observedFaults); // exact selected request/response/content/timer throw
        }
        finally
        {
            handler.ReleaseWithFallback();
            try { await call.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); }
            catch { }
        }
    }

    [Fact]
    public async Task CleanupFault_DoesNotReplaceSuccess_ThrowingBodyStreamIsDisposedOnce()
    {
        var resources = new CleanupProbeResources();
        var handler = resources.CreateGatedHandler(body: @"{""title"":""T""}");
        var client = Create(Options(handler));
        var call = client.FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        try
        {
            await handler.WaitForEntryAsync("successful stream cleanup");
            resources.ArmCleanupFault("stream");
            handler.ReleaseWith(HttpStatusCode.OK);
            await resources.ResponseCreated.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            var result = await call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.True(result.IsSuccess);
            Assert.Equal("T", result.GetRawData()!.GetRawTitle());
            Assert.Equal(1, resources.Stream!.DisposeCalls);
            Assert.Equal(1, resources.Stream.DisposeFaults);
            Assert.Equal(1, resources.Content!.DisposeCalls);
            Assert.Equal(1, resources.Response!.DisposeCalls);
        }
        finally
        {
            handler.ReleaseWithFallback();
            try { await call.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); }
            catch { }
        }
    }

    [Fact]
    public async Task CleanupFault_DoesNotReplaceCallerCancellation()
    {
        var clock = new FaultingCleanupTimeProvider();
        var body = new GatedValidBodyStream(Encoding.UTF8.GetBytes(@"{""title"":""T""}"));
        var handler = RecordingWebHandler.With(HttpStatusCode.OK, new StreamContent(body));
        using var caller = new CancellationTokenSource();
        var client = Create(Options(handler, timeProvider: clock));
        var call = client.FetchAsync("https://page.example.test", caller.Token);
        try
        {
            await body.WaitForCompletedReadAsync();
            clock.ThrowOnTimerDispose = true;
            caller.Cancel();
            body.ReleaseEof();
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Equal(caller.Token, thrown.CancellationToken);
            Assert.Equal(1, clock.TimerDisposeCalls);
            Assert.Equal(1, clock.TimerDisposeFaults);
        }
        finally
        {
            body.ReleaseEof();
            try { await call.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); }
            catch { }
        }
    }

    [Fact]
    public async Task CleanupFault_DoesNotReplaceSuccess()
    {
        var resources = new CleanupProbeResources();
        var handler = resources.CreateGatedHandler(body: @"{""title"":""T""}");
        var client = Create(Options(handler));
        var call = client.FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        try
        {
            await handler.WaitForEntryAsync("success cleanup");
            resources.ArmCleanupFault("response");
            handler.ReleaseWith(HttpStatusCode.OK);
            await resources.ResponseCreated.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            var result = await call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.True(result.IsSuccess);
            Assert.Equal("T", result.GetRawData()!.GetRawTitle());
            Assert.Equal(1, resources.Stream!.DisposeCalls);
            Assert.Equal(1, resources.Content!.DisposeCalls);
            Assert.Equal(1, resources.Response!.DisposeCalls);
            Assert.Equal(1, resources.Response.DisposeFaults);
            Assert.Equal(0, resources.Content!.DisposeFaults);
            Assert.Equal(0, resources.Stream!.DisposeFaults);
        }
        finally
        {
            handler.ReleaseWithFallback();
            try { await call.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); }
            catch { }
        }
    }
}
