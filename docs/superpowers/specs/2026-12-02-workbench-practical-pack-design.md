# 工作台四项高频实用升级设计规格（2026-12-02）

## 1. 目标与边界

在不增加任何工作台顶栏或终端工具栏常驻按钮的前提下，围绕多 Agent 并行研发的四个真实高频痛点落地精炼增强：

1. **文件拖拽入终端 + 剪贴板截图/文件直接 `Ctrl+V` 转路径输入（`PW01`）**
2. **窗格 Git 分支/改动数静默提示 + 菜单一键看 Diff / 外部编辑器打开（`PW02`）**
3. **多窗格广播提示词（同题赛马）+ 工作台快捷键直达/几何切窗格（`PW03`）**
4. **导出完整终端输出日志 + `Ctrl+左键` 识别并安全打开本地代码路径（`PW04`）**

全局工程红线：
- 零第三方 NuGet 依赖，`Nullable=enable`，`TreatWarningsAsErrors=true`。
- `AgentLauncher.Core` 保持纯内存计算（无磁盘、无进程、无 UI 访问）。
- `WorkbenchActions` 顶栏子项数量严格维持 5 项，不破坏简洁度守卫。
- 所有路径注入不自动发送回车；所有本地路径点击绝不直接 `ShellExecute` 可执行脚本或二进制文件。

---

## 2. 模块设计

### 2.1 `PW01`：拖拽入终端与剪贴板截图/文件粘贴

- **`Core` 层纯函数 `TerminalInput.FormatShellPaths(IEnumerable<string> paths)`**：
  - 过滤空白项、剥离控制字符（`\r`、`\n`、`\0`），对包含空白或命令行元字符（`"`, `&`, `|`, `<`, `>`, `(`, `)`, `[`, `]`, `{`, `}`, `^`, `=`, `;`, `!`, `'`, `+`, `,`, `` ` ``, `~`）的路径用双引号包裹（内部 `"` 转义为 `\"`）。
  - 多路径以单空格连接，末尾追加一个空格便于用户继续补充说明，**不追加换行符**。
- **`TerminalCard` 文件拖拽隔离**：
  - `AllowDrop = true`，在 `OnPreviewDragOver` / `OnPreviewDrop` 中识别 `DataFormats.FileDrop` 并设置 `e.Handled = true`，防止拖拽冒泡到 `MainWindow.OnDrop` 误触发「添加项目文件夹」。
  - 触发 `FilesDropped` 事件交由宿主转为安全路径字节写入当前窗格（已退出窗格提示不可输入）。
- **剪贴板三级粘贴降级（`MainWindow.Embedded.cs` + `ClipboardPasteHelper`）**：
  1. `Clipboard.ContainsText()` 且文本非空：走原有单行/多行清洗与未协商括号粘贴确认逻辑；
  2. `Clipboard.ContainsFileDropList()` 非空：格式化文件列表路径并送入当前终端；
  3. `Clipboard.ContainsImage()` 非空：使用 WPF 内置 `PngBitmapEncoder` 保存至 `%TEMP%\AgentLauncher-pastes\paste-yyyyMMdd-HHmmss-fff.png`（自动清理超过 7 天或超出最近 100 张的旧截图文件），将生成的完整路径按 `FormatShellPaths` 送入终端并在状态栏提示。

### 2.2 `PW02`：窗格 Git 改动静默摘要 + 一键看 Diff / 编辑器打开

- **标题栏静默摘要**：
  - 工作台开启期间使用低频 `DispatcherTimer`（8 秒间隔，串行防重入，不阻塞 UI）对当前可见活动窗格调用只读 `WorkspaceInsights.ReadChanges(cwd)`。
  - 在 `WorkbenchPaneView.TitleProjectText` 显示紧凑格式：
    - 非 Git 目录或未完成首次读取：仅显示 `<项目名>`；
    - Git 干净目录：`<项目名> · <分支简称>`；
    - Git 有未提交改动：`<项目名> · <分支简称> · N 项改动`。
- **窗格 `⋯` 菜单增强**：
  - 提取通用方法 `ShowDirectoryChangesAsync(string title, string directory, string? note = null)` 供槽位菜单与工作台窗格菜单共用（左侧改动文件列表 + 右侧单文件 400 行 / 累计 2000 行有界只读 diff）。
  - 新增 `CodeEditors` 探测助手（`AgentLauncher.Windows`）：按顺序探测本机已安装的 Cursor、VS Code、Windsurf、Qoder、Trae 可执行程序；窗格 `⋯` 菜单提供「查看代码改动…」与「在编辑器中打开」（未探测到编辑器时自动回退资源管理器打开目录）。

### 2.3 `PW03`：工作台窗格快捷导航与多窗格广播提示词

- **纯几何导航 `WorkbenchLayout.NavigateSpatial(IReadOnlyList<WorkbenchTile> tiles, int currentIndex, int dx, int dy)`**：
  - 基于 `WorkbenchTile` 矩形边界计算目标方向半平面内的候选窗格，优先匹配垂直轴区间重叠的相邻窗格，其次按主轴间距 + 侧轴中心偏移评分，适配 1–16 窗格及 3 窗格左高右双布局。
- **工作台键盘快捷键**：
  - 工作台模式下：`Alt+1..9` 直接聚焦第 1..9 个窗格（若处于单窗格最大化，同步将最大化目标切至该窗格）；
  - `Ctrl+Alt+Up/Down/Left/Right` 执行二维空间相邻窗格跳转（保留纯 `Alt+Left/Right` 给终端内 CLI 词级移动）。
- **多窗格广播输入（同题赛马）**：
  - 在工作台 `+` 菜单与 `Ctrl+K` 快捷动作面板提供「向多个窗格广播输入…」。
  - 对话框列出当前所有可接收输入的活动窗格（默认全选）、多行提示词输入框及「发送后同时按回车」复选框（默认不勾选）。发送时逐窗格按其各自的 `BracketedPaste` 协商状态编码写入管道。

### 2.4 `PW04`：完整终端日志导出 + `Ctrl+左键` 本地路径安全打开

- **完整终端输出导出**：
  - 新增 `TerminalScreen.FormatTranscript(IReadOnlyList<TerminalCell[]> historyPages, TerminalSnapshot snapshot)` 或客户端分页拼接助手：当管道在线时通过 `Readback` 从 `FirstLine` 分页拉取保留历史行并拼接当前屏有效行（若管道已断开则导出当前 `Applied` 可视屏并附头部说明），在终端右键菜单与窗格 `⋯` 菜单提供「导出终端输出…」（`SaveFileDialog` UTF-8 `.log`/`.txt`）。
- **`Ctrl+左键` 本地路径识别与安全打开**：
  - `TerminalText` 新增 `FindLinkAt(TerminalCell[] cells, int columns, int index, Func<string, string?>? resolveExistingPath)`：优先返回合法 `http/https` URL；否则识别候选路径片段并剥离尾部 `:line[:col]` 或 `(line[,col])` 行列号，通过注入的回调验证绝对路径或相对 `plan.Cwd` 路径是否存在。
  - 点击本地目标时：若为目录则用资源管理器打开；若为普通文件且本机探测到代码编辑器，则用编辑器打开（有行号且为 Cursor / VS Code / Windsurf / Qoder 时传 `--goto path:line[:col]`）；若无代码编辑器或文件后缀属于可执行/脚本高危类型（`.exe/.cmd/.bat/.ps1/.vbs/.msi/.com/.scr`），一律使用 `explorer.exe /select,"<fullPath>"` 在文件夹中高亮定位，**绝不直接运行**。
