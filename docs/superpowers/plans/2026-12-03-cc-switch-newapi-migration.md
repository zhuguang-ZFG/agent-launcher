# CC Switch 与 New API 功能迁移实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在 Agent Launcher 中逐步补齐 CCS 的客户端管理核心和 New API 管理客户端能力，并以明确验收避免误称完整替代。

**Architecture:** 保持 Core/Windows/App 分层，以单客户端适配器隔离配置格式；网关管理与本机代理路由分别演进。所有写入可预览、可恢复，代理故障转移受请求发送状态约束。

**Tech Stack:** .NET 8, WPF, BCL-only, Windows DPAPI, 原生隔离测试 harness。

**Spec:** `docs/superpowers/specs/2026-12-03-cc-switch-newapi-migration-design.md`

## 全局约束

- .NET 8、WPF、BCL-only、warnings-as-errors；Core 不做磁盘/网络/进程/UI 操作。
- 不修改 `D:\Users\cc-switch`，不读取或覆盖真实客户端/生产网关配置，不打印凭证，不卸载或发布应用。
- 先核对客户端官方配置契约和 New API fork 兼容性；协议来源和许可证记录在 research artifacts。
- 任何新网络写操作都要验证响应；已发送的推理请求不自动重放。

---

### 阶段 A：总规格与当前门禁基线

**Files:**
- Spec: `docs/superpowers/specs/2026-12-03-cc-switch-newapi-migration-design.md`
- Plan: `docs/superpowers/plans/2026-12-03-cc-switch-newapi-migration.md`
- Evidence: `artifacts/api-hub-clients/`

- [x] 建立 CCS/New API 功能矩阵及范围边界。
- [x] 核验已有完整门禁的最终退出码；因旧证据缺少机器结果，已在隔离 NuGet 用户配置下重跑 `scripts/test.ps1`，退出 0，报告位于 `artifacts/gate-migration-20261203b/`。

### 阶段 B：Codex 配置 profile

**Files:**
- Modify: `src/AgentLauncher.Core/ApiHubClientProfiles.cs`
- Create: `src/AgentLauncher.Windows/ApiHubCodexSettings.cs`
- Create: 独立的 Codex 配置事务适配器或安全复用 `ApiHubClientConfiguration`。
- Modify: `src/AgentLauncher.App/ApiHubWindow.Clients.cs` 与对应 UI checks。
- Create: `tests/AgentLauncher.Tests/ApiHubCodexSettingsChecks.cs`

- [x] 固定 Codex profile 格式、加载优先级和认证边界，并保存官方来源版本证据；见 `docs/superpowers/specs/2026-12-03-codex-profile-contract.md`。
- [x] 先添加隔离配置解析/应用/恢复失败测试。
- [x] 实现命名 profile 与显式预览/应用/恢复，保持认证文件与会话数据不变。
- [x] 添加 UI 源切换与安全提示检查。
- [ ] 执行 Codex 专项、`--api-hub-checks`、相关 WPF 专项与生产预览检查（完整门禁与生产预览待本轮复验）。

### 阶段 C：New API 管理客户端扩展

**Files:**
- Modify: `src/AgentLauncher.Windows/ApiHubClient.cs`, `ApiHubTransport.cs`, `ApiHubModels.cs`
- Modify: `src/AgentLauncher.App/ApiHubWindow.cs`, `ApiHubWindow.Clients.cs`
- Modify: `tests/AgentLauncher.Tests/ApiHubGatewayChecks.cs` 与网关 UI checks

- [ ] 按 New API、Veloera、Sub2API fork 建立只读能力和分页协议矩阵。
- [ ] 覆盖完整分页、权限不足、未知字段、错误状态和脱敏测试。
- [ ] 对用户/令牌/渠道写操作逐项实现预览/确认、响应校验及操作结果；无服务端支持时保留原站管理入口。
- [ ] 专项与 UI 测试通过后更新矩阵状态。

### 阶段 D：本机路由与用量日志

**Files:**
- Modify: `src/AgentLauncher.Core/ApiHubModels.cs`
- Modify: `src/AgentLauncher.Windows/ApiHubLocalGateway.cs`, `ApiHubProtocols.cs`
- Modify: `src/AgentLauncher.App/ApiHubWindow.cs`
- Create: 脱敏本机请求日志持久化与专项 harness（若当前实现无此能力）

- [ ] 明确每类协议“尚未发送/已发送/流开始”的状态契约。
- [ ] 加入有界健康状态与优先级切换，只在无副作用安全边界执行 fallback。
- [ ] 新增仅保留模型别名、上游标签、耗时、用量和错误分类的日志；绝不保存请求/响应体与密钥。
- [ ] 覆盖取消、超时、失败、流中断、敏感字段探测与日志容量限制。

### 阶段 E：MCP / prompts / skills / sessions

**Files:** 独立 Core contracts、Windows 文件适配器、WPF 页面与原生/UI checks；逐能力拆分文件，不扩展单个巨型适配器。

- [ ] 先支持一个有明确用户价值的配置类型，完成预览、冲突、备份/恢复和路径边界验证。
- [ ] MCP 首版仅管理配置，不托管任意进程。
- [ ] skills/prompts 支持显式导入导出；sessions 首版仅只读索引。
- [ ] 每个后续客户端按兼容矩阵独立接入，不声明全客户端兼容。

### 阶段 F：替代评估

- [ ] 按 P0-P5 功能矩阵记录真实验证结果、剩余差异和服务部署依赖。
- [ ] 仅当用户明确选定的需求完全覆盖并通过生产验证，才讨论卸载 CCS/New API；不自动执行卸载。

