using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using SharpCoder.SubAgents;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Ssh;

/// <summary>
/// Phase 5 end-to-end wire matrix exercising real <c>SSH.NET 2026.0.1</c> (<see cref="SshNetTransport"/>)
/// against <see cref="LoopbackSshServer"/> through <see cref="AgentFactory"/>, <see cref="CodingAgent"/>,
/// <see cref="SshTurnStream"/>, <see cref="ConsoleUi"/>, <see cref="SessionManager"/>, and
/// <see cref="SessionHistoryReplay"/> across TTY / raw / redirected, <c>run</c> / <c>chat</c>,
/// <c>--read-only</c>, explicit <c>-y</c> vs YAML <c>never</c>, blanket grants, sub-agents, and
/// <c>LostLocked</c>.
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
    public async Task LiveWireE2E_TofuSaveExecAndSftpTools_PersistsSessionAndReplaysCallIdMatchedRows()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer
        {
            ExpectedPassword = "pw",
            OnExec = cmd => (0, $"ran:{cmd}\n", "", true, false),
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

        // Verify TOFU persisted in <home>/ssh_known_hosts, blanket grant prompted only once for all 4 mutating calls,
        // and real SFTP mutations landed on LoopbackSshServer!
        Assert.True(File.Exists(Path.Combine(_homeDir, "ssh_known_hosts")));
        Assert.Equal(1, prompter.TofuPrompts);
        Assert.Equal(1, prompter.ApprovalPrompts);
        Assert.Equal("ALPHA\nbeta\n", Encoding.UTF8.GetString(server.SftpFiles["/srv/created.txt"]));

        // Compact tool lines rendered cleanly
        Assert.Contains("SSH List", console.Output, StringComparison.Ordinal);
        Assert.Contains("SSH Write", console.Output, StringComparison.Ordinal);
        Assert.Contains("SSH Edit", console.Output, StringComparison.Ordinal);
        Assert.Contains("SSH Read", console.Output, StringComparison.Ordinal);
        Assert.Contains("SSH Exec", console.Output, StringComparison.Ordinal);

        // Reload latest.json and verify call-ID-matched replay!
        var reloaded = await AgentSession.LoadAsync(active.LatestPath!, ct);
        var turns = SessionHistoryReplay.ExtractTurns(reloaded.MessageHistory);
        Assert.Single(turns);
        var toolSteps = turns[0].Steps.OfType<SessionHistoryReplay.ReplayToolStep>().ToList();
        Assert.Equal(5, toolSteps.Count);
        Assert.All(toolSteps, s => Assert.True(s.HasUniqueCallIdMatch));
        Assert.Equal("exit 0", SessionHistoryReplay.FormatToolCall(toolSteps[4], 120).RightPlain);
    }

    [Fact]
    public async Task Matrix_RawRedirected_YamlNeverVsExplicitCliYes_And_GlobalReadOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackSshServer
        {
            AcceptAnyPublicKey = true,
            OnExec = cmd => (0, $"ok:{cmd}", "", true, false),
        };
        server.SftpFiles["/srv/note.txt"] = "hello\n"u8.ToArray();
        var sshConfigFile = Path.Combine(_sshDir, "config");
        await File.WriteAllTextAsync(sshConfigFile, "GlobalKnownHostsFile none\nUserKnownHostsFile none\n", ct);

        // Pre-seed TOFU pin into <home>/ssh_known_hosts so non-interactive connections succeed cleanly!
        var store = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var pinCfg = new SshConfigParser(sshConfigFile, _sshDir, _tempDir).Resolve(SshTargetParser.Parse($"rob@127.0.0.1:{server.Port}"));
        await store.TrustAndSaveAsync(pinCfg, server.HostKeyType, server.HostKeyBlob, ct);

        var agentClient = new FakeAgentClient(server.HostKeyBlob);

        // 1. --markdown raw + --ssh-mode full + YAML confirm-tools: never (ConfirmToolsFromExplicitCli=false):
        //    ssh_read_file succeeds, ssh_exec MUST FAIL CLOSED!
        var yamlNeverOpts = CliOptions.Parse(
            ["--home", _homeDir, "--workdir", _workDir, "--markdown", "raw", "--confirm-tools", "never",
             "--ssh", $"rob@127.0.0.1:{server.Port}", "--ssh-mode", "full", "--no-session-history", "run", "t"],
            ollamaApiKey: null, envFile: null, config: null, home: null, noSessionHistoryFromEnvironment: null,
            explicitCliArgStartIndex: 15)!;
        Assert.False(yamlNeverOpts.ConfirmToolsFromExplicitCli);

        var rawConsole = new TestConsole();
        var rawErr = new StringWriter();
        var rawUi = new ConsoleUi
        {
            RenderConsole = rawConsole,
            MarkdownMode = MarkdownMode.Raw,
            StatusInteractiveOverride = false,
            StatusErrorWriter = rawErr,
        };
        var client1 = new ScriptedToolChatClient([
            new FunctionCallContent("r1", "ssh_read_file", new Dictionary<string, object?> { ["path"] = "/srv/note.txt" }),
            new FunctionCallContent("e1", "ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }),
        ]);

        await using (var f1 = new AgentFactory(
            yamlNeverOpts, rawUi, new EnvironmentDigest((_, _, _, _) => null), _ => client1,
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
            var res1 = await rawUi.RenderStreamAsync(SshTurnStream.Wrap(agent1.ExecuteStreamingAsync(sess1, "go", ct), ch1, ct), ct);
            Assert.Equal("Success", res1!.Status);
            // Raw stdout contains ONLY assistant text (no tool lines)!
            Assert.DoesNotContain("🔧", rawConsole.Output, StringComparison.Ordinal);
            Assert.Contains("hello", client1.ObservedToolResults[0], StringComparison.Ordinal);
            Assert.Contains("requires explicit CLI '-y'", client1.ObservedToolResults[1], StringComparison.Ordinal);
        }

        // 2. Explicit CLI -y (ConfirmToolsFromExplicitCli=true) + --ssh-mode full non-interactive -> ssh_exec executes!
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
            explicitYesOpts, rawUi, new EnvironmentDigest((_, _, _, _) => null), _ => client2,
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
            await rawUi.RenderStreamAsync(SshTurnStream.Wrap(agent2.ExecuteStreamingAsync(sess2, "go", ct), ch2, ct), ct);
            Assert.Contains("ok:whoami", client2.ObservedToolResults[0], StringComparison.Ordinal);
        }

        // 3. Global --read-only caps SSH to ReadOnly: only ssh_read_file & ssh_list_dir registered!
        var roOpts = CliOptions.Parse([
            "--home", _homeDir, "--workdir", _workDir, "--read-only",
            "--ssh", $"rob@127.0.0.1:{server.Port}", "--no-session-history", "chat",
        ])!;
        var client3 = new ScriptedToolChatClient([]);
        await using var f3 = new AgentFactory(
            roOpts, new ConsoleUi { RenderConsole = new TestConsole() }, new EnvironmentDigest((_, _, _, _) => null), _ => client3,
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
        await agent3.ExecuteAsync(sess3, "hi", ct);
        Assert.Contains("ssh_read_file", client3.LastToolNames);
        Assert.Contains("ssh_list_dir", client3.LastToolNames);
        Assert.DoesNotContain("ssh_exec", client3.LastToolNames);
        Assert.DoesNotContain("ssh_write_file", client3.LastToolNames);
        Assert.DoesNotContain("ssh_edit_file", client3.LastToolNames);
    }

    [Fact]
    public async Task Matrix_SubAgentsSideBySideIsolation_BlanketGrantSessionExpiry_And_LostLocked()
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
        var prompter = new ScriptedE2EPrompter(canPrompt: true, SshHostKeyDecision.TrustOnce, "pw", 'a', 'y');
        var client = new ScriptedToolChatClient([
            new FunctionCallContent("e1", "ssh_exec", new Dictionary<string, object?> { ["command"] = "echo 1" }),
            new FunctionCallContent("e2", "ssh_exec", new Dictionary<string, object?> { ["command"] = "echo 2" }),
        ]);

        using var sessions = new SessionManager(new SharpCoderHome(_homeDir, SharpCoderHomeSource.CommandLine), options, "0.28.0");
        var s1 = await sessions.LoadOrCreateAsync(ct);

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

        // Turn 1 in session s1: 'a' grants blanket approval for e1; e2 reuses it -> 1 approval prompt total!
        var ch1 = new SshTurnChannel(sessionId: s1.Session.SessionId);
        await ui.RenderStreamAsync(SshTurnStream.Wrap(factory.Agent.ExecuteStreamingAsync(s1.Session, "t1", ct), ch1, ct), ct);
        Assert.Equal(1, prompter.ApprovalPrompts);

        // Sub-agent child NEVER gets ssh_* tools and gate unconditionally denies any SubAgentId!
        var subMgr = factory.Agent.ActiveSubAgentManager!;
        var child = await subMgr.StartAsync(new SubAgentRequest { Task = "child" }, ct);
        await subMgr.AwaitAsync([child.Id], ct);
        Assert.DoesNotContain(client.LastToolNames, n => n.StartsWith("ssh_", StringComparison.Ordinal));
        var subDenied = await factory.SshGate!.AuthorizeSshAsync(
            "ssh_exec", new Dictionary<string, object?> { ["command"] = "id" }, subAgentId: "sub-1", ct);
        Assert.False(subDenied.IsAllowed);

        // Session switch (/new) via PreparedAgentRebind MUST clear the SSH blanket grant!
        await using var rebind = factory.PrepareRebindForSession();
        var s2 = await sessions.NewAsync("s2", ct, onCommitted: committed => rebind.Commit(committed));
        await rebind.FinishHousekeepingAsync();

        client.ResetScripts([
            new FunctionCallContent("e3", "ssh_exec", new Dictionary<string, object?> { ["command"] = "echo 3" }),
        ]);
        var ch2 = new SshTurnChannel(sessionId: s2.Session.SessionId);
        await ui.RenderStreamAsync(SshTurnStream.Wrap(factory.Agent.ExecuteStreamingAsync(s2.Session, "t2", ct), ch2, ct), ct);
        Assert.Equal(2, prompter.ApprovalPrompts); // 'y' consumed from prompter after grant cleared!

        // Switch to remote-only, drop connection -> LostLocked -> 0 SSH & 0 local tools!
        await factory.SshManager.SetRemoteOnlyProfileAsync(true, ct);
        await factory.SyncSshProfileAsync(ct);
        await server.DisposeAsync();

        // Wait briefly for TransportLost -> LostLocked transition
        for (var i = 0; i < 40 && factory.SshManager.Snapshot.State == SshConnectionState.Connected; i++)
            await Task.Delay(25, ct);
        Assert.Equal(SshConnectionState.LostLocked, factory.SshManager.Snapshot.State);
        await factory.SyncSshProfileAsync(ct);

        client.ResetScripts([]);
        await factory.Agent.ExecuteAsync(s2.Session, "after-drop", ct);
        Assert.DoesNotContain(client.LastToolNames, n => n.StartsWith("ssh_", StringComparison.Ordinal));
        Assert.DoesNotContain("execute_bash_command", client.LastToolNames);
    }

    [Fact]
    public void StartupErrorHints_ProvidesActionableSshHints()
    {
        Assert.Contains("ssh_known_hosts", StartupErrorHints.For("StrictHostKeyChecking=yes rejected unknown key")!, StringComparison.Ordinal);
        Assert.Contains("--ssh-mode confirm", StartupErrorHints.For("no usable SSH tools are available")!, StringComparison.Ordinal);
        Assert.Contains("SSH_AUTH_SOCK", StartupErrorHints.For("SSH connection failed")!, StringComparison.Ordinal);
    }

    // --------------------------------------------------------- Fakes

    private sealed class ScriptedToolChatClient : IChatClient
    {
        private Queue<FunctionCallContent[]> _rounds = new();
        public List<string> ObservedToolResults { get; } = [];
        public List<string> LastToolNames { get; private set; } = [];
        public ChatClientMetadata Metadata { get; } = new("test");

        public ScriptedToolChatClient(params FunctionCallContent[][] rounds) => ResetScripts(rounds);

        public void ResetScripts(params FunctionCallContent[][] rounds)
        {
            _rounds = new Queue<FunctionCallContent[]>(rounds);
            ObservedToolResults.Clear();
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
                        ObservedToolResults.Add(r.Result?.ToString() ?? string.Empty);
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
