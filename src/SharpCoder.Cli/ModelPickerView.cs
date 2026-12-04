using System;
using System.Collections.Generic;
using System.Linq;
using SharpCoder.Providers;

namespace SharpCoder.Cli;

/// <summary>
/// Turns picker state into the exact lines of the picker region. Pure: no console, no I/O. Every line
/// is plain text clipped to the cell width minus one spare right-edge cell, then wrapped in a single
/// SGR style, so a wide character or a narrow terminal can never wrap and break the cursor protocol.
/// Remote strings are sanitized here because the lines are written as raw ANSI.
/// </summary>
internal static class ModelPickerView
{
    /// <summary>Rows above and below the scrolling window: one header, one detail line, one hint line.</summary>
    public const int ChromeRows = 3;

    private const string Reset = "\u001b[0m";
    private const string Reverse = "\u001b[7m";
    private const string Bold = "\u001b[1m";
    private const string Dim = "\u001b[2m";
    private const string Red = "\u001b[91m";

    /// <summary>The picker region height for a window of <paramref name="windowRows"/> rows.</summary>
    public static int RegionRows(int windowRows) => windowRows + ChromeRows;

    /// <summary>Renders the provider/model tree step.</summary>
    /// <param name="status">Replaces the detail line while something is loading; <see langword="null"/> otherwise.</param>
    public static IReadOnlyList<string> RenderTree(
        ModelPickerModel model, string currentModel, string currentReasoning, int width, int windowRows, string? status = null)
    {
        model.EnsureVisible(windowRows);
        var lines = new List<string>(RegionRows(windowRows)) { Header(model, currentModel, currentReasoning, width) };

        var visible = model.Visible;
        if (visible.All(n => n.Kind == PickerNodeKind.Error))
        {
            // Failed providers stay visible so the user knows a list is missing, but they are not matches.
            lines.Add(Style(Fit("  " + (model.Filter.Length > 0
                ? $"no model matches '{ModelListFormatter.Clean(model.Filter)}'"
                : "no models"), width), Dim));
        }

        for (var i = model.Top; i < visible.Count && lines.Count < 1 + windowRows; i++)
            lines.Add(TreeRow(visible[i], i == model.Cursor, width));

        PadTo(lines, 1 + windowRows);
        lines.Add(Style(Fit(status ?? Detail(model.Current), width), Dim));
        lines.Add(Style(Fit(width >= 72
            ? "↑↓ move  ←→ fold  type to filter  Tab hidden  Enter pick  Esc cancel"
            : "Enter pick · Esc cancel", width), Dim));
        return lines;
    }

    /// <summary>Renders the reasoning step.</summary>
    public static IReadOnlyList<string> RenderReasoning(
        ReasoningStepModel step, string currentReasoning, int width, int windowRows)
    {
        var lines = new List<string>(RegionRows(windowRows))
        {
            Fit($"{ModelListFormatter.Clean(step.Provider)}/{ModelListFormatter.Clean(step.Model.Id)} — reasoning (current: {currentReasoning})", width),
        };

        for (var i = 0; i < step.Rows.Count && lines.Count < 1 + windowRows; i++)
        {
            var row = step.Rows[i];
            var text = $"{(i == step.Cursor ? "▶ " : "  ")}{row.Label,-11} {ReasoningStepModel.Verdict(row)}".TrimEnd();
            lines.Add(Style(Fit(text, width), i == step.Cursor ? Reverse : string.Empty));
        }

        PadTo(lines, 1 + windowRows);
        lines.Add(Style(Fit($"{step.Selected.Label} — {ReasoningStepModel.Verdict(step.Selected)}", width), Dim));
        lines.Add(Style(Fit(width >= 56 ? "↑↓ move  Enter apply  Esc back" : "Enter apply · Esc back", width), Dim));
        return lines;
    }

    // ------------------------------------------------------------------ pieces

    private static string Header(ModelPickerModel model, string currentModel, string currentReasoning, int width)
    {
        var right = $"filter: {ModelListFormatter.Clean(model.Filter)}_" + (model.ShowAll ? "  [all]" : string.Empty);
        var budget = Math.Max(1, width - 1);
        var rightCells = ToolDisplayFormatters.CellWidth(right);
        if (rightCells > budget / 2)
        {
            // A long filter keeps its tail, so what the user just typed stays visible.
            right = "…" + TailCells(right, Math.Max(1, budget / 2 - 1));
            rightCells = ToolDisplayFormatters.CellWidth(right);
        }

        var left = InlineStatusBarFormatter.ClipEnd(
            $"model: {ModelListFormatter.Clean(currentModel)} · reasoning: {currentReasoning}", Math.Max(1, budget - rightCells - 2));
        var gap = Math.Max(1, budget - ToolDisplayFormatters.CellWidth(left) - rightCells);
        return left + new string(' ', gap) + right;
    }

    private static string TreeRow(PickerNode node, bool selected, int width)
    {
        var marker = selected ? "▶ " : "  ";
        string text;
        string style = string.Empty;
        switch (node.Kind)
        {
            case PickerNodeKind.Provider:
                text = $"{marker}{(node.Expanded ? "▾" : "▸")} {ModelListFormatter.Clean(node.Provider)} — {node.Text}";
                style = Bold;
                break;
            case PickerNodeKind.Vendor:
                text = $"{marker}  {(node.Expanded ? "▾" : "▸")} {ModelListFormatter.Clean(node.Vendor)} — {node.Text}";
                break;
            case PickerNodeKind.Error:
                text = $"{marker}  ! {ModelListFormatter.Clean(node.Provider)} — error: {ModelListFormatter.Clean(node.Text)}";
                style = Red;
                break;
            default:
                var tags = string.Join(" · ", new[] { node.Active ? "active" : null, node.Note }.Where(t => t is not null));
                var indent = node.Vendor is null ? "    " : "      ";
                text = $"{marker}{indent}{ModelListFormatter.Clean(node.Model!.Id)}{(tags.Length == 0 ? string.Empty : "   " + tags)}";
                break;
        }

        return Style(Fit(text, width), selected ? Reverse : style);
    }

    /// <summary>The one-line detail of the highlighted row.</summary>
    internal static string Detail(PickerNode? node)
    {
        if (node is null)
            return string.Empty;
        if (node.Kind == PickerNodeKind.Provider)
            return $"{ModelListFormatter.Clean(node.Provider)} · {node.Text} · Enter or →/← to {(node.Expanded ? "collapse" : "expand")}";
        if (node.Kind == PickerNodeKind.Vendor)
            return $"{ModelListFormatter.Clean(node.Provider)} · {ModelListFormatter.Clean(node.Vendor)} · {node.Text} · Enter or →/← to {(node.Expanded ? "collapse" : "expand")}";
        if (node.Model is not { } m)
            return string.Empty;

        var parts = new List<string> { ModelListFormatter.Clean(m.Id) };
        if (!string.IsNullOrWhiteSpace(m.DisplayName) && !string.Equals(m.DisplayName, m.Id, StringComparison.OrdinalIgnoreCase))
            parts.Add(ModelListFormatter.Clean(m.DisplayName));
        if (m.ContextWindowTokens is { } c)
            parts.Add($"ctx {ModelListFormatter.FormatTokens(c)}");
        if (m.MaxPromptTokens is { } p)
            parts.Add($"prompt {ModelListFormatter.FormatTokens(p)}");
        var reasoning = ModelListFormatter.ReasoningCell(m);
        if (reasoning.Length > 0)
            parts.Add($"reasoning {reasoning}");
        if (m.CapabilityList.Count > 0)
            parts.Add(string.Join(", ", m.CapabilityList.Select(ModelListFormatter.Clean)));
        return string.Join(" · ", parts);
    }

    // ------------------------------------------------------------------ helpers

    private static void PadTo(List<string> lines, int count)
    {
        while (lines.Count < count)
            lines.Add(string.Empty);
    }

    /// <summary>Clips to the cell width minus one spare right-edge cell.</summary>
    private static string Fit(string text, int width)
        => InlineStatusBarFormatter.ClipEnd(text, Math.Max(1, width - 1));

    private static string Style(string text, string sgr) => sgr.Length == 0 || text.Length == 0 ? text : sgr + text + Reset;

    private static string TailCells(string text, int cells)
    {
        var tail = text;
        while (tail.Length > 1 && ToolDisplayFormatters.CellWidth(tail) > cells)
            tail = tail[1..];
        return tail;
    }
}
