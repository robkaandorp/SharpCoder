using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharpCoder.Tools;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public sealed class ContainerSandboxTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _workDir;

    public ContainerSandboxTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"sharpcoder-cli-sandbox-{Guid.NewGuid():N}");
        _workDir = Path.Combine(_rootDir, "repo");
        Directory.CreateDirectory(_workDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
                Directory.Delete(_rootDir, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    // ------------------------------------------------------------------
    // CliOptions & ConfigFile
    // ------------------------------------------------------------------

    [Fact]
    public void CliOptions_ParsesSandboxFlagsAndAssignedForms()
    {
        var opts = CliOptions.Parse([
            "--bash",
            "--sandbox", "docker",
            "--sandbox-image=mcr.microsoft.com/dotnet/sdk:11.0",
            "--sandbox-memory=2g",
            "--no-devcontainer",
            "chat",
        ], ollamaApiKey: null);

        Assert.NotNull(opts);
        Assert.Equal(SandboxMode.Docker, opts!.Sandbox);
        Assert.Equal("mcr.microsoft.com/dotnet/sdk:11.0", opts.SandboxImage);
        Assert.True(opts.SandboxImageFromCli);
        Assert.Equal("2g", opts.SandboxMemory);
        Assert.True(opts.NoDevContainer);
    }

    [Fact]
    public void CliOptions_ParsesPodmanAndContainerModes_AndRejectsInvalidModeOrMemory()
    {
        var podman = CliOptions.Parse(["--sandbox=podman", "chat"], ollamaApiKey: null);
        Assert.Equal(SandboxMode.Podman, podman!.Sandbox);

        var container = CliOptions.Parse(["--sandbox", "container", "chat"], ollamaApiKey: null);
        Assert.Equal(SandboxMode.Container, container!.Sandbox);

        Assert.Throws<ArgumentException>(() => CliOptions.Parse(["--sandbox", "vm", "chat"], ollamaApiKey: null));
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(["--sandbox-memory", "0g", "chat"], ollamaApiKey: null));
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(["--sandbox-image", "--privileged", "chat"], ollamaApiKey: null));
    }

    [Fact]
    public void ConfigFile_RoundTripsSandboxSettings_AndMarksConfigImageAsNonCli()
    {
        var yaml = """
            bash: true
            sandbox: container
            sandbox-image: ubuntu:24.04
            sandbox-memory: 6g
            no-devcontainer: true
            """;

        var parsed = ConfigFile.Deserialize(yaml);
        Assert.NotNull(parsed);
        var keys = parsed!.GetSpecifiedKeys();
        Assert.Contains("sandbox", keys);
        Assert.Contains("sandbox-image", keys);
        Assert.Contains("sandbox-memory", keys);
        Assert.Contains("no-devcontainer", keys);

        var configResult = new ConfigLoadResult(Path.Combine(_rootDir, "config.yaml"), _rootDir, parsed);
        var combinedArgs = parsed.ToCliArgs().Concat(["chat"]).ToArray();
        var options = CliOptions.Parse(combinedArgs, ollamaApiKey: null, envFile: null, config: configResult);

        Assert.NotNull(options);
        Assert.Equal(SandboxMode.Container, options!.Sandbox);
        Assert.Equal("ubuntu:24.04", options.SandboxImage);
        Assert.False(options.SandboxImageFromCli);
        Assert.Equal("6g", options.SandboxMemory);
        Assert.True(options.NoDevContainer);
    }

    // ------------------------------------------------------------------
    // DevContainerConfig safe subset
    // ------------------------------------------------------------------

    [Fact]
    public void DevContainerConfig_ParsesJsoncImageAndSafeFields()
    {
        var devDir = Path.Combine(_workDir, ".devcontainer");
        Directory.CreateDirectory(devDir);
        var configPath = Path.Combine(devDir, "devcontainer.json");
        File.WriteAllText(configPath, """
            {
              // Comment and trailing comma are valid JSONC
              "name": "SharpCoder Dev",
              "image": "mcr.microsoft.com/dotnet/sdk:11.0",
              "workspaceFolder": "/workspaces/sharpcoder",
              "remoteUser": "app",
              "containerEnv": {
                "DOTNET_NOLOGO": "1",
                "APP_ROOT": "${containerWorkspaceFolder}/src",
              },
              "postCreateCommand": "dotnet restore",
              "customizations": { "vscode": { "extensions": ["ms-dotnettools.csdevkit"] } },
            }
            """);

        var spec = DevContainerConfig.TryLoad(_workDir);

        Assert.NotNull(spec);
        Assert.Equal("SharpCoder Dev", spec!.Name);
        Assert.Equal("mcr.microsoft.com/dotnet/sdk:11.0", spec.Image);
        Assert.Null(spec.Build);
        Assert.Equal("/workspaces/sharpcoder", spec.WorkspaceFolder);
        Assert.Equal("app", spec.RemoteUser);
        Assert.Equal("1", spec.ContainerEnv["DOTNET_NOLOGO"]);
        Assert.Equal("/workspaces/sharpcoder/src", spec.ContainerEnv["APP_ROOT"]);
        Assert.True(spec.PostCreateIsShellCommand);
        Assert.Equal(["dotnet restore"], spec.PostCreateCommand);
        Assert.Empty(spec.Warnings);
    }

    [Fact]
    public void DevContainerConfig_BlocksUnsafeFieldsAndLocalEnvExpansionWithWarnings()
    {
        var devDir = Path.Combine(_workDir, ".devcontainer");
        Directory.CreateDirectory(devDir);
        var configPath = Path.Combine(devDir, "devcontainer.json");
        File.WriteAllText(configPath, """
            {
              "image": "ubuntu:24.04",
              "initializeCommand": "rm -rf ~",
              "runArgs": ["--privileged"],
              "mounts": ["source=/var/run/docker.sock,target=/var/run/docker.sock,type=bind"],
              "privileged": true,
              "features": { "ghcr.io/devcontainers/features/node:1": {} },
              "containerEnv": {
                "LEAK": "${localEnv:OPENAI_API_KEY}",
                "SAFE": "yes"
              }
            }
            """);

        var spec = DevContainerConfig.TryLoad(_workDir);

        Assert.NotNull(spec);
        Assert.False(spec!.ContainerEnv.ContainsKey("LEAK"));
        Assert.Equal("yes", spec.ContainerEnv["SAFE"]);
        Assert.Contains(spec.Warnings, w => w.Contains("initializeCommand"));
        Assert.Contains(spec.Warnings, w => w.Contains("runArgs"));
        Assert.Contains(spec.Warnings, w => w.Contains("mounts"));
        Assert.Contains(spec.Warnings, w => w.Contains("privileged"));
        Assert.Contains(spec.Warnings, w => w.Contains("features"));
        Assert.Contains(spec.Warnings, w => w.Contains("localEnv"));
    }

    [Fact]
    public void DevContainerConfig_RejectsEscapingBuildContextAndDockerfile()
    {
        var devDir = Path.Combine(_workDir, ".devcontainer");
        Directory.CreateDirectory(devDir);
        var configPath = Path.Combine(devDir, "devcontainer.json");
        File.WriteAllText(configPath, """
            {
              "build": {
                "dockerfile": "Dockerfile",
                "context": "../../outside"
              }
            }
            """);

        var ex = Assert.Throws<InvalidOperationException>(() => DevContainerConfig.TryLoad(_workDir));
        Assert.Contains("escapes the work directory", ex.Message);
    }

    [Fact]
    public void DevContainerConfig_SupportsBuildDockerfileInsideWorkspace()
    {
        var devDir = Path.Combine(_workDir, ".devcontainer");
        Directory.CreateDirectory(devDir);
        File.WriteAllText(Path.Combine(devDir, "Dockerfile"), "FROM mcr.microsoft.com/dotnet/sdk:11.0\n");
        File.WriteAllText(Path.Combine(devDir, "devcontainer.json"), """
            {
              "name": "Custom Build",
              "build": {
                "dockerfile": "Dockerfile",
                "context": "..",
                "target": "dev",
                "args": { "SDK_VER": "11.0" }
              }
            }
            """);

        var spec = DevContainerConfig.TryLoad(_workDir);

        Assert.NotNull(spec);
        Assert.Null(spec!.Image);
        Assert.NotNull(spec.Build);
        Assert.Equal(Path.GetFullPath(Path.Combine(devDir, "Dockerfile")), spec.Build!.DockerfileFullPath);
        Assert.Equal(Path.GetFullPath(_workDir), spec.Build.ContextFullPath);
        Assert.Equal("dev", spec.Build.Target);
        Assert.Equal("11.0", spec.Build.Args["SDK_VER"]);
    }

    // ------------------------------------------------------------------
    // ContainerSandbox runtime, Docker/Podman args, timeout & disposal
    // ------------------------------------------------------------------

    [Fact]
    public async Task ContainerSandbox_FailsClosed_WhenExplicitDockerUnavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        var runner = new FakeContainerProcessRunner((exe, args) =>
            new ContainerProcessResult(null, "", "not found", false, ExecutableNotFound: true));

        var options = new CliOptions
        {
            WorkDirectory = _workDir,
            EnableBash = true,
            Sandbox = SandboxMode.Docker,
            SandboxImage = "alpine:3.20",
            SandboxImageFromCli = true,
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ContainerSandbox.StartAsync(options, runner: runner, ct: ct));

        Assert.Contains("docker", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ContainerSandbox_ContainerModeFallsBackFromMissingDockerToHealthyPodman()
    {
        var ct = TestContext.Current.CancellationToken;
        var runner = new FakeContainerProcessRunner((exe, args) =>
        {
            if (exe == "docker")
                return new ContainerProcessResult(null, "", "docker not found", false, ExecutableNotFound: true);
            if (exe == "podman" && args[0] == "info")
                return new ContainerProcessResult(0, "linux|true\n", "", false);
            if (exe == "podman" && args[0] == "image")
                return new ContainerProcessResult(0, "[]", "", false);
            if (exe == "podman" && args[0] == "run")
                return new ContainerProcessResult(0, "podman-cid-123\n", "", false);
            if (exe == "podman" && args[0] == "exec")
                return new ContainerProcessResult(0, "/bin/bash\n", "", false);
            if (exe == "podman" && args[0] == "rm")
                return new ContainerProcessResult(0, "podman-cid-123\n", "", false);
            return new ContainerProcessResult(0, "", "", false);
        });

        var options = new CliOptions
        {
            WorkDirectory = _workDir,
            EnableBash = true,
            Sandbox = SandboxMode.Container,
            SandboxImage = "alpine:3.20",
            SandboxImageFromCli = true,
            ReadOnly = true,
        };

        await using var sandbox = await ContainerSandbox.StartAsync(
            options,
            runner: runner,
            isLinuxHostOverride: true,
            ct: ct);

        Assert.Equal("podman", sandbox.Info.RuntimeName);
        Assert.Equal("/bin/bash (podman: alpine:3.20)", sandbox.ShellDescription);

        var runCall = runner.Calls.Single(c => c.Executable == "podman" && c.Args[0] == "run");
        Assert.Contains("--userns=keep-id", runCall.Args);
        Assert.Contains("--cap-drop=ALL", runCall.Args);
        Assert.Contains("--security-opt=no-new-privileges:true", runCall.Args);
        Assert.Contains(runCall.Args, a => a.StartsWith("type=bind,", StringComparison.Ordinal) && a.EndsWith(",readonly", StringComparison.Ordinal));

        await sandbox.DisposeAsync();
        var rmCall = runner.Calls.Single(c => c.Executable == "podman" && c.Args[0] == "rm");
        Assert.Equal(["rm", "-f", "podman-cid-123"], rmCall.Args);
    }

    [Fact]
    public async Task ContainerSandbox_PullsMissingImage_ExecutesAndCleansUpOnTimeout()
    {
        var ct = TestContext.Current.CancellationToken;
        var inspectCalls = 0;
        var runner = new FakeContainerProcessRunner((exe, args) =>
        {
            if (args[0] == "info")
                return new ContainerProcessResult(0, "linux\n", "", false);
            if (args[0] == "image" && args[1] == "inspect")
            {
                inspectCalls++;
                return new ContainerProcessResult(1, "", "No such image", false);
            }
            if (args[0] == "pull")
                return new ContainerProcessResult(0, "Pulled\n", "", false);
            if (args[0] == "run")
                return new ContainerProcessResult(0, "docker-cid-999\n", "", false);
            if (args[0] == "exec" && args.Any(a => a.Contains("safe.directory", StringComparison.Ordinal)))
                return new ContainerProcessResult(0, "/bin/bash\n", "", false);
            if (args[0] == "exec" && args.Any(a => a.Contains("sleep 999", StringComparison.Ordinal)))
                return new ContainerProcessResult(null, "partial out", "", TimedOut: true);
            return new ContainerProcessResult(0, "", "", false);
        });

        var options = new CliOptions
        {
            WorkDirectory = _workDir,
            EnableBash = true,
            Sandbox = SandboxMode.Docker,
            SandboxImage = "mcr.microsoft.com/dotnet/sdk:11.0",
            SandboxImageFromCli = true,
        };

        var statuses = new List<string>();
        await using var sandbox = await ContainerSandbox.StartAsync(
            options,
            onStatus: statuses.Add,
            runner: runner,
            isLinuxHostOverride: false,
            ct: ct);

        Assert.Equal(1, inspectCalls);
        Assert.Contains(runner.Calls, c => c.Args[0] == "pull" && c.Args[1] == "mcr.microsoft.com/dotnet/sdk:11.0");
        Assert.Contains(statuses, s => s.Contains("Pulling sandbox image"));

        var result = await sandbox.ExecuteAsync(new CommandExecutionRequest
        {
            Command = "sleep 999",
            TimeoutMs = 1_000,
        }, ct);

        Assert.True(result.TimedOut);
        Assert.Equal("partial out", result.StandardOutput);
        Assert.Contains("process group termination", result.DiagnosticNote, StringComparison.OrdinalIgnoreCase);
        // Verify in-container kill cleanup exec ran after timeout without dash-incompatible '--'.
        var killCall = runner.Calls.Single(c => c.Args[0] == "exec" && c.Args.Any(a => a.Contains("kill -TERM", StringComparison.Ordinal)));
        Assert.DoesNotContain(killCall.Args, a => a.Contains("kill -TERM --", StringComparison.Ordinal));
        Assert.Contains(killCall.Args, a => a.Contains("kill -TERM -\"$p\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ContainerSandbox_UsesDevContainerOverConfigImage_AndFailsWhenNoImageProvided()
    {
        var ct = TestContext.Current.CancellationToken;
        var runner = new FakeContainerProcessRunner((exe, args) => args[0] switch
        {
            "info" => new ContainerProcessResult(0, "linux\n", "", false),
            "image" => new ContainerProcessResult(0, "[]", "", false),
            "run" => new ContainerProcessResult(0, "cid-dev\n", "", false),
            "exec" => new ContainerProcessResult(0, "/bin/bash\n", "", false),
            _ => new ContainerProcessResult(0, "", "", false),
        });

        // No devcontainer and no image -> fail fast.
        var missingImgOpts = new CliOptions
        {
            WorkDirectory = _workDir,
            EnableBash = true,
            Sandbox = SandboxMode.Docker,
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ContainerSandbox.StartAsync(missingImgOpts, runner: runner, isLinuxHostOverride: false, ct: ct));

        // Add .devcontainer/devcontainer.json -> wins over config-level SandboxImage.
        var devDir = Path.Combine(_workDir, ".devcontainer");
        Directory.CreateDirectory(devDir);
        File.WriteAllText(Path.Combine(devDir, "devcontainer.json"), """
            {
              "name": "Repo Container",
              "image": "mcr.microsoft.com/dotnet/sdk:11.0",
              "workspaceFolder": "/workspaces/repo"
            }
            """);

        var optsWithConfigFallback = new CliOptions
        {
            WorkDirectory = _workDir,
            EnableBash = true,
            Sandbox = SandboxMode.Docker,
            SandboxImage = "ubuntu:24.04",
            SandboxImageFromCli = false,
        };

        await using var sandbox = await ContainerSandbox.StartAsync(
            optsWithConfigFallback,
            runner: runner,
            isLinuxHostOverride: false,
            ct: ct);

        Assert.Equal("/workspaces/repo", sandbox.WorkspaceFolder);
        Assert.Contains("mcr.microsoft.com/dotnet/sdk:11.0", sandbox.Info.Image);
    }

    [Fact]
    public void EnvironmentDigest_WithSandbox_ReportsContainerOsAndWorkspace()
    {
        var digest = new EnvironmentDigest((_, _, _, _) => "host-should-not-run");
        var options = new CliOptions
        {
            WorkDirectory = _workDir,
            EnableBash = true,
            Sandbox = SandboxMode.Docker,
        };
        var sandboxInfo = new ContainerSandboxInfo(
            RuntimeName: "docker",
            Image: "mcr.microsoft.com/dotnet/sdk:11.0",
            ContainerId: "cid123",
            WorkspaceFolder: "/workspace",
            ResolvedShell: "/bin/bash",
            DevContainerName: "SharpCoder (.NET 11)",
            ReadOnlyWorkspace: false,
            MemoryLimit: "4g");

        var output = digest.Build(
            options,
            "/bin/bash (docker: mcr.microsoft.com/dotnet/sdk:11.0)",
            sandboxInfo,
            ct: TestContext.Current.CancellationToken,
            containerProbe: (cmd, _) => cmd switch
            {
                "uname -srm" => "Linux 6.6.0 x86_64",
                "dotnet --version" => "11.0.100",
                "git rev-parse --abbrev-ref HEAD" => "develop",
                "git status --short" => "",
                "git log -1 --oneline" => "abc1234 Initial",
                _ => null,
            });

        Assert.Contains("Sandbox: docker (mcr.microsoft.com/dotnet/sdk:11.0; workspace mounted at /workspace)", output);
        Assert.Contains("OS: Linux 6.6.0 x86_64 (container;", output);
        Assert.Contains("Work directory: /workspace", output);
        Assert.Contains("dotnet SDK: 11.0.100", output);
        Assert.Contains("/workspace paths mapped automatically", output);
    }

    [Fact]
    public async Task ContainerSandbox_MissingDevContainerUser_FallsBackToHostUidAndWarns()
    {
        var ct = TestContext.Current.CancellationToken;
        var warnings = new List<string>();
        var runner = new FakeContainerProcessRunner((exe, args) => args[0] switch
        {
            "info" => new ContainerProcessResult(0, "linux\n", "", false),
            "image" => new ContainerProcessResult(0, "[]", "", false),
            "run" when args.Contains("--network") => new ContainerProcessResult(1, "", "id: 'vscode': no such user", false),
            "run" => new ContainerProcessResult(0, "cid-user\n", "", false),
            "exec" => new ContainerProcessResult(0, "/bin/bash\n", "", false),
            _ => new ContainerProcessResult(0, "", "", false),
        });

        var devDir = Path.Combine(_workDir, ".devcontainer");
        Directory.CreateDirectory(devDir);
        File.WriteAllText(Path.Combine(devDir, "devcontainer.json"), """
            {
              "name": "Custom",
              "image": "mcr.microsoft.com/dotnet/sdk:11.0",
              "remoteUser": "vscode"
            }
            """);

        var options = new CliOptions
        {
            WorkDirectory = _workDir,
            EnableBash = true,
            Sandbox = SandboxMode.Docker,
        };

        await using var sandbox = await ContainerSandbox.StartAsync(
            options,
            onWarning: warnings.Add,
            runner: runner,
            isLinuxHostOverride: true,
            hostUidGidOverride: "1000:1000",
            ct: ct);

        // One throwaway probe container checks the passwd entry before the real container starts.
        var probe = runner.Calls.Single(c => c.Args[0] == "run" && c.Args.Contains("--network"));
        Assert.Equal(["run", "--rm", "--network", "none", "--entrypoint", "/bin/sh", "mcr.microsoft.com/dotnet/sdk:11.0", "-c", "id 'vscode' >/dev/null 2>&1"], probe.Args);

        var run = runner.Calls.Single(c => c.Args[0] == "run" && !c.Args.Contains("--network"));
        Assert.DoesNotContain("vscode", run.Args);
        Assert.Equal(["--user", "1000:1000"], run.Args.SkipWhile(a => a != "--user").Take(2));
        Assert.Contains("user 'vscode' does not exist in image", warnings.Single(), StringComparison.Ordinal);
        Assert.Contains("host uid:gid 1000:1000", warnings.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ContainerSandbox_ExistingDevContainerUser_IsPassedToRunWithoutWarning()
    {
        var ct = TestContext.Current.CancellationToken;
        var warnings = new List<string>();
        var runner = new FakeContainerProcessRunner((exe, args) => args[0] switch
        {
            "info" => new ContainerProcessResult(0, "linux\n", "", false),
            "image" => new ContainerProcessResult(0, "[]", "", false),
            "run" when args.Contains("--network") => new ContainerProcessResult(0, "", "", false),
            "run" => new ContainerProcessResult(0, "cid-user\n", "", false),
            "exec" => new ContainerProcessResult(0, "/bin/bash\n", "", false),
            _ => new ContainerProcessResult(0, "", "", false),
        });

        var devDir = Path.Combine(_workDir, ".devcontainer");
        Directory.CreateDirectory(devDir);
        File.WriteAllText(Path.Combine(devDir, "devcontainer.json"), """
            { "image": "mcr.microsoft.com/devcontainers/dotnet:11.0", "containerUser": "vscode:vscode" }
            """);

        await using var sandbox = await ContainerSandbox.StartAsync(
            new CliOptions { WorkDirectory = _workDir, EnableBash = true, Sandbox = SandboxMode.Docker },
            onWarning: warnings.Add,
            runner: runner,
            isLinuxHostOverride: false,
            ct: ct);

        var run = runner.Calls.Single(c => c.Args[0] == "run" && !c.Args.Contains("--network"));
        Assert.Equal(["--user", "vscode:vscode"], run.Args.SkipWhile(a => a != "--user").Take(2));
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task ResolveImageUser_NumericSpecSkipsProbe_AndUnverifiedProbeKeepsRequestedUser()
    {
        var ct = TestContext.Current.CancellationToken;
        var linux = new ContainerRuntimeProfile("docker", "docker", IsPodman: false, IsRootlessPodmanOnLinux: false, HostLinuxUidGid: "1000:1000", IsLinuxHost: true);
        var noProbes = new FakeContainerProcessRunner((_, _) => new ContainerProcessResult(0, "", "", false));

        Assert.Equal("1000:1000", await ContainerSandbox.ResolveImageUserAsync(linux, noProbes, "img", "1000:1000", null, ct));
        Assert.Equal("0", await ContainerSandbox.ResolveImageUserAsync(linux, noProbes, "img", "0", null, ct));
        Assert.Empty(noProbes.Calls);
        Assert.Null(await ContainerSandbox.ResolveImageUserAsync(linux, noProbes, "img", null, null, ct));

        // A timed-out or failed probe cannot prove the user is missing: keep it so the runtime decides.
        var timedOut = new FakeContainerProcessRunner((_, _) => new ContainerProcessResult(null, "", "", TimedOut: true));
        Assert.Equal("vscode", await ContainerSandbox.ResolveImageUserAsync(linux, timedOut, "img", "vscode", null, ct));

        var throwing = new FakeContainerProcessRunner((_, _) => throw new InvalidOperationException("boom"));
        Assert.Equal("vscode", await ContainerSandbox.ResolveImageUserAsync(linux, throwing, "img", "vscode", null, ct));

        // Rootless Podman maps ids itself and never receives a named user.
        var rootless = linux with { IsRootlessPodmanOnLinux = true };
        Assert.Null(await ContainerSandbox.ResolveImageUserAsync(rootless, noProbes, "img", "vscode", null, ct));
        Assert.Empty(noProbes.Calls);

        // Missing user on a non-Linux host falls back to the image default user (no --user at all).
        var warnings = new List<string>();
        var missing = new FakeContainerProcessRunner((_, _) => new ContainerProcessResult(1, "", "", false));
        Assert.Null(await ContainerSandbox.ResolveImageUserAsync(linux with { IsLinuxHost = false, HostLinuxUidGid = null }, missing, "img", "vscode", warnings.Add, ct));
        Assert.Contains("the image's default user", warnings.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void StartupErrorHints_CoversDockerPodmanAndDevContainer()
    {
        Assert.NotNull(StartupErrorHints.For("Sandbox mode 'docker' was requested, but no healthy container runtime is available"));
        Assert.Contains("podman machine start", StartupErrorHints.For("podman: connection refused")!);
        Assert.Contains("--sandbox-image", StartupErrorHints.For("Invalid JSON in devcontainer.json")!);
        Assert.Contains("remoteUser/containerUser", StartupErrorHints.For("docker: Error response from daemon: unable to find user vscode: no matching entries in passwd file")!);
    }

    [Fact]
    public void ConsoleUi_Configuration_ShowsSandboxRow()
    {
        var console = new TestConsole();
        var ui = new ConsoleUi { RenderConsole = console };
        var sandboxInfo = new ContainerSandboxInfo(
            RuntimeName: "docker",
            Image: "mcr.microsoft.com/dotnet/sdk:11.0",
            ContainerId: "cid123",
            WorkspaceFolder: "/workspace",
            ResolvedShell: "/bin/bash",
            DevContainerName: null,
            ReadOnlyWorkspace: false,
            MemoryLimit: "4g");

        ui.Configuration(
            model: "ollama-local/test",
            workDirectory: _workDir,
            maxSteps: 25,
            enableBash: true,
            readOnly: false,
            noEnvContext: false,
            confirmTools: ToolConfirmationMode.Auto,
            reasoning: null,
            contextTokens: null,
            shell: SharpCoder.ShellPreference.Auto,
            resolvedShell: "/bin/bash (docker: mcr.microsoft.com/dotnet/sdk:11.0)",
            sandbox: sandboxInfo);

        var rendered = console.Output;
        Assert.Contains("Sandbox", rendered);
        Assert.Contains("docker", rendered);
        Assert.Contains("mcr.microsoft.com/dotnet/sdk:11.0", rendered);
        Assert.Contains("/workspace", rendered);
    }

    private sealed class FakeContainerProcessRunner(
        Func<string, IReadOnlyList<string>, ContainerProcessResult> handler) : IContainerProcessRunner
    {
        public List<(string Executable, IReadOnlyList<string> Args)> Calls { get; } = [];

        public Task<ContainerProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            int timeoutMs,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Calls.Add((fileName, arguments.ToArray()));
            return Task.FromResult(handler(fileName, arguments));
        }

        public void TryRunSync(string fileName, IReadOnlyList<string> arguments, int timeoutMs)
        {
            Calls.Add((fileName, arguments.ToArray()));
        }
    }
}
