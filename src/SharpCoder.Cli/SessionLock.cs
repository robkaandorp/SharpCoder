using System.Diagnostics;
using System.Text.Json;

namespace SharpCoder.Cli;

/// <summary>
/// Best-effort single-writer lock. It records the PID, process-start token and machine name; a
/// stale lock from a dead process is removed, while a live owner fails startup with an actionable
/// message instead of racing writes to <c>latest.json</c> or <c>workspaces.json</c>.
/// </summary>
internal sealed class SessionLock : IDisposable
{
    private readonly string _path;
    private FileStream? _stream;

    private static readonly OwnerDetails Owner = OwnerDetails.Create();

    private SessionLock(string path, FileStream stream)
    {
        _path = path;
        _stream = stream;
    }

    /// <summary>Acquires <paramref name="fileName"/> in <paramref name="directory"/>.</summary>
    public static SessionLock Acquire(string directory, string fileName = ".lock")
    {
        Directory.CreateDirectory(directory);
        var lockPath = Path.Combine(directory, fileName);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            FileStream? stream = null;
            try
            {
                stream = new FileStream(lockPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.Read,
                    Options = FileOptions.WriteThrough,
                });
                var info = new SessionLockInfo
                {
                    ProcessId = Owner.ProcessId,
                    ProcessStartToken = Owner.Token,
                    ProcessStartedAt = Owner.StartedAt,
                    AcquiredAt = DateTimeOffset.UtcNow,
                    MachineName = Owner.MachineName,
                };
                var bytes = JsonSerializer.SerializeToUtf8Bytes(info, SessionJson.Options);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
                SessionPermissions.SetUserOnlyFile(lockPath);
                return new SessionLock(lockPath, stream);
            }
            catch (IOException) when (File.Exists(lockPath))
            {
                stream?.Dispose();
                var owner = TryRead(lockPath);
                if (IsLiveOwner(owner))
                {
                    var pid = owner?.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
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
            catch
            {
                stream?.Dispose();
                TryDeleteIfOwned(lockPath);
                throw;
            }
        }

        throw new SessionLockConflictException($"Could not acquire session lock '{lockPath}'.");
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
            TryDeleteIfOwned(_path);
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
        if (IsLiveOwner(info))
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

    private static void TryDeleteIfOwned(string path)
    {
        var info = TryRead(path);
        if (info is null || !string.Equals(info.ProcessStartToken, Owner.Token, StringComparison.Ordinal))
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
