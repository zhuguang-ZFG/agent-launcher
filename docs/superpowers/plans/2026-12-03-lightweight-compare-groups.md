# Lightweight Compare-Group List Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task.

**Goal:** Make existing comparison candidates easier to scan in the current task list.

**Architecture:** Group visible task cards at render time by the existing `[对比组 xxxxxxxx]` note prefix. Add a compact status header, while preserving task cards, stored notes, queue order, and the current task schema.

**Tech Stack:** C# / .NET 8, WPF, existing `--ui-check` harness.

**Spec:** `docs/superpowers/specs/2026-12-03-lightweight-compare-groups-design.md`

## Global Constraints

- Keep the current local-Agent-only scope; do not restore retired remote execution.
- Do not change `TaskSchema.Current`, task persistence, queue ordering, dispatch, or worktree behavior.
- Treat grouping as presentation only; do not merge, remove, commit, or push candidate workspaces.
- Preserve user-authored `TaskCard.Note`; hide only a valid internal group prefix in rendered note text.
- Keep existing dirty working-tree changes; do not reset, stash, branch, or commit.

---

### Task 1: Add UX18 Regression Checks

**Files:**
- Modify: `docs/ACCEPTANCE.md`
- Modify: `src/AgentLauncher.App/TaskUsabilityUiChecks.cs`

**Interfaces:**
- Uses the existing `TaskCard`, `TaskBook`, `TaskBookOps`, `RenderTaskCards`, and `--ui-check` test harness.
- The expected group-header AutomationId is `TaskCompareGroup-{eight-hex-group-id}`.

- [x] **Step 1: Add the UX18 acceptance row and failing WPF checks**

Add UX18 under “任务可用性回归”: interleaved cards with the same valid group prefix render together under one compact header; the header summarizes only visible candidate states; a single visible member renders without a group header; malformed prefixes remain ordinary notes; rendered notes hide the internal prefix without mutating the stored note; existing task actions and queue sequence remain unchanged.

In `RunTaskUsabilityChecksAsync`, create two group candidates separated by one ordinary task. Give the candidates different settled states and original notes. Assert header identity and state counts, adjacent candidate cards, the intervening task's preserved relative position, note display and persistence, and no header after filtering down to one member. Do not dispatch or start an Agent in this fixture.

- [x] **Step 2: Run the WPF checks and confirm the expected failure**

From the repository root, publish Worker and App into an isolated test runtime and run the App's existing UI-check mode:

```powershell
$runtime = Join-Path $PWD 'artifacts/compare-groups-red'
dotnet publish src/AgentLauncher.Worker/AgentLauncher.Worker.csproj -c Release -p:DefineConstants=INTEGRATION_TESTS -o $runtime --nologo -m:1
if ($LASTEXITCODE -ne 0) { throw 'Worker test publish failed' }
dotnet publish src/AgentLauncher.App/AgentLauncher.App.csproj -c Release -p:DefineConstants=INTEGRATION_TESTS -o $runtime --nologo -m:1
if ($LASTEXITCODE -ne 0) { throw 'App test publish failed' }
$env:AGENT_LAUNCHER_TEST_ROOT = Join-Path $env:TEMP 'AgentLauncher-tests-compare-groups-red'
$report = Join-Path $runtime 'ui'
$process = Start-Process -FilePath (Join-Path $runtime 'AgentLauncher.App.exe') -ArgumentList @('--ui-check', $report) -PassThru -Wait
if ($process.ExitCode -eq 0) { throw 'Expected UX18 to fail before grouping is implemented' }
```

Expected: the report identifies the missing comparison-group header or grouping behavior; no unrelated startup error or timeout.

### Task 2: Implement Render-Only Grouping

**Files:**
- Create: `src/AgentLauncher.App/TaskListGrouping.cs`
- Modify: `src/AgentLauncher.App/MainWindow.Tasks.cs`
- Modify: `src/AgentLauncher.App/TaskUsabilityUiChecks.cs`
- Modify: `docs/IMPLEMENTATION.md`

**Interfaces:**
- `TaskListBlock(string? CompareGroupId, TaskCard[] Tasks)` represents one rendered group or one ordinary task.
- `TaskListGrouping.Build(IReadOnlyList<TaskCard> visibleTasks)` returns blocks in first-visible-member order, keeps member order, and groups only valid note prefixes with at least two visible cards.
- `TaskListGrouping.DisplayNote(string note)` returns the user-authored suffix for a valid prefix and otherwise returns the original note unchanged.

- [x] **Step 1: Implement the pure task-list grouping helper**

Parse only a leading `[对比组 ` prefix followed by exactly eight ASCII hexadecimal characters and `]`. Return ordinary single-card blocks for non-grouped tasks and one grouped block at the first member's position for each group with at least two visible members. Preserve the input ordering of all members and ordinary tasks. Strip the marker and surrounding separator whitespace only in `DisplayNote`; never write the normalized note back to `TaskCard`.

- [x] **Step 2: Render compact group headers and reuse existing task cards**

In `RenderTaskCards`, apply the existing archive/search filter and existing priority/date sort before calling `TaskListGrouping.Build`. For each group block, render one compact header with AutomationId `TaskCompareGroup-{id}`, visible candidate count, and counts for the existing task states; then render each member with the existing `TaskCardView`. Render ordinary blocks without a header. Use `DisplayNote` only when creating the note text block. Keep queue rendering and dispatch code unchanged.

- [x] **Step 3: Run focused UX18 usability checks**

Publish Worker and App into a fresh isolated runtime, then run the existing focused usability mode:

```powershell
$runtime = Join-Path $PWD 'artifacts/compare-groups-ux18'
dotnet publish src/AgentLauncher.Worker/AgentLauncher.Worker.csproj -c Release -p:DefineConstants=INTEGRATION_TESTS -o $runtime --nologo -m:1
if ($LASTEXITCODE -ne 0) { throw 'Worker test publish failed' }
dotnet publish src/AgentLauncher.App/AgentLauncher.App.csproj -c Release -p:DefineConstants=INTEGRATION_TESTS -o $runtime --nologo -m:1
if ($LASTEXITCODE -ne 0) { throw 'App test publish failed' }
$env:AGENT_LAUNCHER_TEST_ROOT = Join-Path $env:TEMP 'AgentLauncher-tests-compare-groups-ux18'
$report = Join-Path $runtime 'usability'
$process = Start-Process -FilePath (Join-Path $runtime 'AgentLauncher.App.exe') -ArgumentList @('--usability-check', $report) -PassThru -Wait
if ($process.ExitCode -ne 0) { throw 'UX18 usability checks failed' }
```

Expected: `usability-checks.json` contains all UX18 assertions and the process exits 0. This focused mode also runs existing quick-queue usability checks; it does not replace the full UI or release gate.

- [x] **Step 4: Build, inspect the patch, and record actual results**

Run `dotnet build AgentLauncher.sln -c Release --nologo -m:1` and `git diff --check`. Add the actual targeted UI/build results and artifact paths to the end of `docs/IMPLEMENTATION.md`. Do not claim the full gate passed unless `scripts/test.ps1` is actually run to completion with its exit code captured.

---
