# Task 1 报告：窗格双段标题

## 状态

DONE_WITH_CONCERNS

## 实现

- `WorkbenchPaneView` 新增 `TitleProjectText`。
- 窗格标题拆为 Agent 主标题、` · ` 分隔符、项目短名副标题。
- 主标题使用 `Ink`、`SemiBold`、单行；副标题使用 `Muted`、单行和 `CharacterEllipsis`。
- `RefreshPaneChrome` 分别填充 `plan.Name` 与 `ProjectName(plan.Cwd)`，两段均提供 `Name + "\n" + Cwd` ToolTip。
- 保留 `{plan.Name} 标题`、`{plan.Name} 窗格` Automation 名。
- 未改 `TerminalAppearance.PaneTitle`、`QuietButton`、`LegacyWorkspace`、`LaunchItem`，也未涉及工具条或连接提示。

## TDD 证据

1. RED：先在 `WorkbenchUiChecks.cs` 添加长项目目录下的 Agent 主标题、副标题、单行与省略断言，并扩展 ACC-U07 单行断言。
2. 运行：
   `dotnet publish src/AgentLauncher.App/AgentLauncher.App.csproj -c Release -p:DefineConstants=INTEGRATION_TESTS -o artifacts/test-runtime --nologo -m:1`
3. 预期失败：`CS1061`，`WorkbenchPaneView` 不包含 `TitleProjectText`。
4. GREEN：实现双段标题后，相同 App 发布成功，0 warning / 0 error。
5. 补齐与 `scripts/test.ps1` 相同的 Worker 测试产物后运行 `--ui-check`。完整流程通过全部 Workbench 检查，因此新增标题检查与更新后的 ACC-U07 检查均通过。

## 验证限制

- 第一次 `--ui-check` 因仅发布 App、运行目录缺少 Worker，在基础健康检查处停止；补发 Worker 后解决。
- 补齐 Worker 后，完整 UI 流程在通过 Workbench 检查后，于既有 Simple UI 检查 `ACC-U07 direct launch is ready with an explicit folder` 失败。失败发生在目标标题检查之后，未发现与本任务改动相关的证据。
- `git diff --check` 通过。

## 自审

- 改动限定在任务指定的两个源文件及允许随首个提交纳入的 spec/plan。
- 标题身份顺序、样式、ToolTip 和 Automation 命名符合 brief。
- 未发现空引用、编译告警或越界改动。

## 提交

- `8148105 Polish workbench pane titles to lead with agent names.`

## 审查修复

- 将标题行从横向 `StackPanel` 改为三列 `Grid`：Agent 标题和分隔符使用 `Auto`，项目标题使用 `*`，从而约束 `TitleProjectText` 并允许 `CharacterEllipsis` 生效。
- 标题 UI 检查新增父级 `Grid`、三列宽度及项目标题位于第三列的断言；保留 `CharacterEllipsis` 和单行断言。
- 删除新标题检查后重复连续的 `ResetWorkbenchForChecks()`。

## 审查修复验证

- RED：发布 App 与 Worker 后运行 `AgentLauncher.App.exe --ui-check`，新检查按预期失败于 `workbench pane title leads with the agent name when the project folder is long`。
- GREEN：再次以 `INTEGRATION_TESTS` 发布 App 与 Worker 到 `artifacts/test-runtime`，均成功，0 warning / 0 error。
- 完整 `--ui-check` 中 Workbench 标题检查及后续 Workbench 布局检查全部通过。
- 完整流程随后仍失败于既有检查 `ACC-U07 direct launch is ready with an explicit folder`；该失败位于本任务覆盖检查之后，与标题布局改动无关。
