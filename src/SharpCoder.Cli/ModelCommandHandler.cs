using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder.Providers;

namespace SharpCoder.Cli;

/// <summary>
/// REPL commands that change the model settings while the process runs:
/// <c>/model [name] [reasoning]</c>, <c>/reasoning [level]</c> and <c>/context-window [tokens]</c>,
/// plus <c>/models</c>, which lists what a provider offers.
/// Used without an argument each command shows its current value. Changes are persisted in
/// the active managed session's <c>session.json</c> (and restored when reopening the session,
/// overriding <c>config.yaml</c>), but are not written to <c>config.yaml</c> unless the user
/// runs <c>/config save</c>. Errors are reported through the injected console so a failed command
/// never terminates the REPL.
/// </summary>
internal sealed class ModelCommandHandler(
    ConsoleUi ui,
    RuntimeModelSettings settings,
    Func<string?, CancellationToken, Task<bool>>? switchModel = null,
    Action<ReasoningEffort?>? setReasoning = null,
    Action<int>? setContextWindow = null,
    Func<long>? currentContextTokens = null,
    Func<double>? compactionThreshold = null,
    Func<int>? retainTokens = null,
    Func<string, string?, string?, CancellationToken, Task>? recordChange = null,
    Action<string>? markLive = null,
    IModelCatalog? catalog = null,
    IModelPicker? picker = null,
    Func<string?, CancellationToken, Task>? onModelSwitched = null)
{
    private const string ReasoningChoices = "none, low, medium, high, extra-high, default";

    private readonly ConsoleUi _ui = ui;
    private readonly RuntimeModelSettings _settings = settings;
    private readonly Func<string?, CancellationToken, Task<bool>>? _switchModel = switchModel;
    private readonly Action<ReasoningEffort?>? _setReasoning = setReasoning;
    private readonly Action<int>? _setContextWindow = setContextWindow;
    private readonly Func<long>? _currentContextTokens = currentContextTokens;
    private readonly Func<double>? _compactionThreshold = compactionThreshold;
    private readonly Func<int>? _retainTokens = retainTokens;
    private readonly Func<string, string?, string?, CancellationToken, Task>? _recordChange = recordChange;
    private readonly Action<string>? _markLive = markLive;
    private readonly IModelCatalog _catalog = catalog ?? NullModelCatalog.Instance;
    private readonly IModelPicker? _picker = picker;
    private readonly Func<string?, CancellationToken, Task>? _onModelSwitched = onModelSwitched;

    /// <summary>Deadline of the lookups made around <c>/model</c> and <c>/reasoning</c>; tests shorten it.</summary>
    internal static TimeSpan LookupTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private static readonly string[] ProviderNames = ModelListFormatter.KnownProviders;

    /// <summary>The providers with a model list, in the order a bare <c>/models</c> shows them.</summary>
    private static readonly string[] ListableProviders = ModelListFormatter.KnownProviders;

    /// <summary>
    /// Handles <c>/model [name] [reasoning]</c>. The combined form is atomic: an invalid
    /// reasoning level is reported and the model is left unchanged.
    /// </summary>
    public async Task HandleModelAsync(string? arg, CancellationToken ct = default)
    {
        var parts = Split(arg);
        if (parts.Length == 0)
        {
            // On an interactive terminal a bare /model is the picker; everywhere else (pipes, logs, raw,
            // plain or too-small terminals) it keeps printing the current model and its detail.
            if (_picker is { CanOpen: true } && _switchModel is not null)
            {
                await RunPickerAsync(ct).ConfigureAwait(false);
                return;
            }

            ShowModel();
            await ShowActiveModelDetailAsync(ct).ConfigureAwait(false);
            return;
        }

        if (parts.Length > 2)
        {
            _ui.Error("/model takes a model name and an optional reasoning level.");
            return;
        }

        ReasoningEffort? reasoning = null;
        if (parts.Length == 2)
        {
            try
            {
                reasoning = RuntimeModelSettings.ParseLiveReasoning(parts[1]);
            }
            catch (ArgumentException ex)
            {
                _ui.Error(ex.Message);
                return;
            }
        }

        if (_switchModel is null)
        {
            _ui.Error("model switching is unavailable in this session.");
            return;
        }

        // Validation precedes the commit point and honours cancellation; nothing after the commit does.
        try
        {
            if (!await ValidateRequestedModelAsync(parts[0], ct).ConfigureAwait(false))
                return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SpectreWidgets.WriteBlankLine(_ui.RenderConsole);
            _ui.Info("cancelled.");
            return;
        }

        var previous = _settings.Current;
        bool switched;
        try
        {
            switched = await _switchModel(parts[0], ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SpectreWidgets.WriteBlankLine(_ui.RenderConsole);
            _ui.Info("cancelled.");
            return;
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            _ui.Error(ex.Message);
            return;
        }

        // Commit point: once the switch returns, the model is live. Apply the optional reasoning
        // level before anything else so the two always change together, and only then record the
        // change. Recording is best-effort and ignores cancellation: a Ctrl+C here must not
        // report "cancelled" for a model that is already active or leave half of the pair applied.
        if (parts.Length == 2)
        {
            ApplyReasoning(reasoning);
            _markLive?.Invoke("model.reasoning");
        }

        _markLive?.Invoke("model.name");
        try
        {
            if (switched)
                await RecordAsync("model", previous.DisplayModel, _settings.Current.DisplayModel).ConfigureAwait(false);
            if (parts.Length == 2)
                await RecordAsync("reasoning", RuntimeModelSettings.FormatReasoning(previous.Reasoning),
                    RuntimeModelSettings.FormatReasoning(reasoning)).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            _ui.Warning($"failed to record model change: {ex.Message}");
        }

        // Reconcile attachments on every explicit /model <name> selection (not only when switched),
        // so repeating the same model after a transient catalog failure can still offload cleanly.
        if (_onModelSwitched is not null)
        {
            try
            {
                await _onModelSwitched(_settings.Current.DisplayModel, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsRecoverable(ex))
            {
                _ui.Warning($"failed to offload incompatible attachments: {ex.Message}");
            }
        }

        ShowModel(switched ? null : "model unchanged");
        await ShowModelNoticesAsync(parts[0], switched, parts.Length == 2, ct).ConfigureAwait(false);
    }

    /// <summary>Handles <c>/reasoning [level]</c>; <c>default</c> resets to the provider default.</summary>
    public async Task HandleReasoningAsync(string? arg, CancellationToken ct = default)
    {
        var parts = Split(arg);
        if (parts.Length == 0)
        {
            _ui.Info($"reasoning: {RuntimeModelSettings.FormatReasoning(_settings.Current.Reasoning)} ({ReasoningChoices})");
            return;
        }

        if (parts.Length > 1)
        {
            _ui.Error("/reasoning takes one level: none, low, medium, high, extra-high or default.");
            return;
        }

        ReasoningEffort? level;
        try
        {
            level = RuntimeModelSettings.ParseLiveReasoning(parts[0]);
        }
        catch (ArgumentException ex)
        {
            _ui.Error(ex.Message);
            return;
        }

        var previous = _settings.Current.Reasoning;
        ApplyReasoning(level);
        _markLive?.Invoke("model.reasoning");
        await RecordAsync("reasoning", RuntimeModelSettings.FormatReasoning(previous),
            RuntimeModelSettings.FormatReasoning(level)).ConfigureAwait(false);
        _ui.Info($"reasoning: {RuntimeModelSettings.FormatReasoning(_settings.Current.Reasoning)}");

        // The level is already applied; a mismatch with the active model is only reported.
        if (level is not null)
            await ShowReasoningNoticeAsync(_settings.Current.DisplayModel, level, stranded: false, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles <c>/context-window [tokens]</c>. The new window is used by the next
    /// compaction check; the command never compacts by itself, it only reports when the
    /// current context already exceeds the new compaction point.
    /// </summary>
    public async Task HandleContextWindowAsync(string? arg, CancellationToken ct = default)
    {
        var parts = Split(arg);
        if (parts.Length == 0)
        {
            ShowContextWindow(_settings.Current.MaxContextTokens);
            return;
        }

        if (parts.Length > 1)
        {
            _ui.Error("/context-window takes one token count, e.g. 200000, 200k or 1m.");
            return;
        }

        int tokens;
        try
        {
            tokens = CliOptions.ParseContextTokens(parts[0], "/context-window");
        }
        catch (ArgumentException ex)
        {
            _ui.Error(ex.Message);
            return;
        }

        if (_setContextWindow is null)
        {
            _ui.Error("changing the context window is unavailable in this session.");
            return;
        }

        var previous = _settings.Current.MaxContextTokens;
        _setContextWindow(tokens);
        _markLive?.Invoke("model.context-tokens");
        await RecordAsync("context-window", previous.ToString(System.Globalization.CultureInfo.InvariantCulture),
            tokens.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
        ShowContextWindow(tokens);

        // The compactor decides at the start of the next turn, using its own token estimate and
        // its minimum-history rule, so this only reports that the context is near or above the
        // new compaction point; it never compacts by itself and cannot promise a compaction.
        var context = _currentContextTokens?.Invoke() ?? 0;
        var compactAt = (long)(tokens * (_compactionThreshold?.Invoke() ?? ConsoleUi.DefaultCompactionThreshold));
        if (tokens <= context)
        {
            _ui.Warning($"the context window ({tokens.ToString("n0")}) is smaller than the current context " +
                $"(about {context.ToString("n0")} tokens); compaction will be evaluated at the start of the next turn, or run /compact now.");
        }
        else if (context >= compactAt)
        {
            _ui.Info($"current context is about {context.ToString("n0")} tokens; compaction will be evaluated at the start of the next turn, or run /compact now.");
        }

        if (_retainTokens?.Invoke() is { } retain && tokens < retain)
        {
            _ui.Warning($"the context window is smaller than the {retain.ToString("n0")}-token retain budget (--retain-tokens); compaction may not free enough space.");
        }
    }

    // ------------------------------------------------------------------ /models

    /// <summary>
    /// Handles <c>/models [provider] [all] [refresh] [text|id]</c>: lists what a provider offers, or
    /// shows one model in detail when the text is an exact id. Cancellation propagates to the caller.
    /// </summary>
    public async Task HandleModelsAsync(string? arg, CancellationToken ct = default)
    {
        string? provider = null;
        var all = false;
        var refresh = false;
        var text = new List<string>();
        foreach (var word in Split(arg))
        {
            if (provider is null && text.Count == 0 && ProviderNames.Contains(word, StringComparer.OrdinalIgnoreCase))
                provider = word.ToLowerInvariant();
            else if (word.Equals("all", StringComparison.OrdinalIgnoreCase))
                all = true;
            else if (word.Equals("refresh", StringComparison.OrdinalIgnoreCase))
                refresh = true;
            else
                text.Add(word);
        }

        var (active, activeModel) = ActiveProviderAndModel();
        var filter = text.Count == 0 ? null : string.Join(' ', text);

        // A named provider lists just that one. Without a name every configured provider is listed,
        // the active one first, so the command shows what the user can switch to. The active provider
        // is always included: if it is the problem, its error is the useful answer.
        List<string> providers;
        List<string> notConfigured = [];
        if (provider is not null)
            providers = [provider];
        else
            (providers, notConfigured) = SelectProviders(active);

        var fetched = await Task.WhenAll(providers.Select(p => FetchAsync(p, refresh, ct))).ConfigureAwait(false);

        var withoutMatch = new List<string>();
        for (var i = 0; i < providers.Count; i++)
        {
            var name = providers[i];
            var (models, error) = fetched[i];
            if (models is null)
            {
                _ui.Error(error!);
                continue;
            }

            if (filter is not null && ProviderModelInfo.Find(models, name, filter) is { IsChat: true } exact)
            {
                await ShowDetailAsync(name, exact, refresh, ct).ConfigureAwait(false);
                continue;
            }

            var activeForProvider = string.Equals(name, active, StringComparison.OrdinalIgnoreCase) ? activeModel : null;
            var listing = ModelListFormatter.BuildListing(name, models, filter, all, activeForProvider);
            if (listing.Rows.Count == 0)
            {
                if (filter is not null)
                    withoutMatch.Add(name);
                else
                    _ui.Info(ModelListFormatter.Header(name, listing, filter, all));
                continue;
            }

            _ui.Info(ModelListFormatter.Header(name, listing, filter, all));
            SpectreWidgets.WriteWidget(_ui.RenderConsole, ModelListFormatter.BuildTable(listing));
            if (ModelListFormatter.Footer(listing) is { } footer)
                _ui.Info(footer);
        }

        if (withoutMatch.Count > 0 && filter is not null)
            _ui.Info($"no {string.Join(", ", withoutMatch)} model matches '{ModelListFormatter.Clean(filter)}'.");

        if (notConfigured.Count > 0)
            _ui.Info($"not configured: {string.Join(", ", notConfigured)} (name one, for example /models {notConfigured[0]}, to list it anyway).");
    }

    /// <summary>
    /// The providers a bare <c>/models</c> or the picker covers: the active one always (so its error is
    /// shown when it is the problem), then every other provider that is configured, in a fixed order.
    /// Providers that are not set up are returned separately and never queried.
    /// </summary>
    private (List<string> Providers, List<string> NotConfigured) SelectProviders(string active)
    {
        var providers = new List<string> { active };
        var notConfigured = new List<string>();
        foreach (var name in ListableProviders)
        {
            if (string.Equals(name, active, StringComparison.OrdinalIgnoreCase))
                continue;
            if (_catalog.IsConfigured(name))
                providers.Add(name);
            else
                notConfigured.Add(name);
        }

        return (providers, notConfigured);
    }

    // ------------------------------------------------------------------ the picker

    /// <summary>
    /// Bare <c>/model</c> on an interactive terminal: fetch the lists (cancellable with Ctrl+C), let the user
    /// pick a model and a reasoning level, then apply the choice through <see cref="HandleModelAsync"/> as
    /// <c>/model &lt;provider&gt;/&lt;id&gt; [level]</c>. The picker chooses only; validation, the switch,
    /// the settings rows and the notices are the ones of the typed command.
    /// </summary>
    private async Task RunPickerAsync(CancellationToken ct)
    {
        var picker = _picker!;
        var (active, activeModel) = ActiveProviderAndModel();
        var (selected, _) = SelectProviders(active);

        _ui.Info("fetching models…");
        var fetched = await Task.WhenAll(selected.Select(p => FetchAsync(p, refresh: false, ct))).ConfigureAwait(false);
        var providers = new List<PickerProvider>();
        for (var i = 0; i < selected.Count; i++)
        {
            var (models, error) = fetched[i];
            providers.Add(new PickerProvider(selected[i], models ?? [], models is null ? error : null));
        }

        if (!providers.Any(p => p.Error is null && p.Models.Any(m => m.IsChat)))
        {
            // Nothing to pick from: say why (one line each) and keep today's output.
            foreach (var p in providers.Where(p => p.Error is not null))
                _ui.Error(p.Error!);
            if (providers.All(p => p.Error is null))
                _ui.Info("no chat models are offered by the configured providers.");
            ShowModel();
            return;
        }

        var tree = new ModelPickerModel(providers, active, activeModel);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var current = _settings.Current;
            var currentModel = current.DisplayModel ?? "provider default";
            var currentReasoning = RuntimeModelSettings.FormatReasoning(current.Reasoning);

            if (picker.ChooseModel(tree, currentModel, currentReasoning) != PickerExit.Chosen)
            {
                ShowModel("model unchanged");
                return;
            }

            var node = tree.Current!;
            var provider = node.Provider;
            var listed = node.Model!;

            ReasoningEffort? level = current.Reasoning;
            var levelChosen = false;
            if (ReasoningStepModel.IsNeeded(listed))
            {
                // Ollama lists capabilities only; the thinking levels need /api/show (Copilot's list has them).
                var detailed = listed;
                try
                {
                    detailed = await WithLookupAsync(
                        token => _catalog.GetAsync(provider, listed.Id, false, token), ct).ConfigureAwait(false) ?? listed;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException)
                {
                    _ui.Info($"model details unavailable ({Reason(ex)}).");
                }

                var step = new ReasoningStepModel(provider, detailed, current.Reasoning,
                    (name, model, effort) => _catalog.CheckReasoning(name, model, effort));
                var stepExit = picker.ChooseReasoning(step, currentReasoning);
                if (stepExit == PickerExit.Back)
                    continue;
                if (stepExit != PickerExit.Chosen)
                {
                    ShowModel("model unchanged");
                    return;
                }

                level = step.Selected.Level;
                levelChosen = level != current.Reasoning;
            }

            var arg = $"{provider}/{listed.Id}" + (levelChosen ? " " + (level is null ? "default" : RuntimeModelSettings.FormatReasoning(level)) : string.Empty);
            await HandleModelAsync(arg, ct).ConfigureAwait(false);
            return;
        }
    }

    /// <summary>One provider's list, or the single error line to print. Cancellation propagates.</summary>
    private async Task<(IReadOnlyList<ProviderModelInfo>? Models, string? Error)> FetchAsync(
        string provider, bool refresh, CancellationToken ct)
    {
        try
        {
            return (await _catalog.ListAsync(provider, refresh, ct).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            return (null, ModelListFormatter.Clean(ex.Message));
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
        {
            return (null, $"could not list {provider} models: {Reason(ex)}");
        }
    }

    /// <summary>Prints the detail table and the reasoning table of one model.</summary>
    private async Task ShowDetailAsync(string provider, ProviderModelInfo listed, bool refresh, CancellationToken ct)
    {
        var detailed = listed;
        // List-complete providers (copilot, mistral) already carry full context and reasoning metadata
        // in the list response; avoid a redundant second refresh when HandleModelsAsync just fetched it.
        if (!refresh || !ModelListFormatter.IsListCompleteProvider(provider))
        {
            try
            {
                // Ollama: the list carries capabilities only; context and thinking levels need /api/show.
                detailed = await _catalog.GetAsync(provider, listed.Id, refresh, ct).ConfigureAwait(false) ?? listed;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException)
            {
                _ui.Info($"model details unavailable ({Reason(ex)}).");
            }
        }

        SpectreWidgets.WriteWidget(_ui.RenderConsole, ModelListFormatter.BuildDetailTable(provider, detailed));
        if (ModelListFormatter.BuildReasoningTable(_catalog, provider, detailed) is { } reasoning)
            SpectreWidgets.WriteWidget(_ui.RenderConsole, reasoning);
    }

    /// <summary>Bare <c>/model</c>: the detail of the active model; a failed lookup is one dim line.</summary>
    private async Task ShowActiveModelDetailAsync(CancellationToken ct)
    {
        var (provider, model) = ActiveProviderAndModel();
        if (model is null || !_catalog.CanList(provider))
            return;

        try
        {
            var detail = await WithLookupAsync(
                token => _catalog.GetAsync(provider, model, false, token), ct).ConfigureAwait(false);
            if (detail is null)
            {
                _ui.Info($"model details unavailable ({provider} does not list '{ModelListFormatter.Clean(model)}').");
                return;
            }

            await ShowDetailAsync(provider, detail, refresh: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException)
        {
            _ui.Info($"model details unavailable ({Reason(ex)}).");
        }
    }

    // ------------------------------------------------------------------ /model validation and notices

    /// <summary>
    /// Checks the requested model against the provider's list before the switch. Returns
    /// <see langword="false"/> when the request was refused (an error is printed and nothing changes).
    /// A list that could not be fetched never blocks: one warning, then the switch proceeds.
    /// </summary>
    private async Task<bool> ValidateRequestedModelAsync(string requested, CancellationToken ct)
    {
        var (provider, parsed) = _catalog.ParseProviderAndModel(requested);
        var effective = string.IsNullOrWhiteSpace(parsed) ? _catalog.GetDefaultModel(provider) : parsed;
        if (string.IsNullOrWhiteSpace(effective))
            return true;

        // Missing credentials (and a catalog that is not wired) are reported by the switch itself.
        if (!_catalog.CanList(provider))
            return true;

        IReadOnlyList<ProviderModelInfo> list;
        try
        {
            list = await WithLookupAsync(token => _catalog.ListAsync(provider, false, token), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException)
        {
            _ui.Warning($"could not verify '{ModelListFormatter.Clean(effective)}' ({Reason(ex)}); switching anyway.");
            return true;
        }

        var verdict = ModelAvailability.Evaluate(provider, effective, list);
        switch (verdict.Kind)
        {
            case ModelAvailabilityKind.Available:
                return true;

            case ModelAvailabilityKind.Unverifiable:
                _ui.Warning($"could not verify '{ModelListFormatter.Clean(effective)}' (no chat models were listed); switching anyway.");
                return true;

            case ModelAvailabilityKind.NotChat:
                _ui.Error(ModelAvailability.NotChatMessage(verdict.Model!));
                return false;

            default:
                var closest = verdict.Closest.Count == 0 ? string.Empty : $" Closest: {string.Join(", ", verdict.Closest)}.";
                _ui.Error($"'{ModelListFormatter.Clean(effective)}' is not offered by {provider}.{closest} Run /models {provider}.");
                return false;
        }
    }

    /// <summary>After a switch: reasoning checks for the new model, then the context-window hint.</summary>
    private async Task ShowModelNoticesAsync(string requested, bool switched, bool reasoningGiven, CancellationToken ct)
    {
        var (provider, parsed) = _catalog.ParseProviderAndModel(requested);
        var model = string.IsNullOrWhiteSpace(parsed) ? _catalog.GetDefaultModel(provider) : parsed;
        if (string.IsNullOrWhiteSpace(model) || !_catalog.CanList(provider))
            return;

        // The model is already live: cancellation only skips the notices, it never reports "cancelled".
        try
        {
            var info = await WithLookupAsync(token => _catalog.GetAsync(provider, model, false, token), ct).ConfigureAwait(false);
            if (info is null)
                return;

            var level = _settings.Current.Reasoning;
            if (level is not null && (switched || reasoningGiven))
                PrintNotice(ModelListFormatter.ReasoningNotice(info.Id, level, _catalog.CheckReasoning(provider, info, level), stranded: switched && !reasoningGiven));

            if (switched && ModelListFormatter.ContextHint(provider, info, _settings.Current.MaxContextTokens) is { } hint)
                _ui.Info(hint);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or TimeoutException or InvalidOperationException)
        {
            // Notices are best-effort: an unreachable provider is silent here (unknown, not evidence).
        }
    }

    /// <summary>Checks <paramref name="level"/> against the active model for <c>/reasoning</c>.</summary>
    private async Task ShowReasoningNoticeAsync(string? displayModel, ReasoningEffort? level, bool stranded, CancellationToken ct)
    {
        var (provider, parsed) = _catalog.ParseProviderAndModel(displayModel);
        var model = string.IsNullOrWhiteSpace(parsed) ? _catalog.GetDefaultModel(provider) : parsed;
        if (string.IsNullOrWhiteSpace(model) || !_catalog.CanList(provider))
            return;

        try
        {
            var info = await WithLookupAsync(token => _catalog.GetAsync(provider, model, false, token), ct).ConfigureAwait(false);
            if (info is not null)
                PrintNotice(ModelListFormatter.ReasoningNotice(info.Id, level, _catalog.CheckReasoning(provider, info, level), stranded));
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or TimeoutException or InvalidOperationException)
        {
            // A failed lookup stays silent (Q18b): "could not look" is not evidence about the model.
        }
    }

    private void PrintNotice(ModelListFormatter.Notice? notice)
    {
        if (notice is null)
            return;
        if (notice.IsWarning)
            _ui.Warning(notice.Text);
        else
            _ui.Info(notice.Text);
    }

    /// <summary>Runs one provider lookup under <see cref="LookupTimeout"/>; a timeout becomes a <see cref="TimeoutException"/>.</summary>
    private static async Task<T> WithLookupAsync<T>(Func<CancellationToken, Task<T>> lookup, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(LookupTimeout);
        try
        {
            return await lookup(cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"timed out after {LookupTimeout.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture)} s");
        }
    }

    /// <summary>The provider and model id of the active model (the provider default model when none is named).</summary>
    private (string Provider, string? Model) ActiveProviderAndModel()
    {
        var (provider, model) = _catalog.ParseProviderAndModel(_settings.Current.DisplayModel);
        return (provider, string.IsNullOrWhiteSpace(model) ? _catalog.GetDefaultModel(provider) : model);
    }

    /// <summary>A short, single-line, credential-free reason taken from a lookup failure.</summary>
    private static string Reason(Exception ex)
    {
        var text = ModelListFormatter.Clean(ex.Message).Trim();
        if (text.Length == 0)
            return "request failed";
        return text.Length > 100 ? text[..100] + "…" : text;
    }

    private void ApplyReasoning(ReasoningEffort? level)
    {
        if (_setReasoning is not null)
            _setReasoning(level);
        else
            _settings.SetReasoning(level);
    }

    private void ShowModel(string? note = null)
    {
        var current = _settings.Current;
        var model = current.DisplayModel ?? "provider default";
        var text = note is null
            ? $"model: {model} · reasoning: {RuntimeModelSettings.FormatReasoning(current.Reasoning)}"
            : $"{note}: {model} · reasoning: {RuntimeModelSettings.FormatReasoning(current.Reasoning)}";
        _ui.Info(text);
    }

    private void ShowContextWindow(int tokens)
        => _ui.Info($"context window: {tokens.ToString("n0")} tokens (compacts at ~{(long)(tokens * (_compactionThreshold?.Invoke() ?? ConsoleUi.DefaultCompactionThreshold)):n0})");

    /// <summary>
    /// Appends the session event for an applied change. The live setting is already changed, so
    /// this is best-effort bookkeeping and deliberately ignores the command's cancellation.
    /// </summary>
    private Task RecordAsync(string setting, string? previous, string? current)
        => _recordChange is null ? Task.CompletedTask : _recordChange(setting, previous, current, CancellationToken.None);

    private static string[] Split(string? arg)
        => string.IsNullOrWhiteSpace(arg) ? [] : arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static bool IsRecoverable(Exception ex)
        => SessionCommandErrors.IsRecoverable(ex) || ex is HttpRequestException or TimeoutException;
}
