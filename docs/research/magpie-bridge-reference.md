# Magpie：跨Agent模型来源与本地网关参考

2026-12-05。状态：**source-review-only**。本轮读取公开文档和固定提交的源码片段；未clone、安装、启动Magpie/插件，未读取本机任何Agent账号、登录文件或密钥，未发模型请求。用途是完善[模型配置规格§10](../superpowers/specs/2026-12-05-model-configuration.md#10-自动发现其他agent来源与受控反代)，不代表已集成或验证真实来源。

## 固定研究输入

| 项目 | 固定提交与实际许可证 |
|---|---|
| [yetone/magpie](https://github.com/yetone/magpie/tree/d71fd6055c8dba639b7310c95191026b863c5019) | `d71fd6055c8dba639b7310c95191026b863c5019`；根LICENSE全文为MIT，Copyright (c) 2026 yetone；LICENSE SHA-256 `79d2c8444715d4bc453ec4f8a0aaf2051a4c1ee5ac08f5bd2e5848aef87c7572` |
| [magpie-community/plugins](https://github.com/magpie-community/plugins/tree/c648f641720e910bcb8a0691757c58d708ba20e2) | `c648f641720e910bcb8a0691757c58d708ba20e2`；根LICENSE全文为MIT，Copyright (c) 2026 magpie-community contributors；LICENSE SHA-256 `5e8730b694ba31696dd68d693f8bf5e2c75f7e40fd5f6fbc3f067cf9490b24fb` |

Context7已查询`/yetone/magpie`当前文档，返回本地网关四协议、agent配置写入、provider native路由及插件接入说明；其main链接用于发现，不代替上表固定SHA。当前GitHub连接器认证不可用，本轮使用公开GitHub API确认仓库/提交/目录树，再从固定raw路径取文件。28个本地研究文件及字节/hash清单位于`artifacts/magpie-reference-20261205/source-manifest.json`；源码只放研究artifact，没有进入vendor或运行路径。

根MIT允许按条款复制、修改、再分发相应代码，必须保留版权/许可；这不证明每个第三方依赖、插件附带资源或被调用厂商服务均可再分发/通用使用。社区ZCode `0.1.78`、WorkBuddy `0.2.54`的package.json标MIT，另实际读取Copilot包独立MIT LICENSE；未逐一审完所有插件代码和依赖，不能将整个插件目录标“可直接全量移植”。

## 已核对的机制与可迁移边界

以下“已读”限定README及所列实现的相关段落，不表示完整仓库审计。大文件仅阅读涉及职责/转换/重试的片段。

| 机制与固定源码 | 实际发现 | ChipDeck采用与限制 |
|---|---|---|
| [README](https://github.com/yetone/magpie/blob/d71fd6055c8dba639b7310c95191026b863c5019/README.md)、[go.mod](https://github.com/yetone/magpie/blob/d71fd6055c8dba639b7310c95191026b863c5019/go.mod) | 本地`127.0.0.1:3425`网关，OpenAI Chat/Responses、Anthropic Messages、Gemini转换；订阅/API key/本地模型、账号池和外部Agent模型配置。核心Go `1.26.8`，含Wails依赖；README称插件由Bun运行且首次需要时下载 | 可借鉴来源/客户端分离、统一目录和实际绑定预览。保持Pi+TypeScript+C#架构，不因参考直接引入Go/Bun/Wails整套产品；端口/下载/运行依赖由本平台计划控制 |
| [provider/discovery.go](https://github.com/yetone/magpie/blob/d71fd6055c8dba639b7310c95191026b863c5019/internal/provider/discovery.go)、[import_codex.go](https://github.com/yetone/magpie/blob/d71fd6055c8dba639b7310c95191026b863c5019/internal/provider/import_codex.go) | README明说发现订阅会读取Claude/Codex登录文件和Keychain；discovery提供总开关和读取门。Codex导入解析provider/profile/model，并处理`experimental_bearer_token`及headers，跳过名为magpie的自指provider | 概念可借鉴，但不能直接用于自动扫描：默认仅非秘密元数据，秘密引用在具体来源授权后由Host取得。发现、登录、生成探测、原配置写入独立；仅provider名字排除不足以防环 |
| [agent/agent.go](https://github.com/yetone/magpie/blob/d71fd6055c8dba639b7310c95191026b863c5019/internal/agent/agent.go) | Agent描述包含配置字段、模型目录同步、Unwire/Restore/Join等能力，注释区分连接与未连接客户端、恢复原endpoint/provider/model | 可用于客户端适配器能力矩阵和恢复设计；ChipDeck必须按目标文件CAS/摘要/批准/原始字节恢复，并保留后续用户修改，不全局自动改所有Agent |
| [gateway/ir.go](https://github.com/yetone/magpie/blob/d71fd6055c8dba639b7310c95191026b863c5019/internal/gateway/ir.go)、[chat_call_ids.go](https://github.com/yetone/magpie/blob/d71fd6055c8dba639b7310c95191026b863c5019/internal/gateway/chat_call_ids.go)、[accept_as_sent.go](https://github.com/yetone/magpie/blob/d71fd6055c8dba639b7310c95191026b863c5019/internal/gateway/accept_as_sent.go) | 统一Part含文本/媒体/工具/结果/思考，保存来源签名/opaque reasoning；工具缺ID有修补逻辑，部分后续无ID结果按调用顺序配对；转发与转换的Accept语义分开 | 可参考IR及协议差异fixture。工具关联歧义不得猜；需要的模态/签名无法转换则明确不兼容，不能静默删除或把文本降级当等价。协议身份头不应被用于伪装接入授权 |
| [gateway/claude_subscription.go](https://github.com/yetone/magpie/blob/d71fd6055c8dba639b7310c95191026b863c5019/internal/gateway/claude_subscription.go) | 文件头与类型描述明确使用真实Claude Code二进制、持续会话和MCP helper：工具调用停驻，外部caller下轮工具结果唤醒同一turn；有取消/rewind和后续续用策略 | **属于agent-runtime语义**。HTTP接口外观不能把它算成纯API转发；要有Host托管/槽位、来源会话与工具ID映射、权限/上下文边界、真实取消与未知恢复。不能照搬rewind/resend作为已撤销外部副作用或退款证明 |
| [gateway/fallback.go](https://github.com/yetone/magpie/blob/d71fd6055c8dba639b7310c95191026b863c5019/internal/gateway/fallback.go)、[provider/signin_revoked.go](https://github.com/yetone/magpie/blob/d71fd6055c8dba639b7310c95191026b863c5019/internal/provider/signin_revoked.go) | fallback文件头说明在尚未向caller输出回复时可换候选，账号优先于其他模型；有冷却与拒绝账号记录，撤销token与过期区分 | 借鉴健康/冷却/撤销原因；不采用“未向caller输出即可重试”。本平台要求可证明正文未发上游才切换，已提交/未知保留同op与未结费用；隐藏重试不能关闭的桥不能标满足严格边界 |
| [provider/remote_self.go](https://github.com/yetone/magpie/blob/d71fd6055c8dba639b7310c95191026b863c5019/internal/provider/remote_self.go) | 通过目录的magpie_via/Self识别远端实为自身并持久排除；代码/注释包含KeepSelf“Use it anyway”，读取自指记录失败时暂按无记录处理 | 可借鉴路线来源证据与机器局部事实；ChipDeck联合规范endpoint/真实监听进程/路由图/hop核验，已证实自指或A→B→A不提供强制继续；外部via只作自报证据，不能单独证明无环 |
| [gateway/cors.go](https://github.com/yetone/magpie/blob/d71fd6055c8dba639b7310c95191026b863c5019/internal/gateway/cors.go) | 已读Origin/null-origin/localhost子域与浏览器页面校验；注释明确loopback无Origin的Agent调用可免key，另有特定app-origin例外 | 借鉴浏览器本地网关风险用例，但本平台loopback仍需受控client key/调用身份，管理与推理隔离，无Origin不能作为免认证理由；不复制应用Origin例外 |
| [community README](https://github.com/magpie-community/plugins/blob/c648f641720e910bcb8a0691757c58d708ba20e2/README.md)、[ZCode package](https://github.com/magpie-community/plugins/blob/c648f641720e910bcb8a0691757c58d708ba20e2/packages/zcode/package.json)、[WorkBuddy package](https://github.com/magpie-community/plugins/blob/c648f641720e910bcb8a0691757c58d708ba20e2/packages/workbuddy/package.json) | README列provider插件、ACP/TUI来源与真实进程池等不同方式；Antigravity项注明对新用户撤回并指向agy-cli。ZCode描述包含daily gift claims，其他条目也包含签到/本地登录导入 | 插件集合是逐来源研究候选，不是全部可用承诺。用户已移出的签到/领取权益不引入；源码MIT与厂商账号资格分别核对。动态模型表/认证适配必须固定版本和真实证据；未运行任何插件 |

另下载的`loop_guard.go`处理模型输出重复循环，`loops.go`处理网关后台goroutine生命周期；**它们不是网络代理自指检测**，不能凭文件名把这两项当防A→B→A证据。下载不等于采用。

## 与既有计划的重合及本次最小补充

既有S01/S02/S03/S04已经覆盖四协议、独立桥、CredentialRef、账号刷新、目录/流/工具/取消、单一调度owner、费用未知、Egress和真实来源验收；§5已有比Magpie更严格的已提交不重放边界，因此不用新增模型网关任务包。

本次补齐五项具体断点：只读发现与授权绑定分层；API与真实Agent运行时判别；来源scope与客户端scope交集；网络自指/本机监听与客户端认证；按目标Agent预览和回滚的双向接入。落到[模型规格§10](../superpowers/specs/2026-12-05-model-configuration.md#10-自动发现其他agent来源与受控反代)，root将相应子场景同步S03/S04与验收。

| 既有责任 | 增量证据 |
|---|---|
| AP09.01/.02/.07/.08；S01/S03 | 发现零secret/网络/原文件写入；受控绑定；四协议真实工具/取消；runtime桥保留来源会话/Host权限，不假充API |
| AP09.03/.06、AP19.06；S02/S03 | 唯一刷新者、撤权/scope继承、loopback客户端/管理隔离及真实外发判定 |
| AP09.04/.05/.09；S04 | 路由环拒绝、账号冷却/熔断、正文已发后请求数仍1、usage未知不释放/填0、下游隐藏重试不可冒充符合 |
| AP10.02/.03/.05/.06、LEG-04/05；S11/S14/S15 | 精确目标Agent配置隔离验证/预览/切换/原操作恢复/回滚，未选Agent零变更，原字段/用户新修改/撤权保留 |

建议先验证一个明确支持的API桥来源和一个明确支持的agent-runtime来源，各自使用隔离配置及已授权无秘密fixture完成stream→tool→cancel→失效恢复；所需真实账号未提供时只做fixture并保留受阻状态。不要为了证明自动发现就扫描本机现有登录或发收费“试探”。没有满足范围/许可/不重放的来源时，该适配器保持未支持，其他已验证来源可独立交付。
