# 文档导航

执行任务先读 [HANDOFF](AGENT-PLATFORM-HANDOFF.md) 的当前批次，再按其中阅读表选择章节。本页只做分类，不维护第二份任务状态。

| 类别 | 文档 | 何时读取 |
|---|---|---|
| 当前主线入口 | [HANDOFF](AGENT-PLATFORM-HANDOFF.md) | 每轮开始；下一步和待确认输入只有此处维护 |
| 产品范围 | [平台总 spec](superpowers/specs/2026-12-05-embedded-agent-workbench-design.md) | 首次接手读决定/架构/阶段，后续按相关模块 |
| 现行 UI | [ChipDeck UI 规范](superpowers/specs/2026-12-05-agent-platform-ui.md) | ChipDeck 图形工作台现行合同；不要把下方旧 UI-DESIGN 当现行主窗口 |
| 当前验收 | [AP 验收](AGENT-PLATFORM-ACCEPTANCE.md)、[LEG 责任账](AGENT-PLATFORM-LEGACY-GAPS.md) | 选择本轮 ID；范围内旧责任继续有效，用户移出项保留决定、不计通过 |
| 平台实现计划 | [完整阶段计划](superpowers/plans/2026-12-05-pi-agent-platform-development.md)、[P0/P1](superpowers/plans/2026-12-05-embedded-agent-workbench-m1.md) | 按当前阶段执行，不加载全部后续实现细节 |
| Flash详细执行 | [执行规则与F/S/E任务导航](AGENT-PLATFORM-EXECUTION.md)、[subagent并行编排](AGENT-PLATFORM-PARALLEL.md) | 主Agent并行派单，每子Agent一个包；文件所有权、依赖、反例和验收明确 |
| 协议与专题 | HANDOFF 的按任务阅读表 | 只读本次涉及的接口、失败路径和验收 |
| 已实现协议说明 | [v1报文与状态](contracts/agent-platform-v1.md)、[v1协商与扩展边界](contracts/extension-api-v1.md) | 接入F04代码或核对实际schema；完整功能仍按HANDOFF验收 |
| 品牌与命令 | [ChipDeck 品牌规范](superpowers/specs/2026-12-05-chipdeck-brand-commands.md)、[命令手册](CHIPDECK-COMMANDS.md)、[图标预览](assets/chipdeck/preview.html) | F11/F12命令帮助/图标/打包；静态样张不是应用实现 |
| 长期记忆 | [跨项目与长期记忆](superpowers/specs/2026-12-05-agent-platform-memory.md) | S17，来源、共享、召回、纠错、遗忘与质量评测 |
| 系统集成 | [MCU与Linux系统集成](superpowers/specs/2026-12-05-embedded-system-integration.md) | E18–E20，含RT-Thread/Zephyr/Yocto/Buildroot |
| FPGA与PLC工程 | [FPGA/PLC领域适配与证据](superpowers/specs/2026-12-05-fpga-plc-engineering.md) | E23/E24、AP32/AP33，离线画像/编辑/仿真先行，真实工具/许可/设备分层验证，复用工程任务与证据链 |
| Agent资源访问 | [串口/网口流与Wi-Fi](superpowers/specs/2026-12-05-agent-resource-access.md) | E10分轮交付，读写/配置/外发权限、背压/触发、取消恢复与资源候选目录 |
| 资料维护与选型 | [定期更新、库与语言选择](superpowers/specs/2026-12-05-knowledge-maintenance-selection.md) | S18，版本pin、更新影响、约束与证据 |
| 文件依赖与上下文 | [文件分类与依赖](superpowers/specs/2026-12-05-file-dependency-context.md) | E21，影响分析、最小上下文、敏感排除和并行文件所有权 |
| 系统提示词 | [原创模板与评测](superpowers/specs/2026-12-05-chipdeck-prompt-system.md) | S09，按层/角色组合，固定版本、权限边界与真实行为评测 |
| Agent能力研究 | [公开论文与配对评测](research/agent-capability-evidence.md) | 判断工具/记忆/检索/编排是否改善具体任务，保留成本与失败反例 |
| 模型直连 | [模型配置与角色绑定](superpowers/specs/2026-12-05-model-configuration.md) | S01/S02/S04，API 配置、草稿探测与发布、角色选模、用量预算和不可重放边界 |
| GitHub参与入口 | [README](../README.md)、[贡献指南](../CONTRIBUTING.md)、[旧预览说明](development/legacy-readme.md) | 区分产品规划与当前可运行代码，旧文档保留路径映射 |
| 下载与安装 | [安装/配置指南](INSTALL.md)、[GitHub发行规范](superpowers/specs/2026-12-05-github-distribution.md) | S16，公开Release、安装器/免安装包、升级卸载和按步骤实装验收 |
| 四项目集成 | [工程接入与能力复用](superpowers/specs/2026-12-05-local-project-integration.md) | E22/AP31，分轮接入现有工程、受管主机任务和逐个候选能力；原目录不整体搬入 |
| Agent模式 | [工作模式/执行方式/环境](superpowers/specs/2026-12-05-agent-modes.md) | F09/F12基础、S10完整，问答到专业工作流按能力上线，切模式不提升权限 |
| 设计来源/复审理由 | [开源参考](superpowers/specs/2026-12-05-agent-platform-references.md)、[复审记录](AGENT-PLATFORM-REVIEW.md) | 移植/许可证核对或解释某个契约时 |
| 现有产品开发 | [旧模块细则](development/legacy-wpf.md)、[ARCHITECTURE](ARCHITECTURE.md)、[CONTRACTS](CONTRACTS.md)、[旧验收](ACCEPTANCE.md) | 改已有 C#/WPF/Worker/脚本时；不作为新平台最终范围 |
| 实测证据 | [IMPLEMENTATION](IMPLEMENTATION.md) | 用日期、AP/LEG 或功能词定位对应章节；不默认整份加载 |
| 旧 WPF 历史规格 | [SPEC.md](SPEC.md) | 回溯旧版目标、退役范围与原验收编号。当前产品范围见平台总规格，需延续的旧责任见 LEG |
| 旧 WPF 历史 UI 合同 | [UI-DESIGN.md](UI-DESIGN.md) | 仅旧 WPF 启动器界面；标题已标明历史。现行 UI 见上表「现行 UI」行 |
| 旧产品专项和历史规划 | 其余 docs、较早日期的 superpowers/specs 与 plans、旧 REVIEW/完成记录 | 追溯旧实现、迁移或故障时按需读取；未勾选不等于当前待办 |

历史文档与证据保留原路径。当前规格延续旧进程保护、在范围内的工作区兼容和迁移责任。New API 与 CCS 管理、迁移接管和模型反代材料用于历史追溯。规格与实际代码冲突时，依据当前用户决定和已有证据核对。详见[旧功能责任账](AGENT-PLATFORM-LEGACY-GAPS.md)。

维护时优先更新现有负责该行为的 spec、对应计划步骤和验收；仅当形成独立模块边界时新增专题。复审发现关闭后回到实现批次，不无限追加“待完善”的平行清单。文档入口检查命令：`node scripts/check-agent-context.mjs`，仅验证导航和边界，不代替软件测试。

当前可审阅[工作台交互原型](prototypes/chipdeck-workbench/index.html)：工程/目标导航、代码/拓扑/波形/I/O、Agent协作、证据与修复复验流程。它使用本地合成数据；状态机测试已运行，浏览器因GPU进程退出在导航前受阻，尚无真实指针/响应式验收，不能当作已交付产品UI。

开发与规格复审同时进行时，按[执行规则§8.3](AGENT-PLATFORM-EXECUTION.md#83-开发期间的规格更新与影响核对)核对本轮必读输入变化，具体修订见[复审记录](AGENT-PLATFORM-REVIEW.md)。只重验受影响行为，保持原派单/证据与执行主Agent的HANDOFF进度；不因文档更新重新启动全产品规划。
