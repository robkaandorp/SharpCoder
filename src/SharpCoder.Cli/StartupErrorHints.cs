namespace SharpCoder.Cli;

/// <summary>
/// Turns a startup failure into an actionable message. Provider and shell construction throw
/// bare <see cref="InvalidOperationException"/>s; without a hint the human sees only the raw text.
/// Pure string mapping so it can be unit-tested without constructing a client or an agent.
/// </summary>
internal static class StartupErrorHints
{
    /// <summary>Returns a hint line for <paramref name="message"/>, or <c>null</c> when none applies.</summary>
    public static string? For(string message)
    {
        if (string.IsNullOrEmpty(message))
            return null;

        // A model the provider's fetched list does not offer (AgentFactory startup check). Matched first:
        // the message can contain a server URL or a model id that other rules would misread.
        if (message.StartsWith("model '", StringComparison.Ordinal) &&
            (Contains(message, "is not available on") || Contains(message, "not a chat model")))
        {
            return "Check --model or the config file's model.name. After startup, /models lists what the provider offers; " +
                   "for ollama-local, 'ollama list' shows the pulled models.";
        }

        // More specific web-backend errors must win so a malformed URL is not mistaken for an
        // OLLAMA_API_KEY/OLLAMA_URL problem. Missing credentials name their exact variable below.
        if (Contains(message, "OLLAMA_WEB_URL"))
            return "Set OLLAMA_WEB_URL to an absolute HTTPS URL, or unset it to use https://ollama.com/.";
        if (Contains(message, "OLLAMA_API_KEY"))
            return "Set OLLAMA_API_KEY in the environment or --env <file> (or choose a different --model provider).";
        if (Contains(message, "GH_TOKEN") || Contains(message, "GITHUB_TOKEN"))
            return "Set GH_TOKEN or GITHUB_TOKEN in the environment or --env <file> for the copilot provider (or choose a different --model).";
        if (Contains(message, "OLLAMA_URL"))
            return "Check OLLAMA_URL in the environment or --env <file> (default: http://localhost:11434).";

        // Every shell-resolution failure in BashTools names its preference, pwsh or PowerShell.
        // Matching those (rather than any "bash" mention) avoids false hints for unrelated errors.
        if (Contains(message, "ShellPreference") || Contains(message, "pwsh") ||
            Contains(message, "PowerShell") || Contains(message, "usable shell"))
            return "Use --shell auto (or a shell installed on this machine); see --help for the list.";

        if (Contains(message, "Unknown LLM provider") || Contains(message, "LLM_PROVIDER"))
            return "Check --model and LLM_PROVIDER (environment or --env <file>); see --help for supported provider prefixes.";

        if (Contains(message, "--session") || Contains(message, "--save"))
            return "Managed sessions are automatic; see --help for --home, --no-session-history and /session.";

        if (Contains(message, "SHARPCODER_HOME") || Contains(message, "--home"))
            return "Check --home or SHARPCODER_HOME; the directory will hold config, sessions and workspaces.json.";

        if (Contains(message, "--config"))
            return "Check --config and the YAML file; see --help for the supported schema, or use /config save to write the current settings.";

        if (Contains(message, "WorkDirectory"))
            return "Check --workdir points to an existing directory.";

        if (Contains(message, "no matching entries in passwd file") ||
            Contains(message, "unable to find user") ||
            Contains(message, "unable to find group"))
        {
            return "The devcontainer.json remoteUser/containerUser does not exist in the sandbox image; " +
                "create it in the Dockerfile (USER) or remove the setting.";
        }

        if (Contains(message, "podman"))
            return "Ensure Podman is installed and its machine/service is running (e.g. 'podman machine start'), or try --sandbox docker.";

        if (Contains(message, "docker") || Contains(message, "container runtime"))
            return "Ensure Docker (or Podman) is installed and running, or pass --sandbox off to run on the host.";

        if (Contains(message, "devcontainer.json") || Contains(message, "--sandbox-image"))
            return "Pass --sandbox-image <image>, configure 'sandbox-image' in config.yaml, or fix .devcontainer/devcontainer.json.";

        if (Contains(message, "no usable SSH tools"))
            return "SFTP is unavailable on the server for read-only mode; reconnect with --ssh-mode confirm or enable the server's SFTP subsystem.";

        if (Contains(message, "ssh_known_hosts") || Contains(message, "StrictHostKeyChecking") || Contains(message, "host key"))
            return "Verify the remote host's SSH fingerprint in ~/.ssh/known_hosts or <home>/ssh_known_hosts (or connect interactively to review TOFU).";

        if (Contains(message, "SSH") || Contains(message, "--ssh"))
            return "Check --ssh target, ~/.ssh/config, SSH keys (-i / --ssh-key), or SSH_AUTH_SOCK; run SharpCoder.Cli --help for SSH options.";

        return null;
    }

    private static bool Contains(string message, string term) =>
        message.Contains(term, StringComparison.OrdinalIgnoreCase);
}
