# Embit：工作模式、执行策略与验证环境

日期：2026-12-05。状态：待实现/验收。复用[公共契约](2026-12-05-agent-platform-contracts.md)的SessionService、TaskRunTree、ToolBroker、ContextSnapshot、Journal与预算；[提示词专项](2026-12-05-chipdeck-prompt-system.md)拥有唯一组合器，[模型配置](2026-12-05-model-configuration.md)拥有模型角色/绑定，[UI](2026-12-05-agent-platform-ui.md)拥有布局。模式仅配置工作方法和能力上限，不新增执行、授权、模型或任务权威。

## 1. 四个独立选择与默认行为

| 维度 | 值 | 改变什么 |
|---|---|---|
| WorkMode | ask / plan / build / review / debug / research / learn / integration / optimize | 目标、步骤、候选工具上限、交互和完成证据 |
| ExecutionPolicy | suggest / preview-then-execute / within-grant-auto | 对模式内有副作用动作的推进方式；不能增加权限 |
| EvidenceEnvironment | local / simulation / hardware；多目标用显式清单 | 允许工作的具体环境和证据身份，不由名称猜设备 |
| LayoutPreset | UI已有代码开发/硬件调试/时序测量/仿真验证/性能分析/资料排障等 | 只改面板位置与视图；不启动工具、切模式、授权或改证据类别 |

新会话默认`ask + suggest + local`，用户可显式保存项目默认，创建会话时展示继承来源与实际可用能力。切WorkMode不自动提高ExecutionPolicy、切ModelRole、扩大目标或启动外发；若已发布的模式绑定引用另一模型职责，预览列出将解析的实际模型配置，仍由原角色策略和Egress/预算判定。无模型、无网络、无板卡时，已有本地帮助、文件/证据查看和编辑补全继续可用。

local表示不接触模拟器/物理目标，可包含受管本地构建进程；它**不等于**local-only模型外发策略，任何远程模型/研究/embedding仍过S02。simulation仅使用绑定的SimulationSession/虚拟资源，hardware仅使用明确DUT/探针/仪器/连接代际。不能把硬件read当无副作用；读清零寄存器、探测/连接、扫描总线及表达式执行仍按实际effect判断。

## 2. 九种工作模式的可执行边界

下表列模式能够申请的工具上限，不代表已授予或都已交付。共同基础为有权project.inspect/read、已有日志/Artifact/知识索引的有界查询及纯本地preview；缺适配器显示具体缺项。文件写、进程、网络和设备操作分别经原服务；任何模式均不暴露任意shell作为绕过入口。

| 模式 | 默认方法与候选工具 | 默认禁止/需另选操作 | 完成出口与主要交互 |
|---|---|---|---|
| ask 问答 | 澄清问题，读选定资料/代码，给引用和不确定点 | 工程写、进程、网络研究、设备、委派执行 | 回答＋来源/未决问题；“生成计划”只提出模式切换预览 |
| plan 规划 | 本地结构/依赖分析、任务拆解、能力/费用preview；可保存受控计划Artifact | 修改工程、跑构建/脚本、连接设备、默认开始实现 | 有文件归属/依赖/验收/预算/停止条件的计划；用户选择后才转实现 |
| build 开发 | ChangeSet预览/应用、受管构建/测试、必要文件操作；已授权实际变更后按§7自动验证、独立review并有界debug/修复 | 擅自扩目录、删测试降标准、安装依赖/提交/push/发布或烧录作为默认收尾 | 修改摘要＋准确subject的必需验证/独立审查证据、失败项；未完成收尾不得仅以“代码写完”报任务完成 |
| review 审查 | 固定EngineeringEvidenceSubject，读Diff/源码/既有验证证据，核对缺陷 | 自动修复、保存源码、提交、启动任意进程/设备；运行新测试另起显式验证任务 | 按触发/影响/位置/证据列问题及覆盖范围；“未发现问题”不能等于全工程无缺陷 |
| debug 排障 | 症状→可区分假设→有界实验；日志、受管复现、选定调试/测量；修复用独立ChangeSet | 无证据连续试改、暗改电气配置、复位/flash/供电或写寄存器默认放行 | 根因证据/已排除假设、修复及回归或明确未定位；实验前显示目标/作用 |
| research 研究 | 本地检索＋显式ResearchPlan的官方/公开来源查询，版本/许可/可信度对比 | 网页命令执行、自动安装/吸收为skill、私有资料暗发搜索、覆盖代码 | 有版本/引用/差异/不确定点的报告；采纳知识/依赖是独立计划 |
| learn 嵌入式学习 | 解释选定工程、芯片/系统资料及直接服务Agent开发的技术，分步练习、检查用户提供的答案/既有结果 | 泛AI课程中心/复习卡运营、默认摄取整套AI教材、默认改真实工程/运行示例/写长期记忆、把合成输出称实测 | 项目相关讲解/练习/反馈及待验证项；运行练习须新显式实验计划或转build/debug |
| integration 集成 | SystemGraph/配置Diff、多组件BuildSet、Deployment/Validation计划和显式跨目标顺序 | 自动关联未选择工程/板卡、秘密同步、未授权部署、把partial验收标全通过 | 精确系统subject的集成证据、剩余责任、恢复材料；分阶段推进可中止 |
| optimize 优化 | 固定PerformancePlan基线/指标/方法/预算，受管测量、候选ChangeSet、回归比较 | 改指标/输入使候选过关、无限试验、自动采纳回归/噪声结果 | 基线/候选可比证据、实际改进/无收益/退化与限制；采纳或放弃可审阅 |

“保存计划/报告”仅向受控ArtifactStore写当前输出，受容量/访问/CAS约束，不是任意路径写权限；即使plan/review允许保存证据，也不能写工程目录。suggest允许保持未应用的提案Artifact，写工程须选择合适执行策略并具备相应grant。真实构建/test/debug尚未实现时继续读/分析与准备计划，不能用按钮或模拟结果替代。用户已移出泛AI教程/学习中心，learn仅为当前工程和嵌入式开发服务，不恢复被排除入口、课程订阅或默认教材索引；公益站签到与机场运营也不通过任一模式重新注册。

### 2.1 Plan/Build 的并行开发与进度强约束

Plan 与 Build 是两种已定义的 WorkMode，不新增第三种“并行”模式。Plan 负责形成可执行、可审查的工作图；Build 在有效权限和已冻结计划范围内执行工作图。`task.delegate`/`task.await` 是实际委派能力；提示词写着“并行”、显示多 Agent 卡片或生成派单文件，均不代表已启动并行任务。

- **Plan 的交付物** MUST 以同一工程/任务快照为基线，列出验收行为、任务依赖 DAG、每项唯一写入 owner 与精确文件 allowlist、冻结输入/接口摘要、预期输出、验证命令和证据类型、共享构建/GUI/硬件等资源约束、停止条件及当前可用执行槽。必须标出所有依赖已就绪、输入与接口冻结、写入范围互斥的独立任务，作为同一并行波次候选；串行边界必须记录具体依赖、冲突或资源原因。计划不得把待定接口当作已就绪，也不得要求 Plan 写工程、运行构建或派发子任务。
- **Build 的派发** MUST 重新核对计划基线、输入摘要、依赖、权限、预算、目标身份和真实可用的委派能力。只要有两个或以上互相独立且均已就绪的任务，父 Agent MUST 通过真实委派接口在可用并发额度内同时派发；不得仅因依次处理更方便而串行。每个子任务都绑定独立唯一的文件 allowlist、冻结上下文、验收与证据要求；共享文件只能有一个 owner。未就绪任务排队，不能提前消费依赖未交付的接口。
- **允许串行的条件**仅限：就绪任务不足两个、存在真实依赖、无法冻结接口/输入、写入范围不能互斥、共享资源或隔离环境不支持并发、授权/预算/服务并发额度不足，或运行时没有实际 `task.delegate` 能力。Build MUST 在进度记录里给出具体原因与解除条件；不能伪造子 Agent、并发状态或测试回执。串行原因消失后，重新评估当前就绪队列并并行派发。
- **交付即集成。** 父 Agent 收到任一任务结果后，先核对实际 diff 未越权、复跑其验收命令并记录真实退出码；通过后尽快集成、执行必要组合回归、更新状态入口并释放并发额度。失败项保留原始失败证据并回交修复，不能先把互不验证的分支都标完成。独立审查仍按验证计划执行，不因并行开发跳过。
- **持续进度** MUST 在开始派发、交付/集成、失败/阻塞和状态变化时更新。记录“已集成且验收通过 / 进行中 / 阻塞 / 下一项”、依赖与 owner、已用及可用并发额度、可复现证据/命令、ETA 或 `unknown` 与原因、解除条件。项目完成率以冻结范围中的验收行为为分母，只将已集成且可复现验证通过的行为计入分子；计划、spec、测试文件、派单、模型自述和单独子 Agent 的通过数都不算产品完成。范围改变须保存新的基线版本，不能用改分母制造进度增长。
- **限制和结束**：所有并行任务仍受父级 TaskContract、`allowedDelegations`、深度/并发/累计调用额度、执行策略、授权、预算、停止规则与同一 TaskRunTree 约束（见公共合同§18和本规格§3）；并行度取这些限制、实际可用槽位和资源安全能力的最小值。取消、超时或回执未知时保留原 operation/run 身份和占用状态，不能换节点/Agent 重放以伪造完成。

本节的 WorkMode 与基础模式切换合同已经定义；Build 的跨 Agent 并行派发、任务进度投影、执行资源隔离及收尾必须在运行时实现并逐项验收后，才可宣称 Plan/Build 生产闭环可用。文档要求不代表当前 Agent Host 已提供相应能力。

## 3. 执行策略、有效权限与自动停止

| 策略 | 有副作用动作的推进 | 批准与停止 |
|---|---|---|
| suggest | 输出可审阅提案，允许合法只读查询和用户明确保存的受控Artifact；不派发工程写/进程/设备 | 用户选执行时产生具体计划和策略切换；不能一句“建议已应用”冒充执行 |
| preview-then-execute | 先呈现真实对象/参数/输入摘要/影响，用户对具体计划选择执行后派发 | 原授权覆盖则复用，不重复申请相同权限；新范围须明确授权，错误保留原预览 |
| within-grant-auto | 在冻结TaskContract、模式上限、当前grants及预算内连续执行有界步骤；每步保留可追溯preview | 可复用已授范围，不能自动给自己批准、扩大预算或把危险操作降类；可随时停止 |

有效能力固定为模式上限∩执行策略∩当前调用者/项目grants∩祖先TaskRun权利∩目标/设备lease∩来源/Egress∩预算∩已实现adapter。服务在prepare和dispatch都计算，runtime裁剪工具集合，Host独立拒绝；角色文字、隐藏按钮、skill、模型建议均不能增加集合。读权限不足仅阻塞相应来源；缺写/设备/外发授权不阻塞其他合法本地工作。

自动策略必须绑定有限AutoRunLimits：总modelCalls/toolOperations、maxRepairRounds、maxElapsedMs、原预算引用、noProgressRounds和stopRuleRefs；无上限不启动。初始候选可为6次模型、20次工具、3轮修复、15分钟、连续2轮无进展停止，实际值取用户所选与祖先硬上限的更小值，UI显示后冻结；费用未知不能宣称金额硬保证。工具内部子步骤、子Agent及重试均计入父额度，不能换session重置。判断进展使用固定验收/subject与错误证据，不以模型自称为准。

预算/时限/重试上限、重复失败、依赖不就绪、来源/权限撤销、设备失联、证据失配、未知副作用或用户停止触发停止新准入。已dispatch按原取消/核对流程收敛，unknown与未结费用保留，不自动重放。续作从原回执和已完成检查点提出剩余计划；扩大限额/改目标须新preview，不能把“继续”当无限循环许可。commit/push/发布、依赖安装、烧录/供电等只有冻结动作及现有授权明确覆盖时才进入流程。

委派子Agent的`task.delegate`与`task.await`受同一有效能力计算（公共契约§18.1）：suggest只生成委派提案，preview-then-execute逐次预览批准，within-grant-auto仅限父TaskContract的`allowedDelegations`已声明且不更宽的条目；子run的模型请求、工具与修复轮次全部计入本节AutoRunLimits，深度、并发与树内累计上限见公共契约§18.3。子任务报告是数据，不改变当前模式、策略或授权；父模型结束后未被处理的子任务结果进入“需我处理”，不自动续问模型。AgentDefinition（公共契约§18.4）只引用本专项§4的PromptRole与模型配置的角色策略，不新增第三种角色来源。

## 4. 模式与提示词/模型的显式映射

当前PromptRole只定义`plan/build/review/debug/integration`；本规格不宣称已有九套模板。每次仅选择一个已发布的role模板版本；变体替换该role实例，不叠加第二role或另起组合器。

| WorkMode | PromptRole与所需变体 | 交付要求 |
|---|---|---|
| plan / build / review / debug / integration | 同名已有角色设计资产，按有效版本引用 | 仍需实现、评测和发布，资产存在不等于运行支持 |
| ask | plan，新增版本化`plan.ask`变体：回答/引用，不强制产出工作包 | F09完成最小组合与工具裁剪，未交付不能偷偷用默认build |
| research | plan，新增`plan.research`变体：来源/证据/选型方法 | S09/S10接发布版本，联网工具另等S18/S02 |
| learn | plan，新增`plan.learn`变体：嵌入式/工程解释、练习、反馈 | S09/S10验证项目相关教学输出、不默认摄取泛AI教材与禁止自动执行的轨迹 |
| optimize | debug，新增`debug.optimize`变体：冻结基线、假设与可比实验 | S09/S10接角色，实际实验等性能/构建/测量包 |

ModeDefinition引用roleTemplateRef、modePolicyRef、completionCriteriaRef及工具allowlist；模式事实仅投影到[提示词专项§4.1](2026-12-05-chipdeck-prompt-system.md#41-运行时上下文版本与模式投影)的`ChipDeckRuntimePromptContext.v2`：`mode.bindingRef/revision`定位原绑定，`mode.selection`直接使用本节ModeSelection，包含workMode/执行策略/environment/自动限额引用；`mode.limits`只读解析该引用的AutoRunLimits或为null。它不是第二个模式存储或授权来源，方法文字仍由明确发布的role变体贡献。禁止给严格v1 DTO添加模式字段，也不能用schemaVersion=1包装v2后放宽未知字段校验。新变体沿PromptService同一validate/compose/evaluate/publish，记录版本/来源，不允许普通资料通过appendSystemPrompt升权。缺v2模板/Schema或模式能力时返回ModeUnavailable及缺项；本地切到可用ask/plan需明确选择。

ModelRole的main/worker/reviewer/retriever/embedding是独立调度职责：问答/规划/学习默认沿当前main，开发执行沿明确worker、独立审查沿reviewer，研究的检索/rerank按实际服务选择retriever，索引仅用embedding。绑定由任务/角色策略记录并在preview展示，不由WorkMode字符串直接替换provider或开子Agent。UI布局、PromptRole、ModelRole、WorkMode四者均可追溯，互不充当授权。

## 5. 元数据、命令和切换事务

扩展既有contracts的session/task类型；SessionService唯一写会话模式，WorkspaceService只在已有Task/TaskRun创建/委派流程引用冻结模式，不另存可独立修改的“当前模式”。`SessionInputEntry.mode`仍指queue/steer输入投递方式，新增workMode/modeBindingRef，不复用或改释旧字段。

```typescript
type WorkMode = "ask" | "plan" | "build" | "review" | "debug" | "research" | "learn" | "integration" | "optimize";
type ExecutionPolicy = "suggest" | "preview-then-execute" | "within-grant-auto";
type EvidenceTarget = { kind: "local"; projectRef?: ImmutableReference }
  | { kind: "simulation"; targetRef: ImmutableReference; simulationProfileRef: ImmutableReference; sessionRef?: ImmutableReference }
  | { kind: "hardware"; targetRef: ImmutableReference; resourceBindingRefs: ImmutableReference[] };
type EvidenceEnvironment = { kind: "single"; target: EvidenceTarget }
  | { kind: "multi-target"; targets: { id: string; target: EvidenceTarget }[]; executionGraphRef: ImmutableReference };
interface AutoRunLimits {
  modelCalls: number; toolOperations: number; maxRepairRounds: number;
  maxElapsedMs: number; budgetRef: ImmutableReference;
  noProgressRounds: number; stopRuleRefs: ImmutableReference[];
}
interface ModeSelection {
  workMode: WorkMode; executionPolicy: ExecutionPolicy; environment: EvidenceEnvironment;
  definitionRef: ImmutableReference; autoRunLimitsRef?: ImmutableReference;
}
interface ModeBinding {
  id: string; revision: number; digest: string; sessionId: string;
  selection: ModeSelection; promptRole: PromptRole; roleTemplateRef: ImmutableReference;
  capabilityCeilingRef: ImmutableReference; modelRolePolicyRef?: ImmutableReference;
  completionCriteriaRef: ImmutableReference; createdByOperationId: string;
}
interface SessionModeChangeRequest {
  sessionId: string; expectedSessionRevision: number; expectedModeRevision: number;
  selection: ModeSelection; expectedTaskContextRef?: ImmutableReference;
}
interface SessionModeSnapshot {
  sessionId: string; sessionRevision: number; modeBinding: ModeBinding | null;
  currentOperationModeRefs: ImmutableReference[]; pendingInputEntryRefs: ImmutableReference[];
  capabilityPreviewRef: ImmutableReference;
  cursor: { streamId: string; streamEpoch: string; sequence: number };
}
interface SessionModeChangePlan {
  id: string; digest: string; sessionId: string; action: "apply";
  beforeRef: ImmutableReference | null; afterSelection: ModeSelection;
  expectedSessionRevision: number; expectedModeRevision: number;
  affectedPendingOperationRefs: ImmutableReference[]; affectedInputEntryRefs: ImmutableReference[];
  runningOperationRefs: ImmutableReference[]; effectiveCapabilityPreviewRef: ImmutableReference;
  contextBindingDigest: string; permissionEpoch: number; expiresAt: string;
}
interface SessionModeApi { // SessionService内部子接口
  queryMode(sessionId: string): Promise<SessionModeSnapshot>;
  previewModeChange(request: SessionModeChangeRequest): Promise<SessionModeChangePlan>;
  applyModeChange(command: CommandEnvelope<{ planRef: ImmutableReference }>): Promise<OperationReceipt<ModeBinding>>;
}
```

引用均通过同版runtime schema核对根/工程/目标/来源/版本；definition必须与workMode匹配，autoRunLimitsRef仅自动策略必填且其他策略不接受。多目标2..16项、id唯一、执行图节点全部可解析且有序依赖无环；共同物理DUT仍共享Host租约，不能借多个别名并发抢板。simulation缺session时仅能预览选择，实际启动通过原SimulationPlan；hardware选择不连接设备，dispatch另绑定当前dut/deviceGeneration。

AutoRunLimits由原Task/Session策略生成并封存，引用解析后的字段严格按上表校验：modelCalls/toolOperations/maxElapsedMs/noProgressRounds为有限正整数，maxRepairRounds为有限非负整数（0表示禁止自动修复），budgetRef与stopRuleRefs必须是当前允许的已登记预算/停止规则。上限取§3所述祖先/用户策略交集；实际已消耗和剩余额度仍由原Journal/预算账本计算，不能把prompt中的limits投影当新的额度或剩余计数。ModeSelection/AutoRunLimits的TS与运行时Schema由既有session/task contracts owner统一导出，prompt模块仅import/reuse，不复制环境或限额枚举。

F11 Registry由原owner贡献`session.mode`、别名`/mode`，effect=action-dependent，actions固定query/apply。query仅显式session上下文，返回本地当前绑定及能力，不要求preview；apply接受受控`{schemaVersion,requestType:"SessionModeChangeRequest",request}`输入文件并加`--preview`，调用previewModeChange返回SessionModeChangePlan和外层CommandPreview；也可用已有同类plan/digest+preview，二者互斥。实际apply只接`--preview-id --preview-digest`，不再接受输入文件改内容；外层action和领域action必须都为apply。query为query、apply为configuration，domainPlanRef仅新增`SessionModeChangePlan` kind。UI直接调用相同query→preview→apply流程，不经shell或建立第二预览。

preview与apply均不启动模型/工程工具/设备、预留推理费用或发布模板；apply仅提交模式绑定/CAS和准入变化，授权不足时原模式保持。planRef等通过原CommandEnvelope/Journal冻结，重复OperationId返回原回执；配置/权限/会话水位变化返PreviewStale并给具体冲突，不静默覆盖另一窗口。`/mode`帮助/补全只读实际注册模式及未可用原因，不能执行切换。

apply与prompt/queue/工具dispatch在既有会话准入协调域排序：先dispatch者保留原ModeBinding/PromptSnapshot/模型和回执，不能改写其结果；尚未dispatch且依赖旧模式的操作失效或needs-review，不能按新模式重释旧参数。当前模型回复若产生旧模式工具请求，下一新工具dispatch复验模式水位，拒绝过期请求并在安全边界提示续作；不为换模式自动再问模型或重放工具。新请求显式prepare新的ContextSnapshot与模式摘要后才准入。

会话modeRevision进入SessionSnapshot/Event、PromptSubmission和新Attempt的frozenManifest；Task声明requiredMode/验收策略，TaskRun/子session冻结modeBindingRef与父权利交集。改会话默认不回写已存在子任务；需要停止树或收紧父授权时走原cancel/revoke，不能用切ask假称所有后代停止。旧队列保留原正文/投递mode/模式引用，切换后不匹配的项needs-review，重新选择产生新的提交身份；取消与恢复不自动消费。in-flight与next-operation模式在UI分别展示，避免用户以为正在进行的烧录已变成只读。

queryMode的cursor复用公共事件游标，snapshot与模式/会话revision处于同一水位。新会话原子创建默认绑定；历史会话缺此字段时返回modeBinding=null并标历史模式未知，不猜权限或模板。首次新请求前以expectedModeRevision=0/beforeRef=null预览绑定；旧Attempt继续只读查询其原manifest，不能补写新模式冒充历史事实。迁移、备份和恢复保留模式版本/引用，缺模板可查旧产物但阻止相应新请求。

历史v1 PromptSnapshot/运行时正文、原manifest与评测builder保留原字节/摘要，查询和原回执恢复不需要也不补造ModeBinding。恢复后启动新的产品请求必须先完成上述模式绑定，再使用v2 runtime-context及匹配模板重新prepare；不能从旧PromptRole猜workMode，不能把旧正文直接改成v2后称同一次请求。当前8模板/22题资产仍是v1设计基线，F09/S09的v2资源交付与双版本测试见提示词专项§4.2，未交付前不得宣称模式已可运行。

### 5.1 旧模式回合的确定收尾

触发范围是旧Attempt的工具或下一模型请求在dispatch前发现ModeBindingStale；已派发的请求保持原绑定及原结果。接口仍为上面的`applyModeChange(...): Promise<OperationReceipt<ModeBinding>>`与公共`SessionService.prompt(CommandEnvelope<PromptSubmission>)`，配置操作和旧prompt分别使用原OperationId/回执；不新增停止服务或执行终态。模式配置成功仅表示新绑定已提交，不表示旧prompt已结束。

SessionService在同一准入协调域关闭该旧Attempt后续模型/工具派发，再由原Pi adapter收尾。对模型已产生但尚未派发的每个toolCallId，原ToolBroker持久记录`OperationReceipt.state="failed"`、`error.code="ModeBindingStale"`、`retryable=false`及零派发事实，发布带原toolCallId/工具OperationId的`tool-result`；原adapter把实际拒绝结果写入该会话工具配对。待批准工具的批准失效，不消费批准、不当已执行。已派发工具仍接收各自权威结果，不能把它们改写为模式拒绝。

adapter必须在不发起下一模型请求的情况下保存完整配对和检查点；只给SDK返回普通工具错误后让默认循环继续不符合本契约。全部已派发工作确定收尾且配对持久后，旧prompt以`failed + ModeBindingStale`发布一次`settled`，业务结果可显示受阻；随后SessionService发布可接收显式新prompt的权威状态，保留用户草稿，不能因旧prompt仍占busy而无法续作。新操作重新prepare使用当前绑定；不能复活原prompt或自动发送已失效的旧队列项。切换后按新绑定明确入队的合法条目仍按公共§16.5正常消费，不把切换本身当作新输入。

| 边界/错误 | 必须结果 |
|---|---|
| apply先提交，旧回复含一个或多个未派发工具 | 每个toolCallId均有真实拒绝配对，工具派发数0；旧prompt确定failed后可显式新发，额外模型请求0 |
| 同一回复已有工具dispatch，另一个仍待批准 | 保留已派发工具原结果；待批准工具拒绝且批准不消费；等待已派发工作收尾后再settled |
| 已派发工具/后代确有未知副作用 | 保持原interrupted/待核对、claim/未结预算及配对缺口；没有权威结果不得编造成功/拒绝结果或放行新prompt |
| 仅发生本地ModeBindingStale，所有已派发工作均确定收尾 | 使用failed，不制造effect-unknown或永久busy；若检查点持久失败，另按真实存储故障受阻，不能假称已settled |
| 用户cancel与旧Attempt收尾竞争 | 由原协调域和Journal唯一提交终态；先完成cancel准入关闭的按原取消流程核对后cancelled，先settled的只查询原回执；不得同时发两个终态 |
| 旧响应只有已派发模型的最终文本，没有新的工具/模型请求 | 按原绑定保留结果并正常收尾，不为切模式重问或把已完成回答改成失败 |
| 收尾写入后连接中断或runtime重启 | 先查原prompt/工具Journal与检查点，补投影而不补发模型/工具；配对缺口须按已持久真实回执核对，不能靠模型生成补齐 |

正例：build→ask后拒绝旧read工具、保存同toolCallId错误配对、旧轮failed，用户以新OperationId重新prepare后ask正常运行。基础例：切换时旧模型已给出无工具最终回答，保留其结果。反例：只返回工具error却继续SDK模型循环，或只丢弃回调留下未配对工具和永久busy；正确做法是关闭旧轮后续准入、持久真实配对、等待既有工作确定结束并发布原回执。

F09用固定Pi源码adapter与本地模型接收器验证单工具、多工具部分已派发、待批准、用户cancel竞争、检查点/回执丢失和重连；断言toolCallId配对与持久快照一致、额外模型/未派发工具计数0、原prompt只settled一次、合法新请求可准入。S10补子/孙unknown与队列/steer边界，UI分别显示模式配置成功、旧轮受阻及仍待核对的既有工作；不把mock adapter能停止当真实SDK已满足。

## 6. 交互、交付阶段与验收

顶部并列显示工作模式、执行策略、验证环境/目标数；模型独立显示，布局预设放视图菜单。选择模式可先看目的、工具上限、完成出口、未满足依赖及与当前配置的Diff；键盘/鼠标用同一流程，Esc退出保留草稿，IME选字不得触发切换或发送。提示词补全/改写仍沿专项§11，接受文本不会改变模式/策略；“转开发/运行实验”是明确命令，不能解析普通回答文本后自动跳转。

模式完成产物引用原Artifact/ReviewEvidence/ValidationEvidence/PerformanceReport及实际subject；结论可为满足、部分完成、受阻或需输入，必须列判据/缺口，映射原Task业务结果，不能新造第二套执行终态。仿真、录制、fixture与实机分栏，多目标某一项缺证据不把总任务标全通过。低权限/无板卡的局部输出可交付并标范围。

| 阶段/责任 | 必须交付 |
|---|---|
| F09 + F12基础 | ask/plan/build选择与ModeBinding、v1历史读取和v2模式事实Schema、匹配的新runtime-context资源/manifest及plan.ask变体、基础工具裁剪/上下文快照、真实UI切换与恢复；build在E02/E03前只有提案/只读能力，不假称已可写/构建；基础动作贡献等F11实际Registry |
| S09提示词阶段 | 发布其余role候选变体；真实v2组合/评测基线仅用F09已支持的ask/plan/build、suggest与local，limits=null。其余模式和自动策略保持待S10联调；严格Schema负例不作为合法自动绑定证据，原v1的8模板/22题保留 |
| S10完整模式 | 在同一v2 suite加入九模式、三策略/真实AutoRunLimits、TaskRun继承、队列/并发切换及回执；复用S09发布资源与runner，扩既有sessions/orchestration/roles，不另建模式服务进程；S09完成不以S10尚未实现的自动绑定为前置 |
| E及专业服务条件 | 写/构建/调试/测量/仿真/性能/多目标集成按各包可用能力开放；研究等S18/S02，知识等S07/S08，未交付分支只显示明确缺项 |
| S16完整门禁 | 汇总九模式实例、基础GUI/CLI及专业真实环境证据；fixture通过不能关闭硬件/真实模型缺项 |

| 验收 | 可复核断言 |
|---|---|
| AP16.04 模式/角色/布局正交 | 九模式均有方法/工具/出口；plan保存Artifact但工程hash不变，review写/提交计数0；布局切换不启动模型/设备；模式不冒充已有九模板、不暗换模型 |
| AP16.05 执行策略与自动限额 | 三策略与当前grants交集正确，低权限本地查询仍可用；自动修复次数/时间/预算/无进展停止，不能重开子Agent绕上限，超范围给具体预览不无限循环或重复申请既有授权 |
| AP16.06 切换/环境/完成判定 | 双窗口CAS、build→ask与dispatch竞争、旧回复工具/队列/子任务、取消/重启；先派发保留原绑定，未派发旧请求按§5.1配对拒绝且零自动续问，旧轮确定failed后显式新请求可准入，真实unknown不重放；虚拟/实机/多目标身份与批准不串，hardware只读副作用正确归类，部分目标缺证据不标全通过 |

上述AP16.04–.06联动AP21.03/.05验证：v1未知mode字段拒绝、旧v1可读且不补造模式；v2缺绑定或投影与真实ModeBinding/限额不符时零请求；新manifest的变量Schema与正文版本匹配；同一模式切换后的新v2快照摘要变化而旧记录不变；缺v2资源不退化成v1发送。仅旧v1夹具通过不关闭这些模式验收。

新增ModeUnavailable/ModeBindingStale等错误由F04公共注册表登记；测试在原runtime/session/orchestration套件扩展，保留固定输入、实际工具计数、操作/模式引用、源码subject与截图。本规格未运行模型或硬件，不将设计资产、静态页面或待创建接口标为已完成。

## 7. 写完代码后的自动验证、审查与排障

本节落实开发任务的默认收尾：每批已实际应用且稳定的ChangeSet进入“静态/编译/测试→独立review→必要时复现/修复→新subject复验→最终结果”。它是既有Task/TaskRunTree中的阶段及证据投影，执行仍走原ToolBroker、OperationJournal、Build/Test/Document服务；不新建第二个自动修复进程、私有队列或“完成”终态。界面写文件结束只表示变更已落地，不能跳过所要求的验证和审查。

### 7.1 触发、计划与授权

每个开发Task在第一次工程写入前冻结[工程生命周期§3.8](2026-12-05-agent-platform-project-lifecycle.md)的ValidationPlan：验收要求、静态/构建/测试/独立review方法、原测试保护、回归范围、执行计划/权限与原预算引用。applyChangeSet确定提交、全部选定条目完成并核对实际finalSourceManifest之后，服务以原apply OperationId与final manifest去重登记一次收尾触发。逐字编辑、尚未应用的提案、partial/unknown写入、自动保存草稿不触发另一轮；明确接受部分结果后先固定其实际manifest及适用范围，不能给未完成范围自动标通过。

已有授权覆盖的本地静态检查、编译/测试及只读review自动继续，不反复弹出“是否开始审查/是否再测试”。具体命令、工作目录、输入与scope始终来自冻结方法/计划，不能把“自动debug”变成任意shell/安装依赖的许可。review和debug是原任务方法或已冻结子任务角色，不偷偷改用户会话默认模式；原ModelRole/Egress与祖先grants仍复验。

| 当前策略/环境 | 收尾推进规则 |
|---|---|
| suggest、ask/plan/review只读任务 | 只分析已有文件/证据或提出具体验证/修复方案；不会因为称“review/debug”就自动写工程或跑进程 |
| preview-then-execute的已选开发计划 | 已展示并获范围授权的验证/review按计划自动执行；出现新的修复Diff时生成对应ChangeSet预览，未被已有明确执行选择覆盖的改动等待选择，不重复索取已经有的读取/运行权限 |
| within-grant-auto | 在原冻结目标、路径、动作、权限及有限AutoRunLimits内可自动最小修复、生成新subject并复验；新范围/预算/方法/验收改变需新预览，不能自行批准 |
| simulation/hardware | 必需验证可引用对应原领域计划；烧录、复位、供电、寄存器/总线写、主动刺激和读副作用各守专属授权/lease，软件编译成功不授权自动接板 |

缺测试入口/工具链/模型预算/独立reviewer等只阻止相应必需阶段，保留已完成代码和可运行的独立检查；不能安装未知依赖、把本地结果换名实板结果或将必需步骤改optional。原任务确实只要求提案/静态分析时按其范围完成，不为每条问答额外开启开发流水线。

### 7.2 Task阶段与逐轮证据

扩既有Task检查点记录`validationPlanRef`、`closureIterationId`、各requirement对应的`currentSubjectRefs`、`stage`、`activeOperationRefs`、`failureEvidenceRefs`、`hypothesisRef?`、`candidateChangeSetRef?`及`resultClaimSetRef?`。stage只取`validating/reviewing/reproducing/repairing/revalidating/completing/blocked`作为任务业务进展；运行/取消/unknown仍读取原回执，不把这些词加入OperationReceipt.state。修复轮数、已用模型/工具/时间及余额从原父预算/Journal投影，不能在该检查点另开计数器或重置额度。

| 阶段 | 输入与实际动作 | 进入后续阶段的条件 |
|---|---|---|
| validating | 冻结实际源码清单，逐项准备准确EngineeringEvidenceSubject；按ValidationPlan执行适用静态检查、编译、测试并保留真实计数/日志 | 无未知且必需验证满足才进入reviewing；失败先保留原证据并进入reproducing；缺环境为blocked，独立可做项仍可完成 |
| reviewing | 独立review run取得准确Diff、必要源码/接口/测试与原验证证据，按工程§3.7记录执行来源和实际读取范围 | 必需review无未决阻断finding方可completing；发现问题回到reproducing；只有作者总结/未读范围为incomplete |
| reproducing | 从原失败命令/输入/环境或明确源码反例建立可区分假设，登记预期观测和最小复现/检查方法 | 证据支持一个具体修复方向才进入repairing；不可复现保留inconclusive/后续取证，不不断猜参数或把问题关闭 |
| repairing | 在当前策略允许下准备/应用最小ChangeSet，保留假设、原失败、改动与回归测试关联 | 写入确定完成后生成新final manifest/新subject进入revalidating；partial/unknown按原恢复流程停止新增修复 |
| revalidating | 新subject先执行原失败用例与受影响检查，再按计划完成全部必需的当前验证和独立review | 新旧方法/目标/输入一致且缺陷已消除才更新结论；失败进入下一有额度迭代，不能沿用旧版本passed |
| completing | checkEngineeringEvidence核对所有必需subject/方法、后代收尾与结果claim，生成已做/未做/局限清单 | 全部必需项满足才按原Task规则完成；代码落地、review同意、模型回复结束均不单独满足 |
| blocked | 显示具体缺项/失败/剩余额度/原操作引用及可执行恢复入口 | 保留草稿/源码/证据，显式解决依赖或新计划后再准入；重连/定时器不自动重跑未知操作 |

编译失败阻止依赖该产物的测试；与失败独立的静态检查可继续，不能为凑整齐流程执行不存在的固件。只读源码反例能证明部分缺陷时可记录该依据，仍不能声称运行复现成功；缺行为验证的修复保留相应未验证项。review只读，修复始终返回有写权限的原开发run/明确委派者，不能由review意见触发未授权写入。

### 7.3 修复边界、停止与恢复

每轮修复必须关联原失败Artifact、归一化failure fingerprint、假设与可推翻它的观测、具体ChangeSet和新验证结果；“源码hash变了”“模型更有信心”不算进展。progress只按冻结验收/原错误及新观测变化判断：原失败解决且无相关回归，或用真实新证据排除假设并推进已计划的下一判别步骤。相同错误反复换描述/工具、改测试使之跳过、重开子session都不重置noProgressRounds/maxRepairRounds。默认候选上限沿§3的3轮修复/2轮无进展/有限总调用和时长，实际限额只取当前授权与父上限交集。

原始测试/fixture/断言/过滤器受ValidationPlan.testIntegrityRef保护。模型可以增加必要回归测试，但不得靠删除断言、改预期、减少发现集、skip失败用例或降低门槛把原失败藏起来；确需更正测试/要求时按工程§3.8提出独立可审阅变更，保留旧失败且不算旧标准已通过。审查发现的阻断问题不能用多数票清除，实测失败不能被模型judge评分抵消。

到达预算/时间/修复轮数/无进展上限立即停止新准入，保留最后稳定subject、所有尝试及明确剩余问题；不自动升级更贵模型或申请无限预算。取消在原Task树协调域关闭新验证/review/debug/修复派发，按原Operation/claim收尾；已写代码不因cancel自动回滚，旧失败不丢。超时/工具或模型结果unknown保留原待核对/预算，不能为了复现再发同一副作用。正常失败且确认未在运行的测试可按冻结复现计划以新Operation执行一次有预算尝试；这是明确复现实验，不是重放未知操作。

恢复先根据原iteration/operation/claim与源码manifest核对进展，显示哪些步骤真正完成；检查点恢复不自动重发模型、写入或测试。用户明确恢复后仅对仍符合原计划/授权/剩余额度且确认未执行的新步骤准入；已完成项用匹配证据引用，未知先核对。运行中用户修改文件或切换模式使当前subject/未派发准入失效，先保留原结果再按新的明确选择准备，不抢写用户改动、不自动提高策略。

### 7.4 验收与实施归属

S10在原`orchestration/tasks.ts`、`mode-policies.ts`、`checkpoints.ts`及run-tree测试扩本闭环；E02/E03及相应测试包提供ChangeSet/subject/真实构建与测试结果，S09提供[提示词§12](2026-12-05-chipdeck-prompt-system.md)结果事实检查，独立review沿工程§3.7。F09未实现工程写/构建时只提供只读/提案基础，不能用fixture声明完整自动闭环；没有新增F09必须等S10的依赖。没有硬件时可完成合法软件闭环，实机必需项仍明确未完成。

| 用例 | 必须断言 |
|---|---|
| 实际改文件后静态/编译/测试成功，独立review无阻断 | 同一apply/final manifest只触发一次收尾；实际用例数与准确subject可查，不重复弹权限；完成清单区分软件和未要求/未运行硬件 |
| 编译/测试失败→复现→最小修复→新subject通过 | 原失败命令/日志保留；原失败及受影响回归真实重跑，全部必需当前证据与独立review齐全；不能只跑一个新增测试称全通过 |
| reviewer发现遗漏、第二reviewer同意作者但未读源码 | 未读者incomplete，原finding不靠票数消失；有证据的修复后重新验证/审查 |
| 删除失败断言、全skip、改expected/fixture或方法版本 | testIntegrity/验收检查拒绝自动完成；测试更正须独立变更依据，新计划不覆盖旧失败 |
| 修复无进展/预算耗尽、缺工具链/独立review模型 | 到上限停止新请求，显示准确受阻阶段/剩余；不换session清零、暗装依赖或作者自审冒充 |
| cancel与验证/子review注册竞争、工具unknown、恢复 | 不漏后代；旧op查询和源码事实保留，重启零自动重放；unknown不报已停止或任务完成 |
| suggest任务、切模式、硬件验证未授权 | 工程写/进程/设备调用数符合原能力；不因收尾工作流隐式提权或把构建当实板验收 |

正常例是修复真实编译错误后自动做本地测试及独立review再交付；基础例是用户仅要求只读审查，输出有范围的问题清单而不自动修改；错误做法是写完文件立即报全完成，或不断改测试直到绿。沿AP16.01/.03/.04–.06、AP19.04、AP21.05及既有构建/测试AP验证，不新增AP编号或用模拟流程冒充产品实证。

### 7.4a 多模型审查与有界升级

本闭环消费[模型配置§3.1](2026-12-05-model-configuration.md#31-基于证据的多模型策略与上下文稳定性)，不另设选模、预算或执行权威。简单步骤默认单模型，开发任务原ValidationPlan要求的独立审查仍必须完成；不能把Single理解为跳过收尾验收。可选级联为低成本模型产出→读取实际证据的独立评估→必要时已授权强模型续作；可选交叉审查为原模型产出→独立只读reviewer反馈→原开发run修订。两者均复用TaskRunTree、只读角色和原有限AutoRunLimits；不对每次文件读取/测试调用额外启动模型。

初期每批稳定ChangeSet使用一个独立reviewer；后续增加不同模型家族的reviewer须在已验证角色策略和有限父预算内，不能承诺错误独立或以票数判正确。评分及阈值仅辅助路由，不沿用外部产品的分数门槛作为验收；发现问题必须关联准确subject、位置、触发及证据。硬性构建/测试失败、阻断finding和必需实板证据缺失不能被高分抵消。审查者无写/提交/进程/设备权限，需要新测试时由具备授权的验证run执行，再将结果交审查者读取。

主开发run在当前策略允许下消费反馈并修订；只读结果不自动引发新模型请求。自动接力须由冻结TaskContract/allowedDelegations及既有autoClose或收尾计划明确覆盖，否则结果进入原“需我处理”。修订后生成新subject并重新验证/审查，旧passed不挪用。取消、恢复、来源撤权、预算耗尽与unknown沿§7.3及公共契约收尾；主模型稳定仅是成本偏好，不阻止当前权限收紧。
