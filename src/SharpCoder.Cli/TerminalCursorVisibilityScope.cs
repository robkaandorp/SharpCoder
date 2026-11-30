using System;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Coordinates cursor visibility across the REPL and individual agent turns. The cursor is hidden
/// while the CLI renders output and shown whenever the user is asked for input; ownership is
/// balanced with counters so nested turns, prompt pauses, and finally blocks stay consistent.
/// </summary>
/// <remarks>
/// All writes use the injected console's raw-output widget and must be serialized by the
/// caller's output lock. Non-interactive and non-ANSI consoles receive no control sequences,
/// preserving redirected stdout byte-for-byte.
/// </remarks>
internal sealed class TerminalCursorVisibilityScope
{
    private const string HideCursor = "\x1b[?25l";
    private const string ShowCursor = "\x1b[?25h";

    private readonly IAnsiConsole _console;
    private readonly bool _enabled;
    private int _hiddenDepth;
    private int _inputDepth;
    private bool _cursorHidden;

    public TerminalCursorVisibilityScope(IAnsiConsole console, bool? enabledOverride = null)
    {
        _console = console;
        _enabled = enabledOverride ?? (console.Profile.Capabilities.Interactive &&
                                        console.Profile.Capabilities.Ansi);
    }

    /// <summary>True when this scope may emit cursor-visibility control sequences.</summary>
    public bool Enabled => _enabled;

    /// <summary>
    /// Begins one hidden-output action. Nested actions require matching releases; only the
    /// outermost action emits a hide sequence.
    /// </summary>
    public void HideForTurn()
    {
        if (!_enabled)
            return;
        _hiddenDepth++;
        ApplyDesiredVisibility();
    }

    /// <summary>
    /// Shows the cursor while an interactive input request is open. Calls may nest. A forced
    /// request clears unbalanced ownership from an abrupt exit or cancellation path.
    /// </summary>
    public void ShowForInput(bool force = false)
    {
        if (!_enabled)
            return;
        if (force)
            _inputDepth = 0;
        _inputDepth++;
        ApplyDesiredVisibility();
    }

    /// <summary>Releases one input request and reapplies the appropriate output visibility.</summary>
    public void HideAfterInput(bool force = false)
    {
        if (!_enabled)
            return;
        _inputDepth = force ? 0 : Math.Max(0, _inputDepth - 1);
        ApplyDesiredVisibility();
    }

    /// <summary>Releases one hidden-output action.</summary>
    public void ReleaseTurn()
    {
        if (!_enabled)
            return;
        if (_hiddenDepth > 0)
            _hiddenDepth--;
        ApplyDesiredVisibility();
    }

    /// <summary>
    /// Restores the cursor on process shutdown. Unlike <see cref="ReleaseTurn"/>, this clears all
    /// ownership so an abrupt exit path cannot leave the terminal cursor invisible.
    /// </summary>
    public void Restore()
    {
        if (!_enabled)
            return;
        _hiddenDepth = 0;
        _inputDepth = 0;
        Show();
    }

    private void ApplyDesiredVisibility()
    {
        if (_inputDepth == 0 && _hiddenDepth > 0)
            Hide();
        else
            Show();
    }

    private void Hide()
    {
        if (_cursorHidden)
            return;
        WriteRaw(HideCursor);
        _cursorHidden = true;
    }

    private void Show()
    {
        if (!_cursorHidden)
            return;
        WriteRaw(ShowCursor);
        _cursorHidden = false;
    }

    private void WriteRaw(string sequence) => TerminalStatusWriter.WriteRaw(_console, sequence);
}
