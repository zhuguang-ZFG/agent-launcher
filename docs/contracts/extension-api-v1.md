# ChipDeck v1 合同协商

本页只描述F04的协议基础。插件安装/隔离、真实升级与兼容停止处理分别由S06/S15实现，类型存在不代表插件能力可用。

`ApiContractRef`固定`id/apiVersion/schemaId/schemaDigest`。schema使用bundle-v1身份：对根定义递归可达的schema文件逐个计算原字节SHA256，按文件名序生成`{rootContract,files:[{path,sha256}]}`，再以JCS UTF-8计算manifest摘要。schema文件通过Git属性保留原字节；引用文件改变必须改变合同摘要，无关文件不影响该闭包。发布后不原地修改同一id/version的定义。

BootstrapHello使用独立首版schema，包含支持的protocol majors、requiredContracts/optionalContracts、产品/Pi/Host版本、运行manifest及扩展manifest摘要。协商选择精确交集，必需项缺失或摘要不符报CapabilityNegotiationFailed；可选缺项只能变为不可用。结果冻结双方hello摘要与negotiationDigest，新控制请求携带并核对同一摘要。协议校验不能替代连接认证或当前权限。

旧操作的status/cancel必须仍有明确兼容合同，缺失时拒绝升级激活。未知事件不得解除busy、批准工具、释放资源或报告成功，接收器转stale并取可理解的快照。尚无已发布平台前版，本轮旧新schema样本仅证明严格拒绝和交集规则，不伪称已有版本升级通过。

扩展贡献沿原服务owner登记。外部扩展不直接导入主进程，不因合同兼容获得设备或凭据权限；未实现、平台不支持或资源不可用均使用对应状态，不能返回available。完整平台边界见[公共§23](../superpowers/specs/2026-12-05-agent-platform-contracts.md#23-可升级接口扩展点与兼容生命周期)，验证入口和数据规则见[协议实现](agent-platform-v1.md)。
