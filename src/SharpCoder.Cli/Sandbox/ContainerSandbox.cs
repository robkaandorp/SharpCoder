using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SharpCoder.Tools;

namespace SharpCoder.Cli;

/// <summary>Resolved OCI runtime (Docker or Podman) and host-platform profile.</summary>
internal sealed record ContainerRuntimeProfile(
    string RuntimeName,
    string Executable,
    bool IsPodman,
    bool IsRootlessPodmanOnLinux,
    string? HostLinuxUidGid,
    bool IsLinuxHost);

/// <summary>Display metadata for an active container sandbox.</summary>
public sealed record ContainerSandboxInfo(
    string RuntimeName,
    string Image,
    string ContainerId,
    string WorkspaceFolder,
    string ResolvedShell,
    string? DevContainerName,
    bool ReadOnlyWorkspace,
    string MemoryLimit,
    int NuGetAuthProxyFeedCount = 0,
    bool NuGetCacheMounted = false);

/// <summary>
/// Session-scoped Docker/Podman container sandbox implementing <see cref="ICommandExecutor"/>.
/// Starts one long-lived container per CLI process, runs each bash command via <c>exec</c> with
/// in-container process-group cleanup on timeout/cancellation, and removes only its own container
/// on disposal.
/// </summary>
internal sealed class ContainerSandbox : ICommandExecutor, IAsyncDisposable
{
    internal const string DefaultMemoryLimit = "4g";
    internal const int DefaultPidsLimit = 2048;
    private const int ProbeTimeoutMs = 10_000;
    private const int PullOrBuildTimeoutMs = 900_000;
    private const int PostCreateTimeoutMs = 300_000;
    private const int CleanupTimeoutMs = 5_000;
    private const string ContainerHomeDir = "/tmp/sharpcoder-home";
    internal const string ContainerNuGetConfigPath = "/tmp/sharpcoder-nuget/NuGet.Config";
    internal const string ContainerNuGetCachePath = "/tmp/sharpcoder-nuget-cache";

    private readonly ContainerRuntimeProfile _runtime;
    private readonly IContainerProcessRunner _runner;
    private readonly string _containerId;
    private readonly string _workspaceFolder;
    private readonly string _shellPath;
    private readonly string _shellDescription;
    private readonly string _imageDisplay;
    private readonly string? _devContainerName;
    private readonly bool _readOnlyWorkspace;
    private readonly string _memoryLimit;
    private readonly NuGetAuthProxy? _nugetProxy;
    private readonly string? _nugetTempDir;
    private readonly bool _nugetCacheMounted;
    private int _disposed;

    private ContainerSandbox(
        ContainerRuntimeProfile runtime,
        IContainerProcessRunner runner,
        string containerId,
        string workspaceFolder,
        string shellPath,
        string imageDisplay,
        string? devContainerName,
        bool readOnlyWorkspace,
        string memoryLimit,
        NuGetAuthProxy? nugetProxy,
        string? nugetTempDir,
        bool nugetCacheMounted)
    {
        _runtime = runtime;
        _runner = runner;
        _containerId = containerId;
        _workspaceFolder = workspaceFolder;
        _shellPath = shellPath;
        _imageDisplay = imageDisplay;
        _devContainerName = devContainerName;
        _readOnlyWorkspace = readOnlyWorkspace;
        _memoryLimit = memoryLimit;
        _nugetProxy = nugetProxy;
        _nugetTempDir = nugetTempDir;
        _nugetCacheMounted = nugetCacheMounted;
        _shellDescription = $"{shellPath} ({runtime.RuntimeName}: {imageDisplay})";
    }

    /// <inheritdoc />
    public string ShellDescription => _shellDescription;

    /// <summary>POSIX workspace mount path inside the container (e.g. <c>/workspace</c>).</summary>
    public string WorkspaceFolder => _workspaceFolder;

    /// <summary>Summary metadata for startup configuration tables and environment digests.</summary>
    public ContainerSandboxInfo Info => new(
        _runtime.RuntimeName,
        _imageDisplay,
        _containerId,
        _workspaceFolder,
        _shellPath,
        _devContainerName,
        _readOnlyWorkspace,
        _memoryLimit,
        _nugetProxy?.Feeds.Count ?? 0,
        _nugetCacheMounted);

    /// <summary>
    /// Probes Docker/Podman, resolves the image or <c>devcontainer.json</c> spec, prepares the image,
    /// starts one session container, bootstraps it, and returns the ready sandbox.
    /// Fails closed whenever <see cref="CliOptions.Sandbox"/> is not <see cref="SandboxMode.Off"/>.
    /// </summary>
    public static async Task<ContainerSandbox> StartAsync(
        CliOptions options,
        Action<string>? onStatus = null,
        Action<string>? onWarning = null,
        IContainerProcessRunner? runner = null,
        bool? isLinuxHostOverride = null,
        string? hostUidGidOverride = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Sandbox == SandboxMode.Off)
            throw new InvalidOperationException("ContainerSandbox.StartAsync cannot be called when SandboxMode is Off.");

        var processRunner = runner ?? SystemContainerProcessRunner.Instance;
        var isLinuxHost = isLinuxHostOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

        // 1. Probe container runtime (fail fast — never downgrade to host execution).
        var runtime = await ResolveRuntimeAsync(
            options.Sandbox,
            processRunner,
            isLinuxHost,
            hostUidGidOverride,
            ct).ConfigureAwait(false);

        // 2. Resolve image / devcontainer.json specification.
        var (imageToRun, imageDisplay, devContainerSpec) = ResolveContainerSpec(options, onWarning);
        var workspaceFolder = devContainerSpec?.WorkspaceFolder ?? DevContainerConfig.DefaultWorkspaceFolder;
        var memoryLimit = options.SandboxMemory ?? DefaultMemoryLimit;

        // 3. Build or pull image if needed.
        if (devContainerSpec?.Build is { } buildSpec && string.IsNullOrWhiteSpace(options.SandboxImage))
        {
            var tag = BuildImageTag(options.WorkDirectory, buildSpec.ContentHash);
            imageToRun = tag;
            imageDisplay = devContainerSpec.Name is not null
                ? $"{devContainerSpec.Name} ({tag})"
                : tag;

            var inspect = await processRunner.RunAsync(
                runtime.Executable,
                ["image", "inspect", tag],
                ProbeTimeoutMs,
                ct).ConfigureAwait(false);
            if (inspect.ExitCode != 0)
            {
                onStatus?.Invoke($"Building sandbox image '{tag}' via {runtime.RuntimeName}...");
                var buildArgs = BuildDockerfileArgs(buildSpec, tag);
                var buildResult = await processRunner.RunAsync(
                    runtime.Executable,
                    buildArgs,
                    PullOrBuildTimeoutMs,
                    ct).ConfigureAwait(false);
                if (buildResult.TimedOut || buildResult.ExitCode != 0)
                {
                    var detail = FirstNonEmpty(buildResult.StandardError, buildResult.StandardOutput, "build failed");
                    throw new InvalidOperationException(
                        $"Failed to build devcontainer image via {runtime.RuntimeName}: {TruncateError(detail)}");
                }
            }
        }
        else
        {
            var inspect = await processRunner.RunAsync(
                runtime.Executable,
                ["image", "inspect", imageToRun!],
                ProbeTimeoutMs,
                ct).ConfigureAwait(false);
            if (inspect.ExitCode != 0)
            {
                onStatus?.Invoke($"Pulling sandbox image '{imageToRun}' via {runtime.RuntimeName}...");
                var pullResult = await processRunner.RunAsync(
                    runtime.Executable,
                    ["pull", imageToRun!],
                    PullOrBuildTimeoutMs,
                    ct).ConfigureAwait(false);
                if (pullResult.TimedOut || pullResult.ExitCode != 0)
                {
                    var detail = FirstNonEmpty(pullResult.StandardError, pullResult.StandardOutput, "image pull failed");
                    throw new InvalidOperationException(
                        $"Failed to pull sandbox image '{imageToRun}' via {runtime.RuntimeName}: {TruncateError(detail)}");
                }
            }
        }

        // 3b. Optional host-side read-only NuGet cache & read-only NuGet auth proxy.
        string? hostNuGetCacheDir = null;
        if (options.SandboxNuGetCache)
        {
            hostNuGetCacheDir = NuGetConfigMerger.ResolveHostPackagesDirectory();
            if (hostNuGetCacheDir is null)
                onWarning?.Invoke("--sandbox-nuget-cache was requested, but host ~/.nuget/packages directory was not found.");
            else if (IsReparsePoint(hostNuGetCacheDir))
            {
                onWarning?.Invoke("--sandbox-nuget-cache skipped because host NuGet packages path is a symlink/reparse point.");
                hostNuGetCacheDir = null;
            }
        }

        NuGetAuthProxy? nugetProxy = null;
        string? nugetTempDir = null;
        string? generatedNuGetConfigHostPath = null;
        if (options.SandboxNuGetAuth)
        {
            var hostUserNuGetConfig = NuGetConfigMerger.GetDefaultHostUserConfigPath();
            var merged = NuGetConfigMerger.LoadAndMerge(
                options.WorkDirectory,
                workspaceFolder,
                hostUserNuGetConfig,
                Environment.GetEnvironmentVariable("VSS_NUGET_EXTERNAL_FEED_ENDPOINTS"));

            foreach (var warning in merged.Warnings)
                onWarning?.Invoke(warning);

            var privateSources = merged.Sources
                .Where(s => NuGetConfigMerger.RequiresAuthProxy(s.Kind))
                .ToList();

            if (privateSources.Count == 0)
            {
                onStatus?.Invoke("NuGet auth proxy: no private Azure DevOps, GitHub Packages, or host-credentialed feeds found in NuGet.Config.");
            }
            else
            {
                var bindAll = runtime.IsLinuxHost;
                nugetProxy = NuGetAuthProxy.Start(
                    privateSources,
                    new NuGetCredentialResolver(processRunner),
                    bindAllInterfaces: bindAll);

                var containerHostAddr = runtime.IsPodman ? "host.containers.internal" : "host.docker.internal";
                var proxiedUrls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var feed in nugetProxy.Feeds)
                    proxiedUrls[feed.Source.Key] = nugetProxy.GetContainerFeedUrl(feed, containerHostAddr);

                var configXml = NuGetConfigMerger.GenerateContainerNuGetConfig(
                    merged,
                    proxiedUrls,
                    NuGetAuthProxy.ProxyUsername,
                    nugetProxy.ProxySecret,
                    hostNuGetCacheDir is not null ? ContainerNuGetCachePath : null);

                nugetTempDir = Path.Combine(Path.GetTempPath(), $"sharpcoder-nuget-{Guid.NewGuid():N}");
                Directory.CreateDirectory(nugetTempDir);
                generatedNuGetConfigHostPath = Path.Combine(nugetTempDir, "NuGet.Config");
                File.WriteAllText(generatedNuGetConfigHostPath, configXml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                var feedNames = string.Join(", ", nugetProxy.Feeds.Select(f => f.Source.Key));
                onStatus?.Invoke($"Started host read-only NuGet auth proxy on port {nugetProxy.Port} for {nugetProxy.Feeds.Count} feed(s): {feedNames}");
            }
        }

        // 4. Start one long-lived session container with hardened defaults.
        var imageUser = await ResolveImageUserAsync(
            runtime,
            processRunner,
            imageToRun!,
            devContainerSpec?.RemoteUser,
            onWarning,
            ct).ConfigureAwait(false);

        onStatus?.Invoke($"Starting {runtime.RuntimeName} sandbox container ({imageDisplay})...");
        var reservedContainerName = $"sharpcoder-sbx-{Guid.NewGuid():N}";
        var runArgs = BuildRunArguments(
            runtime,
            options.WorkDirectory,
            workspaceFolder,
            imageToRun!,
            memoryLimit,
            options.ReadOnly,
            devContainerSpec,
            nugetConfigHostPath: generatedNuGetConfigHostPath,
            nugetCacheHostDir: hostNuGetCacheDir,
            enableHostGateway: nugetProxy is not null,
            imageUser: imageUser,
            containerName: reservedContainerName);

        ContainerProcessResult runResult;
        try
        {
            runResult = await processRunner.RunAsync(
                runtime.Executable,
                runArgs,
                ProbeTimeoutMs * 3,
                ct).ConfigureAwait(false);
        }
        catch
        {
            // If cancellation landed after the daemon created the container but before run returned
            // its ID, remove the reserved container name with a bounded best-effort call.
            try
            {
                await processRunner.RunAsync(
                    runtime.Executable,
                    ["rm", "-f", reservedContainerName],
                    CleanupTimeoutMs,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup only.
            }
            await CleanupNuGetResourcesAsync(nugetProxy, nugetTempDir).ConfigureAwait(false);
            throw;
        }

        if (runResult.TimedOut || runResult.ExitCode != 0)
        {
            try
            {
                await processRunner.RunAsync(
                    runtime.Executable,
                    ["rm", "-f", reservedContainerName],
                    CleanupTimeoutMs,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup only.
            }
            await CleanupNuGetResourcesAsync(nugetProxy, nugetTempDir).ConfigureAwait(false);
            var detail = FirstNonEmpty(runResult.StandardError, runResult.StandardOutput, "container start failed");
            throw new InvalidOperationException(
                $"Failed to start {runtime.RuntimeName} sandbox container: {TruncateError(detail)}");
        }

        var containerId = ExtractContainerId(runResult.StandardOutput);
        if (string.IsNullOrEmpty(containerId))
        {
            await CleanupNuGetResourcesAsync(nugetProxy, nugetTempDir).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Failed to start {runtime.RuntimeName} sandbox container: runtime did not return a container ID.");
        }

        string resolvedShell = "/bin/sh";
        try
        {
            // 5. Bootstrap home dir, resolve POSIX shell, and add git safe.directory.
            var bootstrapScript =
                $"mkdir -p '{ContainerHomeDir}'; " +
                $"if command -v git >/dev/null 2>&1; then git config --global --add safe.directory '{EscapeSingleQuotes(workspaceFolder)}' >/dev/null 2>&1 || true; fi; " +
                "if [ -x /bin/bash ]; then echo /bin/bash; elif command -v bash >/dev/null 2>&1; then command -v bash; else echo /bin/sh; fi";

            var bootstrap = await processRunner.RunAsync(
                runtime.Executable,
                ["exec", containerId, "/bin/sh", "-c", bootstrapScript],
                ProbeTimeoutMs,
                ct).ConfigureAwait(false);

            if (bootstrap.ExitCode == 0)
            {
                var detected = bootstrap.StandardOutput
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .LastOrDefault()?.Trim();
                if (!string.IsNullOrEmpty(detected) && detected.StartsWith('/'))
                    resolvedShell = detected;
            }

            // 6. Optional devcontainer postCreateCommand (inside container, skipped in --read-only).
            if (devContainerSpec?.PostCreateCommand is { Count: > 0 } postCreate)
            {
                if (options.ReadOnly)
                {
                    onWarning?.Invoke("devcontainer.json: skipped postCreateCommand because --read-only is active.");
                }
                else
                {
                    onStatus?.Invoke("Running devcontainer postCreateCommand inside sandbox...");
                    var execArgs = new List<string> { "exec", "-w", workspaceFolder, containerId };
                    if (devContainerSpec.PostCreateIsShellCommand)
                    {
                        execArgs.Add(resolvedShell);
                        execArgs.Add("-c");
                        execArgs.Add(postCreate[0]);
                    }
                    else
                    {
                        execArgs.AddRange(postCreate);
                    }

                    var postResult = await processRunner.RunAsync(
                        runtime.Executable,
                        execArgs,
                        PostCreateTimeoutMs,
                        ct).ConfigureAwait(false);
                    if (postResult.TimedOut || postResult.ExitCode != 0)
                    {
                        var detail = FirstNonEmpty(postResult.StandardError, postResult.StandardOutput, $"exit code {postResult.ExitCode}");
                        onWarning?.Invoke($"devcontainer.json postCreateCommand did not succeed: {TruncateError(detail)}");
                    }
                }
            }
        }
        catch
        {
            await TryRemoveContainerAsync(processRunner, runtime.Executable, containerId).ConfigureAwait(false);
            await CleanupNuGetResourcesAsync(nugetProxy, nugetTempDir).ConfigureAwait(false);
            throw;
        }

        return new ContainerSandbox(
            runtime,
            processRunner,
            containerId,
            workspaceFolder,
            resolvedShell,
            imageDisplay,
            devContainerSpec?.Name,
            options.ReadOnly,
            memoryLimit,
            nugetProxy,
            nugetTempDir,
            hostNuGetCacheDir is not null);
    }

    /// <inheritdoc />
    public async Task<CommandExecutionResult> ExecuteAsync(
        CommandExecutionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(ContainerSandbox));

        ct.ThrowIfCancellationRequested();

        var pidFile = $"/tmp/sc-exec-{Guid.NewGuid():N}.pid";
        var wrapperScript =
            "pgid_file=\"$1\"; shell_bin=\"$2\"; cmd=\"$3\"; " +
            "if command -v setsid >/dev/null 2>&1; then setsid \"$shell_bin\" -c \"$cmd\" & else \"$shell_bin\" -c \"$cmd\" & fi; " +
            "pid=$!; printf '%s\\n' \"$pid\" > \"$pgid_file\"; wait \"$pid\"; rc=$?; rm -f \"$pgid_file\"; exit \"$rc\"";

        string[] execArgs =
        [
            "exec",
            "-w", _workspaceFolder,
            _containerId,
            "/bin/sh",
            "-c",
            wrapperScript,
            "_",
            pidFile,
            _shellPath,
            request.Command,
        ];

        try
        {
            var result = await _runner.RunAsync(
                _runtime.Executable,
                execArgs,
                request.TimeoutMs,
                ct).ConfigureAwait(false);

            if (result.TimedOut)
            {
                var killed = await TerminateInContainerProcessGroupAsync(pidFile).ConfigureAwait(false);
                return new CommandExecutionResult
                {
                    ExitCode = null,
                    StandardOutput = result.StandardOutput,
                    StandardError = result.StandardError,
                    TimedOut = true,
                    DiagnosticNote = killed
                        ? $"In-container process group termination was requested in {_runtime.RuntimeName} container."
                        : $"In-container process group cleanup could not be verified in {_runtime.RuntimeName} container.",
                };
            }

            return new CommandExecutionResult
            {
                ExitCode = result.ExitCode,
                StandardOutput = result.StandardOutput,
                StandardError = result.StandardError,
                TimedOut = false,
            };
        }
        catch (OperationCanceledException)
        {
            await TerminateInContainerProcessGroupAsync(pidFile).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Runs a short, best-effort startup probe inside the container (used by <c>EnvironmentDigest</c>).</summary>
    internal string? RunProbeSync(string command, int timeoutMs = 5_000, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return null;

        try
        {
            var result = ExecuteAsync(new CommandExecutionRequest
            {
                Command = command,
                TimeoutMs = timeoutMs,
            }, ct).GetAwaiter().GetResult();

            if (result.TimedOut || result.ExitCode != 0)
                return null;
            return string.IsNullOrWhiteSpace(result.StandardOutput) ? null : result.StandardOutput;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Best-effort synchronous removal for <c>AppDomain.ProcessExit</c>.</summary>
    public void DisposeSyncBestEffort()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _runner.TryRunSync(_runtime.Executable, ["rm", "-f", _containerId], CleanupTimeoutMs);
        _nugetProxy?.DisposeSyncBestEffort();
        TryDeleteDirectory(_nugetTempDir);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await TryRemoveContainerAsync(_runner, _runtime.Executable, _containerId).ConfigureAwait(false);
        await CleanupNuGetResourcesAsync(_nugetProxy, _nugetTempDir).ConfigureAwait(false);
    }

    private static async Task CleanupNuGetResourcesAsync(NuGetAuthProxy? proxy, string? tempDir)
    {
        if (proxy is not null)
        {
            try { await proxy.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }
        TryDeleteDirectory(tempDir);
    }

    private static void TryDeleteDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return;
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    // ------------------------------------------------------------------
    // Runtime resolution & argument construction
    // ------------------------------------------------------------------

    internal static async Task<ContainerRuntimeProfile> ResolveRuntimeAsync(
        SandboxMode mode,
        IContainerProcessRunner runner,
        bool isLinuxHost,
        string? hostUidGidOverride,
        CancellationToken ct)
    {
        var candidates = mode switch
        {
            SandboxMode.Docker => new[] { ("docker", false) },
            SandboxMode.Podman => new[] { ("podman", true) },
            SandboxMode.Container => new[] { ("docker", false), ("podman", true) },
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unexpected sandbox mode."),
        };

        var errors = new List<string>();
        foreach (var (exe, isPodman) in candidates)
        {
            var format = isPodman ? "{{.Host.OS}}|{{.Host.Security.Rootless}}" : "{{.OSType}}";
            var probe = await runner.RunAsync(exe, ["info", "--format", format], ProbeTimeoutMs, ct).ConfigureAwait(false);
            if (!probe.TimedOut && probe.ExitCode == 0)
            {
                var rootlessPodman = isPodman && isLinuxHost &&
                    probe.StandardOutput.Contains("|true", StringComparison.OrdinalIgnoreCase);
                string? uidGid = null;
                if (isLinuxHost && !rootlessPodman)
                {
                    uidGid = hostUidGidOverride ?? await TryGetLinuxUidGidAsync(runner, ct).ConfigureAwait(false);
                }

                return new ContainerRuntimeProfile(
                    RuntimeName: exe,
                    Executable: exe,
                    IsPodman: isPodman,
                    IsRootlessPodmanOnLinux: rootlessPodman,
                    HostLinuxUidGid: uidGid,
                    IsLinuxHost: isLinuxHost);
            }

            var reason = probe.ExecutableNotFound
                ? $"'{exe}' was not found on PATH"
                : probe.TimedOut
                    ? $"'{exe} info' timed out"
                    : FirstNonEmpty(probe.StandardError, probe.StandardOutput, $"exit code {probe.ExitCode}");
            errors.Add($"{exe}: {TruncateError(reason)}");
        }

        var requestedLabel = mode.ToString().ToLowerInvariant();
        throw new InvalidOperationException(
            $"Sandbox mode '{requestedLabel}' was requested, but no healthy container runtime is available ({string.Join("; ", errors)}).");
    }

    private static (string? ImageToRun, string ImageDisplay, DevContainerSpec? DevContainer) ResolveContainerSpec(
        CliOptions options,
        Action<string>? onWarning)
    {
        // Priority: 1) Explicit CLI --sandbox-image, 2) workspace devcontainer.json (unless --no-devcontainer),
        // 3) config.yaml sandbox-image, 4) fail fast.
        if (!string.IsNullOrWhiteSpace(options.SandboxImage) && options.SandboxImageFromCli)
        {
            var img = DevContainerConfig.ValidateImageReference(options.SandboxImage, "--sandbox-image");
            return (img, img, null);
        }

        if (!options.NoDevContainer)
        {
            var spec = DevContainerConfig.TryLoad(options.WorkDirectory);
            if (spec is not null)
            {
                foreach (var warning in spec.Warnings)
                    onWarning?.Invoke(warning);

                if (spec.Image is not null && spec.Build is null)
                {
                    var display = spec.Name is not null ? $"{spec.Name} ({spec.Image})" : spec.Image;
                    return (spec.Image, display, spec);
                }
                return (null, spec.Name ?? "devcontainer", spec);
            }
        }

        if (!string.IsNullOrWhiteSpace(options.SandboxImage))
        {
            var img = DevContainerConfig.ValidateImageReference(options.SandboxImage, "sandbox-image");
            return (img, img, null);
        }

        throw new InvalidOperationException(
            "Sandbox mode requires a container image. Pass --sandbox-image <image>, set 'sandbox-image' in config.yaml, or add .devcontainer/devcontainer.json.");
    }

    /// <summary>
    /// Builds the hardened <c>run</c> argument list. <paramref name="imageUser"/> is the user that was
    /// verified to exist in the image (see <see cref="ResolveImageUserAsync"/>); it wins over the
    /// numeric host uid:gid mapping used when no named user is requested.
    /// </summary>
    internal static IReadOnlyList<string> BuildRunArguments(
        ContainerRuntimeProfile runtime,
        string hostWorkDirectory,
        string workspaceFolder,
        string image,
        string memoryLimit,
        bool readOnly,
        DevContainerSpec? devContainer,
        string? nugetConfigHostPath = null,
        string? nugetCacheHostDir = null,
        bool enableHostGateway = false,
        string? imageUser = null,
        string? containerName = null)
    {
        var fullWorkDir = Path.GetFullPath(hostWorkDirectory);
        var workspaceHash = ComputeShortHash(fullWorkDir);

        var args = new List<string>
        {
            "run",
            "-d",
            "--rm",
            "--init",
            "--cap-drop=ALL",
            "--security-opt=no-new-privileges:true",
            $"--pids-limit={DefaultPidsLimit}",
            $"--memory={memoryLimit}",
            "--label", "sharpcoder.managed=true",
            "--label", $"sharpcoder.pid={Environment.ProcessId}",
            "--label", $"sharpcoder.workspace={workspaceHash}",
            "-e", $"HOME={ContainerHomeDir}",
        };

        if (!string.IsNullOrWhiteSpace(containerName))
        {
            args.Add("--name");
            args.Add(containerName);
        }

        if (devContainer is not null)
        {
            foreach (var kv in devContainer.ContainerEnv.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                if (string.Equals(kv.Key, "HOME", StringComparison.Ordinal))
                    continue;
                args.Add("-e");
                args.Add($"{kv.Key}={kv.Value}");
            }
        }

        // Host-only opt-in: read-only NuGet auth proxy config and/or read-only host NuGet cache.
        if (enableHostGateway && runtime.IsLinuxHost && !runtime.IsPodman)
        {
            args.Add("--add-host=host.docker.internal:host-gateway");
        }

        if (!string.IsNullOrWhiteSpace(nugetConfigHostPath))
        {
            args.Add("--mount");
            args.Add($"type=bind,source={Path.GetFullPath(nugetConfigHostPath)},target={ContainerNuGetConfigPath},readonly");
            args.Add("-e");
            args.Add($"RestoreConfigFile={ContainerNuGetConfigPath}");
        }

        if (!string.IsNullOrWhiteSpace(nugetCacheHostDir))
        {
            args.Add("--mount");
            args.Add($"type=bind,source={Path.GetFullPath(nugetCacheHostDir)},target={ContainerNuGetCachePath},readonly");
            args.Add("-e");
            args.Add($"RestoreAdditionalProjectFallbackFolders={ContainerNuGetCachePath}");
        }

        var mountSpec = $"type=bind,source={fullWorkDir},target={workspaceFolder}";
        if (readOnly)
            mountSpec += ",readonly";
        args.Add("--mount");
        args.Add(mountSpec);

        // Defense-in-depth for host-side Git tools: when the workspace is mounted read-write and has
        // a normal .git directory, overlay .git/hooks and .git/config as read-only inside the
        // container so containerized commands cannot tamper with repo hooks or config overrides.
        if (!readOnly)
        {
            AppendProtectedGitMounts(args, fullWorkDir, workspaceFolder);
        }

        args.Add("-w");
        args.Add(workspaceFolder);

        if (runtime.IsRootlessPodmanOnLinux)
        {
            args.Add("--userns=keep-id");
        }
        else if (!string.IsNullOrWhiteSpace(imageUser))
        {
            args.Add("--user");
            args.Add(imageUser);
        }
        else if (runtime.IsLinuxHost && !string.IsNullOrWhiteSpace(runtime.HostLinuxUidGid))
        {
            args.Add("--user");
            args.Add(runtime.HostLinuxUidGid);
        }

        args.Add(image);
        args.Add("/bin/sh");
        args.Add("-c");
        args.Add("trap 'exit 0' TERM INT; while :; do sleep 3600 & wait $!; done");

        return args;
    }

    private static void AppendProtectedGitMounts(List<string> args, string fullWorkDir, string workspaceFolder)
    {
        var gitDir = Path.Combine(fullWorkDir, ".git");
        if (!Directory.Exists(gitDir) || IsReparsePoint(gitDir))
            return;

        var posixRoot = workspaceFolder.TrimEnd('/');
        var hooksDir = Path.Combine(gitDir, "hooks");
        if (Directory.Exists(hooksDir) && !IsReparsePoint(hooksDir))
        {
            args.Add("--mount");
            args.Add($"type=bind,source={hooksDir},target={posixRoot}/.git/hooks,readonly");
        }

        var configFile = Path.Combine(gitDir, "config");
        if (File.Exists(configFile) && !IsReparsePoint(configFile))
        {
            args.Add("--mount");
            args.Add($"type=bind,source={configFile},target={posixRoot}/.git/config,readonly");
        }
    }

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

    internal static IReadOnlyList<string> BuildDockerfileArgs(DevContainerBuildSpec build, string tag)
    {
        var args = new List<string>
        {
            "build",
            "-t", tag,
            "-f", build.DockerfileFullPath,
        };
        if (!string.IsNullOrWhiteSpace(build.Target))
        {
            args.Add("--target");
            args.Add(build.Target);
        }
        foreach (var kv in build.Args.OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            args.Add("--build-arg");
            args.Add($"{kv.Key}={kv.Value}");
        }
        args.Add(build.ContextFullPath);
        return args;
    }

    internal static string BuildImageTag(string workDirectory, string contentHash) =>
        $"sharpcoder-dev-{ComputeShortHash(Path.GetFullPath(workDirectory))}:{contentHash}";

    private async Task<bool> TerminateInContainerProcessGroupAsync(string pidFile)
    {
        // Note: Debian/Ubuntu /bin/sh (dash) rejects `kill -TERM -- -"$p"` with "Illegal number: -".
        // Use POSIX `kill -TERM -"$p"` / `kill -TERM "$p"` as separate commands so both process-group
        // and fallback single-PID termination work across dash, bash, and BusyBox ash.
        var cleanupScript =
            "p=$(cat \"$1\" 2>/dev/null); rm -f \"$1\"; " +
            "case \"$p\" in ''|*[!0-9]*) exit 0;; esac; " +
            "kill -TERM -\"$p\" 2>/dev/null || true; kill -TERM \"$p\" 2>/dev/null || true; " +
            "sleep 0.2; " +
            "kill -KILL -\"$p\" 2>/dev/null || true; kill -KILL \"$p\" 2>/dev/null || true";
        try
        {
            var res = await _runner.RunAsync(
                _runtime.Executable,
                ["exec", _containerId, "/bin/sh", "-c", cleanupScript, "_", pidFile],
                CleanupTimeoutMs,
                CancellationToken.None).ConfigureAwait(false);
            return !res.TimedOut && res.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task TryRemoveContainerAsync(
        IContainerProcessRunner runner,
        string executable,
        string containerId)
    {
        try
        {
            await runner.RunAsync(executable, ["rm", "-f", containerId], CleanupTimeoutMs, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best-effort teardown.
        }
    }

    private static async Task<string?> TryGetLinuxUidGidAsync(IContainerProcessRunner runner, CancellationToken ct)
    {
        try
        {
            var uid = await runner.RunAsync("id", ["-u"], 2_000, ct).ConfigureAwait(false);
            var gid = await runner.RunAsync("id", ["-g"], 2_000, ct).ConfigureAwait(false);
            var u = uid.StandardOutput.Trim();
            var g = gid.StandardOutput.Trim();
            if (uid.ExitCode == 0 && gid.ExitCode == 0 &&
                int.TryParse(u, out _) && int.TryParse(g, out _))
            {
                return $"{u}:{g}";
            }
        }
        catch (Exception)
        {
        }
        return null;
    }

    /// <summary>
    /// Verifies that a named <c>remoteUser</c>/<c>containerUser</c> from <c>devcontainer.json</c> exists in
    /// the image before the session container is started. Docker and Podman otherwise fail with
    /// <c>unable to find user &lt;name&gt;: no matching entries in passwd file</c> (e.g. a custom Dockerfile
    /// based on a plain SDK image that never creates the user). Numeric uid[:gid] specifications need
    /// no passwd entry and are returned unchanged. A missing user is reported as a warning and replaced by
    /// the regular fallback (host uid:gid on Linux, image default user elsewhere); when the probe cannot
    /// run, the requested user is kept so the runtime reports the problem itself.
    /// </summary>
    internal static async Task<string?> ResolveImageUserAsync(
        ContainerRuntimeProfile runtime,
        IContainerProcessRunner runner,
        string image,
        string? requestedUser,
        Action<string>? onWarning,
        CancellationToken ct)
    {
        if (runtime.IsRootlessPodmanOnLinux || string.IsNullOrWhiteSpace(requestedUser))
            return null;

        var userName = requestedUser.Split(':', 2)[0];
        if (IsNumericUserSpec(userName))
            return requestedUser;

        ContainerProcessResult probe;
        try
        {
            probe = await runner.RunAsync(
                runtime.Executable,
                ["run", "--rm", "--network", "none", "--entrypoint", "/bin/sh", image, "-c",
                    $"id '{EscapeSingleQuotes(userName)}' >/dev/null 2>&1"],
                ProbeTimeoutMs,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return requestedUser;
        }

        if (probe.TimedOut || probe.ExitCode is null or 0)
            return requestedUser;

        var fallback = runtime.IsLinuxHost && !string.IsNullOrWhiteSpace(runtime.HostLinuxUidGid)
            ? $"host uid:gid {runtime.HostLinuxUidGid}"
            : "the image's default user";
        onWarning?.Invoke(
            $"devcontainer.json: user '{userName}' does not exist in image '{image}' (devcontainer 'features' " +
            $"such as common-utils are not installed, and often create the remoteUser); " +
            $"running as {fallback} instead. Add 'USER <name>' (and a useradd) to the Dockerfile or remove remoteUser/containerUser to silence this warning.");
        return null;
    }

    private static bool IsNumericUserSpec(string value) => value.Length > 0 && value.All(char.IsAsciiDigit);

    private static string ExtractContainerId(string stdout) =>
        stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault()?.Trim() ?? string.Empty;

    private static string ComputeShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..12].ToLowerInvariant();
    }

    private static string EscapeSingleQuotes(string value) =>
        value.Replace("'", "'\\''", StringComparison.Ordinal);

    private static string FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))?.Trim() ?? string.Empty;

    private static string TruncateError(string text)
    {
        var singleLine = string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return singleLine.Length > 300 ? singleLine[..300] + "…" : singleLine;
    }
}
