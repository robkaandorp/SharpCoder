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
        if (Contains(message, "MISTRAL_API_URL"))
            return "Set MISTRAL_API_URL to https://api.mistral.ai, https://api.eu.mistral.ai, or https://api.us.mistral.ai (or unset it for the default).";
        if (Contains(message, "MISTRAL_API_KEY"))
            return "Set MISTRAL_API_KEY in the environment or --env <file> for the mistral provider (or choose a different --model).";
        if (Contains(message, "OLLAMA_URL"))
            return "Check OLLAMA_URL in the environment or --env <file> (default: http://localhost:11434).";

        // SSH-specific startup failures and sandbox conflicts must run before generic shell/container
        // rules so hostnames like 'pwsh.example' or '--ssh-sandbox' conflicts are never misclassified.
        if (Contains(message, "--ssh-sandbox") ||
            Contains(message, "Refusing SSH connection while container --sandbox is active"))
        {
            return "Container --sandbox cannot be combined with --ssh-sandbox or a workspace overlapping ~/.ssh, SSH keys, known_hosts, SSH_AUTH_SOCK, or SharpCoder home.";
        }

        if (Contains(message, "no usable SSH tools"))
        {
            return "No SSH tools can run under this mode and environment: enable SFTP on the server for --ssh-mode read-only, " +
                   "use an interactive terminal for --ssh-mode confirm, or pass explicit CLI -y with --ssh-mode full only if unattended remote execution is intended.";
        }

        if (Contains(message, "ssh_known_hosts") ||
            Contains(message, "StrictHostKeyChecking") ||
            (Contains(message, "SSH") && Contains(message, "host key")))
        {
            if (Contains(message, "mismatch") || Contains(message, "changed") || Contains(message, "revoked"))
                return "Remote SSH host key changed or is @revoked — verify the host out of band before updating ~/.ssh/known_hosts or <trusted-home>/ssh_known_hosts (pre-dotenv home).";
            if (Contains(message, "StrictHostKeyChecking"))
                return "StrictHostKeyChecking=yes rejects unknown host keys even interactively; add the verified key to ~/.ssh/known_hosts or adjust your SSH config.";
            if (Contains(message, "store") || Contains(message, "permission") || Contains(message, "unreadable") || Contains(message, "malformed"))
                return "Check permissions and integrity of ~/.ssh/known_hosts and <trusted-home>/ssh_known_hosts (pre-dotenv home).";
            return "Connect interactively to verify and pin the server's SHA-256 fingerprint in <trusted-home>/ssh_known_hosts (pre-dotenv home), or pre-populate ~/.ssh/known_hosts.";
        }

        if (Contains(message, "--ssh") ||
            Contains(message, "Inline passwords in ssh://") ||
            Contains(message, "SSH connection") ||
            Contains(message, "SSH authentication") ||
            Contains(message, "SSH config") ||
            Contains(message, "SSH target") ||
            Contains(message, "SSH mode") ||
            Contains(message, "SSH shell"))
        {
            return "Check --ssh target, ~/.ssh/config, --ssh-key <path>, or SSH_AUTH_SOCK; run SharpCoder.Cli --help for SSH options.";
        }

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

        return null;
    }

    private static bool Contains(string message, string term) =>
        message.Contains(term, StringComparison.OrdinalIgnoreCase);
}
