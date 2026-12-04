using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SharpCoder.Cli;

/// <summary>Outcome of invoking the host <c>docker</c> or <c>podman</c> CLI process.</summary>
internal sealed record ContainerProcessResult(
    int? ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut,
    bool ExecutableNotFound = false);

/// <summary>Test seam for running <c>docker</c> / <c>podman</c> subprocesses.</summary>
internal interface IContainerProcessRunner
{
    Task<ContainerProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        int timeoutMs,
        CancellationToken ct = default);

    /// <summary>Best-effort synchronous invocation used from <c>AppDomain.ProcessExit</c>.</summary>
    void TryRunSync(string fileName, IReadOnlyList<string> arguments, int timeoutMs);
}

/// <summary>Production process runner that launches <c>docker</c> or <c>podman</c> with clean pipe draining.</summary>
internal sealed class SystemContainerProcessRunner : IContainerProcessRunner
{
    internal static readonly SystemContainerProcessRunner Instance = new();

    public async Task<ContainerProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        int timeoutMs,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new ContainerProcessResult(null, string.Empty, $"Executable '{fileName}' was not found.", false, ExecutableNotFound: true);
        }

        if (process is null)
            return new ContainerProcessResult(null, string.Empty, $"Failed to start '{fileName}'.", false);

        using (process)
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            var exitSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler onExit = (_, _) => exitSignal.TrySetResult(true);
            process.EnableRaisingEvents = true;
            process.Exited += onExit;
            try
            {
                if (SafeHasExited(process))
                    exitSignal.TrySetResult(true);

                using var timeoutCts = new CancellationTokenSource();
                var delayTask = Task.Delay(timeoutMs > 0 ? timeoutMs : 30_000, timeoutCts.Token);
                var cancelSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var cancelReg = ct.Register(() => cancelSignal.TrySetResult(true));

                var done = Task.WhenAll(Settle(exitSignal.Task), Settle(stdoutTask), Settle(stderrTask));
                var winner = await Task.WhenAny(done, delayTask, cancelSignal.Task).ConfigureAwait(false);

                timeoutCts.Cancel();
                Observe(delayTask);

                if (ct.IsCancellationRequested)
                {
                    TryKill(process);
                    await AwaitShortDrainAsync(stdoutTask, stderrTask).ConfigureAwait(false);
                    throw new OperationCanceledException(ct);
                }

                if (winner == delayTask)
                {
                    TryKill(process);
                    await AwaitShortDrainAsync(stdoutTask, stderrTask).ConfigureAwait(false);
                    return new ContainerProcessResult(
                        ExitCode: null,
                        StandardOutput: CompletedText(stdoutTask),
                        StandardError: CompletedText(stderrTask),
                        TimedOut: true);
                }

                int? exitCode = SafeHasExited(process) ? SafeExitCode(process) : null;
                return new ContainerProcessResult(
                    ExitCode: exitCode,
                    StandardOutput: CompletedText(stdoutTask),
                    StandardError: CompletedText(stderrTask),
                    TimedOut: false);
            }
            finally
            {
                try { process.Exited -= onExit; } catch (Exception) { }
            }
        }
    }

    public void TryRunSync(string fileName, IReadOnlyList<string> arguments, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in arguments)
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);
            if (process is null) return;
            if (!process.WaitForExit(timeoutMs))
                TryKill(process);
        }
        catch (Exception)
        {
            // Best-effort cleanup during ProcessExit.
        }
    }

    private static async Task AwaitShortDrainAsync(Task<string> stdoutTask, Task<string> stderrTask)
    {
        var drains = Task.WhenAll(Settle(stdoutTask), Settle(stderrTask));
        var delay = Task.Delay(1500);
        await Task.WhenAny(drains, delay).ConfigureAwait(false);
    }

    private static string CompletedText(Task<string> task) =>
        task.Status == TaskStatus.RanToCompletion ? task.Result : string.Empty;

    private static bool SafeHasExited(Process process)
    {
        try { return process.HasExited; }
        catch (Exception) { return true; }
    }

    private static int? SafeExitCode(Process process)
    {
        try { return process.ExitCode; }
        catch (Exception) { return null; }
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception) { }
    }

    private static async Task Settle(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static void Observe(Task task) => _ = Settle(task);
}
