# Ecosystem Notes: dotnet-inspect and dotnet-skills

Date: 2026-02-11

## Sources Reviewed

- `https://github.com/richlander/dotnet-inspect`
- `https://github.com/richlander/dotnet-skills`
- `https://www.reddit.com/r/dotnet/comments/1qvef17/dotnetinspect_tool_inspect_net_resource_llm/`
- `https://github.com/anthropics/claude-plugins-official/tree/main/plugins/csharp-lsp`
- `https://github.com/razzmatazz/csharp-language-server`

## What They Do

- `dotnet-inspect`: CLI for package/library/platform inspection (API shape, diffs, vulnerabilities, provenance).
- `dotnet-skills`: plugin/skill marketplace packaging for assistants (Copilot and Claude Code) that teaches agents how to use `dotnet-inspect`.

## Distribution and Packaging Patterns Worth Reusing

### 1) Tool package topology

`dotnet-inspect` publishes a pointer package plus RID-specific variants:

- pointer package: `dotnet-inspect`
- RID packages: `dotnet-inspect.win-x64`, `dotnet-inspect.linux-x64`, `dotnet-inspect.osx-arm64`, etc.
- fallback package: `dotnet-inspect.any`

Observed benefit:

- installer chooses best binary for platform (Native AOT where available, fallback otherwise).

Relevance for RoslynSkills:

- keep current simple global tool path as default.
- consider optional RID-specific packaging only if measured startup/runtime gains justify added release complexity.

### 2) Publish workflow separation

`dotnet-inspect` splits CI and publish:

- CI builds/tests/packs artifacts.
- release workflow manually publishes artifacts from a specific CI run ID.

Observed benefit:

- deterministic provenance from tested artifacts to published NuGet/GitHub Release.

Relevance for RoslynSkills:

- our current workflows are simpler and effective.
- if release cadence/variants grow, adopt CI-artifact-to-publish pattern to reduce accidental drift.

### 3) Two-layer LLM docs

`dotnet-inspect` uses:

- `SKILL.md` for fast 80% workflows.
- `llmstxt` command for full reference.

Observed benefit:

- low context overhead by default, deep docs on demand.

Relevance for RoslynSkills:

- continue keeping `skills/roslynskills-research/SKILL.md` focused on practical first steps, and use `skills/roslynskills-tight/SKILL.md` as the low-churn default for agents that over-explore.
- consider adding an explicit `roscli llmstxt`/reference command for deep, machine-friendly command docs beyond `describe-command`.

### 4) Skill marketplace packaging

`dotnet-skills` includes plugin metadata:

- `.claude-plugin/plugin.json`
- `.claude-plugin/marketplace.json`

Observed benefit:

- installation/update path from in-tool plugin manager instead of manual zip copying.

Relevance for RoslynSkills:

- strong candidate next step for adoption.
- should be evaluated as a packaging lane in addition to zip bundles and NuGet tool install.

### 5) `dnx` invocation guidance for agents

`dotnet-inspect` skill emphasizes:

- `dnx <tool> -y -- <args>`

Observed benefit:

- avoids interactive confirmation prompts.
- avoids argument parsing confusion between `dnx` and tool args.

Relevance for RoslynSkills:

- for complementary docs, include known-good invocation patterns and shell-specific examples.

## Complementarity Positioning (RoslynSkills + dotnet-inspect)

Natural split:

- `dotnet-inspect`: external dependency intelligence.
- `RoslynSkills`: in-repo semantic editing/diagnostics/repair.

Suggested combined agent workflow:

1. inspect external API/dependency behavior with `dotnet-inspect`.
2. perform local symbol-targeted changes with `roscli`.
3. verify with local diagnostics/build/tests.

Copy-paste hint for agent sessions:

```text
Use dotnet-inspect for external package/framework API intelligence.
Use roscli for local workspace semantic edits/diagnostics.
For migration tasks: inspect first, then edit with roscli.
```

Pit-of-success pointer for onboarding:

- `roscli quickstart` (runtime guidance)
- `docs/PIT_OF_SUCCESS.md` (project-level canonical guide)

This aligns with community feedback in the referenced thread: package/assembly analysis and Roslyn workspace operations are adjacent but distinct concerns.

## LSP Comparator Implication

- External C# LSP tooling is now an explicit comparator condition in RoslynSkills benchmarks, not a background assumption.
- For Claude-specific runs, treat `csharp-lsp` as a first-class alternative lane and record usage/adoption separately from Roslyn usage.

## Planned Close Comparator: dotnet-inspect / dotnet-skills

- Add explicit benchmark conditions where `dotnet-inspect` is tested:
  - instead of RoslynSkills,
  - and in conjunction with RoslynSkills.
- Scope these comparisons to tasks where package/API intelligence is actually decision-relevant (for example version migration and external API usage), not only local symbol edits.
- Keep condition isolation strict to avoid mixed-tool contamination in control lanes.

## Gemini CLI extension compatibility (initial lane)

Reference:

- `https://developers.googleblog.com/making-gemini-cli-extensions-easier-to-use/`

Status now:

- Added benchmark preflight probe for `gemini` with Windows shim fallbacks (`gemini.cmd`, `gemini.exe`).
- Added regression coverage in `tests/RoslynSkills.Benchmark.Tests/AgentEvalPreflightCheckerTests.cs`.

Guide-aligned implementation checklist for RoslynSkills:

1. Keep extension/tool entrypoints obvious:
   - one canonical startup flow near top of docs (`list-commands -> quickstart -> describe-command`).
2. Minimize "flag overload":
   - default to shorthand commands with sensible defaults; reserve full JSON payload mode for complex operations.
3. Minimize context overhead:
   - use `--brief true` guidance first, then escalate detail on demand.
4. Publish concrete examples:
   - include copy-paste examples for common operations and shell-safe syntax.
5. Fail closed for semantic correctness:
   - prefer workspace-bound invocations with `--require-workspace true` for project code.

Planned next step for Gemini:

- Add a dedicated Gemini lane in paired harness (control/treatment) once transcript parsing and auth-isolation details are validated for reliable metrics capture.

## OpenCode follow-up note

Future research item:

- Primary references:
  - `https://opencode.ai/docs/cli/`
  - `https://github.com/sst/opencode`

- Investigate OpenCode integration and measure parity against Codex/Claude/Gemini lanes for:
  - tool discovery friction,
  - MCP/CLI invocation reliability,
  - transcript telemetry extractability,
  - token/latency overhead under identical Roslyn task prompts.

## Future Work Backlog: roscli llmstxt (2026-02-19)

Interesting `dotnet-inspect llmstxt` features worth adopting later in RoslynSkills:

- Section targeting: add `roscli llmstxt --section <topic>` to return only one focused chunk (for example `guardrails`, `recipes`, `catalog`).
- Output modes: keep current compact default, but consider `--full` + `--json` parity for machine parsers that prefer structured bootstrap docs.
- Mistake-prevention block: include a compact "common mistakes" section sourced from frequent `validate-input`/`run` errors.
- Compatibility hints: add a generated option-compatibility matrix for high-traffic commands to reduce retry loops.
- Discovery workflow templates: add short "find -> inspect -> edit -> verify" trajectories for common task families.
- XAML + Roslyn boundary: add a focused assessment of what Roslyn can cover for `.xaml`/`.xaml.cs` workflows, where extra tooling is required, and whether roscli should expose explicit guidance/commands.

Rationale: preserve low context footprint by default while offering deeper, targeted guidance only when explicitly requested.



## Field Note (2026-02-19): Claude roscli loop pattern

Observed real usage fragment repeatedly calls `roscli nav.find_symbol <file> <symbol>` across a long query list, then performs local filtering (`is_declaration` selection, first match fallback) and snippet extraction in shell.

Potential tool-surface improvements suggested by this pattern:

- Add a batched symbol lookup command for many `(file,symbol)` queries in one round-trip (for example `nav.find_symbol_batch` or extending `query.batch` with a compact symbol mode).
- Add a worklist input mode (--queries @file.json / stdin JSON array) so agents can submit many lookups without shell loop boilerplate and repeated ConvertFrom-Json.
- Add declaration-first options on `nav.find_symbol` (`declarations_only=true`, `first_declaration=true`) to avoid client-side match filtering.
- Add output projection/compact mode (`fields=symbol_display,line,column,snippet`) to reduce payload and parsing overhead.
- Add bounded snippet formatting options (single-line snippet / max snippet chars) so shell scripts do not need post-processing.
- Consider XAML-adjacent guidance for `.xaml.cs` workflows and mapping to paired `.xaml` artifacts where relevant.

Implementation status (2026-02-24):

- Implemented: `nav.find_symbol_batch` command (batch `(file,symbol)` lookup in one call).
- Implemented: direct shorthand worklist input for `nav.find_symbol_batch` and `query.batch` via `--queries @file.json` (or positional file/json payload).
- Implemented: `nav.find_symbol` options `declarations_only`, `first_declaration`, `snippet_single_line`, `max_snippet_chars`.
- Remaining candidate: output projection mode (`fields=...`) for tighter payload shaping.
- Remaining candidate: explicit `.xaml`/`.xaml.cs` bridge guidance and possible paired-artifact helpers.

Research relevance:
- This is a concrete example of treatment overhead coming from command-shape friction rather than model reasoning alone.

## Sibling Semantic-First Project: Kent Beck's SmalltalkGenie (2026-12-06)

Primary reference:

- `https://github.com/KentBeck/SmalltalkGenie` (inspected at commit `5f12d2e`, MIT license; originally extracted from Kent Beck's Arlo Smalltalk project — see commit `32bc644`)

### Shared Thesis, Contrasting Worlds

`SmalltalkGenie` embeds a native JSON-RPC MCP server (`GenieServer`, over HTTP on `127.0.0.1:8087/mcp`, zero bridge process) directly inside a live Pharo Smalltalk image. Both projects start from the same premise—flat text manipulation is a poor interface for coding agents—but solve it in opposite environments:

- **SmalltalkGenie (live image as source of truth):** code, ASTs, compiler, SUnit test runner, and Pharo's Refactoring Browser (`RB*`/`Re*`) all live in one persistent image; Tonel files in `src/` are only a git export. Exposes **73 MCP tools** (`27` core read/write/test/save/eval + `23` variable refactorings + `23` method refactorings), `~23.9 KB` (`~6.0K` tokens/turn) in `tools/list`.
- **RoslynSkills (file/Git repo + hot compiler daemon):** files on disk and Git worktrees remain authoritative; `WorkspaceHost` maintains a live incremental Roslyn compilation + `WorkspaceOverlayIndex` with watcher-barrier freshness, NativeAOT `roscli` (`0` per-turn schema tax, `~54–71 ms` warm), and `--mode slim` MCP (`12` tools, `~6.0 KB` / `~1.5K` tokens/turn).

### What RoslynSkills Can Learn from SmalltalkGenie

1. **Broad semantic refactoring catalog:** SmalltalkGenie wraps 48 Refactoring Browser transformations (extract method/occurrences/to-component/setUp, inline method/senders/param/temp, move method across classes/sides, pull-up/push-down, protect/merge variable). Roslyn already ships internal/MEF `CodeRefactoringProvider`s and syntax/semantic rewriters; exposing a bounded, high-value subset (e.g. extract method, inline, move member, encapsulate field) would narrow our edit-vs-refactor gap.
2. **Test-gated atomic persistence:** `save_image { test_package }` refuses to persist unless the specified test suite passes. A RoslynSkills equivalent (e.g. diagnostics- or test-gated `session.commit` / `edit.transaction --verify-diagnostics`) fits naturally into safe agent loops.
3. **Auto-formatting on structured edits:** `define_method` pretty-prints via `RBParser` before compiling (falling back to raw source on parse error so syntax diagnostics surface cleanly). An optional Roslyn formatter pass on `edit.replace_member_body` / `edit.create_file` reduces formatting drift.
4. **Craft-oriented skills & multi-agent project scaffolding:** Alongside tool mechanics, SmalltalkGenie ships design/craft skills (`pharo-tdd`, `pharo-refactor`, `representation-envy-refactor`) and `scripts/genie-init` (generating `.genie/project.ston` `#ownedPackages` boundaries plus non-destructive marked pointer blocks for `AGENTS.md`/`CLAUDE.md`/`GEMINI.md`).
5. **Fail-closed read-only tool allowlist:** `dangerousToolNames` derives from `allMcpToolSpecs reject: readOnlyToolNames`, so newly added mutating tools fail closed automatically in read-only/auditor modes.

### Ideas RoslynSkills Can Contribute Back to SmalltalkGenie

1. **Slim MCP mode / tool-surface budgeting:** Expanding from 27 core tools (`~7.0 KB` / `~1.7K` tok) to 73 tools (`~23.9 KB` / `~6.0K` tok/turn) mirrors the exact `tools/list` bloat RoslynSkills hit before `--mode slim` (`93.3%` reduction). A configurable tool profile (`core` vs `full`) or grouped `refactor_method`/`refactor_variable` facade + `InitializeResult.instructions` cheat-sheet would preserve token efficiency as class refactorings are added.
2. **Snippet/AST anchoring + dry-run preview for refactorings:** 11 interval-based refactorings currently require raw 1-based character `start`/`stop` offsets, which LLMs miscount easily; accepting `source_snippet` (or AST node match) and optional `apply: false` diff previews reduces retry churn.
3. **Bounded/package-scoped reads & 1-call mindspace:** Unbounded `search_references` across the full Pharo image can dump thousands of hits on common selectors; adding `package_scope` / `owned_packages_only`, `max_results`, `brief`, and a compound `get_method_context` (source + implementors + senders) cuts discovery round-trips and tokens.
4. **Return post-edit source & affected selectors from mutations:** Eliminates the mandatory post-mutation `get_method_source` read-back round-trip currently required by `CLAUDE.md`.
5. **Immediate repo hygiene/fixes observed at `5f12d2e`:** reconcile `exposeDebugErrors` default `false` with `CLAUDE.md`'s stack-trace debugging guidance, update `README.md` (tool count `26 -> 73` and fail-closed allowlist description) and `.codex/config.toml` (missing the 23 method-refactoring entries), and resolve Issue #1 (empty-body `ZnResponse` framing on Pharo 15 / GT 13.1).


