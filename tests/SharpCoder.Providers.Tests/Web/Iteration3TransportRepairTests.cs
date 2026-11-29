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
        RunDriverControlAsync(() => new TimerDriverFixture(), async fixture =>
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
        RunDriverControlAsync(() => new TimerDriverFixture(faultBeforeFetch: true), async fixture =>
        {
            Assert.Equal(StartupState.NotStarted, fixture.StartupBeforeDriverStart);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Driver);
            Assert.Equal("Injected pre-fetch startup failure", failure.Message);
            Assert.Equal(StartupState.Faulted, fixture.Startup);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            var failure = Assert.IsType<InvalidOperationException>(fixture.CleanupFailure);
            Assert.Equal("Injected pre-fetch startup failure", failure.Message);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.False(fixture.NoCallStartupObserved);
            Assert.Null(fixture.Call);
            Assert.True(fixture.Driver.IsFaulted);
            Assert.Equal(StartupState.Faulted, fixture.Startup);
            Assert.True(fixture.ContextDisposalObserved);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public Task TimerDriver_GenuineNoCall_SuccessIsDistinguishedFromStartupFault() =>
        RunDriverControlAsync(() => new TimerDriverFixture(successfulNoCall: true), async fixture =>
        {
            await fixture.Driver;
            Assert.Equal(StartupState.NoCall, fixture.Startup);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            Assert.Null(fixture.CleanupFailure);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.True(fixture.NoCallStartupObserved);
            Assert.Null(fixture.Call);
            Assert.True(fixture.Driver.IsCompletedSuccessfully);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public Task TimerDriver_SynchronousDisposeSubstitution_ReleasesAndJoinsBeforeDisposeEntered() =>
        RunDriverControlAsync(() => new TimerDriverFixture(useSynchronousDispose: true), async fixture =>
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
        RunDriverControlAsync(() => new TimerDriverFixture(faultDriverAfterDispose: true), async fixture =>
        {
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
        RunDriverControlAsync(() => new TimerDriverFixture(faultDriverAfterDispose: true,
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
        RunDriverControlAsync(() => new TimerDriverFixture(neverEnterDispose: true), async fixture =>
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
        RunDriverControlAsync(() => new TimerDriverFixture(pauseBeforeTimerPublication: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            Assert.Equal(StartupState.InProgress, fixture.Startup);
            Assert.Null(fixture.Call);
            Assert.Null(fixture.Timer);
            Assert.False(fixture.Clock!.TimerAvailable.Task.IsCompleted);
            Assert.False(fixture.Clock.TimerRegistered.Task.IsCompleted);
            Assert.False(fixture.Driver.IsCompleted);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            Assert.Null(fixture.CleanupFailure);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.True(fixture.Clock!.FirstCreateReleaseAfterCancellation);
            Assert.True(fixture.Clock.CancellationRequestedBeforeCreateRelease);
            Assert.Equal(1, fixture.Clock.CreateReleaseCount);
            Assert.True(fixture.Clock.CreateReleaseAttempts > 0);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.True(fixture.Call!.IsCanceled);
            Assert.True(fixture.Driver.IsCanceled);
            Assert.Equal(fixture.CallerToken, fixture.ObservedCallerCancellation!.CancellationToken);
            Assert.Same(fixture.LateCreatedTimer, fixture.Timer);
            Assert.True(fixture.Timer!.DisposalFinished);
            Assert.True(fixture.Timer.DisposalCompleted.Task.IsCompletedSuccessfully);
            Assert.True(fixture.LateTimerReleaseObserved);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public Task TimerDriver_HeldLateDisposal_JoinTimeoutIsFailureThenRescueTerminallyJoinsBothTasks() =>
        RunDriverControlAsync(() => new TimerDriverFixture(pauseBeforeTimerPublication: true,
            deferLateDisposeUntilJoinTimeout: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            Assert.Null(fixture.Timer);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            var primary = Assert.IsType<TimeoutException>(fixture.CleanupFailure);
            Assert.Equal("The production fetch join timed out.", primary.Message);
            Assert.True(fixture.JoinTimeoutObserved);
            Assert.True(fixture.CallWasPendingAtInitialJoinTimeout);
            Assert.True(fixture.DriverWasPendingAtInitialJoinTimeout);
            Assert.Contains(fixture.CleanupDiagnostics, exception =>
                exception.Message == "The asynchronous timer driver did not complete.");
            Assert.True(fixture.CallCompleted);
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
    public Task Review_AbandonedPairedRescue_ReleasesProductionTimerAndJoinsBoth() =>
        RunDriverControlAsync(() => new TimerDriverFixture(pauseBeforeTimerPublication: true,
            deferLateDisposeUntilJoinTimeout: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            Assert.True(fixture.JoinTimeoutObserved);
            Assert.IsType<TimeoutException>(fixture.CleanupFailure);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.True(fixture.Timer!.DisposalCompleted.Task.IsCompletedSuccessfully);
            Assert.True(fixture.Timer.DisposalFinished);
            Assert.True(fixture.ContextDisposalObserved);
            Assert.True(fixture.ContextDisposedAfterTerminalFetchAndDriver);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public Task Review_RescueFailure_CannotDisposeContextWhileDriverPending() =>
        RunDriverControlAsync(() => new TimerDriverFixture(pauseBeforeTimerPublication: true,
            deferLateDisposeUntilJoinTimeout: true, faultPausedDriverAfterDisposal: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            var cleanup = fixture.CleanupAsync();
            await fixture.Clock!.TimerPublished.WaitAsync(TimeSpan.FromSeconds(2),
                TestContext.Current.CancellationToken);
            await fixture.Timer!.DisposalCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2),
                TestContext.Current.CancellationToken);
            Assert.False(fixture.Driver.IsCompleted);
            Assert.False(fixture.ContextDisposalObserved);
            await fixture.DriverFailureArmed.WaitAsync(TimeSpan.FromSeconds(2),
                TestContext.Current.CancellationToken);
            Assert.False(fixture.Driver.IsCompleted);
            await cleanup;
        }, fixture =>
        {
            Assert.True(fixture.DriverFailureArmed.IsCompletedSuccessfully);
            Assert.True(fixture.JoinTimeoutObserved);
            Assert.IsType<TimeoutException>(fixture.CleanupFailure);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsFaulted);
            Assert.True(fixture.ContextDisposedAfterTerminalFetchAndDriver);
            Assert.False(fixture.ContextDisposed && !fixture.Driver.IsCompleted);
            Assert.IsType<InvalidOperationException>(fixture.SecondaryDriverFailure);
        });

    [Fact]
    public Task Review_TerminalDriverTimeoutException_IsPreservedAsRealFault() =>
        RunDriverControlAsync(() => new TimerDriverFixture(faultDriverWithTimeout: true), async fixture =>
        {
            await fixture.ClockReady.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            var terminal = await Assert.ThrowsAsync<TimeoutException>(() => fixture.Driver);
            Assert.Same(fixture.InjectedDriverTimeout, terminal);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            var failure = Assert.IsType<TimeoutException>(fixture.CleanupFailure);
            Assert.Same(fixture.InjectedDriverTimeout, failure);
            Assert.Equal("Injected terminal driver timeout", failure.Message);
            Assert.Null(failure.InnerException);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.ContextDisposalObserved);
            Assert.True(fixture.ContextDisposedAfterTerminalFetchAndDriver);
            Assert.DoesNotContain("The asynchronous timer driver did not complete.",
                fixture.CleanupDiagnostics.Select(exception => exception.Message));
            Assert.True(fixture.Driver.IsFaulted);
            Assert.True(fixture.ContextDisposed);
        });

    [Theory]
    [InlineData(0)] // ordinary cleanup-driven schedule
    [InlineData(1)] // CreateTimer released before cleanup
    [InlineData(2)] // worker preempted after the entry marker until after the snapshot
    public Task TimerDriver_HeldImmediatelyBeforeCallAssignment_StartupOutcomeStillPublishesFetch(int schedule) =>
        RunDriverControlAsync(() => new TimerDriverFixture(pauseBeforeTimerPublication: true,
            holdBeforeCallAssignment: true, holdAfterAssignmentEntryMarker: schedule == 2), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            Assert.Null(fixture.Timer);
            Assert.False(fixture.Driver.IsCompleted);
            if (schedule == 1) fixture.Clock!.ReleaseCreateTimer();
            var cleanup = fixture.CleanupAsync();
            await fixture.AssignmentWaitEntered.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.True(fixture.AssignmentWaitPendingAtEntry);
            if (schedule == 2) Assert.False(fixture.AssignmentAwaitContinuationScheduled);
            Assert.False(fixture.CallPublished.IsCompleted);
            fixture.ObserveAssignmentHold();
            Assert.Equal(StartupState.InProgress, fixture.Startup);
            if (schedule == 2) fixture.ReleaseAfterAssignmentEntryMarker();
            await fixture.AssignmentWaitContinuationObserved.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            fixture.ReleaseBeforeCallAssignment();
            await cleanup;
        }, fixture =>
        {
            Assert.Null(fixture.CleanupFailure);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.False(fixture.UnpublishedFetchObserved);
            Assert.True(fixture.AssignmentWaitEntered.IsCompletedSuccessfully);
            Assert.True(fixture.AssignmentAwaitContinuationScheduled);
            Assert.True(fixture.AssignmentAwaitWasPendingAtEntry);
            Assert.True(fixture.CleanupWasRequestedAtCallAssignmentHold);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.True(fixture.ContextDisposedAfterTerminalFetchAndDriver);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public void TimerDriver_UnrelatedCancellationPredicate_RejectsCallerTokenAndAcceptsUnrelatedToken()
    {
        using var caller = new CancellationTokenSource();
        using var unrelated = new CancellationTokenSource();
        caller.Cancel();
        unrelated.Cancel();
        var callerLinked = new OperationCanceledException(caller.Token);
        var unrelatedCancellation = new OperationCanceledException(SecretSentinel, null, unrelated.Token);
        Assert.False(TimerDriverFixture.IsUnrelatedCallerCancellation(callerLinked, caller.Token));
        Assert.True(TimerDriverFixture.IsUnrelatedCallerCancellation(unrelatedCancellation, caller.Token));
        Assert.False(TimerDriverFixture.IsUnrelatedCallerCancellation(unrelatedCancellation, CancellationToken.None));
    }

    [Fact]
    public Task TimerDriver_PreFetchStartupFault_IsFirstFailureAndClosesOnlyAfterDriverJoin() =>
        RunDriverControlAsync(() => new TimerDriverFixture(faultBeforeFetch: true), async fixture =>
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
            Assert.False(fixture.NoCallStartupObserved);
            Assert.Null(fixture.Call);
            Assert.Equal(StartupState.Faulted, fixture.Startup);
            Assert.True(fixture.Driver.IsFaulted);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.True(fixture.ContextDisposalObserved);
            Assert.True(fixture.ContextDisposed);
        });

    [Fact]
    public Task TimerDriver_SetupWaitFault_IsPreservedWhileUnconditionalCleanupJoinsEverything() =>
        RunDriverControlAsync(() => new TimerDriverFixture(pauseBeforeTimerPublication: true), async fixture =>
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
        RunDriverControlAsync(() => new TimerDriverFixture(pauseBeforeTimerPublication: true,
            holdBeforeCallAssignment: true, releaseAssignmentHoldOnCleanup: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            throw new SetupWaitException("Injected assignment-hold setup failure");
        }, fixture =>
        {
            Assert.Null(fixture.CleanupFailure);
            Assert.Null(fixture.SecondaryCleanupFailure);
            Assert.True(fixture.AssignmentWaitEntered.IsCompletedSuccessfully);
            Assert.True(fixture.CallCompleted);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.True(fixture.ContextDisposedAfterTerminalFetchAndDriver);
            Assert.True(fixture.ContextDisposed);
        }, expectedPrimary: typeof(SetupWaitException),
            expectedPrimaryMessage: "Injected assignment-hold setup failure");

    [Fact]
    public Task TimerDriver_CleanupCallbackFault_DoesNotDisplaceEarlierSetupFailure() =>
        RunDriverControlAsync(() => new TimerDriverFixture(faultCancellationCallback: true), async fixture =>
        {
            await fixture.ClockReady.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await fixture.CallPublished.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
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
    public Task Review_AbandonedRescue_FinalReleaseMustCoverUnpublishedTimer() =>
        RunDriverControlAsync(() => new TimerDriverFixture(pauseBeforeTimerPublication: true,
            deferLateDisposeUntilJoinTimeout: true, holdAfterCreateTimerRelease: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            var cleanup = fixture.CleanupAsync();
            await fixture.Clock!.CreateTimerReleasedBeforePublication.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.Null(fixture.Timer);
            Assert.Null(fixture.Call);
            Assert.Null(fixture.Timer);
            Assert.Null(fixture.Call);
            await fixture.Clock.FinalReleaseArmedWhileUnpublished.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.Null(fixture.Timer);
            Assert.Null(fixture.Call);
            fixture.Clock.ReleaseAfterCreateTimerPublicationHold();
            await cleanup.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None);
        }, fixture =>
        {
            var initial = Assert.IsType<TimeoutException>(fixture.CleanupFailure);
            Assert.Equal("The late timer was not published.", initial.Message);
            Assert.True(fixture.DriverWasPendingAtInitialJoinTimeout);
            Assert.Equal(1, fixture.Timer!.ReleaseGeneration);
            Assert.Same(fixture.LateCreatedTimer, fixture.Timer);
            Assert.True(fixture.Timer!.DisposalFinished);
            Assert.True(fixture.CallTerminal);
            Assert.True(fixture.Driver.IsCompleted);
            Assert.True(fixture.ContextDisposedAfterTerminalFetchAndDriver);
            Assert.True(fixture.FinalJoinsCompleted);
        });

    [Fact]
    public Task Review_UnexpectedSetupFailureWithCleanupFault_PreservesExactPrimary()
    {
        var setup = new SetupWaitException("Exact setup identity");
        return RunDriverControlAsync(() => new TimerDriverFixture(faultCancellationCallback: true), async fixture =>
        {
            await fixture.CallPublished.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            throw setup;
        }, fixture =>
            {
                Assert.True(fixture.CancellationCallbackFaulted);
                Assert.IsType<AggregateException>(fixture.CleanupFailure);
                Assert.True(fixture.CallTerminal);
                Assert.True(fixture.Driver.IsCompleted);
                Assert.True(fixture.ContextDisposalObserved);
                Assert.True(fixture.ContextDisposedAfterTerminalFetchAndDriver);
            }, expectedPrimaryInstance: setup);
    }

    [Fact]
    public Task TimerDriver_JoinTimeoutThenDriverFault_PreservesFirstFailureAndRecordsRescueSeparately() =>
        RunDriverControlAsync(() => new TimerDriverFixture(pauseBeforeTimerPublication: true,
            deferLateDisposeUntilJoinTimeout: true, faultPausedDriverAfterDisposal: true), async fixture =>
        {
            await AwaitLateCreateEntryAsync(fixture);
            await fixture.CleanupAsync();
        }, fixture =>
        {
            Assert.True(fixture.JoinTimeoutObserved);
            var primary = Assert.IsType<TimeoutException>(fixture.CleanupFailure);
            Assert.Equal("The production fetch join timed out.", primary.Message);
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
        TimerDriverFixture CreateObservedFixture() => observedFixture = new TimerDriverFixture(neverEnterDispose: true,
            faultAfterNeverEnteredRendezvous: true);
        var rejected = await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() =>
            RunDriverControlAsync(CreateObservedFixture, async fixture =>
            {
                await fixture.ClockReady.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                await fixture.Clock!.TimerAvailable.Task.WaitAsync(
                    TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                await fixture.Timer!.NeverEnteredWaitReached.Task.WaitAsync(
                    TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                await fixture.CleanupAsync();
            }, AssertNeverEnteredSuccess));
        Assert.NotNull(observedFixture);
        var unrelatedCancellation = Assert.IsType<OperationCanceledException>(observedFixture.CleanupFailure);
        // This is the real injected exception, not a secret inferred from xUnit's rejection text.
        Assert.Same(unrelatedCancellation, observedFixture.ObservedUnrelatedCancellation);
        Assert.Contains(SecretSentinel, unrelatedCancellation.Message, StringComparison.Ordinal);
        Assert.NotEqual(observedFixture.CallerToken, unrelatedCancellation.CancellationToken);
        Assert.True(unrelatedCancellation.CancellationToken.IsCancellationRequested);
        Assert.Null(unrelatedCancellation.InnerException);
        Assert.True(observedFixture.UnrelatedCancellationOccurredBeforeOutwardCapture);
        Assert.True(observedFixture.CallerCancellationRequestedBeforeUnrelatedFault);
        Assert.True(observedFixture.CallerToken.IsCancellationRequested);
        // This exact outward object is created only while handling the real unrelated OCE above.
        var callerCancellation = Assert.IsType<OperationCanceledException>(observedFixture.OutwardCallerCancellation);
        Assert.NotEqual(unrelatedCancellation.CancellationToken, callerCancellation.CancellationToken);
        Assert.NotSame(unrelatedCancellation, callerCancellation);
        Assert.Same(callerCancellation, observedFixture.RetainedCallerCancellation);
        Assert.Equal(observedFixture.CallerToken, callerCancellation.CancellationToken);
        Assert.Null(callerCancellation.InnerException);
        Assert.Equal("The operation was canceled.", callerCancellation.Message);
        Assert.Null(rejected.InnerException);
    }

    private static void AssertNeverEnteredSuccess(TimerDriverFixture fixture)
    {
        var cancellation = Assert.IsAssignableFrom<OperationCanceledException>(fixture.RetainedCallerCancellation);
        Assert.Equal(fixture.CallerToken, cancellation.CancellationToken);
        Assert.Null(cancellation.InnerException);
        Assert.DoesNotContain(SecretSentinel, cancellation.Message, StringComparison.Ordinal);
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

    [Fact]
    public async Task Review_UnexpectedSetupFailure_OriginalEscapesEvenWithFailingDiagnostic()
    {
        var primary = new SetupWaitException("Unexpected primary identity");
        var reporter = new RecordingDiagnosticReporter();
        var caught = await Assert.ThrowsAsync<SetupWaitException>(() => RunDriverControlAsync(
            () => new TimerDriverFixture(faultCancellationCallback: true), async fixture =>
            {
                await fixture.CallPublished.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                throw primary;
            }, _ => { }, diagnosticReporter: reporter));
        Assert.Same(primary, caught);
        var reported = Assert.Single(reporter.Invocations);
        Assert.Contains(reported.Diagnostics, exception => exception is AggregateException aggregate &&
            aggregate.InnerException is CleanupCallbackException);
        Assert.Null(reported.ContextDisposalFailure);
        Assert.True(reported.RealWorkTerminal);
        Assert.Equal(1, reporter.ThrowingInvocationCount);
    }

    private sealed class RecordingDiagnosticReporter : IDriverDiagnosticReporter
    {
        internal List<DriverDiagnosticReport> Invocations { get; } = [];
        internal int ThrowingInvocationCount { get; private set; }
        public void Report(DriverDiagnosticReport report)
        {
            Invocations.Add(report);
            ThrowingInvocationCount++;
            throw new InvalidOperationException("Injected diagnostic reporter failure");
        }
    }

    private interface IDriverDiagnosticReporter
    {
        void Report(DriverDiagnosticReport report);
    }

    private sealed record DriverDiagnosticReport(
        IReadOnlyList<Exception> Diagnostics, Exception? ContextDisposalFailure, bool RealWorkTerminal);

    private static async Task RunDriverControlAsync(
        Func<TimerDriverFixture> createFixture, Func<TimerDriverFixture, Task> setupAndAct,
        Action<TimerDriverFixture> assert, Type? expectedPrimary = null, string? expectedPrimaryMessage = null,
        Exception? expectedPrimaryInstance = null, IDriverDiagnosticReporter? diagnosticReporter = null)
    {
        Exception? primary = null;
        Exception? teardown = null;
        TimerDriverFixture? fixture = null;
        try
        {
            // Construction and start are owned by the same teardown as every setup wait.
            fixture = createFixture();
            fixture.Start();
            await setupAndAct(fixture);
        }
        catch (Exception exception)
        {
            primary = exception;
        }
        finally
        {
            if (fixture is not null)
            {
                try
                {
                    await fixture.CleanupAsync().WaitAsync(TimeSpan.FromSeconds(20), CancellationToken.None);
                }
                catch (TimeoutException)
                {
                    teardown = new TimeoutException("Fixture cleanup exceeded its bounded lifecycle budget: " +
                        string.Join(" | ", fixture.CleanupDiagnostics.Select(exception => exception.Message)));
                }
                catch (Exception exception) { teardown = exception; }
            }
        }

        // A construction failure is authoritative; no fixture exists to clean up.
        if (fixture is null)
        {
            if (primary is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
            throw new InvalidOperationException("The fixture factory returned null.");
        }
        // Report secondary observations before preserving the exact unexpected primary. Reporter faults are discarded.
        if (primary is not null && expectedPrimary is null && expectedPrimaryInstance is null)
        {
            if (fixture.CleanupDiagnostics.Count > 0 || fixture.ContextDisposalFailure is not null)
            {
                try
                {
                    diagnosticReporter?.Report(new DriverDiagnosticReport(fixture.CleanupDiagnostics.ToArray(),
                        fixture.ContextDisposalFailure, fixture.CallTerminalOrNoCallForReport && fixture.Driver.IsCompleted));
                }
                catch { }
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
        }
        if (expectedPrimaryInstance is not null) Assert.Same(expectedPrimaryInstance, primary);
        if (expectedPrimary is not null) Assert.IsType(expectedPrimary, primary);
        if (expectedPrimaryMessage is not null) Assert.Equal(expectedPrimaryMessage, primary?.Message);
        if (teardown is not null) throw new InvalidOperationException("Unobserved teardown failure.", teardown);
        if (fixture.ContextDisposalFailure is not null) throw fixture.ContextDisposalFailure;
        assert(fixture);
        if (fixture.SecondaryCleanupFailure is not null && !fixture.AllowObservedSecondaryFailure)
            throw new InvalidOperationException("Unexpected secondary cleanup failure.", fixture.SecondaryCleanupFailure);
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
        private readonly TaskCompletionSource<bool> _cleanupRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _assignmentWaitEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _assignmentHoldObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly AssignmentHoldGate _assignmentHold = new();
        private readonly TaskCompletionSource<bool> _releaseAfterAssignmentEntryMarker = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _callPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _callerCancellationObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _outwardCancellationCaptured = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _unrelatedFaultArmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseRescuedDriver = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _driverFailureArmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _holdBeforeCallAssignment;
        private readonly bool _faultCancellationCallback;
        private readonly bool _holdInjectedDriverFaultUntilCleanup;
        private readonly bool _deferLateDisposeUntilJoinTimeout;
        private readonly bool _faultPausedDriverAfterDisposal;
        private readonly bool _releaseAssignmentHoldOnCleanup;
        private readonly bool _successfulNoCall;
        private readonly bool _faultDriverWithTimeout;
        private readonly bool _holdAfterAssignmentEntryMarker;
        private readonly bool _holdAfterCreateTimerRelease;
        private readonly List<Exception> _cleanupDiagnostics = [];
        private Task? _cleanup;
        private Task? _driver;
        private readonly CancellationTokenRegistration _contextObservation;
        private Exception? _observedDriverFailure;

        internal TimerDriverFixture(
            bool useSynchronousDispose = false, bool neverEnterDispose = false,
            bool faultDriverAfterDispose = false, bool pauseBeforeTimerPublication = false,
            bool deferLateDisposeUntilJoinTimeout = false, bool holdBeforeCallAssignment = false,
            bool faultBeforeFetch = false, bool faultAfterNeverEnteredRendezvous = false,
            bool faultPausedDriverAfterDisposal = false, bool holdInjectedDriverFaultUntilCleanup = false,
            bool faultCancellationCallback = false, bool releaseAssignmentHoldOnCleanup = false,
            bool successfulNoCall = false, bool faultDriverWithTimeout = false,
            bool holdAfterAssignmentEntryMarker = false, bool holdAfterCreateTimerRelease = false)
        {
            _useSynchronousDispose = useSynchronousDispose;
            _neverEnterDispose = neverEnterDispose;
            _faultDriverAfterDispose = faultDriverAfterDispose;
            _pauseBeforeTimerPublication = pauseBeforeTimerPublication;
            _faultBeforeFetch = faultBeforeFetch;
            _faultAfterNeverEnteredRendezvous = faultAfterNeverEnteredRendezvous;
            _releaseAssignmentHoldOnCleanup = releaseAssignmentHoldOnCleanup;
            _faultCancellationCallback = faultCancellationCallback;
            _holdBeforeCallAssignment = holdBeforeCallAssignment;
            _holdInjectedDriverFaultUntilCleanup = holdInjectedDriverFaultUntilCleanup;
            _deferLateDisposeUntilJoinTimeout = deferLateDisposeUntilJoinTimeout;
            _faultPausedDriverAfterDisposal = faultPausedDriverAfterDisposal;
            _successfulNoCall = successfulNoCall;
            _faultDriverWithTimeout = faultDriverWithTimeout;
            _holdAfterAssignmentEntryMarker = holdAfterAssignmentEntryMarker;
            _holdAfterCreateTimerRelease = holdAfterCreateTimerRelease;
            AllowObservedSecondaryFailure = holdInjectedDriverFaultUntilCleanup ||
                faultPausedDriverAfterDisposal || deferLateDisposeUntilJoinTimeout || faultCancellationCallback;
            CallerToken = _caller.Token;
            _contextObservation = _context.Token.Register(() =>
            {
                ContextDisposalObserved = true;
                ContextDisposedAfterTerminalFetchAndDriver = CallTerminalOrNoCall && Driver.IsCompleted;
                if (!ContextDisposedAfterTerminalFetchAndDriver)
                    ContextDisposalFailure = new InvalidOperationException("Context was cancelled while owned work was pending.");
            });
            CallerToken.Register(() => _callerCancellationObserved.TrySetResult(true));
            StartupBeforeDriverStart = Startup;
            InjectedDriverTimeout = new TimeoutException("Injected terminal driver timeout");
        }

        private readonly bool _useSynchronousDispose;
        private readonly bool _neverEnterDispose;
        private readonly bool _faultDriverAfterDispose;
        private readonly bool _pauseBeforeTimerPublication;
        private readonly bool _faultBeforeFetch;
        private readonly bool _faultAfterNeverEnteredRendezvous;

        internal bool AllowObservedSecondaryFailure { get; }
        internal GatedDisposalTimeProvider? Clock { get; private set; }
        internal GatedDisposalTimer? Timer => Clock?.Timer;
        internal GatedDisposalTimer? LateCreatedTimer => Clock?.LateCreatedTimer;
        internal Task Driver => _driver ?? Task.CompletedTask;
        internal StartupState StartupBeforeDriverStart { get; }
        internal Task ClockReady => _clockReady.Task;
        internal Task CallPublished => _callPublished.Task;
        internal Task AssignmentWaitEntered => _assignmentWaitEntered.Task;
        internal Task AssignmentWaitContinuationObserved => _assignmentWaitContinuationObserved.Task;
        private readonly TaskCompletionSource<bool> _assignmentWaitContinuationObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool AssignmentWaitPendingAtEntry { get; private set; }
        internal bool AssignmentAwaitContinuationScheduled { get; private set; }
        internal bool AssignmentAwaitWasPendingAtEntry { get; private set; }
        internal bool CleanupObservedAtAssignmentWait { get; private set; }
        internal Task<WebToolResult<WebFetchData>>? Call { get; private set; }
        internal bool CallCompleted { get; private set; }
        internal bool JoinTimeoutObserved { get; private set; }
        internal bool CallWasPendingAtInitialJoinTimeout { get; private set; }
        internal bool DriverWasPendingAtInitialJoinTimeout { get; private set; }
        internal bool NoCallStartupObserved { get; private set; }
        internal bool UnpublishedFetchObserved { get; private set; }
        internal bool CleanupWasRequestedAtCallAssignmentHold { get; private set; }
        internal bool CallTerminal => Call?.IsCompleted == true;
        private bool CallTerminalOrNoCall => Call is null ? Driver.IsCompleted : CallTerminal;
        internal bool CallTerminalOrNoCallForReport => CallTerminalOrNoCall;
        internal CancellationToken CallerToken { get; }
        internal OperationCanceledException? ObservedCallerCancellation { get; private set; }
        internal OperationCanceledException? RetainedCallerCancellation { get; private set; }
        internal OperationCanceledException? OutwardCallerCancellation { get; private set; }
        internal bool UnrelatedCancellationOccurredBeforeOutwardCapture { get; private set; }
        internal OperationCanceledException? ObservedUnrelatedCancellation { get; private set; }
        internal bool CallerCancellationRequestedBeforeUnrelatedFault { get; private set; }
        internal TimeoutException InjectedDriverTimeout { get; }
        internal Task DriverFailureArmed => _driverFailureArmed.Task;
        internal Task UnrelatedFaultArmed => _unrelatedFaultArmed.Task;
        internal bool LateTimerReleaseObserved { get; private set; }
        internal Exception? CleanupFailure { get; private set; }
        internal Exception? SecondaryCleanupFailure { get; private set; }
        internal Exception? SecondaryDriverFailure { get; private set; }
        internal IReadOnlyList<Exception> CleanupDiagnostics => _cleanupDiagnostics;
        internal bool ContextDisposed { get; private set; }
        internal bool ContextDisposalObserved { get; private set; }
        internal Exception? ContextDisposalFailure { get; private set; }
        internal bool ContextDisposedAfterTerminalFetchAndDriver { get; private set; }
        internal bool FinalJoinsCompleted { get; private set; }
        internal bool CancellationCallbackFaulted { get; private set; }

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
                if (_driver is null || !_clockReady.Task.IsCompleted) return StartupState.NotStarted;
                if (Driver.IsFaulted || Driver.IsCanceled) return StartupState.Faulted;
                if (Driver.IsCompletedSuccessfully) return StartupState.NoCall;
                return StartupState.InProgress;
            }
        }

        internal void Start()
        {
            if (_driver is not null) return;
            _driver = Task.Run(RunAsync);
        }

        private async Task RunAsync()
        {
            try
            {
                Clock = new GatedDisposalTimeProvider(_useSynchronousDispose, _neverEnterDispose,
                    _pauseBeforeTimerPublication, _holdInjectedDriverFaultUntilCleanup,
                    () => _caller.IsCancellationRequested, _holdBeforeCallAssignment, _holdAfterCreateTimerRelease);
                Clock.SetCleanupRelease(_cleanupRequested.Task);
                _clockReady.TrySetResult(true);
                if (_faultBeforeFetch) throw new InvalidOperationException("Injected pre-fetch startup failure");
                if (_successfulNoCall) return;
                var client = Create(Options(FetchOk("{\"title\":\"T\"}"), timeProvider: Clock));
                var call = client.FetchAsync("https://page.example.test", CallerToken);
                await AssignCallAsync(call);
                var timer = Timer ?? throw new InvalidOperationException("Production did not create its deadline timer.");
                await timer.Registered;
                if (_pauseBeforeTimerPublication)
                {
                    await timer.DisposalCompleted.Task;
                    if (_faultPausedDriverAfterDisposal)
                    {
                        _driverFailureArmed.TrySetResult(true);
                        await _releaseRescuedDriver.Task;
                        throw new InvalidOperationException("Injected paused driver failure");
                    }
                    if (_deferLateDisposeUntilJoinTimeout)
                    {
                        await _releaseRescuedDriver.Task;
                        return;
                    }
                    await ObserveCallAsync(call);
                    return;
                }
                if (_neverEnterDispose)
                {
                    timer.NeverEnteredWaitReached.TrySetResult(true);
                    if (_faultAfterNeverEnteredRendezvous)
                    {
                        await CaptureOutwardCancellationFromRealUnrelatedFaultAsync(call);
                        return;
                    }
                    try
                    {
                        await timer.DisposeEntered.Task.WaitAsync(CallerToken);
                    }
                    catch (OperationCanceledException exception) when (exception.CancellationToken == CallerToken)
                    {
                        RetainCallerCancellation(exception);
                        var result = await call;
                        Assert.True(result.IsSuccess);
                        return;
                    }
                    throw new FormatException("Unreachable: the never-entered rendezvous was not cancelled.");
                }
                if (_holdInjectedDriverFaultUntilCleanup) await _cleanupRequested.Task;
                var enteredOrCompleted = await Task.WhenAny(timer.DisposeEntered.Task, call);
                if (_useSynchronousDispose)
                {
                    Assert.Same(call, enteredOrCompleted);
                    Assert.False(timer.DisposeEntered.Task.IsCompleted);
                }
                else if (_faultDriverAfterDispose)
                {
                    Assert.Same(timer.DisposeEntered.Task, enteredOrCompleted);
                    if (!_holdInjectedDriverFaultUntilCleanup) Assert.False(call.IsCompleted);
                    if (!_holdInjectedDriverFaultUntilCleanup) timer.ReleaseDispose();
                    throw new InvalidOperationException("Injected timer driver failure");
                }
                else if (_faultDriverWithTimeout)
                {
                    timer.ReleaseDispose();
                    await call;
                    throw InjectedDriverTimeout;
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

        internal static bool IsUnrelatedCallerCancellation(
            OperationCanceledException exception, CancellationToken callerToken) =>
            exception.CancellationToken != callerToken && callerToken.IsCancellationRequested;

        private async Task CaptureOutwardCancellationFromRealUnrelatedFaultAsync(
            Task<WebToolResult<WebFetchData>> call)
        {
            _unrelatedFaultArmed.TrySetResult(true);
            await _callerCancellationObserved.Task; // actual caller cancellation precedes the unrelated fault
            try
            {
                try
                {
                    CallerCancellationRequestedBeforeUnrelatedFault = CallerToken.IsCancellationRequested &&
                        RetainedCallerCancellation is null;
                    throw new OperationCanceledException(SecretSentinel, innerException: null,
                        new CancellationToken(canceled: true));
                }
                catch (OperationCanceledException exception) when (IsUnrelatedCallerCancellation(exception, CallerToken))
                {
                    // Throw and catch occur after the actual caller-token cancellation rendezvous.
                    ObserveUnrelatedCancellation(exception);
                    var outward = new OperationCanceledException(CallerToken);
                    if (outward.CancellationToken != CallerToken || outward.InnerException is not null ||
                        !string.Equals(outward.Message, "The operation was canceled.", StringComparison.Ordinal))
                        throw new InvalidOperationException("The outward caller OCE was not a default clean caller cancellation.", outward);
                    OutwardCallerCancellation = outward;
                    RetainCallerCancellation(outward);
                    var result = await call;
                    Assert.True(result.IsSuccess);
                }
            }
            finally
            {
                _outwardCancellationCaptured.TrySetResult(true);
            }
        }

        private async Task AssignCallAsync(Task<WebToolResult<WebFetchData>> call)
        {
            if (_holdBeforeCallAssignment)
            {
                AssignmentWaitPendingAtEntry = _assignmentHold.Pending;
                // OnCompleted is invoked by the compiler only if this exact await actually suspends.
                _assignmentWaitEntered.TrySetResult(true);
                if (_holdAfterAssignmentEntryMarker) await _releaseAfterAssignmentEntryMarker.Task;
                await _assignmentHold.AwaitWithSuspensionWitness(ObserveActualAssignmentSuspension);
                CleanupWasRequestedAtCallAssignmentHold = _cleanupRequested.Task.IsCompleted;
                CleanupObservedAtAssignmentWait = CleanupWasRequestedAtCallAssignmentHold;
            }
            Call = call;
            _callPublished.TrySetResult(true);
        }

        private void ObserveActualAssignmentSuspension()
        {
            AssignmentAwaitWasPendingAtEntry = _assignmentHold.Pending;
            AssignmentAwaitContinuationScheduled = true;
            CleanupWasRequestedAtCallAssignmentHold = _cleanupRequested.Task.IsCompleted;
            _assignmentWaitContinuationObserved.TrySetResult(true);
        }

        private static async Task ObserveCallAsync(Task<WebToolResult<WebFetchData>> call)
        {
            var result = await call;
            Assert.True(result.IsSuccess);
            Assert.Equal("T", result.GetRawData()!.GetRawTitle());
        }

        private void RetainCallerCancellation(OperationCanceledException exception)
        {
            ObservedCallerCancellation ??= exception;
            RetainedCallerCancellation ??= exception;
        }

        private void ObserveUnrelatedCancellation(OperationCanceledException exception)
        {
            if (!CallerCancellationRequestedBeforeUnrelatedFault || OutwardCallerCancellation is not null)
                throw new InvalidOperationException("Unrelated OCE causality was not established.", exception);
            if (!exception.Message.Contains(SecretSentinel, StringComparison.Ordinal) ||
                exception.CancellationToken == CallerToken || exception.InnerException is not null)
                throw new InvalidOperationException("The actual secret-bearing unrelated OCE was replaced.", exception);
            ObservedUnrelatedCancellation = exception;
            UnrelatedCancellationOccurredBeforeOutwardCapture = true;
            ObserveDriverFailure(exception);
        }

        internal void ObserveAssignmentHold() => _assignmentHoldObserved.TrySetResult(true);
        internal void ReleaseBeforeCallAssignment() => _assignmentHold.Release();
        internal void ReleaseAfterAssignmentEntryMarker() => _releaseAfterAssignmentEntryMarker.TrySetResult(true);
        internal Task CleanupAsync() => _cleanup ??= CleanupCoreAsync();

        private async Task CleanupCoreAsync()
        {
            try
            {
                _cleanupRequested.TrySetResult(true);
                if (_holdBeforeCallAssignment)
                {
                    // Release creation only to reach the actual assignment wait, then release that exact wait.
                    Clock?.ReleaseCreateTimer();
                    if (_releaseAssignmentHoldOnCleanup)
                    {
                        _assignmentHoldObserved.TrySetResult(true);
                        _assignmentHold.Release();
                    }
                    if (!await JoinAsync(_assignmentWaitEntered.Task, TimeSpan.FromSeconds(2)))
                        RecordPrimary(new TimeoutException("The actual assignment wait was not entered."));
                    if (!_releaseAssignmentHoldOnCleanup &&
                        !await JoinAsync(_assignmentHold.Completion, TimeSpan.FromSeconds(2)))
                        RecordPrimary(new TimeoutException("The witnessed assignment hold was not released by the test."));
                }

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
                if (_caller.IsCancellationRequested) await _callerCancellationObserved.Task;
                Clock?.ReleaseCreateTimer();
                if (_faultAfterNeverEnteredRendezvous)
                {
                    if (!await JoinAsync(_unrelatedFaultArmed.Task, TimeSpan.FromSeconds(2)))
                        RecordPrimary(new TimeoutException("The unrelated OCE handler was not armed."));
                    // Cancellation and gates are armed first; only then require the real handler's outward object.
                    if (!await JoinAsync(_outwardCancellationCaptured.Task, TimeSpan.FromSeconds(2)))
                        RecordPrimary(new TimeoutException("The unrelated OCE did not produce its outward caller OCE."));
                }
                if (!_deferLateDisposeUntilJoinTimeout) ReleaseGates();
                else
                {
                    _assignmentHold.Release();
                    Clock?.ReleaseCreateTimer();
                    _cleanupRequested.TrySetResult(true);
                }

                if (!_holdAfterCreateTimerRelease && !await JoinAsync(ClockReady, TimeSpan.FromSeconds(2)))
                    RecordPrimary(new TimeoutException("The timer driver startup was not settled."));

                if (Clock?.PauseBeforeTimerPublication == true)
                {
                    if (_holdAfterCreateTimerRelease)
                    {
                        // Final release is armed before production is allowed to publish this timer.
                        DriverWasPendingAtInitialJoinTimeout = !Driver.IsCompleted;
                        RecordPrimary(new TimeoutException("The late timer was not published."));
                        Clock.ReleaseEveryTimer();
                        if (!await JoinAsync(Clock.TimerPublished, TimeSpan.FromSeconds(2)))
                            RecordPrimary(new TimeoutException("The late timer publication did not resume."));
                        if (Timer is null) RecordPrimary(new TimeoutException("The late timer is missing."));
                    }
                    else
                    {
                        if (!await JoinAsync(Clock.TimerPublished, TimeSpan.FromSeconds(2)))
                            RecordPrimary(new TimeoutException("The late timer was not published."));
                        if (Timer is null) RecordPrimary(new TimeoutException("The late timer is missing."));
                        else
                        {
                            if (!await JoinAsync(Timer.DisposeEntered.Task, TimeSpan.FromSeconds(2)))
                                RecordPrimary(new TimeoutException("The late production timer never entered disposal."));
                            if (!_deferLateDisposeUntilJoinTimeout) Timer.ReleaseDispose();
                        }
                    }
                }

                if (!Driver.IsCompleted &&
                    !await WaitForPublicationOrDriverAsync(_callPublished.Task, Driver, TimeSpan.FromSeconds(2)) &&
                    !Driver.IsCompleted)
                    RecordPrimary(new TimeoutException("The in-progress startup did not publish or fault."));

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
                        try { await Driver; }
                        catch (Exception exception) { ObserveDriverFailure(exception); }
                        if (Driver.IsCompletedSuccessfully)
                        {
                            NoCallStartupObserved = true;
                            if (!_successfulNoCall)
                            {
                                UnpublishedFetchObserved = true;
                                RecordPrimary(new TimeoutException("The production fetch was not published."));
                            }
                        }
                    }
                }
                else if (!await JoinAsync(call, TimeSpan.FromSeconds(1)))
                {
                    CallWasPendingAtInitialJoinTimeout = !call.IsCompleted;
                    DriverWasPendingAtInitialJoinTimeout = !Driver.IsCompleted;
                    JoinTimeoutObserved = true;
                    RecordPrimary(new TimeoutException("The production fetch join timed out."));
                    // Release BOTH members of the pair before the final real fetch join.
                    Clock?.ReleaseCreateTimer();
                    Clock?.ReleaseEveryTimer();
                    try { await call; }
                    catch (OperationCanceledException exception) when (exception.CancellationToken == CallerToken)
                    {
                        RetainCallerCancellation(exception);
                    }
                    catch (Exception exception) { RecordAfterJoin(exception); }
                }

                if (call?.IsCompleted == true)
                {
                    CallCompleted = true;
                    try { await call; }
                    catch (OperationCanceledException exception) when (exception.CancellationToken == CallerToken)
                    {
                        RetainCallerCancellation(exception);
                    }
                    catch (Exception exception) { RecordAfterJoin(exception); }
                }

                if (!_holdAfterCreateTimerRelease) ReleaseGates();
                if (Clock?.PauseBeforeTimerPublication == true && Timer is not null)
                {
                    if (!await JoinAsync(Timer.DisposalCompleted.Task, TimeSpan.FromSeconds(2)))
                        RecordPrimary(new TimeoutException("The late production timer disposal did not complete."));
                    LateTimerReleaseObserved = Timer.DisposalFinished;
                }

                // Observe the real driver directly. A terminal TimeoutException is its identity, not a join timeout.
                if (!await JoinAsync(Driver, TimeSpan.FromSeconds(2)))
                {
                    RecordPrimary(new TimeoutException("The asynchronous timer driver did not complete."));
                    _releaseRescuedDriver.TrySetResult(true);
                    ReleaseGates();
                }
                try { await Driver; }
                catch (OperationCanceledException exception) when (exception.CancellationToken == CallerToken)
                {
                    if (!_faultAfterNeverEnteredRendezvous) RetainCallerCancellation(exception);
                }
                catch (Exception exception)
                {
                    ObserveDriverFailure(exception);
                }
            }
            finally
            {
                // Every paired gate is opened unconditionally before ownership can be released.
                _cleanupRequested.TrySetResult(true);
                Clock?.ReleaseCreateTimer();
                Clock?.ReleaseAfterCreateTimerPublicationHold();
                Clock?.ReleaseEveryTimer();
                _releaseAfterAssignmentEntryMarker.TrySetResult(true);
                _assignmentHoldObserved.TrySetResult(true);
                _assignmentHold.Release();
                _assignmentWaitContinuationObserved.TrySetResult(true);
                _releaseRescuedDriver.TrySetResult(true);

                var call = Call;
                if (call is not null)
                {
                    if (!await JoinAsync(call, TimeSpan.FromSeconds(2)))
                        RecordPrimary(new TimeoutException("The final real fetch join did not complete."));
                    try { await call; }
                    catch (OperationCanceledException exception) when (exception.CancellationToken == CallerToken)
                    {
                        RetainCallerCancellation(exception);
                    }
                    catch (Exception exception) { RecordAfterJoin(exception); }
                }
                if (!await JoinAsync(Driver, TimeSpan.FromSeconds(2)))
                    RecordPrimary(new TimeoutException("The final real driver join did not complete."));
                try { await Driver; }
                catch (OperationCanceledException exception) when (exception.CancellationToken == CallerToken)
                {
                    if (!_faultAfterNeverEnteredRendezvous) RetainCallerCancellation(exception);
                }
                catch (Exception exception)
                {
                    ObserveDriverFailure(exception);
                }

                FinalJoinsCompleted = CallTerminalOrNoCall && Driver.IsCompleted;
                if (FinalJoinsCompleted)
                {
                    ContextDisposed = true;
                    _context.Cancel(); // the real context observes terminal fetch and driver state
                    _caller.Dispose();
                }
                _contextObservation.Dispose();
                _context.Dispose();
            }
        }

        private void ReleaseGates()
        {
            _cleanupRequested.TrySetResult(true);
            Clock?.ReleaseCreateTimer();
            _assignmentHold.Release();
            if (!_deferLateDisposeUntilJoinTimeout) Clock?.ReleaseEveryTimer();
        }

        private static async Task<bool> WaitForPublicationOrDriverAsync(
            Task publication, Task driver, TimeSpan budget)
        {
            var selected = await Task.WhenAny(publication, driver).WaitAsync(budget, CancellationToken.None);
            return selected == publication || driver.IsCompleted;
        }

        private static async Task<bool> JoinAsync(Task task, TimeSpan budget)
        {
            try { await task.WaitAsync(budget, CancellationToken.None); return true; }
            catch (TimeoutException) when (!task.IsCompleted) { return false; }
            catch { return true; }
        }

        internal void RecordObservedPrimary(Exception exception) => RecordPrimary(exception);
        private void ObserveDriverFailure(Exception exception)
        {
            if (ReferenceEquals(_observedDriverFailure, exception)) return;
            _observedDriverFailure = exception;
            SecondaryDriverFailure ??= exception;
            RecordAfterJoin(exception);
        }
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

    private sealed class AssignmentHoldGate
    {
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Pending => !_release.Task.IsCompleted;
        internal Task Completion => _release.Task;
        internal void Release() => _release.TrySetResult(true);
        internal AssignmentHoldAwaitable AwaitWithSuspensionWitness(Action suspended) => new(_release.Task, suspended);
    }

    private sealed class AssignmentHoldAwaitable(Task release, Action suspended)
    {
        public AssignmentHoldAwaiter GetAwaiter() => new(release, suspended);
    }

    private sealed class AssignmentHoldAwaiter(Task release, Action suspended) :
        System.Runtime.CompilerServices.INotifyCompletion
    {
        public bool IsCompleted => release.IsCompleted;
        public void GetResult() => release.GetAwaiter().GetResult();
        public void OnCompleted(Action continuation)
        {
            // This callback is reached only when awaiting this pending gate actually suspends.
            suspended();
            release.GetAwaiter().OnCompleted(continuation);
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
        private readonly TaskCompletionSource<bool> _createReleasedBeforePublication = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseAfterCreateHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _finalReleaseArmedWhileUnpublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _holdAfterCreateRelease;
        private bool _releaseEveryTimer;
        private int _releaseGeneration;
        private int _finalReleasePublicationApplied;
        private Task? _cleanupRequested;
        private GatedDisposalTimer? _timer;

        internal GatedDisposalTimeProvider(
            bool useSynchronousDispose, bool neverEnterDispose, bool pauseBeforeTimerPublication,
            bool holdInjectedDriverFaultUntilCleanup, Func<bool> cancellationRequested,
            bool holdAssignmentBeforeCancellation, bool holdAfterCreateRelease)
        {
            _useSynchronousDispose = useSynchronousDispose;
            _neverEnterDispose = neverEnterDispose;
            PauseBeforeTimerPublication = pauseBeforeTimerPublication;
            _holdInjectedDriverFaultUntilCleanup = holdInjectedDriverFaultUntilCleanup;
            _holdAssignmentBeforeCancellation = holdAssignmentBeforeCancellation;
            _holdAfterCreateRelease = holdAfterCreateRelease;
            _cancellationRequested = cancellationRequested;
        }

        internal TaskCompletionSource<bool> TimerAvailable { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> TimerRegistered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> CreateTimerWaitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool PauseBeforeTimerPublication { get; }
        internal bool CancellationRequestedBeforeCreateRelease { get; private set; }
        internal bool FirstCreateReleaseAfterCancellation { get; private set; }
        internal Task CreateTimerEntered => _createTimerEntered.Task;
        internal Task TimerPublished => _timerPublished.Task;
        internal Task CreateTimerReleasedBeforePublication => _createReleasedBeforePublication.Task;
        internal Task FinalReleaseArmedWhileUnpublished => _finalReleaseArmedWhileUnpublished.Task;
        internal void ReleaseAfterCreateTimerPublicationHold()
        {
            _releaseAfterCreateHold.TrySetResult(true);
        }
        internal GatedDisposalTimer? Timer => Volatile.Read(ref _timer);
        internal GatedDisposalTimer? LateCreatedTimer { get; private set; }
        internal void SetCleanupRelease(Task cleanupRequested) => _cleanupRequested = cleanupRequested;
        internal void ReleaseCreateTimer()
        {
            Interlocked.Increment(ref _createReleaseAttempts);
            if (Interlocked.CompareExchange(ref _createReleaseCount, 1, 0) == 0)
            {
                FirstCreateReleaseAfterCancellation = _cancellationRequested();
                CancellationRequestedBeforeCreateRelease = FirstCreateReleaseAfterCancellation;
                _releaseCreateTimer.TrySetResult(true);
            }
        }

        internal void ReleaseEveryTimer()
        {
            _releaseEveryTimer = true;
            Interlocked.Increment(ref _releaseGeneration);
            Timer?.ReleaseDispose(_releaseGeneration);
            if (Timer is null) _finalReleaseArmedWhileUnpublished.TrySetResult(true);
        }
        private int _createReleaseCount;
        private int _createReleaseAttempts;
        internal int CreateReleaseCount => Volatile.Read(ref _createReleaseCount);
        internal int CreateReleaseAttempts => Volatile.Read(ref _createReleaseAttempts);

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
                if (_holdAfterCreateRelease)
                {
                    _createReleasedBeforePublication.TrySetResult(true);
                    _releaseAfterCreateHold.Task.GetAwaiter().GetResult();
                }
                if (!_cancellationRequested() && !_holdAssignmentBeforeCancellation)
                    throw new InvalidOperationException("Late timer creation was released before caller cancellation.");
                LateCreatedTimer = timer;
            }
            Volatile.Write(ref _timer, timer);
            if (Interlocked.CompareExchange(ref _finalReleasePublicationApplied, 1, 0) == 0 && _releaseEveryTimer)
                timer.ReleaseDispose(_releaseGeneration);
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
        internal int ReleaseGeneration { get; private set; }
        internal void ReleaseDispose() => ReleaseDispose(0);
        internal void ReleaseDispose(int generation)
        {
            if (!_release.Task.IsCompleted) ReleaseGeneration = generation;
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
