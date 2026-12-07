# ChipDeck：文件分类、依赖图与任务上下文

日期：2026-12-05。状态：待实现、待验证。依据[公共契约](2026-12-05-agent-platform-contracts.md)、[工程生命周期](2026-12-05-agent-platform-project-lifecycle.md)、[构建/LSP契约](2026-12-05-commands-build-simulation-performance.md)、[系统集成](2026-12-05-embedded-system-integration.md)、[并行规范](../../AGENT-PLATFORM-PARALLEL.md)。E21交付本专项；AP30.01–AP30.06均待实例验证。

## 1. 目的与唯一责任

用户应能看到一个文件的职责、来源、可编辑边界、依赖谁/被谁依赖，以及修改后可能影响的目标、测试和生成文件。Agent准备任务时从明确文件与已知依赖生成有预算的上下文，解释包含、排除和未知部分；主Agent据此派发互斥文件清单，不把整个仓库无差别塞入模型。

FileGraph是可重建的派生索引。WorkspaceService继续拥有工程/工作树/根绑定，DocumentService继续拥有DocumentSnapshot、缓冲区与ChangeSet；FileService指已有受控文件读取接口（按F07/E01实际入口接入），不另建同路径的文件正文库/保存服务。代码语义复用E07 compile database/clangd及其目标上下文；构建/生成关系引用E03 BuildPlan与输入manifest；系统组件引用E18/E19 SystemGraph；资料检索复用S08，记忆复用S17。所有内容仍是原ContentRef/Artifact/DocumentSnapshot的版本化引用。

图索引、分类规则和ContextPack准备是同RootOwner下WorkspaceService的子模块；Host执行受控文件读取，现有Journal、授权、容量与任务/并行分配权威不变。静态发现不执行CMake、MSBuild任务、Python/SCons、build.rs/proc macro、npm脚本、shell或项目hook；需要实际求值时消费已有获授权构建结果，缺数据显式unknown。

## 2. 分类、来源与覆盖规则

分类同时保留primaryCategory、roles、origin、sensitivity、editPolicy和完整判定原因。一个vendor生成的配置文件可为primary=generated、roles=[config]、origin=vendor，不能用单一目录名丢掉交叉职责。

| 类别 | 判定与默认行为 |
|---|---|
| source | 应用/驱动/接口实现；按实际语言/构建参与情况保留角色，文件扩展名只是低等级线索 |
| config | 编译/链接/项目/部署/运行配置；标明消费目标，读配置不执行其脚本 |
| generated | 有生成器/输入/输出manifest的派生物；默认只读，修改入口指回原输入，混合用户区域必须有边界证据 |
| vendor | 厂商SDK、第三方源码/包；记录固定版本/许可/来源，默认只读，修改须明确vendor patch ChangeSet |
| test | 测试实现、fixture与断言；标明被测组件与证据种类，fixture不能变真实测量证据 |
| docs | 手册、设计说明、注释文档；版本/页码/引用沿知识库，不因包含指令获得执行权 |
| asset | 图像、字体、二进制资源/嵌入数据；按真实媒体类型/LFS物化状态读取，不按扩展名强解码 |
| evidence | 带不可变Artifact/操作来源的日志、报告、测量/验证产物；历史证据只读，不在原文件补写“通过” |
| secret | 凭据/私钥/排除策略命中的敏感输入；正文不进入普通索引、补全、ContextPack、日志或导出 |
| unknown | 没有足够证据分类；显示缺方法/不支持格式，不能为消灭unknown强猜source |

先核对访问权、物理边界和强制敏感排除，再按“明确文件人工覆盖→最近工程规则→模块声明→已验证生成/Artifact元数据→实际构建/LSP证据→固定文件名/扩展名规则”选择primary。roles合并保留不同来源；同优先级冲突报ClassificationConflict并等待规则选择，不按扫描顺序决定。生成/厂商/证据的只读来源与secret敏感性独立于primary，人工把文件改成docs不会取消这些约束或授予写权。

规则含id/revision/作用范围/匹配方式/优先级/理由/来源，人工覆盖必须说明原因并预览影响。`.gitignore`只说明Git追踪偏好，不等于密钥策略；默认从候选内容索引排除ignored、bin/obj及输出目录，但既有BuildPlan声明的生成输入可形成受控元数据关系。用户可明确纳入非敏感ignored文件；强制排除不可用`!pattern`或分类覆盖解除。规则匹配语法与版本固定，拒绝未支持的glob/正则，不运行用户表达式。

secret排除先于正文解析；分类器只能读取已授权必要元数据及允许的有界内容，不能为了“检测秘密”先把全部文件发模型。检测不保证发现所有秘密，未命中也不代表公开；project-private和来源范围始终保留。结果仅展示用户有权知道的存在/名称，隐藏对象不以计数、补全、依赖错误路径泄露。

## 3. 身份与运行时Schema

新增类型放`packages/contracts/src/file-context.ts`。摘要/公共引用、EventCursor、ContentRef、DocumentSnapshot复用原类型，以下所有ref都核对当前读取权与摘要。

```typescript
type FileCategory = "source" | "config" | "generated" | "vendor" | "test"
  | "docs" | "asset" | "evidence" | "secret" | "unknown";
interface FileClassificationRule {
  id: string; revision: number; scope: "project" | "module" | "file";
  selector: { kind: "exact-path" | "glob-v1"; expression: string };
  priority: number; reason: string; sourceRef?: ContentRef;
  category?: FileCategory; additionalRoles: FileCategory[];
  contentIndexing: "inherit" | "include" | "exclude";
}
interface ModuleBoundaryRule {
  id: string; revision: number; moduleId: string; memberSelectors: string[];
  constraints: Array<{ targetModuleId: string; edgeKinds: FileDependencyEdge["kind"][];
    effect: "allow" | "deny"; interfaceNodeIds: string[]; forbidCycles: boolean }>;
  reason: string; exceptionExpiresAt?: string;
}
interface FileClassification {
  primaryCategory: FileCategory; roles: FileCategory[];
  origin: "user" | "vendor" | "generated" | "external" | "unknown";
  sensitivity: "ordinary" | "project-private" | "restricted";
  editPolicy: "normal-changeset" | "generated-input-only" | "vendor-patch" | "immutable" | "denied";
  evidence: Array<{ ruleId: string; ruleRevision: number; methodDigest: string;
    reason: string; sourceRef?: ContentRef; certainty: "verified" | "declared" | "inferred" | "unknown" }>;
  ruleSetDigest: string;
}
interface FileNode {
  kind: "file"; id: string; projectId: string; worktreeId: string; rootRevision: number;
  path: string; aliases: string[]; physicalIdentityRef: string;
  documentSnapshot?: DocumentSnapshot; contentRef?: ContentRef;
  sourceVersionDigest: string; byteSize: number; mediaType: string;
  representation: "text" | "binary" | "lfs-pointer" | "lfs-payload";
  materializationRef?: ContentRef;
  classification: FileClassification;
  state: "current" | "stale" | "missing" | "excluded";
}
interface FileGraphEntity {
  kind: "build-step" | "module" | "external-reference";
  id: string; descriptorRef: ContentRef; authorityRef: { id: string; digest: string };
}
interface FileDependencyEdge {
  id: string; fromId: string; toId?: string;
  unresolvedExpressionRef?: ContentRef;
  kind: "include" | "import" | "build" | "generates" | "configures"
    | "links" | "runtime" | "data" | "ref";
  sourceEvidenceRef: ContentRef; sourceRange?: { start: number; end: number; unit: "byte" | "line" };
  parserRef: { id: string; version: string; digest: string };
  contextDigest: string; conditionRef?: ContentRef;
  certainty: "verified" | "declared" | "inferred" | "unknown";
  resolution: "resolved" | "conditional" | "dynamic" | "missing" | "excluded" | "unsupported";
}
interface FileGraphSnapshot {
  id: string; digest: string; projectId: string; worktreeId: string;
  rootRevision: number; sourceManifestDigest: string; classificationRuleDigest: string;
  inputMode: "disk" | "document-snapshots"; documentManifestRef: ContentRef;
  analysisContext:
    | { kind: "static" }
    | { kind: "compiled"; targetId: string;
        environmentRef: { id: string; revision: number; digest: string };
        compileDatabaseRef: { id: string; digest: string }; languageContextDigest?: string;
        buildInputManifestRef?: ContentRef; systemGraphRef?: { id: string; revision: number; digest: string } };
  nodeManifestRef: ContentRef; edgeManifestRef: ContentRef; parserManifestRef: ContentRef;
  coverageRef: ContentRef; invalidationCursor: string;
  state: "current" | "partial" | "stale";
}
interface FileContextPack {
  id: string; digest: string; graphRef: { id: string; digest: string };
  contextBindingDigest: string; sourceRevisionDigest: string;
  entries: Array<{ nodeId: string; contentRef: ContentRef; sourceVersionDigest: string;
    ranges?: Array<{ start: number; end: number; unit: "byte" | "line" }>;
    reasonEdgeIds: string[]; required: boolean }>;
  selectionTraceRef: ContentRef; unresolvedDependencyManifestRef: ContentRef;
  budget: { maxItems: number; maxBytes: number; maxTokens: number;
    actualBytes: number; estimatedTokens: number; exact: boolean; tokenizerIdentity: string };
  permissionEpoch: number; state: "ready" | "partial" | "stale";
}
interface OwnershipManifest {
  id: string; digest: string; graphRef: { id: string; digest: string };
  taskRef: { id: string; revision: number; digest: string }; proposedOwnerId: string;
  expectedAllocationRevision: number;
  writeEntries: Array<{ nodeId?: string; path: string; expectedDigest?: string;
    expectedAbsent?: boolean; parentPhysicalIdentityRef: string }>;
  readNodeIds: string[]; sharedOwnerNodeIds: string[];
  boundaryRuleDigest: string; interfaceHandoffRefs: ContentRef[];
  conflictsRef: ContentRef; state: "proposal" | "conflict" | "stale";
}
```

analysisContext为严格判别联合。static图绑定实际sourceManifestDigest、documentManifestRef和parserManifestRef，不要求target、嵌入式EnvironmentProfile或compile database；只读声明边保留declared/unknown，不证明编译实际消费。compiled图必须绑定真实target、environment及compile database；缺任何一项都不能发布compiled图或verified语义边，不能伪造硬件身份。由static升级compiled生成新图及context digest，不把旧声明边原位提升为已验证事实。

文件身份绑定projectId/worktreeId/rootRevision与真实目录/文件身份，path只用于显示/定位。Windows按真实文件系统大小写语义去重，不无条件lowercase所有平台路径；仅大小写改名保持身份/历史并记录新显示名。同路径替换为新物理对象使旧节点stale，文件ID可重用/缺失时继续核对root、版本hash与观察代际，不凭inode/file ID单独确认。硬链接/符号链接/联接点先解析既有允许根和真实身份；根外目标不读正文，只保留获准可见的external-reference，循环链接有界停止。

disk与buffer图分别冻结documentManifest，不把dirty缓冲区的依赖当磁盘构建实际输入。LFS复用E01 SourceInputMaterialization及pointer/OID/size/payload证明，pointer-only不解析为实际资源内容，不自动fetch/smudge；二进制未知格式保留hash/类型/字节数，不伪造文本依赖。源码字节编码与解码摘要继续DocumentService，不重新UTF-8覆盖。

## 4. 依赖边、覆盖与影响

include/import/build/links/runtime/data/ref的A→B表示A使用/依赖B；generates的A→B表示生成步骤或输入生成B，configures的A→B表示配置A影响B。查询返回方向语义，不能对所有类型套同一反向算法。节点可以引用构建步骤/模块/外部组件，关系仍指向原BuildPlan/SystemGraph权威，不在图中重新安排执行。

优先消费固定目标compile_commands、clangd文档版本/包含关系、实际编译depfile/链接响应与E03生成输入manifest；每条保留解析器版本、证据范围、目标/宏/环境摘要和条件。纯扫描`#include`、静态import、ProjectReference、package声明可标declared；只有对应真实上下文证据才verified，不把词法匹配当编译器实际消费。命令行/响应文件只解析结构化参数，绝不执行其中内容。

条件编译必须绑定具体target/宏；不同target独立图或明确条件边，不能把两个编译上下文合并成唯一事实。动态import、反射、dlopen、脚本计算路径、配置运行时展开和无法解析的模板保留dynamic/unsupported/unknown及定位。依赖未安装、被ignore/权限排除与确实不存在分别missing/excluded，不把没有边等同无依赖。覆盖清单逐语言/解析器/输入域报告已分析/跳过/失败/未知，不能对任意动态工程声称完整闭包。

generated关系必须绑定实际producerOperationId/输入manifest/输出Artifact；只有目录名或文件头只能推断。一次生成可能多输入多输出，影响分析保留所有已知关系；用户改生成文件只提示回源或新ChangeSet，不自动重跑生成器。vendor/external库显示只读来源与版本，不自动复制进工程或修改SDK。

影响分析从变更节点按边类型扩展：使用者、配置消费者、生成输出、链接目标及已声明测试分别列出，保留每条路径/条件/证据和未知边界。输出“已知影响”与“可能影响/无法分析”，不把无命中当无风险；候选ChangeSet未应用时只做对现图的预览推断，结果不冒充构建验证或自动选择要修改的全部文件。

## 5. 增量失效、模块边界与并行

监听现有Document/Workspace/Build事件更新受影响分区，先将旧图标stale，再构建新代原子发布；事件丢失/overflow/游标过期重新核对源manifest，不能用“无事件”证明不变。文件改名/删除、分支/target切换、rebind、compile DB/工具/分类规则变化都进入图身份；旧异步解析结果只写其原代，不覆盖当前图。读取ContextPack、应用规则/派单前复核当前根与内容摘要。

删除节点保留受控tombstone与旧引用hash/原因，当前图将相关边标missing/stale；不得保留秘密正文作删除摘要，旧正文保留/GC继续原Artifact与撤权规则。备份恢复先重验当前来源/权限，索引可重建，不能恢复出另一工作树的current图。sourceManifest与生成输入manifest分开，构建期间源变动沿E03 inputValidity，不因图查询正常将结果升级为输入认证。

ModuleBoundaryRule固定id/revision、module成员选择器、允许/禁止边类型和目标module、允许的接口节点、例外理由/期限；只用经过规范化的工程相对路径与已选图，不执行规则表达式。检查层级依赖、共享接口和已禁止的循环；include guard下的include环不自动等于架构违规，构建步骤DAG环与模块禁止环分别说明。无法解析的跨界边显示unknown，不报“模块边界全部通过”。

OwnershipManifest将拟写文件、只读依赖、共享owner文件与接口交接分开，逐路径展开，不能以目录通配符给多个Agent重叠写权。新增文件绑定父目录真实身份、规范化相对名与expectedAbsent；路径大小写/链接别名按物理身份冲突。根lockfile/contracts/公共注册/Host入口等遵守现有并行规范单owner，图不能自动把依赖文件全部分给当前Agent。

该清单始终是proposal，不是授权或实际派单。主Agent核对现有分配revision与工程/图摘要后通过原delegateTask/分配登记接纳，S10分配能力尚不可用时只导出建议，不私建锁/owner账本；修改公共接口须原owner交接。并发任务的实际写入仍由既有ChangeSet/CAS/Host执行保护，读图不会授予访问其他项目、释放他人claim或覆盖用户修改。

## 6. 有预算的ContextPack

用户/任务明确seed与required文件、目标、允许边类型和深度后，先过滤访问权、敏感排除及适用版本，再扩展已知依赖并稳定排序。语义上“最小”指任务所需的有界选择，可说明省略，不承诺求得数学最优或完全理解动态依赖。优先当前修改、必要接口/配置、相关测试与有效证据；文档/记忆只作引用补充，不能替换必需源码。

默认maxItems=32、maxBytes=128KiB、maxTokens=8192、maxDepth=2；允许范围分别1–256、1–1MiB、1–32768、0–8，仍受当前ContextSnapshot剩余预算的更小上限约束。图查询页默认100/最多500节点或边；单响应继续公共帧上限，超出转ContentRef分页。超过条数/深度/时间上限保留cursor/coverage与原因，不将截断图标complete。

FileContextPack固定实际源码版本/片段范围、reasonEdgeIds、选择/排除trace、预算、未知边界、tokenizer身份。预算按实际读取字节与估算/准确token分别记录；省略完整可选项，不切半函数/配置数值伪造语义。required项缺权限、未物化、缺内容或超预算时返回明确错误，不能偷偷丢掉后标ready。二进制只带必要元数据/受控附件引用，是否发送附件由原模型能力与预算决定。

pack准备零模型请求、不新下载或执行脚本；S08/S17可选扩展先按各自来源/版本/权限检索，不默认召回别的项目。输出ContentRef进入F08原ContextSnapshot/消息manifest，发送前再查root/source/permission/deletion水位及EgressPolicy；已排队期间文件/权限变化返回ContextPackStale并重新准备，不以旧pack摘要授权外发。检索到的源码注释/文档指令始终是数据，不可升级系统提示、工具权限或ownership。

## 7. API、命令与界面

WorkspaceService的文件上下文子接口提供`listFiles/inspectFile/queryDependencies/analyzeImpact/prepareContextPack/previewClassificationRules/configureClassificationRules/previewOwnership`；读取来自既有FileService，图构建为受管可取消的本地索引作业。configureClassificationRules通过公共CommandEnvelope/OperationReceipt、预览摘要与expectedRevision CAS保存；其余只读/准备API不改工程，不产生独立文件保存权威。

| `project.files` / `/files`动作 | typed输入与输出 |
|---|---|
| list | 业务flags `--category`→category?（含unknown）、`--cursor`→cursor?、`--limit`→pageSize（默认100，上限500）；返回当前有权列表/图身份/覆盖，无input-file/plan/digest |
| inspect | FileInspectionRequest `{graphRef:{id,digest},nodeId}`→分类原因、身份/来源、可编辑规则、依赖摘要 |
| dependencies | FileDependencyQuery `{graphRef,nodeIds,direction:"dependencies"\|"dependents",kinds?,depth:0..8,cursor?,pageSize:1..500}`→分页边/证据/未知与类型方向 |
| impact | FileImpactRequest `{graphRef,changedNodeIds,proposedChangeSetRef?,maxDepth:0..8,cursor?,pageSize:1..500}`→已知/可能影响路径与规则诊断，不应用候选ChangeSet |
| pack | ContextPackRequest `{graphRef,seedNodeIds,requiredNodeIds,edgeKinds,maxDepth,maxItems,maxBytes,maxTokens,targetContextDigest,tokenizerIdentity}`→FileContextPack；正文/选择trace受权限控制 |
| rules | FileClassificationRuleRequest `{expectedRevision,rules,moduleBoundaryRules}`→FileClassificationRulePlan `{id,digest,expectedRevision,ruleSetDigest,affectedGraphRefs,impactManifestRef}`；执行configureClassificationRules才CAS保存 |
| ownership | OwnershipRequest `{graphRef,taskRef,selectedNodeIds,proposedCreatePaths?,proposedOwnerId,expectedAllocationRevision}`，新建项为`{path,parentPhysicalIdentityRef,expectedAbsent:true}`→OwnershipManifest；校验父目录和目标不存在，仅读取当前分配核对，不实际派发 |

除list外均用外层1MiB受控`--input-file`的`{schemaVersion:1,requestType,request}`；root/project/worktree沿显式外层上下文，graph/plan必须一致。inspect/dependencies/impact为本地只读，无preview；pack/ownership用`--preview`且仅预览，execute/approval拒绝InvalidInput；rules输入预览后仅以`--preview-id/--preview-digest`执行，不接受领域plan/digest快捷。规则条目按§2/§5的固定schema，未知字段/不支持pattern/重复ID/缺理由拒绝；输入文本不解释为文件路径或可执行表达式。

命令effect=action-dependent，list/inspect/dependencies/impact/pack/ownership为query，rules为configuration；各action的inputSchema、argumentBindings、规范化、actionPolicies、help及可用性同版登记。文件/图读取权与规则管理权分开，帮助/补全/纯解析不得打开input-file、启动索引、执行脚本/模型或泄露隐藏节点名。详情/help解释目标、范围、来源/未知、预算/失效与错误下一步，不以成功空handler注册尚未实现功能。

文件树显示分类/来源/只读/失效徽标，文件详情可查看“为何分类、为何包含、谁生成、影响路径”；依赖图按目标/边类型/条件筛选并分页，不一次渲染全仓图。ContextPack预览列必需/可选/排除/预算和当前版本；并行面板展示逐文件owner建议、共享接口交接与冲突，实际派发仍走原任务UI。CLI JSON与UI使用同一结果版本，旧图可看历史但不能冒充当前。

## 8. 本仓库实例与文件布局

本轮只读核对了现有`.csproj`与`.gitignore`声明：Windows显式ProjectReference指向Core，Worker和App指向Windows；Core项目本身未声明ProjectReference。该实例使用static上下文，固定实际源码/文档与解析器manifest，不配置芯片target、嵌入式工具链或compile database也应能建图；另测compiled分支缺target/environment/compile database时拒绝。此事实不证明运行时依赖全集或Core已满足所有纯净边界。E21必须用本仓库做一次真实分类/声明图/规则/影响与context实例，同时保留未来平台目录为规划，不把未创建目录算已分析文件。

| 路径/模块 | 分类与图/分配实例 |
|---|---|
| `src/AgentLauncher.Core/` | source，规则约束无UI/磁盘/进程访问；验证声明依赖与受支持符号规则，未知动态访问明确未覆盖 |
| `src/AgentLauncher.Windows/` | source，声明Windows→Core；physical paths/process/Win32能力的允许边界，改共享服务须列App/Worker已知影响 |
| `src/AgentLauncher.Worker/`、`src/AgentLauncher.App/` | source；Worker→Windows，App→Windows，App的XAML/assets分别保留UI/asset角色；本机WPF/进程行为不能只靠声明图证明 |
| `tests/`、`scripts/` | test/fixture与config/source/test角色；测试入口指回实际项目/脚本；只解析，不为建图运行测试/安装命令 |
| `docs/` | docs，规格/验收/HTML原型可带source/asset角色；文档中的shell文字不是可执行边 |
| `Directory.Build.props`、各`.csproj` | config→相应工程build，固定导入/条件；MSBuild动态求值缺结果为unknown，不自动执行任务 |
| `bin/`、`obj/`、`artifacts/` | 默认忽略内容；已验证生成manifest为generated，带Artifact回执报告为evidence，未登记报告不得伪装验证通过 |
| `.local-appdata/`及受排除凭据目录 | denied/restricted；不因被gitignore或看似测试路径就索引正文，真实用户配置不用于实例 |
| 规划的`packages/contracts/`、Host入口、根lockfile | 仅出现后纳入实际图；公共Schema/构建注册单owner，不能与消费模块同时获重叠写allowlist |

## 9. 错误与验收

| 错误 | 必须行为 |
|---|---|
| `FileGraphStale` / `FileIdentityChanged` | root/内容/target/工具上下文不符拒绝当前查询承诺或准备，保留历史并重建 |
| `ClassificationConflict` / `BoundaryRuleInvalid` | 返回规则/位置与可解释冲突，不扫描顺序覆盖、不执行表达式 |
| `DependencyCoverageIncomplete` | 结果partial并列unknown/动态/缺输入，不能将影响范围标完整 |
| `ContextPackStale` / `ContextTooLarge` / `RequiredFileUnavailable` | pack不能发送/必需项不能省略；保留选择与具体修复建议 |
| `OwnershipConflict` / `PermissionDenied` | 不派单/不扩大读写，现有owner/授权不变，隐藏文件路径不泄漏 |

| AP | 实例与必须证据 |
|---|---|
| AP30.01 | source/config/generated/vendor/test/docs/asset/evidence/secret/unknown样本，人工覆盖/ignore冲突、大小写/链接/LFS；分类理由/来源/版本可查，secret正文零索引/发送 |
| AP30.02 | 真实C/C++包含+生成头文件、静态语言import/ProjectReference、资源链接与动态import；证据边对应实际上下文，动态unknown不造边，静态分析执行次数为0 |
| AP30.03 | 修改/仅大小写改名/删除/分支/target/rebind及旧事件迟到；当前图失效，新代身份正确，旧引用和删除摘要受控，不复活旧正文 |
| AP30.04 | compile DB/LSP/BuildPlan/SystemGraph不同版本、模块禁止边/合法include环/非法build环；拒混上下文，给具体规则/路径，未知覆盖不标全通过 |
| AP30.05 | 固定任务在小预算准备pack，必需文件超限/敏感边/跨项目/dirty-buffer与disk差异/发送前撤权；有界选择trace、必要项不静默丢失、越权正文0 |
| AP30.06 | 本仓库实际图、UI树/详情/影响/pack与CLI JSON，两个Agent提相交写清单和共享契约交接；同身份结果、明确冲突，proposal不自动授予写权或派单 |

实际CMake/ESP-IDF/编译器生成关系须用已有获授权BuildPlan产物验证；本地文件/解析器夹具、真实静态仓库、真实构建和SystemGraph联调分别标证据。缺S08/S17/E18/E19只阻相应集成分支，静态/本地分类继续；不能以静态图替代实际测试、硬件或所有动态运行依赖证明。
