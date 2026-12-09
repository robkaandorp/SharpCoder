using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace SharpCoder.Cli;

/// <summary>
/// CLI-only interactive question tool (<c>ask_user</c>) registered through
/// <see cref="AgentOptions.CustomTools"/> when an interactive terminal is available.
/// Sub-agents never inherit <c>CustomTools</c>, and non-interactive/redirected/<c>--raw</c> runs
/// omit the tool completely.
/// </summary>
internal sealed class UserQuestionTools
{
    public const string AskUserToolName = "ask_user";

    private readonly IUserQuestionPrompter _prompter;
    private readonly Func<UserQuestionRequest, UserQuestionResult, CancellationToken, Task>? _recordEvent;
    private readonly IReadOnlyList<AITool> _tools;
    private readonly Func<CancellationTokenSource?>? _turnCancellationSource;

    public UserQuestionTools(
        IUserQuestionPrompter prompter,
        Func<UserQuestionRequest, UserQuestionResult, CancellationToken, Task>? recordEvent = null,
        Func<CancellationTokenSource?>? turnCancellationSource = null)
    {
        _prompter = prompter ?? throw new ArgumentNullException(nameof(prompter));
        _recordEvent = recordEvent;
        _turnCancellationSource = turnCancellationSource;
        _tools =
        [
            AIFunctionFactory.Create(
                AskUserAsync,
                AskUserToolName,
                "Ask the human user one structured interactive question mid-turn and receive a JSON answer. " +
                "Supported types: 'confirm' (Yes/No/Cancel), 'single_select' (2..20 options), " +
                "'multi_select' (2..20 options with checkboxes), and 'text' (free-text input). " +
                "Question body supports Markdown. Never ask for passwords, tokens, or secrets."),
        ];
    }

    /// <summary>True when an interactive human user can answer prompts.</summary>
    public bool Enabled => _prompter.IsAvailable;

    /// <summary>Tools to register through <c>AgentOptions.CustomTools</c>.</summary>
    public IReadOnlyList<AITool> Tools => Enabled ? _tools : Array.Empty<AITool>();

    /// <summary>Concise system-prompt guidance appended only when <see cref="Enabled"/> is true.</summary>
    public string CustomInstructions => Enabled
        ? "# Interactive user questions\n" +
          "You have the `ask_user` tool to ask the human structured clarifying questions mid-turn " +
          "(`confirm`, `single_select`, `multi_select`, or `text`). Use it when a genuine ambiguity, " +
          "architectural tradeoff, or high-impact decision requires the user's input — do not overuse it " +
          "for facts you can inspect from the workspace. Never use `ask_user` to ask for passwords, API keys, " +
          "or other secrets (answers are stored in conversation history). If the result has " +
          "`\"status\":\"cancelled\"`, respect the dismissal and either proceed conservatively or ask what the user prefers."
        : string.Empty;

    /// <summary>Model-facing entry point for <c>ask_user</c>.</summary>
    public async Task<string> AskUserAsync(
        [Description("Question type: 'confirm' (Yes/No/Cancel), 'single_select', 'multi_select', or 'text'.")]
        string type,
        [Description("Main question prompt shown inside a prominent panel. Supports Markdown (bold, lists, inline code, fenced code blocks, tables).")]
        string question,
        [Description("Optional short heading shown in the panel border (max 80 chars).")]
        string? title = null,
        [Description("Choices for 'single_select' and 'multi_select' (2..20 items). Ignored for 'confirm' and 'text'.")]
        IReadOnlyList<QuestionOptionInput>? options = null,
        [Description("Optional default: 'yes'/'no' for confirm, an option id/label for single_select, or initial text for text.")]
        string? defaultValue = null,
        [Description("For 'single_select' and 'multi_select': include an 'Other…' choice for custom text input. Defaults to true.")]
        bool allowOther = true,
        [Description("Allow the user to dismiss/cancel the question with Esc. Defaults to true.")]
        bool allowCancel = true,
        [Description("For 'multi_select': minimum required selections (default 0).")]
        int? minSelections = null,
        [Description("For 'multi_select': maximum allowed selections (null = unlimited).")]
        int? maxSelections = null,
        [Description("For 'text': allow multiline input (Shift+Enter / Ctrl+J / Ctrl+E editor). Defaults to false.")]
        bool multiline = false,
        [Description("For 'text': allow submitting an empty string. Defaults to false.")]
        bool allowEmpty = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_prompter.IsAvailable)
        {
            return "{\"status\":\"cancelled\",\"type\":\"unknown\",\"reason\":\"Interactive prompting is unavailable in this environment.\"}";
        }

        var (request, error) = QuestionRequestValidator.TryValidate(
            type: type,
            question: question,
            title: title,
            options: options,
            defaultValue: defaultValue,
            allowOther: allowOther,
            allowCancel: allowCancel,
            minSelections: minSelections,
            maxSelections: maxSelections,
            multiline: multiline,
            allowEmpty: allowEmpty);

        if (error is not null || request is null)
        {
            var fallbackSubject = QuestionRequestValidator.SanitizeSingleLine(title ?? question ?? type, 60).Trim();
            SessionArtifactFactsContext.PublishQuestion(new UserQuestionRenderFacts(
                Subject: fallbackSubject.Length == 0 ? "invalid" : fallbackSubject,
                AnswerSummary: "invalid arguments",
                Cancelled: true));
            return error ?? "Invalid ask_user arguments.";
        }

        UserQuestionResult result;
        try
        {
            result = await _prompter.AskAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The rich prompt reads Ctrl+C as a key (the OS does not cancel the token). Translate
            // that key into the owning turn's cancellation so no further model/tool round runs,
            // then preserve the cancellation identity expected by the agent loop.
            try { _turnCancellationSource?.Invoke()?.Cancel(); } catch { }
            throw;
        }

        SessionArtifactFactsContext.PublishQuestion(new UserQuestionRenderFacts(
            Subject: request.DisplaySubject,
            AnswerSummary: result.ToCompactSummary(),
            Cancelled: result.Status == UserQuestionStatus.Cancelled));

        if (_recordEvent is not null)
        {
            try
            {
                await _recordEvent(request, result, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Event logging is best-effort and must never fail a completed user answer.
            }
        }

        return result.ToJson();
    }
}
