using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace SharpCoder.Cli;

/// <summary>
/// REPL commands that change the model settings while the process runs:
/// <c>/model [name] [reasoning]</c>, <c>/reasoning [level]</c> and <c>/context-window [tokens]</c>.
/// Used without an argument each command shows its current value. The settings are live for
/// the whole process: they are not written to <c>config.yaml</c> (use <c>/config save</c>) and
/// are never stored in a session file. Errors are reported through the injected console so a
/// failed command never terminates the REPL.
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
    Action<string>? markLive = null)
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

    /// <summary>
    /// Handles <c>/model [name] [reasoning]</c>. The combined form is atomic: an invalid
    /// reasoning level is reported and the model is left unchanged.
    /// </summary>
    public async Task HandleModelAsync(string? arg, CancellationToken ct = default)
    {
        var parts = Split(arg);
        if (parts.Length == 0)
        {
            ShowModel();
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
        if (switched)
            await RecordAsync("model", previous.DisplayModel, _settings.Current.DisplayModel).ConfigureAwait(false);
        if (parts.Length == 2)
            await RecordAsync("reasoning", RuntimeModelSettings.FormatReasoning(previous.Reasoning),
                RuntimeModelSettings.FormatReasoning(reasoning)).ConfigureAwait(false);

        ShowModel(switched ? null : "model unchanged");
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
