using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SharpCoder.Cli;

/// <summary>
/// Resolves and launches the user's external text editor for <c>Ctrl+E</c> and <c>/edit</c>.
/// Runs attached directly to the host console so both terminal editors (<c>vim</c>, <c>nvim</c>,
/// <c>nano</c>, <c>hx</c>) and GUI editors (<c>code --wait</c>, <c>notepad</c>) work on Windows,
/// Linux, and macOS — even when an agent container sandbox is active.
/// </summary>
internal static class ExternalEditorLauncher
{
    internal const string EditorEnvVariable = "SHARPCODER_EDITOR";

    internal sealed record EditResult(bool Succeeded, string Content, string? ErrorMessage = null);

    /// <summary>
    /// Resolves the editor command string using precedence:
    /// configured (<c>--editor</c> / YAML <c>editor</c>) &gt; <c>SHARPCODER_EDITOR</c> &gt;
    /// <c>VISUAL</c> &gt; <c>EDITOR</c> &gt; platform default (<c>notepad.exe</c> on Windows,
    /// <c>nano</c> if on <c>PATH</c> else <c>vi</c> on Unix).
    /// </summary>
    internal static string ResolveEditorCommand(
        string? configuredEditor,
        Func<string, string?>? getEnv = null,
        bool? isWindows = null,
        Func<string, bool>? fileExists = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var windows = isWindows ?? OperatingSystem.IsWindows();
        fileExists ??= File.Exists;

        if (!string.IsNullOrWhiteSpace(configuredEditor))
            return configuredEditor.Trim();

        foreach (var variable in new[] { EditorEnvVariable, "VISUAL", "EDITOR" })
        {
            var value = getEnv(variable);
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        if (windows)
            return "notepad.exe";

        var pathEnv = getEnv("PATH");
        if (FindOnUnixPath("nano", pathEnv, fileExists) is not null)
            return "nano";

        return "vi";
    }

    /// <summary>
    /// Splits an editor command line into executable + arguments, honoring single and double quotes
    /// so Windows paths with spaces and quoted flags like <c>nvim -c "set wrap"</c> work without
    /// invoking an intermediate shell.
    /// </summary>
    internal static (string Executable, IReadOnlyList<string> Arguments) SplitCommandLine(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("Editor command must not be empty.", nameof(command));

        var tokens = new List<string>();
        var current = new StringBuilder();
        var inSingle = false;
        var inDouble = false;
        var hasToken = false;

        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];
            if (inSingle)
            {
                if (ch == '\'')
                    inSingle = false;
                else
                    current.Append(ch);
                continue;
            }

            if (inDouble)
            {
                if (ch == '"')
                {
                    inDouble = false;
                }
                else if (ch == '\\' && i + 1 < command.Length && command[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    current.Append(ch);
                }
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }

            hasToken = true;
            if (ch == '\'')
                inSingle = true;
            else if (ch == '"')
                inDouble = true;
            else
                current.Append(ch);
        }

        if (hasToken)
            tokens.Add(current.ToString());

        if (tokens.Count == 0 || string.IsNullOrWhiteSpace(tokens[0]))
            throw new ArgumentException("Editor command must include an executable.", nameof(command));

        var executable = tokens[0];
        var args = tokens.Count > 1 ? tokens.GetRange(1, tokens.Count - 1) : [];
        return (executable, args);
    }

    /// <summary>
    /// Builds a <see cref="ProcessStartInfo"/> that launches the resolved editor attached to the
    /// inherited console stdio. On Windows, <c>.cmd</c>/<c>.bat</c> shims (such as VS Code's
    /// <c>code.cmd</c>) are resolved via <c>PATH</c>+<c>PATHEXT</c> and invoked through
    /// <c>cmd.exe /d /s /c</c> because <c>CreateProcess</c> cannot execute batch shims directly.
    /// </summary>
    internal static ProcessStartInfo BuildProcessStartInfo(
        string editorCommand,
        string tempFilePath,
        bool? isWindows = null,
        string? pathEnv = null,
        string? pathExtEnv = null,
        Func<string, bool>? fileExists = null)
    {
        var windows = isWindows ?? OperatingSystem.IsWindows();
        pathEnv ??= Environment.GetEnvironmentVariable("PATH");
        pathExtEnv ??= Environment.GetEnvironmentVariable("PATHEXT");
        fileExists ??= File.Exists;

        var (executable, args) = SplitCommandLine(editorCommand);

        if (windows)
        {
            var resolved = ResolveWindowsExecutable(executable, pathEnv, pathExtEnv, fileExists) ?? executable;
            var ext = Path.GetExtension(resolved);
            if (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            {
                var cmdArgs = new List<string>(args.Count + 2) { QuoteForCmd(resolved) };
                for (var i = 0; i < args.Count; i++)
                    cmdArgs.Add(QuoteForCmd(args[i]));
                cmdArgs.Add(QuoteForCmd(tempFilePath));

                var comSpec = Environment.GetEnvironmentVariable("COMSPEC");
                var cmdExe = string.IsNullOrWhiteSpace(comSpec) ? "cmd.exe" : comSpec;
                return new ProcessStartInfo(cmdExe)
                {
                    Arguments = $"/d /s /c \"{string.Join(' ', cmdArgs)}\"",
                    UseShellExecute = false,
                };
            }

            executable = resolved;
        }

        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
        };
        for (var i = 0; i < args.Count; i++)
            psi.ArgumentList.Add(args[i]);
        psi.ArgumentList.Add(tempFilePath);
        return psi;
    }

    /// <summary>
    /// Writes <paramref name="initialContent"/> to a private temporary Markdown file, opens the
    /// resolved external editor attached to the terminal, waits for it to exit, and returns the
    /// edited content.
    /// </summary>
    internal static async Task<EditResult> EditAsync(
        string initialContent,
        string? configuredEditor,
        Action? beforeLaunch = null,
        Action? afterExit = null,
        CancellationToken cancellationToken = default)
    {
        var tempFile = Path.Combine(
            Path.GetTempPath(),
            $"sharpcoder-prompt-{Guid.NewGuid():N}.md");

        try
        {
            var normalizedInitial = ReplInputBuffer.NormalizeLineEndings(initialContent);
            await File.WriteAllTextAsync(
                    tempFile,
                    normalizedInitial,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    cancellationToken)
                .ConfigureAwait(false);
            SessionPermissions.SetUserOnlyFile(tempFile);

            var command = ResolveEditorCommand(configuredEditor);
            ProcessStartInfo psi;
            try
            {
                psi = BuildProcessStartInfo(command, tempFile);
            }
            catch (ArgumentException ex)
            {
                return new EditResult(false, initialContent, ex.Message);
            }

            beforeLaunch?.Invoke();
            try
            {
                using var process = Process.Start(psi);
                if (process is null)
                    return new EditResult(false, initialContent, $"Failed to start editor '{command}'.");

                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    return new EditResult(
                        false,
                        initialContent,
                        $"Editor '{command}' exited with code {process.ExitCode}; keeping previous draft.");
                }
            }
            catch (Win32Exception ex)
            {
                return new EditResult(
                    false,
                    initialContent,
                    $"Could not launch editor '{command}': {ex.Message}. Set SHARPCODER_EDITOR, VISUAL, EDITOR, or --editor.");
            }
            catch (FileNotFoundException ex)
            {
                return new EditResult(
                    false,
                    initialContent,
                    $"Could not launch editor '{command}': {ex.Message}. Set SHARPCODER_EDITOR, VISUAL, EDITOR, or --editor.");
            }
            finally
            {
                afterExit?.Invoke();
            }

            var raw = await File.ReadAllTextAsync(tempFile, Encoding.UTF8, cancellationToken)
                .ConfigureAwait(false);
            return new EditResult(true, NormalizeEditedContent(raw));
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile))
                    File.Delete(tempFile);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
        }
    }

    /// <summary>
    /// Normalizes line endings from an editor save and strips the single trailing POSIX newline
    /// that editors such as vim and nano automatically append to every file.
    /// </summary>
    internal static string NormalizeEditedContent(string raw)
    {
        var normalized = ReplInputBuffer.NormalizeLineEndings(raw);
        if (normalized.EndsWith('\n'))
            normalized = normalized[..^1];
        return normalized;
    }

    internal static string? ResolveWindowsExecutable(
        string executable,
        string? pathEnv,
        string? pathExtEnv,
        Func<string, bool> fileExists)
    {
        var extensions = ParsePathExt(pathExtEnv);
        var hasExtension = Path.HasExtension(executable);
        var hasDirectory = executable.IndexOfAny(['\\', '/', ':']) >= 0;

        if (hasDirectory)
        {
            if (fileExists(executable))
                return executable;
            if (!hasExtension)
            {
                foreach (var ext in extensions)
                {
                    var candidate = executable + ext;
                    if (fileExists(candidate))
                        return candidate;
                }
            }
            return null;
        }

        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        foreach (var rawDir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (dir.Length == 0)
                continue;

            var basePath = Path.Combine(dir, executable);
            if (hasExtension)
            {
                if (fileExists(basePath))
                    return basePath;
            }
            else
            {
                foreach (var ext in extensions)
                {
                    var candidate = basePath + ext;
                    if (fileExists(candidate))
                        return candidate;
                }
                if (fileExists(basePath))
                    return basePath;
            }
        }

        return null;
    }

    private static string[] ParsePathExt(string? pathExtEnv)
    {
        if (string.IsNullOrWhiteSpace(pathExtEnv))
            return [".COM", ".EXE", ".BAT", ".CMD"];

        var list = new List<string>();
        foreach (var raw in pathExtEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var ext = raw.Trim();
            if (ext.Length == 0)
                continue;
            list.Add(ext.StartsWith('.') ? ext : "." + ext);
        }
        return list.Count > 0 ? [.. list] : [".COM", ".EXE", ".BAT", ".CMD"];
    }

    private static string? FindOnUnixPath(string name, string? pathEnv, Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;
        foreach (var dir in pathEnv.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (fileExists(candidate))
                return candidate;
        }
        return null;
    }

    internal static string QuoteForCmd(string arg)
    {
        if (arg.Length == 0)
            return "\"\"";
        var needsQuotes = arg.IndexOfAny([' ', '\t', '"', '&', '|', '<', '>', '^', '(', ')']) >= 0;
        if (!needsQuotes)
            return arg;
        return "\"" + arg.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
