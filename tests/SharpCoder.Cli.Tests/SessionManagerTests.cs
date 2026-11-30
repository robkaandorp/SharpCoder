using System.Text.Json;

namespace SharpCoder.Cli.Tests;

public class SessionManagerTests
{
    private static readonly DateTimeOffset FixedLocal = new(2026, 11, 30, 15, 7, 13, TimeSpan.FromHours(2));
    private static readonly DateTimeOffset CreatedUtc = new(2026, 11, 30, 13, 7, 13, TimeSpan.Zero);

    [Fact]
    public async Task LoadOrCreateAsync_NoRegistry_CreatesCompleteFoundationLayout()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root, utcNow: () => CreatedUtc, localNow: () => FixedLocal);

        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.True(active.Info.HistoryEnabled);
        Assert.False(active.Info.Restored);
        Assert.Null(active.Info.Warning);
        Assert.NotNull(active.Info.Name);
        var directory = Assert.IsType<string>(active.Info.Directory);
        Assert.Equal(Path.Combine(root.HomePath, "sessions", active.Info.Name!), directory);

        var latestPath = Path.Combine(directory, "latest.json");
        var manifestPath = Path.Combine(directory, "session.json");
        var initialPath = Path.Combine(directory, "context", "000000-initial.json");
        Assert.True(File.Exists(latestPath));
        Assert.True(File.Exists(manifestPath));
        Assert.True(File.Exists(initialPath));
        Assert.True(File.Exists(Path.Combine(directory, "checkpoints.jsonl")));
        Assert.True(File.Exists(Path.Combine(directory, "events.jsonl")));
        Assert.True(File.Exists(Path.Combine(directory, ".lock")));
        Assert.True(Directory.Exists(Path.Combine(directory, "context")));
        Assert.True(Directory.Exists(Path.Combine(directory, "artifacts")));
        Assert.Empty(Directory.GetFiles(root.HomePath, "*.tmp", SearchOption.AllDirectories));

        var manifest = ReadManifest(manifestPath);
        Assert.Equal(1, manifest.SchemaVersion);
        Assert.Equal(active.Info.Name, manifest.Name);
        Assert.Equal(active.Info.Name, manifest.DisplayName);
        Assert.Equal(active.Session.SessionId, manifest.SessionId);
        Assert.Equal(CreatedUtc, manifest.CreatedAt);
        Assert.Equal(CreatedUtc, manifest.UpdatedAt);
        Assert.Equal(Path.GetFullPath(root.WorkDirectory), manifest.WorkDirectory);
        Assert.Equal(WorkspacePaths.Canonicalize(root.WorkDirectory), manifest.WorkDirectoryKey);
        Assert.Equal("copilot/test", manifest.Model);
        Assert.Equal("test-version", manifest.CliVersion);
        Assert.Equal("latest.json", manifest.Latest);
        Assert.Equal(1, manifest.NextCheckpoint);
        Assert.Null(manifest.Lineage);

        var registry = ReadRegistry(root.HomePath);
        var entry = Assert.Single(registry.Entries);
        Assert.Equal(WorkspacePaths.Canonicalize(root.WorkDirectory), entry.Key);
        Assert.Equal(manifest.Name, entry.Value.SessionName);
        Assert.Equal(CreatedUtc, entry.Value.UpdatedAt);

        var latest = await AgentSession.LoadAsync(latestPath, TestContext.Current.CancellationToken);
        Assert.Equal(active.Session.SessionId, latest.SessionId);
        Assert.Equal(File.ReadAllText(latestPath), File.ReadAllText(initialPath));

        var lockInfo = JsonSerializer.Deserialize<SessionLockInfo>(
            ReadSharedText(Path.Combine(directory, ".lock")),
            SessionJson.Options)!;
        Assert.Equal(Environment.ProcessId, lockInfo.ProcessId);

        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(latestPath));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(directory));
        }
    }

    [Fact]
    public async Task SaveLatestAsync_AfterMutation_UpdatesLatestAndManifest()
    {
        using var root = new SessionTestRoot();
        var updatedUtc = CreatedUtc.AddMinutes(1);
        var times = new Queue<DateTimeOffset>([CreatedUtc, updatedUtc]);
        using var manager = CreateManager(
            root,
            utcNow: () => times.Count > 0 ? times.Dequeue() : updatedUtc,
            localNow: () => FixedLocal);

        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        active.Session.InputTokensUsed = 42;
        active.Session.OutputTokensUsed = 7;

        await manager.SaveLatestAsync(active.Session, TestContext.Current.CancellationToken);

        var latest = await AgentSession.LoadAsync(active.LatestPath!, TestContext.Current.CancellationToken);
        Assert.Equal(42, latest.InputTokensUsed);
        Assert.Equal(7, latest.OutputTokensUsed);
        Assert.Equal(updatedUtc, ReadManifest(active.ManifestPath!).UpdatedAt);
        Assert.Equal(CreatedUtc, ReadManifest(active.ManifestPath!).CreatedAt);
    }

    [Fact]
    public async Task LoadOrCreateAsync_ExistingRegistry_ResumesSavedStateAndReleasesLock()
    {
        using var root = new SessionTestRoot();
        string firstId;
        string firstDirectory;
        using (var first = CreateManager(root))
        {
            var created = await first.LoadOrCreateAsync(TestContext.Current.CancellationToken);
            created.Session.InputTokensUsed = 73;
            await first.SaveLatestAsync(created.Session, TestContext.Current.CancellationToken);
            firstId = created.Session.SessionId;
            firstDirectory = created.Info.Directory!;
        }
        Assert.False(File.Exists(Path.Combine(firstDirectory, ".lock")));

        using var second = CreateManager(root);
        var resumed = await second.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.True(resumed.Info.Restored);
        Assert.Equal(firstId, resumed.Session.SessionId);
        Assert.Equal(73, resumed.Session.InputTokensUsed);
        Assert.Equal(firstDirectory, resumed.Info.Directory);
        Assert.Equal(firstId, resumed.Manifest!.SessionId);
    }

    [Fact]
    public async Task LoadOrCreateAsync_DifferentWorkdirs_CreateSeparateSessionsWithCollisionSuffix()
    {
        using var root = new SessionTestRoot();
        using var first = CreateManager(root, localNow: () => FixedLocal);
        using var second = CreateManager(root, workDirectory: root.OtherWorkDirectory, localNow: () => FixedLocal);

        var one = await first.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var two = await second.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.Equal("20261130-150713", one.Info.Name);
        Assert.Equal("20261130-150713-2", two.Info.Name);
        Assert.NotEqual(one.Info.Directory, two.Info.Directory);
        var registry = ReadRegistry(root.HomePath);
        Assert.Equal(2, registry.Entries.Count);
        Assert.Equal(one.Info.Name, registry.Entries[WorkspacePaths.Canonicalize(root.WorkDirectory)].SessionName);
        Assert.Equal(two.Info.Name, registry.Entries[WorkspacePaths.Canonicalize(root.OtherWorkDirectory)].SessionName);
    }

    [Fact]
    public async Task LoadOrCreateAsync_EquivalentWorkdirPath_ResumesSameSession()
    {
        using var root = new SessionTestRoot();
        string firstDirectory;
        using (var first = CreateManager(root))
        {
            firstDirectory = (await first.LoadOrCreateAsync(TestContext.Current.CancellationToken)).Info.Directory!;
        }

        var equivalent = root.WorkDirectory + Path.DirectorySeparatorChar;
        if (OperatingSystem.IsWindows())
            equivalent = equivalent.ToUpperInvariant();
        using var second = CreateManager(root, workDirectory: equivalent);
        var resumed = await second.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.True(resumed.Info.Restored);
        Assert.Equal(firstDirectory, resumed.Info.Directory);
    }

    [Fact]
    public async Task LoadOrCreateAsync_NoSessionHistory_CreatesNoFiles()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root, noSessionHistory: true);

        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        active.Session.InputTokensUsed = 1;
        await manager.SaveLatestAsync(active.Session, TestContext.Current.CancellationToken);

        Assert.False(manager.HistoryEnabled);
        Assert.False(active.Info.HistoryEnabled);
        Assert.Null(active.Info.Directory);
        Assert.False(Directory.Exists(root.HomePath));
        Assert.False(File.Exists(Path.Combine(root.HomePath, "workspaces.json")));
    }

    [Fact]
    public async Task LoadOrCreateAsync_CorruptRegistry_PreservesBackupAndStartsNewSession()
    {
        using var root = new SessionTestRoot();
        Directory.CreateDirectory(root.HomePath);
        var registryPath = Path.Combine(root.HomePath, "workspaces.json");
        const string corrupt = "{ this is not json";
        File.WriteAllText(registryPath, corrupt);
        using var manager = CreateManager(root);

        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.False(active.Info.Restored);
        Assert.NotNull(active.Info.Warning);
        Assert.Contains("workspace registry was unreadable", active.Info.Warning, StringComparison.Ordinal);
        var backup = Assert.Single(Directory.GetFiles(root.HomePath, "workspaces.json.corrupt-*.json"));
        Assert.Equal(corrupt, File.ReadAllText(backup));
        Assert.NotEqual(corrupt, File.ReadAllText(registryPath));
        Assert.Single(ReadRegistry(root.HomePath).Entries);
    }

    [Fact]
    public async Task LoadOrCreateAsync_CorruptLatest_PreservesOldFilesAndStartsNewSession()
    {
        using var root = new SessionTestRoot();
        string oldDirectory;
        string oldName;
        using (var first = CreateManager(root))
        {
            var created = await first.LoadOrCreateAsync(TestContext.Current.CancellationToken);
            oldDirectory = created.Info.Directory!;
            oldName = created.Info.Name!;
        }
        var oldLatest = Path.Combine(oldDirectory, "latest.json");
        const string corrupt = "not a session";
        File.WriteAllText(oldLatest, corrupt);
        using var second = CreateManager(root);

        var active = await second.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.False(active.Info.Restored);
        Assert.NotEqual(oldDirectory, active.Info.Directory);
        Assert.NotNull(active.Info.Warning);
        Assert.Contains("latest.json", active.Info.Warning, StringComparison.Ordinal);
        Assert.Equal(corrupt, File.ReadAllText(oldLatest));
        Assert.True(File.Exists(Path.Combine(oldDirectory, "session.json")));
        Assert.True(File.Exists(Path.Combine(oldDirectory, "context", "000000-initial.json")));
        Assert.Equal(active.Info.Name, ReadRegistry(root.HomePath)
            .Entries[WorkspacePaths.Canonicalize(root.WorkDirectory)].SessionName);
        Assert.True(Directory.Exists(Path.Combine(root.HomePath, "sessions", oldName)));
    }

    [Fact]
    public async Task LoadOrCreateAsync_LiveSessionLock_FailsActionablyUntilReleased()
    {
        using var root = new SessionTestRoot();
        using var first = CreateManager(root);
        await first.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        using var second = CreateManager(root);

        var ex = await Assert.ThrowsAsync<SessionLockConflictException>(
            () => second.LoadOrCreateAsync(TestContext.Current.CancellationToken));
        Assert.Contains("live SharpCoder CLI", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--no-session-history", ex.Message, StringComparison.Ordinal);

        first.Dispose();
        var resumed = await second.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        Assert.True(resumed.Info.Restored);
    }

    [Fact]
    public async Task LoadOrCreateAsync_StaleLock_IsRemovedAndSessionResumes()
    {
        using var root = new SessionTestRoot();
        string directory;
        using (var first = CreateManager(root))
        {
            directory = (await first.LoadOrCreateAsync(TestContext.Current.CancellationToken)).Info.Directory!;
        }

        var stale = new SessionLockInfo
        {
            ProcessId = 999_999,
            ProcessStartToken = "stale-token",
            ProcessStartedAt = DateTimeOffset.UtcNow.AddDays(-2),
            AcquiredAt = DateTimeOffset.UtcNow.AddDays(-2),
            MachineName = Environment.MachineName,
        };
        File.WriteAllText(
            Path.Combine(directory, ".lock"),
            JsonSerializer.Serialize(stale, SessionJson.Options));
        using var second = CreateManager(root);

        var resumed = await second.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.True(resumed.Info.Restored);
        Assert.Equal(directory, resumed.Info.Directory);
        Assert.True(File.Exists(Path.Combine(directory, ".lock")));
    }

    [Fact]
    public async Task LoadOrCreateAsync_RegistryNameWithTraversal_DoesNotEscapeSessionsRoot()
    {
        using var root = new SessionTestRoot();
        Directory.CreateDirectory(root.HomePath);
        var registry = new WorkspaceRegistry
        {
            Entries = new Dictionary<string, WorkspaceRegistryEntry>(WorkspacePaths.Comparer)
            {
                [WorkspacePaths.Canonicalize(root.WorkDirectory)] = new() { SessionName = "../escape" },
            },
        };
        File.WriteAllText(
            Path.Combine(root.HomePath, "workspaces.json"),
            JsonSerializer.Serialize(registry, SessionJson.Options));
        using var manager = CreateManager(root);

        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(active.Info.Warning);
        Assert.Contains("unsafe session name", active.Info.Warning, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(root.HomePath, "escape")));
        Assert.StartsWith(
            Path.GetFullPath(Path.Combine(root.HomePath, "sessions")) + Path.DirectorySeparatorChar,
            active.Info.Directory!,
            StringComparison.Ordinal);
    }

    private static SessionManager CreateManager(
        SessionTestRoot root,
        string? workDirectory = null,
        bool noSessionHistory = false,
        Func<DateTimeOffset>? utcNow = null,
        Func<DateTimeOffset>? localNow = null) =>
        new(
            root.Home(),
            root.Options(workDirectory, noSessionHistory),
            "test-version",
            utcNow,
            localNow);

    private static WorkspaceRegistry ReadRegistry(string homePath) =>
        JsonSerializer.Deserialize<WorkspaceRegistry>(
            File.ReadAllText(Path.Combine(homePath, "workspaces.json")),
            SessionJson.Options)!;

    private static SessionManifest ReadManifest(string path) =>
        JsonSerializer.Deserialize<SessionManifest>(
            File.ReadAllText(path),
            SessionJson.Options)!;

    private static string ReadSharedText(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
