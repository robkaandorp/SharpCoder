using System.Text.Json;
using Microsoft.Extensions.AI;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary><c>/compact clear</c>: archive the active context as a pre-clear snapshot, then empty it.</summary>
public class CompactClearCommandTests
{
    [Fact]
    public async Task Clear_ManagedSession_ArchivesFullHistoryThenEmptiesContext()
    {
        using var h = new Harness();
        var active = await h.StartAsync(messages: 6);
        active.Session.LastKnownContextTokens = 5_000;
        active.Session.InputTokensUsed = 1_234;
        active.Session.OutputTokensUsed = 567;
        active.Session.TotalToolCalls = 9;
        var sessionId = active.Session.SessionId;
        var createdAt = active.Session.CreatedAt;
        await h.Manager.SaveLatestAsync(active.Session, Ct);

        await h.Handler.HandleCompactAsync("clear", Ct);

        var directory = active.Info.Directory!;
        var archive = await AgentSession.LoadAsync(
            Path.Combine(directory, "context", "000001-pre-clear.json"), Ct);
        Assert.Equal(6, archive.MessageHistory.Count);
        Assert.Equal(sessionId, archive.SessionId);

        var latest = await AgentSession.LoadAsync(Path.Combine(directory, "latest.json"), Ct);
        Assert.Empty(latest.MessageHistory);
        Assert.Empty(active.Session.MessageHistory);
        Assert.Equal(sessionId, latest.SessionId);
        Assert.Equal(0, latest.LastKnownContextTokens);
        Assert.Equal(1_234, latest.InputTokensUsed);
        Assert.Equal(567, latest.OutputTokensUsed);
        Assert.Equal(9, latest.TotalToolCalls);
        Assert.Equal(createdAt, latest.CreatedAt);

        Assert.Contains("Context cleared — 6 messages archived as context/000001-pre-clear.json.",
            h.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Clear_WritesClearedCheckpointRowAndBoundedEventWithoutMessageText()
    {
        using var h = new Harness();
        var active = await h.StartAsync(messages: 4);
        var manifestBefore = ReadManifest(active);

        await h.Handler.HandleCompactAsync("CLEAR", Ct);

        var directory = active.Info.Directory!;
        var row = Assert.Single(
            ReadLines<CheckpointRecord>(Path.Combine(directory, "checkpoints.jsonl")),
            r => r.Kind == "cleared");
        Assert.Equal("Clear", row.Reason);
        Assert.Equal(1, row.Number);
        Assert.Equal("context/000001-pre-clear.json", row.File);
        Assert.Equal(4, row.MessagesBefore);
        Assert.Equal(0, row.MessagesAfter);
        Assert.Equal(0L, row.TokensAfter);
        Assert.DoesNotContain(
            ReadLines<CheckpointRecord>(Path.Combine(directory, "checkpoints.jsonl")),
            r => r.Kind == "pending");

        var cleared = Assert.Single(
            ReadLines<SessionEventRecord>(Path.Combine(directory, "events.jsonl")),
            e => e.Kind == "context_cleared");
        Assert.Equal("Clear", cleared.Reason);
        Assert.Equal(1, cleared.Checkpoint);
        Assert.Equal("context/000001-pre-clear.json", cleared.File);
        Assert.DoesNotContain("Turn message", cleared.Detail ?? string.Empty, StringComparison.Ordinal);

        Assert.Equal(manifestBefore.NextCheckpoint + 1, ReadManifest(active).NextCheckpoint);
    }

    [Fact]
    public async Task Clear_AlreadyEmpty_WritesNothing()
    {
        using var h = new Harness();
        var active = await h.StartAsync(messages: 0);
        var contextFiles = Directory.GetFiles(Path.Combine(active.Info.Directory!, "context"));
        var checkpointRows = File.ReadAllLines(Path.Combine(active.Info.Directory!, "checkpoints.jsonl")).Length;

        await h.Handler.HandleCompactAsync("clear", Ct);

        Assert.Contains("Context is already empty.", h.Console.Output, StringComparison.Ordinal);
        Assert.Equal(contextFiles.Length, Directory.GetFiles(Path.Combine(active.Info.Directory!, "context")).Length);
        Assert.Equal(checkpointRows, File.ReadAllLines(Path.Combine(active.Info.Directory!, "checkpoints.jsonl")).Length);
    }

    [Fact]
    public async Task Clear_ThenTurn_RecordsTheNewTurnAndNextClearGetsNextNumber()
    {
        using var h = new Harness();
        var active = await h.StartAsync(messages: 4);
        await h.Manager.RecordTurnAsync(active.Session, "seed", Ct);

        await h.Handler.HandleCompactAsync("clear", Ct);
        active.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, "first after clear"));
        active.Session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "reply after clear"));
        await h.Manager.RecordTurnAsync(active.Session, "first after clear", Ct);

        var directory = active.Info.Directory!;
        var turns = ReadLines<SessionEventRecord>(Path.Combine(directory, "events.jsonl"))
            .Where(e => e.Kind == "turn")
            .ToArray();
        Assert.Equal(2, turns.Length);
        Assert.Equal("first after clear", turns[^1].UserInput);
        Assert.Equal(2, turns[^1].TotalMessages);

        await h.Handler.HandleCompactAsync("clear", Ct);
        Assert.True(File.Exists(Path.Combine(directory, "context", "000001-pre-clear.json")));
        Assert.True(File.Exists(Path.Combine(directory, "context", "000002-pre-clear.json")));

        // A repeat on the now-empty context is a no-op.
        await h.Handler.HandleCompactAsync("clear", Ct);
        Assert.False(File.Exists(Path.Combine(directory, "context", "000003-pre-clear.json")));
    }

    [Fact]
    public async Task Clear_SnapshotWriteFails_LeavesHistoryAndIndexUntouched()
    {
        using var h = new Harness();
        var active = await h.StartAsync(messages: 4);
        await h.Manager.SaveLatestAsync(active.Session, Ct);
        var directory = active.Info.Directory!;
        // A directory squatting on the snapshot path makes the atomic move fail.
        Directory.CreateDirectory(Path.Combine(directory, "context", "000001-pre-clear.json"));
        var latestBefore = await File.ReadAllTextAsync(Path.Combine(directory, "latest.json"), Ct);
        var nextBefore = ReadManifest(active).NextCheckpoint;

        await h.Handler.HandleCompactAsync("clear", Ct);

        Assert.Contains("error:", h.Console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Context cleared", h.Console.Output, StringComparison.Ordinal);
        Assert.Equal(4, active.Session.MessageHistory.Count);
        Assert.Equal(latestBefore, await File.ReadAllTextAsync(Path.Combine(directory, "latest.json"), Ct));
        Assert.Equal(nextBefore, ReadManifest(active).NextCheckpoint);
        Assert.DoesNotContain(
            ReadLines<CheckpointRecord>(Path.Combine(directory, "checkpoints.jsonl")),
            r => r.Kind == "cleared");
        Assert.DoesNotContain(
            ReadLines<SessionEventRecord>(Path.Combine(directory, "events.jsonl")),
            e => e.Kind == "context_cleared");
    }

    [Fact]
    public async Task Clear_ManifestWriteFails_RemovesSnapshotAndKeepsHistory()
    {
        using var h = new Harness();
        var active = await h.StartAsync(messages: 4);
        var directory = active.Info.Directory!;
        var manifestPath = Path.Combine(directory, "session.json");
        var nextBefore = ReadManifest(active).NextCheckpoint;
        File.Delete(manifestPath);
        Directory.CreateDirectory(manifestPath); // atomic replacement now fails

        await h.Handler.HandleCompactAsync("clear", Ct);

        Assert.Contains("error:", h.Console.Output, StringComparison.Ordinal);
        Assert.Equal(4, active.Session.MessageHistory.Count);
        Assert.False(File.Exists(Path.Combine(directory, "context", "000001-pre-clear.json")));
        Assert.Equal(nextBefore, active.Manifest!.NextCheckpoint);
    }

    [Fact]
    public async Task Clear_IndexRowFailsAfterDurableSnapshot_WarnsAndStillClears()
    {
        using var h = new Harness();
        var active = await h.StartAsync(messages: 4);
        var directory = active.Info.Directory!;
        var checkpointsPath = Path.Combine(directory, "checkpoints.jsonl");
        File.Delete(checkpointsPath);
        Directory.CreateDirectory(checkpointsPath); // atomic append now fails

        await h.Handler.HandleCompactAsync("clear", Ct);

        Assert.Contains(h.Warnings, w => w.Contains("context clear metadata failed", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(directory, "context", "000001-pre-clear.json")));
        Assert.Empty(active.Session.MessageHistory);
        var latest = await AgentSession.LoadAsync(Path.Combine(directory, "latest.json"), Ct);
        Assert.Empty(latest.MessageHistory);
    }

    [Fact]
    public async Task Clear_NoSessionHistory_ConfirmedClearsMemoryWithoutWritingFiles()
    {
        using var h = new Harness(noSessionHistory: true, readKey: () => 'y', interactive: true);
        var active = await h.StartAsync(messages: 4);

        await h.Handler.HandleCompactAsync("clear", Ct);

        Assert.Contains("Clear the context?", h.Console.Output, StringComparison.Ordinal);
        Assert.Contains("not archived: --no-session-history", h.Console.Output, StringComparison.Ordinal);
        Assert.Empty(active.Session.MessageHistory);
        Assert.False(Directory.Exists(h.Root.HomePath));
    }

    [Theory]
    [InlineData('n')]
    [InlineData('\r')]
    public async Task Clear_NoSessionHistory_DeclinedKeepsHistory(char key)
    {
        using var h = new Harness(noSessionHistory: true, readKey: () => key, interactive: true);
        var active = await h.StartAsync(messages: 4);

        await h.Handler.HandleCompactAsync("clear", Ct);

        Assert.Contains("Clear cancelled.", h.Console.Output, StringComparison.Ordinal);
        Assert.Equal(4, active.Session.MessageHistory.Count);
    }

    [Fact]
    public async Task Clear_NoSessionHistory_NonInteractiveFailsClosed()
    {
        using var h = new Harness(noSessionHistory: true, readKey: () => 'y', interactive: false);
        var active = await h.StartAsync(messages: 4);

        await h.Handler.HandleCompactAsync("clear", Ct);

        Assert.Contains("requires an interactive terminal", h.Console.Output, StringComparison.Ordinal);
        Assert.Equal(4, active.Session.MessageHistory.Count);
    }

    [Fact]
    public async Task Clear_NoSessionHistory_AlreadyEmptyDoesNotPrompt()
    {
        var prompted = false;
        using var h = new Harness(noSessionHistory: true, readKey: () => { prompted = true; return 'y'; }, interactive: true);
        await h.StartAsync(messages: 0);

        await h.Handler.HandleCompactAsync("clear", Ct);

        Assert.False(prompted);
        Assert.Contains("Context is already empty.", h.Console.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("drop", "unknown /compact subcommand 'drop'")]
    [InlineData("clear everything", "/compact clear takes no arguments.")]
    public async Task Clear_BadSubcommandOrExtraArguments_ReportErrorAndClearNothing(string arg, string expected)
    {
        using var h = new Harness();
        var active = await h.StartAsync(messages: 4);

        await h.Handler.HandleCompactAsync(arg, Ct);

        Assert.Contains(expected, h.Console.Output, StringComparison.Ordinal);
        Assert.Equal(4, active.Session.MessageHistory.Count);
        Assert.False(File.Exists(Path.Combine(active.Info.Directory!, "context", "000001-pre-clear.json")));
        Assert.False(h.SummarizerCalled);
    }

    [Fact]
    public async Task Clear_DoesNotCallTheSummarizer()
    {
        using var h = new Harness();
        await h.StartAsync(messages: 6);

        await h.Handler.HandleCompactAsync("clear", Ct);

        Assert.False(h.SummarizerCalled);
    }

    [Fact]
    public async Task Checkpoints_ListsPreClearSnapshot()
    {
        using var h = new Harness();
        await h.StartAsync(messages: 4);
        await h.Handler.HandleCompactAsync("clear", Ct);

        var list = await h.Manager.ListCheckpointsAsync(Ct);

        var entry = Assert.Single(list.Checkpoints, e => e.Kind == "pre-clear");
        Assert.Equal(1, entry.Number);
        Assert.Equal("cleared", entry.Status);
        Assert.Equal("Clear", entry.Reason);
        Assert.Equal(4, entry.MessagesBefore);
        Assert.Equal(0, entry.MessagesAfter);
    }

    [Fact]
    public async Task Prune_CountPolicy_DeletesOldPreClearSnapshotsButKeepsProtectedOnes()
    {
        using var h = new Harness(sessionMaxCheckpoints: 1);
        var active = await h.StartAsync(messages: 2);
        var directory = active.Info.Directory!;
        for (var i = 0; i < 3; i++)
        {
            await h.Handler.HandleCompactAsync("clear", Ct);
            active.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, $"again {i}"));
        }

        var result = await h.Manager.PruneAsync(Ct);

        Assert.Equal(2, result.DeletedCheckpointFiles);
        var context = Path.Combine(directory, "context");
        Assert.False(File.Exists(Path.Combine(context, "000001-pre-clear.json")));
        Assert.False(File.Exists(Path.Combine(context, "000002-pre-clear.json")));
        Assert.True(File.Exists(Path.Combine(context, "000003-pre-clear.json")));
        Assert.True(File.Exists(Path.Combine(context, SessionNaming.InitialSnapshotName)));
        var rows = ReadLines<CheckpointRecord>(Path.Combine(directory, "checkpoints.jsonl"));
        Assert.DoesNotContain(rows, r => r.File == "context/000001-pre-clear.json");
        Assert.Contains(rows, r => r.File == "context/000003-pre-clear.json");
    }

    [Fact]
    public async Task Prune_AgePolicy_NeverDeletesAPendingCompactionOrAnOrphanSnapshot()
    {
        var now = new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
        using var h = new Harness(sessionRetentionDays: 1, utcNow: () => now);
        var active = await h.StartAsync(messages: 2);
        var context = Path.Combine(active.Info.Directory!, "context");
        var orphan = Path.Combine(context, "000009-pre-clear.json");
        await File.WriteAllTextAsync(orphan, "{}", Ct);

        await h.Manager.PruneAsync(Ct);

        Assert.True(File.Exists(orphan));
    }

    [Fact]
    public async Task Fork_AfterClear_CopiesPreClearSnapshotAndForkHasEmptyContext()
    {
        using var h = new Harness();
        var active = await h.StartAsync(messages: 4);
        await h.Handler.HandleCompactAsync("clear", Ct);

        var forked = await h.Manager.ForkAsync(null, ct: Ct);

        var context = Path.Combine(forked.Info.Directory!, "context");
        Assert.True(File.Exists(Path.Combine(context, "000001-pre-clear.json")));
        Assert.Empty(forked.Session.MessageHistory);
        Assert.NotEqual(active.Session.SessionId, forked.Session.SessionId);
    }

    [Fact]
    public async Task Clear_ThenSessionSwitch_LeavesTheOldSessionEmptyAndTheNewOneUntouched()
    {
        using var h = new Harness();
        var first = await h.StartAsync(messages: 4);
        var firstDirectory = first.Info.Directory!;
        await h.Handler.HandleCompactAsync("clear", Ct);

        await h.Handler.HandleNewAsync("second", Ct);
        var second = h.Manager.Active!;
        second.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, "second session message"));

        Assert.Single(second.Session.MessageHistory);
        var oldLatest = await AgentSession.LoadAsync(Path.Combine(firstDirectory, "latest.json"), Ct);
        Assert.Empty(oldLatest.MessageHistory);
        Assert.False(File.Exists(Path.Combine(second.Info.Directory!, "context", "000001-pre-clear.json")));
    }

    [Fact]
    public async Task ClearContextAsync_Cancelled_BeforeArchive_KeepsHistory()
    {
        using var h = new Harness();
        var active = await h.StartAsync(messages: 4);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => h.Manager.ClearContextAsync(active.Session, cts.Token));

        Assert.Equal(4, active.Session.MessageHistory.Count);
        Assert.False(File.Exists(Path.Combine(active.Info.Directory!, "context", "000001-pre-clear.json")));
    }

    [Fact]
    public void ReplHelp_ListsCompactClear()
    {
        var console = TestConsoleFactory.Create(width: 200);
        new ConsoleUi { RenderConsole = console }.ShowReplHelp();

        Assert.Contains("/compact clear", console.Output, StringComparison.Ordinal);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SessionManifest ReadManifest(ManagedSession active) =>
        JsonSerializer.Deserialize<SessionManifest>(
            File.ReadAllText(active.ManifestPath!), SessionJson.Options)!;

    private static List<T> ReadLines<T>(string path) =>
        File.ReadAllLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonSerializer.Deserialize<T>(line, SessionJson.Options)!)
            .ToList();

    private sealed class Harness : IDisposable
    {
        public Harness(
            bool noSessionHistory = false,
            Func<char?>? readKey = null,
            bool interactive = true,
            int? sessionMaxCheckpoints = null,
            int? sessionRetentionDays = null,
            Func<DateTimeOffset>? utcNow = null)
        {
            Console = TestConsoleFactory.Create(width: 200);
            var ui = new ConsoleUi { RenderConsole = Console };
            var options = Root.Options(
                noSessionHistory: noSessionHistory,
                noEnvContext: true,
                noWebTools: true,
                sessionMaxCheckpoints: sessionMaxCheckpoints,
                sessionRetentionDays: sessionRetentionDays);
            Manager = new SessionManager(Root.Home(), options, "test-version", utcNow: utcNow)
            {
                WarningSink = Warnings.Add,
            };
            Handler = new SessionCommandHandler(
                Manager,
                ui,
                contextTokens: null,
                new SessionArtifactTools(Manager, options),
                readPruneKey: readKey,
                canPromptInteractively: () => interactive,
                compactSession: (_, _) =>
                {
                    SummarizerCalled = true;
                    return Task.FromResult(true);
                });
        }

        public SessionTestRoot Root { get; } = new();

        public TestConsole Console { get; }

        public SessionManager Manager { get; }

        public SessionCommandHandler Handler { get; }

        public List<string> Warnings { get; } = [];

        public bool SummarizerCalled { get; private set; }

        public async Task<ManagedSession> StartAsync(int messages)
        {
            var active = await Manager.LoadOrCreateAsync(Ct);
            for (var i = 0; i < messages; i++)
            {
                var role = i % 2 == 0 ? ChatRole.User : ChatRole.Assistant;
                active.Session.MessageHistory.Add(
                    new ChatMessage(role, $"Turn message {i + 1} with enough content to summarize."));
            }
            return active;
        }

        public void Dispose()
        {
            Manager.Dispose();
            Root.Dispose();
        }
    }
}
