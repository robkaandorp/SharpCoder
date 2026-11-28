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
    public Task TimerDisposeAsync_OnSingleThreadContext_CompletesWithoutContinuationPump() =>
        RunDriverControlAsync(new TimerDriverFixture(), async fixture =>
        {
            await fixture.Driver.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        }, fixture =>
        {
            Assert.Null(fixture.CleanupFailure);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.ThreadJoined);
            Assert.True(fixture.Timer!.DisposalFinished);
        });

    [Fact]
    public Task TimerDriver_SynchronousDisposeSubstitution_ReleasesAndJoinsBeforeDisposeEntered() =>
        RunDriverControlAsync(new TimerDriverFixture(useSynchronousDispose: true), async fixture =>
        {
            await fixture.Driver.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        }, fixture =>
        {
            Assert.Null(fixture.CleanupFailure);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.ThreadJoined);
            Assert.False(fixture.Timer!.DisposeEntered.Task.IsCompleted);
        });

    [Fact]
    public Task TimerDriver_Fault_IsObservedByCleanupWithoutBlockingContextClosure() =>
        RunDriverControlAsync(new TimerDriverFixture(faultDriverAfterDispose: true), async fixture =>
        {
            // This is the primary assertion, not merely an exception captured for cleanup to swallow.
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Driver.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
            Assert.Equal("Injected timer driver failure", failure.Message);
        }, fixture =>
        {
            var cleanup = Assert.IsType<InvalidOperationException>(fixture.CleanupFailure);
            Assert.Equal("Injected timer driver failure", cleanup.Message);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.ThreadJoined);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public Task TimerDriver_HeldInjectedFault_PrimaryWaitTimesOutAndCleanupPreservesFirstFailure() =>
        RunDriverControlAsync(new TimerDriverFixture(faultDriverAfterDispose: true,
            holdInjectedDriverFaultUntilCleanup: true), async fixture =>
        {
            await fixture.ClockReady.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await fixture.Clock!.TimerAvailable.Task.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            var timeout = await Assert.ThrowsAsync<TimeoutException>(() =>
                fixture.Driver.WaitAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken));
            fixture.RecordObservedPrimary(new TimeoutException("Primary driver wait timed out before cleanup.", timeout));
        }, fixture =>
        {
            var primary = Assert.IsType<TimeoutException>(fixture.CleanupFailure);
            Assert.Equal("Primary driver wait timed out before cleanup.", primary.Message);
            Assert.IsType<TimeoutException>(primary.InnerException);
            var secondary = Assert.IsType<InvalidOperationException>(fixture.SecondaryCleanupFailure);
            Assert.Equal("Injected timer driver failure", secondary.Message);
            Assert.True(fixture.Driver.IsFaulted);
            Assert.True(fixture.ThreadJoined);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public Task TimerDriver_NeverEnteredAsyncDispose_IsReleasedJoinedWithoutDisposingContextEarly() =>
        RunDriverControlAsync(new TimerDriverFixture(neverEnterDispose: true), async fixture =>
        {
            await fixture.ClockReady.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await fixture.Clock!.TimerAvailable.Task.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await fixture.Timer!.NeverEnteredWaitReached.Task.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await fixture.CleanupAsync();
        }, AssertNeverEnteredSuccess);

    [Fact]
    public Task TimerDriver_CleanupBeforeTimerPublication_ReleasesLateTimerAndTerminallyJoinsCall() =>
        RunDriverControlAsync(new TimerDriverFixture(pauseBeforeTimerPublication: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            Assert.Null(fixture.Timer); // cleanup starts BEFORE the timer reference is published
            Assert.False(fixture.Clock!.TimerAvailable.Task.IsCompleted);
            Assert.False(fixture.Clock.TimerRegistered.Task.IsCompleted);
            Assert.False(fixture.Driver.IsCompleted);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            Assert.Null(fixture.CleanupFailure);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.True(fixture.Call!.IsCanceled);
            Assert.True(fixture.Driver.IsCanceled);
            Assert.Same(fixture.LateCreatedTimer, fixture.Timer);
            Assert.True(fixture.Timer!.DisposalFinished);
            Assert.True(fixture.Timer.DisposalCompleted.Task.IsCompletedSuccessfully);
            Assert.True(fixture.LateTimerReleaseObserved);
            Assert.True(fixture.ThreadJoined);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public Task TimerDriver_HeldLateDisposal_JoinTimeoutIsFailureThenRescueTerminallyJoinsBothTasks() =>
        RunDriverControlAsync(new TimerDriverFixture(pauseBeforeTimerPublication: true,
            deferLateDisposeUntilJoinTimeout: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            Assert.Null(fixture.Timer);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            Assert.IsType<TimeoutException>(fixture.CleanupFailure);
            Assert.True(fixture.JoinTimeoutObserved);
            Assert.True(fixture.CallCompleted); // only the rescued terminal fetch is marked observed
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.Same(fixture.LateCreatedTimer, fixture.Timer);
            Assert.True(fixture.LateTimerReleaseObserved);
            Assert.True(fixture.Timer!.DisposalCompleted.Task.IsCompletedSuccessfully);
            Assert.True(fixture.ThreadJoined);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public Task TimerDriver_HeldImmediatelyBeforeCallAssignment_StartupOutcomeStillPublishesFetch() =>
        RunDriverControlAsync(new TimerDriverFixture(pauseBeforeTimerPublication: true,
            holdBeforeCallAssignment: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            Assert.Null(fixture.Timer);
            Assert.False(fixture.Driver.IsCompleted);
            var cleanup = fixture.CleanupAsync();
            Assert.True(cleanup.IsCompleted);
            Assert.True(fixture.HeldBeforeCallAssignmentObserved);
            fixture.PumpUntil(fixture.BeforeCallAssignmentEntered, TimeSpan.FromSeconds(2));
            await cleanup;
        }, fixture =>
        {
            Assert.Null(fixture.CleanupFailure);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.False(fixture.UnpublishedFetchObserved);
            Assert.True(fixture.CleanupWasRequestedAtCallAssignmentHold);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.True(fixture.ThreadJoined);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public Task TimerDriver_PreFetchStartupFault_IsFirstFailureAndClosesOnlyAfterDriverJoin() =>
        RunDriverControlAsync(new TimerDriverFixture(faultBeforeFetch: true), async fixture =>
        {
            await fixture.ClockReady.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            var failure = Assert.IsType<InvalidOperationException>(fixture.CleanupFailure);
            Assert.Equal("Injected pre-fetch startup failure", failure.Message);
            Assert.True(fixture.NoCallStartupObserved);
            Assert.Null(fixture.Call);
            Assert.True(fixture.Driver.IsFaulted);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.Null(fixture.PumpThreadFailure);
            Assert.True(fixture.ThreadJoined);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public Task TimerDriver_SetupWaitFault_IsPreservedWhileUnconditionalCleanupJoinsEverything() =>
        RunDriverControlAsync(new TimerDriverFixture(pauseBeforeTimerPublication: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            throw new SetupWaitException("Injected setup wait failure");
        }, fixture =>
        {
            Assert.Null(fixture.CleanupFailure);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.True(fixture.ThreadJoined);
            Assert.True(fixture.ContextDisposed);
        }, expectedPrimary: typeof(SetupWaitException), expectedPrimaryMessage: "Injected setup wait failure");

    [Fact]
    public Task TimerDriver_JoinTimeoutThenDriverFault_PreservesFirstFailureAndRecordsRescueSeparately() =>
        RunDriverControlAsync(new TimerDriverFixture(pauseBeforeTimerPublication: true,
            deferLateDisposeUntilJoinTimeout: true, faultPausedDriverAfterDisposal: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            Assert.True(fixture.JoinTimeoutObserved);
            Assert.IsType<TimeoutException>(fixture.CleanupFailure);
            var secondary = Assert.IsType<InvalidOperationException>(fixture.SecondaryCleanupFailure);
            Assert.Equal("Injected paused driver failure", secondary.Message);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsFaulted);
            Assert.True(fixture.ThreadJoined);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public async Task TimerDriver_NeverEnteredLateUnrelatedCancellation_IsRejectedBySuccessOracle()
    {
        var rejected = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunDriverControlAsync(new TimerDriverFixture(neverEnterDispose: true,
                faultAfterNeverEnteredRendezvous: true), async fixture =>
            {
                await fixture.ClockReady.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                await fixture.Clock!.TimerAvailable.Task.WaitAsync(
                    TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                await fixture.Timer!.NeverEnteredWaitReached.Task.WaitAsync(
                    TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                await fixture.CleanupAsync();
            }, AssertNeverEnteredSuccess));
        Assert.Contains("RanToCompletion", rejected.Message, StringComparison.Ordinal);
    }

    private static void AssertNeverEnteredSuccess(TimerDriverFixture fixture)
    {
        Assert.Equal(fixture.CallerToken, fixture.ObservedCallerCancellation);
        Assert.True(fixture.CallCompleted);
        Assert.Equal(TaskStatus.RanToCompletion, fixture.Driver.Status);
        Assert.Equal(TaskStatus.RanToCompletion, fixture.Call!.Status);
        Assert.Null(fixture.CleanupFailure);
        Assert.Null(fixture.SecondaryCleanupFailure);
        Assert.False(fixture.Timer!.DisposeEntered.Task.IsCompleted);
        Assert.True(fixture.ThreadJoined);
        Assert.True(fixture.ContextDisposed);
    }

    private static async Task AwaitLateCreateEntryAsync(TimerDriverFixture fixture)
    {
        await fixture.ClockReady.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await fixture.Clock!.CreateTimerEntered.WaitAsync(
            TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await fixture.Clock.CreateTimerWaitStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    private static async Task RunDriverControlAsync(
        TimerDriverFixture fixture, Func<TimerDriverFixture, Task> setupAndAct,
        Action<TimerDriverFixture> assert, Type? expectedPrimary = null, string? expectedPrimaryMessage = null)
    {
        Exception? primary = null;
        try
        {
            await setupAndAct(fixture);
        }
        catch (Exception exception)
        {
            primary = exception;
        }
        finally
        {
            // The entire setup, including all cancellable waits, is covered by this awaited cleanup.
            await fixture.CleanupAsync();
            if (expectedPrimary is not null) Assert.IsType(expectedPrimary, primary);
            if (expectedPrimaryMessage is not null) Assert.Equal(expectedPrimaryMessage, primary?.Message);
            else if (primary is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
            assert(fixture);
            if (fixture.SecondaryCleanupFailure is not null &&
                !fixture.AllowObservedSecondaryFailure)
                throw new InvalidOperationException("Unexpected secondary cleanup failure.", fixture.SecondaryCleanupFailure);
        }
    }

    private sealed class SetupWaitException(string message) : Exception(message);

    private sealed class TimerDriverFixture
    {
        private readonly SingleThreadContext _context = new();
        private readonly TaskCompletionSource<bool> _clockReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<StartupOutcome> _startup =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _cleanupRequested =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _holdBeforeCallAssignment;
        private readonly bool _holdInjectedDriverFaultUntilCleanup;
        internal bool AllowObservedSecondaryFailure { get; }
        private readonly TaskCompletionSource<bool> _beforeCallAssignmentEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseBeforeCallAssignment =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal GatedDisposalTimeProvider? Clock { get; private set; }
        internal GatedDisposalTimer? Timer => Clock?.Timer;
        internal GatedDisposalTimer? LateCreatedTimer => Clock?.LateCreatedTimer;
        internal Task Driver { get; }
        internal Task ClockReady => _clockReady.Task;
        internal Task BeforeCallAssignmentEntered => _beforeCallAssignmentEntered.Task;
        internal void PumpUntil(Task task, TimeSpan budget) =>
            Assert.True(_context.PumpUntilComplete(task, budget), $"Timed out pumping {task}.");
        internal Task<WebToolResult<WebFetchData>>? Call
        {
            get;
            private set
            {
                if (_holdBeforeCallAssignment && field is null && value is not null)
                {
                    CleanupWasRequestedAtCallAssignmentHold = _cleanupRequested.Task.IsCompleted;
                    _beforeCallAssignmentEntered.TrySetResult(true);
                    _releaseBeforeCallAssignment.Task.GetAwaiter().GetResult();
                }
                field = value;
            }
        }
        internal bool CallCompleted { get; private set; }
        internal bool JoinTimeoutObserved { get; private set; }
        internal bool NoCallStartupObserved { get; private set; }
        internal Exception? PumpThreadFailure => _context.ThreadFailure;
        internal bool UnpublishedFetchObserved { get; private set; }
        internal bool HeldBeforeCallAssignmentObserved { get; private set; }
        internal bool CleanupWasRequestedAtCallAssignmentHold { get; private set; }
        private Task<WebToolResult<WebFetchData>>? _callAtCleanupEntry;
        internal bool CallTerminal => Call?.IsCompleted == true;
        internal CancellationToken DriverCancellationToken { get; private set; }
        internal CancellationToken CallerToken { get; }
        internal CancellationToken ObservedCallerCancellation { get; private set; }
        internal bool LateTimerReleaseObserved { get; private set; }
        internal Thread Thread { get; }
        internal bool ThreadJoined { get; private set; }
        internal Exception? CleanupFailure { get; private set; }
        internal Exception? SecondaryCleanupFailure { get; private set; }
        internal bool ContextDisposed => _context.Disposed;

        internal TimerDriverFixture(
            bool useSynchronousDispose = false, bool neverEnterDispose = false,
            bool faultDriverAfterDispose = false, bool pauseBeforeTimerPublication = false,
            bool deferLateDisposeUntilJoinTimeout = false, bool holdBeforeCallAssignment = false,
            bool faultBeforeFetch = false, bool faultAfterNeverEnteredRendezvous = false,
            bool faultPausedDriverAfterDisposal = false, bool holdInjectedDriverFaultUntilCleanup = false)
        {
            _context.DeferLateDisposeUntilJoinTimeout = deferLateDisposeUntilJoinTimeout;
            _holdBeforeCallAssignment = holdBeforeCallAssignment;
            _holdInjectedDriverFaultUntilCleanup = holdInjectedDriverFaultUntilCleanup;
            AllowObservedSecondaryFailure = holdInjectedDriverFaultUntilCleanup || faultPausedDriverAfterDisposal;
            CallerToken = _context.CancellationToken;
            Thread = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(_context);
                Task driver;
                try
                {
                    driver = RunAsync(useSynchronousDispose, neverEnterDispose, faultDriverAfterDispose,
                        pauseBeforeTimerPublication, deferLateDisposeUntilJoinTimeout,
                        faultBeforeFetch, faultAfterNeverEnteredRendezvous, faultPausedDriverAfterDisposal);
                }
                catch (Exception exception)
                {
                    SetNoCallStartup(exception);
                    throw;
                }
                finally
                {
                    _clockReady.TrySetResult(true);
                    _startup.TrySetResult(StartupOutcome.NoCall);
                }
                try { _context.Run(driver); }
                catch (Exception exception) { _context.RecordThreadFailure(exception, driver); }
            })
            { IsBackground = true, Name = "web-timer-disposal-context" };
            Driver = _context.Driver;
            _context.ObserveDriverCancellation = exception => DriverCancellationToken = exception.CancellationToken;
            Thread.Start();
        }

        private async Task RunAsync(
            bool useSynchronousDispose, bool neverEnterDispose, bool faultDriverAfterDispose,
            bool pauseBeforeTimerPublication, bool deferLateDisposeUntilJoinTimeout,
            bool faultBeforeFetch, bool faultAfterNeverEnteredRendezvous, bool faultPausedDriverAfterDisposal)
        {
            try
            {
                Clock = new GatedDisposalTimeProvider(useSynchronousDispose, neverEnterDispose,
                    pauseBeforeTimerPublication, _holdInjectedDriverFaultUntilCleanup);
                Clock.SetCleanupRelease(_cleanupRequested.Task);
                _clockReady.TrySetResult(true);
                if (faultBeforeFetch) throw new InvalidOperationException("Injected pre-fetch startup failure");
                var client = Create(Options(FetchOk("{\"title\":\"T\"}"), timeProvider: Clock));
                var call = client.FetchAsync("https://page.example.test", _context.CancellationToken);
                Call = call;
                _startup.TrySetResult(new StartupOutcome(call));
                var timer = Timer ?? throw new InvalidOperationException("Production did not create its deadline timer.");
                await timer.Registered.WaitAsync(_context.CancellationToken);
                if (pauseBeforeTimerPublication)
                {
                    await timer.DisposalCompleted.Task;
                    if (faultPausedDriverAfterDisposal)
                        throw new InvalidOperationException("Injected paused driver failure");
                    if (deferLateDisposeUntilJoinTimeout) return;
                    await ObserveCallAsync(call);
                    return;
                }
                if (neverEnterDispose)
                {
                    timer.NeverEnteredWaitReached.TrySetResult(true);
                    try
                    {
                        await timer.DisposeEntered.Task.WaitAsync(_context.CancellationToken);
                    }
                    catch (OperationCanceledException exception)
                        when (exception.CancellationToken == _context.CancellationToken)
                    {
                        ObservedCallerCancellation = exception.CancellationToken;
                        if (faultAfterNeverEnteredRendezvous)
                            throw new OperationCanceledException(new CancellationToken(canceled: true));
                        var result = await call;
                        Assert.True(result.IsSuccess);
                        return;
                    }
                    throw new FormatException("Unreachable: the never-entered rendezvous was not cancelled.");
                }
                if (_holdInjectedDriverFaultUntilCleanup)
                    _cleanupRequested.Task.GetAwaiter().GetResult();
                var enteredOrCompleted = await Task.WhenAny(timer.DisposeEntered.Task, call);
                if (useSynchronousDispose)
                {
                    Assert.Same(call, enteredOrCompleted);
                    Assert.False(timer.DisposeEntered.Task.IsCompleted);
                }
                else if (faultDriverAfterDispose)
                {
                    Assert.Same(timer.DisposeEntered.Task, enteredOrCompleted);
                    if (!_holdInjectedDriverFaultUntilCleanup) Assert.False(call.IsCompleted);
                    timer.ReleaseDispose();
                    if (_holdInjectedDriverFaultUntilCleanup)
                        _cleanupRequested.Task.GetAwaiter().GetResult();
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
            catch (Exception exception)
            {
                SetNoCallStartup(exception);
                throw;
            }
            finally
            {
                _clockReady.TrySetResult(true);
                _startup.TrySetResult(StartupOutcome.NoCall);
            }
        }

        private void SetNoCallStartup(Exception exception)
        {
            if (Call is null) _startup.TrySetException(exception);
        }

        private static async Task ObserveCallAsync(Task<WebToolResult<WebFetchData>> call)
        {
            var result = await call;
            Assert.True(result.IsSuccess);
            Assert.Equal("T", result.GetRawData()!.GetRawTitle());
        }

        private Task? _cleanup;

        internal Task CleanupAsync() => _cleanup ??= CleanupCoreAsync();

        private async Task CleanupCoreAsync()
        {
            _callAtCleanupEntry = Call;
            if (Clock?.PauseBeforeTimerPublication != true) Timer?.ReleaseDispose();
            _cleanupRequested.TrySetResult(true);
            Clock?.ReleaseCreateTimer();
            // Open this hold BEFORE waiting for timer publication or startup settlement.
            _releaseBeforeCallAssignment.TrySetResult(true);
            if (!_holdBeforeCallAssignment)
            {
                try { _context.Cancel(); }
                catch (Exception exception) { RecordPrimary(exception); }
            }

            if (!_context.PumpUntilComplete(_clockReady.Task, TimeSpan.FromSeconds(2)))
                RecordPrimary(new TimeoutException("The timer driver startup was not settled."));
            if (Clock?.PauseBeforeTimerPublication == true)
            {
                if (!_context.PumpUntilComplete(Clock.TimerPublished, TimeSpan.FromSeconds(2)))
                    RecordPrimary(new TimeoutException("The late timer was not published."));
                if (Timer is null) RecordPrimary(new TimeoutException("The late timer is missing."));
                else
                {
                    if (!_context.PumpUntilComplete(Timer.DisposeEntered.Task, TimeSpan.FromSeconds(2)))
                        RecordPrimary(new TimeoutException("The late timer never entered disposal."));
                    if (!_context.DeferLateDisposeUntilJoinTimeout) Timer.ReleaseDispose();
                }
            }
            if (Timer?.NeverEnteredWaitReached.Task.IsCompleted == true) Timer.ReleaseDispose();

            // Consume the SETTLED startup outcome AFTER opening every creation/publication gate.
            // Timer publication/disposal may race the Call assignment; the outcome is authoritative.
            HeldBeforeCallAssignmentObserved = _holdBeforeCallAssignment && _callAtCleanupEntry is null;
            Task<WebToolResult<WebFetchData>>? call = null;
            if (!_context.PumpUntilComplete(_startup.Task, TimeSpan.FromSeconds(2)))
                RecordPrimary(new TimeoutException("The startup outcome did not settle."));
            else
            {
                try
                {
                    var startup = await _startup.Task;
                    call = startup.Call;
                    Call = call;
                }
                catch (Exception exception)
                {
                    NoCallStartupObserved = true;
                    RecordPrimary(exception);
                }
            }

            if (_holdBeforeCallAssignment)
            {
                try { _context.Cancel(); }
                catch (Exception exception) { RecordPrimary(exception); }
            }
            if (call is not null)
            {
                if (!_context.PumpUntilComplete(call, TimeSpan.FromSeconds(1)))
                {
                    JoinTimeoutObserved = true;
                    RecordPrimary(new TimeoutException("The production fetch join timed out."));
                    Clock?.ReleaseCreateTimer();
                    Timer?.ReleaseDispose();
                    if (!_context.PumpUntilComplete(call, TimeSpan.FromSeconds(10)))
                        RecordSecondary(new TimeoutException("The production fetch remained pending after rescue."));
                }
                if (call.IsCompleted)
                {
                    CallCompleted = true;
                    try { await call; }
                    catch (OperationCanceledException) { }
                    catch (Exception exception) { RecordPrimary(exception); }
                }
            }
            else if (!NoCallStartupObserved)
            {
                UnpublishedFetchObserved = true;
                var unpublished = new TimeoutException("The production fetch was not published.");
                if (call is null) RecordPrimary(unpublished);
                else RecordSecondary(unpublished);
            }

            Clock?.ReleaseCreateTimer();
            Timer?.ReleaseDispose();
            if (Clock?.PauseBeforeTimerPublication == true && Timer is not null)
            {
                if (!_context.PumpUntilComplete(Timer.DisposalCompleted.Task, TimeSpan.FromSeconds(2)))
                    RecordPrimary(new TimeoutException("The late timer disposal did not complete."));
                LateTimerReleaseObserved = Timer.DisposalFinished;
            }

            var driverObserved = _context.PumpUntilComplete(Driver, TimeSpan.FromSeconds(2));
            var driverFailureObserved = false;
            if (!driverObserved)
                RecordPrimary(new TimeoutException("The asynchronous timer driver did not complete."));
            else
            {
                driverFailureObserved = Driver.IsFaulted || Driver.IsCanceled;
                try { await Driver; }
                catch (OperationCanceledException exception)
                {
                    // The intended cleanup cancellation is not a cleanup failure. A different token,
                    // including the never-entered control's late unrelated OCE, remains a fault.
                    if (DriverCancellationToken != CallerToken) RecordPrimary(exception);
                }
                catch (Exception exception)
                {
                    if (ReferenceEquals(exception, CleanupFailure)) { } // startup outcome already recorded it
                    else if (JoinTimeoutObserved || CleanupFailure is not null) RecordSecondary(exception);
                    else RecordPrimary(exception);
                }
            }

            // With a settled no-call startup fault no fetch can exist; with a published call BOTH
            // operations must be terminal before the single-thread pump can be closed and joined.
            var noFetchCanExist = NoCallStartupObserved;
            if ((CallTerminal || noFetchCanExist) && driverObserved)
            {
                _context.CompleteAfter(Driver);
                ThreadJoined = Thread.Join(TimeSpan.FromSeconds(10));
                if (!ThreadJoined) RecordPrimary(new TimeoutException("The timer context thread did not join."));
            }
            // A started pump is ALWAYS joined and its own failure observed; a driver timeout must
            // not hide a separate thread-loop exception or skip this terminal observation.
            if (Thread.Join(TimeSpan.FromSeconds(10)) && _context.ThreadFailure is not null &&
                !driverFailureObserved)
                RecordSecondary(_context.ThreadFailure);
            if ((CallTerminal || noFetchCanExist) && driverObserved && ThreadJoined) _context.Dispose();
        }

        internal void RecordObservedPrimary(Exception exception) => RecordPrimary(exception);
        private void RecordPrimary(Exception exception) => CleanupFailure ??= exception;
        private void RecordSecondary(Exception exception) => SecondaryCleanupFailure ??= exception;

        private sealed record StartupOutcome(Task<WebToolResult<WebFetchData>>? Call)
        {
            internal static readonly StartupOutcome NoCall = new((Task<WebToolResult<WebFetchData>>?)null);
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
        bool pauseBeforeTimerPublication = false, bool holdInjectedDriverFaultUntilCleanup = false) : ManualWebTimeProvider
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
        internal TaskCompletionSource<bool> TimerRegistered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool PauseBeforeTimerPublication => pauseBeforeTimerPublication;
        internal Task CreateTimerEntered => _createTimerEntered.Task;
        internal Task TimerPublished => _timerPublished.Task;
        internal TaskCompletionSource<bool> CreateTimerWaitStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal GatedDisposalTimer? Timer => Volatile.Read(ref _timer);
        internal GatedDisposalTimer? LateCreatedTimer { get; private set; }
        internal void SetCleanupRelease(Task cleanupRequested) => _cleanupRequested = cleanupRequested;
        private Task? _cleanupRequested;
        internal void ReleaseCreateTimer() => _releaseCreateTimer.TrySetResult(true);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new GatedDisposalTimer(useSynchronousDispose, neverEnterDispose,
                holdInjectedDriverFaultUntilCleanup ? _cleanupRequested : null);
            if (pauseBeforeTimerPublication)
            {
                // TRUE pre-publication: no timer reference, TimerAvailable, or registration signal
                // exists before cleanup releases the held creation operation.
                _createTimerEntered.TrySetResult(true);
                CreateTimerWaitStarted.TrySetResult(true);
                (_cleanupRequested ?? throw new InvalidOperationException("Cleanup release was not armed."))
                    .GetAwaiter().GetResult();
                _releaseCreateTimer.Task.GetAwaiter().GetResult();
                LateCreatedTimer = timer;
            }
            Volatile.Write(ref _timer, timer);
            TimerAvailable.TrySetResult(true);
            timer.SignalRegistered();
            TimerRegistered.TrySetResult(true);
            if (pauseBeforeTimerPublication) _timerPublished.TrySetResult(true);
            return timer;
        }
    }

    private sealed class GatedDisposalTimer(
        bool useSynchronousDispose = false, bool neverEnterDispose = false,
        Task? cleanupRequested = null) : ITimer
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
            if (cleanupRequested is not null) await cleanupRequested; // hold the injected-fault rendezvous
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
        internal Action<OperationCanceledException>? ObserveDriverCancellation { get; set; }
        internal Task Driver => _driver.Task;
        internal bool Disposed { get; private set; }
        internal Exception? ThreadFailure { get; private set; }
        internal void RecordThreadFailure(Exception exception, Task driver)
        {
            ThreadFailure ??= exception;
            if (!driver.IsCompleted)
                _driver.TrySetException(exception);
        }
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
                else if (task.IsCanceled)
                {
                    try
                    {
                        task.GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException exception)
                    {
                        ObserveDriverCancellation?.Invoke(exception);
                    }
                    _driver.TrySetCanceled();
                }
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
