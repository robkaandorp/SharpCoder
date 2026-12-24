using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder.Providers;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public sealed class Slice3AttachmentUxTests : IDisposable
{
    private static readonly byte[] ValidPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02];
    private static readonly byte[] ValidJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
    private static readonly byte[] ValidGif = [(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a', 0x01];
    private static readonly byte[] ValidPdf = "%PDF-1.7\nhello"u8.ToArray();
    private static readonly byte[] ValidHeic =
    [
        0x00, 0x00, 0x00, 0x10,
        (byte)'f', (byte)'t', (byte)'y', (byte)'p',
        (byte)'h', (byte)'e', (byte)'i', (byte)'c',
        0, 0, 0, 0,
    ];

    private static readonly ProviderModelInfo VisionAndPdfModel = new(Id: "gpt-vision-pdf")
    {
        Media = new ProviderMediaCapabilities(
            SupportsVision: true,
            SupportedMediaTypes: ["image/png", "image/jpeg", "image/webp", "application/pdf"],
            MaxPromptImages: 2,
            MaxPromptImageSizeBytes: 1024),
    };

    private static readonly ProviderModelInfo TextOnlyModel = new(Id: "llama-text")
    {
        Media = new ProviderMediaCapabilities(SupportsVision: false),
    };

    private static readonly ProviderModelInfo HeicModel = new(Id: "gemini-heic")
    {
        Media = new ProviderMediaCapabilities(
            SupportsVision: true,
            SupportedMediaTypes: ["image/png", "image/heic"]),
    };

    private readonly string _root;
    private readonly string _workDir;

    public Slice3AttachmentUxTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SharpCoderSlice3_" + Guid.NewGuid().ToString("N"));
        _workDir = Path.Combine(_root, "work");
        Directory.CreateDirectory(_workDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private string WriteTempFile(string relativePath, byte[] content)
    {
        var full = Path.Combine(_workDir, relativePath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllBytes(full, content);
        return full;
    }

    private static ConsoleUi CreateUi(out TestConsole stdout, out StringWriter stderr)
    {
        stdout = new TestConsole();
        stdout.Profile.Width = 140;
        stderr = new StringWriter();
        return new ConsoleUi
        {
            RenderConsole = stdout,
            StatusErrorWriter = stderr,
            MarkdownMode = MarkdownMode.Raw,
        };
    }

    private static ConsoleUi CreateUi(out TestConsole stdout) => CreateUi(out stdout, out _);

    // ------------------------------------------------------------------ CliOptions

    [Fact]
    public void CliOptions_ParsesRepeatableAttachAndAssignedSyntax()
    {
        var options = CliOptions.Parse([
            "run",
            "--attach", "a.png",
            "--attach=docs/spec.pdf",
            "Inspect these",
        ]);

        Assert.NotNull(options);
        Assert.Equal(["a.png", "docs/spec.pdf"], options.Attachments);
        Assert.Equal("Inspect these", options.Task);
    }

    [Fact]
    public void CliOptions_RejectsBlankControlCharAndExcessAttachFlags()
    {
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(["--attach", "   ", "run", "hi"]));
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(["--attach=a\u001b[31m.png", "run", "hi"]));

        var tooMany = new List<string>();
        for (var i = 0; i < ImageAttachmentValidation.MaxAttachmentCount + 1; i++)
        {
            tooMany.Add("--attach");
            tooMany.Add($"img{i}.png");
        }
        tooMany.Add("go");
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(tooMany.ToArray()));
    }

    [Fact]
    public void CliOptions_HelpText_DocumentsAttachFlag()
    {
        Assert.Contains("--attach <path>", CliOptions.HelpText, StringComparison.Ordinal);
        Assert.Contains("--attach=<path>", CliOptions.HelpText, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ AttachmentInputLoader

    [Fact]
    public void TryLoadFile_ValidatesMediaSignatureExtensionAndDirectory()
    {
        WriteTempFile("ok.png", ValidPng);
        WriteTempFile("spec.pdf", ValidPdf);
        WriteTempFile("photo.heic", ValidHeic);
        WriteTempFile("fake.png", "not actually a png"u8.ToArray());
        WriteTempFile("notes.txt", "hello"u8.ToArray());
        WriteTempFile("empty.png", []);
        Directory.CreateDirectory(Path.Combine(_workDir, "folder.png"));

        Assert.True(AttachmentInputLoader.TryLoadFile("ok.png", _workDir, out var png, out _));
        Assert.Equal("image/png", png!.MediaType);
        Assert.Equal("ok.png", png.DisplayName);

        Assert.True(AttachmentInputLoader.TryLoadFile("spec.pdf", _workDir, out var pdf, out _));
        Assert.True(pdf!.IsPdf);
        Assert.Equal("application/pdf", pdf.MediaType);

        Assert.True(AttachmentInputLoader.TryLoadFile("photo.heic", _workDir, out var heic, out _));
        Assert.Equal("image/heic", heic!.MediaType);

        Assert.False(AttachmentInputLoader.TryLoadFile("fake.png", _workDir, out _, out var badSig));
        Assert.Contains("signature", badSig, StringComparison.OrdinalIgnoreCase);

        Assert.False(AttachmentInputLoader.TryLoadFile("notes.txt", _workDir, out _, out var badExt));
        Assert.Contains("Unsupported", badExt, StringComparison.OrdinalIgnoreCase);

        Assert.False(AttachmentInputLoader.TryLoadFile("empty.png", _workDir, out _, out var emptyErr));
        Assert.Contains("empty", emptyErr, StringComparison.OrdinalIgnoreCase);

        Assert.False(AttachmentInputLoader.TryLoadFile("folder.png", _workDir, out _, out var dirErr));
        Assert.Contains("directory", dirErr, StringComparison.OrdinalIgnoreCase);

        Assert.False(AttachmentInputLoader.TryLoadFile("missing.png", _workDir, out _, out var missingErr));
        Assert.Contains("not found", missingErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EvaluateCompatibility_EnforcesPdfFailClosedUnknownImageWarnAndModelLimits()
    {
        var png1 = new StagedAttachment(new ImageAttachment { Data = ValidPng, MediaType = "image/png", Name = "a.png" }, "/a.png", ValidPng.Length);
        var png2 = new StagedAttachment(new ImageAttachment { Data = ValidPng, MediaType = "image/png", Name = "b.png" }, "/b.png", ValidPng.Length);
        var png3 = new StagedAttachment(new ImageAttachment { Data = ValidPng, MediaType = "image/png", Name = "c.png" }, "/c.png", ValidPng.Length);
        var bigPng = new StagedAttachment(new ImageAttachment { Data = new byte[2048], MediaType = "image/png", Name = "big.png" }, "/big.png", 2048);
        var gif = new StagedAttachment(new ImageAttachment { Data = ValidGif, MediaType = "image/gif", Name = "anim.gif" }, "/anim.gif", ValidGif.Length);
        var pdf = new StagedAttachment(new ImageAttachment { Data = ValidPdf, MediaType = "application/pdf", Name = "spec.pdf" }, "/spec.pdf", ValidPdf.Length);
        var heic = new StagedAttachment(new ImageAttachment { Data = ValidHeic, MediaType = "image/heic", Name = "pic.heic" }, "/pic.heic", ValidHeic.Length);

        // Unknown catalog: PDF and HEIC fail closed; standard PNG warns and allows.
        var unknownPdf = AttachmentInputLoader.EvaluateCompatibility([pdf], modelInfo: null, "unknown/m");
        Assert.False(unknownPdf.IsAllowed);
        Assert.Single(unknownPdf.Incompatible);

        var unknownHeic = AttachmentInputLoader.EvaluateCompatibility([heic], modelInfo: null, "unknown/m");
        Assert.False(unknownHeic.IsAllowed);

        var unknownPng = AttachmentInputLoader.EvaluateCompatibility([png1], modelInfo: null, "unknown/m");
        Assert.True(unknownPng.IsAllowed);
        Assert.Single(unknownPng.Warnings);

        // Text-only model blocks standard image.
        var textOnly = AttachmentInputLoader.EvaluateCompatibility([png1], TextOnlyModel, "ollama/llama-text");
        Assert.False(textOnly.IsAllowed);
        Assert.Single(textOnly.Incompatible);

        // GIF excluded by SupportedMediaTypes.
        var gifReport = AttachmentInputLoader.EvaluateCompatibility([gif], VisionAndPdfModel, "copilot/gpt-vision-pdf");
        Assert.False(gifReport.IsAllowed);

        // PDF allowed when explicitly advertised.
        var pdfOk = AttachmentInputLoader.EvaluateCompatibility([pdf, png1], VisionAndPdfModel, "copilot/gpt-vision-pdf");
        Assert.True(pdfOk.IsAllowed);
        Assert.Empty(pdfOk.Warnings);

        // HEIC allowed only when explicitly advertised.
        Assert.False(AttachmentInputLoader.EvaluateCompatibility([heic], VisionAndPdfModel, "copilot/gpt-vision-pdf").IsAllowed);
        Assert.True(AttachmentInputLoader.EvaluateCompatibility([heic], HeicModel, "copilot/gemini-heic").IsAllowed);

        // Per-model MaxPromptImages and MaxPromptImageSizeBytes.
        var tooManyImages = AttachmentInputLoader.EvaluateCompatibility([png1, png2, png3], VisionAndPdfModel, "copilot/gpt-vision-pdf");
        Assert.False(tooManyImages.IsAllowed);
        Assert.Contains(tooManyImages.Errors, e => e.Contains("at most 2", StringComparison.OrdinalIgnoreCase));

        var tooBigImage = AttachmentInputLoader.EvaluateCompatibility([bigPng], VisionAndPdfModel, "copilot/gpt-vision-pdf");
        Assert.False(tooBigImage.IsAllowed);
        Assert.Contains(tooBigImage.Errors, e => e.Contains("per-image limit", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SplitCommandArguments_HandlesQuotesAndWindowsBackslashes()
    {
        var tokens = AttachmentInputLoader.SplitCommandArguments("\"C:\\my dir\\shot 1.png\" 'second file.pdf' plain.jpg");
        Assert.Equal(["C:\\my dir\\shot 1.png", "second file.pdf", "plain.jpg"], tokens);
    }

    // ------------------------------------------------------------------ PromptAttachmentParser

    [Fact]
    public void PromptAttachmentParser_IgnoresEmailsCodeTokensAndBackticks()
    {
        var prompt = "Email user@example.com or a@b.png, check @types/node and @override, ignore `@missing.png`.";
        var result = PromptAttachmentParser.Parse(prompt, _workDir);

        Assert.True(result.Succeeded);
        Assert.Empty(result.Attachments);
        Assert.Equal(prompt, result.PromptText);
    }

    [Fact]
    public void PromptAttachmentParser_IgnoresFencedCodeBlocks()
    {
        var prompt = "Example:\n```\n@missing.png\n```\nDone.";
        var result = PromptAttachmentParser.Parse(prompt, _workDir);

        Assert.True(result.Succeeded);
        Assert.Empty(result.Attachments);
        Assert.Equal(prompt, result.PromptText);
    }

    [Fact]
    public void PromptAttachmentParser_ParsesUnquotedQuotedPunctuationAndDeduplicates()
    {
        WriteTempFile("ui.png", ValidPng);
        WriteTempFile("my dir/spec doc.pdf", ValidPdf);

        var prompt = "Compare @ui.png, @\"my dir/spec doc.pdf\". Also re-check @ui.png!";
        var result = PromptAttachmentParser.Parse(prompt, _workDir);

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Attachments.Count);
        Assert.Equal("ui.png", result.Attachments[0].DisplayName);
        Assert.Equal("spec doc.pdf", result.Attachments[1].DisplayName);
        Assert.Equal("Compare ui.png, spec doc.pdf. Also re-check ui.png!", result.PromptText);
    }

    [Fact]
    public void PromptAttachmentParser_SupportsSingleQuotedPathsAndEscapedApostrophes()
    {
        WriteTempFile("my dir/SharpCoder_Cli 2026-12-24.png", ValidPng);
        WriteTempFile("O'Brien.png", ValidPng);

        var singleQuoted = PromptAttachmentParser.Parse(
            "Describe @'my dir/SharpCoder_Cli 2026-12-24.png'.", _workDir);
        Assert.True(singleQuoted.Succeeded);
        Assert.Single(singleQuoted.Attachments);
        Assert.Equal("SharpCoder_Cli 2026-12-24.png", singleQuoted.Attachments[0].DisplayName);
        Assert.Equal("Describe SharpCoder_Cli 2026-12-24.png.", singleQuoted.PromptText);

        // PowerShell-style doubled apostrophe inside @'...' (SanitizeDisplayName strips ' for stub safety)
        var doubledApostrophe = PromptAttachmentParser.Parse("Check @'O''Brien.png'", _workDir);
        Assert.True(doubledApostrophe.Succeeded);
        Assert.Single(doubledApostrophe.Attachments);
        Assert.EndsWith("O'Brien.png", doubledApostrophe.Attachments[0].SourcePath, StringComparison.Ordinal);
        Assert.Equal("OBrien.png", doubledApostrophe.Attachments[0].DisplayName);
        Assert.Equal("Check OBrien.png", doubledApostrophe.PromptText);

        // Backslash-escaped apostrophe inside @'...'
        var escapedApostrophe = PromptAttachmentParser.Parse("Check @'O\\'Brien.png'", _workDir);
        Assert.True(escapedApostrophe.Succeeded);
        Assert.Single(escapedApostrophe.Attachments);
        Assert.EndsWith("O'Brien.png", escapedApostrophe.Attachments[0].SourcePath, StringComparison.Ordinal);
        Assert.Equal("OBrien.png", escapedApostrophe.Attachments[0].DisplayName);

        // Unclosed single quote leaves text untouched.
        var unclosed = PromptAttachmentParser.Parse("Check @'unclosed.png", _workDir);
        Assert.True(unclosed.Succeeded);
        Assert.Empty(unclosed.Attachments);
        Assert.Equal("Check @'unclosed.png", unclosed.PromptText);

        // Missing single-quoted media file fails pre-flight.
        var missing = PromptAttachmentParser.Parse("Check @'my dir/missing.png'", _workDir);
        Assert.False(missing.Succeeded);
        Assert.Contains(missing.Errors, e => e.Contains("not found", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PromptAttachmentParser_FailsPreFlightForMissingMediaFile()
    {
        var result = PromptAttachmentParser.Parse("Check @does-not-exist.png please", _workDir);

        Assert.False(result.Succeeded);
        Assert.Empty(result.Attachments);
        Assert.Contains(result.Errors, e => e.Contains("not found", StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ AttachmentCommandHandler

    [Fact]
    public async Task AttachmentCommandHandler_StagesListsRemovesClearsAndWarnsOnModelSwitch()
    {
        var ct = TestContext.Current.CancellationToken;
        WriteTempFile("ui.png", ValidPng);
        WriteTempFile("my spec.pdf", ValidPdf);
        WriteTempFile("bad.png", "not-png"u8.ToArray());

        var ui = CreateUi(out var stdout, out var stderr);
        var pending = new PendingAttachments();
        var active = (Display: (string?)"copilot/gpt-vision-pdf", Info: (ProviderModelInfo?)VisionAndPdfModel);
        var handler = new AttachmentCommandHandler(ui, pending, _workDir, _ => Task.FromResult(active));

        // Atomic failure: bad.png prevents ui.png from being staged.
        await handler.HandleAsync("ui.png bad.png", ct);
        Assert.Equal(0, pending.Count);

        // Stage valid files including quoted path with spaces.
        await handler.HandleAsync("ui.png \"my spec.pdf\"", ct);
        Assert.Equal(2, pending.Count);

        // List displays filenames and sizes.
        await handler.HandleAsync("list", ct);
        Assert.Contains("ui.png", stdout.Output, StringComparison.Ordinal);
        Assert.Contains("my spec.pdf", stdout.Output, StringComparison.Ordinal);

        // Model downgrade warning keeps items staged.
        handler.WarnIfIncompatible("ollama-local/llama-text", TextOnlyModel);
        Assert.Equal(2, pending.Count);
        Assert.Contains("incompatible", stderr.ToString(), StringComparison.OrdinalIgnoreCase);

        // Remove by 1-based index and by filename.
        await handler.HandleAsync("remove 1", ct);
        Assert.Equal(1, pending.Count);
        await handler.HandleAsync("remove \"my spec.pdf\"", ct);
        Assert.Equal(0, pending.Count);

        // Clear transition resets staged items.
        await handler.HandleAsync("ui.png", ct);
        Assert.Equal(1, pending.Count);
        handler.ClearForTransition();
        Assert.Equal(0, pending.Count);
    }

    [Fact]
    public async Task AttachmentCommandHandler_RefusesPdfWhenModelUnknownAndWarnsForUnknownImage()
    {
        var ct = TestContext.Current.CancellationToken;
        WriteTempFile("ui.png", ValidPng);
        WriteTempFile("spec.pdf", ValidPdf);

        var ui = CreateUi(out var stdout, out var stderr);
        var pending = new PendingAttachments();
        var handler = new AttachmentCommandHandler(
            ui, pending, _workDir, _ => Task.FromResult(((string?)"unknown/m", (ProviderModelInfo?)null)));

        await handler.HandleAsync("spec.pdf", ct);
        Assert.Equal(0, pending.Count);
        Assert.Contains("fail-closed", stdout.Output, StringComparison.OrdinalIgnoreCase);

        await handler.HandleAsync("ui.png", ct);
        Assert.Equal(1, pending.Count);
        Assert.Contains("Could not verify vision", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ Replay, ReplHistory & Status Bar

    [Fact]
    public void SessionHistoryReplay_And_ReplHistory_SkipSyntheticToolAttachmentMessages()
    {
        var synthetic = new ChatMessage(ChatRole.User,
        [
            new TextContent("[Attachment loaded by inspect_attachment: secret.png]"),
            new DataContent(ValidPng, "image/png") { Name = "secret.png" },
        ])
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ToolAttachmentInjection.SyntheticUserMessageProperty] = true,
            },
        };

        var session = AgentSession.Create();
        session.MessageHistory.Add(new ChatMessage(ChatRole.User,
        [
            new TextContent("Review these files"),
            new DataContent(ValidPng, "image/png") { Name = "ui.png" },
            new DataContent(ValidJpeg, "image/jpeg") { Name = "diagram.webp" },
            new DataContent(ValidPdf, "application/pdf") { Name = "spec.pdf" },
        ]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "inspect_attachment")]));
        session.MessageHistory.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "loaded")]));
        session.MessageHistory.Add(synthetic);
        session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "Done reviewing."));

        var turns = SessionHistoryReplay.ExtractTurns(session.MessageHistory);
        Assert.Single(turns);
        Assert.Equal("Review these files", turns[0].UserText);
        Assert.Equal(2, turns[0].ImageCount);
        Assert.Equal(1, turns[0].PdfCount);
        Assert.Equal(["ui.png", "diagram.webp", "spec.pdf"], turns[0].AttachmentNames);

        var summary = SessionHistoryReplay.FormatAttachmentSummary(turns[0].ImageCount, turns[0].PdfCount, turns[0].AttachmentNames);
        Assert.Equal("[+2 images, +1 PDF: ui.png, diagram.webp, spec.pdf]", summary);

        var lines = SessionHistoryReplay.LayoutUserPromptLines(
            turns[0].UserText!, turns[0].ImageCount, turns[0].PdfCount, turns[0].AttachmentNames, 80);
        Assert.Contains(lines, l => l.IsDimNote && l.Text == summary);

        var history = new ReplHistory();
        history.SeedFromSession(session);
        Assert.Equal(1, history.Count);
        Assert.True(history.TryMovePrevious(string.Empty, out var latest));
        Assert.Equal("Review these files", latest);
    }

    [Fact]
    public void StatusBar_And_PlainPrompt_SurfaceStagedAttachmentCount()
    {
        var snapshot = new StatusBarSnapshot(
            Model: "copilot/gpt-vision-pdf",
            Reasoning: null,
            SessionName: "s1",
            ContextTokens: 1000,
            MaxContextTokens: 100000,
            CompactionThreshold: 0.8,
            StagedAttachments: 2);

        var rendered = InlineStatusBarFormatter.Format(snapshot, 120, ColorSystem.TrueColor);
        Assert.NotNull(rendered);
        Assert.Contains("2 attachments", rendered, StringComparison.Ordinal);

        var ui = CreateUi(out var stdout);
        ui.StagedAttachmentsProvider = () => 2;
        ui.WriteReplPrompt();
        Assert.Contains("[2 attachments]", stdout.Output, StringComparison.Ordinal);
        Assert.Equal("[2 attachments] ❯ ", ui.LastReplPromptPrefix);

        // Narrow status bar omits staged count (level >= 3), so ShowsStagedAttachments returns false.
        Assert.False(InlineStatusBarFormatter.ShowsStagedAttachments(snapshot, width: 45, ColorSystem.TrueColor));
        Assert.True(InlineStatusBarFormatter.ShowsStagedAttachments(snapshot, width: 120, ColorSystem.TrueColor));

        // InteractiveReplReader layout honors the exact prompt prefix width.
        var layout = InteractiveReplReader.LayoutVisualLines(
            new ReplInputBuffer.DisplayState("hi", 0, []),
            consoleWidth: 80,
            promptPrefix: "[2 attachments] ❯ ");
        Assert.Equal(ToolDisplayFormatters.CellWidth("[2 attachments] ❯ "), layout.CursorCol);
    }

    [Fact]
    public void TrySplitCommandArguments_PreservesApostrophesAndRejectsUnclosedQuotes()
    {
        Assert.True(AttachmentInputLoader.TrySplitCommandArguments("O'Brien.png \" leading.png\"", out var tokens, out _));
        Assert.Equal(["O'Brien.png", " leading.png"], tokens);

        Assert.False(AttachmentInputLoader.TrySplitCommandArguments("\"unclosed.png", out var bad, out var err));
        Assert.Empty(bad);
        Assert.Contains("Unclosed", err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CliOptions_AttachPreservesLiteralLeadingSpace()
    {
        var options = CliOptions.Parse(["--attach", " photo.png", "run", "look"]);
        Assert.NotNull(options);
        Assert.Equal([" photo.png"], options.Attachments);
    }

    [Fact]
    public void PromptAttachmentParser_HandlesTildeIndentedLongFencesLiteralEscapeAndExtensionlessQuotedMedia()
    {
        WriteTempFile("ui.png", ValidPng);
        WriteTempFile("rawblob", ValidPng);

        var prompt =
            "~~~\n@missing1.png\n~~~\n" +
            "  ````\n```\n@missing2.png\n````\n" +
            "Literal \\@missing3.png and @ui.png plus @\"rawblob\"";

        var result = PromptAttachmentParser.Parse(prompt, _workDir);
        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Attachments.Count);
        Assert.Equal("ui.png", result.Attachments[0].DisplayName);
        Assert.Equal("image/png", result.Attachments[1].MediaType);
        Assert.Equal("rawblob", result.Attachments[1].DisplayName);
        Assert.Contains("Literal @missing3.png", result.PromptText, StringComparison.Ordinal);
        Assert.Contains("plus rawblob", result.PromptText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AttachmentCommandHandler_DeduplicatesAlreadyStagedAndEnforcesRemainingCount()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new List<string>();
        for (var i = 0; i < ImageAttachmentValidation.MaxAttachmentCount + 1; i++)
        {
            var name = $"img{i}.png";
            WriteTempFile(name, ValidPng);
            paths.Add(name);
        }

        var ui = CreateUi(out _);
        var pending = new PendingAttachments();
        var handler = new AttachmentCommandHandler(
            ui, pending, _workDir, _ => Task.FromResult(((string?)"copilot/gpt-vision-pdf", (ProviderModelInfo?)new ProviderModelInfo("gpt-vision-pdf") { Media = new ProviderMediaCapabilities(SupportsVision: true) })));

        // Stage first 8 files.
        await handler.HandleAsync(string.Join(' ', paths.Take(8)), ct);
        Assert.Equal(8, pending.Count);

        // Re-attaching an already-staged file is a deduplicated no-op, not a limit error.
        await handler.HandleAsync("img0.png", ct);
        Assert.Equal(8, pending.Count);

        // Adding a 9th distinct file fails cleanly.
        await handler.HandleAsync(paths[8], ct);
        Assert.Equal(8, pending.Count);
    }

    [Fact]
    public void TryLoadFile_RejectsUnixFifoWithoutBlocking()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;

        var fifoPath = Path.Combine(_workDir, "pipe.png");
        var psi = new System.Diagnostics.ProcessStartInfo("mkfifo", fifoPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = System.Diagnostics.Process.Start(psi);
        Assert.NotNull(proc);
        proc.WaitForExit(5000);
        if (proc.ExitCode != 0)
            return;

        var loaded = AttachmentInputLoader.TryLoadFile(fifoPath, _workDir, out var attachment, out var err);
        Assert.False(loaded);
        Assert.Null(attachment);
        Assert.Contains("not a regular file", err, StringComparison.OrdinalIgnoreCase);
    }
}
