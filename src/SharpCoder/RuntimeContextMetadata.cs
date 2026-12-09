using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace SharpCoder;

/// <summary>
/// Reserved <see cref="AdditionalPropertiesDictionary"/> keys and safe readers/writers for
/// freeze-once runtime context metadata stored on canonical messages and tool results.
/// </summary>
internal static class RuntimeContextMetadata
{
    /// <summary>Frozen footer text stamped on a canonical User message or FunctionResultContent.</summary>
    internal const string FooterKey = "sharpcoder.runtime_context";

    /// <summary>Non-negative tool invocation duration in milliseconds (telemetry/replay convenience).</summary>
    internal const string ElapsedMsKey = "sharpcoder.elapsed_ms";

    /// <summary>Upper bound for reading a stored runtime footer string from untrusted/persisted JSON.</summary>
    internal const int MaxFooterLength = 1024;

    public static bool IsReservedKey(string key) =>
        string.Equals(key, FooterKey, StringComparison.Ordinal) ||
        string.Equals(key, ElapsedMsKey, StringComparison.Ordinal);

    public static bool HasReservedKey(AdditionalPropertiesDictionary? properties)
    {
        if (properties is null || properties.Count == 0)
            return false;

        return properties.ContainsKey(FooterKey) || properties.ContainsKey(ElapsedMsKey);
    }

    public static bool TryReadRuntimeContext(
        AdditionalPropertiesDictionary? properties,
        [NotNullWhen(true)] out string? footer)
    {
        footer = null;
        if (properties is null || !properties.TryGetValue(FooterKey, out var value) || value is null)
            return false;

        string? candidate = value switch
        {
            string s => s,
            JsonElement je when je.ValueKind == JsonValueKind.String => je.GetString(),
            _ => null
        };

        if (string.IsNullOrEmpty(candidate) || candidate.Length > MaxFooterLength)
            return false;

        footer = candidate;
        return true;
    }

    public static bool TryReadElapsedMs(AdditionalPropertiesDictionary? properties, out long elapsedMs)
    {
        elapsedMs = 0;
        if (properties is null || !properties.TryGetValue(ElapsedMsKey, out var value) || value is null)
            return false;

        switch (value)
        {
            case long l when l >= 0:
                elapsedMs = l;
                return true;
            case int i when i >= 0:
                elapsedMs = i;
                return true;
            case JsonElement je when je.ValueKind == JsonValueKind.Number && je.TryGetInt64(out var jl) && jl >= 0:
                elapsedMs = jl;
                return true;
            default:
                return false;
        }
    }

    public static void StampMessage(ChatMessage message, string footer)
    {
        message.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        message.AdditionalProperties[FooterKey] = footer;
    }

    public static void StampFunctionResult(FunctionResultContent content, string footer, long elapsedMs)
    {
        content.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        content.AdditionalProperties[FooterKey] = footer;
        content.AdditionalProperties[ElapsedMsKey] = elapsedMs < 0 ? 0 : elapsedMs;
    }

    /// <summary>
    /// Returns a shallow copy of <paramref name="source"/> omitting reserved SharpCoder runtime keys,
    /// or <c>null</c> when no unreserved entries remain.
    /// </summary>
    public static AdditionalPropertiesDictionary? CopyUnreservedAdditionalProperties(
        AdditionalPropertiesDictionary? source)
    {
        if (source is null || source.Count == 0)
            return null;

        AdditionalPropertiesDictionary? copy = null;
        foreach (var kvp in source)
        {
            if (IsReservedKey(kvp.Key))
                continue;
            copy ??= new AdditionalPropertiesDictionary();
            copy[kvp.Key] = kvp.Value;
        }

        return copy;
    }

    /// <summary>
    /// Returns a shallow copy of all entries in <paramref name="source"/>, or <c>null</c> when empty.
    /// </summary>
    public static AdditionalPropertiesDictionary? CopyAllAdditionalProperties(
        AdditionalPropertiesDictionary? source)
    {
        if (source is null || source.Count == 0)
            return null;

        return new AdditionalPropertiesDictionary(source);
    }
}
