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
            Assert.True(fixture.CallTerminal);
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
            Assert.True(fixture.CallTerminal);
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
            Assert.True(fixture.CallTerminal);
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
            await fixture.ClockReady.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await fixture.Clock!.TimerAvailable.Task.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await fixture.Timer!.NeverEnteredWaitReached.Task.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await fixture.CleanupAsync(); // starts only after the intended wait rendezvous
        }
        catch (Exception exception)
        {
            primaryFailure = exception;
        }
        finally
        {
            await fixture.CleanupAsync();
            Assert.Null(primaryFailure);
            Assert.Equal(fixture.CallerToken, fixture.ObservedCallerCancellation);
            Assert.Null(fixture.CleanupFailure);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.False(fixture.Timer!.DisposeEntered.Task.IsCompleted);
            Assert.True(fixture.ThreadJoined, "The asynchronous driver and its pump must both be joined.");
            Assert.True(fixture.ContextDisposed);
        }
    }

    [Fact]
    public async Task TimerDriver_CleanupBeforeTimerPublication_ReleasesLateTimerAndTerminallyJoinsCall()
    {
        var fixture = new TimerDriverFixture(pauseBeforeTimerPublication: true);
        Task? cleanup = null;
        Exception? primaryFailure = null;
        try
        {
            await fixture.ClockReady.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await fixture.Clock!.CreateTimerEntered.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await fixture.Clock!.CreateTimerWaitStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.False(fixture.Driver.IsCompleted);
            cleanup = fixture.CleanupAsync();
            await cleanup;
            Assert.Null(fixture.CleanupFailure);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted,
                $"Call={fixture.Call?.Status}; driver={fixture.Driver.Status}; cleanup={fixture.CleanupFailure}");
            Assert.True(fixture.Call!.IsCanceled); // cleanup cancelled the held production operation
            Assert.True(fixture.Driver.IsCanceled); // its cancellation is terminal, not a swallowed timeout
            Assert.NotNull(fixture.Timer);
            Assert.True(fixture.Timer.DisposalFinished);
            Assert.True(fixture.Timer.DisposalCompleted.Task.IsCompletedSuccessfully);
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
            if (cleanup is null) await fixture.CleanupAsync();
            else if (!cleanup.IsCompleted) await cleanup;
            if (primaryFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primaryFailure).Throw();
        }
    }

    [Fact]
    public async Task TimerDriver_HeldLateDisposal_JoinTimeoutIsFailureThenRescueTerminallyJoinsBothTasks()
    {
        var fixture = new TimerDriverFixture(pauseBeforeTimerPublication: true,
            deferLateDisposeUntilJoinTimeout: true);
        await fixture.ClockReady.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await fixture.Clock!.CreateTimerEntered.WaitAsync(
            TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await fixture.Clock!.CreateTimerWaitStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        await fixture.CleanupAsync();

        Assert.IsType<TimeoutException>(fixture.CleanupFailure);
        Assert.True(fixture.JoinTimeoutObserved,
            "The held-disposal control must actually reach the initial fetch-join timeout.");
        Assert.True(fixture.CallCompleted, "Only the rescued terminal fetch is marked observed.");
        Assert.True(fixture.CallTerminal, "Rescue must release disposal and join the actual fetch.");
        Assert.True(fixture.Call!.IsCompleted);
        Assert.True(fixture.Driver.IsCompleted);
        Assert.True(fixture.LateTimerReleaseObserved);
        Assert.True(fixture.Timer!.DisposalCompleted.Task.IsCompletedSuccessfully);
        Assert.True(fixture.ThreadJoined);
        Assert.True(fixture.ContextDisposed);
    }

    private sealed class TimerDriverFixture
    {
        private readonly SingleThreadContext _context = new();
        private readonly TaskCompletionSource<bool> _clockReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Task<WebToolResult<WebFetchData>>> _callReady =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _cleanupRequested =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal GatedDisposalTimeProvider? Clock { get; private set; }
        internal GatedDisposalTimer? Timer => Clock?.Timer;
        internal Task Driver { get; }
        internal Task ClockReady => _clockReady.Task;
        internal Task<WebToolResult<WebFetchData>>? Call { get; private set; }
        internal bool CallCompleted { get; private set; }
        internal bool JoinTimeoutObserved { get; private set; }
        internal bool CallTerminal => Call?.IsCompleted == true;
        internal CancellationToken CallerToken { get; }
        internal CancellationToken ObservedCallerCancellation { get; private set; }
        internal bool LateTimerReleaseObserved { get; private set; }
        internal Thread Thread { get; }
        internal bool ThreadJoined { get; private set; }
        internal Exception? CleanupFailure { get; private set; }
        internal bool ContextDisposed => _context.Disposed;

        internal TimerDriverFixture(
            bool useSynchronousDispose = false, bool neverEnterDispose = false,
            bool faultDriverAfterDispose = false, bool pauseBeforeTimerPublication = false,
            bool deferLateDisposeUntilJoinTimeout = false)
        {
            _context.DeferLateDisposeUntilJoinTimeout = deferLateDisposeUntilJoinTimeout;
            CallerToken = _context.CancellationToken;
            Thread = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(_context);
                Task driver;
                try
                {
                    driver = RunAsync(useSynchronousDispose, neverEnterDispose, faultDriverAfterDispose,
                        pauseBeforeTimerPublication, deferLateDisposeUntilJoinTimeout);
                }
                finally
                {
                    // Settle startup even if constructing/starting RunAsync itself faults.
                    _clockReady.TrySetResult(true);
                    _callReady.TrySetCanceled();
                }
                _context.Run(driver);
            })
            { IsBackground = true, Name = "web-timer-disposal-context" };
            Driver = _context.Driver;
            Thread.Start();
        }

        private async Task RunAsync(
            bool useSynchronousDispose, bool neverEnterDispose, bool faultDriverAfterDispose,
            bool pauseBeforeTimerPublication, bool deferLateDisposeUntilJoinTimeout)
        {
            try
            {
                // Publish the clock BEFORE starting production. Cleanup can now settle startup and
                // release a held CreateTimer without waiting on the as-yet-unreturned fetch task.
                Clock = new GatedDisposalTimeProvider(useSynchronousDispose, neverEnterDispose,
                    pauseBeforeTimerPublication);
                Clock.SetCleanupRelease(_cleanupRequested.Task);
                _clockReady.TrySetResult(true);
                var client = Create(Options(FetchOk("{\"title\":\"T\"}"), timeProvider: Clock));
                var call = client.FetchAsync("https://page.example.test", _context.CancellationToken);
                Call = call;
                _callReady.TrySetResult(call);
                var timer = Timer ?? throw new InvalidOperationException("Production did not create its deadline timer.");
                await timer.Registered.WaitAsync(_context.CancellationToken);
                if (pauseBeforeTimerPublication)
                {
                    await timer.DisposalCompleted.Task;
                    if (deferLateDisposeUntilJoinTimeout) return; // cleanup owns the late release
                    await ObserveCallAsync(call);
                    return;
                }
                if (neverEnterDispose)
                {
                    // Publish the intended wait before cleanup starts; cancellation of THIS token is
                    // the only accepted outcome, never an arbitrary exception from a broken driver.
                    timer.NeverEnteredWaitReached.TrySetResult(true);
                    try
                    {
                        await timer.DisposeEntered.Task.WaitAsync(_context.CancellationToken);
                    }
                    catch (OperationCanceledException exception)
                        when (exception.CancellationToken == _context.CancellationToken)
                    {
                        ObservedCallerCancellation = exception.CancellationToken;
                        var result = await call;
                        Assert.True(result.IsSuccess);
                        return;
                    }
                    throw new FormatException("Unreachable: the never-entered rendezvous was not cancelled.");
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
                await ObserveCallAsync(call);
            }
            finally
            {
                // No path may strand cleanup on an unpublished/faulted startup.
                _clockReady.TrySetResult(true);
                _callReady.TrySetCanceled();
            }
        }

        private static async Task ObserveCallAsync(Task<WebToolResult<WebFetchData>> call)
        {
            var result = await call;
            Assert.True(result.IsSuccess);
            Assert.Equal("T", result.GetRawData()!.GetRawTitle());
        }

        private Task? _cleanup;

        internal Task CleanupAsync()
        {
            // Exactly one operation owns cleanup even when a test fails before its primary await.
            return _cleanup ??= CleanupCoreAsync();
        }

        private async Task CleanupCoreAsync()
        {
            // Late publication and ordinary disposal have independent release gates. Releasing a
            // normal fixture's disposal is required; it is not an assertion that async disposal ran.
            if (Clock?.PauseBeforeTimerPublication != true) Timer?.ReleaseDispose();
            _cleanupRequested.TrySetResult(true); // the held CreateTimer gate observes this directly
            try { _context.Cancel(); }
            catch (Exception exception) { CleanupFailure ??= exception; }

            if (!_context.PumpUntilComplete(_clockReady.Task, TimeSpan.FromSeconds(2)))
                CleanupFailure ??= new TimeoutException("The timer driver startup was not settled.");
            if (Clock?.PauseBeforeTimerPublication == true)
            {
                // Do NOT await the production fetch here: it cannot return until CreateTimer returns.
                Clock.ReleaseCreateTimer();
                if (!_context.PumpUntilComplete(Clock.TimerPublished, TimeSpan.FromSeconds(2)))
                    CleanupFailure ??= new TimeoutException(
                        $"The late timer was not published (timer={Timer is not null}, call={Call?.Status}, driver={Driver.Status}).");
                if (Timer is null) CleanupFailure ??= new TimeoutException("The late timer is missing.");
                else
                {
                    if (!_context.PumpUntilComplete(Timer.DisposeEntered.Task, TimeSpan.FromSeconds(2)))
                        CleanupFailure ??= new TimeoutException("The late timer never entered disposal.");
                    // The first join below intentionally times out while this gate is held. Rescue
                    // then releases it and rejoins the REAL fetch and driver before context closure.
                    if (!_context.DeferLateDisposeUntilJoinTimeout) Timer.ReleaseDispose();
                }
            }
            if (Timer?.NeverEnteredWaitReached.Task.IsCompleted == true) Timer.ReleaseDispose();

            var call = Call;
            if (call is not null)
            {
                if (!_context.PumpUntilComplete(call, TimeSpan.FromSeconds(1)))
                {
                    // WaitAsync timing out is NOT terminal completion. Record it, retain the primary
                    // failure, release every late gate, and pump the actual operation to completion.
                    JoinTimeoutObserved = true;
                    CleanupFailure ??= new TimeoutException("The production fetch join timed out.");
                    Clock?.ReleaseCreateTimer();
                    Timer?.ReleaseDispose();
                    if (!_context.PumpUntilComplete(call, TimeSpan.FromSeconds(10)))
                        CleanupFailure = new TimeoutException("The production fetch remained pending after rescue.");
                }
                if (call.IsCompleted)
                {
                    CallCompleted = true;
                    try { await call; }
                    catch (OperationCanceledException) { }
                    catch (Exception exception) { CleanupFailure ??= exception; }
                }
            }
            else CleanupFailure ??= new TimeoutException("The production fetch was not published.");

            // Late disposal is always released, including after a startup or fetch-join timeout.
            Clock?.ReleaseCreateTimer();
            Timer?.ReleaseDispose();
            if (Clock?.PauseBeforeTimerPublication == true && Timer is not null)
            {
                if (!_context.PumpUntilComplete(Timer.DisposalCompleted.Task, TimeSpan.FromSeconds(2)))
                    CleanupFailure ??= new TimeoutException("The late timer disposal did not complete.");
                LateTimerReleaseObserved = Timer.DisposalFinished;
            }

            var driverObserved = _context.PumpUntilComplete(Driver, TimeSpan.FromSeconds(2));
            if (!driverObserved)
                CleanupFailure ??= new TimeoutException("The asynchronous timer driver did not complete.");
            if (driverObserved)
            {
                try { await Driver; }
                catch (OperationCanceledException) { }
                catch (Exception exception)
                {
                    CleanupFailure ??= exception; // preserve the primary timeout/fault
                }
            }

            // Driver completion alone is insufficient: context closure requires BOTH real operations.
            if (CallTerminal && driverObserved)
            {
                _context.CompleteAfter(Driver);
                ThreadJoined = Thread.Join(TimeSpan.FromSeconds(10));
                if (!ThreadJoined)
                    CleanupFailure ??= new TimeoutException("The timer context thread did not join.");
            }
            if (CallTerminal && driverObserved && ThreadJoined) _context.Dispose();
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
        bool pauseBeforeTimerPublication = false) : ManualWebTimeProvider
    {
        private readonly TaskCompletionSource<bool> _createTimerEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseCreateTimer =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _timerPublished =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private GatedDisposalTimer? _timer;
        internal TaskCompletionSource<bool> TimerAvailable { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool PauseBeforeTimerPublication => pauseBeforeTimerPublication;
        internal Task CreateTimerEntered => _createTimerEntered.Task;
        internal Task TimerPublished => _timerPublished.Task;
        internal TaskCompletionSource<bool> CreateTimerWaitStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal GatedDisposalTimer? Timer => Volatile.Read(ref _timer);
        internal void SetCleanupRelease(Task cleanupRequested) => _cleanupRequested = cleanupRequested;
        private Task? _cleanupRequested;
        internal void ReleaseCreateTimer() => _releaseCreateTimer.TrySetResult(true);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new GatedDisposalTimer(useSynchronousDispose, neverEnterDispose);
            Volatile.Write(ref _timer, timer);
            TimerAvailable.TrySetResult(true);
            timer.SignalRegistered();
            if (!pauseBeforeTimerPublication) return timer;
            _createTimerEntered.TrySetResult(true);
            CreateTimerWaitStarted.TrySetResult(true);
            // Cleanup signals independently of test mode; awaiting it here does NOT depend on the
            // as-yet-unreturned production fetch task.
            (_cleanupRequested ?? throw new InvalidOperationException("Cleanup release was not armed."))
                .GetAwaiter().GetResult();
            _releaseCreateTimer.Task.GetAwaiter().GetResult();
            _timerPublished.TrySetResult(true);
            return timer;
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
        internal TaskCompletionSource<bool> NeverEnteredWaitReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
            DisposalCompleted.TrySetResult(true); // real producer for the asynchronous completion signal
        }
    }

    private sealed class SingleThreadContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TaskCompletionSource<bool> _driver = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool DeferLateDisposeUntilJoinTimeout { get; set; }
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
