# 电路深度理解与外部证据接入设计

日期：2026-12-14。状态：设计规格，用户已确认设计方向；不表示相关能力已实现或验收。

关联：[平台总规格 §6.2、§7.2](2026-12-05-embedded-agent-workbench-design.md)、[嵌入式系统集成 §6.2–6.2.1](2026-12-05-embedded-system-integration.md)、[硬件工程 E17](../plans/2026-12-05-flash-engineering.md#e17-硬件工程解析引脚网络与有来源上下文)、[E17 KiCad 拓扑实施计划](../plans/2026-12-14-e17-kicad-topology.md)、[知识维护与在线研究 §10–11](2026-12-05-knowledge-maintenance-selection.md)、[仿真专项 §4](2026-12-05-commands-build-simulation-performance.md)。

## 1. 目标与已确认决策

Agent需要能从原理图与网表理解“有哪些器件、怎样连接、这些连接可能承担什么功能”，说明推断依据和未知项，再按需核对器件手册，并在条件完整时运行 SPICE。能力按以下顺序交付：

1. **E17：电路结构与功能语义。** 本机 KiCad 解析和 `HardwareContext` 是拓扑权威；功能解释的目标是接入平台共享 `KnowledgeService` 的可追溯 `KnowledgeClaim/KnowledgeDerivation`，不新建知识图谱、审核账本或电路真值库。当前代码树尚无对应 KnowledgeService runtime/Claim producer；在 S18/S09 owner 提供并确认共用合同前，E17 只输出非持久化候选，不写入另一套 Claim 存储。
2. **S07：器件手册参数核验。** 沿用既有资料摄取、PDF/OCR、Citation、ParameterEvidence 与 ClaimAssessment 流程。在线 API 可协助识别器件和发现原始手册，不替代手册本身。
3. **SPICE：基于冻结电路快照的模拟。** 复用既有 `SimulationService`、Profile/Session、Artifact 和 OperationJournal；仿真结果单独留证，永不升级成实测证据。

当前开发/验收环境只有一台 Windows x64 本地工作站；产品目标允许用户在多台电脑安装客户端，并通过同一产品远端资源池运行重型任务。工作站承载工作台、本地项目数据、审核以及 E17 轻量结构解析。解析以本机 CPU 为基线，不依赖 GPU；本机 CPU、内存、磁盘预算和可接受响应时间须在目标工作站实测后冻结，不把 Agent 的默认并发数当作电路任务并发承诺。本地 Agent/Host 安装包不得捆绑 KiCad GUI/CLI、SPICE 引擎、固件编译器、SDK、大型工具链或 VPS 登录密钥；本机只保留运行工作台、确定性解析、摘要、预览与审核所需的最小依赖。KiCad ERC、SPICE 和固件构建使用按需远端工具能力；不得为省去远端派发而把重型工具悄悄加入本机包。需要模型解释时，只能调用用户已绑定并授权的模型端点，按既有 EgressPolicy 和预算重新核验。远端资源池默认对每个新安装静默开通设备级身份和配额；用户无需登录或授权即可使用默认池，也无需配置 VPS 地址、节点或 SSH 凭据。无账户时，各设备各自隔离，不同步跨设备任务历史；若要同一账户跨设备恢复同一项目/任务视图，才需要可选的账户绑定。当前本机 DPAPI 凭据仍不能靠复制 `credentialRef` 自动迁移。

四台 VPS 是后续分发产品的默认远端资源池目标；当前登记和安装回执只代表开发节点，尚未通过面向用户的 E19 产品纳管。向普通用户分发时，产品控制面/任务网关承担租户身份、策略、配额、公平调度和任务路由；客户端不直连 VPS，也不携带 VPS 私钥。控制面可作为受管产品服务部署，不要求每个用户自建服务或配置 SSH。E19 生产门禁闭合后，平台按能力自动选择节点，资料、ERC、SPICE 和固件构建等默认允许的任务无需用户逐项选节点或确认。内部短时任务能力由服务端依据长期资源与数据范围策略签发，并与客户端 Host 的本地项目授权、输入摘要和 operation/run 身份绑定；任务输入、执行、产物、并发及配额按租户隔离。单个任务从输入物化到产物封存只使用一台节点，独立任务可并行，节点间不拼接 CPU/RAM/磁盘，也不把单次任务拆成跨机器子任务。E19 当前产品派发门禁未闭合，现有四台节点不得接收普通终端用户任务。用户不输入 SSH 密码或逐任务批准；若服务端节点凭据未由受管系统安全配置，服务须报告不可用，不能把密钥打入客户端安装包。新设备的基础资源池使用必须由客户端在后台完成设备身份注册和默认配额绑定，不展示账户/设备授权流程；它获得独立设备作用域。只有跨设备恢复账户级项目权限与历史才需要可选身份绑定。后台身份签发、配额或滥用控制失败时将功能标记不可用，不提示用户输入 SSH 密码或逐任务授权，也不得使用内置共享秘密。

本设计新增内部场景号 `CI-01` 至 `CI-08` 便于规格验收；不创建或重排正式 AP 编号，AP 映射由验收责任人维护。

## 2. 范围与边界

本设计定义 KiCad 原理图/网表结构理解、器件引脚语义、功能块解释、证据回溯、公开 API 候选、手册参数核验、SPICE 接入边界和 VPS 批次调度的目标范围。当前 E17 已交付的是有来源的 KiCad 导出网表薄片与逐边复核/覆盖门禁；本轮另实现受限 KiCad 9 单页原理图解析及 HardwareContext 接入，覆盖嵌入符号 pin 映射、正交 wire/label scope 和来源定位。该切片使用人工合成 fixture，尚未由真实 KiCad CLI/导出网表验证；完整多页工程聚合、跨页层级连通性、交叉比对及功能解释层仍未交付。KnowledgeService/Claim producer 是共享目标架构，不应被误认为当前代码树已有的可调用运行时。

首批解释从可验证的结构模式开始，例如电源输入与稳压、保护、时钟/复位、上拉/下拉、分压/RC、I²C/SPI/UART 连接、缓冲/电平转换、传感采集和驱动。每种模式作为有版本的规则或模型候选单独评测；列出模式不代表已支持或已验证。复杂模拟环路、稳定性、安全性、热设计、EMC、实际时序/功耗和板级连线质量必须在缺少足够依据时明确返回未知或待实测。

本设计不要求把用户原理图、完整网表、BOM、工程源文件或私有标注上传给外部 API；不要求购买服务、开通计费或启用某个供应商；不规定 SPICE 引擎选型；不把功能解释、公开 API 返回、资料 OCR、ERC、仿真或人工审核中的任何一个单独视为电路整体验证。

### 2.1 PCB 实物照片识别

支持单面照片起步，正反面分别记录原图摘要、板面、区域坐标和可读丝印。输出器件位号、芯片标记、接口及方向标识候选，允许用户点回原图核对。照片可单独使用。缺少图纸时，遮挡、模糊字样、背面和内层走线保持未知。默认不向公共检索服务发送图片。

有同版 KiCad 资料时，按板卡版本和唯一位号关联候选，分别显示照片观察、图纸连接和功能推断。位号重复、板版不明或丝印冲突时保留待复核项。照片不直接改写 HardwareContext 的已确认连接，也不能据此自动改代码或烧录。识图可独立于手册与仿真推进。

## 3. 数据流与证据等级

```mermaid
flowchart LR
    A[KiCad 原理图/网表] --> B[本机受控解析]
    B --> C[HardwareContext 拓扑快照]
    C --> D[规则/模型生成候选解释]
    D --> E[KnowledgeService Claim 与证据链]
    F[按需公开 API 研究] --> G[器件/原始手册候选]
    G --> H[S07 摄取、OCR、参数核验]
    H --> E
    E --> I[冻结上下文与模型]
    I --> J[SimulationService / SPICE]
    J --> K[仿真 Artifact 与独立结果 Claim]
```

结构事实、功能推断、资料提取、审核、仿真和实测是不同证据类别。任何结果携带来源版本、适用目标/板卡修订、输入摘要、处理器/规则/模型版本、状态和限制。派生结果因输入变更、资料撤权或器件身份变化而失效时，沿现有失效链标 stale/revoked；不得静默沿用旧结论。

### 3.1 拓扑与语义

- 当前 `HardwareContext`/KiCad 薄片记录其已解析的 component、net、pin-to-net edge、diagnostic 和来源；E17 目标能力在此基础上补充原理图对象身份、符号/引脚映射依据、sheet/层级作用域与稳定 topology revision/digest，并继续使用已有逐边复核 CAS 与 coverage closure。目标字段在实际实现前不能描述成已交付。KiCad 导出的结构化网表优先于图像识别；解析到的网络表示设计数据，不证明实物布线。
- 多页 KiCad 连接必须由 Host/Workspace authority 提供已冻结、带物理根绑定的 source-manifest snapshot；不透明 `sourceManifestRef` 本身不是文件清单，也不能授权解析器拼路径读取。snapshot 至少逐项约束 manifest digest、相对路径、文件 SHA-256/大小、root/sheet UUID 与实例路径、工程 revision 及 source scope，并在物化前复核字节和撤权状态。2026-12-14 代码盘点发现仓库尚无通用 manifest snapshot resolver，因此跨页层级连通仍是阻塞项；接口发布前所有子页/父子端口关系保持 `partial/unresolved`，E17 不复制或新造平行 source manifest。
- 功能识别读取有界 `HardwareContext` 和已登记的符号/引脚/器件映射。网名如 `SCL`、`3V3`、`RESET` 只能作为线索，不能单独证明电压、方向、接口用途或实际接线。
- 一项解释按平台共享 KnowledgeService 的 Claim/Support/Derivation 合同接入。当前代码树没有该 runtime/Claim producer，须由 S18/S09 owner 提供并确认接口后再实施持久 Claim。领域词汇所需 predicate（例如 `circuit.*`）也由该 owner 登记并版本化；它是待定义的词汇扩展，不是已存在的注册项。Claim 关联组件/net/pin 对象身份、目标与板卡 revision、`HardwareContext` digest、支持/反证 Citation、适用条件和 `KnowledgeDerivation`。不得新增一套电路 Claim 类型或旁路审核入口。
- Agent/模型可以提出 `candidate`/`inferred` 解释；抽取置信度、规则命中、多个模型意见或多 Agent 一致，都不能将其提升为 `accepted/verified`。KnowledgeService 合同可用后，服务按其审核与 `ClaimAssessmentReference` 规则处理；合同就绪前只返回非持久候选。缺少必要映射、条件或证据时返回部分解释及未知字段。

例如，若图中有 R5 从 SDA 接至名为 3V3 的网络，系统可以说明“图纸显示 R5 将 SDA 上拉到网络 3V3”；若没有可核实的器件值、网络电压与适用板卡依据，不能补写阻值、工作电压或“此 I²C 总线已正确”。

### 3.1.1 KiCad ERC 结果

E17 应通过 E19 纳管的远端 executor 对冻结的 KiCad schematic source 提供可选、独立的 ERC 检查。KiCad CLI 是 Agent 的远端工具能力，不随本机客户端安装包分发；部署固定且可识别版本的无界面 CLI，并通过节点能力 manifest 声明。任务开始前冻结最小必要 source-manifest、context digest、工具/规则版本、严重性和排除项配置；仅当长期默认资源/数据策略与 EgressPolicy 都覆盖该次输入时，才将其送往单台合格 VPS，不要求逐任务用户确认。远端报告、进程退出状态、executor 身份和时间封存为独立 Artifact 并回传校验。结果标记为 `clean`、`violations`、`blocked`、`unavailable` 或 `failed`；无合格节点或输入超出策略范围时返回 `blocked`，工具/版本不匹配返回 `unavailable`。不静默改成本机安装或另一节点执行。

`clean` 只表示该 KiCad 版本和该组 ERC 配置没有报告违规；必须显示被排除的规则与检查范围。ERC 报告按对象 UUID/sheet 定位，无法绑定的记录保留为未映射诊断，不自动改线、确认 edge 或修补原理图。ERC 不证明 `HardwareContext` 已完整、功能设计正确、PCB 满足 DRC、实物布线正确或电路已实测；KiCad PCB DRC 属于后续独立阶段。

### 3.2 手册参数与结论核验

S07 原始来源与页/区域定位保持权威。查询到数据手册后，以厂商、完整订货码后缀、封装、芯片/资料修订与板卡上下文匹配；保留参数原文、原单位、表头、脚注、温度/供电/负载条件，以及 min/typ/max、推荐值/保证值/绝对最大额定分类。OCR 模糊、资料修订不符或缺少必要条件时，不生成确定参数。

直接摘录、单位换算、公式推导、规则判断和人工核验分别记录来源与方法。KnowledgeService/公共知识契约提供并实现 `KnowledgeClaimSupport`、`EngineeringParameterEvidence` 后，只有其支持及独立检查满足契约时，结论才可作为有条件的 `supported`；来源可信度、API 结果、引用数量或模型自评不能代替语义检查。即使手册结论成立，也只说明资料在所列条件下支持该结论，不代表电路已实测符合。

### 3.3 SPICE 结果

SPICE 只能消费明确冻结且被允许的拓扑/器件值、模型库、激励、温度/初始条件和求解配置。每个 case 记录输入 `HardwareContext` digest、源 Artifact、器件映射/模型 digest、SPICE 引擎与版本、Profile digest、随机种子（若引擎实际使用）、请求参数、原始 netlist/log/waveform Artifact、实际退出状态和限制。只要求本 case 必需的拓扑边、参数和模型映射有满足现有门禁的依据；不要求全部功能解释 Claim 均 accepted 才能做离线结构浏览或仿真。若某个仿真输入依赖 KnowledgeService 参数/模型主张，则该输入必须通过其自身适用的支持与检查，缺项保持 unknown 并阻止该 case。

器件模型缺失、引脚映射不完整、网表翻译丢失对象、模型版本/许可无法确定或求解收敛失败时，返回 `partial`、`unsupported`、`failed` 或 `unknown` 及诊断；不得用通用器件模型静默替代真实器件。结果表述为“在此电路快照、模型、激励和求解条件下的仿真结果”，不能成为测量值、板卡运行证明或仿真模型之外的通用硬件事实。对照样例、解析计算或另一个模拟器可提供数值验证证据，但也不替代实机测量。

## 4. 互联网公开 API 候选

按既定 KnowledgeService/S18 `ResearchRequest` 目标合同和 S12 受控 HTTP/来源管理接入；当前代码树未交付完整 KnowledgeService runtime，不新增互联网 Agent 后台或并行数据仓库。所有公开 API 均为候选，不代表已接入、免费、免认证、适用所有用途或允许批量留存。S18 选型时重新核对官方文档、开发者协议、密钥要求、配额、缓存期限、再分发与删除规则。

| 候选 API | 对 Agent 的帮助 | 设计约束 |
|---|---|---|
| **Nexar / Octopart GraphQL** | 按 MPN/制造商查元件身份、目录字段、生命周期/供应数据及数据手册定位链接；适合作为器件消歧和原厂资料发现入口 | 需应用身份与相应访问额度。目录数据/经销商数据不是原厂电气保证值；不能因匹配名称就绑定到图纸器件。按官方条款限定查询、缓存和再分发。 |
| **DigiKey Product Information API** | 按用户选定料号查询产品详情、媒体和数据手册入口，供采购候选与交叉核对 | 需要 OAuth 与开发者批准/协议审查。仅在批准用途内按需查询、显示来源并链接回原页面；未确认许可前不将结果沉淀到 KnowledgeService 作为可复用数据库。价格和库存是带查询时间的动态信息。 |
| **Mouser Search API** | 通过料号或关键词查询产品描述、库存/价格、生命周期、替代品和数据手册链接 | 需要 API key 并遵守当期配额和使用条款；价格/库存保留查询时间，不作为器件额定参数或长期稳定 Claim。 |
| **GitHub REST API（公开仓库内容、releases、issues/PR）** | 查上游 KiCad 符号/封装库、SPICE 模型、驱动/解析器实现、测试样例和已修复问题 | 记录仓库、固定 commit/ref、路径、来源与许可证；issue/PR 讨论只是维护者线索；读到的代码/模型不能自动执行或默认复制进产品。Code Search 另有认证和限额要求。 |
| **Stack Exchange API（Electronics Stack Exchange 等）** | 检索故障案例、术语解释和边缘场景，帮助生成进一步核验问题 | 社区回答仅为线索，不是数据手册或审核结论；保存/引用遵守帖子许可、署名和 API backoff/配额要求。 |
| **Telegram Bot API（指定频道采集）** | 将用户选定、已配置采集权限的频道作为经验线索库，按频道/消息 ID、时间、原文链接保留来源 | 不是任意公开频道的全网搜索接口；仅处理明确配置且机器人可读取的频道。频道贴文、转发和讨论均为未核验线索，不能直接升级为已验证电路事实；遵守平台规则、隐私和删除要求。 |
| **GitHub Advisories、OSV、NuGet V3、PyPI JSON/Index** | 为 Agent 自身的解析器、插件、仿真工具和软件依赖提供漏洞、版本和包来源信息 | 复用 S18 依赖选型；匹配精确生态/包版本并固定文件哈希。安全提示不能自动升级或证明某个工具可用于特定电路。 |

E17 首版不调用公共 API。后续接入评估顺序按 Agent 全面能力收益排列：第一批 **GitHub REST/GHSA + OSV**，加强上游源码/工程参考和 Agent 自身依赖风险识别；第二批 **Stack Exchange + 用户指定 Telegram 频道**，提供带来源的社区经验线索；第三批 **Nexar/Octopart、DigiKey、Mouser**，再做器件目录消歧、手册定位和供应信息。NuGet/PyPI 作为依赖资料来源由 S18 统一评估，不构成电路事实来源。每个 provider 上线前仍需由 S18 复核官方条款、质量、成本、认证与保留策略；此顺序不改变领域交付顺序 E17 → S07 → SPICE，也不阻塞本机 E17、用户导入的 S07 手册或本地 SPICE 测试。无需认证的原厂手册、KiCad CLI 与本地网表解析仍优先用于结构和电气结论；找不到合适 API 时保留用户给定资料与离线流程。

### 4.1 出站、密钥与资料吸收

- 每次在线研究先冻结目的地、规范化查询、用途、scope、预算和当前 EgressPolicy；搜索词也属于外发内容。默认不发送原理图/网表/BOM/私有工程文件、主机名、日志、凭据或会话全文。MPN 若来自用户项目，按其项目隐私和现行出站策略处理；未获授权则只用本地识别或由用户自行打开供应商页面。
- API 凭据走已有 credential store 的受保护引用；不得进入 argv、环境变量明文回显、日志、Artifact 或提交。远端执行时，令牌仅由已授权 Host 网络出口代理短时使用，不复制到 VPS 文件系统或进程参数。
- 记录 provider/source ID、规范化 query digest、访问时间、来源 URI、返回的 MPN/版本、内容或响应摘要、声明许可和缓存/retention 决策。不能保存的动态字段只作本次显示，不创建持久 Claim。
- API 返回的 datasheet URL 只是 locator。S07 需核对其解析目标、厂商身份、完整器件变体、文档版本、字节摘要与许可，随后从原始来源摄取并建立 PDF 页/区域 Citation。零件目录中的简要描述不替代原厂手册。
- 网络失效、限流、空结果、API 计划不含目标器件、身份候选冲突或条款不允许留存时，研究返回 `partial/limited/offline/failed` 和缺项；E17 本机解析与已有引用继续可用，不借其他站点静默补数。

## 5. VPS 能力分工

四台 VPS 是后续产品默认远端执行资源池的目标，不表示当前开发节点已可服务终端用户。KiCad CLI/ERC 按需部署到通过 E19 纳管的远端节点，不需要完整桌面 GUI，也不随本机 Agent 客户端打包。固件构建沿用既有 BuildPlan/BuildService/E19 executor，统一采用 `remote-preferred`：优先在通过目标工具链、OS/架构、许可、容量和隔离核验的 VPS 执行；符合默认策略的任务由平台自动选节点，不要求逐任务确认。不得由 E17 新建第二套调度器或本地编译器打包。现有节点登记或 SSH inspect 回执只证明其中明确覆盖的身份/可达性/基础工具项，不证明已获产品环境纳管、安装了 KiCad CLI/固件 toolchain/SPICE，具备特定模型/许可或可承载终端用户工作负载。产品节点选择须有 E19 当前服务/节点身份绑定、受信 manifest、任务所需工具/许可与容量证据、租户隔离和并发/配额能力、取消/恢复能力；用户已声明的默认任务范围通过策略自动准入，策略外数据不自动扩大范围。证据任一过期或不匹配即不 eligible。选择使用固定主机身份、OS/架构、工具版本与摘要、已声明模型支持、CPU/RAM/存储余量、许可和网络出口等当前证据，不凭主机名、静态标签或上次成功结果推定。

| 节点候选 | 可评估任务 | 进入产品调度前的门槛 |
|---|---|---|
| `jdcloud` | ESP32、STM32 固件主构建节点候选 | 按目标核实工具链和峰值资源，满载或离线时仅对尚未派发的任务选择备用节点。 |
| `us` | 依赖缓存、备用构建 | 核实来源与许可，身份绑定未闭合前不得产品派发。 |
| `lima` | 轻量查询与控制面候选 | 核实队列持久化、并发配额与恢复能力。 |
| `tencent-hermes` | KiCad、ERC 和 ngspice 候选 | 核实节点身份、工具版本、模型许可、隔离和回收，身份未闭合前不得产品派发。 |
| 任一满足任务 manifest 的节点 | 适配目标的固件构建候选 | 必须另行证明准确工具链/SDK、OS/架构、依赖来源与许可、构建峰值容量、隔离及恢复能力；当前不能据节点盘点推定任何 VPS 已具备资格。 |

KiCad ERC 任务按能力选择单台安装了固定版本 `kicad-cli` 的节点；不为了 ERC 预先将工具铺到所有 VPS。节点身份、工具摘要或 source-manifest 不匹配时拒绝运行；需要并行时，将相互独立的 ERC case 分别派给合格节点，每个 case 始终只占一台节点。固件构建也按既有 BuildPlan 选择满足目标 toolchain/OS/许可的单台 executor；独立构建可并行，单个构建不跨节点拼接 CPU、存储或工作目录。E17 不新建调度器或构建服务，复用 E19 与现有 BuildService 合同；E19 尚未验收的节点/工具链保持 blocked。

单个资料批次、仿真 case、ERC case 或构建计划只选一台节点执行，独立任务可并行。节点没有所需 engine/model/toolchain/license/capacity 时，拒绝或按既有策略排队/改派到另一个合格单节点；不能降低模型精度、拼接机器资源或把排队视为已执行。原理图权威解析始终在受控本机 E17 worker；远端 ERC/固件构建/OCR/检索/仿真经产品控制面接收满足默认策略的最小化冻结输入，用户不逐项批准；执行按租户隔离并受并发/资源配额限制。回传结果先校验 digest、租户/任务身份、大小和许可，再进入既有用户侧 Artifact/OperationJournal 流程。

### 5.1 远端执行与轻量 Agent 强约束

本节是 E17、S07、SPICE 及固件构建跨层实现的强制合同。它约束本机 Agent 包、Host 派发、远端输入和结果接收；与本节不符的实现不得进入产品派发或验收。

#### 1. Scope / Trigger

KiCad ERC、SPICE、固件构建和批量资料处理属于重型操作，产品策略为 `remote-preferred`。本机只负责权限与项目权威、轻量确定性拓扑解析、受限摘要、预览、审核和 UI/CLI；KiCad 原理图/网表解析不依赖模型或 VPS，远端不可用不阻断该轻量路径。Agent 只读取当前任务需要的有界 `HardwareContext` 摘要和对象引用，不因单次提问常驻或默认装载完整原理图、网表、BOM 或整个工程。

#### 2. Signatures

- 固件构建复用嵌入式系统集成规格中的 `SystemBuildRequest`、冻结 `SystemBuildSet`、子 `BuildPlan` 与 `executorRef`；不得创建电路专用构建或调度 API。默认策略远端优先，本机执行必须通过现有本地 executor 选择合同在冻结预览中明确呈现。
- ERC 必须是显式 `hardware.erc` 计划/操作，不得由只读 `hardware.inspect` 隐式启动。请求至少固定 `sourceManifestRef`、`hardwareContextDigest`、`ercConfigRef`；冻结计划另含 `executorRef`、KiCad CLI 版本及工具摘要、规则/严重性/排除项、输入清单摘要与适用的默认资源策略版本。Host 对每个运行派生短时、有界、单次使用的内部 `run capability`；它是执行合同，不要求用户逐任务批准。输出为带状态的 `OperationReceipt` 和报告 `ArtifactRef`，不得接受任意 shell、自由路径或调用方指定 PATH。

#### 3. Contracts

- 本地产品包不得携带 KiCad GUI/CLI、SPICE 引擎/大型模型库、固件编译器、SDK、E19 Linux helper 或远端密钥。远端 helper 按 E19 固定版本、摘要、启动 manifest 和受控安装合同单独部署；没有 helper/manifest 不得改走裸 SSH 命令。
- Host 在派发前冻结项目/worktree/source manifest、源文件字节摘要、context digest、工具与规则版本、输出范围、资源/时限预算、目标节点及数据传输摘要。只物化该任务必要文件；源文件、模型、依赖下载须分别受当前权限、许可和 EgressPolicy 控制。模型提示默认只接收有界摘要及必要证据引用。
- 单次 ERC、SPICE case 或固件 `BuildPlan` 绑定单一节点和独立 Operation/run 身份。只有已冻结为互不冲突输出的独立子计划才可并行；禁止跨节点合并 CPU/RAM/磁盘或共享可变工作目录。
- 远端结果记录 `status`、`operationId`、`executorRef`、输入/工具/规则 digest、开始/结束时间、退出信息、受限日志引用和报告 Artifact 摘要。回传先核验任务/节点身份、输入摘要、摘要算法、字节上限及许可，再导入现有 ArtifactStore/OperationJournal。

#### 4. Validation & Error Matrix

| 条件 | 必须结果 | 禁止行为 |
|---|---|---|
| E19 服务/节点身份、签名 manifest、租户隔离、并发配额、停止/恢复或产品派发门禁未闭合 | `blocked`，不传输入、不创建远端 run | 裸 SSH 执行、把探测回执当产品授权 |
| 没有满足 toolchain/OS/架构/许可/容量的节点，或数据超出默认策略范围 | `blocked` 并列出缺项 | 逐任务弹出授权提示、静默在本机编译/仿真或改派未经核验节点 |
| source/context、配置、规则或执行器在预览后变化 | `PreviewStale`/`SourceChanged`，需重新预览 | 使用旧授权或旧产物继续执行 |
| KiCad CLI/编译器版本或 digest 与冻结值不符 | `unavailable`，任务未启动 | 自动升级、换同名工具或改变 build configuration |
| 远端断连、超时、取消未确认或回执未知 | `unknown`/`recovery-required`，保留原 claim/reservation | 假报完成、换节点重跑同一 run、释放占用 |
| 回传 Artifact 的任务身份、摘要、大小或许可校验失败 | `failed`，隔离产物并保留诊断 | 导入当前结果或覆盖上一份有效 Artifact |

#### 5. Good / Base / Bad Cases

- **Good:** 用户在工程默认范围内运行固件构建；Host 冻结计划后自动选择身份与目标 toolchain 均合格的 VPS，无逐任务确认；只发送默认策略允许的最小源码 manifest，产物与日志按摘要回传并可复核。
- **Base:** 当前 E19 产品派发仍未验收，故即使本机能 SSH 到候选 VPS，ERC/编译请求也返回 `blocked`；本机 KiCad 结构解析、摘要和审核仍可工作。
- **Bad:** VPS 不合格或失联后，客户端自动调用本机安装的 KiCad/编译器继续任务，或把整个工程连同凭据复制到任一 VPS。

#### 6. Tests Required

- 构建产物清单/安装包检查断言本机包不包含 KiCad、SPICE、固件 toolchain/SDK、helper、SSH 密钥或可复用的共享服务密钥；纯本机解析在离线、无模型、无 VPS 时仍可成功。
- 默认重型任务选择为远端优先；符合长期策略的任务自动派往合格 VPS，不弹逐任务确认；本地执行只能由明确冻结覆盖选择。无合格 VPS、输入超出默认策略、E19 未验收、输入/节点身份漂移、工具错版、超容量、取消未知和错误 Artifact 均验证不会静默回退或伪报成功。
- 并发测试断言一个 case/run 只绑定一个节点；仅不同、冻结且输出互不冲突的计划可并行。ERC `clean`、`violations`、`blocked`、`unavailable`、`failed` 分别验证原始 JSON 报告、摘要、范围和退出信息被正确留证。

#### 7. Wrong vs Correct

**Wrong:** 把 KiCad/编译器打进 Agent 安装包；`hardware.inspect` 顺便运行 ERC；远端不可用时悄悄在本机执行；只凭 CLI exit 0 标记电路通过。

**Correct:** Agent 从本机轻量解析得到有界、可追溯的 `HardwareContext`；符合工程默认范围的 `hardware.erc` 或固件 `BuildPlan` 经 Host 冻结后自动选择一个符合能力的 E19 executor，按内部短时 `run capability` 派发，不向用户弹出 SSH 密码或逐任务授权。回传 Artifact 经 digest/租户/身份/容量校验后按独立证据状态展示。门禁未完成时明确 blocked，轻量解析不受影响。

## 6. 分阶段交付与验收场景

仿真完成后，Agent 与用户必须能看到同一份经校验的结构化结果，包括仿真条件、信号、数值、单位、来源与诊断。直流工作点报告标明温度、节点电压和有符号支路电流。部分、失败和来源未验证的日志须明确区分，禁止作为实测值。

阶段之间保留各自 Artifact、方法版本和状态；后阶段可以引用前阶段结果，但不得改写其证据类别。场景仅供 spec 自审，正式 AP 映射另行登记。

| 场景 | 通过条件 | 关键反例 |
|---|---|---|
| CI-01 · 拓扑还原（E17） | 固定 KiCad 项目中元件、pin、net、跨 sheet identity 与原始来源逐项匹配人工真值；source/context digest 固定；缺失对象显式报告 | 同名网误拼、符号多单元映射错、缺页/未知符号被填成空网或确定连接、旧板 revision 混入当前视图。 |
| CI-02 · 功能解释（E17） | 对固定电源/复位/接口/模拟前端样例输出有界功能 Claim；每项能回到组件/引脚/网络和对应来源、适用条件及派生版本；充分证据不足时保留 unknown | 单凭网名或封装猜电压/方向；模型置信或多模型一致直接设 accepted；边未审核、覆盖不全或来源撤权后仍可供计划使用。 |
| CI-03 · 外部元件查询 | 用户授权按 MPN 查询后能区分精确匹配/候选/无结果，显示来源、访问时间、限制和原厂手册链接；凭据不会进入日志/Artifact | 近似 MPN 自动覆盖器件身份；API 不可用时假造字段；受限分销数据被导入长期索引或未授权批量外发。 |
| CI-04 · 手册参数核验（S07） | 对固定原厂 PDF 人工标注输入，参数值/单位/min-typ-max/评级/表头/脚注/条件与具体 variant 一致，准确定位页/区域，并按既有 Claim Check 规则留下状态 | µA/mA、负号、封装后缀、脚注、温度/供电条件错误仍标 verified；OCR 模糊值被静默修补；把参数核验说成实测。 |
| CI-05 · SPICE（SimulationService） | 固定拓扑/器件/模型/激励/Profile 后产出可回放 Artifact 和诊断；用已知电路/解析结果或冻结参考按信号、单位、时间域和容差核对 | 缺模型却以通用模型冒充、输入过期、收敛失败沿用旧波形、只看截图即判通过、模拟值标成 bench measurement。 |
| CI-06 · VPS 单节点与并行批次 | 两个独立 case 被调度到分别满足冻结能力要求的单节点并行执行；各自有 operation/claim/lease、隔离结果和可追溯摘要 | 单 case 跨机拆分、共享写目录、能力过期仍运行、身份不明节点接收秘密/项目数据、取消后声称节点已停止但无权威回执。 |
| CI-07 · 隐私/离线与限流 | 断网、API 限流、密钥撤权、许可禁止缓存、红irection/目标校验失败时返回明确 partial/blocked 并保留本地 E17 能力 | 将项目全文作为搜索词、向不明重定向发送凭据、无限重试、未知结果被写为确定 Claim。 |
| CI-08 · 端到端知识一致性 | UI、CLI、Agent、检索和仿真均引用同一目标/板卡/HardwareContext/知识 revision；source 更新或撤权使旧 Claim/plan 按现有规则失效 | 组件显示来自新板卡、Agent 引用旧 Claim、仿真使用新模型却仍引用旧 Profile，或撤权后旧备份使结论复活。 |

量化准确率阈值、样本分层、置信区间、最低样本数、provider 质量/成本目标与 SPICE 参考基线必须由负责 E17/S07/S18/Simulation 的 owner 在独立测试前冻结；数据不足时标 `unverified`，不可将规格样例或合成夹具说成实测通过。

## 7. 停止条件与实现交接

- E17 未交付时，保留现有网表结构解析、来源与复核能力；不把“功能理解”作为已存在能力展示。
- S07 或可用原始手册缺失时，结构解释可继续，但所有需器件参数支撑的 Claim 保持待核；不复制 OCR/引用实现、不让模型补齐参数。
- 公开 API 未选型/不可用/许可不符时，使用用户给定的原厂手册和本地知识缓存；不影响本机拓扑解析。
- SPICE 引擎、器件模型或单节点 capability 未通过验证时，不运行/不派发相应 case。仿真失败与硬件证据不足均保留原状，不生成成功或实测声明。
- E19 节点身份、资源和恢复门禁未通过的 VPS 不接收产品任务。尤其 `us` 与 `tencent-hermes` 的身份/别名问题关闭前，不派发到这两台节点。

实现保持已确认的 E17 → S07 → SPICE 顺序；S18 provider 选择/许可审查仅作为在线查询的独立前置，可与离线工作并行，在线 API 不可用不阻断本机能力。S18 在线研究复用既有 ResearchEvidence 与 S12 网络/来源策略。实际 SPICE 引擎、模型许可和四台节点的精确 capability 仍是实现前置核验项，不在本设计中锁定。
