<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/chipdeck/wordmark-dark.svg">
    <img src="docs/assets/chipdeck/wordmark-light.svg" width="560" height="112" alt="Embit">
  </picture>
</p>

<h1 align="center">嵌入式开发 Agent 工作台</h1>

<p align="center">
  懂工程、能动手、有证据、长经验
</p>

<p align="center">
  <a href="docs/INSTALL.md">安装指南</a> ·
  <a href="docs/superpowers/specs/2026-12-05-embedded-agent-workbench-design.md">产品规格</a> ·
  <a href="docs/AGENT-PLATFORM-HANDOFF.md">开发进度</a> ·
  <a href="docs/CHIPDECK-COMMANDS.md">命令说明</a> ·
  <a href="docs/README.md">文档导航</a>
</p>

Embit 基于 Pi 源码构建，面向 MCU、嵌入式 Linux、FPGA/CPLD 与 PLC 开发。从理解工程、规划任务，到修改代码、构建调试、核对证据，再将经过确认的经验带入下一次任务。Windows 工作台优先，架构预留 macOS/Linux。产品名为 **Embit**，CLI 使用 `embit`；应用、安装器和包元数据采用同一身份。旧名称只用于兼容读取与历史追溯，不作为新入口或品牌呈现。

> **开发中 · `0.1.0-alpha.1`**
>
> Pi 源码底座、公共协议与操作账本已有隔离验证。Host 协调服务继续实现，新 Electron 工作台、模型与硬件实例、公开安装包仍待交付。当前可运行版本为既有 .NET/WPF 技术预览。

版本取自 [product.json](runtime/product.json)，各阶段的实际证据与剩余问题持续更新在[开发交接](docs/AGENT-PLATFORM-HANDOFF.md)。

**本页导航** · [下载与安装](#下载与安装) · [工程流程](#面向工程的工作流程) · [目标架构](#目标架构) · [开发与预览](#开发与当前预览) · [实施与协作](#实施与协作) · [参考与许可](#参考与许可)

## 下载与安装

**Embit 安装包尚未公开发行。** 后续版本通过 GitHub Releases 提供，同版安装指南覆盖首启、模型配置、升级、卸载与故障恢复。[发行入口](https://github.com/zhuguang-ZFG/agent-launcher/releases) · [安装与配置指南](docs/INSTALL.md)

| 交付形式 | 设计目标 | 当前状态 |
|---|---|---|
| Windows x64 图形安装器 | 单一安装流程，内置产品运行依赖，必要时由安装器请求一次受限 UAC 授权并继续安装 | 待实现与干净机验收 |
| 独立命令行安装器 | 自包含 bootstrap，支持交互与无人值守、在线与离线安装、进度和中断恢复 | 待实现与干净机验收 |
| 免安装 ZIP | 应用在解压目录运行，随包入口完成机器组件准备，按清单安全移除 | 待实现与干净机验收 |

产品运行所需 Electron、Node、Pi 与自包含 Host 将随包交付，普通用户无需自行安装这些依赖。Git、编译器、厂商 SDK、驱动和设备按具体工程能力准备。普通卸载保留工程与用户资料，显式数据清除、机器服务退役和恢复入口均有独立设计。[发行规范](docs/superpowers/specs/2026-12-05-github-distribution.md)

现有 Actions 构建附件保留 30 天，仅供开发验证。GitHub 的 Source code 归档用于源码开发。当前 WPF 预览的运行方式与依赖见[旧预览使用说明](docs/development/legacy-readme.md)。

`cli` 工作流会构建自包含的 `embit-<版本>-windows-x64-portable-preview.zip`：main 推送的构建作为 Actions 附件保留 30 天；推送 `embit-v*` 标签时同一构建创建**草稿** Release，需维护者核对后发布。预览包解压即可运行，不要求机器级 Node 或 .NET；模型首配、Host 会话 prompt/取消/恢复、安装器与签名尚未交付，只用于开发验证。

## 面向工程的工作流程

**理解工程 → 规划任务 → 受控修改 → 构建与验证 → 定位修复 → 经验确认**

工程画像、文件依赖、资料来源和实际工具能力共同约束 Agent 的工作范围。界面参考 ZCode 的独立面板布局，代码、Diff、终端与工程结果围绕当前任务组织。每次构建、仿真和设备操作保留目标、输入、版本与结果，便于复查和继续处理失败。

| 方向 | 规划能力 | 交付进展 |
|---|---|---|
| Agent 工作台 | 流式对话、工具审批、取消恢复、子 Agent 并行、独立审查 | 源码、协议及操作账本已有验证，Host 与应用继续实现 |
| 图形开发 | 编辑与 Diff、终端、构建、调试、波形、仿真和性能面板 | UI 规范与品牌资产已准备，待实际应用验证 |
| MCU 与嵌入式 Linux | 裸机、FreeRTOS/ESP-IDF、RT-Thread、Zephyr、Yocto、Buildroot | 分栈规格已定义，待工程构建与设备实例 |
| FPGA/CPLD 与 PLC | RTL、测试平台、综合、布局布线、时序与 CDC；PLC 逻辑、I/O、仿真、扫描周期与受控部署 | 按离线分析、仿真、厂商工具、指定设备分阶段验证 |
| 模型与扩展 | 直连模型 API、参数与角色选模、用量预算、MCP、skills 和插件 | 模型与扩展契约已定义，待实际服务接入 |
| 知识、记忆与提示词 | 芯片资料与勘误、资料更新、跨项目记忆、库与语言选型、最小上下文及原创分层提示词 | 来源、纠错、遗忘和评测设计已定义，效果待实测 |
| 既有项目与工作区 | BMS/Agent、KiCad 资料、STM32 示例接入，主机任务、模块复用、旧 Host 接入和备份恢复 | 工程只读盘点与部分 Host 接入已有证据，完整迁移待验证 |

优先推进跨域联合诊断、需求到验收、时序与资源检查、协议工程和可复用工程适配包。固件安全生命周期与产测校准纳入后续路线。支持范围按具体型号、板卡、工具链、仪器和 OS 版本登记，静态分析、仿真与实机证据分别记录。详见[验收矩阵](docs/AGENT-PLATFORM-ACCEPTANCE.md)、[项目接入规格](docs/superpowers/specs/2026-12-05-local-project-integration.md)与[旧功能责任账](docs/AGENT-PLATFORM-LEGACY-GAPS.md)。

<details>
<summary>产品范围调整记录</summary>

New API 和 CCS 的管理替代与迁移接管、模型反代、公益站签到、机场订阅运营、泛 AI 教程、杀毒、通用清理及 Clash 替代已移出交付范围。模型服务通过显式配置的 API 直连，角色选模、用量预算及开发所需的 HTTP/SOCKS 出站连接继续保留。历史源码、配置、数据和证据原位保留。[范围与当前批次](docs/AGENT-PLATFORM-HANDOFF.md)

</details>

## 目标架构

```mermaid
flowchart LR
    UI[Electron / React 桌面] --> Service[工作区服务与命令注册]
    CLI[Embit CLI] --> Service
    Service --> Pi[固定 Pi 源码派生运行时]
    Pi --> Model[模型 API 直连与预算]
    Service --> Context[文件依赖 / 知识 / 记忆 / 提示词]
    Service --> Broker[工具与操作协调]
    Broker --> Host[Windows .NET Host]
    Host --> Tools[构建 / 仿真 / Debug / 仪器]
    Host --> Linux[受管 Linux 构建与目标连接]
```

桌面与 CLI 共用协议、权限、操作回执和数据身份。Pi 承载 Agent 循环，平台服务协调工程与硬件操作。上图展示分阶段建设的目标架构，实际完成状态见开发交接。

CLI目标是可独立使用的终端Agent：交互多轮、首次配置、单次任务及无人值守脚本均走同一内核，无需先打开桌面。首次终端流程见[CLI命令手册](docs/CHIPDECK-COMMANDS.md#7-从下载到第一次终端任务)，仓库模块、固定构建、CI与Release交付标准见[开源交付链](docs/superpowers/specs/2026-12-05-github-distribution.md#51-开源agent式仓库与源码到发行的交付链)。这些是待交付要求；当前没有已验收、可公开下载的CLI成品。

主平台采用 TypeScript，Windows Host 采用 C#。Rust 保留为有实测需求的解码、计算、硬件 SDK 或后续平台 Host 模块选项，用户 Rust 固件工程按对应工具链接入。[语言边界](docs/superpowers/specs/2026-12-05-embedded-agent-workbench-design.md#23-rust的使用边界与重新选型条件)

## 开发与当前预览

下列步骤用于源码开发。既有 WPF 项目使用 Windows x64 与 .NET 8 SDK。实际启动 Agent 需配置相应 CLI，外置终端场景需 Windows Terminal，worktree 需 Git。文档及原型检查需要 Node.js。新 Host 与协议测试使用单独固定的 .NET 10 LTS SDK，按开发交接加载对应步骤。

在仓库根目录运行当前 WPF 预览的构建命令。

```powershell
powershell -NoProfile -File scripts/build.ps1
.\artifacts\preview\AgentLauncher.App.exe
```

App、Worker 与配套文件需保持在一起。日常已有入口由 `artifacts/current-preview.json` 选择运行包，源码构建输出位于 `artifacts/preview/`。生产配置默认存于本机 AgentLauncher 数据根，测试使用隔离目录。[旧预览说明](docs/development/legacy-readme.md)

<details>
<summary>开发检查与验证范围</summary>

在仓库根目录运行。

```powershell
node scripts/check-agent-context.mjs
node --test tests/prototype.test.cjs
powershell -NoProfile -File scripts/test.ps1
```

第一条检查文档导航、任务图与验收引用，第二条检查旧原型，第三条运行既有产品门禁并短暂打开测试终端。实际结果、限制与证据见[实现记录](docs/IMPLEMENTATION.md)。

新平台的 source 构建、协议、操作账本、Host 专项和工作台交互原型正在分批交付。脚本、依赖及已登记套件以对应提交和[开发交接](docs/AGENT-PLATFORM-HANDOFF.md)为准。工作台原型使用合成工程与固定回应，真实模型、工具和设备验证归各自任务包。

</details>

## 实施与协作

| 阶段 | 当前状态 |
|---|---|
| Pi 源码底座、公共协议、操作账本 | F03–F05 已完成各自隔离子范围验证 |
| Host、机器协调与进程所有权 | F06 继续实现，公开门禁仍开放 |
| 桌面工作台、模型直连、扩展与工程工具 | 按前置依赖逐包推进 |
| 仿真、实板调试、仪器与系统集成 | 按具体工具、目标和设备取得验证证据 |
| 工作区迁移、安装与 GitHub 发行 | 等待范围内功能、恢复与干净机安装验收 |

55 个任务包编号中，54 个处于交付范围，S03 已移出。主 Agent 分配文件所有权和冻结接口，子 Agent 按任务并行推进，集成后核对验证证据。当前批次统一维护在[HANDOFF](docs/AGENT-PLATFORM-HANDOFF.md)，实施细节见[F 底座](docs/superpowers/plans/2026-12-05-flash-foundation.md)、[S 服务](docs/superpowers/plans/2026-12-05-flash-services-release.md)、[E 工程](docs/superpowers/plans/2026-12-05-flash-engineering.md)、[并行编排](docs/AGENT-PLATFORM-PARALLEL.md)与[贡献指南](CONTRIBUTING.md)。

## 参考与许可

核心参考包括 Pi、ZCode、Cortex-Debug、PlatformIO、Renode 及已核对的嵌入式 MCP 与审查项目。固定来源、许可和待验证限制见[开源参考](docs/superpowers/specs/2026-12-05-agent-platform-references.md)。Agent 工具、检索、记忆和自我审查的[公开研究与对照方法](docs/research/agent-capability-evidence.md)用于设计任务成功率、失败、费用与延迟的本地评测。

本仓库按 [Apache License 2.0](LICENSE) 发布并保留 [NOTICE](NOTICE)。第三方组件、资料、字体、图标和数据分别遵守其许可，复制实现或资源前按具体来源核对。Embit 品牌矢量资产为本仓库原创设计；现行标志口径为英文字标 Embit。[品牌预览](docs/assets/chipdeck/preview.html)

Embit is a Pi-derived embedded development agent workbench under active development. Windows comes first, with MCU, embedded Linux, FPGA/CPLD, and PLC workflows planned in stages. The runnable legacy application is a Windows WPF preview.
工程案例与幕后记录，欢迎关注公众号「SIAI小宇宙」（微信搜一搜即可）。
