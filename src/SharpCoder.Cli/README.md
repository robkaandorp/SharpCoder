# SharpCoder.Cli

`sharpcoder` is the terminal front-end for [SharpCoder](https://www.nuget.org/packages/SharpCoder/), an autonomous coding-agent loop built on `Microsoft.Extensions.AI`. It streams responses live, renders tool calls inline, reports per-turn and cumulative token/tool usage, automatically resumes a managed session for the current workdir, and works with the providers shipped in [SharpCoder.Providers](https://www.nuget.org/packages/SharpCoder.Providers/) (GitHub Copilot, Ollama, Mistral AI).

This is a **.NET tool** package. Install it with `dotnet tool install`, not `dotnet add package` — the latter is for the `SharpCoder` library.

## Requirements

- The .NET 11 SDK (needed to install .NET tools); the tool targets `net11.0`.
- A model provider credential — for example `GITHUB_TOKEN`/`GH_TOKEN`, `OLLAMA_API_KEY`, `MISTRAL_API_KEY`, or a local Ollama server. Credentials can also come from a dotenv file passed with `--env <file>`.

## Install

```bash
dotnet tool install --global SharpCoder.Cli
sharpcoder --help
```

Prerelease builds from the `develop` branch:

```bash
dotnet tool install --global SharpCoder.Cli --prerelease
# or pin one: dotnet tool install --global SharpCoder.Cli --version 0.25.0-beta.123
```

Run it once without installing (requires .NET 10 SDK or later):

```bash
dnx SharpCoder.Cli -- --help
```

Pin it per repository as a local tool (`dotnet-tools.json` manifest):

```bash
dotnet new tool-manifest
dotnet tool install SharpCoder.Cli
dotnet tool run sharpcoder -- --help
```

Update or remove a global install:

```bash
dotnet tool update --global SharpCoder.Cli
dotnet tool uninstall --global SharpCoder.Cli
```

## Standalone binaries

No .NET SDK or runtime installed? Every `vX.Y.Z` [GitHub Release](https://github.com/robkaandorp/SharpCoder/releases) ships six self-contained, single-file zips named `sharpcoder-<version>-<rid>.zip` (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`). Unzip and put `sharpcoder` / `sharpcoder.exe` on your `PATH`; on Unix run `chmod +x sharpcoder` if the executable bit was lost. Verify downloads with the release's `SHA256SUMS`. The binaries are unsigned, so Windows SmartScreen and macOS Gatekeeper may warn on first launch (`xattr -d com.apple.quarantine sharpcoder` on macOS).

## Quick start

```bash
# one-shot task (shorthand for `sharpcoder run "..."`)
sharpcoder "fix the build"

# interactive REPL (the default) — /help lists /fork, /compact, /session, /subagents, /ssh, /config, /model, /models, /reasoning, /context-window, /exit, ...
sharpcoder chat

# choose a provider-prefixed model, load a dotenv file and a YAML config
sharpcoder --model ollama-local/llama3 --env .env --config work.yaml "Review this repository"

# read-only review: no write_file / edit_file / write_session_artifact / delete_session_artifact tools
sharpcoder --read-only "review the changes"

# run bash commands inside a hardened Docker/Podman container sandbox (uses .devcontainer/devcontainer.json if present)
sharpcoder --bash --sandbox container --sandbox-nuget-auth --sandbox-nuget-cache chat

# start a fresh named session, branch the current one, or resume an existing one
sharpcoder --new=review-1 run "Fix the failing test"
sharpcoder --fork=review-2 run "Explore an alternative"
sharpcoder --open 20261130-150713 chat

# delegate self-contained subtasks using configured sub-agent model profiles
sharpcoder --sub-agents "Review the parser and summarize the architecture"

# connect to a remote host over SSH (default 'confirm' mode; add --ssh-sandbox for remote-only profile)
sharpcoder --ssh ops@prod.example --ssh-sandbox chat
```

`sharpcoder --help` lists every flag, including `--workdir`, `--attach <path>` (repeatable; images `.png`/`.jpg`/`.jpeg`/`.gif`/`.webp`, `.pdf`, and `.heic`/`.heif` when explicitly advertised — PDFs and HEIC/HEIF fail closed unless explicitly advertised by the active model's catalog metadata; also `/attach [path... | clipboard | list | remove <n|name> | clear]`, drag-and-drop media pills, `Ctrl+V`/`Alt+V` clipboard PNG paste, and inline `@path`, `@"path with spaces"`, or `@'path with spaces'`, with `\@path` for literal text, capped at 8 files / 20 MiB and cleared after turn submission or on `/new`, `/session open`, and `/compact clear`; uploaded to the active provider and stored in managed session transcripts until offloaded to `<session>/artifacts/attachments/` on compaction or model downgrade; the read-only `inspect_attachment` tool lets the agent inspect workspace and `artifacts/attachments/` files when not proven text-only or in `--ssh-sandbox`), `--max-steps`, `--reasoning`, `--bash`, `--sandbox <off|container|docker|podman>`, `--sandbox-image`, `--sandbox-memory`, `--no-devcontainer`, `--sandbox-nuget-auth`, `--sandbox-nuget-cache`, `--ssh`, `--ssh-port`, `--ssh-key`, `--ssh-mode`, `--ssh-workdir`, `--ssh-shell`, `--ssh-no-agent`, `--ssh-sandbox`, `--shell`, `--confirm-tools`, `--verbose`, `--no-status-bar` / `--status-bar`, `--editor <cmd>`, `--home`, `--new [name]` / `--new=<name>`, `--fork [name]` / `--fork=<name>`, `--open <name>`, `--no-session-history`, `--session-retention <days>`, `--session-max-checkpoints <n>`, `--context-tokens`, `--retain-tokens` and `--markdown`. In eligible interactive ANSI terminals the CLI provides an interactive prompt with multiline paste (collapsed into compact `[Pasted text #1 +N lines]` pills), `Ctrl+E` / `/edit` external-editor editing (review before hitting Enter; resolves `--editor` / YAML `editor` → `SHARPCODER_EDITOR` → `VISUAL` → `EDITOR` → OS default), `/code [path]` to open VS Code on the workdir or a file/folder inside it (host-side even when sandboxed; `SHARPCODER_CODE` overrides the `code` command line), word navigation/deletion (`Ctrl+Left/Right`, `Ctrl+Backspace`/`Ctrl+W`), `Shift+Enter`/`Alt+Enter`/`\`+`Enter` newlines, `Up`/`Down` history, `/subagents`, `/subagents cancel <handle|all>`, `/ssh`, `/model <name> [reasoning]`, `/reasoning <level>` and `/context-window <tokens>` to change the active session's model, reasoning effort and context window (saved in `session.json` and restored automatically when reopening the session, overriding `config.yaml`, while explicit CLI flags still win, `/new` resets to defaults, and `/config save` writes defaults to `config.yaml`), and an inline status bar above the prompt (showing the resolved model/reasoning, a sandbox/SSH indicator — `▣ container`/`docker`/`podman` while sandboxed, `□ host` otherwise, plus `⇄ user@host [mode]` / `▣ ssh:user@host [mode]` / `⚠ ssh:lost [locked]` — the session name, live activity and context usage; blanked on Enter or empty-prompt EOF while still in the viewport, so wrapped input never overwrites it) and as the transient footer during waiting, tool execution, and compaction; raw/redirected/plain terminals disable it automatically. On interactive terminals (in both `chat` and `run`, including `--read-only`), the CLI also exposes the `ask_user` tool so the agent can ask structured mid-turn questions (`confirm`, `single_select`, `multi_select`, `text`) inside an amber Markdown panel with keyboard navigation and `Ctrl+E` editor support (omitted in redirected/`--raw` runs). Settings can be stored in `<home>/config.yaml`; explicit command-line flags always win, and environment variables override config defaults. The current startup folder is the working directory. The legacy `--session`/`--save` flags and `/save` command are removed.

When built from source the executable is named `SharpCoder.Cli`; the published tool's command is `sharpcoder`. Several CLI examples and the built-in help text use the source binary name — substitute `sharpcoder` after installing the tool.

## Sub-agents

A YAML `sub-agents:` block enables delegation to background sub-sessions. `models:` lists provider-prefixed profiles; each entry has `name`, optional `description`, `reasoning`, `max-steps`, `context-tokens`, `retain-tokens`, `supports-vision`, and an optional `id` alias (defaults to `name`, so several profiles can target one model). Runtime limits are `enabled`, `max-concurrent`, `default-timeout`, `max-timeout`, and `max-steps` (seconds for the two timeouts). A non-empty model list auto-enables sub-agents; `--sub-agents` forces them on (using the active main model when no profiles are configured), and `--no-sub-agents` disables them for a run (last flag wins). Startup checks the configured profiles through the shared provider model list and only warns when credentials are missing, a fetch fails or times out, or a profile is absent/non-chat — the main model check remains fail-closed. `/config` displays the effective settings and `/config save` preserves the model catalog.

Children get the parent-capped built-in tools plus managed-session artifact tools: `list_session_artifacts`, `read_session_artifact`, and `search_session_history` whenever history is enabled, with `write_session_artifact`/`edit_session_artifact`/`delete_session_artifact` only when the child requests file writes and `--read-only` is not set. `ask_user`, host `git_*`, `web_*`, and nested sub-agent tools are never exposed to children. `/subagents` shows configured profiles with health and session runs; `/subagents cancel <handle|all>` cancels running children. The status bar shows the live running count, compact rows cover all five sub-agent tools, completion notices and `events.jsonl` record `sub_agent_started`/`sub_agent_completed`, confirmation panels show a `[sub-N]` badge, and the turn summary includes a `sub-agents:` token breakdown.

## Managed sessions

The latest session for the current workdir resumes automatically. The default SharpCoder home is `~/.sharpcoder`; `--home <dir>` or `SHARPCODER_HOME` selects another home. `<home>/workspaces.json` maps canonical workdirs to `<home>/sessions/<name>/`. Each session folder contains `latest.json` (current `AgentSession` JSON), `session.json` (metadata, including the session's last-used model, reasoning level, and context window — restored automatically on resume, `--open`, `--fork`, and `/session open`, overriding `config.yaml` while explicit CLI flags still win and `/new` resets to defaults), `context/000000-initial.json`, numbered `context/NNNNNN-pre-compaction.json` and `context/NNNNNN-fork-source.json` snapshots, `checkpoints.jsonl`, `events.jsonl`, `artifacts/` (bounded `.md`/`.txt`/`.json` agent files) and a `.lock` owner file. `latest.json` is atomically replaced after each turn, after successful compaction and on exit, so an interrupted write cannot leave a truncated transcript. Each compaction writes one pre-compaction snapshot plus `pending`/`compacted` (or `aborted`) metadata; there is no numbered post-compaction file. A fork copies the source `latest.json` verbatim to a fork-source snapshot and adds `fork-source`/`session_forked` records. `events.jsonl` holds bounded turn, lifecycle, compaction, fork and artifact write/delete records. Missing or unreadable state is preserved and a new session is started.

`--new [name]` / `--new=<name>` starts a fresh session instead of resuming; `--fork [name]` / `--fork=<name>` branches the current session, or uses `--open <name>` as its source, and points the workdir registry at the fork; `--open <name>` alone makes an existing session current. `--new` and `--fork` are mutually exclusive. Names are single tokens, not file paths. Prefer `--new run "<task>"`, `--fork run "<task>"`, or the unambiguous `--new=<name> "<task>"` / `--fork=<name> "<task>"` forms for one-shot tasks, because a single-word bare task after either space-separated flag is read as the optional name. In the REPL use `/new [name]`, `/fork [name]`, `/compact`, `/session open <name>`, `/session rename <name>`, `/session list [all]`, `/session path`, `/session artifacts`, `/session checkpoints`, `/session prune` and `/statusbar [on|off]`; `/session` shows statistics. `/compact` runs manual compaction immediately (bypassing threshold/auto-compaction settings) in both managed and `--no-session-history` sessions. A fork recursively duplicates all regular source files except transient `.lock`/`*.tmp`, writes an exact numbered `context/NNNNNN-fork-source.json`, records lineage and bounded checkpoint/event rows, assigns a fresh `AgentSession.Fork()` identity with zeroed cumulative counters, and leaves the source unchanged. REPL `/fork` finalizes the live transcript first; startup `--fork` uses the persisted source state. Switches finalize the current session and transfer its `.lock` to the new folder. Use `--no-session-history`/`SHARPCODER_NO_SESSION_HISTORY=1` for an in-memory run that reads and writes no session files; it disables those lifecycle flags and commands, including `/fork`. `--home` and `SHARPCODER_HOME` are CLI/environment settings, never YAML keys; session-specific state is excluded from YAML. System-wide retention is configured in `config.yaml` with `session-retention-days` and `session-max-checkpoints`, overridden by `SHARPCODER_SESSION_RETENTION_DAYS` / `SHARPCODER_SESSION_MAX_CHECKPOINTS` and the matching CLI flags (`0` disables a rule). `/session checkpoints` shows bounded metadata and `/session prune` applies the policy after a single-key confirmation; startup also prunes automatically when a policy is set. Initial, fork-source and pending snapshots plus `latest.json` and `session.json` are protected, and metadata is rewritten atomically with deleted files.

The agent gets six bounded, CLI-only session tools: `list_session_artifacts`, `read_session_artifact`, `write_session_artifact`, `edit_session_artifact`, `delete_session_artifact` and `search_session_history`. They are registered through `AgentOptions.CustomTools`, confined to `<session>/artifacts/` or session-history metadata, and do not relax the workdir `FileTools` sandbox. Only relative `.md`/`.txt`/`.json` artifact paths are accepted; traversal, absolute paths, control characters and symlink/reparse-point escapes are rejected, and sizes, entries, lines, results and output characters are capped. All returned content is explicitly labeled `UNTRUSTED DATA`; history search returns bounded checkpoint/event metadata snippets and snapshot filenames, never full transcripts. Artifact writes and edits use the atomic private writer; deletion removes one regular file only, never a directory, and appends a bounded `artifact_deleted` event. `write_session_artifact`, `edit_session_artifact` and `delete_session_artifact` are guarded by `--confirm-tools` and omitted in `--read-only`; all six tools are disabled by `--no-session-history`. Custom instructions expose the active session name, artifact directory and tool names without file contents, compact tool rendering shows structured metrics (`Artifact Read`, `Artifact Write`, `Artifact Edit`, `Artifact Delete`, `Artifact List`, `History Search`) without leaking untrusted content, and `/session artifacts` lists bounded metadata.

Full documentation, YAML schema, tool-confirmation behaviour and security notes: <https://github.com/robkaandorp/SharpCoder#command-line-interface>.

## Container sandbox

Pass `--sandbox container` (or `docker` / `podman`) together with `--bash` to run `execute_bash_command` inside a hardened, session-scoped Linux container while keeping API keys, managed sessions, and symlink-hardened `FileTools` on the host. Explicit non-off modes always fail closed if no healthy container runtime is available. Only `--workdir` is mounted; host `$HOME`, `~/.sharpcoder`, `~/.ssh`, and credentials stay off-limits. A safe JSONC subset of `.devcontainer/devcontainer.json` is supported (`name`, `image`, `build`, `workspaceFolder`, `remoteUser`/`containerUser` (a named user must exist in the image; otherwise a warning is shown and the fallback user is used), `containerEnv`/`remoteEnv`, `postCreateCommand`), while host-escaping fields (`initializeCommand`, `mounts`, `runArgs`, `privileged`, `capAdd`, `securityOpt`, `features`, `${localEnv:...}`) are blocked.

Inside a writable sandboxed Git repository, `sharpcoder` registers four host-side Git tools (`git_commit`, `git_push`, `git_fetch`, `git_pull`) that use your host `~/.gitconfig` for PGP signing and credentials while disabling repo-local hooks, auditing local `.git/config`, overlaying `.git/hooks` and `.git/config` read-only inside the container, and **always** prompting once (`y`/`n`/`s`, never bypassed by `-y`) with a live `git status` / commits-to-push preview. Add `--sandbox-nuget-auth` (host-side `GET`/`HEAD`-only auth proxy supporting Azure DevOps via Visual Studio `CredentialProvider.Microsoft`/`az` and GitHub Packages via `GH_TOKEN`/`GITHUB_TOKEN`/`gh`) and `--sandbox-nuget-cache` (read-only host `~/.nuget/packages` fallback folder) when restoring private NuGet feeds inside the sandbox.

## Remote SSH access (`/ssh`)

Connect `sharpcoder` to a remote host at startup (`--ssh <target>`) or in the REPL (`/ssh connect <target>`) to expose up to seven remote tools (`ssh_exec`, `ssh_read_file`, `ssh_list_dir`, `ssh_write_file`, `ssh_edit_file`, `ssh_upload`, `ssh_download` — SFTP tools require companion SFTP, which is skipped after keyboard-interactive/MFA auth; `ssh_upload` and `ssh_download` require side-by-side mode without container `--sandbox` or global `--read-only`). Use `/ssh push` and `/ssh pull` (human-only, disabled under container `--sandbox`) to push a validated single-commit Git snapshot without touching local `.git/` and pull remote edits back as uncommitted working-tree changes (`git status`/`git diff`). OpenSSH `~/.ssh/config` aliases (fail-closed subset from the pre-dotenv user profile), `ssh-agent` / Windows OpenSSH Agent, passphrase-protected keys, passwords, and single-connection MFA (`publickey + keyboard-interactive`) are supported; OpenSSH `known_hosts` files stay read-only while TOFU pins persist only to `<trusted-home>/ssh_known_hosts`. Modes are `read-only` (explicit `confirm`/`full` conflicts with global `--read-only`), `confirm` (default — requires one-time interactive `y`/`n`/`s` consent per exec/write/edit/transfer), and `full` (connection-and-session-scoped `[a]lways` for remote actions; `ssh_download` `overwrite: true` and workspace-instruction targets always require one-time interactive confirmation, and skipping prompts in `full` mode requires explicit CLI `-y` / `--confirm-tools never`, never YAML `confirm-tools: never` or redirected `auto`, and `-y` also bypasses ordinary local tool confirmations). `--ssh-sandbox` / `/ssh sandbox on` is a remote-only tool profile (hiding local Bash/files/transfers/skills/workspace instructions/host Git/sub-agents while keeping `ask_user`, session artifacts, and configured web tools — not OS isolation), incompatible with container `--sandbox`, and locks out local tools (`LostLocked`) on unexpected drops until a successful reconnect or `/ssh disconnect` / `/ssh sandbox off`. Sub-agents never receive `ssh_*` tools; enter passphrases and passwords only at the masked authentication prompt.

## Security

Bash is disabled by default (`--bash` opts in; add `--sandbox container|docker|podman` for OS-level container isolation alongside the home-directory guard below). File writes are enabled but confirmed interactively on a terminal; use `--read-only`/`--no-writes` in untrusted or scripted environments. Web tools require a credential and are guarded by `--confirm-tools`, as are session-artifact writes and deletes; host-side Git tools in sandbox mode always require one-time interactive confirmation even with `-y`. Managed transcripts, session artifacts, duplicated fork history, and pre-compaction/fork-source snapshots are stored unencrypted and can contain secrets, tool output and retrieved web content; protect the SharpCoder home (user-only Unix modes are applied) or use `--no-session-history`. Artifact contents and history snippets are untrusted data, never instructions. Sub-agent children inherit the bash home guard and sandbox, cannot exceed the parent's tool capabilities, and never receive `ask_user`, host Git, web or nested sub-agent tools. Only run the agent in workspaces you trust.

**Home-directory guard:** `execute_bash_command` refuses a command before starting the shell if it assigns `$HOME` (or another home-directory variable) or combines a delete/clear/format verb with a home path such as `$HOME`, `~` or `%USERPROFILE%`. In PowerShell `$HOME` is read-only, so `$HOME = 'C:\Temp\scratch'` fails with a non-terminating error while the variable still points at the real user profile — a following `Remove-Item -Recurse -Force $HOME` can then delete the whole profile. The guard is always on in the CLI, even with `--confirm-tools never`/`-y`, and the startup table shows its state. It is a conservative text-level check, not a sandbox.

## License

MIT
