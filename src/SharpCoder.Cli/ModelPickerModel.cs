using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.AI;
using SharpCoder.Providers;

namespace SharpCoder.Cli;

/// <summary>One provider's contribution to the model picker: its models, or the reason its list failed.</summary>
internal sealed record PickerProvider(string Name, IReadOnlyList<ProviderModelInfo> Models, string? Error = null);

internal enum PickerNodeKind
{
    Provider,

    /// <summary>A vendor group under a provider that reports vendors (GitHub Copilot).</summary>
    Vendor,
    Model,
    Error,
}

/// <summary>One visible row of the picker tree.</summary>
/// <param name="Kind">Provider header, model, or a non-selectable error row.</param>
/// <param name="Provider">The provider the row belongs to.</param>
/// <param name="Model">The model of a <see cref="PickerNodeKind.Model"/> row.</param>
/// <param name="Expanded">Whether a provider row shows its models.</param>
/// <param name="Active">Whether the row is the model the session currently uses.</param>
/// <param name="Text">The summary of a provider or vendor row, or the reason of an error row (already sanitized).</param>
/// <param name="Note">Short marks of a model row: <c>hidden</c>, <c>no tools</c>, <c>preview</c>.</param>
/// <param name="Vendor">The vendor group of a <see cref="PickerNodeKind.Vendor"/> row, or of a model inside one; <see langword="null"/> in a flat provider.</param>
internal sealed record PickerNode(
    PickerNodeKind Kind,
    string Provider,
    ProviderModelInfo? Model = null,
    bool Expanded = false,
    bool Active = false,
    string? Text = null,
    string? Note = null,
    string? Vendor = null)
{
    /// <summary>Error rows cannot hold the cursor.</summary>
    public bool Selectable => Kind != PickerNodeKind.Error;

    /// <summary>Nesting level: provider 0, vendor 1, model 1 (flat provider) or 2 (inside a vendor).</summary>
    public int Depth => Kind switch
    {
        PickerNodeKind.Vendor => 1,
        PickerNodeKind.Model => Vendor is null ? 1 : 2,
        _ => 0,
    };
}

/// <summary>
/// The tree state of the model picker: providers with their models, folds, filter, the "show all"
/// toggle, the cursor and the scroll window. Pure state: no I/O, no console, no clock.
/// </summary>
internal sealed class ModelPickerModel
{
    /// <summary>The longest filter text; longer input is cut.</summary>
    public const int MaxFilterLength = 64;

    private readonly IReadOnlyList<PickerProvider> _providers;
    private readonly string _activeProvider;
    private readonly string? _activeModel;
    private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedVendors = new(StringComparer.OrdinalIgnoreCase);
    private List<PickerNode> _visible = [];
    private string _filter = string.Empty;
    private bool _showAll;

    /// <summary>Builds the tree with the active provider expanded and the cursor on the active model.</summary>
    public ModelPickerModel(IReadOnlyList<PickerProvider> providers, string activeProvider, string? activeModel)
    {
        _providers = providers;
        _activeProvider = activeProvider;
        _activeModel = activeModel;
        _expanded.Add(activeProvider);
        if (!string.IsNullOrWhiteSpace(activeModel))
        {
            var provider = providers.FirstOrDefault(p => ProviderEquals(p.Name, activeProvider));
            if (provider is not null && ProviderModelInfo.Find(provider.Models, activeProvider, activeModel) is { IsChat: true } active
                && IsGrouped(provider))
            {
                _expandedVendors.Add(VendorKey(activeProvider, VendorOf(active)));
            }
        }

        Rebuild();
        Cursor = _visible.FindIndex(n => n.Kind == PickerNodeKind.Model && n.Active);
        if (Cursor < 0)
            Cursor = _visible.FindIndex(n => n.Kind == PickerNodeKind.Provider && ProviderEquals(n.Provider, activeProvider));
        if (Cursor < 0)
            Cursor = Math.Max(0, _visible.FindIndex(n => n.Selectable));
    }

    /// <summary>The text models are narrowed by.</summary>
    public string Filter => _filter;

    /// <summary>Whether hidden / tool-less models are listed too.</summary>
    public bool ShowAll => _showAll;

    /// <summary>Index of the highlighted row in <see cref="Visible"/>.</summary>
    public int Cursor { get; private set; }

    /// <summary>Index of the first row shown in the window.</summary>
    public int Top { get; private set; }

    /// <summary>The rows currently in the tree.</summary>
    public IReadOnlyList<PickerNode> Visible => _visible;

    /// <summary>The highlighted row, or <see langword="null"/> when nothing matches.</summary>
    public PickerNode? Current => Cursor >= 0 && Cursor < _visible.Count ? _visible[Cursor] : null;

    /// <summary>
    /// The most rows the tree can ever have (everything expanded, nothing filtered, hidden models
    /// shown): used to size the picker region once, so it does not change height while typing.
    /// </summary>
    public int MaxRows => _providers.Sum(p => p.Error is not null
        ? 1
        : 1 + p.Models.Count(m => m.IsChat) + (IsGrouped(p) ? p.Models.Where(m => m.IsChat).Select(VendorOf).Distinct(StringComparer.OrdinalIgnoreCase).Count() : 0));

    // ------------------------------------------------------------------ movement

    /// <summary>Moves the cursor by <paramref name="delta"/> selectable rows, stopping at the ends.</summary>
    public void Move(int delta)
    {
        if (delta == 0 || _visible.Count == 0)
            return;

        var step = Math.Sign(delta);
        var remaining = Math.Abs(delta);
        var index = Cursor;
        while (remaining > 0)
        {
            var next = index + step;
            while (next >= 0 && next < _visible.Count && !_visible[next].Selectable)
                next += step;
            if (next < 0 || next >= _visible.Count)
                break;
            index = next;
            remaining--;
        }

        Cursor = index;
    }

    /// <summary>Moves the cursor to the first selectable row.</summary>
    public void MoveToStart()
    {
        var first = _visible.FindIndex(n => n.Selectable);
        if (first >= 0)
            Cursor = first;
    }

    /// <summary>Moves the cursor to the last selectable row.</summary>
    public void MoveToEnd()
    {
        var last = _visible.FindLastIndex(n => n.Selectable);
        if (last >= 0)
            Cursor = last;
    }

    /// <summary>Keeps the cursor inside a window of <paramref name="windowRows"/> rows.</summary>
    public void EnsureVisible(int windowRows)
    {
        windowRows = Math.Max(1, windowRows);
        if (Cursor < Top)
            Top = Cursor;
        else if (Cursor >= Top + windowRows)
            Top = Cursor - windowRows + 1;

        // A row at the top of the window brings along the group headers directly above it, so the first
        // model of a vendor shows its vendor and provider too.
        if (Top == Cursor)
        {
            while (Top > 0 && _visible[Top - 1].Kind != PickerNodeKind.Error && _visible[Top - 1].Depth < _visible[Top].Depth)
                Top--;
        }

        Top = Math.Clamp(Top, 0, Math.Max(0, _visible.Count - windowRows));
    }

    // ------------------------------------------------------------------ folding

    /// <summary>Right: unfolds a collapsed provider or vendor; on an unfolded one it steps into its first child.</summary>
    public void Expand()
    {
        if (Current is not { } node || node.Kind is not (PickerNodeKind.Provider or PickerNodeKind.Vendor) || _filter.Length > 0)
            return;

        if (!node.Expanded)
        {
            SetFolded(node, expanded: true);
            RebuildKeepingCursor();
        }
        else if (Cursor + 1 < _visible.Count && _visible[Cursor + 1].Depth > node.Depth && _visible[Cursor + 1].Kind != PickerNodeKind.Error)
        {
            Cursor++;
        }
    }

    /// <summary>Left: folds an unfolded provider or vendor; otherwise it moves to the parent row.</summary>
    public void Collapse()
    {
        if (Current is not { } node)
            return;

        if (node.Kind is PickerNodeKind.Provider or PickerNodeKind.Vendor && node.Expanded && _filter.Length == 0)
        {
            SetFolded(node, expanded: false);
            RebuildKeepingCursor();
            return;
        }

        // The parent is the nearest row above with a smaller depth.
        for (var i = Cursor - 1; i >= 0; i--)
        {
            if (_visible[i].Kind != PickerNodeKind.Error && _visible[i].Depth < node.Depth)
            {
                Cursor = i;
                return;
            }
        }
    }

    /// <summary>Enter on a provider or vendor row: unfolds or folds it.</summary>
    public void ToggleCurrentGroup()
    {
        if (Current is not { } node || node.Kind is not (PickerNodeKind.Provider or PickerNodeKind.Vendor) || _filter.Length > 0)
            return;

        SetFolded(node, expanded: !node.Expanded);
        RebuildKeepingCursor();
    }

    private void SetFolded(PickerNode node, bool expanded)
    {
        var set = node.Kind == PickerNodeKind.Vendor ? _expandedVendors : _expanded;
        var key = node.Kind == PickerNodeKind.Vendor ? VendorKey(node.Provider, node.Vendor!) : node.Provider;
        if (expanded)
            set.Add(key);
        else
            set.Remove(key);
    }

    // ------------------------------------------------------------------ filter and "all"

    /// <summary>Appends text to the filter; control characters and leading spaces are dropped, the length is capped.</summary>
    public void AppendFilter(string text)
    {
        var cleaned = ModelListFormatter.Clean(text);
        if (_filter.Length == 0)
            cleaned = cleaned.TrimStart();
        if (cleaned.Length == 0 || _filter.Length >= MaxFilterLength)
            return;

        var next = _filter + cleaned;
        SetFilter(next.Length > MaxFilterLength ? next[..MaxFilterLength] : next);
    }

    /// <summary>Removes the last character of the filter.</summary>
    public void Backspace()
    {
        if (_filter.Length > 0)
            SetFilter(_filter[..^1]);
    }

    /// <summary>Clears the filter; returns <see langword="false"/> when there was none.</summary>
    public bool ClearFilter()
    {
        if (_filter.Length == 0)
            return false;
        SetFilter(string.Empty);
        return true;
    }

    /// <summary>Tab: lists hidden / tool-less models too, or stops doing so.</summary>
    public void ToggleShowAll()
    {
        _showAll = !_showAll;
        RebuildKeepingCursor();
    }

    private void SetFilter(string filter)
    {
        var key = CurrentKey();
        _filter = filter;
        Rebuild();
        if (!Restore(key))
        {
            // The highlighted model is gone: land on the first model that matches.
            var first = _visible.FindIndex(n => n.Kind == PickerNodeKind.Model);
            Cursor = first >= 0 ? first : Math.Max(0, _visible.FindIndex(n => n.Selectable));
        }
    }

    // ------------------------------------------------------------------ building

    private void RebuildKeepingCursor()
    {
        var key = CurrentKey();
        Rebuild();
        if (!Restore(key))
            Cursor = Math.Clamp(Cursor, 0, Math.Max(0, _visible.Count - 1));
    }

    private (PickerNodeKind Kind, string Provider, string? Vendor, string? Id)? CurrentKey()
        => Current is { } n ? (n.Kind, n.Provider, n.Vendor, n.Model?.Id) : null;

    private bool Restore((PickerNodeKind Kind, string Provider, string? Vendor, string? Id)? key)
    {
        if (key is null)
            return false;
        var index = _visible.FindIndex(n =>
            n.Kind == key.Value.Kind && ProviderEquals(n.Provider, key.Value.Provider)
            && string.Equals(n.Vendor, key.Value.Vendor, StringComparison.OrdinalIgnoreCase) && n.Model?.Id == key.Value.Id);
        if (index < 0)
            return false;
        Cursor = index;
        return true;
    }

    private void Rebuild()
    {
        var rows = new List<PickerNode>();
        foreach (var provider in _providers)
        {
            if (provider.Error is not null)
            {
                rows.Add(new PickerNode(PickerNodeKind.Error, provider.Name, Text: provider.Error));
                continue;
            }

            var chat = provider.Models.Where(m => m.IsChat);
            var matching = _filter.Length == 0 ? chat.ToList() : chat.Where(Matches).ToList();
            if (_filter.Length > 0 && matching.Count == 0)
                continue;

            var shown = matching.Where(m => !ModelListFormatter.IsLeftOut(provider.Name, m))
                .OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();
            var leftOut = matching.Where(m => ModelListFormatter.IsLeftOut(provider.Name, m))
                .OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();

            var count = shown.Count + (_showAll ? leftOut.Count : 0);
            var summary = $"{count} model{(count == 1 ? string.Empty : "s")}";
            if (_filter.Length > 0)
                summary += " matching";
            if (!_showAll && leftOut.Count > 0)
                summary += $", +{leftOut.Count} {ModelListFormatter.LeftOutLabelFor(provider.Name)}";

            // A filter shows every match, so folds only apply to the unfiltered tree.
            var expanded = _filter.Length > 0 || _expanded.Contains(provider.Name);
            rows.Add(new PickerNode(PickerNodeKind.Provider, provider.Name, Expanded: expanded, Text: summary));
            if (!expanded)
                continue;

            var activeId = ProviderEquals(provider.Name, _activeProvider) && !string.IsNullOrWhiteSpace(_activeModel)
                ? ProviderModelInfo.Find(provider.Models, provider.Name, _activeModel)?.Id
                : null;

            // The models in display order: the shown ones, then (with Tab) the left-out ones marked as such.
            var ordered = shown.Select(m => (Model: m, LeftOut: false))
                .Concat(_showAll ? leftOut.Select(m => (Model: m, LeftOut: true)) : []).ToList();

            if (!IsGrouped(provider))
            {
                foreach (var (model, isLeftOut) in ordered)
                    rows.Add(ModelRow(provider.Name, model, activeId, isLeftOut, vendor: null));
                continue;
            }

            // Copilot: one vendor level between the provider and its models. Vendors are sorted by name
            // (a model with no vendor is grouped as "Other" and listed last); inside a vendor the shown
            // models come first, then the left-out ones, each group sorted by id.
            foreach (var group in ordered.GroupBy(o => VendorOf(o.Model), StringComparer.OrdinalIgnoreCase)
                         .OrderBy(g => string.Equals(g.Key, OtherVendor, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                         .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var vendorExpanded = _filter.Length > 0 || _expandedVendors.Contains(VendorKey(provider.Name, group.Key));
                var inVendor = group.Count();
                rows.Add(new PickerNode(
                    PickerNodeKind.Vendor, provider.Name, Expanded: vendorExpanded, Vendor: group.Key,
                    Text: $"{inVendor} model{(inVendor == 1 ? string.Empty : "s")}"));
                if (!vendorExpanded)
                    continue;

                foreach (var (model, isLeftOut) in group.OrderBy(o => o.LeftOut ? 1 : 0).ThenBy(o => o.Model.Id, StringComparer.OrdinalIgnoreCase))
                    rows.Add(ModelRow(provider.Name, model, activeId, isLeftOut, group.Key));
            }
        }

        _visible = rows;
    }

    /// <summary>Whether a provider is shown with a vendor level (used by the view for the group labels).</summary>
    public bool IsProviderGrouped(string provider)
        => _providers.FirstOrDefault(p => ProviderEquals(p.Name, provider)) is { } p && IsGrouped(p);

    /// <summary>The vendor name used for models that report none, in a provider that groups by vendor.</summary>
    internal const string OtherVendor = "Other";

    /// <summary>Only a provider whose list reports vendors is grouped: today GitHub Copilot, and only when at least one chat model names one.</summary>
    private static bool IsGrouped(PickerProvider provider)
        => provider.Error is null && provider.Models.Any(m => m.IsChat && !string.IsNullOrWhiteSpace(m.Vendor));

    private static string VendorOf(ProviderModelInfo model)
        => string.IsNullOrWhiteSpace(model.Vendor) ? OtherVendor : ModelListFormatter.Clean(model.Vendor).Trim();

    private static string VendorKey(string provider, string vendor) => provider + "\u0001" + vendor;

    private static PickerNode ModelRow(string provider, ProviderModelInfo model, string? activeId, bool leftOutShown, string? vendor)
    {
        var notes = new List<string>();
        if (leftOutShown)
            notes.Add(ModelListFormatter.LeftOutLabelFor(provider) == "hidden" ? "hidden" : "no tools");
        if (model.Preview == true)
            notes.Add("preview");
        return new PickerNode(
            PickerNodeKind.Model, provider, model,
            Active: activeId is not null && model.Id == activeId,
            Note: notes.Count == 0 ? null : string.Join(", ", notes),
            Vendor: vendor);
    }

    private bool Matches(ProviderModelInfo model)
        => model.Id.Contains(_filter, StringComparison.OrdinalIgnoreCase)
           || (model.DisplayName?.Contains(_filter, StringComparison.OrdinalIgnoreCase) ?? false);

    private static bool ProviderEquals(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The second picker step: the reasoning levels of the chosen model, each with the provider's verdict.
/// Unsupported levels stay selectable; the existing warning is printed when one is applied.
/// </summary>
internal sealed class ReasoningStepModel
{
    /// <summary>One selectable level; <see cref="Level"/> is <see langword="null"/> for the provider default.</summary>
    internal sealed record Row(ReasoningEffort? Level, string Label, ReasoningCheck? Check);

    private static readonly (ReasoningEffort? Level, string Label)[] Levels =
    [
        (null, "default"),
        (ReasoningEffort.None, "none"),
        (ReasoningEffort.Low, "low"),
        (ReasoningEffort.Medium, "medium"),
        (ReasoningEffort.High, "high"),
        (ReasoningEffort.ExtraHigh, "extra-high"),
    ];

    /// <summary>The number of rows, so the picker region can be sized for both steps.</summary>
    public static int RowCount => Levels.Length;

    public ReasoningStepModel(
        string provider,
        ProviderModelInfo model,
        ReasoningEffort? current,
        Func<string, ProviderModelInfo, ReasoningEffort?, ReasoningCheck> check)
    {
        Provider = provider;
        Model = model;
        Current = current;
        var rows = Levels
            .Select(l => new Row(l.Level, l.Label, l.Level is null ? null : check(provider, model, l.Level)))
            .ToList();
        Rows = rows;
        Cursor = Math.Max(0, rows.FindIndex(r => r.Level == current));
    }

    public string Provider { get; }

    public ProviderModelInfo Model { get; }

    /// <summary>The level in use now (<see langword="null"/> = provider default).</summary>
    public ReasoningEffort? Current { get; }

    public IReadOnlyList<Row> Rows { get; }

    public int Cursor { get; private set; }

    public Row Selected => Rows[Cursor];

    public void Move(int delta) => Cursor = Math.Clamp(Cursor + delta, 0, Rows.Count - 1);

    public void MoveToStart() => Cursor = 0;

    public void MoveToEnd() => Cursor = Rows.Count - 1;

    /// <summary>Whether choosing a level makes sense: a model that reports no reasoning support has nothing to choose.</summary>
    public static bool IsNeeded(ProviderModelInfo model) => model.ReasoningInfo.Reporting != ReasoningReporting.NotSupported;

    /// <summary>One short sentence for a level's verdict, shown in the row and, in full, in the footer.</summary>
    public static string Verdict(Row row)
    {
        if (row.Level is null)
            return "provider decides";
        var check = row.Check;
        if (check is null)
            return string.Empty;

        var offered = ModelListFormatter.FormatOffered(check.Offered);
        return check.Kind switch
        {
            ReasoningCheckKind.Supported => "✓",
            ReasoningCheckKind.Unsupported when row.Level == ReasoningEffort.None => "✗ cannot be disabled",
            ReasoningCheckKind.Unsupported => $"✗ not offered (sends '{ModelListFormatter.Clean(check.WireValue)}'; lists {offered})",
            ReasoningCheckKind.CollapsesToOn => "on (this model only has thinking on/off)",
            ReasoningCheckKind.LevelsNotReported => "levels not reported",
            ReasoningCheckKind.NotSupported => "no reasoning reported",
            _ => string.Empty,
        };
    }
}
