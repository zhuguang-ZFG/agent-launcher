# Embit：品牌、图标与命令帮助契约

日期：2026-12-05，2026-12-08更新。用户确认完整采用 **Embit**，应用、CLI、安装器、包元数据、字标与新默认目录均使用新名称；旧名仅供兼容读取和历史追溯。现行标志为黑曜底、暖白几何 **E**、青绿短线，完整英文名称为 Embit；原 CD 图形退出当前呈现，不再保留过渡品牌。仓库内 `docs/assets/chipdeck/` 是保留的源码路径，并非对外品牌。所有资源导出与应用/安装器/OS实际接线验收按真实证据记录，不能以规格定义冒充已安装运行。

## 1. 名称与身份

对外产品名为 **Embit**（官方大小写如此），描述“嵌入式开发 Agent 工作台”。CLI为 `embit`，Windows应用ID为 `io.embit.desktop`，内部包使用 `@embit/*`，Git tag前缀为 `embit-v`。新默认产品数据根为 `%LOCALAPPDATA%\Embit`，CLI状态目录为 `.embit`；既有旧根只按原物理身份和所有权兼容读取，无静默移动或新建第二权威。改名不改变历史OperationId、schema标识或原回执摘要。Embit的域名、商标及公共包名可注册性仍须在S12/S16公开发行前核验，不宣称已获得名称权利。

品牌主张为“懂工程、能动手、有证据、长经验”，具体产品行为沿总spec§1.2的七步工程主流程；在欢迎页/README/关于页说明，不把口号替代能力证据。产品覆盖MCU/嵌入式Linux/FPGA/PLC，各领域支持状态按实际adapter与验证矩阵展示。

### 1.1 产品版本与构建身份

唯一产品版本源为`runtime/product.json`，当前开发基线`0.1.0-alpha.1`，未公开发布。根package.json及lock根条目同步该值；`packages/contracts`的1.0.0为独立协议包版本，Pi固定版本与Host运行时版本也不冒充产品版本。F11/F12/S16从该文件生成CLI --version/JSON、关于页、安装器/卸载入口及GitHub文件名，不各处硬编码。图标源/导出manifest与产品版本分别有hash，包manifest绑定最终字节。

采用SemVer及alpha/beta/rc预发布序号；Git tag为`embit-v<version>`。Windows数字FileVersion采用major.minor.patch.buildNumber，四段均为0–65535，buildNumber按公开构建递增，当前0.1.0.1；完整SemVer写入ProductVersion/InformationalVersion并在UI/CLI显示。不能截断预发布号或只改标签冒充stable，应用数据schema、协议major、extension API及上游Pi版本独立协商，不随产品小版本盲升。

构建证据另记录真实commit、dirty/source-manifest摘要、工具锁、构建号、平台/架构与包摘要，源码树未提交时明确dirty；静态版本配置不写猜测的commit。F13检查UI/CLI/Host产品元数据、文件名与manifest一致，未知/缺失时构建失败；S16再核setup/bootstrap/ZIP、Windows文件属性/快捷方式/托盘与公开Release同版。版本或品牌更新不能搬用户配置根，旧Launcher仍保留自己的版本身份。当前版本文件与图标导出不等于产品安装包已完成。

品牌名称不作为ProjectId、RootOwner、SessionId或迁移键。不为改名批量改现有`AgentLauncher.*`项目、`%LOCALAPPDATA%\AgentLauncher`或凭据target。旧数据只经CutoverPlan迁入新根；产品数据根首选`%LOCALAPPDATA%\Embit`，若工程生命周期或恢复选择了隔离根，以实际RootOwner身份为准。禁止开机静默搬目录。

新平台聚焦嵌入式与项目开发。公益站签到、机场运营、泛 AI 教程、New API/CCS 管理与迁移及模型反代属于用户移出项。迁移预览列出不导入原因和原值位置。模型直连、必要连接设置和工作区迁移沿总 spec §1.1。工程工具从编辑器、任务、设置和统一命令面板可达。

标题格式为`<工程> — <当前页> — Embit`，无工程为`Embit`。程序未改名前，实际窗口标题可能仍显示旧内部名。关于页显示完整名、产品版本、包manifest digest、Pi派生基线、数据根、诊断和第三方许可。窗口、快捷方式、任务栏、托盘、安装/卸载入口使用相同名称，不把内部包名当用户文案。

商业品质覆盖应用、图形安装器、独立命令行安装器。安装器同样使用 Embit 品牌呈现、清晰中文步骤/路径/版本/签名状态和恢复说明；控制台使用文本层级和可读状态，纯文本/JSON与交互TTY分别验收。安装bootstrap的命令定义由[发行专项](2026-12-05-github-distribution.md)的安装控制面拥有，不能依赖尚未安装的F11业务CommandRegistry；二者复用品牌/术语/文档生成原则，不能将`/install`偷偷注册为Agent工具。

## 2. 图标与设计资产

### 2026-12-08：本轮视觉重设计

沿既有资产路径交付 Embit 几何 E 图形：黑曜底、暖白前景与青绿短线，横向使用完整 Embit 字标。16/20/24px与托盘使用同源简化图形，移除微字和细连接线，避免缩小后粘连；不要求完整五字母在16px可读。预览明确展示图形与完整名称的关系，应用的可访问名称与托盘提示使用 Embit。正式资源以矢量源为主，候选对比图保留为审美选择记录，不作为最终源摘要。

交付包括双主题SVG/横向字标、单色和小尺寸稿、双主题尺寸预览、源摘要、PNG与多帧ICO，以及桌面壳现有SVG引用资源的同步。资产校验通过仅代表设计/导出一致，不证明实际运行窗口、安装器、快捷方式、任务栏和托盘的OS验收；不为视觉改名更换旧数据身份或生产选包。颜色与源摘要以本次重导后的manifest为准，后文旧颜色描述只在与本轮manifest一致时适用。

单一来源为[资产清单](../../assets/chipdeck/manifest.json)，可查看[预览](../../assets/chipdeck/preview.html)；**不新造图标文件路径**。现行设计为黑曜几何 E 图形，英文完整字标使用 **Embit**。不以舟形 pictogram、金文「舟」、艹+舟合字或类似航行图形为现行官方标志，也不把宣传语做成标志元素。SVG/PNG/ICO沿既有路径与同一脚本维护；源稿对齐与导出不等于完整应用/安装器/OS 接线验收，实际窗口与托盘仍需逐入口验证。

| 资产 | 用途 | 约束 |
|---|---|---|
| `icon-light.svg` | 浅背景主图标/应用图标 | 64×64 viewBox；黑曜几何 E 图形，暖白前景及青绿连接线 |
| `icon-dark.svg` | 深背景高可见图标 | 明暗反转，不能依赖背景才能辨识 |
| `icon-monochrome.svg` | 单色工具栏/印刷/可模板化托盘 | inline SVG可用currentColor；栅格化必须明确前景色，透明背景 |
| `icon-small.svg` | ≤24px应用入口 | 专用 E 图形，与完整 Embit 字标在预览中对应；不要求完整五字母在16px可读 |
| `wordmark-light.svg` / `wordmark-dark.svg` | 启动页、关于页、README和可用的长横向位置 | 360×72横向构图；**Embit** 字标与产品描述有清楚层级。系统字体回退，不捆绑字体；图标不得低于可读尺寸 |
| `preview.html` | 16/24/32/48/64尺寸、横向字标与双主题样张 | 静态设计页，醒目标明功能待实现，不可冒充可运行应用 |

应用图标外沿留至少其边长1/8净空；不可拉伸或把正在运行/失败状态烘入品牌图标。16px任务栏入口采用专用 E 图形，单色稿在高对比度与反白情境保持清楚。运行状态用独立徽章与文字，不能只靠颜色；托盘提示含名称、任务数、待批准数和连接状态，未知状态照实显示。

使用系统中文/英文字体；代码优先Consolas并可配置等宽字体，仓库不捆绑未核许可商业字体。E方案的黑曜、暖白和青绿色值以最终manifest为准，品牌更新不自动改动整套工作台主题。浅底正文不用浅色强调色。组件布局/4.5:1正文对比/焦点/DPI继续遵守[UI规范](2026-12-05-agent-platform-ui.md)。

F12生成`apps/desktop/resources/brand/`下ICO、PNG与托盘资源，尺寸和名称由manifest.exports冻结；构建验证每尺寸实际存在、alpha边缘和ICO多帧。托盘图标在Windows深/浅任务栏实际查看；打包后快捷方式/任务栏不能出现默认Electron图标。macOS ICNS/template及Linux桌面图标在相应平台包实现时验证，不预先声称已支持。

每次Logo源稿变化后，须重算`manifest.json`的源hash，重导全部19个RGBA PNG和9帧ICO，并更新目标摘要/大小/渲染器证据。`node scripts/check-product-identity.mjs`核对产品版本、根package/lock、品牌名、图标/字标来源和全部图标导出文件；`--source-only`只验源稿，不能证明导出通过。预览须同时检查双主题 Embit 字标、16/20/24px与较大应用图标，核对小尺寸仍可读、不粘连或消失。导出属于设计资源准备，F12/S16仍须将同字节图标接入应用/安装器并验证实际窗口、快捷方式、任务栏与托盘。

## 3. 单一命令帮助定义

### 2026-12-08：Embit在CLI中的呈现

CLI呈现与Embit名称保持一致。首页用紧凑文字标题，不在终端强行输出PNG/ICO、半块像素画或依赖私有字体；首页完成后的后续轮次不重复大标题，窄终端保持单行标题。帮助首行仅显示名称、版本及简短用途。

### 2026-12-14：借鉴 Kimi Code 的语义配色层级

Embit CLI 借鉴 Kimi Code 对主强调、正文层级、成功、警告、错误等语义角色的组织方式，以及深浅主题适配的目标；保留 Embit 自有品牌识别，不复刻 Kimi 的标识、默认色值、TUI 布局或命令名称。Embit 的设计源色仍以本节前文品牌 manifest 为准。

- 终端样式必须经统一的轻量 helper 按 `brand`、`heading`、`ready`、`missing` 等语义角色输出；命令 handler 不得散落自定义 ANSI 序列。状态始终同时显示文字，不能只靠颜色区分。
- CLI 使用标准 ANSI 语义色，继承终端用户配置的调色板与深浅外观；不强制 RGB 前景/背景，不绘制大面积背景色，不假定可以可靠读取终端背景。色彩角色应清楚区分层级，避免降低中文正文可读性。
- 仅当目标输出流确为 TTY、`TERM` 不是 `dumb` 且 `NO_COLOR` 未设置为非空值时启用颜色。重定向、管道、日志、`--json` 和不支持颜色的终端必须无 ANSI 控制序列；`NO_COLOR` 优先。不得为无色模式改变文字、JSON schema、状态或退出码。
- 当前先在裸 TTY 首页应用标题、分区标题与就绪/缺项标记的样式。其他 CLI 输出只有在沿用同一角色和输出边界并有相应回归后才能着色。当前不新增独立主题文件、持久化主题偏好、命令行 flag 或依赖；未来主题选择须复用统一配置与验收，不建立第二份设置来源。

单次任务、重定向、日志与 JSON 不插入装饰字标、终端控制码或欢迎文案，JSON stdout 保持协议要求。Windows快捷方式可使用同源ICO；终端标签页/窗口图标依终端宿主或显式配置决定，不能声称运行`embit`必然替换Windows Terminal图标。`AP25.02`覆盖首页的 TTY、有色/无色、重定向与 JSON 边界；TTY 颜色自测通过不代表已验证所有 Windows Terminal 配色、辅助功能设置或真实终端外观。

[命令专项](2026-12-05-commands-build-simulation-performance.md)的CommandRegistry仍是ID、参数、权限和执行的权威。帮助、CLI、slash、菜单与Agent看到同一安装版本；手写[命令手册](../../CHIPDECK-COMMANDS.md)是产品目标说明，不是一份额外运行时注册表。

`CommandDefinition`增加`help: CommandHelp`；F04拥有schema，F11/F12消费，S06校验扩展贡献。类型最小契约：

```typescript
interface CommandHelp {
  summary: string;
  parameterDescriptions: Record<string, string>; // 键须是inputSchema实际property
  examples: Array<{ title: string; invocation: string; expected: string }>;
  prerequisites: string[];
  effects: string[];
  outputDescription: string;
  cancellation: { supported: boolean; description: string };
  errors: Array<{ code: string; meaning: string; recovery: string }>;
  relatedCommandIds: string[];
  introducedIn: string;
}
interface CommandHelpResult {
  registryRevision: number;
  definitionDigest: string;
  commandId: string;
  commandVersion: string;
  help: CommandHelp;
  overview: CommandOverview; // 命令专项§2.1：目录状态及actionNames，不是动作enabled
  usage: { slash?: string; cli?: string }; // 从argumentBindings生成
}
// 通过registry按当前QueryContext读取；不扫描设备、不安装、不请求模型。
// help(commandId, context): Promise<CommandHelpResult>
```

`/help --command embedded.build`和`embit help --command embedded.build`查同一ID；无`--command`列分组、搜索与目录状态。允许`--command build`作为唯一别名查找，多个扩展别名冲突返回AmbiguousCommand并列规范ID，不猜。未知命令返回UnknownCommand并保留原输入；帮助缺必要字段或缺中文释义返回InvalidCommandDefinition，扩展不进入可执行注册表。

CommandHelpResult与overview的命令ID/version/definitionDigest必须一致。总览的registered只表示可以浏览贡献，actionNames及各分支条件来自同版actionPolicies，不生成代表整条命令“已可执行”的布尔值。无具体action/参数时仍能读全部帮助；打开详情、复制模板或接受补全不隐式prepare/preview。选择具体动作与参数草稿后，UI/CLI按命令专项§2.1调用同一`availability(CommandAvailabilityRequest)`，展示与其action、参数摘要和查询关联匹配的结果；needs-input定位缺项，正常查询不因另一写入分支缺权限被禁用。每项检查仍只是提示，不产生批准或执行权。

每个命令详情必须同时解释：做什么、前置条件、所有参数/默认值/互斥、实际副作用、正常输出、取消与未知状态、常见错误及下一步。`CommandHelp.parameterDescriptions`只描述业务inputSchema的property；上下文/input-file/preview/approval/operation-id等外层控制flag的说明、互斥和usage由同版共享CLI控制schema生成并合并展示，不伪造业务property，也不再建命令注册表。没有可用设备/模型时仍能看说明，状态显示缺项并指向配置。尚未安装贡献仅能在“产品规划”资料中出现；不可把未实现命令注册成执行成功的空handler。

**中文释义强制项（2026-12-06）：** 全部进入可执行注册表的命令——核心命令与S06扩展贡献同一规则——`summary`、`parameterDescriptions`的每个业务property条目、`examples[].title`与`examples[].expected`、`prerequisites`、`effects`、`outputDescription`、`cancellation.description`、`errors[].meaning`与`errors[].recovery`，以及由同版共享CLI控制schema生成并合并的外层控制flag说明，都必须是可以直接阅读的中文释义。`commandId`、别名、flag名、错误码、路径、芯片/板卡/工具链型号、版本号与第三方专有名词保持原样不翻译；`examples[].invocation`保持真实可解析语法，不中文化。中文释义随同版schema与argumentBindings一起进入`definitionDigest`，改释义即改定义版本，旧帮助不作为授权。缺任一必需项、写成非中文或与同版schema不一致的贡献返回`InvalidCommandDefinition`，该贡献不进入可执行注册表，也不生成占位空handler；错误只显示原ID与缺失字段，不猜测译文。已安装扩展升级后若失去中文释义，按撤权/重新注册处理，不静默保留旧英文条目。UI帮助页、命令面板、斜杠补全候选、CLI `--help`与`help --command`及错误页显示同一份中文释义，不各自另写；每个补全候选在ID之外必须带中文说明和当前不可用原因，目录分组标题与状态文案用中文，`registered`/`actionNames`等标识保持原样。手写命令手册与运行时释义按同一来源互校，手册缺中文或与注册表不一致属文档缺陷，不能替代注册表的中文释义。

例子按统一parser解析并按Schema验证；用于文档检查的解析/验证不能调用execute。含`<id>`的模板显示“请替换”，可复制按钮复制模板不自动执行。错误页优先中文解释和恢复入口，保留技术code供诊断；权限说明复用当前已授权范围，不因查帮助要求批准。AP25.01/.02/.04核对同屏query/apply不同可用性、未选action/缺输入、只改参数/换视图后的旧响应、伪action与插件版本变化；帮助/目录/可用性调用期间模型、设备、领域prepare及插件入口计数均0。

## 4. 命令动作与CLI组织

完整规范ID/flags映射见手册；核心业务入口采用`embit command <规范ID> <同名flags> [--json]`，与slash同一argumentBindings。`command`是受控命令分发器，不是任意shell。便捷CLI `project inspect`、`agent run/status/cancel/resume`、`doctor`保留F11既有接口；按命令专项§2.6补裸TTY首页、`setup`、`project list`、`agent sessions`与交互多轮。它们转为相同服务请求，不能另写状态/取消/配置实现。CLI顶层`--help`和`--version`离线可用，`--version --json`列包版本/协议版本，不触发模型登录。发行入口为同包`embit.cmd`，可选加入PATH；开发bin和包内入口均消费产品版本唯一源。详细首用、TTY/无TTY、UTF-8、单JSON/等待/退出语义及同版手册由命令专项§2.6和手册§7–8约束，不只验命令目录存在。

运行中P1第二次发送返回ResourceBusy并保留当前草稿；后续S10实现并通过后才启用公共SessionInputEntry的queue/steer，UI明确“排队下一轮/引导当前轮”，不能都叫“发送”。`/cancel`为独立控制通道；父任务停止范围与TaskRunTree一致，无关终端和其他根任务不能被误杀。命令帮助把取消确认与副作用撤销分开解释；不支持能力使用CapabilityUnsupported，依赖未就绪使用CapabilityUnavailable，不能另写颠倒名称的错误码。

`memory.manage /memory`纳入正式命令范围：list/search/inspect有界只读；propose用MemoryProposal DTO保存候选，feedback用MemoryFeedbackRequest追加原召回快照/记录版本的反馈，两者不引用不存在的变更计划；confirm/revise/retract/share/forget/import使用MemoryChangeRequest→MemoryChangePlan，export使用MemoryExportRequest→MemoryExportPlan。CLI通过`--input-file <受控JSON> --preview`形成领域预览及外层CommandPreview，执行只引用`--preview-id/--preview-digest`，已有范围不足时提供approval；原领域planId/planDigest封存在外层意图中，一次授权供原服务使用，不重复弹窗。plan type/action/root/项目/scope/集合或版本不匹配拒绝，预览不执行记忆写入/模型/设备。反馈本身不改事实或检索权重，纠正仍独立revise/retract，帮助区分“反馈已记录”和“修订已应用”。

scope统一为working/session/project/user/shared-collection；shared-collection显式`--collection`，working使用task-run/attempt上下文，其余按实际session/project/root身份解析，缺条件拒绝。结构化输入的纯schema校验不自动打开嵌套路径/URL；只在声明允许的位置通过ContentService封存inline-text。来源不可读或JSON出错时仅返回字段位置和脱敏诊断，不显示正文/秘密。具体请求、计划和输入上限以[记忆专项](2026-12-05-agent-platform-memory.md)及命令专项§2.5为准，记忆文本不能升级系统权限。

`system.manage /system`统一inspect/validate/configure/deploy/diagnose/test/export；参数/请求类型按[系统集成专项](2026-12-05-embedded-system-integration.md)与命令§2.5。inspect/validate/diagnose只读已有声明和证据，不能从查询跳到SSH/生成器/模型；configure/deploy/test/export沿同一冻结预览及计划执行，配置生成与ChangeSet应用分别新预览/新操作。export通过已有Artifact服务按SystemEvidenceExportPlan写入受控本地目的地，预览说明证据/来源范围、覆盖与容量，不启动硬件/模型或隐式网络外发。多action命令的帮助与可用性按同版actionPolicies展示实际副作用和条件，不能为inspect要求deploy权限，也不能把deploy写成只读。E18–E20负责实际系统服务，F11只提供共用入口；未交付动作不能注册成功空实现。

embedded.build帮助同时解释原单构建flags和互斥的SystemBuildRequest输入分支；后者冻结多组件SystemBuildSet及原BuildPlan，不能把多个domain当互不归属的调用。外层worktree参数绑定真实工程/源码身份，不按最近使用猜测。`knowledge.manage /knowledge`的status/check/accept/policy/research与`engineering.choose /choose`的prepare/evaluate/record/adopt按[知识维护与选型专项](2026-12-05-knowledge-maintenance-selection.md)同版schema说明；status本地有界查询，accept使用KnowledgeAcceptancePlan、research使用ResearchPlan，其他实际动作冻结DTO。research帮助说明查询本身的research外发权限、cache-only与在线模式、字节/时间/成本上限；prepare零网络，免费资料不等于模型费用为零。prepare/adopt明确“仅预览”，拒绝execute/approval；帮助不能把采用清单写成已安装/已修改。S18负责实际维护/评测闭环，F11共用层不提前声称交付。

`project.files /files`的list/inspect/dependencies/impact/pack/rules/ownership按[文件依赖分类专项](2026-12-05-file-dependency-context.md)同版帮助由E21贡献；查询有界并显示截断/unknown，graph与真实工作树绑定。pack/ownership仅生成候选清单，不授予写入；rules使用FileClassificationRulePlan按CAS修改分类设置。帮助明确哪些输入是typed file、分页/深度上限及仅预览动作，不能将“ownership预览”写成已锁定文件或把依赖缺失当不存在。

`model.manage /models`由S01/S04贡献，和`session.select-model /model`分开；按[模型配置专项](2026-12-05-model-configuration.md)展示来源/准确模型ID、inherit/omit/explicit、参数支持证据、角色继承、分阶段探测及实际费用。帮助明确保存/发布不调用模型、test的实际网络/费用、旧在途冻结与新请求生效；Flash预设不承诺模型能力，不能把连接成功写成工具/视觉均验证。

模型命令按实际已注册的直连动作生成帮助。首次保存草稿取得 configurationRef，再显式测试、发布和绑定角色。帮助说明 typed 输入、计划类型、网络与费用，依据原回执查询或取消已发起的测试。

`session.mode /mode`由F11复用F09的SessionService贡献，S10扩展完整模式；[模式专项](2026-12-05-agent-modes.md)固定query/apply两action。query使用显式session返回本地模式/能力快照；apply以SessionModeChangeRequest输入或同类SessionModeChangePlan生成外层预览，再仅preview-id/digest执行，已有授权覆盖时不重复询问。帮助分别说明WorkMode、ExecutionPolicy、EvidenceEnvironment、布局预设与PromptRole/ModelRole；query不索取写权限，apply只改模式/CAS及新操作准入，不运行模型/设备或补发旧输入。自动策略必须有限额，旧在途与后续模式分栏；queue/steer仍是输入投递mode。模式不可用、参数/会话冲突和旧预览失效均保留草稿。

`/mode`补全候选来自当前Registry/schema与实际模式能力，不猜九模式全部已交付；接受候选不切模式/执行命令。补全后若query携apply参数、input-file与plan重复、session不一致或自动限额缺失，指出冲突且不自动删值；IME确认、Tab/Enter接受候选不能沿同一事件继续发送。模式与模板的映射引用明确发布版本，learn帮助限定嵌入式/项目开发，不能因为选学习模式而加载全库教程。

`project.integrate /integrate`与`project.task /project-task`由E22按[四项目专项](2026-12-05-local-project-integration.md)贡献。帮助区分仅注册原目录引用、元数据导出/路径重绑、逐模块能力候选与实际主机任务；给typed输入/分页/限额/取消和原OperationId恢复路径。普通打开/盘点不执行脚本，主机任务不假称MCU编译或实板验证；无个人绝对路径/正文/凭据进入发行帮助样例。

命令帮助须说明`--operation-id`与业务目标`--operation`不同。CLI首次发送前将冻结请求封存为受控Artifact，并原子保存根/身份、envelopeRef、原requestDigest/authorizationBinding及预览引用的客户端恢复文件，未持久不执行。响应丢失按原ID/原冻结文件查Journal，恢复入口不重新读input-file、不prepare新上下文、不替换批准；修改原输入/定义/模型也不能改变旧摘要。恢复文件不是执行权威，来源/权限和当前停止状态仍由服务核对；文件缺失/损坏时只读查询并诊断，不重建旧请求。F11的帮助/错误及AP02.05/AP22.01用例必须展示这一流程。

## 5. 错误、示例与验收

| 输入/情况 | 必须结果 |
|---|---|
| 查询build帮助，未装工具链 | 完整说明＋缺依赖原因；不下载工具、不执行构建 |
| 旧帮助版本下点击执行，新definitionDigest已变化 | 重新预览实际参数/权限；旧帮助不作为授权 |
| 帮助例子写`/build --profil x` | 文档/贡献校验拒绝未知flag；不能静默忽略 |
| 复制`/open --path "D:\工程 A"` | Windows路径保持反斜杠原样；粘贴不自动提交 |
| 运行中关闭窗口再从托盘打开 | 原任务与草稿保留；图标是同一产品，任务状态依公共快照 |
| 替换产品名称后访问旧配置 | 继续通过既有迁移入口只读预览，不按新名字直接创建空配置覆盖旧配置 |
| /mode query携带input-file或apply同时给input-file与plan | 同版schema拒绝并保留草稿；不会执行模式变更或模型调用 |
| 活动build期间切ask或只换布局 | 帮助和UI分别显示原在途/后续绑定；已发结果不改写，布局零工具调用，unknown不补跑 |
| 核心或扩展贡献只给英文释义、缺中文释义字段或释义与同版schema不一致 | InvalidCommandDefinition；该贡献不进可执行注册表、不生成空handler，显示原ID与缺失字段，不猜译文；补全/目录/帮助不出现该命令 |

AP12.01/02/05检查图标尺寸、主题/DPI、焦点和命令帮助真实指针；AP12.04检查运行窗口、任务栏与托盘图标的实际品牌和同版摘要；AP13.03/.07检查已安装入口、快捷方式和升级/回滚包使用冻结ICO，无默认Electron图标且与品牌manifest摘要一致，并验证旧数据不隐式搬迁；AP25.01/.02覆盖每个核心命令的帮助、flags与parser一致性，AP28.10覆盖记忆帮助，AP16.04–.06覆盖模式/策略/环境说明与真实切换。视觉静态检查不替代这些应用验收。

错误做法：每处手写一份`/build`参数说明、品牌改名同时更换旧数据目录。正确做法：schema生成参数/usage并附同版解释；品牌只改显示和新包标识，迁移由有证据的事务执行。
