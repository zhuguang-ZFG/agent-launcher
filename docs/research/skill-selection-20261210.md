# Embit 开发技能筛选（2026-12-10）

本轮完成用户要求的 UI 审查技能整理及 AgentSkillsHub 候选筛选。新建项目技能 `.agents/skills/ui-purpose-review/`；外部候选仅下载文本快照供只读筛选，未安装、未执行其脚本、未修改 hooks/MCP 配置。这里的技能用于开发 Embit，不自动成为 Embit 产品首发内置技能；后者仍沿既有五项技能目录及 S06/S09/F09 合同。

## 选择结论

优先适配可访问性、性能测量及嵌入式专项；按语言抽取审查参考；已有技能覆盖的工作不重复安装整套集合。不以目录评级、星数或营销页测试作为本项目运行证据。

| 候选及原始来源 | 项目用途 | 决定及适配要求 | 静态审查状态 |
|---|---|---|---|
| `accessibility-engineering`，addyosmani/agent-skills | F12，UI §14–15，AP12.08/.09；S16 安装器另验 | 优先适配。保留语义控件、键盘、读屏、高对比、减少动效检查；现有 Windows 测试入口优先，不直接引入 Bash+npx 工作流；浏览器通过不能替代 WebView2/原生安装器验收 | **REVIEW**：入口与 audit-a11y.sh 已读；会通过 npx 获取并执行依赖。其余引用未完整审查 |
| `performance-optimization`，addyosmani/agent-skills | F12，UI §15.7，AP12.09；流式输出、长日志/列表与输入反馈 | 优先适配。采用同条件前后测量、噪声区分和正确性门禁；使用本项目 P95 本地反馈目标与固定夹具，不能照搬网页流量/RUM、4G 或 Lighthouse 阈值；只撤回本轮自己的无效优化 | **REVIEW**：入口含依赖执行、提交/回退及监控建议；不作为默认操作授权；参考文件未完整审查 |
| `embedded-systems`，Jeffallan/claude-skills | E10–E12 等实际 MCU/RTOS/通信开发；需具体目标时加载 | 有条件保留。先确定板型、芯片/SDK/RTOS版本、资料与仪器证据；寄存器/ISR/队列示例只作待验证样例。不能将“必须加 watchdog/优化功耗”强加到所有任务，不能从桌面 Host 开发自动触发烧录 | **INCOMPLETE**：入口已读，五份参考未审查；无硬件行为验证 |
| `code-review-skill`，awesome-skills/code-review-skill | React/TS、Rust 桥、C# Host，按当前改动语言使用 | 保留为候选参考库。现有 code-review/qodo/trellis-check 已提供流程，后续只挑对应语言章节补缺；不把整套框架指南常驻加载，不将时间盒或 PR 行数阈值设为强制门槛 | **INCOMPLETE**：入口、MIT文本和仓库文件树已读；引用指南、分析脚本未完整审查，不声称审查质量更高 |
| `mcp-builder`，anthropics/skills | F09/S06 的具体工具适配或独立 MCP server 任务 | 按需保留。可借 Schema、分页、错误与评测设计；必须沿原权限/回执/工具注册契约，不能因“全面 API 覆盖”扩大能力面；SDK选型服从仓库锁文件，迁移单独授权 | **INCOMPLETE**：入口及许可文本已读；其引用文档/评测脚本和依赖未完整审查 |
| `webapp-testing`，anthropics/skills | F12 前端投影、DOM/截图与交互检查 | 不重复安装；本机已有 e2e-testing。可参考先观察页面再操作的方法，但不采用先运行脚本再读源码、强制 networkidle 或 Python 服务管理器作为项目默认 | **REVIEW**：入口与 with_server.py 已读；存在 shell命令执行、弱服务身份检查及有限进程清理，详见下文 |
| `apple-design`，dickwu/apple-design-skill | 未来 macOS 专项或有明确适配要求的设计参考 | 当前不采用。HIG 可作参考，但不应替代 Windows 键盘/原生行为与 Embit token；入口要求加载 Apple 平台规范，不适合作为全项目默认 | **INCOMPLETE**：只核对入口的描述、参考路由和平台要求；HIG镜像、同步脚本与第三方材料许可未完整审查 |
| `design-taste-frontend`，Leonxlnx/taste-skill | 公司/产品营销网站 | 当前不采用。入口包含整屏 section、Hero、固定动效和颜色禁令，与高密度工具工作台及“不形成第二套模板”的要求冲突 | **REVIEW**：入口带 Stop hook，可运行 gate.mjs 并写 .taste-skill 状态；脚本/资产未审查，不安装或启用钩子 |

上述 REVIEW 表示采用原版前有需要处理的执行边界或策略问题；INCOMPLETE 表示只完成明确范围的候选筛选，材料覆盖不足以给整个包安全结论。未判定任何外部完整包 PASS，也未发现足以据此宣称整包恶意的证据。

## 具体风险与适配边界

1. **webapp-testing，需改写执行方式。** 快照 `webapp-testing-entry.md:14` 要求先执行 `--help`、后读脚本；`with_server.py.txt:68–75` 把传入 server 字符串交给 `shell=True`。若该字符串包含外部内容，会变成命令执行；这里只允许可信固定命令，项目继续采用结构化 argv。脚本以本地端口可连为 ready，不能证明端口属于新启动服务；最后仅 terminate/kill 所持 Popen 对象，未证明 Windows 子进程树完全退出。故不把它用于当前 Host/工作进程生命周期。模板中的 networkidle 也不能作为本项目持续流式界面的唯一就绪条件。
2. **accessibility-engineering，保留审查思路，调整运行入口。** `accessibility-engineering-entry.md:34–43` 与 `audit-a11y.sh.txt:33–49` 启动 npx 下载的工具。版本虽写明，仍存在包执行与环境依赖；本轮没有安装或运行。今后用隔离 URL、项目锁定依赖和 Windows 可用入口接入；脚本失败不等于“无缺陷”，人工读屏/DPI/IME缺项保持未测。
3. **performance-optimization，避免改动越界。** `performance-optimization-entry.md:153` 的提交建议与同节 revert，以及后文 RUM/CI命令，不是用户对提交、遥测或依赖安装的授权。只采用测量方法；不清理其他人的工作树，不给桌面应用无故增加上报链路，不改已有验收阈值来制造提升。
4. **taste-skill，结束钩子与风格冲突。** `taste-skill-entry.md:14–19` 的 Stop hook 查找并启动 Node gate，最多等待600秒，缺文件时也可能写入诊断状态；其脚本并未在本轮审查。入口后文要求按模板组合布局和动效，存在全局色相禁令。此为不采用原版的具体依据，不意味着目录给出的安全评级能证明钩子适合本项目。
5. **工程示例不成为产品授权。** embedded-systems 的具体芯片寄存器与 FreeRTOS 样例、mcp-builder 的广覆盖/工具执行建议，必须经本项目型号/版本/权限与任务范围核对。不能把 skill 加载视作批准接硬件、烧录、开网络服务、迁移 SDK 或自动安装产品插件。

## 本机已有技能与新技能的分工

- `ui-purpose-review`：本轮新建，用途/状态/噪声审查；保留品牌与必要密度，无固定配色/字体、无附带脚本或外部工具依赖。
- `unslop`：已有，适合视觉重设计参考，但其固定亮点/风格处理不替代本轮用户原则；本轮未启用、未改写。
- `e2e-testing`、`code-review`、qodo、trellis-check：已在会话技能目录中可用，后续在匹配任务中使用；本次没有再次审计这些已装包，也未证明它们已接入本项目门禁。
- 所有候选按当前任务选择，避免同时加载多套冲突的设计/审查/任务规划规则。

## 来源、版本与覆盖

用户给的入口是[Skill蓝皮书](https://agentskillshub.top/book/)。本轮从站点的公开 Markdown 分类页和只读检索读取候选，随后检查原仓库固定提交。未采用其安装命令、站点自述排名或安全标签作为本地授权。GitHub MCP 返回 Bad credentials 后，改用公开 GitHub API 与 raw 内容；未使用凭据、未执行下载内容。

站点发现来源：

- [UI设计](https://agentskillshub.top/best/ai-design.md)
- [代码审查](https://agentskillshub.top/best/code-review.md)
- [技能集合](https://agentskillshub.top/best/claude-code-skills.md)
- [重构](https://agentskillshub.top/best/refactoring.md)
- [浏览器自动化](https://agentskillshub.top/best/browser-automation.md)
- [提示词工程](https://agentskillshub.top/best/prompt-engineering.md)
- [Tauri检索](https://agentskillshub.top/.well-known/search?q=tauri)

原仓库版本（2026-12-10查询，完整提交ID；并非永久“最新版”）：

| 仓库 | 固定提交 | 候选入口 |
|---|---|---|
| anthropics/skills | `c82f95bc9d46711013adb11f692bcd915f559ce0` | [webapp-testing](https://github.com/anthropics/skills/blob/c82f95bc9d46711013adb11f692bcd915f559ce0/skills/webapp-testing/SKILL.md)、[mcp-builder](https://github.com/anthropics/skills/blob/c82f95bc9d46711013adb11f692bcd915f559ce0/skills/mcp-builder/SKILL.md) |
| addyosmani/agent-skills | `57d90c8b288b6d87787e6451f24af6e095ef4488` | [accessibility-engineering](https://github.com/addyosmani/agent-skills/blob/57d90c8b288b6d87787e6451f24af6e095ef4488/skills/accessibility-engineering/SKILL.md)、[performance-optimization](https://github.com/addyosmani/agent-skills/blob/57d90c8b288b6d87787e6451f24af6e095ef4488/skills/performance-optimization/SKILL.md) |
| awesome-skills/code-review-skill | `4850184dfd7765ea7b3c5c4e9b6cf8e0815ee7cb` | [SKILL.md](https://github.com/awesome-skills/code-review-skill/blob/4850184dfd7765ea7b3c5c4e9b6cf8e0815ee7cb/SKILL.md) |
| Jeffallan/claude-skills | `a9c76ea7dd65cf16ab1f035273a96baecd784a32` | [embedded-systems](https://github.com/Jeffallan/claude-skills/blob/a9c76ea7dd65cf16ab1f035273a96baecd784a32/plugin/skills/embedded-systems/SKILL.md) |
| dickwu/apple-design-skill | `f3379aca87f2c25ce934a121aefc7c1d2e8b0cdb` | [SKILL.md](https://github.com/dickwu/apple-design-skill/blob/f3379aca87f2c25ce934a121aefc7c1d2e8b0cdb/SKILL.md) |
| Leonxlnx/taste-skill | `952435f63acece7d2fcb4b4d3c1786c1c43603e0` | [SKILL.md](https://github.com/Leonxlnx/taste-skill/blob/952435f63acece7d2fcb4b4d3c1786c1c43603e0/skills/taste-skill/SKILL.md) |

源页、入口、文件树及选读 helper 的本地快照在 `artifacts/skill-scout-20261210/`，不位于技能发现目录。逐文件 SHA-256 清单为同目录 `snapshot-hashes.json`。许可文本已读取：两个 Anthropic 候选声明 Apache-2.0，Addy、awesome-skills及 Jeffallan 候选仓库为 MIT；这只记录读到的声明，不代表已核对所有引用/第三方资产的再分发许可。本轮没有复制第三方 skill 到发现目录，也没有把网站书籍正文打包进新技能。

## 新技能验证

`skill-creator/scripts/quick_validate.py .agents/skills/ui-purpose-review` 已通过。主Agent桌面推演覆盖：

| 场景 | 对照技能所得处理 |
|---|---|
| 仅审查烧录页：既有紫色品牌、设备型号、批准范围、取消请求未确认 | 不编辑；保留品牌与安全/对象信息；只有页面提前标成“已取消”才报真实状态错误 |
| 已授权修正工程列表：脉冲 LIVE、重复按钮提示、含 emoji 的用户文件名 | 删除假活动与复读提示候选；文件名原样保留；检查主要动作、焦点和长路径 |
| 静态代码审查，没有可运行 UI | 只报告源码证据及需确认项；不宣称读屏、DPI或实机状态验收 |

独立技能行为复核 Agent 因模型代理返回404（模型不可用）未产出结果；上述是主Agent推演，不是独立验收或真实 UI 测试。F06/F07 当前实现主线不变；本轮不关闭任何产品AP。

最终验证：技能结构检查通过；`node scripts/check-agent-context.mjs` 退出0（629链接、55包、205AP、26必需场景绑定，无失败）；修改文档diff检查通过；34份来源快照SHA-256复核无不匹配。未执行候选技能、真实UI或硬件验收。
