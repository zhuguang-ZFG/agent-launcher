# 其他Agent模型来源、本地反代与外部客户端接入

状态：2026-12-06 用户移出。S03 的 API 反代、外部 Agent 运行时桥、模型监听和客户端配置接管均退出产品交付。下文记录此前设计，供追溯。当前能力及工作顺序参见[模型直连](2026-12-05-model-configuration.md)和[交接文档](../../AGENT-PLATFORM-HANDOFF.md)。

<details>
<summary>2026-12-05 历史方案</summary>


2026-12-05。状态：规格待实现。本文细化[模型配置§10](2026-12-05-model-configuration.md#10-自动发现其他agent来源与受控反代)，不表示已连接账号、启动桥或完成真实兼容测试。普通模型参数、能力证据、请求冻结、四协议响应终态和费用归一继续由该专项维护；权限、OperationJournal、Host和CLI沿公共契约。

## 1. 交付范围与责任

产品提供两条独立可用流程：将一个已授权来源接入ChipDeck；将一组已发布模型提供给一个指定外部客户端。来源可以是直接API、受管API桥或真实Agent运行时。同一个品牌的不同接入方式分别建adapter，不能把品牌名当协议或认证类型。

S01维护四个模型协议adapter与models契约；S02维护Host凭据和现有Egress；S03维护来源发现、认证接入、受管桥和runtime适配；S04维护原路由、公开模型映射和唯一预算接口；S11/S14/S15负责外部配置迁移。所有网关请求进入同一个ModelRouter及原Journal，不新建网关产品、账号库、任务服务或余额表。

首批范围为通用API与Codex、Claude、Gemini三类来源。逐来源完成发现→绑定→认证→目录→文本→工具→取消→失效恢复，分别记录API与runtime路径；一种来源失败只阻塞该来源。其他Magpie社区来源保留研究候选，未取得明确版本、接入条件及实测证据时不进入可发布目录。

| 来源分支 | 已核对依据与拟采用路径 | 必需交付/不自动推导的能力 |
|---|---|---|
| 通用API | S01四协议；用户指定endpoint及S02 CredentialRef；不需启动Agent | 同协议文本/工具/流是首批路径；跨协议、媒体、结构化输出按具体矩阵验证；API key不证明任何Agent订阅资格 |
| Codex API桥 | 固定[CLIProxyAPI参考](2026-12-05-agent-platform-references.md)及所选adapter的真实schema | 单独验证支持的账号类型、上游请求/重试/usage；不能由Codex已安装或app-server登录推导此API路径可用 |
| Codex runtime | 官方app-server文档的initialize、thread/start、turn/start、turn/interrupt及account接口作为发现依据 | 固定二进制/协议schema后验证thread/turn/工具双向接力、取消、隔离配置；只输出JSON的命令不替代双向工具协议 |
| Claude API桥 | 直接Messages API或固定桥实现，两者使用不同adapter身份 | API认证与订阅接入条件分别核验；不把Magpie的Claude持续进程机制称为纯HTTP API |
| Claude runtime | 官方Agent SDK会话/自定义MCP工具；Magpie固定源码中的CLI停驻机制仅作参考 | 验证移除内建工具、只注册受控MCP、实际结果回送与resume限制；canUseTool不是所有工具必经拦截点 |
| Gemini API桥 | GenerateContent直连或明确验证的桥adapter | API key、Google登录、Vertex等账号模式分别登记；不根据一个模式成功给其他模式开放权限 |
| Gemini runtime | 官方CLI的ACP/stdio实现作为候选；stream-json只作为事件输出格式 | ACP许可答复不等于外包执行；必须证明工具调用与结果委托能力，或明确受限的可信外部执行范围 |
| 其他来源 | [Magpie研究](../../research/magpie-bridge-reference.md)逐插件固定版本/许可/机制 | 研究候选，默认不安装、不登录、不列为可调用；签到/领取权益不在导入范围 |

本轮通过Context7只读核对[Codex app-server](https://github.com/openai/codex/blob/main/codex-rs/app-server/README.md)、[Claude SDK工具](https://code.claude.com/docs/en/agent-sdk/custom-tools)、[Claude SDK类型](https://code.claude.com/docs/en/agent-sdk/typescript)、[Gemini ACP transport](https://github.com/google-gemini/gemini-cli/blob/main/packages/cli/src/acp/acpStdioTransport.ts)、[Gemini配置](https://github.com/google-gemini/gemini-cli/blob/main/docs/reference/configuration.md)。这些main/当前文档只证明研究线索；实施须保存所选发行版、schema及源码摘要，不假定未来版本沿用字段。厂商登录/内部生成端点由受验证adapter提供，本文不编造私有URL。

## 2. 来源manifest、候选与绑定

以下类型由S03增量放入S01原`packages/contracts/src/models.ts`及对应runtime schema；ImmutableReference/CredentialRef沿原定义。manifest是版本化适配能力，candidate是非秘密发现事实，binding是已批准的配置，三者不能合并成一个“已连接”布尔值。

```typescript
interface BridgeSourceManifest {
  adapterRef: ImmutableReference;
  family: "generic-api" | "codex" | "claude" | "gemini" | "other";
  supportedHostTargets: string[];
  discoveryRulesRef: ImmutableReference;
  authenticationSchemasRef: ImmutableReference;
  supportedExecutions: ("api-proxy" | "agent-runtime")[];
  nativeProtocolSchemasRef: ImmutableReference;
  toolControl: "none" | "permission-only" | "delegated-call-result";
  catalog: "static" | "authorized-query" | "manual";
  compatibilityMatrixRef: ImmutableReference;
  licenseAndAccessEvidenceRefs: ImmutableReference[];
}
interface DiscoveredSourceCandidate {
  id: string; revision: number; adapterRef: ImmutableReference;
  installationIdentityRef?: ImmutableReference;
  fileMetadataRefs: ImmutableReference[];
  nonSecretProfileRefs: ImmutableReference[];
  requiresAuthorizedRead: boolean; discoveredAt: string;
}
interface BridgeSourceBinding {
  id: string; revision: number; digest: string;
  adapterRef: ImmutableReference; candidateRef?: ImmutableReference;
  executionKind: "api-proxy" | "agent-runtime";
  sourceConfigurationRef: ImmutableReference;
  credentialBindingRef: ImmutableReference;
  scopeRef: ImmutableReference; networkProfileRef: ImmutableReference;
  executionSubjectRef?: ImmutableReference;
  refreshOwnerRef: ImmutableReference;
  runtimeProfileRef?: ImmutableReference;
  compatibilityEvidenceRefs: ImmutableReference[];
  publication: "draft" | "published" | "disabled"; // 本revision的历史快照；当前准入见§2.1
}
```

`sourceConfigurationRef`按executionKind及adapter判别：API固定实际协议、endpoint和允许操作schema；受管API桥另固定binary/config摘要；runtime固定CLI/SDK、二进制摘要、隔离cwd/session根、工具注册及协议版本。runtimeProfile必填于runtime分支，普通直连不补造进程/session；Host processClaim是启动后的事实，由运行回执关联，不能在静态预览里伪造已持有的claim。

credentialBinding判别为Host CredentialRef或已验证external-provider引用。后者固定提供者实例/受支持读取接口和唯一刷新者，不接任意auth路径脚本。无凭据的本地模型也需显式认证模式和授权范围，不用缺字段表示匿名许可。binding摘要不含秘密正文、当前secretVersion或尚未产生的运行回执。

发现规则逐adapter声明有限位置、支持OS、仅可读取的元数据、混合秘密文件的处理与取消界限。自动发现不读取auth、进程环境或完整混合配置；用户选中后才以独立授权读取原文件，解析得到的安全投影可用于下一计划。文件身份/版本漂移使candidate过期，仍有在途请求的旧binding保留历史和恢复入口。

直接API允许无安装candidate：用户给出typed非秘密endpoint/protocol候选和已有CredentialRef，由服务创建binding草稿。首次发现来源同样允许以candidateRef和typed绑定候选创建新binding，不能要求先提供一个尚未存在的bridgeBindingRef。新id/revision/digest由原配置owner分配；更新使用expectedRevision/CAS。

### 2.1 执行内容、证据与当前来源准入

`executionSubjectRef`由原配置owner按同版Schema生成，引用不可变SourceExecutionSubject；客户端不能提供任意摘要冒充已核验来源。它固定sourceId、实际executionKind、adapter/协议Schema、规范化来源配置、凭据principal/tenant/bindingRevision/scope、实际网络/代理/信任/header配置、刷新owner方式以及适用的binary/runtime配置/工具与读取边界。源配置中指向profile的引用按已校验的执行字段投影规范化，不能把其显示名/发布时间一起当行为变化，也不能忽略有执行作用的未知字段。

subject不包含publication、配置记录revision、显示名、发现时间、探测报告/证据引用、当前进程claim、源配置的外层自引用或secretVersion/秘密正文。ModelCapabilityRecord/Probe保留实际测试时的不可变来源版本，同时按[模型§2](2026-12-05-model-configuration.md#2-配置身份与参数schema)绑定执行subject与测试范围。追加证据和draft→published因此不会改变被验证的执行输入，也不会形成“证据引用自身摘要”的环。未认证槽位的草稿可暂缺subject；取得真实身份或显式无凭据模式后才生成可用于探测的subject，不填写假principal。publication=published和实际生成都要求subject存在。

原配置owner在既有CAS事务/存储中维护按root/sourceId定位的SourceAdmissionState投影：`{sourceId,lifecycleRevision,publication,admittedExecutionSubjectRef?}`；它是现有source当前头的准入字段，不是新服务/数据库。发布核对冻结的expectedRevision/subject及当前证据、身份和权限，再同一次提交更新source头与准入投影。纯发布/补证据仍可产生新的历史配置revision，但当前准入指向相同subject；published时该引用必填，draft/disabled不允许普通新请求。状态提交与新dispatch沿公共授权协调域排序，避免“检查后停用、随后仍派发”。

无BridgeSourceBinding的direct来源也使用这条准入记录：S01/S04原模型publish事务按provider稳定sourceId首次建立并发布，模型草稿保存/探测不修改已有来源准入。ModelConfigurationChangePlan冻结当前lifecycleRevision（不存在为0）、source subject、拟保持/启用/改用subject的after值及受影响配置；同一CAS提交模型发布与来源准入，源头变化则重新预览，不自动覆盖另一模型刚发布的来源。已disabled或行为变化时，publish预览必须显式列重新启用/更换来源及影响范围，经原授权执行，不把普通保存当启用。generic-api包装绑定仅增加该来源的投影引用，首次包装draft不初始化/覆盖已经存在的准入记录；明确update-source/disable-source才改变这条共享准入。停用/撤权统一由原owner当前fence阻止所有直连和包装引用，不能绕过包装换路径恢复使用。

普通新请求解引用其已冻结binding版本，并按稳定sourceId读取当前准入：当前published且subject相同、当前身份/scope/Egress与必需证据仍有效才可派发。不得仅看旧版本中的publication，也不得把旧ref换成最新配置重新解释。例：B@1草稿已用C@1探测D；B@2仅发布D，C@1仍引用B@1，首次生成可以沿D正常准入且不重复探测。B@3停用后，B@1/B@2引用都不能开始新生成；状态查询、已发生结果/usage对账和必要停止通道继续可用。

同principal/tenant/bindingRevision/scope的令牌轮换只更新凭据层secretVersion，dispatch记录实际使用版本，不改变subject或一律使能力证据失效。账号/组织/scope、endpoint/协议、adapter/binary、网络或执行工具边界等行为变化必须新subject；更新计划明确受影响配置，原证据重新评估适用范围，缺匹配证据保持draft/受阻，不能因为名称相同搬用。重新启用旧subject仍核当前撤权/证据有效期，不因恢复published扩大范围。普通行为更新不篡改已dispatch原turn的冻结subject和真实结果；原turn后续接力按原操作归属及当前权限处理，停用/撤权fence阻新的生成/工具准入，已执行结果的收尾不冒充新执行许可，也不能拿旧turn身份开启新根请求。

最低验证（S01/S03/S04；AP09.01/.07、AP19.06）：草稿探测→纯发布→原配置首次生成可达且额外探测数0；追加证据不改变subject；同账号secret轮换仍可用且记录新版本；停用与dispatch竞争只有排序允许的一方派发，所有旧ref后续发送0；换账号/endpoint/runtime工具边界得到新subject并拒绝旧证据；在途旧结果仍归原请求。

## 3. typed发现、认证、绑定与控制入口

以下是原ModelRouter配置子接口的增量，不独立部署。S03向原`model.manage`/`/models`注册动作和Schema，F11只提供统一typed输入/preview/status/cancel壳；源凭据不得进入input-file。

| action | typed输入与服务调用 | 具体效果与回执 |
|---|---|---|
| discover-sources | SourceDiscoveryRequest{adapterRefs,approvedLocationRefs?,cursor?,limit}→discoverSources | 有界元数据查询；默认limit50、最大200，无网络/登录/进程启动/写配置；返回candidate页及过期说明 |
| inspect-source | SourceInspectRequest{candidateRef或bindingRef}→inspectSource | 查询已有安全投影；需要秘密读取时返回待授权动作，不隐式读auth |
| bind-source/update-source/disable-source | SourceBindingChangeRequest→原previewChange→ModelConfigurationChangePlan | 冻结typed绑定候选/expectedRevision/影响范围；执行创建、CAS更新或阻止新准入，不自动探测 |
| auth-start | SourceAuthRequest{bindingRef,flowKind,authProfileRef}→previewBridgeAction | 冻结实际提供者/登录方式/可能联网与秘密存储；执行生成原Journal操作和AuthFlow投影 |
| auth-status/auth-cancel | SourceAuthTarget{operationId,bindingRef}→原status/cancel | 查询/取消原流程；取消不需当前草稿revision，迟到回调不能完成已取消绑定 |
| refresh-catalog | SourceCatalogRequest{bindingRef,limits}→previewBridgeAction | 明确网络查询及分页/时限；结果新catalog snapshot，不自动生成/登录/发布路由；必要刷新另核既有model-auth授权 |
| start-bridge/stop-bridge | BridgeProcessRequest→previewBridgeAction；BridgeProcessTarget→原stop | target严格区分source-process与gateway-ingress；启动来源实例或本机推理监听，停止只作用于原实例/claim，不因配置已改而失去入口 |
| publish-client/disable-client | GatewayClientChangeRequest→原previewChange→ModelConfigurationChangePlan | 发布/停用一个客户端的模型路由与凭据scope；写其外部配置另走迁移 |

原§4的ModelConfigurationChangeRequest判别联合增加上述五个配置分支，分别约束源候选/源更新/停用、客户端发布/停用，不把未知字段塞进save-draft。原ChangePlan仍固定action、before/after、expectedRevision、范围和冲突；S03交接类型给原owner统一维护。新增`BridgeActionPlan`只用于认证/目录/启动的已冻结副作用输入，由原plan存储和CommandPreview/domainPlanRef登记，不生成第二账本。

SourceBindingChangeRequest创建分支含adapterRef、candidateRef?、typedSourceConfiguration、credentialBindingRef、scopeRef、networkProfileRef和executionKind；更新必须含bindingRef/expectedRevision。credentialBindingRef可指向S02已建的“待认证”受控槽位，auth-start完成后绑定核验得到的principal；待认证槽位不可用于生成。认证改变principal/tenant/scope时，产生待核对新revision，不能悄悄修改已发布绑定。

最小输入字段如下，均由runtime schema限制长度/枚举/引用作用域；不可附加服务生成id/digest/已执行claim。创建/更新的source候选结构采用§2判别分支，原服务完成Schema校验后再生成引用，不要求用户预先写内部配置库。

```typescript
type SourceBindingChangeRequest =
  | { action: "bind-source"; expectedRevision: 0; candidate: SourceBindingDraft }
  | { action: "update-source"; bindingRef: ImmutableReference;
      expectedRevision: number; candidate: SourceBindingDraft; publication: "draft" | "published" }
  | { action: "disable-source"; bindingRef: ImmutableReference;
      expectedRevision: number };
interface SourceAuthRequest {
  bindingRef: ImmutableReference;
  flowKind: "oauth-browser" | "device-code" | "native-login" | "external-provider-check";
  authProfileRef: ImmutableReference;
}
interface SourceCatalogRequest {
  bindingRef: ImmutableReference;
  limits: { maxPages: number; maxItems: number; maxBytes: number; deadlineMs: number };
}
interface GatewayListenerCandidate {
  bind: { address: "127.0.0.1" | "::1"; port: number };
  ingressProtocols: ModelProtocol[];
  ingressSchemaRef: ImmutableReference;
  authenticationPolicyRef: ImmutableReference;
  hostOriginPolicyRef: ImmutableReference;
  limitsPolicyRef: ImmutableReference;
}
interface GatewayListenerConfiguration extends GatewayListenerCandidate {
  id: string; revision: number; digest: string;
}
interface BridgeProcessRequest {
  target: { kind: "source-process"; bindingRef: ImmutableReference; expectedRevision: number }
    | { kind: "gateway-ingress"; listener:
        { kind: "candidate"; candidate: GatewayListenerCandidate }
        | { kind: "reference"; listenerRef: ImmutableReference } };
}
type BridgeProcessTarget =
  | { kind: "source-process"; startOperationId: string;
      bridgeInstanceId: string; processClaimId: string }
  | { kind: "gateway-ingress"; startOperationId: string; listenerRef: ImmutableReference;
      listenerInstanceId: string; listenerClaimId: string };
type BridgeProcessReceipt =
  | { kind: "source-process"; bindingRef: ImmutableReference;
      bridgeInstanceId: string; processClaimId: string;
      protocol: string; handshakeEvidenceRef: ImmutableReference }
  | { kind: "gateway-ingress"; listenerRef: ImmutableReference;
      listenerInstanceId: string; listenerClaimId: string;
      baseUrls: { protocol: ModelProtocol; baseUrl: string }[];
      handshakeEvidenceRef: ImmutableReference };
type GatewayClientChangeRequest =
  | { action: "publish-client"; clientId?: string; expectedRevision: number;
      credentialBindingRef: ImmutableReference; candidate: GatewayClientDraft }
  | { action: "disable-client"; clientId: string; expectedRevision: number };
```

SourceBindingDraft固定adapterRef、candidateRef?、executionKind、typedSourceConfiguration、credentialBindingRef、scopeRef、networkProfileRef、refreshOwnerRef、runtimeProfileRef?及compatibilityEvidenceRefs；所有引用均需当前可读且属于获授权范围。bind-source只能建draft；update-source显式指定publication，published要求实际认证身份/适配能力/来源资格证据和当前授权完整，draft则停止该源新准入。在途仍按旧绑定核对。disable-source保留历史并撤销新增使用；再次启用经过update-source的新revision预览，不能只改UI开关。

上述publication写入按§2.1同时更新当前SourceAdmissionState，binding里的值保留历史含义；纯发布不改变executionSubjectRef，不强制把下游原B@1引用替换为B@2再重测。行为变更、禁用和撤权仍按当前准入及原turn收尾规则处理，不能靠固定旧引用绕过。

首次接入引用由原owner提供可达创建路径：manifest的authenticationSchemasRef声明非秘密authProfile模板及允许flow、固定目的地、回调/轮询规则和有限默认预算；原inspectSource安全投影列可选模板，不能要求先有成功登录实例。S02受控凭据入口可以先建立待认证槽位；SourceBindingDraft选择模板并提供非秘密typed配置，preview封存候选profile引用，apply按原配置事务保存。refreshOwnerRef解析为严格`none`（静态key/无需刷新）、`platform-credential-service`或`external-provider`判别，后者绑定经过验证的提供者引用；不为静态API key启动假刷新进程。runtimeProfile由已登记adapter模板和明确隔离cwd/session/config候选生成，Host claim仅启动后登记；模板不执行CLI或导入全局插件。未知模板、任意脚本/回调目标或不兼容组合拒绝，引用创建不会隐式认证/启动。模板和profile的id/revision/digest由原配置owner维护，不让客户端手写内部存储来满足输入。

GatewayClientDraft含显示名、必需listenerRef、允许协议、route候选/引用、scope/policy引用、disconnect策略及已验证客户端能力；listenerRef引用同根的GatewayListenerConfiguration，不能用来源bindingRef、运行claim或任意URL代替。发布新client时无clientId且expectedRevision=0，服务从连接绑定root/generation。每条route候选只引用已有模型配置/source绑定和经过验证的矩阵，不接受任意上游URL；publicModelId冲突拒绝，client允许协议须属于listener已冻结协议。SourceInspectRequest为candidateRef/bindingRef严格互斥联合；SourceAuthTarget只引用原认证operation/binding，不允许客户端提交回调秘密。SourceCatalogRequest上限为100页、10000项、8MiB、120秒且adapter可更低，超限显式不完整，不能将部分目录发布为全量。

监听配置在原ModelRouter配置owner内维护。gateway-ingress的candidate分支由previewBridgeAction校验并封存GatewayListenerConfiguration，返回计划内listenerRef；reference分支复用当前可读的已有配置。预览只保存非活动配置/计划，不监听端口、创建进程或分配运行claim。publish-client可以先引用该配置并将其纳入原配置保留引用，界面显示“配置已发布，监听未运行”；不能把预览缓存过期当作删除已发布client的监听配置。修改监听生成新配置revision及新预览，已有client迁移用publish-client的CAS明确改绑，不重写活动实例或旧回执。port必须为1..65535整数，首版不接受0、自动换端口、通配地址或LAN地址；协议列表非空且无重复，策略引用必须同根、当前可读并符合§6限额。Host在执行时核对并占用端口，预览可用不代表已预留。

原ModelConfigurationService增加以下调用，status/cancel仍委托公共操作控制，不在Source服务复制另一份状态。`previewChange`扩展返回原ModelConfigurationChangePlan，执行按action判别调用applySourceChange或applyClientChange；错误plan kind/action一律拒绝。

```typescript
discoverSources(request: SourceDiscoveryRequest): Promise<SourceCandidatePage>;
inspectSource(request: SourceInspectRequest): Promise<SourceInspection>;
applySourceChange(command: CommandEnvelope<{ planRef: ImmutableReference }>):
  Promise<OperationReceipt<BridgeSourceBinding>>;
applyClientChange(command: CommandEnvelope<{ planRef: ImmutableReference }>):
  Promise<OperationReceipt<GatewayClientBinding>>;
previewBridgeAction(request: SourceAuthRequest | SourceCatalogRequest | BridgeProcessRequest):
  Promise<BridgeActionPlan>;
executeBridgeAction(command: CommandEnvelope<{ planRef: ImmutableReference }>):
  Promise<OperationReceipt<AuthFlow | CatalogSnapshot | BridgeProcessReceipt>>;
stopBridge(command: CommandEnvelope<BridgeProcessTarget>): Promise<OperationReceipt<BridgeStopReceipt>>;
```

previewBridgeAction的三种请求在传输时分别带action=auth-start/refresh-catalog/start-bridge及对应requestType，runtime schema严格判别，不以字段相似猜类型。SourceCandidatePage含items/cursor/snapshotRevision；SourceInspection含安全候选/绑定投影、auth/health状态、证据/过期与requiredNextActions；CatalogSnapshot含来源/目录revision/获取操作/条目引用/完整性。BridgeProcessReceipt的两个成功分支只记录已核实的实例/claim/握手；gateway-ingress另返回实际baseUrls，其protocol与冻结协议一一对应，baseUrl由已核对的监听地址/端口及版本化ingress schema生成。未启动/失败计划没有实际baseUrls或ready事实；不能从candidate计算一个URL便作为启动回执。BridgeStopReceipt固定原BridgeProcessTarget、受影响操作引用和停止请求/确认/未知事实。AuthFlow仅展示原操作事实，不作为另一执行状态机的权威。

BridgeActionPlan至少含id/digest/action、严格target、adapter/schema摘要、实际目的地/进程或监听配置及授权范围、输入Artifact引用、maxDuration/maxBytes/maxNetworkCalls、取消/恢复定位意向。auth-start/refresh-catalog的target为`{kind:"source",bindingRef,expectedRevision}`；start-bridge保留source-process分支，gateway-ingress分支规范化为`{kind:"gateway-ingress",listenerRef}`，不虚构来源binding或尚未取得的运行claim。真正停止所需BridgeProcessTarget从启动OperationId及成功回执/原Host记录取得；启动响应丢失先查原操作，不重跑。仅查询该计划不执行。S02在原EgressPurpose/schema增加model-auth、model-catalog、model-health三个控制面用途，分别绑定adapter声明的实际目的地及允许发送的认证材料/元数据；model-auth包含provider登录/token refresh，catalog/health只做已授权元数据请求。旧策略迁移不默认授予，新用途不等于生成许可。认证秘密沿Host受保护认证transport发送，普通manifest只保存其引用/身份，不保存secret摘要或正文。计划准备只核结构/已有引用，所需登录或联网证据在执行后获得，不以先成功执行作为预览前提。不能伪装为零网络配置保存，也不能借chat授权读取任意身份端点。

source-process只对受管API桥或agent-runtime的实际进程配置有效，直接API返回CapabilityUnsupported而不创建假Agent。adapter若要求进程提供认证/目录/探测接口，则在绑定草稿后、使用该接口前显式启动source-process；允许启动获授权的draft实例，认证未完成只开放已冻结的控制操作，普通生成仍受发布/凭据门槛约束。gateway-ingress只依赖原HTTP adapter、Host监听与路由/认证接口，不要求任何来源进程或Agent binary；一个监听可按各client的明确scope提供多个来源。停止某source实例只关闭该来源新准入并核对其在途/unknown，不停止共享监听或其他来源。停止gateway-ingress先关闭该监听的新HTTP准入，再按原请求策略排空/取消所属操作；无法确认停止保留相关claim/账目。只释放原listener实例，不杀共享Host进程或顺带停止独立source实例；其他监听不受影响。未完成的start沿原operation取消，stop原实例不需当前source/listener配置revision或重新预览。

CLI复用1MiB typed输入外壳、外层preview-id/digest与原operation-id查询。配置与副作用动作不可混入list/inspect；命令帮助列当前action的前置、输入类型和缺失条件。浏览器登录需要交互时，headless返回原操作定位和受控登录指引，不无限等待或回退复制全局auth。

正常顺序：discover或手工API输入→bind-source草稿→必要时auth-start→auth-status确认身份→取得静态/显式目录→model.manage draft（领域save-draft）→用返回的ModelConfigurationRevision引用作为ModelProbeRequest.configurationRef执行test→update-source发布来源→核对/更新引用该发布来源的模型草稿及证据→模型publish→绑定ChipDeck角色或publish-client。来源bindingRef、目录项ref和configurationRef是不同类型，不能互代；模型草稿的provider允许引用已认证且获探测授权的source draft，仅供明确test，普通生成仍拒绝。来源发布后必须核对实际endpoint/账号/adapter/执行配置与探测时一致；只是publication/revision变化时可由原证据owner记录可审计的适用性关联，实质内容变化则重测受影响项，不能把旧source引用当当前已发布身份。已经具备有效CredentialRef的直接API跳过浏览器认证；没有目录接口可按模型专项创建有来源的手工目录项。对外提供时另用start-bridge的gateway-ingress candidate预览取得listenerRef，publish-client冻结该配置/路由，再执行同一启动预览或已有listenerRef的新启动预览；只从实际成功回执取得baseUrls供隔离客户端配置验证。所需source进程独立使用source-process启动，不以入站监听代替它。S01/S04的draft保存接口和S03的来源动作分别交接，纯CLI测试必须实际取得两个不同实体的引用，不能预置configurationRef跳过首接步骤。

## 4. 认证、刷新与账号变化

AuthFlow是原认证Operation的安全投影，包含operationId、bindingRef/expectedRevision、adapter/schema、flowKind、owner实例、开始/到期时间、challenge状态、callback关联摘要和可显示指引。PKCE verifier、令牌、服务端device_code由Host持有，不出现在Journal正文或Renderer；官方流程要求展示的验证URL和user_code可进入受控登录指引，不进入日志/截图证据，不与隐藏的device_code混用。

浏览器回调核对原flow、state/PKCE、监听实例和回调目的地；重复回调返回原结果，取消/到期/换binding后的回调不创建凭据。设备码轮询遵守所选adapter的interval/slow_down/expiry，受maxNetworkCalls/deadline限制；关闭页面不创建另一个登录流程。回调成功后通过受支持接口核验principal/tenant/有效scope，登录页面消失或CLI退出0不等于可发布。

首次未认证草稿可在原flow授权范围与expectedRevision仍匹配时绑定已核验CredentialRef，完成状态显示实际principal/组织并仍保留draft；用户经正常发布预览确认该身份后才能供生成。原草稿已被改动则只保留安全认证结果供重新绑定，不覆盖新选择。已经发布的身份变化必须新计划，不能借“首次登录”通道绕过。

S02的Host凭据服务按真实credential identity串行刷新，跨binding引用同一账号仍只有一个刷新owner。外部Agent持有刷新权时，平台调用已支持的读取/refresh接口，不直接改其文件；没有受支持接口则要求隔离登录或保持受阻。owner重启先核对现有刷新操作/版本；不能仅因超时另起刷新者覆盖可能已轮换的refresh token。

刷新以原credential版本CAS发布新secretVersion；成功只唤醒尚未派发且当前授权有效的排队请求，不补发已dispatch请求。invalid_grant/明确撤销进入auth-required并阻新准入；429/网络失败保留原凭据状态及有界冷却，不能错误注销账号。换principal/组织/scope需新binding计划，旧请求身份和费用不改写。

disable-source立即阻新准入，并按既有规则取消或排空在途；本地解绑与供应商logout/revoke分开预览。注销外部全局客户端可能影响用户其他软件，未纳入范围时只解绑ChipDeck引用。活跃/unknown请求引用的恢复信息与凭据版本元数据保留，秘密清理依S02和RetentionPin，不删账本后声称已退出。

## 5. 公开模型目录与路由发布

每个外部客户端使用独立GatewayClientBinding，固定clientId、root/restoreGeneration、listenerRef、凭据绑定、允许协议、允许model route refs、用途/来源scope、并发/请求大小/预算策略和publication revision。listenerRef是§3已封存的监听配置引用，非运行claim；未启动可保存/发布绑定，但必须显示未运行，不宣称已有base URL。服务从认证结果解析这些值，HTTP正文不能自行指定另一root、项目、权限或账单owner。

```typescript
interface GatewayModelRoute {
  id: string; revision: number; digest: string;
  publicModelId: string;
  configurationRef: ImmutableReference;
  sourceBindingRef: ImmutableReference;
  ingressProtocols: ModelProtocol[];
  executionKind: "api-proxy" | "agent-runtime";
  toolExecutor: "external-client" | "platform" | "none";
  continuationMode: "stateless-api" | "native-tool-id" | "chipdeck-runtime-v1";
  compatibilityEvidenceRefs: ImmutableReference[];
}
```

GatewayModelRoute的`configurationRef`是入口，原配置解析器沿ModelConfigurationRevision→ProviderConfiguration→来源subject得出唯一实际来源。`sourceBindingRef`与`executionKind`为服务生成并校验的投影，不是另一套可独立覆盖配置的路由选择器；若typed候选包含这些字段，只能作为一致性断言。桥配置存在bridgeBindingRef时，route.sourceBindingRef必须指向同一精确binding版本，executionKind/subject相同；纯发布后无需把两个旧ref替换成新head，当前准入仍按§2.1核对。direct-api没有bridgeBindingRef时，网关来源绑定须为该provider执行内容生成的generic-api投影，subject、账户/网络和实际直连端点一致，不能虚构runtime或因此要求S03真实桥已交付。

重复字段按[模型§2的来源一致性](2026-12-05-model-configuration.md#2-配置身份与参数schema)核对：Provider端点可能是消费受管桥的loopback，不能直接要求它等于来源的远端endpoint；所选adapter必须给出受验证的“消费端点/凭据→桥实例→实际上游身份/网络”映射。两层credential有不同用途时分别核对各自身份，不能把client/桥入口key当上游账户。preview/publish和dispatch均复验整条关联、执行类型、schedulerOwner及能力矩阵；不一致返回ModelSourceBindingMismatch并且发送/启动0，不选择任一方静默覆盖。Egress/费用/UI从同一解析结果产生，不能按A检查和显示而按B发送。

最小正反例（S01/S03/S04；AP09.04/.07/.08、AP19.06）：一致的direct与受管桥各有正常发布/生成；同名A/B的route.sourceBindingRef与provider.bridgeBindingRef不同、API/runtime错配、上游principal或network不一致、消费桥实例被替换均在派发前拒绝。纯发布的同subject历史ref仍可通过当前准入，不把合法loopback→远端分层映射当作端点冲突。

publicModelId是本产品稳定ASCII路由标识，例如`cd_codex_work`，只允许字母数字下划线和短横线、长度1..128；不暴露账号邮箱/本地路径，不包含斜杠以避免Gemini path歧义。显示名与厂商requestModelId分别保留。两个来源同名模型必须建立不同公开ID；短别名只可CAS绑定一个明确route revision，不能以目录顺序或同名自动选账号。

`GET`目录只返回当前client允许且已发布的路由与安全能力投影，静态declared与真实measured状态分栏；不触发发现/登录/目录联网刷新。目录分页固定snapshotRevision，刷新目录产生新快照；来源模型消失/权限收缩使新请求受阻并显示原因，不清除旧请求的冻结身份。

每次新生成先解析publicModelId→不可变route→配置/来源/账号，再核当前权限/能力/预算并冻结实际绑定。alias发布变化只影响后续新的根请求；显式runtime续接固定原route/session，不能随alias变更换进程。stateless-api的不同HTTP调用本来是独立新请求，若要求跨调用固定来源，客户端须使用已发布的版本化路由ID或显式协作协议；不靠消息相似度猜同一会话。

客户端发布不等于原生软件已经读取新配置；UI分别展示已发布网关route、配置已写、目标客户端已加载、实际请求验证四个事实。停止/删除route前列出绑定client和活动/unknown请求，禁用后仍保留原status/cancel和对账。

## 6. 入站HTTP路由与协议矩阵

以下是ChipDeck计划实现的本地入口，不是对厂商私有端点的推测。Host验证并托管所选loopback监听，S03的HTTP adapter进入原ModelRouter。请求头的版本、认证位置、内容类型与路径由固定ingress schema严格校验；管理业务继续走已鉴权的UI/CLI窄接口，不暴露任意管理透传。

入口生命周期使用§3的gateway-ingress target：GatewayListenerConfiguration是可提前发布给client的静态配置，listenerInstanceId/listenerClaimId及baseUrls是显式启动后由Host核实的运行事实。共享监听只接受绑定其listenerRef的client凭据；同一client/来源不能因端口相同自动跨监听使用。直接API正常路径不启动来源Agent：冻结监听配置→发布client→显式启动监听→读取实际baseUrls→原生请求进入原路由。地址/端口被占、配置/授权变化或握手不符时启动失败并保留原操作，不能自动换端口、连到已有未知服务或把预测地址提供给迁移。重启后核对原监听claim/实例，不能凭历史成功URL宣布当前ready；旧实例停止后重启取得新实例身份，保留同一未变配置的client关联。必须验证两来源共用监听时仅停止一个source不影响另一来源，停止一个监听不终止共享Host/其他监听，未知在途仍保留原操作和资源事实。

| 路径 | 最小实现与返回 | 首版明确限制 |
|---|---|---|
| GET /v1/models | OpenAI目录外壳；只列该client可用公开模型ID | 不列原始账号/上游密钥；不联网刷新 |
| POST /v1/chat/completions | Chat请求/非流JSON或SSE；messages/tools/tool-result、单choice | 不支持legacy functions、音频或新控制字段时明确拒绝；完成规则沿模型§10.4.1 |
| POST /v1/responses | Responses input/output及函数调用配对；非流或HTTP SSE | 首版完整input请求；store/background/WebSocket及previous_response_id续接未交付前拒绝，不伪造远端存储 |
| POST /v1/messages | Anthropic system/messages/tools/tool_result、版本头、非流或SSE | beta特性逐项登记；服务端工具/pause_turn无已验证语义则拒绝 |
| GET /v1beta/models | Gemini目录外壳，公开ID以models/{id}表达 | 分页映射到同一受限catalog snapshot |
| POST /v1beta/models/{id}:generateContent | GenerateContent请求与非流Candidate结果 | 单candidate，公开ID来自路径；不猜另一个模型字段覆盖路径 |
| POST /v1beta/models/{id}:streamGenerateContent?alt=sse | 相同请求的SSE流 | 只接受已登记query；不接受URL中的key，客户端须能使用受控header认证 |

Chat/Responses采用Bearer client key；Messages与Gemini可分别通过其已验证客户端支持的x-api-key/x-goog-api-key或明确支持的Bearer承载同类受控client key。一个请求出现多个认证位置、不同值或未知credential scheme时拒绝；这些key是ChipDeckclient身份，绝不作为上游密钥透传。原生客户端仅支持URL key时先标兼容受阻，不能把秘密写进日志可见URL。

| ingress→source | 可交付的正常路径 | 必须逐项验证/拒绝的差异 |
|---|---|---|
| 同协议→api-proxy | schema解码→当前准入→冻结原provider→编码响应；仍严格验证控制字段 | 原生opaque reasoning/签名按原协议保留；未知必需字段不能简单透传到任意URL |
| Chat↔Messages API | 文本角色、工具定义/调用/结果、finish语义按映射表转换 | system/developer合并、tool_choice、并行、缓存控制、JSON Schema差异需明确映射；不能把不支持字段静默丢掉 |
| Responses↔Chat/Messages API | 明确无状态input子集及函数调用映射 | response state、previous_response_id、服务端工具和encrypted reasoning不默认兼容 |
| Gemini↔其他API | 文本/已验证媒体parts、functionCall/functionResponse与工具配置映射 | thought signature、候选索引、角色限制、schema枚举/字段和安全阻断必须保真或拒绝 |
| 任意协议→agent-runtime | 发布证据支持的文本、§7原生tool ID续接或显式协作路径 | CLI有文本输出不证明API等价；不能把权限许可请求当可外包执行的函数调用；原生ID续接须逐真实客户端版本验证 |

上述矩阵每格再按adapter版本/model/账号能力/stream/toolExecutor细分supported、unsupported、unverified及证据；这是适配能力状态，不是Operation终态。未验证格不发布。四种响应的完整工具终态直接引用[模型§10.4.1](2026-12-05-model-configuration.md#1041-完整响应与工具准入)，不在此复制另一个终态表。

首版请求UTF-8正文上限8MiB，JSON嵌套最多64层；工具定义最多64项，每项Schema最多64KiB、合计256KiB。文本/媒体仍核实际token/内容上限，超限在发上游前拒绝。响应总字节、时限与队列由冻结ReliabilityPolicy/输入预算约束；每连接待发送缓冲上限1MiB，慢客户端先背压，无法暂停且持续超限则中止传输/提出取消，保留已接收事实和未结用量。SSE跨字节/帧解析沿原adapter，不能无限攒完整输出。

HTTP正文上限不扩大CLI/IPC的1MiB控制外壳：先验证client/route读取范围和声明长度，再有界接收/解析到原Content/Artifact服务的隔离staging，完整Schema验证后封存ContentRef。服务CommandEnvelope只携引用、固定摘要和小型控制字段，不嵌入8MiB正文或未信任路径；dispatch前仍核实际ContentRef/权限/容量。无效或取消的暂存内容按原保留策略清理，未鉴权客户端不能借上传填满存储。

远程媒体先由原Content/Egress按精确目的地、重定向、大小及内容类型受控取得并封存，ContentRef/digest固定实际字节、长度与类型，模型请求manifest绑定此封存对象；本机路径不接受为媒体URL。默认将封存字节按provider已验证的上传/inline协议发送，不把原始可变URL交给provider再次抓取。只有原Content服务能保证整个请求/重试查询保留期都返回相同封存字节、禁止可变重定向且adapter已验证取回协议的受控不可变地址，才允许URL形式；其映射、字节hash/长度、访问期限与外发目的地均冻结到原manifest。HTTPS、签名URL、ETag或预先一次GET本身不能证明上游之后读取的内容相同；不能证明时转换为封存字节或在dispatch前拒绝，不降级为裸URL直传。受控地址仍受Egress/source scope约束，不因此授权任意外部抓取。S03/S04增加源URL在prepare后变更、重定向改变、受控地址过期/返回错hash及正常封存媒体案例；原始URL变化不得改变本次实际模型输入。媒体/文件处理不具备能力时在dispatch前拒绝；不可删除附件后继续纯文字请求。

## 7. 工具执行者与runtime跨HTTP续接

每条route固定toolExecutor；请求中的工具集合只限定可用Schema，不能改变执行者或取得Host权限。api-proxy面向普通外部客户端默认external-client：网关验证并返回完整工具候选，客户端执行后发其真实结果；ChipDeck不为它再执行一次ToolBroker。ChipDeck内部runtime使用platform：完整调用进入原ToolBroker，结果只回原source call，不同时输出给外部caller要求再执行。

外部客户端提交的tool-result是未受信任的客户端数据，不能作为ChipDeck已执行文件写入/设备操作的证据。stateless-api按当前请求完整历史校验协议配对，不据此创建平台工具Operation或假历史session。该模式可支持普通客户端自行维护多轮历史；每次HTTP生成沿§8独立准入，不承诺跨HTTP保持外部Agent进程上下文。

runtime的toolControl=permission-only只能回答“允许原CLI执行/拒绝”，不能将允许答复当ToolBroker已完成结果。platform模式要求delegated-call-result：禁用内建执行与隐式MCP/skills，仅注册实际调用本平台的工具handler，验证同call完整输入/实际结果。Claude工具allow规则可能绕过canUseTool，故仅装该回调不合格；Gemini ACP许可同样不能冒充结果接力。

runtime若只能提供可信外部原生执行，应以现有agent-runtime绑定展示真实目录/工具/网络范围并单独授权，不发布为platform工具路由；无法满足所选范围的来源受阻。纯文本runtime route也要证明禁用不获授权的隐式工具/读取，不能以未传tools字段证明没有旁路执行。

对external-client执行工具且需保持原runtime turn的场景，首版支持两条独立验收路径：`native-tool-id`使用普通协议现有tool call/result ID；`chipdeck-runtime-v1`提供显式操作/事件/续接入口。两者都要求来源能交付完整停驻调用并接收对应结果。原生客户端只有在实际版本保持ID、完整调用集合及结果语义时才发布对应native路由；缺能力的组合要求显式扩展或保持未兼容，不能因一种组合不支持就取消其他已验证原生路径。

### 7.1 原生协议tool ID续接

native-tool-id沿§6普通生成路径接入，不要求修改客户端或添加自定义header。桥在完整停驻调用边界生成符合目标协议长度/字符限制的不透明call ID；该ID通过原Journal关联client credential binding、root/generation、route revision/publicModelId、source binding/session/turn、batch/步序、原call、输入Schema/摘要及到期。映射在任何工具ID发给caller之前持久，使用不可猜随机标识或经过验证的认证编码；单有ID不产生权限，仍要求同client认证。不能仅用序号、工具名或消息前缀寻找session。

映射区分`requestedModelSelector`（该HTTP实际model选择值，可能是alias）与`resolvedPublicModelId`/不可变route revision。续接核对原requestedModelSelector及解析结果，不能把合法alias与canonical ID字符串不相等视为跨模型；新根请求才按当前alias解析。

正常路径是源停驻→持久完整batch→编码原生工具响应→caller实际执行→普通下一HTTP请求回传tool results→持久去重/核权→原source call接收结果→同turn继续。原生wire中的tool_calls/tool_use等结束标记仅表示本次发给caller的工具集合已完整，不声称来源Agent turn已经终结，也不为隐藏的内部生成伪造model-terminal；内部记录仍为runtime停驻边界。流/非流都须由具体目标协议adapter证明完整响应，不能将部分JSON当作已交付。

可发布条件还包括“当前wire响应边界的所有必填字段能如实产生”。例如所选Messages schema要求的usage数字在runtime停驻时仍未知，不能填0/估计冒充上游实值，也不能等待turn最终用量而让双方互等工具结果。只有已验schema允许省略/null，或适配器有可核实且适用于该响应边界的实际计量时才编码；其余组合在发布/派发前标CapabilityUnsupported，可另选已验证API或runtime-v1（保留unknown）。Chat可选usage等字段按固定版本分别验，不能用一个协议宽松字段替另一个背书；平台自己的计量须标来源，不能伪称provider报送。

| 原生返回/回传能力 | 可发布条件 |
|---|---|
| Chat tool_calls[].id→role=tool的tool_call_id | 客户端完整保留ID及assistant调用集合；同一批并行结果按ID收齐，不按消息顺序猜 |
| Responses function_call.call_id→function_call_output.call_id | 支持完整input的无状态请求并回传call_id；previous_response_id路径另验，不借首版未实现的远端存储续接 |
| Messages tool_use.id→tool_result.tool_use_id | 客户端保留完整调用块及结果对应关系，错误结果/内容类型能原样转换 |
| Gemini functionCall/functionResponse | 仅选定协议/模型/客户端版本存在并实际保留可用ID时开放；只有name或被客户端重写ID的组合不按顺序推断，采用显式扩展 |

入站先鉴权并解析消息尾部新tool-result集合，按ID查既有映射，再解析普通新请求路由。一个续接只能属于同client、原route revision、同source turn和同一待答batch；多个turn/其他client/call混入、错误工具名、未知ID、缺失必需结果、歧义结果内容均拒绝且不恢复来源。该请求的model必须与映射保存的requestedModelSelector一致；alias后来改指另一route时仍沿旧映射核验当前使用权并续接原route，不能先解析新alias后把结果送给新来源。

结果续接须包含adapter规定的原assistant调用块/必要历史，与已发版本保持Schema及摘要一致；只接收原待答call的结果，不把同时追加的新任务、修改后的工具定义或参数当续接。已完成旧batch的调用/结果可作为协议必要历史，只有尾部的新结果集合驱动当前batch；跨turn的旧call只能是历史数据，不能据其取得旧session执行权。最终turn完成后包含新用户输入的是新根请求，不能复活旧turn。

同batch的结果按call ID与规范化内容摘要在原Journal原子接收，记录稳定结果提交Operation；同摘要重复请求即使换Idempotency-Key，也查询原接受/派发事实，不能再次向来源交付。不同摘要重复结果返回OperationConflict。若后续source响应已持久，可返回对应原生响应；仍在运行则按adapter有界附着原结果，无法恢复原生流时返回可诊断的原操作定位，不能重新生成。该去重仅覆盖已证明同batch的结果提交；无key的两个首次生成即使正文相同仍是两次独立请求。

处理顺序为当前调用者/结果读取授权→原映射与该batch已接收结果查询→同摘要返回原事实或异摘要冲突→仅对首次结果提交检查当前待答batch、当前执行权限和取消fence。B1结果已提交并推进到B2，而B1 HTTP回执丢失后换key重送时，仍返回B1原结果/关联响应，不因B1不再待答而重新执行、送入B2或误拒绝历史查询。此时服务不复活已关闭的来源执行权。

映射与派发意图在来源结果交付前持久；Host重启从原Journal重新查询同turn/call。已接收但可证明未交付的结果可按当前授权继续原提交；交付后ACK丢失保持effect-unknown，只有来源能证实结果已接受或尚未接收时才完成核对，不盲重送或另开turn。映射丢失、保留期过期或无法恢复来源时返回明确continuation错误并保留历史，不能把含未知tool ID的结果当新prompt重新发送。

ID映射及已接收结果沿原RetentionPin保留至活动/unknown核对结束，终态后按发布的恢复期限保留；到期不影响真实账本，也不承诺无限保存正文。原生普通流的断线策略沿§8，HTTP正常工具响应结束后进入冻结的等待结果窗口，不因响应完成取消停驻turn。需要跨断线可靠重取完整batch/主动cancel的客户端优先使用显式runtime-v1或已验证的操作查询能力；无幂等键/查询的客户端限制在发布页显示。

### 7.2 显式runtime-v1续接

协作客户端使用下面的版本化入口，仍委托原ModelRouter/Journal/Host。普通§6协议路由访问continuationMode=chipdeck-runtime-v1的route时返回CapabilityUnsupported及安全帮助引用；native-tool-id路由按上节正常提供原生工具响应。支持显式扩展是独立兼容能力，不能靠请求加一个header让未改造客户端自动支持。

| runtime-v1入口 | typed请求/响应与边界 |
|---|---|
| POST /chipdeck/v1/runtime/turns | {schemaVersion:1,publicModelId,protocol,request}；顶层publicModelId解析route，request按所选§6生成Schema验证；Chat/Responses/Messages正文model必须与顶层一致，Gemini由顶层提供原协议path中的模型身份。route明确runtime/工具执行者；稳定Idempotency-Key必填。原准入持久后202返回operationId/statusUri/eventsUri/snapshotUri，不等待Agent最终完成 |
| GET /chipdeck/v1/runtime/turns/{operationId}/events | 鉴权SSE envelope含streamId/streamEpoch/sequence及text-delta、tool-batch-ready、result-delivered、turn-terminal或diagnostic；tool-batch-ready含§7.3的完整批次描述与continuationToken，调用正文使用可读取的payloadRef。游标过期在发SSE头前返回410 CursorExpired及snapshotUri，epoch不符返回409 StreamReset；不重新启动turn |
| GET /chipdeck/v1/runtime/turns/{operationId}/snapshot | 返回§7.3 GatewayRuntimeSnapshot；原子状态与cursor，恢复待答批次、已接收结果及截至水位的输出；查询不创建会话或续期 |
| GET /chipdeck/v1/runtime/turns/{operationId}/exports/{exportId} | 按§7.3有界读取该操作对该client公开的不可变payload；不接受通用Artifact ID、本地路径或上游URL |
| POST /chipdeck/v1/runtime/turns/{operationId}/continue | {schemaVersion:1,continuationToken,results:[{callId,isError,content}]}，独立稳定Idempotency-Key；content按原工具结果Schema/内容限制处理。持久接收后202返回原operation和该结果提交操作定位；只交付该turn已有待答call |

所有响应事件遵循已声明结果schema，序列化后的单event（含envelope）最大256KiB，工具批次和大结果使用§7.3可读取的payload引用；禁止把未知来源控制事件转换成成功。结果集合最多64项、请求总量沿§6上限；媒体内容先受控导入，引用仅在原client范围可读。runtime事件的cursor复用公共stream协议，原生四协议SSE没有自动获得这一扩展。

协作客户端在首次生成前分配稳定Idempotency-Key并保持同client认证。网关先持久原请求/准入和runtime关联；发生工具停驻时才通过tool-batch-ready返回不透明continuation token及原操作定位，解决HTTP响应头已经发送后不能追加token的问题。token只作有界关联，仍要求当前读取及续接权限；它绑定root/generation、client credential binding、route revision、source binding/session/turn、待答call集合摘要、协议版本、到期与步序。Host持有验证材料，普通日志只保留token摘要。

正常续接顺序如下，跨HTTP状态仍保存在原桥Operation记录与Journal引用中：

1. 新根请求准入后建立独立来源session；只有经原call映射/token证明的同turn续接复用它。runtime产生完整停驻call，网关按模型§10.4.2封存输入/bridgeCallRef和待答集合，暂不让ToolBroker执行。
2. 网关在tool-batch-ready事件返回完整批次描述、payloadRef和continuation token；客户端取齐并验证正文后才能执行。原source turn仍停驻；SSE可继续等待，事件投影记录runtime边界，不伪造一个已完成的上游模型API生成。
3. 客户端执行工具，以新的稳定Idempotency-Key、同continuation token及typed结果集合提交continue。请求只能携原call的结果/声明的合法续接字段，不能同时追加另一任务、改变model/tools或注入任意source session。
4. 网关核当前授权、token步序、原call集合及结果Schema，封存结果摘要；全部必需结果齐全后，以原call ID回送同一来源turn。返回已接受结果回执后重复投递只查询原结果，不二次唤醒runtime。
5. 来源继续并产生下一停驻集合或最终回答；下一步token绑定新待答集合。最终完成关闭本turn续接权，后续独立请求以新的独立session启动，不复用已完成token。

并行工具只接受完整集合或adapter明确支持的逐call提交；逐call模式以call ID去重，并在集合满足前不提前恢复来源。相同结果重复提交返回原接受事实，不同结果摘要为OperationConflict。请求取消/认证撤销/过期使尚未交付结果不再恢复turn；已交付结果保留真实事实，不能退回“未执行”。

来源连接或Host重启后，先查询原runtime/session和已持久交付状态。只有原协议能证实同turn仍在等待该call时可补交未交付结果；发送结果后ACK丢失则保持effect-unknown，不能重投或另开turn模拟恢复。若源协议不能恢复停驻会话，诊断给出原已执行工具和丢失的runtime状态，准备明确的新请求，不自动重跑工具。

一次source session不同时绑定两个client；同一session同时只允许一个活跃turn/续接写者，第二请求排队或409。需要分支沿已验证source fork能力新建独立身份；前缀相同、时间相近、User-Agent、IP或model ID均不是会话关联键。返回call/结果映射及续接缓存按原RetentionPin保留至终态/核对和声明恢复期限。

首版native-tool-id与runtime-v1的新根请求统一采用fresh-session策略；新根包括最终T1之后携完整旧历史及新user输入的T2。适配器必须证明可将system/messages、已完成工具调用及结果作为静态历史完整初始化，保留协议必需的签名/内容且旧工具执行数0。不能只取最后一条用户消息、将旧调用重新dispatch，或按client/model猜一个旧session。无法完整初始化的组合不发布；同client并行两段独立会话必须隔离。将来持久跨turn复用须另加显式版本化session handle与并发/恢复契约，不能暗改现有入口。首次请求同幂等键重查只返回原session事实，不再新建。

### 7.3 有界快照与外部payload读取

公共§10.2的snapshotAndCursor通过上节HTTP路径提供给协作客户端。快照从原Journal/stream与Artifact服务形成同水位投影，不能另建一份桥会话库。所有URI均为同一已认证listener的相对URI，不包含key/token、主机路径或上游地址。

runtime-v1的events使用`?cursor=<base64url>`传递公共cursor：对仅含streamId、streamEpoch、sequence的严格JSON（按该字段顺序、UTF-8、无空白）做无padding base64url，编码后最多1024字节；两个ID按公共规范、sequence为非负安全整数。SSE的id写同格式cursor，重连可用Last-Event-ID；同时给query/header时须相同，重复query、非法编码、错误streamId或超过已持久水位的sequence返回400。无cursor从该操作原stream的sequence=0后回放，历史不足则410并给snapshotUri，不能默默从“现在”开始。epoch变化沿公共StreamReset，不新增同义错误；流内发现缺口用EventGap诊断并断开供取快照。只对runtime-v1启用此事件游标恢复，不表示普通四协议具备字节续传，也不绕过client当前鉴权。

```typescript
interface GatewayPayloadRef {
  exportId: string; sha256: string; byteLength: number;
  contentType: "application/json" | "text/plain; charset=utf-8";
  readUri: string;
}
interface GatewayPendingBatch {
  batchId: string; step: number; callCount: number; callsDigest: string;
  calls: GatewayPayloadRef; continuationToken: string; expiresAt: string;
  acceptedResults: { callId: string; contentDigest: string; submissionOperationId: string;
    delivery: "accepted" | "delivered" | "effect-unknown" }[];
}
interface GatewayRuntimeSnapshot {
  schemaVersion: 1; operationId: string; snapshotRevision: number;
  cursor: { streamId: string; streamEpoch: string; sequence: number };
  operation: Pick<OperationReceipt<never>, "operationId" | "state" | "error">;
  // 原公共回执的授权投影；领域输出由下列引用返回，不复制私有result
  output: GatewayPayloadRef | null; // 截至此水位的累计可公开输出，非完整私有trace
  pendingBatch: GatewayPendingBatch | null;
  recoveryExpiresAt: string; // 已冻结的恢复期限；不改变原工具等待期限
}
```

`tool-batch-ready`携GatewayPendingBatch；acceptedResults最多64项，tool call ID/工具名各限128 UTF-8字节，continuation token最多4KiB。`calls`正文为严格schema的`{schemaVersion:1,batchId,step,calls:[{callId,name,arguments}]}`；callsDigest等于该不可变UTF-8 JSON正文的sha256，必须匹配callCount、唯一callId和原停驻集合。参数限制仍沿模型§10.4.1（单项64KiB/合计256KiB），正文含外壳另限1MiB，不能以正文限制偷偷降低合法参数总量。客户端取齐所有字节并验证摘要/完整集合后才执行；部分字节、旧batch页或一个已解析call都不构成执行许可。

exportId由服务生成并绑定root/generation、client credential binding、operation及一个不可变Artifact内容身份，不是一般Artifact访问令牌；GET每次核当前读取授权，ID/continuationToken本身不授读取或Host工具权。请求必须给`Range: bytes=start-end`和`If-Match: "sha256"`，单次最多64KiB、仅单range；206含Content-Range、ETag、Content-Type及实际长度，摘要不符412、非法范围416、保留期已过410。空内容引用byteLength=0，客户端直接验证空摘要，不发非法range。禁压缩/转码（identity字节），跨UTF-8边界先收齐字节后解码；CORS、客户端限额和断线沿原listener策略。不提供列表、任意文件或跨operation导出读取。

首版runtime-v1发布时冻结maxOutputBytes/maxExportBytes，默认8MiB、最高32MiB且不超原响应预算；单批calls仍至多1MiB，snapshot JSON最多64KiB。累计输出接近边界先背压/按原策略停止并留诊断，不能截断后标成功。快照output指截至该水位的不可变可公开输出，不随新事件变更；引用封存由既有Artifact容量/RetentionPin管控，重复同水位查询复用已封存内容，GET不无限复制产物。超容量明确返回受限错误，不丢弃已有工具事实或改为重新生成。

恢复按“获取快照→有界读完其payload并核验→从cursor之后订阅”进行；事件可先缓冲或随后重放，不能将快照已含delta再拼一次。若读取期间cursor再次过期，重新取得新快照替换本地投影，不混合水位，不自动执行旧pendingBatch。快照/token读取不延长expiresAt、不重新开放已取消续接；已接收结果按acceptedResults恢复并查询原提交，客户端以callId持久执行回执，不能因为重获同一事件再次执行。平台只能防止自身重复交付，不能承诺未遵守协议的外部客户端工具恰好一次。

状态/输出读取与新增执行准入分开；来源禁用后若仍有历史读取权可查看旧事实，但continue仍被当前fence阻止。恢复期限/事件窗口/等待工具期限分别公开，停驻中的内容沿pin保留不等于事件无限保留。实际待答已过期/取消时snapshot不发新的有效token，仅返回操作状态及历史输出；不同client、旧restoreGeneration、错operation、摘要变化、超range以及读取时撤权均零正文泄漏。

## 8. HTTP幂等、断线、取消与费用

普通HTTP请求没有可信OperationId时，由网关在原Journal创建稳定操作；外部client的请求ID仅作关联，不可冒充其他根已有Operation。若带Idempotency-Key，键的命名空间为root/generation、已认证client、credential binding身份/revision和键值，secret轮换不改变该域；规范请求摘要覆盖协议、route revision、实际输入、参数和续接身份，秘密不入摘要。

同域同key同摘要返回原operation/status/已持久结果；同key异摘要409且上游发送0。相同正文无key是两个独立请求，不能按正文hash、时间窗或消息前缀合并；新key也不能绕过同source turn或资源的unknown fence。键长1..128可打印ASCII、限调用者配额，不能变成本地路径或日志注入内容。

alias当前已变时，同key查询先匹配已存原请求字段/解析结果，不能重新解析新alias后错误报冲突或再发；新请求才解析当前路由。权限仍按公共§10.1区分结果读取与新dispatch，撤权不会抹掉旧账目。所有入站认证失败/超限/Schema失败发生在模型派发前，返回安全错误且不触发登录或换账号。

响应通过`X-ChipDeck-Operation-Id`关联原操作。协作客户端可在同一推理监听以受限`GET /chipdeck/v1/operations/{id}`查询自己操作的安全status、`POST .../{id}/cancel`请求取消；不返回全Journal/凭据，也不能管理其他client。runtime-v1完整输出通过§7.3快照及export读取；普通协议只在已验保留期内提供原协议已持久结果，不暴露不可读取的内部Artifact引用冒充恢复。未提供字节级SSE恢复能力时不接受Last-Event-ID假装断点续流。

普通客户端断开不证明上游停止。route固定disconnectPolicy，首版普通外部生成请求为request-cancel：提出原cancel并继续核对来源和费用，已完成结果仍记录。协作runtime的202正常返回或事件订阅断开不自动取消原turn；等待caller窗口由冻结期限及续接策略管理，重连查询原状态。窗口过期发原cancel，源停止未知则保留claim/费用并提供核对入口，不能只因到期谎报槽位已释放。

客户端自动重试但不提供稳定key时，平台不能知道两次请求是否同一次意图，不宣称跨网络exactly-once。认证发布预览显示该限制；要求严格重试恢复的客户端必须通过稳定key/查询测试，否则仅发布相应有限兼容路径。桥/SDK内部生成重试必须关闭或证明仅未dispatch重试，失败不能靠换账号隐藏第二次上游接收。

API每次实际生成使用独立模型Operation和F08预留；没有聊天上下文的外部请求沿gateway原领域请求归属，不造parentPromptOperationId/session。runtime外层Operation绑定原Host/TaskRunTree和16槽位，内部不可观测生成/用量保持unknown；可观察明细与桥汇总标包含关系，唯一ledger不双计。隐藏内部费用无法满足硬费用上限时拒绝要求该保证的route，仍可按已批准次数/时间等可执行边界限制。

## 9. 错误映射、进程与安全边界

HTTP建立前返回协议对应错误外壳和安全code/message/requestId；已开始SSE后按该协议错误事件结束并记录原outcome，不再发送成功终态。客户端能解析的wire状态与原Operation状态分别记录。未知上游错误只保留脱敏诊断引用，不透传Authorization、auth文件、内网栈或完整输入。

| 条件 | HTTP/领域错误与准入结果 |
|---|---|
| client key缺失/错误；已认证但无route范围 | 401/403；模型接收0，不能提示无权账号名称 |
| 未发布/无权model ID；不支持路径或HTTP方法 | 安全404；方法不支持405；不自动映射默认模型 |
| Schema、必要签名、协议字段或能力不兼容 | 400/CapabilityUnsupported；保留字段定位，发送0，不静默删参 |
| key摘要冲突、失效续接/忙session、CAS变化 | 409/OperationConflict或明确continuation错误；原请求与结果保留 |
| runtime游标过期/epoch变化、export摘要或范围不符 | §7.2–7.3的410/409附快照定位，412/416拒绝错内容读取；不触发生成，权限错误不泄漏对象存在性 |
| 请求/缓冲/内容超限 | 413或开始流后的协议错误；核对实际发送边界 |
| 平台预算/并发/配额上限 | 429并提供可信Retry-After；上游未派发时0接收，不把费用未知当余额0 |
| 账号需重绑/来源不ready/桥不可用 | 503及auth-required/DependencyUnavailable安全原因；不弹出隐式全局登录 |
| 上游已发后429、断流、超时或取消未确认 | 保留实际上游错误/502/504和未知副作用/费用；禁止自动换候选重发 |

受管桥由Host以固定binary/argv/config摘要启动，独立受限配置和auth根、已批准loopback端口，启动握手绑定实例nonce/协议/进程claim。只收到HTTP200或某端口可连不能标ready；错误进程占端口时受阻，不连接它也不杀它。父runtime排空/停止、桥子进程/后代未知均沿原Host恢复规则，不由UI自己启动或回收进程。

来源进程与gateway-ingress监听是§3的两个明确target。直接API不启动假来源进程；本机监听可向多个已发布来源路由。启动监听的真实回执提供listenerRef、listenerInstanceId/listenerClaimId及逐协议baseUrls，迁移必须消费该回执并重核仍为同一实例，不根据配置的端口推算ready。停止一个source只关闭其新增准入并核对相关在途，不停止共享listener或其他来源。停止listener先关闭该实例的新HTTP准入，按冻结排空/取消策略处理其已接收操作及恢复窗口；既有操作继续可由UI/CLI原控制面查询/取消，不以关socket谎报所有上游停止。不得终止共享Host或不属该target的source/其他listener；重启同配置取得新运行身份，已发布配置不会因此变成历史claim。

client认证、Origin/Host验证、管理隔离和路由环按[模型§10.5](2026-12-05-model-configuration.md#105-调度冷却回环与loopback边界)。无Origin是原生客户端的合法形态但仍需key；有Origin必须命中明确允许值，null-origin/错误Host拒绝。CORS预检只答已批准方法/header/Origin，无凭据也不能因此执行模型或返回目录。

入站header经白名单重新构造，移除hop-by-hop及caller提供的上游Authorization/组织伪装/内部路由标记；trusted client身份来自Host认证，visited/hop字段由网关维护。重定向逐跳重新核对真实目的地/Egress和凭据可发送范围，不能把上游key带到另一host。日志仅记录身份引用、大小、时间、协议状态、operation关联和脱敏错误；请求/响应正文作为受控Artifact，默认诊断包不携带。

## 10. UI、CLI与双向迁移的完整流程

模型页增加“来源”与“提供给客户端”两个入口，共用现有配置/路由页组件。来源卡显示安装发现、认证身份、执行类型、健康/冷却、实测能力及剩余步骤；没有账号时允许看静态目录与做本地Schema测试，不能显示可生成绿灯。每个错误可定位原操作、相关配置revision及修复动作。

客户端兼容页按实际版本列普通API、原生tool ID的runtime与显式runtime-v1三列；普通客户端可选已验证native-tool-id路由，不能选择仅支持runtime-v1的route，API route仍可正常选择。工具执行者、原生旁路工具和隐藏费用限制在发布前可见，不到失败后才解释。

| 用户步骤 | 服务动作与可见结果 | 失败后可继续的位置 |
|---|---|---|
| 添加来源 | 选择有限发现结果或手工API；预览执行语义/来源范围/将读配置 | candidate过期可重新发现，已有草稿保留 |
| 绑定/认证 | 受控凭据输入或官方登录；明确使用外部登录引用还是隔离登录 | 原flow查询/取消/重新预览；不丢掉已核对配置 |
| 选择模型与测试 | 静态/已授权目录→model.manage draft保存引用source草稿的模型配置→取得configurationRef→按无秘密fixture/阶段/预算test | 分阶段证据与auth/协议/额度错误，未测试项仍未验证；source binding不能冒充configurationRef |
| 发布供ChipDeck使用 | update-source显式published→模型配置publish→角色/项目绑定；显示实际参数/来源 | CAS冲突保留草稿；在途旧请求保持原绑定 |
| 提供给一个客户端 | 预览gateway-ingress候选取得listenerRef→选择允许路由/协议/范围与client凭据→publish-client→执行start-bridge的gateway-ingress计划 | 配置已发布、监听已运行、客户端已加载分栏；实际baseUrls只取启动回执，端口冲突不自动换端口 |
| 预览客户端接入 | 精确目标文件/profile/env覆盖来源；隔离写入与实际CLI加载验证 | 显示不兼容字段、优先级覆盖、缺恢复材料；原配置不改 |
| 切换与回退 | 明确生产计划执行→实际短请求→恢复演练 | 原Migration/Cutover operation查询/恢复，冲突保持双方证据 |

CLI按同一动作顺序完成发现→typed bind-source preview/apply→必要的auth-start/status/目录→draft取得configurationRef→test→update-source published→按§2.1核对原配置/证据→模型publish。提供外部接入另做gateway-ingress预览取得listenerRef→publish-client→显式start-bridge执行该计划→核对真实baseUrls→迁移预览；直接API也可完整走通，不依赖任何Agent桥binary。纯发布不改变执行subject时不用为换revision重复探测；行为变化必须重核。凭据由Host受控入口写入，命令参数/JSON只给ref；浏览器步骤可给待完成指引并随后查询同op。GUI操作和CLI接力必须返回同binding/client/operation；禁用、取消、查看错误均可在来源页和原操作详情直接到达。

双向配置迁移沿模型§10.6、S14/S15以及[公共§14.1](2026-12-05-agent-platform-contracts.md#141-含秘密配置的可恢复前像)。含秘密原配置使用受保护前像引用，普通可移植备份/manifest只保存引用与摘要；首次写前验证能恢复，凭据不可用/撤权时不伪造逐字节恢复。真实CLI加载须核实际cwd/profile/配置层级/环境覆盖后的有效endpoint/model/认证来源，不能仅证明文件可解析。

配置写入完成不自动重启所有Agent，不切换未选客户端。停止桥前展示仍依赖它的client与活动/unknown请求；先迁移/解绑明确范围再停服务，不能留下一个表面成功但实际不可达的地址。动态凭据刷新权与usage权威随S15明确交接，文件恢复与服务接管分别留证。

## 11. 文件、测试与验收归属

实现只增加原包内文件，contracts/models由S01原owner接收S03/S04类型增量。文档合同写入原`docs/contracts/model-provider-v1.md`的桥/入站章节，避免两个相互漂移的ModelProvider定义；四协议parser/终态仍在原providers中复用。

| 原任务/位置 | 本专项落实内容 | 最低测试入口与既有AP |
|---|---|---|
| S01 contracts/models、providers及原protocols.test.ts | ingress schema、参数映射、矩阵与完整响应复用 | 四协议同协议正常/跨协议拒绝、流与nonstream、必要字段保真；AP09.02/.07/.08 |
| S02 credentials.ts及原Host凭据/egress | AuthFlow秘密材料、credential refresh串行/CAS、实际控制面目的地、client认证 | 原egress/network-profile加错回调、撤权、轮换、日志扫描；AP09.03/.06/.08、AP19.06 |
| S03 bridge/{discovery,config,auth,process,runtime-adapter}.ts | manifest/candidate/binding、typed动作、真实runtime停驻/结果及Host身份 | 原bridge-discovery/bridge-runtime；新增bridge-auth.test.ts；AP09.01/.02/.03/.08、AP22.01/.02 |
| S03 bridge/{ingress,continuation}.ts | HTTP路由、client request关联、runtime续接；调用原Journal不建私有账本 | 新增bridge-ingress.test.ts、bridge-continuation.test.ts并登记S03套件；AP09.02/.08/.09、AP02.05 |
| S04 原routing/config/health/usage/budget-adapter | GatewayClientBinding/Route、alias发布、目录scope、幂等准入和唯一ledger | 原bridge-routing/routing-budget追加跨client/重试/alias/迟到usage；AP09.04/.05/.09、AP19.06 |
| S11/S14/S15 原migration和客户端写入适配 | 双向原生配置/优先级/受保护前像/切换恢复 | 原isolated-import/cutover；AP10.02/.03/.05/.06、LEG-04/05/06 |
| 原模型UI/F11命令贡献 | 本文动作与可操作流程、绑定/认证/健康分栏、CLI接力 | S03/S04 UI和CLI同op回执/取消/恢复；AP12.01/.02/.08、AP22.01–.03 |

S03-A交付发现、typed绑定/认证、API ingress及普通external-client工具回合；S04-A直连与路由可先使用这些公共Schema。S03-B在S10-A接口已交接后交付runtime进程、platform工具接力和显式外部caller续接，S04-B按两类来源分别接实际证据。子交付仍沿原条件依赖表，不以新文件存在提前关闭S03/S04整包。

必需正常例为：通用API原生客户端完整两轮工具；同品牌两个来源同名模型稳定命中各自route；Codex/Claude/Gemini各自选择一个合法且已核对的来源路径完成真实短文本/工具/取消/失效恢复；原生tool ID及runtime-v1分别完成runtime停驻→external-client结果→同turn继续，以及platform工具仅执行一次。显式入口含Gemini顶层模型ID正常例与正文/顶层冲突零派发；source草稿→update-source发布→模型发布的UI/CLI两条链均可完成。真实来源条件不足时夹具验证合同，真实项保留受阻，不用另一来源代验。

本轮补齐的必需子场景：零Agent binary的direct API从source草稿、模型draft/test到发布、启监听并取得真实baseUrls可达；纯发布复用执行subject证据，disable后所有历史ref零新派发；source/config/route各自合法但彼此错配仍拒绝。两来源共用listener，停一个source另一个正常，停listener不假称上游全停。T1工具完成后T2携完整历史进入fresh session，同client两段会话不串、旧工具执行数0；Messages停驻usage未知组合发布前受阻，可省略usage的已验协议正常通过。以上归AP09.01/.02/.04/.07/.08、AP19.06、AP22.01。

AP09.02/.08与AP02.05另验证合法256KiB参数批次加外壳超过单event容量时，manifest→分块export→完整校验→执行→continue成功；在pending batch期间事件过期、读取跨UTF-8边界、读完后新事件到达、重复查询/续接、Host重启及B1已接受后进入B2分别恢复原事实。缺块/混水位/摘要错误/错client或generation/超range/读取撤权/已取消token均不执行；快照读取不延长等待、不开新turn、不重复工具，真实外部客户端仅按实际回执证明其执行次数。

必需反例包括：发现混合秘密文件零读取；A登录取消后旧回调到达B；两binding同时刷新同credential；alias切换后同key查询；同key异正文、跨client偷用key；无key相同正文确为两次；工具执行者混淆、Gemini permission-only/Claude allow绕过；原生ID跨client/route/turn或缺集合拒绝、alias变更仍回原turn、换key重复结果不二次交付、不同摘要冲突、重启映射丢失/ACK未知不重放；HTTP断线但上游已收费；隐藏重试；反代回环；原文件并发变化/密钥不可解密的恢复。分别断言发送/执行次数、来源身份、持久结果和unknown费用，不能只断言返回一个错误字符串。

证据记录实际client/CLI/SDK/adapter/协议版本、绑定与配置摘要、输入fixture、上游接收/工具计数、时序、原operation和回执/取消/费用。协议fixture、真实进程、原生客户端、真实账号、生产迁移各自标注；本文件与静态检查不改变AP状态。

</details>
