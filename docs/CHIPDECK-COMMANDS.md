# Embit 命令手册

当前预览版的 model.manage、task.status、task.cancel 只支持本机存储。显式指定 --workspace 时返回 CapabilityUnavailable，避免将本机配置或任务误当作指定工作区的数据。

Convia 的芯舟候选检查只对用户选定的包执行 `--version`、`help --command model.manage` 和 `help --command task.status`。帮助可达性不证明工作区路由、配置读写或任务回执可用。两端不共享配置数据库。

KiCad 单页检查使用文件内容生成临时版本 1。比较两次结果时，请核对 sourceDigest 和 contextDigest。使用 --ref U1 --json 可查看各引脚的电气类型、内嵌库摘要和定义行。缺库、隐藏引脚或映射冲突会保留为未知。Agent 的 project_read 默认提供同一份摘要，指定 startLine 和 endLine 可读原文。摘要和位号查询各限 24 KiB，超限时会标记 truncated，候选和对应来源一起省略。

独立运行 `embit command hardware.inspect --path ngspice.log --format markdown` 可将中文报告输出到标准输出。KiCad 的 .erc.json 同样支持该格式。将输出保存为 UTF-8 的 .md 文件后可交给本地阅读器。此选项与 --json 互斥。Convia 预检不会执行该业务命令。

2026-12-08 用户确认产品名为 **Embit**，业务CLI统一使用 `embit`，安装包、帮助与命令示例使用同名入口。旧名称仅供明确的兼容读取和历史追溯，不能成为新入口默认值；内部历史schema标识与文档源路径仍按原协议和来源核对。

这是待实现产品的完整命令约定，当前仓库尚未提供可用的`embit`发行命令。安装后的实际清单以`embit --help`和应用帮助为准。参数/权限权威见[命令专项](superpowers/specs/2026-12-05-commands-build-simulation-performance.md)，品牌与帮助结构见[品牌规范](superpowers/specs/2026-12-05-chipdeck-brand-commands.md)。下列`<id>`等为需替换的占位值，例子未执行。

安装Embit本身使用独立的Windows x64命令行安装器`Embit-<version>-windows-x64-bootstrap.exe`，同样属于待交付产品；它在尚未安装应用时也应能查帮助、交互或无TTY安装。安装参数、退出码、在线/离线包、升级/卸载及恢复说明集中在[INSTALL](INSTALL.md)和[发行专项§3.2](superpowers/specs/2026-12-05-github-distribution.md)。本手册以下为安装后工作台的业务命令，不能拿其help证明bootstrap已经实现；安装bootstrap也不作为slash/Agent工具隐式开放。首次机器协调预置由setup/bootstrap在同一安装流程中展示范围并通过一次受限UAC授权完成；安装器随后自动回到原用户上下文。未预置状态可由同一安装apply处理，工作台自身不提权；用户不直接执行authority管理命令。`authority plan/apply/status/repair`属于独立预置入口，中文帮助/权限和恢复按INSTALL执行，不注册为业务slash或Agent工具，也不因普通plan/apply而自动触发。

本手册与运行时注册表共用同一份中文释义来源：斜杠命令、命令面板、帮助页与`embit --help`/`help --command`显示的summary、逐参数说明、示例标题/预期、前置、副作用、输出、取消与错误含义/恢复都是中文，`commandId`、别名、flag、错误码、路径和型号保持原样不翻译。缺任一中文释义的命令（含扩展贡献）按品牌规范§3返回InvalidCommandDefinition，不进入可执行注册表；手册条目缺中文或与注册表不一致属文档缺陷，不能替代注册表的中文释义。

## 1. 三种入口，同一执行结果

- 对话输入`/build ...`：适合研发中直接操作；开头`//`表示普通文本的斜杠。
- 命令面板/菜单：适合搜索、查看参数说明和生成预览；复杂配置打开结构化表单。
- 终端输入`embit command embedded.build ... --json`：适合脚本和流水线，调用与UI相同服务。

slash只接受`/别名 --参数 值`，无未声明位置参数。引号保留空格，反斜杠不转义；`--flag=value`等价于`--flag value`；相同引号重复两次表示引号字面值。不执行管道、反引号、`$()`或环境变量展开，未知命令不回退shell。示例：`/open --path "D:\固件项目\控制板"`。应用内`/help --command embedded.build`查询详情，CLI等价`embit help --command embedded.build`。

CLI通用`--workspace <id>`、`--project <id>`、`--worktree <id>`、`--session <id>`、`--task-run <id>`、`--attempt <id>`绑定实际上下文；服务独立校验当前调用者可访问性。与业务参数中的同类身份必须一致，冲突拒绝。worktree须属于冻结工程并与源码上下文相符，不能猜当前目录或最近工作树。无UI缺必需上下文时返回InvalidInput，不猜最近工程/集合。`--json`输出结构化OperationReceipt/查询结果；诊断在stderr，不能混入stdout JSON。身份、秘密和真实设备绑定从受控选择器/配置得到，不把凭据填进命令行。

写入/执行命令先预览目标和副作用，复用用户已授权的相同范围；缺新授权时返回预览和退出码3，不在无人终端无限等待。`--input-file <path> --preview`读取受控本地UTF-8 JSON、按当前action的schema验证，封存允许的内容引用后生成领域计划及外层CommandPreview；propose仅冻结MemoryProposal，不创建变更计划。预览可保存受控内容/计划缓存，但不调用记忆写入、模型或硬件动作。文件读取/编码/schema失败保留原文件，只给字段位置和脱敏诊断，不回显正文或凭据；JSON内路径/URL不自动打开。

执行使用`--preview-id <id> --preview-digest <digest>`；已有范围授权不足时才加`--approval <id>`。服务解引用冻结DTO/领域计划，并核对type/action/上下文/权限，外层与内层复用一次授权和同一操作，不重复弹窗。执行不接受新input-file或plan/digest覆盖；更改参数须新预览。只读命令无需预览控制参数。领域计划不是授权，拿revise计划执行forget、跨项目换plan或改digest都拒绝。

`--operation-id <UUID>`是本次调用的幂等身份；`--operation <id>`是status/cancel的目标，两者不同。首次执行请求发送前，CLI将冻结请求的受控Artifact引用、原摘要/授权绑定及根/身份信息原子保存到`%LOCALAPPDATA%\Embit\ClientSubmissions\<rootIdentityDigest>\<operationId>.json`，并在stderr显示恢复ID；保存失败不执行。不含令牌/完整环境/原输入正文，记录不是执行状态真相。响应丢失后用`embit command <原commandId> --operation-id <原ID> --json`查询/恢复原提交，先加载冻结文件，不能重读输入文件、重新prepare或生成新digest。携带新业务参数/新批准覆盖旧ID会拒绝；本地文件缺失时先查服务，已有操作仅返回原状态，服务不可达则受阻。详细冻结与首次ID规则见命令专项§2.5。

## 2. 内置命令与全部业务参数

表中`?`表示可选；无`?`为必需，条件必需参数在下一节说明。没有写出的默认值不由执行者猜测。profile/config/artifact等ID来自当前工程配置和已验证产物，不是随意shell路径。v1规范flag绑定如下，同一property不得在不同入口换名。

| 规范ID / 斜杠 | 参数与说明 | 返回内容 / 副作用 |
|---|---|---|
| `project.open` / `/open` | `--path`工程目录 | 工程ID与识别候选；记录关联，不执行项目脚本 |
| `project.select-target` / `/target` | `--target`已有TargetId | 后续操作目标revision；正在执行的目标保持冻结 |
| `session.select-model` / `/model` | `--binding`模型绑定ID；`--session?`默认当前会话 | 模型配置预览/新revision；在途请求不切路由、不重放 |
| `session.mode` / `/mode` | `--action query\|apply`；显式`--session`上下文；apply的typed输入见下表 | 查询或预览/应用后续工作模式；不直接运行模型/工具，不改变在途操作 |
| `session.resume` / `/resume` | `--session`会话ID；可选`--mode`、`--domain`、可重复`--skill`（与`agent run`同义，默认ask） | 兼容性/权限检查及恢复回执；非法选择在冻结前exit 2；不重放未知工具 |
| `environment.inspect` / `/env` | `--profile`环境配置ID | 已有工具版本/缺项快照；不自动安装或执行探测 |
| `hardware.inspect` / `/hardware` | `--path board.erc.json` | 读取 KiCad ERC v1 报告，显示错误、警告、忽略检查数以及前 100 条问题的图页和对象。Agent 读取完整报告时也展示这些信息。报告与当前工程是否匹配仍需核对。 |
| `hardware.inspect` / `/hardware` | `--path ngspice.log` | 显示直流工作点温度、节点电压和支路电流。--json 保留单位、行号和摘要。Agent 读取项目内完整且未截断的日志可取得同一组模拟值。本地日志来源未核验，不能充当实测证据。 |
| `hardware.inspect` / `/hardware` | `--path` 指定 KiCad 网表、单页原理图或立创专业版 1.x 单文件文本（.esch / .epcb），可选 `--ref U1` | KiCad 单页可给出功能候选。立创 SCH 读取符号、位号和导线标签，PCB 读取封装引用和显式焊盘网络，均标为 partial。压缩工程需先解包。--json 可查看来源摘要和行号 |
| `hardware.review` / `/review` | `--request`只读审核请求 JSON 绝对路径（history/current） | 逐边审核历史/当前断言的结构化回执（assertionRevision/contextRevision/authorityEpoch）；写入（decide/withdraw）需 Host authority 证明 reviewer/epoch，当前 CLI 以 PermissionDenied 失败关闭 |
| `embedded.configure` / `/configure` | `--profile`环境配置；`--config`已保存配置ID | BuildPlan与配置产物；可运行工程配置脚本，需process范围 |
| `embedded.build` / `/build` | 单构建：`--profile --configuration --intent`（incremental或rebuild）；多组件：`--input-file <SystemBuildRequest输入> --preview`；两分支互斥 | BuildResult或SystemBuildSet逐组件回执、诊断与manifest；执行编译进程，不隐式烧录 |
| `embedded.clean` / `/clean` | `--directory`适配器登记的buildDirectoryId | 清理回执；只删除已核对属于适配器的生成目录 |
| `embedded.test` / `/test` | `--profile`测试配置；`--filter?`按适配器声明过滤表达式，省略为该配置全部用例 | 测试结果/证据；profile明确host、simulation或hardware以及资源范围 |
| `embedded.flash` / `/flash` | `--artifact`固件ID；`--device`设备绑定ID | 实际烧录/校验回执；写设备，绑定芯片/固件/偏移/lease |
| `embedded.monitor` / `/monitor` | `--profile`串口/虚拟控制台配置 | 控制台会话；连接占用端口，不自动发送数据 |
| `debug.start` / `/debug` | `--profile`调试配置；`--artifact`符号/固件ID | DebugSession；attach/launch/reset/download影响须在预览中明确 |
| `simulation.start` / `/sim`，别名`/simulate` | `--profile`仿真配置；`--artifact`固件ID | 虚拟会话及引擎/模型来源；不因不支持而自动改用真实硬件 |
| `measurement.capture` / `/capture` | `--profile`采集配置 | CaptureArtifact/实际仪器信息；使用预览的通道、时限和触发配置 |
| `performance.plan` / `/perf` | `--profile`性能配置；`--candidate`不可变候选引用 | PerformancePlan预览；此命令不直接启动优化/板上实验 |
| `task.status` / `/status` | `--operation`或`--task`二选一 | 权威运行/等待/取消/终态；不从日志猜测结果 |
| `task.cancel` / `/cancel` | `--operation`要停止的操作ID | 取消进度和最终回执；父任务涵盖TaskRunTree中所属子任务 |
| `extension.mcp` / `/mcp` | `--action`为list/status/connect/disconnect/prompt/login/reauthenticate/logout/discover；按action提供`--server?`等输入，结构化授权/发现输入走typed input-file | 连接状态、登录/重授权/登出计划或目录发现回执；凭据与OAuth材料不进CLI参数/文件，登录和目录刷新执行均经显式预览及S02 Egress |
| `extension.skill` / `/skill` | `--action`为list/inspect/load/unload/enable/disable；`--id? --version? --scope?`按下表条件 | 固定版本说明、会话选择或启停配置；加载文本不授予脚本权限 |
| `extension.plugin` / `/plugin` | `--action`为list/inspect/enable/disable；`--id?`、`--scope?` | 插件状态/变更预览；启用可信代码须显示执行边界 |
| `memory.manage` / `/memory` | `--action`见下一节；`--id?`、`--query?`、`--scope?`、`--collection?`、`--plan?`、`--digest?`；结构化输入用外层`--input-file` | 记忆查询、候选或变更/导出预览；跨项目共享不改变来源访问权 |
| `system.manage` / `/system` | `--action`为inspect/validate/configure/deploy/diagnose/test/export；结构化输入用外层`--input-file`，计划条件见下一节 | 系统图、配置/资源检查、部署、运行证据与导出；各action显示实际副作用，服务在E18–E20实现 |
| `knowledge.manage` / `/knowledge` | `--action`为status/check/accept/policy/research；status可带`--policy? --cursor? --limit?`，其他动作使用typed input-file | 本地维护状态、检查来源、接收候选、维护策略与免费资料研究；检查/研究不会自动接收生效 |
| `engineering.choose` / `/choose` | `--action`为prepare/evaluate/record/adopt；各动作使用typed input-file | 方案预览、实际评测、保存决定、采用预览；prepare/adopt不执行安装或源码修改 |
| `project.files` / `/files` | `--action`为list/inspect/dependencies/impact/pack/rules/ownership；list可带`--category? --cursor? --limit?`，其余用typed input-file | 文件分类、依赖/影响查询、上下文包与归属预览；只有rules修改分类配置 |
| `model.manage` / `/models` | `--action` 为 list/inspect/validate/effective/draft/test/publish/rollback/bind-role。结构化输入见下一节 | 管理直连模型配置、分阶段探测、发布、回滚和角色绑定。`/model` 选择当前会话使用的绑定 |
| `project.integrate` / `/integrate` | `--action`为list/inspect/scan/candidates/attach/export/import-manifest | 分阶段接入现有工程/集合、查看候选及导出元数据，源目录保持原位 |
| `project.task` / `/project-task` | `--action inspect\|run`，typed输入见下表 | 受管Python/Node/C主机测试与文档出版；计划明确输入、环境、时限和产物 |
| `command.help` / `/help` | `--command?`规范ID或唯一别名，省略为目录 | 当前注册版本的说明/示例/可用性；无模型、无设备也可查询 |

## 3. 扩展与记忆的动作参数

E10新增资源命令的完整字段/权限/失败语义以[资源专项§2–7](superpowers/specs/2026-12-05-agent-resource-access.md)为准：`device.resource`（`/resource`）提供list/inspect/prepare/open/capture/read/subscribe/unsubscribe/send/reconfigure/close/export；`host.network`（`/network`）提供status/prepare/scan/connect/disconnect。使用同一外层typed input-file与preview-id/digest执行，prepare不打开端口/扫描，实际动作注册后才出现在可执行目录。帮助明确串口控制线、peer/网卡、读写/外发范围、上限/取消和unknown不重放；Wi-Fi密码仅凭据引用，unsubscribe只释放本订阅、停止捕获用原操作cancel。这些为待实现定义，不是当前可运行命令。

| 命令/action | 必需与互斥规则 | 用途与边界 |
|---|---|---|
| mode/query | 显式`--session`；不接input-file/plan/digest/preview/approval | 本地同水位模式/能力快照；旧会话缺绑定显示未知，不猜最近会话 |
| mode/apply | `--input-file <SessionModeChangeRequest输入> --preview`，或SessionModeChangePlan的`--plan --digest --preview`，两种互斥 | 冻结session/mode revision、定义/策略/环境/限额；执行只preview-id/digest，配置变化不运行模型/工具 |
| mcp/list | 不接受server/prompt/arguments | 列已配置且可见服务器，不自动连接 |
| mcp/status、connect、disconnect | `--server`必需；其余不接受 | 查看/建立/结束受管连接；工具调用仍走工具批准 |
| mcp/prompt | `--server --prompt`必需；`--arguments`为符合该prompt schema的JSON对象，省略为`{}` | 展开并核对来源，不把MCP内容当系统权限 |
| mcp/login、reauthenticate | `--input-file <McpAuthenticationRequest输入> --preview`，或服务返回的同类计划`--plan --digest --preview`；执行只接受原`--preview-id --preview-digest --operation-id` | 用户针对单一server明确发起。预览冻结server/origin/resource/scope/SID/credential前态与Egress目的；执行才打开系统浏览器并按S05支持的回调流程继续。输入不含密码、token、authorization code、state或PKCE verifier；这些只由S05/S02短期受保护状态和CredentialService处理 |
| mcp/logout | `--input-file <McpLogoutRequest输入> --preview`或同一类型计划`--plan --digest --preview`；执行只接受原preview-id/digest/operation-id | 先关闭原CredentialRef的新派发，再按用户预览请求远端revoke；分别回报本地关闭与issuer撤销结果，断线/unknown沿原OperationId查询 |
| mcp/discover | `--input-file <McpDiscoveryRequest输入> --preview`或同一类型计划`--plan --digest --preview`；执行只接受原preview-id/digest/operation-id | 绑定一个server与transport revision；preview列出连接/刷新所需Egress目的与能力，执行才联网。完整分页/Schema校验后发布catalogRevision；刷新失败不得继续使用stale缓存派发 |
| skill/list | 不接受id/version | 列可见已安装版本 |
| skill/inspect | `--id --version`必需；拒绝scope和写控制参数 | 只读检查固定可信内容；缺版本拒绝，不随latest漂移 |
| skill/load、unload | `--id --version`及明确session上下文；scope不得提供；先preview再preview-id/digest执行 | 配置下次prepare的会话选择/移出，不重写已发送快照，不执行正文/脚本 |
| skill/enable、disable | `--id --version --scope global\|project\|session`及对应已授权上下文；先preview再执行 | 修改原store作用域绑定；禁用优先于模式默认，不触碰用户全局Pi目录 |
| plugin/list | 不接受id/scope | 列安装/启用及可用性 |
| plugin/inspect | `--id`必需 | 查看manifest/来源/版本/权限 |
| plugin/enable、disable | `--id --scope`必需；scope为登记的project/workspace上下文 | 生成/执行冻结变更；安装升级走独立包流程 |
| memory/list | `--scope?`只在已给project时默认project；shared-collection另需`--collection` | 有界分页，只列当前可见摘要，不跨项目全库搜索 |
| memory/search | `--query`必需；scope/collection条件同list | 先权限过滤再相关性排序，显示来源、适用对象和失效状态 |
| memory/inspect | `--id`必需，服务解析当前允许的MemoryVersionRef | 查看版本、证据、来源、共享与历史；不可见条目不泄漏标题 |
| memory/propose | `--input-file <MemoryProposal输入> --preview`；GUI收集同一DTO；不接受plan/digest | 只生成外层冻结预览，执行才调用propose保存candidate，不直接激活推断 |
| memory/feedback | `--input-file <MemoryFeedbackRequest输入> --preview`；不接受plan/digest | 绑定原recallSnapshotId/digest及相应id/version，只记录反馈，不自动改事实/权重；纠正仍另走revise/retract |
| memory/confirm、revise、retract、share、forget、import | `--input-file <MemoryChangeRequest输入> --preview`，或已有`--plan --digest --preview`；两种互斥 | 生成/核对action一致的MemoryChangePlan及外层预览；执行只用preview-id/preview-digest，不只给ID跳过版本检查 |
| memory/export | `--input-file <MemoryExportRequest输入> --preview`，或已有`--plan --digest --preview` | 生成/核对MemoryExportPlan及外层预览；执行时重验当前权限，不默认含原聊天/凭据 |
| system/inspect、validate、diagnose | `--input-file`分别为SystemInspectRequest、SystemGraphValidationRequest、SystemDiagnosisRequest；不接受plan/digest | 只读声明、现有系统图或封存证据；不隐式连SSH、运行配置或收费模型 |
| system/configure | `--input-file <SystemConfigurationRequest输入> --preview`，或已有`--plan --digest --preview` | SystemConfigurationPlan的generator-preview只在staging生成；新change-preview须新预览/操作才应用Diff，不能一次生成并覆盖工程 |
| system/deploy | `--input-file <DeploymentRequest输入> --preview`，或已有`--plan --digest --preview` | SystemDeploymentPlan冻结实际目标、产物、部署方法和恢复前提；断线查询原操作，不重复部署 |
| system/test | `--input-file <SystemValidationRequest输入> --preview`，或已有`--plan --digest --preview` | SystemValidationPlan冻结目标、步骤、刺激和cleanup；依声明能力执行并关联本轮boot/build身份 |
| system/export | `--input-file <SystemEvidenceExportRequest输入> --preview`，或已有`--plan --digest --preview` | SystemEvidenceExportPlan冻结证据/来源范围与受控本地目的地、覆盖前态及容量；写Artifact或工作区文件，不启动硬件/模型/网络 |
| knowledge/status | 只接受`--policy? --cursor? --limit?`；limit默认20，范围1..100；不接受input-file/plan/digest | 有界listRefreshRuns和当前授权摘要；不联网检查 |
| knowledge/check | `--input-file <KnowledgeRefreshCheckRequest输入> --preview` | 冻结policyId/expectedPolicyRevision与下载范围，执行才checkUpdates；调度水位由服务生成 |
| knowledge/policy | `--input-file <KnowledgeRefreshPolicyRequest输入> --preview` | 创建省略policyId且expectedRevision=0；修改绑定现id/revision；执行才保存策略 |
| knowledge/accept | `--input-file <KnowledgeAcceptanceRequest输入> --preview`，或同根`--plan --digest --preview` | 核对候选id/revision/digest及策略版本，生成KnowledgeAcceptancePlan；执行才接收候选 |
| knowledge/research | `--input-file <ResearchRequest输入> --preview`，或同根ResearchPlan的`--plan --digest --preview` | prepareResearch零网络；执行才按有界ResearchPlan查询免费/缓存资料，查询外发需research用途权限，不能借用chat授权 |
| choose/prepare、adopt | `--input-file`分别为DecisionPrepareRequest、DecisionAdoptionRequest，必须`--preview` | 仅返回方案/采用预览；拒绝execute和approval，不安装/改代码，不把清单当执行授权 |
| choose/evaluate | `--input-file <DecisionEvaluationRequest输入> --preview` | 冻结决定id/revision/digest、方法/fixture/允许实验和预算，执行实际评测并保存原回执 |
| choose/record | `--input-file <DecisionRecordRequest输入> --preview` | 冻结选择/理由/当前证据，执行保存决定；缺必需证据拒绝，不虚构新领域计划 |
| files/list | `--category? --cursor? --limit?`；limit默认100，范围1..500，不接受input-file | 当前合法分类快照的有界查询；category为source/config/generated/vendor/test/docs/asset/evidence/secret/unknown，名称不能越过读取范围 |
| files/inspect、dependencies、impact | `--input-file`分别为FileInspectionRequest、FileDependencyQuery、FileImpactRequest；不要求preview | 同graph/工程/工作树的本地查询，不执行脚本或模型；依赖/影响深度0..8，分页1..500 |
| files/pack、ownership | `--input-file`分别为ContextPackRequest、OwnershipRequest，必须`--preview` | 仅返回FileContextPack/OwnershipManifest；有限大小/深度且绑定revision，不授予代码写入权，拒绝execute/approval |
| files/rules | `--input-file <FileClassificationRuleRequest输入> --preview` | FileClassificationRulePlan冻结规则与expectedRevision；执行CAS更新配置，不安装或改源码；不接受plan/digest快捷 |
| models/list、inspect | list的`--cursor? --limit?`（默认50，1..200）；inspect的`--id --revision?`，缺revision为当前发布版；不接input-file/plan | 本地读取当前授权配置，不连接模型 |
| models/validate、effective | `--input-file`分别为ModelConfigurationDraftRequest、ModelSelectionRequest；不要求preview | 本地参数/schema校验或实际继承/能力/预算预览；不是已测试成功 |
| models/draft、publish、rollback、bind-role | `--input-file <ModelConfigurationChangeRequest输入> --preview`，或匹配类型/动作的`--plan --digest --preview` | ModelConfigurationChangePlan冻结CAS变更；draft映射领域save-draft；不启动模型，回滚不恢复撤权 |
| models/test | `--input-file <ModelProbeRequest输入> --preview`，或ModelProbePlan的`--plan --digest --preview` | 明确connect/list/stream/tool/多模态/cancel等实际阶段及费用/外发范围；执行只preview-id/digest，不暗中跑全部收费阶段 |
| integrate/list、inspect、candidates | list的`--cursor? --limit?`默认50/1..200；其余`--inventory-id --digest` | 有界读取既有盘点/组与候选，不扫描磁盘、不执行工具 |
| integrate/scan、import-manifest | `--input-file`分别为LocalProjectInventoryRequest、ProjectIntegrationManifestRequest；无需preview | 明确读取范围内盘点或解析元数据；清单导入后仍须选择实际路径/授权再scan，不恢复旧权限 |
| integrate/attach、export | `--input-file`分别为ProjectIntegrationRequest、ProjectIntegrationExportRequest加`--preview`，或正确kind/action的`--plan --digest --preview` | ProjectIntegrationPlan只注册引用；ProjectIntegrationExportPlan导出可重绑元数据，秘密/正文/旧授权不打包；执行用preview-id/preview-digest |
| project-task/inspect | `--input-file <HostTaskInspectRequest输入>`，无需preview | 看已登记profile/plan/操作，不自动调用版本探测 |
| project-task/run | `--input-file <HostTaskRequest输入> --preview`，或HostTaskPlan的`--plan --digest --preview` | 受管步骤/argv、输入/输出、环境与网络范围冻结；执行用preview-id/preview-digest，取消/恢复沿原operation |

记忆scope统一为`working|session|project|user|shared-collection`。working需明确task-run/attempt，session需sessionId，project需projectId并由服务解析lineage，user绑定当前root/principal；shared-collection必须`--collection <id>`，其他scope不得带collection。缺上下文拒绝，不选最近使用对象；写入scope以请求/计划冻结值为准，命令选择器必须一致，字符串不扩大权限。

结构化输入文件格式为`{schemaVersion:1, requestType, request}`；requestType严格使用上述对应类型，字段由同版帮助/schema说明。允许的ContentRef位置可提供`{kind:"inline-text",text,mimeType:"text/plain"}`，显式preview才经ContentService封存，不能用任意路径代替引用。confirm等请求的action须与CLI一致，已有plan须同type/action/root/项目/集合和来源权限。feedback的wrong-fact/wrong-context/not-useful需原快照中的recordRef，missing-needed可不带；服务不把旧反馈挪到当前版本，也不把反馈当事实修订。没有模型时仍可手工记忆、本地浏览/遗忘/导出；自动抽取与embedding缺失明确降级。完整类型见[记忆专项](superpowers/specs/2026-12-05-agent-platform-memory.md)，不能以备份导入重新激活已遗忘条目。

系统请求类型见[系统集成专项](superpowers/specs/2026-12-05-embedded-system-integration.md)§3.1/§11；configure/deploy/test/export执行仍使用外层preview-id/preview-digest，不直接拿plan跳过命令预览。构建复用/build，状态/取消复用/status和/cancel；证据导出用/system --action export，目的地为受控Artifact或工作区路径，外部发送另走已有Egress流程。需要新日志/测量时明确创建test计划，diagnose只分析已有证据。服务和帮助按各action校验条件与权限，不为只读inspect要求部署授权。

多组件构建的SystemBuildRequest可提供已冻结`buildSetRef`，或提供`configurationPlanRef/configurationAppliedReceiptRef`并显式三选一：已有`executorRef`、所有构建单元共用的本地已验证`localEnvironmentRef`，或`localEnvironmentBindings`逐单元的`buildId/environmentRef`映射。buildId由成功配置应用回执的buildTargets公开提供，不能猜内部ID；同Host不同domain即使共享组件，也可使用各自已验证环境。本地分支在preview核对配置计划/应用回执及其新图/构建单元目录，由原环境服务/认证Host生产local-host执行器引用，再从已应用配置生成集合；不要求WSL/SSH/helper，也不能用普通环境引用冒充executorRef。上述来源严格互斥，不用profile/configuration/intent重新拼集合。外层preview封存归一后的FrozenSystemBuildRequest及全部子BuildPlan、来源/目标/executor，执行统一preview-id/preview-digest，不在执行时重建集合；状态与取消覆盖该集合所属子操作。集合和配置发生变化必须新预览，不能换其中一个domain后继续旧请求。

知识维护和选型的完整DTO见[专项§3.1/§10](superpowers/specs/2026-12-05-knowledge-maintenance-selection.md)。knowledge/accept与research各接受自己类型的现成plan；check/policy/evaluate/record仅冻结DTO，再用preview-id/preview-digest执行。prepare/adopt只生成预览，即使已有批准也不能execute；采用后的安装/ChangeSet/构建仍走原服务。模型、下载和真实测量权限来自冻结评测范围，不能因为“选型”而放开所有网络或设备。research的query也是外发内容，cache-only不联网，免费网页不代表模型费用为零；研究证据进入知识/记忆/skill仍分别走原流程。

文件依赖命令的字段见[文件依赖分类专项§7](superpowers/specs/2026-12-05-file-dependency-context.md)，graphRef必须与外层root/project/worktree一致，依赖边类型为include/import/build/generates/configures/links/runtime/data/ref。所有files动作都拒绝plan/digest快捷；只有rules的外层预览可执行，pack/ownership只是有摘要的候选清单。ownership可用proposedCreatePaths规划新文件，但必须核对parentPhysicalIdentityRef和expectedAbsent:true，不在预览时创建。查询/上下文包明确截断和unknown，不能因缺边就声称文件无依赖。

模型配置完整类型见[模型配置专项](superpowers/specs/2026-12-05-model-configuration.md)。新建草稿允许typed配置候选，ID/revision由服务生成；秘密只引用CredentialRef。参数区分inherit/omit/explicit，具体provider不支持时拒绝，不静默丢字段。角色升级、新endpoint和探测按当前账号/外发/预算授权；发布只影响新请求，在途仍用原模型/参数/tokenizer，响应未知不自动fallback重放。

首次配置直连模型时，`models/draft` 保存协议、API 地址、模型及凭据引用，回执返回 `configurationRef`。`models/test` 使用该引用探测明确选择的阶段，`models/publish` 核对同一配置及探测证据后发布。草稿探测的授权只覆盖所选阶段。每一动作先预览，再使用 `preview-id` 和 `preview-digest` 执行。按各自的 `OperationId` 恢复。

工作模式见[模式专项](superpowers/specs/2026-12-05-agent-modes.md)：ask问答、plan规划、build开发、review审查、debug排障、research资料研究、learn嵌入式/项目开发学习、integration集成、optimize优化。它们与执行策略suggest/preview-then-execute/within-grant-auto、local/simulation/hardware及显式多目标、布局预设和模型角色分别设置。plan可保存受控计划但不改工程，review默认只读不自动修/提交；自动执行必须有调用/费用/时间/修复轮数和无进展停止上限。缺专业adapter仅对应能力不可用，仍可做合法本地查询。

mode/apply输入外壳的requestType固定SessionModeChangeRequest，sessionId须与外层`--session`一致；expectedSessionRevision/expectedModeRevision、definitionRef及目标/限额均来自当前可见服务对象，不能自行填“已授权”。新会话默认ask+suggest+local；旧历史缺绑定以modeRevision=0预览首次选择，不改写旧Attempt。先派发操作保留原模式/模型/目标和回执，旧未派发工具/队列需复核；切换不等于取消原任务，停止仍用/cancel。已有授权可复用，恢复原OperationId不重复更新模式或发送模型。

帮助和补全只显示当前实现且允许的候选，接受文本时保留为草稿。重复参数、查询携带写参数、同时传入 input-file 和 plan，或会话、角色、环境冲突时，保留原稿并给出字段说明。模型命令覆盖 Embit 自身的直连配置、探测、角色绑定及预算。New API 和 CCS 管理迁移、其他 Agent 登录来源接管、模型监听和协议转发已移出命令范围。工作区迁移预览列出用户移出项及原值位置。项目开发所需资料、测试和工程文档按明确选择接入。

## 4. 常见工作流示例

```text
/open --path "D:\工程\STM32 控制板"
/target --target stm32-main
/env --profile arm-gcc-debug
/build --profile arm-gcc-debug --configuration Debug --intent incremental
/status --operation <返回的操作ID>
/cancel --operation <要取消的操作ID>
```

先检查项目/目标/环境，再构建；若缺工具链，点击缺项诊断，不把失败构建当安装指令。产物出现后，烧录还需要明确设备绑定：

```text
/flash --artifact <已验证固件ID> --device <已核对的板卡绑定ID>
/monitor --profile board-uart
/debug --profile board-swd --artifact <同版ELF产物ID>
/sim --profile stm32f4-renode --artifact <适配该模型的固件ID>
/capture --profile i2c-logic-analyzer
/perf --profile latency-baseline --candidate <不可变候选引用>
```

上述profile名称是示例，须以本机受支持工具/板型/仪器实际配置为准；仿真通过不能替代电气时序和实板性能证据。调试暂停/继续/单步、波形刺激、性能实验执行经同一命令注册体系贡献；未定义的斜杠别名不得由模型猜造，使用实际帮助中的已注册操作。

```text
/mode --action query --session <会话ID>
/model --binding <已有模型绑定ID>
/resume --session <会话ID>
/mcp --action status --server <服务器ID>
/skill --action inspect --id embedded-review --version <已安装版本>
/memory --action search --query "DMA 缓存一致性" --scope project
/help --command memory.manage
/help --command system.manage
/help --command knowledge.manage
/help --command engineering.choose
/help --command project.files
/help --command model.manage
/help --command session.mode
embit command embedded.build --workspace <工作区ID> --project <工程ID> --profile arm-gcc-debug --configuration Debug --intent incremental --json
```

这些例子不会自动执行。切模型保持在途请求的原绑定；新模型目的地不自动获得记忆/源码外发许可。记忆纠错应创建新版本并撤回错误断言，不能编辑历史记录伪装原先正确。

切换模式也先查询再预览。`mode.json`按SessionModeChangeRequest准备，引用实际模式定义、当前revision和所选策略/环境；下面各占位符必须替换，未覆盖授权时才补当前有效approval：

```text
embit command session.mode --workspace <工作区ID> --session <会话ID> --action query --json
embit command session.mode --workspace <工作区ID> --session <会话ID> --action apply --input-file "D:\输入\mode.json" --preview --json
embit command session.mode --workspace <工作区ID> --session <会话ID> --action apply --preview-id <预览ID> --preview-digest <预览摘要> --operation-id <新UUID> --json
```

执行步骤不再接受input-file或plan替换。响应丢失使用同OperationId恢复原提交，不能改文件再“重试”；当前已派发工作不会因下拉框切成ask就自动停止。模式定义尚未实现或自动限额不完整会明确拒绝，保留原绑定与草稿。

下面展示纯CLI的记忆输入→预览→执行→响应丢失后查询。`proposal.json`必须按上述MemoryProposal输入schema准备；placeholder替换为实际预览/调用ID，已有范围授权不足时在执行步骤补当前有效approval引用：

```text
embit command memory.manage --workspace <工作区ID> --project <工程ID> --action propose --input-file "D:\输入\proposal.json" --preview --json
embit command memory.manage --workspace <工作区ID> --action propose --preview-id <预览ID> --preview-digest <预览摘要> --operation-id <新UUID> --json
embit command memory.manage --operation-id <同一UUID> --json
```

confirm/revise/forget使用MemoryChangeRequest文件，export使用MemoryExportRequest文件，重复同一预览/执行流程；各自新操作使用新ID。第三行只恢复原冻结提交，不重新读取proposal.json，即使该文件或当前模型后来改变也不改变旧请求。

知识更新检查同样分预览与执行；采用方案只输出供后续操作使用的计划：

```text
embit command knowledge.manage --workspace <工作区ID> --action status --limit 20 --json
embit command knowledge.manage --workspace <工作区ID> --action check --input-file "D:\输入\refresh-check.json" --preview --json
embit command knowledge.manage --workspace <工作区ID> --action check --preview-id <预览ID> --preview-digest <预览摘要> --operation-id <新UUID> --json
embit command engineering.choose --workspace <工作区ID> --project <工程ID> --worktree <工作树ID> --action adopt --input-file "D:\输入\adoption.json" --preview --json
embit command embedded.build --workspace <工作区ID> --project <工程ID> --worktree <工作树ID> --input-file "D:\输入\build-set.json" --preview --json
embit command knowledge.manage --workspace <工作区ID> --action research --input-file "D:\输入\research.json" --preview --json
embit command project.files --workspace <工作区ID> --project <工程ID> --worktree <工作树ID> --action list --category source --limit 100 --json
```

## 5. CLI便捷入口、停止与退出码

完整CLI产品要求见[命令专项§2.6](superpowers/specs/2026-12-05-commands-build-simulation-performance.md#26-cli产品形态首次使用与终端合同)。目标包含交互终端、多轮Agent、单次调用和无TTY脚本；本手册不是单纯的命令ID目录。裸`embit`在TTY进入终端首页，`embit setup`引导首配，`embit project list`/`embit agent sessions`发现当前可见对象；这些是待实现合同，不代表当前可发行。核心任务能纯终端完成，不先启动GUI。

F11保留`embit project inspect --path <path>`、`embit agent run`、`embit agent status --operation <id>`、`embit agent cancel --operation <id>`、`embit agent resume --session <id>`、`embit doctor`。`agent run`首次输入通过stdin或`--input-file`二选一，沿公共prompt schema和内容引用预检；不要求把长提示/秘密放argv。`agent run --session <uuid>`显式续接已存在的 Host 会话；未给该参数时先尝试创建 Host 会话，只有 Host 未绑定/不可达才回退本地`task-runtime`，owner 身份错误或显式会话缺失不回退。便捷入口也支持同一operation-id/冻结提交文件，恢复时不再读取stdin或输入文件。具体参数从同一JSON Schema产生。`--detach`仅在持久化accepted后返回操作ID；终端EOF不等于取消。`embit agent host [--root <目录>] [--operation-id <UUID>]` 用包内 node/runtime/manifest 启动 Host（清单摘要与 `workspace-runtime.sha256` 核验；Host 提前退出或超时失败关闭，不自动重试）。

| 退出码 | 含义 | 接下来怎么做 |
|---|---|---|
| 0 | 查询成功/操作完成；detach时仅已接受 | 读取JSON的state；detach继续按operationId查询 |
| 1 | 操作失败 | 查看error.code与原始证据；修正后建立新操作 |
| 2 | 参数/schema/上下文无效 | 看字段错误和同版帮助，修正输入 |
| 3 | 缺少必要授权 | 打开冻结预览，确认实际范围；不自动重试副作用 |
| 4 | 依赖/资源不可用 | 配置工具、账号或等待lease，保留诊断 |
| 5 | 中断/结果未知 | 查询权威状态和恢复核对；禁止盲目重复烧录/写入 |
| 130 | 已确认取消 | 查看已发生的副作用/部分产物，不把取消当回滚 |

Ctrl+C和`/cancel`提交取消请求；requested不等于cancelled。停止父任务先关闭新子任务/输入准入，再处理所属子任务；有unknown子项时展示未收口资源。关闭结果面板不停止任务；“关闭到后台”“停止当前工作区并退出”“结束指定终端”使用不同文案和作用域。UI断线只影响连接状态，不能把后台任务显示为已取消。

`--json`是一次调用一个UTF-8 JSON文档（末尾换行），不混回答分片/事件/ANSI；流式回答与进度在人读模式的stderr，最终结果或回执在stdout。`--json`不提问，需显式提供输入/授权；无人值守缺输入退出2、缺授权退出3。`agent run`接受UTF-8文本stdin（到EOF）或文本`--input-file`二选一，上限1MiB；通用`command --input-file`接受结构化JSON，两者不可混淆。默认跟随等待300秒，可用`--wait-timeout <1..86400秒>`调整；超时/输出管道断开只离开客户端，未确认终态退出5，保留原operationId，不自动取消/重发。`--detach`只在持久accepted后退出0。二次Ctrl+C可离开客户端，只有已确认取消才退出130。

## 6. 常见错误解释

| 错误/状态 | 含义 | 恢复操作 |
|---|---|---|
| UnknownCommand / InvalidInput | 命令不存在、拼错参数、缺上下文或互斥冲突 | 打开帮助；保留原输入重新编辑，不当shell执行 |
| ResourceBusy | 当前会话已有prompt或资源被占用 | P1保留草稿；后续S10声明SessionInputEntry能力后显式选择queue/steer，不抢占任务 |
| PermissionDenied / ApprovalRequired | 当前请求超出可用范围 | 查看预览/授权依据；帮助和只读查询不扩大权限 |
| PreviewStale / DefinitionChanged | 目标、内容、配置或命令版本已变化 | 生成新预览，不沿用旧批准 |
| CapabilityUnavailable / CapabilityUnsupported | 能力的依赖未就绪或后端不支持 | 打开依赖/支持矩阵；不能把替代模拟器说成实机 |
| PreviewStale / ProjectIdentityMismatch | 目标或工程身份已变 | 重新选择并核对；旧预览不能用于新对象 |
| ModeUnavailable / ModeBindingStale | 模式依赖缺失，或尚未派发动作引用旧模式 | 查看缺项/当前绑定；保留原回执，新动作重新预览，不重放在途工作 |
| OperationReceipt.state=interrupted | 派发可能成功但无可靠最终回执 | 核对/恢复原操作；不能换ID绕过重复执行保护 |
| cancel=requested | 取消已提出，尚未确认排空 | 等待或查询；强停也须确认原claim/Job排空 |
| OperationConflict / StateCorrupt | 同ID不同冻结提交，或恢复文件损坏 | 保留原文件查服务；不拿当前输入重建旧摘要 |

服务细分error.code以实际契约为准，帮助必须将技术码映射为中文含义和可操作下一步。AP25.01–.04、AP12.08、AP28.10、AP29.14及AP16.04–.06要求在实际UI/CLI中逐条核对；本手册完成不等于命令实现验收。

## 7. 从下载到第一次终端任务

以下是待交付产品的连续路径，S16发布前必须以最终包的实际输出核对并替换示例占位符。安装按[INSTALL](INSTALL.md)，完整开源仓库与发布链按[发行专项§5.1](superpowers/specs/2026-12-05-github-distribution.md#51-开源agent式仓库与源码到发行的交付链)。普通使用者不需要clone源码、npm install、npm link或先启动桌面。完整解压/安装后，在真实包目录运行`.\embit.cmd`；若安装时选择加入PATH，其他目录可用`embit`。包内入口始终使用同包固定运行时，不读全局node/pi。

| 步骤 | 用户操作 | 必须看到的结果/下一步 |
|---|---|---|
| Windows 串口 | `embit doctor --usb`，可加 `--json` | 只读显示在线 USB 设备的硬件 ID、驱动状态与 COM 号。扫描完成时根据 usbSerialPresent 判断是否存在串口，多个端口需核对目标板 |
| 核对包 | `.\embit.cmd --version`、`.\embit.cmd --help`、`.\embit.cmd doctor` | 同版产品/协议/包身份、中文入口说明、机器组件/模型/工具缺项与对应恢复步骤；help/version离线零根初始化 |
| 首次配置 | `.\embit.cmd setup` | 终端向导展示默认/所选数据根，确认建立工作区并返回workspaceId；安全录入模型凭据，保存草稿，显式选择探测及预算，发布/绑定；断网可暂存草稿，继续本地操作 |
| 选择工程 | `.\embit.cmd project list --workspace <上步返回ID>`或`project inspect --path "D:\工程\演示项目"` | 当前可见工程及ID，或工程画像/缺项；未登记时向导指向project.open的预览及确认，注册回执公开实际projectId |
| 发起任务 | `.\embit.cmd agent run --workspace <实际ID> --project <实际ID>` | 在交互终端创建/选择会话，展示sessionId；输入“只读检查工程结构并解释构建方式”，明确发送后显示流式回答、工具范围及证据 |
| 查看/停止 | `.\embit.cmd agent status --operation <实际操作ID> --json`；需要停止时用`agent cancel --operation <同一ID>` | 取得原权威回执；取消requested与cancelled分开，不能输出假成功 |
| 再次使用 | `.\embit.cmd agent sessions --workspace <实际ID> --project <实际ID>`，选择后用`agent resume --session <实际会话ID> [--mode <模式> --domain <领域> --skill <技能>]` | 读取/恢复原会话与证据；未知工具不重放，继续发送是新的显式请求 |

首配和工程注册的每个写动作均展示原服务预览并复用当前有效授权；上述交互向导收集输入、展示实际回执、代填后续ID，不让新用户手抄内部DTO/digest。通用命令仍提供完整自动化能力。纯CLI密钥只在隐藏TTY输入，或首配显式`--credential-stdin`的独占stdin；首配JSON只含非秘密设置/凭据引用。不要在argv、普通文件、截图或故障报告里填真实密钥。离线不能生成模型回答，但帮助、首配草稿、工程画像/本地已有证据查询可用。

单次任务使用UTF-8文本文件最便于跨PowerShell/cmd复现：

```text
.\embit.cmd agent run --workspace <实际ID> --project <实际ID> --input-file "D:\输入\prompt.txt" --detach --json
.\embit.cmd agent status --operation <上条返回的operationId> --json
.\embit.cmd agent cancel --operation <同一operationId> --json
```

`prompt.txt`是提示文本，不是通用命令的JSON输入；内容不会因含文件路径自动读取文件。detach退出0只表示已接受。提交响应丢失后，按§1用原OperationId恢复冻结提交，不再给input-file，不换新ID。无TTY首次配置、批准、模板生成/字段说明及精确返回字段须由同版CLI帮助提供，不能要求用户打开GUI拿凭据引用或授权ID；未实现安全录入/授权handler时明确受阻，不用万能yes兜底。

## 8. 开箱验收与当前状态

内置五项技能和新版提示词的目录、逐项产物、按需选择及效果评测见[提示词专项§13](superpowers/specs/2026-12-05-chipdeck-prompt-system.md#13-首发内置技能与提示词效果交付)。`extension.skill --action list`和inspect离线查看中文用途/限制/固定版本；load/unload/enable/disable修改配置，仍须同一冻结预览/授权流程，不能因“只是skill”绕过。用户从实际目录选择id/version；推荐不是自动启用，缺handler的设计资产不作为可执行贡献注册。最终CLI还须能查看本次加载原因、来源/开销和生效范围，无需手改配置文件。

正式发布前，测试者从干净Windows、普通账户、无全局Node/Pi/.NET SDK、无先前产品配置开始，按第7节不打开桌面完成一次实际流程。验证PowerShell 5.1/cmd、中文空格目录、未加入PATH、离线帮助/工程检查、错误凭据/断网、流式任务、取消/超时/终端退出及原ID恢复；无TTY缺输入/授权即时失败，JSON可直接解析，stdout断管不重发。真实模型分支需允许使用的账号及费用上限，缺账号如实记受阻，不能以本地fixture代过。

同版Release需附实际入口、命令手册、完整示例输入/脱敏输出、升级/卸载和常见错误恢复。源码构建通过、help可见或某个CLI单测通过，均不能单独声明开箱即用。原有AP22.01–.03由F11提供客户端基础，S02/S04接通首配，F13验随包闭包，S16验最终下载/实装，分期完成不互相制造依赖环。
