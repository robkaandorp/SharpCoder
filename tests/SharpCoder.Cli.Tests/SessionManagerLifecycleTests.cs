using System.Text.Json;

namespace SharpCoder.Cli.Tests;

public class SessionManagerLifecycleTests
{
    private static readonly DateTimeOffset FixedLocal = new(2026, 11, 30, 15, 7, 13, TimeSpan.FromHours(2));

    [Fact]
    public async Task LoadOrCreateAsync_NewFlag_StartsFreshSessionAndPreservesPreviousFolder()
    {
        using var root = new SessionTestRoot();
        string oldDirectory;
        string oldId;
        using (var first = CreateManager(root, localNow: () => FixedLocal))
        {
            var created = await first.LoadOrCreateAsync(TestContext.Current.CancellationToken);
            created.Session.InputTokensUsed = 73;
            await first.SaveLatestAsync(created.Session, TestContext.Current.CancellationToken);
            oldDirectory = created.Info.Directory!;
            oldId = created.Session.SessionId;
        }

        using var second = CreateManager(
            root,
            newSessionRequested: true,
            localNow: () => FixedLocal.AddMinutes(1));
        var fresh = await second.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.False(fresh.Info.Restored);
        Assert.NotEqual(oldDirectory, fresh.Info.Directory);
        Assert.NotEqual(oldId, fresh.Session.SessionId);
        Assert.Equal("20261130-150813", fresh.Info.Name);
        Assert.Equal(fresh.Info.Name, ReadRegistry(root.HomePath)
            .Entries[WorkspacePaths.Canonicalize(root.WorkDirectory)].SessionName);
        Assert.True(Directory.Exists(oldDirectory));
        Assert.True(File.Exists(Path.Combine(oldDirectory, "latest.json")));
        Assert.False(File.Exists(Path.Combine(oldDirectory, ".lock")));
        Assert.True(File.Exists(Path.Combine(fresh.Info.Directory!, ".lock")));
        Assert.Equal(73, (await AgentSession.LoadAsync(
            Path.Combine(oldDirectory, "latest.json"), TestContext.Current.CancellationToken)).InputTokensUsed);
    }

    [Fact]
    public async Task LoadOrCreateAsync_NewWithExplicitName_UsesSafeFolderName()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(
            root,
            newSessionRequested: true,
            newSessionName: "review-1");

        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.Equal("review-1", active.Info.Name);
        Assert.Equal(Path.Combine(root.HomePath, "sessions", "review-1"), active.Info.Directory);
        var manifest = ReadManifest(Path.Combine(active.Info.Directory!, "session.json"));
        Assert.Equal("review-1", manifest.Name);
        Assert.Equal("review-1", manifest.DisplayName);
        Assert.Equal(active.Session.SessionId, manifest.SessionId);
        Assert.True(File.Exists(Path.Combine(active.Info.Directory!, "context", "000000-initial.json")));
        Assert.Equal("review-1", ReadRegistry(root.HomePath)
            .Entries[WorkspacePaths.Canonicalize(root.WorkDirectory)].SessionName);
    }

    [Fact]
    public async Task NewAsync_ExplicitNameCollision_FailsActionably()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        await manager.NewAsync("review-1", TestContext.Current.CancellationToken);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => manager.NewAsync("review-1", TestContext.Current.CancellationToken));

        Assert.Contains("already exists", ex.Message, StringComparison.Ordinal);
        Assert.Contains("/session list", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadOrCreateAsync_NewFlag_IgnoresOpenName()
    {
        using var root = new SessionTestRoot();
        using var first = CreateManager(root);
        var existing = await first.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var existingName = existing.Info.Name!;
        first.Dispose();

        using var second = CreateManager(
            root,
            newSessionRequested: true,
            newSessionName: "fresh",
            openSessionName: existingName);
        var created = await second.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.Equal("fresh", created.Info.Name);
        Assert.False(created.Info.Restored);
        Assert.True(Directory.Exists(Path.Combine(root.HomePath, "sessions", existingName)));
        Assert.Equal("fresh", ReadRegistry(root.HomePath)
            .Entries[WorkspacePaths.Canonicalize(root.WorkDirectory)].SessionName);
    }

    [Fact]
    public async Task LoadOrCreateAsync_OpenFlag_LoadsNamedSessionAndUpdatesRegistry()
    {
        using var root = new SessionTestRoot();
        string firstName;
        string firstId;
        using (var first = CreateManager(root, localNow: () => FixedLocal))
        {
            var created = await first.LoadOrCreateAsync(TestContext.Current.CancellationToken);
            firstName = created.Info.Name!;
            firstId = created.Session.SessionId;
            await first.NewAsync("branch", TestContext.Current.CancellationToken);
        }
        Assert.Equal("branch", ReadRegistry(root.HomePath)
            .Entries[WorkspacePaths.Canonicalize(root.WorkDirectory)].SessionName);

        using var second = CreateManager(root, openSessionName: firstName);
        var opened = await second.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        Assert.True(opened.Info.Restored);
        Assert.Equal(firstName, opened.Info.Name);
        Assert.Equal(firstId, opened.Session.SessionId);
        Assert.Equal(firstName, ReadRegistry(root.HomePath)
            .Entries[WorkspacePaths.Canonicalize(root.WorkDirectory)].SessionName);
        Assert.True(Directory.Exists(Path.Combine(root.HomePath, "sessions", "branch")));
        Assert.True(File.Exists(Path.Combine(opened.Info.Directory!, ".lock")));
    }

    [Fact]
    public async Task OpenAsync_MissingSession_ThrowsActionableError()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => manager.OpenAsync("missing", TestContext.Current.CancellationToken));

        Assert.Contains("was not found", ex.Message, StringComparison.Ordinal);
        Assert.Contains("/session list", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAsync_AlreadyActiveSession_IsANoOpAndKeepsOwnerLock()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var directory = active.Info.Directory!;

        var reopened = await manager.OpenAsync(active.Info.Name!, TestContext.Current.CancellationToken);

        Assert.Same(active, reopened);
        Assert.Same(active, manager.Active);
        Assert.True(File.Exists(Path.Combine(directory, ".lock")));
        Assert.Equal(active.Info.Name, ReadRegistry(root.HomePath)
            .Entries[WorkspacePaths.Canonicalize(root.WorkDirectory)].SessionName);
    }

    [Fact]
    public async Task OpenAsync_UnsafeName_ThrowsActionableError()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => manager.OpenAsync("../escape", TestContext.Current.CancellationToken));

        Assert.Contains("Invalid session name", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NewAsync_ReplacesActiveSessionAndReleasesItsLock()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        var first = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var firstDirectory = first.Info.Directory!;

        var second = await manager.NewAsync("branch", TestContext.Current.CancellationToken);

        Assert.Same(second, manager.Active);
        Assert.False(File.Exists(Path.Combine(firstDirectory, ".lock")));
        Assert.True(File.Exists(Path.Combine(second.Info.Directory!, ".lock")));
        second.Session.OutputTokensUsed = 11;
        await manager.SaveLatestAsync(second.Session, TestContext.Current.CancellationToken);
        Assert.Equal(11, (await AgentSession.LoadAsync(
            Path.Combine(second.Info.Directory!, "latest.json"),
            TestContext.Current.CancellationToken)).OutputTokensUsed);
    }

    [Fact]
    public async Task RenameAsync_MovesFolderUpdatesManifestAndRegistryAndKeepsSessionId()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var oldDirectory = active.Info.Directory!;
        var sessionId = active.Session.SessionId;
        active.Session.InputTokensUsed = 42;
        await manager.SaveLatestAsync(active.Session, TestContext.Current.CancellationToken);

        var info = await manager.RenameAsync("review-1", TestContext.Current.CancellationToken);
        var newDirectory = Path.Combine(root.HomePath, "sessions", "review-1");

        Assert.Equal(newDirectory, info.Directory);
        Assert.Equal("review-1", info.Name);
        Assert.False(Directory.Exists(oldDirectory));
        Assert.True(Directory.Exists(newDirectory));
        Assert.True(File.Exists(Path.Combine(newDirectory, "latest.json")));
        Assert.True(File.Exists(Path.Combine(newDirectory, ".lock")));
        Assert.False(File.Exists(Path.Combine(oldDirectory, ".lock")));

        var manifest = ReadManifest(Path.Combine(newDirectory, "session.json"));
        Assert.Equal("review-1", manifest.Name);
        Assert.Equal("review-1", manifest.DisplayName);
        Assert.Equal(sessionId, manifest.SessionId);
        Assert.Equal("review-1", ReadRegistry(root.HomePath)
            .Entries[WorkspacePaths.Canonicalize(root.WorkDirectory)].SessionName);
        Assert.Equal(42, (await AgentSession.LoadAsync(
            Path.Combine(newDirectory, "latest.json"), TestContext.Current.CancellationToken)).InputTokensUsed);

        // The renamed session remains writable and resumable through the registry.
        manager.Active!.Session.OutputTokensUsed = 7;
        await manager.SaveLatestAsync(manager.Active.Session, TestContext.Current.CancellationToken);
        manager.Dispose();

        using var resumed = CreateManager(root);
        var loaded = await resumed.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        Assert.True(loaded.Info.Restored);
        Assert.Equal(newDirectory, loaded.Info.Directory);
        Assert.Equal(sessionId, loaded.Session.SessionId);
        Assert.Equal(7, loaded.Session.OutputTokensUsed);
    }

    [Fact]
    public async Task RenameAsync_UpdatesEveryRegistryEntryPointingAtOldName()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var oldName = active.Info.Name!;
        var otherKey = WorkspacePaths.Canonicalize(root.OtherWorkDirectory);
        var registry = ReadRegistry(root.HomePath);
        registry.Entries[otherKey] = new WorkspaceRegistryEntry
        {
            SessionName = oldName,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        await WriteRegistry(root.HomePath, registry);

        await manager.RenameAsync("renamed", TestContext.Current.CancellationToken);

        var updated = ReadRegistry(root.HomePath);
        Assert.Equal("renamed", updated.Entries[otherKey].SessionName);
        Assert.Equal("renamed", updated.Entries[WorkspacePaths.Canonicalize(root.WorkDirectory)].SessionName);
    }

    [Fact]
    public async Task RenameAsync_NameCollision_KeepsActiveSessionUnchanged()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var originalDirectory = active.Info.Directory!;
        var taken = await manager.NewAsync("taken", TestContext.Current.CancellationToken);
        var takenDirectory = taken.Info.Directory!;
        var branch = await manager.NewAsync("branch", TestContext.Current.CancellationToken);
        var branchDirectory = branch.Info.Directory!;

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => manager.RenameAsync("taken", TestContext.Current.CancellationToken));

        Assert.Contains("already exists", ex.Message, StringComparison.Ordinal);
        Assert.Equal("branch", manager.Active!.Info.Name);
        Assert.Equal(branchDirectory, manager.Active.Info.Directory);
        Assert.True(File.Exists(Path.Combine(branchDirectory, ".lock")));
        Assert.True(Directory.Exists(takenDirectory));
        Assert.True(Directory.Exists(originalDirectory));
        Assert.False(File.Exists(Path.Combine(originalDirectory, ".lock")));
    }

    [Fact]
    public async Task RenameAsync_UnsafeName_ReportsErrorAndKeepsFolder()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        var active = await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var directory = active.Info.Directory!;

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => manager.RenameAsync("bad name", TestContext.Current.CancellationToken));

        Assert.Contains("Invalid session name", ex.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(directory));
        Assert.True(File.Exists(Path.Combine(directory, ".lock")));
        Assert.Equal(active.Info.Name, ReadManifest(Path.Combine(directory, "session.json")).Name);
    }

    [Fact]
    public async Task ListAsync_CurrentWorkdir_ReturnsSessionsAndMarksActiveOne()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var active = await manager.NewAsync("review-1", TestContext.Current.CancellationToken);

        var result = await manager.ListAsync(false, TestContext.Current.CancellationToken);

        Assert.Null(result.Warning);
        Assert.Equal(2, result.Sessions.Count);
        Assert.Single(result.Sessions, entry => entry.Active);
        Assert.Equal("review-1", Assert.Single(result.Sessions, entry => entry.Active).Name);
        Assert.Equal(active.Info.Directory, Assert.Single(result.Sessions, entry => entry.Active).Directory);
        Assert.All(result.Sessions, entry => Assert.True(entry.CurrentWorkdir));
    }

    [Fact]
    public async Task ListAsync_AllWorkdirs_IncludesSessionsFromOtherWorkdirs()
    {
        using var root = new SessionTestRoot();
        using var current = CreateManager(root);
        await current.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        using (var other = CreateManager(root, workDirectory: root.OtherWorkDirectory))
        {
            await other.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        }

        var scoped = await current.ListAsync(false, TestContext.Current.CancellationToken);
        var all = await current.ListAsync(true, TestContext.Current.CancellationToken);

        Assert.All(scoped.Sessions, entry => Assert.True(entry.CurrentWorkdir));
        Assert.Equal(2, all.Sessions.Count);
        Assert.Contains(all.Sessions, entry => !entry.CurrentWorkdir);
    }

    [Fact]
    public async Task ListAsync_CorruptFolder_SkipsItWithBoundedWarning()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root);
        await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var broken = Path.Combine(root.HomePath, "sessions", "broken");
        Directory.CreateDirectory(broken);
        await File.WriteAllTextAsync(Path.Combine(broken, "session.json"), "not json",
            TestContext.Current.CancellationToken);

        var result = await manager.ListAsync(false, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(result.Sessions, entry => entry.Name == "broken");
        Assert.NotNull(result.Warning);
        Assert.Contains("unreadable metadata", result.Warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LifecycleCommands_NoSessionHistory_ThrowActionableErrorAndWriteNoFiles()
    {
        using var root = new SessionTestRoot();
        using var manager = CreateManager(root, noSessionHistory: true);
        await manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        var newEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.NewAsync(null, TestContext.Current.CancellationToken));
        var openEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.OpenAsync("x", TestContext.Current.CancellationToken));
        var renameEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.RenameAsync("x", TestContext.Current.CancellationToken));
        var listEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.ListAsync(false, TestContext.Current.CancellationToken));

        Assert.All([newEx, openEx, renameEx, listEx], ex =>
            Assert.Contains("--no-session-history", ex.Message, StringComparison.Ordinal));
        Assert.False(Directory.Exists(root.HomePath));
    }

    private static SessionManager CreateManager(
        SessionTestRoot root,
        string? workDirectory = null,
        bool noSessionHistory = false,
        bool newSessionRequested = false,
        string? newSessionName = null,
        string? openSessionName = null,
        Func<DateTimeOffset>? localNow = null) =>
        new(
            root.Home(),
            root.Options(workDirectory, noSessionHistory, newSessionRequested, newSessionName, openSessionName),
            "test-version",
            localNow: localNow);

    private static WorkspaceRegistry ReadRegistry(string homePath) =>
        JsonSerializer.Deserialize<WorkspaceRegistry>(
            File.ReadAllText(Path.Combine(homePath, "workspaces.json")),
            SessionJson.Options)!;

    private static Task WriteRegistry(string homePath, WorkspaceRegistry registry) =>
        AtomicFile.WriteJsonAsync(
            Path.Combine(homePath, "workspaces.json"),
            registry,
            SessionJson.Options);

    private static SessionManifest ReadManifest(string path) =>
        JsonSerializer.Deserialize<SessionManifest>(File.ReadAllText(path), SessionJson.Options)!;
}
