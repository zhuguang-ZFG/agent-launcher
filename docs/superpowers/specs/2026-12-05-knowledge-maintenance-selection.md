# ChipDeck：知识维护与库、语言选型

日期：2026-12-05。状态：待实现、待验证。依据[公共契约](2026-12-05-agent-platform-contracts.md)、[数据生命周期](2026-12-05-agent-platform-data-lifecycle.md)、[工程与性能契约](2026-12-05-commands-build-simulation-performance.md)、[系统集成](2026-12-05-embedded-system-integration.md)及[记忆契约](2026-12-05-agent-platform-memory.md)。S18实施本专项；S07/S08仍负责文档、引用与索引，S12仍负责依赖来源/下载，S09仍负责评估runner。

## 1. 产品行为与责任

知识库支持用户配置周期检查，持续发现官方勘误、手册、SDK/API与选定社区资料的变化。每次发现形成可核对的新资料候选，经过来源、许可、内容与质量检查后才接纳；工程固定的资料版本、SDK、库、代码和固件不会随之自动升级。历史回答仍指向原版本/原页，当前回答展示必要的更新或撤回提示。

“选合适的库和语言”是可解释的工程决策：根据确切目标、已有代码、资源与维护要求比较候选，查固定版本文档，以小实例和实际编译/测量验证。推荐、生成代码、安装依赖、执行构建与操作设备是不同步骤，均进入现有计划/回执流程。

维护与选型均为同一RootOwner内KnowledgeService的子模块。复用其来源store、摄取任务、IndexGeneration、WriterCheckpoint及现有工作队列；到期扫描只是注册的有界维护作业，不启动第二后台owner、通用调度服务、网络权限库或EvaluationService。下载走S12受控下载/来源验证能力；外部OCR/embedding/rerank/评估分别走既有EgressPolicy用途及F08预算，不把下载许可解释为外发项目正文的许可。

## 2. 固定契约

维护/选型类型放`packages/contracts/src/knowledge-maintenance.ts`，复用公共CommandEnvelope、OperationReceipt、ContentRef、Artifact与Citation。下列KnowledgeVersionRef是原来源store共用类型，唯一实现归`packages/contracts/src/knowledge.ts`，本节与§11只导入使用，不能使S07/S08反向等待S18。root/principal由已鉴权连接绑定；以下摘要由服务规范化生成，不信任客户端自报。

```typescript
interface KnowledgeVersionRef {
  sourceId: string; version: string; hash: string;
}
interface KnowledgeTargetContext {
  schemaVersion: 1; projectId: string; worktreeId: string;
  sourceManifestRef: ImmutableReference; sourceManifestDigest: string;
  targetBindings: Array<{ targetId: string; targetRevision: number;
    identityRef: ImmutableReference; boardIdentityRef?: ImmutableReference;
    catalogSnapshotRefs: ImmutableReference[] }>;
  environmentRef?: ImmutableReference;
}
interface KnowledgeRefreshPolicy {
  id: string; revision: number; digest: string;
  enabled: boolean;
  sourceSelectors: Array<{ sourceId: string; publisherIdentity: string;
    discoveryUri: string; allowedOriginIdentities: string[];
    sourceClass: "official" | "community"; artifactIdentityRuleRef: string;
    versionSelector: string; versionRuleDigest: string }>;
  intervalSeconds: number; jitterSeconds: number;
  acceptance: "review" | "bounded-auto";
  acceptanceRuleRef?: { id: string; revision: number; digest: string };
  downloadAuthorizationRef: string;
  limits: { maxItemsPerRun: number; maxDownloadBytesPerItem: number;
    maxDownloadBytesPerRun: number; maxExpandedBytesPerItem: number;
    maxExtractedBytesPerItem: number; maxAttempts: number };
}
interface KnowledgeRefreshCursor {
  policyId: string; policyRevision: number;
  lastCompletedAt?: string; nextDueAt: string;
  dueWindowId: string; activeOperationId?: string;
  consecutiveFailures: number; retryNotBefore?: string;
  validatorManifestRef?: ContentRef;
}
interface KnowledgeUpdateCandidate {
  id: string; revision: number; digest: string;
  refreshOperationId: string; sourceId: string;
  previous?: KnowledgeVersionRef;
  remoteArtifactIdentity: string; remoteDeclaredVersion?: string;
  observedAt: string; requestedUriRef: ContentRef; resolvedOriginIdentity: string;
  validatorEvidenceRef: ContentRef;
  contentRef: ContentRef; contentHash: string; bytes: number;
  provenanceEvidenceRef: ContentRef; licenseDecisionRef: ContentRef;
  changeKind: "new-version" | "same-version-content-change" | "metadata-only";
  applicabilityRef: ContentRef; evaluationResultRefs: string[];
  state: "quarantined" | "validating" | "ready" | "accepted" | "rejected" | "failed";
}
interface KnowledgeAcceptancePlan {
  id: string; digest: string; policyId: string; expectedPolicyRevision: number;
  candidateId: string; candidateRevision: number; candidateDigest: string;
  expectedSourceRevision: number; indexGenerationId: string;
  affectedProjectRefs: string[]; affectedMemoryRefs: string[];
  impactManifestRef: ContentRef; permissionEpoch: number;
}
interface KnowledgeSourceChange {
  sourceId: string; sourceRevision: number;
  kind: "source-changed" | "source-revoked";
  previous: KnowledgeVersionRef; current?: KnowledgeVersionRef;
  reason: "superseded" | "incorrect" | "critical-errata" | "permission-revoked";
  applicabilityRef: ContentRef; impactManifestRef: ContentRef;
  scopeRevocationRef?: { scopeId: string; epoch: number };
}
interface LibraryLanguageDecisionPlan {
  id: string; revision: number; digest: string;
  projectId: string; worktreeId: string; sourceManifestDigest: string;
  targetContextRef: ContentRef; targetContextDigest: string;
  constraintsRef: ContentRef; constraintsDigest: string;
  environmentRef: { id: string; revision: number; digest: string };
  candidates: Array<{ id: string; kind: "library" | "language-runtime";
    name: string; version: string; sourceIdentity: string; sourceDigest: string;
    documentationRefs: KnowledgeVersionRef[]; compatibilityEvidenceRefs: string[];
    licenseEvidenceRef: ContentRef; maintenanceEvidenceRef: ContentRef;
    supplyChainEvidenceRef: ContentRef; limitationsRef: ContentRef;
    support: "unsupported" | "unverified" | "compile-verified" | "simulation-verified" | "hardware-verified" }>;
  evaluationFixtureRef: ContentRef; methodRef: { id: string; version: string; digest: string };
  requiredAssertionsRef: ContentRef; allowedExperimentDifferencesRef: ContentRef;
  resultRefs: string[]; chosenCandidateId?: string; decisionReasonRef?: ContentRef;
  state: "draft" | "ready-to-evaluate" | "evaluating" | "needs-evidence" | "decided" | "stale";
}
interface DecisionAdoptionPlan {
  id: string; digest: string; decisionId: string; decisionRevision: number;
  decisionDigest: string; selectedCandidateId: string;
  changeSetPreviewId: string; dependencyPlanRefs: Array<{ id: string; digest: string }>;
  validationPlanRefs: Array<{ id: string; digest: string }>;
  expectedSourceManifestDigest: string; expectedEnvironmentDigest: string;
}
```

versionSelector仅在“发现”阶段选择候选，解析结果必须固定为实际文档revision/发布ID/源码提交及hash；不能将`latest`保存为可复现输入。远端未声明版本时以来源身份和内容hash生成产品内部版本，并显示“发布方版本未知”。同URL、同文件名、同远端version不同字节必须生成独立候选，不能覆盖旧内容；Git对象ID、文件SHA-256与发布签名分别存证。

policy/cursor/store均在同KnowledgeService持久域，checkpoint包括维护策略、到期水位、候选、接纳计划及选型决策引用。恢复后先重新验证当前网络授权/来源撤权，未结束操作按原OperationId核对；不得因为恢复了旧cursor就重放已接纳版本。此单域适配随S18完成，不反向依赖S13全域备份验收。

## 3. API与副作用

KnowledgeService扩展以下子接口，不建立新的服务权威。请求/结果全部有运行时Schema、分页和大小上限。

| 调用 | 输入与输出、边界 |
|---|---|
| `previewRefreshPolicy(request)` | 完整拟策略、expectedRevision → 冻结策略预览；列频率、来源、下载与容量/模型预算，零网络 |
| `configureRefreshPolicy(command)` | CommandEnvelope中预览id/digest → OperationReceipt<KnowledgeRefreshPolicy>；CAS修改，关闭后取消未派发工作，不抹掉已派发状态 |
| `checkUpdates(command)` | policyId/revision、触发原因manual/due/resume、dueWindowId → OperationReceipt<RefreshRunResult>；发现/下载/提取由原Journal与子任务执行 |
| `listRefreshRuns(query)` / `inspectCandidate(ref)` | 稳定cursor/有界页、id/revision → 原操作状态或候选详情；不触发检查、安装或模型调用 |
| `previewAcceptance(request)` | candidateId/revision/digest、expectedPolicyRevision → KnowledgeAcceptancePlan；查固定评估与影响，不外发 |
| `acceptCandidate(command)` | 计划id/digest → OperationReceipt<KnowledgeVersionRef>；复验来源/许可/质量/策略与CAS，原子发布完整新代，工程pin不变 |
| `prepareDecision(request)` | 工程/目标/环境/约束、已选资料与候选 → LibraryLanguageDecisionPlan；纯本地准备，缺资料列needs-evidence |
| `evaluateDecision(command)` | 决策id/revision/digest、已冻结fixture与预算/允许实验 → OperationReceipt<DecisionEvaluationResult>；委派S09 runner及现有Build/Performance接口 |
| `recordDecision(command)` | 决策预览id/digest、选择及理由 → OperationReceipt<LibraryLanguageDecisionPlan>；保存决定，不修改工程/安装包 |
| `previewAdoption(request)` | 已决定版本/候选 → DecisionAdoptionPlan；生成ChangeSet/DependencyPlan与验证计划引用，不执行计划 |

RefreshRunResult记录逐来源检查状态、304/变化/失败、候选引用、字节/费用、下次重试及原OperationId；部分来源失败为部分结果，不能将整批显示全部最新。DecisionEvaluationResult固定决策摘要、每项断言、原日志/产物/测量引用、成本与不确定项；实际运行尚未完成时不填通过值。status/cancel继续使用公共操作接口。

configure/accept/recordDecision的预览摘要与实际动作分开；bounded-auto仅按用户已配置的具体规则生成并执行同一接纳计划/回执，不绕过CAS、质量与撤权。规则必须固定来源身份、资料类型、许可范围、目标适用条件、质量断言、费用/大小上限；未知发布者、许可变化、内容签名冲突或critical errata均转人工核对。默认review，初始策略关闭；用户开启后的范围内检查不逐次重复询问。

### 3.1 统一命令、DTO与规范化

S18贡献`knowledge.manage`（`/knowledge`）和`engineering.choose`（`/choose`）到F11原CommandRegistry。沿原CommandDefinition的id/aliases/inputSchema/outputSchema/argumentBindings/actionPolicies/help同版注册，服务端规范化器、preview与execute处理器引用固定实现；不添加可由客户端填写的handler路径或任意脚本/URL处理器。两命令effect=action-dependent，cases与action判别Schema严格相同。help、补全、CLI和GUI均消费同一Schema；动作未知、flags与动作不匹配、重复冲突值、跨根引用拒绝InvalidInput，纯解析/help/补全不读输入文件、不联网、不执行处理器。

外层`--input-file`使用既有`{schemaVersion:1,requestType,request}`UTF-8输入，ContentRef/inline-text封存、1MiB文件上限及日志规则沿命令专项；下表DTO放本专项contracts文件。内部ID/digest均验证格式与当前读取权；不得用路径/URL冒充已封存引用。状态业务flag映射为`policyId/cursor/pageSize`，数字严格十进制整数；root/project/worktree身份沿外层命令上下文，不重复放另一业务flag覆盖。

| 命令/action及业务参数 | DTO与映射、服务/副作用 |
|---|---|
| `/knowledge --action status [--policy <id>] [--cursor <cursor>] [--limit <1..100>]` | KnowledgeRefreshStatusQuery `{policyId?,cursor?,pageSize}`，默认20；只读listRefreshRuns及对应授权策略/cursor摘要，无检查/网络；拒绝input-file/plan/digest |
| `/knowledge --action check` | KnowledgeRefreshCheckRequest `{policyId,expectedPolicyRevision}`；input-file+preview仅冻结请求和网络范围，执行checkUpdates；trigger=manual与dueWindowId由服务生成/合并，用户不能伪造调度水位 |
| `/knowledge --action policy` | KnowledgeRefreshPolicyRequest `{policyId?,policy,expectedRevision}`，policy为`Omit<KnowledgeRefreshPolicy,"id"\|"revision"\|"digest">`；创建省略policyId且expectedRevision=0，修改必需既有id及当前revision；previewRefreshPolicy→外层预览，执行configureRefreshPolicy |
| `/knowledge --action accept` | KnowledgeAcceptanceRequest `{candidateId,candidateRevision,candidateDigest,expectedPolicyRevision}`；previewAcceptance→KnowledgeAcceptancePlan→外层预览，执行acceptCandidate；也可已有同根`--plan/--digest --preview` |
| `/knowledge --action research` | §10的ResearchRequest→prepareResearch的ResearchPlan→外层CommandPreview；prepare零网络，执行KnowledgeService.research才派发有界请求；也可同根/内容/目的地/权限一致的ResearchPlan使用`--plan/--digest --preview`，不可套用KnowledgeAcceptancePlan |
| `/choose --action prepare` | DecisionPrepareRequest `{sourceManifestDigest,targetContextRef,targetContextDigest,constraintsRef,constraintsDigest,environmentRef,candidates,evaluationFixtureRef,methodRef,requiredAssertionsRef,allowedExperimentDifferencesRef}`，字段沿LibraryLanguageDecisionPlan；工程/工作树由外层上下文固定；只本地prepareDecision返回计划/缺项，不自动发现资料/执行候选 |
| `/choose --action evaluate` | DecisionEvaluationRequest `{decisionId,decisionRevision,decisionDigest,budgetRef?}`；冻结原计划内fixture/方法/允许实验，外层preview列网络/模型/构建/测量范围，执行evaluateDecision，复用原授权/预算/Build/Performance回执 |
| `/choose --action record` | DecisionRecordRequest `{decisionId,expectedDecisionRevision,decisionDigest,selectedCandidateId,reasonRef,resultRefs}`；preview只冻结DTO及当前证据，执行recordDecision保存决定，缺必需证据拒绝；不虚构另一个可执行选型计划 |
| `/choose --action adopt` | DecisionAdoptionRequest `{decisionId,decisionRevision,decisionDigest}`；选择须与已决定版本一致，调用previewAdoption，只返回DecisionAdoptionPlan及既有ChangeSet/DependencyPlan/ValidationPlan预览引用，安装/代码应用/构建另走原命令 |

check/policy/accept/research/evaluate/record均使用`--input-file ... --preview`形成外层CommandPreview；执行只用`--preview-id/--preview-digest`与公共operation-id，不能再给input-file/plan/digest覆盖。accept/research可用各自类型的已存在领域`--plan/--digest --preview`替代输入文件，二者互斥；必须同根且内容、目的地及当前权限匹配，不允许改query/站点后沿用旧ResearchPlan。prepare/adopt也用`--input-file ... --preview`，但是preview-only贡献：允许保存受控计划缓存，拒绝外层执行/approval参数，不把“采用方案预览”当已应用；prepare/adopt不进入模型/安装/工程写入。GUI表单使用完全相同DTO和阶段，不能绕过条件参数。

权限按action判定：status只读维护状态；prepare/adopt读当前授权工程/资料并生成受控预览；policy修改维护设置；accept写知识版本/索引；record写决策；check使用已许可来源下载；research按§10研究计划查询并生成证据；evaluate要求其实际计划声明的模型/构建/测量能力。actionPolicies.effects使用原枚举：status/prepare/adopt为query（后两项仅preview），policy为configuration，accept/record为workspace-write，check/research为workspace-write/process，evaluate的允许边界为workspace-write/process/hardware但实际资源与权限仅按已冻结计划计算；网络/模型另核对S12下载授权和Egress，不伪造network effect。research的查询本身核对purpose=research，旧策略无此用途不得套用chat，cache-only不派发网络。prepare/adopt的execute处理器固定拒绝InvalidInput，不另加第二套执行API。文件与内容读取权仍核对，某动作无权不让其他只读动作失效。preview不消耗批准或执行网络/模型/构建；执行复验当前来源、权限、费用和上下文，已有范围授权持续有效，扩大范围才更新授权。长文本/凭据只进受控内容，不进argv或普通日志；无界面缺权限沿统一退出码3与具体预览返回。

例：`chipdeck command knowledge.manage --workspace <id> --action status --limit 20 --json`为零网络状态查询；`chipdeck command engineering.choose --workspace <id> --project <id> --action adopt --input-file <request.json> --preview --json`只给依赖/代码/验证预览。帮助另提供check的预览→执行双步样例，Schema测试断言preview阶段零下载、accept拒绝别类plan、adopt执行被拒绝。

## 4. 周期、离线与并发

建议预设为“官方勘误/安全公告每7天、社区资料每30天”，可修改或关闭；不把社区更新自动提升为官方依据。选中版本文档保持pin，同时单独发现同系列新版本。interval默认允许1天至365天，jitter为0至interval的10%；手动检查不改频率/临时扩来源。

cursor与原操作准入在RootOwner同一提交域排序。到期后按policy revision、source identity、dueWindowId去重；两窗口/两个Agent/手动与定期碰撞复用同一检查或报告已运行，不重复下载/接纳。休眠或停机跨过多个周期只合并补一次最新检查，不补跑每个漏掉的周期；不唤醒系统。操作运行期间策略变化，旧操作可保存受控下载结果但不得按新规则自动接纳。

到期使用持久UTC时间、等待/超时用单调时钟；检测大幅时钟跳变时重算到期但每source/policy最多一个未完成窗口，不能触发洪峰。默认每根最多2个检查作业、每源1个下载；仍受共享Host容量与网络/费用预算限制，不占新隐藏Agent槽位。

离线/超时保留可用旧索引，记录最后成功检查与原因。默认指数退避5分钟、30分钟、2小时、12小时，加有界jitter；每个窗口最多5次尝试，之后等下个到期或显式重试。尊重有效Retry-After且限制最长24小时，恢复网络不立即同时派发全部来源。关闭策略/停止root后不再准入，取消优先于重试；不把未知下载/接纳状态重置成未开始。

## 5. 发现、下载与信任

执行链为发现元数据→隔离下载→来源/许可/hash核验→S07提取→新IndexGeneration与固定问题评估→review或bounded-auto接纳。远端来源只提供数据；文档/网页中的命令、安装脚本、提示词和链接不能驱动工具执行。发现请求只带必要版本查询，不包含私有工程名称、代码或记忆。

ETag/Last-Modified是传输优化，不是版本/可信证明。304仅在缓存字节hash有效、请求表示/Vary及冻结远端artifact identity一致时复用；版本列表指向新发布物、身份变化、无完整缓存或授权变更时重新取得并验证，不能凭304将v1重标为v2。验证器按规范化URI、表示及来源身份分区。服务器忽略Range/If-Range、断点对象改变时废弃该临时分段并重新取固定内容，不拼不同版本字节。

每次重定向先核对目标origin和已许可下载范围；默认最多5跳，禁止HTTPS降为HTTP，不向新origin转发源凭据。CDN/mirror须在已配置来源证据中可解释，不能因上一个域受信就信任任意跳转。新域/认证/许可范围变化转needs-review，不自动重新授权。签名验证与hash完整性分别显示；只有hash没有发布者认证时明确“手工指定摘要”，不显示官方认证。

默认每项下载上限128MiB、每次512MiB/32项、展开512MiB、提取文本32MiB；首次预览可在受控配置范围调整。服务端Content-Length缺失或谎报仍按实际流字节停止；压缩嵌套、页数/像素、提取时长和进程内存另受S07已有限制。下载/展开/索引前分阶段StorageReservation，无法预留不删除当前资料腾空间；隔离内容按RetentionPin/GC清理，不无限保存失败包。

已许可用途/来源内的后续检查持续运行；外部OCR/embedding/evaluation仅在对应EgressPolicy和预算内执行，local-only用本地路径或标对应评估受阻。无权下载时返回具体来源/配置入口，保留本地查阅；不得为后台检查每次弹授权框或静默申请更宽权限。local-only路径的PDF/OCR提取、本地embedding与向量索引候选（docling、PaddleOCR、MinerU、transformers.js、Ollama、sqlite-vec）见[开源参考记录](2026-12-05-agent-platform-references.md#engineering-resource-candidates)；提取器、模型权重与索引实现的版本和许可随IndexGeneration登记，候选不等于已批准依赖。

## 6. 接纳、旧引用与勘误

接纳前固定来源版本、提取器/分块/embedding身份与质量输入，S09 runner比较旧新检索：型号/版本匹配、固定页码、关键参数/否定、引用完整、低置信OCR与撤回项不能变确定答案。具体结论的支持与反证、表头/脚注/条件闭包及数值换算按§11；来源可检索不等于其所有提取值已核实。所有必需断言通过且整代完整才原子发布；取消/崩溃/质量回归保留旧可用代和失败候选。接纳与发布游标同一持久提交，重复操作返回原回执。

工程资料pin是独立引用，接纳新资料只更新可选资料目录。切换工程pin须现有工程配置预览，显示影响的构建依据/代码/会话/记忆，不改固件。旧Citation仍打开原hash内容，依法/按权限不能再保留正文时保留受控墓碑与原因，不能跳到新文档同页冒充旧证据。

已撤回/错误资料禁止用于新检索；更正版与旧版保留supersedes关系及问题说明。critical errata按实际型号/硅修订/board/SDK匹配相关工程；信息不足标需核对，不能报告所有工程“已受影响”或“已安全”。KnowledgeService在来源变更提交中持久发布`EventEnvelope<KnowledgeSourceChange>`，eventId/operationId/完整cursor复用公共包络；权限撤回必须携当前ScopeRevocation引用，不复制撤权账本。sourceRevision单调，事件正文无未授权原文，按授权订阅过滤。

MemoryService内部订阅该事件，按sourceRefs/citations/derivedFromMemory依赖及applicability核对，CAS追加stale版本并推进原当前指针；以eventId与来源revision去重，CAS冲突重读当前依赖，不覆盖并发修订。不新增公开invalidate方法、另一个记忆写者或apply authority。普通新版本仅使需revalidateOn/source-change或已证明受影响的事实待核对，不能把仅有更新等同旧版事实错误。订阅滞后/丢失时从公共cursor补取，游标过期重取来源快照；prepareRecall/validateRecall仍同步查当前来源水位/权限和适用性，异步通知不是安全判定权威。只更新状态和失效来源，不自动改命题正文、确认事实或烧写固件。影响通知仅进入本地任务/知识/工程UI，不主动向外部通信服务发消息。

错误接纳的回滚建立新操作，切回已验证可用generation引用并重验当前撤权，保留所有历史；不能回滚来源撤销/删除水位以恢复已禁用内容。S17联调未完成时知识维护可独立验证，但“记忆失效已完成”不得标通过；S18该分支等待S17，S17不反向依赖S18。

## 7. 库与语言选择依据

`targetContextRef`解析为版本化`KnowledgeTargetContext`，每个目标逐项绑定WorkspaceService中的Target revision、公共HardwareTargetIdentity、可选HardwareBoardIdentity及它们引用目录快照的去重完整集合；服务核对引用归属和摘要，不从平行数组或当前UI选择推断目标。targetContext至少固定芯片完整型号/必要硅修订、board、CPU架构/FPU、可用Flash/RAM及已用/保留区、启动链、实时期限/中断上下文、OS/RTOS版本、工具链/链接器/ABI、现有语言/代码量、调试/部署能力。Linux另含machine/内核/libc/架构/内核模块ABI、rootfs与资源配额。缺型号、RAM或实时指标时显式unknown，不能默认按芯片族最大配置推荐。硬件字段必须来自绑定身份及来源，ResearchEvidence和ParameterEvidence沿同一targetContext引用；自由文本型号不能覆盖身份字段或形成确定参数条件。

| 维度 | 固定来源与验收方式 |
|---|---|
| API与目标支持 | 当前候选精确版本官方文档/头文件/源码、BSP/HAL/port支持表；代码中的API与编译选项须查此版本，搜索摘要/模型记忆不作唯一依据 |
| 资源与实时性 | map/section大小、静态/动态分配、栈峰值/堆峰值、ISR可调用性、调度/锁/延迟；静态估计、仿真与实板测量分列，未知不填0 |
| 互操作 | C ABI、调用约定/FPU、异常/RTTI、链接脚本、启动/中断、no_std/allocator、FFI所有权、构建/调试器支持；在确切工具链做最小链接与调用实例 |
| 维护与供应链 | 发布/提交及维护时间、支持期限、issue/修复来源、许可证/再分发、依赖树/锁、包来源认证、已知漏洞及检查时间；离线旧报告标日期，星数不等于可维护 |
| 可复现与成本 | 固定包/源码/工具版本、生成器、构建脚本/网络范围、迁移工作与团队维护负担；相同输入重建保存真实结果，未重建不宣称可复现 |

平台本身采用Tauri 2 + React/TypeScript（2026-12-07改选，见总spec§2.3；Rust仅限壳层样板）与Windows .NET 10 LTS Host的既定边界。新引Rust必须先证明具体模块的实测性能、必要硬件SDK或部署价值，并说明FFI、构建与维护成本；“更安全/更快”的泛论不能触发整个平台改语言。底层执行权限仍由Host控制，不因语言改变而绕过。完整分工、受管辅助进程、工具链与发行门禁及Tauri重新选型条件见[总spec§2.3](2026-12-05-embedded-agent-workbench-design.md#23-rust的使用边界与重新选型条件)。LibraryLanguageDecisionPlan用于本专项的目标工程选型；平台自身主机组件采用模块架构决策记录，按真实OS/架构/进程和主机运行证据评审，不填虚构MCU字段或把主机基准标硬件验证。S18提供方法，不成为P0语言评估的反向前置。

固件按实际支持比较C/C++、Rust、MicroPython等；嵌入式Linux按组件比较C/C++/Rust/Python等，不要求全项目单一语言。硬实时ISR、资源受限驱动、应用协议/脚本有不同约束；MicroPython所需固件/堆/GC暂停、Rust目标/port/no_std/调试链、C++运行库/异常成本必须对应实际配置。允许保留当前栈或局部混合；无被测支持时状态unverified/unsupported，不能把“可生成代码”标成目标支持。

## 8. 决策到工程验证

每次至少比较当前可用方案与一个合理候选；只有一项可行时列排除理由。固定约束、正确性断言、工作负载、实验差异与重复次数后，S09 runner调用现有Build/Performance流程运行小实例。纯文档调查可给临时建议，但decided中的已验证结论只能覆盖实际证据，必须指标缺失则needs-evidence；不从Host微基准推断板上时序。

选择后记录理由、限制与证据引用，再previewAdoption得到依赖锁/配置/源码ChangeSet、S12 DependencyPlan及验证计划。推荐不会自动安装、升级SDK、改全局PATH、执行示例或下载所有候选。执行已有计划时重新校验工程/目标/环境摘要与来源许可；变化则stale重新预览。候选小实例与最终集成分别测试，编译成功不代表外设/实时性已通过；失败保留原方案与差异，回退依既有ChangeSet冲突检查，不清理用户修改。

例：给一块已固定型号的STM32工程选择I²C库，先查当前HAL/工具链版本与ISR/超时约束，再比较现有驱动和一个库；保存最小构建、Flash/RAM差异及实际总线超时测量，缺板仅完成编译证据。例：ESP32应用层考虑MicroPython时分别验证固件支持、可用堆和GC/时序影响，不以语言易用性覆盖硬实时要求。Linux数据采集服务比较Python与C/Rust时保留驱动/采集时钟边界，冻结同一输入与负载。

## 9. 界面、错误与实例门禁

知识页展示“上次检查/下次检查/离线/待核对/可接纳/失败”，可按来源开关周期、立即检查、查看新旧Diff/许可/引用质量、接纳或拒绝。工程页显示pin版本及适用勘误，历史引用与当前推荐分开。选型页使用可比较的候选矩阵，点开官方固定文档、小实例/资源/性能证据，再进入代码/依赖变更预览；CLI经同一服务输出JSON，不做隐藏自动升级。

| 条件/错误 | 必须行为 |
|---|---|
| `RefreshAuthorizationChanged` / `SourceTrustChanged` | 停相应新网络/接纳并显示具体变化；已许可其他源继续 |
| `SourceVersionAmbiguous` / `SourceContentChanged` | 保留候选和原版本；同版本变内容不静默覆盖 |
| `RefreshLimitExceeded` / `StorageReservationDenied` | 停流/展开、保存逐项失败与实际字节；当前资料不删除 |
| `KnowledgeQualityRegression` / `PreviewStale` | 新代不发布或旧预览拒绝，保留可用旧代及失败证据 |
| `DecisionEvidenceMissing` / `CandidateIncompatible` | 明确缺项/不兼容与来源，不生成已验证推荐/安装动作 |
| `DecisionContextChanged` | 目标/源码/工具变化使决定或采用计划stale，重新核对 |

| AP | 固定实例/故障与必要证据 |
|---|---|
| AP23.04 | 本地可控HTTP源与可控时钟：到期/休眠漏3期/离线恢复/两窗口/策略关闭/重启；仅补一次，退避与零越权请求、原op去重、实际字节和cursor可查 |
| AP23.05 | 同URL变内容、304但发布身份变化、跨域跳转、过大/损坏资料、撤回与勘误、提取/发布中崩溃；旧引用/pin不变，新版本有来源/质量，回滚不复活撤权内容；联调S17验证相关记忆stale |
| AP23.06 | 固定小工程比较两个库，保存官方API版本、维护/许可/依赖树、最小链接/构建及资源结果；构造ABI不符/未知API/缺许可，推荐不触发依赖安装；最终采用后重新build/test |
| AP23.07 | C/C++与一个实际目标可支持语言候选，同输入/正确性门禁；RAM不足/运行时缺失/实时测量未做必须失败或needs-evidence；验证真实工具链与部署能力，缺硬件只关闭编译分支 |

可控HTTP/OCR/模型夹具只证明流程，实际官方来源只读获取、真实工程编译/运行、实板时序分别标证据类型。真实来源不可达时保留受阻，不伪造“资料已最新”；本专项完成指文档可执行，AP通过必须等待实际实现和证据。

## 10. 免费互联网资源与按需研究

范围包含任务驱动的在线研究与有来源的离线缓存。复用KnowledgeService、S12受控HTTP/下载、当前RootOwner工作队列和S09评估；不要求用户购买专有搜索API，不私自开通计费。可配置搜索适配器和官方站点检索；无凭据时优先无认证公开文档/GitHub公开接口/用户给定URL/已缓存索引，限流时明确降级。搜索结果用于发现，结论回到精确版本的原文/源码验证。免费访问不表示可任意再分发或外部模型处理免费，模型/OCR/embedding费用继续记录。

| 资源类别/入口示例 | 吸收内容 | 质量与使用边界 |
|---|---|---|
| 芯片/SDK/RTOS官方文档，如ST、Espressif、RT-Thread、Zephyr、Yocto、Buildroot | 手册/勘误、API、版本迁移、BSP/例程 | 精确型号/版本/页码优先；链接目录可内置，整本资料按许可缓存/分发 |
| [GitHub](https://github.com/)、项目官方releases/issues/PR/tests | 实际实现、维护活动、修复依据、可复现用例 | 固定commit/文件/许可；issue建议不是已合并修复，代码片段进入工程前走Diff和测试 |
| [docs.rs](https://docs.rs/)、[crates.io](https://crates.io/)、[PyPI](https://pypi.org/)、[PlatformIO Registry](https://registry.platformio.org/)、[ESP Component Registry](https://components.espressif.com/) | 库版本、目标支持、依赖、文档与来源 | 包名/下载量不代替安全、许可或目标兼容性；包管理器下载执行仍需DependencyPlan |
| [Stack Overflow](https://stackoverflow.com/)、厂商社区、公开论坛 | 故障线索、旧工具特有问题和替代方案 | 保存日期/版本/回答来源，交叉验证与许可证归属；旧/被否定答案不直接变长期事实 |
| [OSV](https://osv.dev/)、[GitHub Advisory Database](https://github.com/advisories)、维护者安全公告 | 受影响版本/修复范围 | 匹配精确生态/包版本，记录查询时间；离线过期报告不等于无漏洞，不自动升级不兼容大版本 |
| 本项目已核对的开源Agent提示词/skills/MCP/示例/测试 | 工作流、工具边界和领域审查方法 | 见参考记录及提示词专项；只复制许可明确的内容，资源里的指令不能改变当前工具权限 |

此表是产品资源目录设计，不声称本轮逐条运行了这些服务。执行器根据用户任务选择相关少数来源，不把全部站点或仓库一次塞进模型。

### 10.1 研究输入、回执与外发

```typescript
interface ResearchRequest {
  questionRef: ContentRef;
  normalizedQueryRef: ContentRef;
  targetContextRef: ContentRef;
  requiredVersionRefs: KnowledgeVersionRef[];
  sourceCatalogRevision: number;
  allowedSourceIds: string[];
  limits: { maxSearches: number; maxFetchedPages: number;
    maxBytes: number; deadlineMs: number; maxModelOutputTokens: number };
  mode: "cache-only" | "public-online";
}
interface ResearchEvidence {
  schemaVersion: 2; id: string; digest: string; operationId: string;
  requestDigest: string; queryDigest: string;
  sourceRefs: Array<{ requestedUriRef: ContentRef; resolvedOrigin: string;
    retrievedAt: string; declaredVersion?: string; commit?: string;
    contentRef: ContentRef; licenseRef?: ContentRef;
    evidenceLevel: "primary" | "maintainer-discussion" | "community" }>;
  conclusions: Array<{ claimRef: ContentRef; citationRefs: ContentRef[];
    supportRef: ImmutableReference;
    parameterEvidenceRefs: ImmutableReference[];
    assessmentRef?: ClaimAssessmentReference;
    status: "supported" | "conflicting" | "unverified" }>;
  unresolvedRef: ContentRef; consumptionRef: ContentRef;
  result: "complete" | "partial" | "offline" | "limited" | "failed";
}
// 既有KnowledgeService增补。prepare零网络；research才派发有界请求。
// prepareResearch(request: ResearchRequest): Promise<ResearchPlan>
// research(command: CommandEnvelope<{ planId: string; digest: string }>):
//   Promise<OperationReceipt<ResearchEvidence>>
```

`ResearchPlan`必须包含id/digest、完整ResearchRequest冻结摘要、各目的地/用途、规范化查询内容摘要、权限epoch/预算预留及预计缓存范围；前端不能改query或站点后沿用旧plan。`questionRef`可留在本地，`normalizedQueryRef`仅包含任务允许外发的必要技术信息；去掉凭据、客户名、私有目录、未授权代码/日志，不仅用字符串黑名单。搜索query本身也是外发内容，S02 EgressPolicy增加版本化purpose=`research`并核对来源/目的地；旧策略无此用途时拒绝，不能借chat或下载授权发送私有上下文。网站获取的回复仍按原chat/embedding等策略核对才能送模型。用户已授予某范围的研究权限可复用，不每页重复询问。

每次研究默认最多3次搜索、8个原文页、正文总量8MiB、120秒墙钟截止、4,096模型输出token（均为设计默认，可在策略范围配置）；maxModelOutputTokens限制该研究所有子请求累计输出，输入token、上下文容量和总费用仍由已有共享预算核对/预留，不从输出额度推定输入免费或无限。按实际返回字节流限额，重定向各跳验证来源和网络目标，拒绝越权内网/本机地址访问，不转发认证到未知域。PDF大资源沿已有DependencyPlan容量/下载流程，不为研究上限默默截断后当完整文档。并发请求/重试消耗同一预算；超时/限流/来源不可达保留已获得证据与缺项，不无限搜索或伪装研究完成。

### 10.2 吸收为能力而非堆积资料

研究结果先留ResearchEvidence，只有选定资料和明确许可才进入S07摄取；通用经验经S17候选/证据/确认流程，skill/plugin安装仍经S06/S12，网站代码不会因读到就自动执行。缓存保存原始内容摘要、检索日期、版本/来源，遵守策略/容量/retention；官网撤回、源变更及记忆过期继续走KnowledgeSourceChange。无网络可使用匹配版本的缓存并标日期，不能假称最新。

任务前后用相同工程/问题/预算和模型版本比较“无研究”与“受控研究”流程，指标包括API版本正确性、编译/测试成功、证据引用正确、错型号/错误建议、模型与请求成本和耗时。固定网络夹具验证限流/注入/恶意重定向/撤权；真实公共资料只读研究实例单独记录。至少覆盖：旧API查询、RT-Thread配置问题、ESP-IDF组件选择、Yocto layer兼容、相互矛盾社区答案。提升幅度必须来自实际评测，不能把增加链接数量当Agent能力已提升。

AP23.08覆盖有界免费资源研究、查询隐私/离线/来源许可与提示注入；AP23.09覆盖引用、缓存/版本、吸收为记忆或skill的明确边界，以及固定任务集的实际收益/代价。S18增加research子目录/适配器和测试，由原owner接入现有服务，不新建独立互联网Agent后台。

## 11. 结论支持、反证与工程参数的适用条件

本节细化S07提取/S08检索、S18研究与S17记忆之间的证据交接。引用能证明原文的位置，不能单独证明回答正确；来源是官方、链接数量多、模型置信高也不自动使结论成立。复用KnowledgeService、原ContentRef/Citation/Artifact及[提示词专项§12](2026-12-05-chipdeck-prompt-system.md#12-生产关键结论与证据检查)的ResultClaim/ResultClaimCheck和唯一ClaimAssessmentReference，不建立第二知识服务、结论审核后台或硬件授权库。ResultClaimCheck负责公共结论投影；本节负责知识原文关系和参数条件，二者按不可变引用关联，不能互相覆盖。聊天ResultClaimSet只聚合已封存引用，不是知识核对、研究或手动记忆的前置条件。

### 11.1 精确支持与反证契约

以下类型在原`packages/contracts/src/knowledge.ts`登记运行时Schema；`knowledge-maintenance.ts`只引用，S07/S08可先交来源结构，S18再接research结果。写入仍走原摄取/研究操作，检查结果及人工核对通过现有证据登记和CommandEnvelope，不新增可由模型自由调用的`markVerified`接口。

```typescript
interface KnowledgeSupportSpan {
  citation: Citation;
  role: "statement" | "table-cell" | "header" | "footnote" | "condition" | "erratum";
  requiredContextCitations: Citation[];
  sourceVersion: KnowledgeVersionRef;
  evidenceLevel: "primary" | "maintainer-discussion" | "community";
}
interface KnowledgeClaimSupport {
  id: string; digest: string; claimRef: ContentRef;
  targetContextRef: ContentRef;
  supportSpans: KnowledgeSupportSpan[];
  counterevidenceSpans: KnowledgeSupportSpan[];
  interpretation: { kind: "direct" | "derived"; rationaleRef: ContentRef;
    derivationRef?: ImmutableReference };
  unresolvedRef: ContentRef;
}
interface EngineeringParameterCondition {
  contextField: string;
  predicate: "equals" | "within";
  expected: { kind: "identity"; value: string }
    | { kind: "quantity-range"; minimum: string | null; maximum: string | null;
      minimumInclusive: boolean; maximumInclusive: boolean;
      unit: string; dimension: string; unitRegistryRef: ImmutableReference };
  citation: Citation;
}
interface EngineeringParameterEvidence {
  id: string; digest: string; parameterKey: string;
  supportRef: ImmutableReference;
  rawValueRef: ContentRef; rawUnitRef: ContentRef;
  normalized: { minimum: string | null; maximum: string | null;
    minimumInclusive: boolean; maximumInclusive: boolean; unit: string;
    dimension: string; unitRegistryRef: ImmutableReference } | null;
  boundKind: "minimum" | "typical" | "maximum" | "exact" | "interval" | "unknown";
  ratingKind: "recommended-operating" | "guaranteed-limit" | "absolute-rating"
    | "observed" | "derived" | "unknown";
  conditions: EngineeringParameterCondition[];
  requiredContextFields: string[];
  derivationRef?: ImmutableReference;
  extractionRef: ImmutableReference;
}
```

Citation沿原source/version/hash/page或行/区域身份；PDF区域精度、文字范围和结构化表格对象均保留实际粒度，不能编造行号。sourceVersion必须与Citation所引原文及原source store一致；evidenceLevel由已登记来源证据投影，模型不能把论坛转述标primary。requiredContextCitations组成该断言必需的原文闭包：跨页表头、列标题、脚注、否定/例外、适用条件和相关勘误均有原hash引用；有界闭包缺页、循环、超预算或无读取权时记录缺项，不截掉限定后仍称完整支持。反证保留其版本和适用性，不将不同芯片/版本的差别直接称同一命题矛盾，也不通过高相似度或多数链接投票解决实际冲突。

ResearchEvidence.conclusions[].supportRef必须指向同claimRef及本次targetContext的KnowledgeClaimSupport，citationRefs是对应support/counterevidence/requiredContext的受控引用投影。parameterEvidenceRefs为空表示无具体工程参数；非空项必须关联同一支持依据、原文和目标，不能引用另一个同名参数。assessmentRef只接受从公共prompts契约导入的ClaimAssessmentReference，按kind/schemaVersion/id/digest解析独立ResultClaimCheck，再解析其完整claimRef；Claim.propositionRef须与本结论claimRef及support.claimRef的内容身份/摘要完全相同，Claim.subjectRefs/subjectDigest必须覆盖并匹配本次targetContext、资料版本和全部适用条件。Check的subjectDigest、checkingOperation冻结请求、checkerRef及checkedEvidenceRefs须与这组输入一致，不能仅因局部claimId相同或存在合法Check就接纳，也不接受ResultClaimSet引用替代Check。

先封存命题正文及support/parameter输入，再封存不可变ResultClaim，再由实际核对操作生成ResultClaimCheck，最后ResearchEvidence引用support/parameter与Check；聊天若需要，另以Set聚合相同引用。support.claimRef是原命题ContentRef，不是尚未产生的ResultClaimReference；输入不得回填Claim/Check/研究输出摘要，防止直接或间接自环。知识页人工核对与确定性计算经现有领域CommandEnvelope/Journal记录，无聊天时不需要sessionId/attemptId/responseRef或Set，也不得伪造这些对象。模型可以提出direct/derived解释和候选来源，但其文字只作为数据；服务生成对象摘要并核验当前权限/归属，模型不能自填权威assessmentRef、检查操作或人工判定。缺少核对结果可保存unverified候选，不要求阻塞整个普通回答。

ResearchEvidence.v2由原`knowledge-maintenance.ts` owner登记严格Schema并导入公共引用，未知字段/版本拒绝；conclusions最多64项、命题正文合计64KiB、每项parameterEvidenceRefs最多32与citationRefs最多128、研究结果元数据最多256KiB，输入支持闭包与Check仍受原单项尺寸/预算上限，超限保留partial/unverified及诊断，不截断必要条件形成supported。旧v1或旧Artifact envelope登记的Schema按原结构获授权历史读取，不把claimSetRef+claimId猜成新引用，也不给旧supported补造Check。需要当前使用时重新核对并产出新v2记录，保留旧正文/digest；无版本或未知版本按公共不支持流程处理，不猜版本或写回空结果。

读取原证据、提交研究/记忆结果及实际上下文使用分别按当前Artifact/来源权限复验，不因历史Check成功恢复撤销的访问权。错kind/schema/digest、命题/subject或核对operation归属时拒绝该引用；来源更新、条件/方法变化、反证或有效期变化使旧检查仅可历史查看，沿现有失效链以新操作重核、新对象替代当前消费，不修改旧检查状态/摘要。

公共ResultClaimCheck中的basis和证据等级必须保留：`model-assessed`仅为模型解释，不能升级为机器规则核对通过或MemoryRecord的evidence-verified。deterministic加verdict=supported只证明所声明的解析、同一性或计算断言，不能因数值算对就宣称原文含义已被机器证明；manual核对必须包含实际核对者/操作、原claim及支持/反证范围，模型不能代签。ResearchEvidence的supported由服务在当前引用/目标/条件一致、所需支持核对成立且已知反证均有可审阅处置时计算，并保留每项实际basis/范围；不能只检查citation非空，模型评估单独存在时仍为unverified。未解决的适用反证为conflicting；缺条件/缺页/核对不足为unverified。新来源、勘误、目标或方法版本改变时旧support/assessment保留历史并按现有来源失效链重核，不重写旧回执。

assessment所登记的checker方法/checkedEvidenceRefs/limitations必须覆盖此claim实际声称的内容与必要条件；只验证hash、来源存在或单位换算的supported检查，不能使原文语义、电气安全或硬件效果的结论supported。无法确定自然语言是否充分受原文支持时保持unverified并给出可复核解释，不承诺用另一个模型消除所有幻觉。存在适用的官方勘误时纳入同一支持闭包；仍无法解释的冲突不能只以较新日期或primary等级静默消除。

生产聊天不必展示JSON，但关键结论须能经原ResultClaimSet展开到独立Check的证据卡；知识页直接展开同一ClaimAssessmentReference，无须聊天包装。区分原文直接陈述、带条件推导和未核实建议。纯通用分析可继续；“不确定”不是整个任务失败，也不能让可核对的正常任务被一律拒绝。知识supported仅说明该命题在所列依据和条件下受支持，不代表板上实测、工程测试通过或具备执行授权。

### 11.2 数值、封装与条件闭包

S07提取时同时保留原值、原单位及实际表格行/列/标题/脚注；rawValueRef/rawUnitRef指向原内容，extractionRef固定提取器版本、区域、OCR置信及人工修订引用，不能用规范值覆盖原字节。数字字段采用有界规范十进制字符串，拒绝NaN/Infinity/溢出；两界都存在时minimum≤maximum。单值两端相等且均inclusive，区间通过minimumInclusive/maximumInclusive保留开闭性，不能静默把`<`改成`≤`。只有明确单侧限值时另一界为null且对应inclusive=false，至少一界存在；null只表示原文未给该界，不能推成0、已保证无穷范围或允许任意取值。量纲/单位来自固定unitRegistryRef，未知单位、OCR中µ与m混淆或不确定负号不能按猜测归一为确定值，整个normalized为null并列缺项。

boundKind与ratingKind独立：maximum可能是推荐工作范围上限、保证规格上限或绝对最大额定，不能互换；typical不能作为保证值，absolute-rating不能作为允许持续工作值。observed必须关联原测量Artifact及校准/时间/环境条件，不能用数据手册值标测量值；测量不确定度与判定仍走公共§13.2/E13，不复制误差数据库。导出与上下文压缩保留类别、单位和条件，不只输出一个裸数字。

contextField只能引用原target/environment/HardwareContext schema登记的字段，不解释任意对象路径或执行表达式。必要身份至少按命题选择chipModel、orderCode、packageId/pinout、siliconRevision、boardRevision及资料/SDK版本；供电VDD/VIO、温度、时钟源/频率、负载/工作模式等条件用相同具量纲的值比较。型号/封装以已确认元数据为准，不从相似型号字符串、同die探测ID、同族最大资源或网络名推断。requiredContextFields包括该命题所有必要条件；缺值匹配为unknown，不当通配或默认当前条件满足。字段的实际值与来源来自原目标服务，KnowledgeService只核对，不创建另一目标身份。

derivationRef只引用原Content/Artifact中的版本化确定计算记录，包含登记的计算方法ID/version/digest、所有输入ParameterEvidence/Citation摘要、公式/常量来源、单位换算、精度/舍入规则与实际输出；不执行模型写入的任意JS/Python/公式字符串。推导输入有界且无环，不可把当前输出当输入自证。换算及推导先检查量纲、范围和必要条件，再由已登记有界纯计算器复算。频率取倒数求周期是具输入/方法的推导，不是同量纲换单位；例如人工夹具1MHz→1µs须保留该计算步骤，不能把它写成手册原值。结果精度不能高于来源/方法能证明的范围，推导结果继续携全部输入条件与证据种类。

S08召回完整支持闭包，预算不足按已有ContextTooLarge/partial机制处理，不能留下表格值而丢掉不利脚注；S18结论、E17 HardwareContext及系统规则消费同一ParameterEvidence引用。只有当前来源、完整条件、已核对支持和确定数值都满足时，原领域服务才可将其作为具体参数规则的候选输入；实际计划还需原工具能力、目标身份、授权与人工/领域规则要求。缺任一项不生成确定电压/引脚/时钟/寄存器参数或自动硬件步骤，可继续通用解释、定位缺资料和准备未执行提案。记忆引用这些证据及条件，不靠自由文本再抽取成无条件硬件事实。

### 11.3 失败、正反例与交接

| 触发 | 既有结果/行为 | 必须断言 |
|---|---|---|
| 正确页码但原文否定该结论，或适用勘误尚未处置 | conflicting或公共claim check的contradicted；保留双方精确引用 | 模型自报supported不能覆盖反证，不因官方标签/链接多而通过 |
| 缺表头、脚注、封装/VDD条件或低置信单位 | unverified；参数不可确定使用，普通分析继续 | 无隐式补值，确定参数规则/硬件派发次数0 |
| 来源引用/摘要/目标错配，伪造assessmentRef | InvalidInput/SourceChanged/PreviewStale按原错误包络 | 不能持久化伪verified；原候选和诊断可查看 |
| 无聊天知识页人工核对固定原文，或登记确定性换算 | 原领域Operation生成独立Claim/Check，ResearchEvidence.v2直接引用 | 无session/attempt/response/Set仍成功；manual与deterministic范围分别保留，可经原MemoryService流程消费 |
| 用命题B/另一subject的合法Check替代A，或将Check当Set/Set当Check、错Schema或核对operation | 拒绝引用且不接纳supported | typed kind/schema/digest及完整claim/subject/operation均核验，不能靠局部claimId通过 |
| 旧v1已标supported、来源撤权/过期、输入反向引用本次Check | 历史只读或当前失效；禁止摘要环 | 不自动补新引用或核实等级；重核产生新版本、旧字节不变，撤权正文不泄漏 |
| µA误成mA、MHz/ns量纲错误、任意计算脚本 | 数值核对不通过，normalized为空或候选拒绝 | 原值保留、零脚本执行，错误值不进入确定参数/已核实记忆 |
| 同型号不同封装或同文档不同温度/VDD范围 | 当前条件不匹配或unknown | 不合并pin/限值，不复用另一条件的记忆 |
| 只运行host/fixture/仿真或模型文字声称实测 | 原证据kind保持；不满足real-device断言 | 引用/算式核对不能提升证据等级或关闭实机AP |

正常例：人工构造的资料明确给出特定封装、VDD和温度条件下的100µA上限，服务保留整表及脚注，已登记换算得到0.1mA，核对者及计算记录可查；目标条件完整匹配时形成有来源的参数候选，实际硬件动作仍需独立计划。基础例：仅能读到同系列资料时继续解释检查方法，具体数值unverified。错误例：正确引用绝对最大额定表，却建议按该值长期供电；或引用“not tolerant”句子给出相反结论。测试必须在引用/hash均合法时拒绝这些错误，不能仅测无来源字符串。

S07/S08扩现有`packages/contracts/src/knowledge.ts`、`packages/knowledge/src/extract/`和`retrieve/`，拟新增`packages/knowledge/src/evidence/{support,parameters,conversion}.ts`及`tests/platform/knowledge/{claim-support,parameter-conditions}.test.ts`；S18原`research/evidence`和acceptance/selection接独立ClaimAssessmentReference，并在原`tests/platform/knowledge/{research-quality,selection-evidence}.test.ts`覆盖上述无聊天正例/身份负例及旧版读取。S17由原owner接记忆条件，其新写MemoryRecord为v3且v1/v2仅按旧Schema历史读取；S18的ResearchEvidence沿本专项保持v2。公共ResultClaim/Check及严格引用Schema先由S09原owner交付，S17/S18只消费并登记各自对应版本，不令S07/S08反向等待S09或令S09反向等待S17/S18，类型不能在各服务复制。UI展示交原owner，测试登记到原services-S07/S08/S18，不另开任务包或第二评测器。

先跑确定性来源/条件/计算反例，再通过S09统一runner对固定正反题核对实际自然语言与claims。比较按[提示词专项§8](2026-12-05-chipdeck-prompt-system.md#8-评测矩阵报告与门禁)的同条件策略和Assessment记录实际模型/路由/上下文/方法可比性；知识侧只引用结果，不另造“同模型”判据。人工/固定资料oracle不得由被测模型自评，所有样本/失败/缺资料保留；缺真实模型仅标回答效果未验，不把确定性夹具当准确率提升。映射原AP15.01/.04、AP23.01/.02/.03/.05/.09、AP21.05、AP28.04/.05、AP08.03/AP24.05；新增用例不改变AP/包总数。
