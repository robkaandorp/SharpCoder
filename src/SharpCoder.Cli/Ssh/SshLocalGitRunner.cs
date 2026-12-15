using System.Diagnostics;
using System.Text;

namespace SharpCoder.Cli;

/// <summary>
/// Pre-dotenv process baseline captured in <c>Program.Main</c> before loading <c>.env</c> files,
/// guaranteeing dotenv variables can never hijack the local <c>git</c> executable or child env.
/// </summary>
internal sealed record PreDotenvProcessBaseline(
    string? TrustedGitExecutable,
    string SanitizedChildPath,
    IReadOnlyDictionary<string, string> AllowlistedChildEnv,
    string? TrustedTempRoot = null)
{
    public static PreDotenvProcessBaseline Capture(string? workDirectory = null)
    {
        var rawPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var gitExe = ResolveTrustedGitExecutable(rawPath, workDirectory);
        var sanitizedPath = BuildSanitizedChildPath(gitExe);

        var env = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string[] allowedKeys = OperatingSystem.IsWindows()
            ? ["SYSTEMROOT", "WINDIR", "COMSPEC", "PATHEXT", "USERPROFILE", "TEMP", "TMP"]
            : ["HOME", "TMPDIR", "LANG", "LC_ALL"];

        foreach (var key in allowedKeys)
        {
            var val = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrEmpty(val))
                env[key] = val;
        }

        string? trustedTemp = null;
        var rawTemp = OperatingSystem.IsWindows()
            ? Environment.GetEnvironmentVariable("TEMP") ?? Environment.GetEnvironmentVariable("TMP")
            : Environment.GetEnvironmentVariable("TMPDIR");
        if (!string.IsNullOrWhiteSpace(rawTemp) && Path.IsPathRooted(rawTemp))
        {
            try
            {
                var fullTemp = Path.GetFullPath(rawTemp);
                if (Directory.Exists(fullTemp) && !HasReparseAncestorOrLeaf(fullTemp))
                    trustedTemp = fullTemp;
            }
            catch { }
        }

        return new PreDotenvProcessBaseline(gitExe, sanitizedPath, env, trustedTemp);
    }

    internal static string? ResolveTrustedGitExecutable(string? rawPath, string? workDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return null;

        string? canonicalWorkDir = null;
        if (!string.IsNullOrWhiteSpace(workDirectory))
        {
            try
            {
                canonicalWorkDir = Path.GetFullPath(workDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch { }
        }

        var fileName = OperatingSystem.IsWindows() ? "git.exe" : "git";
        var sep = Path.PathSeparator;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var entry in rawPath.Split(sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (entry is "." or ".." || !Path.IsPathRooted(entry))
                continue;

            string dirFull;
            try
            {
                dirFull = Path.GetFullPath(entry).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!Directory.Exists(dirFull))
                    continue;
                if (HasReparseAncestorOrLeaf(dirFull))
                    continue;
                if (canonicalWorkDir is not null &&
                    (string.Equals(dirFull, canonicalWorkDir, cmp) ||
                     dirFull.StartsWith(canonicalWorkDir + Path.DirectorySeparatorChar, cmp)))
                {
                    continue;
                }

                var candidate = Path.Combine(dirFull, fileName);
                if (!File.Exists(candidate))
                    continue;
                var attrs = File.GetAttributes(candidate);
                if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                    continue;

                return candidate;
            }
            catch
            {
                continue;
            }
        }

        return null;
    }

    private static bool HasReparseAncestorOrLeaf(string fullPath)
    {
        var cur = Path.GetFullPath(fullPath);
        var root = Path.GetPathRoot(cur);
        while (!string.IsNullOrEmpty(cur) && !string.Equals(cur, root, StringComparison.Ordinal))
        {
            try
            {
                if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                    return true;
            }
            catch
            {
                return true;
            }
            var parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent) || parent == cur)
                break;
            cur = parent;
        }
        return false;
    }

    private static string BuildSanitizedChildPath(string? gitExe)
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void TryAdd(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathRooted(dir))
                return;
            try
            {
                var full = Path.GetFullPath(dir);
                if (Directory.Exists(full) && seen.Add(full))
                    dirs.Add(full);
            }
            catch
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(gitExe))
            TryAdd(Path.GetDirectoryName(gitExe));

        if (OperatingSystem.IsWindows())
        {
            var winDir = Environment.GetEnvironmentVariable("SYSTEMROOT")
                ?? Environment.GetEnvironmentVariable("WINDIR")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(winDir))
            {
                TryAdd(Path.Combine(winDir, "System32"));
                TryAdd(winDir);
            }
        }
        else
        {
            TryAdd("/usr/local/bin");
            TryAdd("/usr/bin");
            TryAdd("/bin");
        }

        return string.Join(Path.PathSeparator, dirs);
    }
}

/// <summary>Result of a bounded byte-oriented local <c>git</c> invocation.</summary>
internal sealed record SshLocalGitResult(
    int? ExitCode,
    byte[] StdoutBytes,
    string StderrText,
    bool TimedOut,
    bool StdoutCapped,
    bool ExecutableNotFound = false);

/// <summary>Test seam for hardened, read-only local <c>git</c> invocations during SSH sync.</summary>
internal interface ISshLocalGitRunner
{
    bool AuditLocalGitRepository(string workDirectory, out string? error);

    Task<SshLocalGitResult> RunBytesAsync(
        string repoDirectory,
        IReadOnlyList<string> gitArgs,
        byte[]? stdinBytes = null,
        int maxStdoutBytes = 16 * 1024 * 1024,
        int maxStderrBytes = 64 * 1024,
        int timeoutMs = 30_000,
        CancellationToken ct = default);
}

/// <summary>
/// Hardened read-only local <c>git</c> runner for <c>/ssh push</c> and <c>/ssh pull</c>.
/// Performs bounded no-follow metadata audits of <c>.git</c>, clears all inherited process
/// environment variables in favor of <see cref="PreDotenvProcessBaseline"/>, uses private empty
/// hooks/global-config directories, and disables fsmonitor, filters, replace objects, and network
/// protocols.
/// </summary>
internal sealed class SshLocalGitRunner : ISshLocalGitRunner, IDisposable
{
    private const int MaxGitConfigBytes = 256 * 1024;
    private const int MaxGitHeadBytes = 4 * 1024;

    private readonly PreDotenvProcessBaseline _baseline;
    private readonly object _initLock = new();
    private string? _isolationRoot;
    private string? _emptyHooksDir;
    private string? _emptyConfigFile;
    private int _disposed;

    public SshLocalGitRunner(PreDotenvProcessBaseline? baseline = null)
    {
        _baseline = baseline ?? PreDotenvProcessBaseline.Capture(Environment.CurrentDirectory);
    }

    private (string IsolationRoot, string HooksDir, string ConfigFile) EnsureIsolationInitialized()
    {
        lock (_initLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_isolationRoot is not null)
                return (_isolationRoot, _emptyHooksDir!, _emptyConfigFile!);

            var tempBase = _baseline.TrustedTempRoot ?? Path.GetTempPath();
            var iso = Path.Combine(tempBase, $"sc-git-iso-{Guid.NewGuid():N}");
            if (!SshLocalTransferPolicy.TryCreatePrivateNewDirectory(iso, out var isoErr))
                throw new IOException(isoErr ?? "Failed creating Git isolation directory.");

            var hooks = Path.Combine(iso, "hooks");
            if (!SshLocalTransferPolicy.TryCreatePrivateNewDirectory(hooks, out var hookErr))
                throw new IOException(hookErr ?? "Failed creating Git empty hooks directory.");

            var cfg = Path.Combine(iso, "empty.gitconfig");
            using (var _ = SshLocalTransferPolicy.CreatePrivateNewFileStream(cfg)) { }

            _isolationRoot = iso;
            _emptyHooksDir = hooks;
            _emptyConfigFile = cfg;
            return (iso, hooks, cfg);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        string? root;
        lock (_initLock)
            root = _isolationRoot;
        if (root is not null)
            try { Directory.Delete(root, recursive: true); } catch { }
    }

    public bool AuditLocalGitRepository(string workDirectory, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(workDirectory))
        {
            error = "Working directory is not configured.";
            return false;
        }

        string fullWorkDir;
        try
        {
            fullWorkDir = Path.GetFullPath(workDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or PathTooLongException)
        {
            error = $"Invalid working directory: {ex.Message}";
            return false;
        }

        var dotGit = Path.Combine(fullWorkDir, ".git");
        if (File.Exists(dotGit))
        {
            error = "Refusing .git pointer file (linked worktree or submodule); /ssh push and /ssh pull require a regular .git directory.";
            return false;
        }
        if (!Directory.Exists(dotGit))
        {
            error = "Working directory is not a Git repository (.git directory not found).";
            return false;
        }
        try
        {
            if ((File.GetAttributes(dotGit) & FileAttributes.ReparsePoint) != 0)
            {
                error = "Security refusal: .git is a symlink or reparse point.";
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Unable to inspect .git directory: {ex.Message}";
            return false;
        }

        // Refuse unsupported repository indirection / partial / shallow / replace layouts upfront.
        string[] forbiddenPaths =
        [
            Path.Combine(dotGit, "commondir"),
            Path.Combine(dotGit, "config.worktree"),
            Path.Combine(dotGit, "shallow"),
            Path.Combine(dotGit, "info", "grafts"),
            Path.Combine(dotGit, "objects", "info", "alternates"),
        ];
        foreach (var forbidden in forbiddenPaths)
        {
            if (Path.Exists(forbidden))
            {
                var rel = Path.GetRelativePath(fullWorkDir, forbidden).Replace('\\', '/');
                error = $"Unsupported Git repository layout ('{rel}' present); /ssh sync requires a full standard repository.";
                return false;
            }
        }

        var replaceDir = Path.Combine(dotGit, "refs", "replace");
        if (Directory.Exists(replaceDir))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(replaceDir).Any())
                {
                    error = "Unsupported Git repository layout (.git/refs/replace entries present).";
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = $"Unable to inspect .git/refs/replace: {ex.Message}";
                return false;
            }
        }

        // Bounded no-follow read of .git/HEAD
        var headPath = Path.Combine(dotGit, "HEAD");
        if (!SessionFileBoundary.TryOpenRegularFileNoFollow(headPath, out var headStream, out _, out var headErr) || headStream is null)
        {
            error = $"Security refusal reading .git/HEAD: {headErr ?? "not a safe regular file"}";
            return false;
        }
        using (headStream)
        {
            if (headStream.Length > MaxGitHeadBytes)
            {
                error = ".git/HEAD exceeds maximum allowed size.";
                return false;
            }
        }

        // Bounded no-follow read & audit of .git/config
        var configPath = Path.Combine(dotGit, "config");
        if (Path.Exists(configPath))
        {
            if (!SessionFileBoundary.TryOpenRegularFileNoFollow(configPath, out var cfgStream, out var isMissing, out var cfgErr) || cfgStream is null)
            {
                if (!isMissing)
                {
                    error = $"Security refusal reading .git/config: {cfgErr ?? "not a safe regular file"}";
                    return false;
                }
            }
            else
            {
                using (cfgStream)
                {
                    if (cfgStream.Length > MaxGitConfigBytes)
                    {
                        error = $".git/config exceeds the {MaxGitConfigBytes:n0} byte audit limit.";
                        return false;
                    }
                    using var reader = new StreamReader(cfgStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    var configText = reader.ReadToEnd();
                    var blocked = HostGitTools.FindBlockedLocalConfigKeys(configText);
                    if (blocked.Count > 0)
                    {
                        error = $"Security refusal: local .git/config defines execution-bearing or include key(s) ({string.Join(", ", blocked)}).";
                        return false;
                    }

                    var extraUnsupported = FindExtraUnsupportedSyncConfigKeys(configText);
                    if (extraUnsupported is not null)
                    {
                        error = $"Unsupported local .git/config setting '{extraUnsupported}' for /ssh sync.";
                        return false;
                    }
                }
            }
        }

        return true;
    }

    public async Task<SshLocalGitResult> RunBytesAsync(
        string repoDirectory,
        IReadOnlyList<string> gitArgs,
        byte[]? stdinBytes = null,
        int maxStdoutBytes = 16 * 1024 * 1024,
        int maxStderrBytes = 64 * 1024,
        int timeoutMs = 30_000,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var gitExe = _baseline.TrustedGitExecutable;
        if (string.IsNullOrWhiteSpace(gitExe) || !File.Exists(gitExe))
        {
            return new SshLocalGitResult(null, [], "Executable 'git' was not found in pre-dotenv PATH.", false, false, ExecutableNotFound: true);
        }

        var (isolationRoot, emptyHooksDir, emptyConfigFile) = EnsureIsolationInitialized();

        var psi = new ProcessStartInfo(gitExe)
        {
            WorkingDirectory = isolationRoot,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        psi.Environment.Clear();
        foreach (var (k, v) in _baseline.AllowlistedChildEnv)
            psi.Environment[k] = v;
        if (!string.IsNullOrEmpty(_baseline.SanitizedChildPath))
            psi.Environment["PATH"] = _baseline.SanitizedChildPath;

        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        psi.Environment["GIT_CONFIG_GLOBAL"] = emptyConfigFile;
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        psi.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        psi.Environment["GIT_NO_LAZY_FETCH"] = "1";

        psi.ArgumentList.Add("--no-optional-locks");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("protocol.allow=never");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"core.hooksPath={emptyHooksDir}");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.fsmonitor=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.autocrlf=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.safecrlf=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotePath=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("credential.helper=");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("gc.auto=0");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("maintenance.auto=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("filter.lfs.smudge=");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("filter.lfs.clean=");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("filter.lfs.process=");
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(Path.GetFullPath(repoDirectory));
        foreach (var arg in gitArgs)
            psi.ArgumentList.Add(arg);

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new SshLocalGitResult(null, [], "Failed to launch pre-dotenv 'git' executable.", false, false, ExecutableNotFound: true);
        }

        if (process is null)
            return new SshLocalGitResult(null, [], "Failed to start 'git'.", false, false);

        using (process)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(Math.Max(1_000, timeoutMs));

            var exitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler onExit = (_, _) => exitTcs.TrySetResult(true);
            process.EnableRaisingEvents = true;
            process.Exited += onExit;

            var stdoutTask = ReadStreamBoundedAsync(process.StandardOutput.BaseStream, maxStdoutBytes, CancellationToken.None);
            var stderrTask = ReadStreamBoundedAsync(process.StandardError.BaseStream, maxStderrBytes, CancellationToken.None);

            try
            {
                if (stdinBytes is { Length: > 0 })
                    await process.StandardInput.BaseStream.WriteAsync(stdinBytes, linkedCts.Token).ConfigureAwait(false);
                try { process.StandardInput.Close(); } catch { }

                try
                {
                    if (process.HasExited)
                        exitTcs.TrySetResult(true);
                }
                catch { }

                await exitTcs.Task.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                var (stdout, outCapped) = await stdoutTask.ConfigureAwait(false);
                var (stderr, _) = await stderrTask.ConfigureAwait(false);
                var errText = TerminalSanitizer.SanitizeSingleLine(Encoding.UTF8.GetString(stderr), 400);
                return new SshLocalGitResult(process.ExitCode, stdout, errText, TimedOut: false, StdoutCapped: outCapped);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
                if (ct.IsCancellationRequested)
                    throw;
                return new SshLocalGitResult(null, [], $"Local git command timed out after {timeoutMs} ms.", TimedOut: true, StdoutCapped: false);
            }
            finally
            {
                process.Exited -= onExit;
            }
        }
    }

    internal static string? FindExtraUnsupportedSyncConfigKeys(string configText)
    {
        string? section = null;
        string? subsection = null;
        using var reader = new StringReader(configText);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            var line = StripIniComment(rawLine).Trim();
            if (line.Length == 0)
                continue;

            if (line[0] == '[' && line[^1] == ']')
            {
                var inner = line[1..^1].Trim();
                var spaceIdx = inner.IndexOfAny([' ', '\t']);
                if (spaceIdx < 0)
                {
                    var dotIdx = inner.IndexOf('.');
                    if (dotIdx > 0)
                    {
                        section = inner[..dotIdx].ToLowerInvariant();
                        subsection = inner[(dotIdx + 1)..];
                    }
                    else
                    {
                        section = inner.ToLowerInvariant();
                        subsection = null;
                    }
                }
                else
                {
                    section = inner[..spaceIdx].ToLowerInvariant();
                    subsection = inner[(spaceIdx + 1)..].Trim().Trim('"');
                }
                if (section is "include" or "includeif")
                    return $"{section}.path";
                continue;
            }

            var eqIdx = line.IndexOf('=');
            var key = (eqIdx >= 0 ? line[..eqIdx] : line).Trim().ToLowerInvariant();
            var value = eqIdx >= 0 ? line[(eqIdx + 1)..].Trim().Trim('"') : null;

            if (section == "extensions")
            {
                if (key is "worktreeconfig" or "partialclone" or "precious-objects" or "refstorage")
                    return $"extensions.{key}";
                if (key == "objectformat" && !string.Equals(value, "sha1", StringComparison.OrdinalIgnoreCase))
                    return $"extensions.objectFormat={value ?? ""}";
                if (key is not ("objectformat" or "noop"))
                    return $"extensions.{key}";
            }
            else if (section == "protocol" && key == "allow")
            {
                return subsection is null ? "protocol.allow" : $"protocol.{subsection}.allow";
            }
            else if (section == "remote" && key == "promisor" &&
                     (value is null ||
                      string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(value, "on", StringComparison.OrdinalIgnoreCase) ||
                      value == "1"))
            {
                return "remote.*.promisor";
            }
            else if (section == "uploadpack" || (section == "core" && key == "alternaterefscommand"))
            {
                return $"{section}.{key}";
            }
        }
        return null;
    }

    private static string StripIniComment(string line)
    {
        var inQuotes = false;
        var escaped = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (escaped) { escaped = false; continue; }
            if (c == '\\') { escaped = true; continue; }
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (!inQuotes && c is '#' or ';')
                return line[..i];
        }
        return line;
    }

    private static async Task<(byte[] Bytes, bool Capped)> ReadStreamBoundedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[16_384];
        var capped = false;
        while (true)
        {
            var n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0)
                break;

            var remaining = maxBytes - (int)ms.Length;
            if (remaining > 0)
            {
                var take = Math.Min(remaining, n);
                ms.Write(buf, 0, take);
                if (take < n)
                    capped = true;
            }
            else
            {
                capped = true;
            }
        }
        return (ms.ToArray(), capped);
    }
}
