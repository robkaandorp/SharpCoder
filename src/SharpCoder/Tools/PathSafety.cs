using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SharpCoder.Tools;

/// <summary>
/// Shared helper for confining paths to the agent work directory, including optional virtual
/// (container) workdir translation and symlink/reparse-point containment checks.
/// </summary>
internal static class PathSafety
{
    private static readonly StringComparison PathComparison =
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    /// <summary>
    /// Resolves <paramref name="path"/> against <paramref name="workingDirectory"/> and returns the
    /// canonicalized full path when it is contained within the working directory root (boundary-safe:
    /// the path must equal the root or sit beneath a directory separator boundary) and does not escape
    /// via any symlink or reparse point, or <c>null</c> when the path escapes the root.
    /// </summary>
    /// <param name="workingDirectory">Host working directory root.</param>
    /// <param name="path">Relative, host-absolute, or (when <paramref name="virtualWorkDirectory"/> is set) virtual-root-absolute path.</param>
    /// <param name="virtualWorkDirectory">Optional POSIX virtual workdir (e.g. <c>/workspace</c>) mapped to <paramref name="workingDirectory"/>.</param>
    internal static string? ResolveWithinRoot(
        string workingDirectory,
        string path,
        string? virtualWorkDirectory = null)
    {
        var mappedPath = TryMapVirtualPath(workingDirectory, path, virtualWorkDirectory);
        if (mappedPath is null)
            return null;

        var fullPath = Path.GetFullPath(
            Path.IsPathRooted(mappedPath) ? mappedPath : Path.Combine(workingDirectory, mappedPath));
        var canonicalRoot = Path.GetFullPath(workingDirectory);

        if (!IsLexicallyWithinRoot(canonicalRoot, fullPath))
            return null;

        if (!AreReparsePointsContained(canonicalRoot, fullPath))
            return null;

        return fullPath;
    }

    /// <summary>
    /// Maps a virtual POSIX path (for example <c>/workspace/src/Foo.cs</c>) to the host
    /// <paramref name="workingDirectory"/> when <paramref name="virtualWorkDirectory"/> is configured.
    /// Returns <paramref name="path"/> unchanged when no virtual root is configured or the path is not
    /// rooted in a POSIX virtual path; returns <c>null</c> when a virtual root is configured and the
    /// path is a POSIX absolute path outside that virtual root (for example <c>/etc/passwd</c>).
    /// </summary>
    internal static string? TryMapVirtualPath(
        string workingDirectory,
        string path,
        string? virtualWorkDirectory)
    {
        if (string.IsNullOrWhiteSpace(virtualWorkDirectory) || string.IsNullOrEmpty(path))
            return path;

        var normalizedVirtual = NormalizePosixRoot(virtualWorkDirectory);
        if (normalizedVirtual is null)
            return path;

        var normalizedInput = path.Replace('\\', '/');
        if (!normalizedInput.StartsWith('/'))
            return path;

        // Avoid breaking UNC paths (//server/share) on Windows when someone passes a host path.
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && normalizedInput.StartsWith("//", StringComparison.Ordinal))
            return path;

        var collapsed = CollapsePosixPath(normalizedInput);
        if (collapsed is null)
            return null;

        var virtualExact = normalizedVirtual.Length > 1
            ? normalizedVirtual.TrimEnd('/')
            : normalizedVirtual;
        var virtualBoundary = virtualExact == "/" ? "/" : virtualExact + "/";

        if (string.Equals(collapsed, virtualExact, StringComparison.Ordinal))
            return workingDirectory;

        if (collapsed.StartsWith(virtualBoundary, StringComparison.Ordinal))
        {
            var relativePosix = collapsed[virtualBoundary.Length..];
            var relativeHost = relativePosix.Replace('/', Path.DirectorySeparatorChar);
            return Path.Combine(workingDirectory, relativeHost);
        }

        // On Linux/macOS a host absolute path under workingDirectory also starts with '/'.
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
            IsLexicallyWithinRoot(Path.GetFullPath(workingDirectory), Path.GetFullPath(path)))
        {
            return path;
        }

        return null;
    }

    /// <summary>
    /// Verifies that no existing segment between <paramref name="canonicalRoot"/> and
    /// <paramref name="fullPath"/> is a symlink/reparse point whose target escapes
    /// <paramref name="canonicalRoot"/>.
    /// </summary>
    internal static bool AreReparsePointsContained(string canonicalRoot, string fullPath)
    {
        if (!Directory.Exists(canonicalRoot))
            return true;

        var resolvedRoot = ResolveFinalDirectoryTarget(canonicalRoot) ?? canonicalRoot;
        var relative = Path.GetRelativePath(canonicalRoot, fullPath);
        if (relative == ".")
            return true;

        var current = canonicalRoot;
        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(current);
            }
            catch (FileNotFoundException)
            {
                // Leaf or intermediate segment does not exist yet; remaining segments cannot exist.
                break;
            }
            catch (DirectoryNotFoundException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }

            if ((attrs & FileAttributes.ReparsePoint) == 0)
                continue;

            var target = ResolveFinalLinkTarget(current, (attrs & FileAttributes.Directory) != 0);
            if (target is null)
                return false;

            if (!IsLexicallyWithinRoot(canonicalRoot, target) &&
                !IsLexicallyWithinRoot(resolvedRoot, target))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True when <paramref name="directoryOrFilePath"/> is a symlink/reparse point whose resolved
    /// target escapes <paramref name="workingDirectory"/> (or cannot be resolved). Used during
    /// recursive <c>glob</c>/<c>grep</c> traversal so directory walks cannot follow escaping links.
    /// </summary>
    internal static bool IsEscapingReparsePoint(string workingDirectory, string directoryOrFilePath)
    {
        FileAttributes attrs;
        try
        {
            attrs = File.GetAttributes(directoryOrFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return true;
        }

        if ((attrs & FileAttributes.ReparsePoint) == 0)
            return false;

        var canonicalRoot = Path.GetFullPath(workingDirectory);
        var resolvedRoot = ResolveFinalDirectoryTarget(canonicalRoot) ?? canonicalRoot;
        var target = ResolveFinalLinkTarget(directoryOrFilePath, (attrs & FileAttributes.Directory) != 0);
        if (target is null)
            return true;

        return !IsLexicallyWithinRoot(canonicalRoot, target) &&
               !IsLexicallyWithinRoot(resolvedRoot, target);
    }

    internal static bool IsLexicallyWithinRoot(string canonicalRoot, string fullPath)
    {
        string boundary;
        string rootExact;
        if (EndsWithSeparator(canonicalRoot))
        {
            // The trailing separator already IS the boundary — appending another would produce a
            // doubled separator and falsely reject everything.
            boundary = canonicalRoot;

            // A filesystem root ("/" or "C:\") must never be trimmed: that would turn "/" into ""
            // or "C:\" into "C:", making the prefix match boundary-unsafe.
            rootExact = IsFilesystemRoot(canonicalRoot)
                ? canonicalRoot
                : canonicalRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        else
        {
            boundary = canonicalRoot + Path.DirectorySeparatorChar;
            rootExact = canonicalRoot;
        }

        if (string.Equals(fullPath, rootExact, PathComparison))
        {
            return true;
        }

        return fullPath.StartsWith(boundary, PathComparison);
    }

    private static string? ResolveFinalDirectoryTarget(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
            return resolved is not null ? Path.GetFullPath(resolved.FullName) : Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static string? ResolveFinalLinkTarget(string path, bool isDirectory)
    {
        try
        {
            FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
            if (resolved is null)
                return null;
            return Path.GetFullPath(resolved.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static string? NormalizePosixRoot(string virtualWorkDirectory)
    {
        var normalized = virtualWorkDirectory.Trim().Replace('\\', '/');
        if (!normalized.StartsWith('/'))
            return null;
        return CollapsePosixPath(normalized);
    }

    private static string? CollapsePosixPath(string posixPath)
    {
        var parts = new System.Collections.Generic.List<string>();
        foreach (var segment in posixPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
                continue;
            if (segment == "..")
            {
                if (parts.Count == 0)
                    return null;
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(segment);
        }
        return "/" + string.Join('/', parts);
    }

    private static bool EndsWithSeparator(string value) =>
        value.Length > 0 &&
        (value[value.Length - 1] == Path.DirectorySeparatorChar ||
         value[value.Length - 1] == Path.AltDirectorySeparatorChar);

    private static bool IsFilesystemRoot(string canonicalRoot) =>
        string.Equals(Path.GetPathRoot(canonicalRoot), canonicalRoot, PathComparison);
}
