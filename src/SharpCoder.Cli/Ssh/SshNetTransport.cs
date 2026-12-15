using System.Collections.Immutable;
using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace SharpCoder.Cli;

/// <summary>
/// Production <see cref="ISshTransport"/> backed by <c>SSH.NET</c> (<c>Renci.SshNet</c>),
/// enforcing Phase 0 empirical constraints and Phase 2 review hardening:
/// <list type="bullet">
/// <item>One lifetime <see cref="SshHostKeyVerifier"/> per client (atomically latches first trusted
/// primary key and enforces it on every setup and live rekey until sockets close).</item>
/// <item>Abort-prompt-retry TOFU using the 90 s auth deadline and both interactivity gates.</item>
/// <item>MFA-preserving cascade (<c>publickey + keyboard-interactive</c> and <c>password + keyboard-interactive</c>),
/// winning-credential companion SFTP with zero second interactive prompts and no mutating startup probe.</item>
/// <item>Continuous <c>PipeStream</c> draining past raw cap, bounded off-thread command cleanup,
/// and generation revocation on hung exec/SFTP commits.</item>
/// </list>
/// </summary>
internal sealed class SshNetTransport : ISshTransport
{
    public const int MaxKexOnlyProbes = 1;
    public const int MaxAuthBearingConnects = 5;
    public const int MaxEncryptedKeyAttempts = 2;
    public const int MaxPasswordAttempts = 2;
    public const int MaxKeyboardInteractiveRounds = 8;
    public const int MaxKeyboardInteractiveChallengeChars = 4096;
    private static readonly TimeSpan TotalAuthBudget = TimeSpan.FromSeconds(90);

    public async Task<SshConnectOutcome> ConnectAsync(
        SshConnectRequest request,
        long generationId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var config = request.ResolvedConfig;
        var warnings = new List<string>(config.Warnings);
        var canPromptInteractively = request.IsInteractive && request.Prompter.CanPrompt;

        using var authBudgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        authBudgetCts.CancelAfter(TotalAuthBudget);
        var opCt = authBudgetCts.Token;

        var keyResourcesToDispose = new List<IDisposable>();
        char[]? reusablePassword = null;
        SshClient? primaryClient = null;
        SshHostKeyVerifier? primaryVerifier = null;
        SftpClient? sftpClient = null;
        SshHostKeyVerifier? companionVerifier = null;
        var transferredToSession = false;

        try
        {
            // 1. Discover agent identities (unless --ssh-no-agent)
            IPrivateKeySource? agentKeySource = null;
            if (!request.DisableAgent)
            {
                var agentQuery = await request.AgentClient.QueryIdentitiesAsync(opCt).ConfigureAwait(false);
                if (agentQuery.HasUnsupportedHardwareKeys && agentQuery.Identities.Count == 0)
                    warnings.Add("SSH agent holds only hardware (sk-*) keys, which are not supported in v1.");
                if (!string.IsNullOrWhiteSpace(agentQuery.Diagnostic))
                    warnings.Add(agentQuery.Diagnostic);

                agentKeySource = request.AgentClient.BuildKeySource(
                    agentQuery.Identities,
                    config.IdentitiesOnly,
                    config.IdentityFiles,
                    opCt);
            }

            // 2. Load normalized identity files (config.IdentityFiles already includes normalized CLI -i paths first)
            var candidateKeyPaths = CollectCandidateKeyPaths(request);
            var unencryptedKeys = new List<PrivateKeyFile>();
            var encryptedKeyPaths = new List<string>();
            var explicitNormalized = request.ExplicitIdentityFiles
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => Path.GetFullPath(EnvFile.ResolvePath(p.Trim())))
                .ToHashSet(StringComparer.Ordinal);

            foreach (var keyPath in candidateKeyPaths)
            {
                try
                {
                    var pk = new PrivateKeyFile(keyPath);
                    unencryptedKeys.Add(pk);
                    keyResourcesToDispose.Add(pk);
                }
                catch (SshPassPhraseNullOrEmptyException)
                {
                    encryptedKeyPaths.Add(keyPath);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    if (explicitNormalized.Contains(keyPath))
                        return new SshConnectOutcome.Failed($"SSH key file not found: '{TerminalSanitizer.SanitizeSingleLine(keyPath, 160)}'.");
                }
                catch (Exception ex) when (ex is SshException or IOException or UnauthorizedAccessException or FormatException)
                {
                    warnings.Add($"Skipping key '{TerminalSanitizer.SanitizeSingleLine(Path.GetFileName(keyPath), 64)}': {TerminalSanitizer.SanitizeSingleLine(ex.Message, 120)}");
                }
            }

            SshPinnedHostKey? pinnedKey = null;
            var kexProbeCount = 0;
            var authConnectCount = 0;
            var authMethod = SshAuthMethodKind.None;
            IPrivateKeySource? winningKeySource = null;
            Exception? lastAuthFailure = null;

            // 3. Stage 1: Non-interactive keys (+ KI when interactive so publickey+KI MFA works on one socket).
            //    If there are no non-interactive keys and no interactive prompter, fail early.
            if (agentKeySource is null && unencryptedKeys.Count == 0 && !canPromptInteractively)
            {
                return new SshConnectOutcome.Failed(
                    "No non-interactive SSH authentication methods (ssh-agent or unencrypted key) are available.");
            }

            var runStage1 = agentKeySource is not null || unencryptedKeys.Count > 0 || encryptedKeyPaths.Count == 0;
            while (runStage1)
            {
                var methods = new List<AuthenticationMethod>();
                if (agentKeySource is not null)
                    methods.Add(new PrivateKeyAuthenticationMethod(config.User, agentKeySource));
                if (unencryptedKeys.Count > 0)
                    methods.Add(new PrivateKeyAuthenticationMethod(config.User, unencryptedKeys.Cast<IPrivateKeySource>().ToArray()));

                var stage1HasPubKey = methods.Count > 0;
                if (canPromptInteractively)
                    methods.Add(new KeyboardInteractiveAuthenticationMethod(config.User));

                if (++authConnectCount > MaxAuthBearingConnects)
                    break;

                var tracker = new AuthTracker(agentKeySource is not null, unencryptedKeys.Count > 0);
                var attempt = await TryConnectPrimaryAsync(
                    config,
                    methods.ToArray(),
                    request.KnownHostsStore,
                    pinnedKey,
                    canPromptInteractively ? request.Prompter : null,
                    tracker,
                    opCt).ConfigureAwait(false);

                // Preserve host pin if host was already verified during KEX (even if auth failed)!
                if (attempt.ResolvedPin is not null)
                    pinnedKey ??= attempt.ResolvedPin;

                if (attempt.SecurityFailureInfo is not null)
                {
                    if (canPromptInteractively && attempt.SecurityFailureOutcome is KnownHostsOutcome.Mismatch or KnownHostsOutcome.Revoked)
                    {
                        await request.Prompter.ShowHostKeyConflictAsync(
                            attempt.SecurityFailureInfo,
                            attempt.SecurityFailureOutcome == KnownHostsOutcome.Revoked,
                            opCt).ConfigureAwait(false);
                    }
                    return new SshConnectOutcome.Failed(
                        attempt.ErrorMessage ?? "SSH host key verification failed.",
                        IsSecurityFailure: true,
                        SecurityFailureInfo: attempt.SecurityFailureInfo);
                }

                if (attempt.UnknownHostKeyInfo is not null)
                {
                    if (++kexProbeCount > MaxKexOnlyProbes)
                        return new SshConnectOutcome.Failed("SSH host key verification did not stabilize.", IsSecurityFailure: true);

                    authConnectCount--; // KEX-only probe did not spend an auth-bearing connect!
                    var decision = await ResolveUnknownHostKeyAsync(
                        attempt.UnknownHostKeyInfo,
                        config,
                        request.KnownHostsStore,
                        request.Prompter,
                        canPromptInteractively,
                        opCt).ConfigureAwait(false);

                    if (decision.Failure is not null)
                        return decision.Failure;

                    pinnedKey = decision.PinnedKey!;
                    continue;
                }

                if (attempt.Client is not null && attempt.Verifier is not null)
                {
                    primaryClient = attempt.Client;
                    primaryVerifier = attempt.Verifier;
                    pinnedKey = attempt.ResolvedPin!;
                    authMethod = ClassifyStage1Auth(tracker, stage1HasPubKey);
                    winningKeySource = authMethod == SshAuthMethodKind.SshAgent
                        ? agentKeySource
                        : unencryptedKeys.Count > 0
                            ? new CompositePrivateKeySource(unencryptedKeys)
                            : null;
                    break;
                }

                lastAuthFailure = attempt.Exception;
                if (attempt.WasCancelled)
                    return new SshConnectOutcome.Failed("SSH connection cancelled.", WasCancelled: true);

                if (attempt.Exception is not SshAuthenticationException)
                {
                    return new SshConnectOutcome.Failed(
                        TerminalSanitizer.SanitizeSingleLine(attempt.ErrorMessage ?? "SSH connection failed.", 240));
                }

                break;
            }

            // 4. Stage 2: Encrypted key files (interactive only)
            if (primaryClient is null && encryptedKeyPaths.Count > 0 && canPromptInteractively)
            {
                var attemptsRemaining = Math.Min(MaxEncryptedKeyAttempts, MaxAuthBearingConnects - authConnectCount);
                for (var keyIdx = 0; keyIdx < encryptedKeyPaths.Count && attemptsRemaining > 0; keyIdx++)
                {
                    var keyPath = encryptedKeyPaths[keyIdx];
                    var keyRetries = MaxEncryptedKeyAttempts;
                    while (attemptsRemaining > 0 && keyRetries > 0)
                    {
                        var passChars = await request.Prompter.PromptSecretAsync(
                            $"Passphrase for {Path.GetFileName(keyPath)}: ",
                            opCt).ConfigureAwait(false);
                        if (passChars is null)
                            break;

                        PrivateKeyFile? decrypted = null;
                        try
                        {
                            decrypted = new PrivateKeyFile(keyPath, new string(passChars));
                        }
                        catch (Exception ex) when (ex is SshPassPhraseNullOrEmptyException or SshException)
                        {
                            keyRetries--;
                            warnings.Add($"Could not unlock '{TerminalSanitizer.SanitizeSingleLine(Path.GetFileName(keyPath), 64)}' (incorrect passphrase or unsupported key format).");
                            continue;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
                        {
                            warnings.Add($"Unable to load key '{TerminalSanitizer.SanitizeSingleLine(Path.GetFileName(keyPath), 64)}': {TerminalSanitizer.SanitizeSingleLine(ex.Message, 120)}");
                            break;
                        }
                        finally
                        {
                            Array.Clear(passChars);
                        }

                        keyResourcesToDispose.Add(decrypted);

                        // Inner retry loop ONLY for at most 1 KEX-only TOFU probe if Stage 1 was skipped!
                        var keyAttemptDone = false;
                        while (!keyAttemptDone && attemptsRemaining > 0)
                        {
                            authConnectCount++;
                            attemptsRemaining--;

                            var methods = new AuthenticationMethod[]
                            {
                                new PrivateKeyAuthenticationMethod(config.User, decrypted),
                                new KeyboardInteractiveAuthenticationMethod(config.User),
                            };
                            var tracker = new AuthTracker(hasAgent: false, hasKeyFiles: true);
                            var attempt = await TryConnectPrimaryAsync(
                                config, methods, request.KnownHostsStore, pinnedKey, request.Prompter, tracker, opCt)
                                .ConfigureAwait(false);

                            if (attempt.ResolvedPin is not null)
                                pinnedKey ??= attempt.ResolvedPin;

                            if (attempt.SecurityFailureInfo is not null)
                            {
                                await request.Prompter.ShowHostKeyConflictAsync(
                                    attempt.SecurityFailureInfo,
                                    attempt.SecurityFailureOutcome == KnownHostsOutcome.Revoked,
                                    opCt).ConfigureAwait(false);
                                return new SshConnectOutcome.Failed(
                                    attempt.ErrorMessage ?? "SSH host key verification failed.",
                                    IsSecurityFailure: true,
                                    SecurityFailureInfo: attempt.SecurityFailureInfo);
                            }

                            if (attempt.UnknownHostKeyInfo is not null)
                            {
                                if (++kexProbeCount > MaxKexOnlyProbes)
                                    return new SshConnectOutcome.Failed("SSH host key verification did not stabilize.", IsSecurityFailure: true);

                                authConnectCount--;
                                attemptsRemaining++;
                                var decision = await ResolveUnknownHostKeyAsync(
                                    attempt.UnknownHostKeyInfo, config, request.KnownHostsStore, request.Prompter, canPromptInteractively, opCt)
                                    .ConfigureAwait(false);
                                if (decision.Failure is not null)
                                    return decision.Failure;
                                pinnedKey = decision.PinnedKey!;
                                continue;
                            }

                            keyAttemptDone = true;
                            if (attempt.Client is not null && attempt.Verifier is not null)
                            {
                                primaryClient = attempt.Client;
                                primaryVerifier = attempt.Verifier;
                                pinnedKey = attempt.ResolvedPin!;
                                authMethod = tracker.KeyboardInteractivePrompted
                                    ? SshAuthMethodKind.MultiFactor
                                    : SshAuthMethodKind.PublicKey;
                                winningKeySource = decrypted;
                                break;
                            }

                            lastAuthFailure = attempt.Exception;
                            if (attempt.WasCancelled)
                                return new SshConnectOutcome.Failed("SSH connection cancelled.", WasCancelled: true);

                            if (attempt.Exception is not SshAuthenticationException)
                            {
                                return new SshConnectOutcome.Failed(
                                    TerminalSanitizer.SanitizeSingleLine(attempt.ErrorMessage ?? "SSH connection failed.", 240));
                            }
                        }

                        if (primaryClient is not null)
                            break;
                        break; // Decrypted key was rejected by server; move to next key or password stage
                    }

                    if (primaryClient is not null)
                        break;
                }
            }

            // 5. Stage 3: Password fallback (interactive only)
            if (primaryClient is null && canPromptInteractively)
            {
                var attemptsRemaining = Math.Min(MaxPasswordAttempts, MaxAuthBearingConnects - authConnectCount);
                while (attemptsRemaining > 0)
                {
                    var pwChars = await request.Prompter.PromptSecretAsync(
                        $"Password for {config.User}@{config.HostName}: ",
                        opCt).ConfigureAwait(false);
                    if (pwChars is null)
                        break;

                    try
                    {
                        var pwStr = new string(pwChars);
                        while (attemptsRemaining > 0)
                        {
                            authConnectCount++;
                            attemptsRemaining--;
                            var methods = new AuthenticationMethod[]
                            {
                                new PasswordAuthenticationMethod(config.User, pwStr),
                                new KeyboardInteractiveAuthenticationMethod(config.User),
                            };
                            var tracker = new AuthTracker(hasAgent: false, hasKeyFiles: false);
                            var attempt = await TryConnectPrimaryAsync(
                                config, methods, request.KnownHostsStore, pinnedKey, request.Prompter, tracker, opCt)
                                .ConfigureAwait(false);

                            if (attempt.ResolvedPin is not null)
                                pinnedKey ??= attempt.ResolvedPin;

                            if (attempt.SecurityFailureInfo is not null)
                            {
                                Array.Clear(pwChars);
                                pwChars = null;
                                await request.Prompter.ShowHostKeyConflictAsync(
                                    attempt.SecurityFailureInfo,
                                    attempt.SecurityFailureOutcome == KnownHostsOutcome.Revoked,
                                    opCt).ConfigureAwait(false);
                                return new SshConnectOutcome.Failed(
                                    attempt.ErrorMessage ?? "SSH host key verification failed.",
                                    IsSecurityFailure: true,
                                    SecurityFailureInfo: attempt.SecurityFailureInfo);
                            }

                            if (attempt.UnknownHostKeyInfo is not null)
                            {
                                if (++kexProbeCount > MaxKexOnlyProbes)
                                    return new SshConnectOutcome.Failed("SSH host key verification did not stabilize.", IsSecurityFailure: true);

                                authConnectCount--;
                                attemptsRemaining++;
                                var decision = await ResolveUnknownHostKeyAsync(
                                    attempt.UnknownHostKeyInfo, config, request.KnownHostsStore, request.Prompter, canPromptInteractively, opCt)
                                    .ConfigureAwait(false);
                                if (decision.Failure is not null)
                                    return decision.Failure;
                                pinnedKey = decision.PinnedKey!;
                                continue;
                            }

                            if (attempt.Client is not null && attempt.Verifier is not null)
                            {
                                primaryClient = attempt.Client;
                                primaryVerifier = attempt.Verifier;
                                pinnedKey = attempt.ResolvedPin!;
                                authMethod = tracker.KeyboardInteractivePrompted
                                    ? SshAuthMethodKind.MultiFactor
                                    : SshAuthMethodKind.Password;
                                reusablePassword = pwChars;
                                pwChars = null;
                                break;
                            }

                            lastAuthFailure = attempt.Exception;
                            if (attempt.WasCancelled)
                                return new SshConnectOutcome.Failed("SSH connection cancelled.", WasCancelled: true);

                            if (attempt.Exception is not SshAuthenticationException)
                            {
                                return new SshConnectOutcome.Failed(
                                    TerminalSanitizer.SanitizeSingleLine(attempt.ErrorMessage ?? "SSH connection failed.", 240));
                            }
                            break;
                        }

                        if (primaryClient is not null)
                            break;
                    }
                    finally
                    {
                        if (pwChars is not null)
                            Array.Clear(pwChars);
                    }
                }
            }

            if (primaryClient is null || primaryVerifier is null || pinnedKey is null)
            {
                var msg = lastAuthFailure is not null
                    ? $"SSH authentication failed: {TerminalSanitizer.SanitizeSingleLine(lastAuthFailure.Message, 200)}"
                    : "SSH authentication failed.";
                return new SshConnectOutcome.Failed(msg);
            }

            if (primaryVerifier.SecurityFailureInfo is not null)
            {
                return new SshConnectOutcome.Failed(
                    primaryVerifier.SecurityDiagnostic ?? "SSH host key verification failed during setup.",
                    IsSecurityFailure: true,
                    SecurityFailureInfo: primaryVerifier.SecurityFailureInfo);
            }

            // 6. Companion SftpClient (replays ONLY the winning non-MFA credential; zero interactive prompts;
            //    zero mutating startup rename probe!)
            string? sftpNotice = null;
            if (authMethod is SshAuthMethodKind.SshAgent or SshAuthMethodKind.PublicKey or SshAuthMethodKind.Password)
            {
                var companionMethod = BuildWinningCompanionMethod(config.User, authMethod, winningKeySource, reusablePassword);
                if (companionMethod is not null)
                {
                    var sftpCi = new ConnectionInfo(config.HostName, config.Port, config.User, companionMethod)
                    {
                        Timeout = TimeSpan.FromSeconds(config.ConnectTimeoutSeconds),
                        RetryAttempts = 1,
                    };
                    var candidateSftp = new SftpClient(sftpCi);
                    if (config.ServerAliveIntervalSeconds > 0)
                        candidateSftp.KeepAliveInterval = TimeSpan.FromSeconds(config.ServerAliveIntervalSeconds);

                    companionVerifier = new SshHostKeyVerifier(config, request.KnownHostsStore, requiredPin: pinnedKey);
                    candidateSftp.HostKeyReceived += companionVerifier.OnHostKeyReceived;

                    try
                    {
                        using var cancelReg = opCt.Register(() => Task.Run(() => { try { candidateSftp.Disconnect(); } catch { } }));
                        await candidateSftp.ConnectAsync(opCt).ConfigureAwait(false);
                        if (companionVerifier.SecurityFailureInfo is not null)
                            throw new SshConnectionException("Companion SFTP host key verification failed.");
                        sftpClient = candidateSftp;
                    }
                    catch (Exception) when (companionVerifier.SecurityFailureInfo is not null)
                    {
                        try { candidateSftp.Dispose(); } catch { }
                        if (canPromptInteractively)
                        {
                            await request.Prompter.ShowHostKeyConflictAsync(
                                companionVerifier.SecurityFailureInfo,
                                companionVerifier.SecurityFailureOutcome == KnownHostsOutcome.Revoked,
                                opCt).ConfigureAwait(false);
                        }
                        return new SshConnectOutcome.Failed(
                            "Companion SFTP host key did not match the pinned SSH connection key — aborted.",
                            IsSecurityFailure: true,
                            SecurityFailureInfo: companionVerifier.SecurityFailureInfo);
                    }
                    catch (Exception) when (opCt.IsCancellationRequested)
                    {
                        try { candidateSftp.Dispose(); } catch { }
                        return new SshConnectOutcome.Failed("SSH connection cancelled.", WasCancelled: true);
                    }
                    catch (SshAuthenticationException ex)
                    {
                        try { candidateSftp.Dispose(); } catch { }
                        companionVerifier = null;
                        sftpNotice = $"Connected via SSH (SFTP companion authentication failed: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 120)} — only ssh_exec is active).";
                    }
                    catch (Exception ex) when (ex is SshException or IOException or SocketException or TimeoutException)
                    {
                        try { candidateSftp.Dispose(); } catch { }
                        companionVerifier = null;
                        sftpNotice = $"Connected via SSH (SFTP subsystem unavailable: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 120)} — only ssh_exec is active).";
                    }
                }
            }
            else
            {
                sftpNotice = "Connected via SSH (SFTP skipped after interactive/2FA auth to avoid a second challenge — only ssh_exec is active).";
            }

            // Final pre-publish check on both verifiers & deadline!
            opCt.ThrowIfCancellationRequested();
            if (primaryVerifier.SecurityFailureInfo is not null || companionVerifier?.SecurityFailureInfo is not null)
            {
                var info = primaryVerifier.SecurityFailureInfo ?? companionVerifier!.SecurityFailureInfo;
                return new SshConnectOutcome.Failed(
                    "SSH host key security failure detected prior to session activation.",
                    IsSecurityFailure: true,
                    SecurityFailureInfo: info);
            }

            var session = new SshNetSession(
                generationId,
                pinnedKey,
                config,
                authMethod,
                primaryClient,
                primaryVerifier,
                sftpClient,
                companionVerifier);

            transferredToSession = true;
            return new SshConnectOutcome.Succeeded(
                session,
                authMethod,
                SftpAvailable: sftpClient is not null,
                sftpNotice,
                warnings);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new SshConnectOutcome.Failed("SSH connection cancelled.", WasCancelled: true);
        }
        catch (OperationCanceledException)
        {
            return new SshConnectOutcome.Failed("SSH authentication timed out after 90 seconds.", WasCancelled: false);
        }
        finally
        {
            if (reusablePassword is not null)
                Array.Clear(reusablePassword);

            foreach (var res in keyResourcesToDispose)
            {
                try { res.Dispose(); } catch { }
            }

            if (!transferredToSession)
            {
                if (sftpClient is not null)
                {
                    try { sftpClient.Disconnect(); } catch { }
                    try { sftpClient.Dispose(); } catch { }
                }
                if (primaryClient is not null)
                {
                    try { primaryClient.Disconnect(); } catch { }
                    try { primaryClient.Dispose(); } catch { }
                }
            }
        }
    }

    private static async Task<PrimaryAttemptResult> TryConnectPrimaryAsync(
        SshResolvedConfig config,
        AuthenticationMethod[] methods,
        IKnownHostsStore knownHostsStore,
        SshPinnedHostKey? pinnedKey,
        ISshAuthPrompter? prompter,
        AuthTracker tracker,
        CancellationToken opCt)
    {
        var ci = new ConnectionInfo(config.HostName, config.Port, config.User, methods)
        {
            Timeout = TimeSpan.FromSeconds(config.ConnectTimeoutSeconds),
            RetryAttempts = 1,
        };

        var client = new SshClient(ci);
        if (config.ServerAliveIntervalSeconds > 0)
            client.KeepAliveInterval = TimeSpan.FromSeconds(config.ServerAliveIntervalSeconds);

        // ONE lifetime verifier installed before ConnectAsync; atomically pins first trusted key!
        var verifier = new SshHostKeyVerifier(config, knownHostsStore, requiredPin: pinnedKey);
        client.HostKeyReceived += verifier.OnHostKeyReceived;

        using var attemptAbortCts = CancellationTokenSource.CreateLinkedTokenSource(opCt);
        var kiAbortedByUser = false;

        foreach (var m in methods)
        {
            if (m is KeyboardInteractiveAuthenticationMethod ki)
            {
                var roundCount = 0;
                ki.AuthenticationPrompt += (_, e) =>
                {
                    tracker.KeyboardInteractivePrompted = true;
                    if (++roundCount > MaxKeyboardInteractiveRounds || prompter is null || attemptAbortCts.IsCancellationRequested)
                    {
                        kiAbortedByUser = true;
                        attemptAbortCts.Cancel();
                        return;
                    }

                    if (e.Prompts.Count > TerminalSshAuthPrompter.MaxKeyboardInteractiveFields)
                    {
                        kiAbortedByUser = true;
                        attemptAbortCts.Cancel();
                        return;
                    }

                    var name = TerminalSanitizer.SanitizeSingleLine(e.Username, 64);
                    var instr = e.Instruction.Length > MaxKeyboardInteractiveChallengeChars
                        ? e.Instruction[..MaxKeyboardInteractiveChallengeChars]
                        : e.Instruction;
                    var promptLabels = e.Prompts.Select(p => p.Request).ToArray();

                    var promptDto = new SshKeyboardInteractivePrompt(name, instr, promptLabels);
                    char[][]? answers = null;
                    try
                    {
                        answers = tracker.BrokerChannel is not null
                            ? tracker.BrokerChannel.RequestKeyboardInteractiveAsync(promptDto, attemptAbortCts.Token).GetAwaiter().GetResult()
                            : prompter.PromptKeyboardInteractiveAsync(promptDto, attemptAbortCts.Token).GetAwaiter().GetResult();

                        if (answers is null)
                        {
                            kiAbortedByUser = true;
                            attemptAbortCts.Cancel();
                            return;
                        }

                        for (var i = 0; i < e.Prompts.Count; i++)
                            e.Prompts[i].Response = i < answers.Length ? new string(answers[i]) : string.Empty;
                    }
                    catch
                    {
                        kiAbortedByUser = true;
                        try { attemptAbortCts.Cancel(); } catch { }
                    }
                    finally
                    {
                        if (answers is not null)
                        {
                            foreach (var a in answers)
                                Array.Clear(a);
                        }
                    }
                };
            }
        }

        try
        {
            using var cancelReg = attemptAbortCts.Token.Register(() => Task.Run(() => { try { client.Disconnect(); } catch { } }));

            if (prompter is not null && methods.OfType<KeyboardInteractiveAuthenticationMethod>().Any())
            {
                var broker = new SshForegroundPromptBroker();
                await broker.RunWithBrokerAsync<object?>(prompter, async ch =>
                {
                    tracker.BrokerChannel = ch;
                    await client.ConnectAsync(attemptAbortCts.Token).ConfigureAwait(false);
                    return null;
                }, attemptAbortCts.Token).ConfigureAwait(false);
            }
            else
            {
                await client.ConnectAsync(attemptAbortCts.Token).ConfigureAwait(false);
            }

            if (verifier.SecurityFailureInfo is not null)
            {
                try { client.Disconnect(); } catch { }
                try { client.Dispose(); } catch { }
                return new PrimaryAttemptResult(
                    null, null, verifier.PinnedKey, null, verifier.SecurityFailureInfo, verifier.SecurityFailureOutcome,
                    verifier.SecurityDiagnostic ?? "SSH host key verification failed.", null, WasCancelled: false);
            }

            return new PrimaryAttemptResult(
                client, verifier, verifier.PinnedKey, null, null, default, null, null, WasCancelled: false);
        }
        catch (OperationCanceledException)
        {
            try { client.Disconnect(); } catch { }
            try { client.Dispose(); } catch { }
            if (kiAbortedByUser && !opCt.IsCancellationRequested)
            {
                return new PrimaryAttemptResult(
                    null, null, verifier.PinnedKey, null, null, default,
                    "Keyboard-interactive authentication declined or exceeded round limit.",
                    new SshAuthenticationException("Keyboard-interactive authentication aborted."), WasCancelled: false);
            }
            return new PrimaryAttemptResult(null, null, verifier.PinnedKey, null, null, default, "Cancelled", null, WasCancelled: true);
        }
        catch (Exception ex)
        {
            try { client.Disconnect(); } catch { }
            try { client.Dispose(); } catch { }

            if (verifier.SecurityFailureInfo is not null)
            {
                return new PrimaryAttemptResult(
                    null, null, verifier.PinnedKey, null, verifier.SecurityFailureInfo, verifier.SecurityFailureOutcome,
                    verifier.SecurityDiagnostic ?? TerminalSanitizer.SanitizeSingleLine(ex.Message, 200), ex, WasCancelled: false);
            }

            if (verifier.UnknownHostKeyInfo is not null)
            {
                return new PrimaryAttemptResult(
                    null, null, null, verifier.UnknownHostKeyInfo, null, default, null, ex, WasCancelled: false);
            }

            if (opCt.IsCancellationRequested)
                return new PrimaryAttemptResult(null, null, verifier.PinnedKey, null, null, default, "Cancelled", ex, WasCancelled: true);

            if (kiAbortedByUser)
            {
                return new PrimaryAttemptResult(
                    null, null, verifier.PinnedKey, null, null, default,
                    "Keyboard-interactive authentication declined or exceeded round limit.",
                    new SshAuthenticationException("Keyboard-interactive authentication aborted."), WasCancelled: false);
            }

            return new PrimaryAttemptResult(
                null, null, verifier.PinnedKey, null, null, default,
                TerminalSanitizer.SanitizeSingleLine(ex.Message, 240), ex, WasCancelled: false);
        }
    }

    private static async Task<(SshPinnedHostKey? PinnedKey, SshConnectOutcome.Failed? Failure)> ResolveUnknownHostKeyAsync(
        SshHostKeyInfo info,
        SshResolvedConfig config,
        IKnownHostsStore store,
        ISshAuthPrompter prompter,
        bool canPromptInteractively,
        CancellationToken opCt)
    {
        if (config.StrictHostKeyChecking == SshStrictHostKeyChecking.Yes)
        {
            return (null, new SshConnectOutcome.Failed(
                $"Host key for {info.DisplayHost}:{info.Port} ({info.FingerprintSha256}) is unknown and StrictHostKeyChecking=yes refuses new hosts.",
                IsSecurityFailure: true));
        }

        if (!canPromptInteractively)
        {
            return (null, new SshConnectOutcome.Failed(
                $"Host key for {info.DisplayHost}:{info.Port} ({info.FingerprintSha256}) is not in known_hosts; interactive verification is required.",
                IsSecurityFailure: true));
        }

        var decision = await prompter.ConfirmUnknownHostKeyAsync(
            info,
            store.CanSave,
            config.StrictHostKeyChecking,
            opCt).ConfigureAwait(false);

        if (decision is not (SshHostKeyDecision.TrustAndSave or SshHostKeyDecision.TrustOnce))
            return (null, new SshConnectOutcome.Failed("Host key verification declined by user."));

        var blobCopy = info.PublicKeyBlob.ToArray();
        if (decision == SshHostKeyDecision.TrustAndSave)
        {
            var saveResult = await store.TrustAndSaveAsync(config, info.KeyAlgorithm, blobCopy, opCt)
                .ConfigureAwait(false);
            if (saveResult.Outcome != KnownHostsOutcome.Trusted)
            {
                if (saveResult.Outcome is KnownHostsOutcome.Mismatch or KnownHostsOutcome.Revoked)
                {
                    await prompter.ShowHostKeyConflictAsync(
                        info with
                        {
                            ConflictSource = saveResult.MatchedSource,
                            ConflictLine = saveResult.MatchedLine,
                            ConflictFingerprintSha256 = saveResult.ConflictFingerprintSha256,
                        },
                        isRevoked: saveResult.Outcome == KnownHostsOutcome.Revoked,
                        opCt).ConfigureAwait(false);
                }

                return (null, new SshConnectOutcome.Failed(
                    saveResult.Diagnostic ?? "Failed to save trusted host key.",
                    IsSecurityFailure: true));
            }
        }
        else
        {
            var candidatePin = SshPinnedHostKey.Create(config.HostName, config.Port, info.KeyType, blobCopy);
            var reval = store.RevalidateOnceApproval(config, candidatePin);
            if (reval.Outcome != KnownHostsOutcome.Trusted)
            {
                return (null, new SshConnectOutcome.Failed(
                    reval.Diagnostic ?? "Host key conflict detected during [o]nce revalidation.",
                    IsSecurityFailure: true));
            }
        }

        return (SshPinnedHostKey.Create(config.HostName, config.Port, info.KeyType, blobCopy), null);
    }

    private static AuthenticationMethod? BuildWinningCompanionMethod(
        string user,
        SshAuthMethodKind authMethod,
        IPrivateKeySource? winningKeySource,
        char[]? password) =>
        authMethod switch
        {
            SshAuthMethodKind.SshAgent or SshAuthMethodKind.PublicKey when winningKeySource is not null =>
                new PrivateKeyAuthenticationMethod(user, winningKeySource),
            SshAuthMethodKind.Password when password is not null =>
                new PasswordAuthenticationMethod(user, new string(password)),
            _ => null,
        };

    private static List<string> CollectCandidateKeyPaths(SshConnectRequest request)
    {
        // ResolvedConfig.IdentityFiles already includes normalized CLI -i paths followed by config IdentityFiles.
        var list = new List<string>(request.ResolvedConfig.IdentityFiles);
        if (!request.ResolvedConfig.IdentitiesOnly &&
            request.ExplicitIdentityFiles.Count == 0 &&
            !request.ResolvedConfig.IdentityFiles.Any())
        {
            var defaults = request.DefaultIdentityPathsOverride ?? GetDefaultIdentityPaths(request.TrustedUserProfile);
            foreach (var p in defaults)
            {
                if (!list.Contains(p, StringComparer.Ordinal))
                    list.Add(p);
            }
        }
        return list;
    }

    private static string[] GetDefaultIdentityPaths(string? trustedUserProfile)
    {
        var home = !string.IsNullOrWhiteSpace(trustedUserProfile)
            ? trustedUserProfile
            : EnvFile.ResolvePath("~");
        var sshDir = Path.Combine(home, ".ssh");
        return
        [
            Path.Combine(sshDir, "id_ed25519"),
            Path.Combine(sshDir, "id_ecdsa"),
            Path.Combine(sshDir, "id_rsa"),
        ];
    }

    private static SshAuthMethodKind ClassifyStage1Auth(AuthTracker tracker, bool hadPubKey)
    {
        if (tracker.KeyboardInteractivePrompted)
            return hadPubKey ? SshAuthMethodKind.MultiFactor : SshAuthMethodKind.KeyboardInteractive;
        if (tracker.HasAgent)
            return SshAuthMethodKind.SshAgent;
        return SshAuthMethodKind.PublicKey;
    }

    private sealed class CompositePrivateKeySource(IEnumerable<IPrivateKeySource> sources) : IPrivateKeySource
    {
        public IReadOnlyCollection<Renci.SshNet.Security.HostAlgorithm> HostKeyAlgorithms { get; } =
            sources.SelectMany(s => s.HostKeyAlgorithms).ToArray();
    }

    private sealed class AuthTracker(bool hasAgent, bool hasKeyFiles)
    {
        public bool HasAgent { get; } = hasAgent;
        public bool HasKeyFiles { get; } = hasKeyFiles;
        public bool KeyboardInteractivePrompted { get; set; }
        public ISshInteractivePromptChannel? BrokerChannel { get; set; }
    }

    private sealed record PrimaryAttemptResult(
        SshClient? Client,
        SshHostKeyVerifier? Verifier,
        SshPinnedHostKey? ResolvedPin,
        SshHostKeyInfo? UnknownHostKeyInfo,
        SshHostKeyInfo? SecurityFailureInfo,
        KnownHostsOutcome SecurityFailureOutcome,
        string? ErrorMessage,
        Exception? Exception,
        bool WasCancelled);
}

/// <summary>
/// Single lifetime <c>HostKeyReceived</c> verifier attached to an SSH/SFTP client before connecting
/// and kept installed until socket teardown. Atomically captures the first trusted primary key and
/// enforces that exact pin on every subsequent key exchange or rekey.
/// </summary>
internal sealed class SshHostKeyVerifier(
    SshResolvedConfig config,
    IKnownHostsStore store,
    SshPinnedHostKey? requiredPin)
{
    private SshPinnedHostKey? _pinnedKey = requiredPin;
    private Action<string>? _liveSecurityAbort;

    public SshPinnedHostKey? PinnedKey => Volatile.Read(ref _pinnedKey);
    public SshHostKeyInfo? UnknownHostKeyInfo { get; private set; }
    public SshHostKeyInfo? SecurityFailureInfo { get; private set; }
    public KnownHostsOutcome SecurityFailureOutcome { get; private set; }
    public string? SecurityDiagnostic { get; private set; }

    public void AttachLiveAbort(Action<string> onLiveSecurityAbort) =>
        Volatile.Write(ref _liveSecurityAbort, onLiveSecurityAbort);

    public void OnHostKeyReceived(object? sender, HostKeyEventArgs e)
    {
        // Phase 0 invariant: HostKeyEventArgs..ctor initializes CanTrust = true!
        e.CanTrust = false;

        if (!AppOwnedKnownHostsStore.TryExtractKeyType(e.HostKey, out var keyType))
        {
            LatchSecurityFailure(KnownHostsOutcome.Unsupported, BuildInfo(e, "unknown", null), "Server presented an unsupported host key structure.");
            return;
        }

        var currentPin = Volatile.Read(ref _pinnedKey);
        var check = store.Check(config, e.HostKeyName, e.HostKey, requiredGenerationPin: currentPin);

        if (check.Outcome == KnownHostsOutcome.Trusted)
        {
            var candidate = SshPinnedHostKey.Create(config.HostName, config.Port, keyType, e.HostKey);
            var existing = Interlocked.CompareExchange(ref _pinnedKey, candidate, null);
            if (existing is null || existing.Matches(config.HostName, config.Port, keyType, e.HostKey))
            {
                e.CanTrust = true;
                return;
            }

            LatchSecurityFailure(
                KnownHostsOutcome.Mismatch,
                BuildInfo(e, keyType, check),
                "SSH rekey presented a different host key than the generation pin.");
            return;
        }

        if (check.Outcome == KnownHostsOutcome.Unknown && currentPin is null)
        {
            UnknownHostKeyInfo = BuildInfo(e, keyType, check);
            return;
        }

        LatchSecurityFailure(
            check.Outcome,
            BuildInfo(e, keyType, check),
            check.Diagnostic ?? "SSH host key verification failed.");
    }

    private void LatchSecurityFailure(KnownHostsOutcome outcome, SshHostKeyInfo info, string diagnostic)
    {
        SecurityFailureOutcome = outcome;
        SecurityFailureInfo = info;
        SecurityDiagnostic = diagnostic;
        Volatile.Read(ref _liveSecurityAbort)?.Invoke(diagnostic);
    }

    private SshHostKeyInfo BuildInfo(HostKeyEventArgs e, string keyType, KnownHostsCheckResult? check) =>
        new(
            CanonicalHost: AppOwnedKnownHostsStore.NormalizeCanonicalHost(config.HostName),
            DisplayHost: config.HostName,
            Port: config.Port,
            KeyType: keyType,
            KeyAlgorithm: TerminalSanitizer.SanitizeSingleLine(e.HostKeyName, 64),
            PublicKeyBlob: ImmutableArray.Create(e.HostKey),
            KeyLengthBits: e.KeyLength,
            FingerprintSha256: e.FingerPrintSHA256,
            ConflictSource: check?.MatchedSource,
            ConflictLine: check?.MatchedLine,
            ConflictFingerprintSha256: check?.ConflictFingerprintSha256,
            ExistingKeyTypes: check?.ExistingKeyTypes);
}

/// <summary>Live SSH.NET-backed session bound to a single <see cref="SshConnectionGeneration"/>.</summary>
internal sealed class SshNetSession : ISshSession
{
    private const int ChannelCloseTimeoutMs = 3_000;
    private const short PrivateFileDecimalOctalMode = 600; // SSH.NET ChangePermissions uses decimal-encoded octal!

    private readonly SshClient _sshClient;
    private readonly SshHostKeyVerifier _primaryVerifier;
    private readonly SftpClient? _sftpClient;
    private readonly SshHostKeyVerifier? _companionVerifier;
    private readonly SemaphoreSlim _sftpGate = new(1, 1);
    private int _disposed;
    private int _lossRaised;
    private volatile bool _sftpDead;
    private volatile bool _sftpSupportsPosixRename = true;

    public SshNetSession(
        long generationId,
        SshPinnedHostKey pinnedHostKey,
        SshResolvedConfig config,
        SshAuthMethodKind authMethod,
        SshClient sshClient,
        SshHostKeyVerifier primaryVerifier,
        SftpClient? sftpClient,
        SshHostKeyVerifier? companionVerifier)
    {
        GenerationId = generationId;
        PinnedHostKey = pinnedHostKey;
        Config = config;
        AuthMethod = authMethod;
        _sshClient = sshClient;
        _primaryVerifier = primaryVerifier;
        _sftpClient = sftpClient;
        _companionVerifier = companionVerifier;

        _primaryVerifier.AttachLiveAbort(OnSecurityAbort);
        _sshClient.ErrorOccurred += OnPrimaryErrorOccurred;
        if (_sftpClient is not null)
        {
            _companionVerifier?.AttachLiveAbort(OnSecurityAbort);
            _sftpClient.ErrorOccurred += OnCompanionErrorOccurred;
        }
    }

    public long GenerationId { get; }
    public SshPinnedHostKey PinnedHostKey { get; }
    public SshResolvedConfig Config { get; }
    public SshAuthMethodKind AuthMethod { get; }
    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _lossRaised) == 0 && _sshClient.IsConnected;
    public bool SftpAvailable => _sftpClient is not null && !_sftpDead && IsConnected && _sftpClient.IsConnected;
    public bool SftpSupportsPosixRename => _sftpSupportsPosixRename;

    public event Action<long, string>? TransportLost;

    public async Task<SshExecResult> ExecuteAsync(
        string command,
        TimeSpan timeout,
        int maxCharsPerStream,
        int maxRawBytesPerStream,
        CancellationToken ct)
    {
        EnsureConnected();

        var cmd = _sshClient.CreateCommand(command, Encoding.UTF8);
        using var execCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        execCts.CancelAfter(timeout);

        var stdoutCollector = new BoundedStreamCollector(maxCharsPerStream, maxRawBytesPerStream);
        var stderrCollector = new BoundedStreamCollector(maxCharsPerStream, maxRawBytesPerStream);

        using var rawCapCts = new CancellationTokenSource();
        using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(execCts.Token, rawCapCts.Token);

        Task execTask;
        try
        {
            // Bound channel open + exec startup against execCts so a stalled open cannot hang indefinitely.
            execTask = await Task.Run<Task>(() => cmd.ExecuteAsync(combinedCts.Token), execCts.Token)
                .WaitAsync(execCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ScheduleAbortCommand(cmd);
            return new SshExecResult(SshCommandOutcome.Cancelled, null, "", "", 0, 0, false, false, false);
        }
        catch (OperationCanceledException)
        {
            ScheduleAbortCommand(cmd);
            RevokeAndAbort();
            return new SshExecResult(SshCommandOutcome.TimedOut, null, "", "", 0, 0, false, false, false, Diagnostic: "Timed out opening remote exec channel.");
        }
        catch (Exception ex) when (ex is SshException or IOException or SocketException or ObjectDisposedException)
        {
            ScheduleAbortCommand(cmd);
            if (!_sshClient.IsConnected)
                RaiseLoss("SSH connection lost while starting command.");
            throw new SshOperationException($"Failed to start remote command: {ex.Message}", isTransportLost: !_sshClient.IsConnected, inner: ex);
        }

        // Drain BOTH streams continuously on parallel tasks (keep discarding past raw cap until EOF!).
        var drainOutTask = Task.Run(() => DrainPipeStream(cmd.OutputStream, stdoutCollector, rawCapCts), CancellationToken.None);
        var drainErrTask = Task.Run(() => DrainPipeStream(cmd.ExtendedOutputStream, stderrCollector, rawCapCts), CancellationToken.None);

        var timedOut = false;
        var cancelled = false;
        var transportLost = false;
        string? nonTransportDiagnostic = null;
        Exception? execException = null;

        try
        {
            await execTask.WaitAsync(combinedCts.Token).ConfigureAwait(false);
        }
        catch (SshOperationTimeoutException)
        {
            timedOut = !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested)
                cancelled = true;
            else if (!rawCapCts.IsCancellationRequested)
                timedOut = true;
        }
        catch (Exception ex) when (ex is SshConnectionException or SocketException or IOException or ObjectDisposedException)
        {
            transportLost = true;
            execException = ex;
        }
        catch (SshException ex)
        {
            execException = ex;
            nonTransportDiagnostic = TerminalSanitizer.SanitizeSingleLine(ex.Message, 200);
            if (!_sshClient.IsConnected)
                transportLost = true;
        }

        var cleanupOk = timedOut || cancelled || rawCapCts.IsCancellationRequested
            ? await TryCancelAndDisposeCommandAsync(cmd).ConfigureAwait(false)
            : await TryDisposeCommandBoundedAsync(cmd).ConfigureAwait(false);

        if (!cleanupOk)
        {
            RevokeAndAbort();
            transportLost = true;
        }

        // Only finalize collectors once BOTH drain tasks have finished owning them!
        var drainsJoined = false;
        try
        {
            await Task.WhenAll(drainOutTask, drainErrTask)
                .WaitAsync(TimeSpan.FromMilliseconds(ChannelCloseTimeoutMs))
                .ConfigureAwait(false);
            drainsJoined = true;
        }
        catch (TimeoutException)
        {
            RevokeAndAbort();
            transportLost = true;
        }

        if (transportLost)
            RaiseLoss(execException?.Message ?? "SSH connection lost during command execution.");

        var rawCapTriggered = rawCapCts.IsCancellationRequested;
        var (stdout, outLines, outCapped) = drainsJoined ? stdoutCollector.FinalizeText() : ("", 0, true);
        var (stderr, errLines, errCapped) = drainsJoined ? stderrCollector.FinalizeText() : ("", 0, true);

        SshCommandOutcome outcome;
        if (transportLost)
            outcome = SshCommandOutcome.TransportLost;
        else if (cancelled)
            outcome = SshCommandOutcome.Cancelled;
        else if (timedOut || rawCapTriggered)
            outcome = SshCommandOutcome.TimedOut;
        else if (cmd.ExitStatus is null)
            outcome = SshCommandOutcome.UnknownExitStatus;
        else
            outcome = SshCommandOutcome.Exited;

        return new SshExecResult(
            outcome,
            cmd.ExitStatus,
            stdout,
            stderr,
            outLines,
            errLines,
            outCapped,
            errCapped,
            rawCapTriggered,
            cmd.ExitSignal,
            nonTransportDiagnostic);
    }

    public Task<byte[]> SftpReadBytesAsync(string remotePath, int maxBytes, TimeSpan timeout, CancellationToken ct) =>
        RunSftpAsync(async (sftp, opCt) =>
        {
            await using var stream = await sftp.OpenAsync(remotePath, FileMode.Open, FileAccess.Read, opCt).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16_384];
            var total = 0;
            while (true)
            {
                var toRead = Math.Min(buf.Length, (maxBytes - total) + 1);
                var n = await stream.ReadAsync(buf.AsMemory(0, toRead), opCt).ConfigureAwait(false);
                if (n == 0)
                    break;
                total += n;
                if (total > maxBytes)
                    throw new SshOperationException($"Remote file exceeds {maxBytes} byte cap.");
                ms.Write(buf, 0, n);
            }
            return ms.ToArray();
        }, timeout, isMutatingCommit: false, ct);

    public Task<SshDirectoryEntry> SftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
        RunSftpAsync(async (sftp, opCt) =>
        {
            var attrs = await sftp.GetAttributesAsync(remotePath, opCt).ConfigureAwait(false);
            return MapEntry(remotePath, attrs);
        }, timeout, isMutatingCommit: false, ct);

    public Task<SshDirectoryEntry?> TrySftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
        RunSftpAsync<SshDirectoryEntry?>(async (sftp, opCt) =>
        {
            try
            {
                var attrs = await sftp.GetAttributesAsync(remotePath, opCt).ConfigureAwait(false);
                return MapEntry(remotePath, attrs);
            }
            catch (SftpPathNotFoundException)
            {
                return null;
            }
        }, timeout, isMutatingCommit: false, ct);

    public Task<SshDirectoryEntry> SftpStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
        RunSftpAsync(async (sftp, opCt) =>
        {
            var file = await sftp.GetAsync(remotePath, opCt).ConfigureAwait(false);
            return MapEntry(file.Name, file.Attributes);
        }, timeout, isMutatingCommit: false, ct);

    public Task<(IReadOnlyList<SshDirectoryEntry> Entries, bool Truncated)> SftpListDirectoryAsync(
        string remotePath,
        int maxRawEntries,
        TimeSpan timeout,
        CancellationToken ct) =>
        RunSftpAsync(async (sftp, opCt) =>
        {
            var list = new List<SshDirectoryEntry>(Math.Min(maxRawEntries, 256));
            var rawSeen = 0;
            var truncated = false;
            await foreach (var item in sftp.ListDirectoryAsync(remotePath, opCt).ConfigureAwait(false))
            {
                // Charge raw entry budget BEFORE filtering '.' and '..'.
                if (++rawSeen > maxRawEntries)
                {
                    truncated = true;
                    break;
                }
                if (item.Name is "." or "..")
                    continue;
                list.Add(MapEntry(item.Name, item.Attributes));
            }
            return ((IReadOnlyList<SshDirectoryEntry>)list, truncated);
        }, timeout, isMutatingCommit: false, ct);

    public Task SftpCreateNewAndRenameAsync(
        string tempPath,
        string finalPath,
        byte[] bytes,
        TimeSpan timeout,
        CancellationToken ct) =>
        RunSftpAsync(async (sftp, opCt) =>
        {
            var createdTemp = false;
            try
            {
                // Establish private 0600 mode BEFORE writing payload bytes!
                await using (var s = await sftp.OpenAsync(tempPath, FileMode.CreateNew, FileAccess.Write, opCt).ConfigureAwait(false))
                {
                    createdTemp = true;
                    await Task.Run(() => sftp.ChangePermissions(tempPath, PrivateFileDecimalOctalMode), opCt).ConfigureAwait(false);
                    await s.WriteAsync(bytes, opCt).ConfigureAwait(false);
                    await s.FlushAsync(opCt).ConfigureAwait(false);
                }

                await sftp.RenameFileAsync(tempPath, finalPath, opCt).ConfigureAwait(false);
                createdTemp = false;
            }
            finally
            {
                if (createdTemp)
                    await BestEffortDeleteTempAsync(sftp, tempPath).ConfigureAwait(false);
            }
        }, timeout, isMutatingCommit: true, ct);

    public Task SftpOverwriteViaPosixRenameAsync(
        string tempPath,
        string finalPath,
        byte[] bytes,
        short? preserveUnixMode,
        TimeSpan timeout,
        CancellationToken ct) =>
        RunSftpAsync(async (sftp, opCt) =>
        {
            if (!_sftpSupportsPosixRename)
            {
                throw new SshOperationException(
                    "Remote SFTP server does not advertise atomic overwrite (posix-rename@openssh.com); refusing destructive truncation.",
                    isUnsupportedOperation: true);
            }

            var createdTemp = false;
            try
            {
                await using (var s = await sftp.OpenAsync(tempPath, FileMode.CreateNew, FileAccess.Write, opCt).ConfigureAwait(false))
                {
                    createdTemp = true;
                    await Task.Run(() => sftp.ChangePermissions(tempPath, PrivateFileDecimalOctalMode), opCt).ConfigureAwait(false);
                    await s.WriteAsync(bytes, opCt).ConfigureAwait(false);
                    await s.FlushAsync(opCt).ConfigureAwait(false);
                }

                if (preserveUnixMode is { } mode && mode > 0 && mode != PrivateFileDecimalOctalMode)
                {
                    try { await Task.Run(() => sftp.ChangePermissions(tempPath, mode), opCt).ConfigureAwait(false); }
                    catch { /* keep 0600 if target mode cannot be applied */ }
                }

                // Phase 0 empirical finding: SSH.NET checks _supportedExtensions locally inside sync RenameFile(isPosix: true).
                await Task.Run(() => sftp.RenameFile(tempPath, finalPath, isPosix: true), opCt).ConfigureAwait(false);
                createdTemp = false;
            }
            catch (NotSupportedException ex)
            {
                _sftpSupportsPosixRename = false;
                throw new SshOperationException(
                    "Remote SFTP server does not support posix-rename@openssh.com; refusing destructive overwrite.",
                    isUnsupportedOperation: true,
                    inner: ex);
            }
            finally
            {
                if (createdTemp)
                    await BestEffortDeleteTempAsync(sftp, tempPath).ConfigureAwait(false);
            }
        }, timeout, isMutatingCommit: true, ct);

    public Task<SshStreamTransferResult> SftpUploadFileToTempAsync(
        string localSourcePath,
        string remoteTempPath,
        long maxBytes,
        Func<long, bool>? reserveBytesBeforeChunk,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var dispatched = new System.Runtime.CompilerServices.StrongBox<bool>(false);
        return RunSftpStreamAsync(
            (sftp, opCt) => UploadFileCoreAsync(
                sftp,
                localSourcePath,
                remoteTempPath,
                remoteFinalPath: null,
                maxBytes,
                overwriteExisting: false,
                preserveUnixMode: null,
                reserveBytesBeforeChunk,
                beforeRenameCheck: null,
                dispatched,
                opCt),
            timeout,
            wasCommitDispatched: () => Volatile.Read(ref dispatched.Value),
            ct);
    }

    public Task<SshStreamTransferResult> SftpUploadFileToTempAndRenameAsync(
        string localSourcePath,
        string remoteTempPath,
        string remoteFinalPath,
        long maxBytes,
        bool overwriteExisting,
        short? preserveUnixMode,
        Func<long, bool>? reserveBytesBeforeChunk,
        Func<SshDirectoryEntry?, CancellationToken, Task<string?>>? beforeRenameCheck,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var dispatched = new System.Runtime.CompilerServices.StrongBox<bool>(false);
        return RunSftpStreamAsync(
            (sftp, opCt) => UploadFileCoreAsync(
                sftp,
                localSourcePath,
                remoteTempPath,
                remoteFinalPath,
                maxBytes,
                overwriteExisting,
                preserveUnixMode,
                reserveBytesBeforeChunk,
                beforeRenameCheck,
                dispatched,
                opCt),
            timeout,
            wasCommitDispatched: () => Volatile.Read(ref dispatched.Value),
            ct);
    }

    public Task<SshStreamTransferResult> SftpDownloadToPrivateTempFileAsync(
        string remotePath,
        string localTempPath,
        long maxBytes,
        Func<long, bool>? reserveBytesBeforeChunk,
        TimeSpan timeout,
        CancellationToken ct,
        Action<long>? refundUnusedBytes = null) =>
        RunSftpStreamAsync(
            (sftp, opCt) => DownloadFileCoreAsync(
                sftp,
                remotePath,
                localTempPath,
                maxBytes,
                reserveBytesBeforeChunk,
                refundUnusedBytes,
                opCt),
            timeout,
            wasCommitDispatched: static () => false,
            ct);

    public Task SftpDeleteFileBestEffortAsync(
        string remotePath,
        TimeSpan timeout,
        CancellationToken ct) =>
        RunSftpAsync(async (sftp, opCt) =>
        {
            await sftp.DeleteAsync(remotePath, opCt).ConfigureAwait(false);
        }, timeout, isMutatingCommit: false, ct);

    private async Task<SshStreamTransferResult> UploadFileCoreAsync(
        SftpClient sftp,
        string localSourcePath,
        string remoteTempPath,
        string? remoteFinalPath,
        long maxBytes,
        bool overwriteExisting,
        short? preserveUnixMode,
        Func<long, bool>? reserveBytesBeforeChunk,
        Func<SshDirectoryEntry?, CancellationToken, Task<string?>>? beforeRenameCheck,
        System.Runtime.CompilerServices.StrongBox<bool> dispatchedBox,
        CancellationToken opCt)
    {
        if (remoteFinalPath is not null && overwriteExisting && !_sftpSupportsPosixRename)
        {
            return new SshStreamTransferResult(
                SshStreamTransferOutcome.PreCommitFailed,
                0,
                "Remote SFTP server does not advertise atomic overwrite (posix-rename@openssh.com); refusing destructive overwrite.");
        }

        if (!SessionFileBoundary.TryOpenRegularFileNoFollow(localSourcePath, out var localStream, out _, out var localErr) || localStream is null)
        {
            return new SshStreamTransferResult(
                SshStreamTransferOutcome.PreCommitFailed,
                0,
                localErr ?? "Unable to open local source file safely.");
        }

        long bytesTransferred = 0;
        var createdRemoteTemp = false;
        var committed = false;
        var outcomeUnknown = false;

        try
        {
            await using (localStream)
            {
                if (localStream.Length > maxBytes)
                {
                    return new SshStreamTransferResult(
                        SshStreamTransferOutcome.PreCommitFailed,
                        0,
                        $"Local file size ({localStream.Length:n0} bytes) exceeds the {maxBytes:n0} byte transfer limit.");
                }

                await using var remoteStream = await sftp.OpenAsync(remoteTempPath, FileMode.CreateNew, FileAccess.Write, opCt)
                    .ConfigureAwait(false);
                createdRemoteTemp = true;
                await Task.Run(() => sftp.ChangePermissions(remoteTempPath, PrivateFileDecimalOctalMode), opCt).ConfigureAwait(false);

                var buf = new byte[65_536];
                while (true)
                {
                    opCt.ThrowIfCancellationRequested();
                    var read = await localStream.ReadAsync(buf, opCt).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    if (bytesTransferred + read > maxBytes)
                    {
                        return new SshStreamTransferResult(
                            SshStreamTransferOutcome.PreCommitFailed,
                            bytesTransferred,
                            $"Local file exceeded the {maxBytes:n0} byte transfer limit while streaming.");
                    }

                    if (reserveBytesBeforeChunk is not null && !reserveBytesBeforeChunk(read))
                    {
                        return new SshStreamTransferResult(
                            SshStreamTransferOutcome.PreCommitFailed,
                            bytesTransferred,
                            "Per-turn SSH transfer byte budget exhausted.");
                    }

                    await remoteStream.WriteAsync(buf.AsMemory(0, read), opCt).ConfigureAwait(false);
                    bytesTransferred += read;
                }

                await remoteStream.FlushAsync(opCt).ConfigureAwait(false);
            }

            if (remoteFinalPath is null)
            {
                committed = true;
                return new SshStreamTransferResult(SshStreamTransferOutcome.Succeeded, bytesTransferred);
            }

            if (overwriteExisting && preserveUnixMode is { } mode && mode > 0 && mode != PrivateFileDecimalOctalMode)
            {
                try { await Task.Run(() => sftp.ChangePermissions(remoteTempPath, mode), opCt).ConfigureAwait(false); }
                catch { /* keep 0600 if target mode cannot be applied */ }
            }

            // Final target/admission check strictly AFTER permissions and immediately BEFORE rename dispatch!
            if (beforeRenameCheck is not null)
            {
                SshDirectoryEntry? currentTargetStat = null;
                try
                {
                    var attrs = await sftp.GetAttributesAsync(remoteFinalPath, opCt).ConfigureAwait(false);
                    currentTargetStat = MapEntry(remoteFinalPath, attrs);
                }
                catch (SftpPathNotFoundException)
                {
                    currentTargetStat = null;
                }

                var refusal = await beforeRenameCheck(currentTargetStat, opCt).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(refusal))
                {
                    return new SshStreamTransferResult(
                        SshStreamTransferOutcome.PreCommitFailed,
                        bytesTransferred,
                        refusal);
                }
            }

            opCt.ThrowIfCancellationRequested();

            if (!overwriteExisting)
            {
                Volatile.Write(ref dispatchedBox.Value, true);
                await sftp.RenameFileAsync(remoteTempPath, remoteFinalPath, opCt).ConfigureAwait(false);
                createdRemoteTemp = false;
                committed = true;
                return new SshStreamTransferResult(SshStreamTransferOutcome.Succeeded, bytesTransferred);
            }

            try
            {
                await Task.Run(() =>
                {
                    opCt.ThrowIfCancellationRequested();
                    Volatile.Write(ref dispatchedBox.Value, true);
                    sftp.RenameFile(remoteTempPath, remoteFinalPath, isPosix: true);
                }, opCt).ConfigureAwait(false);
                createdRemoteTemp = false;
                committed = true;
                return new SshStreamTransferResult(SshStreamTransferOutcome.Succeeded, bytesTransferred);
            }
            catch (NotSupportedException ex)
            {
                Volatile.Write(ref dispatchedBox.Value, false);
                _sftpSupportsPosixRename = false;
                return new SshStreamTransferResult(
                    SshStreamTransferOutcome.PreCommitFailed,
                    bytesTransferred,
                    $"Remote SFTP server does not support posix-rename@openssh.com; refusing destructive overwrite ({TerminalSanitizer.SanitizeSingleLine(ex.Message, 120)}).");
            }
        }
        catch (OperationCanceledException) when (!Volatile.Read(ref dispatchedBox.Value))
        {
            return new SshStreamTransferResult(
                SshStreamTransferOutcome.CancelledBeforeCommit,
                bytesTransferred,
                "Transfer cancelled before commit.");
        }
        catch (OperationCanceledException)
        {
            outcomeUnknown = true;
            RevokeAndAbort();
            return new SshStreamTransferResult(
                SshStreamTransferOutcome.CommitOutcomeUnknown,
                bytesTransferred,
                "SSH upload cancelled or timed out after rename was dispatched — remote outcome is unknown.",
                IsTransportLost: true);
        }
        catch (SshOperationTimeoutException ex) when (Volatile.Read(ref dispatchedBox.Value))
        {
            outcomeUnknown = true;
            RevokeAndAbort();
            return new SshStreamTransferResult(
                SshStreamTransferOutcome.CommitOutcomeUnknown,
                bytesTransferred,
                $"SFTP operation timed out after rename was dispatched — remote outcome is unknown ({TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}).",
                IsTransportLost: true);
        }
        catch (Exception ex) when (ex is SftpPathNotFoundException or SftpPermissionDeniedException)
        {
            // Explicit SFTP server rejection means rename definitely did not commit; clean up remote temp.
            return new SshStreamTransferResult(
                SshStreamTransferOutcome.PreCommitFailed,
                bytesTransferred,
                TerminalSanitizer.SanitizeSingleLine(ex.Message, 240));
        }
        catch (Exception ex) when (ex is SshConnectionException or SocketException or IOException or ObjectDisposedException)
        {
            var lost = !_sshClient.IsConnected;
            if (lost)
                RaiseLoss(ex.Message);
            else if (_sftpClient is not null && !_sftpClient.IsConnected)
                _sftpDead = true;

            if (Volatile.Read(ref dispatchedBox.Value))
            {
                outcomeUnknown = true;
                RevokeAndAbort();
                return new SshStreamTransferResult(
                    SshStreamTransferOutcome.CommitOutcomeUnknown,
                    bytesTransferred,
                    $"SFTP connection interrupted during rename — remote outcome is unknown ({TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}).",
                    IsTransportLost: true);
            }

            return new SshStreamTransferResult(
                SshStreamTransferOutcome.PreCommitFailed,
                bytesTransferred,
                $"SFTP upload interrupted before commit: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}",
                IsTransportLost: lost);
        }
        catch (SshException ex)
        {
            // If SFTP server explicitly returned an SFTP status error (e.g. FILE_ALREADY_EXISTS) while connected,
            // rename did NOT commit. Only treat disconnected/timeout exceptions as unknown.
            if (Volatile.Read(ref dispatchedBox.Value) && (!IsConnected || !SftpAvailable))
            {
                outcomeUnknown = true;
                RevokeAndAbort();
                return new SshStreamTransferResult(
                    SshStreamTransferOutcome.CommitOutcomeUnknown,
                    bytesTransferred,
                    $"SFTP error with lost transport during rename — remote outcome is unknown ({TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}).",
                    IsTransportLost: true);
            }

            return new SshStreamTransferResult(
                SshStreamTransferOutcome.PreCommitFailed,
                bytesTransferred,
                TerminalSanitizer.SanitizeSingleLine(ex.Message, 240));
        }
        finally
        {
            if (createdRemoteTemp && !committed && !outcomeUnknown)
                await BestEffortDeleteTempAsync(sftp, remoteTempPath).ConfigureAwait(false);
        }
    }

    private async Task<SshStreamTransferResult> DownloadFileCoreAsync(
        SftpClient sftp,
        string remotePath,
        string localTempPath,
        long maxBytes,
        Func<long, bool>? reserveBytesBeforeChunk,
        Action<long>? refundUnusedBytes,
        CancellationToken opCt)
    {
        long bytesTransferred = 0;
        var createdLocalTemp = false;
        var succeeded = false;

        try
        {
            var remoteStream = await sftp.OpenAsync(remotePath, FileMode.Open, FileAccess.Read, opCt)
                .ConfigureAwait(false);
            try
            {
                var localStream = SshLocalTransferPolicy.CreatePrivateNewFileStream(localTempPath);
                createdLocalTemp = true;
                try
                {
                    var buf = new byte[65_536];
                    while (true)
                    {
                        opCt.ThrowIfCancellationRequested();
                        var remainingAllowed = maxBytes - bytesTransferred;
                        var requestSize = remainingAllowed > 0
                            ? (int)Math.Min(buf.Length, remainingAllowed + 1)
                            : 1;

                        if (reserveBytesBeforeChunk is not null && !reserveBytesBeforeChunk(requestSize))
                        {
                            return new SshStreamTransferResult(
                                SshStreamTransferOutcome.PreCommitFailed,
                                bytesTransferred,
                                "Per-turn SSH transfer byte budget exhausted.");
                        }

                        var read = await remoteStream.ReadAsync(buf.AsMemory(0, requestSize), opCt).ConfigureAwait(false);
                        if (read < requestSize)
                            refundUnusedBytes?.Invoke(requestSize - read);

                        if (read == 0)
                            break;

                        if (bytesTransferred + read > maxBytes)
                        {
                            return new SshStreamTransferResult(
                                SshStreamTransferOutcome.PreCommitFailed,
                                bytesTransferred,
                                $"Remote file exceeded the {maxBytes:n0} byte download limit while streaming.");
                        }

                        await localStream.WriteAsync(buf.AsMemory(0, read), opCt).ConfigureAwait(false);
                        bytesTransferred += read;
                    }

                    await localStream.FlushAsync(opCt).ConfigureAwait(false);
                }
                finally
                {
                    await localStream.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await remoteStream.DisposeAsync().ConfigureAwait(false);
            }

            succeeded = true;
            return new SshStreamTransferResult(SshStreamTransferOutcome.Succeeded, bytesTransferred);
        }
        catch (OperationCanceledException)
        {
            return new SshStreamTransferResult(
                SshStreamTransferOutcome.CancelledBeforeCommit,
                bytesTransferred,
                "Download cancelled before commit.");
        }
        catch (Exception ex) when (ex is SshConnectionException or SocketException or IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            var lost = !_sshClient.IsConnected;
            if (lost)
                RaiseLoss(ex.Message);
            else if (_sftpClient is not null && !_sftpClient.IsConnected)
                _sftpDead = true;

            return new SshStreamTransferResult(
                SshStreamTransferOutcome.PreCommitFailed,
                bytesTransferred,
                $"Download failed before commit: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 200)}",
                IsTransportLost: lost);
        }
        catch (SshException ex)
        {
            return new SshStreamTransferResult(
                SshStreamTransferOutcome.PreCommitFailed,
                bytesTransferred,
                TerminalSanitizer.SanitizeSingleLine(ex.Message, 240));
        }
        finally
        {
            if (createdLocalTemp && !succeeded)
            {
                try { File.Delete(localTempPath); } catch { }
            }
        }
    }

    private async Task<SshStreamTransferResult> RunSftpStreamAsync(
        Func<SftpClient, CancellationToken, Task<SshStreamTransferResult>> action,
        TimeSpan timeout,
        Func<bool> wasCommitDispatched,
        CancellationToken ct)
    {
        EnsureConnected();
        if (!SftpAvailable || _sftpClient is null)
            throw new SshOperationException("SFTP is not available on this SSH connection.");

        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(timeout);

        try
        {
            await _sftpGate.WaitAsync(deadlineCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new SshOperationException($"SFTP transfer timed out waiting in queue ({timeout.TotalSeconds:0.#}s).", inner: ex);
        }

        var releaseGate = true;
        try
        {
            EnsureConnected();
            if (!SftpAvailable || _sftpClient is null)
                throw new SshOperationException("SFTP became unavailable before transfer started.", isTransportLost: !IsConnected);

            var opTask = action(_sftpClient, deadlineCts.Token);
            try
            {
                return await opTask.WaitAsync(deadlineCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!opTask.IsCompleted)
            {
                // Wait up to 3s for worker cleanup; if still stuck, abort transport and wait 1s more.
                // Never release _sftpGate if the worker has not settled!
                try
                {
                    return await opTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                catch
                {
                    if (!opTask.IsCompleted)
                    {
                        _sftpDead = true;
                        RevokeAndAbort();
                        try
                        {
                            return await opTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                        }
                        catch
                        {
                            if (!opTask.IsCompleted)
                            {
                                releaseGate = false;
                                _ = opTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                            }
                        }
                    }
                }

                var dispatched = wasCommitDispatched();
                if (ct.IsCancellationRequested)
                {
                    if (dispatched)
                    {
                        return new SshStreamTransferResult(
                            SshStreamTransferOutcome.CommitOutcomeUnknown,
                            0,
                            "Transfer cancelled after rename was dispatched — remote outcome may be unknown.",
                            IsTransportLost: true);
                    }
                    throw;
                }

                return new SshStreamTransferResult(
                    dispatched ? SshStreamTransferOutcome.CommitOutcomeUnknown : SshStreamTransferOutcome.PreCommitFailed,
                    0,
                    $"SFTP transfer timed out after {timeout.TotalSeconds:0.#}s.",
                    IsTransportLost: dispatched);
            }
        }
        finally
        {
            if (releaseGate)
                _sftpGate.Release();
        }
    }

    public void RevokeAndAbort()
    {
        RaiseLoss("SSH session aborted due to security check or hung operation cleanup.");
        DisposeClientsOffThread();
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        // Close sockets BEFORE detaching fail-closed HostKeyReceived verifiers!
        DisposeClientsSync();
        return ValueTask.CompletedTask;
    }

    private async Task<T> RunSftpAsync<T>(
        Func<SftpClient, CancellationToken, Task<T>> action,
        TimeSpan timeout,
        bool isMutatingCommit,
        CancellationToken ct)
    {
        EnsureConnected();
        if (!SftpAvailable || _sftpClient is null)
            throw new SshOperationException("SFTP is not available on this SSH connection.");

        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(timeout);

        try
        {
            await _sftpGate.WaitAsync(deadlineCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new SshOperationException($"SFTP operation timed out waiting in queue ({timeout.TotalSeconds:0.#}s).", inner: ex);
        }

        var releaseGate = true;
        try
        {
            // Recheck liveness AFTER acquiring the gate!
            EnsureConnected();
            if (!SftpAvailable || _sftpClient is null)
                throw new SshOperationException("SFTP became unavailable before operation started.", isTransportLost: !IsConnected);

            var opTask = action(_sftpClient, deadlineCts.Token);
            try
            {
                return await opTask.WaitAsync(deadlineCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!opTask.IsCompleted)
            {
                // Operation is still running after timeout/cancellation: observe it and retire the
                // generation on mutating commits so the gate NEVER admits another call onto an ambiguous transport!
                _ = opTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                if (isMutatingCommit)
                {
                    releaseGate = false;
                    RevokeAndAbort();
                    if (ct.IsCancellationRequested)
                        throw;
                    throw new SshOperationException(
                        $"SFTP commit timed out after {timeout.TotalSeconds:0.#}s — remote outcome is unknown; do not blindly retry.",
                        isTransportLost: true,
                        inner: ex);
                }

                if (ct.IsCancellationRequested)
                    throw;
                throw new SshOperationException($"SFTP operation timed out after {timeout.TotalSeconds:0.#}s.", inner: ex);
            }
        }
        catch (SshOperationException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new SshOperationException($"SFTP operation timed out after {timeout.TotalSeconds:0.#}s.", inner: ex);
        }
        catch (Exception ex) when (ex is SshConnectionException or SocketException or IOException or ObjectDisposedException)
        {
            if (!_sshClient.IsConnected)
            {
                RaiseLoss(ex.Message);
                throw new SshOperationException(
                    isMutatingCommit
                        ? $"SSH connection lost during SFTP commit — remote outcome is unknown: {ex.Message}"
                        : $"SSH connection lost during SFTP operation: {ex.Message}",
                    isTransportLost: true,
                    inner: ex);
            }
            if (_sftpClient is not null && !_sftpClient.IsConnected)
                _sftpDead = true;
            throw new SshOperationException($"SFTP transport error: {ex.Message}", isTransportLost: !_sshClient.IsConnected, inner: ex);
        }
        catch (SshException ex)
        {
            throw new SshOperationException(ex.Message, inner: ex);
        }
        finally
        {
            if (releaseGate)
                _sftpGate.Release();
        }
    }

    private Task RunSftpAsync(
        Func<SftpClient, CancellationToken, Task> action,
        TimeSpan timeout,
        bool isMutatingCommit,
        CancellationToken ct) =>
        RunSftpAsync<bool>(async (sftp, opCt) =>
        {
            await action(sftp, opCt).ConfigureAwait(false);
            return true;
        }, timeout, isMutatingCommit, ct);

    private static async Task BestEffortDeleteTempAsync(SftpClient sftp, string tempPath)
    {
        try
        {
            using var delCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await sftp.DeleteAsync(tempPath, delCts.Token).WaitAsync(delCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Bounded cleanup: never hang indefinitely or mask the primary error.
        }
    }

    private static async Task<bool> TryCancelAndDisposeCommandAsync(SshCommand cmd)
    {
        try
        {
            var task = Task.Run(() =>
            {
                try { cmd.CancelAsync(forceKill: false, millisecondsTimeout: ChannelCloseTimeoutMs); } catch { }
                try { cmd.Dispose(); } catch { }
            });
            await task.WaitAsync(TimeSpan.FromMilliseconds(ChannelCloseTimeoutMs + 500)).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> TryDisposeCommandBoundedAsync(SshCommand cmd)
    {
        try
        {
            await Task.Run(() => { try { cmd.Dispose(); } catch { } })
                .WaitAsync(TimeSpan.FromMilliseconds(ChannelCloseTimeoutMs))
                .ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ScheduleAbortCommand(SshCommand cmd) =>
        ThreadPool.UnsafeQueueUserWorkItem(static c => { try { c.Dispose(); } catch { } }, cmd, preferLocal: false);

    private static void DrainPipeStream(
        Stream stream,
        BoundedStreamCollector collector,
        CancellationTokenSource rawCapCts)
    {
        var buf = new byte[16_384];
        var discarding = false;
        try
        {
            while (true)
            {
                var read = stream.Read(buf, 0, buf.Length);
                if (read == 0)
                    break;
                if (discarding)
                    continue;
                if (!collector.AddBytes(buf.AsSpan(0, read)))
                {
                    discarding = true;
                    try { rawCapCts.Cancel(); } catch { }
                    // Keep draining/discarding until EOF/close so PipeStream doesn't buffer unboundedly!
                }
            }
        }
        catch
        {
            // PipeStream disposed or aborted during cancellation.
        }
    }

    private void OnSecurityAbort(string reason)
    {
        _sftpDead = true;
        RaiseLoss(reason);
        DisposeClientsOffThread();
    }

    private void OnPrimaryErrorOccurred(object? sender, ExceptionEventArgs e) =>
        RaiseLoss(e.Exception?.Message ?? "SSH connection lost.");

    private void OnCompanionErrorOccurred(object? sender, ExceptionEventArgs e) =>
        _sftpDead = true;

    private void RaiseLoss(string reason)
    {
        if (Interlocked.Exchange(ref _lossRaised, 1) != 0)
            return;
        if (Volatile.Read(ref _disposed) != 0)
            return;
        TransportLost?.Invoke(GenerationId, TerminalSanitizer.SanitizeSingleLine(reason, 200));
    }

    private void DisposeClientsOffThread() =>
        ThreadPool.UnsafeQueueUserWorkItem(static self => self.DisposeClientsSync(), this, preferLocal: false);

    private void DisposeClientsSync()
    {
        _sshClient.ErrorOccurred -= OnPrimaryErrorOccurred;
        if (_sftpClient is not null)
        {
            _sftpClient.ErrorOccurred -= OnCompanionErrorOccurred;
            try { _sftpClient.Disconnect(); } catch { }
            try { _sftpClient.Dispose(); } catch { }
            if (_companionVerifier is not null)
                _sftpClient.HostKeyReceived -= _companionVerifier.OnHostKeyReceived;
        }

        try { _sshClient.Disconnect(); } catch { }
        try { _sshClient.Dispose(); } catch { }
        _sshClient.HostKeyReceived -= _primaryVerifier.OnHostKeyReceived;
    }

    private void EnsureConnected()
    {
        if (!IsConnected)
            throw new SshOperationException("SSH connection is not active or has been lost.", isTransportLost: true);
    }

    private static SshDirectoryEntry MapEntry(string name, SftpFileAttributes a)
    {
        var perms = new char[9];
        perms[0] = a.OwnerCanRead ? 'r' : '-';
        perms[1] = a.OwnerCanWrite ? 'w' : '-';
        perms[2] = a.OwnerCanExecute ? 'x' : '-';
        perms[3] = a.GroupCanRead ? 'r' : '-';
        perms[4] = a.GroupCanWrite ? 'w' : '-';
        perms[5] = a.GroupCanExecute ? 'x' : '-';
        perms[6] = a.OthersCanRead ? 'r' : '-';
        perms[7] = a.OthersCanWrite ? 'w' : '-';
        perms[8] = a.OthersCanExecute ? 'x' : '-';

        var u = (a.OwnerCanRead ? 4 : 0) + (a.OwnerCanWrite ? 2 : 0) + (a.OwnerCanExecute ? 1 : 0);
        var g = (a.GroupCanRead ? 4 : 0) + (a.GroupCanWrite ? 2 : 0) + (a.GroupCanExecute ? 1 : 0);
        var o = (a.OthersCanRead ? 4 : 0) + (a.OthersCanWrite ? 2 : 0) + (a.OthersCanExecute ? 1 : 0);
        var decimalOctal = (short)(u * 100 + g * 10 + o);

        return new SshDirectoryEntry(
            TerminalSanitizer.SanitizeSingleLine(name, 260),
            a.IsDirectory,
            a.IsSymbolicLink,
            a.Size,
            new string(perms),
            a.LastWriteTimeUtc,
            decimalOctal,
            a.IsRegularFile);
    }
}

/// <summary>
/// Thread-confined bounded UTF-8 head+tail collector with hard raw-byte ceiling. Marks output as
/// truncated ONLY when total characters exceed <paramref name="maxChars"/>, and retains the allowed
/// prefix of a chunk crossing <paramref name="maxRawBytes"/>.
/// </summary>
internal sealed class BoundedStreamCollector(int maxChars, int maxRawBytes)
{
    private readonly StringBuilder _head = new();
    private readonly StringBuilder _tail = new();
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly char[] _charBuf = new char[Encoding.UTF8.GetMaxCharCount(16_384)];
    private readonly int _headCap = maxChars / 2;
    private readonly int _tailCap = maxChars - (maxChars / 2);
    private long _rawBytes;
    private long _totalChars;
    private int _lineCount;
    private bool _omittedAny;

    public bool AddBytes(ReadOnlySpan<byte> bytes)
    {
        var remainingRaw = maxRawBytes - _rawBytes;
        if (remainingRaw <= 0)
            return false;

        var crossed = bytes.Length > remainingRaw;
        var slice = crossed ? bytes[..(int)remainingRaw] : bytes;
        _rawBytes += slice.Length;

        var charCount = _decoder.GetChars(slice, _charBuf, flush: false);
        AppendChars(_charBuf.AsSpan(0, charCount));
        return !crossed;
    }

    public (string Text, int Lines, bool Capped) FinalizeText()
    {
        var tailChars = _decoder.GetChars([], _charBuf, flush: true);
        if (tailChars > 0)
            AppendChars(_charBuf.AsSpan(0, tailChars));

        if (!_omittedAny)
        {
            var combined = _tail.Length == 0 ? _head.ToString() : string.Concat(_head.ToString(), _tail.ToString());
            return (combined, _lineCount, false);
        }

        var omitted = _totalChars - _head.Length - _tail.Length;
        var text = $"{_head}\n\n[... truncated {omitted:N0} of {_totalChars:N0} chars ...]\n\n{_tail}";
        return (text, _lineCount, true);
    }

    private void AppendChars(ReadOnlySpan<char> chars)
    {
        foreach (var c in chars)
        {
            if (c == '\n')
                _lineCount++;
        }
        _totalChars += chars.Length;

        if (_head.Length < _headCap)
        {
            var headSpace = _headCap - _head.Length;
            if (chars.Length <= headSpace)
            {
                _head.Append(chars);
                return;
            }
            _head.Append(chars[..headSpace]);
            chars = chars[headSpace..];
        }

        if (chars.Length >= _tailCap)
        {
            if (_tail.Length + chars.Length > _tailCap)
                _omittedAny = true;
            _tail.Clear();
            _tail.Append(chars[^_tailCap..]);
        }
        else
        {
            var overflow = _tail.Length + chars.Length - _tailCap;
            if (overflow > 0)
            {
                _omittedAny = true;
                _tail.Remove(0, overflow);
            }
            _tail.Append(chars);
        }
    }
}
