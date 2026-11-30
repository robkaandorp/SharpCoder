using SharpCoder.Cli;

namespace SharpCoder.Cli.Tests.Component;

/// <summary>
/// Composition-test port: hands the same <see cref="ManualStatusHeartbeat"/> to one
/// <c>RenderStreamAsync</c> call, so a test can drive spinner frames explicitly. No real timer
/// or thread is created.
/// </summary>
internal sealed class ManualStatusHeartbeatFactory : IStatusHeartbeatFactory
{
    public ManualStatusHeartbeat Heartbeat { get; } = new();

    public IStatusHeartbeat Create() => Heartbeat;
}
