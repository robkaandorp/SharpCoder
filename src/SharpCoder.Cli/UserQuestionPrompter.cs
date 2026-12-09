using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>Port for presenting one structured question to a human user and reading their answer.</summary>
internal interface IUserQuestionPrompter
{
    /// <summary>True when an interactive human user can answer prompts in this process.</summary>
    bool IsAvailable { get; }

    /// <summary>Presents <paramref name="request"/> and returns the user's structured answer.</summary>
    Task<UserQuestionResult> AskAsync(UserQuestionRequest request, CancellationToken ct);
}

/// <summary>
/// Terminal implementation of <see cref="IUserQuestionPrompter"/>. Renders an amber double-bordered
/// Spectre Markdown <see cref="Panel"/> and runs a bounded interactive region underneath via
/// <see cref="ConsoleUi.BeginPickerRegion"/> / <see cref="ConsoleUi.RepaintPickerRegion"/> /
/// <see cref="ConsoleUi.ClearPickerRegion"/> over the shared <see cref="IReplKeySource"/>.
/// Falls back to clean line-based I/O on plain/no-ANSI/narrow interactive TTYs without ever using
/// <c>AnsiConsole.Ask</c>/<c>Confirm</c>/<c>Prompt</c>.
/// </summary>
internal sealed class TerminalQuestionPrompter : IUserQuestionPrompter
{
    public const int MinWidth = 40;
    public const int MinHeight = 10;
    private const int MaxSelectWindowRows = 10;

    private readonly ConsoleUi _ui;
    private readonly IReplKeySource _keys;
    private readonly Func<string, CancellationToken, Task<ExternalEditorLauncher.EditResult>>? _openEditor;
    private readonly Action<bool>? _setTreatControlCAsInput;
    private readonly Func<bool> _isTerminal;
    private readonly Func<string?> _readFallbackLine;
    private readonly Func<CancellationToken, ValueTask<char?>> _readFallbackKey;
    private readonly bool _isUnix;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly InputOwnershipGate? _inputOwnership;

    public TerminalQuestionPrompter(
        ConsoleUi ui,
        IReplKeySource keys,
        Func<string, CancellationToken, Task<ExternalEditorLauncher.EditResult>>? openEditor = null,
        Action<bool>? setTreatControlCAsInput = null,
        Func<bool>? isTerminal = null,
        Func<string?>? readFallbackLine = null,
        Func<CancellationToken, ValueTask<char?>>? readFallbackKey = null,
        bool? isUnix = null,
        InputOwnershipGate? inputOwnership = null)
    {
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _keys = keys ?? throw new ArgumentNullException(nameof(keys));
        _openEditor = openEditor;
        _setTreatControlCAsInput = setTreatControlCAsInput;
        _isTerminal = isTerminal ?? (() => !Console.IsInputRedirected && !Console.IsOutputRedirected);
        _readFallbackLine = readFallbackLine ?? Console.In.ReadLine;
        _readFallbackKey = readFallbackKey ?? (ct => ReadSingleKeyAsync(ui.RenderConsole, ct));
        _isUnix = isUnix ?? !OperatingSystem.IsWindows();
        _inputOwnership = inputOwnership ?? ui.InputOwnership;
    }

    public bool IsAvailable => _isTerminal() && _ui.CanPromptInteractive;

    internal bool CanUseRichRegion =>
        _ui.CanUseInteractiveReplEditor &&
        _isTerminal() &&
        Width >= MinWidth &&
        Height >= MinHeight;

    private int Width => _ui.RenderConsole.Profile.Width;
    private int Height => _ui.RenderConsole.Profile.Height;
    private ColorSystem Colors => _ui.RenderConsole.Profile.Capabilities.ColorSystem;

    public async Task<UserQuestionResult> AskAsync(UserQuestionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        IDisposable? inputLease = null;
        try
        {
            inputLease = _inputOwnership?.EnterForeground(ct);
            ct.ThrowIfCancellationRequested();
            var useRich = CanUseRichRegion;
            _ui.BeginInteractivePrompt(showCursor: !useRich);
            try
            {
                SpectreWidgets.WriteBlankLine(_ui.RenderConsole);
                SpectreWidgets.WriteWidget(_ui.RenderConsole, QuestionPromptView.BuildQuestionPanel(request));

                if (useRich)
                {
                    return request.Kind switch
                    {
                        UserQuestionKind.Confirm => RunConfirmRich(request, ct),
                        UserQuestionKind.SingleSelect => RunSingleSelectRich(request, ct),
                        UserQuestionKind.MultiSelect => RunMultiSelectRich(request, ct),
                        UserQuestionKind.Text => await RunTextRichAsync(request, ct).ConfigureAwait(false),
                        _ => UserQuestionResult.Cancelled(request.Kind),
                    };
                }

                return request.Kind switch
                {
                    UserQuestionKind.Confirm => await RunConfirmPlainAsync(request, ct).ConfigureAwait(false),
                    UserQuestionKind.SingleSelect => RunSingleSelectPlain(request, ct),
                    UserQuestionKind.MultiSelect => RunMultiSelectPlain(request, ct),
                    UserQuestionKind.Text => RunTextPlain(request, ct),
                    _ => UserQuestionResult.Cancelled(request.Kind),
                };
            }
            finally
            {
                _ui.EndInteractivePromptAction();
            }
        }
        finally
        {
            inputLease?.Dispose();
            _gate.Release();
        }
    }

    // ── rich ANSI interactive regions ───────────────────────────────────────

    private UserQuestionResult RunConfirmRich(UserQuestionRequest request, CancellationToken ct)
    {
        var model = new ConfirmPromptModel(request);
        return RunRegion(
            QuestionPromptView.ConfirmRegionRows,
            () => QuestionPromptView.RenderConfirm(model, Width, Colors),
            evt =>
            {
                if (evt.Kind == ReplKeyEventKind.Paste)
                    return null;
                var key = evt.Key;
                if (IsCtrlC(key))
                    throw new OperationCanceledException(ct);

                var ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
                var shift = (key.Modifiers & ConsoleModifiers.Shift) != 0;
                var alt = (key.Modifiers & ConsoleModifiers.Alt) != 0;

                switch (key.Key)
                {
                    case ConsoleKey.LeftArrow or ConsoleKey.UpArrow:
                        model.Move(-1);
                        return null;
                    case ConsoleKey.RightArrow or ConsoleKey.DownArrow:
                        model.Move(1);
                        return null;
                    case ConsoleKey.Tab when !ctrl && !alt:
                        model.Cycle(shift ? -1 : 1);
                        return null;
                    case ConsoleKey.Enter or ConsoleKey.Spacebar:
                        return model.BuildResult(model.FocusedButton);
                    case ConsoleKey.Escape when model.AllowCancel:
                        return UserQuestionResult.Cancelled(UserQuestionKind.Confirm);
                }

                if (!ctrl && !alt)
                {
                    switch (char.ToLowerInvariant(key.KeyChar))
                    {
                        case 'y':
                            return UserQuestionResult.Confirm(true);
                        case 'n':
                            return UserQuestionResult.Confirm(false);
                        case 'c' when model.AllowCancel:
                            return UserQuestionResult.Cancelled(UserQuestionKind.Confirm);
                    }
                }
                return null;
            },
            UserQuestionKind.Confirm,
            enableBracketedPaste: false);
    }

    private UserQuestionResult RunSingleSelectRich(UserQuestionRequest request, CancellationToken ct)
    {
        var model = new SingleSelectPromptModel(request);
        var width = Width;
        var (window, detailRows) = ComputeSelectLayout(
            model.RowCount,
            Height,
            QuestionPromptView.SingleSelectFixedChromeRows,
            minDetailRows: 1,
            w => QuestionPromptView.ComputeSingleSelectDetailRows(model, width, w));
        var regionRows = QuestionPromptView.SingleSelectRegionRows(window, detailRows);
        var pasteEnabled = false;

        _setTreatControlCAsInput?.Invoke(true);
        var began = false;
        try
        {
            _ui.BeginPickerRegion(QuestionPromptView.RenderSingleSelect(model, Width, window, Colors, detailRows));
            began = true;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var evt = _keys.ReadNext();
                if (evt.Kind == ReplKeyEventKind.Eof)
                    return UserQuestionResult.Cancelled(UserQuestionKind.SingleSelect);

                if (evt.Kind == ReplKeyEventKind.Key && IsCtrlC(evt.Key))
                    throw new OperationCanceledException(ct);

                if (model.IsOtherMode)
                {
                    var otherResult = HandleSingleSelectOtherEvent(model, evt);
                    if (otherResult is not null)
                        return otherResult;
                    if (!model.IsOtherMode && pasteEnabled)
                    {
                        _ui.EndBracketedPaste();
                        pasteEnabled = false;
                    }
                }
                else
                {
                    var listResult = HandleSingleSelectListEvent(model, evt, window);
                    if (listResult is not null)
                        return listResult;
                    if (model.IsOtherMode && !pasteEnabled)
                    {
                        _ui.BeginBracketedPaste();
                        pasteEnabled = true;
                    }
                }

                _ui.RepaintPickerRegion(QuestionPromptView.RenderSingleSelect(model, Width, window, Colors, detailRows));
            }
        }
        finally
        {
            CleanupRegion(began, regionRows, pasteEnabled);
        }
    }

    private UserQuestionResult? HandleSingleSelectListEvent(
        SingleSelectPromptModel model,
        ReplKeyEvent evt,
        int window)
    {
        if (evt.Kind == ReplKeyEventKind.Paste)
            return null;

        var key = evt.Key;
        var ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
        var alt = (key.Modifiers & ConsoleModifiers.Alt) != 0;

        switch (key.Key)
        {
            case ConsoleKey.UpArrow:
                model.Move(-1);
                return null;
            case ConsoleKey.DownArrow:
                model.Move(1);
                return null;
            case ConsoleKey.PageUp:
                model.Move(-Math.Max(1, window - 1));
                return null;
            case ConsoleKey.PageDown:
                model.Move(Math.Max(1, window - 1));
                return null;
            case ConsoleKey.Home:
                model.MoveToStart();
                return null;
            case ConsoleKey.End:
                model.MoveToEnd();
                return null;
            case ConsoleKey.Enter or ConsoleKey.Spacebar:
                if (model.IsOnOtherRow)
                {
                    model.EnterOtherMode();
                    return null;
                }
                return model.SelectCurrentOption();
            case ConsoleKey.Escape when model.AllowCancel:
                return UserQuestionResult.Cancelled(UserQuestionKind.SingleSelect);
        }

        if (!ctrl && !alt && model.RowCount <= 9 && key.KeyChar is >= '1' and <= '9')
        {
            var number = key.KeyChar - '0';
            if (model.TryJumpToNumber(number))
            {
                if (model.IsOnOtherRow)
                {
                    model.EnterOtherMode();
                    return null;
                }
                return model.SelectCurrentOption();
            }
        }
        return null;
    }

    private UserQuestionResult? HandleSingleSelectOtherEvent(
        SingleSelectPromptModel model,
        ReplKeyEvent evt)
    {
        if (evt.Kind == ReplKeyEventKind.Key)
        {
            var key = evt.Key;
            if (key.Key == ConsoleKey.Escape)
            {
                model.ExitOtherMode();
                return null;
            }
            if (key.Key == ConsoleKey.Enter || key.KeyChar == '\r')
            {
                return model.TryCommitOther(out var result) ? result : null;
            }
        }

        if (ApplyBufferEdit(model.OtherBuffer, evt, allowNewline: false, _isUnix))
            model.ClearNotice();
        return null;
    }

    private UserQuestionResult RunMultiSelectRich(UserQuestionRequest request, CancellationToken ct)
    {
        var model = new MultiSelectPromptModel(request);
        var width = Width;
        var (window, detailRows) = ComputeSelectLayout(
            model.RowCount,
            Height,
            QuestionPromptView.MultiSelectFixedChromeRows,
            minDetailRows: 0,
            _ => QuestionPromptView.ComputeMultiSelectDetailRows(model, width));
        var regionRows = QuestionPromptView.MultiSelectRegionRows(window, detailRows);
        var pasteEnabled = false;

        _setTreatControlCAsInput?.Invoke(true);
        var began = false;
        try
        {
            _ui.BeginPickerRegion(QuestionPromptView.RenderMultiSelect(model, Width, window, Colors, detailRows));
            began = true;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var evt = _keys.ReadNext();
                if (evt.Kind == ReplKeyEventKind.Eof)
                    return UserQuestionResult.Cancelled(UserQuestionKind.MultiSelect);

                if (evt.Kind == ReplKeyEventKind.Key && IsCtrlC(evt.Key))
                    throw new OperationCanceledException(ct);

                if (model.IsOtherMode)
                {
                    HandleMultiSelectOtherEvent(model, evt);
                    if (!model.IsOtherMode && pasteEnabled)
                    {
                        _ui.EndBracketedPaste();
                        pasteEnabled = false;
                    }
                }
                else
                {
                    var result = HandleMultiSelectListEvent(model, evt, window);
                    if (result is not null)
                        return result;
                    if (model.IsOtherMode && !pasteEnabled)
                    {
                        _ui.BeginBracketedPaste();
                        pasteEnabled = true;
                    }
                }

                _ui.RepaintPickerRegion(QuestionPromptView.RenderMultiSelect(model, Width, window, Colors, detailRows));
            }
        }
        finally
        {
            CleanupRegion(began, regionRows, pasteEnabled);
        }
    }

    private UserQuestionResult? HandleMultiSelectListEvent(
        MultiSelectPromptModel model,
        ReplKeyEvent evt,
        int window)
    {
        if (evt.Kind == ReplKeyEventKind.Paste)
            return null;

        var key = evt.Key;
        var ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
        var alt = (key.Modifiers & ConsoleModifiers.Alt) != 0;

        switch (key.Key)
        {
            case ConsoleKey.UpArrow:
                model.Move(-1);
                return null;
            case ConsoleKey.DownArrow:
                model.Move(1);
                return null;
            case ConsoleKey.PageUp:
                model.Move(-Math.Max(1, window - 1));
                return null;
            case ConsoleKey.PageDown:
                model.Move(Math.Max(1, window - 1));
                return null;
            case ConsoleKey.Home:
                model.MoveToStart();
                return null;
            case ConsoleKey.End:
                model.MoveToEnd();
                return null;
            case ConsoleKey.Spacebar:
                model.ToggleCurrent();
                return null;
            case ConsoleKey.Enter:
                return model.TrySubmit(out var result) ? result : null;
            case ConsoleKey.Escape when model.AllowCancel:
                return UserQuestionResult.Cancelled(UserQuestionKind.MultiSelect);
        }

        if (!ctrl && !alt)
        {
            if (char.ToLowerInvariant(key.KeyChar) == 'a')
            {
                model.ToggleAll();
                return null;
            }
            if (model.RowCount <= 9 && key.KeyChar is >= '1' and <= '9')
            {
                model.ToggleNumber(key.KeyChar - '0');
                return null;
            }
        }
        return null;
    }

    private void HandleMultiSelectOtherEvent(MultiSelectPromptModel model, ReplKeyEvent evt)
    {
        if (evt.Kind == ReplKeyEventKind.Key)
        {
            var key = evt.Key;
            if (key.Key == ConsoleKey.Escape)
            {
                model.ExitOtherMode();
                return;
            }
            if (key.Key == ConsoleKey.Enter || key.KeyChar == '\r')
            {
                model.TryCommitOther();
                return;
            }
        }

        if (ApplyBufferEdit(model.OtherBuffer, evt, allowNewline: false, _isUnix))
            model.ClearNotice();
    }

    private async Task<UserQuestionResult> RunTextRichAsync(UserQuestionRequest request, CancellationToken ct)
    {
        var model = new TextPromptModel(request);
        var regionRows = QuestionPromptView.TextRegionRows(model.Multiline);
        var hasEditor = _openEditor is not null;

        var began = false;
        var pasteEnabled = false;
        _setTreatControlCAsInput?.Invoke(true);
        _ui.BeginBracketedPaste();
        pasteEnabled = true;
        try
        {
            _ui.BeginPickerRegion(QuestionPromptView.RenderText(model, Width, Colors, hasEditor));
            began = true;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var evt = _keys.ReadNext();
                if (evt.Kind == ReplKeyEventKind.Eof)
                    return UserQuestionResult.Cancelled(UserQuestionKind.Text);

                if (evt.Kind == ReplKeyEventKind.Key)
                {
                    var key = evt.Key;
                    if (IsCtrlC(key))
                        throw new OperationCanceledException(ct);

                    var ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
                    var alt = (key.Modifiers & ConsoleModifiers.Alt) != 0;
                    var shift = (key.Modifiers & ConsoleModifiers.Shift) != 0;

                    if (key.Key == ConsoleKey.Escape && model.AllowCancel)
                        return UserQuestionResult.Cancelled(UserQuestionKind.Text);

                    // Ctrl+E: open external editor, then return for review-before-submit.
                    if (hasEditor && ctrl && !alt && (key.Key == ConsoleKey.E || key.KeyChar == '\x05'))
                    {
                        _ui.ClearPickerRegion(regionRows);
                        began = false;
                        _ui.EndBracketedPaste();
                        pasteEnabled = false;
                        _setTreatControlCAsInput?.Invoke(false);
                        _ui.SetPromptCursorVisible(true);

                        ExternalEditorLauncher.EditResult editResult;
                        try
                        {
                            editResult = await _openEditor!(model.Buffer.Expand(), ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            _ui.SetPromptCursorVisible(false);
                        }

                        _setTreatControlCAsInput?.Invoke(true);
                        _ui.BeginBracketedPaste();
                        pasteEnabled = true;

                        if (editResult.Succeeded)
                        {
                            var text = editResult.Content ?? string.Empty;
                            if (!model.Multiline)
                                text = QuestionRequestValidator.SanitizeSingleLine(text, QuestionRequestValidator.MaxAnswerChars);
                            model.Buffer.SetFromEditor(text);
                            model.ClearNotice();
                        }
                        else if (!string.IsNullOrWhiteSpace(editResult.ErrorMessage))
                        {
                            model.SetNotice($"Editor failed: {editResult.ErrorMessage}");
                        }

                        _ui.BeginPickerRegion(QuestionPromptView.RenderText(model, Width, Colors, hasEditor));
                        began = true;
                        continue;
                    }

                    // Multiline newline shortcuts: Shift+Enter, Alt+Enter, Ctrl+Enter, and Ctrl+J.
                    if (model.Multiline && ConsoleReplKeySource.IsMultilineNewlineKey(key))
                    {
                        model.Buffer.InsertNewline();
                        model.ClearNotice();
                        _ui.RepaintPickerRegion(QuestionPromptView.RenderText(model, Width, Colors, hasEditor));
                        continue;
                    }

                    // Plain Enter submits (or continues trailing '\' + Enter when multiline).
                    if (key.Key == ConsoleKey.Enter || key.KeyChar == '\r' ||
                        (!model.Multiline && key.KeyChar == '\n'))
                    {
                        if (model.Multiline && model.Buffer.TryContinueBackslashNewline())
                        {
                            model.ClearNotice();
                            _ui.RepaintPickerRegion(QuestionPromptView.RenderText(model, Width, Colors, hasEditor));
                            continue;
                        }

                        if (model.TrySubmit(out var result))
                            return result!;

                        _ui.RepaintPickerRegion(QuestionPromptView.RenderText(model, Width, Colors, hasEditor));
                        continue;
                    }
                }

                if (ApplyBufferEdit(model.Buffer, evt, allowNewline: model.Multiline, _isUnix))
                    model.ClearNotice();

                _ui.RepaintPickerRegion(QuestionPromptView.RenderText(model, Width, Colors, hasEditor));
            }
        }
        finally
        {
            CleanupRegion(began, regionRows, pasteEnabled);
        }
    }

    private UserQuestionResult RunRegion(
        int regionRows,
        Func<IReadOnlyList<string>> render,
        Func<ReplKeyEvent, UserQuestionResult?> onEvent,
        UserQuestionKind kind,
        bool enableBracketedPaste)
    {
        var began = false;
        _setTreatControlCAsInput?.Invoke(true);
        if (enableBracketedPaste)
            _ui.BeginBracketedPaste();
        try
        {
            _ui.BeginPickerRegion(render());
            began = true;
            while (true)
            {
                var evt = _keys.ReadNext();
                if (evt.Kind == ReplKeyEventKind.Eof)
                    return UserQuestionResult.Cancelled(kind);

                if (onEvent(evt) is { } result)
                    return result;

                _ui.RepaintPickerRegion(render());
            }
        }
        finally
        {
            CleanupRegion(began, regionRows, enableBracketedPaste);
        }
    }

    private void CleanupRegion(bool began, int regionRows, bool pasteEnabled)
    {
        try
        {
            if (began)
                _ui.ClearPickerRegion(regionRows);
        }
        finally
        {
            try
            {
                if (pasteEnabled)
                    _ui.EndBracketedPaste();
            }
            finally
            {
                _setTreatControlCAsInput?.Invoke(false);
            }
        }
    }

    internal static (int WindowRows, int DetailRows) ComputeSelectLayout(
        int rowCount,
        int height,
        int fixedChromeRows,
        int minDetailRows,
        Func<int, int> computeIdealDetailRows)
    {
        var maxRegion = Math.Clamp(
            height - 4,
            Math.Min(Math.Max(1, height - 1), fixedChromeRows + minDetailRows + 1),
            Math.Max(1, height - 1));
        var available = Math.Max(1, maxRegion - fixedChromeRows);
        var desiredWindow = Math.Min(Math.Max(1, rowCount), MaxSelectWindowRows);
        var desiredDetail = Math.Clamp(computeIdealDetailRows(desiredWindow), minDetailRows, QuestionPromptView.MaxSelectDetailRows);

        int window;
        int detail;
        if (desiredWindow + desiredDetail <= available)
        {
            window = desiredWindow;
            detail = desiredDetail;
        }
        else
        {
            var minWindow = Math.Min(desiredWindow, Math.Max(1, Math.Min(3, available - minDetailRows)));
            detail = Math.Clamp(desiredDetail, minDetailRows, Math.Max(minDetailRows, available - minWindow));
            window = Math.Clamp(available - detail, 1, desiredWindow);

            // If shrinking the window made the list scrollable, re-measure detail rows once
            // (single_select prepends [cur/total] when scrollable) within the same budget.
            var remeasured = Math.Clamp(computeIdealDetailRows(window), minDetailRows, QuestionPromptView.MaxSelectDetailRows);
            if (remeasured > detail && window > minWindow)
            {
                var extra = Math.Min(remeasured - detail, window - minWindow);
                detail += extra;
                window -= extra;
            }
        }

        return (window, detail);
    }

    // ── shared ReplInputBuffer key dispatch ─────────────────────────────────

    internal static bool ApplyBufferEdit(ReplInputBuffer buffer, ReplKeyEvent evt, bool allowNewline, bool isUnix)
    {
        if (evt.Kind == ReplKeyEventKind.Paste)
        {
            if (string.IsNullOrEmpty(evt.PasteText))
                return false;
            var text = allowNewline
                ? evt.PasteText
                : QuestionRequestValidator.SanitizeSingleLine(evt.PasteText, QuestionRequestValidator.MaxAnswerChars);
            if (text.Length == 0)
                return false;
            buffer.InsertPaste(text);
            return true;
        }

        var key = evt.Key;
        var ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
        var alt = (key.Modifiers & ConsoleModifiers.Alt) != 0;

        // Word deletion
        if ((key.Key == ConsoleKey.Backspace && (ctrl || alt)) ||
            (ctrl && !alt && key.Key == ConsoleKey.W) ||
            (isUnix && ctrl && !alt && key.Key == ConsoleKey.H))
            return buffer.DeleteWordBackward();

        if ((key.Key == ConsoleKey.Delete && (ctrl || alt)) ||
            (alt && !ctrl && key.Key == ConsoleKey.D))
            return buffer.DeleteWordForward();

        if (key.Key == ConsoleKey.Backspace)
            return buffer.Backspace();
        if (key.Key == ConsoleKey.Delete || (ctrl && !alt && key.Key == ConsoleKey.D))
            return buffer.Delete();
        if (ctrl && !alt && key.Key == ConsoleKey.U)
            return buffer.DeleteToLineStart();
        if (ctrl && !alt && key.Key == ConsoleKey.K)
            return buffer.DeleteToLineEnd();

        // Word navigation
        if ((key.Key == ConsoleKey.LeftArrow && (ctrl || alt)) ||
            (alt && !ctrl && key.Key == ConsoleKey.B))
            return buffer.MoveWordLeft();
        if ((key.Key == ConsoleKey.RightArrow && (ctrl || alt)) ||
            (alt && !ctrl && key.Key == ConsoleKey.F))
            return buffer.MoveWordRight();

        // Character & line navigation
        if (key.Key == ConsoleKey.LeftArrow)
            return buffer.MoveLeft();
        if (key.Key == ConsoleKey.RightArrow)
            return buffer.MoveRight();
        if (key.Key == ConsoleKey.Home || (ctrl && !alt && key.Key == ConsoleKey.A))
            return buffer.MoveHome();
        if (key.Key == ConsoleKey.End || (ctrl && !alt && key.Key == ConsoleKey.E))
            return buffer.MoveEnd();
        if (allowNewline && key.Key == ConsoleKey.UpArrow)
            return buffer.MoveUp();
        if (allowNewline && key.Key == ConsoleKey.DownArrow)
            return buffer.MoveDown();

        if (!ctrl && !alt && key.KeyChar >= ' ' && key.KeyChar != '\u007f')
        {
            buffer.InsertChar(key.KeyChar);
            return true;
        }
        return false;
    }

    private static bool IsCtrlC(ConsoleKeyInfo key) =>
        (key.Modifiers & ConsoleModifiers.Control) != 0 &&
        (key.Modifiers & ConsoleModifiers.Alt) == 0 &&
        (key.Key == ConsoleKey.C || key.KeyChar == '\x03');

    // ── plain / narrow / no-ANSI interactive TTY fallback ───────────────────

    private async Task<UserQuestionResult> RunConfirmPlainAsync(UserQuestionRequest request, CancellationToken ct)
    {
        var defaultYes = !string.Equals(request.DefaultValue, "no", StringComparison.OrdinalIgnoreCase);
        var optionsHint = request.AllowCancel
            ? (defaultYes ? "[[Y]]es  [[n]]o  [[c]]ancel" : "[[y]]es  [[N]]o  [[c]]ancel")
            : (defaultYes ? "[[Y]]es  [[n]]o" : "[[y]]es  [[N]]o");
        SpectreWidgets.WriteMarkup(_ui.RenderConsole, $"  {optionsHint}: ");

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var ch = await _readFallbackKey(ct).ConfigureAwait(false);
            if (ch is null)
            {
                SpectreWidgets.WriteBlankLine(_ui.RenderConsole);
                return UserQuestionResult.Cancelled(UserQuestionKind.Confirm);
            }
            if (ch == '\x03')
                throw new OperationCanceledException(ct);

            switch (char.ToLowerInvariant(ch.Value))
            {
                case 'y':
                    SpectreWidgets.WriteTextLine(_ui.RenderConsole, "Yes");
                    return UserQuestionResult.Confirm(true);
                case 'n':
                    SpectreWidgets.WriteTextLine(_ui.RenderConsole, "No");
                    return UserQuestionResult.Confirm(false);
                case '\r' or '\n':
                    SpectreWidgets.WriteTextLine(_ui.RenderConsole, defaultYes ? "Yes" : "No");
                    return UserQuestionResult.Confirm(defaultYes);
                case 'c' or '\x1b' when request.AllowCancel:
                    SpectreWidgets.WriteTextLine(_ui.RenderConsole, "Cancelled");
                    return UserQuestionResult.Cancelled(UserQuestionKind.Confirm);
            }
        }
    }

    private UserQuestionResult RunSingleSelectPlain(UserQuestionRequest request, CancellationToken ct)
    {
        for (var i = 0; i < request.Options.Count; i++)
        {
            var opt = request.Options[i];
            var tag = opt.Recommended ? " (recommended)" : string.Empty;
            SpectreWidgets.WriteTextLine(_ui.RenderConsole, $"  {i + 1}. {opt.Label}{tag}");
            if (!string.IsNullOrEmpty(opt.Description))
                SpectreWidgets.WriteTextLine(_ui.RenderConsole, $"     {opt.Description}");
        }
        var total = request.Options.Count + (request.AllowOther ? 1 : 0);
        if (request.AllowOther)
            SpectreWidgets.WriteTextLine(_ui.RenderConsole, $"  {total}. Other…");

        var cancelText = request.AllowCancel ? ", or c to cancel" : string.Empty;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            SpectreWidgets.WriteText(_ui.RenderConsole, $"  Choice [1-{total}{cancelText}]: ");
            var line = _readFallbackLine();
            if (line is null)
                return UserQuestionResult.Cancelled(UserQuestionKind.SingleSelect);

            var trimmed = line.Trim();
            if (request.AllowCancel && string.Equals(trimmed, "c", StringComparison.OrdinalIgnoreCase))
                return UserQuestionResult.Cancelled(UserQuestionKind.SingleSelect);

            if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pick) &&
                pick >= 1 && pick <= total)
            {
                if (request.AllowOther && pick == total)
                {
                    SpectreWidgets.WriteText(_ui.RenderConsole, "  Other: ");
                    var custom = _readFallbackLine()?.Trim();
                    if (string.IsNullOrEmpty(custom))
                        continue;
                    var (capped, truncated) = QuestionRequestValidator.CapAnswer(custom);
                    return UserQuestionResult.SingleOther(capped, truncated);
                }
                return UserQuestionResult.SingleOption(request.Options[pick - 1]);
            }

            SpectreWidgets.WriteTextLine(_ui.RenderConsole, $"  Enter a number between 1 and {total}.");
        }
    }

    private UserQuestionResult RunMultiSelectPlain(UserQuestionRequest request, CancellationToken ct)
    {
        for (var i = 0; i < request.Options.Count; i++)
        {
            var opt = request.Options[i];
            var mark = opt.Selected ? "[x]" : "[ ]";
            var tag = opt.Recommended ? " (recommended)" : string.Empty;
            SpectreWidgets.WriteTextLine(_ui.RenderConsole, $"  {mark} {i + 1}. {opt.Label}{tag}");
            if (!string.IsNullOrEmpty(opt.Description))
                SpectreWidgets.WriteTextLine(_ui.RenderConsole, $"         {opt.Description}");
        }
        var total = request.Options.Count + (request.AllowOther ? 1 : 0);
        if (request.AllowOther)
            SpectreWidgets.WriteTextLine(_ui.RenderConsole, $"  [ ] {total}. Other…");

        var cancelText = request.AllowCancel ? ", or c to cancel" : string.Empty;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            SpectreWidgets.WriteText(_ui.RenderConsole, $"  Choices (comma-separated 1-{total}{cancelText}): ");
            var line = _readFallbackLine();
            if (line is null)
                return UserQuestionResult.Cancelled(UserQuestionKind.MultiSelect);

            var trimmed = line.Trim();
            if (request.AllowCancel && string.Equals(trimmed, "c", StringComparison.OrdinalIgnoreCase))
                return UserQuestionResult.Cancelled(UserQuestionKind.MultiSelect);

            var chosen = new List<UserQuestionOption>();
            string? custom = null;
            var truncated = false;
            var valid = true;

            if (trimmed.Length == 0)
            {
                chosen.AddRange(request.Options.Where(o => o.Selected));
            }
            else
            {
                var seen = new HashSet<int>();
                foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) ||
                        num < 1 || num > total)
                    {
                        valid = false;
                        break;
                    }
                    if (!seen.Add(num))
                        continue;
                    if (request.AllowOther && num == total)
                    {
                        SpectreWidgets.WriteText(_ui.RenderConsole, "  Other: ");
                        var otherLine = _readFallbackLine()?.Trim();
                        if (!string.IsNullOrEmpty(otherLine))
                            (custom, truncated) = QuestionRequestValidator.CapAnswer(otherLine);
                    }
                    else
                    {
                        chosen.Add(request.Options[num - 1]);
                    }
                }
            }

            if (!valid)
            {
                SpectreWidgets.WriteTextLine(_ui.RenderConsole, $"  Enter comma-separated numbers between 1 and {total}.");
                continue;
            }

            var count = chosen.Count + (custom is not null ? 1 : 0);
            if (count < request.MinSelections)
            {
                SpectreWidgets.WriteTextLine(_ui.RenderConsole, $"  Select at least {request.MinSelections}.");
                continue;
            }
            if (request.MaxSelections is { } max && count > max)
            {
                SpectreWidgets.WriteTextLine(_ui.RenderConsole, $"  Select at most {max}.");
                continue;
            }

            return UserQuestionResult.Multi(chosen, custom, truncated);
        }
    }

    private UserQuestionResult RunTextPlain(UserQuestionRequest request, CancellationToken ct)
    {
        if (request.Multiline)
            SpectreWidgets.WriteTextLine(_ui.RenderConsole, "  Enter lines (finish with a single '.' line):");
        else
            SpectreWidgets.WriteText(_ui.RenderConsole, "  Answer: ");

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string text;
            if (request.Multiline)
            {
                var sb = new StringBuilder();
                var anyLine = false;
                while (true)
                {
                    var part = _readFallbackLine();
                    if (part is null)
                    {
                        if (!anyLine)
                            return UserQuestionResult.Cancelled(UserQuestionKind.Text);
                        break;
                    }
                    if (part == ".")
                        break;
                    if (anyLine)
                        sb.Append('\n');
                    sb.Append(part);
                    anyLine = true;
                }
                text = sb.ToString();
            }
            else
            {
                var line = _readFallbackLine();
                if (line is null)
                    return UserQuestionResult.Cancelled(UserQuestionKind.Text);
                text = line;
            }

            if (!request.AllowEmpty && string.IsNullOrWhiteSpace(text))
            {
                SpectreWidgets.WriteTextLine(_ui.RenderConsole, "  Answer cannot be empty.");
                if (!request.Multiline)
                    SpectreWidgets.WriteText(_ui.RenderConsole, "  Answer: ");
                continue;
            }

            var (capped, truncated) = QuestionRequestValidator.CapAnswer(text);
            return UserQuestionResult.Text(capped, truncated);
        }
    }

    private static async ValueTask<char?> ReadSingleKeyAsync(IAnsiConsole console, CancellationToken ct)
    {
        try
        {
            if (Console.IsInputRedirected)
                return null;
            ct.ThrowIfCancellationRequested();
            var key = await console.Input.ReadKeyAsync(intercept: true, ct).ConfigureAwait(false);
            return key?.KeyChar;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or OperationCanceledException)
        {
            return null;
        }
    }
}
