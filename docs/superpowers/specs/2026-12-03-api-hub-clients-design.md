# 账号网关第二阶段：Claude Code 配置切换与 Anthropic 转发

2026-12-03 用户要求继续下一步，并确认 CCS 同时用于 API 配置切换与订阅转发。沿用先详细 spec、再并行 subagent 的授权。本阶段交付可恢复的 Claude Code API 配置切换和本机 Anthropic 原生代理；已有订阅代理可作为上游，独立订阅 OAuth 登录/刷新及 Codex 配置迁移另行实施。现有 CCS / New API 不卸载，开发和测试不读取或修改真实客户端认证文件。

## 决策与用户流程

全局配置修改比会话级环境注入更适合现有启动流程：客户端重启后使用所选配置，启动器无需把密钥塞进 Agent 参数、任务快照或 Worker 日志。仅注入进程环境不能保证覆盖 Claude settings 的旧值。单独维护订阅 OAuth 会扩大本阶段范围，先允许配置既有订阅代理地址与访问密钥。

“账号与网关”增加“客户端接入”页：添加/编辑/删除具名 Claude Code 配置，来源选“本机聚合”或“自定义 API / 已有订阅代理”；选择模型和 bearer / api-key 认证。自定义密钥 PasswordBox 输入，留空编辑保留，加密存储。本机配置不保存密钥副本，每次预览从当前网关配置取得地址、密钥和模型，要求网关运行且 Anthropic 模型映射存在。

目标为明确显示的 Claude 配置目录中的 settings.json；默认尊重 CLAUDE_CONFIG_DIR，否则使用用户目录下 .claude。用户可指定目录；UI 不因打开页面就读取客户端配置。点击“预览应用”才读取目标并显示路径、将覆盖的字段、密钥已隐藏、备份/恢复语义。确认应用才写入，预览取消不写。程序本轮验证只在临时目录操作。客户端自身读取 API key 需要目标 settings.json 含明文凭据；界面明确说明，启动器自己的配置和备份保持 DPAPI 加密。

同一目标支持连续切换多个配置，始终保留第一次接管前的原始字节；点击“恢复原配置”恢复该基线，原来没有文件则移除仅由本工具创建且未改动的文件。运行中的客户端不强制重启；用户重启后用 /status 确认。项目/managed 配置或进程变量的更高优先级冲突不宣称已消除，不修改管理员策略。

## 数据与接口

- Core 新增 HubClientProfile：Id、Name、UseLocalGateway、BaseUrl、EncryptedApiKey、Model、AuthMode（bearer/api-key）；Copy 与 Validate。自定义配置要求 HTTPS 或 loopback HTTP；BaseUrl 不接受结尾 /v1 或 /v1/messages，防止 SDK 再拼路径；本机来源不接受残留自定义 URL/key。名称最多80，模型最多160且无控制字符；密钥密文同既有32768限制。
- Core HubClientConnection 为普通 sealed class（不用会输出 secret 的 record），BaseUrl、ApiKey、Model、AuthMode；Validate 约束可打印非空ASCII密钥（最多8192）、合法地址/模型/认证方式。仅在转换过程内存中使用。
- ApiHubState schema 升为2，ClientProfiles最多128项，唯一非空Id；旧 schema1 显式迁移默认空列表及 openai/bearer 上游。schema2要求新字段存在，未知版本和损坏拒绝覆盖；旧版程序因版本不同拒绝写入，避免静默丢新字段。
- HubUpstream 增加 Protocol=openai/anthropic（默认openai）、AuthMode=bearer/api-key（默认bearer，openai只允许bearer）。Copy、校验、持久化和 UI 同步。
- Windows ApiHubClaudeSettings.Apply(byte[]? current, HubClientConnection connection) -> byte[]：纯字节转换；无磁盘/网络。
- Windows ApiHubClientConfiguration(root, settingsPath)：Preview(connection) -> HubClientConfigPreview；Apply(preview)；Inspect() -> HubClientConfigStatus；Restore()。预览/状态类型由此模块定义，公开只含 SettingsPath、Summary 等脱敏元数据，内部保存前后字节和指纹；状态包含 State、Message、CanRestore。root为启动器独立事务目录，settingsPath为明确固定的目标settings.json。

## Claude 配置转换

严格UTF8 JSON对象，上限1MiB、深度32；拒绝递归重复键、注释、尾逗号、env非对象、无效凭据/地址。保留未知字段的JSON语义。写env.ANTHROPIC_BASE_URL、所选ANTHROPIC_AUTH_TOKEN或ANTHROPIC_API_KEY；另一认证键设空串，防止旧shell值重新生效。设置ANTHROPIC_MODEL与三个ANTHROPIC_DEFAULT_HAIKU/SONNET/OPUS_MODEL为所选模型，并设置顶层model，使原先的别名配置不指向其他网关。清空CLAUDE_CODE_OAUTH_TOKEN、ANTHROPIC_CUSTOM_HEADERS，provider选择开关CLAUDE_CODE_USE_BEDROCK、CLAUDE_CODE_USE_VERTEX、CLAUDE_CODE_USE_FOUNDRY、CLAUDE_CODE_USE_ANTHROPIC_AWS、CLAUDE_CODE_USE_ANTHROPIC_GOOGLE_CLOUD置0。预览明确列出这些变化。保留apiKeyHelper、permissions、hooks等；发现forceLoginMethod/forceLoginOrgUUID/forceLoginGatewayUrl配置拒绝并提示不能覆盖登录策略。

## 单文件事务与恢复

预览零写入，绑定目标绝对路径、存在状态、原始SHA256与事务记录指纹。应用在目标派生跨进程mutex下重新校验；不一致拒绝。固定每目标一个事务记录，DPAPI保护原始字节、事务状态及中断恢复所需敏感载荷，外层状态必须与加密状态一致。原子记录 Prepared 后才替换文件；文件替换原子，随后记录 Applied。连续切换保留最初基线，Prepared同时记录切换前和期望切换后的hash。旧事务异常/未完成阻止继续应用。

Inspect只检查，不自动恢复。Prepared状态只有当前文件匹配已记录before或after时可恢复；Applied仅匹配after时可恢复。Restore验证路径/所有密文/版本/指纹后恢复最初字节（含BOM、换行）或原来的不存在状态，先记录Restoring，完成后记录Restored。已恢复的配置允许用户编辑后开始新一轮切换，以新文件为基线。恢复过程同样需记录期望基线hash，使进程在恢复后记录前退出可重复确认，不能把外部修改当成功。外部修改、损坏/未来记录、缺主留备、DPAPI失效、目标或父路径重解析点、超大文件均保留证据并拒绝写。禁止明文临时备份；应用目标的临时写文件仅为原子替换所需，失败清理自身临时文件。任何错误不回显配置内容/密钥。

## Anthropic 原生代理

新增 POST /v1/messages、/v1/messages/count_tokens；支持无query或精确?beta=true。不同协议的相同模型别名分别路由，仅同协议第一个启用上游生效，不能跨协议fallback。只替换顶层model；system/tools/thinking/图片/未知字段以及成功JSON/SSE原字节保留。count_tokens不要求max_tokens。

Anthropic本机认证允许x-api-key或Authorization: Bearer；两者同时存在要求都匹配本机key。上游按保存的AuthMode重新构造唯一认证header；不转发客户端认证、Cookie或其他私有headers。anthropic-version必需、合法日期格式，透传不硬编码旧版本；anthropic-beta可选，有长度/字符限制。只Anthropic端点转发这两个头。

客户端Anthropic基址为http://127.0.0.1:port（无/v1）；OpenAI保持/v1。上游基址允许带/v1并确保只拼一次。本机/v1/models仅列OpenAI模型。保留原16并发、请求8MiB、响应64MiB、超时/取消/流式限制；非2xx错误保留状态并产生脱敏的Anthropic error信封，流开始后异常关闭连接不伪造完成；绝不重放或自动切站。

## 验收

- H05：旧配置迁移、新字段严格检查、未知协议拒绝、同名模型协议隔离、两种鉴权/冲突、版本/beta、count_tokens、原生SSE/非流式、错误脱敏、无重放及既有OpenAI回归。
- H06：Claude严格JSON/未知字段保留/认证清除/模型映射/政策拒绝，预览零写、原始字节与缺失恢复、连续切换保留基线、过期预览与外部编辑、Prepared/恢复中断、密文损坏、路径重解析点、所有本工具持久化记录无明文secret。
- H07：WPF配置CRUD、密码遮蔽、来源切换校验、预览/应用/恢复实际临时文件闭环、本机未启动/无Anthropic映射拒绝、截图。测试不能写真实Claude/Codex目录或请求付费模型。

Windows x64、.NET8 SDK 8.0.419、BCL/WPF，零第三方NuGet；Core无IO；构建串行、warnings-as-errors。测试调用既有隔离守卫，必要完整门禁及生产预览；实测写IMPLEMENTATION。不开启真实客户端推理，不提交/发布/更改桌面选包。

## 协议研究依据

Claude官方文档 llm-gateway-connect、env-vars、settings（Context7 /websites/code_claude）；Anthropic官方SDK固定1922395ad21c10fe0a259479411901e3a1be1a95与v0.75.0，核实header、URL拼接和beta=true。Codex官方rust-v0.173.0命名profile与旧格式变化是后续独立规格的依据，本阶段不编辑Codex文件。参考公开契约独立实现，不复制外部项目代码。
