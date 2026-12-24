using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace SharpCoder.Cli;

/// <summary>Result of extracting inline <c>@path</c> / <c>@"path with spaces"</c> attachment references from a prompt.</summary>
internal sealed record PromptAttachmentParseResult(
    string PromptText,
    IReadOnlyList<StagedAttachment> Attachments,
    IReadOnlyList<string> Errors)
{
    public bool Succeeded => Errors.Count == 0;
}

/// <summary>
/// Extracts inline <c>@path</c>, <c>@"path with spaces"</c>, and <c>@'path with spaces'</c> media references from user prompts.
/// Matches only when <c>@</c> is at the start of the prompt or preceded by whitespace (never email
/// addresses like <c>user@example.com</c>), outside inline backticks and CommonMark fenced code
/// blocks (<c>```</c> / <c>~~~</c> with up to 3 leading spaces and matching delimiter/length).
/// Use <c>\@path</c> to pass a literal <c>@path</c> without attaching.
/// </summary>
internal static class PromptAttachmentParser
{
    private static readonly char[] TrailingPunctuation = [',', '.', ';', ':', '!', '?', ')', ']', '}', '>', '\'', '"'];

    /// <summary>
    /// Parses <paramref name="prompt"/> using default global count/byte limits.
    /// </summary>
    public static PromptAttachmentParseResult Parse(string prompt, string workDirectory) =>
        Parse(
            prompt,
            workDirectory,
            alreadyStagedPaths: null,
            remainingCount: ImageAttachmentValidation.MaxAttachmentCount,
            remainingBytes: ImageAttachmentValidation.MaxTotalBytes,
            ct: default);

    /// <summary>
    /// Parses <paramref name="prompt"/>, resolves and deduplicates referenced media files against
    /// <paramref name="alreadyStagedPaths"/> before reading, enforces <paramref name="remainingCount"/>
    /// and <paramref name="remainingBytes"/> during loading, and returns the rewritten prompt text
    /// with readable filenames preserved alongside the loaded attachments.
    /// </summary>
    public static PromptAttachmentParseResult Parse(
        string prompt,
        string workDirectory,
        IReadOnlyCollection<string>? alreadyStagedPaths,
        int remainingCount,
        long remainingBytes,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(prompt) || !prompt.Contains('@', StringComparison.Ordinal))
            return new PromptAttachmentParseResult(prompt, [], []);

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seenResolvedPaths = new HashSet<string>(pathComparer);
        if (alreadyStagedPaths is not null)
        {
            foreach (var staged in alreadyStagedPaths)
                seenResolvedPaths.Add(staged);
        }

        var displayNamesByResolvedPath = new Dictionary<string, string>(pathComparer);
        var output = new StringBuilder(prompt.Length);
        var attachments = new List<StagedAttachment>();
        var errors = new List<string>();

        var inFence = false;
        var fenceChar = '\0';
        var fenceLength = 0;
        var inInlineCode = false;
        var inlineFenceLength = 0;
        var currentRemainingCount = remainingCount;
        var currentRemainingBytes = remainingBytes;

        var i = 0;
        while (i < prompt.Length)
        {
            ct.ThrowIfCancellationRequested();

            // Check CommonMark fenced code blocks (0-3 leading spaces, >=3 backticks or tildes).
            if (!inInlineCode && IsLineStart(prompt, i) &&
                TryMatchFenceLine(prompt, i, out var lineFenceChar, out var lineFenceLen, out var lineEnd))
            {
                if (!inFence)
                {
                    inFence = true;
                    fenceChar = lineFenceChar;
                    fenceLength = lineFenceLen;
                    output.Append(prompt, i, lineEnd - i);
                    i = lineEnd;
                    continue;
                }

                if (lineFenceChar == fenceChar && lineFenceLen >= fenceLength &&
                    IsOnlyHorizontalWhitespace(prompt, i + GetFencePrefixLength(prompt, i, lineFenceChar, lineFenceLen), lineEnd))
                {
                    inFence = false;
                    fenceChar = '\0';
                    fenceLength = 0;
                    output.Append(prompt, i, lineEnd - i);
                    i = lineEnd;
                    continue;
                }
            }

            var ch = prompt[i];

            if (!inFence && ch == '`')
            {
                var run = CountRun(prompt, i, '`');
                if (!inInlineCode)
                {
                    inInlineCode = true;
                    inlineFenceLength = run;
                }
                else if (run == inlineFenceLength)
                {
                    inInlineCode = false;
                    inlineFenceLength = 0;
                }
                output.Append(prompt, i, run);
                i += run;
                continue;
            }

            // Literal escape: \@foo.png or \@"foo bar.png" emits @... without attaching.
            if (!inFence && !inInlineCode && ch == '\\' && i + 1 < prompt.Length && prompt[i + 1] == '@' &&
                (i == 0 || char.IsWhiteSpace(prompt[i - 1])))
            {
                output.Append('@');
                i += 2;
                continue;
            }

            if (inFence || inInlineCode || ch != '@')
            {
                output.Append(ch);
                i++;
                continue;
            }

            // Must be preceded by start-of-input or whitespace (never email addresses / identifiers).
            if (i > 0 && !char.IsWhiteSpace(prompt[i - 1]))
            {
                output.Append(ch);
                i++;
                continue;
            }

            if (TryMatchQuotedToken(prompt, i, out var quotedPath, out var endAfterQuote))
            {
                var hasMediaExt = ImageAttachmentValidation.InferMediaType(quotedPath, includeHeif: true) is not null;
                var matchedBySignature = false;
                if (!hasMediaExt)
                {
                    try
                    {
                        var resolvedProbe = AttachmentInputLoader.ResolveHumanPath(quotedPath, workDirectory);
                        matchedBySignature = AttachmentInputLoader.TryPeekMediaType(resolvedProbe, out _);
                    }
                    catch
                    {
                        matchedBySignature = false;
                    }
                }

                if (hasMediaExt || matchedBySignature)
                {
                    HandleMatchedPath(
                        quotedPath,
                        workDirectory,
                        allowSignatureOnly: matchedBySignature,
                        output,
                        attachments,
                        seenResolvedPaths,
                        displayNamesByResolvedPath,
                        errors,
                        ref currentRemainingCount,
                        ref currentRemainingBytes,
                        ct);
                    i = endAfterQuote;
                    continue;
                }

                output.Append(prompt, i, endAfterQuote - i);
                i = endAfterQuote;
                continue;
            }

            if (TryMatchUnquotedToken(prompt, i, out var unquotedPath, out var endIndex))
            {
                HandleMatchedPath(
                    unquotedPath,
                    workDirectory,
                    allowSignatureOnly: false,
                    output,
                    attachments,
                    seenResolvedPaths,
                    displayNamesByResolvedPath,
                    errors,
                    ref currentRemainingCount,
                    ref currentRemainingBytes,
                    ct);
                i = endIndex;
                continue;
            }

            output.Append(ch);
            i++;
        }

        if (attachments.Count == 0 && errors.Count == 0)
            return new PromptAttachmentParseResult(prompt, [], []);

        return new PromptAttachmentParseResult(output.ToString(), attachments, errors);
    }

    private static void HandleMatchedPath(
        string rawPath,
        string workDirectory,
        bool allowSignatureOnly,
        StringBuilder output,
        List<StagedAttachment> attachments,
        HashSet<string> seenResolvedPaths,
        Dictionary<string, string> displayNamesByResolvedPath,
        List<string> errors,
        ref int remainingCount,
        ref long remainingBytes,
        CancellationToken ct)
    {
        if (TerminalSanitizer.ContainsControlOrBidi(rawPath))
        {
            errors.Add("Attachment path must not contain control or invisible formatting characters.");
            output.Append(TerminalSanitizer.SanitizeSingleLine(rawPath, 160));
            return;
        }

        string resolvedPath;
        try
        {
            resolvedPath = AttachmentInputLoader.ResolveHumanPath(rawPath, workDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            var safe = TerminalSanitizer.SanitizeSingleLine(rawPath, 160);
            errors.Add($"Invalid attachment path '{safe}': {TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}");
            output.Append(safe);
            return;
        }

        // Deduplicate BEFORE opening or reading bytes so repeating @a.png never re-reads disk.
        if (!seenResolvedPaths.Add(resolvedPath))
        {
            if (displayNamesByResolvedPath.TryGetValue(resolvedPath, out var cachedName))
                output.Append(cachedName);
            else
                output.Append(ImageAttachmentValidation.SanitizeDisplayName(Path.GetFileName(resolvedPath)) ?? rawPath);
            return;
        }

        if (remainingCount <= 0)
        {
            errors.Add($"Too many attachments: maximum is {ImageAttachmentValidation.MaxAttachmentCount} per message.");
            output.Append(rawPath);
            return;
        }

        if (AttachmentInputLoader.TryLoadResolvedFile(
                resolvedPath,
                rawPath,
                remainingBytes,
                allowSignatureOnly,
                ct,
                out var loaded,
                out var error) &&
            loaded is not null)
        {
            attachments.Add(loaded);
            displayNamesByResolvedPath[resolvedPath] = loaded.DisplayName;
            remainingCount--;
            remainingBytes -= loaded.SizeBytes;
            output.Append(loaded.DisplayName);
            return;
        }

        errors.Add(error ?? $"Could not load attachment '{TerminalSanitizer.SanitizeSingleLine(rawPath, 160)}'.");
        output.Append(rawPath);
    }

    private static bool TryMatchQuotedToken(
        string prompt,
        int atIndex,
        out string path,
        out int endIndex)
    {
        path = string.Empty;
        endIndex = atIndex;

        if (atIndex + 2 >= prompt.Length)
            return false;

        var quote = prompt[atIndex + 1];
        if (quote is not ('"' or '\''))
            return false;

        var sb = new StringBuilder();
        var i = atIndex + 2;
        while (i < prompt.Length)
        {
            var ch = prompt[i];
            if (ch is '\n' or '\r')
                return false;

            // Match backslash-escaped quote (e.g. \" or \') while keeping all other backslashes
            // literal for Windows paths.
            if (ch == '\\' && i + 1 < prompt.Length && prompt[i + 1] == quote)
            {
                sb.Append(quote);
                i += 2;
                continue;
            }

            if (ch == quote)
            {
                // PowerShell escapes literal single quotes inside '...' by doubling them ('').
                if (quote == '\'' && i + 1 < prompt.Length && prompt[i + 1] == '\'')
                {
                    sb.Append('\'');
                    i += 2;
                    continue;
                }

                if (sb.Length == 0)
                    return false;

                path = sb.ToString();
                endIndex = i + 1;
                return true;
            }

            sb.Append(ch);
            i++;
        }

        return false;
    }

    private static bool TryMatchUnquotedToken(
        string prompt,
        int atIndex,
        out string path,
        out int endIndex)
    {
        path = string.Empty;
        endIndex = atIndex;

        var start = atIndex + 1;
        if (start >= prompt.Length || char.IsWhiteSpace(prompt[start]) || prompt[start] is '"' or '\'')
            return false;

        var end = start;
        while (end < prompt.Length && !char.IsWhiteSpace(prompt[end]))
            end++;

        var raw = prompt[start..end];
        if (ImageAttachmentValidation.InferMediaType(raw, includeHeif: true) is not null)
        {
            path = raw;
            endIndex = end;
            return true;
        }

        // Strip trailing prose punctuation (e.g., "@ui.png," or "@spec.pdf).") and re-check extension.
        var trimmedEnd = raw.Length;
        while (trimmedEnd > 0 && Array.IndexOf(TrailingPunctuation, raw[trimmedEnd - 1]) >= 0)
        {
            trimmedEnd--;
            var shorter = raw[..trimmedEnd];
            if (ImageAttachmentValidation.InferMediaType(shorter, includeHeif: true) is not null)
            {
                path = shorter;
                endIndex = start + trimmedEnd;
                return true;
            }
        }

        return false;
    }

    private static bool IsLineStart(string text, int index) =>
        index == 0 || text[index - 1] is '\n' or '\r';

    private static bool TryMatchFenceLine(
        string text,
        int lineStart,
        out char fenceChar,
        out int fenceLength,
        out int lineEnd)
    {
        fenceChar = '\0';
        fenceLength = 0;
        lineEnd = lineStart;

        var pos = lineStart;
        var spaces = 0;
        while (pos < text.Length && text[pos] == ' ' && spaces < 3)
        {
            pos++;
            spaces++;
        }

        if (pos >= text.Length || text[pos] is not ('`' or '~'))
            return false;

        var marker = text[pos];
        var run = CountRun(text, pos, marker);
        if (run < 3)
            return false;

        var end = pos + run;
        while (end < text.Length && text[end] is not ('\n' or '\r'))
            end++;
        if (end < text.Length)
        {
            if (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n')
                end += 2;
            else
                end++;
        }

        fenceChar = marker;
        fenceLength = run;
        lineEnd = end;
        return true;
    }

    private static int GetFencePrefixLength(string text, int lineStart, char fenceChar, int fenceLen)
    {
        var pos = lineStart;
        while (pos < text.Length && text[pos] == ' ')
            pos++;
        return (pos - lineStart) + fenceLen;
    }

    private static bool IsOnlyHorizontalWhitespace(string text, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            var ch = text[i];
            if (ch is not (' ' or '\t' or '\r' or '\n'))
                return false;
        }
        return true;
    }

    private static int CountRun(string text, int start, char ch)
    {
        var count = 0;
        while (start + count < text.Length && text[start + count] == ch)
            count++;
        return count;
    }
}
