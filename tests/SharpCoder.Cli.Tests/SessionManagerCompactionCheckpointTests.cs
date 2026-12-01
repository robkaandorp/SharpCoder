using System.Text.Json;
using Microsoft.Extensions.AI;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// File-level regressions for the CLI's compaction checkpoint writer and bounded event log.
/// The core hook is covered separately in SharpCoder.Tests.CompactionCheckpointTests.
/// </summary>
public class SessionManagerCompactionCheckpointTests
{
    [Fact]
    public async Task SuccessfulCompaction_WritesOnePreCompactionSnapshotAndCompactedLatest()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        active.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, "active turn before compaction"));
        await manager.SaveLatestAsync(active.Session, TestContext.Current.CancellationToken);

        var before = Snapshot(active.Session.SessionId, "old-1", "old-2", "old-3", "active turn");
        var after = Snapshot(active.Session.SessionId, "[CONTEXT SUMMARY]", "active turn");
        var result = new CompactionResult(1_000, 100, 4, 2);

        await manager.WriteCompactionCheckpointAsync(
            Checkpoint(CompactionCheckpointPhase.Before, CompactionCheckpointReason.Threshold, before),
            TestContext.Current.CancellationToken);
        await manager.WriteCompactionCheckpointAsync(
            Checkpoint(CompactionCheckpointPhase.After, CompactionCheckpointReason.Threshold, after, result),
            TestContext.Current.CancellationToken);

        var directory = active.Info.Directory!;
        var contextFiles = Directory.GetFiles(Path.Combine(directory, "context"), "*.json")
            .Select(path => Path.GetFileName(path)!)
            .ToArray();
        Assert.Equal(2, contextFiles.Length);
        Assert.Contains(SessionNaming.InitialSnapshotName, contextFiles!);
        Assert.Contains("000001-pre-compaction.json", contextFiles!);
        Assert.DoesNotContain(contextFiles!, name => name.Contains("post-compaction", StringComparison.Ordinal));

        var preCompaction = await AgentSession.LoadAsync(
            Path.Combine(directory, "context", "000001-pre-compaction.json"),
            TestContext.Current.CancellationToken);
        Assert.Equal(active.Session.SessionId, preCompaction.SessionId);
        Assert.Equal(4, preCompaction.MessageHistory.Count);
        Assert.Equal("active turn", preCompaction.MessageHistory[3].Text);
        Assert.Equal(42, preCompaction.InputTokensUsed);

        var latest = await AgentSession.LoadAsync(
            Path.Combine(directory, "latest.json"), TestContext.Current.CancellationToken);
        Assert.Equal(active.Session.SessionId, latest.SessionId);
        Assert.Equal(2, latest.MessageHistory.Count);
        Assert.Equal("[CONTEXT SUMMARY]", latest.MessageHistory[0].Text);

        Assert.Equal(2, ReadManifest(Path.Combine(directory, "session.json")).NextCheckpoint);
        var allCheckpoints = ReadCheckpoints(Path.Combine(directory, "checkpoints.jsonl"));
        Assert.Contains("initial", allCheckpoints.Select(record => record.Kind));
        var checkpoints = allCheckpoints
            .Where(record => !string.Equals(record.Kind, "initial", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(new[] { "pending", "compacted" }, checkpoints.Select(record => record.Kind));
        Assert.Equal(1, checkpoints[0].Number);
        Assert.Equal("context/000001-pre-compaction.json", checkpoints[0].File);
        Assert.Equal("Threshold", checkpoints[0].Reason);
        Assert.Equal("copilot/test", checkpoints[0].Model);
        Assert.Equal(WorkspacePaths.Canonicalize(root.WorkDirectory), checkpoints[0].WorkDirectoryKey);
        Assert.Equal(4, checkpoints[0].MessagesBefore);
        Assert.Equal(90, checkpoints[1].ReductionPercent);

        var eventKinds = ReadEvents(Path.Combine(directory, "events.jsonl"))
            .Select(record => record.Kind)
            .ToArray();
        Assert.Contains("session_created", eventKinds);
        Assert.Contains("compaction_pending", eventKinds);
        Assert.Contains("compaction_completed", eventKinds);
    }

    [Fact]
    public async Task AbortedCompaction_KeepsCheckpointAndDoesNotModifyLatest()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        active.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, "unchanged latest state"));
        await manager.SaveLatestAsync(active.Session, TestContext.Current.CancellationToken);

        var before = Snapshot(active.Session.SessionId, "old-1", "old-2", "active turn");
        var latestBefore = File.ReadAllText(Path.Combine(active.Info.Directory!, "latest.json"));

        await manager.WriteCompactionCheckpointAsync(
            Checkpoint(CompactionCheckpointPhase.Before, CompactionCheckpointReason.Overflow, before),
            TestContext.Current.CancellationToken);
        await manager.WriteCompactionCheckpointAsync(
            Checkpoint(
                CompactionCheckpointPhase.After,
                CompactionCheckpointReason.Overflow,
                before,
                error: "API error \u001b[31m"),
            TestContext.Current.CancellationToken);

        Assert.Equal(latestBefore, File.ReadAllText(Path.Combine(active.Info.Directory!, "latest.json")));
        Assert.True(File.Exists(Path.Combine(active.Info.Directory!, "context", "000001-pre-compaction.json")));
        var checkpoints = ReadCheckpoints(Path.Combine(active.Info.Directory!, "checkpoints.jsonl"))
            .Where(record => !string.Equals(record.Kind, "initial", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(new[] { "pending", "aborted" }, checkpoints.Select(record => record.Kind));
        Assert.Contains("API error", checkpoints[1].Error!, StringComparison.Ordinal);
        Assert.DoesNotContain(checkpoints[1].Error!, ch => char.IsControl(ch));
        Assert.Contains(
            ReadEvents(Path.Combine(active.Info.Directory!, "events.jsonl")),
            record => record.Kind == "compaction_aborted");
    }

    [Fact]
    public async Task RepeatedMidLoopCompactions_UseMonotonicCheckpointNumbers()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var directory = active.Info.Directory!;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var before = Snapshot(active.Session.SessionId, "old-1", "old-2", "old-3", "tool result", "active turn");
            var after = Snapshot(active.Session.SessionId, "[CONTEXT SUMMARY]", "tool result", "active turn");
            var result = new CompactionResult(2_000, 500, 5, 3);

            await manager.WriteCompactionCheckpointAsync(
                Checkpoint(CompactionCheckpointPhase.Before, CompactionCheckpointReason.MidLoop, before),
                TestContext.Current.CancellationToken);
            await manager.WriteCompactionCheckpointAsync(
                Checkpoint(CompactionCheckpointPhase.After, CompactionCheckpointReason.MidLoop, after, result),
                TestContext.Current.CancellationToken);
        }

        var contextFiles = Directory.GetFiles(Path.Combine(directory, "context"), "*.json")
            .Select(path => Path.GetFileName(path)!)
            .ToArray();
        Assert.Equal(3, contextFiles.Length);
        Assert.Contains("000001-pre-compaction.json", contextFiles!);
        Assert.Contains("000002-pre-compaction.json", contextFiles!);
        Assert.Equal(3, ReadManifest(Path.Combine(directory, "session.json")).NextCheckpoint);
        var checkpoints = ReadCheckpoints(Path.Combine(directory, "checkpoints.jsonl"))
            .Where(record => !string.Equals(record.Kind, "initial", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(new[] { "pending", "compacted", "pending", "compacted" },
            checkpoints.Select(record => record.Kind));
        Assert.Equal(new[] { 1, 1, 2, 2 }, checkpoints.Select(record => record.Number));
        Assert.Equal(2, ReadEvents(Path.Combine(directory, "events.jsonl"))
            .Count(record => record.Kind == "compaction_completed"));
        var latest = await AgentSession.LoadAsync(
            Path.Combine(directory, "latest.json"), TestContext.Current.CancellationToken);
        Assert.Equal(3, latest.MessageHistory.Count);
    }

    [Fact]
    public async Task RecordTurnAsync_WritesBoundedSanitizedMessagePreviews()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        active.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, "input with bell \u0007"));
        active.Session.MessageHistory.Add(new ChatMessage(
            ChatRole.Assistant, new string('x', 700) + "\u001b[31m"));

        await manager.RecordTurnAsync(
            active.Session, "prompt with escape \u001b[2J", TestContext.Current.CancellationToken);

        var events = ReadEvents(Path.Combine(active.Info.Directory!, "events.jsonl"));
        Assert.Contains(events, record => record.Kind == "session_created");
        var turn = Assert.Single(events, record => record.Kind == "turn");
        Assert.NotNull(turn.UserInput);
        Assert.DoesNotContain(turn.UserInput, ch => char.IsControl(ch));
        Assert.Equal(2, turn.Messages!.Count);
        Assert.All(turn.Messages!, message =>
        {
            Assert.NotNull(message.Preview);
            Assert.True(message.Preview!.Length <= SessionEventLog.MaxPreviewChars);
            Assert.DoesNotContain(message.Preview, ch => char.IsControl(ch));
        });
        Assert.Equal(SessionEventLog.MaxPreviewChars, turn.Messages[1].Preview!.Length);
    }

    [Fact]
    public async Task CheckpointIoFailure_ReportsWarningWithoutThrowing()
    {
        using var root = new SessionTestRoot();
        var warnings = new List<string>();
        using var manager = CreateManager(root, warnings.Add);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var checkpointsPath = active.CheckpointsPath!;
        File.Delete(checkpointsPath);
        Directory.CreateDirectory(checkpointsPath); // Atomic replacement now fails.

        await manager.WriteCompactionCheckpointAsync(
            Checkpoint(
                CompactionCheckpointPhase.Before,
                CompactionCheckpointReason.Threshold,
                Snapshot(active.Session.SessionId, "old-1", "old-2", "active turn")),
            TestContext.Current.CancellationToken);

        Assert.Contains(warnings, warning =>
            warning.Contains("compaction checkpoint failed", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(active.Info.Directory!, "context", "000001-pre-compaction.json")));
    }

    [Fact]
    public async Task NoSessionHistory_CheckpointHookWritesNoFiles()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root, noSessionHistory: true);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await manager.WriteCompactionCheckpointAsync(
            Checkpoint(
                CompactionCheckpointPhase.Before,
                CompactionCheckpointReason.Threshold,
                Snapshot(active.Session.SessionId, "old-1", "old-2")),
            TestContext.Current.CancellationToken);

        Assert.False(Directory.Exists(root.HomePath));
    }

    private static SessionManager CreateManager(
        SessionTestRoot root,
        Action<string>? warningSink = null,
        bool noSessionHistory = false) => new(
            root.Home(),
            root.Options(noSessionHistory: noSessionHistory),
            "test-version")
        {
            WarningSink = warningSink,
        };

    private static AgentSession Snapshot(string sessionId, params string[] texts)
    {
        var session = new AgentSession
        {
            SessionId = sessionId,
            InputTokensUsed = 42,
            OutputTokensUsed = 7,
            TotalToolCalls = 3,
            LastKnownContextTokens = 1234,
        };
        for (var i = 0; i < texts.Length; i++)
        {
            session.MessageHistory.Add(new ChatMessage(
                i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, texts[i]));
        }
        return session;
    }

    private static CompactionCheckpoint Checkpoint(
        CompactionCheckpointPhase phase,
        CompactionCheckpointReason reason,
        AgentSession snapshot,
        CompactionResult? result = null,
        string? error = null) => new()
        {
            Phase = phase,
            Reason = reason,
            SessionId = snapshot.SessionId,
            Messages = snapshot.MessageHistory.ToArray(),
            SessionSnapshot = snapshot,
            Result = result,
            Error = error,
        };

    private static SessionManifest ReadManifest(string path) =>
        JsonSerializer.Deserialize<SessionManifest>(File.ReadAllText(path), SessionJson.Options)!;

    private static CheckpointRecord[] ReadCheckpoints(string path) =>
        File.ReadAllLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonSerializer.Deserialize<CheckpointRecord>(line, SessionJson.Options)!)
            .ToArray();

    private static SessionEventRecord[] ReadEvents(string path) =>
        File.ReadAllLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonSerializer.Deserialize<SessionEventRecord>(line, SessionJson.Options)!)
            .ToArray();
}
