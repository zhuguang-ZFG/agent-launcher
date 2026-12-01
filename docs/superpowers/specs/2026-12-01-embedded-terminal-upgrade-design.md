# 内嵌终端复制粘贴、真彩色与交互全面升级设计

- 日期：2026-12-01
- 状态：已获用户确认（经典右键复制/粘贴模式）
- 文档：`docs/superpowers/specs/2026-12-01-embedded-terminal-upgrade-design.md`

## 1. 背景与根因

用户反馈“嵌入的 cmd 不能复制粘贴，功能有限”。经代码根因定位，存在三层问题：

1. **中文输入法下快捷键全面失效（核心根因）**：`TerminalCard.OnPreviewKeyDown` 直接比对 `e.Key == Key.V / Key.C / Key.F`。在 Windows 开启中文输入法时，WPF 将 `e.Key` 置为 `Key.ImeProcessed`，真实按键位于 `e.ImeProcessedKey`，导致 `Ctrl+C`、`Ctrl+V`、`Ctrl+Shift+C`、`Ctrl+F` 与 `Ctrl+A..Z` 控制字符全部失效。
2. **粘贴拦截冲突与选区/右键体验缺失**：`MainWindow.Embedded.cs` 第 288 行重复挂载 `card.PreviewKeyDown` 直接调用未确认的 `card.Paste`，绕过多行确认弹窗；缺少 `Ctrl+Shift+V`、`Ctrl+Insert`、`Shift+Insert`、`Ctrl+Shift+A` 全选、双击选词、三击选行以及经典 `cmd`/Windows Terminal 右键复制粘贴交互。
3. **终端渲染与交互能力受限**：`TerminalScreen` 与 `TerminalCard` 仅支持 16 色与基础按键，缺少 256 色与 24-bit RGB 真彩色、下划线/反显属性、`http/https` 可点击链接、输入法候选框光标跟随以及 TUI 鼠标模式支持。

## 2. 约束与非目标

- 保持零第三方 NuGet 依赖（仅使用 .NET 8 BCL、WPF 与必要 Win32 `imm32.dll` P/Invoke）。
- 保持 `Worker` 持有 ConPTY、`App` 只接收有界快照与回读的隔离架构；`Keyboard.FocusedElement` 继续保持为 `TerminalCard`，不破坏既有工作台焦点与快捷键契约。
- 单帧线上协议严格有界（`MaxPayload = 524,288` 字节），普通 16 色格子保持 4 字节紧凑编码不变。
- 非目标：不做剪贴板图片转二进制粘贴、不执行非 `http/https` 协议链接、不持久化已关闭终态视图的聊天记录。

## 3. 四模块详细设计

### 3.1 复制粘贴、选区手势、右键快捷模式与 IME 跟随（`TerminalCard` + `MainWindow.Embedded`）

- **统一按键解包**：新增静态辅助方法 `ResolveEffectiveKey(Key key, Key imeProcessedKey, Key systemKey)`，当 `key == Key.ImeProcessed` 时取 `imeProcessedKey`，当 `key == Key.System` 时取 `systemKey`，确保中英文输入法状态下所有快捷键行为完全一致。移除 `MainWindow.Embedded.cs` 中重复的 `card.PreviewKeyDown` 粘贴监听。
- **完整复制粘贴与全选快捷键**：
  - 复制：`Ctrl+C`（有选区时复制并清空选区，无选区时发送 `0x03` 中断）、`Ctrl+Shift+C`、`Ctrl+Insert`；
  - 粘贴：`Ctrl+V`、`Ctrl+Shift+V`、`Shift+Insert`（统一走多行安全检查与确认弹窗）；
  - 全选：`Ctrl+Shift+A` 选中当前显示屏全部内容（保留 `Ctrl+A` 发送 `0x01` 至 CLI）。
- **选词、选行与经典右键模式**：
  - 左键双击按连续词/路径/URL 字符边界选中整词（`TerminalText.WordRange`）；三击选中整行（`TerminalText.LineRange`）；左键拖选移出上下边界时自动按行滚屏。
  - **经典右键行为**：未按 `Shift` 右键单击时，若有选区则立即复制所选文本并清除选区（底栏提示“已复制所选输出。”）；若无选区则立即执行粘贴；按住 **`Shift` + 右键**（或键盘菜单键）弹出完整上下文菜单（复制、粘贴、全选、打开链接、搜索输出、回到最新）。
- **输入法候选框光标跟随与内联预编辑**：
  - 监听 `TextCompositionManager` 预编辑开始/更新/完成事件，在光标格内绘制带虚线下划线的预编辑文本，并通过 `imm32.dll`（`ImmGetContext` / `ImmSetCompositionWindow` / `ImmSetCandidateWindow`）将系统输入法候选框定位到当前光标像素坐标。

### 3.2 256 色、24-bit 真彩色与 SGR 富样式（`TerminalScreen` + `TerminalWire` + `TerminalCard`）

- **模型扩展**：
  - `TerminalCell` 保留原五参构造语义不变，新增可选属性 `uint ForegroundColor = 0`、`uint BackgroundColor = 0`、`byte Style = 0`（`Dim = 1`、`Underline = 2`、`Inverse = 4`、`ExplicitBackground = 8`）。
  - `TerminalColor` 编码：`0` 表示使用 `Foreground/Background` 4-bit 索引；`0x01_0000XX` 表示 xterm 256 色索引；`0x02_RRGGBB` 表示 24-bit RGB 真彩色。
  - `TerminalScreen` 支持 `;` 与 `:` 两种分隔的 `SGR 38;5;n`、`48;5;n`、`38;2;r;g;b`、`48;2;r;g;b`，以及 `SGR 2/4/7/22/24/27/39/49` 与 `DEC ?25h/l` 光标显隐。
- **紧凑变长线上编码**：
  - 无扩展颜色/样式的普通格子继续打包为 4 字节；含扩展字段的格子在 4 字节头的 `Width` 位写入逃逸值 `3`，后接 1 字节扩展头及按需附加的样式/颜色字节（1 或 3 字节）。
  - `TerminalWire.MaxPayload` 调整为 `524,288`（512 KiB），保证极端全屏异色快照仍在协议上限内。
- **渲染缓存**：`TerminalCard` 内置标准 xterm 256 色表与有界冻结画刷缓存（上限 512），支持反显前后景色互换、暗淡降亮与下划线绘制。

### 3.3 超链接识别与安全打开（`TerminalText` + `TerminalCard`）

- `TerminalText.FindUrlAt(TerminalCell[] cells, int columns, int index)` 在当前显示缓冲区内识别跨行折行的 `http://` 与 `https://` 链接，自动剥离末尾常见标点（`)`、`]`、`>`、`.`、`,`、`"`、`'` 等，保留配对括号）。
- 鼠标悬停在链接格上时显示手型光标与完整链接提示；`Ctrl + 左键单击` 或菜单选择「打开链接」时，仅对 `Uri.TryCreate` 验证为 `http`/`https` 的绝对地址调用系统浏览器打开。

### 3.4 TUI 鼠标协议转发与工具栏补强（`TerminalScreen` + `TerminalInput` + `TerminalCard` + `MainWindow.Embedded`）

- `TerminalScreen` 解析 DEC 私有模式 `?1000`（基础点击）、`?1002`（按钮拖拽）、`?1003`（任意移动）与 `?1006`（SGR 鼠标编码），通过 `TerminalSnapshot.MouseMode` 与 `SgrMouse` 同步至 UI。
- `TerminalInput.Mouse(...)` 生成标准 SGR（`CSI < Cb ; Cx ; Cy M/m`）或 X10/Normal 鼠标字节序列。
- 当终端处于实时画面、子程序启用了鼠标模式且用户**未按住 `Shift`** 时，`TerminalCard` 将左/中/右键点击、拖拽与滚轮转发给子程序；用户按住 **`Shift`** 时始终执行本地选区、右键复制粘贴与滚轮历史回看。
- 内嵌终端工具条补充「全选」与「打开目录」按钮，方便日常操作。

## 4. 验证要求

- `tests/AgentLauncher.TerminalModel.Tests`：新增 256 色 / 24-bit RGB（`;` 与 `:` 分隔）、下划线/反显、极端真彩色帧编码往返、双击选词/三击选行、URL 跨行识别与标点剥离、TUI 鼠标模式与 SGR 鼠标序列测试。
- `src/AgentLauncher.App/EmbeddedUiChecks.cs`：新增中文输入法 `Key.ImeProcessed` 下 `Ctrl+C`/`Ctrl+V`/`Ctrl+Shift+C`/`Ctrl+F`、`Shift+Insert`/`Ctrl+Insert`、`Ctrl+Shift+A` 全选、双击选词、右键复制与右键粘贴、真彩色渲染以及 TUI 鼠标转发与 `Shift` 本地选区覆盖检查。
- 全量运行 `scripts/test.ps1` 与 `scripts/test-production-pane.ps1` 退出 0，随后推送分支、合并 CI 变绿并替换桌面快捷方式。
