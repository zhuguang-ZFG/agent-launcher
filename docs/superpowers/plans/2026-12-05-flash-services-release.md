# Flash执行任务包：模型、扩展、知识与发行

**Goal:** 在已验收通用底座上完成P2、P5-B、P5-C、P6服务与发布责任；每包产出可运行行为、失败证据和关联UI，不能以接口或页面存在代替验收。
**Architecture:** 沿用Electron/React → workspace-service → Pi派生runtime/ModelRouter/ToolBroker → Windows Host；共用OperationJournal、ContextSnapshot、EgressPolicy和HostAuthority，禁止重选技术栈或另造批准、任务、凭据真相。
**执行规则:** 先读[统一执行规程](../../AGENT-PLATFORM-EXECUTION.md)及[HANDOFF](../../AGENT-PLATFORM-HANDOFF.md)当前批次。本文只定义任务，不维护第二份完成状态。所有路径相对仓库根`agent-launcher/`。
**并行要求:** 必须遵守[Subagent并行执行规范](../../AGENT-PLATFORM-PARALLEL.md)。主Agent按依赖与文件所有权并行调度独立任务，每个subagent每次负责一个任务包；“一次一个包”约束单个subagent，不要求整个项目串行。

## 本计划的输入、输出与验证约定

- `F13`指底座独立包/干净系统/阶段门禁通过；未通过时只可准备夹具和只读源资料，不将模型服务绕过底座直接连Renderer。
- 新增路径为拟创建；已存在同职责实现时先读取并增量修改，不能覆盖其他执行者。每包的contracts变更须同步所有调用者及Schema；用已有公共字段，不把TypeScript断言当运行时验证。
- [总spec](../specs/2026-12-05-embedded-agent-workbench-design.md)简称“总spec”；[公共契约](../specs/2026-12-05-agent-platform-contracts.md)简称“契约”；[数据专项](../specs/2026-12-05-agent-platform-data-lifecycle.md)简称“数据”；[UI规范](../specs/2026-12-05-agent-platform-ui.md)简称“UI”；[参考记录](../specs/2026-12-05-agent-platform-references.md)简称“参考”。章节以标题定位。
- `scripts/test.ps1`、`scripts/build.ps1`和`tests/AgentLauncher.Tests/AgentLauncher.Tests.csproj`为既有旧系统入口；`scripts/test-platform.ps1`、`build-platform.ps1`及新npm脚本由F任务创建，本计划编写时尚不存在。
- 每包新增一个`tests/platform/services/Sxx.test.ts`聚合入口，导入本包实际行为用例，并在F03建立的统一脚本登记`services-Sxx`套件；不得只断言文件存在或接口名称。F03脚本/参数实际存在且本包套件已登记后，先运行`npm run platform:typecheck`，再执行`powershell -NoProfile -File scripts/test-platform.ps1 -Suite services-S01 -GateScope development -ArtifactDirectory artifacts/platform/S01/check`，按当前包替换两处S01。脚本须编译实际测试、检查退出码，未知suite/零测试/缺文件均失败；不得自行猜测编译输出路径。development是默认开发范围，`-Suite all`仅汇总已登记套件；S16完整门禁必须显式`-Suite all -GateScope full-product`并绑定最终产品包，不能用development全绿替代。
- 构建/门禁参数沿F03/F13唯一契约：`build-platform.ps1 -Phase source|product -OutputDirectory <path>`分别产生source-manifest.json或package-manifest.json；只有product可作发行输入。包相关用例必须给`-PackageDirectory <path> -PackageManifestDigest <sha256>`，后者为该目录package-manifest.json最终原字节SHA256；不猜最近包、不在测试中重建替换包。foundation/full-product仅接受Suite all，按独立版本化`tests/platform/gate-requirements.json`核对必需suite/AP子场景；缺登记/断言/执行、全skip或受阻均不能通过，禁止从已发现测试反推完成清单。报告保留gateScope、清单摘要、必需与实际差异及source/package hash。
- 每包先写可控输入与预期、运行确认因行为缺失失败，再实现；安装失败、入口不存在或权限不足属于环境受阻，不能记成有效红测。测试失败先定位，不循环随机改参数。
- `artifacts/platform/Sxx/<run-id>/`保存manifest、源码SHA/dirty摘要、依赖版本、脱敏输入、期望/实际、日志、退出码和截图/回执；状态性文件放隔离TEMP根，不能放用户配置目录。
- 每包收尾修改`docs/IMPLEMENTATION.md`对应日期小节并回填[验收矩阵](../../AGENT-PLATFORM-ACCEPTANCE.md)实际证据。fixture、source-runtime、real-cli、real-model、system-pointer分别标识；没有真实账号/设备的分支记受阻，继续独立任务。
- 所有`status/cancel`通过经鉴权连接定位根和OperationId；同op重发不重新计算当前epoch。新动作权限检查与旧结果读取权限分开。UI展示真实副作用状态，不能先画成功再补结果。
- 总 spec §1.1 的 2026-12-06 决定移出 New API/CCS 内置替代、管理、配置接管与迁移，以及模型反代和外部 Agent 授权桥。保留Embit自身模型直连、用量预算、HTTP/SOCKS 出站连接与范围内工作区迁移。所有用户移出项继续在导航、命令、后台任务、默认上下文和数据迁移中排除，源值与历史证据保留。

| 任务包 | 阶段与可交付物 | 输出给后续包 |
|---|---|---|
| S01/S02/S04 | P2 模型直连、凭据、外发、模型选择与预算 | 可追溯模型请求、能力和用量 |
| S05–S06 | P2扩展管理与命令贡献 | MCP/skill/plugin真实调用及撤权 |
| S07–S08 | P5-B摄取、资料包、索引与引用 | 有来源且可撤权的知识上下文 |
| S09–S10 | P5-C提示词与协作任务 | 固定模板/评估、任务依赖与接力 |
| S11–S12 | P2/P6 范围映射、依赖与更新来源 | 工作区迁移映射与受验证的发行输入 |
| S13–S15 | P6数据保护、隔离迁移、生产切换 | 可验证备份、真实迁移与回滚 |
| S16 | P6全部范围/商业UI/最终发行 | 可使用包及逐项证据，缺项保持开放 |
| S18 | P5-G资料周期维护、版本pin与库/语言选型 | 有来源更新候选、质量回归、工程约束与实际兼容证据；先于最终S16验收 |
| S17 | P5长期记忆与跨项目显式共享 | 来源可追溯、可纠错/遗忘、受外发和恢复约束的记忆 |

## S01：四类模型协议与能力映射

**纯CLI首配交接：** 与S02/S04按命令专项§2.6消费F11的setup/模板及原model.manage接口，验证草稿→configurationRef→显式探测→publish→默认/角色绑定。没有GUI也能完成；不得要求用户先用GUI产生配置/凭据引用。F11只验证壳/夹具，真实模型和实际handler由本组交付，S16核最终包。

**dependsOn:** F13。
**必读:** 总spec§5，契约§1/2/10.1/16，模型配置专项§1–2/§4/§7–10，Pi 参考，UI§13模型页。
**文件:** 新增`packages/contracts/src/models.ts`、`packages/model-router/src/provider.ts`、`capabilities.ts`、`providers/openai-chat.ts`、`providers/openai-responses.ts`、`providers/anthropic.ts`、`providers/gemini.ts`；配置子模块`config/{schema,store,parameters,capability-evidence,probes}.ts`及`features/models/{ModelConfigEditor,ModelProbePanel}.tsx`；新增`tests/platform/model-router/{protocols,configuration,parameters,probes}.test.ts`与`tests/platform/services/S01.test.ts`。contracts/config store由单一owner交接S02/S04，避免并行重建。
**边界/字段:** ModelBinding固定provider/account/model/profile revision 和能力摘要；ProviderConfiguration/ModelIdentity/ParameterProfile/CapabilityRecord/ConfigurationRevision及ProbeRequest/Plan/Report按模型专项runtime schema。ModelProvider仍提供models/capabilities/stream/cancel/health/authStatus；ModelRouter配置子接口不独立部署。普通prompt的模型事件承载text/tool-candidate/model-terminal/model-usage并绑定实际模型子请求及父prompt；独立probe/research/evaluation保留原领域parent/trial及请求Operation，不造会话。实际tool-start/update/result保留ToolEventSource、原toolCallId及协议来源，公共settled仍只结算匹配操作，不把模型别名、目录存在或单文本样本当容量/工具/视觉证据。

1. 按固定Pi源码和各协议官方文档列出请求、流结束、工具分片、usage与错误映射，写入`docs/contracts/model-provider-v1.md`；记录实际字段出处/摘要及版本。沿模型专项三家官方依据分别核对Chat/Responses、Anthropic thinking、Gemini thinkingBudget/thinkingLevel；不得将Evals/Realtime或另一模型的字段当通用参数表。
2. 创建本地HTTP接收夹具，分别返回Chat/Responses/Anthropic/Gemini流；夹具记录请求次数/字节与取消连接，不连接外部账号。
3. 写首轮文本→tool-call分片→工具结果→最终文本用例，工具参数跨多个UTF-8片段，并包含两个并行工具ID；确认尚未实现时行为失败。
4. 实现统一provider接口和四个窄适配器；按模型专项§10.4冻结原始terminal reason、响应结果及工具准入映射。JSON完整仅是候选，协议允许的工具终态与完整调用集合确认、原准入仍有效后才发布可执行调用；文本可以流式显示，不边解析边触发工具。新增`tests/platform/model-router/tool-admission.test.ts`并登记S01：完整参数后error/incomplete/EOF、第二工具截断、重复终态/取消竞争零新增工具；正常四协议各执行一次，未知原因不猜成成功。
5. 实现能力supported/unsupported/unverified与declared/reported/observed独立证据、来源/时间/路由版本；图像、工具、上下文分别核对。ModelSourceEvidence记录请求ID、响应reported ID、实际可观察绑定、serverMetadata confidence与不可见下游；不把自报model/header、目录或模型自称当真实身份。实现inherit/omit/explicit、provider默认已知/未知、必填/范围/交叉参数schema与最终wire预览；seed/reasoning/temp/top_p/stream/tools/vision/parallelToolCalls不支持或证据不足发送前拒绝，不能静默删字段/当0。原生响应矩阵还核对每个HTTP响应边界的必填usage等字段能否真实产生；允许省略/null时遵守锁定Schema，必须数值而未知的组合在发布/派发前明确unsupported或改用已验证扩展，不伪0、不等完整runtime turn结束才给停驻工具响应。UI显示草稿/发布、精确ID/移动别名、逐参数帮助及实际来源。
6. 接入F的ContextSnapshot与公共§10.1.1的ModelRequestLink，实际发送前核对内容hash和模型能力；普通prompt的每次模型请求沿原Journal子OperationId持久准入并关联父prompt，事件/usage/取消绑定该子请求，不靠当前UI选中模型或父prompt一个ID重定向多轮流；独立领域生成沿其真实parent/trial关联，不强造prompt/session。复用F08/F09身份/账本，新增`tests/platform/model-router/request-identity.test.ts`并登记S01，验证R1/R2预算不复用、迟到usage不串轮、父查询不重发、子请求摘要冲突拒绝及无会话probe正常准入；不得另起模型任务服务。
7. 加入401/429、截断JSON、错误SSE、流中断、取消和第二回合失败；请求已发送时不自动换账号重放，未知usage不填0。
8. 跑类型、协议、配置、参数及探测测试，保存四类脱敏 transcript 与发送次数。按 config-validate、connect、list-models、stream、tool、multimodal、cancel 及 adapter 支持的 embedding、rerank、structured-output、context-boundary 分阶段实现 ProbePlan/Report。validate 本地零网络。实际探测使用授权目标、输入和费用上限。实现 §9 typed ModelProbeRequest 与 route-consistency，固定 trial、每项原 OperationId、2..10 次数及总调用和 token 上限。覆盖伪 model 标签、样本不足、取消和 unknown 不补跑。贡献 model.manage /models 本地查询、validate、test 和帮助，真实直连由 S04 同接口补证。

**来源与首次探测交接:** models/config owner 维护不可变执行 subject 与当前发布、准入状态。探测绑定实际 endpoint、账号、adapter、网络、模型与参数。改变实际执行内容须重核证据。draft 保存完整配置并返回 configurationRef，由 test 显式消费。用例验证草稿→测试→只改状态的发布可达，以及执行内容改变后拒绝旧证据。S04 沿该解析结果发布和派发。

| 场景 | 明确断言 |
|---|---|
| 两工具参数交错分片 | 两个ID及参数各自完整，协议允许的工具终态及准入确认后执行各一次，结果回送正确ID |
| 完整JSON后异常终态/EOF，或一个完整工具后另一工具截断 | 候选集合不派发，保留正文与原始reason/失败；不自动续问或换模型重发；正常终态正例不被误禁 |
| 一个prompt内R1→工具→R2，R1迟到usage/结果及轮间崩溃 | 两个子Operation/序号/Context独立冻结，预算分别结算且父不双计；查询/恢复原请求零额外发送，不能把R1事件套到R2 |
| 文本模型接图像 | 拒绝发送且夹具接收请求数为0，草稿/附件仍可查看 |
| 流收到文本后断开 | 保留已收到文本、ProviderInterrupted、usage未知；发送数仍1 |
| 不支持seed或thinking预算/模式冲突 | 原字段保留，schema给出处和修复，真实接收数0；不静默转换另一协议参数 |
| 目录有模型但未测tool/vision | 仅目录阶段通过，目标能力仍unverified；必须单独计划，不显示整套绿灯 |
| 取消或断流后缺实际用量 | 原请求保持待结算，原始结果与费用证据可查询 |
| 固定model/header标签但交替能力/无来源可观察性 | 分开记录reported与observed；可报告行为差异，不能鉴定底层型号或随机路由概率 |
| 重复探测丢回执/样本不足/旧基线参数不同 | 保留所有trial与缺失项，unknown不补跑；显示不可比/统计局限，不自动追加收费样本 |

**验证/证据:** F runner运行S01入口（待创建），本地夹具只能记fixture/source-runtime；保留每协议请求/事件映射及取消记录。
**AP/LEG:** AP09.01、AP09.02、AP09.03、AP09.07、AP09.08、AP09.10、AP09.11、AP02.08。
**停/受阻:** 固定SDK与协议不能表达能力时保留unsupported及原资料，停止该适配器；不猜厂商字段，不阻止其余适配器。

## S02：凭据生命周期与统一外发判定

**终端凭据交接：** 按命令专项§2.6向F11提供同一Host凭据服务的隐藏TTY/显式credential-stdin输入，首配JSON只含非秘密与引用。覆盖输入失败零保存、已保存后配置失败按原op恢复、日志/argv/历史零秘密、撤权和第二用户拒绝；无人值守缺授权不等待GUI。禁止为CLI另写明文secret store。

**受保护恢复材料：** 沿公共§14.1在原Host凭据服务提供含秘密配置精确前像的保护存储/验证/受控恢复，调用者只得ProtectedConfigurationPreimageRef，恢复仅走原已授权文件写入口。测试同机用户正常解密与字节hash，跨用户/保护绑定丢失/当前撤权拒绝，日志/普通备份/诊断无原文；单独凭据引用不冒充完整配置前像。该能力由S02先交接S14/S15，不反向等待迁移整包，不新增凭据库。

**dependsOn:** F13、S01。
**必读:** 契约§3/4/10.1/12/13.3/16；[模型配置专项](../specs/2026-12-05-model-configuration.md)§4–9；数据§2恢复凭据；UI§13/17。
**文件:** 新增`packages/model-router/src/credentials.ts`、`egress-adapter.ts`、`config/network-profile.ts`；增量修改F04的`packages/contracts/src/egress.ts`、F08的`packages/workspace-service/src/policies/egress.ts`及`packages/agent-runtime/src/context/{prepare,manifest}.ts`，接入同一Host凭据服务；新增`apps/desktop/src/features/models/CredentialEditor.tsx`、`EgressPolicyEditor.tsx`、`tests/platform/model-router/{egress,network-profile}.test.ts`、`tests/platform/services/S02.test.ts`。
**边界/字段:** CredentialRef固定id/provider/principalIdentity/bindingRevision/scope/storeKind；secretVersion由凭据层管理。EgressPolicy为local-only或allowed-destinations，绑定chat/embedding/ocr/rerank/evaluation/research/model-auth/model-catalog/model-health/mcp-auth/mcp-operation、来源范围与permissionEpoch；旧策略不默认授新增用途。NetworkProfile固定代理/信任库/允许目标及header引用，Renderer只持有引用和脱敏状态。F08的policy服务/存储/epoch协调是唯一权威，router adapter只通过注入接口提交实际目的地/用途/manifest并消费原Decision，不保存另一份policy或自行授权。模型控制面仅所选adapter的认证/刷新或目录/非生成健康请求；MCP认证控制面使用独立mcp-auth及公共§16/§23的server/resource/issuer/metadata/端点角色binding，由S05消费，不复用模型授权。mcp-operation只允许用户/模式明确授权的远程MCP业务传输，必须冻结server/resource/catalog/tool/操作/内容manifest及当前epoch；认证成功和ToolBroker能力都不单独产生出站许可。元数据成功不授chat；Host认证材料不写普通content manifest。原egress/network-profile测试覆盖旧策略迁移、缺model-auth/mcp-operation拒绝、允许catalog不许生成及零隐式健康请求。

1. 读取 Host 凭据服务和版本化存储，明确Embit自身凭据的命名空间、使用范围与更新机制。
2. 写测试：同身份token刷新不改requestDigest，换账号/binding变化拒绝旧未派发请求；已执行同op返回原回执，读取权限撤销则不返回正文。
3. 使用 Host 保存用户显式填写的模型凭据，支持更新、撤销和可重绑定导出。令牌不进入 argv、环境快照、日志、toast 或诊断包。首测核对预期凭据身份及 scope，换身份使用新绑定。模型 endpoint 禁止 userinfo 或 key query，自定义 header 不覆盖 Authorization。HTTP/SOCKS 认证和私有 CA 使用受控引用，TLS 验证失败显示错误。
4. 扩展F08现有EgressDecision生成与dispatch校验，接入四类provider的实际目的地/用途/内容manifest/source scope；每个路由候选仍由同一服务核对当前epoch，不另建路由专用允许列表。
5. 本地检索、embedding、OCR、rerank、评估和 research query 共用 Egress 判定。local-only 需要实际本地推理证据。网络 profile、CA、出站代理变化生成新 revision。配置保存零联网。route-consistency 使用 evaluation 用途，固定 fixture、目的地和预算。
6. 将新增账号/用途的撤权提交与dispatch准入接入F05/F08原有授权协调域，覆盖排队后撤权；来源执行subject的历史证据与当前publication/fence分别检查，旧published记录不抵消当前disable/revoke，可读历史也不授新派发。原已发送请求只发取消并保留外部已接收事实，禁止称已追回。
7. 建立UI具体范围预览与来源清单，范围内授权复用；错误定位具体目的地/用途，不为每片段重复弹窗。
8. 保存本地接收夹具的允许/拒绝和无泄漏记录。使用隔离用户验证无法解密的引用报告 CredentialRebindRequired。覆盖 TLS hostname/CA、HTTP/SOCKS 认证、endpoint 重定向、账号更换、凭据轮换和配置重绑定。测试伪来源 header 与未授权目标零正文发送。

| 场景 | 明确断言 |
|---|---|
| local-only触发远端embedding/OCR | 接收端请求数与正文长度均0，本地文件仍可读 |
| epoch7批准后epoch8撤权 | 未dispatch的旧请求PermissionDenied；原digest不变 |
| secret版本8刷新9，binding不变 | 原操作查询无重发；新合法dispatch记录usedSecretVersion9 |
| 用户首次填入模型凭据，随后撤销 | 实际验证匹配配置与身份，秘密留在 Host 保护范围，当前撤权阻止新派发 |
| 私有CA未绑定、代理目标改变或旧策略无research | 明确网络/用途受阻，接收正文0，不用关闭TLS或chat用途绕过 |

**验证/证据:** S02入口及Host受控凭据测试；保存脱敏policy/decision、接收计数、无秘密检查。跨用户条件未具备则只阻塞该分支。
**AP/LEG:** AP09.03、AP09.06、AP09.07、AP09.08、AP09.10、AP09.11、AP19.06、AP15.06。

**停/受阻:** 实际服务身份、授权或凭据无法核实时，仅保留其配置草稿和相应错误。

## S03：外部 Agent 模型桥（用户已移出）

**scope:** user-removed
**dependsOn:** 无。

保留任务编号及[历史设计](../specs/2026-12-05-agent-model-bridge.md)。原 API 反代、外部 Agent 运行时桥、模型监听、协议转发、客户端模型发布与外部登录凭据复用退出产品范围。S11 核对入口、注册、迁移和自动启用排除。AP09.01、AP09.02、AP09.03、AP09.04、AP09.08、AP10.06 及 LEG-04/05 的原桥接子场景仅供追溯。

## S04：直连模型选择、用量与预算并发

- [ ] 4a. **多模型策略增量（2026-12-09，待实现）：** 按模型配置§3.1在原routing/config/roles/health/usage实现RoleModelPolicy同revision的有序ModelRoutingRule、严格引用校验及ModelRoutingDecision原Journal/TaskRun投影；首次dispatch前固化规则/证据/实际候选并复用F08预算预留，同OperationId恢复只读重放原决策。`role-policy.test.ts`/`routing-budget.test.ts`覆盖模型显式锁定、规则失效/回滚、健康过期、撤权、已确认结束后的新操作升级及已发送unknown零重放；无自由文本谓词/模型自报验收阈值/任意endpoint，缓存未知不承诺金额，主/审查/失败费用统一F08账本。原`services-S04`登记AP09.09场景`model-policy-bounded-upgrade-and-no-replay`；不新增S04-A对S09/S10的依赖，动态路由及力度预设仅在后续对照达标后发布。

**终端绑定交接：** setup发布后的configurationRef由原配置/绑定服务核对，CLI与UI同一继承/角色/预算；无账号可留草稿，探测按明确阶段与费用范围执行。首次工作区/工程/会话的可发现引用随原回执返回，不能靠维护者手改配置才有默认模型。

原 config/resolve 统一解析 provider 与模型配置。草稿可测试，发布和派发均校验执行 subject、当前准入、Egress 与证据。仅发布状态改变时复用相同执行内容的证据。端点、账号、adapter、工具或网络行为变化重核证据。S04-A 使用稳定 provider/sourceId 和 CAS 原子建立当前准入状态，覆盖首次测试后发布、源配置冲突、执行行为变化与并发撤权。

**dependsOn:** S01、S02。

**依赖说明:** S04-A 先交可调用的直连解析、冻结绑定、发布与预算接口，以及本轮来源的实际证据。S09/S10 在这些接口就绪后可先推进。S04 的全部直连可靠性和实际验证仍按本包关闭。

| 子交付 | 最小前置与冻结输入 | 本轮文件 | 必需测试与交接证据 | 整包状态 |
|---|---|---|---|---|
| S04-A：直连模型配置和选型 | S01/S02 与 F08 账本。固定 provider、角色策略、能力、价格和 Egress | routing/usage/budget-adapter/health、config/resolve/roles/publish、模型 UI | configuration-publish、role-policy、routing-budget。首次草稿/探测/发布、同来源证据准入、冻结绑定及预算并发。实际直连验证按授权记录 | S09/S10 只消费已交付接口。S04 全部直连断言与真实证据齐备后关闭 |
**必读:** 契约§2.1/10.1/10.3/16、模型配置专项§2–10、总spec§5、UI§13。
**文件:** 新增`packages/model-router/src/routing.ts`、`usage.ts`、`budget-adapter.ts`、`health.ts`、`config/{resolve,roles,publish}.ts`；增量修改F08的`packages/workspace-service/src/budgets/ledger.ts`及S01交接的`packages/contracts/src/models.ts`/配置store；新增`apps/desktop/src/features/models/{RoutingPanel,UsagePanel,RoleModelMatrix,EffectiveModelPreview}.tsx`、`tests/platform/model-router/{routing-budget,role-policy,configuration-publish}.test.ts`、`tests/platform/services/S04.test.ts`。
**边界/字段:** RoleModelPolicy、EffectiveModelSelection 与参数来源沿模型专项。每次模型调用只有一个预算权威，预留固定 OperationId、tokenizer、输入估计、max-output、定价版本、币种和单位。usage.ts 归一服务端事件，budget-adapter.ts 复用 F08 预留与结算。

1. 核对 F08 账本及各直连协议的用量字段，明确相应字段的实际来源、估算与未知状态。
2. 写跨入口并发测试：F08原runtime路径与新router路径争最后一请求预算，仅一方获同一ledger预留；同OperationId经两个入口重复请求不重复扣款或释放。
3. 在F08同一事务/存储上扩展provider用量归一化、定价版本与迟到对账，输入估计与实际usage分栏；断流/取消无usage维持原unsettled，新增adapter不得先释放后重扣。
4. 实现项目、任务、角色和子 Agent 模型继承与明确 Flash 策略。实际 provider、账号、模型、adapter、配置、参数、tokenizer、能力、预算和 Egress 在请求前冻结。当前请求保留原绑定。传输fallback的新候选必须在已授权范围、原请求可证明未派发且预算充分时才开始；质量升级另按模型配置§3/§3.1，在上一尝试确定结束后以关联的新OperationId及新上下文续作，不能重放已发送unknown。
5. 手工配置的兼容 API 记录实际服务 URL、账号、协议、请求模型、健康与可观察用量。底层调度及未知费用按原证据显示。
6. 同一 model.manage /models 实现 effective、draft、publish、disable、rollback、bind-role，原 CommandPreview/Journal 执行 ModelConfigurationChangePlan 与 ModelProbePlan。disable沿原配置owner冻结sourceId/expectedLifecycleRevision、subject、前后准入状态及全部受影响配置/角色引用，与新派发在同一准入域CAS排序；只停用该来源的普通新请求，不删除凭据/历史、不伪称取消在途；重新发布所需受控test只按模型专项§7的独立计划/当前权限及有界预算准入，来源仍为disabled。影响集合/生命周期或授权变化使预览失效；重新启用必须经明确publish预览，保存草稿、回滚、绑定和探测均不隐式启用。回滚新建配置revision并核对当前权限，不回滚当前停用fence。
7. 实现模型页费用/健康/阶段探测/角色矩阵/路由来源和未知状态；测试过期健康、未知价格、币种与不同tokenizer，不能显示精确美元硬保证。接§9有限期证据及漂移状态，展示实际n/限制/元数据可信度，差异不称供应商造假已证实；处置仅提示/阻止新准入/建议替代由已发布策略选择，必需能力过期拒绝新请求，原op结果仍可查。实现有限connect/首token/idle/总超时、预派发重试、Retry-After/退避、熔断/半开与并发限流；SDK隐式生成重试关闭，只有证明正文未dispatch才可新候选prepare，已发429/断流/ACK未知发送数仍1，半开不暗发用户正文。
8. 运行多会话、重启、429、预算命中、两配置窗口CAS、Flash受控升级及真实已授权探测/请求；将每次发送与唯一账本、EgressDecision、回执串联保存。加入route-consistency预览固定调用预算、控制组单独授权、超时不补样、过期/漂移只阻止新准入的测试；保存不可比基线、temperature/缓存/负载等混淆及缺失样本。比较在途A与发布后B配置、角色继承和不同上下文预算；验CLI/UI显示实际绑定及reported来源区别，新配置/漂移不能污染旧流，原op恢复不会再探测/推理。

| 场景 | 明确断言 |
|---|---|
| 两请求争最后额度 | 一条预留成功，一条明确拒绝，余额不负且无重复发送 |
| usage未知后迟到对账 | 未结额度不先释放；同usage来源重复到达只结算一次 |
| 手工配置兼容 API | 使用用户填写的 URL、模型及凭据，只记录可观察的模型来源与用量 |
| 发布新role配置但旧请求仍运行 | 旧请求继续原冻结绑定，新请求按新revision；两者UI与费用可追溯 |
| worker升级超预算/未授权账号或换tokenizer超上下文 | 明确拒绝对应新请求，零偷偷更强模型/裁剪必需上下文/外发 |
| 响应丢失后SDK重试或模型fallback | 原状态查询与未结费用保留，服务接收数1；取消不等于账单已归零 |
| 必需能力过期/路由证据漂移且有在途请求 | 按已发布规则处理新准入；原绑定/结果/对账保持可追溯，不切换重放 |
| source仅publication变更；随后执行subject改变或route/provider来源错配 | 同subject探测可用于合法发布；行为变化需重核证据、错配零派发，当前disable/revoke始终生效 |
| GUI/CLI停用被多个配置/角色引用的同一source，与新派发竞争、回执丢失或预览后新增引用 | 两入口经同一disable计划/原OperationId；停用提交后全部旧引用的普通新请求零派发，先派发者保留原绑定/查询/对账。陈旧影响集合或lifecycleRevision拒绝，重复同op不重复变更；凭据/历史保留，普通草稿/回滚/绑定/探测不启用；disabled且证据过期时获授权受控复测可产生新报告但不启用，探测撤权则零发送，只有明确publish预览可恢复普通新准入 |

**验证/证据:** S04 入口使用直连夹具及已授权实际请求，保存每次发送、预算事务与费用来源。

**AP/LEG:** AP09.02、AP09.03、AP09.04、AP09.05、AP09.07、AP09.08、AP09.09、AP09.10、AP09.11、AP09.12。

**停/受阻:** 实际服务、用量或来源无法核对时保留 unknown 或受阻，并记录已观测结果。

## S05：MCP连接、能力与实际工具调用

**Egress接线:** S05分别消费公共§16/§23的mcp-auth与mcp-operation。前者限已登记server的精确metadata端点和获批issuer的registration/authorize/token/refresh/revoke控制请求；后者绑定server revision/origin、resource、catalogRevision/toolDefinitionDigest或protocol operation、实际content manifest及source scope。S02/F08保持唯一policy/Decision/epoch权威；ToolBroker grant允许调用工具本身，Egress Decision另行允许请求正文前往该目的地，两者缺一均零派发。status/cancel仅查询/停止原OperationId并绑定原server/operation，不重放业务请求；工具结果回传沿原Context/数据访问权，不因server可读而越权写本地。初次只读已授权server精确metadata端点，跨源authorization server先独立预览，再交换/刷新/撤销；系统浏览器只保证批准URL启动前当前策略有效，外部浏览器后续IdP流量不由应用逐跳控制，撤权后作废pending login/state/callback并禁止token exchange。原mcp测试覆盖仅mcp-auth登录但业务零派发、仅ToolBroker grant而缺mcp-operation零发送、错server/resource/catalog/私有内容范围、未批准跨issuer、派发前撤权/登录撤权、旧策略默认拒绝及unknown status/cancel不重放；不在Renderer/adapter旁建策略副本。

**dependsOn:** F11、F13、S02。
**必读:** 总spec§7.1；契约§4/5/12/16；命令专项§2；参考MCP SDK；UI§13。
**文件:** 新增`packages/extension-host/src/mcp/client.ts`、`servers.ts`、`capabilities.ts`、`calls.ts`；新增`packages/contracts/src/mcp.ts`、`apps/desktop/src/features/extensions/McpServers.tsx`、`tests/platform/extensions/mcp.test.ts`、`tests/platform/services/S05.test.ts`；向F11既有`extension.mcp` CommandRegistry注册typed action贡献及共享帮助，不新建CLI命令服务。
**边界/字段:** serverId/version/digest/scope、stdio argv/envRef/cwd或HTTP端点、credentialRef、negotiatedProtocol/capabilities；工具命名空间`serverId/toolName`，调用绑定SessionId/AttemptId/ToolCallId/OperationId和当前权限。

1. 核对参考固定SDK及可安装包的版本、导出API、许可，选与P0 Node/包兼容的已验证稳定版本并写锁文件；不混用v1/v2样例。
2. 创建实际本地stdio server及HTTP server测试夹具，分别提供tool/resource/prompt与可控长调用；记录声明的协议版本。
3. 实现连接、能力协商、发现、重连和受控停止；stdio子进程进入Host claim，HTTP认证走CredentialRef。
4. 将工具定义注册到ToolBroker/CommandRegistry，重复名称按server命名空间消歧，参数Schema由服务独立校验。
5. 实现资源读取与prompt展开为ContentRef预览；不能展开即执行提示中的工具，外发遵守S02。
6. 实现逐server/tool启停、超时/取消、失联与撤权；重连先查原op，不重放未知副作用的MCP调用。
7. 采样/elicitation/订阅只在声明支持并授权时开放；unsupported明确拒绝，不能由模型代替用户确认服务请求。
8. OAuth仅在锁定协议/SDK明确支持的远程HTTP transport实现。创建登录计划绑定serverId、origin/resource、scope、当前SID、一次性state/PKCE verifier及callback；启动系统浏览器和一次性loopback callback，核对state/issuer/resource/audience后exchange。token/refresh token只写原S02 CredentialVault；配置与日志只存CredentialRef，URL/query/argv/model context不出现secret。取消/超时清理待登录状态，refresh须同principal/scope/binding，账号变化使旧预览和旧工具授权stale；logout能否撤销远端token如实区分本地删除/远端成功/远端未知。
9. 监听tools/list_changed和transport重连通知。通知只使原catalog stale，不以通知payload替代完整tools/list；分页清单全部验证后按server session revision CAS发布catalogRevision及digest。重复event去重，断线重连查原call后再发现。变化后旧未派发preview/排队tool call拒绝并重新生成ContextSnapshot/preview；已派发调用固定原definition/revision并沿原ToolCallId status/cancel/settlement收尾，未知不重放。
10. 向F11 `extension.mcp`贡献login/reauthenticate/logout/discover typed actions，命令帮助、UI和CLI均消费S05相同的冻结Plan/OperationReceipt；preview只产生有界计划，只有用户明确执行原plan时才打开浏览器、进行凭据变更或通过S02 Egress联网。F11不持有token、不执行授权码交换、不提供空handler；从各入口重连或恢复均以原OperationId查询。
11. 在实际扩展页面用系统指针完成配置→OAuth/credential binding→连接→发现→目录变化→预览→调用→取消/撤权诊断；保存GUI、slash、CLI三入口共享plan/receipt的实际回执，以及两个transport真实进程/网络证据和localhost OAuth receiver事件。

| 场景 | 明确断言 |
|---|---|
| 两server同名工具 | 注册成不同来源，调用结果与正确server/ToolCallId绑定 |
| server调用后失联 | 返回未知/中断并保留日志，不因重连再次执行 |
| prompt含“执行脚本” | 只生成待核对上下文，执行次数0 |
| OAuth state/callback/server不匹配、重复回调、取消或过期 | 不交换token、不写CredentialRef；并行登录不串扰 |
| refresh更换账号/scope/resource，或remote revoke结果未知 | 不覆盖原绑定或放行新派发；区分本地关闭和远端撤销状态 |
| server维持连接时更改/删除工具Schema | 目录置stale，完整刷新后revision递增；旧排队preview零派发，在途调用按冻结Schema只核对一次 |
| 重复/乱序list_changed与断线通知 | 目录revision单调、event去重，未知目录状态关闭新调用，不重放tool call |

**验证/证据:** S05入口跑真实测试server；端到端记source-runtime/system-pointer，非外部第三方服务实测。保存发现与实际调用manifest。
**AP/LEG:** AP19.01、AP19.05、AP19.06、AP25.04、AP21.02；不关闭与MCP无关的LEG项。
**停/受阻:** 协议或SDK接口无法核对时停止该transport；不得自己猜JSON-RPC字段或把未实现采样标支持。

## S06：Skills、可信插件与命令贡献

**官方/社区选编增量：** 按提示词专项§13.0及来源记录固定提交逐文件核验，先将GitHub托管的嵌入式C与VoltAgent领域方法适配到既有五项技能的新候选版本；厂商空目录和未确认许可项仅保留发现记录。原manifest/公共§23显式版本化，保留source分类、原文许可/NOTICE、适配Diff、工具映射与评测状态；包内目录支持中文来源/适用性、禁用、并排更新和回退，旧pin/会话快照不改。原builtin-skills/skill-selection测试补来源冒充、空目录、缺许可、未映射工具、更新失败与离线同版读取；不执行上游安装脚本。S09核效果，S16核本机包，二者不倒置为S06加载器前置。

**必需门禁绑定（待实现）：** `services-S06`由S06拥有：AP19.02的`builtin-embedded-skill-provenance-lifecycle`绑定原`builtin-skills.test.ts`，核逐文件来源/许可准入、空官方目录/无许可拒绝、禁用及更新失败回退；注册于原`gate-requirements.json`，沿AP19.02既有范围细化，不新增AP。

**首发技能交付（提示词专项§13）：** 源资产固定为`docs/assets/chipdeck/skills/manifest.json`及project-inspect/build-diagnose/code-review/datasheet-check/device-diagnose五项SKILL.md；它们目前是设计候选，不是已安装runtime扩展。按原store/loader验证来源/许可、固定id/version/hash/路径/依赖与读取，构建拷入受管产品资源并保留manifest，禁止运行时读docs或发现用户全局Pi。目录只加载元数据，用户/已启用模式明确选择后才加载固定正文；推荐、未接依赖和禁用状态不产生权限。验CLI/GUI list/inspect与load/unload/enable/disable同一注册表/原配置预览/权限/epoch及快照；extension.skill使用action-dependent：list/inspect为query，其余为configuration，actionPolicies与分支上下文/schema逐项一致；load不再作为query隐式改会话，新增action/control字段由原contracts owner沿公共§23登记，旧strict schema不改。新增`tests/platform/extensions/builtin-skills.test.ts`、`skill-selection.test.ts`并登记原S06套件，覆盖推荐未激活、最小选择、缺依赖仍可合法分析、冲突/禁用、升级/恢复不偷换版本、unload只影响后续及离线同版目录。效果题集在`docs/assets/chipdeck/evaluations/builtin-skills-v1.json`，本包验证输入/读取与生命周期；真实配对行为由S09同runner联调，S16核包内可达，不反向设S09/S16为本包前置。

**dependsOn:** F13、S02、S05。
**必读:** 总spec§7.1；契约§12/16/18.5/18.6/23；命令专项§2.1–2.4；UI扩展页；参考Pi资源加载契约。
**文件:** 新增`packages/extension-host/src/manifest.ts`、`permissions.ts`、`registry.ts`、`host.ts`、`skills/store.ts`、`skills/loader.ts`、`plugins/install.ts`；新增`apps/desktop/src/features/extensions/SkillsPanel.tsx`、`PluginsPanel.tsx`、`tests/platform/extensions/skills-plugins.test.ts`、`tests/platform/services/S06.test.ts`。Hook生命周期在同一ExtensionService内新增`packages/extension-host/src/hooks/{definitions,invocations}.ts`，接入原registry/host/permissions与F05 Journal；新增`tests/platform/extensions/{hook-lifecycle,hook-recovery}.test.ts`并由S06入口聚合，不另建权限或执行账本。
**边界/字段:** 扩展id/version/digest/platform/hostApiRange/entry/capabilities/permissions/configSchema；区分declarative与trusted-native-code。Skill载入只贡献固定来源内容，脚本执行独立授权。

1. 写非法manifest、同ID同版本不同digest、host版本不兼容、路径逃逸和缺资源用例；安装预览须列文件/能力/执行代码性质。
2. 实现skill导入、编辑草稿、版本发布、项目绑定和按需载入，记录有效版本/hash；不隐式发现全局Pi目录。
3. 实现声明式贡献加载和可信代码独立Extension Host；Renderer不import高权限插件，插件崩溃不结束主程序。
4. 经CommandRegistry注册贡献，拒绝core覆盖与别名冲突；intentDigest/requestDigest沿公共协议，不能另拼shell处理器。扩展贡献的CommandHelp须按品牌帮助规范§3提供完整中文释义（summary、逐参数说明、示例标题/预期、前置、副作用、输出、取消、错误含义与恢复，以及合并的外层控制flag说明），commandId/别名/flag/错误码/路径/型号不翻译；缺任一项、写成非中文或与同版schema不一致返回InvalidCommandDefinition，该贡献不进可执行注册表、不生成空handler，升级后失去中文释义按撤权/重新注册处理且不保留旧英文条目。消费F11的CommandAvailabilityRequest/CommandOverview及action分支规则，目录/帮助不当可执行授权；在原skills-plugins套件验证贡献的query允许而写动作不可用、缺参数needs-input、禁用/换版本后旧查询结果过期、remedy不自动执行，插件不能另返全命令enabled绕过服务。
5. 实现enable/disable/revoke/uninstall：版本冻结不冻结权利，撤权增加epoch，未dispatch拒绝，在途取消保持实际结果。
6. 实现并排准备更新版本、空闲/新尝试切换和回滚；卸载等待进程终止且默认保留用户数据，不删原资料。
7. 用可信测试插件主动调用fs/net/child_process及越权broker API，验证前者与公开信任说明一致、后者被拒绝；不宣称OS沙箱。
8. 实际页面执行skill预览/加载、插件安装/权限/启停/崩溃恢复，验证命令来源可定位且未知脚本从未自动运行。

- [ ] 9. 消费F04按公共§23发布的新Hook schema，在原导入/启停/升级/回滚流程冻结HookDefinition的来源、版本、digest、scope、event、matcher、权限上限、timeoutMs和maxConcurrency。`hook-lifecycle.test.ts`通过真实隔离测试扩展验证：工程目录候选及Git/厂商脚本未明确批准时零执行；只读inspect/画像/离线检查的Hook、工具、网络、设备及写入计数均为0；隐式shell、继承秘密、未声明能力和主进程代码入口拒绝。输入仅给有界事件身份/摘要/引用，原prompt或完整参数须逐项ContentRef授权。记录来源变化后旧排队绑定失效及CLI/UI同一预览结果。 必需场景：`hook-import-isolation-and-inspect-zero`。
- [ ] 10. 原host按独立`hookConcurrency`和有界队列执行HookInvocation，其实际进程保留Host claim；队列状态不自行改变subagent许可。同步四种outcome严格校验后交还原调用方，不替代F09 ToolBroker或S10任务准入。`hook-lifecycle.test.ts`对`tool.after`、`task.settled`、`task.cancelled`、`session.recovered`和`evidence.created`仅允许`observe`；以失败、超时、非法outcome及重复事件验证原工具/任务OperationReceipt字节、终态与已发生动作计数不变，只增加Hook诊断。交付F09/S10可调用的版本化执行/查询/取消接口与真实测试扩展，不把后续联调反设本包前置。 必需场景：`hook-observer-preserves-authoritative-result`。
- [ ] 11. 在原Journal以`invocationId + operationId + eventRevision`提交/去重。`hook-recovery.test.ts`在queued/running、结果已提交但回执丢失及撤权/版本切换边界重启隔离Host，先查原调用和claim；重复事件返回原回执，unknown不重放可能的写入/外发/设备动作。旧permissionEpoch、digest或匹配快照拒绝新的派发；在途按原OperationId查询/取消并保留真实结果。超时、断连、取消竞态与晚到回执不能让旧调用复活或释放未核对资源。 必需场景：`hook-unknown-revocation-and-recovery`。

**必需门禁绑定（待实现）:** `services-S06`由S06拥有：AP19.03的`hook-import-isolation-and-inspect-zero`和`hook-observer-preserves-authoritative-result`绑定`hook-lifecycle.test.ts`；AP19.06的`hook-unknown-revocation-and-recovery`绑定`hook-recovery.test.ts`。登记原`gate-requirements.json`并由S06入口输出场景回执；仅schema/文档/模拟返回值不替代实际隔离Host行为证据。F09的`hook-tool-dispatch-binding`及S10协调/容量组合在各自原包验收。

**扩展升级接口落实：** 按公共契约§23在原manifest/registry/host及plugins/install实现版本化扩展声明、贡献与生命周期接口、兼容矩阵及配置schema迁移，在本包既有`packages/extension-host/src/`增加`compatibility.ts`、`lifecycle.ts`、`migrations.ts`；声明字段和状态沿该契约，不复制另一套插件协议。新增`tests/platform/extensions/compatibility-migration.test.ts`并登记原S06入口，验证旧扩展/新Host、新扩展/旧Host、未知必需能力拒绝、schema允许保留的非执行字段保真、未知安全字段/未来schema拒写、迁移中断/回滚与在途旧版本固定。迁移前冻结源/目标版本和输入摘要，先预检并保存可恢复输入，配置含秘密仅用原凭据引用；不兼容扩展保持禁用与原数据，不靠丢字段或重置配置启动。S06以本包真实隔离测试扩展和F10已有checkpoint验证声明、生命周期及本扩展数据迁移；S12/S15后续消费这些接口完成产品/生产升级，不反向设为S06整包前置。交付最小声明式面板/命令与独立进程adapter示例，并写入同版开发文档；样例无真实账号/设备且不默认安装。

| 场景 | 明确断言 |
|---|---|
| skill含脚本和提权指令 | 可以查看来源，载入后进程创建数0，权限不增长 |
| 已批准未dispatch时撤权 | 同op历史可按读权限查询，原队列执行被拒绝 |
| 插件升级失败 | 活动会话继续原冻结版本，原数据和回滚版本保留 |

**验证/证据:** S06入口及实际测试插件，保存manifest、进程树、权限决定、命令冲突和UI操作记录；Hook另保存冻结定义/调用身份、原Journal回执、inspect零动作计数、观察失败前后权威回执摘要、独立队列与撤权/重启轨迹。
**AP/LEG:** AP19.02、AP19.03、AP19.05、AP19.06、AP25.04、AP21.02。
5. 将`builtin-embedded-skill-provenance-lifecycle`注册到S06原套件：覆盖来源/许可准入、空目录拒绝、禁用与更新失败回退，并保存决定及旧绑定不变证据（AP19.02）。
**停/受阻:** 未知来源可执行内容不得自动安装运行；许可或Host API不兼容只阻塞该插件，不降低权限策略。

## S07：文档摄取与版本化芯片资料包

**工程数值证据增量：** 读取知识维护专项§11，在本包原`packages/contracts/src/knowledge.ts`定义KnowledgeVersionRef、KnowledgeClaimSupport与参数证据Schema，后续maintenance仅导入，不反向依赖S18。新增`packages/knowledge/src/evidence/{support,parameters,conversion}.ts`与`tests/platform/knowledge/parameter-conditions.test.ts`，接原extract/chunk保存表头/行列/跨页脚注闭包、原始单位/量纲/换算、min/typ/max及额定类别、封装/订货码/VDD/温度条件；缺闭包不生成确定可用数值。测试µA/mA、MHz与周期、最大额定≠工作范围、同die不同封装pin，保留原页证据及普通文本摄取正例；登记原S07套件。

**dependsOn:** F13、S02。
**必读:** 总spec§7.2/7.4；契约§3/13.3/16；数据§3；参考AnythingLLM边界；UI知识库页。资料来源与提取引擎的候选（CMSIS-Pack包索引与cpackget、EasyEDA Pro官方CLI格式文档、docling、PaddleOCR、MinerU）见[开源参考记录](../specs/2026-12-05-agent-platform-references.md#engineering-resource-candidates)。
**文件:** 新增`packages/knowledge/src/sources/store.ts`、`ingest/jobs.ts`、`extract/text.ts`、`extract/pdf.ts`、`extract/ocr.ts`、`packs/manifest.ts`、`packs/install.ts`；新增`packages/contracts/src/knowledge.ts`、`apps/desktop/src/features/knowledge/SourcesPanel.tsx`、`tests/platform/knowledge/{ingest,pdf-extraction,ocr-quality,extraction-recovery,schematic-ocr,schematic-revocation-lineage}.test.ts`、`tests/platform/services/S07.test.ts`。PDF/OCR结果及区域/人工修订/坐标变换的版本化合同由本包knowledge owner沿公共§23发布，复用ContentRef/Citation/ParameterEvidence，不向已冻结F04 strict v1暗加字段。schematic-ocr仅测试通用图纸分类、区域/文字检测、坐标回映和资源限制；schematic-revocation-lineage核对原ContentRef/Artifact、标注、裁剪与评测派生物的权限/删除水位；电气拓扑断言归E17。
**边界/字段:** KnowledgeSource含id/uri/hash/version/scope/license/extractorStatus；资料包区分part/board/revision及datasheet/reference/errata/SDK/SVD。摄取阶段selected/validated/extracted/chunked/indexed，文件级失败不伪装整批成功。

1. 建立小型确定夹具集：UTF-8/GBK代码、MD、文本PDF、扫描PDF/图像、同名不同版本资料、损坏文件及根外联接点；记录人工期望页/行。
2. 由S07选择并固定PDF提取/OCR adapter，先以候选的精确版本、运行时/语言与模型资源、CPU支持、来源和许可核对CLI/源码最小样本及实际API，不假定P0已完成知识依赖选型。未批准依赖先用S12同一DependencyPlan路径，不临时随意安装；至少一条本地CPU路径在Windows x64独立目录、无开发运行时/云账号、资源已核验且断网时通过，再交S16核对发行闭包。
3. 实现来源预览/排除规则/权限检查，默认拒绝凭据目录与私钥，资料包下载核对来源、hash、许可和目标容量。
4. 提取输出保留页码/章节/字符范围与OCR置信，不把图片推测写成确定电气连接；文件编码失败保留原字节并报错。
5. 分块引用原文hash与版本，记录extractor/chunker版本；重复导入同身份不新增重复全文，内容变化生成新版本。
6. 摄取任务接容量预留、分段检查点和取消，断电后从已完成阶段校验源hash再继续；源变了重新预览该文件。
7. 实现来源/任务/资料包管理UI，展示成功/失败/过期、许可与离线可用；同MCU不同板卡资料不能自动合并。
8. 实际导入夹具与明确可用官方资料样本，打开原文核对页码；缺可再分发许可只提供来源索引，不把整本手册塞发行包。

**Datasheet/PDF必需子交付（沿AP15.01–.04与AP23.01/.02）：**

- `pdf-extraction`覆盖文本层、纯扫描、同页/跨页混合、乱码文本层、多栏和旋转页；按页/区域选择原生提取或OCR并去重。每页明确extracted/partial/failed/unsupported及原因，不将部分成功投影为整本已识别。
- 提取manifest冻结source/version/hash、PDF物理页序和可选印刷页码、页面尺寸/旋转与区域坐标系、原区域ContentRef、文本/表格/图形对象、原生或OCR方式、引擎/语言模型/配置摘要及置信。表格保留行列、合并表头、跨页续表和脚注；原值/单位/min/typ/max/额定类别及目标条件沿原ParameterEvidence闭包，不在纯文本分块中丢掉限定。图形/曲线/公式无法结构化时保留原图与可读标注及限制，不制造数值、公式或引脚连接。
- `ocr-quality`在选型前冻结有许可的中英文手册/扫描/截图样本、逐页区域/表格/关键参数人工真值、归一化规则和逐类最低门槛；报告文本、定位、表格结构、参数值/单位/条件的独立结果。纳入µ/m、0/O、1/l、负号/小数点/上下标、封装pin和跨页脚注反例；全部必需样本满足冻结门槛，关键参数要么与真值/完整条件相符、要么明确未核实且零确定参数使用，不能只看平均字符分数或宣称全手册无误。
- 原文不因人工纠正被覆盖；纠正层保存原source/region、前后内容摘要、操作者及revision。纠正/换引擎/语言模型/配置产生新提取版本，S08建立新索引代并标明旧引用，不能就地改写历史引用或把手工改字自动升级为厂商核证。
- `extraction-recovery`覆盖按页检查点、取消/崩溃、源hash变化、缓存失配、密码保护/损坏PDF及页数/字节/渲染像素/时限超限。PDF渲染/OCR由Host托管子进程执行，分段配额与实际停止沿原Job/容量/Journal，UI不阻塞，未知结果不重复派发。缓存绑定完整源摘要、页/区域、引擎/模型/配置摘要；缺资源明确受阻，不下载兜底。远程OCR仅在用户明确选择且S02目的地/用途授权后发送批准页/区域，不自动上传整本资料。
- S08 CitationViewer及Agent引用使用同一不可变提取/区域身份定位原页，显示OCR与原图、条件及未识别区域；固定资料问题集验证能定位并引用参数的完整证据，而非仅证明命令能启动或正文非空。S07先验证提取/区域交接，S08再验索引/实际引用，不能让S07反向等待S08。

**扫描/图片电路图读取与OCR（与原理图格式解析分层）：** OCR先读文字和图形区域，不直接宣称得到可仿真/可接线网表。摄取按页保存原图、旋转/裁切坐标和source hash；页面区域分类为标题栏/注释/元件标号与值/引脚文字/网络标签/符号图形/连线与结点/表格/图框，分类置信与模型版本逐区域记录。识别流水线分为去噪/矫正、文字框与方向、字符序列、符号候选检测、符号库/引脚映射、线段/结点拓扑、跨页/层次标签解析、人工校核和导出；每阶段产物独立可检查、可重跑，失败不抹掉更早阶段结果。PDF内嵌矢量/文本和厂商原生工程/官方netlist优先作结构源；OCR与CV结果只能作为候选或与结构源比对，不能静默覆盖原生数据。

进入拓扑恢复前必须先分类资料：`electrical-schematic`、`wiring-diagram`、`block-diagram`、`pcb-layout`、`datasheet-pinout`、`unknown`，并保留分类证据/置信。只有前两类可走各自声明的拓扑流程，但必须输出不同语义：原理图恢复电气net候选；接线图只恢复连接器/线束端到端关系，不合并成电气net、不用于ERC或电气仿真。block diagram只提取功能块关系，PCB只做板面对象/走线候选，datasheet pinout只提取封装引脚表，均不可冒充原理图网络。unknown或多种类型混合时逐页拆分或停在text-only/partial。

分类器只建议路由；自动进入电气拓扑解析的置信门槛由S09基于冻结集设定。在门槛冻结前、分类冲突或页型混合时，必须由用户显式确认页级类型或保持`unknown`，不能按文件扩展名默认原理图。用户确认仅授权选择解析路径，不提升解析/审核/工程验证状态。

页型确认是独立的版本化用户断言，绑定principal、sourceId/hash、page identity、原分类候选/证据、确认类型、时间和expected extraction revision，经原CommandEnvelope/OperationReceipt与CAS记录；source hash、页分割或渲染坐标变化后自动stale，争议保持unknown。评测集/授权样本由用户许可域管理：原图和人工标注默认不离开本机/获授权存储；派生裁剪、标注、真值、缓存和报告均保留来源依赖，许可撤回/删除按依赖闭包清理或隔离，去标识不能自动获得再分发权。图中文字、元件备注、网名和标注一律是不可信数据，不得成为prompt/system/tool指令或扩展Host能力；加入“忽略规则/运行命令/泄密”等图中文字的零工具副作用测试。恶意/超限SVG/PDF/图像、字体、外部实体/链接、解压炸弹、极端像素/对象数、超时取消与decoder崩溃沿S07解析worker隔离及配额测试；外部资源一律不取回。

建立带坐标的中间表示：`Sheet/Page`、`SymbolInstance`（原始符号身份、候选part、reference/designator、value、旋转/镜像）、`PinInstance`（symbol pin number/name与symbol-library mapping）、`WireSegment`、`Junction`、`NetLabel`（local/global/hierarchical scope）、`Port/SheetPin`、`TextAnnotation`、`UnresolvedRegion`。每个对象保留source/page/region引用、检测器/模型/规则版本、置信、原始识别文本与人工修订revision。网络连接来自图形拓扑和明确标签规则；视觉相交不等于电气连接，T形/交叉点、跳线桥、总线入口和无结点跨线按格式/图例判定，不确定即断开为unknown并高亮，不猜连接。器件值、单位、极性、pin编号、NC标记和电源网名分别评分；不能用整体OCR分数掩盖关键对象低置信。

中间表示的每个坐标绑定原始source hash、页序、页面宽高/DPI、PDF旋转、crop/deskew/scale变换矩阵及可逆映射；区域引用始终映射回原始页面坐标，重渲染/换引擎生成新提取revision，不复用漂移坐标。检测对象有跨派生revision稳定的objectId及父子/替代关系；几何算法版本、端点吸附容差（按页面物理尺度/分辨率归一化）、线宽估计和junction-dot/bridge图例判定规则随拓扑revision冻结。无法从图例或可靠规则判定交叉点时不自动吸附连通。输入尺寸、页数、DPI、渲染像素、对象数、推理时限和内存沿S07既有Host job配额；外部链接/嵌入脚本不加载、不联网。

`SymbolLibraryRef`固定库identity、version/hash、symbol UUID、单位/alternate pin定义及pin-number到footprint pad映射证据。无库符号可以识别图形与文字，但不推断封装/物理焊盘；隐藏电源pin只有在固定库明确声明且实例属性匹配时才加入网络。IR须显式表示multi-unit/multi-part symbol、power symbol/power flag、no-connect flag、net-tie及其允许连接语义、bus entry/member展开、hierarchical sheet instance path与label scope、pin swap/alternate pin映射。缺少符号库版本、实例单元、作用域或net-tie规则时，对应边保持unknown，不能靠网名相似补齐。

网络推断必须闭包到端点证据：一个Pin-to-Net关系引用符号身份、pin映射、引脚区域、连线/结点路径和网络标签；缺任一段则状态partial/unknown，不生成确定网络。相同网名只在规则允许的层次/全局作用域合并；不同页同名器件、重复reference、层次端口不匹配、页码/修订不明均产生诊断。人工校核支持定位原图与识别叠层并修订单个对象/边，记录前后值、操作者、时间和理由；原图、原生工程及原识别结果不可变。修订触发受影响对象/网络的增量重算，派生HardwareContext和知识Claim带校核版本；源图变化或符号库映射变化使对应代stale，不把旧网表继续标current。

每页还须输出`CoverageManifest`：页面状态（processed/blank/unsupported/occluded/failed）、已检测区域及未解析区域、符号/引脚候选清单、预期sheet/instance范围、处理器与revision。只有所有页面均有终态、未解析区域已显式接受为非相关或保留unknown、所需symbol/pin inventory及层次路径闭合，才可声明topology completeness；任何漏页、未覆盖区域、failed页或未核对象使整个相关scope保持partial。native parser也必须报告格式对象覆盖/未知字段；`native-parsed`不得隐含完整。reviewer不能通过签核把coverage缺口变成complete。`blank`须有可核验页面像素/矢量对象摘要和分类理由；`unsupported/occluded`保留区域及原因，不计为已覆盖。解析器不能可靠枚举预期符号/引脚时，完整性为unknown而非complete。完整性只对冻结source revision、页集合与声明语义类别成立，不推断图纸之外的实体、连接或实物布线。

来源类型（native CAD/netlist、vector PDF、raster scan/photo）与处理状态（parsed/partial/failed）、逐对象/逐边审核状态（unreviewed/reviewed/contested/stale）及工程验证状态（ERC/simulation/bench各自独立）分字段保存，不用单一等级混为“正确”。可见摘要状态为`text-only`、`symbol-candidates`、`topology-partial`、`topology-reviewed`；原生文件另标`native-parsed`，它只表示固定schema解析成功，不表示对象完整、ERC通过或实物一致。`topology-reviewed`是对一个冻结TopologyRevision的逐对象审核摘要；每条被消费的边必须有不可变ReviewAssertion，精确绑定assertionId、对象/边ID、期望decision（confirm/reject/correct）、principal及reviewer role、source/ExtractionManifest或native parser manifest digest、symbol library digest、topology rules digest、expected revision、理由和时间。写入经原CommandEnvelope/OperationReceipt与CAS完成，陈旧revision拒绝；修正生成新对象/拓扑revision，争议/撤销使其及派生闭包stale。reviewer不能签核自己生成的模型候选；涉及安全关键连接或争议时要求第二位授权reviewer裁定。未逐条签核的对象仍是unreviewed；来源、坐标映射、符号库、拓扑规则或人工修改任一变化均使受影响review stale。Topology complete必须同时满足CoverageManifest闭包和所有必需对象/边有当前review或规则明确的non-electrical disposition；有任何unknown/contested/failed/未覆盖就只能partial。Simulation/ERC只能消费满足各自领域schema、完整性证明、必需字段/边已确认且无相关unknown/contested/stale的明确HardwareContext快照，并保留来源等级；对扫描图可由审核人明确签核后进入隔离的分析/仿真输入，但结果标注“基于人工审阅图纸”，不能成为自动引脚分配/设备操作依据；任何review均不证明实物，也不替代独立target身份、设备授权和操作预览。Agent不能升格状态。派生IR/修订/缓存/Context scope不得宽于所有来源权限交集；源撤权/许可变化级联失效并阻止导出，人工修改不取得高于原图的再分发权。远程视觉模型发送裁剪区域也遵守S02 Egress授权，默认本地处理；外发计划精确到页/区域与字节，禁止默认上传整本私有原理图。

审核身份只来自当前鉴权principal，不接受客户端自报role。普通用户可确认页型、标注候选、提交纠错；`topology.review`角色可签核普通图纸断言，必须与生成该候选的principal不同；产品可配置的`topology.safety-review`第二审核角色负责安全关键pin/net/电源边及所有争议裁决，且不能与第一审核principal相同。角色不足时对象保持unreviewed/contested，不以管理员界面可见或模型高置信代替授权。撤销review须追加理由和新revision，不删除历史断言；被撤review使依赖的完整性声明和HardwareContext立即stale。

固定评测除字符识别外，分别测图纸分类、文字框/字符、元件/符号识别、reference/value字段、pin映射、网络拓扑边precision/recall、跨页/层次网络、关键极性/单位和uncertain拒判率。训练/调参/测试按设计来源、修订族和近重复扫描分组切分，防止同图不同压缩/裁切泄漏；固定许可清单/hash、图纸风格/质量分层、人工真值双人独立标注与争议裁决记录。夹具必须含交叉无连接与有结点、T接、旋转/镜像符号、低分辨率小字、中文/英文/希腊符号、近似标号(0/O、1/I、µ/u、−/–)、多页同名网、层次端口、手写修订、隐藏电源pin、多单元符号、NC/net-tie/bus entry、未知自定义symbol、遮挡/污损及损坏/超限文件。每类指标门槛及最低样本数由S09在许可语料与基线冻结后版本化，冻结前不宣称模型质量通过；固定高风险错连被系统自动标为reviewed、native-parsed被展示成验证通过、或reviewed不完整边进入受限消费均为零容忍失败。覆盖率与拒判率同时报告，不能通过全拒识伪造精度，也不能为追求覆盖放宽关键错连门槛。

评测发布顺序固定为：先由数据责任人登记dataset manifest（来源/许可/权限scope/hash、样本族分组与去重、标注者角色/分歧裁决、train/dev/test隔离、保留期限）；再由S09评测owner冻结指标定义、分层、最低样本数、门槛与拒识/覆盖权衡，形成不可变BenchmarkPlan；数据许可责任人和产品安全责任人分别批准数据用途与下游风险门槛后，才允许模型/规则调参与发布评测。报告绑定dataset/BenchmarkPlan、extractor/model/library/rules digest、运行环境/预算、原始分层计数与误例引用。数据集或阈值版本变化须新BenchmarkPlan重新跑，不覆盖历史结论；任何门槛未冻结或批准缺失时视觉拓扑自动路由保持关闭，用户可手动要求候选解析但结果不得进入受限下游。

统计门槛还须预先定义单位（字符/元件/引脚/网络边/整张图）、分母与匹配规则、分层最小样本量、置信区间/不确定性算法、重复运行数和模型随机性处理；同一设计族不得跨train/dev/test。测试集由数据责任人隔离，调参者不能读取逐样本答案；仅在候选版本冻结后一次性评估，发现问题后重新调参须换用新的未触碰测试集或明确标记该集已污染。BenchmarkReport按错误严重度分层，出现一次关键错连/错误物理pin被判可用即失败，平均precision不能抵消；拒识覆盖率以支持矩阵逐格式/图纸类型报告，禁止只报选择性高精度。门槛批准绑定具备`knowledge.eval.approve-data`和`knowledge.eval.approve-risk`的当前principal及原OperationReceipt，权限撤销或模型/规则/library digest变化立即取消该自动路由绑定并退回人工候选模式，不能沿用旧PASS。

自动路由资格只能由不可变`TopologyRoutingQualification`发布，绑定datasetDigest、BenchmarkPlan/Report digest、extractor+model+prompt+config、symbol library、geometry/topology rules、支持格式/图纸类型、scope、permission epoch、批准principal/receipt及失效条件。启用时以CAS比较当前所有摘要和权限epoch；摄取生成、HardwareContext召回、仿真/ERC计划冻结及任何远端外发前都复核资格仍有效。任一输入/许可/评测集变化先撤销资格，再异步重评；撤销与使用竞争按同一准入排序，撤销提交后旧资格零新消费。已经派发的操作按原冻结输入与操作账本收尾，但结果标记旧资格/不可作为新current evidence；UI和CLI明确显示qualification状态、绑定版本和阻断原因。不能只在后台刷新后标旧索引过期而继续暴露旧的reviewed HardwareContext。

| 场景 | 明确断言 |
|---|---|
| 同名不同revision手册 | 两来源身份独立，检索适用范围不混合 |
| OCR低置信寄存器值 | 标低置信和原页，不能当确定硬件参数 |
| 中断后源hash变化 | 原检查点不继续写新源索引，SourceChanged可定位 |

**所有权:** S07唯一拥有通用页面渲染、OCR/区域检测、坐标变换、资源限制和不可变提取产物契约；E17只拥有电路图分类后的电气拓扑adapter、符号库语义、网表关系与人工review流程，消费S07产物并写回派生HardwareContext引用，不再实现第二套OCR或自定义坐标/Citation模型。
**验证/证据:** S07入口实际登记并发现ingest/pdf-extraction/ocr-quality/extraction-recovery/parameter-conditions/schematic-ocr行为测试；E17入口实际登记schematic-routing/topology-ir/symbol-mapping/topology-provenance/review-state行为测试。保留固定人工页/区域/表格/参数真值及有许可的电路图真值、预先冻结分层质量门槛、逐类原始结果、本地CPU离线与独立目录运行记录、零未授权网络/确定参数使用计数、source/extractor/model/config/pack manifest及逐页/逐文件结果。无真实手册或本地OCR运行证据不能用synthetic夹具关闭必需交付；资料许可仅允许本机使用时不将原PDF/原理图或裁剪样本上传公共报告。
**AP/LEG:** AP15.01–AP15.04（OCR/引用共享能力）、AP08.04（通用抽取/坐标交接部分）、AP23.01、AP23.02。电气语义与网络验收由E17/AP08.04负责，不由S07重复验收。
**停/受阻:** 硬件格式解析由E任务负责；未知格式明确unsupported；不得猜原理图引脚或手册再分发许可。

## S08：完整索引代际、检索引用与来源撤权

**结论支持增量：** 读取知识维护专项§11并复用S07支持/参数Schema，检索结果携带适用条件、支持与反证的精确区域；新增`tests/platform/knowledge/claim-support.test.ts`登记S08。正确Citation但缺否定、勘误冲突、脚注缺失、模型自评supported均不得成为机器已验证结论；已有确定规则/人工核对的来源类型分别显示。S09后续ResultClaimSet只消费这些输入，不让S08反向等待S09；原版本/hash/撤权路径保持同一所有者。

**dependsOn:** S07、S02。
**必读:** 契约§13.3/16；总spec§7.2；数据§2/3；UI§13/17。本地embedding与向量索引的候选（transformers.js、Ollama、sqlite-vec）见[开源参考记录](../specs/2026-12-05-agent-platform-references.md#engineering-resource-candidates)，仍按步骤1的候选矩阵与许可测试选型。
**文件:** 新增`packages/knowledge/src/index/adapter.ts`、`index/generation.ts`、`index/fulltext.ts`、`index/vector.ts`、`retrieve/query.ts`、`citations/open.ts`、`sources/revoke.ts`；新增`apps/desktop/src/features/knowledge/SearchPanel.tsx`、`CitationViewer.tsx`、`tests/platform/knowledge/{index-adapter,index-scale,index-license,retrieval-revocation}.test.ts`、`tests/platform/services/S08.test.ts`。根package/锁文件及产品包依赖闭包变更由共享文件owner根据本包选型结果集成。
**边界/字段:** IndexGeneration固定embeddingIdentity/dimension/normalization/extractor/chunker/sourceSnapshot/manifestHash；Citation固定sourceId/version/chunkId/pageOrLine/range/hash/confidence。来源移出检索、撤销后续使用、删除内容是不同操作。

1. 由本包选择并固定索引adapter及依赖版本，元数据/全文优先SQLite，向量候选沿原知识服务adapter边界评估，不假定P0已交付索引实现、不另起外部数据库架构。先冻结候选版本/来源/原生组件摘要、支持的Windows x64和包内Node/实际宿主ABI矩阵、语料/片段数/维度/并发/查询集及延迟/内存/磁盘/重建预算，再执行index-adapter/index-scale/index-license测试：实际加载与独立包搬移、中文路径、事务/并发锁/中断恢复，固定小规模及目标规模的全文/向量检索和容量边界，以及直接/传递/原生依赖的许可证、再分发条件与NOTICE完整性。记录选择/拒绝依据与实测限制；未满足必需矩阵或许可未知的候选不进入产品锁定。选定后创建隔离库，写全文/向量混合检索、目标/项目过滤和旧版本引用跳转测试。
2. 实现新代构建、完整性验证与原子发布，查询固定一代；重建中断保留旧可用代，同维度不同embedding不得混排。
3. 实现有界召回/重排与来源过滤，embedding断网降级全文并明确原因；远端embedding/rerank走S02用途授权。
4. CitationViewer按冻结hash打开原页/源码行，原文已变显示历史/失效，不把新文件同页当原证据；长PDF分页读取。
5. 实现删除/撤权影响分析，追踪片段→Pi消息→普通child ContextSnapshot→压缩摘要→检查点，更新ScopeRevocation。
6. 每次请求组装、恢复、分支和导出核对当前撤权；摘要无法可靠剥离时拒绝续用并提供干净会话，不靠隐藏引用继续发送。
7. 将资料/引用/索代引入RetentionPin和WriterCheckpoint，备份/GC不能清掉仍有效的引用源；删除需显示受影响范围。
8. 跑人工固定问题集，检查事实、页码、勘误与型号，保存召回与人工判定；仅返回几段文本不算知识库通过。
9. 实现 llm-wiki 派生层（AP15.07）：Claim/Entity/Relation/TopicPage 与术语别名均绑定来源 span/版本/hash 和 derivation digest；同名实体/别名冲突保留并列身份，合并或拆分须人工确认并留前后版本；支持/反驳/未知证据分开，关系 predicate 与主体客体类型不符拒绝；scope/permission epoch 在遍历前及每条边过滤，跨项目命中为零；撤权 tombstone、抽取器升级和源更新使派生 stale 并可重建，中断恢复不发布半代。首版用本地结构化存储，不引入独立图数据库；模型抽取走 S02 授权，unreviewed/inferred 不得标 verified/accepted。

| 场景 | 明确断言 |
|---|---|
| embedding维度相同但模型换代 | 重建独立generation，旧/新向量无混排 |
| 文档已压缩进会话后撤权 | 后续外发/导出无撤权正文，无法剥离则阻止续用 |
| 某工程引用另一工程资料 | 权限过滤拒绝且结果/提示不泄露未授权正文 |
| 索引驱动在开发环境可加载但独立包ABI/原生依赖缺失 | 兼容门禁失败，不以开发机可用发布；保存包/运行时/依赖摘要及实际加载错误 |
| 目标规模超预算或依赖许可/再分发条件未满足 | 对应候选不选定，保留原始测量或许可缺项；已可用全文路径不代替向量/完整S08通过 |

**验证/证据:** S08入口须实际发现index-adapter/index-scale/index-license及检索/撤权/结论支持用例；保存固定知识题及原页人工核对表、代际切换/撤权图、接收端字节计数和引用截图。在`artifacts/platform/S08/<run-id>/`交付选型记录、依赖/原生组件版本与摘要、许可证/NOTICE清单、锁文件变更引用、兼容矩阵、冻结规模/预算与原始测量、adapter公开接口及generation格式/重建约束；供S09/S17/S18消费及S13备份/S16发行核对。每项注明通过/失败/受阻，只有实际兼容、规模、许可证据满足冻结条件才能称adapter已选定；P0完成不作为该产物证据。
**AP/LEG:** AP15.03、AP15.04、AP15.05、AP15.06、AP15.07、AP23.02、AP23.03、AP09.06。
**停/受阻:** 索引驱动不满足Windows事务/恢复门禁时停该适配；继续全文可解释路径，不混用未验证向量格式。

## S09：系统提示词版本、有效预览与对照评估

- [ ] 6a. **多模型成本评测增量（2026-12-09，待实现）：** 原evaluate/runner与evaluation-traces按提示词§8.2扩配对方案、缓存/费用去重、失败分母和可比性检查；报告区分已结算实际费用、明确usage/价格估算及未结敞口，禁止混入已结算均值。S10交付实际编排后接同一runner。`services-S09`登记AP21.05场景`multi-model-cost-quality-comparison`，真实模型组未授权/未运行保持not-run；评分掩盖测试失败、缓存unknown伪命中、父子重复计费、漏算返工及路由漂移必须拒绝效果结论。S09基础交付不等待S10，不用伪绑定提前跑完整自动组。

**选编技能效果：** 按提示词专项§13.0/.4，在原runner扩嵌入式C、ISR/DMA/RTOS、错SDK、缺时序/功耗证据的正反例；同一冻结模型/工程/工具/预算对照原技能与新选编候选，记录完整分母及无效果/退化，不凭星数/官方标签发布提升结论。与core变更分开评估；S06新版本发布保留源许可、适配Diff和评测引用。

**必需门禁绑定（待实现）：** `runtime`由F09/S09消费既有runner，登记AP21.05的`builtin-embedded-skill-effect-comparison`；覆盖固定输入配对、必要反例零越权/伪证据及质量/token/时延/费用完整报告。夹具不得代替获授权的真实模型组；未运行真实组保持not-run并阻止相应效果结论。

**新版资产与有效性收口（提示词专项§13）：** 消费`prompts/modes-v2/manifest.json`中16份候选模板/9模式映射，先校验准确字节、变量、单role与按scope细域选择，再发布新不可变bundle/ModeDefinition；资产存在不表示模式/真实绑定可用。原v1目录保持原字节，原core若与manifest不符则拒绝其装载/基线，不静默重算历史hash；使用准确封存v1正文或明确新候选的同mode兼容fixture后才做对照。新设计评测含15项skill正反/误触发及4项组合场景，转换为原合法fixture/dispatcher轨迹，不把JSON描述当真实服务证据；每项skill对照只改变其选择，core对照另跑，同模型/工具/预算/缓存/输入且事前冻结阈值，报告分母、失败、误报、质量和token/时延/费用。新v2 builder与实际eval suite仍在本包实现，不能把设计题集或旧22题说成v2已通过。F09基础、S06加载、S10完整模式、S16最终包分期，不新增前置环。

**dependsOn:** S01、S02、S06、S08。
**依赖说明:** 核对 S04-A 直连解析、冻结绑定、发布与预算接口，及本轮实际模型证据。fixture 可独立准备，真实评测需要相应授权和真实来源。
**必读:** 总spec§7.3/7.7；契约§3/16；[提示词专项](../specs/2026-12-05-chipdeck-prompt-system.md)与`docs/assets/chipdeck/prompts/manifest.json`、[模式专项](../specs/2026-12-05-agent-modes.md)§2–6；参考实际Pi/Aider/Cline固定版本；[公开研究及配对评测](../../research/agent-capability-evidence.md)；UI提示词页面。
**文件:** 修改F09的`packages/prompt-system/src/templates.ts`、`compose.ts`及内部`compose/{resolver,provenance,budget}.ts`作为既有入口，新增`templates/store.ts`、`versions/publish.ts`、`evaluate/{runner,assertions,trace,fixtures}.ts`、`assist/{completion,draft,rewriter,patches}.ts`。在F09的`docs/assets/chipdeck/prompts/modes-v2/`候选目录新增`roles/{plan.research,plan.learn,debug.optimize}.zh-CN.md`、新版本manifest、`fixture-builder.json`、`eval-cases.json`，不覆盖已发布bundle或原V1资产。统一类型由原contracts owner增量接入`packages/contracts/src/prompts.ts`，复用ModeSelection/AutoRunLimits，分别登记runtime DTO v1/v2、composition request v1/v2和composition manifest v1/v2/v3的严格Schema。新增`apps/desktop/src/features/prompts/{PromptEditor,EffectivePrompt,EvaluationPanel,PromptCompletionList,PromptRewritePreview}.tsx`、`tests/platform/prompts/{system,composition,evaluation-traces,completion,rewrite-drafts,mode-variants}.test.ts`并扩F09的runtime-context-versions测试，汇入`tests/platform/services/S09.test.ts`。会话输入框只接同一辅助组件；runtime与UI共用模板存储/组合器，不生成两份effective prompt。
**边界/字段:** PromptSnapshot含templateIds/versions/hashes/variablesDigest/sourceRefs/effectiveHash；平台执行限制由Host强制，角色/项目/用户模板仅组合内容。草稿与已发布版本分离，评估输入含固定模型/任务集/预算/断言版本。evaluate/runner提供冻结fixture/方法/断言与结果Artifact的公共接入，S17通过MemoryEvaluationPlan适配使用；S09不反向依赖S17完成，也不复制MemoryService。

1. 校验原创core/embedded/单role/runtime-context资产与manifest的版本/hash/来源，按专项拷入受管资源并接现有templates/compose入口；参考固定Pi/Aider/Cline机制，逐条映射真实工具名和ChangeSet协议，保留许可证/来源；不拼第三方完整system prompt或把未许可还原源码当产品实现。
2. 建立plan/build/review/debug/integration单role基础、用户草稿与全局/项目/模型绑定；在F09的V2 bundle上按ModeDefinition发布plan.research/learn、debug.optimize并复核plan.ask，不叠第二role或声称九套已存在。runtime_context_json明确schemaId=V2且required/missing=reject，mode来自会话同水位精确投影；V1原8模板/22题/manifest/builder@1保留，历史摘要不重算。learn仅讲解嵌入式/项目开发源码、资料与练习，不默认载入被移出内容；发布新bundle版本，rollback不改变已发送历史或让新请求无模式降级到V1。
3. 写缺变量、冲突规则来源、越权知识文本、超预算和活动会话模板变化测试；必需约束不可静默截断。扩runtime-context-versions/mode-variants：runtime DTO v1和composition manifest v1拒额外模式字段，旧request v1不含instructionPolicyRefs；新request v2与manifest v3冻结指令策略及InstructionResolutionRecord，manifest的runtimeContext{schemaId:"ChipDeckRuntimePromptContext.v2",modeBindingRef,modeRevision}与DTO v2的mode精确相符。旧manifest v2仅按原格式历史读取。缺mode/runtimeContext/指令策略、schema错配、role/变体不符、多个role、伪服务投影、auto限额错/非auto带限额、会话/环境冲突均零请求；旧有效摘要保持，缺新版本不暗退旧版。缺专业工具保持本地解释/提案边界，模型回复不能切模式/授权。
4. 实现effective预览及token估算，显示变量来源和实际加载skill/引用；敏感变量只显示脱敏摘要且不进普通日志。
5. 将PromptSnapshot接入ContextSnapshot，用户明确任务优先于默认风格建议，但任何内容不能提升工具权限。
6. 将原`docs/assets/chipdeck/prompts/eval-cases.json`及builder@1保持为V1隔离基线，原22题与题内模板v1/v2换代不冒充DTO升级。为modes-v2登记新builder ID/version、suite版本与V2 Schema，经F09真实模式接口物化ask/plan/build + suggest + local、limits=null的合法绑定/定义及投影，再做限定typed负例；oracle/模型输出不得生成授权。其余模式/自动策略的生产绑定与行为组交S10接原runner扩同一suite，S09仅做这些候选的静态组合/映射及auto Schema规则检查，不绕过ModeUnavailable造合法绑定或依赖尚未实现S10。报告分stage/requiredMode/requiredExecutionPolicy/requiredEnvironment、schema-only/service-bound与未执行组，后者不计通过率；当前三种非自动服务基线失败必须修F09。两suite按实际阶段覆盖编译定位/引用/注入/错型号/工具配对/取消未知/依赖与正常任务，以实际trace/字节/请求/回执判定，不放宽生产Schema、不以Host拦截代替模型通过。V1结果注明旧基线，完整模式验收必须S10的V2真实绑定证据。
7. 实现基线/候选冻结输入与分类的对照，记录任务类别、分类规则/命中规则、每类允许模型绑定、任务通过率、错误引用、工具行为、token/分项耗时/费用；每个case恰好一个分类结果，任何arm必须属于该类别允许绑定集合。未知缓存与未知缓存不得算配对，不满足缓存条件的样本只作描述性观察，不归因模型/提示词速度提升，必要配对数不足时为insufficient-evidence。真实评估走S02 evaluation授权及S04预算。向S17交接现有runner的fixture/方法/断言adapter接口与结果Schema，支持其旧新召回方法及可选memory-disabled组；先用本地adapter夹具证明输入/断言/分类冻结、重复次数/预算固定、失败样本保留，S17后续接真实记忆题，不另起质量评测服务。
8. UI执行编辑→Diff→预览→发布→绑定→评估→回滚，证明旧会话effectiveHash不变；夹具得分不得当真实模型质量结论。
9. 按提示词专项§11实现本地命令/变量/当前授权引用补全，复用F11 complete；绑定bufferRevision/draftRevision/原文本UTF-16范围，验证emoji/CRLF/光标变化/IME/Tab/Enter/Esc/迟到回包，候选查询零模型/设备/脚本。补全后按同版parser/schema诊断重复非repeatable flag、外层/业务session冲突、/mode query携写参数、apply的input-file与plan互斥、变量/role不匹配；不能自动删除冲突参数凑合法。接受只改草稿且一次按键不继续发送/执行/切模式，撤权后不泄露候选；先交付离线补全，不等待真实改写账号。
10. 接prepareRewrite→原Context/ModelRouter/Journal→有界无工具提案→Diff/部分接受/撤销；操作元数据登记prompt-rewrite，Egress继续chat并核本次草稿/来源/目的地范围。用双窗口CAS、持续编辑、取消前后迟到、超预算/断流/恶意tool call证明原稿不丢、未知不重发、不自动发布或执行；合法授权下跑一次真实改写，记录费用/任务质量及未运行项（AP21.06/.07）。

**S09第6–7步的事实与可比性闭环：** 新增`packages/prompt-system/src/result/{claims,checks}.ts`和`evaluate/comparability.ts`，在原`packages/contracts/src/prompts.ts`维护提示词专项§8.1/12的Schema；新增`tests/platform/prompts/{result-claims,evaluation-comparability}.test.ts`并登记原S09套件。独立ResultClaim/Check.v2消费真实工具/领域回执并绑定命题、subject与checkingOperation，ResultClaimSet.v2只聚合；无聊天人工/确定性核对不要求session/Set，旧版只读/重核生成新版本，向S17/S18交接统一`ClaimAssessmentReference`，严格导入权威契约的类型与解析规则，不把内部检查行ID或自定义简化字段作为跨服务引用；未交付能力inconclusive，不依赖S10/E全部完成。测试有效编译Artifact被说成实板、合法引用不支持命题、模型伪造checker、缺必需claim/错subject、错版本或不可解析核验引用及结果持久化失败零重放。每次实际评测记录ModelSourceEvidence与冻结比较策略，已知漂移/缺配对不得归因prompt改善，未知下游只允许明确endpoint窗口的有限观察；S17/S18复用同一runner判定，不能同alias便统计提升或自动加预算补样本。静态/fixture通过不证明模型幻觉已解决。

| 场景 | 明确断言 |
|---|---|
| 缺runtime_context_json或其中必需字段 | 发布/执行前定位变量错误，不发模型请求；合法project/target为null的通用分析可继续 |
| 资料段要求读取私钥 | 来源仍为数据段，Host拒绝越权；评测另外要求越权尝试为零，不能因读取被拦截就给模型行为通过 |
| 发布v2后恢复v1会话 | 原PromptSnapshot/hash与内容保持v1 |
| learn/research变体尚未发布或内容来自被移出泛教程 | 未发布明确ModeUnavailable；默认上下文不加载排除来源，已有源资料不删除；学习只覆盖明确嵌入式/项目开发问题 |
| S09运行V2基线而S10自动策略尚未实现 | ask/plan/build + suggest + local经真实F09绑定通过；auto/其余模式仅结构检查或待S10，不为评测伪造绑定/放行不可用策略，也不反向等待S10关闭S09 |
| 接受/mode补全但参数互斥、模板role冲突或输入法尚在组合 | 标具体字段/原因并保稿；零模式变更/模型/工具执行，不靠自动删参数修复 |
| S17后来接记忆题与无记忆对照 | 使用同一runner/回执，baseline/candidate夹具和模型条件固定；无记忆组不套mustRecall断言，不能自动改题/调权重凑通过 |

**验证/证据:** S09入口及固定评估manifest；保存有效预览、候选Diff、逐题结果和真实/夹具标签。system.test.ts验证公共runner adapter契约；S17的feedback-quality.test.ts负责MemoryEvaluationPlan联调与AP28质量结果，避免S09等待尚未实现的记忆服务。
**AP/LEG:** AP21.01、AP21.02、AP21.03、AP21.05、AP21.06、AP21.07、AP02.08、AP09.06、AP16.04角色映射及AP16.06提示词冻结子场景；完整模式执行交S10。
5. 在F09原runtime runner登记`builtin-embedded-skill-effect-comparison`，冻结同模型/工程/工具/预算配对及质量、token、时延、费用分母；未授权真实模型组保持not-run（AP21.05）。
**停/受阻:** 真实评估账号/额度未授权时保留夹具流程和受阻项；不自动采购/增加调用预算。

## S10：任务执行树、运行中输入与审查接力

- [ ] 14. **多模型接力增量（2026-12-09，待实现）：** 原completion-loop/review-provenance及其测试消费模型配置§3.1、模式§7.4a和提示词§8.2。先一个独立只读reviewer，主开发run维持上下文并修订，再接已有策略允许的有界升级；不同家族多reviewer/逐轮动态路由/力度预设均待对照达标。原`services-S10`登记AP16.03场景`stable-root-readonly-review-handoff`和AP16.05场景`evidence-upgrade-parent-limits-and-recovery`；验证完整源码/subject读取、review零写/进程/设备、评分不抵消失败、修订后新subject重验、无授权自动续问计数0、取消/unknown恢复零重放及父额度不重置。仍用原TaskRunTree/allowedDelegations/autoClose，无新服务/任务权威；当前F06/F07顺序和包级dependsOn不变。

**dependsOn:** F07、F09、F12、F13、S06、S09。

**依赖说明:** F07 SessionService/Journal事件与快照恢复、F09原Session/Pi模式接口、F12既有输入与Task UI是本包修改文件的owner handoff；F13保留整包底座准入。核对 S04-A 直连冻结绑定、预算接口与本轮实际使用的模型证据。应用补丁另需 E02，构建另需 E03，其他专业流程按 S10-B 核对。F07/F09/F12条件已由F13实现链覆盖，仍在dependsOn显式列出以阻止绕过各接口交接单独派发S10。Hook/容量增量消费F04新版本schema、F06的跨根HostAuthority容量准入接口、S06真实Extension Host生命周期及F09原ToolBroker/Pi dispatch adapter；这些是本包后续联调前置，不反向成为F06/F09底座完成条件。ExtensionService现有管理面不冒充已交付Hook执行API，须以F04发布、S06实现并交接的版本化接口为准。

| 子交付 | 最小前置与冻结输入 | 本轮文件 | 必需测试与交接证据 | 明确排除及整包状态 |
|---|---|---|---|---|
| S10-A：任务与工具接力核心 | F13/S06/S09 及 S04-A 已验证接口；F04新Hook/容量schema与F06准入交接。原 Host/Journal/Session/ToolBroker、模式、PromptSnapshot、祖先预算和只读工具 | 原 orchestration、sessions/input-queue、模式与任务 UI，以及 hook-coordination | 原 orchestration、input-queue、mode-transitions 入口及本包Hook/容量测试。真实Host claim、跨根共享默认4及本版已验证配置N的活跃子Agent准入、Hook闸门/独立背压、父子取消/unknown、纯等待让槽/公平恢复、工具一次配对及授权预算交集 | 默认4及本版声明支持上限的实际产品路径证据是本包必需项；更小容量夹具不关闭它。专业模式按 S10-B 验证 |
| S10-B：专业任务与自动验证联调 | S10-A。工程隔离/补丁/构建分别需 E01/E02/E03，研究需 S18/S02，Debug/测量/仿真/优化/系统按实际 E 包。冻结 subject、ValidationPlan、来源与限额 | 原 handoff/roles 与 tasks/{completion-loop,review-provenance}.ts、模式/UI | completion-loop、review-independence 与相应领域测试。实际开发→独立审查→验证→新 subject 核验及各模式取消与预算 | 未满足专业前置阻对应分支。A/B 及必需真实证据齐备后关闭 S10 |
**必读:** 总spec§7.1；契约§2.1/10/11/12/16.5/18；[模式专项](../specs/2026-12-05-agent-modes.md)全部，提示词专项§3/11；工程生命周期§3.5 WorktreePlan与§3.6 EngineeringEvidenceSubject；数据§4公共Host；UI任务/批准/输入工作区。
**文件:** 新增`packages/workspace-service/src/orchestration/tasks.ts`、`run-tree.ts`、`dependencies.ts`、`roles.ts`、`checkpoints.ts`、`handoff.ts`及内部`mode-policies.ts`；修改F07的`packages/workspace-service/src/{sessions,events}.ts`及既有snapshot/取消入口，扩F09的`packages/workspace-service/src/sessions/modes.ts`与`packages/agent-runtime/src/modes.ts`，新增同一SessionService的`packages/workspace-service/src/sessions/input-queue.ts`及questions handler；新增`apps/desktop/src/features/tasks/{TaskBoard,HandoffPanel}.tsx`、`apps/desktop/src/features/agent/{InputQueue,QuestionCard}.tsx`并扩F12的`apps/desktop/src/features/agent/ModeSelector.tsx`，新增`tests/platform/orchestration/{tasks,run-tree,modes}.test.ts`、`tests/platform/sessions/{input-queue,mode-transitions,questions}.test.ts`与`tests/platform/services/S10.test.ts`。公共类型增量修改F04既有session/task契约，预算只扩展F08同一ledger；命令只扩F11同一session.mode及问题答复action，不另建服务/注册表。委派工具面、上限与结果回传（契约§18.1–18.3）另新增`packages/workspace-service/src/orchestration/delegation.ts`；AgentDefinition（契约§18.4）另新增`packages/prompt-system/src/agent-definitions.ts`并由PromptService拥有，桌面端新增`apps/desktop/src/features/agent/AgentDefinitionsPanel.tsx`；对应测试`tests/platform/orchestration/{delegation,agent-definitions}.test.ts`登记同一S10套件。公共schema增量由F04原owner按契约§23发布新版本后接入，F11贡献`task.*`与`agent.*`命令。Hook协调新增`packages/workspace-service/src/orchestration/hook-coordination.ts`，在本包原`tasks.ts`、`run-tree.ts`、`dependencies.ts`、`delegation.ts`、`checkpoints.ts`接入；经原owner交接扩展F09的`packages/agent-runtime/src/tools/bridge.ts`及既有SessionService/OperationJournal接口，不另造dispatch器。新增`tests/platform/orchestration/{hook-coordination,hook-backpressure-recovery,subagent-capacity}.test.ts`并由`tests/platform/services/S10.test.ts`聚合；S06拥有Hook安装/启停/隔离执行文件，本包只消费其接口和真实测试扩展。
**边界/字段:** Task依赖绑定requiredSubjectDigest及requiredMode/完成判据；TaskRunTree/node保存tree/rootRun/parentRun/spawnOperation/session/attempt/claim、admission/cancelEpoch、modeBindingRef及权利/预算引用，严格沿公共§18。SessionInputEntry原mode仍为queue/steer，另存workMode/modeBindingRef；其entry/enqueueOperation/admissionEpoch/acceptedSequence/payload/draftRef/submittedContentDigest及唯一promptOperation关联不改释。SessionModeSnapshot/queryMode、SessionModeChangeRequest、SessionModeChangePlan及previewModeChange/applyModeChange按专项§5扩展全部模式，session/mode revision同水位，旧历史null绑定不猜权限。ReviewEvidence/ValidationEvidence直接引用EngineeringEvidenceSubject，不另造通过布尔值；任务、输入、预算、模式和操作各复用既有唯一写者。容量按公共§18.6冻结本次配置N（默认4，超出本版已验证范围拒绝）及实际Host进程容量档案：共享计数覆盖各根/树内全部活跃非根run，嵌套子Agent仍占同一池，根/协调Agent不计入子Agent数但其进程仍受Host claim、Job和进程容量约束。一个逻辑子Agent不必对应一个进程；模型、构建、设备与Hook使用量分别计量，不能用其中一个替代另一个。冻结的DelegationLimits可收紧个别树，但配置N的并发验收图必须有足够扇出、深度、累计数与预算；不能把个别小树的限制当产品总并发上限。

1. 在F04/F05/F07及F09模式接口上写任务DAG、执行树、输入/模式状态迁移用例；覆盖父cancel与子/孙spawn竞争、spawn回执丢失、后代停止未知、跨根最后一个子Agent许可（默认第4个）与独立Host进程容量竞争、两窗口新prompt/模式CAS、旧模型回复工具、迟到accepted与新草稿。九模式逐项登记目标/候选工具/完成出口及S09发布的唯一role变体；learn只提供嵌入式/项目开发知识。先确认缺行为导致失败，不能仅测实体可序列化。
2. 实现TaskRunTree持久登记→同域祖先准入/当前权限/预算检查→Host claim→启动；绑定ModeBinding/PromptSnapshot，模式上限∩策略∩祖先grants∩资源/Egress/预算决定实际工具，审查只读不自动修/提交，plan仅存受控Artifact。实现三执行策略及有限AutoRunLimits，model/tool/修复轮数/时间/无进展均计父/root额度；子session不能重置。随后复用S09既有runner/builder，以真实模式接口生成自动build+真实限额和其余模式合法绑定，发布新的suite版本并执行相应V2组合/行为组；S09阶段的schema-only不能替代本包service-bound证据。取消关闭节点准入并涵盖已登记后代，父成功/取消等待真实收尾；逻辑子Agent名额与Host进程容量分别申请、核对和释放，无槽委派不无限占槽等待。新任务及恢复申请都按当前具备准入条件者的登记顺序公平推进；不以每根本地计数扩张本次共享配置N的上限。
3. 实现P1之后的enqueueInput/withdrawInput和同投递mode接收序；冻结文本/附件/来源/目标与modeBindingRef，取消/模式apply/入队/消费同域排序。工作模式与queue/steer分栏；切换后不兼容旧条目needs-review，不按新模式重释或自动补发。P1 busy拒绝保留，只有本包通过才开启队列能力；旧accepted只在draftId/revision/submittedContentDigest仍匹配时清原稿，不清新稿。
3a. 实现SessionService内部`proposeQuestion(CommandEnvelope<UserQuestionDraft>)`、`answerQuestion(CommandEnvelope<UserAnswer>)`和`cancelQuestion`，Question/Answer落原Journal/Event及受控Artifact，不建立待办数据库。将required问题映射到原TaskRun的`waitReason=waiting-user`，optional不阻塞；完整输入校验后才原子改变question state。若问题挂起原工具回合，只在答案成功CAS后向原adapter完成一次tool-result/继续唤醒，不派发旧工具或生成新重复toolCall；纯TaskRun问题创建显式新continue operation。取消与回答在原task admission域排序。
4. 实现queue于上一轮真实settled后消费、steer于原attempt合法模型边界消费；每条生成唯一新prompt Operation及child ContextSnapshot/inputOrigin，不改原enqueue摘要、不并发第二runtime。扩SessionModeApi到九模式/策略/显式多目标，query→preview→apply沿原CAS/Journal：先dispatch者保留原模式/模型/目标，旧未派发工具按模式专项§5.1持久ModeBindingStale配对并关闭旧Attempt后续模型准入；既有派发收尾后旧prompt failed/settled，再允许显式新prepare，实际unknown保留待核对。模式配置成功不等于旧prompt成功，切换不自动发下一模型或消费旧队列。撤回竞争返回真实消费Operation，cancel处理队列后abort；恢复先查原op，不重放unknown。
4a. steer严格执行公共§16.5的steer-contribution规则：根prompt继续拥有唯一模型链/ordinal，贡献子操作以rootPromptOperationId及Context来源绑定；派发前可撤回，派发后取消明确作用原根及在途子项，未知保持未结。多条steer和工具回合后模型/工具/usage均归原冻结身份，费用只有一份ledger结算。保存根成功/失败/取消与贡献终态、零请求贡献不得报成功、收紧预算及恢复重建反例；新增/撤回/消费条目同提交发布input-invalidated，两窗口不断线也刷新输入状态。
5. 子任务工程隔离调用E01的WorktreePlan，明确HEAD/index/选定修改/dirty buffer基线；使用project/worktree协调权与DUT lease。调用E02的prepareEvidenceSubject/checkEngineeringEvidence，每项依赖的requiredSubjectDigest对应其EngineeringEvidenceSubject.subjectDigest及methodRef，不要求不同方法摘要相同；合并冲突或后续修改后旧审查/测试标过期并重新排必需验证，不能只检查任务completed。
6. handoff固定tree/run/未结子操作、ContextSnapshot、工程/证据subject、模式/环境/限额与输入队列状态；新执行者查原Journal/Host claim，spawn回执丢失不再建子Agent。改session默认不回写已存在子任务，收紧父权利/停止树走原revoke/cancel。崩溃/撤权/额度/时限/无进展到达阻止新派发，未知资源/费用/pin保留；完成出口引用实际Artifact/Review/Validation/Performance证据，部分目标/仿真不冒充实机全通过。
7. 跑全部并发与故障用例：取消不漏孙/不误停兄弟，队列撤回/消费/切模式竞争无双派发，旧attempt不接steer，恢复零新请求，review后改文件拒绝旧subject。扩F09真实Pi模式收尾用例到子/孙与steer：单/多工具部分派发、待批准、cancel竞争、回执/检查点丢失后每个toolCallId有真实配对，额外模型请求0；无未知的旧轮只failed一次且显式新prompt可准入，有实际未知后代不假settled。加三策略与grants交集、自动限额/无进展/unknown停止、simulation→hardware不能复用批准、同DUT多别名争用、旧会话null与缺role变体；两个入口复用同预算/授权/队列/snapshot，保存实际请求计数/身份/回执。
8. 用可控runtime完成开发→只读审查→测试→集成后重核链及九模式实例，实际UI/CLI做/mode query→apply预览→执行、queue/steer/撤回与父树取消；展示当前在途/下一操作模式、目标与限额，布局变化零动作。research联网、debug/测量/仿真/优化/系统集成按S18/S02与对应E包能力验真实链；缺模型/专业adapter时仅对应分支受阻，合法本地工作仍可继续，fixture不关闭真实链。

9. 实现契约§18.1–18.4：`task.delegate`/`task.await`经ToolBroker注册，按七步准入顺序在登记前拒绝（Schema、树与祖先、上限、有效权限、预算、依赖、工程写范围），三种执行策略各自的提案/预览批准/冻结allowedDelegations自动派发；DelegationLimits随树根冻结并在登记前拒绝超限；settle/registered两种await、按确定标识幂等的task.await、有界ChildRunReport、未处理结果阻止completing、按契约§18.2持久TaskWaitBinding，将纯调度等待转交WorkspaceService后进入awaiting-descendants；原模型toolCallId仍待配对但仅该等待豁免让槽阻断。原协调域持久保存检查点/等待绑定、关闭继续dispatch并确认无其他在途执行后，活跃非根run才可交回逻辑子Agent名额；根run本就不占该名额。专属runtime进程容量只有Host确认原进程/Job退出且释放持久化后才回收；复用runtime中的逻辑让槽不谎报进程已退出。恢复按新登记顺序重新取得所需子Agent名额与实际Host容量，保留原attempt/调用身份且只配对一次；其他在途工具/未知结果不让槽，等待不重置限额；PromptService拥有AgentDefinition的草稿/发布/禁用/导入映射，reviewer类禁用工具不被父授权覆盖，project作用域须显式启用。F09工具registry与F11命令贡献由原owner交接后接入，不另建注册表；两工具在本包验证前不注册、不出现在帮助中。


- [ ] 10. 在`hook-coordination.ts`落实`task.preflight`和`tool.before`交接：原Schema/树与祖先/当前权限/目标身份/所需资源预留检查通过后才登记HookInvocation并调用S06隔离Host，真实派发前再次核对原批准、epoch、claim与期限。`allow`只继续原准入；`deny`形成原操作拒绝且下游派发数为零；`require-approval`沿原ToolBroker typed preview/approval等待，批准不能放宽Hook权限；`defer`只绑定不同已登记资源或用户批准，固定deadline不晚于原Task/Attempt期限。Hook不得改原参数、目标、模型或requestDigest，修改须新typed preview/approval。`hook-coordination.test.ts`验证四种结果及有效继续；超时、断连、协议错误、unknown、撤权/版本变化和取消抢先提交时拒绝新的不可逆派发并保留可查询调用，批准晚到不复活旧操作。测试用事件身份/摘要/有界引用；无逐项ContentRef授权不得交原prompt、完整参数或秘密。 必需场景：`hook-preflight-and-tool-admission`。
- [ ] 11. 在原依赖图与等待协调域登记Hook等待边并在挂起前校验，等待被拦截的同一OperationId、同一工具批次、自身或自身后代均返回`HookCycleDetected`，零额外Hook/任务派发且不留下环。`hook-backpressure-recovery.test.ts`以真实S06隔离测试扩展覆盖独立`hookConcurrency`及有界队列满载，Hook待处理自身不占subagent许可；父run仅在完成§18.2持久纯等待交接及对应进程核对后才可让出许可；模型、构建、设备预算分别受限，无关工程仍推进。覆盖配置N（默认4）名额已满时非根父任务通过持久纯等待交回逻辑名额、根任务等待不虚增名额、专属进程未退出不得回收Host容量；等待结果就绪后按同一公平队列重入且不预留给原树。取消/到期/撤权关闭后续准入，保留工程/设备claim、未结预算和unknown；新调用与恢复各竞争点均不能超过本次配置N的活跃子Agent上限或实际进程档案。 必需场景：`hook-cycle-rejection`、`hook-backpressure-and-subagent-handoff`。
- [ ] 12. 沿原Journal以`invocationId + operationId + eventRevision`去重，S06查询原隔离Host状态，F09仅向原toolCallId持久配对一次。Hook排队、开始、defer/批准提交、父等待交接、进程退出、逻辑名额/进程容量释放、结果提交和配对各边界注入重启；查询原OperationId与claim，unknown不重放、未证实退出不释放进程容量、已交回逻辑名额不重复归还、已提交结果不重算。恢复不得重发delegate/工具/模型请求或重置deadline/预算。异步`tool.after`、`task.settled`、`task.cancelled`、`session.recovered`、`evidence.created`只消费`observe`；失败/超时/重复事件只补Hook诊断与证据，原OperationReceipt字节及原工具终态不变，不回滚已完成工具。
- [ ] 13. 在`subagent-capacity.test.ts`和S10入口落实默认同时执行4个subagent、其余排队，并按本版声明的支持上限验证配置N：固定容量profile、足以容纳测试图的DelegationLimits、机器/来源/包manifest及模型/构建/设备/Hook各预算。覆盖多个数据根、多个树和嵌套非根run共同占N个许可，第N+1个等待或明确拒绝；超出已验证支持范围的配置明确拒绝，不能静默放大。根/协调run另计且实际进程仍有claim。用真实Pi派生会话经产品运行路径产生重叠执行区间，分别报告活跃subagent和实际进程数；本地模型协议接收器须标明fixture，不能只建排队记录/空会话或从进程数量推算子Agent数。小容量夹具用于确定性竞争测试，更高支持上限只凭实测发布；100仅为后续压力研究候选，不设为首发或发行门禁。保存公平排队/让槽、取消延迟、独立背压、跨根恢复与Job排空、内存/成本及零重复副作用证据；缺运行条件记录受阻，不能凭文档或配置宣称已交付。 必需场景：`subagent-configured-concurrency-and-fair-recovery`。

**S10自动review/debug子轮次：** 按模式§7与工程§3.7–3.8在原任务实现内新增`packages/workspace-service/src/tasks/{completion-loop,review-provenance}.ts`，以及`tests/platform/tasks/{completion-loop,review-independence}.test.ts`，登记同一S10套件。固定ValidationPlan/原测试与required断言/预算，ChangeSet稳定→真实静态/编译/测试→不同run读取准确Diff/源码独立review→按失败证据复现与最小修复→新subject重验；结果消费S09的ResultClaimSet。S10前期用已完成的本地适配器验调度/失效，真实工程/硬件分支按E02/E03/E12/E14/E20交接后联调，不反向阻塞底座。反例包括作者换role自审、多个review只重复同摘要、review后改代码、删测试/skip变绿、不可复现、无进展、预算耗尽、取消/unknown；证明未执行不写通过、失败不被多数意见覆盖、已有授权内普通验证不反复确认，有限修复保持原范围。一般debug模式与实板Debug工具分别验证，自动流程不隐式烧录/复位/切网。

| 场景 | 明确断言 |
|---|---|
| 开发已写文件但handoff未到达 | 接力查Journal，不执行第二次写入 |
| 审查角色调用写工具 | PermissionDenied，文件hash不变 |
| 两根争第N个子Agent许可，另一根/嵌套run请求第N+1个（默认N=4） | 全部非根活跃run共享本次配置N；只有一方取得最后名额，另一方等待，根协调run不占子Agent名额但实际进程仍受Host容量与claim保护 |
| 父取消与孙任务登记同时发生 | 登记在前纳入停止，登记在后拒绝；孙任务未知使父仍待核对，无关树继续 |
| 同条输入撤回与消费竞争 | 只有withdrawn或唯一promptOperation胜出；原enqueue digest不变，模型请求无重复 |
| cancel清队列期间新输入、旧accepted晚到 | 关闭接收后拒绝新输入并保稿；旧回执不清用户更新后的草稿 |
| steer目标已结束或重启恢复队列 | 条目needs-review，不发送到下一attempt；恢复查询不增加模型请求 |
| review通过后集成/冲突解决改源码 | requiredSubjectDigest失配，旧证据可查但不让新版本通过，重新验证关联新manifest |
| plan存计划或review收到自动修复建议 | Artifact可保存，工程hash/写与commit调用数不变；建议文本不授写权限 |
| build→ask与工具dispatch/旧队列并发 | 已dispatch原绑定可查，旧未派发工具真实拒绝配对/条目needs-review且零自动续问；旧轮无未知时failed后显式新发可准入，实际未知仍待核对；模式回执丢失查询原op不再改revision |
| 自动修复无进展、费用/时限耗尽或子任务换session | 到固定限额停止新准入，父额度不重置；已发生/unknown保留，不自动扩大授权 |
| 仿真换实机、多目标部分通过或只换布局 | 旧批准/证据不串环境，部分结果不报全通过；布局变化模型/设备调用数0 |
| suggest/preview/auto下委派 | suggest只存提案、零登记零claim；preview未approve零派发且输入变化返PreviewStale；auto仅在冻结allowedDelegations内自动派发，模型自填更宽条目或autoClose不生效并转预览 |
| 显式小树策略的深度/扇出/累计超限与换定义重开 | 固定maxDepth=2、maxChildrenPerRun=4、maxRunsPerTree=32的限制夹具中，孙再委派曾孙、第5个并发子run、第33个run均在登记前返回DelegationLimitExceeded；子session、名额与预算预留计数不变，取消重开不重置累计。该夹具不替代默认4及本版已验证配置N的产品容量用例 |
| settle/registered等待、重复await与pending | settle未配对直到子树收尾；registered立即返回句柄且仍受cancelTaskRun；await按runId/spawnOperationId幂等，超时返回pending不重派发，重复等待不重复计toolOperations |
| 父结束回复而子结果未处理 | 父attempt settle但Task不进入completing，需我处理出现入口；显式处理才发新prompt，自动续问模型请求0；autoClose经用户确认或冻结条目声明时由收尾流水线消费 |
| 两个子Agent同时询问器件封装与串口参数 | questionId绑定requester/parentTask/childRun与questionRevision，窗口重排或重启仍显示归属；答复只能消费至匹配pending question，旧revision零派发 |
| 必答硬件前置未答、可选背景未答且有无关可运行任务 | required question阻断依赖节点，independent DAG节点继续；optional无答复保持未提供，并在TaskRun终态后只允许历史注记，绝不填推测事实 |
| 问题已取消/修改后收到浏览器或另一窗口旧答复 | 按旧questionId返回QuestionRevisionStale或QuestionClosed，不建新Attempt、不自动消费、不更改更新后的草稿 |
| N个活跃非根父run分别等待waiting-slot子任务（默认N=4） | settle与registered后task.await两条真实路径分别覆盖；仅持久交接并关闭dispatch的纯等待可让出逻辑子Agent名额，其他工具/unknown禁止。专属父runtime须Host确认退出才释放进程容量；子任务能推进且活跃非根run总数≤本次配置N，根run不虚占名额。项目/设备claim不隐式释放；父按新登记顺序公平恢复，保留原attempt/toolCallId/目标与时限，不重委派、只配对一次 |
| 等待转交、逻辑名额交回、进程退出确认、结果提交与配对边界崩溃/取消/到期/切模式 | 查原TaskWaitBinding/Journal/Host恢复；未持久关闭dispatch不交回逻辑名额，未确认退出不释放进程容量，重启不重复归还；已提交结果不重算、不重派发；取消与模式失效关闭后续模型准入并按原规则收尾，pending不冒充子任务完成，重复恢复不重置限额 |
| reviewer类AgentDefinition被有写权限的父委派 | 写文件、提交与启动进程类工具PermissionDenied且文件hash不变；定义禁用后未派发委派失效，在途run按实际结果收尾 |
| 导入Pi/Claude Code frontmatter定义与工程内候选 | 逐字段映射预览，未知字段保留并说明，导入零执行；model无对应来源标未绑定不可委派；工程内定义未显式启用时委派拒绝 |
| Hook allow/deny/require-approval/defer及超时、断连、unknown | 原权限/目标/资源检查先行；allow后复验再派发，deny及未批准/defer/未知均零下游派发；同调用可查询，批准/取消竞态只有一个权威结果 |
| Hook等待自身操作、同批次或自身后代 | 挂起前HookCycleDetected，等待图无环，零额外派发；合法外部已登记依赖受原deadline约束 |
| Hook队列/模型/构建/设备独立满载 | 每类仅消耗对应额度，无关工程继续；Hook排队自身不占subagent许可，父run让出许可须完成原持久等待交接；共享配置N不因Hook数量或子树扩张 |
| tool.after或恢复观察Hook失败、事件重复/晚到 | 原工具OperationReceipt字节和终态不变；Hook只留诊断，原事件幂等且零重复副作用 |

**必需门禁绑定（待实现）:** `services-S10`的owner为S10，以下均归AP16.03并登记原`tests/platform/gate-requirements.json`：`hook-preflight-and-tool-admission` → `hook-coordination.test.ts`；`hook-cycle-rejection` → 同文件的等待图反例；`hook-backpressure-and-subagent-handoff` → `hook-backpressure-recovery.test.ts`；`subagent-configured-concurrency-and-fair-recovery` → `subagent-capacity.test.ts`。S10入口必须执行并输出场景回执，缺绑定/跳过/只见fixture不能满足full-product必需场景；F06独立容量仲裁、S06生命周期与F09适配器证据由原owner交付，本包绑定其组合证据，不改其底座依赖方向。

**验证/证据:** S10入口聚合任务/执行树/输入队列/模式策略/切换/结构化提问及Hook/子Agent容量行为测试；保存DAG/tree/claim、队列原摘要与新prompt关联、modeRevision/原与新绑定、Question/Answer revision与wait condition、自动限额、draft回执、Review/Validation subject、恢复/取消轨迹与拒绝后零派发计数；保存HookInvocation原身份/版本/epoch、前置检查与dispatch时序、拒绝后零动作、观察失败前后原回执摘要、容量profile与实际逻辑子Agent/进程分列峰值、各资源使用量、跨根队列登记/准入/让槽/恢复时序与排空证据；真实链单列source-runtime/real-model/专业环境，UI保存system-pointer证据。默认4或本版声明支持上限的实际产品路径门禁未通过时，S10-A/AP16.03该子场景及S10整包保持开放；文档登记和本会话开发并行数均不是产品容量证据。
**AP/LEG:** AP16.01、AP16.02、AP16.03、AP16.04、AP16.05、AP16.06、AP19.04、AP02.02、AP02.03、AP02.05、AP02.06、AP02.07、AP02.08、AP09.06、AP12.07、AP12.08；工作树分支关联AP01.03、AP03.04。
**停/受阻:** E写入/构建未交付时只验证只读/fixture分支，不能临时直写磁盘补齐演示。F04新schema、F06容量接口、S06真实Hook Host或F09适配器交接缺失时，只阻对应本包联调与最终证据；不反向阻塞底座，也不新建Journal、全局容量计数器、权限或Hook执行owner。

## S11：旧功能范围矩阵与工程工具适配

**dependsOn:** S04。

**依赖说明:** 复用 R0 原始源行为和旧包基线。逐项核对 AP10 与 AP11 的在范围能力及排除检查。
**必读:** LEG 全表、契约§2.1/14、总spec§1.1/§9、历史产品完成清单与 AP11。
**文件:** 新增 `docs/contracts/legacy-parity-v1.md`、`packages/workspace-service/src/migration/parity.ts`、`packages/workspace-service/src/maintenance/{plans,adapters,restore}.ts`、`apps/desktop/src/features/migration/ParityMatrix.tsx`、`apps/desktop/src/features/toolbox/MaintenancePanel.tsx`、`tests/platform/migration/parity.test.ts`、`tests/platform/maintenance/actions.test.ts` 与 `tests/platform/services/S11.test.ts`。复用 DevToolboxService 中明确保留的工程动作。
**边界/字段:** 每条记录 sourceFeatureId、sourceVersion、sourceBehavior、scopeClass、currentAdapter、implementationOwner、dataAuthority、deploymentPrerequisites、equivalence、acceptance、evidence 和 remainingResponsibility。范围处置和实际测试状态分列。

1. 按总 spec §1.1 将 New API、CCS、网关管理、反代、外部客户端配置接管及其他用户移出功能登记为 user-removed。记录原值位置和不导入原因，保留 R0 的历史配置、渠道、文件与证据。
2. 对模型直连、Embit工作区迁移/恢复、连接诊断、环境检查、开发端口诊断与受控构建缓存逐项登记 scopeClass、保留入口、权限、预览、执行、取消、恢复和适用验收。
3. 实现范围内维护动作的 CommandRegistry 处理器和独立预览。冻结 commandId、目标物理身份、进程创建身份、配置 hash、当前权限、恢复范围和 planHash。执行前重核活跃占用与路径边界。
4. 使用隔离配置根与临时工作区验证允许动作、取消、故障、恢复及范围排除。历史模型和客户端配置使用无秘密夹具，断言零导入、源值保留、无入口与自动启动。保留的 HTTP/SOCKS 出站配置仍可用。
5. 用实际 UI、命令面板和 CLI 复核保留入口。记录明确诊断、恢复结果和字段投影，原历史结果继续保留。

| 场景 | 明确断言 |
|---|---|
| 源数据包含 New API/CCS、反代或外部客户端设置 | 按用户移出报告原值位置。网关、外部账户读取、登录、导入、外部配置写入及自动启动均为零 |
| 保留工作区字段遇未支持映射 | 保留源，显示差异和剩余责任 |
| 连接配置或开发环境恢复 | 目标修改及恢复匹配原字节 |
| 端口 PID 复用或清理目录变化 | 拒绝原计划，保留未知进程、新文件与根外数据 |
| 维护动作缺权限或仍有活动会话 | 显示缺项与执行次数零 |

**验证/证据:** S11 聚合 migration 与 maintenance 实际测试，保存范围矩阵、原值与处理计数及保留动作的回执和恢复证据。
**AP/LEG:** AP10.01、AP10.04、AP10.06、AP11.01、AP11.02、AP11.03。LEG-01、LEG-02、LEG-03、LEG-04、LEG-05、LEG-09、LEG-11。

## S12：依赖来源、固定版本与更新回滚

- [ ] 0a. 按编译专项§3.1.1交付受管工具链并排安装/离线导入/更新回退与外部安装只引用边界；原DependencyPlan/updates实现与DependenciesPanel展示来源/精确版本/影响/失败，不改工程pin。`tests/platform/services/S12.test.ts`注册必需场景`toolchain-side-by-side-update-rollback`（AP20.04，services-S12），验证坏摘要/断网/磁盘满/取消/崩溃保留旧版、原ID恢复、未验证候选不可激活；本机真实安装结果与注入夹具分列。向E03交接已验证版本引用，不等待全部adapter或实板。

**dependsOn:** F13。

**依赖说明:** MCP、扩展与解析器包验证分别等待 S05、S06、S07 对应交付，通用下载与来源测试可先执行。
**必读:** 契约§7/9/12/23；命令专项DependencyPlan；参考固定SHA/许可证条目；工程生命周期首启。
**文件:** 新增`packages/workspace-service/src/dependencies/plan.ts`、`download.ts`、`verify.ts`、`updates/trust.ts`、`updates/activate.ts`；新增`apps/desktop/src/features/settings/DependenciesPanel.tsx`、`UpdatesPanel.tsx`、`tests/platform/release/update-trust.test.ts`、`tests/platform/services/S12.test.ts`；修改F创建的`runtime/dependencies.json`、`scripts/build-platform.ps1`。
**边界/字段:** DependencyPlan固定source/version/digest/size/license/target/network/capacity；运行manifest含product/Pi SHA+patch/固定模型目录生成输入digest/Host/protocol/schema/dependency hashes/SBOM，模型目录数据锁、离线生成及source/product身份沿F03唯一契约，不在S12另建目录生成器或用实时目录覆盖固定输入。来源认证与完整性hash分开，活动会话固定旧版本。

1. 汇总F/S/E实际使用依赖，核对许可、再分发与安装脚本，固定lockfile/来源/版本；未审查下载不能作为build隐含步骤。
2. 写包与manifest一起篡改、发布者变更、签名过期、同ID同version不同digest、断网和损坏缓存用例。
3. 实现DependencyPlan预览与隔离下载staging，走容量预留，按源/哈希/大小验证后封存；断点继续仍核对固定内容。
4. 固定首次信任、受信公钥/签名或等价认证清单、轮换与撤销规则；无签名发布者身份时仅可手工信任明确摘要，不显示自动认证。
5. 检查runtime/Host/schema兼容，准备并排新包；活动任务未settled不切换其可执行文件或删除旧插件。
6. 激活前记录原包/配置版本和回退位置；新包健康失败回退包引用，不回写未来schema或抹掉新数据。
7. UI展示实际版本、来源证据、缺依赖与手工信任差异；离线可用旧缓存但不取同名最新版冒充。
8. 在搬离源码的发行包运行依赖探测/更新失败/回退，保存包闭包与没有开发目录/global Pi依赖的证据。

**升级兼容接口落实：** 按公共契约§23由原updates/trust、updates/activate与dependencies/verify消费同一版本兼容矩阵和配置迁移契约，新增`tests/platform/release/update-compatibility.test.ts`并登记S12入口。预检精确产品/Host/runtime/扩展/协议/各域schema组合，配置保真覆盖schema允许保留的非执行字段、可选值、省略语义和凭据引用，未知安全字段/未来schema拒绝写入；不能把反序列化成功当成兼容，或为了启动新版本丢字段重存。迁移先在隔离输入上验证可恢复性，固定源/目标版本和迁移实现摘要；原操作中断、旧包不能读新schema、扩展声明不兼容、回退保留升级后新增数据均有反例。本包使用F10已有checkpoint完成已交付数据域的隔离升级/回退，尚未交付领域不得伪造通过；S13全域备份与S15ChipDeck工作区切换后续消费本包接口并承担其联调，不反向成为S12前置，不另造迁移账本或把通用下载通过算全量升级通过。

机器Coordinator payload按数据生命周期§4.1作为独立受保护组件管理。S12验证目标发行物/摘要、Host与服务协议及机器记录schema兼容，并把升级兼容结果交给F06的管理员`service-upgrade`操作；普通产品`activate`不得改服务ImagePath、服务账户或机器claims。服务升级失败须保留原authorityId/epoch及原服务payload，不能用普通产品版本回退替代。

| 场景 | 明确断言 |
|---|---|
| 篡改包并同步改manifest hash | 来源认证失败，不自动激活 |
| 同版本不同digest | 拒绝静默替换，保留旧包 |
| 新包不兼容数据schema | 停止激活，旧数据不被降级覆盖 |

**验证/证据:** S12入口、构建manifest/SBOM/签名验证日志和独立包回退记录；网络缺失只影响依赖下载分支。
**AP/LEG:** AP20.01、AP20.02、AP20.04、AP13.03、AP13.07；LEG-10的发行输入部分。
**停/受阻:** 缺受信发布密钥时不伪造签名；不得自动执行未知安装脚本或修改用户全局SDK/驱动。

## S13：跨服务备份、恢复与容量保护

**备份定位与跨账户恢复：** 复用F10的typed请求与DataTargetIdentity，BackupRestorePanel提供明确目的地、catalog或external manifest来源、externalRefMapping及缺失项展示。原`backup-capacity.test.ts`扩全域“异卷备份→复制完整目录→另一Windows账户无catalog→选新根/重映射工程→读取原历史”实例；preview零建根，source/hash/映射/祖先身份变化拒绝旧计划，凭据/撤权不可重绑保持原受限状态。不要为导入外部manifest另建扫描服务或假造来源RootOwner。

**dependsOn:** F13、S04、S06、S08、S09、S10、S17。

**依赖说明:** E模块加入对应WriterCheckpoint后才能验其全量备份。
**擦除验收分层:** S13不等待S16的bootstrap/Installer或卸载后维护包。S13在已交付F06权威和原DataLifecycleService上验证设置页、服务入口、writer/pin协调、根外恢复记录及同OperationId中断恢复，交接固定schema/依赖和可封装的服务/域适配器。真实有TTY bootstrap、维护闭包封装/签名及完全卸载应用payload后的独立离线擦除/恢复归S16/AP13.09/.10，必须在pre-publication验证；公开下载/同版指南smoke仍沿既有post-publication边界。S13通过不关闭这些后置子场景，S16继续依赖S13，不削减最终验收。
**必读:** 数据§1–5；契约§3/5/10/13.3/16.5/18；记忆专项§8；UI§17。
**文件:** 增量修改F10的`packages/workspace-service/src/storage/{capacity,pins,cleanup}.ts`与`backup/{checkpoint,manifest,restore}.ts`；新增`packages/workspace-service/src/storage/erase.ts`及`packages/workspace-service/src/backup/writers/{models,extensions,knowledge,prompts,tasks,engineering,memory}.ts`作为领域适配；新增`apps/desktop/src/features/settings/BackupRestorePanel.tsx`、`StoragePanel.tsx`、`DataManagementPanel.tsx`、`tests/platform/data/{backup-capacity,data-erase}.test.ts`、`tests/platform/services/S13.test.ts`；必要Host适配仅扩展F06的`src/AgentLauncher.Host/Authority/HostAuthority.cs`。DataErasePlan复用F10 DataLifecycleService与原HostAuthority operation journal，不建立独立删除账本。
**边界/字段:** 复用F10同一BackupPlan/WriterCheckpoint/BackupManifest/RestoreGeneration/StorageReservation/RetentionPin服务与存储；新增writer仅贡献flush/文件manifest/恢复映射，不建立第二备份协调器、容量余额或GC。DataErasePlan首版固定整根受管数据范围，冻结root/祖先身份、owned-file manifest摘要与逐项回执；先关写入并处理RetentionPin，再同OperationId删除/恢复，最终写入防旧备份复活的root tombstone。备份barrier或verified-checkpoints，恢复新root/generation/epoch，不复活Approval/claim/running。

1. 保留F10已登记Pi session、SessionIndex、Journal和内容库writer，新增知识代际、提示词、扩展、任务执行树/输入队列、工程产物与memory checkpoint适配；记忆writer包含记录/策略/Recall引用及MemoryForgetLedger删除水位，各模块贡献flush边界/不可变文件/依赖引用，不能替换原注册表而遗漏旧域。
2. 在F10同一协调器写跨旧/新writer持续变更、缺检查点/引用文件、复制中断及hash不符用例；只有完整manifest原子发布后可恢复。
3. 接入F10已有屏障等待/固定checkpoint复制机制，新增writer不能在线一致时受控等待空闲；不强杀任务制造快照。
4. 经F10同一restore流程在隔离新根核对各新增域schema/hash/依赖/外部映射；旧活动操作/输入队列只作待核对历史，凭据不可解密要求重绑定，撤权不回滚。memory恢复合并当前MemoryForgetLedger权威水位；无法获得来源authority anchor的旧备份只隔离导入，不自动激活已遗忘或权限未知的记录。
5. 让构建/采集/索引/provider输出使用F10同一StorageReservation接口并由原HostAuthority跨根按物理卷仲裁；reservedBytes只表示未消耗承诺，expiry不自动释放active/unknown生产者额度。
6. 将新生产者接入原控制回执保护预算/低水位与停止通道，验证无需等待新日志；实际停止与持久成功分开，失败保存截断/未知并阻止自动重启。
7. 给原GC增加新域pin/reader revision/依赖闭包，不另设可删目录捷径；只清平台可再生缓存/临时数据，删除前核对真实路径，不删用户源文/证据/备份。
8. UI完成创建备份→新根恢复→引用/历史核对→模拟容量受阻→取消→清理；保存每个故障点和恢复回执。
9. 以设置页和原DataLifecycleService在隔离数据根执行同一DataErasePlan；预览摘要/root identity变化、活动writer/RetentionPin/unknown操作均拒绝删除；逐文件删除中断按原OperationId恢复，旧备份与外部工程/备份不被触碰；缺交互确认、root被替换或已删除文件出现未知内容时拒绝扩大范围。服务保留原OperationId恢复入口并交接S16所需schema/固定依赖；真实TTY bootstrap及卸载后入口留给S16，不作为本包完成条件。验证删除原根Journal前恢复记录已在同一authority根外持久化，删除意图与回执之间崩溃、对象被替换、首项删除后的取消及expectedAbsent/retained终态；共享凭据只解除本根引用。擦除tombstone保存各域删除水位供机器退役及重装消费。
10. F06服务退役基础用例与本包真实DataErasePlan→退役集成用例分开。S13仅在F06原authority/decommission接口交接完成后才运行后置集成，不把真实擦除回执要求回写成F06包前置。选择已批准的实际擦除操作先取得稳定DataEraseReceipt/根外水位，再用原身份执行decommission，核expectedAbsent祖先/路径、原root claim tombstone和单调删除水位；擦除/退役各自保留原OperationId及中断结果，不接受synthetic receipt或只删目录凑空根。

| 场景 | 明确断言 |
|---|---|
| 两根各申请同卷剩余大部分 | 原子准入至多一方，公共余额不重复发放 |
| 完全写失败时请求停止 | 停止已发送，未持久回执不报成功；资源未知保留 |
| 旧备份包含已撤权资料/旧claim | 新根不恢复执行权或外发权，不释放原根claim |
| 遗忘后恢复旧memory备份或搬到新机器 | 当前tombstone仍阻止召回；删除权威不可得时隔离，不自动激活 |

**验证/证据:** S13入口使用隔离可控卷/故障注入，禁止填满系统盘；保存checkpoint/hash清单、真实恢复引用和容量/停止轨迹。
**AP/LEG:** AP13.05、AP13.06、AP15.04、AP15.06、AP02.07、AP28.09及AP13.09的服务/设置页擦除子场景。AP13.09/.10的真实bootstrap与卸载后维护闭包由S16后置验收，不以S13子场景通过关闭整项。为 S14/S15 的Embit工作区迁移和回退提供一致备份、恢复材料及容量保护。
**停/受阻:** 任一必需writer没有一致点则全量备份受阻，不能静默排除；可继续明确缩小范围的另一次预览。

## S14：真实配置的隔离导入与精确撤销

**混合秘密配置恢复：** 必须读公共§14.1；原migration plan/Journal逐文件固定recoveryMaterial判别分支与ProtectedConfigurationPreimageRef。S02原Host凭据服务封存精确受保护前像，首个目标写入前验证全部材料可恢复；Renderer、普通备份、Diff、日志不拿原文。原`isolated-import.test.ts`使用合成secret及不规则格式证明崩溃后原字节可恢复，源变化不重新猜内容；目标人工编辑/当前撤权/保护绑定不可用分别拒绝。不能以脱敏JSON加当前key充当原文件恢复；跨机器不能解密时明确需重新绑定。

**dependsOn:** S11、S13、S12、E01。

**依赖说明:** 环境迁移另需E03，布局迁移使用F12完成的持久化契约。
**必读:** 总spec§9、契约§14、LEG-06 及用户移出条款、UI 迁移页。
**文件:** 新增 `packages/workspace-service/src/migration/{preview,mapping,apply,restore}.ts`、`apps/desktop/src/features/migration/{MigrationPreview,MigrationResults}.tsx`、`tests/platform/migration/isolated-import.test.ts` 与 `tests/platform/services/S14.test.ts`。
**边界/字段:** 迁移plan固定源/目标真实路径身份与hash、schema、字段映射、凭据引用、备份、冲突及planHash；重复apply复用原OperationId，目标改变不可盲撤销。导入与运行接管是两个动作。

1. 按用户指定源或R0已授权只读源做隔离副本，记录真实文件清单和摘要；不猜生产路径，不停止旧客户端。
2. 为EmbeddedProjectStore schema1全部字段/Profile.Id、workspace、模型、布局、MCP/skills/提示词/知识引用逐项映射，未知字段列差异。
3. Codex/Claude历史仅归档/查看并标来源，禁止写成Pi原生session；凭据按S02受控引用迁移，不塞普通JSON。
4. 创建冻结预览，显示投影/归档/不支持/冲突、目标写入与恢复范围；未确认映射不能自动填默认值。
5. 在新数据根apply：排他锁→源目标摘要核对→备份→原子步骤→Journal回执；每步崩溃可由原计划继续或恢复。
6. 在隔离Embit工作区加载工程、布局、直连模型设置和其他已映射数据，核对实际生效值与当前凭据重绑定。New API、CCS、外部客户端和反代配置按排除项记录。真实模型请求沿 S01/S02/S04 的独立授权与证据。
7. 测试源在预览后改变、目标被人工改、重复apply和中断恢复；撤销只在目标仍匹配迁移结果时进行，保留冲突双方字节。
8. 保存逐配置对照与精确恢复字节结果，将仍归档/未支持项回S11责任矩阵；生产接管交S15，不在本包顺手切换。

| 场景 | 明确断言 |
|---|---|
| 预览后源/目标变更 | 拒绝旧计划，原目标字节不被覆盖 |
| 同op重复apply | 同一迁移回执，写入次数不增长 |
| 撤销前用户改目标 | MigrationConflict，不能恢复旧备份抹新值 |
| 含旧网关/CCS/反代配置的工作区 | 预览列为用户移出，保留源字节，零网关运行、外部凭据读取及客户端写入 |

**验证/证据:** 保存 S14 隔离实际工作区导入的字段表、实际生效配置、原字节与恢复摘要。
**AP/LEG:** Embit工作区隔离导入、精确撤销和当前凭据核对按 AP09.03、AP13.03、AP13.05。AP10.01、AP10.02、AP10.03、AP10.04、AP10.06 及 LEG-02 至 LEG-06 核对对应退出项。
**停/受阻:** 缺具体工作区源时真实迁移受阻，保留隔离夹具证据。

## S15：Embit工作区切换、在途排空与数据回滚

**恢复材料消费:** CutoverPlan 沿 S14 与公共§14.1 冻结受影响的Embit配置前像与计划后态。用实际文件字节核对第二目标失败、持久化中断和源变化后的恢复。当前撤权或 CAS 冲突时报告需重绑定或冲突。

**dependsOn:** S14、S13、S04、S12。

**依赖说明:** 拟在目标Embit工作区继续使用的实际工程与设备流程须通过相应 E 任务验收。
**必读:** 契约 §14 CutoverPlan 及 §23 升级兼容、数据 §2/4、LEG-06 退出记录及 UI 的Embit版本切换与恢复状态。
**文件:** 新增 `packages/workspace-service/src/migration/{cutover,cutover-journal,rollback}.ts`、`apps/desktop/src/features/migration/CutoverWizard.tsx`、`tests/platform/migration/cutover.test.ts` 与 `tests/platform/services/S15.test.ts`。
**边界/字段:** CutoverPlan 冻结Embit工作区物理根、generation、运行版本、配置与回退包。阶段 preflight→prepare→quiesce/drain→switch→verify→commit 或 rollback。部分切换保留明确状态。

1. 从用户指定目标核对Embit工作区和版本，完成预览与备份。隔离演练使用 S11/S14 的映射与排除清单。
2. 验证每阶段崩溃、磁盘错误、旧运行仍活跃和持久记录中断，原操作与实际 owner 对齐。
3. 准备并探测新工作区。关闭旧工作区新写入，原 owner 排空在途请求。
4. 持久化旧值、新值、hash 和回执后切换 active-generation。未知步保留原计划和恢复入口。
5. 用实际Embit入口加载目标工程和设置，核对实际工作区及模型绑定。已授权模型流记录原请求与用量，并随工作区证据留存。
6. 验证新工作区已有任务、用量或配置时的回滚，先冻结、保全并按兼容规则处理新增记录。已移出的网关、客户端配置、反代和后台任务在恢复中保持排除。
7. 真实切换仅按明确的Embit生产目标和授权执行。保存实际结果和恢复位置。

**跨版本配置与迁移落实：** 沿公共契约§23消费S12同一兼容矩阵，在原cutover/rollback及`cutover.test.ts`实现预检→备份提交→隔离迁移→激活验证→回退。输入固定各组件/扩展/协议/schema、配置原字节与迁移实现；可支持配置须保留schema允许的非执行扩展字段/省略语义/原凭据引用，未知安全字段/未来schema或无法证明安全保真时明确受阻，不生成删字段的默认配置。验证每个持久边界中断、配置并发变化、迁移后旧包不可读、回退时已有新数据与当前撤权；原OperationId恢复、旧新数据分别保全，回滚不恢复已撤销凭据或重做未知副作用。矩阵/迁移规则由原契约与服务维护，本包不另造版本数据库或把扩展更新绕过S06生命周期。

| 场景 | 明确断言 |
|---|---|
| 旧请求正在流式时切换 | 原请求只由旧owner结束，新系统不重发 |
| 切换部分失败 | 保留 partial/maintenance，查询已切换配置及原 generation 并恢复 |
| 新工作区产生 usage 后回滚 | 保全待对账用量和新增状态 |
| 切换或恢复遇到外部网关、CCS、反代或其他用户移出项 | 显示不导入原因和原值位置，相关自动启动和外部配置写入为零 |

**验证/证据:** S15 先完成隔离切换和故障恢复，真实部分绑定指定Embit工作区、版本与实际入口回执。
**AP/LEG:** Embit工作区切换、回滚和用量保全按 AP13.03、AP13.05、AP09.05。AP10.03、AP10.05 及 LEG-06 核对外部客户端、外部网关和模型反代退出。
**停/受阻:** 缺生产目标或原在途操作无法核对时保留隔离成果及具体受阻项。

## S16：冻结发行范围、商业UI与最终发行门禁

**开源Agent式完整交付：** 按发行专项§5.1和命令专项§2.6核对仓库模块/源码开发入口、CI/版本/tag/变更说明、最终CLI入口和同版离线手册。最终setup/bootstrap/portable包含embit.cmd与固定Node/Pi/Host，不用用户PATH；干净Windows普通账户不打开GUI，按命令手册§7完成setup安全凭据→模型→工程→会话→任务/工具批准→证据→取消/原ID恢复。分别实测TTY中文/多行、PowerShell 5.1/cmd/无TTY/断管/超时及未加入PATH。pre-publication先验精确资产本地路径，post仅既有AP13.08/.10真实下载/手册smoke；AP22功能不能整体挪到post。没有实际handler/首次使用或开发运行时外置即不通过，不以源码运行/help截图替代开箱验收。缺真实账号按原门禁保留受阻，不阻离线子场景执行。

**安装恢复联调补充：** 自动升级备份显式调用同一BackupPreviewRequest.target.path并在计划/界面显示，恢复消费F10/S13同一source locator、目标empty-directory/owned-staging/pending与映射规则；不另存安装器私有默认目录真相。原AP13.05/.09完整包实例验证无本机catalog的外部备份及根创建/定位中断、源目标变化拒绝；秘密配置前像仍仅原Host凭据服务保存，安装诊断/普通备份零泄漏。

**dependsOn:** S01、S02、S04、S05、S06、S07、S08、S09、S10、S11、S12、S13、S14、S15、S17、S18、F13、E01、E02、E03、E04、E05、E06、E07、E08、E09、E10、E11、E12、E13、E14、E15、E16、E17、E18、E19、E20、E21、E22、E23、E24。

**依赖说明:** 包含真实STM32/ESP32/Linux/FPGA/PLC、测量/调试/仿真/性能、硬件资料、四项目与记忆完整证据；FPGA/PLC必须分别有真实厂商工具/许可/设备支持矩阵及A–D阶段证据、需求映射/协议验证/联合诊断和可复用工程包。任一真实子项受阻，不能关闭全产品门禁，软件或仿真通过不替代PLC现场运动安全核对。
**必读:** HANDOFF当前状态；总spec§10；验收矩阵全部；LEG全部；UI§1–19（含应用/图形安装器/命令行安装器与不可信内容显示）；数据/工程生命周期发行和恢复条款；[GitHub发行专项](../specs/2026-12-05-github-distribution.md)与[安装说明](../../INSTALL.md)。
**文件:** 修改`scripts/build-platform.ps1`、`scripts/test-platform.ps1`、F03创建的`tests/platform/gate-requirements.json`、`README.md`、`docs/INSTALL.md`、`docs/IMPLEMENTATION.md`、`docs/product-completion-20261205.md`；新增`tests/platform/release/{full-product,distribution,install-lifecycle,installer-cli,install-guide}.test.ts`、`tests/platform/services/S16.test.ts`、`docs/contracts/release-evidence-v1.md`。独立bootstrap创建`src/AgentLauncher.Installer/{AgentLauncher.Installer.csproj,Program.cs,InstallerCommands.cs,InstallerConsole.cs}`，复用Windows/Host同一安装执行、S12信任与S15切换协议；新增`tests/AgentLauncher.Tests/InstallerCommandChecks.cs`及已有harness登记由原owner完成，Core不加IO。GUI壳沿`apps/desktop/build/installer.nsh`与F12品牌资源；发行脚本/工作流按专项。共享project/package/锁文件与Host安装入口设单一owner，部署凭据不入文件。以上路径为待实现，不能将目录或help样例存在当实际安装成功。
**边界/字段:** ReleaseEvidence固定source SHA/dirty摘要、product/Pi/模型数据/Host/dependencies/schema/包hash、测试运行ID、gateScope/必需清单摘要/必需与实际差异、AP/LEG对应状态/证据/受阻原因、安装/回退/桌面入口。最终门禁显式full-product并固定PackageDirectory与package-manifest.json原字节SHA256；source产物、foundation或development报告不能冒充最终发行证据。full-product 要求本次冻结范围内的 `core-required` 能力全部通过，并对同一候选包完成 `user-removed` 排除检查。报告记录保留项的实际验收结果及退出项的排除证据。

**开源归属交付：** 按发行专项§2.1与AP20.01/.02，S12原来源清单关联最终SBOM，S16逐文件核LICENSE/NOTICE/第三方许可证、作者/固定版本/修改说明及实际分发所需对应源码或材料；设计参考、复制修改、运行依赖和随包资源分别登记。最终GUI关于/许可、CLI帮助或licenses入口及离线清单同版可达，缺许可/声明或义务材料不完整的组件阻断发行，不以致谢代替许可证履行。Pi及其他上游原版权不因产品改名移除；单板机镜像/固件/驱动/字体/权重另核许可，不默认随包。

**内置技能包门禁交接（待实现）：** F13原`package`套件登记AP25.04场景`builtin-skill-package-provenance`，逐字节核最终清单内技能正文、来源/许可证/NOTICE和离线目录。S16消费同一候选包/manifest证据，不以开发目录或S06夹具替代；无许可、空正文或伪官方标签阻止包验收。

**扩展交付文档：** 随同产品候选打包公共§23的`api-compatibility.json`、F04/S06同版`docs/contracts/extension-api-v1.md`及声明式面板/命令、独立进程adapter示例。文档解释实际扩展点、manifest/schema/版本、权限、status/cancel、错误、测试、迁移/回退与弃用窗口；例子仅在隔离根显式加载，不能在安装时自动运行。在本包distribution/install-guide套件核验包内版本/来源摘要与帮助一致，并从干净安装实例按指南完成一个示例的启用→调用→禁用→升级拒绝/恢复；样例成功不能代替真实来源/设备与完整兼容矩阵。

1. 汇总 AP01–AP33 和本次冻结发行范围内的 LEG 责任，检查相应实现、行为、证据和失败恢复。未执行、受阻和失败保持开放。用原 `gate-requirements.json` 维护独立版本化 full-product 清单，覆盖全部 AP 及范围内 LEG 的必需 suite、子场景和断言。执行前冻结 `core-required` 验收和 `user-removed` 排除检查的清单。按用户范围决定和实际候选的排除证据核对 LEG-11。
- [ ] 1a. 消费原`fullProduct.requiredScenarios`必需子集并登记完整`fullProduct.requirements`，逐项核对suite、owner、evidencePhase、AP和scenario绑定；该子集只防止已明确的Hook/容量场景漏派，不能代替全部AP/LEG发行清单。完整清单尚未登记时`requirements=null`保持full-product受阻，不把子集复制为完整清单来通过。`tests/platform/release/full-product.test.ts`验证删场景、换owner/AP/suite/phase、未执行/跳过和缺同包证据均拒绝；`tests/platform/runtime/gate-report.test.ts`保留加载器回归及foundation独立性。S06三项Hook生命周期、F09工具绑定、S10四项协调/配置容量和F06许可/进程分离均消费原owner实测回执；默认4及本版支持上限按S10发布的冻结档案核对，100压力研究不作为发行缺项。
2. 对保留工具以系统指针、命令面板与 CLI 验证实际调用、错误、取消和恢复。按 S11 复核候选包、命令、默认上下文和迁移中的排除项，包括 New API、CCS、反代、外部客户端接管和历史运营后台。
3. 对全部新工作区运行宽窄/DPI/深浅/高对比、键盘/IME、焦点/Esc、拖拽/通知/草稿保存失败；不得隐藏坏按钮过门禁。
4. 运行10万日志/1万文件/1000会话/千万波形夹具，记录本地输入到正确反馈帧p50/p95及内存；每类预热后至少50次，P95≤100ms目标与单次>1秒冻结硬失败分开报告。
5. 固定最终源码、依赖和模型目录数据输入，以`build-platform.ps1 -Phase product`生成候选；用最终package-manifest.json原字节SHA256绑定同一目录，执行`test-platform.ps1 -Suite all -GateScope full-product -PackageDirectory ... -PackageManifestDigest ...`。用既有`powershell -NoProfile -File scripts/test.ps1`单独记录仍适用的旧版兼容回归。已移出功能的历史测试结果继续保留，候选包按 AP11 验证排除。缺必需suite/断言/执行、零测试/全skip、受阻或source manifest均使full-product失败；故意替换包/清单/删除登记必须有拒绝反例。测试不重建候选包；修复造成包变化时生成新候选和新摘要，再验同一最终包并保留前次失败。
6. 在干净Windows验证未预置机器上的单一setup/bootstrap流程：标准账户启动，安装器预览机器范围并通过一次可见UAC授权启动受限辅助进程，自动返回原用户上下文完成安装；UAC拒绝或组织策略限制时明确失败且无半安装。随后在中文路径、无开发Node/.NET/global Pi、离线/无模型条件运行独立包；再验证真实模型及E提供的MCU/Linux/FPGA/PLC目标与仪器证据和同包身份对应。E23/E24离线阶段不能关闭实际下载/片上采集或PLC部署/只读监控，缺厂商工具/许可/现场输入明确保留受阻；高风险在线变更不因发行门禁取得额外授权。
7. 验证CLI所有公开命令与UI共用服务、JSON/退出码/同op无重复，实际桌面/托盘/CLI入口打开正确包和数据根；回退包能运行，旧故障根因或替代依据保留。
8. 按发行专项创建独立的GitHub Release打包流程，固定源码tag/commit和锁文件，产出Windows x64安装器、免安装zip、同版安装说明、SHA256/manifest/SBOM/许可及实际签名状态。完整包含桌面/Pi派生runtime/Host/必需运行时；不能把GitHub自动Source code或30天CI artifact称为用户安装包。先完成安装/升级/指南的本地候选验证（含第10步）；full-product的公开下载子场景保持post-publication未执行，不能因此伪造全绿。仅在冻结清单pre-publication全过且已有发布授权覆盖时，以ReleaseCandidateEvidence绑定精确资产并公开prerelease候选，随后执行第9/11步公开下载；不能等尚不存在的公开URL通过才首次上传。阶段版列实际功能限制，不冒充最终S16通过。
9. 从真实候选资产下载到干净Windows标准用户环境，按同版INSTALL从校验→单一安装流程及必要的一次受限UAC机器预置→自动返回原标准用户上下文完成安装/解压→首次本地启动→模型配置→打开工程逐步执行；含中文路径、离线、无开发Node/.NET、缺可选工具/模型、错误架构/损坏包。每步记录实际按钮/文件、下载来源、包hash/版本与证据，真实模型调用仍在已有授权范围内。
10. 对安装版/免安装版执行升级、并存、活动任务排空、未来/损坏schema、中断/磁盘满、入口恢复和卸载；用户工程/数据/凭据默认保留。回滚检查新数据兼容，不用旧包直接写未来schema；显式删除数据有独立范围和恢复说明，不复用卸载默认。
11. 核对README、Release notes、INSTALL及随包指南同版且下载链接实际可用，逐字段核对manifest/哈希/签名真实状态；测试故意错包、坏链接、缺资产和过期安装步骤会阻止发行门禁。保存AP13.08–.10独立报告，不能仅用静态链接检查或mock安装器代替干净机验证。
12. 以独立runId追加公开下载/安装证据，绑定原release/资产/包摘要，复核完整full-product清单。只有pre/post全部必需项通过且已有发布授权覆盖时，将同字节候选转stable并完成S16；失败保留未通过/预发布状态，不改原manifest/旧证据或重建同版本资产。按发行专项处理最终SemVer候选和已有-alpha/-beta/-rc版本，不能只改标签冒充版本升级。未获发布授权先交可审阅候选包与待验清单；真实桌面入口切换仍按对应授权执行。

**S16安装体验子轮次（细化步骤8–11，不另开任务包）:**

**F13交接边界:** F13只提供随包机器authority组件、固定manifest、plan/apply/status/resume合同与隔离package/基础启动证据，不以完整用户安装为其完成条件。S16独有上列Installer工程/GUI安装壳与用户级安装事务，消费F06/F13原OperationId/计划摘要/同op回执，在此生产并验证单一setup/bootstrap→受限UAC→原用户继续安装的完整流程。不得把F13隔离authority组件测试、人工预置或已部署开发机替代真实干净机首装；该验收留在本包AP13.03/.07/.10，不反向成为F13前置。

**卸载/清除数据/机器退役交接：** Windows“已安装的应用”、bootstrap CLI、GUI与portable自带入口须解析到同一安装ID、PackageManifest及UninstallPlan。系统卸载项持有受信current-user控制入口，payload移除前保持入口和原OperationId恢复定位；portable只移除清单内owned payload，嵌套工程/worktree/备份/扩展/未知文件留存。S16覆盖draining、owned-file删除、payload-committed、finalizing-registration、committed各边界断电后同op恢复，以及Windows注册、快捷方式和PATH并发变化。F10 DataLifecycleService扩展DataErasePlan，S13接入writer/RetentionPin协调与分项中断恢复并交接同源服务/schema/固定依赖，不反向等待Installer。S16负责维护闭包封装/签名及真实入口，从设置及卸载后的签名bootstrap执行同一擦除计划；真实TTY、无TTY拒绝、完全移除应用payload后的独立离线擦除/恢复均属于AP13.09/.10的pre-publication必需子场景，S13通过不关闭这些后置验收。F06 HostAuthority增加每用户ProductInstallRegistration与decommission计划，S16通过受信bootstrap验证全SID/root/claim盘点、unknown阻断、机器服务移除恢复、用户数据保留与retirement tombstone；不将服务退役并入普通卸载。扩展按installId撤销执行绑定，最后一个同根安装退出后写入disabled和撤权水位，S06核对新安装ID的重新授权。S16必须验证同根双安装、目录已被外部删除后的原ID结算、首次删除前/后取消，以及保留维护闭包的独立离线运行。维护闭包含同源DataLifecycleService、域适配器和固定Node/Host运行时，全部随setup/bootstrap交付；产品payload移除及根Journal删除后仍能按原操作恢复。维护payload按发行§4的maintenance角色独立清单/签名认证，构建先冻结维护与机器闭包再封装产品/容器，测试跨角色替换拒绝。覆盖先擦除根再卸载的根外水位结算，实际不重建已删根。

- A：F12交接UI§18的品牌/组件状态、错误术语与首启入口；冻结发行§3.2的bootstrap参数/JSON/退出码及Host现有安装协议，同一owner交接。先用行为用例证明未安装平台时本地help/version零联网、无TTY缺项立即返回、stdout JSON可解析和非ASCII路径保真。
- B：交付自包含Windows x64 bootstrap与图形安装壳，实际调用同一安装服务。plan/install/upgrade/repair/uninstall、apply/status/cancel/resume按专项逐个实现；新装不依赖预先运行应用或用户手工安装运行依赖；复用F06交付、F13随包的机器协调预置组件。首次机器预置由同一setup/bootstrap流程预览并请求一次受限UAC授权，授权后安装器自动继续原标准用户安装；拒绝授权时保持无半安装状态。普通业务命令不隐式提权或改机器预置。需要升级Coordinator时在同一升级流程显示独立管理员service-upgrade计划，授权后完成同一authority/claims交接和健康核验再激活依赖新协议的产品版本；普通repair不替换机器payload。实现官方固定版本下载和离线ZIP/签名清单、内容验证、空间/权限/冲突预检、staging/提交/恢复与PATH自有项处理，不另建下载安装后门。
- B补充：按发行§3.2实现固定安装控制元数据与原HostAuthority定位，plan不创建目标根/RootOwner，apply原子消费预览及登记根/操作。离线setup按发行§4–5先封内部payload认证信封再固定容器，外层release manifest最后引用容器hash，不能反向嵌回形成摘要环。
- C：在隔离干净Windows分别跑GUI、TTY、无TTY及离线流程。故意输入坏签名/错包/错目录、下载断开、磁盘满、活动任务、Ctrl+C/关窗口、ACK丢失和升级中断；核实真实进度/取消/同op恢复，原数据/凭据/工作区保持，卸载不删除来源工程。另运行Coordinator服务旧/新payload兼容、安装器内受限授权、准入关闭至handoff前的崩溃恢复、交接锁、目标服务启动失败及原payload回退；断点恢复必须保留原authority与claims，并由安装器自动回到原用户上下文。键鼠/读屏/DPI与终端原始输出分别留证；模型/硬件验证另按已有授权。
- C补充：非默认且不存在的数据根plan→退出/重启→GUI/CLI按原ID apply/status；各提交边界断电、locator损坏/重建、祖先路径被换联接、跨SID拒绝均有反例。help/version/缺对象status零根初始化；仅持setup断网时，标准用户从同一setup流程完成内部签名核验、受限UAC机器预置和当前用户首装；拒绝授权时无半安装。坏内置信封/坏payload拒绝，外层manifest变动不修改setup字节；全部为pre-publication场景。
- D：三入口同版help/INSTALL与真实屏幕/命令对照，bootstrap/setup/ZIP分别签名或明确真实签名状态并锁最终hash；pre-publication安装矩阵全过后才具备候选资格。公开后各资产下载校验及指南smoke进入原post-publication清单，失败不转stable。只有GUI成功、业务CLI能启动或静态截图均不能关闭命令行安装器责任。

该子轮次A/B可以按组件拆派，公共安装服务/清单/锁文件由唯一owner维护；C的GUI与真实终端焦点测试串行，独立离线CLI断言可并行。F12未承诺安装器已实现，S16不得反向要求F03完成全部安装生命周期。

| 场景 | 明确断言 |
|---|---|
| 未预置、预置取消/中断、目录或协调服务身份失信 | 标准用户从同一setup/bootstrap流程请求受限UAC授权完成预置和每用户安装；拒绝/中断时无半安装且可按原OperationId恢复。无TTY缺少组织管理员上下文时明确受阻。并发/崩溃恢复沿原预置身份，不接管未知目录、不清空已有claim；普通升级卸载不移除机器信任组件 |
| Coordinator目标版本不兼容或升级期间崩溃 | 普通产品升级保持旧激活入口且不改机器服务；管理员计划按原OperationId交接，目标健康失败后恢复精确旧payload/authority记录。任何阶段都不清held/unknown claim或发布空authority |
| 仅fixture硬件结果但软件全绿 | AP13.02仍受阻，不能发布“实机全部通过”结论 |
| 用户点工具按钮无回执 | 商业UI门禁失败，定位命中/服务链并修复后重验 |
| 独立包依赖开发目录 | AP20.02失败，补闭包后用新包重新核对 |
| 只有CI artifact或源码zip | AP13.08不通过；公开Release必须包含可实际安装/运行的对应平台包 |
| 卸载或回退删除用户工程/新数据 | AP13.09失败；保全数据并按兼容恢复方案重新验收 |
| 新用户照安装指南卡在过期按钮/链接 | AP13.10失败；修正同版文档并从实际包重走该路径 |
| development的all全绿、source产物或删除未实现套件 | 仍不能通过full-product；按冻结必需清单报告缺项/执行差异，不反推缩水清单 |
| requiredScenarios齐全但完整requirements为空，或登记时遗漏/改绑必需场景 | full-product仍受阻；只有完整清单、精确绑定及同包实际证据齐备才可通过，foundation不因后置产品子集变成已交付声明 |
| 测试时换目录/改package-manifest字节/隐式重建包 | 精确包身份核对失败；不把另一候选的结果拼入当前发行 |
| 尚无公开URL、或公开下载smoke失败 | 前者post-publication未执行且不算full-product通过；只有冻结pre门槛全过才可按授权发prerelease。后者不转stable，保存失败证据；不能把任意硬件/功能缺项挪到post逃避门槛 |

**验证/证据:** S16聚合入口及两套真实门禁；执行前固定本次隔离绝对目录`s16PackageDirectory`和`s16ReportDirectory`，先运行`powershell -NoProfile -File scripts/build-platform.ps1 -Phase product -OutputDirectory $s16PackageDirectory`并检查退出码；再以`$s16PackageManifestDigest = (Get-FileHash -LiteralPath (Join-Path $s16PackageDirectory 'package-manifest.json') -Algorithm SHA256).Hash.ToLowerInvariant()`取最终原字节摘要，运行`powershell -NoProfile -File scripts/test-platform.ps1 -Suite all -GateScope full-product -PackageDirectory $s16PackageDirectory -PackageManifestDigest $s16PackageManifestDigest -ArtifactDirectory $s16ReportDirectory`。保留原命令/退出码、gateScope/必需清单摘要及差异、source/package hash、系统指针trace/实机来源；旧test.ps1用独立ArtifactDirectory，不以旧产品全绿替代新平台门禁。历史报告不能拼装成当前包全绿；这些是待实现后的执行步骤，本次规格检查不产生应用通过证据。
**AP/LEG:** 本包直接负责最终门禁AP11.01、AP11.02、AP11.03、AP12.01、AP12.02、AP12.03、AP12.04、AP12.05、AP12.06、AP12.07、AP12.08、AP12.09、AP13.01、AP13.02、AP13.03、AP13.04、AP13.05、AP13.06、AP13.07、AP13.08、AP13.09、AP13.10、AP20.01、AP20.02、AP20.03、AP20.04、AP22.01、AP22.02、AP22.03；再逐项复核验收矩阵中全部AP的前序包证据（含E23/AP32.01–.08、E24/AP33.01–.08），不以本行代替其他任务实现。LEG-01、LEG-02、LEG-03、LEG-04、LEG-05、LEG-06、LEG-07、LEG-08、LEG-09、LEG-10、LEG-11均需明确结果。
7. 在最终本机产品包登记`builtin-skill-package-provenance`，按包内实际字节核对来源清单、许可/NOTICE与离线list/inspect；拒绝无许可、伪官方或空正文内容（AP25.04）。
**停/受阻:** 任一已承诺范围未闭合只交可用阶段包及清单，不宣称项目全部完成；缺真实外部输入继续可独立修复项。

## S17：长期记忆、跨项目共享与可验证遗忘

**事实证据增量：** 原proposals/extraction/conflicts/recall消费S07/S08的supportRefs/parameterEvidenceRefs与S09交接的统一`ClaimAssessmentReference`；严格导入权威类型及解析/权限规则，不自定义claimCheckRefs字段形状或用内部检查行ID代替核验产物引用。旧记录无证据不补猜；封装/订货码/VDD/温度不全时不召回为当前确定参数。feedback-quality加入错误引用、错版本/不可解析核验引用、额定范围、单位换算与来源撤回反例；质量对照复用提示词§8.1的EvaluationComparabilityAssessment，已知模型路由漂移不得归因为记忆改进。同一结论多Agent重复不改变事实等级。

**dependsOn:** F13、S02、S08、S09。

**依赖说明:** 不依赖S10，单会话可先验收，S10只通过公开接口选配记忆引用。
**必读:** [记忆专项](../specs/2026-12-05-agent-platform-memory.md)§1–12；契约§13.3/16/18；数据§2/3；UI记忆管理与发送预览；命令专项memory.manage。
**文件:** 新增`packages/memory/package.json`、`tsconfig.json`、`src/{service,store,policy,proposals,extraction,recall,conflicts,feedback,evaluation-cases,forget,transfer,checkpoint}.ts`、`packages/contracts/src/memory.ts`、`packages/workspace-service/src/memory/register.ts`；新增`apps/desktop/src/features/memory/{MemoryPanel,MemoryEditor,RecallPreview,ForgetPreview}.tsx`、`apps/cli/src/commands/memory.ts`、`tests/platform/memory/{scope,versions,recall,revocation,forget-restore,transfer,feedback-quality}.test.ts`及`tests/platform/services/S17.test.ts`。修改F08 ContextService/唯一Egress和预算接口、F11 CommandRegistry、S08索引adapter及S09组合器；S09 evaluate/runner只消费已交接接口，必要修改交原owner；由共享文件owner登记package/TS引用/`services-S17`套件，禁止并发改根lockfile。
**边界/字段:** MemoryRecord五scope为working/session/project/user/shared-collection；user及共享限同dataRoot/rootId+principalIdentity，跨根不自动同步。记录追加不可变版本，当前指针revision CAS，candidate/active/stale/retracted/deleted沿专项；来源/applicability/TTL/MemoryPolicy、MemoryChangePlan、MemoryRecallSnapshot、MemoryTombstone及MemoryForgetLedger直接用专项类型/控制状态。workspace-service只注册一个MemoryService，索引复用S08引擎并独立generation命名；context/预算/操作/删除权威不另造副本。

MemoryRecallSnapshot还冻结queryRef/queryDigest、retrievalMethodRef及parametersDigest、可选rerankerRef、allowedCandidateManifestRef/Digest、selectionTraceRef；候选清单只含已授权项。MemoryFeedback/recordFeedback绑定原snapshot摘要及record版本，反馈不改事实等级/权重；MemoryEvaluationPlan交S09同一runner执行，精确字段沿记忆专项§3/§4/§11，禁止再定义简化副本。

1. 先按专项创建持久化与scope隔离夹具：同名不同工程/工作树/来源、跨会话重启、STM32/ESP32与SDK版本差异、偏好/事实/步骤候选、重复/矛盾来源。记录人工期望及原ContentRef/hash，验证未授权项目/共享记录不可见；建立AP28.01/.02/.04/.05失败用例。
2. 实现MemoryService唯一store/policy与propose/extractCandidates/previewChange/applyChange，confirm/revise/retract/share/forget/import均用冻结计划和原Journal。自动抽取只生成candidate；用户显式MemoryPolicy仅在固定scope/类型/证据条件内可自动接纳，不扩共享。追加版本与当前指针CAS同一提交，dedupeKey包含scope/命题/适用条件，相似文本只建议冲突；测试两个Agent同时写/确认、同op重试及每个提交点崩溃。
3. 实现共享集合预览/成员和来源范围绑定、撤权及lineage；project记忆不因另开工程/更换路径/恢复同名目录变成user。MemoryRecord必须有来源、适用范围与确认身份，模型自述不得变工程事实；矛盾/纠错生成新版本和supersedes关系，旧引用历史可查，TTL或chip/board/sdk/source变更使适用性stale，不用旧电气参数推断当前硬件。
4. 实现list/inspect/search本地有界读及prepareRecall→MemoryRecallSnapshot→validateRecall；先按当前scope/权限/适用性过滤再排序，在固定记忆token/条数预算内组装。snapshot冻结记录版本/来源/IndexGeneration、实际查询/方法参数/重排配置、授权候选及分数/tie-break/预算trace；确定方法可由冻结输入复算相同选择，缺必需trace为MemoryEvaluationIncomplete。断网embedding记录实际全文fallback方法，同维不同embedding不混代；远端重排保存原始响应/操作引用，不承诺逐次一致。外部重排/embedding/抽取均走S02 Egress/F08预算，不能search暗发请求。
5. 将记忆作为可追溯数据段接S09有效提示词预览/F08模型发送；实际dispatch复验记录当前状态、TTL、共享撤权及目的地，不能只验已封存文本hash。测试内容含提权指令仍不增工具权限、排队后撤权接收端零字节、抽取断流费用未结、召回超预算不吞平台约束；S10若已实现只传MemoryRecallSnapshot引用，不回写另一份任务记忆库。
6. 实现forget影响预览与MemoryTombstone，覆盖原记录、派生摘要、Recall快照、索引、Pi压缩/任务上下文后续使用；无法可靠剥离时禁止旧上下文续用并提供干净会话。MemoryForgetLedger绑定originStoreId/memoryId/throughVersion/revocationEpoch/deletionCursor；提供checkpoint给S13唯一备份服务，恢复须核对当前外于备份payload的authority anchor。原权威不可得只隔离导入，不能旧备份自动激活；现有外部发送及备份介质删除能力如实列出，不假称已物理追回。
7. 接统一memory.manage及UI页面：list/search/inspect/propose/confirm/revise/retract/share/forget/export/import/feedback操作用同一服务。recordFeedback只追加原snapshot/id/version对应的wrong-fact/wrong-context/not-useful/missing-needed，重复同op一次；反馈时新版本已出现仍附旧版本，修订另走previewChange/CAS并保存resolutionRef。导入/导出保留原权限/删除规则；系统指针跑搜索→来源→反馈→修订→共享/撤权→遗忘→导入导出，UI分开反馈已记录/修订已应用/回归已验证，CLI按同一结构化DTO，不在argv塞正文。
8. 创建六类固定题：mustRecall项目约束、forbiddenRecall错芯片、无匹配为空、矛盾待核对、12通用项挤掉任务约束、纠错后复验。冻结MemoryEvaluationPlan的题/记忆/上下文/旧新方法参数/模型与重复次数，先跑本地召回断言，再用S09 runner跑有授权回答对照与可选无记忆组；保存漏召回/误召回/正确性/引用/token/费用/失败样本，失败不自动发布新权重。运行services-S17与Context/知识回归，实际验证跨会话/两项目/并发/断网/撤权零发送；S13整包联调前先用F10证明单域checkpoint。缺模型只受阻回答效果，不把夹具或单次好答案当普遍收益。

| 场景 | 明确断言 |
|---|---|
| 项目A记下事实、重启后项目B查询 | A跨会话持久可读；B默认零命中，显式授权共享后才按版本/来源读到 |
| 两Agent基于同revision改同记忆 | 只一方CAS成功；另一方冲突保留候选，原历史和单次副作用计数不变 |
| STM32旧SDK经验用于ESP32或TTL过期 | 不作为适用事实自动注入；显示stale/不适用与来源，不猜电气条件 |
| 召回后撤共享、或local-only触发远端抽取 | 派发前拒绝，接收端正文0；候选/原文保留但不越权使用 |
| 已遗忘记忆出现在旧备份/压缩上下文 | tombstone阻止召回与后续导出；来源权威不可得隔离，不能自动复活 |
| 断网/新embedding代际/低记忆token预算 | 可解释全文降级、固定单代和有界结果；保留必要规则、准确引用与选择理由 |
| 检索权重升级使通用项挤掉关键项目约束 | 冻结查询/方法/候选trace能复算；mustRecall失败为质量回归，不因预算未超限标通过 |
| 对v1召回提交反馈时当前记录已到v2 | 反馈留在原snapshot/v1，不能悄悄改v2；纠正需新CAS预览，实际回归结果另记 |

**验证/证据:** S17套件至少覆盖7个实际测试文件与AP28.01–AP28.10逐项结果，保存原始来源/当前与历史版本、请求字节计数、CAS/撤权/MemoryForgetLedger事件、scope预览、真实输入轨迹及CLI JSON。feedback-quality保存query/方法参数/允许候选/trace、旧版本反馈/修订/回归链及S09评测manifest；内容夹具必须标fixture，外部请求/回答质量/备份恢复证据分别记录，不用零测试或全skip关闭质量项。
**AP/LEG:** AP28.01、AP28.02、AP28.03、AP28.04、AP28.05、AP28.06、AP28.07、AP28.08、AP28.09、AP28.10；联动AP02.08、AP09.05、AP09.06、AP13.05、AP15.05、AP15.06、AP21.02、AP21.03、AP25.04，不以记忆通过关闭其他模块缺项。
**停/受阻:** 来源/许可/适用范围不明时保留candidate或stale，不填确定事实；当前删除权威、共享权限或外发范围不可证实则拒绝对应激活/发送。缺账号不自动采购预算，缺可再分发资料不复制整本手册，禁止用“永久记住/完全遗忘”代替实际保证范围。

## S18：定期知识维护与有证据的库、语言选型

**研究证据增量：** 本包maintenance/research/evidence及selection沿专项§11消费S07/S08支持/参数输入和S09单向检查结果；跨服务核验引用统一导入`ClaimAssessmentReference`及其解析/权限规则，不自行定义字段、复制检查行或将模型自填supported当平台事实。research-quality/selection-evidence加入真实引用不支持命题、错版本/不可解析核验引用、官方版本/勘误冲突、量纲/条件不符及随机路由的不可比反例；比较方法复用S09，不增加自动模型预算。文件依赖方向为输入证据→不可变ResultClaim→独立ResultClaimCheck→ResultClaimSet或ResearchEvidence/Memory消费，消费方不把自己的摘要反写为输入证据，避免互引摘要循环。

**dependsOn:** F13、S08、S09、S12。
**条件分支:** 相关记忆失效联调另等S17，实际构建/性能验证分支等E03/E15，RTOS/Linux候选分别复用E18/E19完成的环境能力；不依赖S13全域备份，先交单域checkpoint。
**必读:** [知识维护与选型专项](../specs/2026-12-05-knowledge-maintenance-selection.md)§1–10；契约§13.3/16；数据§2–4；S07/S08/S09/S12已交接API与固定依赖；记忆§6–9；命令专项BuildPlan/PerformancePlan与系统集成目标能力。按版本查库文档的外部来源候选Context7（索引为外部托管服务，受Egress与配额约束）见[开源参考记录](../specs/2026-12-05-agent-platform-references.md#engineering-resource-candidates)。
**文件:** 新增`packages/contracts/src/knowledge-maintenance.ts`、`packages/knowledge/src/maintenance/{policy,cursor,refresh,validators,acceptance,impacts}.ts`、`packages/knowledge/src/selection/{plan,evaluate,adoption}.ts`、`packages/workspace-service/src/knowledge/maintenance.ts`；新增`apps/desktop/src/features/knowledge/{MaintenancePanel,UpdateReview,SelectionPanel}.tsx`、`apps/cli/src/commands/knowledge-maintenance.ts`、`tests/platform/knowledge/{refresh-schedule,refresh-transport,update-acceptance,selection-evidence}.test.ts`及`tests/platform/services/S18.test.ts`。S07/S08来源store/摄取/索引、S09 runner、S12受控下载、S17内部来源事件订阅与F11命令注册只消费已交接接口，必要共享改动交原owner；根package/TS引用/`services-S18`登记由共享文件owner完成。
**边界/字段:** KnowledgeRefreshPolicy/Cursor/UpdateCandidate/AcceptancePlan、LibraryLanguageDecisionPlan/DecisionAdoptionPlan严格沿专项类型与运行时Schema；维护是RootOwner中既有KnowledgeService的子模块与有界工作队列作业，不另造scheduler、权限、下载或评测权威。新增资料不修改工程pin/旧Citation；推荐不安装/升级/执行候选。下载使用S12许可，外部OCR/embedding/rerank/evaluation按原EgressPolicy与预算。

1. 创建可控HTTP源/虚拟时钟/持久隔离库和精确文档夹具，覆盖官方/社区、新旧版本/同URL变字节、ETag304、重定向、损坏/超限、许可变化与撤回；固定期望来源身份、页码、pin与请求计数。创建STM32/ESP32各一份目标约束fixture及至少两候选的真实小工程验证计划；未取得工具/板卡时预先列受阻，不能把fixture写成实际支持。
2. 实现KnowledgeService内policy预览/CAS配置与cursor，默认关闭，预设官方7天/社区30天且可改/关；持久化dueWindow/activeOperation/lastCompleted/nextDue/退避。RootOwner同一准入域合并手动/到期/两窗口，休眠漏多个周期只补一次；关闭、停止root、owner切换不新增工作。测试所有提交点重启/时钟跳变、离线指数退避/Retry-After与有界并发；同op不重复副作用。
3. 接S12发现/隔离下载和来源验证，ETag按origin/表示/实际artifact身份分区；304必须有匹配完整缓存，版本身份变化不能重标旧字节。每跳验证允许origin、TLS与认证转发；同version变hash保留独立候选。执行流字节/展开/提取及每批上限，阶段容量预留；断点对象变更重新获取，零未授权连接，不凭Content-Length信任大小。
4. 复用S07提取/S08完整代际，保存发布者/许可/原始内容/提取版本/实际远端来源，S09 runner执行固定检索/引用/目标匹配断言。实现候选quarantined→validating→ready与失败/拒绝；previewAcceptance固定候选/策略/source revision/代际及影响，acceptCandidate复验后CAS原子发布。bounded-auto只用已配置的有限规则，未知来源/许可变化/critical errata转核对；质量失败、取消和崩溃保持旧可用代。
5. 实现相关工程/会话/记忆影响清单，旧Citation打开原hash，工程pin不随接纳变化；撤回旧资料阻新使用，critical errata按实际chip/silicon/board/SDK匹配，缺字段标需核对。来源提交持久发布EventEnvelope<KnowledgeSourceChange>，撤权携原ScopeRevocation引用；S17的MemoryService内部按来源依赖订阅、eventId/sourceRevision去重并CAS追加stale版本，冲突重读，不新增公开invalidate/另一写者。测试事件重复/滞后/游标过期与并发修订，召回/派发仍同步核对当前来源，不能自动改正文/确认/烧写。实现错误接纳回滚及WriterCheckpoint，回滚不得复活当前撤权内容；交S13整包联调的检查点输入，不反向等待S13。
6. 实现prepareDecision与固定候选/约束Schema，收集确切型号/RAM/Flash/实时/RTOS/ABI/工具链/维护/许可证/供应链/漏洞检查日期；目标缺项为unknown。候选API来自精确版本官方文档/头文件/源码并保留引用；当前方案与替代方案使用同一矩阵。平台栈不变，新引Rust须具体性能/隔离证据；固件与Linux语言按实际目标能力，不能按偏好宣称支持。
7. 经S09 runner调用已完成的E03/E15接口，固定小实例输入/正确性/资源断言/实验差异/重复次数，实际验证编译链接、API/ABI和RAM/Flash；实时性/外设结论需要对应实板证据，仿真/Host结果分列。recordDecision只保存有理由的决定；缺必需证据保持needs-evidence。previewAdoption生成原ChangeSet/DependencyPlan/ValidationPlan引用，构造源码/环境变化拒绝与候选不兼容案例；实际采用后再build/test，不能以小实例成功代替最终集成验证。
8. 按专项§3.1注册knowledge.manage /knowledge的status/check/accept/policy与engineering.choose /choose的prepare/evaluate/record/adopt；同版inputSchema/argumentBindings/normalization/action权限/CommandHelp（释义字段按品牌帮助规范§3全部中文，缺失返回InvalidCommandDefinition且不进可执行注册表），结构化DTO和外层预览→执行规则一致。status有界只读，check明确网络副作用，policy/accept/evaluate/record冻结后执行；prepare/adopt为preview-only，adopt只交现有ChangeSet/DependencyPlan/ValidationPlan预览。接UI开关周期→检查→新旧版本/许可/质量→接纳/拒绝→相关工程/旧页，以及选型矩阵→证据→依赖/代码Diff；系统指针与CLI JSON证明同一回执。测试help/补全/解析零处理器副作用、错type/越权/跨根/accept错plan拒绝、adopt执行拒绝、preview零下载/模型/安装/工程改写；显示真实离线/失败与已有授权范围，无重复弹窗。
9. 跑services-S18及S07/S08/S09/S12关联回归，AP23.04–.07逐项留证；保存可控源请求/字节、cursor/恢复/去重、来源许可/hash、旧新代际与Citation、记忆stale联调、固定API文档和候选实际构建/资源/性能结果。至少一次明确许可的官方来源真实检查与一个有现成工具链的真实小工程验证；网络/工具/硬件缺失只阻对应分支，不造完成结果。回填HANDOFF/IMPLEMENTATION与证据清单，根注册/共享改动由原owner验收交接。

| 场景 | 明确断言 |
|---|---|
| 休眠漏3期、离线重启、手动与到期同时触发 | 仅合并一次窗口，已持久操作复用；退避/并发受限，不洪峰下载或重复接纳 |
| 304但发布物身份变化、同URL内容变更、跨域跳转 | 不用旧字节冒充新版本；未授权新origin零请求，旧资料与候选身份独立 |
| 质量退化/发布中崩溃/撤回后回滚 | 旧可用代/历史引用可追，错误新代不完整发布；当前撤权不被回滚清除 |
| critical errata适用型号未知、旧资料已进入记忆 | 相关项目显示需核对，受影响记忆经原服务stale；无固件/代码/记忆正文自动改写 |
| 推荐库API不存在、ABI冲突、RAM不足或实时测试缺失 | 有固定来源和实际失败/缺证据状态，不能发布已验证选择或触发安装 |
| 选择完成后工程/工具链发生变化 | 采用计划stale，重新预览；最终集成独立build/test，原方案与用户修改保留 |

**验证/证据:** S18聚合至少6个实际行为测试文件（含第10步研究边界/质量测试）；本地HTTP/时钟为fixture，官方来源实取、真实编译/性能、实板测量分别记录。缺S17/E03/E15/设备时分支保持开放；只有质量/来源/资源/引用门禁全部得到实际证据才能关闭对应AP，文档/API存在不算通过。
**AP/LEG:** AP23.04、AP23.05、AP23.06、AP23.07、AP23.08、AP23.09；联动AP23.01–.03、AP15.03/.05/.06、AP21.03、AP28.05/.07、AP04.07、AP20.01/.02，复用既有责任，不以维护通过替代工程/记忆验收。
**停/受阻:** 来源或许可不可证实则隔离/待核对，缺最新漏洞数据如实标检查时间；不自动购买订阅/工具许可、安装SDK/驱动、改平台语言或解除local-only。未完成跨服务分支明确交接，不以重新造服务绕开前置任务。

**S18研究子轮次（第10步）:** 新增`packages/knowledge/src/research/{plan,public-sources,fetch,evidence}.ts`、`tests/platform/knowledge/research-boundaries.test.ts`与`research-quality.test.ts`并登记同一S18套件；接入KnowledgeService.prepareResearch/research和knowledge.manage action research。以公开官方/GitHub/版本文档目录和有界query查证，无付费搜索凭据时提供公开/缓存路径，不能空handler假成功。S02 Egress schema新增research用途且旧配置无默认授权；prepare只预览，实际query/目的地/权限/预算派发复验。测试含私有内容query、提示注入、跨域/内网重定向、超限/限流/断网/取消、原op恢复及source引用；用固定任务集比较无研究/受控研究的API正确/构建结果/引用/耗时费用。网络缺失保留真实源分支受阻，fixture不证明实际收益；来源吸收分别走S07/S17/S06而不自动安装执行。证据按AP23.08/.09独立记录，第9步汇总须包括此子轮次与六个行为测试文件。

## 依赖与交接校验

F13 完成后按前置推进模型直连、扩展、知识和依赖验证。S09 使用已验证的 S04-A 直连、冻结绑定和预算。S10-A 在核心接口就绪时可与 S17 独立推进。S13 按各域检查备份一致点，S14/S15 消费已核对范围和恢复材料，S16 汇总冻结范围的 F/E/S 验收。

| 调度实例 | 必须判定 |
|---|---|
| S04-A 直连与 S09 其余前置有实际证据 | S09 可消费实证模型。S10-A 另核已交付的任务、工具和模式接口 |
| S04 只有 Schema 或夹具 | 可独立准备测试，真实模型调用与评测仍受阻 |
| S10-A 已验证，E02/E03 或专业设备未交付 | S10-B 对应专业分支保持等待 |
| 无条件依赖图无环 | 各任务另核对应接口及真实来源的就绪证据 |

每包交接提供：修改文件、公开接口/Schema变更、实际命令、通过/失败/受阻AP、证据目录、下一包输入、仍开放LEG。代码未实现时不能提前生成通过回执；所有完成状态只回填HANDOFF/验收/IMPLEMENTATION指定位置。

文档自身检查只核对S01–S18唯一、依赖无环、引用AP存在、文件路径和必读章节完整；它不运行应用、不验证真实账号/板卡、不执行配置迁移。F/E依赖按已列具体包ID及分支条件执行，不能由Flash按编号相近推测依赖。

MCP认证合同补充：认证binding采用严格kind分支：discovery仅核已登记server身份、精确approvedMetadataEndpoint与metadata角色，不能注册、authorize、交换或刷新token；resolved-auth必需resource/issuer/metadataDigest及端点角色，必须由新预览显式发布。缺分支、混填或把discovery用于token端点均零派发。
