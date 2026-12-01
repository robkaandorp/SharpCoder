namespace SharpCoder.Cli;

/// <summary>
/// Safe path resolution and bounded enumeration for files under one managed session's
/// <c>artifacts/</c> directory. Existing workdir file tools are deliberately not extended;
/// these rules are CLI-only and never allow an artifact path to escape its session folder.
/// </summary>
internal static class SessionArtifactPaths
{
    public const int MaxPathChars = 260;

    public static readonly IReadOnlySet<string> AllowedExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".md", ".txt", ".json" };

    private static readonly char[] InvalidSegmentChars =
        ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>Resolves a model-supplied relative path to a full path inside <paramref name="root"/>.</summary>
    public static string Resolve(string root, string? relativePath)
    {
        var segments = ValidateRelativePath(relativePath);
        var fullRoot = Path.GetFullPath(root);
        var fullPath = fullRoot;
        foreach (var segment in segments)
            fullPath = Path.Combine(fullPath, segment);
        fullPath = Path.GetFullPath(fullPath);

        var relative = Path.GetRelativePath(fullRoot, fullPath);
        if (relative == "." || !WorkspacePaths.IsAtOrUnder(fullPath, fullRoot))
            throw new ArgumentException("the artifact path escapes the session artifacts directory.");
        if (!HasNoReparsePoints(fullRoot, fullPath))
            throw new ArgumentException("the artifact path contains a symlink or reparse point.");
        return fullPath;
    }

    /// <summary>Validates the lexical shape of a relative artifact path and returns its segments.</summary>
    public static string[] ValidateRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException("an artifact path is required.");
        if (relativePath.Length > MaxPathChars)
            throw new ArgumentException($"artifact paths must be at most {MaxPathChars} characters.");
        if (relativePath.Any(char.IsControl))
            throw new ArgumentException("artifact paths cannot contain terminal-control characters.");
        if (Path.IsPathRooted(relativePath))
            throw new ArgumentException("artifact paths must be relative to the session artifacts directory.");

        var normalized = relativePath.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.EndsWith('/'))
            throw new ArgumentException("artifact paths must not start or end with a separator.");

        var segments = normalized.Split('/', StringSplitOptions.None);
        if (segments.Length == 0 || segments.Any(string.IsNullOrEmpty) ||
            segments.Any(segment => segment is "." or ".."))
        {
            throw new ArgumentException("artifact paths cannot contain empty, '.' or '..' segments.");
        }

        foreach (var segment in segments)
        {
            if (segment.Any(char.IsControl) ||
                segment.IndexOfAny(InvalidSegmentChars) >= 0 ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                segment.Trim() != segment ||
                segment[^1] is '.' or ' ')
            {
                throw new ArgumentException("artifact path segments contain invalid or unsafe characters.");
            }
        }

        if (!AllowedExtensions.Contains(Path.GetExtension(segments[^1])))
            throw new ArgumentException("only .md, .txt and .json artifacts are allowed.");
        return segments;
    }

    /// <summary>True when no existing segment from <paramref name="root"/> to <paramref name="fullPath"/> is a reparse point.</summary>
    public static bool HasNoReparsePoints(string root, string fullPath)
    {
        var fullRoot = Path.GetFullPath(root);
        var full = Path.GetFullPath(fullPath);
        var relative = Path.GetRelativePath(fullRoot, full);
        if (relative == "." || !WorkspacePaths.IsAtOrUnder(full, fullRoot))
            return false;
        // The artifacts root itself can be replaced with a symlink/junction after startup.
        // Reject it as well as every segment below it, otherwise List/Read/Write would follow
        // a reparse point outside the session folder.
        if (!Directory.Exists(fullRoot) || IsReparsePoint(fullRoot))
            return false;

        var current = fullRoot;
        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            catch (FileNotFoundException)
            {
                // A missing leaf is fine; parent directories are checked independently.
            }
            catch (DirectoryNotFoundException)
            {
                // A missing parent is fine; its later segments cannot exist either.
            }
            catch (Exception ex) when (IsMetadataError(ex))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Returns a stable, slash-separated path for display without revealing the full home path.</summary>
    public static string GetDisplayRelative(string root, string fullPath) =>
        Path.GetRelativePath(root, fullPath).Replace('\\', '/');

    /// <summary>True for an allowed, regular-looking artifact filename.</summary>
    public static bool IsAllowedFile(string path)
    {
        var name = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }
        return AllowedExtensions.Contains(Path.GetExtension(name));
    }

    /// <summary>True for a reparse point or an entry whose attributes cannot be read safely.</summary>
    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (IsMetadataError(ex))
        {
            return true;
        }
    }

    /// <summary>
    /// Enumerates allowed regular files recursively, skipping reparse-point files/directories.
    /// The result is bounded to <paramref name="maxEntries"/>; <paramref name="truncated"/> is set
    /// when another allowed file was found beyond that cap.
    /// </summary>
    public static IReadOnlyList<string> EnumerateFiles(string root, int maxEntries, out bool truncated)
    {
        var results = new List<string>();
        truncated = false;
        var fullRoot = Path.GetFullPath(root);
        if (!Directory.Exists(fullRoot) || IsReparsePoint(fullRoot))
            return results;

        var pending = new Stack<string>();
        pending.Push(fullRoot);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            string[] files;
            string[] directories;
            try
            {
                files = Directory.GetFiles(directory);
                directories = Directory.GetDirectories(directory);
            }
            catch (Exception ex) when (IsMetadataError(ex))
            {
                continue;
            }

            foreach (var file in files)
            {
                if (IsReparsePoint(file) || !IsAllowedFile(file))
                    continue;
                if (results.Count >= maxEntries)
                {
                    truncated = true;
                    break;
                }
                results.Add(file);
            }
            if (truncated)
                break;

            foreach (var child in directories)
            {
                if (!IsReparsePoint(child))
                    pending.Push(child);
            }
        }
        return results;
    }

    private static bool IsMetadataError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException or InvalidOperationException or System.Security.SecurityException;
}
