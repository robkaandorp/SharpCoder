using System.Threading;
using System.Threading.Tasks;

namespace SharpCoder.Tools;

/// <summary>Parameters for a single command invocation delegated to an <see cref="ICommandExecutor"/>.</summary>
public sealed class CommandExecutionRequest
{
    /// <summary>The shell command text to execute.</summary>
    public required string Command { get; init; }

    /// <summary>Whole-capture timeout in milliseconds for this invocation.</summary>
    public required int TimeoutMs { get; init; }
}

/// <summary>Captured outcome of a single command executed by an <see cref="ICommandExecutor"/>.</summary>
public sealed class CommandExecutionResult
{
    /// <summary>Observed process exit code, or <see langword="null"/> if the process did not exit cleanly.</summary>
    public int? ExitCode { get; init; }

    /// <summary>Captured standard output text (uncapped; <see cref="BashTools"/> applies its stream cap).</summary>
    public string StandardOutput { get; init; } = string.Empty;

    /// <summary>Captured standard error text (uncapped; <see cref="BashTools"/> applies its stream cap).</summary>
    public string StandardError { get; init; } = string.Empty;

    /// <summary>True when execution exceeded <see cref="CommandExecutionRequest.TimeoutMs"/>.</summary>
    public bool TimedOut { get; init; }

    /// <summary>Optional cleanup or interruption note appended under the diagnostics block.</summary>
    public string? DiagnosticNote { get; init; }
}

/// <summary>
/// Abstraction for executing shell commands on behalf of <see cref="BashTools"/> — for example inside
/// a container sandbox (Docker/Podman) or a test double — while keeping <see cref="BashTools"/>'s
/// pre-flight guard, output capping, timeout validation, and structured metrics intact.
/// </summary>
public interface ICommandExecutor
{
    /// <summary>
    /// Human-readable description of the shell/environment this executor uses (for example
    /// <c>/bin/bash (docker: mcr.microsoft.com/dotnet/sdk:11.0)</c>), surfaced via
    /// <see cref="CodingAgent.ResolvedBashShell"/>.
    /// </summary>
    string ShellDescription { get; }

    /// <summary>
    /// Executes <paramref name="request"/> in a fresh shell invocation with whole-capture timeout.
    /// Implementations must propagate <see cref="System.OperationCanceledException"/> when
    /// <paramref name="ct"/> is cancelled.
    /// </summary>
    Task<CommandExecutionResult> ExecuteAsync(
        CommandExecutionRequest request,
        CancellationToken ct = default);
}
