using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SharpCoder.Cli;

/// <summary>Result of attempting to read a PNG/bitmap image from the OS clipboard.</summary>
internal sealed record ClipboardImageResult(
    bool Succeeded,
    byte[]? PngBytes,
    string? FileName,
    string? ErrorMessage);

/// <summary>
/// Platform-native, zero-heavy-dependency OS clipboard image capture:
/// <list type="bullet">
/// <item><b>Windows:</b> Win32 clipboard P/Invoke supporting registered <c>"PNG"</c> and uncompressed <c>CF_DIB</c> → PNG conversion.</item>
/// <item><b>macOS:</b> <c>pngpaste -</c> with <c>osascript</c> (<c>«class PNGf»</c>) fallback.</item>
/// <item><b>Linux:</b> Wayland <c>wl-paste --type image/png</c> with X11 <c>xclip -selection clipboard -t image/png -o</c> fallback.</item>
/// </list>
/// Fails gracefully when headless, inside a container, when no tool is installed, or when the
/// clipboard does not contain an image.
/// </summary>
internal static class ClipboardImageReader
{
    private const int ProcessTimeoutMs = 5_000;
    private const int ProcessExitWaitMs = 1_000;
    private const int MaxBitmapDimension = 16_384;
    private const long MaxBitmapPixels = 64_000_000;

    private static readonly string[] TrustedUnixBinDirs =
    [
        "/usr/bin",
        "/usr/local/bin",
        "/opt/homebrew/bin",
        "/bin",
    ];

    private static readonly string[] AllowedUnixEnvVars =
    [
        "DISPLAY",
        "WAYLAND_DISPLAY",
        "XDG_RUNTIME_DIR",
        "DBUS_SESSION_BUS_ADDRESS",
        "XAUTHORITY",
        "HOME",
        "TMPDIR",
        "LC_ALL",
        "LANG",
    ];

    /// <summary>Generates a timestamped clipboard filename (<c>clipboard-YYYYMMDD-HHMMSS.png</c>).</summary>
    public static string GenerateFileName(DateTimeOffset? now = null)
    {
        var ts = (now ?? DateTimeOffset.Now).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return $"clipboard-{ts}.png";
    }

    /// <summary>Attempts to read an image from the OS clipboard as validated PNG bytes.</summary>
    public static async Task<ClipboardImageResult> TryReadPngAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (OperatingSystem.IsWindows())
            return ReadWindowsClipboard();

        if (OperatingSystem.IsMacOS())
            return await ReadMacOsClipboardAsync(ct).ConfigureAwait(false);

        if (OperatingSystem.IsLinux())
            return await ReadLinuxClipboardAsync(ct).ConfigureAwait(false);

        return new ClipboardImageResult(false, null, null, "Clipboard image paste is not supported on this platform.");
    }

    // ------------------------------------------------------------------ Windows Win32

    private static ClipboardImageResult ReadWindowsClipboard()
    {
        const uint CF_DIB = 8;
        byte[]? dibToConvert = null;
        var opened = false;
        try
        {
            if (!WinOpenClipboard(IntPtr.Zero))
                return new ClipboardImageResult(false, null, null, "Could not open the Windows clipboard.");
            opened = true;

            // Prefer native PNG format when present (enforce 20 MiB cap BEFORE copying!).
            var pngFormat = WinRegisterClipboardFormatW("PNG");
            if (pngFormat != 0 && WinIsClipboardFormatAvailable(pngFormat))
            {
                var pngData = ReadWindowsClipboardHandle(
                    pngFormat,
                    (ulong)ImageAttachmentValidation.MaxTotalBytes,
                    out var sizeError);
                if (sizeError is not null)
                    return new ClipboardImageResult(false, null, null, sizeError);
                if (pngData is not null && ImageAttachmentValidation.HasValidSignature(pngData, "image/png"))
                    return new ClipboardImageResult(true, pngData, GenerateFileName(), null);
            }

            // Copy CF_DIB bytes and release the clipboard IMMEDIATELY before PNG encoding.
            if (WinIsClipboardFormatAvailable(CF_DIB))
            {
                const ulong MaxRawDibBytes = 64UL * 1024 * 1024;
                dibToConvert = ReadWindowsClipboardHandle(CF_DIB, MaxRawDibBytes, out var sizeError);
                if (sizeError is not null)
                    return new ClipboardImageResult(false, null, null, sizeError);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException or ExternalException)
        {
            return new ClipboardImageResult(false, null, null, "Windows clipboard is unavailable in this environment.");
        }
        finally
        {
            if (opened)
                _ = WinCloseClipboard();
        }

        if (dibToConvert is null)
            return new ClipboardImageResult(false, null, null, "No PNG or bitmap image found on the clipboard.");

        var converted = ConvertDibToPng(dibToConvert);
        if (converted is null)
            return new ClipboardImageResult(false, null, null, "Clipboard bitmap format could not be converted to PNG.");
        if (converted.Length > ImageAttachmentValidation.MaxTotalBytes)
        {
            return new ClipboardImageResult(
                false, null, null,
                $"Clipboard image exceeds the {AttachmentInputLoader.FormatBytes(ImageAttachmentValidation.MaxTotalBytes)} limit.");
        }
        return new ClipboardImageResult(true, converted, GenerateFileName(), null);
    }

    private static byte[]? ReadWindowsClipboardHandle(uint format, ulong maxBytes, out string? error)
    {
        error = null;
        var handle = WinGetClipboardData(format);
        if (handle == IntPtr.Zero)
            return null;

        var size = WinGlobalSize(handle).ToUInt64();
        if (size == 0)
            return null;

        if (size > maxBytes)
        {
            error = $"Clipboard image data ({AttachmentInputLoader.FormatBytes((long)Math.Min(size, long.MaxValue))}) exceeds the allowed limit.";
            return null;
        }

        var ptr = WinGlobalLock(handle);
        if (ptr == IntPtr.Zero)
            return null;

        try
        {
            var bytes = new byte[(int)size];
            Marshal.Copy(ptr, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            _ = WinGlobalUnlock(handle);
        }
    }

    [DllImport("user32.dll", EntryPoint = "OpenClipboard", SetLastError = true)]
    private static extern bool WinOpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", EntryPoint = "CloseClipboard", SetLastError = true)]
    private static extern bool WinCloseClipboard();

    [DllImport("user32.dll", EntryPoint = "IsClipboardFormatAvailable", SetLastError = true)]
    private static extern bool WinIsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", EntryPoint = "GetClipboardData", SetLastError = true)]
    private static extern IntPtr WinGetClipboardData(uint uFormat);

    [DllImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint WinRegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", EntryPoint = "GlobalLock", SetLastError = true)]
    private static extern IntPtr WinGlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", EntryPoint = "GlobalUnlock", SetLastError = true)]
    private static extern bool WinGlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", EntryPoint = "GlobalSize", SetLastError = true)]
    private static extern UIntPtr WinGlobalSize(IntPtr hMem);

    // ------------------------------------------------------------------ macOS

    private static async Task<ClipboardImageResult> ReadMacOsClipboardAsync(CancellationToken ct)
    {
        var pngpaste = ResolveTrustedUnixExecutable("pngpaste");
        if (pngpaste is not null)
        {
            var (ok, bytes, _) = await RunCaptureStdoutAsync(pngpaste, ["-"], ct).ConfigureAwait(false);
            if (ok && bytes is not null && ValidatePngBytes(bytes))
                return new ClipboardImageResult(true, bytes, GenerateFileName(), null);
        }

        var osascript = ResolveTrustedUnixExecutable("osascript");
        if (osascript is not null)
        {
            // Pass the temp path as an argv parameter to a fixed AppleScript (never interpolate paths into script source).
            var tempDir = Path.Combine(Path.GetTempPath(), $"sharpcoder-clip-{Guid.NewGuid():N}");
            SessionPermissions.CreateDirectory(tempDir, tempDir);
            var tempFile = Path.Combine(tempDir, "clip.png");
            try
            {
                const string script =
                    "on run argv\n" +
                    "  set outPath to item 1 of argv\n" +
                    "  set pngData to the clipboard as «class PNGf»\n" +
                    "  set fp to open for access (POSIX file outPath) with write permission\n" +
                    "  try\n" +
                    "    set eof of fp to 0\n" +
                    "    write pngData to fp\n" +
                    "    close access fp\n" +
                    "  on error errMsg\n" +
                    "    try\n" +
                    "      close access fp\n" +
                    "    end try\n" +
                    "    error errMsg\n" +
                    "  end try\n" +
                    "end run";
                var (appleOk, _, _) = await RunCaptureStdoutAsync(osascript, ["-e", script, tempFile], ct)
                    .ConfigureAwait(false);
                if (appleOk && File.Exists(tempFile))
                {
                    var data = await ReadBoundedTempFileAsync(tempFile, ImageAttachmentValidation.MaxTotalBytes, ct)
                        .ConfigureAwait(false);
                    if (data is not null && ValidatePngBytes(data))
                        return new ClipboardImageResult(true, data, GenerateFileName(), null);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall through to friendly message.
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        return new ClipboardImageResult(
            false, null, null,
            "No PNG image found on the macOS clipboard (install 'pngpaste' if osascript cannot access it).");
    }

    private static async Task<byte[]?> ReadBoundedTempFileAsync(string path, long maxBytes, CancellationToken ct)
    {
        if (!SessionFileBoundary.TryOpenRegularFileNoFollow(path, out var stream, out _, out _) || stream is null)
            return null;

        await using (stream)
        {
            if (!stream.CanSeek || stream.Length <= 0 || stream.Length > maxBytes)
                return null;

            using var buffer = new MemoryStream((int)Math.Min(stream.Length, 256 * 1024));
            var chunk = new byte[64 * 1024];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    return null;
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
    }

    // ------------------------------------------------------------------ Linux

    private static async Task<ClipboardImageResult> ReadLinuxClipboardAsync(CancellationToken ct)
    {
        var hasWayland = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        var hasX11 = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"));

        if (!hasWayland && !hasX11)
        {
            return new ClipboardImageResult(
                false, null, null,
                "Clipboard image paste is unavailable (headless or container environment without DISPLAY / WAYLAND_DISPLAY).");
        }

        var sawAnyTool = false;
        if (hasWayland)
        {
            var wlPaste = ResolveTrustedUnixExecutable("wl-paste");
            if (wlPaste is not null)
            {
                var (ok, bytes, started) = await RunCaptureStdoutAsync(wlPaste, ["--type", "image/png"], ct)
                    .ConfigureAwait(false);
                sawAnyTool |= started;
                if (ok && bytes is not null && ValidatePngBytes(bytes))
                    return new ClipboardImageResult(true, bytes, GenerateFileName(), null);
            }
        }

        if (hasX11)
        {
            var xclip = ResolveTrustedUnixExecutable("xclip");
            if (xclip is not null)
            {
                var (ok, bytes, started) = await RunCaptureStdoutAsync(xclip, ["-selection", "clipboard", "-t", "image/png", "-o"], ct)
                    .ConfigureAwait(false);
                sawAnyTool |= started;
                if (ok && bytes is not null && ValidatePngBytes(bytes))
                    return new ClipboardImageResult(true, bytes, GenerateFileName(), null);
            }
        }

        return new ClipboardImageResult(
            false, null, null,
            sawAnyTool
                ? "No PNG image found on the clipboard."
                : "Clipboard image paste requires 'wl-paste' (Wayland) or 'xclip' (X11).");
    }

    private static string? ResolveTrustedUnixExecutable(string toolName)
    {
        foreach (var dir in TrustedUnixBinDirs)
        {
            var candidate = Path.Combine(dir, toolName);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static bool ValidatePngBytes(byte[] bytes) =>
        bytes.Length > 0 &&
        bytes.Length <= ImageAttachmentValidation.MaxTotalBytes &&
        ImageAttachmentValidation.HasValidSignature(bytes, "image/png");

    private static async Task<(bool Ok, byte[]? Bytes, bool Started)> RunCaptureStdoutAsync(
        string absoluteExecutablePath,
        string[] args,
        CancellationToken ct)
    {
        using var process = new Process();
        var psi = new ProcessStartInfo
        {
            FileName = absoluteExecutablePath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        // Allowlist only the desktop/session variables clipboard helpers require (no leaked secrets/LD_PRELOAD).
        psi.Environment.Clear();
        foreach (var name in AllowedUnixEnvVars)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value))
                psi.Environment[name] = value;
        }

        process.StartInfo = psi;

        try
        {
            if (!process.Start())
                return (false, null, false);
        }
        catch
        {
            return (false, null, false);
        }

        // Immediately close redirected stdin so the helper can never steal REPL keystrokes.
        try { process.StandardInput.Close(); } catch { }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ProcessTimeoutMs);

        // Discard stderr into a bounded scratch buffer so child stderr cannot deadlock or exhaust memory.
        var stderrDrain = DrainAndDiscardAsync(process.StandardError.BaseStream, timeoutCts.Token);
        var maxBytes = ImageAttachmentValidation.MaxTotalBytes;
        using var buffer = new MemoryStream();
        var overflow = false;

        try
        {
            var chunk = new byte[64 * 1024];
            long total = 0;
            int read;
            while ((read = await process.StandardOutput.BaseStream.ReadAsync(chunk, timeoutCts.Token).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    overflow = true;
                    break;
                }
                buffer.Write(chunk, 0, read);
            }

            if (overflow)
            {
                await KillAndJoinBoundedAsync(process, stderrDrain).ConfigureAwait(false);
                return (false, null, true);
            }

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            try { await stderrDrain.WaitAsync(TimeSpan.FromMilliseconds(ProcessExitWaitMs), CancellationToken.None).ConfigureAwait(false); } catch { }

            return process.ExitCode == 0
                ? (true, buffer.ToArray(), true)
                : (false, null, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await KillAndJoinBoundedAsync(process, stderrDrain).ConfigureAwait(false);
            throw;
        }
        catch
        {
            await KillAndJoinBoundedAsync(process, stderrDrain).ConfigureAwait(false);
            return (false, null, true);
        }
    }

    private static async Task DrainAndDiscardAsync(Stream stream, CancellationToken ct)
    {
        var sink = new byte[4096];
        try
        {
            while (await stream.ReadAsync(sink, ct).ConfigureAwait(false) > 0) { }
        }
        catch
        {
            // Ignore pipe close/cancel during teardown.
        }
    }

    private static async Task KillAndJoinBoundedAsync(Process process, Task stderrDrain)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { }

        using var cleanupCts = new CancellationTokenSource(ProcessExitWaitMs);
        try { await process.WaitForExitAsync(cleanupCts.Token).ConfigureAwait(false); } catch { }
        try { await stderrDrain.WaitAsync(cleanupCts.Token).ConfigureAwait(false); } catch { }
    }

    // ------------------------------------------------------------------ Pure CF_DIB -> PNG encoder

    /// <summary>
    /// Converts an uncompressed 24-bit or 32-bit Windows <c>CF_DIB</c> (<c>BITMAPINFOHEADER</c> /
    /// <c>BITMAPV4HEADER</c> / <c>BITMAPV5HEADER</c>, <c>BI_RGB</c> or validated <c>BI_BITFIELDS</c>)
    /// into a valid PNG byte array using only <see cref="ZLibStream"/>. Returns <see langword="null"/>
    /// for unsupported or invalid DIB data.
    /// </summary>
    internal static byte[]? ConvertDibToPng(ReadOnlySpan<byte> dib)
    {
        if (dib.Length < 40)
            return null;

        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib[..4]);
        if (headerSize < 40 || headerSize > dib.Length)
            return null;

        var width = BinaryPrimitives.ReadInt32LittleEndian(dib.Slice(4, 4));
        var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(dib.Slice(8, 4));
        var planes = BinaryPrimitives.ReadUInt16LittleEndian(dib.Slice(12, 2));
        var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib.Slice(14, 2));
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(16, 4));
        var colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(32, 4));

        if (planes != 1 || width <= 0 || rawHeight == 0 || rawHeight == int.MinValue)
            return null;

        var topDown = rawHeight < 0;
        var height = Math.Abs(rawHeight);
        if (width > MaxBitmapDimension || height > MaxBitmapDimension || (long)width * height > MaxBitmapPixels)
            return null;

        if (bitCount is not (24 or 32))
            return null;

        // BI_RGB (0) or BI_BITFIELDS (3) for 32-bit bitmaps.
        if (compression != 0 && !(compression == 3 && bitCount == 32))
            return null;

        uint rMask = 0x00FF_0000u, gMask = 0x0000_FF00u, bMask = 0x0000_00FFu, aMask = 0u;
        var extraMaskBytes = 0;
        if (compression == 3)
        {
            const int maskOffset = 40;
            if (headerSize == 40)
                extraMaskBytes = 12;
            if (dib.Length < maskOffset + 12)
                return null;

            rMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(maskOffset, 4));
            gMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(maskOffset + 4, 4));
            bMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(maskOffset + 8, 4));
            if (headerSize >= 56 && dib.Length >= 56)
                aMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(52, 4));

            // Only accept contiguous 8-bit non-overlapping channel masks (reject exotic bitfields safely).
            if (!IsValid8BitChannelMask(rMask) || !IsValid8BitChannelMask(gMask) || !IsValid8BitChannelMask(bMask) ||
                (aMask != 0 && !IsValid8BitChannelMask(aMask)) ||
                ((rMask & gMask) != 0 || (rMask & bMask) != 0 || (gMask & bMask) != 0) ||
                (aMask != 0 && ((aMask & rMask) != 0 || (aMask & gMask) != 0 || (aMask & bMask) != 0)))
            {
                return null;
            }
        }
        else if (bitCount == 32 && headerSize >= 56 && dib.Length >= 56)
        {
            var candidateAlpha = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(52, 4));
            if (IsValid8BitChannelMask(candidateAlpha))
                aMask = candidateAlpha;
        }

        var rShift = BitOperations.TrailingZeroCount(rMask);
        var gShift = BitOperations.TrailingZeroCount(gMask);
        var bShift = BitOperations.TrailingZeroCount(bMask);
        var aShift = aMask != 0 ? BitOperations.TrailingZeroCount(aMask) : 0;

        var paletteBytes = checked((long)colorsUsed * 4);
        var pixelOffsetLong = (long)headerSize + extraMaskBytes + paletteBytes;
        if (pixelOffsetLong < 0 || pixelOffsetLong > dib.Length)
            return null;

        var pixelOffset = (int)pixelOffsetLong;
        var bytesPerPixel = bitCount / 8;
        var srcStride = ((width * bitCount + 31) / 32) * 4;
        var neededBytes = (long)srcStride * height;
        if (pixelOffset + neededBytes > dib.Length)
            return null;

        var dstBpp = bitCount == 32 ? 4 : 3;
        var colorType = bitCount == 32 ? (byte)6 : (byte)2; // RGBA or RGB
        var rowLen = 1 + width * dstBpp;
        var rowBuf = new byte[rowLen];

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var y = 0; y < height; y++)
            {
                var srcRow = topDown ? y : (height - 1 - y);
                var srcOff = pixelOffset + srcRow * srcStride;
                var dstOff = 0;
                rowBuf[dstOff++] = 0; // filter type: None

                if (bitCount == 24)
                {
                    for (var x = 0; x < width; x++)
                    {
                        var p = srcOff + x * 3;
                        rowBuf[dstOff++] = dib[p + 2]; // R
                        rowBuf[dstOff++] = dib[p + 1]; // G
                        rowBuf[dstOff++] = dib[p];     // B
                    }
                }
                else
                {
                    for (var x = 0; x < width; x++)
                    {
                        var px = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(srcOff + x * 4, 4));
                        rowBuf[dstOff++] = (byte)((px & rMask) >> rShift);
                        rowBuf[dstOff++] = (byte)((px & gMask) >> gShift);
                        rowBuf[dstOff++] = (byte)((px & bMask) >> bShift);
                        rowBuf[dstOff++] = aMask != 0
                            ? (byte)((px & aMask) >> aShift)
                            : (byte)255; // BI_RGB 32-bit screenshots commonly leave alpha zeroed.
                    }
                }

                zlib.Write(rowBuf, 0, rowBuf.Length);
                if (compressed.Length > ImageAttachmentValidation.MaxTotalBytes)
                    return null;
            }
        }

        var idat = compressed.ToArray();
        if (idat.Length + 64 > ImageAttachmentValidation.MaxTotalBytes)
            return null;

        using var png = new MemoryStream(64 + idat.Length);
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = colorType;
        ihdr[10] = 0; // compression
        ihdr[11] = 0; // filter
        ihdr[12] = 0; // interlace
        WritePngChunk(png, "IHDR"u8, ihdr);
        WritePngChunk(png, "IDAT"u8, idat);
        WritePngChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static bool IsValid8BitChannelMask(uint mask)
    {
        if (mask == 0)
            return false;
        var shift = BitOperations.TrailingZeroCount(mask);
        return (mask >> shift) == 0xFFu;
    }

    private static void WritePngChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        output.Write(type);
        output.Write(data);

        var crc = UpdateCrc32(0xFFFF_FFFFu, type);
        crc = UpdateCrc32(crc, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc ^ 0xFFFF_FFFFu);
        output.Write(crcBytes);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB8_8320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
