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
- [ ] **Blocked: original data unavailable.** Restore only with complete identity evidence and preserved current files. The actual search and missing source are recorded; no replacement identities or history were synthesized.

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
- [x] Review current source differences from the 2026-11-28 tested snapshot. The 179 recorded production files were rehashed; Native.cs is unchanged. The current Job test uses ready/release with the original independent handle and exact live membership assertion, without retry. The preserved earlier test source is not falsely attributed to final3. See `artifacts/remaining-20261129/review/source-delta.md`.
- [x] Commit the reviewed complete change and run the full gate on clean `7e6652e`: exit 0, 871.032 seconds, SourceUnchanged=true. Its production package has SourceDirty=false. Subsequent `a93b701` changes only two entry scripts and their test, with zero runtime/soak source delta; its clean production package and real Terminal F12/Enter checks also pass. Desktop activation remains a separate access limitation.

## Task 5: Real environment and CI acceptance

**Files:** scripts/test-lifecycle.ps1; existing live/soak harnesses; docs/IMPLEMENTATION.md; ignored evidence.

- [x] Diagnose the five failures in main run 46099963547 and verify current fixes against their original assertions.
- [x] Run the complete lifecycle script (6/6), four installed CLI capability checks (4/4), and WPF gate (656/0) on the recorded sources. Actual versions are Omp 19.3.0, Codex 0.172.0, Claude 2.1.332 and Antigravity 1.5.18. These do not prove authenticated model inference, real session resume, physical mixed-DPI, Narrator or human IME acceptance.
- [x] Cancel real VPS stop/sync checks per the user's local-only scope. Final backend refusal checks pass 7/0 and UI retirement passes in the complete WPF gate. Preserve historical remote evidence and unknown records.
- [x] Run scripts/run-soak.ps1 on clean `7e6652e`, actual Omp 19.3.0, original 3.5 GiB admission floor: all three consecutive 1800-second rounds passed, 27,730 operations / zero failures; final eligible=true, cleanup.verified=true, monitor stopped and no scoped processes remain. Runtime and soak source are unchanged in the final code commit `34306f7`.
- [x] Push the reviewed branch and inspect exact-commit CI. Unicode entry commit `34306f7` passed run 46228498827, including full gate, real Omp guard, production package and real Terminal dismissal checks; no gate was weakened. Draft PR #16 retains reviewable integration.

## Task 6: Final evidence

- [x] Record each resolved issue, exact test result, remaining external blocker and restore/rollback path in docs/IMPLEMENTATION.md section 114.
- [x] Verify no scoped test processes remain and read back production state without overwriting concurrent records. Final runtime evidence and production preservation metadata are retained.
- [ ] **Blocked: desktop outside writable root.** Actual repository/desktop selection has not been switched; old shortcut and packages are preserved. The validated activation script must run with write access to the actual desktop, keeping both entries in one transaction.
- [x] Separate completed code/CI/soak checks from original missing data, unavailable desktop access and unexecuted human/hardware or authenticated CLI acceptance in the final evidence.

Final evidence boundaries: fixed-source gate `7e6652e` passed with native 343/0, stop API 14/0, claim archive 12/0, local backend 7/0, task stopping 9/0 and WPF 656/0. Final code `34306f7` passed hosted CI, and the unchanged runtime completed the three-round soak. Production packages are built and validated. Original revision 18 / 13-task bytes have not been recovered and VSS access is blocked. The desktop is outside this session's writable root; no actual entry switch is claimed. Physical accessibility/input/mixed-DPI and authenticated CLI inference/resume remain unverified. Detailed results are recorded in IMPLEMENTATION and RECOVERY.
