using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SharpCoder.Cli;

/// <summary>Dockerfile build configuration parsed from the safe subset of <c>devcontainer.json</c>.</summary>
internal sealed record DevContainerBuildSpec(
    string DockerfileFullPath,
    string ContextFullPath,
    string? Target,
    IReadOnlyDictionary<string, string> Args,
    string ContentHash);

/// <summary>
/// Safe subset of a workspace <c>devcontainer.json</c> file. Unsafe host-escaping fields
/// (<c>initializeCommand</c>, <c>mounts</c>, <c>runArgs</c>, <c>privileged</c>, etc.) are blocked
/// and surfaced in <see cref="Warnings"/> rather than executed.
/// </summary>
internal sealed record DevContainerSpec(
    string SourcePath,
    string? Name,
    string? Image,
    DevContainerBuildSpec? Build,
    string WorkspaceFolder,
    string? RemoteUser,
    IReadOnlyDictionary<string, string> ContainerEnv,
    IReadOnlyList<string>? PostCreateCommand,
    bool PostCreateIsShellCommand,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Discovers and validates the safe subset of <c>.devcontainer/devcontainer.json</c> (or
/// <c>.devcontainer.json</c>) inside a workspace directory. Zero external dependencies: parses
/// JSONC (comments and trailing commas) via <see cref="System.Text.Json"/>.
/// </summary>
internal static class DevContainerConfig
{
    internal const string DefaultWorkspaceFolder = "/workspace";

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly Regex EnvKeyRegex = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    private static readonly Regex TargetNameRegex = new("^[A-Za-z0-9._-]+$", RegexOptions.Compiled);
    private static readonly Regex UserNameRegex = new("^[A-Za-z0-9_.-]+(:[A-Za-z0-9_.-]+)?$", RegexOptions.Compiled);

    private static readonly HashSet<string> BlockedSecurityFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "initializeCommand",
        "runArgs",
        "mounts",
        "privileged",
        "capAdd",
        "securityOpt",
        "init",
        "workspaceMount",
        "overrideCommand",
    };

    /// <summary>Finds <c>.devcontainer/devcontainer.json</c> or <c>.devcontainer.json</c> under <paramref name="workDirectory"/>.</summary>
    internal static string? FindConfigFile(string workDirectory)
    {
        var canonicalRoot = Path.GetFullPath(workDirectory);
        string[] candidates =
        [
            Path.Combine(canonicalRoot, ".devcontainer", "devcontainer.json"),
            Path.Combine(canonicalRoot, ".devcontainer.json"),
        ];

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate) && ResolveWithinWorkspace(canonicalRoot, candidate) is not null)
                return candidate;
        }
        return null;
    }

    /// <summary>Loads and validates a workspace's devcontainer spec, or returns <see langword="null"/> when none exists.</summary>
    internal static DevContainerSpec? TryLoad(string workDirectory)
    {
        var path = FindConfigFile(workDirectory);
        if (path is null)
            return null;
        return LoadFromFile(workDirectory, path);
    }

    /// <summary>Loads and validates <paramref name="configFilePath"/> inside <paramref name="workDirectory"/>.</summary>
    internal static DevContainerSpec LoadFromFile(string workDirectory, string configFilePath)
    {
        var canonicalRoot = Path.GetFullPath(workDirectory);
        var resolvedConfig = ResolveWithinWorkspace(canonicalRoot, configFilePath)
            ?? throw new InvalidOperationException($"devcontainer.json path '{configFilePath}' escapes the work directory.");

        string jsonText;
        try
        {
            jsonText = File.ReadAllText(resolvedConfig);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Could not read '{resolvedConfig}': {ex.Message}", ex);
        }

        return Parse(canonicalRoot, resolvedConfig, jsonText);
    }

    /// <summary>Parses and validates JSONC text for <paramref name="configFilePath"/> within <paramref name="workDirectory"/>.</summary>
    internal static DevContainerSpec Parse(string workDirectory, string configFilePath, string jsonText)
    {
        var canonicalRoot = Path.GetFullPath(workDirectory);
        var configDir = Path.GetDirectoryName(Path.GetFullPath(configFilePath)) ?? canonicalRoot;
        var warnings = new List<string>();

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonText, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid JSON in '{configFilePath}': {ex.Message}", ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"'{configFilePath}' must contain a JSON object.");

            var root = doc.RootElement;
            bool hasCompose = false;

            foreach (var prop in root.EnumerateObject())
            {
                if (BlockedSecurityFields.Contains(prop.Name))
                {
                    warnings.Add($"devcontainer.json: blocked '{prop.Name}' for sandbox safety.");
                }
                else if (string.Equals(prop.Name, "features", StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object && prop.Value.EnumerateObject().Any())
                        warnings.Add("devcontainer.json: 'features' are not installed by the native sandbox subset and were ignored.");
                }
                else if (string.Equals(prop.Name, "dockerComposeFile", StringComparison.OrdinalIgnoreCase))
                {
                    hasCompose = true;
                }
            }

            var name = TryGetSanitizedString(root, "name");
            var workspaceFolder = DefaultWorkspaceFolder;
            if (TryGetString(root, "workspaceFolder", out var rawFolder))
                workspaceFolder = ValidateWorkspaceFolder(rawFolder);

            var remoteUser = TryGetString(root, "remoteUser", out var rawRemoteUser)
                ? ValidateUser(rawRemoteUser, "remoteUser")
                : TryGetString(root, "containerUser", out var rawContainerUser)
                    ? ValidateUser(rawContainerUser, "containerUser")
                    : null;

            string? image = null;
            if (TryGetString(root, "image", out var rawImage))
                image = ValidateImageReference(rawImage, "devcontainer.json 'image'");

            DevContainerBuildSpec? buildSpec = null;
            if (root.TryGetProperty("build", out var buildElement))
            {
                buildSpec = ParseBuildObject(canonicalRoot, configDir, buildElement, warnings);
            }
            else if (TryGetString(root, "dockerFile", out var legacyDockerfile))
            {
                // Legacy devcontainer.json shorthand ("dockerFile" + optional "context").
                var legacyContext = TryGetString(root, "context", out var ctx) ? ctx : ".";
                buildSpec = BuildSpecFromPaths(canonicalRoot, configDir, legacyDockerfile, legacyContext, null, new Dictionary<string, string>());
            }

            if (image is null && buildSpec is null)
            {
                if (hasCompose)
                    throw new InvalidOperationException("devcontainer.json uses 'dockerComposeFile', which is not supported by the container sandbox. Specify 'image' or 'build.dockerfile', or pass --sandbox-image.");
                throw new InvalidOperationException("devcontainer.json must define 'image' or 'build.dockerfile' (or pass --sandbox-image).");
            }

            if (hasCompose)
                warnings.Add("devcontainer.json: 'dockerComposeFile' is unsupported and was ignored.");

            var containerEnv = new Dictionary<string, string>(StringComparer.Ordinal);
            ParseEnvObject(root, "containerEnv", workspaceFolder, containerEnv, warnings);
            ParseEnvObject(root, "remoteEnv", workspaceFolder, containerEnv, warnings);

            IReadOnlyList<string>? postCreateCommand = null;
            var postCreateIsShell = false;
            if (root.TryGetProperty("postCreateCommand", out var postCreateEl))
            {
                ParsePostCreateCommand(postCreateEl, out postCreateCommand, out postCreateIsShell, warnings);
            }

            return new DevContainerSpec(
                SourcePath: configFilePath,
                Name: name,
                Image: image,
                Build: buildSpec,
                WorkspaceFolder: workspaceFolder,
                RemoteUser: remoteUser,
                ContainerEnv: containerEnv,
                PostCreateCommand: postCreateCommand,
                PostCreateIsShellCommand: postCreateIsShell,
                Warnings: warnings);
        }
    }

    internal static string ValidateImageReference(string value, string label)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException($"{label} cannot be empty.");
        if (trimmed.StartsWith('-') || trimmed.Any(char.IsWhiteSpace) || trimmed.Any(char.IsControl))
            throw new ArgumentException($"{label} '{trimmed}' is not a valid container image reference.");
        return trimmed;
    }

    internal static string ValidateMemoryLimit(string value)
    {
        var trimmed = value.Trim();
        if (!Regex.IsMatch(trimmed, "^[1-9][0-9]*[bBkKmMgG]?$"))
            throw new ArgumentException($"Invalid --sandbox-memory '{value}'. Expected a positive size such as 2g, 4g, or 512m.");
        return trimmed.ToLowerInvariant();
    }

    private static string ValidateWorkspaceFolder(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || !trimmed.StartsWith('/') || trimmed.Any(char.IsControl) || trimmed.Contains('\\'))
            throw new InvalidOperationException($"devcontainer.json 'workspaceFolder' must be a clean absolute POSIX path (got '{raw}').");
        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
            throw new InvalidOperationException($"devcontainer.json 'workspaceFolder' cannot be '/' or contain '.'/'..' segments (got '{raw}').");
        return "/" + string.Join('/', segments);
    }

    private static string ValidateUser(string raw, string field)
    {
        var trimmed = raw.Trim();
        if (!UserNameRegex.IsMatch(trimmed) || trimmed.StartsWith('-'))
            throw new InvalidOperationException($"devcontainer.json '{field}' contains an invalid user specification '{raw}'.");
        return trimmed;
    }

    private static DevContainerBuildSpec ParseBuildObject(
        string canonicalRoot,
        string configDir,
        JsonElement buildElement,
        List<string> warnings)
    {
        if (buildElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("devcontainer.json 'build' must be a JSON object.");

        if (!TryGetString(buildElement, "dockerfile", out var dockerfile))
            throw new InvalidOperationException("devcontainer.json 'build' requires 'dockerfile'.");

        var context = TryGetString(buildElement, "context", out var ctx) ? ctx : ".";
        string? target = null;
        if (TryGetString(buildElement, "target", out var rawTarget))
        {
            var t = rawTarget.Trim();
            if (!TargetNameRegex.IsMatch(t) || t.StartsWith('-'))
                throw new InvalidOperationException($"devcontainer.json 'build.target' is invalid: '{rawTarget}'.");
            target = t;
        }

        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        if (buildElement.TryGetProperty("args", out var argsElement))
        {
            if (argsElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("devcontainer.json 'build.args' must be a JSON object.");

            foreach (var prop in argsElement.EnumerateObject())
            {
                if (!EnvKeyRegex.IsMatch(prop.Name))
                    throw new InvalidOperationException($"devcontainer.json 'build.args' has invalid key '{prop.Name}'.");
                if (prop.Value.ValueKind != JsonValueKind.String)
                    continue;
                var val = prop.Value.GetString() ?? string.Empty;
                if (ContainsLocalEnvReference(val))
                {
                    warnings.Add($"devcontainer.json: skipped build.args.{prop.Name} because ${{localEnv:...}} host expansion is blocked.");
                    continue;
                }
                if (val.Any(char.IsControl))
                    throw new InvalidOperationException($"devcontainer.json 'build.args.{prop.Name}' contains control characters.");
                args[prop.Name] = val;
            }
        }

        return BuildSpecFromPaths(canonicalRoot, configDir, dockerfile, context, target, args);
    }

    private static DevContainerBuildSpec BuildSpecFromPaths(
        string canonicalRoot,
        string configDir,
        string dockerfileRelative,
        string contextRelative,
        string? target,
        Dictionary<string, string> args)
    {
        if (Path.IsPathRooted(dockerfileRelative) || dockerfileRelative.Any(char.IsControl))
            throw new InvalidOperationException($"devcontainer.json 'build.dockerfile' must be a relative path inside the workspace (got '{dockerfileRelative}').");
        if (Path.IsPathRooted(contextRelative) || contextRelative.Any(char.IsControl))
            throw new InvalidOperationException($"devcontainer.json 'build.context' must be a relative path inside the workspace (got '{contextRelative}').");

        var combinedDockerfile = Path.GetFullPath(Path.Combine(configDir, dockerfileRelative));
        var resolvedDockerfile = ResolveWithinWorkspace(canonicalRoot, combinedDockerfile)
            ?? throw new InvalidOperationException($"devcontainer.json 'build.dockerfile' ('{dockerfileRelative}') escapes the work directory.");

        var combinedContext = Path.GetFullPath(Path.Combine(configDir, contextRelative));
        var resolvedContext = ResolveWithinWorkspace(canonicalRoot, combinedContext)
            ?? throw new InvalidOperationException($"devcontainer.json 'build.context' ('{contextRelative}') escapes the work directory.");

        var hashInput = new StringBuilder();
        hashInput.AppendLine(resolvedDockerfile);
        hashInput.AppendLine(target ?? string.Empty);
        foreach (var kv in args.OrderBy(k => k.Key, StringComparer.Ordinal))
            hashInput.AppendLine($"{kv.Key}={kv.Value}");
        if (File.Exists(resolvedDockerfile))
            hashInput.Append(File.ReadAllText(resolvedDockerfile));

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(hashInput.ToString()));
        var contentHash = Convert.ToHexString(hashBytes)[..12].ToLowerInvariant();

        return new DevContainerBuildSpec(
            DockerfileFullPath: resolvedDockerfile,
            ContextFullPath: resolvedContext,
            Target: target,
            Args: args,
            ContentHash: contentHash);
    }

    private static void ParseEnvObject(
        JsonElement root,
        string propertyName,
        string workspaceFolder,
        Dictionary<string, string> target,
        List<string> warnings)
    {
        if (!root.TryGetProperty(propertyName, out var envElement))
            return;
        if (envElement.ValueKind != JsonValueKind.Object)
        {
            warnings.Add($"devcontainer.json: '{propertyName}' was not a JSON object and was ignored.");
            return;
        }

        foreach (var prop in envElement.EnumerateObject())
        {
            if (!EnvKeyRegex.IsMatch(prop.Name))
            {
                warnings.Add($"devcontainer.json: skipped invalid environment variable name '{prop.Name}' in '{propertyName}'.");
                continue;
            }
            if (prop.Value.ValueKind != JsonValueKind.String)
                continue;
            var rawVal = prop.Value.GetString() ?? string.Empty;
            if (ContainsLocalEnvReference(rawVal))
            {
                warnings.Add($"devcontainer.json: blocked '{propertyName}.{prop.Name}' because ${{localEnv:...}} host expansion is disallowed.");
                continue;
            }
            if (rawVal.Any(c => char.IsControl(c) && c != '\t'))
            {
                warnings.Add($"devcontainer.json: skipped '{propertyName}.{prop.Name}' because it contains control characters.");
                continue;
            }

            var expanded = rawVal.Replace("${containerWorkspaceFolder}", workspaceFolder, StringComparison.Ordinal);
            target[prop.Name] = expanded;
        }
    }

    private static void ParsePostCreateCommand(
        JsonElement element,
        out IReadOnlyList<string>? command,
        out bool isShell,
        List<string> warnings)
    {
        command = null;
        isShell = false;

        if (element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString()?.Trim();
            if (!string.IsNullOrEmpty(text))
            {
                command = [text];
                isShell = true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                    list.Add(s);
            }
            if (list.Count > 0)
            {
                command = list;
                isShell = false;
            }
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            warnings.Add("devcontainer.json: object-form 'postCreateCommand' is not supported and was skipped.");
        }
    }

    private static bool ContainsLocalEnvReference(string value) =>
        value.Contains("${localEnv:", StringComparison.OrdinalIgnoreCase) ||
        value.Contains("${localWorkspaceFolder", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetString(JsonElement obj, string name, out string value)
    {
        if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString() ?? string.Empty;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static string? TryGetSanitizedString(JsonElement obj, string name)
    {
        if (!TryGetString(obj, name, out var raw))
            return null;
        var clean = new string(raw.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > 0 ? clean : null;
    }

    /// <summary>
    /// Confines a host path to <paramref name="canonicalRoot"/> both lexically and across any
    /// existing symlink/reparse-point segments.
    /// </summary>
    private static string? ResolveWithinWorkspace(string canonicalRoot, string candidatePath)
    {
        var fullRoot = Path.GetFullPath(canonicalRoot);
        var fullPath = Path.GetFullPath(Path.IsPathRooted(candidatePath)
            ? candidatePath
            : Path.Combine(fullRoot, candidatePath));

        if (!WorkspacePaths.IsAtOrUnder(fullPath, fullRoot))
            return null;

        if (!Directory.Exists(fullRoot))
            return fullPath;

        var relative = Path.GetRelativePath(fullRoot, fullPath);
        if (relative == ".")
            return fullPath;

        var resolvedRoot = ResolveFinalTarget(fullRoot, isDirectory: true) ?? fullRoot;
        var current = fullRoot;
        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(current);
            }
            catch (FileNotFoundException)
            {
                break;
            }
            catch (DirectoryNotFoundException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return null;
            }

            if ((attrs & FileAttributes.ReparsePoint) == 0)
                continue;

            var target = ResolveFinalTarget(current, (attrs & FileAttributes.Directory) != 0);
            if (target is null)
                return null;
            if (!WorkspacePaths.IsAtOrUnder(target, fullRoot) &&
                !WorkspacePaths.IsAtOrUnder(target, resolvedRoot))
            {
                return null;
            }
        }

        return fullPath;
    }

    private static string? ResolveFinalTarget(string path, bool isDirectory)
    {
        try
        {
            FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
            return resolved is not null ? Path.GetFullPath(resolved.FullName) : Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}
