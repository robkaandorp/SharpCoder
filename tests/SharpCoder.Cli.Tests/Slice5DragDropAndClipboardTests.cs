using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SharpCoder.Providers;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public sealed class Slice5DragDropAndClipboardTests : IDisposable
{
    private static readonly byte[] ValidPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02];
    private static readonly byte[] ValidPdf = "%PDF-1.7\nspec"u8.ToArray();

    private static readonly ProviderModelInfo VisionAndPdfModel = new("gpt-vision-pdf")
    {
        Type = "chat",
        Media = new ProviderMediaCapabilities(
            SupportsVision: true,
            SupportedMediaTypes: ["image/png", "application/pdf"]),
    };

    private static readonly ProviderModelInfo TextOnlyModel = new("llama-text")
    {
        Type = "chat",
        Media = new ProviderMediaCapabilities(SupportsVision: false),
    };

    private readonly string _root;
    private readonly string _workDir;

    public Slice5DragDropAndClipboardTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SharpCoderSlice5_" + Guid.NewGuid().ToString("N"));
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

    private string WriteFile(string relativePath, byte[] content)
    {
        var full = Path.GetFullPath(Path.Combine(_workDir, relativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
        return full;
    }

    private static ConsoleUi CreateUi(out TestConsole stdout, out StringWriter stderr)
    {
        stdout = new TestConsole();
        stdout.Profile.Width = 120;
        stdout.Profile.Capabilities.Ansi = true;
        stdout.Profile.Capabilities.ColorSystem = ColorSystem.TrueColor;
        stderr = new StringWriter();
        return new ConsoleUi
        {
            RenderConsole = stdout,
            StatusErrorWriter = stderr,
            MarkdownMode = MarkdownMode.Raw,
        };
    }

    // ------------------------------------------------------------------ DroppedPathParser

    [Fact]
    public void DroppedPathParser_ParsesQuotedSingleQuotedEscapedAndFileUriPaths()
    {
        var img1 = WriteFile("my dir/shot 1.png", ValidPng);
        var pdf1 = WriteFile("docs/my spec.pdf", ValidPdf);
        var img2 = WriteFile("O'Brien.png", ValidPng);

        // Double-quoted + PowerShell single-quoted with doubled apostrophe.
        Assert.True(DroppedPathParser.TryParseMediaPaths(
            $"\"{img1}\"\n'O''Brien.png'", _workDir, out var batch1));
        Assert.Equal([img1, img2], batch1);

        // file:// URI with percent-encoded space.
        var fileUri = new Uri(pdf1).AbsoluteUri;
        Assert.True(DroppedPathParser.TryParseMediaPaths(fileUri, _workDir, out var batch2));
        Assert.Equal([pdf1], batch2);

        // POSIX shell-escaped space.
        if (!OperatingSystem.IsWindows())
        {
            var escaped = img1.Replace(" ", "\\ ", StringComparison.Ordinal);
            Assert.True(DroppedPathParser.TryParseMediaPaths(escaped, _workDir, out var batch3));
            Assert.Equal([img1], batch3);
        }
    }

    [Fact]
    public void DroppedPathParser_RejectsNormalTextMixedPathsMissingFilesAndControls()
    {
        var img = WriteFile("ok.png", ValidPng);
        var txt = WriteFile("notes.txt", "hello"u8.ToArray());

        Assert.False(DroppedPathParser.TryParseMediaPaths("hello world", _workDir, out _));
        Assert.False(DroppedPathParser.TryParseMediaPaths($"{img}\n{txt}", _workDir, out _));
        Assert.False(DroppedPathParser.TryParseMediaPaths("missing.png", _workDir, out _));
        Assert.False(DroppedPathParser.TryParseMediaPaths($"{img}\u001b[31m", _workDir, out _));
        Assert.False(DroppedPathParser.TryParseMediaPaths("   ", _workDir, out _));
        Assert.False(DroppedPathParser.TryParseMediaPaths("\"\\\\server\\share\\shot.png\"", _workDir, out _));
        Assert.False(DroppedPathParser.TryParseMediaPaths("//server/share/shot.png", _workDir, out _));
        Assert.False(DroppedPathParser.TryParseMediaPaths("CON.png", _workDir, out _));
    }

    [Fact]
    public void ReplInputBuffer_LeadingAtFilenamePillExpandsWithoutAtSign()
    {
        var buffer = new ReplInputBuffer();
        buffer.InsertAttachmentPill(42, "@photo.png", isPdf: false);
        Assert.Equal("[Image #1: @photo.png]", buffer.BuildDisplay().Text);
        Assert.Equal("photo.png", buffer.Expand());

        var parsed = PromptAttachmentParser.Parse(buffer.Expand(), _workDir);
        Assert.True(parsed.Succeeded);
        Assert.Empty(parsed.Attachments);
    }

    [Fact]
    public void ClipboardImageReader_ConvertDibToPng_DecodesExactPixelsAndBitfields()
    {
        // 1x1 32-bit BITMAPV4HEADER (108 bytes) BI_BITFIELDS with explicit alpha = 0x80.
        var dib = new byte[108 + 4];
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(0, 4), 108);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), -1); // top-down
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14, 2), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16, 4), 3); // BI_BITFIELDS
        // Nonstandard channel masks: R=0x000000FF, G=0x0000FF00, B=0x00FF0000, A=0xFF000000
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(40, 4), 0x0000_00FFu);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(44, 4), 0x0000_FF00u);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(48, 4), 0x00FF_0000u);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(52, 4), 0xFF00_0000u);
        // Pixel: R=0x11, G=0x22, B=0x33, A=0x80 -> little-endian 0x80332211
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(108, 4), 0x8033_2211u);

        var png = ClipboardImageReader.ConvertDibToPng(dib);
        Assert.NotNull(png);

        // Locate IDAT chunk and decompress raw scanline (filter=0, R=0x11, G=0x22, B=0x33, A=0x80).
        var idatOffset = FindChunk(png, "IDAT"u8);
        Assert.True(idatOffset > 0);
        var idatLen = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(idatOffset - 4, 4));
        using var ms = new MemoryStream(png, idatOffset + 4, idatLen);
        using var zlib = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionMode.Decompress);
        var raw = new byte[5];
        Assert.Equal(5, zlib.Read(raw, 0, 5));
        Assert.Equal([0, 0x11, 0x22, 0x33, 0x80], raw);

        // Reject unsupported overlapping masks.
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(44, 4), 0x0000_00FFu);
        Assert.Null(ClipboardImageReader.ConvertDibToPng(dib));
    }

    private static int FindChunk(byte[] png, ReadOnlySpan<byte> chunkType)
    {
        var pos = 8;
        while (pos + 8 <= png.Length)
        {
            var len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos, 4));
            if (png.AsSpan(pos + 4, 4).SequenceEqual(chunkType))
                return pos + 4;
            pos += 12 + len;
        }
        return -1;
    }

    [Fact]
    public void ConsoleReplKeySource_DecodesEscVAsAltV()
    {
        var reader = new ScriptedRawKeyReader(
        [
            new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false),
            new ConsoleKeyInfo('v', ConsoleKey.V, false, false, false),
        ]);
        var source = new ConsoleReplKeySource(reader, escapeTimeout: TimeSpan.FromMilliseconds(50));

        var evt = source.ReadNext();
        Assert.Equal(ReplKeyEventKind.Key, evt.Kind);
        Assert.Equal(ConsoleKey.V, evt.Key.Key);
        Assert.True(evt.Key.Modifiers.HasFlag(ConsoleModifiers.Alt));
    }

    private sealed class ScriptedRawKeyReader(IReadOnlyList<ConsoleKeyInfo> keys) : IRawConsoleKeyReader
    {
        private int _index;
        public bool KeyAvailable => _index < keys.Count;
        public bool WaitForKey(TimeSpan timeout) => _index < keys.Count;
        public bool TryReadKey(out ConsoleKeyInfo key)
        {
            if (_index < keys.Count)
            {
                key = keys[_index++];
                return true;
            }
            key = default;
            return false;
        }
    }

    [Fact]
    public async Task AttachmentCommandHandler_ClipboardRespectsCanUseClipboardGate()
    {
        var ct = TestContext.Current.CancellationToken;
        var ui = CreateUi(out var stdout, out _);
        var pending = new PendingAttachments();
        var handler = new AttachmentCommandHandler(
            ui,
            pending,
            _workDir,
            _ => Task.FromResult(((string?)"copilot/gpt-vision-pdf", (ProviderModelInfo?)VisionAndPdfModel)),
            _ => Task.FromResult(new ClipboardImageResult(true, ValidPng, "clip.png", null)),
            canUseClipboard: () => false);

        await handler.HandleAsync("clipboard", ct);
        Assert.Equal(0, pending.Count);
        Assert.Contains("interactive terminal", stdout.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InteractiveReplReader_HistoryRoundTripAndEditorPreserveOrReconcilePills()
    {
        var ct = TestContext.Current.CancellationToken;
        var shot = WriteFile("shot.png", ValidPng);
        var ui = CreateUi(out _, out _);
        var pending = new PendingAttachments();
        var handler = new AttachmentCommandHandler(
            ui,
            pending,
            _workDir,
            _ => Task.FromResult(((string?)"copilot/gpt-vision-pdf", (ProviderModelInfo?)VisionAndPdfModel)));
        var history = new ReplHistory();
        history.Record("earlier prompt");

        // Drop shot.png -> UpArrow (earlier prompt) -> DownArrow (restores pill!) -> Backspace space -> Backspace pill -> Enter
        var keySource = new ScriptedKeySource(
        [
            new ReplKeyEvent { Kind = ReplKeyEventKind.Paste, PasteText = shot },
            Key(ConsoleKey.UpArrow, '\0'),
            Key(ConsoleKey.DownArrow, '\0'),
            Key(ConsoleKey.Backspace, '\b'),
            Key(ConsoleKey.Backspace, '\b'),
            Key(ConsoleKey.Enter, '\r'),
        ]);

        var reader = new InteractiveReplReader(
            ui,
            keySource,
            history,
            (_, _) => Task.FromResult(new ExternalEditorLauncher.EditResult(false, string.Empty, "unused")),
            workDirectory: _workDir,
            tryStageDroppedPaths: handler.TryStagePathsAsync,
            tryPasteClipboardImage: handler.TryStageClipboardImageAsync,
            onAttachmentPillRemoved: handler.UnstageById);

        var result = await reader.ReadAsync(null, ct);
        Assert.Equal(0, pending.Count);
        Assert.Equal(string.Empty, result.Line);

        // Ctrl+E returning text without the filename unstages the pill.
        var keySource2 = new ScriptedKeySource(
        [
            new ReplKeyEvent { Kind = ReplKeyEventKind.Paste, PasteText = shot },
            Key(ConsoleKey.E, '\x05', ConsoleModifiers.Control),
            Key(ConsoleKey.Enter, '\r'),
        ]);
        var reader2 = new InteractiveReplReader(
            ui,
            keySource2,
            new ReplHistory(),
            (_, _) => Task.FromResult(new ExternalEditorLauncher.EditResult(true, "completely different prompt", null)),
            workDirectory: _workDir,
            tryStageDroppedPaths: handler.TryStagePathsAsync,
            tryPasteClipboardImage: handler.TryStageClipboardImageAsync,
            onAttachmentPillRemoved: handler.UnstageById);

        var result2 = await reader2.ReadAsync(null, ct);
        Assert.Equal(0, pending.Count);
        Assert.Equal("completely different prompt", result2.Line);
    }

    // ------------------------------------------------------------------ ReplInputBuffer pills

    [Fact]
    public void ReplInputBuffer_AttachmentPillsExpandAndFireRemovalCallbacks()
    {
        var removed = new List<long>();
        var buffer = new ReplInputBuffer { OnAttachmentTokenRemoved = id => removed.Add(id) };

        buffer.InsertText("Check ");
        buffer.InsertAttachmentPill(101, "ui.png", isPdf: false);
        buffer.InsertChar(' ');
        buffer.InsertAttachmentPill(202, "spec.pdf", isPdf: true);

        var display = buffer.BuildDisplay();
        Assert.Equal("Check [Image #1: ui.png] [PDF #1: spec.pdf]", display.Text);
        Assert.Equal(2, display.PlaceholderSpans.Count);
        Assert.Equal("Check ui.png spec.pdf", buffer.Expand());

        // Backspace removes [PDF #1: spec.pdf] atomically and unstages id 202.
        Assert.True(buffer.Backspace());
        Assert.Equal([202L], removed);
        Assert.Equal("Check ui.png ", buffer.Expand());

        // Clear removes [Image #1: ui.png] and unstages id 101.
        buffer.Clear();
        Assert.Equal([202L, 101L], removed);

        // SetPlainText / SetFromEditor do NOT fire removal callbacks.
        buffer.InsertAttachmentPill(303, "keep.png", isPdf: false);
        buffer.SetFromEditor("edited draft");
        Assert.Equal([202L, 101L], removed);
    }

    // ------------------------------------------------------------------ ClipboardImageReader

    [Fact]
    public void ClipboardImageReader_GenerateFileNameMatchesExpectedFormat()
    {
        var name = ClipboardImageReader.GenerateFileName(new DateTimeOffset(2026, 12, 24, 19, 30, 45, TimeSpan.Zero));
        Assert.Equal("clipboard-20261224-193045.png", name);
    }

    [Fact]
    public void ClipboardImageReader_ConvertDibToPng_Converts24And32BitAndRejectsInvalid()
    {
        // 2x2 24-bit bottom-up BI_RGB DIB (stride = ((2*24+31)/32)*4 = 8 bytes per row).
        var dib24 = new byte[40 + 8 * 2];
        BinaryPrimitives.WriteInt32LittleEndian(dib24.AsSpan(0, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib24.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(dib24.AsSpan(8, 4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(dib24.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib24.AsSpan(14, 2), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(dib24.AsSpan(16, 4), 0); // BI_RGB

        var png24 = ClipboardImageReader.ConvertDibToPng(dib24);
        Assert.NotNull(png24);
        Assert.True(ImageAttachmentValidation.HasValidSignature(png24, "image/png"));

        // 2x2 32-bit top-down BI_RGB DIB.
        var dib32 = new byte[40 + 8 * 2];
        BinaryPrimitives.WriteInt32LittleEndian(dib32.AsSpan(0, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib32.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(dib32.AsSpan(8, 4), -2); // top-down
        BinaryPrimitives.WriteUInt16LittleEndian(dib32.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib32.AsSpan(14, 2), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(dib32.AsSpan(16, 4), 0); // BI_RGB

        var png32 = ClipboardImageReader.ConvertDibToPng(dib32);
        Assert.NotNull(png32);
        Assert.True(ImageAttachmentValidation.HasValidSignature(png32, "image/png"));

        // Invalid: truncated, 8-bit, zero width.
        Assert.Null(ClipboardImageReader.ConvertDibToPng(new byte[16]));
        var badBpp = (byte[])dib24.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badBpp.AsSpan(14, 2), 8);
        Assert.Null(ClipboardImageReader.ConvertDibToPng(badBpp));
    }

    // ------------------------------------------------------------------ AttachmentCommandHandler clipboard

    [Fact]
    public async Task AttachmentCommandHandler_ClipboardValidatesStagesAndRefusesTextOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        var ui = CreateUi(out var stdout, out var stderr);
        var pending = new PendingAttachments();

        var clipResult = new ClipboardImageResult(true, ValidPng, "clipboard-20261224-193045.png", null);
        var active = (Display: (string?)"copilot/gpt-vision-pdf", Info: (ProviderModelInfo?)VisionAndPdfModel);
        var handler = new AttachmentCommandHandler(
            ui, pending, _workDir, _ => Task.FromResult(active), _ => Task.FromResult(clipResult));

        await handler.HandleAsync("clipboard", ct);
        Assert.Equal(1, pending.Count);
        Assert.Contains("clipboard-20261224-193045.png", stdout.Output, StringComparison.Ordinal);

        // Text-only model refuses clipboard image.
        pending.Clear();
        active = ("ollama-local/llama-text", TextOnlyModel);
        await handler.HandleAsync("clipboard", ct);
        Assert.Equal(0, pending.Count);
        Assert.Contains("vision", stdout.Output, StringComparison.OrdinalIgnoreCase);

        // Unavailable clipboard emits warning.
        clipResult = new ClipboardImageResult(false, null, null, "No PNG image found on the clipboard.");
        active = ("copilot/gpt-vision-pdf", VisionAndPdfModel);
        await handler.HandleAsync("clipboard", ct);
        Assert.Equal(0, pending.Count);
        Assert.Contains("No PNG image", stderr.ToString(), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ InteractiveReplReader drag-drop & Ctrl+V

    [Fact]
    public async Task InteractiveReplReader_DragDropCreatesPillAndBackspaceUnstages()
    {
        var ct = TestContext.Current.CancellationToken;
        var shot = WriteFile("shot.png", ValidPng);
        var ui = CreateUi(out _, out _);
        var pending = new PendingAttachments();
        var handler = new AttachmentCommandHandler(
            ui,
            pending,
            _workDir,
            _ => Task.FromResult(((string?)"copilot/gpt-vision-pdf", (ProviderModelInfo?)VisionAndPdfModel)));

        // Paste shot.png -> trailing space inserted -> Backspace space -> Backspace pill (unstages!) -> Enter
        var keySource = new ScriptedKeySource(
        [
            new ReplKeyEvent { Kind = ReplKeyEventKind.Paste, PasteText = shot },
            Key(ConsoleKey.Backspace, '\b'),
            Key(ConsoleKey.Backspace, '\b'),
            Key(ConsoleKey.Enter, '\r'),
        ]);

        var reader = new InteractiveReplReader(
            ui,
            keySource,
            new ReplHistory(),
            (_, _) => Task.FromResult(new ExternalEditorLauncher.EditResult(false, string.Empty, "unused")),
            workDirectory: _workDir,
            tryStageDroppedPaths: handler.TryStagePathsAsync,
            tryPasteClipboardImage: handler.TryStageClipboardImageAsync,
            onAttachmentPillRemoved: handler.UnstageById);

        var result = await reader.ReadAsync(null, ct);
        Assert.Equal(0, pending.Count);
        Assert.Equal(string.Empty, result.Line);
    }

    [Fact]
    public async Task InteractiveReplReader_AltVPastesClipboardImagePillAndExpandsFilename()
    {
        var ct = TestContext.Current.CancellationToken;
        var ui = CreateUi(out _, out _);
        var pending = new PendingAttachments();
        var clip = new ClipboardImageResult(true, ValidPng, "clipboard-20261224-193045.png", null);
        var handler = new AttachmentCommandHandler(
            ui,
            pending,
            _workDir,
            _ => Task.FromResult(((string?)"copilot/gpt-vision-pdf", (ProviderModelInfo?)VisionAndPdfModel)),
            _ => Task.FromResult(clip));

        var keySource = new ScriptedKeySource(
        [
            Key(ConsoleKey.V, 'v', ConsoleModifiers.Alt),
            Key(ConsoleKey.Enter, '\r'),
        ]);

        var reader = new InteractiveReplReader(
            ui,
            keySource,
            new ReplHistory(),
            (_, _) => Task.FromResult(new ExternalEditorLauncher.EditResult(false, string.Empty, "unused")),
            workDirectory: _workDir,
            tryStageDroppedPaths: handler.TryStagePathsAsync,
            tryPasteClipboardImage: handler.TryStageClipboardImageAsync,
            onAttachmentPillRemoved: handler.UnstageById);

        var result = await reader.ReadAsync(null, ct);
        Assert.Equal(1, pending.Count);
        Assert.Equal("clipboard-20261224-193045.png ", result.Line);
        Assert.Contains("[Image #1: clipboard-20261224-193045.png]", result.DisplayText, StringComparison.Ordinal);
    }

    private static ReplKeyEvent Key(ConsoleKey key, char ch, ConsoleModifiers mods = 0) => new()
    {
        Kind = ReplKeyEventKind.Key,
        Key = new ConsoleKeyInfo(
            ch,
            key,
            mods.HasFlag(ConsoleModifiers.Shift),
            mods.HasFlag(ConsoleModifiers.Alt),
            mods.HasFlag(ConsoleModifiers.Control)),
    };

    private sealed class ScriptedKeySource(IReadOnlyList<ReplKeyEvent> events) : IReplKeySource
    {
        private int _index;

        public ReplKeyEvent ReadNext() =>
            _index < events.Count ? events[_index++] : new ReplKeyEvent { Kind = ReplKeyEventKind.Eof };
    }
}
