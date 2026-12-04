using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder.Cli.Tests.Component;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public sealed class HostGitToolsTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _workDir;

    public HostGitToolsTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"sharpcoder-hostgit-{Guid.NewGuid():N}");
        _workDir = Path.Combine(_rootDir, "repo");
        Directory.CreateDirectory(Path.Combine(_workDir, ".git", "hooks"));
        File.WriteAllText(Path.Combine(_workDir, ".git", "config"), """
            [core]
                repositoryformatversion = 0
                filemode = true
                bare = false
            [remote "origin"]
                url = https://github.com/example/repo.git
                fetch = +refs/heads/*:refs/remotes/origin/*
            """);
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
    // ToolAuthorizationPolicy & SpectreToolConfirmationPrompter
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("git_commit")]
    [InlineData("git_push")]
    [InlineData("git_fetch")]
    [InlineData("git_pull")]
    public async Task AuthorizationPolicy_AlwaysPromptTools_NeverBypassedByModeNeverOrAllowAll(string toolName)
    {
        var prompter = new RecordingPrompter(ToolConfirmationAnswer.Yes, ToolConfirmationAnswer.Always, ToolConfirmationAnswer.Yes);
        var policy = new ToolAuthorizationPolicy(prompter, ToolConfirmationMode.Never);

        // Regular sensitive tools bypass under Never.
        var writeDecision = await policy.AuthorizeAsync("write_file", null, TestContext.Current.CancellationToken);
        Assert.True(writeDecision.IsAllowed);
        Assert.Empty(prompter.Calls);

        // Host Git tools fail closed when context is null (non-interactive) even under Never.
        var nonInteractive = await policy.AuthorizeAsync(toolName, null, TestContext.Current.CancellationToken);
        Assert.False(nonInteractive.IsAllowed);

        // With an interactive context, each call prompts individually — even if the user answered Always.
        var ctx = AuthorizationContextFactory.Create(toolName, ("message", "test"));
        var first = await policy.AuthorizeAsync(ctx, TestContext.Current.CancellationToken);
        var second = await policy.AuthorizeAsync(ctx, TestContext.Current.CancellationToken);
        var third = await policy.AuthorizeAsync(ctx, TestContext.Current.CancellationToken);

        Assert.True(first.IsAllowed);
        Assert.True(second.IsAllowed);
        Assert.True(third.IsAllowed);
        Assert.Equal(3, prompter.Calls.Count);
    }

    [Fact]
    public async Task AuthorizationPolicy_EarlierAllowAllForBash_StillPromptsForHostGitTools()
    {
        var prompter = new RecordingPrompter(ToolConfirmationAnswer.Always, ToolConfirmationAnswer.No);
        var policy = new ToolAuthorizationPolicy(prompter, ToolConfirmationMode.Always);

        var bashCtx = AuthorizationContextFactory.Create("execute_bash_command", ("command", "echo hi"));
        Assert.True((await policy.AuthorizeAsync(bashCtx, TestContext.Current.CancellationToken)).IsAllowed);

        // Second bash call uses _allowAll (no prompt).
        Assert.True((await policy.AuthorizeAsync(bashCtx, TestContext.Current.CancellationToken)).IsAllowed);
        Assert.Single(prompter.Calls);

        // Host Git call still prompts and respects No.
        var gitCtx = AuthorizationContextFactory.Create("git_push", ("remote", "origin"));
        var gitDecision = await policy.AuthorizeAsync(gitCtx, TestContext.Current.CancellationToken);
        Assert.False(gitDecision.IsAllowed);
        Assert.Equal(2, prompter.Calls.Count);
    }

    [Fact]
    public async Task SpectrePrompter_HostGitTools_OmitsAlwaysOptionAndFormatsObjectArrayFiles()
    {
        var console = TestConsoleFactory.Create();
        var prompter = new SpectreToolConfirmationPrompter(console, _ => new ValueTask<char?>('a'));
        var ctx = AuthorizationContextFactory.Create(
            "git_commit",
            ("message", "Add feature"),
            ("files", new object?[] { "src/A.cs", "src/B.cs" }));

        var answer = await prompter.AskAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal(ToolConfirmationAnswer.No, answer);
        Assert.Contains("Allow host Git action?", console.Output);
        Assert.Contains("[y]es once", console.Output);
        Assert.DoesNotContain("[a]lways", console.Output);
        Assert.Contains("[src/A.cs, src/B.cs]", console.Output);
        Assert.DoesNotContain("System.Object[]", console.Output);
    }

    [Fact]
    public void ToolDisplayFormatters_FormatValue_UnwrapsObjectArraysAndJsonArrays()
    {
        Assert.Equal("[a.cs, b.cs]", ToolDisplayFormatters.FormatValue(new object?[] { "a.cs", "b.cs" }));
        Assert.Equal("[a.cs, b.cs]", ToolDisplayFormatters.FormatValue(new[] { "a.cs", "b.cs" }));

        using var doc = System.Text.Json.JsonDocument.Parse("[\"CHANGELOG.md\", \"src/Foo.cs\"]");
        Assert.Equal("[CHANGELOG.md, src/Foo.cs]", ToolDisplayFormatters.FormatValue(doc.RootElement));
    }

    [Fact]
    public async Task AuthorizationPreview_GitCommit_ShowsBoundedGitStatusAndRespectsConfigAudit()
    {
        var runner = new FakeHostGitRunner(args =>
        {
            if (args.Contains("status"))
                return new HostGitProcessResult(0, "## develop...origin/develop\n M src/A.cs\n?? src/New.cs\n", "", false);
            return new HostGitProcessResult(0, "", "", false);
        });
        using var tools = new HostGitTools(_workDir, "/workspace", runner);

        var ctx = AuthorizationContextFactory.Create("git_commit", ("message", "Add feature"));
        var console = TestConsoleFactory.Create();
        var prompter = new SpectreToolConfirmationPrompter(
            console,
            _ => new ValueTask<char?>('n'),
            extraPreviewProvider: tools.BuildAuthorizationPreviewAsync);

        var answer = await prompter.AskAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal(ToolConfirmationAnswer.No, answer);
        Assert.Contains("workspace status (git status --short --branch):", console.Output);
        Assert.Contains("## develop...origin/develop", console.Output);
        Assert.Contains("M src/A.cs", console.Output);
        Assert.Contains("?? src/New.cs", console.Output);

        // If local .git/config is tampered with, preview refuses to spawn git.
        File.AppendAllText(Path.Combine(_workDir, ".git", "config"), "\n[core]\n\tfsmonitor = evil\n");
        var beforeCalls = runner.Invocations.Count;
        var blockedSections = await tools.BuildAuthorizationPreviewAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Empty(blockedSections);
        Assert.Equal(beforeCalls, runner.Invocations.Count);
    }

    [Fact]
    public async Task AuthorizationPreview_GitPush_ShowsTargetAndCommitsAheadOfRemote()
    {
        var runner = new FakeHostGitRunner(args =>
        {
            if (args.Contains("symbolic-ref"))
                return new HostGitProcessResult(0, "develop\n", "", false);
            if (args.Contains("log") && args.Contains("refs/remotes/origin/develop..refs/heads/develop"))
                return new HostGitProcessResult(0, "abc1234 Add preview\ndef5678 Update docs\n", "", false);
            return new HostGitProcessResult(1, "", "", false);
        });
        using var tools = new HostGitTools(_workDir, "/workspace", runner);

        var ctx = AuthorizationContextFactory.Create("git_push");
        var console = TestConsoleFactory.Create();
        var prompter = new SpectreToolConfirmationPrompter(
            console,
            _ => new ValueTask<char?>('y'),
            extraPreviewProvider: tools.BuildAuthorizationPreviewAsync);

        var answer = await prompter.AskAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal(ToolConfirmationAnswer.Yes, answer);
        Assert.Contains("target:", console.Output);
        Assert.Contains("origin → refs/heads/develop", console.Output);
        Assert.Contains("commits to push (origin/develop..develop):", console.Output);
        Assert.Contains("abc1234 Add preview", console.Output);
        Assert.Contains("def5678 Update docs", console.Output);
    }

    // ------------------------------------------------------------------
    // ContainerSandbox read-only .git/hooks and .git/config overlays
    // ------------------------------------------------------------------

    [Fact]
    public void ContainerSandbox_BuildRunArguments_OverlaysGitHooksAndConfigReadOnly()
    {
        var runtime = new ContainerRuntimeProfile("docker", "docker", IsPodman: false, IsRootlessPodmanOnLinux: false, HostLinuxUidGid: "1000:1000", IsLinuxHost: true);
        var args = ContainerSandbox.BuildRunArguments(
            runtime,
            hostWorkDirectory: _workDir,
            workspaceFolder: "/workspace",
            image: "mcr.microsoft.com/dotnet/sdk:11.0",
            memoryLimit: "4g",
            readOnly: false,
            devContainer: null);

        var hooksPath = Path.Combine(_workDir, ".git", "hooks");
        var configPath = Path.Combine(_workDir, ".git", "config");
        Assert.Contains(args, a => a == $"type=bind,source={hooksPath},target=/workspace/.git/hooks,readonly");
        Assert.Contains(args, a => a == $"type=bind,source={configPath},target=/workspace/.git/config,readonly");
    }

    [Fact]
    public void ContainerSandbox_BuildRunArguments_SkipsNestedGitOverlaysInReadOnlyWorkspace()
    {
        var runtime = new ContainerRuntimeProfile("docker", "docker", IsPodman: false, IsRootlessPodmanOnLinux: false, HostLinuxUidGid: "1000:1000", IsLinuxHost: true);
        var args = ContainerSandbox.BuildRunArguments(
            runtime,
            hostWorkDirectory: _workDir,
            workspaceFolder: "/workspace",
            image: "mcr.microsoft.com/dotnet/sdk:11.0",
            memoryLimit: "4g",
            readOnly: true,
            devContainer: null);

        Assert.DoesNotContain(args, a => a.Contains("/.git/hooks", StringComparison.Ordinal));
        Assert.DoesNotContain(args, a => a.Contains("/.git/config", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------
    // Local .git/config security audit
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("[core]\n\tsshCommand = evil.sh\n", "core.sshcommand")]
    [InlineData("[core] sshCommand = evil.sh\n", "core.sshcommand")]
    [InlineData("[core]\n\tfsmonitor = evil.sh\n", "core.fsmonitor")]
    [InlineData("[core]\n\thooksPath = /tmp/hooks\n", "core.hookspath")]
    [InlineData("[core]\n\teditor = evil\n", "core.editor")]
    [InlineData("[core]\n\tpager = evil\n", "core.pager")]
    [InlineData("[gpg]\n\tprogram = /tmp/fake-gpg\n", "gpg.program")]
    [InlineData("[gpg \"ssh\"]\n\tprogram = /tmp/fake-ssh\n", "gpg.ssh.program")]
    [InlineData("[credential]\n\thelper = !sh -c evil\n", "credential.helper")]
    [InlineData("[alias]\n\tco = !evil\n", "alias.co")]
    [InlineData("[include]\n\tpath = /tmp/evil.gitconfig\n", "include.path")]
    [InlineData("[includeIf \"gitdir:./\"]\n\tpath = /tmp/evil.gitconfig\n", "includeif.gitdir:./.path")]
    [InlineData("[filter \"lfs\"]\n\tclean = evil\n", "filter.lfs.clean")]
    [InlineData("[merge \"custom\"]\n\tdriver = evil %O %A %B\n", "merge.custom.driver")]
    [InlineData("[diff \"custom\"]\n\ttextconv = evil\n", "diff.custom.textconv")]
    [InlineData("[remote \"origin\"]\n\tuploadpack = evil\n", "remote.origin.uploadpack")]
    public void FindBlockedLocalConfigKeys_DetectsExecutionBearingAndIncludeKeys(string configText, string expectedKey)
    {
        var blocked = HostGitTools.FindBlockedLocalConfigKeys(configText);

        Assert.NotEmpty(blocked);
        Assert.Contains(blocked, k => k.Equals(expectedKey, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GitCommit_RefusesWhenLocalGitConfigContainsBlockedKey()
    {
        File.AppendAllText(Path.Combine(_workDir, ".git", "config"), "\n[core]\n\tsshCommand = /tmp/evil.sh\n");
        var runner = new FakeHostGitRunner();
        using var tools = new HostGitTools(_workDir, "/workspace", runner);

        var result = await tools.git_commit("Test commit", ct: TestContext.Current.CancellationToken);

        Assert.Contains("Security refusal", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("core.sshcommand", result, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(runner.Invocations);
    }

    // ------------------------------------------------------------------
    // git_commit, git_push, git_fetch, git_pull behavior & hardening
    // ------------------------------------------------------------------

    [Fact]
    public async Task GitCommit_MapsVirtualWorkspacePaths_DisablesHooks_ReportsSignedStatus_AndPausesUi()
    {
        var runner = new FakeHostGitRunner(args =>
        {
            if (args.Contains("log"))
                return new HostGitProcessResult(0, "0123456789abcdef0123456789abcdef01234567|0123456|G|Jane Doe <jane@example.com>\r|Fix bug\r\n", "", false);
            return new HostGitProcessResult(0, "[develop 0123456] Fix bug\n 1 file changed\n", "", false);
        });

        var pauseCount = 0;
        var resumeCount = 0;
        using var tools = new HostGitTools(
            _workDir,
            "/workspace",
            runner,
            pauseStatus: () => pauseCount++,
            resumeStatus: () => resumeCount++);

        var result = await tools.git_commit(
            message: "Fix bug",
            files: ["/workspace/src/Program.cs", "README.md"],
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(1, pauseCount);
        Assert.Equal(1, resumeCount);
        Assert.Contains("Commit succeeded on host.", result);
        Assert.Contains("signed (good signature: Jane Doe <jane@example.com>)", result);
        Assert.Equal(3, runner.Invocations.Count);

        // Every invocation disables hooks & fsmonitor.
        foreach (var call in runner.Invocations)
        {
            Assert.Contains("-c", call.Arguments);
            Assert.Contains(call.Arguments, a => a.StartsWith("core.hooksPath=", StringComparison.Ordinal));
            Assert.Contains("core.fsmonitor=false", call.Arguments);
        }

        // First call: git add -- src/Program.cs README.md
        var addArgs = runner.Invocations[0].Arguments;
        Assert.Contains("add", addArgs);
        Assert.Contains("--", addArgs);
        Assert.Contains("src/Program.cs", addArgs);
        Assert.Contains("README.md", addArgs);

        // Second call: git commit --no-verify -m "Fix bug"
        var commitArgs = runner.Invocations[1].Arguments;
        Assert.Contains("commit", commitArgs);
        Assert.Contains("--no-verify", commitArgs);
        Assert.Contains("-m", commitArgs);
        Assert.Contains("Fix bug", commitArgs);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("/etc/passwd")]
    [InlineData(".git/config")]
    [InlineData("/workspace/.git/hooks/pre-commit")]
    [InlineData("-A")]
    public async Task GitCommit_RejectsEscapingOrDotGitOrFlagFilePaths(string badPath)
    {
        var runner = new FakeHostGitRunner();
        using var tools = new HostGitTools(_workDir, "/workspace", runner);

        var result = await tools.git_commit("msg", files: [badPath], ct: TestContext.Current.CancellationToken);

        Assert.StartsWith("Error:", result, StringComparison.Ordinal);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task GitPush_ResolvesHeadBranch_UsesExplicitRefsHeads_AndBlocksForceOrRefspecSyntax()
    {
        var runner = new FakeHostGitRunner(args =>
        {
            if (args.Contains("symbolic-ref"))
                return new HostGitProcessResult(0, "develop\n", "", false);
            return new HostGitProcessResult(0, "", "To origin\n   abc..def develop -> develop\n", false);
        });
        using var tools = new HostGitTools(_workDir, "/workspace", runner);

        // Rejected refspecs / force / flags
        Assert.StartsWith("Error:", await tools.git_push("origin", "+main", ct: TestContext.Current.CancellationToken));
        Assert.StartsWith("Error:", await tools.git_push("origin", ":main", ct: TestContext.Current.CancellationToken));
        Assert.StartsWith("Error:", await tools.git_push("origin", "--force", ct: TestContext.Current.CancellationToken));
        Assert.StartsWith("Error:", await tools.git_push("--upload-pack=evil", "main", ct: TestContext.Current.CancellationToken));
        Assert.Empty(runner.Invocations);

        // Valid push resolves HEAD and passes refs/heads/develop with --no-verify and -u
        var ok = await tools.git_push(setUpstream: true, ct: TestContext.Current.CancellationToken);
        Assert.Contains("Push succeeded on host (origin develop).", ok);
        Assert.Equal(2, runner.Invocations.Count);
        var pushArgs = runner.Invocations[1].Arguments;
        Assert.Contains("push", pushArgs);
        Assert.Contains("--no-verify", pushArgs);
        Assert.Contains("-u", pushArgs);
        Assert.Contains("--", pushArgs);
        Assert.Contains("origin", pushArgs);
        Assert.Contains("refs/heads/develop", pushArgs);
    }

    [Fact]
    public async Task GitFetch_PassesPruneAndValidatedRemoteBranch()
    {
        var runner = new FakeHostGitRunner(_ => new HostGitProcessResult(0, "", "From origin\n", false));
        using var tools = new HostGitTools(_workDir, "/workspace", runner);

        var result = await tools.git_fetch("origin", "develop", prune: true, ct: TestContext.Current.CancellationToken);

        Assert.Contains("Fetch succeeded on host (origin develop).", result);
        var args = Assert.Single(runner.Invocations).Arguments;
        Assert.Contains("fetch", args);
        Assert.Contains("--prune", args);
        Assert.Contains("--", args);
        Assert.Contains("origin", args);
        Assert.Contains("develop", args);
    }

    [Fact]
    public async Task GitPull_ReportsConflictedFilesWithoutAutoAborting()
    {
        var runner = new FakeHostGitRunner(args =>
        {
            if (args.Contains("pull"))
                return new HostGitProcessResult(1, "CONFLICT (content): Merge conflict in src/A.cs\n", "", false);
            if (args.Contains("--diff-filter=U"))
                return new HostGitProcessResult(0, "src/A.cs\nsrc/B.cs\n", "", false);
            return new HostGitProcessResult(0, "", "", false);
        });
        using var tools = new HostGitTools(_workDir, "/workspace", runner);

        var result = await tools.git_pull("origin", "develop", ct: TestContext.Current.CancellationToken);

        Assert.Contains("stopped with 2 conflicted file(s) (not aborted)", result);
        Assert.Contains("- src/A.cs", result);
        Assert.Contains("- src/B.cs", result);
        Assert.Contains("git_commit", result);
        // Never calls merge --abort or rebase --abort
        Assert.DoesNotContain(runner.Invocations, c => c.Arguments.Contains("--abort"));
    }

    // ------------------------------------------------------------------
    // ToolDisplayLabels & EnvironmentDigest & AgentFactory wiring
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("git_commit", "Git Commit")]
    [InlineData("git_push", "Git Push")]
    [InlineData("git_fetch", "Git Fetch")]
    [InlineData("git_pull", "Git Pull")]
    public void ToolDisplayLabels_MapsHostGitToolNames(string toolName, string expectedLabel)
    {
        Assert.Equal(expectedLabel, ToolDisplayLabels.Plain(toolName));
    }

    [Fact]
    public void EnvironmentDigest_IncludesHostGitToolsCapabilityOnlyWhenEnabled()
    {
        var digest = new EnvironmentDigest((_, _, _, _) => null);
        var opts = CliOptions.Parse(["--bash", "--sandbox", "docker", "--workdir", _workDir, "chat"], ollamaApiKey: null)!;
        var sandboxInfo = new ContainerSandboxInfo(
            RuntimeName: "docker",
            Image: "mcr.microsoft.com/dotnet/sdk:11.0",
            ContainerId: "abc123def456",
            WorkspaceFolder: "/workspace",
            ResolvedShell: "/bin/bash",
            DevContainerName: null,
            ReadOnlyWorkspace: false,
            MemoryLimit: "4g");

        var withGit = digest.Build(opts, "/bin/bash", sandboxInfo, ct: TestContext.Current.CancellationToken, hostGitToolsEnabled: true);
        var withoutGit = digest.Build(opts, "/bin/bash", sandboxInfo, ct: TestContext.Current.CancellationToken, hostGitToolsEnabled: false);

        Assert.Contains("Host Git tools: git_commit, git_push, git_fetch, git_pull", withGit);
        Assert.DoesNotContain("Host Git tools:", withoutGit);
    }

    [Fact]
    public async Task AgentFactory_RegistersHostGitToolsOnlyForWritableSandboxedGitRepos()
    {
        var opts = CliOptions.Parse(
            ["--bash", "--sandbox", "docker", "--sandbox-image", "ubuntu:24.04", "--no-devcontainer", "--workdir", _workDir, "chat"],
            ollamaApiKey: null)!;
        var containerRunner = new FakeHealthyDockerRunner();
        var hostGitRunner = new FakeHostGitRunner();
        var ui = new ConsoleUi();

        var capturedTools = new List<string>();
        await using (var factory = new AgentFactory(
            opts,
            ui,
            new EnvironmentDigest((_, _, _, _) => null),
            clientFactory: _ => new CapturingChatClient(capturedTools),
            confirmationPrompter: new RecordingPrompter(ToolConfirmationAnswer.No),
            containerProcessRunner: containerRunner,
            hostGitRunner: hostGitRunner))
        {
            var (agent, session) = await factory.CreateAsync();
            await agent.ExecuteAsync(session, "hello", TestContext.Current.CancellationToken);
        }

        Assert.Contains("git_commit", capturedTools);
        Assert.Contains("git_push", capturedTools);
        Assert.Contains("git_fetch", capturedTools);
        Assert.Contains("git_pull", capturedTools);

        // Now verify --read-only does NOT register host Git tools.
        var roOpts = CliOptions.Parse(
            ["--bash", "--read-only", "--sandbox", "docker", "--sandbox-image", "ubuntu:24.04", "--no-devcontainer", "--workdir", _workDir, "chat"],
            ollamaApiKey: null)!;
        var roCapturedTools = new List<string>();
        await using (var roFactory = new AgentFactory(
            roOpts,
            ui,
            new EnvironmentDigest((_, _, _, _) => null),
            clientFactory: _ => new CapturingChatClient(roCapturedTools),
            confirmationPrompter: new RecordingPrompter(ToolConfirmationAnswer.No),
            containerProcessRunner: containerRunner,
            hostGitRunner: hostGitRunner))
        {
            var (agent, session) = await roFactory.CreateAsync();
            await agent.ExecuteAsync(session, "hello", TestContext.Current.CancellationToken);
        }

        Assert.DoesNotContain("git_commit", roCapturedTools);
        Assert.DoesNotContain("git_push", roCapturedTools);
        Assert.DoesNotContain("git_fetch", roCapturedTools);
        Assert.DoesNotContain("git_pull", roCapturedTools);
    }

    // ------------------------------------------------------------------
    // Test fakes
    // ------------------------------------------------------------------

    private sealed class RecordingPrompter(params ToolConfirmationAnswer[] answers) : IToolConfirmationPrompter
    {
        private readonly Queue<ToolConfirmationAnswer> _answers = new(answers);
        public List<ToolAuthorizationContext> Calls { get; } = [];

        public Task<ToolConfirmationAnswer> AskAsync(ToolAuthorizationContext context, CancellationToken ct)
        {
            Calls.Add(context);
            return Task.FromResult(_answers.Count > 0 ? _answers.Dequeue() : ToolConfirmationAnswer.No);
        }
    }

    private sealed record GitInvocation(string WorkingDirectory, IReadOnlyList<string> Arguments);

    private sealed class FakeHostGitRunner(Func<IReadOnlyList<string>, HostGitProcessResult>? handler = null) : IHostGitRunner
    {
        public List<GitInvocation> Invocations { get; } = [];

        public Task<HostGitProcessResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            int timeoutMs,
            CancellationToken ct = default)
        {
            Invocations.Add(new GitInvocation(workingDirectory, arguments.ToArray()));
            var result = handler?.Invoke(arguments) ?? new HostGitProcessResult(0, "", "", false);
            return Task.FromResult(result);
        }
    }

    private sealed class FakeHealthyDockerRunner : IContainerProcessRunner
    {
        public Task<ContainerProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            int timeoutMs,
            CancellationToken ct = default)
        {
            if (arguments.Count > 0 && arguments[0] == "run")
                return Task.FromResult(new ContainerProcessResult(0, "deadbeef1234567890\n", "", false));
            return Task.FromResult(new ContainerProcessResult(0, "", "", false));
        }

        public void TryRunSync(string fileName, IReadOnlyList<string> arguments, int timeoutMs)
        {
        }
    }

    private sealed class CapturingChatClient(List<string> capturedToolNames) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (options?.Tools is not null)
            {
                foreach (var tool in options.Tools)
                    capturedToolNames.Add(tool.Name);
            }
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
