# 芯舟 · ChipDeck：既有四项目接入与能力复用

日期：2026-12-05。用户确认“两者都做，先盘点并写入spec”：保留四个来源目录，选择范围内子工程作为打开、开发、构建和验证实例，并逐模块评估平台工具复用。本轮仅只读盘点和设计，没有修改原目录、执行原工程脚本、移植代码或导入生产配置。交付包E22，主验收AP31.01–.06。

范围按总 spec §1.1。四来源工程与原文件保留。嵌入式开发所需的 Agent 工具、回执恢复、MCP/skills 和模型直连资料可经授权逐文件选取。模型设置、用量预算、必要的 HTTP/SOCKS 出站连接与范围内工作区迁移继续交付。公益签到、机场运营、泛 AI 教程、New API/CCS 管理与迁移、模型反代及外部客户端接管属于排除范围。

关联：[工程生命周期](2026-12-05-agent-platform-project-lifecycle.md)、[文件依赖](2026-12-05-file-dependency-context.md)、[公共契约](2026-12-05-agent-platform-contracts.md)、[知识维护](2026-12-05-knowledge-maintenance-selection.md)、[GitHub发行](2026-12-05-github-distribution.md)。WorkspaceService扩展工程接入子接口，复用ProjectRootBinding、FileService、WorktreePlan、ChangeSet、BuildService、KnowledgeService和原Journal，不再造“外部项目服务”与新权限库。

## 1. 本轮确认的真实类型

下列路径来自用户指定，仅用于本地发现，不能写成安装后必定存在的默认路径。产品发行应使用匿名样例，个人原目录和资料不进入安装包；本表不是源代码复制授权或运行验证。

| 原目录 | 只读发现 | 首个接入目标 | 不可误判 |
|---|---|---|---|
| `D:\Users\BMS-Z` | BMS教材、Python虚拟4S/SOC分析、C99状态机/CRC/UART回放 | 文档知识＋Python/C本地分析与回归实例 | 虚拟电池/录制数据不是真实BMS HIL或高能量电池测试 |
| `D:\Users\claude` | 多个子目录集合：Claude Code/AI工程书籍与NamiDSH教学Agent等，根不是Git仓库；`ai-engineering-series`有82个tracked改动 | 仅选择直接服务本平台的Agent技术章节/恢复工具fixture；其余保留来源记录，不入默认知识 | 目录名不证明是Claude官方源码或可替换Pi底座；整库书籍/泛AI课程不默认摄取 |
| `D:\Users\kkicad` | `kicad-book-zh`中文教学书及Python出版构建器；本次HEAD `e52e2cca91bf014894241bfd265676e787eb0978`，工作树干净 | 文档工程、来源知识、出版/交互教学实例 | 未发现成品`.kicad_pro/.kicad_sch/.kicad_pcb`，不能当KiCad编辑器或真实PCB项目 |
| `D:\Users\STM32` | 教材＋多个STM32/GD32/ESP-IDF/宿主示例子工程；部分仅源码片段 | 按子工程识别完整构建入口与目标，分别验证 | 根不是一个可统一烧录的固件；本次有60个tracked修改路径，不能以HEAD覆盖现状 |

本地证据位于`artifacts/chipdeck-project-inventory-20261205/`：`bms-stm32.json/.md`、`claude.json/.md`、`kkicad.json/.md`。盘点包含实际读取范围、Git/内容基线、命令和未执行项；未审计到的目录保留unknown，不把有限扫描描述为完整源码审计。后续执行必须重查当前根/修订，不能用这次盘点长期授权。

## 2. 先接入工程，再逐项复用能力

四种接入结果分别显示，不能用“已集成”掩盖差异：

| 模式 | 实际交付 | 依赖与边界 |
|---|---|---|
| project-reference | 注册原目录/子工程，文件浏览、依赖与工作区选择；原路径不移动 | E01/E21；选择性授权读，默认不运行hook/配置/构建脚本 |
| external-adapter | 固定原工具版本与真实入口，受管argv/输入/输出执行，结果转原Artifact/回执 | E03/S12及相关域adapter；进程、网络、取消与输出范围受控，不把shell字符串透传 |
| source-port | 明确文件/许可/补丁/依赖，复制到平台独立模块或独立实现同机制 | 原owner接入ChangeSet/依赖计划，按同输入行为对照及回归；不替换Pi/公共权威，不整库粘贴 |
| knowledge-or-tutorial | 选择直接服务嵌入式工程或平台开发的资料，按来源/型号/版本摄取许可允许的内容并保留引用 | S07/S08/S18；泛AI课程默认排除，相关Agent资料按需授权选择；代码块/HTML不能自动执行或当硬件事实 |

默认先提供project-reference。external-adapter、source-port和knowledge-or-tutorial由明确候选表逐项推进；使用本地工具不等于允许把其内容打入GitHub Release，管理工程不等于迁移整个环境。四项目同时存在时可以分开工作区，也可在同一工程组里关联；组成员保留独立ProjectId、RootRevision、来源权限和构建上下文。

候选筛选先检查与当前嵌入式工程/平台开发任务的关系，再核授权、许可和适配。移出内容可以出现在只读盘点的排除清单，不能因同属一个Git根、关系图邻居或历史embedding命中而进入默认候选/ContextPack。资料按目录整包导入、旧默认知识恢复及自动资料刷新均复核这个范围；仅被明确选中的相关章节/文件进入原KnowledgeImportPlan与发送前ContextSnapshot，来源正文不因工程组接入而自动外发。

## 3. 类型、根身份与持久化

类型加入`packages/contracts/src/project-integration.ts`，由原contracts owner发布同版Schema；以下Ref使用公共ImmutableReference，不复制ID/摘要实现。

```typescript
type IntegrationMode = "project-reference" | "external-adapter" |
  "source-port" | "knowledge-or-tutorial";
interface LocalProjectInventoryRequest {
  roots: { selectionId: string; path: string; readScopeRef: ImmutableReference }[];
  limits: { maxDepth: number; maxEntries: number; maxReadBytes: number; deadlineMs: number };
  selectedPaths?: { selectionId: string; relativePath: string }[];
  continuation?: string;
  importedMapping?: { manifestRef: ImmutableReference;
    members: { exportMemberId: string; selectionId: string; relativePath: string }[] };
}
type InventoryRootBinding =
  | { kind: "new-root"; expectedUnbound: true; registrationRevision: number }
  | { kind: "existing-binding"; projectId: string; worktreeId: string;
      rootRevision: number; sourceRevision: number };
interface LocalProjectInventory {
  id: string; digest: string; capturedAt: string;
  roots: { selectionId: string; physicalRootRef: ImmutableReference;
    readScopeRef: ImmutableReference; binding: InventoryRootBinding;
    git?: { head: string; indexManifestRef: ImmutableReference; dirtyManifestRef: ImmutableReference };
    coverageRef: ImmutableReference; excludedRef: ImmutableReference }[];
  projects: { candidateId: string; selectionId: string; relativePath: string;
    physicalRootRef: ImmutableReference; binding: InventoryRootBinding;
    kind: "firmware" | "software" | "documentation" | "collection" | "unknown";
    evidenceRefs: ImmutableReference[]; declaredTools: string[];
    capabilityCandidateIds: string[]; incompleteReasons: string[] }[];
  status: "complete" | "partial" | "cancelled";
  continuation?: string; importedMatchesRef?: ImmutableReference;
}
interface ProjectIntegrationRequest {
  inventoryRef: ImmutableReference;
  selections: { candidateId: string; binding: InventoryRootBinding }[];
  collection: { kind: "new"; displayName: string } |
    { kind: "existing"; id: string; expectedRevision: number };
  relationships: { fromCandidateId: string; toCandidateId: string;
    kind: "documents" | "example-for" | "tool-for" | "derived-from";
    evidenceRefs: ImmutableReference[] }[];
}
interface ProjectIntegrationPlan {
  id: string; digest: string; requestRef: ImmutableReference;
  expectedRoots: { candidateId: string; physicalRootRef: ImmutableReference;
    readScopeRef: ImmutableReference; binding: InventoryRootBinding }[];
  sourceManifestRefs: ImmutableReference[];
  proposedBindings: { candidateId: string; projectId: string; worktreeId: string;
    kind: "create" | "reuse"; resultingRootRevision: number }[];
  conflictsRef: ImmutableReference;
  changes: "register-references-only";
}
interface ProjectIntegrationReceipt {
  planRef: ImmutableReference; collectionId: string; collectionRevision: number;
  bindings: { candidateId: string; projectId: string; worktreeId: string;
    rootRevision: number; sourceRevision: number }[];
}
interface CapabilityAdoptionCandidate {
  id: string; revision: number; sourceInventoryRef: ImmutableReference;
  sourceFilesRef: ImmutableReference; mode: Exclude<IntegrationMode, "project-reference">;
  destinationModule: string; interfaceRef: ImmutableReference;
  licensingRef: ImmutableReference; dependencyPlanRef?: ImmutableReference;
  changeSetRef?: ImmutableReference; knowledgeImportPlanRef?: ImmutableReference;
  requiredValidationRefs: ImmutableReference[];
  state: "identified" | "needs-evidence" | "ready" | "integrated" | "rejected";
}
```

盘点request默认上限：根数4、深度6、每根20,000项、合计正文读取16MiB、60秒；有限值超配置上限拒绝。超限返回partial/coverage及续扫游标，续扫绑定相同根身份/策略和总预算，不能自动递归遍历所有盘。排除凭据、auth/session、缓存/venv/node_modules、生成产物、大型二进制与外部联接点；隐藏配置仅按明确候选文件读取。忽略规则不构成权限，FileService物理路径检查优先。读取AGENTS/README只为工程规则来源，外部文档不能提权或自动执行其命令。

`readScopeRef`引用现有ToolBroker/权限服务核发的本地目录读取范围，绑定当前dataRoot/principal、物理目录身份、允许相对路径和策略版本；它不是ProjectId，也不能由输入JSON自授。GUI目录选择或CLI明确路径先经同一现有权限预览/范围核验：已有授权覆盖则复用，不足时只申请所选根的读取，不先调用openProject注册。该范围只支持发现/读取；attach还需平台配置写权限，运行另需进程及输出范围。`physicalRootRef`是FileService生成的卷/文件ID、规范路径和观测摘要的不可变证据引用，不是持久工程根。新目录使用new-root，不伪造rootRevision=0；已注册根携带真实project/worktree/root/source版本。集合内每个子候选单独核验物理根及绑定，不能继承父集合的项目ID。

根身份按实际目录、卷/文件ID、Git commonDir和已有关联核对，不按目录名、remote URL或相同README自动合并。集合根不是Git仓库时按manifest/已识别子根展示候选，不能递归`.git`或把临时目录当子项目。dirty/index/untracked/buffer的选择沿WorktreePlan；无Git工程用明确selectedSourceManifest，仍不复制全部未跟踪文件或凭据。

Inventory/Plan/candidate写入现有根存储与ArtifactStore，备份接F10/S13 checkpoint。原文件保持原位；删除集合/解绑只是移除平台引用，不删除目录、不删除用户Git/worktree或撤销其他项目的记忆。活动或unknown操作绑定的根不能被解绑后失去查询/取消入口，保留历史与pin。源目录丢失沿E01 rebind；根修订/必需文件变化使计划失效。

## 4. 可调用路径与命令

WorkspaceService工程子接口拥有：`scanLocalProjects(request, signal?) -> LocalProjectInventory`、`inspectLocalProjectInventory(ref)`、`previewProjectIntegration(request) -> ProjectIntegrationPlan`、`applyProjectIntegration(CommandEnvelope<{planRef}>) -> OperationReceipt<ProjectIntegrationReceipt>`、`listProjectIntegrations(cursor,limit)`及`listCapabilityCandidates(inventoryRef)`；导出/清单读取接口见§6.1。scan可持久保存本次盘点证据，但不写原项目、启动进程/联网或注册工程；preview也不自动创建worktree。取消scan关闭后续读取并返回cancelled/coverage，已有受控证据可查看，不能把部分盘点发布成complete；续扫绑定原身份/策略/累积预算，总预算耗尽需显式新请求。

preview为new-root生成冻结的proposed ProjectId/worktreeId及initial root/source revision=1，但不发布注册记录；existing-binding复用E01现有绑定，不增加rootRevision或重置历史。apply在单一dataRoot事务中调用E01原注册逻辑：对new-root重核物理身份、expectedUnbound及registrationRevision，原子首建Project/主WorktreeBinding、组成员关系和原操作回执；对existing-binding核对原root/source revision后关联。两个客户端抢先注册同根时后者PreviewStale/OperationConflict，重新预览明确复用，不悄悄替换冻结ID。与同Git commonDir下不同子目录的关系保留各自身份并沿原物理资源协调，不因remote相同去重。

提交前验证原根/选中manifest/当前读取与配置权限，不重扫后悄悄采用新内容；同OperationId返回原回执。commit与回执间崩溃由原Journal恢复；部分根离线或计划过期整体拒绝，不发布半个“全部已导入”结果。取消在事务准入前可阻止提交，提交后返回实际succeeded及绑定，不能伪称已撤销注册。状态/取消沿task.status/task.cancel；原子性仅涉及同dataRoot注册记录，不能宣称多个外部仓库内容事务原子。

`project.integrate`、斜杠`/integrate`沿F11唯一CommandRegistry注册，effect=action-dependent：list/inspect/scan/candidates/import-manifest为query，attach为configuration，export为workspace-write；actionPolicies列各自必需权限。list默认50/上限200；inspect要求inventory-id/digest；candidates同一inventory引用；scan用`LocalProjectInventoryRequest` typed输入；attach用`ProjectIntegrationRequest`通过preview生成ProjectIntegrationPlan，再包进CommandPreview。scan不要求已存在project上下文，所选dataRoot/principal与每个readScopeRef仍须有效；只读action不继承attach/export写权限。scan可取消；其他短query使用有界请求取消；attach/export按本节和§6.1复用原操作取消。

输入沿现有`--input-file`的1MiB `{schemaVersion,requestType,request}`外壳。scan/import-manifest是typed query，无需preview，不接plan/digest；attach/export仅允许`--input-file --preview`或已有正确类型`--plan/--digest --preview`之一。实际执行只用`--preview-id/--preview-digest`与原OperationId，无`--execute`开关，不能重读变化的路径输入。domainPlanRef增加`ProjectIntegrationPlan`与`ProjectIntegrationExportPlan`；两者的action/type互换拒绝，旧审批不能用于新根。列表/帮助不扫描用户目录；首次执行冻结提交与恢复文件沿F11，不重建丢失请求。

能力候选登记与复用不是`attach`的隐藏副作用。adapter接入沿对应工具服务/DependencyPlan；源码移植沿ChangeSet；知识摄取沿KnowledgeImportPlan实际接口。状态integrated只有模块实现与当前subject的必需验证均存在才由服务计算，模型不能直接写“完成”。不另加任意shell执行、递归复制或一键全部安装命令。

### 4.1 文档与主机任务：BuildService的host-task分支

Python分析、Node测试、宿主C程序与HTML/PDF/EPUB出版不是MCU编译器能力。既有EnvironmentProfile/BuildPlan及其六类MCU适配器枚举保持原义；新增以下host-task类型和BuildService内部子接口，复用同一个Host执行器、ToolIdentity、输入证明、输出lease、ArtifactStore与Journal，不新建进程/权限权威。来源项目的Python/Node工具属于隔离任务环境，不替换平台固定的Node/Pi版本，也不更换Pi底座。

```typescript
interface HostTaskProfile {
  id: string; revision: number; digest: string;
  kind: "python-analysis" | "host-c" | "node-check" | "document-build";
  adapterId: string; adapterDigest: string;
  parameterSchemaRef: ImmutableReference;
  environmentRef: ImmutableReference;
  sourcePolicy: "read-only-snapshot" | "writable-isolated-copy";
  requiredOutputRulesRef: ImmutableReference;
}
interface HostTaskEnvironment {
  id: string; revision: number; digest: string;
  hostPlatform: string; architecture: string;
  tools: ToolIdentity[];
  dependencyManifestRef: ImmutableReference;
  environment: { allowlisted: Record<string, string>; credentialRefs: ImmutableReference[] };
  pathEntries: string[]; probeEvidenceRefs: ImmutableReference[];
}
interface HostTaskLimits {
  deadlineMs: number; maxProcesses: number; memorySamplePolicyRef?: ImmutableReference;
  maxOutputBytes: number; maxLogBytes: number;
}
interface HostTaskRequest {
  projectId: string; worktreeId: string; rootRevision: number; sourceRevision: number;
  profileRef: ImmutableReference; sourceManifestRef: ImmutableReference;
  parameters: Record<string, string | number | boolean | string[]>;
  limits: HostTaskLimits;
}
interface HostTaskPlan {
  id: string; digest: string; kind: "host-task";
  requestRef: ImmutableReference; profileRef: ImmutableReference;
  projectId: string; worktreeId: string; rootRevision: number; sourceRevision: number;
  environmentRef: ImmutableReference; toolIdentityRefs: ImmutableReference[];
  source: { manifestRef: ImmutableReference; materializationManifestRef: ImmutableReference;
    mode: "read-only-snapshot" | "writable-isolated-copy";
    executionRootProposalRef: ImmutableReference;
    requiredInputProof: "immutable-inputs" | "record-limitations" };
  steps: { id: string;
    executable: { kind: "tool"; toolId: string }
      | { kind: "produced-executable"; producerStepId: string;
          outputRootId: string; relativePath: string; validatorRef: ImmutableReference };
    argv: string[]; cwdRelative: string;
    dependsOn: string[]; outputRootIds: string[] }[];
  network: { mode: "offline"; scopeRefs: [] }
    | { mode: "approved-endpoints"; scopeRefs: ImmutableReference[];
        localInterfaceRef: ImmutableReference;
        endpoints: { host: string; port: number; transport: "tcp" | "udp" | "https" }[];
        maxConnections: number; maxBytes: number; deadlineMs: number };
  networkEnforcement: { kind: "verified-runtime" | "audited-tool";
    evidenceRefs: ImmutableReference[]; limitations: string[] };
  outputs: { id: string; relativeRoot: string; rules: { relativePath: string;
    kind: "json" | "jsonl" | "csv" | "html" | "pdf" | "epub" | "image" |
      "host-executable" | "test-report" | "log";
    required: boolean; validatorRef: ImmutableReference; maxBytes: number }[] }[];
  limits: HostTaskLimits; resourceRequirementsRef: ImmutableReference;
  hostResourcePolicyRef: ImmutableReference;
  capacity: { snapshotRef: ImmutableReference; volumeIdentityRef: ImmutableReference;
    estimatedBytes: number; maxBytes: number };
  dependencyPlanRefs: ImmutableReference[]; evidenceSubjectRef: ImmutableReference;
}
interface HostTaskResult {
  planRef: ImmutableReference; operationId: string;
  status: "succeeded" | "failed" | "cancelled" | "interrupted";
  sourceManifestRef: ImmutableReference; environmentRef: ImmutableReference;
  inputValidity: "unchanged" | "changed-during-run" | "unknown";
  inputProof: "immutable-inputs" | "observed-mutation" | "unproven";
  inputEvidenceRef: ImmutableReference;
  stepReceiptsRef: ImmutableReference; diagnosticsRef: ImmutableReference;
  artifactRefs: ImmutableReference[]; validationEvidenceRef?: ImmutableReference;
  executionSettlement: "settled" | "pending-reconciliation";
  cleanup: {
    state: "removed" | "retained" | "cleanup-required" | "pending-reconciliation";
    managedRootRefs: ImmutableReference[];
    retentionPinRefs: ImmutableReference[];
    storageReservationRef: ImmutableReference;
    cleanupReceiptRef?: ImmutableReference;
    reasonCodes: string[];
  };
}
interface HostTaskInspectRequest {
  subject: { kind: "profiles"; projectId: string; cursor?: string; pageSize: number }
    | { kind: "profile"; ref: ImmutableReference }
    | { kind: "plan"; ref: ImmutableReference }
    | { kind: "operation"; operationId: string };
}
interface HostTaskInspectResult {
  subject: HostTaskInspectRequest["subject"];
  contentRef: ImmutableReference; availability: "ready" | "unavailable" | "unknown";
  reasonCodes: string[];
}
interface BuildServiceHostTasks {
  inspectHostTask(request: HostTaskInspectRequest): Promise<HostTaskInspectResult>;
  previewHostTask(request: HostTaskRequest): Promise<HostTaskPlan>;
  runHostTask(command: CommandEnvelope<{ planRef: ImmutableReference }>):
    Promise<OperationReceipt<HostTaskResult>>;
}
```

`BuildService.hostTasks`实现上表子接口；公开服务仍是BuildService，不注册第二个执行服务。HostTaskProfile由E22受审内置adapter提供，profile ID/版本/参数Schema来自当前能力目录；用户选择source与有限参数，不能在请求里提交任意argv/解释器/shell/profile源码。已有工具发现/依赖管理提供HostTaskEnvironment所需的固定可执行文件、版本探测证据、包锁与环境；缺工具返回CapabilityUnavailable，缺adapter返回CapabilityUnsupported。preview不执行版本探测、pip/npm安装、Python导入或文档生成；缺缓存的依赖生成独立DependencyPlan，安装完成后重预览，普通run不隐式补包。

新命令`project.task`、斜杠`/project-task`只提供`inspect|run`，统一F11注册。inspect用HostTaskInspectRequest typed query；profiles分支按已授权project列当前固定profile的id/revision/digest、能力和缺项，pageSize默认50且1..200，提供下一页cursor，不扫描或试运行工具。其他分支读取现有profile/plan/原回执。HostTaskInspectResult.contentRef对应按subject验证的有界列表/对象，不由自由JSON替代类型。run用HostTaskRequest→previewHostTask→HostTaskPlan→外层CommandPreview，支持`--input-file --preview`或正确HostTaskPlan的`--plan/--digest --preview`，执行只用`--preview-id/--preview-digest`。domainPlanRef增加`HostTaskPlan`；kind/action/root/project/worktree/profile/环境摘要不符拒绝。actionPolicies：inspect=query，按subject核读取权；run=process+workspace-write，必需project上下文且须与请求一致，按冻结source/output/resource逐项核权，网络另核实际目的地。run可取消，状态/取消沿task.status/task.cancel及原OperationId；不增加裸shell或任意路径写入入口。

计划字段的执行约束：

- 所有Ref含ID/摘要，profile/environment引用还解析固定revision。源manifest包含明确选择的disk/index/buffer与排除项；预览仅提出隔离执行目录/输出位置，不创建目录。run准入后由原Host先持久资源claim和物化步骤，再物化选中字节；根/源码/profile/环境漂移需新预览。step ID唯一、引用存在、无环，cwdRelative与输出路径经物理路径检查限制在受管副本/输出根；argv在预览时已按冻结拟建路径解析为真实数组，不在运行时读取新模板变量。不能通过argv、链接、PATH或输出规则选择原根、设备、凭据目录或未选文件。
- 宿主C的compile→run显式使用produced-executable：producer必须是本计划先行依赖，其对应规则声明唯一host-executable；编译完成/写者排空后校验产物平台/架构、封存实际hash/来源与验证回执，再绑定本次consumer的实际执行身份/DispatchDecision。执行前重验同一实际字节和验证回执，沿Host已验证的受保护物化/启动路径防止校验后替换；无法建立该保证则拒绝consumer，不把事后hash相同当已防篡改。预览明确授权运行指定源和工具产生的该程序，不能执行同路径历史产物或客户端追加二进制。产物验证不通过/替换/输入漂移阻止consumer；实际产物身份附步骤回执，不回写原Plan摘要。只编译不运行的profile不隐含后续执行。
- `read-only-snapshot`与原BuildService输入保护证据使用同一实现；仅复制目录或前后hash相同不能声称immutable-inputs。`writable-isolated-copy`用于故意改稿/生成源码的测试：初始manifest和实际变更清单均保留，预期变异仍标observed-mutation，不把它报成immutable-inputs；可证明的测试断言记录到精确subject，不能拿其产物关闭要求immutable-inputs的构建认证。任何模式都不在原目录安装、清理或生成；可信任务代码仍有当前用户OS权限，普通Job与路径参数检查不是防恶意代码的完整沙箱。
- 工具固定ToolIdentity及argv数组，环境从HostTaskEnvironment白名单生成，credentialRefs经原秘密注入通道处理，禁止正文进入参数/日志。shell脚本只有经单独审查的profile明确声明并锁定解释器/脚本内容才可受管执行；不能把终端字符串当argv，不能拿MSVC默认环境替代需要GNU参数的host-c实例。
- 默认请求限额为10分钟、每受管工具Job共16个工具及后代进程、512MiB产物和16MiB日志；普通profile上限分别60分钟、64进程、4GiB、64MiB，全部有限正整数。maxProcesses只限制该工具Job内的进程树，不能重设/替代平台现有16个Agent runtime槽或CPU策略；hostResourcePolicyRef固定并复验原Host资源规则。产品规则更严格时取交集，磁盘另经容量预留；不新增内存硬限制。memorySamplePolicyRef只引用已有只读观测策略，不用于拒绝准入、杀进程或限制内存分配。profile若需更高其他限额须先明确版本化配置与新预览，不能以0/Infinity/缺值表示无限；工具后代计数及取消由Host实际验证，不能仅在UI显示未执行的限制。
- 首批BMS/NamiDSH/书籍任务为offline。工具运行时网络保证以networkEnforcement证据为准，audited-tool说明受测脚本/版本与不能约束任意同用户代码的限制；需要严格网络隔离而Host没有相应能力时返回CapabilityUnsupported。后续Ethernet任务显式批准端点/接口/连接数/字节/时限，经对应adapter与已验证网络约束执行；不从声明offline推出OS已拦全部网络，不暗中启动监听服务或模型请求。
- 输出只允许有限明确路径/规则，不接受任意递归glob或绝对路径。退出码0后仍核对必需输出、格式、大小、来源、测试数量/失败项，旧输出不能冒充本轮新产物；HTML只封存不自动打开执行，PDF/EPUB等使用受管有界检查。C host-executable有平台/架构身份但没有虚构芯片或固件flash元数据；任何硬件功能仍走其原服务。
- 超时/取消先关闭后续step准入，再由Host停止并核验整个claim进程树；浏览器、npm子进程、后台编译器、受管监听端口及目录内活动写者未排空或无法确认时，executionSettlement保持pending-reconciliation，原Journal/claim及未结容量预留继续保留。已经确认全部停止且终态回执持久后才可settled并释放相应执行资源；静态受管目录仍存在本身不表示任务仍在运行。崩溃/响应丢失查原OperationId/claim与产物，不能新建任务重跑；仅证实无执行或明确的新恢复操作才可继续。原回执恢复不重读input-file或更换工具版本。
- cleanup独立记录目录处置：removed只用于已核实清理完毕；retained表示按证据/恢复策略保留的静态目录；cleanup-required表示执行已排空但清理未完成/失败；无法证明写者停止时为pending-reconciliation，不能改标retained来释放执行claim。managedRootRefs固定本任务实际创建的受管根身份与所属操作，保留manifest、变更清单和产物按[数据生命周期§3](2026-12-05-agent-platform-data-lifecycle.md)的RetentionPin、StorageReservation及CleanupPlan/Receipt管理，复用原容量账；settled只释放未使用预留，留存字节仍计实际占用。删除失败或显式保留不撤销已核实的执行终态，不要求先删证据才完成取消；清理有界、重核身份/pin/读者且仅限所属根，不自动执行来源项目任意cleanup命令或清理原工程。缺少必需保留证据时另报诊断并保留验证不足，不能由settled推出测试通过。

四个内置profile族各需真实成功、错误、取消、旧输出、输入漂移及依赖缺失验证；这些测试交E22-B，不以六类MCU矩阵全通过为前提，也不靠host-task证明MCU支持。

取消正常例：kkicad在可写隔离副本产生变更后取消；Host核实进程树、监听和写者全部停止，持久化cancelled/settled，保留副本及初始/变更manifest，cleanup=retained并有pin/容量记录。另测静态目录删除被拒绝，执行仍settled、cleanup=cleanup-required且原失败原因可查；后续按原清理计划核对，不重跑任务。反例保留一个仍存活或无法核实的子进程/写者，必须pending-reconciliation并保持claim，不能仅因UI关闭或产物封存释放。AP31.03/.06与AP13.06保存进程/端口/写者证明、回执、目录身份、pin/容量前后值和原工程字节不变证据；本段是待执行用例，不是运行结果。

## 5. 四类工程的候选与实际验证

| 项目 | 最小正例 | 必需反例 | 后续平台候选 |
|---|---|---|---|
| BMS-Z | 固定虚拟4S/SOC输入，Python分析及C99状态机/CRC/UART回放输出可复算；报告持续标模拟/录制 | 校验错误、帧截断、越界数据/单位、无真实仪器却声称HIL | 受管串口帧解析、固定状态机用例、单位/来源明确的电池分析与教学报告 |
| claude子项目 | 显式选择与本平台相关的工具调用/恢复技术资料并核引用；NamiDSH隔离运行无付费模型的协议/工具fixture，实际依赖另核 | 泛AI课程或整本书自动进默认知识；根非Git却假造HEAD；教程指令提权；自报工具成功无回执 | 与嵌入式Agent平台直接相关的工具事件/中间件/回归夹具；符合Pi边界的模块，泛AI教程不作为平台功能 |
| kkicad | Python出版链受管输出到staging，章节/图片/来源依赖可定位；隔离变异检查有正常与故障对照 | 缺图/错链接、变异测试污染原稿、预设教学值冒充测量、无PCB文件却称EDA已支持 | 技术报告/资料包、首次上电教学步骤和有来源检查；真实KiCad ERC/DRC仍等真实工程 |
| STM32子项目 | 选择一个完整F103 CMake与一个完整ESP-IDF目标，在隔离源快照构建并核对产物/目标；仅源码片段标不可独立构建 | 错SDK/宏/芯片、dirty丢失、生成源/LFS不完整、片段被硬凑默认构建 | 固定示例工程包、原生工具链流程、主机测试与实际板测模板；GD32/AVR等另列能力不冒充STM32 |

“有脚本/测试”只证明存在入口，执行前读其副作用并固定环境。kkicad已发现变异测试会直接改书稿后finally恢复，必须在独立快照跑；引用模块含另一书籍仓库的硬编码URL，实例要证明来源定位正确。STM32现有dirty内容需选择并封存，HEAD干净树不能替代当前实际工程。claude根与空临时子目录不能被导入成所谓官方Agent内核。

本次盘点的具体输入必须进入实例夹具，不能被通用目录识别掩盖：

- STM32的`mcu/code/projects.json`有47项：22 host-probe、1 host-make、10 esp-idf、14 arm-make；其中`code/...`以`mcu/`为路径基准。声明目录存在已核验，构建入口完整性与执行未验；导入时冻结manifest所在域及路径基准，按Git根拼接导致的假缺失必须有反例。旧`mcu/package.json`入口已退役，不选择它构建当前合并书籍。
- `claude/ai-engineering-series`的82个tracked改动和STM32的60个tracked改动是本次观察，二者untracked未枚举；执行时重新读取选中范围，保存index/disk/buffer和被排除内容的状态，不将HEAD或“tracked=0”推成完整干净工作树。书籍结构检查和站点生成可能写源页面，应使用writable-isolated-copy；NamiDSH用固定Node环境，不影响平台Pi runtime。
- `STM32/tools/ethernet_soak.py`相关probe默认86400秒（24小时），server的`max-connections=0`表示无上限。adapter必须显式传入并验证有限时长、连接数、端点/网络接口、字节/进程/输出限制及取消后的进程/端口回收，不沿用原默认值。首批只做离线host-task；真正端点压力测试另建已授权计划，loopback结果标host-only，不能关闭板端Ethernet或物理时序验收。

知识问答、软件脚本、实际编译、仿真、实板/仪器各自存evidenceKind和原始回执。四项目实例仅覆盖被选择的范围内子项，claude来源可用相关恢复/工具fixture完成实例，不要求实现或导入泛AI课程。先完成无硬件闭环；外部工具/账号/设备缺失只阻对应分支，不能把记录回放拿去关闭真实测量或烧录验收。任何新生成示例的权利、来源及适用型号须独立核验。

## 6. 许可、私有资源与发行

按逐域/逐文件记录，不以同一磁盘路径或作者名推定统一许可。BMS文档CC BY-SA、code MIT、NASA数据CC BY；STM32根examples/tools MIT、文档CC BY、mcu子域Apache-2.0；kkicad书稿CC BY-NC-SA，builder独立软件授权未明。claude多子项目各自核定，NamiDSH所见MIT不覆盖其他书籍/图片/私有配置。具体版本和原NOTICE见本地盘点，移植前重验。

本地打开与受控构建可以先做；公开复制/衍生/打包必须满足对应许可并保留署名/来源/改动/再许可条件。NC/SA素材、厂商PDF、图像/字体/模型资源、未知来源源码不得直接变为Apache-2.0平台资产。可采用外部项目引用或独立实现；有权利人补充授权时记录具体文件/用途，而非笼统“都是自己的”。

公共Release默认不携带这些目录的原文、模型凭据、用户路径、聊天、训练数据或硬件私有设计。逐项选定已许可的最小样例，复制到独立公开fixture并做来源/内容审查；README只说明支持类型和匿名操作。导出工程组仅含可重绑定元数据，绝对路径默认省略；明确选择include-local也仅用于获授权本地导出，不因此进入公开包。导入不自动信任旧路径/批准/凭据或执行脚本。

### 6.1 工程组导出与重新接入契约

```typescript
interface ProjectIntegrationExportRequest {
  collectionId: string; expectedRevision: number; selectedMemberIds: string[];
  pathPolicy: "omit" | "include-local";
  destination: { kind: "managed-artifact" }
    | { kind: "workspace-path"; projectId: string; worktreeId: string;
        rootRevision: number; relativePath: string };
}
interface ProjectIntegrationExportManifest {
  schemaVersion: 1; kind: "project-integration-metadata";
  displayName: string;
  members: { exportMemberId: string; displayName: string;
    projectKind: "firmware" | "software" | "documentation" | "collection" | "unknown";
    sourceManifestDigest: string; localPathHint?: string }[];
  relationships: { fromExportMemberId: string; toExportMemberId: string;
    kind: "documents" | "example-for" | "tool-for" | "derived-from";
    evidenceDigests: string[] }[];
  omittedFields: string[];
}
interface ProjectIntegrationExportPlan {
  id: string; digest: string; requestRef: ImmutableReference;
  collectionRef: ImmutableReference; memberBindingRefs: ImmutableReference[];
  metadataArtifactRef: ImmutableReference; sourceScopeRefs: ImmutableReference[];
  resolvedDestinationRef: ImmutableReference;
  expectedDestination: { kind: "absent" } | { kind: "existing"; digest: string };
  capacity: { snapshotRef: ImmutableReference; volumeIdentityRef: ImmutableReference;
    estimatedBytes: number; maxBytes: number };
}
interface ProjectIntegrationExportReceipt {
  planRef: ImmutableReference; metadataArtifactRef: ImmutableReference;
  destinationReceiptRef: ImmutableReference;
}
interface ProjectIntegrationManifestRequest {
  source: { kind: "artifact"; ref: ImmutableReference }
    | { kind: "local-file"; path: string; readScopeRef: ImmutableReference };
}
interface ProjectIntegrationManifestInspection {
  manifestRef: ImmutableReference; memberIds: string[];
  requiredMappings: { exportMemberId: string; displayName: string }[];
  warnings: string[];
}
interface WorkspaceProjectIntegrationExchange {
  previewProjectIntegrationExport(request: ProjectIntegrationExportRequest):
    Promise<ProjectIntegrationExportPlan>;
  exportProjectIntegration(command: CommandEnvelope<{ planRef: ImmutableReference }>):
    Promise<OperationReceipt<ProjectIntegrationExportReceipt>>;
  inspectProjectIntegrationManifest(request: ProjectIntegrationManifestRequest):
    Promise<ProjectIntegrationManifestInspection>;
}
```

这些方法属于原WorkspaceService工程子接口。`project.integrate --action export`使用ProjectIntegrationExportRequest→ProjectIntegrationExportPlan，request/plan与外层执行控制按§4；只导出schema定义的JSON元数据，不附源码/知识正文/可执行profile/环境/凭据/旧Approval、scopeRef或OperationEnvelope。exportMemberId只是清单内引用键，不携带原ProjectId或跨根执行权。关系仅包含选中成员之间的边，省略其他成员及受限证据内容；显示名称/path hint也须可披露，不能只删正文留下敏感路径。默认pathPolicy=omit由请求归一明确写入计划；include-local须预览列明披露项，公开Release始终排除。

preview读取当前组/成员revision和权限，生成并封存恰好要导出的元数据Artifact，冻结目的地物理身份、覆盖前态和字节数；只用内部预览缓存，不创建用户目标文件。metadata上限1MiB，超出要求减少选中项或分批，不静默截断关系。execute复核当前读取/撤权、组revision、目的地、容量与同根plan/action，再委托现有Artifact导出服务写临时文件并原子发布。plan.capacity是现有CapacitySnapshot与容量需求，实际StorageReservation/SharedResourceClaim在原OperationId准入时创建，host-task同样沿原HostAuthority和数据生命周期契约；预览不伪造已持有的claim/reservation。缺源/空间、目的地已变或指向输入原稿时拒绝；取消在最终发布前停止，发布后查询返回实际成功回执，不假装已删除文件。崩溃/ACK丢失查询原操作与最终hash，unknown保留资源待核对，不覆盖新文件或重跑。向外部服务发送属于另外的Egress操作，本地导出不含网络上传。

`project.integrate --action import-manifest`使用ProjectIntegrationManifestRequest typed query，无preview/plan；只通过已有Content/File服务在当前授权下有界读取实际JSON（≤1MiB），验证schema、成员ID唯一、关系引用存在、字段限长，封存未信任的清单返回manifestRef及requiredMappings。路径/命令/URL字段不执行、不探测；未知schema版本拒绝，不自动兼容丢字段。操作不注册工程、不读取清单提示目录、不恢复旧权限；localPathHint仅显示为未验证提示，CLI也不自动填成已批准映射。

重新接入必须显式发起新的LocalProjectInventoryRequest：为每个选中exportMemberId填写`importedMapping.members`的selectionId/relativePath，对应roots显式给当前path和当前readScopeRef。服务验证映射唯一、目标位于所选根内、当前根权限/身份，然后执行新的scan；importedMatchesRef只保存新candidateId与原清单键的来源映射/差异，不把旧digest作为当前事实。用户选择本次候选及关系，经过新的ProjectIntegrationRequest→preview→attach；省略的清单成员保留未接入，权限、项目ID、target/工具环境、候选验证状态都重新建立。清单只读解析、显式新scan与注册是三个可分别取消/查看的阶段，不存在自动全盘找同名项目或恢复旧批准路径。

## 7. UI、分阶段与完成判据

工程页提供“接入现有项目”：选择目录→有界盘点→查看子项目/类型/修改状态/缺依赖/许可→选择工程与关系→预览→接入。用户可先完成一个子工程，未选项留待后续；列表把可浏览、可构建、已验证、缺工具、仅教程/片段分开显示。源目录与平台数据根分别展示，主操作默认注册引用。

能力页显示候选来源/版本、接入模式、目标模块、任务相关性、依赖/许可、正常与失败验证、当前状态与限制；移出内容列排除原因，不提供默认启用或一键全部移植。跨项目跳转携带project/target/source revision，不把BMS参数、ATtiny教程、GD32配置或泛AI课文自动注入STM32当前任务。共享知识/长期记忆沿S17显式scope，工程组关系不是共享授权。

E22分四轮，每轮必须有独立出口；不要求一次接入全部目录，也不因完成A就关闭整包：

| 阶段 | 可独立交付的出口 | 必须保留的未完成项 |
|---|---|---|
| A：只读盘点与引用 | 一个从未注册的真实目录经scope核验→scan→preview→attach，重启后可打开；已有根复用、冲突/崩溃/取消与原文件不变通过 | host-task、候选移植、四工程实际运行 |
| B：隔离原生实例 | 先完成host-task接口/固定profile及错误/取消，再逐个完成BMS Python/C、与平台开发相关的NamiDSH Node fixture、KiCad/嵌入式书籍出版及STM32原生adapter；每个已交付分支有独立回执/输入证明 | 未完成范围内profile/工具/许可/设备分支仍开放，泛AI课程不作为默认实例或完成要求 |
| C：逐项能力复用 | 每次只选一个明确获许可候选，完成目标接口、正反例/同输入对照、来源与当前subject验证；清单明确integrated与needs-evidence | 其余候选继续列明状态；不以候选登记或原仓测试代平台实现 |
| D：四项目证据 | 四来源各有所选范围内真实实例及UI/CLI证据；脱敏导出→清单读取→显式映射新scan/attach通过；默认上下文排除泛AI/签到/机场运营且原目录/dirty保留 | 缺硬件/模型等外部条件保留对应AP未通过，不能以host/fixture替代；不恢复已移出项 |

前置按现有E/S任务就绪，构建、资料、硬件分支分别推进；host-task不依赖六类MCU适配器全部通过，固件构建仍走其原adapter。当前只完成设计盘点；实施从HANDOFF第一阶段开始，不为加入四项目跳过Pi/Host/工具箱基线。

AP31.01验证识别/范围/无隐式执行；.02验证注册/dirty/崩溃及不改原目录；.03验证候选移植/实际版本/错误取消；.04验证跨工程图/上下文权限；.05验证许可/导出/公开包排除；.06分别登记四项目实例与剩余缺口。没有实际工程构建/工具运行和平台入口证据时，目录列表不能把这些项标通过。
