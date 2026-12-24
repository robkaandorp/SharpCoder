using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SharpCoder.Cli;

/// <summary>
/// Shared directory-pinned, no-follow regular-file boundary for managed-session metadata
/// (<c>events.jsonl</c>, <c>checkpoints.jsonl</c>) and <c>context/</c> snapshots.
/// <para>
/// On Unix, <see cref="OwnedDirectoryHandle"/> pins the actual directory inode with
/// <c>O_DIRECTORY | O_NOFOLLOW</c> and performs reads, atomic replacements, and deletions through
/// <c>openat</c>/<c>renameat</c>/<c>unlinkat</c> relative to that handle so ancestor or leaf
/// symlink swaps cannot redirect operations outside the owned session directory. On Windows, opened
/// file handles are verified with <c>GetFinalPathNameByHandleW</c> and <see cref="SafeFileHandle.Type"/>
/// to ensure the handle refers to a regular file strictly inside the pinned directory.
/// </para>
/// </summary>
internal static class SessionFileBoundary
{
    private const int PosixErrnoNoEntry = 2; // ENOENT on Linux, macOS and FreeBSD
    private const int PosixErrnoExist = 17; // EEXIST on Linux, macOS and FreeBSD
    private const int PosixErrnoLoopLinux = 40;
    private const int PosixErrnoLoopBsd = 62; // macOS and FreeBSD ELOOP
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Opens a single regular file at <paramref name="fullPath"/> without following a leaf symlink or
    /// reparse point and without blocking on Unix FIFOs, sockets, or device nodes.
    /// </summary>
    public static bool TryOpenRegularFileNoFollow(
        string fullPath,
        out FileStream? stream,
        out bool isMissing,
        out string? refusalReason,
        int bufferSize = 65_536)
    {
        stream = null;
        isMissing = false;
        refusalReason = null;

        if (string.IsNullOrWhiteSpace(fullPath))
        {
            refusalReason = "Local file path cannot be empty.";
            return false;
        }

        try
        {
            var canonical = Path.GetFullPath(fullPath);
            if (TryGetUnixFlags(out var u))
            {
                var fd = PosixOpen(canonical, u.OpenReadNoFollow);
                if (fd < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno == PosixErrnoNoEntry)
                    {
                        isMissing = true;
                        refusalReason = "Local file does not exist.";
                    }
                    else if (errno == PosixErrnoLoopLinux || errno == PosixErrnoLoopBsd)
                    {
                        refusalReason = "Refusing symlink or special file.";
                    }
                    else
                    {
                        refusalReason = $"Cannot open local file safely (errno {errno}).";
                    }
                    return false;
                }

                SafeFileHandle? fileHandle = null;
                try
                {
                    fileHandle = new SafeFileHandle((nint)fd, ownsHandle: true);
                    if (fileHandle.Type != FileHandleType.RegularFile)
                    {
                        refusalReason = "Refusing non-regular local file (directory, FIFO, socket, or device).";
                        fileHandle.Dispose();
                        return false;
                    }

                    stream = new FileStream(fileHandle, FileAccess.Read, bufferSize: bufferSize, isAsync: false);
                    fileHandle = null;
                    return true;
                }
                catch
                {
                    fileHandle?.Dispose();
                    throw;
                }
            }

            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(canonical);
            }
            catch (FileNotFoundException)
            {
                isMissing = true;
                refusalReason = "Local file does not exist.";
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                isMissing = true;
                refusalReason = "Local file or parent directory does not exist.";
                return false;
            }

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                refusalReason = "Refusing symlink or reparse point.";
                return false;
            }
            if ((attrs & (FileAttributes.Directory | FileAttributes.Device)) != 0)
            {
                refusalReason = "Refusing directory or device path.";
                return false;
            }

            SafeFileHandle? winHandle = null;
            try
            {
                winHandle = File.OpenHandle(
                    canonical,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    FileOptions.SequentialScan);
                if (winHandle.Type != FileHandleType.RegularFile)
                {
                    refusalReason = "Refusing non-regular local file.";
                    winHandle.Dispose();
                    return false;
                }

                if (OperatingSystem.IsWindows())
                {
                    var finalPath = TryGetWindowsFinalPath(winHandle);
                    if (finalPath is null ||
                        !string.Equals(NormalizeWindowsFinalPath(finalPath), canonical, StringComparison.OrdinalIgnoreCase))
                    {
                        refusalReason = "Refusing redirected or symlinked local file.";
                        winHandle.Dispose();
                        return false;
                    }
                }

                stream = new FileStream(winHandle, FileAccess.Read, bufferSize: bufferSize, isAsync: false);
                winHandle = null;
                return true;
            }
            catch (FileNotFoundException)
            {
                winHandle?.Dispose();
                isMissing = true;
                refusalReason = "Local file does not exist.";
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                winHandle?.Dispose();
                isMissing = true;
                refusalReason = "Local file or parent directory does not exist.";
                return false;
            }
            catch
            {
                winHandle?.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (IsBoundaryError(ex))
        {
            refusalReason = $"Cannot open local file safely: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Pinned handle to an owned session directory (or direct child directory such as
    /// <c>context</c>). Single-segment operations executed through this handle stay confined to the
    /// pinned directory inode without re-traversing ancestor paths.
    /// </summary>
    internal sealed class OwnedDirectoryHandle : IDisposable
    {
        private readonly string _pinnedPath;
        private readonly string _canonicalPrefix;
        private readonly SafeFileHandle? _winDirHandle;
        private int _dirFd;
        private bool _disposed;

        private OwnedDirectoryHandle(string pinnedPath, int dirFd, SafeFileHandle? winDirHandle = null)
        {
            _pinnedPath = pinnedPath;
            _canonicalPrefix = EnsureTrailingSeparator(pinnedPath);
            _dirFd = dirFd;
            _winDirHandle = winDirHandle;
        }

        public string FullPath => _pinnedPath;

        /// <summary>
        /// Opens and pins <paramref name="sessionRoot"/> (and optionally one direct child directory
        /// segment such as <c>"context"</c>) without following symlinks or reparse points.
        /// </summary>
        public static bool TryOpen(
            string sessionRoot,
            string? childDirectoryName,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out OwnedDirectoryHandle? handle)
            => TryOpenNested(
                sessionRoot,
                childDirectoryName is null ? [] : [childDirectoryName],
                out handle,
                createMissing: false);

        /// <summary>
        /// Walks and pins <paramref name="sessionRoot"/> followed by zero or more direct child
        /// directory segments (for example <c>["artifacts", "attachments"]</c>) without following
        /// symlinks or reparse points at any step. When <paramref name="createMissing"/> is
        /// <see langword="true"/>, missing child segments are created with private permissions
        /// relative to their already-pinned parent directory (never before validating the parent).
        /// </summary>
        public static bool TryOpenNested(
            string sessionRoot,
            IReadOnlyList<string> childSegments,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out OwnedDirectoryHandle? handle,
            bool createMissing = false,
            string? trustedHomePath = null)
        {
            handle = null;
            try
            {
                if (string.IsNullOrWhiteSpace(sessionRoot))
                    return false;
                for (var i = 0; i < childSegments.Count; i++)
                {
                    if (!IsSingleSegmentName(childSegments[i]))
                        return false;
                }

                var fullRoot = Path.GetFullPath(sessionRoot);
                if (HasReparsePointWithinHome(fullRoot, trustedHomePath))
                    return false;

                if (TryGetUnixFlags(out var u))
                {
                    var currentFd = PosixOpen(fullRoot, u.OpenDirNoFollow);
                    if (currentFd < 0)
                        return false;

                    var currentPath = fullRoot;
                    for (var i = 0; i < childSegments.Count; i++)
                    {
                        var segment = childSegments[i];
                        var nextFd = PosixOpenAt(currentFd, segment, u.OpenDirNoFollow);
                        if (nextFd < 0 && createMissing && Marshal.GetLastPInvokeError() == PosixErrnoNoEntry)
                        {
                            // Create child strictly inside the pinned parent fd with 0700 mode;
                            // EEXIST from a racing creator is handled by re-opening with O_NOFOLLOW.
                            if (PosixMkdirAt(currentFd, segment, 0x1C0) == 0 ||
                                Marshal.GetLastPInvokeError() == PosixErrnoExist)
                            {
                                nextFd = PosixOpenAt(currentFd, segment, u.OpenDirNoFollow);
                                if (nextFd >= 0)
                                    _ = PosixFchmod(nextFd, 0x1C0);
                            }
                        }

                        PosixClose(currentFd);
                        if (nextFd < 0)
                            return false;

                        currentFd = nextFd;
                        currentPath = Path.Combine(currentPath, segment);
                    }

                    handle = new OwnedDirectoryHandle(currentPath, currentFd);
                    return true;
                }

                // Windows (and non-POSIX fallback): verify sessionRoot and every child step before
                // creating directories or applying permissions, pinning each directory handle with
                // FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT.
                if (!Directory.Exists(fullRoot) || IsReparsePointOrLink(fullRoot))
                    return false;

                var currentDir = fullRoot;
                SafeFileHandle? pinnedWinHandle = null;
                string canonical = fullRoot;
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        pinnedWinHandle = OpenWindowsDirectoryHandle(currentDir);
                        if (pinnedWinHandle is null || pinnedWinHandle.IsInvalid)
                            return false;
                        var finalRoot = TryGetWindowsFinalPath(pinnedWinHandle);
                        if (finalRoot is null)
                            return false;
                        canonical = NormalizeWindowsFinalPath(finalRoot);
                    }

                    for (var i = 0; i < childSegments.Count; i++)
                    {
                        var segment = childSegments[i];
                        var nextDir = Path.Combine(currentDir, segment);
                        if (File.Exists(nextDir) || IsReparsePointOrLink(nextDir))
                            return false;

                        if (!Directory.Exists(nextDir))
                        {
                            if (!createMissing)
                                return false;
                            Directory.CreateDirectory(nextDir);
                            if (IsReparsePointOrLink(nextDir))
                                return false;
                        }

                        if (OperatingSystem.IsWindows())
                        {
                            var parentPrefix = EnsureTrailingSeparator(canonical);
                            var nextHandle = OpenWindowsDirectoryHandle(nextDir);
                            if (nextHandle is null || nextHandle.IsInvalid)
                            {
                                nextHandle?.Dispose();
                                return false;
                            }

                            var finalNext = TryGetWindowsFinalPath(nextHandle);
                            if (finalNext is null)
                            {
                                nextHandle.Dispose();
                                return false;
                            }

                            var normalizedNext = NormalizeWindowsFinalPath(finalNext);
                            if (!normalizedNext.StartsWith(parentPrefix, StringComparison.OrdinalIgnoreCase))
                            {
                                nextHandle.Dispose();
                                return false;
                            }

                            pinnedWinHandle?.Dispose();
                            pinnedWinHandle = nextHandle;
                            canonical = normalizedNext;
                        }
                        else
                        {
                            canonical = nextDir;
                        }

                        currentDir = nextDir;
                    }

                    var resultHandle = new OwnedDirectoryHandle(canonical, dirFd: -1, pinnedWinHandle);
                    pinnedWinHandle = null;
                    handle = resultHandle;
                    return true;
                }
                finally
                {
                    pinnedWinHandle?.Dispose();
                }
            }
            catch (Exception ex) when (IsBoundaryError(ex))
            {
                return false;
            }
        }

        private static bool HasReparsePointWithinHome(string fullRoot, string? trustedHomePath)
        {
            if (IsReparsePointOrLink(fullRoot))
                return true;

            // Check every directory segment from trustedHomePath (exclusive of OS-level symlinks
            // above the SharpCoder home such as macOS /tmp -> /private/tmp) down to fullRoot.
            if (!string.IsNullOrWhiteSpace(trustedHomePath))
            {
                var fullHome = Path.GetFullPath(trustedHomePath);
                if (IsReparsePointOrLink(fullHome))
                    return true;
                if (WorkspacePaths.IsAtOrUnder(fullRoot, fullHome))
                {
                    var comparison = OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal;
                    var current = fullRoot;
                    while (!string.IsNullOrEmpty(current) &&
                           !string.Equals(current, fullHome, comparison))
                    {
                        if (IsReparsePointOrLink(current))
                            return true;
                        var parent = Path.GetDirectoryName(current);
                        if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                            break;
                        current = parent;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Opens a regular file inside the pinned directory for reading without following symlinks
        /// and without blocking on Unix FIFOs/devices.
        /// </summary>
        public bool TryOpenRegularFileForRead(
            string fileName,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FileStream? stream,
            out bool isMissing)
        {
            stream = null;
            isMissing = false;
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!IsSingleSegmentName(fileName))
                return false;

            try
            {
                if (_dirFd >= 0 && TryGetUnixFlags(out var u))
                {
                    var fd = PosixOpenAt(_dirFd, fileName, u.OpenReadNoFollow);
                    if (fd < 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();
                        isMissing = errno == PosixErrnoNoEntry;
                        return false;
                    }

                    SafeFileHandle? fileHandle = null;
                    try
                    {
                        fileHandle = new SafeFileHandle((nint)fd, ownsHandle: true);
                        if (fileHandle.Type != FileHandleType.RegularFile)
                        {
                            fileHandle.Dispose();
                            return false;
                        }

                        stream = new FileStream(fileHandle, FileAccess.Read, bufferSize: 4096, isAsync: false);
                        fileHandle = null; // owned by FileStream
                        return true;
                    }
                    catch
                    {
                        fileHandle?.Dispose();
                        throw;
                    }
                }

                var fullPath = Path.Combine(_pinnedPath, fileName);
                if (!Path.Exists(fullPath))
                {
                    isMissing = true;
                    return false;
                }
                if (IsReparsePointOrLink(fullPath) || Directory.Exists(fullPath))
                    return false;

                SafeFileHandle? winHandle = null;
                try
                {
                    winHandle = File.OpenHandle(
                        fullPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        FileOptions.SequentialScan);
                    if (winHandle.Type != FileHandleType.RegularFile ||
                        !VerifyWindowsHandleWithinDirectory(winHandle, _canonicalPrefix))
                    {
                        winHandle.Dispose();
                        return false;
                    }

                    stream = new FileStream(winHandle, FileAccess.Read, bufferSize: 4096, isAsync: false);
                    winHandle = null; // owned by FileStream
                    return true;
                }
                catch (FileNotFoundException)
                {
                    winHandle?.Dispose();
                    isMissing = true;
                    return false;
                }
                catch
                {
                    winHandle?.Dispose();
                    throw;
                }
            }
            catch (Exception ex) when (IsBoundaryError(ex))
            {
                stream?.Dispose();
                stream = null;
                isMissing = false;
                return false;
            }
        }

        /// <summary>True when <paramref name="fileName"/> is an existing regular file in the pinned directory.</summary>
        public bool IsRegularFile(string fileName)
        {
            if (!TryOpenRegularFileForRead(fileName, out var stream, out _))
                return false;
            stream!.Dispose();
            return true;
        }

        /// <summary>
        /// Verifies that <paramref name="fileName"/> is either absent (not a dangling symlink) or an
        /// existing regular file inside the pinned directory, then atomically writes and replaces it
        /// relative to the pinned directory handle.
        /// </summary>
        public async Task WriteFileAtomicallyAsync(string fileName, string content, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            if (!IsSingleSegmentName(fileName))
                throw new IOException($"Invalid session metadata file name '{fileName}'.");

            EnsureTargetAbsentOrRegular(fileName);
            var bytes = Utf8NoBom.GetBytes(content);
            var tempName = $".{fileName}.{Guid.NewGuid():N}.tmp";

            if (_dirFd >= 0 && TryGetUnixFlags(out var u))
            {
                var moved = false;
                try
                {
                    // Create temp file directly inside the pinned directory fd (never by pathname)
                    // and explicitly apply 0600 permissions via fchmod on the open fd so even
                    // platforms with variadic openat mode differences get exact user-only mode.
                    var tempFd = PosixOpenAtCreate(_dirFd, tempName, u.OpenWriteCreateExclNoFollow, 0x180);
                    if (tempFd < 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();
                        throw new IOException($"Failed to create temporary session file '{tempName}' (errno {errno}).");
                    }

                    using (var tempHandle = new SafeFileHandle((nint)tempFd, ownsHandle: true))
                    {
                        PosixFchmod(tempFd, 0x180);
                        await using var fs = new FileStream(tempHandle, FileAccess.Write, bufferSize: 4096, isAsync: false);
                        await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                        await fs.FlushAsync(ct).ConfigureAwait(false);
                        _ = PosixFsync(tempFd);
                    }

                    EnsureTargetAbsentOrRegular(fileName);
                    if (PosixRenameAt(_dirFd, tempName, _dirFd, fileName) != 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();
                        throw new IOException($"Failed to atomically replace session file '{fileName}' (errno {errno}).");
                    }
                    _ = PosixFsync(_dirFd);
                    moved = true;
                }
                finally
                {
                    if (!moved)
                        PosixUnlinkAt(_dirFd, tempName, 0);
                }
                return;
            }

            // Windows fallback: verify pinned directory handle still resolves to _pinnedPath,
            // create sibling temp handle directly inside it, verify handle containment, and move.
            VerifyWindowsDirectoryPinned();
            var fullTarget = Path.Combine(_pinnedPath, fileName);
            var fullTemp = Path.Combine(_pinnedPath, tempName);
            try
            {
                using (var tempHandle = File.OpenHandle(
                           fullTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.WriteThrough))
                {
                    if (!VerifyWindowsHandleWithinDirectory(tempHandle, _canonicalPrefix))
                        throw new IOException($"Temporary session file '{tempName}' escaped the owned directory.");
                    await using var fs = new FileStream(tempHandle, FileAccess.Write, bufferSize: 4096, isAsync: false);
                    await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                    await fs.FlushAsync(ct).ConfigureAwait(false);
                }
                SessionPermissions.SetUserOnlyFile(fullTemp);
                EnsureTargetAbsentOrRegular(fileName);
                File.Move(fullTemp, fullTarget, overwrite: true);
                SessionPermissions.SetUserOnlyFile(fullTarget);
            }
            finally
            {
                try { if (File.Exists(fullTemp)) File.Delete(fullTemp); } catch { }
            }
        }

        /// <summary>
        /// Publishes binary bytes to a new regular file inside the pinned directory with user-only
        /// permissions and strictly no-replace semantics. Returns <see langword="false"/> if
        /// <paramref name="fileName"/> already exists (so callers can advance a sequence counter
        /// without clobbering existing blobs); throws <see cref="IOException"/> on other failures.
        /// </summary>
        public async Task<bool> WriteBinaryNoReplaceAsync(
            string fileName,
            byte[] bytes,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            if (!IsSingleSegmentName(fileName))
                throw new IOException($"Invalid session binary file name '{fileName}'.");

            var tempName = $".{fileName}.{Guid.NewGuid():N}.tmp";

            if (_dirFd >= 0 && TryGetUnixFlags(out var u))
            {
                var linked = false;
                try
                {
                    var tempFd = PosixOpenAtCreate(_dirFd, tempName, u.OpenWriteCreateExclNoFollow, 0x180);
                    if (tempFd < 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();
                        throw new IOException($"Failed to create temporary attachment file '{tempName}' (errno {errno}).");
                    }

                    using (var tempHandle = new SafeFileHandle((nint)tempFd, ownsHandle: true))
                    {
                        PosixFchmod(tempFd, 0x180);
                        await using var fs = new FileStream(tempHandle, FileAccess.Write, bufferSize: 16384, isAsync: false);
                        await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                        await fs.FlushAsync(ct).ConfigureAwait(false);
                        _ = PosixFsync(tempFd);
                    }

                    // linkat fails atomically with EEXIST if fileName already exists (no-replace),
                    // and never follows symlinks at the destination.
                    if (PosixLinkAt(_dirFd, tempName, _dirFd, fileName, 0) != 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();
                        if (errno == PosixErrnoExist)
                            return false;
                        throw new IOException($"Failed to publish attachment file '{fileName}' (errno {errno}).");
                    }

                    linked = true;
                    _ = PosixUnlinkAt(_dirFd, tempName, 0);
                    _ = PosixFsync(_dirFd);
                    return true;
                }
                finally
                {
                    if (!linked)
                        _ = PosixUnlinkAt(_dirFd, tempName, 0);
                }
            }

            // Windows fallback: verify pinned directory handle still resolves to _pinnedPath,
            // write to a uniquely named CreateNew sibling temp handle, verify containment, then
            // move with overwrite: false.
            VerifyWindowsDirectoryPinned();
            var fullTarget = Path.Combine(_pinnedPath, fileName);
            var fullTemp = Path.Combine(_pinnedPath, tempName);
            try
            {
                using (var tempHandle = File.OpenHandle(
                           fullTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.WriteThrough))
                {
                    if (!VerifyWindowsHandleWithinDirectory(tempHandle, _canonicalPrefix))
                        throw new IOException($"Temporary attachment file '{tempName}' escaped the owned directory.");
                    await using var fs = new FileStream(tempHandle, FileAccess.Write, bufferSize: 16384, isAsync: false);
                    await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                    await fs.FlushAsync(ct).ConfigureAwait(false);
                }
                SessionPermissions.SetUserOnlyFile(fullTemp);
                if (File.Exists(fullTarget) || Directory.Exists(fullTarget) || IsReparsePointOrLink(fullTarget))
                    return false;
                try
                {
                    File.Move(fullTemp, fullTarget, overwrite: false);
                }
                catch (IOException) when (File.Exists(fullTarget) || Directory.Exists(fullTarget))
                {
                    return false;
                }
                SessionPermissions.SetUserOnlyFile(fullTarget);
                return true;
            }
            finally
            {
                try { if (File.Exists(fullTemp)) File.Delete(fullTemp); } catch { }
            }
        }

        /// <summary>
        /// Reads size and modification timestamp of a single regular file through the pinned
        /// no-follow regular-file boundary so symlinks, FIFOs, and special files are safely skipped.
        /// </summary>
        public bool TryGetRegularFileMetadata(string fileName, out long length, out DateTimeOffset lastWriteUtc)
        {
            length = 0;
            lastWriteUtc = default;
            if (!TryOpenRegularFileForRead(fileName, out var stream, out _))
                return false;

            using (stream!)
            {
                try
                {
                    length = stream.Length;
                    lastWriteUtc = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
                    return true;
                }
                catch (Exception ex) when (IsBoundaryError(ex))
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Deletes one regular file inside the pinned directory after verifying its handle type,
        /// returning <see langword="true"/> and its byte length when deleted.
        /// </summary>
        public bool TryDeleteRegularFile(string fileName, out long bytesFreed)
        {
            bytesFreed = 0;
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!IsSingleSegmentName(fileName))
                return false;

            if (!TryOpenRegularFileForRead(fileName, out var stream, out _))
                return false;

            try
            {
                bytesFreed = stream!.Length;
            }
            finally
            {
                stream!.Dispose();
            }

            if (_dirFd >= 0)
                return PosixUnlinkAt(_dirFd, fileName, 0) == 0;

            var fullPath = Path.Combine(_pinnedPath, fileName);
            if (IsReparsePointOrLink(fullPath))
                return false;
            File.Delete(fullPath);
            return true;
        }

        /// <summary>
        /// Verifies that the pinned directory handle is owned by the current user and does not
        /// grant write permissions to group/other (Unix) or non-owner/non-admin principals (Windows).
        /// </summary>
        public bool TryVerifyDirectoryOwnershipAndMode(out string? error)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_dirFd >= 0)
                return TryVerifyUnixFdOwnershipAndMode(_dirFd, _pinnedPath, isDirectory: true, out error);

            return TryVerifyWindowsPathOwnershipAndAcl(_pinnedPath, isDirectory: true, out error);
        }

        /// <summary>
        /// Verifies that an already-opened regular file handle inside the pinned directory is owned
        /// by the current user and has no group/other (Unix) or untrusted (Windows) write access.
        /// </summary>
        public bool TryVerifyFileHandleOwnershipAndMode(SafeFileHandle fileHandle, string displayPath, out string? error)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(fileHandle);
            if (fileHandle.Type != FileHandleType.RegularFile)
            {
                error = $"File '{displayPath}' is not a regular file.";
                return false;
            }

            if (_dirFd >= 0)
                return TryVerifyUnixFdOwnershipAndMode((int)fileHandle.DangerousGetHandle(), displayPath, isDirectory: false, out error);

            if (!VerifyWindowsHandleWithinDirectory(fileHandle, _canonicalPrefix))
            {
                error = $"File '{displayPath}' escaped the pinned directory.";
                return false;
            }
            return TryVerifyWindowsPathOwnershipAndAcl(displayPath, isDirectory: false, out error);
        }

        /// <summary>
        /// Acquires an exclusive, non-following cross-process lock handle for <paramref name="fileName"/>
        /// inside the pinned directory. Returns <see langword="false"/> with <paramref name="contended"/>
        /// set ONLY when another process holds the lock; all other I/O or security errors throw.
        /// </summary>
        public bool TryAcquireExclusiveLock(
            string fileName,
            out IDisposable? lockHandle,
            out bool contended)
        {
            lockHandle = null;
            contended = false;
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!IsSingleSegmentName(fileName))
                throw new IOException($"Invalid lock file name '{fileName}'.");

            if (_dirFd >= 0 && TryGetUnixFlags(out var u))
            {
                // Open existing lock file without O_CREAT first; only create exclusively on ENOENT
                // (so we never blindly fchmod an existing lock file before holding the lock).
                var createdNew = false;
                var fd = PosixOpenAt(_dirFd, fileName, u.OpenLockExistingNoFollow);
                if (fd < 0)
                {
                    var openErr = Marshal.GetLastPInvokeError();
                    if (openErr == PosixErrnoNoEntry)
                    {
                        fd = PosixOpenAtCreate(_dirFd, fileName, u.OpenLockCreateExclNoFollow, 0x180);
                        if (fd >= 0)
                        {
                            createdNew = true;
                        }
                        else
                        {
                            var createErr = Marshal.GetLastPInvokeError();
                            if (createErr == 17) // EEXIST: concurrent opener created it; retry existing open
                                fd = PosixOpenAt(_dirFd, fileName, u.OpenLockExistingNoFollow);
                        }
                    }

                    if (fd < 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();
                        throw new IOException($"Failed to open lock file '{fileName}' (errno {errno}).");
                    }
                }

                SafeFileHandle? handle = null;
                try
                {
                    handle = new SafeFileHandle((nint)fd, ownsHandle: true);
                    if (handle.Type != FileHandleType.RegularFile)
                        throw new IOException($"Lock file '{fileName}' is not a regular file.");
                    if (createdNew)
                        PosixFchmod(fd, 0x180);

                    if (!TryVerifyUnixFdOwnershipAndMode(fd, fileName, isDirectory: false, out var modeErr))
                        throw new IOException(modeErr ?? $"Lock file '{fileName}' failed ownership/mode verification.");

                    const int LockExNb = 2 | 4; // LOCK_EX | LOCK_NB on Linux/macOS/FreeBSD
                    if (PosixFlock(fd, LockExNb) != 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();
                        if (errno is 11 or 35) // EAGAIN / EWOULDBLOCK
                        {
                            contended = true;
                            handle.Dispose();
                            return false;
                        }
                        throw new IOException($"Failed to flock '{fileName}' (errno {errno}).");
                    }

                    lockHandle = new UnixFlockLease(handle);
                    handle = null;
                    return true;
                }
                catch
                {
                    handle?.Dispose();
                    throw;
                }
            }

            VerifyWindowsDirectoryPinned();
            var fullPath = Path.Combine(_pinnedPath, fileName);
            if (File.Exists(fullPath) && IsReparsePointOrLink(fullPath))
                throw new IOException($"Lock file '{fileName}' must not be a symlink or reparse point.");

            SafeFileHandle? winHandle = null;
            try
            {
                winHandle = File.OpenHandle(
                    fullPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
                if (winHandle.Type != FileHandleType.RegularFile ||
                    !VerifyWindowsHandleWithinDirectory(winHandle, _canonicalPrefix))
                {
                    throw new IOException($"Lock file '{fileName}' escaped the owned directory.");
                }

                lockHandle = winHandle;
                winHandle = null;
                return true;
            }
            catch (IOException ex) when (IsWindowsSharingViolation(ex))
            {
                winHandle?.Dispose();
                contended = true;
                return false;
            }
            catch
            {
                winHandle?.Dispose();
                throw;
            }
        }

        private sealed class UnixFlockLease(SafeFileHandle handle) : IDisposable
        {
            private bool _disposed;
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                try { PosixFlock((int)handle.DangerousGetHandle(), 8 /* LOCK_UN */); } catch { }
                handle.Dispose();
            }
        }

        private void EnsureTargetAbsentOrRegular(string fileName)
        {
            if (TryOpenRegularFileForRead(fileName, out var existing, out var isMissing))
            {
                existing!.Dispose();
                return;
            }

            if (isMissing)
                return;

            throw new IOException(
                $"Refusing to access non-regular or symlinked session file '{fileName}'.");
        }

        private void VerifyWindowsDirectoryPinned()
        {
            if (_winDirHandle is null)
                return;
            var current = TryGetWindowsFinalPath(_winDirHandle);
            if (current is null ||
                !WorkspacePaths.Comparer.Equals(NormalizeWindowsFinalPath(current), _pinnedPath))
            {
                throw new IOException("The owned session directory moved or changed while pinned.");
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            var fd = Interlocked.Exchange(ref _dirFd, -1);
            if (fd >= 0)
                PosixClose(fd);
            _winDirHandle?.Dispose();
        }
    }

    /// <summary>
    /// Verifies that <paramref name="directory"/> is an existing non-reparse directory at or under
    /// <paramref name="sessionRoot"/>.
    /// </summary>
    public static bool ValidateOwnedDirectory(string sessionRoot, string directory, out string fullDirectory)
    {
        fullDirectory = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(sessionRoot) || string.IsNullOrWhiteSpace(directory))
                return false;
            var fullRoot = Path.GetFullPath(sessionRoot);
            var target = Path.GetFullPath(directory);
            string? childSegment = null;
            if (!WorkspacePaths.Comparer.Equals(target, fullRoot))
            {
                var rel = Path.GetRelativePath(fullRoot, target);
                if (!IsSingleSegmentName(rel))
                    return false;
                childSegment = rel;
            }

            if (!OwnedDirectoryHandle.TryOpen(fullRoot, childSegment, out var dir))
                return false;
            using (dir!)
            {
                fullDirectory = dir!.FullPath;
                return true;
            }
        }
        catch (Exception ex) when (IsBoundaryError(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// Convenience wrapper that pins <paramref name="directoryRoot"/> and opens a direct child
    /// regular file without following symlinks.
    /// </summary>
    public static bool TryOpenRegularFileForRead(
        string directoryRoot,
        string filePath,
        out FileStream? stream,
        out bool isMissing)
    {
        stream = null;
        isMissing = false;
        try
        {
            if (string.IsNullOrWhiteSpace(directoryRoot) || string.IsNullOrWhiteSpace(filePath))
                return false;
            var fullRoot = Path.GetFullPath(directoryRoot);
            var fullTarget = Path.GetFullPath(filePath);
            var rel = Path.GetRelativePath(fullRoot, fullTarget);
            if (!IsSingleSegmentName(rel))
                return false;

            if (!OwnedDirectoryHandle.TryOpen(fullRoot, childDirectoryName: null, out var dir))
                return false;
            using (dir!)
                return dir!.TryOpenRegularFileForRead(rel, out stream, out isMissing);
        }
        catch (Exception ex) when (IsBoundaryError(ex))
        {
            stream?.Dispose();
            stream = null;
            isMissing = false;
            return false;
        }
    }

    /// <summary>
    /// True when <paramref name="filePath"/> is an existing regular file directly inside
    /// <paramref name="directoryRoot"/> with no symlink/reparse point.
    /// </summary>
    public static bool IsOwnedRegularFile(string directoryRoot, string filePath)
    {
        if (!TryOpenRegularFileForRead(directoryRoot, filePath, out var stream, out _))
            return false;
        stream!.Dispose();
        return true;
    }

    private static bool IsSingleSegmentName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
            return false;
        return name.IndexOf(Path.DirectorySeparatorChar) < 0 &&
               name.IndexOf(Path.AltDirectorySeparatorChar) < 0 &&
               !name.Contains('\0', StringComparison.Ordinal);
    }

    private static bool IsReparsePointOrLink(string path)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is not null)
                return true;
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (IsBoundaryError(ex))
        {
            return true;
        }
    }

    private static string EnsureTrailingSeparator(string path)
    {
        var full = Path.GetFullPath(path);
        return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
    }

    private static bool VerifyWindowsHandleWithinDirectory(SafeFileHandle handle, string canonicalPrefix)
    {
        if (!OperatingSystem.IsWindows())
            return true;

        var finalPath = TryGetWindowsFinalPath(handle);
        if (finalPath is null)
            return false;

        var normalized = NormalizeWindowsFinalPath(finalPath);
        return normalized.StartsWith(canonicalPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryGetWindowsFinalPath(SafeFileHandle handle)
    {
        const uint FileNameNormalized = 0x0;
        var buffer = new char[512];
        var len = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, FileNameNormalized);
        if (len == 0)
            return null;
        if (len >= buffer.Length)
        {
            buffer = new char[len + 1];
            len = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, FileNameNormalized);
            if (len == 0 || len >= buffer.Length)
                return null;
        }
        return new string(buffer, 0, (int)len);
    }

    private static string NormalizeWindowsFinalPath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path[4..];
        return path;
    }

    private readonly record struct UnixFlags(
        int OpenDirNoFollow,
        int OpenReadNoFollow,
        int OpenWriteCreateExclNoFollow,
        int OpenLockExistingNoFollow,
        int OpenLockCreateExclNoFollow);

    private static bool TryGetUnixFlags(out UnixFlags flags)
    {
        if (OperatingSystem.IsLinux())
        {
            // Linux asm-generic uses different O_DIRECTORY / O_NOFOLLOW values on x86_64 vs arm64.
            const int O_WRONLY = 0x1;
            const int O_RDWR = 0x2;
            const int O_CREAT = 0x40;
            const int O_EXCL = 0x80;
            const int O_NONBLOCK = 0x800;
            const int O_CLOEXEC = 0x80000;
            if (RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.X86)
            {
                const int O_DIRECTORY = 0x10000;
                const int O_NOFOLLOW = 0x20000;
                flags = new UnixFlags(
                    OpenDirNoFollow: O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC,
                    OpenReadNoFollow: O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC,
                    OpenWriteCreateExclNoFollow: O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC,
                    OpenLockExistingNoFollow: O_RDWR | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC,
                    OpenLockCreateExclNoFollow: O_RDWR | O_CREAT | O_EXCL | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC);
                return true;
            }
            if (RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm)
            {
                const int O_DIRECTORY = 0x4000;
                const int O_NOFOLLOW = 0x8000;
                flags = new UnixFlags(
                    OpenDirNoFollow: O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC,
                    OpenReadNoFollow: O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC,
                    OpenWriteCreateExclNoFollow: O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC,
                    OpenLockExistingNoFollow: O_RDWR | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC,
                    OpenLockCreateExclNoFollow: O_RDWR | O_CREAT | O_EXCL | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC);
                return true;
            }
        }

        if (OperatingSystem.IsMacOS())
        {
            const int O_WRONLY = 0x1;
            const int O_RDWR = 0x2;
            const int O_NONBLOCK = 0x0004;
            const int O_NOFOLLOW = 0x0100;
            const int O_CREAT = 0x0200;
            const int O_EXCL = 0x0800;
            const int O_DIRECTORY = 0x100000;
            const int O_CLOEXEC = 0x1000000;
            flags = new UnixFlags(
                OpenDirNoFollow: O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC,
                OpenReadNoFollow: O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC,
                OpenWriteCreateExclNoFollow: O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC,
                OpenLockExistingNoFollow: O_RDWR | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC,
                OpenLockCreateExclNoFollow: O_RDWR | O_CREAT | O_EXCL | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC);
            return true;
        }

        if (OperatingSystem.IsFreeBSD())
        {
            const int O_WRONLY = 0x1;
            const int O_RDWR = 0x2;
            const int O_NONBLOCK = 0x0004;
            const int O_NOFOLLOW = 0x0100;
            const int O_CREAT = 0x0200;
            const int O_EXCL = 0x0800;
            const int O_DIRECTORY = 0x20000;
            const int O_CLOEXEC = 0x100000;
            flags = new UnixFlags(
                OpenDirNoFollow: O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC,
                OpenReadNoFollow: O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC,
                OpenWriteCreateExclNoFollow: O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC,
                OpenLockExistingNoFollow: O_RDWR | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC,
                OpenLockCreateExclNoFollow: O_RDWR | O_CREAT | O_EXCL | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC);
            return true;
        }

        flags = default;
        return false;
    }

    private static bool IsWindowsSharingViolation(IOException ex) =>
        ex.HResult == unchecked((int)0x80070020) || // ERROR_SHARING_VIOLATION
        ex.HResult == unchecked((int)0x80070021);   // ERROR_LOCK_VIOLATION

    private static bool TryVerifyUnixFdOwnershipAndMode(int fd, string displayPath, bool isDirectory, out string? error)
    {
        error = null;
        if (OperatingSystem.IsLinux() &&
            RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64)
        {
            try
            {
                var buf = new byte[256];
                if (PosixFstat(fd, buf) != 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    error = $"fstat failed on '{displayPath}' (errno {errno}).";
                    return false;
                }

                uint mode, uid;
                if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
                {
                    // x86_64 struct stat: st_mode @ 24, st_uid @ 28
                    mode = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(24, 4));
                    uid = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(28, 4));
                }
                else
                {
                    // arm64 asm-generic struct stat: st_mode @ 16, st_uid @ 24
                    mode = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(16, 4));
                    uid = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(24, 4));
                }

                var euid = PosixGetEuid();
                if (uid != euid)
                {
                    error = $"Trusted {(isDirectory ? "directory" : "file")} '{displayPath}' is owned by uid {uid}, expected {euid}.";
                    return false;
                }

                if ((mode & 0x12u /* 0022: group/other write */) != 0)
                {
                    error = $"Trusted {(isDirectory ? "directory" : "file")} '{displayPath}' grants group/other write permissions (0{Convert.ToString(mode & 0x1FFu, 8)}).";
                    return false;
                }

                return true;
            }
            catch (EntryPointNotFoundException)
            {
                // Fall through to managed mode check on unusual libc builds.
            }
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            try
            {
                var mode = File.GetUnixFileMode(displayPath);
                if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                {
                    error = $"Trusted {(isDirectory ? "directory" : "file")} '{displayPath}' grants group/other write permissions ({mode}).";
                    return false;
                }
                return true;
            }
            catch (Exception ex) when (IsBoundaryError(ex))
            {
                error = $"Failed to verify Unix permissions on '{displayPath}': {ex.Message}";
                return false;
            }
        }

        return true;
    }

    private static bool TryVerifyWindowsPathOwnershipAndAcl(string path, bool isDirectory, out string? error)
    {
        error = null;
        if (!OperatingSystem.IsWindows())
            return true;

        try
        {
            System.Security.AccessControl.FileSystemSecurity acl;
            if (isDirectory)
            {
                var di = new DirectoryInfo(path);
                if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    error = $"Trusted directory '{path}' must not be a symlink or junction.";
                    return false;
                }
                acl = di.GetAccessControl();
            }
            else
            {
                var fi = new FileInfo(path);
                if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    error = $"Trusted file '{path}' must not be a symlink or reparse point.";
                    return false;
                }
                acl = fi.GetAccessControl();
            }

            var currentSid = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            var ownerSid = acl.GetOwner(typeof(System.Security.Principal.SecurityIdentifier))
                as System.Security.Principal.SecurityIdentifier;
            if (currentSid is null || ownerSid is null || !ownerSid.Equals(currentSid))
            {
                error = $"Trusted {(isDirectory ? "directory" : "file")} '{path}' is not owned by the current user.";
                return false;
            }

            var systemSid = new System.Security.Principal.SecurityIdentifier(
                System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new System.Security.Principal.SecurityIdentifier(
                System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);

            // Exact mutation/write bits ONLY (do NOT include FullControl or Modify composite flags
            // because those include ReadData/ReadPermissions and would reject read-only ACEs!).
            const System.Security.AccessControl.FileSystemRights MutationRights =
                System.Security.AccessControl.FileSystemRights.WriteData |
                System.Security.AccessControl.FileSystemRights.AppendData |
                System.Security.AccessControl.FileSystemRights.WriteExtendedAttributes |
                System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles |
                System.Security.AccessControl.FileSystemRights.WriteAttributes |
                System.Security.AccessControl.FileSystemRights.Delete |
                System.Security.AccessControl.FileSystemRights.ChangePermissions |
                System.Security.AccessControl.FileSystemRights.TakeOwnership;

            foreach (System.Security.AccessControl.FileSystemAccessRule rule in
                     acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)))
            {
                if (rule.AccessControlType != System.Security.AccessControl.AccessControlType.Allow)
                    continue;
                if (rule.IdentityReference is not System.Security.Principal.SecurityIdentifier sid)
                    continue;
                if (sid.Equals(currentSid) || sid.Equals(systemSid) || sid.Equals(adminsSid))
                    continue;

                if ((rule.FileSystemRights & MutationRights) != 0)
                {
                    error = $"Trusted {(isDirectory ? "directory" : "file")} '{path}' grants write access to another principal ({sid.Value}).";
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (IsBoundaryError(ex) || ex is PlatformNotSupportedException)
        {
            error = $"Failed to verify ACL on '{path}': {ex.Message}";
            return false;
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int PosixOpen(string path, int flags);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int PosixOpenAt(int dirfd, string pathname, int flags);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int PosixOpenAtCreate(int dirfd, string pathname, int flags, uint mode);

    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int PosixMkdirAt(int dirfd, string pathname, uint mode);

    [DllImport("libc", EntryPoint = "linkat", SetLastError = true)]
    private static extern int PosixLinkAt(int olddirfd, string oldpath, int newdirfd, string newpath, int flags);

    [DllImport("libc", EntryPoint = "renameat", SetLastError = true)]
    private static extern int PosixRenameAt(int olddirfd, string oldpath, int newdirfd, string newpath);

    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int PosixUnlinkAt(int dirfd, string pathname, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int PosixClose(int fd);

    private static SafeFileHandle? OpenWindowsDirectoryHandle(string directory)
    {
        const uint FileListDirectory = 0x0001;
        const uint FileShareAll = 0x0001 | 0x0002 | 0x0004;
        const uint OpenExisting = 3;
        const uint FileFlagBackupSemantics = 0x02000000;
        const uint FileFlagOpenReparsePoint = 0x00200000;
        var handle = CreateFileW(
            directory,
            FileListDirectory,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        return handle;
    }

    [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
    private static extern int PosixFchmod(int fd, uint mode);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int PosixFsync(int fd);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int PosixFstat(int fd, [Out] byte[] statBuf);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint PosixGetEuid();

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int PosixFlock(int fd, int operation);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        [Out] char[] lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    private static bool IsBoundaryError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException or InvalidOperationException or System.Security.SecurityException;
}
