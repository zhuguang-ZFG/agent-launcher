# 旧 WPF 实现架构与 UI 信息来源

本文适用于现有 WPF、Core、Windows 和 Worker 模块。旧版合同和运行证据见 [CONTRACTS](CONTRACTS.md) 与 [IMPLEMENTATION](IMPLEMENTATION.md)。ChipDeck 的目标架构和当前批次分别见[平台总规格](superpowers/specs/2026-12-05-embedded-agent-workbench-design.md)与[交接入口](AGENT-PLATFORM-HANDOFF.md)。

旧 WPF 执行路径代码仍以 `Agents.All` 枚举 14 款第三方本机 Agent CLI（Omp、Codex、Claude Code、Cursor CLI、Antigravity、Pi、Kimi、Qoder、Qwen、Gemini、OpenCode、Aider、Kiro、Copilot）并支持 `user-*` 自定义；`Agents.Retired`（如 Hermes）只读旧配置/历史、不可新启动。**该第三方 CLI 启动目录已不再属于 ChipDeck 现行产品范围，决定移除；实现清理仍待进行。** ChipDeck 现行范围是平台自身，不以该目录为产品能力。旧 WPF 路径同时最多 16 个本机 Agent。早期预览曾以四类为主，代码侧清单见 [EMBEDDED-TERMINAL.md](EMBEDDED-TERMINAL.md)。远程管理、维护、同步、后台轮询、新派发与重新挂接已从旧 WPF 入口退役。旧远程配置和未知历史只读保留，本机全停只处理本机受管任务。远程设计与证据可在合同 C14 追溯（历史/已退役，勿当现行容量合同）。

## 1. 边界与依赖

```text
App (WPF) ────────→ Core（配置、快照、准入规则）
   │                    ↑
   └─────────────→ Windows（计划存储、路径身份、Win32 Job）
   │                    ↑
   └─ 当前用户管道 → Worker monitor ← 当前用户管道 ─ Worker pane
                          │                            │
                     执行授权与目录占用             CLI + 工具后代
                          └── 公共 CPU Job / 每项归属 Job ──┘
外置 Windows Terminal 和内置工作台承载终端交互，Worker 负责 Agent 生命周期。
```

不引入数据库服务、WebView、前端开发服务器或常驻 Agent 管理模型。Core 不引用 WPF；UI 不操作进程句柄；系统调用集中在 Windows 层。Worker 与 GUI 可独立退出。默认只启用一个配置。

| 工程 | 职责 | 禁止事项 |
| --- | --- | --- |
| AgentLauncher.Core | Draft、独立 profile、模板完整复制、LastEdited、预算计算、DTO | 不访问控件/磁盘/进程 |
| AgentLauncher.Windows | 原子文件、物理路径、系统采样、Job 创建与查询、命令解析 | 不把错误数值填零；不拼接 shell 输入 |
| AgentLauncher.Worker | 单实例监控器、请求仲裁、持久授权、Runner、恢复核对 | 不按超时重放；不释放未知占用 |
| AgentLauncher.App | 中文 WPF UI、拖入目录、编辑事务、检测/准备/提交/查看结果 | 不同步等待子进程；不把提交当就绪 |
| AgentLauncher.Tests | 纯模型回归与受限 Windows 集成验证 | 不调用用户真实项目的写操作、不耗尽桌面 |

旧 WPF 与 Worker 继承仓库的 `net8.0-windows` 目标，构建使用 Windows x64 .NET 8 SDK。早期发布迁移提议和 G4 记录留在[旧规格](SPEC.md)与[实施记录](IMPLEMENTATION.md)。

## 2. 并发、持久化与恢复

- GUI 一个 Dispatcher，事件调用异步服务；探测并发最多 2。只有 monitor 修改控制账本，同用户命名管道和单实例互斥锁防止重复配额组。
- 保存槽位、布局和非终态本机 Agent 容量均为 16。队列默认并发 4，可选 1–16，Worker 仍按本机总并发独立把关。Git 准备与退役远程条目不占这 16 个名额。
- Pipe 帧有大小/时间边界，操作和稳定请求 ID；技术预览按同构建配套运行，显式协议版本协商仍待补齐。处理串行，但长时间等待 CLI 不占用仲裁线程。
- 每个 attempt 的命名互斥锁包围核对授权、创建、写阶段和 Resume；恢复只尝试非阻塞获取。监控器持账本时不等待此锁。
- 创建前持久化意图，创建时关联公共 CPU Job 和每项归属 Job，禁止先创建再关联的回退。新 Agent 的每项 Job 不设内存上限；关联失败仍不得恢复未归属进程。
- 新 Agent 和 Git 准备均使用 `unlimited` 快照，有效内存预算和上限为 0，内存采样只作观察。新 Omp 启动保留用户参数。旧冻结项继续按原策略解释，原始配置数值保存在历史中。`BudgetItem.Unlimited` 区分显式无限制与旧缺省值。
- 公共受管 Job 的总 CPU 默认不限制，可在运行中调至 0 或 15–100%，作用于 Agent 和 Git 准备及其后代。新 Git 准备按物理仓库身份协调，不同仓库可并行。同仓库和 linked worktree 可取消地等待，取得锁后再次核对身份。Windows 层负责创建和查询 Job，Worker 持有句柄并核对后代与停止结果。
- Pending 撤销落盘后才能释放预算；Creating、ResumeIntent、Unknown 保留占用。仅 Job 成员归零且尝试已终结才释放。单项失败不撤销其他已运行项。
- 配置、账本写临时文件并 flush，再原子替换，保留上份备份；同文件读写由跨进程互斥串行，避免 Windows 替换期间瞬时误读。损坏/未来 schema 阻止覆盖和新启动。记录参数用于实际执行，但常规错误日志不打印参数。
- 当前配置、`control.json`、`tasks.json` schema 分别为 4、6、6。控制账本保存有界热领取、常量大小的归档头与原始预约策略。Windows 的 `TaskClaimArchive` 负责不可变分段 IO，Worker 决定领取。每段最多 200 对身份、128 KiB，先刷盘核验分段，再原子发布新头、热领取和预约，失败恢复内存中的旧头与热列表。查询核对完整链的哈希、累计数量、唯一身份与严格递减的前驱。只缓存一个已核验头，每次仍重读并核对所有哈希。热领取上限 1200，归档累计量有独立记录，活动占用继续保留。
- 任务活动尝试上限为 1000，容量维护可自动分批归档有可靠终结证据的历史，也支持显式迁移。旧冻结等待项可在核对领取记录与任务状态后显式升级并取得新排队身份，派发时继续核对冻结程序与目录。归档细则与预约恢复见 [CONTRACTS C6/C8](CONTRACTS.md)。
- 根目录入口与桌面入口读取同一 `artifacts/current-preview.json`，核对所选包的 distribution manifest 哈希；仅没有选择记录时回退 `artifacts/preview`。选择无效时停止启动，不静默改用旧包。
- **旧 WPF 关窗（本文件合同）：** 关闭主窗口（X/Alt+F4）默认先持久化停止意图，再由监控器核对进程身份并等待全部本机受管任务结束；停止失败时保留窗口供用户重试。用户明确选择“后台运行”才继续任务与派发。项目终端的明确关闭只结束该尝试。窗口崩溃、管道断开、最小化和显式后台不构成停止意图，不使用句柄丢失触发 kill-on-close。无自动 worktree 清理、无自动合并。监控器重启先核对记录；原有任务正常存活并不意味着新提交可以绕过核对。
- **勿与ChipDeck混用：** ChipDeck 现行关窗是「正常关闭到后台保持任务；停止并退出须等待权威停止」（见 [平台总规格](superpowers/specs/2026-12-05-embedded-agent-workbench-design.md)）。实现与验收必须按产品线选用对应合同。

## 3. UI 信息合同

第一屏回答四个问题：在哪里运行、运行哪个程序、多少个会话、现在能否启动。

| 区域 | 展示内容 | 数据来源 | 缺失/失败显示 |
| --- | --- | --- | --- |
| 项目 | 完整路径；可编辑/浏览/拖入 | Draft.defaultProject | 未选择 / 不存在，不显示示例路径 |
| 配置行 | 启用、位置、Agent、实际程序、目录覆盖 | slot + 当前 Agent profile + 检测结果 | 未找到命令 / 适配未验证 |
| 参数详情 | 程序路径、逐行参数、工作目录、任务备注 | EditSession 副本 | 应用失败保留编辑；取消不改草稿 |
| 目录策略 | 独立创建 / 已准备目录 / 明确共享；准备后的路径与基线 | Draft + Git 核对结果 | 占用待核对、准备失败保留目录 |
| 布局 | 仅启用项、稳定配置编号 | orderedSlots | 0 项显示先选择，不生成空窗格 |
| 资源行 | 可用内存、提交余量、实际用量与采样时间；内存仅观察 | Win32 采样 + monitor 账本 | 明确检测不可用，不伪造数字或阻止 unlimited 启动 |
| 资源详情 | 总 CPU 默认不限，运行中可调。新 Agent 与 Git 准备不限内存，旧会话按冻结策略显示 | 有效策略 + 实际 Job + 采样 | 显示旧限额或当前无限制并标明采样过期 |
| 启动结果 | 逐项阶段、工作目录、错误/退出码、时间 | 持久计划 + 回执 + monitor 核对 | 等待确认 / 未确认，不写就绪或任务完成 |
| 保存状态 | 已保存 / 尚未保存及原因 | 原子写入结果 | 不用 toast 掩盖失败，不覆盖旧配置 |

UI 不显示伪造 CPU/内存数字、假登录状态、假“已就绪”。颜色只辅助文字；路径可复制；关键错误保持可见。一般错误不弹堆栈。窗口使用系统标题栏，可键盘操作；小工作区滚动内容，操作栏保持可达。

## 4. 旧预览实施顺序与门禁（历史）

1. 修复 HTML 的真实配置状态问题，纯模型断言覆盖程序路径/参数、目录策略、深拷贝、取消和 LastEdited。
2. G1 涵盖创建时 Job 关联、总 CPU 设置、迟到授权撤销、崩溃边界和空闲开销，使用临时目录和短生命周期程序。固定 Git 内存限额属于旧受限策略的验证。
3. G2/G3：WPF 绑定统一 Draft，逐项显示真实检测和回执；目录、模板与启动链路验证。
4. 留存实际构建、测试和 UI 截图。真实 Agent 的版本探测不等于交互兼容性；桌面短测不等于压力验收。
