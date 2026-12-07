# Agent 平台：首次启动、工程文件与目录生命周期

日期：2026-12-05。状态：拟实现契约；下列接口、包形态和用例尚未实现或执行，不构成运行结果。

与[总 spec](2026-12-05-embedded-agent-workbench-design.md)、[公共契约](2026-12-05-agent-platform-contracts.md)、[UI 规范](2026-12-05-agent-platform-ui.md)共同使用。本文件补齐 AP13.07、AP03.05、AP03.06、AP01.04，并细化 AP01.03、AP03.04、AP16.01–AP16.03、AP19.04 的工作树/集成证据边界；不替代已有 OperationJournal、DocumentSnapshot、批准、路径与构建契约。

## 1. 范围、触发与责任边界

触发场景为新 Windows 用户首次打开发行包、Agent/LSP 对多文件提交修改、含中文的旧工程文件保存，以及工程目录改名/换盘后再次打开。目标是这些正常使用过程不会造成静默失败、半套代码被构建、转码损坏或错误工程接管。

新产品Windows Host采用独立的.NET10 LTS `win-x64`自包含发布目录，由新平台发行包纳入闭包；不修改旧WPF/Worker的.NET8 framework-dependent部署，也不将旧Desktop Runtime前提套到新Host。SDK/运行时来源与摘要固定在`runtime/dotnet-host.json`，独立编译验证既有边界复用和许可兼容性；不因新Host选型宣称旧包已迁移。

Node/Pi 运行时依照公共打包契约固定并随产品交付。用户无需安装 .NET SDK、全局 Node 或全局 Pi 才能打开新产品；Git、编译器、SDK、商业许可、硬件驱动仍按各自能力检测与 DependencyPlan 管理。首次启动和工程浏览不得隐式下载依赖、登录账号或发起模型请求。

DocumentService 是文档字节、缓冲区与 ChangeSet 的协调者；WorkspaceService 是 Project 根绑定的唯一写者；Host 执行已验证的文件操作。平台内 GUI/CLI/Agent/LSP/构建遵守同一屏障。外部编辑器、杀毒程序、同步盘、用户终端和第三方程序不受此屏障隔离，始终可能改变磁盘，必须再次核对并报告冲突。

“重新关联工程”只改变经过确认的根绑定，不负责搬运、删除或猜测用户目录。文件复制/移动不是该接口的隐藏副作用。未提供真实工程身份线索时停留在待核对状态，不以同名目录或内容近似自动宣布恢复。

工作树是同一逻辑工程下独立的执行根。WorkspaceService为主根和每个受管工作树持有独立worktreeId及根绑定，DocumentService仍是各根内容的唯一协调者。协作调度只引用工程服务的冻结基线/审查证据，不自行调用Git重建另一套源码状态。本文工作树契约属于产品功能；开发本平台时的人工文件owner约定不能代替该运行时契约。

## 2. 服务签名与数据格式

下列方法通过公共版本化信封调用；副作用请求仍有 OperationId、请求摘要、批准绑定与权威回执。示意类型引用公共 ID、ArtifactRef、DocumentSnapshot，P0实现时固定其序列化 schema 与运行时校验。

```typescript
interface StartupReport {
  productManifestHash: string;
  state: "checking" | "ready" | "limited" | "repairRequired";
  dataRoot: string;
  dataRootWritable: boolean;
  components: Array<{ id: string; version?: string;
    state: "available" | "missing" | "incompatible" | "failed";
    diagnosticId?: string; repairAction?: string }>;
  capabilities: Array<{ id: string; available: boolean; reasonCode?: string }>;
}
interface DocumentByteFormat {
  encoding: "utf-8" | "utf-16le" | "utf-16be" | "gbk";
  bom: "none" | "utf8" | "utf16le" | "utf16be";
  newline: "lf" | "crlf" | "cr" | "mixed" | "none";
  finalNewline: boolean;
  encodingSource: "bom" | "strict-utf8" | "project-config" | "user";
  rawByteHash: string;
  codecVersion: string;
}
interface ActiveDocumentExpectation {
  bufferId: string;
  bufferRevision: number;
  bindingRevision: number;
}
interface DocumentBindingTransition {
  bufferId: string;
  expectedBindingRevision: number;
  nextBindingRevision: number;
  fromPath: string;
  to: { state: "bound"; path: string }
    | { state: "deleted"; previousPath: string };
}
interface ChangeSetEntry {
  entryId: string;
  kind: "create" | "write" | "delete" | "rename";
  path: string;                         // 根内规范化相对路径
  destination?: string;                 // rename 的目标路径
  renameMode?: "move" | "case-only";
  expectedByteHash: string | null;      // null 仅表示预期不存在
  expectedDestinationHash?: string | null;
  expectedDocuments: { source: ActiveDocumentExpectation[];
    destination?: ActiveDocumentExpectation[] };
  bindingTransitions?: DocumentBindingTransition[];
  hunkSelection?: { manifestRef: string; manifestDigest: string;
    parserRef: { id: string; version: string; digest: string };
    selectedHunkIds: string[]; composedAfterArtifactRef: string;
    composedAfterByteHash: string };
  afterArtifactRef?: string;            // 已暂存的精确输出字节
  byteFormat?: DocumentByteFormat;
}
interface ChangeSet {
  id: string;
  projectId: string;
  worktreeId: string;
  rootRevision: number;
  sourceRevision: number;
  previewHash: string;
  selectedEntryIds: string[];
  entries: ChangeSetEntry[];
  state: "preview" | "staged" | "applying" | "applied" | "partial"
    | "interrupted" | "conflict" | "recovering" | "rolledBack" | "cancelled";
  resolution?: { kind: "continued" | "rolledBack" | "keptPartial";
    recoveryOperationId: string; verifiedSourceRevision: number;
    verifiedManifestRef: string; verifiedManifestDigest: string };
  bindingCommit?: { transitionsRef: string; transitionsDigest: string; sourceRevision: number;
    committedAt: string };
  receipts: Array<{ entryId: string; beforeHash: string | null;
    intendedAfterHash: string | null;
    state: "pending" | "unknown" | "applied" | "restored" | "conflict" | "retained";
    verification?: { manifestRef: string; manifestDigest: string;
      sourceHash: string | null; destinationHash?: string | null;
      documents: { source: ActiveDocumentExpectation[];
        destination?: ActiveDocumentExpectation[] }; verifiedAt: string };
    recoveryOperationId?: string }>;
}
interface ProjectRootBinding {
  projectId: string;
  worktreeId: string;
  root: string;
  realPathIdentity: string;
  rootRevision: number;
  state: "available" | "missing" | "identityMismatch" | "rebindPending";
}
interface RebindPreview {
  id: string; projectId: string; worktreeId: string; expectedRootRevision: number;
  candidateRoot: string; candidateRealPathIdentity: string; previewHash: string;
  evidence: Array<{ kind: string; expected?: string; observed?: string; matches: boolean }>;
  affectedRefs: string[]; blockingOperations: string[];
}
interface WorktreePlan {
  id: string; projectId: string; sourceWorktreeId: string;
  sourceRootRevision: number; sourceRevision: number;
  repoIdentity: string; gitCommonDirIdentity: string; sourceGitDirIdentity: string;
  headCommit: string; headRef: string | null; // null为detached，不代表不存在HEAD
  indexManifestRef: string; indexManifestDigest: string;
  selectionManifestRef: string; selectionManifestDigest: string;
  selectedSourceManifestRef: string; selectedSourceManifestDigest: string;
  materializationManifestRef: string; materializationManifestDigest: string;
  bufferSelections: Array<{ path: string; bufferId: string; bufferRevision: number;
    diskHash: string | null; choice: "disk" | "buffer-snapshot" | "exclude-buffer";
    selectedArtifactRef?: string; selectedByteHash?: string }>;
  destination: { parentPath: string; parentRealPathIdentity: string;
    relativeName: string; expectedAbsent: true };
  mode: "detached";
  planDigest: string;
}
interface SourceInputMaterialization {
  path: string;
  representation: "regular" | "lfs-pointer" | "lfs-payload";
  attributesDigest: string;
  materializationState: "not-required" | "pointer-only" | "verified-local" | "missing" | "mismatch";
  lfs?: { pointerDigest: string; oidAlgorithm: "sha256"; oid: string; size: number;
    pointerOrigin: "selected-git-blob" | "selected-content";
    baselinePointerDigest?: string };
  payloadArtifactRef?: string;
  payloadDigest?: string;
}
interface WorktreeBinding extends ProjectRootBinding {
  repoIdentity: string; gitCommonDirIdentity: string; gitDirIdentity: string;
  sourceWorktreeId: string; creationOperationId: string;
  baselineManifestRef: string; baselineManifestDigest: string;
}
interface PendingWorktreeIdentity {
  creationOperationId: string; revision: number; planDigest: string;
  repoIdentity: string; gitCommonDirIdentity: string;
  destination: WorktreePlan["destination"];
  checkout: { state: "present"; identity: string } | { state: "absent" | "unknown" };
  gitDir: { state: "present"; identity: string } | { state: "absent" | "unknown" };
  registrationState: "present" | "absent" | "unknown";
  ownedEntriesManifestRef: string; ownedEntriesManifestDigest: string;
}
interface ProjectSpecRevision {
  specId: string; projectId: string; worktreeId: string; rootRevision: number;
  revision: number; digest: string; parentRevisionRef?: string;
  requirementSetRef: { id: string; digest: string };
  designRef?: { id: string; digest: string };
  taskMapRef?: { id: string; digest: string };
  state: "needs-input" | "requirements-ready" | "design-review"
    | "ready-for-tasks" | "superseded";
  createdByOperationId: string;
}
interface SpecRequirement {
  requirementId: string; statementArtifactRef: { id: string; digest: string };
  sourceRef?: { id: string; digest: string };
  targetRefs: Array<{ id: string; digest: string }>;
  acceptanceContractRef?: { id: string; digest: string };
  status: "draft" | "needs-input" | "confirmed" | "superseded";
}
interface SpecDecisionLink {
  decisionId: string; requirementIds: string[]; alternativesRef: string;
  decisionRef: string; confirmedBy: string; confirmedByOperationId: string;
}
interface SpecTaskLink {
  draftTaskId: string; taskId?: string; requirementIds: string[]; decisionIds: string[];
  validationPlanRef: { id: string; digest: string };
}
interface SpecImpactPlan {
  id: string; digest: string; projectId: string; worktreeId: string;
  beforeRevisionRef: { id: string; digest: string };
  proposedRevisionRef: { id: string; digest: string };
  changedRequirementIds: string[]; affectedDecisionIds: string[];
  affectedTaskIds: string[]; staleEvidenceRefs: string[];
  preservedTaskIds: string[]; expectedSourceRevision: number;
  taskResolutions: Array<{ taskId: string; action: "preserve" | "update"
    | "split" | "supersede"; successorTaskIds: string[] }>;
}
interface GitTreeSnapshot {
  repoIdentity: string; gitCommonDirIdentity: string; worktreeId: string;
  rootRevision: number; headCommit: string; headRef: string | null;
  indexManifestRef: string; indexManifestDigest: string;
  sourceManifestRef: string; sourceManifestDigest: string;
  dirtyBufferRefs: string[];
}
interface GitOperationPlan {
  id: string; digest: string; action: "stage" | "unstage"
    | "commit" | "push" | "revert-commit";
  projectId: string; worktreeId: string; expected: GitTreeSnapshot;
  selectedEntryRefs: Array<{ path: string; entryId: string;
    hunkIds?: string[]; expectedBlobDigest: string | null;
    resultingBlobDigest: string | null }>;
  commitMessageRef?: string;
  target?: { remoteName: string; urlDigest: string; branchRef: string;
    expectedRemoteCommit: string };
  hookRefs: Array<{ path: string; digest: string; grantRef?: string }>;
  revertCommit?: { commitOid: string; treeDigest: string;
    changeSetRef?: { id: string; previewHash: string }; // E02执行必填；E01只读候选不创建ChangeSet
    expectedResultManifestDigest: string };
  expiresAt: string;
}
interface WorktreeCleanupPlan {
  id: string; digest: string; projectId: string;
  target: { kind: "published"; worktreeId: string; expectedRootRevision: number }
    | { kind: "incomplete"; creationOperationId: string;
        pendingRevision: number; pendingIdentityDigest: string };
  repoIdentity: string; gitCommonDirIdentity: string; gitDirIdentity: string | null;
  currentManifestRef: string; currentManifestDigest: string;
  baselineManifestDigest?: string; integratedManifestDigest?: string;
  activeTaskRefs: string[]; activeClaims: string[];
  retainedEvidencePins: string[]; changedEntryRefs: string[];
  untrackedEntryRefs: string[]; dirtyBufferRefs: string[];
  preservationArtifactRef?: string;
  preservationBindingsRef?: string;
}

interface EngineeringEvidenceSubject {
  projectId: string; worktreeId: string; rootRevision: number; sourceRevision: number;
  baseSourceManifestDigest: string; patchDigest: string;
  finalSourceManifestDigest: string;
  methodRef: { id: string; version: string; digest: string };
  subjectDigest: string;
}
interface ReviewEvidence {
  id: string; taskId: string; operationId: string;
  subject: EngineeringEvidenceSubject;
  reviewerRef: string; result: "passed" | "changes-requested" | "incomplete";
  findingsRef: string; evidenceRefs: string[];
  executionProvenanceRef: { id: string; digest: string };
}
interface ValidationEvidence {
  id: string; taskId: string; operationId: string;
  subject: EngineeringEvidenceSubject;
  buildResultRef?: string; artifactManifestRefs: string[];
  runnerRef: { id: string; version: string; digest: string };
  environmentDigest: string; inputManifestDigest: string;
  result: "passed" | "failed" | "interrupted" | "insufficient-evidence";
  evidenceRefs: string[];
}
```

DocumentSnapshot 增加 `worktreeId`、`rootRevision`、`byteFormat`、`bindingRevision` 和 `bindingState: "bound" | "deleted"`；其中 `diskHash` 对应原始磁盘字节摘要，`contentHash` 对应解码后的明确文本版本，二者不可互换。bufferId是DocumentService协调的文档身份，同一文档的多个窗口共享该身份；bindingRevision标识路径绑定版本，与文本bufferRevision分别递增。bound时path是当前绑定路径，deleted时path仅保留最后位置，内容是可恢复的脱离磁盘草稿，不能作为普通保存目标。原始字节和逐行换行信息由 DocumentService 保留，不要求把整文件塞进协议帧。现有工程迁移时给主根分配稳定worktreeId；根/缓冲区/修改/构建/任务执行位置均以projectId与worktreeId定位，不能仅凭逻辑projectId写入当前选中的目录。rootRevision与sourceRevision分别在该绑定下协调。

expectedDocuments冻结路径两端的完整活动文档集合，包括尚无磁盘文件的新文档；空数组只表示已确认没有活动文档，不能用缺字段或expectedDestinationHash=null代替。source必填，rename的destination必填；预览后打开、关闭或改变任一端绑定/文本版本均需重新核对，冲突在写前拒绝。rename/delete必须有bindingTransitions（无活动文档时为空）；每项固定源bufferId、旧路径/绑定版本与下一绑定版本，下一版本为当前版本加一。rename迁移到destination，delete转deleted并保留原文/格式与磁盘基线；目标已有不同bufferId时先显式解决文档冲突再重预览，不能合并或覆盖目标草稿。仅大小写改名两端必须是同一文件与同一活动文档集合，去重后只迁移一次，不新建bufferId。这些字段进入原previewHash/批准及Journal，不建立另一套文档事务；bindingCommit引用实际提交的不可变迁移清单，恢复产生新清单并保留原计划/提交历史。

WorktreePlan的indexManifest是规范化路径/对象ID/文件模式/冲突stage清单，其摘要不是会受Git可选刷新影响的index文件时间戳。selectionManifest列每个路径的base选择（head/index/disk/buffer/absent）、选定字节/模式、未跟踪项是否纳入及所有排除原因；selectedSourceManifest是最终将物化的完整授权文件集合，复用已有源码manifest和ArtifactStore，不新增源码仓库。选择head/index或排除路径时明确exclude-buffer并保留草稿；选择buffer-snapshot才必需selectedArtifactRef/selectedByteHash。被排除的凭据/生成输出不能因为Git已跟踪就复制；删除项明确表示不存在，不能从HEAD补回。worktree基线不声称覆盖未被选入的文件。

SourceInputMaterialization是同一source manifest的逐路径物化元数据；WorktreePlan的materializationManifestRef/Digest固定其完整集合，BuildPlan输入清单继承它，不另建输入账本。representation描述所选输入当前为普通文件、LFS指针或真实payload，materializationState描述能否按所选版本物化。Git blob对象ID、LFS pointer正文摘要和payload的SHA-256不同，不得互代。regular使用not-required；LFS必须记录有效pointer语义及实际/预期大小，只有payloadArtifactRef/payloadDigest与该所选OID/size均验证后才verified-local。

EngineeringEvidenceSubject由服务对规范化字段计算subjectDigest，不信任模型传入摘要。base为该变更实际基线，patchDigest含批准子集、精确输出及依赖，final为实际被审查/测试的完整源码manifest；无变更时使用规范化空patch摘要。methodRef同时固定审查/测试定义、配置和其依赖摘要，不能用同名新版方法替换；每项所需方法分别有requiredSubjectDigest，审查与测试方法不同不能要求两者摘要相同。ReviewEvidence与ValidationEvidence的operationId引用实际执行操作，record请求自身的信封OperationId用于证据登记幂等，两者不混用。证据不可变；是否适用于当前任务是另行查询的current/stale/missing/inconclusive投影，不能改写历史passed结果。

ChangeSet条目按kind校验：create要求源预期不存在及afterArtifactRef；write要求存在的源摘要与afterArtifactRef；delete要求存在的源摘要且无输出；rename要求源摘要、destination、renameMode及目标预期不存在，纯改名不隐式改内容。仅renameMode=case-only允许目标解析为同一文件身份/摘要，不能以此覆盖另一文件。替换已存在的目标或改名并改内容需单独明确方案/预览；路径按平台真实身份去重，Windows大小写变体不能成为两个写者。字节格式字段须与输出artifact严格解码结果一致，不能仅信任模型填值。

本轮新增hunkSelection、specRevisionRef、PendingWorktreeIdentity及Git/规格/清理plan判别字段只属于新合同版本。旧schema消息/Artifact按原字段只读，摘要不重写；没有hunkSelection时仍是原整文件ChangeSet，没有specRevisionRef时不推断历史需求关联。运行前按公共版本协商选择可读/可写版本，新功能若对端schema不支持则CapabilityUnsupported。

| 服务/方法 | 输入 | 输出与写入边界 |
|---|---|---|
| BootstrapService.inspectStartup | 实际包 manifest、配置选定的数据根 | StartupReport；只探测产品自身和已配置依赖，不安装或登录 |
| BootstrapService.repairPreview | componentId、当前 report 摘要 | 精确修复步骤/来源/目标；执行复用已授权 DependencyPlan 或包恢复流程 |
| DocumentService.previewChangeSet | project/worktree/root/source revision、候选 entries | 冻结预览；输出每项字节变化、风险、依赖与批准子集 |
| DocumentService.applyChangeSet | changeSetId、previewHash、selectedEntryIds、approvalId | 持久回执；只执行已冻结批准子集 |
| DocumentService.previewRecovery / recover | changeSetId、逐项观测摘要 / recoveryPlanId、批准绑定 | 新恢复计划/新 OperationId；保留原失败回执 |
| DocumentService.open / save | projectId、worktreeId、rootRevision、path / snapshot（含bufferId/bindingRevision）、文本或编辑操作、格式选择 | 带字节格式与路径绑定的 DocumentSnapshot / 保存回执；保存也受 ChangeSet 协调，旧绑定或deleted不可普通保存 |
| WorkspaceService.previewRebind / applyRebind | projectId、worktreeId、expectedRootRevision、candidateRoot / previewId、hash、批准绑定 | RebindPreview / 新 ProjectRootBinding；不移动工程文件 |
| WorkspaceService.previewWorktree | project/worktree/root/source revision、路径选择、buffer选择、destination | WorktreePlan；物化字节冻结为不可变Artifact，不修改源工作区、index或Git refs |
| WorkspaceService.createWorktree | CommandEnvelope<{ planId, planDigest }> | OperationReceipt<WorktreeBinding>；Host管理Git/物化步骤，验证后才发布可用绑定 |
| DocumentService.previewIntegration | 目的project/worktree/root/source revision、来源worktreeId与基线/最终manifest、selectedEntryIds | 普通ChangeSet预览及预计最终manifest；三方差异/冲突不自动选择，执行仍为applyChangeSet |
| WorkspaceService.prepareEvidenceSubject | taskId、实际project/worktree/root/source revision、base/patch/final摘要、methodRef | EngineeringEvidenceSubject；核对Artifact引用/当前版本后计算subjectDigest，只准备证据对象，不创建执行授权 |
| WorkspaceService.recordEngineeringEvidence | CommandEnvelope<ReviewEvidence或ValidationEvidence的内容> | 追加不可变证据引用；验证operation/执行者/输入与原始证据，不能由自由文本直接登记passed |
| WorkspaceService.checkEngineeringEvidence | taskId、requiredSubjectDigest、evidenceRefs | current/stale/missing/inconclusive及原因；查权威当前版本/方法与实际结果，不仅查Task.completed |
| ProjectSpecService.previewRevision / applyRevision | 工程身份、当前spec revision、需求/设计编辑、影响处理选择 | SpecImpactPlan / 原Artifact引用提交的新ProjectSpecRevision；CAS检查，保留历史修订 |
| ProjectSpecService.previewTaskGeneration | confirmed ProjectSpecRevision、已确认SpecDecisionLink | 引用原TaskService的Task/ValidationPlan草案；需求/设计未确认、needs-input或目标不一致时阻止ready |
| WorkspaceService.previewGitOperation / applyGitOperation | GitTreeSnapshot、GitOperationPlan动作与精确entry/hunk选择 | E01交付stage/unstage/commit/push回执；revert/discard在E01仅只读预览，E02接原ChangeSet后才开放执行。revert回执关联原commit、ChangeSet与新commit；discard返回原ChangeSet回执 |
| WorkspaceService.previewWorktreeCleanup / removeWorktree | 已发布WorktreeBinding，或原creationOperationId（服务从原Journal读取PendingWorktreeIdentity）；当前manifest、活动Task/claim/evidence pin及保存选择 / 原plan digest | 判别target的WorktreeCleanupPlan / OperationReceipt；已发布树按干净/集成规则，incomplete按原创建owned项规则，不要求先发布绑定；不删除分支或仓库 |

所有路径值均按公共真实路径规则处理，不能通过编码/重命名绕过根与排除项检查。不新增把秘密放入环境变量或参数的接口；发行包目录不可被当作可写配置目录，实际数据根须在界面与诊断中可查询。

## 3. 契约、状态与正常执行顺序

### 3.1 首次启动与可恢复诊断

启动顺序为验证自身 manifest/配套组件 → 只读核对机器协调预置与权威身份 → 探测可写数据根与 schema → Host 握手 → 工作区服务就绪 → 显示首屏。报告按实测状态更新，进程已创建不代表 Host 就绪。启动有有界等待与取消/诊断入口，具体超时在P0固定基线，不允许无限遮罩。

正常setup/bootstrap携带产品必需运行闭包和机器协调组件。干净Windows x64标准账户从同一安装流程启动，机器服务缺失时经一次可见UAC授权执行受限预置，再自动回到原账户完成安装；用户无需先安装开发运行时或另开管理员终端。预置流程和受阻分支见发行专项§3及数据生命周期§4.1。无模型、无网络时允许浏览/导入本地工程、打开已有文件与设置。编辑/保存只要求对应本地服务就绪及写入授权；模型相关按钮解释缺配置，构建相关按钮解释缺工具，不能将整个工作台锁在登录页。

数据根不可写、未来 schema、包组件缺失或 Host 握手失败进入 repairRequired。可显示不依赖故障服务的诊断页、导出脱敏诊断和选择经过验证的新数据根；不创建空配置覆盖旧数据，不伪造可浏览状态，不由业务UI/CLI自行提权。用户选择新数据根后再次预检，旧根保持原状。机器预置缺失或失信不能通过换数据根修复；诊断提供返回setup/bootstrap受控安装流程的入口，由安装器预览机器范围并在用户明确同意后调用受限辅助进程。

缺组件的恢复来源受公共发布签名/版本校验约束；禁止默默使用系统任意 .NET/Node/Pi 代替包内版本。网络不可用时提供本地恢复包入口并保持明确受阻，不能把一次依赖下载失败显示为用户模型认证失败。

### 3.2 ChangeSet 的批准子集、屏障与恢复

预览保存候选全集，但选中项、依赖关系及其摘要独立冻结。只批准部分文件后不得自动写未选项；若选中项依赖未选项才能成立，显示依赖并要求重新选取/重新预览，不能擅自扩大批准。取消全部选择没有文件副作用。

应用前取得项目写入协调权，验证 root/source revision、每项磁盘身份/字节摘要、源及目标完整expectedDocuments集合和bindingTransitions；任何冲突在开始写入前拒绝。rename/delete遇dirty文档仍先按公共§11.1保存后重预览/比较/另存，不能借路径操作绕过；用户普通保存按其明确提交的snapshot和文本核验，不因此要求先执行另一轮保存。DocumentService将受影响文档的编辑、打开/关闭、保存与绑定迁移排序，最终核对与持久提交之间不能插入新绑定或文本变更；等待期间的用户输入保留为草稿，不丢弃或沿旧路径落盘。暂存所需输出字节、原始字节恢复材料、文档绑定迁移与操作清单，确认可读/可写和空间后记录 staged；备份/日志不能成为根外任意写入通道。

副作用前按 OperationJournal 持久化执行意图及批准消费。平台新构建、实时工程扫描和 Agent 文件读取在受影响范围等待；已有不可变快照仍可只读访问并标版本。已运行的构建/索引若直接读该工程目录，须先完成或确认取消排空，不能在其读取中间改文件。

apply逐项核对后写入，每项记录 beforeHash、intendedAfterHash与回执；计划输出摘要不代表已经观察到的结果。pending仅表示该项可证明尚未派发/修改。逐项执行意图在动作前持久化，此时记unknown；实际写入并核对结果、持久化回执后才变applied。替换成功但回执落盘前崩溃仍为unknown，不能因文件列表顺序或整体interrupted把它填为pending。单文件可使用同卷暂存/替换；跨文件并不具备文件系统原子事务。entry提供hunkSelection时，selectedEntryIds仍限定可修改文件集合，hunk ID集合只收窄该entry的最终字节。preview/apply共同核验hunk manifest、原字节摘要、编码与活动buffer；服务器将所选块按冻结顺序组合成完整afterArtifactRef后走原文件替换/字节恢复流程。块重叠、依赖自相矛盾、上下文不匹配、同一文件同时要求整文件与块级选择，或源版本变化均拒绝并保留草稿，不按行号向新内容重贴。恢复继续复用原ChangeSet逐项回执和绑定提交。rename记录源与目标，预期不存在的目标不可覆盖；Windows仅大小写改名若需中间名，中间路径和恢复动作也必须进入日志。

全部选中项验证成功后，在原ChangeSet的一次持久提交中保存applied、实际bindingTransitions/bindingCommit并推进sourceRevision，再发布文档/工程事件及释放协调权；不能先发改名成功再异步保存绑定。rename后原标签页取得同bufferId的新路径/bindingRevision并可继续编辑保存，delete后保留脱离磁盘的草稿与最后位置；仅大小写改名更新显示/保存路径且不分裂身份。普通save必须核对当前绑定，旧snapshot返回DocumentBindingStale，deleted返回DocumentDeleted；两者零写入且保留输入文本，不沿旧路径写回或隐式重建。用户明确另存时冻结草稿字节为新create/write预览，核对目标磁盘及活动文档，成功后返回目标的DocumentSnapshot；原脱离草稿保留至用户明确关闭，另存失败不丢文本。平台消费者此后才能用新版本启动；外部进程仍可能在任意阶段改文件，文件身份/hash再检查与构建来源变化规则继续有效。屏障不能被描述为操作系统沙箱或外部写锁。

已知部分项写入后失败进入 partial；崩溃后未核实结果进入 interrupted，保留受影响资源待核对。界面列出已应用/未应用/未知/冲突，不能显示“应用失败，所以没有修改”。对这些资源的新修改/构建暂缓，旧不可变证据仍可查看。

恢复先核对root/文件身份、实际字节、源/目标/中间路径及两端活动文档/绑定revision，将实际结果写入独立verification。null只表示已确认不存在；无法读取/未核对为verification缺失并保持unknown，不能用null或计划摘要填充。当前字节与计划输出一致时可认定该项结果已存在并转applied，但不推断具体由哪个进程写成；与用户后续内容不一致时转conflict，三方比较/另存，不自动用旧备份覆盖。已记录派发意图而当前恰好等于原文不能证明从未执行，不回写pending；需明确恢复决定处理，原unknown历史保留。

磁盘rename/delete已完成、绑定提交前崩溃时，原Journal仍保留迁移意图，恢复期间受影响文档不可沿旧绑定保存。核实实际路径结果后，恢复提交一次对应的绑定迁移；只补持久状态，不重新执行已确认的文件动作。若bindingCommit已持久但事件未送达，重启/重连从权威快照恢复，不再次递增bindingRevision。条件回退或keptPartial的恢复预览分别冻结与最终磁盘清单一致的绑定结果，不能一律套原rename目标；原绑定之后出现的编辑/新文档先保存草稿并比较，未解决前不迁移、不解屏障。恢复不会因同路径出现新文件而将deleted草稿自动绑定给它。

恢复使用新 OperationId并关联原 ChangeSet，执行前核对原授权是否仍覆盖及当前权限。继续只限原批准子集；改变内容/范围须新预览。条件回退同样校验当前摘要；全部确认恢复后才标 rolledBack。用户选择保留当前内容时先冻结核对清单及新恢复决定，对应项转retained，表示该版本已被显式接受，不表示原补丁成功或已回滚；dirty草稿仍按原规则保存/比较，不能因保留磁盘结果而丢弃。所有状态转换追加历史，不覆盖先前unknown/conflict证据。

继续全部成功为applied并记录continued；完整条件回退为rolledBack。明确保留已核实部分结果仍保持partial，并记录keptPartial及新sourceRevision；未执行但决定保留原文的选中项也记录retained。恢复提交必须再次核对所有批准项的实际状态、权限、root及两端文档/绑定revision，与verification清单一致且不存在unknown或未解决conflict；一次持久提交写resolution/最终清单/sourceRevision及实际绑定结果/bindingCommit，再解除屏障。失败或提交前又有外部修改则重预览，不能依靠keptPartial标签解锁。随后新构建/审查使用该最终版本，功能通过与否独立记录；不要求先运行被屏障阻止的构建才解除恢复屏障，也不将原未完成ChangeSet标成功。

应用前取消可返回 cancelled；开始写入后取消是停止后续步骤并核对已做修改，可能产生 partial/interrupted。OperationReceipt 的取消成功仅说明停止已确认，不得被解释为所有文件自动复原；领域状态与逐项回执始终可查询。

### 3.3 编码、中文与字节保真

v1明确支持 UTF-8、UTF-8 BOM、UTF-16 LE/BE（含匹配BOM）、GBK。按BOM、明确工程配置、严格UTF-8校验和用户选择识别；无可靠依据且存在多种解释时要求选择并预览中文样本，不靠启发式置信度自动保存。GBK码页语义和codec版本固定，跨平台适配需逐样本验证。

不能严格解码的文件保持原始字节只读并显示诊断，可选择其他支持编码或显式转换；禁止用替换字符解码后覆盖。二进制内容不送入文本保存接口。BOM必须与编码一致，UTF-16字节序不可只改标签而不转码。

未修改保存必须不写文件，原始字节、BOM、换行和末尾换行保持完全一致。编辑保存默认保留原编码、BOM和现存各行换行；混合换行不能被编辑器默认行为整文件规范化。新插入行使用明确的文档/工程换行设置，未触碰区域的原字节不变。

需要精确保留时由编辑操作与原始字节映射生成结果；不能只解码全文再默认UTF-8重编码。无法可靠定位的修改必须给出完整转换预览。无Unicode正规化、自动修尾空白、自动补末尾换行等隐式改写；格式化是单独可预览的版本化修改。

写入不可由当前编码表示的新字符时返回 EncodingUnrepresentable，保留用户缓冲区，提供修改文本或转换为UTF-8等明确选择。转换预览列旧/新编码、BOM、换行及受影响字节范围，批准绑定最终输出摘要；选择“取消”保持磁盘与草稿。

Agent patch、LSP重命名/格式化、GUI保存和CLI写入共用这些规则。模型得到明确解码文本及文件格式信息，模型返回的文本不自动决定落盘编码；路径中文独立于文件编码处理，不能用GBK编码命令参数路径。

### 3.4 工程根丢失与重新关联

打开工程时核对 root 与 realPathIdentity。路径不存在标 missing；原位置变成另一个目录标 identityMismatch。两者保留 ProjectId、会话、目标和历史证据，阻止沿旧路径执行；不删除项目记录或在同一路径创建空工程。

用户选择候选目录后生成 RebindPreview：新真实路径身份、工程配置/已知文件/版本库线索、变化摘要、历史引用和缓存影响。复制到新卷会改变物理身份，因此匹配线索只辅助用户核对，不能充当“绝对是同一工程”的证明；同名或相同Git remote不足以自动确认。

有活动构建、文件写入、终端或运行工具依赖旧根时返回 ProjectBusy并列出操作；先完成或确认停止排空。硬件动作不因换目录被取消或重新绑定，依赖旧工程的未知执行状态必须先核对，不能在新路径恢复旧批准。

apply前重新核对候选身份/预览摘要及旧 rootRevision，在单一持久提交中替换绑定并增加 rootRevision/项目revision。projectId保持；旧历史保留原根版本，活动预览/写入批准、绝对路径工具环境、编译缓存、语言服务与索引按依赖失效重建。现有不可变产物仍可查看，引用缺失明确显示，不重写成新文件的来源。

重新关联后检查新根内目标配置、工具链路径、排除规则及权限，不能把旧根的文件写授权无限移植到任意新目录。候选核对失败或取消保持原绑定；崩溃后从唯一绑定记录和日志恢复，不出现一半服务用旧根、一半用新根。外部再次改名时重新进入 missing/identityMismatch。

dirty草稿保留原rootRevision/磁盘基线及原文，重新关联不隐式保存、丢弃或对新目录重放。新根同相对路径打开后进行三方比较，选择合并/另存才形成新DocumentSnapshot；旧根不存在时仍能导出草稿及查看历史引用。所有服务的新操作均核对权威rootRevision，缓存尚未刷新只能等待或拒绝，不能沿旧根执行。

### 3.5 从当前工程创建独立工作树

预览明确显示HEAD、暂存区、工作区磁盘三者的差异与未跟踪文件，不把“当前工程”默认解释为干净HEAD。用户选择当前磁盘、已选暂存版本或明确HEAD基线；按路径冻结最终集合，混合选择也须可查看。相关dirty buffer必须选择先保存后重新预览、明确磁盘版本，或冻结buffer快照仅物化到新树。buffer快照按§3.3保留/明确转换编码，原草稿和磁盘不被隐式保存或丢弃。未跟踪文件逐项选择；被排除文件和理由留在selectionManifest，不能把秘密/输出目录整树打包。

预览在DocumentService协调范围内读取并冻结字节，绑定HEAD/index语义清单、源根/目录身份和buffer revision。变化/读取不完整导致SourceChanged或InputUnproven，不能以一次git status输出当完整快照。目标需为规范化且不存在的目录，不能位于源根、Git管理目录或其他活动工程/输出目录内部；已存在目标不覆盖。非Git/未生成HEAD、未解决index冲突、未验证submodule/gitlink/sparse组合返回明确CapabilityUnsupported或WorktreeBaselineConflict，不初始化仓库、创建提交或假造完整基线；其余工程浏览/手动修复仍可继续。

create经HostAuthority按gitCommonDirIdentity申请平台公共排他资源：同仓库的工作树元数据/refs变更共用该占用，不能按不同路径各拿独立锁；锁等待可取消。沿用Git自身锁并处理外部Git争用，平台锁不能阻止用户命令，绝不删除外部index.lock来“恢复”。源GitDir、commonDir、HEAD/index、根/权限和buffer版本在派发前重核；预览后发生改变返回PreviewStale。CommonDir虽通常位于源根外，只授权本计划管理的Git工作树元数据，不扩张任意根外文件写权限。

按冻结HEAD建立独立detached工作树，使用不执行项目hooks/过滤器的已验证Git适配路径，再从selectedSourceManifest物化批准字节；不使用会隐式执行未知smudge/filter/submodule脚本的普通整树checkout。若所用Git版本不能做到该边界，相关能力受阻，不能降低为任意shell。保留新树Git基准用于查看差异，但不把源暂存状态变成提交；禁止隐式stash、reset、clean、commit、branch切换或推送。原根文件、index与refs保持不变；新树获得独立worktreeId、gitDir身份、root/source revision和baselineManifest，后续变更也不能覆盖原根绑定。

LFS文件不能把pointer文本当已恢复的固件资源。预览以所选版本的`.gitattributes`及已核对的有效属性来源识别filter=lfs，冻结attributesDigest；对有效LFS pointer解析version/OID/size并保留其字节摘要。属性来源不明、指针损坏、不支持的extension或自定义过滤器返回LfsPointerInvalid/CapabilityUnsupported；不能执行过滤器以猜内容。普通文本恰好类似pointer也先结合属性/来源诊断，不能仅凭扩展名转换文件。HEAD/index选择必须恢复该pointer指向的精确OID及size；使用本地工作区已有payload、已授权本地LFS对象缓存或用户指定的本地文件时，先按真实路径授权读取、校验、封存，再从Artifact物化，不要求联网或安装全局git-lfs。

用户显式选择dirty磁盘payload时，冻结实际字节和新SHA-256/size，pointerOrigin=selected-content并保留baselinePointerDigest用于展示与HEAD/index差异；这是新的源码选择，不能声称仍匹配旧Git pointer，也不改源index/refs。校验期间变化为SourceChanged。缺对象可停留在pointer-only/missing的只读预览与诊断，不发布具备完整执行基线的工作树；若用户排除该文件则重新冻结选择并明确不覆盖它。不得自动fetch/pull LFS、联网hydrate或运行smudge/filter；需要获取的对象走独立已授权依赖计划，完成后重新预览原工作树。

构建适配器继承materialization元数据并检查实际消费文件。需要payload的LFS路径若仍是pointer-only/missing/mismatch，返回LfsPayloadUnavailable/LfsPayloadMismatch，在configure/资源打包前受阻；不因退出码0、ELF格式正常或pointer文件hash稳定而给出已认证输入。动态脚本未能证明是否消费未物化项时，inputValidity=unknown/inputProof=unproven且automaticUseEligible=false，不能猜“没有用到”。显式只读查看pointer仍可进行；确实以pointer文本为输入的专门工具必须有声明为pointer输入的能力和冻结计划，不能借此自动放行普通固件资源。所有必需payload已在本地验证封存后，仍按原AP04.07保护实际消费输入，可正常认证，不将LFS工程永久降级。

创建/物化/核验均有子步骤和OperationJournal回执。首次副作用前在原创建Journal持久化PendingWorktreeIdentity，绑定creationOperationId、原plan及expectedAbsent目标；每阶段追加实际checkout/gitDir身份、Git登记事实和已证明由该操作创建的逐项身份/字节manifest，absent只表示经核实不存在，未能核实保持unknown，不以计划输出充当实际owned清单。只在最终文件清单/模式、Git归属、目录身份和物化完整性核对后发布available绑定；Agent不得在partial或unknown新树启动。物化过程源工程可以继续编辑，但只消费已经冻结的Artifact，成功结果仍标明原快照基线。崩溃/取消/权限失败保留拥有的目录、Git记录与原操作证据，先查询原操作再核对；不得重跑创建或递归删已有路径。未发布绑定也能以creationOperationId进入§3.12的incomplete清理预览，沿原Journal核对，不新增pending存储或清理账本；有后续编辑、unknown身份/结果、活动claim或RetentionPin时阻止清理。

### 3.6 多Agent集成、审查与验证证据

每个子任务的审查/测试都绑定EngineeringEvidenceSubject。检查点存该subject及ReviewEvidence/ValidationEvidence引用；交接用引用定位实际版本，不能凭“已审查”文字或上游completed直接放行。S10的依赖条件包含requiredSubjectDigest及所需审查/测试种类、通过结果和方法版本；派发下游及宣布当前任务验收完成前重新调用checkEngineeringEvidence。迟到的旧回执只补充其历史版本，不将当前版本标通过。

从两个工作树汇入结果时，previewIntegration固定各自基线、源最终清单与目的当前清单，生成同一个ChangeSet及预计结果。文本冲突交给显式三方比较；无文本冲突也只证明文件可合成，不证明API/构建/业务兼容。执行继续使用§3.2的批准子集、屏障与逐项回执，既不直接git merge/cherry-pick绕过文档服务，也不自动提交。完整应用或明确keptPartial后持久实际最终manifest/sourceRevision，原集成方案改变时生成新patchDigest。

实际集成版本与被审查版本不同，或任一base/patch/final/worktree/root/source/method身份不匹配，旧证据适用性为stale；保留原结果但清除“当前版本已通过”的投影，所需review/validation转回待运行/受阻。即使两个分支各自通过、修改互不覆盖，也必须按最终合成版本执行需求声明的集成验证；不能串接两份独立通过报告充当组合通过。方法升级、冲突解决、用户后续修改、条件撤回和keptPartial同样生成新subject。完全相同字节的既有Artifact可复用存储，但不能静默复用另一subject的验收结论。

构建/测试先准备subject和冻结输入，结果提交时校验BuildResult.sourceDigest及其关联BuildPlan.inputSnapshot.sourceManifestId指向的源摘要等于finalSourceManifestDigest，并核对所用runner/environment/method；inputManifestDigest另外记录包含生成输入/依赖的完整构建消费清单，不能把两种摘要混同。BuildPlan按本文补充worktreeId并随计划冻结，不能在执行时根据projectId临时选择目录。输入未认证或产生缺失证据时为insufficient-evidence，不能伪造ValidationEvidence.passed。仅构建成功不能满足要求运行测试的method，测试未发现/全skip不能算通过。目标、配置与依赖既纳入源码/构建manifest，也由验证方法固定；环境/运行产物变化需新验证。纯源码审查可不含buildResultRef；需要编译/设备的验证必须包含真实产物和相应OperationId/设备证据。审查/验证登记权限属于对应执行服务，模型声明完成不能自行写权威passed。

证据过期不撤销已发生的文件或硬件效果，也不让已完成操作变回未执行。恢复检查点仅恢复任务位置、候选和历史引用；撤回源码通过新的条件ChangeSet。板上仍可能运行旧/候选固件，串口输出/电源状态及用量仍按权威设备/操作记录显示；需要恢复硬件时新建具名操作并独立预览/核验，不能因代码回退重烧或恢复旧授权。

### 3.7 独立审查的执行来源与检视范围

自动开发收尾中的独立review由原TaskRunTree登记独立run，身份、模型与所见内容均有服务事实。多个模型给出相同答案不能代替这些事实；同一底层模型是否产生独立错误不可由不同run证明。新ReviewEvidence的executionProvenanceRef指向下列不可变Artifact，字段由Task/Context/文件读取服务记录，模型不能自填“已阅读”。

```typescript
interface ReviewExecutionProvenance {
  id: string; digest: string;
  reviewerRunId: string;
  authorRunIds: string[];
  modelBindingRef: { id: string; digest: string };
  contextSnapshotRef: { id: string; digest: string };
  requiredReadSetRef: { id: string; digest: string };
  observedReadSetRef: { id: string; digest: string };
  toolTraceRef: { id: string; digest: string };
  derivedEvidenceRefs: Array<{ id: string; digest: string }>;
}
```

requiredReadSet来自冻结审查方法：至少覆盖本次准确Diff、受影响源码和该方法要求的接口/测试范围，记录path/内容hash/所需range；观察集合由实际ContextSnapshot中的已发送源码及File/Document工具成功返回的字节范围生成。只有文件名、目录list、摘要说明或被截断且未覆盖所需range的返回不算读到源码；必要文件无权限/缺失时review为incomplete，不能扩大访问权或声称完整审查。阅读只证明资料已交给审查执行者，不证明模型理解正确，最终结论保留方法/范围限制。

`recordEngineeringEvidence`核对reviewerRunId属于本次树内登记审查、实际Operation与Context/model绑定一致，且不属于该subject变更的authorRunIds；不能让开发者把同一run切成review角色后算独立审查。required/observed集合的内容身份必须来自该EngineeringEvidenceSubject；另一个版本即使路径相同也不满足。开发总结和前次review作为有来源的补充材料，不能代替必读集合，不能在模型消息中伪装成系统结论。record/check仍为§2既有方法，不新建审查账本或许可服务。

derivedEvidenceRefs保留引用的其他review/报告/来源血缘。两个review复述同一作者总结或同一模型输出，不能统计为两个独立事实来源；只换reviewer名称/提示词/模型品牌不改变证据血缘。默认不做多数票、平均置信或“2比1通过”的放行：每项必需review方法各有完整结果，未解决的阻断finding仍阻止完成，冲突回到具体源码/运行反例或明确人工处理。模型judge可帮助定位争议，结果标model-assessed，不覆盖实际ValidationEvidence或原失败。review.passed仅表示该方法与范围内未留下阻断发现，不能替代编译、测试、实板或全工程无缺陷的证明。

同一模型可承担不同run，模型配置/费用/授权照常冻结，报告说明未证明统计独立；不同账号或更贵模型不自动增加可信等级。独立reviewer缺配置/预算/可用执行槽时任务保留“审查未完成”，不可用作者自审冒充通过，也不无限占住父槽等待。历史ReviewEvidence缺executionProvenanceRef按原schema只读，不改hash；新增schema版本强制该字段，旧证据不能满足新任务要求的独立审查方法。人工审查沿明确登记的人工方法和签署身份留证，不伪造agent run/read trace；本自动方法不以一条手工“通过”替换。

| 反例/故障 | 准入与证据结果 |
|---|---|
| 同一作者run换review标签或伪造reviewerRef | record拒绝独立review证据，实际任务仍缺review；原输出可作自检材料 |
| 两个新reviewer仅引用作者总结，没取得准确Diff/必读范围 | incomplete，不能登记passed或按票数放行；保留两次实际费用与结果 |
| reviewer读取正确路径的旧版本、截断遗漏关键段或来源撤权 | stale/incomplete及具体缺项；重新准备合法范围，不混版本或自动放大读取权限 |
| reviewer发现缺陷、另一reviewer否认但没有反例证据 | finding保持未决，派明确验证/复现或人工处理，不以多数意见清除 |
| 原始失败测试存在，而review返回“通过” | ValidationEvidence仍失败，Task不完成；按§3.8与模式专项的有限修复流程处理 |
| review响应丢失或取消 | 按原Operation查询，缺完成结果保持incomplete/原取消事实；不静默再跑模型或重复登记 |

S10/E02在既有run-tree/evidence用例加入作者自审、两个run同源背书、范围未读/截断、旧subject、分歧与取消恢复；实际只读review结合文件读取计数/Context摘要验证，不能只断言模型回答含“已阅读”。正例为独立run取得冻结Diff和必要源码，问题绑定具体位置/触发/证据；基础例为无问题但范围有限的真实审查；错误做法是将多个summary的同意当客观测试通过。

### 3.8 冻结验证要求与失败证据保护

开发任务的ValidationPlan是原Task验收配置的不可变Artifact；只引用既有Build/Test执行计划、命令注册、Review方法、权限和预算，不创建新的测试服务或命令通道。它在第一次实际写入前冻结目标及必需断言；后续修复改变subject时重新准备相应执行计划和证据，不改变验收目标使失败消失。此前工程没有可用测试时明确缺项，可在已授权范围编写测试，但不能将“刚好通过的新测试”作为原任务已验证的唯一依据。

```typescript
interface ValidationPlan {
  id: string; digest: string; taskId: string;
  specRevisionRef?: { id: string; digest: string };
  acceptanceContractRef: { id: string; digest: string };
  requirements: Array<{
    id: string; specRequirementIds?: string[];
    kind: "static" | "build" | "test" | "review";
    methodRef: { id: string; version: string; digest: string };
    requiredAssertionsRef: { id: string; digest: string };
    inputSelectionRef: { id: string; digest: string };
    required: boolean;
  }>;
  reviewPolicyRef: { id: string; digest: string };
  testIntegrityRef: { id: string; digest: string };
  regressionPolicyRef: { id: string; digest: string };
  grantScopeRefs: Array<{ id: string; digest: string }>;
  budgetRef: { id: string; digest: string };
}
```

requirements.id唯一且至少包含当前任务实际要求的验证及独立review；存在specRevisionRef时，每个specRequirementIds均须解析到该不可变版本中状态为confirmed的条目。需求变更只通过Task/ValidationPlan原预览产生新版本并使受影响旧证据stale；不得写回已发生测试结果或把历史断言调整成passed。method固定执行器/参数或纯静态检查方法，requiredAssertions固定必须发现/执行的用例与结果条件，inputSelection固定数据/目标/配置。任务不涉及某一类型可在冻结计划中明确不适用及理由，不能运行失败后才删该类型或标不适用。reviewPolicy引用§3.7的执行独立性与范围要求；testIntegrity记录原测试/fixture/门禁定义的hash、受保护断言/基线及允许新增范围；regressionPolicy固定修复影响如何映射待重跑项与最终全量必需项。硬件/SystemValidationPlan/PerformancePlan仍由各自专项拥有，ValidationPlan仅引用对应方法/证据要求，不用本地test标签获得设备权限。

准备当前迭代时，WorkspaceService对每个requirement调用prepareEvidenceSubject，记录requirementId→requiredSubjectDigest及执行计划引用。method不同的subject摘要分别核对；所有项指向相同实际finalSourceManifest。checkEngineeringEvidence逐项验证来源、发现数/执行数、必需断言、失败/跳过和当前适用性，全部必需项满足才允许Task完成。新增或修改源码使旧证据stale；确定影响分析可选择先重跑相关项，不能在新subject上把未重跑的旧passed伪成current；最终仍完成计划要求的全部当前证据。

任何失败先封存原命令/方法、源码/环境、输入、退出码、用例计数、原始日志及失败指纹到原Artifact/Journal。测试/fixture/断言/skip过滤器/门禁代码的修改必须单独列出前后Diff与理由；改变预期/删除断言/增加skip/缩小发现范围不得自动解除原失败。确因需求变更或测试本身错误需要调整，走Task原变更预览，引用原失败与更正依据，生成新acceptanceContract/ValidationPlan并由对应授权/独立审查核对，旧失败不删除，不计作旧标准下修复成功。允许增加能复现问题的回归用例，但新增用例不替代既有必需项。

S10串起[模式专项§7](2026-12-05-agent-modes.md)的自动验证/审查/排障，E02提供精确subject/ChangeSet证据，E03及测试包提供实际执行。只有需要这些服务的分支等待其交付，F09只读/提案和离线规格校验不反向依赖完整闭环。结果中的“全部测试通过”“已实板验证”等关键事实同时使用[提示词专项§12](2026-12-05-chipdeck-prompt-system.md)的ResultClaim检查，引用存在而类型/subject不匹配不能形成可信结论。

必要用例：正常缺陷→原失败→最小修复→新subject相关回归→全必需项通过→独立review；反例为删唯一失败断言、全skip仍退出0、改fixture造通过、拿旧subject passed、review共识抵消失败；取消/缺工具链/预算耗尽/unknown均留原证据和未完成项。复现运行、测试、review及修复成本都进入原父预算，不能用“收尾”隐藏额外调用。

### 3.9 工程规格到任务与验收的版本链

ProjectSpecService是WorkspaceService内部子接口，沿用原ArtifactStore、DocumentService、OperationJournal与TaskService的写入归属。用户选择工程规格工作流后，ProjectSpecService以ArtifactStore保存需求集、设计稿/决策和Task映射的不可变revision。requirementSet、design和taskMap各有独立摘要；revision绑定project/worktree/rootRevision与父revision。SpecRequirement每条有稳定ID，并关联现有AcceptanceContract/ValidationPlan中的目标、方法与判据。硬件证据层级、刺激及观测仍由领域ValidationPlan/SystemValidationPlan负责。缺阈值、单位、对象或来源的条目为needs-input，不生成可执行Task。

TaskService仍是Task/TaskRun唯一写者。previewTaskGeneration只创建带draftTaskId的TaskMap草案，逐项链接requirementId、已确认decisionId和ValidationPlan候选；不会创建TaskRun或可执行授权。S10 consumer交接后用户再选择草案，沿原TaskService预览创建实际Task并以新TaskMap revision记录taskId。ValidationPlan可选specRevisionRef，验证项可列specRequirementIds；没有该属性的既有Task/plan历史仍按旧schema解释，不从自由文本补造历史引用。E02的规格编辑/CAS/影响草案不等待S10整包，E20仅在所需Task consumer就绪后做实际任务/运行联调。用户明确选择简化规格模板时只覆盖本次小改范围。用户可明确选择项目内 `docs/specs/<specId>/requirements.md`、`design.md`、`tasks.md` 和不含秘密的 `spec-manifest.json` 作为文档视图；实际目录是计划输入，不要求该固定拼写。manifest绑定specId/revision、三个文档Artifact摘要及TaskMap draft/实际Task引用。保存/改名/导出仍由DocumentService ChangeSet生成工程字节和原回执，计划模式只产生Artifact提案，不隐式获得项目写权限。

外部手改需求、设计或任务映射后，服务仅在工程已授权扫描或用户preview时按绑定根、路径、字节摘要检测变化，不执行其中脚本/frontmatter。用户选择建立revision后生成SpecImpactPlan，逐条引用变化的requirement、依赖的design decision、已完成/未完成Task、ValidationPlan和旧证据。未受影响Task保留原身份；受影响Task由TaskService原变更预览更新、拆分或标superseded，旧Evidence只标stale保留历史，不静默改阈值、删验收或自动覆盖Project文件。DocumentService/ChangeSet负责规格文件写入与CAS。dirty buffer、合并冲突、根/源revision变化或预览后字节变化均返回PreviewStale/blocked；用户确认需求revision后，再批准相应Task/ValidationPlan变更。

例如200ms通信需求改为100ms，旧Task/测试仍引用D2并显示受影响；改版生成D3，旧证据转stale。AP03.01/.02/AP16.01须验证没有引用被悄悄改写，用户可以保留设备驱动Task并只重做时序ValidationPlan。零确认、缺判据或来源撤权的需求，任务生成和current/passed证据登记均拒绝。

### 3.10 Git暂存、提交、撤销与推送

Git状态分离展示HEAD、index、工作区、未跟踪文件和dirty buffer。stage/unstage只修改GitOperationPlan明确选择的路径/hunks，不触及其它用户已暂存、未暂存、未跟踪文件及buffer。apply重核repo/commonDir/worktree身份及HEAD/index/source摘要。路径层级冲突或所选hunk无法安全映射index时拒绝/重新预览，不扩大为整文件。工程内容的真实修改仍走ChangeSet；Git动作只改变所选index/ref。

commit预览绑定当前HEAD、完整拟提交tree manifest、精确index子集和用户提供的提交消息Artifact；显示实际文件/块、敏感文件核对与父commit。HEAD/index变化返回PreviewStale。提交以Git实际commit/tree OID回执为准，ACK未知时按原OperationId查询commit/HEAD。已配置hook必须显示真实路径/digest及所需权限；未获当前grant不得运行，未经用户明确批准hook不得声称验证通过。hook拒绝或失败保留原计划和状态，不跳过后重报成功。

撤销未提交修改用逐项选择原始artifact/commit版本的普通ChangeSet，不运行git checkout/reset/clean覆盖内容。撤销commit生成引用原commit的新revert ChangeSet及新提交；已推送历史也只能追加revert commit，禁止reset/rebase/force push或删除用户提交。切换worktree/分支时保护dirty buffer与index；目标branch已由另一worktree checkout时拒绝并说明。

E01交付Git状态、stage/unstage/commit/push及revert/discard只读候选预览；候选只计算冻结Git快照与预计字节差异，不创建ChangeSet，E01通过与E02启动不等待撤销执行。E02在原ChangeSet执行/恢复就绪后接通discard和revert：discard候选转普通ChangeSet，revert执行计划必须补齐changeSetRef并固定原commit/tree、ChangeSet预览与预计最终manifest，重新预览批准后由原Journal记录ChangeSet及新commit子操作关联。只有完整应用且实际manifest与批准结果一致后，才沿E01既有commit适配重新核对HEAD/index、冻结精确revert tree并追加原预览已批准的新提交；无关用户index不进入该提交。partial、keptPartial、冲突或源码/HEAD/index变化不自动提交，必须恢复或重预览。文件已改而commit失败分别显示真实状态；ACK未知查询原记录中的子操作，不重做ChangeSet或再造commit。未交接E02执行能力时返回CapabilityUnsupported并保留提案，不注册可执行撤销handler。

push是单独GitOperationPlan，显示并冻结repo、经核验的remote名称/URL摘要、branch、预期远端commit和本地commit集合，由用户批准精确目标。apply再次核对远端ref、当前branch及网络/Egress权限。force push、隐式改remote URL和自动创建PR不属于该合同；non-fast-forward须重做集成预览。连接后ACK未知时查询原OperationId及远端ref，禁止换ID重发。凭据只经受管系统Git credential helper读取，不放argv、URL或普通日志。此为当前配置remote的人工批准Git动作，不构成PR/API接入。

E01/E02作为工程能力贡献，在P3对应入口就绪时接入F11既有CommandRegistry，不提前扩建F11 foundation命令服务或平行命令路由。GUI与CLI共用WorkspaceService计划/回执；缺CommandRegistry消费者时先完成服务契约与行为用例，不能创建空handler。

### 3.11 同文件修改块的安全组合

ChangeSetEntry的hunkSelection引用从冻结expectedByteHash与afterArtifactRef生成的差异manifest。每个hunk ID绑定路径、base digest、固定diff parserRef版本、旧/新范围及上下文字节摘要；选择集合、块依赖与重叠关系进入previewHash/批准。apply前核对原字节、DocumentByteFormat、buffer revision与源subject，再将所选块按冻结顺序组合成新的完整afterArtifactRef和composedAfterByteHash。selectedEntryIds仍是文件授权上限，selectedHunkIds只收窄对应entry输出，不能扩到未选文件。整文件选择与hunk选择互斥。

二进制、编码不可唯一解码、上下文缺失、块重叠或依赖不能自洽时返回HunkCompositionConflict，要求文件级选择或新的候选；不能按行号把旧块重贴到变化源码。拒绝/取消保留原稿与dirty buffer。成功后整体文件仍走同一ChangeSet逐项原子替换、expectedDocuments、bindingCommit和恢复规则，但生成新patchDigest/EngineeringEvidenceSubject；原整文件候选的验证证据不继承。AP03.02/.03/.05及AP03.06核验错块、重叠、源变化、GBK/BOM/混合换行、合法块部分接受与新subject验证；选择成功不等于组合后语义通过，编译/测试仍按原ValidationPlan执行。

### 3.12 工作树清理与恢复

removeWorktree前生成带published/incomplete判别target的WorktreeCleanupPlan，冻结真实gitCommonDir/gitDir、当前manifest、已有创建基线/集成final manifest及所有Task/Job/claim、dirty buffer、未跟踪文件和Evidence/RetentionPin。published必须含完整创建基线；incomplete用原creationOperationId及pending revision/digest，不能要求已发布worktreeId或完整基线。活动/unknown claim、仍可派发的原创建操作、dirty buffer、用户修改未集成、unknown文件身份或未结RetentionPin均阻止apply。清理只能移除本产品登记且物理身份匹配的worktree checkout与gitDir登记；branch、共同仓库对象、源工程和历史证据保留。

只可直接移除与已集成final manifest完全一致的干净工作树。用户明确保留仍需退出的改动时，先按S13容量和Artifact retention规则封存精确manifest并迁移Task/Evidence引用，提交新计划引用可验证的preservationArtifactRef；S13未交接或无法核验迁移时仅阻带改动保留分支，干净已集成树清理可独立完成。清理不提供递归删未知/dirty目录选项。

前段已集成规则用于published树。incomplete只处理未发布创建的残留：先在原协调域关闭该creationOperationId后续创建/物化准入，确认其执行与unknown效果已核对收尾，再从原Journal冻结known owned partial项及Git登记。实际目录/文件须逐项匹配原操作已证明的身份和字节，仅Git登记残留时须确认checkout不存在并核对原gitDir身份；未创建的项不补造。该分支不要求曾集成，不把Git眼中的dirty当作删除授权，也不接收已发布dirty树。后续用户编辑、新文件、替换目录、缺ownership证据或登记unknown均WorktreeCleanupBlocked/RecoveryRequired，保留现场并先人工处理；不可借incomplete绕过普通dirty树的保留/封存规则。

removeWorktree使用原OperationJournal逐阶段记录关闭新Task/创建准入、排空专属Host/Job、核对Git登记、移除owned项、结算Git registration与提交root tombstone（incomplete则结算原pending创建身份，不发布可用绑定）。清理有自己的OperationId并固定原creationOperationId；重启先查同一清理OperationId，不重跑创建。使用经验证的非force Git登记移除路径；若普通git worktree remove因部分物化拒绝，只能按已核对逐项owned清单删除后，再精确结算原gitDir登记，适配器不能证明此边界则CapabilityUnsupported并保留现场，不改用force或全库prune。断电后按同OperationId核对Git实际登记和物理目录：登记残留按冻结身份结算，登记已清但目录仍在仅在目录身份及剩余项清单完全匹配时续办；替换目录/共同目录无法核验返回RecoveryRequired并保留现场。重开UI读取原回执显示removed/partial/unknown，不能新ID重发递归删除。

## 4. 校验与稳定错误矩阵

| 条件 | 错误/状态 | 必须行为 |
|---|---|---|
| 包组件缺失、版本或握手不兼容 | RuntimeUnavailable / RuntimeIncompatible | repairRequired；可诊断，不用全局运行时冒充 |
| 数据根无权限、损坏或未来schema | DataRootUnavailable / StateCorrupt | 保留原数据；提供定位/选根/恢复入口 |
| 无模型/离线/缺编译器 | CapabilityUnavailable | limited；本地可用能力继续工作，不下载或请求模型 |
| root/buffer/磁盘摘要变动 | PreviewStale / SourceChanged | 写入前冲突则零写入；写入后逐项报告真实结果 |
| 旧路径绑定保存、删除后普通保存 | DocumentBindingStale / DocumentDeleted | 零写入且保留输入；重取当前绑定或明确另存，不重建旧路径 |
| 所选项依赖未选项、路径重复/目标碰撞 | ChangeSetDependency / InvalidInput | 返回具体项；不扩选、不覆盖目标 |
| 暂存或写入遇空间不足/访问拒绝 | StorageUnavailable / PermissionDenied | 保留草稿/日志/恢复材料；已写项不可抹去 |
| 崩溃后结果未核实、部分写入 | ChangeSetInterrupted / ChangeSetPartial | 对应 interrupted/partial；资源待核对、可预览恢复 |
| 回退前用户修改了已写文件 | RecoveryConflict | 三方比较；不覆盖用户后续字节 |
| 编码不明确/无效/字符不能表示 | EncodingAmbiguous / InvalidEncoding / EncodingUnrepresentable | 原始字节保留；选择/转换预览，不替换字符后保存 |
| 工程根缺失/身份改变 | ProjectRootMissing / ProjectIdentityMismatch | 阻止旧路径执行，提供显式重新关联 |
| 重新关联时旧根仍被使用/候选改变 | ProjectBusy / PreviewStale | 列阻塞对象或重预览；不搬文件、不抢接管 |
| 工作树HEAD/index/选定源或buffer在预览后变化 | PreviewStale / SourceChanged | 不创建/发布新树，不从当前HEAD重新猜基线 |
| index存在未解冲突、格式/子模块能力不支持 | WorktreeBaselineConflict / CapabilityUnsupported | 显示精确限制，保留源工作区及暂存区 |
| LFS属性/指针格式无效或过滤器能力未验证 | LfsPointerInvalid / CapabilityUnsupported | 保留pointer与来源，不运行未知filter，不猜payload |
| 所选LFS对象缺失、OID/size不匹配 | LfsPayloadUnavailable / LfsPayloadMismatch | 只读诊断；完整工作树发布和需要payload的构建受阻，零隐式联网 |
| commonDir被占用、外部Git锁存在、目标已存在 | RepositoryBusy / DestinationConflict | 有界等待或拒绝；不删外部锁、不覆盖目录 |
| 创建后物化/核验失败或结果未知 | WorktreeIncomplete / interrupted | 保留原creationOperationId/pending身份与逐项事实；未发布绑定也可预览清理，unknown先核对，阻止子任务启动 |
| 工程规格无效或需求未确认 | SpecNeedsInput / SpecRevisionStale | 不创建/改写Task或ValidationPlan；保留旧revision与草稿 |
| Git HEAD/index/source变化或hunk摘要不一致 | PreviewStale / HunkCompositionConflict | 原plan零副作用；针对当前字节重建manifest/预览 |
| Git remote advance、hook未授权或push回执未知 | GitRemoteAdvanced / HookGrantRequired / GitOperationUnknown | 保留原OperationId；核验ref/计划，不force、不换ID重发 |
| 工作树含dirty/unknown文件、活动claim或未结pin | WorktreeCleanupBlocked | 保留目录及Git登记，显示解障入口，不递归删除 |
| incomplete缺原pending身份、实际owned项/登记无法核实或清理途中被替换 | RecoveryRequired / WorktreeCleanupBlocked | 不从路径或计划猜所有权；保留现场和原操作，零force/prune；不支持精确结算则CapabilityUnsupported |
| 审查/验证subject与当前版本或方法不匹配 | EvidenceStale | 保留历史结果，必要依赖重新排队，不放行当前版本 |
| 原始证据缺失、输入未认证、零测试 | EvidenceIncomplete | incomplete/insufficient-evidence，不从退出码或模型文字构造passed |

所有错误包含公共 diagnosticId 和中文行动说明；retryable不代表自动重放写文件。格式/编码错误定位到文件与可显示的字节位置，诊断不得默认包含整段私有源码。

## 5. 正常、基础与失败实例

正常：新账户离线打开独立产品包，Host使用包内.NET运行时就绪；导入中文路径工程浏览代码，模型区显示待配置，构建区显示实际缺失编译器。补齐配置后复用同一工程，无需重建项目身份。

基础：Agent建议修改header/source/test三个文件，用户批准前两项且其依赖自洽。ChangeSet只暂存并写前两项，test原字节不变；完整提交后sourceRevision前进，构建使用新revision。

文档路径：两个窗口打开同一clean的a.c，改名b.c成功后仍是同一bufferId、bindingRevision只前进一次；在原标签页编辑保存只更新b.c，旧snapshot保存拒绝且文本保留。仅大小写改名表现相同。删除已打开文件后保留可编辑草稿，普通保存拒绝，明确另存到c.c可正常完成；即使a.c之后被新文件占用，旧草稿也不自动绑定或覆盖它。目标b.c磁盘不存在但已有未保存文档时，rename在任何文件操作前冲突，两份文本均保留。

绑定崩溃：a.c→b.c磁盘动作完成后、绑定提交前故障，重启保留原迁移意图并阻止旧路径保存；核实后恢复提交同bufferId的新绑定，文件rename执行次数仍为一次。若在绑定提交后、事件发布前故障，重连快照直接显示b.c及已提交bindingRevision，不再递增。期间出现新目标文档或用户改动时先比较/解决；条件回退或保留部分结果提交与实际最终路径一致的绑定，不能只改界面名称便解锁。以上均为待执行断言。

失败：header已写，source被外部编辑器改动。结果为partial且source保留外部字节；恢复预览允许比对后继续或条件回退header。外部编辑器又改header时，回退转conflict，不覆盖新内容。

崩溃链：批准A/B，A回执已持久，B完成replace但回执未落盘便崩溃；重启A保留历史applied，B为unknown且两项均重新核对。用户把B改成B-user，核对转conflict并保留B-user/dirty草稿；明确选择保留后B为retained，A仍需核对未再变化。最终清单记录A-after/B-user，提交keptPartial和新sourceRevision后才能解除屏障。新build绑定该清单，不能沿用原A-after/B-after预览；确认期间B再变化或不可读则不解锁，继续/回退也不可覆盖B-user。此链为待执行故障用例，不是已测结果。

编码：GBK中文注释文件只修改一处ASCII常量，保存后其他字节/BOM/CRLF保持；加入GBK不可表示字符时磁盘不变，草稿保留，转换预览另行提交。UTF-16和混合换行按相同规则验收。

根目录：用户把工程搬到另一盘，平台显示旧位置丢失。选择新目录后预览线索、阻塞任务和失效配置，确认后ProjectId不变、rootRevision增加；旧批准不可用于新位置。旧路径被另一工程占用时也不能自动导入接管。

脏工作树：HEAD为驱动v1，index暂存v2，磁盘为v3，编辑器草稿为v4，另有未跟踪board.h。用户明确选择v4与board.h，形成新树精确基线；主根的v3、index v2和草稿v4都不变。用户若选择HEAD v1，预览明确列出未包含的修改。预览后再次编辑/暂存/切分支返回PreviewStale；Git元数据建立后物化失败留下WorktreeIncomplete，不开始Agent，也不删源树或外部目录。

LFS正例：HEAD中的calibration.bin为pointer，本地已有与OID/size一致的实际二进制；预览封存payload、离线创建工作树，再由ESP-IDF资源打包读取该payload，实际ELF内资源摘要与payload一致。LFS坏例：只有pointer文本时，资源打包工具本来可能成功编译这段文本，但平台必须在派发前报缺payload；提供错误大小/相同大小不同内容均拒绝。用户选择另一个已修改磁盘payload时，预览显示新源码摘要并保留旧pointer差异，原HEAD/index不变。

集成失效：A修改声明、B修改调用，各自分支的审查/测试已通过。合成最终manifest C后，A/B的subject都不能作为C通过；C必须完成所需集成审查/构建/测试。C审查后又有一次人工修改D，旧迟到的C测试成功只补历史，D保持待验；撤回C的源码也不会把已经烧入C的板卡显示为旧固件。

## 6. 必须的测试与证据

| ID | 输入与故障注入 | 必须断言和保存的证据 |
|---|---|---|
| AP13.07 | 干净Windows x64标准账户，无.NET/Node/global Pi/模型配置，离线、中文路径；测试单一setup/bootstrap的一次UAC预置、拒绝授权、不可写数据根、Host文件缺失/版本不符 | 包内提供产品必需依赖。标准用户从同一流程启动，机器服务未预置时看见范围并授权一次，受限辅助进程完成预置后自动继续原用户安装；拒绝/组织策略限制无半安装。缺模型/编译器只影响对应能力，修复页可达且不覆盖原数据。保存OS/包manifest/环境探测、首启与失败截图、Host握手、无模型请求记录 |
| AP03.05 | 部分批准、依赖缺项、create/write/delete/rename及仅大小写改名；第二项拒写/磁盘满、replace成功但回执前崩溃、恢复前及保留确认期间外部编辑、并发构建/CLI | 未批准项字节不变；unknown不当pending/成功/回滚，计划摘要与核实字节分开。核对→conflict→明确retained后才可持久keptPartial/最终清单并解锁；再变动仍阻止，用户编辑/草稿不丢。新构建使用最终清单，不使用半套或原计划版本；保存journal、字节摘要、逐项UI/回执和实际构建来源 |
| AP03.01、AP03.04、AP03.05 | 双窗口clean文档改名后原标签继续保存；仅大小写改名；删除后编辑/另存及原路径被新文件占用；目标无磁盘文件但有未保存文档；磁盘动作后/绑定提交前和提交后/事件前崩溃 | 同bufferId迁移且绑定版本只推进一次；新路径可正常保存，旧绑定/deleted普通保存零写入并保留文本，另存显式完成；两端集合冲突写前拒绝。恢复核实后完成绑定，不重做已确认文件动作；保存两端快照、Journal/实际迁移清单、文件动作计数及最终字节，E21由同一权威事件/快照更新图 |
| AP03.06 | GBK中文、UTF-8有/无BOM、UTF-16 LE/BE、CRLF/LF/混合换行、无末尾换行、歧义字节与不可表示字符；GUI/Agent/LSP/CLI写入 | 无修改保存逐字节一致，局部修改不引入无关字节改变；不可解码/表示时磁盘不变且草稿保留，显式转换可预览/取消。保存输入输出二进制摘要、选定codec和Diff |
| AP01.04 | 目录改名/跨盘、原路径被另一工程复用、离线盘恢复；活动操作/dirty草稿、候选预览后变化、提交前后崩溃 | 不自动猜目录/搬文件；ProjectId与历史保留，rootRevision推进、旧批准失效；阻塞状态可操作，绑定无混代，草稿通过新根快照比较后恢复。保存前后绑定、日志和UI/CLI回执 |
| AP01.03、AP03.04 | HEAD/index/disk/buffer各不同，加已选/排除未跟踪文件；两个worktree同commonDir并发创建，预览后切分支/暂存/改buffer；Git注册后物化失败 | 新树严格匹配选定manifest且有独立worktreeId；源字节/index/refs/草稿不变，排除文件不泄漏；commonDir互斥，旧预览/外部锁/已存目标拒绝，部分创建不可运行。保存plan/清单/原树前后摘要/Git记录/失败回执 |
| AP01.03、AP03.04 | 未发布绑定前取消/崩溃，known owned partial项与仅Git登记残留；清理逐阶段崩溃，期间编辑/新增文件、替换目录、unknown及已发布dirty树 | 以原creationOperationId查pending身份并关闭创建准入后预览，合法残留可用同一清理OperationId恢复且不重建/发布绑定；后续改动、unknown、claim/pin阻断，已发布dirty树不能转incomplete；保存原创建/清理关联、逐项身份/字节、Git登记前后及零force/prune计数 |
| AP03.03、AP03.04、AP03.05、AP25.03 | E01只有撤销预览；E02执行discard/revert，文件替换后/commit前及commit成功ACK前崩溃，HEAD/index漂移、partial与用户后续编辑 | E01不依赖E02且零撤销写入；E02复用ChangeSet屏障/恢复，完整批准结果才追加revert commit；无关index/未选内容不变，原commit保留，查询原记录中的子操作，零重复写入/提交；保存preview/ChangeSet/原与新commit/tree、恢复及registry交接证据 |
| AP01.03、AP04.06、AP04.07 | LFS pointer-only、缺对象、错误OID/size、属性变化、dirty payload；已有本地payload的离线工作树及ESP-IDF资源打包正例 | pointer与payload身份分开，缺失/错误对象不成为可执行完整基线或认证固件；零隐式fetch/filter调用。正例实际消费payload、输出资源可核对且按原输入保护认证，dirty选择形成新摘要；保存属性/pointer/payload/物化manifest、网络/进程计数与产物映射 |
| AP16.01、AP16.03、AP19.04 | 两分支独立通过后集成；审查后改patch、冲突解决、方法升级、keptPartial、迟到旧测试；零测试和输入未认证 | 只有当前requiredSubjectDigest匹配且方法所需真实证据通过才满足依赖；旧报告留存但stale，不由无文本冲突或上游completed代通过；保存base/patch/final摘要、subject、重新调度及实际集成结果 |
| AP16.02、AP03.03 | 从含已完成烧录/文件操作的检查点恢复，随后条件撤回源码；设备结果未知 | 不重放子操作，不因源码撤回修改固件事实/恢复旧批准；新硬件恢复另有OperationId，保存原历史与当前证据适用性 |

首启测试使用可证明未预装开发运行时的独立Windows测试环境，不能只在开发机删除PATH模拟。文件测试使用隔离临时工程与可控故障点；产品包不含测试钩子。静态文档检查不计上述用例通过。

## 7. 常见错误与正确实现

错误：在开发机运行一次就认为发行包可用。正确：包内固定runtime/Host/机器协调依赖闭包，并在干净标准账户验证单一安装流程、一次受限UAC授权和自动返回当前用户上下文；保留拒绝授权与缺可选组件的可操作诊断。

错误：多文件循环写入，异常后统一返回“未应用”。正确：保存逐项真实回执与恢复材料，报告partial/interrupted，平台消费者等待可确定项目版本。

错误：所有文本保存为UTF-8/LF以便实现统一。正确：原格式、原字节与新文本分开建模；显式转换单独预览，中文和未触碰区域保持保真。

错误：旧目录不存在时搜索同名工程并更新所有历史路径。正确：用户显式选择候选、冻结核对结果并重新关联，历史绑定与批准版本不改写。

错误：从HEAD创建工作树就表示包含用户当前工程。正确：冻结暂存/磁盘/草稿/未跟踪文件的明确选择，以选定完整manifest物化并保留源状态。

错误：两个子任务都已完成就合并其通过徽章。正确：合成产生新subject，所需审查/验证绑定最终版本；旧证据可追溯但不能代替当前验收。

拟实现字段归入既有 `packages/contracts/src/{projects,documents}.ts`，新增`engineering-evidence.ts`承载上述证据Schema；如已有同职责project-lifecycle文件则沿原文件整合，不复制两套类型。工作树由`workspace-service/src/projects/worktrees.ts`与Host Git适配执行，集成继续`documents/changesets.ts`，证据适用性由`workspace-service/src/projects/engineering-evidence.ts`提供，S10直接引用。P0固定schema与包验证，P1验证首启，P3实现文件/根/工作树生命周期及证据，P6以最终包重复验收。该分期不将后续未完成项标为完成。
