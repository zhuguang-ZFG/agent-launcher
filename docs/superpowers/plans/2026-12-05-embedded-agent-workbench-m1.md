# Pi Agent 平台 P0/P1 通用底座 Implementation Plan

> **接口示例与原M1设计参考，不是第二条执行队列。** 当前执行次序和完成状态仅由HANDOFF及F/S/E任务包决定；下文Task1–7/checklist保留为来源与接口说明，不单独领取。按当前会话授权并行分工，依赖与验收以对应F任务包为准。

**Goal:** 交付从固定 Pi 源码构建的自有运行时，以及由 CLI-first 验证、随后供桌面复用的共用后台服务；验证流式、只读工程工具、取消、恢复、提示词和扩展契约基础。CLI 先形成可用协议闭环，桌面 UI 不另建执行引擎或账本。

**Architecture:** Tauri 2/React 与 CLI 都调用同一 workspace-service；薄 Rust shell仅暴露窗口限定的类型化命令并管理应用生命周期。workspace-service协调由同一HostAuthority管理的Pi Node sidecar与Windows Host；Pi SDK的资源、工具、会话和模型显式配置，产品维护自己的协议与源码派生补丁。

**Delivery order:** 先交付 CLI/协议基础壳（帮助、版本、诊断、只读发现、输入校验、JSON 与退出码），再在 F09/F10/F06/F07 依赖满足后接入权威 `agent run`、回执、状态、取消和恢复；最后由桌面 UI 接入同一 CommandRegistry、SessionService 和 OperationJournal。基础壳的通过不关闭 F11 整包，也不改变 F11 对真实 runtime/备份/Host 的依赖。

**Tech Stack:** Windows x64；Node24、TypeScript/npm、Tauri 2/Rust shell/React；随包固定WebView2 runtime；Pi v1.7.0；新.NET10 LTS Host（旧模块仍.NET8）；Node行为测试、C# console harness、Tauri/WebView2实包E2E。Electron F03 probe作为历史兼容数据保留，不作为本壳门禁。

**Spec:** [总 spec](../specs/2026-12-05-embedded-agent-workbench-design.md)；[完整交付图](2026-12-05-pi-agent-platform-development.md)。本计划仅 P0/P1，不代表 AP01–AP31 已完成。

## Global Constraints

Flash执行模型按[共同执行规则](../../AGENT-PLATFORM-EXECUTION.md)及[F底座任务包](2026-12-05-flash-foundation.md)逐包落实；本计划保留接口与SDK示例，任务包给出具体文件、步骤和失败验证。当前状态只由HANDOFF维护。

- Windows 首发，架构预留 macOS/Linux；STM32 和 ESP32 都需要，先通用底座。
- Pi 基线 `fb0fe823539f6d04850f6e34748c01f01f212e1f` / v1.7.0，MIT；自有运行时禁止回退到 global pi CLI。
- 旧 Core 纯 BCL、无 UI/磁盘/进程、零新增第三方 NuGet；新 npm 依赖固定锁文件。
- 既有未提交工作全部保留，旧进程/生产配置不被测试修改；旧门禁与新平台门禁区分记录。
- 当前产品范围按总spec§1.1：签到、机场订阅/运营、泛AI教程不进入新平台/默认上下文；源数据保留。语言继续TypeScript与.NET Host，Rust仅按§2.3局部评估，不作为P0额外重写任务。
- 状态性测试用仓库外 TEMP/AgentLauncher-tests-*，.NET 串行 `-m:1`，GUI 套件串行。
- 接口失败默认不执行；进程/设备执行权与未知占用语义保留，UI 不拥有任务生命周期。

## 文件与所有权

| 文件/目录 | 职责 |
|---|---|
| 根 `package.json`、`package-lock.json`、`tsconfig.base.json`（新增） | npm workspaces、固定工具链和统一 TS 检查 |
| `vendor/pi/`、`vendor/pi-model-data/`、`runtime/{pi-upstream,pi-model-data.lock,dependencies}.json`、`runtime/PI-PATCHES.md` | 固定源码、模型目录快照/输出摘要、运行时与补丁来源 |
| `packages/contracts/src/{session,operations,capabilities}.ts` | 无 IO 产品 DTO/状态及跨组件契约 |
| `packages/agent-runtime/src/{main,pi-session,resources,events}.ts` | 自有 Node 入口、SDK 配置、事件转换 |
| `packages/workspace-service/src/{sessions,operations,store}.ts` | 会话/操作协调、幂等和恢复 |
| `packages/prompt-system/src/{templates,compose}.ts` | 首批角色、变量和有效提示词组合 |
| `src/AgentLauncher.Host/` | .NET10 LTS console Host；从既有Worker/Windows边界接入并重新验证进程权威 |
| `packages/agent-runtime/src/tools/{inspect,read,bridge}.ts` | 两个只读工具与 Host 调用 |
| `apps/desktop/src-tauri/{src,capabilities}/`、`apps/desktop/src/{bridge,renderer}/`、`packages/ui/` | Tauri命令/每窗capability、窄类型化bridge、React视图与真实会话页；不含任意invoke、shell或路径API |
| `apps/cli/src/main.ts` | 同服务的命令行客户端 |
| `tests/platform/{contracts,runtime,host,desktop,cli}/` | 行为/集成/E2E，固定夹具与实际运行分层 |
| `scripts/{build-platform,test-platform}.ps1` | 新平台串行构建/门禁与包检查 |
| `scripts/prepare-pi-model-data.mjs`、`tests/platform/runtime/electron-probe/`、`tests/platform/gate-requirements.json` | 只读锁定快照生成、独立兼容探测及分阶段必需用例清单 |

修改现有入口仅限必要的 Worker/IPC/测试 guard 与复用模块，不能整段复制出另一套资源账本。新增目录 AGENTS 说明其边界，旧 .NET 规范继续适用旧目录。

## Task 1：固定源码、依赖与可复现构建（P0）

**Files:** vendor/pi、vendor/pi-model-data、runtime 清单、根 workspace 文件、新 build-platform/test-platform.ps1、prepare-pi-model-data.mjs、`tests/platform/runtime/{source-baseline,runtime-compatibility}.test.ts`、独立 electron-probe 和 gate-requirements.json。文件清单与精确依赖版本以 F03 为唯一所有者；本 Task 不创建另一套锁文件或构建入口。

**Interfaces:** `build-platform.ps1 -Phase source|product -OutputDirectory <path>`。本 Task/P0 只用 source，交付 Pi/模型数据闭包、独立兼容 probe 与 `source-manifest.json`；不依赖后续 F06/F07/F11/F12 的 Host/runtime/CLI/UI 实现。product 留到 Task7/F12/F13，必需组件缺失直接失败，输出 `package-manifest.json`；source manifest 不可通过产品启动或发行验收。测试入口和 gateScope/包摘要参数完全复用 F03 契约。

- [ ] 写基线失败检查：缺源清单、SHA/文件摘要不符、包版本不符、global pi 才能启动均失败。
- [ ] 固定官方 commit 下载至隔离临时目录，核对发布版本和许可证后引入 vendor/pi；不导入 .git、node_modules、产物或个人配置。已存在目录有修改时先保留并对照。
- [ ] 根 workspaces 包含 apps/*、packages/*；Pi 作为独立固定源码树构建，运行时引用其本地构建包。保留 Pi 上游 package-lock，自有根锁单独维护，不将 vendor workspaces 并入根 workspaces。依赖锁定并记录上游构建需要的安装脚本；只执行审查后的必要脚本。
- [ ] 保留F03既有Electron源码probe的历史结果，不将其计为桌面产品证据。P1按已核对的Tauri 2 API/支持矩阵锁CLI、crate、Rust target及React/Vite版本，固定来源/hash/许可及待验证状态；WebView2固定运行时作为必需payload的生产者为本任务唯一owner，发行S16消费。隔离probe验证WebView启动、具名命令双向schema、窗口label/权限拒绝、Node sidecar创建/握手/取消/退出及搬移，零模型请求。不兼容时保留失败并定位依赖；禁止任意PATH fallback；原生/wasm资源按真实包入口验证。
- [ ] 普通 Pi build 会实时获取模型目录；按 F03 先固定有限来源/目的地、字节/时限和本地输出，再取得获许可快照写入 vendor/pi-model-data。pi-model-data.lock.json 记录 URL/响应 hash/许可/时间和生成输出 hash；prepare-pi-model-data 只读已锁本地快照，经最小、入账的 source-loader 适配运行原生成器，固定时间和输入顺序，产出 TS 聚合/分片、providers/data JSON 及 manifest。缺必要响应、hash 不符或来源许可不明保持受阻，不用实时最新目录补空。
- [ ] 建立本地包依赖闭包和搬移测试，运行包不能残留指向源码树的 symlink/绝对路径；SDK import 不解析到全局安装。
- [ ] 记录基线/补丁/构建输入/许可证与已选组合的 P0 实测结果，完成断网重建及缺快照/hash 不符/隐式 fetch 的反例。source 阶段只标来源与兼容基础完成；不自动 npm publish 或远端 fork。

清单最小字段：

```json
{"schemaVersion":1,"repository":"https://github.com/earendil-works/pi","tag":"v1.7.0","commit":"fb0fe823539f6d04850f6e34748c01f01f212e1f","license":"MIT"}
```

固定上游普通 root build 会调用 ai 的 generate-models --strict 并实时读取目录，不能作为可重现生产构建。F03 的本地快照准备入口创建且数据锁齐全后执行：

```powershell
npm --prefix vendor/pi ci --ignore-scripts
if ($LASTEXITCODE -ne 0) { throw 'Pi locked dependencies failed' }
node scripts/prepare-pi-model-data.mjs --input-manifest runtime/pi-model-data.lock.json
if ($LASTEXITCODE -ne 0) { throw 'Pi locked model data preparation failed' }
npm --prefix vendor/pi run check:model-data
if ($LASTEXITCODE -ne 0) { throw 'Pi model data consistency failed' }
npm --prefix vendor/pi run build:offline
if ($LASTEXITCODE -ne 0) { throw 'Pi offline source build failed' }
$platformRunId = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
powershell -NoProfile -File scripts/build-platform.ps1 -Phase source -OutputDirectory artifacts/pi-platform-p0-$platformRunId/source
if ($LASTEXITCODE -ne 0) { throw 'Platform source closure failed' }
powershell -NoProfile -File scripts/test-platform.ps1 -Suite source -GateScope development -ArtifactDirectory artifacts/pi-platform-p0-$platformRunId/check
if ($LASTEXITCODE -ne 0) { throw 'Platform source verification failed' }
```

缺少安装脚本产物时定位具体依赖并记录所需脚本，不能直接放开所有未知脚本。上游 providers/data 未随固定源码提交，单独改成 build:offline 仍不足；必须先验证完整已锁模型数据闭包。包内生成数据与原始响应分别核再分发许可。不要运行带自动格式改写的 upstream check 后声称源码原样无修改。

## Task 2：产品协议、状态和扩展契约（P0）

**Files:** contracts、`tests/platform/contracts/session.test.ts`、`docs/contracts/agent-platform-v1.md`。

**Interfaces:** 命令 start/status/prompt/cancel/close/subscribe；事件 ready/state/input-invalidated/accepted/text/tool-candidate/model-terminal/model-usage/tool-start/tool-update/tool-result/approval/settled/error。共享字段如下；扩展/MCP、模型、知识引用、提示词和测量都用稳定 ID/版本，不嵌入具体 UI 类型。OperationReceipt、EventEnvelope及ToolEventSource来自公共契约（后者§10.1.1），以下为待实现并编译校验的最小会话类型；无会话的领域操作仍沿原领域事件，不伪造session。

```typescript
export type Phase = "starting" | "idle" | "running" | "awaiting-approval" | "cancelling" | "interrupted" | "faulted" | "closed";
export type ConnectionState = "connecting" | "connected" | "disconnected" | "resyncing";
export interface EventCursor { streamId: string; streamEpoch: string; sequence: number }
export interface SnapshotItems<T> { items: T[]; nextPage?: { ref: string; digest: string; atCursor: EventCursor } }
export interface ApprovalSummary {
  approvalId: string; operationId: string; intentDigest: string;
  expiresAtUtc: string; state: "pending" | "approved" | "rejected" | "expired" | "revoked" | "consumed";
}
export interface SessionSnapshot {
  sessionId: string; attemptId?: string; revision: number; phase: Phase; cursor: EventCursor;
  inputCapabilities: { immediate: boolean; queue: boolean; steer: boolean };
  inputAccepting: boolean; admissionEpoch: number;
  inputEntries: SnapshotItems<SessionInputEntry>;
  submissions: SnapshotItems<SubmissionAssociation>;
  currentOperations: SnapshotItems<OperationReceipt<unknown>>;
  pendingApprovals: SnapshotItems<ApprovalSummary>;
  terminalReceipts: SnapshotItems<OperationReceipt<unknown>>;
  contextSnapshotRef?: { id: string; digest: string };
}
type SessionEventBase = Omit<EventEnvelope<unknown>, "kind" | "payload" | "sessionId" | "operationId"> & { sessionId: string };
type OperationEvent<K extends string, P> = SessionEventBase & { kind: K; operationId: string; payload: P };
export type SessionEvent =
  | (SessionEventBase & { kind: "ready" | "state"; payload: { revision: number; phase: Phase } })
  | (Omit<SessionEventBase, "attemptId"> & { kind: "input-invalidated"; payload: { revision: number; admissionEpoch: number } })
  | OperationEvent<"accepted", { receipt: OperationReceipt<unknown>; submission?: SubmissionAssociation }>
  | OperationEvent<"text", { parentPromptOperationId: string; messageId: string; text: string }>
  | OperationEvent<"tool-candidate", { parentPromptOperationId: string; candidateArtifactRef: ImmutableReference }>
  | OperationEvent<"model-terminal", { parentPromptOperationId: string; completionRef: ImmutableReference }>
  | OperationEvent<"model-usage", { parentPromptOperationId: string; usageEvidenceRef: ImmutableReference }>
  | OperationEvent<"tool-start" | "tool-update", { source: ToolEventSource; toolCallId: string; status: string }>
  | OperationEvent<"tool-result", { source: ToolEventSource; toolCallId: string; receipt: OperationReceipt<unknown> }>
  | OperationEvent<"approval", { approval: ApprovalSummary }>
  | OperationEvent<"settled", { receipt: OperationReceipt<unknown> & { state: "succeeded" | "failed" | "cancelled" } }>
  | OperationEvent<"error", { code: string; diagnosticId: string; receipt: OperationReceipt<unknown> }>;
// packages/contracts/src/session.ts
export function reduceSession(current: SessionSnapshot, event: SessionEvent): SessionSnapshot;
```

ConnectionState属于客户端连接，不写入权威SessionSnapshot.phase。快照集合在同一cursor固定，nextPage不能读到新水位的记录；未加载页的批准不能默认视为不存在。已消费批准不留为可点击待批准卡，interrupted且副作用未知的回执保留在currentOperations，不能因其名称归入已结束。事件内operationId与嵌入回执/批准必须相同；运行相关事件还须核对attempt。settled只结算匹配操作，会话phase由权威ready/state更新，不能因为某个子工具完成就把整轮设idle。

输入投影改变必须沿公共§10.2原子发布input-invalidated；它是会话级快照失效通知，不按旧attempt过滤。连续接收者保留失效水位/revision/admissionEpoch并进入resyncing，原草稿保留、停止/查询仍可用；取得不低于该通知的新快照后才恢复新输入。不能仅靠phase推断inputAccepting或队列，持续连接的另一窗口也必须刷新。F04测试通知/拒绝旧快照，F07/S10分别实现P1与队列的真实发布。

普通模型 text、tool-candidate、model-terminal、model-usage 的 operationId 为公共 §10.1.1 对应模型子 ID，父 prompt 与 Journal 一致。候选、终态和用量分别引用原 Artifact、完成记录及账本证据。引用须核对 kind、Schema、digest、归属和读取权。tool-start/update/result 的 operationId 是实际工具 ID，source 匹配原模型子操作与父 prompt。只有已准入工具操作产生 tool-start，模型子响应结束由单独事件投影。

- [ ] 先测试 accepted 不完成任务、旧 AttemptId/Sequence 不更新、断管仅改变ConnectionState/缓存新鲜度、取消未确认不进入 idle；再实现 reducer 和 runtime 校验。同stream/epoch内检查连续sequence，缺口返回EventGap；epoch不符返回StreamReset并取snapshotAndCursor，不以新事件直接换代或沿用旧sequence比较。旧订阅先取消，核对当前资源后原子安装快照和cursor再回放。
- [ ] 两端协议样本覆盖错误版本/身份、重复 ID、损坏/1 MiB 超限帧、32 待答请求上限；stderr 不混入事件流。
- [ ] 固定 ModelCapability、ToolCapability、ExtensionManifest、KnowledgeCitation、PromptSnapshot、DeviceLease、MeasurementSession 的 ID/版本/权限字段和数据写者，为后续模块提供接口而非假实现。
- [ ] 落实复审契约：OperationJournal提交点、snapshot+cursor/epoch、DocumentSnapshot、DUT/lease fencing、IndexGeneration、权限撤销与上下文来源血缘。用AP02.05/06等故障用例证明跨模块接口，不能只新增DTO字段。
- [ ] 固定intentDigest与requestDigest分层及历史查询顺序；成功回执丢失后推进revision/权限epoch/凭据版本，再从UI/CLI提交原冻结请求，应查询同一记录且不执行第二次。撤权后的未派发调用仍拒绝；结果读取权限另行检查（AP02.05、AP19.06）。
- [ ] 实现ContextSnapshot/EgressPolicy、RootOwner/HostAuthorityId及备份/容量接口；同水位快照带回待批准与当前/已结束回执，游标过期重取快照不丢批准卡、不重发工具。分页保持1MiB上限（AP02.06/.07/.08）。
- [ ] 协议测试通过后保存 v1 契约；不把未实现的能力广告为 available。

核心断言：

```typescript
const initial: SessionSnapshot = {
  sessionId: "s", attemptId: "a", revision: 1, phase: "running",
  cursor: { streamId: "session-s", streamEpoch: "epoch-1", sequence: 1 },
  currentOperations: { items: [] }, pendingApprovals: { items: [] }, terminalReceipts: { items: [] },
};
const event: SessionEvent = {
  protocolVersion: 1, eventId: "e1", streamId: "session-s", streamEpoch: "epoch-1",
  sessionId: "s", attemptId: "a", operationId: "op-1", sequence: 2, kind: "accepted",
  timestampUtc: "2026-12-05T00:00:00Z", payload: { receipt: { operationId: "op-1", state: "accepted" } },
};
const accepted = reduceSession(initial, event);
assert.equal(accepted.phase, "running");
const settled = reduceSession(accepted, {
  ...event, eventId: "e2", sequence: 3, kind: "settled",
  payload: { receipt: { operationId: "op-1", state: "succeeded" } },
});
assert.equal(settled.phase, "running"); // 操作回执不代替会话权威状态
assert.equal(settled.terminalReceipts.items[0].state, "succeeded");
assert.equal(reduceSession(settled, {
  protocolVersion: 1, eventId: "e3", streamId: "session-s", streamEpoch: "epoch-1",
  sessionId: "s", attemptId: "a", sequence: 4, kind: "state",
  timestampUtc: "2026-12-05T00:00:00Z", payload: { revision: 2, phase: "idle" },
}).phase, "idle");
assert.throws(() => reduceSession(initial, { ...event, streamEpoch: "epoch-2", sequence: 1 }), /StreamReset/);
assert.throws(() => reduceSession(initial, { ...event, sequence: 4 }), /EventGap/);
```

## Task 3：自有 Pi runtime 与提示词基础（P1）

**Files:** agent-runtime main/pi-session/resources/events、prompt-system templates/compose、`tests/platform/runtime/session.test.ts`。

**Interfaces:** `createWorkbenchSession(options)` 返回 prompt/cancel/subscribe/dispose；options 显式包含 projectRoot、agentDir、modelRuntime/model、resourceLoader、customTools、sessionDirectory/sessionFile。字段全部在 pi-session.ts 类型定义，不依赖用户全局配置。创建前先完成Task4的RootOwner/HostAuthority、恢复代际与工程根绑定核对；未取得写者身份不得先打开可写Pi会话。options.modelRuntime必须是执行ContextSnapshot/Egress核对的受控适配器，所有后续模型回合都经同一路径。

- [ ] 写失败测试：默认 bash/edit/write 不可用、项目/全局扩展不自动发现、工具回合能继续、agent_end 不等于 settled、取消清队列、错误/模型能力失败可见。
- [ ] 直接使用本地 Pi SDK，配置显式 ResourceLoader、ModelRuntime、SessionManager、SettingsManager 和工具集；模型先使用本地夹具，凭据与 argv/日志分离。
- [ ] 内置规划/只读分析模板，变量校验、版本/hash 和有效预览；资料作为上下文，不提升 Host 权限。
- [ ] 转换流式/工具事件；会话替换重新订阅；冻结当前运行配置，不自动重试已提交模型请求。
- [ ] 每个实际模型回合先prepare并核对ContextSnapshot/附件/能力/发送范围；后续工具与压缩上下文保留parentContextId。模型请求接收夹具核对真实消息与摘要，切小模型、撤权及附件变化不能绕过检查（AP02.08、AP09.06）。
- [ ] 在实际派生源码运行时完成本地模型一轮文本与工具响应；保存脱敏 transcript，验证包不调用 global pi。

SDK 结构（以固定源码 d.ts 编译核对）：

```typescript
import { createAgentSession, SessionManager, SettingsManager } from "@earendil-works/pi-coding-agent";
const { session } = await createAgentSession({
  cwd: options.projectRoot, agentDir: options.agentDir,
  modelRuntime: options.modelRuntime, model: options.model,
  resourceLoader: options.resourceLoader,
  noTools: "builtin", tools: ["project.inspect", "project.read"], customTools: options.customTools,
  settingsManager: SettingsManager.inMemory({ retry: { enabled: false } }),
  sessionManager: options.sessionFile
    ? SessionManager.open(options.sessionFile, options.sessionDirectory, options.projectRoot)
    : SessionManager.create(options.projectRoot, options.sessionDirectory),
});
async function requestSdkCancel(): Promise<void> {
  session.clearQueue();
  await session.abort();
}
```

requestSdkCancel仅在明确取消时调用；SDK abort完成仍须核对已派发Host工具，不能直接发布整轮cancelled。cancel 测试用可控 SDK fixture 让 abort 挂起/失败，确认 UI/CLI 不提前收到成功；另用真实 SDK + 本地模型验证清队列顺序和恢复。

## Task 4：后台服务、Windows Host 与恢复（P1）

**Files:** workspace-service sessions/operations/store、AgentLauncher.Host、`tests/platform/host/`；既有 Worker/Windows/test guard 的必要接入。

**Interfaces:** Host 负责 start/status/stop、目录/设备执行权和回执；当前用户命名管道有连接鉴权和进程身份核对。现有 claim/Job 是唯一进程权威，新服务不自行“认定任务已结束”。

- [ ] 先测试重复 OperationId、UI 断开、子进程逃逸/残留、停止超时、Host/Runtime 崩溃、旧回调污染、新版本握手失败。普通多轮模型请求按公共§10.1.1在原Journal下有独立子op/序号与父prompt关系，F08/F09先交身份/预算/取消恢复；模型专项§10.4规定完整工具参数到可执行终态的准入，S01再扩四协议，不能等S10才修普通循环。
- [ ] 创建Node服务/runtime必须进入托管Job，使用现有挂起创建/恢复、预约/claim归属与未知占用保护；Journal持久意图和同操作查询阻止未知副作用重放，不承诺跨系统exactly-once；不从Renderer直接Process.Start。
- [ ] 产品索引原子保存 session文件/版本/模型ID/游标，Pi session 继续是模型上下文权威；损坏/未来 schema/根外引用拒绝覆盖/恢复。
- [ ] 恢复索引与活动进程先核对，不重发 prompt/写入；unknown occupancy 保留。取消先 clearQueue/abort，超时保持 cancelling，可显式托管停止，排空才释放。
- [ ] 正常退出后真实恢复一轮，崩溃后显示 interrupted；保留 pending 操作历史，过期批准不能复用。
- [ ] 运行既有 local-execution/managed-stop/资源回归，测试根在 TEMP，确认旧平台仍正常。
- [ ] 执行批准消费/派发/结果持久化各边界崩溃、快照订阅间隙、旧epoch迟到事件及睡眠恢复用例。未知副作用按资源锁定；新OperationId不能绕过核对。
- [ ] 同根并发启动仅一RootOwner；不同根连接同一HostAuthority共享16槽位、项目/设备冲突域和按卷容量预留；不同SID物理资源排他失败有明确回执，不凭根锁推定无占用（AP02.07、AP05.05、AP13.06）。
- [ ] 断开一个UI时后台继续，另一客户端能查真实状态；重连在CursorExpired时恢复批准/回执。真实写满时停止控制不等日志成功，未知状态不释放执行权；完整跨writer备份/恢复演练待P6（AP02.06、AP13.05/.06）。

## Task 5：只读工程工具（P1）

**Files:** runtime/tools、Host 的文件/工程读取、`tests/platform/runtime/read-tool.test.ts`。

**Interfaces:** project.inspect 返回工程/目标候选与来源；project.read 输入相对路径/范围，返回摘要、文本、truncated。请求携带 SessionId/AttemptId/ToolCallId 和授权；实际连接进程身份由 Host 核对。

- [ ] 测试根外、绝对路径、`..`、联接点逃逸、凭据文件、读取中变化、超限、旧授权与跨项目请求拒绝，不仅检查错误文案，还核对无外部内容泄漏。
- [ ] 实现打开后身份/根边界检查、64 KiB 单次上限和内容摘要；识别候选只读约定文件，不自动运行工程脚本。
- [ ] project.read按工程生命周期ByteFormat解码并返回编码、原字节摘要与文本范围；不能确定编码时返回明确限制，GBK/UTF-16或截断多字节字符不得悄悄替换为乱码（完整写入保真由P3/AP03.06验收）。
- [ ] 结果返回原 ToolCallId，模型收到实际结果并继续；桥失败不能改用原生 bash；重复请求返回既有回执。
- [ ] 实际派生 runtime + 本地模型完成 inspect/read → 最终回答 → settled，保存证据。

## Task 6：精美桌面与同内核 CLI（P0/P1）

**Files:** apps/desktop、apps/cli、packages/ui、`docs/design/pi-agent-workbench.md`、tests/platform/desktop/cli。

**Interfaces:** Tauri只向获准工作台label发布具名startSession/sendPrompt/cancelSession/subscribe命令；禁止通用invoke、shell、path或原始Host RPC。命令核webview label、DTO、协商/运行清单与当前权限后转发原workspace-service。CLI调用同服务，提供`project inspect`、`agent run/status/cancel/resume`、`doctor`与`--json`，命令名在契约文档固定。

- [ ] 先交付总 spec 全部关键屏的交互原型和 ZCode 对照，标清样例数据；建立 token/字体/图标/深浅色/状态/布局规则。
- [ ] 依[UI规范](../specs/2026-12-05-agent-platform-ui.md)建立选择上下文、动作状态和场景布局：工程/目标/会话切换后，旧结果保留历史标记且不能成为新目标的操作输入；保存布局不保存授权或运行权。
- [ ] 完成[专项spec](../specs/2026-12-05-commands-build-simulation-performance.md)的命令基础：同一注册表接输入框、命令面板与CLI，`/cancel`走控制通道。AP25.01/.02用中文路径、代码块、未知命令、IME composing和重复OperationId验证；另按§2.1以action/参数/版本查询具体按钮可用性，目录与帮助只显示总览，两窗口的迟到响应不串视图；P2再接MCP/skill/plugin命令。
- [ ] 实测Tauri打包WebView中工作台label/外部frame/远程导航/未知命令拒绝、单次文件对话框引用、命令schema拒绝、外链经用户确认、Markdown/HTML/SVG不执行、终端OSC/剪贴板零隐式动作；凭据不进入Renderer/事件。旧Electron contextIsolation/nodeIntegration结果仅作历史证据。
- [ ] 实现真实会话页：项目/会话导航、对话/工具、输入/取消/恢复、当前模型/提示词版本；双击不重复发送，导航不销毁运行。
- [ ] CLI JSON/退出码、Ctrl+C 取消和恢复；同 OperationId 从两端访问只有一条任务/回执，CLI 断开不误报结束。
- [ ] 实测 680/960/1280 逻辑像素、125%/150% DPI、深浅色、键盘、长文本/日志/滚动；实际指针点击与拖动截图。无效按钮不能作为交付。
- [ ] AP12.05–.09按阶段记录子场景：P1证明布局/状态/取消，构建/调试/波形/仿真/性能图形流程随相应服务交付后再验收；基础截图或模拟数据不能使整个AP12通过。
- [ ] 依UI规范商业交互品质条款完成共享组件状态/焦点/拖拽/输入/动效样本，用真实鼠标、键盘、IME与性能trace验证；输入丢失、遮挡、无效点击、焦点陷阱和错误对象操作属于发布阻断，不能推迟到最终换皮。

## Task 7：门禁、独立发行包与阶段记录

**Files:** build-platform/test-platform.ps1、根 scripts、tests/platform/package、ACCEPTANCE/IMPLEMENTATION。

- [ ] 固定根npm scripts：`platform:typecheck`检查所有自有TS package；`platform:test`构建后运行Node/契约/集成；`platform:test:desktop`串行实际Tauri/WebView2 package E2E，核正常/损坏runtime、隔离桥及sidecar lifecycle；构建脚本按依赖顺序构建，逐命令检查退出码。
- [ ] 生产包离开源码目录测试，global pi 不可见也能运行；manifest 校验 JS/Host/许可和依赖；测试钩子不得混入生产包。
- [ ] 按[工程生命周期](../specs/2026-12-05-agent-platform-project-lifecycle.md)在干净Windows标准账户、无开发运行时/模型/网络的条件启动，验独立Host运行时和首启诊断；缺编译器不能使整个桌面无法打开（AP13.07）。
- [ ] `test-platform.ps1` 使用独立 TEMP 根和 artifacts 输出，保留失败日志；以真实源码 runtime 的模型夹具回合验证接线，不仅导入模块。包用例显式绑定本次 PackageDirectory 和 package-manifest.json 最终原字节 SHA-256；不得猜 current-preview/最近包或测试时重建后换包。
- [ ] F03 的 tests/platform/gate-requirements.json 独立列 foundation 必需 suite/AP 子场景，由 F13 收口；foundation/full-product 只接受 Suite all，缺登记、缺断言、全 skip、必需项未执行或受阻均失败。每子场景记录 owner/evidencePhase，foundation 全部 pre-publication；S16 的 post-publication 仅允许 AP13.08/.10 必须公开 URL 的下载/手册路径，待验时 full-product 仍未通过。候选公开和同字节最终晋级按发行专项核对，不能把其他受阻项移到 post。development 的 all 仅汇总已登记范围，不能等同阶段完成；S16 才维护 full-product 全产品验收范围。报告记录 gateScope、requirements 摘要、必需与实际差异及源码/包摘要，不能按已发现测试倒推出完成清单。
- [ ] 跑新门禁及受影响旧门禁，记录完整运行/专项/重跑的区别，不重复已通过且未受影响的长测试。

```powershell
$platformRunId = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
$platformPackageDirectory = "artifacts/pi-platform-p1-$platformRunId/package"
powershell -NoProfile -File scripts/build-platform.ps1 -Phase product -OutputDirectory $platformPackageDirectory
if ($LASTEXITCODE -ne 0) { throw 'Platform package failed' }
$platformPackageManifestDigest = (Get-FileHash -LiteralPath (Join-Path $platformPackageDirectory 'package-manifest.json') -Algorithm SHA256 -ErrorAction Stop).Hash.ToLowerInvariant()
powershell -NoProfile -File scripts/test-platform.ps1 -Suite all -GateScope foundation -PackageDirectory $platformPackageDirectory -PackageManifestDigest $platformPackageManifestDigest -ArtifactDirectory artifacts/pi-platform-p1-$platformRunId/gate
if ($LASTEXITCODE -ne 0) { throw 'Platform foundation gate failed' }
```

以上为将创建的入口，目前不存在，不能把计划命令当已执行结果。package-manifest.json 不包含自身摘要，上述参数核对其最终原字节。foundation 通过只证明底座阶段，不能使 S16/full-product 通过。旧入口 `scripts/test.ps1` 继续用于旧 .NET/WPF 的对应回归；是否全量执行按实际改动和阶段收口决定并如实记录。

- [ ] 更新 P0/P1 实际结果与遗留项。模型直连、MCP、知识库、提示词、硬件与测量继续按各自任务和验收推进。

## 计划自审

第二轮新增契约必须同步P0/P1：Task2定义[公共契约§16](../specs/2026-12-05-agent-platform-contracts.md)的ContentRef/ContextSnapshot/EgressPolicy和[数据生命周期](../specs/2026-12-05-agent-platform-data-lifecycle.md)的OwnerDescriptor/备份/恢复/容量接口；Task3按每个模型回合冻结实际发送内容/工具配对与范围；Task4实现单后台owner和磁盘写满时优先取消。备份协调先具备一致性协议，完整恢复演练仍需各writer接入后的P6；不得以P1接口检查代替AP13.05全场景通过。

Pi 源码→Task1/3；契约与跨平台边界→Task2/4；取消/恢复→Task3/4；工程工具→Task5；UI/CLI→Task6；提示词/扩展/知识/测量接口→Task2/3，完整功能在后续阶段；发布证据→Task7。接口/样例为拟实现，尚未编译运行。
