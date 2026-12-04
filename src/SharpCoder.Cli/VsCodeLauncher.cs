using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SharpCoder.Cli;

/// <summary>
/// Launches Visual Studio Code on the CLI workdir for the REPL <c>/code [path]</c> command. This is
/// a human-run host command rather than an agent tool, so it always starts on the host even when a
/// container sandbox is active. The <c>code</c> CLI is resolved from an explicit override,
/// <c>SHARPCODER_CODE</c> (for <c>code-insiders</c>, <c>codium</c>, <c>cursor</c>, an absolute
/// path, …) or <c>code</c> on <c>PATH</c>. On Windows the <c>code.cmd</c> shim is located through
/// <c>PATH</c>+<c>PATHEXT</c> or the default per-user/system install folders and invoked through
/// <c>cmd.exe</c>, because <c>CreateProcess</c> cannot execute batch shims directly.
/// </summary>
internal static class VsCodeLauncher
{
    /// <summary>Environment variable that overrides the VS Code command line.</summary>
    internal const string CodeEnvVariable = "SHARPCODER_CODE";

    internal sealed record LaunchResult(bool Succeeded, string? ErrorMessage = null);

    /// <summary>Starts the process described by <paramref name="startInfo"/> and returns its exit code.</summary>
    internal delegate Task<int> ProcessRunner(ProcessStartInfo startInfo, CancellationToken cancellationToken);

    /// <summary>
    /// Resolves the VS Code command line: an explicit override, then <see cref="CodeEnvVariable"/>,
    /// then the plain <c>code</c> command.
    /// </summary>
    internal static string ResolveCodeCommand(string? overrideCommand = null, Func<string, string?>? getEnv = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideCommand))
            return overrideCommand.Trim();

        var env = getEnv ?? Environment.GetEnvironmentVariable;
        var configured = env(CodeEnvVariable);
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim();

        return "code";
    }

    /// <summary>
    /// Resolves the folder or file to open: the workdir itself when <paramref name="path"/> is
    /// empty, otherwise a path relative to the workdir (or absolute). The target must exist.
    /// </summary>
    internal static string ResolveTarget(string workDirectory, string? path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workDirectory);
        var root = Path.GetFullPath(workDirectory);
        if (string.IsNullOrWhiteSpace(path))
            return root;

        var candidate = Path.IsPathRooted(path) ? path : Path.Combine(root, path);
        var full = Path.GetFullPath(candidate);
        if (!Directory.Exists(full) && !File.Exists(full))
        {
            throw new FileNotFoundException(
                $"'{path}' does not exist; /code opens the workdir or an existing file/folder inside it.",
                full);
        }

        return full;
    }

    /// <summary>
    /// Builds a <see cref="ProcessStartInfo"/> that runs the resolved VS Code command with the
    /// target folder/file as its only argument and the workdir as the working directory.
    /// </summary>
    internal static ProcessStartInfo BuildProcessStartInfo(
        string command,
        string target,
        string workDirectory,
        bool? isWindows = null,
        string? pathEnv = null,
        string? pathExtEnv = null,
        string? localAppDataEnv = null,
        string? programFilesEnv = null,
        Func<string, bool>? fileExists = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(workDirectory);
        var windows = isWindows ?? OperatingSystem.IsWindows();
        pathEnv ??= Environment.GetEnvironmentVariable("PATH");
        pathExtEnv ??= Environment.GetEnvironmentVariable("PATHEXT");
        localAppDataEnv ??= Environment.GetEnvironmentVariable("LOCALAPPDATA");
        programFilesEnv ??= Environment.GetEnvironmentVariable("ProgramFiles");
        fileExists ??= File.Exists;

        var (executable, args) = ExternalEditorLauncher.SplitCommandLine(command);

        if (windows)
        {
            var resolved = ExternalEditorLauncher.ResolveWindowsExecutable(executable, pathEnv, pathExtEnv, fileExists)
                ?? ResolveWindowsInstall(executable, localAppDataEnv, programFilesEnv, fileExists);
            if (resolved is null)
            {
                throw new FileNotFoundException(
                    $"VS Code command '{executable}' was not found on PATH or in the default install folders; " +
                    "reinstall VS Code with 'Add to PATH' checked or set " + CodeEnvVariable + " to the full path of code.cmd.");
            }

            var extension = Path.GetExtension(resolved);
            if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            {
                var cmdArgs = new List<string>(args.Count + 2) { ExternalEditorLauncher.QuoteForCmd(resolved) };
                for (var i = 0; i < args.Count; i++)
                    cmdArgs.Add(ExternalEditorLauncher.QuoteForCmd(args[i]));
                cmdArgs.Add(ExternalEditorLauncher.QuoteForCmd(target));

                var comSpec = Environment.GetEnvironmentVariable("COMSPEC");
                var cmdExe = string.IsNullOrWhiteSpace(comSpec) ? "cmd.exe" : comSpec;
                return new ProcessStartInfo(cmdExe)
                {
                    Arguments = $"/d /s /c \"{string.Join(' ', cmdArgs)}\"",
                    UseShellExecute = false,
                    WorkingDirectory = workDirectory,
                };
            }

            executable = resolved;
        }

        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = workDirectory,
        };
        for (var i = 0; i < args.Count; i++)
            psi.ArgumentList.Add(args[i]);
        psi.ArgumentList.Add(target);
        return psi;
    }

    /// <summary>
    /// Runs <c>code &lt;workdir&gt;</c> (or <c>code &lt;path&gt;</c>) and waits for the CLI to hand
    /// the window off and exit. Launch failures are reported as an unsuccessful result rather than
    /// thrown, so the REPL keeps running.
    /// </summary>
    internal static async Task<LaunchResult> LaunchAsync(
        string workDirectory,
        string? path = null,
        string? commandOverride = null,
        ProcessRunner? runner = null,
        CancellationToken cancellationToken = default,
        bool? isWindows = null)
    {
        runner ??= RunAsync;
        try
        {
            var target = ResolveTarget(workDirectory, path);
            var command = ResolveCodeCommand(commandOverride);
            var psi = BuildProcessStartInfo(command, target, Path.GetFullPath(workDirectory), isWindows);
            var exitCode = await runner(psi, cancellationToken).ConfigureAwait(false);
            return exitCode == 0
                ? new LaunchResult(true)
                : new LaunchResult(false, $"VS Code command '{command}' exited with code {exitCode}.");
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or
                                   Win32Exception or IOException or UnauthorizedAccessException or
                                   NotSupportedException or InvalidOperationException)
        {
            var hint = $" Set {CodeEnvVariable} to the VS Code command line to override.";
            return new LaunchResult(false, $"Could not open VS Code: {ex.Message}{hint}");
        }
    }

    private static async Task<int> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start the VS Code process.");
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }

    private static string? ResolveWindowsInstall(
        string executable,
        string? localAppDataEnv,
        string? programFilesEnv,
        Func<string, bool> fileExists)
    {
        if (Path.HasExtension(executable) || executable.IndexOfAny(['\\', '/', ':']) >= 0)
            return null;

        var roots = new[]
        {
            string.IsNullOrWhiteSpace(localAppDataEnv) ? null : Path.Combine(localAppDataEnv, "Programs", "Microsoft VS Code", "bin"),
            string.IsNullOrWhiteSpace(programFilesEnv) ? null : Path.Combine(programFilesEnv, "Microsoft VS Code", "bin"),
        };

        foreach (var root in roots)
        {
            if (root is null)
                continue;
            var candidate = Path.Combine(root, executable + ".cmd");
            if (fileExists(candidate))
                return candidate;
        }

        return null;
    }
}
