# Close Stops Tasks Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Closing the launcher ends its managed tasks; closing a project terminal ends that attempt.

**Architecture:** The monitor owns durable stop intent and terminal state, while a Windows service requests and waits for stop completion. App closure and terminal lifetime events call that service. Lost views alone never authorize termination; remote termination needs positive remote evidence.

**Tech Stack:** .NET 8.0.419, C# 12, Windows x64 Jobs/ConPTY, WPF, existing custom console tests.

**Spec:** `docs/superpowers/specs/2026-11-28-close-stops-tasks.md`

## Global Constraints

- Core has no disk/process/UI access; Windows owns OS IO; Worker owns ledger authority.
- User explicitly overrides the previous no-kill-on-close policy. Preserve structured argv, atomic persistence, PID/creation-time checks, unknown-state protections, project files and history.
- Keep all existing uncommitted work. Work on `fix/close-stops-tasks-20261128`; no commit/push requested. No production task launches or real remote testing.
- Test state uses fresh `AGENT_LAUNCHER_TEST_ROOT` containing `AgentLauncher-tests-`. Serialize builds with `--nologo -m:1` and coordinate build ownership with root.
- Final required verification is `scripts/test.ps1`, production `scripts/build.ps1`, package checks and desktop readback. Record failures and limitations honestly.

## Task 1: Durable stop authority and terminal lifetime

**Files:** Modify `src/AgentLauncher.Core/Models.cs`, `src/AgentLauncher.Worker/Program.cs`; create focused stop/lifetime helpers under Worker and Windows; extend remote helpers only as needed; create `tests/AgentLauncher.Tests/TaskStopChecks.cs` and wire to the native integration harness. Worker owns its new helper files. Do not modify App.

**Interfaces:** Produce the public Windows API:

```csharp
public static class ManagedTaskStop
{
    public static Task StopAsync(Guid? attemptId = null, CancellationToken cancellation = default);
}
```

The task returns only when the requested attempt(s) have authoritative terminal evidence; failures throw actionable `IOException` or cancellation. Null means all managed Agent attempts. Do not terminate Git preparation mid-write. Stop intent must survive monitor restart and prevent late begin/resume. Match exact plan identity for individual stops. Normal external console close signals must request stop before the worker dies; Ctrl+C remains an interrupt. A stopped dead runner can settle when its owned Job is proven empty, without inventing an exit receipt.

- [x] Add failing integration checks using real `--hold`/`--pane-ready` fixture children and the existing reserve/begin/resume flow. Use assertions shaped as:

```csharp
await ManagedTaskStop.StopAsync(first.Id);
Assert(!FirstProcessIsAlive() && SecondProcessIsAlive(), "single stop affects only its attempt");
await ManagedTaskStop.StopAsync();
Assert(EveryOwnedJobIsEmpty() && EveryAttemptIsTerminal(), "stop-all drains managed children");
```

These local helper assertions must read process creation identity, Job membership and monitor state. Also test Pending revocation, Creating/resume interleaving, duplicate stop, unrelated Job preservation, monitor restart, and remote refusal/success using existing SSH fixtures. Test an actual console-close boundary; add a test-only hook only where unavoidable and keep it out of production.
- [x] Implement durable stop state and request handling. Persist intent before terminating; ordinary monitor sampling cannot erase it. Check stop intent at begin/resume and during reconciliation. Bind local termination to named owned Jobs, keep handles until drain is known, and use bounded remote operations with exact attempt ownership and positive gone evidence.
- [x] Implement `ManagedTaskStop.StopAsync` using existing IPC and bounded polling. Status/query failures do not count as success. Repeated stop is safe, repeated launches are forbidden. Default deadline 30 seconds; callers may cancel. If old runtime does not support stop, explain that an update is required instead of declaring completion.
- [x] Register external console-close handling for a claimed attempt. Persist stop intent via monitor before exit; normal Ctrl+C and detached embedded views retain current interrupt/reconnect behavior. Duplicate workers cannot stop the original task.
- [x] Run the focused new suite and relevant existing repair/remote suites; write exact commands and results to the task report. Do not run concurrent builds.

## Task 2: Main window and embedded close behavior

**Files:** `src/AgentLauncher.App/MainWindow.xaml.cs`, new `MainWindow.TaskStop.cs`, `MainWindow.Workbench.cs`, `MainWindow.Embedded.cs`, `MainWindow.Background.cs`, `src/AgentLauncher.Core/TaskUsability.cs`, `tests/AgentLauncher.Tests/TaskUsabilityChecks.cs`, new `TaskStopUiChecks.cs`, `UiChecks.cs`.

**Interfaces:** Consume `ManagedTaskStop.StopAsync(Guid? attemptId = null, CancellationToken cancellation = default)`. Keep low-level `RemoveEmbedded` as a view-only cleanup primitive; only explicit user close paths call stop. This preserves page switching, malformed-frame recovery and reconnect.

- [x] Add UI regressions for a close while active, close while launching, failed stop, single-pane close and minimize/background. Use actual `ClosingWindow` and explicit pane button paths, with real child-process evidence in the isolated harness where practical. Example contract:

```csharp
fixture.Close();
Assert(fixture.closeRequested && !fixture.closing, "close waits for task drain");
await closed.Task;
Assert(AllFixtureProcessesExited(), "window closes after owned tasks exit");
```

- [x] After cancel/join of launch and queue tasks, await stop-all before `closing=true`. On failure restore enabled UI and timers, display the error, and keep the window open. Prevent launch/edit reentry during stop. Minimize and explicit background do not call stop.
- [x] Add one async explicit pane-close method: await per-attempt stop then remove its view; retain view with error if stopping fails. Route both the workbench menu and embedded tab close to it. Internal navigation/OnClosed disposal stays view-only.
- [x] Change queue-close notice, tray exit label and running-record text to describe ending tasks. Retain confirmation only where the existing pending-queue UX requires it; no new approval ceremony for idle close.
- [x] Run complete WPF and embedded checks; retain original 30-second progress/90-second total and 60-second embedded limits.

## Task 3: Integration review and delivery

**Files:** `README.md`, `AGENTS.md`, relevant contract/acceptance docs and `docs/IMPLEMENTATION.md`; ignored evidence under `artifacts/close-stops-20261128`.

- [x] Review API/ledger/console/App boundaries, including stop failures and late launch results. Resolve load-bearing findings before delivery.
- [x] Run `scripts/test.ps1 -RuntimeDirectory artifacts/close-stops-runtime-20261128` without skips. Keep the final source snapshot frozen for the run. Any post-run code change receives appropriate repeat verification.
- [x] Update active documentation so future agents do not reinstate the superseded retention behavior. Record prior popup fix evidence separately, and document the explicitly authorized five-task shutdown.
- [x] Build `artifacts/preview-close-stops-20261128`, validate manifest/hash/runtime/test-hook exclusion, update the already-authorized desktop entry and read it back from `D:\Desktop`. Preserve files/history. No automatic production App launch, source commit or push.

## Execution rulings

- This task continues a dirty working tree with many approved earlier edits. A new branch preserves them in place; copying/reverting them into an artificial clean baseline would lose the actual delivered code. Review deltas are captured per task instead of assuming HEAD contains the baseline.
- The user has approved the exact close semantics and desktop replacement in the resumed session; implementation proceeds without another start gate.
