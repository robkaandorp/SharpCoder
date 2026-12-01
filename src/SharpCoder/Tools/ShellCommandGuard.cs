using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SharpCoder.Tools;

/// <summary>The pre-flight safety rule that refused a shell command.</summary>
internal enum ShellGuardRule
{
    /// <summary>The command tried to assign, redeclare or remove a home-directory variable.</summary>
    HomeVariableAssignment,

    /// <summary>The command combined a destructive verb with a home-directory path.</summary>
    DestructiveHomePath,
}

/// <summary>A refusal produced <em>before</em> a shell process is launched.</summary>
/// <param name="Rule">The rule that matched.</param>
/// <param name="Reason">Model-visible explanation of why the command was refused and how to rewrite it.</param>
internal readonly record struct ShellGuardViolation(ShellGuardRule Rule, string Reason);

/// <summary>
/// Best-effort, static pre-flight checks applied to every <c>execute_bash_command</c> call before
/// the shell is started.
/// <para>
/// The incident this guard exists for: a model wanted a scratch directory and wrote
/// <c>$home = 'C:\Temp\scratch'; Remove-Item -Recurse -Force $home</c>. In PowerShell
/// <c>$HOME</c> is a read-only, AllScope automatic variable. The assignment raises a
/// <em>non-terminating</em> error, the script keeps running, and <c>$home</c> still resolves to
/// the real user profile — so the recursive delete removed the entire home directory (SSH/PGP keys,
/// credentials, documents). A human confirmation prompt is not enough: it can be answered "always",
/// or be disabled for a scripted run, and the command itself looks like a harmless temp cleanup.
/// </para>
/// <para>
/// Two rules are enforced:
/// <list type="bullet">
///   <item>never assign/redeclare/remove <c>$HOME</c>, <c>$env:USERPROFILE</c> or related
///   variables (PowerShell variable cmdlets, provider paths, <c>set</c>/<c>setx</c>,
///   <c>export</c>/<c>unset</c>, and <c>SetEnvironmentVariable</c> are covered);</item>
///   <item>never combine a delete/clear/format verb with a home-directory reference
///   (<c>$HOME</c>, <c>~</c>, <c>%USERPROFILE%</c>, the literal profile path, or its parent).</item>
/// </list>
/// The check is deliberately conservative: when in doubt it refuses. The model gets the refusal as
/// a tool result so it can rewrite the command. It is a text-level guard, <b>not a sandbox</b>:
/// dynamically constructed variable names, <c>Invoke-Expression</c> and other indirection can still
/// get past it, which is why the rules are also placed in the system prompt and the tool description.
/// </para>
/// </summary>
internal static class ShellCommandGuard
{
    private const RegexOptions Rx =
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.Compiled;

    /// <summary>Names of the variables that identify the user's home directory.</summary>
    /// <remarks>Longest names first so the alternation never stops at a prefix.</remarks>
    private const string HomeVariable = @"(?:USERPROFILE|HOMEDRIVE|HOMEPATH|HOMESHARE|PSHOME|HOME)";

    /// <summary>
    /// Rules injected into the agent's system prompt whenever the bash tool is enabled. Kept next
    /// to the enforcement code so the two cannot drift apart.
    /// </summary>
    internal const string SystemPromptGuidance =
        @"- NEVER assign to $HOME / $home, $env:HOME, $env:USERPROFILE, $env:HOMEDRIVE, $env:HOMEPATH, or any other variable that names the user's home directory. In PowerShell $HOME is a read-only, AllScope automatic variable: an assignment such as $HOME = 'C:\Temp\scratch' fails with a non-terminating error while $HOME still resolves to the real user profile, so a following Remove-Item -Recurse -Force $HOME can erase the whole profile (SSH/PGP keys, credentials, documents). Use a differently named variable (for example $scratch) that holds an explicit path under the work directory.
- NEVER use $HOME, ~, %USERPROFILE%, $env:USERPROFILE, or the literal home path as the target of a delete, recursive delete, clear or format command. Shell commands are not confined to the work directory.
- Before any recursive delete, print the fully resolved absolute path (for example with Resolve-Path) and verify it is inside the work directory; never delete a path held in a variable whose assignment could have failed. Prefer explicit workspace-relative paths and use -WhatIf first when it is available.
- Never hide a $HOME assignment or a home-directory delete inside a generated script file, Invoke-Expression, an encoded command, or any other indirection: the same rules still apply to the code that eventually runs.";

    /// <summary>Appended to the prompt rules when the guard is actually enforcing them.</summary>
    internal const string EnforcementNote =
        "The harness refuses such commands before the shell starts; rewrite the command instead of trying to work around the check.";

    internal const string HomeAssignmentReason =
        "Assigning to $HOME or another home-directory variable is forbidden. In PowerShell $HOME is read-only and AllScope: " +
        "the assignment fails with a non-terminating error while $HOME still points at the real user profile, so a following " +
        "recursive delete can erase the entire profile. Use a differently named variable (for example $scratch) holding " +
        "an explicit path under the work directory.";

    internal const string DestructiveHomeReason =
        "Destructive commands that reference the user's home directory ($HOME, ~, $env:USERPROFILE, %USERPROFILE%, " +
        "or the literal profile path) are refused. Shell commands are not confined to the work directory. Print the " +
        "resolved absolute path first, verify that it is inside the work directory, and then use an explicit " +
        "workspace-relative path.";

    // ---- Rule 1: home-variable assignment / redeclaration -------------------

    /// <summary><c>$HOME = ...</c>, <c>$env:USERPROFILE += ...</c>, <c>${env:HOME} = ...</c>.</summary>
    private static readonly Regex DirectHomeAssignment = new(
        @"\$\{?\s*(?:env:|variable:)?(?:" + HomeVariable + @")\b\}?\s*(?:\+=|-=|\*=|/=|%=|=)(?![=~])", Rx);

    /// <summary><c>HOME=/tmp</c>, <c>export HOME=/tmp</c>, <c>declare -x HOME=/tmp</c> at a statement start.</summary>
    private static readonly Regex StatementHomeAssignment = new(
        @"(?:^|[;&|\r\n(]\s*)(?:export\s+|env\s+|declare\s+(?:-\w+\s+)*|readonly\s+|local\s+|typeset\s+|set\s+)?" +
        @"(?:" + HomeVariable + @")\s*(?:\+=|=)(?![=~])", Rx);

    /// <summary><c>unset HOME</c> / <c>export -n HOME</c>.</summary>
    private static readonly Regex HomeVariableUnset = new(
        @"\b(?:unset|export\s+-n)\s+[^;\r\n|&]{0,120}?\b(?:" + HomeVariable + @")\b", Rx);

    /// <summary><c>set HOME=C:\Temp</c> and <c>set "USERPROFILE=C:\Temp"</c> (cmd.exe).</summary>
    private static readonly Regex CmdSetHomeAssignment = new(
        @"\bset\s+(?:/\w+\s+)?[""']?(?:" + HomeVariable + @")\s*=(?![=~])", Rx);

    /// <summary><c>setx HOME C:\Temp</c> (cmd.exe; the value is separated by whitespace).</summary>
    private static readonly Regex CmdSetxHome = new(
        @"\bsetx\s+(?:/\w+\s+)?[""']?(?:" + HomeVariable + @")\b", Rx);

    /// <summary><c>Set-Variable -Name HOME -Value ...</c>, <c>Remove-Variable -Name 'HOME'</c>, etc.</summary>
    private static readonly Regex HomeVariableCmdletWithName = new(
        @"\b(?:set-variable|new-variable|remove-variable|clear-variable|rename-variable|sv|nv|rv|clv)\b" +
        @"[^;\r\n|&]{0,120}?-(?:New)?Name\s+[""']?(?:" + HomeVariable + @")\b", Rx);

    /// <summary><c>sv HOME value</c>, <c>Remove-Variable 'HOME'</c> (positional name).</summary>
    private static readonly Regex HomeVariableCmdletPositional = new(
        @"\b(?:set-variable|new-variable|remove-variable|clear-variable|rename-variable|sv|nv|rv|clv)\s+" +
        @"[""']?(?:" + HomeVariable + @")\b", Rx);

    /// <summary>
    /// <c>Set-Item Env:HOME</c>, <c>Remove-Item Variable:USERPROFILE</c>, etc. The lookbehind
    /// excludes <c>$env:HOME</c> (a read) so only provider-path writes are matched.
    /// </summary>
    private static readonly Regex HomeProviderItem = new(
        @"\b(?:set-item|new-item|remove-item|clear-item|set-content|add-content|si|ni|ri|rm|del|erase|clc|sc)\b" +
        @"[^;\r\n|&]{0,120}?(?<![\$\w])(?:variable:|env:)[\\/]?[""']?(?:" + HomeVariable + @")\b", Rx);

    /// <summary><c>[Environment]::SetEnvironmentVariable('HOME', ...)</c>.</summary>
    private static readonly Regex SetEnvironmentVariableCall = new(
        @"\[\s*(?:System\.)?Environment\s*\]\s*::\s*SetEnvironmentVariable\s*\(\s*[""'](?:" + HomeVariable + @")\b", Rx);

    /// <summary><c>(Get-Variable HOME).Value = 'C:\Temp'</c>.</summary>
    private static readonly Regex HomeVariableValueAssignment = new(
        @"\bget-variable\b[^)\r\n;|]{0,120}?\b(?:" + HomeVariable + @")\b[^)\r\n;|]{0,40}?\)\s*\.Value\s*=(?![=~])", Rx);

    // ---- Rule 2: destructive verb + home-directory reference -----------------

    /// <summary>Variables, cmd environment expansions, and a bare <c>~</c> path.</summary>
    private static readonly Regex HomeReference = new(
        @"\$\{?\s*(?:env:|variable:)?(?:" + HomeVariable + @")\b" +
        @"|%(?:" + HomeVariable + @")%" +
        @"|(?<![=\w~])~(?=[/\\*'""\s,;|)\]}]|$)", Rx);

    /// <summary>Delete / clear / format verbs across PowerShell, cmd.exe and POSIX shells.</summary>
    private static readonly Regex DestructiveCommand = new(
        @"(?<![A-Za-z0-9_-])" +
        @"(?:remove-item\w*|clear-item\w*|clear-content|clear-recyclebin|clear-disk|format-volume|format|diskpart|" +
        @"ri|rm|del|erase|rd|rmdir|unlink|shred|truncate|mkfs\w*|wipefs|dd|" +
        @"git\s+clean|find\s+[^;\r\n|&]{0,160}?-delete|rsync\s+[^;\r\n|&]{0,160}?--delete|" +
        @"robocopy\s+[^;\r\n|&]{0,160}?/mir|xargs\s+[^;\r\n|&]{0,80}?\brm\b)\b", Rx);

    /// <summary>
    /// The machine's actual user-profile path and its parent (<c>C:\Users</c> / <c>/home</c>), so a
    /// literal path is refused too. Null when the platform reports no usable home directory.
    /// </summary>
    private static readonly Regex? HomePathLiteral = BuildHomePathRegex();

    /// <summary>
    /// Inspects <paramref name="command"/> and returns a refusal, or <see langword="null"/> when the
    /// command does not match any rule. Never throws for arbitrary command text.
    /// </summary>
    internal static ShellGuardViolation? Inspect(string? command)
    {
        if (string.IsNullOrEmpty(command)) return null;

        // "code" blanks quoted literals and comments: used for direct-assignment rules so that
        // `grep '$HOME = ...' .` is not mistaken for an assignment. "visible" keeps quoted text
        // (paths are usually quoted!) and blanks only comments.
        var code = Mask(command, maskQuotedText: true);
        var visible = Mask(command, maskQuotedText: false);

        if (DirectHomeAssignment.IsMatch(code) ||
            StatementHomeAssignment.IsMatch(code) ||
            HomeVariableUnset.IsMatch(code) ||
            CmdSetHomeAssignment.IsMatch(visible) ||
            CmdSetxHome.IsMatch(visible) ||
            HomeVariableCmdletWithName.IsMatch(visible) ||
            HomeVariableCmdletPositional.IsMatch(visible) ||
            HomeProviderItem.IsMatch(visible) ||
            SetEnvironmentVariableCall.IsMatch(visible) ||
            HomeVariableValueAssignment.IsMatch(visible))
        {
            return new ShellGuardViolation(ShellGuardRule.HomeVariableAssignment, HomeAssignmentReason);
        }

        if (DestructiveCommand.IsMatch(visible) &&
            (HomeReference.IsMatch(visible) || HasLiteralHomePath(visible)))
        {
            return new ShellGuardViolation(ShellGuardRule.DestructiveHomePath, DestructiveHomeReason);
        }

        return null;
    }

    private static bool HasLiteralHomePath(string visible) =>
        HomePathLiteral is { } literal && literal.IsMatch(visible);

    private static Regex? BuildHomePathRegex()
    {
        var paths = new List<string>(4);
        string? home;
        try
        {
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        catch (Exception)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(home))
        {
            var trimmed = TrimSeparators(home);
            if (trimmed.Length >= 4) paths.Add(trimmed);

            var parent = TrimSeparators(Path.GetDirectoryName(trimmed) ?? string.Empty);
            var root = Path.GetPathRoot(trimmed) ?? string.Empty;
            if (parent.Length >= 4 && !string.Equals(parent, TrimSeparators(root), StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(parent, root, StringComparison.OrdinalIgnoreCase))
            {
                paths.Add(parent);
            }
        }

        if (paths.Count == 0) return null;

        // Match both separator spellings (C:\Users\x and C:/Users/x). The lookarounds stop short
        // paths such as "/home" from matching "/homepage" or a workspace folder called "./home".
        var alternatives = new List<string>(paths.Count * 2);
        foreach (var path in paths)
        {
            alternatives.Add(Regex.Escape(path));
            alternatives.Add(Regex.Escape(path.Replace('\\', '/')));
        }

        return new Regex(
            @"(?<![A-Za-z0-9_.\-/\\])(?:" + string.Join("|", alternatives) + @")(?![A-Za-z0-9_.\-])", Rx);
    }

    private static string TrimSeparators(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>
    /// Blanks comments and (optionally) quoted literals while preserving length and line breaks, so
    /// the regexes still see statement boundaries. Handles PowerShell/bash single and double
    /// quotes, doubled single quotes, backtick/backslash escapes and PowerShell block comments.
    /// </summary>
    private static string Mask(string command, bool maskQuotedText)
    {
        var sb = new StringBuilder(command.Length);
        char quote = '\0';
        var lineComment = false;
        var blockComment = false;

        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];

            if (blockComment)
            {
                sb.Append(' ');
                if (ch == '#' && i + 1 < command.Length && command[i + 1] == '>')
                {
                    i++;
                    sb.Append(' ');
                    blockComment = false;
                }
                continue;
            }

            if (lineComment)
            {
                if (ch is '\r' or '\n')
                {
                    lineComment = false;
                    sb.Append(ch);
                }
                else
                {
                    sb.Append(' ');
                }
                continue;
            }

            if (quote != '\0')
            {
                sb.Append(maskQuotedText ? ' ' : ch);

                // Backticks escape in PowerShell; a backslash escapes only inside double quotes
                // (a trailing 'C:\Temp\' in single quotes is a literal backslash, not an escape).
                if ((ch == '`' || (ch == '\\' && quote == '"')) && i + 1 < command.Length)
                {
                    i++;
                    sb.Append(maskQuotedText ? ' ' : command[i]);
                    continue;
                }

                if (ch == quote)
                {
                    // PowerShell escapes a single quote inside a single-quoted string by doubling it.
                    if (quote == '\'' && i + 1 < command.Length && command[i + 1] == '\'')
                    {
                        i++;
                        sb.Append(maskQuotedText ? ' ' : command[i]);
                        continue;
                    }
                    quote = '\0';
                }
                continue;
            }

            if (ch is '\'' or '"')
            {
                quote = ch;
                sb.Append(maskQuotedText ? ' ' : ch);
                continue;
            }

            if (ch == '<' && i + 1 < command.Length && command[i + 1] == '#')
            {
                blockComment = true;
                sb.Append(' ');
                sb.Append(' ');
                i++;
                continue;
            }

            if (ch == '#' && IsCommentStart(command, i))
            {
                lineComment = true;
                sb.Append(' ');
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static bool IsCommentStart(string command, int index)
    {
        if (index == 0) return true;
        var previous = command[index - 1];
        return char.IsWhiteSpace(previous) || previous is ';' or '&' or '|' or '(' or '{' or '}';
    }
}
