# 内置工作台 Chrome 打磨（第一刀）Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 内置工作台窗格标题以 Agent 为主、项目短名为辅；终端工具条启用态用 `ToolbarButton` 提高暗色对比度；连接中显示中央「正在连接…」占位。

**Architecture:** 仅改显示层。`WorkbenchPaneView` 增加副标题 `TextBlock`；`PaneView` 增加连接占位控件并在 `ConnectEmbeddedAsync` 显隐；`OpenEmbedded` 的 `Tool` 改用 `ToolbarButton`。断言加在 `WorkbenchUiChecks.cs`，随现有 `--ui-check` 跑。

**Tech Stack:** C# / WPF (.NET 8)、现有 `INTEGRATION_TESTS` UiChecks、`scripts/test.ps1` / 聚焦 UI 发布运行。

## Global Constraints

- 范围档位 A：只做标题双段、工具条对比度、连接占位（见 `docs/superpowers/specs/2026-11-30-workbench-chrome-polish-design.md`）。
- 不改 `TerminalAppearance.PaneTitle`、全局 `QuietButton`、遗留壳、主题令牌全局收口、`LaunchItem` 结构。
- Automation 名保持 `{plan.Name} 标题` / `{plan.Name} 窗格` / `{plan.Name} 终端`。
- 中文 UI；路径与 Agent 名原文。
- 四空格缩进、file-scoped namespace、warnings-as-errors。

---

## File map

| 文件 | 职责 |
| --- | --- |
| `src/AgentLauncher.App/MainWindow.Workbench.cs` | `WorkbenchPaneView.TitleProjectText`；`CreateWorkbenchPane` 双段标题；`RefreshPaneChrome` |
| `src/AgentLauncher.App/MainWindow.Embedded.cs` | `PaneView.ConnectingHint`；`Tool`→`ToolbarButton`；连接显隐 |
| `src/AgentLauncher.App/WorkbenchUiChecks.cs` | 三项行为断言；更新 `TitleText` 单行断言若需覆盖副标题 |
| `docs/UI-DESIGN.md` | 补一行现行窗格 chrome 约定 |
| `docs/IMPLEMENTATION.md` | 记本刀与验证结果 |
| `docs/superpowers/specs/2026-11-30-workbench-chrome-polish-design.md` | 已存在；实现前若未入库则随首个 commit 一并加入 |

---

### Task 1: 窗格双段标题

**Files:**
- Modify: `src/AgentLauncher.App/MainWindow.Workbench.cs`（`WorkbenchPaneView`、`CreateWorkbenchPane`、`RefreshPaneChrome`）
- Modify: `src/AgentLauncher.App/WorkbenchUiChecks.cs`
- Test: 同 `WorkbenchUiChecks.cs`（随 App `--ui-check`）

**Interfaces:**
- Consumes: `LaunchItem.Name`、`LaunchItem.Cwd`、现有 `ProjectName(string)`
- Produces: `WorkbenchPaneView.TitleText` = Agent 主标题；`WorkbenchPaneView.TitleProjectText` = 项目短名副标题；ToolTip 在标题行容器或主标题上为 `Name + "\n" + Cwd`

- [ ] **Step 1: 写失败断言（标题身份）**

在 `WorkbenchUiChecks.cs` 里、`EnterWorkbench(entries)` 且 `UpdateLayout` 之后（约现有「workbench hosts real terminal cards」断言附近）插入：

```csharp
ResetWorkbenchForChecks();
var longDir = System.IO.Path.Combine(Store.Root, "AgentLauncher-tests-ui-" + new string('a', 48));
System.IO.Directory.CreateDirectory(longDir);
var longPlan = new LaunchItem(
    Guid.NewGuid(), Guid.NewGuid(), 1, "可读Agent", longDir,
    new WorkspaceIdentity(longDir, "workbench-long"), false,
    new CommandSpec("fixture.exe", [], "exe"), ResourcePolicy.AgentBudget);
EnterWorkbench([longPlan]);
await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
var longPane = workbenchPanes.Single(pane => pane.Id == longPlan.Id);
check("workbench pane title leads with the agent name when the project folder is long",
    longPane.TitleText.Text == "可读Agent"
    && longPane.TitleProjectText.Text == ProjectName(longDir)
    && longPane.TitleText.TextWrapping == TextWrapping.NoWrap
    && longPane.TitleProjectText.TextWrapping == TextWrapping.NoWrap
    && longPane.TitleProjectText.TextTrimming == TextTrimming.CharacterEllipsis);
ResetWorkbenchForChecks();
```

并把约 709 行附近的旧断言：

```csharp
check("ACC-U07 terminal titles keep long project names on one line",
    workbenchPanes.All(pane => pane.TitleText.TextWrapping == TextWrapping.NoWrap));
```

改为同时覆盖副标题：

```csharp
check("ACC-U07 terminal titles keep agent and project names on one line",
    workbenchPanes.All(pane =>
        pane.TitleText.TextWrapping == TextWrapping.NoWrap
        && pane.TitleProjectText.TextWrapping == TextWrapping.NoWrap));
```

- [ ] **Step 2: 跑 UI 检查确认失败**

```powershell
cd D:\Users\pj\agent-launcher
powershell -NoProfile -File scripts/build.ps1
$env:AGENT_LAUNCHER_TEST_ROOT = Join-Path $env:TEMP ('AgentLauncher-tests-ui-chrome-' + [guid]::NewGuid().ToString('N'))
$report = Join-Path (Get-Location) 'artifacts/ui'
New-Item -ItemType Directory -Path $report -Force | Out-Null
# 若需 INTEGRATION_TESTS 产物：先按 scripts/test.ps1 同样 publish App 到 artifacts/test-runtime
$runtime = Join-Path (Get-Location) 'artifacts/test-runtime'
dotnet publish src/AgentLauncher.App/AgentLauncher.App.csproj -c Release -p:DefineConstants=INTEGRATION_TESTS -o $runtime --nologo -m:1
$p = Start-Process (Join-Path $runtime 'AgentLauncher.App.exe') -WindowStyle Hidden -ArgumentList '--ui-check',('"'+$report+'"') -PassThru
if (-not $p.WaitForExit(120000)) { $p.Kill(); throw 'UI check timed out' }
```

Expected: 失败，原因含缺少 `TitleProjectText` 或 `TitleText.Text` 仍为旧拼接 / 不等于 `可读Agent`。

- [ ] **Step 3: 实现双段标题**

在 `WorkbenchPaneView` 增加字段：

```csharp
public required TextBlock TitleProjectText;
```

在 `CreateWorkbenchPane` 中，将单一 `titleText` 填充改为标题行内 `StackPanel`/`DockPanel` 两段（Agent 在左、项目在右可收缩）。推荐结构：

```csharp
var titleText = new TextBlock
{
    FontSize = 12,
    FontWeight = FontWeights.SemiBold,
    VerticalAlignment = VerticalAlignment.Center,
    TextWrapping = TextWrapping.NoWrap,
    Margin = new Thickness(0, 0, 0, 0)
};
titleText.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
var titleSep = new TextBlock
{
    Text = " · ",
    FontSize = 12,
    VerticalAlignment = VerticalAlignment.Center
};
titleSep.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
var titleProject = new TextBlock
{
    FontSize = 12,
    VerticalAlignment = VerticalAlignment.Center,
    TextTrimming = TextTrimming.CharacterEllipsis,
    TextWrapping = TextWrapping.NoWrap,
    Margin = new Thickness(0, 0, 8, 0)
};
titleProject.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
var titleRow = new StackPanel
{
    Orientation = Orientation.Horizontal,
    VerticalAlignment = VerticalAlignment.Center
};
titleRow.Children.Add(titleText);
titleRow.Children.Add(titleSep);
titleRow.Children.Add(titleProject);
// titleDock 的 LastChildFill 子项改为 titleRow（不再直接 Add titleText）
```

`WorkbenchPaneView` 初始化时 `TitleText = titleText`、`TitleProjectText = titleProject`。

`RefreshPaneChrome` 改为：

```csharp
pane.TitleText.Text = pane.Plan.Name;
pane.TitleProjectText.Text = ProjectName(pane.Plan.Cwd);
var tip = pane.Plan.Name + "\n" + pane.Plan.Cwd;
pane.TitleText.ToolTip = tip;
pane.TitleProjectText.ToolTip = tip;
```

Automation 名仍设在 `titleBar` / `root` 上：`plan.Name + " 标题"` 等，不变。

- [ ] **Step 4: 再跑 UI 检查确认标题相关通过**

同 Step 2 命令。Expected: 新标题断言通过；无因 `TitleProjectText` 编译/空引用失败。

- [ ] **Step 5: Commit**

```powershell
cd D:\Users\pj\agent-launcher
git add src/AgentLauncher.App/MainWindow.Workbench.cs src/AgentLauncher.App/WorkbenchUiChecks.cs docs/superpowers/specs/2026-11-30-workbench-chrome-polish-design.md docs/superpowers/plans/2026-11-30-workbench-chrome-polish.md
git commit -m @"
Polish workbench pane titles to lead with agent names.

"@
```

---

### Task 2: 终端工具条改用 ToolbarButton

**Files:**
- Modify: `src/AgentLauncher.App/MainWindow.Embedded.cs`（`Tool` 局部函数，约 168–172 行）
- Modify: `src/AgentLauncher.App/WorkbenchUiChecks.cs`

**Interfaces:**
- Consumes: `App.xaml` 中已有 `ToolbarButton` Style
- Produces: `OpenEmbedded` 创建的五个工具按钮 `Style == ToolbarButton`；`Reconnect` 仍可 `IsEnabled=false`

- [ ] **Step 1: 写失败断言（工具条样式）**

在 Task 1 的 long-plan 块之后或任意 `EnterWorkbench` 且已有 `embeddedViews` 的稳定点加入：

```csharp
ResetWorkbenchForChecks();
var toolPlan = FakePlan(1, "工具条甲");
EnterWorkbench([toolPlan]);
await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
var toolView = embeddedViews[toolPlan.Id];
var toolButtons = ReviewFind<Button>(toolView.Tab.Content as DependencyObject ?? toolView.Card)
    .Where(button => button.Content is string label
        && (label == "复制" || label == "粘贴" || label == "搜索" || label == "回到最新" || label == "重新连接"))
    .ToArray();
// Tab.Content 可能已 TakeEmbeddedContent 挪到窗格 Body：从窗格根查找
if (toolButtons.Length == 0)
{
    var paneRoot = workbenchPanes.Single(pane => pane.Id == toolPlan.Id).Root;
    toolButtons = ReviewFind<Button>(paneRoot)
        .Where(button => button.Content is string label
            && (label == "复制" || label == "粘贴" || label == "搜索" || label == "回到最新" || label == "重新连接"))
        .ToArray();
}
check("workbench terminal tools use ToolbarButton for readable enabled contrast",
    toolButtons.Length == 5
    && toolButtons.All(button => Equals(button.Style, FindResource("ToolbarButton"))));
ResetWorkbenchForChecks();
```

若 `ReviewFind` 签名需要 `DependencyObject`，使用窗格 `Root` 路径即可（`TakeEmbeddedContent` 后工具条在 `Body` 内）。

- [ ] **Step 2: 跑 UI 检查确认失败**

同 Task 1 Step 2。Expected: 失败，因按钮仍是 `QuietButton`。

- [ ] **Step 3: 最小实现**

将 `MainWindow.Embedded.cs` 中：

```csharp
var button=new Button{Content=title,ToolTip=help,Style=(Style)FindResource("QuietButton"),MinHeight=24,FontSize=12,Margin=new Thickness(2,1,2,1),Padding=new Thickness(8,2,8,2)};
```

改为：

```csharp
var button=new Button{Content=title,ToolTip=help,Style=(Style)FindResource("ToolbarButton"),MinHeight=24,FontSize=12,Margin=new Thickness(2,1,2,1),Padding=new Thickness(8,2,8,2)};
```

不要改 `QuietButton` 资源定义；不要改窗格标题栏「中断」「⋯」。

- [ ] **Step 4: 再跑 UI 检查**

Expected: 工具条断言通过。

- [ ] **Step 5: Commit**

```powershell
git add src/AgentLauncher.App/MainWindow.Embedded.cs src/AgentLauncher.App/WorkbenchUiChecks.cs
git commit -m @"
Use ToolbarButton on embedded terminal tool strips.

"@
```

---

### Task 3: 连接中中央占位

**Files:**
- Modify: `src/AgentLauncher.App/MainWindow.Embedded.cs`（`PaneView`、`OpenEmbedded`、`ConnectEmbeddedAsync`）
- Modify: `src/AgentLauncher.App/WorkbenchUiChecks.cs`
- Modify: `src/AgentLauncher.App/MainWindow.Workbench.cs`（仅当退出 overlay 显示时需强制隐藏连接提示——若提示挂在 embedded body 上，在 `SetWorkbenchPaneStatus` 退出分支调用隐藏即可）

**Interfaces:**
- Consumes: `PaneView.Status`、`ConnectEmbeddedAsync` 生命周期
- Produces: `PaneView.ConnectingHint`（`FrameworkElement`，文案「正在连接…」）；`SetConnectingHint(PaneView view, bool visible)` 或等价私有方法

- [ ] **Step 1: 写失败断言**

```csharp
ResetWorkbenchForChecks();
var connectPlan = FakePlan(1, "连接甲");
EnterWorkbench([connectPlan]); // OpenEmbedded(..., connect: false) 路径为主
await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
var connectView = embeddedViews[connectPlan.Id];
var connectPane = workbenchPanes.Single(pane => pane.Id == connectPlan.Id);
// connect:false 时不应显示中央连接占位
check("workbench does not show connecting hint when embedded host is not connecting",
    connectView.ConnectingHint.Visibility != Visibility.Visible);

// 模拟进入连接中
connectView.Status.Text = "正在连接…";
typeof(MainWindow).GetMethod("SetConnectingHint", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
    ?.Invoke(this, [connectView, true]);
// 若采用 public/internal 测试钩子更干净：在 #if INTEGRATION_TESTS 下提供 ShowConnectingHintForChecks
#if INTEGRATION_TESTS
ShowConnectingHintForChecks(connectView, true);
#endif
await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
check("workbench shows centered connecting hint while status is connecting",
    connectView.ConnectingHint.Visibility == Visibility.Visible
    && connectView.ConnectingHint is FrameworkElement hint
    && ReviewFind<TextBlock>(hint).Any(t => t.Text == "正在连接…"));

SetWorkbenchPaneStatusForChecks(connectPlan.Id, WorkbenchPaneStatus.Exited, "已退出");
await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
check("exited overlay hides the connecting hint",
    connectPane.ExitOverlay.Visibility == Visibility.Visible
    && connectView.ConnectingHint.Visibility != Visibility.Visible);
ResetWorkbenchForChecks();
```

优先在 `MainWindow.Embedded.cs` 增加：

```csharp
#if INTEGRATION_TESTS
private void ShowConnectingHintForChecks(PaneView view, bool visible) => SetConnectingHint(view, visible);
#endif
```

避免反射。

- [ ] **Step 2: 跑 UI 检查确认失败**

Expected: 编译失败或断言失败（尚无 `ConnectingHint`）。

- [ ] **Step 3: 实现连接占位**

`PaneView` 增加：

```csharp
public required FrameworkElement ConnectingHint;
```

因现有 `new PaneView { ... }` 初始化器没有 `required` 字段习惯——若当前字段多为非 required，保持一致：

```csharp
public FrameworkElement ConnectingHint = new Border { Visibility = Visibility.Collapsed };
```

在 `OpenEmbedded` 构建 `body`/`dock` 时，于 `card` 同级上层加入居中提示（`Grid` 包一层最清晰）：

```csharp
var connectingText = new TextBlock
{
    Text = "正在连接…",
    FontSize = 13,
    HorizontalAlignment = HorizontalAlignment.Center,
    VerticalAlignment = VerticalAlignment.Center
};
connectingText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
var connectingHint = new Border
{
    Child = connectingText,
    Visibility = Visibility.Collapsed,
    IsHitTestVisible = false,
    HorizontalAlignment = HorizontalAlignment.Stretch,
    VerticalAlignment = VerticalAlignment.Stretch
};
AutomationProperties.SetName(connectingHint, plan.Name + " 连接中");
var stage = new Grid();
stage.Children.Add(card);
stage.Children.Add(connectingHint);
// 原 dock 中 Add(card) 改为 Add(stage)；scroll 仍 Dock Right
```

`PaneView` 赋值 `ConnectingHint = connectingHint`。

私有方法：

```csharp
private static void SetConnectingHint(PaneView view, bool visible)
{
    view.ConnectingHint.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
}
```

`ConnectEmbeddedAsync`：

```csharp
view.Finished = false;
view.Reconnect.IsEnabled = false;
view.Status.Text = "正在连接…";
SetConnectingHint(view, true);
try
{
    // ... existing connect ...
    view.Status.Text = /* success path */;
    SetConnectingHint(view, false);
    // ... pump ...
}
catch (...)
{
    view.Status.Text = "终端连接已结束或无法建立。" + e.Message;
}
finally
{
    SetConnectingHint(view, false);
    view.Client = null;
    view.Finished = true;
    view.Reconnect.IsEnabled = !view.Stop.IsCancellationRequested;
}
```

`OpenEmbedded(..., connect: false)`：**不要**调用 `SetConnectingHint(view, true)`。

在 `SetWorkbenchPaneStatus` 当 `exited` 时：

```csharp
if (exited && embeddedViews.TryGetValue(pane.Id, out var embedded))
    SetConnectingHint(embedded, false);
```

- [ ] **Step 4: 再跑 UI 检查**

Expected: 连接占位三项断言通过。

- [ ] **Step 5: Commit**

```powershell
git add src/AgentLauncher.App/MainWindow.Embedded.cs src/AgentLauncher.App/MainWindow.Workbench.cs src/AgentLauncher.App/WorkbenchUiChecks.cs
git commit -m @"
Show a centered connecting hint on embedded terminal panes.

"@
```

---

### Task 4: 文档同步与整包验证

**Files:**
- Modify: `docs/UI-DESIGN.md`（「当前比例与布局」列表）
- Modify: `docs/IMPLEMENTATION.md`（文首附近或新小节记本刀）

**Interfaces:**
- Consumes: Task 1–3 已合并行为
- Produces: 文档与 `artifacts/ui/ui-checks.json` 一致叙述

- [ ] **Step 1: 更新 UI-DESIGN.md**

在「当前比例与布局（2026-11-30）」列表中终端工具条那一条后追加（或改写该条）：

```markdown
- 内置窗格标题以 Agent 名（`plan.Name`）为主、项目文件夹短名为辅并可截断；完整路径放 ToolTip。终端工具条按钮使用 `ToolbarButton`（Ink 前景）；连接中在终端内容区中央显示「正在连接…」，与已退出 overlay 互斥。
```

- [ ] **Step 2: 跑完整或 UI 聚焦验证并记 IMPLEMENTATION.md**

优先完整：

```powershell
cd D:\Users\pj\agent-launcher
powershell -NoProfile -File scripts/test.ps1
```

Expected: exit 0。若时间受限，至少 publish + `--ui-check` 与既有 embedded 检查通过，并在 IMPLEMENTATION 写明未跑全量。

在 `docs/IMPLEMENTATION.md` 文首「最新已记录实现」段落后增加短节，例如：

```markdown
## 工作台 Chrome 第一刀（2026-11-30）

按 [workbench-chrome-polish-design](superpowers/specs/2026-11-30-workbench-chrome-polish-design.md)：窗格标题 Agent 主/项目副、终端工具条 `ToolbarButton`、连接中央占位。验证：`scripts/test.ps1` exit 0（或写明实际命令与 `artifacts/ui/ui-checks.json`）。未改外置 WT 标题与全局 QuietButton。
```

- [ ] **Step 3: Commit**

```powershell
git add docs/UI-DESIGN.md docs/IMPLEMENTATION.md
git commit -m @"
Document workbench chrome polish and verification.

"@
```

---

## Spec coverage self-check

| Spec 节 | Task |
| --- | --- |
| §3 窗格标题 | Task 1 |
| §4 工具条对比度 | Task 2 |
| §5 连接占位 | Task 3 |
| §7 测试要求 | Task 1–3 断言 + Task 4 跑检 |
| §8 文档 | Task 4 |
| 非目标 | Global Constraints；计划中无对应实现步骤 |

## Placeholder / consistency scan

- 无 TBD；`ShowConnectingHintForChecks` 仅 `#if INTEGRATION_TESTS`。
- `TitleText` / `TitleProjectText` 命名在 Tasks 与断言中一致。
- `ToolbarButton` 资源键与 `App.xaml` 现有键一致。
