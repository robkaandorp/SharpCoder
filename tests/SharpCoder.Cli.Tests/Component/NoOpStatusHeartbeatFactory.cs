using SharpCoder.Cli;

namespace SharpCoder.Cli.Tests.Component;

/// <summary>
/// Composition-test port for smoke tests that do not need spinner frames. Status still advances
/// on stream updates through the dispatcher; no timer is ever started.
/// </summary>
internal sealed class NoOpStatusHeartbeatFactory : IStatusHeartbeatFactory
{
    public static readonly NoOpStatusHeartbeatFactory Instance = new();

    private NoOpStatusHeartbeatFactory() { }

    public IStatusHeartbeat Create() => NullStatusHeartbeat.Instance;
}
