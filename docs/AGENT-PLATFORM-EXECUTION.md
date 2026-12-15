# Flash 模型执行规则

用途：把已批准的平台规格拆成可检查的小任务，减少模型自行补架构、漏失败路径或把样例当实现。适用于任何执行模型；不是另一份产品规格。当前任务状态与下一批次只在 [HANDOFF](AGENT-PLATFORM-HANDOFF.md) 维护，完整范围以当前 AP 验收为准；LEG 仅记录历史范围及适用保护的 AP 映射，不构成旧启动器交付前置。

## 1. 主 Agent 并行调度，每个 subagent 每次一个任务包

用户要求使用subagent并行开发，执行者必须按[并行编排规则](AGENT-PLATFORM-PARALLEL.md)派单。主Agent负责共享契约/任务依赖/集成及结果核验，默认按当前环境可用槽位安排独立开发与审查子Agent；不要由一个模型串行包办全部任务后声称并行。每个subagent每次只加载一个任务包及其直接依赖，主Agent可同时调度多个已满足前置且文件不冲突的包。

| 执行包 | 范围 | 使用方式 |
|---|---|---|
| [F 底座](superpowers/plans/2026-12-05-flash-foundation.md) | P0/P1：仓库/输入基线、Pi源码、协议/Host/runtime、CLI-first内核入口、随后桌面UI、基础发行 | 从HANDOFF指定的F任务开始，按dependsOn推进；CLI子步骤可先验收，整包依赖不因此解除 |
| [S 服务与交付](superpowers/plans/2026-12-05-flash-services-release.md) | P2/P5/P6 模型直连与预算、MCP/skills/插件、知识/提示词/记忆/资料维护与选型、工作区迁移与发行 | 按先决任务进入。最终发行还需工程与硬件包 |
| [E 工程与设备](superpowers/plans/2026-12-05-flash-engineering.md) | P3/P4/P5：工程/编译/仿真、调试/测量、优化、MCU/Linux系统集成与本地项目接入 | 工程与仿真可独立于尚未提供的真实板卡推进 |

每包的“文件”是实现归属，尚不存在的路径标为拟新增。主Agent须把它缩成当前子任务的明确文件allowlist并记录派单时基线摘要；共享文件另设唯一owner。具体文件名可依现有模式调整，但职责与引用必须同步到本包/契约，不能把整个服务塞进单文件。每个包最多进行一条相关功能链；过大时按包内步骤继续多个工作轮次，不能用降低验收范围缩短任务。

`dependsOn` 只列无条件的包级前置 ID，例如 `F13、E01`，无前置时写 `无`。`依赖说明` 另列具体分支、子步骤和所需证据。包级前置要求可用实现和对应验证证据。文档检查器验证任务图和引用，分支就绪由主 Agent 根据实际接口和证据核定。

55 个任务包编号中有 53 个活跃、2 个退役。F02 与 S03 声明 `**scope:** user-removed` 并保留历史引用，S04-B 同时退出。F01只核仓库/输入基线，F03依赖F01，F13只依赖F12；旧工具箱修复、旧UI重建或旧启动器16实例验收均不再作为当前产品前置。派单、包级依赖和必需验收覆盖只使用活跃包。文档检查器会拒绝活跃包引用退出包作为前置，也会拒绝仅由退出包引用的验收项。

S04-A 交付直连配置、冻结模型绑定、发布与预算接口及实际验证证据后，S09、S10 按各自其余前置条件推进。按 S 计划登记 `packetId=S04, subscope=A`、源码、接口与验证证据，整包状态按完整直连责任核定。跨模块接口由原 owner 发布精确 schema 和兼容测试后交接。详见 [S 计划](superpowers/plans/2026-12-05-flash-services-release.md)和[公共契约 §23](superpowers/specs/2026-12-05-agent-platform-contracts.md)。

正式整合到下一阶段前需通过前置门禁；缺硬件/账号时可完成独立代码与夹具验证，但真实项保持受阻。不得伪造依赖完成或调用另一个未实现接口后静默返回成功。任务包声明可独立提前交付的子步骤，须同时列明它自己的最小前置/输入、文件、测试与不包含的后续动作；否则按整包前置等待。子步骤有证据不改变所属整包及剩余AP的未完成状态。

## 2. 一次工作轮次的固定流程

1. 读取根AGENTS、HANDOFF当前批次，执行`git status --short`。记录既有修改，不覆盖或回滚它们。
2. 从当前批次选一个活跃包，核对 dependsOn 的实际文件、接口与证据。列出本轮包 ID、AP/LEG ID、需要编辑的文件和要证明的行为。
3. 按包的必读章节加载契约，定位已有实现/测试模式。只读取本轮涉及内容；不要把IMPLEMENTATION全文、所有历史计划、全部artifacts放进上下文。
4. 对行为变化先建立有意义的失败场景。启动命令不存在、缺依赖、编译语法错误都不是业务红测；必须说明期望断言在哪里失败。纯文档/布局低风险调整采用相应验证，不为凑测试写镜像断言。
5. 按包内步骤实现，参数、回执、持久化和错误边界按spec。外部SDK签名查固定版本声明/文档；遇到不符在adapter处理并写清证据，不能凭猜测编造API。
6. 先运行最小相关验证，失败先定位原因再改。通过后执行包要求的集成/实际实例/包检查；非相关长门禁不反复重跑。共享GUI测试串行，旧.NET构建保留`-m:1`。
7. 检查所做功能的 CLI/协议入口是否先调用同一服务，失败/取消/恢复是否可观察；对应桌面接入时再核对 UI/CLI/Agent 复用同一命令、权限和记录。接口存在或按钮有名称不算完成，CLI 子步骤通过也不等于整包或桌面通过。
8. 更新对应AP/LEG的实际结果与IMPLEMENTATION记录，HANDOFF记录当前批次完成/受阻及下一包。保留命令、退出码、日志和限制；任务包只维护实现步骤，不复制第二份动态状态。
9. 每个任务包或明确子阶段达到其验收门槛后，按派单基线审阅allowlist文件差异，只提交本阶段产生且已验收的改动；同一文件混有既有未验收hunk时先拆分或逐hunk核验。共享文件由唯一owner集成，其他工作树变更单独保留。随后推送到GitHub工作分支并记录CI运行链接及状态。只有对应CI为success才满足阶段推进门槛；pending时保持当前阶段，failed时修复当前阶段并等待新CI success。若当前分支/远端或CI入口不可用，可继续不依赖该入口的明确后续工作，但必须把本阶段标为blocked/pending且不得宣称验收完成。各阶段独立推进，不以全部计划完成作为首次推送前提。

这条阶段检查点属于仓库开发流程，由获得用户授权的主执行Agent完成。产品内运行的Embit子Agent仍受各自TaskContract约束，默认不得自行commit/push；该限制不阻止主执行Agent在验收通过后提交并推送该阶段的精确allowlist。推送只使用当前已授权的GitHub工作分支，不把未验收代码或未相关工作树内容纳入阶段提交。

必须并行委派当前可独立推进的任务，每位执行者必须知道文件所有权及前置接口版本。所有权交接前不同时改同文件；不让不同模型各自创建一套Journal、授权或模型路由。有依赖的实现按顺序，另一subagent可同时做独立夹具/只读审查/设计准备；准备完成不能当依赖实现通过。没有可独立工作或环境无subagent能力时如实报告原因，不伪造派单。

## 3. 接口实现必须交付什么

新增痛点或扩大支持范围前，先按总spec §1.6形成证据记录：公开GitHub issue/discussion、官方文档及社区正文相互核对，记录URL、日期、适用版本、复现条件、现有绕行方法和访问层级。知乎或论坛受验证/登录限制时如实记受阻，标题和摘要不能代替正文，案例数不能当发生率。先映射已有服务、任务包和AP，确认已有条款能否覆盖；仅有实现/验收缺口则补原步骤，不新建模块。确有增量时在原任务内写最小行为、失败/取消/恢复、可判定验收及不采纳条件；来源冲突或关键版本未知时保留候选。研究材料见[本轮GitHub核查](research/github-pain-points-20261208.md)与[官方/社区核查](research/community-pain-points-20261208.md)。

每个新服务/方法至少满足以下清单；具体字段以公共/专项契约为准。

| 项 | 必须交付 | 不能代替它的做法 |
|---|---|---|
| 输入 | 运行时schema校验、大小/范围、身份/版本、必需能力 | 只写TypeScript interface或把输入转any |
| 正常路径 | 真实服务方法、调用链、持久对象和可核对结果 | 固定成功值、截图样例、仅增加菜单 |
| 授权 | intentDigest/requestDigest、当前权利检查、批准消费提交点 | 全局yes、只在UI检查、旧批准无限复用 |
| 并发/恢复 | OperationId/未知副作用、owner/claim、快照cursor/epoch | 超时重跑、删锁、凭PID猜归属、断线就完成 |
| 失败 | 已登记错误码、中文恢复动作、原始诊断引用 | catch后吞错、默认空值表示成功 |
| 取消 | 独立控制、目标身份、排空/停止事实与持久回执 | 只关窗口、只杀父进程、先显示cancelled |
| 数据 | 原子发布/schema、受控路径、版本/哈希、凭据隔离 | 覆盖用户变更、把正文或密钥放普通日志 |
| 入口 | 服务与UI/CLI/Agent语义一致，缺依赖可解释 | 假装所有后端均支持、用隐藏按钮避开失败 |
| 证据 | 测试ID、输入/期望/实际、版本、来源、日志/截图 | 将夹具/仿真当实机，把未执行标通过 |

对于纯查询无需人为制造副作用批准；仍需访问授权、范围和隐私检查。停止不是启动新业务的授权旁路，只能控制绑定的既有执行身份。不能机械地把所有表项包装成同一个通用shell入口。

## 4. 测试入口及实际执行规则

历史模块入口：`powershell -NoProfile -File scripts/test.ps1`、`powershell -NoProfile -File scripts/build.ps1`、`node --test tests/prototype.test.cjs`，仅在实际修改复用代码时选择相关回归；旧UI全门禁不是Embit产品前置。旧启动器产品内容已退出，源码与历史证据保留。

新平台入口：`scripts/test-platform.ps1`、`scripts/build-platform.ps1`、`npm run platform:typecheck`、`npm run platform:test`、`npm run platform:test:desktop`。脚本与npm命令已建立；具体suite的实现和验证状态以HANDOFF为准，desktop命令的存在不表示其套件已实现。未登记suite明确失败，不虚构命令行选项。

F03明确负责实现`build-platform.ps1 -Phase source|product`及`test-platform.ps1 -Suite <name> -GateScope development|foundation|full-product -ArtifactDirectory <path>`，具体文件/参数语义按F03/F13。source只构建固定Pi源码与兼容probe，不要求后期产品目录；product要求已交付的完整产品闭包，不能缺组件时自动退回source成功。test按指定套件构建并运行真实测试，未知套件、零测试、缺文件均非成功；各后续包先登记自己的suite再调用。

`-GateScope development -Suite all`只汇总当前已实现并登记范围，另列未实现/受阻AP；foundation和full-product必须核对版本化必需套件/子场景清单，不从当前注册集反推“必需”。包用例显式提供`-PackageDirectory`与`-PackageManifestDigest`，先核实际包身份再执行，报告各用例是否消费同包。缺包、换包、缺必需suite、全skip或缺实际证据均不能通过相应门禁；后期scope尚未实现返回未满足条件，不自动降级。这些参数属于新平台脚本，旧`test.ps1`不支持；成品范围仍等待相应包实现并实际验证。

`node scripts/check-agent-context.mjs` 检查无条件任务图、活跃包的 AP 覆盖和退出包依赖。`node --test tests/agent-context-scope.test.mjs tests/agent-plan-dependencies.test.mjs` 运行范围和依赖规则的夹具。AP 实际验收另用产品门禁。

full-product公开发行按[发行专项](superpowers/specs/2026-12-05-github-distribution.md)冻结pre-publication/post-publication子场景。后者只容纳AP13.08/.10中确实依赖公开下载的检查，发布前保持未执行且门禁不通过；pre项全部通过的ReleaseCandidateEvidence只能准入已授权prerelease候选。公开下载/安装通过后追加同包证据再取得full-product通过，才可转stable；这不新增GateScope，也不允许把一般功能/设备缺口推到发布后。

新任务包的`tests/platform/...`为预定行为夹具归属。先在统一入口注册真实测试文件并检查非零发现数量，再运行；不得把0测试、全skip或仅模块能import写作通过。所有实际命令逐一检查退出码，保留失败日志；不能只看最后一个命令退出0。

实际模型/Agent授权、商业编译器许可、板卡/仪器、生产目录未知时按HANDOFF信息表询问具体缺项。在等待期间完成不依赖它的工作。账号请求、硬件写入与生产切换依当前用户授权执行；不能以“补齐验收”为由猜账号、收费请求或操作未指定设备。

## 5. 停止与回报条件

| 观察到的情况 | 立即动作 | 后续可继续的工作 |
|---|---|---|
| 规格同一字段/状态相互冲突 | 记录两个具体位置和反例，先统一原spec/计划/AP；重大范围选择询问用户 | 无依赖冲突的任务 |
| 前置接口未实现或与锁版本不符 | 定位缺失依赖，回到负责该接口的包；禁止stub成功 | 只读研究、可独立夹具和UI状态 |
| 修改文件已有其他Agent编辑 | 核对所有权，等待/交接或改独立文件 | 非冲突文件 |
| 设备/进程效果未知 | 保留claim与原OperationId，查询/受控停止；不重发 | 诊断、历史浏览及独立资源 |
| 测试准备会碰用户配置/当前生产包 | 改为隔离TEMP夹具，真实接管按已确认目标进行 | 隔离验证/迁移预览 |
| 实例、许可或账号缺失 | 记录具体受阻输入；提出一个明确问题 | 其余独立实现，不能写“完整通过” |

常规文件划分、已确定架构内的实现方式和可逆修复由执行者自行完成，不反复索取许可。没有新证据时不把既有结论重新翻为无期限研究。

## 6. 每包交付回报模板

```text
任务包 / AP / LEG：
依赖证据（构建/接口/日志）：
修改文件与实际行为：
正常场景：输入 → 实际结果 → 证据
失败/取消/恢复：触发点 → 权威状态 → 禁止副作用是否发生
验证命令 / 退出码 / 测试数量 / 产物：
真实工程/模型/硬件覆盖；夹具/仿真范围：
仍未执行或受阻项（具体原因）：
用户配置/选中运行包是否变化；恢复位置：
下一任务包及前置条件：
```

只有本包全部必需断言及证据满足才能报告完成；完成一个包不关闭整个AP组。若AP含跨阶段或多后端场景，逐子场景记录，余项继续未执行/受阻。

## 7. 给执行模型的启动指令

主Agent派单时同时提供第8节的冻结任务契约；下面启动文字不代替文件范围、实际权限和验收证据。

```text
在 agent-launcher 仓库工作。先读 AGENTS.md 与 docs/AGENT-PLATFORM-HANDOFF.md，
按当前批次核对 Flash 执行任务包的 dependsOn 和必读章节。
遵守 docs/AGENT-PLATFORM-EXECUTION.md 与 docs/AGENT-PLATFORM-PARALLEL.md。
当至少两个独立工作项的依赖已满足、输入/接口已冻结且逐文件写入范围互斥时，必须使用 subagent 同时真实派发；每个子Agent一次一个包，明确文件所有权、冻结输入和预期输出。当前没有第二个可独立推进的就绪项或执行环境不支持并行时，按并行规范记录具体原因，不虚构派单。主Agent协调共享文件并集成核验，不只转述子Agent结论。
保持已有工作树，按当前Embit AP完成所选任务的实际行为和正常/失败/取消/恢复验证；LEG仅追溯历史与适用保护映射，旧启动器及其他用户移出项不从历史清单重新派发。
不要重新设计架构，不自动扩展范围，不用占位实现或假通过。
缺前置接口先报告具体缺项并处理依赖；缺真实设备/账号时继续独立工作。
完成后按模板给文件、命令、结果、证据、未完成项和下一包，更新唯一入口。
```

## 8. Flash执行约束与结构化交付

“Flash”或其他模型名不保证能正确执行某类任务，提示词更长也不构成安全边界。以下是后续开发的派单/验收要求；本轮新增文档不表示已有runtime能强制执行。具体owner、共享文件和资源规则沿[并行规范](AGENT-PLATFORM-PARALLEL.md)，行为权威仍为当前任务包/spec，不另建任务/权限账本。

主Agent发单前冻结任务子步骤、AP/LEG、readSet、逐文件writeAllowlist/forbiddenPaths、输入schema摘要、实际ready依赖和预算。开发派单按§8.1绑定真实仓库/文件基线；产品内运行任务按§8.2绑定root/worktree/source/context版本，两者不能互相伪造身份。readSet是本轮最小必读集，补充同范围只读调查可记录追加；新读取范围仍受现有权限限制，写范围/接口/外部动作变化须交主Agent重新派单。缺必需版本或依赖证据则保持draft并报告blocker，不把“文档已有”当ready。

执行者可在用户已授权的软件修改范围和本轮allowlist内自主读改测，无需每个文件重新询问用户。共享schema/Host/运行时入口只有明确owner可写；新增文件校验父目录身份，大小写/链接别名不能绕过范围。执行程序、参数、工作目录、环境与输出根来自既有工具注册/计划，机器约束由实际File/Document/ToolBroker/Host与运行时Schema实施；模型自报“遵守”不作强制证明。硬件、生产迁移、外部模型/账号仍沿已有目标/权限/预算，不能借代码任务擅自安装或执行。

每轮限制动作/测试/耗时/模型额度；未知副作用先按原OperationId核对，预算耗尽不自动重放。修复最多3轮，或同一归一化错误连续2轮无进展即交主Agent诊断；计数须含失败日志和已试修改，不能换错误文案清零。主Agent可缩小任务、处理前置或在已有授权模型绑定内升级能力；换账号/付费来源不能自行消费。预算耗尽/升级等待只暂停受影响分支，继续已有授权且不依赖它的工作。

### 8.1 平台尚未实现时的开发派单

F01以及尚未接入新平台的后续实现者使用当前开发环境的真实subagent工具派单。派单是开发过程记录，**不调用尚未存在的Embit SessionService，也不要求先有ProjectId、RootRevision、ContextPack、ModelBinding或ModeBinding**。安装平台自身不作为开发平台的前提；不为让ready成立填假UUID、空摘要或启动stub成功服务。

开发记录保存到本轮`artifacts/<runId>/dispatch-<packet>-<step>.json`，HANDOFF只链接当前批次记录。它不新建产品任务库、权限库或软件公开API；文件约束由当前可用工具和主Agent核对，未实现强制拦截时明确为人工核验。记录字段如下，真正下发修改/执行工作前填写必需的真实值：

| 字段 | 类型与准入规则 |
|---|---|
| kind / schemaVersion / dispatchId | 新派单固定`development-dispatch` / `2` / 本轮唯一字符串；不能送入产品TaskContract反序列化器。已有v1派单保持原字节；补充核对以另一个引用原dispatch摘要的记录保存，不暗加字段或伪称升级 |
| packetId / stepIds / acceptanceIds / legacyIds | 已存在包与本轮步骤、AP/LEG；不得用整阶段名称代替具体范围 |
| repository | `{path,head,sourceManifestRef}`；path为核对后的真实仓库根，head为当前提交或明确非Git，sourceManifestRef为本轮读取/修改文件的内容摘要清单，包含相关dirty与新文件，不以HEAD代表当前工作区 |
| predecessors | `{packetId,subscope,evidenceRefs,sourceManifestDigest}[]`；F01合法为空；其他项逐一有本轮所需行为的证据。子步骤独立交付时subscope必须与任务包已声明边界一致 |
| readSet / writeAllowlist / forbiddenPaths | 逐文件及只读章节；待创建文件前态为null，已有文件为当前hash；不将尚未实现API声明为输入实现，不将artifactDirectory当任意源码写权限 |
| inputs / expectedOutputs | 输入列出实际冻结的来源/摘要/接口字段/前置不变量；输出列出承诺交付的接口、文件、回执或证据及下游可调用条件。两者必须可与本轮步骤和AP/LEG逐项对应，不用泛称“完成实现” |
| commands | `{id,executable,argv,cwd,evidenceKind,expectedAssertions}[]`；实际存在的可执行入口和结构化argv，旧门禁只证明旧模块；F03创建新入口前只能登记本轮创建后才核验的候选，不能提前派发候选命令 |
| budget / resources | 本轮工具/耗时/修复/测试次数上限，独占GUI/构建/端口/设备及隔离目录；只读F01没有模型/硬件执行计划 |
| executor / reviewer / runtimeBindingRef | draft时executor可为null，ready前绑定实际开发Agent ID；reviewer可暂为null，集成验收前必须分配独立审查者并完成审查。产品尚未接入时runtimeBindingRef明确null并注明当前环境无法取得或控制的模型信息，不伪造平台角色/预算强制证据 |
| readiness | `draft`或`ready`；必需仓库/文件/前置/可用命令核对后由主Agent标ready；未满足项列blockers，不能靠子Agent自述放行 |

新建Agent时，先保存draft；若创建接口只能在spawn后返回ID，初始消息仅要求等待派单、不做任务写入/执行。取得ID后核验所有权/前置，绑定executor并置ready，再用followup发送冻结任务；已有空闲Agent可直接按真实ID绑定后派发。审查槽可以在开发者交回后释放/复用，不能为预填reviewer ID占死所有槽位；执行者不得审自己刚写的同一交付。不要以尚未分配审查者为由阻止已有合法开发，但没有独立审查证据不能最终验收。

F01正例：记录本仓库HEAD、相关dirty及任务输入摘要，predecessors为空，runtimeBindingRef=null，允许只读命令及本轮证据文件写入；仅在现存数据安全核对确有需要时读取原包manifest，不启动旧UI或修复旧工具箱；取得执行者ID并核对后可派发。F03正例：引用F01实际基线，先创建/验证构建入口，再登记并执行新检查。反例：等待F07会话身份才开始F01，或把`agent-launcher`字符串当生产ProjectId去调用未实现Schema；两者都应改用开发派单。

当前开发Agent使用的模型由实际宿主环境决定；不知道精确型号则记unknown。对开发过程与未来Embit运行时的模型配置、调用费用和权限分别记录，不能把后者的设计预算当本次宿主已强制限制。

### 8.2 Embit内运行任务的冻结契约

以下是产品TaskContract的完整JSON草案，供S10与提示词评测等消费；不是F01启动门槛。它有意为draft，null摘要/未就绪依赖表示当前不可在产品内派发。产品实际派发时填真实摘要、接口/运行证据和模型绑定，逐项验明后改ready；不得复制示例伪造前置已完成。artifactDirectory只收本轮证据，不能作为源码写权限。

```json
{
  "schemaVersion": 1,
  "taskId": "E21-classification-a",
  "packetId": "E21",
  "stepIds": [1, 2],
  "acceptanceIds": ["AP30.01"],
  "legacyIds": [],
  "state": "draft",
  "objective": "实现有来源的文件分类与规则冲突行为",
  "context": {
    "projectId": "agent-launcher",
    "worktreeId": null,
    "rootRevision": null,
    "sourceManifestDigest": null,
    "contextPackRef": null
  },
  "readSet": [
    {"path": "docs/superpowers/specs/2026-12-05-file-dependency-context.md", "sections": ["2", "3"], "digest": null},
    {"path": "docs/superpowers/plans/2026-12-05-flash-engineering.md", "sections": ["E21"], "digest": null}
  ],
  "inputSchemas": [{"path": "packages/contracts/src/file-context.ts", "version": null, "digest": null}],
  "dependencies": [{"id": "E21-contract-handoff", "ready": false, "interfaceDigest": null, "evidenceRefs": []}],
  "writeAllowlist": ["packages/code-intelligence/src/file-graph/classification.ts", "tests/platform/file-context/classification.test.ts"],
  "forbiddenPaths": ["packages/contracts/", "src/AgentLauncher.Host/", "package-lock.json", "docs/AGENT-PLATFORM-HANDOFF.md"],
  "actions": {
    "allowed": ["read-authorized-files", "edit-allowlist", "run-registered-checks"],
    "forbidden": ["commit", "push", "install-dependencies", "change-accounts", "hardware-write", "production-migration"],
    "registeredChecks": [{"id": "classification-behavior", "commandRef": null, "minimumTests": 1, "requiredAssertions": ["分类原因可追溯", "敏感正文零索引", "规则冲突不按扫描顺序覆盖"]}]
  },
  "budget": {"maxToolCalls": 80, "maxSeconds": 1800, "maxRepairRounds": 3, "maxRepeatedErrorRounds": 2, "maxTestRuns": 4, "maxSecondsPerTestRun": 300, "maxExternalCalls": 0, "maxModelOutputTokens": 12000},
  "modelBindingRef": null,
  "artifactDirectory": "artifacts/platform/E21/classification-a",
  "handoff": {"reviewOwner": "main-agent", "sharedFileOwner": "contracts-owner", "advanceRequiresReview": true},
  "completionEvidence": ["changed-file-digests", "check-exit-codes-and-counts", "classification-and-denial-trace", "remaining-coverage"]
}
```

契约加载必须通过运行时Schema：state仅draft/ready；ready不允许必需身份/schema/命令引用为空，writeAllowlist与forbiddenPaths冲突、重叠写owner、过期摘要、未ready依赖或超预算均拒绝准入。forbiddenPaths约束写入，读取共享contracts仍按readSet和当前读取权执行；contextPackRef可为空，但必须有完整冻结readSet作为输入版本依据。上例contracts由原owner先交接；commandRef须指向实际已存在且登记的命令/argv/输出根，不能让执行模型补任意shell串。此检查是后续实现验收项，未实现时主Agent人工核验并明确实际工具限制，不能声称文档已形成沙箱。

回报统一包含status/checks/files/evidence/blockers/next。status枚举为completed/partial/blocked/needs-review；checks逐项结果为passed/failed/not-run，包含实际commandRef、exitCode、测试total/passed/failed/skipped和evidenceRefs；files含path/changeKind（created/modified/deleted）/beforeDigest/afterDigest，新增前态与删除后态为null；evidence含path/digest/kind（static/fixture/software/simulation/hardware）；blockers含code/detail/owner/affectedAcceptanceIds；next含action（main-review/continue-independent/diagnose-dependency/request-scope-change）、taskId和reason。未执行值用null/0并标not-run，不能制造exitCode=0。空数组合法但不能满足依赖证据或完成门禁。

```json
{
  "status": "blocked",
  "checks": [{"id": "classification-behavior", "result": "not-run", "commandRef": null, "exitCode": null, "tests": {"total": 0, "passed": 0, "failed": 0, "skipped": 0}, "evidenceRefs": []}],
  "files": [],
  "evidence": [],
  "blockers": [{"code": "DependencyNotReady", "detail": "file-context schema与注册测试入口尚未交接", "owner": "main-agent", "affectedAcceptanceIds": ["AP30.01"]}],
  "next": {"action": "diagnose-dependency", "taskId": "E21-classification-a", "reason": "先核对前置，当前不能声明行为已通过"}
}
```

主Agent核验实际diff未越allowlist、冻结schema未漂移、非零必需断言/失败路径与原始证据后才推进依赖和全局状态；子Agent的completed仅是待审交付声明。固定同AP题集/上下文/预算/工具版本比较模型的正确率、漏项、越界尝试、重试与费用，保留坏例；按实测决定分工或升级，不因小模型/大模型标签预判合格。强约束与提示词都不能替代实际构建、UI、恢复与硬件验证。

### 8.3 开发期间的规格更新与影响核对

适用触发：一个执行Agent已按冻结输入开展实现，另一Agent正在改spec、任务包或验收。同文件hash变化只能证明输入变化，不能自行证明本轮行为已失效，也不能因“只是文档”忽略新增的授权/接口/断言。已有F01基线及其post-freeze-drift记录保留原事实；后续变更不回填旧基线、旧审查或旧测试结果。

新开发派单在§8.1原sourceManifest/readSet中记录实际读取的规格：相对路径、完整文件SHA256、唯一标题路径、所读章节原字节快照及摘要。章节名重复/范围不清时保留完整文件快照，不能靠旧行号猜新章节；全文件摘要用于发现变化，实际差异与依赖用于人工判定影响。只保存本轮必读输入，源码、规范、动态状态记录各自标明用途；HANDOFF/IMPLEMENTATION的进度追加不是所有产品接口都改变的证明。已有v1派单保持原字节，新增核对结果作为本轮独立证据引用，不向旧严格schema暗加字段。

规格编辑者完成同一改动涉及的spec/包/AP后，在原REVIEW或本轮交付记录列出变更章节、受影响包/子步骤/AP、旧新文件摘要与验证证据。这份变更说明供执行主Agent核对，不另造产品协议或第二任务状态入口。执行者在开始一个新子步骤、接收共享接口、集成和宣告完成前重核相关输入；读取中发生变化则重新取得一致快照，仍不稳定时仅暂停受影响步骤，不能混合新旧schema实现。

主Agent将影响核对保存到本轮`artifacts/<runId>/spec-impact-<dispatchId>-<revision>.json`，作为开发证据；字段固定如下，不送入产品TaskContract或OperationJournal：

| 字段 | 内容 |
|---|---|
| kind / schemaVersion / dispatchRef | `development-spec-impact` / `1` / 原派单的path+digest，旧派单不改写 |
| changedInputs | 本次变化的path、before/after文件digest及已封存章节快照引用；不可得的旧原文明确缺失，不能重建后声称原始输入 |
| affectedScope | 当前packetId、stepIds、AP/LEG及实际消费者；未波及的当前任务也列出依据 |
| decision | `continue-unaffected`、`revalidate-affected`、`redispatch`或`blocked-conflict`，附具体差异/理由及实际核对者 |
| requiredChecks / evidenceRefs / successorDispatchRef | 需重验的行为与保留的原证据；未执行不填passed；需重派时引用新的冻结派单，原operation/claim仍按原身份收尾 |

处理矩阵：

| 变更及反例 | 正确动作与完成边界 |
|---|---|
| 后期E10 Wi-Fi规则变化，当前F12只做本地草稿持久化 | 证实没有相关契约/测试依赖后continue-unaffected；不因整份ACCEPTANCE或HANDOFF变化重做F01全部基线，不宣称草稿验证已覆盖新Wi-Fi规则 |
| 当前F04字段/取消语义、F12动作身份或本轮AP断言改变 | 停止受影响新步骤；原owner同步输入/输出及调用者；有实现变化重新派单，只有验证期望改变则revalidate-affected并执行相关反例。旧绿灯保留为历史，不覆盖新要求 |
| 当前用户撤销范围，或新证据表明执行越权/存在未知副作用 | 用户最新指令和现行权限立即生效；停止新准入，沿原操作查询/受控取消，保留claim。冻结spec不是继续旧授权的许可，不为重派单重放未知动作 |
| 两个文档互相冲突或变化无法判定 | blocked-conflict，给准确位置/反例并由原owner统一；其他独立任务可继续，不能任意选择较宽松版本 |
| 只读审查已完成，之后规范增加了测试要求 | 保留原审查subject和范围，追加当前影响核对；不能把原approved投影成新要求也通过，亦不改历史证据hash |

不增加常规用户审批：已授权范围内由主Agent核对、同步与重派；实际新增产品范围、账号/设备/生产目标仍按既有会话授权处理。此流程初期由开发Agent人工执行并记录，不能声称文件hash已经自动阻止越界。若后续实现开发派单检查器，最少验证上述五类输入、旧派单不变、未知操作不重放、无关进度更新不阻塞及缺失旧快照不伪造；现有文档依赖检查器不具备这些行为。
