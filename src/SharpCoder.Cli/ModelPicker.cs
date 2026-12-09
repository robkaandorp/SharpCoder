using System;
using System.Collections.Generic;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>How one picker step ended.</summary>
internal enum PickerExit
{
    /// <summary>The user picked the highlighted row.</summary>
    Chosen,

    /// <summary>Esc in the reasoning step: back to the model list.</summary>
    Back,

    /// <summary>Esc with no filter, Ctrl+C or end of input: nothing was picked.</summary>
    Cancelled,
}

/// <summary>
/// The interactive model picker, as two self-contained steps. A step paints its region, reads keys until
/// the user decides, and erases the region again on every exit path; it only <em>chooses</em>. Switching the
/// model, validation and notices stay in <see cref="ModelCommandHandler"/>, so there is one code path.
/// </summary>
internal interface IModelPicker
{
    /// <summary>Whether the terminal can host the picker (interactive ANSI, not redirected or raw, big enough).</summary>
    bool CanOpen { get; }

    /// <summary>The provider/model tree. On <see cref="PickerExit.Chosen"/> the picked row is <see cref="ModelPickerModel.Current"/>.</summary>
    PickerExit ChooseModel(ModelPickerModel model, string currentModel, string currentReasoning);

    /// <summary>The reasoning levels of one model. On <see cref="PickerExit.Chosen"/> the picked row is <see cref="ReasoningStepModel.Selected"/>.</summary>
    PickerExit ChooseReasoning(ReasoningStepModel step, string currentReasoning);
}

/// <summary>
/// Production <see cref="IModelPicker"/> over the shared <see cref="IReplKeySource"/>. Key reads block, so no
/// network work happens inside a step; the handler does it between steps, where Ctrl+C still cancels it.
/// While a step reads keys <c>Console.TreatControlCAsInput</c> is on (Ctrl+C arrives as a key and only cancels
/// the picker), and it is switched off again in a <c>finally</c>.
/// </summary>
internal sealed class ModelPicker : IModelPicker
{
    /// <summary>Narrowest terminal that can host the picker.</summary>
    public const int MinWidth = 40;

    /// <summary>Shortest terminal that can host the picker: the region needs the reasoning list plus its chrome, with room to spare.</summary>
    public const int MinHeight = 12;

    private const int MaxWindowRows = 16;

    private readonly ConsoleUi _ui;
    private readonly IReplKeySource _keys;
    private readonly Action<bool>? _setTreatControlCAsInput;
    private readonly Func<bool> _isTerminal;
    private readonly InputOwnershipGate? _inputOwnership;

    public ModelPicker(
        ConsoleUi ui,
        IReplKeySource keys,
        Action<bool>? setTreatControlCAsInput = null,
        Func<bool>? isTerminal = null,
        InputOwnershipGate? inputOwnership = null)
    {
        _ui = ui;
        _keys = keys;
        _setTreatControlCAsInput = setTreatControlCAsInput;
        _isTerminal = isTerminal ?? (() => true);
        _inputOwnership = inputOwnership ?? ui.InputOwnership;
    }

    public bool CanOpen =>
        _ui.CanUseInteractiveReplEditor &&
        _isTerminal() &&
        _ui.RenderConsole.Profile.Width >= MinWidth &&
        _ui.RenderConsole.Profile.Height >= MinHeight;

    public PickerExit ChooseModel(ModelPickerModel model, string currentModel, string currentReasoning)
    {
        var window = Math.Clamp(
            Math.Max(model.MaxRows, ReasoningStepModel.RowCount),
            ReasoningStepModel.RowCount,
            Math.Min(MaxWindowRows, Math.Max(ReasoningStepModel.RowCount, _ui.RenderConsole.Profile.Height - ModelPickerView.ChromeRows - 2)));

        return Run(
            window,
            () => ModelPickerView.RenderTree(model, currentModel, currentReasoning, Width, window, colorSystem: Colors),
            key => OnTreeKey(model, key, window));
    }

    public PickerExit ChooseReasoning(ReasoningStepModel step, string currentReasoning)
    {
        var window = ReasoningStepModel.RowCount;
        return Run(
            window,
            () => ModelPickerView.RenderReasoning(step, currentReasoning, Width, window, Colors),
            key => OnReasoningKey(step, key));
    }

    private int Width => _ui.RenderConsole.Profile.Width;

    private ColorSystem Colors => _ui.RenderConsole.Profile.Capabilities.ColorSystem;

    // ------------------------------------------------------------------ loop

    private PickerExit Run(int windowRows, Func<IReadOnlyList<string>> render, Func<ReplKeyEvent, PickerExit?> onEvent)
    {
        var regionRows = ModelPickerView.RegionRows(windowRows);
        var began = false;
        _setTreatControlCAsInput?.Invoke(true);
        using var inputLease = _inputOwnership?.EnterForeground();
        try
        {
            _ui.BeginPickerRegion(render());
            began = true;
            while (true)
            {
                var evt = _keys.ReadNext();
                if (evt.Kind == ReplKeyEventKind.Eof)
                    return PickerExit.Cancelled;

                if (onEvent(evt) is { } exit)
                    return exit;

                _ui.RepaintPickerRegion(render());
            }
        }
        finally
        {
            try
            {
                // Erase on every exit path, including a key source that throws.
                if (began)
                    _ui.ClearPickerRegion(regionRows);
            }
            finally
            {
                _setTreatControlCAsInput?.Invoke(false);
            }
        }
    }

    // ------------------------------------------------------------------ keys

    private static PickerExit? OnTreeKey(ModelPickerModel model, ReplKeyEvent evt, int window)
    {
        if (evt.Kind == ReplKeyEventKind.Paste)
        {
            model.AppendFilter(evt.PasteText ?? string.Empty);
            return null;
        }

        var key = evt.Key;
        var ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
        var alt = (key.Modifiers & ConsoleModifiers.Alt) != 0;
        if (IsCtrlC(key))
            return PickerExit.Cancelled;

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
            case ConsoleKey.RightArrow:
                model.Expand();
                return null;
            case ConsoleKey.LeftArrow:
                model.Collapse();
                return null;
            case ConsoleKey.Tab when !ctrl && !alt:
                model.ToggleShowAll();
                return null;
            case ConsoleKey.Enter:
                switch (model.Current?.Kind)
                {
                    case PickerNodeKind.Model:
                        return PickerExit.Chosen;
                    case PickerNodeKind.Provider:
                    case PickerNodeKind.Vendor:
                        model.ToggleCurrentGroup();
                        return null;
                    default:
                        return null;
                }

            case ConsoleKey.Escape:
                return model.ClearFilter() ? null : PickerExit.Cancelled;
            case ConsoleKey.Backspace:
                if (ctrl)
                    model.ClearFilter();
                else
                    model.Backspace();
                return null;
        }

        if (ctrl && !alt && key.Key == ConsoleKey.U)
        {
            model.ClearFilter();
            return null;
        }

        // Printable text narrows the list (AltGr reports Ctrl+Alt together with a real character).
        if (key.KeyChar != '\0' && !char.IsControl(key.KeyChar) && (!ctrl || alt) && (!alt || ctrl))
            model.AppendFilter(key.KeyChar.ToString());
        return null;
    }

    private static PickerExit? OnReasoningKey(ReasoningStepModel step, ReplKeyEvent evt)
    {
        if (evt.Kind != ReplKeyEventKind.Key)
            return null;

        var key = evt.Key;
        if (IsCtrlC(key))
            return PickerExit.Cancelled;

        switch (key.Key)
        {
            case ConsoleKey.UpArrow:
                step.Move(-1);
                return null;
            case ConsoleKey.DownArrow:
                step.Move(1);
                return null;
            case ConsoleKey.PageUp:
            case ConsoleKey.Home:
                step.MoveToStart();
                return null;
            case ConsoleKey.PageDown:
            case ConsoleKey.End:
                step.MoveToEnd();
                return null;
            case ConsoleKey.Enter:
                return PickerExit.Chosen;
            case ConsoleKey.Escape:
                return PickerExit.Back;
            default:
                return null;
        }
    }

    private static bool IsCtrlC(ConsoleKeyInfo key)
        => key.KeyChar == '\x03' ||
           ((key.Modifiers & ConsoleModifiers.Control) != 0 && (key.Modifiers & ConsoleModifiers.Alt) == 0 && key.Key == ConsoleKey.C);
}
