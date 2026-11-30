using System.Text.Json;

namespace SharpCoder.Cli.Tests;

public class SessionEventLogTests
{
    [Fact]
    public async Task ConcurrentAppends_KeepEveryCompleteJsonLine()
    {
        using var root = new SessionTestRoot();
        var path = Path.Combine(root.Root, "events.jsonl");
        var writes = Enumerable.Range(0, 24)
            .Select(index => Task.Run(() => SessionEventLog.AppendAsync(
                path,
                new SessionEventRecord
                {
                    Kind = "test",
                    TimestampUtc = DateTimeOffset.UtcNow,
                    Checkpoint = index,
                },
                TestContext.Current.CancellationToken)))
            .ToArray();

        await Task.WhenAll(writes);

        var lines = (await File.ReadAllLinesAsync(path, TestContext.Current.CancellationToken))
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToArray();
        Assert.Equal(24, lines.Length);
        var numbers = lines
            .Select(line => JsonSerializer.Deserialize<SessionEventRecord>(line, SessionJson.Options)!.Checkpoint!.Value)
            .OrderBy(number => number)
            .ToArray();
        Assert.Equal(Enumerable.Range(0, 24), numbers);
    }

    [Fact]
    public void Sanitize_BoundsTextAndReplacesControlCharacters()
    {
        var text = new string('a', SessionEventLog.MaxPreviewChars + 100) + "\u001b[31m\u0007";

        var sanitized = SessionEventLog.Sanitize(text, SessionEventLog.MaxPreviewChars);

        Assert.Equal(SessionEventLog.MaxPreviewChars, sanitized.Length);
        Assert.DoesNotContain(sanitized, ch => char.IsControl(ch));
    }
}
