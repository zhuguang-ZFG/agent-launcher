# 本机 Agent 自动识别、自定义模板、同项目多开与内置工作台体验升级设计规范

> **2026-12-07 范围更新：** 下文扩展的第三方 Agent CLI 启动目录（`Agents.All` 等）已不再属于 ChipDeck 现行产品范围，决定移除；实现清理仍待进行。本文保留为当时设计记录。

日期：2026-12-02

## 1. 背景与目标

针对用户实机使用反馈，当前启动器在日常核心链路存在四处断层：

1. **本机 Agent 不能开箱自动识别与自由扩展**：
   - 起步页（Start Page）不展示本机已检测到的 Agent，项目行下拉框只绑定固定名称且未在扫描完成后刷新；
   - `Commands.InstallSearchDirs()` 缺失 `%LOCALAPPDATA%\agy\bin`、`%USERPROFILE%\.pi\agent\bin`、Claude 原生安装目录、Volta / fnm / nvm-windows、`%USERPROFILE%\.cargo\bin` 等常见目录；
   - `Commands.Resolve()` 对 `.cmd` 启动脚本采用逐字符精确模板匹配，无法适配 `pi.cmd`、pnpm/bun/fnm 等常见包装脚本；
   - 可用 Agent 列表仅限 4 个硬编码项，`Pi`、`Gemini CLI`、`OpenCode`、`Aider`、`Kimi`、`Qoder`、`Cursor CLI`、`Qwen` 及用户自由新增的自定义 Agent 模板均无法使用。
2. **同一项目多 Agent 并行配置繁琐，且无法按项目自由选择「共用目录」或「独立 Git worktree」**：
   - 起步页项目卡片缺少「在此项目再加一个 Agent」快捷入口；
   - 目录隔离模式仅有全局 `Draft.DirectoryMode`，无法同时满足非 Git 硬件工程（如 STM32 / KiCad）共用同一文件夹与 Git 仓库使用独立 worktree 的混合场景。
3. **默认终端未指向内置工作台，且内置终端缺少字号缩放与清屏**：
   - 新配置默认 `EmbeddedTerminal = false`，起步页也无直达切换控件；
   - `TerminalCard` 字号固定为 `13px`，不支持 `Ctrl + 滚轮` / `Ctrl + +/-` 缩放与一键清屏。
4. **工作台缺少伴随命令行窗格**：
   - Agent 在工作台运行（尤其是位于独立 worktree）时，无法在同一目录一键旁开受管的 PowerShell / CMD 窗格执行编译、烧录或 `git status`。

---

## 2. 四大模块详细设计

### 模块一：启动即自动扫描就绪、全量目录扩展与自定义 Agent 模板

#### 2.1 内置目录扩展与自定义模板模型（`AgentLauncher.Core`）
- **扩展内置 `Agents.All`**：
  - 支持列表扩展为：`omp`（Omp，`omp`）、`codex`（Codex，`codex`）、`claude`（Claude Code，`claude`）、`agy`（Antigravity，`agy`）、`pi`（Pi，`pi`）、`gemini`（Gemini CLI，`gemini`）、`opencode`（OpenCode，`opencode`）、`aider`（Aider，`aider`）、`kimi`（Kimi CLI，`kimi`）、`qoder`（Qoder，`qodercli`）、`qodercli`（Qoder 兼容别名，`qodercli`）、`cursor`（Cursor CLI，`cursor-agent`）、`qwen`（Qwen Code，`qwen`）、`custom`（自定义命令，命令由槽位 `Executable` 指定）。
  - 仅保留无本机 CLI 实现的旧远端标识 `hermes` 在 `Agents.Retired` 中，继续维持旧配置只读停用与安全拦截语义。
- **用户自定义 Agent 模板（`CustomAgentTemplate`）**：
  - 在 `Configuration` 新增可选集合 `public List<CustomAgentTemplate> CustomAgents { get; set; } = [];`（缺省为空列表，兼容全部既有 `configuration.json` 反序列化）。
  - `CustomAgentTemplate` 字段：
    - `Id`：严格匹配 `^user-[a-z0-9]{6,24}$`；
    - `Name`：非空显示名称（最长 48 字符，不含 NUL）；
    - `Executable`：命令名（如 `droid`、`pwsh`）或本地绝对可执行文件路径；
    - `Arguments`：默认启动参数数组 `string[]`（不含 NUL）。
  - `Agents` 提供自定义模板同步表（由 App 加载/保存配置时同步，Worker 与 Core 校验均识别合法 `user-*` ID，其中实际启动命令在 `WorkspacePreparer` / App 侧解析为具体 `CommandSpec` 后冻结入 `LaunchItem`）。

#### 2.2 全路径扫描与通用安全 `.cmd` 解析（`AgentLauncher.Windows`）
- **`Commands.InstallSearchDirs()` 扩展**（有界固定目录，不递归全盘）：
  - `%APPDATA%\npm`、`%LOCALAPPDATA%\pnpm`、`%LOCALAPPDATA%\Yarn\bin`、`%USERPROFILE%\scoop\shims`、`%USERPROFILE%\.bun\bin`、`%USERPROFILE%\.local\bin`、`%USERPROFILE%\.cargo\bin`；
  - `%LOCALAPPDATA%\agy\bin`（Antigravity）、`%USERPROFILE%\.pi\agent\bin`（Pi）；
  - `%LOCALAPPDATA%\Programs\claude`、`%LOCALAPPDATA%\AnthropicClaude`、`%LOCALAPPDATA%\Programs\cursor\resources\app\bin`、`%LOCALAPPDATA%\Programs\Qoder\bin`；
  - 环境变量目录：`%VOLTA_HOME%\bin`、`%FNM_MULTISHELL_PATH%`、`%NVM_SYMLINK%`。
- **结构化安全 `.cmd` 包装器解析（`Commands.Resolve`）**：
  - 保持文件大小上限 `<= 8192` 字节且禁止任意多命令拼接；
  - 提取脚本中带 `%*` 转发的目标调用行：
    1. **原生 `.exe` 转发**：匹配 `"%dp0%\...\xxx.exe" %*` 或 `"%~dp0...\xxx.exe" %*`（兼容任意空格数与反斜杠规范化），解析为目标 `.exe` 直接启动（`Adapter = "exe"`）；
    2. **Node 脚本转发**：匹配 npm / pnpm / bun / Pi 等常见包装器中调用 `node` / `"%_prog%"` / `"%node%"` 执行 `"%dp0%\...\xxx.(js|cjs|mjs)" %*` 或 `"%~dp0...\xxx.(js|cjs|mjs)" %*`，验证目标 `.js/.cjs/.mjs` 文件存在后，结合同目录 `node.exe` 或 `PATH` 中的 `node.exe` 生成 `CommandSpec(node, [script, ..args], "node-shim")`；
    3. 其他含未知副作用命令或找不到目标文件的 `.cmd` 继续抛出清晰的可操作错误提示。

#### 2.3 启动自动扫描就绪与起步页直观展示（`AgentLauncher.App`）
- **启动自动就绪**：
  - 主窗口启动时自动执行 `DiscoverCatalogAsync()`（包含内置 `Agents.All` 与 `config.CustomAgents`），扫描完成后**立即刷新起步页本机环境栏、所有项目行下拉框及可执行性检查 `CheckCommandsAsync()`**，无需手动点「扫描」或「补齐」。
  - 若当前配置中未运行的项目槽位原选 Agent 本机未安装、且该槽位未手动定制路径参数，在起步页可直接看到提示或一键切换至已安装 Agent；新增项目文件夹时默认自动选中首个本机已安装的可用 Agent。
- **起步页「本机 Agent 环境栏」**：
  - 在起步页项目区顶部展示已识别到的本机 Agent 标签摘要（如 `本机可用：Codex · Claude Code · Omp · Antigravity · Pi`），右侧提供 **「＋ 自定义 Agent…」** 与 **「刷新检测」** 按钮。
  - 项目行 Agent 下拉框显示安装状态（如 `Codex · 已就绪` / `Gemini CLI · 未安装`），已安装的排在前面。

---

### 模块二：起步页「同项目再加一个 Agent」与按项目选择「共用文件夹 / 独立 worktree」

#### 2.4 按项目目录模式覆盖（`Slot.DirectoryModeOverride`）
- 在 `Slot` 新增可选属性：
  - `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DirectoryModeOverride { get; set; }`（允许值为 `null`、`"shared"`、`"isolated"`）。
  - `null` 表示继承 `Draft.DirectoryMode`（保持全部旧配置 JSON 与摘要字节完全不变）。
- `WorkspacePreparer` 计算某槽位是否共享目录时使用 `(slot.DirectoryModeOverride ?? draft.DirectoryMode) == "shared"`：
  - 同一物理目录有多个勾选槽位时：若该组槽位均设为 `"shared"`，直接共用源目录启动（不要求 `.git` 存在，完美支持 STM32 / KiCad 等非 Git 工程）；若设为 `"isolated"`，按既有契约创建独立 Git worktree。
  - 若同一物理目录的多个勾选槽位混用了 `"shared"` 与 `"isolated"`，在准备阶段明确报错或由 UI 在切换时自动同步同目录各行的 `DirectoryModeOverride`，避免语义冲突。

#### 2.5 起步页「＋ 同项目加 Agent」交互
- 在起步页每个已选目录的项目行操作区新增 **「＋ 加 Agent」** 按钮（同时保留在 `⋯` 菜单中）：
  - 点击后弹出轻量对话框 **「在此项目再加一个 Agent」**：
    1. **选择 Agent**：默认预选该项目中尚未使用的下一个本机已安装 Agent（如第一行是 `Codex`，自动预选 `Claude Code`）；
    2. **多 Agent 目录方式**：单选 **「独立 Git worktree（互不干扰）」** 或 **「共用同一文件夹（直接读写同一目录）」**——若检测到该文件夹含 `.git`，默认预选「独立 Git worktree」；若无 `.git`，自动预选「共用同一文件夹」并注明“当前目录未检测到 Git 仓库，推荐共用同一文件夹”。
  - 确认后在原项目行紧下方插入新勾选行，并将同一文件夹下各行的 `DirectoryModeOverride` 统一设为所选方式；行状态旁直观显示 `· 独立 worktree` 或 `· 共用目录`（项目 `⋯` 菜单亦可随时切换该项目的目录方式）。

---

### 模块三：默认启用内置工作台终端 + 底部直达切换 + 内嵌终端缩放与清屏

#### 2.6 默认内置工作台终端与直达切换
- `Configuration.EmbeddedTerminal` 默认值改为 `true`（`public bool EmbeddedTerminal { get; set; } = true;`）；设置弹窗选项文案更新为 `启动器内工作台（默认）` 与 `外置 Windows Terminal`。
- 在起步页底部操作栏（「启动所选项目」按钮左侧）新增紧凑切换控件 **「终端：内置工作台 / 外置 Terminal」**，切换后立即原子保存配置（同时将用户本机现有配置支持一键切至内置工作台）。

#### 2.7 内嵌终端字号缩放与清屏（`TerminalCard` + `MainWindow.Embedded`）
- **无损基准兼容 + 动态缩放**：
  - 保留 `TerminalCard.CellWidth = 8`、`CellHeight = 18`、`FontSize = 13` 静态基准常量不变；新增实例属性 `ZoomPercent`（范围 `75`–`200`，步进 `10`，默认 `100`），通过 `CurrentCellWidth`、`CurrentCellHeight`、`CurrentFontSize` 按比例计算实际绘制与鼠标命中网格。
  - 支持快捷键 **`Ctrl + 鼠标滚轮`**、**`Ctrl + Plus(OemPlus/Add)`**、**`Ctrl + Minus(OemMinus/Subtract)`**、**`Ctrl + D0/NumPad0`**（重置 100%），缩放变化时清空字形缓存并触发 `ZoomChanged` 事件，宿主自动按新单元格像素重算行列并向 ConPTY 发送 `Resize`。
- **一键清屏**：
  - 内嵌终端工具条与 `Shift + 右键` 菜单新增 **「清屏」**（快捷键 `Ctrl + L` 向实时进程发送 `0x0C` 清屏重绘）。

---

### 模块四：工作台「旁开伴随命令行窗格」

#### 2.8 同目录受管 Shell 窗格（`MainWindow.Workbench`）
- 在工作台顶部工具栏及每个窗格右上角 `⋯` 菜单新增 **「命令行（当前目录）」**：
  - 目标目录取当前焦点窗格（或所点窗格）的实际运行目录 `pane.Plan.Cwd`（若该 Agent 运行在独立 worktree 中，直接落在该 worktree 目录！）；
  - 自动解析本机 Shell（优先 `pwsh.exe -NoLogo`，其次 `powershell.exe -NoLogo`，兜底 `cmd.exe`），构造受管本机 `LaunchItem`（`AgentId = "custom"`，名称如 `命令行 · <目录名>`，`Shared = true`），通过既有 Monitor 预约 + Runner Job + `EmbeddedTerminalHost` 启动并挂入工作台分屏网格。
  - 享受与普通 Agent 窗格完全一致的复制粘贴、缩放、重连、单项中断与关闭窗口统一退出保障，且受最多 16 个并发窗格上限保护。

---

## 3. UI 极简美学与视觉克制设计（优美、干净、简单）

遵循现代桌面工具（Linear / Raycast / Warp 风格）的“少即是多”原则，杜绝按钮堆砌与冗余说明文字：

1. **起步页顶部去噪与轻量环境胶囊**：
   - 收敛原有的多行重复引导文案，保留清爽的标题行（「待启动项目」+ 右侧「＋ 添加项目」主次分明）。
   - 本机已识别的 Agent 以**单行静默状态条**呈现（绿点 + `本机已就绪：Codex · Claude Code · Omp · Antigravity · Pi`），右侧仅保留轻量无边框静音入口 `＋ 自定义 Agent`，不增加厚重卡片边框。
2. **项目卡片保持极简三段式对齐**：
   - 每张项目卡片圆角优化为 `10px` 并带柔和悬停描边反馈；主行严格保持 **「左侧项目名与路径 + 右侧对齐的 Agent 选择器 + 柔和圆角状态胶囊（`StatusOkBg` / `StatusWaitBg`）+ `⋯` 菜单」**，不在行内塞入多余按钮，确保单行高度紧凑（`<= 80px`）、多行下拉框严格垂直对齐。
   - Agent 选择器收起时只显示干净的 Agent 名称（如 `Codex`）；展开下拉列表时将「已就绪」项排在上方、「未安装」项排在下方并弱化提示。
   - 「在此项目再加一个 Agent…」置顶放入项目 `⋯` 菜单第一项，点击弹出仅含 2 个选项的极简弹窗（选 Agent + 选「独立 Git worktree / 共用同一文件夹」）；多 Agent 同目录时在状态胶囊内简洁显示 `可以启动 · 共用` 或 `可以启动 · 独立`。
3. **底部启动栏与终端工作台清爽布局**：
   - 底部启动栏保持「左侧状态提示 + 右侧终端模式胶囊切换（`内置工作台` / `外置终端`）+ 主启动按钮」，所有辅助控件 `TabIndex` 置于 `91+`，严格保留 `添加项目 -> 项目行 -> 启动按钮 -> 设置` 的顺畅键盘流。
   - 工作台顶栏仅增加一个干净的 `>_ 命令行` 按钮（同时放入窗格 `⋯` 菜单）；内嵌终端工具条精简为「复制、粘贴、清屏、搜索、回到最新、重新连接」，右侧静默显示缩放比例（如 `100%`，点击重置，`Ctrl+滚轮` 缩放），把低频「全选 / 打开目录」收归 `Shift+右键` 菜单与窗格 `⋯` 菜单，保持终端画面纯粹干净。

---

## 4. 错误处理与安全不变量

- **Fail-closed 与零壳层拼接保持不变**：自定义 Agent 模板与伴随 Shell 全部走结构化 `CommandSpec(Executable, Arguments)` 与 `CreateProcess` 参数数组，绝不拼接 `cmd /c` 字符串；通用 `.cmd` 解析仅接受无附加命令的纯转发包装器。
- **配置向后兼容**：新增的 `Configuration.CustomAgents` 与 `Slot.DirectoryModeOverride` 均为可选字段，旧配置文件无损读取，无覆盖时准备摘要与磁盘格式完全兼容。
- **测试套件一致性**：更新 `ExternalProjectsUiChecks` 中关于新配置默认终端模式的断言（改为断言默认开启内置工作台，外置模式测试显式传 `EmbeddedTerminal = false`），更新 `Program.cs` / `UiMultipaneChecks.cs` 中关于退役 Agent 集合的断言（`hermes` 保持只读退役拦截，新开放的 `pi / gemini / opencode / aider / kimi / qoder / cursor / qwen / custom` 纳入正向解析与安全校验测试）。

---

## 4. 验证标准

1. **原生与终端模型单测**：覆盖扩展安装目录、通用 `.cmd` 解析（含 `pi.cmd`、npm/pnpm 包装器、原生 exe 包装器及恶意多命令拒绝）、自定义 Agent 模板验证、按项目 `DirectoryModeOverride` 混合（Git worktree + 非 Git 共用目录同批准备）。
2. **WPF UI 自动化门禁**：覆盖启动自动扫描展示、新增自定义 Agent 模板、起步页「＋ 加 Agent」选择共用/独立目录、起步页终端模式切换、内嵌终端 `Ctrl+滚轮`/`Ctrl++/-` 字号缩放、工作台一键旁开同目录命令行窗格。
3. **全量无跳过门禁**：完整运行 `scripts/test.ps1` 与 `scripts/test-production-pane.ps1` 退出码 `0`，GitHub Actions PR 与 `main` CI 全绿，更新正式包与桌面快捷方式。
