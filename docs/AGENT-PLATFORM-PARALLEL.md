# Agent 平台并行开发编排

本文件规定主 Agent 如何实际派发 subagent、划分文件、集成和核验。它不增加产品范围，不另设完成状态；当前批次与所有权登记统一写入 [HANDOFF](AGENT-PLATFORM-HANDOFF.md)，逐包行为遵守 [EXECUTION](AGENT-PLATFORM-EXECUTION.md)。

当前有 **55 个任务包编号，54 个活跃**。S03 标为 `**scope:** user-removed`，编号用于追溯。派单和包级依赖只使用活跃包。按 [F 底座](superpowers/plans/2026-12-05-flash-foundation.md)、[S 服务与交付](superpowers/plans/2026-12-05-flash-services-release.md)、[E 工程与设备](superpowers/plans/2026-12-05-flash-engineering.md)推进。

2026-12-06 用户决定聚焦工程 Agent，移出 New API 和 CCS 管理替代、配置迁移接管及所有模型反代。模型直连、角色选模、用量预算、必要 HTTP/SOCKS 出站连接、四领域工程、旧工作区接入与ChipDeck备份恢复仍在范围内。已移出能力由 S11 核对入口和迁移排除，历史源码、配置、数据和证据原位保留。按 [205 项 AP 验收](AGENT-PLATFORM-ACCEPTANCE.md)和[旧功能责任账](AGENT-PLATFORM-LEGACY-GAPS.md)逐项核对。

## 1. 必须实际派发，不以角色文字代替并行

- 默认主 Agent＋3 个子 Agent，总计 4 个执行槽位；启动时查询当前环境实际可用数量，已有 Agent 也占槽位。
- 主 Agent 使用当前工具的真实 spawn/委派接口，同时启动依赖就绪且文件不冲突的任务，并记录实际 Agent ID、包/步骤、owner 与开始状态。
- 不得把一个模型依次扮演“开发/测试/审查”写成并行，也不得虚构 Agent 返回、测试或审查记录。
- 槽位不足时排队；一个任务完成并交接后再复用其槽位。不为凑数量拆出重复调查或竞争同一文件的工作。
- 首选主 Agent 调度与集成、两个开发子 Agent、一个测试或独立审查子 Agent；具体组合按就绪任务调整，三个独立开发包也可同时派发。
- 没有独立实现时，可派只读审查、已冻结契约的独立行为夹具、设计准备；这类成果不能关闭依赖实现或实际实例验收。
- 环境无 subagent 能力或全部任务受同一依赖约束时，如实记录限制；继续可做的工作，不声称已经满足并行要求。

## 2. 主 Agent、开发者与审查者职责

| 角色 | 必须承担 | 不得越界 |
|---|---|---|
| 主 Agent | 核对依赖证据、冻结接口、分配文件、维护 HANDOFF、安排资源、集成与最终验证 | 只转述“子 Agent 说通过”、跳过失败、同时把公共文件交给多人 |
| 开发子 Agent | 一次一个包或明确子步骤，在 allowlist 内完成行为与相关验证，报告真实限制 | 覆盖其他修改、另建重复服务、改状态入口、擅自扩大范围 |
| 测试子 Agent | 按冻结输入与预期写独立故障/恢复验证；测试文件单独归属 | 靠读实现复制断言、用全 skip/零发现表示成功、修改被测行为来凑通过 |
| 独立审查子 Agent | 对集成结果检查契约、差异、失败路径与证据，返回路径/反例/严重性 | 审自己刚实现的同一任务、把静态阅读当实机验证 |

每位开发者必须收到：“你不是唯一执行者；保留他人的修改，不 revert/reset，不覆盖不属于你的文件；遇到共享文件需要先向主 Agent 提交变更请求。”审查者默认只读；确需修复时重新派明确文件范围。

## 3. 文件所有权与接口冻结

派发前把任务包中的目录或大括号路径展开成**当前轮次明确文件列表**；尚未创建的文件也登记路径。目录通配符不能作为多个写者的重叠授权。读权限可共享，写权限必须互斥。

| 共享区域 | 单一 owner 规则 |
|---|---|
| `packages/contracts/`、C# 协议与错误码 | 当前契约 owner 先发布版本、schema 与契约测试；消费者只提变更请求 |
| 根 `package.json`、`package-lock.json`、workspace/构建配置、统一测试入口 | 集成 owner 串行修改；子 Agent 提交所需依赖/脚本/套件注册清单 |
| Host `Program.cs`、HostAuthority、RootOwner、管道入口 | Host owner 维护唯一权威；各 adapter 不自行启动第二个 Host/授权中心 |
| F05 Journal/批准、F08 Egress/预算、F10 容量/备份 | 后续 S/E 包扩展既有权威；同一轮指定唯一写者，不建立第二套账本/策略/备份服务 |
| F09 提示词基础、F11 命令 registry、桌面 App/preload/导航/UI token | 原入口或集成 owner 统一接入；功能子 Agent 在独立模块实现贡献 |
| E03 构建 schema/registry、共用输入认证 | 核心 owner 冻结 adapter 接口；E04–E06 不各自修改公共注册或进程管理 |
| E09/E12 `debug/service.ts`、`debug/protocol.ts`、`service-contract.test.ts` | 首个开始的分支指定一个 owner，发布接口与测试后交接；虚拟/物理 adapter 分开 |
| HANDOFF、验收结果、IMPLEMENTATION | 只有主 Agent 汇总更新；子 Agent 返回证据与建议，不并发改动态记录 |

冻结记录至少包括接口文件与摘要、schemaVersion、输入/输出/错误、取消与恢复语义、契约测试命令及结果。共享工作目录采用文件摘要；worktree 另记基准提交与补丁范围。

依赖必须存在可调用实现与对应证据。任务包的`dependsOn`只列无条件整包前置，条件分支和可独立子步骤列在`依赖说明`；不能把“实板分支另需E11”自动加成所有分支的门槛，也不能忽略当前分支确实需要的接口。文档检查器只验证无条件图和引用，分支就绪由主Agent核对实际证据。允许针对冻结接口实现明确标记的 fixture；stub/mock 不得进入生产成功路径，不得证明真实 provider/编译器/设备已经支持。

新平台尚未运行时使用[EXECUTION§8.1](AGENT-PLATFORM-EXECUTION.md#81-平台尚未实现时的开发派单)的开发派单，以真实仓库与文件摘要绑定当前执行环境；不等待ChipDeck自己的Project/Session/Mode服务创建身份。产品TaskContract仅用于已有平台运行时，不把设计中的强制策略宣称为当前开发工具已提供的隔离。

接口变更先暂停受影响消费者，owner 修改原契约与测试并发布新摘要，再重新派发或续作；不能靠各分支自行猜字段消除冲突。

spec编辑与实现并行时按[EXECUTION§8.3](AGENT-PLATFORM-EXECUTION.md#83-开发期间的规格更新与影响核对)保存必读章节快照、核对影响和交接版本；新规则不覆盖旧派单或历史测试。不同主Agent会话共用仓库时，本轮规格编辑者只改明确分配的spec/计划/验收定义，动态HANDOFF执行批次与IMPLEMENTATION实际运行记录由当前实现主Agent维护；需要交接时提供差异与证据，并在写入前重新读取当前内容。不能以整份文件hash变化判定所有任务失效，也不能把新增接口/断言当无关文字忽略。

## 4. 按依赖推进的并行波次

以下是可启动的工作前沿，不是要求整行同时完成，也不是固定日历。每次仍须查任务包完整 `dependsOn` 与子分支条件；就绪任务可与其他波次的独立任务交错。缺账号、许可、设备只阻塞相应真实子项。

| 就绪条件 | 可并行派发 | 必须串行或等待的内容 |
|---|---|---|
| 初始 F01 | 一个子 Agent 核对旧包/责任；另一只读核对相关历史证据，由主 Agent 汇总 | F01 基线未确认，不开始改旧工具箱或引入新底座 |
| F01 通过 | F02 旧工具箱复现修复；F03 Pi 固定源码/构建入口 | 两者隔离旧 App 与新平台文件；共享脚本由主 Agent 分配 |
| F03 通过 | F04 schema；独立旧 F02；F12 ZCode 布局/状态设计准备 | F12 正式实现仍等待 F11，准备不算 F12 通过 |
| F04 起的底座主链 | F05 → F06 → F07 → F08 → F09 → F10 → F11 | 实现按顺序；可同时派已冻结接口的独立测试/只读审查，不提前消费下一服务 |
| F11 通过 | F12 桌面实现；独立审查已完成 CLI/runtime 与旧 F02 | F13 必须同时具备 F02、F12；GUI/打包验证串行 |
| F13 通过 | S01 直连模型协议、E01 工程基础、S12 通用来源与更新基础 | S12 的扩展与解析器验证等待对应 S05/S06/S07 |
| S01 / E01 各自通过 | S02 凭据/Egress；E02 ChangeSet；E17 本地硬件工程解析 | E17 检索接入等待 S07；E03 等待 E01、E02 |
| S02 通过 | S04-A 直连配置与选模、S05 MCP、S07 文档摄取，按槽位排队 | S04-A 按 S 计划核证最小前置、文件、测试和实际接口 |
| S05 / S07 / E03 各自通过 | S06 扩展、S08 检索、E04/E05/E06 编译适配、E07 本地协议、E08 仿真、E10 设备基础 | E07 实构建需对应 adapter，真实模型修复另需 S04 |
| 服务前置逐项通过 | S09 等 S01/S02/S06/S08 和 S04-A 的实际接口与证据。S10-A 等 F13/S06/S09 和 S04-A。S11 等 S04 | S10 专业分支另需对应 E 适配。整包状态按全部在范围要求核定 |
| S09及各自依赖通过 | S10任务编排与S17记忆可并行；S18资料维护/选型在S08/S09/S12实际能力后推进 | S13全域备份等待S17；S18记忆失效联调等待S17，不反向改变底座依赖 |
| E01/E02/E03通过 | E18 MCU系统集成与E19 Linux构建/目标连接可并行 | 具体MCU构建分支等待其实际编译器adapter，联网/安装按S02/S12；不要求六类编译器全过才开始一个栈 |
| E01/E03/E07通过 | E21分类/依赖/ContextPack可与独立系统前端并行 | S08/S17/SystemGraph相关联调等待相应能力，E21不反向阻塞基础构建；共享contracts/FileService由原owner核验 |
| E01就绪、E22具体前置按轮满足 | E22-A先注册四项目选中引用，B按现成工具跑单项目，C逐个候选，D导出/完整实例 | 全包等待F13/E01/E02/E21；host-task/知识/真实模型/硬件各按对应能力，源目录不并发写；不能A通过就宣称E22全部完成 |
| F13/E01/E02/E03/E21通过 | E23-A FPGA画像/编辑与E24-A PLC画像/I/O/逻辑可并行；对应输入及工具就绪后推进C厂商实现/编译 | 共享Build/领域schema归原owner；逐工具/许可/精确目标留证，不因画像完成宣称厂商实现或整包通过 |
| E23/E24基础前置及E08共用SimulationService/Host生命周期已实际交接 | E23-B FPGA仿真与E24-B PLC虚拟运行时可并行 | 不等待E08/E09全部MCU引擎；缺真实领域引擎只保留fixture证据，仿真不连接现场输出 |
| E23/E24对应产物及所需Device/Host/传输/Debug子能力就绪 | E23-D指定器件下载/片上采集；E24-D测试控制器部署/只读监控，独立设备可并行 | E10公共接口与FPGA共用Debug按实际子交付，不等E12整包；联合诊断/HIL另等E20/E10/E13所需能力；同一设备串行，PLC现场安全条件缺失不派发部署 |
| E18或E19对应系统分支通过 | E20系统验证对应分支与独立服务开发并行 | E20全包需各承诺系统均覆盖；硬件/测量/调试按E10–E14实际依赖，缺Linux板不得拿STM32结果代过 |
| E08 / E10 各自通过 | E09 虚拟调试；E11 烧录；E13 仪器；E12 静态 ELF/map 独立子步骤 | E11 需 E03/验证产物；E13 固件关联实测另需 E11；共用 Debug 先冻结 |
| E11 及相关前置通过 | E12 实机 Debug；E14 自测；E15 无板性能与优化基础 | E14 测量分支需 E13；E15 的无板分支可更早按下段启动，不等待实机 |
| 领域实现已具备 | S13 等 F13/S04/S06/S08/S09/S10/S17；E16 等 E11/E13/E14/E15 | E writer 纳入备份须实现 checkpoint；E16 调试计数/trace 另需 E12 |
| 迁移前置通过 | S14 工作区隔离导入等待 S11/S13/S12/E01，其余未完成实例可独立补验 | 工程环境迁移另需 E03。S15 工作区切换等 S14/S13/S04/S12 与回滚实证 |
| 全部任务实际满足 | S16 冻结发行范围门禁与独立审查按资源串行或并行 | F13、S01/S02、S04–S15、S17/S18、E01–E24 在冻结范围内全覆盖。已移出功能按对应排除项验证 |

E15 的 host-benchmark 分支按 F13/E02/E03/E04/E07 与已验证静态 ELF/map 子步骤启动，不依赖 E10–E14。simulation 采集另需 E08 及所用 E09 控制/刺激能力。E16 保持真实硬件测量 DAG；Host/仿真耗时不能充当实板加速证据。

S04-A 已交付的直连接口和证据可供 S09/S10 使用。development-dispatch 以原 packetId、subscope 和实际 evidenceRefs 登记子交付。缺真实模型证据时，相关联调保留受阻状态，可继续夹具开发。F04 先发布公共 §23 扩展契约，F11/F12 消费者、S06 生命周期、S12 更新与 S15 工作区切换各按自身前置接入。详见 [S 服务计划](superpowers/plans/2026-12-05-flash-services-release.md)。

上述波次不取消 F10 对 F07/F09、F11 对 F09/F10 等直接依赖；表内“通过”始终指本轮需要的实际能力与证据，不能只看任务标题或文档存在。

## 5. 三个编译适配包的具体派发示例

前提：E03 BuildPlan/adapter 接口和测试装载方式已冻结，F13 已通过。主 Agent 先明确以下文件所有权，再真实启动三个 subagent；可用槽位不足则队列推进。

| 子 Agent | 生产文件 allowlist | 测试 allowlist |
|---|---|---|
| E04 adapter 开发 | `packages/embedded-tools/src/build/adapters/cmake-ninja-gcc.ts`、`packages/embedded-tools/src/build/adapters/esp-idf.ts` | `tests/platform/build/cmake.test.ts`、`tests/platform/build/idf.test.ts`；本轮列出的独立 cmake/idf 夹具文件 |
| E05 adapter 开发 | `packages/embedded-tools/src/build/adapters/platformio.ts`、`packages/embedded-tools/src/build/adapters/stm32cubeide.ts` | `tests/platform/build/platformio.test.ts`、`tests/platform/build/cubeide.test.ts`；本轮列出的独立 platformio/cubeide 夹具文件 |
| E06 adapter 开发 | `packages/embedded-tools/src/build/adapters/keil-mdk.ts`、`packages/embedded-tools/src/build/adapters/iar-ewarm.ts` | `tests/platform/build/keil.test.ts`、`tests/platform/build/iar.test.ts`；本轮列出的独立 keil/iar 夹具文件 |

派单时必须把“本轮列出的夹具”替换成逐文件清单。所有子 Agent 禁改 schema、registry、根 package/lock、统一测试脚本、桌面入口、HANDOFF 及彼此 adapter。

E04 余下的 `build/input-proof.ts`、`build/generated-inputs.ts`、Host `Build/InputProtection.cs` 与 `input-proof.test.ts` 指派给主 Agent 或后续独立 owner；未经该认证验证，两个 adapter 不能宣称 E04 整包/输入认证通过。主 Agent 接入 registry 与测试套件，独立审查者核对六类能力、原生错误/取消与许可限制。

## 6. 共享工作目录、worktree 与运行资源

- 共享 cwd 可用：派发前记录既有 `git status`，按互斥 allowlist 写；每轮读最新文件，不回退他人改动，不以覆盖文件解决冲突。
- 环境适合时可用独立 worktree，但不强制；必须明确基准与未提交修改是否包含，不能以干净 HEAD 丢弃本轮既有工作。
- worktree 只隔离源码，不隔离 GUI、用户配置、设备、端口与凭据；仍执行以下资源规则。
- 同一工作目录的依赖安装、package-lock 更新、生成代码、共享 `bin/obj` 的构建串行；旧 .NET 构建继续 `-m:1`。确需并行构建须有各自已验证输出目录。
- GUI、真实指针/焦点/中文输入法测试、占同一桌面会话的录屏串行，指定一位 runner；不得让多个 Agent 抢焦点后把失败归咎应用。
- 每包测试使用独立 TEMP/用户数据/端口与 `artifacts` 子目录，恢复环境；不得覆盖用户正在使用的 App/Worker 或生产配置。
- 同一 DUT、探针、串口、仪器按 Host/设备 lease 串行；不同设备也须明确目标和已有授权，不能绕过权威服务直接抢占。
- 实际模型请求须有已授权来源与限额；没有许可、付费账号或指定硬件时继续本地协议/解析/仿真，真实项保持受阻。
- 主 Agent 维护本轮资源占用与 owner；进程/设备效果未知时保留 claim，不用删除锁或重发操作“解堵”。

## 7. 主 Agent 每轮派发与收口步骤

1. 读 HANDOFF 当前批次、状态与工作树；检查实际槽位、依赖证据及可用资源，选相互独立的包/子步骤。
2. 冻结共享输入；登记 Agent、文件、接口摘要、资源和验收 ID，确认写列表两两不相交。
3. 用下面模板实际 spawn；优先给自包含的最小上下文，不将全部历史/全部规格塞给每个子 Agent。
4. 同时推进集成 owner 的独立工作；收到共享文件请求时串行处理并广播新契约，不暗改消费者输入。
5. 子 Agent 返回后核对实际 diff、allowlist、命令退出码、测试数量与证据文件；失败或未知保持原状态。
6. 集成后运行必要的组合验证，尤其跨模块调用、授权/取消/恢复与单一 Host 权威；原子成功不能由三个孤立单测拼出。
7. 释放一个槽位，实际派独立审查 subagent 检查集成差异与证据；有问题回交 owner 修复，再验受影响行为。
8. 主 Agent 统一更新 AP/LEG 结果、IMPLEMENTATION 与 HANDOFF 下一批；汇报实现/夹具/仿真/实机边界，不将预备工作或被阻塞子项标完成。

## 8. 可直接使用的派发模板

```text
Agent / 包 / 本轮子步骤 / 阶段：
目标行为与 AP/LEG：
已完成前置：文件/接口版本/摘要/实际验证证据
必读：任务包与直接相关 spec 章节；只读参考文件
输入契约：字段/状态/错误/取消恢复语义；禁止自行扩展的接口
规格基线：相关文件/章节快照与摘要；变化时按EXECUTION§8.3核对影响，不改写旧派单
允许修改：逐个确切文件路径（包括测试/夹具/拟新增文件）
禁止修改：共享 schema/registry/入口/package-lock/HANDOFF/其他 Agent 文件
共享文件 owner / 变更请求对象 / 交接条件：
资源：隔离目录/端口/运行包；GUI、构建、设备执行时隙
实现：本轮步骤；正常/失败/取消/恢复要求
验证：已存在命令、必须断言、测试数量要求、AP 子场景
Done：实际行为、证据与依赖下游可调用条件；不能仅以模块可导入交差
外部条件：已有目标/许可/限额；缺项时可继续范围
你不是唯一执行者；保留他人修改，不 revert/reset，不越过文件 allowlist。
遇未实现依赖或效果未知立即报告具体位置；禁止 stub 成功、替换后端冒充支持。
返回下列报告；不要修改全局状态，不自动 commit/push。
```

## 9. 子 Agent 回报与主 Agent 核验模板

```text
Agent ID / 包 / 子步骤 / AP与LEG子项：
实际修改文件；超范围文件（若有，原因及停止状态）：
接口输入版本/摘要；输出变更与交接对象：
实现行为：输入 → 调用链 → 实际结果
失败/取消/恢复：触发点 → 权威状态 → 禁止副作用计数/证据
每条命令 / 工作目录 / 退出码 / 测试总数、通过、失败、skip：
证据路径与类型：静态阅读 / fixture / 实际软件 / 仿真 / 实机
真实来源、编译器、板卡、仪器与配置范围；未执行与受阻原因：
共享资源/claim是否释放；未知效果与仍运行身份：
待主Agent集成：registry/schema/依赖/测试入口请求，不直接越权修改
结论：本轮Done满足情况；剩余子项/风险/推荐下一包
```

主 Agent 必须打开与结论相关的证据并核对集成代码；审查报告同样需要具体路径和反例。零测试、全 skip、没有实际运行的截图、假数据面板、未验证源码构建、未授权真实请求均不能支撑“已完成”。
