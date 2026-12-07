# 本机配置迁移、产品替代与真实验收

用户要求：继续完善并替代 New API、CC Switch、Clash Verge 与火绒日常功能；火绒采用 Windows Defender 引擎，统一查杀、防火墙及系统工具。将本机 New API 和 CC Switch 的配置全部迁入后验证，并完成 Chrome 中公益站签到。允许并行 subagent；沿用隔离开发、三方合并。用户要求参考 GitHub 开源项目，按真实协议和本机数据实现。

工作副本 `agent-launcher-replacement-20261204`，快照 `../tmp/replacement-baseline-20261204`。本轮不把先前的模拟测试当成真实产品验收；每项记录源码版本、目标、执行动作、结果、失败和未覆盖项。默认保留原服务、数据库、客户端和代理配置；目标使用新目录，可核对与回滚。

## 并行所有权

- gateway_completion：New API 认证、用户与令牌、模型授权、持久额度、管理接口/窗口，以及本机 New API 数据迁移。真实来源 `~/.new-api-local/new-api.db`，已只读盘点168渠道、15令牌、1用户。复杂覆盖规则必须保留且逐项核对，不能静默降级。
- workbench_completion：Clash 核心、控制器、配置/订阅/策略/DNS/连接/日志、独立 ProxyCenterWindow 与 Verge 迁移；实际 mihomo v1.19.33 独立端口验证，不抢占当前核心。
- client_completion：Defender 安全中心与防火墙事务，随后 CC Switch 迁移。真实 `~/.cc-switch/cc-switch.db` 已只读盘点85 Provider、10 MCP、2 prompts、84 skills；保真加密归档和可使用配置分别核对。
- 主代理：WindowsSqlite只读快照、Chrome公益站签到、签到协议扩展、UI/测试入口、生产数据根、开源参考、统一测试与三方合并。

## 参考及实现边界

- CC Switch：`farion1231/cc-switch`，MIT，已读取固定版本 schema/provider定义；本机3.18.0有扩展客户端字段，按本机实际结构保留。
- New API：`QuantumNous/new-api`，网关lane核对渠道/令牌/计费语义。
- Clash Verge Rev / mihomo：`clash-verge-rev/clash-verge-rev` 与 `MetaCubeX/mihomo`，代理lane核对增强链和控制器接口。
- 签到：`qixing-jk/all-api-hub`（AGPL-3.0，仅参考协议与测试思路，不直接复制代码）、`BingLi37/checkin-panel`、`Ginkgoooo/newapi-auto-checkin`（MIT）。参考仓库固定SHA/路径记录在 `artifacts/replacement-20261204/references/`。
- 查杀：Windows Defender官方命令及状态语义；不声称自研病毒库、驱动或保护已启用。

“完整替代”需要逐项功能等价、真实配置迁移、真实运行及恢复验证；仅归档、不支持的渠道转换、未执行的管理员变更与未通过的扫描都明确记录。Chrome已读取站点候选和当前页面，站点显示已签到可证明状态，登录成功或余额页面出现不能冒充新签到成功。需验证码或过期登录时等待用户操作，不反复提交。

## 已发现的实际环境条件

- Chrome默认配置的书签文件存在但未含URL书签；根据与公益/API相关的历史标题读取了站点候选，未复制Cookie、密码或整库。
- 星驰API当前页面显示“今日已签到”，未重复提交。
- 本机Defender状态为Not running；正常临时文件的检测扫描退出2/0x80004005，记录受阻，不自动切换系统防护设置。
- New API本机监听3002，原数据库约350MiB；CC Switch库约356MiB。请求历史不是运行配置，单独保留，不将数十万日志加载到桌面配置JSON。
