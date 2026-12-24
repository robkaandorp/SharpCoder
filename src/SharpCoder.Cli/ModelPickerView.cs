using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.Extensions.AI;
using SharpCoder.Providers;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Turns picker state into the exact lines of the picker region. Pure: no console, no I/O. Every line
/// is clipped by visible cell width (leaving one spare right-edge cell) across styled spans so a wide
/// character, narrow terminal, or ANSI color sequence can never split a code or wrap and break the
/// cursor protocol. Remote strings are sanitized here because the lines are written as raw ANSI.
/// </summary>
internal static class ModelPickerView
{
    /// <summary>Rows above and below the scrolling window: one header, one detail line, one hint line.</summary>
    public const int ChromeRows = 3;

    private const string Reset = "\u001b[0m";
    private const string Reverse = "\u001b[7m";
    private const string Bold = "\u001b[1m";
    private const string Dim = "\u001b[2m";
    private const string EraseToEndOfLine = "\u001b[0K";

    // Matching the CLI's inline status bar palette: dark slate header, deep cobalt selection highlight.
    internal const string TrueColorHeaderBg = "\u001b[48;2;24;34;48m";
    internal const string EightBitHeaderBg = "\u001b[48;5;236m";
    internal const string TrueColorSelectBg = "\u001b[48;2;25;53;86m";
    internal const string EightBitSelectBg = "\u001b[48;5;24m";

    private readonly record struct Span(string Text, string Style = "");

    private readonly record struct Palette(
        bool HasBar,
        string HeaderBg,
        string SelectBg,
        string Accent,
        string Good,
        string Warn,
        string Bad,
        string BoldAccent,
        string BoldGood,
        string BoldWarn,
        string BoldBad,
        string BarText,
        string BarBoldText,
        string BarHeaderDim,
        string BarSelectDim,
        string BarAccent,
        string BarBoldAccent,
        string BarGood,
        string BarBoldGood,
        string BarWarn,
        string BarBoldWarn,
        string BarBad)
    {
        public static Palette For(ColorSystem colors)
        {
            if (colors == ColorSystem.NoColors)
            {
                return new Palette(
                    HasBar: false,
                    HeaderBg: string.Empty,
                    SelectBg: string.Empty,
                    Accent: string.Empty,
                    Good: string.Empty,
                    Warn: string.Empty,
                    Bad: string.Empty,
                    BoldAccent: Bold,
                    BoldGood: Bold,
                    BoldWarn: Bold,
                    BoldBad: Bold,
                    BarText: string.Empty,
                    BarBoldText: Bold,
                    BarHeaderDim: Dim,
                    BarSelectDim: Dim,
                    BarAccent: string.Empty,
                    BarBoldAccent: Bold,
                    BarGood: string.Empty,
                    BarBoldGood: Bold,
                    BarWarn: string.Empty,
                    BarBoldWarn: Bold,
                    BarBad: string.Empty);
            }

            // Standard SGR codes here match TerminalStatusWriter.NormalizeAnsi so 8-bit/truecolor
            // consoles map them to the same 256-color palette as the rest of the CLI.
            const string cyan = "\u001b[96m";
            const string green = "\u001b[32m";
            const string yellow = "\u001b[93m";
            const string red = "\u001b[91m";

            var hasBar = colors is ColorSystem.EightBit or ColorSystem.TrueColor;
            var headerBg = colors == ColorSystem.TrueColor
                ? TrueColorHeaderBg
                : colors == ColorSystem.EightBit ? EightBitHeaderBg : string.Empty;
            var selectBg = colors == ColorSystem.TrueColor
                ? TrueColorSelectBg
                : colors == ColorSystem.EightBit ? EightBitSelectBg : string.Empty;

            return new Palette(
                HasBar: hasBar,
                HeaderBg: headerBg,
                SelectBg: selectBg,
                Accent: cyan,
                Good: green,
                Warn: yellow,
                Bad: red,
                BoldAccent: Bold + cyan,
                BoldGood: Bold + green,
                BoldWarn: Bold + yellow,
                BoldBad: Bold + red,
                BarText: hasBar ? "\u001b[38;5;15m" : string.Empty,
                BarBoldText: hasBar ? Bold + "\u001b[38;5;15m" : Bold,
                BarHeaderDim: hasBar ? "\u001b[38;5;244m" : Dim,
                BarSelectDim: hasBar ? "\u001b[38;5;250m" : Dim,
                BarAccent: hasBar ? "\u001b[38;5;14m" : cyan,
                BarBoldAccent: hasBar ? Bold + "\u001b[38;5;14m" : Bold + cyan,
                BarGood: hasBar ? "\u001b[38;5;10m" : green,
                BarBoldGood: hasBar ? Bold + "\u001b[38;5;10m" : Bold + green,
                BarWarn: hasBar ? "\u001b[38;5;11m" : yellow,
                BarBoldWarn: hasBar ? Bold + "\u001b[38;5;11m" : Bold + yellow,
                BarBad: hasBar ? "\u001b[38;5;9m" : red);
        }
    }

    /// <summary>The picker region height for a window of <paramref name="windowRows"/> rows.</summary>
    public static int RegionRows(int windowRows) => windowRows + ChromeRows;

    /// <summary>Renders the provider/model tree step.</summary>
    /// <param name="status">Replaces the detail line while something is loading; <see langword="null"/> otherwise.</param>
    public static IReadOnlyList<string> RenderTree(
        ModelPickerModel model,
        string currentModel,
        string currentReasoning,
        int width,
        int windowRows,
        string? status = null,
        ColorSystem colorSystem = ColorSystem.Standard)
    {
        var p = Palette.For(colorSystem);
        model.EnsureVisible(windowRows);
        var lines = new List<string>(RegionRows(windowRows))
        {
            Header(model, currentModel, currentReasoning, width, p),
        };

        var visible = model.Visible;
        if (visible.All(n => n.Kind == PickerNodeKind.Error))
        {
            // Failed providers stay visible so the user knows a list is missing, but they are not matches.
            var emptySpans = model.Filter.Length > 0
                ? new Span[]
                {
                    new("  no model matches '", Dim),
                    new(ModelListFormatter.Clean(model.Filter), p.Warn),
                    new("'", Dim),
                }
                : [new Span("  no models", Dim)];
            lines.Add(RenderLine(emptySpans, width, Dim));
        }

        for (var i = model.Top; i < visible.Count && lines.Count < 1 + windowRows; i++)
            lines.Add(TreeRow(visible[i], i == model.Cursor, width, p));

        PadTo(lines, 1 + windowRows);
        lines.Add(status is not null
            ? RenderLine([new Span(status, p.Accent)], width, Dim)
            : RenderLine(DetailSpans(model.Current, p), width, Dim));
        lines.Add(RenderLine(TreeHintSpans(width, p), width, Dim));
        return lines;
    }

    /// <summary>Renders the reasoning step.</summary>
    public static IReadOnlyList<string> RenderReasoning(
        ReasoningStepModel step,
        string currentReasoning,
        int width,
        int windowRows,
        ColorSystem colorSystem = ColorSystem.Standard)
    {
        var p = Palette.For(colorSystem);
        var headerDim = p.HasBar ? p.BarHeaderDim : Dim;
        var reasoningValueStyle = string.Equals(currentReasoning, "provider default", StringComparison.OrdinalIgnoreCase)
            ? headerDim
            : p.BarAccent;
        var headerSpans = new Span[]
        {
            new($"{ModelListFormatter.Clean(step.Provider)}/{ModelListFormatter.Clean(step.Model.Id)}", p.BarBoldAccent),
            new(" — ", headerDim),
            new("reasoning", p.BarText),
            new(" (current: ", headerDim),
            new(ModelListFormatter.Clean(currentReasoning), reasoningValueStyle),
            new(")", headerDim),
        };

        var lines = new List<string>(RegionRows(windowRows))
        {
            p.HasBar
                ? RenderBarLine(headerSpans, width, p.HeaderBg, p.BarText, p.BarHeaderDim)
                : RenderLine(headerSpans, width, Dim),
        };

        for (var i = 0; i < step.Rows.Count && lines.Count < 1 + windowRows; i++)
            lines.Add(ReasoningRow(step.Rows[i], i == step.Cursor, step.Current, width, p));

        PadTo(lines, 1 + windowRows);
        var selectedVerdict = ReasoningStepModel.Verdict(step.Selected);
        lines.Add(RenderLine(
            [
                new Span(step.Selected.Label, p.Accent),
                new Span(" — ", Dim),
                new Span(selectedVerdict, VerdictStyle(step.Selected, onBar: false, p)),
            ],
            width,
            Dim));
        lines.Add(RenderLine(ReasoningHintSpans(width, p), width, Dim));
        return lines;
    }

    // ------------------------------------------------------------------ pieces

    private static string Header(ModelPickerModel model, string currentModel, string currentReasoning, int width, Palette p)
    {
        var budget = Math.Max(1, width - 1);
        var dim = p.HasBar ? p.BarHeaderDim : Dim;
        var filterText = ModelListFormatter.Clean(model.Filter);
        var filterStyle = filterText.Length > 0 ? p.BarBoldWarn : p.BarWarn;
        var reasoningStyle = string.Equals(currentReasoning, "provider default", StringComparison.OrdinalIgnoreCase)
            ? dim
            : p.BarText;

        var rightPlain = $"filter: {filterText}_" + (model.ShowAll ? "  [all]" : string.Empty);
        var rightCells = ToolDisplayFormatters.CellWidth(rightPlain);
        Span[] rightSpans;
        if (rightCells <= budget / 2)
        {
            rightSpans = model.ShowAll
                ? [new("filter: ", dim), new(filterText + "_", filterStyle), new("  ", dim), new("[all]", p.BarBoldWarn)]
                : [new("filter: ", dim), new(filterText + "_", filterStyle)];
        }
        else
        {
            // A long filter keeps its tail, so what the user just typed stays visible.
            var tail = TailCells(rightPlain, Math.Max(1, budget / 2 - 1));
            rightCells = 1 + ToolDisplayFormatters.CellWidth(tail);
            const string allSuffix = "  [all]";
            if (model.ShowAll && tail.EndsWith(allSuffix, StringComparison.Ordinal))
            {
                rightSpans =
                [
                    new("…", dim),
                    new(tail[..^allSuffix.Length], filterStyle),
                    new("  ", dim),
                    new("[all]", p.BarBoldWarn),
                ];
            }
            else
            {
                rightSpans = [new("…", dim), new(tail, filterStyle)];
            }
        }

        var leftSpans = new Span[]
        {
            new("model: ", dim),
            new(ModelListFormatter.Clean(currentModel), p.BarBoldAccent),
            new(" · reasoning: ", dim),
            new(ModelListFormatter.Clean(currentReasoning), reasoningStyle),
        };
        var (clippedLeft, leftCells) = ClipSpans(leftSpans, Math.Max(1, budget - rightCells - 2), dim);
        var gap = Math.Max(1, budget - leftCells - rightCells);

        var combined = new List<Span>(clippedLeft.Count + 1 + rightSpans.Length);
        combined.AddRange(clippedLeft);
        combined.Add(new Span(new string(' ', gap), string.Empty));
        combined.AddRange(rightSpans);

        return p.HasBar
            ? FormatSpans(combined, p.HeaderBg, p.BarText)
            : FormatSpans(combined, barBackground: null, string.Empty);
    }

    private static string TreeRow(PickerNode node, bool selected, int width, Palette p)
    {
        var marker = selected ? "▶ " : "  ";
        if (selected && !p.HasBar)
            return Style(Fit(PlainTreeRow(node, marker), width), Reverse);

        var onBar = selected && p.HasBar;
        var dim = onBar ? p.BarSelectDim : Dim;
        var accent = onBar ? p.BarAccent : p.Accent;
        var boldAccent = onBar ? p.BarBoldAccent : p.BoldAccent;
        var good = onBar ? p.BarGood : p.Good;
        var boldGood = onBar ? p.BarBoldGood : p.BoldGood;
        var warn = onBar ? p.BarWarn : p.Warn;
        var bad = onBar ? p.BarBad : p.Bad;
        var boldBad = onBar ? Bold + p.BarBad : p.BoldBad;
        var text = onBar ? p.BarBoldText : string.Empty;

        var spans = new List<Span>(8);
        spans.Add(new Span(marker, selected ? boldAccent : string.Empty));

        switch (node.Kind)
        {
            case PickerNodeKind.Provider:
                spans.Add(new Span(node.Expanded ? "▾" : "▸", node.Expanded ? boldAccent : accent));
                spans.Add(new Span(" " + ModelListFormatter.Clean(node.Provider), boldAccent));
                spans.Add(new Span(" — " + node.Text, dim));
                break;

            case PickerNodeKind.Vendor:
                spans.Add(new Span("  ", string.Empty));
                spans.Add(new Span(node.Expanded ? "▾" : "▸", node.Expanded || onBar ? accent : dim));
                spans.Add(new Span(" " + ModelListFormatter.Clean(node.Vendor), node.Expanded || onBar ? (onBar ? p.BarBoldText : Bold) : string.Empty));
                spans.Add(new Span(" — " + node.Text, dim));
                break;

            case PickerNodeKind.Error:
                spans.Add(new Span("  ! " + ModelListFormatter.Clean(node.Provider), boldBad));
                spans.Add(new Span(" — error: " + ModelListFormatter.Clean(node.Text), bad));
                break;

            default:
                var indent = node.Vendor is null ? "    " : "      ";
                var isLeftOut = node.Note is not null
                    && (node.Note.Contains("hidden", StringComparison.Ordinal)
                        || node.Note.Contains("no tools", StringComparison.Ordinal));
                var idStyle = node.Active
                    ? boldGood
                    : isLeftOut
                        ? dim
                        : text;
                spans.Add(new Span(indent, string.Empty));
                spans.Add(new Span(ModelListFormatter.Clean(node.Model!.Id), idStyle));
                AppendModelTags(spans, node, dim, good, warn);
                break;
        }

        return onBar
            ? RenderBarLine(spans, width, p.SelectBg, p.BarText, p.BarSelectDim)
            : RenderLine(spans, width, Dim);
    }

    private static void AppendModelTags(List<Span> spans, PickerNode node, string dim, string good, string warn)
    {
        if (!node.Active && node.Note is null)
            return;

        spans.Add(new Span("   ", string.Empty));
        var wroteTag = false;
        if (node.Active)
        {
            spans.Add(new Span("active", good));
            wroteTag = true;
        }

        if (node.Note is not null)
        {
            if (wroteTag)
                spans.Add(new Span(" · ", dim));

            var parts = node.Note.Split(", ", StringSplitOptions.None);
            for (var i = 0; i < parts.Length; i++)
            {
                if (i > 0)
                    spans.Add(new Span(", ", dim));
                var part = parts[i];
                var tagStyle = part is "preview" or "no tools" ? warn : dim;
                spans.Add(new Span(part, tagStyle));
            }
        }
    }

    private static string PlainTreeRow(PickerNode node, string marker) => node.Kind switch
    {
        PickerNodeKind.Provider => $"{marker}{(node.Expanded ? "▾" : "▸")} {ModelListFormatter.Clean(node.Provider)} — {node.Text}",
        PickerNodeKind.Vendor => $"{marker}  {(node.Expanded ? "▾" : "▸")} {ModelListFormatter.Clean(node.Vendor)} — {node.Text}",
        PickerNodeKind.Error => $"{marker}  ! {ModelListFormatter.Clean(node.Provider)} — error: {ModelListFormatter.Clean(node.Text)}",
        _ =>
            $"{marker}{(node.Vendor is null ? "    " : "      ")}{ModelListFormatter.Clean(node.Model!.Id)}" +
            (node.Active || node.Note is not null
                ? "   " + string.Join(" · ", new[] { node.Active ? "active" : null, node.Note }.Where(t => t is not null))
                : string.Empty),
    };

    private static string ReasoningRow(
        ReasoningStepModel.Row row, bool selected, ReasoningEffort? current, int width, Palette p)
    {
        var verdict = ReasoningStepModel.Verdict(row);
        var labelPadded = $"{row.Label,-11}";
        if (selected && !p.HasBar)
        {
            var plain = $"▶ {labelPadded} {verdict}".TrimEnd();
            return Style(Fit(plain, width), Reverse);
        }

        var onBar = selected && p.HasBar;
        var isCurrent = row.Level == current;
        var isUnsupported = row.Check?.Kind is ReasoningCheckKind.Unsupported or ReasoningCheckKind.NotSupported;
        var labelStyle = onBar
            ? (isCurrent ? (isUnsupported ? p.BarBoldWarn : p.BarBoldGood) : p.BarBoldText)
            : isCurrent
                ? (isUnsupported ? p.BoldWarn : p.BoldGood)
                : isUnsupported
                    ? Dim
                    : string.Empty;

        var spans = new List<Span>(4)
        {
            new(selected ? "▶ " : "  ", selected ? p.BarBoldAccent : string.Empty),
            new(verdict.Length > 0 ? labelPadded + " " : row.Label, labelStyle),
        };
        if (verdict.Length > 0)
            spans.Add(new Span(verdict, VerdictStyle(row, onBar, p)));

        return onBar
            ? RenderBarLine(spans, width, p.SelectBg, p.BarText, p.BarSelectDim)
            : RenderLine(spans, width, Dim);
    }

    private static string VerdictStyle(ReasoningStepModel.Row row, bool onBar, Palette p)
    {
        var dim = onBar ? p.BarSelectDim : Dim;
        if (row.Level is null || row.Check is null)
            return dim;

        return row.Check.Kind switch
        {
            ReasoningCheckKind.Supported => onBar ? p.BarGood : p.Good,
            ReasoningCheckKind.Unsupported or ReasoningCheckKind.NotSupported => onBar ? p.BarBad : p.Bad,
            ReasoningCheckKind.CollapsesToOn => onBar ? p.BarWarn : p.Warn,
            _ => dim,
        };
    }

    /// <summary>The one-line detail of the highlighted row.</summary>
    internal static string Detail(PickerNode? node)
    {
        var spans = DetailSpans(node, Palette.For(ColorSystem.NoColors));
        return string.Concat(spans.Select(s => s.Text));
    }

    private static List<Span> DetailSpans(PickerNode? node, Palette p)
    {
        var spans = new List<Span>();
        if (node is null)
            return spans;

        if (node.Kind == PickerNodeKind.Provider)
        {
            spans.Add(new Span(ModelListFormatter.Clean(node.Provider), p.Accent));
            spans.Add(new Span($" · {node.Text} · Enter or →/← to {(node.Expanded ? "collapse" : "expand")}", Dim));
            return spans;
        }

        if (node.Kind == PickerNodeKind.Vendor)
        {
            spans.Add(new Span(ModelListFormatter.Clean(node.Provider), p.Accent));
            spans.Add(new Span(" · ", Dim));
            spans.Add(new Span(ModelListFormatter.Clean(node.Vendor), string.Empty));
            spans.Add(new Span($" · {node.Text} · Enter or →/← to {(node.Expanded ? "collapse" : "expand")}", Dim));
            return spans;
        }

        if (node.Model is not { } m)
            return spans;

        spans.Add(new Span(ModelListFormatter.Clean(m.Id), p.Accent));
        if (!string.IsNullOrWhiteSpace(m.DisplayName) && !string.Equals(m.DisplayName, m.Id, StringComparison.OrdinalIgnoreCase))
        {
            spans.Add(new Span(" · ", Dim));
            spans.Add(new Span(ModelListFormatter.Clean(m.DisplayName), string.Empty));
        }

        if (m.ContextWindowTokens is { } c)
        {
            spans.Add(new Span(" · ctx ", Dim));
            spans.Add(new Span(ModelListFormatter.FormatTokens(c), string.Empty));
        }

        if (m.MaxPromptTokens is { } prompt)
        {
            spans.Add(new Span(" · prompt ", Dim));
            spans.Add(new Span(ModelListFormatter.FormatTokens(prompt), string.Empty));
        }

        var reasoning = ModelListFormatter.ReasoningCell(m);
        if (reasoning.Length > 0)
        {
            spans.Add(new Span(" · reasoning ", Dim));
            spans.Add(new Span(reasoning, reasoning == "—" ? Dim : p.Good));
        }

        var capabilities = ModelListFormatter.FormatCapabilities(m);
        if (capabilities.Count > 0)
        {
            spans.Add(new Span(" · " + string.Join(", ", capabilities), Dim));
        }

        return spans;
    }

    private static Span[] TreeHintSpans(int width, Palette p) => width >= 72
        ? [
            new("↑↓", p.Accent), new(" move  ", Dim),
            new("←→", p.Accent), new(" fold  ", Dim),
            new("type to filter  ", Dim),
            new("Tab", p.Accent), new(" hidden  ", Dim),
            new("Enter", p.Accent), new(" pick  ", Dim),
            new("Esc", p.Accent), new(" cancel", Dim),
        ]
        : [
            new("Enter", p.Accent), new(" pick · ", Dim),
            new("Esc", p.Accent), new(" cancel", Dim),
        ];

    private static Span[] ReasoningHintSpans(int width, Palette p) => width >= 56
        ? [
            new("↑↓", p.Accent), new(" move  ", Dim),
            new("Enter", p.Accent), new(" apply  ", Dim),
            new("Esc", p.Accent), new(" back", Dim),
        ]
        : [
            new("Enter", p.Accent), new(" apply · ", Dim),
            new("Esc", p.Accent), new(" back", Dim),
        ];

    // ------------------------------------------------------------------ helpers

    private static void PadTo(List<string> lines, int count)
    {
        while (lines.Count < count)
            lines.Add(string.Empty);
    }

    /// <summary>Clips to the cell width minus one spare right-edge cell.</summary>
    private static string Fit(string text, int width)
        => InlineStatusBarFormatter.ClipEnd(text, Math.Max(1, width - 1));

    private static string RenderLine(IReadOnlyList<Span> spans, int width, string ellipsisStyle)
    {
        var (clipped, _) = ClipSpans(spans, Math.Max(1, width - 1), ellipsisStyle);
        return FormatSpans(clipped, barBackground: null, string.Empty);
    }

    private static string RenderBarLine(
        IReadOnlyList<Span> spans, int width, string barBackground, string barDefaultFg, string ellipsisStyle)
    {
        var (clipped, _) = ClipSpans(spans, Math.Max(1, width - 1), ellipsisStyle);
        return FormatSpans(clipped, barBackground, barDefaultFg);
    }

    private static (IReadOnlyList<Span> Spans, int Cells) ClipSpans(
        IReadOnlyList<Span> spans, int maxCells, string ellipsisStyle)
    {
        if (maxCells <= 0)
            return ([], 0);

        var total = 0;
        for (var i = 0; i < spans.Count; i++)
            total += ToolDisplayFormatters.CellWidth(spans[i].Text);
        if (total <= maxCells)
            return (spans, total);

        if (maxCells == 1)
            return ([new Span("…", ellipsisStyle)], 1);

        var limit = maxCells - 1;
        var result = new List<Span>(spans.Count + 1);
        var used = 0;
        for (var i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            if (span.Text.Length == 0)
                continue;
            var w = ToolDisplayFormatters.CellWidth(span.Text);
            if (used + w <= limit)
            {
                result.Add(span);
                used += w;
                continue;
            }

            var piece = new StringBuilder();
            var elements = StringInfo.GetTextElementEnumerator(span.Text);
            while (elements.MoveNext())
            {
                var element = elements.GetTextElement();
                var ew = ToolDisplayFormatters.CellWidth(element);
                if (used + ew > limit)
                    break;
                piece.Append(element);
                used += ew;
            }

            if (piece.Length > 0)
                result.Add(new Span(piece.ToString(), span.Style));
            break;
        }

        result.Add(new Span("…", ellipsisStyle));
        return (result, used + 1);
    }

    private static string FormatSpans(IReadOnlyList<Span> spans, string? barBackground, string barDefaultFg)
    {
        if (barBackground is null)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < spans.Count; i++)
            {
                var s = spans[i];
                if (s.Text.Length == 0)
                    continue;
                if (s.Style.Length == 0)
                    sb.Append(s.Text);
                else
                    sb.Append(s.Style).Append(s.Text).Append(Reset);
            }

            return sb.ToString();
        }

        var bar = new StringBuilder();
        bar.Append(Reset).Append(barBackground);
        var currentStyle = string.Empty;
        for (var i = 0; i < spans.Count; i++)
        {
            var s = spans[i];
            if (s.Text.Length == 0)
                continue;
            var style = s.Style.Length == 0 ? barDefaultFg : s.Style;
            if (!string.Equals(style, currentStyle, StringComparison.Ordinal))
            {
                if (currentStyle.Length > 0)
                    bar.Append(Reset).Append(barBackground);
                bar.Append(style);
                currentStyle = style;
            }

            bar.Append(s.Text);
        }

        if (currentStyle.Length > 0)
            bar.Append(Reset).Append(barBackground);
        bar.Append(EraseToEndOfLine).Append(Reset);
        return bar.ToString();
    }

    private static string Style(string text, string sgr) => sgr.Length == 0 || text.Length == 0 ? text : sgr + text + Reset;

    private static string TailCells(string text, int cells)
    {
        var tail = text;
        while (tail.Length > 1 && ToolDisplayFormatters.CellWidth(tail) > cells)
            tail = tail[1..];
        return tail;
    }
}
