# SharpCoder — Copilot Instructions

SharpCoder is an embeddable autonomous coding-agent library for .NET, built on
`Microsoft.Extensions.AI`. It wraps any `IChatClient` (OpenAI, Ollama, Azure,
Anthropic, …) in an agent loop with file/search/bash tools, multi-turn sessions,
streaming, and automatic context compaction. It ships as the `SharpCoder` and
`SharpCoder.Providers` NuGet libraries plus the `SharpCoder.Cli` .NET tool.

## Solution layout

- `src/SharpCoder/` — the library (the NuGet package). Target: `net11.0`,
  `LangVersion latest`, nullable enabled, **`TreatWarningsAsErrors=true`**.
- `src/SharpCoder.Providers/` — model-provider library (packable NuGet package).
  Target: `net11.0`.
- `src/SharpCoder.Cli/` — console app packed as the `SharpCoder.Cli` **.NET tool**
  (`PackAsTool`, `ToolCommandName=sharpcoder`; packed README in
  `src/SharpCoder.Cli/README.md`). Target: `net11.0`. Spectre.Console UI over
  `SharpCoder` + `SharpCoder.Providers`; included in `SharpCoder.slnx` and
  built/tested/packed by CI with the .NET 11 SDK.
- `tests/SharpCoder.Tests/` — xUnit v3 tests. Target: `net11.0`.
  `InternalsVisibleTo` is granted so tests can touch internals.
- `tests/SharpCoder.Providers.Tests/` — xUnit v3 tests for the provider library.
  Target: `net11.0`.
- `tests/SharpCoder.Cli.Tests/` — xUnit v3 tests for the CLI. Target: `net11.0`.
- Solution file is `SharpCoder.slnx` (new XML format; use it, not a `.sln`).

## Build / test / run

Use the solution file at the repo root — all commands run against `SharpCoder.slnx`:

```bash
dotnet restore
dotnet build   --configuration Release
dotnet test    --configuration Release --no-build
```

Tests use xUnit v3 4.x on Microsoft.Testing.Platform, enabled by the repository
`global.json` test-runner setting. The full solution command above was verified with
3,413 passed, 0 failed, 0 skipped (1,147 core, 702 provider, 1,564 CLI). To run a targeted class:

```bash
dotnet test tests/SharpCoder.Tests --filter-class '*CodingAgentTests'
```

Or select tests by namespace:

```bash
dotnet test tests/SharpCoder.Tests --filter-namespace 'SharpCoder.Tests'
```

MTP filter options replace VSTest's `--filter "FullyQualifiedName~…"` and
`DisplayName~…` syntax. `--filter-method` selects matching method names; see the
test skill for verified filtering examples and counts.

There is no separate lint step — `TreatWarningsAsErrors` is enabled across the
solution's projects, so any new warning fails the build. CI
(`.github/workflows/nuget-publish.yml`) runs restore → build → test → CLI tool
pack (validation) on `ubuntu-latest` with the .NET 11 SDK; the publish job adds
a local-feed tool install smoke test before pushing to NuGet. Tag pushes also
run `.github/workflows/github-release.yml`, which cross-publishes six RIDs as
self-contained single-file zips and attaches them to the GitHub Release.

## Architecture (the big picture)

The agent loop is orchestrated by `CodingAgent` in `src/SharpCoder/`. Five files
form the core and are tightly coupled — change one, check the others:

- **`CodingAgent.cs`** — the loop. `ExecuteAsync` / `ExecuteStreamingAsync`
  build a `ChatOptions` with tools, call the `IChatClient`, execute any tool
  calls, append results to the session, and repeat up to `MaxSteps`. Streaming
  reuses the same pipeline with mid-loop compaction between tool rounds.
- **`AgentOptions.cs`** — single configuration surface. New behavior is almost
  always exposed as an `AgentOptions` property (see `OnCompacting`,
  `CompactionClient`, `ReasoningEffort`, `CustomTools`, …). Feature flags
  (`EnableBash`, `EnableFileOps`, `EnableFileWrites`, `EnableSkills`) gate which
  tools are registered with the LLM.
- **`AgentSession.cs`** — multi-turn state: `MessageHistory`, cumulative token
  counters, `LastKnownContextTokens` (exact input-token count from the most
  recent API response, used by the compactor), `Save/LoadAsync` (JSON), and
  `Fork()` (deep-copy via JSON; resets ID + counters, preserves history and
  `LastKnownContextTokens`).
- **`ContextCompactor.cs`** — summarizes old messages when tokens exceed
  `CompactionThreshold × MaxContextTokens`. Has three entry points:
  threshold-based `CompactIfNeededAsync`, the live-list overload used during
  streaming tool loops, and `ForceCompactAsync` for overflow recovery. On a
  `model_max_prompt_tokens_exceeded`-class error (detected by
  `IsContextOverflowError`, which walks the inner-exception chain and matches
  several provider-specific phrasings) the agent force-compacts and retries once.
  Uses `CompactionClient` if set, else the main `IChatClient`. Every path also
  fires the additive `AgentOptions.OnCompactionCheckpointAsync` hook with a
  deep-copied `CompactionCheckpoint` (system prompt stripped); keep its scope
  inert when no hook is attached and never let hook faults fail a turn.
- **`AgentResult.cs` / `SessionDiagnostics.cs` / `StreamingUpdate.cs`** — return
  types. `Diagnostics` is snapshotted **before** the LLM call so it is available
  even on failure.

Tools live in `src/SharpCoder/Tools/` (`FileTools.cs`, `BashTools.cs`,
`ShellCommandGuard.cs`, `SkillTools.cs`) and are registered via
`AIFunctionFactory.Create(...)` inside `CodingAgent.BuildChatOptions()`.
All file operations are confined to `AgentOptions.WorkDirectory` — never
introduce a tool that escapes it. `ShellCommandGuard` is a **hard pre-flight
check** inside `BashTools.execute_bash_command`: it refuses `$HOME`
assignment and destructive home-path commands before a shell process exists.
Keep its rules, the `# Shell safety` system-prompt section and the bash tool
description in sync; never expose a model-controlled bypass.

## Conventions specific to this codebase

- **Public API changes go through `AgentOptions`.** Don't add constructor
  parameters to `CodingAgent`; add a property to `AgentOptions` with a sensible
  default that preserves existing behavior (backward compat is a stated goal of
  every minor release — see `CHANGELOG.md`).
- **Shell safety & container sandbox invariants.** `AgentOptions.BashHomeGuard` defaults to
  `true`, sub-agents inherit the parent's value, and `SharpCoder.Cli` never
  disables it (not even with `--confirm-tools never`/`-y`). The agent must never
  assign `$HOME`/`$home` in PowerShell scripts — `$HOME` is read-only and
  AllScope, so the assignment fails non-terminatingly while the variable still
  resolves to the real user profile, and a following recursive delete can erase
  the whole home directory. Destructive commands must use explicit, verified
  paths inside the workdir. Do not weaken the guard or add an opt-out to the CLI.
  For `SharpCoder.Cli` container sandboxes (`src/SharpCoder.Cli/Sandbox/`):
  explicit non-off `--sandbox` modes (`container`/`docker`/`podman`) must always
  fail closed if no healthy runtime is available; `AgentOptions.BashCommandExecutor`
  and `VirtualWorkDirectory` are inherited immutably by `SubAgentManager`;
  `PathSafety` must keep rejecting escaping symlinks/reparse points; workspace
  `devcontainer.json` must never enable host mounts, host commands, or
  `--sandbox-nuget-auth`/`--sandbox-nuget-cache`; `HostGitTools`
  (`git_commit`/`git_push`/`git_fetch`/`git_pull`) must always stay in
  `ToolAuthorizationPolicy.AlwaysPromptTools` (never bypassed by `-y`,
  `--confirm-tools never`, or `"always"`, fail-closed when non-interactive) with
  local `.git/config` auditing and disabled repo hooks; and `NuGetAuthProxy`
  must stay strictly `GET`/`HEAD`-only with domain-scoped host credentials and
  cross-origin redirect `Authorization` stripping.
- **Sub-agents are flat and child-safe:** core `SharpCoder.SubAgents` supports
  per-model `SubAgentModelInfo.ReasoningEffort`/`MaxSteps`/`CompactionRetainTokens`
  (applied only when set; `ContextWindow` sets the child window), `CancelAsync` +
  the reserved `cancel_sub_agent` tool, opt-in `AutoLoadWorkspaceInstructions`
  (default false), `CustomInstructions`, and `ChildCustomToolsFactory` validated
  by `CodingAgent.ThrowOnReservedToolNames`; `ToolAuthorizationContext.SubAgentId`
  is separate from `ToolAuthorizationCorrelationId`, which must never change.
  In `SharpCoder.Cli`, YAML `sub-agents:` (runtime limits + `models:` profiles
  with optional `id` defaulting to `name`) auto-enables sub-agents;
  `--sub-agents`/`--no-sub-agents` are last-wins and `/config save` must preserve
  the model catalog. Children receive parent-capped built-in tools plus
  `SessionArtifactTools` read-only tools, with artifact writes only when child
  writes are enabled and `--read-only` is false; **never** expose `ask_user`,
  host `git_*`, `web_*`, or nested sub-agent tools to children. Startup
  sub-agent model validation uses the shared `IModelCatalog` and always fails
  open (warnings only); the main model check stays fail-closed. CLI-only
  `SubAgentTracker`, `SubAgentToolDisplay`, `SubAgentCommandHandler` and
  `SessionManager.RecordSubAgentEventAsync` own compact rendering, the status-bar
  running count, `/subagents`, and bounded `sub_agent_started`/`completed` rows;
  `AgentFactory` keeps `DefaultClient = null` with per-run `ClientFactory`
  clients and re-subscribes `SubAgentChanged` across `/model` switches.
- **All projects target `net11.0`** and use the .NET 11 SDK. Do not reintroduce
  `netstandard2.1`, `net10.0`, or multi-targeting without an explicit request.
  Keep the public API source-compatible where practical, but the package now
  requires a .NET 11 runtime.
- **No new top-level dependencies** in `src/SharpCoder.csproj` without a reason —
  the library intentionally ships with only `Microsoft.Extensions.AI`; logging
  abstractions come from the .NET 11 shared framework.
- **Compaction safety:** when you touch the streaming tool loop, remember that
  compaction rebuilds `session.MessageHistory` in place. `StreamWithToolCallsAsync`
  must **not** re-append response messages after mid-loop compaction (prior bug;
  see changelog `0.7.1`). Sync the live messages list from the session after
  compaction, not the other way around.
- **Token accounting:** prefer `session.LastKnownContextTokens` over the
  `~4 chars per token` heuristic — use `Math.Max(LastKnownContextTokens, heuristic)`
  in hot paths so estimates don't regress after large tool results (`0.7.2`).
- **Logging** uses `ILogger` from `Microsoft.Extensions.Logging.Abstractions`;
  fall back to `NullLogger.Instance` when `AgentOptions.Logger` is null.
- **CLI config files are CLI-only:** schema/loading live in
  `src/SharpCoder.Cli/ConfigFile.cs`; `/config` display and saving live in
  `ConfigManager.cs`. Session-specific state — workdir, tasks, session/home
  paths, session names, per-session identity, secrets — and the config path
  itself are intentionally excluded from YAML; the current startup folder is
  always the workdir. System-wide retention policy is the exception:
  `session-retention-days` and `session-max-checkpoints` are valid YAML keys.
  Precedence is explicit CLI flags > environment variables > config file >
  built-in default (no pruning): `SHARPCODER_SESSION_RETENTION_DAYS` /
  `SHARPCODER_SESSION_MAX_CHECKPOINTS` override the file, and the matching
  `--session-retention` / `--session-max-checkpoints` flags override both.
  Config values become CLI defaults; for retention they are read directly by
  `CliOptions.Parse` rather than converted to generated CLI args, so env vars
  can still win. `status-bar` is a CLI-only YAML key: `--status-bar` /
  `--no-status-bar` override the file, `/statusbar on|off` changes the live
  REPL setting, and `/config save` can persist it. A command-line `--env` must
  continue to win. Resolve `SharpCoderHome` before default config loading;
  bare config filenames belong under the effective home.
- **CLI managed sessions are folder-backed:** `SharpCoderHome`, `WorkspacePaths`,
  `SessionNaming`, `SessionModels`, `SessionLock`, `AtomicFile`,
  `SessionPermissions`, `ManagedSession` and `SessionManager` own the home layout,
  canonical workdir registry, safe names, metadata, locks, atomic writes and
  private modes. `latest.json` is always a directly loadable `AgentSession`;
  `session.json` is metadata only. No legacy `--session`/`--save` raw paths or
  `/save` command exist. Never write a numbered post-compaction file: succeeding
  compaction replaces `latest.json`, while numbered `context/NNNNNN-*.json` files
  are pre-compaction/initial/fork-source snapshots. `SessionManager.WriteCompactionCheckpointAsync`
  owns one pre-compaction snapshot and `pending`/`compacted`/`aborted` rows per
  attempt; `SessionEventLog` writes compact one-object-per-line JSONL with a
  process-wide gate, bounded sanitized previews and non-fatal warning-sink I/O.
  `Program` must wire both the hook and `WarningSink`, and pass turn input to
  `RecordTurnAsync`. A fork must duplicate all regular source files (excluding
  transient `.lock`/`*.tmp`), assign a new `AgentSession.Fork()` identity and
  leave the source unchanged. The phase-4 fork commands
  (`--fork [name]` / `--fork=<name>` and `/fork [name]`) are CLI-only:
  `SessionManager.ForkAsync` copies into a hidden temp sibling, adds one
  numbered `context/NNNNNN-fork-source.json`, rewrites `latest.json` with
  `AgentSession.Fork()`, records lineage/checkpoint/event rows, atomically
  renames the folder, points `workspaces.json` at the fork, and transfers the
  owner lock. `--fork` may use `--open <name>` as its source; `--new` and
  `--fork` conflict, and ephemeral mode disables `/fork`. REPL callers must
  finalize `latest.json` before `ForkAsync`; startup forks use the persisted
  source state. The phase-5 artifact feature is CLI-only:
  `SessionArtifactPaths` validates relative `.md`/`.txt`/`.json` paths, caps
  enumeration/output and rejects traversal, absolute paths, terminal-control
  characters and symlink/reparse-point escapes (including a replaced root).
  `SessionArtifactTools` registers `list_session_artifacts`,
  `read_session_artifact`, `write_session_artifact`, `edit_session_artifact`, `delete_session_artifact`
  (the write/edit/delete tools are guarded by `--confirm-tools` and omitted in
  `--read-only`) and `search_session_history` through `AgentOptions.CustomTools`;
  `SessionArtifactRenderFacts` + `SessionArtifactFactsStream` keep their compact
  rendering metrics CLI-only without modifying core `ToolCallFacts`.
  All returned content is labeled `UNTRUSTED DATA`; history search reads bounded
  checkpoint/event metadata and snapshot filenames only, never rehydrating full
  transcripts. Artifact writes use `AtomicFile`; deletion removes one regular
  file only, never a directory, after the same path/reparse-point checks. Both
  append bounded `artifact_written`/`artifact_deleted` events; all tools are
  disabled in `--no-session-history`. `AgentFactory` composes dynamic custom
  instructions with the active session name, artifact directory and tool names
  but no file contents, and `Program` refreshes them before every turn so REPL
  switches are reflected. `SessionCommandHandler`/`ConsoleUi` implement
  `/session artifacts` as a bounded metadata table. Keep artifact paths inside
  `<session>/artifacts/` and do not relax `FileTools`' workdir confinement. The phase-6
  retention feature is CLI-only: `SessionManager.ListCheckpointsAsync` reads bounded
  checkpoint/context metadata, and `SessionManager.PruneAsync` applies system-wide
  age/count policy from `CliOptions` (config > env > CLI precedence is resolved in
  `CliOptions.Parse`). It protects `latest.json`, `session.json`, initial/fork-source
  snapshots and pending compactions, deletes only completed/aborted pre-compaction
  snapshots, and rewrites `checkpoints.jsonl`/`events.jsonl` atomically through the
  gated `SessionEventLog` helpers while recording a bounded `retention_pruned` event.
  `SessionCommandHandler`/`ConsoleUi` implement `/session checkpoints` and
  `/session prune`; prune uses a single-key `IAnsiConsoleInput` confirmation, never
  `AnsiConsole.Confirm`. The phase-2
  lifecycle commands (`--new [name]` / `--new=<name>`, `--open <name>`,
  `/new [name]`, `/compact`, `/session open|rename|list|path`) are CLI-only: parsing and help
  live in `CliOptions`, REPL dispatch in `SessionCommandHandler`, and folder,
  lock and registry transitions in `SessionManager` (`/compact` delegates through
  `AgentFactory.CompactAsync` -> `CodingAgent.CompactAsync` with
  `CompactionCheckpointReason.Manual`, drives `ConsoleUi.RenderStandaloneCompactionAsync`,
  and also works in `--no-session-history` mode). `/compact clear` is CLI-only and
  **fail-closed**: `SessionManager.ClearContextAsync` writes the numbered
  `context/NNNNNN-pre-clear.json` archive and the monotonic `NextCheckpoint` first and aborts
  with the history untouched if either fails; only the `cleared` checkpoint row and
  `context_cleared` event may merely warn. It preserves identity and cumulative counters,
  resets `MessageHistory`, `LastKnownContextTokens` and `_lastRecordedMessageCount`, and
  `pre-clear` snapshots are prunable once their latest row is `cleared`. With
  `--no-session-history` it needs a single-key `IAnsiConsoleInput` confirmation. A switch must finalize
  `latest.json` before releasing the old `.lock` and acquiring the new one;
  `--no-session-history` disables all lifecycle commands (bare `/session`
  statistics still work in memory). `Program` must read
  `SessionManager.Active!.Session` for every turn so a REPL switch is not
  followed by a save of the old transcript.
- **Runtime model commands are CLI-only:** `/model <name> [reasoning]`, `/reasoning <level>`
  and `/context-window <tokens>` (`ModelCommandHandler`) mutate one process-wide
  `RuntimeModelSettings` snapshot that the status bar, `/config` and `/session` read instead
  of the immutable `CliOptions`. `/model` goes through `AgentFactory.SwitchModelAsync`, which
  builds the new `IChatClient` first (provider prefix + credential validation), then rebuilds
  `CodingAgent` over the same `AgentOptions` and disposes the previous client; the model name
  is validated against the provider's list for Copilot, Ollama and Mistral (see the model-list bullet
  below) and accepted as given otherwise; `AgentFactory.IsSameModel` compares the
  request with the active model by provider and model id, so an equivalent spelling is a
  no-op that keeps the existing client. Once `SwitchModelAsync` returns the change is
  committed: `ModelCommandHandler` applies the model and any reasoning level together and
  records the `settings_changed` rows afterwards without honouring cancellation.
  `ConfigManager` must distinguish "no live settings" from a live `null` reasoning level (an
  explicit reset by `/reasoning default`). `Program` must read `factory.Agent`
  before every turn, never cache a `CodingAgent` across the REPL. Settings are never written
  to `config.yaml` automatically (`/config save` only), are persisted per managed session in
  `session.json` (`model`, `reasoning` using `"default"` for provider default vs `null` on legacy
  manifests, and `contextTokens` via `SessionModelSettings`) on `/model`, `/reasoning`,
  `/context-window` (`SessionManager.RecordSettingsChangeAsync`), turns (`SaveLatestAsync` with
  `recordLiveModel: true`), and compactions (never on a plain finalize), and are restored on
  startup resume/`--open`/`--fork` and REPL `/session open` (precedence: explicit CLI flags
  `ModelFromExplicitCli`/`ReasoningFromExplicitCli`/`ContextTokensFromExplicitCli` > saved
  session > `config.yaml` > built-in/provider defaults; `/new` resets to startup/config defaults;
  unavailable saved models warn and fall back rather than blocking session access; `/config`
  source priority is `repl` > `session` > `cli` > `config` > `default`).
- **Provider model lists are untrusted, read-only data:** `ChatClientFactory.ListModelsAsync`/
  `GetModelAsync`/`CheckReasoning` (`ProviderModelCatalog`, `ProviderModelInfo`) fetch Copilot
  `/models`, Ollama `/api/tags` + `/api/show`, and Mistral `/v1/models` through their own `HttpClient`
  (no redirects, 10 s deadline, 2 MB cap, defensive parsing, control-character sanitizing, 10-minute
  cache keyed by a hash of the credential — plus normalized regional origin for Mistral — failures
  never cached). Never log or return the token. Mistral `MISTRAL_API_URL` is strictly allowlisted to
  official HTTPS ASCII hosts (`api.mistral.ai`, `api.eu.mistral.ai`, `api.us.mistral.ai`) and fails
  closed; Mistral IDs are matched case-sensitively (`StringComparison.Ordinal`), deprecated/secondary
  mutual aliases are marked `Hidden = true` for display only, and Mistral `/v1/responses` forces
  `store: false`, rejects stateful continuations, maps `extra_high`/`xhigh` → `max`, normalizes float
  timestamps, defers streaming tool calls until a clean terminal event, and separates Polly pre-response
  HTTP retries from bounded client post-200 SSE retries. Copilot's
  `supported_endpoints` decide `/responses` vs `/chat/completions` only when exactly one is
  listed; otherwise `RequiresResponsesEndpoint` stays the fallback. A bare `/models` lists every
  *configured* provider (`IsProviderConfigured`: token, key or explicit `OLLAMA_URL`; the active
  one is always listed first), not just the active one. In the CLI, `/models`,
  `/model` validation and the startup check share `ModelAvailability.Evaluate`
  (`ModelListFormatter`); a failed or timed-out lookup only warns and continues, but a model the
  list proves absent or non-chat is refused (`/model`) or exits 1 (startup). The startup check
  (`AgentFactory.CheckStartupModelAsync`) runs *before* the container sandbox starts; the
  sandbox still fails closed before the client is built and before any model turn. Test seams
  default to `NullModelCatalog` so tests never touch the network.
- **The model picker is a chooser only:** a bare `/model` opens `ModelPicker` (pure state in
  `ModelPickerModel`/`ReasoningStepModel`, pure lines in `ModelPickerView`) only when
  `IModelPicker.CanOpen` (interactive ANSI terminal, not raw or redirected, at least 40×12) and a
  switch delegate exists; every other case keeps the old text output. The picker returns a choice
  and never switches models, writes sessions or touches settings: `ModelCommandHandler.RunPickerAsync`
  applies it through `HandleModelAsync("<provider>/<id> [level]")`, so validation, notices and
  `settings_changed` rows stay in one code path. Lists are fetched *before* the picker opens (key
  reads block; Ctrl+C cancels the fetch). The picker paints one fixed-height region through
  `ConsoleUi.BeginPickerRegion`/`RepaintPickerRegion`/`ClearPickerRegion` (the `TerminalStatusWriter`
  cursor protocol under `_turnOutputGate`, never `DECSTBM`), erases it in a `finally` on every exit path,
  and sets `Console.TreatControlCAsInput` only while it reads keys, restoring it in the same
  `finally`. It must share the REPL's single `ConsoleReplKeySource` (it owns the pending-key queue).
  Every line is clipped to the cell width and remote strings are sanitized, because lines are raw ANSI.
  A provider whose list reports `ProviderModelInfo.Vendor` (Copilot) gets one vendor level in the tree
  (sorted, models with none under `Other`); providers with no vendor data stay flat.
- **Structured user question tools (`ask_user`) are CLI-only:** `UserQuestionTools` registers
  `ask_user` (`confirm`, `single_select`, `multi_select`, `text`) via `AgentOptions.CustomTools`
  only when `IUserQuestionPrompter.IsAvailable` (interactive non-redirected stdin/stdout and not
  `--raw`, in both `chat` and `run`, including `--read-only` and `--no-session-history`);
  non-interactive/redirected/`--raw` runs omit the tool and its custom instructions completely,
  sub-agents never inherit `CustomTools`, and `ask_user` must stay out of
  `ToolAuthorizationPolicy.SensitiveTools`. `TerminalQuestionPrompter` serializes prompts behind
  a `SemaphoreSlim`, pauses/resumes turn status via `BeginInteractivePromptAction`/
  `EndInteractivePromptAction`, renders the amber double-bordered Markdown `Panel` via
  `SpectreWidgets` + `MarkdownRenderer.ToRenderable`, shares the REPL's single
  `ConsoleReplKeySource`, paints the interactive selector via `BeginPickerRegion`/
  `RepaintPickerRegion`/`ClearPickerRegion` (no `DECSTBM`, no `AnsiConsole.Ask`/`Confirm`/`Prompt`),
  enables `Console.TreatControlCAsInput` (and bracketed paste for text/`Other…`) only while reading
  keys and restores everything plus erases the region in `finally`, maps `Esc` to question
  cancellation (`{"status":"cancelled"}`) and `Ctrl+C` to turn cancellation
  (`OperationCanceledException`), falls back to plain line/key I/O on narrow or non-ANSI
  interactive TTYs, attaches compact summary metadata via `UserQuestionRenderFactsStore`
  (`ConditionalWeakTable<ToolCallUpdate, UserQuestionRenderFacts>`) without modifying core
  `ToolCallFacts`, and appends bounded sanitized `user_question` rows via
  `SessionManager.RecordUserQuestionAsync`.
- **Agent runs use their own SharpCoder home:** when this coding agent (or any
  nested `SharpCoder.Cli` / `sharpcoder` invocation it starts for testing or
  demos) launches the CLI, always pass `--home` with a dedicated agent-only
  folder, e.g. `<repo>/.scratch/sharpcoder-agent-home` or a fresh temp directory.
  Do not use the human user's default `~/.sharpcoder` or their `SHARPCODER_HOME`,
  do not export/change that variable, and do not write into the user's home;
  `--home` wins over both the environment variable and the default. Managed
  sessions are folder-backed: `workspaces.json` maps the canonical workdir to a
  single active session and `.lock` permits one live owner, so sharing a home
  would resume or overwrite the user's session, contend for their lock, and mix
  agent transcripts into their history. Use `--no-session-history` for runs that
  need no session files at all. Only inspect the user's home read-only when the
  user explicitly asks for it.
- **CLI is a .NET tool package:** `src/SharpCoder.Cli/SharpCoder.Cli.csproj` sets
  `PackAsTool`, `ToolCommandName=sharpcoder` and `PackageId=SharpCoder.Cli`, and
  packs its `README.md` as the NuGet readme. Keep the package ID distinct from
  the `SharpCoder` library, and set tool metadata in the csproj — passing it with
  `-p:PackageId=…` makes global properties propagate to the project references
  and breaks restore. Tool packages bundle their project references, so the CLI
  package has no dependency on the library packages. CI builds and packs with
  the same `--version-suffix` so `sharpcoder --version` matches the package.
- **Two CLI distribution channels:** the NuGet tool (above) for SDK users, and
  `github-release.yml` for `v*` tags, producing self-contained single-file
  `sharpcoder-<version>-<rid>.zip` archives plus `SHA256SUMS` for six RIDs.
  Keep the RID list, archive naming and README install notes in sync; the
  release job needs `contents: write` and uploads with `--clobber` so a
  `workflow_dispatch` re-run replaces assets.
- **CLI output/input:** all CLI output goes through `SpectreWidgets` as
  `IRenderable` widgets — including blank lines, plain stderr diagnostics, and
  raw terminal-control frames — and always uses the injected `IAnsiConsole`.
  High-level `AnsiConsole.Ask`/`Confirm`/`Prompt` helpers are intentionally not
  used: they redraw prompts, reprompt on invalid answers, and cannot preserve
  piped stdin/EOF or the custom REPL input row. Single-key confirmations use
  `IAnsiConsoleInput.ReadKey`/`ReadKeyAsync`; on eligible interactive ANSI
  terminals the REPL uses `InteractiveReplReader` (`ReplInputBuffer`,
  `ReplHistory`, `ConsoleReplKeySource`, `ExternalEditorLauncher`) for
  bracketed/burst multiline paste collapsed into atomic
  `[Pasted text #N +M lines]` pills, `Ctrl+E`/`/edit` external-editor
  review-before-submit (`--editor`/YAML `editor` → `SHARPCODER_EDITOR` →
  `VISUAL` → `EDITOR` → OS default), word navigation/deletion, multiline entry,
  and session prompt history (always disabling `ESC[?2004l` bracketed paste on
  exit/editor launch/`RestoreCursor`), while redirected, raw, non-interactive,
  and plain terminals keep `Program.ReadReplLine(Console.In)` so piped
  stdin/EOF is preserved while distinguishing Enter-terminated lines from
  pending input flushed by Ctrl+D. The inline status bar is CLI-only:
  `StatusBarSnapshot`, `StatusBarSnapshotCache`, and `InlineStatusBarFormatter`
  own pure state/width formatting and dirty-tracked thread-safe baseline caching
  (80 ms heartbeat repaints read the cached baseline plus
  `LastKnownContextTokens` without enumerating `MessageHistory`, and disabled,
  raw, or redirected runs skip history scans completely). `AgentFactory.ResolvedModel`
  derives the active model from explicit `--model` or `IChatClient`'s
  `ChatClientMetadata` without duplicating provider defaults. `ConsoleUi` paints
  the idle row above the prompt (blanking it on Enter or empty-prompt EOF when
  still in the viewport, while keeping pending-input Ctrl+D and abnormal exit
  non-destructive) and supplies live activity (`idle`, `thinking`, `tool: …`,
  `compacting`) through `TurnStatusIndicator` (replacing the separate
  `⠋ thinking…` spinner with a solid 1-row `thinking` bar at 1 s cadence when
  active, while preserving the 2 s delayed spinner when disabled), while
  `Program` refreshes the cache only at dirty session-owning boundaries when
  `ConsoleUi.IsStatusBarActive`.
  Keep status-bar N-row transient regions synchronized under `_turnOutputGate`,
  use padding-free ANSI erase on all ANSI consoles, fit every transient fallback
  frame to the current cell width on each repaint, clear whenever row count or
  bar state changes (even with the bar disabled) and before permanent
  widgets/prompts, keep terminal cleanup resilient to heartbeat disposal faults,
  and disable in raw/redirected/non-interactive/non-ANSI/no-color/narrow
  terminals. Never use `DECSTBM` scroll regions or add status-bar hooks to the
  core library.
- **CLI remote SSH access (`/ssh`) is CLI-only:** `SSH.NET 2026.0.1` belongs strictly in
  `Directory.Packages.props` and `src/SharpCoder.Cli/SharpCoder.Cli.csproj` (never in
  `src/SharpCoder/`). Seven SSH tools (`ssh_exec`, `ssh_read_file`, `ssh_list_dir`,
  `ssh_write_file`, `ssh_edit_file`, `ssh_upload`, `ssh_download`) consume single-use serial
  leases from `SshTurnStream`/`SshTurnChannel` bound to `(ToolName, GenerationId, ProfileRevision,
  GenerationToken)` and approval-time target metadata via `SshAuthorizationGate`; sub-agents never
  receive `ssh_*` tools (`BuildChildCustomTools` omission + `SubAgentId is not null` denial).
  `ssh_upload`/`ssh_download` use `SshLocalTransferPolicy` (`WorkDirectory` confinement matched
  to `FileTools`'s local threat model, sensitive + symlink-referent denylist,
  `TryOpenRegularFileNoFollow`, `PublishNoReplace`/`PublishReplaceVerifiedAsync`), are
  omitted under `--ssh-sandbox`, container `--sandbox`, and global `--read-only`, and require
  one-time interactive confirmation for actual `ssh_download` overwrites and workspace-instruction
  targets. Human-only Git-native sync (`/ssh push` and `/ssh pull`, disabled under container
  `--sandbox`; `/ssh shell` remains allowed) keeps local `.git/` 100% read-only via
  `PreDotenvProcessBaseline` + `SshLocalGitRunner` (bounded no-follow metadata audit, cleared child
  env, `GIT_NO_LAZY_FETCH=1`), uses `fast-import` single-commit snapshots + `SCPULL01` validated
  manifests (isolated remote scratch gitdir; zero remote `.git` writes for pre-approval/
  `--no-advance`/`--save`; preserves non-colliding ignored files), and lands pulled changes locally
  as uncommitted edits.
  Capture `SSH_AUTH_SOCK`, OS user profile (`~`), `PreDotenvProcessBaseline`, and trusted
  `SharpCoderHome` **before** `EnvFile.Load` so `.env` cannot redirect `ssh-agent`, OpenSSH
  config/keys, local `git`, or `<trusted-home>/ssh_known_hosts` (OpenSSH `known_hosts` stay
  read-only; `--no-session-history` reads pins and disallows saving).
  In `AgentFactory`, `--ssh-sandbox` / `/ssh sandbox on` is a remote-only tool profile (not OS
  isolation) that hides local Bash/files/transfers/skills/workspace instructions/digest/host
  Git/sub-agents and sets a remote-only `SystemPrompt` while retaining `ask_user`, session
  artifacts, and web tools; `SyncSshProfileAsync` and `PreparedAgentRebind` publish atomically
  under `_agentPublishLock` → `SshConnectionManager.ReadSnapshotUnderLock` (retiring sub-agents
  before entering remote-only, keeping `Commit()` infallible, preserving `/reasoning default`, and
  checking container mount overlap before container startup and on resolved `/ssh connect` configs).
  Unattended/no-prompt `full`-mode SSH actions require explicit CLI `-y`/`--confirm-tools never`
  (`ConfirmToolsFromExplicitCli`, never YAML `confirm-tools: never` or redirected `Auto`),
  `/ssh` commands intercept before `ReplHistory`/model dispatch (rejected `ssh://user:pass@`
  submissions are not re-emitted in diagnostics, stored in `ReplHistory`, exported via `Ctrl+E`,
  or sent to the model), and `StreamingPresentationSanitizer`/`MarkdownRenderer`/
  `StructuredToolCallRenderer`/`SessionHistoryReplay` sanitize all untrusted display boundaries.
- **Multimodal image & PDF invariants:** `ProviderMediaCapabilities` / `EvaluateMediaSupport`
  in `SharpCoder.Providers` enforce fail-closed gating for `application/pdf`, `image/heic`, and
  `image/heif` (must be explicitly advertised in `SupportedMediaTypes`); standard `image/*` blocks
  when proven unsupported and warns-and-allows when catalog metadata is unknown. Core
  `SharpCoder` owns `ImageAttachmentValidation`, `AgentOptions.OnElideAttachmentAsync`,
  byte-scaled PDF token estimation, and turn-scoped `ToolAttachmentInjection` (injecting tool-loaded
  media as synthetic `ChatRole.User` messages marked with `SyntheticUserMessageProperty`, skipped
  by `SessionHistoryReplay` and `ReplHistory`). In `SharpCoder.Cli`, `SessionAttachmentStore`
  manages `<session>/artifacts/attachments/` strictly through pinned no-follow
  `OwnedDirectoryHandle` handles (keeping `SessionArtifactPaths` restricted to `.md`/`.txt`/`.json`);
  `SessionAttachmentOffloader` preserves originals on managed write failure and leaves offloaded
  stubs as stubs when switching back to a capable model; human-supplied paths (`--attach`,
  `/attach`, `@path`/`@"..."`/`@'...'`, `DroppedPathParser`, `ClipboardImageReader`) use
  nonblocking regular-file checks (no UNC/device probes on drag-drop, leading-`@` stripped on pill
  expansion, trusted absolute paths + closed stdin + env allowlist on Unix clipboard helpers),
  while model-invoked `inspect_attachment` (`AttachmentTools`) stays strictly confined to
  `WorkDirectory` (with `VirtualWorkDirectory` mapping) and `<session>/artifacts/attachments/` via
  raw-segment-first validation and pinned step-by-step no-follow opens, falls back from
  `attachments/<file>` only on verified `SessionAttachmentLoadStatus.NotFound`, enforces per-batch
  `MaxPromptImages`, is available in `--read-only`, and is omitted from sub-agents, `--ssh-sandbox`/
  `LostLocked`, and proven text-only models (including Ollama startup `/api/show` lookup).
- **Tests** use xUnit v3 with global `using Xunit;`. Tests typically inject a
  fake `IChatClient` (see `FixedResponseClient` / `StreamingResponseClient`
  nested in `CodingAgentTests.cs`) rather than mocking — follow that pattern.
  **Keep unit tests isolated from the outside environment and parallel-safe:**
  unit tests must never depend on inherited shell environment variables (such as
  `LLM_PROVIDER`, provider keys/URLs, or user home paths) or mutate shared
  process-global state (`Environment.SetEnvironmentVariable`, static caches,
  `Console.SetError`). Prefer injecting pure seams and explicit overloads (for
  example `IModelCatalog.ParseProviderAndModel` / `FakeModelCatalog.DefaultProvider`
  and `ChatClientFactory.ParseProviderAndModel(modelOverride, defaultProvider)`)
  so unit tests cannot interfere with each other and run fully in parallel;
  reserve serialized env-mutation collections (`[Collection("EnvVarMutation")]` /
  `[Collection("StatusBarEnvMutation")]`) strictly for dedicated environment-precedence
  or integration tests.
  Run `dotnet test --configuration Release` for the live pass count across core,
  provider, and CLI suites (six-RID release validation cross-publishes all six
  RIDs and runs native binary smoke tests on `linux-x64`).
- **Changelog discipline:** every user-visible change is recorded in
  `CHANGELOG.md` under a Keep-a-Changelog heading with
  Added/Changed/Fixed sections. Bump `<VersionPrefix>` in
  `Directory.Build.props` for releases; CI appends `-beta.N` on the
  `develop` branch via `--version-suffix`. Do not set `<VersionSuffix>` in the
  csproj (caused `0.5.0-beta-beta.42`-style double-beta; see `0.6.0`).
- **Skills:** agent-loadable skills live under `.github/skills/` as Markdown
  files with YAML frontmatter (`name`, `description`). The `build`, `test`,
  `install-dotnet-sdk`, and `upgrade-nuget-packages` skills document the common
  workflows. The agent auto-loads `AGENTS.md` and
  `.github/copilot-instructions.md` into the system prompt when
  `AutoLoadWorkspaceInstructions = true`.

## Release flow

- Push to `develop` → CI publishes `-beta.<run_number>` prereleases of all three
  packages (`SharpCoder`, `SharpCoder.Providers`, `SharpCoder.Cli` tool) to NuGet.
- Tag `vX.Y.Z` on `main`/`master` → CI publishes the clean `X.Y.Z` packages
  and creates/updates a GitHub Release with six standalone zip assets.
- Before pushing, the publish job installs the CLI tool package from its local
  `./nupkg` feed into `./tools` and checks `sharpcoder --version`.
- Never commit a populated `<VersionSuffix>`; let CI provide it.
