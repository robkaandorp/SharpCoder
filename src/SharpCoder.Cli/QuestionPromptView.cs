using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace SharpCoder.Cli;

/// <summary>
/// Pure view builder for <c>ask_user</c> prompts: builds the attention-grabbing Spectre Markdown
/// <see cref="Panel"/> and formats fixed-height raw-ANSI interactive regions for <c>confirm</c>,
/// <c>single_select</c>, <c>multi_select</c>, and <c>text</c>. No console or I/O. Every ANSI line
/// is sanitized and clipped to <c>width - 1</c> terminal cells so wide characters and narrow
/// terminals never wrap and break the cursor protocol.
/// </summary>
internal static class QuestionPromptView
{
    public const int ConfirmRegionRows = 2;
    public const int SingleSelectFixedChromeRows = 1; // hint row
    public const int MultiSelectFixedChromeRows = 2;  // status/notice row + hint row
    public const int MaxSelectDetailRows = 8;
    public const int SingleLineTextRegionRows = 3;
    public const int MultilineTextViewportRows = 4;
    public const int MultilineTextRegionRows = MultilineTextViewportRows + 2;

    private const string DetailPrefix = "  │ ";
    private const int DetailPrefixCells = 4;
    private const string SingleSelectOtherDetail = "Select to enter your own custom response.";
    private const string MultiSelectOtherDetail = "Press Space to enter or clear custom text.";

    private const string Reset = "\u001b[0m";
    private const string Reverse = "\u001b[7m";
    private const string Bold = "\u001b[1m";
    private const string Dim = "\u001b[2m";
    private const string EraseToEndOfLine = "\u001b[0K";

    // Distinct warm amber selection bar on 8-bit/truecolor consoles, harmonized with the amber panel.
    private const string TrueColorSelectBg = "\u001b[48;2;64;46;16m";
    private const string EightBitSelectBg = "\u001b[48;5;58m";
    private const string TrueColorInputBg = "\u001b[48;2;10;31;58m";
    private const string EightBitInputBg = "\u001b[48;5;17m";

    private readonly record struct Span(string Text, string Style = "");

    private readonly record struct Palette(
        bool HasBar,
        string SelectBg,
        string InputBg,
        string Accent,
        string BoldAccent,
        string Good,
        string BoldGood,
        string Warn,
        string BoldWarn,
        string DimText,
        string BarText,
        string BarBoldText,
        string BarDim,
        string BarGood,
        string BarAccent,
        string InputText,
        string InputPrompt)
    {
        public static Palette For(ColorSystem colors)
        {
            if (colors == ColorSystem.NoColors)
            {
                return new Palette(
                    HasBar: false,
                    SelectBg: string.Empty,
                    InputBg: string.Empty,
                    Accent: string.Empty,
                    BoldAccent: Bold,
                    Good: string.Empty,
                    BoldGood: Bold,
                    Warn: string.Empty,
                    BoldWarn: Bold,
                    DimText: Dim,
                    BarText: string.Empty,
                    BarBoldText: Bold,
                    BarDim: Dim,
                    BarGood: string.Empty,
                    BarAccent: Bold,
                    InputText: string.Empty,
                    InputPrompt: Bold);
            }

            const string yellow = "\u001b[93m";
            const string green = "\u001b[32m";
            const string cyan = "\u001b[96m";

            var hasBar = colors is ColorSystem.EightBit or ColorSystem.TrueColor;
            var selectBg = colors == ColorSystem.TrueColor
                ? TrueColorSelectBg
                : colors == ColorSystem.EightBit ? EightBitSelectBg : string.Empty;
            var inputBg = colors == ColorSystem.TrueColor
                ? TrueColorInputBg
                : colors == ColorSystem.EightBit ? EightBitInputBg : string.Empty;

            return new Palette(
                HasBar: hasBar,
                SelectBg: selectBg,
                InputBg: inputBg,
                Accent: yellow,
                BoldAccent: Bold + yellow,
                Good: green,
                BoldGood: Bold + green,
                Warn: yellow,
                BoldWarn: Bold + yellow,
                DimText: Dim,
                BarText: hasBar ? "\u001b[38;5;15m" : string.Empty,
                BarBoldText: hasBar ? Bold + "\u001b[38;5;15m" : Bold,
                BarDim: hasBar ? "\u001b[38;5;250m" : Dim,
                BarGood: hasBar ? "\u001b[38;5;10m" : green,
                BarAccent: hasBar ? Bold + "\u001b[38;5;11m" : Bold + yellow,
                InputText: hasBar ? "\u001b[97m" : string.Empty,
                InputPrompt: hasBar ? cyan : Bold + cyan);
        }
    }

    public static int SingleSelectRegionRows(int windowRows, int detailRows) =>
        windowRows + Math.Max(1, detailRows) + SingleSelectFixedChromeRows;

    public static int MultiSelectRegionRows(int windowRows, int detailRows) =>
        windowRows + Math.Max(0, detailRows) + MultiSelectFixedChromeRows;

    public static int TextRegionRows(bool multiline) =>
        multiline ? MultilineTextRegionRows : SingleLineTextRegionRows;

    /// <summary>
    /// Computes the number of wrapped detail lines needed to show the longest option description
    /// in <paramref name="model"/> at <paramref name="width"/> without truncation (at least 1,
    /// capped by <paramref name="maxDetailRows"/>).
    /// </summary>
    public static int ComputeSingleSelectDetailRows(
        SingleSelectPromptModel model,
        int width,
        int windowRows,
        int maxDetailRows = MaxSelectDetailRows)
    {
        var cap = Math.Max(1, maxDetailRows);
        var contentCells = DetailContentCells(width);
        var scrollCells = model.RowCount > windowRows
            ? ToolDisplayFormatters.CellWidth($"[{model.RowCount}/{model.RowCount}] ")
            : 0;
        var firstLineCells = Math.Max(1, contentCells - scrollCells);

        var maxLines = 1;
        foreach (var opt in model.Options)
        {
            if (string.IsNullOrWhiteSpace(opt.Description))
                continue;
            var count = WrapCells(Clean(opt.Description), firstLineCells, contentCells, cap).Count;
            if (count > maxLines)
                maxLines = count;
            if (maxLines >= cap)
                return cap;
        }

        if (model.AllowOther)
        {
            var count = WrapCells(SingleSelectOtherDetail, firstLineCells, contentCells, cap).Count;
            if (count > maxLines)
                maxLines = count;
        }

        return Math.Min(maxLines, cap);
    }

    /// <summary>
    /// Computes the number of wrapped detail lines needed to show the longest option description
    /// in <paramref name="model"/> at <paramref name="width"/> without truncation (0 when no
    /// option has a description and <c>Other…</c> is disabled, capped by <paramref name="maxDetailRows"/>).
    /// </summary>
    public static int ComputeMultiSelectDetailRows(
        MultiSelectPromptModel model,
        int width,
        int maxDetailRows = MaxSelectDetailRows)
    {
        var cap = Math.Max(0, maxDetailRows);
        if (cap == 0)
            return 0;

        var contentCells = DetailContentCells(width);
        var maxLines = 0;
        foreach (var opt in model.Options)
        {
            if (string.IsNullOrWhiteSpace(opt.Description))
                continue;
            var count = WrapCells(Clean(opt.Description), contentCells, contentCells, cap).Count;
            if (count > maxLines)
                maxLines = count;
            if (maxLines >= cap)
                return cap;
        }

        if (model.AllowOther)
        {
            var count = WrapCells(MultiSelectOtherDetail, contentCells, contentCells, cap).Count;
            if (count > maxLines)
                maxLines = count;
        }

        return Math.Min(maxLines, cap);
    }

    private static int DetailContentCells(int width) =>
        Math.Max(1, Math.Max(1, width - 1) - DetailPrefixCells);

    /// <summary>Builds the prominent double-bordered amber Spectre <see cref="Panel"/> for a question.</summary>
    public static Panel BuildQuestionPanel(UserQuestionRequest request)
    {
        var titlePart = string.IsNullOrWhiteSpace(request.Title)
            ? string.Empty
            : $"  [bold white]{Markup.Escape(request.Title)}[/]";
        var headerText = $" \u2753 [bold yellow]Question[/]{titlePart}  [dim]· {Markup.Escape(request.KindDisplayBadge)}[/] ";

        var body = MarkdownRenderer.ToRenderable(request.Question);
        return new Panel(body)
        {
            Header = new PanelHeader(headerText, Justify.Left),
            Border = BoxBorder.Double,
            BorderStyle = new Style(Color.Yellow),
            Padding = new Padding(1, 0),
            Expand = true,
        };
    }

    // ── confirm ─────────────────────────────────────────────────────────────

    public static IReadOnlyList<string> RenderConfirm(
        ConfirmPromptModel model,
        int width,
        ColorSystem colorSystem = ColorSystem.Standard)
    {
        var p = Palette.For(colorSystem);
        var buttonSpans = new List<Span> { new("  ") };
        for (var i = 0; i < model.Buttons.Count; i++)
        {
            if (i > 0)
                buttonSpans.Add(new("   "));

            var btn = model.Buttons[i];
            var focused = i == model.FocusIndex;
            var label = btn switch
            {
                ConfirmButton.Yes => "Yes",
                ConfirmButton.No => "No",
                _ => "Cancel",
            };

            if (focused)
            {
                buttonSpans.Add(new("❯ ", p.BoldAccent));
                var pillStyle = p.HasBar
                    ? p.SelectBg + p.BarBoldText
                    : Reverse + Bold;
                buttonSpans.Add(new($"[ {label} ]", pillStyle));
            }
            else
            {
                buttonSpans.Add(new("  "));
                buttonSpans.Add(new($"[ {label} ]", p.DimText));
            }
        }

        var shortcuts = model.AllowCancel
            ? "←→/Tab switch · y/n/c shortcut · Enter confirm · Esc cancel"
            : "←→/Tab switch · y/n shortcut · Enter confirm";

        return
        [
            Fit(buttonSpans, width),
            Fit([new("  " + shortcuts, p.DimText)], width),
        ];
    }

    // ── single_select ───────────────────────────────────────────────────────

    public static IReadOnlyList<string> RenderSingleSelect(
        SingleSelectPromptModel model,
        int width,
        int windowRows,
        ColorSystem colorSystem = ColorSystem.Standard,
        int? detailRows = null)
    {
        var p = Palette.For(colorSystem);
        var resolvedDetailRows = Math.Max(1, detailRows ?? ComputeSingleSelectDetailRows(model, width, windowRows));
        var totalRows = SingleSelectRegionRows(windowRows, resolvedDetailRows);
        if (model.IsOtherMode)
            return RenderOtherSubView(model.OtherBuffer, model.Notice, width, totalRows, p);

        model.EnsureVisible(windowRows);
        var lines = new List<string>(totalRows);
        var showNumbers = model.RowCount <= 9;

        for (var i = 0; i < windowRows; i++)
        {
            var idx = model.Top + i;
            if (idx >= model.RowCount)
            {
                lines.Add(string.Empty);
                continue;
            }

            var focused = idx == model.Cursor;
            var spans = new List<Span>();
            var numPrefix = showNumbers ? $"{idx + 1}. " : string.Empty;

            if (model.IsOtherRow(idx))
            {
                spans.Add(new(focused ? "  ❯ " : "    ", focused ? (p.HasBar ? p.BarAccent : p.BoldAccent) : string.Empty));
                if (numPrefix.Length > 0)
                    spans.Add(new(numPrefix, focused ? (p.HasBar ? p.BarDim : p.DimText) : p.DimText));
                spans.Add(new("Other…", focused ? (p.HasBar ? p.BarBoldText : Bold) : p.DimText));
                spans.Add(new("  (type a custom answer)", focused ? (p.HasBar ? p.BarDim : p.DimText) : p.DimText));
            }
            else
            {
                var opt = model.Options[idx];
                spans.Add(new(focused ? "  ❯ " : "    ", focused ? (p.HasBar ? p.BarAccent : p.BoldAccent) : string.Empty));
                if (numPrefix.Length > 0)
                    spans.Add(new(numPrefix, focused ? (p.HasBar ? p.BarDim : p.DimText) : p.DimText));
                spans.Add(new(Clean(opt.Label), focused ? (p.HasBar ? p.BarBoldText : Bold) : string.Empty));
                if (opt.Recommended)
                    spans.Add(new("  (recommended)", focused ? (p.HasBar ? p.BarGood : p.Good) : p.Good));
            }

            lines.Add(Fit(spans, width, highlight: focused, barBg: focused ? p.SelectBg : null));
        }

        // Wrapped detail / scroll / notice rows
        AppendSingleSelectDetailRows(lines, model, width, windowRows, resolvedDetailRows, p);

        // Hint row
        var numHint = showNumbers ? $" · 1-{model.RowCount} jump" : string.Empty;
        var cancelHint = model.AllowCancel ? " · Esc cancel" : string.Empty;
        lines.Add(Fit([new($"  ↑↓ move{numHint} · Enter select{cancelHint}", p.DimText)], width));
        return lines;
    }

    private static void AppendSingleSelectDetailRows(
        List<string> lines,
        SingleSelectPromptModel model,
        int width,
        int windowRows,
        int detailRows,
        Palette p)
    {
        if (!string.IsNullOrEmpty(model.Notice))
        {
            lines.Add(Fit([new("  " + Clean(model.Notice), p.BoldWarn)], width));
            for (var i = 1; i < detailRows; i++)
                lines.Add(string.Empty);
            return;
        }

        var detail = model.IsOnOtherRow
            ? SingleSelectOtherDetail
            : model.HighlightedOption?.Description;
        var scrollInfo = model.RowCount > windowRows
            ? $"[{model.Cursor + 1}/{model.RowCount}] "
            : string.Empty;

        if (string.IsNullOrWhiteSpace(detail))
        {
            lines.Add(scrollInfo.Length > 0
                ? Fit([new("  " + scrollInfo.TrimEnd(), p.DimText)], width)
                : string.Empty);
            for (var i = 1; i < detailRows; i++)
                lines.Add(string.Empty);
            return;
        }

        var contentCells = DetailContentCells(width);
        var firstLineCells = Math.Max(1, contentCells - ToolDisplayFormatters.CellWidth(scrollInfo));
        var wrapped = WrapCells(Clean(detail), firstLineCells, contentCells, detailRows);

        for (var i = 0; i < detailRows; i++)
        {
            if (i >= wrapped.Count)
            {
                lines.Add(string.Empty);
                continue;
            }

            if (i == 0 && scrollInfo.Length > 0)
            {
                lines.Add(Fit(
                [
                    new(DetailPrefix, p.Accent),
                    new(scrollInfo, p.DimText),
                    new(wrapped[i], p.DimText),
                ], width));
            }
            else
            {
                lines.Add(Fit(
                [
                    new(DetailPrefix, p.Accent),
                    new(wrapped[i], p.DimText),
                ], width));
            }
        }
    }

    // ── multi_select ────────────────────────────────────────────────────────

    public static IReadOnlyList<string> RenderMultiSelect(
        MultiSelectPromptModel model,
        int width,
        int windowRows,
        ColorSystem colorSystem = ColorSystem.Standard,
        int? detailRows = null)
    {
        var p = Palette.For(colorSystem);
        var resolvedDetailRows = Math.Max(0, detailRows ?? ComputeMultiSelectDetailRows(model, width));
        var totalRows = MultiSelectRegionRows(windowRows, resolvedDetailRows);
        if (model.IsOtherMode)
            return RenderOtherSubView(model.OtherBuffer, model.Notice, width, totalRows, p);

        model.EnsureVisible(windowRows);
        var lines = new List<string>(totalRows);
        var showNumbers = model.RowCount <= 9;

        for (var i = 0; i < windowRows; i++)
        {
            var idx = model.Top + i;
            if (idx >= model.RowCount)
            {
                lines.Add(string.Empty);
                continue;
            }

            var focused = idx == model.Cursor;
            var isChecked = model.IsChecked(idx);
            var spans = new List<Span>();
            var numPrefix = showNumbers ? $"{idx + 1}. " : string.Empty;

            spans.Add(new(focused ? "  ❯ " : "    ", focused ? (p.HasBar ? p.BarAccent : p.BoldAccent) : string.Empty));
            spans.Add(new(
                isChecked ? "[✓] " : "[ ] ",
                isChecked
                    ? (focused ? (p.HasBar ? p.BarGood : p.BoldGood) : p.Good)
                    : (focused ? (p.HasBar ? p.BarDim : p.DimText) : p.DimText)));
            if (numPrefix.Length > 0)
                spans.Add(new(numPrefix, focused ? (p.HasBar ? p.BarDim : p.DimText) : p.DimText));

            if (model.IsOtherRow(idx))
            {
                if (isChecked && !string.IsNullOrEmpty(model.OtherText))
                {
                    spans.Add(new("Other: ", focused ? (p.HasBar ? p.BarBoldText : Bold) : string.Empty));
                    spans.Add(new(Clean(model.OtherText), focused ? (p.HasBar ? p.BarText : string.Empty) : p.Accent));
                }
                else
                {
                    spans.Add(new("Other…", focused ? (p.HasBar ? p.BarBoldText : Bold) : p.DimText));
                    spans.Add(new("  (type a custom answer)", focused ? (p.HasBar ? p.BarDim : p.DimText) : p.DimText));
                }
            }
            else
            {
                var opt = model.Options[idx];
                spans.Add(new(Clean(opt.Label), focused ? (p.HasBar ? p.BarBoldText : Bold) : string.Empty));
                if (opt.Recommended)
                    spans.Add(new("  (recommended)", focused ? (p.HasBar ? p.BarGood : p.Good) : p.Good));
            }

            lines.Add(Fit(spans, width, highlight: focused, barBg: focused ? p.SelectBg : null));
        }

        // Wrapped option description rows (when reserved)
        AppendMultiSelectDetailRows(lines, model, width, resolvedDetailRows, p);

        // Status / validation notice row
        lines.Add(RenderMultiSelectStatusRow(model, width, windowRows, p));

        // Hint row
        var cancelHint = model.AllowCancel ? " · Esc cancel" : string.Empty;
        lines.Add(Fit([new($"  ↑↓ move · Space toggle · a all/none · Enter confirm{cancelHint}", p.DimText)], width));
        return lines;
    }

    private static void AppendMultiSelectDetailRows(
        List<string> lines,
        MultiSelectPromptModel model,
        int width,
        int detailRows,
        Palette p)
    {
        if (detailRows <= 0)
            return;

        var detail = model.IsOnOtherRow
            ? MultiSelectOtherDetail
            : model.HighlightedOption?.Description;

        if (string.IsNullOrWhiteSpace(detail))
        {
            for (var i = 0; i < detailRows; i++)
                lines.Add(string.Empty);
            return;
        }

        var contentCells = DetailContentCells(width);
        var wrapped = WrapCells(Clean(detail), contentCells, contentCells, detailRows);
        for (var i = 0; i < detailRows; i++)
        {
            if (i >= wrapped.Count)
            {
                lines.Add(string.Empty);
                continue;
            }

            lines.Add(Fit(
            [
                new(DetailPrefix, p.Accent),
                new(wrapped[i], p.DimText),
            ], width));
        }
    }

    private static string RenderMultiSelectStatusRow(
        MultiSelectPromptModel model,
        int width,
        int windowRows,
        Palette p)
    {
        if (!string.IsNullOrEmpty(model.Notice))
            return Fit([new("  " + Clean(model.Notice), p.BoldWarn)], width);

        var constraint = (model.MinSelections, model.MaxSelections) switch
        {
            (> 0, { } max) when model.MinSelections == max => $" (choose {max})",
            (> 0, { } max) => $" ({model.MinSelections}–{max})",
            (> 0, null) => $" (min {model.MinSelections})",
            (0, { } max) => $" (max {max})",
            _ => string.Empty,
        };
        var scrollInfo = model.RowCount > windowRows ? $" [{model.Cursor + 1}/{model.RowCount}]" : string.Empty;
        return Fit([new($"  Selected: {model.SelectedCount}{constraint}{scrollInfo}", p.DimText)], width);
    }

    // ── Other… inline sub-view (shared by single_select & multi_select) ─────

    private static IReadOnlyList<string> RenderOtherSubView(
        ReplInputBuffer buffer,
        string? notice,
        int width,
        int totalRows,
        Palette p)
    {
        var lines = new List<string>(totalRows)
        {
            Fit([new("  Other (custom answer):", p.BoldAccent)], width),
            RenderSingleLineBufferRow(buffer, width, p),
        };

        var fillerCount = Math.Max(0, totalRows - 4);
        for (var i = 0; i < fillerCount; i++)
            lines.Add(string.Empty);

        lines.Add(string.IsNullOrEmpty(notice)
            ? Fit([new("  Type your answer and press Enter.", p.DimText)], width)
            : Fit([new("  " + Clean(notice), p.BoldWarn)], width));
        lines.Add(Fit([new("  Enter confirm · Esc back", p.DimText)], width));
        return lines;
    }

    // ── text ────────────────────────────────────────────────────────────────

    public static IReadOnlyList<string> RenderText(
        TextPromptModel model,
        int width,
        ColorSystem colorSystem = ColorSystem.Standard,
        bool externalEditorAvailable = false)
    {
        var p = Palette.For(colorSystem);
        var lines = new List<string>(TextRegionRows(model.Multiline));

        if (!model.Multiline)
        {
            lines.Add(RenderSingleLineBufferRow(model.Buffer, width, p));
        }
        else
        {
            foreach (var row in RenderMultilineBufferRows(model.Buffer, width, MultilineTextViewportRows, p))
                lines.Add(row);
        }

        // Notice / status row
        if (!string.IsNullOrEmpty(model.Notice))
        {
            lines.Add(Fit([new("  " + Clean(model.Notice), p.BoldWarn)], width));
        }
        else if (model.Buffer.IsEmpty)
        {
            lines.Add(Fit([new(model.AllowEmpty ? "  (optional — press Enter to leave blank)" : "  Type your response…", p.DimText)], width));
        }
        else
        {
            var expanded = model.Buffer.Expand();
            var lineCount = expanded.Count(c => c == '\n') + 1;
            var stats = model.Multiline && lineCount > 1
                ? $"  {lineCount} lines · {expanded.Length:n0} chars"
                : $"  {expanded.Length:n0} chars";
            lines.Add(Fit([new(stats, p.DimText)], width));
        }

        // Hint row
        var parts = new List<string> { "Enter submit" };
        if (model.Multiline)
            parts.Add("Shift+Enter/Ctrl+J newline");
        if (externalEditorAvailable)
            parts.Add("Ctrl+E editor");
        if (model.AllowCancel)
            parts.Add("Esc cancel");
        lines.Add(Fit([new("  " + string.Join(" · ", parts), p.DimText)], width));
        return lines;
    }

    private static string RenderSingleLineBufferRow(ReplInputBuffer buffer, int width, Palette p)
    {
        var display = buffer.BuildDisplay();
        var cleanText = Clean(display.Text);
        var cursorOffset = Math.Clamp(display.CursorOffset, 0, cleanText.Length);

        var maxTextCells = Math.Max(8, width - 6);
        var slice = SliceAroundCursor(cleanText, cursorOffset, maxTextCells, out var localCursor);

        var spans = new List<Span>
        {
            new("  ❯ ", p.InputPrompt),
        };
        AppendTextWithCaret(spans, slice, localCursor, p.InputText);
        return Fit(spans, width, barBg: p.HasBar ? p.InputBg : null);
    }

    private static IReadOnlyList<string> RenderMultilineBufferRows(
        ReplInputBuffer buffer,
        int width,
        int viewportRows,
        Palette p)
    {
        var display = buffer.BuildDisplay();
        var rawLines = display.Text.Split('\n');

        // Locate which logical line and column hold the cursor.
        var cursorLine = 0;
        var cursorCol = 0;
        var remaining = Math.Clamp(display.CursorOffset, 0, display.Text.Length);
        for (var i = 0; i < rawLines.Length; i++)
        {
            if (remaining <= rawLines[i].Length)
            {
                cursorLine = i;
                cursorCol = remaining;
                break;
            }
            remaining -= rawLines[i].Length + 1;
            cursorLine = i;
            cursorCol = rawLines[i].Length;
        }

        var topLine = Math.Max(0, cursorLine - viewportRows + 1);
        var maxTextCells = Math.Max(8, width - 6);
        var result = new List<string>(viewportRows);

        for (var row = 0; row < viewportRows; row++)
        {
            var lineIdx = topLine + row;
            if (lineIdx >= rawLines.Length)
            {
                result.Add(Fit([new("    ", p.DimText)], width, barBg: p.HasBar ? p.InputBg : null));
                continue;
            }

            var prefix = lineIdx == 0 ? "  ❯ " : "  · ";
            var cleanLine = Clean(rawLines[lineIdx]);
            var spans = new List<Span> { new(prefix, lineIdx == 0 ? p.InputPrompt : p.DimText) };

            if (lineIdx == cursorLine)
            {
                var clampedCol = Math.Clamp(cursorCol, 0, cleanLine.Length);
                var slice = SliceAroundCursor(cleanLine, clampedCol, maxTextCells, out var localCursor);
                AppendTextWithCaret(spans, slice, localCursor, p.InputText);
            }
            else
            {
                spans.Add(new(cleanLine, p.InputText));
            }

            result.Add(Fit(spans, width, barBg: p.HasBar ? p.InputBg : null));
        }

        return result;
    }

    private static void AppendTextWithCaret(List<Span> spans, string text, int cursorOffset, string textStyle)
    {
        var before = cursorOffset > 0 ? text[..cursorOffset] : string.Empty;
        if (before.Length > 0)
            spans.Add(new(before, textStyle));

        if (cursorOffset < text.Length)
        {
            var at = StringInfo.GetNextTextElement(text, cursorOffset);
            var afterIndex = cursorOffset + at.Length;
            spans.Add(new(at, Reverse));
            if (afterIndex < text.Length)
                spans.Add(new(text[afterIndex..], textStyle));
        }
        else
        {
            spans.Add(new("▏", Bold));
        }
    }

    private static string SliceAroundCursor(string text, int cursorOffset, int maxCells, out int localCursor)
    {
        if (ToolDisplayFormatters.CellWidth(text) + 1 <= maxCells)
        {
            localCursor = cursorOffset;
            return text;
        }

        // Scroll left edge forward until the text from start..cursorOffset fits within ~75% of budget.
        var targetBefore = Math.Max(4, maxCells - 6);
        var start = 0;
        var beforeText = text[..cursorOffset];
        while (start < beforeText.Length && ToolDisplayFormatters.CellWidth(beforeText[start..]) > targetBefore)
        {
            var next = StringInfo.GetNextTextElement(beforeText, start);
            start += next.Length;
        }

        var prefix = start > 0 ? "…" : string.Empty;
        var tail = text[start..];
        localCursor = prefix.Length + (cursorOffset - start);
        return prefix + tail;
    }

    // ── cell-width fitting & sanitization ───────────────────────────────────

    /// <summary>Strips ANSI escapes and control characters from any text before writing raw ANSI.</summary>
    internal static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var stripped = QuestionRequestValidator.StripAnsiEscapes(text);
        var sb = new StringBuilder(stripped.Length);
        foreach (var ch in stripped)
            sb.Append(char.IsControl(ch) ? ' ' : ch);
        return sb.ToString();
    }

    private static string Fit(
        IReadOnlyList<Span> spans,
        int width,
        bool highlight = false,
        string? barBg = null)
    {
        // Leave one spare column so no terminal triggers auto-wrap on the last cell.
        var budget = Math.Max(1, width - 1);
        var useBar = !string.IsNullOrEmpty(barBg);
        var sb = new StringBuilder(width + 32);

        if (useBar)
            sb.Append(barBg);
        else if (highlight)
            sb.Append(Reverse);

        var used = 0;
        foreach (var span in spans)
        {
            if (used >= budget)
                break;
            if (string.IsNullOrEmpty(span.Text))
                continue;

            var remaining = budget - used;
            var clipped = ClipCells(span.Text, remaining, out var added);
            if (added == 0)
                continue;

            if (!string.IsNullOrEmpty(span.Style))
                sb.Append(span.Style);
            sb.Append(clipped);
            if (!string.IsNullOrEmpty(span.Style))
            {
                sb.Append(Reset);
                if (useBar)
                    sb.Append(barBg);
                else if (highlight)
                    sb.Append(Reverse);
            }
            used += added;
        }

        if (useBar)
        {
            if (used < budget)
                sb.Append(' ', budget - used);
            sb.Append(Reset);
        }
        else if (highlight)
        {
            sb.Append(Reset);
        }

        sb.Append(EraseToEndOfLine);
        return sb.ToString();
    }

    /// <summary>
    /// Wraps sanitized single-line text onto lines bounded by terminal cell width.
    /// Splits at word boundaries where possible, falls back to grapheme-safe breaks for
    /// oversized tokens, and truncates the final line with an ellipsis only when
    /// <paramref name="maxLines"/> is reached with text still remaining.
    /// </summary>
    internal static IReadOnlyList<string> WrapCells(
        string text,
        int firstLineMaxCells,
        int continuationMaxCells,
        int maxLines = int.MaxValue)
    {
        if (maxLines <= 0 || string.IsNullOrWhiteSpace(text))
            return Array.Empty<string>();

        var firstCap = Math.Max(1, firstLineMaxCells);
        var nextCap = Math.Max(1, continuationMaxCells);
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return Array.Empty<string>();

        var lines = new List<string>();
        var index = 0;
        string? pending = null;

        while ((pending is not null || index < words.Length) && lines.Count < maxLines)
        {
            var cap = lines.Count == 0 ? firstCap : nextCap;

            if (lines.Count == maxLines - 1)
            {
                var sbRem = new StringBuilder();
                if (pending is not null)
                    sbRem.Append(pending);
                for (var i = index; i < words.Length; i++)
                {
                    if (sbRem.Length > 0)
                        sbRem.Append(' ');
                    sbRem.Append(words[i]);
                }
                lines.Add(ClipCells(sbRem.ToString(), cap, out _));
                break;
            }

            var sb = new StringBuilder();
            var used = 0;

            while (pending is not null || index < words.Length)
            {
                var word = pending ?? words[index];
                var wordWidth = ToolDisplayFormatters.CellWidth(word);
                var sepWidth = used > 0 ? 1 : 0;

                if (used + sepWidth + wordWidth <= cap)
                {
                    if (sepWidth > 0)
                    {
                        sb.Append(' ');
                        used += 1;
                    }
                    sb.Append(word);
                    used += wordWidth;
                    if (pending is not null)
                        pending = null;
                    else
                        index++;
                    continue;
                }

                if (used > 0)
                    break;

                var (head, tail) = SplitWordByCells(word, cap);
                sb.Append(head);
                if (pending is null)
                    index++;
                pending = tail.Length > 0 ? tail : null;
                break;
            }

            lines.Add(sb.ToString());
        }

        return lines;
    }

    private static (string Head, string Tail) SplitWordByCells(string word, int maxCells)
    {
        var sb = new StringBuilder(word.Length);
        var enumerator = StringInfo.GetTextElementEnumerator(word);
        var used = 0;
        var endOffset = 0;
        while (enumerator.MoveNext())
        {
            var el = enumerator.GetTextElement();
            var w = ToolDisplayFormatters.CellWidth(el);
            if (endOffset > 0 && used + w > maxCells)
                break;
            sb.Append(el);
            used += w;
            endOffset += el.Length;
            if (used >= maxCells)
                break;
        }
        return (sb.ToString(), endOffset < word.Length ? word[endOffset..] : string.Empty);
    }

    private static string ClipCells(string text, int maxCells, out int usedCells)
    {
        usedCells = 0;
        if (maxCells <= 0 || text.Length == 0)
            return string.Empty;

        var total = ToolDisplayFormatters.CellWidth(text);
        if (total <= maxCells)
        {
            usedCells = total;
            return text;
        }

        if (maxCells == 1)
        {
            usedCells = 1;
            return "…";
        }

        var sb = new StringBuilder(text.Length);
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        var limit = maxCells - 1;
        while (enumerator.MoveNext())
        {
            var el = enumerator.GetTextElement();
            var w = ToolDisplayFormatters.CellWidth(el);
            if (usedCells + w > limit)
                break;
            sb.Append(el);
            usedCells += w;
        }
        sb.Append('…');
        usedCells += 1;
        return sb.ToString();
    }
}
