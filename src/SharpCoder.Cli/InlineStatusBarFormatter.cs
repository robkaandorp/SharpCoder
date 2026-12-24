using System;
using System.Globalization;
using System.Text;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Pure, width-aware formatter for the CLI inline status bar. It returns one raw ANSI row that
/// leaves a spare cell at the right edge and uses erase-to-end-of-line to fill the rest with the
/// bar background. Dynamic text is sanitized and measured with Spectre's cell-width table, so
/// terminal controls, wide glyphs and narrow consoles cannot make the row wrap.
/// </summary>
internal static class InlineStatusBarFormatter
{
    /// <summary>Below this width the bar is disabled by the console capability gate.</summary>
    public const int MinimumWidth = 40;

    private const string AnsiReset = "\u001b[0m";
    private const string TrueColorBackground = "\u001b[48;2;24;34;48m";
    private const string EightBitBackground = "\u001b[48;5;236m";
    private const string EraseToEndOfLine = "\u001b[0K";
    private const double DefaultCompactionThreshold = 0.8;

    /// <summary>Returns true when <see cref="Format"/> will include the staged attachment count at <paramref name="width"/>.</summary>
    public static bool ShowsStagedAttachments(StatusBarSnapshot snapshot, int width, ColorSystem colorSystem)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.StagedAttachments <= 0 || width < MinimumWidth || colorSystem == ColorSystem.NoColors)
            return false;

        var maxCells = Math.Max(1, width - 1);
        var rightPlain = FormatRightPlain(snapshot);
        var rightWidth = ToolDisplayFormatters.CellWidth(rightPlain);
        if (rightWidth >= maxCells)
            return false;

        var leftBudget = maxCells - rightWidth;
        for (var level = 0; level <= 4; level++)
        {
            var leftWidth = ToolDisplayFormatters.CellWidth(BuildLeftPlain(snapshot, level));
            if (leftWidth <= leftBudget)
                return level < 3;
        }

        return false;
    }

    private static string FormatRightPlain(StatusBarSnapshot snapshot)
    {
        var used = Math.Max(0, snapshot.ContextTokens);
        var maximum = Math.Max(1, snapshot.MaxContextTokens);
        var ratio = used / (double)maximum;
        var percentage = (int)Math.Clamp(
            Math.Round(ratio * 100.0, MidpointRounding.AwayFromZero), 0, 999);
        return $"ctx {CompactTokens(used)}/{CompactTokens(maximum)} ({percentage}%) ";
    }

    /// <summary>Formats one status-bar row, or <c>null</c> when the console cannot show it.</summary>
    public static string? Format(StatusBarSnapshot snapshot, int width, ColorSystem colorSystem)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (width < MinimumWidth || colorSystem == ColorSystem.NoColors)
            return null;

        var background = colorSystem == ColorSystem.TrueColor
            ? TrueColorBackground
            : EightBitBackground;
        var maxCells = Math.Max(1, width - 1);
        var used = Math.Max(0, snapshot.ContextTokens);
        var maximum = Math.Max(1, snapshot.MaxContextTokens);
        var ratio = used / (double)maximum;
        var percentage = (int)Math.Clamp(
            Math.Round(ratio * 100.0, MidpointRounding.AwayFromZero), 0, 999);
        var threshold = double.IsFinite(snapshot.CompactionThreshold)
            ? Math.Clamp(snapshot.CompactionThreshold, 0, 1)
            : DefaultCompactionThreshold;
        var contextColor = ratio >= threshold || percentage >= 80
            ? BarColor.Bad
            : percentage >= 60
                ? BarColor.Warn
                : BarColor.Good;

        var rightPlain = FormatRightPlain(snapshot);
        var rightWidth = ToolDisplayFormatters.CellWidth(rightPlain);
        if (rightWidth >= maxCells)
        {
            var clipped = ClipEnd(rightPlain, maxCells);
            return AnsiReset + background + Foreground(BarColor.Text, colorSystem) + clipped +
                EraseToEndOfLine + AnsiReset;
        }

        var leftBudget = maxCells - rightWidth;
        for (var level = 0; level <= 4; level++)
        {
            var leftPlain = BuildLeftPlain(snapshot, level);
            var leftWidth = ToolDisplayFormatters.CellWidth(leftPlain);
            if (leftWidth <= leftBudget)
            {
                var leftAnsi = BuildLeftAnsi(snapshot, level, colorSystem);
                var padding = new string(' ', leftBudget - leftWidth);
                return AnsiReset + background + leftAnsi + AnsiReset + background + padding +
                    Foreground(contextColor, colorSystem) + rightPlain +
                    EraseToEndOfLine + AnsiReset;
            }
        }

        // Extremely narrow fallback: keep the most useful tail of the left text and the whole
        // context metric. The erase-to-end sequence fills any unused cells with the bar color.
        var fallbackLeft = ClipEnd(BuildLeftPlain(snapshot, 4), leftBudget);
        return AnsiReset + background + Foreground(BarColor.Text, colorSystem) + fallbackLeft +
            Foreground(contextColor, colorSystem) + rightPlain +
            EraseToEndOfLine + AnsiReset;
    }

    /// <summary>Removes terminal-control characters from any model-, session- or tool-supplied text.</summary>
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsControl(c))
                continue;
            result.Append(c);
        }
        return result.ToString().Trim();
    }

    private static string BuildLeftPlain(StatusBarSnapshot snapshot, int level)
    {
        var model = Clean(snapshot.Model, "default");
        var reasoning = Sanitize(snapshot.Reasoning);
        var session = Clean(snapshot.SessionName, "ephemeral");
        var activity = Clean(snapshot.Activity, "idle");
        var elapsed = Detail(snapshot);
        var sshLabel = FormatSshLabel(snapshot.Ssh);
        var hideLocalSandbox = snapshot.Ssh is { State: SshConnectionState.LostLocked } or
            { State: SshConnectionState.Connected, RemoteOnlyProfile: true };
        var builder = new StringBuilder();
        builder.Append(' ');
        if (level < 4)
        {
            builder.Append(model);
            if (level < 1 && reasoning.Length > 0)
                builder.Append(" (").Append(reasoning).Append(')');
            builder.Append(" │ ");
            if (level < 3)
            {
                if (!hideLocalSandbox)
                    builder.Append(SandboxLabel(snapshot.Sandbox)).Append(" │ ");
                if (sshLabel.Length > 0)
                    builder.Append(sshLabel).Append(" │ ");
            }
            else if (snapshot.Ssh is { State: not SshConnectionState.Disconnected })
            {
                builder.Append(FormatCompactSshLabel(snapshot.Ssh)).Append(" │ ");
            }
            if (level < 2)
                builder.Append(session).Append(" │ ");
            if (level < 3 && snapshot.RunningSubAgents > 0)
            {
                builder.Append(snapshot.RunningSubAgents).Append(" sub-agent")
                    .Append(snapshot.RunningSubAgents == 1 ? string.Empty : "s").Append(" │ ");
            }
            if (level < 3 && snapshot.StagedAttachments > 0)
            {
                builder.Append(PendingAttachments.FormatCountLabel(snapshot.StagedAttachments)).Append(" │ ");
            }
            builder.Append(activity);
            if (level < 3)
                builder.Append(elapsed);
        }
        else
        {
            if (snapshot.Ssh is { State: not SshConnectionState.Disconnected })
                builder.Append(FormatCompactSshLabel(snapshot.Ssh)).Append(" │ ");
            builder.Append(activity);
        }
        return builder.ToString();
    }

    private static string BuildLeftAnsi(StatusBarSnapshot snapshot, int level, ColorSystem colorSystem)
    {
        var model = Clean(snapshot.Model, "default");
        var reasoning = Sanitize(snapshot.Reasoning);
        var session = Clean(snapshot.SessionName, "ephemeral");
        var activity = Clean(snapshot.Activity, "idle");
        var elapsed = Detail(snapshot);
        var sshLabel = FormatSshLabel(snapshot.Ssh);
        var hideLocalSandbox = snapshot.Ssh is { State: SshConnectionState.LostLocked } or
            { State: SshConnectionState.Connected, RemoteOnlyProfile: true };
        var builder = new StringBuilder();
        builder.Append(' ');
        if (level < 4)
        {
            builder.Append(Foreground(BarColor.Accent, colorSystem)).Append(model);
            if (level < 1 && reasoning.Length > 0)
            {
                builder.Append(Foreground(BarColor.Dim, colorSystem))
                    .Append(" (").Append(reasoning).Append(')');
            }
            builder.Append(Foreground(BarColor.Dim, colorSystem)).Append(" │ ");
            if (level < 3)
            {
                if (!hideLocalSandbox)
                {
                    builder.Append(Foreground(SandboxColor(snapshot.Sandbox), colorSystem))
                        .Append(SandboxLabel(snapshot.Sandbox))
                        .Append(Foreground(BarColor.Dim, colorSystem)).Append(" │ ");
                }
                if (sshLabel.Length > 0)
                {
                    builder.Append(Foreground(SshColor(snapshot.Ssh!), colorSystem))
                        .Append(sshLabel)
                        .Append(Foreground(BarColor.Dim, colorSystem)).Append(" │ ");
                }
            }
            else if (snapshot.Ssh is { State: not SshConnectionState.Disconnected })
            {
                builder.Append(Foreground(SshColor(snapshot.Ssh), colorSystem))
                    .Append(FormatCompactSshLabel(snapshot.Ssh))
                    .Append(Foreground(BarColor.Dim, colorSystem)).Append(" │ ");
            }
            if (level < 2)
            {
                builder.Append(Foreground(BarColor.Text, colorSystem)).Append(session)
                    .Append(Foreground(BarColor.Dim, colorSystem)).Append(" │ ");
            }
            if (level < 3 && snapshot.RunningSubAgents > 0)
            {
                builder.Append(Foreground(BarColor.Accent, colorSystem))
                    .Append(snapshot.RunningSubAgents).Append(" sub-agent")
                    .Append(snapshot.RunningSubAgents == 1 ? string.Empty : "s")
                    .Append(Foreground(BarColor.Dim, colorSystem)).Append(" │ ");
            }
            if (level < 3 && snapshot.StagedAttachments > 0)
            {
                builder.Append(Foreground(BarColor.Accent, colorSystem))
                    .Append(PendingAttachments.FormatCountLabel(snapshot.StagedAttachments))
                    .Append(Foreground(BarColor.Dim, colorSystem)).Append(" │ ");
            }
            builder.Append(Foreground(ActivityColor(activity), colorSystem)).Append(activity);
            if (level < 3 && elapsed.Length > 0)
                builder.Append(Foreground(BarColor.Dim, colorSystem)).Append(elapsed);
        }
        else
        {
            if (snapshot.Ssh is { State: not SshConnectionState.Disconnected })
            {
                builder.Append(Foreground(SshColor(snapshot.Ssh), colorSystem))
                    .Append(FormatCompactSshLabel(snapshot.Ssh))
                    .Append(Foreground(BarColor.Dim, colorSystem)).Append(" │ ");
            }
            builder.Append(Foreground(ActivityColor(activity), colorSystem)).Append(activity);
        }
        return builder.ToString();
    }

    internal static string FormatCompactSshLabel(SshStatusBarInfo? ssh)
    {
        if (ssh is null || ssh.State == SshConnectionState.Disconnected)
            return string.Empty;
        if (ssh.State == SshConnectionState.LostLocked)
            return "\u26A0 ssh:lost [locked]";
        return ssh.RemoteOnlyProfile ? "\u25A3 ssh" : "\u21C4 ssh";
    }

    internal static string FormatSshLabel(SshStatusBarInfo? ssh)
    {
        if (ssh is null || ssh.State == SshConnectionState.Disconnected)
            return string.Empty;
        if (ssh.State == SshConnectionState.LostLocked)
            return "\u26A0 ssh:lost [locked]";

        var target = TerminalSanitizer.SanitizeSingleLine(ssh.Target, 48);
        if (target.Length == 0)
            target = "ssh";
        var mode = ssh.Mode switch
        {
            SshAccessMode.ReadOnly => "read-only",
            SshAccessMode.Confirm => "confirm",
            SshAccessMode.Full => "full",
            _ => "confirm",
        };
        return ssh.RemoteOnlyProfile
            ? $"\u25A3 ssh:{target} [{mode}]"
            : $"\u21C4 {target} [{mode}]";
    }

    private static BarColor SshColor(SshStatusBarInfo ssh) => ssh.State switch
    {
        SshConnectionState.LostLocked => BarColor.Bad,
        SshConnectionState.Connected when ssh.Mode == SshAccessMode.Full => BarColor.Warn,
        SshConnectionState.Connected => BarColor.Accent,
        _ => BarColor.Dim,
    };

    private static string Detail(StatusBarSnapshot snapshot) =>
        snapshot.ActivityElapsed is { } elapsed
            ? " · " + ToolDisplayFormatters.Elapsed(elapsed)
            : string.Empty;

    /// <summary>
    /// Single-cell monospace glyph plus mode: a filled box (container) while sandboxed, an empty
    /// box for direct host execution. Geometric shapes are used instead of emoji so every terminal
    /// font renders them at a predictable width.
    /// </summary>
    private static string SandboxLabel(SandboxMode sandbox) => sandbox switch
    {
        SandboxMode.Off => "\u25A1 host",
        SandboxMode.Container => "\u25A3 container",
        SandboxMode.Docker => "\u25A3 docker",
        SandboxMode.Podman => "\u25A3 podman",
        _ => "\u25A3 sandbox",
    };

    private static BarColor SandboxColor(SandboxMode sandbox) =>
        sandbox == SandboxMode.Off ? BarColor.Dim : BarColor.Good;

    private static string Clean(string? text, string fallback)
    {
        var value = Sanitize(text);
        return value.Length == 0 ? fallback : value;
    }

    private static BarColor ActivityColor(string activity) => activity switch
    {
        "idle" => BarColor.Good,
        "confirming" => BarColor.Warn,
        "compacting" => BarColor.Warn,
        _ => BarColor.Accent,
    };

    private static string CompactTokens(long value)
    {
        if (value >= 1_000_000)
            return (value / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "m";
        if (value >= 1_000)
            return (value / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "k";
        return value.ToString(CultureInfo.InvariantCulture);
    }

    internal static string ClipEnd(string text, int maxCells)
    {
        if (maxCells <= 0 || ToolDisplayFormatters.CellWidth(text) <= maxCells)
            return maxCells <= 0 ? string.Empty : text;
        if (maxCells == 1)
            return "…";

        var builder = new StringBuilder();
        var width = 0;
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            var elementWidth = ToolDisplayFormatters.CellWidth(element);
            if (width + elementWidth + 1 > maxCells)
                break;
            builder.Append(element);
            width += elementWidth;
        }
        return builder.ToString() + "…";
    }

    private static string Foreground(BarColor color, ColorSystem colorSystem) =>
        colorSystem == ColorSystem.Standard
            ? color switch
            {
                BarColor.Text => "\u001b[97m",
                BarColor.Dim => "\u001b[90m",
                BarColor.Accent => "\u001b[96m",
                BarColor.Good => "\u001b[92m",
                BarColor.Warn => "\u001b[93m",
                _ => "\u001b[91m",
            }
            : color switch
            {
                BarColor.Text => "\u001b[38;5;15m",
                BarColor.Dim => "\u001b[38;5;244m",
                BarColor.Accent => "\u001b[38;5;14m",
                BarColor.Good => "\u001b[38;5;10m",
                BarColor.Warn => "\u001b[38;5;11m",
                _ => "\u001b[38;5;9m",
            };

    private enum BarColor
    {
        Text,
        Dim,
        Accent,
        Good,
        Warn,
        Bad,
    }
}
