# Agent 平台：统一命令、编译环境、仿真与性能优化子 Spec

日期：2026-12-05。状态：拟实现规格；本文件中的接口是产品契约草案，未编译、未运行，不代表对应工具已安装或已经验收。

适用主线见[总 spec](2026-12-05-embedded-agent-workbench-design.md)、[公共接口与恢复契约](2026-12-05-agent-platform-contracts.md)及[验收矩阵](../../AGENT-PLATFORM-ACCEPTANCE.md)。本文件细化 AP04.04–AP04.07、AP25.01–AP25.04、AP26.01–AP26.06、AP27.01–AP27.07；不替代既有工程、编辑器、真实调试/测量和任务验收要求。

## 1. 范围与实现顺序

交付四条可实际操作的流程：所有入口调用同一命令；工程绑定确定的编译/语言环境；无板时运行受支持的仿真模型；对有正确性基线的程序开展可复现的性能分析和改进。C/C++是首要语言；Rust、MicroPython拥有明确的适配能力和验收，不用一个通用终端按钮表示已支持所有语言。

六类 C/C++ 环境为 CMake/Ninja+GCC、ESP-IDF、PlatformIO、STM32CubeIDE、Keil MDK、IAR EWARM。每类都要有识别、配置、构建/清理、诊断、产物和失败恢复；实际可支持的版本、芯片、工程格式由适配器声明。商业工具需要用户合法安装和可用许可，不能把工具不存在写成测试通过，也不能擅自转换其工程。

实现顺序：公共身份/事件/操作日志 → CommandRegistry → EnvironmentProfile/BuildPlan → C/C++适配与LSP → SimulationService → 性能测量/比较 → 有门禁的优化循环。先用明确版本的 STM32 和 ESP32 工程完成闭环，再扩展能力矩阵；最终范围中的未实现项一直保留为未执行或受阻。

建议归属：命令 DTO 与 JSON Schema 位于 `packages/contracts/`，注册和调度位于 `packages/workspace-service/`；环境、编译和仿真领域代码位于 `packages/embedded-tools/`；语言服务位于 `packages/code-intelligence/`；测量数据复用 `packages/measurement-tools/`，Host持有实际进程。Renderer、CLI和Pi工具均消费服务，不各自拼接不同的构建/仿真命令。

所有调用复用公共 `CommandEnvelope`、`OperationReceipt`、`EventEnvelope`、授权、幂等、取消和 `snapshotAndCursor` 规则。本文的业务状态不增加第二套操作真相；例如 `timed-out` 是业务原因，只有权威进程已停止才能落确定终态，否则仍是 `interrupted`。CPU/内存沿用默认不限额和可选CPU限制，不因增加仿真或性能测量重新引入内存准入限制。

## 2. 统一命令系统

资源命令`device.resource`/`host.network`由E10按[资源专项§7](2026-12-05-agent-resource-access.md)注册，并复用本文的action-dependent/typed input/preview与OperationId规则。模型/命令行都不得通过任意socket、原始路径或文本发送绕过具体计划；Wi-Fi主机配置与目标板配置分属对应服务，未交付不注册空handler。

### 2.1 注册表与调用对象

```typescript
type CommandEffect = "query" | "workspace-write" | "process" | "hardware" | "configuration";
interface CommandDefinition {
  id: string;                  // namespaced，如 embedded.build
  version: string;
  kind: "action" | "prompt" | "skill";
  owner: { kind: "builtin" | "extension"; id: string; digest: string };
  title: string;
  description: string;
  help: CommandHelp;          // 品牌/帮助专项中的同版解释、例子和恢复说明
  aliases: string[];           // 如 build；精确匹配，不含斜杠
  surfaces: ("slash" | "palette" | "menu" | "cli" | "agent")[];
  inputSchema: { schemaId: string; digest: string };
  outputSchema: { schemaId: string; digest: string };
  argumentBindings: { flag: string; property: string; repeatable: boolean }[];
  contextRequirements: ("project" | "target" | "session" | "device")[];
  effect: CommandEffect | "action-dependent";
  permissionScopes: string[];
  cancellable: boolean;
  actionPolicies?: {          // action-dependent时必需；与判别schema同版冻结
    discriminator: "action";
    cases: Record<string, {
      effects: CommandEffect[];
      permissionScopes: string[];
      contextRequirements: ("project" | "target" | "session" | "device")[];
      cancellable: boolean;
    }>;
  };
  completionProviderId?: string;
}

interface CommandInvocation {
  invocationId: string;
  commandId: string;
  commandVersion: string;
  registryRevision: number;
  source: "slash" | "palette" | "menu" | "cli" | "agent";
  workspaceId: string;
  projectId?: string;
  targetId?: string;
  sessionId?: string;
  parameters: Record<string, unknown>;
  contextRevision: number;
  intentDigest: string;
}

type CommandDraftValue = null | boolean | number | string
  | CommandDraftValue[] | { [key: string]: CommandDraftValue };

interface CommandAvailabilityRequest {
  commandId: string;
  commandVersion: string;
  definitionDigest: string;
  action: string | null;       // action-dependent未选择时为null；单动作命令固定null
  parametersDraft: Record<string, CommandDraftValue>; // 不重复放顶层action
  context: QueryContext;
  query: {
    queryId: string;
    clientInstanceId: string;  // 当前窗口/CLI实例的关联标识，不是身份或授权
    viewId: string;            // 具体面板/表单实例；两个同类面板也不共用
    selectionRevision: number;
    inputRevision: number;    // action或参数草稿任一变化都递增
  };
}

interface CommandAvailability {
  commandId: string;
  commandVersion: string;
  definitionDigest: string;
  action: string | null;
  query: CommandAvailabilityRequest["query"];
  contextRevision: number;
  contextDigest: string;
  parametersDigest: string;
  registryRevision: number;
  permissionEpoch: number;    // 服务本次观察到的当前水位
  state: "available" | "needs-input" | "unavailable";
  reasonCode?: string;
  explanation?: string;
  issues: { path: string; code: string; message: string }[];
  remedies: { commandId: string; parameters: Record<string, CommandDraftValue> }[];
}

interface CommandOverview {
  commandId: string;
  commandVersion: string;
  definitionDigest: string;
  status: "registered" | "unavailable"; // 目录/帮助状态，不是某次动作可执行性
  actionNames: string[];
  reasonCode?: string;
  explanation?: string;
}
```

`id`使用小写ASCII命名空间与点分段，不从翻译后的标题反推。显示名称必须中文，参数字符串保留Unicode；`CommandHelp`各释义字段的中文强制项、合并的外层控制flag说明与缺中文即`InvalidCommandDefinition`拒绝注册的规则按品牌帮助规范§3执行，核心命令与扩展贡献同一标准，不因为来源是插件而放宽。Schema、别名和参数绑定随定义版本冻结，注册表快照有摘要。内置ID不可被插件覆盖；重复别名导致后注册贡献被拒绝并给出冲突列表，不能按安装顺序静默抢占。禁用/卸载插件后撤销其新调用能力；正在执行的操作按公共撤权规则处理。kind=prompt或skill只生成来源明确的上下文贡献/预览，不在内容展开时执行工具；后续action仍独立授权。prompt/skill内容不能把自身kind改成action。

memory.manage、extension.mcp、system.manage等含多种副作用的action命令使用effect=action-dependent；actionPolicies.cases与inputSchema允许的action逐项一致，缺项/多项拒绝注册。顶层权限/上下文仅供总览，实际校验、帮助、可用性和批准按服务验证后的action分支及冻结领域计划计算；query分支不要求其他分支的写入权限。分支effects及scope描述允许边界，实际资源只能经已验证参数/计划具体化，不得由客户端自报effect或JSON字段新增权限。query分支只许query效果，不能暗中连设备、采集、运行生成器或收费模型；写分支不能借inspect/list入口派发。configure内部固定phase也由领域schema/服务判别，不能以字符串反射任意方法。dispatcher与领域服务都核对同一分支和版本，批准只覆盖本次冻结的实际效果。

`availability`接收上面的严格请求，服务核对当前可见的精确命令版本/定义摘要，将独立`action`与`parametersDraft`组合后按同版inputSchema/actionPolicies校验。草稿只允许缺少必填输入，已提供值仍须满足字段类型/枚举/范围与已可判断的互斥；action-dependent未选action或缺必需输入返回`needs-input`及字段issues，不能猜默认action或标available。未知action、重复塞入顶层action、额外控制/权限字段、非法值或单动作命令携带action返回`unavailable`/InvalidInput；定义过期返回`unavailable`/PreviewStale，未知或不可见命令按既有UnknownCommand/读取权限规则处理，不泄露他人贡献。请求外壳未知字段、非法JSON或超限按公共InvalidInput拒绝；正文上限1MiB，数值有限，revision为非负安全整数且context.contextRevision必须等于query.selectionRevision，标识/数组/嵌套限制由同版schema固定，错误只返回路径和脱敏说明。非available结果必须有reasonCode与explanation；needs-input必须列缺失字段issues，available不得携带未解决issues。remedies仅是导航/待填输入建议，点击后仍解析当前定义并走原流程，不自动执行。

可用性仅查询注册元数据及当前已获授权的本地状态投影，不执行所选action、领域prepare/preview、内容封存、网络/收费模型、设备扫描/连接、进程或插件入口；不打开草稿内路径/URL，也不创建计划、批准、OperationId或资源claim。本地已知必需依赖缺失或相关投影未同步时标`unavailable`并给具名下一步；最终条件需要领域预览核对时，只要预览所需输入和本地前置齐全即可提示`available`进入原预览，不能因尚未生成计划永远禁用“预览”。`available`只提示本次输入可进入原validate/preview或只读提交，不是授权、资源预留或执行保证；最终提交按钮仍由原预览/批准与当前状态决定，新准入由原preview/execute及领域服务复验。服务不要求携带或信任旧availability结果，原操作status/cancel也不增加此查询前置。

响应完整回显query、command/version/definition/action与输入contextRevision。`parametersDigest`绑定原草稿和action（保留缺字段与null差别，不悄悄补默认值），`contextDigest`绑定请求中的完整QueryContext；均用公共规范编码且由服务计算，只有显示关联用途，不是intentDigest/requestDigest或权限证明。UI接收端只在窗口实例、viewId、queryId、selectionRevision、inputRevision、两项输入摘要及命令版本仍匹配时采用；同视图新查询即取代旧queryId，另一个窗口或同类面板不能靠相同数字revision接收它。观察到注册表/权限/资源版本变化立即使旧提示失效，重新查询，不沿旧available执行。无GUI调用者同样给实例/视图关联标识，不能把它当caller身份。

`snapshot/help`只提供`CommandOverview`及同版action声明/参数帮助，`registered`表示贡献可浏览，不表示其中每个动作可执行；未选动作的目录项可打开帮助或表单，但不能直接派发。选择具体动作/参数后才调用availability。补全项的enabled仅表示可接受该文本候选，不等于允许执行其命令；不能把查询分支的结果复用给写分支，或在前端重写权限判定凑齐两个按钮状态。

摘要分层与具体字段名单遵守公共契约§10.1：intentDigest描述冻结语义意图，不含批准ID；requestDigest绑定intentDigest与冻结authorizationBinding。命令贡献的定义/Schema摘要及真实资源版本属于该语义输入，invocationId、source、显示名称、客户端时间等审计/展示字段不进入摘要；registryRevision仅用于发现定义变化。重发原冻结请求时先核对调用者身份与结果读取授权再查询OperationJournal，复用原intentDigest/requestDigest及原始批准epoch，不用当前epoch/revision或当前命令解析结果重算既有请求；新准入与尚未dispatching的动作才校验当前权利。不能借读取旧回执恢复已撤销执行权。

同OperationId跨UI/CLI/Agent重发相同冻结提交返回原回执，入口分别追加来源审计，不重复执行；改变参数/资源/批准绑定返回OperationConflict。已执行请求恢复时没有可复用执行批准不等于可以另起请求，其原结果仍按结果读取授权可查询。实际摘要编码和授权先后由公共契约统一，命令注册表不维护第二套幂等规则。

以下是拟实现服务签名；`QueryContext`包含项目身份、调用者范围与当前权限epoch，`Cursor`沿用公共流游标：

```typescript
interface CommandRegistry {
  help(commandId: string, context: QueryContext): Promise<CommandHelpResult>;
  snapshot(context: QueryContext): Promise<RegistrySnapshot>;
  availability(request: CommandAvailabilityRequest): Promise<CommandAvailability>;
  parse(text: string, context: QueryContext): Promise<CommandInvocation>;
  complete(text: string, cursor: number, bufferRevision: number, context: QueryContext): Promise<CompletionResult>;
  validate(invocation: CommandInvocation): Promise<ValidationResult>;
  preview(invocation: CommandInvocation): Promise<CommandPreview>;
  execute(command: CommandEnvelope<{ invocation: CommandInvocation; approvalId?: string }>):
    Promise<OperationReceipt<CommandResult>>;
  status(operationId: string): Promise<OperationReceipt<CommandResult>>;
  cancel(operationId: string): Promise<OperationReceipt<CommandResult>>;
}
```

签名中的最小数据约定如下；实际类型与JSON Schema在contracts中一起落地，不能以unknown替代跨进程校验：

| 类型 | 必须字段/语义 |
|---|---|
| QueryContext | callerId、workspaceId、projectId/targetId/sessionId可选、contextRevision、permissionEpoch；contextRevision是调用视图的选择投影版本，UI映射同一selectionRevision，不是服务资源版本/许可epoch。服务独立核对调用者、真实对象和当前权限，不相信客户端自报scope |
| RegistrySnapshot | revision、digest、definitions[]、overviews: CommandOverview[]、generatedAt；只含调用者可见贡献及目录状态，不含插件秘密或冒充具体动作available的汇总布尔值 |
| CompletionResult | bufferRevision、cursor、replacementRange、items[{label,insertText,commandId,parameterName?,description,enabled,reason?}]、nextCursor?；迟到响应可识别 |
| ValidationResult | valid、normalizedInvocation?、issues[{code,path,message,range?}]；invalid不返回可执行冻结请求 |
| CommandPreview | previewId、intentDigest、definitionDigest、effectiveParameters、resources[]、permissionEpoch、authorizationRequirements[]、expiresAt?、digest；可带preparedInputRef及domainPlanRef，见第2.5节；批准绑定后的requestDigest按公共契约生成 |
| CommandResult | kind、summary、valueSchemaId、value、artifactIds[]、resourceRefs[]；value按对应command outputSchema验证，内容类结果含source/version/digest |
| SimulationValidation | valid、profileDigest、firmwareDigest、requiredCapabilities[]、issues[{code,capabilityId?,message}] |
| SimulationStartRequest | profileId、profileDigest、firmwareArtifactId、firmwareDigest、approvalId?；服务生成sessionId并写权威记录 |
| SimulationStimulus | SimulationControlTarget全部字段、endpointId、kind、timeDomain、scheduledTime?、payloadArtifactId或受限typed payload、digest |
| SimulationStimulusResult | stimulusDigest、stimulusSequence、stage(accepted/scheduled/dispatched/applied)、acceptedTime、appliedTime?、outcome、evidenceIds[]；接受/排期与实际应用区分 |
| SimulationSnapshot | artifactId、formatVersion、engineDigest、modelDigest、firmwareDigest、stateDigest、virtualTime、lineageSessionId、virtualGeneration、barrierReceiptId、admissionWatermark、clockStateDigest、lastAppliedStimulusSequence、pendingStimuliDigest、snapshotCoverage |
| SimulationRestoreRequest | snapshotArtifactId、snapshotDigest、profileId、profileDigest、approvalId?；恢复创建新session身份 |
| PerformancePlanValidation | valid、planDigest、missingCapabilities[]、mismatches[]、issues[]；列固定变量和实验变量是否合法 |
| PerformanceComparison | planDigest、baselineRunIds、candidateRunIds、status、metricResults[{metricId,baseline,candidate,delta,interval?,unit,status,reason}]、evidenceIds[] |

上表Simulation/Performance结构的完整字段和约束继续以对应章节为准；OperationReceipt和EventEnvelope不在这些对象中重新定义。

调用者不能向Host传任意 `handlerPath`、执行文件或shell正文。注册定义只引用已批准的服务处理器；插件自带代码遵守扩展信任模型。`CommandPreview`记录命令与Schema版本、规范化参数、实际目标/路径/环境/设备、权限epoch、已有授权覆盖情况、到期条件和摘要。批准覆盖冻结对象，当前任务已授权且范围不变时复用其授权依据，不能每次查询/补全弹窗。

### 2.2 斜杠语法、补全与入口一致性

v1语法为 `/alias [--flag value] [--boolean-flag]`；参数由Schema绑定，不接受未声明位置参数。单引号/双引号只用于保留带空格的一个字符串；引号内以相同引号重复两次表示字面引号，反斜杠始终为普通字符，避免破坏Windows路径。缺闭合引号、未知flag、禁止重复的flag、枚举/数值/路径错误返回行内定位，不执行部分参数。`--flag=value`是否接受由统一parser固定，v1接受并与空格形式等价。负数作为值按Schema解析，不能被误认成新flag。

只有消息开头第一个非空白字符为 `/` 且非代码块时进入命令模式。`//`开头转为普通文本的单个 `/`；编辑器选区、粘贴代码和Markdown代码块不自动执行。未知命令保留输入，展示候选，不退化成shell。`/build --profile "ESP32 S3 Debug"`可解析；`/build && erase`是非法尾随参数，不执行第二段。`$()`、反引号、管道和环境变量展开均无特殊语义，作为参数还需通过对应Schema。

UI补全只查询本地注册表与已授权的项目/模型/设备快照，不启动扫描、安装、模型请求或硬件连接。候选包含参数说明、实际target、可用/受阻原因；失焦、IME组合输入、列表选择、回车提交各自明确。补全请求带bufferRevision与光标位置，迟到结果不能覆盖新输入；候选最多100条、可分页、可取消，不输出凭据引用以外的秘密。执行前重新校验权限和资源，不能以补全时可用作为执行保证。

UI按钮、命令面板、CLI和Agent工具使用相同命令ID与参数Schema；slash文本只是一种解析入口。CLI子命令解析由同一绑定表生成，`--json`输出公共回执，状态/取消以OperationId定位。菜单启用条件不能只写在前端；服务独立拒绝不合法状态。无界面缺授权返回公共退出码3和可操作的preview引用，不无限等待看不见的弹窗。

### 2.3 v1内置命令覆盖

| 规范ID / 默认别名 | 最少参数和结果 | 条件/副作用 |
|---|---|---|
| `project.open` / `/open` | path → ProjectId与识别候选 | 显式选择工程，不执行其脚本 |
| `project.select-target` / `/target` | targetId → 当前目标revision | 不能切换正在运行操作的冻结目标 |
| `session.select-model` / `/model` | `--binding <id>`；`--session <id>`可选 → 新模型绑定预览/会话配置revision | 活动请求保持原binding；新请求核对模型能力/凭据/预算，不重放在途请求 |
| `session.mode` / `/mode` | `--action query\|apply`，显式session上下文；apply的SessionModeChangeRequest/Plan见§2.5 | query只读模式/能力；apply仅更新后续操作的模式绑定，不启动模型/工具/设备，不改在途回执 |
| `session.resume` / `/resume` | `--session <id>` → 原会话状态、可恢复检查与恢复回执 | 恢复前核对runtime/版本/权限/上下文，未知工具结果不重放 |
| `environment.inspect` / `/env` | profileId → 检测/版本/缺项 | 查询已有检测；探测工具进程需单独操作 |
| `dependency.manage` / 暂无斜杠别名 | 严格action分支：`inspect`、`prepare-install`、`prepare-import`、`prepare-switch`、`prepare-rollback`；写操作通过原`CommandPreview`→`command.execute`提交preview-id/digest | inspect只读；prepare只生成原DependencyPlan/EnvironmentProfile预览，不执行安装/切换；执行复用原批准、Journal、CAS及S12/E03 owner。拒绝路径/shell参数，未授权来源/未知版本不派发 |
| `firmware.inspect` / 暂无斜杠别名 | 公共契约§6.2的FirmwareInspectRequest → 原OperationReceipt/FirmwareInspectResult | query效果，沿原Artifact读取授权；只写受管报告/账本，不改工程或连接设备。完整结构化输入沿通用CLI/命令执行入口编码；不收路径/URL/内联固件，缺handler不可执行。预览/availability遵守本节零执行规则，实际分析单独提交 |
| `embedded.configure` / `/configure` | profileId、config → BuildPlan预览 | CMake/SDK配置可执行工程代码，按process授权 |
| `embedded.build` / `/build` | 单构建profileId、configuration、intent，或SystemBuildRequest结构化输入，二者互斥 → BuildResult/逐组件回执 | intent为incremental或rebuild；系统输入可引用已有集合或由配置应用回执预览生成，均冻结SystemBuildSet |
| `embedded.clean` / `/clean` | buildDirectoryId → 清理结果 | 仅清理适配器拥有且验证身份的生成目录 |
| `embedded.test` / `/test` | testProfileId、filter → 结构化测试结果 | 区分host、simulation、hardware测试 |
| `embedded.flash` / `/flash` | artifactId、deviceBindingId → 烧录回执 | 复用真实固件manifest、DeviceLease和批准 |
| `embedded.monitor` / `/monitor` | consoleProfileId → ConsoleSession | 真实串口与虚拟串口有明确来源 |
| `debug.start` / `/debug` | debugProfileId、artifactId → DebugSession | 目标类型决定物理lease或虚拟进程claim |
| `simulation.start` / `/sim`（显式别名`simulate`） | profileId、artifactId → SimulationSession | 不因profile缺失回退真实烧录 |
| `measurement.capture` / `/capture` | captureProfileId → CaptureArtifact | 实际仪器、通道与限时由预览说明 |
| `performance.plan` / `/perf` | profileId、candidateRef → PerformancePlan | 默认创建/检查计划，执行是独立操作 |
| `task.status` / `/status` | operationId或taskId → 权威状态 | 不从终端文字猜运行结果 |
| `task.cancel` / `/cancel` | operationId → 取消进度/终态 | requested/acknowledged/settled区分 |
| `extension.mcp` / `/mcp` | `--action list\|status\|connect\|disconnect\|prompt`；`--server <id>`、`--prompt <id>`、`--arguments <json>`按action条件必填 | connect/disconnect走实际服务与授权；prompt只展开来源可核对的上下文预览，不执行提示中的工具 |
| `extension.skill` / `/skill` | `--action list\|inspect\|load\|unload\|enable\|disable`；`--id --version --scope`按手册条件必填 | list/inspect只读；load/unload为会话选择配置，enable/disable为作用域配置，写动作走原preview/execute；不授予脚本执行权限 |
| `extension.plugin` / `/plugin` | `--action list\|inspect\|enable\|disable`；`--id <id>`、`--scope <scope>`按action条件必填 | enable/disable经扩展服务预览和权限epoch；安装/升级仍走独立包预览流程 |
| `memory.manage` / `/memory` | `--action list\|search\|inspect\|propose\|confirm\|revise\|retract\|share\|forget\|export\|import\|feedback`；`--id/--query/--scope/--collection/--plan/--digest`按action校验，结构化输入见第2.5节 | propose用MemoryProposal、feedback用MemoryFeedbackRequest；变更用MemoryChangePlan、导出用MemoryExportPlan；先核对范围/来源/版本，不把正文或秘密放argv |
| `system.manage` / `/system` | `--action inspect\|validate\|configure\|deploy\|diagnose\|test\|export`；结构化输入及configure/deploy/test/export的`--plan/--digest`见第2.5节 | 系统图/规则/既有证据只读；配置生成与应用、部署、测试及证据导出各自冻结副作用，实际服务由E18–E20交付 |
| `knowledge.manage` / `/knowledge` | `--action status\|check\|accept\|policy\|research`；status可带`--policy/--cursor/--limit`，其他action使用第2.5节结构化输入 | 有界本地状态、来源检查、候选接收、维护策略与免费资源研究；accept/research各引用自己的领域计划 |
| `engineering.choose` / `/choose` | `--action prepare\|evaluate\|record\|adopt`；均使用第2.5节结构化输入 | prepare/adopt仅生成预览；evaluate实际评测、record保存决定；不能把采用预览当已安装/已应用 |
| `project.files` / `/files` | `--action list\|inspect\|dependencies\|impact\|pack\|rules\|ownership`；list可带`--category/--cursor/--limit`，其余使用第2.5节结构化输入 | 本地分类/依赖/影响查询、上下文包和归属预览；只有rules可实际修改分类配置 |
| `model.manage` / `/models` | list/inspect/validate/effective/draft/test/publish/disable/rollback/bind-role。typed 输入见第 2.5 节 | Embit模型直连配置、分阶段探测，用量和默认绑定。disable停用整个source的新请求；配置写零网络 |
| `project.integrate` / `/integrate` | `--action list\|inspect\|scan\|candidates\|attach\|export\|import-manifest`；按四项目专项typed输入 | 注册现有项目引用、候选与受控元数据导出；不搬源目录，不自动执行工具或恢复旧授权 |
| `project.task` / `/project-task` | `--action inspect\|run`；HostTaskInspectRequest或HostTaskRequest输入 | 有界主机Python/Node/C测试与出版任务，真实入口/环境/输出冻结；不伪装MCU固件构建 |
| `command.help` / `/help` | commandId可选 → 帮助/能力/示例 | 显示本机实际注册版本 |

MCP、skills、插件、知识库、提示词、模型/代理配置的已有服务也通过同一注册机制暴露适合的命令；不要求所有配置写入都塞进一行复杂参数，可打开对应结构化表单并生成同一预览对象。`/skill`选择的是已安装且可信的具体版本，skill里的文本不能动态注册未经验证的Host命令。MCP prompt、skill和模型生成文本均作为有来源的内容贡献，不能仅因被选中获得执行权限、覆盖core别名、增加Host工具或绕过预览；若内容提出新工具调用，仍独立按当前授权执行。历史调用保留原定义/内容摘要，版本不存在时可查看记录，但不可把新版本套在原Approval上重放。

新平台内置入口和默认上下文不包括公益站签到、机场订阅/运营和泛AI教程中心；原项目内容/配置保留，不以范围收窄删除源文件。`learn`仅服务嵌入式与项目开发知识，已选择项目的受管测试/文档任务仍按其明确计划执行；普通资料中的命令不因可检索而注册。

flag/property的v1映射、每动作条件参数与CLI分发器见[命令手册](../../CHIPDECK-COMMANDS.md)§1–3。`CommandHelp`/`CommandHelpResult`按[品牌帮助规范](2026-12-05-chipdeck-brand-commands.md)落地，释义字段必须中文，缺失即拒绝注册；例子必须与同一inputSchema/argumentBindings纯解析验证。第2.5节的CLI上下文/输入/预览/提交控制参数由外层解析，先拒绝重名冲突，不暗塞业务inputSchema；与业务session等身份冲突拒绝。批准ID/preview摘要按公共幂等规则冻结，不允许客户端自行制造已批准状态。

### 2.4 状态与故障要求

调用阶段为 `parsed → validated → previewed → authorized → accepted → running → terminal`；只读命令可在验证后直接接受。任何提交前输入变化使旧预览失效。重复点击、CLI重连和Agent重试复用同OperationId的原回执；改变参数必须新建调用，不得修改旧回执。

`/cancel --operation <id>`、UI停止按钮和CLI cancel走后台服务的独立控制通道，不排入模型消息/待办队列，不等待模型下一轮或生成回复。它仍检查调用者是否有权停止该operation；控制通道也遵守有界队列和权威回执，拥塞时给明确失败与可重试状态查询，不能静默丢弃取消。

| 情况 | 结果/错误码 | 验证要求 |
|---|---|---|
| 重复别名或非法贡献 | `CommandRegistrationConflict`，原命令保留 | 两插件装载顺序不影响内置行为 |
| 不完整语法/参数/Schema版本 | `InvalidInput`或`ProtocolUnsupported` | 无处理器副作用，精确定位参数 |
| 补全后切换项目/目标 | `PreviewStale` | 不对新目标执行旧参数 |
| 定义升级、卸载、撤权 | `CommandUnavailable`或`PermissionDenied` | 已批准未dispatching的旧定义拒绝 |
| 进程/工具不在支持范围或依赖未就绪 | `CapabilityUnsupported`或`CapabilityUnavailable` | 显示实际缺项与修复入口 |
| 前端断开、取消未确认 | 查询原操作；必要时`interrupted` | 不新起一轮，不提前显示已停止 |

`CommandRegistrationConflict`等是公共错误包络中的扩展code，必须在contracts错误注册表正式加入后使用；不能用本地字符串替代协议错误。取消不抹除输入、预览、批准和已产生证据。

可用性查询的正反例纳入AP12.08、AP25.01/.02/.04，由原F04/F11契约与F12/S06交接验证，不新增服务或验收ID：

| 输入/时序 | 必须观察 |
|---|---|
| 同屏`session.mode/query`已有读权；`apply`被当前策略禁止或所选模式能力未实现 | 两个请求action及query身份各自明确；query可进入只读提交，apply独立给阻断原因，不以一个command级布尔值同时禁用/启用；仅待原预览/批准不等于策略禁止，不因此封死正常预览入口 |
| 未选action、已选但缺必填输入；随后补齐合法预览输入 | 先`needs-input`且不可派发，帮助/填写入口可达；补齐后可进入原预览，不要求先有计划才能点“预览”；查询期间领域prepare/preview/execute计数均0 |
| action不变，只把设备/profile/模式参数从A改B，A查询最后返回 | inputRevision与parametersDigest变化；A响应不能更新B按钮，服务的状态说明对应B实际草稿 |
| 两窗口或两个同类面板的局部selectionRevision/inputRevision碰巧相同 | clientInstanceId/viewId/queryId隔离；跨窗口投递、关窗重开后旧响应均不采用，正常视图分别更新 |
| 伪action、草稿重复action或夹带effect/权限字段；旧版/禁用插件查询 | 严格schema/版本/当前贡献核对拒绝，不调用插件或领域处理器；查询分支结果不能伪装写分支可用 |
| 帮助/目录/补全打开后尚未选择参数，或查询返回available后权限/资源变化 | 总览与可接受文本不显示已获执行权；执行仍经原预览/准入复验，缺权限无副作用，status/cancel不被旧提示阻断 |

### 2.5 CLI结构化输入、领域预览与冻结提交

规范入口为`embit command <commandId> <业务flags> <控制flags>`；便捷`agent run/status/cancel/resume`映射同一服务，不另建执行账本。外层保留`--workspace/--project/--worktree/--session/--task-run/--attempt`上下文、`--input-file`、`--preview`、`--preview-id/--preview-digest`、`--approval`、`--operation-id`、`--json/--detach`。worktree绑定当前授权工程中的真实工作树身份，不能猜当前目录/最近工作树或与冻结请求的project/source上下文冲突。查询/取消业务参数`--operation`是目标操作ID，`--operation-id`是本次调用自身幂等ID，二者不能混用。未知/重复非repeatable参数、业务与外层冲突均InvalidInput。预览/提交模式互斥和控制flag说明由同版共享CLI控制schema生成，与业务CommandHelp合并显示；parameterDescriptions仍只列业务inputSchema实际property，不再建平行注册表，不允许插件覆盖保留控制flag。

`--input-file <path>`由受控客户端输入适配器打开明确的本地普通文件，验证真实身份、访问范围、最大1MiB、UTF-8 JSON及当前命令输入schema；读中变动、联接点越界、凭据排除、JSON损坏或未知字段均拒绝。JSON只承载DTO/内容引用，不加载模块、不运行脚本、不解释环境变量或自动跟随其中的文件路径/URL；文件本身不进入服务业务路径。读失败只返回InvalidInput/PermissionDenied/SourceChanged与字段位置或脱敏诊断，不回显原文、JSON片段、凭据或不可见路径。

结构化文件外壳为`{schemaVersion:1, requestType, request}`，requestType由action固定为MemoryProposal、MemoryFeedbackRequest、MemoryChangeRequest或MemoryExportRequest等已登记类型。request采用对应运行时schema；仅在该schema明确允许的ContentRef位置可用`{kind:"inline-text",text,mimeType:"text/plain"}`输入源。纯解析/验证只检查结构；用户显式`--preview`后由既有ContentService将允许的文本封存为ContentRef并保留输入来源/hash，再形成服务DTO。不能把该文本解释为路径或上传指令；已给ContentRef须核对当前读取权与摘要。保留受控内容/预览缓存不等于执行业务动作，preview不得调用propose/recordFeedback/applyChange/export、收费模型或设备。实际文件内容与相同业务flag重复给值时仅允许规范化后完全一致，否则拒绝，不能后者覆盖前者。

memory动作固定如下：propose的requestType为MemoryProposal，预览仅冻结该DTO，执行才调用`MemoryService.propose`；feedback同样冻结MemoryFeedbackRequest，执行调用recordFeedback，不伪造propose/feedback的MemoryChangePlan。反馈固定原recallSnapshotId/digest；wrong-fact/wrong-context/not-useful须绑定该次记录id/version，missing-needed可无recordRef，actor/time由服务生成。核对原快照/版本读权及来源后只追加反馈，不自动改事实、权重、confirmation或权限；纠正仍另走revise/retract。confirm/revise/retract/share/forget/import的requestType为MemoryChangeRequest，其action必须与命令一致，预览调用previewChange得到MemoryChangePlan。export的requestType为MemoryExportRequest，预览调用previewExport得到MemoryExportPlan。后两类也可用同根已存在的`--plan <id> --digest <digest> --preview`重新建立外层预览，不读取新输入文件；input-file与plan/digest互斥，plan和digest成对。CLI缺结构化输入/计划时InvalidInput；GUI可打开表单收集同一DTO，不自动写入。

外层CommandPreview的`preparedInputRef {schemaId,artifactId,digest}`引用已封存DTO；`domainPlanRef? {kind:"MemoryChangePlan"|"MemoryExportPlan"|"SystemConfigurationPlan"|"SystemDeploymentPlan"|"SystemValidationPlan"|"SystemEvidenceExportPlan"|"KnowledgeAcceptancePlan"|"ResearchPlan"|"FileClassificationRulePlan"|"ModelConfigurationChangePlan"|"ModelProbePlan"|"BridgeActionPlan"|"ProjectIntegrationPlan"|"ProjectIntegrationExportPlan"|"HostTaskPlan"|"SessionModeChangePlan",id,digest,action,contextBindingDigest}`引用实际领域计划。服务核对command/action、计划类型、root/项目/scope/集合、来源与版本、当前权限；DTO及计划摘要共同进入intentDigest。执行用`--preview-id --preview-digest`解引用同一冻结预览，`--approval`仅在已有范围授权不足时必需。外层批准绑定完整意图，服务以相同OperationId/冻结授权调用实际领域处理器，不能外层/内层各消费一次批准或重复弹窗；当前撤权、计划CAS及删除水位仍独立复验。执行不再接受input-file或plan/digest替换内容；可重述command/action/上下文作一致性断言，任何不符返回PreviewStale/InvalidInput。改动作、类型、目标、版本或正文均须新预览/新操作。

F09的SessionService提供模式基础，F11贡献`session.mode /mode`，S10扩展完整能力；严格按[模式专项](2026-12-05-agent-modes.md)§5的同版DTO/服务。action=query仅接受外层显式session上下文，返回SessionModeSnapshot（含当前binding、session/mode revision、在途模式引用/队列与同水位cursor），拒绝input-file/plan/digest/preview/approval，不猜最近会话。action=apply使用`SessionModeChangeRequest`→previewModeChange→`SessionModeChangePlan`→外层CommandPreview，接受input-file+preview或同类plan/digest+preview且二者互斥；request.sessionId与外层上下文须相同，expectedSessionRevision/expectedModeRevision与definition/环境/限额引用都冻结。执行只preview-id/digest，调用applyModeChange，不再接输入/领域plan替换；外层/领域action均为apply。

actionPolicies中query为query、apply为configuration；模式apply无模型、工程写、进程或设备动作，不预留推理费用/发布模板。缺实际模式模板或adapter返回ModeUnavailable，自动策略缺有限AutoRunLimits、环境/目标冲突、input-file与plan重复或错kind/action分别拒绝；无自动降级/自动授予。切换只约束允许的新操作，旧未派发工具/队列按modeRevision拒绝或needs-review，已dispatch和已存在子TaskRun保持原绑定/回执；恢复原OperationId不重复更新revision或推理。ModeBindingStale等在F04登记；UI/CLI帮助说明模式、执行策略、环境与布局/ModelRole/PromptRole不同，`SessionInputEntry.mode`仍指queue/steer。补全候选只改变草稿，之后按同版schema显示参数冲突，不自动修正/切模式。

system.manage的requestType按[系统集成专项](2026-12-05-embedded-system-integration.md)§3.1/§11固定：inspect=SystemInspectRequest、validate=SystemGraphValidationRequest、diagnose=SystemDiagnosisRequest，三者读取已获授权的声明/图/封存证据，不接plan/digest，不隐式跑配置、连接SSH或调用模型，缺运行资料返回unknown。inspect输入必须含projectId/worktreeId/rootRevision/sourceRevision/sourceManifestRef/targetIds，外层命令的工程/工作树上下文须与输入一致；只有projectId不能猜最近工作树。configure=SystemConfigurationRequest→SystemConfigurationPlan，deploy=DeploymentRequest→SystemDeploymentPlan，test=SystemValidationRequest→SystemValidationPlan，export=SystemEvidenceExportRequest→SystemEvidenceExportPlan；这四者使用input-file+preview或已有plan/digest+preview生成外层预览，执行统一用preview-id/preview-digest。configure的generator-preview只授权staging生成；生成结果是新ID/摘要的change-preview，必须新建外层预览及操作后才可apply，不能一次批准覆盖未知Diff。export委托已有Artifact导出服务，以workspace-write冻结证据闭包、managed-artifact或受控workspace-path目的地、来源范围/覆盖前态及容量；workspace-path显式绑定目标projectId/worktreeId/rootRevision及relativePath，源图引用与目的树分别核对，不用源project或UI当前目录替换目标。重绑或前态变化使旧预览失效；不启动硬件/模型/网络，不接受任意外部URL。向外部服务发送另走已批准Egress操作。diagnose需要新证据时转显式test计划，模型分析另用既有上下文/外发流程。系统构建复用embedded.build与SystemBuildSet，状态/取消复用task.status/task.cancel，不猜额外system.*别名。deploy/test输入按系统专项provenance严格判别：source-built-system核原graph/BuildSet，application-artifact核原部署/来源/兼容性/应用清单与目标runtime引用，不接受混填或假graph；新精确schema沿公共§23协商，旧计划保留原字节。

embedded.build的系统集合分支使用requestType=SystemBuildRequest；request互斥地提供`{buildSetRef}`，或configurationPlanRef/configurationAppliedReceiptRef及executorRef/localEnvironmentRef/localEnvironmentBindings三选一。localEnvironmentRef为所有构建单元共用一个适用环境的简写，localEnvironmentBindings为buildId→environmentRef显式映射，ID来自成功配置应用回执公开的buildTargets目录；共享同一组件的不同domain或同target不同构建单元也可使用不同环境。映射须完整覆盖目录且与各子BuildPlan逐项一致。本地环境分支仅在preview按系统专项§6.1核验配置计划/应用回执及其新图/单元目录并调用resolveLocalExecutor，由原环境服务和认证Host生产local-host执行器不可变引用；不能把EnvironmentProfile直接当executorRef，也不隐式选择WSL/SSH。之后与直接executorRef分支一同调用freezeBuilds并封存归一后的FrozenSystemBuildRequest `{buildSetRef}`，让纯CLI可从配置应用回执继续本地或远端构建。`--input-file --preview`冻结同根同工程的SystemBuildSet及子BuildPlan，不与单构建profile/configuration/intent flags混用，不接受plan/digest快捷。执行仍引用外层preview-id/preview-digest，只用FrozenSystemBuildRequest委托SystemIntegrationService.runBuilds→原BuildService，不能重新生成集合或把子组件逐个当无归属的新操作。构建集合的id/依赖DAG、应用后配置回执、source/目标/executor摘要与所有必需产物按系统专项重验；集合变更生成新预览。P1/F11只提供路由与schema夹具，E18/E19落实实际贡献与多domain回执。

S18命令的精确DTO/服务映射以[知识维护与选型专项](2026-12-05-knowledge-maintenance-selection.md)§3.1/§10为准。knowledge.manage/status仅接受policyId/cursor/pageSize的`--policy/--cursor/--limit`映射，limit默认20且为1..100十进制整数；有界读取listRefreshRuns与授权摘要，拒绝input-file/plan/digest，不联网。check使用KnowledgeRefreshCheckRequest，preview仅冻结来源/下载范围，执行checkUpdates，trigger/dueWindowId由服务生成；policy使用KnowledgeRefreshPolicyRequest，创建无policyId且expectedRevision=0，修改绑定现id/revision，预览后执行configureRefreshPolicy；accept使用KnowledgeAcceptanceRequest→KnowledgeAcceptancePlan，也可已有同根plan/digest+preview。research使用ResearchRequest→prepareResearch的ResearchPlan→外层CommandPreview，prepare零网络，执行才调用KnowledgeService.research；可用同根ResearchPlan的plan/digest+preview复用。仅accept/research可接各自领域计划，类型/action不可互换。

research冻结必要的normalizedQueryRef、允许来源/具体目的地、精确版本、缓存范围和有界搜索/页数/字节/时限/模型预算；查询本身按新增Egress purpose=research核对，旧策略无该purpose拒绝，不能套chat或下载授权。状态查询不能触发研究；cache-only不得联网，public-online按每次重定向/实际流量重验，外部正文送模型仍另核chat/embedding等范围。默认上限及超时/部分证据按知识专项§10，实际副作用允许workspace-write/process并单独核对网络/模型/预算，不自动安装skill、接收知识或确认记忆。

engineering.choose的prepare/evaluate/record/adopt分别使用DecisionPrepareRequest、DecisionEvaluationRequest、DecisionRecordRequest、DecisionAdoptionRequest。prepare本地返回LibraryLanguageDecisionPlan，adopt返回DecisionAdoptionPlan及既有ChangeSet/DependencyPlan/ValidationPlan引用，两者仅`input-file+preview`、可存受控预览缓存；即使已有批准也拒绝execute或approval参数，不安装/改代码/启动评测。evaluate冻结原决定版本、fixture/方法/允许实验和预算后才调用evaluateDecision；record仅冻结DTO/证据并执行recordDecision保存决定，不虚构新的领域变更计划。check/policy/accept/evaluate/record执行统一preview-id/preview-digest，不能夹带新输入或plan替换。

这两命令actionPolicies与schema逐项对齐：status/prepare/adopt为query（后两者仅preview），policy为configuration，accept/record为workspace-write，check/research为workspace-write/process，evaluate允许workspace-write/process/hardware但实际资源/权限从冻结计划计算；网络/模型另走现有下载与Egress/预算判定，不新造network effect。help/补全/纯解析零下载/模型/处理器副作用；已授权范围复用，撤权和版本变化照常拒绝新派发。S18需验证零网络status、check/research预览零下载、accept/research错类型计划拒绝、adopt执行拒绝，以及同一CLI冻结提交恢复不重复评测或研究。

E21贡献project.files，详细字段以[文件依赖分类专项](2026-12-05-file-dependency-context.md)§3/§7为准。list仅`--category/--cursor/--limit`映射category/cursor/pageSize，category为source/config/generated/vendor/test/docs/asset/evidence/secret/unknown，limit默认100、范围1..500，仅列当前授权分类快照，拒绝input-file。inspect/dependencies/impact分别使用FileInspectionRequest、FileDependencyQuery、FileImpactRequest输入，绑定graphRef的id/digest和当前root/project/worktree；为本地只读请求，无需preview，不执行脚本/模型。dependencies的direction为dependencies/dependents，kinds为include/import/build/generates/configures/links/runtime/data/ref，depth为0..8；impact的maxDepth同界，两者pageSize为1..500并用cursor分页。

project.files/pack使用ContextPackRequest，ownership使用OwnershipRequest，均为input-file+preview-only，分别返回FileContextPack/OwnershipManifest；条目/字节/token/深度及当前分配revision按专项验证，清单不授予写入/委派权限，execute和approval拒绝。ownership的proposedCreatePaths可选项必须提供path/parentPhysicalIdentityRef/expectedAbsent:true，经父目录身份/目标不存在核对后才列为新建候选；不能借预览实际建文件。rules使用FileClassificationRuleRequest{expectedRevision,rules,moduleBoundaryRules}→previewClassificationRules的FileClassificationRulePlan→外层CommandPreview，执行configureClassificationRules按CAS修改配置；不安装或修改工程源码。所有files动作不接受plan/digest快捷覆盖，rules执行只接preview-id/preview-digest；actionPolicies中rules为configuration，其余为query（pack/ownership仅preview），某动作不可用不阻塞其他授权查询。help覆盖分页边界、错图/错工作树、截断与unknown，不将依赖推测当完整图。

S01/S04贡献model.manage /models，按[模型配置专项](2026-12-05-model-configuration.md)§4同版actionPolicies/schema执行。list只接受cursor/limit（默认50，1..200），inspect只接受id/revision（省略revision为当前发布版）；不接input-file/plan。validate使用ModelConfigurationDraftRequest，effective使用ModelSelectionRequest，两者本地query、不要求preview。draft/publish/disable/rollback/bind-role使用对应action严格判别的ModelConfigurationChangeRequest→ModelConfigurationChangePlan，test使用ModelProbeRequest→ModelProbePlan，均input-file+preview或正确type/action的plan/digest+preview，执行只用preview-id/digest。外层draft规范化到领域save-draft的固定映射，同版help/schema记录；其他action原样对应，不允许客户端另填动作覆盖。配置写（含disable）为configuration，test允许process/workspace-write且实际模型/网络另核范围；两计划kind及各action分支不能互换。test分阶段/限额，不由保存或帮助暗发请求；真实模型授权、能力、预算和凭据由原服务检查，已发请求不随发布/回滚切换重放。

disable请求仅含action/sourceId/expectedLifecycleRevision，不含配置类分支的expectedRevision或configurationRef；预览冻结原来源subject/生命周期、before/after、全部受影响配置/角色引用及权限范围，执行调用ModelConfigurationService.disable并返回`OperationReceipt<SourceAdmissionState>`。原owner CAS/Journal与最终dispatch准入同域排序，停用覆盖该source全部旧引用的普通新请求，保留凭据/配置/原回执及在途事实；同OperationId重入只读原回执。生命周期或受影响集合变化需重预览，无权停用整个共享来源则拒绝，不能降为只停某一个配置。恢复仅走明确重新启用且证据/当前授权满足的publish预览；draft/rollback/bind-role/test不启用来源。disabled后的受控test仍按模型§7/§9.2的原用途/范围与当前授权执行，不先开放生产准入，也不重放原unknown试验。UI/CLI须覆盖共享来源停用、错分支/旧预览/权限不足零写入、同ID不再推进revision及受控复验→显式publish链路。

原 v1 的 BridgeActionPlan 仅保留供历史记录解码。模型反代、来源桥、监听与外部客户端动作已退出，命令注册表的模型写操作使用 ModelConfigurationChangePlan 或 ModelProbePlan。

memory的scope枚举为working/session/project/user/shared-collection。list/search省略scope仅在已指定当前project时默认project；working需要已鉴权taskRun/attempt，session需要sessionId，project需要projectId及服务解析的lineage，user由当前root/principal绑定，shared-collection必须`--collection <id>`。collection只在shared-collection接受，不借缺省选最近集合；新根/项目身份不可推断。写入scope以结构化请求/领域计划为准，CLI选择器若同时提供必须相同；字符串本身不产生权限。inspect的`--id`由服务在已授权范围解析到一个当前MemoryVersionRef；历史版本/复杂查询可用已登记结构化查询DTO，不能把另一个origin的同名ID静默替换。

CLI首次实际发送执行前确定UUID `--operation-id`（省略则生成），将原CommandEnvelope封存为受控submission Artifact，再将`envelopeRef {artifactId,digest}`、intentDigest、authorizationBinding、requestDigest、definitionDigest、preview/领域引用及ContentRef原子flush到`%LOCALAPPDATA%\Embit\ClientSubmissions\<rootIdentityDigest>\<operationId>.json`。该文件只供当前用户客户端恢复，记录schemaVersion/rootId/restoreGeneration/principal绑定及内容hash，不含secret正文/完整环境/原输入正文；带正文的原envelope按内容库权限保护。每个文件单写者/排他创建，不能覆盖同ID不同摘要；Artifact和本地文件未全部成功持久则不发送执行。CLI在首次执行请求前向stderr给脱敏OperationId/恢复位置，stdout继续保持JSON协议。它不是执行状态真相，终态始终查服务Journal。

带已有operation-id再次运行时，先查本地冻结提交再做当前身份/结果读取授权和服务状态查询，禁止先读input-file、重新parse当前定义、prepare上下文或替换批准。正常恢复形式为`embit command <原commandId> --operation-id <id> --json`；不再接受新业务参数/输入/批准来覆盖。未传workspace时仅从唯一匹配且获授权的冻结文件解析根绑定，存在多条或用户给出冲突上下文则拒绝，不猜最近根。服务已有记录按原摘要返回回执；只在原记录明确未准入且当前执行校验仍通过时提交同一冻结请求，未知结果绝不新建ID重放。若用户指定ID但本地文件不存在，先只读查明确选择的根服务：已有记录仅返回可读状态并提示缺恢复材料，不能重建请求；缺根或查询不可达则受阻，不能猜未发送。服务明确无记录、且本次具有完整新预览/授权时才允许首次创建该ID。文件损坏、身份不符或Artifact缺失保留原文件并拒绝恢复；不能用当前输入重算成“同一次”提交。查询本身不需读取旧secret，凭据刷新仍沿公共binding/secretVersion规则。

F11证明：accepted响应丢失后CLI退出/重启，以原ID/冻结文件查询不会增加模型或副作用次数；修改输入文件、权限epoch、模型配置或命令版本不会改旧digest；相同ID新参数拒绝，另一根/身份不能读取正文。S17再证明MemoryProposal→候选、MemoryChangePlan→确认/纠错、MemoryExportPlan→导出、MemoryFeedbackRequest→绑定旧快照的反馈全链；wrong-action/type/plan替换、缺collection、旧删除水位、反馈错版本和输入读失败均零未授权写入/外发。对应AP02.05、AP22.01、AP22.02、AP25.01、AP28.10。

E22命令贡献的权威字段见[四项目专项§3–6](2026-12-05-local-project-integration.md)。`project.integrate`的list仅cursor/limit（默认50，1..200），inspect/candidates仅inventory-id/digest；scan/import-manifest分别用LocalProjectInventoryRequest/ProjectIntegrationManifestRequest，是有界query，不启动源脚本。attach以ProjectIntegrationRequest生成ProjectIntegrationPlan（configuration），export以ProjectIntegrationExportRequest生成ProjectIntegrationExportPlan（workspace-write）；二者input-file+preview或同type/action的plan/digest+preview，执行只用preview-id/preview-digest。导出不包含原工程正文/秘密/执行授权；import-manifest只解析元数据，明确重绑定readScope/路径后重新scan/attach，不直接恢复旧工程身份或权限。

`project.task`的inspect使用HostTaskInspectRequest，查询已登记profile/plan/operation，不探测工具或执行脚本；run使用HostTaskRequest→BuildService.hostTasks.previewHostTask→HostTaskPlan→CommandPreview，effect为process/workspace-write，网络/来源/输出范围按实际计划独立核对。run支持input-file+preview或已存HostTaskPlan的plan/digest+preview，提交只preview-id/preview-digest；未知结果沿原OperationId查账本，状态/取消用task.status/task.cancel。输出与网络受有界profile约束，不把用户任意shell字符串当adapter。

### 2.6 CLI产品形态、首次使用与终端合同

2026-12-07用户要求CLI按可供他人开箱即用的开源Agent产品交付。CLI是独立可使用的终端客户端，与桌面共用workspace-service、Pi派生runtime和Host；启动CLI不要求先运行桌面窗口或WebView。源码开发入口不能代替发行入口，完整产品不能靠用户安装全局Pi、Node、Rust或.NET SDK才能运行。包内入口、固定运行时与发布流程按[发行专项§5.1](2026-12-05-github-distribution.md#51-开源agent式仓库与源码到发行的交付链)落实。此节补产品合同，不将正在开发的CLI声明为已交付。

**三种使用方式：**

| 方式 | 入口与行为 | 输出与权限 |
|---|---|---|
| 交互终端 | 裸`embit`在输入/输出均为TTY时进入终端首页；首次显示配置/打开工程/继续会话/帮助，已配置时明确展示当前所选根和工程。`embit agent run`在TTY且未提供输入源时进入该会话的多轮输入 | 支持中文、多行草稿、流式回答、工具预览/逐项授权、问题答复、取消和退出返回；复用原PromptSubmission/Question/ChangeSet与批准服务，不把交互批准伪装成普通消息。Enter发送、Shift+Enter换行；宿主不支持组合键时提供可见的多行编辑及显式发送替代，不靠不可见快捷键。IME组合阶段不发送 |
| 单次调用 | `embit agent run`显式提供stdin文本或`--input-file`；默认跟随至终态，`--detach`仅在持久accepted后返回 | 创建/继续会话和新请求均显示实际sessionId/operationId；新会话需显式workspace/project，恢复只用原提交。忙会话保留输入并报ResourceBusy；S10能力交付前不隐式queue/steer |
| 无TTY脚本 | 必需参数、输入与有效授权齐全才能提交；裸`embit`输出纯文本用法并退出2，绝不等待隐藏提问/弹窗 | `--json`采用下述单文档协议；缺授权退出3，缺依赖退出4，不提供通用`--yes`绕过预览/设备核对。人工审批可以在另一获权入口完成后按原预览恢复 |

TTY与JSON分开选择：`--json`禁止交互提示，不向stdout写ANSI、spinner、banner或回答片段；即使有TTY也按显式输入/授权规则处理。`agent run`的文本文件/stdin是UTF-8提示文本，最多1MiB，接受并去除开头一个UTF-8 BOM，非法UTF-8、NUL、空白输入、双输入源或超限退出2且零模型请求；附件/复杂prompt按公共§16的typed ContentRef接口另行准备，不将文本中的路径/URL自动读取。通用`command --input-file`仍为§2.5的typed JSON，不因便捷入口而改格式。无TTY读stdin到EOF；TTY多行编辑的发送是显式提交，EOF/退出只离开输入，不提交半条草稿或取消后台。Windows PowerShell 5.1管道编码可能不同，同版帮助给出UTF-8文件输入做法，不能把乱码传给模型后算成功。

**首次使用必须闭环：**

1. `--help`、`help --command <id>`、`--version`及`--version --json`离线可用，不初始化数据根、不请求模型、不弹UAC。`doctor`默认只读，列包/协议/runtime/authority/凭据引用与可选工具的就绪状态，给具体下一步；修复另需原受控流程，不在诊断时下载或提权。
2. `embit setup`为终端首配向导，复用RootOwner、Host凭据、模型配置与批准服务，不建立第二配置库。显示数据位置、模型协议/endpoint/model和预算；已有配置先查询并提供保留/修改预览，不重置或导入全局Pi凭据。数据根选择使用共享外层`--data-root <path>`，缺省使用产品默认根；显式路径仍经物理身份/权限检查，多根恢复须匹配原root。选择默认路径不是恢复最近工程/扩大读权。此flag与setup及下述便捷命令由F11同版控制schema登记，不能暗加到已发布strict v1。
3. TTY密钥采用隐藏输入；无TTY使用`setup --input-file <首配JSON>`，文件只含非秘密配置和已有CredentialRef，需新密钥时显式`--credential-stdin`从独占stdin读取一个UTF-8秘密（上限64KiB，仅移除末尾一次CRLF/LF），与交互/提示输入互斥。拒绝argv、普通JSON、模型上下文和诊断中的秘密；读取失败零保存，保存成功只返回Host生成的引用。凭据保存与后续模型配置是不同原操作，配置失败不反复创建秘密；中断只查原回执，不擅自删除已保存凭据。安全输入能力由S02交付；F11未收到handler时显示未就绪，不用文件明文存储兜底。
4. 向导用现有model.manage的draft→configurationRef→显式选择探测阶段→publish→绑定默认/角色流程；不要求用户手写内部DTO、UUID或digest。联网测试前展示目的地、发送范围与预算，保存草稿零联网；无账号/断网时能保留草稿、读帮助和检查本地工程，不能把未测模型标为可用。非交互首配按同一控制schema生成输入模板/字段帮助，副作用仍先预览，只有匹配preview-id/digest/当前授权才执行，不借setup一次确认授权未来所有模型/工具。
5. 提供`embit project list`和`embit agent sessions`的授权内分页发现入口，分别复用ProjectService/SessionService；`project inspect --path`返回画像及是否已登记，不能将inspect偷偷变为注册。首次注册走现有project.open预览/执行，回执公开workspaceId/projectId；会话创建由agent run调用原SessionService，返回sessionId。`setup`和终端首页须给出实际回执ID对应的下一条命令/可选列表，不能让用户从日志猜ID。无GUI必须能依次完成模型首配→工程登记→会话创建→首轮回答/工具批准→查看证据→取消/恢复。

以上便捷入口只转换成已有服务请求/命令ID，不再创建注册表、权限或Journal。首配输入模板与CLI控制schema由F11 owning contracts发布精确版本，凭据/模型handler由S02/S01/S04、会话交互由F07/F09/F11、后续队列由S10负责；新跨进程字段沿公共§23协商发布，不改旧严格schema/历史摘要。F11验基础与夹具，完整首配依赖实际S02/S04，S16按最终包收口；不得反向把真实模型首配变成F13前置。

**输出、等待和恢复：**

- `--json`每次调用stdout只输出一个UTF-8、无BOM的JSON文档并以换行结束。成功为相应严格OperationReceipt/查询结果，失败为同版控制schema的脱敏错误结果；协议包版本、operationId、状态和稳定error.code可机读，字段按各自schema说明，不伪造OperationId。普通查询及accepted/running回执的退出0仅说明此次查询/接受成功，跟随运行只有权威succeeded才报任务成功；失败1、输入2、授权3、依赖4、未知/中断5、确认取消130沿公共§2.2，不另定义第二退出码表。
- 人读模式在stderr展示流式回答/工具进度及恢复ID，终态stdout给可保存摘要/证据引用；机器模式不向stdout混发EventEnvelope。现有公共§2.2“回执/事件”在业务CLI的`--json`落为单回执模式；事件订阅沿F07内部snapshot/cursor恢复。未来若公开JSON事件流，必须另选显式格式、定义版本/framing并走§23，不将多行事件悄悄塞进现有`--json`。
- 同版控制schema增加`--wait-timeout <秒>`，仅控制单次已提交请求的客户端跟随等待（正整数1..86400，默认300；不适用于detach/只读瞬时查询，交互首页/编辑草稿的空闲不计时）。到期先查询原操作：已终态按原结果，否则保留operationId退出5并说明仍可能运行，不发cancel、不重发prompt/工具。状态查询、Ctrl+C独立取消及二次Ctrl+C离开客户端均有可见说明；只有权威cancelled退出130，未确认仍退出5。终端退出/关闭窗口、stdout管道断开不是取消或回滚；写流失败不循环重试/生成新请求，保存既有恢复引用后退出5，已观察终态仍以其权威状态供后续查询。
- 用户能用另一个终端/GUI查询相同operationId及会话，从原cursor补快照；原批准过期/撤权或未知副作用不自动重放。输出大日志/回答/附件有界，完整结果进入ArtifactStore并返回可达引用和截断说明，不靠CLI无限缓存。精确输入上限、超时/终端降级和错误恢复必须进同版中文help及离线手册。

## 3. 编译环境与语言适配

下列EnvironmentProfile/BuildPlan用于已声明的MCU、FPGA/CPLD和PLC目标构建，领域以严格判别联合区分。Python分析、Node检查、宿主C用例和HTML/PDF/EPUB出版走[四项目专项§4.1](2026-12-05-local-project-integration.md)的HostTaskProfile/HostTaskPlan；它们是同一BuildService/Host的受管分支，不用假芯片target塞进此处枚举，不另起执行账本。E15的产品Host基准直接消费F13已验证产品包及固定runner，按§5.2的host-workload分支运行，不等待E22主机工程任务或借用固件BuildPlan。

### 3.1 EnvironmentProfile与能力

```typescript
interface ToolIdentity {
  id: string;
  executable: string;          // Host验证过的绝对路径，UI仅接收脱敏显示
  version: string;
  digest: string;
  hostPlatform: string;
}
interface EnvironmentProfileBase {
  id: string;
  revision: number;
  name: string;
  adapterId: string;
  adapterVersion: string;
  targetIdentityRef: ImmutableReference;
  boardIdentityRef?: ImmutableReference;
  catalogSnapshotRefs: ImmutableReference[];
  architecture: string;
  abi?: string;
  tools: ToolIdentity[];
  sdkRoots: { name: string; path: string; version: string; digest: string }[];
  environment: { allowlisted: Record<string, string>; credentialRefs: string[] };
  pathEntries: string[];
  projectFormat: { kind: string; version?: string };
  dependencyLocks: { path: string; digest: string }[];
  license: { required: boolean; status: "not-required" | "available" | "unknown" | "unavailable" };
  probeEvidenceId?: string;
}
interface EnvironmentCapabilitiesBase {
  configure: boolean;
  build: boolean;
  clean: boolean;
  test: ("host" | "simulation" | "hardware")[];
  compileDatabase: "native" | "verified-extraction" | "unavailable";
  lsp: { server?: string; supported: string[]; limitations: string[] };
  debug: { symbols: string[]; adapterIds: string[]; limitations: string[] };
  measuredVersions: string[];
  limitations: string[];
}
type EnvironmentProfile = EnvironmentProfileBase & (
  | { domain: "mcu"; language: "c-cpp" | "rust" | "micropython";
      capabilities: EnvironmentCapabilitiesBase & { domain: "mcu";
        artifactFormats: ("elf" | "bin" | "hex" | "map" | "mpy" | "python-source")[] } }
  | { domain: "fpga"; languages: ("verilog" | "systemverilog" | "vhdl")[];
      dialectRefs: ImmutableReference[];
      capabilities: EnvironmentCapabilitiesBase & { domain: "fpga";
        artifactFormats: ("netlist" | "bitstream" | "timing-report" | "resource-report" | "cdc-report" | "probe-map")[] } }
  | { domain: "plc"; languages: ("st" | "ld" | "fbd" | "sfc")[];
      dialectRefs: ImmutableReference[];
      capabilities: EnvironmentCapabilitiesBase & { domain: "plc";
        artifactFormats: ("vendor-program" | "symbol-map" | "io-map" | "compile-report")[] } }
);
type EnvironmentCapabilities = EnvironmentProfile["capabilities"];
```

E03原owner先发布新的精确EnvironmentProfile/EnvironmentCapabilities合同及跨域拒绝样本，E23/E24通过该交接接入原BuildService；不反向等待领域adapter已实现才发布结构。domain与capabilities.domain必须一致，FPGA/PLC的languages非空且去重，dialectRefs逐语言覆盖实际工具支持的方言/版本。FPGA的domain同时服务FPGA/CPLD，但精确器件身份仍区分两者；PLC厂商中间产物的具体格式/版本固定在ArtifactManifest，不把vendor-program视为任意二进制。MCU既有六类adapter ID和旧严格Schema/测试原字节保留，新领域不修改旧枚举；新消费者显式协商新合同，不识别领域时返回unsupported。跨域语言/产物、缺方言和与BuildPlan目标域不一致均在创建进程前拒绝。

可执行文件探测是受管短进程，以结构化参数读取版本/能力；不是搜索任意目录后直接运行同名文件。解析工程元数据默认为只读，任何执行配置脚本、构建钩子或依赖获取需进入工具操作。环境在每次任务中冻结，子进程用单独环境块，不修改全局PATH或永久改变用户SDK选择。秘密经CredentialRef按需注入，不进入profile正文、参数、诊断包或环境全文日志。

探测结果区分 `missing / detected / validated / incompatible / license-unavailable / unknown`。发现可执行文件不等于已验证构建成功；版本探测失败不能把版本填零。profile保存采用expectedRevision；工程目标、编译器、SDK、许可状态变化后重新预检。许可探测尽量只读；实际构建仍可能因许可证占用失败，应保留厂商诊断并脱敏。

大型SDK、工具链、驱动、商业编译器不默认随发行包重分发。安装/下载是独立DependencyPlan，列源、版本、摘要、位置、许可、网络与磁盘要求，用户已有授权涵盖时执行；普通build不得隐式运行平台包管理器完成未知下载。固定离线缓存可用时仍校验摘要，不取同名最新版代替锁版本。

### 3.1.1 工具链集成与升级回退

沿现有DependencyPlan、EnvironmentProfile、BuildPlan与OperationJournal执行，不另建ToolchainUpdatePlan或独立版本状态库。应用内提供同一依赖/环境服务的检查、预览、安装/导入、版本选择、升级和回退入口；CLI使用上表`dependency.manage`同版CommandRegistry及严格action schema。`inspect`为query，准备/执行分支按原actionPolicies声明configuration或process effect；准备动作只返回可审阅计划，实际副作用仅由原`command.execute`提交精确preview-id/digest并复验授权、容量、来源与expectedRevision，未注册handler的动作不可派发。不提供裸shell或目标路径安装入口。S12维护来源与受管包，E03维护工程环境绑定，E04–E06及对应领域adapter提供验证方法，S16记录随发行包附带与按需安装清单及离线帮助。

1. **先分清安装归属。** 受管工具版本安装在独立、具名、不可原位覆盖的目录，路径/文件manifest/hash随DependencyPlan冻结；外部用户安装只检测、引用并给厂商升级入口，不擅自覆盖或卸载。共享系统驱动、商业安装器不能并排时必须显式列影响范围并沿厂商/管理员流程，不把并排安装视为所有组件都支持。
2. **预览影响与来源。** 更新计划显示来源认证、精确旧/新版本及摘要、许可证/再分发限制、下载/磁盘量、目标平台/ABI、受影响工程profile及当前占用。离线导入校验同一来源/摘要，缺网络或许可保持原环境；检查或普通build不隐式安装。与应用/runtime协议不兼容时不可激活，不用latest替换工程pin。
3. **先暂存后验证。** 下载→校验→隔离安装/导入→探测→隔离回归；记录原OperationId和各阶段权威回执。源/签名/摘要不符、缺文件/磁盘满、取消或崩溃时保留旧可用版本，未完成候选不进入可选已验证状态，重启先查原记录。可执行文件探测与安装脚本按原受管执行边界，不把读取元数据算实际构建验证。
4. **工程显式切换。** 新版本可用不改变已有工程pin。切换以旧EnvironmentProfile的expectedRevision为CAS前提，生成新profile revision和后续BuildPlan；已批准未派发的旧计划按既有失效规则拒绝，已派发任务保留原版本/环境到权威收尾，不能替换其执行文件。旧profile、源码、依赖锁、构建缓存与产物来源保留，缓存按新环境摘要隔离；不能把旧ELF当新工具的成功构建。
5. **回退与清理分开。** 健康或工程回归失败时候选保持失败/待验证，原绑定不变；已显式切换后的回退需复核当前profile revision，生成新revision引用精确旧包，不覆写回退前的新记录或用户代码。旧包缺失只能显示不可回退并按新DependencyPlan恢复固定来源；有工程pin、活动/unknown任务或保留证据依赖的版本禁止删除，清理只针对受管且无引用的清单。
6. **效果单独评测。** E15/E16比较固定输入的旧/新工具链构建与运行指标，功能/ABI/接口及任务要求先通过；升级、可构建、性能改善分别呈现。变更因素/缓存条件不一致或缺实机数据时报告不可比/证据不足，不把编译更快或体积更小推成板上更快。

验收归原AP04.04/.05/.06、AP20.04及AP27：S12覆盖并排安装、离线导入、坏摘要/中断恢复与旧版本保全；E03覆盖两个工程各自pin不同版本、活动任务旧版本不变、CAS冲突、回退及引用阻止删除；真实工具流程按本机环境执行，受管测试程序只计失败注入夹具。S12和E03分别交接可用接口，不要求通用依赖下载等待全部编译器或硬件。

### 3.2 六类C/C++后端的最低支持矩阵

| adapterId / 工程来源 | 配置与构建 | 代码分析与产物 | 明确边界 |
|---|---|---|---|
| `cmake-ninja-gcc` / CMakeLists、Presets、toolchain文件 | 固定CMake/Ninja/GCC与配置；独立build目录；可扩展GNU Make生成器但不冒充另一类适配器 | 使用真实compile_commands；ELF/BIN/HEX/map由生成配置说明 | 不猜CPU/FPU/ABI/linker script，不直接覆盖用户Presets |
| `esp-idf` / CMake、sdkconfig、target与依赖锁 | 固定IDF/Python/toolchain环境；读取实际项目target；配置/构建/清理 | 读取生成的flash元数据/分区表与全部映像；compile_commands绑定target | 不把单app.bin当完整flash image，不自动set-target清配置；SDK组件下载单列 |
| `platformio` / platformio.ini及选定env | 明确环境名/platform/framework版本；每env独立状态 | 读取实际构建输出与板配置；语言数据库生成能力按固定Core版本验证 | 不因上游processor支持autoinstall就隐式安装；上传是独立硬件操作 |
| `stm32cubeide` / .project、.cproject等固定工程格式 | 使用用户安装版本已验证的headless入口；配置名/工具链/工作区明确 | 厂商构建日志、ELF/map及可验证编译参数提取 | 不要求把工程改成CMake才算导入；CubeMX重新生成是独立、可覆盖源码的操作 |
| `keil-mdk` / .uvprojx、目标配置 | 固定MDK与实际Arm编译器版本、target、pack与许可证 | 保留厂商诊断和产物格式；clangd转换只在验证的ABI/宏/头文件范围生效 | AC5/AC6与编译器扩展不可互换；支持列表不等于所有device pack可用 |
| `iar-ewarm` / .ewp、工作空间/配置 | 固定EWARM构建工具与configuration、SDK、许可证 | 保留厂商诊断、ELF/map；LSP参数提取不伪装GCC参数完全等价 | IAR扩展、intrinsics、链接配置需适配；不能自动转写为GNU linker script |

后端真实命令语法必须在执行该适配器任务时按固定厂商版本核对官方文档，并保存使用的参数协议与样例。此处不提供尚未核对的Keil/IAR/CubeIDE命令行参数，防止实现者直接复制猜测。每项至少一个真实工程的成功构建、编译错误、配置错误、缺工具/许可、取消以及产物身份测试；无厂商工具或许可证可跑解析夹具，但对应实构建仍标受阻。

### 3.3 BuildPlan、进程与产物

```typescript
interface BuildPlan {
  id: string;
  revision: number;
  projectId: string;
  worktreeId?: string;         // 已验证的工程WorktreeBinding；不是任意目录字符串
  targetId: string;
  environmentId: string;
  environmentRevision: number;
  environmentDigest: string;
  action: "configure" | "build" | "rebuild" | "clean" | "test";
  configuration: string;
  inputSnapshot: {
    executionMode: "immutable-snapshot" | "live-worktree";
    sourceManifestId: string;
    sourceDigest: string;
    materializedSnapshotRef?: { id: string; digest: string; protectionEvidenceId: string };
    changeObservationRef?: { id: string; startCursor: string; coverage: string };
    documents: DocumentSnapshot[];
    dirtyBufferChoice: "none" | "save-before-build" | "explicit-disk-version";
    configurationDigest: string;
    dependencyDigest: string;
  };
  steps: {
    id: string;
    toolId: string;
    argv: string[];
    cwd: string;
    dependsOn: string[];
    outputRoots: string[];
  }[];
  buildDirectoryId: string;
  expectedArtifacts: { kind: string; required: boolean; identityRule: string }[];
  deadlineMs?: number;
  scriptExecutionRequired: boolean;
  networkPolicy: "offline" | "explicit-dependency-plan";
  digest: string;
}
interface BuildResult {
  planId: string;
  operationId: string;
  sourceDigest: string;
  environmentDigest: string;
  exitCode?: number;
  status: "succeeded" | "failed" | "cancelled" | "interrupted";
  inputValidity: "unchanged" | "changed-during-build" | "unknown";
  inputProof: "immutable-inputs" | "observed-mutation" | "unproven";
  inputEvidenceId: string;
  automaticUseEligible: boolean;
  diagnosticsArtifactId: string;
  rawLogArtifactId: string;
  artifactManifestIds: string[];
  durationMonotonicMs?: number;
}
```

`sourceManifestId`不仅保存Git commit，还记录未提交/未跟踪且参与构建的文件、配置、链接脚本、依赖锁和代码生成输入；原始源清单排除生成输出目录、凭据及被明确排除的内容，生成后又被编译读取的文件则进入独立生成输入manifest，不从最终输入依赖闭包漏掉。遇到构建脚本动态读取范围，适配器必须声明输入覆盖限制；无法保证完整快照时禁止标“可完全复现”。导入现有项目不自动清理未跟踪文件。

默认构建磁盘已保存版本。有相关dirty buffer时按公共DocumentSnapshot契约选择保存后重生成计划，或用户明确选择磁盘版本并在结果中显示；不能静默构建旧内容后跳转新缓冲区行号。适配器可提供隔离源快照构建以降低并发编辑影响；依赖绝对路径的工程不强行搬迁，记录限制。构建期间实际绑定的输入变化导致 `inputValidity=changed-during-build`，不得直接用于自动烧录、性能比较或验收通过；原工作树继续编辑但未改变已封存的实际输入时，结果保留该快照身份并标历史版本，不冒充当前编辑内容。

构建输入证明分级（AP04.07）：`immutable-snapshot`证明的是受信工具本次消费的输入一致性，不承诺防御恶意同用户代码的OS沙箱。源快照与可写生成输出分离；生成步骤完成并排空所属写者后，按步骤DAG封存实际将被下游读取的头文件/源文件/链接输入，记录`producerOperationId/generatedManifestDigest/protectionEvidenceId/consumerStepIds`，然后才允许消费者运行。每个消费阶段从已封存源与生成输入读取，编译输出仍写独立目录；后续有新生成阶段则封存新版本，不原位改写正在消费的版本。

P3必须在Windows上证明标准CMake与ESP-IDF各一个“生成头文件→编译→有效产物”的认证正例，以及并发覆盖/替换/删除/目录替换的反例。实施时选定并验证实际输入保护方式及范围，不能仅因工具拥有同用户理论权限就判所有正常工程失败，也不能凭本spec宣称某文件锁/ACL/只读挂载已实现。只复制目录、设置只读属性、零监测事件或事后hash不足；输入保护必须在消费期间实际生效，既有写句柄/动态依赖/生成与读取交织无法纳入该保证时降为unproven。固定SDK/工具/外部依赖核对身份与受测稳定范围；缺失覆盖明确标能力限制，禁止宣称完整构建来源。

`live-worktree`记录变更观察范围、起止游标、缺口/溢出和发现的修改；观察到A→B→A也为changed-during-build。未观察到事件或前后hash相同都不能证明编译器未读到B，无法证明时必须`inputValidity=unknown/inputProof=unproven/automaticUseEligible=false`。unknown产物可保留供人工检查；用户已有授权覆盖时，可显式选择该非认证产物生成新的烧录/运行预览，显示实际限制，但不得进入自动优化/烧录链或将对应来源/性能验收标通过。明确检测到变化的原产物同样不能沿用旧批准。

构建目录绑定ProjectId/TargetId/environmentDigest/configuration，并有所有权manifest与lease；同目录并发configure/build/clean拒绝或可取消排队，不相关工程可并行。clean前解析真实路径和目录身份，只处理适配器声明的生成输出；工程根、任意绝对目录、联接到外部的路径、符号链接逃逸一律拒绝。用户提供自定义clean脚本属于工程代码执行，需要其真实范围授权，不能宣称同样的受限删除保证。

步骤DAG在提交前验证无环；Host只运行固定ToolIdentity、argv数组和cwd。build/clean适配器拒绝upload/flash等硬件目标，预览不混入硬件阶段。用户工程脚本本身可能执行任意本机代码，因此自定义hook属于单独声明的工程执行范围，不能把Job管理宣称为阻止脚本直接访问OS设备的沙箱。无硬件调用证据需覆盖产品调用链及受测脚本，不能从命令名称反推。

退出码0仅说明进程返回成功，还需必需产物存在、哈希/目标/格式有效；有效编译产物与可认证输入分开记录，只有输入证明满足要求才可用于自动后续流程。增量构建可复用已有产物，但必须证明其依赖/配置身份仍匹配；不能仅看修改时间，也不能在失败后沿用旧ELF宣称新构建成功。诊断沿§3.3.1的BuildDiagnostic保留真实生产上下文、路径/范围基准与原日志引用；仅path/range/tool/sourceDigest不足以唯一定位，无法解析或映射的行保留而非丢弃。

产物manifest包括构建/环境/源码摘要、ELF符号摘要、CPU/ABI/endianness、段/区域、依赖版本；ESP映像另含bootloader/partition/app偏移、flash大小和配置，STM32的load/entry与擦写范围来自可核对产物/目标配置。发布为不可变Artifact后才发完成事件。tool timeout或用户取消按Job权威停止，杀死父进程不等于构建子进程均已结束。

### 3.3.1 诊断来源、路径映射与历史跳转

适用本地及Windows→Linux执行器的构建错误、警告和解析结果。BuildService在原`contracts/build.ts`、build/diagnostics及ArtifactStore登记以下严格schema，System helper和各adapter导入同一类型，不建立新路径映射服务。类型中的ImmutableReference、ContentRef及DocumentByteFormat沿原公共/工程契约。

```typescript
interface BuildDiagnostic {
  schemaVersion: 1;
  id: string;
  buildPlanRef: ImmutableReference;
  operationId: string;
  sourceDigest: string;
  toolRef: ImmutableReference;
  severity: "error" | "warning" | "info" | "unknown";
  code?: string;
  message: string;
  messageTruncated: boolean;
  truncationReason?: string;
  rawLogRef: ImmutableReference;
  rawLogSpan: { offsetBytes: number; lengthBytes: number };
  reportedPath?: string;
  reportedRange?: {
    startLine: number; startColumn?: number;
    endLine?: number; endColumn?: number;
    lineBase: 0 | 1; columnBase: 0 | 1;
    columnUnit: "utf8-byte" | "utf16-unit" | "unicode-scalar" | "display-cell" | "unknown";
  };
  origin: {
    kind: "identified";
    stepId: string;
    producerRef: ImmutableReference;
    executionCwd: string;
    sourceMappingRef: ImmutableReference;
    executorRunRef?: ImmutableReference;
  } | { kind: "unknown"; reasonCode: string };
  location: {
    kind: "mapped";
    manifestEntryRef: ImmutableReference;
    byteDigest: string;
    sourceKind: "source" | "generated" | "dependency";
    snapshotRef: ContentRef;
    byteFormat: DocumentByteFormat | null;
    range: { startLine: number; startCharacter: number; endLine: number; endCharacter: number } | null;
  } | { kind: "unmapped" | "ambiguous"; reasonCode: string };
}
interface BuildSourceMapping {
  schemaVersion: 1;
  buildPlanRef: ImmutableReference;
  operationId: string;
  executorRunRef?: ImmutableReference;
  pathNamespace: {
    id: string;
    syntax: "windows" | "posix";
    caseSensitivity: "sensitive" | "insensitive";
    normalizationVersion: string;
  };
  entryManifestRef: ImmutableReference;
  rewriteRulesRef?: ImmutableReference;
}
```

BuildSourceMapping本体及entryManifest均封存为不可变Artifact，引用按原schema/id/digest核对；没有自身digest递归输入。entryManifest逐条含已核对的executionPath、真实源根身份、原source/generated/dependency manifest entry引用、字节摘要及可用内容快照；条目归属相同BuildPlan/operation/执行run。实际构建前封存源/依赖映射，生成阶段完成后封存新生成输入映射供后续消费者引用，不能预填尚未存在的生成快照或原位改已有版本。映射正确只证明来源定位，不提升原inputProof/automaticUseEligible；活工作树无法证明实际消费的字节仍为unproven。

producerRef由Host/helper/adapter在原进程/任务日志中提供真实生产步骤或编译任务身份与路径解释依据，不能用整次Ninja/BitBake父进程ID冒充每条诊断生产者。原始stdout/stderr chunk有明确生产者时，在归并前保留归属；工具内部混流或只输出相对路径而缺可信cwd时，origin=unknown并保留原因。相邻日志、最后一行Entering directory、当前UI工程或同名文件均不是来源证明；完整sourceDigest也不能区分同构建内不同cwd。

解析相对reportedPath只使用已证明的该生产者诊断基准目录及pathNamespace。绝对路径也须映射到已授权manifest entry；`..`按该命名空间规范解析后重核真实根，不按宿主当前cwd打开。Linux大小写、Windows卷/目录实际大小写规则分别保留，不能统一lowercase；同Windows卷存在不同语义根时分开映射。符号链接/真实别名与编译器path-prefix rewrite仅使用已冻结工具参数及受测规则，rewriteRulesRef记录方向/优先级及原证据；规则碰撞不按第一个匹配放行，不把远端临时路径当本机绝对路径。

location=mapped只在原manifest entry/快照字节身份可核对且唯一时成立；未知origin默认unmapped，除非adapter另有明确结构化来源证据并按同一identified分支登记，不能绕过来源验证直接填mapped。所需源为LFS pointer-only、未物化、已缺失或有两个候选时分别unmapped/ambiguous，不因当前工作树有同名文件而补定位。已知字节但编码/解码无法确认时byteFormat=null且range=null，允许受控原字节查看，不强填UTF-8。生成/依赖映射指自己的输入manifest，生成头文件不能在缺生成关系时反推到用户源码行；未经授权不直接写SDK/包缓存或vendor目录。

reportedRange保留编译器原始基数和列单位；location.range若可确定换算，则是对应冻结文本的零基行号/UTF-16 code-unit、end exclusive范围。无列号/未知单位、非法位置、解码失败或display-cell与tab/宽字符关系未验证时range=null，可只读打开已确定文件的快照并显示原始位置，不能猜列生成自动补丁。诊断消息/路径/位置与原日志都是不可信内容，UI按原安全显示规则渲染。单诊断元数据最多64KiB；消息截断时messageTruncated=true且truncationReason必需，保留rawLogRef+span，不把截断正文当结构化错误已完整。不能截断路径/引用/来源后假造mapped；其他字段超限时只保留原日志及解析诊断，不发布伪造BuildDiagnostic。批量诊断以原Artifact分页，不扩大控制帧上限。rawLogSpan对所引用不可变日志块有效，不以不断增长日志的当前偏移冒充固定范围。

历史点击默认打开snapshotRef的准确字节/编码；远端执行目录删除或重用不影响现存Artifact定位。内容被容量策略回收或当前访问权撤回时显示缺失/无权，不能静默SSH补取、读当前同路径或泄漏另一个工程。打开“当前文件”需重新核对project/worktree/root、当前DocumentSnapshot与源字节差异，位置不能无条件沿用；自动修复必须从明确当前subject生成原ChangeSet及新预览。证据只读并不授权模型外发或写入。已保存诊断不能因为映射失败而让真实构建错误消失。

| 输入/失败 | 必须行为及验收 |
|---|---|
| 两cwd各输出`../src/main.c:10`，同一构建源摘要 | 依实际生产者映射为两个不同manifest entry/快照；原日志可追溯，不能都跳当前main.c；AP04.01/.06 |
| 工具内部交错输出，缺生产者/cwd或路径重写映射不唯一 | raw与unmapped/ambiguous可见，不自动修复；实际失败/退出码保留；AP04.06、AP29.09/.10 |
| Linux同时有Foo.c/foo.c，Windows显示路径相似；生成头/依赖/LFS缺物化 | 原命名空间不合并，准确分类；缺内容不伪造当前源码；AP04.06/.07 |
| 远端临时目录已清、当前文件内容已修改 | 打开原受控快照；当前跳转/修改重核DocumentSnapshot，缺快照可诊断且零隐式网络；AP29.09/.10/.14 |
| 中文/emoji/tab诊断列和无列号结果 | 仅受测规则转换，未知range=null并保留reportedRange，错误列不能生成自动修复；AP04.01/.06 |

错误做法是把原始path直接交给FileService并按当前root解析，或在有多个候选时挑最近打开的文件。正确做法是解析已封存生产上下文及映射，唯一定位可授权的原快照；不能证明时保留可读raw与明确原因。E03在原core套件实现合同，E04/其他adapter分别验证真实工具，E19验证Linux executor/Yocto/Buildroot路径与持久映射，UI沿现有诊断/证据面板接入；fixture通过不关闭真实工具实例。

### 3.4 语言服务与Rust/MicroPython

| 语言 | 必须能力 | 编译/运行边界 | 不可宣称 |
|---|---|---|---|
| C/C++ | clangd或经验证服务的补全、定义/引用、诊断、符号、重命名预览；真实target宏/includes/标准/编译数据库 | 六环境分别验证；多target切换重建对应语义上下文 | 使用宿主默认include path就表示嵌入式语义正确；clangd可无差别理解所有IAR/AC5扩展 |
| Rust | rust-analyzer适配、Cargo工作空间/target/features/toolchain识别、检查/构建/测试与结构化诊断 | 固定rust-toolchain与lock；no_std、链接器/target、板级调试另行验证；build.rs与proc macro按可执行工程代码管理 | C/C++工程的GDB/烧录支持自动证明Rust板上可用；自动升级工具链或联网拉取crate |
| MicroPython | Python文本分析、模块路径/stub/固件API版本、语法检查、文件部署计划、REPL/串口与测试结果 | 源码部署与mpy编译分开；mpy-cross版本/架构与固件ABI需匹配；软复位/执行脚本经设备授权 | PC上的Python检查通过等于MicroPython兼容；语法检查就是生成并烧录固件；所有C级断点都能映射Python行 |

语言服务能力逐方法记录 `supported / degraded / unavailable`及原因。数据库缺失或转换不完整时可提供文本级索引，但诊断明确标“环境不完整”；不得用无红线暗示构建正确。语言服务与build冻结相同EnvironmentProfile版本，切target后旧诊断附source/context revision并停止覆盖新结果。重命名/格式化为版本化patch，遵守dirty buffer与权限规则。

Monaco只是编辑界面，不提供完整编译器；统一LanguageService adapter负责DocumentSnapshot、URI/路径映射和LSP进程。Rust/MicroPython可分阶段实现，但UI不显示占位“已支持”，验收保留独立缺项。

### 3.5 环境/构建故障矩阵

| 情况 | 必须行为 | 禁止行为 |
|---|---|---|
| 芯片、ABI、工具链配置冲突 | `TargetMismatch`，列两方证据 | 自动选主机编译器凑合构建 |
| 工具/SDK/锁版本缺失 | `DependencyUnavailable`，生成明确配置/安装入口 | build里静默下载最新版 |
| 商业工具许可不可用 | `LicenseUnavailable`，原始错误引用 | 切换其他编译器后仍标原profile通过 |
| 输入或环境在预览后变更 | `PreviewStale`/`SourceChanged` | 修改原计划继续运行 |
| A→B→A、监测缺口或无法保护输入 | observed-mutation或`InputUnproven`，产物禁止自动使用 | 以最终hash恢复或零变更事件判unchanged |
| 进程0退出但产物缺失/旧产物不匹配 | `ArtifactInvalid` | 沿用上次成功ELF |
| 编译失败但LSP无诊断 | 构建失败，保留完整日志 | 用LSP检查替代编译结果 |
| 磁盘满/manifest落盘失败 | 操作失败或interrupted，保留已有证据 | 未持久结果先发成功 |
| UI关闭/Host崩溃 | 查询原Job/日志，未知保留 | 重跑构建脚本或clean“恢复” |

## 4. 仿真与模拟运行

### 4.1 经过资料核对的范围

仿真用于无板的逻辑、启动、协议模型和回归验证；引擎、芯片模型和具体外设能力同时匹配才可执行。`支持STM32/ESP32`必须展开到型号、引擎版本、模型版本和测试证据。真实电气时序、功耗、模拟信号、射频、板级接线、芯片勘误等仍需真实设备验证。

| 适配器候选 | 已核对依据 | 必须暴露的限制 |
|---|---|---|
| Renode | 官方Windows运行方式；STM32F4 Discovery脚本/模型包含若干GPIO/UART/SPI/I²C/DMA/timer；GDB与Robot测试接口 | 模型存在不证明寄存器/外设全覆盖，更不等于所有STM32；当前README要求.NET>=10，作为独立外部进程或固定兼容发行版，不能把既有Host改成.NET10 |
| Espressif QEMU | 官方矩阵列ESP32/ESP32-S3/ESP32-C3；支持部分启动、flash、UART、timer、crypto；IDF有Windows x64预构建说明 | 矩阵明确缺I²C、通用SPI、I²S、Wi-Fi、蓝牙、USB、RMT、GPIO matrix/IOMUX、ULP；虚拟OpenCores Ethernet/RGB framebuffer非真实芯片外设 |
| 上游QEMU STM32 | 官方文档列若干F100/F205/F405等指定板型与部分外设 | GPIO/I²C/DMA/CAN/USB等在对应通用STM32文档缺失；不能把某F405板型替换为任意STM32工程 |

固定源码、具体路径和核对范围见[参考记录](2026-12-05-agent-platform-references.md)。资料中的master/HEAD用于研究，不是本产品运行锁版本。Renode、Espressif QEMU、上游QEMU都需要发行包选择、许可/依赖检查和Windows实际运行后才能标本产品支持。厂商QEMU文档对Secure Boot在一般指南与S3目标说明中存在差异，按固定目标版本标unverified，不能提前承诺安全启动仿真。

### 4.1.1 BetterSPICE参考与验证边界

固定来源与许可见[BetterSPICE参考记录](2026-12-05-agent-platform-references.md#betterspice-reference)。采用其逐信号对照与明确容差的方法，保持现有SimulationService/验证计划/Artifact权威，不新增引擎或改变本节Profile接口。其MCU为脚本驱动的引脚/外设行为模型，不能作为STM32/ESP32原始固件执行、RTOS或寄存器兼容证据；电路语义和SPICE按[E17→S07→SPICE专项设计](2026-12-14-circuit-understanding-design.md)另行核验，不表示电路引擎或模型已选定/接入。

E08/E09及E13/E16在已有能力涉及数值对照时，测试与报告须冻结实际参考工具/模型版本、输入/初态、信号映射、单位、时间域、重采样方法、比较区间及绝对/相对容差；无独立参考时明确标未验证，不能用模型自评补齐。误差和原始结果均留在原Evidence/Artifact链，已知差异附依据与适用范围，不能混成无条件通过；更换参考或放宽容差需新计划并保留原失败。

验收正例：同一冻结输入在声明可比条件下，两份实际输出按固定信号/方法比较并保留误差与原始数据。反例：缺参考输出/必需信号、不同时间域且无转换依据、单位不匹配或只有图形降采样曲线时，保留失败或证据不足，不生成通过结论；改变容差后不得覆盖旧结论。现有套件承接这些断言，不要求为了借鉴方法而安装BetterSPICE或ngspice，软件对照通过也不替代实机验收。

### 4.2 Profile、会话与能力

```typescript
interface SimulationCapability {
  id: string;                 // peripheral.i2c、control.snapshot等
  status: "verified" | "partial" | "unsupported" | "unverified";
  constraints: Record<string, unknown>;
  evidenceIds: string[];
  explanation: string;
}
interface SimulationProfile {
  id: string;
  revision: number;
  engine: ToolIdentity;
  adapterId: string;
  adapterVersion: string;
  machine: string;
  targetIdentityRef: ImmutableReference;
  boardIdentityRef?: ImmutableReference;
  catalogSnapshotRefs: ImmutableReference[];
  architecture: string;
  boardDescription: { artifactId: string; digest: string };
  capabilities: SimulationCapability[];
  requiredCapabilities: string[];
  clock: { kind: "virtual" | "wall-paced"; policy: string };
  seed: string;
  controlledIdentity: Record<string, string>;
  initialState: { kind: "blank" | "snapshot"; artifactId?: string; digest?: string };
  persistence: "discard-run-copy" | "retain-run-copy";
  maxVirtualDurationMs?: number;
  maxWallDurationMs: number;
  maxArtifactBytes: number;
  debug: { enabled: boolean; transport: "loopback-gdb" | "none" };
  console: { channels: string[] };
  network: "disabled" | "explicit-loopback";
  digest: string;
}
interface SimulationSession {
  id: string;
  revision: number;
  virtualGeneration: number;
  executionKind: "simulation";
  projectId: string;
  operationId: string;
  profileDigest: string;
  firmwareArtifactId: string;
  firmwareDigest: string;
  processClaimId: string;
  state: "created" | "starting" | "running" | "paused" | "stopping" |
         "completed" | "failed" | "cancelled" | "interrupted";
  virtualTimeNs?: string;
  consoleSessionIds: string[];
  debugSessionId?: string;
  evidenceIds: string[];
}
interface SimulationControlTarget {
  sessionId: string;
  expectedRevision: number;
  expectedGeneration: number;
}
interface SimulationStopTarget {
  sessionId: string;
  startOperationId: string;
  processClaimId: string;
}
interface ResetSpec {
  kind: "warm" | "cold" | "initial-state";
  memory: "preserve" | "reset";
  persistentState: "preserve" | "restore-initial";
  clock: "preserve" | "restart";
  seed: "continue" | "restart";
  pendingStimuli: "discard" | "revalidate";
  finalState: "running" | "paused";
}
```

`controlledIdentity`记录被模拟unique ID、MAC、RTC初始值等已支持的确定性来源；若引擎内部仍有不可控随机/调度，能力里明确，不宣称逐字节复现。随机seed没有被引擎真实消费时不能仅保存在JSON里就判已固定随机性。虚拟时间使用整数计数与单位，不靠JavaScript浮点纳秒表示长期运行。

SimulationService拥有profile/会话索引，Host拥有引擎进程与端点。引擎安装、模型下载、脚本装载与运行分开；board script、Renode C#模型、QEMU插件和启动hook可执行代码，不能按普通不可信JSON解析权限运行。仅使用已验证或显式授权的内容摘要；不执行示例脚本里自动下载的远程ELF。

```typescript
interface SimulationService {
  listProfiles(projectId: string): Promise<SimulationProfile[]>;
  validate(profileId: string, firmwareArtifactId: string): Promise<SimulationValidation>;
  previewStart(profileId: string, firmwareArtifactId: string): Promise<CommandPreview>;
  start(command: CommandEnvelope<SimulationStartRequest>): Promise<OperationReceipt<SimulationSession>>;
  status(sessionId: string): Promise<SimulationSession>;
  pause(command: CommandEnvelope<SimulationControlTarget>): Promise<OperationReceipt<SimulationSession>>;
  resume(command: CommandEnvelope<SimulationControlTarget>):
    Promise<OperationReceipt<SimulationSession>>;
  reset(command: CommandEnvelope<SimulationControlTarget & { reset: ResetSpec }>): Promise<OperationReceipt<SimulationSession>>;
  inject(command: CommandEnvelope<SimulationStimulus>): Promise<OperationReceipt<SimulationStimulusResult>>;
  snapshot(command: CommandEnvelope<SimulationControlTarget>): Promise<OperationReceipt<SimulationSnapshot>>;
  restore(command: CommandEnvelope<SimulationRestoreRequest>): Promise<OperationReceipt<SimulationSession>>;
  stop(command: CommandEnvelope<SimulationStopTarget>): Promise<OperationReceipt<SimulationSession>>;
  exportEvidence(sessionId: string): Promise<SimulationEvidence>;
}
```

每个可选控制方法都检查能力，未实现snapshot/pause/resume/注入返回 `CapabilityUnsupported`，不以kill/restart假装等价。pause成功后才可resume；resume只恢复同一已核对会话，不创建第二个进程。step/断点等CPU调试通过DebugService按适配器能力提供，不新增未验证的模拟器通用step命令。inject输入含模型端点、类型、时间域、预期虚拟时刻、payload摘要和限长；模型不支持I²C时禁止接受I²C刺激后凭空产生通过。物理仪器事件可以转换成离线刺激，但证据保留原数据来源和转换步骤。

除stop/cancel外的控制/刺激与虚拟Debug写入由会话唯一协调者串行提交，generation/revision在真正作用于引擎前核对，不能只在排队时核对；与信封expectedRevision同时提供时必须相等。revision表示控制状态版本，普通日志/采样不增加它。reset的每项组合按引擎能力白名单验证，确认成功后增加virtualGeneration，使旧断点/读数/刺激上下文失效；复位结果未知则interrupted并阻止新的业务控制，但仍允许查询及停止已拥有的原claim，不能发布新的可信代际。旧请求返回`VirtualGenerationMismatch`或`PreviewStale`；UI可查询新状态后明确重建命令，不替换字段自动重放。reset丢弃待刺激须记录其取消结果；revalidate仅在已批准reset规则可确定地映射新时钟/代际时允许，过期或无法映射的刺激拒绝，不改为“立即执行”。

stop以sessionId/startOperationId/processClaimId三者绑定的实际执行身份及当前停止权限校验，独立于revision/virtualGeneration；公共信封中客户端附带的expectedRevision仅作观察值，不作为停止前置条件。stop/cancel绕过普通控制队列、快照屏障和大输出落盘等待，即使reset结果未知也能停止同一claim，仍须等待权威进程排空；不能把未知停止显示为成功。新会话或恢复产生新startOperationId/claim，旧停止绝不按project/端口等映射到新claim。created阶段尚未创建进程时按原启动OperationId取消派发；claim已生成但UI尚未收到时服务由该操作记录解析确切claim，不猜PID。停止请求被接受后不再派发旧队列，reset/pause等迟到回调只能补原操作事实，不能把stopping/终态改回running。

paused仅表示引擎确认整个模型已停止推进；GDB的CPU halted只更新DebugSession，外围时钟/定时器可能仍运行。全模型pause/snapshot能力独立声明，确认前不发布paused。合法状态至少为running→pause→paused→resume→running；reset仅接受running/paused，snapshot需paused或引擎经验证的原子live-snapshot能力，stopping/terminal禁止新刺激和恢复运行。

### 4.3 启动、调试、数据与停止

v1的start负责原子登记新会话并返回其sessionId，不另暴露create方法；created是登记完成但未创建引擎的持久状态，同OperationId重试返回同会话。启动顺序为profile/能力/固件预检 → 生成冻结计划 → 创建独立工作目录和初始状态副本 → 记录dispatching → Host创建引擎 → 等待握手/串口或测试探针确认ready → running。进程创建不等于固件启动成功。ESP QEMU flash image按真实bootloader/partition/app偏移构成，flash大小由target/profile确定；eFuse、flash映像为每run副本，不能共用用户真实烧录文件进行原位修改。

虚拟GDB/串口复用调试和终端UI，使用公共 `DebugSession.targetKind`判别联合：`{ targetKind: "hardware"; deviceLeaseId: string }`或`{ targetKind: "simulation"; simulationSessionId: string; processClaimId: string }`；实际完整字段沿用公共契约，不引入另一套physical枚举。真实端保持公共DeviceLease与DUT generation；仿真分支禁止物理lease、不占用真实板卡、不读取探针、不自动回退到硬件。上下文、标签、截图和导出始终显示仿真身份及模型。

调试端口由Host分配、绑定loopback、验证进程所有权并随会话关闭；不默认监听局域网。不支持连接认证的GDB服务应明确仅本地同用户环境，不能声称它具有平台API级认证。断点/step/寄存器/内存可用性由引擎/CPU返回；无真实cycle模型时不把GDB执行时间解释成芯片周期。

图形流程至少显示引擎/型号、固件hash、run/暂停/停止、虚拟串口、测试步骤和断言结果、支持的虚拟外设输入。波形/总线视图只绘制模型实际输出或已知夹具，标 `simulation`，时间轴明确virtual或wall；未建模外设显示原因。无需仿真的工程仍可只构建，不能强迫用户先配置板卡才能运行host测试。

snapshot含引擎/模型/固件/初始状态/刺激摘要、时间与格式版本。restore核对全部兼容性，创建新的恢复操作与谱系，不复用旧操作成功回执；不同引擎版本默认拒绝，除非适配器证明兼容。不支持快照的引擎只能从初始状态和已记录刺激重运行，明确显示为replay，不能显示“精确恢复”。

刺激阶段为accepted（持久接收）→scheduled（服务排期、尚未向引擎派发）→dispatched（已提交引擎）→applied（权威确认生效）；future刺激在scheduled阶段留在服务队列，不能提前标dispatched。快照屏障先冻结admissionWatermark并关闭新的业务控制/刺激入队，仅排空已经即时派发到引擎的动作；未来scheduled刺激直接进入pendingStimuli清单，不等待虚拟时间推进或其应用结果。屏障期间新刺激返回ResourceBusy，stop/cancel仍可通过。若后端必须把未来事件预先排入引擎，则必须支持该队列的一致快照/事件状态核对；否则该场景返回CapabilityUnsupported，不能等待到未来时刻假装已完成屏障。

scheduled刺激的expectedRevision在被排期接受时消费；到时派发核对virtualGeneration、冻结端点/配置和当前执行权限，不因普通pause/resume造成revision前进就让所有已接受刺激失效。reset、端点配置改变或撤权仍阻止旧刺激派发，按明确重验证规则处理。恢复队列使用新session/generation的派生记录并保留原刺激谱系与授权检查，不复用原session的可执行权。

一致快照（AP26.06）在引擎确认的暂停/原子截面封存RAM/持久存储/外设/虚拟时钟/seed状态、admissionWatermark、lastAppliedStimulusSequence及pendingStimuliDigest，并持久化barrierReceipt。无法归类的在途刺激为SnapshotInconsistent，不发布完整快照。snapshot取消若在manifest发布前先被接受，不发布新快照并释放屏障，已知paused仍保持paused；发布已完成则返回该真实结果，不追溯改为cancelled。session stop可打断屏障并终止原claim；任何屏障结束逻辑都不得撤回stop或自动resume。无法确认状态则interrupted。

restore创建新session/generation并从完整manifest验证截面，不接收旧session迟到命令。待执行刺激按原序号和虚拟时刻装载到新队列，已应用序号不再执行；未知应用状态阻止恢复。精确恢复默认保持paused，恢复manifest与队列持久且身份核对完成后由显式resume推进，不能装载途中自动消费刺激。snapshotCoverage列所有被包含/缺失状态；仅内存快照不能标完整快照，不支持一致屏障/队列恢复/暂停恢复的适配器返回CapabilityUnsupported，UI只提供真实支持的replay或部分导出。

会话结束封存日志、最终状态副本及结果manifest，再按保留策略删除本次临时副本；自动清理不能删除证据或共享模型。停止等待完整进程树退出、端口释放、文件flush。达到墙钟/虚拟时限、输出限长或磁盘不足触发受控停止并记录截断原因，不能丢失输出后标测试通过。暂停仿真不意味着实际硬件暂停，混合测试必须由显式fixture流程单独定义。

### 4.4 证据、复现与失败

`SimulationEvidence`至少含evidenceKind=`simulation`、产品build、Host/引擎版本摘要、profile/model/固件hash、seed/受控身份、初始状态、刺激序列、虚拟/墙钟时长、断言及阈值、原始日志/波形、丢失/截断标志、结束原因和复现等级。结论只能为模型内通过/失败/证据不足，绝不进入real-hardware验收计数。

复现等级为 `deterministic-trace / repeatable-assertions / non-deterministic`；只有两次同版本/同输入实测满足定义才能给前两者。相同断言通过不等于所有日志逐字节相同。ID/时间戳等允许差异必须在比较规范中明确，不能测试后删除不一致片段凑通过。

| 条件 | 必须结果 |
|---|---|
| 工程要求ESP32 I²C，选定QEMU矩阵不支持 | 启动前`CapabilityUnsupported`，建议受支持模型或真实板卡；无虚假总线结果 |
| 型号/flash布局/ABI不匹配 | `TargetMismatch`/`ArtifactInvalid`，不“试跑看看”后宣称兼容 |
| 引擎缺失、.NET运行时/Windows依赖缺失 | `DependencyUnavailable`，显示固定版本需求；不改Host目标框架 |
| 端口冲突、ready超时 | 检查本次claim，停止本次进程，给诊断；不连接占用端口的未知服务 |
| 脚本联网、包含未授权插件/代码 | 要求明确DependencyPlan/扩展授权；默认阻止该动作 |
| 运行崩溃、存储不完整 | interrupted/failed与证据不足；不自动启动第二次副作用流程 |
| snapshot损坏、模型已变、恢复中断 | 拒绝损坏/不兼容输入；保留原证据，重启不覆盖其目录 |
| reset后旧请求、snapshot期间注入或只有CPU暂停 | 拒绝旧代际；刺激与屏障有确定先后；不足以证明一致截面则`SnapshotInconsistent`，不发布精确快照 |
| UI断开/应用进入后台 | 仿真继续受管，重连按公共游标恢复，不重复注入刺激 |

## 5. 性能分析、语言适配与优化循环

### 5.1 产品能力与证据种类

性能模块支持发现瓶颈、解释证据、提出代码/编译配置改进、在隔离变更上重复测试、比较并决定保留/撤回。优先覆盖C/C++嵌入式的算法、数据结构、内存布局、调用热点、优化级别和链接选项；Rust和MicroPython按各自运行模型提供能力，不能对所有语言套用相同编译参数。

| 分析域 | 示例指标 | 证据与边界 |
|---|---|---|
| 构建/静态产物 | clean/incremental构建时长、section size、flash/RAM使用、符号大小、静态调用/栈分析 | 记录编译器/flags/链接脚本/缓存状态；静态栈估计遇递归/间接调用说明未知，不冒充实测高水位 |
| 实机固件 | 周期/延迟分布、吞吐、ISR持续时间、栈/堆高水位、功耗/能耗 | 依赖具体芯片计数器/RTOS/探针/仪器能力、频率和校准；DWT/trace等并非所有目标都有 |
| 仿真 | 指令/虚拟时间/模型事件计数、模型内吞吐 | 仅比较同引擎/模型/时钟语义；没有周期精确模型不推断真实MHz、真实延迟或板上加速倍数 |
| Host/产品UI | 启动/交互p50/p95、事件延迟、日志渲染、内存峰值/增长、构建Host时长 | evidenceKind=`host-benchmark`；固定机器/系统/产品版本/后台负载；内存观测不变成新启动限制 |
| Agent/模型工作流 | 任务通过率、工具失败率、token、费用、首token/完成时延 | 区分本地耗时与远端服务波动；固定模型/提示词/任务，不由一次短回答断言模型更快 |

### 5.1.1 Agent回合速度与上下文成本

性能指标按同一个已接收的用户操作和冻结Attempt关联。每个Attempt用单调时钟记录区间，同一时长的起止值必须来自同一`clockDomainId`与`clockEpochId`。跨进程事件先映射到同一时钟域，并保存映射及其最大误差。没有可信映射时只报告各自时钟域内的区间，不计算跨域时长。UTC仅用于跨记录排序和审计，不能用系统墙钟相减。操作接受、准入/队列开始、ContextSnapshot完成、每次模型派发/首个响应chunk/响应完成、每次工具派发/结算、首次可见输出、最终结果可见及OperationReceipt结算都保存事件时间与来源。缺失的区间留为unknown，不以零补齐。

```typescript
interface MonotonicMark {
  clockDomainId: string; clockEpochId: string; monotonicMs: number;
  resolutionMs: number;
  wallClockUtc?: string;
}
interface AgentModelRequestTiming {
  requestIndex: number; modelBindingRef: ImmutableReference;
  contextPreparationStarted?: MonotonicMark; contextReady?: MonotonicMark;
  queueEntered?: MonotonicMark; queueExited?: MonotonicMark;
  dispatchStarted: MonotonicMark; firstResponseByte?: MonotonicMark;
  firstVisibleTextChunk?: MonotonicMark; firstToolCallChunk?: MonotonicMark;
  responseCompleted?: MonotonicMark; providerQueueDurationMs?: number;
  providerFirstTokenDurationMs?: number;
  providerTimingSource?: string; generatedOutputTokens?: number;
  generatedReasoningTokens?: number;
  cache:
    | { state: "cold" | "warm" | "mixed"; conditionRef: ImmutableReference;
        evidenceRefs: ImmutableReference[]; providerReportedCachedInputTokens?: number }
    | { state: "unknown"; evidenceRefs: ImmutableReference[]; unknownReason: string;
        providerReportedCachedInputTokens?: number };
}
interface AgentToolTiming {
  toolCallId: string; admissionStarted: MonotonicMark;
  dispatchStarted?: MonotonicMark; receiptSettled?: MonotonicMark;
}
interface AgentTurnTiming {
  operationId: string; attemptId: string; accepted: MonotonicMark;
  queueEntered?: MonotonicMark; admitted?: MonotonicMark;
  firstVisibleContent?: MonotonicMark;
  firstToolDispatch?: MonotonicMark; resultVisible?: MonotonicMark;
  settled?: MonotonicMark; modelRequests: AgentModelRequestTiming[];
  toolCalls: AgentToolTiming[];
}
interface AgentTokenBreakdown {
  tokenizerRef: ImmutableReference;
  method: "exact" | "upper-bound";
  systemCore: number; roleAndDomain: number; runtimeAndToolSchemas: number;
  projectInstructions: number; preferences: number; skills: number;
  retrievedKnowledgeAndMemory: number; userAndHistory: number;
  attachments: number; toolResults: number; visibleOutput: number;
  reasoningOutput?: number;
  providerUsage?: { input?: number; output?: number; cachedInput?: number;
    reasoning?: number; source: string };
}
interface AgentSpeedEvaluationProtocol {
  schemaVersion: 2; id: string; digest: string;
  objective: "model-selection" | "prompt-efficiency" | "workflow-latency";
  taskSuiteRef: ImmutableReference; runnerRef: ImmutableReference;
  taskClassification: { taxonomyRef: ImmutableReference;
    rulesRef: ImmutableReference;
    assignments: { taskCaseRef: ImmutableReference; categoryRef: ImmutableReference;
      matchedRuleRef: ImmutableReference }[];
    eligibleModelsByCategory: { categoryRef: ImmutableReference;
      modelBindingRefs: ImmutableReference[] }[] };
  arms: { armId: string; modelBindingRef: ImmutableReference;
    sourceEvidenceRefs: ImmutableReference[];
    promptCompositionRef: ImmutableReference; toolRegistryRef: ImmutableReference;
    requestParametersDigest: string }[];
  changedFactor: "model-binding" | "prompt-composition" | "workflow";
  pairing: { minimumPairs: number; warmupRuns: number;
    runOrder: "interleaved-paired" | "seeded-randomized-paired";
    cacheStrata: ("cold" | "warm" | "mixed" | "unknown")[] };
  limits: { maxModelRequests: number; maxToolCalls: number;
    maxInputTokens: number; maxOutputTokens: number;
    maxWallDurationMs: number; maxCost?: number; maxConcurrency: number };
  qualityGatesRef: ImmutableReference;
  comparabilityPolicyRef: ImmutableReference;
}
```

`monotonicMs`是同一epoch内以毫秒表示的有限、非负单调值，`resolutionMs`为该采样方法已知的非负时间分辨率。报告用两个同域标记的差值计算毫秒时长并携分辨率/跨域映射误差，不能把未声明频率的原始tick当毫秒。每次模型请求各自记录上下文准备和本地请求队列，避免第二次工具续问把新的准备耗时误归模型。没有入队的直接准入须将queueEntered与admitted记录为同一真实时刻。确未经过某阶段可按实际事件记零，缺少事件证据保持unknown。取消或崩溃记录最后可观察标记和截尾原因，不填造settled。逐请求缓存字段记录冷/热/混合/未知状态、条件引用、证据与可用的provider cached-input用量；已知状态须有条件引用和至少一条可核验证据，unknown须有非空原因，provider token数若报告必须为有限非负整数，不能从请求先后或模型响应文本推断。

该protocol由既有S09评测runner生成，不建立第二个评测服务。V2为新冻结评测使用的严格Schema，缺少`taskClassification`或缓存记录时拒绝；V1只允许按原Schema历史读取，不能用于新评测。每个suite case必须在冻结的分类taxonomy和rules下恰好对应一个category及一个matchedRule；分类规则在运行前固定，不能按模型结果或耗时事后调整。每个category恰好有一条非空允许`modelBindingRefs`集合，所有被评arm必须在该case类别的允许集合内，否则protocol无效。`objective`与`changedFactor`必须一一对应：`model-selection`对应`model-binding`，`prompt-efficiency`对应`prompt-composition`，`workflow-latency`对应`workflow`，不一致时拒绝protocol。`objective=model-selection`时只改变模型绑定，提示词、工具、用例和参数保持相同。`prompt-efficiency`时只改变提示词组合，模型绑定及其他输入保持相同。`workflow-latency`的唯一变化须在执行前列明。每项run关联protocol摘要、分类结果、source evidence、ModelSourceEvidence、PromptSnapshot、ContextSnapshot、AgentTurnTiming、AgentTokenBreakdown、OperationReceipt和实际费用/usage回执。若切换因素超过一个，或任一配对输入漂移，该pair记为not-comparable并保留，不进入提升汇总。

报告按定义直接计算并命名区间。`acceptedToFirstVisibleMs`为firstVisibleContent减accepted，含本地队列、准备和响应等待。`acceptedToFirstToolDispatchMs`为firstToolDispatch减accepted，适用于tool-only和含工具回合。`acceptedToSettledMs`为settled减accepted，记录到权威OperationReceipt稳定结算的后端回合时长。`acceptedToResultVisibleMs`为resultVisible减accepted，记录用户实际看到最终结果的完整回合时长。二者都包含先前的模型与工具往返，显示阶段另列。`contextPreparationMs`为每次请求contextReady减contextPreparationStarted，本地回合排队为admitted减queueEntered，本地模型请求排队为queueExited减queueEntered。每次模型往返为responseCompleted减dispatchStarted，工具准入等待为dispatchStarted减admissionStarted，工具执行结算为receiptSettled减dispatchStarted。provider报告的队列/首token时长按其声明口径单列。并发区间不能简单相加，来源时钟不匹配或任一端点缺失的区间明确unknown。

用户首token指标只统计可见内容，不把隐藏思考token、工具调用参数或空响应chunk算作首个用户结果。每次请求另外报告dispatchStarted到firstResponseByte的网络首字节时长、到firstVisibleTextChunk的可见文字首chunk时长，以及tool-only请求到firstToolCallChunk的工具调用首chunk时长，三种口径分别命名。模型可观察流速以实际可见输出token数除以responseCompleted减firstVisibleTextChunk的秒数计算，同时保存分子、分母与计量来源。单chunk响应或时间分辨率不足导致分母小于等于0时，速率记unknown。只有provider明确给出解码耗时和token数时才可称provider generation tokens/s。工具等待和Provider端到端等待不能冒充模型生成时间。重试、模型续问、工具循环都留在原Attempt的序列，费用与请求数逐项列出。

比较基线和候选前冻结任务集、分类taxonomy与规则、逐case分类、各类允许模型集合、输入/工作区摘要、PromptCompositionManifest、ContextSnapshot、工具schema、模型绑定、生成参数、输出上限、超时、并发数、统计方法及成功断言。相同alias不证明同模型，按模型配置专项的ModelSourceEvidence和EvaluationComparabilityAssessment判定。缓存配对仅在双方都有可核验条件且conditionRef指向同一条件定义，或同一冻结规则明确判定等价时成立；`mixed`还须依照该规则提供一致的组成与顺序证据。任一侧为`unknown`时，即使另一侧也为`unknown`，都不构成缓存匹配，相关pair只保留为描述性观测，不支持模型/提示词速度归因；必要的有效配对数不足时结论为insufficient-evidence。不可观察的provider侧缓存记unknown，不通过额外请求或清缓存猜测。baseline与candidate缓存条件不匹配时只报告观察数据，不归因为提示词或模型速度提升。报告逐run原始区间并给样本数、p50/p95、范围及失败，不能仅报平均值或单次最好值。

速度优化不得突破正确率、引用质量、取消恢复、授权、输出预算和成本门槛。可按预先冻结的任务类别选择已配置模型，例如低歧义只读检索或格式整理可评估低延迟模型，多文件实现、型号/时序推理和跨领域诊断可评估高能力绑定。分类条件、可选模型集合和质量下限须先固定并用同一题集对照，不根据厂商宣传名称直接认定快慢。已派发Attempt不因超时、低分或新模型配置而跨模型重放。更换模型只作用于新的显式Attempt，并受原预算、授权和未知副作用状态约束。

`real-hardware`、`simulation`、`host-benchmark`是不同evidenceKind，不互相转换。固件静态结果用 `static-analysis`，纯夹具用公共 `synthetic`来源标签；类型需统一登记到证据Schema。性能报告保留输入、失败和成本，不默认把完整源代码/波形发给外部模型；使用模型分析遵守项目上下文/知识授权与预算。

### 5.2 PerformancePlan与测量对象

```typescript
interface ImmutableReference { id: string; version: string; digest: string; }
interface FrozenMethodReference extends ImmutableReference { parametersDigest: string; }
interface MetricDefinition {
  id: string;
  name: string;
  domain: "build" | "firmware" | "simulation" | "host" | "agent";
  unit: string;
  direction: "lower" | "higher" | "range";
  source: { adapterId: string; capabilityId: string; version: string; digest: string };
  aggregation: "samples" | "sum" | "min" | "max" | "median" | "p95";
  resolution?: number;
  uncertaintyModel?: FrozenMethodReference;
  required: boolean;
}
interface BaselineFingerprint {
  sourceDigest: string;
  artifactDigest: string;
  environmentDigest: string;
  configurationDigest: string;
  identity:
    | { kind: "host"; machineRef: ImmutableReference; osRef: ImmutableReference;
        cpuRef: ImmutableReference; productRef: ImmutableReference; runtimeRef: ImmutableReference;
        backgroundLoadDigest: string }
    | { kind: "target"; targetId: string; targetIdentityRef: ImmutableReference;
        catalogSnapshotRefs: ImmutableReference[]; boardIdentityRef?: ImmutableReference }
    | { kind: "artifact-only"; analyzerOrToolchainRef: ImmutableReference };
  fixtureIdentity?: string;
  engineModelDigest?: string;
  workloadDigest: string;
  measurementConfigurationDigest: string;
  clockPolicy: string;
}
interface PerformancePlan {
  id: string;
  revision: number;
  projectId: string;
  targetId?: string;
  evidenceKind: "real-hardware" | "simulation" | "host-benchmark" | "static-analysis";
  baseline: BaselineFingerprint;
  candidate: {
    patchDigest?: string;
    configurationDigest: string;
    displaySourceRef?: string;
  } & (
    | { kind: "build"; sourceSnapshot: ImmutableReference; buildPlan: ImmutableReference }
    | { kind: "host-workload"; productManifestRef: ImmutableReference;
        runtimeClosureRef: ImmutableReference; runnerRef: ImmutableReference;
        workloadRef: ImmutableReference; sourceSnapshot?: ImmutableReference }
  );
  hypothesis: string;
  allowedChangeScope: string[];
  experimentalVariables: {
    field: string;             // 如sourceDigest或configuration.optimizationLevel
    baselineValueDigest: string;
    candidateValueDigest: string;
    justification: string;
  }[];
  fixedFingerprintFields: string[];
  metrics: MetricDefinition[];
  correctnessGates: { definition: ImmutableReference; fixture: ImmutableReference; runner: ImmutableReference }[];
  stimuli: ImmutableReference[];
  warmupCount: number;
  repetitionCount: number;
  runOrder: "alternating" | "seeded-randomized" | "explicit";
  seed?: string;
  resetPolicy: FrozenMethodReference;
  cachePolicy: FrozenMethodReference;
  outlierPolicy: { method: FrozenMethodReference; parameters: Record<string, number>; retainRaw: true };
  comparison: { method: FrozenMethodReference; minimumEffect: number; confidenceRule: string; guardBand?: number };
  regressionLimits: { metricId: string; rule: string; value: number }[];
  maxIterations: number;
  maxWallDurationMs: number;
  budgetRef?: string;
  digest: string;
}
```

身份按证据域校验：host-benchmark必须使用baseline.identity.kind=host，绑定实际机器/OS/CPU/产品/runtime/后台负载及workloadDigest，不要求targetId、芯片HardwareTargetIdentity或catalog。real-hardware与simulation必须使用kind=target，计划targetId与identity.targetId一致，绑定精确目标与完整适用catalog；Host身份不能替代硬件/模型身份。static-analysis可用artifact-only绑定源/产物及分析器/工具链；涉及固件目标布局或器件限制的结论必须使用target分支。Host身份或负载漂移使比较不可比/需重新冻结基线，只有预先声明的实验变量可变化。这些分支由严格Schema拒绝混填，不用可选字段绕过必需身份。

`minimumEffect`单位和绝对/相对含义由comparison的版本化schema规定；禁止含糊百分比。`correctnessGates`应包含功能/边界/错误路径和项目已有要求，不能只有“编译成功”。对严格时限系统保留deadline/最坏情况目标，不能靠平均值改善放过最坏延迟退化。测量方法、允许变动字段和回归门槛在看到candidate结果前冻结。

host-benchmark必须使用candidate.kind=host-workload，冻结F13已验证产品manifest、实际runtime闭包、受管runner及workload；baseline的产品/runtime引用与源/产物摘要同样来自其已验证manifest。该分支不提供BuildPlan、不依赖E22 HostTaskPlan、不合成BuildResult；产品需要重新构建时先取得新的已验证包，不能在测量阶段隐式构建。其他证据域保持candidate.kind=build与原BuildPlan/输入证明要求。严格Schema拒绝两分支字段混填，两个产品、runner或负载的实际身份不符均在派发前拒绝；源变更比较另需两方封存源码，不能用可选sourceSnapshot支持无来源的代码优化结论。

计划不可变引用（AP27.06）：freeze按分支将源快照/BuildPlan或产品manifest/runtime闭包/workload，以及门禁定义/runner/夹具、刺激、reset/cache/统计方法及其参数解析为封存内容，按实际摘要验证完整依赖闭包后写入只读版本；displaySourceRef仅供显示，不在执行时重新解析分支。对象同ID/version却摘要不同返回`FrozenDependencyChanged`，缺失返回DependencyUnavailable，不能自动使用当前最新版。方法实现/runner二进制变更同样使旧计划不可执行，保存旧计划供查看。

每轮`ExperimentIterationPlan`固定id/digest、parentPlanRef、iteration、baseline/candidate的分支输入、完整门禁/方法引用、允许变量及批准绑定。可在原任务授权范围内提出新候选，但必须生成新轮次计划；不得原位更新已批准候选。build分支在构建完成后另生成不可变`MeasurementRunPlan`，绑定iterationPlanRef、两方BuildResult/Artifact摘要及功能门禁回执；host-workload分支直接绑定两方已验证产品manifest/runtime闭包、runner/workload摘要与功能门禁回执，然后接受测量批准，不要求固件产物或设备lease。构建输入来源未证明、产品闭包未验证或门禁失败均不能进入对应测量。以上两阶段均使用原有OperationJournal和授权，不创造并行批准真相。

每次 `ExperimentRun`包含id、planDigest、角色baseline/candidate、run序号、实际fingerprint、OperationId、开始/结束单调时钟、执行阶段、原始样本Artifact、汇总值、有效样本数、异常/丢失数、uncertainty、正确性门禁结果、功耗/温度/时钟/缓存等适用条件。`PerformanceEvidence`包含所有run引用、比较方法版本、结果/理由和变更摘要；缺项明确为空及原因，不能用0代表未知指标。

```typescript
interface PerformanceService {
  capabilities(context: { kind: "host"; hostIdentityRef: ImmutableReference } | { kind: "target"; targetId: string } | { kind: "artifact-only"; artifactRef: ImmutableReference }): Promise<MetricDefinition[]>;
  validate(plan: PerformancePlan): Promise<PerformancePlanValidation>;
  freeze(command: CommandEnvelope<{ plan: PerformancePlan }>): Promise<OperationReceipt<ImmutableReference>>;
  preview(plan: PerformancePlan): Promise<CommandPreview>;
  run(command: CommandEnvelope<{ planId: string; digest: string }>):
    Promise<OperationReceipt<PerformanceEvidence>>;
  compare(baselineRunIds: string[], candidateRunIds: string[], planDigest: string):
    Promise<PerformanceComparison>;
  cancel(operationId: string): Promise<OperationReceipt<PerformanceEvidence>>;
  exportReport(evidenceId: string): Promise<ArtifactManifest>;
}
```

动态run通过既有Build/Debug/Measurement/Simulation服务执行；不新增绕过ToolBroker的烧录/总线通道。多仪器与DUT采用公共原子lease-set、fencing与拓扑代际，性能模块只协调。手动改变供电、频率或接线后fingerprint变更，旧授权与可比性重新核对。

### 5.2.1 实机测量步骤与身份屏障

`MeasurementRunPlan`包含role、firmwareArtifactRef、dut/fixture binding、capture配置及workload的不可变引用、capabilityEvidenceRefs、步骤DAG、时间限值和cleanup策略。每步冻结`stepId/kind/dependsOn/payloadDigest/authorizationBinding/childOperationId`，执行前验证无环及下表顺序；childOperationId在dispatch前持久化，重连从原回执恢复。每次重复运行产生新run身份，不能复用上轮armed或capture。

| 阶段 | 前置与权威证据 | 失败/恢复规则 |
|---|---|---|
| acquire / verify-firmware | 获取公共lease-set；核对DUT代际、芯片、实际固件与本轮Artifact，保存firmwareVerificationEvidenceId | 缺证明或仍为旧固件拒绝运行；需要flash时独立预览/批准后执行并再次核对 |
| reset / configure | 按冻结reset策略执行，更新DUT代际并重新取得有效绑定；配置仪器/触发/时钟，记录实际读回 | 不能以旧generation继续；配置未确认不进入armed |
| arm | CaptureSession绑定runId/firmware证明/仪器身份；取得实际armed回执及armGeneration | 接受配置命令不等于armed；不支持就绪确认的适配器不能启用依赖该屏障的短脉冲/延迟实验 |
| start-workload | 所有必需仪器armed后启动负载，保存workloadRunId、childOperationId和触发关联 | 不提前刺激；若启动动作是reset，必须冻结reset后的代际映射和跨reset采集能力，否则该组合拒绝 |
| collect / correlate | 核对captureId、triggerCorrelationId、workloadRunId、采样窗口和当前DUT/仪器代际 | 旧采集、未触发、错误代际、数据不足为insufficient-evidence，不作为有效重复 |
| settle / cleanup | 等待负载、采集、主动输出权威停止，记录全部子操作终态和原始证据 | 只清理本轮拥有资源；停止未知保留占用和interrupted，不继续下一轮 |

固件核验能力由适配器列出实测方法及覆盖范围，例如本轮烧录校验与连续DUT代际、经验证的镜像标识/读取校验；计划中写一个Artifact hash不构成板上身份核验。reset可能切换boot槽或改变运行镜像时需支持reset后的再次核验；无法证明就标不支持该实验。调试暂停、插桩开销和仪器时间同步属于实验条件，不能在baseline/candidate间隐式改变。

`ExperimentRun`追加measurementRunPlanRef、firmwareVerificationEvidenceId、dutGeneration、armedReceiptIds、workloadRunId、triggerCorrelationId、childOperationReceipts及cleanupReceiptIds；`state`区分preparing/arming/running/collecting/settling/completed/failed/interrupted/cancelled。仅有“启动命令成功”不能进入有效采样结论。仪器不支持屏障、回执相关或所需身份核验时在能力矩阵标unavailable，保留可独立使用的被动采集能力，不伪造同步实验支持。

任何一步超时/取消先阻止派发后续步骤，再按冻结策略收尾已启动的负载/采集/输出；未知副作用不自动重放。`FirmwareIdentityUnverified`、`CaptureNotArmed`、`CaptureCorrelationMismatch`分别保留实际原因，均不得进入improved；这些及FrozenDependencyChanged/InputUnproven/VirtualGenerationMismatch/SnapshotInconsistent统一注册为公共错误码。

### 5.3 比较与有效性

默认动态测量至少2次warmup、5次有效重复；资源昂贵或长期实验可在计划中指定其他数量并说明依据。数量本身不保证统计可信，报告显示原始样本/分布、噪声、样本量和方法；不得用5个样本对极端p99给高精度保证。cold-start与warm-cache指标分开定义，不能一边缓存预热另一边清缓存。

baseline/candidate的允许差异仅限计划中的变更。源码/编译选项不同是待测因素；工具链、SDK、CPU频率、输入workload、仪器、仿真模型等控制变量未经声明变化则 `not-comparable`。若目标就是升级编译器，必须把工具链列为实验变量并重跑正确性/兼容性，不能与一般代码优化报告混淆。

结果状态固定为 `improved / regressed / no-measurable-change / not-comparable / insufficient-evidence / correctness-failed / interrupted`。低于冻结minimumEffect、置信/误差区间不能区分或噪声覆盖收益时，不能标improved；测量区间跨功能阈值仍按公共测量契约判证据不足。异常值处理使用冻结方法，原始样本保留，不能测完删掉不利结果。部分必需指标缺失、overflow、丢样、校准过期或时间同步失效均说明对结论的影响。

估计值与实测值分列。静态减少100字节可由同基线产物比较证明；能耗和ISR延迟需要实际采样/计数器证据。模拟器更快、Host构建更快与固件在板上更快分别呈现。不同语言实现需相同业务输入、结果容差和必要资源计费，不能用MicroPython解释器循环与C编译初始化路径对比后发布无条件倍数。

### 5.4 有门禁的优化循环

1. **建立基线。** 固定工程/环境/输入与正确性门禁；运行并保存真实baseline。若门禁本来失败，先修复或记录阻塞，不进行“提速通过”宣传。
2. **定位瓶颈。** 读取map、符号、计数器/trace、测量和代码；标来源、覆盖率和假设。缺能力时生成需要的测量计划，不能伪造热点图。
3. **提出变更。** 记录问题、假设、范围、预期指标、风险和测试。C/C++可涉及算法、复制次数、数据布局、编译/LTO/链接选项；这些是候选，不默认关闭断言、放宽数值语义或去掉同步。Rust保留所有权/并发语义，MicroPython考虑分配/GC/字节码与固件API限制。
4. **隔离应用。** 使用工作树或版本化patch，授权范围内应用；记录before/after摘要。不得自动提交/合并，不能覆盖用户并发编辑。构建配置变化与源码变化同样进入Diff及审查。
5. **先正确性后测量。** 重新构建并通过门禁，再按冻结实验顺序测量baseline/candidate。超时、工具/预算/硬件失败保留实际结果，不降门槛或自动改变workload。
6. **比较并决定。** 展示收益、退化、资源代价、证据级别与限制。未改善可保留候选供审查，或按用户已授权策略撤回本次patch；撤回也校验当前hash，发生冲突提供三方比较，不能hard reset整个工作区。
7. **有界迭代。** 最多maxIterations且受任务时间/模型预算约束；每轮基线选择显式且有谱系，禁止滚动挑最好样本隐藏失败轮次。达到门禁、无进一步改善、预算耗尽、取消或外部受阻都生成报告和下一步。

优化建议涉及fast-math、未定义行为、volatile/atomic、临界区、DMA/cache一致性、栈深、内存对齐、实时优先级和低功耗模式时，需明确功能语义和专门验证；不能以代码短/编译快推断正确。不得杜撰编译器选项、RTOS API或库加速函数；实现任务先核对项目实际固定版本文档/头文件，再生成代码与编译证据。

### 5.5 UI、CLI与失败流程

UI包括环境诊断卡、命令面板、构建任务和诊断、仿真配置/控制、性能实验列表与比较页。性能比较同时展示baseline/candidate身份、代码/配置Diff、样本分布、指标方向、单位、变化区间、正确性门禁、证据kind及可比性原因；只显示一个绿色百分比不合格。不能因为缺硬件把无意义占位图当结果。

CLI复用同一PerformancePlan与OperationId，结构化结果可以导出JSON及可离线浏览报告；命令面板可从报告跳转源码行、编译配置或原始测量。导出含协议版本、方法版本和Artifact摘要，不包含凭据或默认打包全部源码。

| 情况 | 业务状态/处理 |
|---|---|
| baseline本身功能不通过 | correctness-failed；停止比较，保留原失败证据 |
| candidate更快但功能/实时/内存门槛退化 | correctness-failed或regressed；不能“总体更快”掩盖 |
| 编译器参数不存在/目标不支持计数器 | 验证失败，CapabilityUnsupported；不猜替代参数 |
| 基准输入、频率、仪器配置变化 | not-comparable；列变动项，重建计划后重新执行 |
| 样本太少、噪声/误差覆盖收益 | insufficient-evidence或no-measurable-change；不补造精度 |
| USB重连、系统睡眠、计数器溢出、采样丢失 | 受影响run无效或证据不足，保留间隙；按公共设备代际恢复 |
| 预算耗尽/主动取消/应用关闭 | 预算耗尽停止新迭代；显式取消等待停止；普通UI关闭保留任务 |
| 撤回时用户已改同一文件 | SourceChanged；保留双方改动，提供冲突预览 |

## 6. 实例验证、验收与交付记录

本节定义实现时必须运行的实例，不是本轮已经执行。夹具测试、真实工具进程、仿真和真实硬件分别记账；失败/受阻同样保留报告。使用隔离工程副本与测试配置，不修改用户生产SDK选择、真实工程或全局Agent配置。

| 验收ID | 必须实例/失败用例 | 完成证据 |
|---|---|---|
| AP04.04 | 冻结EnvironmentProfile/BuildPlan；中文/空格路径；预览后修改工具/SDK/target/源码；dirty buffer选择；独立子进程环境 | 环境/源快照摘要、PreviewStale/SourceChanged证据；不改全局PATH；有配置/依赖变化必须重生成计划 |
| AP04.05 | 独立build目录与缓存身份；并发configure/build/clean；错误根/联接逃逸清理；旧ELF、构建中源码变化 | 目录lease与产物manifest；无跨target缓存污染、不覆盖用户文件、不隐含烧录/串口/设备动作 |
| AP04.06 | 六类C/C++适配分别固定版本成功/失败/取消/缺许可；LSP与真实编译差异；Rust与MicroPython声明能力/不支持项 | 每类实构建证据和限制，LSP分歧诊断；Rust/MP独立实例能力矩阵，真实设备操作仍需相应设备验收 |
| AP04.07 | Windows标准CMake/ESP-IDF各完成生成头文件→封存保护→编译认证正例；并发A→B→A、短暂头文件、监测溢出、已有写句柄与目录替换反例 | 可实施保护有实际成功/拒绝证据；源与生成输入不漏清单；未证明输入为unknown，零事件/最终hash相同不能认证；非认证产物显式新预览不计验收通过 |
| AP25.01 | slash、palette、按钮、CLI、Agent五入口相同命令生成等价规范化调用 | registry/schema版本、参数与操作结果一致；未知语法不执行 |
| AP25.02 | IME/引号/中文路径/迟到补全、未知参数、插件别名冲突、缺上下文解释 | parser与UI实际交互；补全无扫描/模型/安装/硬件副作用 |
| AP25.03 | 五入口授权/执行/取消同一长构建或仿真；预览后换target、重复点击/重连、无界面缺授权 | 原回执去重、稳定退出码、requested/acknowledged/settled；未知停止不标完成 |
| AP25.04 | 插件定义升级/撤销/卸载、core别名冲突、历史恢复、MCP prompt/skill贡献与权限边界 | 拒绝旧版本Approval与别名覆盖；恢复仅展示旧记录；内容不提升Host工具权限 |
| AP26.01 | 固定STM32模型和ESP QEMU支持矩阵；ESP I²C/错误板型请求 | 支持项真实运行、缺能力启动前拒绝、模型/固件摘要 |
| AP26.02 | 固定本地固件/seed/identity/刺激两次运行并比较；故意改变模型/seed | 复现等级及simulation证据；不污染real-hardware验收 |
| AP26.03 | UI与CLI启动，虚拟串口、GDB断点/step、受支持虚拟刺激/波形 | 图形流程真实数据、端点所有权、symbols匹配；物理探针零调用 |
| AP26.04 | 两个run隔离flash/eFuse；支持的快照保存/恢复、损坏/版本不匹配/中断 | 状态副本/快照manifest与拒绝记录；不支持snapshot如实显示 |
| AP26.05 | Windows独立运行包、缺运行时、端口冲突、ready超时、输出上限、取消、后台重连；reset结果未知时旧UI停止、恢复新claim后旧停止迟到 | 停止独立于revision并排空确切claim，新claim不被误停；固定依赖/端口退出可证，无板可跑且无硬件操作 |
| AP26.06 | reset与旧inject/GDB写入竞争；paused t=1且scheduled t=2时snapshot、取消及恢复；CPU halted但timer继续 | 屏障不等待未来刺激、停止不被屏障阻塞；旧代际拒绝，恢复paused后resume仅应用一次；截面/水位/队列可核对，缺能力明确拒绝 |
| AP27.01 | 有已知正确性门禁的性能计划，baseline失败与未冻结阈值拒绝 | 计划/fingerprint、真实基线及门禁版本 |
| AP27.02 | 静态section/map指标、动态计数/测量、Host构建/交互、模型虚拟指标 | 来源/单位/精度和原始数据；缺能力不填0、不造热点 |
| AP27.03 | 实板同workload重复测量；更换频率/仪器配置、噪声与丢样用例 | 可比性/不确定度/重复样本及失效原因；仿真不能替代实测 |
| AP27.04 | 一次算法或编译配置优化闭环；更快但功能错误、无改善、撤回冲突、预算终止 | 变更前后、正确性门禁、真实实验、每轮谱系与有界停止 |
| AP27.05 | UI/CLI读取同报告；improved/regressed/no-change/not-comparable/insufficient分别展示 | 比较图/JSON一致，evidenceKind醒目，可回看原始样本和失败轮次 |
| AP27.06 | 批准后移动候选分支、修改同ID门禁/夹具/方法实现，再提出下一轮候选 | 旧冻结依赖不被替换；摘要变化拒绝；每轮新计划与实际产物/门禁绑定，完整谱系可追溯 |
| AP27.07 | 板上旧固件、仪器延迟armed、旧capture、未相关触发、步骤间reset、取消且输出停止未知 | 固件核验→armed→负载→有效采集顺序可证；无屏障能力不支持该实验；失败不计有效样本或提速，收尾保留未知占用 |

测试材料建议含最小STM32 CMake工程、ESP-IDF启动/串口样例、PlatformIO多env、独立的CubeIDE/Keil/IAR小工程、Rust no_std样例、MicroPython版本差异样例；模板与vendor代码来源/许可固定。尚无真实板卡或商业工具时先完成可独立验证的命令/解析/产物流程，记录外部依赖，不把全部后续工作停在等待硬件，也不把硬件项改名为模拟已通过。

实现PR需交付DTO/Schema和错误注册、实际适配文件清单、锁版本与许可、实例工程和测试、运行结果/限制、UI截图、故障恢复证据。状态回填[验收矩阵](../../AGENT-PLATFORM-ACCEPTANCE.md)与 `docs/IMPLEMENTATION.md`，依赖版本与可复现命令回填[参考记录](2026-12-05-agent-platform-references.md)。所有能力以实例结果验收，不以界面出现按钮或写出接口签名计完成。
