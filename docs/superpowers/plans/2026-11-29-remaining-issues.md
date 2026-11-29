# Remaining Issues Implementation Plan

> Execute the independent investigations using superpowers:dispatching-parallel-agents and implementation using systematic-debugging / test-driven-development. Root owns integration and serializes builds. User requested execution of all remaining issues; no further start approval is needed.

**Goal:** Resolve the six remaining issues identified on 2026-11-29, retaining explicit evidence for unavailable original data or environmental acceptance blockers.

**Architecture:** Preserve Worker authority, immutable execution identity and atomic persistence. Put disk-backed claim retention in Windows, retain bounded active control/task records, and keep entry selection in the existing validated launcher scripts. Never infer task completion from absent records.

**Tech Stack:** .NET 8.0.419, C# 12, Windows x64 Jobs/ConPTY/WPF, PowerShell 5.1, Node built-in tests.

**Spec:** docs/CONTRACTS.md, docs/ACCEPTANCE.md and docs/superpowers/specs/2026-11-28-close-stops-tasks.md; user authorizes completion of the six issues enumerated in the preceding status report.

**Scope correction:** The user explicitly removed VPS agents on 2026-11-29 to focus on local agents. Retire remote host UI, maintenance/upgrades, sync, polling, new dispatch and reattach. Preserve old remote configuration and unknown history read-only; do not convert them to local attempts or fabricate terminal state. Local stop-all excludes retired remote records. Remote live/sync acceptance is cancelled, not newly passed or an active blocker. The user confirmed Antigravity as the fourth supported local agent alongside Omp, Codex and Claude Code; verify its installed CLI and argument contracts. The local pane ceiling remains six.

## Constraints

- Preserve all existing dirty edits. Record a starting source manifest and use a committed, immutable source snapshot for final verification.
- No threshold relaxation, fabricated task identities, automatic replay, or termination of unrelated production processes.
- Tests use INTEGRATION_TESTS plus fresh AgentLauncher-tests- roots. Builds use --nologo -m:1. No simultaneous builds.
- No real prompts, credentials, host addresses or user task text in committed evidence.
- Investigate and repair failures; missing original bytes, missing credentials, unavailable hardware and restricted filesystem access remain explicitly blocked if no authorized accessible path exists.
- Concurrent source edits require a fresh source manifest before the final build; do not label the current working tree immutable or overwrite another contributor's supported-agent additions.

## Task 1: Recover original history evidence

**Files:** docs/RECOVERY-20261127.md; artifacts/remaining-20261129/recovery/.

- [x] Inspect known quarantine, archived evidence, snapshots and accessible backup metadata for the original revision 18 / 13-task book and control ledger.
- [x] Copy candidates to isolated evidence, record SHA-256, counts and structural validity without printing private task text.
- [ ] Restore only with complete identity evidence and preserved current files; otherwise record the actual search and missing source rather than synthesizing history.

## Task 2: Stop API boundary coverage

**Files:** src/AgentLauncher.Windows/ManagedTaskStop.cs; tests/AgentLauncher.Tests/ManagedStopApiChecks.cs; harness Program.cs and scripts/test.ps1.

- [x] Exercise the real current-user pipe protocol with unsupported capabilities, cancellation before/after request, persistent pending state until the 30-second deadline, mismatched identity and authoritative completion.
- [x] Assert stop requests do not replay, timeout is not success, cancellation remains cancellation and accepted stop evidence remains retained.
- [x] Wire the suite into the sole supported gate and run it in an isolated root; repair any demonstrated production failure.

## Task 3: Bounded active claims with retained duplicate prevention

**Files:** Core ledger models/migration; Windows claim persistence; Worker reserve/replay/retry/recovery paths; focused claim archive tests.

- [x] Trace all EntryId and AttemptId consumers, migration and terminal outcome publication before changing retention.
- [x] Reproduce the 1200-claim capacity refusal, with a nonterminal attempt retained as a control.
- [x] Publish immutable, validated claim evidence before shrinking the active set. Schema 5 stores one head, segments contain at most 200 pairs / 128 KiB, and hot claims remain at most 1200. The head and new reservation publish atomically, with in-memory rollback after save failure; active occupancy is preserved.
- [x] Verify restart, replay, reverse lookup, missing/corrupt archive, actual file-sharing save failure and old snapshot refusal: 12 targeted checks passed on the tested snapshot. Document bounded-memory chain verification and timing; repeat affected checks after final source freeze. Active task attempts remain capped at 1000 with explicit terminal-history archival.

## Task 4: Consistent launch entry and source delivery

**Files:** Start-AgentLauncher.cmd; scripts/use-validated-preview.ps1; launcher selection helper and focused tests; README.md.

- [x] Reproduce different package selection by the repository and desktop launch entries.
- [x] Make both select one validated package via manifest-bound `artifacts/current-preview.json`; fall back to `artifacts/preview` only when no selection exists. Preserve the prior package and shortcut, validate path/hash/runtime and retain the previous working selection after failure; final delivered-package readback remains required.
- [ ] Review current source differences from the 2026-11-28 tested snapshot, including the native Job retry/handle lifetime change.
- [ ] Commit the reviewed complete change, run the full gate on that source and publish a matching production package with SourceDirty=false.

## Task 5: Real environment and CI acceptance

**Files:** scripts/test-lifecycle.ps1; existing live/soak harnesses; docs/IMPLEMENTATION.md; ignored evidence.

- [x] Diagnose the five failures in main run 46099963547 and verify current fixes against their original assertions.
- [ ] Run the complete lifecycle script, current CLI capability/startup checks and available UI/input/DPI checks; distinguish simulated geometry from physical hardware/Narrator verification.
- [x] Cancel real VPS stop/sync checks per the user's local-only scope. Replace active remote acceptance with backend refusal (`LocalExecutionChecks`, 5 targeted cases passed on tested snapshot) and UI retirement (`LocalOnlyUiChecks`; final gate result pending). Preserve historical remote evidence and unknown records.
- [ ] Run scripts/run-soak.ps1 with the actual installed Omp version on committed source, retaining the original 3.5 GiB admission floor and full three 30-minute rounds.
- [ ] Push the reviewed branch and inspect CI for the exact commit; repair failures without weakening gates. Keep main changes through reviewable integration.

## Task 6: Final evidence

- [ ] Record each resolved issue, exact test result, remaining external blocker and restore/rollback path in docs/IMPLEMENTATION.md.
- [ ] Verify no owned test processes remain, production data was preserved and all launch entry readbacks select the delivered package.
- [ ] Report completed changes and any still-unrecoverable data or unexecuted human/hardware acceptance separately.

Current evidence boundaries: nine stop API checks, twelve claim archive checks and five local backend checks passed on their recorded snapshots; complete current-source gate/CI/delivery remain pending. Original revision 18 / 13-task bytes have not been recovered and VSS access is blocked; do not infer restoration from recreated records or convert this into a pass. Detailed results belong in IMPLEMENTATION and RECOVERY, not in completed checkboxes for unexecuted work.
