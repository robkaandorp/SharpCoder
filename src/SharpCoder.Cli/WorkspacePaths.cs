namespace SharpCoder.Cli;

/// <summary>Case rules for canonical workdir keys and safe session-directory containment.</summary>
internal static class WorkspacePaths
{
    /// <summary>Windows filesystems are case-insensitive; Unix filesystems are case-sensitive.</summary>
    public static StringComparer Comparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Canonicalizes a workdir with <see cref="Path.GetFullPath(string)"/>, resolves directory
    /// symlinks where practical, and removes non-root trailing separators.
    /// </summary>
    public static string Canonicalize(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (Directory.Exists(fullPath))
        {
            try
            {
                var target = new DirectoryInfo(fullPath).ResolveLinkTarget(returnFinalTarget: true);
                if (target?.FullName is { Length: > 0 } resolved)
                    fullPath = Path.GetFullPath(resolved);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                           NotSupportedException or System.Security.SecurityException)
            {
                // A best-effort canonical key is preferable to failing startup on an exotic link.
            }
        }

        var root = Path.GetPathRoot(fullPath);
        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 && !string.IsNullOrEmpty(root) ? root : trimmed;
    }

    /// <summary>Resolves a safe folder name beneath the sessions root and rejects traversal.</summary>
    public static string GetSessionDirectory(string sessionsRoot, string name)
    {
        if (!SessionNaming.IsValidFolderName(name, out var error))
            throw new InvalidOperationException($"Invalid managed session name '{name}': {error}");

        var root = Path.GetFullPath(sessionsRoot);
        var fullPath = Path.GetFullPath(Path.Combine(root, name));
        if (!IsAtOrUnder(fullPath, root) || string.Equals(fullPath, root, StringComparison.Ordinal))
            throw new InvalidOperationException($"Managed session folder escapes '{root}': '{name}'.");
        return fullPath;
    }

    /// <summary>True when <paramref name="path"/> equals or is beneath <paramref name="root"/>.</summary>
    public static bool IsAtOrUnder(string path, string root)
    {
        var fullPath = Path.GetFullPath(path);
        var fullRoot = Path.GetFullPath(root);
        var relative = Path.GetRelativePath(fullRoot, fullPath);
        return relative != ".." &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
               !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal) &&
               !Path.IsPathRooted(relative);
    }
}
