using System;
using System.Threading.Tasks;
using SharpCoder.Cli;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Terminal input leases must be async-flow scoped, not thread-affine: the REPL acquires one
/// before awaiting the line reader, then disposes it on the continuation thread.
/// </summary>
public class InputOwnershipGateTests
{
    [Fact]
    public async Task ForegroundLease_CanBeDisposedOnAnotherThread_AndThenReacquired()
    {
        var gate = new InputOwnershipGate();
        var lease = gate.EnterForeground(TestContext.Current.CancellationToken);
        Assert.True(gate.IsOwned);

        await Task.Run(() => lease.Dispose(), TestContext.Current.CancellationToken);

        Assert.False(gate.IsOwned);
        using var next = gate.EnterForeground(TestContext.Current.CancellationToken);
        Assert.True(gate.IsOwned);
    }

    [Fact]
    public void ReentrantForeground_NestedLease_DoesNotDeadlock()
    {
        var gate = new InputOwnershipGate();
        using var outer = gate.EnterForeground(TestContext.Current.CancellationToken);
        using var inner = gate.EnterForeground(TestContext.Current.CancellationToken);
        Assert.True(gate.IsOwned);
        inner.Dispose();
        Assert.True(gate.IsOwned);
        outer.Dispose();
        Assert.False(gate.IsOwned);
    }

    [Fact]
    public async Task BackgroundProbe_FailsClosedWhileForegroundOwnsInput()
    {
        var gate = new InputOwnershipGate();
        var foreground = gate.EnterForeground(TestContext.Current.CancellationToken);
        var probe = await Task.Run(() => gate.TryEnterBackground())
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Null(probe);

        foreground.Dispose();
        using var background = gate.TryEnterBackground();
        Assert.NotNull(background);
    }

    [Fact]
    public void BackgroundProbe_DoesNotWaitForForegroundRelease()
    {
        var gate = new InputOwnershipGate();
        using var foreground = gate.EnterForeground(TestContext.Current.CancellationToken);
        using var background = gate.TryEnterBackground();
        Assert.Null(background);
        Assert.True(gate.IsOwned);
    }

    [Fact]
    public async Task ForegroundWaitsForBackgroundLease()
    {
        var gate = new InputOwnershipGate();
        var background = gate.TryEnterBackground();
        Assert.NotNull(background);

        var entered = false;
        var waiter = Task.Run(() =>
        {
            using var lease = gate.EnterForeground();
            entered = true;
        }, TestContext.Current.CancellationToken);

        Assert.False(waiter.IsCompleted);
        background!.Dispose();
        await waiter.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(entered);
    }
}