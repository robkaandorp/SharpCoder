using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using SharpCoder.SubAgents;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Ssh;

/// <summary>
/// Phase 5 factory/agent wire integration tests exercising real <c>SSH.NET 2026.0.1</c>
/// (<see cref="SshNetTransport"/>) over <see cref="LoopbackSshServer"/> through
/// <see cref="AgentFactory"/>, <see cref="CodingAgent"/>, <see cref="SshTurnStream"/>,
/// <see cref="ConsoleUi"/>, <see cref="SessionManager"/>, and <see cref="SessionHistoryReplay"/>.
/// Covers TOFU pin verification, all five v1 tools, YAML <c>confirm-tools: never</c> via
/// <see cref="ConfigFile.ToCliArgs"/> vs explicit CLI <c>-y</c>, redirected <c>Auto</c>,
/// interactive <c>confirm</c>, global <c>--read-only</c>, sub-agent exclusion in an active slot,
/// blanket-grant clearing when reopening the original session on the same generation, and
/// deterministic <c>DropObserved</c> → <c>LostLocked</c> lockout.
/// </summary>
public sealed class SshPhase5E2EMatrixTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _homeDir;
    private readonly string _sshDir;
    private readonly string _workDir;

    public SshPhase5E2EMatrixTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sc-ssh-p5-{Guid.NewGuid():N}");
        _homeDir = Path.Combine(_tempDir, "home");
        _sshDir = Path.Combine(_tempDir, "dotssh");
        _workDir = Path.Combine(_tempDir, "work");
        Directory.CreateDirectory(_tempDir);
        SessionPermissions.CreateDirectory(_homeDir, _homeDir);
        Directory.CreateDirectory(_sshDir);
        Directory.CreateDirectory(_workDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task LiveWireIntegration_TofuPinAndAllFiveTools_VerifyPayloadsServerSideEffectsAndReplay()
    {
        var ct = TestContext.Current.CancellationToken;
        var execCount = 0;
        await using var server = new LoopbackSshServer
        {
            ExpectedPassword = "pw",
            OnExec = cmd =>
            {
                Interlocked.Increment(ref execCount);
                return (0, $"ran:{cmd}\n", "", true, false);
            },
        };
        server.SftpFiles["/srv/app.txt"] = Encoding.UTF8.GetBytes("hello\nworld\n");

        var options = CliOptions.Parse([
            "--home", _homeDir,
            "--workdir", _workDir,
            "--ssh", $"rob@127.0.0.1:{server.Port}",
            "--ssh-mode", "full",
            "--ssh-no-agent",
            "--ssh-sandbox",
            "run", "inspect remote",
        ])!;

        var console = new TestConsole { Profile = { Width = 140 } };
        var ui = new ConsoleUi
        {
            RenderConsole = console,
            MarkdownMode = MarkdownMode.Live,
            StatusInteractiveOverride = true,
            StatusErrorWriter = new StringWriter(),
        };

        var sshConfigFile = Path.Combine(_sshDir, "config");
        await File.WriteAllTextAsync(sshConfigFile, "GlobalKnownHostsFile none\nUserKnownHostsFile none\n", ct);

        var chatClient = new ScriptedToolChatClient(
            [
                new FunctionCallContent("c-list", "ssh_list_dir", new Dictionary<string, object?> { ["path"] = "/srv" }),
                new FunctionCallContent("c-write", "ssh_write_file", new Dictionary<string, object?> { ["path"] = "/srv/created.txt", ["content"] = "alpha\nbeta\n" }),
                new FunctionCallContent("c-edit", "ssh_edit_file", new Dictionary<string, object?> { ["path"] = "/srv/created.txt", ["oldString"] = "alpha", ["newString"] = "ALPHA" }),
                new FunctionCallContent("c-read", "ssh_read_file", new Dictionary<string, object?> { ["path"] = "/srv/created.txt" }),
                new FunctionCallContent("c-exec", "ssh_exec", new Dictionary<string, object?> { ["command"] = "uname -s" }),
            ]);

        using var sessions = new SessionManager(new SharpCoderHome(_homeDir, SharpCoderHomeSource.CommandLine), options, "0.28.0");
        var active = await sessions.LoadOrCreateAsync(ct);

        // 'a' grants blanket SSH approval for (gen1, sessionId) after TOFU [y]es!
        var prompter = new ScriptedE2EPrompter(canPrompt: true, SshHostKeyDecision.TrustAndSave, "pw", 'a');
        await using var factory = new AgentFactory(
            options,
            ui,
            new EnvironmentDigest((_, _, _, _) => null),
            _ => chatClient,
            sshConfigParser: new SshConfigParser(sshConfigFile, _sshDir, _tempDir),
            knownHostsStore: new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []),
            sshPrompter: prompter)
        {
            TrustedSshHomePath = _homeDir,
            PreDotenvUserProfile = _tempDir,
            CanPromptSshInteractive = () => true,
            SubAgentOriginSessionProvider = () => sessions.Active,
        };

        var (agent, session) = await factory.CreateAsync(active.Session, ct);
        var channel = new SshTurnChannel(sessionId: session.SessionId);
        var stream = SshTurnStream.Wrap(
            agent.ExecuteStreamingAsync(session, options.Task!, ct),
            channel,
            ct);

        var result = await ui.RenderStreamAsync(stream, ct);
        Assert.NotNull(result);
        Assert.Equal("Success", result!.Status);
        await sessions.SaveLatestAsync(session, ct, recordLiveModel: true);

        // Verify exact saved TOFU pin through a fresh AppOwnedKnownHostsStore!
        var verifyStore = new AppOwnedKnownHostsStore(_homeDir, canSave: false, systemKnownHostsPaths: []);
        var resolvedCfg = new SshConfigParser(sshConfigFile, _sshDir, _tempDir).Resolve(SshTargetParser.Parse($"rob@127.0.0.1:{server.Port}"));
        var pinCheck = verifyStore.Check(resolvedCfg, server.HostKeyType, server.HostKeyBlob);
        Assert.Equal(KnownHostsOutcome.Trusted, pinCheck.Outcome);

        // Verify per-CallId tool outcomes & payloads, server exec count, and SFTP file contents!
        Assert.Equal(1, prompter.TofuPrompts);
        Assert.Equal(1, prompter.ApprovalPrompts);
        Assert.Equal(1, execCount);
        Assert.True(server.ReadDirRequestsObserved >= 1);
        Assert.Contains("outcome=ok", chatClient.ResultsByCallId["c-list"], StringComparison.Ordinal);
        Assert.Contains("item_1_0.txt", chatClient.ResultsByCallId["c-list"], StringComparison.Ordinal);
        Assert.Contains("outcome=created", chatClient.ResultsByCallId["c-write"], StringComparison.Ordinal);
        Assert.Contains("outcome=edited", chatClient.ResultsByCallId["c-edit"], StringComparison.Ordinal);
        Assert.Contains("outcome=ok", chatClient.ResultsByCallId["c-read"], StringComparison.Ordinal);
        Assert.Contains("1: ALPHA", chatClient.ResultsByCallId["c-read"], StringComparison.Ordinal);
        Assert.Contains("outcome=exited code=0", chatClient.ResultsByCallId["c-exec"], StringComparison.Ordinal);
        Assert.Contains("ran:uname -s", chatClient.ResultsByCallId["c-exec"], StringComparison.Ordinal);
        Assert.Equal("ALPHA\nbeta\n", Encoding.UTF8.GetString(server.SftpFiles["/srv/created.txt"]));

        // Reload latest.json and verify CallId-correlated replay outcomes for all 5 tools!
        var reloaded = await AgentSession.LoadAsync(active.LatestPath!, ct);
        var turns = SessionHistoryReplay.ExtractTurns(reloaded.MessageHistory);
        Assert.Single(turns);
        var toolSteps = turns[0].Steps.OfType<SessionHistoryReplay.ReplayToolStep>().ToList();
        Assert.Equal(5, toolSteps.Count);
        Assert.All(toolSteps, s => Assert.True(s.HasUniqueCallIdMatch));
        Assert.Equal("✓", SessionHistoryReplay.FormatToolCall(toolSteps[0], 120).Glyph);
        Assert.Equal("created", SessionHistoryReplay.FormatToolCall(toolSteps[1], 120).RightPlain);
        Assert.Equal("edited", SessionHistoryReplay.FormatToolCall(toolSteps[2], 120).RightPlain);
        Assert.Equal("✓", SessionHistoryReplay.FormatToolCall(toolSteps[3], 120).Glyph);
        Assert.Equal("exit 0", SessionHistoryReplay.FormatToolCall(toolSteps[4], 120).RightPlain);
    }

    [Fact]
    public async Task Matrix_RawRedirected_YamlNever_RedirectedAuto_ExplicitCliYes_ConfirmTty_And_GlobalReadOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        var serverExecCount = 0;
        await using var server = new LoopbackSshServer
        {
            AcceptAnyPublicKey = true,
            OnExec = cmd =>
            {
                Interlocked.Increment(ref serverExecCount);
                return (0, $"ok:{cmd}", "", true, false);
            },
        };
        server.SftpFiles["/srv/note.txt"] = "hello\n"u8.ToArray();
        var sshConfigFile = Path.Combine(_sshDir, "config");
        await File.WriteAllTextAsync(sshConfigFile, "GlobalKnownHostsFile none\nUserKnownHostsFile none\n", ct);

        // Pre-seed TOFU pin into <home>/ssh_known_hosts so non-interactive connections succeed cleanly!
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var pinCfg = new SshConfigParser(sshConfigFile, _sshDir, _tempDir).Resolve(SshTargetParser.Parse($"rob@127.0.0.1:{server.Port}"));
        await store.TrustAndSaveAsync(pinCfg, server.HostKeyType, server.HostKeyBlob, ct);

        var agentClient = new FakeAgentClient(server.HostKeyBlob);

        // 1. YAML confirm-tools: never generated via ConfigFile.ToCliArgs() + --markdown raw + --ssh-mode full:
        //    ssh_read_file succeeds, ssh_exec MUST FAIL CLOSED (serverExecCount remains 0), raw stdout has ONLY model text!
        var yamlArgs = new ConfigFile { ConfirmTools = "never" }.ToCliArgs();
        var cliArgs1 = new[]
        {
            "--home", _homeDir, "--workdir", _workDir, "--markdown", "raw",
            "--ssh", $"rob@127.0.0.1:{server.Port}", "--ssh-mode", "full", "--no-session-history", "run", "t"
        };
        var yamlNeverOpts = CliOptions.Parse(
            yamlArgs.Concat(cliArgs1).ToArray(),
            ollamaApiKey: null, envFile: null, config: null, home: null, noSessionHistoryFromEnvironment: null,
            explicitCliArgStartIndex: yamlArgs.Count)!;
        Assert.Equal(ToolConfirmationMode.Never, yamlNeverOpts.ConfirmTools);
        Assert.False(yamlNeverOpts.ConfirmToolsFromExplicitCli);

        var rawConsole1 = new TestConsole();
        var rawUi1 = new ConsoleUi
        {
            RenderConsole = rawConsole1,
            MarkdownMode = MarkdownMode.Raw,
            StatusInteractiveOverride = false,
            StatusErrorWriter = new StringWriter(),
        };
        var client1 = new ScriptedToolChatClient([
            new FunctionCallContent("r1", "ssh_read_file", new Dictionary<string, object?> { ["path"] = "/srv/note.txt" }),
            new FunctionCallContent("e1", "ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }),
        ]);

        await using (var f1 = new AgentFactory(
            yamlNeverOpts, rawUi1, new EnvironmentDigest((_, _, _, _) => null), _ => client1,
            sshConfigParser: new SshConfigParser(sshConfigFile, _sshDir, _tempDir),
            knownHostsStore: new AppOwnedKnownHostsStore(_homeDir, canSave: false, systemKnownHostsPaths: []),
            sshAgentClient: agentClient,
            sshPrompter: new ScriptedE2EPrompter(canPrompt: false, SshHostKeyDecision.Deny, null))
        {
            TrustedSshHomePath = _homeDir,
            PreDotenvUserProfile = _tempDir,
            CanPromptSshInteractive = () => false,
        })
        {
            var (agent1, sess1) = await f1.CreateAsync(null, ct);
            var ch1 = new SshTurnChannel(sessionId: sess1.SessionId);
            var res1 = await rawUi1.RenderStreamAsync(SshTurnStream.Wrap(agent1.ExecuteStreamingAsync(sess1, "go", ct), ch1, ct), ct);
            Assert.Equal("Success", res1!.Status);
            // Raw stdout contains ONLY the assistant text ("done\n"), zero tool labels or payloads!
            Assert.Equal("done", rawConsole1.Output.Trim());
            Assert.Contains("hello", client1.ResultsByCallId["r1"], StringComparison.Ordinal);
            Assert.Contains("requires explicit CLI '-y'", client1.ResultsByCallId["e1"], StringComparison.Ordinal);
            Assert.Equal(0, serverExecCount);
        }

        // 2. Redirected Auto (--confirm-tools auto) + --ssh-mode full -> MUST ALSO FAIL CLOSED (serverExecCount stays 0)!
        var autoOpts = CliOptions.Parse([
            "--home", _homeDir, "--workdir", _workDir, "--markdown", "raw", "--confirm-tools", "auto",
            "--ssh", $"rob@127.0.0.1:{server.Port}", "--ssh-mode", "full", "--no-session-history", "run", "t"
        ])!;
        Assert.False(autoOpts.ConfirmToolsFromExplicitCli);
        var clientAuto = new ScriptedToolChatClient([
            new FunctionCallContent("e-auto", "ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }),
        ]);
        await using (var fAuto = new AgentFactory(
            autoOpts, rawUi1, new EnvironmentDigest((_, _, _, _) => null), _ => clientAuto,
            sshConfigParser: new SshConfigParser(sshConfigFile, _sshDir, _tempDir),
            knownHostsStore: new AppOwnedKnownHostsStore(_homeDir, canSave: false, systemKnownHostsPaths: []),
            sshAgentClient: agentClient,
            sshPrompter: new ScriptedE2EPrompter(canPrompt: false, SshHostKeyDecision.Deny, null))
        {
            TrustedSshHomePath = _homeDir,
            PreDotenvUserProfile = _tempDir,
            CanPromptSshInteractive = () => false,
        })
        {
            var (agentAuto, sessAuto) = await fAuto.CreateAsync(null, ct);
            var chAuto = new SshTurnChannel(sessionId: sessAuto.SessionId);
            await rawUi1.RenderStreamAsync(SshTurnStream.Wrap(agentAuto.ExecuteStreamingAsync(sessAuto, "go", ct), chAuto, ct), ct);
            Assert.Contains("requires explicit CLI '-y'", clientAuto.ResultsByCallId["e-auto"], StringComparison.Ordinal);
            Assert.Equal(0, serverExecCount);
        }

        // 3. Explicit CLI -y + --ssh-mode full non-interactive -> ssh_exec executes once!
        var explicitYesOpts = CliOptions.Parse(
            ["--home", _homeDir, "--workdir", _workDir, "--markdown", "raw", "-y",
             "--ssh", $"rob@127.0.0.1:{server.Port}", "--ssh-mode", "full", "--no-session-history", "run", "t"],
            ollamaApiKey: null, envFile: null, config: null, home: null, noSessionHistoryFromEnvironment: null,
            explicitCliArgStartIndex: 0)!;
        Assert.True(explicitYesOpts.ConfirmToolsFromExplicitCli);

        var client2 = new ScriptedToolChatClient([
            new FunctionCallContent("e2", "ssh_exec", new Dictionary<string, object?> { ["command"] = "whoami" }),
        ]);
        await using (var f2 = new AgentFactory(
            explicitYesOpts, rawUi1, new EnvironmentDigest((_, _, _, _) => null), _ => client2,
            sshConfigParser: new SshConfigParser(sshConfigFile, _sshDir, _tempDir),
            knownHostsStore: new AppOwnedKnownHostsStore(_homeDir, canSave: false, systemKnownHostsPaths: []),
            sshAgentClient: agentClient,
            sshPrompter: new ScriptedE2EPrompter(canPrompt: false, SshHostKeyDecision.Deny, null))
        {
            TrustedSshHomePath = _homeDir,
            PreDotenvUserProfile = _tempDir,
            CanPromptSshInteractive = () => false,
        })
        {
            var (agent2, sess2) = await f2.CreateAsync(null, ct);
            var ch2 = new SshTurnChannel(sessionId: sess2.SessionId);
            await rawUi1.RenderStreamAsync(SshTurnStream.Wrap(agent2.ExecuteStreamingAsync(sess2, "go", ct), ch2, ct), ct);
            Assert.Contains("ok:whoami", client2.ResultsByCallId["e2"], StringComparison.Ordinal);
            Assert.Equal(1, serverExecCount);
        }

        // 4. Interactive default confirm mode with -y STILL prompts per call (n denies -> execCount stays 1; y allows -> execCount becomes 2)!
        var confirmOpts = CliOptions.Parse([
            "--home", _homeDir, "--workdir", _workDir, "-y",
            "--ssh", $"rob@127.0.0.1:{server.Port}", "--no-session-history", "chat"
        ])!;
        var confirmPrompter = new ScriptedE2EPrompter(canPrompt: true, SshHostKeyDecision.Deny, null, 'n', 'y');
        var clientConfirm = new ScriptedToolChatClient([
            new FunctionCallContent("ec1", "ssh_exec", new Dictionary<string, object?> { ["command"] = "denied-cmd" }),
            new FunctionCallContent("ec2", "ssh_exec", new Dictionary<string, object?> { ["command"] = "allowed-cmd" }),
        ]);
        var confirmUi = new ConsoleUi { RenderConsole = new TestConsole(), StatusInteractiveOverride = true, StatusErrorWriter = new StringWriter() };
        await using (var fConfirm = new AgentFactory(
            confirmOpts, confirmUi, new EnvironmentDigest((_, _, _, _) => null), _ => clientConfirm,
            sshConfigParser: new SshConfigParser(sshConfigFile, _sshDir, _tempDir),
            knownHostsStore: new AppOwnedKnownHostsStore(_homeDir, canSave: false, systemKnownHostsPaths: []),
            sshAgentClient: agentClient,
            sshPrompter: confirmPrompter)
        {
            TrustedSshHomePath = _homeDir,
            PreDotenvUserProfile = _tempDir,
            CanPromptSshInteractive = () => true,
        })
        {
            var (agentC, sessC) = await fConfirm.CreateAsync(null, ct);
            var chC = new SshTurnChannel(sessionId: sessC.SessionId);
            await confirmUi.RenderStreamAsync(SshTurnStream.Wrap(agentC.ExecuteStreamingAsync(sessC, "go", ct), chC, ct), ct);
            Assert.Equal(2, confirmPrompter.ApprovalPrompts);
            Assert.Contains("declined", clientConfirm.ResultsByCallId["ec1"], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ok:allowed-cmd", clientConfirm.ResultsByCallId["ec2"], StringComparison.Ordinal);
            Assert.Equal(2, serverExecCount);
        }

        // 5. Global --read-only caps SSH to ReadOnly and runs ssh_read_file cleanly through the chat stream!
        var roOpts = CliOptions.Parse([
            "--home", _homeDir, "--workdir", _workDir, "--read-only",
            "--ssh", $"rob@127.0.0.1:{server.Port}", "--no-session-history", "chat",
        ])!;
        var client3 = new ScriptedToolChatClient([
            new FunctionCallContent("ro-read", "ssh_read_file", new Dictionary<string, object?> { ["path"] = "/srv/note.txt" }),
        ]);
        var roUi = new ConsoleUi { RenderConsole = new TestConsole(), StatusInteractiveOverride = true, StatusErrorWriter = new StringWriter() };
        await using var f3 = new AgentFactory(
            roOpts, roUi, new EnvironmentDigest((_, _, _, _) => null), _ => client3,
            sshConfigParser: new SshConfigParser(sshConfigFile, _sshDir, _tempDir),
            knownHostsStore: new AppOwnedKnownHostsStore(_homeDir, canSave: false, systemKnownHostsPaths: []),
            sshAgentClient: agentClient,
            sshPrompter: new ScriptedE2EPrompter(canPrompt: false, SshHostKeyDecision.Deny, null))
        {
            TrustedSshHomePath = _homeDir,
            PreDotenvUserProfile = _tempDir,
            CanPromptSshInteractive = () => false,
        };
        var (agent3, sess3) = await f3.CreateAsync(null, ct);
        var ch3 = new SshTurnChannel(sessionId: sess3.SessionId);
        await roUi.RenderStreamAsync(SshTurnStream.Wrap(agent3.ExecuteStreamingAsync(sess3, "read it", ct), ch3, ct), ct);
        Assert.Contains("ssh_read_file", client3.LastToolNames);
        Assert.Contains("ssh_list_dir", client3.LastToolNames);
        Assert.DoesNotContain("ssh_exec", client3.LastToolNames);
        Assert.DoesNotContain("ssh_write_file", client3.LastToolNames);
        Assert.DoesNotContain("ssh_edit_file", client3.LastToolNames);
        Assert.Contains("hello", client3.ResultsByCallId["ro-read"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Matrix_SubAgentActiveSlotDenial_BlanketGrantClearedOnReopen_And_DeterministicLostLocked()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer
        {
            ExpectedPassword = "pw",
            OnExec = cmd => (0, $"ok:{cmd}", "", true, false),
        };
        var sshConfigFile = Path.Combine(_sshDir, "config");
        await File.WriteAllTextAsync(sshConfigFile, "GlobalKnownHostsFile none\nUserKnownHostsFile none\n", ct);

        var options = CliOptions.Parse([
            "--home", _homeDir,
            "--workdir", _workDir,
            "--bash",
            "--sub-agents",
            "--ssh", $"rob@127.0.0.1:{server.Port}",
            "--ssh-mode", "full",
            "--ssh-no-agent",
            "chat",
        ])!;

        var ui = new ConsoleUi
        {
            RenderConsole = new TestConsole(),
            StatusInteractiveOverride = true,
            StatusErrorWriter = new StringWriter(),
        };
        var prompter = new ScriptedE2EPrompter(canPrompt: true, SshHostKeyDecision.TrustOnce, "pw", 'a', 'y', 'y');
        var client = new ScriptedToolChatClient([
            new FunctionCallContent("e1", "ssh_exec", new Dictionary<string, object?> { ["command"] = "echo 1" }),
            new FunctionCallContent("e2", "ssh_exec", new Dictionary<string, object?> { ["command"] = "echo 2" }),
        ]);

        using var sessions = new SessionManager(new SharpCoderHome(_homeDir, SharpCoderHomeSource.CommandLine), options, "0.28.0");
        var s1 = await sessions.LoadOrCreateAsync(ct);
        var s1Name = s1.Info.Name!;

        await using var factory = new AgentFactory(
            options,
            ui,
            new EnvironmentDigest((_, _, _, _) => null),
            _ => client,
            sshConfigParser: new SshConfigParser(sshConfigFile, _sshDir, _tempDir),
            knownHostsStore: new AppOwnedKnownHostsStore(_homeDir, canSave: false, systemKnownHostsPaths: []),
            sshPrompter: prompter)
        {
            TrustedSshHomePath = _homeDir,
            PreDotenvUserProfile = _tempDir,
            CanPromptSshInteractive = () => true,
            SubAgentOriginSessionProvider = () => sessions.Active,
        };

        await factory.CreateAsync(s1.Session, ct);

        // 1. Turn 1 in session s1: 'a' grants blanket approval for e1; e2 reuses it -> 1 approval prompt total!
        var ch1 = new SshTurnChannel(sessionId: s1.Session.SessionId);
        await ui.RenderStreamAsync(SshTurnStream.Wrap(factory.Agent.ExecuteStreamingAsync(s1.Session, "t1", ct), ch1, ct), ct);
        Assert.Equal(1, prompter.ApprovalPrompts);

        // 2. Sub-agent exclusion:
        //    (a) Child never receives ssh_* tools;
        //    (b) Inside an ACTIVE parent SSH slot, SubAgentId="sub-1" is denied while the parent call in the SAME slot succeeds!
        var subMgr = factory.Agent.ActiveSubAgentManager!;
        var child = await subMgr.StartAsync(new SubAgentRequest { Task = "child" }, ct);
        await subMgr.AwaitAsync([child.Id], ct);
        Assert.DoesNotContain(client.LastToolNames, n => n.StartsWith("ssh_", StringComparison.Ordinal));

        var slotChannel = new SshTurnChannel(sessionId: s1.Session.SessionId);
        using (SshTurnContext.EnterTurnScope(slotChannel))
        {
            slotChannel.BeginToolCall(new ToolCallUpdate { Name = "ssh_exec", CallId = "slot-ctrl" });
            var subDenied = await factory.SshGate!.AuthorizeSshAsync(
                "ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, subAgentId: "sub-1", ct);
            Assert.False(subDenied.IsAllowed);
            var parentAllowed = await factory.SshGate.AuthorizeSshAsync(
                "ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, subAgentId: null, ct);
            Assert.True(parentAllowed.IsAllowed);
            slotChannel.CompleteToolCall(new ToolCallUpdate { Name = "ssh_exec", CallId = "slot-ctrl" });
        }

        // 3. Switch s1 -> s2, then reopen s1 on the SAME SSH generation -> proves blanket grant for s1 was actually CLEARED!
        await using (var rebind1 = factory.PrepareRebindForSession())
        {
            await sessions.NewAsync("s2", ct, onCommitted: committed => rebind1.Commit(committed));
            await rebind1.FinishHousekeepingAsync();
        }
        await using (var rebind2 = factory.PrepareRebindForSession())
        {
            var preparedOpen = await sessions.PrepareOpenAsync(s1Name, ct);
            await sessions.CommitPreparedOpenAsync(preparedOpen, ct, onCommitted: () => rebind2.Commit(preparedOpen.Session));
            await rebind2.FinishHousekeepingAsync();
        }

        var reopenedS1 = sessions.Active!;
        Assert.Equal(s1.Session.SessionId, reopenedS1.Session.SessionId);
        client.ResetScripts([
            new FunctionCallContent("e3", "ssh_exec", new Dictionary<string, object?> { ["command"] = "echo 3" }),
        ]);
        var ch2 = new SshTurnChannel(sessionId: reopenedS1.Session.SessionId);
        await ui.RenderStreamAsync(SshTurnStream.Wrap(factory.Agent.ExecuteStreamingAsync(reopenedS1.Session, "t2", ct), ch2, ct), ct);
        Assert.Equal(2, prompter.ApprovalPrompts); // Fresh approval required even for original s1 on same generation!

        // 4. Switch to remote-only, subscribe to DropObserved BEFORE closing server -> deterministic LostLocked transition!
        await factory.SshManager.SetRemoteOnlyProfileAsync(true, ct);
        await factory.SyncSshProfileAsync(ct);

        var expectedGen = factory.SshManager.Snapshot.Generation!.GenerationId;
        var dropTcs = new TaskCompletionSource<SshDropNotice>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.SshManager.DropObserved += notice =>
        {
            if (notice.GenerationId == expectedGen)
                dropTcs.TrySetResult(notice);
        };

        await server.DisposeAsync();
        var dropNotice = await dropTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(dropNotice.LockedOutLocalTools);
        Assert.Equal(SshConnectionState.LostLocked, factory.SshManager.Snapshot.State);

        await factory.SyncSshProfileAsync(ct);
        client.ResetScripts([]);
        await factory.Agent.ExecuteAsync(reopenedS1.Session, "after-drop", ct);
        Assert.DoesNotContain(client.LastToolNames, n => n.StartsWith("ssh_", StringComparison.Ordinal));
        Assert.DoesNotContain("execute_bash_command", client.LastToolNames);
    }

    // --------------------------------------------------------- Fakes

    private sealed class ScriptedToolChatClient : IChatClient
    {
        private Queue<FunctionCallContent[]> _rounds = new();
        public Dictionary<string, string> ResultsByCallId { get; } = new(StringComparer.Ordinal);
        public List<string> LastToolNames { get; private set; } = [];
        public ChatClientMetadata Metadata { get; } = new("test");

        public ScriptedToolChatClient(params FunctionCallContent[][] rounds) => ResetScripts(rounds);

        public void ResetScripts(params FunctionCallContent[][] rounds)
        {
            _rounds = new Queue<FunctionCallContent[]>(rounds);
            ResultsByCallId.Clear();
        }

        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastToolNames = options?.Tools?.Select(t => t.Name).ToList() ?? [];
            foreach (var msg in messages)
            {
                if (msg.Role == ChatRole.Tool)
                {
                    foreach (var r in msg.Contents.OfType<FunctionResultContent>())
                    {
                        if (!string.IsNullOrEmpty(r.CallId))
                            ResultsByCallId[r.CallId] = r.Result?.ToString() ?? string.Empty;
                    }
                }
            }

            if (_rounds.Count > 0)
            {
                var calls = _rounds.Dequeue();
                if (calls.Length > 0)
                    return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, calls.Cast<AIContent>().ToList())));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var m in resp.Messages)
                yield return new ChatResponseUpdate(m.Role, m.Contents);
        }
    }

    private sealed class ScriptedE2EPrompter(
        bool canPrompt,
        SshHostKeyDecision tofuDecision,
        string? password,
        params char[] approvalKeys) : ISshAuthPrompter
    {
        private readonly Queue<char> _keys = new(approvalKeys);
        public int TofuPrompts { get; private set; }
        public int ApprovalPrompts { get; private set; }
        public bool CanPrompt => canPrompt;

        public Task<SshHostKeyDecision> ConfirmUnknownHostKeyAsync(
            SshHostKeyInfo info, bool canSavePin, SshStrictHostKeyChecking strictPolicy, CancellationToken ct)
        {
            TofuPrompts++;
            return Task.FromResult(tofuDecision);
        }

        public Task ShowHostKeyConflictAsync(SshHostKeyInfo info, bool isRevoked, CancellationToken ct) => Task.CompletedTask;

        public Task<char[]?> PromptSecretAsync(string promptLabel, CancellationToken ct) =>
            Task.FromResult(password?.ToCharArray());

        public Task<char[][]?> PromptKeyboardInteractiveAsync(SshKeyboardInteractivePrompt prompt, CancellationToken ct) =>
            Task.FromResult<char[][]?>(null);

        public Task<char?> PromptSingleKeyAsync(
            IReadOnlySet<char> allowedLowerChars, char defaultLowerChar, CancellationToken ct)
        {
            ApprovalPrompts++;
            return Task.FromResult<char?>(_keys.Count > 0 ? _keys.Dequeue() : defaultLowerChar);
        }
    }

    private sealed class FakeAgentClient(byte[] keyBlob) : ISshAgentClient
    {
        public Task<SshAgentQueryResult> QueryIdentitiesAsync(CancellationToken ct = default) =>
            Task.FromResult(new SshAgentQueryResult(
                [new SshAgentIdentity("ecdsa-sha2-nistp256", keyBlob, "fake")],
                AgentReachable: true,
                HasUnsupportedHardwareKeys: false));

        public Renci.SshNet.IPrivateKeySource? BuildKeySource(
            IReadOnlyList<SshAgentIdentity> identities,
            bool identitiesOnly,
            IReadOnlyList<string> configuredIdentityFiles,
            CancellationToken operationToken = default) =>
            new SshAgentKeySource([new SshAgentHostAlgorithm("ecdsa-sha2-nistp256", keyBlob, 0, (_, _, _, _) =>
            {
                using var ms = new MemoryStream();
                WriteStr(ms, "ecdsa-sha2-nistp256");
                WriteBytes(ms, [1, 2, 3]);
                return ms.ToArray();
            })]);

        private static void WriteStr(Stream s, string v) => WriteBytes(s, Encoding.ASCII.GetBytes(v));
        private static void WriteBytes(Stream s, byte[] b)
        {
            var len = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, (uint)b.Length);
            s.Write(len);
            s.Write(b);
        }
    }
}
