using System.Text.Json;

namespace SharpCoder.Cli.Tests;

/// <summary>Phase-6 regressions for system-wide retention, checkpoint browsing and pruning.</summary>
public class SessionRetentionTests
{
    [Fact]
    public async Task ListCheckpointsAsync_IncludesInitialAndLatestCompactionMetadata()
    {
        using var root = new SessionTestRoot();
        var now = new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
        using var manager = new SessionManager(root.Home(), root.Options(), "test-version", utcNow: () => now);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var fileName = SessionNaming.FormatCheckpoint(1, "pre-compaction");
        var path = Path.Combine(active.Info.Directory!, "context", fileName);
        await File.WriteAllTextAsync(path, "{\"messages\":[]}", TestContext.Current.CancellationToken);
        await SessionEventLog.AppendAsync(active.CheckpointsPath!, new CheckpointRecord
        {
            Kind = "pending",
            TimestampUtc = now,
            Number = 1,
            File = $"context/{fileName}",
        }, TestContext.Current.CancellationToken);
        await SessionEventLog.AppendAsync(active.CheckpointsPath!, new CheckpointRecord
        {
            Kind = "compacted",
            TimestampUtc = now,
            Number = 1,
            File = $"context/{fileName}",
            Reason = "Threshold",
            MessagesBefore = 10,
            MessagesAfter = 4,
            ReductionPercent = 60,
        }, TestContext.Current.CancellationToken);

        var result = await manager.ListCheckpointsAsync(TestContext.Current.CancellationToken);

        Assert.Contains(result.Checkpoints, entry => entry.Number == 0 && entry.Kind == "initial");
        Assert.Contains(result.Checkpoints, entry =>
            entry.Number == 1 && entry.Kind == "pre-compaction" && entry.Status == "compacted");
        Assert.DoesNotContain(result.Checkpoints, entry => entry.Status == "pending");
        Assert.All(result.Checkpoints, entry => Assert.False(string.IsNullOrWhiteSpace(entry.File)));
    }

    [Fact]
    public async Task PruneAsync_CountPolicy_DeletesOnlyOldCompletedPreCompactionSnapshots()
    {
        using var root = new SessionTestRoot();
        var now = new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
        using var manager = new SessionManager(
            root.Home(), root.Options(sessionMaxCheckpoints: 1), "test-version", utcNow: () => now);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var contextDirectory = Path.Combine(active.Info.Directory!, "context");

        for (var number = 1; number <= 3; number++)
        {
            var fileName = SessionNaming.FormatCheckpoint(number, "pre-compaction");
            var path = Path.Combine(contextDirectory, fileName);
            await File.WriteAllTextAsync(path, "snapshot", TestContext.Current.CancellationToken);
            File.SetLastWriteTimeUtc(path, now.UtcDateTime);
            await SessionEventLog.AppendAsync(active.CheckpointsPath!, new CheckpointRecord
            {
                Kind = "compacted",
                TimestampUtc = now,
                Number = number,
                File = $"context/{fileName}",
            }, TestContext.Current.CancellationToken);
        }

        var forkFileName = SessionNaming.FormatCheckpoint(4, "fork-source");
        await File.WriteAllTextAsync(
            Path.Combine(contextDirectory, forkFileName), "fork", TestContext.Current.CancellationToken);
        await SessionEventLog.AppendAsync(active.CheckpointsPath!, new CheckpointRecord
        {
            Kind = "fork-source",
            TimestampUtc = now,
            Number = 4,
            File = $"context/{forkFileName}",
        }, TestContext.Current.CancellationToken);

        var pendingFileName = SessionNaming.FormatCheckpoint(5, "pre-compaction");
        await File.WriteAllTextAsync(
            Path.Combine(contextDirectory, pendingFileName), "pending", TestContext.Current.CancellationToken);
        await SessionEventLog.AppendAsync(active.CheckpointsPath!, new CheckpointRecord
        {
            Kind = "pending",
            TimestampUtc = now,
            Number = 5,
            File = $"context/{pendingFileName}",
        }, TestContext.Current.CancellationToken);

        var result = await manager.PruneAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, result.DeletedCheckpointFiles);
        Assert.False(File.Exists(Path.Combine(contextDirectory, SessionNaming.FormatCheckpoint(1, "pre-compaction"))));
        Assert.False(File.Exists(Path.Combine(contextDirectory, SessionNaming.FormatCheckpoint(2, "pre-compaction"))));
        Assert.True(File.Exists(Path.Combine(contextDirectory, SessionNaming.FormatCheckpoint(3, "pre-compaction"))));
        Assert.True(File.Exists(Path.Combine(contextDirectory, SessionNaming.InitialSnapshotName)));
        Assert.True(File.Exists(Path.Combine(contextDirectory, forkFileName)));
        Assert.True(File.Exists(Path.Combine(contextDirectory, pendingFileName)));
        Assert.True(File.Exists(Path.Combine(active.Info.Directory!, "latest.json")));
        Assert.True(File.Exists(Path.Combine(active.Info.Directory!, "session.json")));

        var checkpointText = await File.ReadAllTextAsync(
            active.CheckpointsPath!, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("000001-pre-compaction.json", checkpointText, StringComparison.Ordinal);
        Assert.DoesNotContain("000002-pre-compaction.json", checkpointText, StringComparison.Ordinal);
        Assert.Contains("000003-pre-compaction.json", checkpointText, StringComparison.Ordinal);
        Assert.Contains("fork-source", checkpointText, StringComparison.Ordinal);
        Assert.Contains("pending", checkpointText, StringComparison.Ordinal);
        Assert.Contains("initial", checkpointText, StringComparison.Ordinal);
        Assert.Contains("retention_pruned",
            await File.ReadAllTextAsync(active.EventsPath!, TestContext.Current.CancellationToken),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task PruneAsync_AgePolicy_TrimsOldEventsAndKeepsProtectedState()
    {
        using var root = new SessionTestRoot();
        var now = new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
        var old = now.AddDays(-10);
        using var manager = new SessionManager(
            root.Home(), root.Options(sessionRetentionDays: 1), "test-version", utcNow: () => now);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var contextDirectory = Path.Combine(active.Info.Directory!, "context");
        var oldFileName = SessionNaming.FormatCheckpoint(1, "pre-compaction");
        var oldPath = Path.Combine(contextDirectory, oldFileName);
        await File.WriteAllTextAsync(oldPath, "old snapshot", TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(oldPath, old.UtcDateTime);
        await SessionEventLog.AppendAsync(active.CheckpointsPath!, new CheckpointRecord
        {
            Kind = "compacted",
            TimestampUtc = old,
            Number = 1,
            File = $"context/{oldFileName}",
        }, TestContext.Current.CancellationToken);
        await SessionEventLog.AppendAsync(active.EventsPath!, new SessionEventRecord
        {
            Kind = "turn",
            TimestampUtc = old,
            Detail = "OLD-EVENT",
        }, TestContext.Current.CancellationToken);
        await SessionEventLog.AppendAsync(active.EventsPath!, new SessionEventRecord
        {
            Kind = "turn",
            TimestampUtc = now,
            Detail = "RECENT-EVENT",
        }, TestContext.Current.CancellationToken);

        var result = await manager.PruneAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, result.DeletedCheckpointFiles);
        Assert.True(result.DeletedEventLines >= 1);
        Assert.False(File.Exists(oldPath));
        Assert.True(File.Exists(Path.Combine(active.Info.Directory!, "latest.json")));
        Assert.True(File.Exists(Path.Combine(active.Info.Directory!, "session.json")));
        var eventsText = await File.ReadAllTextAsync(
            active.EventsPath!, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("OLD-EVENT", eventsText, StringComparison.Ordinal);
        Assert.Contains("RECENT-EVENT", eventsText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PruneAsync_NoPolicy_DeletesNothingAndReportsWhy()
    {
        using var root = new SessionTestRoot();
        using var manager = new SessionManager(root.Home(), root.Options(), "test-version");
        await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        var result = await manager.PruneAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, result.DeletedCheckpointFiles);
        Assert.Equal(0, result.DeletedCheckpointRows);
        Assert.Equal(0, result.DeletedEventLines);
        Assert.Contains("No retention policy", result.Warning!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadOrCreateAsync_StoresSystemWideRetentionSnapshotInManifest()
    {
        using var root = new SessionTestRoot();
        using var manager = new SessionManager(
            root.Home(),
            root.Options(sessionRetentionDays: 30, sessionMaxCheckpoints: 7),
            "test-version");
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        var json = await File.ReadAllTextAsync(
            Path.Combine(active.Info.Directory!, "session.json"), TestContext.Current.CancellationToken);
        var manifest = JsonSerializer.Deserialize<SessionManifest>(json, SessionJson.Options)!;

        Assert.Equal(30, manifest.Retention.RetentionDays);
        Assert.Equal(7, manifest.Retention.MaxCheckpoints);
    }
}
