# Workbench Practical Pack Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Deliver file drop + screenshot/file paste into terminal panes, quiet Git branch/dirty badge + one-click diff & code editor launch, `Alt+1..9` / `Ctrl+Alt+Arrow` pane navigation + multi-pane prompt broadcast, and full transcript export + safe `Ctrl+Click` local file/line opening without adding any permanent toolbar clutter.

**Architecture:** Pure parsing, path quoting, spatial tile navigation, and transcript formatting live in `AgentLauncher.Core` (`TerminalInput`, `TerminalText`, `WorkbenchLayout`) with zero IO/UI dependencies. OS-facing helpers (`ClipboardPasteFiles`, `CodeEditors`) live in `AgentLauncher.Windows`. WPF wiring and dialogs live in `AgentLauncher.App` (`TerminalCard`, `MainWindow.Embedded.cs`, `MainWindow.Workbench.cs`, `MainWindow.Practical.cs`, `MainWindow.QuickActions.cs`), reusing the existing read-only `WorkspaceInsights` diff viewer and `Readback` pipe protocol.

**Tech Stack:** C# 12 / .NET 8 (`net8.0-windows`), WPF, zero third-party NuGet packages.

## Global Constraints

- `AgentLauncher.Core` must remain free of disk, process, clipboard, and WPF references.
- `Nullable=enable` and `TreatWarningsAsErrors=true` across all projects.
- `WorkbenchActions.Children` count on the workbench top bar must remain `5`.
- Dropped/pasted paths never append `\r` or `\n`; clicked local paths never execute `.exe/.bat/.cmd/.ps1/.msi` binaries.

---

### Task 1: `PW01` — Path Quoting, Terminal File Drop & Clipboard Screenshot/File Paste

**Files:**
- Modify: `src/AgentLauncher.Core/TerminalInput.cs`
- Create: `src/AgentLauncher.Windows/TerminalPasteStore.cs`
- Modify: `src/AgentLauncher.App/TerminalCard.cs`
- Modify: `src/AgentLauncher.App/MainWindow.Embedded.cs`
- Test: `tests/AgentLauncher.TerminalModel.Tests/Program.cs`, `tests/AgentLauncher.Tests/Program.cs`, `src/AgentLauncher.App/EmbeddedUiChecks.cs`

- [x] **Step 1: Add regression unit tests (`ET37` in `TerminalModel.Tests`, `PW01` in `AgentLauncher.Tests`)**
- [ ] **Step 2: Run tests to verify RED**
- [x] **Step 3: Implement `TerminalInput.FormatShellPaths`, `TerminalPasteStore` PNG retention/save helper, `TerminalCard` file drop (`AllowDrop` + `FilesDropped`), and clipboard 3-tier fallback in `MainWindow.Embedded.cs`**
- [x] **Step 4: Verify tests pass (GREEN)**

---

### Task 2: `PW02` — Quiet Pane Git Status Summary, Shared Diff Dialog & Code Editor Discovery

**Files:**
- Create: `src/AgentLauncher.Windows/CodeEditors.cs`
- Modify: `src/AgentLauncher.App/MainWindow.Practical.cs`
- Modify: `src/AgentLauncher.App/MainWindow.Workbench.cs`
- Test: `tests/AgentLauncher.Tests/Program.cs`, `src/AgentLauncher.App/WorkbenchUiChecks.cs`

- [x] **Step 1: Add native & UI regression tests (`PW02`)**
- [x] **Step 2: Implement `CodeEditors` discovery & safe launch arguments (`--goto`), extract `ShowDirectoryChangesAsync` in `MainWindow.Practical.cs`, add non-blocking 8s Git summary refresh and pane menu actions in `MainWindow.Workbench.cs`**
- [x] **Step 3: Verify tests pass (GREEN)**

---

### Task 3: `PW03` — Spatial & Indexed Pane Navigation (`Alt+1..9` / `Ctrl+Alt+Arrow`) + Multi-Pane Broadcast

**Files:**
- Modify: `src/AgentLauncher.Core/WorkbenchLayout.cs`
- Modify: `src/AgentLauncher.App/MainWindow.QuickActions.cs`
- Modify: `src/AgentLauncher.App/MainWindow.Workbench.cs`
- Test: `tests/AgentLauncher.Tests/Program.cs`, `src/AgentLauncher.App/WorkbenchUiChecks.cs`

- [x] **Step 1: Add spatial navigation & broadcast tests (`PW03`)**
- [x] **Step 2: Implement `WorkbenchLayout.NavigateSpatial`, `Alt+1..9` & `Ctrl+Alt+Arrow` workbench handling, and broadcast dialog + `BroadcastToWorkbenchPanesAsync` helper**
- [x] **Step 3: Verify tests pass (GREEN)**

---

### Task 4: `PW04` — Transcript Formatting/Export & Safe Local Path + Line `Ctrl+Click`

**Files:**
- Modify: `src/AgentLauncher.Core/TerminalReadback.cs`
- Modify: `src/AgentLauncher.App/TerminalCard.cs`
- Modify: `src/AgentLauncher.App/MainWindow.Embedded.cs`
- Modify: `src/AgentLauncher.App/MainWindow.Workbench.cs`
- Test: `tests/AgentLauncher.TerminalModel.Tests/Program.cs`, `src/AgentLauncher.App/EmbeddedUiChecks.cs`

- [x] **Step 1: Add link/path detection & transcript formatting tests (`ET38`, `PW04`)**
- [x] **Step 2: Implement `TerminalText.FindLinkAt` (URL + local path with `:line[:col]` / `(line,col)` parsing) & `TerminalText.BuildTranscript`, wire hover/click in `TerminalCard` and safe editor/`explorer /select` + `SaveFileDialog` export in `MainWindow.Embedded.cs` & `MainWindow.Workbench.cs`**
- [x] **Step 3: Verify tests pass (GREEN)**

---

### Task 5: Full Gate, Documentation, PR, CI & Validated Desktop Package

**Files:**
- Modify: `docs/EMBEDDED-TERMINAL.md`
- Modify: `docs/IMPLEMENTATION.md`

- [x] **Step 1: Update `docs/EMBEDDED-TERMINAL.md` and `docs/IMPLEMENTATION.md` (§129)**
- [ ] **Step 2: Run full zero-skip `scripts/test.ps1`, `scripts/build.ps1`, and `scripts/test-production-pane.ps1`**
- [ ] **Step 3: Commit, push, open PR, wait for `gate` CI green, squash-merge into `main`, wait for `main` CI green, rebuild & update desktop shortcut via `scripts/use-validated-preview.ps1 -ReplaceShortcut`**

The handoff included partial implementation and tests. The original PW01 red run has no retained result. Section 129 of `docs/IMPLEMENTATION.md` records the feature checks, local gate results and release-package verification.
