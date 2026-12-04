# 功能收口与工作台重构

用户授权：修复功能完整性审计的问题、补齐实际使用流程、使用 awesome-design-md 重构 UI。2026-12-04 确认有其他 Agent 同时修改原工作区；本轮在 `agent-launcher-completion-20261204` 隔离 worktree 开发，基线副本在 `../tmp/completion-baseline-20261204`，完成后按该基线三方合并，保留并发修改。

验收：关键缺陷必须有行为回归；完整 scripts/test.ps1 在隔离目录执行；生产包构建；主窗口/API Hub/工具箱真实 WPF 深浅色与窄窗口截图，检查导航、内容区、主操作和错误状态；不把假站、模拟串口/烧录当成真实硬件/付费模型验收。

## 任务与所有权

- A 网关：ApiHubLocalGateway、GatewayBudgetGuard、预算与网关 Core models、新增日累计存储、ApiHubSession 及相关测试。明确价格可配置、未知价格/未知用量不可冒充0，累计跨重启持久化且有界，失败保守拒绝、无请求重放；并发保存回归。负责通知主代理所需 UI 接口。
- B 客户端/配置：ApiHubMcpSettings、ApiHubMultiClientSettings、ApiHubWindow.MultiClients.cs、GitHubIntegrationService 及对应测试。同名 TOML 冲突、默认路径、实际客户端环境启动、真实 Git 认证切换反馈、空邮箱与失败事务。不能修改 ApiHubSession/ApiHubWindow.cs/Worker，由主代理接线。返回生产接线要求。
- C 工程工具：WorkbenchCenterWindow.cs、ClashControllerService/Models、LearningDeckStore/Manager/Models、EmbeddedProbeAndFlasher/Models、SchematicParser/Models 及对应测试。补齐代理生命周期恢复、Controller 鉴权、学习持久化与导入导出/AI 请求路径、烧录保存配置与取消退出、图纸连接真实性与可用网表流程。工具箱使用统一的 WorkspaceShell 导航组件（主代理提供，见 DESIGN.md）；若尚未可用先保留构造函数，最后接入。新 UI 回归放 WorkbenchCenterUiChecks.cs，不改 MainWindow.xaml.cs/Program.cs，由主代理注册。
- 主代理：DESIGN.md、WorkspaceShell.cs、App.xaml、MainWindow UI、ApiHubWindow.cs/Clients.cs、客户端启动集成、测试入口注册、总体验证、文档和合并。不得覆盖各 lane 文件。

所有 lane：先阅读最新代码，旧审计有部分已被另一个 Agent 修复；继续补齐而非回退。Core 纯模型、Windows IO 边界、WPF 不同步等待进程；BCL/.NET8/x64/中文UTF8，无新增 NuGet。禁止访问真实代理注册表、账号/配置、硬件或付费模型。测试使用绝对 AgentLauncher-tests- 根。多代理共享隔离目录，不回退他人改动，不提交，不启动其他代理。构建避免共享 obj 并发，统一由主代理执行；必要专项请先协调。

## 界面方向

采用 VoltAgent/awesome-design-md 的 GitHub/Retool DESIGN.md 分隔线、安静表面、单主操作与间距层级原则，按原生桌面工作台重写尺寸，不照搬营销页。减少顶部大标题、徽章和重复统计卡；常驻导航、短页面标题、操作工具栏、宽内容区和底部反馈；宽屏左导航、窄屏顶部选择器。主题保持现有资源与终端独立配色。

## 进度

- [x] 现有代码与审计对照，创建隔离副本及合并基线。
- [x] A 网关预算/保存修复及回归。
- [x] B 客户端/MCP/GitHub修复及接线。
- [x] C 工具箱功能收口及回归。
- [x] UI 布局与视觉验证。
- [x] 完整门禁、生产预览、三方合并及复验。

验证结果与真实外部验收边界见 `docs/IMPLEMENTATION.md` 顶部。全部门禁按阶段完成，修复后续跑的记录与早期失败日志均保留；未声称一次完整脚本全绿或真实设备/付费模型已验收。合并后核对源码散列与已验证隔离版本一致，生产预览提供独立目录，不切换用户现有桌面入口。
