using System;
using System.Collections.Generic;
using Microsoft.Extensions.AI;
using SharpCoder;

namespace SharpCoder.Tests;

public class RuntimeContextFormatterTests
{
    [Theory]
    [InlineData(-1, "0")]
    [InlineData(0, "0")]
    [InlineData(850, "850")]
    [InlineData(999, "999")]
    [InlineData(1000, "1k")]
    [InlineData(1240, "1.2k")]
    [InlineData(9000, "9k")]
    [InlineData(9940, "9.9k")]
    [InlineData(9990, "10k")]
    [InlineData(10000, "10k")]
    [InlineData(42400, "42k")]
    [InlineData(42600, "43k")]
    [InlineData(999400, "999k")]
    [InlineData(999600, "1M")]
    [InlineData(1000000, "1M")]
    [InlineData(1240000, "1.2M")]
    public void FormatTokens_SingleRoundedValuePreventsBoundaryBleed(long tokens, string expected)
    {
        Assert.Equal(expected, RuntimeContextFormatter.FormatTokens(tokens));
    }

    [Fact]
    public void FormatTurnStartFooter_UsesLocalTimeZone_AndConvertsSingleInstant()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("TestPlus2", TimeSpan.FromHours(2), "UTC+2", "UTC+2");
        var utc = new DateTimeOffset(2026, 4, 17, 12, 32, 10, TimeSpan.Zero);
        var clock = new FakeTimeProvider(utc, zone);
        var options = new AgentOptions { MaxContextTokens = 100_000, MaxSteps = 500 };
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "hello")
        };

        var footer = RuntimeContextFormatter.FormatTurnStartFooter(
            options,
            session: null,
            messages,
            utc,
            clock,
            RuntimeBudgetMode.ManualSteps);

        Assert.StartsWith("[runtime: 2026-04-17 14:32:10 +02:00 (Fri) | ", footer);
        Assert.DoesNotContain("since last", footer);
        Assert.Contains("ctx ~2/100k (0%, compact@80%)", footer);
        Assert.EndsWith(" | steps 0/500]", footer);
    }

    [Fact]
    public void FormatTurnStartFooter_InterTurnGap_CoversLastTurn_LegacyActivity_FreshFork_AndClockSkew()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 14, 0, 0, TimeSpan.Zero));
        var options = new AgentOptions { MaxContextTokens = 0, MaxSteps = 0 };
        var msgs = new List<ChatMessage> { new(ChatRole.User, "hi") };

        // 1. Session with LastTurnStartedAt -> "since last turn"
        var withLastTurn = new AgentSession
        {
            CreatedAt = clock.GetUtcNow().AddHours(-2),
            LastActivityAt = clock.GetUtcNow().AddMinutes(-30),
            LastTurnStartedAt = clock.GetUtcNow() - TimeSpan.FromMinutes(12) - TimeSpan.FromSeconds(4),
            MessageHistory = [new ChatMessage(ChatRole.User, "old"), new ChatMessage(ChatRole.Assistant, "ok")]
        };
        var f1 = RuntimeContextFormatter.FormatTurnStartFooter(
            options, withLastTurn, msgs, clock.GetUtcNow(), clock, RuntimeBudgetMode.SdkRounds);
        Assert.Contains("since last turn: 12m4s", f1);

        // 2. Legacy session without LastTurnStartedAt -> "since last activity"
        var legacy = new AgentSession
        {
            CreatedAt = clock.GetUtcNow().AddHours(-2),
            LastActivityAt = clock.GetUtcNow().AddMinutes(-45),
            LastTurnStartedAt = null,
            MessageHistory = [new ChatMessage(ChatRole.User, "old")]
        };
        var f2 = RuntimeContextFormatter.FormatTurnStartFooter(
            options, legacy, msgs, clock.GetUtcNow(), clock, RuntimeBudgetMode.SdkRounds);
        Assert.Contains("since last activity: 45m", f2);

        // 3. Fresh fork of legacy session (CreatedAt == LastActivityAt) -> omitted
        var freshFork = legacy.Fork();
        var f3 = RuntimeContextFormatter.FormatTurnStartFooter(
            options, freshFork, msgs, clock.GetUtcNow(), clock, RuntimeBudgetMode.SdkRounds);
        Assert.DoesNotContain("since last", f3);

        // 4. Negative clock skew -> omitted
        var skewed = new AgentSession
        {
            LastTurnStartedAt = clock.GetUtcNow().AddMinutes(5),
            MessageHistory = [new ChatMessage(ChatRole.User, "old")]
        };
        var f4 = RuntimeContextFormatter.FormatTurnStartFooter(
            options, skewed, msgs, clock.GetUtcNow(), clock, RuntimeBudgetMode.SdkRounds);
        Assert.DoesNotContain("since last", f4);
    }

    [Fact]
    public void FormatContextPressure_CuesAndApproximatePrefix()
    {
        var opts = new AgentOptions
        {
            MaxContextTokens = 100_000,
            CompactionThreshold = 0.8,
            EnableAutoCompaction = true
        };
        var msgs = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, new string('a', 4000)) // 1000 heuristic tokens
        };

        // Exact when delta == 0 and anchor >= non-system heuristic
        var exact = RuntimeContextFormatter.FormatContextPressure(opts, msgs, anchorTokens: 60_000, accountedMessageCount: 2);
        Assert.Equal("ctx 60k/100k (60%, compact@80%)", exact);

        // Approximate with compaction soon when >= threshold - 10 (70%)
        var soon = RuntimeContextFormatter.FormatContextPressure(opts, msgs, anchorTokens: 69_000, accountedMessageCount: 1);
        Assert.Equal("ctx ~70k/100k (70%, compact@80%, compaction soon)", soon);

        // Auto-compaction disabled: omits compact@T%, warns at >= 85%
        opts.EnableAutoCompaction = false;
        var noAuto = RuntimeContextFormatter.FormatContextPressure(opts, msgs, anchorTokens: 84_000, accountedMessageCount: 1);
        Assert.Equal("ctx ~85k/100k (85%, context nearly full)", noAuto);

        // Anchor == 0 -> includes system prompt + ~ prefix
        var anchorZero = RuntimeContextFormatter.FormatContextPressure(
            opts,
            [new ChatMessage(ChatRole.System, new string('s', 400)), new ChatMessage(ChatRole.User, new string('u', 400))],
            anchorTokens: 0,
            accountedMessageCount: 0);
        Assert.StartsWith("ctx ~200/100k (0%)", anchorZero);
    }

    [Fact]
    public void FormatToolFullFooter_MidnightRollover_AndBudgetCues()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("TestPlus2", TimeSpan.FromHours(2), "UTC+2", "UTC+2");
        var turnStartUtc = new DateTimeOffset(2026, 4, 17, 21, 59, 0, TimeSpan.Zero); // 23:59:00 +02:00 (Fri)
        var clock = new FakeTimeProvider(turnStartUtc, zone);
        var startTs = clock.GetTimestamp();
        var startLocalDate = TimeZoneInfo.ConvertTime(turnStartUtc, zone).Date;

        clock.Advance(TimeSpan.FromMinutes(2)); // 00:01:00 +02:00 (Sat)

        var options = new AgentOptions { MaxContextTokens = 100_000, MaxSteps = 10 };
        var msgs = new List<ChatMessage> { new(ChatRole.User, "go") };

        // Manual loop: 0 left -> 0 tool actions left; answer without tools
        var zeroLeft = RuntimeContextFormatter.FormatToolFullFooter(
            options, msgs, 0, 0, TimeSpan.FromMilliseconds(500), startTs, startLocalDate, 10,
            RuntimeBudgetMode.ManualSteps, clock);
        Assert.Contains("2026-04-18 00:01:00 +02:00 (Sat)", zeroLeft);
        Assert.Contains("steps 10/10 (0 tool actions left; answer without tools)", zeroLeft);

        // Manual loop: 1 left -> last step
        var oneLeft = RuntimeContextFormatter.FormatToolFullFooter(
            options, msgs, 0, 0, TimeSpan.FromMilliseconds(500), startTs, startLocalDate, 9,
            RuntimeBudgetMode.ManualSteps, clock);
        Assert.Contains("steps 9/10 (1 left, last step)", oneLeft);

        // Manual loop: 2 left (<= Min(10, Max(2, 10/5))) -> wrap up soon
        var twoLeft = RuntimeContextFormatter.FormatToolFullFooter(
            options, msgs, 0, 0, TimeSpan.FromMilliseconds(500), startTs, startLocalDate, 8,
            RuntimeBudgetMode.ManualSteps, clock);
        Assert.Contains("steps 8/10 (2 left, wrap up soon)", twoLeft);

        // SDK loop: round wording
        var sdkZero = RuntimeContextFormatter.FormatToolFullFooter(
            options, msgs, 0, 0, TimeSpan.FromMilliseconds(500), startTs, startLocalDate, 10,
            RuntimeBudgetMode.SdkRounds, clock);
        Assert.Contains("round 10/10 (0 tool rounds left; answer without tools)", sdkZero);

        var sdkOne = RuntimeContextFormatter.FormatToolFullFooter(
            options, msgs, 0, 0, TimeSpan.FromMilliseconds(500), startTs, startLocalDate, 9,
            RuntimeBudgetMode.SdkRounds, clock);
        Assert.Contains("round 9/10 (1 left, last round)", sdkOne);
    }

    [Fact]
    public void FormatToolFullFooter_SubAgentTimeoutCountdownCues()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero));
        var startTs = clock.GetTimestamp();
        var startDate = clock.GetUtcNow().Date;

        var options = new AgentOptions
        {
            MaxContextTokens = 0,
            MaxSteps = 10,
            ExecutionTimeout = TimeSpan.FromSeconds(100),
            ExecutionTimeoutStartTimestamp = startTs
        };
        var msgs = new List<ChatMessage> { new(ChatRole.User, "sub") };

        // Normal (> 30s left): no cue
        clock.Advance(TimeSpan.FromSeconds(10));
        var normal = RuntimeContextFormatter.FormatToolFullFooter(
            options, msgs, 0, 0, TimeSpan.FromSeconds(1), startTs, startDate, 1,
            RuntimeBudgetMode.ManualSteps, clock);
        Assert.Contains("turn 10s/1m40s (1m30s left)", normal);

        // <= Max(30s, 15%) = 30s left: wrap up soon
        clock.Advance(TimeSpan.FromSeconds(65)); // 75s elapsed, 25s left
        var warn = RuntimeContextFormatter.FormatToolFullFooter(
            options, msgs, 0, 0, TimeSpan.FromSeconds(1), startTs, startDate, 2,
            RuntimeBudgetMode.ManualSteps, clock);
        Assert.Contains("turn 1m15s/1m40s (25s left, wrap up soon)", warn);

        // <= 0 left: timeout imminent
        clock.Advance(TimeSpan.FromSeconds(30)); // 105s elapsed
        var imminent = RuntimeContextFormatter.FormatToolFullFooter(
            options, msgs, 0, 0, TimeSpan.FromSeconds(1), startTs, startDate, 3,
            RuntimeBudgetMode.ManualSteps, clock);
        Assert.Contains("turn 1m45s/1m40s (0ms left, timeout imminent)", imminent);
    }
}
