using System;

namespace SharpCoder.SubAgents;

/// <summary>
/// Child-safe, immutable information about one accepted sub-agent run. Hosts use it to build
/// per-run custom tools through <see cref="SubAgentOptions.ChildCustomToolsFactory"/> without
/// receiving the child's <see cref="AgentOptions"/> or any parent-only state.
/// </summary>
public sealed record SubAgentChildContext
{
    /// <summary>The accepted sub-agent id, for example <c>sub-1</c>.</summary>
    public required string SubAgentId { get; init; }

    /// <summary>
    /// The configured model id this run uses, or <see langword="null"/> when the run uses the
    /// parent's default model.
    /// </summary>
    public string? ModelId { get; init; }

    /// <summary>Effective bash capability after parent ceiling clamping.</summary>
    public bool EnableBash { get; init; }

    /// <summary>Effective file-ops capability after parent ceiling clamping.</summary>
    public bool EnableFileOps { get; init; }

    /// <summary>Effective file-write capability after parent ceiling clamping.</summary>
    public bool EnableFileWrites { get; init; }

    /// <summary>Effective skills capability after parent ceiling clamping.</summary>
    public bool EnableSkills { get; init; }

    /// <summary>The child's host work directory.</summary>
    public required string WorkDirectory { get; init; }

    /// <summary>The child's optional sandbox-virtual work directory.</summary>
    public string? VirtualWorkDirectory { get; init; }
}
