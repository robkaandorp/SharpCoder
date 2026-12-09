using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SharpCoder.Cli;

/// <summary>Structured prompt kinds supported by <c>ask_user</c>.</summary>
internal enum UserQuestionKind
{
    Confirm,
    SingleSelect,
    MultiSelect,
    Text,
}

/// <summary>Outcome of a single user question prompt.</summary>
internal enum UserQuestionStatus
{
    Answered,
    Cancelled,
}

/// <summary>Model-supplied option descriptor for <c>single_select</c> and <c>multi_select</c>.</summary>
internal sealed record QuestionOptionInput(
    [property: Description("Short visible option label (required, max 120 chars).")]
    string Label,
    [property: Description("Stable machine-readable option id. Defaults to label when omitted.")]
    string? Id = null,
    [property: Description("Optional secondary explanation or hint (max 240 chars).")]
    string? Description = null,
    [property: Description("Highlight this option with a '(recommended)' tag.")]
    bool Recommended = false,
    [property: Description("Initial checked state for 'multi_select'.")]
    bool Selected = false);

/// <summary>Validated, sanitized option presented to the user.</summary>
internal sealed record UserQuestionOption(
    string Id,
    string Label,
    string? Description,
    bool Recommended,
    bool Selected);

/// <summary>Validated, bounded request passed to <see cref="IUserQuestionPrompter"/>.</summary>
internal sealed record UserQuestionRequest(
    UserQuestionKind Kind,
    string Question,
    string? Title,
    IReadOnlyList<UserQuestionOption> Options,
    string? DefaultValue,
    bool AllowOther,
    bool AllowCancel,
    int MinSelections,
    int? MaxSelections,
    bool Multiline,
    bool AllowEmpty)
{
    /// <summary>Short subject line for compact tool rows and event logs.</summary>
    public string DisplaySubject
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Title))
                return Title;
            var firstLine = Question.Split('\n', 2)[0].Trim();
            return firstLine.Length <= 80 ? firstLine : firstLine[..79] + "…";
        }
    }

    /// <summary>Canonical wire name of <see cref="Kind"/>.</summary>
    public string KindWireName => Kind switch
    {
        UserQuestionKind.Confirm => "confirm",
        UserQuestionKind.SingleSelect => "single_select",
        UserQuestionKind.MultiSelect => "multi_select",
        UserQuestionKind.Text => "text",
        _ => "unknown",
    };

    /// <summary>Human-friendly badge shown in the panel header.</summary>
    public string KindDisplayBadge => Kind switch
    {
        UserQuestionKind.Confirm => "confirm",
        UserQuestionKind.SingleSelect => "single-select",
        UserQuestionKind.MultiSelect => "multi-select",
        UserQuestionKind.Text => Multiline ? "multiline text" : "text",
        _ => "question",
    };
}

/// <summary>Structured answer returned by <see cref="IUserQuestionPrompter"/>.</summary>
internal sealed record UserQuestionResult
{
    public const string OtherOptionId = "__other__";

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public required UserQuestionStatus Status { get; init; }
    public required UserQuestionKind Kind { get; init; }
    public bool? ConfirmValue { get; init; }
    public string? SelectedValue { get; init; }
    public string? SelectedLabel { get; init; }
    public bool IsOther { get; init; }
    public IReadOnlyList<string>? SelectedValues { get; init; }
    public IReadOnlyList<string>? SelectedLabels { get; init; }
    public string? CustomText { get; init; }
    public string? TextValue { get; init; }
    public bool WasTruncated { get; init; }
    public string? CancelReason { get; init; }

    public static UserQuestionResult Cancelled(UserQuestionKind kind, string? reason = null) => new()
    {
        Status = UserQuestionStatus.Cancelled,
        Kind = kind,
        CancelReason = reason ?? "The user dismissed this question without answering.",
    };

    public static UserQuestionResult Confirm(bool value) => new()
    {
        Status = UserQuestionStatus.Answered,
        Kind = UserQuestionKind.Confirm,
        ConfirmValue = value,
        SelectedLabel = value ? "Yes" : "No",
    };

    public static UserQuestionResult SingleOption(UserQuestionOption option) => new()
    {
        Status = UserQuestionStatus.Answered,
        Kind = UserQuestionKind.SingleSelect,
        SelectedValue = option.Id,
        SelectedLabel = option.Label,
        IsOther = false,
    };

    public static UserQuestionResult SingleOther(string customText, bool truncated = false) => new()
    {
        Status = UserQuestionStatus.Answered,
        Kind = UserQuestionKind.SingleSelect,
        SelectedValue = OtherOptionId,
        SelectedLabel = "Other",
        IsOther = true,
        CustomText = customText,
        WasTruncated = truncated,
    };

    public static UserQuestionResult Multi(
        IReadOnlyList<UserQuestionOption> selectedOptions,
        string? customText = null,
        bool truncated = false)
    {
        var values = selectedOptions.Select(o => o.Id).ToList();
        var labels = selectedOptions.Select(o => o.Label).ToList();
        if (!string.IsNullOrEmpty(customText))
        {
            values.Add(OtherOptionId);
            labels.Add("Other");
        }
        return new()
        {
            Status = UserQuestionStatus.Answered,
            Kind = UserQuestionKind.MultiSelect,
            SelectedValues = values,
            SelectedLabels = labels,
            CustomText = string.IsNullOrEmpty(customText) ? null : customText,
            WasTruncated = truncated,
        };
    }

    public static UserQuestionResult Text(string value, bool truncated = false) => new()
    {
        Status = UserQuestionStatus.Answered,
        Kind = UserQuestionKind.Text,
        TextValue = value,
        WasTruncated = truncated,
    };

    /// <summary>Compact, deterministic JSON returned to the model as the tool result.</summary>
    public string ToJson()
    {
        var type = Kind switch
        {
            UserQuestionKind.Confirm => "confirm",
            UserQuestionKind.SingleSelect => "single_select",
            UserQuestionKind.MultiSelect => "multi_select",
            UserQuestionKind.Text => "text",
            _ => "unknown",
        };

        if (Status == UserQuestionStatus.Cancelled)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["status"] = "cancelled",
                ["type"] = type,
                ["reason"] = CancelReason ?? "The user dismissed this question without answering.",
            }, CompactJson);
        }

        var payload = new Dictionary<string, object?>
        {
            ["status"] = "answered",
            ["type"] = type,
        };

        switch (Kind)
        {
            case UserQuestionKind.Confirm:
                payload["value"] = ConfirmValue == true;
                payload["label"] = ConfirmValue == true ? "Yes" : "No";
                break;

            case UserQuestionKind.SingleSelect:
                payload["value"] = SelectedValue ?? string.Empty;
                payload["label"] = SelectedLabel ?? string.Empty;
                payload["is_other"] = IsOther;
                if (IsOther)
                    payload["custom_text"] = CustomText ?? string.Empty;
                if (WasTruncated)
                    payload["truncated"] = true;
                break;

            case UserQuestionKind.MultiSelect:
                payload["values"] = SelectedValues ?? Array.Empty<string>();
                payload["labels"] = SelectedLabels ?? Array.Empty<string>();
                payload["custom_text"] = CustomText;
                if (WasTruncated)
                    payload["truncated"] = true;
                // Keep explicit null for custom_text so the model always sees the field.
                return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = false });

            case UserQuestionKind.Text:
                payload["value"] = TextValue ?? string.Empty;
                if (WasTruncated)
                    payload["truncated"] = true;
                break;
        }

        return JsonSerializer.Serialize(payload, CompactJson);
    }

    /// <summary>Short, single-line summary for compact tool rows and <c>events.jsonl</c>.</summary>
    public string ToCompactSummary(int maxChars = 48)
    {
        if (Status == UserQuestionStatus.Cancelled)
            return "cancelled";

        string raw = Kind switch
        {
            UserQuestionKind.Confirm => ConfirmValue == true ? "Yes" : "No",
            UserQuestionKind.SingleSelect => IsOther
                ? $"Other: {SingleLinePreview(CustomText)}"
                : SingleLinePreview(SelectedLabel),
            UserQuestionKind.MultiSelect => FormatMultiSummary(),
            UserQuestionKind.Text => FormatTextSummary(),
            _ => "answered",
        };

        return raw.Length <= maxChars ? raw : raw[..Math.Max(1, maxChars - 1)] + "…";
    }

    private string FormatMultiSummary()
    {
        var count = SelectedValues?.Count ?? 0;
        if (count == 0)
            return "none selected";
        if (count == 1)
        {
            if (CustomText is { Length: > 0 } custom && SelectedValues?[0] == OtherOptionId)
                return $"Other: {SingleLinePreview(custom)}";
            return SingleLinePreview(SelectedLabels?[0]);
        }
        return $"{count} selected";
    }

    private string FormatTextSummary()
    {
        var preview = SingleLinePreview(TextValue);
        return preview.Length == 0 ? "(empty)" : $"\"{preview}\"";
    }

    private static string SingleLinePreview(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var sb = new StringBuilder(Math.Min(text.Length, 120));
        var prevSpace = false;
        foreach (var ch in text)
        {
            if (sb.Length >= 120)
                break;
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
        return sb.ToString().Trim();
    }
}

/// <summary>Validates, bounds, and sanitizes <c>ask_user</c> tool arguments.</summary>
internal static class QuestionRequestValidator
{
    public const int MaxTitleChars = 80;
    public const int MaxQuestionChars = 4_000;
    public const int MinOptions = 2;
    public const int MaxOptions = 20;
    public const int MaxOptionIdChars = 64;
    public const int MaxOptionLabelChars = 120;
    public const int MaxOptionDescriptionChars = 240;
    public const int MaxDefaultValueChars = 2_000;
    public const int MaxAnswerChars = 16_384;

    public static (UserQuestionRequest? Request, string? Error) TryValidate(
        string? type,
        string? question,
        string? title = null,
        IReadOnlyList<QuestionOptionInput>? options = null,
        string? defaultValue = null,
        bool allowOther = true,
        bool allowCancel = true,
        int? minSelections = null,
        int? maxSelections = null,
        bool multiline = false,
        bool allowEmpty = false)
    {
        if (!TryParseKind(type, out var kind))
        {
            return (null,
                "Invalid ask_user arguments: 'type' must be one of 'confirm', 'single_select', 'multi_select', or 'text'.");
        }

        var cleanQuestion = SanitizeMultiline(question, MaxQuestionChars).Trim();
        if (cleanQuestion.Length == 0)
            return (null, "Invalid ask_user arguments: 'question' is required and cannot be blank.");

        var cleanTitle = string.IsNullOrWhiteSpace(title)
            ? null
            : SanitizeSingleLine(title, MaxTitleChars).Trim();
        if (cleanTitle is { Length: 0 })
            cleanTitle = null;

        var validatedOptions = Array.Empty<UserQuestionOption>() as IReadOnlyList<UserQuestionOption>;
        if (kind is UserQuestionKind.SingleSelect or UserQuestionKind.MultiSelect)
        {
            if (options is null || options.Count < MinOptions || options.Count > MaxOptions)
            {
                return (null,
                    $"Invalid ask_user arguments: '{type!.Trim()}' requires between {MinOptions} and {MaxOptions} options.");
            }

            var list = new List<UserQuestionOption>(options.Count);
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < options.Count; i++)
            {
                var opt = options[i];
                if (opt is null)
                    return (null, $"Invalid ask_user arguments: option at index {i} cannot be null.");

                var label = SanitizeSingleLine(opt.Label, MaxOptionLabelChars).Trim();
                if (label.Length == 0)
                    return (null, $"Invalid ask_user arguments: option at index {i} must have a non-blank label.");

                var explicitId = !string.IsNullOrWhiteSpace(opt.Id);
                var rawId = explicitId ? opt.Id! : label;
                var id = SanitizeSingleLine(rawId, MaxOptionIdChars).Trim();
                if (id.Length == 0)
                    id = $"option_{i + 1}";

                if (string.Equals(id, UserQuestionResult.OtherOptionId, StringComparison.OrdinalIgnoreCase))
                {
                    return (null,
                        $"Invalid ask_user arguments: option id '{UserQuestionResult.OtherOptionId}' is reserved for 'Other'.");
                }

                if (!seenIds.Add(id))
                {
                    if (explicitId)
                        return (null, $"Invalid ask_user arguments: duplicate option id '{id}'.");

                    var suffix = 2;
                    var candidate = $"{id}_{suffix}";
                    while (!seenIds.Add(candidate))
                    {
                        suffix++;
                        candidate = $"{id}_{suffix}";
                    }
                    id = candidate;
                }

                var desc = string.IsNullOrWhiteSpace(opt.Description)
                    ? null
                    : SanitizeSingleLine(opt.Description, MaxOptionDescriptionChars).Trim();
                if (desc is { Length: 0 })
                    desc = null;

                list.Add(new UserQuestionOption(
                    Id: id,
                    Label: label,
                    Description: desc,
                    Recommended: opt.Recommended,
                    Selected: kind == UserQuestionKind.MultiSelect && opt.Selected));
            }
            validatedOptions = list;
        }

        var effectiveMin = 0;
        int? effectiveMax = null;
        if (kind == UserQuestionKind.MultiSelect)
        {
            var totalChoices = validatedOptions.Count + (allowOther ? 1 : 0);
            effectiveMin = minSelections ?? 0;
            effectiveMax = maxSelections;

            if (effectiveMin < 0)
                return (null, "Invalid ask_user arguments: 'minSelections' cannot be negative.");
            if (effectiveMin > totalChoices)
            {
                return (null,
                    $"Invalid ask_user arguments: 'minSelections' ({effectiveMin}) exceeds available choices ({totalChoices}).");
            }
            if (effectiveMax is { } max)
            {
                if (max < 1)
                    return (null, "Invalid ask_user arguments: 'maxSelections' must be at least 1.");
                if (max < effectiveMin)
                {
                    return (null,
                        $"Invalid ask_user arguments: 'maxSelections' ({max}) cannot be less than 'minSelections' ({effectiveMin}).");
                }
                if (max > totalChoices)
                    effectiveMax = totalChoices;
            }
        }

        string? normalizedDefault = null;
        if (!string.IsNullOrWhiteSpace(defaultValue))
        {
            if (kind == UserQuestionKind.Confirm)
            {
                normalizedDefault = defaultValue.Trim().ToLowerInvariant() switch
                {
                    "yes" or "y" or "true" => "yes",
                    "no" or "n" or "false" => "no",
                    _ => null,
                };
            }
            else if (kind == UserQuestionKind.Text)
            {
                normalizedDefault = multiline
                    ? SanitizeMultiline(defaultValue, MaxDefaultValueChars)
                    : SanitizeSingleLine(defaultValue, MaxDefaultValueChars);
            }
            else
            {
                normalizedDefault = SanitizeSingleLine(defaultValue, MaxOptionLabelChars).Trim();
            }
        }

        return (new UserQuestionRequest(
            Kind: kind,
            Question: cleanQuestion,
            Title: cleanTitle,
            Options: validatedOptions,
            DefaultValue: normalizedDefault,
            AllowOther: kind is UserQuestionKind.SingleSelect or UserQuestionKind.MultiSelect && allowOther,
            AllowCancel: allowCancel,
            MinSelections: effectiveMin,
            MaxSelections: effectiveMax,
            Multiline: kind == UserQuestionKind.Text && multiline,
            AllowEmpty: kind == UserQuestionKind.Text && allowEmpty), null);
    }

    public static bool TryParseKind(string? raw, out UserQuestionKind kind)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "confirm":
                kind = UserQuestionKind.Confirm;
                return true;
            case "single_select":
                kind = UserQuestionKind.SingleSelect;
                return true;
            case "multi_select":
                kind = UserQuestionKind.MultiSelect;
                return true;
            case "text":
                kind = UserQuestionKind.Text;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    /// <summary>Truncates user-supplied text to <see cref="MaxAnswerChars"/>.</summary>
    public static (string Text, bool Truncated) CapAnswer(string text)
    {
        if (text.Length <= MaxAnswerChars)
            return (text, false);
        return (text[..MaxAnswerChars], true);
    }

    /// <summary>Strips all terminal control characters and collapses CR/LF into spaces.</summary>
    public static string SanitizeSingleLine(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var stripped = StripAnsiEscapes(text);
        var sb = new StringBuilder(Math.Min(stripped.Length, maxChars));
        foreach (var ch in stripped)
        {
            if (sb.Length >= maxChars)
                break;
            if (char.IsControl(ch))
                sb.Append(' ');
            else
                sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>Preserves newlines and tabs while stripping ANSI escapes and all other control characters.</summary>
    public static string SanitizeMultiline(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var normalized = StripAnsiEscapes(text)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var sb = new StringBuilder(Math.Min(normalized.Length, maxChars));
        foreach (var ch in normalized)
        {
            if (sb.Length >= maxChars)
                break;
            if (ch == '\n' || ch == '\t' || !char.IsControl(ch))
                sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>Removes CSI/OSC/single-char ANSI escape sequences from untrusted text.</summary>
    internal static string StripAnsiEscapes(string text)
    {
        if (!text.Contains('\u001b', StringComparison.Ordinal))
            return text;

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\u001b')
            {
                sb.Append(text[i]);
                continue;
            }

            if (i + 1 >= text.Length)
                break;

            var next = text[i + 1];
            if (next == '[')
            {
                // CSI sequence: ESC [ ... final byte 0x40..0x7E
                i += 2;
                while (i < text.Length && (text[i] < '@' || text[i] > '~'))
                    i++;
            }
            else if (next == ']')
            {
                // OSC sequence: ESC ] ... BEL or ST (ESC \)
                i += 2;
                while (i < text.Length)
                {
                    if (text[i] == '\u0007')
                        break;
                    if (text[i] == '\u001b' && i + 1 < text.Length && text[i + 1] == '\\')
                    {
                        i++;
                        break;
                    }
                    i++;
                }
            }
            else
            {
                i++; // 2-byte ESC sequence
            }
        }
        return sb.ToString();
    }
}
