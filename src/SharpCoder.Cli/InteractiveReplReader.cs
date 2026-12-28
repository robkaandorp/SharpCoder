using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>Result returned by <see cref="InteractiveReplReader.ReadAsync"/>.</summary>
internal readonly record struct ReplReadResult(
    string? Line,
    string? DisplayText,
    bool EndedWithNewline,
    int RenderedRows);

/// <summary>
/// Interactive REPL prompt reader supporting bracketed and burst multiline paste (collapsed into
/// compact placeholders), <c>Ctrl+E</c> external editor round-trips with review-before-submit,
/// word navigation/deletion (<c>Ctrl+Left/Right</c>, <c>Ctrl+Backspace</c>, <c>Ctrl+Delete</c>,
/// <c>Ctrl+W/U/K</c>), multiline editing (<c>Shift+Enter</c>, <c>Alt+Enter</c>, <c>Ctrl+J</c>,
/// trailing <c>\</c> + <c>Enter</c>), and per-session Up/Down prompt history.
/// </summary>
internal sealed class InteractiveReplReader
{
    private const string TrueColorReplInputBackground = "\x1b[48;2;10;31;58m";
    private const string EightBitReplInputBackground = "\x1b[48;5;17m";
    private const string ReplInputPromptForeground = "\x1b[92m";
    private const string ReplInputTextForeground = "\x1b[97m";
    private const string ReplInputPlaceholderForeground = "\x1b[96m";
    private const string AnsiReset = "\x1b[0m";
    private const string EraseEntireLine = "\u001b[2K";

    internal readonly record struct VisualSegment(string Text, bool IsPlaceholder);

    internal sealed record VisualLine(bool IsFirst, IReadOnlyList<VisualSegment> Segments);

    internal sealed record LayoutResult(
        IReadOnlyList<VisualLine> Lines,
        int CursorRow,
        int CursorCol);

    private readonly ConsoleUi _ui;
    private readonly IReplKeySource _keySource;
    private readonly ReplHistory _history;
    private readonly Func<string, CancellationToken, Task<ExternalEditorLauncher.EditResult>> _openEditor;
    private readonly Action<bool>? _setTreatControlCAsInput;
    private readonly bool _isUnix;
    private readonly InputOwnershipGate? _inputOwnership;
    private readonly string? _workDirectory;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<(long StagingId, string DisplayName, bool IsPdf)>>>? _tryStageDroppedPaths;
    private readonly Func<CancellationToken, Task<(long StagingId, string DisplayName)?>>? _tryPasteClipboardImage;
    private readonly Action<long>? _onAttachmentPillRemoved;

    private int _renderedRows = 1;
    private int _cursorRow;

    public InteractiveReplReader(
        ConsoleUi ui,
        IReplKeySource keySource,
        ReplHistory history,
        Func<string, CancellationToken, Task<ExternalEditorLauncher.EditResult>> openEditor,
        Action<bool>? setTreatControlCAsInput = null,
        bool? isUnix = null,
        InputOwnershipGate? inputOwnership = null,
        string? workDirectory = null,
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<(long StagingId, string DisplayName, bool IsPdf)>>>? tryStageDroppedPaths = null,
        Func<CancellationToken, Task<(long StagingId, string DisplayName)?>>? tryPasteClipboardImage = null,
        Action<long>? onAttachmentPillRemoved = null)
    {
        _ui = ui;
        _keySource = keySource;
        _history = history;
        _openEditor = openEditor;
        _setTreatControlCAsInput = setTreatControlCAsInput;
        _isUnix = isUnix ?? !OperatingSystem.IsWindows();
        _inputOwnership = inputOwnership ?? ui.InputOwnership;
        _workDirectory = workDirectory;
        _tryStageDroppedPaths = tryStageDroppedPaths;
        _tryPasteClipboardImage = tryPasteClipboardImage;
        _onAttachmentPillRemoved = onAttachmentPillRemoved;
    }

    /// <summary>
    /// Reads one interactive prompt starting immediately after <see cref="ConsoleUi.WriteReplPrompt"/>
    /// has painted the idle status bar and empty prompt row.
    /// </summary>
    public async Task<ReplReadResult> ReadAsync(
        string? initialDraft = null,
        CancellationToken cancellationToken = default)
    {
        var attachmentRemoved = false;
        object? savedDraftSnapshot = null;
        var buffer = new ReplInputBuffer
        {
            OnAttachmentTokenRemoved = id =>
            {
                attachmentRemoved = true;
                _onAttachmentPillRemoved?.Invoke(id);
            },
        };

        void RefreshAfterEdit()
        {
            if (attachmentRemoved)
            {
                attachmentRemoved = false;
                _ui.ClearReplPromptForExternalEditor(_renderedRows, _cursorRow);
                _ui.WriteReplPrompt();
                _ui.BeginReplInput();
                _renderedRows = 1;
                _cursorRow = 0;
            }
            Render(buffer);
        }
        _renderedRows = 1;
        _cursorRow = 0;

        _setTreatControlCAsInput?.Invoke(true);
        _ui.BeginBracketedPaste();
        // Foreground ownership wraps the entire read, including the external-editor round-trip:
        // a background sub-agent authorization prompt must not consume keys typed for the editor
        // or the prompt before/after it.
        using var inputLease = _inputOwnership?.EnterForeground(cancellationToken);
        try
        {
            if (!string.IsNullOrEmpty(initialDraft))
            {
                buffer.SetFromEditor(initialDraft);
                Render(buffer);
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var evt = _keySource.ReadNext();

                if (evt.Kind == ReplKeyEventKind.Eof)
                {
                    if (buffer.IsEmpty)
                        return new ReplReadResult(null, null, EndedWithNewline: false, RenderedRows: _renderedRows);

                    // Non-empty buffer on unexpected stdin EOF: leave the rendered prompt intact
                    // without upward erasure so preceding output is never destroyed.
                    return new ReplReadResult(
                        buffer.Expand(),
                        buffer.BuildDisplay().Text,
                        EndedWithNewline: false,
                        RenderedRows: _renderedRows);
                }

                if (evt.Kind == ReplKeyEventKind.Paste)
                {
                    if (!string.IsNullOrEmpty(evt.PasteText))
                    {
                        if (_tryStageDroppedPaths is not null &&
                            DroppedPathParser.TryParseMediaPaths(evt.PasteText, _workDirectory, out var mediaPaths))
                        {
                            await HandleDroppedMediaPathsAsync(buffer, mediaPaths, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        _history.ResetNavigation();
                        buffer.InsertPaste(evt.PasteText);
                        Render(buffer);
                    }
                    continue;
                }

                var key = evt.Key;
                var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
                var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
                var shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);

                // Ctrl+V / Alt+V: capture OS clipboard image when available.
                if (_tryPasteClipboardImage is not null &&
                    ((ctrl && !alt && (key.Key == ConsoleKey.V || key.KeyChar == '\x16')) ||
                     (alt && !ctrl && key.Key == ConsoleKey.V)))
                {
                    await HandleClipboardImagePasteAsync(buffer, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // Ctrl+C: clear non-empty draft; exit cleanly if prompt is already empty.
                if (ctrl && !alt && (key.Key == ConsoleKey.C || key.KeyChar == '\x03'))
                {
                    if (!buffer.IsEmpty)
                    {
                        _history.ResetNavigation();
                        savedDraftSnapshot = null;
                        buffer.Clear();
                        RefreshAfterEdit();
                        continue;
                    }
                    return new ReplReadResult(null, null, EndedWithNewline: false, RenderedRows: _renderedRows);
                }

                // Ctrl+D: EOF on empty prompt; delete character under cursor otherwise.
                if (ctrl && !alt && (key.Key == ConsoleKey.D || key.KeyChar == '\x04'))
                {
                    if (buffer.IsEmpty)
                        return new ReplReadResult(null, null, EndedWithNewline: false, RenderedRows: _renderedRows);

                    if (buffer.Delete())
                    {
                        _history.ResetNavigation();
                        savedDraftSnapshot = null;
                        RefreshAfterEdit();
                    }
                    continue;
                }

                // Ctrl+E: open external editor with expanded buffer, then return for review.
                if (ctrl && !alt && (key.Key == ConsoleKey.E || key.KeyChar == '\x05'))
                {
                    await HandleExternalEditorAsync(buffer, cancellationToken).ConfigureAwait(false);
                    savedDraftSnapshot = null;
                    continue;
                }

                // Multiline newline shortcuts: Shift+Enter, Alt+Enter, Ctrl+Enter, and Ctrl+J.
                if (ConsoleReplKeySource.IsMultilineNewlineKey(key))
                {
                    _history.ResetNavigation();
                    buffer.InsertNewline();
                    Render(buffer);
                    continue;
                }

                // Plain Enter submits (or continues trailing '\' + Enter).
                if (key.Key == ConsoleKey.Enter || key.KeyChar == '\r')
                {
                    if (buffer.TryContinueBackslashNewline())
                    {
                        _history.ResetNavigation();
                        Render(buffer);
                        continue;
                    }

                    var display = SshCommandHandler.MaskSshDraftForDisplay(buffer.BuildDisplay().Text);
                    FinishSubmittedPrompt();
                    return new ReplReadResult(
                        buffer.Expand(),
                        display,
                        EndedWithNewline: true,
                        RenderedRows: _renderedRows);
                }

                // Word deletion: Ctrl+Backspace, Alt+Backspace, Ctrl+W, and Unix Ctrl+H (which
                // xterm/Windows Terminal/Tabby send for Ctrl+Backspace when kbs=0x7f).
                if ((key.Key == ConsoleKey.Backspace && (ctrl || alt)) ||
                    (ctrl && !alt && key.Key == ConsoleKey.W) ||
                    (_isUnix && ctrl && !alt && key.Key == ConsoleKey.H))
                {
                    if (buffer.DeleteWordBackward())
                    {
                        _history.ResetNavigation();
                        savedDraftSnapshot = null;
                        RefreshAfterEdit();
                    }
                    continue;
                }

                if ((key.Key == ConsoleKey.Delete && (ctrl || alt)) ||
                    (alt && !ctrl && key.Key == ConsoleKey.D))
                {
                    if (buffer.DeleteWordForward())
                    {
                        _history.ResetNavigation();
                        savedDraftSnapshot = null;
                        RefreshAfterEdit();
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.Backspace)
                {
                    if (buffer.Backspace())
                    {
                        _history.ResetNavigation();
                        savedDraftSnapshot = null;
                        RefreshAfterEdit();
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.Delete)
                {
                    if (buffer.Delete())
                    {
                        _history.ResetNavigation();
                        savedDraftSnapshot = null;
                        RefreshAfterEdit();
                    }
                    continue;
                }

                // Line deletion: Ctrl+U (to start) / Ctrl+K (to end)
                if (ctrl && !alt && key.Key == ConsoleKey.U)
                {
                    if (buffer.DeleteToLineStart())
                    {
                        _history.ResetNavigation();
                        savedDraftSnapshot = null;
                        RefreshAfterEdit();
                    }
                    continue;
                }

                if (ctrl && !alt && key.Key == ConsoleKey.K)
                {
                    if (buffer.DeleteToLineEnd())
                    {
                        _history.ResetNavigation();
                        savedDraftSnapshot = null;
                        RefreshAfterEdit();
                    }
                    continue;
                }

                // Word navigation: Ctrl+Left/Right, Alt+Left/Right, Alt+B/F
                if ((key.Key == ConsoleKey.LeftArrow && (ctrl || alt)) ||
                    (alt && !ctrl && key.Key == ConsoleKey.B))
                {
                    if (buffer.MoveWordLeft())
                        Render(buffer);
                    continue;
                }

                if ((key.Key == ConsoleKey.RightArrow && (ctrl || alt)) ||
                    (alt && !ctrl && key.Key == ConsoleKey.F))
                {
                    if (buffer.MoveWordRight())
                        Render(buffer);
                    continue;
                }

                if (key.Key == ConsoleKey.LeftArrow)
                {
                    if (buffer.MoveLeft())
                        Render(buffer);
                    continue;
                }

                if (key.Key == ConsoleKey.RightArrow)
                {
                    if (buffer.MoveRight())
                        Render(buffer);
                    continue;
                }

                if (key.Key == ConsoleKey.Home || (ctrl && !alt && key.Key == ConsoleKey.A))
                {
                    if (buffer.MoveHome())
                        Render(buffer);
                    continue;
                }

                if (key.Key == ConsoleKey.End)
                {
                    if (buffer.MoveEnd())
                        Render(buffer);
                    continue;
                }

                if (key.Key == ConsoleKey.UpArrow)
                {
                    if (buffer.MoveUp())
                    {
                        Render(buffer);
                    }
                    else
                    {
                        var candidateSnapshot = savedDraftSnapshot ?? buffer.SnapshotDraft();
                        if (_history.TryMovePrevious(buffer.Expand(), out var prev))
                        {
                            savedDraftSnapshot = candidateSnapshot;
                            LoadHistoryIntoBuffer(buffer, prev);
                            Render(buffer);
                        }
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.DownArrow)
                {
                    if (buffer.MoveDown())
                    {
                        Render(buffer);
                    }
                    else if (_history.TryMoveNext(out var next))
                    {
                        if (savedDraftSnapshot is not null &&
                            string.Equals(next, CaptureExpandedText(savedDraftSnapshot), StringComparison.Ordinal))
                        {
                            buffer.RestoreDraft(savedDraftSnapshot);
                            savedDraftSnapshot = null;
                        }
                        else
                        {
                            savedDraftSnapshot = null;
                            LoadHistoryIntoBuffer(buffer, next);
                        }
                        Render(buffer);
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.Tab && !ctrl && !alt)
                {
                    _history.ResetNavigation();
                    buffer.InsertText("    ");
                    Render(buffer);
                    continue;
                }

                // Escape clears nothing (ignored cleanly so accidental Esc doesn't lose a draft).
                if (key.Key == ConsoleKey.Escape)
                    continue;

                // Printable character input (note: AltGr on international keyboards sets Ctrl+Alt
                // alongside a valid printable KeyChar, so allow printable characters when KeyChar
                // is non-control and either no Ctrl/Alt or both Ctrl+Alt).
                if (key.KeyChar != '\0' && !char.IsControl(key.KeyChar) &&
                    (!ctrl || alt) && (!alt || ctrl))
                {
                    _history.ResetNavigation();
                    buffer.InsertChar(key.KeyChar);
                    Render(buffer);
                }
            }
        }
        finally
        {
            _ui.EndBracketedPaste();
            _setTreatControlCAsInput?.Invoke(false);
        }
    }

    private async Task HandleExternalEditorAsync(ReplInputBuffer buffer, CancellationToken cancellationToken)
    {
        var expanded = buffer.Expand();
        if (SshCommandHandler.IsSshSlashCommand(expanded.TrimStart()) &&
            SshCommandHandler.ContainsSshUriUserinfoPassword(expanded))
        {
            _ui.Warning("Refusing to write an inline ssh:// password to a temporary external-editor file.");
            return;
        }
        _ui.EndBracketedPaste();
        _ui.ClearReplPromptForExternalEditor(_renderedRows, _cursorRow);
        _setTreatControlCAsInput?.Invoke(false);
        _ui.BeginReplInput();

        ExternalEditorLauncher.EditResult result;
        try
        {
            result = await _openEditor(expanded, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _setTreatControlCAsInput?.Invoke(true);
        }

        var priorPills = buffer.GetAttachmentPills();
        if (result.Succeeded)
        {
            _history.ResetNavigation();
            // Unstage any attachment pill whose filename was deleted in the external editor.
            foreach (var pill in priorPills)
            {
                if (!result.Content.Contains(pill.DisplayName, StringComparison.Ordinal))
                    _onAttachmentPillRemoved?.Invoke(pill.StagingId);
            }
            buffer.SetFromEditor(result.Content);
        }
        else if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            _ui.Warning(result.ErrorMessage);
        }

        _ui.WriteReplPrompt();
        _ui.BeginReplInput();
        _ui.BeginBracketedPaste();
        _renderedRows = 1;
        _cursorRow = 0;
        if (!buffer.IsEmpty)
            Render(buffer);
    }

    private static string CaptureExpandedText(object snapshot)
    {
        var temp = new ReplInputBuffer();
        temp.RestoreDraft(snapshot);
        return temp.Expand();
    }

    private async Task HandleDroppedMediaPathsAsync(
        ReplInputBuffer buffer,
        IReadOnlyList<string> mediaPaths,
        CancellationToken cancellationToken)
    {
        // Keep bracketed paste enabled while staging so any paste arriving mid-wait stays intact.
        _ui.ClearReplPromptForExternalEditor(_renderedRows, _cursorRow);
        IReadOnlyList<(long StagingId, string DisplayName, bool IsPdf)> staged = [];
        try
        {
            staged = await _tryStageDroppedPaths!(mediaPaths, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ui.WriteReplPrompt();
            _ui.BeginReplInput();
            _renderedRows = 1;
            _cursorRow = 0;
        }

        if (staged.Count > 0)
        {
            _history.ResetNavigation();
            for (var i = 0; i < staged.Count; i++)
            {
                if (i > 0)
                    buffer.InsertChar(' ');
                var item = staged[i];
                buffer.InsertAttachmentPill(item.StagingId, item.DisplayName, item.IsPdf);
            }
            buffer.InsertChar(' ');
        }

        if (!buffer.IsEmpty)
            Render(buffer);
    }

    private async Task HandleClipboardImagePasteAsync(
        ReplInputBuffer buffer,
        CancellationToken cancellationToken)
    {
        // Keep bracketed paste enabled while capturing the clipboard image.
        _ui.ClearReplPromptForExternalEditor(_renderedRows, _cursorRow);
        (long StagingId, string DisplayName)? staged = null;
        try
        {
            staged = await _tryPasteClipboardImage!(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ui.WriteReplPrompt();
            _ui.BeginReplInput();
            _renderedRows = 1;
            _cursorRow = 0;
        }

        if (staged is { } item)
        {
            _history.ResetNavigation();
            buffer.InsertAttachmentPill(item.StagingId, item.DisplayName, isPdf: false);
            buffer.InsertChar(' ');
        }

        if (!buffer.IsEmpty)
            Render(buffer);
    }

    private static void LoadHistoryIntoBuffer(ReplInputBuffer buffer, string entry)
    {
        if (ReplInputBuffer.ShouldCollapse(ReplInputBuffer.NormalizeLineEndings(entry)))
            buffer.SetFromEditor(entry);
        else
            buffer.SetPlainText(entry);
    }

    private void FinishSubmittedPrompt()
    {
        var down = (_renderedRows - 1) - _cursorRow;
        var sb = new StringBuilder();
        if (down > 0)
            sb.Append($"\u001b[{down}B");
        sb.Append(AnsiReset);
        sb.Append("\n\r");
        TerminalStatusWriter.WriteRaw(_ui.RenderConsole, sb.ToString());
    }

    private void Render(ReplInputBuffer buffer)
    {
        var console = _ui.RenderConsole;
        var width = Math.Max(4, console.Profile.Width);
        var rawDisplay = buffer.BuildDisplay();
        var maskedText = SshCommandHandler.MaskSshDraftForDisplay(rawDisplay.Text);
        var display = ReferenceEquals(maskedText, rawDisplay.Text)
            ? rawDisplay
            : rawDisplay with { Text = maskedText };
        var promptPrefix = string.IsNullOrEmpty(_ui.LastReplPromptPrefix) ? "❯ " : _ui.LastReplPromptPrefix;
        var prefixWidth = ToolDisplayFormatters.CellWidth(promptPrefix);
        if (prefixWidth >= Math.Max(3, width - 1) - 1)
        {
            promptPrefix = "❯ ";
            prefixWidth = 2;
        }
        var continuationPrefix = new string(' ', prefixWidth);
        var layout = LayoutVisualLines(display, width, promptPrefix);
        var background = console.Profile.Capabilities.ColorSystem == ColorSystem.TrueColor
            ? TrueColorReplInputBackground
            : EightBitReplInputBackground;
        var backgroundWidth = Math.Max(1, width - 1);
        var blankRow = background + new string(' ', backgroundWidth) + "\r";

        var sb = new StringBuilder();
        if (_cursorRow > 0)
            sb.Append($"\u001b[{_cursorRow}A");
        sb.Append('\r');

        var newRows = layout.Lines.Count;
        for (var r = 0; r < newRows; r++)
        {
            if (r > 0)
                sb.Append(AnsiReset + "\n\r");

            sb.Append(blankRow);
            var line = layout.Lines[r];
            if (line.IsFirst)
                sb.Append(background + ReplInputPromptForeground + promptPrefix);
            else
                sb.Append(background + continuationPrefix);

            bool? currentPlaceholder = null;
            for (var s = 0; s < line.Segments.Count; s++)
            {
                var seg = line.Segments[s];
                if (currentPlaceholder != seg.IsPlaceholder)
                {
                    sb.Append(background);
                    sb.Append(seg.IsPlaceholder ? ReplInputPlaceholderForeground : ReplInputTextForeground);
                    currentPlaceholder = seg.IsPlaceholder;
                }
                sb.Append(seg.Text);
            }
        }

        if (newRows < _renderedRows)
        {
            var extra = _renderedRows - newRows;
            for (var i = 0; i < extra; i++)
                sb.Append(AnsiReset + "\n\r" + EraseEntireLine);
            sb.Append($"\u001b[{extra}A");
        }

        var moveUp = (newRows - 1) - layout.CursorRow;
        if (moveUp > 0)
            sb.Append($"\u001b[{moveUp}A");
        sb.Append('\r');
        if (layout.CursorCol > 0)
            sb.Append($"\u001b[{layout.CursorCol}C");

        TerminalStatusWriter.WriteRaw(console, sb.ToString());
        _renderedRows = newRows;
        _cursorRow = layout.CursorRow;
    }

    /// <summary>
    /// Lays out <paramref name="display"/> into explicit visual rows wrapped to
    /// <c>Math.Max(3, consoleWidth - 1)</c> cells (avoiding VT100 right-edge pending-wrap
    /// ambiguity), preserving placeholder highlight spans and exact cursor coordinates.
    /// </summary>
    internal static LayoutResult LayoutVisualLines(ReplInputBuffer.DisplayState display, int consoleWidth) =>
        LayoutVisualLines(display, consoleWidth, "❯ ");

    internal static LayoutResult LayoutVisualLines(
        ReplInputBuffer.DisplayState display,
        int consoleWidth,
        string promptPrefix)
    {
        var maxCells = Math.Max(3, consoleWidth - 1);
        var prefixWidth = ToolDisplayFormatters.CellWidth(promptPrefix);
        if (prefixWidth <= 0 || prefixWidth >= maxCells - 1)
            prefixWidth = 2;
        var lines = new List<VisualLine>();
        var currentSegments = new List<VisualSegment>();
        var currentText = new StringBuilder();
        var currentPlaceholder = false;
        var hasCurrent = false;
        var isFirstRow = true;
        var col = prefixWidth;
        var cursorRow = 0;
        var cursorCol = prefixWidth;
        var cursorPlaced = false;

        void FlushSegment()
        {
            if (!hasCurrent || currentText.Length == 0)
                return;
            currentSegments.Add(new VisualSegment(currentText.ToString(), currentPlaceholder));
            currentText.Clear();
            hasCurrent = false;
        }

        void StartNextRow()
        {
            FlushSegment();
            lines.Add(new VisualLine(isFirstRow, currentSegments));
            currentSegments = [];
            isFirstRow = false;
            col = prefixWidth;
        }

        void AppendPiece(string piece, bool isPlaceholder)
        {
            if (hasCurrent && currentPlaceholder != isPlaceholder)
                FlushSegment();
            currentPlaceholder = isPlaceholder;
            hasCurrent = true;
            currentText.Append(piece);
        }

        var spanIdx = 0;
        bool IsInPlaceholder(int offset)
        {
            while (spanIdx < display.PlaceholderSpans.Count &&
                   display.PlaceholderSpans[spanIdx].Start + display.PlaceholderSpans[spanIdx].Length <= offset)
            {
                spanIdx++;
            }
            if (spanIdx >= display.PlaceholderSpans.Count)
                return false;
            var span = display.PlaceholderSpans[spanIdx];
            return offset >= span.Start && offset < span.Start + span.Length;
        }

        var enumerator = StringInfo.GetTextElementEnumerator(display.Text);
        while (enumerator.MoveNext())
        {
            var elementStart = enumerator.ElementIndex;
            var element = enumerator.GetTextElement();

            if (!cursorPlaced && elementStart >= display.CursorOffset)
            {
                cursorRow = lines.Count;
                cursorCol = col;
                cursorPlaced = true;
            }

            if (element == "\n")
            {
                StartNextRow();
                continue;
            }

            var isPlaceholder = IsInPlaceholder(elementStart);
            if (element == "\t")
            {
                var spaces = Math.Max(1, 4 - ((col - prefixWidth) % 4));
                if (col + spaces > maxCells && col > prefixWidth)
                {
                    StartNextRow();
                    spaces = Math.Min(4, maxCells - prefixWidth);
                }
                AppendPiece(new string(' ', spaces), isPlaceholder);
                col += spaces;
                continue;
            }

            var cellWidth = ToolDisplayFormatters.CellWidth(element);
            if (cellWidth <= 0)
            {
                AppendPiece(element, isPlaceholder);
                continue;
            }

            if (col + cellWidth > maxCells && col > prefixWidth)
            {
                StartNextRow();
                // If the cursor was placed on the previous row right at the wrap boundary for this
                // element, re-anchor it to the wrapped element's start on the new row.
                if (cursorPlaced && elementStart == display.CursorOffset && cursorRow == lines.Count - 1)
                {
                    cursorRow = lines.Count;
                    cursorCol = col;
                }
            }

            AppendPiece(element, isPlaceholder);
            col += cellWidth;
        }

        if (!cursorPlaced)
        {
            cursorRow = lines.Count;
            cursorCol = Math.Min(col, maxCells);
        }

        FlushSegment();
        lines.Add(new VisualLine(isFirstRow, currentSegments));

        return new LayoutResult(lines, cursorRow, cursorCol);
    }
}
