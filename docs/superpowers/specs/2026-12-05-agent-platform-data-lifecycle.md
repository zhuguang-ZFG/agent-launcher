# Agent 平台：数据一致性、容量与后台唯一所有者

日期：2026-12-05。状态：待实现、待验证。依据[总 spec](2026-12-05-embedded-agent-workbench-design.md)与[接口契约](2026-12-05-agent-platform-contracts.md)，补充其第3、5、10节。适用后台工作区、Pi会话、Host操作账本、知识索引、产物、设置和备份；不新增云同步或远程多用户产品范围。

[记忆专项](2026-12-05-agent-platform-memory.md)的MemoryService是同一RootOwner内记忆记录/策略/集合/MemoryForgetLedger的唯一写者；user/shared记忆限同一dataRoot与principal权限域，不创建跨根同步或第二公共状态库。memory writer复用本文件的checkpoint、容量与清理服务。

本规范不改变现有许可、授权或CPU/内存策略。容量规则管理实际磁盘占用；备份/恢复、清理、服务接管按既有授权范围执行。新入口必须共用相同契约，不能为GUI、CLI、托盘各建一套状态。

## 1. 共同身份与服务

`DataRootIdentity`包含schemaVersion、rootId、canonicalPath、volumeIdentity与realPathIdentity。路径字符串相同不证明目录身份相同；大小写、联接点和挂载变化均按平台真实路径规则核对。路径改绑后重新预览，不沿用原锁或删除范围。

```typescript
type BackupSourceLocator =
  | { kind: 'catalog'; backupId: string }
  | { kind: 'external'; manifestPath: string };
interface BackupPreviewRequest {
  scope: BackupScope;
  target: { path: string };
}
interface RestorePreviewRequest {
  source: BackupSourceLocator;
  target: { path: string };
  externalRefMapping: Array<{ externalRefId: string; targetPath: string | null }>;
}
interface DataLifecycleService {
  previewBackup(request: BackupPreviewRequest): Promise<BackupPlan>;
  createBackup(command: CommandEnvelope<{ planId: string; planHash: string }>): Promise<OperationReceipt<BackupReceipt>>;
  previewRestore(request: RestorePreviewRequest): Promise<RestorePlan>;
  restore(command: CommandEnvelope<{ planId: string; planHash: string }>): Promise<OperationReceipt<RestoreReceipt>>;
  capacity(rootId: string): Promise<CapacitySnapshot>;
  previewCleanup(rootId: string): Promise<CleanupPlan>;
  cleanup(command: CommandEnvelope<{ planId: string; planHash: string }>): Promise<OperationReceipt<CleanupReceipt>>;
}
interface HostDirectoryService {
  discover(root: DataRootIdentity): Promise<OwnerDescriptor | null>;
  connectOrStart(root: DataRootIdentity): Promise<OwnerConnection>;
  inspectRecovery(root: DataRootIdentity): Promise<OwnerRecoveryPlan>;
  recover(command: CommandEnvelope<{ planId: string; planHash: string }>): Promise<OperationReceipt<OwnerRecoveryReceipt>>;
}
```

上述类型均由`packages/contracts`提供运行时Schema，使用公共OperationId、错误和事件游标。预览只查询、冻结范围；新执行前核对计划摘要、目录身份和当前权限epoch。同OperationId历史查询先做身份/结果读取授权，再按公共契约第10.1节核对原冻结requestDigest，不用当前epoch重算旧计划。服务方法不接收任意shell命令。

`target.path`分别指本次备份目录或恢复根/staging的明确目标；自动升级也由调用方显式传入，不能临时改用默认盘。请求中的路径只是定位输入，身份由原服务核验。两类计划共用`DataTargetIdentity`：`empty-directory`冻结canonicalPath、volumeIdentity、realPathIdentity及expectedEmpty，不要求普通用户目录拥有业务revision；`owned-staging`除物理身份外冻结ownerOperationId和expectedRevision，只能沿原服务核对的操作归属使用；`pending`冻结规范目标路径、最近已存在祖先的卷/目录身份、剩余规范相对路径及expectedAbsent。后者复用[发行专项§3.2](2026-12-05-github-distribution.md#32-命令行安装器独立交付与操作契约)的待创建目标规则，不伪造目标fileId、rootId或既有revision。预览不创建备份目录、恢复业务根、活动RootOwner或执行claim；冻结计划保存沿原预览存储。已存在目标仅接受上述空目录或原服务拥有的合法staging，不覆盖已有备份、活动数据根或其他目录内容。

`catalog`在当前读取授权下解析已有备份记录；`external`直接按用户给出的本地manifest路径读取，其所在目录为相对文件清单的边界，不要求先在本机catalog登记或启动来源RootOwner。外部manifest的backupId/sourceRootIdentity只是来源声明，不能授予跨账户读取权或活动身份。两种来源均冻结实际manifest/文件身份与摘要、备份包含/排除范围及当前读取授权引用；读取清单和正文仍受当前授权、大小/条目上限及路径穿越/联接点校验约束。`externalRefMapping`按manifest中的externalRefId指定新位置，`null`明确保留缺失；重复/未知ID拒绝，未映射项也作为缺失展示，不按旧绝对路径自动补读。服务冻结映射目标的实际身份、内容版本/摘要及读取授权；选择或修正映射后重新预览，不能编辑已批准计划。

新执行在原writer/HostAuthority协调范围复核备份源根/范围或恢复来源摘要、目标物理身份及对应分支的expectedEmpty、ownerOperationId/expectedRevision或expectedAbsent、映射及当前权限，以CAS和公共§10.1持久边界登记原OperationId、冻结计划与目标创建意向后才写入。空目录核对不伪造revision；准入后到写入期间仍保护实际目标，出现外来内容不得覆盖或重新当空目录使用。在线备份的内容一致点仍在第2.2节取得，不能把预览时读取几份活动文件当checkpoint。恢复新根的rootId/restoreGeneration绑定与原操作定位在该协调记录持久化；创建后核对实际目录身份再登记可用根，不能因另一进程抢先创建或换联接点而接管它。备份的backupId→完整manifest位置、恢复的OperationId→目标根/generation映射均由原操作记录恢复，catalog只是可重建投影；不得复制外部catalog或另建安装/恢复Journal。创建/映射写出中断按原操作核对，未知不重复建根；同OperationId查询仍优先返回原回执，不因源盘已拔出而重读来源或重做恢复。

## 2. 跨服务备份的一致恢复点

### 2.1 必需字段

| 实体 | 最少字段与含义 |
|---|---|
| BackupScope | rootId、selectedDomains、selectedProjectIds、sourceInclusion、externalReferencePolicy；用户源代码默认作为外部引用，选择包含时明确列范围 |
| BackupPlan | id、operationId、sourceRootIdentity、scope、writers、consistencyMode、estimatedBytes、targetIdentity（第1节empty-directory/owned-staging/pending）、sourceReadAuthorization、permissionEpoch、expiresAt、planHash |
| WriterCheckpoint | writerId、schemaVersion、generation、cursor或journalCommitId、immutableFileRefs、dependencyRefs、flushAcknowledged |
| BackupManifest | id、formatVersion、product/runtime版本、sourceRootIdentity、scope及excludedScopes、consistencyMode、checkpointSet、files相对路径/hash/size、externalRefs、credentialRefs、excludedDependencies（不可移植受保护材料的引用/原因/缺失与重绑要求）、permissionSnapshotDigest、createdAt、manifestHash |
| BackupReceipt | backupId、state、completeManifestHash、verifiedBytes、excludedScopes、warnings、diagnosticId |

`consistencyMode`为`barrier`或`verified-checkpoints`。barrier由全部参与写者进入短暂写入屏障、flush并返回检查点；verified-checkpoints要求每个写者提供可固定的不可变代与跨写者依赖，能够证明恢复所需内容位于备份集合，外部及不可移植依赖则按下述规则明确分类。只复制若干正在变化的JSON/SQLite/Pi文件不满足任一种模式。

Pi SessionManager检查点必须绑定会话文件的有效记录边界与摘要；追加写在屏障后继续时，备份只复制检查点范围。若SDK不能安全固定该范围，则等待该会话受控空闲/暂停写入。不能强杀运行任务制造“在线备份”，也不能用聊天导出替代Pi会话文件。

操作账本检查点、产品会话索引及Pi检查点之间有明确依赖：索引不能引用未包含的会话/产物记录；会话中工具结果不能脱离相应操作记录；知识引用绑定完整IndexGeneration及来源版本。可重建缓存可排除，但manifest声明重建要求，不能把引用源内容也误当缓存。

公共契约§14.1的`ProtectedConfigurationPreimageRef`属于明确不可移植的credential/external dependency：Journal保留不可执行的引用、原操作关系与脱敏历史，manifest在`excludedDependencies`列保护绑定、排除原因、缺失/重绑要求及精确回滚受限，普通备份不复制该前像的秘密正文或保护密文。依赖闭包检查认可这一声明的外部依赖边界，不因其正文不在包内而阻止普通历史备份committed；不得用此分类排除本应包含的会话、操作回执、证据或撤权/删除记录。源机器受保护材料仍受原操作与回滚窗口的pin约束，备份完成或新根恢复都不解除原pin。

memory检查点同时包含记录版本/当前指针、策略与集合revision、MemoryRecallSnapshot来源依赖及ForgetLedger删除水位；会话中的记忆引用必须有对应版本或显式内容已删除的受控引用。记忆向量索引可重建，tombstone/撤权记录不能作为缓存省略。

### 2.2 状态与提交点

`planned → waiting-for-checkpoint → copying → verifying → committed`；失败为`failed`，取消为`cancelled`，进程丢失为`interrupted`。只有全部文件摘要、依赖闭包及必需检查点校验通过，才能原子发布完整manifest并标`committed`。

复制写入独立staging目录。备份目标不能位于本次递归备份范围内；同卷/异卷均重新核对容量与目标身份。中断文件和不完整manifest不进入可恢复列表，可诊断或继续同一冻结计划；源检查点无法继续固定时重新预览。

等待屏障有超时与受阻原因，UI显示哪个写者尚未就绪。不能暂停的采集/模型任务可按已授权范围等待结束，或排除并显式降低备份范围；不得静默遗漏后宣称全量成功。跨服务提交不是跨文件系统的万能事务。

备份不包含令牌、明文登录文件或可直接复用的活动执行权；只记录CredentialRef及重绑定要求。必要加密数据是否可移植按凭据存储能力声明，不能承诺DPAPI密文在另一机器/用户可解密。

#### P1 工作台进程内备份

- **范围**：仅同一工作台进程拥有的 P1 写者；不新增 Host 管道命令，也不把导入的历史记录当作执行授权。
- **入口**：`createWorkbenchWorkspace({ …, backup })` 显式启用 `previewBackup(request): BackupPlan` 与 `createBackup({ planId, planHash }): BackupReceipt`。两者同步执行；预览保存冻结计划，不创建目标。
- **来源**：调用方提供已打开的工作区、会话事件和内容库，以及已核验的物理数据根身份。固定 `<dataRoot>/sessions` 为 Pi 存储；不将代理配置或备份状态目录纳入该目录。备份与停止复用同一 F05 账本，不能再另传账本。
- **拒绝**：未配置备份为 `CapabilityUnavailable`，已关闭为 `StorageUnavailable`，根已排空或正在排空为 `ResourceBusy`；异根写者、物理根漂移或异根计划为 `OwnerIdentityMismatch`，Pi 会话目录丢失或被替换为 `BackupCheckpointUnavailable`，目标位于源根内为 `InvalidInput`，已预览的目标身份变化为 `PreviewStale`。
- **正反例**：正常用空目录或待创建的根外目标生成五写者清单；未配置时工作台会话功能不变。另一根读取同一状态目录的计划也不能用自己的写者执行它。
- **回归**：对实际 Pi 对话和封存内容比较备份字节；覆盖跨根来源、待建目标经联接点回到源树、已冻结会话目录被替换，以及调用停止后新备份零写入。
- **路径规则**：不要按用户输入的路径字符串判断目标在根外。对待创建目标，先解析最近已存在的物理祖先，再拼接剩余相对路径，冻结并复核实际目标。

### 2.3 恢复与权限处理

| 实体 | 最少字段与含义 |
|---|---|
| RestoreSourceSnapshot | locator、manifestPathIdentity、backupId、backupManifestHash、文件清单摘要/各文件身份与hash、scope及excludedScopes、currentReadAuthorization；catalog与external均解析为同一冻结来源 |
| RestorePlan | id、source（RestoreSourceSnapshot）、targetIdentity（第1节empty-directory/owned-staging/pending）、requiredVersions、externalRefMapping（含resolved身份/摘要或missing）、credentialRebinds、currentPolicyDigest、permissionEpoch、conflicts、expiresAt、planHash |
| RestoreGeneration | id、sourceBackupId、newRootId、newStreamEpochs、importedCheckpointSet、reconciliationState、createdAt |
| RestoreReceipt | operationId、generationId、state、restoredDomains、missingRefs、requiresRebind、quarantinedRecords、diagnosticId |

默认恢复到新数据根或当前根之外的隔离staging。顺序为`preflight → staging → verify → reconcile → ready-for-activation → activated`；冲突/依赖缺失为`blocked`，失败保留原根。原根切换仍使用公共CutoverPlan，不能因恢复操作已成功就自动关闭旧服务。

preflight核对格式/schema/所需runtime版本、完整manifest、文件摘要、依赖闭包、路径穿越/联接点与目标容量。未知未来schema或缺失关键源/产物时停止相关域恢复；不能悄悄新建空数据补齐。未包含的外部工程/资料必须按冻结映射重新验证，不能按旧绝对路径自动读取其他对象。

已声明排除的受保护前像只恢复为不可执行的历史引用，缺少原保护材料不使其余完整历史无法读取；RestorePlan/Receipt保留缺失与重绑定要求，不将普通恢复宣称为原配置精确回滚。后者仍须原Host凭据服务中的保护材料、当前授权/撤权核验与目标CAS，按公共§14.1独立核对；另一账户不能以新CredentialRef或脱敏内容重造原字节，材料不可用返回CredentialRebindRequired。此规则不恢复原迁移的执行权，也不释放源机器原操作/pin。

恢复创建新的generation和事件epoch。旧`running`、DeviceLease、进程claim与Approval只是历史记录，不能导入为可执行权；活动操作进入待核对/interrupted，按当前Host事实处理且不自动重发。旧epoch的UI/CLI请求和回调不影响恢复根。

恢复的授权快照只用于解释历史，后续执行核对当前权限与撤权记录；同根历史撤权不得被旧备份回滚。新机器/新用户无法确认当前授权时，相关资料使用及外发保持受限，明确重新绑定。凭据解密失败返回`CredentialRebindRequired`，不能以空密钥覆盖原引用。

Pi内容、摘要和检查点仍遵守来源撤权规则；无法可靠剥离的旧上下文只能受控查看或创建干净会话，不能因为恢复成功重新获得发送权。恢复后新增记录与原数据分开保存，回退不能抹掉新任务或用量。

恢复记忆先按originStoreId取得当前MemoryForgetLedger与撤权水位，合并单调tombstone后才建立可召回状态；当前删除水位的控制锚位于可切换restore generation之外，不由旧备份覆盖。跨机器/新根无法验证最新水位时该域保持隔离历史并返回MemoryDeletionStateUnavailable；旧备份自身cursor不能证明备份后没有遗忘。更换rootId、重新导入或重建索引不能复活已删记忆；具体范围/清理回执按记忆专项§8。

正常例：停止写入屏障后取得Pi记录边界、Journal提交号及知识代际，复制验证，在新根恢复为只读历史，重新绑定模型后显式创建新尝试。

坏例：先复制Pi文件，再复制已经多出一次烧录结果的索引；恢复时发现缺依赖必须拒绝该恢复点，不能显示“恢复成功”并重新烧录补记录。

位置正例：显式选择预建的异卷空备份目录，以物理身份和expectedEmpty核对后取得committed manifest，不要求它有业务revision；将完整备份复制给另一Windows账户，该账户用`external`路径预览，无本机catalog记录仍可校验，显式重映射已搬移工程，选尚不存在的新根，执行后读取原会话/证据。Journal中受保护配置前像仅作为已声明排除的历史引用，普通备份完整而精确配置回滚不可用，源机器原pin保留。映射缺失与凭据重绑定按原限制显示；预览期间新根尚未创建。

位置反例：预览后同一路径被替换为另一份manifest、工程映射内容变化，或目标祖先变成联接点/目标被抢先创建/空目录出现外来内容，执行前必须拒绝；不能套用旧planHash、回退到来源旧路径或覆盖新出现的内容。来源/映射内容变化为`SourceChanged`，目标身份/空状态/归属/revision/存在性或计划期限变化为`PreviewStale`，当前读取/写入授权丢失为`PermissionDenied`；坏manifest/未声明排除的必需依赖缺块为`StateCorrupt`，非法locator/重复映射为`InvalidInput`。已有catalog查不到ID只报该来源不可定位，不偷偷扫描其他账户；外部备份没有catalog记录本身不是错误。同op不同冻结请求按公共`OperationConflict`处理，已派发后的失败保留真实阶段和恢复记录。

## 3. 容量准入、保留与磁盘故障

### 3.1 容量与保留对象

| 实体 | 最少字段与含义 |
|---|---|
| CapacitySnapshot | hostAuthorityId、authorityEpoch、volumeIdentity、freeBytes、observedAt、reservedBytes、controlReserveBytes、state、blockedProducers |
| StorageReservation | id、rootId/restoreGeneration/operationId、hostAuthorityId、authorityEpoch、volumeIdentity、purpose、estimatedBytes、maxBytes、consumedBytes、expiresAt、state |
| RetentionPin | id、artifactOrGenerationId、reason、ownerRef、dependencyRefs、createdAt、releaseCondition |
| CleanupPlan | id、rootIdentity、candidateRefs、hashes、bytes、pinSnapshotRevision、activeReaderRevision、excludedRefs、permissionEpoch、planHash |
| CleanupReceipt | operationId、planHash、removedRefs、retainedRefs及原因、reclaimedBytes、interruptedRefs；公共回执是执行终态权威 |

容量状态为`normal / low / write-blocked / recovering`。freeBytes是有时间戳的实际观测；逻辑预留协调本产品多生产者，不能保证外部程序不占磁盘。按第4节共用HostAuthority与物理卷汇总所有已接入数据根、暂存、备份和导出，而非每根/每模块分别读取同一剩余空间后放行；未建立共同仲裁的另一SID实例不得宣称跨账户预留已协调。

开始采集、索引、仿真trace、构建产物复制、备份或大导出前估算/限制最大写入并登记预留；无限输出不可准入。reservedBytes表示已承诺但尚未实际消耗的额度，已写内容反映在freeBytes中，不能重复扣减；准入需从当前freeBytes减去未消耗预留、控制保护空间与低水位。运行中按批次增长或停止，释放只对应未使用部分；expiresAt不自动释放仍活动/effect-unknown生产者的额度，必须先核对其停止或缩减写入范围。maxBytes限制持久化及必要缓冲，不能停止写日志却无限堆内存。

P0固定可配置的磁盘低水位、控制空间预留和批次大小，记录实际值与测试机器。低水位拒绝新的大写入并对正在运行的生产者请求受控停止；读取既有数据、取消、查询和恢复诊断仍应可用。此处不增加CPU/内存使用率启动限制。

### 3.2 取消与回执不能被大输出挤死

Host为操作账本/恢复标志与控制回执保留独立受保护的写入预算；必要时使用预分配控制文件等可实际验证的措施。普通日志、波形、缓存、staging不能消费此预算。只声明“保留N字节”而没有写入失败场景证据不算实现。

取消/停止是已有任务的控制路径，不得排在大日志写入队列之后，也不得因无法追加取消日志而拒绝向既有进程/适配器发送停止。取消不能因此启动另一副作用或改变目标；原操作的已持久dispatch记录继续有效。

紧急停止先发控制请求并保留有界内存状态，尽力写受保护回执；磁盘完全不可用时不能假装持久化成功。若已观察进程/设备停止但回执未落盘，显示该事实与“持久化失败、待核对”，不发布持久终态成功。恢复写入后按Host/设备事实补回执，不重放原业务操作。

采集/构建/仿真因容量中止时保存最后有效范围、截断原因和未持久部分；缺少必需证据不能标测试通过。无法确认设备输出停止仍是effect-unknown并保留资源，不因容量恢复就自动重启。

### 3.3 清理与GC

清理仅针对声明可再生的缓存和平台拥有的临时数据；用户源码、原资料、固件、验收证据与备份默认不自动删除。显式删除这些内容使用相应已有服务与预览，不混入后台GC。

显式forget先持久删除/撤权水位再清理记忆正文和派生索引。RetentionPin可保留说明历史的受控引用，不能授权已遗忘正文再次召回/外发；原资料和外部副本是否删除单独预览，purge-pending必须可见。tombstone及恢复防复活水位不得按年龄自动GC。

活动操作、effect-unknown操作、正在恢复/备份的检查点、仍被会话/引用使用的代及用户pin构成根集合；按依赖闭包保护其内容。年龄超限或空闲时间不解除pin，不能因索引只剩引用就删除原文。完成不等于失去证据保留要求。

GC执行前重新核对pin/reader revision、路径身份与文件摘要；新引用出现、目录被替换或联接点越界即停止该项。可再生缓存先移入平台同卷受控隔离区，再按可恢复清理记录删除；中断可重查，禁止递归删除未经验证的拼接路径。

错误至少包含`StorageCapacityExceeded`、`StorageWriteFailed`、`StorageReservationConflict`、`RetentionPinned`、`CleanupPlanStale`。释放缓存失败不能掩盖原业务失败，也不能循环删其他项目以求继续执行。

正常例：两个采集任务按同一卷预留容量，后来的大导出被拒绝；达到低水位后采集受控停止，回执与原始有效样本仍可核对。

坏例：日志占满磁盘，取消必须先排队写一条日志才发送，因此设备持续输出；该实现即使最终显示磁盘错误也不通过验收。

### 3.4 用户数据显式擦除

卸载产品与擦除用户数据是两个独立操作。由现有DataLifecycleService提供DataErasePlan，不在普通uninstall参数中加入purge开关。已安装时可从设置页发起，产品已卸载或无法启动时，可用同版签名bootstrap的维护命令发起同一计划；两个入口共用HostAuthority和原OperationId，不创建安装器私有删除账本。

计划绑定当前用户SID、rootId、restoreGeneration、HostAuthority身份/epoch、数据根及全部既有祖先的物理身份、逐项清单摘要和预计删除字节。首版DataErasePlan固定为整根受管数据擦除，scope=current-user限定调用者，数据域列表用于解释清单。会话/操作/产物/知识与索引/扩展/提示词/记忆/模型配置/由Embit独占的凭据项/工作区均由各域提供所有权清单。局部缓存清理继续使用§3.3既有GC。外部源码、外部worktree、外部备份、其他SID的数据根及机器Coordinator目录不在范围内。数据根、应用目录或便携目录内的用户工程、worktree、备份和未知文件必须逐项显示并排除。跨根共享凭据只解除本根引用，最后一个引用的删除另核对所有权。只凭路径相同或文件名相似不能证明所有权。计划无法证明选定内容身份或所有权时受阻。

apply前冻结预览仍有效，重新核对root/祖先身份和清单摘要。用户须在设置页或有TTY维护入口中再确认显示的根名及不可逆范围；普通--accept-plan不足以授权数据擦除。无TTY数据擦除拒绝并返回InteractiveConfirmationRequired。开始后先持久登记同一数据根的erase intent，停止新写入并排空全部writer、任务和内容派生作业。活动/unknown操作、未完成事务、不可释放的RetentionPin或外部副作用未核对时保持blocked，不删除相关内容。擦除期间将该根标记为erase-pending，普通启动、恢复/导入和备份恢复均拒绝对该根写入，直至原操作完成或明确RecoveryRequired。

原HostAuthority中根外的恢复记录先持久保存root身份、manifest摘要和每批删除意图，再逐项执行并记录核验结果。删除原根内Journal前须确认该操作恢复所需的最小计划、逐项身份/摘要、进度及各域删除/撤权水位已在同一authority的根外记录持久可查。根内Journal在此后只供历史读取，恢复以根外原OperationId为准。记录不保存正文或凭据值。删除后回执写入前中断时，恢复核对冻结项实际不存在后补记结果；同路径出现不同身份或新字节时返回RecoveryRequired，保留新对象。每次删除都核对祖先与对象身份并通过受控句柄约束删除，避免预览后的路径替换。部分失败保留未完成清单及恢复入口，首项删除后的取消只能停在可恢复边界，已删内容不可回滚。

全部受管清单项确认不存在后，原记录原子提交完成回执及擦除tombstone并关闭擦除维护owner。tombstone保留原SID、rootId/restoreGeneration、data-root claim身份/令牌及各域删除/撤权水位，防止旧备份或旧路径自动复活。原data-root claim保留为不可执行的recovery-custody绑定。用户数据根目录只有在其内无排除项且所有受管项目已删除后才可移除；原操作记录目录移除意图及expectedAbsent，实际目录仍有排除项时记录retained。新建根计划核对retained物理身份或expectedAbsent的祖先与相对路径，显式分配新restoreGeneration并原子提升rootClaim令牌。擦除不代表外部备份/版本库/云端服务的数据已删除，也不承诺SSD或备份介质的取证级安全擦除。机器Coordinator与公共协调记录仍由单独管理员退役流程处理。

卸载后维护闭包按发行§7随setup/bootstrap交付，同SID的维护进程承载原DataLifecycleService及其固定运行时，并只获得该erase操作的维护准入。erase-pending阻止普通writer，允许同OperationId的维护owner恢复；维护owner仍沿原RootOwner/Job生命周期。机器服务只持有协调与恢复元数据，用户数据删除由原SID执行。缺少匹配维护闭包或schema兼容性时保留诊断。

**S13验收与交接：** 在已交付的F06原语与原DataLifecycleService基础上，完成设置页和服务的真实DataErasePlan，验证writer/RetentionPin/drain协调、同一authority根外记录、逐项删除中断及原OperationId恢复、擦除tombstone和本节身份/范围/数据保护断言。向S16交接同一服务入口、域适配器、schema兼容约束、固定依赖清单和维护接口等可封装材料；不要求S16的真实bootstrap或卸载后独立运行闭包先存在，不以仅有接口/模拟回执替代上述真实服务验证。

**S16验收与发布边界：** S16仍依赖S13并消费上述材料，负责维护包封装、签名/固定运行时与真实TTY bootstrap，验证完全卸载产品payload后的独立离线擦除和恢复，包括根内Journal已删除后的原OperationId恢复。上述安装/维护闭包验收绑定AP13.09/.10，必须在pre-publication完成；公开下载及同版指南smoke仍按已有post-publication边界执行。S13分包通过不等于这些后置AP已通过，既有最终测试与安全条件全部保留，不另建服务或安装器私有删除账本。


## 4. 后台服务的发现、选主与接管

### 4.1 主机公共权威与根owner

HostAuthority负责本机产品实例之间的公共subagent执行许可、实际进程claim、物理DUT/探针/工程执行权及卷容量预留；产品目标为跨根共享的`subagentConcurrency=4`，与进程数及旧启动器实例数分开，计数与让出规则沿公共契约§18.6。RootOwner负责一个数据根内的会话、操作投影与写者协调。两者不是同一身份。RootOwner可以有多个，不能各自创建独立槽位计数器、同DUT租约或同卷余额。Windows首版采用下述最小机器协调服务承载同一HostAuthority。setup/bootstrap内置服务及产品必需运行依赖；首次安装由同一安装流程请求一次明确的UAC授权，只以管理员权限运行受限服务部署helper，再自动回到原用户上下文继续每用户安装。服务不成为第二套Job、任务或操作账本。

| 记录 | 最少字段与作用域 |
|---|---|
| HostAuthorityDescriptor | authorityId、machineIdentity、authorityEpoch、bootIdentity、coordinatorProcessIdentity、coordinationStoreIdentity、resourceNamespaceVersion、protocolVersion、endpoint、state |
| ProductInstallRegistration | installId、ownerSid、installKind(managed/portable)、installRootIdentity、dataRootBindings(rootId/restoreGeneration)、productVersion、packageManifestDigest、installState、pendingOperationId；HostAuthority记录所有已登记每用户安装实例，不含用户数据。安装apply或portable首启准备时持久登记，只有原卸载操作committed后才移除；跨SID结果只暴露给受信管理员退役计划所需的最小字段 |
| RootOwnerBinding | rootId、restoreGeneration、ownerId、ownerEpoch、userSid、hostAuthorityId、authorityEpoch、rootClaimId |
| SharedResourceClaim | claimId、hostAuthorityId/authorityEpoch、resourceKind/resourceIdentity、rootId/restoreGeneration/operationId、ownerSid、fencingToken、claimClass、state |
| RootRecoveryIntent | 原HostAuthority记录内的operationId/requestDigest、rootId/restoreGeneration/rootClaimId、owner与authority epoch、phase、目标旧包摘要/schema、原与接入账本摘要、execution与resource claim引用、owner文件摘要及最后持久转移；不另建恢复Journal |

`RootOwnerBinding.rootClaimId`与发现描述中的`rootClaimId`指向同一条`SharedResourceClaim.claimId`，其`resourceKind=data-root`、`resourceIdentity`为规范化物理根身份、`claimClass=resource-reservation`。该claim在RootOwner活动期间保持held；owner关闭、根恢复或回滚时不得将它当作execution claim结算或释放。`RootRecoveryIntent`必须保留其原ID、物理身份、fencing token与claim字节摘要；进入`legacy-only`后将其保留为held recovery-custody reservation，直至显式重新接入事务核实旧写者与资源并原子转交给新RootOwner。新绑定使用更高fencing token，旧owner凭据不能恢复写权。
**F06 `root.process.register` 身份授权先于 capability 解码（跨层实现约束，2026-12-12）：**

1. **Scope / Trigger：** 用户Host经Coordinator认证管道注册现有子进程与Job时，必须先验证请求者是该RootOwnerBinding冻结的精确OS pipe peer。仅通过SID/session准入或读取到有效JSON，不等于取得该根的注册权。
2. **Signatures：** 公共 `root.process.register(owner, claim, jobHandle)` 与 `RootProcessRegistrationRequest` 字段保持不变。私有传输辅助入口 `ReadAuthorizedRootProcessRegistration(JsonElement payload, string expectedName, ProcessEvidence peer, Action<int, string, string, string> validateEnvelope, Action<ProcessEvidence, RootOwnerBinding> authorize)` 只负责分离身份读取、授权和完整请求解码，不新增wire字段或schema。
3. **Contracts：** 初步读取只允许解析 `protocolVersion`、`name`、`nonce`、`authorityId`、`authorityEpoch`、`claim.claimId`、`claim.operationId` 和 `claim.owner`。先验证envelope与命令名，再由 `HostAuthority.AuthorizeExternalRootProcessRegistration(peer, owner)` 在原authority锁内核对冻结owner；只有核对成功后才执行 `AuthorityJson.Read<RootProcessRegistrationRequest>`，解码 `Process`、`JobHandle` 等能力字段。完整解码后重新取得pipe peer并确认与初次peer相同，再调用既有注册方法；既有注册方法仍重复owner校验并执行Job/child验证、claim持久化。原始数值handle不写入记录。
4. **Validation & Error Matrix：** 身份片段缺字段或类型错误、协议版本/nonce/命令名无效 → `InvalidContract`；authorityId/epoch不符 → `OwnerEpochStale`；精确RootOwner不匹配 → `OwnerIdentityMismatch`，返回前不解码能力字段且不修改记录；精确owner通过但完整请求（例如 `jobHandle`）格式错误 → `InvalidContract`，但必须发生在owner授权之后；成功授权后仍执行现有Job、child、资源和唯一性校验。
5. **Good / Base / Bad Cases：** Good：精确冻结peer提交有效身份与有效Job，顺序为envelope→精确owner授权→完整请求解码→peer复核→注册。Base：同SID但不是冻结RootOwner的peer提交有效envelope和畸形 `jobHandle`，响应应是 `OwnerIdentityMismatch`，不能由解析器先返回 `InvalidContract`。Bad：先反序列化整个请求、或把admitted SID/session当成精确owner授权。
6. **Tests Required：** 差分回归以同SID非owner与畸形 `jobHandle` 为输入；旧行为必须在完整反序列化处先得到 `InvalidContract` 且授权调用数为0，正确行为必须只调用一次精确owner授权、返回 `OwnerIdentityMismatch`、完整请求为null并保持authority record不变。另保留精确peer的有效注册与授权后畸形请求断言。测试需覆盖真实认证peer：树内保留真实命名管道回归（`tests/AgentLauncher.Host.Tests/ExternalRootProcessChecks.cs` 中同SID非owner子进程经真实管道发送畸形 `jobHandle`、断言 `OwnerIdentityMismatch` 且不返回claim的用例）；envelope验证次数、owner授权次数（旧行为0次、新行为1次）与完整请求为null由已完成的临时反射probe观察记录，该probe未留存于测试树。
7. **Wrong vs Correct：** 错误：`AuthorityJson.Read<RootProcessRegistrationRequest>(payload)` 后才调用owner gate，让未授权peer控制的能力字段解析错误抢在授权拒绝之前。正确：先用有界身份字段定位冻结owner并完成OS peer授权，成功后才读取完整claim/process/Job请求；保持原注册校验不变。
authorityId与协调存储位置在本机固定并独立于用户选择的数据根，不能使用当前项目路径生成另一个authority。P0冻结发现/命名空间/ACL和原子提交实现，并验证同机器的多个支持实例得到同一公共仲裁身份。执行准入按资源键短事务完成，不能持有全局锁等待构建或设备任务。subagent许可与实际进程资源计数分别覆盖已接入的所有根与受支持用户会话；模型请求、构建、Hook、共享DUT、同一物理工程目录和volume分别按规范资源身份与各自容量档案聚合。历史实例仲裁夹具不证明新平台subagent并发，旧桥接的16成员边界只限旧格式兼容。

**Windows首次预置与可信协调者（F06生产契约，待实现）。** 保留Windows ProgramData Known Folder默认位置下的`Embit.Coordinator.v1`作为唯一机器信任锚。普通用户不能自行创建满足SYSTEM/Administrators所有权要求的信任锚。setup/bootstrap内置预置payload并统一安装流程，用户确认机器计划后通过Windows UAC授权启动受限管理员helper；helper只部署机器协调基础，安装器自动回到原用户上下文继续安装应用。应用二进制、数据根、工作区Host及其Job仍属原用户，不能通过“以管理员运行整个工作台”替代此分离。工作台本身、普通业务命令和无TTY入口均不自行提权。

最小Windows服务固定名为`Embit.Coordinator.v1`，使用虚拟服务账户`NT SERVICE\Embit.Coordinator.v1`及受限service SID，自动启动。ImagePath只能指向固定信任锚内`bin/<payloadDigest>/AgentLauncher.Host.exe authority serve`；其自包含运行依赖全部进入同一受保护清单。服务承载原HostAuthority的身份、准入、claim及恢复元数据；它不启动用户Host、Node、模型、终端、编译器或项目脚本，不读取用户凭据，不接受任意可执行路径/argv、任意文件写入或通用提权IPC。同用户Host创建并负责进程/Job及原操作执行；服务只接受按已登记process/job claim绑定的受限查询/同步句柄，并可对该原Job查询或定向终止，不能据此创建进程。所有受管进程树必须启用`KILL_ON_JOB_CLOSE`并禁止breakaway；Host与服务的原句柄同时消失时由OS终止Job成员。无法证明Job成员归属或排空时，恢复保持`RecoveryRequired`。不同SID只得到必要公共占用事实及自己获准的结果。

受保护的`provisioning-manifest.json`固定schema、machineIdentity、provisioningId、authorityId、服务名/账户/service SID、固定安装位置与实际物理身份、Host/协议兼容范围、完整机器payload文件摘要、允许的本机client用户/组SID及ACL策略摘要。目录、清单、bin和SCM配置仅SYSTEM/Administrators可修改，普通用户与服务账户不能改所有者、DACL或可执行内容；service SID对bin仅有读取/执行权限，只获原协调记录/锁所需的元数据权限，不获删除信任锚权限。客户端仅可读取必要发现清单、查询SCM状态及连接经允许的本机管道，不直接写机器记录；管道拒绝网络客户端并按实际token鉴权。允许的用户/组范围必须在管理员预览中列明，增补范围需另行预览；不因知道authorityId授予另一SID的根/操作读取权。

`AgentLauncher.Host.exe authority plan|apply|status|resume|repair`是F06拥有的具名机器组件入口，setup/bootstrap内嵌相同源码/版本的最小入口与机器payload，不依赖已安装应用。`authority plan`只读输出带摘要的计划；调用者可自行保存输出，输出文件不是权威账本。计划冻结action=provision、service-upgrade、repair或decommission、机器、固定目标及祖先身份、expectedAbsent或原provisioningId/revision/digest、当前和目标payload摘要、服务与client SID策略、所需权限和变更范围。`authority apply --plan <file> --plan-digest <sha256> --operation-id <id> --accept-plan`只接受已具备OS管理员token的受限helper，重新验证精确计划；authority入口不自行请求UAC，不接受自选机器路径/服务名/命令，不将普通产品的`--accept-plan`当作预置授权。setup/bootstrap可在同一安装会话预览此计划并请求Windows UAC，再启动该helper；机器步骤完成后自动返回原用户上下文。普通业务命令与工作台首启不自行提权；误用提升会话安装应用须返回范围错误，不能把管理员账户的LocalAppData当目标用户数据根。

首次预置在原机器协调存储和同一协调锁内持久登记provisioningId/OperationId、expectedAbsent对应的实际新目录身份、冻结计划和阶段；这是HostAuthority原记录的初始状态，不在TEMP、用户元数据或安装器私库另建OperationJournal。只接受本次排他新建的受保护固定目录；已有任意目录、用户可写目录、联接点或缺少可验证预置记录的同名目录均拒绝，不接管、不重新赋ACL。记录持久后再部署精确机器payload、登记SCM服务；服务存在但没有有效原记录时仍返回RecoveryRequired，不能补一份空权威。部分文件/已登记服务不等于完成，未发布前不得开放根/资源准入。

预置者先在原记录flush待交接状态，绑定provisioningId、唯一交接nonce、预期SCM服务名/service SID及完整payload摘要，再停止自身写入并释放同一协调锁，才允许启动服务和等待握手；禁止持锁等待服务或让两者同时写记录。服务取得原锁后按自身OS token/SCM身份与冻结绑定核对，只有这一服务可继续原记录。它以provisioning状态握手，在验证清单/实际ACL/SCM配置后，由服务在同一记录原子发布provisioned；预置客户端只读核对实际服务进程及最终回执，不另写一份成功状态。交接任何边界中断时查原记录；已交接状态只由匹配服务继续，管理员repair不能与活服务竞争写者。创建目录后、首次记录提交前崩溃而无法证明归属的边界明确返回RecoveryRequired，保留现场；这不是可自动resume的状态，管理员须根据现场身份另行记录恢复方案，无法证明时持续受阻，不清空重试。

`authority status --operation-id <id>`只读核对原记录，完全不存在时报告未预置；固定目录/服务已存在却无有效记录时返回RecoveryRequired，均不建目录或启动服务。重复apply核对相同ID/摘要后只查原回执。只要service-upgrade的OperationId、requestDigest与阶段已写入原HostAuthority记录，`authority resume --operation-id <id> --plan-digest <sha256> --accept-plan`就可由管理员恢复该事务的任一持久阶段，包括准入关闭或排空阶段及服务交接阶段；它只续办同一计划、payload和原OperationId。每次恢复先核对原记录、计划摘要、SCM状态、handoff nonce（如已创建）、当前/目标payload身份、authorityId/epoch和claims。交接前按原阶段继续排空；held或unknown执行claim仍存在时保持准入关闭并报告具体阻塞项，不能进入交接。交接后只按已证明安全的阶段继续目标服务，或恢复精确旧payload与原记录。只有原payload、SCM配置、记录和锁身份均精确匹配且无未决交接，才可恢复原服务ready并解除该次升级屏障；无法证明时保持RecoveryRequired。resume不得新建OperationId、重置claims或变更计划。`authority repair`使用与apply相同的计划/摘要/操作ID/确认参数，要求action=repair及新批准的管理员计划，引用原provisioningId/OperationId、精确后态，沿同一记录核对/继续已知安全的预置阶段；不清除机器记录、已存在根、held/unknown claim或凭据。

**协调服务升级。** `service-upgrade`是独立管理员计划，不由普通产品升级、setup覆盖或`repair`代替。计划冻结原provisioningId、authorityId/epoch、SCM实际配置、旧payload清单摘要、目标payload及协议/资源记录兼容范围、全部受影响的根/claims与准入状态。目标payload必须来自受信发行物或管理员明确审阅的精确摘要。apply先在原HostAuthority记录写入升级OperationId、requestDigest、阶段及目标摘要并关闭新机器准入，再按HostAuthority原操作核对并排空受影响活动操作；held、unknown或无法确认的执行claim使交接保持受阻，不能靠重启服务或重置记录越过。准入关闭与handoff提交之间的崩溃仍由同ID `authority resume`恢复，恢复者依持久阶段继续排空，不能重复apply或提前放开准入。服务在原协调锁内写入交接状态并flush后才停止旧进程；目标服务只可在核对原OperationId、nonce、机器记录摘要与SCM目标后接管同一authorityId/epoch及原claims。验证健康失败时按同一操作恢复原payload和原记录；若原服务/记录/锁身份不能核验，保留恢复屏障并返回RecoveryRequired，不发布新ready、不清claim、不创建新authority。服务升级与任一RootRecoveryIntent共享同一HostAuthority准入锁，二者不能并发创建/恢复；升级不能绕过根恢复，根恢复不能在服务升级交接期间运行。服务协议不兼容时先阻止依赖它的新产品版本激活，完成管理员服务升级后再继续普通产品升级。

每用户卸载保留机器服务/存储；机器级退役不属于普通卸载，按下文“机器Coordinator显式退役”执行，不能从一个用户卸载推定可删除。所有入口的中文帮助/JSON/错误遵守发行专项的独立控制面要求，不注册为Agent业务命令。

#### 机器Coordinator显式退役

退役使用`authority plan --action decommission`，action枚举在既有provision/service-upgrade/repair之外加入decommission。apply使用`--plan <file> --plan-digest <sha256> --operation-id <id> --accept-plan`，status/resume沿同一机器入口，resume接受退役任一已持久阶段。只有OS管理员token可执行退役变更。计划输出全部ProductInstallRegistration的SID/版本/安装ID与每个根/claim的摘要；任何产品安装登记仍为active、pending或unknown都阻止退役。安装成功时登记与机器authority绑定，卸载只有在原UninstallPlan提交后才能撤销本SID安装登记。目录被外部删除的实例须先按发行§7原安装ID完成受控卸载结算。

最后一名用户卸载后，管理员可从受信bootstrap维护入口对既有HostAuthority执行独立的decommission计划。计划只读枚举同一authority下已登记的全部SID、rootId/restoreGeneration及物理根身份、RootOwner、执行/资源claim、操作、备份pin、安装实例和待恢复意图，并冻结authorityId/epoch、SCM配置、机器payload摘要、协调存储摘要及根登记代次。登记损坏、盘点不完整、跨SID信息不可核验、仍有安装实例或现存受管根身份不可核验时受阻。已由DataErasePlan移除的根按原完成回执、擦除tombstone、expectedAbsent祖先/路径和删除水位核对；未经原操作证明的缺失根仍受阻。全机盘点仅读取身份和协调状态元数据。

管理员必须逐项选择保留用户数据并标记未来需显式rebind，或先使用对应DataErasePlan完成本地数据擦除。普通decommission不读取或删除用户正文、外部工程、备份，也不代替各用户批准数据删除。任何活动RootOwner、运行Job、未结操作、held/unknown execution claim、除已登记data-root rootClaim外的held/unknown resource-reservation claim、未决RetentionPin、RootRecoveryIntent、service-upgrade或安装事务都会阻止apply；不能以停服务、重启、换epoch或忽略某SID清除占用。计划确认后先在原HostAuthority记录持久写入同一OperationId的decommission intent并关闭全部新准入，再核对全部受管Host退出、Job排空和非data-root claim终态。各data-root rootClaim必须按原物理身份写入retirement tombstone并标记rebind-required，不转成可执行资源，也不能从机器记录中遗失。最后按冻结SCM身份停止/移除服务并清除清单列明的机器payload。顺序中断由受信helper沿原计划和OperationId恢复。SCM、payload、协调记录或OS状态无法精确核验时保留intent并返回RecoveryRequired，不创建第二authority，不释放用户根或claim。

F06拥有HostAuthority退役原语的分包验收：保留根、claims/tombstone、SCM及同锁交接/恢复；不要求它先有后续S13 DataErasePlan回执。实际已擦除根的expectedAbsent与删除水位只由S13/S16在F06退役consumer交付后做端到端集成验收，必须消费原DataEraseReceipt/根外watermark，绝不合成回执；此集成仍是full-product门禁，不能降级或移除。

服务停止前在同一协调锁内持久提交handoff intent，冻结原OperationId/计划摘要、退役阶段、唯一nonce及受信管理员helper身份。服务flush后退出写入，helper确认原服务进程退出后取得同一锁，按原记录续办SCM移除、机器payload逐项清理和最终tombstone提交。恢复helper从受信bootstrap启动并核验原记录及同一计划；各阶段只接受前一阶段已记录的身份变化，原计划摘要保持不变。SCM处于marked-for-delete或文件仍占用时保留未完成阶段和可见重启要求，实际核验服务消失与清单完成后才报告committed。机器恢复记录/锁及helper运行闭包位于本操作删除清单之外。

完成后保留受保护retirement tombstone，包含authorityId、终止epoch、原OperationId/计划摘要和终态、各根ownerSid/rootId/restoreGeneration、retained或expectedAbsent身份、data-root rootClaim及令牌/rebind-required映射、各根擦除/撤权水位、非根claim终态摘要及payload/SCM最终摘要。正常安装发现该tombstone时进入显式重新预置分支。此分支允许provision针对已核验的退役信任锚制定计划，冻结tombstone摘要和原目录/ACL身份，沿同authorityId与更高epoch恢复协调服务，保留全部根映射及删除水位。它是首次预置expectedAbsent规则的具名恢复分支。各根随后由原ownerSid通过受控根接入预览重新绑定，并原子提升rootClaim fencing token；已擦除根按§3.4新建根规则处理。若tombstone或旧根绑定缺失/损坏，保持RecoveryRequired。用户安装注册、PATH和数据根分别由每用户卸载/擦除流程负责。

F06先交同源最小入口、服务和本地离线行为验证；隔离管理员测试可使用人工审阅并明确接受精确payload摘要的`trustKind=admin-reviewed-digest`，如实标记不具官方发布者认证，不依赖S12/S16先完成。F13将该入口与受保护运行闭包纳入独立包；S12/S16正式发行再验证同一payload的发布信任、签名和完整安装体验，不另造预置权威。管理员预置的成功不关闭产品、跨SID或崩溃恢复验收。

**生产发现的独立身份来源。** 客户端先按句柄核对固定目录及管理员所有的provisioning manifest，随后用其中冻结的服务名查询SCM实际配置/状态。仅当账户/service SID、受保护ImagePath及完整payload、实际进程token和保留进程句柄均匹配，才从SCM定位的活进程采集`ProcessEvidence`交给`DiscoverFixedAsync`；机器记录、管道或客户端自报PID都不能生产这份信任。再核对实际管道server PID、nonce、authorityId/epoch及握手前后记录，才得到同一HostAuthority。服务不存在/停止、manifest不符、进程无查询权、版本不容或握手未完成均明确受阻，不能把“目录已创建”当authorityReady。预置入口负责第一次受控启动，正常机器重启由SCM启动同一固定服务；普通只读plan/status不启动服务。

服务或OS重启后，原根/资源记录保留并进入恢复核对；旧进程句柄已丢失时不伪造ExitWitness，也不因SCM给出新PID而释放任何claim。F06须在原恢复接口交付可验证的跨重启证据后才能恢复相关准入；无法核实的旧运行或设备/远端副作用保持RecoveryRequired。该明确受阻出口不能计为“重启恢复成功”，S16仍须验证所承诺的恢复场景。

| 预置/发现验收（F06基础、F13包、S16整机） | 必须结果 |
|---|---|
| 干净机器、标准账户、未预置，启动GUI setup或bootstrap离线安装 | 同一安装流程显示机器计划并请求一次可见UAC授权；获准后受限helper完成预置，安装器自动返回标准账户继续产品安装。用户无需手工安装运行依赖、另开管理员终端或切换账户 |
| UAC拒绝、组织策略禁止或无TTY且没有组织管理员上下文 | 不弹窗、不等待隐藏输入、不留下半安装，返回`MachineProvisioningRequired`与OperationId；保持未安装状态并提供组织部署信息 |
| 机器已预置的离线首装及portable启动 | 原固定authority被实际发现；服务只管协调，用户Host/应用/工具无管理员token；运行所需Node/Pi/.NET闭包随包提供 |
| 仅创建目录、错SCM账户/ImagePath、伪PID/管道、用户可写payload或未授权SID | 不发布authorityReady，不创建私有authority、不执行工具；原记录/其他用户内容不变 |
| 两次预置并发、每个持久/SCM边界中断、重复ID或改摘要、已有未知claim | 唯一原记录；重复只回查、异摘要拒绝，明确修复只续已知阶段；旧占用保留，未核实不释放 |

**Windows固定存储发现（F06，先于执行准入）。** `AgentLauncher.Host --diagnostics`只核对Windows ProgramData Known Folder默认位置下的`Embit.Coordinator.v1`，不读取环境变量、当前目录或dataRoot来决定机器协调位置，也不创建或修复目录。保留`authorityReady`和`executionAvailable`；路径或ACL不可核对时`coordinationStoreError="HostAuthorityUnavailable"`，通过目录检查时该字段为`null`，不代表已鉴别服务进程或可执行。`start`须在可信服务进程、共享准入和旧执行权边界均已证明后才可开放；仅目录检查通过仍不准入。

`coordinationStorePath`给出已解析的固定路径；拒绝时`coordinationStoreDetail`提供只读诊断：`missing`表示Windows找不到该路径，`access-denied`表示探测权限不足，`unsupported-path`表示观测到非目录或重解析点，`identity-or-acl-unverified`表示目录存在但未通过信任检查，`path-unavailable`表示无法解析或探测。成功时detail为`null`，但目录通过不代表执行就绪。不以路径属性探针代替按句柄的ACL及身份验证。

内部`HostAuthority.OpenFixed`接管从固定路径获得的目录和全部祖先句柄，不接受替代路径或重开普通目录。句柄、ACL和物理身份随机器权威保留；读取、发布及派发复核仍走原句柄，退出才释放。不可信时在取得协调锁前拒绝；诊断和验证均不为操作者创建目录或启用公开执行。隔离测试须验证用户环境指向的可写目录未被写入，真实可信目录的正向准入另用管理员预置环境。

| 输入或边界 | 必须行为与测试断言 |
|---|---|
| 稳定的本地物理路径；SYSTEM/Administrators所有的协调目录、受保护DACL | 按保留的目录句柄校验；授权非管理员协调者只可获元数据所需目录权限，不可删目录、修改其所有者或DACL。目录检查通过仍不产生执行或修改记录 |
| 路径缺失、联接点、非受信所有者、空DACL指针或宽写授权 | 拒绝固定发现，`HostAuthorityUnavailable`；实际联接点及ACL反例验证不会触碰目标文件。普通工程路径可解析物理别名，不沿用到信任锚 |
| 更改`ProgramData`/`ALLUSERSPROFILE`、切换工作目录或用户选择另一数据根 | 仍在同一固定位置发现；反例校验环境变更前后位置相同、替代目录原字节不变。错误做法是回退到可写临时目录或每SID各建协调存储 |
| 目录通过，但协调锁或记录有各自ACL | 在实际文件句柄上核对所有者和允许项；仅SYSTEM、Administrators或受信协调者可拥有记录，其他主体只能获读取类权限。文件专用继承项仍不能授予`WRITE_DAC`或`WRITE_OWNER`；不可信返回`HostAuthorityUnavailable`，已有权威发现失信则冻结新准入，不改原记录。测试需覆盖实际隔离文件的错所有者、额外写者和原字节保持；目录ACL通过不是子文件信任证明 |

`HostAuthority.DiscoverFixedAsync(registry, productVersion, trustedServer, timeout)`仅观察已存在的权威。全程保留固定目录及祖先句柄；从记录读取描述符，但不以记录自报的进程身份建立信任。进程必须与调用者已核实的`ProcessEvidence`一致，端点须由原存储身份导出，并经实际管道对端及nonce核对；握手后复核原记录字节，变化返回`OwnerEpochStale`，错进程或端点返回`OwnerIdentityMismatch`，空存储返回`HostAuthorityUnavailable`。不创建锁、进程或记录，不把描述成功作为可执行就绪。隔离验证须覆盖实际只读连接、错身份、空存储及版本冲突；固定目录正向发现另需受信预置。

**共享准入与根级屏障（F06）。** `HoldResources(binding, operationId, agentSlot, projectDirectory, devices?)`和`ReserveVolume(binding, operationId, directoryPath, purpose, estimatedBytes, maxBytes, expiresAt)`是Host内部方法，不是公开执行权限。以原RootOwner绑定、物理目录/卷身份和操作ID核对请求；根及资源记录在同一协调存储原子发布。设备使用Host解析的稳定端点及DUT身份，和槽位、工程一起准入；任一冲突不得部分追加或消费fencingToken。相同绑定和资源集合只返回既有记录；同操作改动条件分别拒绝为`OperationConflict`/`StorageReservationConflict`，没有额度返回`ResourceBusy`/`StorageCapacityExceeded`。不可证明的旧占用不释放；旧内部格式不自动迁移。

设备夹具原请求以端点→DUT配对核对，不仅比较两个集合的成员。`HoldResources`同一OperationId重排相同配对只返回原claim，互换两个端点的DUT即使成员不变也返回`OperationConflict`、不改机器记录。必须用两端点两DUT的互换反例验证。

`SubmitDeviceCommand(binding, submission, observeCurrent, submit)`只供受信适配器在已登记原操作后同步提交有界动作，不等待I/O完成。`DeviceSubmission`携原operationId、端点与DUT配对及两个代际、设备与DUT的claimId及fencingToken。原绑定、两枚持有claim或已登记配对不符拒绝；可信适配器当前代际不等返回`PreviewStale`，根屏障返回`ResourceBusy`。旧代际失效不释放原占用。验收以隔离适配器核对错误两枚令牌、两个代际、跨根和排空时实际派发为零；不能以收到较新的设备代际认定原连接已停。

`FenceDeviceBatch(binding, operationId)`在同一准入锁内将该批设备/DUT claim持久标为`unknown`，返回原端点及两枚令牌组成的收尾集合。它不调用设备。受信适配器在锁外核实原连接确实关闭、在途动作已排空，再向`SettleDeviceBatch(binding, operationId, confirmedClosed)`提交完整原集合。未设屏障返回`RecoveryConflict`，缺失、重复或错绑证据返回`EvidenceIncomplete`且不释放任何claim。确证后只释放原设备/DUT占用，不触碰槽位、工程或其他根；重放已结算的屏障返回空收尾集合。验收覆盖不完整证据、迟到提交及另一根以更高令牌取得新代际。夹具集合不替代真实适配器的停止证据。

`BeginRootDrain(binding)`用同一准入锁持久发布该根的`draining`，已存在操作回查仍可用，新的资源申请拒绝。测试覆盖独立subagent许可/进程claim的跨根竞争，并在S10集成后验证当前配置上限个活跃subagent、同一物理工程别名失败时零追加、同卷拒绝、另一根持续准入及拒绝恢复后原drain字节保持。不在每个根各发独立额度，不在过期时释放未核实的预留，也不把仅停止新申请写作完全停止。

仅目标根的排空描述发布失败时，其内存准入保持封闭，报告未持久化并允许原Host显式再次写入屏障；失败不阻断健康根的共同仲裁。每次派发仍先核验机器记录和该目标根自己的身份、锁与元数据。共享协调记录失效则关闭所有新准入，不能误当成单根故障。测试以实际替换失败验证目标根拒绝、另一根仍可取得槽位、原描述字节不变及后续显式排空。

`PrepareRootProcess(..., executionResourceClaimIds?)`仅允许关联本根、同OperationId、当前持有的槽位或工程claim；错误关联在创建进程前拒绝。只有原末级Job核实排空，才与原进程的`stopped`状态同一次原子提交这些claim的`released`状态。其他根及未显式关联的claim不变，设备/DUT与卷须独立证据。元数据替换失败保留旧占用并报告恢复需要；同操作回查不创建新claim，新操作再领时令牌递增。必须实测跨根在运行中被拒、确认排空后可领、设备不释放、发布失败保留原字节；不得按父PID退出推断设备或卷已停止。

**终端进程持久登记（F06）。** `HostAuthority.PrepareTerminal`在原Host准入锁内核对根、原`operationId`、终端代际和同操作的执行claim后，才挂起创建子进程，并将原`TerminalTarget`、`ProcessEvidence`及明确关联的槽位/工程记入原`processClaims`；Host持有原ConPTY和末级Job。内部格式v10不隐式迁移旧记录。根已设屏障、重叠代际或错操作资源不创建子进程；发布失败回收未运行的子进程并保留原占用。显式关闭只终止原末级Job，确认排空才在同一次记录发布中把原进程标为`stopped`、关联资源标为`released`。实际替换失败仍控制原Job，但报告恢复需要并保留原占用；崩溃中的原Job排空也不是持久释放证据。禁止用父PID退出替代Job事实或删旧claim。

**旧Worker单根停派（F06/AP02.07）。** 同SID旧Monitor协议 `fence-dispatch-for-cutover` 使用 `RequestId` 作为非空切换ID，`Epoch` 必须匹配当前Monitor。成功应答只承诺该 `control.json` 已持久化 `SchemaVersion=7` 和 `DispatchFenceId`；同切换ID按当前epoch重查，无需改写账本。未停派的账本继续使用v6。v7缺有效ID或低版本夹带ID拒绝读取；已停派拒绝新预约、`begin` 和 `resume`，原队列领取回查、状态、撤销和停止继续使用同一账本。写入失败不承诺成功，当前Monitor保持停派，只允许原请求确认或重试持久化。不是机器权威移交：已发出的恢复授权可能仍在途，旧Worker副本、其他SID/根、备份回退都不能由这个应答证明关闭。必须以实际挂起进程和替换Monitor验证；不要用`retire-for-upgrade`、PID扫描或单个fence应答代替已排空和共同准入证明。

`observe-dispatch-drain` 是旧Monitor只读核对，使用同一切换 `RequestId` 和当前 `Epoch`。仅当停派已持久化、内存及重读账本无未结算尝试或池、原根Job可核对且无成员时返回 `Ok=true`；否则不确认排空，不主动停止进程或改账本。必须验证已发的恢复授权仍计入原尝试，原Job多出成员或原账本不可读时拒绝。局部排空不能替代机器范围旧入口禁用或迁移回滚约束。

只读边界包含请求分派：`observe-dispatch-drain` 不运行请求前维护刷新，不消费停止收件箱，不在错误路径写诊断文件。已有独立维护刷新照常运行；若证据仍未结算则返回否定，不由查询推进到通过。回归须在Monitor已收到请求且未生成回执时提交原停止意图，断言该连接内账本字节不变、随后普通刷新仍处理原意图。

Host内部 `LegacyDrainClient.ObserveAsync(LegacyDrainTarget)` 只读取原根观测：由受信调用者输入旧 `Store.Root` 的精确拼写、物理目录身份、原Monitor `ProcessEvidence`、切换ID与当前epoch，不从管道或PID文件建立信任。按原SID+根范围接入固定旧协议，通过同一连接在发送前、收响应后核对OS进程和目录。Monitor对观察响应有界保留连接至客户端关闭；不接收第二命令。不自动派生、重试或退役Monitor，不安装屏障。目标或对端不符拒绝，epoch过期返回`OwnerEpochStale`，同代际否定响应返回`EvidenceIncomplete`，连接或超时返回`HostAuthorityUnavailable`。成功只返回原根、进程、切换ID和epoch的观察绑定，不解锁任何资源或机器准入。测试使用实际旧进程，断言错对端收到0字节及原账本不变；不得把同名端点或自报`Ok`当作身份。

Host内部 `LegacyDrainClient.FenceAsync(LegacyDrainTarget)`复用同一受信目标与身份核验，显式发送既有`fence-dispatch-for-cutover`。成功返回独立的`LegacyDispatchFence`绑定，只证明指定旧根的原切换屏障已持久化，不是`LegacyDrainObservation`，不代表原Job或在途恢复授权已排空。Monitor对成功和否定停派回执都返回实际epoch，并有界保留原连接供客户端核验OS对端；不消费第二命令。客户端不自动重试、不派生Monitor、不安装新的切换ID；回复丢失、取消或超时不撤销已提交的屏障，仍按原ID显式核对。错epoch返回`OwnerEpochStale`，同epoch下冲突或无法证明持久化返回`EvidenceIncomplete`。必须以实际隔离Monitor验证错误对端收到0字节、取消前零发送、丢回执后原ID重查保持原账本、不同ID拒绝及账本不可读时不承诺成功。机器范围共同准入、所有旧入口封闭与固定存储信任仍须单独验证。

**旧Worker共同准入的全新根子范围（F06/AP02.07/AP05.05）。** 内部`LegacyMonitorSession.StartFreshAsync`仅接收显式同SID绑定、全新数据根及单个非共享、无池本地尝试。Host先持有原旧根Job和尝试Job，再经私有继承通道启动Monitor；已有Job或已填充根拒绝。Monitor仅通过`legacy.hold/create/resume/query/stop`访问原Host，双方核对实际OS进程、物理根、两层epoch、桥身份及私有证明。普通旧`monitor/run/pane`等入口不能在已登记根退回本地执行。

原机器记录的`LegacyAttempts`持久绑定尝试ID、计划摘要、槽位、物理工程及进程claim。创建由Host挂起执行，保留旧Job祖先并加原末级Job；恢复前先持久化`resume-requested`，重复恢复拒绝。回执丢失只查原尝试，不重建、不重放；旧账本发布失败保留Host占用。停止必须通过原Host及原Job，不因旧停止意图写入失败而跳过；旧账本写失败不返回其持久完成，内存投影保留未结算状态。可写性恢复后按原尝试查询补记投影；已判损坏的账本不自动清空或恢复写入，只返回经验证的Host事实及旧账本诊断。Host记录写失败仍排空原进程树，但保留原持久claim。该子范围不证明旧包、已有根、批量/共享目录、跨SID或公开执行可用。

**已填充旧根的显式接入（F06/AP02.07/AP05.05）。** 内部`LegacyMonitorSession.StartDrainedAsync`仅接收显式同SID绑定、已持久停派且独立核对排空的原Monitor。`offer-drained-for-cutover`在原连接上只读返回原根Job句柄值与账本摘要；Host保留经验证的原进程句柄，从该进程复制实际原Job句柄，不能按名称新建Job代替。Host固定原目录、账本及声明的不可变claim归档链，校验摘要、计数与身份冲突；进程内不可序列化的`LegacyEnrollmentPermit`才允许原非空根进入待接入认领。待接入阶段关闭全部新资源、进程与终端准入。

Host发布绑定原根、切换ID及两层epoch的协议v2标记后，`retire-drained-for-cutover`再次核对原fence、epoch、摘要与排空事实，在原Store文件互斥下发布schema8账本；只增加`HostEnrollment`并提升schema，保留原fence、历史字段、热claim与归档头。Worker在尝试发布前进入退役状态，因为发布结果可能未知；写失败不能承诺仍可继续服务。Host必须同时证明原进程退出、所保留原Job排空及精确schema8内容，才解除待接入并在同一原Job启动新桥接Monitor。中断保留原根意图和占用，普通Monitor拒绝后备执行；不自动重放或清空历史。

接入后的单个非共享、无池本地尝试仍走原`legacy.hold/create/resume/query/stop`。已有历史不映射为新执行权，不裁剪旧记录；`status`沿原协议分页返回全部历史投影，原Host回执由有界`query/attempt`返回，不把Host执行回执拼入历史分页。全新根继续使用协议v1及空enrollment，普通共同准入命令仍使用v1。该内部路径不证明旧发行包、批量/共享目录、回滚副本、跨SID或公开执行已支持。

**全新旧根的冻结批量准入（F06/AP02.07/AP05.05）。** `StartFreshAsync`可另接收显式冻结的2–16成员批次，私有引导及标记使用v3、空enrollment，原v1/v2单尝试路径保留。每个成员绑定原尝试ID、完整计划摘要、可执行文件摘要、物理工程与独立原Job；成员须共用非空BatchId，且BatchId不同于所有尝试ID。Host一次验证完整集合，并在同一次机器记录提交中保留所有槽位、工程claim及尝试记录；容量不足、成员冲突、重复身份或文件变化时不消费部分槽位。重放只接受原完整集合，顺序可变，子集或变更成员拒绝，不重建资源。旧账本随后一次发布全部投影；发布失败保留原Host占用，未核对持久投影前禁止创建和恢复。

共享目录只覆盖同一冻结批次的显式共享成员：一个物理工程组中所有成员均须声明Shared；工程claim由原BatchId绑定，各成员仍各占一个机器槽位。进程claim只关联自身槽位及自身独占工程，共享工程由原批次尝试记录共同保管，不放宽通用进程资源核验。成员确认排空时可释放其槽位；仍有held、registered、resume-requested或running成员时保留共享工程，最后成员确认停止后在同一次停止提交中释放。记录提交失败仍定向排空原进程树，原占用保持未知，不伪报释放。其他根或不同批次不能凭Shared或路径别名加入该组。批次status返回原Entries，原Host回执按成员query/attempt分别核对；丢回执不重发创建或恢复。该子范围不证明已填充根的批量接入、跨批次共享加入、完整旧发行入口与回滚、跨SID或公开执行。

**全新旧根的显式跨批次共享加入（F06/AP02.07/AP05.05）。** 同一SID、同一RootOwnerBinding、同一BridgeId下的单个已引导Monitor，可在原冻结批次之外携带一个有界的附加共享批次目录；完整会话目录（含已停止成员）最多16个尝试，每个批次2–16成员。私有引导v5表示全新根的主Batch加SharedBatches，v6表示已接入根且引导与enrollment目录逐项相等；v1–v4语义不变并禁止SharedBatches。管道请求/响应仍为协议v1，附加批次使用显式`legacy.joinSharedBatch`；可选字段为空时不序列化。enrollment按目录内容比较，不按数组实例。该子范围不是动态注册，也不实现F07队列。

Host启动接收`LegacySharedBatchLaunch(HolderBatchId, Members)`与`LegacyBridgeLaunch.SharedBatches`：每个附加批次有不同非空BatchId，成员全部声明Shared，工程取自主批次的显式共享成员，HolderBatchId等于主BatchId；全部尝试ID/摘要全局唯一且不同于任何BatchId，总数不超过16。Host在Monitor引导前冻结并保留全部可执行文件、目录与Job句柄，把全部ID纳入已排空根历史冲突核对；任何请求都不能扩展现有会话目录。`JoinLegacySharedBatch`要求完整冻结的加入批次加精确工程引用：原工程claim ID、kind=project、物理身份、正fencing token及原HolderBatchId；该claim须仍被持有、共享、属于同owner/bridge，且确被原持有人批次记录引用；新成员全部指向同一身份。缺引用、过期、错身份、独占、已释放、外来引用、部分/变更/重复成员、对加入批次的普通reserve、槽位不足、根排空或资源/操作身份冲突都拒绝，失败不改变authority字节与claim。已提交的精确重放只认原持久join及完整集合，按原字节返回（包括join后的主批次重放）；排空后仍可查询和停止已提交记录。

每个附加尝试的显式join持久保存在原authority记录中，内部版本随格式提升，旧记录拒绝测试保留。录取在同一次记录发布中向原工程claim原子追加新槽位与引用，不创建第二authority或重复工程claim。读取时校验存储来源：原持有人记录、完整同批次join相等性及进程资源；通用进程永远不能借用共享工程。每成员有独立Job/进程claim；共享工程只在跨批次全部引用成员确认停止后释放，未创建但持有的成员仍保留它。过期引用不能加入之后重新获取的工程。Windows客户端`JoinSharedBatchAsync`校验完整目录与回执，只有附加批次走该方法，并核对返回工程引用等于请求引用；其余不可变资源仍按普通方式记忆，按成员操作覆盖整个目录。无显式join的请求不能加入；私有管道在调用authority前独立核对目录与HolderBatchId。Worker以空SharedProjectJoin预留主批次、以显式join预留附加批次，要求精确冻结集合；只有无关的活动账本条目阻塞预约，先前已授权批次可继续运行。Host录取前紧邻执行已接入账本字节预检、全目录未用ID核对、enrollment历史保留与字节CAS；join已提交但旧账本发布失败时保留全部Host claim并禁止begin/resume，stop/query保持可用，直至完整持久投影核对完成；其他操作及普通Monitor拒绝多余SharedProjectJoin。验证须用真实Monitor/Node与物理Job证据，至少主批次加两个附加批次，覆盖原claim/token复用、独立槽位/Job、全集合乱序重放、畸形/过期/缺失/外来join拒绝且原占用不变、部分/容量/排空/独占/已释放拒绝、未知投影与丢回执保留原预约、原批次停止后未创建的加入成员仍持有claim、最终释放再获取得到更大token；全新根与已填充根均覆盖。串行SDK8/SDK10构建及Host门禁按既有180s/300s限制执行；固定coordination store未提供时公共门禁仍保持阻塞，不通过该子范围解除。

**跨批次显式共享加入（F06/AP02.07/AP05.05，冻结会话子范围）。** 同一 RootOwnerBinding、BridgeId 和受信 Monitor 可预先冻结原批次及多个待加入批次；每批2–16成员，完整会话目录（含已停止成员）最多16尝试，不提供运行时动态注册或F07任务队列。私有引导/标记v5用于全新根，v6用于已填充接入根；Enrollment与顶层的原Batch及SharedBatches按内容和顺序一致，v1–v4原有语义保留。所有成员的计划、程序摘要、物理工程及独立Job在引导前固定；已填充根对完整目录做历史身份冲突检查。每个待加入批次均显式Shared且指向原批次的一个共享物理工程。

追加预约使用独立的`legacy.joinSharedBatch`，提交完整冻结成员和原HolderBatchId、project claimId、物理工程身份、fencingToken；普通reserve或Shared/路径别名本身均不能加入。原Host在同一次机器记录提交中增加全部独立槽位、尝试及原工程claim引用，持久保存显式加入来源；错误/过期/独占/已释放/其他根或bridge引用、成员变化、容量不足及drain均不产生部分占用。原完整集合可乱序重查，已提交的相同加入可在drain或最终释放后返回原事实，不重领、不恢复执行。原批次成员停止后，只要仍有任何加入成员未确认停止（含未创建held），原工程占用继续保留；最终成员停止才释放，后续占用的新令牌不能由旧引用加入。通用进程不能借共享工程claim取得执行权。

旧账本发布失败保留整次Host加入并禁止begin/resume，完整投影持久化后方可继续；丢加入回执可显式重查原完整预约，不能重发创建或恢复。接入账本准入前精确字节核验、历史保留和提交CAS继续有效。仅该冻结会话子范围扩展跨批次加入，不据此放行旧发行包/完整回滚、跨SID、可信固定存储或公开执行验收。

**旧Worker回滚与Host退出恢复（F06/AP02.07/AP05.05）。** 文件封口和按 claimClass 区分的计划回滚准备提交已有隔离证据。准备提交先关闭该根的新准入，并把 `RootRecoveryIntent` 写入原权威记录，阶段保持 `recovery-required`。held 的 `resource-reservation` 不阻止发布，按 claim 引用继续 held，其他根不能重领同一工程。未结算的旧尝试记入 execution claim 引用，不进入 `rollback-commit-intent` 或 `legacy-only`。准备进程退出后，同一 OperationId 可以只读取回原 `recovery-required` 意图；另一操作和普通重开都不改权威字节、账本或根锁。意图按 root、物理身份和 fencing token 冻结每条 held resource-reservation，其中包括指向原 rootClaim 的 data-root 占用；改过该令牌后重读失败，权威字节停在被改过的值。固定协调服务仍缺失，因此不恢复旧 schema、不移除 owner、不释放屏障。发行包的隔离启动和 legacy-only 释放仍待实现/实测。当前Host进程仍通过RootOwner持有该数据根的排他锁时，桥接Monitor退出并不把执行权交还旧入口。Host在确认该进程句柄已退出后，立刻以拒绝写和删除的共享读握住`control.json`与`monitor-pid.json`。不占用原命名管道：不接受连接的服务端会让客户端一直等待。此后把账本或Monitor身份换回接入前的字节会因共享冲突失败，这两份字节保持原样。删除标记、根身份或owner文件也不能让受支持旧Worker执行普通`monitor`或`run`：排他锁删不掉，目录枚举仍看见它。测试构建开关同时跳过所有权文件名和`HostEnrollment`检查，随后的身份写入因共享冲突失败，执行次数不变；它只代表当前Worker源码，不代表带发行摘要的更旧包。Host进程释放该锁并删除所有权文件后，恢复的schema 6可以再次执行；没有可信固定存储时，这条退出后回滚保持开放。

计划回滚必须先由原HostAuthority关闭该根的新准入，并以原rootId/restoreGeneration、物理根身份、RootOwnerBinding/epoch、回滚OperationId、旧包清单摘要、原账本schema及字节摘要绑定`RootRecoveryIntent`。该Intent作为原HostAuthority记录的一部分持久化，阶段为`prepared → draining → rollback-commit-intent → legacy-only`，失败进入`recovery-required`；requestDigest、旧/接入账本摘要、owner文件摘要、原resource/execution claim分类与引用及process/job claim引用随阶段CAS更新，不另建Journal。重启通过`HostDirectoryService.inspectRecovery`读取原计划，再以同一OperationId调用`recover`；不得换计划、新建ID或直接修改账本。

每个根内尝试、设备/工程claim、进程Job、终端写者和操作回执均须按原身份核对。`SharedResourceClaim.claimClass`明确区分`execution`与`resource-reservation`。进程/Job、终端写者及未结副作用属于execution claim，资源占用与`data-root`根所有权claim属于resource-reservation claim。Host创建的受管进程树必须在登记Job中运行，设置`KILL_ON_JOB_CLOSE`，禁止breakaway，并将该Job的受限查询/同步/定向终止句柄随process/job claim交给Coordinator。Host丢失而Coordinator仍在时，Coordinator对原Job定向终止并核实活动成员为零；Host和Coordinator同时退出时，最后一个Job句柄关闭由OS终止成员。重启后还须核对所有已记录process identity均退出；Job句柄不可得、任何进程仍活或无法证明未breakaway时保持`RecoveryRequired`。进入`rollback-commit-intent`前，所有execution claim必须结算为确定终态，所有外部副作用有确定结果，不能有held/unknown execution claim。原机器resource-reservation claims（包括rootClaim）不属于该提交阻断项，必须按root、资源物理身份与fencing token核对后保留为held的recovery-custody reservation，确保legacy-only期间其他根不能重领资源。

Host异常退出时RootOwner锁可能随进程释放；Coordinator不可用时不准创建新Host、清理所有权状态或写回旧schema。根保留接入后的schema与原机器claim。每个实际旧发行包都必须证明在Coordinator不可用且根仍为该schema时，`monitor`、`run`及恢复许可均fail-closed且账本/根字节不变；不能满足的旧包不得作为该根的安全回滚目标。不能把Coordinator记录当成对直接启动旧二进制的内核拦截。

回滚目标资格必须在`rollback-commit-intent`之前验证，并绑定冻结的包摘要与精确旧schema后态：旧包的普通`monitor`、`run`、`resume`及恢复许可必须零执行准入，或确有已验证的受管桥接将每个新操作交给当前同一HostAuthority。恢复旧schema后会自行回到本地调度、又不能通过该桥接逐操作准入的包，不得提交为可执行回滚目标；原意图保持`recovery-required`，原屏障和接入schema保留。将文档或界面标为只读不能替代真实入口拒绝与执行计数证据；未证明零准入的包也不能借只读名义发布旧schema。

回滚意图持久化后，所有旧owner/锁文件操作和账本字节都按冻结计划执行。`rollback-commit-intent`已持久化后，不再为该根自动准入新Host。把精确旧schema字节通过同目录原子替换发布到旧入口可读的权威账本，是从Host管理切换为legacy-only的线性化点；该替换之前旧包必须因接入schema而拒绝，替换之后只恢复冻结历史数据的可访问性，不自动授予新执行权。崩溃后若仍为接入schema，按原OperationId续做；若已是legacy-only或其后有效写入，仅将原意图收敛为`legacy-only`，绝不自动重启新Host或覆盖旧包产生的数据。所有原机器resource-reservation claims（包括rootClaim）在legacy-only期间作为recovery-custody reservation保持held，直到显式重新接入并核清旧进程与资源；rootClaim原子转交给新RootOwner时递增fencing token；原execution claim须保持确定终态，不因回滚提交重新激活。不得因文件替换成功就释放共享设备/工程额度。

受支持旧包如需经现有桥接发起新操作，须先沿既有显式重新接入取得当前RootOwnerBinding；桥接逐次复核同一HostAuthority、当前授权/grants、根准入屏障、epoch及fencing token，按原共同准入申请本次槽位、物理工程/设备和其他所需资源，再登记新的execution claim。recovery-custody只保全旧占用，不是新操作的执行授权，不复活旧批准或execution claim；其他根的占用与最后槽位仍按同一权威拒绝冲突。此规则只复用已有受管桥接与准入路径，不为旧产品新增隔离模式或第二套调度系统。

Coordinator服务升级与根回滚共用同一HostAuthority准入锁。升级交接期间不得创建或恢复RootRecoveryIntent；根回滚意图未到终态时不得替换Coordinator payload。锁身份或记录不匹配、旧包摘要未知、账本字节处于未识别状态时均保留原数据和claims并返回`RecoveryRequired`，不得手工删除标记/锁或直接恢复旧账本。

实际更旧发行包必须通过原发行manifest/包摘要选择并独立启动测试，覆盖`monitor`、`run`、`resume`、恢复许可、Coordinator不可用时的schema拒绝、Host/Coordinator不同退出顺序及旧schema回滚；不得用当前Worker测试开关替代。提交前须在精确旧schema后态验证上述目标资格；回滚完成后再验证普通入口零准入。对已通过显式重新接入的受支持桥接，另与另一根竞争回滚前未预留的新工程、新设备及最后一个运行槽位，核对每次新操作的当前授权、fence、claim/令牌与执行次数，冲突时零派发，且不改变或释放重新接入后仍有效的custody及当前合法claims；缺公共authority或桥接时不得本地后备执行。若无可核对的旧包，旧包互斥与回滚保持未验证，不能宣称可回退。2026-12-04 合并提交 `2b227943` 的本地 CI 包 distribution.json 摘要与当时记录一致，Worker.exe 与清单内文件摘要一致，源码标记为干净；该生产构建不读取测试数据根，入口固定使用用户 LocalAppData。公开 Release 列表为空。这份包因此不能作为隔离启动对象，旧包分支保持未验证。此范围不覆盖跨SID、可信固定存储或公开执行。

SID是访问边界，不是物理资源的新副本。不同SID不能读取对方会话、凭据或操作结果，公共仲裁只返回必要占用/可用事实。物理数据根另有跨SID排他写锁；即使两账户均有目录访问权，也不能因RootOwner发现键不同而同时写入。跨SID仲裁仅在支持并验证的ACL/OS协调方式下启用；无法连接公共authority或无法证明共同锁有效时，相关执行返回HostAuthorityUnavailable/ResourceBusy，保留本地只读功能，不能退回各SID私有authority各自放行。此限制不扩大其他账户数据访问权。

authorityEpoch只在旧协调者及原共享claims已被证据核对后换代。协调者失联、版本冲突或仲裁存储不可读时阻止新的公共资源准入；已有任务按原Host事实查询/取消，未知占用保留，不能因为根owner仍活着就重建空余额/租约。原设备适配器继续核对公共fencingToken；新authority不能只发新token就假定无法到达的旧adapter已停止。

**从未认领根的显式换代（F06隔离子范围）。** `NativeIdentity.ExitWitness.Capture(ProcessEvidence)`在原进程活着时验证并保留同一个OS进程句柄；`HostAuthority.RecoverEmpty(coordinationDirectory, registry, productVersion, expectedRecord, originalExit, ...)`是内部隔离调用，不作为公开`start`后备路径。同SID、当前格式、原协调锁和按物理身份核对的原记录均必须存在；持锁等待不是退出证明，只接受原句柄已发信号。内部记录自v9起必备`rootAdmissionStarted`：机器记录必须先持久化`true`，然后才写根意图，该标志在同epoch不回退。仅`false`且无任何claims或根绑定才可用原机器authorityId发布新epoch，仍是`starting`且不准执行。

| 边界 | 必须行为与验证 |
|---|---|
| 原子替换时原字节仍匹配、原进程确认已退出、记录从未开始根认领 | 实际子进程退出后显式换代；同机器authorityId、不同epoch，旧证据不可重放 |
| v11记录的`lockIdentity`必须等于独占锁句柄的卷与文件ID | 同名新锁或身份不可读返回`OwnerRecoveryRequired`，保留原字节；隔离测试移回同一原锁后才允许原退出证据换代。锁为空、同名或字节相同都不是锁身份 |
| 普通重开；原进程仍活着；错误或不可用句柄；记录/锁缺失、字节变化或替换失败 | `OwnerRecoveryRequired`，不重建缺失锁，不发布新epoch；原元数据保留 |
| 普通`Open`发现旧锁仍在但机器记录缺失 | `OwnerRecoveryRequired`；只有本次新建锁才可首次发布。不因锁为空或当前无人持有而重置根与槽位；首次创建冲突仍只能有唯一胜者 |
| 尚无机器根绑定，但已进入写根意图的阶段 | 用实际退出断点验证拒绝并保留根意图，不把空claim数组视为无历史 |
| 旧内部格式或版本不相容 | `OwnerVersionConflict`，不自动补标志、不清空记录 |

这里的字节核对依赖遵守同一协调锁的写者，不是对独立同SID写入者的CAS保护。发现发布临时文件、根认领已设屏障或缺原退出句柄时保留现场，不删文件或回退标志。生产换代须由受信固定存储与保留每一代原进程句柄的监督者绑定；不能把路径参数或事后PID探测作为生产接口。


备份恢复只导入根内历史，不备份/恢复公共authority为活动状态。新根/new restoreGeneration必须重新绑定当前HostAuthority，旧slot/设备/容量claim仅作历史引用，重新核对后才准入；原根任务仍运行时不会因此重复占用或释放其资源。相同历史OperationId的跨根引用按rootId/restoreGeneration消歧，不能用导入回执释放原根claim。

### 4.2 唯一根所有者描述

```typescript
interface OwnerDescriptor {
  ownerId: string;
  dataRoot: DataRootIdentity;
  userSid: string;
  logonSessionId: string;
  bootIdentity: string;
  processIdentity: { pid: number; startedAt: string; executableDigest: string };
  ownerEpoch: string;
  restoreGeneration: string;
  hostAuthorityId: string;
  authorityEpoch: string;
  rootClaimId: string;
  protocolVersion: number;
  productVersion: string;
  endpoint: string;
  state: "starting" | "ready" | "draining" | "recovery-required";
}
```

发现键为canonical data root身份与用户SID，但创建权由物理数据根的跨进程/跨SID排他claim决定；用户SID不能将同一根分成两个写入域。logonSessionId、bootIdentity、进程身份和epoch用于证明所有者，不按不同登录会话为同一根各开一名写者。不同根独立服务同时绑定第4.1节公共authority，不能绕过同设备排他、subagent许可/实际进程资源准入或同卷容量预留。

OwnerDescriptor只包含发现信息，管道连接仍按当前用户ACL、实际服务进程身份、握手和协议验证。普通文件中自报PID/ready不能证明所有者存在。endpoint、root身份、owner/authority两层epoch与实际Host claim必须对应，连接到未知同名管道不可降级放行。authorityEpoch失效时重新核对公共资源，不能只换RootOwner描述继续派发。

### 4.3 冷启动与恢复流程

1. GUI/CLI/托盘先discover并验证已有owner；兼容且ready则连接并读取snapshotAndCursor，不启动第二个后台。
2. 无owner时先发现并验证公共HostAuthority，通过其支持的跨进程原子root claim取得创建权；胜者写starting描述，受托管创建服务，握手完成后发布ready。败者等待有界就绪或返回明确受阻原因，不各自抢不同域的写锁。公共authority未就绪可显示本地诊断，但不能发布可执行的ready。
3. 创建中崩溃时保留claim/starting证据；恢复者核对boot、创建时间、进程树及原Host账本。没有证据证明旧owner失效时进入recovery-required，不能靠心跳超时或删锁文件抢占。
4. 同根已有不兼容版本时返回`OwnerVersionConflict`，可提供受控升级/维护入口；不能强杀旧owner、隐式转换数据或偷偷切到空根伪装原任务不存在。
5. 已证明旧owner及所属写者终止后，按恢复计划取得新epoch/claim；重核遗留操作与设备，再公开ready。旧epoch的写入、执行与回调均拒绝；UI重新取得快照，不能延续旧授权。

F06内部`WorkspaceBootstrap.BindAsync`只从当前已登记RootOwner取根路径。校验Node和入口摘要，在Job中挂起登记进程后，仅继承明确的stdio管道句柄、以受限环境恢复。v1启动帧为4字节小端长度＋不超过64 KiB的JSON，绑定原owner、claim、PID、单次nonce及create/open模式。Node打开原根的`workspace.sqlite`后在原通道应答，Host再核实对应OS进程；EOF关闭写者。缺库时open拒绝而不create，摘要/应答错绑拒绝，第二写者不得就绪。正确：用实际子进程和私有管道证明原根写者；错误：以发现文件自报PID、普通stdout文本或成功启动Node宣称可执行ready。该内部握手不替代公开管道认证、发行闭包或跨SID仲裁。

**工作区运行闭包（F06内部启动）。** `BindAsync`接收本地`runtimePath`及由调用方独立固定的`runtimeManifestDigest`，不从待验证目录自取信任。`workspace-runtime.json`原字节不超过64 KiB，格式`{schemaVersion:1,files:[{path,sha256}]}`，最多512个唯一相对路径，包含入口、传递模块、两个包定义及协议schema。先按保留目录句柄打开并核对文件，拒绝联接跳转、硬链接、未列入的schema和内容变化；不符返回`OwnerIdentityMismatch`，在创建写者前停止。绑定持有原文件读句柄，防止直接写入或替换。验收用隔离副本分别改传递依赖、添加未登记schema、在绑定存活时尝试写依赖；均不得使改变后的程序打开原账本。正确：固定清单摘要并验证所有运行输入；错误：只比对`bootstrap.ts`或信任同目录自报摘要。该内部检查不替代生产发布签名与受信目录部署。

Node确认到达后，`ConfirmWorkspaceStartup(claim)`在根准入锁内复核原进程证据及屏障。若排空先赢，拒绝迟到确认并仅收尾原启动claim；该claim若已被排空并持久记录停止，不重复向其他进程发送停止。验收须用真实Node响应后、Host确认前分别插入根屏障和完整排空，核对不返回启动成功及原Job排空。

同一根只允许一个状态为`registered`的工作区写者claim。Host在同一准入锁内核对并登记该角色；竞争者在创建第二个进程前返回`ResourceBusy`，不改原机器记录。真实Node应答之前和之后均适用。原Job停止且持久结算后才允许另一个写者重开同一账本；SQLite单写者是独立保护，不替代进程准入。

状态路径为`discovering → claiming → starting → ready → draining`，异常进入`recovery-required`；只读诊断不需要成功接管。主动停止/升级服从现有范围授权，不能以选主为理由杀用户其他CLI或所有同名Node进程。

进程活着但握手无响应时保持权威不明；提供所属claim诊断和既有受控停止入口。清理stale发现文件只能在Host已证明其失效后进行；该清理不等于业务操作已完成。

正常例：GUI与CLI同时打开同一根，只有一名Host owner创建后台，两端附着同一会话/OperationJournal；第二个兼容窗口不会再次发送prompt。

坏例：GUI拿到sessions目录锁、CLI拿到operations目录锁，然后各自启动runtime；即使每个目录都“只有一个写者”也不满足平台唯一所有者。

| 错误 | 必须处理 |
|---|---|
| `BackupCheckpointUnavailable` | 保留等待方/超时信息，等待受控空闲或重新预览范围，不复制变化中的文件后标完整 |
| `BackupDependencyMissing` / `BackupIntegrityFailed` | 拒绝发布或激活，标明缺失引用/不符摘要，保留源和staging诊断 |
| `RestoreSchemaUnsupported` / `RestoreTargetChanged` | 不覆盖目标；提供兼容版本或重预览入口，不自动降级数据 |
| `OwnerIdentityMismatch` / `OwnerRecoveryRequired` | 拒绝连接/写入或接管；查询Host证据，不根据超时强杀 |
| `OwnerVersionConflict` / `OwnerEpochStale` | 保留原owner/任务，显示版本或重新取快照入口，不重发旧操作 |
| `HostAuthorityUnavailable` / `HostAuthorityConflict` | 阻止受影响的公共资源新准入，保留原claims与只读诊断；不能新建私有账本抢占 |

## 5. 执行阶段与验收

P0固定以上Schema、数据根身份、容量默认值、备份依赖和owner选主证明方式。P1实现owner、操作控制空间与会话/账本一致恢复；知识/采集模块接入时提供自身checkpoint/reservation/pin适配。P6在实际发行包演练完整恢复与旧版本并存，不能只在测试进程内模拟文件复制。

| 验收ID | 正常与故障输入 | 必须结果及证据 |
|---|---|---|
| AP13.05 | 会话/账本/知识引用持续变化时备份；在复制/验证/恢复/激活边界崩溃；破坏依赖文件；跨机器凭据不可解密；备份后撤权；显式预建异卷空目录→复制到另一账户且无catalog记录→外部路径/工程重映射→不存在的新根；Journal含受保护配置前像；预览后换manifest/映射/祖先联接、抢建目标或空目录新增内容、创建与定位映射持久边界中断 | 共同checkpoint和hash可验证，只有完整manifest可恢复；空目录无业务revision仍可用，预览零创建业务根，外部来源不依赖原catalog，源/映射/目标变化在写前拒绝，原op恢复不重复建根；受保护前像仅作声明排除的历史引用，普通备份无秘密正文/保护密文且可恢复历史，精确回滚需原材料/当前授权，源pin保留；新generation不复活运行/批准/claim，撤权不回退，凭据明确重绑定；原根及新增数据保全，恢复后可读原会话/证据。保存冻结请求/目标意向、manifest、检查点、故障位置、引用核对和实际恢复记录 |
| AP13.06 | 两个数据根的多生产者争用同卷；预留后外部占满磁盘、写失败/卷不可用；公共authority失联；期间取消与状态查询；GC与新引用/备份并发 | 同authority原子预留，无重复可用余额；失联阻止新准入，既有任务受控停止且无无限缓冲，取消不等大日志持久化；失败不假成功，恢复后事实可核对；active/unknown/pinned及用户数据不被删。保存跨根容量/预留轨迹、控制延迟、截断/恢复回执、清理前后摘要 |
| AP02.07 | GUI/CLI/托盘并发冷启动同根；路径别名；starting崩溃、旧PID复用、无响应owner、版本冲突、旧epoch迟到；两个独立根竞争同DUT、最后一个Agent槽位及同卷容量，使用另一SID/恢复根 | 同物理根只有一个有效owner，受支持实例绑定同公共authority；不同SID无历史数据越权，不支持共同仲裁时拒绝相关执行；subagent许可、实际进程资源、设备和容量不因另开根重置。未知不接管、不强杀，确认失效后换代核对，恢复不复制活动claim。保存root/authority/Host claim/进程树/两层epoch及执行次数证据 |

故障测试使用隔离数据根和可控磁盘故障注入；不得填满用户系统盘或损坏真实备份。测试结果回填[验收矩阵](../../AGENT-PLATFORM-ACCEPTANCE.md)与`docs/IMPLEMENTATION.md`，记录来源版本、原始错误、限制与未执行项。
