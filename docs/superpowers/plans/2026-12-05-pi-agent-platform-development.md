# Pi 嵌入式 Agent 平台完整开发计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans. 按阶段及依赖顺序执行，checkbox 记录交付，逐子项目完成 spec → 实现 → 验证。按当前会话授权组织执行，可将独立文件/模块交给不同Agent；不自动提交或推送。

**Goal:** 交付基于 Pi 源码派生的嵌入式 Agent 平台。Windows 优先，桌面与 CLI 共用内核，覆盖 MCU、嵌入式 Linux、FPGA 和 PLC。按实际工具与设备证据分别交付工程能力、Embit模型直连、扩展、知识库与提示词系统。

**Architecture:** Tauri 2/React UI 与 CLI 共用后台工作区服务；Pi 派生 Node sidecar 提供 Agent 核心；薄 Rust shell只代理具名窗口命令和OS生命周期；Windows Host为实际执行/权限权威，不复制业务账本。

**Tech Stack:** TypeScript/npm、Tauri 2/React、固定随包WebView2 runtime、Pi固定源码及Node sidecar、.NET 10 LTS Windows Host（旧项目保持.NET8）；既有数据保留兼容与回滚保护，旧启动器产品和UI不再交付。

**Spec:** [总 spec](../specs/2026-12-05-embedded-agent-workbench-design.md)。这是完整交付图，P0/P1 的逐步代码/测试任务见 [底座计划](2026-12-05-embedded-agent-workbench-m1.md)。后续独立子项目进入开发前锁定细节 spec，不把未检查的第三方接口当既有实现。

## Global Constraints

- 当前产品壳为Tauri 2 + React/TypeScript；引用Electron的旧F03 probe是历史兼容证据，不能作为新壳包/安全/AP验收。Windows x64应用包固定携带同版WebView2 Fixed Version runtime。

面向Flash执行模型的逐步骤拆分见[执行规则与任务包](../../AGENT-PLATFORM-EXECUTION.md)。本文件保留阶段依赖和完整范围，F/S/E包细化文件/步骤/断言，不形成另一套规格或动态状态。当前下一步只在HANDOFF维护。

未来升级与新增能力沿公共契约 §23 的版本/能力协商、命令帮助、声明式面板、扩展生命周期和升级回退。S09 与 S10 按服务计划消费已验证的 S04-A 模型直连接口。

- Windows 首发，架构预留 macOS/Linux；STM32 和 ESP32 都需要，先通用底座。
- 产品范围按总 spec §1.1 的现行用户决定；2026-12-08确认移出旧启动器产品内容。四领域、Embit模型直连和用量预算、HTTP/SOCKS 出站连接及工作区迁移继续交付。New API/CCS 替代、管理、迁移、接管及模型反代属于用户移出项。历史代码、配置、数据与证据保留。Rust 选型沿 §2.3。
- 当前工程能力并入Embit编辑器/任务/设置，按AP交付命令可达、权限与恢复；旧工具箱修复、旧UI重建及旧启动器产品验收退出。复用代码和现存数据的保护继续验证，源码、配置、数据与历史证据保留，不因文档退役删除。
- 新产品使用 Pi 源码二次开发，禁止用全局 Pi CLI 包装冒充完成。
- 旧 Core 纯 BCL、零新增第三方 NuGet；新 TypeScript 依赖固定 lockfile，许可与源码来源留证。
- 执行权、设备排他、幂等、防重复副作用、未知占用保留和恢复语义不得因重构降低。
- UI 与 CLI 使用同一服务/权限/记录；实现顺序先由 CLI/协议形成可用闭环，再由桌面接入同一内核。每个模块进入桌面交付时仍须交付真实 UI 和失败状态，CLI 通过不等于 UI 或完整产品通过。
- 所有 AP01–AP33 初始未执行，只有 未执行/通过/失败/受阻；真实模型/板卡、软件仿真与夹具分开。
- 应用、图形安装器和独立 bootstrap 均验收实际安装与交互。S09/S10/E02/E03 负责自动审查和调试。S07–S09/S17/S18 负责关键事实与数值条件。串口、TCP/UDP、Wi-Fi 沿资源专项在 E10 分轮交付，目标板配置归 E20。

## 总任务与依赖

从F01仓库/输入基线开始：保留未提交成果，冻结本轮实际输入、必要的包身份及数据安全证据。F02旧工具箱/UI修复与S03均为user-removed；55个任务编号中53个活跃、2个退役。F03依赖F01，F13只依赖F12，旧产品故障不再阻塞底座或发行。[LEG历史与保护映射](../../AGENT-PLATFORM-LEGACY-GAPS.md)仅追溯原始结果，并把仍适用的数据/进程保护映射到当前Embit AP。

| 阶段 | 交付模块 | 主要验收 | 依赖 |
|---|---|---|---|
| P0 | 架构/数据/接口、源码基线、设计系统与关键屏 | AP12/AP20 基线 | 无 |
| P1 | 自有运行时、Host、会话、任务、CLI-first 命令注册表与提示词基础，随后接入桌面 UI | AP02/AP16/AP21/AP22/AP25 基础 | P0 |
| P2 | 模型直连、MCP/skills/插件基础 | AP09/AP19 | P1 |
| P3 | 工程/编辑/LSP、多工具链/变更/构建、任务修复、软件仿真、既有项目基础接入、FPGA/PLC画像与离线仿真 | AP01/AP03/AP04/AP14/AP16/AP26/AP31/AP32/AP33 分支 | P1/P2；E22/E23/E24按实际包与子分支前置 |
| P4 | STM32 与 ESP32 双链路、串口/网口/Wi-Fi资源、烧录/板上测试 | AP05/AP06/AP17/AP24 | P3 |
| P5 | 深度调试/质量/性能优化、知识库/资料包/长期记忆/选型、系统集成、扩展深化/提示词评测、既有项目复用、FPGA/PLC厂商工具与指定设备闭环 | AP07/AP08/AP15/AP18/AP19/AP21/AP23/AP27/AP28/AP29/AP30/AP31/AP32/AP33 | P2/P3；物理分支等待所需P4公共能力，不等待无关整包 |
| P6 | Embit功能/AP闭环、移出项排除、现存数据安全迁移、UI 收口、可复现发行 | AP10/AP11/AP12/AP13/AP20/AP22 | 各阶段 |

阶段可在独立模块持续推进；被硬件/授权阻塞的项保持受阻，不能被其他阶段通过掩盖。这里的阶段不是降低最终范围的优先级借口。

## P0 / P1：底座和 UI 基准

按详细底座计划完成源码引入、契约、生命周期、只读工具、任务恢复、提示词基础与 CLI/协议闭环。先用 CLI 验证帮助、诊断、只读发现、输入校验、JSON/退出码及权威任务行为；待共享服务接通后，再提交对应桌面关键屏和真实 Agent 首屏。两种入口始终调用同一服务、权限和记录，做到新包在独立目录运行、不依赖全局 Pi。实际修改复用代码时运行相关回归；旧平台全门禁及旧UI修复不作为新产品前置。

## P1-B / P2-C：统一命令与图形工作台基础

**Files:** `packages/contracts/src/commands.ts`、`packages/workspace-service/src/commands/{registry,parser,dispatcher}.ts`、`apps/desktop/src/features/commands/`、`apps/cli/src/commands/`、`tests/platform/commands/`。界面选择/动作/布局契约位于 `packages/contracts/src/workbench.ts`，布局持久化位于 `apps/desktop/src/features/workbench/`。

**Interfaces:** [专项spec](../specs/2026-12-05-commands-build-simulation-performance.md)的CommandDefinition/CommandInvocation及[UI规范](../specs/2026-12-05-agent-platform-ui.md)的选择上下文/动作状态；所有入口转同一OperationId与冻结请求，执行依旧走ToolBroker。

- [ ] 先实现parse/validate与只读命令注册、`/cancel`控制通道，测试中文引号、IME回车、粘贴、未知命令、字面斜杠和代码块零执行（AP25.01/.02）；用AP25.03的UI/CLI对照夹具证明同一OperationId只派发一次。
- [ ] P1交付/help、/status、/model、/target、/cancel、/resume及命令面板/补全；命令只展示已接通服务的动作，未来功能显示明确不可用原因。P2接固定版本skill/MCP prompt/plugin action，测试补全后撤权、同名冲突、恶意文档和core别名保护（AP25.04）。
- [ ] 工作台建立开发/调试/测量/仿真/性能预设，布局恢复只存视图偏好；运行上下文仍由服务权威恢复。先用标明synthetic的夹具完成跨目标晚到事件和过期结果测试，再在各功能阶段接实际服务。
- [ ] 按AP12.05–.09验证可达性、面板联动、运行中取消和大数据响应；P1仅核对基础子集，AP12总体保持未执行直到各图形流程和实际包验收完成。

**验收:** AP25及AP12对应子项；P1不把插件/硬件尚未接通的命令算已完成。

## P2-A：模型直连

**Files:** `packages/model-router/src/{provider,capabilities,routing,credentials,usage}.ts`、各直连协议 adapter、`apps/desktop/src/features/models/`、`tests/platform/model-router/`。

**Interfaces:** Provider 提供 models、capabilities、stream、cancel、health 与 authStatus。实际请求冻结 provider、凭据、模型、配置 revision 及 OperationId。

- [ ] 按 S01 固定 OpenAI Chat/Responses、Anthropic、Gemini 的消息、工具、终态、取消和实际协议证据。
- [ ] 验证参数分片、多轮工具、401/429/超时、取消与断流、未知用量以及已派发不重放。
- [ ] 按 S02 完成 Host 凭据、出站 HTTP/SOCKS 和 Egress。按 S04 完成项目/角色/子 Agent 绑定、分阶段测试、冻结配置、实际来源和预算。
- [ ] 对已授权的真实官方或兼容 API 验证连接、普通文本、工具、取消、认证失效与用量。记录实际支持范围和缺失证据。

**验收:** AP09，真实请求与本地夹具分别留证。

## P2-B：MCP、Skills 和插件基础

**Files:** `packages/extension-host/src/{host,manifest,permissions,registry}.ts`、`mcp/`、`skills/`、`apps/desktop/src/features/extensions/`、`tests/platform/extensions/`。

**Interfaces:** extension ID/version/digest、scope、hostApiVersion、capabilities、permissions；工具调用必须附当前 SessionId/AttemptId/ToolCallId/授权。

- [ ] 子 spec 核对官方 MCP SDK 的固定版本和许可，明确 stdio/Streamable HTTP、tools/resources/prompts 及采样/交互能力支持矩阵。
- [ ] 先写发现/冲突、断管/重连、工具超时/取消、错误凭据、非法 manifest/host 版本、加载失败测试；实现 server 生命周期与隔离进程。
- [ ] Skills 导入/查看/编辑/版本/项目绑定/按需加载，测试同名冲突、资源缺失、规则优先级、迁入脚本不自动执行。
- [ ] 插件安装预览、能力授权、启停/崩溃隔离、更新与回滚；活动会话冻结版本，Renderer 不直接加载高权限插件代码。
- [ ] 用一个实际 MCP server、一个真实 skill 和一个示例插件验证 UI→runtime→工具→回执；卸载保留用户数据并核对恢复。

**验收:** AP19 的扩展管理；角色分工在 P5-C 深化，不能提前将全部 AP19 标通过。

## P3：工程、代码理解与构建修复

**Files:** `packages/workspace-service/src/projects/`、`packages/code-intelligence/src/`、`packages/embedded-tools/src/{build,artifacts,patches}/`、`apps/desktop/src/features/{editor,projects,changes}/`、`tests/platform/projects/`。

- [ ] 固定 Project/Target/EnvironmentProfile/BuildPlan/ArtifactManifest 契约；按专项spec识别 ESP-IDF、CMake/Ninja、PlatformIO、CubeIDE、Keil MDK、IAR EWARM，目标冲突不自动改工程。商业工具使用本机许可，未具备环境的adapter验收受阻。
- [ ] 文件树、搜索、Monaco 编辑/Diff、Git 状态、选择应用/撤销与保存冲突；写入批准绑定原文件摘要，在工作树内验证。
- [ ] 接 clangd/LSP、compile_commands 和目标切换；符号/引用/补全/诊断提供 UI 和 Agent 查询，缺编译数据库有明确诊断。
- [ ] 构建环境/工具版本冻结，结构化命令由 Host 执行；诊断跳转、取消及子进程排空；产物绑定源码/配置/工具哈希，旧产物拒绝冒充本次结果。
- [ ] configure生成文件预览、目标/ABI/SDK变化cache隔离、输出目录单写者、owned-root clean及依赖离线策略；测试同目录并发、错误clean根、PATH指向不同编译器和旧产物残留。构建不得隐含upload/flash（环境AP04.04，cache/clean与无隐含flash为AP04.05）。
- [ ] 六类adapter各交付安装版本/原生工程/target的能力记录，以及成功、失败、取消、缺工具或许可的证据；编译、诊断、LSP、烧录与调试独立标状态。验证compile_commands目标切换/厂商扩展降级，不能用LSP通过代替真实编译（AP04.06）。
- [ ] 实现计划/检查点/恢复、修复最多3轮、预算/无进展停止、任务验收项；人工修改后 diff 冲突不覆盖。
- [ ] 隔离工程分别引入实际编译错误，完成分析→差异→应用→重建→报告；测试缺工具、构建失败/超时、源码变化与断电恢复。

**验收:** AP01/AP03/AP04/AP14/AP16；UI 与 CLI 对同一工程产生相同任务/产物记录。

## P3-B：无板软件仿真

**Files:** `packages/contracts/src/simulation.ts`、`packages/embedded-tools/src/simulation/{service,profiles,evidence}.ts`、`packages/embedded-tools/src/simulation/adapters/{renode,espressif-qemu}.ts`、`src/AgentLauncher.Host/Simulation/`、`apps/desktop/src/features/simulation/`、`tests/platform/simulation/`。共同调试协议先在 `packages/embedded-tools/src/debug/` 定义，实机后端在P5-A完成。

**Interfaces:** 专项spec的SimulationProfile/SimulationService；冻结模型/固件/初始状态/时钟/种子，虚拟DebugSession带仿真来源，不使用物理DeviceLease。

- [ ] 固定发行包/运行时和目标模型，校验Windows启动与许可；选择一个明确STM32模型及一个Espressif支持目标，用本地产物替换自动下载ELF，持久Flash/eFuse隔离。
- [ ] 先验证不支持外设场景在开始前拒绝；固定模型/种子重复运行取得一致断言。主机native测试仅证明业务逻辑，不计MCU仿真（AP26.01/.02）。
- [ ] 实现start（内部登记created）/pause/resume/reset/inject/snapshot/restore/stop/exportEvidence，所有写状态动作进入操作账本。模拟器不支持快照或控制功能时返回能力不足，不制造空成功。
- [ ] 同DebugService完成断点/栈/变量/继续/取消，界面持续显示仿真标签；验证端口占用、缺运行时、模型访问错误、崩溃、取消排空及快照损坏隔离（AP26.03–.05）。
- [ ] 用真实引擎输出生成场景/刺激/虚拟时间/限制报告；未跑引擎不得把UI录制样本标仿真验收。

**验收:** AP26；此阶段不依赖物理板卡，实机Debug/测量仍独立验收。

## P4-A：设备、串口与两类烧录

**Files:** `packages/embedded-tools/src/{devices,flash,serial}/`、`src/AgentLauncher.Host/Devices/`、`apps/desktop/src/features/{devices,serial}/`、`tests/platform/hardware/`。

- [ ] 固定设备身份/lease、FlashPlan、多段产物、串口状态与恢复契约；复用既有服务前写适配契约测试。
- [ ] ESP32 使用工程生成的偏移/分区元数据；STM32 使用明确芯片/探针/ELF 或地址；拒绝错目标、变化产物与偏移重叠。
- [ ] 串口收发/UTF-8/HEX/时间戳/搜索/导出/DTR/RTS；发送和控制操作显式授权，采集有界。
- [ ] 烧录流程批准→串口让位→lease→核对设备/产物→执行校验→恢复监视，失败/取消不丢原状态。
- [ ] 分别在真实 STM32 与 ESP32 工程验证，包含拔线/换板/被占用/烧录失败；没有设备时保留受阻。

**验收:** AP05/AP06；界面显示构建、烧录校验、板上验证的独立状态。

## P4-B：板上自动验收

**Files:** `packages/embedded-tools/src/verification/`、`apps/desktop/src/features/verification/`、`tests/platform/hil/`。

- [ ] 规则定义绑定构建 ID、设备、启动时间段、期望日志/设备命令/超时，人工测量以单独证据记录。
- [ ] 先测试旧 PASS、错误板卡、断连、缺少自测项和超时，均不能通过；实现实际规则引擎和日志证据定位。
- [ ] UI/CLI 运行测试套件、查看每项证据、失败重试和历史对比；保留固件/配置/规则版本。
- [ ] 两类真实目标至少各完成一个可重复自测流程，并演练失败恢复。

**验收:** AP17，不以进程 exit0 代替设备功能通过。

## P4-C：测量、总线与仪器

**Files:** `packages/measurement-tools/src/{adapters,sessions,capture,decode,rules}/`、`apps/desktop/src/features/measurement/`、`tests/platform/measurement/`。

- [ ] 子 spec 固定 InstrumentAdapter、MeasurementSession、CaptureArtifact、触发/采样与解码契约，核对实际仪器和 sigrok/SCPI/VISA 适配许可。
- [ ] 先用可审计录制样本测试时钟/PWM/I²C/SPI/UART，再接实际采集；加入采样不足、触发未命中、数据溢出、错误通道和解码配置的失败测试。
- [ ] 实现波形/游标/协议事件/统计/导出 UI、Agent/CLI 接口、数据摘要/量程/时间与固件关联。
- [ ] 实现被动采集授权和主动总线/电源输出的单独批准；设备冲突、取消、断连和输出停止失败均不得假报成功。
- [ ] 在真实时钟与 I²C 信号上验证采集→解码→规则→报告；SPI/UART 与其他协议按支持矩阵逐项补齐，录制样本结果不能替代仪器实测。

**验收:** AP24，并接入 AP17 板上验收；无仪器保持受阻，继续其他模块。

## P5-A：Debug 与固件质量

**Files:** `packages/embedded-tools/src/debug/`、`analysis/`、`src/AgentLauncher.Host/Debug/`、`apps/desktop/src/features/{debug,firmware-analysis}/`、`tests/platform/debug/`。

- [ ] DAP/必要 GDB-MI 子 spec 固定 DebugSession、命令/事件、设备锁与符号版本；审查 Cortex-Debug 可移植边界。
- [ ] 实现 launch/attach/stop、pause/continue/step、断点、栈/变量/寄存器/内存/反汇编；写操作批准与只读查询分离。
- [ ] RTT、支持目标上的 SWO/FreeRTOS、HardFault/异常栈符号化；不支持时明确标识，不显示伪造面板数据。
- [ ] map/ELF Flash/RAM 占用与版本变化，接可用堆/栈数据；每项分析关联真实构建产物和来源。
- [ ] 验证探针断连/符号不符/调试服务崩溃/取消/烧录争用，并在两类实际目标完成可支持的调试流程。

**验收:** AP07/AP18。

## P5-D：语言适配与性能优化实验

**Files:** `packages/contracts/src/performance.ts`、`packages/embedded-tools/src/performance/{plans,metrics,compare,evidence}.ts`、`packages/embedded-tools/src/performance/adapters/`、`apps/desktop/src/features/performance/`、`tests/platform/performance/`；复用AP18的ELF/map分析、AP04构建和AP24仪器证据。

**Interfaces:** 专项spec的PerformancePlan与测量/比较结果；基线和候选都引用ArtifactManifest，记录唯一自变量及其他条件摘要。实际改动通过现有patch/批准，不旁路写工程。

- [ ] 先建C/C++目标/编译器能力表与体积基线，Rust/MicroPython独立标注支持状态；不向未知工具链套用GCC参数；冻结计划与正确性前置条件（AP27.01/.04）。
- [ ] 编写来源不同、缺原始样本、计时分辨率不足的采集测试（AP27.02），再写同条件、条件不匹配、回归失败、波动跨阈值的比较测试，断言后几类不能标优化成功（AP27.01/.03）。
- [ ] 实现基线→瓶颈→变更预览→构建/功能回归→重复测量→比较/保留或撤销；UI从指标定位符号/源代码/原始数据，代码变化后原结果标历史。
- [ ] 对LTO、优化等级、section删除给出编译器特定变更；对浮点语义/ABI/FPU/链接布局变化单列影响及审批。功能测试/实时截止时间失败时即使体积减小也不得通过（AP27.04）。
- [ ] 先完成无需硬件的Flash/RAM产物比较，再在授权目标上测量时间/中断/功耗等可用指标；注明测量开销、时钟/缓存/负载条件及不确定度（AP27.02/.03）。没有板卡不得用模拟器墙钟时间证明加速；UI/CLI报告可定位原始数据、重算结论，数值/单位/状态一致（AP27.05）。

**验收:** AP27；工具/设备无法测到的指标保持受阻或明确未支持，不生成建议百分比冒充测量。

## P5-B：知识库、硬件上下文与芯片资料包

**Files:** `packages/knowledge/src/{sources,extract,index,retrieve,citations,packs}/`、`apps/desktop/src/features/knowledge/`、`tests/platform/knowledge/`。

- [ ] 子 spec 定义文档/版本/片段/引用/作用域、摄取任务恢复和索引适配；官方资料索引与板卡自建资料分开。
- [ ] 导入代码/Markdown/文本/PDF/OCR/手册/结构化硬件摘要；进度/取消/逐文件失败重试、去重/增量/删除和权限隔离。
- [ ] 全文+向量检索/过滤/重排，embedding 失效保留全文；查询结果可跳原文件页码/源码行，旧资料更新标引用过期。
- [ ] KiCad 解析与引脚来源核对；EasyEDA/Eagle/BOM/PDF 按支持矩阵逐格式提供样本及错误验证。
- [ ] 按 part/board/revision 管理 datasheet/reference manual/errata/SDK/SVD，在线获取与离线导入、许可/哈希/版本记录，避免混用同 MCU 不同板卡。
- [ ] 完成知识库管理/检索/引用 UI、Agent 工具、项目绑定、备份恢复；用固定芯片问题集人工核对引用正确性、错误 OCR 与跨项目隔离。
- [ ] 增加 llm-wiki 派生层：主题页/实体关系/术语别名/跨文档引用/待核实问题，全部绑定来源版本和定位；支持候选生成、人工审核、冲突并列、撤回及来源变更后的级联失效。首版使用本地结构化存储，不引入独立图数据库，不把无来源模型推断发布为事实。
- [ ] 按总 spec §7.2.1–7.2.3 冻结 Claim/Entity/Derivation schema、时间/冲突/实体消歧语义、CAS 发布与撤权 tombstone 闭包、审核/混合检索行为；补 AP15.07 确定性安全门禁及许可冻结语料质量评估。量化质量阈值由 S09 与冻结评测集一起版本化，门槛未冻结前不报模型质量通过。

**验收:** AP08/AP15/AP23；只实现向量搜索不等于知识库完成。

## E19 后续：VPS 多节点池与集群调度

**依据:** [系统集成 §6.2.1](../specs/2026-12-05-embedded-system-integration.md#621-vps-多节点池的后续集群设计)，复用 E19 Linux executor、HostAuthority、BuildService、TaskRunTree、DependencyPlan 与 OperationJournal。

- [ ] G0：独立登记候选节点身份、host key带外复核、helper摘要、OS/ABI和资源盘点；四台分别形成实测证据，不以控制台配置代替运行态核验。
- [ ] G1：单操作单节点冻结输入/数据外发范围，reservation、受控执行、输出manifest、取消与原operation恢复通过真实节点验收。
- [ ] G2：容量竞争与原子预留、fencing、身份漂移、断连/ACK丢失、helper重启及取消后代进程验证；未知结果保留claim，不重放。
- [ ] G3：仅对可分割、无共享可变输出的纯子任务启用双节点并行，验证缓存内容寻址/隔离、聚合断言及部分失败。
- [ ] G4：节点排空、helper逐台升级/回滚、退役、断电浸泡与恢复水位验证。
- [ ] 验证connector主动出站通道、Host/authority绑定、无云端队列及断线对账；验证任务代码无法读取helper/Host秘密、云metadata、其他run缓存或越权出网。四台无强隔离能力时按信任域隔离并禁止跨项目并发；污染节点cordon、撤权、重建、缓存失效和带外重新纳管闭环通过后才恢复准入。

**限制:** G3前明确呈现为多个独立远程执行器，不能称多节点并行集群；G4前不宣称高可用。当前候选小规格不承诺完整Yocto或模型推理。

## P5-C：提示词、扩展深化与任务分工

**Files:** `packages/prompt-system/src/{templates,compose,versions,evaluate}/`、`packages/workspace-service/src/orchestration/`、`apps/desktop/src/features/{prompts,tasks}/`、`tests/platform/{prompts,orchestration}/`。

- [ ] 内置角色/工程模板、用户编辑/导入/发布/回滚；全局/项目/模型绑定、变量和来源优先级，执行前预览有效提示词/Token。
- [ ] 固定 prompt版本/hash 与本次上下文引用，变更不污染活动会话；缺变量/超预算/冲突有明确错误。
- [ ] 参考 Aider/Pi 等官方开源提示词，按本平台工具/审批/协议适配；用固定任务集评测版本而非简单拼接。
- [ ] 加载 MCP/resources/prompts、skills 与插件提供的受控上下文；引用数据不能提升权限。工具搜索与按需加载可见且可追踪。
- [ ] 开发/审查/测试角色、依赖/接力/检查点；写目录和硬件独占，审查默认只读，冲突不互相覆盖。
- [ ] 验证错误插件/超时、过期任务、角色越权、重复执行、提示词变更回归及恢复，真实模型与夹具分开。

**验收:** AP19/AP21/AP16。

## P5-E：跨项目与长期记忆

**执行包:** S17；[记忆专项](../specs/2026-12-05-agent-platform-memory.md)为字段/API权威，S09提供质量runner，S13提供跨writer恢复。

- [ ] 实现working/session/project/user/shared-collection范围、MemoryRecord候选/确认/版本、来源/硬件适用性；默认隔离，显式共享不授予原文/外发权限（AP28.01/.02/.03）。
- [ ] CAS/幂等/去重与纠错、TTL/stale、反馈绑定原recall和record版本；模型置信不能伪装实测（AP28.04/.05/.06）。
- [ ] 召回固定query/方法/参数/候选清单，先权限过滤，token预算与当前用户要求优先；离线全文降级，发送前重验Egress/删除水位（AP28.07/.08）。
- [ ] durable tombstone与派生内容清理、旧备份合并删除水位，新机无法确认水位时隔离；UI/CLI导入导出与STM32→ESP32实例（AP28.09/.10）。
- [ ] 用固定应召回/禁止召回/无匹配/冲突问题集和可选无记忆对照验证方法更新，保留版本/质量结论；功能不因仅保存一条记忆而判全过。

## P3-C / P5-F：MCU与Linux系统集成

**执行包:** E18 MCU栈、E19 Linux栈、E20系统验证；[系统集成专项](../specs/2026-12-05-embedded-system-integration.md)冻结类型/执行边界。E18/E19可在工程/构建底座后按依赖并行，实板与运行诊断在所需设备服务可用后接入。

- [ ] 建SystemProfile/Graph，裸机、FreeRTOS/ESP-IDF、RT-Thread、Zephyr每类独立识别/配置/真实构建和错误恢复，生成代码走ChangeSet，版本/资源/依赖规则有证据（AP29.01–.08）。
- [ ] 建Linux执行器，Windows工作台连接明确Linux环境；Yocto layers/recipes/MACHINE/DISTRO与Buildroot defconfig/br2-external分别固定输入/缓存/日志/产物，拒绝静默安装/联网（AP29.09/.10）。
- [ ] 目标部署绑定host key/设备/文件或分区/固件/恢复能力，断线未知不重放；启动/RTOS/Linux运行诊断保存boot/符号/时钟来源（AP29.11/.12）。
- [ ] 用多组件/多目标场景验证依赖、资源、故障注入、取消与收尾；UI/CLI系统图和导出引用同一证据，夹具/仿真/实机严格分列（AP29.13/.14）。

完整范围包含上述系统，不将Linux或RT-Thread退回可选。具体板型、内核/SDK/发行版本、安装环境和实际部署目标按支持矩阵登记；安全启动/OTA/量产仍需各自明确方案，不能从镜像部署推断已支持。

## P5-G：知识定期维护与库/语言选型

**执行包:** S18；[维护与选型专项](../specs/2026-12-05-knowledge-maintenance-selection.md)定义KnowledgeRefreshPolicy与LibraryLanguageDecisionPlan。复用S07摄取、S08索引、S09评测和S12依赖计划。

- [ ] 官方资料按来源策略定期检查，持久去重/退避/容量/取消和最近成功时间；休眠补检一次、离线可用、不把失败当无更新（AP23.04）。
- [ ] 新资料版本先隔离校验/质量评测，保留工程pin/历史引用，重要勘误关联工程和记忆；失败回旧完整代（AP23.05）。
- [ ] 用资源/实时性/RTOS/工具链/ABI/许可证约束筛选具体库和语言版本，引用实际文档/API并运行兼容小实例；推荐不隐式安装或修改工程（AP23.06/.07）。

## P3-D / P5-H：文件依赖、上下文与提示词精修

**执行包:** E21与S09，字段/模板分别由[文件专项](../specs/2026-12-05-file-dependency-context.md)和[提示词专项](../specs/2026-12-05-chipdeck-prompt-system.md)拥有。

- [ ] 分类源码/配置/生成/vendor/测试/资料/证据/秘密/未知文件并解释规则，解析有来源且带版本/条件的依赖，复用编译/LSP/SystemGraph，变动后失效（AP30.01–.04）。
- [ ] 构建有预算/权限/选中和排除理由的ContextPack，依赖闭包不足时明确缺项；UI/CLI影响分析和ownership候选接原任务调度，不能绕过单owner（AP30.05/.06）。
- [ ] 接入原创core/embedded/角色模板和manifest，按固定GitHub资料研究机制、保留实际许可；固定问题集测工具行为/证据/完成率/成本与过拒（AP21.05）。
- [ ] S18在线研究子轮次查版本化官方资源/源码与社区交叉证据，research Egress/预算和缓存离线策略可验；对照同模型无研究路径，不能仅用引用数量证明能力提升（AP23.08/.09）。

## P3-E / P5-I：既有四项目分阶段接入

**执行包:** E22，契约见[项目接入专项](../specs/2026-12-05-local-project-integration.md)。工程类型/来源与本地修改先按本轮只读盘点重核，不按目录名推断能力。

- [ ] A只读scan→预览→原子注册引用，验证全新根和已有根；保留原目录与dirty，不执行原脚本。
- [ ] B先交受管host-task分支，再逐个完成BMS主机回放、claude资料/NamiDSH fixture、kkicad出版、STM32 F103与ESP-IDF的当前源实例；缺工具/账号/硬件只阻该分支。
- [ ] C逐候选external-adapter/source-port/knowledge-or-tutorial核许可、输入输出/错误/取消与对照；沿原Build/知识/扩展服务，不复制第二Pi/权限/账本。
- [ ] D跨工程关系/撤权、匿名元数据导出→重新绑定→scan/attach与四工程证据收口；实际读取/构建/仿真/硬件分别登记AP31.01–.06。

上述A/B/C/D分轮推进，每次一个子工程或候选；进入新轮须满足该分支实际依赖，目录可见不算E22全部完成。用户要求的阶段出口与每轮任务上限见[HANDOFF阶段推进](../../AGENT-PLATFORM-HANDOFF.md)，不另建动态状态表。

## P3-F / P5-J：FPGA 与 PLC 分层工程

**执行包:** E23 FPGA与E24 PLC，完整行为和AP32/AP33见[领域专项](../specs/2026-12-05-fpga-plc-engineering.md)。两包无条件前置均为F13/E01/E02/E03/E21；阶段映射不提前解除这些前置，不新增包或将设备设为离线工作的前置。

- [ ] A画像/编辑/依赖与B离线仿真落在P3；B先取得E08共用SimulationService/Host生命周期的实际交接证据，不等待全部MCU引擎。
- [ ] C真实厂商实现/编译与D指定器件/测试控制器闭环落在P5，分别保存工具/许可/目标与原始结果；具备条件的C可与独立离线工作并行，D按E10/共用Debug等实际子能力推进，不等待E12整包。
- [ ] 联合诊断/HIL按E20与所需E10/E13子能力交接；PLC现场条件、前态/retained及人工处理边界独立核验，仿真成功不证明现场安全。AP32/AP33各八项按A–D实际证据收口，缺设备/许可仅阻相应分支。

总spec§1.2–1.4的五项优先特色贯穿原E20及各领域包，复用系统/任务/证据；固件安全生命周期与产测校准保留后续路线，不能扩成另一套生产管理系统。

## P6：全功能映射、迁移和发行

E23/E24的实际支持矩阵纳入最终门禁，不把领域开发延至发行阶段才开始，也不用MCU或Linux通过代验。

**Files:** `packages/workspace-service/src/migration/`、`apps/desktop/src/features/{migration,settings}/`、`scripts/build-platform.ps1`、`scripts/test-platform.ps1`、`docs/IMPLEMENTATION.md`、`docs/product-completion-20261205.md`。

- [ ] S11 核对Embit工程工具、模型直连、连接诊断和工作区数据的当前AP义务。旧启动器及其工具箱/UI、New API/CCS、模型反代、外部客户端接管与相关运营后台均列为用户移出，记录不导入原因、源值位置及实际排除检查。
- [ ] F12/S11验证Embit编辑器/任务/设置中的当前能力及commandId，覆盖真实指针/键盘/CLI、取消/错误/恢复。旧入口只留历史映射，不能重新激活旧启动器功能；原代码/配置/数据仍保留。现存数据root bridge、owner/claim和精确回滚安全按当前AP验证，不附带旧UI维护要求。
- [ ] 冻结配置迁移预览、源/目标摘要、备份/锁/原子应用、中断恢复/幂等/冲突拒绝/精确撤销，包含项目、模型、skills/MCP/提示词/知识库。
- [ ] 验证隔离实际工作区迁移、工程与模型直连设置生效、范围内生产切换和回滚。留存旧包、配置和证据。
- [ ] 全屏视觉一致性、宽窄/DPI/主题/键盘/真实指针和长任务压力；所有可见操作有实际服务与结果。
- [ ] 按UI商业交互条款复核共享组件全部状态、拖拽/焦点/IME/快捷键、表单/草稿保存失败、撤销边界、滚动锚点和通知；用实际包trace核对本地反馈目标，修复输入丢失、遮挡无效点击、错误对象操作和恢复阻断后才能发布。
- [ ] CLI 同内核所有公开命令、JSON schema/退出码、无界面授权/恢复回归；UI/CLI 操作同一任务无重复副作用。
- [ ] 构建包含自身依赖的独立发行包，记录源码/Pi/工具/配置/固件摘要、第三方许可/SBOM/签名或校验；源码目录不可见、global Pi 不可用仍能运行。
- [ ] 按[GitHub发行专项](../specs/2026-12-05-github-distribution.md)建立公开Release安装器/免安装包及同版[安装指南](../../INSTALL.md)，真实下载并在干净Windows按步骤验证校验、标准账户单一安装会话内的必需依赖部署与一次受限UAC机器服务预置、自动返回原用户上下文继续安装、拒绝授权时无半安装、首启/模型配置、升级/回退、卸载默认保留数据；记录签名实际状态、错误包/坏链接/未来schema和活动任务阻断（S16/AP13.08–.10）。
- [ ] 运行新平台 unit/contract/integration/UI/生产包验证，实际模型、STM32、ESP32和范围内数据迁移证据全部核对；修改复用代码时补相应回归，不把旧UI全门禁列为发行条件。按明确授权更新Embit实际桌面入口。

**验收:** AP10/AP11/AP12/AP13/AP20/AP22，并复核 AP01–AP33 无漏项。未完成项保持明确状态，不以阶段完成代替产品完成。

## 任务关闭规则

每个子任务结束同时交付实现、UI/CLI 行为、失败路径、相应测试及 IMPLEMENTATION 证据。代码步骤采用先行为失败、最小实现、通过后审查；不为文档变更编写镜像测试。只有完整产品验收满足总 spec 才关闭整体目标。

执行者同时使用 [接口契约](../specs/2026-12-05-agent-platform-contracts.md)、[专项spec](../specs/2026-12-05-commands-build-simulation-performance.md)、[UI规范](../specs/2026-12-05-agent-platform-ui.md)和 [205项验收矩阵](../../AGENT-PLATFORM-ACCEPTANCE.md)。若发现实现需要改变跨模块契约，先更新版本/兼容说明、测试和所有调用方计划，不能在一个模块内部悄悄改变字段或完成语义。

## 复审补充的阶段任务

具体条款见 [16项复审](../../AGENT-PLATFORM-REVIEW.md)，纳入既有任务的行为实现及测试：

| 阶段 | 必须新增的验证 |
|---|---|
| F01 / P0 | 仓库/输入基线、现存数据权威与范围矩阵，逐行标scopeClass；记录旧启动器、New API/CCS和反代退出，Embit直连与工作区数据安全按AP10.06继续验收 |
| P0/P1 | 操作账本原子点/未知副作用、事件连续订阅、文档/设备/索引身份和撤权结构（AP02.05/06等） |
| P2 | 并发预算预留、可信插件模型、即时撤权与实际取消（AP09.05、AP19.05/06） |
| P3 | dirty buffers/Agent/CLI/构建一致性与三方冲突（AP03.04） |
| P4 | lease fencing/多资源、DUT拓扑、睡眠恢复、测量误差区间（AP05.05/06、AP13.04、AP24.05） |
| P5 | read-clear/FIFO安全读取、索引代际、会话/摘要资料撤权（AP07.05、AP15.05/06） |
| P6 | Embit工作区按 CutoverPlan 切换、保全切换后新增数据并回滚、验证更新来源（AP13.03、AP13.05、AP09.05、AP20.04）。AP10.03、AP10.05 用于核对外部客户端接管、网关切换与模型反代已退出。 |

每项实现后更新对应AP子项，不将“补了文档”标为软件测试通过。

## 第二轮交接复审：新增13项的执行归属

依据[复审问题17–29](../../AGENT-PLATFORM-REVIEW.md)、[数据生命周期](../specs/2026-12-05-agent-platform-data-lifecycle.md)、[工程生命周期](../specs/2026-12-05-agent-platform-project-lifecycle.md)及公共契约§16。以下均为已有模块的必要实现，不能移到不影响完成的可选清单。代码步骤执行前先为列出的具体断言建立失败用例，再实现并保留实际结果；文档存在不算通过。

| 阶段/文件归属（拟新增） | 执行步骤与必须交付的行为 | 验收 |
|---|---|---|
| P0/P1 `packages/workspace-service/src/lifecycle/owner.ts`、`src/AgentLauncher.Host/Authority/`、`tests/platform/host/owner.test.ts` | GUI/CLI并发冷启动→规范根锁/owner握手→仅一后台；双版本/别名/PID复用/崩溃注入验证未知不接管 | AP02.07 |
| P1/P2 `packages/contracts/src/context.ts`、`packages/agent-runtime/src/context/`、`packages/workspace-service/src/content/`、`tests/platform/runtime/context.test.ts` | 附件封存/消息快照→模型能力/容量/工具配对验证→真实SDK适配；切小模型/压缩失败/换附件hash拒绝错误发送 | AP02.08 |
| P1/P2/P5 `packages/contracts/src/egress.ts`、`packages/workspace-service/src/policies/egress.ts`、model-router及knowledge发送入口、`tests/platform/egress/` | 固定purpose/目的地/源范围；所有受控外发路径派发前核对，local-only 需实际本地执行证据；拒绝用本地接收器证明零发送 | AP09.06 |
| P1/P6 `packages/workspace-service/src/backup/`、各writer checkpoint适配、`tests/platform/backup/` | 建一致快照→缺块/中断拒绝发布→隔离新根恢复→新generation/旧权限不复活→跨账户凭据重新绑定；演练后记录真实可恢复范围 | AP13.05 |
| P1/P4/P6 `packages/workspace-service/src/storage/`、Host停止控制、`tests/platform/storage/` | 并发空间预算/证据pin/GC；强制写满而非仅模拟剩余值，验证取消无需等日志写成功、未知回执保留及不误删依赖 | AP13.06 |
| P0/P6 打包脚本、`apps/desktop/src/features/onboarding/`、`tests/platform/package/clean-start/` | 新产品自包含依赖策略与实际包核对→标准账户单一setup/bootstrap流程→可见UAC及受限helper预置→自动返回用户上下文完成安装；拒绝授权无半安装→无模型/工具局部降级→不可写根诊断；旧.NET项目不改框架 | AP13.07 |
| P3 `packages/workspace-service/src/documents/changesets.ts`、`tests/platform/documents/changesets.test.ts` | 批准子集→暂存/校验→逐项提交/回执→平台读/构建屏障→部分失败恢复；第二文件写失败/每步崩溃/外部编辑拒绝盲回滚 | AP03.05 |
| P3 `packages/workspace-service/src/documents/encoding.ts`、`tests/platform/documents/encoding.test.ts` | 共用字节编解码/文档元数据/转换预览；GBK/UTF-16/BOM/CRLF/no-final-newline逐样本不改保存和局部修改对照 | AP03.06 |
| P3 `packages/workspace-service/src/projects/rebind.ts`、`tests/platform/projects/rebind.test.ts` | 丢根只读历史→核对候选新根→显式rebind→root revision及缓存/授权失效；旧路径被复用/活跃任务不能错写 | AP01.04 |
| P3 构建输入快照与`tests/platform/build/input-proof.test.ts` | 封存快照实际构建；live-worktree A→B→A及监测缺口产生unknown，自动烧录/性能链路拒绝未证明输入 | AP04.07 |
| P3-B 仿真协调器与`tests/platform/simulation/generation.test.ts` | reset与注入单序列协调→代际拦旧命令；快照包含一致外设/时钟/队列，CPU暂停不能伪装全模型屏障 | AP26.06 |
| P5-D 性能plan/iterations与`tests/platform/performance/frozen-inputs.test.ts` | 解析sourceRef/门禁/夹具/方法为不可变引用→每轮冻结→构建产物绑定；移动branch/修改同ID规则应使旧plan失效 | AP27.06 |
| P4/P5-D 性能run协调器与`tests/platform/performance/measurement-order.test.ts` | 固件核对→采集armed回执→workload→trigger/采集→收尾；旧固件/旧capture/复位/armed迟到拒绝有效结论，真实硬件和夹具分开 | AP27.07 |

P0/P1先定义全部必要身份与schema，不意味着所有后续能力已交付。各阶段闭合对应UI、CLI/Agent入口、失败路径和实际实例；硬件/商业工具/账号缺失的用例维持受阻并继续独立模块。

## 多遍复审后的执行校正

以下细化现有AP，不新增模块或验收编号；以[复审问题30–36](../../AGENT-PLATFORM-REVIEW.md)记录的反例建立行为用例。

- [ ] P0/P1 operations/contracts：intentDigest与requestDigest分层，先身份/结果读取授权查原账本；权限/凭据/revision变更后重发原请求仍返回原记录，未派发动作继续检查当前权利（AP02.05、AP19.06）。
- [ ] P0/P1 sessions/events/UI/CLI：ConnectionState独立；同水位快照/分页包含当前操作、待批准与终态回执，操作settled与会话state分开。断开一个客户端、游标过期再恢复且无重复执行（AP02.06、AP12.04、AP22.02）。
- [ ] P0/P1 Host Authority/owner/storage：固定跨根仲裁身份与存储域；F06交付受限机器协调helper及身份/恢复契约，直接构建隔离验证，不等待F13/S12/S16；F13将helper与全部必需运行依赖封入产品闭包，S16通过同一setup/bootstrap流程和可见UAC验证完整安装。应用未安装服务前不得执行；拒绝授权不留半安装。双根/受支持SID核对同DUT/工程和同卷预留，无法核对占用不接管；不同根不导入旧执行权。产品默认4个活动子Agent，其余排队；并发可配置，支持上限须有验证证据，100仅为后续压力候选、不作为首发门禁。旧启动器16实例约束不再适用，也不换算为新平台固定runtime进程上限，准入按当前资源与任务契约（AP02.07、AP05.05、AP13.06）。
- [ ] P3 changesets/recovery：replace后回执前崩溃为逐项unknown；核对用户后续编辑、显式retained、最终清单/resolution持久后解屏障，再构建实际最终版本（AP03.05）。
- [ ] P0先记录输入保护兼容试验方案；P3 build/input-proof须交付Windows CMake与ESP-IDF生成头→封存→消费的认证成功正例，以及真实输入ABA/保护失败降级反例。未实现保护不能只用拒绝全部构建的测试结案（AP04.06/.07）。
- [ ] P3-B simulation控制与快照：reset未知/旧revision仍能停止原claim；旧停止不影响恢复新claim。paused t=1、scheduled t=2可快照且可取消屏障；恢复paused、显式resume仅应用一次刺激（AP26.04/.05/.06、AP25.03）。
