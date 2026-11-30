using SharpCoder.Cli;

namespace SharpCoder.Cli.Tests.Component;

/// <summary>
/// Composition-test heartbeat: ticks are explicit calls, with no timer or background thread.
/// Ticks after disposal (or after the linked token is cancelled) do nothing.
/// </summary>
internal sealed class ManualStatusHeartbeat : IStatusHeartbeat
{
    private Func<CancellationToken, ValueTask>? _onTick;
    private CancellationTokenSource? _cts;

    /// <summary>Number of ticks that actually reached the callback.</summary>
    public int TickCount { get; private set; }

    public ValueTask StartAsync(Func<CancellationToken, ValueTask> onTick, CancellationToken ct)
    {
        if (onTick is null) throw new ArgumentNullException(nameof(onTick));
        if (_onTick is not null)
            throw new InvalidOperationException("The heartbeat has already been started.");

        _onTick = onTick;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        return ValueTask.CompletedTask;
    }

    /// <summary>Invokes one heartbeat tick, unless the port has been stopped or cancelled.</summary>
    public async ValueTask TickAsync()
    {
        var onTick = _onTick;
        var cts = _cts;
        if (onTick is null || cts is null || cts.IsCancellationRequested)
            return;

        await onTick(cts.Token).ConfigureAwait(false);
        TickCount++;
    }

    public ValueTask DisposeAsync()
    {
        var cts = _cts;
        _cts = null;
        _onTick = null;
        cts?.Cancel();
        cts?.Dispose();
        return ValueTask.CompletedTask;
    }
}
