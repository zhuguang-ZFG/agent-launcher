# Professional Workspace Implementation Plan

> **For agentic workers:** Use the assigned ownership boundaries below; root integrates and serializes all builds.

**Goal:** Deliver the approved professional developer workspace with complete cleanup and API configuration journeys.

**Architecture:** Preserve code-behind WPF, lazy WorkspaceShell pages and existing Windows service boundaries. Each page owns display state; disk and process authorization remain in Windows services. Extend cleanup reports compatibly without weakening execution validation.

**Tech Stack:** .NET 8 / C# 12, Windows x64 WPF, BCL only, existing console/UI harness.

**Spec:** `docs/superpowers/specs/2026-12-04-professional-workspace.md`

## Global Constraints

- Preserve all existing dirty changes; no reset, commit, push or desktop-preview selection.
- No real-user cleanup, startup changes or paid model calls. Use absolute isolated `AgentLauncher-tests-*` roots.
- Builds use `--nologo -m:1`, serialized by root; nullable warnings remain errors.
- Preserve named controls, immutable requests, scan authority, contrast checks and failure-state honesty.

## 1. Shared shell — root

Files: `WorkspaceShell.cs`, `App.xaml`, `VisualControls.cs`, `DESIGN.md`.

- [x] Keep `PageCount`, `PageTitles`, `SelectedContent`, `SelectedIndex`, `NavigateTo` and lazy failure fallback.
- [x] Tighten header spacing and navigation, add consistent workspace panel/toolbar/row styling; use neutral selections and shared separators.
- [x] Verify wide sidebar and narrow selector, theme contrast and keyboard focus with existing WPF checks.

## 2. Project workspace — main_workspace_redesign

Files: `MainWindow.xaml`, `MainWindow.Projects.cs`, optional layout partial and project UI checks.

- [x] Move existing API/toolbox buttons into stable navigation and condense environment controls.
- [x] Align project rows, use restrained selection, preserve launch state/focus semantics.
- [x] Check actual wide/narrow screenshots and existing project interaction assertions.

## 3. API journeys — api_workflow_redesign

Files: `ApiHubWindow*.cs`, `ApiHubUiChecks.cs`.

- [x] Replace tall summary stacks with compact context and reachable list/details.
- [x] Bind Codex inspect/restore to `SelectedCodexProfile().ProfileName`; show target-specific verified state without attributing unrelated file state to a profile.
- [x] Keep Preview → Apply(preview) contract; refresh details after selection and operations.
- [x] Build gateway test request from selected enabled protocol/model route, with explicit real-call confirmation and HTTP/time/error feedback.
- [x] Exercise selection/inspection and protocol request construction with isolated data and local fixtures.

## 4. Cleanup journey — cleaner_workflow_redesign

Files: `WorkbenchCenterWindow.cs` and cleaner partial, `WorkbenchCenterUiChecks.cs`, Core cleanup models, `SystemDeepCleanerService.cs`, `SystemDeepCleanerChecks.cs`.

- [x] Separate async system audit from checkbox summary updates.
- [x] Use candidate list/details with stable selection and path confirmation.
- [x] Extend `CleanerExecuteResult` with per-candidate outcomes while preserving existing aggregate constructor callers.
- [x] Keep latest report across rescans; test completed, skipped/protected, partial/error results on isolated paths.

## 5. Integration and evidence — root

- [x] Collect the preceding safety-fix gate before claiming its result.
- [x] Serialize test publishing; run changed native/API/UI suites and inspect actual screenshots.
- [x] Independently review changed workflows; fix confirmed regressions and recheck affected cases.
- [x] Run final `powershell -NoProfile -File scripts/test.ps1 -ArtifactDirectory artifacts/workspace-redesign-20261204/gate`.
- [x] Build production preview to separate output and run launcher checks; record actual outcomes, limitations and screenshot links in `docs/IMPLEMENTATION.md`.
