using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace SharpCoder.Cli;

/// <summary>Outcome of a single host-side <c>git</c> invocation.</summary>
internal sealed record HostGitProcessResult(
    int? ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut,
    bool ExecutableNotFound = false);

/// <summary>Test seam for launching host <c>git</c> commands without spawning real processes.</summary>
internal interface IHostGitRunner
{
    Task<HostGitProcessResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        int timeoutMs,
        CancellationToken ct = default);
}

/// <summary>Production host <c>git</c> runner using direct argv (no shell) and UTF-8 pipe capture.</summary>
internal sealed class SystemHostGitRunner : IHostGitRunner
{
    internal static readonly SystemHostGitRunner Instance = new();

    public async Task<HostGitProcessResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        int timeoutMs,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // Prevent git from hanging on terminal-only username/password prompts while still allowing
        // GUI credential managers (Git Credential Manager) and GPG pinentry dialogs to work.
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new HostGitProcessResult(null, string.Empty, "Executable 'git' was not found on PATH.", false, ExecutableNotFound: true);
        }

        if (process is null)
            return new HostGitProcessResult(null, string.Empty, "Failed to start 'git'.", false);

        using (process)
        {
            // Close stdin immediately so git never waits on redirected standard input.
            try { process.StandardInput.Close(); } catch (Exception) { }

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
                var delayTask = Task.Delay(timeoutMs > 0 ? timeoutMs : 120_000, timeoutCts.Token);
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
                    return new HostGitProcessResult(
                        ExitCode: null,
                        StandardOutput: CompletedText(stdoutTask),
                        StandardError: CompletedText(stderrTask),
                        TimedOut: true);
                }

                int? exitCode = SafeHasExited(process) ? SafeExitCode(process) : null;
                return new HostGitProcessResult(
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

    private static async Task AwaitShortDrainAsync(Task<string> stdoutTask, Task<string> stderrTask)
    {
        var drains = Task.WhenAll(Settle(stdoutTask), Settle(stderrTask));
        await Task.WhenAny(drains, Task.Delay(1500)).ConfigureAwait(false);
    }

    private static string CompletedText(Task<string> task) =>
        task.Status == TaskStatus.RanToCompletion ? task.Result : string.Empty;

    private static bool SafeHasExited(Process process)
    {
        try { return process.HasExited; } catch (Exception) { return true; }
    }

    private static int? SafeExitCode(Process process)
    {
        try { return process.ExitCode; } catch (Exception) { return null; }
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { }
    }

    private static async Task Settle(Task task)
    {
        try { await task.ConfigureAwait(false); } catch (Exception) { }
    }

    private static void Observe(Task task) => _ = Settle(task);
}

/// <summary>
/// CLI-only host-side Git tools (<c>git_commit</c>, <c>git_push</c>, <c>git_fetch</c>, <c>git_pull</c>)
/// registered when running inside a container sandbox so PGP commit signing (via host <c>~/.gitconfig</c>)
/// and authenticated remote operations (via host Git Credential Manager or SSH agent) work without ever
/// exposing keys or tokens inside the container.
/// <para>
/// Every tool here is in <see cref="ToolAuthorizationPolicy.AlwaysPromptTools"/> and always requires
/// interactive one-time confirmation. Repo-local hooks and <c>core.fsmonitor</c> are disabled on every
/// call, and local <c>.git/config</c> is audited before running to reject execution-bearing keys.
/// </para>
/// </summary>
internal sealed class HostGitTools : IDisposable
{
    internal const int DefaultTimeoutMs = 120_000;
    private const int MaxOutputChars = 16_000;

    private static readonly Regex SafeRemoteNameRegex = new("^[A-Za-z0-9._-]+$", RegexOptions.Compiled);
    private static readonly Regex SafeBranchNameRegex = new("^[A-Za-z0-9._/-]+$", RegexOptions.Compiled);

    /// <summary>
    /// Repo-local <c>.git/config</c> keys that can trigger arbitrary host command execution or
    /// include external config files. Any of these found in <c>&lt;workDir&gt;/.git/config</c>
    /// causes host Git tools to fail closed. (Global <c>~/.gitconfig</c> is trusted and unaffected.)
    /// </summary>
    private static readonly HashSet<string> BlockedExactConfigKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "core.sshcommand",
        "core.editor",
        "core.pager",
        "core.fsmonitor",
        "core.hookspath",
        "core.askpass",
        "core.gitproxy",
        "core.attributesfile",
        "gpg.program",
        "gpg.ssh.program",
        "gpg.x509.program",
        "gpg.openpgp.program",
        "credential.helper",
        "diff.external",
        "sequence.editor",
        "include.path",
        "uploadpack.packobjectshook",
        "remote.receivepack",
        "remote.uploadpack",
    };

    private static readonly string[] BlockedConfigKeyPrefixes =
    [
        "alias.",
        "credential.",
        "includeif.",
    ];

    private static readonly string[] BlockedConfigKeySuffixes =
    [
        ".clean",
        ".smudge",
        ".process",
        ".driver",
        ".textconv",
        ".command",
        ".helper",
        ".path",
    ];

    private readonly string _workDirectory;
    private readonly string? _virtualWorkDirectory;
    private readonly IHostGitRunner _runner;
    private readonly Action? _pauseStatus;
    private readonly Action? _resumeStatus;
    private readonly string _emptyHooksDirectory;

    public HostGitTools(
        string workDirectory,
        string? virtualWorkDirectory,
        IHostGitRunner? runner = null,
        Action? pauseStatus = null,
        Action? resumeStatus = null)
    {
        _workDirectory = Path.GetFullPath(workDirectory);
        _virtualWorkDirectory = virtualWorkDirectory;
        _runner = runner ?? SystemHostGitRunner.Instance;
        _pauseStatus = pauseStatus;
        _resumeStatus = resumeStatus;

        // Create a dedicated empty directory for `-c core.hooksPath=<dir>` so repo hooks are
        // cleanly disabled across Windows, macOS, and Linux without platform-specific null devices.
        _emptyHooksDirectory = Path.Combine(Path.GetTempPath(), $"sharpcoder-nohooks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_emptyHooksDirectory);

        Tools =
        [
            AIFunctionFactory.Create(git_commit),
            AIFunctionFactory.Create(git_push),
            AIFunctionFactory.Create(git_fetch),
            AIFunctionFactory.Create(git_pull),
        ];
    }

    /// <summary>The four host-side Git tools to register on <c>AgentOptions.CustomTools</c>.</summary>
    public IReadOnlyList<AITool> Tools { get; }

    /// <summary>True when <paramref name="workDirectory"/> has a <c>.git</c> directory or file.</summary>
    internal static bool IsGitWorkspace(string workDirectory)
    {
        var full = Path.GetFullPath(workDirectory);
        var dotGit = Path.Combine(full, ".git");
        return Directory.Exists(dotGit) || File.Exists(dotGit);
    }

    [Description("Creates a Git commit on the host using the developer's host ~/.gitconfig (including PGP signing when configured). Repo-local hooks are disabled. Always prompts the developer for one-time confirmation. Pass specific workspace file paths in 'files' to stage them, or set 'all=true' to stage tracked modified/deleted files (never sweeps untracked files automatically); omit both to commit already-staged changes.")]
    public async Task<string> git_commit(
        [Description("Non-empty commit message")] string message,
        [Description("Optional list of workspace file paths to stage before committing (relative or container /workspace/... paths)")] string[]? files = null,
        [Description("When true and 'files' is omitted, stage all tracked modified/deleted files (git add -u) before committing")] bool all = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(message))
            return "Error: commit message cannot be empty.";
        if (message.Contains('\0'))
            return "Error: commit message cannot contain NUL characters.";

        if (AuditLocalGitConfig(_workDirectory) is { } auditError)
            return auditError;

        List<string>? normalizedFiles = null;
        if (files is { Length: > 0 })
        {
            normalizedFiles = new List<string>(files.Length);
            foreach (var rawFile in files)
            {
                if (!TryResolveWorkspaceRelativePath(rawFile, out var relPath, out var pathError))
                    return $"Error: {pathError}";
                normalizedFiles.Add(relPath);
            }
        }

        return await RunWithPausedUiAsync(async () =>
        {
            if (normalizedFiles is { Count: > 0 })
            {
                var addArgs = new List<string> { "add", "--" };
                addArgs.AddRange(normalizedFiles);
                var addResult = await RunHardenedGitAsync(addArgs, ct).ConfigureAwait(false);
                if (addResult.TimedOut)
                    return FormatTimeout("git add");
                if (addResult.ExitCode != 0)
                    return FormatFailure("git add", addResult);
            }
            else if (all)
            {
                var addResult = await RunHardenedGitAsync(["add", "-u"], ct).ConfigureAwait(false);
                if (addResult.TimedOut)
                    return FormatTimeout("git add -u");
                if (addResult.ExitCode != 0)
                    return FormatFailure("git add -u", addResult);
            }

            var commitResult = await RunHardenedGitAsync(
                ["commit", "--no-verify", "-m", message],
                ct).ConfigureAwait(false);
            if (commitResult.TimedOut)
                return FormatTimeout("git commit (if GPG pinentry or a security key was waiting for confirmation, retry once ready)");
            if (commitResult.ExitCode != 0)
                return FormatFailure("git commit", commitResult);

            // Inspect the resulting commit hash and signature status (%G?: G=good, U=good untrusted, N=unsigned, etc.).
            var verify = await RunHardenedGitAsync(
                ["log", "-1", "--format=%H|%h|%G?|%GS|%s"],
                ct).ConfigureAwait(false);

            var sb = new StringBuilder();
            sb.AppendLine("Commit succeeded on host.");
            if (verify.ExitCode == 0 && !string.IsNullOrWhiteSpace(verify.StandardOutput))
            {
                var parts = verify.StandardOutput.Trim().Split('|', 5);
                if (parts.Length == 5)
                {
                    var fullHash = parts[0].Trim();
                    var shortHash = parts[1].Trim();
                    var sigCode = parts[2].Trim();
                    var signer = parts[3].Trim();
                    var subject = parts[4].Trim();
                    var sigLabel = sigCode switch
                    {
                        "G" => $"signed (good signature: {signer})",
                        "U" => $"signed (good signature, untrusted validity: {signer})",
                        "X" => $"signed (expired signature: {signer})",
                        "Y" => $"signed (expired key: {signer})",
                        "R" => $"signed (revoked key: {signer})",
                        "E" => "signed (signature could not be checked)",
                        "B" => "BAD signature",
                        _ => "unsigned (no commit.gpgsign configured in host ~/.gitconfig)",
                    };
                    sb.AppendLine($"Commit: {shortHash} ({fullHash})");
                    sb.AppendLine($"Signature: {sigLabel}");
                    sb.AppendLine($"Subject: {subject}");
                }
            }
            AppendOutput(sb, commitResult);
            return sb.ToString().TrimEnd();
        }).ConfigureAwait(false);
    }

    [Description("Pushes a local branch to a remote repository on the host using the developer's host Git credentials. Force-push and remote branch deletion are permanently disabled. Always prompts the developer for one-time confirmation.")]
    public async Task<string> git_push(
        [Description("Remote name (default: 'origin')")] string? remote = null,
        [Description("Local branch name to push (default: current HEAD branch)")] string? branch = null,
        [Description("When true, pass -u (--set-upstream) to track the remote branch")] bool setUpstream = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (AuditLocalGitConfig(_workDirectory) is { } auditError)
            return auditError;

        var effectiveRemote = string.IsNullOrWhiteSpace(remote) ? "origin" : remote.Trim();
        if (!IsValidRemoteName(effectiveRemote))
            return $"Error: invalid remote name '{effectiveRemote}'.";

        string effectiveBranch;
        if (string.IsNullOrWhiteSpace(branch))
        {
            var head = await RunHardenedGitAsync(["symbolic-ref", "--quiet", "--short", "HEAD"], ct).ConfigureAwait(false);
            if (head.ExitCode != 0 || string.IsNullOrWhiteSpace(head.StandardOutput))
                return "Error: HEAD is detached or current branch could not be determined. Pass an explicit branch name.";
            effectiveBranch = head.StandardOutput.Trim();
        }
        else
        {
            effectiveBranch = branch.Trim();
        }

        if (!IsValidBranchName(effectiveBranch))
            return $"Error: invalid branch name '{effectiveBranch}'. Force-push ('+'), refspecs (':'), and flags ('-') are not allowed.";

        return await RunWithPausedUiAsync(async () =>
        {
            var args = new List<string> { "push", "--no-verify" };
            if (setUpstream)
                args.Add("-u");
            args.Add("--");
            args.Add(effectiveRemote);
            args.Add($"refs/heads/{effectiveBranch}");

            var result = await RunHardenedGitAsync(args, ct).ConfigureAwait(false);
            if (result.TimedOut)
                return FormatTimeout("git push");
            if (result.ExitCode != 0)
                return FormatFailure("git push", result);

            var sb = new StringBuilder();
            sb.AppendLine($"Push succeeded on host ({effectiveRemote} {effectiveBranch}).");
            AppendOutput(sb, result);
            return sb.ToString().TrimEnd();
        }).ConfigureAwait(false);
    }

    [Description("Fetches refs and objects from a remote repository on the host using the developer's host Git credentials. Always prompts the developer for one-time confirmation.")]
    public async Task<string> git_fetch(
        [Description("Remote name (default: 'origin')")] string? remote = null,
        [Description("Optional branch name to fetch (omit to fetch default refspecs for the remote)")] string? branch = null,
        [Description("When true, pass --prune to remove stale remote-tracking refs")] bool prune = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (AuditLocalGitConfig(_workDirectory) is { } auditError)
            return auditError;

        var effectiveRemote = string.IsNullOrWhiteSpace(remote) ? "origin" : remote.Trim();
        if (!IsValidRemoteName(effectiveRemote))
            return $"Error: invalid remote name '{effectiveRemote}'.";

        string? effectiveBranch = null;
        if (!string.IsNullOrWhiteSpace(branch))
        {
            effectiveBranch = branch.Trim();
            if (!IsValidBranchName(effectiveBranch))
                return $"Error: invalid branch name '{effectiveBranch}'.";
        }

        return await RunWithPausedUiAsync(async () =>
        {
            var args = new List<string> { "fetch" };
            if (prune)
                args.Add("--prune");
            args.Add("--");
            args.Add(effectiveRemote);
            if (effectiveBranch is not null)
                args.Add(effectiveBranch);

            var result = await RunHardenedGitAsync(args, ct).ConfigureAwait(false);
            if (result.TimedOut)
                return FormatTimeout("git fetch");
            if (result.ExitCode != 0)
                return FormatFailure("git fetch", result);

            var sb = new StringBuilder();
            sb.AppendLine($"Fetch succeeded on host ({effectiveRemote}{(effectiveBranch is not null ? " " + effectiveBranch : string.Empty)}).");
            AppendOutput(sb, result);
            return sb.ToString().TrimEnd();
        }).ConfigureAwait(false);
    }

    [Description("Pulls changes from a remote repository on the host using the developer's host Git credentials. Repo-local hooks are disabled. If merge or rebase conflicts occur, does NOT auto-abort — returns the list of unmerged paths so you can resolve conflicts in the workspace and then commit with git_commit. Always prompts the developer for one-time confirmation.")]
    public async Task<string> git_pull(
        [Description("Remote name (default: 'origin')")] string? remote = null,
        [Description("Optional branch name to pull (omit to use current branch's upstream)")] string? branch = null,
        [Description("When true, pass --rebase instead of --no-rebase")] bool rebase = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (AuditLocalGitConfig(_workDirectory) is { } auditError)
            return auditError;

        var effectiveRemote = string.IsNullOrWhiteSpace(remote) ? "origin" : remote.Trim();
        if (!IsValidRemoteName(effectiveRemote))
            return $"Error: invalid remote name '{effectiveRemote}'.";

        string? effectiveBranch = null;
        if (!string.IsNullOrWhiteSpace(branch))
        {
            effectiveBranch = branch.Trim();
            if (!IsValidBranchName(effectiveBranch))
                return $"Error: invalid branch name '{effectiveBranch}'.";
        }

        return await RunWithPausedUiAsync(async () =>
        {
            var args = new List<string> { "pull", rebase ? "--rebase" : "--no-rebase" };
            if (!string.IsNullOrWhiteSpace(remote) || effectiveBranch is not null)
            {
                args.Add("--");
                args.Add(effectiveRemote);
                if (effectiveBranch is not null)
                    args.Add(effectiveBranch);
            }

            var result = await RunHardenedGitAsync(args, ct).ConfigureAwait(false);
            if (result.TimedOut)
                return FormatTimeout("git pull");

            if (result.ExitCode != 0)
            {
                var unmerged = await RunHardenedGitAsync(
                    ["diff", "--name-only", "--diff-filter=U"],
                    ct).ConfigureAwait(false);
                var conflictFiles = unmerged.ExitCode == 0
                    ? unmerged.StandardOutput
                        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                        .Select(l => l.Trim())
                        .Where(l => l.Length > 0)
                        .ToArray()
                    : Array.Empty<string>();

                var sb = new StringBuilder();
                if (conflictFiles.Length > 0)
                {
                    sb.AppendLine($"git pull stopped with {conflictFiles.Length} conflicted file(s) (not aborted):");
                    foreach (var file in conflictFiles)
                        sb.AppendLine($"  - {file}");
                    sb.AppendLine("Resolve the conflicts using the file tools, then commit with git_commit.");
                }
                else
                {
                    sb.AppendLine($"Error: git pull failed (exit code {result.ExitCode?.ToString() ?? "unknown"}).");
                }
                AppendOutput(sb, result);
                return sb.ToString().TrimEnd();
            }

            var ok = new StringBuilder();
            ok.AppendLine("Pull succeeded on host.");
            AppendOutput(ok, result);
            return ok.ToString().TrimEnd();
        }).ConfigureAwait(false);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_emptyHooksDirectory))
                Directory.Delete(_emptyHooksDirectory, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort temp cleanup.
        }
    }

    // ------------------------------------------------------------------
    // Interactive authorization preview (read-only, bounded, best-effort)
    // ------------------------------------------------------------------

    private const int PreviewTimeoutMs = 4_000;
    private const int MaxPreviewLines = 15;

    /// <summary>
    /// Builds extra read-only preview lines for the interactive tool-authorization panel before the
    /// developer approves <c>git_commit</c> or <c>git_push</c>. Returns empty on any error or when
    /// local <c>.git/config</c> fails the security audit (never spawns git on an untrusted config).
    /// </summary>
    internal async Task<IReadOnlyList<(string Label, IReadOnlyList<string> Lines)>> BuildAuthorizationPreviewAsync(
        ToolAuthorizationContext context,
        CancellationToken ct)
    {
        if (context.ToolName is not ("git_commit" or "git_push"))
            return [];

        if (AuditLocalGitConfig(_workDirectory) is not null)
            return [];

        try
        {
            return context.ToolName switch
            {
                "git_commit" => await BuildCommitPreviewAsync(ct).ConfigureAwait(false),
                "git_push" => await BuildPushPreviewAsync(context, ct).ConfigureAwait(false),
                _ => [],
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<(string Label, IReadOnlyList<string> Lines)>> BuildCommitPreviewAsync(CancellationToken ct)
    {
        var status = await RunHardenedGitAsync(["status", "--short", "--branch"], PreviewTimeoutMs, ct).ConfigureAwait(false);
        if (status.TimedOut || status.ExitCode != 0 || string.IsNullOrWhiteSpace(status.StandardOutput))
            return [];

        var allLines = status.StandardOutput
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd())
            .Where(l => l.Length > 0)
            .ToList();

        if (allLines.Count == 0)
            return [];

        var preview = allLines.Take(MaxPreviewLines).ToList();
        if (allLines.Count > MaxPreviewLines)
            preview.Add($"… ({allLines.Count - MaxPreviewLines} more)");

        return [("workspace status (git status --short --branch)", preview)];
    }

    private async Task<IReadOnlyList<(string Label, IReadOnlyList<string> Lines)>> BuildPushPreviewAsync(
        ToolAuthorizationContext context,
        CancellationToken ct)
    {
        var remote = GetStringArg(context, "remote");
        var effectiveRemote = string.IsNullOrWhiteSpace(remote) ? "origin" : remote.Trim();
        if (!IsValidRemoteName(effectiveRemote))
            return [];

        var branch = GetStringArg(context, "branch");
        string? effectiveBranch = null;
        if (!string.IsNullOrWhiteSpace(branch))
        {
            effectiveBranch = branch.Trim();
        }
        else
        {
            var head = await RunHardenedGitAsync(["symbolic-ref", "--quiet", "--short", "HEAD"], PreviewTimeoutMs, ct).ConfigureAwait(false);
            if (!head.TimedOut && head.ExitCode == 0 && !string.IsNullOrWhiteSpace(head.StandardOutput))
                effectiveBranch = head.StandardOutput.Trim();
        }

        if (string.IsNullOrWhiteSpace(effectiveBranch) || !IsValidBranchName(effectiveBranch))
            return [];

        var sections = new List<(string Label, IReadOnlyList<string> Lines)>
        {
            ("target", [$"{effectiveRemote} → refs/heads/{effectiveBranch}"]),
        };

        // Try commits ahead of the remote tracking ref first (`<remote>/<branch>..refs/heads/<branch>`),
        // falling back to `@{u}..HEAD`, and finally recent local commits if pushing a brand-new branch.
        var range = $"refs/remotes/{effectiveRemote}/{effectiveBranch}..refs/heads/{effectiveBranch}";
        var log = await RunHardenedGitAsync(["log", "--oneline", "--max-count=16", range], PreviewTimeoutMs, ct).ConfigureAwait(false);
        var label = $"commits to push ({effectiveRemote}/{effectiveBranch}..{effectiveBranch})";

        if (log.TimedOut || log.ExitCode != 0)
        {
            log = await RunHardenedGitAsync(["log", "--oneline", "--max-count=16", "@{u}..HEAD"], PreviewTimeoutMs, ct).ConfigureAwait(false);
            label = "commits to push (@{u}..HEAD)";
        }

        if (log.TimedOut || log.ExitCode != 0)
        {
            log = await RunHardenedGitAsync(["log", "--oneline", "--max-count=5", $"refs/heads/{effectiveBranch}"], PreviewTimeoutMs, ct).ConfigureAwait(false);
            label = $"new remote branch — recent commits on {effectiveBranch}";
        }

        if (!log.TimedOut && log.ExitCode == 0)
        {
            var commitLines = log.StandardOutput
                .Replace("\r\n", "\n")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.TrimEnd())
                .Where(l => l.Length > 0)
                .ToList();

            if (commitLines.Count == 0)
            {
                sections.Add((label, ["(up to date — no unpushed commits)"]));
            }
            else if (commitLines.Count > MaxPreviewLines)
            {
                var truncated = commitLines.Take(MaxPreviewLines).ToList();
                truncated.Add("… (more commits)");
                sections.Add((label, truncated));
            }
            else
            {
                sections.Add((label, commitLines));
            }
        }

        return sections;
    }

    private static string? GetStringArg(ToolAuthorizationContext context, string name) =>
        context.Arguments.TryGetValue(name, out var value) ? value?.ToString() : null;

    // ------------------------------------------------------------------
    // Security validation & hardened git invocation
    // ------------------------------------------------------------------

    /// <summary>
    /// Inspects <c>&lt;workDir&gt;/.git/config</c> directly (without invoking git) and returns a
    /// refusal error message if the file contains any execution-bearing or config-including keys
    /// that could escape the container sandbox onto the host.
    /// </summary>
    internal static string? AuditLocalGitConfig(string workDirectory)
    {
        var fullWorkDir = Path.GetFullPath(workDirectory);
        var dotGit = Path.Combine(fullWorkDir, ".git");
        string? configPath = null;

        if (Directory.Exists(dotGit))
        {
            if (IsReparsePoint(dotGit))
                return "Security refusal: .git is a symlink/reparse point; refusing to run host git.";
            configPath = Path.Combine(dotGit, "config");
        }
        else if (File.Exists(dotGit))
        {
            // Worktree or submodule .git pointer file: refuse host execution if it points outside
            // the workdir or cannot be verified cleanly.
            return "Security refusal: .git is a pointer file (worktree/submodule) rather than a regular directory; run git manually on the host.";
        }
        else
        {
            return "Error: work directory is not a Git repository (.git not found).";
        }

        if (!File.Exists(configPath))
            return null;
        if (IsReparsePoint(configPath))
            return "Security refusal: .git/config is a symlink/reparse point; refusing to run host git.";

        string text;
        try
        {
            text = File.ReadAllText(configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Security refusal: could not read local .git/config to audit it ({ex.Message}).";
        }

        var blockedFound = FindBlockedLocalConfigKeys(text);
        if (blockedFound.Count > 0)
        {
            return "Security refusal: local .git/config defines execution-bearing or include key(s) " +
                   $"({string.Join(", ", blockedFound)}) that could execute untrusted code on the host. " +
                   "Inspect .git/config and run git manually on the host if trusted.";
        }

        return null;
    }

    /// <summary>Parses a git INI config file and returns any blocked keys found.</summary>
    internal static IReadOnlyList<string> FindBlockedLocalConfigKeys(string configText)
    {
        var blocked = new List<string>();
        string? currentSection = null;
        string? currentSubSection = null;

        foreach (var rawLine in configText.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] is '#' or ';')
                continue;

            if (line[0] == '[')
            {
                var closeIdx = line.IndexOf(']');
                if (closeIdx <= 1)
                    continue;
                var header = line[1..closeIdx].Trim();
                var spaceIdx = header.IndexOfAny([' ', '\t']);
                if (spaceIdx < 0)
                {
                    currentSection = header.ToLowerInvariant();
                    currentSubSection = null;
                }
                else
                {
                    currentSection = header[..spaceIdx].Trim().ToLowerInvariant();
                    currentSubSection = header[(spaceIdx + 1)..].Trim().Trim('"');
                }

                // Git allows a key/value on the same line immediately after `]`, e.g. `[core] sshCommand = ...`.
                var remainder = line[(closeIdx + 1)..].Trim();
                if (remainder.Length == 0 || remainder[0] is '#' or ';')
                    continue;
                line = remainder;
            }

            if (currentSection is null)
                continue;

            var eqIdx = line.IndexOf('=');
            var keyName = (eqIdx >= 0 ? line[..eqIdx] : line).Trim().ToLowerInvariant();
            if (keyName.Length == 0)
                continue;

            var fullKey = currentSubSection is null
                ? $"{currentSection}.{keyName}"
                : $"{currentSection}.{currentSubSection}.{keyName}";
            var sectionKey = $"{currentSection}.{keyName}";

            if (IsBlockedLocalConfigKey(sectionKey, fullKey))
                blocked.Add(fullKey);
        }

        return blocked;
    }

    private static bool IsBlockedLocalConfigKey(string sectionKey, string fullKey)
    {
        if (BlockedExactConfigKeys.Contains(sectionKey) || BlockedExactConfigKeys.Contains(fullKey))
            return true;

        foreach (var prefix in BlockedConfigKeyPrefixes)
        {
            if (sectionKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                fullKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Block filter.<name>.clean/smudge/process, merge.<name>.driver, diff.<name>.textconv/command, etc.
        if (sectionKey.StartsWith("filter.", StringComparison.OrdinalIgnoreCase) ||
            sectionKey.StartsWith("merge.", StringComparison.OrdinalIgnoreCase) ||
            sectionKey.StartsWith("diff.", StringComparison.OrdinalIgnoreCase) ||
            sectionKey.StartsWith("gpg.", StringComparison.OrdinalIgnoreCase) ||
            sectionKey.StartsWith("remote.", StringComparison.OrdinalIgnoreCase) ||
            sectionKey.StartsWith("uploadpack.", StringComparison.OrdinalIgnoreCase) ||
            sectionKey.StartsWith("receivepack.", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var suffix in BlockedConfigKeySuffixes)
            {
                if (fullKey.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    internal static bool IsValidRemoteName(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        !value.StartsWith('-') &&
        SafeRemoteNameRegex.IsMatch(value);

    internal static bool IsValidBranchName(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        !value.StartsWith('-') &&
        !value.StartsWith('/') &&
        !value.EndsWith('/') &&
        !value.EndsWith('.') &&
        !value.Contains("..", StringComparison.Ordinal) &&
        !value.Contains("//", StringComparison.Ordinal) &&
        !value.Contains("@{", StringComparison.Ordinal) &&
        !value.Contains(':', StringComparison.Ordinal) &&
        !value.Contains('+', StringComparison.Ordinal) &&
        SafeBranchNameRegex.IsMatch(value);

    private bool TryResolveWorkspaceRelativePath(string rawPath, out string relativePath, out string error)
    {
        relativePath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Any(char.IsControl))
        {
            error = $"invalid file path '{rawPath}'.";
            return false;
        }

        var candidate = rawPath.Trim();
        if (candidate.StartsWith('-'))
        {
            error = $"file path '{rawPath}' cannot start with '-'.";
            return false;
        }

        // Map container virtual path (e.g. /workspace/src/Foo.cs) to host workdir.
        if (!string.IsNullOrWhiteSpace(_virtualWorkDirectory))
        {
            var normalizedVirtual = _virtualWorkDirectory.Trim().Replace('\\', '/').TrimEnd('/');
            var normalizedCandidate = candidate.Replace('\\', '/');
            if (string.Equals(normalizedCandidate, normalizedVirtual, StringComparison.Ordinal))
            {
                candidate = ".";
            }
            else if (normalizedCandidate.StartsWith(normalizedVirtual + "/", StringComparison.Ordinal))
            {
                candidate = normalizedCandidate[(normalizedVirtual.Length + 1)..];
            }
            else if (normalizedCandidate.StartsWith('/'))
            {
                error = $"path '{rawPath}' escapes the work directory.";
                return false;
            }
        }

        var full = Path.GetFullPath(Path.IsPathRooted(candidate)
            ? candidate
            : Path.Combine(_workDirectory, candidate));

        if (!WorkspacePaths.IsAtOrUnder(full, _workDirectory))
        {
            error = $"path '{rawPath}' escapes the work directory.";
            return false;
        }

        var rel = Path.GetRelativePath(_workDirectory, full).Replace('\\', '/');
        if (rel == ".git" || rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase))
        {
            error = $"path '{rawPath}' cannot target internal .git metadata.";
            return false;
        }

        relativePath = rel;
        return true;
    }

    private Task<HostGitProcessResult> RunHardenedGitAsync(IReadOnlyList<string> gitSubCommandArgs, CancellationToken ct) =>
        RunHardenedGitAsync(gitSubCommandArgs, DefaultTimeoutMs, ct);

    private Task<HostGitProcessResult> RunHardenedGitAsync(IReadOnlyList<string> gitSubCommandArgs, int timeoutMs, CancellationToken ct)
    {
        var args = new List<string>(gitSubCommandArgs.Count + 6)
        {
            "-c", $"core.hooksPath={_emptyHooksDirectory}",
            "-c", "core.fsmonitor=false",
            "-c", "core.untrackedCache=false",
        };
        args.AddRange(gitSubCommandArgs);
        return _runner.RunAsync(_workDirectory, args, timeoutMs, ct);
    }

    private async Task<string> RunWithPausedUiAsync(Func<Task<string>> action)
    {
        _pauseStatus?.Invoke();
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            _resumeStatus?.Invoke();
        }
    }

    private static string FormatTimeout(string operation) =>
        $"Error: host {operation} timed out after {DefaultTimeoutMs / 1000}s.";

    private static string FormatFailure(string operation, HostGitProcessResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Error: host {operation} failed (exit code {result.ExitCode?.ToString() ?? "unknown"}).");
        AppendOutput(sb, result);
        return sb.ToString().TrimEnd();
    }

    private static void AppendOutput(StringBuilder sb, HostGitProcessResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            sb.AppendLine("--- STDOUT ---");
            sb.AppendLine(Truncate(result.StandardOutput.TrimEnd()));
        }
        if (!string.IsNullOrWhiteSpace(result.StandardError))
        {
            sb.AppendLine("--- STDERR ---");
            sb.AppendLine(Truncate(result.StandardError.TrimEnd()));
        }
    }

    private static string Truncate(string text) =>
        text.Length <= MaxOutputChars ? text : text[..MaxOutputChars] + "\n... (output truncated)";

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return true;
        }
    }
}
