# FPGA 与 PLC：共享工程流程、领域适配与可核对证据

日期：2026-12-05。状态：新增范围，待实现、待验证。执行包为[E23/E24](../plans/2026-12-05-flash-engineering.md)，验收为[AP32/AP33](../../AGENT-PLATFORM-ACCEPTANCE.md)。本专项扩展现有平台，不改变Pi/Host技术栈或当前HANDOFF实施批次。

## 1. 产品范围与分层交付

MCU、Linux、FPGA、PLC共用“工程画像→任务规划→受控执行→分层验证→故障定位→修复复验→经确认的经验沉淀”。工程身份、文档/ChangeSet、文件依赖、任务/权限/预算、OperationJournal、Artifact与证据适用性使用原服务；领域流程和结果类型分别建模。新增芯片、器件、控制器或工具适配器都必须接入该流程，不能仅增加一个自由终端命令或独立成功徽章。

FPGA覆盖RTL编辑/审查、testbench、仿真、综合、布局布线、时序/资源分析、bitstream生成、受控下载及片上调试。PLC覆盖工程/任务/POU理解、I/O映射、逻辑编写/审查、仿真、变量监控及受控部署。软件逻辑或仿真正确不等于机械设备运动安全；下载成功也不等于现场联锁、接线、停机或设备运行安全已验证。

优先接入五项已有工程闭环：MCU/Linux/FPGA/PLC联合诊断；延迟/通信/恢复需求到可审阅测试的映射；FPGA时序/CDC和PLC扫描周期等约束；协议解码/联调/故障/隔离回放；带工具版本、器件/接线、实例、测试与限制的工程包。固件签名/更新/回退/漏洞检查及产测/校准/现场复现的后续扩展沿总spec路线，本专项不新增IDE、EDA或制造执行内核，也不据此获得密钥、设备输出或安全逻辑操作权。

| 子交付 | FPGA E23 | PLC E24 | 完成边界 |
|---|---|---|---|
| A | 离线画像、RTL/约束/testbench关系与ChangeSet | 离线画像、POU/任务/I/O关系与ChangeSet | 原始格式/字节保真、权限/依赖/版本和正反例；未运行工具不称可构建 |
| B | 经核对引擎的RTL仿真、断言/波形/复现 | 经核对引擎的逻辑仿真、扫描周期/刺激/变量轨迹 | simulation独立证据；解析fixture不算真实仿真 |
| C | 真实厂商工具综合→布局布线→时序/资源→bitstream | 真实厂商工具校验/编译→可部署产物/变量符号 | 实际工具、许可、工程/目标及输入输出身份；缺任一保持受阻 |
| D | 指定器件下载与片上调试实测 | 指定控制器部署、只读变量监控及恢复实测 | 明确设备/现场条件、原授权和真实回执；A/B/C不关闭D |

每包整体验收至少有一个明确型号/版本组合完成该领域全链路。候选目录覆盖市场上的主流、新兴及遗留生态，允许持续登记新架构、新产品线和新版本。每项发布能力以精确组合和操作实测为准。工具、SDK、许可和设备按实际环境登记并核验。

### 1.1 支持矩阵与操作可用性

`DomainSupportEntry`按领域、adapter及合同版本、工程格式及版本、语言或方言、工具身份、运行环境、目标和具体操作匹配。运行环境包括ChipDeck Host和实际工具执行环境各自的OS/CPU架构，以及工具依赖的运行时与驱动版本。工具身份包括供应商、产品、edition、版本/build、调用接口版本及所需许可类别或功能。语言或方言包括标准版本及可用子集。目标引用公共契约的版本化`HardwareTargetIdentity`及`HardwareCatalogSnapshot`。FPGA/CPLD精确到完整part/order code及后缀、器件类别、package/pinout、speed和temperature grade、silicon stepping/revision、所需器件支持数据库/包与板卡/BOM版本；涉及连接时加入实际编程器、驱动、协议、IDCODE/chain身份及配置存储目标。PLC精确到控制器/CPU完整厂商料号、硬件修订、firmware、runtime及宿主OS/CPU、设备描述/库版本；模块化PLC另绑定有序槽位/位置上的每个I/O/通信/功能模块原始订货码、硬件/固件修订与设备描述版本。涉及连接时加入协议、角色和接口版本。不涉及某维度的操作按合同明确标为不适用。例如通用语言仿真可对指定引擎和语言版本验证，器件原语、加密IP及门级时序模型则需要对应工具和模型证据。目录的识别状态和操作支持状态分离，目录中有型号不能据此生成`verified`记录。

| 操作状态 | 判定与执行 |
|---|---|
| `verified`（已验证） | 精确组合在该操作有通过的证据。实际执行还需复验当前依赖、许可、目标、权限和相应前态。 |
| `unverified`（未验证） | 候选、版本未知、超出已验证组合、证据已失效或尚无实测。展示缺少的版本或证据，保留可独立验证的只读识别。 |
| `blocked`（受阻） | 存在适配路径，当前缺工具、许可、宿主、驱动、硬件、获准接口或其他前置。记录具体原因、历史证据及复验条件。 |
| `unsupported`（不支持） | 当前适配器、厂商接口或产品范围明确排除该操作或该组合。显示依据和可用的厂商手工路径。 |

项目总览从子操作派生“部分支持”，状态和授权仍以各子操作为准。`capabilities`分别展示证据结论与当前可用性。例如历史上已验证的综合操作在本机许可失效时显示「当前受阻」，保留历史引用。已知品牌、器件架构、工程扩展名、相近版本、PC可执行文件或第三方生态兼容列表均不能自动填充已验证结果。允许发布的版本集合由实际证据明确列举。未知或不匹配的版本在工具调用、工程回写和设备操作前拒绝，仍可按已验证的只读合同保留原工程、查看元数据和选择官方导出。工具、目标、adapter、库、格式或证据变化建立新记录和适用性结论，历史证据随原组合保留。

### 1.2 FPGA 架构与工具覆盖

目标画像分别登记逻辑器件架构与工程输入。目标类别包括CPLD与传统FPGA、低功耗或非易失配置器件、通用SRAM FPGA、带高速收发器/DSP的器件、带硬处理器的SoC FPGA及带专用加速单元的自适应SoC。SoC的硬核处理系统（如Arm或RISC-V）、可编程逻辑、PS–PL接口、引导与软件产物分别绑定。MicroBlaze、Nios系及RISC-V软核等候选按实际IP、CPU ISA、子工程、BSP、启动/内存映射与构建链登记。软核ISA和Host CPU架构各有独立字段。

语言能力覆盖Verilog、SystemVerilog、VHDL及混合语言，按版本和语法子集分别验证解析、编辑、仿真和综合。HLS或Chisel/Amaranth等生成器按版本、输入、生成RTL及source map独立登记。仿真候选可包含Verilator、Icarus Verilog、GHDL及厂商/商用仿真器，每项分别声明行为级、门级、厂商原语、时序标注和混合语言的已验证范围。开源综合/布局布线路径分别锁定Yosys、nextpnr等工具、架构后端和器件数据库。RTL仿真、综合、布局布线、静态时序分析（STA）、资源报告、CDC/RDC、bitstream、易失配置、持久配置、校验及片上采集都是独立操作。约束解析和生成逐项绑定XDC、SDC、QSF、LPF、PDC等实际方言与版本。 [Verilator](https://www.veripool.org/verilator/) · [Icarus Verilog](https://steveicarus.github.io/iverilog/) · [GHDL](https://ghdl.github.io/ghdl/)。testbench框架、语言服务、开源下载与波形查看另有候选（cocotb、VUnit、slang、svls、Verible、openFPGALoader、Surfer），见[开源参考记录](2026-12-05-agent-platform-references.md#engineering-resource-candidates)，同样缺省为`unverified`。

下表的器件族、工具与入口供选型和排期使用。每行在确认具体产品、版本、edition、设备包、Host和合法许可后拆成操作记录，候选缺省为`unverified`。

| 厂商或生态 | 候选覆盖对象 | 工具及官方资料入口 |
|---|---|---|
| AMD / Xilinx | Spartan、Artix、Kintex、Virtex、Zynq、Versal及需单列的遗留器件 | Vivado。按系列另核对遗留工具，以及SoC的软件链。 [Vivado发行说明及器件清单](https://docs.amd.com/r/en-US/ug973-vivado-release-notes-install-license/Supported-Devices) |
| Altera / Intel FPGA | MAX、Cyclone、Arria、Stratix、Agilex与各自SoC型号 | Quartus Prime各edition、实际器件支持包与SoC软件链。 [Quartus Prime](https://www.altera.com/products/development-tools/quartus-prime) |
| Lattice | iCE40、ECP5、MachXO系列及Nexus、Avant器件 | Radiant、Diamond或遗留工具按器件核对。 [Radiant](https://www.latticesemi.com/latticeradiant) · [Diamond](https://www.latticesemi.com/latticediamond) |
| Microchip / Microsemi | IGLOO2、SmartFusion2、PolarFire、PolarFire SoC等 | Libero SoC及独立的编程器/调试路径。 [Libero SoC](https://www.microchip.com/en-us/tools-resources/develop/fpga-and-pld/libero-soc-design-suite) |
| 国产FPGA | 高云GW系列、安路EG/EF系列、紫光同创各器件系列等 | 分厂商登记Gowin EDA、Tang Dynasty、Pango Design Suite及官方器件/版本资料。 [高云](https://www.gowinsemi.com/en/) · [安路](https://www.anlogic.com/) · [紫光同创](https://www.pangomicro.com/) |
| 其他厂商与开源路径 | Efinix Trion/Titanium，以及开源后端明确支持的器件 | Efinity或按后端独立核验的Yosys、nextpnr组合；开源下载候选openFPGALoader。 [Efinity](https://www.efinixinc.com/products-efinity.html) · [Yosys](https://yosyshq.readthedocs.io/) · [nextpnr](https://github.com/YosysHQ/nextpnr) · [openFPGALoader](https://github.com/trabucayre/openFPGALoader) |

### 1.3 PLC 架构、语言与工程生态覆盖

目标画像区分机架或一体机PLC、模块化PLC、运动控制或过程控制系统、具冗余或安全功能的控制器、工业PC及软PLC。工程IDE、硬件CPU/firmware、软PLC runtime、runtime宿主OS/CPU（例如Windows或工业Linux上的x86-64/Arm）、I/O总线和设备拓扑分别登记。CPU或runtime同源的OEM控制器按厂商的设备包、许可证和支持接口核验。运行在工业Linux上的周期任务、抖动、硬实时能力、I/O刷新与控制器重启恢复按具体环境实测。

IEC 61131-3的ST、LD/LAD、FBD、SFC按标准版次与厂商方言逐项登记，遗留IL/STL/AWL、厂商SCL、过程控制CFC及扩展块另列。登记保留数据类型、定时器/功能块语义、任务调度、初始/持久变量、设备映射、图形布局和软件库边界。PLCopen XML、厂商XML/工程导出、文本POU和专有工程容器分别登记格式版本与能力。标准格式导出须注明设备树、厂商库、图形、变量地址和安全签名的实际覆盖。可解析、可编辑、可导入/导出、可编译、可模拟、可只读watch、可下载、可分步校验分别保留状态。 [IEC 61131-3](https://webstore.iec.ch/en/publication/68533) · [PLCopen XML](https://www.plcopen.org/standards/xml-echange/)

| 厂商或生态 | 候选控制器/runtime | 工具及官方资料入口 |
|---|---|---|
| Siemens | SIMATIC S7-1200/1500及遗留S7-300/400，标准与安全CPU分别登记 | TIA Portal/STEP 7、相应版本PLCSIM、官方导出或Openness接口分别核对。 [TIA Portal](https://www.siemens.com/en-us/products/tia-portal/) |
| Rockwell Automation | ControlLogix、CompactLogix及需独立登记的Micro800/遗留产品 | Studio 5000 Logix Designer、对应可用的仿真环境，Micro800按Connected Components Workbench核对。 [Studio 5000 Logix Designer](https://www.rockwellautomation.com/en-us/products/software/factorytalk/designsuite/studio-5000/studio-5000-logix-designer.html) |
| Mitsubishi Electric | MELSEC iQ-R/iQ-F及Q/L/FX遗留系列 | GX Works3、GX Works2按具体系列和格式版本核对。 [GX Works3](https://www.mitsubishielectric.com/fa/products/cnt/plceng/smerit/gx_works3/index.html) |
| Omron | Sysmac NJ/NX及CJ/CP遗留系列 | Sysmac Studio和CX-Programmer分别核对。 [Sysmac Studio](https://automation.omron.com/en/us/products/family/SYSMAC%20STUDIO) |
| Schneider Electric | Modicon M340/M580及M241/M251/M262等 | EcoStruxure Control Expert和Machine Expert分别核对。 [Control Expert](https://www.se.com/ww/en/product-range/548-ecostruxure-control-expert/) · [Machine Expert](https://product-help.schneider-electric.com/Machine%20Expert/V2.2/en/) |
| Beckhoff | CX和工业PC上的TwinCAT PLC runtime | TwinCAT XAE工程环境、XAR运行环境和ADS接口分别核对版本、平台和能力。 [TwinCAT](https://www.beckhoff.com/en-en/products/automation/twincat/) |
| CODESYS及OEM | 授权OEM控制器、Control SoftPLC及工业Linux设备 | Development System、实际runtime、目标设备描述和许可证分别核对。 [CODESYS Development System](https://www.codesys.com/products/engineering/development-system.html) |
| 国产PLC | 汇川、信捷等小型、模块化或运动控制系列 | 按产品系列核验厂商工程工具、固件、官方导出和在线接口。 [汇川](https://www.inovance.com/) · [信捷](https://www.xinje.com/) |
| 其他软PLC及工业Linux | OpenPLC、Beremiz、后续厂商或用户自有runtime | 登记工程链、运行时版本、宿主、实时调度、I/O驱动及许可。OpenPLC候选固定到现行v4的runtime与editor仓库（v3已停止维护），开源协议实现与离线解码候选见[开源参考记录](2026-12-05-agent-platform-references.md#engineering-resource-candidates)。 [OpenPLC Runtime v4](https://github.com/autonomy-logic/openplc-runtime) · [Beremiz](https://beremiz.org/) |

通信按协议版本、角色、传输、设备身份、地址/数据语义、安全模式及操作登记。候选包括Modbus RTU/TCP、OPC UA、PROFINET、EtherNet/IP/CIP、EtherCAT、ADS与厂商协议。工程上下载、在线watch、协议只读采集和离线解码/回放各以独立证据登记。部署需额外绑定设备程序/firmware、工程接口、版本和审批。具安全功能的CPU、驱动器、冗余对与现场总线安全功能另记范围，按§6处理受限操作。开源协议实现与离线解码候选（node-opcua、pymodbus、tshark）见[开源参考记录](2026-12-05-agent-platform-references.md#engineering-resource-candidates)，每种协议的decode、integration、fault、replay能力仍分别登记。

### 1.4 多厂商交付顺序

沿E23/E24的A–D推进。A先收敛通用文件、离线画像、保真导出及未知版本行为。B分别选一个可复现的开放语言/运行时路径和有条件的厂商仿真路径，按实际引擎和模拟范围发布。C/D优先选择用户目标明确、官网确认接口、已有合法工具和可用试验台的各一组FPGA与PLC组合，打通相同项目的阶段证据。其余产品线按目标需求、版本/许可、可测性和设备可用性分批增加，每批登记操作、未通过分支与来源。工具或设备缺失的行保留可交付子操作。候选优先次序由E23/E24执行时的环境盘点确定。

新增器件、语言、工具、runtime或协议走已有版本化adapter、注册和协商边界。发布时随工程包和S16提供可查询的矩阵快照与证据链接，让用户按具体型号、软件版本、OS和任务检索。混合项目与跨供应商验证按§8交接。

### 1.5 官方资料、调用接口与许可

适配清单引用具体工具发行说明、支持器件或控制器列表、OS/CPU支持、许可证功能、工程格式版本、接口文档和协议规范。每条来源记录链接、文档编号或版次、适用范围及核验日期。上述目录页用于定位材料，操作实测以§8证据为准。工具的CLI、SDK或自动化API只使用经核实的版本化调用。只有官方手工导出可用时记录人工步骤和导出物来源。工具、SDK和许可证的获取和安装由用户经厂商渠道处理。平台探测相应依赖与许可状态，凭据沿原授权存储。

## 2. 唯一所有者、版本化Schema与接入边界

复用[工程生命周期](2026-12-05-agent-platform-project-lifecycle.md)、[公共契约](2026-12-05-agent-platform-contracts.md)§10/11/23、[构建与仿真](2026-12-05-commands-build-simulation-performance.md)及[文件上下文](2026-12-05-file-dependency-context.md)。新字段由原owner以新的精确ApiContractRef/schema版本登记、协商和校验，保留旧合同字节，不给六类MCU工具链枚举塞占位“FPGA编译器/PLC编译器”。旧客户端不能理解新领域时明确unsupported，只读保留历史，不降级为MCU或丢字段重存。

| 能力 | 原owner/适配入口 | 本专项增量 |
|---|---|---|
| 工程画像/编辑/文件上下文 | WorkspaceService、DocumentService、FileService | FPGA/PLC profile及有来源图边；所有保存、代码生成、导入修改走原ChangeSet |
| 离线构建与报告 | BuildService、Host受管进程 | FPGA综合/实现和PLC编译adapter，引用原BuildPlan/BuildResult/诊断映射 |
| 领域仿真 | SimulationService及Host引擎进程 | 独立FPGA/PLC profile schema和刺激/断言结果；不伪造MCU chip/firmware字段 |
| 下载/部署/监控 | DeviceService、HostAuthority/claims | 目标身份、代际、设备写入/只读监控adapter，仍走原Journal |
| FPGA片上调试 | DebugService的领域adapter | probe配置、触发、采集及信号映射；不伪造成CPU断点/寄存器 |
| 任务/知识/经验 | 原S10任务树、KnowledgeService、MemoryService | 冻结验证方法、来源/版本核对、失败定位与经确认记忆候选；不自建审查或经验库 |

构建合同分层沿同一BuildService/BuildPlan：MCU保留原`EnvironmentProfile`已发布语言/产物合同；FPGA/CPLD、PLC分别消费E03发布的新`EnvironmentProfile.domain`判别分支。该分支显式绑定语言/方言引用、目标/工具/许可和领域artifact capability，计划内BuildPlan引用对应profile/schema摘要与真实输入证明。新schema由E03作为Environment/Build原owner发布ApiContractRef并提供双端正反例；本专项不在fpga.ts/plc.ts嵌套对象里私自扩展或重定义通用EnvironmentProfile，也不要求E03反向依赖E23/E24实现。新消费者未协商该合同即unsupported，不改旧strict MCU字节。FPGA和PLC必须保持各自language/artifact语义：VHDL/SystemVerilog不能标成c-cpp，bitstream/timing/CDC和厂商PLC程序/符号也不能塞进ELF/BIN通用格式来表示能力。

新领域合同放`packages/contracts/src/{fpga,plc}.ts`，导入已有ImmutableReference、ProjectRootBinding、ToolIdentity、Artifact引用、CommandEnvelope和EngineeringEvidenceSubject。以下是必须实现并由运行时Schema约束的字段；表中“引用”必须固定id/版本（该类型要求时）/digest，不能只用可变路径或当前选中对象。

| 记录 | 必需字段及校验 |
|---|---|
| FpgaProjectProfile | id/revision、domain=`fpga`或`cpld`、projectId/worktreeId/rootRevision/sourceManifestRef、adapterContractRef、vendor/projectFormat、工具/环境引用、公共`targetIdentityRef`、`catalogSnapshotRefs`及可选`boardIdentityRef`、RTL语言及版本/top、sourceSetRef、testbenchSetRef、constraintSetRef、IP清单引用、构建configuration；快照集合必须精确包含目标身份和可选板卡身份所引用的目录，不能遗漏或混入其他目标的目录；身份需区分可编程逻辑类别、完整order code、die/part、package/pinout、speed/temperature grade、stepping及板卡revision/BOM；缺字段显式unknown，不能猜pin或速度等级 |
| PlcProjectProfile | id/revision、domain=`plc`、同一工程绑定/源码引用/adapter合同、vendor/projectFormat/schemaVersion、工具/环境引用、公共`targetIdentityRef`、`catalogSnapshotRefs`及可选`boardIdentityRef`、完整控制器CPU订货码/硬件revision/firmware/runtime、模块栈和各自槽位/订货码/硬件与固件revision/设备描述、POU/库/任务清单、语言能力、I/O映射引用、retained/persistent变量策略、目标configuration；快照集合必须精确包含目标身份和可选板卡身份所引用的目录，不能遗漏或混入其他目标的目录；语言ST/LD/FBD/SFC等逐种声明读/编辑/编译/仿真能力 |
| DomainSimulationPlan | domain=`fpga`/`cpld`/`plc`、profileRef、sourceManifestRef、engine/adapter/model引用、top或POU入口、testbench或刺激/初态引用、seed/时间域/虚拟时限/墙钟时限、必需断言及预期发现数、最大日志/波形字节、输出根、ValidationPlan/subject引用；每种domain使用独立discriminated payload，不借旧MCU profile的空字符串过schema |
| FpgaImplementationPlan | profileRef及同domain FPGA `EnvironmentProfile`引用、原BuildPlan引用、准确target、RTL/约束/IP输入摘要、所需stages、固定实现seed/策略、timingRequirementsRef/resourceLimitsRef、expectedArtifacts；stages为synthesis/place-route/timing-report/resource-report/bitstream的能力白名单，各阶段DAG和原始报告分别留证 |
| FpgaImplementationResult | planRef、BuildResult/ArtifactManifest引用、逐阶段operation/结果/报告、约束覆盖与未约束路径清单、每时钟/时序角的单位化slack/需求、资源指标及预算、bitstreamRef或明确缺失、inputProof；工具exit0不能覆盖负裕量/未约束关键路径/资源超限/缺产物 |
| PlcCompilePlan/Result | profileRef及同domain PLC `EnvironmentProfile`引用、BuildPlan及IO/POU/任务/库/控制器/firmware摘要、必需编译与逻辑检查、预期download artifact和symbol map；结果绑定BuildResult/原始报告、编译器/库版本、内存/任务周期约束、产物与符号摘要、实际断言/未覆盖项 |
| DeviceDeploymentPlan | domain、source/BuildResult/artifact/符号或probe配置引用、精确目标选择/物理身份/当前generation、adapter/工具/许可版本、目标当前配置摘要、connection身份、原grantScope/批准绑定、步骤/超时/取消能力/验证方法/恢复策略、设备占用和容量需求；FPGA/PLC payload按§5/§6，不能从相同IP或chain位置推断同一设备 |
| DomainSupportEntry | §1.1的精确组合和operation、`targetIdentityRef`/identity digest、可选`boardIdentityRef`及其所用`catalogSnapshotRefs`、状态/原因、来源与核验时间、当前环境前置、适用范围、正反例及原始Artifact引用。快照集合必须与目标/板卡身份引用一致。`verified`须绑定字段完备且精确命中的目标及工具/运行环境版本；catalog新版本不自动改写旧记录，需明确评估其适用性。许可证信息保存类别/功能和核验结果，凭据仍由原授权owner持有。 |
| 需求与联合证据清单 | 原ValidationPlan.requirements与验收合同引用→method/subject/testbench或刺激/必需断言/单位阈值/仿真覆盖/实际硬件验证计划引用；联合证据固定各目标源码/配置/程序或bitstream/boot-run-generation、时间域/时钟校准与误差、日志/波形/协议帧/原回执引用及关联方法，缺时钟关联标不可比，不从时间接近推断因果 |
| 领域工程包manifest | 原Artifact/资料包格式的版本化领域内容：domain/来源/许可、工具与adapter版本、目标器件/控制器/firmware、板版/接线图及电气条件来源、精确实例输入、需求/测试/预期/真实证据引用、支持矩阵/限制、隐私/外发范围；导入只校验/预览，不安装工具、执行脚本、恢复旧批准或连接设备 |

所有集合有实现前冻结的条数/单项bytes/递归深度/运行时长上限；超限显示覆盖/截断原因，不把部分图、截断日志或零断言当完整证据。型号目录使用公共契约的目录快照schema。一个发布目录必须声明来源数据的厂商/产品线/版次/发布日期和纳入/排除/未知范围，并对该明确范围提供逐条覆盖计数、解析失败与别名冲突；不得宣称包含所有全球SKU。保留源文件记录与原始订货码/名称，以别名映射表达销售名称、旧名称、地区后缀和捆绑模块，不能规范化时丢失原字符串。官方数据不能合法再分发时发布来源标识、许可状态和可由用户本地导入的解析结果摘要，不嵌入受限原文。

FPGA/CPLD目录条目关联器件家族、完整厂商part/order code（包含package/speed/temp后缀）、封装和pinout、硅stepping/修订与适用勘误、配置技术、工具器件库/支持包版本、开发板型号/revision及BOM。PLL/收发器/DSP/硬核处理系统、IP密钥或具体接口有单独来源及能力范围。PLC目录条目关联CPU/控制器原始铭牌与订货码、硬件revision、firmware/runtime、设备描述及库、I/O和通信模块的槽位顺序/型号/修订/设备描述；项目模块栈和目录拓扑不一致时身份不是精确匹配。MCU沿同一`HardwareTargetIdentity`记录准确die/model、完整订货码、core/存储变体、package/pinout、温度等级、硅revision与勘误、开发板/BOM；同系列或同封装不能代替精确器件。

非标产品使用custom-unverified档案保留用户提供的原始铭牌、标签、图纸/BOM、原理图、厂内器件码、板卡修订与来源，不要求其能映射到公开商用目录。用户确认目标后只确认该档案与项目绑定；硬件身份未被独立验证、或必要字段缺失时，依赖这些字段的工具识别/构建/下载/PLC运行操作仍为unverified/blocked。字段中的source/testbench/constraints/IP/I/O/library及生成输入进入原输入闭包；受保护二进制IP/厂商工程只记录获许可的有界元数据，不能反编译、外发或用模型猜其行为。许可检查不另建授权真相。

共用Simulation/Device/Debug接口须由其原owner实际交接并通过合同/生命周期用例后才开始对应领域执行；E08共用服务部分、E10公共设备占用/所需传输、E12已定义的共用Debug初始子步骤可先于各自全部MCU adapter交付。E23/E24只引用已交接接口和证据，不创建同名独立服务，也不以接口文件存在消除分支前置。

## 3. 画像、编辑、依赖与诊断

只读inspect不执行Tcl、宏、工程hook、下载器、PLC脚本或外部工具。可解析文本/有官方导出格式时记录精确parser版本与覆盖；厂商二进制容器无法安全编辑则提供只读画像、原厂导出/导入路径和unsupported原因，不能把整个文件解码后重写成UTF-8。用户源/约束/POU、生成代码、vendor IP/库、证据、秘密沿E21分类与真实路径身份。

FPGA关系包括module/entity/package/include、参数/宏、testbench→DUT、constraint→clock/port/path、IP→输出及implementation→bitstream/probe map。条件生成和黑盒IP关系保留unknown；未约束路径、跨时钟关系和reset域不能由模型一句“已检查”消除。更改part/package/speed/约束/IP版本使相关画像、仿真/实现结果及设备计划失效。

FPGA的CDC/RDC检查冻结时钟/复位域、同步器/异步FIFO等实际结构、适用规则与waiver出处，工具未覆盖或仅静态启发式则标覆盖限制；时序收敛不能替代跨域正确性，仿真无X也不能证明不存在亚稳态。PLC任务约束冻结扫描周期、优先级、看门狗与I/O更新时间；实际扫描时间/抖动/超周期统计需要对应运行时/控制器证据，仿真tick不冒充实机周期。

PLC关系包括POU调用、task→POU、变量读写、I/O地址/通道→变量、设备树/总线配置、库和retained变量。I/O映射保存方向、类型/位宽、地址范围、字节序、缩放/单位、采样/输出行为与来源；重复地址、读写类型不符、符号或硬件配置不匹配有明确诊断。未知实际接线/电气和联锁保持unknown，平台不推断物理安全。

编辑/逻辑生成/修复均在准确worktree和DocumentSnapshot上预览Diff，复用E02部分失败与恢复屏障。图形逻辑使用厂商支持的可审阅表示/导入导出时保存原图及结构Diff；没有经验证的可逆写入路径只读并保留原文件。代码审查与验证按原ValidationPlan绑定冻结subject；修改测试/约束/预期以消除失败必须留原失败及独立变更依据。

版本升级或跨厂商迁移以当前工程及依赖闭包的可核对备份为前态。在独立副本使用厂商支持的导出、转换或导入，保存原工程、原字节、格式与工具版本和各阶段摘要。对FPGA检查约束、时钟和引脚映射、IP/黑盒、目标资源及生成物差异。对PLC检查POU、图形、设备树、I/O地址/单位、定时与任务、库、retained/persistent变量及安全块的转换覆盖。按映射报告列出无法迁移的项目，保留原始资料，通过已验证的导入、编译和测试后才可预览替换。未知版本、部分导出、转换中断与恢复均需留证。工程恢复沿原备份/ChangeSet路径，设备回退继续按§5/§6核对设备和权限。

工具诊断采用E03生产者/路径语义/封存快照映射。波形信号、时序路径、POU行和变量地址分别关联本次源码/综合网表/符号表；歧义只读raw，不按当前同名信号/变量自动修复。故障定位输出观察事实、候选原因、缺失证据及拟改ChangeSet，修复后生成新subject复验。S17未就绪可保存原证据和候选引用；正式经验确认必须走原MemoryService，不把模型总结自动激活为可复用事实或设备写入授权。

延迟、通信、故障恢复等需求先由原ValidationPlan形成可审阅的测试映射：刺激、前态、阈值/单位、必需断言、恢复条件、simulation/HIL覆盖和未测项均明确；用户/原任务授权确认后才执行，模型不能自行降低门槛。HIL仍通过现有设备/测量/资源服务，需要实际试验台和刺激/输出范围，不能把离线模拟重命名为HIL。联合诊断复用E20的系统证据与E10/E13资源/采集链，按具体子能力联调，不要求所有系统实现后才能独立完成领域工具流程。

声明支持的领域协议各自列decode/integration/fault/isolated-replay能力、准确协议版本/字段语义及测试。错误帧、丢帧、超时、重连和错误目标有对应反例；回放默认虚拟/隔离端点，不能向现场PLC/FPGA物理输出重放旧流。跨目标代码/配置/日志/波形/协议关联保留源目标与时间误差，缺任一证据只报告有界候选原因，不输出“系统已验证”的综合绿灯。

## 4. 离线仿真与实际工具执行

仿真和编译均使用原Host受管进程树、结构化argv/环境allowlist、独立输出目录、日志/波形容量预留、OperationId、取消和恢复；工具或许可缺失只阻对应分支。预览零工具执行/模型调用/设备连接。厂商工具的license server访问单独列明允许的目的地与用途；离线能力按实测声明，不能为了获取许可自动联网或换账号。

FPGA仿真冻结RTL/testbench/参数/宏、实际引擎语言特性、seed、时钟/reset初态、timescale/时间精度、终止条件、assertion集合及波形信号集合。记录编译/elaboration/run分阶段结果，X/Z、未驱动/多驱动、assertion失败、超时与零测试分别保留。testbench模型和波形通过只表示模拟语义内结果，不证明硬件布局后时序或板上电气行为。

PLC仿真冻结实际引擎/运行时、任务周期/优先级、初值与retained状态、输入序列/边沿/时间单位、输出断言及扫描顺序。测试边沿、定时器/计数器、类型溢出、互锁逻辑和超时，明确未模拟的总线、驱动、现场设备及调度差异。模拟输入只能送虚拟端点；同名物理变量不可被刺激或force，接收端计数证明零设备写入。

FPGA实际实现必须消费封存RTL/约束/IP闭包，逐阶段保存原始报告、精确目标/策略/seed、工具与许可。时序结果按约束覆盖、每时钟/角/路径及单位核对，负slack、未约束必要路径、被忽略约束、未解决CDC/RDC规则、资源超预算、失败后残留旧bitstream均不能通过对应必需方法；明确有据waiver保存版本/理由/核对者，不把工具不支持当零问题。生成bitstream的步骤不可隐含program；默认clean只清所属构建目录。

PLC实际编译必须绑定目标控制器、firmware、任务/I/O/库和符号版本，检查语言特性与资源限制；缺库、错编译器、不可导出的专有格式、设备配置不一致分别失败/受阻。厂商GUI存在不证明自动化接口受支持；没有官方/已核验调用能力不做坐标宏冒充稳定adapter。可采用厂商受支持的明确人工导出/回执路径，但标人工证据范围，不能计作尚未实现的自动编译能力。

取消先停止后续步骤，使用厂商实际支持的取消方式并核实全部所属进程/写者排空；父进程退出或窗口关闭不等于完成。中断输出隔离保留，旧成功产物不可替代本次结果。恢复查询原OperationId/Job/产物状态，未知操作不重跑；只有已证明只读/未派发的阶段可按原规则继续，重执行需新的计划/操作。

## 5. FPGA 下载与片上调试

DeviceDeploymentPlan的FPGA payload固定器件IDCODE/可用唯一身份、chain拓扑及generation、boardRevision、part/package/speed、bitstream摘要、volatile配置或持久配置存储目标、接口时钟/允许操作、输出/时钟影响和预期验证方法。JTAG链序号不是稳定身份；同IDCODE多个器件缺唯一定位时需明确设备绑定证据，不能猜第一个。多设备链按实际占用取得完整lease-set，不能并发让另一个Agent重配同链。

下载前核对本次bitstream来源、目标兼容、工具/许可、连接/代际、批准范围与现场配置；板上输出可能在配置期间变化，预览必须说明实际支持的控制与不可保证项，不以软件构建成功作安全许可。编程前持久子操作，下载/verify分开记录；不支持读回校验时保留真实验证覆盖，不能只凭exit0声明完全一致。错误器件、旧bitstream、变更chain/断连、ACK丢失必须拒绝或保留effect-unknown；禁止自动重烧、reset或循环尝试恢复设备。

DebugService片上逻辑分析adapter绑定当前已验证bitstream、probe配置/网表摘要、信号位宽/时钟域、采样深度/触发条件、实际arm回执与capture run。ILA/SignalTap等仅作为候选，逐版本实测。改bitstream或probe map使旧触发/信号映射失效；错位宽或未知时钟不猜。采集数据包含原始样本、时间域/采样时钟、丢失/截断与触发来源；不能将仿真VCD重标为板上采集。采集取消只释放已确认停止的自身claim，不停止无关设备。

片上采集仍使用公共DebugService与DebugSession，但消费公共契约定义的`subject`判别联合中`kind=programmable-logic`分支，冻结bitstream、probe-map、信号网表、arm/capture run与原始Artifact身份；不提供ELF/firmware符号的伪值。CPU/软核断点只使用`kind=cpu-firmware`并校验ELF/firmware manifest。`targetKind=hardware|simulation`独立表示执行载体：实板逻辑采集仍需DeviceLease/DUT代际，仿真波形引用SimulationSession，不得用subject绕过目标/资源身份。新subject字段由公共Debug合同owner发布新ApiContractRef/Schema并给出两种合法及跨类型拒绝样本，E23作为消费者显式协商；旧CPU合同/历史事件保持原字节，旧消费者对FPGA capture显示unsupported，不降级成CPU Debug。

Debug硬件路径只等待本领域实际所需Device/Debug契约及对应adapter，不以E12全部MCU Debug通过为前置。任何设备共享和未知取消仍遵守公共HostAuthority约束，不能为FPGA另起JTAG管理器绕过排他。

## 6. PLC 只读监控与受控部署

变量监控仅使用经核验的只读协议/方法，绑定控制器物理身份、型号/firmware、runtime/boot generation、当前程序摘要、符号/I/O配置摘要和变量类型；请求有采样频率/批次/字节/时长上限，状态为fresh/stale/disconnected及质量码。断线、控制器重启、程序更新、符号变化后旧值仍可作历史，不能冒充当前状态。只读读取若厂商存在read-clear或其他副作用，必须按真实能力显式排除或另行声明，不能以monitor标签隐藏写入。

DeviceDeploymentPlan的PLC payload还冻结：当前程序/设备配置指纹、目标新产物/符号/I/O映射、变量和retained/persistent布局变化、兼容/迁移或重初始化策略、下载所需stop/run转换及是否恢复模式、预计停机/输出影响、现场调试步骤引用、备份覆盖/可回退条件和部署后核验方法。前态不可读、输出影响/保留变量迁移不明、缺必要现场确认时阻止该部署；该确认沿原CommandPreview/批准绑定，不建立第二审批服务。

PLC部署是明确选择目标和产物后的独立设备写入，不是compile/simulate成功的自动下一步。执行前复验目标/代际/当前程序/配置、原授权、现场调试方案和可观察前态，按本次冻结步骤停止/下载/验证/模式转换；不隐含切RUN、清retained数据或写物理输出。每个有副作用步骤先登记子OperationId；当前状态不匹配则拒绝，不“修正”现场条件凑成可部署。

PLC变量在线写入、在线修改程序、force及解除force分别属于设备写操作。watch、离线仿真、部署和调试授权各限于本次明确操作。未来接入其中任一设备写操作时须有独立的已验证能力、明确的设备和影响范围、对应的获准权限与本次批准，操作前后以厂商接口回执核对。E24本轮将上述在线变更及安全程序/配置相关写入交由具相应资格与授权的人员使用原厂工具处理。普通变量写、仿真inject、自定义命令、部署参数及调试角色均按真实副作用判定。平台保留人工处理限制，随后重新读取并绑定真实设备、程序、模式及配置。旧批准、符号和安全核对结论只保留为历史。标准程序与安全程序的边界无法确认时，设备写入保持受阻。

取消部署首先阻止尚未派发步骤；是否可中止当前下载、是否改变CPU模式/输出取决于实际厂商能力和已批准方案，不能把“取消”实现为无预览停机、复位、切RUN或回写旧程序。ACK丢失/掉电/断网时保持effect-unknown及相关占用，提供按原op查询、人工核对和新恢复预览；不能盲目重复下载。回退仅在可核对前像、控制器兼容、retained状态和当前权限均满足后作为新操作执行，不宣称能撤销已经发生的机械运动或现场副作用。

真实验证使用明确允许的测试控制器/试验台和本次现场条件；保存实际程序/配置校验、模式、通信与变量轨迹和取消/恢复记录。设备动作安全、功能安全认证、机械/电气联锁验收不是代码编译/模拟证据的推论；界面与报告分别显示软件验证、设备部署与现场安全核对的实际范围，缺项保持未知。

## 7. 命令、UI 与错误契约

通过原CommandRegistry登记`engineering.fpga`（`/fpga`）和`engineering.plc`（`/plc`），GUI/CLI/Agent统一参数Schema、argumentBindings、normalization、actionPolicies、CommandHelp、预览→CommandEnvelope与status/cancel。两条命令的CommandHelp释义按品牌帮助规范§3全部中文，缺任一项返回InvalidCommandDefinition且不进可执行注册表。不是新shell或新执行服务；未知action、自由命令字符串、未协商domain、缺必需前态在调用前拒绝。help/补全/版本只读且零设备连接，plan只准备不可变计划，不执行工具。

命令定义为effect=action-dependent，cases只列本域inspect/capabilities/plan/simulate/implement或compile/deploy/capture或monitor/export，与下表领域action逐项相等：inspect/capabilities为query，plan为query且preview-only；simulate/implement/compile为workspace-write/process，deploy/capture/monitor为hardware并按实际流保存增加workspace-write，export为workspace-write；仅使用原CommandEffect枚举，网络/模型用途继续由原Egress/预算校验。status/cancel直接复用原task.status/task.cancel定义与定位，不重复注册领域别名或新control effect。CLI结构化输入沿`--input-file ... --preview`，已有计划沿`--plan ... --digest ... --preview`，两者互斥；实际执行仅接外层`--preview-id/--preview-digest`及原OperationId，不把内部planId当批准。query直接接受对应严格DTO，plan执行请求拒绝，不另起调度器。

| 命令/action | 输入与路由 | 副作用及准入 |
|---|---|---|
| 两域inspect/capabilities | 明确project/worktree/root/source或已注册profile；Workspace/File原服务 | 有界只读；不运行hook/扫描网络/初始化设备 |
| 两域plan | action、profileRef、source/target/方法/限制、该domain所需typed输入 | preview-only；返回计划及依赖缺项，不默认沿当前UI对象 |
| FPGA simulate/implement；PLC simulate/compile | 已冻结领域计划引用，路由Simulation/Build原服务 | 受管执行；没有plan不临时拼命令，工具/许可/容量/授权复验 |
| 两域deploy | 已冻结DeviceDeploymentPlan引用，DeviceService | 独立设备写权限和原批准；不接受raw bitstream/program路径绕过来源及目标核对 |
| FPGA capture | 当前设备generation、已验证bitstream/probe map及触发采集计划 | DebugService只按实际支持采集；配置/arm也按真实副作用检查 |
| PLC monitor | 目标/代际/程序/符号引用、变量集合及有限采样计划 | DeviceService只读流；不含write/force/online-change/safety-edit操作 |
| 原task.status/task.cancel（两域复用） | 根与原OperationId | 权威查询/取消；不创建新部署或用当前选中目标替换原目标 |
| 两域export | 选定证据闭包、目的地及覆盖前态 | 原Artifact导出预览/受控写，来源/权限/容量复验；不包含密钥或默认复制全部工程 |

领域面板沿原工作台呈现画像/依赖、Diff、任务时间线、原始报告、缺工具/许可和版本化支持矩阵。FPGA增加波形/testbench、时序路径/资源与bitstream/片上采集；PLC增加POU/I/O映射、扫描/变量趋势和独立部署预览。参数/阈值/单位来自真实记录，simulated与real-device明显区分。故障可跳准确历史源码/报告，修复需新ChangeSet；键鼠/IME/窄屏/长日志/取消与重连均实测，静态截图不计交互通过。

默认显示当前工程的子项目、已识别目标、眼前可用的操作及直接阻塞原因。用户展开后查看型号、工具/firmware/runtime版本、OS/架构、许可前置、方言或协议、来源和原始证据。未识别的项目显示已知元数据、用户可核对的目标和可用的官方导出路径。候选列表通过已支持操作/厂商/型号/版本检索。混合工程按各子项目显示独立状态，选中的执行目标与实际设备写入预览始终绑定；CLI和Agent通过同一`capabilities`获得同一结论。

错误沿原错误注册/diagnosticId登记，保留机器码与中文行动：`CapabilityUnsupported`、`DependencyUnavailable`、`LicenseUnavailable`、`PreviewStale`、`SourceChanged`、`ArtifactInvalid`、`DeviceIdentityMismatch`、`DeviceGenerationMismatch`、`PermissionDenied`；新增领域码至少涵盖`FpgaConstraintIncomplete`、`FpgaTimingFailed`、`FpgaProbeMapMismatch`、`PlcIoMappingConflict`、`PlcProgramMismatch`、`PlcDeploymentPreconditionFailed`、`PlcOnlineMutationRequiresManualHandling`。未知状态沿原interrupted/effect-unknown，不发明第二套终态。

## 8. 验证矩阵、证据与交接

所有验证使用隔离工程/数据根。fixture、实际静态解析、simulation、真实工具执行、real-device分别标记；不将商业工具许可不可用记作产品支持。FPGA E23对应AP32.01画像、.02编辑/依赖、.03仿真、.04实现、.05时序/资源、.06下载、.07片上调试、.08闭环/UI/恢复；PLC E24对应AP33.01画像、.02I/O/逻辑、.03仿真、.04编译、.05监控、.06部署、.07危险在线变更/取消恢复边界、.08闭环/UI/版本支持。

每个支持矩阵行至少有正常实例、错误输入/工具或许可缺失、取消/断连/崩溃、旧源码/目标/符号或probe配置拒绝与恢复证据。E23至少一个真实厂商实现工程及真实FPGA下载/片上采集实例；E24至少一个真实厂商编译工程和真实PLC部署/只读监控实例。A/B/C/D各保存精确接口版本、实际命令/退出码、已发现/执行断言、输入/输出hash、原始日志/波形、硬件标识与许可状态（脱敏），不靠口头“工具能跑”。各域至少一条需求→仿真→真实目标/HIL证据链，以及一条该领域与已验证MCU/Linux目标的故障关联实例；相关目标未就绪时仅该联合分支保持开放，不阻断已完成的离线阶段。

共用adapter一致性数据集固定manifest版本、授权来源、样本摘要、精确能力键、预期解析/诊断、允许的调用及预期证据类型。包含合法可分发的源码或厂商导出、各自的格式版本、已知未知字段、损坏或截断文件、工具或版本/edition/OS/CPU/许可错配、同系列不同型号、错误语言子集或协议角色和未声明操作。核对识别与执行路由，证明未知版本在已发布执行路径中零调用工具或物理设备、零回写原始项目。测试也覆盖迁移失败保留备份、原样导出/重新导入、模拟数据与实际设备回执混用拒绝。真实工具测试通过隔离、获准的适配验证入口执行，并将证据回写至精确操作记录。数据集夹具只验证合同、路由及声明边界，能力发布按对应真实证据等级。

用多供应商混合工程验证版本化adapter并存及证据归属。例如在同一工作区联结两种FPGA生态或两种PLC生态，再关联已交接的MCU/Linux节点。各子工程独立固定依赖、工具、目标、操作和结果，混合工程清单链接各操作的矩阵快照、原始Artifact、版本和设备时间域，依需求映射关联故障→修改→复验。验证一个子工程的许可或工具缺失、目标变更或设备断连只阻止其依赖分支，其他项目的可执行操作和历史证据保持可用。对外声明的每项跨厂商实际联调能力均需真实证据；样例不足的组合保留未验证及缺项。

核心正例：RTL缺陷→冻结testbench复现→ChangeSet修复→新subject仿真/实现及时序复验→明确下载→当前bitstream片上采集；PLC逻辑缺陷→固定输入序列仿真复现→有I/O/任务依据的修复→新编译/仿真→明确部署→同程序符号下只读监控。两者均经原review/validation方法满足当前任务后完成，经验仅作为带版本/适用条件和来源的候选经确认沉淀。

核心反例：改测试使原失败消失、同名旧bitstream/符号冒充当前、sim通过关闭实机、时序exit0掩盖失败、读取当前变量触发物理写、PLC掉线后自动重复部署/强制切RUN；均不得通过对应验收。原始失败、设备未知状态与历史副作用不因修复或撤回源码而抹掉。

共享Schema/注册/构建清单由原owner集成；E23/E24交接各自domain合同、adapter/支持矩阵、样例许可、已验证工具调用、阶段证据与开放项给S16。每域交付可校验并重新导入的工程包manifest，保留版本/接线/实例/测试/限制与证据闭包；缺许可资料只引用不复制，密钥/生产凭据及旧授权不入包。S09/S10/S17只在其接口及本轮领域能力实际交付后联调，不成为A/B/C基础实现的反向依赖。全产品门禁必须包含AP32/AP33及真实工具/设备行；阶段包可以如实交付离线能力，不能据此关闭最终范围。
