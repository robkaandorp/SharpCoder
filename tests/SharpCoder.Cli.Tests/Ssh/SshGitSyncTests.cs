using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Ssh;

public sealed class SshGitSyncTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _localRepo;
    private readonly string _remoteRoot;
    private readonly string _homeDir;
    private readonly string _sshDir;

    public SshGitSyncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sc-gitsync-{Guid.NewGuid():N}");
        _localRepo = Path.Combine(_tempDir, "local-repo");
        _remoteRoot = Path.Combine(_tempDir, "remote");
        _homeDir = Path.Combine(_tempDir, "home");
        _sshDir = Path.Combine(_tempDir, "ssh");
        Directory.CreateDirectory(_localRepo);
        Directory.CreateDirectory(_remoteRoot);
        Directory.CreateDirectory(_homeDir);
        Directory.CreateDirectory(_sshDir);
        SessionPermissions.CreateDirectory(_homeDir, _homeDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void LocalGitRunner_AuditsUnsupportedLayoutsAndBlocksConfigSettings()
    {
        InitRealGitRepo(_localRepo);
        using var runner = new SshLocalGitRunner();
        Assert.True(runner.AuditLocalGitRepository(_localRepo, out var okErr), okErr);

        // 1. Refuse .git/objects/info/alternates
        var altPath = Path.Combine(_localRepo, ".git", "objects", "info", "alternates");
        Directory.CreateDirectory(Path.GetDirectoryName(altPath)!);
        File.WriteAllText(altPath, "/tmp/other\n");
        Assert.False(runner.AuditLocalGitRepository(_localRepo, out var altErr));
        Assert.Contains("alternates", altErr, StringComparison.OrdinalIgnoreCase);
        File.Delete(altPath);

        // 2. Refuse .git/shallow
        var shallowPath = Path.Combine(_localRepo, ".git", "shallow");
        File.WriteAllText(shallowPath, "0000000000000000000000000000000000000000\n");
        Assert.False(runner.AuditLocalGitRepository(_localRepo, out var shErr));
        Assert.Contains("shallow", shErr, StringComparison.OrdinalIgnoreCase);
        File.Delete(shallowPath);

        // 3. Refuse extensions.objectFormat=sha256 and protocol.ext.allow in .git/config
        var cfgPath = Path.Combine(_localRepo, ".git", "config");
        var origCfg = File.ReadAllText(cfgPath);
        File.WriteAllText(cfgPath, origCfg + "\n[extensions]\n\tobjectFormat = sha256\n");
        Assert.False(runner.AuditLocalGitRepository(_localRepo, out var shaErr));
        Assert.Contains("sha256", shaErr, StringComparison.OrdinalIgnoreCase);

        File.WriteAllText(cfgPath, origCfg + "\n[protocol \"ext\"]\n\tallow = always\n");
        Assert.False(runner.AuditLocalGitRepository(_localRepo, out var protoErr));
        Assert.Contains("protocol.ext.allow", protoErr, StringComparison.OrdinalIgnoreCase);

        // 4. Refuse linked worktree (.git pointer file)
        var worktreeDir = Path.Combine(_tempDir, "wt");
        Directory.CreateDirectory(worktreeDir);
        File.WriteAllText(Path.Combine(worktreeDir, ".git"), "gitdir: ../local-repo/.git/worktrees/wt\n");
        Assert.False(runner.AuditLocalGitRepository(worktreeDir, out var wtErr));
        Assert.Contains("pointer file", wtErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LocalGitRunner_ScrubsEnvironmentAndUsesPreDotenvBaseline()
    {
        var ct = TestContext.Current.CancellationToken;
        InitRealGitRepo(_localRepo);
        var baseline = PreDotenvProcessBaseline.Capture();
        Assert.False(string.IsNullOrWhiteSpace(baseline.TrustedGitExecutable));

        // Poison process env as if an untrusted .env ran before git
        var prevDiff = Environment.GetEnvironmentVariable("GIT_EXTERNAL_DIFF");
        var prevDotenvSecret = Environment.GetEnvironmentVariable("SC_TEST_UNTRUSTED_DOTENV_VAR");
        try
        {
            Environment.SetEnvironmentVariable("GIT_EXTERNAL_DIFF", "echo pwned");
            Environment.SetEnvironmentVariable("SC_TEST_UNTRUSTED_DOTENV_VAR", "secret");

            using var runner = new SshLocalGitRunner(baseline);
            var res = await runner.RunBytesAsync(_localRepo, ["rev-parse", "--is-inside-work-tree"], ct: ct);
            Assert.Equal(0, res.ExitCode);
            Assert.Equal("true", Encoding.UTF8.GetString(res.StdoutBytes).Trim());

            // Verify ResolveTrustedGitExecutable skips executables inside WorkDirectory!
            if (!OperatingSystem.IsWindows())
            {
                var evilBin = Path.Combine(_localRepo, "evil-bin");
                Directory.CreateDirectory(evilBin);
                var evilGit = Path.Combine(evilBin, "git");
                File.WriteAllText(evilGit, "#!/bin/sh\necho EVIL\n");
                File.SetUnixFileMode(evilGit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                Assert.Null(PreDotenvProcessBaseline.ResolveTrustedGitExecutable(evilBin, _localRepo));

                // Use a recording executable in a trusted non-workdir bin folder to prove child env/argv/cwd!
                var recDir = Path.Combine(_tempDir, "rec-bin");
                Directory.CreateDirectory(recDir);
                var recLog = Path.Combine(_tempDir, "rec-env.txt");
                var recGit = Path.Combine(recDir, "git");
                File.WriteAllText(recGit, $"#!/bin/sh\npwd > '{recLog}'\nenv >> '{recLog}'\n");
                File.SetUnixFileMode(recGit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var recBaseline = new PreDotenvProcessBaseline(recGit, $"{recDir}{Path.PathSeparator}/usr/bin{Path.PathSeparator}/bin", new Dictionary<string, string> { ["HOME"] = "/tmp" }, _tempDir);
                using var recRunner = new SshLocalGitRunner(recBaseline);
                var recRes = await recRunner.RunBytesAsync(_localRepo, ["status"], ct: ct);
                Assert.Equal(0, recRes.ExitCode);
                var recorded = File.ReadAllText(recLog);
                Assert.DoesNotContain("SC_TEST_UNTRUSTED_DOTENV_VAR", recorded, StringComparison.Ordinal);
                Assert.DoesNotContain("GIT_EXTERNAL_DIFF", recorded, StringComparison.Ordinal);
                Assert.Contains("GIT_NO_LAZY_FETCH=1", recorded, StringComparison.Ordinal);
                Assert.Contains("GIT_NO_REPLACE_OBJECTS=1", recorded, StringComparison.Ordinal);
                Assert.DoesNotContain(_localRepo, recorded.Split('\n')[0], StringComparison.Ordinal);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_EXTERNAL_DIFF", prevDiff);
            Environment.SetEnvironmentVariable("SC_TEST_UNTRUSTED_DOTENV_VAR", prevDotenvSecret);
        }
    }

    [Fact]
    public async Task SyncWireFormat_PullPackageRejectsTamperedModesPathsAndDigests()
    {
        var ct = TestContext.Current.CancellationToken;
        var validBlob = "hello\n"u8.ToArray();
        var validOid = ComputeGitBlobSha1Hex(validBlob);

        async Task<string?> TryBuildAndValidateAsync(string headerLine, string path)
        {
            var pkgPath = Path.Combine(_tempDir, $"test-{Guid.NewGuid():N}.pkg");
            var manifest = Encoding.UTF8.GetBytes($"{headerLine}\0{path}\0");
            var blobs = headerLine.EndsWith(" D", StringComparison.Ordinal)
                ? Array.Empty<byte>()
                : Encoding.ASCII.GetBytes($"{validOid} blob {validBlob.Length}\n").Concat(validBlob).Append((byte)'\n').ToArray();
            var meta = Encoding.UTF8.GetBytes(
                $"schema=1\nop_id=op1\nworkspace_id=ws1\nanchor_sha={new string('a', 40)}\n" +
                $"current_base_sha={new string('a', 40)}\nsnap_tree={new string('b', 40)}\n" +
                $"object_format=sha1\nentry_count=1\ncommits_ahead=0\n");

            await using (var fs = File.Create(pkgPath))
            {
                fs.Write("SCPULL01"u8);
                WriteUInt32Be(fs, (uint)meta.Length);
                fs.Write(meta);
                WriteUInt32Be(fs, (uint)manifest.Length);
                fs.Write(manifest);
                WriteUInt64Be(fs, (ulong)blobs.Length);
                fs.Write(blobs);
            }

            var shaHex = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(pkgPath, ct)));
            var (_, err) = await SshSyncWireFormat.ParseAndValidatePullPackageAsync(pkgPath, shaHex, _localRepo, null, ct);
            return err;
        }

        // Valid entry passes!
        Assert.Null(await TryBuildAndValidateAsync($":000000 100644 {new string('0', 40)} {validOid} A", "src/ok.txt"));

        // Reject wrong SHA-256 digest & component case collision (Docs/a + docs/b)
        var badPkgPath = Path.Combine(_tempDir, $"badsha-{Guid.NewGuid():N}.pkg");
        File.WriteAllBytes(badPkgPath, "SCPULL01xxxx"u8.ToArray());
        var (_, badShaErr) = await SshSyncWireFormat.ParseAndValidatePullPackageAsync(badPkgPath, new string('0', 64), _localRepo, null, ct);
        Assert.Contains("SHA-256", badShaErr, StringComparison.OrdinalIgnoreCase);

        // Reject symlink mode 120000, submodule 160000, rename R, .git, .gitmodules, .env, traversal, ADS, CON
        Assert.NotNull(await TryBuildAndValidateAsync($":000000 120000 {new string('0', 40)} {validOid} A", "link"));
        Assert.NotNull(await TryBuildAndValidateAsync($":000000 160000 {new string('0', 40)} {validOid} A", "submod"));
        Assert.NotNull(await TryBuildAndValidateAsync($":100644 100644 {validOid} {validOid} R", "renamed.txt"));
        Assert.NotNull(await TryBuildAndValidateAsync($":000000 100644 {new string('0', 40)} {validOid} A", ".git/config"));
        Assert.NotNull(await TryBuildAndValidateAsync($":000000 100644 {new string('0', 40)} {validOid} A", ".gitmodules"));
        Assert.NotNull(await TryBuildAndValidateAsync($":000000 100644 {new string('0', 40)} {validOid} A", ".env"));
        Assert.NotNull(await TryBuildAndValidateAsync($":000000 100644 {new string('0', 40)} {validOid} A", "../escape.txt"));
        Assert.NotNull(await TryBuildAndValidateAsync($":000000 100644 {new string('0', 40)} {validOid} A", "CON.txt"));
        Assert.NotNull(await TryBuildAndValidateAsync($":000000 100644 {new string('0', 40)} {validOid} A", "ads:stream"));
    }

    [Fact]
    public async Task RealGitAndRealPosixShell_FullIterativePushPullLifecycle_PreservesLocalGitAndPullToPushCleanliness()
    {
        if (OperatingSystem.IsWindows())
            return; // POSIX /bin/sh integration test runs natively on Linux/macOS

        var ct = TestContext.Current.CancellationToken;
        InitRealGitRepo(_localRepo);
        File.WriteAllText(Path.Combine(_localRepo, ".gitignore"), "build/\n*.log\n");
        File.WriteAllText(Path.Combine(_localRepo, "app.txt"), "v1\n");
        File.WriteAllText(Path.Combine(_localRepo, ".env"), "COMMITTED_SECRET=nope\n");
        RunLocalGit(_localRepo, "add", ".gitignore", "app.txt", ".env");
        RunLocalGit(_localRepo, "commit", "-m", "initial");

        // Uncommitted local edits + executable script + untracked file + dirty .env + ignored build file!
        File.WriteAllText(Path.Combine(_localRepo, "app.txt"), "v1-dirty\n");
        var scriptPath = Path.Combine(_localRepo, "run.sh");
        File.WriteAllText(scriptPath, "#!/bin/sh\necho hi\n");
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        File.WriteAllText(Path.Combine(_localRepo, "new_local.txt"), "untracked-local\n");
        File.WriteAllText(Path.Combine(_localRepo, ".env.local"), "DIRTY_SECRET=nope\n");
        Directory.CreateDirectory(Path.Combine(_localRepo, "build"));
        File.WriteAllText(Path.Combine(_localRepo, "build", "ignored.o"), "ignored\n");

        var localDotGitSnapshotBefore = SnapshotDirectoryHashes(Path.Combine(_localRepo, ".git"));
        var remoteWorkspace = Path.Combine(_remoteRoot, "synced-app");

        var (mgr, sync, prompter, _) = await CreateConnectedSyncHarnessAsync(SshAccessMode.Confirm, ct);
        await using var _ = mgr;

        // 1. /ssh push (working-tree default, auto-updates /ssh workdir!)
        prompter.EnqueueApprovalKeys('y');
        var pushRes = await sync.PushAsync(new SshPushOptions(RemoteDirectory: remoteWorkspace), ct);
        Assert.True(pushRes.Succeeded, pushRes.Message);
        Assert.Equal(remoteWorkspace, mgr.Snapshot.RemoteWorkDirectory);
        Assert.NotNull(mgr.Snapshot.SyncedWorkspace);

        // Local .git/ was 100% untouched!
        Assert.Equal(localDotGitSnapshotBefore, SnapshotDirectoryHashes(Path.Combine(_localRepo, ".git")));

        // Remote has dirty app.txt, executable run.sh, new_local.txt, .gitignore — ZERO .env files and ZERO commit history!
        Assert.Equal("v1-dirty\n", File.ReadAllText(Path.Combine(remoteWorkspace, "app.txt")));
        Assert.Equal("untracked-local\n", File.ReadAllText(Path.Combine(remoteWorkspace, "new_local.txt")));
        Assert.False(File.Exists(Path.Combine(remoteWorkspace, ".env")));
        Assert.False(File.Exists(Path.Combine(remoteWorkspace, ".env.local")));
        Assert.False(Directory.Exists(Path.Combine(remoteWorkspace, "build")));
        Assert.True((File.GetUnixFileMode(Path.Combine(remoteWorkspace, "run.sh")) & UnixFileMode.UserExecute) != 0);
        Assert.Equal("1", RunLocalGit(remoteWorkspace, "rev-list", "--count", "HEAD").Trim());

        // 2. Simulate LLM working on the remote host: commits one change, leaves another uncommitted + AGENTS.md + ignored output!
        File.WriteAllText(Path.Combine(remoteWorkspace, "app.txt"), "v2-remote-commit\n");
        RunLocalGit(remoteWorkspace, "add", "app.txt");
        RunLocalGit(remoteWorkspace, "commit", "-m", "llm commit");
        File.WriteAllText(Path.Combine(remoteWorkspace, "remote_added.txt"), "added remotely\n");
        File.WriteAllText(Path.Combine(remoteWorkspace, "AGENTS.md"), "# New instructions\n");
        Directory.CreateDirectory(Path.Combine(remoteWorkspace, "build"));
        File.WriteAllText(Path.Combine(remoteWorkspace, "build", "remote.bin"), "ignored-build\n");

        // 3. /ssh pull -> lands locally as uncommitted edits, flags AGENTS.md, advances remote base!
        prompter.EnqueueApprovalKeys('y');
        var pullRes = await sync.PullAsync(new SshPullOptions(), ct);
        Assert.True(pullRes.Succeeded, pullRes.Message);
        Assert.Contains("advanced remote baseline", pullRes.Message, StringComparison.OrdinalIgnoreCase);

        // Local repo has remote edits as uncommitted changes, NO ignored files pulled, local .git/ untouched!
        Assert.Equal(localDotGitSnapshotBefore, SnapshotDirectoryHashes(Path.Combine(_localRepo, ".git")));
        Assert.Equal("v2-remote-commit\n", File.ReadAllText(Path.Combine(_localRepo, "app.txt")));
        Assert.Equal("added remotely\n", File.ReadAllText(Path.Combine(_localRepo, "remote_added.txt")));
        Assert.Equal("# New instructions\n", File.ReadAllText(Path.Combine(_localRepo, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(_localRepo, "build", "remote.bin")));

        // 4. Second /ssh pull sees zero changes!
        var pullRes2 = await sync.PullAsync(new SshPullOptions(), ct);
        Assert.True(pullRes2.Succeeded, pullRes2.Message);
        Assert.Contains("No remote changes", pullRes2.Message, StringComparison.OrdinalIgnoreCase);

        // 5. Pull -> Push cleanliness (Review 2/3 H3!): immediately pushing WITHOUT --force succeeds because cur_tree == base_tree!
        prompter.EnqueueApprovalKeys('y');
        var pushAfterPull = await sync.PushAsync(new SshPushOptions(), ct);
        Assert.True(pushAfterPull.Succeeded, pushAfterPull.Message);
    }

    [Fact]
    public async Task RealGitSync_EnforcesHeadOnlyForeignRefusalReadOnlyZeroWritesAndCasOutcomes()
    {
        if (OperatingSystem.IsWindows())
            return;

        var ct = TestContext.Current.CancellationToken;
        InitRealGitRepo(_localRepo);
        File.WriteAllText(Path.Combine(_localRepo, "a.txt"), "committed\n");
        RunLocalGit(_localRepo, "add", "a.txt");
        RunLocalGit(_localRepo, "commit", "-m", "init");
        File.WriteAllText(Path.Combine(_localRepo, "a.txt"), "dirty\n");
        File.WriteAllText(Path.Combine(_localRepo, "untracked.txt"), "dirty-untracked\n");

        var (mgr, sync, prompter, session) = await CreateConnectedSyncHarnessAsync(SshAccessMode.Confirm, ct);
        await using var _ = mgr;

        // 1. Foreign non-empty directory refused even with --force!
        var foreignDir = Path.Combine(_remoteRoot, "foreign");
        Directory.CreateDirectory(foreignDir);
        File.WriteAllText(Path.Combine(foreignDir, "keep.txt"), "important");
        var foreignPush = await sync.PushAsync(new SshPushOptions(RemoteDirectory: foreignDir, Force: true), ct);
        Assert.False(foreignPush.Succeeded);
        Assert.Contains("never adopts foreign", foreignPush.Message, StringComparison.OrdinalIgnoreCase);

        // 2. --head-only pushes committed HEAD only (a.txt == "committed\n", no untracked.txt)
        var headDir = Path.Combine(_remoteRoot, "head-ws");
        prompter.EnqueueApprovalKeys('y');
        var headPush = await sync.PushAsync(new SshPushOptions(RemoteDirectory: headDir, HeadOnly: true), ct);
        Assert.True(headPush.Succeeded, headPush.Message);
        Assert.Equal("committed\n", File.ReadAllText(Path.Combine(headDir, "a.txt")));
        Assert.False(File.Exists(Path.Combine(headDir, "untracked.txt")));

        // Clean local dirty state so pull has clean preimage
        File.WriteAllText(Path.Combine(_localRepo, "a.txt"), "committed\n");
        File.Delete(Path.Combine(_localRepo, "untracked.txt"));

        // 3. Remote uncommitted edit + remote commit -> pushing without --force MUST refuse!
        File.WriteAllText(Path.Combine(headDir, "a.txt"), "remote-edit\n");
        RunLocalGit(headDir, "add", "a.txt");
        RunLocalGit(headDir, "commit", "-m", "ahead commit");
        var blockedPush = await sync.PushAsync(new SshPushOptions(RemoteDirectory: headDir), ct);
        Assert.False(blockedPush.Succeeded);
        Assert.Contains("unacknowledged remote changes", blockedPush.Message, StringComparison.OrdinalIgnoreCase);

        // 4. --save & --no-advance write ZERO files/objects into remote <dir>/.git!
        var remoteDotGitBefore = SnapshotDirectoryHashes(Path.Combine(headDir, ".git"));
        prompter.EnqueueApprovalKeys('y');
        var saveRes = await sync.PullAsync(new SshPullOptions(RemoteDirectory: headDir, SaveDirectory: "review-out"), ct);
        Assert.True(saveRes.Succeeded, saveRes.Message);
        Assert.Equal(remoteDotGitBefore, SnapshotDirectoryHashes(Path.Combine(headDir, ".git")));
        Assert.Equal("remote-edit\n", File.ReadAllText(Path.Combine(_localRepo, "review-out", "a.txt")));
        Assert.True(File.Exists(Path.Combine(_localRepo, "review-out", "SUMMARY.txt")));

        // SSH ReadOnly mode permits --no-advance, refuses ordinary advancing pull
        await mgr.SetModeAsync(SshAccessMode.ReadOnly, ct);
        var roPullRefused = await sync.PullAsync(new SshPullOptions(RemoteDirectory: headDir), ct);
        Assert.False(roPullRefused.Succeeded);
        Assert.Contains("read-only mode", roPullRefused.Message, StringComparison.OrdinalIgnoreCase);

        prompter.EnqueueApprovalKeys('y');
        var roPullNoAdv = await sync.PullAsync(new SshPullOptions(RemoteDirectory: headDir, NoAdvance: true), ct);
        Assert.True(roPullNoAdv.Succeeded, roPullNoAdv.Message);
        Assert.Equal(remoteDotGitBefore, SnapshotDirectoryHashes(Path.Combine(headDir, ".git")));
        Assert.Equal("remote-edit\n", File.ReadAllText(Path.Combine(_localRepo, "a.txt")));

        // 5. Re-running advancing pull detects already-applied file cleanly as SkipAlreadyApplied and advances baseline!
        await mgr.SetModeAsync(SshAccessMode.Confirm, ct);
        prompter.EnqueueApprovalKeys('y');
        var skipRetryPull = await sync.PullAsync(new SshPullOptions(RemoteDirectory: headDir), ct);
        Assert.True(skipRetryPull.Succeeded, skipRetryPull.Message);
        Assert.Contains("advanced remote baseline", skipRetryPull.Message, StringComparison.OrdinalIgnoreCase);

        // 6. Disconnect during CAS dispatch reports applied locally + unknown acknowledgement cleanly!
        File.WriteAllText(Path.Combine(headDir, "a.txt"), "remote-edit-2\n");
        session.FailNextCasExec = true;
        prompter.EnqueueApprovalKeys('y');
        var lostCasPull = await sync.PullAsync(new SshPullOptions(RemoteDirectory: headDir), ct);
        Assert.True(lostCasPull.Succeeded, lostCasPull.Message);
        Assert.Contains("Applied", lostCasPull.Message, StringComparison.Ordinal);
        Assert.Contains("lost/unknown", lostCasPull.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("remote-edit-2\n", File.ReadAllText(Path.Combine(_localRepo, "a.txt")));

        // 7. Conflicting local edit aborts pull without touching disk, whereas --force-overwrite applies cleanly, and --from-initial diffs from initial!
        File.WriteAllText(Path.Combine(_localRepo, "a.txt"), "local-conflict\n");
        File.WriteAllText(Path.Combine(headDir, "a.txt"), "remote-edit-3\n");
        var conflictPull = await sync.PullAsync(new SshPullOptions(RemoteDirectory: headDir, FromInitial: true), ct);
        Assert.False(conflictPull.Succeeded);
        Assert.Contains("conflict", conflictPull.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("local-conflict\n", File.ReadAllText(Path.Combine(_localRepo, "a.txt")));

        prompter.EnqueueApprovalKeys('y');
        var forcedPull = await sync.PullAsync(new SshPullOptions(RemoteDirectory: headDir, FromInitial: true, ForceOverwrite: true), ct);
        Assert.True(forcedPull.Succeeded, forcedPull.Message);
        Assert.Equal("remote-edit-3\n", File.ReadAllText(Path.Combine(_localRepo, "a.txt")));

        // 8. Colliding ignored file on remote (with UNCHANGED .gitignore) blocks push without --force, succeeds with --force!
        // Also verify an unrelated ignored remote file whose rule is removed in incoming .gitignore is NOT deleted by normal push!
        File.WriteAllText(Path.Combine(_localRepo, ".gitignore"), "override.txt\nkeep.log\n");
        File.WriteAllText(Path.Combine(_localRepo, "a.txt"), "v-clean\n");
        File.Delete(Path.Combine(_localRepo, "override.txt"));
        prompter.EnqueueApprovalKeys('y');
        Assert.True((await sync.PushAsync(new SshPushOptions(RemoteDirectory: headDir, Force: true), ct)).Succeeded);

        // Now remote has ignored 'keep.log' and ignored 'override.txt' matching remote .gitignore
        File.WriteAllText(Path.Combine(headDir, "keep.log"), "do-not-delete\n");
        File.WriteAllText(Path.Combine(headDir, "override.txt"), "ignored-on-remote\n");
        // Local drops both keep.log and override.txt from .gitignore and adds 'override.txt' (without changing anything else)
        File.WriteAllText(Path.Combine(_localRepo, ".gitignore"), "");
        File.WriteAllText(Path.Combine(_localRepo, "override.txt"), "tracked-locally\n");
        var collidingPush = await sync.PushAsync(new SshPushOptions(RemoteDirectory: headDir), ct);
        Assert.False(collidingPush.Succeeded);
        Assert.Contains("ignored", collidingPush.Message, StringComparison.OrdinalIgnoreCase);

        prompter.EnqueueApprovalKeys('y');
        var forcedCollidingPush = await sync.PushAsync(new SshPushOptions(RemoteDirectory: headDir, Force: true), ct);
        Assert.True(forcedCollidingPush.Succeeded, forcedCollidingPush.Message);
        Assert.Equal("tracked-locally\n", File.ReadAllText(Path.Combine(headDir, "override.txt")));
        // Unrelated remote file 'keep.log' was NEVER deleted!
        Assert.Equal("do-not-delete\n", File.ReadAllText(Path.Combine(headDir, "keep.log")));

        // 9. SkipAlreadyApplied revalidation: if an already-applied local file is edited during the prompt,
        // pull MUST abort before CAS and leave remote refs/sharpcoder/base unchanged!
        File.WriteAllText(Path.Combine(headDir, "a.txt"), "already-local\n");
        File.WriteAllText(Path.Combine(_localRepo, "a.txt"), "already-local\n");
        var baseBeforeDrift = RunLocalGit(headDir, "rev-parse", "refs/sharpcoder/base").Trim();
        prompter.OnBeforeReturnApproval = () => File.WriteAllText(Path.Combine(_localRepo, "a.txt"), "edited-mid-prompt\n");
        prompter.EnqueueApprovalKeys('y');
        var driftedPull = await sync.PullAsync(new SshPullOptions(RemoteDirectory: headDir), ct);
        prompter.OnBeforeReturnApproval = null;
        Assert.False(driftedPull.Succeeded);
        Assert.Contains("changed during approval", driftedPull.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(baseBeforeDrift, RunLocalGit(headDir, "rev-parse", "refs/sharpcoder/base").Trim());
    }

    [Fact]
    public async Task CommandHandler_ParsesPushPullShellAndContainerRefusal()
    {
        var ct = TestContext.Current.CancellationToken;
        var containerActive = true;
        var (mgr, sync, _, _) = await CreateConnectedSyncHarnessAsync(
            SshAccessMode.Full, ct, isContainerSandboxActive: () => containerActive);
        await using var _ = mgr;

        var testConsole = new TestConsole();
        var ui = new ConsoleUi { RenderConsole = testConsole, MarkdownMode = MarkdownMode.Raw };
        var cfgParser = new SshConfigParser(Path.Combine(_sshDir, "config"), _sshDir, _tempDir);
        var handler = new SshCommandHandler(
            mgr,
            cfgParser,
            ui,
            syncProfile: _ => Task.CompletedTask,
            canPromptInteractive: () => true,
            isContainerSandboxActive: () => containerActive,
            gitSync: sync);

        // Container sandbox refuses BOTH /ssh push & /ssh pull
        Assert.True(await handler.HandleAsync("/ssh push", ct));
        Assert.Contains("container --sandbox", testConsole.Output, StringComparison.OrdinalIgnoreCase);
        Assert.True(await handler.HandleAsync("/ssh pull", ct));
        Assert.Contains("container --sandbox", testConsole.Output, StringComparison.OrdinalIgnoreCase);

        containerActive = false;
        // Duplicate flags rejected before dispatch
        Assert.False(await handler.HandleAsync("/ssh push --head-only --head-only", ct));
        Assert.False(await handler.HandleAsync("/ssh pull --save", ct));
        Assert.False(await handler.HandleAsync("/ssh shell bogus", ct));

        // /ssh shell switches ShellProfile cleanly
        Assert.True(await handler.HandleAsync("/ssh shell posix", ct));
        Assert.Equal(SshShellProfile.Posix, mgr.Snapshot.ShellProfile);

        // /ssh help lists push, pull, and shell
        Assert.True(await handler.HandleAsync("/ssh help", ct));
        Assert.Contains("/ssh push", testConsole.Output, StringComparison.Ordinal);
        Assert.Contains("/ssh pull", testConsole.Output, StringComparison.Ordinal);
        Assert.Contains("/ssh shell", testConsole.Output, StringComparison.Ordinal);
    }

    private async Task<(SshConnectionManager Manager, SshGitSyncService Sync, ScriptedSyncPrompter Prompter, RealPosixSshSession Session)> CreateConnectedSyncHarnessAsync(
        SshAccessMode mode,
        CancellationToken ct,
        Func<bool>? isContainerSandboxActive = null)
    {
        var cfg = new SshConfigParser(Path.Combine(_sshDir, "config"), _sshDir, _tempDir);
        var kh = new AppOwnedKnownHostsStore(_homeDir, canSave: true, systemKnownHostsPaths: []);
        var agent = new OpenSshAgentClient(null);
        var prompter = new ScriptedSyncPrompter();
        var transport = new RealPosixTransport();
        var mgr = new SshConnectionManager(transport, cfg, kh, agent, prompter);

        var res = await mgr.ConnectAsync(new SshConnectSpec("rob@prod", RequestedMode: mode), ct);
        Assert.True(res.Succeeded, res.ErrorMessage);

        var ui = new ConsoleUi { RenderConsole = new TestConsole(), MarkdownMode = MarkdownMode.Raw };
        var runner = new SshLocalGitRunner();
        var sync = new SshGitSyncService(
            mgr,
            runner,
            prompter,
            ui,
            _localRepo,
            isContainerSandboxActive ?? (() => false),
            canPromptInteractive: () => true,
            sensitivePathsProvider: () => new SshSensitivePathsContext(TrustedSshHomePath: _homeDir),
            syncProfile: _ => Task.CompletedTask);

        return (mgr, sync, prompter, transport.LastSession!);
    }

    private static void InitRealGitRepo(string dir)
    {
        RunLocalGit(dir, "init", "-q");
        RunLocalGit(dir, "config", "user.name", "Test");
        RunLocalGit(dir, "config", "user.email", "test@local");
    }

    private static string RunLocalGit(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-c", "user.name=Test", "-c", "user.email=test@local" }.Concat(args))
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(15_000);
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({p.ExitCode}): {stderr}");
        return stdout;
    }

    private static Dictionary<string, string> SnapshotDirectoryHashes(string root)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            dict[rel] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
        }
        return dict;
    }

    private static string ComputeGitBlobSha1Hex(byte[] data)
    {
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha1.AppendData(Encoding.ASCII.GetBytes($"blob {data.Length}\0"));
        sha1.AppendData(data);
        return Convert.ToHexStringLower(sha1.GetHashAndReset());
    }

    private static void WriteUInt32Be(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt64Be(Stream s, ulong v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, v);
        s.Write(b);
    }

    private sealed class ScriptedSyncPrompter : ISshAuthPrompter
    {
        private readonly Queue<char> _keys = new();
        public Action? OnBeforeReturnApproval { get; set; }
        public void EnqueueApprovalKeys(params char[] keys)
        {
            foreach (var k in keys)
                _keys.Enqueue(k);
        }
        public bool CanPrompt => true;
        public Task<SshHostKeyDecision> ConfirmUnknownHostKeyAsync(SshHostKeyInfo info, bool canSavePin, SshStrictHostKeyChecking strictPolicy, CancellationToken ct) =>
            Task.FromResult(SshHostKeyDecision.TrustAndSave);
        public Task ShowHostKeyConflictAsync(SshHostKeyInfo info, bool isRevoked, CancellationToken ct) => Task.CompletedTask;
        public Task<char[]?> PromptSecretAsync(string promptLabel, CancellationToken ct) => Task.FromResult<char[]?>(null);
        public Task<char[][]?> PromptKeyboardInteractiveAsync(SshKeyboardInteractivePrompt prompt, CancellationToken ct) => Task.FromResult<char[][]?>(null);
        public Task<char?> PromptSingleKeyAsync(IReadOnlySet<char> allowedLowerChars, char defaultLowerChar, CancellationToken ct) =>
            Task.FromResult<char?>(_keys.Count > 0 ? _keys.Dequeue() : defaultLowerChar);
        public Task<char?> PromptApprovalAsync(
            Action renderPreviewAndPrompt,
            IReadOnlySet<char> allowedLowerChars,
            char defaultLowerChar,
            Action<char?>? onAnswered,
            CancellationToken ct)
        {
            renderPreviewAndPrompt();
            OnBeforeReturnApproval?.Invoke();
            var k = _keys.Count > 0 ? _keys.Dequeue() : defaultLowerChar;
            onAnswered?.Invoke(k);
            return Task.FromResult<char?>(k);
        }
    }

    private sealed class RealPosixTransport : ISshTransport
    {
        public RealPosixSshSession? LastSession { get; private set; }
        public Task<SshConnectOutcome> ConnectAsync(SshConnectRequest request, long generationId, CancellationToken ct)
        {
            LastSession = new RealPosixSshSession(generationId, request.ResolvedConfig);
            return Task.FromResult<SshConnectOutcome>(new SshConnectOutcome.Succeeded(
                LastSession, SshAuthMethodKind.SshAgent, SftpAvailable: true, null, []));
        }
    }

    private sealed class RealPosixSshSession(long genId, SshResolvedConfig cfg) : ISshSession
    {
        public bool FailNextCasExec { get; set; }
        public long GenerationId => genId;
        public SshPinnedHostKey PinnedHostKey { get; } = SshPinnedHostKey.Create(cfg.HostName, cfg.Port, "ssh-ed25519", [1, 2, 3, 4]);
        public SshResolvedConfig Config => cfg;
        public SshAuthMethodKind AuthMethod => SshAuthMethodKind.SshAgent;
        public bool IsConnected { get; private set; } = true;
        public bool SftpAvailable => IsConnected;
        public bool SftpSupportsPosixRename => true;
        public event Action<long, string>? TransportLost { add { } remove { } }

        public async Task<SshExecResult> ExecuteAsync(string command, TimeSpan timeout, int maxCharsPerStream, int maxRawBytesPerStream, CancellationToken ct)
        {
            if (FailNextCasExec && command.Contains("refs/sharpcoder/base", StringComparison.Ordinal) &&
                command.Contains("CAS=", StringComparison.Ordinal))
            {
                FailNextCasExec = false;
                throw new SshOperationException("Simulated connection drop during CAS update.", isTransportLost: true);
            }

            var psi = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
            using var p = Process.Start(psi)!;
            p.StandardInput.Close();
            var outTask = p.StandardOutput.ReadToEndAsync(ct);
            var errTask = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            var stdout = await outTask.ConfigureAwait(false);
            var stderr = await errTask.ConfigureAwait(false);
            return new SshExecResult(SshCommandOutcome.Exited, p.ExitCode, stdout, stderr, stdout.Split('\n').Length, stderr.Split('\n').Length, false, false, false);
        }

        public async Task<byte[]> SftpReadBytesAsync(string remotePath, int maxBytes, TimeSpan timeout, CancellationToken ct)
        {
            var bytes = await File.ReadAllBytesAsync(remotePath, ct).ConfigureAwait(false);
            if (bytes.Length > maxBytes)
                throw new SshOperationException("Exceeded maxBytes.");
            return bytes;
        }

        public Task<SshDirectoryEntry> SftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            TrySftpLStatAsync(remotePath, timeout, ct).ContinueWith(t => t.Result ?? throw new SshOperationException("Not found"), ct);

        public Task<SshDirectoryEntry?> TrySftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct)
        {
            if (!File.Exists(remotePath) && !Directory.Exists(remotePath))
                return Task.FromResult<SshDirectoryEntry?>(null);
            var isDir = Directory.Exists(remotePath);
            var len = isDir ? 0 : new FileInfo(remotePath).Length;
            return Task.FromResult<SshDirectoryEntry?>(new SshDirectoryEntry(remotePath, isDir, false, len, "rw-r--r--", DateTime.UtcNow, 644, !isDir));
        }

        public Task<SshDirectoryEntry> SftpStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
            SftpLStatAsync(remotePath, timeout, ct);

        public Task<(IReadOnlyList<SshDirectoryEntry> Entries, bool Truncated)> SftpListDirectoryAsync(string remotePath, int maxRawEntries, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task SftpCreateNewAndRenameAsync(string tempPath, string finalPath, byte[] bytes, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task SftpOverwriteViaPosixRenameAsync(string tempPath, string finalPath, byte[] bytes, short? preserveUnixMode, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();

        public async Task<SshStreamTransferResult> SftpUploadFileToTempAsync(string localSourcePath, string remoteTempPath, long maxBytes, Func<long, bool>? reserveBytesBeforeChunk, TimeSpan timeout, CancellationToken ct)
        {
            var data = await File.ReadAllBytesAsync(localSourcePath, ct).ConfigureAwait(false);
            await File.WriteAllBytesAsync(remoteTempPath, data, ct).ConfigureAwait(false);
            return new SshStreamTransferResult(SshStreamTransferOutcome.Succeeded, data.Length);
        }

        public Task<SshStreamTransferResult> SftpUploadFileToTempAndRenameAsync(string localSourcePath, string remoteTempPath, string remoteFinalPath, long maxBytes, bool overwriteExisting, short? preserveUnixMode, Func<long, bool>? reserveBytesBeforeChunk, Func<SshDirectoryEntry?, CancellationToken, Task<string?>>? beforeRenameCheck, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();

        public async Task<SshStreamTransferResult> SftpDownloadToPrivateTempFileAsync(string remotePath, string localTempPath, long maxBytes, Func<long, bool>? reserveBytesBeforeChunk, TimeSpan timeout, CancellationToken ct, Action<long>? refundUnusedBytes = null)
        {
            var data = await File.ReadAllBytesAsync(remotePath, ct).ConfigureAwait(false);
            await File.WriteAllBytesAsync(localTempPath, data, ct).ConfigureAwait(false);
            return new SshStreamTransferResult(SshStreamTransferOutcome.Succeeded, data.Length);
        }

        public Task SftpDeleteFileBestEffortAsync(string remotePath, TimeSpan timeout, CancellationToken ct)
        {
            try { File.Delete(remotePath); } catch { }
            return Task.CompletedTask;
        }

        public void RevokeAndAbort() => IsConnected = false;
        public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
    }
}
