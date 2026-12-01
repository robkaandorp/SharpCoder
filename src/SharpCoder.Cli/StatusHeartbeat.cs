using System;
using System.Threading;
using System.Threading.Tasks;

namespace SharpCoder.Cli;

/// <summary>Creates one heartbeat port per streaming turn.</summary>
internal interface IStatusHeartbeatFactory
{
    IStatusHeartbeat Create();
}

/// <summary>
/// Production factory. Each turn gets its own heartbeat so cancellation and disposal cannot
/// leak into a later turn on the same <see cref="ConsoleUi"/>.
/// </summary>
internal sealed class PeriodicTimerHeartbeatFactory : IStatusHeartbeatFactory
{
    private readonly TimeSpan _interval;

    public PeriodicTimerHeartbeatFactory(TimeSpan interval) => _interval = interval;

    public IStatusHeartbeat Create() => new PeriodicTimerHeartbeat(_interval);
}

/// <summary>
/// Drives status repaints while a streaming turn is waiting for its next update. The render loop
/// receives ticks as calls instead of owning a real timer, so time stays at the composition
/// boundary and the inner components remain deterministic.
/// </summary>
internal interface IStatusHeartbeat : IAsyncDisposable
{
    /// <summary>
    /// Starts the tick source. <paramref name="onTick"/> is the only way a heartbeat may affect
    /// the turn; the implementation owns cancellation and must stop before
    /// <see cref="IAsyncDisposable.DisposeAsync"/> returns.
    /// </summary>
    ValueTask StartAsync(Func<CancellationToken, ValueTask> onTick, CancellationToken ct);
}

/// <summary>
/// Production heartbeat. This is the only place in the CLI that constructs a
/// <see cref="PeriodicTimer"/>; its factory is created by <c>Program.Main</c> and injected
/// into <see cref="ConsoleUi"/>, which creates one port per turn.
/// </summary>
internal sealed class PeriodicTimerHeartbeat : IStatusHeartbeat
{
    private readonly TimeSpan _interval;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public PeriodicTimerHeartbeat(TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval));
        _interval = interval;
    }

    public ValueTask StartAsync(Func<CancellationToken, ValueTask> onTick, CancellationToken ct)
    {
        if (onTick is null) throw new ArgumentNullException(nameof(onTick));
        if (_cts is not null)
            throw new InvalidOperationException("The heartbeat has already been started.");

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(() => RunAsync(onTick, _cts.Token), CancellationToken.None);
        return ValueTask.CompletedTask;
    }

    private async Task RunAsync(Func<CancellationToken, ValueTask> onTick, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                // Ordinary heartbeats must not restart the host's idle clock: that would postpone
                // the spinner forever. A fresh wait is started explicitly by each stream update
                // or turn boundary.
                await onTick(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancellation is the normal shutdown path for the heartbeat.
        }
    }

    public async ValueTask DisposeAsync()
    {
        var cts = _cts;
        var loop = _loop;
        _cts = null;
        _loop = null;
        if (cts is null)
            return;

        cts.Cancel();
        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        cts.Dispose();
    }
}

/// <summary>No-op port used when a composition root does not supply a heartbeat.</summary>
internal sealed class NullStatusHeartbeat : IStatusHeartbeat
{
    public static readonly NullStatusHeartbeat Instance = new();

    private NullStatusHeartbeat() { }

    public ValueTask StartAsync(Func<CancellationToken, ValueTask> onTick, CancellationToken ct) =>
        ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
