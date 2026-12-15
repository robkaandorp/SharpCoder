using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests.Ssh;

public sealed class SshPromptBrokerTests
{
    [Fact]
    public async Task PromptSecretAsync_SupportsBackspaceCtrlUMasksEchoAndClearsBuffers()
    {
        var console = new TestConsole();
        var reader = new FakeRawKeyReader(
            Key('a'), Key('b'), Key('c'),
            Special(ConsoleKey.Backspace),
            Key('d'),
            Ctrl('u'),
            Key('s'), Key('e'), Key('c'),
            Special(ConsoleKey.Enter));

        var prompter = new TerminalSshAuthPrompter(
            console,
            () => true,
            keyReader: reader,
            useNativeConsoleControl: false);

        var secret = await prompter.PromptSecretAsync("Password: ", TestContext.Current.CancellationToken);
        Assert.NotNull(secret);
        Assert.Equal("sec", new string(secret));
        Assert.DoesNotContain("sec", console.Output, StringComparison.Ordinal);
        Assert.Contains("***", console.Output, StringComparison.Ordinal);
        Array.Clear(secret);
    }

    [Fact]
    public async Task PromptSecretAsync_CancelledMidInput_InvokesRequestCancelDrainsPendingKeysAndLeavesNoOrphanReader()
    {
        var console = new TestConsole();
        var cancelRequested = false;
        // User types "pw", then hits Ctrl+C, while trailing burst keys ('x', 'y') sit in buffer!
        var reader = new FakeRawKeyReader(
            Key('p'), Key('w'),
            Ctrl('c'),
            Key('x'), Key('y'));
        // Add a delayed next REPL key AFTER drain window? Here synchronous queue drains x, y within 30ms.
        var prompter = new TerminalSshAuthPrompter(
            console,
            () => true,
            keyReader: reader,
            requestOperationCancel: () => cancelRequested = true,
            useNativeConsoleControl: false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            prompter.PromptSecretAsync("Passphrase: ", TestContext.Current.CancellationToken));

        Assert.True(cancelRequested);
        Assert.False(reader.KeyAvailable); // x, y were drained so secrets never leak to next REPL prompt!
    }

    [Fact]
    public async Task PromptSecretAsync_TimeoutLeavesZeroOrphanReadersForSubsequentKey()
    {
        var console = new TestConsole();
        var reader = new FakeRawKeyReader(); // initially empty
        var prompter = new TerminalSshAuthPrompter(
            console,
            () => true,
            keyReader: reader,
            useNativeConsoleControl: false,
            promptTimeout: TimeSpan.FromMilliseconds(50));

        var res = await prompter.PromptSecretAsync("Passphrase: ", TestContext.Current.CancellationToken);
        Assert.Null(res);

        // Enqueue next REPL key after timeout; no background reader thread should steal it!
        reader.Enqueue(Key('Z'));
        Assert.True(reader.KeyAvailable);
        Assert.True(reader.TryReadKey(out var k));
        Assert.Equal('Z', k.KeyChar);
    }

    [Fact]
    public async Task ConfirmUnknownHostKeyAsync_FailClosedWhenNonInteractiveOrStrictYes()
    {
        var console = new TestConsole();
        var info = new SshHostKeyInfo("h", "h", 22, "ssh-ed25519", "ssh-ed25519", [1, 2, 3], 256, "SHA256:abc");

        var nonInteractive = new TerminalSshAuthPrompter(
            console, () => false, keyReader: new FakeRawKeyReader(Key('y')), useNativeConsoleControl: false);
        Assert.Equal(
            SshHostKeyDecision.Deny,
            await nonInteractive.ConfirmUnknownHostKeyAsync(info, true, SshStrictHostKeyChecking.Ask, TestContext.Current.CancellationToken));

        var strictYes = new TerminalSshAuthPrompter(
            console, () => true, keyReader: new FakeRawKeyReader(Key('y')), useNativeConsoleControl: false);
        Assert.Equal(
            SshHostKeyDecision.Deny,
            await strictYes.ConfirmUnknownHostKeyAsync(info, true, SshStrictHostKeyChecking.Yes, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ConfirmUnknownHostKeyAsync_RespectsCanSaveFalseAndAllowsOnce()
    {
        var console = new TestConsole();
        var info = new SshHostKeyInfo("h", "h", 22, "ssh-ed25519", "ssh-ed25519", [1, 2, 3], 256, "SHA256:abc");
        // Press 'y' (must be ignored when canSavePin=false!) then 'o'
        var reader = new FakeRawKeyReader(Key('y'), Key('o'));
        var prompter = new TerminalSshAuthPrompter(
            console, () => true, keyReader: reader, useNativeConsoleControl: false);

        var decision = await prompter.ConfirmUnknownHostKeyAsync(
            info, canSavePin: false, SshStrictHostKeyChecking.Ask, TestContext.Current.CancellationToken);
        Assert.Equal(SshHostKeyDecision.TrustOnce, decision);
    }

    [Fact]
    public async Task PromptKeyboardInteractiveAsync_MasksAllFieldsAndRejectsExcessFields()
    {
        var console = new TestConsole();
        var reader = new FakeRawKeyReader(Key('4'), Key('2'), Special(ConsoleKey.Enter));
        var prompter = new TerminalSshAuthPrompter(
            console, () => true, keyReader: reader, useNativeConsoleControl: false);

        var answers = await prompter.PromptKeyboardInteractiveAsync(
            new SshKeyboardInteractivePrompt("auth", "instr\x1b[31m", ["Username: "]),
            TestContext.Current.CancellationToken);

        Assert.NotNull(answers);
        Assert.Single(answers);
        Assert.Equal("42", new string(answers[0]));
        Assert.DoesNotContain("42", console.Output, StringComparison.Ordinal); // masked even if field says "Username:"!

        var tooMany = Enumerable.Range(0, TerminalSshAuthPrompter.MaxKeyboardInteractiveFields + 1)
            .Select(i => $"Field {i}:")
            .ToArray();
        var rejected = await prompter.PromptKeyboardInteractiveAsync(
            new SshKeyboardInteractivePrompt("n", "i", tooMany),
            TestContext.Current.CancellationToken);
        Assert.Null(rejected);
    }

    [Fact]
    public async Task ForegroundBroker_PumpsWorkerChannelPromptWithoutAcquiringInputOwnershipOnWorker()
    {
        var console = new TestConsole();
        var ownership = new InputOwnershipGate();
        var reader = new FakeRawKeyReader(Key('9'), Key('8'), Special(ConsoleKey.Enter));
        var prompter = new TerminalSshAuthPrompter(
            console, () => true, () => ownership, keyReader: reader, useNativeConsoleControl: false);

        var broker = new SshForegroundPromptBroker();
        var result = await broker.RunWithBrokerAsync(prompter, async ch =>
        {
            // Worker is NOT owning InputOwnershipGate; submitting via channel prompts on foreground!
            var ans = await ch.RequestKeyboardInteractiveAsync(
                new SshKeyboardInteractivePrompt("MFA", "Code", ["OTP: "]),
                TestContext.Current.CancellationToken);
            return ans is { Length: 1 } ? new string(ans[0]) : null;
        }, TestContext.Current.CancellationToken);

        Assert.Equal("98", result);
        Assert.False(ownership.IsOwned);

        // Broker must be reusable across multiple runs (per-run channel)!
        reader.Enqueue(Key('7'));
        reader.Enqueue(Special(ConsoleKey.Enter));
        var result2 = await broker.RunWithBrokerAsync(prompter, async ch =>
        {
            var ans = await ch.RequestKeyboardInteractiveAsync(
                new SshKeyboardInteractivePrompt("MFA", "Code2", ["OTP: "]),
                TestContext.Current.CancellationToken);
            return ans is { Length: 1 } ? new string(ans[0]) : null;
        }, TestContext.Current.CancellationToken);
        Assert.Equal("7", result2);
    }

    [Fact]
    public async Task ForegroundBroker_CancelledWhileWorkerPromptActive_UnblocksWorkerCleanly()
    {
        var console = new TestConsole();
        var reader = new FakeRawKeyReader(); // never yields a key
        var prompter = new TerminalSshAuthPrompter(
            console, () => true, keyReader: reader, useNativeConsoleControl: false, promptTimeout: TimeSpan.FromSeconds(30));

        using var cts = new CancellationTokenSource(120);
        var broker = new SshForegroundPromptBroker();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            broker.RunWithBrokerAsync<object?>(prompter, async ch =>
            {
                await ch.RequestKeyboardInteractiveAsync(
                    new SshKeyboardInteractivePrompt("MFA", "Code", ["OTP: "]),
                    cts.Token);
                return null;
            }, cts.Token));
    }

    [Fact]
    public async Task PromptSecretAsync_OverlengthSecret_RejectsExplicitlyInsteadOfSilentlyTruncating()
    {
        var console = new TestConsole();
        var keys = Enumerable.Repeat(Key('a'), TerminalSshAuthPrompter.MaxSecretChars + 5)
            .Append(Special(ConsoleKey.Enter))
            .ToArray();
        var prompter = new TerminalSshAuthPrompter(
            console, () => true, keyReader: new FakeRawKeyReader(keys), useNativeConsoleControl: false);

        var secret = await prompter.PromptSecretAsync("Password: ", TestContext.Current.CancellationToken);
        Assert.Null(secret);
        Assert.Contains("exceeded maximum length", console.Output, StringComparison.OrdinalIgnoreCase);
    }

    private static ConsoleKeyInfo Key(char ch)
    {
        var ck = char.IsDigit(ch)
            ? ConsoleKey.D0 + (ch - '0')
            : Enum.TryParse<ConsoleKey>(char.ToUpperInvariant(ch).ToString(), out var parsed)
                ? parsed
                : ConsoleKey.NoName;
        return new(ch, ck, false, false, false);
    }

    private static ConsoleKeyInfo Special(ConsoleKey ck) =>
        new(ck == ConsoleKey.Enter ? '\r' : '\0', ck, false, false, false);

    private static ConsoleKeyInfo Ctrl(char ch) =>
        new((char)(char.ToLowerInvariant(ch) - 'a' + 1),
            Enum.Parse<ConsoleKey>(char.ToUpperInvariant(ch).ToString()),
            false, false, control: true);

    private sealed class FakeRawKeyReader(params ConsoleKeyInfo[] initial) : IRawConsoleKeyReader
    {
        private readonly Queue<ConsoleKeyInfo> _queue = new(initial);
        private readonly object _gate = new();

        public void Enqueue(ConsoleKeyInfo key)
        {
            lock (_gate)
                _queue.Enqueue(key);
        }

        public bool KeyAvailable
        {
            get
            {
                lock (_gate)
                    return _queue.Count > 0;
            }
        }

        public bool TryReadKey(out ConsoleKeyInfo key)
        {
            lock (_gate)
            {
                if (_queue.Count > 0)
                {
                    key = _queue.Dequeue();
                    return true;
                }
                key = default;
                return false;
            }
        }

        public bool WaitForKey(TimeSpan timeout)
        {
            var deadline = Environment.TickCount64 + (long)Math.Ceiling(timeout.TotalMilliseconds);
            while (Environment.TickCount64 < deadline)
            {
                if (KeyAvailable)
                    return true;
                Thread.Sleep(2);
            }
            return KeyAvailable;
        }
    }
}
