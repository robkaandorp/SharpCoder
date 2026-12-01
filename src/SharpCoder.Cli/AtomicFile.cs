using System.Text;
using System.Text.Json;

namespace SharpCoder.Cli;

/// <summary>
/// Atomic, user-only JSON/text writes for managed-session metadata. Every write goes through a
/// uniquely named sibling temp file followed by one <c>File.Move(overwrite: true)</c>, so a reader
/// sees either the previous complete file or the new complete file.
/// </summary>
internal static class AtomicFile
{
    private const int ReplaceAttempts = 6;

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static Task WriteTextAsync(string path, string contents, CancellationToken ct = default) =>
        WriteBytesAsync(path, Utf8NoBom.GetBytes(contents), ct);

    public static Task WriteJsonAsync<T>(string path, T value, JsonSerializerOptions options, CancellationToken ct = default) =>
        WriteTextAsync(path, JsonSerializer.Serialize(value, options) + "\n", ct);

    public static async Task WriteBytesAsync(string path, byte[] contents, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(tempPath, contents, ct).ConfigureAwait(false);
            SessionPermissions.SetUserOnlyFile(tempPath);
            await MoveWithRetryAsync(tempPath, fullPath, ct).ConfigureAwait(false);
            SessionPermissions.SetUserOnlyFile(fullPath);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    /// <summary>
    /// Overwrite-replaces a managed-session file. Windows can briefly hold the destination open
    /// (for example through indexing/antivirus), so transient sharing failures are retried a few
    /// times before surfacing the original I/O error.
    /// </summary>
    private static async Task MoveWithRetryAsync(string tempPath, string fullPath, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tempPath, fullPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < ReplaceAttempts &&
                                       ex is UnauthorizedAccessException or IOException)
            {
                await Task.Delay(20 * attempt, ct).ConfigureAwait(false);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // A leftover temp file is harmless; never mask the original write failure.
        }
    }
}
