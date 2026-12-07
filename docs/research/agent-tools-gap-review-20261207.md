# 常用 Agent 工具对照与 ChipDeck 缺口

核对日期为 2026-12-07。本轮读取公开产品文档与 ChipDeck 规格、任务包，形成107–114项工具流程发现。下表保留规格修订前的现有覆盖与场景分析；正式设计落点和当前实现边界见文末“本轮修订结果”。实际实现进度统一见 [HANDOFF](../AGENT-PLATFORM-HANDOFF.md)。

## 优先补齐的工作流程

| 编号 / 建议优先级 | 已有设计 | 具体缺口与用户场景 | 建议落点与验收方向 |
|---|---|---|---|
| 107 / P0 项目内 spec-first | Requirement已有ID、来源版本、阈值、测试方法、needs-input及证据stale规则；plan模式可保存计划Artifact | 用户把通信超时从100ms改成20ms，需要看到受影响的设计、任务和测试。需求、设计、任务之间的版本绑定，设计确认，按规格执行任务及手改规格后的重规划尚缺合同；plan当前只保存Artifact | S10/E02/E20复用Task、ChangeSet和ValidationPlan，定义项目规格的受管落盘与版本关系。验证人工改版、部分任务已完成、并发编辑和旧验收失效。小修复可用简化规格，采用范围须明确 |
| 108 / P1 会话历史与历史分支 | SessionService列出resume/fork，UI列出恢复/分支，F07负责事件重连和运行恢复 | 用户搜索上周的调试会话、重命名或归档，从某条消息分支，再编辑原需求继续。列表查询、分页/搜索、分叉点、父子会话关联、旧消息重提与工具配对尚未定义 | F07/F09/F12统一会话索引和操作。验证分支继承来源权限、工具结果配对、旧会话保留，以及已发生的烧录/网络动作只作历史记录 |
| 109 / P1 编辑到Git交付 | 有Git状态、精确worktree基线、三方集成和审查证据；commit/push要求明确授权 | 用户选择一个Agent补丁提交到指定分支，并核对推送结果。产品内stage/unstage、commit/push、远端与分支绑定缺动作合同。仓库开发阶段的push规则只约束开发者 | E01/E02/F11先补受管本地Git变更到提交的闭环，核对HEAD/index/工作区与用户已有暂存项。远端推送、PR接入及PR内定位另明确连接范围，验证冲突、拒绝和结果未知 |
| 110 / P1 同文件逐块接受 | ChangeSet支持selectedEntryIds文件子集、整份afterArtifactRef、失败恢复与条件回退 | 同一文件里驱动函数修改正确，初始化参数修改错误，用户只想接受前一块。现有条目以文件最终字节为单位，缺修改块身份与组合后摘要 | E02/F12扩展原ChangeSet预览，选择修改块后重新计算最终字节和依赖。验证重叠块、用户并发编辑、编码/换行及组合后语法失败。现有文件级撤销继续复用 |
| 111 / P2 工作树收尾 | 创建、物化失败保护、工程身份、集成和占用规则已经定义；清理写为另行预览 | 完成几十次Agent任务后，需要清理工作树。活动会话、未保存草稿、未集成补丁、证据pin、Git登记与目录删除缺明确操作顺序 | E01/E02与既有容量/RetentionPin联合定义清理预览和恢复。验证手工新改动、unknown claim、仅剩Git登记、清理中断和恢复历史证据 |
| 112 / P1 结构化向用户提问 | UI有待补充输入，queue/steer有提交和取消规则，子任务可独立等待 | 两个子Agent同时询问芯片封装或串口参数，用户在另一窗口回答，系统需要确定答案所属问题。问题ID、题型/选项、答复版本、必答等待及旧答复拒绝缺合同 | 在原Session/Task内持久关联问题与答复，区分阻塞条件与可继续的独立工作。验证多窗口、父子任务、重启、取消后晚到答复及回答不扩大权限 |
| 113 / P1 MCP首次登录 | S05有stdio/HTTP连接、CredentialRef、取消/撤权；总spec提到OAuth | 远程MCP只支持OAuth时，缺浏览器登录、回调关联、取消/过期、刷新失败和账号切换的具体流程 | S05复用S02凭据服务，固定所支持MCP认证版本。验证两次并发登录、错回调、账号切换、撤权和仅令牌认证服务的兼容性 |
| 114 / P1 MCP工具目录变更 | 已定义发现、命名空间、Schema校验、冻结版本和重连 | 连接保持时，服务删除工具或修改同名工具参数，旧工具定义仍可能存在于排队请求中。目录变化通知到版本失效规则的接线欠缺 | S05/F09冻结目录revision和工具摘要，规定重发现、旧预览失效和在途调用收尾。验证同名Schema改变、工具删除、重复通知及断线后目录重建 |

### 本轮修订结果

以下设计已并入既有契约、阶段计划和验收场景。没有新增AP编号或服务权威；代码实现、实际UI/CLI行为和真实外部服务仍待后续任务验证。

| 发现 | 规格与计划落点 | 既有验收场景 |
|---|---|---|
| 107 项目内 spec-first | [工程生命周期§3.9](../superpowers/specs/2026-12-05-agent-platform-project-lifecycle.md)；E02/E20 | AP16.01 |
| 108 会话历史与分支 | [公共契约§16.7](../superpowers/specs/2026-12-05-agent-platform-contracts.md)；F07/F09/F12 | AP02.03、AP12.06、AP16.02 |
| 109 Git交付 | [工程生命周期§3.10](../superpowers/specs/2026-12-05-agent-platform-project-lifecycle.md)；E01/E02/F11 | AP25.03 |
| 110 同文件逐块接受 | [工程生命周期§3.11](../superpowers/specs/2026-12-05-agent-platform-project-lifecycle.md)；E02/F12 | AP03.02 |
| 111 工作树清理 | [工程生命周期§3.12](../superpowers/specs/2026-12-05-agent-platform-project-lifecycle.md)；E01/E02 | AP01.03 |
| 112 结构化提问 | [公共契约§16.6](../superpowers/specs/2026-12-05-agent-platform-contracts.md)；F04/F07/S10/F12 | AP12.07、AP16.03 |
| 113 MCP OAuth登录 | [模型配置§10.7.1](../superpowers/specs/2026-12-05-model-configuration.md)；S02/S05/F11 | AP19.06 |
| 114 MCP工具目录变更 | [模型配置§10.7.2](../superpowers/specs/2026-12-05-model-configuration.md)；S05/F09 | AP02.06、AP19.06 |

spec-first任务草案不绕过TaskService创建实际Task；E01只做规格发现和引用，E02写入版本/TaskMap草案，S10接入后才创建Task。Git操作沿原Git/CommandRegistry和Journal处理；PR API/PR内定位不在本轮范围。上述规格和AP映射只表示设计已落盘，未表示运行时已实现或验收已通过。

## 已覆盖的常用能力

现有规格已覆盖项目上下文引用、敏感排除与来源权限、代码依赖图和索引状态、queue/steer、模式切换、取消与未知结果保护、父子Agent委派、等待让槽、独立review/debug、压缩血缘、任务完成通知、模型角色与预算、MCP/skills/插件，以及带来源和撤权的长期记忆。主要实现进度仍处于底座阶段，产品可用程度须按HANDOFF逐项判断。

相关依据为[模式专项](../superpowers/specs/2026-12-05-agent-modes.md)、[公共契约](../superpowers/specs/2026-12-05-agent-platform-contracts.md)、[文件依赖与上下文](../superpowers/specs/2026-12-05-file-dependency-context.md)、[工程生命周期](../superpowers/specs/2026-12-05-agent-platform-project-lifecycle.md)、[UI规格](../superpowers/specs/2026-12-05-agent-platform-ui.md)和[提示词专项](../superpowers/specs/2026-12-05-chipdeck-prompt-system.md)。需求基础位于[总spec的优先能力表](../superpowers/specs/2026-12-05-embedded-agent-workbench-design.md)，实现归属见[F计划](../superpowers/plans/2026-12-05-flash-foundation.md)、[S计划](../superpowers/plans/2026-12-05-flash-services-release.md)及[E计划](../superpowers/plans/2026-12-05-flash-engineering.md)。

## 值得评估的两项补充

| 候选 | 当前基础与建议 | 采纳前所需证据 |
|---|---|---|
| 工具按需发现和Schema加载 | 已有上下文预算。接入大量MCP与硬件adapter后，可评估目录检索、延迟加载和缓存失效 | 对照10/100/500项工具时的Schema token、首轮延迟、工具选择正确率和额外发现轮次，确认速度收益与任务正确性 |
| 有限事件Hooks | 已有修改后验证/审查/修复和知识定期更新。可评估保存指定文件、任务完成等事件触发已有具名任务 | 定义启用范围、权限、去重、递归触发、取消与预算。通用定时、无人值守云任务需另行确定产品范围 |

先补107及108/110/112能形成从规格到修改、从问题到回答的日常使用路径。113/114影响远程MCP可用性，可在S05同步补齐。109/111完善交付与长期使用。性能候选宜先取得对照数据。

## 公开参考与本次核对范围

| 来源 | 本次读取到的机制 | 借鉴重点 |
|---|---|---|
| [Cursor Agent](https://cursor.com/docs/agent/overview) | 检查点可回看并恢复文件；Conversation保留消息历史 | 分离代码恢复和对话历史，允许按任务需要同时或单独回退 |
| [Kiro Specs](https://kiro.dev/docs/specs/) | requirements或bugfix、design、tasks三类文档及任务执行界面 | 规格产物之间的关系、用户项目内任务执行 |
| [Kiro Hooks](https://kiro.dev/docs/hooks/) | 事件、匹配条件、动作和配置作用域 | 有限事件自动化与可见配置 |
| [Claude Code Checkpointing](https://code.claude.com/docs/en/checkpointing) | 文件检查点、rewind及会话状态管理，文档说明跟踪范围 | 文件恢复与对话分支的用户选择及边界 |
| [Claude Code MCP](https://code.claude.com/docs/en/mcp) | MCP管理、OAuth认证、工具发现和缓存 | 首次登录、失败诊断、大工具集的启动成本 |
| [Cline Checkpoints](https://docs.cline.bot/core-workflows/checkpoints) | 比较和恢复文件、任务或两者；大仓库检查点开销 | 可审阅恢复入口和存储/延迟成本 |
| [Aider Git](https://aider.chat/docs/git.html) | 改动与Git提交、撤销关联 | 改动到交付的可见过程；ChipDeck提交仍受其既定授权约束 |
| [OpenCode TUI](https://opencode.ai/docs/cli/tui/) | 会话切换、跨项目历史、undo/redo及恢复输入 | 会话日常管理和重试体验 |
| [Codex Worktrees](https://learn.chatgpt.com/docs/environments/git-worktrees) | Local/worktree交接、工作树清理和历史恢复 | 多Agent工作目录的交付与收尾 |

Codex官方原入口重定向至上表ChatGPT Learn页面，本文只采用页面中明确描述的Codex worktree机制。另通过Context7读取了OpenAI Codex官方仓库的resume/fork接口和Cursor官方Agent检查点说明。Cursor旧ignore路径本次跳转到其他产品站点，因此该页面未用于当前Cursor能力判断。OpenCode旧sessions路径返回404，已改读其公开TUI页面。

本轮核对以文档与规格为证据，未运行这些客户端或比较真实模型质量/速度。公开页会更新，抓取URL、重定向、内容摘要与文本保存在`artifacts/agent-tools-gap-review-20261207/`。源码复用前仍需对具体版本、文件和许可另行核验。

## README采用的GitHub结构

首页采用品牌标题、简短定位、状态与文档导航、下载和安装、工程工作流、能力概览、目标架构、开发与当前预览、实施与协作、参考与许可证章节，并链接贡献指南。浅深主题字标复用现有品牌资源；安装说明明确当前交付状态与一键安装目标，开发命令以仓库实际跟踪的入口为准。

结构参考[GitHub README说明](https://docs.github.com/en/repositories/managing-your-repositorys-settings-and-features/customizing-your-repository/about-readmes)、[Codex README](https://github.com/openai/codex#readme)、[Aider README](https://github.com/Aider-AI/aider#readme)和[Cline README](https://github.com/cline/cline#readme)。采用常见信息组织方式，项目文案与品牌继续使用ChipDeck自己的内容。
