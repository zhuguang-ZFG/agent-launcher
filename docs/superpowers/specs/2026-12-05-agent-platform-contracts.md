# Agent 平台 v1：接口、数据与恢复契约

状态：拟实现契约，2026-12-05。与[总 spec](2026-12-05-embedded-agent-workbench-design.md)共同阅读；这里定义跨模块必须遵守的行为，TypeScript/C#实际类型在P0落地并测试。

## 1. 协议信封与兼容性

所有控制命令使用版本1信封，参数保留结构，禁止将任意shell字符串作为所有工具的通用输入。

```typescript
interface CommandEnvelope<T> {
  protocolVersion: 1;
  negotiationDigest: string;
  operationId: string;
  workspaceId: string;
  sessionId?: string;
  attemptId?: string;
  expectedRevision?: number;
  name: string;
  payload: T;
}
interface EventEnvelope<T> {
  protocolVersion: 1;
  eventId: string;
  streamId: string;
  streamEpoch: string;
  operationId?: string;
  sessionId?: string;
  attemptId?: string;
  sequence: number;
  kind: string;
  timestampUtc: string;
  payload: T;
}
interface OperationReceipt<T> {
  operationId: string;
  state: "accepted" | "running" | "succeeded" | "failed" | "cancelled" | "interrupted";
  result?: T;
  error?: { code: string; message: string; retryable: boolean; diagnosticId: string };
}
```

GUID/UUID规范化字符串为ID，UTC ISO8601为传输时间；物理测量时间另有设备时钟基准。sequence在同一streamId/streamEpoch内单调递增，session/attempt是资源身份而非所有事件的必需序列域；eventId去重。握手返回协议、产品/Pi/Host版本、工具能力和运行manifest摘要。未知major拒绝；字段兼容按§23协商的精确schema处理，仅该schema明确允许的非执行展示字段可忽略，未知控制/安全字段、未知必需能力均拒绝，不能静默删字段后成功。错误展示中文可操作信息，诊断码稳定。

不得在两端共享TypeScript类型后省略运行时校验；Host独立验证。处理顺序为连接/调用者身份鉴权、当前根/操作的访问授权、按第10.1节查询原OperationJournal，再决定是否需要新操作的执行校验。相同OperationId和原冻结请求摘要返回原操作的当前权威回执；同ID不同冻结摘要返回 `OperationConflict`。权限epoch、会话revision或凭据刷新不能被重新填入旧请求后改变其摘要。历史查询不派发副作用，也不因返回成功历史而恢复执行权限；无读取权限时拒绝或按明确策略返回脱敏状态，不能先泄露原结果。新执行仍独立核对当前路径/对象/状态/授权。重连客户端先查状态/订阅，不盲目重试副作用。

默认单帧1MiB，最多32个待答控制命令；大日志/波形以Artifact引用分页读取，不塞入一帧。stdin/stdout协议与stderr诊断分离。错误帧、过大帧不能执行。客户端传输故障仅更新本地ConnectionState为disconnected或resyncing，并将缓存状态标stale；不能由客户端把Session.phase或OperationReceipt.state改成interrupted。Host确认运行失联或副作用未知时才按恢复规则发布权威interrupted；连接恢复先查询原操作，不当作未执行。

ConnectionState（connecting/connected/disconnected/resyncing）、Session.phase、OperationReceipt.state、Journal执行阶段和取消requested/acknowledged/settled是不同维度。accepted/running不证明工作完成；succeeded/failed/cancelled由权威结果持久后发布，cancelled只证明停止已确认，不表示撤销已有副作用。interrupted表示需核对，允许后续权威证据使其收敛，不能作为资源已释放或可自动重试的终态。领域结果保留partial/blocked等业务事实，不另建与公共回执相矛盾的执行状态。

F04首次冻结说明：平台v1尚未发布；首版控制信封固定包含`negotiationDigest`，引用本连接的精确协商结果。bootstrap握手使用独立schema，不套尚未协商的控制信封。该字段不是向已发布strict v1追加；后续任何字段改变均发布新的精确schema。UUID传输使用小写连字符形式，摘要使用小写64位SHA-256十六进制，计数/代际/revision为非负安全整数，要求从1开始的序号另按对应契约收紧。

## 2. 服务边界及最小方法

| 服务 | 方法/输入 | 输出/关键规则 |
|---|---|---|
| WorkspaceService | openProject(path)、listTargets(projectId)、saveTarget(id, revision, config)、delegateTask/awaitTaskRuns/cancelTaskRun/taskRunStatus | 稳定ProjectId/TargetId、来源；revision冲突拒绝；任务执行树见第18节 |
| SessionService | create(project,target,model,prompt)、prompt(CommandEnvelope<PromptSubmission>)、enqueueInput/withdrawInput、proposeQuestion/answerQuestion/cancelQuestion、listSessions/searchSessionHistory、rename/archive/unarchive/fork、cancel/status/resume | PromptRequest/Submission及分阶段输入能力见第16节；问题有独立revision和同操作回执，历史写入受授权且不改Journal原文；fork有新session身份，不复用活动attempt |
| ToolBroker | preview(tool,args)、approve(previewId,hash)、execute(approvalId,op)、status/cancel | 冻结参数/资源/许可、工具结果与产物；批准不能扩大范围 |
| ModelRouter | listModels(source)、capabilities(model)、stream(frozenRequest)、cancel(op) | 结构化流/工具/usage/error；禁止提交后重放 |
| ExtensionService | previewInstall、install、enable(scope)、disable、update、rollback、diagnose | manifest/权限/版本/进程；不执行导入的未知脚本 |
| KnowledgeService | import/preview、ingest/cancel/status、query(scope,filters)、openCitation、reindex/delete、backup/restore | 来源版本、片段/引用、任务；删除或更新不保留无标识陈旧索引 |
| MemoryService | list/inspect/search、propose/extractCandidates、previewChange/applyChange、previewExport/export、prepareRecall/validateRecall、recordFeedback | 长期记忆候选/版本/scope/来源、显式共享、纠错/遗忘与发送前核对；完整契约见第19节，不把记忆管理等同知识检索 |
| PromptService | validate/compose/preview、saveDraft/publish、bind、compare/rollback/evaluate | 有效文本/版本/来源/预算；运行冻结 |
| TerminalService | open(project,profile)、attach/detach/snapshot、acquireWriter/releaseWriter、write/resize/close/status | Host托管PTY；目标身份、写入回执与恢复见第2.3节；终端文本不是Agent协议 |
| DebugService | connect/control/query/disconnect | DebugSession事件、typed结果、实机lease或仿真会话身份及符号身份 |
| MeasurementService | discover/configure/arm/capture/stop/read/export | MeasurementSession、CaptureArtifact、单位/能力/时间/丢样 |
| DeviceService（E10既有设备/串口入口） | list/inspect、previewAccess、open/capture/read/subscribe/unsubscribe/send/reconfigure/close、stopCapture、inspectNetwork/previewNetworkChange/applyNetworkChange | connection/capture/subscription身份分开，统一串口/TCP/UDP流和Wi-Fi控制；Host/lease/Journal复用，完整字段及读写/外发边界见资源专项 |
| MigrationService | preview/apply/status/resume/restore | 冻结计划/源目标摘要/备份/冲突；不能猜映射 |

Renderer 和 CLI 调用公开的Embit服务接口。内部 Node runtime 请求工具仍经 ToolBroker。插件 API 权限及直接 OS 访问沿第 12 节的信任规则。

### 2.1 模型直连与用量归属

ModelBinding 冻结用户配置的 provider、模型、凭据身份、网络、当前授权和预算。普通兼容 API 调用只记录能核验的实际连接和用量。F08 账本对每个模型请求保留单一结算记录。Embit工作区服务可查询原回执、费用与取消状态。

来源当前准入使用[模型配置专项§4](2026-12-05-model-configuration.md)的SourceAdmissionState，由S01/S04原配置owner按root/sourceId维护；严格Schema沿原`packages/contracts/src/models.ts`登记，来源subject、lifecycleRevision与draft/published/disabled状态不依赖已退役的桥接契约。model.manage的disable通过同一ModelConfigurationChangePlan冻结sourceId/expectedLifecycleRevision、subject、前后状态及全部受影响引用/权限，原owner CAS与最终dispatch准入排序；不能凭旧ModelBinding绕过当前停用/撤权，也不另建来源状态库。已派发请求继续保留原OperationId、结果、取消事实和用量对账，停用不等于撤销已发生的副作用。

draft/disabled拒绝普通新请求；重新发布所需的受控探测仅按模型专项§7/§9.2的原ModelProbePlan、独立OperationId、固定用途/目的地/fixture和有界预算准入，并核对当前来源subject/lifecycleRevision及授权。当前策略禁止探测或凭据/权限已撤销时仍拒绝，旧探测批准不能跨新fence。探测不改变publication，只有明确重新启用且证据/当前授权满足的publish预览可恢复普通准入；草稿、回滚、角色绑定和探测不隐式启用。历史schema/回执保持原字节，旧BridgeActionPlan不恢复为现行写入口。

产品默认采用跨根共享的`subagentConcurrency=4`，实际配置N必须在本版已验证支持范围内，统计同时持有执行许可的非根TaskRun，递归后代共用配额。根协调Agent不计为subagent，但其实际模型、进程与工具资源仍须准入；后台服务/renderer也不计subagent。TaskRun数量、subagent执行许可和Host实际runtime进程claim分别核对，不承诺一任务一进程，也不以进程数冒充subagent并发数。设备lease、模型并发/限额、构建并发及Host进程容量分别控制，不能用全局一个mutex阻塞所有不相关工程。跨根共用的HostAuthority身份/代际、资源仲裁存储和SID隔离按[数据生命周期第4节](2026-12-05-agent-platform-data-lifecycle.md)固定，根owner不能各自建立独立槽位/设备/卷容量真相。旧启动器实例数量不定义subagent配额；其历史夹具不证明新平台subagent并发。

Windows终端用Host托管ConPTY，Renderer的xterm仅收发和显示；尺寸变化、Unicode/ANSI、粘贴/选择/复制与进程退出单独验证。关闭明确的终端会话停止其拥有的进程，切换/隐藏面板不停止；不能因普通终端标签关闭误杀另一Agent。向终端发送命令是用户操作或已授权工具，模型不能通过终端输出中的文本获得执行权。

### 2.2 CLI输出和退出码

CLI的 `--json` 输出一个版本化OperationReceipt/查询结果或脱敏错误JSON文档，不夹杂事件分片、进度颜色/人类提示；诊断走stderr。事件订阅仍用公共EventEnvelope与cursor，由CLI内部恢复；未来公开事件流另按§23发布显式格式，不改变现有单JSON语义。具体TTY/无TTY、首配、文本输入与等待边界见[命令专项§2.6](2026-12-05-commands-build-simulation-performance.md#26-cli产品形态首次使用与终端合同)。退出码：0=请求成功完成或只读查询成功；1=执行失败；2=无效输入/配置；3=缺授权；4=依赖/资源不可用；5=中断/状态未知；130=用户取消且已确认停止。异步 `--detach` 可在accepted后退出0，但JSON必须包含operationId和state=accepted，不能填succeeded；调用方用status查询最终状态。EOF/客户端断开、stdout断管或客户端等待到期不当取消、不重放，未确认终态退出5，显式cancel按权威结果返回。历史已发布strict schema与摘要不回写；新CLI控制DTO由F11沿§23登记。

### 2.3 终端、窗口与停止退出

`TerminalTarget`固定`rootId/restoreGeneration/terminalId/terminalGeneration/processClaimId`，连接鉴权仍以真实根绑定为准。Host唯一持有ConPTY和所属Job，TerminalService唯一归并屏幕与输出状态；Renderer xterm是投影，不重新启动shell来恢复界面。`TerminalSnapshot`包含target、cols/rows、phase（starting/running/closing/exited/recovery-required）、screenStateRef、screenFormatVersion、outputCursor `{streamId,streamEpoch,sequence}`、当前writerLease摘要，以及必填`lastInputSequence/resizeRevision/inputFrozen`。屏幕与控制水位在同一协调提交中取得；screenStateRef固定内容hash，覆盖主/备用缓冲、光标、终端模式、滚动区域与未完成解析状态；纯文本日志不作为等价屏幕快照。

attach先取同一水位的屏幕快照，再按第10.2节回放增量；屏幕格式不兼容或游标过期需重新取可解析快照，不能把旧ANSI片段套到新shell。恢复投影期间禁止xterm的onData/终端自动应答回灌到PTY；协议应答由唯一服务端处理，多个只读窗口不能重复发送应答。输出有界分段并受容量/pin策略保护，截断/缺口可见；Host或进程身份丢失显示recovery-required，不自动重启进程或重放输入。

多窗口只允许一个`writerLease {id,epoch,clientId}`，其他视图只读；正常移交在同一输入协调域推进epoch，旧writer输入拒绝。write使用原CommandEnvelope绑定target、writerLeaseId/epoch、单调inputSequence、bytesDigest和受控字节正文；accepted仅表示请求已持久接收，`writeResult`区分written/partial/rejected/unknown并在可证明时记录writtenBytes。written仅证明字节已写入PTY，不证明shell命令成功。重复OperationId返回原结果；断管后查询原记录，不重发未知或部分输入，发生partial/unknown时冻结该writer的新输入并提供明确核对/新租约入口，不能自动补发后缀。输入序号与写入顺序在同一协调者串行化，越序拒绝，不自动当作粘贴成功。

resize绑定同一target/writerLease及递增resizeRevision，过期尺寸不覆盖新值；只读附加窗口不改变共享PTY尺寸。显式close绑定原claim并停止其所属进程树，核对排空后才exited；旧target不能关闭重开的新terminalGeneration。关闭标签若表示关闭终端须明确该动作，隐藏/切页、detach、UI断开只移除视图。粘贴、Unicode/ANSI、选择/复制、尺寸与真实进程退出分别验证。

两种计数的作用域均是完整TerminalTarget，从新target的0开始；换窗口、断线或writerLease移交均不重置。新write必须为`lastInputSequence+1`，新resizeRevision必须大于已提交水位。写入序号在原Journal接收该输入的持久提交中占用；accepted后即使拒绝执行、partial或unknown也不复用，准入前拒绝则不占号。移交请求核旧lease身份/epoch，成功只将epoch推进1并返回同一提交水位的完整TerminalSnapshot，新持有者据此构造下一请求；禁止客户端从0猜号。移交保留inputFrozen及未决回执，不能用换租约绕过partial/unknown核对；解除冻结须原协调者取得原操作的确定证据或完成显式恢复。进程恢复读回原水位，无法证明水位时recovery-required，不能清零放行。F04验证schema/状态转换与旧lease/旧序号拒绝；F06/F07验证实际PTY及跨窗口移交，F12消费同一快照。

F06工作区侧的`OperationDispatcher.submitTerminalWrite(context, operationId, request, authorizationBinding, definitionDigest, configurationDigest)`以认证窗口`clientId`校验租约，以`actor`校验主体权限；两者不得互用。目标、序号、写者租约及正文hash同原Journal准入提交，正文不写入账本。工作区以已提交操作序列为输入水位；适配器在实际写入前另核对Host当前目标、根屏障及租约。`partial`记录实际前缀并冻结，未知保留占用并冻结；原可信核验解除冻结不改旧回执、不补发、不回退水位。错误码`WriterLeaseStale`由终端准入返回时只拒绝该操作；只有存储边界失去写者或提交不确定才关闭数据库连接。复验必须用同一库：旧窗口拒绝且未占号，合法窗口随后只写一次。

正常关窗只detach并进入后台；托盘创建失败须保留或恢复可达窗口，不能让任务及取消入口一起消失。显式`stopRootAndExit(rootId,restoreGeneration)`在RootOwner建立该根准入fence，与创建runtime/terminal、输入消费及第18节子任务准入排序，随后关闭输入接收并停止/核对该根现存队列、runtime、终端及后代。共享HostAuthority、其他根和旧应用不属于退出范围。全部已确认停止后才报告停止完成；未知保留draining/recovery-required并提供重开诊断，重开不撤销fence或自动派发。磁盘写失败仍按数据专项优先发送停止，不能因无法保存退出记录假报持久成功。

F06的Host内部`DrainRoot(binding)`仅收尾该根已登记的terminal与非终端进程树，不代表整个`stopRootAndExit`。非终端进程先挂起加入专属末级Job，经`PrepareRootProcess(binding, operationId, …)`持久登记原binding、OperationId、claim与OS进程事实，再由`ResumeRootProcess(binding, claimId)`在同一准入域内恢复；重复OperationId或跨根claim拒绝。根屏障与待收尾集合在同一准入锁中确定，定向停止与等待原Job排空在锁外。只有原末级Job已确认空才报告实际停止；不可核实的目标留作`unresolved`。`fenceError`与`processRecordError`分别报告屏障和停止记录的失败，写入失败仍停止已有对象并保留原claim，不能报告持久成功。验证两根共享祖先Job时只停止目标树（包括后代和未恢复进程），另一根继续运行；错误做法是按PID停止、关闭共享Job或把失败的持久提交当成释放依据。

F06受信终端管道只接受已绑定的工作区进程、认证窗口以及已提交预约。终端写入帧受1 MiB限制，诊断仍受原64 KiB限制。原输入已发生但回执未读时，重连不再重放原预约；客户端应按原OperationId经Journal查询或保留未知。已接受连接即使因EOF进入Broken也须复位，不能仅在`IsConnected`为真时断开。复验须观察控制台输入、旧预约拒绝及下一笔正常回执，不能仅依赖断线异常。

工作区附加使用`HostAuthority.ConfirmTerminalAttachment(workspaceClaim, session)`在同一根准入域核对原工作区、终端注册实例和原Job；附加配置发送前及工作区应答后均须通过。关闭中、已关闭、不在原登记集合或原进程已退出返回`TerminalTargetStale`；Job归属丢失返回`OwnerRecoveryRequired`。附加前的拒绝不关闭工作区；应答后的核对失败销毁本次连接，不承诺附加。仅匹配root绑定或仍能读取旧快照都不能证明终端可附加。回归须使用真实工作区，验证旧代际拒绝后，同一进程可附加后继代际并按原Journal回查。
终端回执在实际OS对端身份、nonce和原OperationId复核后才解释，且只允许合法结果或明确拒绝之一。原预约重放返回`InputSequenceMismatch`，不把管道断开或拒绝伪装为零字节写入成功。

F06内部只读查询通过`terminal.queryWrite(reservation)`访问原Host；`OperationDispatcher.reconcileTerminalWrite(context, operationId)`从原Journal重建预约和已提交窗口，不接收客户端提供的正文、结果或替代目标。只有原目标、进程claim、writer、序号、摘要、长度和OperationId全部匹配，才返回Host仍持有的同一写入证据。工作区在查询前与结算事务内核现行控制权。完整`written`或经证据确认且与原记录一致的`rejected`在原Journal追加有界核对证据并释放该操作的hold；旧`interrupted`回执、请求摘要和序号均不改。部分、未知、无证据、错绑、超界计数或撤权不释放hold；未记录窗口的历史操作不能猜一个clientId去查。该路径不处理Host部分/未知后的显式重新授权，不得用查询清除Host的冻结。

验收至少覆盖：写入后丢失回执，重开原SQLite按原ID取证只写一次；新授权后的下一笔必须用下一序号；证据缺失、超界/部分/未知和等待Host期间撤权均保留hold。正确：查询原预约并追加证据；错误：重发原按键以便获得一个新回执，或把无证据当成零写入。

F06实际工作区绑定的内部管道先核对当前Windows对端是原托管Node，接收`u32le(32) + challenge`并返回`u32le(32) + HMAC-SHA256(launchKey, challenge)`。`launchKey`只经继承通道交给原进程，不进参数、环境、账本或日志。Node验证同一连接上的证明后才发正文；Host复核实际对端与挑战nonce后接原`terminal.write`或`terminal.queryWrite`帧，每连接只处理一条，不重试。不符即关闭，不当作已写零字节。验证必须以实际控制台区分旧输入与下一笔不同字符，并重开原SQLite核实回执、证据及未结占用；只用Node计数或只验证HMAC不足以通过该子场景。

工作区终端授权使用独立随机的同机管道名，不占用机器权威的固定发现管道。端点及启动密钥同经继承通道交付；端点名称不产生授权，不创建第二个Host或设备仲裁者。实测须在发现监听已存活时附加终端，并同时通过原发现身份核对和终端原预约查询。

F06/F07/F12实现并验证实际PTY→屏幕快照→重连、双窗口writer移交、部分/未知写入不重发、托盘失败、停止退出与并发创建；映射AP12.04、AP13.04、AP13.07、AP22.02。

## 3. 数据实体与唯一写者

| 实体 | 必须字段 | 写者 |
|---|---|---|
| Project | id/root/realPathIdentity/rootRevision/name/revision、worktree绑定、文件排除规则 | WorkspaceService；各worktree的root/source revision按工程生命周期专项协调 |
| DocumentSnapshot | projectId/worktreeId/rootRevision/path/diskHash/bufferId/bufferRevision/bindingRevision/bindingState/dirty/contentHash/byteFormat | DocumentService；bindingState为bound/deleted，bindingRevision跟随已持久路径变更，deleted的path仅最后位置；字节摘要/编码与文本摘要分开，缓冲区和绑定有唯一协调者 |
| Target | id/schemaVersion=2/projectId/identityRef/boardIdentityRef?/toolchainRef/buildProfile/deviceBinding/revision | WorkspaceService；领域身份见下方统一HardwareTargetIdentity |
| SessionIndex | id/projectId/targetId/piSessionFile/runtimeVersion/modelBinding/promptSnapshot/title/createdAt/updatedAt/archivedAt?/parentSessionId?/forkPoint?/revision/historyIndexRevision/cursor{streamId,streamEpoch,sequence} | SessionService；不存密钥；title/归档/分支来源由Journal事件投影，历史搜索索引是可重建投影，禁止只存lastSequence失去代际 |
| Attempt | id/sessionId/frozenManifest/hostClaim/state/startedAt/finishedAt | Host执行权+Service投影，以Host回执为准 |
| Task | id/acceptanceItems/dependencies/checkpoints/budget/state；依赖含requiredSubjectDigest | WorkspaceService；Agent只能提出变更，审查/验证subject见工程生命周期专项 |
| TaskRunTree | treeId/rootTaskId/rootRunId/rootOperationId/revision、按第18节保存的父子节点/准入/权利/预算引用及waitReason? | WorkspaceService；引用原Journal/Host claims，不建立第二执行账本 |
| SessionInputEntry | entryId/enqueueOperationId/sessionId/admissionEpoch/acceptedSequence/mode/payloadRef/submittedContentDigest/state及消费操作引用 | SessionService；第16.5节的持久队列，同一服务准入排序 |
| UserQuestion / UserAnswer | questionId/questionRevision/treeId/taskRunId/sessionId/sourceOperationId/suspendedToolCallId?/promptRef/inputSchema/options?/required/state; answerId/questionId/questionRevision/answerOperationId/actorSid/answerPayloadRef/payloadDigest | SessionService；WorkspaceService只投影TaskRun等待态，问题/答复是原Journal/Event的不可变记录，不另建待办账本 |
| Approval | id/op/intentDigest/resources/permissionSnapshot/expiresAt/actor/state | ToolBroker；intentDigest不含Approval自身ID，撤权另查当前epoch |
| ArtifactManifest | id/type/path/hash/size/sourceRevision/toolVersions/targetId/op | ArtifactStore，内容不可变 |
| CredentialRef | id/provider/principalIdentity/bindingRevision/scope/storeKind | 凭据服务；secretVersion单独维护，Renderer仅看状态和脱敏名称 |
| KnowledgeSource | id/uri/hash/version/scope/license/extractorStatus | KnowledgeService |
| Citation | sourceId/version/chunkId/pageOrLine/range/hash/confidence | KnowledgeService，随会话引用冻结 |
| PromptSnapshot | templateIds/versions/hashes/variablesDigest/sourceRefs/effectiveHash | PromptService |
| DeviceLease | id/deviceIdentity/dutId/fixtureId/hostEpoch/deviceGeneration/dutGeneration/fencingToken/ownerAttempt/purpose/acquiredAt/state | Host设备管理 |
| MeasurementSession | id/deviceLease/captureConfig/firmwareArtifact/clockDomain/state | MeasurementService/Host |
| IndexGeneration | id/embeddingIdentity/dimension/normalization/extractorVersion/chunkerVersion/sourceSnapshot/manifestHash/state | KnowledgeService；就绪后原子发布 |
| ScopeRevocation | scopeId/epoch/revokedSources/revokedCapabilities | 权限服务；新请求核对当前epoch |
| MemoryRecord / MemoryRecallSnapshot / MemoryTombstone | 采用记忆专项的版本、scope、来源/适用条件、召回快照及MemoryForgetLedger删除水位字段 | 单一MemoryService；索引沿Knowledge适配器，操作/外发/预算/备份沿已有服务 |

`Target`以`HardwareTargetIdentity`作为硬件身份的唯一权威来源。涉及硬件目标的构建、仿真、资料、记忆、FPGA/CPLD、PLC及DeviceService均引用同一个不可变身份版本。板卡通过同一Target的`boardIdentityRef`单独绑定。目录识别确定对象及其来源，各操作由精确工具/环境/目标组合、所需身份字段与支持证据判定可用性。纯静态文件声明图不创建Target：按文件依赖专项的static上下文绑定真实source/document/parser manifest；compiled上下文另核实际target/environment/compile database。Host/UI性能按性能专项绑定实际机器/OS/CPU/产品/runtime/workload，不为通过校验虚构芯片身份；涉及固件目标的结论仍核精确硬件身份。

```typescript
type HardwareDomain = "mcu" | "fpga" | "cpld" | "plc" | "custom";
type HardwareCatalogDomain = HardwareDomain | "board";
type CatalogSourceScope = { kind: "public" }
  | { kind: "root-local"; rootId: string; principalIdentity: string };
interface CatalogSourceRef {
  id: string; revision: number; digest: string;
  sourceId: string; sourceVersion: string; sourceDigest: string;
  scope: CatalogSourceScope;
  location: { kind: "public-uri"; uri: string }
    | { kind: "content"; contentRef: ContentRef };
  editionOrRevision?: string;
  retrievedAt: string; licenseRef?: ImmutableReference;
}
interface HardwareCatalogSnapshot {
  schemaVersion: 1; id: string; version: string; digest: string;
  domain: HardwareCatalogDomain | "mixed";
  origin: "vendor" | "community" | "user-local" | "mixed";
  localOwner?: { rootId: string; principalIdentity: string };
  sources: CatalogSourceRef[];
  entriesManifestRef: ImmutableReference;
  coverage: { scopeDescription: string; includedProducts: string[];
    excludedProducts: string[]; unresolvedProducts: string[];
    sourceCoverage: Array<{ sourceId: string; scope: string;
      sourceRecordCount: number; importedEntryCount: number;
      rejectedRecordCount: number; ambiguousRecordCount: number;
      unresolvedRecordCount: number; aliasConflictCount: number }>;
    lastReviewedAt: string };
}
interface HardwareTargetIdentity {
  schemaVersion: 1; id: string; revision: number; domain: HardwareDomain;
  identityState: "exact" | "ambiguous" | "unresolved" | "custom-unverified";
  catalogSnapshotRef: ImmutableReference; catalogEntryRef?: ImmutableReference;
  candidateEntryRefs: ImmutableReference[];
  rawManufacturer?: string; rawModelOrOrderCode?: string;
  normalizedManufacturer?: string; normalizedFamily?: string;
  canonicalModel?: string; canonicalPartNumber?: string;
  canonicalOrderCode?: string; aliases: Array<{ value: string;
    kind: "marketing-name" | "legacy-name" | "order-code" | "vendor-alias";
    sourceRef: ImmutableReference }>;
  silicon?: { deviceOrDie?: string; stepping?: string; revision?: string;
    temperatureGrade?: string; speedGrade?: string; package?: string;
    pinoutRef?: ImmutableReference; errataRefs: ImmutableReference[] };
  mcu?: { architecture?: string; core?: string; memoryVariant?: string };
  fpga?: { programmableLogicKind: "fpga" | "cpld"; configurationKind?: string;
    deviceSupportPackageRef?: ImmutableReference };
  plc?: { cpuModel?: string; hardwareRevision?: string; firmware?: string;
    runtime?: string; runtimeHostOs?: string; runtimeHostArchitecture?: string;
    deviceDescriptionRefs: ImmutableReference[];
    modules: Array<{ slotOrPosition: string; manufacturer?: string;
      modelOrOrderCode: string; hardwareRevision?: string; firmware?: string;
      deviceDescriptionRef?: ImmutableReference; sourceRef: ImmutableReference }> };
  unknownFields: string[];
  fieldSources: Array<{ fieldPath: string; sourceRef: ImmutableReference }>;
  sourceRefs: ImmutableReference[];
}
interface HardwareBoardIdentity {
  schemaVersion: 1; id: string; revision: number;
  catalogSnapshotRef: ImmutableReference; catalogEntryRef?: ImmutableReference;
  candidateEntryRefs: ImmutableReference[];
  manufacturer?: string; modelOrOrderCode?: string; revisionLabel?: string;
  bomRef?: ImmutableReference; schematicRef?: ImmutableReference;
  componentTargetIdentityRefs: ImmutableReference[];
  rawLabels: string[]; sourceRefs: ImmutableReference[];
  fieldSources: Array<{ fieldPath: string; sourceRef: ImmutableReference }>;
  identityState: "exact" | "ambiguous" | "unresolved" | "custom-unverified";
  unknownFields: string[];
}
interface HardwareCatalogEntryFields {
  silicon?: HardwareTargetIdentity["silicon"];
  mcu?: HardwareTargetIdentity["mcu"];
  fpga?: HardwareTargetIdentity["fpga"];
  plc?: HardwareTargetIdentity["plc"];
  board?: { revisionLabel?: string; boardType?: string;
    componentOrderCodes: string[] };
}
interface HardwareCatalogEntry {
  schemaVersion: 1; id: string; digest: string; domain: HardwareCatalogDomain;
  rawManufacturer?: string; rawModelOrOrderCode: string;
  normalizedManufacturer?: string; canonicalModel?: string;
  canonicalPartNumber?: string; canonicalOrderCode?: string;
  aliases: Array<{ value: string; kind: "marketing-name" | "legacy-name"
    | "order-code" | "vendor-alias"; sourceRef: ImmutableReference }>;
  fields: HardwareCatalogEntryFields;
  lifecycle: "active" | "not-recommended" | "obsolete" | "unknown";
  lifecycleSourceRef?: ImmutableReference;
  fieldSources: Array<{ fieldPath: string; sourceRef: ImmutableReference }>;
  sourceRefs: ImmutableReference[]; unknownFields: string[];
}
```

`entriesManifestRef`指向ArtifactStore中的不可变有界分段目录，完整列出entry ID/摘要、源记录定位及覆盖结果；每个`catalogEntryRef`及`candidateEntryRefs`均须属于所引用快照的manifest。快照`domain`为单一领域时，其manifest只可含该领域entry；为`mixed`时逐entry保留领域，不得把混合快照误当成某一领域的完整覆盖。entry不反向引用包含它的snapshot，HardwareTargetIdentity不引用board，HardwareBoardIdentity只引用其元件HardwareTargetIdentity，Target同时引用芯片身份与可选板卡身份，保证来源→entry→snapshot、芯片身份→board→Target与SystemGraph的摘要依赖无环。`HardwareBoardIdentity.catalogEntryRef`与候选引用仅用于`domain=board`目录项。目录entry的`fieldSources`必须引用同快照中的一个或多个不可变`CatalogSourceRef`；目标身份和板卡身份的`fieldSources`可引用此类目录来源，或其`sourceRefs`中列出的独立核验Artifact。每个声明事实字段、别名及板卡字段均须有匹配`fieldSources`，其`sourceRef`必须属于身份的`sourceRefs`；精确身份还须保留非空原始型号/订货码及其来源。`CatalogSourceRef.scope=public`表示可跨根复用的来源；`root-local`必须绑定`rootId`与`principalIdentity`。`origin=user-local`必须包含本地来源并匹配`localOwner`；`origin=mixed`只要含任何本地来源也必须匹配`localOwner`。`CatalogSourceRef`自身以id/revision/digest被引用，`location=content`只接受经授权选定的ContentRef。目录entry与解析身份共用`HardwareCatalogEntryFields`表示silicon、MCU、FPGA/CPLD、PLC及board字段。entry的`domain=mcu/fpga/cpld/plc/board`必须分别含唯一对应的mcu/fpga/plc/board payload组，其中`fpga.programmableLogicKind`还须与`domain=fpga|cpld`一致；`silicon`是与领域无关的共有字段，不能替代领域payload。芯片目标的`domain=mcu/fpga/cpld/plc`必须分别含唯一对应的mcu/fpga/plc payload，FPGA/CPLD `programmableLogicKind`须与domain一致；Target身份不能使用`domain=board`。`domain=custom`允许仅保留原始标识与未知字段，不得伪填已知领域payload。Board entry只用board payload表达板卡目录属性，其组件由独立HardwareBoardIdentity引用；不能把板上器件字段复用为板卡身份。缺字段可列入`unknownFields`，Schema拒绝跨领域、多领域或不匹配payload。每个entry至少有一个同快照来源，所有已填字段、别名及板卡字段都须在`fieldSources`/对应来源中可追溯。必要身份投影公开`chipModel=canonicalModel`、`orderCode=canonicalOrderCode`、`packageId=silicon.package`、`siliconRevision=silicon.revision`及独立board revision；旧字段缺失保留unknown。目录entry的型号字段与目标投影相符，解析/设备核对取得的新属性须保留各自来源，不能借目录记录的存在覆盖原始读值。

目录快照是可追溯的来源数据版本，不以“已收录所有型号”作无边界承诺。`coverage`必须点明所覆盖的厂商、产品线、发布日期/版次、来源文件和明确排除/未解析范围；验收完整性是该冻结范围内记录数、冲突数、未知数均可复算且没有静默丢弃，不是对全球SKU穷举。原始拼写、完整订货码及后缀、来源页/行或产品记录ID一并保留；别名只增加映射，不改写原值。目录源更新生成新快照，旧工程、证据和知识引用继续指向旧摘要。来源不可核验、同名冲突或字段不足时状态为ambiguous/unresolved，并列出缺字段，不通过字符串相似度自动选取。所有新Target身份与板卡身份均绑定不可变目录快照，包括用户本地导入和没有命中的unresolved查询；目标身份快照域必须为对应领域或`mixed`，板卡身份快照域必须为`board`或`mixed`。`identityState=exact`表示原始型号/订货码在指定快照及其来源范围内唯一匹配，不表示step/package/firmware等所有属性均已知；此时须有唯一`catalogEntryRef`且`candidateEntryRefs`为空。`ambiguous`不设置`catalogEntryRef`且须列出至少两个候选entry，`unresolved`须说明已查验的来源范围且无候选，`custom-unverified`保留用户确认和缺项、不自动宣称厂商事实，并引用`origin=user-local`快照及其唯一entry。凡操作合同声明为required的身份字段必须有来源支持，否则该操作保持unverified或blocked。运行时Schema还必须拒绝domain与MCU/FPGA/CPLD/PLC payload不匹配、以及同一身份携带多个领域payload的对象。

非标/定制芯片、FPGA/CPLD变体、PLC整机或OEM模块按实际领域登记，无法归类时使用`domain=custom`；另有独立`domain=board`目录项表达板卡及其修订，不冒充器件。原WorkspaceService的目标配置preview/apply接收用户选定的原始铭牌、图纸、BOM、厂内料号及其他ContentRef来源，生成`origin=user-local`的HardwareCatalogEntry及HardwareCatalogSnapshot，并要求`localOwner`绑定当前rootId/principalIdentity，列明仅覆盖本次提供的目标和缺字段，并登记相应HardwareTargetIdentity/HardwareBoardIdentity。local source只保存已选ContentRef身份、摘要和来源定位，不写裸文件系统路径或复制原文进目录；该快照及其内容留在绑定的本地权限域，不能并入可移出的vendor/community catalog。`origin=mixed`若含任何root-local source，也必须绑定该root/principal且按本地数据处理。预览只读，apply按原CommandEnvelope/OperationId/CAS发布新快照及Target revision；导入档案不执行脚本、连接设备或外发资料。只有用户声明而缺独立核对的属性保留`custom-unverified`与逐字段来源。目录中的唯一映射、用户确认与具体操作的验证分别记录；有来源的自定义档案可按与商用型号相同的操作合同核验并取得具体能力，缺必要字段时仅阻对应操作。Target v1中只有`chip`等文本的历史记录保留原字节并只读呈现；显式核验后创建新Target revision，历史Artifacts与记忆的旧target引用不重绑。

状态索引初始使用有schemaVersion的原子JSON；高频事件追加分段日志、完成记录不可变；知识全文/元数据用独立索引适配器，不能把其他服务写入同一未经协调数据库。采用SQLite时固定驱动、迁移和事务测试，不把锁文件冲突吞掉。

数据根按workspaces/sessions/operations/artifacts/knowledge/extensions/prompts分区；用户源码只在授权工程目录中。日志/波形/文档索引均显示大小与保留策略；清理索引缓存不能删除原资料/固件/验收证据。低磁盘导致写入失败必须显式失败并保留已有回执，不自动删除旧项目。测量每次采集必须有maxDuration/maxBytes；用户选择导出原始数据，默认不随普通诊断包上传。

每目录有单写者/排他锁、临时写flush和原子replace/backup。损坏/未来schema读失败可诊断，但不能新建空文件覆盖。恢复先核对schema和完整性，再询问权威执行状态。多进程意外同时写入应拒绝，而不是最后写入者胜出。

## 4. 授权、路径与秘密

授权级别：只读项目/资料；项目文件写入；执行工程脚本；硬件读取/采集；硬件写入/复位；模型实际请求；扩展安装/能力；生产配置切换。各级独立绑定具体对象和已冻结参数。用户已对明确任务授权可在该范围持续执行，不把每个只读步骤变成弹窗。

预览绑定源码/diff/命令参数/固件摘要/设备/工具配置。批准后变化返回 `PreviewStale`；取消或超时的批准不可复用；客户端离线不等于默许。无界面模式需要对应范围的预置授权，不能有绕过所有校验的通用yes。

项目根以真实路径身份验证，拒绝联接点逃逸；根内路径也需阻止凭据文件/排除项。读取和写入在打开后再次核对目标身份；用户同时编辑返回冲突。日志脱敏并限制大小；不记录Authorization、OAuth refresh token、完整环境、私人配置正文。

构建工程脚本/插件作为代码拥有其进程权限，Windows Job仅管理进程生命周期。权限UI不得把这些机制描述为全面沙箱。扩展默认独立进程，不能导入主进程获得任意权限。

模型 API 凭据仅由Embit Host 保护服务保存和使用。日志、普通备份、崩溃目录与导出均不含密钥或令牌。

## 5. 生命周期和崩溃恢复

| 失败点 | 必须行为 | 禁止行为 |
|---|---|---|
| UI退出/断开 | 后台任务继续，重连查询/补事件 | 自动重启Agent或释放设备 |
| 模型响应中断 | 记录已收到内容/错误/usage未知；用户决定下一操作 | 自动换账号重发已提交请求 |
| runtime崩溃 | attempt中断，Host核对Job/工具，待权威结束 | 仅因无心跳标成功 |
| Host丢失/系统重启 | 重核boot/process identity/claims，未知占用保留 | PID复用当原进程，自动释放并行写 |
| 工具执行后回执前崩溃 | 读取操作日志/产物/设备状态，无法证明则interrupted | 自动再执行烧录/写文件 |
| session索引损坏 | 只读诊断/备份恢复，原文件留存 | 用空聊天记录重建成功 |
| 插件崩溃 | 拒绝待处理请求，隔离并可禁用/诊断 | 主程序一起退出，静默启用旧权限 |
| 索引摄取中断 | 从已完成阶段恢复，检查源摘要 | 把部分索引标完成或重复全文 |
| 迁移中断 | 根据冻结计划/写入回执继续或恢复 | 使用已变源配置重新猜映射 |

取消具有 requested/acknowledged/settled三个事实，UI不能收到ack就显示所有工作停止。普通操作默认30秒无活动诊断阈值；构建/采集/调试由各任务配置时限，持续事件可表明活跃。超时只是控制失败，不是副作用已停止。

## 6. 调试与测量具体契约

DebugSession的被调试subject与运行位置正交判别：`subject.kind="cpu-firmware"`绑定ELF hash、firmware/build manifest及符号映射；`subject.kind="programmable-logic"`绑定设计快照与probe-map/ILA信号映射，不要求虚构ELF或CPU寄存器。实机FPGA subject还须绑定准确器件/part、实际bitstream/网表摘要与设备代际，signal采集固定probe配置/触发/时钟域。`targetKind="hardware"|"simulation"`独立决定运行身份：hardware绑定DUT/芯片/探针、代际与DeviceLease；simulation绑定SimulationSessionId、profile revision/modelHash和虚拟资源代际，禁止提供或要求物理DeviceLease。只有adapter声明支持的subject×targetKind组合可连接；CPU寄存器/DAP能力不能因logic subject或bitstream存在而推定，硬件logic capture也不能由simulation波形代替。连接前分别核验subject及运行身份，每个控制命令有OperationId，DAP/MI或logic capture结果与目标状态区分。支持的能力由adapter返回；不可支持的RTOS/SWO/硬件断点不显示为可执行。寄存器/内存读有范围上限，写/复位/重新配置有冻结批准。表达式求值若可能执行目标代码，按写操作处理。

Debug subject精确合同由原F04/E12 owner在既有debug协议发布新版本，E23消费。CPU subject必需elfRef、firmwareManifestRef及symbolMapRef。programmable-logic subject必需designManifestRef、probeMapRef及signalClockManifestRef；其binding再严格区分hardware与simulation：hardware必需programmedBitstreamRef、netlistRef及configurationEvidenceRef，证明当前设备代际已加载的bitstream与probe-map匹配；simulation只绑定原仿真设计快照，不要求尚未生成的bitstream。binding.targetKind必须与DebugSession.targetKind一致，不得把计划或旧退出码当当前配置证据。trigger/arm/capture沿原OperationId、实际arm回执与有限采样配置；取消只在原采集确认停止后释放自身claim。测试覆盖无CPU无ELF的合法逻辑采集、CPU缺ELF拒绝、错bitstream/probe-map、旧代际/旧arm及simulation误用物理lease。旧strict客户端对新subject明确unsupported，不降级或改写旧schema。

CaptureConfig必须包含通道映射、采样率/模式、最大时长/字节、触发、量程/阈值、协议解码参数和时间基准。Artifact保存原始数据摘要、有效/丢失样本数、触发位置、单位/精度、校准/设备信息和时钟同步状态。量化/采样误差与仪器指标进入测量结果；不把所有频率小数显示成真实精度。

数字/模拟/功率设备能力分别声明。I²C至少包含SCL/SDA、阈值、地址模式、解码状态；SPI包含SCK/MOSI/MISO/CS、CPOL/CPHA、bit order/word length；UART包含baud/data/parity/stop/inversion。缺参数不猜为确定解码。

主动激励/总线发送/电源控制额外声明channel与电压/电流/时长限制、停止语义和失联行为。适配器若不能保证失联停止，执行前显示实际行为；不得假称fail-safe。被动测量、调试、烧录不同lease目的的兼容性由设备策略表决定，不一刀切抢占。

### 6.1 Agent使用串口、网口与Wi-Fi

串口、网口与Wi-Fi的模型访问必须同时遵守[资源访问专项](2026-12-05-agent-resource-access.md)：Host持有句柄，模型只取得限域工具与有界流；接收/发送/配置/监听分权，持续流进入模型仍核Context/Egress/费用。DTR/RTS打开副作用、半写未知、同IP换板、Wi-Fi切换的网络影响均有独立反例。E10按串口→有线TCP/UDP→Wi-Fi子轮次实现，不以无限raw socket或通用shell绕过原租约。

### 6.2 firmware.inspect：固件静态检查接入合同

**范围与版本：** 本节细化总spec§6.1.1，属于待实现合同，不代表工具已注册。只检查原ArtifactStore中已封存的ELF/Intel HEX，不接受文件路径、URL、设备地址或内联固件。工具ID和CommandRegistry ID均为`firmware.inspect`，合同`apiVersion=1.0.0`；F04按§23发布新的精确schema及摘要，禁止原地扩展已发布strict schema。服务为E12原分析模块的受管adapter，不新增进程/设备/任务服务。

**签名与字段：** 使用§1的`CommandEnvelope<FirmwareInspectRequest>`、`OperationReceipt<FirmwareInspectResult>`及原ToolBroker的status/cancel；外层name为firmware.inspect，operationId/workspaceId及权限身份不重复塞入payload。下列DigestReference沿现有`{id: UUID, digest: Sha256}`；UUID和摘要按§1格式，所有对象拒绝额外字段。

```typescript
interface FirmwareInspectRequest {
  projectId: string;
  worktreeId: string;
  artifactRef: DigestReference;
  artifactManifestRef: DigestReference;
  buildResultRef: DigestReference;
  format: "auto" | "elf" | "intel-hex";
}
interface FirmwareInspectResult {
  artifactRef: DigestReference;
  artifactManifestRef: DigestReference;
  buildResultRef: DigestReference;
  sourceDigest: Sha256;
  environmentDigest: Sha256;
  format: "elf" | "intel-hex";
  fileBytes: number;
  reportRef: DigestReference;
  analysisContract: ApiContractRef;
  evidenceKind: "static-analysis";
}
```

`projectId/worktreeId`为UUID；三个引用必须在当前workspace/project/worktree读取范围内，buildResult必须为succeeded，manifest必须属于该buildResult且包含所选artifact；服务从封存BuildResult取得sourceDigest/environmentDigest，不能信任客户端自报来源。输入证明仍保留BuildResult.inputValidity/inputProof/automaticUseEligible原值：unproven产物可作显式静态查看但不得升级为已认证构建；首条工程闭环的通过另要求原E03/E04输入证明。没有合法来源链的导入文件不属于本版接口，不以空引用伪装。

完整报告以JSON Artifact保存：`{schemaVersion:1, request:FirmwareInspectRequest, sourceDigest, environmentDigest, analysisContract, inspection:FirmwareInspection}`。结果及报告中的`sourceDigest/environmentDigest`均使用公共`Sha256`类型，严格schema约束为64位小写十六进制；服务还必须核对其值来自封存BuildResult，不能因格式合法就信任调用方。FirmwareInspection采用现有`packages/embedded-tools/src/analysis/types.ts`的精确判别联合，F04随本合同封存schema；elf分支包含fileBytes/bitness/endianness/elfType/machine/entryPoint/sectionCount/loadSegments/limitations，intel-hex分支包含fileBytes/recordCount/dataBytes/entryPoint/entryPointKind/segments/limitations，禁止合并两分支字段。ELF地址、大小类64位值沿现有十六进制字符串输出，不转为可能丢精度的JSON number；HEX无入口时保留null。报告不含原固件字节，不宣称目标兼容、烧录安全或Flash/RAM利用率。结果返回报告引用，完整报告通过原Artifact读取权限获取；送模型仍走F08上下文与外发判断。

**大小、时间与取消：** 固件非空且最多16MiB；ELF各表项/输出段最多4096，HEX最多262144记录及4096输出段；完整报告UTF-8最多4MiB，控制结果包含信封最多64KiB，超限整体失败，不截断后报成功。服务只读取封存Artifact，读取前核声明长度，流式读取时计实际字节并校验同一份消费字节的摘要，不能先hash路径再重开另一文件。分析与报告封存总时限30秒（从running起使用单调时钟，不含准入排队）；UI线程不执行解析。受管分析执行单元在读取/解析/封存阶段响应取消，最大100ms协作检查间隔；超时要求停止并等待单元退出。当前同步纯函数不是取消验收证据，E12实现分块检查或可停止执行单元后才能声明支持取消。

取消沿原Journal排序：结果已持久化先返回原终态；否则取消成功须已停止读取/解析且不再发布成功结果，写cancelled。超时已确认停止为failed/ToolFailed，未确认停止为interrupted，保留原操作查询，不以客户端超时推断停止。重连/重复operationId查询原记录不重算；同ID异摘要为OperationConflict。成功结果发布前再次核对当前读取授权，撤权不泄露报告；仅写受管报告/账本，不改工程、不启动编译器、不申请设备lease。

**校验与错误矩阵：** 公共回执沿现有error.code/diagnosticId，不新增随意字符串到OperationErrorCode。diagnosticId指向受管诊断记录，其领域reason使用下表固定值，包含可选非负字节offset和脱敏说明，不回显固件正文；所有本工具失败retryable=false，修正后由用户发起新操作。

| 条件 | 公共error.code / 领域reason | 必须观察到的行为 |
|---|---|---|
| 未知字段、无效引用格式、format非法 | InvalidInput / InvalidRequest | 零Artifact正文读取，零解析 |
| 无读取权或读取/发布前撤权 | PermissionDenied / AccessDenied | 不暴露受限内容；已开始的执行停止并按原账本收尾 |
| handler未交付或当前缺可用分析模块 | CapabilityUnavailable / InspectorUnavailable | 不注册假成功handler，不回退shell |
| 来源记录缺失、引用关系/摘要不符、消费字节被替换 | EvidenceIncomplete / MissingProvenance 或 EvidenceStale / ArtifactChanged | 不解析为可信本次结果；完整缺失与不匹配分别留证 |
| 空/损坏/截断固件或显式格式与内容不符 | ToolFailed / InvalidFirmware | 对应解析失败，显式格式不自动换解析器 |
| auto无法识别或已识别格式含不支持特征 | CapabilityUnsupported / UnsupportedFirmware | 不回退BIN、不猜地址或器件 |
| 输入/表项/段/记录超限 | ToolFailed / FirmwareTooLarge | 有界拒绝，不继续分配稀疏地址范围 |
| 完整报告或控制结果超限 | ToolFailed / ReportTooLarge | 不发布截断成功结果 |
| 30秒到期且已确认停止 | ToolFailed / InspectionTimedOut | failed；停止未确认则interrupted，原ID查询 |

**正常/基本/反例及必测断言：** 正常例为E04本次真实构建ELF的原引用→报告引用→回到同一源码/构建；基本例为有合法构建来源的HEX静态查看，不提供设备结论；反例为拿另一worktree的ELF或旧manifest检查当前构建，必须在可信结果发布前拒绝。测试必须覆盖摘要被替换、显式格式不回退、损坏/超限、取消与完成竞争、撤权、重连查询不重算及UI选择变化后旧结果不覆盖。错误做法是把任意路径送给解析函数后标记“可烧录”；正确做法是经原Artifact读取与ToolBroker校验来源，只发布绑定摘要的静态证据。场景与owner映射见总spec§6.1.2及AP补充门禁。

## 7. 运行包、升级与性能验收

生产manifest至少记录product/build、Pi SHA+patch digest、固定Pi模型目录生成输入digest、protocol、Host、依赖锁、文件hash、schema兼容范围、许可证/SBOM位置。模型目录数据锁/生成输出和source/product构建契约沿[F03](../plans/2026-12-05-flash-foundation.md)唯一清单定义；此处引用其已冻结摘要，不另建生成输入或清单格式。Electron内Node与Pi目标Node版本需要P0/F03兼容probe实测核对；不支持时选择受许可的独立runtime并记录版本，产品打包和实际SDK回合到F09/F13验收，不能把完整工作台当F03前置或默默调用用户任意node。Windows首发支持x64；其他平台只有适配和验证后才标支持。

升级不改变活动会话/插件版本；数据迁移前有备份和预检，降级不读取未来schema后覆盖。旧包与配置回滚独立，运行中升级要等适当停止/新会话，不强杀设备输出。

P0登记硬件/版本基线和后续测试数据：至少10万行日志、1万条文件树、1000条会话记录、千万采样点分块波形、三种窗口/DPI、一个持续流式与后台构建。实际UI测量从F12及相应工程/测量包实现后执行，F03不以这些尚未存在的页面/后端为完成条件。预期UI可输入/取消/切换，无无限集合增长；交互延迟/内存/启动时间记录p50/p95与峰值，再固定相对回归阈值。[UI规范第15节](2026-12-05-agent-platform-ui.md)另外固定本地正确可见反馈P95≤100ms目标，按每类预热后至少50次真实输入测量，后台完成耗时独立记录；不得用相对基线回归通过覆盖此绝对目标。未测前不编造性能结果；持续操作超过1秒的主线程冻结或无法取消均为硬失败。

## 8. 评测与错误分类

稳定错误码：ProtocolUnsupported、InvalidInput、PermissionDenied、PreviewStale、OperationConflict、ResourceBusy、CredentialExpired、ProviderRateLimited、ProviderInterrupted、ToolFailed、DeviceDisconnected、SymbolMismatch、CaptureOverflow、SourceChanged、MigrationConflict、StateCorrupt。retryable仅表示可由用户/调度策略重新开始新的操作，不代表自动重放已提交副作用。

新增专项错误使用同一错误注册表：上下文AttachmentInvalid/ContextTooLarge/EgressDenied；构建/仿真/实验InputUnproven/VirtualGenerationMismatch/SnapshotInconsistent/FrozenDependencyChanged/FirmwareIdentityUnverified/CaptureNotArmed/CaptureCorrelationMismatch；数据备份/容量/owner和工程首启/ChangeSet/编码/rebind的完整code分别由第17节链接的专项错误表定义。P0集中生成或校验联合schema，禁止各模块随意新增同义字符串。CapabilityUnsupported表示后端不支持，CapabilityUnavailable表示已支持能力的依赖/配置当前不可用，UI不混用两者；全部保留公共diagnosticId与retryable含义。

ModelSourceBindingMismatch 沿原注册表登记。引用 kind 或模型/来源配置矛盾时明确拒绝。状态查询、取消和错误恢复沿原 Journal。S01 交接 Schema 及序列化正反例。

所有跨模块事件可用OperationId追踪；诊断包默认脱敏，源代码/完整文档/波形大文件需明确选择。每个协议、迁移和插件API变更需要相应兼容/恢复测试。测试夹具必须标记synthetic，不能混入真实硬件/上游成功统计。

## 9. P0候选决策与后续实现验收

P0固定候选、来源/许可、兼容风险及验证方案；只有该阶段已存在的probe/源码闭包需要立即运行。下表“完成阶段”由现有任务包持有，后续生产服务/页面/设备实证不成为F03的前置；候选记录不等于能力已交付。

| 决策 | P0输入/候选选择标准 | 完成阶段及实际交付物 |
|---|---|---|
| Electron/Node/Pi组合 | 固定候选版本及Node ABI/runtime约束，确定是否需要独立Node | F03运行不依赖服务/账号的兼容probe并锁版本；F09验证实际SDK回合/取消/恢复，F13验证独立产品包/运行manifest |
| 上游源码构建/补丁组织 | 固定Pi SHA、相关上游回归、依赖和模型目录生成输入 | F03交源清单、数据锁、补丁记录及可复现source构建；F13交完整product构建与包测试 |
| MCP SDK版本 | 读取固定版本官方文档/许可并锁候选，不凭README版本号推断可用 | S05完成支持矩阵、实际握手/工具/取消及兼容测试；P0仅保留候选版本和风险 |
| 知识索引驱动 | 候选Windows可打包性、全文/向量与事务格式、离线/规模验证方案 | S07/S08验证实际驱动/格式、删除/事务恢复、离线索引、备份及性能；F03不等待索引服务 |
| DAP/MI适配 | 核对Cortex-Debug所需VS Code依赖/许可边界，列可复用和需重写模块 | E09/E12完成adapter协议/目标探针及调试回执实证；缺硬件按对应包保留受阻 |
| UI与源模块移植范围 | 固定ZCode组件依赖/许可和Pi/Aider提示词工具契约，列最小候选模块 | F12完成真实布局/输入与行为回归；提示词实际SDK接入由F09、版本/评测由S09及S10分阶段验收 |

这些是执行任务，不是向用户推回的常规选型问题；候选不满足条件时记录具体失败并选可验证替代。每包只凭对应实际证据关闭自己的阶段，后续失败可回修候选但不倒填早期成功。真实板卡/仪器/账号是外部输入，按HANDOFF表在相应阶段询问，不从样例推断用户设备。

## 10. 操作持久化、事件重连与预算并发

### 10.1 副作用前的唯一持久化边界

F04固定`protocol-v1`摘要编码采用RFC 8785 JSON Canonicalization Scheme：拒绝undefined、非有限数、重复对象键、未配对代理码点和非JSON对象；属性按UTF-16码单元序排序、数组保留顺序、字符串不作Unicode归一化，数字按ECMAScript有限IEEE-754表示、负零编码为0。对无空白UTF-8规范字节计算SHA-256；ID/revision等整数上限仍由各自schema限制，不能因通用数字编码支持浮点而放宽身份字段。双端须用同一组数字/转义golden vectors，不能假定默认serializer输出一致。F05负责intent/request字段投影和持久原值，不能对整个任意信封自动求摘要替代字段定义。

ToolBroker/Host为每个操作维护权威OperationJournal，记录不可变请求、资源、批准绑定、执行阶段和回执。操作定位使用经鉴权连接绑定的rootId/restoreGeneration与OperationId；owner重启不改变此业务身份。客户端不能通过自报另一数据根读取或执行其操作；导入的历史操作不能变成恢复根的可执行请求。

规范化算法在protocol-v1固定，区分两个摘要：`intentDigest`覆盖具名操作、规范化参数、实际内容/资源、工具/配置版本、显式前置revision及CredentialRef的principalIdentity/bindingRevision；不含Approval自身ID、传输入口或当前动态值。`requestDigest`覆盖intentDigest与首次提交时冻结的authorizationBinding（明确ApprovalId或已有范围授权的引用/版本/批准时epoch），原值随请求持久化，不在重试时用当前状态重建。旧requestHash字段统一迁移为有明确用途的intentDigest或requestDigest，不让二者共用一个含糊hash。Approval绑定intentDigest，避免自身ID参与自己的摘要；同一Approval只绑定一个OperationId。

已存在OperationId时，调用者通过身份和该操作的当前读取授权后，按保存的原始字段核对requestDigest，返回原操作的当前回执；不能重新解析当前命令定义、读取新源内容、替换凭据版本、消费批准或再次入队。即使旧定义已卸载、模型已切换或会话revision前进，该查询仍按原记录处理。旧操作尚未派发时，返回记录本身不触发执行；原调度器在派发前检查当前授权，撤权则以PermissionDenied拒绝该未执行操作。调用者篡改原参数/批准绑定则OperationConflict，不能以查询路径掩盖新请求。

新操作校验并冻结后，dispatch前独立核对当前permission/revocation epoch、对象前置条件、定义可用性、凭据绑定及有效性；核对结果作为`DispatchDecision`（operationId/requestDigest、currentPolicyEpochs、principal/bindingRevision、usedSecretVersion、allow/reason、checkedAt）留证，不改requestDigest。普通OAuth刷新/同身份令牌轮换只改变secretVersion，不改变历史摘要；未派发操作可以使用当前有效secret，前提是principal、作用域和绑定未变且仍获授权。换账号、scope收缩、bindingRevision变化或撤权分别拒绝/重预览，不能把其当刷新绕过批准；secret正文从不进入摘要、事件或日志。

执行意图和批准消费必须在同一持久提交中记录，不能依靠两份独立JSON写入碰巧一致。撤权提交与dispatching准入在同一授权协调域排序，epoch核对到准入提交之间出现变化须拒绝或重新核对，不能使用已失效的DispatchDecision。已dispatch操作在随后撤权时按当前取消规则处理；同OperationId查询只返回权威事实，不自动继续/重发，也不因新epoch伪造OperationConflict。读取权限同时被撤销时拒绝返回受限结果，但保留账本与执行占用。

顺序：`prepared（冻结请求）→ authorized（批准绑定）→ dispatching（意图/消费已flush）→ 执行外部动作 → result（结果/产物已flush）`。accepted仅在对应记录持久后返回，完成事件仅在结果持久后发布。实际原子存储可由单写者事务或单一原子替换记录实现，F05必须证明边界而非只选择技术名。

dispatching后缺少权威结果时，状态为effect-unknown，映射为interrupted，锁定受影响资源待核对；即使换OperationId也不能绕过资源待核对状态。只有可证明未执行、可证明已完成，或用户明确选择新的恢复操作后才继续。对外部模型/设备不宣称普遍exactly-once；保证不因未知状态自动重放。每个阶段注入崩溃，UI/CLI并发重试及Host重启均需验证。

### 10.1.1 一个prompt内的模型请求身份

`SessionService.prompt` 的 OperationId 表示整轮提交。首轮生成及每次工具返回后的模型请求各有原 OperationJournal 子操作。F09 Pi 循环建立这条关联，F08、S01 与 S04 复用。TaskRunTree 管理任务与 Agent 关系，模型子操作使用已有 Agent 的运行槽。

ModelRequestLink及下面ToolEventSource的会话事件投影只用于确有父prompt/session的普通循环；独立probe trial、research、evaluation等生成仍用原领域parent/trial与独立请求Operation，不要求parentPromptOperationId/session/attempt，更不能新建假会话。无会话事件沿原领域stream发布，只有实际关联会话时才投影为SessionEvent。

```typescript
interface ModelRequestLink {
  schemaVersion: 1;
  operationId: string;
  parentPromptOperationId: string;
  sessionId: string; attemptId: string;
  requestOrdinal: number;
  previousModelOperationId?: string;
  contextSnapshotRef: { id: string; digest: string };
  modelBindingRef: ImmutableReference;
  admissionEpoch: number;
  requestDigest: string;
}
type ToolEventSource =
  | { kind: "model"; sourceModelOperationId: string; parentPromptOperationId: string }
  | { kind: "agent-runtime"; bridgeCallRef: ImmutableReference };
```

冻结的 v1 Schema 保留 ToolEventSource 的 agent-runtime 分支和 CommandPreview 的 BridgeActionPlan，仅供解析历史记录。新工具事件使用 model 分支。运行时、命令注册及执行入口拒绝生成或执行旧反代方案。

该记录由原SessionService/runtime适配器在同一准入协调域分配，contracts原owner登记严格Schema，禁止客户端或模型填写子ID/序号。`requestOrdinal`为父prompt内从1递增的正安全整数；首项无previousModelOperationId，后续项指向同父/attempt的上一登记请求，组合`parentPromptOperationId+requestOrdinal`唯一。序号计登记请求，不计成功次数；未派发失败项仍保留且序号不复用。它绑定精确ContextSnapshot与冻结ModelBinding，不以当前UI选择、响应自报ID或SDK临时对象地址代替。Journal中子operationId的不可变请求/摘要及父子映射在预算预留、网络派发前持久；requestDigest仍按§10.1计算，冻结输入包含父关联/序号/Context/ModelBinding及实际请求manifest，不把requestDigest字段自身或后生成的预留/结果摘要纳入自身计算。映射可分页读取，受父操作当前访问权约束，不无限塞进快照。

每次模型生成用自己的子 OperationId 进入 F08 ledger、Egress 和 provider。事件 text、tool-candidate、model-terminal 与 model-usage 同时给外层 parentPromptOperationId。工具操作有自己的 ID，并保留 toolCallId。状态和错误通过原 OperationId 查 Journal。

工具 tool-start、tool-update、tool-result 的 ToolEventSource 必须匹配原模型子操作与父 prompt。恢复以持久身份配对。只有模型配置专项 §5 允许且已证明未派发时才允许准备另一个候选，使用新的子请求 ID。

工具候选经[模型专项§10.4.1](2026-12-05-model-configuration.md#1041-完整响应与工具准入)核对完整响应、终态、Schema 和当前授权。工具返回后封存真实配对的 child ContextSnapshot，再按未关闭的父准入登记下一模型子操作。单个模型子操作结束后，父 prompt、输入队列与下一请求的权限和预算仍按各自权威判断。

父取消、模式失效、预算停止与模型子操作登记/网络派发/工具派发共享原准入fence排序；先关闭父准入后冻结已登记子清单，拒绝尚未dispatch项并取消/核对在途项。取消后的文本/usage只补原子操作记录，不能重新登记下一请求或激活工具候选；已dispatch工具仍按真实回执收尾，未确认不得假报停止。模型终态与tool-ready提交之后、工具实际dispatch之前也须重核该fence。不得用子请求成功抵消父取消或令SDK默认循环继续。

重入父prompt只查询父/子记录和既有结果，不再分配ordinal、创建模型子操作或预留。进程恢复先读父子映射、Journal及Pi检查点：已dispatch/未知子请求不重发；已完成模型/工具结果只重建投影/配对；只有在原请求身份下可证明未dispatch且满足原恢复政策和当前准入时，原调度器才可继续既有准备项。断流/取消不会自动补答或创建新子请求；用户显式续作沿新prompt身份。迟到终态/usage按原子ID去重，不能结算另一请求、将父失败改成功或恢复旧准入。

### 10.2 快照与事件的连续订阅

F04统一快照边界：首次prepare之前`contextSnapshotRef`可缺省；一旦准备过上下文，快照保留当前已封存引用，不能用缺省掩盖丢失。§16.5的输入状态也属于同水位快照：`inputCapabilities/inputAccepting/admissionEpoch/inputEntries/submissions`；后两者采用SnapshotItems分页，提交关联为原`{sessionId,draftId,draftRevision,submittedContentDigest,operationId}`。prompt的accepted包含同一`submission`，工具等非prompt回执不伪造草稿关联。有界eventId去重存于客户端接收上下文，不加入权威SessionSnapshot；超过保留边界按快照重新同步，不无限保留或静默忽略缺口。

输入状态采用明确的快照失效通道：新增会话级`input-invalidated`事件，payload严格为`{revision,admissionEpoch}`，不携operationId/attemptId。SessionService每次改变上述五类输入投影时，在同一权威提交中推进会话revision并发布该事件；不能仅发送phase或只通知发起窗口。事件沿原stream/epoch/sequence连续交付，不把可能超帧的整队列塞进state。所有持续连接窗口接到新的连续失效事件后立即进入resyncing，暂停新prompt/queue/steer准入并保留草稿，收到accepted也不能解除失效；停止/查询通道继续可用。接收器保留该事件的接收水位及最低revision/admissionEpoch，返回CursorExpired要求snapshotAndCursor；同stream/epoch快照不能早于失效sequence，快照revision/admissionEpoch均不得低于通知。旧事件按已接收水位去重，不能用旧快照把开关重新打开；新epoch按权威恢复规则核对后安装。纯reducer同样返回CursorExpired，不只推进phase。F04交付双端样本，F07负责P1发布/刷新，S10负责queue/steer条目变化；两窗口中A取消、B不断线也必须看到关闭及新代际，之后显式恢复再次经失效通知刷新。

服务提供 `snapshotAndCursor(resource)`：原子返回状态及 `{streamId,streamEpoch,sequence}` 水位。客户端从该水位之后回放，再转实时流；不能先查状态再无游标订阅。设备/插件/索引等非会话资源也有明确stream；服务重启保持已持久stream，丢失历史或更换序列域必须更换epoch。


日志回放可分页，游标已过保留期返回`CursorExpired`并重新取快照；epoch不符返回`StreamReset`，序号缺口返回`EventGap`。SessionSnapshot必须有revision、currentOperations、pendingApprovals、pendingQuestions、terminalReceipts、cursor及上述输入投影字段；contextSnapshotRef首次prepare前可缺，此后保留真实封存引用。待批准摘要绑定approvalId/operationId/intentDigest/到期与当前状态，待回答问题绑定questionId/questionRevision/taskRunId/sourceOperationId/state。不能仅凭phase重画无对象卡片。currentOperations包含仍在取消/核对的操作身份及回执，大结果沿同水位分页/Artifact引用，不突破1MiB帧；快照/历史读取仍检查当前访问权限。

SessionEvent按kind校验typed payload。操作相关accepted、text、tool-candidate、model-terminal、model-usage、tool-start、tool-update、tool-result、settled、error均带operationId。模型和工具事件的归属沿§10.1.1，实际工具另有toolCallId，批准和回执事件带可恢复摘要。会话索引更新、问题提出/答复/作废和归档变化使用同一SessionService事件流，可没有新的模型操作但必须有稳定eventId及会话revision。settled必须携带已持久OperationReceipt并只结算匹配操作。Session.phase由权威state事件更新。待核对的interrupted保留于currentOperations。客户端断开时通过快照和cursor恢复，回放只读。慢客户端在有界队列断开并返回恢复游标，控制、批准、问题和终态事件须可恢复。

### 10.3 预算预留与未结用量

模型请求发送前，F08 账本原子预留输入估计、max-output 与定价版本，覆盖项目、账号和会话的同时限制。普通 Pi 循环按每个模型子 OperationId 预留、发送和结算。同一子请求经不同入口查询仍归原记录。父 prompt/Task 额度约束各子记录并汇总。预算回执关联原 Journal。

实际 usage 按模型子 OperationId、来源和 adapter 版本归一累计及增量。重复和迟到事件只更新对应请求。独立用途沿其 parent/trial 关联。生成终态、父提交终态和用量结清分别由权威记录确认，缺失或断流用量保留待核对，迟到账单不重开执行。

价格/币种/计费单位、估算或实测性质明确显示；未知价格可使用token/调用次数限额，不能宣称精确美元硬上限。外部供应商最终计费可能滞后，预算是平台准入与停止策略，不保证远端账单绝不超额。已提交请求不因余额不足换账号重放；对账后释放/调整，保留历史。

## 11. 编辑缓冲区、设备拓扑与电源事件

### 11.1 未保存的编辑内容

工程读取必须说明使用disk或明确的DocumentSnapshot；Agent上下文、patch预览、构建分别记录其版本。用户未保存缓冲区不能靠diskHash相同判定可安全覆盖。默认Agent只读可选缓冲区快照；写入需同时校验diskHash和bufferRevision，有dirty文档时暂停应用并提供保存后重预览/三方比较/另存，不自动丢弃用户内容。

默认构建已保存的工程快照；有相关dirty buffers必须提示并让用户选择保存重建或明确构建磁盘版本，结果标明该选择。两窗口编辑同文档由DocumentService协调revision，崩溃恢复草稿遇磁盘变动进行三方比较；CLI同样检查活动编辑状态，不能从UI旁路写覆盖。

改名/删除及仅大小写改名沿工程专项§2/§3.2的expectedDocuments与DocumentBindingTransition执行：两端活动文档集合参与预览/准入，磁盘不存在不等于没有目标草稿。确认改名后原bufferId保留并取得新path/bindingRevision，删除后草稿标deleted；旧绑定保存拒绝并保留文本，不能隐式重建旧路径。磁盘完成而绑定提交前崩溃时，核对原Journal并补同一持久绑定，不重做文件动作；UI/CLI重连读取权威快照。

### 11.2 DUT与代际化资源租约

增加DutId/FixtureId/电源域映射：探针、串口、分析仪通道和电源通道可属于同一被测板。冲突策略在DUT层评估，复位/断电增加dutGeneration，USB重枚举增加deviceGeneration，Host重启改变hostEpoch。批准、DebugSession、MeasurementSession均绑定这些身份；适配器在实际命令提交处检查fencingToken，旧进程迟到命令拒绝。

多设备操作采用原子lease-set，或规范资源ID排序/失败回退，禁止持有一资源无限等待另一资源的相反申请。取消排队请求释放本批尚未使用资源；已执行/未知状态资源按恢复规则保留，不靠租约超时推断设备已停止。用户确认接线/topology映射后才允许跨端点主动控制，不能凭VID/PID推断同一板。

### 11.3 睡眠/休眠/锁屏/恢复

锁屏不默认停止任务，也不变成批准；需要交互的操作继续待批准。收到suspend时停止派发新的主动硬件动作，记录在途操作和可查询输出状态；不能假定操作系统一定给予足够时间做收尾。对需要持续控制的操作可按明确会话设置请求系统保持唤醒，仍须处理强制休眠。

resume后重新核对设备代际/连接/电源/批准，未通过前不继续写板或主动输出；采集记录数据间隙，不能把睡眠期间时钟跨度当连续样本。模型断流和工具超时回到原操作查询，不重放。耗时/截止时间使用单调时钟与系统电源事件，UTC用于记录/外部账期；墙钟被校准不能使批准重新有效。系统无法确认输出已停止时显示未知并要求核对。

## 12. 插件信任、撤权与发布来源

v1明确两种扩展：声明式贡献（仅数据/工具配置，由已审计Host执行）和可信本机代码（Node/MCP子进程等，同当前用户OS权限）。后者的权限列表仅约束本平台broker API，不能限制其直接fs/net/child_process；安装页须准确说明，不能宣传未实现的沙箱。来自未知来源的可执行扩展默认不自动运行；用户授权安装可信代码后运行。若以后提供真正受限执行层，单独定义能力并用直接OS访问用例证明，不借用当前权限标签。

版本冻结与权限撤销独立：禁用默认阻止新调用；撤销权限/账号立即增加scope epoch，拒绝已批准但未dispatching的旧调用。运行中操作按能力请求取消并跟踪实际结果；无法确认停止保持未知，不因UI已禁用就标停止。卸载代码等待相关进程结束，保留用户数据。插件/skill版本冻结不能冻结已经撤销的权利。

包内hash仅证明完整性；自动更新需校验受信发布源与固定公钥/签名或等价经认证清单。定义首次信任、密钥轮换/撤销和离线验证；同ID同version不同digest不得静默升级。用户手工导入可以选择明确摘要的来源，但应标手工信任，不能伪装官方认证。更新包与manifest一起篡改、换发布者、过期/无效签名均应拒绝自动更新，回退版本仍核对schema和来源。

## 13. 硬件读取、测量判定和知识撤权

### 13.1 读取不一定没有副作用

寄存器/外设区元数据包含 `readSideEffect: none | read-clear | fifo-pop | unknown`，并绑定经核对的芯片/硅修订/SVD/勘误来源。对read-clear/FIFO或未知外设区禁用默认周期刷新，单次读取按明确授权执行并记录副作用。面板打开不应自动清状态或读空FIFO；缺失/不可靠SVD不能假装安全。表达式/内存查询同样可能触发总线访问，不能一律视为普通只读。

### 13.2 测量不确定度与结论

结果区分value、unit、resolution、uncertainty、误差模型/coverage、校准有效性、时间同步质量。规则冻结接收区间及guard-band；仅当测量区间在规则允许范围内且数据/校准充分时通过，整个区间在允许范围外时失败，跨阈值或缺误差依据时为证据不足（验收受阻）。不能仅因中心值落区间内就判通过。

跨仪器延迟/边沿关联需有最大同步误差约束；超出时不得输出确定时序结论。现有“采样不足/截断/丢失”规则仍有效。波形UI展示判定依据/区间，人工覆核与自动判定保留各自来源，不能覆盖原证据。

### 13.3 索引代际与上下文撤权

IndexGeneration固定embedding provider/model revision、维度/归一化、OCR/extractor/chunker版本和source snapshot。同维度不代表向量空间兼容；查询锁定一代完整索引。重建在新代进行，校验全部必需部分后原子切换，旧查询完成或显式终止；不混代排序。中断保留原可用代，模型不可用时全文降级并标原因。

文档操作区分“移出检索”“撤销后续使用”“删除原文/派生内容”。每次组装模型请求、导出、恢复或分支时核对当前scope/revocation epoch；内容来源血缘覆盖片段、Pi消息、压缩摘要和检查点。撤权内容不能因为会话冻结而继续发送；无法从压缩上下文可靠剥离时阻止该上下文续用，创建不含该资料的干净会话/分支。历史证据只保留访问受控的引用或授权快照，清除范围可查看；已发送给外部模型的历史内容无法靠本地删除追回。

## 14. 生产切换与旧功能边界

迁移范围沿[总spec§1.1](2026-12-05-embedded-agent-workbench-design.md)。工作区、工程、Embit模型直连设置、版本升级、备份恢复和回退使用同一迁移契约。历史 New API、CCS、模型网关、反代、外部客户端接管及其他用户移出功能逐字段标 excluded-by-scope，原数据与历史证据保留。

S11 在原矩阵登记源行为、来源版本、当前实现、范围状态、适用证据和剩余责任。范围状态独立于历史执行结果。导入与恢复预览展示映射、排除原因和原值位置。核心工作区能力缺口留在验收范围。

CutoverPlan 冻结Embit工作区的物理根、配置、generation、版本和回退包。阶段为 preflight→prepare→quiesce/drain→switch→verify→commit 或 rollback。停止旧工作区的新写入后，以原所有者核对在途结果。新工作区使用唯一 active-generation 记录，发生部分切换时保留事实和恢复位置。

每步持久保存旧值、新值、摘要和回执。需回滚时先冻结并保全新任务、配置与用量增量，再执行相容迁移或导出及回退。文件恢复与工作区运行切换分别验收。

### 14.1 含秘密配置的可恢复前像

S14/S15 改写范围内含秘密的工作区配置时，使用现有 Host 凭据服务按本机和当前用户保护精确原字节。迁移服务只保存前像引用。普通备份、Diff、日志及可移植导出仅保留脱敏字段。

```typescript
interface ProtectedConfigurationPreimageRef {
  schemaVersion: 1;
  kind: "protected-configuration-preimage";
  id: string;
  sourceIdentityDigest: string;
  originalBytesDigest: string;
  byteLength: number;
  ownerPrincipalRef: string;
  protectionBindingRef: string;
  credentialBindingRefs: string[];
}
```

该引用在原migration契约注册严格Schema，只标识原凭据服务内的受保护对象；不是磁盘路径、可发送给模型的ContentRef或读取秘密的能力令牌。内容限冻结迁移计划已授权读取的配置文件，大小上限与实际byteLength在预览列出；编码/BOM/换行/未知但须保留字段按原字节封存。受保护对象内部逐秘密保存credentialRef、bindingRevision与实际secretVersion/外部来源版本证据，不能仅引用可变的当前binding；这些版本元数据不包含秘密正文。秘密未知或来源无法安全读取时停止该文件变更，不通过宽松解析忽略密钥。Credential服务加密材料及保护绑定不可用时返回CredentialRebindRequired，禁止回退为普通JSON或ZIP备份。

MigrationPlan/CutoverPlan为每个会写的文件冻结`recoveryMaterial`判别分支：无秘密的原字节Artifact引用，或此`protected-configuration-preimage`引用；另存原physical identity/原字节hash、计划后态hash和当前凭据principal/binding/scope引用。未改的原文件可以作为保留来源，但不能在改写后仍把该可变路径当唯一恢复材料。apply的首个目标写入之前，原服务在Journal登记该引用并验证可解密、原字节hash/大小和保护绑定；所有受影响文件有可恢复材料才进入提交。只有秘密移入受管凭据引用、目标格式也支持时，才能新预览选择该转换；不能为凑可恢复性悄悄改原生客户端格式。

回滚先核对原OperationId、目标仍匹配本次迁移后态或可证明的部分提交状态、当前路径与权限、原凭据绑定的现行撤销/scope事实以及被封存secretVersion的现行可用性，再在原受控写入入口解密并恢复精确字节。同binding轮换到v2不能证明前像中的v1仍可使用；旧版本失效或无法核对时返回CredentialRebindRequired，不隐式联网探测或用v2替换v1后宣称原样。解密数据只在Host受限内存/原写入操作中使用，不返回Renderer、子Agent、普通备份或诊断。目标被用户改过返回MigrationConflict并保留双方受保护材料；当前撤权/账户归属不符返回PermissionDenied或CredentialRebindRequired，不能以恢复文件为由复活旧凭据。此时用户可另行预览重新绑定后的配置，结果标明并非逐字节原状恢复。原源文件已变化、原Agent已退出也不需要重新读取源来猜旧内容；未决写入沿Journal核对，不重放。

前像随相关迁移/回滚计划和未决操作保持原保留引用；不可因通用GC/卸载/旧备份恢复而删掉仍需的材料。确定收尾且回滚保留窗口结束后按现有凭据清理流程解除引用；可移植备份仅保留不可直接执行的恢复引用与需要同机/用户重绑定的说明，不能因此声称另一机器能逐字节恢复秘密。加密前像是受控恢复材料，区别于可供浏览/导出的普通备份正文。

Embit自身配置的必需正反例由 S02/S14/S15 按 AP09.03、AP13.03、AP13.05、AP13.06 验证。含合成密钥且格式不规则的配置修改后崩溃，同用户按原记录恢复字节完全一致；普通Diff/日志/备份/诊断扫描无原密钥。密钥保护不可用、另一用户、旧凭据撤销、同binding轮换后旧secretVersion失效、原路径被替换或目标被人工编辑分别在写入前拒绝；仅当前有效凭据路径可恢复成功。错误做法是备份脱敏JSON再填当前key并声称原样恢复；正确做法是先验证受保护的精确前像，再按当前授权与CAS恢复并核对最终字节hash。AP10.02/.03/.05 和 LEG-04/06 仅用于核对已移出的网关迁移、客户端接管和模型反代无恢复入口。

## 15. 命令、构建、仿真、优化与图形工作台接入

详细字段与错误矩阵由[命令/构建/仿真/性能专项spec](2026-12-05-commands-build-simulation-performance.md)维护；界面选择/动作状态由[UI规范](2026-12-05-agent-platform-ui.md)维护。下列约束在所有服务共用，不能由adapter自行降低：

| 入口/实体 | 接入权威 | 冻结与失败边界 |
|---|---|---|
| CommandDefinition/CommandInvocation | 注册表统一解析；dispatcher转ToolBroker；/cancel独立控制通道 | 解析不执行，预览不消费批准；执行前核对权限代际与注册版本，命令文本不能成为shell字符串 |
| EnvironmentProfile/BuildPlan | 构建服务拥有计划与输出目录写锁，Host拥有进程 | source snapshot/dirty buffers/目标/ABI/工具/生成文件范围冻结；cache冲突拒绝或独立目录，不自动刷写设备 |
| SimulationProfile/Session | 仿真服务拥有模型/虚拟状态，Host拥有引擎 | profile/引擎/固件/种子/初始状态绑定；独立虚拟资源与端口；不占用或自动转向真实DeviceLease |
| PerformancePlan/比较结果 | 优化服务引用构建/分析/测量已有证据 | 明确自变量/基线/候选/指标来源/条件/不确定度；改变条件或缺功能回归不能宣称优化成功 |
| 界面选择上下文/动作状态 | 服务提供能力、当前权威状态和快照游标；Renderer管理视图选择 | target/构建/证据版本不匹配的晚到结果不覆盖当前面板；历史结果只读展示，执行重新验证 |
| WorkMode/ModeBinding/SessionModeChangePlan | [模式专项](2026-12-05-agent-modes.md)扩展唯一SessionService；TaskRun/PromptSubmission引用冻结绑定 | 与queue/steer投递mode、模型角色、布局分开；CAS切换不重绑在途操作，旧队列待复核；模式上限不能扩大权限 |

拟新增协议文件为 `packages/contracts/src/{commands,build,simulation,performance,workbench}.ts`，均在P0定义序列化格式、schema版本与失败码；此处列文件归属而非声称已经实现。buildDir、SimulationSession和PerformancePlan也使用OperationId/OperationJournal；不新增另一套批准、取消或“成功”语义。仿真/录制样本/真实硬件的证据来源必须贯穿所有事件、图表、导出与Agent工具结果，不能由UI过滤或改名掩盖。

图形动作反馈分开表示命令已接受、正在执行、请求取消和已经终止；停止成功仅在服务权威settled后成立。读取寄存器、主动刺激、快照恢复、工具链生成以及优化patch分别保留原权限和副作用规则。各阶段测试对应AP04.04–.06、AP12.05–.09、AP25–AP27。

## 16. 模型上下文、图像附件与数据发送范围

### 16.1 适用场景与签名

图像能力、资料引用、压缩/切模型已在产品范围，但仅有text的prompt接口无法固定实际送给模型的内容。下列结构为产品协议，不是假定Pi SDK使用同一签名；Pi adapter转换前后需用固定SDK测试。UI、CLI、恢复任务和所有后续工具回合共用组装流程。

```typescript
interface ContentRef {
  artifactId: string;
  digest: string;
  mimeType: string;
  byteLength: number;
  sourceId: string;
  sourceRevision: string;
  range?: { page?: number; startLine?: number; endLine?: number };
  derivedFrom?: { artifactId: string; digest: string; transformDigest: string };
}
interface PromptRequest {
  sessionId: string;
  expectedSessionRevision: number;
  text: string;
  attachments: ContentRef[];
  contextSelectionIds: string[];
  modelBindingRevision: number;
  submittedContentDigest: string;
  draftRef?: { draftId: string; draftRevision: number };
}
interface PromptSubmission extends PromptRequest {
  contextSnapshotId: string;
  contextDigest: string;
  inputOrigin?: { entryId: string; enqueueOperationId: string };
}
interface ContextSnapshot {
  id: string;
  parentContextId?: string;
  sessionId: string;
  sessionRevision: number;
  piCheckpointRef: string;
  modelCapabilityDigest: string;
  promptSnapshotDigest: string;
  messageManifestDigest: string;
  toolSchemaDigest: string;
  sourceRefs: ContentRef[];
  memoryRecallSnapshotRefs?: Array<{ id: string; digest: string }>;
  compaction?: { parentContextId: string; summaryDigest: string; methodVersion: string };
  tokenBudget: { inputEstimate: number; exact: boolean; reservedOutput: number; safetyMargin: number; contextLimit?: number };
  egressDecisionId: string;
  digest: string;
}
interface EgressPolicy {
  id: string;
  revision: number;
  projectId: string;
  mode: "local-only" | "allowed-destinations";
  destinations: Array<
    { providerId: string; endpointIdentity: string;
      purposes: ("chat" | "embedding" | "ocr" | "rerank" | "evaluation" | "research" | "model-auth" | "model-catalog" | "model-health")[] }
    | { providerId: `mcp:${string}`; endpointIdentity: string; purposes: ["mcp-auth"];
        mcpAuthenticationBinding:
          | { kind: "discovery"; serverId: string; serverRevision: number; serverOrigin: string;
              approvedMetadataEndpoint: string; endpointRoles: ["metadata"] }
          | { kind: "resolved-auth"; serverId: string; serverRevision: number; serverOrigin: string;
              resourceIdentity: string; authorizationServerIdentity: string;
              metadataDigest: string; endpointRoles: ("metadata" | "registration" | "authorize" | "token" | "revoke")[] } }
    | { providerId: `mcp:${string}`; endpointIdentity: string; purposes: ["mcp-operation"];
        mcpOperationalBinding: { serverId: string; serverRevision: number; serverOrigin: string;
          operationKinds: ("catalog-read" | "tool-call" | "resource-read" | "prompt-read" | "operation-status" | "operation-cancel")[];
          allowedResourceIdentities: string[]; allowedToolDefinitionDigests: string[];
          maxContentBytes: number; statusCancelOperationIds?: string[] } }
  >;
  allowedSourceScopes: string[];
  permissionEpoch: number;
}
```

`ContextService.prepare(request: PromptRequest): Promise<ContextSnapshot>`返回已持久快照的ID/摘要和可查看的内容清单；`SessionService.prompt(command: CommandEnvelope<PromptSubmission>): Promise<OperationReceipt<ContextSnapshot>>`新执行时校验对应会话revision、源内容、模型与当前发送范围，后续消息经现有事件流返回。同OperationId重试先走第10.1节历史查询，不拿已前进的会话revision拒绝原回执。prepare不发模型请求、不消费批准；需要模型参与压缩时另起已授权且有OperationId的压缩任务，完成后重新prepare。流中每次工具结果加入、压缩或模型请求都产生新的child ContextSnapshot；非首轮必须有parentContextId，compaction.parentContextId存在时与其相等，普通工具回合也保留父引用；不把首轮预览当无限期的外发授权。上下文摘要包含实际发送的消息角色/顺序/工具调用结果配对及附件摘要，正文存受访问控制的内容库，不写普通诊断日志。

运行中模式切换后的旧请求按[模式专项§5.1](2026-12-05-agent-modes.md#51-旧模式回合的确定收尾)收尾：旧toolCallId的真实ModeBindingStale拒绝结果由原adapter配对/封存到child ContextSnapshot，配对和检查点保存不触发新的模型请求。全部已派发工作确定收尾后，原prompt以failed/ModeBindingStale及原OperationId结案，权威会话重新允许显式prepare/新提交；有已派发未知结果才沿原interrupted/待核对处理，不能把纯本地拒绝虚报为effect-unknown。模式配置回执与旧prompt回执各自保留；工具错误回调不得绕过已关闭的旧Attempt模型准入。

普通模型 API 工具循环的每个请求绑定 §10.1.1 的独立子 Operation 与实际 ContextSnapshot。parentContextId 只表达内容血缘。F09 验证两次模型请求、工具结果及最终回复，S01/S04 扩展协议与用量。工具候选遵守模型专项 §10.4.1 的完整响应与终态，文字增量可提前显示。

AP02.01/.03/.04/.08、AP09.02/.05/.08及AP16.02复用以下正常/失败场景：P下R1→合法工具结果→R2，各有不同子ID、序号、Context及预算记录，重复查询P不增加请求；同R1事件重复或R1 usage在R2期间迟到只对账R1；R2前额度不足发送数保持1；父取消与子登记/工具派发竞争后没有迟到新执行。分别在映射持久后、预留后、dispatch后、工具结果后注入崩溃，核对原ID/序号/预留、完整配对和零未知重放。模型API完整工具参数后error/取消/无终态、同响应第二工具截断均须零新工具，失败原文可见但不生成伪成功配对；正常四协议终态的全部工具各执行一次。

### 16.2 附件、容量与切换

附件导入走受控内容服务，检测实际媒体类型、字节与解码后尺寸上限，封存后按artifact/hash读取。UI缩略图不证明已上传；附件上传中/可用/失败/已移除各有状态，粘贴不自动发送。截图裁剪、图片缩放、PDF指定页渲染、OCR都形成派生ContentRef，保留原文来源和变换摘要；不把整本手册静默当图片附件发送。外部URL只作为待获取引用，按已授权下载服务取得并核验后封存，不能让不同provider任意自行抓取URL而改变实际内容。

路由能力预检同时核对图像格式/尺寸、工具schema和tool-call/result配对、输入与预留输出预算。普通文本模型遇图像返回 `CapabilityUnsupported`，提供明确OCR/文本降级方案，不能静默丢图仍说“已分析”。切到更小上下文或不同工具协议时，先校验目标模型；无法无损转换的历史保留原会话并提供有来源的新分支/摘要，不将工具结果伪装用户指令。运行中的请求仍绑定旧模型。

`inputEstimate + reservedOutput + safetyMargin <= contextLimit`才满足已知容量预检；未知容量明确标估算/未知并采用该来源配置的保守预算，不按模型名推断。超限可移除用户可选引用或产生有来源压缩预览，保留平台约束、任务验收、未完成工具配对；不静默截断。压缩失败/取消保留旧上下文。每次新组装复查ScopeRevocation，继承第13节摘要撤权规则。

### 16.3 实际发送与策略

本地可读、可索引与可发送给指定模型是不同权限。EgressPolicy绑定目的地和用途，覆盖chat、embedding、远程OCR、rerank和提示词评测；本地索引也可能调用远端embedding，界面必须展示。首次选择项目模型/索引服务时形成具体目的地/来源范围；已有授权内的后续请求持续执行，不逐片段重复弹窗。配置为local-only时只允许已证明本地执行的适配器，供应商仅提供环回地址时仍须核实实际数据去向。

`EgressDecision`记录policyId/revision/epoch、resolvedDestination、purpose、contentManifestDigest、allow或拒绝原因。在实际网络派发前再次核对；候选路由池每个目的地都必须在范围内，路由变化需重新预检。自有中继/第三方代理只能证明平台实际连接端点及适配器声明的后续来源；未知最终路由明确标未知，不宣称能约束第三方服务内部行为。缺少许可时拒绝对应发送，其他本地编辑/检索继续可用。

受控发送排除凭据目录/密钥与项目排除项；工具输出及附件内容同样有来源范围。禁止仅靠日志脱敏推断上游没有收到原文，也不宣称自动敏感识别完美。发送历史列目的地、用途、内容引用与决定，不默认保存额外全文。中途撤权阻止未发送请求，已发请求只能按实际能力取消并注明外部已接收的内容无法追回。

### 16.4 错误、用例与验收

| 条件 | 必须结果 |
|---|---|
| 附件上传未完成/摘要变化/损坏或过大 | `AttachmentInvalid`；保留草稿，模型请求零发送 |
| 模型不支持图像/工具协议或预算超限 | `CapabilityUnsupported`/`ContextTooLarge`；可查看降级/压缩预览，无静默丢内容 |
| 会话/资料/模型预览后变化 | `PreviewStale`/`SourceChanged`；原快照留证，不能混合新旧内容 |
| 远程embedding/OCR/新路由未获范围授权 | `EgressDenied`；本地功能不被全局阻塞，给具体配置入口 |
| 策略撤销后排队发送 | `PermissionDenied`；dispatch前拒绝，不以冻结版本抵消撤权 |

正常例：用户在已批准模型范围附加裁剪电路图和代码片段，查看manifest后发送，回答引用相同hash；基础例：local-only工程用本地检索/模型、离线打开历史；失败例：切文本模型/更小容量或新增远端OCR，旧请求不能静默降级/外发。错误模式是把`text`拼接任意路径后由provider自由读取；正确模式是封存内容、组装快照、核对能力/来源/发送范围后再派发。

AP02.08覆盖真实SDK适配的附件与来源、text-only拒绝、较小模型/工具历史转换、超限/压缩失败和草稿保留；AP09.06覆盖chat/embedding/OCR/rerank/evaluation的发送判定、local-only代理识别、路由换目标和排队撤权，使用本地接收夹具断言拒绝时零字节发送，真实外部请求仍按AP09逐来源验证。

### 16.5 运行中输入、steering与草稿回执

P1明确声明`inputCapabilities = { immediate: true, queue: false, steer: false }`。同会话已有活动/取消中/待核对prompt时，新的immediate提交返回`ResourceBusy`及原操作引用，保留草稿和附件，不调用Pi隐式队列；同OperationId仍先查询原回执。状态读取与新prompt准入在SessionService同一协调域排序，两个窗口不能各自看到idle后各启动一轮。输入可编辑不表示能够立即执行。

P1之后由S10实现并通过用例后才声明queue/steer支持；协议定义存在不表示P2一开始已交付。`enqueueInput(CommandEnvelope<InputEntryRequest>)`持久建立`SessionInputEntry`：entryId、enqueueOperationId、sessionId、admissionEpoch、acceptedSequence、mode（queue或steer）、targetAttemptId（steer必需）、payloadRef/digest、submittedContentDigest、可选draftRef、冻结project/target/model/prompt绑定及来源引用、entryRevision、state和可选promptOperationId。payloadRef封存文本、附件与选中资料的具体版本，不能只保存可变路径/选择器ID。acceptedSequence由唯一会话协调者分配，同mode按接收序执行，跨窗口有唯一顺序；state为queued/consuming/consumed/withdrawn/cancelled/needs-review，不与OperationReceipt混成一个状态。

queue只在前一轮及其已派发工具/所属后代均有确定收尾、会话可开始新轮时消费。steer只作用原targetAttemptId，在当前模型响应结束、已派发工具结果配对完整、下一次模型请求尚未派发的边界插入；它不抢停工具、不修改已批准参数，也不回填已发送请求。待批准工具/未知结果尚未核对时显示等待边界，用户仍可显式cancel；原attempt已结束而未消费的steer转needs-review，不能变成下一轮或另一attempt的输入。到达边界时先消费该attempt已排队steer，再推进其下一模型请求；queue不抢占活动attempt。

消费由同一SessionService原子取得条目、固定唯一新`promptOperationId`并转consuming，再按当时合法的会话上下文重新prepare；生成新的PromptSubmission，inputOrigin指回原entry/enqueueOperationId。新操作有自己的冻结内容、授权、预算和requestDigest；绝不把入队时的requestDigest改写成当前上下文，也不因入队accepted就声称模型已收到。queue开始新attempt；steer沿原attempt生成child ContextSnapshot并由原唯一模型循环消费，不并发启动第二轮prompt或runtime。服务必须核对inputOrigin与所持边界及冻结条目吻合，客户端自行填写inputOrigin不能绕过忙检查。

steer新操作的执行角色为`steer-contribution`：其原Journal父关联必须是该attempt最初的根prompt，记为rootPromptOperationId；这不是另一个可独立启动的模型循环。该attempt后续ModelRequestLink仍以根prompt为parentPromptOperationId，requestOrdinal在根内继续递增、previousModelOperationId沿原链；新增内容通过不可变ContextSnapshot来源关联到一个或多个steer子操作。每次派发冻结准确的贡献ID/entry/context集合，不能用“当前最后一条steer”归属迟到文本、工具或usage。子操作的预算绑定引用根预算及自身收紧上限，不新增可独立消费余额；同一模型请求只预留/结算一次，根与贡献展示为同一ledger记录的归属视图，汇总不得重复计费。新的更紧上限在该子操作仍待结算时约束后续请求；不足则沿根循环停止准入并据实收尾。

steer子操作在内容首次进入已派发模型请求前可撤回；与模型派发共用原准入fence，撤回成功仅取消该贡献并重新封存不含它的上下文，不触碰已批准工具。已进入派发请求后，单独撤销已发送内容没有可靠含义：取消该子操作必须明确返回/展示实际取消范围为原rootPromptOperationId及其在途模型/工具/其他已消费steer，沿原cancel控制停止同一attempt，不允许静默启动替代循环。子操作的accepted/consumed均非完成；根循环及其工具全部确定结算后才给被消费且实际派发的贡献对应终态，根取消/失败分别对应cancelled/failed。未曾进入请求的贡献不能报succeeded；保留needs-review或明确失败原因。任一相关副作用未知时根及未结贡献保持interrupted/待核对，不因根SDK agent_end提前结算。queue仍是独立新attempt，不套用上述贡献关系。S10-A必须实现并验证这些父子关联、取消竞争、终态和费用去重，F09普通循环不提前广告steer可用。

新prompt的prepared记录及条目关联在同一协调提交中持久，提交前再次核对admissionEpoch及祖先取消；关闭后不得把已claim条目派发出去。转consumed仅表示已交接到该操作，其运行/失败/取消状态继续引用该回执。派发前仍复核来源撤权、模型/目标/提示词绑定与能力、预算；需改变冻结选择时转needs-review并保留原文，显式重新发送建立新entry。崩溃落在consuming边界先查询固定promptOperationId；无派发证明也不在恢复时自动启动。

`withdrawInput(entryId, expectedEntryRevision)`与消费提交争用同一协调域。新prompt的prepared记录及条目关联尚未提交时，包括prepare中的consuming，可持久转withdrawn且不会发模型；消费提交必须重核entryRevision/state，不能用旧claim继续。若消费提交先完成则返回已存在的promptOperationId，撤回不能假称追回已经交接的内容，停止须取消该真实操作。编辑已排队条目先撤回原条目再以新entry提交；撤回竞争失败时保留用户编辑草稿，不静默更改已冻结条目。重复入队/撤回按各自OperationId幂等，条目状态变更不改原冻结请求。

cancel首先在会话协调域关闭输入接收并推进admissionEpoch，与enqueue、消费准入及工具后续派发排序；将未消费条目标cancelled，已交接条目纳入实际操作取消，然后按固定SDK顺序clearQueue→abort并核对Host/第18节后代。关闭后到达的新输入拒绝并保留草稿，不能在clearQueue与abort之间插入又自动执行。磁盘写失败不阻挡现有停止通道，但不能宣称条目终态已持久；接收保持关闭、进入待核对。已运行后台不会因UI重连停机；UI重连仅恢复投影，不触发消费。服务/runtime重启后的未完成队列先needs-review/查询原操作，显式恢复只重新开放新接收；用户选择重新发送才以新entry引用旧条目，新代际不复活cancelled/withdrawn输入。

UI每次提交保存`{sessionId,draftId,draftRevision,submittedContentDigest,operationId}`；accepted及重连快照返回相同提交关联。只有当前草稿仍匹配draftId/revision和content digest时才清除该已提交草稿。若用户在等待accepted时输入新内容、切换会话或更新附件，旧回执只更新对应消息/条目，不清空新稿；失败/拒绝不清输入，已消费消息的输出不覆盖编辑器草稿。submittedContentDigest只覆盖用户提交的内容及其冻结附件/来源，不与包含完整历史的contextDigest混用。

SessionSnapshot按同水位分页补充inputCapabilities、输入接收开关/admissionEpoch、待消费/待核对条目摘要及promptOperationId；恢复不能靠一条phase猜队列内容。P1验证两个不同ID并发发送只有一轮、新稿不被迟到accepted清除；S10验证queue/steer边界、撤回与消费竞争、cancel与新输入竞争、重启不派发、旧attempt不消费steer。细化AP02.02、AP02.03、AP02.06、AP12.07、AP12.08；附件/撤权仍归AP02.08、AP09.06。


### 16.6 结构化用户问题与答复

Agent需要用户补充输入时，必须经原SessionService提出UserQuestion，不能从普通assistant正文推测问题状态，也不能将问题按钮等同于工具批准。问题绑定tree/run/session及产生它的原operation；由Agent工具发起时还绑定准确suspendedToolCallId。字段为questionId/questionRevision/treeId/taskRunId/sessionId/sourceOperationId/suspendedToolCallId?/promptRef/inputSchema/options?/required/state/createdAt。inputSchema限平台版本化的text(maxLength)、single-choice(options)、multi-choice(options,maxSelections)或record(definitionRef)四类；record只引用平台随包注册且有版本/digest的字段Schema，不接受远端schema或可执行验证代码。options有稳定ID、显示文本及可选说明。带suspendedToolCallId的问题必须required=true；optional问题是非阻塞建议，不伪装已挂起runtime。state为open/answered/cancelled/superseded。

required问题只暂停对应TaskRun在问题边界之后的新模型/工具派发，TaskRun状态投影为waiting-user；同一执行树的兄弟任务和其他工程不受阻。optional问题不阻止当前TaskRun正常收尾，不能仅靠通知未读状态维持运行。其回答在Session仍可写时作为独立SessionInputEntry/新PromptSubmission于下一允许边界进入原Session，不修改已经冻结或dispatch的请求；来源TaskRun已结束时允许提交Answer并保留为注记，但不重开run或自动派发模型。已取消/superseded的问题一律拒答。Agent/Task需要实际答案时不得把默认值或模型推测写成用户答复。父任务展示子run问题时必须保留原taskRunId和授权接收者；答案发送到另一个问题或代答者不匹配时拒绝。

answerQuestion冻结questionId/expectedQuestionRevision/answerPayloadRef，payload依Schema验证且保存在原受访问控制ArtifactStore；answer记录绑定answerId/questionId/questionRevision/answerOperationId/actorSid/payloadDigest。answerQuestion只允许当前authorized user回答仍open且revision精确匹配的问题，原子提交Answer及状态answered。同一answerOperationId重试返回原回执；重复回答、问题已取消/替换、必答问题的来源TaskRun已终态、权限撤销或版本变化返回稳定QuestionRevisionStale、QuestionClosed、QuestionUnauthorized或QuestionPayloadInvalid错误，不更改旧答复。修改旧答案须先由新TaskRun提出新question revision，不能覆盖已答记录。

有suspendedToolCallId的问题，submit后生成绑定原attempt与toolCallId的唯一typed tool-result并进入原Agent adapter的等待恢复边界；原PromptOperationReceipt保持其既有合法state，不添加awaiting-user终态，TaskRun的waitReason单独显示暂停；不能重做之前成功的工具。没有工具调用来源的required问题只在原TaskRun内以新PromptOperation继续，引用question/answer身份和原Context血缘。派发前重新核对会话/树准入、父级撤权、数据来源撤权、预算及原执行权限；问答本身不能批准写入、外发、设备或安装动作。取消、TaskRun终态和问题答复在同一协调域排序；cancel先提交则迟到答复拒绝，answer先提交则按原操作的stop/settle规则结束，不隐式撤销已答问题产生的副作用。

SessionSnapshot.pendingQuestions与同一stream/epoch/sequence分页，question-opened/answered/cancelled/superseded事件携稳定ID、revision、TaskRun及来源操作，Answer正文使用访问控制的payloadRef，不广播给无权的子任务或其他数据根。恢复先取快照并查询原answerOperationId；已回答的tool-call只补发未完成的adapter唤醒，不再生成第二个answer/tool-result或重复旧请求。权限/来源变化使问题内容不可读时仍展示脱敏待处理状态并阻止继续。

F04提供严格schema/事件夹具，F07承载持久化、快照、查询与同操作恢复，S10接TaskRun的独立waitReason=waiting-user投影和原runtime恢复，F12提供结构化提问卡片和多窗口接续。AP16.02/AP16.03/AP02.06/AP12.07覆盖同一问题；验证双子Agent同问、错题答复、双窗口抢答、撤权/取消竞争、重启后迟到答案、无工具来源问答以及模型不能伪造答案/批准。fixture通过不代表Pi的真实ask-user能力已接入。

### 16.7 会话历史、重命名、归档与分支

SessionHistoryQuery包含可选projectId/targetId/text、includeArchived、cursor与有界limit。SessionHistoryPage返回SessionIndex摘要、可选nextCursor和historyIndexRevision。SessionForkPoint绑定sourceSessionId/sourceRevision、boundary(session-start或after-prompt)、throughSequence、includedManifestDigest及可选lastSettledPromptOperationId（session-start时缺省）。SessionForkRequest绑定sourceSessionId/expectedSourceRevision/forkPoint及可选editedUserMessageId/editedUserPayloadRef/title；编辑消息时两项必须成对提供，引用仍存在于原会话的user entry。预览固定分支会保留的消息前缀和从分叉点移除的后缀。

SessionService提供listSessions与searchSessionHistory分页读取、renameSession及setSessionArchived的revision CAS操作、previewSessionFork和applySessionFork。apply沿既有CommandPreview与OperationJournal，不接受客户端自报索引revision替代权威核对。cursor绑定过滤器、historyIndexRevision与sort水位，有界且有期限。搜索受当前principal/project/target授权，默认范围为本地已持久session内容；索引更新落后时返回索引revision及stale状态，不保证搜索命中包含最新事件。打开结果前按当前会话权限/source revocation再次核对，搜索缓存不产生读取授权。重建索引从session event/journal恢复，不能重写session历史或改event sequence。


SessionIndex为同一SessionService事件/Journal的可重建投影，不创建另一会话库。title/createdAt/updatedAt/archivedAt/parentSessionId/forkPoint/revision与原session id和project/target绑定；索引损坏从原Journal恢复，不能因展示索引缺行而删除对话。重命名、归档、取消归档均用expectedRevision及OperationId提交事件；归档只影响默认列表筛选，不删除消息、工具回执、Artifact、记忆引用或未结恢复记录。存在活动/unknown TaskRun时可归档浏览入口，但列表仍在“运行中/需我处理”中提供可达恢复入口，不得隐藏运行或取消能力。

listSessions按当前用户/工程/target权限过滤，使用稳定sort (updatedAt desc, sessionId)和不透明分页cursor；每页结果返回index revision及摘要，不在摘要夹带未授权消息。searchSessionHistory默认仅本机已存会话标题与正文索引，不启动模型、embedding、网络或MCP，不读取排除文件；过滤器绑定当前project/target、归档状态和index generation，cursor过期返回CursorExpired。每个命中在打开时重新核对会话权限、ScopeRevocation与来源血缘；失权来源正文显示受限占位且不返回snippet，撤权内容不能用于新分支的ContextSnapshot。索引是可重建搜索投影，用户可关闭正文索引而保留标题/metadata搜索。

forkSession仅创建全新sessionId、分支元数据及草稿；首次显式PromptSubmission再创建新的rootPromptOperationId及独立ModelBinding/运行manifest，保存parentSessionId/forkPoint指向不可变来源历史。不接受活动工具调用/结果配对之间、未知副作用中间或未完成prompt中的任意游标。forkPoint为session-start或最后一个已settled、工具调用/结果完整配对的prompt边界；lastSettledPromptOperationId、throughSequence、来源message manifest须相互匹配。工具失败/取消可作为已配对结果保留，interrupted/unknown或未配对调用不得分支。冻结来源operation/message摘要和实际纳入的消息序列。新分支只复制/引用历史内容用于上下文，不重放任何工具、浏览器/HTTP请求、构建、烧录或设备命令，不复制Approval、TaskRun claim、未决队列、运行槽位或已消费批准；未结operation必须先在原会话核对，分支不继承其执行权。来源Artifact与Memory引用重新验证当前访问权限/撤权，无法读取的内容不得静默带入模型上下文。

编辑历史用户消息采用fork而非改写原Session。用户可选择历史user message并创建其前一完整settled边界的分支，将编辑内容作为新的user submission；原消息及其后代保持原摘要和回执可查。编辑历史assistant/tool消息不把它重写成用户输入，也不允许修补旧tool-result；需要另起分支时从最近可选的完整prompt边界开始，并在预览中显示会保留/舍弃的消息摘要。fork apply以新OperationId提交，source session无字节变化，branch的首次PromptSubmission为新的请求并重新过当前权限、模型与Egress检查。两个窗口同时重命名/归档/fork时按revision CAS拒绝过期写，不覆盖新状态。

F07交付SessionIndex投影修复、分页查询、原Journal只读历史/证据与同op事件恢复，不调用E02、不创建分支或伪ChangeSet；F09提供完整消息边界及Pi历史映射，F12实现工程/目标下的历史列表、搜索、rename/archive、conversation-only时间线fork和编辑旧用户消息分支预览，保留文件现状。files-only/combined恢复由E02真实ChangeSet预览/CAS与S10运行态后续联调后开放，此前明确不可用；该完整AP责任不作为F07完成前置。AP16.02、AP02.06、AP12.06/AP12.07验证跨项目过滤、游标过期、索引重建、引用撤权、旧tool-call不重放、编辑产生新分支、未知operation禁止分支及旧会话字节不变。CLI使用相同SessionService接口；此契约不提供云同步、远程共享、PR或通用删除会话功能。

## 17. 数据和工程生命周期专项

[数据生命周期](2026-12-05-agent-platform-data-lifecycle.md)约束唯一后台所有者、跨服务一致备份、恢复代际、凭据可移植性、空间预算和证据保留；[工程生命周期](2026-12-05-agent-platform-project-lifecycle.md)约束干净系统首启、多文件ChangeSet、编码字节保真和工程重新关联。它们补充第3/5/11节，不创建第二套Job/批准/操作账本。接口/schema、错误和验收在P0同步固定；数据与工程方案未经实际恢复测试不能标可用。

## 18. 产品内父子Agent执行树

任务依赖DAG说明哪些结果是前置条件，父子执行树说明谁拥有正在运行的工作，两者不能互相代替。`TaskRunTree`由WorkspaceService持久维护treeId、rootTaskId、rootRunId、rootOperationId、revision；每个节点固定taskId/runId、parentRunId（根为空）、spawnOperationId、sessionId/attemptId/runtimeClaimId引用、子runId集合、关联操作/检查点、permissionScopeRefs与budgetScopeRefs，以及admissionState（open/closed）、cancelEpoch和可选waitReason（仅投影当前持久等待身份，不覆盖运行回执state）。required UserQuestion打开时写入{kind:user-question,questionId,questionRevision,sourceOperationId}，答复/取消在原TaskRun协调域清除此投影。取消TaskRun须在同一关闭准入事务中将其开放问题标为cancelled；不可回答或迟到提交不能复活被取消的run。runId区分同任务的不同执行，后代必须唯一归属一个父run；跨任务依赖只引用证据，不隐式把另一执行树纳入取消范围。记录沿原Task存储/OperationJournal持久化，运行与资源事实仍由HostAuthority及既有回执决定，不新建任务执行账本。

`delegateTask(CommandEnvelope<DelegationRequest>)`冻结父tree/run、任务目标、角色、ContextSnapshot、project/worktree/target、允许工具与预算范围。服务在同一任务协调域检查所有祖先准入仍开、当前授权与依赖subject有效，并持久登记子节点及spawnOperation关联，然后才可取得Host claim并启动runtime。新子任务权限取父授权上限、角色限制和当前权限交集；每次dispatch仍查当前撤权，角色/提示词/子模型不能提升权限。子请求沿F08同一预算ledger核对项目/账号/会话及root任务适用上限，同一预留计入各上限但不重复扣费；创建新session不能重置父任务预算。所有层级的非根run共用§18.6的subagent执行许可；Host进程容量独立核验。无许可或物理资源时明确ResourceBusy/等待原因，不能让等待后代的父run占满执行许可而阻止子run推进；逻辑让出与实际进程claim释放按§18.2分别确认。

`cancelTaskRun(treeId,runId)`针对该run及其全部后代，在同一协调域先关闭目标节点准入并增加cancelEpoch，再枚举已持久后代并向各自原operation/claim发取消。子注册在取消前提交则必须纳入取消，取消后注册或派发则拒绝；不能只枚举一次进程列表后任由新孙任务逃逸。取消无需等待模型输入队列，后代SessionService按第16.5节关闭接收/clearQueue/abort，Host按其原归属停止；不作用兄弟任务、无关执行树或其他数据根，也不把旧run取消重定向到重试产生的新run。副作用取消不是撤销源码/固件/设备状态。

父runtime返回或模型说完成不能使父任务整体成功。全部拥有的子runtime/工具必须已收尾，要求的Review/Validation证据与当前subject一致，才可归并最终结果。cancelled只在目标子树停止均已确认后发布；任一后代未知时保持取消中/权威interrupted及待核对清单，不释放其claim、未结预算或证据pin。父任务失败同样先关闭新派发并收尾后代；不默许无主后台子Agent。主动分离任务不在隐式委派语义中，不能用“后台继续”跳过原取消范围。

关键回答事实使用[提示词专项§12](2026-12-05-chipdeck-prompt-system.md)的ResultClaimSet引用原领域证据，完成/硬件验证卡不能由Markdown或模型自报通过生成。独立审查与验证计划沿[工程生命周期§3.7–3.8](2026-12-05-agent-platform-project-lifecycle.md)，保存reviewer执行/实际读取和来源血缘；不同Agent重复开发总结不算独立验证，多数票不覆盖客观失败。开发模式采用[模式专项§7](2026-12-05-agent-modes.md)的自动收尾，阶段是同Task投影，修改后新subject使旧审查失效；有限复现/修复不扩大权限、改验收标准或重放未知操作。

恢复根据持久tree/run/spawnOperation/Host claim核对既有节点；子创建成功而返回父进程的回执丢失时查询原spawnOperation，不创建第二个子runtime。父runtime消失后由WorkspaceService继续收尾/核对已拥有后代，无法证明状态时保持受阻；人工接力仅接管同一执行记录及当前权限，不靠文本总结复活旧操作。树快照/分页沿第10.2节同水位协议，UI可定位每个后代的状态、取消与原始证据。

工程隔离直接使用[工程生命周期](2026-12-05-agent-platform-project-lifecycle.md)的WorktreePlan，不从HEAD裸建工作树后遗漏用户选定修改。ReviewEvidence/ValidationEvidence共用该专项的EngineeringEvidenceSubject，每项所需方法独立绑定requiredSubjectDigest，不能要求审查与测试的不同methodRef有相同摘要；通过WorkspaceService.checkEngineeringEvidence核对current/stale/missing/inconclusive。合并/解决冲突/后续修改产生新finalSourceManifestDigest后，旧通过结果历史保留但对新subject过期，重新执行必需审查/验证。证据不授予写入/执行权限，不因reviewer意见直接合并变更。

S10至少验证父取消与子/孙注册竞争、子spawn回执丢失、后代停止未知、跨根/兄弟隔离、子预算不能绕过父限制、恢复不重建子runtime，以及集成后证据失效；F04/F05/F07先落公共字段/协调与恢复基础。对应AP02.03、AP02.05、AP16.01、AP16.02、AP16.03、AP19.04；全部仍是待实现用例。

### 18.1 模型发起委派的工具面

模型只能经ToolBroker调用注册的类型化工具发起委派：`task.delegate`与`task.await`；UI与CLI经F11同一Registry的`task.*`命令调用同一服务。不存在任意shell、脚本或Pi示例subagent扩展另起子进程的入口，全局`pi`命令不得用于派生runtime。两工具由S10-A交付并验证后才注册，此前不出现在工具集合、帮助或能力协商中。

`task.delegate`的参数是一份产品TaskContract，字段沿执行规则§8.2的草案，另带parentTreeId/parentRunId、`agentRef`（第18.4节）或内置`role`、`await`（第18.2节）与`autoClose`；开发派单专用字段（kind=development-dispatch、packetId、legacyIds）不进入产品请求，development-dispatch v1 schema不变。服务在登记子节点前按序核对，任一步失败即返回结构化错误，且不创建子session、不占槽位、不预留预算：

1. 运行时Schema：未知字段或控制字段拒绝；writeAllowlist与forbiddenPaths重叠、readSet/inputSchemas/registeredChecks引用不可解析均拒绝。
2. 树与祖先：parentTreeId/parentRunId存在且属于当前attempt；所有祖先admissionState=open，admissionEpoch与cancelEpoch未变。
3. 上限：第18.3节的深度、并发子run与树内累计数未超限。
4. 有效权限：模式上限∩执行策略∩祖先TaskRun权利∩当前grants∩AgentDefinition上限∩目标/设备lease∩Egress∩已实现adapter，且覆盖TaskContract所需工具；不满足返回PermissionDenied并列出缺口。
5. 预算：子预算各项不高于父剩余，沿F08同一ledger预留；父AutoRunLimits继续覆盖子run的模型请求、工具与修复轮次。
6. 依赖：dependencies逐项有就绪接口与证据；缺项返回DependencyNotReady并保持draft。
7. 工程：worktreePolicy与兄弟活动run的写范围不冲突，共用文件只有原owner可写。

执行策略决定批准点。suggest下`task.delegate`只生成委派提案Artifact（完整TaskContract、有效权限、预算与槽位预览），不登记节点、不取claim，用户选择执行后才形成新的DelegationRequest。preview-then-execute下每次委派先经ToolBroker.preview得到CommandPreview，显示目标、AgentDefinition或角色及版本摘要、模型绑定、工具、读写范围、预算、工作树、深度与已用/上限、预计槽位等待及await方式，用户approve同一previewId与hash后才登记派发；预览后任一冻结输入变化返回PreviewStale。within-grant-auto下只有与父TaskContract的`allowedDelegations`逐字段一致或更紧（AgentDefinition或角色、目标类别、读写范围、预算上限、requiredChecks、autoClose）时自动派发；该字段缺省为空，即不允许自动委派，超出者转为预览，模型不能给自己批准。每次delegate计一次toolOperations。

`task.delegate`是否在工具集合中由ModeDefinition的allowlist决定：默认build、debug、integration、optimize可列出；plan只在suggest下随计划保存委派提案，不派发；ask、review、learn、research默认不列出（模式专项§2中ask禁止委派执行即此）。切换模式后尚未派发的委派请求按模式专项§5.1以ModeBindingStale配对拒绝。reviewer类AgentDefinition的禁用工具（第18.4节）不因父拥有写权限而恢复。

### 18.2 结果回传、等待与槽位让出

子run的流式输出只进入事件与UI，不逐条进入父上下文；父模型只收到最终的`ChildRunReport`。报告先作为不可变Artifact按摘要保存，进入父上下文的是有界摘要（初始候选32 KiB，由S10实测后锁定），含taskId/runId/spawnOperationId、agentRef或role及版本摘要、state（completed/failed/cancelled/blocked/needs-review）、逐验收项结果（passed/failed/not-run与evidenceRefs）、checks（commandRef、exitCode、total/passed/failed/skipped）、files（path、changeKind、before/afterDigest）、resultClaimSetRef、blockers、usage（模型请求数、token与费用，未知写unknown，归属原ledger不另计）、remaining/limitations与artifactDirectoryRef。超预算时失败、未知、越权尝试和未执行项必须留在摘要内，其余以引用交付并写明截断，不静默丢弃。

报告是带来源的数据段：其中的“已完成”“建议”“请批准”不改变父权限、模式或批准状态，关键结论沿提示词专项§12经ResultClaimSet核验后才成为已核实事实。

`await`是`task.delegate`的可选枚举，缺省`settle`，决定结果如何回到父：

- `settle`：该工具调用保持未配对，直到所委派子run及其全部后代确定收尾，ChildRunReport即工具结果。等待计入maxElapsedMs，到达自动限额或用户cancel按原停止/取消流程收尾，不无限等待；等待期间steer按第16.5节等待合法边界，不抢占。
- `registered`：登记并完成准入后立即返回ChildRunHandle（spawnOperationId、treeId、runId、childSessionId、depth、admissionState为running或waiting-slot），父循环可继续其他工作，之后用`task.await`收取。registered不是脱离：子run仍在树内，`cancelTaskRun`、祖先准入关闭与模式切换对其同样生效。

`task.await({runIds或spawnOperationIds, maxWaitMs, mode})`只等待句柄所指的确定标识，不按“最近一次委派”猜测，mode取all（缺省）或any；maxWaitMs缺省取根AutoRunLimits的剩余时长。等待期是同一attempt内的未配对工具，不新开prompt；到时仍未收尾返回`pending`及权威状态与等待原因，这不是失败，不重派发、不新建run。同一run的首次await计一次toolOperations，其后对同一run的等待不再累加；子run仍在运行或等待槽位的pending不计入noProgressRounds，子run自身的无进展由其限额停止。给子Agent补充输入在其自身会话内提交并受第16.5节约束，父会话输入不转发、不广播。

父模型结束回复时仍有已登记但未被任何`task.await`覆盖的未收尾后代：父attempt按其自身工作settle，Task不因此进入完成，后代继续由树拥有。子run收尾后，其报告若从未进入父run的任何模型请求，记为未处理结果：Task的completing阶段不得开始，该run在“需我处理”列出并提供“处理子任务结果”入口，由用户显式发起一次新prompt（冻结内容为服务写明的收尾指令与报告引用），不自动再问模型。`autoClose: true`的委派例外：其报告只由模式专项§7的收尾流水线按ValidationPlan与ReviewEvidence消费，不要求父模型处理。autoClose由用户在预览中确认或由冻结计划的委派条目声明；仅出现在模型自行填写的TaskContract中时不生效，按未处理结果对待。

`settle`和`task.await`进入等待前，由WorkspaceService在原Journal/任务协调域持久登记`TaskWaitBinding`：waitId、原工具operationId/toolCallId、treeId/parentRunId/sessionId/attemptId、确定的目标runId与spawnOperationId集合、等待种类（delegate-settle或task-await）、all/any模式、固定deadline、原AutoRunLimits引用与剩余额度、attempt检查点/ContextSnapshot引用、revision、状态（waiting/settling/result-ready）、收尾原因及结果引用。目标只引用已登记且准入事实已确认的子run，不能把spawn结果未知包装成等待。等待期间工具结果仍未配对；该绑定把等待交给原服务调度，不创建第二执行账本。所有等待、让槽、排队和恢复耗时均计入原maxElapsedMs，task.await的deadline不得晚于原总期限；重开、重复await或恢复不重置期限和已消费额度。

父runtime只有上述持久等待尚未配对，且自身无在途模型请求、其他未配对工具、外部副作用或未知结果时，可进入`awaiting-descendants`。被等待子run处于waiting-slot且槽位已满时，原协调域先确认检查点包含全部待配对等待、关闭该runtime继续派发并持久登记让槽意图，再由Host停止并核对原runtime进程/所属Job。只有原进程树确认退出且运行槽释放已持久化，后继runtime才可占用该槽；不能凭checkpoint或服务断线提前释放。**仅已持久交接的纯调度等待豁免“未配对工具不得让槽”；其他工具及未知结果仍阻止让槽。** 此动作只释放原runtime运行槽，不推断工程、设备、其他claim、未结预算或pin可释放；其所有者及收尾条件保持不变。

等待结果在同一树/会话协调域按原waitId/revision提交一次，每次提交先核对已关闭的父准入及当前期限，原总期限到期优先于本次maxWaitMs。仍可等待时，达到all/any条件即冻结实际ChildRunReport引用；仅task.await自己的maxWaitMs先到时冻结`pending`与当时权威状态，进入result-ready。cancel、原总期限或模式失效先提交时，先关闭原父准入、固定收尾原因并进入settling，沿原取消/模式规则收尾后代；全部确证收尾后才以该原因形成原工具结果，不返回成功报告或重启模型，未知后代继续保留claim和待核对状态。结果已提交后到达的取消/失效仍关闭后续准入，但不改写该结果；迟到子报告只补原子run证据，不产生第二次工具配对。结果及原toolCallId的配对记录由原会话写者/适配器持久保存，关闭旧attempt时也不以启动新的模型请求来补配对。

等待结果就绪且原父准入仍开时，父run登记一次恢复申请，与新子run申请进入同一准入队列；当前具备准入条件的申请按登记顺序取得subagent执行许可及实际所需Host资源，不为原树预留或优先插队，非根活跃run总数不超过本次有效配置`subagentConcurrency=N`（默认4，N须在已验证范围内）。根run恢复只取其实际所需资源，不占subagent许可。恢复前复核祖先准入、模式、当前权限、原预算/期限及资源；合法时由Host建立新的runtime进程claim并关联原run/attempt，从检查点取得原等待结果，仅补尚未持久配对的原toolCallId，再继续原attempt。不得重调task.delegate、创建第二子run、重发已派发副作用或新建prompt；无法准入则保持受阻，原限额继续生效。让槽意图、进程退出、槽位释放、结果提交或工具配对任一边界崩溃，都先核对原Journal、检查点与Host claim：退出未证实不释放，结果已提交不重算，配对已持久不再追加；恢复事实未知不得自动另起父runtime。

TaskWaitBinding及等待/恢复投影由S10-A沿公共§23发布版本化schema与能力，补原TaskRunTree/Journal和会话适配器；不得向已冻结strict v1直接加字段。以上是S10-A待实现及验收的调度契约，不重新认证F04–F06，也不把检查点样例当作真实Pi恢复或槽位释放证据。

### 18.3 深度、扇出与累计上限

`DelegationLimits`随树根冻结，祖先只能收紧、不能放宽：`maxDepth`初始候选2（根run深度为0，即允许子与孙），可取1–4；`maxChildrenPerRun`（同一父run同时未收尾的子run数）初始候选4，取值不超过当前已验证的subagent并发支持范围；`maxRunsPerTree`（累计登记的run数，含重试与重开产生的新run）初始候选32，可取1–256。实际值取用户或项目策略与祖先限制的更小值，在委派预览显示已用/上限；数值由S10实测后锁定。超限在登记前返回`DelegationLimitExceeded`，不创建子session、不占槽位、不预留预算；取消后重开、换session或换AgentDefinition都不重置树内累计数。这些默认树限额可收紧单次委派，但不能当作产品并发上限；并发验收须事先冻结允许所测活跃后代数及相应累计run数的测试档案，默认按4验证；更高档案必须先有证据，不能仅改配置放大。跨树非根run共用本次有效配置`subagentConcurrency=N`（默认4，N须在已验证范围内），物理runtime容量另列；新子run在spawnOperation登记时、父run在第18.2节的恢复申请登记时取得同一准入队列顺序，当前具备准入条件者按该顺序准入。恢复不沿用原spawn的早期顺序插队，释放或让出的槽位不预留给特定树。

正例：根run委派开发子run，开发子run再委派审查孙run，深度2在默认下允许。反例：孙run再委派曾孙run在默认下被拒绝；父run为绕开maxChildrenPerRun反复取消并重开子任务，被maxRunsPerTree与AutoRunLimits的toolOperations同时阻止。

### 18.4 AgentDefinition：可复用的子Agent定义

`AgentDefinition`是已有权威的命名引用束，不是新的权限或配置中心：id、version、digest、name、中文description、promptRoleRef（PromptService已发布的role模板版本）、modelRolePolicyRef或modelBindingRef（模型配置拥有的角色策略）、toolCeiling（允许及明确禁用的工具类别，禁用项不被任何父授权覆盖）、budgetCaps（各项仅可低于父）、worktreePolicy（沿工程生命周期§3.5的WorktreePlan策略）、requiredCapabilities、scope（builtin、user、project）以及来源与许可。PromptService沿模板同一validate/draft/publish/compare/rollback流程拥有定义；实际有效权限仍按第18.1节的交集计算，description与说明文字不参与授权，也不能扩张工具权限。

首批内置定义为`developer`（build角色、worker模型角色、可写）与`reviewer`（review角色、reviewer模型角色，写文件、提交与启动进程类工具禁用）。测试与验证优先由服务按冻结ValidationPlan执行已登记检查，不另设模型测试角色；需要编写或修复测试时由developer子任务承担。内置定义随发布包并带中文说明，新增内置定义走同一发布与评测流程。

scope决定信任：builtin随发布包；user为用户显式创建；project为绑定到某个工程、随工程引用的定义，来源可以是工程目录内的文件。产品不扫描工程或用户目录自动发现定义，也不加载全局Pi、Claude Code等目录下的agent定义；project定义须用户显式添加、审阅并启用后才可在该工程的委派中使用。导入支持Pi（`agents/*.md`的name/description/tools/model）与Claude Code（`.claude/agents/*.md`）等frontmatter定义：逐字段映射并预览，未知字段保留并说明，不自动生效；model字段须对应已配置来源，否则标未绑定且不可委派；导入不执行任何内容。导出保留版本、来源与许可。

委派时`agentRef`（id、version、digest）随TaskContract冻结；发布新版本不改变在途子run；定义被禁用或撤权后，未派发的委派失效，在途run按实际结果收尾，沿第12节与第23.3节的epoch规则。

第18.1–18.6节新增的类型与字段由F04原owner按第23节发布新schema版本与兼容测试后，S10才接入；F04已完成的门禁不因此失效，F05/F06等当前包不以这些字段为完成条件。对应AP16.03与AP19.04及容量/Hooks补充场景，全部仍是待实现用例。

### 18.5 Agent Hook Contract

Hook 是受控的生命周期观察与前置准入机制，不是第二个任务执行器、权限中心或主进程回调表。所有 Hook 由`ExtensionService`管理，执行在隔离的Extension Host中；HostAuthority、ToolBroker、当前grants、设备lease、EgressDecision和OperationJournal始终是权威，Hook不能绕过或扩大它们。

```typescript
type HookEventKind =
  | "task.preflight"      // 委派/任务准入前同步闸门
  | "tool.before"         // 工具派发前同步闸门
  | "tool.after"          // 工具结果后的异步观察
  | "task.settled"        // TaskRun确定收尾后的异步观察
  | "task.cancelled"      // 取消事实确定后的异步观察
  | "session.recovered"   // 会话恢复后的异步观察
  | "evidence.created";   // 新证据登记后的异步关联

interface HookDefinition {
  id: string; version: number; digest: string;
  scope: "builtin" | "user" | "project" | "session";
  event: HookEventKind; matcher: HookMatcher;
  capabilityCeiling: string[]; timeoutMs: number;
  maxConcurrency: number; sourceRefs: ImmutableReference[];
}

interface HookInvocation {
  invocationId: string; operationId: string; eventRevision: number;
  hookRef: { id: string; version: number; digest: string };
  event: HookEventKind; payloadRef: ImmutableReference;
  permissionEpoch: string;
  state: "queued" | "running" | "succeeded" | "denied" | "failed" | "timed-out" | "cancelled" | "unknown";
  outcome?: "allow" | "deny" | "require-approval" | "defer" | "observe";
}
```

`task.preflight`与`tool.before`只在静态Schema、当前授权、目标身份和资源预留已经通过后触发。它们可以返回`allow`、`deny`、`require-approval`或有界`defer`；同步Hook超时、断连、协议错误或结果未知时，新的不可逆派发拒绝并保留可查询HookInvocation。`tool.after`、`task.settled`、`task.cancelled`、`session.recovered`和`evidence.created`只能返回`observe`，用于证据、诊断或通知；它们失败不回滚已完成工具，也不能改写原OperationReceipt。

Hook输入默认只包含事件身份、冻结摘要、状态、目标引用、权限/资源摘要和有界结果引用。原始prompt、完整工具参数、凭据、环境变量、工程全文和设备字节必须通过显式受保护`ContentRef`逐项授权，不能因Hook绑定自动获得。Hook输出是结构化结果，不能直接修改工具参数、目标、模型、权限、Egress或TaskRunTree；需要改参数时必须建立新的typed preview/approval和新的requestDigest。

Hook不能等待它所拦截的同一OperationId、同一工具批次或其自身后代，否则返回`HookCycleDetected`。`defer`只允许等待不同的已登记资源/用户批准，并受原Task/Attempt deadline限制。Hook队列本身不占subagent执行许可；父run因纯调度等待让出许可仍须满足§18.2，不能仅因Hook排队直接减计数。Hook自身使用独立`hookConcurrency`和有界队列，其实际进程也受Host管理，不能通过Hook绕过subagent许可、模型限额、构建限额或设备独占。

HookDefinition的导入、启用、禁用、升级和回滚均先预览来源、版本、digest、作用域、事件、匹配条件、权限上限、超时和并发；工程目录中的Hook默认不执行。Git/厂商/工程脚本Hook只有在用户对具体来源和grant明确批准后才可运行，来源变化使排队预览stale；只读inspect、画像和离线检查必须证明Hook调用数为零。未知来源代码、任意主进程Hook、隐式shell、继承凭据和未声明网络/设备访问均拒绝。

每次HookInvocation以`invocationId + operationId + eventRevision`幂等写入原Journal；重复事件返回原回执，不重跑Hook。Hook版本、权限epoch、匹配快照或事件revision变化时，未派发调用返回`HookBindingStale`，在途调用只允许按原OperationId查询或取消。服务重启先从Journal恢复queued/running状态并查询隔离Host；无法证明Hook已结束时保留`unknown`，不重放可能的写入、外发或设备动作。

Hook门禁验收覆盖正常allow、deny、批准、超时、断连、未知回执、撤权竞态、版本更新、重复事件、Hook自等待死锁、父等待让槽、当前已验证subagent并发档案下独立背压，以及`tool.after`失败不改变原工具事实。Hook合同本身不证明第三方Hook格式兼容；具体外部格式须经ExtensionService版本化adapter和独立实测后登记。

### 18.6 Subagent并发与物理资源容量

产品默认同时执行4个subagent，其余排队，并发可在已验证范围内配置。默认值`subagentConcurrency=4`不是旧启动器的窗口/实例数，也不是累计/排队任务数。非根TaskRun从获准执行至确定收尾或持久移交纯调度等待占一个subagent许可；递归子孙、不同树/根/SID共用额度，重试/恢复不重复计数，未知执行仍保留许可。根协调run不占subagent许可，创建新根仍需用户/任务准入，不能将后代改标根run绕过额度。

TaskService持久维护原TaskRunTree；跨根许可由原HostAuthority在现有资源仲裁记录中绑定treeId/runId/parentRunId/OperationId/epoch，沿原F05 Journal提交和查询，不另建许可账本。逻辑执行许可与实际进程claim分别记录关联：独立runtime、共享宿主、模型请求、Hook和工具进程均以实际部署拓扑验收，未验证的共享宿主不声明支持。Host物理进程容量档案必须冻结具体机器/实现/版本，足以承载本次声明的subagent并发及根协调/后台服务；不能继续用旧窗格常量限制subagent，也不能简单改该常量冒充subagent调度实现。

已有§18.2独立进程路径保留：先持久关闭派发/检查点与移交等待，再确认原进程退出，才释放对应进程claim并让出其执行许可。若后续支持共享宿主，须另以严格版本化协议证明该run暂停且无法继续派发后才能让出逻辑许可，其他run仍运行时不得释放整个宿主claim；该分支未验证则不启用。未知状态、未配对业务工具或副作用仍不得让出许可。任务队列数、活跃subagent数、等待数、根run数、实际进程数分别报告。

每个受支持并发档案均使用可重叠执行的真实Pi派生会话，在冻结机器/模型接收器与工具负载下验证活跃数、队列公平、取消、崩溃恢复、内存和成本。首发默认4，实际支持上限由F06/S10实测后发布到版本化档案；用户设置超过已验证上限时明确拒绝并说明，不静默降级或放行。模型接收器可使用明确标注的本地协议夹具，外部供应商吞吐另行实测。排队记录、空session或等待项不算活跃并发。100仅为后续压力研究候选，不是首发承诺或发行门禁；16/32/64也不是由旧启动器派生的升级关卡。

模型请求、构建进程、设备/探针lease、Hook invocation、存储和网络出口分别有自己的并发/容量档案。总准入取相关策略交集；一个资源类别受阻时，其他不相关工程可继续。队列按登记顺序公平推进，父runtime的纯调度等待可在检查点、原进程退出和槽位释放均持久确认后让出runtime槽；让槽不释放工程、设备、预算或未知副作用claim，也不让恢复申请插队。

每次容量实验记录实际活跃subagent与进程峰值、排队时长、拒绝原因、取消延迟、Hook/模型/构建/设备独立使用量、进程与Job排空、崩溃恢复和重复副作用计数。容量探针不能只创建排队记录或空会话；必须分别证明真实subagent活跃数与实际进程数、跨根HostAuthority共享、父等待推进、撤权/取消与恢复。本会话开发用subagent数量由当前工具环境决定，不是产品能力或验收结果。F06负责许可/物理claim关联，S10负责真实委派与公平恢复，S06负责Hook独立背压，S16消费同包最终证据；后置集成不反向成为现有F05/F06基础门禁前置。

## 19. 长期记忆与跨项目显式共享

[记忆专项](2026-12-05-agent-platform-memory.md)固定working/session/project/user/shared-collection五类scope、MemoryRecord/MemoryPolicy/MemoryChangePlan/MemoryRecallSnapshot/MemoryTombstone与MemoryForgetLedger控制状态、来源与候选确认、并发版本、适用性/TTL、纠错/共享/遗忘及备份恢复。首版user与共享只在同dataRoot及principalIdentity权限域，项目内容不隐式提升范围，不自动跨根同步。S17实现单一MemoryService，S10可选引用，S13接入原备份协调器，最终S16验证AP28.01–AP28.10。

记忆是有来源的候选事实或用户偏好数据，不是额外系统权限，也不是保存全量聊天的无限上下文。ContextSnapshot通过`memoryRecallSnapshotRefs [{id,digest}]`冻结召回快照，其来源并入sourceRefs和完整消息manifest，后续child/compaction保持血缘；快照保留记录版本、选择理由与删除/权限水位。prepareRecall不发送模型，实际dispatch再validateRecall，失效后不能继续沿用已拼接正文。远端抽取、embedding与rerank复用第16节Egress和第10.3节预算，不能因“记忆后台任务”绕过；遗忘同时约束记录、派生摘要和后续模型/导出使用。MemoryForgetLedger权威不可得的旧备份只隔离，不凭旧快照重新授予使用权。

## 20. 系统集成与知识维护的服务归属

[系统集成专项](2026-12-05-embedded-system-integration.md)拥有SystemIntegrationService、SystemGraph/ConfigurationPlan/BuildSet/DeploymentPlan/ValidationPlan与Linux执行/目标连接schema；E18–E20消费同一BuildService/ChangeSet/Artifact/Journal和Host/lease。Linux执行代理是委托执行端，不能绕过父Host或把远端未知结果当本机进程已结束。

[知识维护与选型](2026-12-05-knowledge-maintenance-selection.md)扩展既有KnowledgeService的定期维护、候选接纳与选型API，S18复用S07/S08 store/IndexGeneration、S09 runner、S12 DependencyPlan。维护任务由RootOwner既有工作队列承载，策略/水位/候选/选型结果加入原WriterCheckpoint，不另建权限、备份或后台owner。

两类扩展均通过CommandRegistry的同版action判别分支提供帮助、preview及实际effect；只读查看不执行生成器/SSH/模型或联网检查。运行前权限/资源/目的地复验、恢复幂等和取消沿本文件公共契约，具体字段只在对应专项维护。

## 21. 文件依赖、提示词与模型配置归属

[文件依赖专项](2026-12-05-file-dependency-context.md)定义WorkspaceService文件上下文子接口，复用FileService/DocumentSnapshot/ContentRef与构建/LSP/SystemGraph；分类、图、影响与ContextPack是版本化派生视图，不拥有另一套正文、保存、任务派单或授权真相。

[提示词专项](2026-12-05-chipdeck-prompt-system.md)定义PromptTemplateVersion/Composition/Snapshot/评测资产。组合器沿S09既有PromptService，运行时以实际工具/权限/预算强制执行；知识、网页、记忆和普通文件内容保持数据身份，不通过拼接升级为开发者指令。完整有效prompt及实际模型输入版本可核对，不能仅保存模板名。

生产核对统一由提示词专项§12定义`ClaimAssessmentReference`，直接定位独立且绑定不可变命题/subject/核对操作的ResultClaimCheck；S09提供基础合同，S17/S18原owner消费，不反向依赖。聊天ResultClaimSet只是聚合，知识页人工核对和手动记忆无需虚假session/attempt/response。输入→Claim→Check→Set或领域结果单向封存；旧schema历史只读、当前核对另生成新版本，不能用局部claimId或类型相似代替精确绑定。

[模型配置专项](2026-12-05-model-configuration.md)细化已有ModelRouter/Provider/ModelBinding、角色策略、参数能力、探测及草稿发布；不另建凭据/路由/预算/会话所有者。请求使用冻结绑定，配置更新只影响后续允许的新请求；已发送未知结果不以切provider/模型自动重放。参数/能力以具体版本adapter与实测证据为准。

公共EgressPolicy新增research用途用于搜索query外发。Schema迁移必须保留旧策略仅原有purposes，不默认启用research；外部网页后续送模型或索引还需chat/embedding等原用途分别授权。只读本地prepare/preview不是调用网络的许可。

模型控制请求使用 EgressPolicy 的 model-auth、model-catalog 与 model-health，分别约束所选 adapter 的直连认证、目录和健康请求。相应 scope 不包含 chat。秘密经 Host 凭据 transport。旧策略保留原用途权限，首次使用新用途按实际授权核对。S02/F08 同步策略 Schema、消费与失败测试。

MCP认证控制请求只使用`mcp-auth`，不得借用model-auth/model-catalog/model-health、chat或research。仅S05按用户明确server计划经S02/F08唯一Egress权威发起受支持协议的metadata、client registration、token exchange/refresh与revoke；工具调用、资源正文读取和模型生成不在此purpose内。每条mcp-auth目的地必须绑定`providerId=mcp:<serverId>`、精确endpointIdentity与mcpAuthenticationBinding；该binding冻结server revision/origin、规范化resource、authorization server/issuer身份、受信metadata digest及端点角色。首次metadata发现只能访问用户已登记server的精确发现端点；不同源authorization server关系取得后须先预览授权目的地并发布完整binding，不能自动追随metadata/redirect。应用发起的每个认证HTTP请求仍核对端点角色及当前policy revision/epoch。系统浏览器只在用户明确同意并启动精确的初始authorize URL；浏览器随后发往IdP/联邦站点的请求不由Embit Egress代理/逐跳控制，UI必须说明该边界。撤权/取消使未完成loginOperation失效、清除待用state并拒绝后续callback/token exchange；已打开浏览器中已发生或后续的外部流量无法由应用证明被撤回或停止。logout先关闭本地新准入，远端revoke未获授权或结果未知则报告未确认，不用撤销动作绕过Egress。

MCP认证成功不授权tools/list或业务调用。远程MCP的catalog读取及目录刷新、`tools/call`、`resources/read`、`prompts/get`和既有调用的status/cancel须单独通过`mcp-operation`与同一S02/F08 EgressPolicy/Decision/epoch；不借用`mcp-auth`、模型用途、普通chat或research。策略按`serverId/serverRevision/origin`、精确endpointIdentity、操作种类及允许的resource身份/tool definition摘要绑定，限制`maxContentBytes`；resource与tool允许列表只含逐项冻结的身份/摘要，不支持通配，空集合表示禁止该类对象；operationKinds必须非空，且数组外字段/未知操作拒绝。Tool call的tool definition digest须属于本轮catalog；`resource-read`/`prompt-read`须有精确resource身份。单次EgressDecision再冻结实际contentManifestDigest、原OperationId（若恢复/取消）、当前permission epoch与发送来源范围。资源/提示响应的后续模型处理另过相应chat等用途。S05取得mcp-operation并不授ToolBroker执行批准，ToolBroker grant也不授网络外发；调用必须两者均许可且当前有效。status/cancel仅对原已派发OperationId、原用户批准与受保护recovery-custody执行查询/控制，不能创建新业务请求或升级为任意工具调用。S02/F08收到撤权须在实际网络派发前拒绝，未完成/未知操作按原回执核对，不假报对端已收到取消。

公共DebugSession的subject合同也必须严格判别并在§23发布新精确版本：CPU firmware subject保留ELF/固件manifest/symbol map身份；programmable-logic subject绑定设计输入/bitstream与probe-map摘要及信号/时钟域，硬件capture必须另绑定实际bitstream、设备代际和lease，simulation则绑定SimulationSession及profile。`targetKind`（hardware/simulation）与subject域正交；无CPU的FPGA逻辑采集不要求或伪造ELF，CPU调试既有ELF校验不放宽。旧strict客户端对新subject明确unsupported，只读保留历史。

F08/S02同步严格Egress schema与Decision绑定，S05生产认证/业务操作计划及消费；沿§23发布新的精确合同版本/摘要并显式协商，不在旧strict schema中偷加可选字段。旧策略迁移保持原purposes和授权，缺`mcp-auth`或`mcp-operation`/各自binding时分别拒绝，登录不自动升级为业务外发。兼容用例至少覆盖：仅mcp-auth可登录但`tools/list`与业务请求零派发；仅mcp-operation不能兑换token；ToolBroker grant缺Egress及Egress缺ToolBroker grant均零工具派发；错server/resource/tool digest、超内容限额、派发前撤权零请求；撤权使待处理callback无法交换，且不声称系统浏览器后续流量为零；status/cancel只查原OperationId、不重发；旧策略迁移后两种MCP用途均默认拒绝。fixture与真实第三方登录证据分列。

提示词编辑辅助沿提示词专项§11扩展既有组合/草稿服务：本地补全调用CommandRegistry.complete与当前授权对象，模型改写使用同一Context/ModelRouter/Journal，chat用途仍需覆盖本次选中草稿。bufferRevision与持久draftRevision分开，接受提案只改buffer；迟到/取消不覆盖当前输入，保存/发布/发送各自明确。供应商能力与路由一致性探测沿模型专项§9，不建立真假型号鉴定权威或第二路由器。

## 22. 既有项目与主机任务接入归属

[四项目专项](2026-12-05-local-project-integration.md)扩展WorkspaceService工程子接口，拥有LocalProjectInventory/ProjectIntegrationPlan与逐模块CapabilityAdoptionCandidate；原ProjectRootBinding/FileService/WorktreePlan/ChangeSet仍为身份和文件权威。工程组只引用独立工程，关系不扩大读取/共享/模型外发范围。主机Python/Node/出版任务复用BuildService的受管host-task分支，和芯片固件计划明确判别；新计划/命令schema由原owner登记，不以无目标芯片占位或自由shell替代。

## 23. 可升级接口、扩展点与兼容生命周期

用户要求未来持续增加能力。本节约束现有服务和注册表的演进，不增加第二套插件平台、权限、任务账本或配置中心。首批接口在对应F/S/E包实现并有测试后才列入可用能力；预留类型和候选适配器始终标未实现。

### 23.1 扩展点与唯一接入位置

| 扩展点 | 既有owner与接入方法 | 必须保持的边界 |
|---|---|---|
| 模型直连 | ModelRouter 的 ModelProvider adapter，S01/S02/S04 | 共用 ModelBinding、Context/Egress、预算和用量记录 |
| 工程/工具链/系统/仿真 | WorkspaceService、BuildService和SimulationService已有adapter，E03–E09/E18–E22 | 同一工程/worktree、冻结BuildPlan与支持矩阵；插件发现不自动运行工程脚本 |
| 设备/Debug/测量/资源协议 | DeviceService、DebugService、MeasurementService的adapter，E10–E14/E17 | 句柄和claim由Host管理；声明平台/设备/固件/连接兼容范围，未知副作用不释放资源 |
| 知识解析/解码与维护 | KnowledgeService摄取/解析器，S07/S08/S18 | 同一来源/内容摘要/索引代际/引用与撤权；解析内容不变成工具指令 |
| 工具/命令/skill/提示词及模式贡献 | ExtensionService、ToolBroker、CommandRegistry和原PromptService/模式定义，S05/S06/S09/S10 | 命名空间、参数schema、actionPolicies及同版帮助；模式/提示词贡献只能缩小现有工具与权限上限 |
| UI面板和可视化 | F12工作台的声明式panel贡献，由S06安装登记 | 仅引用已登记commandId/数据投影；无任意HTML/JS、主进程import、文件系统或网络特权，沿UI§19显示规则 |
| 后续平台Host | 原Host协议的OS适配，F04/F06 | 同一回执/取消/路径身份/能力语义；未实现平台或厂商SDK标unsupported，不用空实现报成功 |

内置与外部实现采用同一版本化adapter契约；只有外部扩展经过ExtensionService安装生命周期。不得要求所有内置基础能力等待S06，也不把未来插件直接import进主进程。一个扩展可以贡献多类能力，但每类由原服务owner校验和登记，名称冲突不能覆盖内置命令或其他来源。

### 23.2 版本声明、握手与冻结

F04在既有capabilities类型内定义`ApiContractRef {id, apiVersion, schemaId, schemaDigest}`：id使用稳定命名空间，apiVersion为语义版本。schemaDigest绑定完整schema闭包：`{rootContract,files:[{path,sha256}]}`收集递归可达引用文件、按文件名序排列，每个sha256绑定文件原字节；manifest按protocol-v1/JCS生成固定UTF-8字节再取SHA256。不能只hash入口文件而漏掉被引用定义。schemaId声明bundle-v1；同id/version不得换schema或行为。Extension manifest保持原id/version/digest/platform/hostApiRange/entry/capabilities/permissions/configSchema，并显式固定manifest schema版本、requiredContracts/optionalContracts和受控migration声明；不向旧strict版本偷偷加字段。实际合同表、错误码和夹具由owner交付，版本范围仅筛选，不替代兼容证据。

握手使用单独固定且有上限的bootstrap schema，列支持的protocol majors、精确合同引用、产品/Pi/Host及扩展manifest摘要。双方从交集中选择协议和精确合同集合，必需合同缺失返回`CapabilityNegotiationFailed`及缺项；明确可选的功能才可降为不可用。协商结果持久绑定连接/运行manifest，新请求引用其摘要。旧端仅支持原v1握手时只能按已经发布的v1固定合同通信；不能伪造其支持新能力，也不能在旧信封中塞未声明的扩展字段。F04确定首版bootstrap实际schema并实现TS/C#双端样本，后续不修改同版本字节定义。

工具或插件“存在/兼容”不等于当前获授权或目标设备可用；dispatch仍核当前grants/epoch/根/设备与来源。schema不得把未知执行选项当可忽略metadata。新增必填字段、新枚举值、返回/取消语义变化按breaking合同版本处理；仅新增可选且语义不变的字段也须发布新的精确schema并协商，旧严格schema保持原行为。

在途操作继续使用已冻结版本、参数与原OperationId；升级不能重算摘要、重派未决动作或把历史回执重新执行。旧编码的status/cancel由owner保留兼容handler或经测试的无损适配，直到关联操作与claim已核对收尾；无法兼容则阻止升级激活，不能以未知版本为由丢失停止入口。当前撤权仍立即约束后续dispatch。

未知事件类型不得驱动成功、busy解除、权限或资源释放。客户端标相关投影stale，按原游标请求可理解的快照；仅对schema声明为可选展示的事件可有界保存opaque记录并推进接收游标，不能将“已接收”当“已应用”。缺必需事件/快照能力时禁止该功能新动作，保留可用的旧操作status/cancel与诊断路径；不盲目无限重连或重放。

### 23.3 升级、配置保真与回退

ExtensionService的previewInstall/update/rollback复用原DependencyPlan、OperationJournal及数据生命周期：校验来源/签名/依赖/合同/权限差异→准备并排版本→迁移预检与一致点备份→隔离staging转换和校验→原writer锁内revision/CAS核对→激活。migration声明固定输入/输出schema、实现摘要、受控数据范围和资源预算；可信代码的执行仍按§12呈现权限，不能借“迁移”读取任意文件或联网。迁移不导入历史批准/凭据明文，不修改原工程或重放旧任务。

配置与数据按domain schema管理。旧编辑器只可通过原owner支持的typed patch修改已理解字段；schema明确划定的可保留非执行扩展区由owner原样保留子树并重新校验完整文档，不能把未知字段先解析丢弃再全量保存。未知控制/安全字段、未来domain schema、旧writer无法证明的无损修改均拒绝写入并显示诊断；原文件可只读导出，不降级成空默认。秘密沿CredentialRef重绑，不转为普通配置。

启停/升级统一生命周期：停止新准入、登记draining、处理在途status/cancel、核对claim和writer检查点，再激活新版本。热更新仅允许合同明确支持且有证据的贡献；设备输出、采集、写者和未知操作不能强切。禁用立即撤销后续平台API准入，在途未知保留原版本恢复元数据/必要控制handler和原claim fence；卸载不能删除尚需核对的状态。并排版本不等于并行写同一数据域。

回退包与回退数据分开预览。存在经过验证的逆向迁移才可原地回退；否则恢复兼容备份至隔离根，保留升级后新增数据供明确导出/处理，不能静默丢弃。任一阶段崩溃从原Journal查询已提交状态，CAS冲突重新预览，不能重复跑可能有副作用的migration；unknown仍沿公共恢复语义。

### 23.4 支持窗口、开发文档与验收

历史schema兼容证据须包含冻结时的完整闭包原字节、摘要及可追溯来源。只有旧摘要而缺原件时，记录缺失文件、预期摘要、已核查来源与受影响合同，将该历史兼容子场景保持受阻；不得从当前类型/样例重建后声称是原件，也不得改旧门禁输入摘要以取得通过。找回原件后先核摘要，再运行双端旧新schema与协商反例。确需另发合同，按§23.2发布新的精确版本并登记不支持的旧组合；新版本通过不补证历史原字节保持性。涉及未决操作时仍按§23.2保留可验证的status/cancel路径，无法兼容则阻止相关升级激活。仅受影响的兼容声明与依赖该声明的激活受阻，其他独立验证可继续。

每个发布版附机器可读`api-compatibility.json`和同版开发文档，列UI/CLI/service/Host/Pi/扩展合同、支持OS、配置schema读写范围、迁移路径、deprecated版本/替代入口及停止支持版本。默认覆盖当前与前一个已发布稳定产品版本的明确组合；未有前版不虚构兼容测试，破坏性变化须在激活前明确阻断不支持组合。正常弃用至少经过一个稳定版的提醒和迁移窗口；已撤销/有明确安全问题的扩展可立即禁用，但保留诊断、数据和必要停止恢复通道。没有承诺无限历史版本兼容。

F04交付`packages/contracts/src/compatibility.ts`、双端协商/旧新schema测试和`docs/contracts/extension-api-v1.md`；F11把命令版本/别名弃用/help接同表；F12验证panel能力状态/布局恢复及旧客户端提示。S06交付原`packages/extension-host/src/{compatibility,lifecycle,migrations}.ts`、最小声明式面板/命令样例和独立进程adapter样例，文档写清字段、错误、权限、status/cancel与测试方法；样例不使用真实账号/硬件，也不成为默认安装项。S12/S15负责版本支持表、升级迁移和回退；S16打包同版SDK说明/示例并核验安装结果，各领域owner补实际adapter合同测试。S06/S12先复用F10已交付数据域的checkpoint和隔离恢复，不反向等待S13/S15整包；P6再验证全部writer及真实升级。

| 验收场景 | 明确断言与所属AP |
|---|---|
| 新旧UI/CLI/Host/扩展交叉组合；缺必需能力/假schema摘要 | 可协商组合得到相同精确合同；不兼容零新派发，status/cancel仍可达或升级未激活；AP02.06、AP19.03/.06、AP20.04 |
| 配置未知可保留展示字段、未知安全字段、未来schema、并发编辑 | 合法typed patch后保留字段语义/值与引用；安全未知/未来schema拒绝覆盖，CAS冲突无丢失；AP13.03、AP20.04 |
| 活动工具/硬件unknown时升级、旧回执丢失、禁用后迟到请求 | 不换在途版本/重放、不释放未决claim；取消核对路径保留，新增请求拒绝；AP19.03/.06、AP13.07 |
| staging/备份/激活各提交点失败；逆迁移不存在 | 原状态可定位；未提交候选不生效，不能以旧包写新schema；升级后新数据保留；AP13.03/.07、AP20.04 |
| 新增示例命令/面板/adapter、未知事件/版本被卸载 | 原registry帮助/预览/权限与UI一致；无空成功handler、任意主进程hook或成功误判；AP25.04、AP19.06 |

这些子场景纳入原189项AP的必需覆盖表；协议fixture、示例插件和实际产品升级分别记录，不能以样例成功关闭真实设备/供应商或全部兼容矩阵。

认证binding采用严格kind分支：discovery仅核已登记server身份、精确approvedMetadataEndpoint与metadata角色，不能注册、authorize、交换或刷新token；resolved-auth必需resource/issuer/metadataDigest及端点角色，必须由新预览显式发布。缺分支、混填或把discovery用于token端点均零派发。
