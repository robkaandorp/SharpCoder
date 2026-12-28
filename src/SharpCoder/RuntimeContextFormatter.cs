using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace SharpCoder;

internal enum RuntimeBudgetMode
{
    ManualSteps,
    SdkRounds
}

/// <summary>
/// Formats turn-start and tool-result runtime context footers, compact token counts, and
/// next-request context pressure estimates.
/// </summary>
internal static class RuntimeContextFormatter
{
    public static string FormatTokens(long tokens)
    {
        if (tokens < 0)
            tokens = 0;

        if (tokens < 1_000)
            return tokens.ToString(CultureInfo.InvariantCulture);

        if (tokens < 10_000)
        {
            var k = Math.Round(tokens / 1000.0, 1, MidpointRounding.AwayFromZero);
            if (k >= 10.0)
                return "10k";
            var text = k.ToString("0.0", CultureInfo.InvariantCulture);
            return (text.EndsWith(".0", StringComparison.Ordinal) ? text.Substring(0, text.Length - 2) : text) + "k";
        }

        if (tokens < 1_000_000)
        {
            var wholeK = (long)Math.Round(tokens / 1000.0, MidpointRounding.AwayFromZero);
            if (wholeK >= 1000)
                return "1M";
            return wholeK.ToString(CultureInfo.InvariantCulture) + "k";
        }

        var m = Math.Round(tokens / 1_000_000.0, 1, MidpointRounding.AwayFromZero);
        var mText = m.ToString("0.0", CultureInfo.InvariantCulture);
        return (mText.EndsWith(".0", StringComparison.Ordinal) ? mText.Substring(0, mText.Length - 2) : mText) + "M";
    }

    /// <summary>
    /// Computes how many leading messages in <paramref name="liveMessages"/> (ordered
    /// <c>[System?, ...history..., activeUserMessage]</c>) were already included in the input of the
    /// most recent completed turn's API request. When <paramref name="session"/> recorded the exact
    /// non-system message count covered by <see cref="AgentSession.LastKnownContextTokens"/>, that
    /// boundary wins so intermediate rounds with missing/zero usage do not hide appended tool results;
    /// otherwise excludes <c>activeUserMessage</c> and any trailing <see cref="ChatRole.Assistant"/>
    /// messages from the prior turn's output.
    /// </summary>
    public static int ComputeInitialAccountedCount(
        IReadOnlyList<ChatMessage> liveMessages,
        AgentSession? session = null)
    {
        if (liveMessages.Count <= 1)
            return 0;

        var startAfterSystem = liveMessages[0].Role == ChatRole.System ? 1 : 0;
        var nonSystemBeforeUser = liveMessages.Count - 1 - startAfterSystem;

        if (session is not null
            && session.LastKnownContextMessageCount > 0
            && session.LastKnownContextMessageCount <= nonSystemBeforeUser)
        {
            return startAfterSystem + session.LastKnownContextMessageCount;
        }

        var count = liveMessages.Count - 1; // exclude activeUserMessage
        while (count > startAfterSystem && liveMessages[count - 1].Role == ChatRole.Assistant)
            count--;

        return count;
    }

    /// <summary>
    /// Fault-isolated heuristic token estimator for informational runtime footers. Unlike
    /// <see cref="UsageEstimator.EstimateMessagesTokens"/>, arbitrary custom-tool POCO or argument
    /// <see cref="object.ToString"/> exceptions are caught and skipped so informational footers can
    /// never abort a successful model turn.
    /// </summary>
    internal static long SafeEstimateMessagesTokens(IEnumerable<ChatMessage> messages)
    {
        long chars = 0;
        long attachmentTokens = 0;

        foreach (var msg in messages)
        {
            if (msg is null)
                continue;

            if (msg.Role == ChatRole.User
                && RuntimeContextMetadata.TryReadRuntimeContext(msg.AdditionalProperties, out var userFooter))
            {
                chars += userFooter.Length + 2;
            }

            foreach (var content in msg.Contents)
            {
                switch (content)
                {
                    case TextContent tc:
                        chars += tc.Text?.Length ?? 0;
                        break;
                    case TextReasoningContent rc:
                        chars += rc.Text?.Length ?? 0;
                        break;
                    case FunctionCallContent fc:
                        chars += SafeEstimateCallLength(fc);
                        break;
                    case FunctionResultContent fr:
                        chars += SafeEstimateResultLength(fr);
                        if (RuntimeContextMetadata.TryReadRuntimeContext(fr.AdditionalProperties, out var frFooter))
                            chars += frFooter.Length + 1;
                        break;
                    case DataContent dc when UsageEstimator.IsImageOrPdf(dc):
                        attachmentTokens += UsageEstimator.EstimateAttachmentTokens(dc);
                        break;
                }
            }
        }

        return chars / 4 + attachmentTokens;
    }

    private static long SafeEstimateCallLength(FunctionCallContent fc)
    {
        long len = fc.Name?.Length ?? 0;
        if (fc.Arguments is null)
            return len;

        try
        {
            foreach (var kvp in fc.Arguments)
            {
                len += kvp.Key?.Length ?? 0;
                len += SafeObjectLength(kvp.Value);
            }
        }
        catch
        {
            // Faulty custom dictionary enumerator must not fail the turn.
        }

        return len;
    }

    private static long SafeEstimateResultLength(FunctionResultContent fr)
        => SafeObjectLength(fr.Result);

    private static long SafeObjectLength(object? value)
    {
        if (value is null)
            return 0;

        switch (value)
        {
            case string s:
                return s.Length;
            case JsonElement je:
                return je.ValueKind switch
                {
                    JsonValueKind.Undefined or JsonValueKind.Null => 0,
                    JsonValueKind.String => je.GetString()?.Length ?? 0,
                    _ => je.GetRawText().Length
                };
            case bool b:
                return b ? 4 : 5;
            case int or long or short or byte or sbyte or uint or ulong or ushort or float or double or decimal:
                return value.ToString()?.Length ?? 0;
            default:
                try
                {
                    return value.ToString()?.Length ?? 0;
                }
                catch
                {
                    // A custom POCO whose diagnostic ToString() throws must never abort a turn.
                    return 0;
                }
        }
    }

    public static string? TryFormatContextPressure(
        AgentOptions options,
        IReadOnlyList<ChatMessage> liveMessages,
        long anchorTokens,
        int accountedMessageCount,
        bool forceApproximate = false)
    {
        if (options.MaxContextTokens <= 0)
            return null;

        try
        {
            return FormatContextPressure(options, liveMessages, anchorTokens, accountedMessageCount, forceApproximate);
        }
        catch
        {
            if (anchorTokens > 0)
            {
                return FormatPressureString(options, anchorTokens, isApproximate: true);
            }
            return null;
        }
    }

    public static string FormatContextPressure(
        AgentOptions options,
        IReadOnlyList<ChatMessage> liveMessages,
        long anchorTokens,
        int accountedMessageCount,
        bool forceApproximate = false)
    {
        long usedTokens;
        bool isApproximate;

        if (anchorTokens > 0)
        {
            var clampedAccounted = Math.Clamp(accountedMessageCount, 0, liveMessages.Count);
            var hasUnaccounted = clampedAccounted < liveMessages.Count;
            var delta = hasUnaccounted
                ? SafeEstimateMessagesTokens(liveMessages.Skip(clampedAccounted))
                : 0;
            var startAfterSystem = liveMessages.Count > 0 && liveMessages[0].Role == ChatRole.System ? 1 : 0;
            var nonSystemEstimate = SafeEstimateMessagesTokens(liveMessages.Skip(startAfterSystem));
            usedTokens = Math.Max(anchorTokens + delta, nonSystemEstimate);
            isApproximate = forceApproximate || delta > 0 || hasUnaccounted || usedTokens != anchorTokens;
        }
        else
        {
            usedTokens = SafeEstimateMessagesTokens(liveMessages);
            isApproximate = true;
        }

        return FormatPressureString(options, usedTokens, isApproximate);
    }

    private static string FormatPressureString(AgentOptions options, long usedTokens, bool isApproximate)
    {
        var max = options.MaxContextTokens;
        var pct = Math.Max(0, (int)Math.Round(100.0 * usedTokens / max, MidpointRounding.AwayFromZero));
        var prefix = isApproximate ? "~" : string.Empty;
        var usedStr = FormatTokens(usedTokens);
        var maxStr = FormatTokens(max);

        if (options.EnableAutoCompaction)
        {
            var thresholdPct = Math.Clamp(
                (int)Math.Round(options.CompactionThreshold * 100.0, MidpointRounding.AwayFromZero),
                1,
                100);
            var cue = pct >= thresholdPct - 10 ? ", compaction soon" : string.Empty;
            return $"ctx {prefix}{usedStr}/{maxStr} ({pct}%, compact@{thresholdPct}%{cue})";
        }
        else
        {
            var cue = pct >= 85 ? ", context nearly full" : string.Empty;
            return $"ctx {prefix}{usedStr}/{maxStr} ({pct}%{cue})";
        }
    }

    public static string FormatTurnStartFooter(
        AgentOptions options,
        AgentSession? session,
        IReadOnlyList<ChatMessage> liveMessages,
        DateTimeOffset turnStartedUtc,
        TimeProvider timeProvider,
        RuntimeBudgetMode budgetMode)
    {
        var localNow = TimeZoneInfo.ConvertTime(turnStartedUtc, timeProvider.LocalTimeZone);
        var parts = new List<string>(5)
        {
            localNow.ToString("yyyy-MM-dd HH:mm:ss zzz (ddd)", CultureInfo.InvariantCulture)
        };

        if (session?.LastTurnStartedAt is { } prevStart && turnStartedUtc >= prevStart)
        {
            parts.Add($"since last turn: {RuntimeDurationFormatter.FormatElapsedGap(turnStartedUtc - prevStart)}");
        }
        else if (session is not null
            && session.MessageHistory.Count > 0
            && session.LastActivityAt > DateTimeOffset.MinValue
            && session.LastActivityAt != session.CreatedAt
            && turnStartedUtc >= session.LastActivityAt)
        {
            parts.Add($"since last activity: {RuntimeDurationFormatter.FormatElapsedGap(turnStartedUtc - session.LastActivityAt)}");
        }

        if (options.MaxContextTokens > 0)
        {
            var anchor = session is not null && session.LastKnownContextTokens > 0
                ? session.LastKnownContextTokens
                : 0;
            var accountedCount = anchor > 0 ? ComputeInitialAccountedCount(liveMessages, session) : 0;
            var ctx = TryFormatContextPressure(options, liveMessages, anchor, accountedCount);
            if (ctx is not null)
                parts.Add(ctx);
        }

        if (options.MaxSteps > 0)
        {
            var maxStr = options.MaxSteps.ToString(CultureInfo.InvariantCulture);
            parts.Add(budgetMode == RuntimeBudgetMode.ManualSteps
                ? $"steps 0/{maxStr}"
                : $"round 0/{maxStr}");
        }

        if (options.ExecutionTimeout is { } execTimeout && execTimeout > TimeSpan.Zero)
        {
            parts.Add($"timeout {RuntimeDurationFormatter.FormatDuration(execTimeout)}");
        }

        return "[runtime: " + string.Join(" | ", parts) + "]";
    }

    public static string FormatToolShortFooter(TimeSpan toolElapsed)
    {
        if (toolElapsed < TimeSpan.Zero)
            toolElapsed = TimeSpan.Zero;
        return "[took " + RuntimeDurationFormatter.FormatDuration(toolElapsed) + "]";
    }

    public static string FormatToolFullFooter(
        AgentOptions options,
        IReadOnlyList<ChatMessage> liveMessages,
        long anchorTokens,
        int accountedMessageCount,
        TimeSpan toolElapsed,
        long turnStartTimestamp,
        DateTime turnStartLocalDate,
        int currentBudgetCount,
        RuntimeBudgetMode budgetMode,
        TimeProvider timeProvider,
        bool forceApproximate = false,
        long? completedTimestamp = null,
        DateTimeOffset? completedUtc = null)
    {
        if (toolElapsed < TimeSpan.Zero)
            toolElapsed = TimeSpan.Zero;

        var parts = new List<string>(5)
        {
            $"took {RuntimeDurationFormatter.FormatDuration(toolElapsed)}"
        };

        if (options.ExecutionTimeout is { } execTimeout && execTimeout > TimeSpan.Zero)
        {
            var budgetStartTs = options.ExecutionTimeoutStartTimestamp ?? turnStartTimestamp;
            var budgetElapsed = completedTimestamp.HasValue
                ? ClampNonNegative(timeProvider.GetElapsedTime(budgetStartTs, completedTimestamp.Value))
                : ClampNonNegative(timeProvider.GetElapsedTime(budgetStartTs));
            var remaining = execTimeout - budgetElapsed;
            var warnThresholdTicks = Math.Clamp(
                Math.Max(TimeSpan.FromSeconds(30).Ticks, execTimeout.Ticks * 15 / 100),
                0L,
                execTimeout.Ticks / 2);
            var warnThreshold = TimeSpan.FromTicks(warnThresholdTicks);

            if (remaining <= TimeSpan.Zero)
            {
                parts.Add($"turn {RuntimeDurationFormatter.FormatDuration(budgetElapsed)}/{RuntimeDurationFormatter.FormatDuration(execTimeout)} (0ms left, timeout imminent)");
            }
            else if (remaining <= warnThreshold)
            {
                parts.Add($"turn {RuntimeDurationFormatter.FormatDuration(budgetElapsed)}/{RuntimeDurationFormatter.FormatDuration(execTimeout)} ({RuntimeDurationFormatter.FormatDuration(remaining)} left, wrap up soon)");
            }
            else
            {
                parts.Add($"turn {RuntimeDurationFormatter.FormatDuration(budgetElapsed)}/{RuntimeDurationFormatter.FormatDuration(execTimeout)} ({RuntimeDurationFormatter.FormatDuration(remaining)} left)");
            }
        }
        else
        {
            var turnElapsed = completedTimestamp.HasValue
                ? ClampNonNegative(timeProvider.GetElapsedTime(turnStartTimestamp, completedTimestamp.Value))
                : ClampNonNegative(timeProvider.GetElapsedTime(turnStartTimestamp));
            parts.Add($"turn {RuntimeDurationFormatter.FormatDuration(turnElapsed)}");
        }

        var nowUtc = completedUtc ?? timeProvider.GetUtcNow();
        var localNow = TimeZoneInfo.ConvertTime(nowUtc, timeProvider.LocalTimeZone);
        parts.Add(localNow.Date != turnStartLocalDate
            ? localNow.ToString("yyyy-MM-dd HH:mm:ss zzz (ddd)", CultureInfo.InvariantCulture)
            : localNow.ToString("HH:mm:ss zzz", CultureInfo.InvariantCulture));

        if (options.MaxContextTokens > 0)
        {
            var ctx = TryFormatContextPressure(options, liveMessages, anchorTokens, accountedMessageCount, forceApproximate);
            if (ctx is not null)
                parts.Add(ctx);
        }

        if (options.MaxSteps > 0)
        {
            var max = options.MaxSteps;
            var remaining = Math.Max(0, max - currentBudgetCount);
            var lowThreshold = Math.Min(10, Math.Max(2, max / 5));

            if (budgetMode == RuntimeBudgetMode.ManualSteps)
            {
                if (remaining == 0)
                    parts.Add($"steps {currentBudgetCount}/{max} (0 tool actions left; answer without tools)");
                else if (remaining == 1)
                    parts.Add($"steps {currentBudgetCount}/{max} (1 left, last step)");
                else if (remaining <= lowThreshold && remaining < max)
                    parts.Add($"steps {currentBudgetCount}/{max} ({remaining} left, wrap up soon)");
                else
                    parts.Add($"steps {currentBudgetCount}/{max} ({remaining} left)");
            }
            else
            {
                if (remaining == 0)
                    parts.Add($"round {currentBudgetCount}/{max} (0 tool rounds left; answer without tools)");
                else if (remaining == 1)
                    parts.Add($"round {currentBudgetCount}/{max} (1 left, last round)");
                else if (remaining <= lowThreshold && remaining < max)
                    parts.Add($"round {currentBudgetCount}/{max} ({remaining} left, wrap up soon)");
                else
                    parts.Add($"round {currentBudgetCount}/{max} ({remaining} left)");
            }
        }

        return "[" + string.Join(" | ", parts) + "]";
    }

    private static TimeSpan ClampNonNegative(TimeSpan value) =>
        value < TimeSpan.Zero ? TimeSpan.Zero : value;
}
