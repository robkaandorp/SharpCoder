using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using SharpCoder.Providers;

namespace SharpCoder.Cli;

/// <summary>One validated local image or PDF attachment staged for a user turn.</summary>
internal sealed record StagedAttachment(
    ImageAttachment Attachment,
    string SourcePath,
    long SizeBytes)
{
    public string MediaType => Attachment.MediaType;
    public string DisplayName => Attachment.Name ?? Path.GetFileName(SourcePath);
    public bool IsPdf => string.Equals(
        ImageAttachmentValidation.NormalizeBaseMediaType(Attachment.MediaType),
        "application/pdf",
        StringComparison.Ordinal);
}

/// <summary>Result of evaluating a batch of attachments against active model capabilities and limits.</summary>
internal sealed record AttachmentCompatibilityReport(
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<StagedAttachment> Incompatible)
{
    public bool IsAllowed => Errors.Count == 0;
}

/// <summary>
/// Shared loading, validation, path resolution, formatting, and capability-gating helpers for
/// human-supplied image and PDF attachments (<c>--attach</c>, <c>/attach</c>, inline <c>@path</c>).
/// Human-supplied paths may point to any readable local file on disk (relative paths resolve
/// against <c>WorkDirectory</c>, falling back to CWD; leading <c>~</c> expands to the user profile).
/// Files are opened non-blockingly and verified to be regular files on the opened handle before
/// reading so FIFOs, sockets, or devices cannot hang the CLI.
/// </summary>
internal static class AttachmentInputLoader
{
    private const uint S_IFMT = 0xF000;
    private const uint S_IFREG = 0x8000;

    private static readonly string[] CandidateMediaTypes =
    [
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/webp",
        "image/heic",
        "image/heif",
        "application/pdf",
    ];

    /// <summary>Expands a leading <c>~</c>, <c>~/</c>, or <c>~\</c> using the OS user profile path.</summary>
    public static string ExpandUserHome(string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '~')
            return path;

        if (path.Length == 1)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return string.IsNullOrEmpty(home) ? path : home;
        }

        if (path[1] is '/' or '\\')
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home))
                return path;
            var rest = path[2..].TrimStart('/', '\\');
            return rest.Length == 0 ? home : Path.Combine(home, rest);
        }

        return path;
    }

    /// <summary>
    /// Resolves a human-supplied attachment path without trimming literal leading/trailing spaces.
    /// Absolute and <c>~</c>-expanded paths are normalized directly. Relative paths resolve against
    /// <paramref name="workDirectory"/> first, falling back to <see cref="Directory.GetCurrentDirectory"/>
    /// if the file exists only there.
    /// </summary>
    public static string ResolveHumanPath(string rawPath, string workDirectory)
    {
        var expanded = ExpandUserHome(rawPath);
        if (Path.IsPathRooted(expanded))
            return Path.GetFullPath(expanded);

        var workRoot = string.IsNullOrWhiteSpace(workDirectory)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(workDirectory);
        var fromWorkdir = Path.GetFullPath(Path.Combine(workRoot, expanded));
        if (File.Exists(fromWorkdir) || Directory.Exists(fromWorkdir))
            return fromWorkdir;

        var cwd = Path.GetFullPath(Directory.GetCurrentDirectory());
        if (!string.Equals(cwd, workRoot, StringComparison.OrdinalIgnoreCase))
        {
            var fromCwd = Path.GetFullPath(Path.Combine(cwd, expanded));
            if (File.Exists(fromCwd) || Directory.Exists(fromCwd))
                return fromCwd;
        }

        return fromWorkdir;
    }

    /// <summary>
    /// Loads and validates a single human-supplied image or PDF file using default global limits.
    /// </summary>
    public static bool TryLoadFile(
        string rawPath,
        string workDirectory,
        out StagedAttachment? attachment,
        out string? error) =>
        TryLoadFile(
            rawPath,
            workDirectory,
            ImageAttachmentValidation.MaxAttachmentCount,
            ImageAttachmentValidation.MaxTotalBytes,
            allowSignatureOnly: false,
            ct: default,
            out attachment,
            out error);

    /// <summary>
    /// Loads and validates a single human-supplied image or PDF file with explicit remaining batch
    /// budgets, nonblocking regular-file verification on the opened handle, and optional signature-based
    /// MIME inference for extensionless quoted paths.
    /// </summary>
    public static bool TryLoadFile(
        string rawPath,
        string workDirectory,
        int remainingCount,
        long remainingBytes,
        bool allowSignatureOnly,
        CancellationToken ct,
        out StagedAttachment? attachment,
        out string? error)
    {
        attachment = null;
        error = null;

        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Attachment path must not be empty.";
            return false;
        }

        if (TerminalSanitizer.ContainsControlOrBidi(rawPath))
        {
            error = "Attachment path must not contain control or invisible formatting characters.";
            return false;
        }

        var safeRaw = TerminalSanitizer.SanitizeSingleLine(rawPath, 200);
        if (remainingCount <= 0)
        {
            error = $"Too many attachments: maximum is {ImageAttachmentValidation.MaxAttachmentCount} per message.";
            return false;
        }

        if (remainingBytes <= 0)
        {
            error = $"Total attachment size exceeds the maximum allowed {FormatBytes(ImageAttachmentValidation.MaxTotalBytes)} per message.";
            return false;
        }

        string resolvedPath;
        try
        {
            resolvedPath = ResolveHumanPath(rawPath, workDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid attachment path '{safeRaw}': {TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}";
            return false;
        }

        return TryLoadResolvedFile(
            resolvedPath,
            safeRaw,
            remainingBytes,
            allowSignatureOnly,
            ct,
            out attachment,
            out error);
    }

    /// <summary>
    /// Loads and validates an already-resolved local file path against remaining byte budget.
    /// </summary>
    public static bool TryLoadResolvedFile(
        string resolvedPath,
        string displayLabel,
        long remainingBytes,
        bool allowSignatureOnly,
        CancellationToken ct,
        out StagedAttachment? attachment,
        out string? error)
    {
        attachment = null;
        error = null;
        ct.ThrowIfCancellationRequested();

        var safeRaw = TerminalSanitizer.SanitizeSingleLine(displayLabel, 200);
        var mediaType = ImageAttachmentValidation.InferMediaType(resolvedPath, includeHeif: true);
        if (mediaType is null && !allowSignatureOnly)
        {
            error = $"Unsupported attachment type for '{safeRaw}'. Supported extensions: " +
                    $"{string.Join(", ", ImageAttachmentValidation.SupportedExtensions)}.";
            return false;
        }

        if (remainingBytes <= 0)
        {
            error = $"Total attachment size exceeds the maximum allowed {FormatBytes(ImageAttachmentValidation.MaxTotalBytes)} per message.";
            return false;
        }

        if (!TryOpenRegularFileNonBlocking(resolvedPath, safeRaw, out var stream, out var openError))
        {
            error = openError;
            return false;
        }

        byte[] data;
        using (stream)
        {
            try
            {
                if (!stream!.CanSeek)
                {
                    error = $"Attachment '{safeRaw}' is not a regular seekable file.";
                    return false;
                }

                var length = stream.Length;
                if (length <= 0)
                {
                    error = $"Attachment file '{safeRaw}' is empty.";
                    return false;
                }

                if (length > ImageAttachmentValidation.MaxTotalBytes)
                {
                    error = $"Attachment '{safeRaw}' ({FormatBytes(length)}) exceeds the maximum allowed size of " +
                            $"{FormatBytes(ImageAttachmentValidation.MaxTotalBytes)}.";
                    return false;
                }

                if (length > remainingBytes)
                {
                    error = $"Adding attachment '{safeRaw}' ({FormatBytes(length)}) would exceed the maximum total size of " +
                            $"{FormatBytes(ImageAttachmentValidation.MaxTotalBytes)} per message.";
                    return false;
                }

                // Peek up to 16 bytes first to fail fast on bad signatures / unsupported extensionless files
                // without allocating a full multi-megabyte buffer.
                var header = new byte[Math.Min(16, (int)length)];
                var headerRead = 0;
                while (headerRead < header.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    var n = stream.Read(header, headerRead, header.Length - headerRead);
                    if (n == 0)
                        break;
                    headerRead += n;
                }

                if (headerRead == 0)
                {
                    error = $"Attachment file '{safeRaw}' is empty.";
                    return false;
                }

                var headerSpan = header.AsSpan(0, headerRead);
                if (mediaType is null)
                {
                    mediaType = DetectMediaTypeFromSignature(headerSpan);
                    if (mediaType is null)
                    {
                        error = $"Unsupported attachment type for '{safeRaw}'. Supported extensions: " +
                                $"{string.Join(", ", ImageAttachmentValidation.SupportedExtensions)}.";
                        return false;
                    }
                }
                else if (!ImageAttachmentValidation.HasValidSignature(headerSpan, mediaType))
                {
                    error = $"Attachment '{safeRaw}' content does not match a valid {mediaType} file signature.";
                    return false;
                }

                var maxRead = (int)Math.Min(remainingBytes, ImageAttachmentValidation.MaxTotalBytes);
                using var buffer = new MemoryStream((int)Math.Min(length, 256 * 1024));
                buffer.Write(header, 0, headerRead);
                long totalRead = headerRead;
                var chunk = new byte[64 * 1024];
                int read;
                while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    totalRead += read;
                    if (totalRead > maxRead)
                    {
                        error = $"Adding attachment '{safeRaw}' exceeds the maximum allowed size of " +
                                $"{FormatBytes(ImageAttachmentValidation.MaxTotalBytes)} per message.";
                        return false;
                    }
                    buffer.Write(chunk, 0, read);
                }

                data = buffer.ToArray();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
                error = $"Could not read attachment '{safeRaw}': {TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}";
                return false;
            }
        }

        if (data.Length == 0)
        {
            error = $"Attachment file '{safeRaw}' is empty.";
            return false;
        }

        var displayName = ImageAttachmentValidation.SanitizeDisplayName(Path.GetFileName(resolvedPath))
            ?? (mediaType == "application/pdf" ? "document.pdf" : "image");

        attachment = new StagedAttachment(
            new ImageAttachment
            {
                Data = data,
                MediaType = mediaType,
                Name = displayName,
            },
            resolvedPath,
            data.Length);
        return true;
    }

    /// <summary>
    /// Safely probes the first 16 bytes of a local file using a nonblocking regular-file handle
    /// and returns the inferred media type when its signature matches a supported image/PDF format.
    /// </summary>
    public static bool TryPeekMediaType(string resolvedPath, out string? mediaType)
    {
        mediaType = null;
        if (!TryOpenRegularFileNonBlocking(resolvedPath, resolvedPath, out var stream, out _))
            return false;

        using (stream)
        {
            try
            {
                if (!stream!.CanSeek || stream.Length <= 0)
                    return false;

                var header = new byte[Math.Min(16, (int)Math.Min(stream.Length, 16))];
                var read = stream.Read(header, 0, header.Length);
                if (read <= 0)
                    return false;

                mediaType = DetectMediaTypeFromSignature(header.AsSpan(0, read));
                return mediaType is not null;
            }
            catch
            {
                return false;
            }
        }
    }

    private static string? DetectMediaTypeFromSignature(ReadOnlySpan<byte> header)
    {
        foreach (var candidate in CandidateMediaTypes)
        {
            if (ImageAttachmentValidation.HasValidSignature(header, candidate))
                return candidate;
        }
        return null;
    }

    private static bool TryOpenRegularFileNonBlocking(
        string resolvedPath,
        string safeRaw,
        out FileStream? stream,
        out string? error)
    {
        stream = null;
        error = null;

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            if (!TryGetUnixNonBlockingFlags(out var openFlags))
            {
                error = $"Unsupported Unix platform for safe attachment loading: '{safeRaw}'.";
                return false;
            }

            // O_NONBLOCK ensures opening a FIFO/pipe never hangs; fstat verifies S_ISREG on the opened fd.
            var fd = PosixOpen(resolvedPath, openFlags, 0);
            if (fd < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                error = IsUnixNotFound(errno)
                    ? $"Attachment file not found: '{safeRaw}'."
                    : IsUnixIsDir(errno)
                        ? $"Attachment path '{safeRaw}' is a directory, not a file."
                        : $"Could not open attachment '{safeRaw}' (errno {errno}).";
                return false;
            }

            SafeFileHandle? handle = null;
            try
            {
                if (!TryCheckUnixFdIsRegular(fd, out var isRegular, out var isDirectory, out var statError))
                {
                    PosixClose(fd);
                    error = statError ?? $"Could not inspect attachment '{safeRaw}'.";
                    return false;
                }

                if (isDirectory)
                {
                    PosixClose(fd);
                    error = $"Attachment path '{safeRaw}' is a directory, not a file.";
                    return false;
                }

                if (!isRegular)
                {
                    PosixClose(fd);
                    error = $"Attachment path '{safeRaw}' is not a regular file.";
                    return false;
                }

                handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
                stream = new FileStream(handle, FileAccess.Read);
                handle = null; // owned by FileStream
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
                handle?.Dispose();
                if (handle is null && stream is null)
                {
                    try { PosixClose(fd); } catch { }
                }
                error = $"Could not open attachment '{safeRaw}': {TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}";
                return false;
            }
        }

        // Windows: open handle and verify FILE_TYPE_DISK (rejects named pipes, CON/NUL/COM devices, directories).
        try
        {
            if (Directory.Exists(resolvedPath))
            {
                error = $"Attachment path '{safeRaw}' is a directory, not a file.";
                return false;
            }

            if (!File.Exists(resolvedPath))
            {
                error = $"Attachment file not found: '{safeRaw}'.";
                return false;
            }

            var winHandle = File.OpenHandle(
                resolvedPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                FileOptions.None);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    const uint FILE_TYPE_DISK = 0x0001;
                    if (WinGetFileType(winHandle) != FILE_TYPE_DISK)
                    {
                        winHandle.Dispose();
                        error = $"Attachment path '{safeRaw}' is not a regular disk file.";
                        return false;
                    }
                }

                stream = new FileStream(winHandle, FileAccess.Read);
                return true;
            }
            catch
            {
                winHandle.Dispose();
                throw;
            }
        }
        catch (FileNotFoundException)
        {
            error = $"Attachment file not found: '{safeRaw}'.";
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            error = $"Attachment file not found: '{safeRaw}'.";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            error = $"Could not open attachment '{safeRaw}': {TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}";
            return false;
        }
    }

    private static bool TryGetUnixNonBlockingFlags(out int openFlags)
    {
        if (OperatingSystem.IsLinux())
        {
            const int O_RDONLY = 0x0;
            const int O_NONBLOCK = 0x800;
            const int O_CLOEXEC = 0x80000;
            openFlags = O_RDONLY | O_NONBLOCK | O_CLOEXEC;
            return true;
        }

        if (OperatingSystem.IsMacOS())
        {
            const int O_RDONLY = 0x0;
            const int O_NONBLOCK = 0x0004;
            const int O_CLOEXEC = 0x1000000;
            openFlags = O_RDONLY | O_NONBLOCK | O_CLOEXEC;
            return true;
        }

        if (OperatingSystem.IsFreeBSD())
        {
            const int O_RDONLY = 0x0;
            const int O_NONBLOCK = 0x0004;
            const int O_CLOEXEC = 0x100000;
            openFlags = O_RDONLY | O_NONBLOCK | O_CLOEXEC;
            return true;
        }

        openFlags = 0;
        return false;
    }

    private static bool TryCheckUnixFdIsRegular(int fd, out bool isRegular, out bool isDirectory, out string? error)
    {
        isRegular = false;
        isDirectory = false;
        error = null;

        try
        {
            var buf = new byte[256];
            if (PosixFstat(fd, buf) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                error = $"Could not stat attachment handle (errno {errno}).";
                return false;
            }

            uint mode;
            if (OperatingSystem.IsLinux())
            {
                mode = RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.X64 => BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(24, 4)),
                    Architecture.Arm64 => BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(16, 4)),
                    Architecture.X86 or Architecture.Arm => BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(16, 4)),
                    _ => 0,
                };
            }
            else if (OperatingSystem.IsMacOS())
            {
                // Darwin 64-bit struct stat: uint16 st_mode @ offset 4.
                mode = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(4, 2));
            }
            else if (OperatingSystem.IsFreeBSD())
            {
                // FreeBSD struct stat (ino64): uint16 st_mode @ offset 24.
                mode = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(24, 2));
            }
            else
            {
                return false;
            }

            var type = mode & S_IFMT;
            isRegular = type == S_IFREG;
            isDirectory = type == 0x4000; // S_IFDIR
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            error = "Platform does not expose fstat for safe attachment verification.";
            return false;
        }
    }

    private static bool IsUnixNotFound(int errno) => errno == 2 /* ENOENT */;

    private static bool IsUnixIsDir(int errno) => errno == 21 /* EISDIR */;

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int PosixOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int flags, uint mode);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int PosixClose(int fd);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int PosixFstat(int fd, [Out] byte[] statBuf);

    [DllImport("kernel32.dll", EntryPoint = "GetFileType", SetLastError = true)]
    private static extern uint WinGetFileType(SafeFileHandle hFile);

    /// <summary>
    /// Evaluates count/size budgets and model media capability gating for a combined attachment batch.
    /// PDFs and HEIC/HEIF fail closed unless explicitly advertised in <paramref name="modelInfo"/>.
    /// Standard images block when proven unsupported and warn-and-allow when capability metadata is unknown.
    /// </summary>
    public static AttachmentCompatibilityReport EvaluateCompatibility(
        IReadOnlyList<StagedAttachment> attachments,
        ProviderModelInfo? modelInfo,
        string? modelDisplay)
    {
        if (attachments.Count == 0)
            return new AttachmentCompatibilityReport([], [], []);

        var safeModel = TerminalSanitizer.SanitizeSingleLine(
            string.IsNullOrWhiteSpace(modelDisplay) ? "active model" : modelDisplay,
            120);
        if (safeModel.Length == 0)
            safeModel = "active model";

        var errors = new List<string>();
        var warnings = new List<string>();
        var incompatible = new List<StagedAttachment>();

        if (attachments.Count > ImageAttachmentValidation.MaxAttachmentCount)
        {
            errors.Add(
                $"Too many attachments ({attachments.Count}): maximum is {ImageAttachmentValidation.MaxAttachmentCount} per message.");
        }

        long totalBytes = 0;
        var imageCount = 0;
        int? maxPromptImages = modelInfo?.Media?.MaxPromptImages is int maxImg && maxImg > 0 ? maxImg : null;
        long? maxPromptImageBytes = modelInfo?.Media?.MaxPromptImageSizeBytes is long maxImgBytes && maxImgBytes > 0 ? maxImgBytes : null;
        var warnedUnknownImage = false;
        var warnedPdfUnsupported = false;
        var warnedHeifUnsupported = false;
        var warnedVisionUnsupported = false;

        foreach (var item in attachments)
        {
            var normalized = ImageAttachmentValidation.NormalizeBaseMediaType(item.MediaType);
            totalBytes += item.SizeBytes;

            if (!item.IsPdf)
            {
                imageCount++;
                if (maxPromptImageBytes is not null && item.SizeBytes > maxPromptImageBytes.Value)
                {
                    incompatible.Add(item);
                    errors.Add(
                        $"Image '{item.DisplayName}' ({FormatBytes(item.SizeBytes)}) exceeds " +
                        $"{safeModel}'s per-image limit of {FormatBytes(maxPromptImageBytes.Value)}.");
                }
            }

            if (normalized == "application/pdf")
            {
                if (modelInfo is null || !modelInfo.ExplicitlySupportsPdf)
                {
                    if (!incompatible.Contains(item))
                        incompatible.Add(item);
                    if (!warnedPdfUnsupported)
                    {
                        warnedPdfUnsupported = true;
                        errors.Add(modelInfo is null
                            ? $"PDF attachments are refused because media capabilities for '{safeModel}' could not be verified (fail-closed)."
                            : $"PDF attachments are not supported by '{safeModel}' (not explicitly advertised in model capabilities).");
                    }
                }
                continue;
            }

            if (normalized is "image/heic" or "image/heif")
            {
                if (modelInfo is null || modelInfo.EvaluateMediaSupport(normalized) != MediaSupportLevel.Supported)
                {
                    if (!incompatible.Contains(item))
                        incompatible.Add(item);
                    if (!warnedHeifUnsupported)
                    {
                        warnedHeifUnsupported = true;
                        errors.Add(modelInfo is null
                            ? $"HEIC/HEIF attachments are refused because media capabilities for '{safeModel}' could not be verified (fail-closed)."
                            : $"HEIC/HEIF attachments ({normalized}) are not advertised as supported by '{safeModel}'.");
                    }
                }
                continue;
            }

            if (!SessionAttachmentOffloader.IsMediaAllowedForModel(modelInfo, normalized))
            {
                if (!incompatible.Contains(item))
                    incompatible.Add(item);

                if (modelInfo?.Media?.SupportsVision == false)
                {
                    if (!warnedVisionUnsupported)
                    {
                        warnedVisionUnsupported = true;
                        errors.Add($"Model '{safeModel}' does not support image attachments (vision is unavailable).");
                    }
                }
                else
                {
                    errors.Add($"Image format '{normalized}' ('{item.DisplayName}') is not supported by '{safeModel}'.");
                }
                continue;
            }

            if (modelInfo is null || modelInfo.EvaluateMediaSupport(normalized) == MediaSupportLevel.Unknown)
            {
                if (!warnedUnknownImage)
                {
                    warnedUnknownImage = true;
                    warnings.Add(
                        $"Could not verify vision capabilities for '{safeModel}'; allowing standard image attachment(s).");
                }
            }
        }

        if (maxPromptImages is not null && imageCount > maxPromptImages.Value)
        {
            errors.Add(
                $"Too many image attachments ({imageCount}): '{safeModel}' allows at most {maxPromptImages.Value} per prompt.");
        }

        if (totalBytes > ImageAttachmentValidation.MaxTotalBytes)
        {
            errors.Add(
                $"Total attachment size ({FormatBytes(totalBytes)}) exceeds the maximum allowed " +
                $"{FormatBytes(ImageAttachmentValidation.MaxTotalBytes)} per message.");
        }

        return new AttachmentCompatibilityReport(errors, warnings, incompatible);
    }

    /// <summary>
    /// Splits slash-command arguments on whitespace while respecting single- and double-quoted paths
    /// opened at token boundaries (so apostrophes inside filenames such as <c>O'Brien.png</c> stay
    /// intact). Rejects unclosed quotes. Backslashes are preserved literally except for <c>\"</c>
    /// inside double quotes and <c>\'</c> inside single quotes.
    /// </summary>
    public static bool TrySplitCommandArguments(string? input, out List<string> tokens, out string? error)
    {
        tokens = new List<string>();
        error = null;
        if (string.IsNullOrWhiteSpace(input))
            return true;

        var current = new StringBuilder();
        char? quote = null;
        var hasToken = false;

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];

            if (quote is not null)
            {
                if (ch == '\\' && i + 1 < input.Length && input[i + 1] == quote.Value)
                {
                    current.Append(quote.Value);
                    i++;
                    continue;
                }

                if (ch == quote.Value)
                {
                    quote = null;
                    continue;
                }

                current.Append(ch);
                continue;
            }

            if (!hasToken && ch is '"' or '\'')
            {
                quote = ch;
                hasToken = true;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }

            current.Append(ch);
            hasToken = true;
        }

        if (quote is not null)
        {
            error = $"Unclosed quote ({quote.Value}) in /attach arguments.";
            tokens.Clear();
            return false;
        }

        if (hasToken)
            tokens.Add(current.ToString());

        return true;
    }

    /// <summary>Convenience wrapper returning parsed tokens (empty on unclosed quote).</summary>
    public static List<string> SplitCommandArguments(string? input) =>
        TrySplitCommandArguments(input, out var tokens, out _) ? tokens : [];

    /// <summary>Formats a byte count into a compact human-readable label (B, KB, MB).</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes.ToString(CultureInfo.InvariantCulture)} B";
        if (bytes < 1024 * 1024)
            return $"{(bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture)} KB";
        return $"{(bytes / (1024.0 * 1024.0)).ToString("0.#", CultureInfo.InvariantCulture)} MB";
    }
}
