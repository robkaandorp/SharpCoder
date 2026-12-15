using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>User response to an unknown host-key TOFU prompt.</summary>
internal enum SshHostKeyDecision
{
    Deny,
    TrustOnce,
    TrustAndSave,
}

/// <summary>Server-supplied keyboard-interactive challenge metadata (treated as untrusted).</summary>
internal sealed record SshKeyboardInteractivePrompt(
    string Name,
    string Instruction,
    IReadOnlyList<string> Prompts);

/// <summary>
/// Foreground-only interactive prompter for SSH host-key verification, masked passphrases/passwords,
/// keyboard-interactive authentication, and single-key SSH approvals.
/// </summary>
internal interface ISshAuthPrompter
{
    bool CanPrompt { get; }

    Task<SshHostKeyDecision> ConfirmUnknownHostKeyAsync(
        SshHostKeyInfo info,
        bool canSavePin,
        SshStrictHostKeyChecking strictPolicy,
        CancellationToken ct);

    Task ShowHostKeyConflictAsync(SshHostKeyInfo info, bool isRevoked, CancellationToken ct);

    Task<char[]?> PromptSecretAsync(string promptLabel, CancellationToken ct);

    Task<char[][]?> PromptKeyboardInteractiveAsync(SshKeyboardInteractivePrompt prompt, CancellationToken ct);

    Task<char?> PromptSingleKeyAsync(
        IReadOnlySet<char> allowedLowerChars,
        char defaultLowerChar,
        CancellationToken ct);

    /// <summary>
    /// Executes an interactive approval sequence (preview rendering, prompt output, single-key read,
    /// and decision commit/output) inside a single foreground terminal-ownership and status-pause scope.
    /// </summary>
    async Task<char?> PromptApprovalAsync(
        Action renderPreviewAndPrompt,
        IReadOnlySet<char> allowedLowerChars,
        char defaultLowerChar,
        Action<char?>? onAnswered,
        CancellationToken ct)
    {
        renderPreviewAndPrompt();
        var key = await PromptSingleKeyAsync(allowedLowerChars, defaultLowerChar, ct).ConfigureAwait(false);
        onAnswered?.Invoke(key);
        return key;
    }
}

/// <summary>Channel exposed to worker threads during <see cref="SshForegroundPromptBroker"/> connect loops.</summary>
internal interface ISshInteractivePromptChannel
{
    Task<char[][]?> RequestKeyboardInteractiveAsync(SshKeyboardInteractivePrompt prompt, CancellationToken ct);
}

/// <summary>
/// Exclusive foreground prompt broker allocating a fresh bounded channel per run so transport
/// workers never acquire <see cref="InputOwnershipGate"/> or read <see cref="Console"/> directly,
/// while coupling pump and worker cancellation cleanly in both directions.
/// </summary>
internal sealed class SshForegroundPromptBroker
{
    private sealed record PromptWork(
        SshKeyboardInteractivePrompt Prompt,
        TaskCompletionSource<char[][]?> ReplyTcs,
        CancellationToken RequestCt);

    public async Task<T> RunWithBrokerAsync<T>(
        ISshAuthPrompter prompter,
        Func<ISshInteractivePromptChannel, Task<T>> connectWork,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prompter);
        ArgumentNullException.ThrowIfNull(connectWork);

        var channel = Channel.CreateBounded<PromptWork>(
            new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = false });
        var workerChannel = new WorkerChannel(channel.Writer);

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workTask = Task.Run(() => connectWork(workerChannel), runCts.Token);
        var pumpTask = PumpPromptsAsync(channel.Reader, prompter, workTask, runCts.Token);

        try
        {
            return await workTask.ConfigureAwait(false);
        }
        finally
        {
            channel.Writer.TryComplete();
            try { runCts.Cancel(); } catch { }
            try { await pumpTask.ConfigureAwait(false); } catch { }
        }
    }

    private static async Task PumpPromptsAsync(
        ChannelReader<PromptWork> reader,
        ISshAuthPrompter prompter,
        Task workTask,
        CancellationToken runCt)
    {
        try
        {
            while (!workTask.IsCompleted && !runCt.IsCancellationRequested)
            {
                var readTask = reader.WaitToReadAsync(runCt).AsTask();
                var completed = await Task.WhenAny(workTask, readTask).ConfigureAwait(false);
                if (completed == workTask)
                    break;

                if (!await readTask.ConfigureAwait(false))
                    break;

                while (reader.TryRead(out var item))
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(runCt, item.RequestCt);
                    char[][]? reply = null;
                    try
                    {
                        reply = await prompter.PromptKeyboardInteractiveAsync(item.Prompt, linked.Token)
                            .ConfigureAwait(false);
                        if (!item.ReplyTcs.TrySetResult(reply) && reply is not null)
                            ClearSecrets(reply);
                    }
                    catch (OperationCanceledException ex)
                    {
                        if (reply is not null)
                            ClearSecrets(reply);
                        item.ReplyTcs.TrySetCanceled(ex.CancellationToken);
                    }
                    catch (Exception ex)
                    {
                        if (reply is not null)
                            ClearSecrets(reply);
                        item.ReplyTcs.TrySetException(ex);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown on cancellation; finally drains any queued items.
        }
        finally
        {
            while (reader.TryRead(out var leftover))
                leftover.ReplyTcs.TrySetCanceled(runCt);
        }
    }

    private static void ClearSecrets(char[][] arrays)
    {
        foreach (var arr in arrays)
            Array.Clear(arr);
    }

    private sealed class WorkerChannel(ChannelWriter<PromptWork> writer) : ISshInteractivePromptChannel
    {
        public async Task<char[][]?> RequestKeyboardInteractiveAsync(
            SshKeyboardInteractivePrompt prompt,
            CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<char[][]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var item = new PromptWork(prompt, tcs, ct);
            await writer.WriteAsync(item, ct).ConfigureAwait(false);
            try
            {
                return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // If the prompt completes right as we cancel, clear any undelivered secrets.
                if (tcs.Task.IsCompletedSuccessfully && tcs.Task.Result is { } late)
                    ClearSecrets(late);
                throw;
            }
        }
    }
}

/// <summary>
/// Terminal implementation of <see cref="ISshAuthPrompter"/> using Spectre widgets,
/// <see cref="InputOwnershipGate"/> foreground leases, and a wakeable <see cref="IRawConsoleKeyReader"/>
/// polling loop that leaves zero orphan reader threads on timeout or cancellation.
/// </summary>
internal sealed class TerminalSshAuthPrompter : ISshAuthPrompter
{
    public const int MaxSecretChars = 1024;
    public const int MaxKeyboardInteractiveFields = 8;
    public const int MaxKeyboardInteractiveTotalUtf8Bytes = 4096;
    private static readonly TimeSpan KeyPollSlice = TimeSpan.FromMilliseconds(15);
    private static readonly TimeSpan DefaultPromptTimeout = TimeSpan.FromSeconds(60);

    private readonly IAnsiConsole _console;
    private readonly Func<bool> _canPrompt;
    private readonly Func<InputOwnershipGate?>? _inputOwnership;
    private readonly IRawConsoleKeyReader _keyReader;
    private readonly Action? _pauseStatus;
    private readonly Action? _resumeStatus;
    private readonly Action? _requestOperationCancel;
    private readonly bool _useNativeConsoleControl;
    private readonly TimeSpan _promptTimeout;

    public TerminalSshAuthPrompter(
        IAnsiConsole console,
        Func<bool> canPrompt,
        Func<InputOwnershipGate?>? inputOwnership = null,
        IRawConsoleKeyReader? keyReader = null,
        Action? pauseStatus = null,
        Action? resumeStatus = null,
        Action? requestOperationCancel = null,
        bool useNativeConsoleControl = true,
        TimeSpan? promptTimeout = null)
    {
        _console = console ?? throw new ArgumentNullException(nameof(console));
        _canPrompt = canPrompt ?? throw new ArgumentNullException(nameof(canPrompt));
        _inputOwnership = inputOwnership;
        _keyReader = keyReader ?? new SystemRawConsoleKeyReader();
        _pauseStatus = pauseStatus;
        _resumeStatus = resumeStatus;
        _requestOperationCancel = requestOperationCancel;
        _useNativeConsoleControl = useNativeConsoleControl;
        _promptTimeout = promptTimeout ?? DefaultPromptTimeout;
    }

    public bool CanPrompt => _canPrompt();

    public Task<SshHostKeyDecision> ConfirmUnknownHostKeyAsync(
        SshHostKeyInfo info,
        bool canSavePin,
        SshStrictHostKeyChecking strictPolicy,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(info);
        ct.ThrowIfCancellationRequested();

        if (!CanPrompt || strictPolicy == SshStrictHostKeyChecking.Yes)
            return Task.FromResult(SshHostKeyDecision.Deny);

        return RunUnderForegroundOwnership(ct, () =>
        {
            var hostLabel = TerminalSanitizer.SanitizeSingleLine(info.DisplayHost, 128);
            var keyType = TerminalSanitizer.SanitizeSingleLine(info.KeyType, 64);
            var algo = TerminalSanitizer.SanitizeSingleLine(info.KeyAlgorithm, 64);
            var fp = TerminalSanitizer.SanitizeSingleLine(info.FingerprintSha256, 128);

            var lines = new List<string>
            {
                $"The authenticity of host '[bold]{Markup.Escape(hostLabel)}[/]' (port {info.Port}) cannot be established.",
                $"{Markup.Escape(keyType)} ({Markup.Escape(algo)}, {info.KeyLengthBits} bits) fingerprint:",
                $"  [bold yellow]{Markup.Escape(fp)}[/]",
                string.Empty,
                "[dim]Note: First-use trust does not defend against an active MITM unless verified out of band.[/]"
            };

            if (info.ExistingKeyTypes is { Count: > 0 })
            {
                lines.Add($"[yellow]Stored key type(s): {Markup.Escape(string.Join(", ", info.ExistingKeyTypes))}[/]");
            }

            if (!canSavePin)
            {
                lines.Add("[dim]--no-session-history is active: saving new pins is disabled; [[o]]nce is available.[/]");
            }

            var panel = new Panel(new Markup(string.Join("\n", lines)))
            {
                Header = new PanelHeader(" SSH Host Key Verification ", Justify.Left),
                Border = BoxBorder.Double,
                BorderStyle = new Style(Color.Yellow),
                Padding = new Padding(1, 0, 1, 0),
            };
            SpectreWidgets.WriteBlankLine(_console);
            SpectreWidgets.WriteWidgetLine(_console, panel);

            var promptMarkup = canSavePin
                ? "[yellow]Trust this host key?[/] [bold][[y]][/]es (save)  [bold][[o]][/]nce (this session)  [bold][[n]][/]o (default): "
                : "[yellow]Trust this host key?[/] [bold][[o]][/]nce (this session)  [bold][[n]][/]o (default): ";
            SpectreWidgets.WriteMarkup(_console, promptMarkup);

            // One absolute deadline so ignored keys never extend the prompt indefinitely.
            var deadline = Environment.TickCount64 + (long)_promptTimeout.TotalMilliseconds;
            while (true)
            {
                var remainingMs = deadline - Environment.TickCount64;
                if (remainingMs <= 0)
                {
                    DrainPendingKeys();
                    SpectreWidgets.WriteMarkupLine(_console, "[dim]no (timed out)[/]");
                    return SshHostKeyDecision.Deny;
                }

                var key = ReadKeyWakeable(TimeSpan.FromMilliseconds(remainingMs), ct);
                if (key is null)
                {
                    DrainPendingKeys();
                    SpectreWidgets.WriteMarkupLine(_console, "[dim]no (timed out)[/]");
                    return SshHostKeyDecision.Deny;
                }

                var k = key.Value;
                if (IsCtrlC(k))
                {
                    DrainPendingKeys();
                    _requestOperationCancel?.Invoke();
                    SpectreWidgets.WriteMarkupLine(_console, "[dim](cancelled)[/]");
                    throw new OperationCanceledException(ct);
                }

                if (k.Key == ConsoleKey.Escape)
                {
                    DrainPendingKeys();
                    SpectreWidgets.WriteMarkupLine(_console, "[dim]no[/]");
                    return SshHostKeyDecision.Deny;
                }

                if (k.Key == ConsoleKey.Enter)
                {
                    SpectreWidgets.WriteMarkupLine(_console, "[dim]no[/]");
                    return SshHostKeyDecision.Deny;
                }

                var lower = char.ToLowerInvariant(k.KeyChar);
                if (lower == 'y' && canSavePin)
                {
                    SpectreWidgets.WriteMarkupLine(_console, "[green]yes (save)[/]");
                    return SshHostKeyDecision.TrustAndSave;
                }
                if (lower == 'o')
                {
                    SpectreWidgets.WriteMarkupLine(_console, "[cyan]once[/]");
                    return SshHostKeyDecision.TrustOnce;
                }
                if (lower == 'n')
                {
                    SpectreWidgets.WriteMarkupLine(_console, "[dim]no[/]");
                    return SshHostKeyDecision.Deny;
                }
            }
        });
    }

    public Task ShowHostKeyConflictAsync(SshHostKeyInfo info, bool isRevoked, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(info);
        ct.ThrowIfCancellationRequested();

        var hostLabel = TerminalSanitizer.SanitizeSingleLine(info.DisplayHost, 128);
        var fp = TerminalSanitizer.SanitizeSingleLine(info.FingerprintSha256, 128);
        var keyType = TerminalSanitizer.SanitizeSingleLine(info.KeyType, 64);

        var lines = new List<string>
        {
            isRevoked
                ? "[bold red]REVOKED SSH HOST KEY — CONNECTION ABORTED![/]"
                : "[bold red]REMOTE HOST IDENTIFICATION HAS CHANGED — CONNECTION ABORTED![/]",
            $"Host: {Markup.Escape(hostLabel)} (port {info.Port})",
            $"Presented: {Markup.Escape(keyType)}  {Markup.Escape(fp)}",
        };

        if (!string.IsNullOrWhiteSpace(info.ConflictSource))
        {
            var src = TerminalSanitizer.SanitizeSingleLine(info.ConflictSource, 160);
            var lineSuffix = info.ConflictLine is { } l ? $":{l}" : string.Empty;
            lines.Add($"Conflicting pin: {Markup.Escape(src + lineSuffix)}");
        }
        if (!string.IsNullOrWhiteSpace(info.ConflictFingerprintSha256))
        {
            lines.Add($"Expected:  {Markup.Escape(TerminalSanitizer.SanitizeSingleLine(info.ConflictFingerprintSha256, 128))}");
        }
        lines.Add("Verify with the server administrator or remove the stale pin before reconnecting.");

        var panel = new Panel(new Markup(string.Join("\n", lines)))
        {
            Header = new PanelHeader(" SSH Security Error ", Justify.Left),
            Border = BoxBorder.Double,
            BorderStyle = new Style(Color.Red),
            Padding = new Padding(1, 0, 1, 0),
        };
        SpectreWidgets.WriteBlankLine(_console);
        SpectreWidgets.WriteWidgetLine(_console, panel);
        return Task.CompletedTask;
    }

    public Task<char[]?> PromptSecretAsync(string promptLabel, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!CanPrompt)
            return Task.FromResult<char[]?>(null);

        return RunUnderForegroundOwnership(ct, () =>
        {
            var safeLabel = TerminalSanitizer.SanitizeSingleLine(promptLabel, 160);
            SpectreWidgets.WriteMarkup(_console, $"[yellow]{Markup.Escape(safeLabel)}[/]");
            return ReadMaskedSecret(_promptTimeout, MaxSecretChars, MaxKeyboardInteractiveTotalUtf8Bytes, ct);
        });
    }

    public Task<char[][]?> PromptKeyboardInteractiveAsync(SshKeyboardInteractivePrompt prompt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ct.ThrowIfCancellationRequested();
        if (!CanPrompt)
            return Task.FromResult<char[][]?>(null);

        if (prompt.Prompts.Count == 0)
            return Task.FromResult<char[][]?>(Array.Empty<char[]>());

        if (prompt.Prompts.Count > MaxKeyboardInteractiveFields)
        {
            SpectreWidgets.WriteMarkupLine(
                _console,
                $"[red]error:[/] Server requested {prompt.Prompts.Count} interactive fields (max {MaxKeyboardInteractiveFields}).");
            return Task.FromResult<char[][]?>(null);
        }

        return RunUnderForegroundOwnership(ct, () =>
        {
            var headerLines = new List<string> { "[dim]UNTRUSTED SERVER PROMPT — all responses are masked[/]" };
            var name = TerminalSanitizer.SanitizeSingleLine(prompt.Name, 160);
            var instruction = TerminalSanitizer.SanitizeForDisplay(prompt.Instruction, preserveNewlines: true).Trim();
            if (name.Length > 0)
                headerLines.Add($"[bold]{Markup.Escape(name)}[/]");
            if (instruction.Length > 0)
                headerLines.Add(Markup.Escape(instruction.Length > 2048 ? instruction[..2048] + "…" : instruction));

            var panel = new Panel(new Markup(string.Join("\n", headerLines)))
            {
                Header = new PanelHeader(" SSH Keyboard-Interactive Auth ", Justify.Left),
                Border = BoxBorder.Rounded,
                BorderStyle = new Style(Color.Yellow),
                Padding = new Padding(1, 0, 1, 0),
            };
            SpectreWidgets.WriteBlankLine(_console);
            SpectreWidgets.WriteWidgetLine(_console, panel);

            var responses = new List<char[]>(prompt.Prompts.Count);
            var remainingUtf8Budget = MaxKeyboardInteractiveTotalUtf8Bytes;
            try
            {
                foreach (var p in prompt.Prompts)
                {
                    var fieldLabel = TerminalSanitizer.SanitizeSingleLine(p, 160);
                    if (fieldLabel.Length == 0)
                        fieldLabel = "Response: ";
                    else if (!fieldLabel.EndsWith(' '))
                        fieldLabel += " ";

                    SpectreWidgets.WriteMarkup(_console, $"[yellow]{Markup.Escape(fieldLabel)}[/]");
                    var answer = ReadMaskedSecret(_promptTimeout, MaxSecretChars, remainingUtf8Budget, ct);
                    if (answer is null)
                    {
                        foreach (var prev in responses)
                            Array.Clear(prev);
                        return null;
                    }
                    remainingUtf8Budget -= Encoding.UTF8.GetByteCount(answer);
                    responses.Add(answer);
                }
                return responses.ToArray();
            }
            catch
            {
                foreach (var prev in responses)
                    Array.Clear(prev);
                throw;
            }
        });
    }

    public Task<char?> PromptSingleKeyAsync(
        IReadOnlySet<char> allowedLowerChars,
        char defaultLowerChar,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(allowedLowerChars);
        ct.ThrowIfCancellationRequested();
        if (!CanPrompt)
            return Task.FromResult<char?>(null);

        return RunUnderForegroundOwnership(ct, () => ReadSingleKeyCore(allowedLowerChars, defaultLowerChar, ct));
    }

    public Task<char?> PromptApprovalAsync(
        Action renderPreviewAndPrompt,
        IReadOnlySet<char> allowedLowerChars,
        char defaultLowerChar,
        Action<char?>? onAnswered,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(renderPreviewAndPrompt);
        ArgumentNullException.ThrowIfNull(allowedLowerChars);
        ct.ThrowIfCancellationRequested();
        if (!CanPrompt)
            return Task.FromResult<char?>(null);

        return RunUnderForegroundOwnership(ct, () =>
        {
            renderPreviewAndPrompt();
            var key = ReadSingleKeyCore(allowedLowerChars, defaultLowerChar, ct);
            onAnswered?.Invoke(key);
            return key;
        });
    }

    private char? ReadSingleKeyCore(
        IReadOnlySet<char> allowedLowerChars,
        char defaultLowerChar,
        CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)_promptTimeout.TotalMilliseconds;
        while (true)
        {
            var remainingMs = deadline - Environment.TickCount64;
            if (remainingMs <= 0)
            {
                DrainPendingKeys();
                return defaultLowerChar;
            }

            var key = ReadKeyWakeable(TimeSpan.FromMilliseconds(remainingMs), ct);
            if (key is null)
            {
                DrainPendingKeys();
                return defaultLowerChar;
            }

            var k = key.Value;
            if (IsCtrlC(k))
            {
                DrainPendingKeys();
                _requestOperationCancel?.Invoke();
                throw new OperationCanceledException(ct);
            }

            if (k.Key == ConsoleKey.Escape)
            {
                DrainPendingKeys();
                return defaultLowerChar;
            }

            if (k.Key == ConsoleKey.Enter)
                return defaultLowerChar;

            var lower = char.ToLowerInvariant(k.KeyChar);
            if (allowedLowerChars.Contains(lower))
                return lower;
        }
    }

    private Task<T> RunUnderForegroundOwnership<T>(CancellationToken ct, Func<T> action)
    {
        var lease = _inputOwnership?.Invoke()?.EnterForeground(ct);
        try
        {
            var prevTreatCtrlC = false;
            var modifiedCtrlC = false;
            try
            {
                _pauseStatus?.Invoke();
                if (_useNativeConsoleControl)
                {
                    try
                    {
                        prevTreatCtrlC = Console.TreatControlCAsInput;
                        Console.TreatControlCAsInput = true;
                        modifiedCtrlC = true;
                    }
                    catch (IOException) { }
                }

                return Task.FromResult(action());
            }
            finally
            {
                if (modifiedCtrlC)
                {
                    try { Console.TreatControlCAsInput = prevTreatCtrlC; } catch (IOException) { }
                }
                _resumeStatus?.Invoke();
            }
        }
        finally
        {
            // Outer finally guarantees lease release even if _resumeStatus throws!
            lease?.Dispose();
        }
    }

    private char[]? ReadMaskedSecret(TimeSpan timeout, int maxChars, int maxUtf8Bytes, CancellationToken ct)
    {
        var buffer = new char[Math.Max(1, maxChars)];
        var len = 0;
        var utf8Bytes = 0;
        var overflowed = false;
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;

        try
        {
            while (true)
            {
                var remainingMs = deadline - Environment.TickCount64;
                if (remainingMs <= 0)
                {
                    DrainPendingKeys();
                    SpectreWidgets.WriteMarkupLine(_console, "[dim](timed out)[/]");
                    return null;
                }

                var key = ReadKeyWakeable(TimeSpan.FromMilliseconds(remainingMs), ct);
                if (key is null)
                {
                    DrainPendingKeys();
                    SpectreWidgets.WriteMarkupLine(_console, "[dim](timed out)[/]");
                    return null;
                }

                var k = key.Value;
                if (IsCtrlC(k))
                {
                    DrainPendingKeys();
                    _requestOperationCancel?.Invoke();
                    SpectreWidgets.WriteMarkupLine(_console, "[dim](cancelled)[/]");
                    throw new OperationCanceledException(ct);
                }

                if (k.Key == ConsoleKey.Escape)
                {
                    DrainPendingKeys();
                    SpectreWidgets.WriteMarkupLine(_console, "[dim](cancelled)[/]");
                    return null;
                }

                if (k.Key == ConsoleKey.Enter)
                {
                    SpectreWidgets.WriteBlankLine(_console);
                    if (overflowed)
                    {
                        DrainPendingKeys();
                        SpectreWidgets.WriteMarkupLine(
                            _console,
                            $"[red]error:[/] Secret input exceeded maximum length ({maxChars} chars / {maxUtf8Bytes} bytes) and was rejected.");
                        return null;
                    }
                    var copy = new char[len];
                    Array.Copy(buffer, copy, len);
                    return copy;
                }

                if (k.Key == ConsoleKey.Backspace || k.KeyChar == '\x7f' || k.KeyChar == '\b')
                {
                    if (len > 0)
                    {
                        var removed = buffer[--len];
                        buffer[len] = '\0';
                        utf8Bytes = Math.Max(0, utf8Bytes - Encoding.UTF8.GetByteCount(new ReadOnlySpan<char>(in removed)));
                        SpectreWidgets.WriteText(_console, "\b \b");
                    }
                    continue;
                }

                if (k.Key == ConsoleKey.U && (k.Modifiers & ConsoleModifiers.Control) != 0)
                {
                    if (len > 0)
                    {
                        SpectreWidgets.WriteText(_console, string.Concat(Enumerable.Repeat("\b \b", len)));
                        Array.Clear(buffer, 0, len);
                        len = 0;
                        utf8Bytes = 0;
                    }
                    overflowed = false;
                    continue;
                }

                if (!char.IsControl(k.KeyChar))
                {
                    var ch = k.KeyChar;
                    var charBytes = Encoding.UTF8.GetByteCount(new ReadOnlySpan<char>(in ch));
                    if (len >= maxChars || utf8Bytes + charBytes > maxUtf8Bytes)
                    {
                        // Reject overlength secret explicitly on Enter rather than silently truncating!
                        overflowed = true;
                        continue;
                    }
                    buffer[len++] = k.KeyChar;
                    utf8Bytes += charBytes;
                    SpectreWidgets.WriteText(_console, "*");
                }
            }
        }
        catch (OperationCanceledException)
        {
            DrainPendingKeys();
            throw;
        }
        finally
        {
            Array.Clear(buffer);
        }
    }

    private ConsoleKeyInfo? ReadKeyWakeable(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)Math.Ceiling(timeout.TotalMilliseconds);
        while (true)
        {
            if (ct.IsCancellationRequested)
            {
                DrainPendingKeys();
                throw new OperationCanceledException(ct);
            }

            if (_keyReader.KeyAvailable && _keyReader.TryReadKey(out var key))
                return key;

            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
                return null;

            var slice = remaining < (long)KeyPollSlice.TotalMilliseconds
                ? TimeSpan.FromMilliseconds(remaining)
                : KeyPollSlice;
            _keyReader.WaitForKey(slice);
        }
    }

    private void DrainPendingKeys()
    {
        if (_useNativeConsoleControl)
            TryNativeFlushInputBuffer();

        var deadline = Environment.TickCount64 + 30;
        while (Environment.TickCount64 < deadline && _keyReader.KeyAvailable)
        {
            if (!_keyReader.TryReadKey(out _))
                break;
        }
    }

    private static bool IsCtrlC(ConsoleKeyInfo key) =>
        key.KeyChar == '\x03' || (key.Key == ConsoleKey.C && (key.Modifiers & ConsoleModifiers.Control) != 0);

    private static void TryNativeFlushInputBuffer()
    {
        try
        {
            if (OperatingSystem.IsLinux())
                _ = PosixTcFlush(0, 0 /* TCIFLUSH */);
            else if (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
                _ = PosixTcFlush(0, 1 /* TCIFLUSH on BSD/macOS */);
            else if (OperatingSystem.IsWindows())
            {
                const int StdInputHandle = -10;
                var h = GetStdHandle(StdInputHandle);
                if (h != IntPtr.Zero && h != new IntPtr(-1))
                    _ = FlushConsoleInputBuffer(h);
            }
        }
        catch
        {
            // Best-effort OS input flush; bounded reader drain still runs.
        }
    }

    [DllImport("libc", EntryPoint = "tcflush", SetLastError = true)]
    private static extern int PosixTcFlush(int fd, int queueSelector);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushConsoleInputBuffer(IntPtr hConsoleInput);
}
