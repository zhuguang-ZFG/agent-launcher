# 既有 WPF / Worker 开发细则

适用范围：现有 `src/AgentLauncher.{Core,Windows,Worker,App}`、旧测试和脚本。按原根规则保留开发细节；新 Pi 平台的技术栈、当前批次与范围以 [HANDOFF](../AGENT-PLATFORM-HANDOFF.md) 为入口。本文件的“single gate / no npm / framework-dependent”等仅约束旧产品，不禁止已规划的新 npm 工作区或独立 Host 打包。以下旧规范若与当前用户指令冲突，以用户指令为准；行为实现与文案冲突须查源码/证据并记录，不靠旧日期猜测。

## Project Overview

**既有运行策略（2026-11-29）：improve all remaining runtime limits.** This supersedes the older defaults below. New resources default to no CPU or memory cap (Git included); optional CPU 15–100% is applied live by the monitor and verified. Agent/UI capacity 16, new queue default4 configurable1–16. Ordinary close enters background; explicit stop-and-exit owns termination. Git preparation locks physical common-repository metadata and record digest with cancellable waits; independent repos progress concurrently. Safe bounded automatic history archival preserves evidence, claims, active/unknown/dependency/edited-after-completion records; old queued resource upgrades create a fresh identity only after no-claim proof. Configuration4, ledger6 with immutable reservation PolicySnapshot, TaskBook6 with card archives/acceptance version. Preserve frozen requests and exact replay across upgrades. See [current plan](../superpowers/plans/2026-11-29-runtime-continuity.md).

**多 Agent 启动器 (Multi-Agent Launcher), technical preview v0.6.** A native Windows WPF app that launches supported local agents (Omp, Codex, Claude Code, and Antigravity) into at most 16 local terminal panes, with per-item Git worktree isolation, optional CPU limits and process ownership (Win32 Job Objects), and fail-closed execution authority. Default: one enabled agent; multi-item runs on the same project use independent worktrees or explicitly shared directories.

**Current scope (2026-11-29 user decision): local agents only.** VPS host management, maintenance/upgrades, sync, remote polling, new remote dispatch and remote reattach are retired. Keep old remote configuration and unknown history read-only; never convert them into local tasks, mark them ended, contact remote hosts automatically, or include them in local stop-all. Historical remote specs/tests remain evidence, not active release blockers. Validate the boundary with `LocalExecutionChecks` and `LocalOnlyUiChecks`.

**Current resource policy (2026-11-29 user decision): new local Agent and Git starts are unlimited by default.** Memory is observed, not used for launch admission, per-Agent/shared-pool caps, Omp tool guards or injected tool-concurrency limits. CPU defaults to 0 (unlimited), with optional live limits of 15–100%. Keep the 16-Agent ceiling, creation inside Jobs, process custody, directory/claim authority and managed stop. Configuration schema 4 migrates editable settings while preserving legacy numeric fields; effective values come from `ResourcePolicy.SnapshotFor`, not those retained fields. Existing frozen attempts/queue entries and running Jobs retain their original policy; do not silently rewrite or restart them. The earlier [memory-policy plan](../superpowers/plans/2026-11-29-unlimited-local-agents.md) is superseded by the runtime-continuity decision above.

The repository and desktop launch entries share `artifacts/current-preview.json`, bound to the selected package's distribution manifest hash. Fall back to `artifacts/preview` only when no selection exists; invalid selections fail closed. `control.json` schema 6 stores a constant-size claim archive head and immutable reservation policies; hot claims remain bounded at 1,200, lifetime claims persist in immutable segments. Active task attempts remain capped at 1,000; bounded automatic archival preserves verified completed history and protects active/unknown records.

Status discipline: this is a technical preview, **not** a stable release. `docs/CONTRACTS.md` is the target contract; `docs/IMPLEMENTATION.md` records what is actually implemented and measured. Never claim a partially tested scenario passes; never present spec signatures as compiled behavior.

## Architecture & Data Flow

Four projects in a linear dependency chain — **Core ← Windows ← {Worker, App, Tests}** — plus a custom test harness:

| Project | Role | Forbidden |
|---|---|---|
| `AgentLauncher.Core` | Pure models/policy: `Draft`, `AgentProfile`, `ResourcePolicy.Check`, DTOs, schema validation | No WPF, disk, or process access |
| `AgentLauncher.Windows` | OS boundary: `Store` (atomic JSON), `Ipc` (named pipes), `Commands`, `Native`/`Job`/`ProtectedProcess`, `WorkspacePreparer` (git worktrees) | No zero-filled error values, no shell string concatenation |
| `AgentLauncher.Worker` | Console monitor + pane runner; single-instance pipe server; owns the control ledger; creates processes suspended inside Jobs | No timeout replay, no releasing unknown occupancy |
| `AgentLauncher.App` | Chinese WPF UI (code-behind, no MVVM); drag-drop, edit transactions, launch receipts | No synchronous waits on children; "started" ≠ "ready" |
| `AgentLauncher.Tests` | Console test runner (not xunit) + cross-process integration scenarios | Never writes to real user projects |

Data flow: App reads config → spawns Worker `monitor` via `Ipc.EnsureMonitorAsync` → user submits → monitor arbitrates `reserve` → `begin` → `resume` (epoch + frozen plan digest, at-most-once reservation ownership; no global exactly-once guarantee) → Worker `pane <id>` claims the attempt, creates the process suspended in two Jobs (shared configured CPU cap, per-attempt ownership without a new Agent memory cap), writes receipt phases, waits for Job drain. Windows Terminal only hosts panes; the UI is not the agents' lifecycle owner.

Key invariants:
- **Fail-closed**: lost Job handle, boot-id change, or unexpected processes in the root Job block all new launches.
- **Atomic persistence**: temp file + flush + `File.Replace` with `.bak`, serialized by per-path named mutex. Corrupted/future-schema config blocks overwrite and new launches.
- **Normal launcher close enters background and preserves tasks; explicit stop-and-exit stops all managed local Agent attempts; explicit project-terminal close stops that attempt.** Await authoritative completion for explicit stops; failures keep the launcher usable. Minimize, navigation and accidental pipe disconnects preserve tasks. Do not use handle loss/crash as stop intent. No auto-merge or auto worktree cleanup.
- Current resource numbers: Agent/Git memory cap, planning and floors 0 in explicit `unlimited` snapshots; total CPU defaults to 0 (unlimited), optionally 15–100%. Memory samples become stale after 3 s but do not gate unlimited launches. Historical limited snapshots retain their original thresholds.

## Key Directories

- `src/AgentLauncher.Core/Models.cs` — all models, agent catalog, `ResourcePolicy`, JSON DTOs
- `src/AgentLauncher.Windows/` — `Services.cs` (Store/Ipc/Commands), `Native.cs` (P/Invoke, Jobs, sampler), `WorkspacePreparer.cs`
- `src/AgentLauncher.Worker/Program.cs` — monitor state machine + pane runner
- `src/AgentLauncher.App/` — `App.xaml(.cs)`, `MainWindow.xaml(.cs)`, `UiChecks.cs` (test-only), `app.manifest`
- `tests/AgentLauncher.Tests/` — `Program.cs` (model/native tests), `Integration.cs` (`--integration` scenarios)
- `tests/prototype.test.cjs` — `node:test` suite against `docs/prototype-state.js`
- `scripts/` — `build.ps1`, `test.ps1`, `test-browser.mjs`
- `docs/` — versioned Chinese specs (see Important Files); `prototype.html` is sample-data-only
- `artifacts/` — generated outputs (preview publish, test runtime, result JSONs, screenshots); gitignored, never edit by hand

## Development Commands

```powershell
# Build preview (publishes Worker + App to artifacts/preview)
powershell -NoProfile -File scripts/build.ps1

# Full verification: model tests → integration → WPF UI checks → node tests → browser tests
powershell -NoProfile -File scripts/test.ps1            # add -SkipUi and/or -SkipBrowser to shorten
# Use -RuntimeDirectory artifacts/test-runtime-<unique-name> if an older test monitor still holds the default runtime.

# Isolated native/integration gate (ordinary test builds refuse stateful modes)
powershell -NoProfile -File scripts/test.ps1 -SkipUi -SkipBrowser
```

- There is **no `dotnet test`** — tests are console executables gated by exit code.
- Builds are serialized (`-m:1`) and `--nologo`; preserve these flags in new scripts.
- GitHub Actions `.github/workflows/ci.yml` runs the full gate on Windows. No `.editorconfig` or `global.json` is configured.

## Code Conventions & Common Patterns

- **C# 12, `Nullable=enable`, `ImplicitUsings`, `TreatWarningsAsErrors=true`** solution-wide (in `Directory.Build.props`). Fix warnings; never `#pragma`/`NoWarn` them away.
- **Zero third-party NuGet packages** — BCL + WPF only. Adding a `PackageReference` changes the project's stated posture; don't do it casually.
- **Dense formatting is deliberate**: multiple statements per line, one-line `if`/`foreach`, inline `try/catch`, collection expressions `[...]`, pattern matching (`args is ["monitor"]`). Match this style; do not reformat.
- **Errors**: exceptions only (no `Result` type). User-facing strings are Chinese and actionable. Catch filters `when (e is not OutOfMemoryException)` — OOM is never swallowed. UI funnels async errors through `GuardAsync` → `ErrorText`; Worker maps failures to exit codes 1/2.
- **Concurrency**: no `lock`/`Interlocked`/DI container. Coordination = named `Mutex`es (treat `AbandonedMutexException` as ownership) + one monitor thread + WPF Dispatcher. `Task.Run` for blocking IO; `async void` only on event handlers; `CancellationToken` flows through workspace prep only.
- **JSON**: one shared `Store.Json` (`JsonStringEnumConverter`, PascalCase keys, unindented); reads capped at 8 MiB; DTOs are `sealed record`, mutable config objects are `sealed class` with hand-written `Copy()`/`Validate()` and `SchemaVersion` gates.
- **`#if INTEGRATION_TESTS` hooks in production source are load-bearing**: `Store.Root` override (`AGENT_LAUNCHER_TEST_ROOT`), fake sampler (`AGENT_LAUNCHER_FAKE_SAMPLE`), crash injection (`AGENT_LAUNCHER_FAIL_AT`), `--ui-check/--idle-check/--screenshot` CLI modes. Do not delete them; do not compile them into the preview build (the manifest asserts `testHooksAbsent: true`).
- Test names embed acceptance IDs from `docs/ACCEPTANCE.md` (e.g. `"R12 receipt atomic replacement concurrent reader"`, `"G1 native Job creation + exact argv/cwd"`). Reuse existing IDs for new tests.

## Important Files

- `AgentLauncher.sln`, `Directory.Build.props` — build topology; csproj files are intentionally minified single-line XML
- `src/AgentLauncher.App/app.manifest` — `asInvoker`, PerMonitorV2 DPI, `longPathAware`
- `docs/SPEC.md` — historical WPF baseline; current scope and execution follow `docs/AGENT-PLATFORM-HANDOFF.md`
- `docs/CONTRACTS.md` — C1–C5 release contracts (target, not necessarily implemented)
- `docs/ARCHITECTURE.md` — per-project responsibility/prohibition table, persistence/recovery rules, UI information contract
- `docs/ACCEPTANCE.md` — F01–F17 / R01–R16 / P01–P09 / V01–V09 acceptance matrices; status vocabulary is only 未执行/通过/失败/受阻
- `docs/IMPLEMENTATION.md` — actual measured results and remaining release blockers
- `docs/UI-DESIGN.md`, `docs/UI-REDESIGN-v0.7.md` — UI design tokens and redesign direction

## Runtime/Tooling Preferences

- **.NET SDK 8.0.419**, target `net8.0-windows`, `PlatformTarget=x64`, framework-dependent deployment → running the preview requires .NET 8 **Desktop** Runtime x64. Do not retarget to .NET 10 or AnyCPU; that migration is explicit future work requiring re-validation.
- **Node 24** for `tests/prototype.test.cjs` and `scripts/test-browser.mjs` (raw CDP; Chrome is used when installed, otherwise Edge at `C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe` or `C:/Program Files/Microsoft/Edge/Application/msedge.exe` — use `-SkipBrowser` where both are absent).
- **PowerShell 5.1** scripts; no Bun, no package managers besides dotnet/node built-ins.
- External programs (Git, Windows Terminal, agent CLIs) are user-installed and never bundled or copied.
- Runtime state lives in `%LOCALAPPDATA%\AgentLauncher` (config, backups, grants, prepared dirs); no auto-delete policy. Never put long-lived secrets in launch arguments.
- Git metadata is present; inspect the current branch and working tree before committing. Verify CI against the pushed commit SHA.

## Testing & QA

- **Single supported gate**: `scripts/test.ps1`. Phases: pure models; sequential `INTEGRATION_TESTS` publishes; isolated model/Win32 tests; repair checks; startup queue, direct 16-Worker, real 16-pane Terminal and full integration suites in separate fresh test roots; WPF checks (30 s without progress, 90 s total maximum); prototype and headless Chrome or Edge CDP checks. WPF expects `artifacts/ui/ui-checks.json`; failed CI retains diagnostics.
- **Never run test-build exes from `artifacts/test-runtime` interactively** (README warning); integration tests require `AGENT_LAUNCHER_TEST_ROOT` containing `AgentLauncher-tests-` as a hard guard.
- Pi checks use a temporary `PI_CODING_AGENT_DIR` and restore the caller's value; never depend on or write to real user agent configuration.
- No coverage tooling, no mocking framework; the test exe doubles as a child-process fixture (`--echo`, `--hold`, `--allocate`).
- New tests go in `tests/AgentLauncher.Tests/Program.cs` (`Test("ID name", …)`), `Integration.cs` (`await Test(...)`), or `tests/prototype.test.cjs` (`test('ID: name', …)`), keyed to `docs/ACCEPTANCE.md` IDs.
- Evidence discipline: record test ID, build, machine, expected vs actual, and artifact paths in `docs/IMPLEMENTATION.md`; never weaken tests, edit thresholds, or fabricate results to go green (`docs/ACCEPTANCE.md` §gates).
