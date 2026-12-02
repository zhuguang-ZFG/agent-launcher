# Agent 自动识别、自定义模板、同项目多开与极简工作台升级实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 实现启动自动扫描识别本机全部常见 AI CLI、支持自由新增自定义 Agent 模板、支持同项目多 Agent 直接选择「共用同一文件夹 / 独立 Git worktree」、默认开启内置工作台终端并支持字号缩放/清屏与伴随命令行窗格，同时保持界面优美、干净、克制。

**Architecture:** 在 `AgentLauncher.Core` 扩展内置 Agent 目录并引入 `CustomAgentTemplate`、`Slot.DirectoryModeOverride` 与 `Configuration.EmbeddedTerminal = true` 默认值；在 `AgentLauncher.Windows` 扩展常见安装路径、实现结构化安全 `.cmd` 包装器解析及按项目混合目录模式准备；在 `AgentLauncher.App` 以 Linear/Warp 极简风格升级起步页环境条、三段式项目卡片、底部终端切换、内嵌终端缩放/清屏与工作台伴随命令行窗格。

**Tech Stack:** .NET 8 (`net8.0-windows` x64), C# 12, WPF (零第三方 NuGet 依赖), ConPTY, Win32 Job Objects.

## Global Constraints

- 零第三方 NuGet 包依赖；保持 `Nullable=enable` 与 `TreatWarningsAsErrors=true` 零警告通过。
- 严格遵守安全边界：全部进程创建走结构化参数数组，不拼接 `cmd /c`；`.cmd` 包装器仅允许单目标转发。
- 保持 UI 极简克制：项目行主操作保持紧凑单行（高度 `<= 80 DIP`）、对齐的 Agent 下拉框、文字对比度 `>= 4.5:1`，且保留 `ChooseProject(10) -> 项目行(20..) -> LaunchButton(80) -> Settings(90)` 键盘焦点流。

---

### Task 1: Core 与 Windows 层目录扩展、自定义模板、通用 `.cmd` 解析与混合目录模式

**Files:**
- Modify: `src/AgentLauncher.Core/Models.cs`
- Modify: `src/AgentLauncher.Windows/Services.cs`
- Modify: `src/AgentLauncher.Windows/WorkspacePreparer.cs`
- Modify: `tests/AgentLauncher.Tests/Program.cs`

**Interfaces:**
- Produces:
  - `CustomAgentTemplate` (`Id`, `Name`, `Executable`, `Arguments`), `Configuration.CustomAgents`
  - `Agents.SyncCustom(IEnumerable<CustomAgentTemplate>?)`, `Agents.AllWithCustom()`, `Agents.NormalizeId(string)`
  - `Slot.DirectoryModeOverride` (`null | "shared" | "isolated"`), `Configuration.EmbeddedTerminal = true`
  - `Commands.InstallSearchDirs()`, `Commands.Resolve(string agentId, AgentProfile profile)`, `Commands.FindShell()`

- [ ] **Step 1: 在 `tests/AgentLauncher.Tests/Program.cs` 编写失败测试（`AD01`–`AD03`）并更新退役列表断言**
- [ ] **Step 2: 运行 `dotnet run --project tests/AgentLauncher.Tests/AgentLauncher.Tests.csproj -c Release --nologo` 验证 RED 失败**
- [ ] **Step 3: 实现 `Models.cs`、`Services.cs` 与 `WorkspacePreparer.cs`**
- [ ] **Step 4: 运行 `AgentLauncher.Tests` 验证全部原生测试 GREEN 通过**

---

### Task 2: WPF `TerminalCard` 字号缩放（`75%–200%`）与清屏（`Ctrl+L`）

**Files:**
- Modify: `src/AgentLauncher.App/TerminalCard.cs`
- Modify: `src/AgentLauncher.App/MainWindow.Embedded.cs`
- Modify: `src/AgentLauncher.App/EmbeddedUiChecks.cs`

**Interfaces:**
- Produces:
  - `TerminalCard.ZoomPercent`, `CurrentCellWidth`, `CurrentCellHeight`, `CurrentFontSize`, `SetZoom(int)`, `StepZoom(int)`, `ResetZoom()`, `ClearScreen()`, `ZoomChanged`

- [ ] **Step 1: 在 `EmbeddedUiChecks.cs` 添加 `ET29` 缩放网格计算、快捷键缩放重置与 `Ctrl+L` 清屏失败测试**
- [ ] **Step 2: 构建测试版 `AgentLauncher.App` 验证 RED 失败**
- [ ] **Step 3: 在 `TerminalCard.cs` 与 `MainWindow.Embedded.cs` 实现动态缩放、清屏与精简清爽工具条**
- [ ] **Step 4: 运行 `TerminalModel.Tests` 与定向 UI 检查验证 GREEN**

---

### Task 3: 极简清爽起步页（自动扫描就绪、自定义模板、同项目多开模式选择、底部终端切换）与工作台伴随命令行

**Files:**
- Modify: `src/AgentLauncher.App/MainWindow.xaml`
- Modify: `src/AgentLauncher.App/MainWindow.xaml.cs`
- Modify: `src/AgentLauncher.App/MainWindow.Projects.cs`
- Modify: `src/AgentLauncher.App/MainWindow.Workbench.cs`
- Modify: `src/AgentLauncher.App/ExternalProjectsUiChecks.cs`
- Modify: `src/AgentLauncher.App/UiMultipaneChecks.cs`
- Modify: `src/AgentLauncher.App/WorkbenchUiChecks.cs`

**Interfaces:**
- Consumes: Task 1 & Task 2 新增模型、命令解析与终端缩放能力
- Produces:
  - 起步页单行静默本机环境条 + `＋ 自定义 Agent` 弹窗
  - 起步页项目行状态胶囊、带就绪标记的下拉项模板、`⋯` 菜单置顶「在此项目再加一个 Agent…」（支持选共用文件夹或独立 worktree）
  - 起步页底部「内置工作台 / 外置终端」一键胶囊切换
  - 工作台顶栏 `>_ 命令行` 与窗格菜单「在此目录打开命令行」

- [ ] **Step 1: 在 `WorkbenchUiChecks.cs` / `ExternalProjectsUiChecks.cs` / `UiMultipaneChecks.cs` 编写失败测试与更新默认内置终端断言**
- [ ] **Step 2: 构建并验证 RED 失败**
- [ ] **Step 3: 实现极简 UI、自动扫描刷新、自定义模板弹窗、同项目加 Agent 弹窗、终端切换与伴随命令行窗格**
- [ ] **Step 4: 运行 `--ui-check`（含全部 5 组主题/字号对比度与几何检查）及 `--embedded-check` 验证 GREEN**

---

### Task 4: 文档同步、无跳过全量门禁、PR 合并 CI 变绿与替换桌面快捷方式

**Files:**
- Modify: `docs/EMBEDDED-TERMINAL.md`
- Modify: `docs/IMPLEMENTATION.md`

- [ ] **Step 1: 更新 `docs/EMBEDDED-TERMINAL.md` 与 `docs/IMPLEMENTATION.md`（§127）**
- [ ] **Step 2: 无跳过完整执行 `scripts/test.ps1`、`scripts/build.ps1` 与 `scripts/test-production-pane.ps1`**
- [ ] **Step 3: 提交推送创建 PR，等待 PR CI 与合并后 `main` CI 全绿**
- [ ] **Step 4: 切回 `main` 构建正式包，运行 `scripts/use-validated-preview.ps1 -ReplaceShortcut` 更新桌面快捷方式并实测拉起退出**
