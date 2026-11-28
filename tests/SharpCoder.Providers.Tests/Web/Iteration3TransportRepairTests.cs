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

    [Theory]
    [InlineData(-1, false)] // 256 seconds at 2^55 Hz, one timestamp before the deadline
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task Deadline_SignedTimestampCrossing_WidensBeforeSubtraction(
        long boundaryOffset, bool expires)
    {
        var elapsedTimestamps = (1L << 63) + boundaryOffset; // 256 * 2^55 == 2^63
        await using var window = await NanosecondWindow.StartAsync(
            1L << 55, TimeSpan.FromSeconds(256), started: -(1L << 62));
        await window.Handler.WaitForEntryAsync("signed timestamp crossing");
        var timer = await window.Clock.WaitForTimerAsync();
        Assert.Equal(TimeSpan.FromSeconds(256), timer.DueTime);
        window.Clock.AdvanceTimestamps(elapsedTimestamps);
        Assert.Equal((1L << 62) + boundaryOffset, window.Clock.GetTimestamp());
        window.Handler.CompleteWithJson("{}");
        var result = await window.Call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        if (expires) AssertFailure(result, WebToolErrorKind.Timeout);
        else Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task TimerDisposeAsync_OnSingleThreadContext_CompletesWithoutContinuationPump()
    {
        var fixture = new TimerDriverFixture();
        Exception? primaryFailure = null;
        try
        {
            await fixture.Driver.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        }
        catch (Exception exception)
        {
            primaryFailure = exception;
        }
        finally
        {
            await fixture.CleanupAsync();
            if (primaryFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primaryFailure).Throw();
            Assert.Null(fixture.CleanupFailure);
            Assert.True(fixture.ThreadJoined, "The timer-disposal pump must be joined.");
            Assert.True(fixture.Timer!.DisposalFinished);
        }
    }

    [Fact]
    public async Task TimerDriver_SynchronousDisposeSubstitution_ReleasesAndJoinsBeforeDisposeEntered()
    {
        var fixture = new TimerDriverFixture(useSynchronousDispose: true);
        Exception? primaryFailure = null;
        try
        {
            await fixture.Driver.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        }
        catch (Exception exception)
        {
            primaryFailure = exception;
        }
        finally
        {
            await fixture.CleanupAsync();
            if (primaryFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primaryFailure).Throw();
            Assert.Null(fixture.CleanupFailure);
            Assert.True(fixture.ThreadJoined, "The timer-disposal pump must be joined.");
            Assert.False(fixture.Timer!.DisposeEntered.Task.IsCompleted);
        }
    }

    [Fact]
    public async Task TimerDriver_Fault_IsObservedByCleanupWithoutBlockingContextClosure()
    {
        var fixture = new TimerDriverFixture(faultDriverAfterDispose: true);
        Exception? primaryFailure = null;
        try
        {
            await fixture.Driver.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        }
        catch (Exception exception)
        {
            primaryFailure = exception;
        }
        finally
        {
            await fixture.CleanupAsync();
            var cleanup = Assert.IsType<InvalidOperationException>(fixture.CleanupFailure);
            Assert.Equal("Injected timer driver failure", cleanup.Message);
            Assert.True(fixture.ThreadJoined);
            Assert.True(fixture.ContextDisposed);
        }
    }

    [Fact]
    public async Task TimerDriver_NeverEnteredAsyncDispose_IsReleasedJoinedWithoutDisposingContextEarly()
    {
        var fixture = new TimerDriverFixture(neverEnterDispose: true);
        Exception? primaryFailure = null;
        try
        {
            await fixture.Driver.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        }
        catch (Exception exception)
        {
            primaryFailure = exception;
        }
        finally
        {
            await fixture.CleanupAsync();
            Assert.NotNull(primaryFailure); // the never-entered rendezvous must fail, not time out
            Assert.False(fixture.Timer!.DisposeEntered.Task.IsCompleted);
            Assert.True(fixture.ThreadJoined, "The asynchronous driver and its pump must both be joined.");
            Assert.True(fixture.ContextDisposed);
        }
    }

    [Fact]
    public async Task TimerDriver_CleanupBeforeTimerPublication_ReleasesLateTimerAndTerminallyJoinsCall()
    {
        var fixture = new TimerDriverFixture(pauseBeforeTimerPublication: true);
        Exception? primaryFailure = null;
        try
        {
            await fixture.Clock!.CreateTimerEntered.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.False(fixture.Driver.IsCompleted);
            var cleanup = fixture.CleanupAsync();
            Assert.True(cleanup.IsCompletedSuccessfully,
                "Cleanup must release the held CreateTimer before awaiting production completion.");
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.Driver.IsCompletedSuccessfully);
            Assert.NotNull(fixture.Timer);
            Assert.True(fixture.Timer.DisposalFinished);
            Assert.True(fixture.LateTimerReleaseObserved);
            Assert.True(fixture.ThreadJoined);
            Assert.True(fixture.ContextDisposed);
        }
        catch (Exception exception)
        {
            primaryFailure = exception;
        }
        finally
        {
            fixture.Clock?.ReleaseCreateTimer();
            if (!fixture.ContextDisposed) await fixture.CleanupAsync();
            if (primaryFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primaryFailure).Throw();
        }
    }

    private sealed class TimerDriverFixture
    {
        private readonly SingleThreadContext _context = new();
        private readonly TaskCompletionSource<bool> _clockReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Task<WebToolResult<WebFetchData>>> _callReady =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal GatedDisposalTimeProvider? Clock { get; private set; }
        internal GatedDisposalTimer? Timer => Clock?.Timer;
        internal Task Driver { get; }
        internal bool CallCompleted { get; private set; }
        internal bool LateTimerReleaseObserved { get; private set; }
        internal Thread Thread { get; }
        internal bool ThreadJoined { get; private set; }
        internal Exception? CleanupFailure { get; private set; }
        internal bool ContextDisposed => _context.Disposed;

        internal TimerDriverFixture(
            bool useSynchronousDispose = false, bool neverEnterDispose = false,
            bool faultDriverAfterDispose = false, bool pauseBeforeTimerPublication = false)
        {
            Thread = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(_context);
                var driver = RunAsync(useSynchronousDispose, neverEnterDispose, faultDriverAfterDispose,
                    pauseBeforeTimerPublication);
                _context.Run(driver);
            })
            { IsBackground = true, Name = "web-timer-disposal-context" };
            Driver = _context.Driver;
            Thread.Start();
        }

        private async Task RunAsync(
            bool useSynchronousDispose, bool neverEnterDispose, bool faultDriverAfterDispose = false,
            bool pauseBeforeTimerPublication = false)
        {
            Clock = new GatedDisposalTimeProvider(useSynchronousDispose, neverEnterDispose,
                pauseBeforeTimerPublication, _callReady);
            _clockReady.TrySetResult(true);
            var client = Create(Options(FetchOk("{\"title\":\"T\"}"), timeProvider: Clock));
            var call = client.FetchAsync("https://page.example.test", _context.CancellationToken);
            Clock.CaptureCall(call);
            _callReady.TrySetResult(call);
            var timer = Timer ?? throw new InvalidOperationException("Production did not create its deadline timer.");
            await timer.Registered.WaitAsync(_context.CancellationToken);
            if (pauseBeforeTimerPublication) return; // cleanup owns the late timer disposal observation
            if (neverEnterDispose)
            {
                // Stay at the old shape's pending rendezvous until cleanup cancellation. A join-only
                // fixture would strand this driver and close its context while it was still live.
                await timer.DisposeEntered.Task.WaitAsync(_context.CancellationToken);
                throw new InvalidOperationException("Unreachable: cleanup must cancel the pending rendezvous.");
            }
            var enteredOrCompleted = await Task.WhenAny(timer.DisposeEntered.Task, call);
            if (useSynchronousDispose)
            {
                Assert.Same(call, enteredOrCompleted);
                Assert.False(timer.DisposeEntered.Task.IsCompleted);
            }
            else if (faultDriverAfterDispose)
            {
                Assert.Same(timer.DisposeEntered.Task, enteredOrCompleted);
                Assert.False(call.IsCompleted);
                timer.ReleaseDispose();
                throw new InvalidOperationException("Injected timer driver failure");
            }
            else
            {
                Assert.Same(timer.DisposeEntered.Task, enteredOrCompleted);
                Assert.False(call.IsCompleted);
            }
            timer.ReleaseDispose();
            var result = await call.WaitAsync(_context.CancellationToken);
            Assert.True(result.IsSuccess);
            Assert.Equal("T", result.GetRawData()!.GetRawTitle());
            Assert.True(timer.DisposalFinished || useSynchronousDispose);
        }

        internal async Task CleanupAsync()
        {
            // Release first: neither async disposal nor a synchronous-Dispose substitution may be
            // required to enter before cleanup can make progress. Cancellation releases every wait.
            Timer?.ReleaseDispose();
            _context.Cancel();
            try
            {
                if (!_clockReady.Task.IsCompleted)
                    await _clockReady.Task.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
                if (Clock?.PauseBeforeTimerPublication == true)
                {
                    // Release startup before awaiting the cancelled fetch. Publication then exposes
                    // the timer whose asynchronous disposal must also be released and observed.
                    Clock.ReleaseCreateTimer();
                    _context.PumpUntilComplete(Clock.TimerPublished, TimeSpan.FromSeconds(2));
                    if (Timer is null) throw new TimeoutException("The late timer was not published.");
                    Timer.ReleaseDispose();
                    LateTimerReleaseObserved = true;
                    if (!_context.PumpUntilComplete(Timer.DisposeEntered.Task, TimeSpan.FromSeconds(2)))
                        throw new TimeoutException("The late timer never entered disposal.");
                    Timer.ReleaseDispose();
                    if (!_context.PumpUntilComplete(Timer.DisposalCompleted.Task, TimeSpan.FromSeconds(2)))
                        throw new TimeoutException("The late timer disposal did not complete.");
                }
                if (_callReady.Task.IsCompletedSuccessfully)
                {
                    try
                    {
                        await _callReady.Task.Result.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                        CallCompleted = true;
                    }
                    catch (OperationCanceledException)
                    {
                        CallCompleted = true; // observed terminal caller cancellation
                    }
                    catch (Exception exception)
                    {
                        CallCompleted = true;
                        CleanupFailure ??= exception;
                    }
                }
            }
            catch (Exception exception)
            {
                CleanupFailure = exception;
            }
            var driverObserved = _context.PumpUntilComplete(Driver, TimeSpan.FromSeconds(2));
            if (!driverObserved)
                CleanupFailure ??= new TimeoutException("The asynchronous timer driver did not complete.");
            if (driverObserved)
            {
                try { await Driver; }
                catch (Exception exception)
                {
                    CleanupFailure ??= exception; // record the driver fault; the test rethrows any primary first
                }
                _context.CompleteAfter(Driver);
                ThreadJoined = Thread.Join(TimeSpan.FromSeconds(10));
                if (!ThreadJoined)
                    CleanupFailure ??= new TimeoutException("The timer context thread did not join.");
            }
            if (driverObserved && ThreadJoined) _context.Dispose();
        }
    }

    private sealed class NanosecondWindow : IAsyncDisposable
    {
        internal ManualWebTimeProvider Clock { get; } = new();
        internal GatedWebHandler Handler { get; } = new();
        internal CancellationTokenSource Caller { get; } = new();
        internal Task<WebToolResult<WebFetchData>> Call { get; private set; } = null!;

        internal static async Task<NanosecondWindow> StartAsync(
            long frequency, TimeSpan deadline, long? started = null)
        {
            var window = new NanosecondWindow();
            try
            {
                window.Clock.SetTimestampFrequency(frequency);
                if (started is not null) window.Clock.SetTimestamp(started.Value);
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

    private sealed class GatedDisposalTimeProvider(
        bool useSynchronousDispose = false, bool neverEnterDispose = false,
        bool pauseBeforeTimerPublication = false,
        TaskCompletionSource<Task<WebToolResult<WebFetchData>>>? callReady = null) : ManualWebTimeProvider
    {
        private readonly TaskCompletionSource<bool> _createTimerEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseCreateTimer =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _timerPublished =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<WebToolResult<WebFetchData>>? _pendingCall;
        internal bool PauseBeforeTimerPublication => pauseBeforeTimerPublication;
        internal Task CreateTimerEntered => _createTimerEntered.Task;
        internal Task TimerPublished => _timerPublished.Task;
        internal GatedDisposalTimer? Timer { get; private set; }
        internal void CaptureCall(Task<WebToolResult<WebFetchData>> call) => _pendingCall = call;
        internal void ReleaseCreateTimer() => _releaseCreateTimer.TrySetResult(true);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new GatedDisposalTimer(useSynchronousDispose, neverEnterDispose);
            timer.SignalRegistered();
            if (!pauseBeforeTimerPublication)
            {
                Timer = timer;
                return Timer;
            }
            _createTimerEntered.TrySetResult(true);
            _releaseCreateTimer.Task.GetAwaiter().GetResult();
            Timer = timer;
            callReady?.TrySetResult(_pendingCall ??
                throw new InvalidOperationException("The production call was not captured before CreateTimer."));
            _timerPublished.TrySetResult(true);
            return Timer;
        }
    }

    private sealed class GatedDisposalTimer(
        bool useSynchronousDispose = false, bool neverEnterDispose = false) : ITimer
    {
        private readonly TaskCompletionSource<bool> _registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _neverDisposed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> DisposeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> DisposalCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool DisposalFinished { get; private set; }
        internal void SignalRegistered() => _registered.TrySetResult(true);
        internal Task Registered => _registered.Task;
        internal void ReleaseDispose()
        {
            _release.TrySetResult(true);
            _neverDisposed.TrySetResult(true);
        }
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose()
        {
            DisposeEntered.TrySetResult(true);
            if (useSynchronousDispose) _release.TrySetResult(true);
        }
        public ValueTask DisposeAsync() => neverEnterDispose
            ? new ValueTask(_neverDisposed.Task)
            : useSynchronousDispose ? ValueTask.CompletedTask : new ValueTask(WaitAsync());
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
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TaskCompletionSource<bool> _driver = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Driver => _driver.Task;
        internal bool Disposed { get; private set; }
        internal CancellationToken CancellationToken => _cancellation.Token;
        internal void Cancel() => _cancellation.Cancel();
        public override void Post(SendOrPostCallback callback, object? state) => _queue.Add((callback, state));
        internal bool PumpUntilComplete(Task driver, TimeSpan budget)
        {
            var deadline = DateTime.UtcNow + budget;
            while (!driver.IsCompleted && DateTime.UtcNow < deadline)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                if (_queue.TryTake(out var work, remaining)) work.Callback(work.State);
            }
            return driver.IsCompleted;
        }
        internal void Run(Task driver)
        {
            _ = driver.ContinueWith(task =>
            {
                if (task.Exception is not null) _driver.TrySetException(task.Exception.GetBaseException());
                else if (task.IsCanceled) _driver.TrySetCanceled();
                else _driver.TrySetResult(true);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            foreach (var work in _queue.GetConsumingEnumerable()) work.Callback(work.State);
        }
        internal void CompleteAfter(Task driver)
        {
            _ = driver.ContinueWith(_ => _queue.CompleteAdding(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        internal void Dispose()
        {
            _queue.Dispose();
            _cancellation.Dispose();
            Disposed = true;
        }
    }
}
