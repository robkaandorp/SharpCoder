namespace SharpCoder.Cli;

/// <summary>
/// Applies user-only permissions to managed-session directories and files on Unix. Windows relies
/// on the user's inherited ACL (best effort; no extra access-control package is introduced).
/// </summary>
internal static class SessionPermissions
{
    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode PrivateFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Creates a directory under <paramref name="privateRoot"/> with mode 0700 on Unix.</summary>
    public static void CreateDirectory(string directory, string privateRoot)
    {
        var fullDirectory = Path.GetFullPath(directory);
        var fullRoot = Path.GetFullPath(privateRoot);
        Directory.CreateDirectory(fullDirectory);
        if (!IsAtOrUnder(fullDirectory, fullRoot))
            return;

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            try
            {
                // File.SetUnixFileMode also accepts directories; there is no Directory overload.
                File.SetUnixFileMode(fullDirectory, PrivateDirectoryMode);
            }
            catch (Exception ex) when (IsPermissionException(ex))
            {
                // Filesystems that do not support Unix modes still get atomic, bounded files.
            }
        }
    }

    /// <summary>Sets mode 0600 on Unix. Windows keeps the inherited, user-scoped ACL.</summary>
    public static void SetUserOnlyFile(string path)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD()))
            return;

        try
        {
            File.SetUnixFileMode(path, PrivateFileMode);
        }
        catch (Exception ex) when (IsPermissionException(ex))
        {
            // A filesystem without Unix modes still receives the atomic file contents.
        }
    }

    private static bool IsPermissionException(Exception ex) =>
        ex is PlatformNotSupportedException or UnauthorizedAccessException or IOException or
            NotSupportedException or ArgumentException;

    private static bool IsAtOrUnder(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".." &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
               !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal) &&
               !Path.IsPathRooted(relative);
    }
}
