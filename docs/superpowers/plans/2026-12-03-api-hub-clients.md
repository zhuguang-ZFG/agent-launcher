# Claude Code 配置与 Anthropic 网关 Implementation Plan

> **For agentic workers:** Use superpowers:subagent-driven-development / dispatching-parallel-agents within the user's existing parallel implementation authorization. Do not commit or publish.

**Goal:** 可恢复地切换Claude Code API配置，连接本机或已有订阅代理，新增本机Anthropic协议。
**Architecture:** Core定义纯模型；Windows分别负责配置转换、原子事务与网络；App整合第四页签。各worker只写所属文件，主代理统一schema与UI及最终构建。
**Tech Stack:** .NET8 SDK8.0.419、Windows x64、C#、BCL/WPF。
**Spec:** docs/superpowers/specs/2026-12-03-api-hub-clients-design.md

## Global Constraints

- Core无磁盘/进程/网络；零第三方NuGet；nullable/warnings-as-errors。
- 只在隔离临时目录和本机假上游测试，不读取/修改真实客户端配置。
- 结构化参数、密钥不写普通配置/日志/argv；客户端目标明文凭据由用户应用操作明确告知。
- 多人共享工作区，不回滚他人改动；共享build串行，独立测试harness可使用各自obj目录。

## Task 1 — 格式与模型（hub_protocols）

Files: Core/ApiHubClientProfiles.cs、Windows/ApiHubClaudeSettings.cs、tests/AgentLauncher.Tests/ApiHubClaudeSettingsChecks.cs。
Interfaces: HubClientProfile/HubClientConnection字段与spec一致；ApiHubClaudeSettings.Apply(byte[]? current, HubClientConnection connection)->byte[]；tests.Run(Action<string,Action> test)。

- [x] 写失败测试：严格UTF8/递归重复键/env结构、保留hooks/permissions、旧认证清空、单模型三个别名、forceLogin策略拒绝。
- [x] 使用纯BCL JsonDocument逐层检查，再JsonNode变更固定字段；异常文字不含输入值。先观察红灯，再实现，运行独立harness。

## Task 2 — 事务（hub_browser）

Files: Windows/ApiHubClientConfiguration.cs、tests/AgentLauncher.Tests/ApiHubClientConfigurationChecks.cs。
Interfaces: ApiHubClientConfiguration(root,settingsPath).Preview(connection)/Apply(preview)/Inspect()/Restore()；安全preview/status由模块定义，测试Run(Action<string,Action> test)。

- [x] 先测预览零写、apply/restore字节、缺失文件、连续切换、过期预览、外部修改冲突。
- [x] 实现跨进程mutex + DPAPI字节载荷 + 原子Prepared/Applied/Restored记录，受限路径且拒绝reparse。
- [x] 测试中断状态、恢复中断、DPAPI损坏/未来schema/备份残留与失败原件保留；使用独立harness记录红绿。

## Task 3 — 原生代理（hub_gateway）

Files: Windows/ApiHubLocalGateway.cs、tests/AgentLauncher.Tests/ApiHubGatewayChecks.cs。
Consumes: HubUpstream.Protocol、AuthMode由主代理添加。保持原API，新增AnthropicBaseUrl返回根地址。

- [x] 先新增协议路由/headers/messages/count_tokens/SSE/错误测试并运行观察失败。
- [x] 路由键改为(protocol,model)，仅固定端点/query，匹配双认证规则；重建上游header，成功内容透传，错误按协议脱敏。
- [x] 跑全部网关测试，包括旧13项和新增失败/取消/无重放用例。

## Task 4 — 存储与桌面（主代理）

Files: Core/ApiHubModels.cs、Windows/ApiHubStore.cs、App/ApiHubSession.cs、App/ApiHubWindow.cs、新App/ApiHubWindow.Clients.cs、App/ApiHubUiChecks.cs、tests/AgentLauncher.Tests/Program.cs。

- [x] 增加schema2与严格旧schema1迁移，ClientProfiles字段/secret校验；测试先写旧数据与新数据缺字段场景。
- [x] 上游协议/auth表单、列表与双地址复制；第四客户端页签配置CRUD、显式目标目录、脱敏预览确认、应用及恢复。
- [x] 本机来源每次取当前网关密钥、要求运行且Anthropic映射存在；自定义源独立保存密钥。
- [x] 在--api-hub-checks串联格式/事务测试，在WPF检查实际临时文件应用/恢复、遮蔽、配置来源与网关闭环。

## Task 5 — 审阅与验证（主代理）

- [x] 审阅三个模块，检查secret边界、事务中断和路径/旧数据兼容；修复发现的问题。
- [ ] 串行发布隔离runtime、运行原生专项/WPF及适当完整scripts/test.ps1，记录真实结果。
- [ ] scripts/build.ps1生成独立预览，Launch.ps1 -CheckOnly校验；更新README、ACCEPTANCE、SPEC及IMPLEMENTATION，git diff --check。
