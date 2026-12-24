using Microsoft.Extensions.AI;
using SharpCoder.Providers;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public sealed class SessionAttachmentTests : IDisposable
{
    private static readonly byte[] ValidPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x11];
    private static readonly byte[] ValidPng2 = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x22];
    private static readonly byte[] ValidGif = [(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a', 0x01];
    private static readonly byte[] ValidPdf = "%PDF-1.7\nspec"u8.ToArray();
    private static readonly byte[] ValidHeic =
    [
        0x00, 0x00, 0x00, 0x10,
        (byte)'f', (byte)'t', (byte)'y', (byte)'p',
        (byte)'h', (byte)'e', (byte)'i', (byte)'c',
        0, 0, 0, 0,
    ];

    private readonly string _root;
    private readonly string _home;
    private readonly string _workDir;

    public SessionAttachmentTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SharpCoderAttTests_" + Guid.NewGuid().ToString("N"));
        _home = Path.Combine(_root, "home");
        _workDir = Path.Combine(_root, "work");
        Directory.CreateDirectory(_home);
        Directory.CreateDirectory(_workDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private (SessionManager Manager, CliOptions Options) CreateManager(
        bool noHistory = false,
        bool enableSubAgents = false)
    {
        var options = new CliOptions
        {
            Command = Command.Chat,
            HomePath = _home,
            WorkDirectory = _workDir,
            NoSessionHistory = noHistory,
            Model = "ollama-local/llama3",
            SubAgents = new ResolvedSubAgentsConfig(
                Enabled: enableSubAgents,
                MaxConcurrent: 2,
                DefaultTimeout: TimeSpan.FromMinutes(2),
                MaxTimeout: TimeSpan.FromMinutes(5),
                MaxSteps: 10,
                Models: enableSubAgents
                    ? [new ResolvedSubAgentModel("vision", "ollama-local/llava", "vision", null, null, null, null, SupportsVision: true, HasExplicitId: true)]
                    : []),
        };
        var home = SharpCoderHome.Resolve(["--home", _home], _ => null);
        return (new SessionManager(home, options, cliVersion: "test-version"), options);
    }

    private static ConsoleUi CreateUi(out TestConsole stdout)
    {
        stdout = new TestConsole();
        stdout.Profile.Width = 160;
        return new ConsoleUi
        {
            RenderConsole = stdout,
            MarkdownMode = MarkdownMode.Raw,
        };
    }

    private static ConsoleUi CreateUi() => CreateUi(out _);

    [Fact]
    public async Task Store_SaveDeduplicatesOnlyStoreOwnedMatchingExtensionsAndRejectsSymlinks()
    {
        var ct = TestContext.Current.CancellationToken;
        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        // Pre-plant a .txt and a .tmp file with the EXACT same bytes as ValidPng inside attachments/
        // — deduplication MUST NOT return either of them!
        var attachmentsDir = SessionAttachmentStore.EnsureDirectory(active, sessions.HomePath);
        await File.WriteAllBytesAsync(Path.Combine(attachmentsDir, "0001-note.txt"), ValidPng, ct);
        await File.WriteAllBytesAsync(Path.Combine(attachmentsDir, "0002-temp.png.tmp"), ValidPng, ct);

        var first = await SessionAttachmentStore.SaveAsync(active, sessions.HomePath, ValidPng, "image/png", "UI Bug Screenshot.png", ct);
        Assert.False(first.Deduplicated);
        Assert.Equal("artifacts/attachments/0003-ui-bug-screenshot.png", first.RelativePath);

        var duplicate = await SessionAttachmentStore.SaveAsync(active, sessions.HomePath, ValidPng, "image/png", "renamed.png", ct);
        Assert.True(duplicate.Deduplicated);
        Assert.Equal(first.RelativePath, duplicate.RelativePath);

        var second = await SessionAttachmentStore.SaveAsync(active, sessions.HomePath, ValidPdf, "application/pdf", "Spec v1.pdf", ct);
        Assert.False(second.Deduplicated);
        Assert.Equal("artifacts/attachments/0004-spec-v1.pdf", second.RelativePath);

        var entries = SessionAttachmentStore.List(active, sessions.HomePath, out var truncated, out var warning);
        Assert.False(truncated);
        Assert.Null(warning);
        Assert.Equal(2, entries.Count);
        Assert.Equal("image/png", entries[0].MediaType);
        Assert.Equal("application/pdf", entries[1].MediaType);

        // Text artifact resolver must remain strictly restricted to .md/.txt/.json.
        Assert.Throws<ArgumentException>(() => SessionArtifactPaths.Resolve(active.ArtifactsDirectory!, "attachments/0003-ui-bug-screenshot.png"));
    }

    [Fact]
    public async Task Store_SymlinkedAttachmentsDirectory_RejectedWithoutTouchingTargetOrDestroyingHistory()
    {
        var ct = TestContext.Current.CancellationToken;
        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        var outsideTarget = Path.Combine(_root, "outside-target");
        Directory.CreateDirectory(outsideTarget);
        var symlinkAttachments = Path.Combine(active.ArtifactsDirectory!, "attachments");
        Directory.CreateSymbolicLink(symlinkAttachments, outsideTarget);

        // EnsureDirectory and SaveAsync must refuse the symlink without writing into outsideTarget.
        Assert.Throws<ArgumentException>(() => SessionAttachmentStore.EnsureDirectory(active, sessions.HomePath));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            SessionAttachmentStore.SaveAsync(active, sessions.HomePath, ValidPng, "image/png", "escape.png", ct));
        Assert.Empty(Directory.GetFileSystemEntries(outsideTarget));

        // Downgrade offload when disk persistence fails MUST preserve original inline DataContent
        // intact rather than silently destroying managed user data!
        active.Session.MessageHistory.Add(new ChatMessage(ChatRole.User,
        [
            new TextContent("keep me"),
            new DataContent(ValidPng, "image/png") { Name = "precious.png" },
        ]));
        await sessions.SaveLatestAsync(active.Session, ct);

        var textOnly = new ProviderModelInfo("llama3", Type: "chat")
        {
            Media = new ProviderMediaCapabilities(SupportsVision: false)
        };
        var result = await SessionAttachmentOffloader.OffloadIncompatibleAsync(
            sessions, active.Session, "ollama-local/llama3", textOnly, ct, origin: active);

        Assert.Equal(0, result.SavedCount);
        Assert.Equal(1, result.FailedCount);
        Assert.True(result.HasFailures);
        Assert.Single(active.Session.MessageHistory.SelectMany(m => m.Contents.OfType<DataContent>()));
        var reloaded = await AgentSession.LoadAsync(active.LatestPath!, ct);
        Assert.Single(reloaded.MessageHistory.SelectMany(m => m.Contents.OfType<DataContent>()));
        Assert.Empty(Directory.GetFileSystemEntries(outsideTarget));
    }

    [Fact]
    public async Task OffloadIncompatible_TextOnlyModel_MovesAllPersistsLatestEventAndDoesNotRehydrate()
    {
        var ct = TestContext.Current.CancellationToken;
        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        active.Session.MessageHistory.Add(new ChatMessage(ChatRole.User,
        [
            new TextContent("review these"),
            new DataContent(ValidPng, "image/png") { Name = "ui.png" },
            new DataContent(ValidPdf, "application/pdf") { Name = "spec.pdf" },
        ]));
        active.Session.LastKnownContextTokens = 12_345;

        var textOnly = new ProviderModelInfo("llama3", Type: "chat")
        {
            Media = new ProviderMediaCapabilities(SupportsVision: false)
        };

        var result = await SessionAttachmentOffloader.OffloadIncompatibleAsync(
            sessions, active.Session, "ollama-local/llama3", textOnly, ct, origin: active);

        Assert.Equal(2, result.SavedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.False(result.Ephemeral);
        Assert.Equal(0, active.Session.LastKnownContextTokens);
        Assert.Empty(active.Session.MessageHistory.SelectMany(m => m.Contents.OfType<DataContent>()));

        var texts = active.Session.MessageHistory[0].Contents.OfType<TextContent>().Select(t => t.Text).ToList();
        Assert.Contains(texts, t => t.Contains("moved to 'artifacts/attachments/0001-ui.png'", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("moved to 'artifacts/attachments/0002-spec.pdf'", StringComparison.Ordinal));

        var reloaded = await AgentSession.LoadAsync(active.LatestPath!, ct);
        Assert.Empty(reloaded.MessageHistory.SelectMany(m => m.Contents.OfType<DataContent>()));

        var eventsText = await File.ReadAllTextAsync(active.EventsPath!, ct);
        Assert.Contains("attachments_offloaded", eventsText, StringComparison.Ordinal);

        // Switching back to a capable model must NOT rehydrate offloaded stubs.
        var capable = new ProviderModelInfo("claude-pdf", Type: "chat")
        {
            Media = new ProviderMediaCapabilities(
                SupportsVision: true,
                SupportedMediaTypes: ["image/png", "application/pdf"])
        };
        var secondPass = await SessionAttachmentOffloader.OffloadIncompatibleAsync(
            sessions, active.Session, "copilot/claude-pdf", capable, ct, origin: active);
        Assert.Equal(0, secondPass.SavedCount);
        Assert.Empty(active.Session.MessageHistory.SelectMany(m => m.Contents.OfType<DataContent>()));
    }

    [Fact]
    public async Task OffloadIncompatible_ParameterizedMime_FailsClosedAndMismatchedOriginThrows()
    {
        var ct = TestContext.Current.CancellationToken;
        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        active.Session.MessageHistory.Add(new ChatMessage(ChatRole.User,
        [
            new DataContent(ValidPng, "image/png; charset=binary") { Name = "ok.png" },
            new DataContent(ValidGif, "image/gif") { Name = "anim.gif" },
            new DataContent(ValidHeic, "image/heic; version=1") { Name = "iphone.heic" },
            new DataContent(ValidPdf, "application/pdf; version=1.7") { Name = "spec.pdf" },
        ]));

        // Catalog offline (null modelInfo): parameterized PDF & HEIC MUST still fail closed!
        var offline = await SessionAttachmentOffloader.OffloadIncompatibleAsync(
            sessions, active.Session, "copilot/unknown", targetModelInfo: null, ct, origin: active);
        Assert.Equal(2, offline.SavedCount);
        Assert.True(offline.UnknownImagesRetained);
        var remaining = active.Session.MessageHistory[0].Contents.OfType<DataContent>()
            .Select(d => ImageAttachmentValidation.NormalizeBaseMediaType(d.MediaType)).ToList();
        Assert.Equal(["image/png", "image/gif"], remaining);

        // Mismatched AgentSession identity MUST throw instead of writing to the wrong session or falling back to ephemeral!
        var foreignSession = AgentSession.Create("foreign-id");
        foreignSession.MessageHistory.Add(new ChatMessage(ChatRole.User, [new DataContent(ValidPng, "image/png")]));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SessionAttachmentOffloader.OffloadIncompatibleAsync(
                sessions, foreignSession, "ollama-local/llama3", null, ct, origin: active));
    }

    [Fact]
    public async Task OffloadActiveAttachments_DetailLookupFailure_FallsBackToListEvidence()
    {
        var ct = TestContext.Current.CancellationToken;
        var (sessions, options) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);
        active.Session.MessageHistory.Add(new ChatMessage(ChatRole.User,
        [
            new DataContent(ValidPng, "image/png") { Name = "shot.png" }
        ]));

        var catalog = new FakeModelCatalog();
        catalog.Lists["ollama-local"] =
        [
            new ProviderModelInfo("llama3", Type: "chat")
            {
                Media = new ProviderMediaCapabilities(SupportsVision: false)
            }
        ];
        catalog.DetailFailure = new HttpRequestException("simulated /api/show failure");

        await using var factory = new AgentFactory(
            options,
            CreateUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new DummyChatClient(),
            modelCatalog: catalog)
        {
            SessionManager = sessions,
            SubAgentOriginSessionProvider = () => sessions.Active,
        };
        await factory.CreateAsync(active.Session, ct);

        var result = await factory.OffloadActiveAttachmentsAsync(active.Session, "ollama-local/llama3", ct, origin: active);
        Assert.Equal(1, result.SavedCount);
        Assert.Empty(active.Session.MessageHistory.SelectMany(m => m.Contents.OfType<DataContent>()));
    }

    [Fact]
    public async Task OffloadIncompatible_NoSessionHistory_RemovesWithoutDiskWritesAndSkipsCompactionHook()
    {
        var ct = TestContext.Current.CancellationToken;
        var (sessions, options) = CreateManager(noHistory: true);
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        active.Session.MessageHistory.Add(new ChatMessage(ChatRole.User,
        [
            new DataContent(ValidPng2, "image/png") { Name = "temp.png" },
        ]));

        var textOnly = new ProviderModelInfo("text", Type: "chat")
        {
            Media = new ProviderMediaCapabilities(SupportsVision: false)
        };
        var result = await SessionAttachmentOffloader.OffloadIncompatibleAsync(
            sessions, active.Session, "ollama-local/text", textOnly, ct);

        Assert.Equal(1, result.SavedCount);
        Assert.True(result.Ephemeral);
        Assert.Empty(active.Session.MessageHistory.SelectMany(m => m.Contents.OfType<DataContent>()));
        Assert.Contains("session history disabled", active.Session.MessageHistory[0].Text);
        Assert.Empty(Directory.GetFileSystemEntries(_home));

        // Verify AgentFactory does NOT attach an offload hook in --no-session-history mode.
        await using var factory = new AgentFactory(
            options,
            CreateUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new DummyChatClient(),
            modelCatalog: new FakeModelCatalog())
        {
            SessionManager = sessions,
            SubAgentOriginSessionProvider = () => sessions.Active,
        };
        await factory.CreateAsync(active.Session, ct);
        Assert.Null(factory.CurrentAgentOptions!.OnElideAttachmentAsync);
    }

    [Fact]
    public async Task Fork_CopiesOffloadedAttachmentBytesAndPreservesLoadableStub()
    {
        var ct = TestContext.Current.CancellationToken;
        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var source = await sessions.LoadOrCreateAsync(ct);
        var stored = await SessionAttachmentStore.SaveAsync(source, sessions.HomePath, ValidPng, "image/png", "shot.png", ct);
        source.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, $"[image/png attachment 'shot.png' moved to '{stored.RelativePath}']"));
        await sessions.SaveLatestAsync(source.Session, ct);

        var forked = await sessions.ForkAsync("branch", sourceName: null, ct);
        var forkedEntries = SessionAttachmentStore.List(forked, sessions.HomePath, out _, out _);
        var entry = Assert.Single(forkedEntries);
        Assert.Equal(stored.RelativePath, entry.RelativePath);

        var loaded = await SessionAttachmentStore.TryLoadSelectorAsync(forked, sessions.HomePath, stored.RelativePath, includeHeif: false, ct);
        Assert.NotNull(loaded);
        Assert.Equal(ValidPng, loaded.Data);

        var forkedTranscript = await AgentSession.LoadAsync(forked.LatestPath!, ct);
        Assert.Contains(stored.RelativePath, forkedTranscript.MessageHistory[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SessionArtifactTools_AttachmentOnlyListing_CountsAttachmentsAndBlocksTextTools()
    {
        var ct = TestContext.Current.CancellationToken;
        var (sessions, options) = CreateManager(enableSubAgents: true);
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);
        await SessionAttachmentStore.SaveAsync(active, sessions.HomePath, ValidPng, "image/png", "diagram.png", ct);

        var artifactTools = new SessionArtifactTools(sessions, options);
        var rendered = await artifactTools.ListSessionArtifactsAsync(ct);
        Assert.DoesNotContain("No session artifacts were found.", rendered, StringComparison.Ordinal);
        Assert.Contains("artifacts/attachments/0001-diagram.png", rendered, StringComparison.Ordinal);
        Assert.Contains("start_sub_agent image_paths", rendered, StringComparison.Ordinal);

        // Child sub-agent view must NOT tell children to call start_sub_agent!
        var childTools = artifactTools.ForOrigin(active);
        var childRendered = await childTools.ListSessionArtifactsAsync(ct);
        Assert.DoesNotContain("start_sub_agent", childRendered, StringComparison.Ordinal);

        // All four text tools refuse binary attachment paths.
        Assert.Contains("failed", await artifactTools.ReadSessionArtifactAsync("attachments/0001-diagram.png", cancellationToken: ct), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", await artifactTools.WriteSessionArtifactAsync("attachments/0001-diagram.png", "x", cancellationToken: ct), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", await artifactTools.EditSessionArtifactAsync("attachments/0001-diagram.png", "a", "b", cancellationToken: ct), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", await artifactTools.DeleteSessionArtifactAsync("attachments/0001-diagram.png", cancellationToken: ct), StringComparison.OrdinalIgnoreCase);

        // ConsoleUi rendering for attachment-only session does not print "No session artifacts were found."
        var ui = CreateUi(out var stdout);
        ui.ShowSessionArtifacts(await artifactTools.ListAsync(ct));
        Assert.DoesNotContain("No session artifacts were found.", stdout.Output, StringComparison.Ordinal);
        Assert.Contains("artifacts/attachments/0001-diagram.png", stdout.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubAgentSelector_ResolvesExactListedPathAcrossNewForkAndRenameWithoutWorkspaceShadowing()
    {
        var ct = TestContext.Current.CancellationToken;
        var (sessions, options) = CreateManager(enableSubAgents: true);
        using var disposeSessions = sessions;
        var first = await sessions.LoadOrCreateAsync(ct);

        // Plant a decoy workspace file with the same relative path to prove zero workspace shadowing!
        var decoyDir = Path.Combine(_workDir, "artifacts", "attachments");
        Directory.CreateDirectory(decoyDir);
        await File.WriteAllBytesAsync(Path.Combine(decoyDir, "0001-shot.png"), ValidPng2, ct);

        var childReceived = new List<byte[]>();
        await using var factory = new AgentFactory(
            options,
            CreateUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            model => model == "ollama-local/llava" ? new ChildCapturingClient(childReceived) : new ParentStartSubAgentClient(),
            modelCatalog: new FakeModelCatalog())
        {
            SessionManager = sessions,
            SubAgentOriginSessionProvider = () => sessions.Active,
        };
        await factory.CreateAsync(first.Session, ct);

        var ui = CreateUi();
        var handler = new SessionCommandHandler(
            sessions,
            ui,
            options.ContextTokens,
            new SessionArtifactTools(sessions, options),
            retireSubAgents: factory.QuiesceSubAgentsAsync,
            rebindAgent: factory.RebindAgentToActiveSessionAsync,
            prepareRebind: factory.PrepareRebindForSession);

        // 1. /new via SessionCommandHandler (same model!) -> save attachment in NEW session and run sub-agent!
        await handler.HandleNewAsync("fresh", ct);
        var fresh = sessions.Active!;
        var storedFresh = await SessionAttachmentStore.SaveAsync(fresh, sessions.HomePath, ValidPng, "image/png", "shot.png", ct);
        Assert.Equal("artifacts/attachments/0001-shot.png", storedFresh.RelativePath);

        await factory.Agent.ExecuteAsync(fresh.Session, "delegate", ct);
        var receivedAfterNew = Assert.Single(childReceived);
        Assert.Equal(ValidPng, receivedAfterNew); // Must be session blob (ValidPng), NOT workspace decoy (ValidPng2)!

        // 2. /session rename (warm agent!) -> sub-agent still loads from the renamed session folder!
        childReceived.Clear();
        await handler.HandleSessionAsync("rename renamed-session", ct);
        await factory.Agent.ExecuteAsync(sessions.Active!.Session, "delegate", ct);
        var receivedAfterRename = Assert.Single(childReceived);
        Assert.Equal(ValidPng, receivedAfterRename);

        // 3. /fork via SessionCommandHandler -> save a distinct blob in the fork and verify sub-agent reads the fork's blob!
        childReceived.Clear();
        await handler.HandleForkAsync("forked-session", ct);
        var forked = sessions.Active!;
        var storedFork = await SessionAttachmentStore.SaveAsync(forked, sessions.HomePath, ValidPng2, "image/png", "fork-only.png", ct);
        Assert.Equal("artifacts/attachments/0002-fork-only.png", storedFork.RelativePath);

        var loadedFromFork = await factory.CurrentAgentOptions!.SubAgents!.AttachmentSelectorLoader!(storedFork.RelativePath, ct);
        Assert.NotNull(loadedFromFork);
        Assert.Equal(ValidPng2, loadedFromFork.Data);
    }

    [Fact]
    public async Task CompactionOffloadHook_RejectsCrossSessionCompactionWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        var (sessions, options) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        await using var factory = new AgentFactory(
            options,
            CreateUi(),
            new EnvironmentDigest((_, _, _, _) => null),
            _ => new DummyChatClient(),
            modelCatalog: new FakeModelCatalog())
        {
            SessionManager = sessions,
            SubAgentOriginSessionProvider = () => sessions.Active,
        };
        await factory.CreateAsync(active.Session, ct);

        // Compacting an unrelated AgentSession MUST NOT write its image into active's folder!
        var unrelated = AgentSession.Create("unrelated-session-id");
        unrelated.MessageHistory.Add(new ChatMessage(ChatRole.User,
        [
            new TextContent("foreign"),
            new DataContent(ValidPng, "image/png") { Name = "foreign.png" },
        ]));
        unrelated.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "ok"));
        unrelated.MessageHistory.Add(new ChatMessage(ChatRole.User, "tail"));

        await factory.CompactAsync(unrelated, ct);
        Assert.Empty(SessionAttachmentStore.List(active, sessions.HomePath, out _, out _));

        // Compacting the matching active session DOES persist the offloaded attachment!
        active.Session.MessageHistory.Add(new ChatMessage(ChatRole.User,
        [
            new TextContent("mine"),
            new DataContent(ValidPng, "image/png") { Name = "mine.png" },
        ]));
        active.Session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "ok"));
        active.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, "tail"));

        var compacted = await factory.CompactAsync(active.Session, ct);
        Assert.True(compacted);
        var stored = Assert.Single(SessionAttachmentStore.List(active, sessions.HomePath, out _, out _));
        Assert.Equal("artifacts/attachments/0001-mine.png", stored.RelativePath);
        Assert.Contains(stored.RelativePath, active.Session.MessageHistory[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModelCommandHandler_RunsOffloadCallbackEvenOnSameModelOrRecordFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var invocations = 0;
        var settings = new RuntimeModelSettings(new CliOptions { Model = "ollama-local/llama3", ContextTokens = 200_000 });
        var catalog = new FakeModelCatalog();
        catalog.Lists["ollama-local"] = [new ProviderModelInfo("llama3", Type: "chat")];

        var handler = new ModelCommandHandler(
            CreateUi(),
            settings,
            switchModel: (_, _) => Task.FromResult(false), // unchanged same-model selection
            recordChange: (_, _, _, _) => throw new IOException("simulated event-log write fault"),
            catalog: catalog,
            onModelSwitched: (_, _) =>
            {
                invocations++;
                return Task.CompletedTask;
            });

        await handler.HandleModelAsync("ollama-local/llama3", ct);
        Assert.Equal(1, invocations);
    }

    private sealed class DummyChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ChildCapturingClient(List<byte[]> received) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            foreach (var dc in messages.SelectMany(m => m.Contents.OfType<DataContent>()))
                received.Add(dc.Data.ToArray());
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "child saw it")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, resp.Text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ParentStartSubAgentClient : IChatClient
    {
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var call = (_calls++) % 3;
            if (call == 0)
            {
                var start = new FunctionCallContent("c1", "start_sub_agent", new Dictionary<string, object?>
                {
                    ["task"] = "inspect shot",
                    ["model"] = "vision",
                    ["image_paths"] = new[] { "artifacts/attachments/0001-shot.png" },
                });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [start])));
            }
            if (call == 1)
            {
                var wait = new FunctionCallContent("c2", "await_sub_agents", new Dictionary<string, object?>());
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [wait])));
            }
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var m in resp.Messages)
                yield return new ChatResponseUpdate(m.Role, m.Contents);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
