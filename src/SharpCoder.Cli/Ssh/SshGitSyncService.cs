using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Spectre.Console;

namespace SharpCoder.Cli;

internal sealed record SshPushOptions(
    string? RemoteDirectory = null,
    bool HeadOnly = false,
    bool Force = false);

internal sealed record SshPullOptions(
    string? RemoteDirectory = null,
    bool FromInitial = false,
    bool NoAdvance = false,
    bool ForceOverwrite = false,
    string? SaveDirectory = null);

internal sealed record SshSyncCommandResult(
    bool Succeeded,
    string Message,
    bool WasCancelled = false);

/// <summary>
/// Orchestrates human-only Git-native workspace sync (<c>/ssh push</c> and <c>/ssh pull</c>)
/// without ever writing to the user's local <c>.git/</c> directory.
/// </summary>
internal sealed class SshGitSyncService
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private const string SyncBeginPrefix = "SHARPCODER_SYNC_BEGIN ";
    private const string SyncEndPrefix = "SHARPCODER_SYNC_END ";
    private const int RemoteExecMaxChars = 256 * 1024;
    private const int RemoteExecMaxRawBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan RemoteCommandTimeout = TimeSpan.FromSeconds(120);

    private readonly SshConnectionManager _sshManager;
    private readonly ISshLocalGitRunner _localGit;
    private readonly ISshAuthPrompter _prompter;
    private readonly ConsoleUi _ui;
    private readonly string _workDirectory;
    private readonly Func<bool> _isContainerSandboxActive;
    private readonly Func<bool> _canPromptInteractive;
    private readonly Func<SshSensitivePathsContext?>? _sensitivePathsProvider;
    private readonly Func<CancellationToken, Task> _syncProfile;
    private readonly Func<string, string, string?, string?, CancellationToken, Task>? _recordEvent;

    public SshGitSyncService(
        SshConnectionManager sshManager,
        ISshLocalGitRunner localGit,
        ISshAuthPrompter prompter,
        ConsoleUi ui,
        string workDirectory,
        Func<bool> isContainerSandboxActive,
        Func<bool> canPromptInteractive,
        Func<SshSensitivePathsContext?>? sensitivePathsProvider,
        Func<CancellationToken, Task> syncProfile,
        Func<string, string, string?, string?, CancellationToken, Task>? recordEvent = null)
    {
        _sshManager = sshManager ?? throw new ArgumentNullException(nameof(sshManager));
        _localGit = localGit ?? throw new ArgumentNullException(nameof(localGit));
        _prompter = prompter ?? throw new ArgumentNullException(nameof(prompter));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _workDirectory = workDirectory ?? throw new ArgumentNullException(nameof(workDirectory));
        _isContainerSandboxActive = isContainerSandboxActive ?? (() => false);
        _canPromptInteractive = canPromptInteractive ?? (() => false);
        _sensitivePathsProvider = sensitivePathsProvider;
        _syncProfile = syncProfile ?? throw new ArgumentNullException(nameof(syncProfile));
        _recordEvent = recordEvent;
    }

    public async Task<SshSyncCommandResult> PushAsync(SshPushOptions opts, CancellationToken ct)
    {
        if (_isContainerSandboxActive())
            return Fail("Refusing /ssh push while container --sandbox is active.");
        if (!_canPromptInteractive() || !_prompter.CanPrompt)
            return Fail("/ssh push requires an interactive terminal for confirmation.");

        var snapshot = _sshManager.Snapshot;
        if (snapshot.State != SshConnectionState.Connected || snapshot.Generation is not { } gen || gen.IsRevoked)
            return Fail("Not connected to an SSH host.");
        if (snapshot.GlobalReadOnly || snapshot.EffectiveMode == SshAccessMode.ReadOnly)
            return Fail("/ssh push is disabled in SSH read-only mode (and under global --read-only).");
        if (!gen.Session.SftpAvailable)
            return Fail("/ssh push requires an active companion SFTP session.");

        if (!string.IsNullOrWhiteSpace(opts.RemoteDirectory) &&
            (opts.RemoteDirectory.Contains('\0', StringComparison.Ordinal) || TerminalSanitizer.ContainsControlOrBidi(opts.RemoteDirectory)))
        {
            return Fail("Remote target directory contains disallowed control or invisible characters.");
        }

        CancellationToken genToken;
        try { genToken = gen.GenerationCts.Token; }
        catch (ObjectDisposedException) { return Fail("SSH connection generation was revoked."); }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, genToken);
        var opCt = linkedCts.Token;

        // 1. Bounded read-only local repository audit & inventory build
        if (!_localGit.AuditLocalGitRepository(_workDirectory, out var auditErr))
            return Fail(auditErr ?? "Local Git repository audit failed.");

        var topRes = await _localGit.RunBytesAsync(_workDirectory, ["rev-parse", "--show-toplevel"], ct: opCt).ConfigureAwait(false);
        if (topRes.ExecutableNotFound)
            return Fail("Executable 'git' was not found in pre-dotenv PATH.");
        if (topRes.ExitCode != 0 || topRes.StdoutCapped)
            return Fail($"Local git rev-parse failed: {topRes.StderrText}");

        var repoTopLevel = ResolvePhysicalDirectoryPath(StrictUtf8.GetString(topRes.StdoutBytes).Trim());
        var canonicalWorkDir = ResolvePhysicalDirectoryPath(_workDirectory);
        var pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(repoTopLevel, canonicalWorkDir, pathCmp))
        {
            return Fail($"Working directory must match the Git repository root ('{repoTopLevel}') for /ssh push.");
        }

        var headRes = await _localGit.RunBytesAsync(_workDirectory, ["rev-parse", "--verify", "HEAD"], ct: opCt).ConfigureAwait(false);
        if (headRes.StdoutCapped)
            return Fail("Local git rev-parse HEAD exceeded output cap.");
        var headSha = headRes.ExitCode == 0 ? StrictUtf8.GetString(headRes.StdoutBytes).Trim() : null;
        if (opts.HeadOnly && string.IsNullOrEmpty(headSha))
            return Fail("Repository has no commits (unborn HEAD); omit --head-only to push working-tree files.");

        var rootCommitsRes = await _localGit.RunBytesAsync(_workDirectory, ["rev-list", "--max-parents=0", "HEAD"], ct: opCt).ConfigureAwait(false);
        if (rootCommitsRes.StdoutCapped)
            return Fail("Local git rev-list exceeded output cap.");
        var rootCommitFingerprint = rootCommitsRes.ExitCode == 0
            ? StrictUtf8.GetString(rootCommitsRes.StdoutBytes).Trim()
            : "unborn";
        var localRepoBinding = ComputeSha256Hex($"{canonicalWorkDir}\0{rootCommitFingerprint}");

        var sensitiveCtx = _sensitivePathsProvider?.Invoke();
        var (entries, excludedSamples, excludedCount, inventoryErr) = await CollectPushInventoryAsync(
            canonicalWorkDir, opts.HeadOnly, sensitiveCtx, opCt).ConfigureAwait(false);
        if (inventoryErr is not null)
            return Fail(inventoryErr);

        if (entries.Count == 0 && excludedCount == 0 && string.IsNullOrEmpty(headSha))
            return Fail("Nothing to push: repository has no commits and zero eligible files.");

        var tempFastImport = Path.Combine(Path.GetTempPath(), $"sc-push-{Guid.NewGuid():N}.fi");
        SshFastImportBuildResult built;
        try
        {
            built = await SshSyncWireFormat.WriteFastImportAndComputeTreeOidAsync(entries, tempFastImport, opCt).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try { File.Delete(tempFastImport); } catch { }
            return Fail($"Failed building push snapshot: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 240)}");
        }

        var remoteTempFi = $"/tmp/.sharpcoder-push-{Guid.NewGuid():N}.fi";
        try
        {
            // 2. Resolve target remote directory (Q2)
            var repoFolderName = SanitizeRepoSlug(Path.GetFileName(canonicalWorkDir));
            var requestedTarget = !string.IsNullOrWhiteSpace(opts.RemoteDirectory)
                ? opts.RemoteDirectory.Trim()
                : !string.IsNullOrWhiteSpace(snapshot.RemoteWorkDirectory)
                    ? snapshot.RemoteWorkDirectory
                    : $"/tmp/sharpcoder-{repoFolderName}-{localRepoBinding[..8]}";

            if (requestedTarget.IndexOfAny(['\0', '\r', '\n']) >= 0)
                return Fail("Remote target directory contains invalid newline or NUL characters.");

            // 3. Probe remote git + SFTP/POSIX namespace + existing workspace state
            var probe = await ProbeRemoteForPushAsync(gen.Session, requestedTarget, localRepoBinding, entries, opCt).ConfigureAwait(false);
            if (!probe.Ok)
                return Fail(probe.Error ?? "Remote pre-flight check failed.");

            if (probe.Kind == RemoteTargetKind.NonEmptyForeign)
                return Fail($"Refusing /ssh push: remote directory '{TerminalSanitizer.SanitizeSingleLine(probe.CanonicalRemoteDir!, 140)}' is non-empty and not a SharpCoder-managed workspace (--force never adopts foreign directories).");

            if (probe.Kind == RemoteTargetKind.SharpCoderWorkspace)
            {
                if (!opts.Force && !probe.BindingMatches)
                    return Fail("Remote SharpCoder workspace belongs to a different local repository; pass --force to replace it.");

                if (!opts.Force && (probe.HasUnacknowledgedChanges || probe.CollidingIgnoredCount > 0))
                {
                    var reasons = new List<string>();
                    if (probe.HasUnacknowledgedChanges)
                        reasons.Add("unacknowledged remote changes relative to refs/sharpcoder/base");
                    if (probe.CollidingIgnoredCount > 0)
                        reasons.Add($"{probe.CollidingIgnoredCount} ignored file(s) would be overwritten");
                    return Fail($"Refusing /ssh push: remote workspace has {string.Join(" and ", reasons)}. Run /ssh pull first or pass --force.");
                }
            }

            // 4. Foreground human confirmation
            RemotePushProbe? probeRef = probe;
            try
            {
                var approved = await PromptPushApprovalAsync(
                    gen.DisplayTarget,
                    probe.CanonicalRemoteDir!,
                    opts,
                    built,
                    excludedCount,
                    excludedSamples,
                    probe,
                    opCt).ConfigureAwait(false);
                if (!approved)
                    return Fail("Cancelled /ssh push.");

                // 5. Upload fast-import stream & materialize on remote
                var uploadRes = await gen.Session.SftpUploadFileToTempAsync(
                    tempFastImport,
                    remoteTempFi,
                    SshSyncWireFormat.MaxPushFastImportBytes,
                    reserveBytesBeforeChunk: null,
                    RemoteCommandTimeout,
                    opCt).ConfigureAwait(false);
                if (uploadRes.Outcome != SshStreamTransferOutcome.Succeeded)
                    return Fail(uploadRes.Diagnostic ?? "Failed uploading sync snapshot to remote host.");

                var workspaceId = probe.Kind == RemoteTargetKind.SharpCoderWorkspace && !string.IsNullOrEmpty(probe.WorkspaceId)
                    ? probe.WorkspaceId!
                    : Guid.NewGuid().ToString("N");

                var materialize = await MaterializeRemotePushAsync(
                    gen.Session,
                    probe,
                    remoteTempFi,
                    built.ExpectedTreeOid,
                    workspaceId,
                    localRepoBinding,
                    repoFolderName,
                    opCt).ConfigureAwait(false);

                if (!materialize.Ok)
                    return Fail(materialize.Error ?? "Remote workspace materialization failed.");

                var synced = new SshSyncedWorkspace(
                    canonicalWorkDir,
                    probe.CanonicalRemoteDir!,
                    workspaceId,
                    materialize.BaseCommitSha!,
                    DateTimeOffset.UtcNow,
                    IncludedDirtyChanges: !opts.HeadOnly);

                var published = _sshManager.TrySetWorkDirectoryAndSyncState(
                    gen.GenerationId,
                    snapshot.ProfileRevision,
                    probe.CanonicalRemoteDir!,
                    verified: true,
                    synced);

                if (!published)
                {
                    return Fail(
                        $"Remote workspace pushed to '{probe.CanonicalRemoteDir}', but the active SSH connection or profile changed before updating local state.");
                }

                // Complete housekeeping non-cancellably (matching /ssh workdir).
                await _syncProfile(CancellationToken.None).ConfigureAwait(false);
                if (_recordEvent is not null)
                {
                    var detail = $"dir={TerminalSanitizer.SanitizeSingleLine(probe.CanonicalRemoteDir, 120)}; files={built.FileCount}; tree={built.ExpectedTreeOid[..12]}";
                    await _recordEvent("ssh_sync_pushed", gen.DisplayTarget, detail, opts.HeadOnly ? "head-only" : "working-tree", CancellationToken.None)
                        .ConfigureAwait(false);
                }

                var tip = snapshot.ShellProfile == SshShellProfile.None
                    ? "\nTip: SFTP tools now default to this directory; run `/ssh shell posix` if you also want `ssh_exec` to start there."
                    : string.Empty;
                return new SshSyncCommandResult(
                    true,
                    $"Pushed {built.FileCount:n0} files ({built.TotalSourceBytes:n0} bytes, tree {built.ExpectedTreeOid[..12]}) to '{probe.CanonicalRemoteDir}' and updated /ssh workdir.{tip}");
            }
            finally
            {
                if (probeRef?.RemotePathsFile is { } pf)
                    try { await gen.Session.SftpDeleteFileBestEffortAsync(pf, TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }
        catch (OperationCanceledException) when (genToken.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Fail("SSH connection dropped during /ssh push.");
        }
        catch (OperationCanceledException)
        {
            return new SshSyncCommandResult(false, "Cancelled /ssh push.", WasCancelled: true);
        }
        catch (SshOperationException ex)
        {
            return Fail(ex.Message);
        }
        finally
        {
            try { File.Delete(tempFastImport); } catch { }
            try { await gen.Session.SftpDeleteFileBestEffortAsync(remoteTempFi, TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false); } catch { }
        }
    }

    public async Task<SshSyncCommandResult> PullAsync(SshPullOptions opts, CancellationToken ct)
    {
        if (_isContainerSandboxActive())
            return Fail("Refusing /ssh pull while container --sandbox is active.");
        if (!_canPromptInteractive() || !_prompter.CanPrompt)
            return Fail("/ssh pull requires an interactive terminal for confirmation.");

        var snapshot = _sshManager.Snapshot;
        if (snapshot.State != SshConnectionState.Connected || snapshot.Generation is not { } gen || gen.IsRevoked)
            return Fail("Not connected to an SSH host.");
        if (snapshot.GlobalReadOnly)
            return Fail("/ssh pull is disabled under global --read-only because it writes files locally.");
        if (!gen.Session.SftpAvailable)
            return Fail("/ssh pull requires an active companion SFTP session.");

        var isReadOnlyRemoteOp = opts.NoAdvance || !string.IsNullOrWhiteSpace(opts.SaveDirectory);
        if (!isReadOnlyRemoteOp && snapshot.EffectiveMode == SshAccessMode.ReadOnly)
            return Fail("/ssh pull advances the remote baseline and is disabled in SSH read-only mode (use --no-advance or --save <dir>).");

        if (!string.IsNullOrWhiteSpace(opts.RemoteDirectory) &&
            (opts.RemoteDirectory.Contains('\0', StringComparison.Ordinal) || TerminalSanitizer.ContainsControlOrBidi(opts.RemoteDirectory)))
        {
            return Fail("Remote target directory contains disallowed control or invisible characters.");
        }

        CancellationToken genToken;
        try { genToken = gen.GenerationCts.Token; }
        catch (ObjectDisposedException) { return Fail("SSH connection generation was revoked."); }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, genToken);
        var opCt = linkedCts.Token;

        // 1. Local Git repository verification (read-only)
        if (!_localGit.AuditLocalGitRepository(_workDirectory, out var auditErr))
            return Fail(auditErr ?? "Local Git repository audit failed.");

        var topRes = await _localGit.RunBytesAsync(_workDirectory, ["rev-parse", "--show-toplevel"], ct: opCt).ConfigureAwait(false);
        if (topRes.ExecutableNotFound)
            return Fail("Executable 'git' was not found in pre-dotenv PATH.");
        if (topRes.ExitCode != 0 || topRes.StdoutCapped)
            return Fail($"Local git rev-parse failed: {topRes.StderrText}");

        var repoTopLevel = ResolvePhysicalDirectoryPath(StrictUtf8.GetString(topRes.StdoutBytes).Trim());
        var canonicalWorkDir = ResolvePhysicalDirectoryPath(_workDirectory);
        var pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(repoTopLevel, canonicalWorkDir, pathCmp))
            return Fail($"Working directory must match the Git repository root ('{repoTopLevel}') for /ssh pull.");

        var headRes = await _localGit.RunBytesAsync(_workDirectory, ["rev-parse", "--verify", "HEAD"], ct: opCt).ConfigureAwait(false);
        if (headRes.StdoutCapped)
            return Fail("Local git rev-parse HEAD exceeded output cap.");
        var rootCommitsRes = headRes.ExitCode == 0
            ? await _localGit.RunBytesAsync(_workDirectory, ["rev-list", "--max-parents=0", "HEAD"], ct: opCt).ConfigureAwait(false)
            : null;
        if (rootCommitsRes is { StdoutCapped: true })
            return Fail("Local git rev-list exceeded output cap.");
        var rootCommitFingerprint = rootCommitsRes is { ExitCode: 0 }
            ? StrictUtf8.GetString(rootCommitsRes.StdoutBytes).Trim()
            : "unborn";
        var localRepoBinding = ComputeSha256Hex($"{canonicalWorkDir}\0{rootCommitFingerprint}");

        var targetRemoteDir = !string.IsNullOrWhiteSpace(opts.RemoteDirectory)
            ? opts.RemoteDirectory.Trim()
            : snapshot.SyncedWorkspace?.RemoteDir;
        if (string.IsNullOrWhiteSpace(targetRemoteDir))
            return Fail("No synced remote workspace is recorded on this connection — specify `/ssh pull <remote-dir>` or run `/ssh push` first.");

        var sensitiveCtx = _sensitivePathsProvider?.Invoke();
        string? saveFullDir = null;
        if (!string.IsNullOrWhiteSpace(opts.SaveDirectory))
        {
            if (!SshLocalTransferPolicy.TryValidateLocalPath(
                    canonicalWorkDir, opts.SaveDirectory, sensitiveCtx, out saveFullDir, out _, out var saveErr))
            {
                return Fail(saveErr ?? "Invalid --save directory.");
            }
            if (Path.Exists(saveFullDir))
                return Fail($"--save target '{opts.SaveDirectory}' already exists; specify a new directory name.");
        }

        // 2. Verify namespace & workspace identity WITHOUT writing to remote <dir>/.git
        var nsVerify = await VerifyPullTargetNamespaceReadOnlyAsync(gen.Session, targetRemoteDir, localRepoBinding, opts.ForceOverwrite, opCt)
            .ConfigureAwait(false);
        if (!nsVerify.Ok)
            return Fail(nsVerify.Error ?? "Remote workspace verification failed.");

        var opId = Guid.NewGuid().ToString("N");
        var remotePkgPath = $"/tmp/.sharpcoder-pull-{opId}.pkg";
        var localPkgPath = Path.Combine(Path.GetTempPath(), $"sc-pull-{opId}.pkg");
        var deleteLocalPkg = true;

        try
        {
            // 3. Generate isolated scratch diff package (ZERO writes to remote <dir>/.git)
            var genPkg = await GenerateRemotePullPackageAsync(
                gen.Session,
                nsVerify.CanonicalRemoteDir!,
                nsVerify.WorkspaceId!,
                opId,
                remotePkgPath,
                opts.FromInitial,
                opCt).ConfigureAwait(false);
            if (!genPkg.Ok)
                return Fail(genPkg.Error ?? "Failed preparing remote pull package.");
            if (genPkg.NoChanges)
                return new SshSyncCommandResult(true, "No remote changes since baseline.");

            // 4. Download & validate package
            var dl = await gen.Session.SftpDownloadToPrivateTempFileAsync(
                remotePkgPath,
                localPkgPath,
                SshSyncWireFormat.MaxPullPackageBytes,
                reserveBytesBeforeChunk: null,
                RemoteCommandTimeout,
                opCt).ConfigureAwait(false);
            if (dl.Outcome != SshStreamTransferOutcome.Succeeded)
            {
                deleteLocalPkg = false; // Worker already owns and deletes localPkgPath on non-Succeeded outcomes
                return Fail(dl.Diagnostic ?? "Failed downloading pull package from remote host.");
            }

            if (string.IsNullOrWhiteSpace(genPkg.PackageSha256) ||
                string.IsNullOrWhiteSpace(genPkg.AnchorSha) ||
                string.IsNullOrWhiteSpace(genPkg.CurrentBaseSha) ||
                string.IsNullOrWhiteSpace(genPkg.SnapTreeOid))
            {
                return Fail("Remote pull metadata response was incomplete.");
            }

            var (pkg, pkgErr) = await SshSyncWireFormat.ParseAndValidatePullPackageAsync(
                localPkgPath,
                genPkg.PackageSha256!,
                canonicalWorkDir,
                sensitiveCtx,
                opCt).ConfigureAwait(false);
            if (pkg is null)
                return Fail(pkgErr ?? "Pull package validation failed.");

            if (!string.Equals(pkg.Metadata.OpId, opId, StringComparison.Ordinal) ||
                !string.Equals(pkg.Metadata.WorkspaceId, nsVerify.WorkspaceId, StringComparison.Ordinal) ||
                !string.Equals(pkg.Metadata.AnchorSha, genPkg.AnchorSha, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(pkg.Metadata.SnapTreeOid, genPkg.SnapTreeOid, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(pkg.Metadata.CurrentBaseSha, genPkg.CurrentBaseSha, StringComparison.OrdinalIgnoreCase) ||
                pkg.Metadata.EntryCount != genPkg.EntryCount)
            {
                return Fail("Pull package metadata does not match the verified remote exec response.");
            }

            if (saveFullDir is not null)
            {
                foreach (var entry in pkg.Entries)
                {
                    if (string.Equals(entry.RelativePosixPath, "SUMMARY.txt", StringComparison.OrdinalIgnoreCase) ||
                        entry.RelativePosixPath.StartsWith("SUMMARY.txt/", StringComparison.OrdinalIgnoreCase))
                    {
                        return Fail("Manifest contains a reserved SUMMARY.txt path colliding with --save output.");
                    }
                }
            }

            // 5. Inspect local disk and pre-plan apply actions
            var (plan, conflicts, policyWarnings, planErr) = await BuildPullApplyPlanAsync(
                pkg.Entries, opts.ForceOverwrite, saveFullDir is not null, opCt).ConfigureAwait(false);
            if (planErr is not null)
                return Fail(planErr);

            if (conflicts.Count > 0 && !opts.ForceOverwrite && saveFullDir is null)
            {
                var sample = string.Join(", ", conflicts.Take(5).Select(c => TerminalSanitizer.SanitizeSingleLine(c, 80)));
                var more = conflicts.Count > 5 ? $" (+{conflicts.Count - 5} more)" : string.Empty;
                return Fail(
                    $"Pull aborted with zero local files modified due to {conflicts.Count} local conflict(s): {sample}{more}. " +
                    "Use `/ssh pull --save <new-dir>` to inspect or `--force-overwrite` to replace.");
            }

            // 6. Foreground approval
            var approved = await PromptPullApprovalAsync(
                gen.DisplayTarget,
                nsVerify.CanonicalRemoteDir!,
                pkg,
                plan,
                policyWarnings,
                opts,
                saveFullDir,
                opCt).ConfigureAwait(false);
            if (!approved)
                return Fail("Cancelled /ssh pull.");

            // 7. Execute materialization
            if (saveFullDir is not null)
            {
                try
                {
                    var (saveOk, saveApplyErr) = await SavePullReviewDirectoryAsync(pkg, saveFullDir, opCt).ConfigureAwait(false);
                    if (!saveOk)
                    {
                        deleteLocalPkg = false;
                        return Fail($"{saveApplyErr ?? "Failed saving pull review directory."} Recovery package preserved at '{localPkgPath}'.");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    deleteLocalPkg = false;
                    return Fail($"Failed saving pull review directory: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 200)} Recovery package preserved at '{localPkgPath}'.");
                }

                return new SshSyncCommandResult(
                    true,
                    $"Saved {pkg.Entries.Count:n0} remote change(s) into '{opts.SaveDirectory}' without modifying repo files or advancing remote baseline.");
            }

            bool applyOk;
            int appliedCount;
            string? applyErr;
            var partialState = new PullApplyProgress();
            try
            {
                (applyOk, appliedCount, applyErr) = await ApplyPullPlanLocallyAsync(
                    canonicalWorkDir, pkg, plan, sensitiveCtx, partialState, opCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (partialState.AppliedCount > 0)
                {
                    deleteLocalPkg = false;
                    var appliedList = string.Join(", ", partialState.AppliedPaths.Take(5));
                    var suffix = partialState.AppliedPaths.Count > 5 ? $" (+{partialState.AppliedPaths.Count - 5} more)" : string.Empty;
                    return new SshSyncCommandResult(
                        false,
                        $"Cancelled /ssh pull after modifying {partialState.AppliedCount} of {plan.Count} local item(s) ({appliedList}{suffix}); remote baseline was NOT advanced. Recovery package preserved at '{localPkgPath}'.",
                        WasCancelled: true);
                }
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                deleteLocalPkg = false;
                return Fail(
                    $"Pull apply failed ({TerminalSanitizer.SanitizeSingleLine(ex.Message, 200)}). Applied {partialState.AppliedCount} of {plan.Count} item(s); " +
                    $"remote baseline was NOT advanced. Recovery package preserved at '{localPkgPath}'.");
            }

            if (!applyOk)
            {
                deleteLocalPkg = false;
                return Fail(
                    $"{applyErr} Applied {appliedCount} of {plan.Count} planned item(s); remote baseline was NOT advanced. " +
                    $"Recovery package preserved at '{localPkgPath}'.");
            }

            // 8. Post-apply remote CAS baseline advance (unless --no-advance)
            if (opts.NoAdvance)
            {
                await RecordPullEventAsync(gen.DisplayTarget, nsVerify.CanonicalRemoteDir!, pkg, "no-advance").ConfigureAwait(false);
                return new SshSyncCommandResult(
                    true,
                    $"Applied {appliedCount:n0} remote change(s) locally as uncommitted edits (--no-advance: remote baseline unchanged). Review with `git status` / `git diff`.");
            }

            var cas = await TryAdvanceRemoteBaselineAsync(
                gen.Session,
                nsVerify.CanonicalRemoteDir!,
                nsVerify.WorkspaceId!,
                pkg.Metadata.CurrentBaseSha,
                pkg.Metadata.SnapTreeOid,
                opCt).ConfigureAwait(false);

            if (cas.State == RemoteCasOutcome.Advanced)
            {
                _sshManager.TryUpdateSyncedBaseSha(
                    gen.GenerationId,
                    snapshot.ProfileRevision,
                    nsVerify.CanonicalRemoteDir!,
                    nsVerify.WorkspaceId!,
                    pkg.Metadata.CurrentBaseSha,
                    cas.NewBaseSha!);
                await RecordPullEventAsync(gen.DisplayTarget, nsVerify.CanonicalRemoteDir!, pkg, "advanced").ConfigureAwait(false);
                return new SshSyncCommandResult(
                    true,
                    $"Applied {appliedCount:n0} remote change(s) locally as uncommitted edits and advanced remote baseline ({cas.NewBaseSha![..12]}). Review with `git status` / `git diff`.");
            }

            if (cas.State == RemoteCasOutcome.DefinitelyNotAdvanced)
            {
                await RecordPullEventAsync(gen.DisplayTarget, nsVerify.CanonicalRemoteDir!, pkg, "cas-rejected").ConfigureAwait(false);
                return new SshSyncCommandResult(
                    true,
                    $"Applied {appliedCount:n0} remote change(s) locally as uncommitted edits, but remote baseline was NOT advanced ({cas.Diagnostic}). Review with `git status` / `git diff`.");
            }

            await RecordPullEventAsync(gen.DisplayTarget, nsVerify.CanonicalRemoteDir!, pkg, "cas-unknown").ConfigureAwait(false);
            return new SshSyncCommandResult(
                true,
                $"Applied {appliedCount:n0} remote change(s) locally as uncommitted edits, but remote baseline acknowledgement was lost/unknown ({cas.Diagnostic}). " +
                $"Reconnect and run `/ssh pull {nsVerify.CanonicalRemoteDir}` (already-applied files are detected safely as up-to-date).");
        }
        catch (OperationCanceledException) when (genToken.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Fail("SSH connection dropped during /ssh pull.");
        }
        catch (OperationCanceledException)
        {
            return new SshSyncCommandResult(false, "Cancelled /ssh pull.", WasCancelled: true);
        }
        catch (SshOperationException ex)
        {
            return Fail(ex.Message);
        }
        finally
        {
            if (deleteLocalPkg)
                try { File.Delete(localPkgPath); } catch { }
            try { await gen.Session.SftpDeleteFileBestEffortAsync(remotePkgPath, TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false); } catch { }
        }
    }

    private async Task RecordPullEventAsync(string target, string remoteDir, SshPullPackage pkg, string status)
    {
        if (_recordEvent is null)
            return;
        var detail = $"dir={TerminalSanitizer.SanitizeSingleLine(remoteDir, 120)}; entries={pkg.Entries.Count}; tree={pkg.Metadata.SnapTreeOid[..12]}; cas={status}";
        await _recordEvent("ssh_sync_pulled", target, detail, null, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<(List<SshSyncPushEntry> Entries, List<string> ExcludedSamples, int ExcludedCount, string? Error)> CollectPushInventoryAsync(
        string repoRoot,
        bool headOnly,
        SshSensitivePathsContext? sensitiveCtx,
        CancellationToken ct)
    {
        var entries = new List<SshSyncPushEntry>();
        var excludedSamples = new List<string>();
        var excludedCount = 0;

        void RecordExcluded(string path)
        {
            excludedCount++;
            if (excludedSamples.Count < 8)
                excludedSamples.Add(TerminalSanitizer.SanitizeSingleLine(path, 80));
        }

        if (headOnly)
        {
            var treeRes = await _localGit.RunBytesAsync(repoRoot, ["ls-tree", "-r", "-z", "HEAD"], ct: ct).ConfigureAwait(false);
            if (treeRes.ExitCode != 0 || treeRes.StdoutCapped)
                return ([], [], 0, $"git ls-tree failed or exceeded output cap: {treeRes.StderrText}");

            var parsed = ParseNullDelimitedGitEntries(treeRes.StdoutBytes);
            var oidList = new List<(string Path, string Mode, string Oid)>();
            foreach (var (mode, type, oid, path) in parsed)
            {
                if (mode is not ("100644" or "100755") || type != "blob")
                {
                    RecordExcluded(path);
                    continue;
                }
                if (!SshLocalTransferPolicy.TryValidateCanonicalRelativePosixPath(
                        repoRoot, path, sensitiveCtx, out _, out var normPosix, out _))
                {
                    RecordExcluded(path);
                    continue;
                }
                oidList.Add((normPosix, mode, oid));
            }

            if (oidList.Count > SshSyncWireFormat.MaxPushFiles)
                return ([], [], 0, $"HEAD tree has {oidList.Count:n0} eligible files, exceeding {SshSyncWireFormat.MaxPushFiles:n0} limit.");

            if (oidList.Count > 0)
            {
                var stdinText = string.Concat(oidList.Select(o => o.Oid + "\n"));
                var catRes = await _localGit.RunBytesAsync(
                    repoRoot,
                    ["cat-file", "--batch"],
                    stdinBytes: Encoding.ASCII.GetBytes(stdinText),
                    maxStdoutBytes: (int)SshSyncWireFormat.MaxPushTotalUncompressedBytes + 1024 * 1024,
                    ct: ct).ConfigureAwait(false);
                if (catRes.ExitCode != 0 || catRes.StdoutCapped)
                    return ([], [], 0, $"git cat-file --batch failed or exceeded size cap: {catRes.StderrText}");

                var blobs = ParseCatFileBatch(catRes.StdoutBytes, oidList.Select(o => o.Oid).ToList(), out var parseErr);
                if (blobs is null)
                    return ([], [], 0, parseErr ?? "Failed parsing git cat-file --batch output.");

                for (var i = 0; i < oidList.Count; i++)
                    entries.Add(new SshSyncPushEntry(oidList[i].Path, oidList[i].Mode, null, blobs[i]));
            }
        }
        else
        {
            var unmerged = await _localGit.RunBytesAsync(repoRoot, ["ls-files", "-z", "--unmerged"], ct: ct).ConfigureAwait(false);
            if (unmerged.ExitCode != 0 || unmerged.StdoutCapped)
                return ([], [], 0, $"git ls-files --unmerged failed or exceeded cap: {unmerged.StderrText}");
            if (unmerged.StdoutBytes.Length > 0)
                return ([], [], 0, "Repository has unmerged conflict entries; resolve them before /ssh push.");

            var stageRes = await _localGit.RunBytesAsync(repoRoot, ["ls-files", "-z", "--stage"], ct: ct).ConfigureAwait(false);
            if (stageRes.ExitCode != 0 || stageRes.StdoutCapped)
                return ([], [], 0, $"git ls-files --stage failed or exceeded cap: {stageRes.StderrText}");

            var deletedRes = await _localGit.RunBytesAsync(repoRoot, ["ls-files", "-z", "--deleted"], ct: ct).ConfigureAwait(false);
            if (deletedRes.ExitCode != 0 || deletedRes.StdoutCapped)
                return ([], [], 0, $"git ls-files --deleted failed or exceeded cap: {deletedRes.StderrText}");

            var othersRes = await _localGit.RunBytesAsync(repoRoot, ["ls-files", "-z", "--others", "--exclude-standard"], ct: ct).ConfigureAwait(false);
            if (othersRes.ExitCode != 0 || othersRes.StdoutCapped)
                return ([], [], 0, $"git ls-files --others failed or exceeded cap: {othersRes.StderrText}");

            var deletedSet = ParseNullDelimitedStrings(deletedRes.StdoutBytes).ToHashSet(StringComparer.Ordinal);
            var stageEntries = ParseNullDelimitedStageEntries(stageRes.StdoutBytes);
            var candidateMap = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var (mode, path) in stageEntries)
            {
                if (deletedSet.Contains(path))
                    continue;
                if (mode is not ("100644" or "100755"))
                {
                    RecordExcluded(path);
                    continue;
                }
                candidateMap[path] = mode;
            }

            foreach (var untracked in ParseNullDelimitedStrings(othersRes.StdoutBytes))
                candidateMap.TryAdd(untracked, "100644");

            foreach (var (rawPath, stagedMode) in candidateMap.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (!SshLocalTransferPolicy.TryValidateCanonicalRelativePosixPath(
                        repoRoot, rawPath, sensitiveCtx, out var fullPath, out var normPosix, out _))
                {
                    RecordExcluded(rawPath);
                    continue;
                }

                if (!SessionFileBoundary.TryOpenRegularFileNoFollow(fullPath, out var fs, out _, out _) || fs is null)
                {
                    RecordExcluded(normPosix);
                    continue;
                }

                using (fs)
                {
                    if (fs.Length > SshLocalTransferPolicy.MaxTransferBytes)
                        return ([], [], 0, $"File '{normPosix}' ({fs.Length:n0} bytes) exceeds the {SshLocalTransferPolicy.MaxTransferBytes:n0} byte limit.");
                }

                var finalMode = stagedMode;
                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        var uMode = File.GetUnixFileMode(fullPath);
                        finalMode = (uMode & UnixFileMode.UserExecute) != 0 ? "100755" : "100644";
                    }
                    catch { }
                }

                entries.Add(new SshSyncPushEntry(normPosix, finalMode, fullPath));
            }
        }

        // Reject case/NFC collisions across final inventory.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var nfc = entry.RelativePosixPath.Normalize(NormalizationForm.FormC);
            if (!seen.Add(nfc))
                return ([], [], 0, $"Case or Unicode-normalized path collision in push inventory: '{entry.RelativePosixPath}'.");
        }

        entries.Sort((a, b) => string.CompareOrdinal(a.RelativePosixPath, b.RelativePosixPath));
        return (entries, excludedSamples, excludedCount, null);
    }

    private enum RemoteTargetKind { Missing, EmptyDir, SharpCoderWorkspace, NonEmptyForeign }

    private sealed record RemotePushProbe(
        bool Ok,
        RemoteTargetKind Kind,
        string? CanonicalRemoteDir,
        string? WorkspaceId,
        bool BindingMatches,
        bool HasUnacknowledgedChanges,
        bool HeadDiffersFromBase,
        int CollidingIgnoredCount,
        string? ApprovalFingerprint,
        string? Error,
        string? RemotePathsFile = null);

    private async Task<RemotePushProbe> ProbeRemoteForPushAsync(
        ISshSession session,
        string requestedDir,
        string localRepoBinding,
        IReadOnlyList<SshSyncPushEntry> entries,
        CancellationToken ct)
    {
        // Step A: Inspect whether target already exists as a SharpCoder workspace via SFTP first.
        var wsMarkerPath = $"{requestedDir.TrimEnd('/')}/.git/sharpcoder-workspace";
        byte[]? sftpMarkerBytes = null;
        try
        {
            var markerStat = await session.TrySftpLStatAsync(wsMarkerPath, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            if (markerStat is not null && markerStat.IsRegularFile)
                sftpMarkerBytes = await session.SftpReadBytesAsync(wsMarkerPath, 16 * 1024, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (SshOperationException) { }

        // Upload sorted incoming paths for colliding-ignored checks (when updating) or namespace probe nonce.
        var nonceId = Guid.NewGuid().ToString("N");
        var pathsRemoteFile = sftpMarkerBytes is not null ? $"/tmp/.sharpcoder-paths-{nonceId}" : null;
        if (pathsRemoteFile is not null)
        {
            var tempPathsLocal = Path.Combine(Path.GetTempPath(), $"sc-paths-{nonceId}.tmp");
            try
            {
                await using (var fs = SshLocalTransferPolicy.CreatePrivateNewFileStream(tempPathsLocal))
                {
                    var payload = string.Join('\n', entries.Select(e => e.RelativePosixPath)) + "\n";
                    await fs.WriteAsync(Encoding.UTF8.GetBytes(payload), ct).ConfigureAwait(false);
                }
                var up = await session.SftpUploadFileToTempAsync(tempPathsLocal, pathsRemoteFile, 8 * 1024 * 1024, null, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                if (up.Outcome != SshStreamTransferOutcome.Succeeded)
                    return new RemotePushProbe(false, default, null, null, false, false, false, 0, null, up.Diagnostic ?? "Failed uploading path list for remote probe.");
            }
            finally
            {
                try { File.Delete(tempPathsLocal); } catch { }
            }
        }

        // If no marker exists, find the nearest existing ancestor of requestedDir via SFTP and write
        // the namespace probe inside that actual target/parent directory (never falling back to /tmp
        // when targeting an unrelated filesystem).
        string? probeFile = null;
        string? probeNonce = null;
        if (sftpMarkerBytes is null)
        {
            var probeDir = await FindExistingRemoteProbeDirAsync(session, requestedDir, ct).ConfigureAwait(false);
            if (probeDir is null)
                return new RemotePushProbe(false, default, null, null, false, false, false, 0, null, "Remote target directory and its parent do not exist via SFTP.");

            probeNonce = nonceId;
            probeFile = $"{probeDir.TrimEnd('/')}/.sharpcoder-ns-{probeNonce}";
            var tempLocal = Path.Combine(Path.GetTempPath(), $"sc-ns-{probeNonce}.tmp");
            try
            {
                await using (var fs = SshLocalTransferPolicy.CreatePrivateNewFileStream(tempLocal))
                    await fs.WriteAsync(Encoding.ASCII.GetBytes(probeNonce), ct).ConfigureAwait(false);
                var up = await session.SftpUploadFileToTempAsync(tempLocal, probeFile, 1024, null, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                if (up.Outcome != SshStreamTransferOutcome.Succeeded)
                    return new RemotePushProbe(false, default, null, null, false, false, false, 0, null, up.Diagnostic ?? "SFTP namespace probe upload failed.");
            }
            finally
            {
                try { File.Delete(tempLocal); } catch { }
            }
        }

        try
        {
            const string Script = """
                set -eu
                nonce="$1"
                target="$2"
                probe_file="$3"
                probe_nonce="$4"
                paths_file="$5"
                printf 'SHARPCODER_SYNC_BEGIN %s\n' "$nonce"
                unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_CONFIG_COUNT GIT_EXTERNAL_DIFF GIT_EXEC_PATH || true
                export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_TERMINAL_PROMPT=0 GIT_NO_REPLACE_OBJECTS=1 GIT_NO_LAZY_FETCH=1

                if ! command -v git >/dev/null 2>&1; then
                  printf 'ERR=no_git\n'
                  printf 'SHARPCODER_SYNC_END %s\n' "$nonce"
                  exit 0
                fi
                if ! command -v sha256sum >/dev/null 2>&1 && ! command -v shasum >/dev/null 2>&1 && ! command -v openssl >/dev/null 2>&1; then
                  printf 'ERR=no_sha256\n'
                  printf 'SHARPCODER_SYNC_END %s\n' "$nonce"
                  exit 0
                fi
                if [ -n "$probe_file" ]; then
                  if [ ! -f "$probe_file" ] || [ "$(cat "$probe_file")" != "$probe_nonce" ]; then
                    printf 'ERR=namespace_mismatch\n'
                    printf 'SHARPCODER_SYNC_END %s\n' "$nonce"
                    exit 0
                  fi
                fi
                case "$target" in
                  ~/*) target="$HOME/${target#~/}" ;;
                  ~) target="$HOME" ;;
                esac
                if [ ! -e "$target" ]; then
                  parent=$(dirname "$target")
                  if [ -d "$parent" ]; then
                    canon_parent=$(CDPATH= cd -- "$parent" && pwd -P)
                    canon_target="${canon_parent%/}/$(basename "$target")"
                  else
                    canon_target="$target"
                  fi
                  printf 'STATE=missing\nCANON_DIR=%s\n' "$canon_target"
                  printf 'SHARPCODER_SYNC_END %s\n' "$nonce"
                  exit 0
                fi
                if [ ! -d "$target" ] || [ -L "$target" ]; then
                  printf 'STATE=foreign\nCANON_DIR=%s\n' "$target"
                  printf 'SHARPCODER_SYNC_END %s\n' "$nonce"
                  exit 0
                fi
                canon_dir=$(CDPATH= cd -- "$target" && pwd -P)
                if [ -z "$(ls -A "$canon_dir" 2>/dev/null || true)" ]; then
                  printf 'STATE=empty\nCANON_DIR=%s\n' "$canon_dir"
                  printf 'SHARPCODER_SYNC_END %s\n' "$nonce"
                  exit 0
                fi
                if [ ! -d "$canon_dir/.git" ] || [ -L "$canon_dir/.git" ] || [ ! -f "$canon_dir/.git/sharpcoder-workspace" ]; then
                  printf 'STATE=foreign\nCANON_DIR=%s\n' "$canon_dir"
                  printf 'SHARPCODER_SYNC_END %s\n' "$nonce"
                  exit 0
                fi
                top=$(git -C "$canon_dir" rev-parse --show-toplevel 2>/dev/null || true)
                if [ "$top" != "$canon_dir" ]; then
                  printf 'STATE=foreign\nCANON_DIR=%s\n' "$canon_dir"
                  printf 'SHARPCODER_SYNC_END %s\n' "$nonce"
                  exit 0
                fi
                ws_id=$(sed -n 's/^workspace_id=//p' "$canon_dir/.git/sharpcoder-workspace" | head -n 1)
                ws_bind=$(sed -n 's/^local_repo_binding=//p' "$canon_dir/.git/sharpcoder-workspace" | head -n 1)
                if [ -z "$ws_id" ]; then
                  printf 'STATE=foreign\nCANON_DIR=%s\n' "$canon_dir"
                  printf 'SHARPCODER_SYNC_END %s\n' "$nonce"
                  exit 0
                fi
                marker_hex=$( (sha256sum "$canon_dir/.git/sharpcoder-workspace" 2>/dev/null || shasum -a 256 "$canon_dir/.git/sharpcoder-workspace" 2>/dev/null || openssl dgst -sha256 "$canon_dir/.git/sharpcoder-workspace" | awk '{print $NF}') | awk '{print $1}' )
                base_sha=$(git -C "$canon_dir" rev-parse --verify refs/sharpcoder/base 2>/dev/null || true)
                base_tree=$(git -C "$canon_dir" rev-parse --verify refs/sharpcoder/base^{tree} 2>/dev/null || true)
                head_sha=$(git -C "$canon_dir" rev-parse --verify HEAD 2>/dev/null || true)

                # Use isolated scratch gitdir so repo-local .git/config filters/hooks/fsmonitor NEVER execute!
                scratch=$(mktemp -d "${TMPDIR:-/tmp}/sc-probe.XXXXXX")
                trap 'rm -rf -- "$scratch"' EXIT
                mkdir -p "$scratch/gd/objects/info" "$scratch/gd/refs"
                printf 'ref: refs/heads/main\n' > "$scratch/gd/HEAD"
                printf '[core]\n\trepositoryformatversion = 0\n\tfilemode = true\n' > "$scratch/gd/config"
                printf '%s\n' "$canon_dir/.git/objects" > "$scratch/gd/objects/info/alternates"
                export GIT_INDEX_FILE="$scratch/index"
                if [ -n "$base_tree" ]; then
                  git --git-dir="$scratch/gd" --work-tree="$canon_dir" read-tree "$base_tree"
                fi
                git --git-dir="$scratch/gd" --work-tree="$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null add -u
                git --git-dir="$scratch/gd" --work-tree="$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null add -A
                cur_tree=$(git --git-dir="$scratch/gd" write-tree)
                if [ -n "$paths_file" ] && [ -f "$paths_file" ]; then
                  git --git-dir="$scratch/gd" --work-tree="$canon_dir" -c core.quotePath=false ls-files -z --others --ignored --exclude-standard | tr '\n' '?' | tr '\0' '\n' | LC_ALL=C sort | awk 'NR==FNR { inc[$0]=1; n=split($0,seg,"/"); p=""; for(i=1;i<n;i++){p=(i==1?seg[1]:p"/"seg[i]); incdir[p]=1} next } { if(($0 in inc)||($0 in incdir)){print; next} n=split($0,seg,"/"); p=""; for(i=1;i<n;i++){p=(i==1?seg[1]:p"/"seg[i]); if(p in inc){print; break}} }' "$paths_file" - > "$scratch/colliding.txt"
                else
                  : > "$scratch/colliding.txt"
                fi
                ignored_cnt=$(wc -l < "$scratch/colliding.txt" | tr -d ' ')
                ignored_fp=$( (while IFS= read -r p; do if [ -L "$canon_dir/$p" ]; then printf 'L\0%s\0%s\0' "$p" "$(readlink "$canon_dir/$p" 2>/dev/null || true)"; elif [ -d "$canon_dir/$p" ]; then printf 'D\0%s\0' "$p"; elif [ -f "$canon_dir/$p" ]; then mode_tag=$([ -x "$canon_dir/$p" ] && echo 755 || echo 644); printf 'F\0%s\0%s\0' "$mode_tag" "$p"; (sha256sum "$canon_dir/$p" 2>/dev/null || shasum -a 256 "$canon_dir/$p" 2>/dev/null || openssl dgst -sha256 "$canon_dir/$p" | awk '{print $NF}'); fi; done < "$scratch/colliding.txt") | (sha256sum 2>/dev/null || shasum -a 256 2>/dev/null || openssl dgst -sha256 | awk '{print $NF}') | awk '{print $1}' )
                printf 'STATE=workspace\nCANON_DIR=%s\nWS_ID=%s\nWS_BIND=%s\nMARKER_SHA256=%s\nBASE_SHA=%s\nBASE_TREE=%s\nHEAD_SHA=%s\nCUR_TREE=%s\nIGNORED_CNT=%s\nIGNORED_FP=%s\n' \
                  "$canon_dir" "$ws_id" "$ws_bind" "$marker_hex" "$base_sha" "$base_tree" "$head_sha" "$cur_tree" "$ignored_cnt" "$ignored_fp"
                printf 'SHARPCODER_SYNC_END %s\n' "$nonce"
                """;

            var (ok, kv, err) = await RunFramedKeyValueScriptAsync(
                session, Script, [requestedDir, probeFile ?? string.Empty, probeNonce ?? string.Empty, pathsRemoteFile ?? string.Empty], RemoteCommandTimeout, ct).ConfigureAwait(false);
            if (!ok)
                return new RemotePushProbe(false, default, null, null, false, false, false, 0, null, err);

            if (kv.TryGetValue("ERR", out var errCode))
            {
                return new RemotePushProbe(false, default, null, null, false, false, false, 0, null, errCode switch
                {
                    "no_git" => "Remote host does not have 'git' installed on PATH.",
                    "no_sha256" => "Remote host lacks sha256sum/shasum/openssl.",
                    "namespace_mismatch" => "Remote POSIX shell and SFTP do not share the same filesystem namespace.",
                    _ => $"Remote pre-flight failed ({errCode}).",
                });
            }

            var state = kv.GetValueOrDefault("STATE", string.Empty);
            var canonDir = kv.GetValueOrDefault("CANON_DIR", requestedDir);
            if (state == "missing")
                return new RemotePushProbe(true, RemoteTargetKind.Missing, canonDir, null, true, false, false, 0, null, null);
            if (state == "empty")
                return new RemotePushProbe(true, RemoteTargetKind.EmptyDir, canonDir, null, true, false, false, 0, null, null);
            if (state != "workspace")
                return new RemotePushProbe(true, RemoteTargetKind.NonEmptyForeign, canonDir, null, false, false, false, 0, null, null);

            if (sftpMarkerBytes is null)
                return new RemotePushProbe(false, default, null, null, false, false, false, 0, null, "Remote workspace found via exec is not accessible at the same path over SFTP (namespace mismatch).");

            var expectedHex = Convert.ToHexStringLower(SHA256.HashData(sftpMarkerBytes));
            if (!string.Equals(expectedHex, kv.GetValueOrDefault("MARKER_SHA256", string.Empty), StringComparison.OrdinalIgnoreCase))
                return new RemotePushProbe(false, default, null, null, false, false, false, 0, null, "Remote workspace marker differs between SFTP and POSIX exec (namespace mismatch).");

            var wsId = kv.GetValueOrDefault("WS_ID", string.Empty);
            var wsBind = kv.GetValueOrDefault("WS_BIND", string.Empty);
            var baseSha = kv.GetValueOrDefault("BASE_SHA", string.Empty);
            var baseTree = kv.GetValueOrDefault("BASE_TREE", string.Empty);
            var headSha = kv.GetValueOrDefault("HEAD_SHA", string.Empty);
            var curTree = kv.GetValueOrDefault("CUR_TREE", string.Empty);
            _ = int.TryParse(kv.GetValueOrDefault("IGNORED_CNT", "0"), NumberStyles.None, CultureInfo.InvariantCulture, out var ignoredCnt);
            var ignoredFp = kv.GetValueOrDefault("IGNORED_FP", string.Empty);

            var unack = !string.Equals(curTree, baseTree, StringComparison.OrdinalIgnoreCase);
            var headDiff = !string.Equals(headSha, baseSha, StringComparison.OrdinalIgnoreCase);
            var fingerprint = ComputeSha256Hex($"{wsId}\0{baseTree}\0{curTree}\0{headSha}\0{ignoredFp}");
            return new RemotePushProbe(
                true,
                RemoteTargetKind.SharpCoderWorkspace,
                canonDir,
                wsId,
                string.Equals(wsBind, localRepoBinding, StringComparison.OrdinalIgnoreCase),
                unack,
                headDiff,
                ignoredCnt,
                fingerprint,
                null,
                pathsRemoteFile);
        }
        finally
        {
            if (probeFile is not null)
                try { await session.SftpDeleteFileBestEffortAsync(probeFile, TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false); } catch { }
        }
    }

    private async Task<(bool Ok, string? BaseCommitSha, string? Error)> MaterializeRemotePushAsync(
        ISshSession session,
        RemotePushProbe probe,
        string remoteFiPath,
        string expectedTreeOid,
        string workspaceId,
        string localRepoBinding,
        string repoSlug,
        CancellationToken ct)
    {
        const string Script = """
            set -eu
            nonce="$1"
            mode="$2"
            canon_dir="$3"
            fi_path="$4"
            expected_tree="$5"
            ws_id="$6"
            repo_bind="$7"
            repo_slug="$8"
            expected_fp="$9"
            paths_file="${10:-}"
            stage_ref="refs/sharpcoder/stage-${nonce}"
            printf 'SHARPCODER_SYNC_BEGIN %s\n' "$nonce"
            unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_CONFIG_COUNT GIT_EXTERNAL_DIFF GIT_EXEC_PATH || true
            export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_TERMINAL_PROMPT=0 GIT_NO_REPLACE_OBJECTS=1 GIT_NO_LAZY_FETCH=1

            if [ "$mode" = "fresh" ]; then
              parent=$(dirname "$canon_dir")
              mkdir -p -- "$parent"
              created_dir=0
              fresh_done=0
              if [ ! -e "$canon_dir" ]; then
                if ! mkdir -- "$canon_dir" 2>/dev/null; then
                  printf 'ERR=target_appeared\nSHARPCODER_SYNC_END %s\n' "$nonce"
                  exit 0
                fi
                created_dir=1
              else
                if [ ! -d "$canon_dir" ] || [ -L "$canon_dir" ] || [ -n "$(ls -A "$canon_dir" 2>/dev/null || true)" ]; then
                  printf 'ERR=target_appeared\nSHARPCODER_SYNC_END %s\n' "$nonce"
                  exit 0
                fi
              fi
              if ! mkdir -- "$canon_dir/.git" 2>/dev/null; then
                if [ "$created_dir" = "1" ]; then rmdir -- "$canon_dir" 2>/dev/null || true; fi
                printf 'ERR=target_appeared\nSHARPCODER_SYNC_END %s\n' "$nonce"
                exit 0
              fi
              cleanup_fresh() {
                rm -f -- "$fi_path"
                if [ "$fresh_done" != "1" ]; then
                  if [ "$created_dir" = "1" ]; then
                    rm -rf -- "$canon_dir" 2>/dev/null || true
                  else
                    find "$canon_dir" -mindepth 1 -maxdepth 1 -exec rm -rf -- {} + 2>/dev/null || true
                  fi
                fi
              }
              trap cleanup_fresh EXIT
              if ! git -C "$canon_dir" init -q --object-format=sha1 2>/dev/null; then
                git -C "$canon_dir" init -q
              fi
              fmt=$(git -C "$canon_dir" rev-parse --show-object-format 2>/dev/null || echo sha1)
              if [ "$fmt" != "sha1" ]; then
                printf 'ERR=bad_object_format\nSHARPCODER_SYNC_END %s\n' "$nonce"
                exit 0
              fi
              sed "1s|refs/heads/sharpcoder-base|$stage_ref|" "$fi_path" | git -C "$canon_dir" fast-import --quiet
              actual_tree=$(git -C "$canon_dir" rev-parse --verify "${stage_ref}^{tree}")
              if [ "$actual_tree" != "$expected_tree" ]; then
                printf 'ERR=tree_mismatch\nSHARPCODER_SYNC_END %s\n' "$nonce"
                exit 0
              fi
              git -C "$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null checkout -q --detach "$stage_ref"
              base_sha=$(git -C "$canon_dir" rev-parse HEAD)
              # Verify checked-out tree without running filters/attributes
              v_tmp=$(mktemp -d "${TMPDIR:-/tmp}/sc-verify.XXXXXX")
              GIT_INDEX_FILE="$v_tmp/index" git --git-dir="$canon_dir/.git" --work-tree="$canon_dir" read-tree "$stage_ref"
              GIT_INDEX_FILE="$v_tmp/index" git --git-dir="$canon_dir/.git" --work-tree="$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null add -u
              mat_tree=$(GIT_INDEX_FILE="$v_tmp/index" git --git-dir="$canon_dir/.git" write-tree)
              rm -rf -- "$v_tmp"
              if [ "$mat_tree" != "$expected_tree" ]; then
                printf 'ERR=checkout_mismatch\nSHARPCODER_SYNC_END %s\n' "$nonce"
                exit 0
              fi
              git -C "$canon_dir" update-ref refs/sharpcoder/base "$base_sha"
              git -C "$canon_dir" update-ref refs/sharpcoder/initial "$base_sha"
              git -C "$canon_dir" update-ref -d "$stage_ref" || true
              printf 'workspace_id=%s\nlocal_repo_binding=%s\nrepo_name=%s\n' "$ws_id" "$repo_bind" "$repo_slug" > "$canon_dir/.git/sharpcoder-workspace"
              fresh_done=1
              printf 'OK=1\nBASE_SHA=%s\nSHARPCODER_SYNC_END %s\n' "$base_sha" "$nonce"
              exit 0
            fi

            lock_dir="$canon_dir/.git/sharpcoder-sync.lock"
            if ! mkdir -- "$lock_dir" 2>/dev/null; then
              printf 'ERR=locked\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi
            probe_tmp=$(mktemp -d "${TMPDIR:-/tmp}/sc-recheck.XXXXXX")
            cleanup_upd() {
              git -C "$canon_dir" update-ref -d "$stage_ref" 2>/dev/null || true
              rm -rf -- "$probe_tmp" "$fi_path"
              rmdir -- "$lock_dir" 2>/dev/null || true
            }
            trap cleanup_upd EXIT

            # Revalidate approval fingerprint under lock using isolated scratch gitdir BEFORE mutating!
            cur_ws_id=$(sed -n 's/^workspace_id=//p' "$canon_dir/.git/sharpcoder-workspace" | head -n 1)
            base_sha=$(git -C "$canon_dir" rev-parse --verify refs/sharpcoder/base 2>/dev/null || true)
            base_tree=$(git -C "$canon_dir" rev-parse --verify refs/sharpcoder/base^{tree} 2>/dev/null || true)
            head_sha=$(git -C "$canon_dir" rev-parse --verify HEAD 2>/dev/null || true)
            mkdir -p "$probe_tmp/gd/objects/info" "$probe_tmp/gd/refs"
            printf 'ref: refs/heads/main\n' > "$probe_tmp/gd/HEAD"
            printf '[core]\n\trepositoryformatversion = 0\n\tfilemode = true\n' > "$probe_tmp/gd/config"
            printf '%s\n' "$canon_dir/.git/objects" > "$probe_tmp/gd/objects/info/alternates"
            if [ -n "$base_tree" ]; then
              GIT_INDEX_FILE="$probe_tmp/index" git --git-dir="$probe_tmp/gd" --work-tree="$canon_dir" read-tree "$base_tree" 2>/dev/null || true
            fi
            GIT_INDEX_FILE="$probe_tmp/index" git --git-dir="$probe_tmp/gd" --work-tree="$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null add -u
            GIT_INDEX_FILE="$probe_tmp/index" git --git-dir="$probe_tmp/gd" --work-tree="$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null add -A
            cur_tree=$(GIT_INDEX_FILE="$probe_tmp/index" git --git-dir="$probe_tmp/gd" write-tree)
            if [ -n "$paths_file" ] && [ -f "$paths_file" ]; then
              git --git-dir="$probe_tmp/gd" --work-tree="$canon_dir" -c core.quotePath=false ls-files -z --others --ignored --exclude-standard | tr '\n' '?' | tr '\0' '\n' | LC_ALL=C sort | awk 'NR==FNR { inc[$0]=1; n=split($0,seg,"/"); p=""; for(i=1;i<n;i++){p=(i==1?seg[1]:p"/"seg[i]); incdir[p]=1} next } { if(($0 in inc)||($0 in incdir)){print; next} n=split($0,seg,"/"); p=""; for(i=1;i<n;i++){p=(i==1?seg[1]:p"/"seg[i]); if(p in inc){print; break}} }' "$paths_file" - > "$probe_tmp/colliding.txt"
            else
              : > "$probe_tmp/colliding.txt"
            fi
            ignored_fp=$( (while IFS= read -r p; do if [ -L "$canon_dir/$p" ]; then printf 'L\0%s\0%s\0' "$p" "$(readlink "$canon_dir/$p" 2>/dev/null || true)"; elif [ -d "$canon_dir/$p" ]; then printf 'D\0%s\0' "$p"; elif [ -f "$canon_dir/$p" ]; then mode_tag=$([ -x "$canon_dir/$p" ] && echo 755 || echo 644); printf 'F\0%s\0%s\0' "$mode_tag" "$p"; (sha256sum "$canon_dir/$p" 2>/dev/null || shasum -a 256 "$canon_dir/$p" 2>/dev/null || openssl dgst -sha256 "$canon_dir/$p" | awk '{print $NF}'); fi; done < "$probe_tmp/colliding.txt") | (sha256sum 2>/dev/null || shasum -a 256 2>/dev/null || openssl dgst -sha256 | awk '{print $NF}') | awk '{print $1}' )
            actual_fp=$(printf '%s\0%s\0%s\0%s\0%s' "$cur_ws_id" "$base_tree" "$cur_tree" "$head_sha" "$ignored_fp" | (sha256sum 2>/dev/null || shasum -a 256 2>/dev/null || openssl dgst -sha256 | awk '{print $NF}') | awk '{print $1}')
            if [ "$actual_fp" != "$expected_fp" ]; then
              printf 'ERR=remote_changed_during_prompt\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi

            # Stage and verify exact tree OID BEFORE modifying any worktree or colliding ignored files!
            sed "1s|refs/heads/sharpcoder-base|$stage_ref|" "$fi_path" | git -C "$canon_dir" fast-import --quiet --force
            stage_sha=$(git -C "$canon_dir" rev-parse --verify "$stage_ref")
            stage_tree=$(git -C "$canon_dir" rev-parse --verify "${stage_ref}^{tree}")
            if [ "$stage_tree" != "$expected_tree" ]; then
              printf 'ERR=tree_mismatch\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi

            # Remove ONLY approved colliding ignored paths and previously tracked paths not in stage_sha (never broad git clean!)
            while IFS= read -r cp; do
              [ -n "$cp" ] && rm -rf -- "$canon_dir/$cp"
            done < "$probe_tmp/colliding.txt"
            if [ -n "$base_sha" ]; then
              git -C "$canon_dir" -c core.quotePath=false diff-tree -r --name-only -z --diff-filter=D "$base_sha" "$stage_sha" > "$probe_tmp/del.z"
              if [ -s "$probe_tmp/del.z" ]; then
                (cd -- "$canon_dir" && xargs -0 rm -f -- < "$probe_tmp/del.z" 2>/dev/null || true)
              fi
            fi
            git -C "$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null checkout -f -q --detach "$stage_sha"

            # Verify every file in stage_sha materialized with exact bytes/modes before updating refs!
            GIT_INDEX_FILE="$probe_tmp/index_mat" git --git-dir="$probe_tmp/gd" --work-tree="$canon_dir" read-tree "$stage_sha"
            GIT_INDEX_FILE="$probe_tmp/index_mat" git --git-dir="$probe_tmp/gd" --work-tree="$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null add -u
            mat_tree=$(GIT_INDEX_FILE="$probe_tmp/index_mat" git --git-dir="$probe_tmp/gd" write-tree)
            if [ "$mat_tree" != "$expected_tree" ]; then
              printf 'ERR=checkout_mismatch\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi

            git -C "$canon_dir" update-ref refs/sharpcoder/base "$stage_sha"
            git -C "$canon_dir" update-ref refs/sharpcoder/initial "$stage_sha"
            git -C "$canon_dir" update-ref -d "$stage_ref" || true
            printf 'workspace_id=%s\nlocal_repo_binding=%s\nrepo_name=%s\n' "$cur_ws_id" "$repo_bind" "$repo_slug" > "$canon_dir/.git/sharpcoder-workspace"
            printf 'OK=1\nBASE_SHA=%s\nSHARPCODER_SYNC_END %s\n' "$stage_sha" "$nonce"
            """;

        var modeStr = probe.Kind == RemoteTargetKind.SharpCoderWorkspace ? "update" : "fresh";
        var (ok, kv, err) = await RunFramedKeyValueScriptAsync(
            session,
            Script,
            [
                modeStr,
                probe.CanonicalRemoteDir!,
                remoteFiPath,
                expectedTreeOid,
                workspaceId,
                localRepoBinding,
                repoSlug,
                probe.ApprovalFingerprint ?? string.Empty,
                probe.RemotePathsFile ?? string.Empty,
            ],
            RemoteCommandTimeout,
            ct).ConfigureAwait(false);
        if (!ok)
            return (false, null, err);

        if (kv.TryGetValue("ERR", out var errCode))
        {
            return (false, null, errCode switch
            {
                "target_appeared" => "Remote directory became non-empty before publication; push aborted.",
                "remote_changed_during_prompt" => "Remote workspace changed during approval prompt; re-run /ssh push.",
                "tree_mismatch" => "Remote imported Git tree OID did not match local validated tree OID.",
                "checkout_mismatch" => "Materialized remote working tree did not match validated tree OID.",
                "locked" => "Another /ssh sync operation holds the remote workspace lock.",
                "bad_object_format" => "Remote git repository does not use SHA-1 object format.",
                _ => $"Remote push failed ({errCode}).",
            });
        }

        return kv.TryGetValue("BASE_SHA", out var sha) && sha.Length == 40
            ? (true, sha, null)
            : (false, null, "Remote push completed without reporting baseline commit SHA.");
    }

    private async Task<(bool Ok, string? CanonicalRemoteDir, string? WorkspaceId, string? Error)> VerifyPullTargetNamespaceReadOnlyAsync(
        ISshSession session,
        string remoteDir,
        string localRepoBinding,
        bool forceOverwrite,
        CancellationToken ct)
    {
        var markerPath = $"{remoteDir.TrimEnd('/')}/.git/sharpcoder-workspace";
        byte[] sftpMarker;
        try
        {
            sftpMarker = await session.SftpReadBytesAsync(markerPath, 16 * 1024, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        }
        catch (SshOperationException ex)
        {
            return (false, null, null, $"Remote directory is not a SharpCoder-synced workspace ({ex.Message}).");
        }

        var sftpMarkerSha = Convert.ToHexStringLower(SHA256.HashData(sftpMarker));
        const string Script = """
            set -eu
            nonce="$1"
            target="$2"
            printf 'SHARPCODER_SYNC_BEGIN %s\n' "$nonce"
            case "$target" in
              ~/*) target="$HOME/${target#~/}" ;;
              ~) target="$HOME" ;;
            esac
            if [ ! -d "$target" ] || [ -L "$target" ] || [ ! -d "$target/.git" ] || [ -L "$target/.git" ] || [ ! -f "$target/.git/sharpcoder-workspace" ]; then
              printf 'ERR=not_workspace\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi
            canon_dir=$(CDPATH= cd -- "$target" && pwd -P)
            top=$(git -C "$canon_dir" rev-parse --show-toplevel 2>/dev/null || true)
            if [ "$top" != "$canon_dir" ]; then
              printf 'ERR=not_workspace\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi
            ws_id=$(sed -n 's/^workspace_id=//p' "$canon_dir/.git/sharpcoder-workspace" | head -n 1)
            ws_bind=$(sed -n 's/^local_repo_binding=//p' "$canon_dir/.git/sharpcoder-workspace" | head -n 1)
            marker_hex=$( (sha256sum "$canon_dir/.git/sharpcoder-workspace" 2>/dev/null || shasum -a 256 "$canon_dir/.git/sharpcoder-workspace" 2>/dev/null || openssl dgst -sha256 "$canon_dir/.git/sharpcoder-workspace" | awk '{print $NF}') | awk '{print $1}' )
            printf 'CANON_DIR=%s\nWS_ID=%s\nWS_BIND=%s\nMARKER_SHA256=%s\nSHARPCODER_SYNC_END %s\n' \
              "$canon_dir" "$ws_id" "$ws_bind" "$marker_hex" "$nonce"
            """;

        var (ok, kv, err) = await RunFramedKeyValueScriptAsync(session, Script, [remoteDir], RemoteCommandTimeout, ct).ConfigureAwait(false);
        if (!ok)
            return (false, null, null, err);
        if (kv.ContainsKey("ERR"))
            return (false, null, null, "Remote directory is not a valid SharpCoder-managed Git workspace.");

        if (!string.Equals(sftpMarkerSha, kv.GetValueOrDefault("MARKER_SHA256", string.Empty), StringComparison.OrdinalIgnoreCase))
            return (false, null, null, "Remote workspace marker differs between SFTP and POSIX exec (namespace mismatch).");

        var wsId = kv.GetValueOrDefault("WS_ID", string.Empty);
        var wsBind = kv.GetValueOrDefault("WS_BIND", string.Empty);
        if (string.IsNullOrEmpty(wsId))
            return (false, null, null, "Remote SharpCoder workspace marker is missing workspace_id.");
        if (!forceOverwrite && !string.Equals(wsBind, localRepoBinding, StringComparison.OrdinalIgnoreCase))
            return (false, null, null, "Remote workspace belongs to a different local repository; pass --force-overwrite to pull anyway.");

        return (true, kv.GetValueOrDefault("CANON_DIR", remoteDir), wsId, null);
    }

    private sealed record RemotePullGenerateResult(
        bool Ok,
        bool NoChanges,
        string? PackageSha256,
        string? AnchorSha,
        string? SnapTreeOid,
        string? CurrentBaseSha,
        int EntryCount,
        string? Error);

    private async Task<RemotePullGenerateResult> GenerateRemotePullPackageAsync(
        ISshSession session,
        string canonRemoteDir,
        string workspaceId,
        string opId,
        string remotePkgPath,
        bool fromInitial,
        CancellationToken ct)
    {
        const string Script = """
            set -eu
            nonce="$1"
            canon_dir="$2"
            ws_id="$3"
            op_id="$4"
            pkg_path="$5"
            from_initial="$6"
            printf 'SHARPCODER_SYNC_BEGIN %s\n' "$nonce"
            unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_CONFIG_COUNT GIT_EXTERNAL_DIFF GIT_EXEC_PATH || true
            export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_TERMINAL_PROMPT=0 GIT_NO_REPLACE_OBJECTS=1 GIT_NO_LAZY_FETCH=1

            anchor_ref="refs/sharpcoder/base"
            if [ "$from_initial" = "1" ]; then
              anchor_ref="refs/sharpcoder/initial"
            fi
            anchor_sha=$(git -C "$canon_dir" rev-parse --verify "$anchor_ref")
            anchor_tree=$(git -C "$canon_dir" rev-parse --verify "${anchor_sha}^{tree}")
            base_sha=$(git -C "$canon_dir" rev-parse --verify refs/sharpcoder/base)
            base_tree=$(git -C "$canon_dir" rev-parse --verify "${base_sha}^{tree}")
            commits_ahead=$(git -C "$canon_dir" rev-list --count "${base_sha}..HEAD" 2>/dev/null || echo 0)

            # Strictly isolated scratch gitdir + objects so <canon_dir>/.git/config & objects are NEVER written or trusted!
            scratch=$(mktemp -d "${TMPDIR:-/tmp}/sc-pull-scr.XXXXXX")
            trap 'rm -rf -- "$scratch"' EXIT
            mkdir -p "$scratch/gd/objects/info" "$scratch/gd/refs"
            printf 'ref: refs/heads/main\n' > "$scratch/gd/HEAD"
            printf '[core]\n\trepositoryformatversion = 0\n\tfilemode = true\n' > "$scratch/gd/config"
            printf '%s\n' "$canon_dir/.git/objects" > "$scratch/gd/objects/info/alternates"
            export GIT_INDEX_FILE="$scratch/index"

            git --git-dir="$scratch/gd" --work-tree="$canon_dir" read-tree "$base_tree"
            git --git-dir="$scratch/gd" --work-tree="$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null add -u
            git --git-dir="$scratch/gd" --work-tree="$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null add -A
            snap_tree=$(git --git-dir="$scratch/gd" write-tree)

            if [ "$snap_tree" = "$anchor_tree" ]; then
              printf 'NO_CHANGES=1\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi

            git --git-dir="$scratch/gd" -c core.quotePath=false diff-tree -r -z --no-renames --raw "$anchor_sha" "$snap_tree" > "$scratch/manifest.raw"
            entry_count=$(tr -cd '\0' < "$scratch/manifest.raw" | wc -c | tr -d ' ')
            entry_count=$((entry_count / 2))
            if [ "$entry_count" -gt 2000 ]; then
              printf 'ERR=too_many_entries\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi

            # Extract A/M newOids from NUL-delimited manifest without parsing filenames (immune to embedded newlines)!
            tr '\n' '?' < "$scratch/manifest.raw" | tr '\0' '\n' | awk 'NR % 2 == 1 { if ($5 != "D") print $4 }' > "$scratch/oids.txt"
            total_blob_bytes=$(git --git-dir="$scratch/gd" cat-file --batch-check='%(objectsize)' < "$scratch/oids.txt" | awk '{s+=$1} END {print s+0}')
            if [ "$total_blob_bytes" -gt 52428800 ]; then
              printf 'ERR=payload_too_large\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi

            git --git-dir="$scratch/gd" cat-file --batch < "$scratch/oids.txt" > "$scratch/blobs.batch"
            printf 'schema=1\nop_id=%s\nworkspace_id=%s\nanchor_sha=%s\ncurrent_base_sha=%s\nsnap_tree=%s\nobject_format=sha1\nentry_count=%s\ncommits_ahead=%s\n' \
              "$op_id" "$ws_id" "$anchor_sha" "$base_sha" "$snap_tree" "$entry_count" "$commits_ahead" > "$scratch/meta.txt"

            meta_len=$(wc -c < "$scratch/meta.txt" | tr -d ' ')
            man_len=$(wc -c < "$scratch/manifest.raw" | tr -d ' ')
            blobs_len=$(wc -c < "$scratch/blobs.batch" | tr -d ' ')

            write_u32be() {
              v=$1
              b1=$(( (v / 16777216) % 256 ))
              b2=$(( (v / 65536) % 256 ))
              b3=$(( (v / 256) % 256 ))
              b4=$(( v % 256 ))
              printf "$(printf '\\%03o\\%03o\\%03o\\%03o' "$b1" "$b2" "$b3" "$b4")"
            }
            write_u64be() {
              v=$1
              hi=$(( v / 4294967296 ))
              lo=$(( v % 4294967296 ))
              write_u32be "$hi"
              write_u32be "$lo"
            }

            umask 077
            {
              printf 'SCPULL01'
              write_u32be "$meta_len"
              cat "$scratch/meta.txt"
              write_u32be "$man_len"
              cat "$scratch/manifest.raw"
              write_u64be "$blobs_len"
              cat "$scratch/blobs.batch"
            } > "$pkg_path"

            pkg_sha256=$( (sha256sum "$pkg_path" 2>/dev/null || shasum -a 256 "$pkg_path" 2>/dev/null || openssl dgst -sha256 "$pkg_path" | awk '{print $NF}') | awk '{print $1}' )
            printf 'NO_CHANGES=0\nPKG_SHA256=%s\nANCHOR_SHA=%s\nSNAP_TREE=%s\nBASE_SHA=%s\nENTRY_COUNT=%s\nSHARPCODER_SYNC_END %s\n' \
              "$pkg_sha256" "$anchor_sha" "$snap_tree" "$base_sha" "$entry_count" "$nonce"
            """;

        var (ok, kv, err) = await RunFramedKeyValueScriptAsync(
            session,
            Script,
            [canonRemoteDir, workspaceId, opId, remotePkgPath, fromInitial ? "1" : "0"],
            RemoteCommandTimeout,
            ct).ConfigureAwait(false);
        if (!ok)
            return new RemotePullGenerateResult(false, false, null, null, null, null, 0, err);

        if (kv.TryGetValue("ERR", out var errCode))
        {
            return new RemotePullGenerateResult(false, false, null, null, null, null, 0, errCode switch
            {
                "too_many_entries" => "Remote diff exceeds 2,000 changed files.",
                "payload_too_large" => "Remote diff payload exceeds 50 MiB pull cap.",
                _ => $"Remote pull diff failed ({errCode}).",
            });
        }

        if (kv.GetValueOrDefault("NO_CHANGES") == "1")
            return new RemotePullGenerateResult(true, true, null, null, null, null, 0, null);

        _ = int.TryParse(kv.GetValueOrDefault("ENTRY_COUNT", "-1"), NumberStyles.None, CultureInfo.InvariantCulture, out var entryCount);
        return new RemotePullGenerateResult(
            true,
            false,
            kv.GetValueOrDefault("PKG_SHA256"),
            kv.GetValueOrDefault("ANCHOR_SHA"),
            kv.GetValueOrDefault("SNAP_TREE"),
            kv.GetValueOrDefault("BASE_SHA"),
            entryCount,
            null);
    }

    private enum PullActionKind { CreateNew, ReplaceVerified, DeleteVerified, SkipAlreadyApplied }

    private sealed record PlannedPullEntry(
        SshPullManifestEntry Manifest,
        PullActionKind Action,
        string? ObservedLocalSha256,
        short? ObservedLocalUnixMode,
        bool WasConflictOverride);

    private sealed class PullApplyProgress
    {
        public int AppliedCount { get; set; }
        public List<string> AppliedPaths { get; } = [];
    }

    private async Task<(List<PlannedPullEntry> Plan, List<string> Conflicts, List<string> PolicyWarnings, string? Error)> BuildPullApplyPlanAsync(
        IReadOnlyList<SshPullManifestEntry> entries,
        bool forceOverwrite,
        bool isSaveMode,
        CancellationToken ct)
    {
        var plan = new List<PlannedPullEntry>(entries.Count);
        var conflicts = new List<string>();
        var policyWarnings = new List<string>();

        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();

            if (e.Status is 'A' or 'M')
            {
                if (SshLocalTransferPolicy.IsWorkspaceInstructionPath(e.RelativePosixPath))
                    policyWarnings.Add($"{e.RelativePosixPath} (auto-loaded as workspace instructions on future turns!)");
                else if (SshLocalTransferPolicy.IsGitPolicyPath(e.RelativePosixPath))
                    policyWarnings.Add($"{e.RelativePosixPath} (modifies future Git/sync rules!)");
            }

            if (isSaveMode)
            {
                plan.Add(new PlannedPullEntry(e, PullActionKind.CreateNew, null, null, false));
                continue;
            }

            // Detect file <-> directory obstructions against local disk upfront!
            if (Directory.Exists(e.LocalFullPath))
                return ([], [], [], $"Local directory '{e.RelativePosixPath}' obstructs incoming file change; resolve manually.");

            var dirWalk = Path.GetDirectoryName(e.LocalFullPath);
            while (!string.IsNullOrEmpty(dirWalk) && dirWalk.Length > _workDirectory.Length)
            {
                if (File.Exists(dirWalk))
                    return ([], [], [], $"Existing local file '{Path.GetRelativePath(_workDirectory, dirWalk)}' obstructs directory path for '{e.RelativePosixPath}'.");
                dirWalk = Path.GetDirectoryName(dirWalk);
            }

            var (digest, isMissing, inspectErr) = await SshLocalTransferPolicy
                .InspectRegularFileAsync(e.LocalFullPath, 256L * 1024 * 1024, ct)
                .ConfigureAwait(false);
            if (!isMissing && digest is null)
                return ([], [], [], inspectErr ?? $"Unable to safely inspect local file '{e.RelativePosixPath}'.");

            var expectedNewMode = e.NewMode == "100755" ? (short)0x1ED : (short)0x1A4;
            var expectedOldMode = e.OldMode == "100755" ? (short)0x1ED : (short)0x1A4;
            var checkUnixMode = !OperatingSystem.IsWindows();

            if (e.Status == 'A')
            {
                if (isMissing)
                {
                    plan.Add(new PlannedPullEntry(e, PullActionKind.CreateNew, null, null, false));
                }
                else if (string.Equals(digest!.GitBlobSha1Hex, e.NewOid, StringComparison.OrdinalIgnoreCase) &&
                         (!checkUnixMode || digest.UnixMode == expectedNewMode))
                {
                    plan.Add(new PlannedPullEntry(e, PullActionKind.SkipAlreadyApplied, digest.Sha256Hex, digest.UnixMode, false));
                }
                else
                {
                    conflicts.Add(e.RelativePosixPath);
                    if (forceOverwrite)
                        plan.Add(new PlannedPullEntry(e, PullActionKind.ReplaceVerified, digest.Sha256Hex, digest.UnixMode, true));
                }
            }
            else if (e.Status == 'M')
            {
                if (!isMissing &&
                    string.Equals(digest!.GitBlobSha1Hex, e.NewOid, StringComparison.OrdinalIgnoreCase) &&
                    (!checkUnixMode || digest.UnixMode == expectedNewMode))
                {
                    plan.Add(new PlannedPullEntry(e, PullActionKind.SkipAlreadyApplied, digest.Sha256Hex, digest.UnixMode, false));
                }
                else if (!isMissing &&
                         string.Equals(digest!.GitBlobSha1Hex, e.OldOid, StringComparison.OrdinalIgnoreCase) &&
                         (!checkUnixMode || digest.UnixMode == expectedOldMode))
                {
                    plan.Add(new PlannedPullEntry(e, PullActionKind.ReplaceVerified, digest.Sha256Hex, digest.UnixMode, false));
                }
                else
                {
                    conflicts.Add(e.RelativePosixPath);
                    if (forceOverwrite)
                    {
                        plan.Add(new PlannedPullEntry(
                            e,
                            isMissing ? PullActionKind.CreateNew : PullActionKind.ReplaceVerified,
                            digest?.Sha256Hex,
                            digest?.UnixMode,
                            true));
                    }
                }
            }
            else // 'D'
            {
                if (isMissing)
                {
                    plan.Add(new PlannedPullEntry(e, PullActionKind.SkipAlreadyApplied, null, null, false));
                }
                else if (string.Equals(digest!.GitBlobSha1Hex, e.OldOid, StringComparison.OrdinalIgnoreCase) &&
                         (!checkUnixMode || digest.UnixMode == expectedOldMode))
                {
                    plan.Add(new PlannedPullEntry(e, PullActionKind.DeleteVerified, digest.Sha256Hex, digest.UnixMode, false));
                }
                else
                {
                    conflicts.Add(e.RelativePosixPath);
                    if (forceOverwrite)
                        plan.Add(new PlannedPullEntry(e, PullActionKind.DeleteVerified, digest!.Sha256Hex, digest.UnixMode, true));
                }
            }
        }

        return (plan, conflicts, policyWarnings, null);
    }

    private static async Task<(bool Ok, string? Error)> SavePullReviewDirectoryAsync(
        SshPullPackage pkg,
        string saveFullDir,
        CancellationToken ct)
    {
        if (!SshLocalTransferPolicy.TryCreatePrivateNewDirectory(saveFullDir, out var dirErr))
            return (false, dirErr ?? $"Failed creating exclusive review directory '{saveFullDir}'.");

        await using var pkgFs = File.OpenRead(pkg.PackageFilePath);
        var summarySb = new StringBuilder();
        summarySb.AppendLine($"SharpCoder /ssh pull review export (workspace={pkg.Metadata.WorkspaceId})");
        summarySb.AppendLine($"Anchor: {pkg.Metadata.AnchorSha}");
        summarySb.AppendLine($"Remote base: {pkg.Metadata.CurrentBaseSha}");
        summarySb.AppendLine($"Snapshot tree: {pkg.Metadata.SnapTreeOid}");
        summarySb.AppendLine();

        foreach (var e in pkg.Entries)
        {
            summarySb.AppendLine($"{e.Status} {e.NewMode} {e.RelativePosixPath}");
            if (e.Status == 'D')
                continue;

            var dest = Path.Combine(saveFullDir, e.RelativePosixPath.Replace('/', Path.DirectorySeparatorChar));
            var parent = Path.GetDirectoryName(dest)!;
            Directory.CreateDirectory(parent);
            var tmp = Path.Combine(parent, $".sc-save-{Guid.NewGuid():N}");
            try
            {
                await ExtractBlobToPrivateTempAsync(pkgFs, e.BlobOffset, e.BlobLength, tmp, e.NewMode, ct).ConfigureAwait(false);
                if (!SshLocalTransferPolicy.PublishNoReplace(tmp, dest, out var pubErr, out _))
                    return (false, pubErr ?? $"Failed writing saved file '{e.RelativePosixPath}'.");
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
        }

        var sumDest = Path.Combine(saveFullDir, "SUMMARY.txt");
        var sumTmp = Path.Combine(saveFullDir, $".sc-sum-{Guid.NewGuid():N}");
        try
        {
            await using (var s = SshLocalTransferPolicy.CreatePrivateNewFileStream(sumTmp))
                await s.WriteAsync(Encoding.UTF8.GetBytes(summarySb.ToString()), ct).ConfigureAwait(false);
            if (!SshLocalTransferPolicy.PublishNoReplace(sumTmp, sumDest, out var pubErr, out _))
                return (false, pubErr ?? "Failed writing SUMMARY.txt.");
        }
        catch
        {
            try { File.Delete(sumTmp); } catch { }
            throw;
        }

        return (true, null);
    }

    private static async Task<(bool Ok, int AppliedCount, string? Error)> ApplyPullPlanLocallyAsync(
        string workDir,
        SshPullPackage pkg,
        IReadOnlyList<PlannedPullEntry> plan,
        SshSensitivePathsContext? sensitiveCtx,
        PullApplyProgress progress,
        CancellationToken ct)
    {
        await using var pkgFs = File.OpenRead(pkg.PackageFilePath);
        var checkUnixMode = !OperatingSystem.IsWindows();

        foreach (var item in plan)
        {
            ct.ThrowIfCancellationRequested();
            var e = item.Manifest;

            if (!SshLocalTransferPolicy.TryValidateCanonicalRelativePosixPath(
                    workDir, e.RelativePosixPath, sensitiveCtx, out var revalFull, out _, out var valErr))
            {
                return (false, progress.AppliedCount, valErr ?? $"Path revalidation failed for '{e.RelativePosixPath}'.");
            }

            if (item.Action == PullActionKind.SkipAlreadyApplied)
            {
                var (skipDigest, skipMissing, skipErr) = await SshLocalTransferPolicy
                    .InspectRegularFileAsync(revalFull, 256L * 1024 * 1024, ct)
                    .ConfigureAwait(false);
                if (e.Status == 'D')
                {
                    if (!skipMissing)
                        return (false, progress.AppliedCount, $"Skipped delete '{e.RelativePosixPath}' reappeared during approval.");
                }
                else
                {
                    var expectedMode = e.NewMode == "100755" ? (short)0x1ED : (short)0x1A4;
                    if (skipMissing || skipDigest is null ||
                        !string.Equals(skipDigest.GitBlobSha1Hex, e.NewOid, StringComparison.OrdinalIgnoreCase) ||
                        (checkUnixMode && skipDigest.UnixMode != expectedMode))
                    {
                        return (false, progress.AppliedCount, skipErr ?? $"Already-applied file '{e.RelativePosixPath}' changed during approval.");
                    }
                }
                progress.AppliedCount++;
                continue;
            }

            if (item.Action == PullActionKind.DeleteVerified)
            {
                var (digest, isMissing, inspectErr) = await SshLocalTransferPolicy
                    .InspectRegularFileAsync(revalFull, 256L * 1024 * 1024, ct)
                    .ConfigureAwait(false);
                if (isMissing)
                    return (false, progress.AppliedCount, $"File '{e.RelativePosixPath}' disappeared before deletion.");
                if (digest is null)
                    return (false, progress.AppliedCount, inspectErr ?? $"Cannot inspect '{e.RelativePosixPath}' before delete.");
                if (!string.Equals(digest.Sha256Hex, item.ObservedLocalSha256, StringComparison.OrdinalIgnoreCase) ||
                    (checkUnixMode && item.ObservedLocalUnixMode.HasValue && digest.UnixMode != item.ObservedLocalUnixMode.Value))
                {
                    return (false, progress.AppliedCount, $"File '{e.RelativePosixPath}' changed during confirmation; delete aborted.");
                }

                try
                {
                    File.Delete(revalFull);
                    progress.AppliedCount++;
                    progress.AppliedPaths.Add(e.RelativePosixPath);
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return (false, progress.AppliedCount, $"Failed deleting '{e.RelativePosixPath}': {TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}");
                }
            }

            var parentDir = Path.GetDirectoryName(revalFull)!;
            Directory.CreateDirectory(parentDir);

            // Verify zero reparse points exist along newly created / existing parent chain.
            if (!SshLocalTransferPolicy.TryValidateCanonicalRelativePosixPath(
                    workDir, e.RelativePosixPath, sensitiveCtx, out _, out _, out var dirErr))
            {
                return (false, progress.AppliedCount, dirErr ?? $"Parent directory validation failed for '{e.RelativePosixPath}'.");
            }

            var tmp = Path.Combine(parentDir, $".sharpcoder-pull-{Guid.NewGuid():N}");
            var committed = false;
            try
            {
                await ExtractBlobToPrivateTempAsync(pkgFs, e.BlobOffset, e.BlobLength, tmp, e.NewMode, ct).ConfigureAwait(false);

                if (item.Action == PullActionKind.CreateNew)
                {
                    if (!SshLocalTransferPolicy.PublishNoReplace(tmp, revalFull, out var pubErr, out _))
                        return (false, progress.AppliedCount, pubErr ?? $"Failed creating '{e.RelativePosixPath}'.");
                    committed = true;
                }
                else // ReplaceVerified
                {
                    var expectedUnixMode = item.ObservedLocalUnixMode;
                    var (ok, repErr) = await SshLocalTransferPolicy.PublishReplaceVerifiedAsync(
                        workDir,
                        e.RelativePosixPath,
                        tmp,
                        revalFull,
                        sensitiveCtx,
                        item.ObservedLocalSha256!,
                        256L * 1024 * 1024,
                        ct,
                        preMoveAdmitCheck: () =>
                        {
                            if (!OperatingSystem.IsWindows() && expectedUnixMode.HasValue)
                            {
                                var mode = File.GetUnixFileMode(revalFull);
                                var actual = (mode & UnixFileMode.UserExecute) != 0 ? (short)0x1ED : (short)0x1A4;
                                if (actual != expectedUnixMode.Value)
                                    return $"Local file mode changed for '{e.RelativePosixPath}' during confirmation.";
                            }
                            return null;
                        }).ConfigureAwait(false);
                    if (!ok)
                        return (false, progress.AppliedCount, repErr ?? $"Failed replacing '{e.RelativePosixPath}'.");
                    committed = true;
                }

                progress.AppliedCount++;
                progress.AppliedPaths.Add(e.RelativePosixPath);
            }
            finally
            {
                if (!committed)
                    try { File.Delete(tmp); } catch { }
            }
        }

        return (true, progress.AppliedCount, null);
    }

    private enum RemoteCasOutcome { Advanced, DefinitelyNotAdvanced, UnknownAfterDispatch }

    private sealed record RemoteCasResult(RemoteCasOutcome State, string? NewBaseSha, string? Diagnostic);

    private async Task<RemoteCasResult> TryAdvanceRemoteBaselineAsync(
        ISshSession session,
        string canonRemoteDir,
        string workspaceId,
        string expectedCurrentBaseSha,
        string expectedSnapTree,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return new RemoteCasResult(RemoteCasOutcome.DefinitelyNotAdvanced, null, "cancelled before remote CAS dispatch");

        const string Script = """
            set -eu
            nonce="$1"
            canon_dir="$2"
            ws_id="$3"
            expected_base="$4"
            expected_tree="$5"
            printf 'SHARPCODER_SYNC_BEGIN %s\n' "$nonce"
            unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_CONFIG_COUNT GIT_EXTERNAL_DIFF GIT_EXEC_PATH || true
            export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_TERMINAL_PROMPT=0 GIT_NO_REPLACE_OBJECTS=1 GIT_NO_LAZY_FETCH=1

            lock_dir="$canon_dir/.git/sharpcoder-sync.lock"
            if ! mkdir -- "$lock_dir" 2>/dev/null; then
              printf 'CAS=rejected\nREASON=locked\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi
            scratch=$(mktemp -d "${TMPDIR:-/tmp}/sc-cas.XXXXXX")
            trap 'rm -rf -- "$scratch"; rmdir -- "$lock_dir" 2>/dev/null || true' EXIT

            cur_ws_id=$(sed -n 's/^workspace_id=//p' "$canon_dir/.git/sharpcoder-workspace" | head -n 1 || true)
            cur_base=$(git -C "$canon_dir" rev-parse --verify refs/sharpcoder/base 2>/dev/null || true)
            if [ "$cur_ws_id" != "$ws_id" ] || [ "$cur_base" != "$expected_base" ]; then
              printf 'CAS=rejected\nREASON=baseline_changed\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi

            base_tree=$(git -C "$canon_dir" rev-parse --verify "${expected_base}^{tree}")
            mkdir -p "$scratch/gd/objects/info" "$scratch/gd/refs"
            printf 'ref: refs/heads/main\n' > "$scratch/gd/HEAD"
            printf '[core]\n\trepositoryformatversion = 0\n\tfilemode = true\n' > "$scratch/gd/config"
            printf '%s\n' "$canon_dir/.git/objects" > "$scratch/gd/objects/info/alternates"
            GIT_INDEX_FILE="$scratch/index" git --git-dir="$scratch/gd" --work-tree="$canon_dir" read-tree "$base_tree"
            GIT_INDEX_FILE="$scratch/index" git --git-dir="$scratch/gd" --work-tree="$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null add -u
            GIT_INDEX_FILE="$scratch/index" git --git-dir="$scratch/gd" --work-tree="$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null add -A
            cur_tree=$(GIT_INDEX_FILE="$scratch/index" git --git-dir="$scratch/gd" write-tree)

            if [ "$cur_tree" != "$expected_tree" ]; then
              printf 'CAS=rejected\nREASON=worktree_changed_during_approval\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi

            # Promote objects & commit directly into canon_dir/.git so future reads never depend on scratch!
            GIT_INDEX_FILE="$scratch/index2" git --git-dir="$canon_dir/.git" --work-tree="$canon_dir" read-tree "$base_tree"
            GIT_INDEX_FILE="$scratch/index2" git --git-dir="$canon_dir/.git" --work-tree="$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null add -u
            GIT_INDEX_FILE="$scratch/index2" git --git-dir="$canon_dir/.git" --work-tree="$canon_dir" -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.autocrlf=false -c core.attributesFile=/dev/null add -A
            real_tree=$(GIT_INDEX_FILE="$scratch/index2" git --git-dir="$canon_dir/.git" write-tree)
            if [ "$real_tree" != "$expected_tree" ]; then
              printf 'CAS=rejected\nREASON=worktree_changed_during_approval\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi
            new_base=$(GIT_AUTHOR_NAME="SharpCoder" GIT_AUTHOR_EMAIL="sharpcoder@local" GIT_COMMITTER_NAME="SharpCoder" GIT_COMMITTER_EMAIL="sharpcoder@local" \
              git -C "$canon_dir" commit-tree "$real_tree" -p "$expected_base" -m "sharpcoder-pull-acknowledged")
            if ! git -C "$canon_dir" update-ref refs/sharpcoder/base "$new_base" "$expected_base"; then
              printf 'CAS=rejected\nREASON=cas_failed\nSHARPCODER_SYNC_END %s\n' "$nonce"
              exit 0
            fi
            printf 'CAS=advanced\nNEW_BASE=%s\nSHARPCODER_SYNC_END %s\n' "$new_base" "$nonce"
            """;

        try
        {
            var (ok, kv, err) = await RunFramedKeyValueScriptAsync(
                session,
                Script,
                [canonRemoteDir, workspaceId, expectedCurrentBaseSha, expectedSnapTree],
                RemoteCommandTimeout,
                ct).ConfigureAwait(false);
            if (!ok)
                return new RemoteCasResult(RemoteCasOutcome.UnknownAfterDispatch, null, err);

            var casState = kv.GetValueOrDefault("CAS", string.Empty);
            if (casState == "advanced" && kv.TryGetValue("NEW_BASE", out var newBase) && newBase.Length == 40)
                return new RemoteCasResult(RemoteCasOutcome.Advanced, newBase, null);
            if (casState == "rejected")
                return new RemoteCasResult(RemoteCasOutcome.DefinitelyNotAdvanced, null, kv.GetValueOrDefault("REASON", "rejected"));

            return new RemoteCasResult(RemoteCasOutcome.UnknownAfterDispatch, null, "Unrecognized CAS status.");
        }
        catch (OperationCanceledException)
        {
            return new RemoteCasResult(RemoteCasOutcome.UnknownAfterDispatch, null, "cancelled during remote CAS update");
        }
        catch (SshOperationException ex)
        {
            return new RemoteCasResult(RemoteCasOutcome.UnknownAfterDispatch, null, ex.Message);
        }
    }

    private async Task<bool> PromptPushApprovalAsync(
        string targetDisplay,
        string canonRemoteDir,
        SshPushOptions opts,
        SshFastImportBuildResult built,
        int excludedCount,
        IReadOnlyList<string> excludedSamples,
        RemotePushProbe probe,
        CancellationToken ct)
    {
        var accepted = false;
        await _prompter.PromptApprovalAsync(
            renderPreviewAndPrompt: () =>
            {
                SpectreWidgets.WriteBlankLine(_ui.RenderConsole);
                var lines = new List<string>
                {
                    $"  [dim]target:[/] [bold cyan]{Markup.Escape(TerminalSanitizer.SanitizeSingleLine(targetDisplay, 128))}[/]",
                    $"  [dim]remote dir:[/] {Markup.Escape(TerminalSanitizer.SanitizeSingleLine(canonRemoteDir, 200))} [dim](will become /ssh workdir)[/]",
                    $"  [dim]mode:[/] {(opts.HeadOnly ? "HEAD tree snapshot (no local commit history transferred)" : "working tree snapshot (no local commit history transferred)")}",
                    $"  [dim]files:[/] {built.FileCount:n0} ({built.TotalSourceBytes:n0} bytes, tree {built.ExpectedTreeOid[..12]})",
                    $"  [dim]action:[/] {(probe.Kind == RemoteTargetKind.SharpCoderWorkspace ? "[yellow]UPDATE EXISTING SHARPCODER WORKSPACE[/]" : "[green]CREATE FRESH REMOTE WORKSPACE[/]")}",
                };
                if (excludedCount > 0)
                {
                    var sample = string.Join(", ", excludedSamples.Select(Markup.Escape));
                    lines.Add($"  [dim]excluded:[/] {excludedCount:n0} sensitive/symlink/submodule file(s) ({sample})");
                }
                if (probe.Kind == RemoteTargetKind.SharpCoderWorkspace && (probe.HasUnacknowledgedChanges || probe.CollidingIgnoredCount > 0))
                {
                    lines.Add($"  [yellow]warning: --force will discard unacknowledged remote changes and/or {probe.CollidingIgnoredCount} ignored file(s)[/]");
                }

                var panel = new Panel(new Rows(lines.Select(l => new Markup(l))))
                {
                    Header = new PanelHeader(" 🔧 [yellow][[SSH]][/] [cyan]Workspace Push[/] ", Justify.Left),
                    Border = BoxBorder.Rounded,
                    BorderStyle = new Style(Color.Yellow),
                    Padding = new Padding(1, 0),
                    Expand = true,
                };
                SpectreWidgets.WriteWidget(_ui.RenderConsole, panel);
                SpectreWidgets.WriteBlankLine(_ui.RenderConsole);
                SpectreWidgets.WriteMarkup(_ui.RenderConsole, "[bold]Push workspace snapshot to remote host?[/] [dim][[y]]es  [[n]]o  (default: no)[/] ");
            },
            new HashSet<char>(['y', 'n']),
            'n',
            onAnswered: key =>
            {
                accepted = key == 'y';
                try
                {
                    SpectreWidgets.WriteMarkupLine(_ui.RenderConsole, accepted ? "[green]approved[/]" : "[red]cancelled[/]");
                    SpectreWidgets.WriteBlankLine(_ui.RenderConsole);
                }
                catch { }
            },
            ct).ConfigureAwait(false);
        return accepted;
    }

    private async Task<bool> PromptPullApprovalAsync(
        string targetDisplay,
        string canonRemoteDir,
        SshPullPackage pkg,
        IReadOnlyList<PlannedPullEntry> plan,
        IReadOnlyList<string> policyWarnings,
        SshPullOptions opts,
        string? saveFullDir,
        CancellationToken ct)
    {
        var accepted = false;
        await _prompter.PromptApprovalAsync(
            renderPreviewAndPrompt: () =>
            {
                var added = plan.Count(p => p.Manifest.Status == 'A' && p.Action != PullActionKind.SkipAlreadyApplied);
                var modified = plan.Count(p => p.Manifest.Status == 'M' && p.Action != PullActionKind.SkipAlreadyApplied);
                var deleted = plan.Count(p => p.Manifest.Status == 'D' && p.Action != PullActionKind.SkipAlreadyApplied);
                var skipped = plan.Count(p => p.Action == PullActionKind.SkipAlreadyApplied);
                var overrides = plan.Count(p => p.WasConflictOverride);

                SpectreWidgets.WriteBlankLine(_ui.RenderConsole);
                var lines = new List<string>
                {
                    $"  [dim]source:[/] [bold cyan]{Markup.Escape(TerminalSanitizer.SanitizeSingleLine(targetDisplay, 128))}[/]:{Markup.Escape(TerminalSanitizer.SanitizeSingleLine(canonRemoteDir, 180))}",
                    $"  [dim]changes:[/] [green]+{added}[/]  [yellow]~{modified}[/]  [red]-{deleted}[/]  [dim](={skipped} already applied, {pkg.TotalPayloadBytes:n0} bytes)[/]",
                    saveFullDir is not null
                        ? $"  [dim]destination:[/] save review files into '{Markup.Escape(opts.SaveDirectory!)}' (repo untouched; remote baseline unchanged)"
                        : $"  [dim]destination:[/] apply as uncommitted edits in local working tree ({(opts.NoAdvance ? "remote baseline unchanged" : "advance remote baseline on success")})",
                };
                if (pkg.Metadata.CommitsAhead > 0)
                    lines.Add($"  [dim]remote commits ahead of base:[/] {pkg.Metadata.CommitsAhead}");
                if (overrides > 0)
                    lines.Add($"  [yellow]warning: --force-overwrite will replace/delete {overrides} locally modified file(s)[/]");
                foreach (var w in policyWarnings.Take(6))
                    lines.Add($"  [yellow]policy file:[/] {Markup.Escape(TerminalSanitizer.SanitizeSingleLine(w, 160))}");

                foreach (var p in plan.Take(15))
                {
                    var tag = p.Action == PullActionKind.SkipAlreadyApplied ? "=" : p.Manifest.Status.ToString();
                    lines.Add($"  [dim]{tag}[/] {Markup.Escape(TerminalSanitizer.SanitizeSingleLine(p.Manifest.RelativePosixPath, 160))}");
                }
                if (plan.Count > 15)
                    lines.Add($"  [dim]… (+{plan.Count - 15} more file(s))[/]");

                var panel = new Panel(new Rows(lines.Select(l => new Markup(l))))
                {
                    Header = new PanelHeader(" 🔧 [yellow][[SSH]][/] [cyan]Workspace Pull[/] ", Justify.Left),
                    Border = BoxBorder.Rounded,
                    BorderStyle = new Style(Color.Yellow),
                    Padding = new Padding(1, 0),
                    Expand = true,
                };
                SpectreWidgets.WriteWidget(_ui.RenderConsole, panel);
                SpectreWidgets.WriteBlankLine(_ui.RenderConsole);
                SpectreWidgets.WriteMarkup(_ui.RenderConsole, "[bold]Apply remote changes locally?[/] [dim][[y]]es  [[n]]o  (default: no)[/] ");
            },
            new HashSet<char>(['y', 'n']),
            'n',
            onAnswered: key =>
            {
                accepted = key == 'y';
                try
                {
                    SpectreWidgets.WriteMarkupLine(_ui.RenderConsole, accepted ? "[green]approved[/]" : "[red]cancelled[/]");
                    SpectreWidgets.WriteBlankLine(_ui.RenderConsole);
                }
                catch { }
            },
            ct).ConfigureAwait(false);
        return accepted;
    }

    private static async Task ExtractBlobToPrivateTempAsync(
        FileStream pkgFs,
        long offset,
        int length,
        string tempPath,
        string mode,
        CancellationToken ct)
    {
        pkgFs.Position = offset;
        await using var outFs = SshLocalTransferPolicy.CreatePrivateNewFileStream(tempPath);
        var buf = new byte[Math.Min(65_536, Math.Max(1, length))];
        var remaining = length;
        while (remaining > 0)
        {
            var take = Math.Min(buf.Length, remaining);
            var n = await pkgFs.ReadAsync(buf.AsMemory(0, take), ct).ConfigureAwait(false);
            if (n <= 0)
                throw new EndOfStreamException("Unexpected EOF extracting blob from sync package.");
            await outFs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            remaining -= n;
        }
        await outFs.FlushAsync(ct).ConfigureAwait(false);

        if (!OperatingSystem.IsWindows())
        {
            var targetMode = mode == "100755"
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            File.SetUnixFileMode(tempPath, targetMode);
        }
    }

    private static async Task<(bool Ok, Dictionary<string, string> Kv, string? Error)> RunFramedKeyValueScriptAsync(
        ISshSession session,
        string script,
        IReadOnlyList<string> args,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var nonce = Guid.NewGuid().ToString("N");
        var normalizedScript = script.Replace("\r\n", "\n", StringComparison.Ordinal);
        var cmdBuilder = new StringBuilder();
        cmdBuilder.Append("sh -c ").Append(PosixQuote(normalizedScript)).Append(" _ ").Append(PosixQuote(nonce));
        foreach (var arg in args)
            cmdBuilder.Append(' ').Append(PosixQuote(arg));

        var res = await session.ExecuteAsync(
            cmdBuilder.ToString(),
            timeout,
            RemoteExecMaxChars,
            RemoteExecMaxRawBytes,
            ct).ConfigureAwait(false);

        if (res.Outcome != SshCommandOutcome.Exited)
            return (false, [], $"Remote sync command did not exit cleanly ({res.Outcome}).");
        if (res.StdoutCapped || res.StderrCapped || res.RawCapTriggered)
            return (false, [], "Remote sync output exceeded capture ceiling; aborting fail-closed.");
        if (res.ExitCode != 0)
        {
            var errDiag = TerminalSanitizer.SanitizeSingleLine(res.Stderr, 240);
            return (false, [], string.IsNullOrEmpty(errDiag)
                ? $"Remote sync script exited with status {res.ExitCode}."
                : $"Remote sync script exited with status {res.ExitCode}: {errDiag}");
        }

        var lines = res.Stdout.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var beginLine = SyncBeginPrefix + nonce;
        var endLine = SyncEndPrefix + nonce;
        var inFrame = false;
        var sawEnd = false;
        var kv = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (!inFrame)
            {
                if (line == beginLine)
                    inFrame = true;
                continue;
            }
            if (line == endLine)
            {
                sawEnd = true;
                break;
            }
            var eq = line.IndexOf('=');
            if (eq > 0 && !kv.TryAdd(line[..eq], line[(eq + 1)..]))
                return (false, [], $"Duplicate key '{TerminalSanitizer.SanitizeSingleLine(line[..eq], 32)}' in remote sync response.");
        }

        if (!inFrame || !sawEnd)
            return (false, [], "Remote sync protocol response was incomplete or missing framing sentinels.");

        return (true, kv, null);
    }

    private static string PosixQuote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static List<(string Mode, string Type, string Oid, string Path)> ParseNullDelimitedGitEntries(byte[] bytes)
    {
        var list = new List<(string, string, string, string)>();
        var pos = 0;
        while (pos < bytes.Length)
        {
            var nul = Array.IndexOf(bytes, (byte)0, pos);
            if (nul < 0) break;
            var rec = StrictUtf8.GetString(bytes, pos, nul - pos);
            pos = nul + 1;
            var tab = rec.IndexOf('\t');
            if (tab <= 0) continue;
            var meta = rec[..tab].Split(' ');
            var path = rec[(tab + 1)..];
            if (meta.Length >= 3)
                list.Add((meta[0], meta[1], meta[2], path));
        }
        return list;
    }

    private static List<(string Mode, string Path)> ParseNullDelimitedStageEntries(byte[] bytes)
    {
        var list = new List<(string, string)>();
        var pos = 0;
        while (pos < bytes.Length)
        {
            var nul = Array.IndexOf(bytes, (byte)0, pos);
            if (nul < 0) break;
            var rec = StrictUtf8.GetString(bytes, pos, nul - pos);
            pos = nul + 1;
            var tab = rec.IndexOf('\t');
            if (tab <= 0) continue;
            var meta = rec[..tab].Split(' ');
            var path = rec[(tab + 1)..];
            if (meta.Length >= 1)
                list.Add((meta[0], path));
        }
        return list;
    }

    private static IEnumerable<string> ParseNullDelimitedStrings(byte[] bytes)
    {
        var pos = 0;
        while (pos < bytes.Length)
        {
            var nul = Array.IndexOf(bytes, (byte)0, pos);
            if (nul < 0) break;
            yield return StrictUtf8.GetString(bytes, pos, nul - pos);
            pos = nul + 1;
        }
    }

    private static List<byte[]>? ParseCatFileBatch(byte[] stdoutBytes, IReadOnlyList<string> expectedOids, out string? error)
    {
        error = null;
        var result = new List<byte[]>(expectedOids.Count);
        var pos = 0;
        foreach (var oid in expectedOids)
        {
            var nl = Array.IndexOf(stdoutBytes, (byte)'\n', pos);
            if (nl < 0) { error = "Truncated git cat-file --batch header."; return null; }
            var line = Encoding.ASCII.GetString(stdoutBytes, pos, nl - pos);
            pos = nl + 1;
            var parts = line.Split(' ');
            if (parts.Length != 3 ||
                !string.Equals(parts[0], oid, StringComparison.OrdinalIgnoreCase) ||
                parts[1] != "blob" ||
                !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var len) ||
                len < 0)
            {
                error = $"Missing or unsupported Git object in cat-file --batch ({TerminalSanitizer.SanitizeSingleLine(line, 120)}).";
                return null;
            }
            if (pos + len + 1 > stdoutBytes.Length)
            {
                error = "Truncated blob payload in git cat-file --batch.";
                return null;
            }
            var blob = new byte[len];
            Buffer.BlockCopy(stdoutBytes, pos, blob, 0, len);
            pos += len;
            if (stdoutBytes[pos] != (byte)'\n')
            {
                error = "Malformed delimiter in git cat-file --batch.";
                return null;
            }
            pos++;
            result.Add(blob);
        }
        return result;
    }

    private static string SanitizeRepoSlug(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "repo";
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c is '.' or '_' or '-')
                sb.Append(c);
            else
                sb.Append('-');
        }
        var s = sb.ToString().Trim('-', '.');
        return string.IsNullOrEmpty(s) ? "repo" : (s.Length > 40 ? s[..40] : s);
    }

    private static string ComputeSha256Hex(string input) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private static async Task<string?> FindExistingRemoteProbeDirAsync(
        ISshSession session,
        string requestedDir,
        CancellationToken ct)
    {
        var trimmed = requestedDir.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('~'))
        {
            // ~ targets are expanded in POSIX shell; probe '.' (remote login home) via SFTP.
            try
            {
                var dot = await session.TrySftpLStatAsync(".", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (dot is { IsDirectory: true })
                    return ".";
            }
            catch { }
            return "/tmp";
        }

        var candidate = trimmed;
        for (var i = 0; i < 4 && !string.IsNullOrEmpty(candidate); i++)
        {
            try
            {
                var st = await session.TrySftpLStatAsync(candidate, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (st is { IsDirectory: true })
                    return candidate;
            }
            catch { }

            var slash = candidate.LastIndexOf('/');
            if (slash < 0)
                return ".";
            if (slash == 0)
            {
                candidate = "/";
                try
                {
                    var rootSt = await session.TrySftpLStatAsync("/", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    if (rootSt is { IsDirectory: true })
                        return "/";
                }
                catch { }
                break;
            }
            candidate = candidate[..slash];
        }
        return null;
    }

    private static string ResolvePhysicalDirectoryPath(string path)
    {
        var full = TrimTrailingSeparators(Path.GetFullPath(path));
        try
        {
            if (Directory.Exists(full))
            {
                var di = new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true);
                if (di is not null)
                    return TrimTrailingSeparators(Path.GetFullPath(di.FullName));
            }

            // Walk upward in case an ancestor like /var -> /private/var on macOS is a symlink.
            var parts = full.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            if (Path.IsPathRooted(full) && parts.Length > 0 && !OperatingSystem.IsWindows())
            {
                var cur = "/";
                foreach (var p in parts)
                {
                    cur = Path.Combine(cur, p);
                    if (Directory.Exists(cur))
                    {
                        var resolved = new DirectoryInfo(cur).ResolveLinkTarget(returnFinalTarget: true);
                        if (resolved is not null)
                            cur = TrimTrailingSeparators(Path.GetFullPath(resolved.FullName));
                    }
                }
                return cur;
            }
        }
        catch { }
        return full;
    }

    private static string TrimTrailingSeparators(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.Equals(fullPath, root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return fullPath;
        return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static SshSyncCommandResult Fail(string message) =>
        new(false, message);
}
