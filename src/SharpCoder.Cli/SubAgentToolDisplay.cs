using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SharpCoder.Cli;

/// <summary>
/// CLI-only parsing for the five sub-agent tools. Produces the compact subject/metrics pair and
/// start-time subjects without trusting tool output: every JSON parse is guarded and falls back
/// to a safe generic representation. Tool results, tasks and model names are all untrusted model
/// data, so they are flattened to one safe line before becoming Spectre markup or raw ANSI.
/// </summary>
internal static class SubAgentToolDisplay
{
    internal static readonly HashSet<string> ToolNames = new(StringComparer.Ordinal)
    {
        "start_sub_agent",
        "await_sub_agents",
        "get_sub_agent_status",
        "list_sub_agent_models",
        "cancel_sub_agent",
    };

    public static bool IsSubAgentTool(string name) => ToolNames.Contains(name);

    /// <summary>Start-time subject for the in-flight compact tool row.</summary>
    public static CompactSubject StartSubject(string toolName, IReadOnlyDictionary<string, object?> args)
    {
        return toolName switch
        {
            "start_sub_agent" => CompactSubject.Plain(StartTask(args)),
            "await_sub_agents" => CompactSubject.Plain(AwaitIds(args)),
            "get_sub_agent_status" => CompactSubject.Plain(StatusId(args)),
            "list_sub_agent_models" => CompactSubject.Plain(string.Empty),
            "cancel_sub_agent" => CompactSubject.Plain(CancelId(args)),
            _ => CompactSubject.Plain(string.Empty),
        };
    }

    /// <summary>
    /// Parses one sub-agent tool result into its finished compact line. Never throws: malformed
    /// JSON, missing fields, and unknown statuses all degrade to a safe textual representation.
    /// </summary>
    public static (CompactSubject Subject, string Metrics, bool Failed) Result(
        string toolName,
        IReadOnlyDictionary<string, object?> args,
        string? result)
    {
        var json = TryParse(result);
        return toolName switch
        {
            "start_sub_agent" => StartResult(json, args),
            "await_sub_agents" => AwaitResult(json),
            "get_sub_agent_status" => StatusResult(json, args),
            "list_sub_agent_models" => ModelsResult(json),
            "cancel_sub_agent" => CancelResult(json),
            _ => (CompactSubject.Plain(string.Empty), string.Empty, false),
        };
    }

    private static (CompactSubject, string, bool) StartResult(
        JsonElement? json,
        IReadOnlyDictionary<string, object?> args)
    {
        if (IsError(json, out var error))
            return (CompactSubject.Plain(string.Empty), error, true);

        var id = Sanitize(String(json, "id"));
        var model = Sanitize(String(json, "model") ?? ToolDisplayFormatters.Argument(args, "model"));
        var task = Sanitize(String(json, "task") ?? ToolDisplayFormatters.Argument(args, "task"));
        if (string.IsNullOrEmpty(id))
            return (CompactSubject.Plain(task), "unrecognized result", true);

        var subject = CompactSubject.Plain($"{id}{(model.Length == 0 ? string.Empty : " (" + model + ")")}: {task}");
        return (subject, "started", false);
    }

    private static (CompactSubject, string, bool) AwaitResult(JsonElement? json)
    {
        if (IsError(json, out var error))
            return (CompactSubject.Plain(string.Empty), error, true);

        if (!TryArray(json, out var results))
            return (CompactSubject.Plain(string.Empty), string.Empty, false);

        var ok = 0;
        var failed = 0;
        long input = 0;
        long output = 0;
        foreach (var item in results.EnumerateArray())
        {
            var status = String(item, "status");
            if (string.Equals(status, "Completed", StringComparison.OrdinalIgnoreCase))
                ok++;
            else if (status is not null)
                failed++;
            input += Number(item, "input_tokens") + Number(item, "inputTokens");
            output += Number(item, "output_tokens") + Number(item, "outputTokens");
        }

        var total = ok + failed;
        var subject = total == 0 ? CompactSubject.Plain("no results") : CompactSubject.Plain($"{total} sub-agent{(total == 1 ? string.Empty : "s")}");
        var parts = new List<string> { $"{ok} ok" };
        if (failed > 0)
            parts.Add($"{failed} failed");
        if (input > 0 || output > 0)
            parts.Add($"{Compact(input)} in / {Compact(output)} out");
        return (subject, string.Join(" · ", parts), total > 0 && ok == 0);
    }

    private static (CompactSubject, string, bool) StatusResult(
        JsonElement? json,
        IReadOnlyDictionary<string, object?> args)
    {
        if (IsError(json, out var error))
            return (CompactSubject.Plain(string.Empty), error, true);

        if (json is { } element && element.ValueKind == JsonValueKind.Array)
        {
            var running = 0;
            var done = 0;
            foreach (var item in element.EnumerateArray())
            {
                if (string.Equals(String(item, "status"), "Running", StringComparison.OrdinalIgnoreCase))
                    running++;
                else
                    done++;
            }

            // A requested id that is absent from the manager returns an empty array.
            var requestedId = Sanitize(ToolDisplayFormatters.Argument(args, "id"));
            if (running + done == 0 && requestedId.Length > 0)
                return (CompactSubject.Plain(requestedId), "not found", true);

            return (CompactSubject.Plain(string.Empty),
                running > 0 ? $"{running} running, {done} done" : $"{done} done", false);
        }

        if (json is { } single && single.ValueKind == JsonValueKind.Object)
        {
            var id = Sanitize(String(single, "id"));
            var status = Sanitize(String(single, "status"));
            if (id.Length == 0)
                return (CompactSubject.Plain(string.Empty), "unrecognized result", true);
            return (CompactSubject.Plain(id),
                status.ToLowerInvariant(),
                string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase));
        }

        return (CompactSubject.Plain(string.Empty), "unrecognized result", true);
    }

    private static (CompactSubject, string, bool) ModelsResult(JsonElement? json)
    {
        if (IsError(json, out var error))
            return (CompactSubject.Plain(string.Empty), error, true);

        if (TryArray(json, out var models))
            return (CompactSubject.Plain(string.Empty), ModelCount(models), false);

        // Empty catalog: {"models":[],"message":"..."}
        if (json is { } element && element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty("models", out var nested) && nested.ValueKind == JsonValueKind.Array)
        {
            return (CompactSubject.Plain(string.Empty), ModelCount(nested), false);
        }

        return (CompactSubject.Plain(string.Empty), "default only", false);
    }

    private static string ModelCount(JsonElement models)
    {
        var count = models.GetArrayLength();
        return count == 0 ? "default only" : $"{count} model{(count == 1 ? string.Empty : "s")}";
    }

    private static (CompactSubject, string, bool) CancelResult(JsonElement? json)
    {
        if (IsError(json, out var error))
            return (CompactSubject.Plain(string.Empty), error, true);

        var id = Sanitize(String(json, "id"));
        var status = Sanitize(String(json, "status")).ToLowerInvariant();
        if (id.Length == 0)
            return (CompactSubject.Plain(string.Empty), "unrecognized result", true);
        return (CompactSubject.Plain(id),
            status.Length == 0 ? "cancelled" : status,
            false);
    }

    // ---------------------------------------------------------------- argument helpers

    private static string StartTask(IReadOnlyDictionary<string, object?> args)
    {
        var task = Sanitize(ToolDisplayFormatters.Argument(args, "task"));
        var model = Sanitize(ToolDisplayFormatters.Argument(args, "model"));
        return model.Length == 0 ? task : $"{model}: {task}";
    }

    private static string AwaitIds(IReadOnlyDictionary<string, object?> args)
    {
        var ids = Sanitize(ToolDisplayFormatters.Argument(args, "ids"));
        return ids.Length == 0 ? "all running" : ids;
    }

    private static string StatusId(IReadOnlyDictionary<string, object?> args)
    {
        var id = Sanitize(ToolDisplayFormatters.Argument(args, "id"));
        return id.Length == 0 ? "all" : id;
    }

    private static string CancelId(IReadOnlyDictionary<string, object?> args)
    {
        var id = Sanitize(ToolDisplayFormatters.Argument(args, "id"));
        return id.Length == 0 ? "?" : id;
    }

    // ---------------------------------------------------------------- JSON helpers

    private static JsonElement? TryParse(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
            return null;
        try
        {
            using var document = JsonDocument.Parse(result);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryArray(JsonElement? json, out JsonElement array)
    {
        if (json is { } element && element.ValueKind == JsonValueKind.Array)
        {
            array = element;
            return true;
        }
        array = default;
        return false;
    }

    private static bool IsError(JsonElement? json, out string error)
    {
        var message = String(json, "error");
        if (!string.IsNullOrWhiteSpace(message))
        {
            error = message!;
            return true;
        }
        error = string.Empty;
        return false;
    }

    /// <summary>
    /// Removes terminal-control characters from model-controlled text before it reaches a raw
    /// ANSI transient frame or a Spectre markup column. Newlines are collapsed to spaces so a
    /// value cannot break out of its row.
    /// </summary>
    private static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var result = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '\r' or '\n' or '\t')
                result.Append(' ');
            else if (char.IsControl(ch))
                continue;
            else
                result.Append(ch);
        }
        return result.ToString();
    }

    private static string? String(JsonElement? json, string property)
    {
        if (json is not { } element || element.ValueKind != JsonValueKind.Object)
            return null;
        if (!element.TryGetProperty(property, out var value))
            return null;
        return value.ValueKind switch
        {
            // GetString() can throw on an invalid escaped surrogate; the compact renderer must
            // never throw while formatting untrusted tool output.
            JsonValueKind.String => SafeGetString(value),
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    private static string? SafeGetString(JsonElement value)
    {
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static long Number(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }
        return value.TryGetInt64(out var number) ? number : 0;
    }

    private static string Compact(long value)
    {
        if (value >= 1_000_000)
            return (value / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "m";
        if (value >= 1_000)
            return (value / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "k";
        return value.ToString(CultureInfo.InvariantCulture);
    }
}