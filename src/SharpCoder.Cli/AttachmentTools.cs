using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder.Providers;

namespace SharpCoder.Cli;

/// <summary>
/// Read-only CLI tool (<c>inspect_attachment</c>) allowing the main agent to inspect image and PDF
/// files strictly confined to either <see cref="AgentOptions.WorkDirectory"/> (with container
/// <see cref="AgentOptions.VirtualWorkDirectory"/> mapping) or the bound managed session's
/// <c>artifacts/attachments/</c> folder. Every directory component and leaf file is opened via
/// pinned no-follow handles (<see cref="SessionFileBoundary.OwnedDirectoryHandle"/>) so ancestor
/// symlink swaps cannot escape the workspace. Delivers validated bytes through
/// <see cref="ToolAttachmentInjection"/> so providers receive them in a follow-up
/// <see cref="ChatRole.User"/> message. Never exposed to sub-agents and omitted when the active
/// model is proven non-vision or when remote-only <c>--ssh-sandbox</c> is active.
/// </summary>
internal sealed class AttachmentTools
{
    public const string InspectAttachmentToolName = "inspect_attachment";

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly string _workDirectory;
    private readonly string? _virtualWorkDirectory;
    private readonly SessionManager? _sessions;
    private readonly ManagedSession? _origin;
    private readonly Func<CancellationToken, Task<(string? ModelDisplay, ProviderModelInfo? ModelInfo)>> _resolveActiveModelAsync;
    private readonly bool _hasVisionSubAgent;

    public AttachmentTools(
        string workDirectory,
        string? virtualWorkDirectory,
        SessionManager? sessions,
        ManagedSession? origin,
        Func<CancellationToken, Task<(string? ModelDisplay, ProviderModelInfo? ModelInfo)>> resolveActiveModelAsync,
        bool hasVisionSubAgent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workDirectory);
        ArgumentNullException.ThrowIfNull(resolveActiveModelAsync);

        _workDirectory = Path.GetFullPath(workDirectory);
        _virtualWorkDirectory = string.IsNullOrWhiteSpace(virtualWorkDirectory) ? null : virtualWorkDirectory.Trim();
        _sessions = sessions;
        _origin = origin;
        _resolveActiveModelAsync = resolveActiveModelAsync;
        _hasVisionSubAgent = hasVisionSubAgent;
        Tools =
        [
            AIFunctionFactory.Create(
                InspectAttachmentAsync,
                InspectAttachmentToolName,
                "Inspect an image (.png, .jpg/.jpeg, .gif, .webp, or .heic/.heif when supported) or PDF (.pdf) " +
                "strictly inside the workspace or the active session's artifacts/attachments/ directory. " +
                "Read-only; delivers the file to your next model turn. Arbitrary host paths and '..' traversal are rejected."),
        ];
    }

    public IReadOnlyList<AITool> Tools { get; }

    public string CustomInstructions => BuildCustomInstructions(_origin is not null && _sessions?.HistoryEnabled == true);

    public static string BuildCustomInstructions(bool hasManagedAttachments)
    {
        var roots = hasManagedAttachments
            ? "the workspace directory (or container /workspace path) and this session's artifacts/attachments/<filename> (or attachments/<filename>)"
            : "the workspace directory (or container /workspace path)";
        return
            "# Inspecting images and PDFs\n" +
            $"Use `{InspectAttachmentToolName}` to inspect image/PDF files inside {roots}. " +
            "This tool is read-only and delivers validated bytes in a follow-up user message. " +
            "PDF and HEIC/HEIF files require explicit support from the active model; arbitrary host paths and traversal ('..') are refused.";
    }

    internal async Task<string> InspectAttachmentAsync(
        [Description("Relative workspace path (e.g. 'docs/ui.png'), container virtual path, or 'artifacts/attachments/<filename>' / 'attachments/<filename>'.")]
        string path,
        CancellationToken ct = default)
    {
        var rawDisplay = TerminalSanitizer.SanitizeSingleLine(path, 160);
        if (string.IsNullOrWhiteSpace(path))
            return Fail("Attachment path must not be empty.", rawDisplay);

        if (TerminalSanitizer.ContainsControlOrBidi(path))
            return Fail("Attachment path must not contain control or invisible formatting characters.", rawDisplay);

        // 1. Resolve and load strictly from the two permitted roots with pinned no-follow handles.
        var (loaded, loadError, allowWorkspaceFallback) = await TryLoadFromSessionSelectorAsync(path, ct)
            .ConfigureAwait(false);

        if (loadError is not null && !allowWorkspaceFallback)
            return Fail(loadError, rawDisplay);

        if (loaded is null)
        {
            if (!TryLoadFromWorkspace(path, ct, out loaded, out loadError) || loaded is null)
            {
                if (allowWorkspaceFallback && loadError is not null)
                    return Fail($"Attachment '{rawDisplay}' was not found in session attachments or workspace: {loadError}", rawDisplay);
                return Fail(loadError ?? $"Could not load attachment '{rawDisplay}'.", rawDisplay);
            }
        }

        // 2. Enforce active model media capability and per-model limits dynamically.
        var (modelDisplay, modelInfo) = await _resolveActiveModelAsync(ct).ConfigureAwait(false);
        var compat = AttachmentInputLoader.EvaluateCompatibility([loaded], modelInfo, modelDisplay);
        if (!compat.IsAllowed)
        {
            var hint = _hasVisionSubAgent
                ? " Delegate this file to a vision/PDF-capable sub-agent via start_sub_agent(image_paths) if configured, or ask the user to switch to a compatible model."
                : " Ask the user to switch to a compatible model.";
            var reason = string.Join(" ", compat.Errors) + hint;
            SessionArtifactFactsContext.PublishAttachment(new AttachmentRenderFacts(
                loaded.SourcePath,
                loaded.MediaType,
                loaded.SizeBytes,
                Failed: true));
            return $"Error: {reason}";
        }

        // 3. Enforce per-model MaxPromptImages across multiple inspect_attachment calls in the same batch.
        var factsChannel = SessionArtifactFactsContext.Active;
        var reservedImageSlot = false;
        if (!loaded.IsPdf &&
            modelInfo?.Media?.MaxPromptImages is int maxPromptImages &&
            maxPromptImages > 0 &&
            factsChannel is not null)
        {
            if (!factsChannel.TryReserveBatchImageSlot(maxPromptImages))
            {
                var safeModel = TerminalSanitizer.SanitizeSingleLine(
                    string.IsNullOrWhiteSpace(modelDisplay) ? "active model" : modelDisplay,
                    120);
                SessionArtifactFactsContext.PublishAttachment(new AttachmentRenderFacts(
                    loaded.SourcePath,
                    loaded.MediaType,
                    loaded.SizeBytes,
                    Failed: true));
                return $"Error: Too many image attachments in this batch: '{safeModel}' allows at most {maxPromptImages} per prompt.";
            }
            reservedImageSlot = true;
        }

        // 4. Deliver validated bytes via the turn-scoped side channel so providers receive a User message.
        try
        {
            ToolAttachmentInjection.Publish(loaded.Attachment);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            if (reservedImageSlot)
                factsChannel?.ReleaseBatchImageSlot();
            SessionArtifactFactsContext.PublishAttachment(new AttachmentRenderFacts(
                loaded.SourcePath,
                loaded.MediaType,
                loaded.SizeBytes,
                Failed: true));
            return $"Error: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 240)}";
        }

        SessionArtifactFactsContext.PublishAttachment(new AttachmentRenderFacts(
            loaded.SourcePath,
            loaded.MediaType,
            loaded.SizeBytes,
            Failed: false));

        var warningNote = compat.Warnings.Count > 0
            ? $" Note: {string.Join(" ", compat.Warnings)}"
            : string.Empty;
        return $"Loaded {loaded.MediaType} attachment '{loaded.DisplayName}' ({AttachmentInputLoader.FormatBytes(loaded.SizeBytes)}) " +
               $"from '{loaded.SourcePath}'. It is attached in the following user message for visual inspection.{warningNote}";
    }

    private async Task<(StagedAttachment? Loaded, string? Error, bool AllowWorkspaceFallback)> TryLoadFromSessionSelectorAsync(
        string rawPath,
        CancellationToken ct)
    {
        var normalized = rawPath.Replace('\\', '/');
        if (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];

        // Case A: explicit artifacts/attachments/<leaf> — strictly session store, never fall back to workspace.
        if (normalized.StartsWith(SessionAttachmentStore.DisplayPrefix + "/", StringComparison.OrdinalIgnoreCase))
        {
            if (_sessions is not { HistoryEnabled: true } || _origin is null)
                return (null, "No managed session is active for 'artifacts/attachments/' selectors.", AllowWorkspaceFallback: false);

            var result = await _sessions.LoadOriginAttachmentSelectorDetailedAsync(_origin, normalized, includeHeif: true, ct)
                .ConfigureAwait(false);
            if (result.Status == SessionAttachmentLoadStatus.Loaded && result.Attachment is not null)
            {
                var displayPath = $"{SessionAttachmentStore.DisplayPrefix}/{result.Attachment.Name}";
                return (new StagedAttachment(result.Attachment, displayPath, result.Attachment.Data.Length), null, AllowWorkspaceFallback: false);
            }
            return (null, result.Error ?? $"Invalid session attachment selector '{TerminalSanitizer.SanitizeSingleLine(rawPath, 160)}'.", AllowWorkspaceFallback: false);
        }

        // Case B: shorthand attachments/<leaf> — try managed session first; fall back to workspace ONLY on verified NotFound.
        const string shortPrefix = SessionAttachmentStore.SubdirectoryName + "/";
        if (!normalized.StartsWith(shortPrefix, StringComparison.OrdinalIgnoreCase))
            return (null, null, AllowWorkspaceFallback: false);

        var remainder = normalized[shortPrefix.Length..];
        if (remainder.Length == 0 || remainder.Contains('/') || remainder.Contains("..", StringComparison.Ordinal) ||
            !SessionAttachmentStore.IsSafeLeafFileName(remainder) ||
            remainder.StartsWith('.') || remainder.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            return (null, $"Invalid attachment selector '{TerminalSanitizer.SanitizeSingleLine(rawPath, 160)}'.", AllowWorkspaceFallback: false);
        }

        if (_sessions is not { HistoryEnabled: true } || _origin is null)
            return (null, null, AllowWorkspaceFallback: true);

        var canonicalSelector = $"{SessionAttachmentStore.DisplayPrefix}/{remainder}";
        var detailed = await _sessions.LoadOriginAttachmentSelectorDetailedAsync(_origin, canonicalSelector, includeHeif: true, ct)
            .ConfigureAwait(false);
        if (detailed.Status == SessionAttachmentLoadStatus.Loaded && detailed.Attachment is not null)
            return (new StagedAttachment(detailed.Attachment, canonicalSelector, detailed.Attachment.Data.Length), null, AllowWorkspaceFallback: false);

        if (detailed.Status == SessionAttachmentLoadStatus.NotFound)
            return (null, null, AllowWorkspaceFallback: true);

        // Unsafe, symlinked, unreadable, or corrupt session attachment fails closed — never substitute a workspace file.
        return (null, detailed.Error ?? $"Offloaded attachment '{canonicalSelector}' is unavailable.", AllowWorkspaceFallback: false);
    }

    private bool TryLoadFromWorkspace(
        string rawPath,
        CancellationToken ct,
        out StagedAttachment? loaded,
        out string? error)
    {
        loaded = null;
        error = null;
        ct.ThrowIfCancellationRequested();

        if (!TryExtractConfinedRelativeSegments(rawPath, out var segments, out var displayRelative, out error))
            return false;

        var leafName = segments[^1];
        var mediaType = ImageAttachmentValidation.InferMediaType(leafName, includeHeif: true);
        if (mediaType is null)
        {
            error = $"Unsupported attachment type for '{displayRelative}'. Supported extensions: " +
                    $"{string.Join(", ", ImageAttachmentValidation.SupportedExtensions)}.";
            return false;
        }

        // Open every ancestor directory component and the leaf file strictly relative to _workDirectory
        // via pinned no-follow handles so an ancestor symlink swap cannot escape the workspace.
        var parentSegments = segments.Length == 1 ? Array.Empty<string>() : segments[..^1];
        if (!SessionFileBoundary.OwnedDirectoryHandle.TryOpenNested(
                _workDirectory,
                parentSegments,
                out var dirHandle,
                createMissing: false,
                trustedHomePath: null))
        {
            // Distinguish missing parent directory from symlink/reparse escape cleanly without opening it.
            error = $"Attachment path '{displayRelative}' was not found or contains a symlink or reparse point.";
            return false;
        }

        byte[] data;
        using (dirHandle!)
        {
            if (!dirHandle.TryOpenRegularFileForRead(leafName, out var stream, out var isMissing) ||
                stream is null)
            {
                error = isMissing
                    ? $"Attachment file '{displayRelative}' was not found in the workspace."
                    : $"Attachment file '{displayRelative}' is not a safe regular file (symlink or special file refused).";
                return false;
            }

            using (stream)
            {
                try
                {
                    if (!stream.CanSeek)
                    {
                        error = $"Attachment '{displayRelative}' is not a regular seekable file.";
                        return false;
                    }

                    var length = stream.Length;
                    if (length <= 0)
                    {
                        error = $"Attachment file '{displayRelative}' is empty.";
                        return false;
                    }

                    if (length > ImageAttachmentValidation.MaxTotalBytes)
                    {
                        error = $"Attachment '{displayRelative}' ({AttachmentInputLoader.FormatBytes(length)}) exceeds the " +
                                $"{AttachmentInputLoader.FormatBytes(ImageAttachmentValidation.MaxTotalBytes)} limit.";
                        return false;
                    }

                    var isHeif = mediaType is "image/heic" or "image/heif";
                    using var buffer = new MemoryStream((int)Math.Min(length, 256 * 1024));
                    var headerRead = 0;
                    if (!isHeif)
                    {
                        // Fail fast on standard image/PDF signatures before allocating the full buffer.
                        var header = new byte[Math.Min(16, (int)length)];
                        while (headerRead < header.Length)
                        {
                            ct.ThrowIfCancellationRequested();
                            var n = stream.Read(header, headerRead, header.Length - headerRead);
                            if (n == 0)
                                break;
                            headerRead += n;
                        }

                        if (headerRead == 0 || !ImageAttachmentValidation.HasValidSignature(header.AsSpan(0, headerRead), mediaType))
                        {
                            error = $"Attachment '{displayRelative}' content does not match a valid {mediaType} file signature.";
                            return false;
                        }

                        buffer.Write(header, 0, headerRead);
                    }

                    long totalRead = headerRead;
                    var chunk = new byte[64 * 1024];
                    int read;
                    while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        totalRead += read;
                        if (totalRead > ImageAttachmentValidation.MaxTotalBytes)
                        {
                            error = $"Attachment '{displayRelative}' exceeds the " +
                                    $"{AttachmentInputLoader.FormatBytes(ImageAttachmentValidation.MaxTotalBytes)} limit.";
                            return false;
                        }
                        buffer.Write(chunk, 0, read);
                    }

                    data = buffer.ToArray();

                    // HEIC/HEIF ftyp boxes can exceed 16 bytes; validate against the full bounded buffer.
                    if (isHeif && (data.Length == 0 || !ImageAttachmentValidation.HasValidSignature(data, mediaType)))
                    {
                        error = $"Attachment '{displayRelative}' content does not match a valid {mediaType} file signature.";
                        return false;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
                {
                    error = $"Could not read attachment '{displayRelative}': {TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}";
                    return false;
                }
            }
        }

        var leafDisplayName = ImageAttachmentValidation.SanitizeDisplayName(leafName) ?? displayRelative;
        loaded = new StagedAttachment(
            new ImageAttachment
            {
                Data = data,
                MediaType = mediaType,
                Name = leafDisplayName,
            },
            displayRelative,
            data.Length);
        return true;
    }

    /// <summary>
    /// Validates raw segments BEFORE any canonicalization and returns only a relative segment array
    /// rooted at <see cref="_workDirectory"/>. Rooted inputs must match <see cref="_virtualWorkDirectory"/>
    /// or match <see cref="_workDirectory"/> ordinally (never opening a caller-supplied absolute spelling,
    /// protecting case-sensitive volumes on macOS/Windows).
    /// </summary>
    private bool TryExtractConfinedRelativeSegments(
        string rawPath,
        out string[] segments,
        out string displayRelative,
        out string? error)
    {
        segments = [];
        displayRelative = string.Empty;
        error = null;

        var candidate = rawPath.Replace('\\', '/');
        if (candidate.StartsWith("./", StringComparison.Ordinal))
            candidate = candidate[2..];

        // 1. Container virtual workdir mapping (e.g., /workspace/docs/ui.png -> docs/ui.png).
        if (_virtualWorkDirectory is not null && candidate.StartsWith('/'))
        {
            var virtualRoot = _virtualWorkDirectory.Replace('\\', '/').TrimEnd('/');
            if (virtualRoot.Length > 0 && candidate.StartsWith(virtualRoot + "/", StringComparison.Ordinal))
            {
                candidate = candidate[(virtualRoot.Length + 1)..];
            }
            else if (string.Equals(candidate, virtualRoot, StringComparison.Ordinal))
            {
                error = "Attachment path must point to a file, not the workspace root.";
                return false;
            }
        }

        // 2. Reject arbitrary rooted/drive/UNC host paths; allow exact ordinal prefix match inside _workDirectory.
        var isRooted = Path.IsPathRooted(candidate) ||
                       candidate.StartsWith('/') ||
                       (candidate.Length >= 2 && candidate[1] == ':' && char.IsAsciiLetter(candidate[0]));
        if (isRooted)
        {
            var normalizedRoot = _workDirectory.Replace('\\', '/').TrimEnd('/');
            if (normalizedRoot.Length > 0 && candidate.StartsWith(normalizedRoot + "/", StringComparison.Ordinal))
            {
                candidate = candidate[(normalizedRoot.Length + 1)..];
            }
            else
            {
                error = $"Attachment path '{TerminalSanitizer.SanitizeSingleLine(rawPath, 160)}' is outside the workspace directory.";
                return false;
            }
        }

        // 3. Validate every raw segment BEFORE any Path.GetFullPath normalization so raw '..' is always refused.
        if (string.IsNullOrEmpty(candidate))
        {
            error = "Attachment path must not be empty.";
            return false;
        }

        var parts = candidate.Split('/', StringSplitOptions.None);
        foreach (var segment in parts)
        {
            if (segment.Length == 0 || segment == "." || segment == ".." ||
                segment.Contains(':', StringComparison.Ordinal) ||
                segment[^1] is '.' or ' ' ||
                segment.Any(char.IsControl) ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                error = $"Attachment path contains invalid or traversal segment '{TerminalSanitizer.SanitizeSingleLine(segment, 64)}'.";
                return false;
            }

            var stem = segment.Split('.', 2)[0];
            if (WindowsReservedNames.Contains(stem))
            {
                error = $"Attachment path segment '{TerminalSanitizer.SanitizeSingleLine(segment, 64)}' is a reserved device name.";
                return false;
            }
        }

        segments = parts;
        displayRelative = string.Join('/', parts);
        return true;
    }

    private static string Fail(string message, string displayPath)
    {
        SessionArtifactFactsContext.PublishAttachment(new AttachmentRenderFacts(
            string.IsNullOrWhiteSpace(displayPath) ? "?" : displayPath,
            string.Empty,
            0,
            Failed: true));
        return $"Error: {message}";
    }
}
