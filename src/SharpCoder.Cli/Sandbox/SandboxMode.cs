namespace SharpCoder.Cli;

/// <summary>Selected execution sandbox mode for <c>SharpCoder.Cli</c>.</summary>
public enum SandboxMode
{
    /// <summary>No container sandbox; tools run directly on the host.</summary>
    Off = 0,

    /// <summary>Automatically choose the first healthy OCI container runtime (Docker, then Podman).</summary>
    Container = 1,

    /// <summary>Require Docker; fail startup if Docker is unavailable or unhealthy.</summary>
    Docker = 2,

    /// <summary>Require Podman; fail startup if Podman is unavailable or unhealthy.</summary>
    Podman = 3,
}
