using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SharpCoder.Cli;

/// <summary>
/// Best-effort single-writer lock. It records the PID, process-start token, unique acquisition
/// token and machine name. On Unix, the fully populated lock file is written to a private temp
/// sibling and published atomically via <c>link(2)</c> so a competing process can never observe an
/// empty or half-written lock and mistake it for stale.
/// </summary>
internal sealed class SessionLock : IDisposable
{
    private const int PosixErrnoExist = 17; // EEXIST on Linux, macOS and FreeBSD
    private const int PosixLockExclusive = 2; // LOCK_EX on Linux, macOS and FreeBSD
    private const int PosixLockUnlock = 8; // LOCK_UN on Linux, macOS and FreeBSD
    private static readonly TimeSpan InitializingGracePeriod = TimeSpan.FromSeconds(5);

    private readonly string _path;
    private readonly string _lockToken;
    private FileStream? _stream;

    private static readonly OwnerDetails Owner = OwnerDetails.Create();

    private SessionLock(string path, string lockToken, FileStream stream)
    {
        _path = path;
        _lockToken = lockToken;
        _stream = stream;
    }

    /// <summary>Acquires <paramref name="fileName"/> in <paramref name="directory"/>.</summary>
    public static SessionLock Acquire(string directory, string fileName = ".lock")
    {
        Directory.CreateDirectory(directory);
        var lockPath = Path.Combine(directory, fileName);

        // On Unix, serialize lock check, stale reclamation and atomic link(2) publication across
        // processes using a short-lived flock(LOCK_EX) on the parent directory fd. This makes it
        // impossible for two reclaimers to race stale cleanup and unlink each other's new lock.
        using var dirGuard = TryAcquireUnixDirectoryFlock(directory);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            FileStream? stream = null;
            var lockToken = Guid.NewGuid().ToString("N");
            var info = new SessionLockInfo
            {
                ProcessId = Owner.ProcessId,
                ProcessStartToken = Owner.Token,
                LockToken = lockToken,
                ProcessStartedAt = Owner.StartedAt,
                AcquiredAt = DateTimeOffset.UtcNow,
                MachineName = Owner.MachineName,
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(info, SessionJson.Options);

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
            {
                // Write the complete lock record to a private sibling temp file first, flush, and
                // publish atomically via link(2). No competing process can ever observe a 0-byte
                // or partially written lock file at lockPath.
                var tempPath = Path.Combine(directory, $".{fileName}.{lockToken}.tmp");
                try
                {
                    stream = new FileStream(tempPath, new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.ReadWrite,
                        Share = FileShare.Read,
                        Options = FileOptions.WriteThrough,
                        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    });
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);

                    if (PosixLink(tempPath, lockPath) == 0)
                    {
                        TryDeleteTemp(tempPath);
                        return new SessionLock(lockPath, lockToken, stream);
                    }

                    var errno = Marshal.GetLastPInvokeError();
                    stream.Dispose();
                    stream = null;
                    TryDeleteTemp(tempPath);

                    if (errno == PosixErrnoExist)
                    {
                        HandleExistingLock(lockPath);
                        continue;
                    }

                    // Fall through to CreateNew on exotic filesystems that do not support hard links.
                }
                catch (SessionLockConflictException)
                {
                    stream?.Dispose();
                    TryDeleteTemp(tempPath);
                    throw;
                }
                catch
                {
                    stream?.Dispose();
                    TryDeleteTemp(tempPath);
                    throw;
                }
            }

            try
            {
                stream = new FileStream(lockPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.Read,
                    Options = FileOptions.WriteThrough,
                });
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
                SessionPermissions.SetUserOnlyFile(lockPath);
                return new SessionLock(lockPath, lockToken, stream);
            }
            catch (IOException) when (File.Exists(lockPath))
            {
                stream?.Dispose();
                HandleExistingLock(lockPath);
            }
            catch
            {
                stream?.Dispose();
                TryDeleteIfOwned(lockPath, lockToken);
                throw;
            }
        }

        throw new SessionLockConflictException($"Could not acquire session lock '{lockPath}'.");
    }

    private static void HandleExistingLock(string lockPath)
    {
        var owner = TryRead(lockPath);
        if (owner is null)
        {
            // A freshly created lock file that is still empty/initializing must NEVER be treated
            // as stale and unlinked from under a competing writer.
            if (IsRecentlyModified(lockPath))
            {
                throw new SessionLockConflictException(
                    $"Session lock '{lockPath}' is currently being acquired by another SharpCoder CLI. " +
                    "Retry once the other operation completes, or start with --no-session-history.");
            }
        }
        else if (IsLiveOwner(owner))
        {
            var pid = owner.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            throw new SessionLockConflictException(
                $"Session lock '{lockPath}' is owned by a live SharpCoder CLI (process {pid}). " +
                "Close the other CLI, or start with --no-session-history.");
        }

        if (!TryRemoveStale(lockPath))
        {
            throw new SessionLockConflictException(
                $"Could not remove stale session lock '{lockPath}'. Delete it manually or use --no-session-history.");
        }
    }

    private static bool IsRecentlyModified(string path)
    {
        try
        {
            var age = DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(path);
            return age < InitializingGracePeriod;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return true; // Fail closed: never unlink when state cannot be confirmed stale.
        }
    }

    private static void TryDeleteTemp(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    /// <summary>
    /// Verifies that this lock instance is still undisposed and still the on-disk owner at its
    /// original path. Used before committing a prepared session switch.
    /// </summary>
    public bool VerifyOwnership()
    {
        if (Volatile.Read(ref _stream) is null)
            return false;
        var parent = Path.GetDirectoryName(_path);
        if (string.IsNullOrEmpty(parent) || !SessionFileBoundary.IsOwnedRegularFile(parent, _path))
            return false;
        var info = TryRead(_path);
        return IsOwnedBy(info, _lockToken);
    }

    public void Dispose()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        if (stream is null)
            return;
        try
        {
            stream.Dispose();
        }
        finally
        {
            TryDeleteIfOwned(_path, _lockToken);
        }
    }

    private static SessionLockInfo? TryRead(string path)
    {
        try
        {
            // The owner keeps the lock open for writing with FileShare.Read. A plain
            // File.ReadAllText opens with FileShare.Read too, which would deny that existing
            // write handle on Windows; explicitly share read/write/delete while inspecting it.
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var json = reader.ReadToEnd();
            return JsonSerializer.Deserialize<SessionLockInfo>(json, SessionJson.Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                       NotSupportedException or JsonException)
        {
            return null;
        }
    }

    private static bool IsLiveOwner(SessionLockInfo? info)
    {
        if (info is null || info.ProcessId <= 0 ||
            !string.Equals(info.MachineName, Owner.MachineName, StringComparison.Ordinal))
            return false;
        if (string.Equals(info.ProcessStartToken, Owner.Token, StringComparison.Ordinal))
            return true;

        try
        {
            using var process = Process.GetProcessById(info.ProcessId);
            var started = new DateTimeOffset(process.StartTime.ToUniversalTime());
            return Math.Abs((started - info.ProcessStartedAt).TotalSeconds) <= 2;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                                       System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryRemoveStale(string path)
    {
        var info = TryRead(path);
        if (info is null ? IsRecentlyModified(path) : IsLiveOwner(info))
            return false;
        try
        {
            File.Delete(path);
            return !File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    internal static void TryDeleteIfOwned(string path, string lockToken)
    {
        if (string.IsNullOrEmpty(lockToken))
            return;
        var info = TryRead(path);
        if (!IsOwnedBy(info, lockToken))
            return;
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // A leftover lock is cleaned up on the next startup; never crash on shutdown.
        }
    }

    private static bool IsOwnedBy(SessionLockInfo? info, string lockToken)
    {
        if (info is null ||
            string.IsNullOrEmpty(lockToken) ||
            string.IsNullOrEmpty(info.LockToken) ||
            !string.Equals(info.ProcessStartToken, Owner.Token, StringComparison.Ordinal))
        {
            return false;
        }
        return string.Equals(info.LockToken, lockToken, StringComparison.Ordinal);
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int PosixLink(string oldpath, string newpath);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int PosixOpen(string path, int flags);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int PosixFlock(int fd, int operation);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int PosixClose(int fd);

    private static IDisposable? TryAcquireUnixDirectoryFlock(string directory)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD()))
            return null;

        int openFlags;
        if (OperatingSystem.IsLinux())
        {
            openFlags = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm
                ? 0x4000 | 0x80000 // O_DIRECTORY | O_CLOEXEC on arm64
                : 0x10000 | 0x80000; // O_DIRECTORY | O_CLOEXEC on x86_64
        }
        else if (OperatingSystem.IsMacOS())
        {
            openFlags = 0x100000 | 0x1000000;
        }
        else
        {
            openFlags = 0x20000 | 0x100000;
        }

        var fd = PosixOpen(directory, openFlags);
        if (fd < 0)
            return null;

        if (PosixFlock(fd, PosixLockExclusive) != 0)
        {
            PosixClose(fd);
            return null;
        }

        return new UnixFlockGuard(fd);
    }

    private sealed class UnixFlockGuard(int fd) : IDisposable
    {
        private int _fd = fd;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _fd, -1);
            if (current < 0)
                return;
            try { PosixFlock(current, PosixLockUnlock); }
            finally { PosixClose(current); }
        }
    }

    private sealed record OwnerDetails(int ProcessId, DateTimeOffset StartedAt, string Token, string MachineName)
    {
        public static OwnerDetails Create()
        {
            using var process = Process.GetCurrentProcess();
            var started = new DateTimeOffset(process.StartTime.ToUniversalTime());
            return new OwnerDetails(
                process.Id,
                started,
                $"{process.Id}:{started.UtcTicks}",
                Environment.MachineName);
        }
    }
}

/// <summary>A live process already owns the requested session or registry lock.</summary>
internal sealed class SessionLockConflictException(string message) : InvalidOperationException(message);
