using System.Collections.Immutable;
using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace SharpCoder.Cli;

/// <summary>
/// Production <see cref="ISshTransport"/> backed by <c>SSH.NET</c> (<c>Renci.SshNet</c>),
/// enforcing Phase 0 empirical constraints: fail-closed <c>HostKeyReceived</c>, abort-prompt-retry
/// TOFU, generation-pinned companion SFTP and rekey verification, MFA-preserving auth cascade,
/// off-thread connect cancellation, and continuous bounded <c>PipeStream</c> draining.
/// </summary>
internal sealed class SshNetTransport : ISshTransport
{
    public const int MaxKexOnlyProbes = 1;
    public const int MaxAuthBearingConnects = 5;
    public const int MaxCompanionConnects = 1;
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

        using var authBudgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        authBudgetCts.CancelAfter(TotalAuthBudget);
        var opCt = authBudgetCts.Token;

        var keyResourcesToDispose = new List<IDisposable>();
        char[]? reusablePassword = null;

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

            // 2. Load unencrypted key files and identify encrypted key files
            var candidateKeyPaths = CollectCandidateKeyPaths(request);
            var unencryptedKeys = new List<PrivateKeyFile>();
            var encryptedKeyPaths = new List<string>();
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
                    if (request.ExplicitIdentityFiles.Contains(keyPath, StringComparer.Ordinal))
                        return new SshConnectOutcome.Failed($"SSH key file not found: '{TerminalSanitizer.SanitizeSingleLine(keyPath, 160)}'.");
                }
                catch (Exception ex) when (ex is SshException or IOException or UnauthorizedAccessException or FormatException)
                {
                    warnings.Add($"Skipping key '{TerminalSanitizer.SanitizeSingleLine(Path.GetFileName(keyPath), 64)}': {TerminalSanitizer.SanitizeSingleLine(ex.Message, 120)}");
                }
            }

            // 3. Stage 1 (+ at most 1 KEX-only TOFU probe)
            SshPinnedHostKey? pinnedKey = null;
            var kexProbeCount = 0;
            var authConnectCount = 0;
            SshClient? primaryClient = null;
            var authMethod = SshAuthMethodKind.None;
            Exception? lastAuthFailure = null;

            while (true)
            {
                var methods = new List<AuthenticationMethod>();

                if (agentKeySource is not null)
                {
                    methods.Add(new PrivateKeyAuthenticationMethod(config.User, agentKeySource));
                }
                if (unencryptedKeys.Count > 0)
                {
                    methods.Add(new PrivateKeyAuthenticationMethod(config.User, unencryptedKeys.Cast<IPrivateKeySource>().ToArray()));
                }

                // Include KeyboardInteractive in Stage 1 only when interactive so publickey+KI MFA
                // completes in ONE connection. Note: if host key is Unknown, KEX aborts before auth runs.
                var stage1HasPubKey = methods.Count > 0;
                if (request.IsInteractive && request.Prompter.CanPrompt)
                {
                    methods.Add(new KeyboardInteractiveAuthenticationMethod(config.User));
                }

                if (methods.Count == 0 && encryptedKeyPaths.Count == 0 && !request.Prompter.CanPrompt)
                {
                    return new SshConnectOutcome.Failed(
                        "No non-interactive SSH authentication methods (ssh-agent or unencrypted key) are available.");
                }

                // If Stage 1 has zero methods (e.g. only encrypted keys or password available), still run a
                // KEX/none probe once if host key isn't pinned yet or skip directly to Stage 2/3 if pinned.
                var probeMethods = methods.Count > 0
                    ? methods.ToArray()
                    : [new KeyboardInteractiveAuthenticationMethod(config.User)];

                var isPreAuthProbe = methods.Count == 0;
                if (!isPreAuthProbe)
                {
                    if (++authConnectCount > MaxAuthBearingConnects)
                        break;
                }

                var tracker = new AuthTracker(agentKeySource is not null, unencryptedKeys.Count > 0);
                var attempt = await TryConnectPrimaryAsync(
                    config,
                    probeMethods,
                    request.KnownHostsStore,
                    pinnedKey,
                    request.IsInteractive ? request.Prompter : null,
                    tracker,
                    warnings,
                    opCt).ConfigureAwait(false);

                if (attempt.SecurityFailureInfo is not null)
                {
                    if (request.IsInteractive && attempt.SecurityFailureOutcome is KnownHostsOutcome.Mismatch or KnownHostsOutcome.Revoked)
                    {
                        await request.Prompter.ShowHostKeyConflictAsync(
                            attempt.SecurityFailureInfo,
                            isRevoked: attempt.SecurityFailureOutcome == KnownHostsOutcome.Revoked,
                            ct).ConfigureAwait(false);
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

                    // KEX-only probe did not spend an auth-bearing connect!
                    if (!isPreAuthProbe)
                        authConnectCount--;

                    var decision = await ResolveUnknownHostKeyAsync(
                        attempt.UnknownHostKeyInfo,
                        config,
                        request.KnownHostsStore,
                        request.Prompter,
                        ct).ConfigureAwait(false);

                    if (decision.Failure is not null)
                        return decision.Failure;

                    pinnedKey = decision.PinnedKey!;
                    if (isPreAuthProbe)
                        break; // Host key now pinned; proceed directly to Stage 2/3!
                    continue;
                }

                if (attempt.Client is not null)
                {
                    primaryClient = attempt.Client;
                    pinnedKey = attempt.PinnedKey!;
                    authMethod = ClassifyStage1Auth(tracker, stage1HasPubKey);
                    break;
                }

                lastAuthFailure = attempt.Exception;
                if (attempt.WasCancelled)
                {
                    return new SshConnectOutcome.Failed("SSH connection cancelled.", WasCancelled: true);
                }

                if (attempt.Exception is not SshAuthenticationException)
                {
                    return new SshConnectOutcome.Failed(
                        TerminalSanitizer.SanitizeSingleLine(attempt.ErrorMessage ?? "SSH connection failed.", 240));
                }

                break; // Proceed to Stage 2 (encrypted keys) or Stage 3 (password)
            }

            // 4. Stage 2: Encrypted key files (only if Stage 1 didn't connect and interactive)
            if (primaryClient is null && encryptedKeyPaths.Count > 0 && request.IsInteractive && request.Prompter.CanPrompt)
            {
                var attemptsRemaining = Math.Min(MaxEncryptedKeyAttempts, MaxAuthBearingConnects - authConnectCount);
                for (var keyIdx = 0; keyIdx < encryptedKeyPaths.Count && attemptsRemaining > 0; keyIdx++)
                {
                    var keyPath = encryptedKeyPaths[keyIdx];
                    while (attemptsRemaining > 0)
                    {
                        var passChars = await request.Prompter.PromptSecretAsync(
                            $"Passphrase for {Path.GetFileName(keyPath)}: ",
                            opCt).ConfigureAwait(false);
                        if (passChars is null)
                            break; // Esc: move to next key or password fallback

                        PrivateKeyFile? decrypted = null;
                        try
                        {
                            var passString = new string(passChars);
                            decrypted = new PrivateKeyFile(keyPath, passString);
                        }
                        catch (SshPassPhraseNullOrEmptyException)
                        {
                            attemptsRemaining--;
                            warnings.Add($"Incorrect passphrase for '{TerminalSanitizer.SanitizeSingleLine(Path.GetFileName(keyPath), 64)}'.");
                            continue;
                        }
                        catch (Exception ex) when (ex is SshException or IOException or FormatException)
                        {
                            warnings.Add($"Unable to load key '{TerminalSanitizer.SanitizeSingleLine(Path.GetFileName(keyPath), 64)}': {TerminalSanitizer.SanitizeSingleLine(ex.Message, 120)}");
                            break;
                        }
                        finally
                        {
                            Array.Clear(passChars);
                        }

                        keyResourcesToDispose.Add(decrypted);
                        authConnectCount++;
                        attemptsRemaining--;

                        var methods = new AuthenticationMethod[]
                        {
                            new PrivateKeyAuthenticationMethod(config.User, decrypted),
                            new KeyboardInteractiveAuthenticationMethod(config.User),
                        };
                        var tracker = new AuthTracker(hasAgent: false, hasKeyFiles: true);
                        var attempt = await TryConnectPrimaryAsync(
                            config, methods, request.KnownHostsStore, pinnedKey, request.Prompter, tracker, warnings, opCt)
                            .ConfigureAwait(false);

                        if (attempt.SecurityFailureInfo is not null)
                        {
                            await request.Prompter.ShowHostKeyConflictAsync(
                                attempt.SecurityFailureInfo,
                                attempt.SecurityFailureOutcome == KnownHostsOutcome.Revoked,
                                ct).ConfigureAwait(false);
                            return new SshConnectOutcome.Failed(
                                attempt.ErrorMessage ?? "SSH host key verification failed.",
                                IsSecurityFailure: true,
                                SecurityFailureInfo: attempt.SecurityFailureInfo);
                        }

                        if (attempt.Client is not null)
                        {
                            primaryClient = attempt.Client;
                            pinnedKey = attempt.PinnedKey!;
                            authMethod = tracker.KeyboardInteractivePrompted
                                ? SshAuthMethodKind.MultiFactor
                                : SshAuthMethodKind.PublicKey;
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
            }

            // 5. Stage 3: Password fallback (only if interactive & authConnectCount < MaxAuthBearingConnects)
            if (primaryClient is null && request.IsInteractive && request.Prompter.CanPrompt)
            {
                var attemptsRemaining = Math.Min(MaxPasswordAttempts, MaxAuthBearingConnects - authConnectCount);
                while (attemptsRemaining > 0)
                {
                    var pwChars = await request.Prompter.PromptSecretAsync(
                        $"Password for {config.User}@{config.HostName}: ",
                        opCt).ConfigureAwait(false);
                    if (pwChars is null)
                        break;

                    authConnectCount++;
                    attemptsRemaining--;
                    try
                    {
                        var pwStr = new string(pwChars);
                        var methods = new AuthenticationMethod[]
                        {
                            new PasswordAuthenticationMethod(config.User, pwStr),
                            new KeyboardInteractiveAuthenticationMethod(config.User),
                        };
                        var tracker = new AuthTracker(hasAgent: false, hasKeyFiles: false);
                        var attempt = await TryConnectPrimaryAsync(
                            config, methods, request.KnownHostsStore, pinnedKey, request.Prompter, tracker, warnings, opCt)
                            .ConfigureAwait(false);

                        if (attempt.SecurityFailureInfo is not null)
                        {
                            Array.Clear(pwChars);
                            await request.Prompter.ShowHostKeyConflictAsync(
                                attempt.SecurityFailureInfo,
                                attempt.SecurityFailureOutcome == KnownHostsOutcome.Revoked,
                                ct).ConfigureAwait(false);
                            return new SshConnectOutcome.Failed(
                                attempt.ErrorMessage ?? "SSH host key verification failed.",
                                IsSecurityFailure: true,
                                SecurityFailureInfo: attempt.SecurityFailureInfo);
                        }

                        if (attempt.Client is not null)
                        {
                            primaryClient = attempt.Client;
                            pinnedKey = attempt.PinnedKey!;
                            authMethod = tracker.KeyboardInteractivePrompted
                                ? SshAuthMethodKind.MultiFactor
                                : SshAuthMethodKind.Password;
                            reusablePassword = pwChars;
                            pwChars = null; // cleared in outer finally after companion SFTP check!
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
                    finally
                    {
                        if (pwChars is not null)
                            Array.Clear(pwChars);
                    }
                }
            }

            if (primaryClient is null || pinnedKey is null)
            {
                var msg = lastAuthFailure is not null
                    ? $"SSH authentication failed: {TerminalSanitizer.SanitizeSingleLine(lastAuthFailure.Message, 200)}"
                    : "SSH authentication failed.";
                return new SshConnectOutcome.Failed(msg);
            }

            // 6. Companion SftpClient (1 attempt, reusable non-MFA credentials only; NEVER prompts!)
            SftpClient? sftpClient = null;
            var sftpSupportsPosixRename = false;
            string? sftpNotice = null;

            if (authMethod is SshAuthMethodKind.SshAgent or SshAuthMethodKind.PublicKey or SshAuthMethodKind.Password)
            {
                var companionMethods = BuildCompanionAuthMethods(config.User, agentKeySource, keyResourcesToDispose, reusablePassword);
                if (companionMethods.Length > 0)
                {
                    var sftpCi = new ConnectionInfo(config.HostName, config.Port, config.User, companionMethods)
                    {
                        Timeout = TimeSpan.FromSeconds(config.ConnectTimeoutSeconds),
                        RetryAttempts = 1,
                    };
                    var candidateSftp = new SftpClient(sftpCi);
                    if (config.ServerAliveIntervalSeconds > 0)
                        candidateSftp.KeepAliveInterval = TimeSpan.FromSeconds(config.ServerAliveIntervalSeconds);

                    SshHostKeyInfo? companionSecurityFailure = null;
                    KnownHostsOutcome companionSecurityOutcome = default;

                    candidateSftp.HostKeyReceived += (_, e) =>
                    {
                        // Phase 0 invariant: HostKeyEventArgs.CanTrust defaults to true!
                        e.CanTrust = false;
                        if (!AppOwnedKnownHostsStore.TryExtractKeyType(e.HostKey, out var keyType))
                        {
                            companionSecurityOutcome = KnownHostsOutcome.Unsupported;
                            companionSecurityFailure = BuildHostKeyInfo(config, e, "unknown");
                            return;
                        }

                        var check = request.KnownHostsStore.Check(config, e.HostKeyName, e.HostKey, requiredGenerationPin: pinnedKey);
                        if (check.Outcome == KnownHostsOutcome.Trusted && pinnedKey.Matches(config.HostName, config.Port, keyType, e.HostKey))
                        {
                            e.CanTrust = true;
                        }
                        else
                        {
                            companionSecurityOutcome = check.Outcome;
                            companionSecurityFailure = BuildHostKeyInfo(config, e, keyType, check);
                        }
                    };

                    try
                    {
                        using var cancelReg = opCt.Register(() => Task.Run(() => { try { candidateSftp.Disconnect(); } catch { } }));
                        await candidateSftp.ConnectAsync(opCt).ConfigureAwait(false);
                        sftpClient = candidateSftp;
                        sftpSupportsPosixRename = ProbePosixRenameSupport(sftpClient);
                    }
                    catch (Exception ex) when (companionSecurityFailure is not null || ex is SshConnectionException && companionSecurityFailure is not null)
                    {
                        try { candidateSftp.Dispose(); } catch { }
                        try { primaryClient.Dispose(); } catch { }
                        if (request.IsInteractive && companionSecurityFailure is not null)
                        {
                            await request.Prompter.ShowHostKeyConflictAsync(
                                companionSecurityFailure,
                                companionSecurityOutcome == KnownHostsOutcome.Revoked,
                                ct).ConfigureAwait(false);
                        }
                        return new SshConnectOutcome.Failed(
                            "Companion SFTP host key did not match the pinned SSH connection key — aborted.",
                            IsSecurityFailure: true,
                            SecurityFailureInfo: companionSecurityFailure);
                    }
                    catch (SshAuthenticationException ex)
                    {
                        try { candidateSftp.Dispose(); } catch { }
                        sftpNotice = $"Connected via SSH (SFTP companion authentication failed: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 120)} — only ssh_exec is active).";
                    }
                    catch (Exception ex) when (ex is SshException or IOException or SocketException or TimeoutException)
                    {
                        try { candidateSftp.Dispose(); } catch { }
                        sftpNotice = $"Connected via SSH (SFTP subsystem unavailable: {TerminalSanitizer.SanitizeSingleLine(ex.Message, 120)} — only ssh_exec is active).";
                    }
                    catch (OperationCanceledException)
                    {
                        try { candidateSftp.Dispose(); } catch { }
                        try { primaryClient.Dispose(); } catch { }
                        return new SshConnectOutcome.Failed("SSH connection cancelled.", WasCancelled: true);
                    }
                }
            }
            else
            {
                sftpNotice = "Connected via SSH (SFTP skipped after interactive/2FA auth to avoid a second challenge — only ssh_exec is active).";
            }

            var session = new SshNetSession(
                generationId,
                pinnedKey,
                config,
                authMethod,
                primaryClient,
                sftpClient,
                sftpSupportsPosixRename,
                request.KnownHostsStore);

            return new SshConnectOutcome.Succeeded(
                session,
                authMethod,
                SftpAvailable: sftpClient is not null,
                sftpNotice,
                warnings);
        }
        catch (OperationCanceledException)
        {
            return new SshConnectOutcome.Failed("SSH connection cancelled.", WasCancelled: true);
        }
        finally
        {
            if (reusablePassword is not null)
                Array.Clear(reusablePassword);

            foreach (var res in keyResourcesToDispose)
            {
                try { res.Dispose(); } catch { }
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
        List<string> warnings,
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

        SshHostKeyInfo? unknownKeyInfo = null;
        SshHostKeyInfo? securityFailureInfo = null;
        KnownHostsOutcome securityFailureOutcome = default;
        SshPinnedHostKey? resolvedPin = pinnedKey;
        string? securityDiagnostic = null;

        client.HostKeyReceived += (_, e) =>
        {
            // Phase 0 empirical rule: HostKeyEventArgs..ctor defaults CanTrust = true!
            e.CanTrust = false;

            if (!AppOwnedKnownHostsStore.TryExtractKeyType(e.HostKey, out var keyType))
            {
                securityFailureOutcome = KnownHostsOutcome.Unsupported;
                securityFailureInfo = BuildHostKeyInfo(config, e, "unknown");
                securityDiagnostic = "Server presented an unsupported host key structure.";
                return;
            }

            var check = knownHostsStore.Check(config, e.HostKeyName, e.HostKey, requiredGenerationPin: pinnedKey);
            switch (check.Outcome)
            {
                case KnownHostsOutcome.Trusted:
                    resolvedPin ??= SshPinnedHostKey.Create(config.HostName, config.Port, keyType, e.HostKey);
                    e.CanTrust = true;
                    break;
                case KnownHostsOutcome.Unknown:
                    unknownKeyInfo = BuildHostKeyInfo(config, e, keyType, check);
                    break;
                default:
                    securityFailureOutcome = check.Outcome;
                    securityFailureInfo = BuildHostKeyInfo(config, e, keyType, check);
                    securityDiagnostic = check.Diagnostic;
                    break;
            }
        };

        // Track PrivateKeyAuthenticationMethod / KeyboardInteractiveAuthenticationMethod activity
        foreach (var m in methods)
        {
            if (m is KeyboardInteractiveAuthenticationMethod ki)
            {
                var roundCount = 0;
                ki.AuthenticationPrompt += (_, e) =>
                {
                    tracker.KeyboardInteractivePrompted = true;
                    if (++roundCount > MaxKeyboardInteractiveRounds || prompter is null)
                    {
                        foreach (var p in e.Prompts)
                            p.Response = string.Empty;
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
                            ? tracker.BrokerChannel.RequestKeyboardInteractiveAsync(promptDto, opCt).GetAwaiter().GetResult()
                            : prompter.PromptKeyboardInteractiveAsync(promptDto, opCt).GetAwaiter().GetResult();

                        if (answers is null)
                        {
                            foreach (var p in e.Prompts)
                                p.Response = string.Empty;
                            return;
                        }

                        for (var i = 0; i < e.Prompts.Count; i++)
                        {
                            e.Prompts[i].Response = i < answers.Length ? new string(answers[i]) : string.Empty;
                        }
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
            if (prompter is not null && methods.OfType<KeyboardInteractiveAuthenticationMethod>().Any())
            {
                var broker = new SshForegroundPromptBroker();
                await broker.RunWithBrokerAsync<object?>(prompter, async ch =>
                {
                    tracker.BrokerChannel = ch;
                    using var cancelReg = opCt.Register(() => Task.Run(() => { try { client.Disconnect(); } catch { } }));
                    await client.ConnectAsync(opCt).ConfigureAwait(false);
                    return null;
                }, opCt).ConfigureAwait(false);
            }
            else
            {
                using var cancelReg = opCt.Register(() => Task.Run(() => { try { client.Disconnect(); } catch { } }));
                await client.ConnectAsync(opCt).ConfigureAwait(false);
            }

            if (securityFailureInfo is not null)
            {
                try { client.Dispose(); } catch { }
                return new PrimaryAttemptResult(
                    null, null, null, securityFailureInfo, securityFailureOutcome,
                    securityDiagnostic ?? "SSH host key verification failed.", null, WasCancelled: false);
            }

            return new PrimaryAttemptResult(
                client, resolvedPin, null, null, default, null, null, WasCancelled: false);
        }
        catch (OperationCanceledException)
        {
            try { client.Dispose(); } catch { }
            return new PrimaryAttemptResult(null, null, null, null, default, "Cancelled", null, WasCancelled: true);
        }
        catch (Exception ex)
        {
            try { client.Dispose(); } catch { }

            if (securityFailureInfo is not null)
            {
                return new PrimaryAttemptResult(
                    null, null, null, securityFailureInfo, securityFailureOutcome,
                    securityDiagnostic ?? TerminalSanitizer.SanitizeSingleLine(ex.Message, 200), ex, WasCancelled: false);
            }

            if (unknownKeyInfo is not null)
            {
                return new PrimaryAttemptResult(
                    null, null, unknownKeyInfo, null, default, null, ex, WasCancelled: false);
            }

            if (opCt.IsCancellationRequested)
            {
                return new PrimaryAttemptResult(null, null, null, null, default, "Cancelled", ex, WasCancelled: true);
            }

            return new PrimaryAttemptResult(
                null, null, null, null, default,
                TerminalSanitizer.SanitizeSingleLine(ex.Message, 240), ex, WasCancelled: false);
        }
    }

    private static async Task<(SshPinnedHostKey? PinnedKey, SshConnectOutcome.Failed? Failure)> ResolveUnknownHostKeyAsync(
        SshHostKeyInfo info,
        SshResolvedConfig config,
        IKnownHostsStore store,
        ISshAuthPrompter prompter,
        CancellationToken ct)
    {
        if (config.StrictHostKeyChecking == SshStrictHostKeyChecking.Yes)
        {
            return (null, new SshConnectOutcome.Failed(
                $"Host key for {info.DisplayHost}:{info.Port} ({info.FingerprintSha256}) is unknown and StrictHostKeyChecking=yes refuses new hosts.",
                IsSecurityFailure: true));
        }

        if (!prompter.CanPrompt)
        {
            return (null, new SshConnectOutcome.Failed(
                $"Host key for {info.DisplayHost}:{info.Port} ({info.FingerprintSha256}) is not in known_hosts; interactive verification is required.",
                IsSecurityFailure: true));
        }

        var decision = await prompter.ConfirmUnknownHostKeyAsync(
            info,
            store.CanSave,
            config.StrictHostKeyChecking,
            ct).ConfigureAwait(false);

        if (decision == SshHostKeyDecision.Deny)
            return (null, new SshConnectOutcome.Failed("Host key verification declined by user."));

        var blobCopy = info.PublicKeyBlob.ToArray();
        if (decision == SshHostKeyDecision.TrustAndSave)
        {
            var saveResult = await store.TrustAndSaveAsync(config, info.KeyAlgorithm, blobCopy, ct)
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
                        ct).ConfigureAwait(false);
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

    private static AuthenticationMethod[] BuildCompanionAuthMethods(
        string user,
        IPrivateKeySource? agentKeySource,
        List<IDisposable> loadedPrivateKeys,
        char[]? password)
    {
        var list = new List<AuthenticationMethod>();
        if (agentKeySource is not null)
            list.Add(new PrivateKeyAuthenticationMethod(user, agentKeySource));
        var fileKeys = loadedPrivateKeys.OfType<IPrivateKeySource>().ToArray();
        if (fileKeys.Length > 0)
            list.Add(new PrivateKeyAuthenticationMethod(user, fileKeys));
        if (password is not null)
            list.Add(new PasswordAuthenticationMethod(user, new string(password)));
        return list.ToArray();
    }

    private static bool ProbePosixRenameSupport(SftpClient sftp)
    {
        try
        {
            var probe = $".sharpcoder-posix-probe-{Guid.NewGuid():N}";
            sftp.RenameFile(probe, probe, isPosix: true);
            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (SshException)
        {
            // Server processed the SSH_FXP_EXTENDED posix-rename@openssh.com request (returned ENOENT/EACCES),
            // proving the extension IS supported without touching any real file!
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static List<string> CollectCandidateKeyPaths(SshConnectRequest request)
    {
        var list = new List<string>();
        foreach (var p in request.ExplicitIdentityFiles)
        {
            if (!string.IsNullOrWhiteSpace(p) && !list.Contains(p, StringComparer.Ordinal))
                list.Add(p);
        }
        foreach (var p in request.ResolvedConfig.IdentityFiles)
        {
            if (!string.IsNullOrWhiteSpace(p) && !list.Contains(p, StringComparer.Ordinal))
                list.Add(p);
        }

        if (!request.ResolvedConfig.IdentitiesOnly && request.ExplicitIdentityFiles.Count == 0)
        {
            var defaults = request.DefaultIdentityPathsOverride ?? GetDefaultIdentityPaths();
            foreach (var p in defaults)
            {
                if (!list.Contains(p, StringComparer.Ordinal))
                    list.Add(p);
            }
        }
        return list;
    }

    private static string[] GetDefaultIdentityPaths()
    {
        var sshDir = Path.Combine(EnvFile.ResolvePath("~"), ".ssh");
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

    private static SshHostKeyInfo BuildHostKeyInfo(
        SshResolvedConfig config,
        HostKeyEventArgs e,
        string keyType,
        KnownHostsCheckResult? check = null) =>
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

    private sealed class AuthTracker(bool hasAgent, bool hasKeyFiles)
    {
        public bool HasAgent { get; } = hasAgent;
        public bool AgentOrKeyAttempted { get; } = hasAgent || hasKeyFiles;
        public bool KeyboardInteractivePrompted { get; set; }
        public ISshInteractivePromptChannel? BrokerChannel { get; set; }
    }

    private sealed record PrimaryAttemptResult(
        SshClient? Client,
        SshPinnedHostKey? PinnedKey,
        SshHostKeyInfo? UnknownHostKeyInfo,
        SshHostKeyInfo? SecurityFailureInfo,
        KnownHostsOutcome SecurityFailureOutcome,
        string? ErrorMessage,
        Exception? Exception,
        bool WasCancelled);
}

/// <summary>Live SSH.NET-backed session bound to a single <see cref="SshConnectionGeneration"/>.</summary>
internal sealed class SshNetSession : ISshSession
{
    private const int ChannelCloseTimeoutMs = 3_000;

    private readonly SshClient _sshClient;
    private readonly SftpClient? _sftpClient;
    private readonly IKnownHostsStore _knownHostsStore;
    private readonly SemaphoreSlim _sftpGate = new(1, 1);
    private int _disposed;
    private int _lossRaised;
    private volatile bool _sftpDead;

    public SshNetSession(
        long generationId,
        SshPinnedHostKey pinnedHostKey,
        SshResolvedConfig config,
        SshAuthMethodKind authMethod,
        SshClient sshClient,
        SftpClient? sftpClient,
        bool sftpSupportsPosixRename,
        IKnownHostsStore knownHostsStore)
    {
        GenerationId = generationId;
        PinnedHostKey = pinnedHostKey;
        Config = config;
        AuthMethod = authMethod;
        _sshClient = sshClient;
        _sftpClient = sftpClient;
        SftpSupportsPosixRename = sftpSupportsPosixRename;
        _knownHostsStore = knownHostsStore;

        _sshClient.ErrorOccurred += OnPrimaryErrorOccurred;
        _sshClient.HostKeyReceived += OnPrimaryRekeyHostKeyReceived;
        if (_sftpClient is not null)
        {
            _sftpClient.ErrorOccurred += OnCompanionErrorOccurred;
            _sftpClient.HostKeyReceived += OnCompanionRekeyHostKeyReceived;
        }
    }

    public long GenerationId { get; }
    public SshPinnedHostKey PinnedHostKey { get; }
    public SshResolvedConfig Config { get; }
    public SshAuthMethodKind AuthMethod { get; }
    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _lossRaised) == 0 && _sshClient.IsConnected;
    public bool SftpAvailable => _sftpClient is not null && !_sftpDead && IsConnected && _sftpClient.IsConnected;
    public bool SftpSupportsPosixRename { get; }

    public event Action<long, string>? TransportLost;

    public async Task<SshExecResult> ExecuteAsync(
        string command,
        TimeSpan timeout,
        int maxCharsPerStream,
        int maxRawBytesPerStream,
        CancellationToken ct)
    {
        EnsureConnected();

        using var cmd = _sshClient.CreateCommand(command, Encoding.UTF8);
        using var execCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        execCts.CancelAfter(timeout);

        var stdoutCollector = new BoundedStreamCollector(maxCharsPerStream, maxRawBytesPerStream);
        var stderrCollector = new BoundedStreamCollector(maxCharsPerStream, maxRawBytesPerStream);

        using var rawCapCts = new CancellationTokenSource();
        using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(execCts.Token, rawCapCts.Token);

        Task execTask;
        try
        {
            execTask = cmd.ExecuteAsync(combinedCts.Token);
        }
        catch (Exception ex) when (ex is SshException or IOException or SocketException or ObjectDisposedException)
        {
            if (!_sshClient.IsConnected)
                RaiseLoss("SSH connection lost while starting command.");
            throw new SshOperationException($"Failed to start remote command: {ex.Message}", isTransportLost: !_sshClient.IsConnected, inner: ex);
        }

        // Phase 0 finding: PipeStream does NOT override ReadAsync (Stream.ReadAsync blocks in
        // Monitor.Wait until PipeStream.Dispose pulses _sync), AND Channel.OnData adjusts SSH window
        // eagerly, so drain BOTH streams continuously on parallel tasks!
        var drainOutTask = Task.Run(() => DrainPipeStream(cmd.OutputStream, stdoutCollector, rawCapCts), CancellationToken.None);
        var drainErrTask = Task.Run(() => DrainPipeStream(cmd.ExtendedOutputStream, stderrCollector, rawCapCts), CancellationToken.None);

        var timedOut = false;
        var cancelled = false;
        var transportLost = false;
        Exception? execException = null;

        try
        {
            await execTask.ConfigureAwait(false);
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
            if (!_sshClient.IsConnected)
                transportLost = true;
        }

        var rawCapTriggered = rawCapCts.IsCancellationRequested;
        if (timedOut || cancelled || rawCapTriggered)
        {
            var closeSucceeded = await TryCancelAndCloseCommandAsync(cmd).ConfigureAwait(false);
            if (!closeSucceeded)
            {
                // Hung cleanup: revoke generation immediately rather than reusing ambiguous transport!
                RevokeAndAbort();
                transportLost = true;
            }
        }
        else
        {
            // Dispose cmd cleanly to ensure streams reach EOF if not already closed.
            try { cmd.Dispose(); } catch { }
        }

        try
        {
            await Task.WhenAll(drainOutTask, drainErrTask)
                .WaitAsync(TimeSpan.FromMilliseconds(ChannelCloseTimeoutMs))
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            RevokeAndAbort();
            transportLost = true;
        }

        if (transportLost)
            RaiseLoss(execException?.Message ?? "SSH connection lost during command execution.");

        var (stdout, outLines, outCapped) = stdoutCollector.FinalizeText();
        var (stderr, errLines, errCapped) = stderrCollector.FinalizeText();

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
            cmd.ExitSignal);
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
        }, timeout, ct);

    public Task<SshDirectoryEntry> SftpLStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
        RunSftpAsync(async (sftp, opCt) =>
        {
            var attrs = await sftp.GetAttributesAsync(remotePath, opCt).ConfigureAwait(false);
            return MapEntry(remotePath, attrs);
        }, timeout, ct);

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
        }, timeout, ct);

    public Task<SshDirectoryEntry> SftpStatAsync(string remotePath, TimeSpan timeout, CancellationToken ct) =>
        RunSftpAsync(async (sftp, opCt) =>
        {
            var file = await sftp.GetAsync(remotePath, opCt).ConfigureAwait(false);
            return MapEntry(file.Name, file.Attributes);
        }, timeout, ct);

    public Task<(IReadOnlyList<SshDirectoryEntry> Entries, bool Truncated)> SftpListDirectoryAsync(
        string remotePath,
        int maxRawEntries,
        TimeSpan timeout,
        CancellationToken ct) =>
        RunSftpAsync(async (sftp, opCt) =>
        {
            var list = new List<SshDirectoryEntry>(Math.Min(maxRawEntries, 256));
            var truncated = false;
            await foreach (var item in sftp.ListDirectoryAsync(remotePath, opCt).ConfigureAwait(false))
            {
                if (item.Name is "." or "..")
                    continue;
                if (list.Count >= maxRawEntries)
                {
                    truncated = true;
                    break;
                }
                list.Add(MapEntry(item.Name, item.Attributes));
            }
            return ((IReadOnlyList<SshDirectoryEntry>)list, truncated);
        }, timeout, ct);

    public Task SftpCreateNewAndRenameAsync(
        string tempPath,
        string finalPath,
        byte[] bytes,
        TimeSpan timeout,
        CancellationToken ct) =>
        RunSftpAsync(async (sftp, opCt) =>
        {
            var wroteTemp = false;
            try
            {
                await using (var s = await sftp.OpenAsync(tempPath, FileMode.CreateNew, FileAccess.Write, opCt).ConfigureAwait(false))
                {
                    wroteTemp = true;
                    await s.WriteAsync(bytes, opCt).ConfigureAwait(false);
                    await s.FlushAsync(opCt).ConfigureAwait(false);
                }

                await sftp.RenameFileAsync(tempPath, finalPath, opCt).ConfigureAwait(false);
                wroteTemp = false;
            }
            finally
            {
                if (wroteTemp)
                {
                    try { await sftp.DeleteAsync(tempPath, CancellationToken.None).ConfigureAwait(false); } catch { }
                }
            }
        }, timeout, ct);

    public Task SftpOverwriteViaPosixRenameAsync(
        string tempPath,
        string finalPath,
        byte[] bytes,
        TimeSpan timeout,
        CancellationToken ct) =>
        RunSftpAsync(async (sftp, opCt) =>
        {
            if (!SftpSupportsPosixRename)
            {
                throw new SshOperationException(
                    "Remote SFTP server does not advertise atomic overwrite (posix-rename@openssh.com); refusing destructive truncation.",
                    isUnsupportedOperation: true);
            }

            var wroteTemp = false;
            try
            {
                await using (var s = await sftp.OpenAsync(tempPath, FileMode.CreateNew, FileAccess.Write, opCt).ConfigureAwait(false))
                {
                    wroteTemp = true;
                    await s.WriteAsync(bytes, opCt).ConfigureAwait(false);
                    await s.FlushAsync(opCt).ConfigureAwait(false);
                }

                // Phase 0 empirical finding: SSH.NET only exposes posix-rename@openssh.com via sync RenameFile(isPosix: true)!
                await Task.Run(() => sftp.RenameFile(tempPath, finalPath, isPosix: true), opCt).ConfigureAwait(false);
                wroteTemp = false;
            }
            catch (NotSupportedException ex)
            {
                throw new SshOperationException(
                    "Remote SFTP server does not support posix-rename@openssh.com; refusing destructive overwrite.",
                    isUnsupportedOperation: true,
                    inner: ex);
            }
            finally
            {
                if (wroteTemp)
                {
                    try { await sftp.DeleteAsync(tempPath, CancellationToken.None).ConfigureAwait(false); } catch { }
                }
            }
        }, timeout, ct);

    public async Task TrySftpDeleteTempAsync(string tempPath, TimeSpan timeout)
    {
        if (!SftpAvailable)
            return;
        try
        {
            await RunSftpAsync(
                (sftp, opCt) => sftp.DeleteAsync(tempPath, opCt),
                timeout,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort orphan temp cleanup
        }
    }

    public void RevokeAndAbort()
    {
        RaiseLoss("SSH session aborted due to security check or hung operation cleanup.");
        DisposeClientsSync();
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        UnsubscribeEvents();
        DisposeClientsSync();
        _sftpGate.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<T> RunSftpAsync<T>(
        Func<SftpClient, CancellationToken, Task<T>> action,
        TimeSpan timeout,
        CancellationToken ct)
    {
        EnsureConnected();
        if (!SftpAvailable || _sftpClient is null)
            throw new SshOperationException("SFTP is not available on this SSH connection.");

        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(timeout);

        await _sftpGate.WaitAsync(deadlineCts.Token).ConfigureAwait(false);
        try
        {
            return await action(_sftpClient, deadlineCts.Token).WaitAsync(deadlineCts.Token).ConfigureAwait(false);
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
                throw new SshOperationException($"SSH connection lost during SFTP operation: {ex.Message}", isTransportLost: true, inner: ex);
            }
            if (!_sftpClient.IsConnected)
                _sftpDead = true;
            throw new SshOperationException($"SFTP transport error: {ex.Message}", isTransportLost: !_sshClient.IsConnected, inner: ex);
        }
        catch (SshException ex)
        {
            throw new SshOperationException(ex.Message, inner: ex);
        }
        finally
        {
            _sftpGate.Release();
        }
    }

    private Task RunSftpAsync(
        Func<SftpClient, CancellationToken, Task> action,
        TimeSpan timeout,
        CancellationToken ct) =>
        RunSftpAsync<bool>(async (sftp, opCt) =>
        {
            await action(sftp, opCt).ConfigureAwait(false);
            return true;
        }, timeout, ct);

    private static async Task<bool> TryCancelAndCloseCommandAsync(SshCommand cmd)
    {
        try
        {
            await Task.Run(() => cmd.CancelAsync(forceKill: false, millisecondsTimeout: ChannelCloseTimeoutMs))
                .WaitAsync(TimeSpan.FromMilliseconds(ChannelCloseTimeoutMs + 500))
                .ConfigureAwait(false);
            cmd.Dispose();
            return true;
        }
        catch
        {
            try { cmd.Dispose(); } catch { }
            return false;
        }
    }

    private static void DrainPipeStream(
        Stream stream,
        BoundedStreamCollector collector,
        CancellationTokenSource rawCapCts)
    {
        var buf = new byte[16_384];
        try
        {
            while (true)
            {
                var read = stream.Read(buf, 0, buf.Length);
                if (read == 0)
                    break;
                if (!collector.AddBytes(buf.AsSpan(0, read)))
                {
                    rawCapCts.Cancel();
                    break;
                }
            }
        }
        catch
        {
            // PipeStream disposed or aborted during cancellation.
        }
    }

    private void OnPrimaryErrorOccurred(object? sender, ExceptionEventArgs e)
    {
        RaiseLoss(e.Exception?.Message ?? "SSH connection lost.");
    }

    private void OnPrimaryRekeyHostKeyReceived(object? sender, HostKeyEventArgs e)
    {
        // Phase 0 verified rekeys invoke HostKeyReceived again; never prompt on rekey and
        // enforce exact generation pin byte-for-byte!
        e.CanTrust = false;
        if (!AppOwnedKnownHostsStore.TryExtractKeyType(e.HostKey, out var keyType))
        {
            RaiseLoss("SSH rekey presented an invalid host key.");
            return;
        }

        var check = _knownHostsStore.Check(Config, e.HostKeyName, e.HostKey, requiredGenerationPin: PinnedHostKey);
        if (check.Outcome == KnownHostsOutcome.Trusted &&
            PinnedHostKey.Matches(Config.HostName, Config.Port, keyType, e.HostKey))
        {
            e.CanTrust = true;
            return;
        }

        RaiseLoss("SSH rekey host key mismatch — connection terminated.");
    }

    private void OnCompanionErrorOccurred(object? sender, ExceptionEventArgs e)
    {
        _sftpDead = true;
    }

    private void OnCompanionRekeyHostKeyReceived(object? sender, HostKeyEventArgs e)
    {
        e.CanTrust = false;
        if (AppOwnedKnownHostsStore.TryExtractKeyType(e.HostKey, out var keyType) &&
            PinnedHostKey.Matches(Config.HostName, Config.Port, keyType, e.HostKey))
        {
            var check = _knownHostsStore.Check(Config, e.HostKeyName, e.HostKey, requiredGenerationPin: PinnedHostKey);
            if (check.Outcome == KnownHostsOutcome.Trusted)
            {
                e.CanTrust = true;
                return;
            }
        }

        _sftpDead = true;
        RaiseLoss("Companion SFTP rekey host key mismatch — SSH connection terminated.");
    }

    private void RaiseLoss(string reason)
    {
        if (Interlocked.Exchange(ref _lossRaised, 1) != 0)
            return;
        if (Volatile.Read(ref _disposed) != 0)
            return;
        TransportLost?.Invoke(GenerationId, TerminalSanitizer.SanitizeSingleLine(reason, 200));
    }

    private void UnsubscribeEvents()
    {
        _sshClient.ErrorOccurred -= OnPrimaryErrorOccurred;
        _sshClient.HostKeyReceived -= OnPrimaryRekeyHostKeyReceived;
        if (_sftpClient is not null)
        {
            _sftpClient.ErrorOccurred -= OnCompanionErrorOccurred;
            _sftpClient.HostKeyReceived -= OnCompanionRekeyHostKeyReceived;
        }
    }

    private void DisposeClientsSync()
    {
        UnsubscribeEvents();
        if (_sftpClient is not null)
        {
            try { _sftpClient.Disconnect(); } catch { }
            try { _sftpClient.Dispose(); } catch { }
        }
        try { _sshClient.Disconnect(); } catch { }
        try { _sshClient.Dispose(); } catch { }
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
        return new SshDirectoryEntry(
            TerminalSanitizer.SanitizeSingleLine(name, 260),
            a.IsDirectory,
            a.IsSymbolicLink,
            a.Size,
            new string(perms),
            a.LastWriteTimeUtc);
    }
}

/// <summary>
/// Thread-confined bounded UTF-8 head+tail collector with hard raw-byte ceiling so flooded
/// <c>ssh_exec</c> streams cannot OOM the CLI.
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
    private bool _capped;

    public bool AddBytes(ReadOnlySpan<byte> bytes)
    {
        _rawBytes += bytes.Length;
        if (_rawBytes > maxRawBytes)
            return false;

        var charCount = _decoder.GetChars(bytes, _charBuf, flush: false);
        AppendChars(_charBuf.AsSpan(0, charCount));
        return true;
    }

    public (string Text, int Lines, bool Capped) FinalizeText()
    {
        var tailChars = _decoder.GetChars([], _charBuf, flush: true);
        if (tailChars > 0)
            AppendChars(_charBuf.AsSpan(0, tailChars));

        if (!_capped)
            return (_head.ToString(), _lineCount, false);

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

        if (!_capped)
        {
            var headSpace = _headCap - _head.Length;
            if (chars.Length <= headSpace)
            {
                _head.Append(chars);
                return;
            }
            if (headSpace > 0)
            {
                _head.Append(chars[..headSpace]);
                chars = chars[headSpace..];
            }
            _capped = true;
        }

        if (chars.Length >= _tailCap)
        {
            _tail.Clear();
            _tail.Append(chars[^_tailCap..]);
        }
        else
        {
            var overflow = _tail.Length + chars.Length - _tailCap;
            if (overflow > 0)
                _tail.Remove(0, overflow);
            _tail.Append(chars);
        }
    }
}
