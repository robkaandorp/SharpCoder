using System.Collections.Concurrent;
using System.Net;
using SharpCoder.Providers.Web;
using static SharpCoder.Providers.Tests.Web.OllamaWebClientTestHarness;

namespace SharpCoder.Providers.Tests.Web;

/// <summary>Iteration-3 transport regressions: asynchronous cleanup and exact deadline arithmetic.</summary>
public sealed class Iteration3TransportRepairTests
{
    [Theory]
    [InlineData(1_000_000_000, 1_000, 999_999_999, false)] // one nanosecond before a one-second deadline
    [InlineData(1_000_000_000, 1_000, 1_000_000_000, true)]
    [InlineData(1_000_000_000, 1_000, 1_000_000_001, true)]
    [InlineData(9_007_199_254_740_993, 1_000, 9_007_199_254_740_992, false)] // 2^53 + 1: no double rounding
    [InlineData(9_007_199_254_740_993, 1_000, 9_007_199_254_740_993, true)]
    [InlineData(3, 1_500, 4, false)] // 1.5 seconds at 3 Hz: no integer truncation
    [InlineData(3, 1_500, 5, true)]
    public async Task Deadline_ImmediatelyBeforeAtAndAfter_UsesUnroundedElapsedDuration(
        long frequency, int milliseconds, long elapsedTimestamps, bool expires)
    {
        await using var window = await NanosecondWindow.StartAsync(frequency, TimeSpan.FromMilliseconds(milliseconds));
        await window.Handler.WaitForEntryAsync("nanosecond deadline");
        await window.Clock.WaitForTimerAsync();
        window.Clock.AdvanceTimestamps(elapsedTimestamps);
        window.Handler.CompleteWithJson("{}");
        var result = await window.Call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        if (expires) AssertFailure(result, WebToolErrorKind.Timeout);
        else Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task TimerDisposeAsync_OnSingleThreadContext_CompletesWithoutContinuationPump()
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new SingleThreadContext();
        GatedDisposalTimeProvider? clock = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            RunAsync(context, completion, provider => clock = provider);
            context.Run();
        })
        { IsBackground = true, Name = "web-timer-disposal-context" };
        thread.Start();
        try
        {
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        }
        finally
        {
            // A sync-over-async mutant leaves RunAsync awaiting DisposeEntered on the context queue;
            // process that diagnostic callback so it can release the gate and terminate cleanly.
            if (!completion.Task.IsCompleted)
            {
                context.RunOne(TimeSpan.FromSeconds(1));
                clock?.Timer?.ReleaseDispose();
                await completion.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                Assert.Fail("Timer disposal blocked the caller's synchronization context.");
            }
            context.Complete();
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "The timer-disposal worker must be joined.");
            context.Dispose();
        }
    }

    private static async void RunAsync(
        SingleThreadContext context,
        TaskCompletionSource<bool> completion,
        Action<GatedDisposalTimeProvider> captureClock)
    {
        GatedDisposalTimeProvider? clock = null;
        try
        {
            clock = new GatedDisposalTimeProvider();
            captureClock(clock);
            var client = Create(Options(FetchOk("{\"title\":\"T\"}"), timeProvider: clock));
            var call = client.FetchAsync("https://page.example.test", context.CancellationToken);
            var timer = clock.Timer ?? throw new InvalidOperationException("Production did not create its deadline timer.");
            await timer.Registered.WaitAsync(context.CancellationToken);
            await timer.DisposeEntered.Task.WaitAsync(context.CancellationToken);
            Assert.False(call.IsCompleted);
            timer.ReleaseDispose();
            var result = await call.WaitAsync(context.CancellationToken);
            Assert.True(result.IsSuccess);
            Assert.Equal("T", result.GetRawData()!.GetRawTitle());
            Assert.True(timer.DisposalFinished);
            completion.TrySetResult(true);
        }
        catch (Exception exception)
        {
            clock?.Timer?.ReleaseDispose();
            completion.TrySetException(exception);
        }
        finally
        {
            context.Complete();
        }
    }

    private sealed class NanosecondWindow : IAsyncDisposable
    {
        internal ManualWebTimeProvider Clock { get; } = new();
        internal GatedWebHandler Handler { get; } = new();
        internal CancellationTokenSource Caller { get; } = new();
        internal Task<WebToolResult<WebFetchData>> Call { get; private set; } = null!;

        internal static async Task<NanosecondWindow> StartAsync(long frequency, TimeSpan deadline)
        {
            var window = new NanosecondWindow();
            try
            {
                window.Clock.SetTimestampFrequency(frequency);
                var client = Create(Options(window.Handler, timeProvider: window.Clock, deadline: deadline));
                window.Call = client.FetchAsync("https://page.example.test", window.Caller.Token);
                await window.Handler.WaitForEntryAsync("nanosecond deadline setup");
                return window;
            }
            catch
            {
                await window.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Handler.ReleaseWithFallback();
            Caller.Cancel();
            try { await Call.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); }
            catch { }
            Caller.Dispose();
        }
    }

    private sealed class GatedDisposalTimeProvider : ManualWebTimeProvider
    {
        internal GatedDisposalTimer? Timer { get; private set; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Timer = new GatedDisposalTimer();
            Timer.SignalRegistered();
            return Timer;
        }
    }

    private sealed class GatedDisposalTimer : ITimer
    {
        private readonly TaskCompletionSource<bool> _registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> DisposeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool DisposalFinished { get; private set; }
        internal void SignalRegistered() => _registered.TrySetResult(true);
        internal Task Registered => _registered.Task;
        internal void ReleaseDispose() => _release.TrySetResult(true);
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => new(WaitAsync());
        private async Task WaitAsync()
        {
            DisposeEntered.TrySetResult(true);
            await _release.Task; // captures the test's single-thread synchronization context
            DisposalFinished = true;
        }
    }

    private sealed class SingleThreadContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        internal CancellationToken CancellationToken => TestContext.Current.CancellationToken;
        public override void Post(SendOrPostCallback callback, object? state) => _queue.Add((callback, state));
        internal void Run()
        {
            foreach (var work in _queue.GetConsumingEnumerable()) work.Callback(work.State);
        }
        internal void RunOne(TimeSpan budget)
        {
            if (_queue.TryTake(out var work, budget)) work.Callback(work.State);
        }
        internal void Complete() => _queue.CompleteAdding();
        internal void Dispose() => _queue.Dispose();
    }
}
