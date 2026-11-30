using SharpCoder.Cli;
using SharpCoder.Cli.Tests.Component;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Unit tests for the injected heartbeat ports. The test-only manual implementation has no
/// timer or thread; ticks are explicit calls. The production adapter owns the real timer and
/// is exercised through its factory at the composition boundary.
/// </summary>
public class StatusHeartbeatTests
{
    [Fact]
    public async Task ManualHeartbeat_InvokesTickExactlyWhenTicked()
    {
        var ticks = 0;
        var heartbeat = new ManualStatusHeartbeat();
        await heartbeat.StartAsync(_ =>
        {
            ticks++;
            return ValueTask.CompletedTask;
        }, TestContext.Current.CancellationToken);

        Assert.Equal(0, ticks);
        await heartbeat.TickAsync();
        await heartbeat.TickAsync();
        Assert.Equal(2, ticks);
        Assert.Equal(2, heartbeat.TickCount);

        await heartbeat.DisposeAsync();
    }

    [Fact]
    public async Task ManualHeartbeat_StopsOnDisposal()
    {
        var ticks = 0;
        var heartbeat = new ManualStatusHeartbeat();
        await heartbeat.StartAsync(_ =>
        {
            ticks++;
            return ValueTask.CompletedTask;
        }, TestContext.Current.CancellationToken);
        await heartbeat.TickAsync();

        await heartbeat.DisposeAsync();
        await heartbeat.TickAsync();

        Assert.Equal(1, ticks);
        Assert.Equal(1, heartbeat.TickCount);
    }

    [Fact]
    public async Task ManualHeartbeat_StopsOnCancellation()
    {
        using var cts = new CancellationTokenSource();
        var ticks = 0;
        var heartbeat = new ManualStatusHeartbeat();
        await heartbeat.StartAsync(_ =>
        {
            ticks++;
            return ValueTask.CompletedTask;
        }, cts.Token);
        await heartbeat.TickAsync();

        cts.Cancel();
        await heartbeat.TickAsync();

        Assert.Equal(1, ticks);
        await heartbeat.DisposeAsync();
    }

    [Fact]
    public async Task NullHeartbeat_NeverTicks()
    {
        var ticks = 0;
        var heartbeat = NullStatusHeartbeat.Instance;
        await heartbeat.StartAsync(_ =>
        {
            ticks++;
            return ValueTask.CompletedTask;
        }, TestContext.Current.CancellationToken);

        Assert.Equal(0, ticks);
        await heartbeat.DisposeAsync();
    }

    [Fact]
    public async Task ManualHeartbeat_CannotBeStartedTwice()
    {
        var heartbeat = new ManualStatusHeartbeat();
        await heartbeat.StartAsync(_ => ValueTask.CompletedTask, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await heartbeat.StartAsync(_ => ValueTask.CompletedTask, TestContext.Current.CancellationToken));
        await heartbeat.DisposeAsync();
    }

    [Fact]
    public async Task PeriodicTimerHeartbeatFactory_CreatesIndependentPortsPerTurn()
    {
        var factory = new PeriodicTimerHeartbeatFactory(TurnStatusIndicator.SpinnerFrameInterval);
        var first = factory.Create();
        var second = factory.Create();
        Assert.IsType<PeriodicTimerHeartbeat>(first);
        Assert.IsType<PeriodicTimerHeartbeat>(second);
        Assert.NotSame(first, second);
        await first.DisposeAsync();
        await second.DisposeAsync();
    }

    [Fact]
    public void PeriodicTimerHeartbeat_RejectsNonPositiveInterval()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PeriodicTimerHeartbeat(TimeSpan.Zero));
    }
}
