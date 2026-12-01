using System;
using System.Diagnostics;

namespace SharpCoder.Tools;

/// <summary>
/// Narrow internal seam over the runtime's process-tree termination capability.
/// <para>
/// <see cref="BashTools"/> requests "kill the whole process tree" semantics through this
/// interface so tests can substitute an unsupported or throwing capability and exercise the
/// degraded root-only cleanup path. On .NET 11 the runtime exposes
/// <c>Process.Kill(bool entireProcessTree)</c>; the default implementation calls it directly.
/// </para>
/// </summary>
internal interface IProcessTreeTerminator
{
    /// <summary>
    /// True when the running runtime exposes a usable <c>Process.Kill(entireProcessTree)</c>
    /// overload. When false, callers must fall back to a best-effort root-only kill and report
    /// the cleanup as degraded.
    /// </summary>
    bool IsTreeTerminationSupported { get; }

    /// <summary>
    /// Requests termination of <paramref name="process"/> and its descendants.
    /// Throws when the capability is unavailable or the underlying invocation fails; callers are
    /// expected to catch, fall back to a root-only kill and report degraded cleanup.
    /// </summary>
    void TerminateTree(Process process);
}

/// <summary>
/// Default <see cref="IProcessTreeTerminator"/>: calls .NET 11's public
/// <c>Process.Kill(entireProcessTree: true)</c> overload.
/// <para>
/// Limitation: this only terminates descendants the OS still attributes to the live root process.
/// If the root has already exited, or descendants escaped ancestry / were reparented, they cannot
/// be reliably located or terminated here. No process-name killing, no stale-PID guessing, and no
/// scanning of unrelated processes is performed.
/// </para>
/// </summary>
internal sealed class ProcessTreeTerminator : IProcessTreeTerminator
{
    /// <summary>Shared default instance.</summary>
    internal static readonly ProcessTreeTerminator Default = new();

    /// <inheritdoc />
    public bool IsTreeTerminationSupported => true;

    /// <inheritdoc />
    public void TerminateTree(Process process)
    {
        if (process is null) throw new ArgumentNullException(nameof(process));
        process.Kill(entireProcessTree: true);
    }
}
