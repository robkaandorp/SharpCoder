using System.Runtime.CompilerServices;
using SharpCoder;

namespace SharpCoder.Cli.Tests.Component;

/// <summary>
/// Scripted streams for composition smoke tests. Gates are explicit
/// <see cref="TaskCompletionSource"/> signals: no script waits on wall-clock time.
/// </summary>
internal static class StreamingScript
{
    public static async IAsyncEnumerable<StreamingUpdate> Updates(
        IReadOnlyList<Func<Task>>? hooks = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var hook in hooks ?? [])
            await hook().WaitAsync(ct);
        yield return StreamingUpdate.Completed(new AgentResult { Status = "Success", Message = string.Empty });
    }

    public static ToolCallUpdate ReadStarted(string path = "src/SlowTool.cs") => new()
    {
        Name = "read_file",
        CallId = "call-1",
        Arguments = new Dictionary<string, object?> { ["filePath"] = path },
    };

    public static ToolCallUpdate ReadFinished(string path = "src/SlowTool.cs") => new()
    {
        Name = "read_file",
        CallId = "call-1",
        Arguments = new Dictionary<string, object?> { ["filePath"] = path },
        Result = "ok",
        Elapsed = TimeSpan.FromSeconds(2),
    };
}
