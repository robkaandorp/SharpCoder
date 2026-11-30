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
            File.Move(tempPath, fullPath, overwrite: true);
            SessionPermissions.SetUserOnlyFile(fullPath);
        }
        finally
        {
            TryDelete(tempPath);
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
