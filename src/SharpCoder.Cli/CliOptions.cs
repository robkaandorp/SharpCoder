using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.AI;
using ReasoningEffortLevel = Microsoft.Extensions.AI.ReasoningEffort;

namespace SharpCoder.Cli;

/// <summary>The command the user asked for: an interactive session or a one-shot task.</summary>
public enum Command
{
    /// <summary>Start (or continue) an interactive chat session. The default when no task is given.</summary>
    Chat,

    /// <summary>Run a single task, print the result, and exit.</summary>
    Run,
}

/// <summary>
/// Parsed command-line options. Providers are selected through a provider-prefixed model string
/// (<c>copilot/...</c>, <c>ollama-cloud/...</c>, <c>ollama-local/...</c>);
/// see <see cref="SharpCoder.Providers.ChatClientFactory"/>. Credentials are read from the
/// environment by the factory (<c>GITHUB_TOKEN</c>/<c>GH_TOKEN</c>, <c>OLLAMA_API_KEY</c>,
/// <c>OLLAMA_URL</c>, <c>LLM_PROVIDER</c>). <c>--env</c> values are applied before this object is
/// parsed in production, so they are visible to both parsing and provider construction.
/// </summary>
public sealed class CliOptions
{
    /// <summary>
    /// Context window the CLI assumes when <c>--context-tokens</c> is not passed. The library
    /// default is intentionally conservative (100k); the CLI is tuned for current frontier models,
    /// so it defaults to 1,000,000 instead. Set <c>--context-tokens</c> for smaller-window models.
    /// </summary>
    public const int DefaultContextTokens = 1_000_000;

    /// <summary>The command to run. Defaults to <see cref="Command.Chat"/>.</summary>
    public Command Command { get; init; } = Command.Chat;

    /// <summary>The task text for <c>run</c> and for seeding <c>chat</c>; <c>null</c> for a bare interactive session.</summary>
    public string? Task { get; init; }

    /// <summary>How the CLI renders assistant markdown. Defaults to <see cref="MarkdownMode.Auto"/>.</summary>
    public MarkdownMode Markdown { get; init; } = MarkdownMode.Auto;

    /// <summary>Provider-prefixed model string (e.g. <c>ollama-local/llama3</c>), or a bare model id.</summary>
    public string? Model { get; init; }

    /// <summary>True when <see cref="Model"/> was supplied explicitly via <c>-m</c>/<c>--model</c> on the command line (not from <c>config.yaml</c>).</summary>
    internal bool ModelFromExplicitCli { get; init; }

    /// <summary>Working directory the agent operates in. Defaults to the current directory.</summary>
    public string WorkDirectory { get; init; } = Directory.GetCurrentDirectory();

    /// <summary>Maximum tool-call iterations per execution.</summary>
    public int MaxSteps { get; init; } = 25;

    /// <summary>Enables the bash tool. Off by default; see the security notes in the README.</summary>
    public bool EnableBash { get; init; }

    /// <summary>
    /// Execution sandbox mode for bash commands: <see cref="SandboxMode.Off"/> (default),
    /// <see cref="SandboxMode.Container"/> (Docker or Podman), <see cref="SandboxMode.Docker"/>,
    /// or <see cref="SandboxMode.Podman"/>. Any non-off mode fails closed if the requested runtime
    /// is unavailable or unhealthy.
    /// </summary>
    public SandboxMode Sandbox { get; init; } = SandboxMode.Off;

    /// <summary>
    /// Explicit container image for sandbox mode (from <c>--sandbox-image</c> or YAML
    /// <c>sandbox-image</c>). CLI values override workspace <c>devcontainer.json</c>; YAML config
    /// values act as fallback when no workspace <c>devcontainer.json</c> is present.
    /// </summary>
    public string? SandboxImage { get; init; }

    /// <summary>True when <see cref="SandboxImage"/> was supplied explicitly on the command line.</summary>
    internal bool SandboxImageFromCli { get; init; }

    /// <summary>Optional container memory ceiling (e.g. <c>4g</c>, <c>2g</c>, <c>512m</c>); null uses 4g.</summary>
    public string? SandboxMemory { get; init; }

    /// <summary>When true, ignore workspace <c>.devcontainer/devcontainer.json</c> even in sandbox mode.</summary>
    public bool NoDevContainer { get; init; }

    /// <summary>
    /// When true in sandbox mode, starts a host-side read-only NuGet authentication proxy for private
    /// Azure DevOps Artifacts, GitHub Packages, and host-credentialed feeds without exposing host
    /// credentials inside the container.
    /// </summary>
    public bool SandboxNuGetAuth { get; init; }

    /// <summary>
    /// When true in sandbox mode, mounts the host's NuGet global package cache (<c>~/.nuget/packages</c>
    /// or <c>NUGET_PACKAGES</c>) read-only into the container as a fallback folder.
    /// </summary>
    public bool SandboxNuGetCache { get; init; }

    /// <summary>
    /// When <see langword="true"/>, the agent can only read and search files: <c>write_file</c> and
    /// <c>edit_file</c> are not registered. Set by <c>--read-only</c> / <c>--no-writes</c>.
    /// Defaults to <see langword="false"/> (file writes are enabled without confirmation).
    /// </summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// Which shell <c>execute_bash_command</c> launches. Defaults to <see cref="SharpCoder.ShellPreference.Auto"/>
    /// (pwsh on Windows when installed, else Windows PowerShell, then cmd.exe; bash on PATH,
    /// falling back to /bin/sh, on Unix).
    /// </summary>
    public SharpCoder.ShellPreference Shell { get; init; } = SharpCoder.ShellPreference.Auto;

    /// <summary>
    /// Default whole-capture timeout for <c>execute_bash_command</c>, from <c>--bash-timeout</c>
    /// (milliseconds). Null keeps the library default (120,000 ms). The effective value — including
    /// the default — is reported by SharpCoder as a structured fact and shown in the compact line.
    /// </summary>
    public int? BashTimeoutMs { get; init; }

    /// <summary>Reasoning effort for models with extended thinking; <c>null</c> leaves the provider default.</summary>
    public ReasoningEffort? ReasoningEffort { get; init; }

    /// <summary>True when <see cref="ReasoningEffort"/> was supplied explicitly via <c>--reasoning</c> on the command line (not from <c>config.yaml</c>).</summary>
    internal bool ReasoningFromExplicitCli { get; init; }

    /// <summary>
    /// Context window size in tokens for the model, from <c>--context-tokens</c>; <c>null</c> keeps the library default.
    /// Used for compaction decisions (automatic compaction triggers at 80% of this value).
    /// </summary>
    public int? ContextTokens { get; init; }

    /// <summary>True when <see cref="ContextTokens"/> was supplied explicitly via <c>--context-tokens</c> on the command line (not from <c>config.yaml</c>).</summary>
    internal bool ContextTokensFromExplicitCli { get; init; }

    /// <summary>
    /// Token budget for the verbatim tail kept during compaction, from <c>--retain-tokens</c>;
    /// <c>null</c> keeps the library default (16,000). Older messages beyond this budget are compacted.
    /// </summary>
    public int? RetainTokens { get; init; }

    /// <summary>
    /// Resolved SharpCoder home directory. Precedence is <c>--home</c>, <c>SHARPCODER_HOME</c>,
    /// then <c>~/.sharpcoder</c>. The home is never a YAML config-file key.
    /// </summary>
    public string HomePath { get; init; } = SharpCoderHome.DefaultPath;

    /// <summary>Where <see cref="HomePath"/> came from.</summary>
    public SharpCoderHomeSource HomeSource { get; init; } = SharpCoderHomeSource.Default;

    /// <summary>
    /// When true, no registry, session, checkpoint or event files are read or written. Set by
    /// <c>--no-session-history</c> or <c>SHARPCODER_NO_SESSION_HISTORY=1</c>; <c>--session-history</c>
    /// re-enables persistence for one run.
    /// </summary>
    public bool NoSessionHistory { get; init; }

    /// <summary>
    /// System-wide age limit for retained numbered context snapshots, in days. A null or zero value
    /// disables age-based pruning. Sourced from <c>config.yaml</c>, then overridden by
    /// <c>SHARPCODER_SESSION_RETENTION_DAYS</c> and <c>--session-retention</c>.
    /// </summary>
    public int? SessionRetentionDays { get; init; }

    /// <summary>
    /// System-wide cap on retained pre-compaction checkpoints. A null or zero value disables
    /// count-based pruning. Sourced from <c>config.yaml</c>, then overridden by
    /// <c>SHARPCODER_SESSION_MAX_CHECKPOINTS</c> and <c>--session-max-checkpoints</c>.
    /// </summary>
    public int? SessionMaxCheckpoints { get; init; }

    /// <summary>
    /// True when <c>--new</c> / <c>--new=&lt;name&gt;</c> was passed: start a fresh managed session
    /// instead of resuming the workdir's latest one. <c>--open</c> is ignored when this is set.
    /// </summary>
    public bool NewSessionRequested { get; init; }

    /// <summary>Optional explicit name for <c>--new</c>; <c>null</c> uses the timestamp default.</summary>
    public string? NewSessionName { get; init; }

    /// <summary>
    /// True when <c>--fork</c> / <c>--fork=&lt;name&gt;</c> was passed: branch the workdir's
    /// current managed session (or the <c>--open</c> source) into a fresh session identity.
    /// </summary>
    public bool ForkSessionRequested { get; init; }

    /// <summary>Optional explicit name for <c>--fork</c>; <c>null</c> uses the timestamp default.</summary>
    public string? ForkSessionName { get; init; }

    /// <summary>Name of an existing managed session to open for this workdir (<c>--open</c>).</summary>
    public string? OpenSessionName { get; init; }

    /// <summary>Resolved path of the dotenv file loaded before startup, or <c>null</c> when none was used.</summary>
    public string? EnvFilePath { get; init; }

    /// <summary>Active YAML config file path. Defaults to <c>&lt;home&gt;/config.yaml</c>.</summary>
    public string? ConfigPath { get; init; }

    /// <summary>True when the active YAML config file existed and was loaded successfully.</summary>
    public bool ConfigFileLoaded { get; init; }

    /// <summary>Number of variables applied from <see cref="EnvFilePath"/>.</summary>
    public int EnvFileAppliedVariables { get; init; }

    /// <summary>
    /// Number of dotenv entries skipped because a non-blank process environment variable already
    /// supplied the value.
    /// </summary>
    public int EnvFileSkippedVariables { get; init; }

    /// <summary>
    /// When <see langword="true"/>, skip the auto-generated environment context block that the CLI
    /// appends to the agent's system prompt. Set by <c>--no-env-context</c>. Defaults to
    /// <see langword="false"/> (the digest is enabled).
    /// </summary>
    public bool NoEnvContext { get; init; }

    /// <summary>
    /// When true, structured tool results are printed in full instead of one truncated line.
    /// Set by <c>--verbose</c> / <c>/verbose</c>.
    /// </summary>
    public bool VerboseToolResults { get; init; }

    /// <summary>
    /// How the CLI asks for consent before a workspace-changing, shell, or network-facing tool
    /// call (<c>write_file</c>, <c>edit_file</c>, <c>execute_bash_command</c>,
    /// <c>web_search</c>, <c>web_fetch</c>). Defaults to
    /// <see cref="ToolConfirmationMode.Auto"/>: prompt on an interactive terminal, auto-allow when
    /// input or output is redirected so scripted runs never hang.
    /// </summary>
    public ToolConfirmationMode ConfirmTools { get; init; } = ToolConfirmationMode.Auto;

    /// <summary>True when <c>-v</c>/<c>--version</c> was passed; the caller should print the version and exit.</summary>
    public bool ShowVersion { get; init; }

    /// <summary>
    /// When <see langword="true"/>, do not register the model-facing <c>web_search</c> /
    /// <c>web_fetch</c> tools even though <c>OLLAMA_API_KEY</c> is present. Set by
    /// <c>--no-web-tools</c>.
    /// </summary>
    public bool NoWebTools { get; init; }

    /// <summary>
    /// Whether the two Ollama web tools will be registered: a non-blank <c>OLLAMA_API_KEY</c> was
    /// present when the command line was parsed and <c>--no-web-tools</c> was not passed. The
    /// decision is a startup snapshot; the credential itself is re-read for every tool call.
    /// </summary>
    public bool WebToolsEnabled { get; init; }

    /// <summary>
    /// Hide the terminal cursor while an agent turn renders, showing it whenever user input is
    /// requested. Enabled by default; <c>--show-cursor</c> disables the behavior. Raw/piped and
    /// non-ANSI output are never touched.
    /// </summary>
    public bool HideCursor { get; init; } = true;

    /// <summary>
    /// Show the inline status bar in eligible interactive ANSI terminals. Set by
    /// <c>--status-bar</c>/<c>--no-status-bar</c>, YAML <c>status-bar</c>, or <c>/statusbar</c>.
    /// Defaults to on; raw/redirected/plain terminals still disable it automatically.
    /// </summary>
    public bool ShowStatusBar { get; init; } = true;

    /// <summary>
    /// External editor command for <c>Ctrl+E</c> and <c>/edit</c> (e.g. <c>code --wait</c>,
    /// <c>nvim</c>). Null falls back to <c>SHARPCODER_EDITOR</c>, <c>VISUAL</c>, <c>EDITOR</c>,
    /// or the platform default.
    /// </summary>
    public string? Editor { get; init; }

    /// <summary>Resolved sub-agent runtime configuration (limits + model catalog).</summary>
    internal ResolvedSubAgentsConfig SubAgents { get; init; } = SubAgentConfigParser.Resolve(null, cliOverride: null);

    /// <summary>
    /// The raw <c>sub-agents:</c> YAML block when the active config file defined one, so
    /// <c>/config save</c> can preserve the configured model catalog.
    /// </summary>
    internal SubAgentsConfig? SubAgentsYaml { get; init; }

    /// <summary>Optional startup SSH target (<c>--ssh &lt;target&gt;</c>).</summary>
    public string? SshTarget { get; init; }

    /// <summary>Optional SSH port override (<c>--ssh-port &lt;n&gt;</c>).</summary>
    public int? SshPort { get; init; }

    /// <summary>Optional explicit SSH private key paths (<c>--ssh-key &lt;path&gt;</c>).</summary>
    public IReadOnlyList<string> SshIdentityFiles { get; init; } = Array.Empty<string>();

    /// <summary>Startup SSH access ceiling (<c>--ssh-mode</c>; defaults to <c>confirm</c>, or <c>read-only</c> under <c>--read-only</c>).</summary>
    internal SshAccessMode SshMode { get; init; } = SshAccessMode.Confirm;

    /// <summary>Optional remote working directory (<c>--ssh-workdir &lt;path&gt;</c>).</summary>
    public string? SshWorkDirectory { get; init; }

    /// <summary>Shell profile for <c>ssh_exec</c> (<c>--ssh-shell none|posix</c>, default <c>none</c>).</summary>
    internal SshShellProfile SshShell { get; init; } = SshShellProfile.None;

    /// <summary>When true, skip <c>ssh-agent</c> / Windows OpenSSH Agent authentication (<c>--ssh-no-agent</c>).</summary>
    public bool SshNoAgent { get; init; }

    /// <summary>When true, hide local workspace tools and prompt for remote-only SSH operation (<c>--ssh-sandbox</c>).</summary>
    public bool SshSandbox { get; init; }

    /// <summary>Image/PDF file paths supplied via repeatable <c>--attach &lt;path&gt;</c> flags.</summary>
    public IReadOnlyList<string> Attachments { get; init; } = Array.Empty<string>();

    /// <summary>
    /// True ONLY when <c>-y</c>, <c>--yes</c>, or <c>--confirm-tools never</c> was supplied on the
    /// explicit command line (never from YAML <c>confirm-tools: never</c> or redirected <c>auto</c>).
    /// </summary>
    internal bool ConfirmToolsFromExplicitCli { get; init; }

    /// <summary>Usage text printed by <c>--help</c>.</summary>
    public const string HelpText =
        """
        SharpCoder.Cli — an interactive coding assistant for your terminal

        USAGE
            sharpcoder [command] [options] [task...]      (installed .NET tool)
            SharpCoder.Cli [command] [options] [task...]  (built from source)

        COMMANDS
            chat [task]   Start an interactive session (default). Optionally seeds the
                          session with an initial task before the prompt appears.
            run <task>    Execute a single task, print the result, and exit.

        OPTIONS
            -m, --model <model>       Provider-prefixed model, e.g. copilot/<model>,
                                      ollama-cloud/<model>, ollama-local/<model>, mistral/<model>.
                                      Defaults to $LLM_PROVIDER (provider default 'copilot').
            -w, --workdir <dir>       Working directory for the agent (default: current directory).
                --attach <path>       Attach an image or PDF file (repeatable; also --attach=<path>).
                                      Supported: .png, .jpg/.jpeg, .gif, .webp, .pdf (and .heic/.heif
                                      when explicitly advertised by the model). PDFs fail closed unless
                                      explicitly supported by the active model's catalog metadata.
            -n, --max-steps <n>       Max tool-call iterations per execution (default: 25).
                --context-tokens <n>  Context window of the model, in tokens. Accepts a plain
                                      number or a k/m suffix (e.g. 200000, 200k, 1m).
                                      Default: 1000000. Compaction triggers at 80% of this.
                --retain-tokens <n>   Tokens of recent context kept verbatim when compacting.
                                      Plain number or k/m suffix. Default: 16000.
                --reasoning <level>   none | low | medium | high | extra-high (aliases: off, xhigh).
                --markdown <mode>     auto | live | full | raw. Render assistant output as
                                      markdown (default: auto — live on a terminal, raw when piped).
                --verbose             Show tool calls as full panels (default: compact one-liners).
                --bash                Enable the bash tool (off by default; see README security notes).
                --sandbox <mode>      off | container | docker | podman. Run bash commands inside a
                                      hardened Linux container with only --workdir mounted (default: off).
                                      'container' uses Docker or Podman; non-off modes fail fast if no
                                      healthy container runtime is available.
                --sandbox-image <img> Container image for --sandbox (e.g. mcr.microsoft.com/dotnet/sdk:11.0).
                                      Overrides workspace .devcontainer/devcontainer.json and config.yaml.
                --sandbox-memory <sz> Container memory ceiling (default: 4g; e.g. 2g, 8g, 512m).
                --no-devcontainer     Ignore workspace .devcontainer/devcontainer.json in sandbox mode.
                --devcontainer        Override a config file's no-devcontainer: true.
                --sandbox-nuget-auth  Start a host-side read-only NuGet auth proxy for private Azure DevOps
                                      (Visual Studio / CredentialProvider.Microsoft / az) and GitHub Packages
                                      (GH_TOKEN / GITHUB_TOKEN / gh) feeds without putting tokens in the container.
                --no-sandbox-nuget-auth
                                      Override a config file's sandbox-nuget-auth: true.
                --sandbox-nuget-cache Mount host ~/.nuget/packages read-only into the container as a fallback
                                      package folder for faster restores without modifying the host cache.
                --no-sandbox-nuget-cache
                                      Override a config file's sandbox-nuget-cache: true.
                --read-only, --no-writes
                                      Disable write_file/edit_file; the agent can only read and
                                      search files. Off by default — file writes are enabled
                                      without confirmation; see README security notes.
                --shell <shell>       auto | pwsh | powershell | cmd | bash. Which shell the
                                      bash tool launches. Default: auto (pwsh → powershell.exe →
                                      cmd.exe on Windows; bash on PATH, else /bin/sh elsewhere).
                --bash-timeout <ms>   Default bash tool timeout in milliseconds (default: 120000).
                                      The model can still override it per call with timeout_ms.
                --no-env-context      Do not add the startup environment snapshot (OS, SDK, git
                                      state, workspace layout, enabled tools) to the system prompt.
                --no-web-tools        Disable web_search/web_fetch even when OLLAMA_API_KEY is set.
                --confirm-tools <mode>
                                      Consent for write_file, edit_file, write_session_artifact,
                                      edit_session_artifact, delete_session_artifact,
                                      execute_bash_command and the web tools: auto (default — prompt on
                                      a terminal, auto-allow when piped), always (prompt even when
                                      piped; EOF denies), never (allow all).
                -y, --yes             Alias for --confirm-tools never (CI / trusted batches).
                --show-cursor         Keep the terminal cursor visible during agent output.
                                      By default it is shown for input and hidden while
                                      rendering an interactive turn.
                --no-status-bar       Disable the inline status bar above the REPL prompt and
                                      at the bottom of active transient status regions.
                --status-bar          Override config.yaml status-bar: false.
                --sub-agents          Enable sub-agent delegation (uses the main model when no
                                      sub-agents.models are configured). Overrides config.yaml.
                --no-sub-agents       Disable sub-agent delegation for this run.
                --editor <command>    External editor command for Ctrl+E and /edit (e.g.
                                      'code --wait', 'nvim'). Overrides SHARPCODER_EDITOR,
                                      VISUAL, and EDITOR.
                --home <dir>          SharpCoder home for config, sessions and workspaces.json.
                                      Overrides SHARPCODER_HOME (default: ~/.sharpcoder).
                --new [name]          Start a fresh managed session instead of resuming; the
                                      optional single-token name may also be --new=<name>.
                                      Mutually exclusive with --fork.
                --fork [name]         Fork this workdir's current session into a new folder and
                                      identity; the optional name may also be --fork=<name>.
                                      Use --open <name> to choose a different fork source.
                --open <name>         Open an existing managed session and make it current for
                                      this workdir. Takes a name, never a file path. It also
                                      selects the source for --fork.
                --no-session-history  Run entirely in memory: read/write no managed session files.
                --session-history     Re-enable history when SHARPCODER_NO_SESSION_HISTORY=1.
                --session-retention <days>
                                      Prune context snapshots/events older than this many days.
                                      Also accepts --session-retention=<days>; 0 disables.
                --session-max-checkpoints <n>
                                      Keep at most this many completed pre-compaction/pre-clear snapshots.
                                      Also accepts --session-max-checkpoints=<n>; 0 disables.
            -e, --env <file>          Load KEY=value pairs from a dotenv file before startup.
                                      Also accepts --env=<file>. Existing non-blank process
                                      environment variables take precedence; values are never printed.
                --config <file>       Load YAML CLI settings from <file> (bare names resolve under
                                      ~/.sharpcoder). Defaults to ~/.sharpcoder/config.yaml when
                                      present. Explicit CLI flags override config values.
                --no-bash             Override a config file's bash: true.
                --no-verbose, --compact
                                      Override a config file's verbose: true.
                --writes              Override a config file's read-only: true.
                --web-tools           Override a config file's no-web-tools: true.
                --env-context         Override a config file's no-env-context: true.
                --hide-cursor         Override a config file's show-cursor: true.
                --ssh <target>        Connect to a remote SSH host at startup (alias, user@host,
                                      host:port, or ssh://[user@]host[:port]). Also --ssh=<target>.
                --ssh-port <n>        Override SSH port (1–65535; conflicts with inline :port).
                --ssh-key <path>      Explicit SSH private key file (repeatable).
                --ssh-mode <mode>     read-only | confirm | full (default: confirm, or read-only
                                      when --read-only is active). Unattended mutations in 'full'
                                      mode require explicit CLI -y / --confirm-tools never (never
                                      YAML confirm-tools: never or redirected auto).
                --ssh-workdir <path>  Starting remote working directory (default for SFTP paths,
                                      and ssh_exec when --ssh-shell posix is set; not confinement).
                --ssh-shell <profile> none | posix (default: none). Only 'posix' prepends cd for
                                      ssh_exec using --ssh-workdir.
                --ssh-no-agent        Disable ssh-agent / Windows OpenSSH Agent authentication.
                --ssh-sandbox         Remote-only tool profile (not OS/remote confinement): hides
                                      local Bash/files/skills/workspace instructions/host Git/
                                      sub-agents while retaining ask_user, session artifacts, and
                                      configured web tools. Incompatible with container --sandbox.
            -v, --version             Print the version and exit.
            -h, --help                Show this help and exit.

        ENVIRONMENT
            LLM_PROVIDER              Default provider when --model is absent (default: copilot).
            GITHUB_TOKEN / GH_TOKEN   Token for the copilot provider.
            OLLAMA_API_KEY            Required for the ollama-cloud provider. Also enables
                                      web_search/web_fetch against https://ollama.com when set.
            OLLAMA_WEB_URL            Optional absolute HTTPS base URL overriding the web-tool
                                      backend; independent of OLLAMA_URL and the chat provider.
            OLLAMA_URL                Base URL for ollama-local (default: http://localhost:11434).
            MISTRAL_API_KEY           Required for the mistral provider.
            MISTRAL_MODEL             Default model for mistral (default: mistral-5-flash).
            MISTRAL_API_URL           Optional official Mistral API endpoint override
                                      (api.mistral.ai, api.eu.mistral.ai, or api.us.mistral.ai).
            SHARPCODER_HOME           Home for config.yaml, sessions/ and workspaces.json.
            SHARPCODER_NO_SESSION_HISTORY
                                      Set to 1/true/yes/on for an in-memory session.
            SHARPCODER_SESSION_RETENTION_DAYS
                                      Non-negative integer; overrides config.yaml age retention.
            SHARPCODER_SESSION_MAX_CHECKPOINTS
                                      Non-negative integer; overrides config.yaml checkpoint cap.
            --env entries             Any KEY=value pair is applied to the process environment,
                                      including provider tokens, URLs, model defaults,
                                      SHARPCODER_HOME and SHARPCODER_DIAGNOSTICS_DIR. No shell
                                      expansion is performed.

        MANAGED SESSIONS
            The latest session for the current workdir resumes automatically. <home>/sessions/
            contains one folder per session with latest.json (current AgentSession JSON),
            session.json (metadata), context/000000-initial.json, checkpoints.jsonl,
            events.jsonl, artifacts/ and .lock. <home>/workspaces.json maps canonical workdirs
            to their latest session. latest.json is atomically replaced after each turn, after
            successful compaction and at exit. Missing or unreadable state is preserved and a
            new session is created. Each compaction writes one numbered pre-compaction snapshot
            and pending/compacted (or aborted) metadata; there is no post-compaction file.
            events.jsonl holds bounded turn, compaction, lifecycle and artifact write/delete records.
            System-wide retention is configured in config.yaml with session-retention-days and
            session-max-checkpoints; environment variables and the --session-retention /
            --session-max-checkpoints flags override the file. /session checkpoints shows bounded
            metadata and /session prune applies the policy after a single-key confirmation. Initial,
            fork-source and pending snapshots are protected (completed pre-clear snapshots from
            /compact clear are prunable like pre-compaction ones); pruning never removes latest.json or
            session.json and rewrites checkpoint/event metadata atomically with deleted files.
            The agent also gets bounded, CLI-only tools: list_session_artifacts,
            read_session_artifact, write_session_artifact, edit_session_artifact,
            delete_session_artifact and search_session_history. They are confined to
            <session>/artifacts/ and session-history metadata; all returned content is
            untrusted data. Only relative .md/.txt/.json paths are allowed, writes, edits and
            deletes are guarded by --confirm-tools and omitted in --read-only, deletion removes
            one regular file only, and history search never rehydrates full transcripts into
            context. These tools are disabled in --no-session-history.
            --new [name] / --new=<name> starts a fresh session (a bare --new uses a timestamp,
            and a single-word task immediately after it is read as the optional name — prefer
            --new run "<task>" or --new=<name> "<task>" for one-shot tasks). --fork [name] /
            --fork=<name> duplicates the current session folder, adds a numbered fork-source
            snapshot, assigns a new session ID and points the workdir at the fork; --open <name>
            selects a different fork source, or opens an existing session when used alone. In
            the REPL use /new [name], /fork [name], /session open <name>, /session rename <name>,
            /session list [all], /session path, /session artifacts, /session checkpoints and
            /session prune. /compact clear archives the active context as a pre-clear snapshot and
            empties it (confirmation only with --no-session-history, where nothing is archived).
            Session commands are unavailable with --no-session-history.
            --home selects another home; --no-session-history skips every read/write and
            disables the artifact tools. The legacy --session and --save flags are removed.
            Transcripts and artifacts may contain secrets and tool output: protect the home
            directory (user-only Unix modes are applied, unencrypted).

        CONFIG FILE
            <home>/config.yaml is loaded automatically when present. The current folder
            remains the workdir; session-specific state (workdir, tasks, session/home paths,
            session names, per-session identity, secrets) and the config path itself are not
            stored. System-wide session retention policy IS stored as session-retention-days
            and session-max-checkpoints (0 disables a rule); explicit CLI flags win over
            environment variables, which win over config.yaml. Use /config in the REPL to show
            effective values with their source (repl, session, cli, env, config or default), and
            /config save [file] to write only non-default settings. A missing folder gets a
            single-key y/N prompt on the same line (default: no; no Enter needed).

            Bare --config and /config save filenames resolve under <home>; paths with
            separators and ~/... resolve as written. Explicit CLI flags override config values;
            the --no-* / --writes / --web-tools / --env-context / --hide-cursor / --status-bar
            options above turn config settings back off or on. status-bar accepts true/false;
            /statusbar on|off changes it for the current REPL and /config save can persist it.
            Sub-agent delegation is configured with a sub-agents: block (enabled, max-concurrent,
            default-timeout, max-timeout, max-steps and a models list); it activates automatically
            when at least one model is configured, and --sub-agents / --no-sub-agents override
            config.yaml for one run. Use /subagents in the REPL to inspect configured models and
            running sub-agents.
            In the REPL, a bare /model opens a keyboard model picker on interactive terminals;
            /model <name> [reasoning], /reasoning <level> and /context-window
            <tokens> change the model, reasoning effort and context window and save them in the
            active session's session.json (restored when reopening the session, overriding
            config.yaml; explicit CLI flags still override for that run, /new resets to defaults,
            and /config save updates config.yaml). /models lists what every configured provider
            offers (copilot, ollama-cloud, ollama-local, mistral); name one to list only that provider. At startup a model that Copilot, Ollama or Mistral
            does not offer exits with code 1; a list that cannot be fetched only warns.
            Token counts accept plain numbers or k/m suffixes.

            Example (only non-default values are needed):
                env: .env
                model:
                  name: copilot/claude-sonnet-4.6
                  reasoning: high
                  max-steps: 40
                  context-tokens: 200k
                  retain-tokens: 8k
                markdown: raw
                status-bar: false
                bash: true
                shell: pwsh
                session-retention-days: 30
                session-max-checkpoints: 20
                sub-agents:
                  enabled: true
                  max-concurrent: 4
                  models:
                    - id: reviewer
                      name: copilot/claude-sonnet-4.6
                      description: Thorough code review and bug hunting.
                      reasoning: high
                      max-steps: 30
                      context-tokens: 200k
                      retain-tokens: 16k
                      supports-vision: true

            env paths are resolved relative to the config file's directory. --env overrides it.
            Unknown/duplicate keys and accidental workdir/session-specific/home/secret entries are rejected.

        EXAMPLES
            SharpCoder.Cli                              # interactive session (auto-resumes)
            SharpCoder.Cli "Summarize this repo"        # one-shot task (implies run)
            SharpCoder.Cli run "Fix the failing test"
            SharpCoder.Cli chat "Start by reading README.md"
            SharpCoder.Cli --model ollama-local/llama3 --bash
            SharpCoder.Cli --env .env --model ollama-cloud/gpt-oss:120b
            SharpCoder.Cli --config work.yaml chat
            SharpCoder.Cli --home /tmp/sharpcoder-test chat
            SharpCoder.Cli --new run "Start a fresh review"
            SharpCoder.Cli --new=review-1 run "Fix the failing test"
            SharpCoder.Cli --fork=review-2 run "Explore an alternative"
            SharpCoder.Cli --open 20261130-150713 --fork branch chat
            SharpCoder.Cli --open 20261130-150713 chat
            SharpCoder.Cli --no-session-history run "Temporary task"
        """;

    /// <summary>
    /// Parses a command line. Returns <c>null</c> for <c>-h</c>/<c>--help</c> (caller should print
    /// <see cref="HelpText"/> and exit). Throws <see cref="ArgumentException"/> on invalid input.
    /// </summary>
    public static CliOptions? Parse(string[] args) => Parse(
        args,
        Environment.GetEnvironmentVariable(OllamaWebToolBundle.ApiKeyVariable),
        null,
        null);

    /// <summary>
    /// Test seam: parses with an explicitly supplied <c>OLLAMA_API_KEY</c> value instead of
    /// mutating process-wide environment state.
    /// </summary>
    internal static CliOptions? Parse(string[] args, string? ollamaApiKey) =>
        Parse(args, ollamaApiKey, null, null);

    /// <summary>
    /// Test seam: accepts an already-applied env-file result without a config file.
    /// </summary>
    internal static CliOptions? Parse(string[] args, string? ollamaApiKey, EnvFileLoadResult? envFile) =>
        Parse(args, ollamaApiKey, envFile, null);

    /// <summary>
    /// Production seam: accepts the already-applied env-file and config-file results so the startup
    /// table can report their paths and counts without holding or displaying any secret values.
    /// </summary>
    internal static CliOptions? Parse(
        string[] args,
        string? ollamaApiKey,
        EnvFileLoadResult? envFile,
        ConfigLoadResult? config) =>
        Parse(args, ollamaApiKey, envFile, config, home: null, noSessionHistoryFromEnvironment: null);

    /// <summary>
    /// Production seam: also accepts the already-resolved home and the effective
    /// <c>SHARPCODER_NO_SESSION_HISTORY</c> environment value, without mutating process state.
    /// </summary>
    internal static CliOptions? Parse(
        string[] args,
        string? ollamaApiKey,
        EnvFileLoadResult? envFile,
        ConfigLoadResult? config,
        SharpCoderHome? home,
        bool? noSessionHistoryFromEnvironment,
        string? sessionRetentionDaysFromEnvironment = null,
        string? sessionMaxCheckpointsFromEnvironment = null,
        int explicitCliArgStartIndex = 0)
    {
        var effectiveHome = home ?? SharpCoderHome.Resolve(args);
        var command = Command.Chat;
        var commandSeen = false;
        var model = (string?)null;
        var modelFromExplicitCli = false;
        var workDirectory = Directory.GetCurrentDirectory();
        var maxSteps = 25;
        var enableBash = false;
        var sandbox = SandboxMode.Off;
        string? sandboxImage = config?.File?.SandboxImage;
        if (!string.IsNullOrWhiteSpace(sandboxImage))
            sandboxImage = DevContainerConfig.ValidateImageReference(sandboxImage, "config.yaml sandbox-image");
        var sandboxImageFromCli = false;
        string? sandboxMemory = null;
        var noDevContainer = false;
        var sandboxNuGetAuth = false;
        var sandboxNuGetCache = false;
        var readOnly = false;
        var shell = SharpCoder.ShellPreference.Auto;
        ReasoningEffortLevel? reasoning = null;
        var reasoningFromExplicitCli = false;
        int? contextTokens = null;
        var contextTokensFromExplicitCli = false;
        int? retainTokens = null;
        int? bashTimeoutMs = null;
        string? homePath = null;
        var noSessionHistory = noSessionHistoryFromEnvironment ??
            SharpCoderHome.IsTruthy(Environment.GetEnvironmentVariable(SharpCoderHome.NoSessionHistoryVariable));

        // System-wide retention policy: config.yaml is the default, environment variables override
        // it, and explicit CLI flags below override both. Config values are deliberately not
        // converted into generated CLI arguments so the documented precedence stays intact.
        var sessionRetentionDays = config?.File?.SessionRetentionDays;
        var sessionMaxCheckpoints = config?.File?.SessionMaxCheckpoints;
        ValidateRetention(sessionRetentionDays, "config.yaml session-retention-days");
        ValidateRetention(sessionMaxCheckpoints, "config.yaml session-max-checkpoints");
        if (!string.IsNullOrWhiteSpace(sessionRetentionDaysFromEnvironment))
            sessionRetentionDays = ParseRetentionValue(
                sessionRetentionDaysFromEnvironment, SharpCoderHome.SessionRetentionDaysVariable);
        if (!string.IsNullOrWhiteSpace(sessionMaxCheckpointsFromEnvironment))
            sessionMaxCheckpoints = ParseRetentionValue(
                sessionMaxCheckpointsFromEnvironment, SharpCoderHome.SessionMaxCheckpointsVariable);
        var retentionFromCli = false;
        var maxCheckpointsFromCli = false;
        var newSessionRequested = false;
        string? newSessionName = null;
        var forkSessionRequested = false;
        string? forkSessionName = null;
        string? openSessionName = null;
        string? envFilePath = null;
        string? configFilePath = null;
        var markdown = MarkdownMode.Auto;
        var verboseToolResults = false;
        var noEnvContext = false;
        var confirmTools = ToolConfirmationMode.Auto;
        var confirmToolsFromExplicitCli = false;
        var showVersion = false;
        var hideCursor = true;
        var showStatusBar = true;
        string? editor = null;
        var noWebTools = false;
        var subAgents = SubAgentConfigParser.Resolve(config?.File?.SubAgents, cliOverride: null);
        string? sshTarget = null;
        int? sshPort = null;
        var sshKeys = new List<string>();
        var sshMode = SshAccessMode.Confirm;
        var sshModeExplicit = false;
        string? sshWorkdir = null;
        var sshShell = SshShellProfile.None;
        var sshShellExplicit = false;
        var sshNoAgent = false;
        var sshSandbox = false;
        var attachments = new List<string>();
        var positionals = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h":
                case "--help":
                    return null;
                case "chat" when !commandSeen && positionals.Count == 0:
                    command = Command.Chat;
                    commandSeen = true;
                    break;
                case "run" when !commandSeen && positionals.Count == 0:
                    command = Command.Run;
                    commandSeen = true;
                    break;
                case "-m":
                case "--model":
                {
                    var fromCli = i >= explicitCliArgStartIndex;
                    model = RequireValue(args, ref i, arg);
                    if (fromCli)
                        modelFromExplicitCli = true;
                    break;
                }
                case "-w":
                case "--workdir":
                    workDirectory = RequireValue(args, ref i, arg);
                    break;
                case "-n":
                case "--max-steps":
                    if (!int.TryParse(RequireValue(args, ref i, arg), out var steps) || steps <= 0)
                        throw new ArgumentException($"--max-steps expects a positive integer, got '{args[i]}'.");
                    maxSteps = steps;
                    break;
                case "--context-tokens":
                {
                    var fromCli = i >= explicitCliArgStartIndex;
                    contextTokens = ParseContextTokens(RequireValue(args, ref i, arg), "--context-tokens");
                    if (fromCli)
                        contextTokensFromExplicitCli = true;
                    break;
                }
                case "--retain-tokens":
                    retainTokens = ParseContextTokens(RequireValue(args, ref i, arg), "--retain-tokens");
                    break;
                case "--reasoning":
                {
                    var fromCli = i >= explicitCliArgStartIndex;
                    reasoning = ParseReasoning(RequireValue(args, ref i, arg));
                    if (fromCli)
                        reasoningFromExplicitCli = true;
                    break;
                }
                case "--markdown":
                    markdown = ParseMarkdownMode(RequireValue(args, ref i, arg));
                    break;
                case "--verbose":
                    verboseToolResults = true;
                    break;
                case "--no-verbose":
                case "--compact":
                    verboseToolResults = false;
                    break;
                case "--bash":
                    enableBash = true;
                    break;
                case "--no-bash":
                    enableBash = false;
                    break;
                case "--sandbox":
                    sandbox = ParseSandboxMode(RequireValue(args, ref i, arg));
                    break;
                case "--sandbox-image":
                    sandboxImage = DevContainerConfig.ValidateImageReference(RequireValue(args, ref i, arg), "--sandbox-image");
                    sandboxImageFromCli = true;
                    break;
                case "--sandbox-memory":
                    sandboxMemory = DevContainerConfig.ValidateMemoryLimit(RequireValue(args, ref i, arg));
                    break;
                case "--no-devcontainer":
                    noDevContainer = true;
                    break;
                case "--devcontainer":
                    noDevContainer = false;
                    break;
                case "--sandbox-nuget-auth":
                    sandboxNuGetAuth = true;
                    break;
                case "--no-sandbox-nuget-auth":
                    sandboxNuGetAuth = false;
                    break;
                case "--sandbox-nuget-cache":
                    sandboxNuGetCache = true;
                    break;
                case "--no-sandbox-nuget-cache":
                    sandboxNuGetCache = false;
                    break;
                case "--read-only":
                case "--no-writes":
                    readOnly = true;
                    break;
                case "--writes":
                    readOnly = false;
                    break;
                case "--shell":
                    shell = ParseShell(RequireValue(args, ref i, arg));
                    break;
                case "--bash-timeout":
                    var timeoutText = RequireValue(args, ref i, arg);
                    if (!int.TryParse(timeoutText, out var parsedTimeout) || parsedTimeout <= 0)
                        throw new ArgumentException($"--bash-timeout expects a positive integer (milliseconds), got '{timeoutText}'.");
                    bashTimeoutMs = parsedTimeout;
                    break;
                case "--no-env-context":
                    noEnvContext = true;
                    break;
                case "--env-context":
                    noEnvContext = false;
                    break;
                case "--no-web-tools":
                    noWebTools = true;
                    break;
                case "--web-tools":
                    noWebTools = false;
                    break;
                case "--confirm-tools":
                    var confirmFromCli = i >= explicitCliArgStartIndex;
                    confirmTools = ParseConfirmTools(RequireValue(args, ref i, arg));
                    confirmToolsFromExplicitCli = confirmFromCli && confirmTools == ToolConfirmationMode.Never;
                    break;
                case "-y":
                case "--yes":
                    confirmTools = ToolConfirmationMode.Never;
                    confirmToolsFromExplicitCli = i >= explicitCliArgStartIndex;
                    break;
                case "--ssh":
                    SetSshTarget(ref sshTarget, RequireValue(args, ref i, arg), arg);
                    break;
                case "--ssh-port":
                    SetSshPort(ref sshPort, RequireValue(args, ref i, arg), arg);
                    break;
                case "--ssh-key":
                    AddSshKey(sshKeys, RequireValue(args, ref i, arg), arg);
                    break;
                case "--ssh-mode":
                    SetSshMode(ref sshMode, ref sshModeExplicit, RequireValue(args, ref i, arg));
                    break;
                case "--ssh-workdir":
                    SetSshWorkdir(ref sshWorkdir, RequireValue(args, ref i, arg), arg);
                    break;
                case "--ssh-shell":
                    SetSshShell(ref sshShell, ref sshShellExplicit, RequireValue(args, ref i, arg));
                    break;
                case "--ssh-no-agent":
                    sshNoAgent = true;
                    break;
                case "--ssh-sandbox":
                    sshSandbox = true;
                    break;
                case "--attach":
                    AddAttachment(attachments, RequireValue(args, ref i, arg), arg);
                    break;
                case "--show-cursor":
                    hideCursor = false;
                    break;
                case "--hide-cursor":
                    hideCursor = true;
                    break;
                case "--status-bar":
                    showStatusBar = true;
                    break;
                case "--no-status-bar":
                    showStatusBar = false;
                    break;
                case "--sub-agents":
                    subAgents = SubAgentConfigParser.Resolve(config?.File?.SubAgents, cliOverride: true);
                    break;
                case "--no-sub-agents":
                    subAgents = SubAgentConfigParser.Resolve(config?.File?.SubAgents, cliOverride: false);
                    break;
                case "--editor":
                    editor = RequireValue(args, ref i, arg).Trim();
                    if (editor.Length == 0)
                        throw new ArgumentException("--editor must not be empty.");
                    break;
                case "--home":
                    SetHomePath(ref homePath, RequireValue(args, ref i, arg), arg);
                    break;
                case "--new":
                    if (newSessionRequested)
                        throw new ArgumentException("--new may be specified only once.");
                    ThrowIfNewAndFork(forkSessionRequested);
                    newSessionRequested = true;
                    if (TryConsumeOptionalSessionName(args, ref i, out var optionalName))
                        newSessionName = optionalName;
                    break;
                case "--fork":
                    if (forkSessionRequested)
                        throw new ArgumentException("--fork may be specified only once.");
                    ThrowIfNewAndFork(newSessionRequested);
                    forkSessionRequested = true;
                    if (TryConsumeOptionalSessionName(args, ref i, out var optionalForkName))
                        forkSessionName = optionalForkName;
                    break;
                case "--open":
                    SetOpenSessionName(ref openSessionName, RequireValue(args, ref i, arg), arg);
                    break;
                case "--no-session-history":
                    noSessionHistory = true;
                    break;
                case "--session-history":
                    noSessionHistory = false;
                    break;
                case "--session-retention":
                    sessionRetentionDays = ParseRetentionValue(
                        RequireValue(args, ref i, arg), "--session-retention");
                    retentionFromCli = true;
                    break;
                case "--session-max-checkpoints":
                    sessionMaxCheckpoints = ParseRetentionValue(
                        RequireValue(args, ref i, arg), "--session-max-checkpoints");
                    maxCheckpointsFromCli = true;
                    break;
                case "--session":
                case "--save":
                    throw LegacySessionOptionError(arg);
                case "-e":
                case "--env":
                    SetEnvFilePath(ref envFilePath, RequireValue(args, ref i, arg), arg);
                    break;
                case "--config":
                    SetConfigFilePath(ref configFilePath, RequireValue(args, ref i, arg), arg);
                    break;
                case "-v":
                case "--version":
                    showVersion = true;
                    break;
                default:
                    if (EnvFile.TryGetAssignedPath(arg, out var assignedEnvPath))
                    {
                        SetEnvFilePath(ref envFilePath, assignedEnvPath, arg);
                        break;
                    }
                    if (ConfigFile.TryGetAssignedPath(arg, out var assignedConfigPath))
                    {
                        SetConfigFilePath(ref configFilePath, assignedConfigPath, arg);
                        break;
                    }
                    if (SharpCoderHome.TryGetAssignedPath(arg, out var assignedHomePath))
                    {
                        SetHomePath(ref homePath, assignedHomePath, arg);
                        break;
                    }
                    if (arg.StartsWith("--new=", StringComparison.Ordinal))
                    {
                        if (newSessionRequested)
                            throw new ArgumentException("--new may be specified only once.");
                        ThrowIfNewAndFork(forkSessionRequested);
                        newSessionRequested = true;
                        newSessionName = RequireExplicitSessionName(arg["--new=".Length..], "--new=<name>");
                        break;
                    }
                    if (arg.StartsWith("--fork=", StringComparison.Ordinal))
                    {
                        if (forkSessionRequested)
                            throw new ArgumentException("--fork may be specified only once.");
                        ThrowIfNewAndFork(newSessionRequested);
                        forkSessionRequested = true;
                        forkSessionName = RequireExplicitSessionName(arg["--fork=".Length..], "--fork=<name>");
                        break;
                    }
                    if (arg.StartsWith("--open=", StringComparison.Ordinal))
                    {
                        SetOpenSessionName(ref openSessionName, arg["--open=".Length..], "--open=<name>");
                        break;
                    }
                    if (arg.StartsWith("--sandbox=", StringComparison.Ordinal))
                    {
                        sandbox = ParseSandboxMode(arg["--sandbox=".Length..]);
                        break;
                    }
                    if (arg.StartsWith("--sandbox-image=", StringComparison.Ordinal))
                    {
                        sandboxImage = DevContainerConfig.ValidateImageReference(arg["--sandbox-image=".Length..], "--sandbox-image");
                        sandboxImageFromCli = true;
                        break;
                    }
                    if (arg.StartsWith("--sandbox-memory=", StringComparison.Ordinal))
                    {
                        sandboxMemory = DevContainerConfig.ValidateMemoryLimit(arg["--sandbox-memory=".Length..]);
                        break;
                    }
                    if (arg.StartsWith("--session-retention=", StringComparison.Ordinal))
                    {
                        sessionRetentionDays = ParseRetentionValue(
                            arg["--session-retention=".Length..], "--session-retention=<days>");
                        retentionFromCli = true;
                        break;
                    }
                    if (arg.StartsWith("--session-max-checkpoints=", StringComparison.Ordinal))
                    {
                        sessionMaxCheckpoints = ParseRetentionValue(
                            arg["--session-max-checkpoints=".Length..], "--session-max-checkpoints=<n>");
                        maxCheckpointsFromCli = true;
                        break;
                    }
                    if (arg.StartsWith("--confirm-tools=", StringComparison.Ordinal))
                    {
                        confirmTools = ParseConfirmTools(arg["--confirm-tools=".Length..]);
                        confirmToolsFromExplicitCli = i >= explicitCliArgStartIndex && confirmTools == ToolConfirmationMode.Never;
                        break;
                    }
                    if (arg.StartsWith("--ssh=", StringComparison.Ordinal))
                    {
                        SetSshTarget(ref sshTarget, arg["--ssh=".Length..], "--ssh=<target>");
                        break;
                    }
                    if (arg.StartsWith("--ssh-port=", StringComparison.Ordinal))
                    {
                        SetSshPort(ref sshPort, arg["--ssh-port=".Length..], "--ssh-port=<n>");
                        break;
                    }
                    if (arg.StartsWith("--ssh-key=", StringComparison.Ordinal))
                    {
                        AddSshKey(sshKeys, arg["--ssh-key=".Length..], "--ssh-key=<path>");
                        break;
                    }
                    if (arg.StartsWith("--ssh-mode=", StringComparison.Ordinal))
                    {
                        SetSshMode(ref sshMode, ref sshModeExplicit, arg["--ssh-mode=".Length..]);
                        break;
                    }
                    if (arg.StartsWith("--ssh-workdir=", StringComparison.Ordinal))
                    {
                        SetSshWorkdir(ref sshWorkdir, arg["--ssh-workdir=".Length..], "--ssh-workdir=<path>");
                        break;
                    }
                    if (arg.StartsWith("--ssh-shell=", StringComparison.Ordinal))
                    {
                        SetSshShell(ref sshShell, ref sshShellExplicit, arg["--ssh-shell=".Length..]);
                        break;
                    }
                    if (arg.StartsWith("--attach=", StringComparison.Ordinal))
                    {
                        AddAttachment(attachments, arg["--attach=".Length..], "--attach=<path>");
                        break;
                    }
                    if (arg.StartsWith("--session=", StringComparison.Ordinal) ||
                        arg.StartsWith("--save=", StringComparison.Ordinal))
                    {
                        throw LegacySessionOptionError(arg);
                    }
                    if (arg.StartsWith('-') && arg.Length > 1)
                        throw new ArgumentException($"Unknown option: {arg}");
                    positionals.Add(arg);
                    break;
            }
        }

        if (showVersion)
            return new CliOptions { ShowVersion = true };

        if (sshTarget is null)
        {
            if (sshPort is not null) throw new ArgumentException("--ssh-port requires --ssh <target>.");
            if (sshKeys.Count > 0) throw new ArgumentException("--ssh-key requires --ssh <target>.");
            if (sshModeExplicit) throw new ArgumentException("--ssh-mode requires --ssh <target>.");
            if (sshWorkdir is not null) throw new ArgumentException("--ssh-workdir requires --ssh <target>.");
            if (sshShellExplicit) throw new ArgumentException("--ssh-shell requires --ssh <target>.");
            if (sshNoAgent) throw new ArgumentException("--ssh-no-agent requires --ssh <target>.");
            if (sshSandbox) throw new ArgumentException("--ssh-sandbox requires --ssh <target>.");
        }
        else
        {
            _ = SshTargetParser.Parse(sshTarget, sshPort);
            if (sandbox != SandboxMode.Off && sshSandbox)
                throw new ArgumentException("Cannot combine container --sandbox with --ssh-sandbox.");
            if (readOnly && sshModeExplicit && sshMode != SshAccessMode.ReadOnly)
                throw new ArgumentException("Cannot combine --read-only with --ssh-mode confirm or full.");
            if (readOnly && !sshModeExplicit)
                sshMode = SshAccessMode.ReadOnly;
        }

        // --new wins over --open by design: starting a fresh session never reads the named one.
        // --fork keeps --open as its source instead.
        if (newSessionRequested)
            openSessionName = null;

        if (noSessionHistory && (newSessionRequested || forkSessionRequested || openSessionName is not null ||
                                  retentionFromCli || maxCheckpointsFromCli))
            throw new ArgumentException(
                "--new, --fork, --open and the session-retention flags require managed session history. " +
                "Remove --no-session-history (or SHARPCODER_NO_SESSION_HISTORY=1), or pass --session-history for one run.");

        var task = positionals.Count > 0 ? string.Join(' ', positionals).Trim() : null;
        if (task is { Length: 0 })
            task = null;

        // A bare task with no subcommand means "run it", matching common agent CLIs.
        if (!commandSeen && task is not null)
            command = Command.Run;

        if (command == Command.Run && task is null)
            throw new ArgumentException("The 'run' command requires a task. Example: SharpCoder.Cli run \"Describe this repo\"");

        return new CliOptions
        {
            Command = command,
            Task = task,
            Model = model,
            ModelFromExplicitCli = modelFromExplicitCli,
            WorkDirectory = workDirectory,
            MaxSteps = maxSteps,
            EnableBash = enableBash,
            Sandbox = sandbox,
            SandboxImage = sandboxImage,
            SandboxImageFromCli = sandboxImageFromCli,
            SandboxMemory = sandboxMemory,
            NoDevContainer = noDevContainer,
            SandboxNuGetAuth = sandboxNuGetAuth,
            SandboxNuGetCache = sandboxNuGetCache,
            ReadOnly = readOnly,
            Shell = shell,
            ReasoningEffort = reasoning,
            ReasoningFromExplicitCli = reasoningFromExplicitCli,
            Markdown = markdown,
            VerboseToolResults = verboseToolResults,
            NoEnvContext = noEnvContext,
            ConfirmTools = confirmTools,
            ConfirmToolsFromExplicitCli = confirmToolsFromExplicitCli,
            HideCursor = hideCursor,
            ShowStatusBar = showStatusBar,
            Editor = editor,
            NoWebTools = noWebTools,
            WebToolsEnabled = !noWebTools && !string.IsNullOrWhiteSpace(ollamaApiKey),
            ContextTokens = contextTokens,
            ContextTokensFromExplicitCli = contextTokensFromExplicitCli,
            RetainTokens = retainTokens,
            BashTimeoutMs = bashTimeoutMs,
            HomePath = effectiveHome.Path,
            HomeSource = effectiveHome.Source,
            NoSessionHistory = noSessionHistory,
            SessionRetentionDays = sessionRetentionDays,
            SessionMaxCheckpoints = sessionMaxCheckpoints,
            NewSessionRequested = newSessionRequested,
            NewSessionName = newSessionName,
            ForkSessionRequested = forkSessionRequested,
            ForkSessionName = forkSessionName,
            OpenSessionName = openSessionName,
            EnvFilePath = envFile?.Path ?? envFilePath,
            ConfigPath = config?.Path ?? configFilePath,
            ConfigFileLoaded = config?.File is not null,
            EnvFileAppliedVariables = envFile?.AppliedCount ?? 0,
            EnvFileSkippedVariables = envFile?.SkippedExistingCount ?? 0,
            SubAgents = subAgents,
            SubAgentsYaml = config?.File?.SubAgents,
            SshTarget = sshTarget,
            SshPort = sshPort,
            SshIdentityFiles = sshKeys.ToArray(),
            SshMode = sshMode,
            SshWorkDirectory = sshWorkdir,
            SshShell = sshShell,
            SshNoAgent = sshNoAgent,
            SshSandbox = sshSandbox,
            Attachments = attachments.ToArray(),
        };
    }

    private static void SetSshTarget(ref string? current, string value, string flag)
    {
        if (current is not null)
            throw new ArgumentException("--ssh may be specified only once.");
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"{flag} requires a non-empty SSH target.");
        current = value;
    }

    private static void SetSshPort(ref int? current, string value, string flag)
    {
        if (current is not null)
            throw new ArgumentException("--ssh-port may be specified only once.");
        if (!int.TryParse(value.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port) ||
            port < 1 || port > 65535)
        {
            throw new ArgumentException($"{flag} expects a port between 1 and 65535, got '{TerminalSanitizer.SanitizeSingleLine(value, 32)}'.");
        }
        current = port;
    }

    private static void AddSshKey(List<string> keys, string value, string flag)
    {
        if (string.IsNullOrWhiteSpace(value) || TerminalSanitizer.ContainsControlOrBidi(value))
            throw new ArgumentException($"{flag} requires a valid key path without control characters.");
        if (keys.Count >= SshConfigParser.MaxIdentityFiles)
            throw new ArgumentException($"Too many --ssh-key arguments (maximum {SshConfigParser.MaxIdentityFiles}).");
        keys.Add(value.Trim());
    }

    private static void AddAttachment(List<string> attachments, string value, string flag)
    {
        if (string.IsNullOrWhiteSpace(value) || TerminalSanitizer.ContainsControlOrBidi(value))
            throw new ArgumentException($"{flag} requires a valid file path without control characters.");
        if (attachments.Count >= ImageAttachmentValidation.MaxAttachmentCount)
            throw new ArgumentException($"Too many --attach arguments (maximum {ImageAttachmentValidation.MaxAttachmentCount}).");
        attachments.Add(value);
    }

    private static void SetSshMode(ref SshAccessMode current, ref bool seen, string value)
    {
        if (seen)
            throw new ArgumentException("--ssh-mode may be specified only once.");
        current = ParseSshMode(value);
        seen = true;
    }

    private static void SetSshWorkdir(ref string? current, string value, string flag)
    {
        if (current is not null)
            throw new ArgumentException("--ssh-workdir may be specified only once.");
        if (string.IsNullOrWhiteSpace(value) || TerminalSanitizer.ContainsControlOrBidi(value))
            throw new ArgumentException($"{flag} requires a valid directory path without control characters.");
        current = value.Trim();
    }

    private static void SetSshShell(ref SshShellProfile current, ref bool seen, string value)
    {
        if (seen)
            throw new ArgumentException("--ssh-shell may be specified only once.");
        current = ParseSshShell(value);
        seen = true;
    }

    internal static SshAccessMode ParseSshMode(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "read-only" or "readonly" or "ro" => SshAccessMode.ReadOnly,
            "confirm" => SshAccessMode.Confirm,
            "full" => SshAccessMode.Full,
            _ => throw new ArgumentException($"Unknown SSH mode '{TerminalSanitizer.SanitizeSingleLine(value, 32)}'. Use read-only, confirm, or full."),
        };

    internal static SshShellProfile ParseSshShell(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "none" => SshShellProfile.None,
            "posix" => SshShellProfile.Posix,
            _ => throw new ArgumentException($"Unknown SSH shell profile '{TerminalSanitizer.SanitizeSingleLine(value, 32)}'. Use none or posix."),
        };

    private static void SetEnvFilePath(ref string? current, string? candidate, string flag)
    {
        candidate = EnvFile.RequireNonEmptyPath(candidate, flag);
        if (current is not null)
            throw new ArgumentException("--env may be specified only once.");
        current = candidate;
    }

    private static void SetConfigFilePath(ref string? current, string? candidate, string flag)
    {
        candidate = EnvFile.RequireNonEmptyPath(candidate, flag);
        if (current is not null)
            throw new ArgumentException("--config may be specified only once.");
        current = candidate;
    }

    private static void SetHomePath(ref string? current, string? candidate, string flag)
    {
        candidate = EnvFile.RequireNonEmptyPath(candidate, flag);
        if (current is not null)
            throw new ArgumentException("--home may be specified only once.");
        current = candidate;
    }

    private const string SessionNameHint =
        "Use a single token without whitespace or path separators (e.g. review-1); see --help.";

    private static void ThrowIfNewAndFork(bool conflictingFlagAlreadySet)
    {
        if (conflictingFlagAlreadySet)
        {
            throw new ArgumentException(
                "--new and --fork are mutually exclusive. Use --new to start an empty session " +
                "or --fork to branch an existing one; see --help.");
        }
    }

    /// <summary>
    /// Strict lookahead for <c>--new [name]</c> and <c>--fork [name]</c>. A following option,
    /// command keyword or quoted task stays a normal argument; only a valid single-token name is
    /// consumed. Options with a required value consume their own value before this loop reaches
    /// the lifecycle flag, so a name candidate can never be a value another option still needs.
    /// </summary>
    private static bool TryConsumeOptionalSessionName(string[] args, ref int i, out string? name)
    {
        name = null;
        if (i + 1 >= args.Length)
            return false;

        var candidate = args[i + 1];
        if (candidate.Length == 0 || candidate.StartsWith('-') ||
            candidate is "run" or "chat" ||
            !SessionNaming.IsValidFolderName(candidate, out _))
        {
            return false;
        }

        name = candidate;
        i++;
        return true;
    }

    private static string RequireExplicitSessionName(string? value, string flag)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"Missing session name for {flag}. {SessionNameHint}");
        // --open <name> and assigned lifecycle forms consume their values so a following flag
        // must never be swallowed as a name.
        if (value.StartsWith('-'))
            throw new ArgumentException(
                $"Invalid session name for {flag}: a name cannot start with '-'. {SessionNameHint}");
        if (!SessionNaming.IsValidFolderName(value, out var error))
            throw new ArgumentException($"Invalid session name for {flag}: {error} {SessionNameHint}");
        return value;
    }

    private static void SetOpenSessionName(ref string? current, string? candidate, string flag)
    {
        candidate = RequireExplicitSessionName(candidate, flag);
        if (current is not null)
            throw new ArgumentException("--open may be specified only once.");
        current = candidate;
    }

    private static ArgumentException LegacySessionOptionError(string arg)
    {
        var flag = arg.StartsWith("--session", StringComparison.Ordinal) ? "--session" : "--save";
        return new ArgumentException(
            $"{flag} was removed: sessions are now managed automatically per workdir. " +
            "Use --home <dir> to choose the SharpCoder home, /session to inspect the active " +
            "session, or --no-session-history to run without session files. See --help.");
    }

    /// <summary>
    /// Parses a system-wide retention value. Zero explicitly disables that pruning rule; negative
    /// and non-numeric values fail startup with an actionable message.
    /// </summary>
    private static int ParseRetentionValue(string value, string source)
    {
        var text = value.Trim();
        if (!int.TryParse(text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
            throw new ArgumentException(
                $"{source} expects a non-negative integer (0 disables pruning), got '{value}'.");
        return parsed;
    }

    private static void ValidateRetention(int? value, string source)
    {
        if (value is < 0)
            throw new ArgumentException($"{source} expects a non-negative integer (0 disables pruning).");
    }

    /// <summary>
    /// Parses a token count with optional <c>k</c>/<c>m</c> suffix. Shared by
    /// <c>--context-tokens</c>, <c>--retain-tokens</c> and the REPL <c>/context-window</c> command.
    /// </summary>
    internal static int ParseContextTokens(string value, string flagName)
    {
        var text = value.Trim();
        long multiplier = 1;
        if (text.Length > 1)
        {
            var suffix = char.ToLowerInvariant(text[^1]);
            if (suffix == 'k') { multiplier = 1_000L; text = text[..^1]; }
            else if (suffix == 'm') { multiplier = 1_000_000L; text = text[..^1]; }
        }

        if (!long.TryParse(text, out var parsed) || parsed <= 0 || parsed > int.MaxValue / multiplier)
            throw new ArgumentException($"{flagName} expects a positive token count (e.g. 200000, 200k, or 1m), got '{value}'.");
        return (int)(parsed * multiplier);
    }

    private static SandboxMode ParseSandboxMode(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "off" or "none" or "host" => SandboxMode.Off,
            "container" or "auto" => SandboxMode.Container,
            "docker" => SandboxMode.Docker,
            "podman" => SandboxMode.Podman,
            _ => throw new ArgumentException($"Unknown --sandbox mode '{value}'. Use off, container, docker or podman."),
        };

    private static SharpCoder.ShellPreference ParseShell(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "auto" => SharpCoder.ShellPreference.Auto,
            "pwsh" or "pwsh7" or "powershell7" => SharpCoder.ShellPreference.Pwsh,
            "powershell" or "powershell5" or "winps" => SharpCoder.ShellPreference.PowerShell,
            "cmd" or "cmd.exe" => SharpCoder.ShellPreference.Cmd,
            "bash" or "sh" => SharpCoder.ShellPreference.Bash,
            _ => throw new ArgumentException($"Unknown --shell '{value}'. Use auto, pwsh, powershell, cmd or bash."),
        };
    }

    private static ToolConfirmationMode ParseConfirmTools(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "auto" => ToolConfirmationMode.Auto,
            "always" or "ask" => ToolConfirmationMode.Always,
            "never" or "off" or "none" => ToolConfirmationMode.Never,
            _ => throw new ArgumentException($"Unknown --confirm-tools mode '{value}'. Use auto, always or never."),
        };

    private static MarkdownMode ParseMarkdownMode(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "auto" => MarkdownMode.Auto,
            "live" => MarkdownMode.Live,
            "full" => MarkdownMode.Full,
            "raw" or "none" or "off" => MarkdownMode.Raw,
            _ => throw new ArgumentException($"Unknown --markdown mode '{value}'. Use auto, live, full or raw."),
        };
    }

    private static string RequireValue(string[] args, ref int i, string flag)
    {
        if (i + 1 >= args.Length)
            throw new ArgumentException($"Missing value for {flag}.");
        return args[++i];
    }

    /// <summary>
    /// Parses a reasoning effort level. Shared by <c>--reasoning</c> and the REPL
    /// <c>/reasoning</c> and <c>/model</c> commands.
    /// </summary>
    internal static ReasoningEffortLevel ParseReasoning(string value)
    {
        var normalized = new string(value.Where(char.IsLetter).ToArray()).ToLowerInvariant();
        return normalized switch
        {
            "off" or "none" => ReasoningEffortLevel.None,
            "low" => ReasoningEffortLevel.Low,
            "medium" => ReasoningEffortLevel.Medium,
            "high" => ReasoningEffortLevel.High,
            "xhigh" or "extrahigh" or "extra" => ReasoningEffortLevel.ExtraHigh,
            _ => throw new ArgumentException($"Unknown reasoning effort '{value}'. " +
                "Use none, low, medium, high, or extra-high."),
        };
    }
}
