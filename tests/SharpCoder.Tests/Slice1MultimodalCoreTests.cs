using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;
using SharpCoder.Tools;

namespace SharpCoder.Tests;

public class Slice1MultimodalCoreTests
{
    private static readonly byte[] ValidPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] ValidPdf = "%PDF-1.7\nbody"u8.ToArray();

    [Fact]
    public void ImageAttachmentValidation_InfersSupportedExtensionsAndExposesImmutableList()
    {
        Assert.Equal("image/png", ImageAttachmentValidation.InferMediaType("shot.PNG"));
        Assert.Equal("image/jpeg", ImageAttachmentValidation.InferMediaType("a.jpg"));
        Assert.Equal("image/jpeg", ImageAttachmentValidation.InferMediaType("a.JPEG"));
        Assert.Equal("image/gif", ImageAttachmentValidation.InferMediaType("anim.gif"));
        Assert.Equal("image/webp", ImageAttachmentValidation.InferMediaType("photo.webp"));
        Assert.Equal("image/heic", ImageAttachmentValidation.InferMediaType("iphone.heic"));
        Assert.Equal("image/heif", ImageAttachmentValidation.InferMediaType("iphone.HEIF"));
        Assert.Null(ImageAttachmentValidation.InferMediaType("iphone.heic", includeHeif: false));
        Assert.Null(ImageAttachmentValidation.InferMediaType("iphone.heif", includeHeif: false));
        Assert.Equal("application/pdf", ImageAttachmentValidation.InferMediaType("spec.pdf"));
        Assert.Null(ImageAttachmentValidation.InferMediaType("clip.mp3"));
        Assert.Null(ImageAttachmentValidation.InferMediaType("video.mp4"));
        Assert.Null(ImageAttachmentValidation.InferMediaType("noext"));
        Assert.Throws<NotSupportedException>(() => ((IList<string>)ImageAttachmentValidation.SupportedExtensions).Add(".bmp"));
    }

    [Fact]
    public void ImageAttachmentValidation_ValidatesMagicBytesIncludingHeifBoxAndBrands()
    {
        Assert.True(ImageAttachmentValidation.HasValidSignature(ValidPng, "image/png"));
        Assert.True(ImageAttachmentValidation.HasValidSignature([0xFF, 0xD8, 0xFF, 0xE0], "image/jpeg"));
        Assert.True(ImageAttachmentValidation.HasValidSignature("GIF89a"u8, "image/gif"));
        Assert.True(ImageAttachmentValidation.HasValidSignature("GIF87a"u8, "image/gif"));
        Assert.True(ImageAttachmentValidation.HasValidSignature("RIFF\0\0\0\0WEBP"u8, "image/webp"));
        Assert.True(ImageAttachmentValidation.HasValidSignature(ValidPdf, "application/pdf"));

        // Valid 16-byte ftyp boxes
        byte[] heicMajor = [0x00, 0x00, 0x00, 0x10, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c', 0, 0, 0, 0];
        byte[] mif1WithHeicCompat =
        [
            0x00, 0x00, 0x00, 0x18,
            (byte)'f', (byte)'t', (byte)'y', (byte)'p',
            (byte)'m', (byte)'i', (byte)'f', (byte)'1',
            0, 0, 0, 0,
            (byte)'m', (byte)'i', (byte)'f', (byte)'1',
            (byte)'h', (byte)'e', (byte)'i', (byte)'c',
        ];
        byte[] bareMif1 = [0x00, 0x00, 0x00, 0x10, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'i', (byte)'f', (byte)'1', 0, 0, 0, 0];
        byte[] truncatedHeic = [0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c'];

        Assert.True(ImageAttachmentValidation.HasValidSignature(heicMajor, "image/heic"));
        Assert.True(ImageAttachmentValidation.HasValidSignature(mif1WithHeicCompat, "image/heic"));
        Assert.False(ImageAttachmentValidation.HasValidSignature(bareMif1, "image/heic"));
        Assert.True(ImageAttachmentValidation.HasValidSignature(bareMif1, "image/heif"));
        Assert.False(ImageAttachmentValidation.HasValidSignature(truncatedHeic, "image/heic"));

        // Mismatched / truncated / empty
        Assert.False(ImageAttachmentValidation.HasValidSignature([], "image/png"));
        Assert.False(ImageAttachmentValidation.HasValidSignature("not a png"u8, "image/png"));
        Assert.False(ImageAttachmentValidation.HasValidSignature(ValidPdf, "image/png"));
        Assert.False(ImageAttachmentValidation.HasValidSignature([0x89, 0x50, 0x4E, 0x47], "image/png"));
        Assert.False(ImageAttachmentValidation.HasValidSignature("RIFF\0\0\0\0WAVE"u8, "image/webp"));
        Assert.False(ImageAttachmentValidation.HasValidSignature("hello"u8, "application/pdf"));
        Assert.False(ImageAttachmentValidation.HasValidSignature(ValidPdf, "audio/wav"));
    }

    [Fact]
    public void ImageAttachmentValidation_SanitizesLeafDisplayNamesAndRelativeOffloadPaths()
    {
        Assert.Equal("ui.png", ImageAttachmentValidation.SanitizeDisplayName("docs/ui\u001b.png"));
        Assert.Equal("report.pdf", ImageAttachmentValidation.SanitizeDisplayName(@"C:\Users\alice\Desktop\report.pdf"));
        Assert.Equal("clean1.png", ImageAttachmentValidation.SanitizeDisplayName("dir/\u202Eclean[1]'\u2028.png"));
        Assert.Null(ImageAttachmentValidation.SanitizeDisplayName("   \u202E[]'\"` "));

        Assert.Equal("artifacts/attachments/0001-ui.png", ImageAttachmentValidation.SanitizeOffloadPath("artifacts/attachments/0001-ui.png"));
        Assert.Equal("artifacts/attachments/0001-ui.png", ImageAttachmentValidation.SanitizeOffloadPath(@"artifacts\attachments\0001-ui.png"));
        Assert.Null(ImageAttachmentValidation.SanitizeOffloadPath("/etc/passwd"));
        Assert.Null(ImageAttachmentValidation.SanitizeOffloadPath(@"C:\temp\a.png"));
        Assert.Null(ImageAttachmentValidation.SanitizeOffloadPath("../escape.png"));
        Assert.Null(ImageAttachmentValidation.SanitizeOffloadPath("artifacts/a[b].png"));
        Assert.Null(ImageAttachmentValidation.SanitizeOffloadPath("artifacts/\u202Ea.png"));
    }

    [Fact]
    public void UsageEstimator_ScalesLargePdfTokensCapsUpperBoundAndTrimsMime()
    {
        var smallPdf = new DataContent(new byte[100], "application/pdf");
        Assert.Equal(AgentSession.ImageTokenEstimate, UsageEstimator.EstimateAttachmentTokens(smallPdf));

        var paddedPdf = new DataContent(new byte[2_000_000], "  APPLICATION/PDF  ");
        Assert.True(UsageEstimator.IsImageOrPdf(paddedPdf));
        Assert.Equal(10_000L, UsageEstimator.EstimateAttachmentTokens(paddedPdf));

        var massivePdf = new DataContent(new byte[60_000_000], "application/pdf");
        Assert.Equal(UsageEstimator.MaxPdfTokenEstimate, UsageEstimator.EstimateAttachmentTokens(massivePdf));

        var image = new DataContent(new byte[2_000_000], "image/png");
        Assert.Equal(AgentSession.ImageTokenEstimate, UsageEstimator.EstimateAttachmentTokens(image));

        var session = AgentSession.Create();
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, [paddedPdf]));
        Assert.Equal(10_000L, session.EstimatedContextTokens);
    }

    [Fact]
    public async Task BuildUserMessage_PreservesSanitizedLeafDataContentName()
    {
        var ct = TestContext.Current.CancellationToken;
        var captured = new List<ChatMessage>();
        var client = new CapturingClient(captured);
        await using var agent = new CodingAgent(client, new AgentOptions { EnableBash = false, EnableFileOps = false });

        var images = new List<ImageAttachment>
        {
            new() { Data = ValidPng, MediaType = "image/png", Name = "/secret/local/docs/ui\u001b\u202E.png" }
        };

        var result = await agent.ExecuteAsync("inspect", images, ct);
        Assert.Equal("Success", result.Status);
        var dc = captured.SelectMany(m => m.Contents.OfType<DataContent>()).Single();
        Assert.Equal("ui.png", dc.Name);
    }

    [Fact]
    public async Task ContextCompactor_ElideAttachment_RunsAfterCheckpointWithDetachedCopyAndFormatsStub()
    {
        var ct = TestContext.Current.CancellationToken;
        var events = new List<string>();
        var originalPng = new DataContent(ValidPng.ToArray(), "image/png") { Name = "ui.png" };
        var compactor = new ContextCompactor(new FixedSummaryClient("summary"));
        var options = new AgentOptions
        {
            MaxContextTokens = 4_000,
            CompactionThreshold = 0.8,
            CompactionRetainTokens = 200,
            CompactionRetainRecent = 1,
            EnableToolResultElision = true,
            OnCompactionCheckpointAsync = (cp, _) =>
            {
                events.Add($"checkpoint:{cp.Phase}:{cp.Reason}");
                return ValueTask.CompletedTask;
            },
            OnElideAttachmentAsync = (dc, _) =>
            {
                Assert.NotSame(originalPng, dc);
                events.Add($"offload:{dc.Name}");
                return ValueTask.FromResult<string?>("artifacts/attachments/0001-ui.png");
            }
        };

        var session = AgentSession.Create();
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, [new TextContent("look at this"), originalPng]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "saw it"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, [new TextContent("pdf"), new DataContent(ValidPdf, "application/pdf") { Name = "spec.pdf" }]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "noted"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, [new TextContent("third"), new DataContent(ValidPng, "image/png") { Name = "third.png" }]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "got it"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "latest short question"));

        var compacted = await compactor.CompactIfNeededAsync(session, options, ct);
        Assert.True(compacted);
        Assert.Equal("checkpoint:Before:Elision", events[0]);
        Assert.Contains("offload:ui.png", events);
        Assert.Equal("checkpoint:After:Elision", events[^1]);

        var stubs = session.MessageHistory
            .SelectMany(m => m.Contents.OfType<TextContent>())
            .Select(t => t.Text)
            .ToList();
        Assert.Contains(stubs, s => s.Contains("[image/png attachment 'ui.png' moved to 'artifacts/attachments/0001-ui.png'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ContextCompactor_BoundedSummaryFallback_DoesNotCallHookOnRejectedElisionAndPreservesPaths()
    {
        var ct = TestContext.Current.CancellationToken;
        var summaryCalls = 0;
        var offloadCalls = 0;
        var compactor = new ContextCompactor(new CountingSummaryClient("short summary", () => summaryCalls++));
        var options = new AgentOptions
        {
            MaxContextTokens = 4_000,
            CompactionThreshold = 0.8,
            CompactionRetainTokens = 200,
            CompactionRetainRecent = 1,
            EnableToolResultElision = true,
            OnElideAttachmentAsync = (dc, _) =>
            {
                offloadCalls++;
                return ValueTask.FromResult<string?>($"artifacts/attachments/000{offloadCalls}-{dc.Name}");
            }
        };

        // Large text history so elision of one PDF alone does NOT drop below threshold / 2,
        // forcing bounded summary fallback — AND a large PDF must NOT trigger multi-chunk summary calls!
        var bigPdf = new byte[2_000_000];
        ValidPdf.CopyTo(bigPdf, 0);
        var session = AgentSession.Create();
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, [new TextContent(new string('a', 6_000)), new DataContent(bigPdf, "application/pdf") { Name = "spec.pdf" }]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, new string('b', 6_000)));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "tail"));

        var compacted = await compactor.CompactIfNeededAsync(session, options, ct);
        Assert.True(compacted);
        Assert.Equal(1, summaryCalls);
        Assert.Equal(1, offloadCalls); // Called once during summary commit, never twice!
        Assert.Contains("artifacts/attachments/0001-spec.pdf", session.MessageHistory[0].Text);
    }

    [Fact]
    public async Task ContextCompactor_HookCancelsTokenAndReturnsPath_ThrowsAndLeavesHistoryUntouched()
    {
        using var cts = new CancellationTokenSource();
        var compactor = new ContextCompactor(new FixedSummaryClient("summary"));
        var options = new AgentOptions
        {
            MaxContextTokens = 4_000,
            CompactionThreshold = 0.8,
            CompactionRetainTokens = 200,
            CompactionRetainRecent = 1,
            EnableToolResultElision = true,
            OnElideAttachmentAsync = (_, _) =>
            {
                cts.Cancel();
                return ValueTask.FromResult<string?>("artifacts/attachments/0001-ui.png");
            }
        };

        var session = AgentSession.Create();
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, [new TextContent("m1"), new DataContent(ValidPng, "image/png") { Name = "ui.png" }]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "a1"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, [new TextContent("m2"), new DataContent(ValidPng, "image/png") { Name = "ui2.png" }]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "a2"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, [new TextContent("m3"), new DataContent(ValidPng, "image/png") { Name = "ui3.png" }]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "a3"));
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, "tail"));
        var originalCount = session.MessageHistory.Count;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            compactor.CompactIfNeededAsync(session, options, cts.Token));
        Assert.Equal(originalCount, session.MessageHistory.Count);
        Assert.Equal(3, session.MessageHistory.SelectMany(m => m.Contents.OfType<DataContent>()).Count());
    }

    [Fact]
    public async Task ContextCompactor_CacheFriendlyDefault_CallsOffloadHookAndProtectsUnconsumedToolAttachment()
    {
        var ct = TestContext.Current.CancellationToken;
        var offloaded = new List<string?>();
        var client = new MidLoopCompactionClient();
        var inspectTool = AIFunctionFactory.Create((string path) =>
        {
            ToolAttachmentInjection.Publish(new ImageAttachment
            {
                Data = ValidPng,
                MediaType = "image/png",
                Name = path,
            });
            return $"Loaded {path}.";
        }, "inspect_attachment");

        var options = new AgentOptions
        {
            EnableBash = false,
            EnableFileOps = false,
            ShowToolCallsInStream = true,
            MaxContextTokens = 4_000,
            CompactionThreshold = 0.7,
            CompactionRetainTokens = 200,
            CompactionRetainRecent = 1,
            CustomTools = [inspectTool],
            OnElideAttachmentAsync = (dc, _) =>
            {
                offloaded.Add(dc.Name);
                return ValueTask.FromResult<string?>($"artifacts/attachments/0001-{dc.Name}");
            }
        };

        await using var agent = new CodingAgent(client, options);
        var session = AgentSession.Create();
        // Seed prior history below the pre-turn threshold (2,000 < 2,800 tokens), so pre-turn
        // compaction does NOT run; once inspect_attachment adds new.png (+1,500 tokens -> ~3,500),
        // mid-loop cache-friendly compaction triggers right before round 2.
        session.MessageHistory.Add(new ChatMessage(ChatRole.User, [new TextContent(new string('x', 2_000)), new DataContent(ValidPng, "image/png") { Name = "old.png" }]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "prior answer"));

        AgentResult? finalResult = null;
        await foreach (var update in agent.ExecuteStreamingAsync(session, "inspect new.png", ct))
        {
            if (update.Kind == StreamingUpdateKind.Completed)
                finalResult = update.Result;
        }

        Assert.NotNull(finalResult);
        Assert.Equal("Success", finalResult.Status);

        // Request 0: normal round -> tool call
        // Request 1: cache-friendly compaction summary call -> must NOT contain new.png!
        // Request 2: normal round after compaction -> MUST contain new.png AND the offloaded path for old.png!
        Assert.Equal(3, client.RecordedRequests.Count);
        Assert.DoesNotContain(
            client.RecordedRequests[1].SelectMany(m => m.Contents.OfType<DataContent>()),
            dc => dc.Name == "new.png");
        Assert.Contains(
            client.RecordedRequests[2].SelectMany(m => m.Contents.OfType<DataContent>()),
            dc => dc.Name == "new.png");
        Assert.Equal(["old.png"], offloaded);
        Assert.Contains("artifacts/attachments/0001-old.png", session.MessageHistory[0].Text);
        Assert.Contains(session.MessageHistory, m => m.Contents.OfType<DataContent>().Any(dc => dc.Name == "new.png"));
    }

    [Fact]
    public async Task ToolAttachmentInjection_ClosesScopeAtomically_LatePublishDoesNotMutateResult()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? background = null;

        var captured = await ToolAttachmentInjection.CaptureAsync(async () =>
        {
            ToolAttachmentInjection.Publish(new ImageAttachment { Data = ValidPng, MediaType = "image/png", Name = "first.png" });
            background = Task.Run(async () =>
            {
                started.SetResult();
                await gate.Task;
                ToolAttachmentInjection.Publish(new ImageAttachment { Data = ValidPng, MediaType = "image/png", Name = "late.png" });
            });
            await started.Task;
        });

        gate.SetResult();
        await background!;

        Assert.NotNull(captured);
        var single = Assert.Single(captured);
        Assert.Equal("first.png", single.Name);
    }

    [Fact]
    public async Task ToolAttachmentInjection_InvalidMimeOrSignature_SurfacesAsToolErrorWithoutCrashingStream()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new OneShotToolCallClient();
        var badTool = AIFunctionFactory.Create((string path) =>
        {
            ToolAttachmentInjection.Publish(new ImageAttachment
            {
                Data = "not-an-image"u8.ToArray(),
                MediaType = "image/",
                Name = path,
            });
            return "should not reach";
        }, "inspect_attachment");

        await using var agent = new CodingAgent(client, new AgentOptions
        {
            EnableBash = false,
            EnableFileOps = false,
            ShowToolCallsInStream = true,
            CustomTools = [badTool],
        });

        AgentResult? completed = null;
        await foreach (var update in agent.ExecuteStreamingAsync(AgentSession.Create(), "check", ct))
        {
            if (update.Kind == StreamingUpdateKind.Completed)
                completed = update.Result;
        }

        Assert.NotNull(completed);
        Assert.Equal("Success", completed.Status);
        var req2 = client.RecordedRequests[1];
        Assert.DoesNotContain(req2, m => m.Contents.OfType<DataContent>().Any());
    }

    [Fact]
    public async Task ToolAttachmentInjection_StreamingManualLoop_InjectsSyntheticUserMessageWithMarker()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new OneShotToolCallClient();
        var inspectTool = AIFunctionFactory.Create((string path) =>
        {
            ToolAttachmentInjection.Publish(new ImageAttachment
            {
                Data = ValidPng,
                MediaType = "image/png",
                Name = path
            });
            return $"Loaded {path}.";
        }, "inspect_attachment");

        await using var agent = new CodingAgent(client, new AgentOptions
        {
            EnableBash = false,
            EnableFileOps = false,
            ShowToolCallsInStream = true,
            CustomTools = [inspectTool]
        });

        var session = AgentSession.Create();
        AgentResult? finalResult = null;
        await foreach (var update in agent.ExecuteStreamingAsync(session, "check docs/ui.png", ct))
        {
            if (update.Kind == StreamingUpdateKind.Completed)
                finalResult = update.Result;
        }

        Assert.NotNull(finalResult);
        Assert.Equal("Success", finalResult.Status);
        Assert.Equal(2, client.RecordedRequests.Count);
        var req2 = client.RecordedRequests[1];
        var toolIdx = req2.FindIndex(m => m.Role == ChatRole.Tool);
        var synthetic = req2[toolIdx + 1];
        Assert.Equal(ChatRole.User, synthetic.Role);
        Assert.True(ToolAttachmentInjection.IsSyntheticAttachmentMessage(synthetic));
        var dc = synthetic.Contents.OfType<DataContent>().Single();
        Assert.Equal("image/png", dc.MediaType);
        Assert.Equal("ui.png", dc.Name);
        Assert.Contains(session.MessageHistory, m => ToolAttachmentInjection.IsSyntheticAttachmentMessage(m));
    }

    [Fact]
    public async Task ToolAttachmentInjection_SdkLoop_AlignsZeroSlotToolRunAndPopulatesAgentResultMessages()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new ZeroSlotThenToolCallClient();
        var inspectTool = AIFunctionFactory.Create((string path) =>
        {
            ToolAttachmentInjection.Publish(new ImageAttachment
            {
                Data = ValidPng,
                MediaType = "image/png",
                Name = path
            });
            return $"Loaded {path}.";
        }, "inspect_attachment");

        await using var agent = new CodingAgent(client, new AgentOptions
        {
            EnableBash = false,
            EnableFileOps = false,
            CustomTools = [inspectTool]
        });

        var session = AgentSession.Create();
        var result = await agent.ExecuteAsync(session, "check docs/ui.png", ct);
        Assert.Equal("Success", result.Status);

        // Both session history and AgentResult.Messages must place the synthetic attachment AFTER
        // the real FunctionResultContent tool message, never before it after the zero-slot tool message.
        foreach (var list in new[] { session.MessageHistory.ToList(), result.Messages.ToList() })
        {
            var realToolIdx = list.FindIndex(m => m.Role == ChatRole.Tool && m.Contents.OfType<FunctionResultContent>().Any());
            var syntheticIdx = list.FindIndex(m => ToolAttachmentInjection.IsSyntheticAttachmentMessage(m));
            Assert.True(realToolIdx >= 0);
            Assert.Equal(realToolIdx + 1, syntheticIdx);
            var dc = list[syntheticIdx].Contents.OfType<DataContent>().Single();
            Assert.Equal("ui.png", dc.Name);
        }
    }

    private sealed class CapturingClient(List<ChatMessage> captured) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            captured.AddRange(messages);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            captured.AddRange(messages);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class FixedSummaryClient(string summary) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, summary)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, summary);
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class CountingSummaryClient(string summary, Action onCall) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            onCall();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, summary)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            onCall();
            yield return new ChatResponseUpdate(ChatRole.Assistant, summary);
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class OneShotToolCallClient : IChatClient
    {
        private int _calls;
        public List<List<ChatMessage>> RecordedRequests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            RecordedRequests.Add(messages.ToList());
            if (_calls++ == 0)
            {
                var fc = new FunctionCallContent("call-1", "inspect_attachment",
                    new Dictionary<string, object?> { ["path"] = "docs/ui.png" });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [fc])));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "looks great")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var msg in resp.Messages)
                yield return new ChatResponseUpdate(msg.Role, msg.Contents);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ZeroSlotThenToolCallClient : IChatClient
    {
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (_calls++ == 0)
            {
                var textOnlyTool = new ChatMessage(ChatRole.Tool, "ambient tool note");
                var fc = new FunctionCallContent("call-1", "inspect_attachment",
                    new Dictionary<string, object?> { ["path"] = "docs/ui.png" });
                return Task.FromResult(new ChatResponse([textOnlyTool, new ChatMessage(ChatRole.Assistant, [fc])]));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var msg in resp.Messages)
                yield return new ChatResponseUpdate(msg.Role, msg.Contents);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class MidLoopCompactionClient : IChatClient
    {
        private int _calls;
        public List<List<ChatMessage>> RecordedRequests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            RecordedRequests.Add(messages.ToList());
            var call = _calls++;
            if (call == 0)
            {
                var fc = new FunctionCallContent("call-1", "inspect_attachment",
                    new Dictionary<string, object?> { ["path"] = "new.png" });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [fc])));
            }

            if (call == 1)
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "compacted summary text")));

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "inspected new.png successfully")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var msg in resp.Messages)
                yield return new ChatResponseUpdate(msg.Role, msg.Contents);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}

[Collection("ImageLoader")]
public class Slice1ImageLoaderSignatureTests
{
    [Fact]
    public async Task ImageLoader_RejectsCorruptFilesAndHeicOnBothSingleAndDualRoot()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempRoot = Path.Combine(Path.GetTempPath(), "SharpCoderSig_" + Guid.NewGuid().ToString("N"));
        var primary = Path.Combine(tempRoot, "primary");
        var extra = Path.Combine(tempRoot, "extra");
        Directory.CreateDirectory(primary);
        Directory.CreateDirectory(extra);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(primary, "fake.png"), "not actually a png", ct);
            await File.WriteAllTextAsync(Path.Combine(extra, "fake2.pdf"), "not actually a pdf", ct);
            await File.WriteAllBytesAsync(Path.Combine(primary, "photo.heic"), [0, 0, 0, 16, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c', 0, 0, 0, 0], ct);

            var r1 = await ImageLoader.LoadAsync(primary, ["fake.png"], ct);
            Assert.False(r1.Success);
            Assert.Contains("signature", r1.Error!, StringComparison.OrdinalIgnoreCase);

            var r2 = await ImageLoader.LoadAsync(primary, ["fake2.pdf"], extra, ct);
            Assert.False(r2.Success);
            Assert.Contains("signature", r2.Error!, StringComparison.OrdinalIgnoreCase);

            var r3 = await ImageLoader.LoadAsync(primary, ["photo.heic"], ct);
            Assert.False(r3.Success);
            Assert.Contains("Unsupported", r3.Error!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }
}
