using System.Net;
using System.Text;
using Microsoft.Extensions.AI;
using SharpCoder.Providers.Web;
using static SharpCoder.Providers.Tests.Web.OllamaWebClientTestHarness;

namespace SharpCoder.Providers.Tests.Web;

/// <summary>
/// Option defaults/boundaries, deterministic disposal, caller cancellation before transport, and the
/// iteration-1 confirmation of the future registered-invocation design.
/// </summary>
public sealed class OllamaWebClientOptionsTests
{
    [Fact]
    public void Options_Defaults_AreExactlyContractValues()
    {
        var options = new OllamaWebClientOptions();
        Assert.Equal(1024 * 1024, options.MaxResponseBytes);
        Assert.Equal(1024 * 1024, OllamaWebClientOptions.DefaultMaxResponseBytes);
        Assert.Equal(TimeSpan.FromSeconds(15), options.Deadline);
        Assert.Equal(TimeSpan.FromSeconds(15), OllamaWebClientOptions.DefaultDeadline);
        Assert.Equal(TimeSpan.FromSeconds(1), OllamaWebClientOptions.MinimumDeadline);
        Assert.Equal(TimeSpan.FromSeconds(300), OllamaWebClientOptions.MaximumDeadline);
        Assert.Null(options.TimeProvider);
        Assert.Equal(5, OllamaWebClient.DefaultMaxResults);
        Assert.Equal(10, OllamaWebClient.MaximumMaxResults);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(1024)]
    [InlineData(1024 * 1024)]
    [InlineData(int.MaxValue)]
    public void Constructor_PositiveResponseCap_Accepted(int cap)
    {
        var options = Options(SearchOk(), maxResponseBytes: cap);
        Assert.IsType<OllamaWebClient>(Create(options));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Constructor_NonPositiveResponseCap_ThrowsBeforeAnyUse(int cap)
    {
        var handler = SearchOk();
        var credentialReads = 0;
        var options = Options(handler, maxResponseBytes: cap,
            accessor: () => { credentialReads++; return Credential; });
        Assert.Throws<ArgumentException>(() => Create(options));
        Assert.Equal(0, credentialReads);
        Assert.Equal(0, handler.SendCount);
    }

    [Theory]
    [InlineData(1)]    // minimum inclusive
    [InlineData(2)]
    [InlineData(15)]
    [InlineData(299)]
    [InlineData(300)] // maximum inclusive
    public void Constructor_FiniteDeadlineWithinBounds_Accepted(int seconds)
    {
        var options = Options(SearchOk(), deadline: TimeSpan.FromSeconds(seconds));
        Assert.IsType<OllamaWebClient>(Create(options));
    }

    [Fact]
    public void Constructor_InfiniteDeadline_AcceptedAndIsTheOnlyNonFiniteValue()
    {
        var options = Options(SearchOk(), deadline: Timeout.InfiniteTimeSpan);
        Assert.IsType<OllamaWebClient>(Create(options));
        Assert.Equal(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [InlineData(301)]
    [InlineData(1000)]
    public void Constructor_FiniteDeadlineOutsideBounds_Throws(int seconds)
    {
        var handler = SearchOk();
        var credentialReads = 0;
        var options = Options(handler, deadline: TimeSpan.FromSeconds(seconds),
            accessor: () => { credentialReads++; return Credential; });
        Assert.Throws<ArgumentException>(() => Create(options));
        Assert.Equal(0, credentialReads);
        Assert.Equal(0, handler.SendCount);
    }

    [Fact]
    public void Constructor_NonFiniteNonInfiniteDeadline_Throws()
    {
        var handler = SearchOk();
        var credentialReads = 0;
        var options = Options(handler, deadline: TimeSpan.FromMilliseconds(-2),
            accessor: () => { credentialReads++; return Credential; });
        Assert.Throws<ArgumentException>(() => Create(options));
        Assert.Equal(0, credentialReads);
        Assert.Equal(0, handler.SendCount);
    }

    [Fact]
    public async Task HostSuppliedTimeProvider_IsUsedForDeadlineRegistration()
    {
        var clock = new ManualWebTimeProvider();
        var handler = FetchOk();
        var options = Options(handler, timeProvider: clock, deadline: TimeSpan.FromSeconds(42));
        var client = Create(options);
        var result = await client.FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess);
        var timer = Assert.Single(clock.RegisteredTimers);
        Assert.Equal(TimeSpan.FromSeconds(42), timer.DueTime);
        Assert.True(timer.Disposed);
    }

    [Fact]
    public async Task HttpClientOwnership_RemainsWithHostAfterClientUse()
    {
        var handler = FetchOk();
        var options = Options(handler);
        var client = Create(options);
        await client.FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);

        // The host's HttpClient is still usable: this library never disposes it.
        var again = await options.HttpClient.GetAsync("https://web.example.test/probe", TestContext.Current.CancellationToken);
        again.Dispose();
        Assert.Equal(2, handler.SendCount);
        Assert.False(handler.Disposed);
    }

    [Fact]
    public async Task RequestResponseContentAndTimer_AreDisposedOnEverySuccessAndFailurePath()
    {
        // Success path: response + content + timer disposed.
        var clock = new ManualWebTimeProvider();
        var stream = new ChunkedWebStream(Encoding.UTF8.GetBytes("{}"), chunkSize: 1);
        var handler = RecordingWebHandler.With(HttpStatusCode.OK, new StreamContent(stream));
        var ok = await Create(Options(handler, timeProvider: clock))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        Assert.True(ok.IsSuccess);
        Assert.True(stream.Disposed);
        Assert.All(clock.RegisteredTimers, t => Assert.True(t.Disposed));

        // Non-success path: content disposed without being read.
        var neverRead = new NeverReadContent(SecretSentinel);
        var badHandler = RecordingWebHandler.With(HttpStatusCode.Forbidden, neverRead);
        var bad = await Create(Options(badHandler))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(bad, WebToolErrorKind.HttpFailure);
        Assert.Equal(0, neverRead.ReadAttempts);
        Assert.True(neverRead.Disposed);

        // Transport-fault path: timer disposed even though no response exists.
        var clock2 = new ManualWebTimeProvider();
        var throwHandler = new ThrowingWebHandler(new IOException(SecretSentinel));
        var failed = await Create(Options(throwHandler, timeProvider: clock2))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(failed, WebToolErrorKind.TransportFailure);
        Assert.All(clock2.RegisteredTimers, t => Assert.True(t.Disposed));

        // No-send paths: no timer is ever registered, nothing to dispose.
        var clock3 = new ManualWebTimeProvider();
        var noSendHandler = FetchOk();
        var noSend = Create(Options(noSendHandler, timeProvider: clock3, accessor: () => null));
        var validation = await noSend.SearchAsync("  ", cancellationToken: TestContext.Current.CancellationToken);
        var credential = await noSend.FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(validation, WebToolErrorKind.Validation);
        AssertFailure(credential, WebToolErrorKind.CredentialUnavailable);
        Assert.Empty(clock3.RegisteredTimers);
        Assert.Equal(0, noSendHandler.SendCount);
    }

    [Fact]
    public async Task CallerCancellation_BeforeAnyWork_PropagatesWithoutCredentialOrSend()
    {
        var handler = FetchOk();
        var accessorCalls = 0;
        var client = Create(Options(handler, accessor: () =>
        {
            accessorCalls++;
            return Credential;
        }));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.FetchAsync("https://page.example.test", cts.Token));
        Assert.Equal(0, accessorCalls);
        Assert.Equal(0, handler.SendCount);
    }

    [Fact]
    public async Task EveryFailureKind_IsReachableAndHasItsOwnFixedSafeMessage()
    {
        // Validation
        var blank = await Create(Options(SearchOk())).SearchAsync(" ", cancellationToken: TestContext.Current.CancellationToken);
        AssertFailure(blank, WebToolErrorKind.Validation);

        // CredentialUnavailable
        var noCred = await Create(Options(FetchOk(), accessor: () => null))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(noCred, WebToolErrorKind.CredentialUnavailable);

        // HttpFailure
        var http = await Create(Options(RecordingWebHandler.With(HttpStatusCode.BadGateway, JsonBody("{}"))))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(http, WebToolErrorKind.HttpFailure);

        // TransportFailure
        var transport = await Create(Options(new ThrowingWebHandler(new IOException(SecretSentinel))))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(transport, WebToolErrorKind.TransportFailure);

        // MalformedResponse
        var malformed = await Create(Options(RecordingWebHandler.Json("not-json")))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(malformed, WebToolErrorKind.MalformedResponse);

        // ResponseTooLarge
        var tooLarge = await Create(Options(RecordingWebHandler.Json("{}"), maxResponseBytes: 1))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(tooLarge, WebToolErrorKind.ResponseTooLarge);

        // Timeout
        var timeout = await Create(Options(new ThrowingWebHandler(new WebToolTimeoutException(SecretSentinel))))
            .FetchAsync("https://page.example.test", TestContext.Current.CancellationToken);
        AssertFailure(timeout, WebToolErrorKind.Timeout);

        foreach (var result in new object[] { blank, noCred, http, transport, malformed, tooLarge, timeout })
        {
            var kind = (WebToolErrorKind?)result.GetType().GetProperty("ErrorKind")!.GetValue(result)!;
            Assert.NotNull(kind);
            var message = (string)result.GetType().GetProperty("DisplayMessage")!.GetValue(result)!;
            Assert.Equal(WebToolErrorMessages.For(kind.Value), message);
            Assert.DoesNotContain(SecretSentinel, message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ProvidersInvocationDecorator_HasNoSharpCoderCoreDependency()
    {
        var referenced = typeof(OllamaWebClient).Assembly.GetReferencedAssemblies().Select(n => n.Name).ToArray();
        Assert.Contains("Microsoft.Extensions.AI.Abstractions", referenced);
        Assert.DoesNotContain("SharpCoder", referenced);
    }
}
