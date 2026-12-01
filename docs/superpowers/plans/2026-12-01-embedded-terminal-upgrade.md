# Embedded Terminal Copy/Paste, TrueColor & UX Upgrade Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Fix embedded terminal copy/paste failures (especially under Chinese IME), add classic `cmd`/WT right-click copy/paste, word/line selection, 256-color & 24-bit TrueColor + underline/inverse rendering, clickable `http/https` links, Win32 IME cursor following, and TUI mouse protocol support.

**Architecture:** Extend `AgentLauncher.Core` (`TerminalCell`, `TerminalColor`, `TerminalScreen`, `TerminalWire`, `TerminalInput`, `TerminalText`) with backward-compatible TrueColor/SGR attributes, variable-length cell wire encoding (`MaxPayload = 524,288`), URL/word/line range helpers, and DEC mouse modes (`?1000/?1002/?1003/?1006`). Upgrade `AgentLauncher.App` (`TerminalCard`, `MainWindow.Embedded`) to unwrap `Key.ImeProcessed`, support full copy/paste/select-all shortcuts, double/triple-click + auto-scroll selection, classic right-click copy/paste (`Shift+Right-click` context menu), `imm32.dll` IME candidate positioning, TrueColor brush caching, `Ctrl+Click` URL opening, and TUI mouse event forwarding.

**Tech Stack:** C# 12, .NET 8 (`net8.0-windows` x64), WPF, Win32 `imm32.dll` P/Invoke (zero third-party NuGet dependencies).

## Global Constraints

- Zero third-party NuGet packages; `Nullable=enable`, `TreatWarningsAsErrors=true`.
- Keep `Keyboard.FocusedElement` on `TerminalCard` so existing `WorkbenchUiChecks` and `QuickActions` focus contracts remain intact.
- Keep normal 16-color `TerminalCell` wire representation at 4 bytes per run; `MaxPayload = 524288`.
- Never execute non-`http`/`https` URIs on link open.
- Never write to real user `%LOCALAPPDATA%\AgentLauncher` during tests; run full `scripts/test.ps1` in isolated `AgentLauncher-tests-*` roots.

---

### Task 1: Core TrueColor, SGR Styles, Mouse Modes & Wire Codec

**Files:**
- Modify: `src/AgentLauncher.Core/TerminalScreen.cs`
- Modify: `src/AgentLauncher.Core/TerminalWire.cs`
- Modify: `src/AgentLauncher.Core/TerminalReadback.cs`
- Test: `tests/AgentLauncher.TerminalModel.Tests/Program.cs`

- [ ] **Step 1: Add failing model & wire tests in `tests/AgentLauncher.TerminalModel.Tests/Program.cs`** covering:
  - 256-color (`38;5;208`, `48;5;17`) and 24-bit RGB (`38;2;12;34;56` and colon `38:2::12:34:56`), plus `SGR 2/4/7/22/24/27/39/49` and `?25l/?25h`.
  - Wire round-trip of extended `TerminalCell` in both `Snapshot` and `Readback`, plus 24,000-cell worst-case distinct TrueColor snapshot staying `<= TerminalWire.MaxPayload`.
  - DEC mouse modes `?1000h/l`, `?1002h/l`, `?1003h/l`, `?1006h/l` reflected in `TerminalSnapshot`.
- [ ] **Step 2: Run `dotnet run --project tests/AgentLauncher.TerminalModel.Tests/AgentLauncher.TerminalModel.Tests.csproj -c Release`** and verify RED failure.
- [ ] **Step 3: Implement `TerminalColor`, `TerminalStyle`, extended `TerminalCell`, SGR/mouse parsing in `TerminalScreen.cs`, validation in `TerminalReadback.cs`, and variable-length trailer encoding in `TerminalWire.cs`.**
- [ ] **Step 4: Re-run `TerminalModel.Tests` and verify GREEN pass.**

---

### Task 2: Core Word/Line Selection Ranges, URL Detection & TUI Mouse Input Encoding

**Files:**
- Modify: `src/AgentLauncher.Core/TerminalReadback.cs`
- Modify: `src/AgentLauncher.Core/TerminalInput.cs`
- Test: `tests/AgentLauncher.TerminalModel.Tests/Program.cs`

- [ ] **Step 1: Add failing tests in `tests/AgentLauncher.TerminalModel.Tests/Program.cs`** covering:
  - `TerminalText.WordRange` (identifiers, paths, CJK vs spaces/punctuation) and `TerminalText.LineRange`.
  - `TerminalText.FindUrlAt` across single-line and wrapped multi-line `https://` URLs with trailing punctuation stripping (`).,]`).
  - `TerminalInput.Mouse` SGR (`\x1b[<0;10;5M`, `\x1b[<0;10;5m`, wheel `64`/`65`) and legacy X10/normal encoding.
- [ ] **Step 2: Run `TerminalModel.Tests` and verify RED failure.**
- [ ] **Step 3: Implement `WordRange`, `LineRange`, `FindUrlAt` in `TerminalText` (`TerminalReadback.cs`) and `TerminalMouseAction` / `TerminalInput.Mouse` in `TerminalInput.cs`.**
- [ ] **Step 4: Re-run `TerminalModel.Tests` and verify GREEN pass.**

---

### Task 3: WPF `TerminalCard` & `MainWindow.Embedded` Full Upgrade

**Files:**
- Modify: `src/AgentLauncher.App/TerminalCard.cs`
- Modify: `src/AgentLauncher.App/MainWindow.Embedded.cs`
- Modify: `src/AgentLauncher.App/EmbeddedUiChecks.cs`
- Modify: `docs/EMBEDDED-TERMINAL.md`

- [ ] **Step 1: Add failing WPF checks in `src/AgentLauncher.App/EmbeddedUiChecks.cs`** covering:
  - `Key.ImeProcessed` (`e.ImeProcessedKey = Key.C / Key.V / Key.F`) triggering Copy, Paste, and Search under Chinese IME.
  - `Ctrl+Insert` copy, `Shift+Insert` & `Ctrl+Shift+V` paste, `Ctrl+Shift+A` select-all.
  - Double-click word selection, triple-click line selection, classic right-click copy (when selected) & right-click paste (when unselected).
  - TrueColor + underline/inverse rendering (`BrushForCell`), `Ctrl+Click` URL detection, and TUI mouse forwarding vs `Shift` local selection override.
- [ ] **Step 2: Run WPF checks to verify RED failure.**
- [ ] **Step 3: Implement `TerminalCard.cs` (key unwrapping, shortcuts, double/triple-click, drag auto-scroll, classic right-click + `Shift+Right-click` menu, TrueColor 256/RGB brush cache + underline/inverse/dim drawing, URL hover + `Ctrl+Click`, TUI mouse forwarding, `imm32.dll` IME cursor window positioning & inline pre-edit) and update `MainWindow.Embedded.cs` (remove duplicate `PreviewKeyDown` handler, wire `SelectAll` / `OpenLink` / `OpenFolder` toolbar & context menu items) and `docs/EMBEDDED-TERMINAL.md`.**
- [ ] **Step 4: Run `TerminalModel.Tests`, `--ui-check`, and `--embedded-check` to verify GREEN pass.**

---

### Task 4: Full Gate Verification, PR, Merge, CI Green & Desktop Shortcut Replacement

**Files:**
- Modify: `docs/IMPLEMENTATION.md`

- [ ] **Step 1: Run full unskipped `scripts/test.ps1` and `scripts/test-production-pane.ps1`, record §126 in `docs/IMPLEMENTATION.md`, verify `git diff --check`.**
- [ ] **Step 2: Commit, push branch, create PR, wait for PR `gate` CI green, merge to `main`, wait for `main` CI green.**
- [ ] **Step 3: Checkout `main`, run `scripts/build.ps1` and `scripts/use-validated-preview.ps1 -ReplaceShortcut`, and smoke-test real launch + clean exit.**
