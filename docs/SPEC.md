# 多 Agent 启动器 v0.6.1 历史规格（旧 WPF）

> 当前产品范围由[ChipDeck平台总规格](superpowers/specs/2026-12-05-embedded-agent-workbench-design.md)定义，当前执行批次见[交接入口](AGENT-PLATFORM-HANDOFF.md)。本文保留旧 WPF 预览的原规格、决定和证据背景。维护旧模块查阅 [ARCHITECTURE](ARCHITECTURE.md) 与 [CONTRACTS](CONTRACTS.md)，范围内的迁移与验收责任见 [LEG 责任账](AGENT-PLATFORM-LEGACY-GAPS.md)。

> **2026-12-03 旧 WPF 范围扩展记录。** 当时增加公益站多账号、专用浏览器登录、一键签到、已有 New API/Sub2API 网关管理与本机 OpenAI 兼容聚合。该轮继续限定本机 Agent 执行，完整替代 CC Switch/CCS 或 New API 留待后续。公益站签到后来移出ChipDeck平台范围。见[当时的详细规格](superpowers/specs/2026-12-03-api-hub-design.md)。

> **2026-12-03 旧 WPF 客户端扩展记录。** 当时新增 Claude Code API 配置预览/应用/加密备份/恢复、Codex 命名 profile 文件事务（`<name>.config.toml`）、Gemini CLI / OpenCode v1 / Kimi 与通用环境变量 CLI 配置与项目级绑定、本机 Anthropic Messages/Count Tokens 与 Gemini 原生转发，以及 `Anthropic (/v1/messages) -> OpenAI` 上游跨协议转换。既有订阅代理可作为上游。当时未实现 OpenAI / Gemini -> Anthropic 跨协议转换、跨协议 `count_tokens` 与独立订阅 OAuth 登录/刷新。账号网关配置升级至 schema 2，旧 schema 1 只读时仅内存迁移，正常保存后旧版本拒写。见[当时的客户端接入规格](superpowers/specs/2026-12-03-api-hub-clients-design.md)。

> **2026-12-01 旧 WPF 持续运行改进记录。** CPU 默认不限，可在运行中调至 0 或 15–100%。Agent 窗格和配置槽位容量为 16，队列默认并发 4，可选 1–16。关闭主窗口默认停止并核实全部本机受管任务，明确选择“后台运行”才继续。新 Git 准备不限内存，不同仓库可并行，同仓库可取消地等待。有可靠终结证据的历史可自动分批归档，旧等待项可核对后以新身份升级。配置、控制、任务版本分别为 4、6、6，原始预约策略独立保存以支持精确重试。详见[实施计划](superpowers/plans/2026-11-29-runtime-continuity.md)和[实施记录](IMPLEMENTATION.md)。

原版本 v0.6.1，技术预览。旧发布门禁结果见 [IMPLEMENTATION](IMPLEMENTATION.md)。

2026-11-29 用户明确要求「VPS 的 Agent 去除，专注本机 Agent」。旧 WPF 预览当时收敛到本机 Agent（Omp、Codex、Claude Code、Antigravity），后续容量扩大到 16 个本机窗格。**本文为历史规格：** 正文中「当时四类」不得当作现行产品能力。旧 WPF 代码侧仍有 `Agents.All`（约 14 款）+ `user-*`，退役只读见 `Agents.Retired`（Hermes 等）；**该第三方 CLI 启动目录已不再属于 ChipDeck 现行产品范围，决定移除，实现清理仍待进行**，清单说明见 [EMBEDDED-TERMINAL.md](EMBEDDED-TERMINAL.md)。远程主机管理、维护与升级、同步、后台轮询、新远程派发与重新挂接退出旧 WPF 功能范围。旧远程配置和未知历史只读保留，本机全部停止只作用于本机受管任务。

此前「三台同权」、远程内存、重新挂接与同步规格保留为历史，已被本机范围决定取代；相关未执行活测取消，不再是当前发布阻断项。历史实测次数与证据保持原样。当前 CPU/生命周期、数据恢复、长稳及人类可用性按各自证据判断，不宣称 G4。

2026-11-29 用户进一步要求取消影响使用效率的资源限制。新本机 Agent 与 Git 准备使用 unlimited：不设置内存硬上限，不因内存/提交余量或采样不可用阻止启动，不注入 Omp 内存守卫或工具并发设置；内存仍可查看。CPU 默认不限，可运行中调至 0 或 15–100%；最多同时 16 个 Agent，保留 Job 归属与显式停止。旧冻结队列项、运行会话和历史不热修改；新入队按新策略创建。此决定优先于历史资源规格，见 [CONTRACTS](CONTRACTS.md) 与[持续运行计划](superpowers/plans/2026-11-29-runtime-continuity.md)。

## 1. 旧 WPF 阅读入口与状态

| 文档 | 旧 WPF 参考范围 |
| --- | --- |
| [SPEC.md](SPEC.md) | 旧版目标、范围、技术选择和开发阶段的历史记录 |
| [UI-DESIGN.md](UI-DESIGN.md) | 页面、控件、文案、设计语言、交互与可访问性 |
| [CONTRACTS.md](CONTRACTS.md) | 启动、并发、资源预算、Git、持久化和异常合同 |
| [ACCEPTANCE.md](ACCEPTANCE.md) | 功能、视觉、性能、故障注入、代码 review 与交付证据 |
| [REVIEW.md](REVIEW.md) | v0.3 问题、风险、规格修复位置及未验证项 |
| [REVIEW-v0.4-followup.md](REVIEW-v0.4-followup.md) | 第二轮 7 项缺陷及 v0.5 防护映射，区分规格与实现状态 |
| [ARCHITECTURE.md](ARCHITECTURE.md) | 工程依赖、进程边界、UI 信息来源 |
| [IMPLEMENTATION.md](IMPLEMENTATION.md) | 技术预览运行方法、实现差异与实测证据 |
| [vibe coding 扩展规格](superpowers/specs/2026-11-11-vibe-workbench-spec.md) | 参数预设、任务队列、共享资源池、审查与 Omp 多会话规划；其中部分已在后续波次落地，剩余与差异见 IMPLEMENTATION，不再把整份扩展规格标为未实现 |
| [扩展实施计划](superpowers/plans/2026-11-11-vibe-workbench-plan.md) | 稳定性前置门槛、分阶段改动、验收与回退 |
| [远程执行规格](superpowers/specs/2026-11-17-remote-execution-spec.md) | 历史：SSH 远程主机、同步与三台同权；2026-11-29 已退出当前范围 |
| [缺口收口计划](superpowers/plans/2026-11-17-gap-close-plan.md) | 历史：对照 `6daa7de` 的远程收口；远程待办已取消，本机门禁以当前计划为准 |
| [同步可靠性设计](superpowers/specs/2026-11-18-sync-reliability-design.md) | 历史：冲突、离线与传播延迟；旧结果保留，远程未执行项不再列为当前阻断 |
| [prototype.html](prototype.html) | v0.6 离线交互稿，3 项状态问题已修复并通过浏览器回归 |

旧 WPF 技术预览交付过 C# / WPF 原生源码、真实 Windows Job/Git/Terminal 测试和 WPF 截图。发布包入口、51 项验收各自的证据及性能测量结果见 [IMPLEMENTATION](IMPLEMENTATION.md)。

本版本的强制防护：创建时关联受控 Job；可撤销且带代次的启动授权；可选共享 CPU 配额与 Git 准备互斥；物理 worktree 跨批次占用；Agent 独立 profile；完整组合快照与事务式应用；独立的最近编辑快照；本机运行窗格上限 16。新 Agent 内存读数只作观察。具体责任在 CONTRACTS 的当前合同和 ACCEPTANCE；旧内存模式与 C14 远程验收保留为历史。局部测试通过不代表完整稳定发布验收通过。

## 2. 旧 WPF 用户目标与优先级

用户要拖入文件夹、自由选择 Omp、Codex 或 Claude Code，在一个终端窗口中分屏运行；多个 Agent 能处理同一个项目。操作简单，设计稿详细，并考虑代码质量、视觉、功能和崩溃恢复。

**电脑保持可操作是第一性能目标和发布门槛。** 不以更多窗格、更高并发或更低单任务耗时换取桌面持续卡顿。数据完整性同时是不可牺牲的约束：不能靠无提示杀进程、丢工作区或吞异常达标。

明确区分：

- 保存 16 个 Agent 配置，不等于启动 16 个进程。
- 多线程用于避免 UI 阻塞；多个 Agent 是多个进程，仍消耗各自的资源。
- 同项目 worktree 提供文件隔离，不提供自动分工、实时共享修改或无冲突合并。
- 找到 CLI、提交终端命令、启动进程、Agent 完成初始化、完成任务是不同状态。
- 模型走云端时通常不加载本地模型权重，工具服务仍可能成为内存、CPU、磁盘的大头。

## 3. 旧 WPF 产品形态与范围

### 3.1 旧 WPF 预览形态

默认采用 **Windows 原生配置窗口 + 应用内终端标签**，也可在设置选择外置 Windows Terminal。拖项目、选 Agent、查看预算后，每项在对应标签或窗格运行。内置模式的预览与切换按标签表达，外置模式显示实际分屏布局。

内置终端提供有界历史、选择复制、输出搜索、安全多行粘贴和重连。明确关闭项目终端结束对应 Agent 及其工具进程；关闭主窗口默认停止并核实全部本机受管任务，明确选择“后台运行”才保留任务和队列。最小化、明确后台和页面导航继续运行。停止必须核实，失败保留窗口与错误。进程退出后保留输出供已打开视图回看，视图关闭即释放，不持久化聊天输出。具体协议、键盘和生命周期边界见 [内置终端设计](EMBEDDED-TERMINAL.md) 与合同 C15；输入法、真实键盘、资源和长稳结果须分别验收。

### 3.2 旧 WPF 第一版要求

- Windows 11 x64，本地目录；普通用户权限运行。
- 拖入或选择目录、最近项目、组合保存、逐格 Agent/参数设置。
- 最多保存 16 个配置，本次启动项明确勾选；实际布局与同时在跑的 Agent 窗格均最多 16 个，超出由准入拒绝。本机非终态 Agent 占这 16 个名额；旧远程记录只读保留。队列默认并发 4，可选 1–16；[早期工作区设计](superpowers/specs/2026-11-27-workspace-ui-redesign.md)中的 6 格已被持续运行决定取代。
- 首次默认一个 Omp；新增本机 Agent 不经过内存门槛，仍须通过并发、目录、程序和执行授权检查。
- 仅允许当时目录支持的本机 Agent。旧 WPF 代码侧目录以 `Agents.All` / [EMBEDDED-TERMINAL.md](EMBEDDED-TERMINAL.md) 为历史实现（含 Cursor CLI、Pi、Kimi、Qoder、Qwen、Gemini、OpenCode、Aider、Kiro、Copilot 等及 `user-*`）；**已不再作为 ChipDeck 现行产品能力**。本文早期「Omp、Codex、Claude Code」列举已冻结。已移除或未知类型（含 `Agents.Retired` 如 Hermes）只读保留并停用，不能因旧配置存在而新启动。
- 同一普通 Git 仓库可创建独立 worktree，保存分支和目录记录；检查跨批次的受管目录占用，保留原项目，人工审阅合并。
- 可选共享 CPU 限额、受管进程归属、同仓库 Git 准备互斥、轻量资源观察、可撤销授权、启动回执和异常恢复。
- 键盘完整操作、明暗/高对比度、DPI/文本缩放、可读错误与实际恢复入口。

### 3.3 旧 WPF 第一版排除项

本节记录当时的第一版范围。ChipDeck平台适用总规格中的范围决定。

自动拆任务、自动合并、自动结束/恢复空闲会话、WSL、内置代码编辑器、插件市场、自动更新服务、自动 worktree 清理、自动下载安装或登录 Agent。

不采集聊天记录，不保存 API Key 或 SSH 密码/私钥内容，不额外启动“管理 Agent”。第一版的资源监控是操作系统进程监控，不调用模型。SSH/VPS 执行、远程维护与同步已按用户决定退出范围；旧设计保留在 3.4。

### 3.4 远程执行（历史规格，2026-11-29 已退出范围）

> 本节仅保留旧行为与证据背景；以下启动、维护、同步、释放及挂接入口不再是当前功能承诺，远程活测不再是当前门禁。旧配置与未知记录只读保留，不自动连接、转换或终态化。

2026-11-27 行为补充：SSH 255 仅表示本地连接丢失，保留同步会话和占用，不在析构中 flush/terminate；远程工作 Shell 退出同样不终结原 Agent。操作员重新挂接打开同目录的工作 Shell，不恢复原 Agent 的 PTY/TUI。已支持的 `-p` 续接可反复规范化同一继续参数并替换本次说明；含不同会话选择参数仍拒绝。SSHFS 只挂载远端目录，不上传本地项目或构成双向同步。

允许把单个槽位指向已登记的 Linux SSH 主机，在远程目录启动受支持的 CLI Agent。本地配置窗口仍负责主机与槽位登记、启动预约、状态和回执；终端输入输出继续由 Windows Terminal 承载。远程进程不创建本地 Job，也不按本地内存或 CPU 压力拦截；远程主机负责其 CPU 与内存。

**三台同权（2026-11-18 产品决定）。** 对等的三台机器是操作者的本机 Windows（本机）、京东云 VPS（文档称京云）、阿里云 VPS（文档称阿里云）。文档不写真实主机名、地址、用户名或密钥。同权是工作区对等：任一台上的 agent 都可以修改共享的项目工作区，另外两台必须看到同一批文件。京云与阿里云上的 agent 仍在各自的远端机器上运行。同权的实现方式是必须的双向工作区同步。远端进程没有本机文件系统的直接访问权，也不能不经同步就改本机上的任意文件。

同权模式要求双向同步。推荐机制是 Mutagen。规格里已经允许的 SSHFS（`SshfsMount`）仍是原有挂载备选。不新增其他同步后端，也不把 SSHFS 新写成三台之间的同步机制。同步模式 `None` 下，各机只看见自己的目录，表现得像互相断开，因此不是同权。已实现的是 SSH 远程执行，以及可选的 Mutagen 或 SSHFS；当前实现仍允许选择 `None`。选了 `None` 的这次启动不是同权。本文不把「拒绝 `None`」写成已实现，也不把 §83–§84 已有的单对活测改写成三台同权已活测。2026-11-19 更新：主机编辑器保存与启动准备两层已拒收 `None`（IMPLEMENTATION §92）；本段其余内容保留为 2026-11-18 设计记录。

**当时的 6 个窗格名额包含远程条目。** 当时的 Worker reserve/begin 和界面 `ActiveAgentCount` 把所有本机与远程非终态 agent 算入 `MaxConcurrentAgents = 6`。`Disconnected` 在操作员确认释放前继续占一个名额。远程批次不计入本地内存和 CPU 压力，远程进程不创建本地 Job，适用远端主机自己的限额。

认证使用 `ssh-agent` 或配置中的私钥路径，并以 `BatchMode=yes` 禁止交互输入密码。本机可以对已登记主机做免密连接自检、版本检查，以及显示确切命令并二次确认后的 Agent 升级（IMPLEMENTATION §83）。配置只保存主机地址、端口、用户名和可选密钥路径，不保存密码或私钥内容。每个槽位有独立的「运行位置」下拉，列出本机和已登记主机；Agent 下拉只列当前位置的程序（UX14，§84）。选择主机后绑定该主机，远程目录为空时按 `~/work/<项目名>` 派生，把运行位置改回本机则解除绑定。删除远程多余文件必须显式确认。同步会话名写入 `attempts/<id>/sync-session.json`，供同步徽章在配置窗口重启后继续匹配（§84）。槽位可以只读查看同步回本机的改动；详情可以只读查看远端资源。

远程内存上限已实现（2026-11-19 [规格](superpowers/specs/2026-11-19-remote-memory-limit-spec.md)，R45）：主机级 `MemoryLimitMib`（256–65536 MiB，留空不限制）在准备层换算为 `RemoteExecutionSpec.MemoryLimitBytes`，启动命令以 `systemd-run --scope -p MemoryMax=<bytes>` 包裹并先守卫 systemd-run 可用性（缺失即 fail-closed）；出界值拒收。界面可以宣称该限制，但必须连同「远程主机需有 systemd-run」一并说明。远程启动命令另注入固定的 `NODE_OPTIONS=--max-old-space-size=1024`（1024 MiB，只作用于 Node 老生代堆，非 Node 进程忽略该变量）；该注入仍是护栏，不是内存上限合同本身。真实 VPS 上的 scope 生效、超限终止与非 root 拒绝路径仍是 opt-in 活测待办。

`Disconnected` 保持非终止，直到操作员在「核对并确认释放」中判断远程进程已不在、填写原因并二次确认（协议 `release-remote`，回执 `operator-release.json`，R28，§83）。判断为仍在或无法判断时不释放。这条回归使用 fake-ssh，不依赖真实 VPS。为在实际使用中维持同权，操作员可以另用「核对并确认重新挂接」（协议 `reattach-remote`，回执 `operator-reattach.json`，R33，§89）：只有确认后才核对远程进程；仍在则把同一条账本挂回同一主机、同一目录的本地 SSH，原来启用了 Mutagen 或 SSHFS 的会重新建立同步，同步模式为 `None` 时不会写成已同步，这次启动也不是同权；已不在、尚未启动或无法判断则拒绝，账本不变，不自动释放。确认释放不发起重新挂接，重新挂接也不代替确认释放。重新挂接不释放预算，也不把尝试标成已结束。自动重连不在这项要求内，也未实现。确认释放只结束本地账本占用，不承诺结束远程主机上的进程。

真实双 VPS 活测和发货预览包复验已记在 IMPLEMENTATION §83–§84，文档只引用证据路径。R29 是 opt-in 记录，不进 CI，也不是浸泡或长稳。§84 记录的最近一次完整门禁是 `scripts/test.ps1` 退出 0；该节对隔离 `--ui-check` 写出 397/397，对完整门禁的 UI 条数没有另写数字。本文档对齐没有重跑门禁，不新增通过数，也不补写完整门禁的 UI 条数。

上述能力仍是技术预览。下面这些不因本节关闭：G4；ACCEPTANCE §11 浸泡；独立人类可用性；远端 CI；配置窗口完全退出后的会话通知补播（托盘后台可以继续）；同标题终端召回可能选错窗口；句柄全部丢失的旧池仍须重启后再核对；工作集回收不证明 commit 下降。

远程执行的状态、分域、校验、同步和安全合同见 [远程执行规格](superpowers/specs/2026-11-17-remote-execution-spec.md) 与 CONTRACTS C14。已收口项与仍开放的发布条件见[收口计划](superpowers/plans/2026-11-17-gap-close-plan.md)。冲突、离线与传播延迟的目标行为见 [同步可靠性设计](superpowers/specs/2026-11-18-sync-reliability-design.md)。该设计尚未实现；现有单链路徽章和 §83–§84 的单对活测仍保持原记录，不构成三台当前已收敛。

## 4. 旧 WPF 使用流程

普通任务的独立目录策略对单项队列派发同样生效，实际 worktree 与尝试绑定。新任务继承已配置 CLI 路径和参数，可编辑程序位置。Node.exe 手工入口脚本保留在版本、交付、续接探针中，升级会改变身份。任务表单在原窗口校验和保存，失败保留草稿。槽位查看改动按实际启动尝试的 Cwd 展示。远程主机表单的历史行为见 §3.4。

旧 WPF 任务文件使用 schema 6，旧 1–5 在内存迁移，正常保存时写入 6。写入前保存不可变内容快照，缺主文件但有备份或快照时暂停队列。活动卡片上限 200，保留卡片 1200，活动尝试 1000。自动容量维护与显式迁移每批最多归档 200 条已核实终态的尝试，单份归档最多 8 MiB，引用最多 10000。先核验归档再移出活动文件，保留领取记录、原始证据与搜索入口。显式恢复或迁移后暂停队列，归档与保留条件见 [CONTRACTS C8](CONTRACTS.md)。

```text
拖入项目 → 选择/复用组合 → 勾选本次启动项
                             ↓
                验证路径、CLI、Git 和资源
                     ↙                 ↘
      路径/CLI/Git 不满足：原地修复   满足：准备工作目录
                     （新任务的内存读数用于观察）
                                          ↓
                                创建终端与受控进程
                                          ↓
                               显示逐项回执和异常
                                          ↓
                             在终端工作 → 审阅合并
```

首次建立组合后，常用路径是“拖文件夹、点启动”。受限冻结任务仍按原策略执行，历史模式见 [CONTRACTS C2](CONTRACTS.md)。

同项目协作示例：两个 worktree 从同一提交出发，Omp 处理界面、Codex 处理启动逻辑；双方约定接口，最后人工合并并运行集成测试。有依赖的任务分阶段运行，不能凭窗格数量承诺线性提速。

## 5. 旧 WPF UI 语言和风格

- **视觉设计语言：Windows Fluent 原则，偏紧凑工具界面。** 使用原生交互习惯、低饱和中性色、系统强调色、明确焦点和有限动效。WPF UI 可提供接近 Fluent 的控件，但不把它称为微软官方 WPF Fluent 2 实现。
- **界面语言：简体中文。** Agent 名称、命令、路径保留原文；资源文本用用户能理解的词，例如“本次启动”“内存不足，暂缓启动”。
- 旧预览采用 **C# / WPF XAML** 与 JSON 配置，当前工程目标为 `net8.0-windows`。当时的 .NET 10 发布迁移提议留作历史。见[旧模块架构](ARCHITECTURE.md)。
- **设计技能：`unslop` 用于方向、间距、色彩、文字层级和实际截图审查；`trellis-update-spec` 用于可测试合同。** 按原生应用适配，不照搬网页大标题、hero、图片生成或网页版尺寸。
- 文档排版、PPT、社交卡片类 skills 不用于本应用 UI；当前也没有一个可直接代替 WPF 可访问性测试的专用 skill。

详细五行设计方向、token、逐屏规格及状态见 [UI-DESIGN.md](UI-DESIGN.md)。设计完整不靠堆装饰，而靠常态、空态、失败、等待、禁用、恢复都定义清楚。

## 6. 旧 WPF 技术架构与线程

```text
WPF 配置窗口（可关闭）
       │ 结构化配置、启动计划
       ▼
启动/工作目录准备层 ── 同仓库准备串行，Job 关联公共受管进程组
       │
       ├─ Windows Terminal：显示与交互
       └─ 轻量资源监控进程：仅有受管任务时运行
                  │ 资源准入、进程组、回执
                  ▼
            每格小型 Runner
                  ▼
       Agent 及可归属的工具子进程
```

| 组件 | 责任与限制 |
| --- | --- |
| WPF UI | 单个 UI Dispatcher；只呈现状态，不能同步等待进程/磁盘 |
| AgentCatalog | PATH/PATHEXT 与显式路径解析；后台探测上限 2 |
| LaunchPlanner | 不可变计划、有效格顺序、实际布局；纯逻辑可单测 |
| WorktreePreparer | 仓库身份、基线、分支、目录，以及跨批次目录占用。同仓库可取消地等待，不同仓库可并行 |
| TerminalLauncher | 仅结构化 Terminal 操作，不模拟按键，不依赖固定 sleep |
| ResourceMonitor | 单实例；预算/授权/目录占用的串行仲裁；1 秒接收节拍，受管采样最短间隔 2 秒；UI 状态轮询按 1/2/30 秒自适应；既无受管负载也无待核对提交且空闲 15 秒后退出 |
| PaneRunner | 原生控制台入口、逐格回执、受控创建和等待，不加载 WPF |

优先使用 `async/await`，阻塞操作交给有界后台执行。探测并发最多 2，配置写入和进程提交串行。早期全局串行的 Git 准备已改为按物理仓库身份协调。UI 线程避免 `.Wait()`/`.Result`，后台避免每窗格长期轮询或递归扫描整个项目。

历史提案曾考虑为资源监控和 Runner 采用 .NET 10 Native AOT。旧工程的运行目标见本页 §5，控制台兼容性和资源预算的实测见 [IMPLEMENTATION](IMPLEMENTATION.md)。

**与 v0.3 的重要调整：** 持续资源保护需要轻量常驻组件，因此取消“完全无后台”的承诺。它只跟随受管进程存活，不是开机服务；显式后台或 GUI 意外退出后仍单独报告其开销。

## 7. 旧 WPF 性能与保护原则

旧模块内存行为与受限冻结任务的兼容公式见 [CONTRACTS C2](CONTRACTS.md)。

- 首次默认一个 Agent；新启动不因内存、提交余量或采样不可用等待，实际并发仍不得超过 16。
- 使用一个受管进程组的总 CPU 配额，Agent 与 Git 准备合计，不给每个窗格或阶段各一份整机配额。
- 新 Agent 及其工具后代不设置 Job 内存上限，也不注入工具前内存检查或工具并发配置；内存用量、峰值和采样有效性如实显示。已有受限 Job 保留原设置，历史错误不改写。
- 目录占用、执行身份或保存状态未确认时继续阻止新增任务；不因一次内存读数自动重试或结束正在写文件的 Agent。
- Terminal 与配置窗口不放入 Agent 的 CPU 限额组，尽量保留交互响应。
- 保护范围是通过本应用创建、成功加入进程组的进程及受约束子进程。外部已有浏览器、服务、手工启动 Agent、GPU 驱动和磁盘负载不在完全控制范围内。
- 无法建立 Job 归属或 CPU 控制时仍明确拒绝；unlimited 是显式内存策略，不能成为跳过进程管理的回退路径。

历史只读采样（2026-11-09）：Windows 11，16 个逻辑处理器，AMD Ryzen 7 7735H；系统可见物理内存约 15.2 GiB，当时可用约 1.2 GiB。它是瞬时快照，不代表空闲基准。当时暂定准入规则会阻止新增 Agent；该门槛已被 2026-11-29 的 unlimited 决定取代。本次规格更新没有增加压力实测或关闭用户程序。

目标为：启动器温启动 P95 ≤ 1 秒、拖入后的可见反馈 P95 ≤ 100 ms、UI 空闲 CPU 平均 < 0.5%；GUI 意外退出后监控器和两个 Runner 合计 Private Bytes ≤ 64 MiB、空闲 CPU 平均 < 0.2%。这是待实测预算，替代 v0.3 未考虑持续监控的 30 MiB 假设。完整测量方法和桌面响应性门槛见验收文档。

## 8. 旧 WPF 崩溃与数据边界

- 预期错误在功能边界处理；未知致命错误退出相关组件，保留最后有效配置和启动记录。不能用全局 `catch` 后继续执行掩盖损坏状态。
- 启动器崩溃不应结束已运行 Agent；监控器故障不自动终止其进程组。明确禁止由配置窗口持有的 kill-on-close 控制链。
- 没有启动回执只能判定“未确认”，不能自动视为“未启动”重试；尚未领取的请求可以持久撤销，已领取/正在创建则先核对，不直接释放预算。
- 配置原子替换、保留上个有效版本；版本迁移先备份；多实例同用户只允许一个配置写入者。
- Git 与进程创建存在跨进程崩溃窗口，用可追溯操作记录和核对恢复处理，不声称实现全局事务或 exactly-once。
- 不保证断电、系统崩溃或 Windows Terminal 被关闭后 Agent 继续运行；保留的是配置、Git 文件和可验证记录，不是运行内存。

## 9. 旧 WPF 实施顺序与门禁（历史）

| 阶段 | 交付 | 必须通过的检查 |
| --- | --- | --- |
| G0 规格 | 本文、详细设计、合同、验收、review | 无未处理的规格冲突；产品形态为当前提案 A |
| G1 高风险技术验证 | 真实 Omp/Codex/Claude、创建时 Job 关联、授权撤销、Git 准备限额、故障回执与内存基线 | R13～R15/P09 的防护可行，交互正常，崩溃不连带运行任务；失败先修，不做大 UI |
| G2 原生交互原型 | 拖拽、组合、独立 Agent profile、完整快照、目录与资源提示 | F15～F17/V09 通过；键盘主流程、真实 WPF 截图与 DPI 验收 |
| G3 功能闭环 | worktree、跨批次占用、单实例配置、部分失败恢复、实际分屏 | F14/R16 及功能矩阵通过，数据和进程身份无歧义 |
| G4 发布候选 | 自包含包、测试/性能/视觉报告、已知限制 | P0/P1 实现问题为零，响应性门槛通过，再评估分发 |

v0.6 / v0.6.1 的 G1～G3 曾留下可运行证据，当时未完成全部门禁。代码审查方式为自审。实施证据见 IMPLEMENTATION §83–§84，当时的开放项见[缺口收口计划](superpowers/plans/2026-11-17-gap-close-plan.md)。当前发布范围和责任分别见[总规格](superpowers/specs/2026-12-05-embedded-agent-workbench-design.md)和 [LEG 责任账](AGENT-PLATFORM-LEGACY-GAPS.md)。

远程执行曾增补到 v0.6.1。R28 操作员确认释放、R29 活测在 IMPLEMENTATION 留存，原 G1～G3 的本地证据单独记录。三台同权是 2026-11-18 的决定，操作员确认的重新挂接记录见 IMPLEMENTATION §89（R33，fake-ssh）。R45 的 systemd scope 引入记录见[旧规格](superpowers/specs/2026-11-19-remote-memory-limit-spec.md)，后续 R33/R45 的真实 VPS 活测记录见 IMPLEMENTATION §94。§3.4 记录该范围的退役决定。

## 10. 旧 WPF 选型参考和来源（历史）

| 项目/资料 | 用途与限制 |
| --- | --- |
| [microsoft/terminal](https://github.com/microsoft/terminal) | 直接复用终端；MIT；本机已安装 1.24.12741.0，实际激活方式需测试 |
| [herdrdev/herdr](https://github.com/herdrdev/herdr) | 参考会话组织；本轮前序索引的 LICENSE 为 Apache-2.0，采用前再核具体版本 |
| [lepoco/wpfui](https://github.com/lepoco/wpfui) | 可选原生 Fluent 风格控件，MIT；不替代可访问性验收 |
| [hermes-hq/hermes-ide](https://github.com/hermes-hq/hermes-ide) | 产品交互参考；BSL 1.1 源码可见，非本项目代码基底 |
| [asheshgoplani/agent-deck](https://github.com/asheshgoplani/agent-deck) | 会话 UX 参考，Windows 安装路线依赖 WSL/tmux |
| [Git worktree](https://git-scm.com/docs/git-worktree) | 隔离目录、分支和共享元数据边界 |
| [Windows Terminal CLI](https://learn.microsoft.com/en-us/windows/terminal/command-line-arguments) | 分屏、命名窗口与参数传递 |
| [WPF 线程模型](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/threading-model) | Dispatcher、有界异步、避免 UI 等待 |
| [Windows 可访问性清单](https://learn.microsoft.com/en-us/windows/apps/design/accessibility/accessibility-checklist) | 键盘、文本、对比度；WPF 行为需实际验证 |
| [WPF 异常事件](https://learn.microsoft.com/en-us/dotnet/api/system.windows.application.dispatcherunhandledexception) | UI 线程异常不覆盖所有后台异常 |
| [Windows Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects) | 进程组、继承、生命周期 |
| [创建时关联 Job](https://devblogs.microsoft.com/oldnewthing/20230209-00/?p=107812) | 避免先创建再关联的孤儿窗口；多 Job 失败/回执恢复仍需单独验证 |
| [CPU 配额](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-jobobject_cpu_rate_control_information) | 总 CPU hard cap、嵌套限制 |
| [内存限制](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-jobobject_basic_limit_information) | 硬上限让超额内存提交失败，不是无损压缩 |
| [.NET 支持策略](https://dotnet.microsoft.com/en-us/platform/support/policy) | 当时用于评估 .NET 10 LTS。旧预览技术验证记录只确认了 SDK 8.0.419 |

来源核查使用官方文档与项目搜索索引，没有本地运行第三方参考项目或进行其代码审计；直连抓取受当前网络地址校验限制。采用前锁定版本、许可证和依赖。上述推荐不以 GitHub 星数作为性能证据。
