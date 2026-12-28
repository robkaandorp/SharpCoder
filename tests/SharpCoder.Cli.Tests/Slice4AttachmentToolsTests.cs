using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder.Providers;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public sealed class Slice4AttachmentToolsTests : IDisposable
{
    private static readonly byte[] ValidPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02];
    private static readonly byte[] ValidPdf = "%PDF-1.7\nspec"u8.ToArray();
    private static readonly byte[] ValidHeic =
    [
        0x00, 0x00, 0x00, 0x10,
        (byte)'f', (byte)'t', (byte)'y', (byte)'p',
        (byte)'h', (byte)'e', (byte)'i', (byte)'c',
        0, 0, 0, 0,
    ];

    private static readonly ProviderModelInfo VisionAndPdfModel = new("gpt-vision-pdf")
    {
        Type = "chat",
        Media = new ProviderMediaCapabilities(
            SupportsVision: true,
            SupportedMediaTypes: ["image/png", "image/jpeg", "image/webp", "application/pdf"]),
    };

    private static readonly ProviderModelInfo VisionOnlyModel = new("gpt-vision")
    {
        Type = "chat",
        Media = new ProviderMediaCapabilities(
            SupportsVision: true,
            SupportedMediaTypes: ["image/png"]),
    };

    private static readonly ProviderModelInfo TextOnlyModel = new("llama-text")
    {
        Type = "chat",
        Media = new ProviderMediaCapabilities(SupportsVision: false),
    };

    private readonly string _root;
    private readonly string _home;
    private readonly string _workDir;

    public Slice4AttachmentToolsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SharpCoderSlice4_" + Guid.NewGuid().ToString("N"));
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

    private string WriteFile(string root, string relPath, byte[] bytes)
    {
        var full = Path.Combine(root, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
        return full;
    }

    private (SessionManager Manager, CliOptions Options) CreateManager(bool readOnly = false)
    {
        var options = new CliOptions
        {
            Command = Command.Chat,
            HomePath = _home,
            WorkDirectory = _workDir,
            ReadOnly = readOnly,
            Model = "ollama-local/gpt-vision-pdf",
            SubAgents = new ResolvedSubAgentsConfig(
                Enabled: true,
                MaxConcurrent: 2,
                DefaultTimeout: TimeSpan.FromMinutes(2),
                MaxTimeout: TimeSpan.FromMinutes(5),
                MaxSteps: 10,
                Models:
                [
                    new ResolvedSubAgentModel("vision", "ollama-local/gpt-vision-pdf", "vision", null, null, null, null, SupportsVision: true, HasExplicitId: true),
                ]),
        };
        var home = SharpCoderHome.Resolve(["--home", _home], _ => null);
        return (new SessionManager(home, options, cliVersion: "test-version"), options);
    }

    [Fact]
    public async Task InspectAttachment_LoadsWorkspaceVirtualAndSessionSelectors()
    {
        var ct = TestContext.Current.CancellationToken;
        WriteFile(_workDir, "docs/ui.png", ValidPng);
        WriteFile(_workDir, "attachments/repo.png", ValidPng);

        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);
        var stored = await SessionAttachmentStore.SaveAsync(active, sessions.HomePath, ValidPdf, "application/pdf", "spec.pdf", ct);

        var tools = new AttachmentTools(
            _workDir,
            virtualWorkDirectory: "/workspace",
            sessions,
            active,
            _ => Task.FromResult(((string?)"ollama-local/gpt-vision-pdf", (ProviderModelInfo?)VisionAndPdfModel)),
            hasVisionSubAgent: true);

        // Relative workspace path.
        var ok1 = await tools.InspectAttachmentAsync("docs/ui.png", ct);
        Assert.StartsWith("Loaded image/png attachment 'ui.png'", ok1, StringComparison.Ordinal);

        // Container virtual path mapping.
        var ok2 = await tools.InspectAttachmentAsync("/workspace/docs/ui.png", ct);
        Assert.StartsWith("Loaded image/png attachment 'ui.png'", ok2, StringComparison.Ordinal);

        // Explicit artifacts/attachments/<file> selector.
        var ok3 = await tools.InspectAttachmentAsync(stored.RelativePath, ct);
        Assert.StartsWith($"Loaded application/pdf attachment '{stored.FileName}'", ok3, StringComparison.Ordinal);

        // Shorthand attachments/<file> selector hits session store.
        var ok4 = await tools.InspectAttachmentAsync($"attachments/{stored.FileName}", ct);
        Assert.StartsWith($"Loaded application/pdf attachment '{stored.FileName}'", ok4, StringComparison.Ordinal);

        // Shorthand attachments/<file> falls back to workspace when absent in session store.
        var ok5 = await tools.InspectAttachmentAsync("attachments/repo.png", ct);
        Assert.StartsWith("Loaded image/png attachment 'repo.png'", ok5, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InspectAttachment_RejectsTraversalHostEscapeVirtualSiblingAndMissingSelector()
    {
        var ct = TestContext.Current.CancellationToken;
        var outside = WriteFile(_root, "outside.png", ValidPng);
        WriteFile(_workDir, "docs/ui.png", ValidPng);

        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        var tools = new AttachmentTools(
            _workDir,
            virtualWorkDirectory: "/workspace",
            sessions,
            active,
            _ => Task.FromResult(((string?)"ollama-local/gpt-vision-pdf", (ProviderModelInfo?)VisionAndPdfModel)),
            hasVisionSubAgent: true);

        Assert.StartsWith("Error:", await tools.InspectAttachmentAsync("../outside.png", ct), StringComparison.Ordinal);
        Assert.StartsWith("Error:", await tools.InspectAttachmentAsync(outside, ct), StringComparison.Ordinal);
        Assert.StartsWith("Error:", await tools.InspectAttachmentAsync("/workspace/../outside.png", ct), StringComparison.Ordinal);
        Assert.StartsWith("Error:", await tools.InspectAttachmentAsync("/workspace-evil/ui.png", ct), StringComparison.Ordinal);
        Assert.StartsWith("Error:", await tools.InspectAttachmentAsync("artifacts/attachments/../ui.png", ct), StringComparison.Ordinal);
        Assert.StartsWith("Error:", await tools.InspectAttachmentAsync("artifacts/attachments/missing.png", ct), StringComparison.Ordinal);
        Assert.StartsWith("Error:", await tools.InspectAttachmentAsync("attachments/../outside.png", ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InspectAttachment_RejectsSymlinkEscapeAndCorruptSignature()
    {
        var ct = TestContext.Current.CancellationToken;
        var outside = WriteFile(_root, "secret.png", ValidPng);
        WriteFile(_workDir, "corrupt.png", "not-png"u8.ToArray());

        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        var tools = new AttachmentTools(
            _workDir,
            virtualWorkDirectory: null,
            sessions,
            active,
            _ => Task.FromResult(((string?)"ollama-local/gpt-vision-pdf", (ProviderModelInfo?)VisionAndPdfModel)),
            hasVisionSubAgent: false);

        var corrupt = await tools.InspectAttachmentAsync("corrupt.png", ct);
        Assert.Contains("signature", corrupt, StringComparison.OrdinalIgnoreCase);

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var linkPath = Path.Combine(_workDir, "escape.png");
            File.CreateSymbolicLink(linkPath, outside);
            var linkResult = await tools.InspectAttachmentAsync("escape.png", ct);
            Assert.StartsWith("Error:", linkResult, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task InspectAttachment_EnforcesCapabilitiesWithSubAgentHint()
    {
        var ct = TestContext.Current.CancellationToken;
        WriteFile(_workDir, "spec.pdf", ValidPdf);
        WriteFile(_workDir, "shot.png", ValidPng);

        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        // Vision-only model refuses PDF and suggests sub-agent delegation.
        var tools = new AttachmentTools(
            _workDir,
            virtualWorkDirectory: null,
            sessions,
            active,
            _ => Task.FromResult(((string?)"ollama-local/gpt-vision", (ProviderModelInfo?)VisionOnlyModel)),
            hasVisionSubAgent: true);

        var pdfRefused = await tools.InspectAttachmentAsync("spec.pdf", ct);
        Assert.StartsWith("Error:", pdfRefused, StringComparison.Ordinal);
        Assert.Contains("start_sub_agent", pdfRefused, StringComparison.Ordinal);

        // Text-only model refuses PNG.
        var textOnlyTools = new AttachmentTools(
            _workDir,
            virtualWorkDirectory: null,
            sessions,
            active,
            _ => Task.FromResult(((string?)"ollama-local/llama-text", (ProviderModelInfo?)TextOnlyModel)),
            hasVisionSubAgent: false);

        var pngRefused = await textOnlyTools.InspectAttachmentAsync("shot.png", ct);
        Assert.StartsWith("Error:", pngRefused, StringComparison.Ordinal);
        Assert.Contains("vision", pngRefused, StringComparison.OrdinalIgnoreCase);

        // Unknown catalog warns and allows standard PNG, fails closed on PDF.
        var unknownTools = new AttachmentTools(
            _workDir,
            virtualWorkDirectory: null,
            sessions,
            active,
            _ => Task.FromResult(((string?)"unknown/m", (ProviderModelInfo?)null)),
            hasVisionSubAgent: false);

        var unknownPng = await unknownTools.InspectAttachmentAsync("shot.png", ct);
        Assert.StartsWith("Loaded image/png", unknownPng, StringComparison.Ordinal);
        Assert.Contains("Could not verify vision", unknownPng, StringComparison.OrdinalIgnoreCase);

        var unknownPdf = await unknownTools.InspectAttachmentAsync("spec.pdf", ct);
        Assert.StartsWith("Error:", unknownPdf, StringComparison.Ordinal);
        Assert.Contains("fail-closed", unknownPdf, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InspectAttachment_DeliversSyntheticUserMessageAndRendersCompactLine()
    {
        var ct = TestContext.Current.CancellationToken;
        WriteFile(_workDir, "docs/ui.png", ValidPng);

        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        var tools = new AttachmentTools(
            _workDir,
            virtualWorkDirectory: null,
            sessions,
            active,
            _ => Task.FromResult(((string?)"ollama-local/gpt-vision-pdf", (ProviderModelInfo?)VisionAndPdfModel)),
            hasVisionSubAgent: false);

        var fakeClient = new InspectingChatClient();
        var options = new AgentOptions
        {
            WorkDirectory = _workDir,
            EnableBash = false,
            EnableFileOps = false,
            EnableFileWrites = false,
            ShowToolCallsInStream = true,
            EmitStructuredToolUpdates = true,
            CustomTools = [.. tools.Tools],
        };
        await using var agent = new CodingAgent(fakeClient, options);
        var session = AgentSession.Create();

        var stdout = new TestConsole();
        stdout.Profile.Width = 100;
        var ui = new ConsoleUi { RenderConsole = stdout, MarkdownMode = MarkdownMode.Full };

        await ui.RenderStreamAsync(
            SessionArtifactFactsStream.Wrap(agent.ExecuteStreamingAsync(session, "inspect docs/ui.png", ct), ct),
            ct);

        Assert.Equal(2, fakeClient.CallCount);
        Assert.True(fakeClient.SawSyntheticImageOnSecondCall);
        Assert.Contains("Inspect", stdout.Output, StringComparison.Ordinal);
        Assert.Contains("docs/ui.png", stdout.Output, StringComparison.Ordinal);
        Assert.Contains("image/png", stdout.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentFactory_TogglesInspectAttachmentAcrossModelSwitchesAndOmitsFromSubAgents()
    {
        var ct = TestContext.Current.CancellationToken;
        var (sessions, options) = CreateManager(readOnly: true);
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        var catalog = new ScriptedMediaCatalog([VisionAndPdfModel, TextOnlyModel]);
        var ui = new ConsoleUi { RenderConsole = new TestConsole(), MarkdownMode = MarkdownMode.Raw };
        await using var factory = new AgentFactory(
            options,
            ui,
            new EnvironmentDigest((_, _, _, _) => null),
            modelId => new NoopChatClient(modelId),
            modelCatalog: catalog)
        {
            SessionManager = sessions,
            SubAgentOriginSessionProvider = () => active,
        };

        // Starts on vision model (even in --read-only): inspect_attachment IS registered.
        await factory.CreateAsync(active.Session, ct);
        Assert.Contains(factory.CurrentAgentOptions!.CustomTools, t => t.Name == AttachmentTools.InspectAttachmentToolName);
        Assert.DoesNotContain(AttachmentTools.InspectAttachmentToolName, ToolAuthorizationPolicy.SensitiveTools);
        Assert.DoesNotContain(AttachmentTools.InspectAttachmentToolName, ToolAuthorizationPolicy.AlwaysPromptTools);

        // Sub-agents never receive inspect_attachment.
        var childTools = factory.CurrentAgentOptions.SubAgents!.ChildCustomToolsFactory!(
            new SharpCoder.SubAgents.SubAgentChildContext
            {
                SubAgentId = "sub-1",
                WorkDirectory = _workDir,
                EnableFileWrites = true,
            });
        Assert.DoesNotContain(childTools, t => t.Name == AttachmentTools.InspectAttachmentToolName);

        // Remote-only SSH profile helper check omits it.
        Assert.False(AgentFactory.ShouldRegisterAttachmentTools(isRemoteOnly: true, VisionAndPdfModel));
        Assert.False(AgentFactory.ShouldRegisterAttachmentTools(isRemoteOnly: false, TextOnlyModel));
        Assert.True(AgentFactory.ShouldRegisterAttachmentTools(isRemoteOnly: false, VisionAndPdfModel));
        Assert.True(AgentFactory.ShouldRegisterAttachmentTools(isRemoteOnly: false, modelInfo: null));

        // Switch to proven text-only model: inspect_attachment is omitted.
        Assert.True(await factory.SwitchModelAsync("ollama-local/llama-text", ct));
        Assert.DoesNotContain(factory.CurrentAgentOptions!.CustomTools, t => t.Name == AttachmentTools.InspectAttachmentToolName);

        // Switch back to vision model: inspect_attachment is re-added.
        Assert.True(await factory.SwitchModelAsync("ollama-local/gpt-vision-pdf", ct));
        Assert.Contains(factory.CurrentAgentOptions!.CustomTools, t => t.Name == AttachmentTools.InspectAttachmentToolName);
    }

    [Fact]
    public void SessionHistoryReplay_FormatsInspectAttachmentToolCall()
    {
        var step = new SessionHistoryReplay.ReplayToolStep(
            AttachmentTools.InspectAttachmentToolName,
            new Dictionary<string, object?> { ["path"] = "docs/ui.png" },
            "Loaded image/png",
            HasException: false);

        var formatted = SessionHistoryReplay.FormatToolCall(step, 100);
        Assert.Equal("Inspect", formatted.Label);
        Assert.Equal("docs/ui.png", formatted.Subject.Clip(100).Plain);
    }

    [Fact]
    public async Task InspectAttachment_RejectsRawDotDotInRootedPathAndAncestorSymlink()
    {
        var ct = TestContext.Current.CancellationToken;
        WriteFile(_workDir, "docs/ui.png", ValidPng);

        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        var tools = new AttachmentTools(
            _workDir,
            virtualWorkDirectory: "/workspace",
            sessions,
            active,
            _ => Task.FromResult(((string?)"ollama-local/gpt-vision-pdf", (ProviderModelInfo?)VisionAndPdfModel)),
            hasVisionSubAgent: false);

        // Raw '..' inside a rooted path under workdir is refused before Path.GetFullPath normalization.
        var rootedDotDot = Path.Combine(_workDir, "docs", "..", "docs", "ui.png");
        Assert.StartsWith("Error:", await tools.InspectAttachmentAsync(rootedDotDot, ct), StringComparison.Ordinal);

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var outsideDir = Path.Combine(_root, "outside-dir");
            WriteFile(outsideDir, "secret.png", ValidPng);
            var linkDir = Path.Combine(_workDir, "linked-dir");
            Directory.CreateSymbolicLink(linkDir, outsideDir);

            var res = await tools.InspectAttachmentAsync("linked-dir/secret.png", ct);
            Assert.StartsWith("Error:", res, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task InspectAttachment_AcceptsHeicWithFtypBoxLongerThan16Bytes()
    {
        var ct = TestContext.Current.CancellationToken;
        // 24-byte ftyp box: major brand 'mif1', compatible brands 'msf1' and 'heic' (at offset 20).
        byte[] longBoxHeic =
        [
            0x00, 0x00, 0x00, 0x18,
            (byte)'f', (byte)'t', (byte)'y', (byte)'p',
            (byte)'m', (byte)'i', (byte)'f', (byte)'1',
            0x00, 0x00, 0x00, 0x00,
            (byte)'m', (byte)'s', (byte)'f', (byte)'1',
            (byte)'h', (byte)'e', (byte)'i', (byte)'c',
        ];
        WriteFile(_workDir, "photo.heic", longBoxHeic);

        var heicModel = new ProviderModelInfo("gemini-heic")
        {
            Type = "chat",
            Media = new ProviderMediaCapabilities(SupportsVision: true, SupportedMediaTypes: ["image/heic"]),
        };

        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        var tools = new AttachmentTools(
            _workDir,
            virtualWorkDirectory: null,
            sessions,
            active,
            _ => Task.FromResult(((string?)"ollama-local/gemini-heic", (ProviderModelInfo?)heicModel)),
            hasVisionSubAgent: false);

        var ok = await tools.InspectAttachmentAsync("photo.heic", ct);
        Assert.StartsWith("Loaded image/heic attachment 'photo.heic'", ok, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InspectAttachment_EnforcesPerModelMaxPromptImagesAcrossBatchCalls()
    {
        var ct = TestContext.Current.CancellationToken;
        WriteFile(_workDir, "a.png", ValidPng);
        WriteFile(_workDir, "b.png", ValidPng);

        var oneImageModel = new ProviderModelInfo("one-img")
        {
            Type = "chat",
            Media = new ProviderMediaCapabilities(SupportsVision: true, MaxPromptImages: 1),
        };

        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        var tools = new AttachmentTools(
            _workDir,
            virtualWorkDirectory: null,
            sessions,
            active,
            _ => Task.FromResult(((string?)"ollama-local/one-img", (ProviderModelInfo?)oneImageModel)),
            hasVisionSubAgent: false);

        var prev = SessionArtifactFactsContext.BeginTurn(out var channel);
        try
        {
            var first = await tools.InspectAttachmentAsync("a.png", ct);
            var second = await tools.InspectAttachmentAsync("b.png", ct);
            Assert.StartsWith("Loaded image/png", first, StringComparison.Ordinal);
            Assert.StartsWith("Error:", second, StringComparison.Ordinal);
            Assert.Contains("at most 1", second, StringComparison.OrdinalIgnoreCase);

            // Resetting for next round allows another image.
            channel.ResetBatchAttachmentCount();
            var third = await tools.InspectAttachmentAsync("b.png", ct);
            Assert.StartsWith("Loaded image/png", third, StringComparison.Ordinal);
        }
        finally
        {
            SessionArtifactFactsContext.EndTurn(prev);
        }
    }

    [Fact]
    public async Task InspectAttachment_ShorthandDoesNotFallBackOnCorruptOrUnsafeSessionFile()
    {
        var ct = TestContext.Current.CancellationToken;
        WriteFile(_workDir, "attachments/dup.png", ValidPng);

        var (sessions, _) = CreateManager();
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);
        var attDir = SessionAttachmentStore.EnsureDirectory(active, sessions.HomePath);
        File.WriteAllBytes(Path.Combine(attDir, "dup.png"), "corrupt-bytes"u8.ToArray());

        var tools = new AttachmentTools(
            _workDir,
            virtualWorkDirectory: null,
            sessions,
            active,
            _ => Task.FromResult(((string?)"ollama-local/gpt-vision-pdf", (ProviderModelInfo?)VisionAndPdfModel)),
            hasVisionSubAgent: false);

        var res = await tools.InspectAttachmentAsync("attachments/dup.png", ct);
        Assert.StartsWith("Error:", res, StringComparison.Ordinal);
        Assert.Contains("signature", res, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StructuredToolCallRenderer_VerbosePanelShowsErrorForFailedAttachmentFacts()
    {
        var stdout = new TestConsole();
        stdout.Profile.Width = 100;
        var renderer = new StructuredToolCallRenderer(stdout, ToolDisplayMode.Verbose, raw: false);
        var update = new ToolCallUpdate
        {
            CallId = "c1",
            Name = AttachmentTools.InspectAttachmentToolName,
            Arguments = new Dictionary<string, object?> { ["path"] = "docs/bad.png" },
            Result = "Error: bad signature",
        };
        AttachmentRenderFactsStore.Attach(update, new AttachmentRenderFacts("docs/bad.png", "image/png", 0, Failed: true));

        renderer.Finished(update);
        Assert.Contains("error", stdout.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("✓ ok", stdout.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentFactory_StartupDetailLookupOmitsInspectAttachmentWhenListHadNoMedia()
    {
        var ct = TestContext.Current.CancellationToken;
        var (sessions, options) = CreateManager(readOnly: true);
        using var disposeSessions = sessions;
        var active = await sessions.LoadOrCreateAsync(ct);

        // List entry omits Media (like Ollama /api/tags); detail entry proves text-only (like /api/show).
        var listOnly = new ProviderModelInfo("gpt-vision-pdf") { Type = "chat" };
        var detailTextOnly = new ProviderModelInfo("gpt-vision-pdf")
        {
            Type = "chat",
            Media = new ProviderMediaCapabilities(SupportsVision: false),
        };
        var catalog = new SplitListDetailCatalog(listOnly, detailTextOnly);
        var ui = new ConsoleUi { RenderConsole = new TestConsole(), MarkdownMode = MarkdownMode.Raw };
        await using var factory = new AgentFactory(
            options,
            ui,
            new EnvironmentDigest((_, _, _, _) => null),
            modelId => new NoopChatClient(modelId),
            modelCatalog: catalog)
        {
            SessionManager = sessions,
            SubAgentOriginSessionProvider = () => active,
        };

        await factory.CreateAsync(active.Session, ct);
        Assert.DoesNotContain(factory.CurrentAgentOptions!.CustomTools, t => t.Name == AttachmentTools.InspectAttachmentToolName);
    }

    private sealed class SplitListDetailCatalog(ProviderModelInfo listModel, ProviderModelInfo detailModel) : IModelCatalog
    {
        public (string Provider, string? Model) ParseProviderAndModel(string? modelOverride) => ("ollama-local", listModel.Id);
        public bool CanList(string? provider) => string.Equals(provider, "ollama-local", StringComparison.OrdinalIgnoreCase);
        public bool IsConfigured(string? provider) => CanList(provider);
        public string? GetDefaultModel(string? provider) => listModel.Id;
        public string? DescribeEndpoint(string? provider) => "http://test";
        public Task<IReadOnlyList<ProviderModelInfo>> ListAsync(string? provider, bool refresh, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderModelInfo>>([listModel]);
        public Task<ProviderModelInfo?> GetAsync(string? provider, string modelId, bool refresh, CancellationToken ct) =>
            Task.FromResult<ProviderModelInfo?>(detailModel);
        public ReasoningCheck CheckReasoning(string? provider, ProviderModelInfo model, ReasoningEffort? requested) =>
            new(ReasoningCheckKind.Unknown, null, []);
        public CopilotEndpointKind? GetCopilotEndpointKind(string? provider, string modelId) => null;
    }

    private sealed class InspectingChatClient : IChatClient
    {
        public int CallCount { get; private set; }
        public bool SawSyntheticImageOnSecondCall { get; private set; }

        public ChatClientMetadata Metadata { get; } = new("fake");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            CallCount++;
            var list = messages.ToList();
            if (CallCount == 1)
            {
                yield return new ChatResponseUpdate(
                    ChatRole.Assistant,
                    [new FunctionCallContent("c1", AttachmentTools.InspectAttachmentToolName, new Dictionary<string, object?> { ["path"] = "docs/ui.png" })])
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                };
            }
            else
            {
                SawSyntheticImageOnSecondCall = list.Any(m =>
                    ToolAttachmentInjection.IsSyntheticAttachmentMessage(m) &&
                    m.Contents.OfType<DataContent>().Any(d => d.MediaType == "image/png"));
                yield return new ChatResponseUpdate(ChatRole.Assistant, "Looks great!")
                {
                    FinishReason = ChatFinishReason.Stop,
                };
            }
            await Task.CompletedTask;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class NoopChatClient(string? modelId) : IChatClient
    {
        public ChatClientMetadata Metadata { get; } = new("ollama-local", defaultModelId: modelId);
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok") { FinishReason = ChatFinishReason.Stop };
            await Task.CompletedTask;
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ScriptedMediaCatalog(IReadOnlyList<ProviderModelInfo> models) : IModelCatalog
    {
        public (string Provider, string? Model) ParseProviderAndModel(string? modelOverride)
        {
            if (string.IsNullOrWhiteSpace(modelOverride))
                return ("ollama-local", models[0].Id);
            var slash = modelOverride.IndexOf('/');
            return slash >= 0
                ? (modelOverride[..slash], modelOverride[(slash + 1)..])
                : ("ollama-local", modelOverride);
        }

        public bool CanList(string? provider) => string.Equals(provider, "ollama-local", StringComparison.OrdinalIgnoreCase);
        public bool IsConfigured(string? provider) => CanList(provider);
        public string? GetDefaultModel(string? provider) => models[0].Id;
        public string? DescribeEndpoint(string? provider) => "http://test";
        public Task<IReadOnlyList<ProviderModelInfo>> ListAsync(string? provider, bool refresh, CancellationToken ct) =>
            Task.FromResult(models);
        public Task<ProviderModelInfo?> GetAsync(string? provider, string modelId, bool refresh, CancellationToken ct) =>
            Task.FromResult(models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase)));
        public ReasoningCheck CheckReasoning(string? provider, ProviderModelInfo model, ReasoningEffort? requested) =>
            new(ReasoningCheckKind.Unknown, null, []);
        public CopilotEndpointKind? GetCopilotEndpointKind(string? provider, string modelId) =>
            null;
    }
}
