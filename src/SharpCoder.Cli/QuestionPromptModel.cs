using System;
using System.Collections.Generic;
using System.Linq;

namespace SharpCoder.Cli;

/// <summary>Buttons offered by a <c>confirm</c> question.</summary>
internal enum ConfirmButton
{
    Yes,
    No,
    Cancel,
}

/// <summary>Pure state machine for a <c>confirm</c> (Yes / No / Cancel) prompt.</summary>
internal sealed class ConfirmPromptModel
{
    private readonly ConfirmButton[] _buttons;

    public ConfirmPromptModel(UserQuestionRequest request)
    {
        AllowCancel = request.AllowCancel;
        _buttons = request.AllowCancel
            ? [ConfirmButton.Yes, ConfirmButton.No, ConfirmButton.Cancel]
            : [ConfirmButton.Yes, ConfirmButton.No];
        FocusIndex = string.Equals(request.DefaultValue, "no", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    public bool AllowCancel { get; }
    public IReadOnlyList<ConfirmButton> Buttons => _buttons;
    public int FocusIndex { get; private set; }
    public ConfirmButton FocusedButton => _buttons[FocusIndex];

    public void Move(int delta) =>
        FocusIndex = Math.Clamp(FocusIndex + delta, 0, _buttons.Length - 1);

    public void Cycle(int delta) =>
        FocusIndex = ((FocusIndex + delta) % _buttons.Length + _buttons.Length) % _buttons.Length;

    public UserQuestionResult BuildResult(ConfirmButton button) => button switch
    {
        ConfirmButton.Yes => UserQuestionResult.Confirm(true),
        ConfirmButton.No => UserQuestionResult.Confirm(false),
        _ => UserQuestionResult.Cancelled(UserQuestionKind.Confirm),
    };
}

/// <summary>Pure state machine for a <c>single_select</c> prompt (including optional <c>Other…</c> sub-mode).</summary>
internal sealed class SingleSelectPromptModel
{
    public SingleSelectPromptModel(UserQuestionRequest request)
    {
        Options = request.Options;
        AllowOther = request.AllowOther;
        AllowCancel = request.AllowCancel;
        Cursor = ResolveInitialCursor(request);
    }

    public IReadOnlyList<UserQuestionOption> Options { get; }
    public bool AllowOther { get; }
    public bool AllowCancel { get; }
    public int RowCount => Options.Count + (AllowOther ? 1 : 0);
    public int Cursor { get; private set; }
    public int Top { get; private set; }
    public bool IsOtherMode { get; private set; }
    public ReplInputBuffer OtherBuffer { get; } = new();
    public string? Notice { get; private set; }

    public bool IsOtherRow(int index) => AllowOther && index == Options.Count;
    public bool IsOnOtherRow => IsOtherRow(Cursor);

    public UserQuestionOption? HighlightedOption =>
        Cursor >= 0 && Cursor < Options.Count ? Options[Cursor] : null;

    public void Move(int delta)
    {
        if (RowCount == 0)
            return;
        Cursor = Math.Clamp(Cursor + delta, 0, RowCount - 1);
        Notice = null;
    }

    public void MoveToStart()
    {
        Cursor = 0;
        Notice = null;
    }

    public void MoveToEnd()
    {
        Cursor = Math.Max(0, RowCount - 1);
        Notice = null;
    }

    /// <summary>Moves to the 1-based row number if in range; returns true when valid.</summary>
    public bool TryJumpToNumber(int oneBased)
    {
        var index = oneBased - 1;
        if (index < 0 || index >= RowCount)
            return false;
        Cursor = index;
        Notice = null;
        return true;
    }

    public void EnsureVisible(int windowRows)
    {
        if (windowRows <= 0)
            return;
        if (Cursor < Top)
            Top = Cursor;
        else if (Cursor >= Top + windowRows)
            Top = Cursor - windowRows + 1;
        var maxTop = Math.Max(0, RowCount - windowRows);
        Top = Math.Clamp(Top, 0, maxTop);
    }

    public void EnterOtherMode()
    {
        if (!AllowOther)
            return;
        IsOtherMode = true;
        Notice = null;
    }

    public void ExitOtherMode()
    {
        IsOtherMode = false;
        Notice = null;
    }

    public void ClearNotice() => Notice = null;

    public UserQuestionResult SelectCurrentOption() =>
        UserQuestionResult.SingleOption(Options[Cursor]);

    public bool TryCommitOther(out UserQuestionResult? result)
    {
        var expanded = OtherBuffer.Expand().Trim();
        if (expanded.Length == 0)
        {
            Notice = "Enter a custom answer or press Esc to go back.";
            result = null;
            return false;
        }

        var (capped, truncated) = QuestionRequestValidator.CapAnswer(expanded);
        Notice = null;
        result = UserQuestionResult.SingleOther(capped, truncated);
        return true;
    }

    private static int ResolveInitialCursor(UserQuestionRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.DefaultValue))
        {
            for (var i = 0; i < request.Options.Count; i++)
            {
                if (string.Equals(request.Options[i].Id, request.DefaultValue, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            for (var i = 0; i < request.Options.Count; i++)
            {
                if (string.Equals(request.Options[i].Label, request.DefaultValue, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        for (var i = 0; i < request.Options.Count; i++)
        {
            if (request.Options[i].Recommended)
                return i;
        }
        return 0;
    }
}

/// <summary>Pure state machine for a <c>multi_select</c> prompt (with min/max and optional <c>Other…</c>).</summary>
internal sealed class MultiSelectPromptModel
{
    private readonly bool[] _checked;

    public MultiSelectPromptModel(UserQuestionRequest request)
    {
        Options = request.Options;
        AllowOther = request.AllowOther;
        AllowCancel = request.AllowCancel;
        MinSelections = request.MinSelections;
        MaxSelections = request.MaxSelections;
        _checked = new bool[Options.Count];

        var preselected = 0;
        for (var i = 0; i < Options.Count; i++)
        {
            if (Options[i].Selected && (MaxSelections is null || preselected < MaxSelections.Value))
            {
                _checked[i] = true;
                preselected++;
            }
        }
    }

    public IReadOnlyList<UserQuestionOption> Options { get; }
    public bool AllowOther { get; }
    public bool AllowCancel { get; }
    public int MinSelections { get; }
    public int? MaxSelections { get; }
    public int RowCount => Options.Count + (AllowOther ? 1 : 0);
    public int Cursor { get; private set; }
    public int Top { get; private set; }
    public bool IsOtherMode { get; private set; }
    public bool OtherChecked { get; private set; }
    public string? OtherText { get; private set; }
    public ReplInputBuffer OtherBuffer { get; } = new();
    public string? Notice { get; private set; }

    public bool IsOtherRow(int index) => AllowOther && index == Options.Count;
    public bool IsOnOtherRow => IsOtherRow(Cursor);

    public UserQuestionOption? HighlightedOption =>
        Cursor >= 0 && Cursor < Options.Count ? Options[Cursor] : null;

    public bool IsChecked(int index) =>
        IsOtherRow(index) ? OtherChecked : (index >= 0 && index < _checked.Length && _checked[index]);

    public int SelectedCount
    {
        get
        {
            var count = OtherChecked ? 1 : 0;
            for (var i = 0; i < _checked.Length; i++)
            {
                if (_checked[i])
                    count++;
            }
            return count;
        }
    }

    public void Move(int delta)
    {
        if (RowCount == 0)
            return;
        Cursor = Math.Clamp(Cursor + delta, 0, RowCount - 1);
        Notice = null;
    }

    public void MoveToStart()
    {
        Cursor = 0;
        Notice = null;
    }

    public void MoveToEnd()
    {
        Cursor = Math.Max(0, RowCount - 1);
        Notice = null;
    }

    public void EnsureVisible(int windowRows)
    {
        if (windowRows <= 0)
            return;
        if (Cursor < Top)
            Top = Cursor;
        else if (Cursor >= Top + windowRows)
            Top = Cursor - windowRows + 1;
        var maxTop = Math.Max(0, RowCount - windowRows);
        Top = Math.Clamp(Top, 0, maxTop);
    }

    /// <summary>
    /// Toggles the item at <see cref="Cursor"/>. For <c>Other…</c>, toggling on enters
    /// <see cref="IsOtherMode"/> so the user can enter custom text.
    /// </summary>
    public void ToggleCurrent() => ToggleAt(Cursor);

    public bool ToggleNumber(int oneBased)
    {
        var index = oneBased - 1;
        if (index < 0 || index >= RowCount)
            return false;
        Cursor = index;
        ToggleAt(index);
        return true;
    }

    private void ToggleAt(int index)
    {
        if (IsOtherRow(index))
        {
            if (OtherChecked)
            {
                OtherChecked = false;
                Notice = null;
                return;
            }
            if (MaxSelections is { } max && SelectedCount >= max)
            {
                Notice = $"At most {max} selection{(max == 1 ? string.Empty : "s")} allowed.";
                return;
            }
            OtherBuffer.Clear();
            if (!string.IsNullOrEmpty(OtherText))
                OtherBuffer.InsertText(OtherText);
            IsOtherMode = true;
            Notice = null;
            return;
        }

        if (index < 0 || index >= _checked.Length)
            return;

        if (_checked[index])
        {
            _checked[index] = false;
            Notice = null;
            return;
        }

        if (MaxSelections is { } maxLimit && SelectedCount >= maxLimit)
        {
            Notice = $"At most {maxLimit} selection{(maxLimit == 1 ? string.Empty : "s")} allowed.";
            return;
        }

        _checked[index] = true;
        Notice = null;
    }

    /// <summary>Toggles all standard options off if all are currently checked; otherwise checks up to <see cref="MaxSelections"/>.</summary>
    public void ToggleAll()
    {
        var allStandardChecked = _checked.All(c => c);
        if (allStandardChecked)
        {
            Array.Fill(_checked, false);
            Notice = null;
            return;
        }

        var remaining = MaxSelections is { } max
            ? Math.Max(0, max - SelectedCount)
            : _checked.Length;
        var capped = false;
        for (var i = 0; i < _checked.Length; i++)
        {
            if (_checked[i])
                continue;
            if (remaining <= 0)
            {
                capped = true;
                break;
            }
            _checked[i] = true;
            remaining--;
        }

        Notice = capped && MaxSelections is { } m
            ? $"Reached the maximum of {m} selection{(m == 1 ? string.Empty : "s")}."
            : null;
    }

    public void ExitOtherMode()
    {
        IsOtherMode = false;
        Notice = null;
    }

    public void ClearNotice() => Notice = null;

    public bool TryCommitOther()
    {
        var expanded = OtherBuffer.Expand().Trim();
        if (expanded.Length == 0)
        {
            Notice = "Enter a custom answer or press Esc to go back.";
            return false;
        }

        OtherText = expanded;
        OtherChecked = true;
        IsOtherMode = false;
        Notice = null;
        return true;
    }

    public bool TrySubmit(out UserQuestionResult? result)
    {
        var count = SelectedCount;
        if (count < MinSelections)
        {
            Notice = $"Select at least {MinSelections} option{(MinSelections == 1 ? string.Empty : "s")}.";
            result = null;
            return false;
        }
        if (MaxSelections is { } max && count > max)
        {
            Notice = $"Select at most {max} option{(max == 1 ? string.Empty : "s")}.";
            result = null;
            return false;
        }

        var chosen = new List<UserQuestionOption>(count);
        for (var i = 0; i < Options.Count; i++)
        {
            if (_checked[i])
                chosen.Add(Options[i]);
        }

        string? custom = null;
        var truncated = false;
        if (OtherChecked && !string.IsNullOrEmpty(OtherText))
            (custom, truncated) = QuestionRequestValidator.CapAnswer(OtherText);

        Notice = null;
        result = UserQuestionResult.Multi(chosen, custom, truncated);
        return true;
    }
}

/// <summary>Pure state machine for a <c>text</c> prompt backed by <see cref="ReplInputBuffer"/>.</summary>
internal sealed class TextPromptModel
{
    public TextPromptModel(UserQuestionRequest request)
    {
        Multiline = request.Multiline;
        AllowEmpty = request.AllowEmpty;
        AllowCancel = request.AllowCancel;
        if (!string.IsNullOrEmpty(request.DefaultValue))
            Buffer.InsertText(request.DefaultValue);
    }

    public ReplInputBuffer Buffer { get; } = new();
    public bool Multiline { get; }
    public bool AllowEmpty { get; }
    public bool AllowCancel { get; }
    public string? Notice { get; private set; }

    public void ClearNotice() => Notice = null;

    public void SetNotice(string message) => Notice = message;

    public bool TrySubmit(out UserQuestionResult? result)
    {
        var expanded = Buffer.Expand();
        if (!AllowEmpty && string.IsNullOrWhiteSpace(expanded))
        {
            Notice = AllowCancel
                ? "Answer cannot be empty — type a response or press Esc to cancel."
                : "Answer cannot be empty — type a response.";
            result = null;
            return false;
        }

        var (capped, truncated) = QuestionRequestValidator.CapAnswer(expanded);
        Notice = null;
        result = UserQuestionResult.Text(capped, truncated);
        return true;
    }
}
