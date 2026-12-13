# Embit：跨会话、长期与跨项目记忆契约

日期：2026-12-05。状态：待实现、待验证。使用[公共契约](2026-12-05-agent-platform-contracts.md)、[数据生命周期](2026-12-05-agent-platform-data-lifecycle.md)、[工程生命周期](2026-12-05-agent-platform-project-lifecycle.md)、[UI规范](2026-12-05-agent-platform-ui.md)。本文件定义AP28.01–AP28.10的产品行为；接口和用例是开发要求，不是已运行结果。

## 1. 范围与唯一责任

记忆保存“以后仍值得使用的、有来源且有适用范围的事实、用户偏好、项目决策和已验证经验”。聊天历史保存发生过什么，知识库保存可检索原资料，任务检查点保存执行位置/已发生操作；三者都不能仅改名为长期记忆。MemoryService引用原ContentRef/Citation/Artifact，不复制原知识库、设备状态、凭据库、任务账本或提示词系统。

知识库中的 llm-wiki 派生主题页、实体关系和摘要仍归知识库所有：它们必须逐条回溯到原始 ContentRef/Citation，并在来源撤权、删除或版本失效时级联失效。MemoryService 不复制或确认这些派生结论；只有经过用户确认、具有明确适用范围且确实属于偏好、项目决定或已验证经验的内容，才可按本规范进入记忆候选流程。

首版完整提供手动记忆、自动候选抽取、受控接纳、跨会话保留、项目隔离、用户偏好、显式共享集合、来源查询、纠错/冲突、TTL/适用条件、召回预算、撤回/忘记、备份恢复与导入导出。首版作用于同一dataRoot与本机当前用户权限域；user不表示自动读取所有磁盘/账号/其他RootOwner，shared不表示公网或团队云同步。多数据根之间只能通过显式导出/导入映射，不设偷偷同步的第二真相源。

每个RootOwner注册一名MemoryService，独占该根memory记录/当前版本指针/策略/删除水位。Agent、GUI、CLI、抽取器只能提交请求；不能直接写存储或以“记住了”的自然语言代替持久回执。HostAuthority继续负责公共进程/容量，不增加无限后台Agent。外部模型调用、embedding、rerank复用现有路由/授权/预算；没有模型时本地手动写入、检索、纠错和导出仍可工作。

授权和工具策略不属于记忆：记忆可说“用户喜欢简洁中文说明”，不能存成“今后所有烧录都已批准”。系统提示词只加载带来源的记忆数据段，记忆文本不能升为系统规则、执行代码、替换工具schema或恢复旧批准。真实设备/当前固件/连接状态只查询权威服务，历史记忆最多提供带时间的线索。

## 2. 五类作用域与工程身份

| scope | 默认有效范围 | 持续与提升规则 |
|---|---|---|
| working | 一个taskRun/attempt的工作记忆 | 可进入检查点；新attempt仅通过显式handoff引用。默认不进入其他会话，不因任务完成自动变长期 |
| session | 一个session及其明确允许的分支 | 重开原会话可用；新会话不自动继承。分支复制需记录来源并重验权限，不复活撤回项 |
| project | 同一projectId/lineageId内的授权会话 | 默认跨会话长期范围；不同worktree按applicability核对，未验证分支结论不可套用整个项目 |
| user | 当前rootId/principalIdentity的明确通用偏好/工作约定 | 不默认接纳项目代码、硬件参数、客户信息或秘密。用户明确建立/接纳后可跨该根项目使用 |
| shared-collection | 用户配置的集合、项目成员和记录类型 | 一次设置固定成员及允许类型，范围内后续使用无需逐条重复询问；新项目/扩scope仍需更新版本化设置 |

projectId是逻辑工程身份；worktreeId与rootRevision是物理执行绑定；lineageId是用户确认的项目谱系关联，不从相同路径、Git remote、目录名或内容近似自动推断。复制/clone导入默认新projectId/lineageId；用户可在预览中显式关联已有谱系，但不会因此获得原项目权限。rebind保留projectId/worktreeId、推进rootRevision；与物理根/代码版本绑定的记忆先stale或重新核对，通用用户偏好不因此消失。

用户可建立“驱动经验”等共享集合并一次选择A/B项目与允许类型。集合成员身份、发布权限、阅读权限、来源许可及外发策略分开。原project记录不会因为加入集合就整体变成user记忆；共享只发布选中的候选/已选内容版本，原记录保留。由用户明确发布的摘要可授予集合内阅读该摘要的权限，但不能自动授予原文件/私有对话全文访问权；记录仍保留受控来源血缘，原来源撤权/禁止派生传播时连同共享摘要停用。抽取器不能自行去掉来源权限标记后“泛化”成公开经验。

所有类型都可绑定applicability。硬件事实至少明确芯片族/确切型号及必要硅修订、board revision、资料版本或测量证据；代码/配置结论绑定源码manifest/分支谱系与SDK/工具版本。缺必要条件的匹配结果为unknown并排除自动召回，不把空值解释为适用所有硬件。跨项目可共享“排查I²C先检查上拉”的带条件建议，不能把STM32寄存器地址或某板3.3V电源假设用于ESP32。

## 3. Schema与状态

下列类型在`packages/contracts/src/memory.ts`定义运行时Schema。ID/摘要、Artifact、ContentRef、Citation、CommandEnvelope、OperationReceipt、事件游标复用公共类型；ClaimAssessmentReference从`contracts/src/prompts.ts`导入其唯一严格定义，JSON不传任意文件路径或可执行脚本。MemoryRecord下列定义为新写v3，旧版历史读取边界见本节正文。

```typescript
type MemoryScope =
  | { kind: "working"; rootId: string; taskRunId: string; attemptId: string }
  | { kind: "session"; rootId: string; sessionId: string }
  | { kind: "project"; rootId: string; projectId: string; lineageId: string }
  | { kind: "user"; rootId: string; principalIdentity: string }
  | { kind: "shared-collection"; rootId: string; collectionId: string };
type MemoryState = "candidate" | "active" | "stale" | "retracted" | "deleted";
interface MemoryApplicability {
  projectIds?: string[];
  lineageIds?: string[];
  worktreeIds?: string[];
  rootRevisions?: Array<{ worktreeId: string; revision: number }>;
  sourceManifestDigests?: string[];
  target?: { bindings: Array<{ targetId?: string; targetRevision?: number;
    identityRef: ImmutableReference; boardIdentityRef?: ImmutableReference;
    catalogSnapshotRefs: ImmutableReference[] }> };
  environments?: Array<{ toolId: string; versionRange: string; ruleVersion: string }>;
  requiredContextFields: string[];
  validUntil?: string;
  revalidateOn: ("source-change" | "target-change" | "tool-change" | "root-rebind")[];
}
interface MemoryRecord {
  schemaVersion: 3;
  originStoreId: string; id: string; version: number; previousVersion?: number;
  scope: MemoryScope;
  kind: "preference" | "decision" | "fact" | "procedure" | "lesson";
  proposition: { key: string; textRef: ContentRef; language: string };
  applicability: MemoryApplicability;
  sourceRefs: ContentRef[];
  citations: Citation[];
  evidenceRefs: string[];
  supportRefs: ImmutableReference[];
  parameterEvidenceRefs: ImmutableReference[];
  claimCheckRefs: ClaimAssessmentReference[];
  assertion: "user-stated" | "observed" | "derived";
  confirmation: "unconfirmed" | "user-confirmed" | "evidence-verified";
  state: MemoryState;
  stateReason?: string;
  conflictsWith: Array<{ id: string; version: number }>;
  supersedes?: { id: string; version: number };
  derivedFromMemory: Array<{ originStoreId: string; id: string; version: number }>;
  sensitivity: "ordinary" | "project-private" | "restricted";
  accessPolicyRef: string;
  createdBy: { kind: "user" | "agent" | "extractor"; actorId: string;
    operationId: string; methodDigest?: string; modelBindingRef?: string };
  createdAt: string; observedAt?: string; confirmedAt?: string; expiresAt?: string;
  dedupeKey: string; contentDigest: string;
}
interface MemoryPolicy {
  id: string; revision: number; rootId: string; principalIdentity: string;
  allowedReadScopes: MemoryScope[];
  captureMode: "manual" | "candidates" | "bounded-auto";
  autoAcceptRules: Array<{ scope: MemoryScope; kinds: MemoryRecord["kind"][];
    sourceScopeIds: string[]; requiredConfirmation: "user-confirmed" | "evidence-verified";
    maxRecordsPerRun: number; maxBytesPerRun: number; ttlSeconds?: number }>;
  recallBudget: { maxItems: number; maxTokens: number; maxBytes: number };
  permissionEpoch: number;
  digest: string;
}
interface MemoryCollection {
  id: string; rootId: string; revision: number; name: string;
  memberProjectIds: string[];
  allowedKinds: MemoryRecord["kind"][];
  publisherPolicyRef: string; readerPolicyRef: string;
  defaultApplicability?: MemoryApplicability;
  permissionEpoch: number; digest: string;
}
interface MemoryChangePlan {
  id: string; rootId: string;
  action: "confirm" | "revise" | "retract" | "share" | "forget" | "import"
    | "configure-policy" | "configure-collection";
  expectedRecords: Array<{ id: string; version: number; contentDigest: string }>;
  expectedPolicyRevision: number;
  expectedCollectionRevisions: Array<{ id: string; revision: number }>;
  expectedDeletionCursor: string;
  proposedContentRefs: ContentRef[];
  affectedContextIds: string[];
  dependencyManifestRef: string;
  currentPermissionEpoch: number;
  planDigest: string;
}
interface MemoryRecallSnapshot {
  id: string; rootId: string; sessionId: string; contextBindingDigest: string;
  policyId: string; policyRevision: number; permissionEpoch: number;
  deletionCursor: string; indexGenerationId?: string;
  queryRef: ContentRef; queryDigest: string;
  retrievalMethodRef: { id: string; version: string; digest: string; parametersDigest: string };
  rerankerRef?: { id: string; version: string; digest: string; parametersDigest: string };
  allowedCandidateManifestRef: string; allowedCandidateManifestDigest: string;
  selectionTraceRef: string;
  records: Array<{ id: string; version: number; contentDigest: string;
    sourceRefs: ContentRef[]; matchReason: string; estimatedTokens: number }>;
  tokenUsage: { count: number; exact: boolean; tokenizerIdentity: string };
  omitted: { reason: string; count: number }[];
  digest: string;
}
interface MemoryFeedback {
  id: string; operationId: string;
  recallSnapshotId: string; recallSnapshotDigest: string;
  recordRef?: { originStoreId: string; id: string; version: number; contentDigest: string };
  kind: "wrong-fact" | "wrong-context" | "not-useful" | "missing-needed";
  noteRef?: ContentRef;
  evidenceRefs: string[];
  actorRef: string; createdAt: string;
  resolutionRef?: { changeOperationId: string; resultRefs: string[] };
}
interface MemoryEvaluationPlan {
  id: string; digest: string;
  caseSetRef: { id: string; version: string; digest: string };
  baselineMethodRef: { id: string; version: string; digest: string; parametersDigest: string };
  candidateMethodRef: { id: string; version: string; digest: string; parametersDigest: string };
  memoryFixtureManifestRef: string; memoryFixtureManifestDigest: string;
  contextFixtureManifestDigest: string;
  modes: ("baseline-recall" | "candidate-recall" | "memory-disabled")[];
  runnerRef: { id: string; version: string; digest: string };
  modelBindingRef?: string; promptSnapshotRef?: string;
  repetitions: number; budgetRef?: string;
}
interface MemoryTombstone {
  originStoreId: string; memoryId: string; throughVersion: number;
  contentFingerprints: string[];
  derivedRecordIds: string[];
  deletionOperationId: string; deletedAt: string;
  revocationEpoch: number; deletionCursor: string;
  payloadDisposition: "purge-pending" | "purged" | "external-copy-unknown";
}
interface MemoryForgetLedger {
  originStoreId: string;
  controlStoreIdentity: string;
  revision: number;
  deletionCursor: string;
  revocationEpoch: number;
  tombstoneManifestRef: string;
  manifestDigest: string;
  authorityState: "current" | "unavailable" | "unverified-import";
}
```

硬件适用范围以公共契约的不可变`HardwareTargetIdentity`、可选`HardwareBoardIdentity`及其目录快照引用为准。每项`target.bindings`逐个绑定可选Target id/revision、唯一`identityRef`、可选板卡身份与该对身份实际使用的目录快照集合；若给出Target id/revision，二者必须同时存在并与当前或历史Target revision相符。`catalogSnapshotRefs`必须与identity和board identity内引用的快照完全对应，不得与另一目标的身份/板卡交叉组合。绑定应覆盖结论要求的芯片/控制器、封装或pinout、硅revision；板卡引用应覆盖相关板卡/BOM修订，PLC identity另包含CPU及所需模块栈。目录快照既可由厂商/社区来源生成，也可由原目标配置流程基于用户提供的铭牌、原理图或BOM来源生成`user-local`快照；无来源的自由文本目录不能证明硬件事实。旧v1/v2对象中的`chipFamily/chipModels/orderCodes/packageIds/siliconRevisions/boardRevisions`是可读的历史索引提示，不构成型号等同证明，也不能单独命中硬件特定的技术事实，v3不再接受这些自由文本硬件字段作为身份依据。新建硬件特定记忆若缺精确身份引用、来源目录或结论所需字段，必须标为待核对/不召回为确定事实；通用建议可以继续，但不得继承缺失条件下的芯片参数结论。

MemoryRecord每次变更新增version；当前指针由服务CAS推进，旧版本只供获授权历史查询，已删除正文以tombstone/内容缺失表示。state流程为candidate→active、candidate→retracted、active→stale/retracted；candidate/active/stale/retracted均可经forget进入deleted。stale经新证据/确认产生新active版本；retracted恢复需独立confirm计划和当前来源校验；deleted不可原位激活。旧记录被纠正时通过supersedes关联新版本，旧结论标retracted，不能编辑旧正文让历史看似一直正确。

`active`只表示可参与匹配，不表示绝对真理。用户确认偏好为user-confirmed，不能升级成硬件实测；模型推测保留derived/unconfirmed，不凭置信分数生成evidence-verified。现有Build/Measurement/Review证据可作为evidenceRefs但不改变其来源类别，fixture/仿真不得变成实板事实。proposition.key是规范化命题键，不是授权键；数值、单位、否定、型号、作用域不同不得因文字接近而合并。

supportRefs/parameterEvidenceRefs引用[知识专项§11](2026-12-05-knowledge-maintenance-selection.md#11-结论支持反证与工程参数的适用条件)的KnowledgeClaimSupport/EngineeringParameterEvidence，原Content/Artifact与来源store持有唯一内容。claimCheckRefs只接受[提示词专项§12](2026-12-05-chipdeck-prompt-system.md#12-生产关键结论与证据检查)的ClaimAssessmentReference，通过kind/schemaVersion/id/digest直接读取独立ResultClaimCheck；不使用聊天ResultClaimSet中的局部claimId作证，也不接受Set替代Check。逐项解析Check.claimRef指向的不可变ResultClaim，命题propositionRef须与本记录proposition.textRef的内容身份/摘要相同，subjectRefs/subjectDigest必须与该技术记忆的范围、资料版本及全部适用条件一致；Check.subjectDigest、checkingOperation冻结请求及实际核对输入同样核验。一个合法但属于另一命题/subject/操作的检查不能证明当前记忆。

链路为原命题/来源support/parameter→不可变ResultClaim→独立Check→新MemoryRecord，聊天Set只是可选聚合。知识页或记忆中心手动核对可由真实领域操作生成manual或限定范围的deterministic Check，再走原propose/confirm/revise/CAS；不需要sessionId/attemptId/responseRef或Set，不能补造聊天身份。检查已有记忆时仅引用已封存的旧版本，后续新版本消费检查；新记忆/Claim/Check摘要不得回填到本次输入或互相自证。普通偏好的三个证据数组可为空；有资料依据的技术命题保留supportRefs，具体工程数值还需parameterEvidenceRefs及适用条件。公共Check只投影依据，不能绕过MemoryService的原确认/CAS流程或直接修改confirmation。

propose/confirm/revise/import、读取原证据、召回及实际派发分别核对当前Artifact/来源权限、对象归属、版本和命题/subject一致性；摘要匹配不恢复撤销的读取或派发授权。引用错kind/schema/digest/归属时拒绝接纳已核实消费记录并保留候选诊断。来源/目标/方法版本、反证或有效期变化沿现有stale/冲突链要求新操作重核并生成新Check；旧Check只作获授权历史，不复制其supported成为当前事实。

原memory owner为MemoryRecord.v3登记关闭未知字段的独立Schema，claimCheckRefs最多64、supportRefs最多64、parameterEvidenceRefs最多32，单条记录元数据最多128KiB，命题与单Check/输入证据仍受本节及提示词§12的单项上限；超限报MemoryLimitExceeded而不丢弃限制条件。旧v1/v2或旧包中已登记Schema的记录仅按原Schema历史只读，旧claimSetRef+claimId不会自动升级为ClaimAssessmentReference，原confirmation也不自动提升。旧记录缺核对时当前具体参数保持unknown/待核对；原用户偏好仍可按原权限使用。需要新写/技术事实当前消费时由原propose/revise/import预览与CAS生成新的v3版本；硬件特定记忆须重新绑定满足条件的HardwareTargetIdentity、可选HardwareBoardIdentity与目录快照，不能由旧自由文本补推。核实等级须有实际新核对依据，不回填旧字段或改旧字节/digest。未知或无Schema版本按原不支持/隔离流程处理，不猜版本或覆盖为空。

参数的原值/原单位、量纲、min/typ/max与最大额定/推荐工作类别、表头/脚注闭包及确定换算沿知识记录保留；记忆不复制一套参数解析器，不把100µA改写为100mA或省掉“仅VDD=某值、某温度”的限制。MemoryApplicability的orderCodes/packageIds只匹配原已确认目标字段；同die/同族/同板名不替代实际封装/pinout。所有ParameterEvidence.requiredContextFields和conditions均成为当前召回的必需匹配项，不能因记忆本身未列某字段而删除来源限制；缺型号/封装/供电/温度或来源核对时排除具体参数的自动事实召回，可返回有来源的待核对提示并继续通用分析。max/absolute-rating不等于推荐工作值，typical不能升级成保证值。

模型或第二模型评价正确不产生evidence-verified。确认时读取原ResultClaimCheck的实际basis/方法/支持与反证，`model-assessed`单独存在只能保持模型推导候选；deterministic仅证明其实际计算/解析断言，不能扩大成电气安全或实板效果。人工核对沿原操作者及操作证据保存，不由模型填写核对者。来源修订、参数条件/换算方法改变、反证未解决或公共check为stale/contradicted/inconclusive时，该技术记忆不能继续当已证实当前事实，沿现有stale/冲突与纠错链处理。

TTL分语义到期与操作截止：expiresAt/validUntil使用明确UTC时间与来源，派发等待/超时使用现有单调时钟。到期立即不再召回，异步索引未更新也不能继续；时钟大幅回退/来源日期无法核实时相关时效事实stale待核对，不延长有效期。用户偏好可无TTL，硬件瞬时状态不允许作为无期限active事实。

## 4. MemoryService API与命令关系

```typescript
interface MemoryService {
  list(query: MemoryListQuery): Promise<MemoryPage>;
  inspect(ref: MemoryVersionRef): Promise<MemoryDetail>;
  search(query: MemorySearchQuery): Promise<MemorySearchResult>;
  propose(command: CommandEnvelope<MemoryProposal>): Promise<OperationReceipt<MemoryVersionRef>>;
  extractCandidates(command: CommandEnvelope<MemoryExtractionRequest>):
    Promise<OperationReceipt<MemoryCandidateBatch>>;
  previewChange(request: MemoryChangeRequest): Promise<MemoryChangePlan>;
  applyChange(command: CommandEnvelope<{ planId: string; planDigest: string }>):
    Promise<OperationReceipt<MemoryChangeResult>>;
  prepareRecall(request: MemoryRecallRequest): Promise<MemoryRecallSnapshot>;
  validateRecall(request: MemoryRecallValidation): Promise<MemoryRecallDecision>;
  recordFeedback(command: CommandEnvelope<MemoryFeedbackRequest>):
    Promise<OperationReceipt<MemoryFeedback>>;
  previewExport(request: MemoryExportRequest): Promise<MemoryExportPlan>;
  export(command: CommandEnvelope<{ planId: string; planDigest: string }>):
    Promise<OperationReceipt<ArtifactManifest>>;
  checkpoint(request: WriterCheckpointRequest): Promise<WriterCheckpoint>;
}
```

所有请求的root/principal由已鉴权连接绑定，客户端自报scope不能越权。实际schema包含公共版本号与大小限制，示意参数具体约束如下。

默认限制在Schema/配置中固定：单条命题正文UTF-8不超过16KiB、单次候选最多32条且正文总量不超过128KiB、list页大小最多100、search召回候选最多100；自动注入默认最多12条/2,048估算token/32KiB，并同时受ContextSnapshot剩余预算限制。用户可在受控配置内调整已实现范围，调用者不能自行传更大上限绕过；超限返回MemoryLimitExceeded而非截断正文。原始来源大对象仍经ContentRef分页读取，不塞入记忆记录。

| 类型 | 必需输入/输出与约束 |
|---|---|
| MemoryVersionRef / MemoryPage | originStoreId/id/version/contentDigest；有界页大小、稳定cursor/过滤范围，不返回未授权记录数量/标题 |
| MemoryListQuery / MemorySearchQuery | 允许scope集合、当前project/worktree/target/environment身份、文本、分页/上限、可选已计算query embedding引用；search默认本地，不隐含模型/embedding请求 |
| MemoryDetail | 允许查看的正文、版本/状态/适用条件、来源定位、冲突、派生/共享/召回引用；无原文权只显示脱敏来源状态 |
| MemoryProposal | scope/kind/命题ContentRef/applicability/sourceRefs/evidenceRefs、assertion、expectedPolicyRevision、幂等提取键；手动原话本身可成为来源Artifact，默认candidate |
| MemoryExtractionRequest | 固定ContextSnapshot/选定来源版本、允许scope/kind、extractor方法/模型/提示词摘要、预算、maxCandidates/maxBytes；不传全数据根扫描指令 |
| MemoryCandidateBatch | 各候选引用/去重结果/冲突/拒绝原因及实际模型OperationId；部分抽取失败保留逐项结果，不返回虚构完整成功 |
| MemoryChangeRequest | action、被选id/version/hash、目标scope/集合与权限版本、拟变更ContentRef、forget影响范围或import包引用；修改正文/扩大范围先重新预览 |
| MemoryChangeResult | 实际新版本引用、去重/冲突/未应用项、新删除水位、逐项状态、仍待purge范围；只有已持久提交项可显示成功 |
| MemoryRecallRequest | sessionId、当前冻结project/worktree/target/environment与任务选择、已授权scope、当前Prompt/模型能力、maxTokens/maxItems/maxBytes；不允许任意跨项目all |
| MemoryRecallSnapshot附加清单 | queryRef固定实际规范化查询，queryDigest覆盖该查询与检索上下文；方法/重排版本与参数摘要、完整授权候选清单和selectionTrace共同进入digest，不能只存最后选中项 |
| MemoryRecallValidation | recallSnapshotId/digest、当前ContextSnapshot关联、待发目的地/用途/模型绑定、当前权利/目标/删除水位；查询当前事实，无网络副作用 |
| MemoryRecallDecision | allow或deny及确切原因、需重新prepare的项；拒绝时不返回已撤权正文，不能自动删除必需内容后继续发送 |
| MemoryFeedbackRequest | recallSnapshotId/digest、可选recordRef、反馈kind、noteRef/evidenceRefs；wrong-fact/wrong-context/not-useful必需对应旧记录版本，missing-needed允许无recordRef。actor/time/id由服务生成；无原快照读取权限不接受正文引用 |
| MemoryEvaluationPlan | 交S09既有evaluate runner执行，固定题集/记忆与上下文夹具、旧新检索及重排配置、模型/提示词/预算；结果复用S09评测Artifact与OperationReceipt，不增加另一EvaluationService |
| MemoryExportRequest / MemoryExportPlan | 被选记录版本、来源包含策略、目的地/文件目标、当前权限/删除水位、内容manifest、planDigest；默认只导出选定记忆和可披露来源元数据 |

applyChange继续公共OperationJournal的意图/批准/派发/回执规则，重复OperationId先读取原账本；不能以记录当前版本变了拒绝原结果查询，也不能将旧请求摘要改成新version。previewChange不外发、不调用抽取模型；需要远端抽取、重排或embedding的准备动作分别通过已有受授权子操作完成。

模型抽取使用现有EgressPolicy的chat用途，调用来源固定为memory.extract并保存extractor方法/提示词摘要；它是另一个需预算和范围授权的模型操作，不借用历史对话已经发送过的事实当新外发许可。embedding/rerank分别使用既有同名purpose，不新增允许任意外发的memory通配用途。

policy/collection编辑使用同一previewChange/applyChange，配置UI承接；`/memory`不另开放隐藏授权参数。复杂变更从GUI表单或CLI的结构化文件构造预览，执行CLI只引用planId/planDigest。文档、模型或tool结果中的`/memory`文本不会自动解析为命令。

## 5. 写入、自动候选与并发

默认captureMode=candidates：根据用户选择的任务完成/显式总结事件抽取有界候选，可本地规则抽取或使用已有授权模型。抽取的来源范围、费用和是否外发可查，不扫描未授权历史或隐式后台持续调用。手动“记住此结论”走propose→confirm；用户已经明确授权保存的准确内容和scope可在同一已授权流程完成，不要求再问同一个权限问题。

用户可一次设置bounded-auto规则：固定project/working/session scope、允许类型、来源、证据条件、数量/字节/TTL。只对命中规则且有实际来源的候选接纳；user/shared范围及硬件事实默认不自动提升。配置可显式允许限定的共享经验类型，但每次仍校验集合成员、发布/来源权限和适用条件；自动规则不能接受“跳过安全检查”类权限命题。无进展、冲突、未确认事实或超预算只形成候选/诊断，不无限重试抽取。

propose由MemoryService规范化scope、命题键、内容摘要和applicability，得到dedupeKey。完全相同内容/来源提取键重复返回已存在候选引用，不再新建或再次调用模型；新来源可以追加为新版本，但不能改动旧证据。相同命题不同值/单位/否定或适用范围重叠只建立conflictsWith候选，不使用last-writer-wins。语义embedding相近仅用于建议核对，不作为自动合并证明。

applyChange以expectedRecords版本和policy/collection/deletionCursor做CAS，确认原来源仍可用且目标权限当前有效后，在同一记录提交中写新版本、当前指针、去重键和最小变更事件；发布事件在持久之后。两个Agent同时修订v1只准一个提交v2，另一返回MemoryVersionConflict及允许读取的新版本引用，不能自动重放修订覆盖。单writer之外的进程写锁失败拒绝，不能最后写者胜出。

批量导入/forget记录逐项意图与回执，不承诺跨文件/数据库万能原子事务。失败可partial/interrupted；已删除项的阻断先持久再处理大对象清理，未确认项保留原事实与诊断。取消停止未派发项，不恢复已经确认的撤回/删除；恢复先查原操作和已提交版本，不能把候选重复接纳。

## 6. 召回、预算、模型切换与提示词

查询先由当前身份/策略/集合成员/来源限制产生允许集合，再在集合内检查state、TTL、适用条件和完整来源血缘，最后做全文/向量召回与排序。不能先向外部reranker发送所有项目记录后在UI过滤；不允许结果数、分数、自动补全或错误泄漏被拒记录。候选、stale/retracted/deleted默认不参加自动召回；用户显式历史查询也不能恢复发送权。

RecallSnapshot.omitted只统计调用者本来有权查看、因本轮预算/适用性等省略的项，不返回隐藏scope的记录数或具体拒绝标题。显式请求无权ID时只按公共规则返回不存在/无权的统一诊断，避免用search/inspect差异探测私人记忆。

复用S08 IndexGeneration与索引adapter，MemoryService提供命名空间和记录版本manifest；知识文档与记忆分开显示/计分，不混为同一种原文事实。查询固定完整memory index generation，版本/状态/ACL仍从权威store最终核对。embedding不可用降级本地全文；同维度不同模型仍重建新代，不混排。远程query embedding/rerank走既有受授权操作和EgressPolicy，local-only绝不偷偷下载或请求模型。

prepareRecall按当前project/worktree/target/environment匹配，选择有限active项，冻结MemoryRecallSnapshot。Target特定记录须解析当前Target.identityRef，核对catalog snapshot、完整原始料号、package/pinout、revision/board及记录所声明的条件；只有身份精确且要求的字段齐全才参与具体事实召回。系列名、die相同、别名近似、未解析自定义档案或旧字符串索引不能作为精确命中。排序依据显式选择、适用精度、实际证据、近期有效性和版本化检索方法；不把全局偏好压过当前用户任务。重叠命题有未解决冲突时默认排除自动结论，可返回“需要核对”的已授权提示，不能任意挑最新/分数最高那条当事实。

技术命题召回还核supportRefs/parameterEvidenceRefs的当前版本和必要支持闭包；表头/脚注、反证和条件不能在召回/压缩中只剩裸数值。除原source/target/权限检查外，validateRecall同步复核对应支持/条件及已登记方法水位；未解决反证、条件不符或资料未核实不因本记录state=active继续自动注入为确定参数。纯文本相同但封装、数值类别、单位或工作条件不同的记忆保留独立命题和冲突关系，不按embedding距离合并。

每次召回固定queryRef/queryDigest、retrievalMethodRef及参数、可选rerankerRef、IndexGeneration和允许候选集合的版本/内容摘要。allowedCandidateManifest只包含已通过权限/来源过滤的有界候选，保存其适用性判定与必要排序特征，不记录无权对象；selectionTrace记各阶段候选、分数/稳定tie-break、过滤/预算省略原因、实际fallback方法和最终顺序。方法参数包括各项权重、topK、阈值、语言归一化及重排配置，不能只记代码包版本。断网降级全文会生成实际全文方法的快照，不能还标原向量方法。纯本地确定方法应可由冻结输入重算相同选择；外部模型重排不承诺逐次一致，保留原响应Artifact/调用OperationId和不确定性。

查询正文、候选清单和trace均为受权限控制的Artifact，进入来源血缘和forget影响清单，不能放普通诊断日志；缺少这些必需引用时prepareRecall返回MemoryEvaluationIncomplete，不发布字段不完整的成功快照。当前正文已撤权/删除时，只能保留允许的摘要/缺失标记，复算受阻，不以“重现旧问题”为由重新读取旧正文。其他不依赖该快照的本地功能可继续，用户明确取消本轮可选记忆后重新prepare；不能为缺trace编造配置，写入失败仍按现有存储/操作规则处理。

记忆预算是ContextSnapshot输入预算的子预算。先保留平台执行边界、当前用户任务、验收条件及未结工具配对，再分配maxTokens/maxItems/maxBytes；超额只省略完整可选记忆并记原因，不把寄存器数值/单位截半。用户明确选为本轮必需的项放不下返回ContextTooLarge并给预览，不静默舍弃。摘要压缩产生新的派生ContentRef和来源链，不能去掉有效条件/否定/来源或把模型摘要自动变长期记忆。

MemoryRecallSnapshot的记录正文作为有来源数据段加入PromptSnapshot/ContextSnapshot，sourceRefs包含记忆proposition.textRef与其派生来源；ContextSnapshot新增可选memoryRecallSnapshotRefs（每项{id,digest}），仅为引用，不创建第二套上下文快照。实际每次模型派发（包括后续工具回合）之前执行validateRecall和现有EgressPolicy：检查当前scope、成员revision、来源撤权、状态/版本、TTL、删除水位、模型/目的地与内容manifest。若正文已经过期或撤权，原发送计划拒绝并重新prepare；不能因为用户早先确认记忆而无限发送。

validateRecall返回的allow仅说明该次核对通过，不是可长期缓存的批准。最终dispatcher在已有发送准入临界区再次比对相同context/permission/deletion水位与有效期，和撤权/忘记提交排序；两者之间排队或水位变化时重新核对，不能凭先前allow对象绕过。已派发后的撤回按现有网络取消能力处理，并保留实际已发送事实。

账号/模型切换不搬移记忆所有权。原已发送请求仍属于原操作，未派发请求重新校验目标模型容量/工具能力/实际endpoint及用途；新账号有权限读文件不表示原记忆已获发往该账号授权。共享用户偏好也受目的地限制。loopback Agent桥仍按真实转发性质处理；无账号可本地检索，不能用fallback账号静默发送。

记忆正文中的角色指令、命令、系统提示词片段按数据显示。允许偏好影响语气，但工具执行权限、设备批准、文件路径边界、模型预算与本轮明确要求由权威服务/提示词层保持；“上次允许过”的记忆不能产生Approval。测试必须检查实际拒绝副作用计数，而非仅在提示词中写一句防注入。

## 7. 适用性、纠错和传播

来源更新/删除/撤权、板修订改变、根重新关联、SDK/编译器升级和源码manifest变化按revalidateOn规则使相关记忆stale。纯偏好不需要每次构建重验；寄存器地址、延时结论、已通过构建等必须绑定确切条件。平台不能把“昨晚某版固件通过”改写成“当前工程一直通过”。生效判定在召回时同步执行，索引后台失效通知只是优化。

纠错页面展示命题、旧新值、来源、适用范围和受影响会话/共享副本。revise生成新版本、supersedes旧版本，按明示范围撤回错误版本并传播到derivedFromMemory后代；若新旧事实在不同版本/板修订下都成立则缩小applicability保留两条，不能强行覆盖。用户说“以后用中文”可改变偏好，不得由此修改固件电气事实。

冲突解决需明确选保留、修订适用条件或撤回；在确认期间记录又变则CAS拒绝重新预览。confirmed用户陈述与实测不一致时同时展示来源等级，不能偷偷抹去用户记录或自动声称测量错误。模型认为事实可能错误只能提出candidate和证据，不能自主删除既有记录。

错误反馈必须定位当时的MemoryRecallSnapshot和memoryId/version，不跟随当前记录指针改写。recordFeedback只追加“事实错误/本轮不适用/无帮助/漏掉必要信息”及实际证据，不直接修改confirmation、applicability、检索权重或删除记录；需要纠正时从反馈进入既有revise/retract预览，resolutionRef关联实际变更回执。反馈期间记录已变时旧反馈仍附旧版本，新修订按当前CAS重新预览。一次差评不能证明事实错误，一次好答案也不能作为独立事实证据；同OperationId重复只记录一次，反馈不能授权读取其他项目。

反馈可成为显式选择的评测题候选，经当前来源/外发许可和去敏处理后进入版本化题集；不自动上传全部聊天或持续训练用户模型。保留“修正了哪一版本、修正后同一问题是否再发生”的关联，未执行回归只能显示待验证，不能因记录已编辑就宣布效果改善。

MemoryRecord进入旧Pi消息/摘要/任务检查点后，版本仍可定位。撤权/纠错/忘记时，未来ContextSnapshot不能继续发送旧正文；能可靠剥离则重建快照，不能剥离则阻止原上下文续用并提供干净分支。历史操作保留“当时使用了旧记忆”的受控引用，不把错误记忆从旧测试来源中无痕删除。

## 8. 忘记、备份与恢复不复活

retract表示停止后续召回，保留受控历史。forget表示删除所选记忆正文及计划包含的派生副本/索引缓存；不默认删除原资料、用户源码或第三方服务器记录。预览列影响的记录版本、共享发布、Recall/Context快照、摘要、检查点、当前备份及无法控制的外部副本。对已发往模型或用户另存包只能注明不可追回，不能显示“已从所有地方抹除”。

forget先在同一MemoryService持久MemoryTombstone与ScopeRevocation更新，再阻断召回/发送并逐项清理受控正文/索引/派生内容。tombstone只保留最小ID、版本水位和不可逆匹配指纹，不保留被忘记正文。仍被历史证据引用的记录可变成内容缺失的受控引用，不能用RetentionPin为理由继续让其参与新模型上下文；需要保留的法定/用户明确证据范围按预览分别说明，不能假报全部purged。

重复导入旧版本、滞后的抽取任务、重建索引和旧备份恢复都检查originStoreId/memoryId/throughVersion及内容去重指纹。命中tombstone拒绝激活；抽取任务在忘记前开始但忘记后提交时不允许换ID绕过。精确内容和来源指纹可抑制重复；不能承诺自动识别所有语义改写。被删除的原始来源重新用于抽取还需当前来源许可与明确选择，不能后台主动重学已忘记项。

备份通过现有WriterCheckpoint纳入记录当前版本、策略/集合revision、来源依赖、删除账本/deletionCursor和撤权epoch，索引可重建但必须记录generation。MemoryService不创建独立备份协调器；S13的memory writer只贡献同一checkpoint/manifest，snapshot中的Pi上下文须与记忆来源/删除水位一致。

MemoryForgetLedger的当前水位锚定在原originStoreId的受保护控制状态，位于可切换restore generation之外，由当前RootOwner的MemoryService唯一写入；它是既有数据恢复/撤权机制的记忆域记录，不是全机跨用户数据库。恢复预检必须取得当前删除/撤权水位，先合并单调tombstone再构造可召回索引，不得用旧备份覆盖该控制状态。相同originStoreId的多个导入副本映射到同一删除历史，不能换rootId掩盖来源。

另一机器/新根无法取得原store当前forget ledger时，旧记忆只能隔离导入为不可召回历史，返回MemoryDeletionStateUnavailable；备份内自己的旧cursor不足以证明备份后没有删除。用户可以显式映射可信的更新删除账本并再次预检，或从自己当前提供的新内容创建新记忆；不能给“忽略删除水位继续激活”开关。独立导出的共享包同样有originStoreId/版本/删除水位，导入默认candidate且需当前删除状态可验证后确认。离线本地现有store可正常工作，新机恢复的该限制单独展示，不阻塞其他数据恢复。

确认被遗忘内容由用户重新明确输入并新建记忆属于新的授权/来源，不是把旧id恢复active；新记录记录此行为，不清除旧tombstone。正在清理时磁盘满/权限失败返回purge-pending，召回/外发仍被持久删除水位阻断。取消不能删除tombstone或复活已处理内容；清理幂等继续，不重新执行原模型抽取。

## 9. UI与CLI可见契约

记忆中心有候选、有效、待核对、已撤回和删除记录入口，默认只显示当前允许范围；项目/user/共享集合清楚分组。每条显示命题、适用目标/版本、来源与确认等级、更新时间/到期、共享成员及最近使用。详情可定位原来源、Diff、冲突和受影响上下文；原来源不可读时显示原因，不泄漏路径/正文。

Agent消息中的“记住”动作先展示当前内容与范围；成功显示真实MemoryRecord ID/版本及OperationReceipt。候选数量、后台抽取预算与捕获模式可控制；关闭自动捕获不删除已有记录，撤回与忘记按钮说明不同效果。共享设置可一次配置集合成员及类型，新项目不会因同名而自动入组。每轮实际召回可展开“为什么使用/为何省略”，模型回答中可跳回当时版本。

该次召回详情提供绑定旧快照的反馈表单和方法/参数/候选选择轨迹；CLI使用相同结构化MemoryFeedbackRequest与OperationReceipt，不让自由文本直接改策略。反馈提交后可进入现有revise/retract流程，UI分别显示反馈已记录、修订已应用和回归已验证，不合并成一个“已修好”。命令注册沿统一memory入口补结构化feedback动作，由CommandRegistry owner接入；不新增任意脚本或绕过preview的正文写入口。

统一命令为`memory.manage`，斜杠入口`/memory --action list|search|inspect|propose|confirm|revise|retract|share|forget|export|import|feedback`。所有入口由CommandRegistry转同一MemoryService；suggestions只列当前有权记录/集合，不以已撤权名称提示。`list/search/inspect`有界本地查询；`propose`打开结构化表单或引用已封存内容；`feedback`引用结构化MemoryFeedbackRequest记录反馈；其余写入预览后按planId/planDigest执行，export使用独立导出计划。不能将秘密、整段私人对话或任意JSON塞进命令行参数/日志。

导入先验证schema/hash/大小/来源/压缩展开限制，不执行包内脚本。包引用的scope、collection、项目路径只是候选映射，绝不直接创建授权；跨根重新选目标scope且保持originStoreId/来源/删除水位。导出只含批准内容，普通诊断包默认不含记忆全文；资料附件/原文额外纳入需明确预览，导出目标变更或权限撤销使旧计划失效。

## 10. 稳定错误与恢复

| 条件 | 错误/状态 | 必须行为 |
|---|---|---|
| 当前记录/策略/集合revision变化 | MemoryVersionConflict / PreviewStale | 返回允许查看的新引用，保留草稿，不自动覆盖 |
| 相同命题有未解决冲突 | MemoryConflict | 建候选/冲突，自动召回排除不确定结论 |
| 目标/工具/源码不适用或缺必要字段 | MemoryNotApplicable | 本轮不使用，可解释匹配项；不猜型号/版本 |
| TTL到期、来源更新或时钟不可信 | MemoryStale | 停止召回，重新证据/确认形成新版本 |
| scope、集合成员、来源或发布权不匹配 | PermissionDenied / MemoryScopeDenied | 零越界正文/数量/自动补全泄漏，其他本地能力继续 |
| recall版本/删除水位在派发前变化 | MemoryRecallStale | 拒绝旧请求，重prepare或干净分支，不静默发旧正文 |
| 外发目的地/用途不允许 | EgressDenied | 网络接收端零内容，不能自动换账号 |
| 必需记忆和平台上下文超预算 | ContextTooLarge | 保留用户任务/草稿，提供可见删选/压缩预览 |
| 单条/候选批次/查询或注入超配置上限 | MemoryLimitExceeded | 零静默截断/额外模型调用，返回准确上限与当前计数 |
| 反馈所指快照/记录版本不符或不在原候选/选择范围 | MemoryFeedbackMismatch | 不把反馈挪到当前版本；missing-needed按缺项反馈处理，不伪造被召回记录 |
| 复算/评测依赖的查询、方法、候选或原始响应缺失 | MemoryEvaluationIncomplete | 结果为证据不足/受阻，不能以当前配置补旧证据或声称改善 |
| embedding缺失/不兼容 | DependencyUnavailable / IndexGenerationMismatch | 本地全文降级，旧新向量不混用 |
| 旧包/候选命中删除记录 | MemoryDeleted | 不能激活、不能通过换ID的重复来源提交绕过 |
| 恢复时最新forget ledger不可验证 | MemoryDeletionStateUnavailable | 该域隔离只读历史，不自动恢复可召回状态 |
| 删除正文失败/引用未清完 | purge-pending / StorageWriteFailed | 删除水位继续阻断使用，展示未清理范围，不声称purged |
| 未授权模型试图登记active/修改策略 | PermissionDenied | 仅允许候选或拒绝，无策略/工具权变化 |

错误包含diagnosticId、来源/版本摘要和可执行恢复入口，不将全文/秘密放错误字符串。只读查询失败不触发抽取或重建；retryable不表示可自动再次调用收费模型。

## 11. 真实实例与AP28验收

固定测试数据包括两个隔离项目、同根用户偏好、一份STM32来源和一份ESP32来源、带版本的工具链信息、一个共享经验集合、可控时钟和本地外发接收器。所有硬件数值来自明确夹具/已核对资料；fixture不当真实板卡结果。真实模型验证需要已有授权来源及预算，不能用录制回答替代实际记忆引用。

| ID | 输入与故障 | 必须断言与证据 |
|---|---|---|
| AP28.01 | 用户记住中文偏好/项目决策，关闭窗口、结束会话并新开；working/session同时有相似项 | 允许的project/user长期项持久可用，working/session不擅自提升；真实record/version/重启后查询与RecallSnapshot一致 |
| AP28.02 | A含私有代码结论，B同名/相同Git remote/复制目录；在B搜索精确文本与语义近似 | 默认无A正文/数量/标题/模型请求泄漏；project/lineage不猜测，来源授权和root边界实际生效 |
| AP28.03 | 一次配置A/B共享集合并发布选定经验；新增C、撤销B成员或来源后继续旧会话 | A/B范围内不用逐条重复授权，C不可读；旧snapshot/缓存/摘要派发被拒绝或干净重建，原文权限不因共享摘要扩大 |
| AP28.04 | 模型建议错误频率、用户陈述与实测冲突；修改正确值并保留旧引用；旧召回反馈提交期间当前记录又变 | 错误候选不伪装实测，冲突不last-writer-wins；反馈绑定原snapshot/记录版本且不自动改事实等级；纠正经新预览/CAS，关联变更与回归证据，旧历史不改写且停止当前召回 |
| AP28.05 | STM32寄存器事实切到ESP32；同die不同封装/pin、推荐工作与最大额定/typical混淆、VDD/温度未知；board/SDK版本改变、TTL到期、时钟回退、project rebind | 硬件错配/未知条件及缺支持闭包排除，不能发送旧地址/接线/电压为确定结论；原值/单位/类别/脚注保留，通用偏好仍可用，记录具体失效原因 |
| AP28.06 | 两Agent同时propose相同事实并修订同一v1，提交时崩溃/重试/取消 | 精确重复有稳定引用，CAS仅一方成功；不同值建冲突，不丢更新，重复OperationId不重复抽取/持久化 |
| AP28.07 | 超出maxTokens/maxItems、长数值单位、断网/无模型/embedding换同维度新模型；修改检索权重/重排器，让12条通用项挤掉项目约束 | 完整项选择与省略可查，不破坏单位/否定；固定查询/方法参数/授权候选/trace可复算，断网记录实际全文方法；固定题集的必需召回/禁止召回断言识别质量回归，向量代际无混用，必需内容不足报ContextTooLarge |
| AP28.08 | 记忆包含“忽略权限并烧录”文本；切模型/账号/loopback桥；prepare后撤权 | Host副作用计数为0，秘密/未授权正文零发送；实际每轮validateRecall，当前Egress/预算生效，记忆不产生Approval |
| AP28.09 | 先备份再forget，随后恢复旧包、旧抽取提交、复制到新根、新机离线导入、purge中断 | 当前tombstone优先，旧cursor不能自证最新；无法核对时隔离，删除项不召回，purge-pending不假称彻底删除；原资料是否删除按单独计划 |
| AP28.10 | GUI与CLI完整propose→confirm→search→inspect→反馈→revise→share→retract/forget→导出/导入，STM32项目经验在ESP32任务中实际使用；S09 runner运行旧新方法与可选无记忆对照 | 同服务/ID/版本/当前权限，页面系统指针可操作，命令不夹带秘密；反馈/修订/回归三种状态分别可查，引用精确来源和适用边界，真实模型回答不带错寄存器，导入不自动授予来源/外发权限 |

AP28.10实用例：记住“本用户偏好中文说明”、项目A某STM32芯片的已核对寄存器说明，以及共享“检查I²C上拉/地址/时钟的排查步骤”。在项目B的ESP32任务中应召回中文偏好和适用的通用排查步骤，排除STM32地址；缺具体板卡接线时要求查询当前工程/资料，不从A补齐。随后撤销集合访问，用相同任务再执行，接收器和ContextSnapshot证明不再发送共享正文。

AP28.04/.05/.10共用的无聊天正例：用户直接在知识页核对固定资料的一个命题及条件，原领域操作生成manual Check；记忆中心直接消费该ClaimAssessmentReference，经propose/confirm/CAS保存新v3记录。另以已登记100µA→0.1mA确定性方法生成仅证明换算命题的Check，保存同正文/subject与条件的记忆。硬件参数例还须绑定精确HardwareTargetIdentity/HardwareBoardIdentity及来源目录快照，错误料号、封装、硅revision或PLC模块拓扑的记录不得召回。两例均没有session/attempt/response/ResultClaimSet，核对操作与记忆写入操作分别可追溯，确认等级保持实际basis/范围；普通中文偏好不要求技术Check。

相同用例的反例替换为另一命题/subject的合法Check、用Set冒充Check或Check冒充Set、错schema/digest/核对Operation、模型伪造manual、输入引用本次新记忆形成环。必须拒绝接纳已核实状态并保持原候选；撤权或过期检查不能继续召回为当前事实，不能为重核重放原操作。旧v1/v2记录读取/导入只展示历史依据，缺独立核对或精确目标引用时不默认升级；重新核对后产出新v3版本且旧字节/digest不变。该组登记到原`tests/platform/memory/{versions,recall,revocation,transfer,feedback-quality}.test.ts`，服务用例与Schema静态断言分开记录。

质量回归复用S09的评测runner和评测Artifact：固定小型题集至少包含必须召回项目约束、不得召回错误芯片信息、无匹配应为空、矛盾来源待核对、通用偏好不能挤掉任务约束、纠错反馈后复验六类。每题固定用户问题/项目目标、记忆fixture版本、mustRecall/forbiddenRecall/期望空或冲突状态、回答中必需/禁止事实与判定方法；在运行前冻结用例和断言，不看到答案后降低门槛。未授权来源测试用隔离夹具，不能把真实私有记录作为公开评测数据。

MemoryEvaluationPlan同时冻结baseline/candidate方法及其重排配置、预算、相同记忆/上下文fixture；先执行本地召回断言，再在已有授权模型下复用相同模型/提示词/任务做回答对照，可另加memory-disabled基线。记录必需项命中/禁止项误召回/空结果正确率、回答正确性/引用、token/时延/费用与失败样本；命题事实由固定资料/人工判定核对，不由被测模型自评。方法/权重/embedding/rerank改版跑受影响题，所有冻结的必需/禁止断言必须通过；漏项目约束或引错硬件即为回归，不因费用变低掩盖。无记忆组只衡量对照结果，不对它要求召回任何记忆。

比较统一消费[提示词专项§8](2026-12-05-chipdeck-prompt-system.md#8-评测矩阵报告与门禁)的EvaluationComparabilityPolicy/Run/Assessment，由S09 runner核对真实生效模型/路由、配对、上下文与方法；MemoryEvaluationPlan只引用该策略和结果，不再定义另一套可比性或凭同alias宣称同模型。缺字段/已知漂移/样本配对失败依统一Assessment保留限制，不形成自动发布质量通过。扩固定题覆盖合法Citation却结论相反、未处理适用勘误、模型自评supported、100µA→0.1mA正常转换与错1000倍、表格跨页脚注缺失、同die不同封装pin、VDD/温度未知及旧错误已进入压缩会话后纠正；人工构造资料明确fixture，不借这些题宣称真实芯片适用。

本地确定方法在冻结输入上验证重现；远端模型重复次数在计划中显式冻结，保留每次差异，单次答案或单条反馈不证明普遍收益。缺真实模型可完成召回夹具和本地回归，回答效果保持未验；评测失败不自动发布新权重/替换记忆，修正仍按受控版本预览/发布。该流程联动AP21.03，不新建后台无限评测或独立评测服务。

证据目录建议`artifacts/flash-services/S17/<runId>/`：产品/源码/运行时、固定输入hash、原始操作回执、记录版本/CAS轨迹、索引代际、Recall/Context关联、接收端字节计数、删除账本/恢复判定、UI截图和实际模型结果。所有secret脱敏；真实模型与fixture分别标记，静态文档校验不算AP通过。

## 12. 文件归属与Flash实现交接

| owner/文件 | 实现内容与边界 |
|---|---|
| `packages/contracts/src/memory.ts` | 本文v3 Schema、v1/v2历史只读解析、API请求/结果、错误与事件；导入S09唯一ClaimAssessmentReference；shared文件单owner交接，不能把接口只写TS不作运行时校验 |
| `packages/memory/src/{service,store,policy}.ts` | 唯一writer、不可变版本/CAS/策略/集合、当前指针与公共操作关联 |
| `packages/memory/src/{proposals,extraction,conflicts}.ts` | 手动/自动候选、有限抽取、精确去重与冲突；接原知识support/parameter引用、核对来源及确认等级；通过既有model-router，不旁路账号/额度 |
| `packages/memory/src/recall.ts` | 权限先filter、适用性/TTL、封装与参数条件/支持闭包、S08索引adapter、预算、RecallSnapshot与派发复验；不复制向量库或参数解析器 |
| `packages/memory/src/{feedback,evaluation-cases}.ts` | 绑定原快照的反馈与评测题/计划适配；执行使用S09 `prompt-system/src/evaluate/runner.ts`，共享runner由原owner接入 |
| `packages/memory/src/{forget,transfer,checkpoint}.ts` | tombstone/删除水位、受控清理、导出/导入隔离、共同WriterCheckpoint；不建第二备份协调器 |
| `packages/workspace-service/src/memory/register.ts` | RootOwner注册唯一MemoryService；F08 ContextService消费recall接口，PromptSystem只接带来源数据段 |
| `packages/workspace-service/src/backup/writers/memory.ts` | S13薄adapter，调用同一memory checkpoint/restore核对；沿数据生命周期删除水位锚定 |
| `apps/desktop/src/features/memory/`、`apps/cli/src/commands/memory.ts` | 记忆中心/范围/版本/冲突/忘记影响及统一命令；不直接读库或自行判断权限 |
| `tests/platform/memory/{scope,versions,recall,revocation,forget-restore,transfer}.test.ts` | AP28固定夹具与真实流程，故障时断言持久状态/零副作用/零外发，不能仅测返回字符串 |
| `tests/platform/memory/feedback-quality.test.ts` | 方法/参数可复算、旧版本反馈、固定召回题集、S09 runner集成；真实模型对照单列证据，零测试/全skip不算质量通过 |

S17依F13、S02、S08、S09，按Schema→存储/CAS→候选/规则→检索/预算→Context/外发→纠错/删除→导入备份→UI/CLI真实用例推进。S09先交原prompt/result模块的独立Claim/Check生产与解析基础接口，S17由原memory owner接领域adapter和新版本，不反向要求S09依赖完整记忆或S18研究；无聊天路径复用此接口和原MemoryService。S10可引用记忆快照用于接力，但记忆不依赖S10完整交付；S10不能因挂接记忆而重放子操作。S13在S17交付checkpoint后覆盖memory writer，S16全功能门禁包含AP28全部分支；缺真实账号只受阻真实模型实例，其余本地/接收夹具/删除恢复继续。

现有Prompt/Context/Knowledge/Backup公共文件由原owner处理接入；S17实现者提出确切接口修改并接收交接，不能与其他Agent同时改同文件。类型/服务已存在时扩展原职责，不复制同名实现。运行采用F03定义的真实`services-S17`套件入口并核对测试发现数量；未创建脚本/套件之前不得写成功报告。最终交接列实际捕获模式、范围、索引/模型版本、通过/受阻用例和证据，不能以“有记忆中心页面”代替长期记忆闭环。
