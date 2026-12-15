using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Renci.SshNet;
using SharpCoder.Providers;
using SharpCoder.SubAgents;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Ssh;

public sealed class SshPhase4WiringTests : IDisposable
{
    private readonly string _tempDir;

    public SshPhase4WiringTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sc-ssh-p4-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // --------------------------------------------------------- CliOptions & ConfigFile

    [Fact]
    public void CliOptions_ParsesSshFlagsAndEqualsForms_AndRejectsConflicts()
    {
        var opts = CliOptions.Parse([
            "--ssh=ops@prod.example:2222",
            "--ssh-key", "/tmp/k1",
            "--ssh-key=/tmp/k2",
            "--ssh-mode=full",
            "--ssh-workdir=/srv/app",
            "--ssh-shell=posix",
            "--ssh-no-agent",
            "--ssh-sandbox",
            "-y",
            "chat",
        ])!;

        Assert.Equal("ops@prod.example:2222", opts.SshTarget);
        Assert.Equal(["/tmp/k1", "/tmp/k2"], opts.SshIdentityFiles);
        Assert.Equal(SshAccessMode.Full, opts.SshMode);
        Assert.Equal("/srv/app", opts.SshWorkDirectory);
        Assert.Equal(SshShellProfile.Posix, opts.SshShell);
        Assert.True(opts.SshNoAgent);
        Assert.True(opts.SshSandbox);
        Assert.True(opts.ConfirmToolsFromExplicitCli);

        // Orphan --ssh-* flags rejected
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(["--ssh-port", "2222"]));
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(["--ssh-sandbox"]));
        // --sandbox + --ssh-sandbox rejected
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(["--sandbox", "docker", "--ssh", "prod", "--ssh-sandbox"]));
        // --read-only + explicit --ssh-mode confirm/full rejected; implicit defaults to ReadOnly
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(["--read-only", "--ssh", "prod", "--ssh-mode", "full"]));
        var roOpts = CliOptions.Parse(["--read-only", "--ssh", "prod"])!;
        Assert.Equal(SshAccessMode.ReadOnly, roOpts.SshMode);
        // Inline :port + --ssh-port rejected
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(["--ssh", "prod:2222", "--ssh-port", "2200"]));
        // URI password never echoed
        var pwEx = Assert.Throws<ArgumentException>(() => CliOptions.Parse(["--ssh", "ssh://alice:SuperSecret123@prod"]));
        Assert.DoesNotContain("SuperSecret123", pwEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CliOptions_ConfirmToolsFromExplicitCli_DistinguishesYamlNeverFromCliYes()
    {
        var yamlNever = CliOptions.Parse(
            ["--confirm-tools", "never", "chat"],
            ollamaApiKey: null,
            envFile: null,
            config: null,
            home: null,
            noSessionHistoryFromEnvironment: null,
            explicitCliArgStartIndex: 2)!;
        Assert.Equal(ToolConfirmationMode.Never, yamlNever.ConfirmTools);
        Assert.False(yamlNever.ConfirmToolsFromExplicitCli);

        var cliYesAfterYaml = CliOptions.Parse(
            ["--confirm-tools", "never", "-y", "chat"],
            ollamaApiKey: null,
            envFile: null,
            config: null,
            home: null,
            noSessionHistoryFromEnvironment: null,
            explicitCliArgStartIndex: 2)!;
        Assert.True(cliYesAfterYaml.ConfirmToolsFromExplicitCli);

        var cliAlwaysOverridesYamlNever = CliOptions.Parse(
            ["--confirm-tools", "never", "--confirm-tools", "always", "chat"],
            ollamaApiKey: null,
            envFile: null,
            config: null,
            home: null,
            noSessionHistoryFromEnvironment: null,
            explicitCliArgStartIndex: 2)!;
        Assert.Equal(ToolConfirmationMode.Always, cliAlwaysOverridesYamlNever.ConfirmTools);
        Assert.False(cliAlwaysOverridesYamlNever.ConfirmToolsFromExplicitCli);
    }

    [Fact]
    public void ConfigFile_RejectsUnknownSshKeysInYaml()
    {
        Assert.ThrowsAny<Exception>(() => ConfigFile.Deserialize("ssh: prod\n"));
        Assert.ThrowsAny<Exception>(() => ConfigFile.Deserialize("ssh-mode: full\n"));
    }

    // --------------------------------------------------------- AgentFactory profiles, Q7, B1, /model, overlap, cancel

    [Fact]
    public async Task AgentFactory_SideBySide_RemoteOnly_And_LostLocked_EnforceQ7AndRestoreBaseline()
    {
        var ct = TestContext.Current.CancellationToken;
        var workDir = CreateWorkDir();
        var homeDir = Path.Combine(_tempDir, "home");
        Directory.CreateDirectory(homeDir);

        var optionsWithWebAndSub = CliOptions.Parse([
            "--home", homeDir,
            "--workdir", workDir,
            "--bash",
            "--ssh", "ops@prod",
            "--ssh-mode", "confirm",
            "--sub-agents",
            "chat",
        ], ollamaApiKey: "ollama-key")!;

        var ui = new ConsoleUi { RenderConsole = new TestConsole(), StatusInteractiveOverride = true };
        var fakeTransport = new FakeTransport(sftp: true, posixRename: true);
        var client = new CapturingChatClient();

        using var sessions = new SessionManager(new SharpCoderHome(homeDir, SharpCoderHomeSource.CommandLine), optionsWithWebAndSub, "test");
        var active = await sessions.LoadOrCreateAsync(ct);

        await using var factory2 = new AgentFactory(
            optionsWithWebAndSub,
            ui,
            new EnvironmentDigest((_, _, _, _) => null),
            _ => client,
            webCredentialAccessor: () => "ollama-key",
            sshTransport: fakeTransport,
            sshConfigParser: new SshConfigParser(Path.Combine(_tempDir, "missing_ssh_config")),
            knownHostsStore: new AppOwnedKnownHostsStore(homeDir, canSave: false),
            sshAgentClient: new NullAgentClient(),
            sshPrompter: new ScriptedAuthPrompter(true))
        {
            ArtifactTools = new SessionArtifactTools(sessions, optionsWithWebAndSub),
            QuestionTools = new UserQuestionTools(new DummyQuestionPrompter(() => true)),
        };

        var (agent, session) = await factory2.CreateAsync(active.Session, ct);

        // 1. Side-by-side: local + ssh_* + sub-agents + artifacts + web + ask_user all registered!
        await agent.ExecuteAsync(session, "hi", ct);
        Assert.Contains("execute_bash_command", client.LastToolNames);
        Assert.Contains("read_file", client.LastToolNames);
        Assert.Contains("start_sub_agent", client.LastToolNames);
        Assert.Contains("ssh_exec", client.LastToolNames);
        Assert.Contains("ssh_read_file", client.LastToolNames);
        Assert.Contains("ask_user", client.LastToolNames);
        Assert.Contains("web_search", client.LastToolNames);
        Assert.Contains("list_session_artifacts", client.LastToolNames);
        Assert.Contains("# Remote SSH Connection", client.LastSystemPrompt);
        Assert.Contains("# Environment context", client.LastSystemPrompt);

        // Sub-agent child NEVER receives ssh_* tools!
        var subMgr = factory2.Agent.ActiveSubAgentManager!;
        var childInfo = await subMgr.StartAsync(new SubAgentRequest { Task = "inspect" }, ct);
        await subMgr.AwaitAsync([childInfo.Id], ct);
        Assert.DoesNotContain(client.LastToolNames, n => n.StartsWith("ssh_", StringComparison.Ordinal));

        // 2. Switch to Remote-Only (/ssh sandbox on): local bash/files/skills/digest/sub-agents GONE,
        // remote-only SystemPrompt active, while Q7 tools (ask_user, artifacts, web, ssh_*) RETAINED!
        await factory2.SshManager.SetRemoteOnlyProfileAsync(true, ct);
        await factory2.SyncSshProfileAsync(ct);
        Assert.True(factory2.IsRemoteOnlySshProfile);

        await factory2.Agent.ExecuteAsync(session, "remote", ct);
        Assert.DoesNotContain("execute_bash_command", client.LastToolNames);
        Assert.DoesNotContain("read_file", client.LastToolNames);
        Assert.DoesNotContain("list_skills", client.LastToolNames);
        Assert.DoesNotContain("start_sub_agent", client.LastToolNames);
        Assert.Contains("ssh_exec", client.LastToolNames);
        Assert.Contains("ask_user", client.LastToolNames);
        Assert.Contains("web_search", client.LastToolNames);
        Assert.Contains("list_session_artifacts", client.LastToolNames);
        Assert.Contains("operating on a remote host over SSH", client.LastSystemPrompt);
        Assert.DoesNotContain("# Environment context", client.LastSystemPrompt);

        // 3. Transport drop while remote-only -> LostLocked -> 0 ssh_* AND 0 local tools!
        fakeTransport.LastSession!.SimulateDrop("network reset");
        await factory2.SyncSshProfileAsync(ct);
        Assert.Equal(SshConnectionState.LostLocked, factory2.SshManager.Snapshot.State);

        await factory2.Agent.ExecuteAsync(session, "locked", ct);
        Assert.DoesNotContain(client.LastToolNames, n => n.StartsWith("ssh_", StringComparison.Ordinal));
        Assert.DoesNotContain("execute_bash_command", client.LastToolNames);
        Assert.DoesNotContain("read_file", client.LastToolNames);
        Assert.Contains("Remote SSH connection was lost", client.LastSystemPrompt, StringComparison.OrdinalIgnoreCase);

        // 4. Explicit /ssh disconnect restores full local baseline losslessly!
        await factory2.SshManager.DisconnectAsync("user", ct);
        await factory2.SyncSshProfileAsync(ct);
        Assert.False(factory2.IsRemoteOnlySshProfile);

        await factory2.Agent.ExecuteAsync(session, "restored", ct);
        Assert.Contains("execute_bash_command", client.LastToolNames);
        Assert.Contains("read_file", client.LastToolNames);
        Assert.Contains("start_sub_agent", client.LastToolNames);
        Assert.DoesNotContain(client.LastToolNames, n => n.StartsWith("ssh_", StringComparison.Ordinal));
        Assert.Contains("# Environment context", client.LastSystemPrompt);
    }

    [Fact]
    public async Task PreparedAgentRebind_ConcurrentSshDropBeforeCommit_RebuildsAtomicallyToLostLockedAndClearsGrant()
    {
        var ct = TestContext.Current.CancellationToken;
        var workDir = CreateWorkDir();
        var homeDir = Path.Combine(_tempDir, "rebind-home");
        Directory.CreateDirectory(homeDir);

        var options = CliOptions.Parse([
            "--home", homeDir,
            "--workdir", workDir,
            "--bash",
            "--ssh", "ops@prod",
            "--ssh-mode", "full",
            "--ssh-sandbox",
            "chat",
        ])!;

        var ui = new ConsoleUi { RenderConsole = new TestConsole(), StatusInteractiveOverride = true };
        var fakeTransport = new FakeTransport(sftp: true, posixRename: true);
        var client = new CapturingChatClient();

        using var sessions = new SessionManager(new SharpCoderHome(homeDir, SharpCoderHomeSource.CommandLine), options, "test");
        var active = await sessions.LoadOrCreateAsync(ct);

        await using var factory = new AgentFactory(
            options,
            ui,
            new EnvironmentDigest((_, _, _, _) => null),
            _ => client,
            sshTransport: fakeTransport,
            sshConfigParser: new SshConfigParser(Path.Combine(_tempDir, "missing_ssh_config")),
            knownHostsStore: new AppOwnedKnownHostsStore(homeDir, canSave: false),
            sshAgentClient: new NullAgentClient(),
            sshPrompter: new ScriptedAuthPrompter(true, 'a'))
        {
            ArtifactTools = new SessionArtifactTools(sessions, options),
            SubAgentOriginSessionProvider = () => sessions.Active,
        };
        await factory.CreateAsync(active.Session, ct);

        // Prepare rebind while connected in RemoteOnlySsh
        await using var prepared = factory.PrepareRebindForSession(active);

        // Simulate transport drop into LostLocked BEFORE Commit()!
        fakeTransport.LastSession!.SimulateDrop("unexpected EOF");
        Assert.Equal(SshConnectionState.LostLocked, factory.SshManager.Snapshot.State);

        var nextSession = await sessions.NewAsync("switched", ct, onCommitted: s => prepared.Commit(s));
        await prepared.FinishHousekeepingAsync();

        // Commit detected ProfileRevision drift and rebuilt atomically for LostLocked (0 ssh_* & 0 local tools)!
        await factory.Agent.ExecuteAsync(nextSession.Session, "check", ct);
        Assert.DoesNotContain(client.LastToolNames, n => n.StartsWith("ssh_", StringComparison.Ordinal));
        Assert.DoesNotContain("execute_bash_command", client.LastToolNames);
        Assert.Contains("lost", client.LastSystemPrompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SwitchModel_PreservesActiveSshProfileAndLiveSettings()
    {
        var ct = TestContext.Current.CancellationToken;
        var workDir = CreateWorkDir();
        var options = CliOptions.Parse([
            "--workdir", workDir,
            "--no-session-history",
            "--ssh", "ops@prod",
            "--ssh-sandbox",
            "chat",
        ])!;

        var ui = new ConsoleUi { RenderConsole = new TestConsole() };
        var fakeTransport = new FakeTransport(sftp: true, posixRename: true);
        var client = new CapturingChatClient();

        var modelSettings = new RuntimeModelSettings(options);
        await using var factory = new AgentFactory(
            options,
            ui,
            new EnvironmentDigest((_, _, _, _) => null),
            _ => client,
            sshTransport: fakeTransport,
            sshConfigParser: new SshConfigParser(Path.Combine(_tempDir, "missing_ssh_config")),
            knownHostsStore: new AppOwnedKnownHostsStore(_tempDir, canSave: false),
            sshAgentClient: new NullAgentClient(),
            sshPrompter: new ScriptedAuthPrompter(true))
        {
            ModelSettings = modelSettings,
        };

        var (_, session) = await factory.CreateAsync(null, ct);
        factory.SetReasoning(ReasoningEffort.High);
        factory.SetContextWindow(250_000);

        Assert.True(await factory.SwitchModelAsync("copilot/gpt-5", ct));

        await factory.Agent.ExecuteAsync(session, "after-switch", ct);
        Assert.Contains("ssh_exec", client.LastToolNames);
        Assert.DoesNotContain("read_file", client.LastToolNames);
        Assert.Contains("operating on a remote host over SSH", client.LastSystemPrompt);
        Assert.Equal(ReasoningEffort.High, modelSettings.Current.Reasoning);
        Assert.Equal(250_000, modelSettings.Current.MaxContextTokens);
    }

    [Fact]
    public async Task ContainerOverlapGuard_RefusesOverlappingAuthSockOrSshKeys_AndStartupCancelThrows()
    {
        var ct = TestContext.Current.CancellationToken;
        var workDir = CreateWorkDir();
        var sockInWork = Path.Combine(workDir, "agent.sock");
        var keyInWork = Path.Combine(workDir, "id_ed25519");

        var options = CliOptions.Parse([
            "--workdir", workDir,
            "--no-session-history",
            "--ssh", "ops@prod",
            "--ssh-key", keyInWork,
            "chat",
        ])!;

        await using var factory = new AgentFactory(
            options,
            new ConsoleUi { RenderConsole = new TestConsole() },
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new CapturingChatClient(),
            sshConfigParser: new SshConfigParser(Path.Combine(_tempDir, "missing_ssh_config")))
        {
            PreDotenvSshAuthSock = sockInWork,
        };

        var err = factory.CheckContainerSshOverlap("ops@prod", portOverride: null, explicitIdentityFiles: [keyInWork]);
        Assert.NotNull(err);
        Assert.Contains("SSH_AUTH_SOCK", err, StringComparison.Ordinal);

        // Caller cancellation during startup catalog check rethrows OperationCanceledException!
        var slowCatalog = new FakeModelCatalog { HangList = true };
        var cancelOpts = CliOptions.Parse(["--workdir", workDir, "--no-session-history", "--model", "copilot/gpt-5", "chat"])!;
        await using var cancelFactory = new AgentFactory(
            cancelOpts,
            new ConsoleUi { RenderConsole = new TestConsole() },
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new CapturingChatClient(),
            modelCatalog: slowCatalog);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(30);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelFactory.CreateAsync(null, cts.Token));
    }

    [Fact]
    public async Task StartupSsh_ReadOnlyWithoutSftp_FailsStartupWithZeroUsableTools()
    {
        var ct = TestContext.Current.CancellationToken;
        var workDir = CreateWorkDir();
        var options = CliOptions.Parse([
            "--workdir", workDir,
            "--no-session-history",
            "--ssh", "ops@prod",
            "--ssh-mode", "read-only",
            "chat",
        ])!;

        await using var factory = new AgentFactory(
            options,
            new ConsoleUi { RenderConsole = new TestConsole() },
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new CapturingChatClient(),
            sshTransport: new FakeTransport(sftp: false, posixRename: false),
            sshConfigParser: new SshConfigParser(Path.Combine(_tempDir, "missing_ssh_config")),
            knownHostsStore: new AppOwnedKnownHostsStore(_tempDir, canSave: false),
            sshAgentClient: new NullAgentClient(),
            sshPrompter: new ScriptedAuthPrompter(true));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync(null, ct));
        Assert.Contains("no usable SSH tools", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SshConnectionState.Disconnected, factory.SshManager.Snapshot.State);
    }

    // --------------------------------------------------------- SshCommandHandler

    [Fact]
    public void SshCommandHandler_RoutingAndTokenizer_EnforceGrammarAndWindowsBackslashes()
    {
        Assert.True(SshCommandHandler.IsSshSlashCommand("/ssh"));
        Assert.True(SshCommandHandler.IsSshSlashCommand("/ssh connect prod"));
        Assert.True(SshCommandHandler.IsSshSlashCommand("/ssh\tconnect prod"));
        Assert.True(SshCommandHandler.IsSshSlashCommand("/ssh\nconnect prod"));
        Assert.False(SshCommandHandler.IsSshSlashCommand("/sshfoo"));

        var tokens = SshCommandHandler.Tokenize("""/ssh connect prod -i "C:\Users\alice\.ssh\id_ed25519" --workdir '/srv/a b'""");
        Assert.Equal(["/ssh", "connect", "prod", "-i", @"C:\Users\alice\.ssh\id_ed25519", "--workdir", "/srv/a b"], tokens);
    }

    [Fact]
    public async Task SshCommandHandler_StateChangesGateNonInteractive_AndRedactUriPasswords()
    {
        var ct = TestContext.Current.CancellationToken;
        var console = new TestConsole();
        var ui = new ConsoleUi { RenderConsole = console };
        await using var mgr = CreateManager(sftp: true, out _);

        var interactive = false;
        var events = new List<string>();
        var handler = new SshCommandHandler(
            mgr,
            new SshConfigParser(Path.Combine(_tempDir, "missing_ssh_config")),
            ui,
            syncProfile: _ => Task.CompletedTask,
            canPromptInteractive: () => interactive,
            recordEvent: (kind, target, detail, reason, _) =>
            {
                events.Add($"{kind}:{target}:{detail}");
                return Task.CompletedTask;
            });

        // Read-only status allowed non-interactively
        Assert.True(await handler.HandleAsync("/ssh status", ct));

        // State-changing denied non-interactively
        Assert.False(await handler.HandleAsync("/ssh connect ops@prod", ct));
        Assert.Contains("requires an interactive terminal", console.Output, StringComparison.Ordinal);

        // URI password rejected without echoing or recording in history
        interactive = true;
        Assert.False(await handler.HandleAsync("/ssh connect ssh://alice:SecretPass99@prod", ct));
        Assert.DoesNotContain("SecretPass99", console.Output, StringComparison.Ordinal);

        // Shorthand connect + mode + sandbox + workdir + disconnect
        Assert.True(await handler.HandleAsync("/ssh ops@prod --mode confirm", ct));
        Assert.Equal(SshConnectionState.Connected, mgr.Snapshot.State);
        Assert.True(await handler.HandleAsync("/ssh mode full", ct));
        Assert.Equal(SshAccessMode.Full, mgr.Snapshot.EffectiveMode);
        Assert.True(await handler.HandleAsync("/ssh sandbox on", ct));
        Assert.True(mgr.Snapshot.RemoteOnlyProfile);
        Assert.True(await handler.HandleAsync("/ssh workdir /srv/app", ct));
        Assert.Equal("/srv/app", mgr.Snapshot.RemoteWorkDirectory);
        Assert.True(await handler.HandleAsync("/ssh disconnect", ct));
        Assert.Equal(SshConnectionState.Disconnected, mgr.Snapshot.State);
        Assert.Contains(events, e => e.StartsWith("ssh_connected:", StringComparison.Ordinal));
        Assert.Contains(events, e => e.StartsWith("ssh_disconnected:", StringComparison.Ordinal));
    }

    // --------------------------------------------------------- SessionManager lock-ownership & origin events

    [Fact]
    public async Task SessionManager_CancelledLoadOrCreate_ReleasesLock_AndOriginEventsIgnoreRetiredSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var homeDir = Path.Combine(_tempDir, "sess-home");
        var workDir = CreateWorkDir();
        var home = new SharpCoderHome(homeDir, SharpCoderHomeSource.CommandLine);
        var options = CliOptions.Parse(["--home", homeDir, "--workdir", workDir, "chat"])!;

        // 1. Cancelled LoadOrCreateAsync releases lock cleanly
        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        using (var mgr1 = new SessionManager(home, options, "test"))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => mgr1.LoadOrCreateAsync(canceledCts.Token));
            Assert.Null(mgr1.Active);
        }

        // Another manager can acquire the session without lock conflict!
        using var mgr2 = new SessionManager(home, options, "test");
        var s1 = await mgr2.LoadOrCreateAsync(ct);
        var s1Events = s1.EventsPath!;

        // 2. Origin-attributed SSH event skips retired origin after switch!
        var s2 = await mgr2.NewAsync("second", ct);
        Assert.True(s1.IsRetired);
        await mgr2.RecordSshEventAsync(s1, "ssh_lost", "ops@prod", "drop", "disconnected", ct);
        var s1Log = await File.ReadAllTextAsync(s1Events, ct);
        Assert.DoesNotContain("ssh_lost", s1Log, StringComparison.Ordinal);

        await mgr2.RecordSshEventAsync(s2, "ssh_lost", "ops@prod", "drop", "locked", ct);
        var s2Log = await File.ReadAllTextAsync(s2.EventsPath!, ct);
        Assert.Contains("ssh_lost", s2Log, StringComparison.Ordinal);
    }

    // --------------------------------------------------------- Phase 4 review hardening regressions

    [Fact]
    public async Task SshAuthorizationGate_YamlNeverOnTty_StillPromptsInFullMode()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var mgr = CreateManager(sftp: true, out _);
        await mgr.ConnectAsync(new SshConnectSpec("ops@prod", RequestedMode: SshAccessMode.Full), ct);

        // Local policy is Never (as when loaded from YAML confirm-tools: never),
        // but allowUnattendedSsh is FALSE (not from explicit CLI -y). On a TTY, full mode MUST still prompt!
        var localPolicy = new ToolAuthorizationPolicy(new DummyLocalPrompter(), ToolConfirmationMode.Never);
        var prompter = new ScriptedAuthPrompter(canPrompt: true, 'y');
        var gate = new SshAuthorizationGate(localPolicy, mgr, new TestConsole(), prompter, allowUnattendedSsh: false);

        var ch = new SshTurnChannel("t-yaml", "s1");
        using (SshTurnContext.EnterTurnScope(ch))
        {
            ch.BeginToolCall(new ToolCallUpdate { Name = "ssh_exec", CallId = "c1" });
            var decision = await gate.AuthorizeSshAsync(
                "ssh_exec",
                new Dictionary<string, object?> { ["command"] = "id" },
                subAgentId: null,
                ct);
            Assert.True(decision.IsAllowed);
            Assert.Equal(1, prompter.SingleKeyCalls);
            ch.CompleteToolCall(new ToolCallUpdate { Name = "ssh_exec", CallId = "c1" });
        }
    }

    [Fact]
    public async Task ContainerOverlap_RefusesFixedRootsWithoutStartupSsh_ReplPortExpansion_AndIntermediateSymlinks()
    {
        var ct = TestContext.Current.CancellationToken;
        var workDir = CreateWorkDir();
        var homeInWork = Path.Combine(workDir, "nested-home");
        Directory.CreateDirectory(homeInWork);

        // 1. Fixed root overlap at startup WITHOUT --ssh refuses BEFORE container runner is ever called!
        var runnerCalled = 0;
        var fakeRunner = new CountingContainerRunner(() => Interlocked.Increment(ref runnerCalled));
        var noSshOptions = CliOptions.Parse([
            "--home", homeInWork,
            "--workdir", workDir,
            "--bash",
            "--sandbox", "docker",
            "--no-session-history",
            "chat",
        ])!;
        await using (var factory = new AgentFactory(
            noSshOptions,
            new ConsoleUi { RenderConsole = new TestConsole() },
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new CapturingChatClient(),
            containerProcessRunner: fakeRunner)
        {
            TrustedSshHomePath = homeInWork,
        })
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync(null, ct));
            Assert.Contains("overlaps", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, runnerCalled);
        }

        // 2. REPL /ssh connect with -p 2222 expands %p in ~/.ssh/config IdentityFile into workDir and refuses BEFORE transport!
        var safeHome = Path.Combine(_tempDir, "safe-home");
        Directory.CreateDirectory(safeHome);
        var sshDir = Path.Combine(_tempDir, "ssh-cfg-dir");
        Directory.CreateDirectory(sshDir);
        var configFile = Path.Combine(sshDir, "config");
        var keyTarget = Path.Combine(workDir, "key_2222");
        await File.WriteAllTextAsync(configFile, $"Host prod\n  HostName 10.0.0.1\n  IdentityFile {Path.Combine(workDir, "key_%p")}\n", ct);

        var transportCalls = 0;
        var countingTransport = new CountingTransport(() => Interlocked.Increment(ref transportCalls));
        var parser = new SshConfigParser(configPath: configFile, sshDirectory: sshDir, userHome: _tempDir);
        var mgr = new SshConnectionManager(
            countingTransport,
            parser,
            new AppOwnedKnownHostsStore(safeHome, canSave: false),
            new NullAgentClient(),
            new ScriptedAuthPrompter(true));
        await using var _ = mgr;

        var replOptions = CliOptions.Parse(["--home", safeHome, "--workdir", workDir, "--no-session-history", "chat"])!;
        await using var replFactory = new AgentFactory(
            replOptions,
            new ConsoleUi { RenderConsole = new TestConsole() },
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new CapturingChatClient(),
            sshConfigParser: parser)
        {
            TrustedSshHomePath = safeHome,
            PreDotenvUserProfile = _tempDir,
        };

        var console = new TestConsole { Profile = { Width = 300 } };
        var ui = new ConsoleUi { RenderConsole = console };
        var cmdHandler = new SshCommandHandler(
            mgr,
            parser,
            ui,
            syncProfile: _ => Task.CompletedTask,
            canPromptInteractive: () => true,
            isContainerSandboxActive: () => true,
            validateResolvedConfigForContainer: replFactory.ValidateResolvedConfigForContainer);

        await cmdHandler.HandleAsync("/ssh connect prod -p 2222", ct);
        Assert.Equal(0, transportCalls);
        Assert.Contains("overlaps", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(keyTarget, console.Output, StringComparison.OrdinalIgnoreCase);

        // 3. Intermediate directory symlink pointing into workDir is caught on Unix!
        if (!OperatingSystem.IsWindows())
        {
            var outer = Path.Combine(_tempDir, "outer-link-parent");
            Directory.CreateDirectory(outer);
            var linkPath = Path.Combine(outer, "link-to-work");
            Directory.CreateSymbolicLink(linkPath, workDir);
            var nestedKeyViaLink = Path.Combine(linkPath, "sub", "id_ed25519");
            var err = replFactory.CheckContainerSshOverlap("ops@prod", portOverride: 22, explicitIdentityFiles: [nestedKeyViaLink]);
            Assert.NotNull(err);
            Assert.Contains("overlaps", err, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task SshCommandHandler_SplitQuotedUriPassword_DraftMasking_AndWindowsTrailingBackslash()
    {
        var ct = TestContext.Current.CancellationToken;
        var console = new TestConsole();
        var ui = new ConsoleUi { RenderConsole = console };
        await using var mgr = CreateManager(sftp: true, out _);

        var handler = new SshCommandHandler(
            mgr,
            new SshConfigParser(Path.Combine(_tempDir, "missing_ssh_config")),
            ui,
            syncProfile: _ => Task.CompletedTask,
            canPromptInteractive: () => true);

        // Split-quoted URI password MUST be rejected without echoing secret or returning true for history!
        var ok = await handler.HandleAsync("/ssh connect ssh://alice\":SplitSecret99\"@prod", ct);
        Assert.False(ok);
        Assert.DoesNotContain("SplitSecret99", console.Output, StringComparison.Ordinal);

        // Draft masking preserves exact string length 1:1 while hiding password!
        var raw = "/ssh connect ssh://alice:Secret123@prod";
        var masked = SshCommandHandler.MaskSshDraftForDisplay(raw);
        Assert.Equal(raw.Length, masked.Length);
        Assert.DoesNotContain("Secret123", masked, StringComparison.Ordinal);
        Assert.Contains("ssh://alice:*********@prod", masked, StringComparison.Ordinal);

        // Windows CommandLineToArgvW double-quote backslash rules: trailing \\, UNC \\server\share, escaped \"
        var tokens = SshCommandHandler.Tokenize("""/ssh connect prod -i "C:\Users\alice\\" -i "\\server\share\id_ed25519" --workdir "a\"b" """);
        Assert.Equal(["/ssh", "connect", "prod", "-i", @"C:\Users\alice\", "-i", @"\\server\share\id_ed25519", "--workdir", "a\"b"], tokens);
    }

    [Fact]
    public async Task PreparedAgentRebind_AcrossModelSwitchWithDistinctDisposableClient_UsesNewClientAndPreservesReasoningDefault()
    {
        var ct = TestContext.Current.CancellationToken;
        var workDir = CreateWorkDir();
        var homeDir = Path.Combine(_tempDir, "rebind-model-home");
        Directory.CreateDirectory(homeDir);

        var options = CliOptions.Parse([
            "--home", homeDir,
            "--workdir", workDir,
            "--reasoning", "high",
            "--ssh", "ops@prod",
            "--ssh-mode", "confirm",
            "chat",
        ])!;

        var ui = new ConsoleUi { RenderConsole = new TestConsole(), StatusInteractiveOverride = true };
        var fakeTransport = new FakeTransport(sftp: true, posixRename: true);
        var client1 = new CapturingChatClient();
        var client2 = new CapturingChatClient();
        var clientCalls = 0;

        using var sessions = new SessionManager(new SharpCoderHome(homeDir, SharpCoderHomeSource.CommandLine), options, "test");
        var active = await sessions.LoadOrCreateAsync(ct);

        await using var factory = new AgentFactory(
            options,
            ui,
            new EnvironmentDigest((_, _, _, _) => null),
            _ => Interlocked.Increment(ref clientCalls) == 1 ? client1 : client2,
            sshTransport: fakeTransport,
            sshConfigParser: new SshConfigParser(Path.Combine(_tempDir, "missing_ssh_config")),
            knownHostsStore: new AppOwnedKnownHostsStore(homeDir, canSave: false),
            sshAgentClient: new NullAgentClient(),
            sshPrompter: new ScriptedAuthPrompter(true))
        {
            ArtifactTools = new SessionArtifactTools(sessions, options),
            SubAgentOriginSessionProvider = () => sessions.Active,
        };

        await factory.CreateAsync(active.Session, ct);

        // Explicitly reset reasoning to provider default (/reasoning default -> null)!
        factory.SetReasoning(null);

        // Prepare session rebind BEFORE a /model switch replaces & disposes client1!
        await using var prepared = factory.PrepareRebindForSession(active);
        Assert.True(await factory.SwitchModelAsync("copilot/new-model", ct));
        Assert.True(client1.Disposed);

        // Commit & finish housekeeping -> MUST NOT restore disposed client1, and MUST preserve null reasoning!
        var nextSession = await sessions.NewAsync("next", ct, onCommitted: s => prepared.Commit(s));
        await prepared.FinishHousekeepingAsync();

        await factory.Agent.ExecuteAsync(nextSession.Session, "ping", ct);
        Assert.Equal(1, client2.CallCount);
        Assert.Null(client2.LastOptions?.Reasoning);

        // Also preserve null reasoning across SyncSshProfileAsync!
        await factory.SshManager.SetRemoteOnlyProfileAsync(true, ct);
        await factory.SyncSshProfileAsync(ct);
        await factory.Agent.ExecuteAsync(nextSession.Session, "ping2", ct);
        Assert.Equal(2, client2.CallCount);
        Assert.Null(client2.LastOptions?.Reasoning);
    }

    [Fact]
    public async Task StartupSsh_NonInteractiveExecOnlyAndInternalTimeout_FailWithInvalidOperation_NotCancel()
    {
        var ct = TestContext.Current.CancellationToken;
        var workDir = CreateWorkDir();

        // 1. Non-interactive confirm mode with SFTP unavailable -> ssh_exec cannot run -> 0 usable tools -> InvalidOperationException!
        var opts1 = CliOptions.Parse(["--workdir", workDir, "--no-session-history", "--ssh", "ops@prod", "--ssh-mode", "confirm", "chat"])!;
        await using (var f1 = new AgentFactory(
            opts1,
            new ConsoleUi { RenderConsole = new TestConsole(), StatusInteractiveOverride = false },
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new CapturingChatClient(),
            sshTransport: new FakeTransport(sftp: false, posixRename: false),
            sshConfigParser: new SshConfigParser(Path.Combine(_tempDir, "missing_ssh_config")),
            knownHostsStore: new AppOwnedKnownHostsStore(_tempDir, canSave: false),
            sshAgentClient: new NullAgentClient(),
            sshPrompter: new ScriptedAuthPrompter(canPrompt: false))
        {
            CanPromptSshInteractive = () => false,
        })
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => f1.CreateAsync(null, ct));
            Assert.Contains("no usable SSH tools", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Internal transport timeout (WasCancelled=false) throws InvalidOperationException, NOT OperationCanceledException!
        var opts2 = CliOptions.Parse(["--workdir", workDir, "--no-session-history", "--ssh", "ops@prod", "chat"])!;
        await using (var f2 = new AgentFactory(
            opts2,
            new ConsoleUi { RenderConsole = new TestConsole() },
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new CapturingChatClient(),
            sshTransport: new FailingTransport("SSH authentication timed out after 90 seconds.", wasCancelled: false),
            sshConfigParser: new SshConfigParser(Path.Combine(_tempDir, "missing_ssh_config")),
            knownHostsStore: new AppOwnedKnownHostsStore(_tempDir, canSave: false),
            sshAgentClient: new NullAgentClient(),
            sshPrompter: new ScriptedAuthPrompter(true)))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => f2.CreateAsync(null, ct));
            Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task DropOriginCapturedAtomically_ReconcilesIntoOriginAndNotSwitchedSession_AndUiReportsRemoteOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        var homeDir = Path.Combine(_tempDir, "drop-home");
        var workDir = CreateWorkDir();
        var options = CliOptions.Parse([
            "--home", homeDir,
            "--workdir", workDir,
            "--bash",
            "--sub-agents",
            "--ssh", "ops@prod",
            "--ssh-sandbox",
            "chat",
        ])!;

        var console = new TestConsole();
        var ui = new ConsoleUi { RenderConsole = console, StatusInteractiveOverride = true };
        var fakeTransport = new FakeTransport(sftp: true, posixRename: true);
        using var sessions = new SessionManager(new SharpCoderHome(homeDir, SharpCoderHomeSource.CommandLine), options, "test");
        var s1 = await sessions.LoadOrCreateAsync(ct);

        await using var factory = new AgentFactory(
            options,
            ui,
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new CapturingChatClient(),
            sshTransport: fakeTransport,
            sshConfigParser: new SshConfigParser(Path.Combine(_tempDir, "missing_ssh_config")),
            knownHostsStore: new AppOwnedKnownHostsStore(homeDir, canSave: false),
            sshAgentClient: new NullAgentClient(),
            sshPrompter: new ScriptedAuthPrompter(true))
        {
            SubAgentOriginSessionProvider = () => sessions.Active,
        };
        factory.SshManager.CaptureDropOrigin = () => sessions.Active;
        await factory.CreateAsync(s1.Session, ct);

        // Verify ShowConfiguration & ConfigManager reflect remote-only suppression
        factory.ShowConfiguration(s1.Info);
        Assert.Contains("remote-only", console.Output, StringComparison.OrdinalIgnoreCase);
        var cfgConsole = new TestConsole();
        var cfgMgr = new ConfigManager(options, new ConsoleUi { RenderConsole = cfgConsole }, null, [], isRemoteOnlySsh: () => factory.IsRemoteOnlySshProfile);
        cfgMgr.Show();
        Assert.Contains("disabled (remote-only SSH)", cfgConsole.Output, StringComparison.Ordinal);

        // Drop happens while s1 is active -> origin s1 captured on notice immediately!
        fakeTransport.LastSession!.SimulateDrop("tcp reset");
        var reconciled = new HashSet<long>();
        var cache = new StatusBarSnapshotCache();
        await Program.ReconcileSshDropsAsync(factory, sessions, ui, cache, reconciled);

        var s1Events = await File.ReadAllTextAsync(s1.EventsPath!, ct);
        Assert.Contains("ssh_lost", s1Events, StringComparison.Ordinal);
        Assert.Equal(SshConnectionState.LostLocked, factory.SshManager.Snapshot.State);
    }

    private sealed class DummyLocalPrompter : IToolConfirmationPrompter
    {
        public Task<ToolConfirmationAnswer> AskAsync(ToolAuthorizationContext context, CancellationToken ct) =>
            Task.FromResult(ToolConfirmationAnswer.No);
    }

    private sealed class CountingContainerRunner(Action onRun) : IContainerProcessRunner
    {
        public Task<ContainerProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, int timeoutMs, CancellationToken ct)
        {
            onRun();
            return Task.FromResult(new ContainerProcessResult(1, "", "should not run", false));
        }

        public void TryRunSync(string executable, IReadOnlyList<string> arguments, int timeoutMs) =>
            onRun();
    }

    private sealed class CountingTransport(Action onConnect) : ISshTransport
    {
        public Task<SshConnectOutcome> ConnectAsync(SshConnectRequest request, long generationId, CancellationToken ct)
        {
            onConnect();
            return Task.FromResult<SshConnectOutcome>(new SshConnectOutcome.Failed("should not connect"));
        }
    }

    private sealed class FailingTransport(string error, bool wasCancelled) : ISshTransport
    {
        public Task<SshConnectOutcome> ConnectAsync(SshConnectRequest request, long generationId, CancellationToken ct) =>
            Task.FromResult<SshConnectOutcome>(new SshConnectOutcome.Failed(error, WasCancelled: wasCancelled));
    }

    // --------------------------------------------------------- Helpers

    private string CreateWorkDir()
    {
        var dir = Path.Combine(_tempDir, $"work-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private SshConnectionManager CreateManager(bool sftp, out FakeTransport transport)
    {
        transport = new FakeTransport(sftp, posixRename: true);
        return new SshConnectionManager(
            transport,
            new SshConfigParser(Path.Combine(_tempDir, "missing_ssh_config")),
            new AppOwnedKnownHostsStore(_tempDir, canSave: false),
            new NullAgentClient(),
            new ScriptedAuthPrompter(true));
    }

    private sealed class CapturingChatClient : IChatClient
    {
        public string LastSystemPrompt { get; private set; } = string.Empty;
        public List<string> LastToolNames { get; private set; } = [];
        public ChatOptions? LastOptions { get; private set; }
        public int CallCount { get; private set; }
        public bool Disposed { get; private set; }
        public ChatClientMetadata Metadata { get; } = new("test");
        public void Dispose() => Disposed = true;
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            CallCount++;
            LastOptions = options;
            var list = messages.ToList();
            LastSystemPrompt = list.FirstOrDefault(m => m.Role == ChatRole.System)?.Text ?? string.Empty;
            LastToolNames = options?.Tools?.Select(t => t.Name).ToList() ?? [];
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var m in resp.Messages)
                yield return new ChatResponseUpdate(m.Role, m.Contents);
        }
    }

    private sealed class FakeTransport(bool sftp, bool posixRename) : ISshTransport
    {
        public FakeSession? LastSession { get; private set; }
        public Task<SshConnectOutcome> ConnectAsync(SshConnectRequest request, long generationId, CancellationToken ct)
        {
            LastSession = new FakeSession(generationId, request.ResolvedConfig, sftp, posixRename);
            return Task.FromResult<SshConnectOutcome>(new SshConnectOutcome.Succeeded(
                LastSession, SshAuthMethodKind.SshAgent, sftp, null, []));
        }
    }

    private sealed class FakeSession(long genId, SshResolvedConfig cfg, bool sftp, bool posixRename) : ISshSession
    {
        public long GenerationId => genId;
        public SshPinnedHostKey PinnedHostKey { get; } = SshPinnedHostKey.Create(cfg.HostName, cfg.Port, "ssh-ed25519", [1, 2, 3, 4]);
        public SshResolvedConfig Config => cfg;
        public SshAuthMethodKind AuthMethod => SshAuthMethodKind.SshAgent;
        public bool IsConnected { get; private set; } = true;
        public bool SftpAvailable => IsConnected && sftp;
        public bool SftpSupportsPosixRename => posixRename;
        public event Action<long, string>? TransportLost;

        public void SimulateDrop(string reason)
        {
            IsConnected = false;
            TransportLost?.Invoke(genId, reason);
        }

        public Task<SshExecResult> ExecuteAsync(string command, TimeSpan timeout, int maxCharsPerStream, int maxRawBytesPerStream, CancellationToken ct) =>
            Task.FromResult(new SshExecResult(SshCommandOutcome.Exited, 0, "", "", 0, 0, false, false, false));
        public Task<byte[]> SftpReadBytesAsync(string remotePath, int maxBytes, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(Array.Empty<byte>());
        public Task<SshDirectoryEntry> SftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(new SshDirectoryEntry(remotePath, false, false, 0, "rw-r--r--", DateTime.UtcNow, 644));
        public Task<SshDirectoryEntry?> TrySftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult<SshDirectoryEntry?>(null);
        public Task<SshDirectoryEntry> SftpStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(new SshDirectoryEntry(remotePath, true, false, 0, "rwxr-xr-x", DateTime.UtcNow, 755));
        public Task<(IReadOnlyList<SshDirectoryEntry> Entries, bool Truncated)> SftpListDirectoryAsync(string remotePath, int maxRawEntries, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult<(IReadOnlyList<SshDirectoryEntry>, bool)>(([], false));
        public Task SftpCreateNewAndRenameAsync(string tempPath, string finalPath, byte[] bytes, TimeSpan timeout, CancellationToken ct) =>
            Task.CompletedTask;
        public Task SftpOverwriteViaPosixRenameAsync(string tempPath, string finalPath, byte[] bytes, short? preserveUnixMode, TimeSpan timeout, CancellationToken ct) =>
            Task.CompletedTask;
        public Task<SshStreamTransferResult> SftpUploadFileToTempAsync(string localSourcePath, string remoteTempPath, long maxBytes, Func<long, bool>? reserveBytesBeforeChunk, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(new SshStreamTransferResult(SshStreamTransferOutcome.Succeeded, 0));
        public Task<SshStreamTransferResult> SftpUploadFileToTempAndRenameAsync(string localSourcePath, string remoteTempPath, string remoteFinalPath, long maxBytes, bool overwriteExisting, short? preserveUnixMode, Func<long, bool>? reserveBytesBeforeChunk, Func<SshDirectoryEntry?, CancellationToken, Task<string?>>? beforeRenameCheck, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(new SshStreamTransferResult(SshStreamTransferOutcome.Succeeded, 0));
        public Task<SshStreamTransferResult> SftpDownloadToPrivateTempFileAsync(string remotePath, string localTempPath, long maxBytes, Func<long, bool>? reserveBytesBeforeChunk, TimeSpan timeout, CancellationToken ct, Action<long>? refundUnusedBytes = null) =>
            Task.FromResult(new SshStreamTransferResult(SshStreamTransferOutcome.Succeeded, 0));
        public Task SftpDeleteFileBestEffortAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            Task.CompletedTask;
        public void RevokeAndAbort() => IsConnected = false;
        public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
    }

    private sealed class NullAgentClient : ISshAgentClient
    {
        public Task<SshAgentQueryResult> QueryIdentitiesAsync(CancellationToken ct = default) =>
            Task.FromResult(new SshAgentQueryResult([], AgentReachable: false, HasUnsupportedHardwareKeys: false));
        public IPrivateKeySource? BuildKeySource(IReadOnlyList<SshAgentIdentity> identities, bool identitiesOnly, IReadOnlyList<string> configuredIdentityFiles, CancellationToken operationToken = default) => null;
    }

    private sealed class ScriptedAuthPrompter(bool canPrompt, params char[] keys) : ISshAuthPrompter
    {
        private readonly Queue<char> _keys = new(keys);
        public int SingleKeyCalls { get; private set; }
        public bool CanPrompt => canPrompt;
        public Task<SshHostKeyDecision> ConfirmUnknownHostKeyAsync(SshHostKeyInfo info, bool canSavePin, SshStrictHostKeyChecking strictPolicy, CancellationToken ct) =>
            Task.FromResult(SshHostKeyDecision.TrustOnce);
        public Task ShowHostKeyConflictAsync(SshHostKeyInfo info, bool isRevoked, CancellationToken ct) => Task.CompletedTask;
        public Task<char[]?> PromptSecretAsync(string promptLabel, CancellationToken ct) => Task.FromResult<char[]?>(null);
        public Task<char[][]?> PromptKeyboardInteractiveAsync(SshKeyboardInteractivePrompt prompt, CancellationToken ct) => Task.FromResult<char[][]?>(null);
        public Task<char?> PromptSingleKeyAsync(IReadOnlySet<char> allowedLowerChars, char defaultLowerChar, CancellationToken ct)
        {
            SingleKeyCalls++;
            return Task.FromResult<char?>(_keys.Count > 0 ? _keys.Dequeue() : defaultLowerChar);
        }
    }

    private sealed class DummyQuestionPrompter(Func<bool> available) : IUserQuestionPrompter
    {
        public bool IsAvailable => available();
        public Task<UserQuestionResult> AskAsync(UserQuestionRequest request, CancellationToken ct) =>
            Task.FromResult(UserQuestionResult.Cancelled(request.Kind));
    }
}
