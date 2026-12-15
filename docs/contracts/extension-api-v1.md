# ChipDeck v1 合同协商

本页只描述F04的协议基础。插件安装/隔离、真实升级与兼容停止处理分别由S06/S15实现，类型存在不代表插件能力可用。

## Hook 协议 1.0.0

`chipdeck.hook.definition` 与 `chipdeck.hook.invocation` 分别协商 `HookDefinition` 和 `HookInvocation`。两者使用独立的 [hooks.json](../../packages/contracts/schemas/hooks.json)，引用现有 `envelopes.json`。两个 bundle-v1 摘要由 [双端兼容样本](../../tests/platform/contracts/scenarios/compatibility.json) 固定。旧端缺少任意必需项时拒绝协商。可选项按精确交集保留，未协商的 Hook 不可用。

首版 matcher 仅接受 `{"kind":"exact-event"}`，精确匹配定义中的单个事件。Hook ID 与能力名采用小写点分名称。Hook 版本为正整数，来源引用仍使用原有字符串版本。来源至少一项，按 ID 去重。权限上限可为空，禁止通配符和重复项。上限与来源各最多 64 项。超时毫秒数和并发上限均为正的 32 位有符号整数，运行时还须受宿主策略限制。

`task.preflight` 和 `tool.before` 的 `succeeded` 只允许 `allow`、`require-approval` 或 `defer`，`denied` 只对应 `deny`。其余五种事件成功时只允许 `observe`。排队、执行中、失败、超时、取消和未知状态都禁止携带结果。调用只携带载荷引用和字符串权限水位，不能附加授权、脚本或原始参数。

对已解码记录，TypeScript 的 `checkHookBinding` 在新派发前拒绝非排队调用（`OperationConflict`）、定义 ID、版本、摘要、事件、操作 ID、事件修订号或权限水位不符（`HookBindingStale`）和权限扩大（`PermissionDenied`）。调用方须从权威服务取得当前操作、事件修订号、授权与定义。`HookBindingStale` 是本地诊断，未纳入旧版 `OperationErrorCode`；跨端返回须另行协商或映射。此检查不执行 Hook，也不产生准入许可。隔离执行、按原操作查询或取消、回执去重和任务交接仍由 S06、F09、S10 联调验收。

`ApiContractRef`固定`id/apiVersion/schemaId/schemaDigest`。schema使用bundle-v1身份：对根定义递归可达的schema文件逐个计算原字节SHA256，按文件名序生成`{rootContract,files:[{path,sha256}]}`，再以JCS UTF-8计算manifest摘要。schema文件通过Git属性保留原字节；引用文件改变必须改变合同摘要，无关文件不影响该闭包。发布后不原地修改同一id/version的定义。

BootstrapHello使用独立首版schema，包含支持的protocol majors、requiredContracts/optionalContracts、产品/Pi/Host版本、运行manifest及扩展manifest摘要。协商选择精确交集，必需项缺失或摘要不符报CapabilityNegotiationFailed；可选缺项只能变为不可用。结果冻结双方hello摘要与negotiationDigest，新控制请求携带并核对同一摘要。协议校验不能替代连接认证或当前权限。

旧操作的status/cancel必须仍有明确兼容合同，缺失时拒绝升级激活。未知事件不得解除busy、批准工具、释放资源或报告成功，接收器转stale并取可理解的快照。尚无已发布平台前版，本轮旧新schema样本仅证明严格拒绝和交集规则，不伪称已有版本升级通过。

扩展贡献沿原服务owner登记。外部扩展不直接导入主进程，不因合同兼容获得设备或凭据权限；未实现、平台不支持或资源不可用均使用对应状态，不能返回available。完整平台边界见[公共§23](../superpowers/specs/2026-12-05-agent-platform-contracts.md#23-可升级接口扩展点与兼容生命周期)，验证入口和数据规则见[协议实现](agent-platform-v1.md)。
