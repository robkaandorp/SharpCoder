using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.AI;
using SharpCoder.SubAgents;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

public class SessionCommandHandlerTests
{
    [Fact]
    public async Task HandleNewAsync_FinalizesCurrentSessionAndStartsNamedOne()
    {
        using var harness = new Harness();
        var first = await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var firstDirectory = first.Info.Directory!;
        first.Session.InputTokensUsed = 55;

        await harness.Handler.HandleNewAsync("review-1", TestContext.Current.CancellationToken);

        Assert.Contains("review-1", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("Started session", harness.Console.Output, StringComparison.Ordinal);
        Assert.Equal("review-1", harness.Manager.Active!.Info.Name);
        Assert.Equal(55, (await AgentSession.LoadAsync(
            Path.Combine(firstDirectory, "latest.json"),
            TestContext.Current.CancellationToken)).InputTokensUsed);
        Assert.False(File.Exists(Path.Combine(firstDirectory, ".lock")));
        Assert.True(File.Exists(Path.Combine(harness.Manager.Active.Info.Directory!, ".lock")));
    }

    [Fact]
    public async Task HandleNewAsync_RetiresChildrenWhileOldLockIsHeld_ThenRebindsAfterSwitch()
    {
        using var harness = new Harness();
        var first = await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var firstDirectory = first.Info.Directory!;
        var calls = new List<string>();
        var handler = new SessionCommandHandler(
            harness.Manager,
            harness.Ui,
            contextTokens: null,
            harness.ArtifactTools,
            retireSubAgents: _ =>
            {
                calls.Add($"retire:{harness.Manager.Active!.Info.Name}");
                Assert.True(File.Exists(Path.Combine(firstDirectory, ".lock")));
                return Task.CompletedTask;
            },
            rebindAgent: _ =>
            {
                calls.Add($"rebind:{harness.Manager.Active!.Info.Name}");
                Assert.False(File.Exists(Path.Combine(firstDirectory, ".lock")));
                return Task.CompletedTask;
            });

        await handler.HandleNewAsync("branch", TestContext.Current.CancellationToken);

        Assert.Equal(2, calls.Count);
        Assert.StartsWith("retire:", calls[0], StringComparison.Ordinal);
        Assert.Equal("rebind:branch", calls[1]);
        Assert.Equal("branch", harness.Manager.Active!.Info.Name);
    }

    [Fact]
    public async Task HandleNewAsync_BareForm_UsesTimestampNameAndCreatesCompleteFolder()
    {
        using var harness = new Harness();
        await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await harness.Handler.HandleNewAsync(null, TestContext.Current.CancellationToken);

        var active = harness.Manager.Active!;
        Assert.Matches(@"^\d{8}-\d{6}(-\d+)?$", active.Info.Name!);
        Assert.True(File.Exists(Path.Combine(active.Info.Directory!, "latest.json")));
        Assert.True(File.Exists(Path.Combine(active.Info.Directory!, "context", "000000-initial.json")));
        Assert.True(File.Exists(Path.Combine(active.Info.Directory!, ".lock")));
        Assert.Contains("Started session", harness.Console.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("branch")]
    public async Task HandleForkAsync_FinalizesSourceAndStartsBranch(string? name)
    {
        using var harness = new Harness();
        var source = await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var sourceDirectory = source.Info.Directory!;
        var sourceId = source.Session.SessionId;
        source.Session.InputTokensUsed = 55;
        source.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, "source task"));

        await harness.Handler.HandleForkAsync(name, TestContext.Current.CancellationToken);

        var fork = harness.Manager.Active!;
        Assert.Contains("Forked session", harness.Console.Output, StringComparison.Ordinal);
        if (name is not null)
            Assert.Contains(name, harness.Console.Output, StringComparison.Ordinal);
        Assert.NotEqual(sourceId, fork.Session.SessionId);
        Assert.Equal("source task", fork.Session.MessageHistory[0].Text);
        Assert.Equal(55, (await AgentSession.LoadAsync(
            Path.Combine(sourceDirectory, "latest.json"),
            TestContext.Current.CancellationToken)).InputTokensUsed);
        Assert.False(File.Exists(Path.Combine(sourceDirectory, ".lock")));
        Assert.True(File.Exists(Path.Combine(fork.Info.Directory!, ".lock")));
        Assert.True(File.Exists(Path.Combine(
            fork.Info.Directory!, "context", "000001-fork-source.json")));
    }

    [Fact]
    public async Task HandleForkAsync_InvalidName_ReportsErrorAndKeepsActiveSession()
    {
        using var harness = new Harness();
        var active = await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var name = active.Info.Name;
        var directory = active.Info.Directory!;

        await harness.Handler.HandleForkAsync("bad name", TestContext.Current.CancellationToken);

        Assert.Contains("Invalid session name", harness.Console.Output, StringComparison.Ordinal);
        Assert.Equal(name, harness.Manager.Active!.Info.Name);
        Assert.Equal(directory, harness.Manager.Active.Info.Directory);
        Assert.True(File.Exists(Path.Combine(directory, ".lock")));
    }

    [Fact]
    public async Task ProgramSlashDispatch_Fork_UsesSessionCommandHandler()
    {
        using var harness = new Harness();
        await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var method = typeof(Program).GetMethod(
            "HandleSlashCommandAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        var task = (Task<bool>)method.Invoke(null, [
            "/fork branch",
            harness.Ui,
            null!,
            harness.Handler,
            null,
            null,
        ])!;

        Assert.False(await task);
        Assert.Equal("branch", harness.Manager.Active!.Info.Name);
        Assert.Contains("Forked session", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleSessionAsync_Open_SwitchesBackToExistingSession()
    {
        using var harness = new Harness();
        var first = await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var firstName = first.Info.Name!;
        var firstId = first.Session.SessionId;
        await harness.Handler.HandleNewAsync("branch", TestContext.Current.CancellationToken);

        await harness.Handler.HandleSessionAsync($"open {firstName}", TestContext.Current.CancellationToken);

        Assert.Equal(firstName, harness.Manager.Active!.Info.Name);
        Assert.Equal(firstId, harness.Manager.Active.Session.SessionId);
        Assert.Contains("Restored session", harness.Console.Output, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.Combine(harness.Root.HomePath, "sessions", "branch")));
    }

    [Fact]
    public async Task HandleSessionAsync_Open_ReplaysRecentHistoryWhenSessionHasMessages()
    {
        using var harness = new Harness();
        harness.Ui.MarkdownMode = MarkdownMode.Live;
        var first = await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var firstName = first.Info.Name!;
        first.Session.MessageHistory.Add(new ChatMessage(ChatRole.User, "Check the release pipeline"));
        first.Session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, "The release pipeline looks healthy."));

        await harness.Handler.HandleNewAsync("other", TestContext.Current.CancellationToken);
        await harness.Handler.HandleSessionAsync($"open {firstName}", TestContext.Current.CancellationToken);

        Assert.Contains("resumed · 1 turn", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("Check the release pipeline", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("The release pipeline looks healthy.", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleSessionAsync_Rename_UpdatesFolderAndReportsResult()
    {
        using var harness = new Harness();
        await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await harness.Handler.HandleSessionAsync("rename review-1", TestContext.Current.CancellationToken);

        Assert.Equal("review-1", harness.Manager.Active!.Info.Name);
        Assert.Contains("Renamed session", harness.Console.Output, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(
            harness.Manager.Active.Info.Directory!, "context", "000000-initial.json")));
    }

    [Fact]
    public async Task HandleSessionAsync_List_RendersSessionTable()
    {
        using var harness = new Harness();
        await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        await harness.Handler.HandleNewAsync("review-1", TestContext.Current.CancellationToken);

        await harness.Handler.HandleSessionAsync("list", TestContext.Current.CancellationToken);

        Assert.Contains("Session", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("review-1", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("active", harness.Console.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandleSessionAsync_ListAll_AcceptsAllScope()
    {
        using var harness = new Harness();
        await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await harness.Handler.HandleSessionAsync("list all", TestContext.Current.CancellationToken);

        Assert.Contains("Session", harness.Console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("unknown /session list scope", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleSessionAsync_Path_PrintsActiveFolder()
    {
        using var harness = new Harness();
        var active = await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await harness.Handler.HandleSessionAsync("path", TestContext.Current.CancellationToken);

        Assert.Contains(active.Info.Directory!, harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleSessionAsync_Artifacts_RendersBoundedArtifactTable()
    {
        using var harness = new Harness();
        await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        await harness.ArtifactTools.WriteSessionArtifactAsync(
            "plan.md", "# Review plan", TestContext.Current.CancellationToken);

        await harness.Handler.HandleSessionAsync("artifacts", TestContext.Current.CancellationToken);

        Assert.Contains("plan.md", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("untrusted data", harness.Console.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandleSessionAsync_ArtifactsWithArguments_ReportsActionableError()
    {
        using var harness = new Harness();
        await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await harness.Handler.HandleSessionAsync("artifacts extra", TestContext.Current.CancellationToken);

        Assert.Contains("takes no arguments", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleSessionAsync_BareCommand_ShowsStatsInEphemeralMode()
    {
        using var harness = new Harness(noSessionHistory: true);
        await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await harness.Handler.HandleSessionAsync(null, TestContext.Current.CancellationToken);

        Assert.Contains("Session id", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LifecycleCommands_EphemeralMode_ReportErrorAndWriteNoFiles()
    {
        using var harness = new Harness(noSessionHistory: true);
        await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await harness.Handler.HandleNewAsync(null, TestContext.Current.CancellationToken);
        await harness.Handler.HandleForkAsync(null, TestContext.Current.CancellationToken);
        await harness.Handler.HandleSessionAsync("open x", TestContext.Current.CancellationToken);
        await harness.Handler.HandleSessionAsync("rename x", TestContext.Current.CancellationToken);
        await harness.Handler.HandleSessionAsync("list", TestContext.Current.CancellationToken);
        await harness.Handler.HandleSessionAsync("path", TestContext.Current.CancellationToken);
        await harness.Handler.HandleSessionAsync("artifacts", TestContext.Current.CancellationToken);

        Assert.Contains("--no-session-history", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("/fork", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("artifacts", harness.Console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(harness.Root.HomePath));
    }

    [Fact]
    public async Task HandleSessionAsync_InvalidName_ReportsErrorAndKeepsActiveSession()
    {
        using var harness = new Harness();
        var active = await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var name = active.Info.Name;
        var directory = active.Info.Directory!;

        await harness.Handler.HandleNewAsync("bad name", TestContext.Current.CancellationToken);

        Assert.Contains("Invalid session name", harness.Console.Output, StringComparison.Ordinal);
        Assert.Equal(name, harness.Manager.Active!.Info.Name);
        Assert.Equal(directory, harness.Manager.Active.Info.Directory);
        Assert.True(File.Exists(Path.Combine(directory, ".lock")));
    }

    [Fact]
    public async Task HandleSessionAsync_OpenMissing_ReportsActionableError()
    {
        using var harness = new Harness();
        await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await harness.Handler.HandleSessionAsync("open missing", TestContext.Current.CancellationToken);

        Assert.Contains("was not found", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("/session list", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleSessionAsync_UnknownVerbAndBadScope_ReportErrors()
    {
        using var harness = new Harness();
        await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await harness.Handler.HandleSessionAsync("delete everything", TestContext.Current.CancellationToken);
        await harness.Handler.HandleSessionAsync("list nonsense", TestContext.Current.CancellationToken);
        await harness.Handler.HandleSessionAsync("path extra", TestContext.Current.CancellationToken);

        Assert.Contains("unknown /session command", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("unknown /session list scope", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("takes no arguments", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleSessionAsync_Checkpoints_RendersBoundedMetadataTable()
    {
        using var harness = new Harness();
        await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await harness.Handler.HandleSessionAsync("checkpoints", TestContext.Current.CancellationToken);

        Assert.Contains("000000", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("initial", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("untrusted data", harness.Console.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandleSessionAsync_PruneConfirmed_AppliesConfiguredRetention()
    {
        using var harness = new Harness(
            sessionMaxCheckpoints: 1,
            readPruneKey: () => 'y',
            canPromptInteractively: () => true);
        var active = await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        await CreateCompletedCheckpointAsync(active, 1, TestContext.Current.CancellationToken);
        await CreateCompletedCheckpointAsync(active, 2, TestContext.Current.CancellationToken);
        var first = Path.Combine(active.Info.Directory!, "context",
            SessionNaming.FormatCheckpoint(1, "pre-compaction"));

        await harness.Handler.HandleSessionAsync("prune", TestContext.Current.CancellationToken);

        Assert.Contains("yes", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("Checkpoint files deleted", harness.Console.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(first));
    }

    [Fact]
    public async Task HandleSessionAsync_PruneDeclined_KeepsHistory()
    {
        using var harness = new Harness(
            sessionMaxCheckpoints: 1,
            readPruneKey: () => 'n',
            canPromptInteractively: () => true);
        var active = await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        await CreateCompletedCheckpointAsync(active, 1, TestContext.Current.CancellationToken);
        await CreateCompletedCheckpointAsync(active, 2, TestContext.Current.CancellationToken);
        var first = Path.Combine(active.Info.Directory!, "context",
            SessionNaming.FormatCheckpoint(1, "pre-compaction"));

        await harness.Handler.HandleSessionAsync("prune", TestContext.Current.CancellationToken);

        Assert.Contains("Prune cancelled", harness.Console.Output, StringComparison.Ordinal);
        Assert.True(File.Exists(first));
    }

    [Fact]
    public async Task HandleSessionAsync_PruneNonInteractive_ReportsActionableError()
    {
        using var harness = new Harness(canPromptInteractively: () => false);
        await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);

        await harness.Handler.HandleSessionAsync("prune", TestContext.Current.CancellationToken);

        Assert.Contains("requires an interactive terminal", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrepareOpenAsync_LockedTarget_FailsWithoutChangingActiveSession()
    {
        using var harness = new Harness();
        var active = await harness.Manager.LoadOrCreateAsync(TestContext.Current.CancellationToken);
        var originalName = active.Info.Name;
        var branch = await harness.Manager.NewAsync("branch", TestContext.Current.CancellationToken);
        var branchDirectory = branch.Info.Directory!;
        await harness.Manager.OpenAsync(originalName!, TestContext.Current.CancellationToken);

        using var other = new SessionManager(
            harness.Root.Home(),
            harness.Root.Options(noSessionHistory: false, noEnvContext: true, noWebTools: true),
            "test-version");
        await other.OpenAsync("branch", TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<SessionLockConflictException>(
            () => harness.Manager.PrepareOpenAsync("branch", TestContext.Current.CancellationToken));
        Assert.Equal(originalName, harness.Manager.Active!.Info.Name);
        Assert.True(File.Exists(Path.Combine(harness.Manager.Active.Info.Directory!, ".lock")));
        Assert.True(Directory.Exists(branchDirectory));
    }

    [Fact]
    public async Task PrepareOpenVsRename_SerializesUnderRegistryLock_RevalidatesOwnership_AndPreservesForeignLock()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new Harness();
        var original = await harness.Manager.LoadOrCreateAsync(ct);
        var originalName = original.Info.Name!;
        await harness.Manager.NewAsync("target", ct);
        await harness.Manager.OpenAsync(originalName, ct);

        using var other = new SessionManager(
            harness.Root.Home(),
            harness.Root.Options(noSessionHistory: false, noEnvContext: true, noWebTools: true),
            "test-version");
        await other.NewAsync("other-session", ct);

        // Process A prepares to open "target" (acquiring workspaces.lock + target/.lock).
        using var prepared = await harness.Manager.PrepareOpenAsync("target", ct);

        // While prepared holds workspaces.lock, Process B's concurrent rename into or around the
        // registry MUST fail closed rather than racing the destination lock.
        await Assert.ThrowsAsync<SessionLockConflictException>(
            () => other.RenameAsync("other-renamed", ct));

        // Process A commits cleanly; ownership is revalidated and Active switches to "target".
        var committed = await harness.Manager.CommitPreparedOpenAsync(prepared, ct);
        Assert.Equal("target", committed.Info.Name);

        // Once Process A released workspaces.lock at commit, Process B can rename cleanly.
        var renamed = await other.RenameAsync("other-renamed", ct);
        Assert.Equal("other-renamed", renamed.Name);

        // Foreign lock files must NEVER be deleted by TryDeleteIfOwned (for example during rollback).
        var foreignDir = Path.Combine(harness.Root.Root, "foreign-lock-dir");
        Directory.CreateDirectory(foreignDir);
        var foreignLockPath = Path.Combine(foreignDir, ".lock");
        var foreignInfo = new SessionLockInfo
        {
            ProcessId = 999_999,
            ProcessStartToken = "999999:foreign",
            LockToken = "foreign-token",
            ProcessStartedAt = DateTimeOffset.UtcNow,
            AcquiredAt = DateTimeOffset.UtcNow,
            MachineName = Environment.MachineName,
        };
        await File.WriteAllTextAsync(foreignLockPath, JsonSerializer.Serialize(foreignInfo, SessionJson.Options), ct);
        SessionLock.TryDeleteIfOwned(foreignLockPath, "different-token");
        Assert.True(File.Exists(foreignLockPath));

        // A freshly created empty lock file must NEVER be treated as stale and unlinked!
        var initDir = Path.Combine(harness.Root.Root, "initializing-lock-dir");
        Directory.CreateDirectory(initDir);
        await File.WriteAllBytesAsync(Path.Combine(initDir, ".lock"), [], ct);
        Assert.Throws<SessionLockConflictException>(() => SessionLock.Acquire(initDir));
        Assert.True(File.Exists(Path.Combine(initDir, ".lock")));
    }

    [Fact]
    public async Task ArtifactAndLifecycleAdmission_AcrossMultipleRenames_UsesStablePerSessionLease()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new Harness();
        var origin = await harness.Manager.LoadOrCreateAsync(ct);
        var firstDir = origin.Info.Directory!;

        // Hold an artifact write lease before starting rename transition: transition MUST wait.
        var artifactLease = SessionManager.EnterOriginArtifactWrite(origin);
        var transitionTask = harness.Manager.BeginSessionFolderTransitionAsync(origin, ct);
        await Task.Delay(50, ct);
        Assert.False(transitionTask.IsCompleted);

        // Release artifact lease -> transition enters immediately.
        artifactLease.Dispose();
        using var transition1 = await transitionTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // While transitioning, a new artifact mutation fails closed, and a lifecycle write waits out
        // the rename and lands in the renamed folder (never recreating the old directory).
        var childTools = harness.ArtifactTools.ForOrigin(origin);
        var failMsg = await childTools.WriteSessionArtifactAsync("blocked.txt", "x", ct);
        Assert.Contains("folder is changing", failMsg, StringComparison.OrdinalIgnoreCase);

        var lifecycleWriteTask = harness.Manager.RecordSubAgentEventAsync(origin, new SubAgentInfo
        {
            Id = "sub-1",
            RunKey = "rk-rename-1",
            Status = SubAgentStatus.Completed,
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
            CompletedAt = DateTimeOffset.UtcNow,
        }, ct);

        await harness.Manager.RenameAsync("renamed-once", ct);
        var secondDir = origin.Info.Directory!;
        Assert.NotEqual(firstDir, secondDir);
        Assert.False(Directory.Exists(firstDir));

        transition1.Dispose();
        await lifecycleWriteTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.False(Directory.Exists(firstDir));
        var secondEvents = await File.ReadAllTextAsync(Path.Combine(secondDir, "events.jsonl"), ct);
        Assert.Contains("rk-rename-1", secondEvents, StringComparison.Ordinal);

        // A second rename after origin.Info.Directory changed MUST STILL observe an active artifact
        // lease on the same ManagedSession instance (no path-key drift!).
        var secondArtifactLease = SessionManager.EnterOriginArtifactWrite(origin);
        var secondTransitionTask = harness.Manager.BeginSessionFolderTransitionAsync(origin, ct);
        await Task.Delay(50, ct);
        Assert.False(secondTransitionTask.IsCompleted);

        secondArtifactLease.Dispose();
        using var transition2 = await secondTransitionTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await harness.Manager.RenameAsync("renamed-twice", ct);
        Assert.Equal("renamed-twice", origin.Info.Name);

        // A retired/disposed origin must reject subsequent artifact mutations and skip lifecycle writes.
        origin.Dispose();
        Assert.Throws<InvalidOperationException>(() => SessionManager.EnterOriginArtifactWrite(origin));
        var retiredEventsPath = Path.Combine(origin.Info.Directory!, "events.jsonl");
        var beforeRetiredEvents = await File.ReadAllTextAsync(retiredEventsPath, ct);
        await harness.Manager.RecordSubAgentEventAsync(origin, new SubAgentInfo
        {
            Id = "sub-retired",
            RunKey = "rk-after-retire",
            Status = SubAgentStatus.Completed,
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
        }, ct);
        var afterRetiredEvents = await File.ReadAllTextAsync(retiredEventsPath, ct);
        Assert.Equal(beforeRetiredEvents, afterRetiredEvents);
    }

    [Fact]
    public async Task SessionOpen_FailedPrebuildRebind_OrRegistryLockConflict_LeavesCurrentSessionAndTrackerIntact()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new Harness();
        var original = await harness.Manager.LoadOrCreateAsync(ct);
        var originalName = original.Info.Name!;
        await harness.Manager.NewAsync("dest", ct);
        await harness.Manager.OpenAsync(originalName, ct);

        var retireCalls = 0;
        var handlerWithFailingPrebuild = new SessionCommandHandler(
            harness.Manager,
            harness.Ui,
            contextTokens: null,
            artifactTools: harness.ArtifactTools,
            retireSubAgents: _ => { retireCalls++; return Task.CompletedTask; },
            prepareRebind: _ => throw new InvalidOperationException("replacement agent build failed"));

        // Case A: Prebuild rebind throws BEFORE retiring children or swapping Active.
        await handlerWithFailingPrebuild.HandleSessionAsync("open dest", ct);
        Assert.Equal(0, retireCalls);
        Assert.Equal(originalName, harness.Manager.Active!.Info.Name);
        Assert.Contains("replacement agent build failed", harness.Console.Output, StringComparison.Ordinal);
        // Destination lock was released cleanly on rollback.
        Assert.False(File.Exists(Path.Combine(harness.Root.Home().SessionsPath, "dest", ".lock")));

        // Case B: Registry lock held by another process -> fails at PrepareOpenAsync BEFORE retiring children!
        var handlerNormal = new SessionCommandHandler(
            harness.Manager,
            harness.Ui,
            contextTokens: null,
            artifactTools: harness.ArtifactTools,
            retireSubAgents: _ => { retireCalls++; return Task.CompletedTask; });

        using (SessionLock.Acquire(harness.Root.Home().Path, "workspaces.lock"))
        {
            await handlerNormal.HandleSessionAsync("open dest", ct);
        }
        Assert.Equal(0, retireCalls);
        Assert.Equal(originalName, harness.Manager.Active!.Info.Name);

        // Case C: CommitPreparedOpenAsync fails when destination lock was lost before commit.
        // Rollback must NOT mark prepared.Committed=true and must NOT write a false session_opened event!
        var destEventsPath = Path.Combine(harness.Root.Home().SessionsPath, "dest", "events.jsonl");
        var destEventsBefore = await File.ReadAllTextAsync(destEventsPath, ct);
        using var prepared = await harness.Manager.PrepareOpenAsync("dest", ct);
        prepared.Session.Lock!.Dispose(); // simulate lost ownership before commit
        var committedCallbackInvoked = false;
        await Assert.ThrowsAsync<SessionLockConflictException>(
            () => harness.Manager.CommitPreparedOpenAsync(
                prepared,
                ct,
                onCommitted: () => committedCallbackInvoked = true));
        Assert.False(committedCallbackInvoked);
        Assert.False(prepared.Committed);
        Assert.Equal(originalName, harness.Manager.Active!.Info.Name);
        Assert.Equal(destEventsBefore, await File.ReadAllTextAsync(destEventsPath, ct));
    }

    [Fact]
    public async Task ManagedSessionDispose_WaitsForActiveFolderWriteLeaseBeforeReleasingLock()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new Harness();
        var origin = await harness.Manager.LoadOrCreateAsync(ct);
        var lockPath = Path.Combine(origin.Info.Directory!, ".lock");
        Assert.True(File.Exists(lockPath));

        var lease = SessionManager.EnterOriginArtifactWrite(origin);
        var disposeTask = Task.Run(() => origin.Dispose(), ct);
        await Task.Delay(100, ct);

        // Lock MUST remain owned while the admitted writer still holds its lease.
        Assert.False(disposeTask.IsCompleted);
        Assert.True(File.Exists(lockPath));

        lease.Dispose();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    public async Task PruneAsync_OversizedEventsLog_SkipsBeforeDeletingAnySnapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new Harness(sessionMaxCheckpoints: 1);
        var active = await harness.Manager.LoadOrCreateAsync(ct);
        await CreateCompletedCheckpointAsync(active, 1, ct);
        await CreateCompletedCheckpointAsync(active, 2, ct);

        // Exceed MaxLogBytes in events.jsonl -> prune MUST refuse destructive work before deleting snapshots.
        using (var fs = new FileStream(active.EventsPath!, FileMode.Create, FileAccess.Write))
        {
            fs.SetLength(SessionEventLog.MaxLogBytes + 1024);
        }

        var result = await harness.Manager.PruneAsync(ct);
        Assert.Equal(0, result.DeletedCheckpointFiles);
        Assert.Contains("events.jsonl", result.Warning ?? string.Empty, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(active.ContextDirectory!, SessionNaming.FormatCheckpoint(1, "pre-compaction"))));
        Assert.True(File.Exists(Path.Combine(active.ContextDirectory!, SessionNaming.FormatCheckpoint(2, "pre-compaction"))));
    }

    private static async Task CreateCompletedCheckpointAsync(
        ManagedSession active,
        int number,
        CancellationToken ct)
    {
        var fileName = SessionNaming.FormatCheckpoint(number, "pre-compaction");
        var path = Path.Combine(active.Info.Directory!, "context", fileName);
        await File.WriteAllTextAsync(path, "snapshot", ct);
        await SessionEventLog.AppendAsync(active.CheckpointsPath!, new CheckpointRecord
        {
            Kind = "compacted",
            TimestampUtc = DateTimeOffset.UtcNow,
            Number = number,
            File = $"context/{fileName}",
        }, ct);
    }

    private sealed class Harness : IDisposable
    {
        public SessionTestRoot Root { get; } = new();
        public TestConsole Console { get; } = TestConsoleFactory.Create(width: 160);
        public ConsoleUi Ui { get; }
        public SessionManager Manager { get; }
        public SessionArtifactTools ArtifactTools { get; }
        public SessionCommandHandler Handler { get; }

        public Harness(
            bool noSessionHistory = false,
            bool readOnly = false,
            int? sessionRetentionDays = null,
            int? sessionMaxCheckpoints = null,
            Func<char?>? readPruneKey = null,
            Func<bool>? canPromptInteractively = null)
        {
            Ui = new ConsoleUi { RenderConsole = Console };
            var options = Root.Options(
                noSessionHistory: noSessionHistory,
                readOnly: readOnly,
                noEnvContext: true,
                noWebTools: true,
                sessionRetentionDays: sessionRetentionDays,
                sessionMaxCheckpoints: sessionMaxCheckpoints);
            Manager = new SessionManager(Root.Home(), options, "test-version");
            ArtifactTools = new SessionArtifactTools(Manager, options);
            Handler = new SessionCommandHandler(
                Manager,
                Ui,
                contextTokens: null,
                artifactTools: ArtifactTools,
                readPruneKey: readPruneKey,
                canPromptInteractively: canPromptInteractively);
        }

        public void Dispose()
        {
            Manager.Dispose();
            Root.Dispose();
        }
    }
}
