# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/).

## [Unreleased]

### Added

- **CLI YAML configuration files** — `~/.sharpcoder/config.yaml` is loaded automatically when present, and `--config <file>` / `--config=<file>` selects another file. Bare filenames resolve under `~/.sharpcoder`; explicit and `~/…` paths resolve as written. Config values are converted to CLI defaults before the real command line is parsed, so explicit CLI flags win; new negative flags (`--no-bash`, `--no-verbose`/`--compact`, `--writes`, `--web-tools`, `--env-context`, `--hide-cursor`) turn config settings back off. The strict, duplicate-key-checking schema nests `name`, `reasoning`, `max-steps`, `context-tokens`, and `retain-tokens` under `model:`; token counts accept `k`/`m` suffixes. `/config` shows the active path and effective non-secret values with `repl`/`cli`/`config`/`default` source labels. `/config save [file]` writes only non-default effective settings — including live `/markdown` and `/verbose` changes — using the nested schema, asks before creating a missing folder (default no), rewrites `env` relative to the target config directory, and uses an atomic replace. A config `env` path is relative to the config file's directory, while command-line `--env` wins. Workdir, tasks, session paths, secrets, and the config path itself are intentionally excluded; the current startup folder remains the workdir. A missing default config is not an error, an explicitly selected missing file is, and help/version skip config loading. The startup table/hints, REPL help, and `YamlDotNet 18.1.0` CLI dependency were added accordingly.
- **CLI `--env` dotenv support** — `-e, --env <file>` and `--env=<file>` load `KEY=value` pairs into the process environment before CLI parsing and provider construction, so `GH_TOKEN`/`GITHUB_TOKEN`, `OLLAMA_API_KEY`, `OLLAMA_URL`, `LLM_PROVIDER`, model defaults, `OLLAMA_WEB_URL`, `SHARPCODER_DIAGNOSTICS_DIR`, and other variables do not need to be exported in the shell. Existing non-blank process environment variables take precedence; blank or missing values are filled from the file. The loader supports comments, an optional `export ` prefix, quoted values, `=` inside values, inline comments, and a small set of double-quote escapes, but deliberately performs no shell-style variable expansion. Values are never logged or displayed; the startup table shows only the resolved path and applied/skipped counts. Missing/invalid files, duplicate keys, malformed lines, and unsupported escapes fail startup with actionable errors that do not echo values. Help/version requests skip loading, and startup hints now mention `--env` for missing credentials.
- **.NET 11 across the repository and CI** — every project (including `SharpCoder.Cli` and `SharpCoder.Cli.Tests`) now targets `net11.0`, `global.json` pins SDK `11.0.100` with `rollForward: latestFeature`, and both CI jobs use `dotnet-version: '11.0.x'`. `SharpCoder.slnx` now includes the CLI and its tests, so the solution build/test covers them. `Directory.Build.props` bumps `VersionPrefix` to `0.25.0` because the package now requires a .NET 11 runtime (breaking platform change).
- **`upgrade-nuget-packages` skill** — documents the .NET 11 `dotnet package list --outdated` / `dotnet package update` workflow, central package management, `PackageId@Version` pinning, `--vulnerable`, validation, and the `NU1510` shared-framework guidance.
- **CLI styled in-progress previews for every compact tool** — non-Bash calls (`Read`, `Write`, `Edit`, `Glob`, `Grep`, `Skill`, `Skills`, `Search`, `Fetch` and unknown tools) now reserve a colored one-row transient preview shaped like their finished compact line: yellow spinner, cyan friendly label, styled subject, and `Ns · running` at the right margin. Bash keeps its two-row preview. Raw/redirected output still gets one plain stderr notice, and non-ANSI consoles fall back to the bounded plain spinner.
- **CLI compaction separator** — interactive compaction completion now writes a blank line, a cyan horizontal rule titled `↻ context compacted`, the before/after message, token and reduction statistics on a dim line, and a blank line. Raw/redirected mode keeps a plain-text stderr notice with blank lines; stdout remains byte-pure.

- **Ollama cached-token reporting is enabled by default** — `SharpCoder.Providers` now bridges Ollama's native `prompt_eval_cached_count` into `UsageDetails.CachedInputTokenCount` for both `/api/chat` streaming and non-streaming calls. It works with Ollama Cloud and local Ollama without a new option or opt-out: an outer HTTP handler correlates each response with its model call using a header-only ID, and an `IChatClient` decorator adds the observed count to usage. The bridge adds nothing to the JSON prompt body and preserves native `think`/ExtraHigh behavior, so provider prompt caching remains possible. Existing SharpCoder accounting flows it into `AgentResult.TokenUsage`, `AgentSession.Usage` / saved session statistics, `OnUsage`, and the CLI's per-turn `(cached N)` display; `/session` now also shows cumulative cached input tokens when reported. A reported zero remains distinguishable from a field the provider omitted. Regression tests cover streaming NDJSON (including split lines and generic response media types), non-streaming responses, retries, concurrency, cancellation, disposal, unchanged request bodies, and the new CLI row.
- **Provider-cache compaction is now the default when no compaction model is configured (breaking change)** — automatic compaction on `CodingAgent` without `AgentOptions.CompactionClient` now reuses the main model's provider prompt cache: the session is replayed verbatim, with the system prompt and the exact `ChatOptions` (tool definitions included) of the current execution, and only one compaction instruction is appended. The model's reply becomes the new history — an assistant summary followed by the original first user request (the active in-flight turn is preserved during mid-loop compaction) — so no flattened prompt, retained tail, chunking or tool-result elision is used. This is cheaper and faster on providers with automatic prompt caching, and normally fits because auto-compaction already triggers at 80% of the context window. `LastKnownContextTokens` is reset, `OnCompacting`/`OnCompacted` still fire, compaction calls are still recorded with `UsageSource.Compaction`, and failures leave the session untouched. There is no longer a choice between the two modes: setting `CompactionClient` selects the bounded, flattened summarization path (a dedicated model has no cached prefix), and leaving it `null` selects cache replay. Explicit `ForceCompactAsync` / `CompactOldestPercentAsync` calls and context-overflow recovery keep the bounded path, because an overflow proves the full context does not fit. The previously added `CompactionUseProviderCache` option and the CLI `--cache-compaction` flag are gone.
- **CLI Ollama web tools** — when `OLLAMA_API_KEY` is present, `SharpCoder.Cli` registers the released `SharpCoder.Providers.Web` `web_search` / `web_fetch` tools for any chat provider. Use `--no-web-tools` to opt out, or `OLLAMA_WEB_URL` to select an absolute HTTPS backend (default: `https://ollama.com/`); a malformed override fails startup with an actionable hint. The CLI supplies a redirect-disabled HTTP client, re-reads the bearer credential on every call, strips terminal-control characters from remote fields through the mandatory host output transform, and treats web calls as guarded tools under `--confirm-tools` because they disclose input to an external backend and return untrusted content. Tool availability/backend appear in the configuration table, environment digest, help, and compact `Search`/`Fetch` renderings. Credentials are never logged or displayed.
- **CLI cursor visibility follows input focus** — during interactive agent rendering, the terminal cursor is now hidden so spinner frames, streaming markdown, tool widgets, and two-row Bash previews do not make it flicker. It is shown while the REPL is waiting for a command and while an interactive tool-authorization prompt is requesting a key, then hidden again after the answer. A balanced visibility scope restores the cursor through `finally`, cancellation, Ctrl+C, and process-exit paths; nested prompt pauses and repeated restores are safe. The behavior is enabled by default and can be disabled with `--show-cursor`; raw/piped, non-interactive, and non-ANSI consoles receive no cursor-control bytes. The startup configuration table reports the effective setting, and deterministic regressions cover default/opt-out parsing, turn hide/restore, exception safety, REPL and authorization input, raw-mode byte purity, and disabled capability paths.
- **CLI turn status for compaction and long streaming responses** — a shared, thread-safe status indicator now shows an elapsed `↻ compacting context… Ns` line as soon as `OnCompacting` fires (including mid-stream) and a throttle-bounded `… generating N chars · Ns` counter when markdown is buffering a long response with no block boundary. Its injectable clock and refresh interval make progress deterministic in tests without another background timer. Compaction start/finish notices now use `RenderConsole` and are coordinated with the pre-token spinner through one injected-console output lock, so they cannot be overwritten by raw `Console` writes. Interactive terminals get a transient one-line display that is cleared before tool widgets, final markdown, completion, or cancellation; raw/redirected stdout remains plain model text, with diagnostic notices on stderr. Seven regression tests cover injected-console compaction notices, elapsed refreshes, buffered generation progress, single-copy final markdown, raw-mode purity, transient clearing, and cancellation.

- **CLI compact tool lines are now two aligned columns** — the icon, label and subject (filename, search pattern or skill name) are flush left, and the metrics + elapsed time are flush right at the terminal margin, so the numbers stay in a fixed column across a stream of calls. Applies to `read_file`, `edit_file`, `write_file`, `glob`, `grep`, `load_skill`, `list_skills` and the bash summary line (effective timeout left; elapsed + colour-coded exit right). Padding is computed from Spectre's own cell-width table, so the wide 🔧 emoji is accounted for exactly and lines never wrap. A new `CompactSubject` helper carries plain text alongside its markup for measurement, elides long paths from the left so the filename survives, normalises Windows separators and escapes brackets. On very narrow consoles whole metric segments are dropped (keeping the elapsed time) rather than producing truncated garbage. 22 new tests cover alignment at 40/80/120/200 columns, cross-call column consistency, long-path elision, narrow-console degradation, error glyphs, raw mode, and the helper's clipping/escaping behaviour.
- **Structured tool-call facts** — Tool implementations now publish precise per-call metrics alongside their result string, so hosts can render tool calls without scraping human-readable output. New public `ToolCallFacts` type (start/end line, characters read, match count, files matched, characters added/removed, occurrences replaced, skill name, effective bash timeout, whether that timeout was the configured default, exit code, timed-out flag) is exposed via `ToolCallUpdate.Facts` on `ToolCallCompleted`, and merged by the internal `ToolCallMetrics` capture channel (an `AsyncLocal` that is safe across concurrent/async tool invocations). `read_file`, `edit_file`, `write_file`, `glob`, `grep`, `load_skill`, `list_skills` and `execute_bash_command` all publish facts. `null` facts means the tool did not report any; existing consumers that only read `ToolCallUpdate.Result` are unaffected.
- **`AgentOptions.BashTimeoutMs`** — new additive, nullable property (default `null` → 120,000 ms) setting the default whole-capture timeout for `execute_bash_command`. Previously `CodingAgent` hard-coded `120000` with no override. A per-call `timeout_ms` argument still wins; the effective value (and whether the default was used) is now reported as a structured fact. `SharpCoder.Cli` exposes it as `--bash-timeout <ms>`.
- **CLI compact / verbose tool display** — two rendering modes selectable with `/verbose [on|off]` (or `--verbose` at startup). **Compact** (the new default) emits one line per tool call (two for bash), driven by `ToolCallFacts` rather than parsing result text: an icon and friendly label (`Read`, `Write`, `Create`, `Glob`, `Grep`, `Skill`, `Skills`, `Bash`), a width-aware path with the filename emphasised and left-elided directories, and tool-specific metrics — `x–y · N chars` for `read_file`, `N× · −removed/+added chars` for `edit_file`, human-readable timeout/elapsed/exit code plus the command on a second line for bash, counts for grep/glob/skills. Unknown tools fall back to a generic one-liner. **Verbose** renders a Spectre panel per call with arguments, the full untruncated result, status (running/success/error) and elapsed time, plus round/step progress. `--markdown raw` writes nothing in either mode, so piped output stays plain model text. `ConsoleUi.VerboseToolResults` remains as a compatibility shim for the old meaning.
- **Structured streaming tool updates** — New additive `AgentOptions.EmitStructuredToolUpdates` (default `false`). When enabled on the manual streaming tool loop (`ShowToolCallsInStream = true`), `CodingAgent` emits `StreamingUpdateKind.ToolCallStarted`, `ToolCallCompleted` and `RoundProgress` updates alongside the existing text deltas. New public payload types `ToolCallUpdate` (name, call id, full argument snapshot, **untruncated** result, error flag, elapsed time) and `RoundProgressUpdate` (round, tool calls so far, max steps), exposed through `StreamingUpdate.ToolCall` / `.Progress`. The legacy markdown narration is still emitted byte-for-byte, so hosts that only consume `TextDelta` are unaffected; the flag has no effect on the `FunctionInvokingChatClient` path.
- **CLI structured tool rendering** — `SharpCoder.Cli` enables the new flag and renders tool calls from the structured updates instead of sniffing `` `🔧 `` lines out of the markdown stream; in `--markdown raw` mode tool annotations are no longer written to stdout at all, so redirected output stays plain model text. (The initial flat-line rendering was subsequently replaced by the compact/verbose modes described above.)
- **CLI interactive tool authorization** — `SharpCoder.Cli` now wires `AgentOptions.AuthorizeTool`, so `write_file`, `edit_file` and `execute_bash_command` require the human's consent before they run. The prompt shows the tool name and its arguments and accepts `y` (once), `n` (deny once, the default), `a` (allow for the rest of the session), or `s` (deny for the rest of the session). Read/search tools (`read_file`, `glob`, `grep`, skills) are allowed without prompting. Denials produce a model-visible refusal through the library's fail-closed boundary without any side effect; all shared state is locked because the callback can be invoked concurrently by sub-agent tools. `--confirm-tools <auto|always|never>` selects the mode (`auto`, the default, prompts on an interactive terminal and auto-allows when input or output is redirected so scripted runs never hang; `always` prompts even when redirected, with EOF denying; `never` allows all). `-y` / `--yes` is an alias for `never`. The startup configuration table reports the effective mode.
- **CLI startup environment context** — `SharpCoder.Cli` now appends a short, bounded environment snapshot to the agent's system prompt under `Custom Instructions`, so the model does not have to spend tool calls discovering its surroundings. It reports OS/architecture, .NET runtime and SDK version, the work directory, git branch / `git status --short` / last commit (capped at 20 status lines), a bounded top-level workspace listing (capped at 40 entries, hiding `.git`, `bin`, `obj`, `.vs` and `TestResults`), and the configured capabilities (bash tool with the *resolved* shell, file tools including read-only state, skills, max steps). All probes are best-effort with a 5-second timeout — a missing toolchain or a non-git workspace yields `unavailable` rather than a startup failure — and each command's output is capped at 4,000 characters. Opt out with `--no-env-context`; the startup configuration table shows the effective setting.
- **CLI `--read-only` / `--no-writes`** — disables the `write_file` and `edit_file` tools (maps to `AgentOptions.EnableFileWrites = false`), leaving read/search tools available. The startup configuration table now has a **File writes** row that states when writes are enabled *without confirmation*, or disabled via `--read-only`. File writes remain enabled by default for backward compatibility.
- **Line-ending-aware file tools** — `read_file`/`write_file`/`edit_file` now round-trip line endings and BOMs instead of silently corrupting them. `read_file` prefixes output with a header reporting the file's line-ending style (LF/CRLF), whether a UTF-8 BOM is present and the line count. `edit_file` matches `oldString` in LF-normalized space, so an LF needle edits a CRLF (or mixed-ending) file; the file's dominant line-ending style and BOM are preserved on write, and only one occurrence is replaced as before. `write_file` preserves an existing file's dominant line-ending style and BOM (new files are LF, no BOM). Repo-wide `.gitattributes` (`* text=auto eol=lf`, `*.bat/*.cmd/*.ps1` as CRLF) and `.editorconfig` (LF, UTF-8) added so contributors and agents stop drifting between CRLF and LF.
- **CLI startup table shows the resolved shell** — `SharpCoder.Cli` now reports the shell `execute_bash_command` will actually launch (e.g. `pwsh (auto: C:\path\to\pwsh.exe)` or `cmd.exe (auto; no PowerShell found)`) instead of the unresolved `--shell` preference, via the new public `CodingAgent.ResolvedBashShell` property. When bash is disabled the configured preference is still shown.
- **CLI markdown rendering** — assistant output is now rendered as markdown in the terminal (headings, paragraphs, bold/italic/strikethrough, inline code, fenced code blocks with language label, ordered/unordered/task lists, blockquotes, tables, links, horizontal rules). Blocks stream as they complete, so output still appears live; tool-call narration is shown as dim one-liners rather than being parsed as markdown. New `--markdown <auto|live|full|raw>` option and `/markdown` slash command. `auto` (the default) uses `live` on an interactive terminal and `raw` when output is redirected.
- **CLI (`src/SharpCoder.Cli`, net11.0, not shipped to NuGet, not in `SharpCoder.slnx`/CI)** — a `SharpCoder.Cli` console app built on Spectre.Console: streaming responses with a spinner, inline tool-call rendering, per-turn and cumulative token/tool-call usage, an interactive REPL (slash commands `/help`, `/save`, `/session`, `/clear`, `/exit`) alongside a one-shot `run` mode, and `--session`/`--save` session persistence. Supports every provider from `SharpCoder.Providers` via provider-prefixed model ids.
- **CLI `--context-tokens`** — `SharpCoder.Cli` now accepts the model's context window in tokens (`--context-tokens 200000`, or `200k`/`1m` suffixes) and sizes compaction from it. The CLI defaults to 1,000,000 tokens (the library default remains 100,000); `/session` and the startup configuration table show the effective window and the ~80% compaction point.
- **CLI `--retain-tokens`** — sets `CompactionRetainTokens`: how many tokens of recent conversation are kept verbatim when the CLI compacts (accepts `k`/`m` suffixes; default 16,000).
- **CLI `--shell <shell>`** — `SharpCoder.Cli` can pick the shell used by `execute_bash_command`: `auto` (default — pwsh → powershell → cmd.exe on Windows; bash → /bin/sh elsewhere), `pwsh`, `powershell`, `cmd`, or `bash`. Shown in the startup configuration table; the library default remains `SharpCoder.ShellPreference.Auto`.
- **Windows shell selection for `execute_bash_command`** — the library now resolves pwsh → powershell.exe → cmd.exe (bash → /bin/sh on Unix) once when the agent is constructed (so a bad configuration fails at startup), instead of hard-wiring `cmd.exe` on Windows. New `AgentOptions.BashShell` (`SharpCoder.ShellPreference`) selects the preference (`Auto`, `Pwsh`, `PowerShell`, `Cmd`, `Bash`); `BashShellPath` still overrides everything. Resolution failures (e.g. `BashShell = Pwsh` with no pwsh installed, or an unresolvable override) now throw `InvalidOperationException` at construction rather than at the first command. Session diagnostics (`AgentResult.Diagnostics.BashShell`) report the shell actually resolved (e.g. `pwsh (auto: C:\Program Files\PowerShell\7\pwsh.exe)`), not the raw preference. On PowerShell the command is launched via `-EncodedCommand` with a UTF-8 console prelude (`$ProgressPreference='SilentlyContinue'` + `[Console]::OutputEncoding`), so Unicode and any shell quoting round-trip losslessly and PowerShell's CLIXML progress records no longer leak onto stderr; stdout/stderr are decoded as UTF-8. Commands sent to cmd.exe keep the command text verbatim after `/d /s /c ` because cmd.exe does not understand .NET's argument quoting. ``BashShellArgsFormat`` now documents and implements a simple contract: its output is split on whitespace with single/double quote grouping and **no escape processing**. Sub-agents started through the sub-agent tools also inherit the parent's `BashShell`, `BashShellPath` and `BashShellArgsFormat`.
- **Non-streaming context-overflow retry** — `ExecuteAsync` now mirrors the streaming path: when the provider rejects the request as too large, the session is force-compacted and the request retried once before the error surfaces.
- **Context-size measurement for streaming calls** — `LastKnownContextTokens` now uses the largest single input token count reported in the call instead of the sum of all usage updates, so providers that re-report cumulative usage snapshots no longer inflate the context estimate (which triggered premature and repeated compaction). Token accounting (`TokenUsage.InputTokens`, `session.InputTokensUsed`) still sums per-call usage as before.

### Changed

- **CLI `/config save` folder prompt** — a missing `~/.sharpcoder` folder now gets a single `Console.ReadKey` on the same line as the question instead of a `ReadLine` requiring Enter. `y`/`Y` accepts, every other key and EOF keep the default no, and the accepted/denied answer is echoed on the same line. Non-interactive/redirected runs still fail with an actionable message before drawing a prompt.
- **CLI REPL input highlight** — interactive ANSI terminals now give each REPL input row a subdued dark-navy background (24-bit navy on true-colour terminals, 256-colour navy otherwise), a bright-green prompt glyph, and bright-white typed text. The style is reset as soon as `Console.ReadLine` returns and on shutdown, so following output is unaffected. Raw/redirected, non-interactive, non-ANSI, and no-color consoles keep the existing plain prompt.
- **Dependency refresh to latest stable** — `dotnet package update --project SharpCoder.slnx` upgraded `Microsoft.Extensions.AI`, `Microsoft.Extensions.AI.OpenAI` and `Microsoft.Extensions.Http.Resilience` to `11.0.1`; `Microsoft.NET.Test.Sdk` and `Microsoft.Testing.Extensions.CodeCoverage` to `18.12.0`; `xunit.runner.visualstudio` to `4.0.1`; `xunit.v3` to `4.0.3`. `Markdig 1.6.0`, `OllamaSharp 5.5.2`, `Spectre.Console 0.57.2` and `Spectre.Console.Testing 0.57.2` were already current. The redundant `Microsoft.Extensions.Logging.Abstractions` `PackageReference`/`PackageVersion` was removed because .NET 11 supplies it (fixes `NU1510` without suppression).
- **CLI tool-authorization prompt** — the first guarded call now renders a rounded cyan panel instead of a yellow rule. Its header shows the friendly tool label (e.g. `Bash`) plus the actual tool name, and arguments appear inside a literal triple-backtick fenced block: `bash` commands get simple shell syntax highlighting (commands, flags, quoted strings, variables and operators), while other arguments stay escaped and verbatim. Bounded argument/key display, fail-closed answers, and status pausing are unchanged.
- **`ProcessTreeTerminator` simplified for .NET 11** — the default implementation now calls `Process.Kill(entireProcessTree: true)` directly; the injectable `IProcessTreeTerminator` seam remains so lifecycle tests can simulate an unsupported or throwing capability. The obsolete reflection probe and its `netstandard2.1` comment are gone.

- **OllamaSharp updated to 5.5.2** — the latest stable release includes the `TextReasoningContent` replay fix, which preserves reasoning content on subsequent Ollama chat requests and avoids unnecessary KV-cache rollback. It still omits `prompt_eval_cached_count`, so the provider's cached-token bridge remains enabled by default.
- **CLI streaming renderer separated into injectable ports** — the CLI now supplies a per-turn status heartbeat from `Program.Main` instead of constructing a `PeriodicTimer` inside `ConsoleUi.RenderStreamAsync`, and the per-update rendering rules live in a synchronous `StreamingUpdateDispatcher`. The CLI-local tool-confirmation prompt is async from its key-read port through `ToolAuthorizationPolicy` to `AgentOptions.AuthorizeTool`, so a pending human answer does not occupy a thread. CLI tests now use fake clocks, explicit heartbeat ticks, and `TaskCompletionSource`-driven prompts; the composed renderer is covered by explicitly labelled component tests. Production spinner cadence, raw stdout purity, prompt pause/resume, cursor visibility, tool rendering, and fail-closed authorization are unchanged.
- **CLI in-flight Bash preview** — compact, interactive `execute_bash_command` calls now reserve exactly two transient rows shaped and colored like the completed result: a yellow spinner, cyan `Bash` label, resolved timeout and whole-second running elapsed state on the first row, and the dimmed, clipped command on the second. The shared 80 ms heartbeat repaints those rows in place; completion clears them and writes the existing two permanent result lines, including exit code or timed-out state. A shared formatter keeps transient and final layouts aligned at the terminal margin, with ANSI colors normalized to the console color system and Spectre-style brackets in commands escaped for both output paths. On a first guarded call, the authorization prompt clears the preview; answering `y` or `a` immediately restores the same styled two-row display while heartbeats remain paused during the prompt. Raw/redirected stdout stays byte-pure, verbose mode and other tools keep their existing behavior, and narrow/non-ANSI consoles fall back to one bounded status line. Regression tests cover row reservation, in-place repaint, replacement, first-call `y`/`a` authorization resumption, prompt/cancellation clearing, explicit/default timeouts, width, and stream ordering.
- **CLI in-flight tool spinner cadence** — the bounded tool spinner now starts immediately and repaints at the same 80 ms interval as the `thinking…` spinner, driven by the shared streaming heartbeat. Each frame stays on one terminal row, raw stdout stays byte-pure, and non-interactive consoles still receive only one bounded start notice per tool call; generation and compaction elapsed counters keep their one-second refresh. A deterministic test asserts the shared cadence and eleven transient frames without line breaks.

### Fixed

- **`/config save` folder-creation prompt** — the literal `[y/N]` answer hint was passed to Spectre.Console as a markup tag, so saving to a missing `~/.sharpcoder` folder failed with `Could not find color or style 'y/N'`. The hint and directory are now markup-escaped, and a recorded-console regression test renders the prompt.
- **CLI REPL input highlight no longer bleeds onto the next row** — Enter was echoed while the navy background was still active, so terminals with background-colour erase could prefill the newly created line with navy. `EndReplInput` now resets the SGR state, erases that row from the cursor to its end with the default background, and writes one explicit blank line before subsequent output. The completed input line stays highlighted, while the separator and following output use the terminal's normal background. EOF and exceptions restore the style without adding a separator; shutdown restoration still resets only the style, so a partially typed line is not erased. Raw/redirected, non-interactive, non-ANSI, and no-color hosts are unchanged.
- **Streaming agent could stop after mid-loop compaction** — the manual streaming tool loop compacted its live message list between provider rounds, and the retained tail could summarize away the active user message. The next request then contained only a system prompt, a summary and tool messages, so providers had no task to continue and could return an empty final response or reject the malformed conversation. The active user message (including image/PDF attachments) is now preserved after the summary during in-loop compaction; the live request and session history remain synchronized, and the `OnCompacted` message count includes the restored turn. Regression tests cover retained tool-call/result pairs, compaction of the entire tail, stateless sessions, and multimodal user messages.
- **CLI test host could hang near the end of a parallel run** — three authorization regressions held a synchronous `IToolConfirmationPrompter.Ask` call open while awaiting the answer, which could starve xUnit v3's bounded worker pool and leave the test host alive after `dotnet test` exited. Those tests now await asynchronous answers explicitly; `BlockingPromptTestHelpers` and the `LongRunning` thread workaround are gone. Repeated full CLI test runs exit cleanly without hung-test runner configuration.
- **CLI thinking spinner did not cover long provider/background waits** — the old pre-token spinner was a one-shot animation that stopped at the first streaming update and never re-armed, so a long provider request, tool round, or compaction retry could leave the terminal idle with no indication that the agent was still working. The spinner now lives in the shared, lock-protected turn-status channel: it appears after two seconds of inactivity, keeps animating through background waits, re-arms after tool rounds and newly rendered output, and is erased before new model text, tool status, widgets, final markdown, or prompts. Active in-flight tool and compaction indicators take priority; raw/redirected stdout remains unchanged. Deterministic regression tests cover the two-second delay, one-line repainting, clearing before new output, suppression during tool calls, and reappearance while awaiting the next provider request after a tool round.
- **CLI two-row Bash status was not shown on PTY-backed hosts** — the capability check required `IAnsiConsole.Profile.Out.IsTerminal`, which can be false when a terminal-attached CLI is hosted with redirected global stdout. The two-row preview therefore silently fell back to the old one-line spinner even though the injected console supported interactive ANSI cursor control. Eligibility now uses that console's `Interactive` and `Ansi` capabilities; raw/piped output remains excluded by the independent transient-output gate. Regression tests now use a realistic interactive console profile instead of a production-only override.
- **CLI in-flight tool status interfered with tool authorization prompts** — the transient spinner and heartbeat kept repainting the terminal while the confirmation prompt was waiting for a key, so the status line could overlap the prompt. The prompt now asks the shared UI channel to clear its transient line and pause all status/generation repaints until the answer is returned; nested pauses and later status are preserved. Regression tests cover an open prompt during a slow tool call, heartbeat silence, prompt/UI wiring, and resumption.
- **CLI repeated in-flight tool spinner lines** — a long `execute_bash_command` label could exceed one terminal row, so each carriage-return repaint wrapped and looked like a fresh line; on a non-interactive/recording console the heartbeat also wrote a permanent Spectre line for every spinner frame. Tool status labels are now bounded to a single row, transient repaints use raw carriage returns at the shared spinner interval, and consoles without cursor painting receive at most one bounded start notice per tool call on the diagnostic channel. Raw stdout stays plain model text. Regression tests cover 20 heartbeats, a 300-character command, one-line frame width, and absence of repeated notices/LFs.
- **CLI could appear frozen for minutes without showing what it was doing** — the generation counter was silent in the injected-console harness because terminal detection checked the process's global `Console.IsOutputRedirected` instead of the injected console, and status only refreshed when the agent emitted a streaming update. Multi-minute tool executions and LLM waits therefore showed nothing until a completed tool widget or final markdown block. Status detection now trusts the injected console's capabilities, the shared 80 ms heartbeat repaints elapsed time during input stalls, and every `ToolCallStarted` immediately shows a transient `🔧 tool: subject · Ns` line in interactive/compact mode with the thinking-speed spinner. Heartbeat updates write through the same lock-protected output channel, emit no linefeeds, and never change raw stdout; piped output gets a single bounded tool notice on stderr. In-flight tool status is covered by a slow-tool regression test.
- **Lossy shallow compaction instead of a durable summary** — threshold-triggered compaction first replaced old tool results with one-line stubs whenever that merely dipped below the 80% threshold, then skipped the summary. A few turns later the context crossed the threshold again, so the tool data was already gone and another compaction ran. `EnableToolResultElision` now defaults to `false`, and even when explicitly enabled it short-circuits summarization only when elision leaves a full context-half of headroom (≤ half the compaction threshold). Threshold compaction therefore produces a `CONTEXT SUMMARY` by default; opt-in elision remains available for hosts that want it. Added a shallow-headroom regression test and updated elision/default tests.
- **Restarting a saved session invalidated provider prefix caching** — the CLI environment digest put a second-resolution `Date/time (UTC)` into `CustomInstructions`, which becomes part of every system prompt. A restart changed that prefix even when nothing else had changed, causing a cache miss before the restored conversation. The timestamp is removed; the digest retains OS/runtime/SDK/workspace/git/capability data and still advises re-checking mutable state with a tool. A regression test builds the system prompt from two factories more than a second apart and asserts byte equality.
- **CLI spinner and streaming status flooded the terminal** — the new transient output used Spectre's line-oriented `IAnsiConsole.Write(string)`, which converts the leading carriage return of each frame into a newline. Repeated spinner frames and `generating N chars` refreshes therefore printed a page of status lines instead of repainting one line. Transient frames and their clear sequence now write literal carriage returns through the injected console's underlying writer without any line terminator; the following normal output owns the next newline, while ordinary notices and final markdown remain on Spectre's normal rendering path. Regression tests assert repeated updates emit no LF bytes.
- **Ultra-compact, culture-invariant tool durations** — the hand-rolled `ToolDisplayFormatters.Duration`/`Timeout` helpers now emit the shortest possible form: no spaces, no zero-padding, and zero-valued units omitted (`1m` instead of `1 m 00 s`, `25h` instead of `25 h 00 m`, `1h5m`, `2m3s`, `1.4s`, `820ms`). All output uses `InvariantCulture`, so a locale with comma decimal/grouping separators can no longer change the fixed-width CLI lines. Unit selection is derived from a single rounded value, fixing boundary bleed where `999.6 ms` rendered as `1,000 ms` and `59.96 s` as `60.0 s`; near-boundary values now round into the next unit (`59.999s → 1m`). A dedicated theory-driven test suite covers sub-second, seconds, minutes, hours, negative/zero inputs, both culture variants, and the minute/hour transitions. README examples and the two renderer tests were updated to the new format.
- **Fatal stack overflow when rendering degenerate markdown** — `MarkdownRenderer.AppendInline` ↔ `AppendInlines` and `AppendPlain` recursed without a bound over Markdig's inline tree. A model response containing a long run of emphasis characters (e.g. thousands of `*`) produced a deeply nested tree and exhausted the stack; because the runtime cannot catch `StackOverflowException`, the whole CLI process aborted (`EEPolicy::HandleFatalStackOverflow`, ~700 repeated frames, exit 134). Both inline walkers and `RenderBlock`'s block-level recursion now stop at a depth of 32, so pathological input renders a truncated/empty segment instead of killing the process. Markdig's own deep block-nesting guard now surfaces as an ordinary, catchable `ArgumentException`. Regression tests cover 5,000-character emphasis and bracket runs plus 200-level quote nesting.
- **Non-atomic CLI session saves** — `--save` wrote directly to the destination with `File.WriteAllTextAsync`, so a Ctrl+C, crash or power loss mid-write could leave a truncated session JSON that can no longer be loaded (the failure mode behind lost session transcripts). The CLI now saves to a uniquely named sibling temp file and replaces the destination with a single `File.Move(overwrite: true)`, so readers always see either the previous complete session or the complete new one; leftover temp files are cleaned up on failure. Both the per-turn autosave and the Ctrl+C save path use it. The library's `AgentSession.SaveAsync` is unchanged.
- **CLI startup errors lacked actionable hints** — provider/shell construction failures surfaced as a bare exception message. The CLI now adds a `hint:` line naming the missing credential (`OLLAMA_API_KEY`, `GH_TOKEN`/`GITHUB_TOKEN`), suggesting `--shell auto` for unresolvable shells, or pointing at `--model`/`LLM_PROVIDER`/`--workdir` as appropriate. Unknown errors still show only the original message.
- **CLI duplicated the compaction threshold** — `ConsoleUi.Configuration` and `ConsoleUi.ShowSessionStats` hard-coded `0.8` when computing the "~compacts at" figure, so a future change to `AgentOptions.CompactionThreshold` would make the UI lie. Both now use the library's default (and `AgentFactory` passes the effective value), with tests proving a supplied threshold is honoured.
- **CLI per-turn autosaves were noisy** — `--save` printed `session saved to …` after every REPL turn. Autosaves are now silent; an explicit `/save` still reports the path.
- **CLI tool-confirmation prompt printed literal Spectre markup** — the interactive authorization prompt wrote its argument description and answer lines with `IAnsiConsole.WriteLine`, so the human saw raw tags such as `[dim]filePath:[/]` and `[green]allowed[/]` instead of styled text. These lines are now emitted with `MarkupLine` (one line at a time, so multi-line argument values keep their layout), while argument values are still `Markup.Escape`d and therefore cannot inject markup of their own. The injectable key-read seam is now asynchronous, so rendering and fail-closed behavior can be tested without blocking on stdin.
- **CLI tool-call lines appeared before the prose that preceded them** — with structured tool updates enabled, `StreamingMarkdownWriter` buffers assistant prose until a complete markdown block finishes, while `StructuredToolCallRenderer` writes immediately; a tool call therefore jumped ahead of the reasoning that led to it. `StreamingMarkdownWriter.FlushPending()` now drains buffered prose before every `ToolCallStarted`, `ToolCallCompleted` and `RoundProgress` widget, restoring stream order. In `--markdown full` mode this necessarily flushes the turn's prose early at each tool boundary, which is required to keep prose and tool lines interleaved correctly.
- **`--markdown raw` tool-narration leakage** — tool-call annotations were written verbatim into redirected output, contradicting the documented "plain text" behaviour. With structured updates enabled the CLI now drops the legacy narration deltas and keeps annotations off stdout in raw mode.
- **Changelog boilerplate link** — restored the Keep-a-Changelog URL on line 5, which had a shell-selection sentence accidentally spliced into it.
- **CLI `--shell` help accuracy** — the help text now says `auto` falls back to `/bin/sh` on Unix when bash is not on PATH, matching `ShellPreference` and the resolved-shell display (rather than claiming `/bin/bash` unconditionally).

### Changed

- **Shared token estimator** — `AgentSession.EstimatedContextTokens` and the compactor's internal estimates now share one implementation (`UsageEstimator.EstimateMessagesTokens`), which also counts reasoning content and image/PDF attachments and is used for mid-loop compaction decisions.
- **Tail retention is now token-budgeted.** `AgentOptions.CompactionRetainRecent` changed meaning: it is now only a *floor* on the number of recent messages kept verbatim (default lowered from 10 to **2**); the actual tail is sized by the new `AgentOptions.CompactionRetainTokens` budget (default **16,000** tokens, capped at half the compaction threshold) — the newest messages that fit are kept, never splitting a tool-call/result group. Previously the tail was a fixed 10 messages regardless of size, which retained far more than the compaction threshold on small contexts and caused compaction to reclaim almost nothing.
- **Two-stage compaction with opt-in tool-result elision.** Set `EnableToolResultElision = true` (default: `false`) to replace large tool-result bodies (and image/PDF attachments) in the compacted range with one-line stubs naming the tool, a truncated argument hint and the original size (`[tool result elided: read_file(path=spec.txt) - 6,915 chars - re-run the tool to see the contents]`); call ids are preserved so pairing stays valid. Elision skips the summarization call only when it leaves at least half the context window free (≤ half the compaction threshold); otherwise the history is summarized as before. `CompactionResult.TokensElided` reports how many tokens the elision reclaimed (0 when a summary was produced).

## [0.24.0] — 2026-11-29

### Added

- **Ollama web tools in `SharpCoder.Providers.Web`** — `OllamaWebClient` provides typed `SearchAsync` and `FetchAsync` calls with `WebToolResult<T>` success/failure outcomes classified by `WebToolErrorKind`. Hosts supply the HTTPS `BaseUri`, `HttpClient`, and per-call `CredentialAccessor`; bearer credentials are attached to each request using RFC 6750 syntax and are not read from ambient configuration. Successful raw DTOs are host-only. The transport caps bytes it reads and retains, and applies a monotonic library deadline across send and response-body reads while preserving caller-cancellation precedence.
- **Model-facing `web_search` and `web_fetch` tools** — `OllamaWebTools` exposes its two tools through `Tools` and requires a host-supplied `OutputTransform` to transform selected successful result fields and ordinary typed error messages. Transformed ordinary error text is host-controlled and need not remain fixed. Transform-failure, blank-transform, and unexpected-invocation fallbacks are safe fixed strings returned without passing through `OutputTransform`; output is bounded by logical lines and UTF-8 bytes. Queries and fetch URLs are sent to the configured backend before output transformation, so hosts remain responsible for backend/input authorization, egress and redirect policy, TLS validation, logging, redaction, prompt-injection handling, and any general `AgentOptions.AuthorizeTool` policy.

## [0.23.1] — 2026-11-24

### Fixed

- **Copilot explicit provider error finish reason** — For a successful, non-SSE Copilot chat-completions response containing valid JSON, if any choice explicitly reports `finish_reason: "error"`, SharpCoder raises a safe, retryable provider failure beneath the existing HTTP resilience handler, before the OpenAI SDK can raise “Unknown ChatFinishReason.” The error is not rewritten as `stop` or treated as a successful completion. Ordinary `stop` and `tool_calls` responses and choice merging are unchanged. Successful responses declared as `text/event-stream` pass through without body inspection or buffering. Regression tests cover transient recovery and persistent failure.

## [0.23.0] — 2026-11-07

### Added

- **Host tool authorization** — `AgentOptions.AuthorizeTool` (`Func<ToolAuthorizationContext, CancellationToken, Task<ToolAuthorizationDecision>>?`) and `AgentOptions.ToolAuthorizationCorrelationId` (`string?`) are captured together once when a `CodingAgent` is constructed and remain fixed for its lifetime, including accepted sub-agent children. Later `AgentOptions` mutations affect only agents constructed afterwards. `ToolAuthorizationContext` exposes `ToolName`, `CorrelationId` and a read-only, defensively copied `Arguments` snapshot. `ToolAuthorizationDecision.Allow` permits a call; `Deny(reason)` refuses it with the host-approved reason visible to the model. A denial, callback fault or null decision fails closed before tool side effects; callback-fault details are sanitized and never model-visible on both the manual-streaming and `FunctionInvokingChatClient` paths. Caller cancellation propagates. Every locally invokable tool is guarded: built-in bash, file-operation and skills tools, custom `AIFunction` tools, and all four sub-agent tools. When authorization is enabled, non-`AIFunction` custom tools fail closed at `BuildChatOptions`. With no callback configured, the tool surface and behavior remain byte-identical to previous versions.

### Fixed

- **Delegating-constructor validation regression** — `ToolAuthorizationCapture.Capture` is null-safe, so its null guard no longer shadows `SubAgentManager`'s own `parentOptions` validation; the correct `ParamName` and validation order are restored.

## [0.22.1] — 2026-10-04

### Changed

- **Consumer-facing library dependencies:** `Microsoft.Extensions.AI` 10.9.0 → 10.10.0; `Microsoft.Extensions.AI.OpenAI` 10.9.0 → 10.10.0; `Microsoft.Extensions.Http.Resilience` 10.9.0 → 10.10.0; `Microsoft.Extensions.Logging.Abstractions` 10.0.11 → 10.0.12; `OllamaSharp` 5.4.30 → 5.5.0.
- **Test dependencies:** replaced `coverlet.collector` 10.0.1 with `Microsoft.Testing.Extensions.CodeCoverage` 18.11.2; `Microsoft.NET.Test.Sdk` 18.9.0 → 18.10.1; `xunit.runner.visualstudio` 3.1.5 → 4.0.0; `xunit.v3` 3.2.2 → 4.0.1.
- Tests now run in Microsoft.Testing.Platform (MTP) mode, enabled by the repository `global.json`.

### Fixed

- **Bash output cap** — Each of stdout and stderr is capped independently at about 50,000 characters in completed and interrupted (timeout/error) transcripts. Oversized streams keep the head and tail with one explicit marker line between them stating the omitted character count, the stream's total character and line counts, and advising you to redirect output to a file and read it with `grep`, `tail`/`head`, or `read_file` with `offset`/`limit`. This prevents oversized tool output from flooding the agent's conversation and breaking sessions, as happened when build/test logs of several megabytes were returned whole. Output headers, the exit-code line, and cleanup diagnostics are never cut.

## [0.22.0] — 2026-09-30

### Added

- **Per-call usage accounting** — Added `TokenUsage`, `UsageSource` (`Agent`, `Compaction`, `SubAgent`, `SubAgentCompaction`), `UsageEntry`, `UsageSummary` and `UsageEvent`. `TokenUsage` sums input, output, cached-input and reasoning tokens, counts calls, and tracks `CachedInputReportedCalls` and `ReasoningReportedCalls`. `AgentResult.TokenUsage` is a detached snapshot for `Success`, `MaxStepsReached` and `Error` results. `AgentSession.Usage` accumulates calls, is persisted by `SaveAsync`/`LoadAsync` (older session files load with an empty summary), and resets on `Fork()`. `AgentOptions.OnUsage` runs once as each recorded model call ends, including failed calls and early-disposed streams; it can run concurrently or after `ExecuteAsync` returns, so handlers must be thread-safe. Handler exceptions are caught and logged without affecting the run.
- **Sub-agent usage forwarding** — Every sub-agent model call is forwarded live to the parent accounting as `SubAgent` with `UsageEvent.SubAgentId`, and recorded in the parent session even after the parent execution returns; `SubAgentInfo.Usage` exposes the sub-agent's running totals. `SubAgentCompaction` is a supported forwarding classification, but sub-agent executions are currently stateless and do not compact.
- **Estimated token breakdown** — `TokenUsage.Estimated` (`EstimatedTokenBreakdown`) provides estimates for input categories (system prompt, tool definitions, user text, assistant text, tool calls, tool results, reasoning and images) and output categories (text, tool calls and reasoning). Estimates are scaled to provider-reported totals for calls that contributed an estimate; category sums therefore cover only those calls, not necessarily every recorded call. `InputEstimatedCalls` and `OutputEstimatedCalls` indicate coverage. When a provider reports reasoning tokens, that count is used for `OutputReasoning`, capped at the call's output-token count.
- **XML documentation** — Both packages ship XML documentation files for IntelliSense; public members are documented, including parameters, returns and exception timing at the main entry points.

### Fixed

- **Token under-count** — Streaming and tool-calling executions previously counted only the last round's usage. `AgentSession.InputTokensUsed`/`OutputTokensUsed` now sum every recorded call, including compaction calls. `SubAgentInfo.InputTokens`/`OutputTokens` and the `input_tokens`/`output_tokens` returned by `await_sub_agents` now sum all calls made by that sub-agent. Reported totals will be higher than in 0.21.x for the same workload.
- **Documentation accuracy** — README Ollama samples now use OllamaSharp's `OllamaApiClient`; compaction-cancellation XML docs describe the cancellation guarantee accurately.

### Changed

- **Compaction cancellation** — If a summarization call throws `OperationCanceledException` while the caller's token is cancelled, both `CompactIfNeededAsync` overloads, `CompactOldestPercentAsync` and `ForceCompactAsync` rethrow it rather than returning `false`. In that case, conversation history and `LastKnownContextTokens` remain unchanged, `OnCompacted` is not invoked, and the attempted summary call remains recorded in usage accounting. Chunked summarization stops without attempting further chunks or substituting fallback text after such a cancellation. There is no up-front cancellation check, so no-op paths (for example, auto-compaction disabled or too few messages) may still return `false` with a cancelled token. For client-originated cancellation/timeout failures while the caller's token is not cancelled, single-call summarization paths log and return `false`; automatic chunked paths log and substitute fallback text, while chunked `CompactOldestPercentAsync`/`ForceCompactAsync` return `false` without logging or fallback text.

### Compatibility

- `AgentResult.Usage` (`UsageDetails`) remains the provider/framework usage returned for the final response; on `FunctionInvokingChatClient` paths it may aggregate that request's internal round trips. It excludes compaction and sub-agent calls and is not a consistent per-execution total. Use `AgentResult.TokenUsage` for SharpCoder's consistent per-call totals across sources.

## [0.21.1] — 2026-09-26

### Fixed

- Outbound tool-call names are sanitized before model requests, preventing invalid names in live or persisted conversation history from causing provider HTTP 400 errors while preserving the original names in session history and for tool dispatch.

## [0.21.0] — 2026-09-24

### Added

- Copilot endpoint discovery: provider requests are routed to the per-account API endpoint GitHub advertises (`endpoints.api` from `GET https://api.github.com/copilot_internal/user`), instead of always using the hardcoded `https://api.githubcopilot.com`.
- Trust rule: a discovered endpoint is accepted only if it is an absolute HTTPS URI with no userinfo, the default port, and host exactly `githubcopilot.com` or ending in `.githubcopilot.com` (case-insensitive), normalized to scheme+authority only. Anything else quietly falls back to the default host.
- Quiet fallback on any failure: non-2xx responses, timeouts (~5 seconds, no retries), network errors, invalid JSON, missing or non-string fields, and untrusted URIs all fall back to the default endpoint.
- Caching semantics: one cached entry keyed by a SHA-256 hash of the token (the raw token is never stored or logged); the fallback result is cached too; no time-based expiry (a process restart or token change refreshes the lookup); concurrent callers with the same token share a single in-flight lookup.
- New public API on `ChatClientFactory`: `GetCopilotApiEndpointAsync(string token, CancellationToken)` and `DefaultCopilotApiEndpoint`.
- GitHub Enterprise (`*.ghe.com`) is not supported.

### Fixed

- SharpCoder.Providers package now includes a package README.

## [0.20.2] — 2026-09-24

### Fixed

- Copilot provider requests now send `Copilot-Integration-Id: copilot-developer-cli` on every request and every retry attempt.
- Without the header, the GitHub Copilot API treats requests as third-party-app traffic: fine-grained PATs are rejected with 400 ("Personal Access Tokens are not supported for this endpoint") and custom GitHub OAuth app tokens receive a reduced model catalog.

## [0.20.1] — 2026-09-10 UTC

### Fixed

- **Bash-command lifecycle and diagnostics** — Valid calls cancelled before launch do not start a process. Caller cancellation propagates as `OperationCanceledException` rather than a timeout, with no timeout transcript returned. The command deadline covers both root-process exit and redirected-output draining; managed cleanup waits are bounded by five seconds. Native process-tree termination is attempted while the root remains alive, with explicit degraded-cleanup reporting when descendants have escaped ancestry. Actual exit status is reported, including silent nonzero exits, and available completed output is returned alongside incomplete-capture diagnostics when capture does not finish.

## [0.20.0] — 2026-09-09

### Added

- **Per-invocation bash timeout** — `execute_bash_command` accepts an optional `timeout_ms` positive integer in milliseconds. When omitted or `null`, the instance-configured default applies (normally 120000 ms); nonpositive values are rejected before process launch, and each invocation starts a fresh shell process. The original C# caller signature remains as a forwarding entry point, so existing direct callers are unaffected.
- **Complete sub-agent result retention** — Successful sub-agent final response text is stored verbatim as `Summary` and preserved through the `await_sub_agents` and `get_sub_agent_status` handoff and `SubAgentChanged` event snapshots.

### Breaking / Removed

- **`SubAgentOptions.MaxSummaryChars` removed** — The public property and its plumbing were deleted with no replacement or compatibility alias. Migration: remove property assignments and dependent assertions, rebuild consuming applications against the updated packages, and keep `SharpCoder` and `SharpCoder.Providers` versions aligned where used together.

## [0.19.1] — 2026-09-05

### Fixed

- **gpt-6 family Responses routing** — `ChatClientFactory.RequiresResponsesEndpoint` now classifies the `gpt-6` prefix for the Responses endpoint (the same family rule as `gpt-5`, `o3`, and `o4`), fixing the `HTTP 400: unsupported_api_for_model` error when selecting gpt-6 models (e.g. `gpt-6-astra`) through the Copilot provider: the model fell through to the `/chat/completions` endpoint, which the gpt-6 family does not support. The classification also gains its first direct test coverage: the gpt-6 family (with case-insensitivity), the legacy families' pinned truth, and the prefix boundary (a `gpt-6` prefix match is the intended family rule — `gpt-60` and any future `gpt-6*` variant route to Responses, like `gpt-5` matching `gpt-5.4-premium`). (`fix-gpt6-responses-routing`)

## [0.19.0] — 2026-09-01

### Fixed

- **Per-conversation state isolation in `CopilotResponsesHandler`** — the shared instance-level `_baseInput`/`_turnHistory` fields (which caused cross-conversation state bleed and an unsynchronized race when one client serves multiple concurrent conversations, such as the parent agent plus sub-agents) are replaced by a response-ID-keyed store with deep-cloned snapshots (branching independence, no aliasing), a bounded 50-entry FIFO with eviction-aware degradation, and a lock held only for bookkeeping and cloning — never during I/O. Fresh-vs-continuation staging stores the request input exactly once; non-array inputs normalize statelessly; missing/evicted/invalid ids degrade gracefully (a fresh base, the id stripped); responses without a valid id commit no entry. The retry-safe per-request staging is preserved. This resolves the cross-conversation state isolation issue in the Copilot Responses handler. (`sharpcoder-fix-responses-handler-state`)

### Added

- **The streaming tee** — `TeeStreamContent` plus an internal tee stream wrap successful SSE responses' content with a byte-exact, chunk-lazy passthrough across all read paths (`ReadAsStream`, `ReadAsStreamAsync`, `CreateContentReadStream`, `SerializeToStreamAsync`), full header preservation, lazy stream acquisition, enumerated disposal/post-disposal contracts (the tee content disposes the original exactly once; the tee stream never disposes the wrapped stream; idempotent repeats are safe), and an `OnChunk` per-chunk observer seam with observer-exception containment. (`sharpcoder-streaming-conversation-ids`)
- **Streaming conversation ids, SSE parser, and output amendment** — real per-response ids are extracted from the SSE `response.created` event (first-event-decides; no fallback key — an invalid first id permanently means no entry), parsed by a bounded incremental SSE parser (LF/CRLF line endings, multi-line `data:` concatenation, UTF-8 chunk-boundary safety, an 8 KB malformed-line discard policy, exact 64 KB/2 MB cap accounting with inclusive-boundary rules). Output extraction listens only to `response.output_item.done` events (the `response.completed` terminal marker — no duplication), and a generation-safe batch amendment applies buffered items once. Racing-follow-up and truncation degradations are documented. The `"streaming-legacy"` shared slot is REMOVED — streaming conversations are fully isolated, matching the non-streaming path. (`sharpcoder-streaming-parser-amendment`)

### Changed

- **Test skill recipe** — the coverage collector is no longer part of the default test command (opt-in only, with the known-collector-failure caveat: never gate on a single coverage run); a targeted-subset `--filter` section documents the pre-commit self-check; the `copilot-instructions.md` examples are aligned. (`sharpcoder-fast-test-skill`)

## [0.18.1] — 2026-08-31

### Changed

- **Resilience pipeline timeout doubled** — the HTTP resilience pipeline timeout in `ChatClientFactory.CreateResilientHandler` (`SharpCoder.Providers`) is doubled from 10 minutes to 20 minutes, so long-running streaming LLM calls are no longer aborted by the resilience pipeline at the previous 10-minute boundary. `NetworkTimeout` (30 minutes), the resilience retry parameters, and the sub-agent timeouts (10/30 minutes) are unchanged.

## [0.18.0] — 2026-08-25

### Added

- **`SharpCoder.Providers` token availability API** — `ChatClientFactory.IsTokenAvailable()` reports whether a non-whitespace Copilot token is available, using the exact same precedence as the Copilot client factory (stored OAuth token → `GH_TOKEN` → `GITHUB_TOKEN`, whitespace treated as absent at every level). This lets hosts gate Copilot-dependent startup on token availability without duplicating the factory's selection logic.
- **First-non-whitespace token selection** — the Copilot and GitHub Models branches of `ChatClientFactory.Create` now treat whitespace token values as absent: a whitespace stored token, `GH_TOKEN`, or `GITHUB_TOKEN` no longer suppresses a later valid value. The Copilot branch's selection is shared with `IsTokenAvailable` via the internal `ResolveCopilotToken()` resolver; the GitHub Models branch resolves env-only via the internal `ResolveGitHubEnvToken()`.

## [0.17.0] — 2026-08-20

### Added

- **`SharpCoder.Providers`** — extracted model-provider library (IChatClient factories for GitHub Copilot, GitHub Models and Ollama, with resilience, reasoning-effort mapping and opt-in diagnostics). Published as a separate NuGet package.
- **Central `Directory.Build.props`** — shared `<VersionPrefix>` at the repo root; individual csproj files no longer carry their own version.

### Removed

- **`SharpCoder.CliAgent`** — the example CLI project has been removed.

## [0.16.1] — 2026-08-15

### Changed

- Updated NuGet dependencies to latest stable versions (Microsoft.Extensions.AI, Microsoft.Extensions.Logging, OllamaSharp, and others).

## [0.16.0]

### Added

- **Sub-agent additional images root** — `SubAgentOptions` gains an `AdditionalImagesRoot` property (nullable `string?`). When set to a non-empty absolute path to an existing directory, sub-agent `image_paths` may resolve within it IN ADDITION to the parent agent's working-directory root — useful for volatile/temporary attachments (e.g., a Composer chat upload) without touching the repo. The value is validated at `SubAgentManager` construction (non-null requires a non-empty absolute path to an existing directory; whitespace/relative/nonexistent/file-not-directory → `ArgumentException`; `null` = not configured). It is canonicalized and snapshotted — post-construction mutation of the options does not widen the accepted roots. Two-root resolution: absolute paths inside either root are accepted; relative paths probe the primary root first, then the additional root (primary wins on collision); `../` escapes from either root are rejected. Count/size limits and no-config behavior are unchanged.

## [0.15.1]

### Added

- **Informational sub-agent vision flag** — `SubAgentModelInfo` gains a `SupportsVision` property (`bool`, default `false`). A new binary-compatible 4-parameter constructor overload `SubAgentModelInfo(string id, string? description, int? contextWindow, bool supportsVision)` is provided; the existing 3-parameter constructor `SubAgentModelInfo(string id, string? description = null, int? contextWindow = null)` is unchanged, so existing callers and compiled binaries continue to work. The `list_sub_agent_models` tool now emits a `supports_vision` field (`true` or `false`) for every catalog model, letting hosts mark which sub-agent models are vision-capable (for example when using `image_paths` for image/PDF tasks). This flag is informational only — SharpCoder does not reject visual inputs when a model's `supports_vision` is `false`.

## [0.15.0]

### Added

- **Vision/image support** — `CodingAgent` gains image-capable `ExecuteAsync` and `ExecuteStreamingAsync` overloads accepting `IReadOnlyList<ImageAttachment>?`. The user message is sent as `TextContent` plus one `DataContent` per image. New public `ImageAttachment` type with `Data byte[]`, `MediaType string`, and `Name string?`. Existing string-only entry points delegate to the new overload with `images: null`, so this is non-breaking.
- **Sub-agent image hand-off** — `start_sub_agent` gains an optional `image_paths` parameter (`string[]?` array of repo-relative paths). Files are resolved within the working directory via the shared `PathSafety` resolver, loaded by `ImageLoader`, and validated against count/size limits (max 8 images / 20 MiB cumulative). Media types are inferred from extension: `.png`, `.jpg`, `.jpeg`, `.gif`, `.webp`, `.pdf`. This lets a text-only parent agent delegate image or PDF analysis to a vision-capable sub-agent model. New `SubAgentRequest.Images` property carries the attachments; `SubAgentManager` deep-copies them into the immutable per-run `RunSpec` snapshot.
- **Internal infrastructure** — Shared `PathSafety` lexical path resolver (boundary-safe, platform-correct) now also used by `FileTools.glob`. New bounded `ImageLoader` with race-safe reads and work-directory containment.
- **Token accounting** — `AgentSession.EstimatedContextTokens` now adds a flat per-image estimate (`ImageTokenEstimate = 1500`) for every `DataContent` whose `MediaType` starts with `image/` or equals `application/pdf`, after the existing `chars / 4` text heuristic.

### Note

- Image attachments are NOT persisted across `AgentSession.Fork()` or `AgentSession.SaveAsync/LoadAsync`. Only text-based `ChatMessage` history is preserved; visual content must be re-supplied on each turn that needs it.

## [0.14.0]

### Added

- **Sub-agent lifecycle events** — `SubAgentManager.SubAgentChanged` and agent-level `CodingAgent.SubAgentChanged`. Fire once when a sub-agent starts (`SubAgentStatus.Running`) and once when it reaches a terminal status (`Completed`, `Failed`, `TimedOut`, or `Cancelled`). The payload is a detached `SubAgentInfo` snapshot — the manager does NOT mutate it after emission, and a FRESH instance is passed to EACH handler, so handlers can safely read it from any thread and their mutations are isolated. Handlers are invoked synchronously in registration order; a throwing handler is caught and logged without affecting other handlers or the manager. No event fires for validation failures. The agent-level event lets hosts subscribe before the first `Running` event — the manager is created lazily inside `BuildChatOptions` (invoked at the start of each `ExecuteAsync`/`ExecuteStreamingAsync` call), and `CodingAgent.SubAgentChanged` forwards to the manager's event via method-group subscription at manager creation time (`ActiveSubAgentManager` may still be null when subscribing).

## [0.13.1]

### Fixed

- **Sub-agent client leak** — `SubAgentManager` now owns and disposes `IChatClient` instances created via `SubAgentOptions.ClientFactory`, exactly once, on all code paths: after a run completes (disposal is ordered before awaiters are signalled via `Complete()`), and on every pre-run exit (validation failure, cancelled slot wait, manager disposal during slot wait, post-slot startup failure). Previously these factory-created clients were never disposed, leaking one `IChatClient` per model-selected sub-agent.
- Caller-owned clients (`DefaultClient`, or the parent agent's client when no model is specified) are NOT disposed by the manager.
- `SubAgentOptions.ClientFactory` XML doc now documents the ownership contract: clients returned by the factory are owned by `SubAgentManager` and disposed after the run; they should not be shared or reused.

## [0.13.0]

### Added

- **Sub-agents (sub-sessions)** — The main session can launch background sub-sessions via the `start_sub_agent` tool, each with an optional model, capability flags, and a specialized system prompt. The sub-agent's execution is backgrounded once a concurrency slot is acquired — the tool returns without awaiting completion, so the main session continues working or starts more sub-sessions up to `MaxConcurrentSubAgents` (default 4). When the limit is reached, the call waits for a slot to free (it never waits for sub-agent completion).
- **`await_sub_agents`** — Blocks until all (or listed) sub-sessions finish or time out, then returns their summaries plus status metadata (id, status, error, token counts) — never full sub-agent transcripts. Summaries are truncated to `MaxSummaryChars` (default 8000), keeping the main session's context clean — ideal for codebase analysis and large-text summarization.
- **`get_sub_agent_status`** — Polls progress (always returns a JSON array). **`list_sub_agent_models`** — Lets the agent discover which models the host has made available via `SubAgentOptions.AvailableModels` + `ClientFactory`.
- **Capability ceiling** — Sub-agents never exceed the parent agent's enabled capabilities: LLM-supplied `enable_bash`/`enable_file_writes` overrides are clamped by the parent's flags, snapshotted at manager creation; file operations and skills follow the manager defaults clamped the same way. Sub-agents run read-only by default (bash off, file writes off).
- **Lifecycle** — `CodingAgent` implements `IAsyncDisposable`; `DisposeAsync` cancels all running sub-agents (idempotent, safe under concurrent first use). New `CodingAgent.ActiveSubAgentManager` read-only inspection property. Cancelling an execution's `CancellationToken` does NOT cancel running sub-agents (they are owned by the manager, not the turn) — it only unblocks that turn's in-flight await/slot-wait.
- **Configuration snapshot** — The `SubAgentOptions` are defensively copied at first manager creation; later mutations have no effect.
- New `SharpCoder.SubAgents` namespace with public types: `SubAgentManager`, `SubAgentOptions`, `SubAgentRequest`, `SubAgentInfo`, `SubAgentStatus`, `SubAgentModelInfo`. New `AgentOptions.SubAgents` property to enable the feature. (`SubAgentTools` is an internal implementation detail — do NOT list it as public API.)

### Fixed

- `StreamWithToolCallsAsync` no longer swallows `OperationCanceledException` from tool calls into an error result — cancellation now propagates correctly when `ShowToolCallsInStream` is enabled.

### Note

Flat design — sub-agents cannot spawn their own sub-agents (planned for a future release).

## [0.12.1] - 2026-07-28

### Fixed

- **Tool calls lost from streaming results and session history** — The default `ExecuteStreamingAsync` path (`ShowToolCallsInStream = false`) rebuilt the `ChatResponse` from accumulated text only, discarding `FunctionCallContent`, `FunctionResultContent` and `TextReasoningContent`. Tools were still executed by `FunctionInvokingChatClient`, but `AgentResult.ToolCallCount` and `AgentSession.TotalToolCalls` always reported `0`, `AgentResult.Messages` contained no tool calls, and — most seriously — `session.MessageHistory` was left with only the user message and the final assistant text. Multi-turn sessions therefore had no memory of the tools the agent had invoked or their results. `BuildResponseFromUpdates` now uses `ToChatResponse()` to preserve the full message structure, with the round-separating display text moved to a dedicated `BuildDisplayText` helper so the final message formatting is unchanged. As a side effect, `AgentResult.Usage` now reflects usage aggregated across all tool rounds instead of only the last round. The `ShowToolCallsInStream = true` path was already correct and is unchanged.
- **Inflated `LastKnownContextTokens` from `FunctionInvokingChatClient` aggregate usage** — `CodingAgent` now uses a `UsageCapturingChatClient` wrapper to capture the final round-trip's `Usage.InputTokenCount` instead of the aggregate sum across all internal tool-call round-trips returned by `FunctionInvokingChatClient`. Previously, `session.LastKnownContextTokens` was set to the sum of all internal round-trip input tokens (e.g., 1.1M recorded vs ~186K actual context with 8 tool calls), causing `ContextCompactor` to trigger premature compaction at low real utilization (e.g., 19%), destroying conversation history that was still well within budget. The fix introduces a per-execution `UsageCapturingChatClient : DelegatingChatClient` that records the most recent round's input token count; `ExecuteAsync`, the default `ExecuteStreamingAsync` path, and `UpdateSession` all prefer this per-round value. The `ShowToolCallsInStream` path was already correct and is unchanged. Cumulative counters (`InputTokensUsed`/`OutputTokensUsed`) continue accumulating aggregate values.

## [0.12.0] - 2026-07-25

### Changed

- Version bump. Includes the `UsageCapturingChatClient` fix and NuGet package updates. Not formally released — superseded by v0.12.1.

## [0.11.0] - 2026-06-27

### Added

- **`ContextCompactor.CompactOldestPercentAsync`** — New partial compaction method that summarizes only the oldest X% of the session's token budget, leaving the newest portion verbatim. This is gentler than `ForceCompactAsync` (which compacts everything except the last `CompactionRetainRecent` messages) and produces a smaller compaction prompt. Accepts a `percent` parameter (1–95) controlling how much of the oldest content to summarize. Useful for long-running sessions where full compaction would lose too much detail.

## [0.10.0] - 2026-06-18

### Added

- **`AgentOptions.CompactionMaxTokens`** — New nullable `int?` property that specifies the compaction model's context window size. When set, enables chunked compaction: if old messages exceed this budget, they are split into token-budgeted chunks (75% of the budget), each summarized separately, and the per-chunk summaries are concatenated into one summary message. When null (default), falls back to `MaxContextTokens` and uses the existing single-call summarization path (no behavior change).

### Fixed

- **`ForceCompactAsync` exception propagation** — `ForceCompactAsync` now catches exceptions from the compaction LLM call, logs a warning, and returns `false` instead of propagating the exception to the caller. Previously, when the compaction model rejected an oversized summary prompt, the exception would crash the agent with no fallback.
- **CliAgent Ollama Cloud retries** — `examples\SharpCoder.CliAgent` now uses the existing resilient HTTP pipeline for Ollama Cloud runs while still forcing HTTP/1.1. This lets the example retry transient `503 Service Unavailable` responses from ollama.com instead of failing the run immediately.
- **CliAgent local-provider selection and retries** — `examples\SharpCoder.CliAgent` now routes non-Copilot model strings through `ChatClientFactory`, so `ollama-local/...` and `ollama-cloud/...` prefixes work as documented. Local Ollama runs also use the resilient HTTP pipeline, reducing failures against cloud-backed local models that intermittently return `503 Service Unavailable`.

## [0.9.0] - 2026-04-14

### Changed

- **Compaction code deduplication** — `ContextCompactor` now uses a single private `CompactMessageSliceAsync` core method for LLM summarization, summary building, and message list reconstruction. This consolidates logic that was previously duplicated across `CompactIfNeededAsync`, `ForceCompactAsync`, and the mid-loop `CompactIfNeededAsync` overload.

### Fixed

- **System message preservation** — `ContextCompactor` now preserves all consecutive leading `ChatRole.System` messages at the start of `session.MessageHistory` during both automatic (`CompactIfNeededAsync`) and force compaction (`ForceCompactAsync`). Callers no longer need to re-add the system prompt after compaction.

## [0.8.1] - 2026-04-13

### Changed

- Updated `Microsoft.Extensions.AI` NuGet package to `10.5.0`
- Updated `Microsoft.Extensions.Logging.Abstractions` NuGet package to `10.0.6`
- Updated `Microsoft.Extensions.AI.OpenAI` NuGet package to `10.5.0` (CliAgent example)
- Updated `Microsoft.Extensions.Logging` and `Microsoft.Extensions.Logging.Console` NuGet packages to `10.0.6` (CliAgent example)
- Updated `Microsoft.NET.Test.Sdk` NuGet package to `18.4.0` (test project)

## [0.8.0] - 2026-04-08

### Added

- **`AgentOptions.CompactionClient`** — New optional `IChatClient?` property to configure a dedicated LLM for context compaction summaries. When set, the compactor uses this client instead of the main `IChatClient`, allowing cheaper models to summarize old context. Falls back to the main client when not configured.

## [0.7.2] - 2026-04-06

### Fixed

- **Broadened context-overflow error detection** — `ContextCompactor.IsContextOverflowError()` now recognizes additional provider error variants beyond `model_max_prompt_tokens_exceeded`: `"context window exceeds ... limit"`, `"maximum context length"`, `"max prompt tokens"`, and `"prompt too long"`. This ensures automatic compaction recovery works across more LLM providers.

- **Stale token count in mid-loop compaction** — The live-message `CompactIfNeededAsync` overload (used during streaming tool loops) now uses `Math.Max(LastKnownContextTokens, heuristicEstimate)` as the estimated token count. Previously it used only the heuristic estimate, which could be significantly lower than the actual count after tool results were appended — causing compaction to not trigger when needed during long tool-call chains.

## [0.7.1]

### Fixed

- **Session corruption after mid-loop compaction** — `StreamWithToolCallsAsync` no longer re-appends response messages to the session after mid-loop compaction has already rebuilt the history. Previously, when compaction fired during a streaming tool loop, all pre-compaction messages were duplicated in the session, causing context overflow on subsequent iterations.

## [0.7.0] - 2026-04-02

### Added

- **`AgentOptions.OnCompacting`** — New optional `Action?` callback invoked immediately before context compaction begins (before the summarisation LLM call). Complements the existing `OnCompacted` callback and allows callers to show a live "compacting…" indicator in the UI. Fires in all three compaction paths: threshold-based, force-compact (overflow recovery), and mid-loop streaming compaction.

## [0.6.0] - 2026-03-31

### Added

- **`AgentSession.Fork()`** — Creates a deep copy of a session with a new session ID, zeroed token counters, and fresh timestamps. Message history is deep-copied via JSON serialization so mutations to either session don't affect the other. `LastKnownContextTokens` is preserved from the original. Accepts an optional custom `sessionId` parameter.

### Fixed

- **Version prefix double-beta** — Fixed `SharpCoder.csproj` version infrastructure that produced double-beta NuGet package versions (e.g. `0.5.0-beta-beta.42`). Changed from `<VersionSuffix>beta</VersionSuffix>` to CI-driven `--version-suffix` approach so release builds use the clean `<VersionPrefix>` value.

### Changed

- Bumped version from 0.5.0 to 0.6.0.

## [0.5.0] - 2026-03-29

### Added

- **Context overflow recovery** — When the API returns a `model_max_prompt_tokens_exceeded` error, the agent now automatically force-compacts the session and retries the request once. Previously, the agent would fail without attempting recovery.
- **`ContextCompactor.IsContextOverflowError()`** — New static helper method that detects context overflow errors in exception chains (searches message and all inner exceptions for `model_max_prompt_tokens_exceeded`).
- **`ContextCompactor.ForceCompactAsync()`** — New method that compacts session history unconditionally, regardless of token threshold. Used for recovery after context overflow errors. Respects `CompactionRetainRecent` and invokes `OnCompacted` callback on success.
- **`ContextCompactor.CompactIfNeededAsync(IList<ChatMessage>)` overload** — New overload that operates on a live messages list that may have diverged from `session.MessageHistory` during streaming tool loops. When compaction occurs, both the live list and session history are synchronized.
- **`AgentSession.LastKnownContextTokens`** — New property that tracks the exact input token count from the most recent API response. Updated after each API call and persisted across session save/load. Used by `ContextCompactor` for precise compaction decisions.

### Fixed

- **Mid-loop context compaction gap** — `StreamWithToolCallsAsync` now checks for context compaction after each tool execution round, before the next API call. Previously, compaction only occurred at the start of streaming, allowing large tool results (e.g. 50K tokens from web search) to blow past the context limit in subsequent rounds.
- **Stale token count in compaction decisions** — `AgentSession` now tracks `LastKnownContextTokens`, the exact input token count from the most recent API response (`response.Usage.InputTokenCount`). `ContextCompactor` uses this precise count instead of the heuristic `~4 chars per token` estimate when available. The heuristic remains as fallback before the first API call. This value persists across session save/load.

### Changed

- Improved resilience of long-running streaming sessions with large tool results by proactively compacting context between tool rounds.
- **Version infrastructure** — Changed from `<Version>` to `<VersionPrefix>` in `SharpCoder.csproj` to support CI-driven versioning. The base version is now `0.5.0` (was `0.4.4`). CI can append `-beta.N` suffix via `--version-suffix` for develop builds; release builds use the prefix as-is.
