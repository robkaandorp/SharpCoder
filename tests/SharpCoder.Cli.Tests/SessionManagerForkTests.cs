using System.Text.Json;
using Microsoft.Extensions.AI;

namespace SharpCoder.Cli.Tests;

/// <summary>File-level regressions for phase-4 managed-session forks.</summary>
public class SessionManagerForkTests
{
    [Fact]
    public async Task ForkAsync_ActiveSession_DuplicatesRegularFilesAndAssignsNewIdentity()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        var source = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var sourceDirectory = source.Info.Directory!;
        var sourceId = source.Session.SessionId;
        var sourceName = source.Manifest!.Name;
        await SeedSourceAsync(source, TestContext.Current.CancellationToken);

        var before = CaptureRegularFiles(sourceDirectory);
        var sourceLatest = File.ReadAllBytes(Path.Combine(sourceDirectory, "latest.json"));
        var sourceCheckpoints = File.ReadAllText(Path.Combine(sourceDirectory, "checkpoints.jsonl"));
        var sourceEvents = File.ReadAllText(Path.Combine(sourceDirectory, "events.jsonl"));
        var metadataTimestamp = File.GetLastWriteTimeUtc(Path.Combine(sourceDirectory, "metadata.txt"));

        var fork = await manager.ForkAsync("branch", ct: TestContext.Current.CancellationToken);
        var forkDirectory = fork.Info.Directory!;

        Assert.Equal("branch", fork.Info.Name);
        Assert.Equal("branch", fork.Manifest!.Name);
        Assert.NotEqual(sourceId, fork.Session.SessionId);
        Assert.Equal(source.Session.MessageHistory.Count, fork.Session.MessageHistory.Count);
        Assert.Equal("first message", fork.Session.MessageHistory[0].Text);
        Assert.Equal(0, fork.Session.InputTokensUsed);
        Assert.Equal(0, fork.Session.OutputTokensUsed);
        Assert.Equal(0, fork.Session.TotalToolCalls);
        Assert.Empty(fork.Session.Usage.Entries);
        Assert.Equal(0, fork.Session.Usage.Total.Calls);
        Assert.Equal(1234, fork.Session.LastKnownContextTokens);

        var loadedFork = await AgentSession.LoadAsync(
            Path.Combine(forkDirectory, "latest.json"), TestContext.Current.CancellationToken);
        Assert.Equal(fork.Session.SessionId, loadedFork.SessionId);
        Assert.Equal(3, loadedFork.MessageHistory.Count);
        Assert.Equal(0, loadedFork.InputTokensUsed);
        Assert.Equal(1234, loadedFork.LastKnownContextTokens);

        var forkSourcePath = Path.Combine(forkDirectory, "context", "000002-fork-source.json");
        Assert.True(File.Exists(forkSourcePath));
        Assert.Equal(sourceLatest, File.ReadAllBytes(forkSourcePath));
        Assert.Equal("first message", (await AgentSession.LoadAsync(
            forkSourcePath, TestContext.Current.CancellationToken)).MessageHistory[0].Text);

        var manifest = ReadManifest(Path.Combine(forkDirectory, "session.json"));
        Assert.Equal(1, manifest.SchemaVersion);
        Assert.Equal("branch", manifest.Name);
        Assert.Equal("branch", manifest.DisplayName);
        Assert.Equal(fork.Session.SessionId, manifest.SessionId);
        Assert.Equal(3, manifest.NextCheckpoint);
        Assert.Equal(root.WorkDirectory, manifest.WorkDirectory);
        Assert.NotNull(manifest.Lineage);
        Assert.Equal(sourceName, manifest.Lineage!.ForkedFromName);
        Assert.Equal(sourceId, manifest.Lineage.ForkedFromSessionId);
        Assert.NotNull(manifest.Lineage.ForkedAt);

        var checkpoints = ReadCheckpoints(Path.Combine(forkDirectory, "checkpoints.jsonl"));
        var forkCheckpoint = Assert.Single(checkpoints, record => record.Kind == "fork-source");
        Assert.Equal(2, forkCheckpoint.Number);
        Assert.Equal("context/000002-fork-source.json", forkCheckpoint.File);
        Assert.Equal(sourceName, forkCheckpoint.FromName);
        Assert.Equal(sourceId, forkCheckpoint.FromSessionId);
        Assert.Equal(fork.Session.SessionId, forkCheckpoint.SessionId);
        Assert.StartsWith(sourceCheckpoints,
            File.ReadAllText(Path.Combine(forkDirectory, "checkpoints.jsonl")), StringComparison.Ordinal);

        var events = ReadEvents(Path.Combine(forkDirectory, "events.jsonl"));
        var forkEvent = Assert.Single(events, record => record.Kind == "session_forked");
        Assert.Equal(fork.Session.SessionId, forkEvent.SessionId);
        Assert.Equal("branch", forkEvent.Name);
        Assert.Equal(2, forkEvent.Checkpoint);
        Assert.Equal("context/000002-fork-source.json", forkEvent.File);
        Assert.Contains(sourceName, forkEvent.Detail!, StringComparison.Ordinal);
        Assert.StartsWith(sourceEvents,
            File.ReadAllText(Path.Combine(forkDirectory, "events.jsonl")), StringComparison.Ordinal);

        var intentionallyRewritten = new HashSet<string>(StringComparer.Ordinal)
        {
            "latest.json", "session.json", "checkpoints.jsonl", "events.jsonl",
        };
        foreach (var (relative, bytes) in before)
        {
            if (intentionallyRewritten.Contains(relative))
                continue;
            var target = CombineRelative(forkDirectory, relative);
            Assert.True(File.Exists(target), $"fork is missing copied file '{relative}'");
            Assert.Equal(bytes, File.ReadAllBytes(target));
        }
        Assert.Empty(Directory.GetFiles(forkDirectory, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal(metadataTimestamp,
            File.GetLastWriteTimeUtc(Path.Combine(forkDirectory, "metadata.txt")));
        Assert.True(File.Exists(Path.Combine(forkDirectory, ".lock")));
        Assert.False(File.Exists(Path.Combine(sourceDirectory, ".lock")));
        Assert.True(File.Exists(Path.Combine(sourceDirectory, "stale.tmp")));

        var after = CaptureRegularFiles(sourceDirectory);
        Assert.Equal(before.Keys.OrderBy(key => key, StringComparer.Ordinal),
            after.Keys.OrderBy(key => key, StringComparer.Ordinal));
        foreach (var (relative, bytes) in before)
            Assert.Equal(bytes, after[relative]);
        Assert.Equal(sourceLatest, File.ReadAllBytes(Path.Combine(sourceDirectory, "latest.json")));

        // The fork has a deep-copied history: mutating it cannot rewrite the source state.
        fork.Session.MessageHistory[0] = new ChatMessage(ChatRole.User, "mutated fork");
        Assert.Equal("first message", source.Session.MessageHistory[0].Text);
        Assert.Equal("first message", (await AgentSession.LoadAsync(
            Path.Combine(sourceDirectory, "latest.json"),
            TestContext.Current.CancellationToken)).MessageHistory[0].Text);
    }

    [Fact]
    public async Task LoadOrCreateAsync_ForkWithOpen_UsesNamedSourceAndPointsWorkdirAtFork()
    {
        using var root = new SessionTestRoot();
        string sourceDirectory;
        string sourceId;
        byte[] sourceLatest;
        using (var first = CreateManager(root, newSessionRequested: true, newSessionName: "source"))
        {
            var source = await first.LoadOrCreateAsync(TestContext.Current.CancellationToken);
            sourceDirectory = source.Info.Directory!;
            sourceId = source.Session.SessionId;
            source.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, "source task"));
            await first.SaveLatestAsync(source.Session, TestContext.Current.CancellationToken);
            sourceLatest = File.ReadAllBytes(Path.Combine(sourceDirectory, "latest.json"));
        }

        using var second = CreateManager(
            root,
            forkSessionRequested: true,
            forkSessionName: "branch",
            openSessionName: "source");
        var fork = await second.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.Equal("branch", fork.Info.Name);
        Assert.NotEqual(sourceId, fork.Session.SessionId);
        Assert.Equal("source task", fork.Session.MessageHistory[0].Text);
        Assert.Equal("source", fork.Manifest!.Lineage!.ForkedFromName);
        Assert.Equal(sourceId, fork.Manifest.Lineage.ForkedFromSessionId);
        Assert.Equal(fork.Session.SessionId, ReadManifest(
            Path.Combine(fork.Info.Directory!, "session.json")).SessionId);
        Assert.Equal("branch", ReadRegistry(root.HomePath)
            .Entries[WorkspacePaths.Canonicalize(root.WorkDirectory)].SessionName);
        Assert.True(File.Exists(Path.Combine(fork.Info.Directory!, "context", "000001-fork-source.json")));
        Assert.Equal(sourceLatest, File.ReadAllBytes(
            Path.Combine(fork.Info.Directory!, "context", "000001-fork-source.json")));
        Assert.Equal(sourceLatest, File.ReadAllBytes(Path.Combine(sourceDirectory, "latest.json")));
        Assert.False(File.Exists(Path.Combine(sourceDirectory, ".lock")));
        Assert.True(File.Exists(Path.Combine(fork.Info.Directory!, ".lock")));
    }

    [Fact]
    public async Task LoadOrCreateAsync_BareFork_UsesWorkdirRegistrySource()
    {
        using var root = new SessionTestRoot();
        string sourceDirectory;
        string sourceId;
        using (var first = CreateManager(root))
        {
            var source = await first.LoadOrCreateAsync(TestContext.Current.CancellationToken);
            sourceDirectory = source.Info.Directory!;
            sourceId = source.Session.SessionId;
            source.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, "workdir source"));
            await first.SaveLatestAsync(source.Session, TestContext.Current.CancellationToken);
        }

        using var second = CreateManager(root, forkSessionRequested: true, forkSessionName: "branch");
        var fork = await second.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.Equal("branch", fork.Info.Name);
        Assert.NotEqual(sourceId, fork.Session.SessionId);
        Assert.Equal("workdir source", fork.Session.MessageHistory[0].Text);
        Assert.Equal("branch", ReadRegistry(root.HomePath)
            .Entries[WorkspacePaths.Canonicalize(root.WorkDirectory)].SessionName);
        Assert.True(File.Exists(Path.Combine(fork.Info.Directory!, "context", "000001-fork-source.json")));
        Assert.False(File.Exists(Path.Combine(sourceDirectory, ".lock")));
        Assert.True(File.Exists(Path.Combine(fork.Info.Directory!, ".lock")));
    }

    [Fact]
    public async Task LoadOrCreateAsync_ForkWithoutSource_FailsActionablyAndCreatesNoSessionFolder()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root, forkSessionRequested: true);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.LoadOrCreateAsync(TestContext.Current.CancellationToken));

        Assert.Contains("no managed session to fork", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--new", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetDirectories(Path.Combine(root.HomePath, "sessions")));
    }

    private static SessionManager CreateManager(
        SessionTestRoot root,
        bool newSessionRequested = false,
        string? newSessionName = null,
        bool forkSessionRequested = false,
        string? forkSessionName = null,
        string? openSessionName = null) => new(
            root.Home(),
            root.Options(
                newSessionRequested: newSessionRequested,
                newSessionName: newSessionName,
                openSessionName: openSessionName,
                forkSessionRequested: forkSessionRequested,
                forkSessionName: forkSessionName),
            "test-version");

    private static async Task SeedSourceAsync(ManagedSession source, CancellationToken ct)
    {
        var directory = source.Info.Directory!;
        source.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, "first message"));
        source.Session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "assistant reply"));
        source.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, "latest task"));
        source.Session.InputTokensUsed = 99;
        source.Session.OutputTokensUsed = 7;
        source.Session.TotalToolCalls = 3;
        source.Session.LastKnownContextTokens = 1234;
        await source.Session.SaveAsync(Path.Combine(directory, "latest.json"), ct);

        source.Manifest!.NextCheckpoint = 2;
        await AtomicFile.WriteJsonAsync(
            Path.Combine(directory, "session.json"),
            source.Manifest,
            SessionJson.Options,
            ct);

        await File.WriteAllTextAsync(Path.Combine(directory, "metadata.txt"), "extra metadata", ct);
        await File.WriteAllTextAsync(
            Path.Combine(directory, "context", "manual.json"), "{\"owner\":\"test\"}", ct);
        await File.WriteAllTextAsync(
            Path.Combine(directory, "artifacts", "plan.md"), "# plan", ct);
        await File.WriteAllTextAsync(Path.Combine(directory, "stale.tmp"), "transient", ct);
        File.SetLastWriteTimeUtc(
            Path.Combine(directory, "metadata.txt"),
            new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        await SessionEventLog.AppendAsync(
            Path.Combine(directory, "checkpoints.jsonl"),
            new CheckpointRecord { Kind = "test-index", Number = 1 },
            ct);
        await SessionEventLog.AppendAsync(
            Path.Combine(directory, "events.jsonl"),
            new SessionEventRecord { Kind = "test-event", SessionId = source.Session.SessionId },
            ct);
    }

    private static Dictionary<string, byte[]> CaptureRegularFiles(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !IsTransient(path))
            .ToDictionary(path => Normalize(Path.GetRelativePath(root, path)), File.ReadAllBytes);

    private static bool IsTransient(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals(".lock", StringComparison.Ordinal) ||
               name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string relative) => relative.Replace('\\', '/');

    private static string CombineRelative(string root, string relative) =>
        Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static SessionManifest ReadManifest(string path) =>
        JsonSerializer.Deserialize<SessionManifest>(File.ReadAllText(path), SessionJson.Options)!;

    private static WorkspaceRegistry ReadRegistry(string homePath) =>
        JsonSerializer.Deserialize<WorkspaceRegistry>(
            File.ReadAllText(Path.Combine(homePath, "workspaces.json")), SessionJson.Options)!;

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
