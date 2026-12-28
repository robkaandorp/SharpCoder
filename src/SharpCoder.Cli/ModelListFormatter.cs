using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;
using SharpCoder.Providers;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>What a fetched model list says about one requested model.</summary>
internal enum ModelAvailabilityKind
{
    /// <summary>The list contains the model and it is a chat model.</summary>
    Available,

    /// <summary>The list contains the model, but it is not a chat model (embeddings, decision, image, …).</summary>
    NotChat,

    /// <summary>The list does not contain the model.</summary>
    NotFound,

    /// <summary>The list has no chat entries at all, so it proves nothing (treated like an unfetched list).</summary>
    Unverifiable,
}

/// <summary>The verdict of <see cref="ModelAvailability.Evaluate"/>.</summary>
internal sealed record ModelAvailabilityResult(
    ModelAvailabilityKind Kind,
    ProviderModelInfo? Model,
    IReadOnlyList<string> Closest);

/// <summary>
/// The one function that decides whether a model id is usable, shared by the <c>/model</c> command and
/// the startup check so the two can never disagree. Display filters (a hidden Copilot model, an Ollama
/// model without <c>tools</c>) are not applied here: such a model is valid and counts as found.
/// </summary>
internal static class ModelAvailability
{
    public static ModelAvailabilityResult Evaluate(string? provider, string model, IReadOnlyList<ProviderModelInfo> list)
    {
        ArgumentNullException.ThrowIfNull(list);

        // A list without a single chat entry is a catalog quirk, not evidence: never lock anyone out on it.
        if (!list.Any(m => m.IsChat))
            return new ModelAvailabilityResult(ModelAvailabilityKind.Unverifiable, null, []);

        var found = ProviderModelInfo.Find(list, provider, model);
        if (found is null)
            return new ModelAvailabilityResult(ModelAvailabilityKind.NotFound, null, ModelListFormatter.Closest(list, model));

        return found.IsChat
            ? new ModelAvailabilityResult(ModelAvailabilityKind.Available, found, [])
            : new ModelAvailabilityResult(ModelAvailabilityKind.NotChat, found, []);
    }

    /// <summary><c>'clef:27b' is a decision model, not a chat model.</c></summary>
    public static string NotChatMessage(ProviderModelInfo found)
    {
        var id = ModelListFormatter.Clean(found.Id);
        var type = ModelListFormatter.Clean(found.Type ?? string.Empty);
        return type.StartsWith("decision", StringComparison.OrdinalIgnoreCase)
            ? $"'{id}' is a decision model, not a chat model."
            : type.Length == 0
                ? $"'{id}' is not a chat model."
                : $"'{id}' is not a chat model (type: {type}).";
    }
}

/// <summary>
/// Pure formatting for the model list commands: sorting and filtering, the table, the detail view,
/// the closest-name search and the reasoning notices. Everything that reaches the terminal passes
/// through <see cref="Clean"/> or <see cref="Markup.Escape(string)"/> because model data is remote.
/// </summary>
internal static class ModelListFormatter
{
    /// <summary>Rows shown by one <c>/models</c> table.</summary>
    public const int MaxRows = 40;

    /// <summary>Closest ids offered in an error message.</summary>
    public const int MaxClosest = 3;

    /// <summary>Single source of truth for providers with a model catalog, in default listing order.</summary>
    public static readonly string[] KnownProviders = ["copilot", "ollama-cloud", "ollama-local", "mistral"];

    /// <summary>Whether <paramref name="provider"/> is one of the CLI's listable catalog providers.</summary>
    public static bool IsListableProvider(string? provider)
        => provider is not null && KnownProviders.Contains(provider, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="provider"/> marks left-out models with <see cref="ProviderModelInfo.Hidden"/> (rather than tool support).</summary>
    public static bool UsesHiddenFilter(string provider)
        => string.Equals(provider, "copilot", StringComparison.OrdinalIgnoreCase)
           || string.Equals(provider, "mistral", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the provider's list endpoint already carries complete model details (context window and reasoning levels) without a separate detail call.</summary>
    public static bool IsListCompleteProvider(string provider)
        => string.Equals(provider, "copilot", StringComparison.OrdinalIgnoreCase)
           || string.Equals(provider, "mistral", StringComparison.OrdinalIgnoreCase);

    /// <summary>Strips terminal-control and format characters from a string that came from a provider or the user.</summary>
    public static string Clean(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>The ids closest to <paramref name="requested"/>: containment first, then a small edit distance.</summary>
    public static IReadOnlyList<string> Closest(IReadOnlyList<ProviderModelInfo> list, string requested)
    {
        var wanted = requested.Trim().ToLowerInvariant();
        if (wanted.Length == 0)
            return [];

        var maxDistance = Math.Max(2, wanted.Length / 3);
        var scored = new List<(string Id, int Score)>();
        foreach (var model in list.Where(m => m.IsChat))
        {
            var id = model.Id.ToLowerInvariant();
            int score;
            if (id.Contains(wanted, StringComparison.Ordinal) || wanted.Contains(id, StringComparison.Ordinal))
                score = Math.Abs(id.Length - wanted.Length);
            else
            {
                // Ollama ids carry a tag ("llama3:latest"); a typo is usually in the name, so the
                // part before the tag is compared as well, unless the user typed a tag themselves.
                var distance = EditDistance(wanted, id);
                if (!wanted.Contains(':') && id.IndexOf(':') is var colon and > 0)
                    distance = Math.Min(distance, EditDistance(wanted, id[..colon]));
                if (distance > maxDistance)
                    continue;
                score = 1000 + distance;
            }

            scored.Add((model.Id, score));
        }

        return scored.OrderBy(s => s.Score).ThenBy(s => s.Id, StringComparer.Ordinal)
            .Take(MaxClosest).Select(s => Clean(s.Id)).ToList();
    }

    private static int EditDistance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 8)
            return int.MaxValue / 2;

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
            previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    // ------------------------------------------------------------------ table

    /// <summary>One row of the <c>/models</c> table.</summary>
    internal sealed record Row(ProviderModelInfo Model, bool Active, string? Note);

    /// <summary>The rows of one <c>/models</c> listing and how many were left out.</summary>
    internal sealed record Listing(IReadOnlyList<Row> Rows, int LeftOut, string LeftOutLabel);

    /// <summary>
    /// Selects what the table shows: chat models only (never a decision model), the filter text, and the
    /// models that are valid but not shown by default only with <paramref name="all"/>, after the others.
    /// </summary>
    public static Listing BuildListing(
        string provider, IReadOnlyList<ProviderModelInfo> models, string? filter, bool all, string? activeModel)
    {
        var chat = models.Where(m => m.IsChat);
        if (!string.IsNullOrWhiteSpace(filter))
            chat = chat.Where(m => m.Id.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase));

        bool IsLeftOut(ProviderModelInfo m) => ModelListFormatter.IsLeftOut(provider, m);

        // Alphabetical (case-insensitive, ordinal) inside each group, so a list is easy to scan whatever
        // order the provider returned it in. The left-out group still follows the shown one.
        var shown = chat.Where(m => !IsLeftOut(m)).OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();
        var leftOut = chat.Where(IsLeftOut).OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();
        var active = string.IsNullOrWhiteSpace(activeModel)
            ? null
            : ProviderModelInfo.Find(models, provider, activeModel)?.Id;

        var rows = new List<Row>();
        foreach (var model in shown)
            rows.Add(new Row(model, active is not null && model.Id == active, Note(provider, model, leftOutShown: false)));
        if (all)
        {
            foreach (var model in leftOut)
                rows.Add(new Row(model, active is not null && model.Id == active, Note(provider, model, leftOutShown: true)));
        }

        return new Listing(rows, all ? 0 : leftOut.Count, LeftOutLabelFor(provider));
    }

    /// <summary>
    /// Whether a chat model is valid but not shown by default: a Copilot or Mistral entry marked
    /// hidden (picker-disabled, deprecated, or secondary alias), or an Ollama model that reports no
    /// tool support. Shared by <c>/models</c> and the picker.
    /// </summary>
    public static bool IsLeftOut(string provider, ProviderModelInfo model)
        => UsesHiddenFilter(provider) ? model.Hidden : model.SupportsTools == false;

    /// <summary>The word for what <see cref="IsLeftOut"/> leaves out: <c>hidden</c> or <c>without tools</c>.</summary>
    public static string LeftOutLabelFor(string provider) => UsesHiddenFilter(provider) ? "hidden" : "without tools";

    /// <summary>Short note appended to a left-out row when shown (<c>hidden</c> or <c>no tools</c>).</summary>
    public static string LeftOutNoteFor(string provider) => UsesHiddenFilter(provider) ? "hidden" : "no tools";

    private static string? Note(string provider, ProviderModelInfo model, bool leftOutShown)
    {
        var notes = new List<string>();
        if (leftOutShown)
            notes.Add(LeftOutNoteFor(provider));
        if (model.Preview == true)
            notes.Add("preview");
        return notes.Count == 0 ? null : string.Join(", ", notes);
    }

    /// <summary>The header line above the table.</summary>
    public static string Header(string provider, Listing listing, string? filter, bool all)
    {
        var count = listing.Rows.Count;
        var text = $"{provider} — {count} model{(count == 1 ? string.Empty : "s")}";
        if (!string.IsNullOrWhiteSpace(filter))
            text += $" matching '{Clean(filter)}'";
        if (listing.LeftOut > 0)
            text += $" (+{listing.LeftOut} {listing.LeftOutLabel}; /models {provider} all)";
        else if (all)
            text += " (all)";
        return text;
    }

    /// <summary>Builds the Spectre table; columns without data for every row are dropped.</summary>
    public static Table BuildTable(Listing listing)
    {
        var rows = listing.Rows.Take(MaxRows).ToList();
        var hasContext = rows.Any(r => r.Model.ContextWindowTokens is not null);
        var hasPrompt = rows.Any(r => r.Model.MaxPromptTokens is not null);
        var hasReasoning = rows.Any(r => ReasoningCell(r.Model).Length > 0);
        var hasNotes = rows.Any(r => r.Active || r.Note is not null);

        var table = new Table().Border(TableBorder.Rounded).AddColumn("[dim]Model[/]");
        if (hasContext) table.AddColumn(new TableColumn("[dim]Context[/]").RightAligned());
        if (hasPrompt) table.AddColumn(new TableColumn("[dim]Prompt[/]").RightAligned());
        if (hasReasoning) table.AddColumn("[dim]Reasoning[/]");
        if (hasNotes) table.AddColumn("[dim]Notes[/]");

        foreach (var row in rows)
        {
            var cells = new List<string> { Markup.Escape(Clean(row.Model.Id)) };
            if (hasContext) cells.Add(FormatTokens(row.Model.ContextWindowTokens));
            if (hasPrompt) cells.Add(FormatTokens(row.Model.MaxPromptTokens));
            if (hasReasoning) cells.Add(Markup.Escape(ReasoningCell(row.Model)));
            if (hasNotes)
            {
                var notes = new List<string>();
                if (row.Active) notes.Add("active");
                if (row.Note is not null) notes.Add(row.Note);
                cells.Add(Markup.Escape(string.Join(", ", notes)));
            }

            table.AddRow(cells.ToArray());
        }

        return table;
    }

    /// <summary>The footer when the row cap cut the table, or <see langword="null"/>.</summary>
    public static string? Footer(Listing listing) => listing.Rows.Count > MaxRows
        ? $"… {listing.Rows.Count - MaxRows} more; narrow with /models <text>"
        : null;

    public static string FormatTokens(int? tokens)
        => tokens is null ? string.Empty : tokens.Value.ToString("n0", CultureInfo.InvariantCulture);

    /// <summary>The reasoning column: the reported levels, <c>on/off</c>, <c>thinking</c>, or <c>—</c>.</summary>
    public static string ReasoningCell(ProviderModelInfo model)
    {
        var info = model.ReasoningInfo;
        return info.Reporting switch
        {
            ReasoningReporting.Levels => FormatOffered(info.Values),
            ReasoningReporting.OnOffOnly => "on/off",
            ReasoningReporting.SupportedNoLevels => "thinking",
            ReasoningReporting.NotSupported => "—",
            _ => string.Empty,
        };
    }

    /// <summary>Joins reported wire values; Ollama's <c>false</c>/<c>true</c> read as <c>off</c>/<c>on</c>.</summary>
    public static string FormatOffered(IReadOnlyList<string> values)
        => string.Join(", ", values.Select(v => Clean(v) switch { "false" => "off", "true" => "on", var other => other }));

    // ------------------------------------------------------------------ detail

    private static readonly (ReasoningEffort Level, string Name)[] Levels =
    [
        (ReasoningEffort.None, "none"),
        (ReasoningEffort.Low, "low"),
        (ReasoningEffort.Medium, "medium"),
        (ReasoningEffort.High, "high"),
        (ReasoningEffort.ExtraHigh, "extra-high"),
    ];

    /// <summary>
    /// Formats a model's capability labels consistently for both <c>/models</c> detail tables and
    /// the <c>/model</c> picker. Any raw <c>pdf</c> label is stripped unless
    /// <see cref="ProviderModelInfo.ExplicitlySupportsPdf"/> is true, in which case <c>pdf</c> is appended.
    /// </summary>
    public static IReadOnlyList<string> FormatCapabilities(ProviderModelInfo model)
    {
        var capabilities = new List<string>(model.CapabilityList.Count + 1);
        foreach (var raw in model.CapabilityList)
        {
            var cleaned = Clean(raw);
            if (cleaned.Length == 0)
                continue;
            if (string.Equals(cleaned, "pdf", StringComparison.OrdinalIgnoreCase))
                continue;
            capabilities.Add(cleaned);
        }

        if (model.ExplicitlySupportsPdf)
            capabilities.Add("pdf");

        return capabilities;
    }

    /// <summary>The detail table of one model (context, limits, capabilities).</summary>
    public static Table BuildDetailTable(string provider, ProviderModelInfo model)
    {
        var table = new Table().Border(TableBorder.Rounded).AddColumn("[dim]Field[/]").AddColumn("[dim]Value[/]");
        void Add(string field, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                table.AddRow(field, Markup.Escape(Clean(value)));
        }

        var capabilities = FormatCapabilities(model);

        Add("Model", $"{provider}/{model.Id}");
        Add("Name", model.DisplayName);
        Add("Vendor", model.Vendor);
        Add("Type", model.Type);
        Add("Context window", model.ContextWindowTokens is { } c ? $"{FormatTokens(c)} tokens" : null);
        Add("Prompt budget", model.MaxPromptTokens is { } p ? $"{FormatTokens(p)} tokens" : null);
        Add("Output limit", model.MaxOutputTokens is { } o ? $"{FormatTokens(o)} tokens" : null);
        Add("Capabilities", capabilities.Count == 0 ? null : string.Join(", ", capabilities));
        if (model.Media is { } media)
        {
            Add("Media types", media.SupportedMediaTypes is { Count: > 0 } mt ? string.Join(", ", mt) : null);
            Add("Max images", media.MaxPromptImages is { } maxImg ? maxImg.ToString(CultureInfo.InvariantCulture) : null);
            Add("Max image size", media.MaxPromptImageSizeBytes is { } maxSize ? FormatBytes(maxSize) : null);
        }
        Add("Endpoints", model.SupportedEndpoints is { Count: > 0 } e ? string.Join(", ", e) : null);
        Add("Status", string.Join(", ", new[] { model.Preview == true ? "preview" : null, model.Hidden ? "hidden" : null }.Where(s => s is not null)));
        Add("Reasoning", ReasoningCell(model));
        return table;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L && bytes % (1024L * 1024L) == 0)
            return $"{(bytes / (1024L * 1024L)).ToString(CultureInfo.InvariantCulture)} MiB";
        if (bytes >= 1024L * 1024L)
            return $"{(bytes / (1024d * 1024d)).ToString("0.#", CultureInfo.InvariantCulture)} MiB";
        if (bytes >= 1024L)
            return $"{(bytes / 1024d).ToString("0.#", CultureInfo.InvariantCulture)} KiB";
        return $"{bytes.ToString(CultureInfo.InvariantCulture)} bytes";
    }

    /// <summary>
    /// The reasoning table of a detail view: each of our levels, what it is sent as, and whether the
    /// provider lists it. Returns <see langword="null"/> when nothing is known about the model.
    /// </summary>
    public static Table? BuildReasoningTable(IModelCatalog catalog, string provider, ProviderModelInfo model)
    {
        if (model.ReasoningInfo.Reporting == ReasoningReporting.Unknown)
            return null;

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("[dim]Level[/]").AddColumn("[dim]Sent as[/]").AddColumn("[dim]Model[/]");
        foreach (var (level, name) in Levels)
        {
            var check = catalog.CheckReasoning(provider, model, level);
            var status = check.Kind switch
            {
                ReasoningCheckKind.Supported => "[green]✓[/]",
                ReasoningCheckKind.Unsupported => "[red]✗[/]",
                ReasoningCheckKind.CollapsesToOn => "on",
                ReasoningCheckKind.NotSupported => "[red]✗[/] [dim]no reasoning reported[/]",
                ReasoningCheckKind.LevelsNotReported => "[dim]levels not reported[/]",
                _ => string.Empty,
            };
            table.AddRow(name, Markup.Escape(check.WireValue ?? string.Empty), status);
        }

        return table;
    }

    // ------------------------------------------------------------------ reasoning notices

    /// <summary>A line to print about a reasoning level, and whether it is a warning (stderr) or an info line.</summary>
    internal sealed record Notice(string Text, bool IsWarning);

    /// <summary>
    /// The notice for <paramref name="check"/>, or <see langword="null"/> when there is nothing to say
    /// (supported, unknown, or the provider default). <paramref name="stranded"/> selects the wording for
    /// a level that was kept across a model switch instead of just being applied.
    /// </summary>
    public static Notice? ReasoningNotice(string model, ReasoningEffort? level, ReasoningCheck check, bool stranded)
    {
        if (level is null)
            return null;

        var id = Clean(model);
        var name = RuntimeModelSettings.FormatReasoning(level);
        var offered = FormatOffered(check.Offered);
        switch (check.Kind)
        {
            case ReasoningCheckKind.Unsupported when level == ReasoningEffort.None:
                return new Notice(
                    $"{id} cannot disable thinking; 'none' may be ignored or rejected." + (stranded ? " Use /reasoning to change it." : " Applied anyway."),
                    true);
            case ReasoningCheckKind.Unsupported:
                return stranded
                    ? new Notice($"reasoning '{name}' is not offered by {id} ({offered}). Use /reasoning to change it.", true)
                    : new Notice($"{id} does not list '{Clean(check.WireValue)}' ({name}); it offers {offered}. Applied anyway.", true);
            case ReasoningCheckKind.CollapsesToOn:
                return new Notice($"{id} only supports thinking on/off; '{name}' is sent as on.", false);
            case ReasoningCheckKind.NotSupported:
                return new Notice(
                    $"{id} does not report reasoning support; '{name}' may be ignored or rejected." + (stranded ? " Use /reasoning to change it." : " Applied anyway."),
                    true);
            case ReasoningCheckKind.LevelsNotReported:
                return new Notice(
                    $"{id} supports thinking but does not report its levels; '{name}' may be ignored." + (stranded ? " Use /reasoning to change it." : " Applied anyway."),
                    true);
            default:
                return null;
        }
    }

    /// <summary>The context-window hint, or <see langword="null"/> when the provider reported nothing or it matches.</summary>
    public static string? ContextHint(string provider, ProviderModelInfo model, int liveWindow)
    {
        var copilotBudget = model.MaxPromptTokens;
        var reported = copilotBudget ?? model.ContextWindowTokens;
        if (reported is null || reported.Value == liveWindow)
            return null;

        var kind = copilotBudget is not null ? "prompt budget" : "context window";
        var suggestion = reported.Value % 1000 == 0
            ? (reported.Value / 1000).ToString(CultureInfo.InvariantCulture) + "k"
            : reported.Value.ToString(CultureInfo.InvariantCulture);
        return $"{provider} reports a {FormatTokens(reported)}-token {kind} for this model; " +
               $"the live context window is {FormatTokens(liveWindow)} (use /context-window {suggestion}).";
    }
}
