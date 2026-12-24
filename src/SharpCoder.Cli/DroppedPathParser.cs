using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SharpCoder.Cli;

/// <summary>
/// Detects whether bracketed-paste / burst input consists exclusively of one or more local file
/// paths pointing to existing supported image or PDF files (drag-and-drop). Supports Windows
/// double-quoted paths (<c>"C:\path\img.png"</c>), PowerShell single-quoted paths
/// (<c>'C:\path\img.png'</c>, with <c>''</c> escaping), POSIX shell-escaped paths
/// (<c>/path/my\ img.png</c>), and <c>file://</c> URIs.
/// All syntax, UNC/device rejections, count capping, and deduplication run BEFORE any
/// filesystem existence probe so pasting normal text can never stall on SMB or network I/O.
/// </summary>
internal static class DroppedPathParser
{
    private const int MaxCandidateTokens = ImageAttachmentValidation.MaxAttachmentCount * 4;

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Attempts to parse <paramref name="pasteText"/> as one or more existing supported image/PDF
    /// file paths. Returns <see langword="false"/> if empty, exceeds candidate cap, contains unsafe
    /// controls or UNC/device paths, or if ANY token does not resolve to an existing supported media file.
    /// </summary>
    public static bool TryParseMediaPaths(
        string? pasteText,
        string? workDirectory,
        out List<string> resolvedPaths)
    {
        resolvedPaths = [];
        if (string.IsNullOrWhiteSpace(pasteText))
            return false;

        var normalized = ReplInputBuffer.NormalizeLineEndings(pasteText);
        foreach (var line in normalized.Split('\n'))
        {
            if (TerminalSanitizer.ContainsControlOrBidi(line.Replace("\t", string.Empty, StringComparison.Ordinal)))
                return false;
        }

        // Phase 1: Pure, zero-I/O tokenization, syntax validation, UNC/device rejection, and deduplication.
        var rawTokens = TokenizePaste(normalized);
        if (rawTokens.Count == 0 || rawTokens.Count > MaxCandidateTokens)
            return false;

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seenCandidates = new HashSet<string>(pathComparer);
        var uniqueCandidates = new List<string>(Math.Min(rawTokens.Count, ImageAttachmentValidation.MaxAttachmentCount * 2));
        var effectiveWorkDir = string.IsNullOrWhiteSpace(workDirectory)
            ? Directory.GetCurrentDirectory()
            : workDirectory;

        foreach (var rawToken in rawTokens)
        {
            if (!TryDecodeCandidatePath(rawToken, out var candidate))
                return false;

            if (IsUncOrDevicePath(candidate))
                return false;

            if (ImageAttachmentValidation.InferMediaType(candidate, includeHeif: true) is null)
                return false;

            if (seenCandidates.Add(candidate))
                uniqueCandidates.Add(candidate);
        }

        if (uniqueCandidates.Count == 0)
            return false;

        // Phase 2: Resolve and check existence ONLY after every token passed pure checks.
        var seenResolved = new HashSet<string>(pathComparer);
        foreach (var candidate in uniqueCandidates)
        {
            string resolved;
            try
            {
                resolved = ResolveLocalNoNetwork(candidate, effectiveWorkDir);
            }
            catch
            {
                resolvedPaths.Clear();
                return false;
            }

            if (IsUncOrDevicePath(resolved) || !File.Exists(resolved))
            {
                resolvedPaths.Clear();
                return false;
            }

            if (seenResolved.Add(resolved))
                resolvedPaths.Add(resolved);
        }

        return resolvedPaths.Count > 0;
    }

    private static string ResolveLocalNoNetwork(string candidate, string workDirectory)
    {
        var expanded = AttachmentInputLoader.ExpandUserHome(candidate);
        if (Path.IsPathRooted(expanded))
            return Path.GetFullPath(expanded);

        var workRoot = Path.GetFullPath(workDirectory);
        var fromWorkdir = Path.GetFullPath(Path.Combine(workRoot, expanded));
        if (!IsUncOrDevicePath(fromWorkdir) && File.Exists(fromWorkdir))
            return fromWorkdir;

        var cwd = Path.GetFullPath(Directory.GetCurrentDirectory());
        if (!string.Equals(cwd, workRoot, StringComparison.OrdinalIgnoreCase))
        {
            var fromCwd = Path.GetFullPath(Path.Combine(cwd, expanded));
            if (!IsUncOrDevicePath(fromCwd) && File.Exists(fromCwd))
                return fromCwd;
        }

        return fromWorkdir;
    }

    internal static bool IsUncOrDevicePath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return true;

        // Reject Windows UNC (\\server\share, //server/share) and device namespaces (\\.\, \\?\).
        if (path.StartsWith("\\\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        var leaf = Path.GetFileName(path);
        if (!string.IsNullOrEmpty(leaf))
        {
            var stem = leaf.Split('.', 2)[0];
            if (WindowsReservedNames.Contains(stem))
                return true;
        }

        return false;
    }

    private static List<string> TokenizePaste(string normalized)
    {
        var tokens = new List<string>();
        var lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            // Keep a single file:// URI line intact.
            if (line.StartsWith("file://", StringComparison.OrdinalIgnoreCase) && !ContainsUnencodedSpace(line))
            {
                tokens.Add(line);
                if (tokens.Count > MaxCandidateTokens)
                    return [];
                continue;
            }

            // Pure single-line unquoted path with spaces (only if it has a media extension and is not UNC/device).
            // Existence is verified in Phase 2 after all tokens pass pure checks.
            if (LooksLikeSingleUnquotedMediaPathWithSpaces(line))
            {
                tokens.Add(line);
                if (tokens.Count > MaxCandidateTokens)
                    return [];
                continue;
            }

            if (!TrySplitLineTokens(line, out var lineTokens))
                return [];

            tokens.AddRange(lineTokens);
            if (tokens.Count > MaxCandidateTokens)
                return [];
        }

        return tokens;
    }

    private static bool ContainsUnencodedSpace(string value) =>
        value.IndexOf(' ') >= 0 || value.IndexOf('\t') >= 0;

    private static bool LooksLikeSingleUnquotedMediaPathWithSpaces(string line)
    {
        if (line[0] is '"' or '\'')
            return false;
        if (line.IndexOf(' ') < 0 && line.IndexOf('\t') < 0)
            return false;
        if (IsUncOrDevicePath(line))
            return false;
        if (ImageAttachmentValidation.InferMediaType(line, includeHeif: true) is null)
            return false;
        // Must look like an absolute path (Windows drive C:\... or POSIX /... or ~/...) and not contain
        // obvious POSIX shell-escape spaces (which TrySplitLineTokens handles cleanly).
        if (line.Contains("\\ ", StringComparison.Ordinal))
            return false;
        return line.StartsWith('/') || line.StartsWith("~/") || line.StartsWith("~\\") ||
               (line.Length >= 3 && char.IsAsciiLetter(line[0]) && line[1] == ':' && line[2] is '\\' or '/');
    }

    private static bool TrySplitLineTokens(string line, out List<string> tokens)
    {
        tokens = [];
        var current = new StringBuilder();
        char? quote = null;
        var hasToken = false;
        var isWindowsDriveToken = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];

            if (quote is not null)
            {
                if (ch == '\\' && i + 1 < line.Length && line[i + 1] == quote.Value)
                {
                    current.Append(quote.Value);
                    i++;
                    continue;
                }

                if (ch == quote.Value)
                {
                    if (quote.Value == '\'' && i + 1 < line.Length && line[i + 1] == '\'')
                    {
                        current.Append('\'');
                        i++;
                        continue;
                    }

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

            if (current.Length == 1 && char.IsAsciiLetter(current[0]) && ch == ':')
                isWindowsDriveToken = true;

            if (!isWindowsDriveToken && ch == '\\' && i + 1 < line.Length)
            {
                var next = line[i + 1];
                if (next is ' ' or '\t' or '(' or ')' or '[' or ']' or '\'' or '"' or '\\' or '&' or ';' or '$' or '`' or '!' or '#')
                {
                    current.Append(next);
                    hasToken = true;
                    i++;
                    continue;
                }
            }

            if (char.IsWhiteSpace(ch))
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                    isWindowsDriveToken = false;
                }
                continue;
            }

            current.Append(ch);
            hasToken = true;
        }

        if (quote is not null)
            return false;

        if (hasToken)
            tokens.Add(current.ToString());

        return true;
    }

    private static bool TryDecodeCandidatePath(string token, out string candidatePath)
    {
        candidatePath = string.Empty;
        if (string.IsNullOrEmpty(token))
            return false;

        if (token.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(token, UriKind.Absolute, out var uri) || !uri.IsFile || uri.IsUnc)
                return false;

            var local = uri.LocalPath;
            if (string.IsNullOrWhiteSpace(local))
                return false;

            candidatePath = local;
            return true;
        }

        candidatePath = token;
        return true;
    }
}
