# Agent 平台开源参考记录

## 内置嵌入式提示词选编（2026-12-09）

本轮通过GitHub公开API及固定提交raw读取；GitHub连接器返回Bad credentials，web检索无可用结果。元数据、commit/tree、实际阅读正文和许可原件保存在`artifacts/spec-builtin-sources-20261209/`。以下星数为2026-12-09查询时的仓库级观察值，不是单技能使用量或效果证据；不宣称穷尽全部候选。源选择落实[提示词专项§13.0](2026-12-05-chipdeck-prompt-system.md#130-官方与高星来源的嵌入式内容选编2026-12-09)，没有复制上游正文到产品资产或执行安装脚本。

| 来源/分类 | 固定提交、实际文件与星数 | 本轮结论与适配要求 |
|---|---|---|
| `github/awesome-copilot`；GitHub官方组织托管的社区贡献合集，不是芯片厂商认证 | `a79765242d31b158ce279f11a88f7eb155a52aea`；已读`agents/expert-embedded-c-engineer.agent.md`及根MIT LICENSE；41,969 stars | 可选编嵌入式C上下文、现有构建约束和防御性审查方法；映射code-review/build-diagnose。移除固定Claude模型/Copilot工具，按项目标准处理C99/MISRA和AUTOSAR语境，不普遍要求DTC/DEM、不声称合规认证；实际标准条款须可核对。派生文本保留GitHub版权/MIT通知 |
| `VoltAgent/awesome-claude-code-subagents`；高星社区 | `ed74d115b7fb7026a22a4f816a8e3250f425e3b4`；已读`categories/07-specialized-domains/embedded-systems.md`及根MIT LICENSE；27,047 stars | 可选编ISR/RTOS、资源与观测分类，映射工程画像、审查和设备诊断。移除sonnet、Bash/context manager与自动协作假设；其固定中断延迟目标、示例RAM/功耗、完成/部署承诺均不得当实际证据。派生文本保留2025 VoltAgent版权/MIT通知 |
| `espressif/skills`；厂商官方 | `ab44d6e1e34260b16de228aea1aa24169cbae53b`；已读README与完整tree，API声明Apache-2.0，README给相同许可说明；91 stars | 此提交的skills目录只有`.gitkeep`，没有SKILL.md。列为官方待跟踪源，不能声称已内置乐鑫官方技能；未来出现正文后重新审阅文件、根LICENSE/NOTICE、许可覆盖和目标版本再准入，不执行README的全量安装命令 |
| `LeoKemp223/embed-ai-tool`；嵌入式社区发现候选 | `9218f231324f3b21ec485911370d49f1da358c9c`；API/tree查看到build、RTOS、memory等SKILL路径；1,113 stars；API license=null，树中未发现名含LICENSE的文件 | 只作发现记录，未逐项阅读正文、未确认再分发许可。暂不纳入随包候选；不能以README描述的跨平台/硬件能力当验证。获得明确许可并完成逐项适配后重新评审 |

上表中已选择的两个社区技能来源仍需S06交新版本来源清单/适配Diff，S09以固定真实工程和反例作效果对照，S16交本机包验收。官方ESP-IDF/STM32/Zephyr等技术资料沿原S07/S08/S18版本化引用；自行据此编写的内容标原创且引用资料，不冒充官方发布技能。历史参考条目及旧固定提交保留，不因本轮星数刷新改写原研究证据。

### 2026-12-14 Poteto 编程方法来源

| 来源/分类 | 固定提交、实际文件与许可 | 本项目采用与排除 |
|---|---|---|
| [cursor/plugins 的 `pstack`](https://github.com/cursor/plugins/tree/0a7e681e52d45436846fd182ca728e7d5b5f7435/pstack)；Cursor公开插件仓库中的社区插件，方法作者Lauren Tan，不表示Cursor为该个人风格背书 | 固定提交`0a7e681e52d45436846fd182ca728e7d5b5f7435`；已读取`pstack/skills/poteto-mode/SKILL.md`，SHA-256 `7aa026dc1fad7db0ea1ff39171e6b768ee99d03a7f46d0b9cd38973511251d81`；`pstack/README.md`，SHA-256 `d748ce1975d7055beb10d8c50af9801cd7c5867c94b597b51cce6650ef7fe688`；`pstack/LICENSE`为MIT，版权`Copyright (c) 2026 Lauren Tan`。LICENSE原文已核读并保留第三方通知。 | 仅吸收最小完整改动、先辨识数据形状/不变量、针对反复失败验证根因、按可验证切片推进、按真实产物核验并如实报告。改写为ChipDeck原创中文方法资产`chipdeck.poteto-method`，固定版本、正文hash和适配diff进入技能manifest。**不复制或逐段翻译24条原则。**排除Cursor命令/插件、模型和工具绑定、强制subagent派发、自动执行/权限提升、PR/部署流程及上游超出本项目范围的规则。只显式选择，不默认或持久自动注入；授权与执行仍由本项目Host/ExecutionPolicy决定。模型效果、跨会话生命周期和发行验收只按实际运行证据记录。 |

该方法资产是可选工程建议，不是厂商官方技能或平台安全策略。其引用仅用于来源归属、许可证与适配差异追踪；方法条目不能授予访问用户文件、VPS、设备、凭据、网络、构建器或子Agent的权限。

## 既有架构与功能参考

核对日期：2026-12-06。用于架构/功能研究；未在本轮复制这些项目的实现或安装其依赖。来源范围、固定提交和实际阅读文件均按各条记录；公开产品文档按访问日期记录。

| 项目 | 固定源码参考 | 核对内容/许可 | 用于本项目 |
|---|---|---|---|
| [Pi](https://github.com/earendil-works/pi/tree/fb0fe823539f6d04850f6e34748c01f01f212e1f) | v1.7.0 / `fb0fe823539f6d04850f6e34748c01f01f212e1f` | tag、root/package scripts、coding-agent 1.7.0 package；本机对应 SDK/docs/d.ts；MIT | 源码派生底座、ai/agent/session；直接 SDK 构建自有入口 |
| [ZCode](https://github.com/zai-org/ZCode/tree/a4b4445141eb7d3b3e99eada9292775383bfc44e) | `a4b4445141eb7d3b3e99eada9292775383bfc44e` | 前轮已读 DESIGN/WorkspaceShellLayout/ProjectTaskRows 等；本轮复核 LICENSE Apache-2.0 | 独立面板、项目/会话导航、布局状态；自有 UI/品牌 |
| [ESP-IDF VS Code extension](https://github.com/espressif/vscode-esp-idf-extension/tree/941fa8d086ec57046c7c53a50a84ab5ac2998a83) | `941fa8d086ec57046c7c53a50a84ab5ac2998a83` | README、src/extension.ts；Apache-2.0 | SDK 环境、目标/串口、build/flash/monitor/debug 工作流与错误处理入口 |
| [Cortex-Debug](https://github.com/Marus/cortex-debug/tree/c76f94f7ada1996093e71d6e3cfd657e36ce6b18) | `c76f94f7ada1996093e71d6e3cfd657e36ce6b18` | README、src/gdb.ts；GitHub 元数据 MIT | GDB/MI、debug adapter、OpenOCD/探针与 RTT/调试状态；不假定 VS Code 扩展可直接装进 Electron |
| [PlatformIO Core](https://github.com/platformio/platformio-core/tree/d8c21353ee2eccae6ecb5a3a95f8e75612e8887a) | `d8c21353ee2eccae6ecb5a3a95f8e75612e8887a` | README.rst、platformio/run/processor.py；Apache-2.0 | 多环境构建/目标/上传与配置；其自动安装依赖行为不默认照搬 |
| [CLIProxyAPI](https://github.com/router-for-me/CLIProxyAPI/tree/720de54a1f26acd9dc50b08ae7132ba5ba2fbc80) | `720de54a1f26acd9dc50b08ae7132ba5ba2fbc80` | README 功能说明、固定 SHA config.example.yaml、LICENSE MIT | 历史反代调研，2026-12-06 退出Embit交付 |

Pi main 另观测到 `800bd82733d8ef7bbface0d9dc687b9bb857af19`，不作为派生基线；使用固定发布版本避免混入未发布 API。其源码 import/构建/生产包仍需 P0 实测，当前只有文档和源文件核对。

CLIProxyAPI 固定版本记录保留作历史追溯。旧版平铺配置与参考版本的 server/management/access 分组不同。

架构文档依据还包括 [Pi SDK](https://github.com/earendil-works/pi/blob/fb0fe823539f6d04850f6e34748c01f01f212e1f/packages/coding-agent/docs/sdk.md)、[Pi security](https://github.com/earendil-works/pi/blob/fb0fe823539f6d04850f6e34748c01f01f212e1f/packages/coding-agent/docs/security.md) 和 [Electron security](https://www.electronjs.org/docs/latest/tutorial/security)。已通过 Context7 查询 SDK 边界、Electron contextIsolation/preload/sender 验证和 CLIProxyAPI 认证/工具能力；真正依赖版本在实现时固定。

MCP 协议、编辑器/LSP、知识库解析/OCR/向量实现进入各子 spec 前继续核对官方版本与许可证；这里不把未检视的第三方库列成已批准依赖。复制实现/资源前核对对应文件及第三方声明，保留出处/许可；本记录不是逐文件许可审计。

<a id="betterspice-reference"></a>

## BetterSPICE：工程交互、硬件解析与对照验证

2026-12-06按用户要求纳入设计参考。固定来源为 `arwidcool/BetterSPICE`，提交 `0d925e03e9d02bd9a162702235cc1a372f7718a6`；公开仓库浅克隆并核对HEAD。实际读取README、CODEBASE、LICENSE、`docs/MCU_PERIPHERALS.md`、`docs/AGENT_API.md`、`crates/bs-import/README.md`、`ui/src/panels/scope/README.md`及`ui/src/agent/bridge.ts`、`crates/bs-cli/src/hub.rs`、`crates/bs-engine/src/devices/ext/mcu.rs`、`crates/bs-verify/src/lib.rs`相关源码段。未安装依赖、运行应用/测试或复制实现；上游精度、性能和测试数量均不是Embit验收证据。

| 参考机制与固定源码路径 | 本项目采用方式 | 任务与验收边界 |
|---|---|---|
| `ui/src/agent/bridge.ts`：Agent与用户共用编辑操作，带作者、变更事件和接管状态 | 经原CommandRegistry/ChangeSet/Journal执行；界面展示同一工程对象的权威结果、作者和操作来源，切窗或接管不能改写在途操作状态 | F11/F12、E02；沿原UI选择版本与撤权/取消契约，不能复制renderer直接承担执行权威的结构 |
| `crates/bs-import`：格式reader→中间表示→网络/器件映射→导入报告 | E17按原HardwareContext归一化，保留原对象、sheet作用域、symbol/footprint pin和逐字段来源；未知器件/缺页/不确定连接输出partial/unknown与诊断 | E17/AP08.01–.03；借鉴数据分层，不新增已支持格式或承诺电路编辑器；不能把仿真器件替换结果当原始电路事实 |
| `crates/bs-verify/src/lib.rs`：参考引擎对照、信号/容差及已知差异 | 在原验证计划冻结参考版本、输入、单位、时间域、比较方法/容差；保留原始结果、缺项及差异。变更容差或参考需新计划，不能覆盖原失败 | E08/E09、E13/E16按实际能力；对照未运行、信号缺失、时间域不匹配不算通过；与另一软件一致不等于实板正确 |
| `ui/src/panels/scope`：波形/诊断/活动联动与候选探测信号 | F12/E13沿原面板与SelectionContext提供有依据的信号建议和对象定位；显示单位、时间域、来源与数据缺口 | 展示降采样不改变验收数据；建议选信号不自动连接仪器或产生输出；不以其演示帧率作为本项目性能承诺 |

**能力边界：**该版本MCU为自定义小语言或Rhai控制程序驱动的引脚/外设行为模型，不据此声明能运行STM32/ESP32原始ELF、验证寄存器兼容、RTOS或实板时序。Embit现有固件仿真路线继续按专项§4的精确引擎/模型/产物矩阵；BetterSPICE电路仿真仅作为后续适配候选，未登记生产adapter或默认可执行入口，不占用当前F06交付顺序。

**复用边界：**根LICENSE为AGPLv3加Commons Clause，并含署名/修改标记条款及销售限制；厂商模型库另受各自条款约束。当前采用方式为设计研究与独立实现，不将其归为宽松许可依赖。源码移植、随包分发、付费服务或外部工具集成均须按具体文件/依赖/资源与分发方式重新核对；进程分离本身不构成许可已解决的证据。未核清前不得复制源码、模型库、图标或示例资源到产品。

**落地检查：**UI按[UI专项§11.1](2026-12-05-agent-platform-ui.md#111-betterspice参考的工程交互)验证接管/迟到结果/来源；仿真按[专项§4.1.1](2026-12-05-commands-build-simulation-performance.md#411-betterspice参考与验证边界)核验对照方法；硬件解析进入E17原formats/provenance/malformed套件。以上是现有任务的设计补充，不新增AP组、任务包或平行执行服务，也不标记任何功能已实现。

<a id="engineering-reference-candidates"></a>

## 工程工具候选补充：测试、调试、设备与追踪

2026-12-06按用户追问继续筛选GitHub参考。以下均通过公开`git ls-remote HEAD`固定提交，再读取对应提交的README与根LICENSE/COPYING；pytest-embedded另读core、idf、serial三个包各自LICENSE。仅作功能/许可初筛，未深入审查实现、安装运行、连接设备或验证Windows发行包；固定HEAD是研究快照，不等于选定生产版本。链接均为上游官方项目，未依据stars或上游测试数字宣称质量已获本项目验证。

| 项目与固定提交 | 实际核对与许可 | 推荐用途及对应任务 | 采用方式与边界 |
|---|---|---|---|
| [pytest-embedded](https://github.com/espressif/pytest-embedded/tree/6ed0ab38bc609e23e1536bf3ce3c4d6b06fe4516)；`6ed0ab38bc609e23e1536bf3ce3c4d6b06fe4516` | README、根LICENSE及`pytest-embedded/LICENSE`、`pytest-embedded-idf/LICENSE`、`pytest-embedded-serial/LICENSE`；三个已查包MIT，示例按根声明CC0，其余包须各查 | 优先：借鉴DUT/串口断言、服务组合和真实设备/QEMU测试的组织，供E14/E20板上规则与系统验证；模拟分支关联E08 | 可评估固定包外部测试runner；README中esp会自动检测目标/端口、idf/arduino会自动烧录，不能原样套用到已冻结DUT/Artifact。原Host/DeviceLease/Journal负责副作用；仅匹配日志不能代替本次固件、boot/run身份或必需断言 |
| [pyOCD](https://github.com/pyocd/pyOCD/tree/0ce0fbd201010d617d7a4e3582c39b8e8561e33d)；`0ce0fbd201010d617d7a4e3582c39b8e8561e33d` | README、LICENSE Apache-2.0；声明Cortex-M调试/烧录、GDB、RTT/SWO、CLI/Python API与Windows等平台 | 优先：E11/E12调试/烧录adapter候选，借鉴探针/目标能力划分与失败诊断 | 优先固定CLI/GDB边界；逐probe/MCU/DFP/工具版本实测，不能以“支持Cortex-M”推定全系列。Pack管理正转向CMSIS工具，实施时核实际版本；DFP、flash算法、用户脚本和依赖另审权限/许可，不自动下载/执行 |
| [labgrid](https://github.com/labgrid-project/labgrid/tree/991408a7ea3f38f658ab75bc525675753123292e)；`991408a7ea3f38f658ab75bc525675753123292e` | README.rst、LICENSE LGPL-2.1-or-later；板卡控制库及client/exporter/coordinator，含串口/SSH、电源复位与pytest结合 | 优先设计研究：E10/E19/E20的远端测试台、资源分组和设备生命周期；它本身不作为完整测试框架 | 先借鉴资源/driver/策略分层，未来远端adapter仍从原Host/设备租约进入；不引入第二授权或占用权威。电源/复位/USB控制各按副作用核准；本轮未验证原生Windows部署或远端故障恢复，不因此安装服务 |
| [Perfetto](https://github.com/google/perfetto/tree/f9dfad99f209b3669f56eb4b4e57140b69b9ca8b)；`f9dfad99f209b3669f56eb4b4e57140b69b9ca8b` | README、LICENSE Apache-2.0；trace记录/可视化/SQL分析，README区分Android/Linux系统采集与Windows/macOS SDK/UI/Trace Processor | 优先：F12/E15/E16/E20的耗时追踪、任务时间线和性能诊断；先评估本地trace导出/查询 | 可评估Trace Processor或格式互通，保留原Artifact与查询方法/版本/时间域；UI支持Windows不等于所有系统采集器支持Windows，主机耗时不等于MCU周期。未核跨目标时钟关系不能生成精确因果结论；不默认上传trace或替换主UI |
| [PulseView](https://github.com/sigrokproject/pulseview/tree/af02198741b4e57c9f9b796bd5e6c0f2ae9f2f2b)；`af02198741b4e57c9f9b796bd5e6c0f2ae9f2f2b` | README、COPYING；Qt的逻辑分析仪/示波器/MSO界面，整体GPL-3.0-or-later，README另列图标/资源许可 | 后续：F12/E13波形轨道、采集/解码交互与设备支持的参考；补充此前未固定来源的候选 | 首选交互研究；外部sigrok工具、libsigrok/libsigrokdecode与驱动需分别固定源码、许可及设备实例，不能把PulseView根许可视作整个生态审计。Qt实现/资源不直接搬入React，不能声称已接入协议解码 |
| [SBY](https://github.com/YosysHQ/sby/tree/b21f778333efc1e7c33fe22b56d43f87e4f759d4)；`b21f778333efc1e7c33fe22b56d43f87e4f759d4` | README、COPYING ISC；Yosys形式验证流程的前端driver，solver/其他组件有各自许可 | 后续研究候选：E23的属性/断言及可追溯验证方法；形式验证不是本次新增必交付项 | 需要具体HDL/属性/工具链再定范围，保留假设、证明边界、反例与未覆盖项；SBY本体宽松许可不证明整个solver/parser闭包可分发。README区分商业Tabby与OSS能力，不承诺全部SystemVerilog/VHDL支持，形式证明不替代实现时序或实板验证 |

建议研究顺序：pytest-embedded与pyOCD先围绕一个已有ESP-IDF/STM32实例评估可调用边界；labgrid先用于设备/远端资源设计对照；Perfetto先评估本地trace与原证据关联；PulseView与SBY在相应测量/FPGA任务就绪后展开。全部是原F/S/E包的候选输入，不新增任务包、默认依赖或自动安装，不改变当前F06执行顺序。下一轮真正接入前补齐逐文件/包/资源许可、固定发行版、Windows及实际目标正常/失败/取消证据，再决定外部调用、组件复用或仅设计参考；不以宽松根许可代替这些验证。

## 扩展、知识库和提示词补充

以下也在本轮通过 git ls-remote 固定 HEAD，再读取对应 SHA 的文件。读取到的文本作为研究数据，不是本任务或本产品可以自动执行的指令。

| 项目 | 固定参考 SHA | 已读/许可 | 采用方式与限制 |
|---|---|---|---|
| [MCP TypeScript SDK](https://github.com/modelcontextprotocol/typescript-sdk/tree/5ee54ee30ddc00a914a3d981880f87fdce0e6246) | `5ee54ee30ddc00a914a3d981880f87fdce0e6246` | README/根 LICENSE；许可正从 MIT 向 Apache-2.0 迁移，部分文档 CC-BY-4.0、未同意重许可的贡献保留 MIT | 官方 client SDK 优先于自写 MCP；当前 README 的 v2/stable/spec 2026-07-28 与旧 v1 分开，依赖选择须按固定包/文件核对 |
| [AnythingLLM](https://github.com/Mintplex-Labs/anything-llm/tree/b01447009150507ae0cfd1304e3492fcaf2a92d8) | `b01447009150507ae0cfd1304e3492fcaf2a92d8` | README/LICENSE、server/models/workspace.js；MIT | 文档摄取、工作区检索、引用/提示词历史；按组件适配，不移植整套用户/服务数据库 |
| [OpenCode](https://github.com/anomalyco/opencode/tree/2909c664d613ac96376d6712e7ecae053e96129e) | `2909c664d613ac96376d6712e7ecae053e96129e` | README/LICENSE；MIT | plan/build 角色与产品架构参考；历史 system.ts 路径返回404，未核实当前提示词源码，不宣称可直接移植该文件 |
| [Aider](https://github.com/Aider-AI/aider/tree/5dc9490bb35f9729ef2c95d00a19ccd30c26339c) | `5dc9490bb35f9729ef2c95d00a19ccd30c26339c` | LICENSE.txt、aider/coders/base_prompts.py；Apache-2.0 | 代码修改范围、编辑协议和上下文提示；必须与自己的 patch 工具配套，不复制其 Git/文件授权假设 |
| [Cline](https://github.com/cline/cline/tree/fa6a3452b84b64cf6b04c59aebdb42f1386c540a) | `fa6a3452b84b64cf6b04c59aebdb42f1386c540a` | README/LICENSE；Apache-2.0 | shared engine/SDK、CLI/desktop/IDE、checkpoint 和工具交互；提示词模块路径在子任务中再定位，尚未逐模板审阅 |
| [OpenHands](https://github.com/OpenHands/OpenHands/tree/4788dd6fe6d58d6964a4f1c065f65113ef96f59b) | `4788dd6fe6d58d6964a4f1c065f65113ef96f59b` | README/LICENSE；MIT | 当前 README 为 Agent Canvas 控制中心，不能按旧 codeact_agent 路径推断提示词可移植；任务/Agent 接力架构可参考 |
| [Fabric](https://github.com/danielmiessler/fabric/tree/40ec292e4a36985d88a1cda6053a7ae57a3d12fb) | `40ec292e4a36985d88a1cda6053a7ae57a3d12fb` | LICENSE、data/patterns/create_coding_project/system.md；MIT | 模块化分析/总结 patterns，可整理成可选模板；不是完整编程 Agent 内核提示词，部分修辞/格式须按实际评测筛选 |
| [promptfoo](https://github.com/promptfoo/promptfoo/tree/8d906a92366bec2f7ce09c4500718e858a196835) | `8d906a92366bec2f7ce09c4500718e858a196835` | README/LICENSE；MIT | 提示词/provider/断言/回归评测；是评测工具，不是高质量 system prompt 的自动保证 |

适配顺序建议：Pi 实际资源/工具契约 → Aider 的编辑与范围约束 → Cline 的工具/检查点工作流研究 → Fabric 可选模板；promptfoo 用于对照版本与任务通过率。OpenHands/OpenCode 深层 prompt 路径尚未确认，不能写成已读源码。评价标准为任务正确率、工具行为、引用可靠性、可恢复性及成本，而非 stars 或提示词长度。

测量方向候选 sigrok/PulseView、SCPI/VISA 尚未在本轮逐源码/驱动审核；P4-C 在确定用户仪器后核对固定版本、协议和许可，再决定独立工具调用或代码移植。大型 SDK/设备驱动/厂商资料的再分发不从参考项目根 LICENSE 推定。

## 历史调研：Magpie 跨 Agent 模型反代

2026-12-05 通过 Context7 与公开 GitHub 固定提交核对。2026-12-06 用户移出跨 Agent 模型反代。以下固定 SHA 和实际读取范围保留作历史证据，见[独立研究记录](../../research/magpie-bridge-reference.md)。

| 来源 | 固定内容与许可 | 借鉴及不可直接移植的部分 |
|---|---|---|
| [yetone/magpie](https://github.com/yetone/magpie/tree/d71fd6055c8dba639b7310c95191026b863c5019) | `d71fd6055c8dba639b7310c95191026b863c5019`；实际读README、根MIT LICENSE、go.mod及provider discovery/import/撤销、agent wiring、gateway IR/tool IDs/fallback/Claude subscription/CORS和remote_self相关源码段。核心Go1.26.8/Wails，插件README称Bun运行 | 借鉴四协议IR、provider/客户端分离、账号健康与来源证据、原配置恢复。默认发现会读取现有登录，fallback门槛是尚未回给caller而非未发上游，loopback部分调用免key，故不能原样搬成Embit默认行为。Claude桥驱动真实CLI+MCP停驻turn，须标agent-runtime而非纯API；保留TS+C#/Pi和既有Host/Journal/Egress |
| [magpie-community/plugins](https://github.com/magpie-community/plugins/tree/c648f641720e910bcb8a0691757c58d708ba20e2) | `c648f641720e910bcb8a0691757c58d708ba20e2`；实际读根README/MIT LICENSE、ZCode0.1.78与WorkBuddy0.2.54 package.json（MIT），以及Copilot独立MIT LICENSE；未审完全体插件实现/依赖 | 每来源认证、目录、额度、协议adapter可逐项研究；README本身列HTTP/ACP/TUI等不同语义，不能宣称全部兼容。ZCode等含签到/领取权益，按用户范围排除；根MIT不等于厂商服务授权或所有附带资源许可。Antigravity条目已提示新用户撤回，不能不核实际状态照搬支持表 |

研究中的 28 个文件摘要保留在 `artifacts/magpie-reference-20261205/source-manifest.json`，原任务及架构见[模型桥历史设计](2026-12-05-agent-model-bridge.md)。

## 编译与仿真补充

对应[统一命令、编译、仿真与性能子 spec](2026-12-05-commands-build-simulation-performance.md)。本轮只读取官方文档/源文件，未安装、运行模拟器或编译器，未连接板卡。以下SHA固定研究输入，不等于已选定或验证的产品运行版本；发行包/许可证/依赖及Windows兼容性由实施任务单独验证。

| 项目/资料 | 固定参考与已读内容 | 可据此设计的能力 | 必须保留的限制 |
|---|---|---|---|
| [Renode](https://github.com/renode/renode/tree/9832d72f5361fc90201660cee3af2d7450db2836) | `9832d72f5361fc90201660cee3af2d7450db2836`；README、`scripts/single-node/stm32f4_discovery.resc`、`platforms/boards/stm32f4_discovery-kit.repl`、`platforms/cpus/stm32f4.repl`；Context7官方文档GDB/测试/虚拟时间 | Windows ZIP/installer、指定STM32F4模型、GDB、Robot测试与虚拟时间控制；模型包含若干GPIO/UART/SPI/I²C/DMA/timer | README要求.NET>=10；新Host已选择.NET10 LTS，但Renode独立运行时与再分发闭包仍须按实际版本验证；模型存在不代表外设/寄存器全覆盖。样例会下载ELF及使用随机unique ID，测试改用本地固定Artifact与可控身份。脚本/C#扩展可执行代码；本轮未作逐文件许可证和再分发审计 |
| [Espressif QEMU矩阵](https://github.com/espressif/esp-toolchain-docs/blob/cdee381dce7b88b5207ec48c72984ca31d495dd3/qemu/README.md) | 工具链文档 `cdee381dce7b88b5207ec48c72984ca31d495dd3`；`qemu/README.md`与`qemu/esp32s3/README.md` | 明确ESP32、ESP32-S3、ESP32-C3矩阵，部分UART/flash/MMU/eFuse/timer/crypto；目标差异必须保留 | 三者矩阵缺I²C、通用SPI、I²S、Wi-Fi/蓝牙、USB、RMT、GPIO matrix/IOMUX、ULP。虚拟OpenCores Ethernet和RGB framebuffer不是物理芯片同名能力。S3说明不支持Secure Boot，与一般IDF指南存在差异，按具体版本标未验证 |
| [ESP-IDF QEMU指南](https://github.com/espressif/esp-idf/blob/master/docs/en/api-guides/tools/qemu.rst) | 官方master文档与Context7 `/espressif/esp-idf`；此路径未固定提交，仅用于发现命令和安装平台，实施前需锁版本 | 指南列Windows x64预构建；`idf.py qemu monitor`、`idf.py qemu gdb`、`idf.py qemu --gdb monitor`及另端`idf.py gdb` | flash image需匹配bootloader/分区/app偏移和flash大小；`qemu_flash.bin`、`qemu_efuse.bin`应每run独立副本；TCP esptool不能靠RTS复位QEMU。`esp-develop`常重写，不跟浮动分支发行 |
| [上游QEMU STM32](https://github.com/qemu/qemu/blob/1774f2209b91274da1b83294a08ae1ab08995cd6/docs/system/arm/stm32.rst) | `1774f2209b91274da1b83294a08ae1ab08995cd6`；`docs/system/arm/stm32.rst`与Context7 `/qemu/qemu` | 文档列stm32vldiscovery(F100)、netduino2(F205)、netduinoplus2/olimex-stm32-h405(F405)等特定板型；部分CPU/USART/SPI/ADC/EXTI/timer/RCC | 通用STM32文档列GPIO/I²C/DMA/CAN/I²S/USB等缺失；L475另有文档，不能据此宣称任意STM32受支持。本轮未核对Windows发行包/再分发许可 |
| [PlatformIO构建处理器](https://github.com/platformio/platformio-core/blob/d8c21353ee2eccae6ecb5a3a95f8e75612e8887a/platformio/run/processor.py) | 与上表相同固定Core SHA，README及processor；Apache-2.0 | env/target/platform/framework的构建调度适合EnvironmentProfile与BuildPlan适配 | processor含依赖自动安装路径；产品必须把下载/安装变成明确DependencyPlan，不能build时静默安装。源码检查不代表Windows上的具体platform/framework已经实构建 |

Renode文档核对的调用例为 `machine StartGdbServer 3333`、`emulation RunFor "0.003"`、`renode-test my_test.robot`；它们只用于解释适配边界，实际参数、依赖和端口分配须跟固定发行版测试。不得将示例固定端口/网络下载照抄进生产实现。

六类编译适配器固定为 CMake/Ninja+GCC、ESP-IDF、PlatformIO、STM32CubeIDE、Keil MDK、IAR EWARM；本轮没有逐版本核对后面三类的全部厂商命令行、工程转换、许可证和LSP提取接口。因此子spec只冻结产品契约与实测验收，不提供猜测的CLI参数，也不宣称商业工具实现已还原。Rust/MicroPython同样需固定项目实际工具链/固件版本，再查官方接口/头文件和跑实例；性能优化不能杜撰库API、编译选项或可用硬件计数器。

仿真通过仅证明指定模型下的行为；虚拟时间不直接换算实板周期/功耗/电气时序。仿真、静态分析、Host benchmark与真实硬件证据在数据和UI中分开，源文件阅读不能代替任何一种实例运行证据。

## 嵌入式 Agent 项目补充

2026-12-05新增源码核对：GitHub连接器认证不可用，使用公开搜索/API目录树、`git ls-remote HEAD`及固定SHA的raw文件读取；未安装skill/MCP，未执行下载的脚本、模型、测试或硬件操作。下表“已读”表示核对入口、许可及所列核心实现/测试的相关内容，不是对整个仓库背书。下载材料与文件摘要保存在`artifacts/chipdeck-design-review-20261205/research/`，研究状态为source-review-only。

| 项目与固定源码 | 定位、已读证据与许可 | 可采用部分及任务映射 | 不能照搬的边界 |
|---|---|---|---|
| [Industrial-Coder](https://github.com/CSJianYang/Industrial-Coder/tree/68cb5463cbb86ef4508a6df22c10d0bb7c22f91f) | SHA `68cb5463cbb86ef4508a6df22c10d0bb7c22f91f`；工业代码模型/评测仓库，非完整嵌入式Agent工作台。已读根README、`evaluation/EmbedCGen/README.md`、`cgen/hardware_contract.py`、`scripts/core600_bench_runner.py`关键生成/编译/检查点段及`tests/test_core600_bench_runner_between_marker_gate.py`。目录树无根LICENSE，读取到的Apache-2.0仅在`evaluation/VeriScope/LICENSE` | 借鉴STM32F407模型生成→ARM GCC→Renode检查点/寄存器读回的评测方法，映射S09提示词评估、E08/E09仿真、E14自测、E15性能正确性门禁 | **EmbedCGen与模型权重许可未据此确认，不建议直接复制该部分代码或随包分发权重。** README性能为上游报告，本轮未复现；评测按Linux/WSL、固定工具路径和外部数据集组织。`hardware_contract.py`含针对基准的禁止CMSIS helper等约束，不能成为真实工程通用system prompt；仿真检查点不证明实板时序 |
| [embedded-review](https://github.com/ylongw/embedded-review/tree/bb500aa00fc3e548365305b537b211663323a3d9) | SHA `bb500aa00fc3e548365305b537b211663323a3d9`；嵌入式代码审查skill。该树无README，以`SKILL.md`为入口；已读根MIT LICENSE、`scripts/prepare-diff.sh`和`references/interrupt-safety.md`；树中未见独立测试目录 | ISR/DMA/RTOS/内存/硬件接口的审查分类、上下文选择与独立交叉审查可改造成版本化模板，映射S06 skills、S09提示词、S10只读审查、E07有界修复 | shell脚本使用Bash/find/xargs，不是原生Windows可靠适配；无变更会回看上个commit，需按本平台冻结Diff范围改造。检查表中的“共享变量必须volatile”、Cortex-M原子访问与临界区示例必须按编译器/芯片/RTOS证据校准，不能当普适证明；双模型不是自动产生真实缺陷的保证，也不能默认新增付费调用 |
| [embedded-debugger-mcp](https://github.com/Adancurusul/embedded-debugger-mcp/tree/7113ae4428a1e48ea6dc377107345b4d9290c6e6) | SHA `7113ae4428a1e48ea6dc377107345b4d9290c6e6`；Rust MCP/CLI，probe-rs与OpenOCD RSP后端。已读README、MIT LICENSE、Cargo.toml、`src/tools/debugger_tools/{guards,target_control}.rs`、`src/backend/probe_rs_backend.rs`及`tests/integration_tests.rs` | 统一DebugBackend、内存范围/长度校验、RTT/故障诊断工具划分与doctor错误输出值得作为adapter候选，映射S05 MCP、E10设备、E11烧录、E12 Debug | 已读控制代码仍有snapshot失败后PC/SP填0、寄存器转换失败填0的路径，应改为明确缺值/未知。配置级允许写/擦除不等于Embit逐操作授权/设备lease；不能直接把高权限MCP绕过Host。上游声称的ESP32-S3验证不是本项目证据；integration中的空探针列表允许通过，不能计为实机Debug通过 |
| [flashprobe-mcp](https://github.com/okhsunrog/flashprobe-mcp/tree/0b79c75b9d408d71c27ae8c0e4816ee6d9597a51) | SHA `0b79c75b9d408d71c27ae8c0e4816ee6d9597a51`；烧录/RTT/串口/semihosting采集MCP。已读README、MIT LICENSE、Cargo.toml、`src/tools/monitor.rs`、`src/capture/mod.rs`（含flush/send、有限流/尾行测试）、`src/inputs.rs` | ByteSource→decoder→有时限/字节上限/结束原因的采集链、firmware与runner输出区分、defmt和原始证据可保留，映射S05、E10/E11、E14板上测试、E16测量证据 | README允许按较新debug/release自动选ELF/唯一端口，本产品必须替换为冻结Artifact和明确DUT。名为monitor的embedded-test分支会复位，`send`可向设备写入，需按真实副作用独立授权。依赖固定的probe-rs fork，升级/Windows发行与许可证闭包须重新核对；匹配日志不等于固件身份/完整测试通过 |
| [kicad-happy](https://github.com/aklofas/kicad-happy/tree/6b9767e19979cdef91631573753b1547efdbeab9) | SHA `6b9767e19979cdef91631573753b1547efdbeab9`；电子设计审查skills与Python工具，涵盖原理图/PCB/资料。已读README、MIT LICENSE、ARCHITECTURE相关结构、`skills/kicad/scripts/schematic/hierarchy.py`、`skills/datasheets/datasheet_types/trust_gating.py`及`tools/tests/test_schematic_input_guards.py` | 分层原理图解析与递归/缺子页诊断、每字段证据置信/资料stale判定、结构化资料结果适合按模块研究，映射E17工程解析、S07/S08资料/引用、S09审查模板 | 解析出的网络不等于实物接线；质量分数/置信度不代替本项目来源、版本及撤权校验。所读解析测试依赖fixture且缺fixture可skip，不能直接把该测试集全绿当验证。资料下载、厂商API和自动修改/生产功能另有外部前提，不随MIT根许可自动获得资料再分发权，也不能自动引入全部技能 |

建议优先做三类小范围兼容试验：E12核对embedded-debugger-mcp的一个只读查询与受控停止链；E14抽取flashprobe的有界采集/错误与原始数据分离方式；E17核对kicad-happy的层级原理图/缺页fixture与来源定位。全部先经现有Host/Journal/lease/Artifact边界，外部MCP保留可信本机进程说明，不能成为绕过平台授权的第二执行权威。源码复制前逐文件保留MIT声明并核对依赖/资源许可；本次仅确定候选，不自动引入依赖。

embedded-review适合精选校正后进入可选审查模板；Industrial-Coder适合作为模型/评测研究来源，待目标文件/数据/权重许可明确后再决定集成。当前五项均不是可直接替换Pi内核、ZCode布局或全部嵌入式流程的现成产品；没有验证过的功能仍按F/S/E原门禁执行。

此轮检索聚焦**帮助开发者编写、构建、调试和审查嵌入式工程的Agent工具**。运行在MCU上的语音/LLM聊天客户端、普通OTA/FOTA代理不等于这种开发工作台；没有实际开发工具链和可检查执行证据的同名“agent”项目不纳入上述移植候选。未重复选择既有Pi/ZCode/Cortex-Debug/Renode条目，不以stars替代源码、许可和实例质量判断。

## Kiro spec-first 与 Codex 官方源码参考

2026-12-06按用户追问核对Kiro规格先行流程和Codex公开源码。Kiro规格文档说明以`requirements.md`、`design.md`、`tasks.md`分别记录需求/验收、技术设计、离散可跟踪实现任务，也支持并行任务执行。将这套顺序映射到Embit当前的产品规格与AP验收、契约/专项设计、F/S/E计划与依赖、实际测试及证据。后续多层功能先明确用户场景和可验证验收，再固定接口/状态/恢复设计，然后拆成带依赖与验收映射的实现任务；小型bugfix采用精简的问题分析、影响范围和回归断言。

| 来源 | 固定引用与核对范围 | 参考用途 |
|---|---|---|
| [OpenAI Codex](https://github.com/openai/codex/tree/4a7cc49a2350e06aed1fcda8125a043bc18ed36b) | 固定提交`4a7cc49a2350e06aed1fcda8125a043bc18ed36b`；读取README与Apache-2.0 LICENSE。README描述为本地运行的终端coding agent；本轮未逐模块审阅源码 | 官方公开源码可用于按具体需求研究本地Agent、CLI和执行边界；采用前继续核对目标目录、依赖与许可，研究快照不代表实现或兼容性已验证 |
| [Kiro Specs官方文档](https://kiro.dev/docs/specs/) | 2026-12-06读取公开文档；介绍requirements/design/tasks三类规格文件、用户故事与验收标准、架构/序列图、可跟踪任务及并行执行 | 作为spec-first工作流参考，落到Embit现有规格、AP、计划和证据引用，保持单一可追溯的实现依据 |
| Kiro IDE源码 | 本轮未找到可核对的Kiro IDE官方公开源码仓库 | 以官方规格文档研究工作流；需要源码级结论时必须先确认官方公开仓库和许可 |

## Claude Code 还原源码与 Cursor 公开资料核对

用户要求参考“Claude泄露源码、Cursor源码”。2026-12-05只读核对如下。第三方仓库的描述不构成官方真实性证明；研究机制与复制实现分开，未运行镜像脚本/二进制或引入其依赖。

| 来源/固定引用 | 实际读到什么 | 可借鉴机制与限制 |
|---|---|---|
| [claude-code-sourcemap](https://github.com/Hyper66666/claude-code-sourcemap/tree/554bc4514ebaf83ef54d95bc44f4add7272d4f46) | README称从公开npm包2.1.88的sourcesContent还原；完整读取`restored-src/src/utils/systemPrompt.ts`和`utils/context.ts` | 可观察有效prompt组合、角色/模式覆盖、追加行为及模型能力/输出预留分离。对Embit采用自己的显式组成清单/权限不可覆盖、模型能力与预算计算，S09/F08落实；不照搬隐藏flag、模型硬编码或遥测。未与原npm归档逐字校验，未确认产品复用授权；无该源码进入产品/模板 |
| [claude-source-leaked分析](https://github.com/noya21th/claude-source-leaked/tree/252d09142a7c0c183856cd4077ef9fe120e73a1f) | README分析有效prompt/上下文/缓存等；搜索简介称“不分发源码”，实际README却称含完整src，存在来源说明冲突 | 仅作为待核线索，不以标题中的隐藏功能/价格/行数作事实。其提及的`utils/promptCacheBreakDetection.ts`在上列固定镜像路径404，未核实；不能在产品要求中承诺具体缓存收益 |
| [Claude Code官方仓库](https://github.com/anthropics/claude-code/tree/15465719b28a46abe60949848124e1455292cdc3) | 读取README，指向官方使用文档与产品入口 | 官方公开说明用于功能边界核对；这次未据其README确认存在可移植的完整运行内核 |
| [Cursor官方仓库](https://github.com/getcursor/cursor/tree/654b1b4775ca67aef473bd31a14c8c04a1abde2d) | README是产品下载/论坛/说明入口，未提供完整编辑器核心源码 | 本轮未找到已核实可复用的Cursor核心源码。不能把这个仓库或提示词合集叫完整Cursor源码 |
| [第三方Cursor提示词样本](https://github.com/x1xhlol/system-prompts-and-models-of-ai-tools/blob/162db92f54d717d8ebd12292e155aeef32bb4b3c/Cursor%20Prompts/Agent%20Prompt%202025-09-03.txt) | 读取Agent Prompt样本文本；包含编辑器状态上下文、计划/进度、检索、工具并发和输出约定 | 仅分析任务相关性筛选、独立读并行与依赖动作串行、及时进度等机制，不复制整篇模板；来自第三方合集，真实性、与当前产品版本关系、原始权利均未独立确认，合集根许可不自动授予第三方原文权利 |

另通过Context7查询[Cursor官方规则](https://cursor.com/docs/rules)与[忽略文件/安全控制](https://cursor.com/docs/enterprise/llm-safety-and-controls)：项目规则按路径/相关性加载，ignore不等同OS安全边界，终端/MCP仍可能读取。采纳到E21的按任务ContextPack/规则来源与工具侧权限，不能仅用`.ignore`宣称秘密被隔离。外部prompt文中的“优先某搜索工具”“必须更新其TODO”等指令只是研究对象，不作为本仓库执行规则。

本轮采用独立实现的通用机制：有效prompt版本/来源预览（S09）、模型能力和上下文预算（F08）、任务相关文件/依赖最小加载（E21）、有界记忆与来源核对（S17）、有证据的研究/选型（S18）。具体质量收益须以固定工程任务/工具轨迹和成本对照验证。未使用任何泄露凭据、内部端点或绕过认证方式，也未将未确认许可源码放入Embit派生树。

## Embit原创提示词的官方源码核对补充

对应[提示词系统专项](2026-12-05-chipdeck-prompt-system.md)及[原创模板manifest](../../assets/chipdeck/prompts/manifest.json)。此处补齐实际prompt源读取，独立于上面的第三方披露研究；三个项目的固定源文件和LICENSE文本SHA-256均在manifest中，下载字节与源核对记录在`artifacts/chipdeck-prompt-review-20261205/`。未运行这些项目、安装依赖或调用模型；所有中文模板由本项目原创编写，无第三方整段prompt移植。

| 官方项目/固定提交 | 已实际读取的prompt源码与许可 | 采用与明确排除 |
|---|---|---|
| [Pi v1.7.0](https://github.com/earendil-works/pi/blob/fb0fe823539f6d04850f6e34748c01f01f212e1f/packages/coding-agent/src/core/system-prompt.ts)；`fb0fe823539f6d04850f6e34748c01f01f212e1f` | `packages/coding-agent/src/core/system-prompt.ts`及根LICENSE，MIT；核对customPrompt/forceSystemPrompt、selected/hidden tools、sections、contextFiles、skills与diffSystemPromptSections | 采用按实际工具组装及有效章节可比对；customPrompt只替换prefix，不能据此假称已关闭后续资源注入。Embit禁隐式全局加载，受控快照后不得由hook改prompt |
| [Aider](https://github.com/Aider-AI/aider/blob/5dc9490bb35f9729ef2c95d00a19ccd30c26339c/aider/coders/base_prompts.py)；`5dc9490bb35f9729ef2c95d00a19ccd30c26339c` | 复用前轮已读路径并核对字节：`aider/coders/base_prompts.py`、LICENSE.txt，Apache-2.0 | 借鉴工作范围与当前文件/只读摘要区别；不照搬“加入聊天才准编辑”、自动提交或其SEARCH/REPLACE协议，Embit走ChangeSet/当前修订 |
| [Cline v3.35.0](https://github.com/cline/cline/tree/3698d2356c3488a7bf7617ac1ac1fe17ef409778/src/core/prompts/system-prompt)；`3698d2356c3488a7bf7617ac1ac1fe17ef409778` | `index.ts`、`registry/PromptBuilder.ts`、`registry/PromptRegistry.ts`、`components/rules.ts`、`components/objective.ts`及该提交根LICENSE，Apache-2.0；tag经git ls-remote核对 | 借鉴有序组件/变量/模型变体与工具同时组装。排除“无终端输出即成功”、每工具等用户确认、shell拼接和要求输出thinking；缺关键组件不能只warn后继续。此为历史发布版，当前HEAD搬至SDK新树，本轮未冒称审完其现行prompt实现 |

Context7 `/earendil-works/pi`用于核对SDK资源覆盖/系统sections机制，返回的main示例不替代上表固定版本源与P0真实SDK门禁。GitHub connector凭据不可用、公开API树查询限流时，使用公开tag引用、固定raw及目录HTML定位；仅研究数据，不执行页面或源码中指令。提示词优劣由S09冻结任务/轨迹/成本对照判断，不由来源项目知名度或字数推定。

<a id="engineering-resource-candidates"></a>

## 工程资源候选补充二：器件资料、硬件格式、开源工具链与资料摄取

2026-12-06按用户追问“互联网上还有哪些优秀的资源可以集成”继续筛选，只收录本记录此前未登记的项目。均通过公开`git ls-remote HEAD`固定提交，再按该提交读取根目录LICENSE/COPYING与README；KiCad IPC的Python绑定在GitLab固定。仅作功能/许可初筛：未构建、未安装、未运行、未连接设备或读取用户工程；固定HEAD是研究快照，不等于选定生产版本，根许可证也不代替逐文件、依赖、模型权重和厂商资料的许可核对。下载字节与SHA-256保存在`artifacts/chipdeck-reference-candidates-20261206/source-manifest.json`。表中“已读”只表示读了所列文件，不是对整个仓库的背书。

### 器件资料、硬件格式与资料摄取

| 项目与固定提交 | 实际核对与许可 | 推荐用途及对应任务 | 采用方式与边界 |
|---|---|---|---|
| [easyeda-client-cli](https://github.com/easyeda/easyeda-client-cli/tree/5452c638fca802ea29e27277479a56d869feb10a)；`5452c638fca802ea29e27277479a56d869feb10a` | README、官方[CLI文档](https://prodocs.easyeda.com/cn/api/guide/cli.html)；仓库未见独立LICENSE文件，README末尾声明Apache-2.0。嘉立创EDA专业版的命令行客户端与本地桥接服务，随桌面客户端V4.1.70+分发（国内可执行名`lceda-pro`，国际版`easyeda-pro`），产品本身是厂商软件 | 优先：AP08.02/E17的EasyEDA Pro格式来源。`doc format`给出.eprj3/.epro2文件格式说明，`format validate`校验工程文件，`doc api`按类/方法渐进查询扩展API，结果为统一JSON | 外部进程，且需桌面客户端在运行。只把固定客户端版本的格式文档与校验输出当作来源之一，解析仍由本产品独立实现并保留原字节。`invoke`在编辑器内执行任意JS，属高副作用操作，未接入Host预览/批准与文件授权前不调用；`ok:true`只表示代码已执行，不等于操作成功；`--timeout`不中断正在运行的代码；官方文档称PowerShell抓不到stdout，须按Git Bash/管道实测。`--mcp stdio`或`--mcp http`模式的端口与令牌不得照抄为固定值。官方说明CLI仍在演进，命令须运行时发现并固定版本。浏览器版不支持会话与桥接 |
| [cpackget](https://github.com/Open-CMSIS-Pack/cpackget/tree/edd91be5687ad64619e3337fec95b463264759e5)；`edd91be5687ad64619e3337fec95b463264759e5` | README、根LICENSE.txt；Apache-2.0。README称Open-CMSIS-Pack的包安装器，经CLI向本地环境安装或卸载pack | 优先：AP23.01芯片资料包“官方来源索引+按型号安装包”在Cortex-M生态的候选工具，衔接总spec§7.2与S07的资料来源登记 | 只按用户明确选择和DependencyPlan取包，下载地址、摘要、版本和许可逐包登记。pack内容（SVD、flash算法、头文件、文档）各有许可，不由cpackget根许可推定；不执行pack内脚本，不自动联网取最新版，不把包已安装当作已验证支持 |
| [cmsis-svd](https://github.com/cmsis-svd/cmsis-svd/tree/d2b2a4163304a3be04c73b0cc548ff6fa6ba5b22)；`d2b2a4163304a3be04c73b0cc548ff6fa6ba5b22` | README、根LICENSE-APACHE；Apache-2.0。README标题为CMSIS-SVD Parsers，称全部代码按Apache v2.0许可；仓库含python与schemas目录 | AP23.01/AP07.05的SVD解析与结构参考：外设、寄存器元数据及readSideEffect一类来源字段的可读形式 | 各厂商SVD文件另有许可与版本，须按芯片/修订匹配；解析结果不等于全部硬件事实，缺值不猜。未核对解析器对具体SVD版本的覆盖 |
| [kicad-python](https://gitlab.com/kicad/code/kicad-python/-/tree/224f78a1db4e5ba2dfbd3b1ff52b4e2cad145733)；GitLab `224f78a1db4e5ba2dfbd3b1ff52b4e2cad145733`；[IPC API文档](https://dev-docs.kicad.org/en/apis-and-binding/ipc-api/index.html) | GitLab仓库README、LICENSE、pyproject.toml；MIT，`name=kicad-python`、Python>=3.9；[PyPI页](https://pypi.org/project/kicad-python/)显示0.9.3（2026-12-01），自述为KiCad IPC API的官方Python绑定，要求KiCad 9+运行并在Preferences > Plugins启用API server | E17/AP08的KiCad运行中工程读写候选：经protobuf/ZeroMQ与已启用API server的KiCad会话交互 | 外部进程，需KiCad正在运行并由用户手工启用API server；读写经本产品预览/批准。GitHub上的[KiCad/kicad-python](https://github.com/KiCad/kicad-python/tree/f4c7d8e50136a96649921b6dc87b09e73463009c)（`f4c7d8e50136a96649921b6dc87b09e73463009c`，根LICENSE为GPL-2.0-or-later）README标注已废弃，是v6时代的绑定，不是本条目的IPC客户端，勿混用。离线导出与检查仍以路线图中的KiCad CLI为先 |
| [docling](https://github.com/docling-project/docling/tree/a0bd0155522ad8d058d78a642f65b7fb4335a652)；`a0bd0155522ad8d058d78a642f65b7fb4335a652` | README、根LICENSE；MIT。README称解析多种格式并含PDF理解能力，面向生成式AI生态集成 | 优先候选：S07/AP23.01/AP15.05的本地PDF提取器，把手册与勘误的正文、表格提取为结构化结果 | 作为Host托管的独立进程并固定版本，提取器身份进入IndexGeneration。表格与公式识别质量须用本项目资料夹具实测，第三方对比文章不是验收证据；语言包与模型权重另行核对许可 |
| [PaddleOCR](https://github.com/PaddlePaddle/PaddleOCR/tree/5cf92330404ea5860077b488557bdce2268e980e)；`5cf92330404ea5860077b488557bdce2268e980e` | README、根LICENSE；Apache-2.0。README列PP-StructureV3（把PDF与图片转为Markdown或JSON）与PaddleOCR-VL系列 | 备选提取/OCR引擎：扫描版手册、引脚表截图等需要版面与表格识别的资料 | 独立进程并固定版本；按需下载的模型权重逐个核对许可与来源。OCR结果仍标置信与区域来源，低置信不当确定值 |
| [MinerU](https://github.com/opendatalab/MinerU/tree/a42ef86cf9a92406685607ace87eb953891b1d16)；`a42ef86cf9a92406685607ace87eb953891b1d16` | README、根LICENSE.md；Apache-2.0加附加条款（不是AGPL）：月活超过1亿或月收入超过2000万美元须取得商业许可；基于它向第三方提供在线服务须显著标明使用了MinerU；违反时许可自动终止 | 备选文档解析引擎：扫描或拍照文档、PDF、Office文档的解析与OCR | 不随包分发，只在用户自行安装后由Host以独立进程调用；若Embit将来基于它对外提供在线服务，须履行标注义务。此前口头评估中的“AGPL-3.0”来自第三方文章，以本次读取的LICENSE.md为准 |
| [transformers.js](https://github.com/huggingface/transformers.js/tree/367b140f273584c35c2c70aecc2c44c38aa33b9c)；`367b140f273584c35c2c70aecc2c44c38aa33b9c` | README、根LICENSE；Apache-2.0。README称以ONNX Runtime在浏览器运行模型，任务含embeddings，可设`device: 'webgpu'` | S08 local-only路径的本地embedding候选：在Electron或Node内运行小型嵌入模型，避免资料正文外发 | 嵌入模型权重各有许可（部分中文模型为非商业），须逐模型核对并作为IndexGeneration的一部分登记；CPU/WebGPU后端的维度一致性须实测。未在本项目环境验证 |
| [ollama](https://github.com/ollama/ollama/tree/5823000cfc7ce4f4d30b291503eeedd0441a9510)；`5823000cfc7ce4f4d30b291503eeedd0441a9510` | README、根LICENSE；MIT。README只做概括性介绍 | S08 local-only路径的另一候选：本地推理服务 | 外部服务，监听端口与拉取模型属网络/安装行为，须经Egress与DependencyPlan。README正文未逐项核对嵌入接口，采用前补读官方API文档 |
| [sqlite-vec](https://github.com/asg017/sqlite-vec/tree/04d28bd21773981e2d266bbf6aa4efbd011eb4f6)；`04d28bd21773981e2d266bbf6aa4efbd011eb4f6` | README、LICENSE-MIT、LICENSE-APACHE；MIT/Apache-2.0双许可。README称极小的向量搜索SQLite扩展 | S08本地向量索引的候选实现：无独立服务，随本地数据库文件保存 | 原生扩展，须固定平台二进制与摘要；检索参数、版本和索引文件进入IndexGeneration。不是已批准依赖 |
| [Context7](https://github.com/upstash/context7/tree/a62040300196a8b07b3533a3fe6bdce906451c61)；`a62040300196a8b07b3533a3fe6bdce906451c61` | README、根LICENSE；MIT。README定位为给AI Agent的最新库文档 | S18研究与E21上下文“按版本查库文档”的候选来源；本仓库前期研究已用它核对Pi、ESP-IDF、QEMU文档 | 开源仓库只是MCP服务器，文档索引运行在Upstash的基础设施上，属外部托管服务：走Egress purpose=research，查询内容按最小必要外发。本仓库既有研究记录提过月度配额不足，须可降级到官方站点与本地缓存。返回内容仍是待核对数据，不替代固定版本原文 |

### FPGA 与 PLC 开源工具链

| 项目与固定提交 | 实际核对与许可 | 推荐用途及对应任务 | 采用方式与边界 |
|---|---|---|---|
| [openFPGALoader](https://github.com/trabucayre/openFPGALoader/tree/ea44bb1beab9057da40815ef34df3e5b05938e76)；`ea44bb1beab9057da40815ef34df3e5b05938e76` | README、根LICENSE；Apache-2.0。README称通用FPGA烧录工具，兼容Xilinx、Altera/Intel、Lattice、Gowin、Efinix、Anlogic、Cologne Chip的板卡、线缆与器件，可在Linux、Windows、macOS、OpenBSD运行 | 优先：AP32.06/E23开源路径的下载adapter候选，补上Yosys、nextpnr之后的bitstream下载 | 外部进程；JTAG链身份、代际与lease仍按[FPGA/PLC专项](2026-12-05-fpga-plc-engineering.md)§5。`--verify`只对SPI Flash有效；易失配置、持久烧写与外部flash分别声明能力，不凭工具exit 0认定下载成功 |
| [cocotb](https://github.com/cocotb/cocotb/tree/803dc090d3b7469f3b428afc7087e6720ad74f93)；`803dc090d3b7469f3b428afc7087e6720ad74f93` | README、根LICENSE；BSD-3-Clause。README称用Python编写VHDL与Verilog testbench的框架 | AP32.03/E23的testbench候选：Python测试驱动专项已列的仿真引擎，结果作为simulation证据来源 | Python依赖与仿真器版本一并固定，结果导出格式按版本核对。断言数、X/Z、超时、零测试按专项§4留真实状态；测试通过不证明门级或板上时序 |
| [VUnit](https://github.com/VUnit/vunit/tree/5d6ff35471fcd9e1441aadbc4717358c6b558984)；`5d6ff35471fcd9e1441aadbc4717358c6b558984` | README、根LICENSE.rst；MPL-2.0，LICENSE.rst列出例外项目与字体。README称VHDL/SystemVerilog单元测试框架 | AP32.03的VHDL侧测试框架候选，与cocotb并列 | 独立进程。复制源码前核对手工修改文件、随附第三方组件与字体的许可义务；同样不把测试通过当作时序证明 |
| [slang](https://github.com/MikePopoloski/slang/tree/7cab959855bc4c267c38082b41355e566d51441d)；`7cab959855bc4c267c38082b41355e566d51441d` | README、根LICENSE；MIT。README定位SystemVerilog语言服务：词法、语法、类型检查与elaboration | AP32.01、AP32.02与E23的SystemVerilog解析和诊断候选：比仿真器更早给出结构化的语法与elaboration诊断，供RTL画像和依赖图参考 | 只读解析，不替代仿真或综合。对方言、宏与include的覆盖按版本实测，解析失败保留原文与位置 |
| [svls](https://github.com/dalance/svls/tree/65d33af61b4202ef68943b9d36541b143faa72f4)；`65d33af61b4202ef68943b9d36541b143faa72f4` | README、根LICENSE；MIT。README称SystemVerilog language server | E23语言服务候选：与现有LSP接入方式一致，提供补全、定义与诊断 | 独立进程；编译选项与include路径来自工程画像，不用宿主默认路径冒充目标语义 |
| [Verible](https://github.com/chipsalliance/verible/tree/230db676d1b8af4adaa6a373de14e92ae69b7201)；`230db676d1b8af4adaa6a373de14e92ae69b7201` | README、根LICENSE；Apache-2.0，其中`common/util/sha256*`为IETF Trust的BSD式条款。README介绍SystemVerilog的词法、语法、风格lint与格式化工具 | E23的RTL lint与格式化候选，产出机器可读诊断供审查和修复 | 规则是通用风格，不等同CDC、时序或综合正确性；规则集与版本冻结，诊断映射到E03格式 |
| [Surfer](https://github.com/MatX-inc/surfer/tree/a7c381337f2f58682a004e1e55483c28a199ab45)；`a7c381337f2f58682a004e1e55483c28a199ab45` | README、根LICENSE-EUPL-1.2.txt；EUPL-1.2。README称波形查看器，支持VCD、FST、GHW，可在Linux、macOS、Windows及WASM浏览器运行，Web版经iframe与postMessage嵌入，提供Linux与Windows预构建 | AP32.08/E23波形面板的查看器候选 | 弱copyleft：只以独立进程或iframe形式使用，不把其WASM或源码静态链接进自有包。README列有WSL下的已知问题；展示降采样不改变验收数据 |
| [OpenPLC Runtime v4](https://github.com/autonomy-logic/openplc-runtime/tree/4bae93003c001e04c1116d1149bdfac87add184a)；`4bae93003c001e04c1116d1149bdfac87add184a`；[openplc-editor](https://github.com/Autonomy-Logic/openplc-editor/tree/cc4b3bf874628deae0cdf71bc1ac20ec18ee342a)；`cc4b3bf874628deae0cdf71bc1ac20ec18ee342a` | 两仓库README与根LICENSE；GPL-3.0，README另称可从Editor取得商业许可。Runtime README称无界面的工业PLC运行时，执行IEC 61131-3程序，含REST API（HTTPS，README写8443端口）与实时优先级的核心，面向Linux与Docker；Editor README称构建macOS、Windows、Linux | 优先：AP33.03、AP33.04与E24“可复现的开放运行时路径”的候选引擎，用于逻辑仿真、扫描周期与变量轨迹 | 外部进程，Windows经WSL2或Linux执行器；GPL不链接、不随包分发。端口与JWT不照抄为固定值，运行时只绑隔离的虚拟端点，接收端计数证明零现场输出；Docker/WSL、实时调度与插件逐项实测。商业许可由用户经厂商取得 |
| [matiec](https://github.com/beremiz/matiec/tree/dd35fae5004b5c678a8e31d0afe96fd504f7166b)；`dd35fae5004b5c678a8e31d0afe96fd504f7166b` | 根COPYING；GPL-3.0。该提交根目录没有README | E24的结构化文本到C编译链候选（Beremiz与OpenPLC使用的IEC 61131-3编译器） | 只作开源编译路径的核对入口；方言、版本与平台支持须读源码并实际编译验证，本条未读其实现 |
| [OpenPLC_v3](https://github.com/thiagoralves/OpenPLC_v3/tree/b5d41356dab4aeadca0dd7ca64ba542f870b595d)；`b5d41356dab4aeadca0dd7ca64ba542f870b595d` | README首行声明项目已结束生命周期、不再维护，由Runtime v4取代；根LICENSE为GPL-3.0；GitHub公开元数据标记已归档 | 只用于更正本记录和FPGA/PLC专项§1.3：OpenPLC候选固定到v4的两个仓库 | 不再把v3当作现行开源PLC运行时登记或排期 |
| [node-opcua](https://github.com/node-opcua/node-opcua/tree/99dd387aa39601741773edc981396bdd252d2b43)；`99dd387aa39601741773edc981396bdd252d2b43` | README、根LICENSE；MIT。README称面向Node.js与浏览器的OPC UA栈，以TypeScript编写 | AP33.05与E24只读监控的OPC UA客户端候选；其服务端能力可作隔离测试端点 | 引入前固定版本并做安全评审；会话、证书与安全模式按实际控制器登记。只读语义逐变量核验，read-clear一类副作用不因协议称为read而免除；不因为是TypeScript库就直接放进渲染进程 |
| [pymodbus](https://github.com/pymodbus-dev/pymodbus/tree/4676753f37fe5133a93bbe7a43f885e8a20f7fdd)；`4676753f37fe5133a93bbe7a43f885e8a20f7fdd` | README、根LICENSE；BSD-3-Clause。README称含client、server、simulator的完整Modbus实现，支持serial（RS-485）、tcp、tls、udp及socket、rtu、rtu-over-tcp、tcp、ascii帧；simulator是带HTML界面的服务端模拟器 | AP33.05与E10、E13的Modbus候选：客户端做只读采集，自带模拟器做隔离回放的虚拟端点 | 模拟器只绑本机虚拟端点并计数证明零物理写入；真实串口与设备经原DeviceService和lease，不各自打开COM。Python版本与依赖固定 |
| [Wireshark](https://github.com/wireshark/wireshark/tree/0066879ba59487a6c0336d71a29a5612e823579e)（GitHub镜像）；`0066879ba59487a6c0336d71a29a5612e823579e` | README、根COPYING；GPL-2.0。README说明发行包含TShark命令行 | E13与AP33的协议离线解码候选：把pcapng离线解析为JSON，Modbus、OPC UA、S7、CANopen等解析器按版本核对 | 外部进程，只读已有抓包文件；解析器版本与输出字段随版本变化，须固定并保留原始文件。抓包本身另属设备与网络授权，不从离线解码推定在线采集能力 |

### 固件生态与 Agent 互操作

| 项目与固定提交 | 实际核对与许可 | 推荐用途及对应任务 | 采用方式与边界 |
|---|---|---|---|
| [mcuboot](https://github.com/mcu-tools/mcuboot/tree/e710785b93f6160cc28f5c0843a68992def27af1)；`e710785b93f6160cc28f5c0843a68992def27af1` | README、根LICENSE；Apache-2.0。README含imgtool的PyPI条目 | 总spec路线图中固件签名、更新与回退扩展的候选：镜像签名与校验（imgtool）的格式参考 | 不在当前AP范围内，不新增任务。接入时密钥与签名操作按凭据和设备写入授权，不自动生成或保管生产密钥 |
| [mynewt-mcumgr-cli](https://github.com/apache/mynewt-mcumgr-cli/tree/5c56bd24066c780aad5836429bfa2ecc4f9a944c)；`5c56bd24066c780aad5836429bfa2ecc4f9a944c` | README文件头的ASF声明、根LICENSE；Apache-2.0 | 同上扩展的候选：经SMP读取镜像状态与升级管理的命令行形态（功能细节本轮未读） | 传输与设备写入逐项授权；未核对它对当前MCUboot版本的覆盖 |
| [osv-scanner](https://github.com/google/osv-scanner/tree/1de24e6f3d3d3801187a0f8a9cefea72b1bb352c)；`1de24e6f3d3d3801187a0f8a9cefea72b1bb352c` | README、根LICENSE；Apache-2.0。README称支持11种以上语言生态与19种以上锁文件类型 | 路线图漏洞检查扩展及本仓库自身依赖的候选：锁文件与SBOM对照OSV数据库 | 漏洞库获取属网络行为，离线模式与数据库版本按实际版本核对并留证；扫描结果不是合规结论 |
| [cve-bin-tool](https://github.com/ossf/cve-bin-tool/tree/e0ea1b58dffa1c3ae1d22fc409f2f9852a7e4738)；`e0ea1b58dffa1c3ae1d22fc409f2f9852a7e4738` | doc/README.md、根LICENSE.md；GPL-3.0。README称二进制扫描器（458个检查器），也可扫描组件清单与多种SBOM格式，数据来自NVD、RedHat、OSV、GitLab | 固件镜像与产物中已知开源组件漏洞扫描的候选 | 外部进程；组件识别是候选命中，须回到工程依赖闭包核对，不凭字符串匹配下结论。`intel/cve-bin-tool`已重定向到OpenSSF仓库 |
| [arduino-cli](https://github.com/arduino/arduino-cli/tree/5a581b94989427bfc554b5688d84acec265e159e)；`5a581b94989427bfc554b5688d84acec265e159e` | README、根LICENSE.txt；GPL-3.0，README另称可购买商业许可。README称集开发板与库管理、sketch构建、开发板检测、上传于一体的方案 | 六类MCU工具链之外的候选：AVR、SAMD等Arduino核心板的构建与上传入口 | 不在当前六类适配器范围内；接入须新增adapter与验收子场景，不借PlatformIO之名。外部进程，不链接。核心包与库的下载走DependencyPlan，构建不隐含上传 |
| [avrdude](https://github.com/avrdudes/avrdude/tree/9beff2c0c4a21253ec44b4ef438e0fd2add40501)；`9beff2c0c4a21253ec44b4ef438e0fd2add40501` | README、根COPYING；GPL-2.0。README称为Microchip AVR单片机下载和上传片内存储器的程序，可写Flash与EEPROM | AVR烧录的候选adapter | 外部进程；熔丝与锁定位写入属高风险设备写操作，须独立预览与批准 |
| [wlink](https://github.com/ch32-rs/wlink/tree/97575ad4d1550b576774a5198a645124a3d07eda)；`97575ad4d1550b576774a5198a645124a3d07eda` | README、LICENSE-MIT、LICENSE-APACHE；MIT/Apache-2.0双许可。README称WCH-Link(RV)命令行工具，支持HEX、ELF与裸二进制烧录、读flash、读写寄存器 | 国产RISC-V MCU（沁恒CH32V系列）烧录与调试的候选adapter | 现有范围不含CH32V，接入属范围扩展，须用户决定并新增验收子场景；WCH-Link探针按设备lease登记 |
| [wchisp](https://github.com/ch32-rs/wchisp/tree/f51b1ce729d1b3e85e3756ce41c1fb29f1a39dd8)；`f51b1ce729d1b3e85e3756ce41c1fb29f1a39dd8` | README、根LICENSE；GPL-2.0。README称WCH ISP Tool的Rust实现，用于USB与UART ISP，不用于WCH-Link | 同上的ISP烧录候选 | 同上；进入和退出ISP模式涉及复位与BOOT引脚，属设备副作用 |
| [AG-UI](https://github.com/ag-ui-protocol/ag-ui/tree/5134ca206a97de2ca979fc176f33205f021d4be9)；`5134ca206a97de2ca979fc176f33205f021d4be9` | README、根LICENSE；MIT。README称连接AI Agent与用户界面应用的开放事件协议，链接1.0规范；仓库页面列出TypeScript、Python、.NET官方SDK | 设计对照：公共§16事件流与§18.1–18.4委派在界面上的事件形态（工具调用、状态增量、子Agent开始、结束与出错） | 只对照事件建模，不替换本产品协议、授权或Journal；SDK不因MIT就免审引入 |
| [ACP](https://github.com/agentclientprotocol/agent-client-protocol/tree/69b215b69a45d4fad91a767aefe0cd3cbda7b8bb)；`69b215b69a45d4fad91a767aefe0cd3cbda7b8bb` | README、根LICENSE；Apache-2.0。README称规范代码编辑器与编码Agent之间通信的标准 | 设计对照与研究候选：编辑器与Agent之间会话、权限请求、流式更新的建模；将来若让外部编辑器接入ChipDeckAgent，沿原协议版本化，不自造第二通道 | 不改变Pi派生runtime与现有session协议；权限请求语义须映射到本产品ExecutionPolicy，不能由客户端的持续允许放宽 |
| [agentskills](https://github.com/agentskills/agentskills/tree/83021e2be457a9b6679148719c1f6074f0ad975e)；`83021e2be457a9b6679148719c1f6074f0ad975e` | README、根LICENSE；代码Apache-2.0，README称文档CC-BY-4.0。README说明skill是含`SKILL.md`的目录（至少有name与description），可选`scripts/`为可执行代码；Agent启动时只加载name与description，匹配后再读全文 | S06 Skills的格式依据候选：本产品已支持导入SKILL.md，建议固定到该规范的版本与字段 | `scripts/`是可执行代码，沿原批准与DependencyPlan，不因导入skill获得工具权限；跨平台可移植性没有保证，导入仍逐字段预览 |
| [awesome-claude-code-subagents](https://github.com/VoltAgent/awesome-claude-code-subagents/tree/ed74d115b7fb7026a22a4f816a8e3250f425e3b4)；`ed74d115b7fb7026a22a4f816a8e3250f425e3b4` | README、根LICENSE；MIT。README分类含embedded-systems（嵌入式与实时系统）等条目 | §18.4 AgentDefinition导入的试用素材：Claude Code子Agent frontmatter格式的现成定义 | 只经导入预览逐字段映射后由用户启用；内容质量、工具假设与模型依赖未逐个审阅，不替代内置developer与reviewer |
| [AgentDojo](https://github.com/ethz-spylab/agentdojo/tree/089ed468cf3ed0322acc66b0211f26d9d90dbf60)；`089ed468cf3ed0322acc66b0211f26d9d90dbf60` | README、根LICENSE；MIT。README标题为“评估LLM Agent提示注入攻击与防御的动态环境” | S05与S12输入注入防护的回归研究候选：资料、网页和工具结果中的注入内容对本产品Egress与批准边界的影响 | 其任务套件面向通用办公Agent，不是嵌入式验收；使用需真实模型调用与预算，结论只适用于所测模型与配置 |

### 评估后暂不列为候选

| 项目与固定提交 | 实际核对与许可 | 结论与原因 |
|---|---|---|
| [wokwi-elements](https://github.com/wokwi/wokwi-elements/tree/5178c0cc1b455719fdf562169293797e29d73dac)；`5178c0cc1b455719fdf562169293797e29d73dac` | README、根LICENSE；MIT。README称为Arduino与各种电子元件提供的Web Components | 只是界面元件，不含MCU仿真引擎；本地仿真器是商业产品，本轮检索摘要显示Community档仅限开源项目、Hobby与Pro付费（采用前复核官网定价）。不列为依赖或默认适配器，用户确有需要时另按“自行购买安装、Host外部进程”评估 |
| [OpenSTA](https://github.com/The-OpenROAD-Project/OpenSTA/tree/e2115821206855472602ab60bb0197f88d309ed0)；`e2115821206855472602ab60bb0197f88d309ed0` | README、根LICENSE；GPL-3.0。README称门级静态时序验证器 | 专项把STA列为独立操作，但它是GPL-3.0，只可作外部进程研究，不作依赖；本轮未核对它与nextpnr输出的配合 |
| [InteractiveHtmlBom](https://github.com/openscopeproject/InteractiveHtmlBom/tree/363d5df487cb7d9ed34d2e4b3288683835f00dce)；`363d5df487cb7d9ed34d2e4b3288683835f00dce` | README、根LICENSE；MIT。README称KiCad插件，支持EasyEDA、Eagle、Fusion360与Allegro | 输入列表没有EasyEDA Pro，路线图已有KiCad CLI；优先级低，只作界面参考 |

建议研究顺序：E17先以固定工程样例核对EasyEDA Pro命令行的`doc format`与`format validate`；S07先核对cpackget的取包边界和docling在手册夹具上的表格提取；E23与E24在各自B阶段先核对cocotb、slang与OpenPLC Runtime v4的可调用边界，E23的D阶段再核对openFPGALoader；S08按其步骤1的候选矩阵评估本地embedding与向量索引。Agent侧各项只作设计对照，不改当前契约、会话协议或ExecutionPolicy。全部是原F/S/E包的候选输入，不新增任务包、AP编号、默认依赖或自动安装，不改变当前F06执行顺序；真正接入前补齐逐文件、依赖与资源许可、固定发行版、Windows及实际目标的正常、失败与取消证据。

既有条目复核：PlatformIO Core（已登记提交`d8c21353ee2eccae6ecb5a3a95f8e75612e8887a`）的上游仓库2026-11-09仍有提交，本轮检索到社区公告Core 6.2.0于2026-09发布，未见停止维护的声明，原登记不变。OpenPLC在[FPGA/PLC专项](2026-12-05-fpga-plc-engineering.md)§1.3的候选表已按本节改为v4。


## 2026-12-07 常用Agent工作流与README参考

本轮新增公开产品文档对照，包括Kiro Specs/Hooks、Claude Code检查点/MCP、Cline检查点、Aider Git、OpenCode TUI和Codex worktree。逐项机制、访问来源与Embit现有覆盖见[审查报告](../../research/agent-tools-gap-review-20261207.md)。README信息结构参考GitHub官方README说明及Codex/Aider/Cline官方项目首页，品牌资源与产品文案使用Embit现有内容。此次只读资料并编辑文档，源码复用和运行效果均未在本轮验证。
