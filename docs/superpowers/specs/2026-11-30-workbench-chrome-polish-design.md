# 内置工作台窗格 Chrome 打磨（第一刀）

- 日期：2026-11-30
- 状态：待用户审阅
- 范围档位：A（最小定点修）
- 文档：`docs/superpowers/specs/2026-11-30-workbench-chrome-polish-design.md`

## 1. 目标

提升内置工作台窗格在暗色/浅色下的**可辨识度**与**连接反馈**，不改产品 IA、不改启动与资源策略。

成功标准：

1. 多个窗格并排时，一眼能分清各自的 Agent；长项目路径不会把 Agent 名裁掉。
2. 终端工具条启用态在暗色主题下可读，不再像禁用按钮。
3. 连接中窗格中央有明确「正在连接…」占位，连上或失败后消失。

## 2. 约束与非目标

约束：

- 只改内置工作台 / 内嵌终端的显示层（主要是 `MainWindow.Workbench.cs`、`MainWindow.Embedded.cs`，必要时极小量 `App.xaml` 若必须新增样式键）。
- 保持现有 Automation 命名习惯：`{plan.Name} 标题`、`{plan.Name} 窗格`、`{plan.Name} 终端` 等，避免无意义地打断 UiChecks。
- 中文 UI；路径与 Agent 名保持原文。
- 克制动效；不引入第三方 UI 库。

非目标（明确不做）：

- 主题令牌全局收口、`ApplyTheme` 字面量迁移、`TaskReviewWindow` 硬编码色。
- 「更多」菜单扁平化、遗留 `LegacyWorkspace` 拆除。
- 更新或废弃 `docs/prototype.html`。
- 外置 Windows Terminal 标题（`TerminalAppearance.PaneTitle`）。
- 起步页项目行长名布局、「运行中的项目」行文案格式。
- 改变 `LaunchItem` 数据结构或启动管道。

## 3. 窗格标题

### 3.1 现状问题

`RefreshPaneChrome` 使用单行：

```text
ProjectName(plan.Cwd) · plan.Name
```

`TitleText` 带 `CharacterEllipsis`。当 `Cwd` 文件夹名很长（常见于测试临时目录）时，末尾的 `plan.Name`（Agent）被裁掉，多窗格标题几乎相同。

### 3.2 目标结构

标题栏改为**两段**：

| 角色 | 内容 | 样式 | 截断 |
| --- | --- | --- | --- |
| 主标题 | `plan.Name`（Agent / 自定义显示名） | `Ink`，`SemiBold` | 优先完整显示；极端窄宽时可截断，但排在副标题之前 |
| 副标题 | `ProjectName(plan.Cwd)` | `Muted` | `CharacterEllipsis` |

视觉上仍是一行（中间 ` · ` 或等效留白）。实现上可用两个 `TextBlock`（或等价），避免再把两段拼进一个可截断字符串导致 Agent 被吃掉。

### 3.3 ToolTip

```text
{plan.Name}
{plan.Cwd}
```

不强制在 ToolTip 重复命令行；命令仍在窗格「⋯」菜单的「命令：…」项中。

### 3.4 Automation

继续：

- 标题容器：`{plan.Name} 标题`
- 窗格根：`{plan.Name} 窗格`

不因标题可视格式变化而改这些 Name，除非检查代码已依赖可见 `TitleText.Text` 的旧拼接格式——那时同步更新断言到新格式。

## 4. 终端工具条对比度

### 4.1 现状问题

`OpenEmbedded` 内 `Tool(...)` 使用 `QuietButton`：默认 `Foreground = Muted`。暗色下启用态与禁用态难区分；真正按 `IsEnabled` 禁用的主要是「重新连接」。

### 4.2 目标行为

- 「复制 / 粘贴 / 搜索 / 回到最新 / 重新连接」五个工具按钮改用 **`ToolbarButton`**（`Ink` 前景、边框、悬停 `Raised`）。
- 「重新连接」在未就绪时仍 `IsEnabled = false`，依赖现有模板禁用透明度表达不可用。
- 工具条右侧说明文字（如「实时 · 滚轮回看」）继续 `Muted`。
- **不修改** 全局 `QuietButton` 定义。
- **不修改** 窗格标题栏「中断」「⋯」的 `QuietButton` 用法（本包只打磨终端工具条）。

## 5. 连接占位

### 5.1 现状问题

连接中仅底栏 `statusText = "正在连接…"`，`TerminalCard` 区域大块空白，缺乏中央反馈。

### 5.2 目标行为

- 在终端内容区（`TerminalCard` 之上）增加轻量居中提示，文案固定为 **「正在连接…」**，前景 `Muted`。
- 不做依赖动画资源的 spinner；不加厚重卡片阴影（可比退出 overlay 更轻）。
- **显示**：开始连接时（`OpenEmbedded` / `ConnectEmbeddedAsync` 将状态设为连接中时）。
- **隐藏**：首次可用画面到达、连接成功改写底栏路径/主机信息、或连接失败改写底栏错误文案之后。
- 与现有「已退出」overlay **互斥**：退出 overlay 可见时，连接占位必须隐藏。
- 底栏状态文案保留，不删除。

## 6. 涉及文件（预期）

| 文件 | 职责 |
| --- | --- |
| `src/AgentLauncher.App/MainWindow.Workbench.cs` | `CreateWorkbenchPane` / `RefreshPaneChrome` 双段标题 |
| `src/AgentLauncher.App/MainWindow.Embedded.cs` | 工具条样式；连接占位显隐 |
| `src/AgentLauncher.App/WorkbenchUiChecks.cs`（及/或邻近 Embedded 检查） | 标题、工具条、连接占位断言 |
| `docs/UI-DESIGN.md`、`docs/IMPLEMENTATION.md` | 各补现行约定与验证结果一句/一小段 |

可选：若 `ToolbarButton` 在工具条密度上过高，可在 `App.xaml` 增加仅用于终端工具条的样式键；优先复用现有 `ToolbarButton`。

## 7. 测试要求

沿用现有 WPF UiChecks 风格，至少覆盖：

1. **标题**：窗格可见标题以 Agent（`plan.Name`）为可识别主段；在刻意加长的 `Cwd` 下 Agent 名仍出现在标题可见结构中（不能被项目名单独占满后裁掉）。
2. **工具条**：启用态工具按钮使用 `ToolbarButton`（或约定的 Ink 前景样式），而非 `QuietButton`。
3. **连接占位**：连接中可见「正在连接…」中央提示；进入可交互/Running 或连接失败后占位不可见。

跑相关检查：`powershell -NoProfile -File scripts/test.ps1` 中覆盖 Workbench/Embedded 的部分，或项目惯用的等价入口；记录结果到 `IMPLEMENTATION.md`。

## 8. 文档同步

实现完成后：

- `UI-DESIGN.md`「当前比例与布局」补一句：内置窗格标题为 Agent 主、项目短名副；终端工具条用 `ToolbarButton`；连接中有中央占位。
- `IMPLEMENTATION.md` 记本刀改动与检查结果。

## 9. 验收清单

- [ ] 暗色工作台：多窗格标题能区分 Agent
- [ ] 暗色工作台：复制/粘贴等启用态可读；重新连接禁用态可辨
- [ ] 连接中有中央「正在连接…」；连上后消失
- [ ] 浅色主题无回归（标题/工具条仍可读）
- [ ] 相关 UiChecks 通过
- [ ] 未改外置 WT 标题、未改全局 QuietButton、未动遗留壳
