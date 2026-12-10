# Embit：模型配置、角色绑定与能力验证

日期：2026-12-05。按 2026-12-06 范围决定更新为Embit自身模型直连。S01/S02/S04 共用公共契约的 ModelRouter、ModelProvider、ModelBinding、ContextSnapshot、EgressDecision、F08 预算账本和 Host 凭据服务。

关联：[提示词](2026-12-05-chipdeck-prompt-system.md)、[命令](2026-12-05-commands-build-simulation-performance.md)、[数据生命周期](2026-12-05-agent-platform-data-lifecycle.md)、[任务执行](../plans/2026-12-05-flash-services-release.md)。验收新增AP09.07参数/继承、AP09.08真实探测、AP09.09角色/Flash/预算与冻结、AP09.10能力与来源证据、AP09.11有界重复探测、AP09.12证据过期/漂移与处置；原AP09.01–.06继续有效。

## 1. 官方接口依据与适配责任

2026-12-05通过Context7核对下列官方资料。文档会更新，实施须封存当时读取内容摘要、API/SDK/adapter版本和所选具体模型身份；当前文档片段不自动成为某代理端点的实测能力。未读取到的参数限制标unverified，不能补凭记忆的值。

| 官方来源与本轮读到的事实 | 产品约束 |
|---|---|
| [OpenAI Responses create](https://developers.openai.com/api/reference/resources/responses/methods/create)：Responses使用reasoning对象、max_output_tokens、tools等字段；官方[reasoning指南](https://developers.openai.com/api/docs/guides/reasoning)由API参考指向，reasoning值因模型而异。Context7命中的Evals/Realtime字段不能当Chat Completions字段证据 | openai-chat与openai-responses保持两个adapter/schema；Chat参数须实施时另核其实际endpoint文档，不复制Evals或Realtime默认值。只登记当前具体模型已核验映射 |
| [Anthropic Messages](https://platform.claude.com/docs/en/api/http/messages)：thinking的enabled预算计入max_tokens，所读enabled契约要求budget_tokens小于max_tokens；tool_choice内disable_parallel_tool_use有独立语义，adaptive/其他模式另有判别字段 | 不把thinkingBudget、reasoningEffort、maxOutputTokens简单一一替换；按具体模式/模型检查交叉约束。采样与thinking/tool_choice组合未获可靠证据前不能宣称支持 |
| [Gemini thinking](https://ai.google.dev/gemini-api/docs/generate-content/thinking)：2.5系列用thinkingBudget；后续相应模型用thinkingLevel，各型号可选值、默认和能否关闭思考不同；两种字段不能混用 | “Flash”只作用户预设名称，不能推导一个永久模型ID或统一思考范围；不能把minimal等同严格关闭思考。generationConfig字段仍按实际版本schema适配 |

Context7 中的参考为 `/websites/developers_openai_api_reference`、`/websites/platform_claude_en_api`、`/websites/ai_google_dev_gemini-api`。终态补核的参考见 §10.4.1。兼容服务的容量、工具、视觉和计费按具体 API 地址、凭据和模型实测。

## 2. 配置身份与参数Schema

下列为产品新增/细化类型，放入S01既有`packages/contracts/src/models.ts`；ImmutableReference、ContentRef、CredentialRef、ModelBinding沿原定义，不复制。传输双方以同版runtime schema验证，未知必需字段/协议拒绝；UI不能直接把任意JSON透传给SDK。

```typescript
type ModelProtocol = "openai-chat" | "openai-responses" | "anthropic-messages" | "gemini-generate";
type Setting<T> = { mode: "inherit" } | { mode: "omit" } | { mode: "explicit"; value: T };
type ModelRole = "main" | "worker" | "reviewer" | "retriever" | "embedding";
interface ProviderConfiguration {
  id: string; revision: number; digest: string; displayName: string;
  source: "direct-api";
  protocol: ModelProtocol; endpointBase: string; apiVersion?: string;
  adapterRef: ImmutableReference; credentialRef?: CredentialRef;
  operationSchemas: Partial<Record<"chat" | "embedding" | "rerank" | "ocr", ImmutableReference>>;
  accountIdentityRef: ImmutableReference;
  sourceExecutionSubjectRef?: ImmutableReference;
  networkProfileRef: ImmutableReference; approvedHeaderProfileRef?: ImmutableReference;
}
interface ModelIdentity {
  alias: string; requestModelId: string; resolvedModelId?: string;
  version: { kind: "pinned" | "moving-alias" | "unknown"; value?: string };
  catalogSnapshotRef: ImmutableReference; capabilityRef: ImmutableReference;
  tokenizerRef: ImmutableReference; pricingRef?: ImmutableReference;
}
interface ModelParameterProfile {
  id: string; revision: number; digest: string;
  schemaRef: ImmutableReference;
  clientContextLimit: Setting<number>; maxOutputTokens: Setting<number>;
  reasoning: Setting<{ mode: string; level?: string; budgetTokens?: number }>;
  temperature: Setting<number>; topP: Setting<number>; stream: Setting<boolean>;
  toolChoice: Setting<{ mode: string; toolId?: string }>;
  parallelToolCalls: Setting<boolean>; inputModalities: Setting<string[]>;
  seed: Setting<number>; adapterOptions: Record<string, Setting<unknown>>;
}
interface ModelCapabilityRecord {
  id: string; digest: string; providerRef: ImmutableReference;
  testedExecutionSubjectRef?: ImmutableReference; // 实测证据必填；仅声明/未验证不伪造测试
  modelIdentity: Pick<ModelIdentity, "requestModelId" | "resolvedModelId" | "version" | "catalogSnapshotRef">;
  adapterRef: ImmutableReference;
  parameterSchemaRef: ImmutableReference;
  features: Record<string, { support: "supported" | "unsupported" | "unverified";
    declaredEvidenceRefs: ImmutableReference[]; measuredEvidenceRefs: ImmutableReference[];
    reportedEvidenceRefs: ImmutableReference[]; sourceEvidenceRef?: ImmutableReference;
    testedAt?: string; expiresAt?: string; testedLimitsRef?: ImmutableReference }>;
  contextWindow?: number; maxOutputTokens?: number;
  inputModalities: string[]; outputModalities: string[];
}
interface ModelConfigurationRevision {
  id: string; revision: number; digest: string;
  providerRef: ImmutableReference; model: ModelIdentity;
  parametersRef: ImmutableReference; reliabilityPolicyRef: ImmutableReference;
  executionSubjectRef?: ImmutableReference;
  status: "draft" | "published" | "retired";
  previousRef?: ImmutableReference; validationRef: ImmutableReference;
}
```

ModelBinding 引用配置 revision、实际 provider/account/model、能力和参数摘要。请求模型 ID 与响应声明分别记录。别名用于显示，模型映射变化生成新 revision。实际模型版本未知时标明 unknown。

`sourceExecutionSubjectRef` 引用 S01 配置服务生成的不可变 SourceExecutionSubject，固定稳定 provider/sourceId、协议与 adapter Schema、规范 endpoint、凭据 principal/tenant/bindingRevision/scope、网络与安全 header 引用。草稿可暂缺经验证的凭据身份。实际探测、发布和生成需要有可核验的执行来源，或由适配器明确声明无凭据接入。`executionSubjectRef` 将该来源、请求模型、参数省略或实际值、配置版本所绑定的模型映射、Schema 与 tokenizer 纳入同一执行投影。角色覆盖按实际生效值重新生成这份引用。

这两个subject按版本化规范化算法只对上述行为字段取摘要；不对完整ProviderConfiguration/ModelConfigurationRevision/Catalog记录取hash，不包含自身ref、publication/status、显示字段、外层revision、capabilityRef、validationRef或报告/证据引用。被引用subject/profile按实际内容摘要及Schema身份组合，服务生成的任意存储ID不改变相同执行投影；sourceId/principal等真实隔离身份仍保留，不能跨账号合并。catalog快照仅取本次所选模型映射/版本，不因别的目录项变化改变本模型subject。请求prompt/fixture/实际工具集合仍分别冻结在原ContextSnapshot/Probe输入中，报告记录实际测试范围；subject不代替请求摘要或授权。ModelCapabilityRecord.testedExecutionSubjectRef保存真实测试subject，providerRef保留当时版本作来源追踪；只有declared/unverified的条目可缺tested引用，不能因字段可选把没有实际subject的报告标为measured。不同参数范围的实测记录按其各自subject分别保存，不在一个字段里混指最近一次测量。无法确定实际来源的旧证据只作历史，不能补算成已验证新subject。

配置解析器从已冻结 provider 的 endpoint、凭据/account、network 和 adapter 得出实际直连来源。用户配置的外部兼容 API 按其可观察的地址和账号身份登记。不可见的底层模型、下游调度及费用分别显示 unknown。

validate、preview、publish 与 dispatch 使用同一解析器。模型引用、来源身份或实际连接配置矛盾时返回 `ModelSourceBindingMismatch`，保留草稿，发送数为零。

四种protocol标识生成协议，不证明同一endpoint有embedding/rerank/OCR路由；operationSchemas必须由adapter登记该操作实际endpoint/请求/输出schema及证据。embedding参数维度/截断/输入限制等沿S08所用adapter，不套chat采样字段；未实现对应操作时该角色不可绑定。没有list-models接口允许手工输入model ID创建有来源的本地catalog条目并标unverified，不能因为目录缺失伪造已探测支持。

每个参数schema条目至少包括name/type/允许值或范围、omit语义、providerDefault（known/unknown及来源）、wirePath、适用protocol/model/mode、requires/conflicts、secret禁止标记、说明/例子和证据引用。`adapterOptions`仅允许该schema已登记的键和值，不接headers、任意路径/URL、shell或密钥。reasoning.mode等字符串值由当前adapter判别schema限制，不能以string为由接受任意字段。

inherit从后述配置链解析；omit明确不发送该字段，不等于发送null、0或已知默认；explicit必须通过能力/范围/交叉校验。最终参数保存每项requested/effective/wire-value-or-omitted/origin/evidence。provider默认未知时显示“服务端决定，实际值未报告”，不能为了可重复性伪造一个默认。原wire请求摘要保留字段省略这一事实。

若协议要求某字段必填，omit或继承结束仍无值时返回ModelParameterRequired，不能暗填一个全局默认。inputModalities/tools只是请求能力与内容声明，不自动添图/启用Host工具；实际工具集合与schema来自ToolBroker/PromptSnapshot。用户配置低于安全的输出预留或无效有限值均拒绝；参数名称、范围、是否支持omit及交叉约束在固定adapter schema中交付并有正常/边界/错误fixture。

context窗口是能力限制，clientContextLimit只是更低的客户端约束，不能增加模型容量。输入、系统、tools、附件转换、输出/思考预留按当前tokenizer和adapter计量规则共同核对；无法准确计数用经过验证的保守上界并标记，不能把不同模型tokenizer估计复用。seed仅在已支持时发送，不能承诺确定性。stream=false不证明取消更可靠；parallelToolCalls只影响模型输出格式，Host依赖/资源/权限仍决定工具是否并发。

unsupported显式参数返回UnsupportedModelParameter；unverified请求的必需能力返回CapabilityUnverified并指向定向探测，不先发真实工程试错。只声明支持与实际探测支持分别显示；文本小样本不能证明最大上下文或视觉/工具。能力证据失效、模型/endpoint/adapter变化后旧实测不升级为新路由支持，必须重核。响应不满足声明能力保留原结果并降级健康状态，不静默删参数重发。

## 3. 角色策略、Flash预设与有效绑定

```typescript
interface RoleModelPolicy {
  id: string; revision: number; digest: string;
  scope: { rootId: string; projectId?: string; taskRunId?: string };
  bindings: Partial<Record<ModelRole, { configurationRef: ImmutableReference;
    parameterOverlayRef?: ImmutableReference; requiredCapabilities: string[] }>>;
  routingRules: ModelRoutingRule[]; // 有序规则，空数组表示不做自动路由
  upgrades: { fromRole: ModelRole; toConfigurationRef: ImmutableReference;
    trigger: "user-selection" | "retry-exhausted" | "capability-missing" | "evidence-failed";
    maxAdditionalCalls: number; budgetScopeRef: ImmutableReference;
    permissionScopeRef: ImmutableReference }[];
}
interface ModelRoutingRule {
  id: string; revision: number; order: number;
  workflow: "single" | "cascade" | "critique";
  trigger: "task-classification" | "required-capability" | "settled-failure-evidence";
  evidenceRequirementRef: ImmutableReference;
  roleRefs: ImmutableReference[]; // ModelRole bindings；不在规则内携带凭据或任意endpoint
  maxAdditionalCalls: number; budgetScopeRef: ImmutableReference;
}
interface ModelRoutingDecision {
  id: string; operationId: string; policyRef: ImmutableReference; policyDigest: string;
  matchedRuleRef?: ImmutableReference; workflow: "single" | "cascade" | "critique";
  reasonEvidenceRefs: ImmutableReference[]; candidateSelectionRefs: ImmutableReference[];
  skippedCandidateRefs: ImmutableReference[]; outcome: "selected" | "no-match" | "blocked";
}
interface EffectiveModelSelection {
  id: string; digest: string; role: ModelRole;
  contextRef: ImmutableReference; modelBindingRef: ImmutableReference;
  configurationRef: ImmutableReference; resolvedParametersRef: ImmutableReference;
  executionSubjectRef: ImmutableReference;
  inheritanceTrace: { field: string; sourceRef: ImmutableReference; result: string }[];
  capabilityRef: ImmutableReference; tokenizerRef: ImmutableReference;
  egressPreviewRef: ImmutableReference; budgetEstimateRef: ImmutableReference;
  scopeRevisionRefs: ImmutableReference[]; warnings: string[];
}
```

选择链固定为产品无凭据基础默认→工作区发布默认→工程设置→本任务选择→该上下文中的角色绑定/覆盖→本次用户显式选择。每层只覆盖自身声明字段；无角色条目继续继承，inherit继续上溯，omit在当前层终止字段继承。同层多个冲突来源拒绝；UI逐字段展示来源及最终wire效果。只有当前已授权的caller可设置覆盖；有效能力/来源/费用范围取当前授权交集，后层不能放大前层权限或预算硬上限。

PromptRole的plan/build/review/debug/integration描述工作方法；ModelRole描述模型职责，两者不等同。任务服务显式记录映射，例如build任务的worker模型、review任务的reviewer模型；提示词/网页/skill不得自行切到更强模型。retriever若只本地全文检索不需模型，模型rerank/研究须独立用途及预算；embedding必须是相应embedding能力，不能把chat ID凑用，切版本创建新的IndexGeneration而不混向量空间。

内置Flash预设只是一组可编辑RoleModelPolicy候选：用户选择一个实际可访问、已验证工具/流式能力的低延迟模型作worker，可为main/reviewer选择其他明确版本，retriever/embedding独立绑定。预设显示准确模型/版本/参数、上下文与费用证据；不默认账号、凭据、无限额度或承诺“Flash等于大模型”。没有合格模型时预设保持待配置，不自动购买/登录。

升级建议必须给出触发证据、旧/新身份、必要能力、token/费用估计、额外调用上限和将外发的来源范围。只有已有角色策略与当前账号/Egress/预算覆盖时才自动执行新操作；不足时返回具体选择预览，不拿用户一次同意任务当任意模型/账号授权。升级不能重放未知已发送请求；只在已确认结束的上一尝试之后以新OperationId/新上下文继续，保留两个尝试的关联及成本。角色升级不会增加Host工具权限。

### 3.1 基于证据的多模型策略与上下文稳定性

2026-12-09采纳[Copilot Fusion工程参考](../../research/agent-capability-evidence.md#7-copilot-fusion工程参考2026-12-09)。本节补充既有RoleModelPolicy、EffectiveModelSelection及S04的routing/health/usage，不新增网关、账号池或模型反代。当前状态为待实现/验收；先交付一个真实授权模型的工程闭环，再接只读独立审查、有界升级，最后按对照证据决定是否发布逐轮动态路由及力度预设。后两项是效果验证后的候选，不作为F06/F07或S04-A基础直连的新增前置。

- 默认保持主开发run的模型及会话上下文；reviewer/judge在独立只读run读取准确Diff、必要源码和原验证证据，返回有界反馈，由原开发run修订。审查正文按数据输入，不接管主会话、不覆盖系统提示词或历史工具配对。必要上下文不足时明确incomplete，不为节省token只给作者摘要。
- 选模发生在新请求prepare时，已经dispatch的绑定不可改。角色/工具Schema及稳定提示前缀尽量复用；缓存不能凌驾于来源撤权、模式、权限及新鲜度检查。主模型切换须有能力缺失、任务需求变化或失败证据，并计入历史重新输入、缓存失效及评审成本；无可靠缓存数据标unknown，不声称一定省钱。
- 质量升级沿原upgrades和§5：已确认结束的失败尝试之后，凭failureEvidence、允许候选、额外调用上限及当前Egress/预算，以新OperationId/新上下文续作并关联旧尝试。已发送未知、未配对工具、未决副作用先核对，不用级联重放；达到父预算或停止上限不能再以升级续跑。模型建议及评分本身不授予升级或写权限。
- 策略作为原角色配置的版本化规则保存，包含规则标识/顺序、触发证据要求、允许工作流与模型/参数引用、有限调用及修复上限；发布时校验引用、能力和有限阈值，未知规则拒绝。回滚生成新revision，仅影响重新prepare的请求，不能恢复已撤权限或改写历史。第一版使用明确规则表；学习型路由须另有同条件效果证据。
- ModelRoutingRule属于RoleModelPolicy同一revision，必须只引用已发布角色绑定及固定EvidenceRequirement；不允许自由文本谓词、模型自报分数门槛或任意endpoint。task-classification只决定资源/工作流建议，不能证明任务完成；required-capability须引用已验证能力要求；settled-failure-evidence须引用确定结束尝试的真实失败证据。Cascade judge只可据冻结规则决定是否建议升级，不能判定工程验收通过。
- 新增ModelRoutingDecision是原OperationJournal/TaskRun检查点的审计投影，不是第二账本。它绑定policy/rule版本、触发证据、实际候选及被跳过原因；执行模型请求仍各自使用原ModelBinding、OperationId与F08账本。只读解析可预览命中项；模型请求首次dispatch前提交决策记录及所需费用预留，同一operation恢复只读重放原决策，不重新路由或重复预留。policy/来源/权限变化使未派发decision失效并要求新prepare；已派发仍按旧冻结绑定收尾。
- 选择结果关联原Journal/Artifact，记录策略revision/digest、命中规则、主模型保持/切换原因、候选跳过及健康证据时间、实际EffectiveModelSelection、关联尝试、费用估计和原usage引用。日志仅存授权可见的标识/摘要，不抄入正文、凭据。派发前重核能力/可用性；健康回退仅限已证明未发送的请求，不绕过必需独立审查，不把缺审查模型算通过。

未来标准/高/最高力度仅为允许策略和有限资源上限的预设，与WorkMode、ExecutionPolicy正交；不保证更高档必然更优，不改变模型/账号可访问范围和设备权限。未验证预设不启用，用户显式锁定模型时不得暗换；若必需审查或升级无法满足则显示具体缺项。所有主模型、裁判、审查、修复与失败请求统一计入F08父预算，用量和缓存口径见[提示词§8.2](2026-12-05-chipdeck-prompt-system.md#82-多模型编排与缓存成本对照)。

## 4. 配置服务、发布与冻结请求

这些方法是现有ModelRouter配置子接口，Provider仍负责models/capabilities/stream/cancel/health/authStatus；所有写入沿CommandEnvelope和原Journal。配置仓库与RootOwner单写者/CAS复用F10，普通设置对象不持有执行批准。

```typescript
interface ModelConfigurationService { // ModelRouter的内部子接口，不独立部署
  list(cursor?: string, limit?: number): Promise<ModelConfigurationPage>;
  inspect(ref: ImmutableReference): Promise<ModelConfigurationRevision>;
  validate(request: ModelConfigurationDraftRequest): Promise<ModelConfigurationValidation>;
  previewChange(request: ModelConfigurationChangeRequest): Promise<ModelConfigurationChangePlan>;
  saveDraft(command: CommandEnvelope<{ planRef: ImmutableReference }>): Promise<OperationReceipt<ModelConfigurationRevision>>;
  publish(command: CommandEnvelope<{ planRef: ImmutableReference }>): Promise<OperationReceipt<ModelConfigurationRevision>>;
  disable(command: CommandEnvelope<{ planRef: ImmutableReference }>): Promise<OperationReceipt<SourceAdmissionState>>;
  rollback(command: CommandEnvelope<{ planRef: ImmutableReference }>): Promise<OperationReceipt<ModelConfigurationRevision>>;
  bindRole(command: CommandEnvelope<{ planRef: ImmutableReference }>): Promise<OperationReceipt<RoleModelPolicy>>;
  resolveEffective(request: ModelSelectionRequest): Promise<EffectiveModelSelection>;
  previewTest(request: ModelProbeRequest): Promise<ModelProbePlan>;
  test(command: CommandEnvelope<{ planRef: ImmutableReference }>): Promise<OperationReceipt<ModelProbeReport>>;
}
```

最小DTO：DraftRequest含configurationId?、expectedRevision及provider/model/parameters/reliability，各配置块互斥为typed候选DTO（排除服务生成字段）或已存在ImmutableReference；创建无configurationId且expectedRevision=0，修改须已有id/当前revision，新对象id/revision/digest由服务分配。

ModelConfigurationChangeRequest与ModelConfigurationChangePlan均按action严格判别。配置类save-draft/publish/rollback/bind-role分支保留expectedRevision，分别校验目标模型配置或角色策略的当前revision；save-draft携DraftRequest（内外expectedRevision一致），publish携draftRef/probeReportRefs，rollback携rollbackTargetRef，bind-role携RoleModelPolicy候选。来源生命周期分支的请求固定为`{action:"disable",sourceId,expectedLifecycleRevision}`，root沿原授权上下文冻结；不接受configurationRef、configurationId或expectedRevision，不能以某一个配置revision把共享来源停用缩成局部动作。未知字段、其他分支字段混填均拒绝。

ChangePlan共同冻结id/digest/action、before/after、影响的新请求范围、冲突及来源/权限要求；配置类分支冻结目标expectedRevision，publish另冻结当前来源生命周期（不存在为0），两种revision分别核对，不能互代。disable分支冻结sourceId/expectedLifecycleRevision、原来源subject（含缺失事实）、SourceAdmissionState的before/after及全部受影响配置版本/角色策略引用集合和权限范围，不夹带配置类变更字段。集合由服务完整解析并封存，不由客户端缩减；状态、集合或其版本变化须重新预览。bindRole应用同plan而不启动模型；list页limit默认50、范围1..200。ModelSelectionRequest固定root/project?/taskRun?/session?/role上下文引用与revision及显式configurationRef?/parameterOverlayRef?，缺所需上下文拒绝、不猜最近会话；调用者身份从连接取得。Validation包含valid/issues[{code,path,message,evidenceRefs}]/capabilityStatus/resolvedPreviewRef?；Page含items/cursor/snapshotRevision，不能泄漏无权配置名称。

发布要求结构/schema和必需能力证据完整；可将未测试草稿保存为草稿，不能标健康。publish不发送探测；真实探测是独立操作。回滚创建新配置revision指向先前参数内容，保留历史，不撤销当前凭据撤权/来源禁用/模型下架，也不强改在途请求。任一字段重写或角色绑定变化均CAS，失败保留草稿和具体冲突。

纯draft→published、显示名修改或追加验证报告不改变执行subject；报告始终保留测试时的配置/provider/binding版本，发布校验按subject和原测试范围/有效期核对，不强制为了publication而换掉所有下游ref。B@1草稿通过C@1探测，B@2仅发布同一source subject后，C@1可沿原B@1引用完成模型发布/新请求，条件是当前source准入为published且匹配同subject；无需另发收费probe。source当前状态由原配置owner的SourceAdmissionState决定，旧binding里的publication只描述历史；disabled/draft的当前fence对所有旧引用的普通新请求生效，受控探测仅按§7例外准入。

行为变更必须生成新subject并重新评估原证据的实际覆盖条件，评估结果写入新validation而不篡改原报告；不能把旧testedExecutionSubjectRef替换成新值或仅因模型同名继承通过。只有已有明确测试范围/版本规则能证明所需能力覆盖新输入时才可引用相应证据，否则保持待验证。主体的endpoint/account/执行类型/adapter/工具边界变化不得仅以参数范围覆盖规则略过来源验证。发布只授予计划中冻结且当前获准的范围，不能因subject相同自动启用其他client/工程，当前撤权/Egress/预算仍独立检查。

草稿可保留未验证模型/参数的诊断，但不能保存非法结构、秘密正文或冒充有效引用；尚无tokenizer/能力证据时生成明确unverified占位记录而非伪造容量。发布/执行分别要求所需字段可验证。探测可针对完整可发送的草稿运行，以解决“必须先发布才能验证”的循环；只豁免待验证的单项能力，绝不豁免账号/Egress/预算/已知不支持参数。

发送前SessionService/ContextService将EffectiveModelSelection封存进原ModelBinding/ContextSnapshot，冻结provider/account/endpoint/protocol/model/adapter、解析参数、tokenizer、prompt/工具schema与来源、pricing/预算和授权绑定。模型切换/发布/回滚只影响明确选择后的新请求；在途工具回合沿原绑定，不能用UI当前值重新解释旧流。需要切换会话时预览工具/多模态/历史兼容和新Egress，必要时创建干净分支。响应记录实际model ID/用量，不凭显示别名补版本。

SourceAdmissionState沿用原配置owner在既有存储中按root/sourceId维护的当前准入投影`{sourceId,lifecycleRevision,publication,admittedExecutionSubjectRef?}`；publication为draft/published/disabled，published要求来源subject存在。这不是新状态系统，也不把ModelConfigurationRevision.status增加为disabled。模型publish以稳定provider/sourceId建立或更新该投影，ChangePlan冻结当前生命周期、来源subject、before/after和全部受影响配置/角色引用及权限范围，同一原owner CAS提交模型发布与当前准入；来源或受影响集合变化需重新预览。

disable只接受原ModelConfigurationChangePlan的disable分支，经原CommandEnvelope/Journal、RootOwner单写者和expectedLifecycleRevision CAS，将既有source的publication写为disabled并推进lifecycleRevision，保留原subject、凭据、配置/角色引用及历史回执，不删除来源、不取消或假称撤销在途副作用。调用者无权停用整个共享source（含全部受影响权限范围）则PermissionDenied，不能裁剪集合后执行或泄漏无权引用。最终准入重核当前授权、生命周期/subject及受影响集合；任何漂移为PreviewStale并重新预览。该提交与所有新dispatch的最终准入在原授权协调域排序：停用先提交则该source全部旧引用均不能再派发普通新请求；已先派发者保留原绑定、结果/未知状态和预算，只沿原OperationId查询、对账及必要停止。dispatch记录实际sourceId、执行subject和当前lifecycleRevision。相同OperationId重入经原请求摘要/读取权核对后只返回原操作回执，不再次停用、推进revision或消费批准，异摘要按OperationConflict拒绝。

已停用来源仅能由现有publish预览显式列出重新启用、来源subject/生命周期before/after和完整影响范围，且证据、身份及当前授权满足后恢复普通新请求；subject相同仍需检查当前撤权与证据有效期。saveDraft、rollback、bindRole和probe均保留当前来源准入，不能偷偷启用；publish本身不运行probe。重新发布所需的获授权受控探测按§7进行，不需临时改为published。S04-A验证停用/派发排序、全部旧引用受阻、同subject证据继续使用、受控复验后显式发布及原操作只读重放。

S01/S04向F11同一Registry贡献`model.manage`及`/models`，避免与`/model`的session.select-model重名，effect=action-dependent。业务action为list/inspect/validate/effective/draft/test/publish/disable/rollback/bind-role；list仅cursor/limit（默认50，上限200），inspect仅id/revision（缺revision只读当前发布版）；其余按下表typed输入。查询是query、配置写（含disable）为configuration、test的允许边界为process/workspace-write，网络/模型仍独立授权。尚未注册动作不靠shell兜底。

| action | requestType与调用路径 |
|---|---|
| validate | ModelConfigurationDraftRequest→validate，本地只读，不要求preview，不保存配置/发请求 |
| effective | ModelSelectionRequest→resolveEffective，本地只读，输出实际继承/能力/预算预览，不预留费用 |
| draft/publish/rollback/bind-role | ModelConfigurationChangeRequest（action必须对应save-draft/publish/rollback/bind-role）→previewChange→ModelConfigurationChangePlan→外层CommandPreview；执行只preview-id/digest，分别调用saveDraft/publish/rollback/bindRole |
| disable | ModelConfigurationChangeRequest（action=disable，sourceId/expectedLifecycleRevision）→previewChange→ModelConfigurationChangePlan的disable分支→外层CommandPreview；执行只preview-id/digest，调用disable，返回`OperationReceipt<SourceAdmissionState>` |
| test | ModelProbeRequest→previewTest→ModelProbePlan→外层CommandPreview；执行只preview-id/digest，调用test，实际网络/费用范围可见 |

上述输入文件仍用1MiB受控外壳{schemaVersion,requestType,request}；写动作input-file+preview，只有正确type/action的ModelConfigurationChangePlan或ModelProbePlan可用已有plan/digest+preview替代，二者互斥；不得拿publish计划保存draft或用其他action计划执行disable。domainPlanRef由S01/S04在原命令schema扩展这两个kind，无第二注册表；disable不使用历史只读的BridgeActionPlan。秘密不能通过JSON正文塞入凭据字段。现有session.select-model仍沿resolveEffective/冻结流程；新建草稿→分阶段test→publish→绑定角色的纯CLI与UI路径均须实际验收。

## 5. 重试、降级与可靠性

ReliabilityPolicy含revision、connectTimeoutMs、firstTokenTimeoutMs、idleTimeoutMs、totalTimeoutMs、maxPreDispatchAttempts、backoff{initialMs,maxMs,jitter,retryAfterCapMs}、circuit{windowMs,threshold,openMs,halfOpenMax}、并发/RPM/TPM/排队上限及route候选引用。数值有限且有schema上界；作用域明确provider/account/model，平台限流与供应商限额分开，不能替代F08预算或公共契约§2.1的subagent执行许可；默认4及可配置支持范围与模型/进程资源分别核对。

fallback 限于已证明没有发送请求正文的调用。新候选必须由当前项目或角色策略允许，并重核能力、上下文、Egress、凭据及预算，生成实际冻结绑定。界面和回执展示配置的优先模型与实际所选模型。

正文已提交、收到文本/工具ID、ACK丢失或发送结果未知后，超时/429/断流不自动切模型或账号重放；SDK默认重试必须禁用或由受控adapter限制到可证明未派发。元数据查询的有界重试与模型生成分开。断流请求保持原回执和未结用量，查询原操作；HTTP abort只是取消传输，实际provider取消能力/结果如实记录，不许直接宣称远端停止计费。

熔断只限制新准入。半开探测使用明确授权的探测计划。预算不足阻止新请求，原记录继续对账。未知价格以 token 和次数显示。缓存、思考 token 和服务端用量保留来源，单次请求由 F08 账本结算。

## 6. 凭据、网络与配置迁移

endpoint只接受adapter认可的规范化base URL/路径，拒绝userinfo、内嵌key/secret query及模型可填写的任意目标；保存endpoint不连接网络。TLS默认验证链和hostname；组织代理/私有CA通过显式NetworkProfile引用及受控信任库配置，不提供静默关闭证书验证兜底。代理认证、组织/project标识和自定义header区分秘密/普通元数据，秘密只存Host CredentialRef；Authorization不可从任意header覆盖。

NetworkProfile固定代理模式/目的地、DNS/重定向规则、信任库版本、连接限制和审计引用；不得假定全局环境HTTP_PROXY或任意PAC会被安全继承。loopback HTTP仅在明确本机受控来源允许，远程明文不默认接受；loopback转发到远端仍不满足local-only。local-only要求实际本地推理证据，所有模型/embedding/rerank/OCR/evaluation/research外发沿S02原policy逐目的地/用途核对。

同 principal 与 binding 的秘密轮换记录实际 usedSecretVersion。账号、组织、endpoint 或授权范围变更生成新绑定，旧未派发请求失效。导出包含可重绑定引用和脱敏说明。导入缺凭据报告 CredentialRebindRequired，保留现有凭据。

principal/tenant/bindingRevision/scope进入执行subject；secretVersion及秘密正文不进入。正常同身份轮换因此不要求重新验证全部模型能力，但仍核当前密钥可用性与来源实际返回，记录实际使用版本。认证换身份或扩大scope须新subject/计划，缩减或撤权立即在当前准入拒绝不再覆盖的请求；旧报告只证明其原身份/范围，不因仍能解密某个key变成新权限。

Embit工作区的模型设置沿 S14/S15 迁移，预览展示字段、账号引用、端点、别名、网络与参数冲突，现有凭据需按目标环境安全重绑。New API 和 CCS 数据属于排除范围，预览报告不导入原因及原值位置。

## 7. 探测阶段、证据与实际请求

ModelProbeRequest的完整typed DTO见§9.2，沿用configurationRef、stages[]、fixtureRefs、requiredAssertionsRef、maxCalls/maxTokens/maxBytes/deadlineMs、purpose和授权范围引用；ModelProbePlan冻结id/digest、真实endpoint/模型/参数、各stage的副作用/估计费用/输入内容、顺序及失败停止策略，并保存配置/binding原版本与实际executionSubjectRef。ModelProbeReport含planRef/实际绑定、testedExecutionSubjectRef、逐stage状态、开始结束时间、原OperationId/请求计数/取消事实、受控请求响应Artifact、能力支持/限制、token及费用known/unknown；不是一个覆盖所有能力的绿灯。报告不进入自身被测subject摘要。接入供应商、保存/打开设置页或获取目录不自动运行生成式探测。

| 阶段 | 实际行为与判据 |
|---|---|
| config-validate | 本地schema、参数/权限引用、继承和能力证据校验，网络0；不把格式合法显示为模型可用 |
| connect | 明确目标的DNS/TLS 及从配置到实际服务的连接验证；协议支持的非推理health/auth才发送，不能假定通用HEAD可证明认证；缺可用接口标not-applicable |
| list-models | 仅adapter实际支持时查询模型目录，记录分页/来源；ID出现在目录不证明工具、上下文或账号可调用 |
| stream | 用明确无秘密夹具做一次有限真实生成，核对SSE/事件/结束/用量；拒绝仅文本HTTP200冒充流完成 |
| tool | 发送声明的无副作用测试工具schema，完整解析tool ID/参数并在本地fixture返回结果，再核对续答；不调用真实终端/设备 |
| multimodal | 使用授权fixture图片/其他已声明模态，核对已预定可验证输出；文字猜测不能证明视觉识别，未测其他模态保持unverified |
| embedding/rerank | 仅相应operationSchema存在时用明确fixture核对输出维度/数值/排序等断言，记录模型/索引身份；不借chat调用验证，不把单样本称质量评测 |
| cancel | 对受限生成提出取消，核对传输/供应方状态和迟到事件；未证明服务端停止时保留unknown/未结费用 |
| structured-output/context-boundary | 按§9固定JSON约束或合成长度阶梯断言；仅证明测试范围，不自动探测极限或推断内部reasoning能力 |
| route-consistency | 按§9将所选能力fixture展开成预算内固定trial；返回差异/不足/未观察到差异及限制，不作为模型真伪鉴定 |

config-validate不需要真实模型授权；其余阶段的目标、fixture外发与潜在费用必须有当前用户既有或本次明确授权，命中同范围无需重复询问。测试按钮不默认顺次运行所有收费阶段。无账号时完整实现本地夹具并标fixture，真实探测保持not-run/blocked；HTTP401、429、超时、TLS失败与参数不支持分别定位，不能通过更换账号/关闭TLS偷偷通过。

SourceAdmissionState的draft/disabled门槛针对普通新请求，不要求先发布才能取得发布所需证据。停用后可显式沿原previewTest→ModelProbePlan→test进行获授权受控复验：plan冻结当前sourceId、实际来源subject及lifecycleRevision，按§9.2的evaluation及各阶段既有用途、精确目的地/fixture、调用/token/字节/时限和当前权限/Egress/预算准入；能力校验仍只豁免待测单项。生命周期或来源变化使未派发计划失效，需重新预览；不借旧探测批准跨过新fence。原探测/子trial OperationId与回执规则不变，已发/unknown不重放，probe不修改publication或授予生产调用权。探测权限被撤销、当前策略明确禁止该探测或身份/范围不足时仍拒绝，不能为复验先清除fence；纯本地config-validate仍无需可发送的subject或来源发布且零网络。复验报告按原实际subject/测试范围保存，publish再独立核对当前证据与授权，因此不形成“先启用才能probe、先probe才能启用”的循环。

测试标准工具只验证协议，不证明代码修改/硬件能力；窗口极限另有有界专门用例，不默认把用户资料填满大上下文。provider输出和工具参数含注入文本仍按数据处理，测试trace/错误不得显示key、代理密码、完整环境或私有附件。定价未知仍记录token/次数和unknown费用。

## 8. UI、错误矩阵与实例验收

模型页先显示来源/协议/endpoint、凭据引用状态、准确模型身份、当前生效范围和最少必需参数；高级区逐步展开thinking、采样、tools/vision、网络、重试/限流。每项帮助含含义/单位/当前模型支持/默认或省略/来源/副作用；不支持项显示原因，已填非法值保留并阻止发布，不能灰掉后偷偷丢弃。草稿、已发布、探测阶段、声明/实测与过期状态分别呈现。

角色矩阵显示main/worker/reviewer/retriever/embedding、继承来源和实际配置，任务详情可追溯本轮选择及升级原因、额外成本。会话模型选择预览旧/新绑定、历史兼容及仅后续新请求生效；流中显示实际冻结模型，不能跟着下拉框改标题伪装已切换。UI与CLI配置/test使用同一Schema/plan/回执。

| 输入/故障 | 错误与必须保持的结果 |
|---|---|
| 不支持seed/temperature或thinking交叉冲突 | UnsupportedModelParameter / ModelParameterConflict；发送0，保留字段和官方/实测依据，不自动删参数 |
| 显式能力仅有不匹配路由的旧证据 | CapabilityUnverified / ModelCapabilityStale；按具体能力重新预览探测，不把声明当实测 |
| route声称A而provider实际绑定B；API/runtime或credential/network映射不一致 | ModelSourceBindingMismatch；preview/publish/dispatch均拒绝，发送与启动0，不默选一侧 |
| mandatory输入＋输出预留超当前模型上下文 | ContextTooLarge；列计量方法与占用，不裁平台约束/当前任务 |
| 同名alias改到别账号/模型，旧预览执行 | PreviewStale / ModelIdentityChanged；原在途绑定保持，未派发拒绝 |
| Flash升级目的地/预算未覆盖 | PermissionDenied / BudgetExceeded；给具体升级预览，原合法本地工作仍可继续 |
| 密钥刷新/换principal或TLS/代理失败 | 当前刷新沿CredentialRef；换身份为CredentialRebindRequired，网络错误保留来源，不回退明文/其他账号 |
| 流中断后自动fallback/新ID重放 | ProviderInterrupted及原未知用量；接收计数1，不把超时当未发送 |
| 旧配置回滚含已撤销账号/权限 | PermissionDenied；只保留可读历史，不恢复执行权 |
| 两配置/多角色共享source，停用与旧引用dispatch竞争 | 按原协调域排序；停用后全部旧引用的普通新发送0，先派发结果仍归原ID，凭据/配置/回执保留且不假报取消 |
| disable预览后生命周期、subject或受影响引用集合/版本变化；仅有一个配置的管理权 | 前者PreviewStale需重预览，后者PermissionDenied；零状态写入，不能用该配置expectedRevision缩小停用范围 |
| disable混填expectedRevision/configurationRef，或错action/BridgeActionPlan；重复提交同一停用OperationId | 非法输入/计划拒绝；合法同ID只读原回执，lifecycleRevision不再推进，异摘要OperationConflict |
| disabled后证据已过期；保存草稿/回滚/绑定角色，再受控test→显式publish | 普通新请求始终受阻；合法新预览的限域probe可复验且来源仍disabled，只有证据/当前授权满足的显式publish才恢复；探测撤权则零发送，不以恢复需要绕过 |

新错误码在F04公共注册表登记后使用。正常例：工程继承已发布provider，worker以明确Flash版本覆盖参数，reviewer有独立绑定；本地validate通过，已授权tool探测得到具体证据，发布后新请求沿唯一预算发送。真实回执可查配置/参数/tokenizer/实际模型，编辑草稿不改变该请求。

反例包括把 thinkingBudget 转成另一协议的 reasoning 字符串、用公开目录推断图像能力、Flash 自动改用付费账号、取消后 SDK 重试、配置导入遗漏网络参数以及未授权 research 用途。

AP09.07：四protocol的schema/省略/默认/非法组合、能力声明与实测、继承/工作树上下文、两窗口CAS、导入冲突及高级UI帮助；原始接收夹具证明未支持参数零发送。AP09.08：每个阶段有fixture/真实状态、已授权实际stream/tool/取消、错误endpoint/TLS/401/429/多模态不支持与零偷偷fallback；未具备真实来源如实受阻。AP09.09：五角色/Flash配置、预算及Egress拒绝/允许升级、在途冻结/新请求生效、未知价格/不同tokenizer、未结费用/响应丢失恢复以及旧回滚不复权。上述source停用的严格分支/CAS/权限、受控复验与显式重新发布、全引用fence及同操作重放分别纳入这三个既有验收范围；AP09.12另验证GUI/CLI来源停用、并发派发、陈旧影响集合与原操作查询的完整路径。UI与纯CLI使用同一计划/回执验证，不新增AP。

实现文件：S01增加`model-router/src/config/{schema,store,parameters,capability-evidence,probes}.ts`、models契约和`tests/platform/model-router/{configuration,parameters,probes}.test.ts`；S02扩原credentials/egress与network profile adapter；S04增加`config/{resolve,roles,publish}.ts`并接原routing/usage/ledger。模型UI增加`ModelConfigEditor/RoleModelMatrix/EffectiveModelPreview/ModelProbePanel`，沿现有features/models目录。三包各登记测试入口和真实证据，不新增包或在settings组件内直接请求模型。

## 9. 能力识别、来源可信度与路由变化探测

### 9.1 三类证据与能得出的结论

模型页必须帮助用户判断“这条路由实际能做什么、证据来自哪里、近期是否有变化”。黑盒 API 探测不能保证鉴定底层权重、真实厂商型号或是否随机混用模型；不能给出“真模型认证”“识破掺假率”或没有校准依据的真实性百分比。向模型问名字、要求泄露系统提示词、知识截止日期、口癖或一题回答风格都不作为身份验证。测试不得读取用户私有提示词、历史会话、附件或隐藏配置来生成指纹题。

| 证据类别 | 可证明的范围 | 不能直接证明 |
|---|---|---|
| declared：官方版本文档、供应商目录/宣传、手工配置 | 某来源在某时间声明哪些模型/能力；原文/链接/版本可查 | 当前账号、代理 endpoint、具体请求实际使用这些能力或模型 |
| reported：响应model、header、路由标签、system fingerprint、usage、服务端缓存/区域/版本元数据 | 此次响应报告了这些值；记录来源节点与采集方法 | 字段可以被代理改写/伪造，TLS只核对连接的主机，不能因此认证底层模型；usage也可能只是上游自报 |
| observed：实际请求、事件、工具往返与受控夹具断言 | 固定 endpoint、模型、输入、参数和预算下的可观察行为 | 单次成功无法证明最大上下文、真实模型权重或服务未披露的下游行为 |

ModelIdentity的requestModelId、catalog alias、响应reportedModelId分栏；resolvedModelId只在已核对配置/受管路由能解析时填写，并附解析来源，仍不是权重鉴定结论。不可见下游保留unknown，不能把响应model原样复制后称“已解析真实模型”。每项capability的declared/reported/measured refs分别保存，support附测试范围/断言/限制/时间；显式协议不支持和可复现能力拒绝可标unsupported，超时/429/未测/统计不足保持unverified或测试inconclusive。

```typescript
interface ModelSourceEvidence {
  id: string; digest: string; configurationRef: ImmutableReference;
  executionSubjectRef?: ImmutableReference;
  modelBindingRef: ImmutableReference; capturedAt: string; expiresAt: string;
  requestedModelId: string; reportedModelId?: string;
  resolvedRouteRef?: ImmutableReference;
  endpointAssurance: "not-established" | "tls-host-verified" | "local-endpoint-verified";
  downstreamVisibility: "unknown" | "declared-only" | "managed-route-observed";
  declarationRefs: ImmutableReference[]; observationRefs: ImmutableReference[];
  serverMetadata: { name: string; value: string; origin: "response-body" | "response-header";
    confidence: "unverified-report" | "locally-corroborated" | "conflicting";
    corroborationRefs: ImmutableReference[] }[];
  limitations: string[];
}
```

serverMetadata仅采adapter允许、大小有界的非秘密键；不存整组headers、cookies、Authorization、环境或未脱敏错误页。locally-corroborated须引用独立受管路由记录，重复收到同一自报字段不算佐证；只能佐证可观察层的事实。没有返回字段记录缺失，不补值；对模型身份的未知不会因两个字段一致而消失。配置、证据、原始Artifact遵守同一根/账号可见性和保留/删除策略，不发往公共指纹服务。

### 9.2 `models --action test` 的受控输入

以下类型补全§4/§7的ModelProbeRequest，存S01既有models契约。字段采用严格runtime schema、未知键拒绝，`ModelProbePlan`仍是同一个领域计划；UI与CLI共享，不能让重复探测旁路CommandPreview或预算。`purpose`固定evaluation；connect/list等无生成阶段也记录其相应用途与目的地。真实执行从S02原外发接口和F08账本准入，无新增收费/凭据权威。

```typescript
type ModelProbeStage = "config-validate" | "connect" | "list-models" | "stream" | "tool"
  | "multimodal" | "embedding" | "rerank" | "cancel" | "structured-output"
  | "context-boundary" | "route-consistency";
interface ModelProbeRequest {
  configurationRef: ImmutableReference;
  stages: ModelProbeStage[]; fixtureRefs: ImmutableReference[];
  requiredAssertionsRef: ImmutableReference;
  maxCalls: number; maxMetadataRequests: number; maxTokens: number; maxBytes: number; deadlineMs: number;
  purpose: "evaluation"; authorizationScopeRefs: ImmutableReference[];
  failurePolicy: "stop-on-first-failure" | "collect-within-budget";
  consistency?: {
    repeatsPerFixture: number;
    schedule: { kind: "fixed" } | { kind: "seeded-shuffle"; seed: number };
    baselineReportRef?: ImmutableReference;
    controlConfigurationRef?: ImmutableReference;
    analysisSpecRef: ImmutableReference;
  };
}
interface ModelProbeTrial {
  id: string; stage: Exclude<ModelProbeStage, "route-consistency">; fixtureRef?: ImmutableReference;
  ordinal: number; repeatIndex: number; configurationRef: ImmutableReference;
  operationId: string; effectiveSelectionRef: ImmutableReference;
  executionSubjectRef?: ImmutableReference;
  requestManifestRef: ImmutableReference; sourceEvidenceRef?: ImmutableReference;
  startedAt?: string; finishedAt?: string;
  status: "not-run" | "running" | "passed" | "failed" | "inconclusive" | "cancelled" | "unknown";
  responseRef?: ContentRef; assertionResultRef?: ImmutableReference;
  dispatchCount: number; usageRef?: ImmutableReference; errorCode?: string;
}
interface RouteConsistencyAssessment {
  analysisSpecRef: ImmutableReference; trialRefs: ImmutableReference[];
  status: "insufficient-evidence" | "no-observed-difference" | "difference-observed";
  plannedTrials: number; completedTrials: number;
  failures: number; missing: number; cancelled: number; unknown: number;
  comparisonEligible: boolean; comparabilityIssues: string[];
  metricResultsRef?: ImmutableReference;
  possibleConfounders: string[]; limitations: string[];
  identityConclusion: "not-established-by-black-box-testing";
}
```

ModelSourceEvidence/ModelProbeTrial的executionSubjectRef在实际受控生成/探测发生时必填，并与effectiveSelection及原dispatch一致；未派发、仅本地结构验证或来源尚未认证的声明记录可缺，状态必须如实。不能通过填写subject把not-run变成实测，也不能回填当前配置代替当时实际输入。

stages去重且有序，非route-consistency时禁止consistency；包含它时consistency必填且repeatsPerFixture为2..10的整数，没有隐式重复默认。maxCalls为1..100的整数，工具往返、control配置和所有阶段的实际推理请求都算调用；maxMetadataRequests为0..50的整数，独立约束connect/list等元数据网络请求和其重定向/重试。maxTokens/maxBytes/deadlineMs为正有限整数并低于发布的本地策略上界/当前余额。plan列各fixture每回合输入/输出上限、累计最坏调用/token、响应保留上限、超时和费用known/unknown；不足以完成最低计划时预览报ProbeBudgetInsufficient，不能先开始再随机少做。100不是保证可用额度，当前授权与预算可更低；严格金额预算仍按§5，价格不明不宣称可保证。

fixture和断言必须来自已选无秘密测试包的不可变版本；推理阶段没有fixture或无法外发时拒绝，不从当前对话自动抽样。config-validate/connect/list-models无需推理fixture，以固定配置/协议断言检查，不能因此暗加生成任务。context-boundary使用固定合成输入、显式选择的长度阶梯和已知事实检索断言；只报告测过的大小/有效召回，不能仅凭HTTP接受推断最大上下文或质量。structured-output验证返回JSON/约束字段，provider声称的reasoning支持只核对参数接受/拒绝与可观察行为，不用可见思考文本证明内部推理预算。无对应adapter schema时明确unsupported，不自动换协议。

route-consistency复用所选能力fixture和冻结断言，不自造一份“猜厂商”题库；必须同时选择至少一个可重复的推理能力阶段（stream/tool/multimodal/embedding/rerank/structured-output/context-boundary），否则拒绝。它将这些阶段的每个fixture替换为固定重复次数，不额外再生成一个同名测试，也不重复config-validate/connect/list-models/cancel；trial的stage始终为实际能力阶段，推理trial的fixtureRef必填。S01预览将stages/fixture/重复/control全部展开为有序Trial清单，冻结每项新会话、模型/参数/tokenizer、工具/schema、提示词/附件摘要、连接profile、采集指标、日期时区、调度顺序及实际允许并发（首版固定串行）；不在途中重抽题、改断言或增加样本。controlConfigurationRef可选，只有用户已选择可调用的独立配置才使用，其endpoint/授权/费用单独可见；控制组本身不是自动认定的“真模型”。引用历史baseline须指向有完整冻结环境的原报告，不重复执行它；不满足可比条件时只并列观察。

每个trial的operationId由原Journal分配并在dispatch前持久化，父探测op记录固定子清单。重入读取原trial与回执，不重新生成ID；已发但结果unknown的trial不补跑，成本/调用预留保留。剩余未派发项仅在原冻结计划、当前授权和余额仍有效时继续；配置/fixture变化使其过期，需新预览。取消停止新trial并向在途调用提交取消，保留迟到回执和未知计费；失败不自动换账号/模型、关闭TLS或增加收费样本。`collect-within-budget`只允许继续计划中尚未执行的独立项，不意味重试失败项。

### 9.3 统计、漂移与处置

analysisSpec在预览时固定指标、正常区间/差异阈值、最少有效样本、错误/取消/缺失处理、配对规则、多指标比较处理、统计方法版本及其适用前提。报告保留所有计划项与实际n，失败/unknown不得从分母里消失；可以按冻结规则列成功样本的描述统计，但整个计划未完成须标incomplete，不能推为“通过路由稳定性”。样本不足、不独立、未配对或变量不可控时不给显著性结论；非平稳随机路由不能靠少数重复检出，重复10次仍可能漏掉稀有路由。

可比较工具schema遵从/有效JSON/固定事实正确率、输出模态、错误类型，以及输入token估计、上游reported usage、首token/总耗时等分项。时延、长度、风格、token计数不同只触发观察，不能单独判定掺假。即使temperature=0、seed相同也可能随机；负载、缓存命中、网络、限流、服务端模板、安全策略、量化、上游正常升级与不可见采样默认都是混淆因素。保存requested/effective/reported-or-unknown控制变量，不能把两份不同环境或旧baseline结果做同条件优劣结论。没有观察到差异只对这组输入/时间窗口成立。

UI 按声明、响应报告及实测显示证据，可展开样本数、日期、版本、夹具、限制和成本。端点身份与不可见下游单独显示。定期探测仅在用户配置了频率与费用上限后执行。

证据绑定原provider/配置版本、testedExecutionSubjectRef及实际account/endpoint/protocol/adapter/model映射/参数与测试范围；版本只用于来源追踪，纯发布/显示变更的适用性按§2/4执行subject核对。有效期是有限字段，由发布的证据策略指定。到期、官方映射变更、上游返回变化、观察能力失败或受管路由改变分别生成新的证据状态，旧报告不可覆盖。新的admission核对当前状态；必需能力过期返回ModelCapabilityStale，来源不可满足配置要求返回ModelSourceUnverified。可选能力仅提供重新预览建议，不能静默削参。告警默认不自动宣布供应商失信、删除配置或发送额外验证请求。

处置策略在配置revision中显式固定为仅提示、阻止新准入或按既有角色策略建议替代；自动阻止须有用户启用的规则与可复核原因，产生审计记录。切换来源/回滚新建revision，只影响重新prepare的新请求；已dispatch的请求继续归原冻结绑定、回执与预算，不因漂移重放、冒充新模型或撤销已有外部副作用。原操作查询/对账不受“阻止新准入”阻断；撤权/安全取消仍沿原公共契约独立执行。

| 验收情形 | 必须结果 |
|---|---|
| 假provider始终返回知名model/header，但工具/JSON能力不符合 | 保存reported原值和失败断言；身份仍unknown，不能将model字段提升为官方实测 |
| 同标签fixture按固定序列交替两种能力 | 重复计划可报告difference-observed并保留全部trial；不声称已鉴定两个底层模型或随机概率 |
| 输出随机但参数/上游默认未知、历史基线版本不一致 | 显示混淆/不可比/样本限制，不凭风格/时延判掺假；不新增隐式控制组费用 |
| 第3项超时且已dispatch、用户取消或预算耗尽 | 前两项与第3项unknown/取消保留，剩余not-run；恢复查询原ID，接收计数不因补跑增加 |
| 证据到期后有新请求与在途请求 | 新必需能力准入拒绝并可预览复验；原请求结果仍可查且不重放、不自动切换 |
| 探测包夹带私有会话/秘密header或要求读取系统提示词 | 预览/准入拒绝相应数据；只用明确选定无秘密fixture，不靠真实工程数据做身份试探 |

S01在既有capability-evidence/probes模块实现ModelSourceEvidence/Trial/Assessment及可控路由夹具；S02核对evaluation外发、元数据脱敏和控制组目的地；S04接当前证据准入、漂移处置、预算/回执和UI。对应AP09.10–.12，继续使用S01/S02/S04测试入口，不新建“模型鉴定”服务或新增任务包。

## 10. 直连协议与工具调用

HTTP 请求使用用户配置的模型端点与凭据。每个支持的协议、adapter 版本和实际能力有独立证据。模型配置、用量预算与工程数据外发沿原服务执行。
### 10.4 协议、流与工具的真实兼容

流式协议使用增量 UTF-8 和帧解析，验证跨字节字符、分裂 JSON、心跳、错误事件、EOF 缺终态及有界背压。

沿实际模型子 Operation 核对 tool ID、index、名称、参数与结果配对。缺 ID 仅在协议允许且能证明唯一映射时生成有标记的适配 ID。完整候选需通过 §10.4.1 的终态及 Schema 校验。重复、跨回合、取消后迟到片段和缺必需字段均有接收或执行计数断言。

reasoning 摘要、不透明签名及加密块按原协议保留。缺少图像、文件、结构化输出或必需字段能力时返回明确错误。远端媒体按 Egress、大小和内容类型限制封存实际字节。

用量保留 input/output/cache/reasoning 的 reported、estimated 或 missing 证据。普通 prompt 的每次生成沿[公共§10.1.1](2026-12-05-agent-platform-contracts.md#1011-一个prompt内的模型请求身份)生成稳定模型子 OperationId。父汇总从实际子账目计算。累计与增量按 adapter 归一，重复事件不得二次扣费。取消或断流后无法确认的用量保留待结算。

### 10.4.1 完整响应与工具准入

四类直连 ModelProvider adapter 和 F09 Pi 循环共用完整响应门槛。文字增量可作未完成回答显示，工具参数先进入有界候选缓冲。整条响应和所有声明工具满足下表的协议终态后，服务封存候选及终态证据，并经当前授权交 ToolBroker。局部参数结束或 JSON 可解析时仍等待完整响应。

下表分别依据官方[Chat streaming](https://developers.openai.com/api/reference/resources/chat/subresources/completions/streaming-events)与[create流示例](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create)、[Responses streaming](https://developers.openai.com/api/reference/resources/responses/streaming-events)及[返回item状态](https://developers.openai.com/api/reference/resources/responses/methods/retrieve)、Anthropic官方[Messages类型](https://github.com/anthropics/anthropic-sdk-typescript/blob/main/src/resources/messages/messages.ts)与[stream帮助](https://github.com/anthropics/anthropic-sdk-typescript/blob/main/helpers.md)、Google官方[GenerateContent Candidate/FinishReason](https://ai.google.dev/api/generate-content)。2026-12-05已只读核对这些字段；实施时固定实际API/SDK/adapter版本与参考摘要，不能把将来新枚举默认为当前成功。表内“允许”是Embit工具候选的必要条件，仍要执行当前授权、Schema、模式及取消fence检查。

| 原协议 | 可形成完整工具候选集合的终态 | 禁止据此执行及明确限制 |
|---|---|---|
| openai-chat，Chat Completions SSE | 固定所选choice的`finish_reason="tool_calls"`，全部tool_calls按index/id完整合并，随后收到`data: [DONE]`；ID/名称/参数符合已发工具Schema | `finish_reason=null`、`length`、`content_filter`、缺[DONE]、error或不完整调用不准入；`stop`只在无工具候选时结束普通文本，不能掩盖孤立工具。已弃用的`function_call`不在本adapter当前工具能力内，明确unsupported；不能静默改名。`include_usage`最后chunk可为choices=[]，它不清掉已完成工具集合，也不单独表示成功 |
| openai-responses，Responses HTTP SSE | `response.completed`且response.status为completed；以该终态response的完整output核对先前候选，所有function_call的call_id/name/arguments一致，item status如存在须为completed；所锁API Schema明确允许省略时可依据完整response.completed定界，记录缺失而不补写item status | `response.function_call_arguments.done`/`response.output_item.done`都不单独准入；response.failed/incomplete、错误、cancel、EOF缺completed及item为in_progress/incomplete不准入。终态必需状态缺失或流与终态output不一致报协议不兼容/错误，不能补猜。Realtime、WebSocket steering及后台续接是其他协议能力，未验证不沿此adapter默认启用 |
| anthropic-messages，Messages SSE | 全部content block结束，`message_delta.delta.stop_reason="tool_use"`，随后`message_stop`；完整tool_use块的id/name/input与已发Schema一致 | content_block_stop及SDK inputJson/contentBlock回调不准入；max_tokens、model_context_window_exceeded、refusal、error、abort或缺message_stop不准入。end_turn/stop_sequence只在无工具候选时结束普通文本；pause_turn需要未交付的单独续接语义，当前不自动续问/执行，明确unsupported。服务端工具块不冒充本地ToolBroker调用 |
| gemini-generate，GenerateContent/streamGenerateContent | 固定候选index，汇总该候选全部content.parts/functionCall，观察其`finishReason="STOP"`且流正常完整结束；functionCall名称/args/可用ID映射均合法，无prompt阻断及缺失必要签名/字段 | Gemini没有`finishReason="tool_calls"`，不能要求它。finishReason缺失/UNSPECIFIED、MAX_TOKENS、SAFETY、MALFORMED_FUNCTION_CALL、UNEXPECTED_TOOL_CALL及其他非STOP原因均不准入；OTHER/CONTINUATION等不能猜成功或自动增发请求。仅EOF无STOP不准入；仅STOP但随后流错误/调用不完整仍拒绝。Interactions/Live API及尚未登记的参数增量语义不属于本adapter，不能混用interaction.completed等事件 |

首版执行型请求固定单choice/candidate（Chat n=1、Gemini candidateCount=1或经核验的等价省略）；出现多候选响应或未声明的控制事件时拒绝工具准入，不合并多个备选答案的工具。支持多候选或新终态须由原owner升级adapter Schema/能力证据及测试，不宽松接收未知控制字段。上述表格不扩大服务端工具、异步函数或不透明reasoning能力；不能无损保留必要信息的来源为CapabilityUnsupported/协议诊断，原文本和原因仍可查。

**非流式响应：** 上表的SSE事件/结束标记只适用于stream请求。stream=false须已核对HTTP成功状态、完整且有界的单个JSON正文及固定最终响应Schema：Chat单choice finish_reason=tool_calls、Responses status=completed及完整output、Messages stop_reason=tool_use及完整content、Gemini单candidate finishReason=STOP及完整parts，才形成工具集合；普通文本沿同表无工具的正常终态。非流式不等待不存在的[DONE]/message_stop/response.completed事件，也不能把HTTP200或JSON可解析本身当成功。完整传输失败、尾部截断、额外JSON/非法状态或集合不完整均零新工具执行/输出。每个protocol同时有stream与nonstream正常工具、正文截断、异常finish状态用例，复用同一完成记录和当前执行者判定，不另建非流式工具入口。

原models契约登记有界的模型API响应完成记录：schemaVersion、模型请求operationId、原归属上下文、protocol/adapterRef、实际返回的sourceResponseId（可缺）、rawTerminalRef、responseArtifactRef、完整toolCandidateManifestRef（有工具时）和outcome=`complete-text|complete-tools|incomplete|failed|interrupted|cancelled|unsupported`。普通prompt的归属上下文必含parentPromptOperationId，独立probe/research/evaluation沿原已定义parent/trial身份且不要求聊天字段；由各严格Schema判别，不能无归属或伪造会话。该记录是原Journal结果中的证据投影，不是第二Operation终态/授权；rawTerminalRef保存实际事件/原因/完成状态及来源，不用统一字符串抹掉差别。模型API候选只有complete-tools可进入工具准入，complete-text必须无遗留工具候选；agent-runtime停驻不伪造此完成记录。候选最多64项，每项参数UTF-8最多64KiB，总参数最多256KiB，完成记录元数据最多64KiB；超限按原输出/协议错误处理，整个集合拒绝而不截掉坏项后执行剩余项。

模型API调用集合封存前有任何未完成工具、非法/歧义ID、Schema错误、异常终态或取消，**该响应零新工具派发**；不能让第一个完整工具先执行再等待第二个。调用集合封存不等于副作用事务：通过准入后仍逐工具创建原Operation，fence与实际dispatch在原协调域排序；取消先提交则所有尚未派发项拒绝，先派发项保留真实结果及停止/未知状态，不假称撤销。迟到done/model-terminal不能复活被取消候选，model-usage只能对账原模型请求。已经执行的前几轮工具不因后一轮失败而重放或改写。

完整响应生成与usage结清分开：Chat最后usage-only chunk可在finish_reason后到达，Anthropic message_delta的output_tokens是累计值（更新而非相加），其他协议按冻结映射取实际值；完整工具终态但usage缺失时工具仍按权限正常准入，账目保持未结并继续约束后续预算。非成功/不完整终态同样保留已知实际用量，不能把失败归零。异常生成不能靠usage完整改成complete-tools，usage迟到也不触发模型/工具续跑。

失败回答保留原始响应Artifact、完整/不完整候选及真实原因，UI显示中断/未执行；不伪造工具成功或替模型修JSON。Pi adapter在可执行工具入口之前完成该门槛，避免默认循环看到候选就调用工具或继续模型；异常片段不能当作完整assistant tool-call历史用于下一发送。恢复只重建已持久真实结果/完整配对，无法形成可发送历史时沿公共§16保留原会话证据并准备明确的新请求/分支，不删除旧失败证据或自动向模型补配对。

F09原runtime接收夹具先验证模型子操作/工具入口与取消门槛，S01在原`providers/{openai-chat,openai-responses,anthropic,gemini}.ts`及`tests/platform/model-router/protocols.test.ts`落实四协议映射和`docs/contracts/model-provider-v1.md`；S04原routing-budget验证逐子请求预留、重复/迟到usage与父汇总，S10只消费已完成接口，不反向成为F09普通循环前置。contracts/models与公共事件/Journal由原owner交接，Pi、model-router、Journal 共用已定义的权威接口。

最低正反例映射AP02.01/.03/.04/.08、AP09.02/.05/.08及AP16.02：四协议各有两个交错工具的正常完整终态，验证各执行一次且结果只回原ID；完整合法JSON后error/取消/EOF缺终态、第一工具完整第二工具截断、工具终态不允许或选择索引错均零新工具。专门覆盖Chat finish_reason后usage-only再[DONE]正常完成、Responses参数done后incomplete、Anthropic块stop后max_tokens、Gemini完整functionCall+STOP正常及MAX_TOKENS拒绝。再跑P下R1→工具→R2的两笔预留/两个Context、重复父查询零发送、R1迟到usage不串R2、R2额度不足零派发，以及终态与cancel竞争/检查点崩溃零重放；纯Schema、隔离HTTP夹具、真实Pi adapter与真实供应商结果分开记录。

### 10.4.2 运行时桥停驻调用准入

该分支于 2026-12-06 退出。历史设计保留于[模型桥记录](2026-12-05-agent-model-bridge.md)。

### 10.5 直连服务健康与用量

S04 按实际 provider、账号与模型记录健康、限流、Retry-After、撤销和不支持能力。仍生效的冷却在重启后保留。恢复验证请求沿 §5 的显式探测和预算执行。外部兼容服务只验证其可观察行为。

### 10.6 配置与实例验收

使用 S01/S02/S04 实际界面或 CLI 保存配置、选择模型、按授权测试、绑定项目与角色并查看请求回执。夹具覆盖协议和负例。真实模型证据单独记录。外部模型网关仅通过手工配置的兼容 API 调用。

### 10.7 MCP远程认证与工具目录版本

远程MCP认证由S05 ExtensionService发起，凭据生命周期和秘密保护复用S02 CredentialService；模型API CredentialRef不能复用作MCP令牌，MCP CredentialRef也不能充当模型Egress授权。只在S05已验证并登记的MCP协议/认证版本内执行流程。接入、OAuth登录与重新授权是配置操作，触发必须来自用户针对具体server的动作，不能由模型提示、连接错误响应或目录内容自动启动。调用S02 Egress前先将用户明确登记的MCP server origin和其标准授权发现关系冻结在预览；应用自身请求按§10.7.1核实际scheme/host/TLS。系统浏览器授权后的联邦/IdP流量不由Embit逐跳代理或判定，必须在确认页明确这一边界。

#### 10.7.1 用户授权的远程登录

认证网络请求使用公共§16/§23的`mcp-auth`，不借模型控制用途。S05经S02/F08唯一Egress权威提交`providerId=mcp:<serverId>`、真实endpointIdentity及认证binding，冻结server revision/origin、resource、authorization server/issuer、metadata digest和endpoint role。初次发现只访问用户已登记server的精确metadata端点；发现不同源授权服务器后须先预览批准其关系/目的地再发布完整binding，不能自动追随metadata/redirect。应用发出的metadata、registration、token exchange/refresh/revoke请求逐请求检查端点角色、原login计划及当前policy/epoch。用户批准并打开系统浏览器的authorize URL，是应用能执行Egress判定的最后一个边界：IdP/联邦登录后续浏览器流量由系统浏览器直接处理，Embit不代理、不逐跳检查，也不声称撤权可停止已经打开的浏览器请求。撤权/取消会使本地loginOperation/state/callback失效，未完成登录不再启动token exchange；已抵达浏览器的外部请求无法由应用撤回。`mcp-auth`不授权chat、MCP工具或资源正文。logout先本地关闭新准入，Egress拒绝远端revoke时显示远端未确认撤销。旧策略迁移不默认增加mcp-auth/binding，旧strict消费者经精确schema协商拒绝未知用途。

登录只建立服务器身份与CredentialRef，不授予业务协议流量。远程MCP目录/tools/list、工具、资源、prompt及原操作status/cancel另需公共§16/§23的`mcp-operation`，沿S02/F08同一Egress authority冻结serverId/revision/origin、endpointIdentity、operation kind、允许resource/tool definition摘要及字节上限；每次派发的EgressDecision记录实际contentManifestDigest、来源范围与permission epoch。该业务Egress许可与ToolBroker对精确工具/操作的grant取交集，缺任一即零派发。工具参数/资源引用的内容送模型仍另核chat或其他对应用途；操作不自动扩展到同server未列明的resource/tool。status/cancel只可引用原已派发OperationId，并同时通过该原操作的ToolBroker控制权与受保护recovery-custody，不得将此路径用于新业务调用。旧策略没有mcp-operation时默认拒绝远程业务流量。

对一个无有效凭据且明确选择的HTTP远程server，S05先只读解析已登记传输的服务origin、MCP resource和符合所支持协议版本的受信授权元数据。授权端点或resource指示缺失/格式错误、origin关系不符、scope和协议要求不一致、受支持协议无法确认时返回McpAuthenticationUnsupported或McpAuthorizationMetadataInvalid；若标准允许不请求scope，预览明确记录空scope，不能静默请求更宽scope。不从任意401正文、工具描述或模型输出拼接授权URL。发现文档、服务、资源与authorization server的允许关系必须属于S05经核验的标准映射，并形成不可变AuthenticationMetadataSnapshot。

previewMcpAuthentication冻结serverId/server revision、规范化origin/resource、metadata digest、authorization endpoint、client registration与redirect URI方案、请求scope、调用者SID、当前CredentialRef或expectedAbsent、网络/Egress上下文和过期时间。计划页明确连接服务器和授权服务器、读取的资源标识、申请的scope、返回Embit的令牌类型与数据用途。实际login只打开系统浏览器完成授权；应用不要求用户把password、authorization code或token粘贴进设置，也不把client secret交给public client。若协议/部署需要client registration，只接受S05按所核协议支持的固定client metadata和端点校验；服务提供的任意注册指令或动态回调地址不得直接执行。

每次交互生成单次`loginOperationId/state/nonce/PKCE verifier`并在本机受保护短期状态存储中绑定SID、server、resource、requested scope、redirect URI和expiry；verifier与state不可进入URL日志、Renderer持久存储、事件正文或诊断。回调只监听冻结计划中的精确localhost loopback地址/端口或该MCP版本已明确支持且本机可验证的回调方式。按state常量时间比较、single-use消费并核对回调来源/redirect/授权响应issuer与计划绑定。未知state、重复/过期响应、错误server/resource/issuer、跨SID调用或回调端口被其他进程占用均拒绝，credential记录与server启用状态不变。未注册为受支持回调方式的OS自定义URL scheme不得用作fallback。

授权成功后，authorization code仅由S05受控token交换器提交给冻结authorization server，交换响应中的token只写入S02受保护CredentialService。CredentialRef至少绑定`provider=mcp:<serverId>`、稳定principalIdentity、server resource、获准scope、bindingRevision与storeKind；secretVersion仅作为令牌轮换元数据。principalIdentity来源须是已验证的issuer subject/协议身份材料；若服务不提供可验证主体，用每次获准grant的本机不可变grant identity并明确显示账号身份未确认，不能从邮箱、工具server名称或模型输出推定账号。响应缺少所需身份/resource/scope或与计划不符时不绑定令牌，短期code/token缓冲清零并返回McpCredentialBindingMismatch。token请求一旦已dispatch而结果未知，不重发一次性code；原登录操作保留unknown，用户重新授权须建立新计划。正式CredentialRef及绑定持久提交后才可将server标为authenticated，仍须通过MCP能力协商和目录发现才能标ready。成功登录不是工具调用授权，所有工具仍需原grant/模式/ToolBroker准入。

登录期间取消、超时、窗口关闭、浏览器失败或用户拒绝只清除该loginOperationId的短期state/verifier/code并留下可查操作结果，不创建空CredentialRef、不清除之前仍有效的凭据。token refresh仅在当前principal/resource/scope/binding仍一致且当前授权有效时沿原CredentialRef执行；refresh失败、响应账号改变、scope新增/减少、resource或binding变化返回McpReauthenticationRequired或CredentialRebindRequired并暂停新派发。账号切换先显示旧/新principal与影响，要求独立预览确认；旧在途调用仍归原operation，撤销后不重放。用户发起logout/remove时先关闭该CredentialRef新操作准入，再按协议可用能力请求issuer token revocation；issuer撤销失败需报告“远端未确认撤销”，本地新派发仍立即拒绝，不能声称远端token已失效。尚未结算的原MCP操作仅保留可访问的操作状态，不因logout清除其journal/claim；如果协议状态查询必须使用原凭据，则把秘密留在受保护的原操作recovery-custody中，仅允许status/cancel到终态或既定保留期限，不能新发工具调用。secret正文、refresh token、授权码、PKCE材料、cookie或完整回调URL不得进入普通日志、ModelSourceEvidence或PromptSnapshot。

#### 10.7.2 MCP工具目录变更与冻结调用

S05成功连接后，对`serverId + negotiatedProtocol + normalized origin + negotiated capabilities`建立不可变McpToolCatalogSnapshot。快照按稳定工具名保存完整参数/输出Schema及摘要、描述来源、发现时间、server revision（协议可提供时）和单调递增的本地catalogRevision。服务支持`notifications/tools/list_changed`时，仅通知catalog stale，不将通知正文当可信Schema；随后由原server connection重新调用`tools/list`，验证完整分页、名称唯一性、大小限制、Schema完整性及协商协议。协议不支持通知时，在显式reconnect、用户重新发现或本地有限缓存失效后重新拉取；S05须定义并实测有限cache max-age，未过期快照代表“在该观察窗口内未收到变化”，不宣称服务器无通知时目录实时一致。dispatch前核对server connection epoch、catalogRevision未stale且快照仍在max-age内；目录stale或超龄时先refresh，失败则拒绝新的该server调用并返回ToolCatalogRefreshFailed，不得对每轮模型请求无界轮询。缓存只用于候选展示和准备预览，不能绕过dispatch时的本地代际/新鲜度核验。

ToolBroker注册项使用`serverId/toolName`命名空间，并绑定McpToolCatalogSnapshot及tool definition digest。ContextSnapshot/PromptSnapshot中的MCP工具manifest同时冻结`serverId/catalogRevision/definitionDigest`与实际暴露的工具集合。目录变更提交后，旧revision下尚未dispatch的approval/CommandPreview立即变为stale；待发送模型候选若依赖旧工具定义则拒绝派发，返回ToolDefinitionChanged并基于新catalog产生新ContextSnapshot与重新预览。禁止用新Schema重新解释旧参数、旧批准或旧tool call id，也不得仅因工具名相同沿用旧定义。

已经dispatch的调用沿原ToolBroker OperationId、tool-call/result配对、CredentialRef和冻结Schema收尾。目录变化不改写已发参数或原回执；如原连接仍可调用status/cancel，则只对原操作进行核对/取消。断线、删除工具或取消后结果未知均保留unknown与资源claim，恢复连接后先查原OperationId，不因catalog刷新再次执行。只有本次调用尚未dispatch且新目录明确含目标定义、当前权限和批准重新核对后才可创建新操作。重复/乱序通知按server session epoch与catalog revision幂等处理；旧epoch通知不能覆盖新快照。禁用server、撤销凭据或scope时立即关闭新准入并清除该server的目录缓存/renderer投影，保留受限可查历史与原操作状态。

错误分为`McpAuthenticationUnsupported`、`McpAuthorizationMetadataInvalid`、`McpLoginExpired`、`McpLoginCancelled`、`McpCredentialBindingMismatch`、`McpReauthenticationRequired`、`ToolCatalogRefreshFailed`、`ToolDefinitionChanged`和`McpServerToolUnavailable`。认证失败保留原credential绑定；目录刷新失败保留上一个历史快照供解释，但其server状态为stale/blocked，不能继续授权旧Schema的新调用。用户可显式选择支持旧版本的本地server配置继续仅查看历史结果，不能绕过变更和撤权检查。

| 场景 | 必须结果 |
|---|---|
| 仅允许mcp-auth；旧策略迁移没有两种MCP purpose/binding | 前者可完成明确授权的认证，但`tools/list`、工具/资源/prompt业务请求零派发；后者认证和业务用途均默认拒绝 |
| 仅允许mcp-operation、无CredentialRef；或已登录但无mcp-operation | 前者不交换/刷新token；后者不派发tools/list或业务请求，两用途不能互相推导 |
| ToolBroker grant缺mcp-operation，或有mcp-operation但无匹配工具grant | 两者均dispatch前拒绝且远程业务派发计数为0 |
| mcp-operation server/resource/tool digest不匹配、或content超限 | 网络前拒绝，不把新目录/其他resource自动纳入旧计划 |
| 系统浏览器已打开后撤权 | 使本地待登录state/callback失效并拒绝token exchange；记录外部浏览器流量不受应用代理控制，不声称零浏览器请求 |
| server A/resource A的metadata指向未批准授权server B | 不追随B、不交换/刷新token，当前epoch核验后请求计数为零，原凭据保持 |
| 应用HTTP派发前撤权 | 未派发请求计数为0；待登录state/callback失效且token exchange拒绝，旧有效凭据保留 |
| 两个server同时登录且互换回调，或旧回调重放 | state、SID、server、resource、nonce、redirect URI不全匹配时零CredentialRef写入；第二次消费拒绝 |
| 用户登录后取消、token exchange已派发后超时，或授权服务器返回其他账号/resource/scope | 不覆盖原有效凭据；未知exchange不重发code，返回具名错误并清短期授权材料，待用户新建预览 |
| refresh令牌轮换但principal/scope不变；之后用户切换账号 | 第一种仅更新原secretVersion并保binding；第二种撤销新派发旧批准且要求新的principal预览，不自动迁移任务。无法验证账号时使用新grant identity并标身份未确认 |
| MCP server发工具目录变更通知但连接未断 | 通知只使目录stale；完整重新发现并递增catalogRevision，旧未派发preview零派发 |
| 工具同名但参数Schema变更，或已删除 | digest/revision变化使旧批准和队列定义失效；旧参数不按新Schema发送，给出ToolDefinitionChanged/McpServerToolUnavailable |
| 已发送工具后目录通知/断线/取消竞态 | 只查询或取消原OperationId；unknown保留且重连执行数不增加 |
| server不支持目录通知且本地快照超过max-age | dispatch先显式refresh；刷新失败拒绝新调用，但不无限重连或自动调用旧缓存 |
| 目录分页缺项、重复名、超限、无效Schema或旧epoch通知 | 新快照不发布或旧通知被忽略，不能部分注册或退回可执行旧缓存 |

本节为模型/Pi上下文消费MCP认证与目录身份的合同，不取代S05对MCP transport、OAuth协议版本、CommandRegistry、事件回调/协商、server进程claim和页面行为的所有权，也不扩展直连模型协议、外部客户端接管或模型反代。S05按以下顺序接入既有组件：

1. 固定并记录被实现的MCP authorization discovery、HTTP transport、OAuth回调/refresh/revoke和tools/list_changed协议版本、SDK版本、支持/不支持的grant；建立受控授权server和工具目录测试server。
2. 在`packages/contracts/src/mcp.ts`登记严格schema的AuthenticationMetadataSnapshot/登录计划与OperationReceipt、McpToolCatalogSnapshot、tool definition摘要和状态错误；合并前由F04 contracts owner核对schema版本，不在Renderer保存秘密。
3. S05通过用户明确计划调用S02/F08 Egress的mcp-auth，先读取已批准server精确metadata端点，再预览不同源authorization server关系；发布server/resource/issuer/metadata/端点角色完整binding后才执行应用自身的其余认证HTTP请求。系统浏览器只打开用户批准的初始authorize URL；UI明确其后续IdP流量超出应用Egress控制。撤权/取消使待登录state/callback失效并阻止token exchange，不声称撤回浏览器已发流量。
4. 实现单OperationId的login state/nonce/PKCE和单次loopback callback lease，处理过期、取消、重放、错SID/server/resource/redirect及端口占用；callback受信后才将code交给S02 CredentialService-backed token exchange。
5. token交换成功后按principal/resource/scope绑定受保护CredentialRef并原子提交登录回执；失败保留原绑定，清除短期secret材料。沿同一凭据服务实现refresh、user logout/revoke、远端未确认撤销显示和principal变化重新预览。
6. 建立MCP工具完整分页列表并规范化Schema digest/local catalogRevision；订阅支持的目录变化通知，通知只置stale，再重新列表/校验后CAS发布完整新snapshot。reconnect/显式refresh复用同一更新路径。
7. 将catalogRevision/definitionDigest接入S05 ToolBroker preview/dispatch、F09 PromptSnapshot工具manifest及排队调用；未派发对象过期即拒绝/重预览，在途仅按原OperationId查询或取消，不用新Schema重释或重放。HTTP目录/工具/资源/prompt/status/cancel请求同时核对对应mcp-operation binding、当前EgressDecision和ToolBroker原批准/操作控制权；登录成功不自动授权目录或其他业务网络请求，目录发现也不授权后续工具、资源或prompt调用。
8. F11 UI/CLI消费相同login/refresh/remove/discover状态，展示server与authorization host、scope、有效principal、凭据状态、工具目录revision、stale原因和重试入口；token、code、PKCE、cookie始终隐藏。
9. 正反例至少覆盖双server同时登录/回调互换、重复或过期callback、取消和超时、令牌轮换/换账号、issuer撤销失败、错resource/scope、通知重复/乱序/旧epoch、列表分页缺项或非法Schema、同名参数变更/工具删除、在途结果unknown和重连不重复调用。fixture协议成功和真实第三方OAuth/服务登录分别报告。

F11命令和UI只消费同一plan与回执。缺受支持协议文档或真实可验证OAuth fixture时标具体分支blocked/unsupported，不伪造真实第三方登录通过。

认证binding采用严格kind分支：discovery仅核已登记server身份、精确approvedMetadataEndpoint与metadata角色，不能注册、authorize、交换或刷新token；resolved-auth必需resource/issuer/metadataDigest及端点角色，必须由新预览显式发布。缺分支、混填或把discovery用于token端点均零派发。
