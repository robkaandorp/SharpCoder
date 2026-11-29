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
    public Task TimerDisposeAsync_CompletesWithoutContinuationPump() =>
        RunDriverControlAsync(new TimerDriverFixture(), async fixture =>
        {
            await fixture.Driver.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        }, fixture =>
        {
            Assert.Null(fixture.CleanupFailure);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompletedSuccessfully);
            Assert.Equal(StartupState.Completed, fixture.Startup);
            Assert.True(fixture.Timer!.DisposalFinished);
        });

    [Fact]
    public Task TimerDriver_BeforeDriverStart_ReportsNotStartedThenJoinsStartupFault() =>
        RunDriverControlAsync(new TimerDriverFixture(pauseBeforeDriverStart: true,
            faultBeforeFetch: true), async fixture =>
        {
            Assert.False(fixture.DriverStartRequested);
            Assert.Equal(StartupState.NotStarted, fixture.Startup);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            var failure = Assert.IsType<InvalidOperationException>(fixture.CleanupFailure);
            Assert.Equal("Injected pre-fetch startup failure", failure.Message);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.True(fixture.DriverStartRequested);
            Assert.Null(fixture.Call);
            Assert.True(fixture.Driver.IsFaulted);
            Assert.Equal(StartupState.Faulted, fixture.Startup);
            Assert.True(fixture.ContextDisposed);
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
            Assert.True(fixture.Driver.IsCompletedSuccessfully);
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
            Assert.True(fixture.Driver.IsFaulted);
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
            Assert.Equal(StartupState.InProgress, fixture.Startup);
            Assert.Null(fixture.Call); // production is synchronously held inside CreateTimer
            Assert.Null(fixture.Timer); // cleanup starts BEFORE the timer reference is published
            Assert.False(fixture.Clock!.TimerAvailable.Task.IsCompleted);
            Assert.False(fixture.Clock.TimerRegistered.Task.IsCompleted);
            Assert.False(fixture.Driver.IsCompleted);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            Assert.Null(fixture.CleanupFailure);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.True(fixture.CancellationRequestedBeforeLateRelease);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.True(fixture.Call!.IsCanceled);
            Assert.True(fixture.Driver.IsCanceled);
            Assert.Equal(fixture.CallerToken, fixture.ObservedCallerCancellation);
            Assert.Same(fixture.LateCreatedTimer, fixture.Timer);
            Assert.True(fixture.Timer!.DisposalFinished);
            Assert.True(fixture.Timer.DisposalCompleted.Task.IsCompletedSuccessfully);
            Assert.True(fixture.LateTimerReleaseObserved);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public Task TimerDriver_HeldLateDisposal_JoinTimeoutIsFailureThenRescueTerminallyJoinsBothTasks() =>
        RunDriverControlAsync(new TimerDriverFixture(pauseBeforeTimerPublication: true,
            deferLateDisposeUntilJoinTimeout: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            Assert.Null(fixture.Timer);
            var cleanup = fixture.CleanupAsync();
            await fixture.DriverRescueObserved.WaitAsync(TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken);
            Assert.False(cleanup.IsCompleted);
            Assert.False(fixture.ContextDisposed);
            Assert.False(fixture.Driver.IsCompleted);
            await fixture.DriverInitialJoinTimedOut.WaitAsync(TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken);
            Assert.False(cleanup.IsCompleted);
            Assert.False(fixture.ContextDisposed);
            Assert.False(fixture.Driver.IsCompleted);
            fixture.ReleaseRescuedDriver();
            await cleanup;
        }, fixture =>
        {
            var primary = Assert.IsType<TimeoutException>(fixture.CleanupFailure);
            Assert.Equal("The production fetch join timed out.", primary.Message);
            var secondary = Assert.IsType<TimeoutException>(fixture.SecondaryCleanupFailure);
            Assert.Equal("The asynchronous timer driver did not complete.", secondary.Message);
            Assert.True(fixture.DriverInitialTimeoutObserved);
            Assert.True(fixture.DriverTerminalContinuationObserved);
            Assert.True(fixture.JoinTimeoutObserved);
            Assert.True(fixture.CallWasPendingAtInitialJoinTimeout);
            Assert.True(fixture.DriverWasPendingAtInitialJoinTimeout);
            Assert.True(fixture.CallCompleted); // only the rescued terminal fetch is marked observed
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.Same(fixture.LateCreatedTimer, fixture.Timer);
            Assert.True(fixture.LateTimerReleaseObserved);
            Assert.True(fixture.Timer!.DisposalCompleted.Task.IsCompletedSuccessfully);
            Assert.True(fixture.ContextDisposalObserved);
            Assert.True(fixture.ContextDisposedAfterTerminalFetchAndDriver);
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
            await fixture.AssignmentHoldCleanupReached.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            var cleanupCompletedAtHold = cleanup.IsCompleted;
            var callPublishedAtHold = fixture.Call is not null;
            var startupAtHold = fixture.Startup;
            fixture.ReleaseBeforeCallAssignment();
            await cleanup;
            Assert.False(cleanupCompletedAtHold, "Cleanup must await the real assignment-hold gate.");
            Assert.False(callPublishedAtHold, "The fetch must remain unpublished at the assignment hold.");
            Assert.Equal(StartupState.InProgress, startupAtHold);
        }, fixture =>
        {
            Assert.Null(fixture.CleanupFailure);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.False(fixture.UnpublishedFetchObserved);
            Assert.True(fixture.HeldBeforeCallAssignmentObserved);
            Assert.True(fixture.CleanupWasRequestedAtCallAssignmentHold);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.True(fixture.ContextDisposedAfterTerminalFetchAndDriver);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public Task TimerDriver_PreFetchStartupFault_IsFirstFailureAndClosesOnlyAfterDriverJoin() =>
        RunDriverControlAsync(new TimerDriverFixture(faultBeforeFetch: true), async fixture =>
        {
            await fixture.ClockReady.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Driver.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
            Assert.Equal("Injected pre-fetch startup failure", failure.Message);
            Assert.Equal(StartupState.Faulted, fixture.Startup);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            var failure = Assert.IsType<InvalidOperationException>(fixture.CleanupFailure);
            Assert.Equal("Injected pre-fetch startup failure", failure.Message);
            Assert.True(fixture.NoCallStartupObserved);
            Assert.Null(fixture.Call);
            Assert.Equal(StartupState.Faulted, fixture.Startup);
            Assert.True(fixture.Driver.IsFaulted);
            Assert.Null(fixture.SecondaryCleanupFailure);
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
            Assert.True(fixture.ContextDisposed);
        }, expectedPrimary: typeof(SetupWaitException), expectedPrimaryMessage: "Injected setup wait failure");

    [Fact]
    public Task TimerDriver_AssignmentHoldSetupFault_ReleasesAllGatesAndJoinsBeforeDisposal() =>
        RunDriverControlAsync(new TimerDriverFixture(pauseBeforeTimerPublication: true,
            holdBeforeCallAssignment: true, releaseAssignmentHoldOnCleanup: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            throw new SetupWaitException("Injected assignment-hold setup failure");
        }, fixture =>
        {
            Assert.Null(fixture.CleanupFailure);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.True(fixture.HeldBeforeCallAssignmentObserved);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.True(fixture.ContextDisposedAfterTerminalFetchAndDriver);
            Assert.True(fixture.ContextDisposed);
        }, expectedPrimary: typeof(SetupWaitException),
            expectedPrimaryMessage: "Injected assignment-hold setup failure");

    [Fact]
    public Task TimerDriver_CleanupCallbackFault_DoesNotDisplaceEarlierSetupFailure() =>
        RunDriverControlAsync(new TimerDriverFixture(faultCancellationCallback: true), async fixture =>
        {
            await fixture.ClockReady.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            throw new SetupWaitException("Injected setup wait failure");
        }, fixture =>
        {
            var cleanup = Assert.IsType<AggregateException>(fixture.CleanupFailure);
            var callback = Assert.IsType<CleanupCallbackException>(cleanup.GetBaseException());
            Assert.Equal("Injected cleanup callback failure", callback.Message);
            Assert.True(fixture.CancellationCallbackFaulted);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.True(fixture.ContextDisposed);
        }, expectedPrimary: typeof(SetupWaitException), expectedPrimaryMessage: "Injected setup wait failure");

    [Fact]
    public Task TimerDriver_JoinTimeoutThenDriverFault_PreservesFirstFailureAndRecordsRescueSeparately() =>
        RunDriverControlAsync(new TimerDriverFixture(pauseBeforeTimerPublication: true,
            deferLateDisposeUntilJoinTimeout: true, faultPausedDriverAfterDisposal: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            var cleanup = fixture.CleanupAsync();
            await fixture.FetchInitialJoinTimedOut.WaitAsync(TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken);
            Assert.False(cleanup.IsCompleted);
            Assert.False(fixture.ContextDisposed);
            fixture.ReleaseLateDisposal();
            await fixture.DriverInitialJoinTimedOut.WaitAsync(TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken);
            Assert.False(cleanup.IsCompleted);
            Assert.False(fixture.ContextDisposed);
            fixture.ReleaseRescuedDriver();
            await cleanup;
        }, fixture =>
        {
            Assert.True(fixture.JoinTimeoutObserved);
            var primary = Assert.IsType<TimeoutException>(fixture.CleanupFailure);
            Assert.Equal("The production fetch join timed out.", primary.Message);
            Assert.Contains(fixture.CleanupDiagnostics, exception =>
                exception.Message == "The asynchronous timer driver did not complete.");
            var secondary = Assert.IsType<InvalidOperationException>(fixture.SecondaryDriverFailure);
            Assert.Equal("Injected paused driver failure", secondary.Message);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsFaulted);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public async Task TimerDriver_NeverEnteredLateUnrelatedCancellation_IsRejectedBySuccessOracle()
    {
        TimerDriverFixture? observedFixture = null;
        var rejected = await Assert.ThrowsAsync<Xunit.Sdk.EqualException>(() =>
            RunDriverControlAsync(observedFixture = new TimerDriverFixture(neverEnterDispose: true,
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
        Assert.NotNull(observedFixture);
        var fixtureFailure = observedFixture.CleanupFailure;
        var unrelatedCancellation = Assert.IsType<OperationCanceledException>(fixtureFailure);
        Assert.NotEqual(observedFixture.CallerToken, unrelatedCancellation.CancellationToken);
        Assert.True(unrelatedCancellation.CancellationToken.IsCancellationRequested);
        Assert.Null(unrelatedCancellation.InnerException);
        Assert.DoesNotContain(SecretSentinel, rejected.Message, StringComparison.Ordinal);
        Assert.Null(rejected.InnerException);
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
            // Every started operation belongs to this unconditional, awaited teardown.
            await fixture.CleanupAsync();
        }

        if (expectedPrimary is not null) Assert.IsType(expectedPrimary, primary);
        if (expectedPrimaryMessage is not null) Assert.Equal(expectedPrimaryMessage, primary?.Message);
        assert(fixture);
        if (fixture.SecondaryCleanupFailure is not null && !fixture.AllowObservedSecondaryFailure)
            throw new InvalidOperationException("Unexpected secondary cleanup failure.", fixture.SecondaryCleanupFailure);
        if (primary is not null && expectedPrimary is null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
    }

    private sealed class SetupWaitException(string message) : Exception(message);
    private sealed class CleanupCallbackException(string message) : Exception(message);

    private enum StartupState
    {
        NotStarted,
        InProgress,
        Completed,
        Faulted,
        NoCall,
    }

    private sealed class TimerDriverFixture
    {
        private readonly CancellationTokenSource _caller = new();
        private readonly CancellationTokenSource _context = new();
        private readonly TaskCompletionSource<bool> _clockReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _driverStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseDriverStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _rescuedDriverObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _fetchInitialJoinTimedOut = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _driverInitialJoinTimedOut = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _driverCompletionObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseRescuedDriver = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _cleanupRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _beforeCallAssignmentEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseBeforeCallAssignment = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _assignmentHoldCleanupReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _callPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _callerCancellationObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _holdBeforeCallAssignment;
        private readonly bool _pauseBeforeDriverStart;
        private readonly bool _faultCancellationCallback;
        private readonly bool _holdInjectedDriverFaultUntilCleanup;
        private readonly bool _deferLateDisposeUntilJoinTimeout;
        private readonly bool _faultPausedDriverAfterDisposal;
        private Task? _cleanup;
        private readonly bool _releaseAssignmentHoldOnCleanup;
        private readonly List<Exception> _cleanupDiagnostics = [];

        internal TimerDriverFixture(
            bool useSynchronousDispose = false, bool neverEnterDispose = false,
            bool faultDriverAfterDispose = false, bool pauseBeforeTimerPublication = false,
            bool deferLateDisposeUntilJoinTimeout = false, bool holdBeforeCallAssignment = false,
            bool faultBeforeFetch = false, bool faultAfterNeverEnteredRendezvous = false,
            bool faultPausedDriverAfterDisposal = false, bool holdInjectedDriverFaultUntilCleanup = false,
            bool faultCancellationCallback = false, bool pauseBeforeDriverStart = false,
            bool releaseAssignmentHoldOnCleanup = false)
        {
            _releaseAssignmentHoldOnCleanup = releaseAssignmentHoldOnCleanup;
            _pauseBeforeDriverStart = pauseBeforeDriverStart;
            _faultCancellationCallback = faultCancellationCallback;
            _holdBeforeCallAssignment = holdBeforeCallAssignment;
            _holdInjectedDriverFaultUntilCleanup = holdInjectedDriverFaultUntilCleanup;
            _deferLateDisposeUntilJoinTimeout = deferLateDisposeUntilJoinTimeout;
            _faultPausedDriverAfterDisposal = faultPausedDriverAfterDisposal;
            AllowObservedSecondaryFailure = holdInjectedDriverFaultUntilCleanup ||
                faultPausedDriverAfterDisposal || deferLateDisposeUntilJoinTimeout;
            CallerToken = _caller.Token;
            CallerToken.Register(() => _callerCancellationObserved.TrySetResult(true));
            _context.Token.Register(() =>
            {
                ContextDisposalObserved = true;
                ContextDisposedAfterTerminalFetchAndDriver =
                    (CallTerminal || NoCallStartupObserved) && _driverCompletionObserved.Task.IsCompleted;
            });
            Driver = Task.Run(() => RunAsync(useSynchronousDispose, neverEnterDispose, faultDriverAfterDispose,
                pauseBeforeTimerPublication, faultBeforeFetch, faultAfterNeverEnteredRendezvous,
                faultPausedDriverAfterDisposal));
        }

        internal bool AllowObservedSecondaryFailure { get; }
        internal GatedDisposalTimeProvider? Clock { get; private set; }
        internal GatedDisposalTimer? Timer => Clock?.Timer;
        internal GatedDisposalTimer? LateCreatedTimer => Clock?.LateCreatedTimer;
        internal Task Driver { get; }
        internal Task ClockReady => _clockReady.Task;
        internal Task DriverRescueObserved => _rescuedDriverObserved.Task;
        internal Task FetchInitialJoinTimedOut => _fetchInitialJoinTimedOut.Task;
        internal Task DriverInitialJoinTimedOut => _driverInitialJoinTimedOut.Task;
        internal Task AssignmentHoldCleanupReached => _assignmentHoldCleanupReached.Task;
        internal Task<WebToolResult<WebFetchData>>? Call { get; private set; }
        internal bool CallCompleted { get; private set; }
        internal bool JoinTimeoutObserved { get; private set; }
        internal bool CallWasPendingAtInitialJoinTimeout { get; private set; }
        internal bool DriverWasPendingAtInitialJoinTimeout { get; private set; }
        internal bool DriverInitialTimeoutObserved { get; private set; }
        internal bool DriverTerminalContinuationObserved { get; private set; }
        internal bool DriverStartRequested { get; private set; }
        internal bool NoCallStartupObserved { get; private set; }
        internal bool UnpublishedFetchObserved { get; private set; }
        internal bool HeldBeforeCallAssignmentObserved { get; private set; }
        internal bool CleanupWasRequestedAtCallAssignmentHold { get; private set; }
        internal bool CancellationRequestedBeforeLateRelease => Clock?.CancellationRequestedBeforeCreateRelease == true;
        internal bool CallTerminal => Call?.IsCompleted == true;
        internal CancellationToken CallerToken { get; }
        internal CancellationToken ObservedCallerCancellation { get; private set; }
        internal bool LateTimerReleaseObserved { get; private set; }
        internal Exception? CleanupFailure { get; private set; }
        internal Exception? SecondaryCleanupFailure { get; private set; }
        internal Exception? SecondaryDriverFailure { get; private set; }
        internal IReadOnlyList<Exception> CleanupDiagnostics => _cleanupDiagnostics;
        internal bool ContextDisposed { get; private set; }
        internal bool ContextDisposalObserved { get; private set; }
        internal bool ContextDisposedAfterTerminalFetchAndDriver { get; private set; }
        internal bool CancellationCallbackFaulted { get; private set; }
        internal bool CancellationObservedBeforeLateRelease { get; private set; }

        internal StartupState Startup
        {
            get
            {
                var call = Call;
                if (call is not null)
                {
                    if (call.IsCompletedSuccessfully) return StartupState.Completed;
                    if (call.IsFaulted || call.IsCanceled) return StartupState.Faulted;
                    return StartupState.InProgress;
                }
                if (!ClockReady.IsCompleted) return StartupState.NotStarted;
                if (Driver.IsFaulted || Driver.IsCanceled) return StartupState.Faulted;
                if (Driver.IsCompleted) return StartupState.NoCall;
                return StartupState.InProgress;
            }
        }

        private async Task RunAsync(
            bool useSynchronousDispose, bool neverEnterDispose, bool faultDriverAfterDispose,
            bool pauseBeforeTimerPublication, bool faultBeforeFetch,
            bool faultAfterNeverEnteredRendezvous, bool faultPausedDriverAfterDisposal)
        {
            try
            {
                _driverStarted.TrySetResult(true);
                if (_pauseBeforeDriverStart) await _releaseDriverStart.Task.ConfigureAwait(false);
                Clock = new GatedDisposalTimeProvider(useSynchronousDispose, neverEnterDispose,
                    pauseBeforeTimerPublication, _holdInjectedDriverFaultUntilCleanup,
                    () => _caller.IsCancellationRequested, _holdBeforeCallAssignment);
                Clock.SetCleanupRelease(_cleanupRequested.Task);
                _clockReady.TrySetResult(true);
                if (faultBeforeFetch) throw new InvalidOperationException("Injected pre-fetch startup failure");
                var client = Create(Options(FetchOk("{\"title\":\"T\"}"), timeProvider: Clock));
                var call = client.FetchAsync("https://page.example.test", CallerToken);
                await AssignCallAsync(call);
                var timer = Timer ?? throw new InvalidOperationException("Production did not create its deadline timer.");
                await timer.Registered;
                if (pauseBeforeTimerPublication)
                {
                    await timer.DisposalCompleted.Task;
                    if (faultPausedDriverAfterDisposal)
                    {
                        await _releaseRescuedDriver.Task;
                        throw new InvalidOperationException("Injected paused driver failure");
                    }
                    if (_deferLateDisposeUntilJoinTimeout)
                    {
                        _rescuedDriverObserved.TrySetResult(true);
                        await _releaseRescuedDriver.Task;
                        return;
                    }
                    await ObserveCallAsync(call);
                    return;
                }
                if (neverEnterDispose)
                {
                    timer.NeverEnteredWaitReached.TrySetResult(true);
                    try
                    {
                        await timer.DisposeEntered.Task.WaitAsync(CallerToken);
                    }
                    catch (OperationCanceledException exception) when (exception.CancellationToken == CallerToken)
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
                if (_holdInjectedDriverFaultUntilCleanup) await _cleanupRequested.Task;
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
                    if (!_holdInjectedDriverFaultUntilCleanup) timer.ReleaseDispose();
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
                _clockReady.TrySetResult(true);
            }
        }

        private async Task AssignCallAsync(Task<WebToolResult<WebFetchData>> call)
        {
            if (_holdBeforeCallAssignment)
            {
                _beforeCallAssignmentEntered.TrySetResult(true);
                await _releaseBeforeCallAssignment.Task.ConfigureAwait(false);
                CleanupWasRequestedAtCallAssignmentHold = _cleanupRequested.Task.IsCompleted;
            }
            Call = call;
            _callPublished.TrySetResult(true);
        }

        private static async Task ObserveCallAsync(Task<WebToolResult<WebFetchData>> call)
        {
            var result = await call;
            Assert.True(result.IsSuccess);
            Assert.Equal("T", result.GetRawData()!.GetRawTitle());
        }

        internal void ReleaseBeforeCallAssignment() => _releaseBeforeCallAssignment.TrySetResult(true);
        internal void ReleaseRescuedDriver() => _releaseRescuedDriver.TrySetResult(true);
        internal void ReleaseLateDisposal() => Timer?.ReleaseDispose();
        internal Task CleanupAsync() => _cleanup ??= CleanupCoreAsync();

        private async Task CleanupCoreAsync()
        {
            var callAtCleanupEntry = Call;
            try
            {
                _cleanupRequested.TrySetResult(true);
                if (_holdBeforeCallAssignment)
                {
                    Clock?.ReleaseCreateTimer();
                    if (!await JoinAsync(_beforeCallAssignmentEntered.Task, TimeSpan.FromSeconds(2)))
                        RecordPrimary(new TimeoutException("The driver never reached the assignment hold."));
                    HeldBeforeCallAssignmentObserved = callAtCleanupEntry is null &&
                        _beforeCallAssignmentEntered.Task.IsCompletedSuccessfully;
                    _assignmentHoldCleanupReached.TrySetResult(true);
                    // An observed normal hold needs the test's explicit release; an abandoned setup does not.
                    if (_releaseAssignmentHoldOnCleanup) _releaseBeforeCallAssignment.TrySetResult(true);
                    if (!await JoinAsync(_releaseBeforeCallAssignment.Task, TimeSpan.FromSeconds(2)))
                        RecordPrimary(new TimeoutException("The assignment hold was not released."));
                }

                CancellationCallbackFaulted = false;
                CancellationObservedBeforeLateRelease = Clock?.PauseBeforeTimerPublication != true ||
                    await JoinAsync(_callerCancellationObserved.Task, TimeSpan.FromSeconds(2));
                if (!_holdBeforeCallAssignment) Clock?.ReleaseCreateTimer();
                if (_faultCancellationCallback)
                    _caller.Token.Register(static () => throw new CleanupCallbackException("Injected cleanup callback failure"));
                try { _caller.Cancel(); }
                catch (AggregateException exception) when (exception.InnerExceptions.Count == 1 &&
                    exception.InnerException is CleanupCallbackException)
                {
                    CancellationCallbackFaulted = true;
                    RecordPrimary(exception);
                }
                catch (Exception exception) { RecordPrimary(exception); }
                if (Clock?.PauseBeforeTimerPublication != true) ReleaseGates();
                if (_pauseBeforeDriverStart)
                {
                    DriverStartRequested = true;
                    if (!await JoinAsync(_driverStarted.Task, TimeSpan.FromSeconds(2)))
                        RecordPrimary(new TimeoutException("The driver did not request its start gate."));
                }

                if (!await JoinAsync(ClockReady, TimeSpan.FromSeconds(2)))
                    RecordPrimary(new TimeoutException("The timer driver startup was not settled."));
                if (!await JoinAsync(_callPublished.Task, TimeSpan.FromSeconds(2)) &&
                    !Driver.IsCompleted)
                    RecordPrimary(new TimeoutException("The in-progress startup did not publish or fault."));

                if (Clock?.PauseBeforeTimerPublication == true)
                {
                    // Establish the real production timer-disposal phase before opening its gate.
                    if (Timer is not null && !await JoinAsync(Timer.DisposeEntered.Task, TimeSpan.FromSeconds(2)))
                        RecordPrimary(new TimeoutException("The late production timer never entered disposal."));
                    if (!await JoinAsync(Clock.TimerPublished, TimeSpan.FromSeconds(2)))
                        RecordPrimary(new TimeoutException("The late timer was not published."));
                    if (Timer is null) RecordPrimary(new TimeoutException("The late timer is missing."));
                    else
                    {
                        if (!await JoinAsync(Timer.DisposeEntered.Task, TimeSpan.FromSeconds(2)))
                            RecordPrimary(new TimeoutException("The late timer never entered disposal."));
                        if (!_deferLateDisposeUntilJoinTimeout) Timer.ReleaseDispose();
                    }
                }

                var call = Call;
                if (call is null)
                {
                    if (!Driver.IsCompleted)
                    {
                        RecordPrimary(new InvalidOperationException(
                            $"Startup is {Startup}; an in-progress driver without a published fetch is not NoCall."));
                    }
                    else
                    {
                        NoCallStartupObserved = true;
                        try { await Driver; }
                        catch (Exception exception) { RecordPrimary(exception); }
                        if (Driver.IsCompletedSuccessfully)
                        {
                            UnpublishedFetchObserved = true;
                            RecordPrimary(new TimeoutException("The production fetch was not published."));
                        }
                    }
                }
                else if (!await JoinAsync(call, TimeSpan.FromSeconds(1)))
                {
                    CallWasPendingAtInitialJoinTimeout = !call.IsCompleted;
                    DriverWasPendingAtInitialJoinTimeout = !Driver.IsCompleted;
                    JoinTimeoutObserved = true;
                    RecordPrimary(new TimeoutException("The production fetch join timed out."));
                    if (_faultPausedDriverAfterDisposal)
                    {
                        _fetchInitialJoinTimedOut.TrySetResult(true);
                        if (!await JoinAsync(Timer!.DisposalCompleted.Task, TimeSpan.FromSeconds(5)))
                            RecordSecondary(new TimeoutException("The paired late disposal was not released."));
                    }
                    ReleaseGates();
                    if (!await JoinAsync(call, TimeSpan.FromSeconds(10)))
                        RecordSecondary(new TimeoutException("The production fetch remained pending after rescue."));
                    if (_deferLateDisposeUntilJoinTimeout && !JoinTimeoutObserved &&
                        !await JoinAsync(_driverInitialJoinTimedOut.Task, TimeSpan.FromSeconds(5)))
                        RecordSecondary(new TimeoutException("The initial driver join timeout was not observed."));
                }

                if (call?.IsCompleted == true)
                {
                    CallCompleted = true;
                    try { await call; }
                    catch (OperationCanceledException exception) when (exception.CancellationToken == CallerToken)
                    {
                        ObservedCallerCancellation = exception.CancellationToken;
                    }
                    catch (Exception exception) { RecordAfterJoin(exception); }
                }

                ReleaseGates();
                if (Clock?.PauseBeforeTimerPublication == true && Timer is not null)
                {
                    if (!await JoinAsync(Timer.DisposalCompleted.Task, TimeSpan.FromSeconds(2)))
                        RecordPrimary(new TimeoutException("The late timer disposal did not complete."));
                    LateTimerReleaseObserved = Timer.DisposalFinished;
                }

                var driverObserved = await JoinAsync(Driver, TimeSpan.FromSeconds(2));
                if (!driverObserved)
                {
                    DriverInitialTimeoutObserved = true;
                    if (_deferLateDisposeUntilJoinTimeout) _driverInitialJoinTimedOut.TrySetResult(true);
                    RecordPrimary(new TimeoutException("The asynchronous timer driver did not complete."));
                    ReleaseGates();
                    driverObserved = await JoinAsync(Driver, TimeSpan.FromSeconds(10));
                    if (!driverObserved)
                        RecordSecondary(new TimeoutException("The timer driver remained pending after rescue."));
                }
                if (driverObserved)
                {
                    _driverCompletionObserved.TrySetResult(true);
                    DriverTerminalContinuationObserved = true;
                    try { await Driver; }
                    catch (OperationCanceledException exception) when (exception.CancellationToken == CallerToken)
                    {
                        ObservedCallerCancellation = exception.CancellationToken;
                    }
                    catch (Exception exception)
                    {
                        SecondaryDriverFailure ??= exception;
                        RecordAfterJoin(exception);
                    }
                }

            }
            finally
            {
                ReleaseGates();
                _releaseRescuedDriver.TrySetResult(true);
                if (!await JoinAsync(_driverCompletionObserved.Task, TimeSpan.FromSeconds(10)))
                    RecordSecondary(new TimeoutException("The driver terminal continuation was not observed."));
                // Disposal follows the awaited driver and is legal only after both real operations terminate.
                if ((CallTerminal || NoCallStartupObserved) && Driver.IsCompleted)
                {
                    _caller.Dispose();
                    _context.Cancel(); // synchronously observe both real tasks at context disposal
                    ContextDisposed = true;
                }
                _context.Dispose();
            }
        }

        private void ReleaseGates()
        {
            _cleanupRequested.TrySetResult(true);
            _releaseDriverStart.TrySetResult(true);
            Clock?.ReleaseCreateTimer();
            _releaseBeforeCallAssignment.TrySetResult(true);
            if ((Clock?.PauseBeforeTimerPublication != true || JoinTimeoutObserved) &&
                !_faultPausedDriverAfterDisposal) Timer?.ReleaseDispose();
            if (Timer?.NeverEnteredWaitReached.Task.IsCompleted == true) Timer.ReleaseDispose();
        }

        private static async Task<bool> JoinAsync(Task task, TimeSpan budget)
        {
            try { await task.WaitAsync(budget, CancellationToken.None); return true; }
            catch (TimeoutException) { return false; }
            catch { return true; }
        }

        internal void RecordObservedPrimary(Exception exception) => RecordPrimary(exception);
        private void RecordAfterJoin(Exception exception)
        {
            if (ReferenceEquals(exception, CleanupFailure)) return;
            if (JoinTimeoutObserved || CleanupFailure is not null) RecordSecondary(exception);
            else RecordPrimary(exception);
        }
        private void RecordPrimary(Exception exception)
        {
            _cleanupDiagnostics.Add(exception);
            if (CleanupFailure is null) CleanupFailure = exception;
            else RecordSecondary(exception);
        }
        private void RecordSecondary(Exception exception)
        {
            _cleanupDiagnostics.Add(exception);
            SecondaryCleanupFailure ??= exception;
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

    private sealed class GatedDisposalTimeProvider : ManualWebTimeProvider
    {
        private readonly bool _useSynchronousDispose;
        private readonly bool _neverEnterDispose;
        private readonly bool _holdInjectedDriverFaultUntilCleanup;
        private readonly bool _holdAssignmentBeforeCancellation;
        private readonly Func<bool> _cancellationRequested;
        private readonly TaskCompletionSource<bool> _createTimerEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseCreateTimer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _timerPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _cleanupRequested;
        private GatedDisposalTimer? _timer;

        internal GatedDisposalTimeProvider(
            bool useSynchronousDispose, bool neverEnterDispose, bool pauseBeforeTimerPublication,
            bool holdInjectedDriverFaultUntilCleanup, Func<bool> cancellationRequested,
            bool holdAssignmentBeforeCancellation)
        {
            _useSynchronousDispose = useSynchronousDispose;
            _neverEnterDispose = neverEnterDispose;
            PauseBeforeTimerPublication = pauseBeforeTimerPublication;
            _holdInjectedDriverFaultUntilCleanup = holdInjectedDriverFaultUntilCleanup;
            _holdAssignmentBeforeCancellation = holdAssignmentBeforeCancellation;
            _cancellationRequested = cancellationRequested;
        }

        internal TaskCompletionSource<bool> TimerAvailable { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> TimerRegistered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> CreateTimerWaitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool PauseBeforeTimerPublication { get; }
        internal bool CancellationRequestedBeforeCreateRelease { get; private set; }
        internal Task CreateTimerEntered => _createTimerEntered.Task;
        internal Task TimerPublished => _timerPublished.Task;
        internal GatedDisposalTimer? Timer => Volatile.Read(ref _timer);
        internal GatedDisposalTimer? LateCreatedTimer { get; private set; }
        internal void SetCleanupRelease(Task cleanupRequested) => _cleanupRequested = cleanupRequested;
        internal void ReleaseCreateTimer()
        {
            if (_cancellationRequested()) CancellationRequestedBeforeCreateRelease = true;
            _releaseCreateTimer.TrySetResult(true);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new GatedDisposalTimer(_useSynchronousDispose, _neverEnterDispose,
                _holdInjectedDriverFaultUntilCleanup ? _cleanupRequested : null);
            if (PauseBeforeTimerPublication)
            {
                // Production is held inside CreateTimer, before any timer publication or registration.
                _createTimerEntered.TrySetResult(true);
                CreateTimerWaitStarted.TrySetResult(true);
                (_cleanupRequested ?? throw new InvalidOperationException("Cleanup release was not armed."))
                    .GetAwaiter().GetResult();
                _releaseCreateTimer.Task.GetAwaiter().GetResult();
                if (!_cancellationRequested() && !_holdAssignmentBeforeCancellation)
                    throw new InvalidOperationException("Late timer creation was released before caller cancellation.");
                LateCreatedTimer = timer;
            }
            Volatile.Write(ref _timer, timer);
            TimerAvailable.TrySetResult(true);
            timer.SignalRegistered();
            TimerRegistered.TrySetResult(true);
            if (PauseBeforeTimerPublication) _timerPublished.TrySetResult(true);
            return timer;
        }
    }

    private sealed class GatedDisposalTimer(
        bool useSynchronousDispose = false, bool neverEnterDispose = false,
        Task? cleanupRequested = null) : ITimer
    {
        private readonly TaskCompletionSource<bool> _registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _neverDisposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> DisposeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> DisposalCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> NeverEnteredWaitReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool DisposalFinished { get; private set; }
        internal Task Registered => _registered.Task;
        internal void SignalRegistered() => _registered.TrySetResult(true);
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
            if (cleanupRequested is not null) await cleanupRequested;
            await _release.Task;
            DisposalFinished = true;
            DisposalCompleted.TrySetResult(true);
        }
    }
}
