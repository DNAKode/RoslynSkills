<p align="center">
  <img src="docs/images/roslynskills-logo.png" alt="RoslynSkills logo" width="128" />
</p>

# RoslynSkills

RoslynSkills gives coding agents compiler-grade semantic navigation, zero-disk overlay search and reads, structured edits, and fast workspace diagnostics for C#/.NET (and VB.NET) repositories.

It is built around a shared persistent **`WorkspaceHost`** daemon and live in-memory **`WorkspaceOverlayIndex`**, exposed through two first-class frontends:

- **`RoslynSkills.McpServer` (`--mode slim`)** — a 15-tool stdio MCP server (`8,094 B < 8 KB` schema footprint, compact LLM-native plain-text responses by default with full JSON in `structuredContent`, `5–15 ms` warm calls, `84–87 ms` 6-call parallel bursts, auto-binding, `.slnf` & multi-worktree aware) for MCP-native coding agents.
- **`roscli`** — a single CLI command backed by a NativeAOT front door (`~54–71 ms` warm calls, `0` per-turn schema tax) that falls back transparently to the internal managed CLI engine (`engine/RoslynSkills.Cli.dll`) when cold or for lifecycle/help/stdin verbs — for shell-driven agents, scripts, CI, and daemon lifecycle control.

## Current Status

- **Runtime & Roslyn stack:** targets `net10.0` with Roslyn `5.12.0`, MSBuild `18.12.2`, and `Microsoft.Build.Locator` `1.11.2`; loads and analyzes both **.NET 10** and **.NET 11** workspaces (including `.slnx`, `.slnf` solution filters, multi-TFM projects, and source generators).
- **Latest milestone (`main` / `mcp-p14`, `400+` tests passing):**
  - Persistent **`WorkspaceHost`** daemon (named pipes on Windows / Unix domain sockets on Linux & macOS, `8` pooled persistent connections per repo) with `FileSystemWatcher` barrier freshness (`~1.5–2.3 ms` pre-call freshness, `180 s` safety sweep interval) and **foreground-yielding background warmup** (synchronous overlay warm on preload, max 2 background threads that pause immediately while interactive tool calls execute).
  - Live in-memory **`WorkspaceOverlayIndex`** (trigram/token inverted index + Roslyn `SourceText.Lines` offset table) powering zero-disk `ctx.search_text` (`~5–8 ms` warm, beating `rg` on `.cs` repos) with AST `syntax_filter`, overlay-pruned cold `--symbol` resolution (`152 ms` on `.slnf`), `ctx.member_source`, `ctx.read_window`, `ctx.file_outline`, `nav.go_to_definition --include-body`, and 1-call `ctx.symbol_context` mindspace.
  - **15-tool slim MCP server** (`--mode slim`, `8,094 B < 8 KB` `tools/list`, inline parameter cheat-sheet in `InitializeResult.instructions`, **compact LLM-native plain-text `content[0].text`** cutting payloads `2.3×–99×` while preserving full JSON in `structuredContent` and supporting `--text-format compact|json` / per-call `text_format`), plus `.slnf` solution-filter support (~50% less daemon RAM) and `workspace_path` multi-worktree routing across all dedicated tools.
  - **Scoped & parallel diagnostics:** `diag.get_workspace_snapshot` uses per-tree `SemanticModel.GetDiagnostics` for subfolder/file-set scopes (`< 60%` of a project's trees) and parallelizes multi-project snapshots (`1.17–1.80 s` cold, `~104–240 ms` warm).
  - **Unified descriptor-driven schema catalog** (`CommandInputSchemaCatalog`) backing all `63` core registry commands (`72` discoverable CLI commands total with lifecycle/onboarding verbs), `--symbol` / `--symbols` targeting across `nav.*` and `edit.*`, built-in Roslyn refactorings (`edit.apply_refactoring`), `.editorconfig`-aware formatting (`edit.format_document` + opt-in `--format true`), atomic SHA-256 crash-safe `edit.transaction` / `edit.batch_exact` (named-anchor Roslyn ops, 1-turn `create_file` / `set_content(create_if_missing: true)`, ergonomic aliases `old`/`new`/`anchor`/`text`/`code`, opt-in `format` and `abort_on_new_errors`), and fail-closed MCP `--read-only` mode.
  - **Unified `roscli` + shared `engine/` layout:** `RoslynSkills.FastClient` compiles to native `bin/roscli(.exe)` (`~2.15 MB`) and resolves the internal managed runtime (`engine/RoslynSkills.Cli.dll`, shared with `RoslynSkills.McpServer.dll` and `RoslynSkills.WorkspaceHost.dll` with zero duplicate Roslyn copies) automatically when cold or for lifecycle/help/stdin verbs. `roscli --version` reports both `client_version` and `engine_version`, and `RoslynSkills.McpServer --version` reports the server version.

Key documentation:

- Canonical pit-of-success guide: [docs/PIT_OF_SUCCESS.md](docs/PIT_OF_SUCCESS.md)
- Architecture overview: [docs/architecture.md](docs/architecture.md)
- Empirical harness & benchmark study (NativeAOT `roscli` + `WorkspaceHost` + `McpServer --mode slim` vs. LSP vs. `rg` on 33-project `CalcDb.slnx`): [docs/ROSLYN_HARNESS_INTEGRATION_REPORT.md](docs/ROSLYN_HARNESS_INTEGRATION_REPORT.md)

## Why RoslynSkills

Text-first workflows are fast at first, then degrade on:

- ambiguous symbols, overloads, and interface-dispatched callers
- cross-file or signature-sensitive refactors
- diagnostics that only make sense in full project/solution context

RoslynSkills targets those failure modes directly:

- **1-call symbol mindspace & zero-disk reads:** `ctx.symbol_context`, `ctx.member_source`, `ctx.read_window`, `ctx.file_outline`, and AST-filtered `ctx.search_text`
- **solution-wide semantic navigation:** `nav.*` with `--symbol Type.Member`, multi-symbol `--symbols` batches, and interface-aware `nav.call_hierarchy`
- **structured, guarded edits:** `edit.rename_symbol`, `edit.change_signature`, MEF `edit.apply_code_fix`, and atomic SHA-256 `edit.transaction`
- **fast scoped diagnostics:** `diag.get_workspace_snapshot --directory-path` (`~104–240 ms` warm before full `dotnet build`/`test`)

## MCP Server vs. `roscli`: Roles & When to Use Each

Both frontends share the **exact same per-repo/worktree `WorkspaceHost` daemon** and emit the **same flat JSON `CommandEnvelope`**. Warming a solution from either side makes it immediately warm for the other.

| Dimension | `RoslynSkills.McpServer` (`--mode slim`) | `roscli` (Single CLI Command) |
|---|---|---|
| **Primary role** | **Interactive semantic tool surface for MCP-native coding agents** (Claude Code, Codex, Antigravity, Cursor, VS Code, Gemini CLI). | **Shell-driven agents, scripts, CI, daemon lifecycle management, and zero-schema-tax loops.** |
| **Warm latency (`CalcDb.slnx` / `.slnf`)** | **`5–15 ms`** single call, **`84–87 ms`** 6-call parallel burst (`8` pooled persistent pipes, zero process spawn per call). | **`~54–71 ms`** via NativeAOT `roscli` (`~365–465 ms` when running managed `engine/RoslynSkills.Cli.dll` directly). |
| **Context / schema cost** | **`8,094 B < 8 KB` (`~1.8K` tokens)** across **15** focused tools + inline cheat-sheet in `InitializeResult.instructions`; compact plain-text responses (`2.3×–99×` smaller than JSON; `--mode full` is `~90.5 KB` / 63 tools). | **`0` per-turn schema tax**; on-demand discovery via `roscli llmstxt` or `roscli describe-command <id>`. |
| **Workspace binding** | **Auto-binds** a warm `WorkspaceHost` daemon on the first workspace-scoped call; supports `.slnx`/`.sln`/`.slnf` and multiple git worktrees from one server process via `workspace_path`. | Explicit bind with `roscli workspace.use <slnx|slnf> --require-solution true` (or foreground `roscli daemon.run`), plus `ROSCLI_DAEMON=required` fail-closed mode. |
| **Command coverage** | **14 dedicated high-leverage tools** (including `roslyn_edit_signature` and `roslyn_edit_refactor`) + **`roslyn_run`** escape hatch to all `63` registry commands (`ctx.read_window`, `ctx.file_outline`, `edit.format_document`, `workspace.*`, `daemon.list`, `daemon.stop`). Supports `--read-only` fail-closed mode. | All **`72`** commands (`63` core registry + `9` CLI lifecycle/onboarding verbs: `daemon.run/start/stop/restart/list/prune`, `agent-begin`, `csharp-start`, `text.measure`). |
| **Ergonomics** | Native typed JSON arguments (no PowerShell/Bash quoting issues); compact plain-text `content[0].text` (`--text-format compact`, default in slim mode) + full JSON `CommandEnvelope` in `structuredContent`. | Composable in shell pipelines, scripts, and benchmark harnesses; compact JSON on redirected stdout. |

**Practical rule of thumb:**

- Use **`RoslynSkills.McpServer --mode slim`** as your default inside MCP-capable editors/agents — you get the lowest latency (`~5–15 ms`), automatic daemon binding, clean typed JSON inputs, and multi-worktree routing without shell escaping.
- Use **`roscli`** when your agent/runner is shell-only, when you want `0` per-turn MCP schema overhead paired with a compact skill (`roslynskills-tight`), or when managing host daemons explicitly (`roscli daemon.run`, `daemon.list`, `daemon.prune`, `workspace.use --wait-warmup true`).
- Keep built-in `rg` / `read_file` for non-C# files (`.md`, `.json`, `.csproj`, `.slnx`) and `dotnet build` / `dotnet test` as the final build/behavior gate.

---

## Installing & Configuring the MCP Server

### Prerequisites

- **.NET 10 SDK** (or **.NET 11 SDK**) installed on PATH.
- A restored C#/.NET repository (`dotnet restore <solution.sln|.slnx>` in fresh checkouts/worktrees; `WorkspaceHost` also auto-restores missing assets by default unless `ROSLYNSKILLS_AUTO_RESTORE=false`).

### Step 1: Install the MCP Server & `roscli` (Unified Layout)

The recommended install puts **one `bin/` directory on `PATH`** (`roscli` + `roslyn-mcp`) backed by a single shared **`engine/`** directory (`RoslynSkills.McpServer.dll`, `RoslynSkills.Cli.dll`, `RoslynSkills.WorkspaceHost.dll` — one copy of Roslyn/MSBuild, no separate `roscli-slow` command):

```text
<install-root>/                  # %LOCALAPPDATA%\RoslynSkills  or  ~/.local/share/RoslynSkills
  bin/                           # add only this folder to PATH
    roscli(.exe)                 # NativeAOT front door (~55 ms warm)
    roslyn-mcp(.cmd)             # thin wrapper -> dotnet ../engine/RoslynSkills.McpServer.dll --mode slim
  engine/                        # internal managed runtime (McpServer + Cli + WorkspaceHost)
```

#### Option A: One-command local install from source (recommended — includes latest Pass 6–9 slim mode & `roslyn_member`)

```powershell
git clone https://github.com/DNAKode/RoslynSkills.git
cd RoslynSkills
pwsh -File scripts/Install-Local.ps1
```

*(Pass `-SkipNativeAot` if you don't have the NativeAOT C++ toolchain installed, or `-InstallRoot <dir>` for a custom directory. Or publish the MCP engine alone with `dotnet publish src/RoslynSkills.McpServer -c Release -o <dir>/engine`.)*

#### Option B: Download a GitHub Release bundle

Download and unzip `roslynskills-bundle-<version>.zip` from [GitHub Releases](https://github.com/DNAKode/RoslynSkills/releases). The bundle contains:

- `<unzipped>/engine/RoslynSkills.McpServer.dll` (and `RoslynSkills.Cli.dll` + `RoslynSkills.WorkspaceHost.dll`)
- `<unzipped>/bin/roslyn-mcp` (Linux/macOS) and `<unzipped>/bin/roslyn-mcp.cmd` (Windows) — defaults to `--mode slim` when invoked with no arguments.

*(Note: published preview bundles may lag `main`; use Option A if you want the latest 15-tool slim mode, compact plain-text output, `.slnf` support, foreground-yielding warmup, and 1-turn `create_file`.)*

#### Option C: Run directly from source (dev/testing only)

You can point an MCP client at `dotnet run --project <repo>/src/RoslynSkills.McpServer -- --mode slim`, but Option A avoids per-startup MSBuild checks.

### Step 2: Register the MCP Server in Your Agent / Client

Always pass **`--mode slim`** (or set `ROSLYNSKILLS_MCP_MODE=slim`) unless a client specifically needs all `61` tools expanded upfront (`--mode full`, `~90.5 KB`).

#### Claude Code (CLI)

```powershell
# Windows (after scripts/Install-Local.ps1)
claude mcp add --transport stdio roslynskills -- dotnet "$env:LOCALAPPDATA\RoslynSkills\engine\RoslynSkills.McpServer.dll" --mode slim
```

```bash
# Linux / macOS (after scripts/Install-Local.ps1)
claude mcp add --transport stdio roslynskills -- dotnet "$HOME/.local/share/RoslynSkills/engine/RoslynSkills.McpServer.dll" --mode slim
```

#### Standard MCP JSON (`.mcp.json`, Claude Desktop, Antigravity, Cursor, VS Code, Gemini CLI)

```json
{
  "mcpServers": {
    "roslynskills": {
      "command": "dotnet",
      "args": [
        "<install-root>/engine/RoslynSkills.McpServer.dll",
        "--mode",
        "slim"
      ],
      "env": {}
    }
  }
}
```

*(You can also set `"command": "<install-root>/bin/roslyn-mcp"` or `"<install-root>/bin/roslyn-mcp.cmd"` with `"args": ["--mode", "slim"`].)*

#### OpenAI Codex (`~/.codex/config.toml`)

```toml
[mcp_servers.roslynskills]
command = "dotnet"
args = ["<install-root>/engine/RoslynSkills.McpServer.dll", "--mode", "slim"]
```

### Step 3: Verify & Understand the 15 Slim MCP Tools

Quick version & stdio smoke check:

- Run `dotnet <install-root>/engine/RoslynSkills.McpServer.dll --version` (or `roslyn-mcp --version`) to print the exact installed server version and git SHA.
- Run `dotnet <install-root>/engine/RoslynSkills.McpServer.dll --help` to confirm CLI options (`--mode full|slim`, `--text-format compact|json`, `--read-only`, `--version`, `--help`).
- On `initialize`, the server returns a compact inline parameter cheat-sheet in `InitializeResult.instructions` so agents can call tools immediately without reading schema files.

The **15 slim tools** exposed by `--mode slim`:

| Group | MCP Tool | Purpose |
|---|---|---|
| **Mindspace & zero-disk reads** | `roslyn_context` | 1-call symbol mindspace: definition + refs (deduplicated against callers) + interface-aware callers + callees + implementations + diagnostics (`ctx.symbol_context`). |
| | `roslyn_member` | Zero-disk full method/member body read by `symbol`, `member_name`, or `file_path` + `line`/`column` (`ctx.member_source`). |
| | `roslyn_search` | Zero-disk overlay search (`~5–8 ms` warm) with Roslyn AST `syntax_filter` (`code`/`declarations`/`invocations`/`identifiers`/`comments`/`strings`) and batched `patterns`/`queries` (`ctx.search_text`). |
| **Semantic navigation** | `roslyn_nav_symbol` | Go to definition (with optional `include_body`) or find `symbol_name` in file (`nav.go_to_definition` / `nav.find_symbol`). |
| | `roslyn_nav_references` | Solution-wide references for a single `symbol` or `symbols` batch (`nav.find_references`). |
| | `roslyn_nav_invocations` | Call sites and object creations for `symbol` or `symbols` batch (`nav.find_invocations`). |
| | `roslyn_nav_call_hierarchy` | Call graph (`max_depth=1` default; includes interface-dispatched callers via `implemented_member`). |
| | `roslyn_nav_implementations` | Implementing concrete types/members and derived interfaces (`nav.find_implementations`). |
| **Diagnostics** | `roslyn_diag_snapshot` | Scoped per-tree & parallel multi-project Roslyn compiler diagnostics snapshot by `directory_path` or `file_paths` (`diag.get_workspace_snapshot`). |
| **Structured edits** | `roslyn_edit_rename` | Solution-wide rename by `symbol` or `file_path`/`line`/`column` with XML doc crefs and post-edit diagnostics (`edit.rename_symbol`). |
| | `roslyn_edit_signature` | Solution-wide parameter/return-type/name signature refactor updating declaration and all call sites (`edit.change_signature`). |
| | `roslyn_edit_refactor` | Discover (`apply: false`) or apply built-in Roslyn refactorings (Extract Method, Inline Method/Temp, Introduce Local, Encapsulate Field, etc.) (`edit.apply_refactoring`). |
| | `roslyn_edit_transaction` | Atomic multi-file edit/create transaction combining named-anchor Roslyn ops (`add_using`, `remove_using`, `add_member`, `replace_member`, `remove_member`, `replace_in_member`), 1-turn `create_file`, and exact text/span ops (`old`/`new`/`anchor`/`text`/`code` aliases) with `expected_sha256` / `expected_file_hashes`, optional `format` / `abort_on_new_errors`, and crash-safe rollback (`edit.transaction`). |
| | `roslyn_edit_code_fix` | Discover or apply Roslyn MEF `CodeFixProvider` fixes (`edit.apply_code_fix`). |
| **Generic escape hatch** | `roslyn_run` | Invoke any other command by `command_id` (`ctx.read_window`, `ctx.file_outline`, `edit.format_document`, `edit.update_usings`, `repair.*`, `nav.call_path`, `analyze.impact_slice`, `query.batch`, `workspace.*`, `daemon.list`, `daemon.stop`). |

**Multi-worktree, `.slnf`, & routing notes for MCP:**

- **Git worktrees & `.slnf` filters:** A single `RoslynSkills.McpServer` process can serve multiple repositories and git worktrees simultaneously. Always pass `workspace_path` (worktree root or `.slnx`/`.sln`/`.slnf` path) on tool calls when operating outside the server's startup CWD; each worktree routes to its own isolated `WorkspaceHost` daemon. Passing an area `.slnf` cuts daemon RAM roughly in half on large multi-project solutions.
- **Compact text vs JSON output:** `--mode slim` defaults to `--text-format compact` (LLM-native plain text in `content[0].text`, cutting payload sizes `2.3×–99×` while keeping the full JSON `CommandEnvelope` in `structuredContent`). Pass `--text-format json` (or per-call `text_format: "json"`) when a client parses `content[0].text` as JSON.
- **Read-only / auditor mode:** Pass `--read-only` (or set `ROSLYNSKILLS_MCP_READ_ONLY=true`) to hide all mutating tools from `tools/list` and fail closed (`-32600`) on any mutating `tools/call` (including mutating `command_id`s via `roslyn_run`).
- **Environment knobs:**
  - `ROSLYNSKILLS_MCP_MODE=slim|full` — default mode when `--mode` is omitted (`full` is the backward-compatible default).
  - `ROSLYNSKILLS_MCP_TEXT_FORMAT=compact|json` — override `content[0].text` format (`compact` defaults in slim mode, `json` in full mode).
  - `ROSLYNSKILLS_MCP_READ_ONLY=true|1` — fail-closed read-only mode for reviewer/auditor agents.
  - `ROSLYNSKILLS_MCP_ROUTING=off` or `ROSCLI_DAEMON=off` — disable `WorkspaceHost` daemon routing and run in-process.

---

## Installing & Starting `roscli` (CLI Lane)

### Step 1: Install `roscli`

#### Option A: Unified NativeAOT `roscli` + shared `engine/` (recommended)

If you ran `pwsh -File scripts/Install-Local.ps1` above, NativeAOT `roscli` is already installed in `<install-root>/bin` alongside `engine/RoslynSkills.Cli.dll` — just ensure `<install-root>/bin` is on `PATH`.

`roscli` sends eligible hot-workspace commands directly to `WorkspaceHost` (`~54–71 ms` warm) and transparently falls back to `../engine/RoslynSkills.Cli.dll` (via `dotnet`, or `ROSCLI_FULL_PATH` / `PATH`) when cold or for lifecycle/help/stdin verbs. `roscli --version` prints both `client_version` and `engine_version`. Set `ROSCLI_FAST=off` to bypass fast routing.

#### Option B: Managed .NET global tool (`roscli`) from NuGet

```powershell
dotnet tool install --global DNAKode.RoslynSkills.Cli --prerelease
```

`DNAKode.RoslynSkills.Cli` installs the managed `roscli` global tool (which includes `WorkspaceHost` and all `70` commands; `~365–465 ms` warm).

### Step 2: Bootstrap and Bind the Hot Workspace

```powershell
dotnet restore MySolution.slnx
roscli --version
roscli workspace.use MySolution.slnx --require-solution true
roscli list-commands --stable-only --ids-only
```

Two ways to run the hot workspace daemon:

1. **Runner-owned foreground host (preferred where a long-lived runner exists, such as a background job):** start `roscli daemon.run` under that runner so the host stays visible and stoppable there, then run `roscli workspace.use MySolution.slnx --require-solution true` which reuses it automatically:

```powershell
roscli daemon.run --repo-root .
```

`roscli daemon.run` writes the standard manifest and serves until stopped with `roscli daemon.stop`, `SIGINT`/`SIGTERM`, idle timeout (default 30 min), or EOF on a piped stdin (override with `--exit-on-stdin-eof true|false`).

2. **Self-managed detached host (`roscli workspace.use` / `roscli daemon.start`):** reuses any live host for the workspace key (guarded by a per-key lock), otherwise launches detached (`CREATE_BREAKAWAY_FROM_JOB` on Windows when allowed; when breakaway is refused, logs a warning with the caller's job flags and process chain to both the response and `<hash>.log` and uses WMI `Win32_Process.Create`, unless `ROSCLI_DAEMON_LAUNCH=nodetach` or `--nodetach` keeps it inside the caller job with `daemon_lifetime: "caller_job"`). Detached hosts are bounded by an idle timeout (default 30 min; `ROSLYNSKILLS_DAEMON_IDLE_TIMEOUT_MINUTES` / `--idle-timeout-minutes`) and a per-user host cap (default 8; `ROSLYNSKILLS_MAX_DAEMON_HOSTS`). Inspect active hosts with `roscli daemon.list` and clean up missing-worktree or all hosts with `roscli daemon.prune [--all]`.

### Step 3: First Semantic Flow

All of the following run against the preloaded hot workspace + live in-memory overlay index, refreshed from disk before each call:

```powershell
roscli ctx.symbol_context --symbol MyNamespace.MyImpl.Handle --brief true
roscli ctx.member_source --symbol MyNamespace.MyImpl.Handle --mode member
roscli ctx.search_text --pattern Execute --whole-word true --syntax-filter declarations
roscli ctx.read_window src/MyProject/File.cs 1 100
roscli nav.find_references --symbols MyNamespace.TypeA.Foo,MyNamespace.TypeB.Bar --max-results 50
roscli edit.rename_symbol --symbol MyNamespace.MyType.OldName --new-name NewName --apply true --require-workspace true
roscli diag.get_workspace_snapshot --directory-path src/MyProject --brief true --include-diagnostics true --require-workspace true
```

## Best-Results Playbook (For Agents)

Use this sequence to reduce retries and avoid tool-learning churn:

1. In a fresh worktree, run `dotnet restore` before binding the workspace. (`workspace.use` also auto-restores projects missing `project.assets.json` or metadata references unless `ROSLYNSKILLS_AUTO_RESTORE=false`, and reports any unresolved projects in `unresolved_projects` and `workspace_diagnostics`.)
2. **In MCP sessions (`--mode slim`):** call `roslyn_context`, `roslyn_member`, `roslyn_search`, `roslyn_nav_*`, `roslyn_diag_snapshot`, or `roslyn_edit_*` directly — the server auto-binds `WorkspaceHost` on the first call. In git worktrees, always pass `workspace_path`.
3. **In CLI sessions:** bind the solution once with `roscli workspace.use <solution.sln|.slnx> --require-solution true` (add `--wait-warmup true` when deterministic warm latency matters, or start `roscli daemon.run` in a host runner first). Set `ROSCLI_DAEMON=required` when calls that cannot use the hot workspace should fail closed instead of reloading in-process.
4. Every command returns the same flat JSON envelope (`Ok`, `CommandId`, `Version`, `Preview`, `Data`, `Telemetry`, `Transport`, `Errors`, `TraceId`, `Summary`) whether it runs in-process, through the daemon, or over MCP: the command's payload is always directly at top-level `Data`, and `Transport.mode` (`"daemon"`, `"mcp"`, `"in_process"`) reports how it ran.
5. Start symbol investigations with `ctx.symbol_context` (`roslyn_context`), read full method bodies zero-disk with `ctx.member_source` (`roslyn_member`), keep reads bounded (`--brief true`, `--max-results`), and check `Data.workspace_context.mode` / `Data.workspace_context.project_resolved`.
6. Prefer direct semantic commands (`nav.*`, `ctx.*`, `analyze.*`, `edit.*`, `diag.*`) before exploratory `describe-command` or raw text search; batch read-only discovery with `query.batch`, `--symbols`, or `nav.find_symbol_batch`.
7. Validate with scoped `diag.get_workspace_snapshot --directory-path` before full `dotnet build`/`dotnet test`. Stop only your own worktree daemon (`roscli daemon.stop --repo-root <path>`) at closeout.

High-call performance mode (from source checkout without NativeAOT):

```powershell
scripts\roscli-warm.cmd
$env:ROSCLI_USE_PUBLISHED = "1"
```

After changing RoslynSkills source, refresh published cache once:

```powershell
$env:ROSCLI_REFRESH_PUBLISHED = "1"
```

## Text-First vs Roscli (Real Run Fragments)

These are from recorded paired runs under `artifacts/` (see [docs/ROSLYN_HARNESS_INTEGRATION_REPORT.md](docs/ROSLYN_HARNESS_INTEGRATION_REPORT.md) for the full `CalcDb.slnx` Pass 1–5 benchmark suite comparing NativeAOT `roscli`, `McpServer --mode slim`, `Roslyn LSP`, `csharp-ls`, and `rg`).

### Fragment A: roscli can be strictly cheaper

Source: `artifacts/paired-guidance-surgical-codex-smoke-r2/paired-run-summary.md`

- control (text-first): `round-trips=2`, `tokens=36914`, `duration=12.576s`
- treatment (roscli): `round-trips=1`, `tokens=18646`, `duration=11.484s`, Roslyn `1/1`

Result: with a surgical prompt posture, semantic tooling reduced both round-trips and tokens.

### Fragment B: overhead appears when treatment starts with tool-learning loops

Source family: `artifacts/real-agent-runs/*change-signature-named-args-v1*/paired-run-summary.json`

| Profile | Control (rt/tokens/sec) | Treatment (rt/tokens/sec) | Roslyn Calls (ok/attempted) |
| --- | --- | --- | --- |
| `skill-minimal` | `1 / 25267 / 11.168` | `8 / 80681 / 50.986` | `7/7` |
| `surgical` | `2 / 34722 / 18.157` | `4 / 57060 / 35.351` | `1/2` |
| `tool-only-v1` | `3 / 44173 / 20.813` | `5 / 62988 / 37.187` | `3/3` |
| `discovery-lite-v1` (r3) | `2 / 34793 / 16.442` | `4 / 57827 / 33.573` | `3/3` |

Command-sequence fragment from the high-overhead `skill-minimal` treatment:

- `roscli list-commands --ids-only`
- `roscli describe-command nav.find_symbol`
- `roscli describe-command edit.rename_symbol`
- `roscli nav.find_symbol ... Process ...`
- `roscli nav.find_symbol ... left ...`
- `roscli edit.rename_symbol ...`
- `roscli diag.get_file_diagnostics ...`

Interpretation: Roslyn call success alone is not enough. Prompt posture, compact schemas (`--mode slim`), and 1-call compound commands (`ctx.symbol_context`) determine whether semantic tooling is net-positive in end-to-end runs.

Roadmap note:

- TODO: evaluate first-class XAML-aware workflows alongside Roslyn C# semantics, and document recommended mixed-mode handling.

## Agent Intro Prompts (Copy/Paste)

### For MCP-enabled agents (`RoslynSkills.McpServer --mode slim`)

```text
Use the roslynskills MCP tools for C#/.NET navigation, reads, edits, and diagnostics.
1) In git worktrees, always pass workspace_path (worktree root or .slnx/.sln/.slnf).
2) Start symbol investigation with roslyn_context({symbol}) and full body reads with roslyn_member({symbol}).
3) Use roslyn_search({pattern, syntax_filter}) for C# code search; keep built-in text search for non-C# files.
4) Use roslyn_edit_rename / roslyn_edit_signature / roslyn_edit_refactor / roslyn_edit_transaction (including 1-turn create_file, named-anchor ops, expected_sha256, format, abort_on_new_errors) / roslyn_edit_code_fix for structured edits.
5) Check edited folders with roslyn_diag_snapshot({directory_path}) before running dotnet build/test.
```

### For CLI-driven agents (`roscli`)

```text
Use roscli for C#/.NET repo edits and diagnostics.
1) In a fresh worktree, restore first: dotnet restore <solution.sln|.slnx>
2) Bind the hot workspace once: roscli workspace.use <solution.sln|.slnx> --require-solution true
3) Use stable commands first: roscli list-commands --stable-only --ids-only
4) Use describe-command only when argument shape is unclear
5) Prefer ctx.symbol_context, ctx.member_source, ctx.search_text --syntax-filter, nav.*, edit.*, diag.* before text fallback
6) Keep calls brief/bounded; check workspace_context.mode and project_resolved
7) Verify scoped diagnostics and build/tests before final answer
```

## Command Surface

Current catalog snapshot (`main` / Passes 5–9):

- `roscli list-commands --ids-only` -> `72` commands (`63` core registry + `9` CLI lifecycle/onboarding verbs)
- maturity counts: `stable=58`, `advanced=11`, `experimental=3`
- `roscli llmstxt` defaults to stable-only startup guidance (`--full` for complete catalog)
- single descriptor-driven schema catalog (`CommandInputSchemaCatalog`) backs CLI `describe-command`, schema-aware CLI option coercion, and MCP `--mode full` (`63` tools) / `--mode slim` (`15` tools, `8,094 B`)

Command families:

- `nav.*`: solution-wide go-to-definition (source & metadata, with zero-disk `--include-body` / `--max-body-lines` from `WorkspaceOverlayIndex`), symbol, references, implementations, overrides, invocations (including method groups, primary constructors, and explicit/target-typed `new` sites), and call-hierarchy/call-path (through lambdas, method groups, and implemented interface members via `edges[].implemented_member`). Accepts `--symbol Type.Member` across all 6 primary `nav.*` commands plus `--source-symbol` / `--target-symbol` on `nav.call_path`, and multi-symbol `--symbols` batching on `nav.find_references` and `nav.find_invocations`.
- `ctx.*`: live in-memory overlay trigram/token search (`ctx.search_text` with AST `syntax_filter`: `code`/`comments`/`strings`/`identifiers`/`declarations`/`invocations` and batched `queries`), zero-disk full member/body reads (`ctx.member_source` with `--symbol`, default `max_chars=32000`, `file_sha256`, and compact single-copy payloads via default `include_edit_target_text=false`), zero-disk line-window reads (`ctx.read_window` with SHA-256 and batched `windows`), compound one-call symbol mindspace (`ctx.symbol_context`: definition up to 200 lines + refs + interface-aware callers + callees + implementations + diagnostics), plus overlay-backed `ctx.file_outline`, `ctx.symbol_envelope`, and `ctx.changed_files`.
- `analyze.*`: analysis slices (control flow, dataflow, `--symbol`-capable `impact_slice`) and risk scans
- `diag.*`: file, multi-project workspace/directory, and solution diagnostics snapshots and diffs
- `edit.*`: `--symbol`-capable semantic edits (`edit.rename_symbol`, `edit.change_signature`), built-in Roslyn refactorings (`edit.apply_refactoring`: Extract Method, Inline Method/Temp, Introduce Local, Encapsulate Field, Move Type, Invert If, etc. via `--symbol`, `selection_text`, or `line`/`column`), `.editorconfig`-aware `edit.format_document` (file/span/member/directory, `apply: false` check, `organize_usings`), atomic multi-file `edit.transaction` / `edit.batch_exact` supporting named-anchor Roslyn ops (`add_using`, `remove_using`, `add_member`, `replace_member`, `remove_member`, `replace_in_member`), 1-turn `create_file` (and `set_content` `create_if_missing: true`), and exact text/span ops (`old`/`new`/`anchor`/`text`/`code` aliases), `expected_sha256` / `expected_file_hashes` optimistic preconditions, opt-in `format` and `abort_on_new_errors`, and crash-safe temp-file/rename/rollback writes, Roslyn `edit.apply_code_fix`, member-scoped edits (with opt-in `--format true`), and worktree-aware `edit.claim`
- `repair.*`: diagnostics-driven repair planning/application
- `session.*`: non-destructive single-file edit loop (`.cs`/`.csx`)
- `workspace.*` / `daemon.*`: hot-workspace bind (`workspace.use --wait-warmup`), preload, status (`warmup_state`, `projects_warmed`, `overlay_index` stats), refresh, and daemon lifecycle
- `agent-begin` / `csharp-start`: supervised first-command onboarding for fresh agent sessions

## XmlSkills (`xmlcli`)

This repo also includes an XML/XAML-focused CLI lane for agents working with `.xaml`, `.xml`, and `.csproj` files.

```powershell
dotnet tool install --global DNAKode.XmlSkills.Cli --prerelease
```

```powershell
xmlcli llmstxt
xmlcli xml.file_outline App.xaml --brief true
xmlcli xml.find_elements App.xaml Button --brief true --max-results 10
xmlcli xml.replace_element_text App.xaml "//Button[@Name='Ok']" --new-text "Submit" --apply true
```

Guide: `docs/xml/PIT_OF_SUCCESS.md`

## Complementary .NET Tooling

Use `roscli` / `RoslynSkills.McpServer` for in-repo semantic coding tasks.
Use `dotnet-inspect` for external package/framework API intelligence.
Default Rich Lander companion tool for day-to-day .NET API/dependency questions: `dotnet-inspect`.

Attribution:

- `dotnet-inspect`: https://github.com/richlander/dotnet-inspect
- `dotnet-skills`: https://github.com/richlander/dotnet-skills

Note:

- `dotnet-skills` is skill/package distribution around `dotnet-inspect`, not the primary interactive inspection CLI.

Optional install:

```powershell
dotnet tool install --global dotnet-inspect
```

Practical split:

- package/API overload/version questions -> `dotnet-inspect`
- workspace symbol edits/diagnostics -> `roscli` / `RoslynSkills.McpServer`
- migrations -> inspect external API first, then edit with RoslynSkills

## Related Semantic Agent Tooling

- **[SmalltalkGenie](https://github.com/KentBeck/SmalltalkGenie)** (Kent Beck): an MCP server running directly inside a live Pharo Smalltalk image, exploring the same semantic-first thesis ("agents should manipulate language models and refactoring engines, not fragile flat text") from the live-image side — including 48 Refactoring Browser operations, in-process test execution, and test-gated image saves. See comparative notes and cross-pollination ideas in [docs/ECOSYSTEM_NOTES.md](docs/ECOSYSTEM_NOTES.md#sibling-semantic-first-project-kent-becks-smalltalkgenie-2026-12-06).

## Optional: Release Bundle (CLI + MCP + Transport + Skills)

GitHub releases:

- https://github.com/DNAKode/RoslynSkills/releases

Typical artifacts:

- `roslynskills-bundle-<version>.zip`
- `DNAKode.RoslynSkills.Cli.<version>.nupkg`
- `DNAKode.XmlSkills.Cli.<version>.nupkg`
- `roslynskills-research-skill-<version>.zip`
- `roslynskills-tight-skill-<version>.zip`

Bundle includes:

- `bin/roscli(.cmd)`
- `bin/xmlcli(.cmd)`
- `bin/roslyn-mcp(.cmd)`
- `bin/roslyn-transport(.cmd)`
- `engine/RoslynSkills.McpServer.dll`, `engine/RoslynSkills.Cli.dll`, `engine/RoslynSkills.WorkspaceHost.dll`
- `transport/RoslynSkills.TransportServer.dll`
- `PIT_OF_SUCCESS.md`
- skills + references

## Install Skills (Claude.ai / Claude Code)

- Claude.ai: Settings -> Capabilities -> Skills -> upload zip
- Claude Code: unzip into skills directory, then restart

Recommended:

- `roslynskills-tight-skill-<version>.zip` for low-churn production CLI loops
- `roslynskills-research-skill-<version>.zip` for deeper guided workflows

## Troubleshooting

If NuGet preview is not visible yet:

```powershell
dotnet tool install --global DNAKode.RoslynSkills.Cli --prerelease --add-source https://api.nuget.org/v3/index.json --ignore-failed-sources
```

If you need an explicit version:

```powershell
dotnet tool install --global DNAKode.RoslynSkills.Cli --version <version> --add-source https://api.nuget.org/v3/index.json --ignore-failed-sources
```

If installing from downloaded local nupkg:

```powershell
dotnet tool install --global DNAKode.RoslynSkills.Cli --version <version> --add-source <folder-containing-nupkg> --ignore-failed-sources
```

If NativeAOT `roscli` prints `roscli: no daemon answered and the managed RoslynSkills CLI engine was not found`:

- Re-run `pwsh -File scripts/Install-Local.ps1` so `../engine/RoslynSkills.Cli.dll` is present next to `bin/roscli`, or set `ROSCLI_FULL_PATH` to the full path of `RoslynSkills.Cli.dll` (or the `roscli` managed global tool).

## Gemini CLI Compatibility (Early Support)

Current status:

- works with `RoslynSkills.McpServer --mode slim` via standard stdio MCP config, or via `roscli` CLI
- benchmark preflight probes `gemini` plus Windows shims
- recommended CLI startup remains `llmstxt` -> `list-commands` -> targeted commands

Quick check:

```powershell
gemini --version
roscli list-commands --stable-only --ids-only
```

Reference: [docs/ECOSYSTEM_NOTES.md](docs/ECOSYSTEM_NOTES.md)

## For Maintainers

Release/build pipelines:

- `.github/workflows/release-artifacts.yml`
- `.github/workflows/publish-nuget-preview.yml`
- `scripts/release/Build-ReleaseArtifacts.ps1`

Preview release process:

1. Run `Publish NuGet Preview` workflow.
2. Set:
   - `version`: e.g. `0.1.6-preview.34`
   - `run_tests`: `true`
   - `publish`: `true`
   - `publish_release`: `true`

Tag release process:

- push `v*` tag -> `Release Artifacts` workflow

Required secret:

- `NUGET_API_KEY`

Local baseline validation:

```powershell
dotnet test RoslynSkills.slnx -c Release
```

Claude skill validation scripts:

```powershell
powershell -ExecutionPolicy Bypass -File scripts/skills/Validate-Skills.ps1
powershell -ExecutionPolicy Bypass -File scripts/skills/SmokeTest-ClaudeSkillLoad.ps1 -SkillName roslynskills-tight
```

LSP comparator lane:

```powershell
powershell -ExecutionPolicy Bypass -File benchmarks/scripts/Run-PairedAgentRuns.ps1 `
  -IncludeMcpTreatment `
  -IncludeClaudeLspTreatment `
  -RoslynGuidanceProfile standard
```

Design notes: `benchmarks/LSP_COMPARATOR_PLAN.md`

## For Contributors (Developing RoslynSkills)

Dual-lane local wrappers:

- stable lane: `scripts\roscli-stable.cmd ...`
- dev lane: `scripts\roscli-dev.cmd ...`
- XML lane: `scripts\xmlcli.cmd ...` (`xmlcli-stable`, `xmlcli-dev`, `xmlcli-warm`)

Stable cache refresh:

```powershell
set ROSCLI_STABLE_REFRESH=1 && scripts\roscli-stable.cmd list-commands --ids-only
```

Wrapper envs:

- `ROSCLI_CACHE_DIR`
- `ROSCLI_USE_PUBLISHED`
- `ROSCLI_REFRESH_PUBLISHED`
- `ROSCLI_STALE_CHECK`

Repository layout:

- `src/`: contracts, core commands, managed CLI engine (`RoslynSkills.Cli`), NativeAOT front door (`roscli`), `WorkspaceHost` daemon, `McpServer`, `TransportServer`, `XmlSkills`, benchmark tooling
- `tests/`: command/CLI/MCP/benchmark test suites (`396` tests)
- `benchmarks/`: manifests, scripts, prompts, scoring, reports
- `docs/PIT_OF_SUCCESS.md`: canonical pit-of-success guidance
- `docs/architecture.md`: implemented architecture overview
- `docs/ROSLYN_HARNESS_INTEGRATION_REPORT.md`: empirical CLI/MCP/LSP/`rg` benchmark study
- `skills/`: reusable agent skill packs
- `AGENTS.md`: execution doctrine and meta-learning log
- `ROSLYN_AGENTIC_CODING_RESEARCH_PROPOSAL.md`: research design and gates

Run CLI or MCP server from source:

```powershell
dotnet run --project src/RoslynSkills.Cli -- list-commands --ids-only
dotnet run --project src/RoslynSkills.McpServer -- --mode slim
```

Repo-root wrappers:

```powershell
scripts\roscli.cmd list-commands --ids-only
scripts\roscli.cmd ctx.file_outline src/RoslynSkills.Core/DefaultRegistryFactory.cs
```

## License

MIT (`LICENSE`).
