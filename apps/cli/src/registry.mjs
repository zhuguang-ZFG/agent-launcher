// Embit 业务命令注册表（单一来源）：/斜杠、命令面板与 `embit command` 共用。
// 中文释义缺一即 InvalidCommandDefinition；commandId、flag、错误码保持原样不翻译。

import { InvalidCommandDefinition, validateCommandHelp } from "./command-help.mjs";
export { InvalidCommandDefinition };

const service = {
    target: "工程目标/修订服务未随本 CLI 发行提供",
    modelConfig: "直连模型配置服务（E17）未随本 CLI 发行提供",
    sessionMode: "工作模式服务未随本 CLI 发行提供",
    environment: "环境配置快照服务未随本 CLI 发行提供",
    build: "嵌入式构建适配器（E18）未随本 CLI 发行提供",
    clean: "构建目录清理服务（E18）未随本 CLI 发行提供",
    test: "测试适配器（E18）未随本 CLI 发行提供",
    flash: "烧录与设备绑定服务（E19）未随本 CLI 发行提供",
    monitor: "串口控制台服务（S10/E19）未随本 CLI 发行提供",
    debug: "调试会话服务（E19）未随本 CLI 发行提供",
    simulation: "仿真引擎适配器（E18/E19）未随本 CLI 发行提供",
    measurement: "测量仪器采集服务（E19）未随本 CLI 发行提供",
    performance: "性能实验服务（E19）未随本 CLI 发行提供",
    task: "任务簿与运行状态服务（CLI 无权威回执来源）",
    mcpManaged: "MCP 受管连接、授权预览与目录发现服务未接入本 CLI",
    history: "本 CLI 尚未接入受权会话历史与分支服务",
    memory: "记忆服务未随本 CLI 发行提供",
    system: "系统图与部署服务（E18–E20）未随本 CLI 发行提供",
    knowledge: "知识维护服务未随本 CLI 发行提供",
    choose: "工程选型服务未随本 CLI 发行提供",
    files: "文件分类与依赖图服务未随本 CLI 发行提供",
    integrate: "工程接入盘点服务未随本 CLI 发行提供",
    projectTask: "受管主机任务服务未随本 CLI 发行提供",
    pluginToggle: "插件启用/停用需要 Pi 配置 TUI 与执行边界确认，本 CLI 发行不代执行",
};

export const AVAILABLE = { state: "available" };
export const PI = { state: "available", backend: "pi" };
export const LOCAL = { state: "available", backend: "local" };
export function unavailable(reason) {
    return { state: "unavailable", reason };
}

const S = (name, value, help) => ({ name, value, help });
const REQ = "required", OPT = "optional", FLAG = "flag";

export const COMMANDS = [
    {
        id: "project.open", aliases: ["open"],
        summary: "打开工程目录并记录关联，返回工程 ID 与识别候选；不执行项目脚本",
        params: [S("path", REQ, "工程目录的绝对路径；只做存在性与只读标记识别"),
            S("preview", FLAG, "生成只读预览并冻结关联范围，不写入关联"),
            S("preview-id", OPT, "执行时引用已冻结预览 ID"),
            S("preview-digest", OPT, "执行时引用已冻结预览摘要"),
            S("operation-id", OPT, "本次执行的幂等身份（UUID）")],
        preview: "write", availability: LOCAL,
        example: ["预览工程关联", "--path C:\\work\\demo --preview", "返回工程候选、预览 ID 与摘要"],
        prerequisite: "先用 --path 和 --preview 生成预览。提交时提供同一状态根中的 --preview-id 与 --preview-digest，不能再提供 --path。",
        output: "预览返回关联范围和摘要，提交返回工程 ID、识别候选和操作 ID。",
        effect: "预览会保存快照。提交后记录工程关联，工程源文件保持原样。",
    },
    {
        id: "project.git", aliases: ["git"],
        summary: "检查仓库状态和差异，按预览暂存、撤销暂存、提交、推送或撤销变更",
        params: [S("action", REQ, "仓库动作，写入须冻结仓库、工作树及变更范围"),
            S("input-file", OPT, "用于预览的仓库变更请求文件"), S("preview", FLAG, "仅预览指定动作")],
        actions: ["status", "diff", "stage", "unstage", "commit", "push", "revert", "discard"],
        availability: unavailable("本 CLI 尚未接入 Git 工作树核对、变更预览与提交服务"),
    },
    {
        id: "project.select-target", aliases: ["target"],
        summary: "选择后续操作使用的已有目标修订；正在执行的目标保持冻结",
        params: [S("target", REQ, "已有 TargetId")],
        availability: unavailable(service.target),
    },
    {
        id: "session.select-model", aliases: ["model"],
        summary: "为会话切换模型绑定并生成配置预览；在途请求不切路由、不重放",
        params: [S("binding", REQ, "已有模型绑定 ID"), S("session", OPT, "默认当前会话")],
        availability: unavailable(service.modelConfig),
    },
    {
        id: "session.mode", aliases: ["mode"],
        summary: "查询或预览/应用后续工作模式；不直接运行模型或工具",
        params: [S("action", REQ, "动作：query 或 apply"), S("session", REQ, "显式会话上下文"),
            S("input-file", OPT, "SessionModeChangeRequest 输入文件"), S("plan", OPT, "现成模式计划引用"),
            S("digest", OPT, "计划摘要"), S("preview", FLAG, "预览"), S("preview-id", OPT, "预览 ID"),
            S("preview-digest", OPT, "预览摘要"), S("operation-id", OPT, "幂等操作 ID")],
        actions: ["query", "apply"], availability: unavailable(service.sessionMode),
    },
    {
        id: "session.history", aliases: ["history"],
        summary: "在已获授权的本地会话历史中分页浏览或搜索",
        params: [S("action", REQ, "列出会话 list 或搜索历史 search"), S("query", OPT, "搜索词，search 必需"),
            S("include-archived", FLAG, "包含归档会话"), S("cursor", OPT, "上一页返回的游标"), S("limit", OPT, "每页条数")],
        actions: ["list", "search"], rules: [{ whenAction: { search: ["query"] } }],
        availability: unavailable(service.history),
    },
    {
        id: "session.fork", aliases: ["fork"],
        summary: "从已结算的会话边界预览分支，保留来源会话",
        params: [S("session", REQ, "来源会话 ID"), S("input-file", OPT, "含来源修订与分支点的 SessionForkRequest 文件"),
            S("preview", FLAG, "检查保留的消息前缀与移除的后缀")],
        availability: unavailable(service.history),
    },
    {
        id: "session.answer", aliases: ["answer"],
        summary: "向指定会话中等待答复的问题提交回答，核对问题修订",
        params: [S("session", REQ, "问题所属的会话 ID"), S("question", REQ, "待答复的问题 ID"),
            S("revision", REQ, "问题修订号"), S("answer", REQ, "回答内容，请勿输入凭据")],
        availability: unavailable("本 CLI 尚未接入会话问题核对与答复服务"),
    },
    {
        id: "session.resume", aliases: ["resume"],
        summary: "检查会话兼容性与权限并恢复；不重放未知工具",
        params: [S("session", REQ, "会话 ID；沿 Pi 会话存储校验"),
            S("mode", OPT, "运行时模式；默认 ask（与 agent run 同名）"),
            S("domain", OPT, "随包领域模板；可省略"),
            S("skill", OPT, "随包技能；可重复，最多 5 个（与 agent run 同名）")],
        example: ["核对已有会话", "--session demo --json", "返回会话文件和工作目录信息"],
        prerequisite: "请将 demo 替换为能在当前会话存储中查到的 ID。",
        effect: "JSON 或重定向仅核对会话。交互终端会保存提交记录并打开 Pi。",
        availability: LOCAL,
    },
    {
        id: "environment.inspect", aliases: ["env"],
        summary: "读取已有工具版本与缺项快照；不自动安装或执行探测",
        params: [S("profile", REQ, "环境配置 ID")],
        availability: unavailable(service.environment),
    },
    {
        id: "hardware.inspect", aliases: ["hardware"],
        summary: "只读解析 KiCad 原理图、网表、ERC 报告、立创专业版 SCH/PCB、Eagle 原理图、CSV 物料表、PDF 文本或 ngspice 工作点日志，返回结果和来源摘要",
        params: [S("path", REQ, "KiCad .net、.kicad_sch、.erc.json、立创 .esch、.epcb、Eagle 6–9 XML、单行记录 CSV、含未压缩 ASCII 文本的简单 PDF 1.x 或 ngspice .log 文件路径"), S("ref", OPT, "按位号查看元件和已知引脚、网络，例如 U1"),
            S("format", OPT, "markdown 将 ERC 或仿真报告输出到终端，与 --json 互斥")],
        example: ["查看原理图引脚", "--path demo.kicad_sch --ref U1", "返回指定器件的引脚、网络和来源摘要"],
        prerequisite: "请替换为可读且格式受支持的文件，位号须在文件中存在。",
        effect: "只读解析本地文件，不运行工程脚本或操作设备。",
        availability: LOCAL,
    },
    {
        id: "hardware.review", aliases: ["review"],
        summary: "只读列出单条网络边的审核历史或当前断言；写入需 Host authority 上下文（未接）",
        params: [S("request", REQ, "只读审核请求 JSON 绝对路径（history/current）")],
        example: ["查阅审核记录", "--request C:\\work\\history.json", "返回历史记录或当前断言"],
        prerequisite: "请替换为已有审核请求文件的绝对路径。",
        effect: "只读查询，不提交或撤回审核决定。",
        availability: LOCAL,
    },
    {
        id: "embedded.configure", aliases: ["configure"],
        summary: "生成 BuildPlan 与配置产物；可运行工程配置脚本，需 process 范围授权",
        params: [S("profile", REQ, "环境配置"), S("config", REQ, "已保存配置 ID")],
        availability: unavailable(service.build),
    },
    {
        id: "embedded.build", aliases: ["build"],
        summary: "编译工程并逐组件返回诊断与 manifest；执行编译进程，不隐式烧录",
        params: [S("profile", OPT, "单构建：环境配置"), S("configuration", OPT, "单构建：配置名，如 Debug"),
            S("intent", OPT, "单构建：incremental 或 rebuild"), S("input-file", OPT, "多组件：SystemBuildRequest 输入文件"),
            S("preview", FLAG, "多组件预览"), S("preview-id", OPT, "预览 ID"), S("preview-digest", OPT, "预览摘要"),
            S("operation-id", OPT, "幂等操作 ID")],
        availability: unavailable(service.build),
        rules: [{ oneOfGroups: [["profile", "configuration", "intent"], ["input-file"]] }],
    },
    {
        id: "embedded.clean", aliases: ["clean"],
        summary: "清理适配器登记的生成目录；只删除已核对归属的目录",
        params: [S("directory", REQ, "适配器登记的 buildDirectoryId")],
        availability: unavailable(service.clean),
    },
    {
        id: "embedded.test", aliases: ["test"],
        summary: "执行测试配置并产出证据；profile 明确 host、simulation 或 hardware 资源范围",
        params: [S("profile", REQ, "测试配置"), S("filter", OPT, "适配器声明的过滤表达式")],
        availability: unavailable(service.test),
    },
    {
        id: "embedded.flash", aliases: ["flash"],
        summary: "烧录并校验固件到已核对设备；写设备，绑定芯片与固件偏移",
        params: [S("artifact", REQ, "固件 ID"), S("device", REQ, "设备绑定 ID")],
        availability: unavailable(service.flash),
    },
    {
        id: "embedded.monitor", aliases: ["monitor"],
        summary: "打开串口或虚拟控制台会话；连接占用端口，不自动发送数据",
        params: [S("profile", REQ, "串口/虚拟控制台配置")],
        availability: unavailable(service.monitor),
    },
    {
        id: "debug.start", aliases: ["debug"],
        summary: "启动调试会话；attach/launch/reset/download 影响须在预览中明确",
        params: [S("profile", REQ, "调试配置"), S("artifact", REQ, "符号/固件 ID")],
        availability: unavailable(service.debug),
    },
    {
        id: "simulation.start", aliases: ["sim", "simulate"],
        summary: "启动虚拟仿真会话并标明引擎来源；不因不支持自动改用真实硬件",
        params: [S("profile", REQ, "仿真配置"), S("artifact", REQ, "固件 ID")],
        availability: unavailable(service.simulation),
    },
    {
        id: "measurement.capture", aliases: ["capture"],
        summary: "按预览的通道、时限与触发配置采集测量并返回仪器信息",
        params: [S("profile", REQ, "采集配置")],
        availability: unavailable(service.measurement),
    },
    {
        id: "performance.plan", aliases: ["perf"],
        summary: "生成性能计划预览；不直接启动优化或板上实验",
        params: [S("profile", REQ, "性能配置"), S("candidate", REQ, "不可变候选引用")],
        availability: unavailable(service.performance),
    },
    {
        id: "task.status", aliases: ["status"],
        summary: "查询权威运行/等待/取消/终态；不从日志猜测结果",
        params: [S("operation", OPT, "操作 ID"), S("task", OPT, "任务 ID")],
        availability: LOCAL,
        rules: [{ exactlyOne: ["operation", "task"] }],
        example: ["查询操作", "--operation 00000000-0000-4000-8000-000000000001", "返回运行状态和原操作 ID"],
        prerequisite: "请替换为当前状态根中的操作 ID 或任务 ID，两者只能选一个。",
        effect: "查询原任务，不重新提交或取消。",
    },
    {
        id: "task.cancel", aliases: ["cancel"],
        summary: "取消操作并返回进度与最终回执；父任务涵盖所属子任务",
        params: [S("operation", REQ, "要停止的操作 ID"), S("operation-id", OPT, "本次取消调用自身的幂等 ID")],
        example: ["请求停止任务", "--operation 00000000-0000-4000-8000-000000000001", "返回取消请求的处理结果和任务状态"],
        prerequisite: "请替换为确实需要取消的本地操作 ID。",
        effect: "请求停止目标任务，已发生的修改保留。请用 task.status 确认终态。",
        availability: LOCAL,
    },
    {
        id: "extension.mcp", aliases: ["mcp"],
        summary: "管理 MCP 服务器：列出、登录/登出（Pi 底座）；受管连接动作未实现",
        params: [S("action", REQ, "动作：list/status/connect/disconnect/prompt/login/reauthenticate/logout/discover"),
            S("server", OPT, "服务器名"), S("prompt", OPT, "prompt 名"), S("arguments", OPT, "prompt 参数 JSON 对象"),
            S("input-file", OPT, "登录/发现等结构化输入"), S("preview", FLAG, "预览"), S("preview-id", OPT, "预览 ID"),
            S("preview-digest", OPT, "预览摘要"), S("operation-id", OPT, "幂等操作 ID")],
        actions: ["list", "status", "connect", "disconnect", "prompt", "login", "reauthenticate", "logout", "discover"],
        availability: PI,
        example: ["查看 MCP 服务器", "--action list", "返回服务器列表"],
        prerequisite: "需要随包 Pi。login 和 logout 仅支持兼容入口 --server，受管预览及提交不可用。",
        output: "list 返回服务器列表。Pi 登录和登出成功时返回服务器名与操作回执。",
        effect: "list 通过 Pi 查询配置。login 和 logout 会直接调用 Pi 改变认证状态，可能需要交互。",
        actionAvailability: {
            status: unavailable(service.mcpManaged), connect: unavailable(service.mcpManaged),
            disconnect: unavailable(service.mcpManaged), prompt: unavailable(service.mcpManaged),
            reauthenticate: unavailable(service.mcpManaged), discover: unavailable(service.mcpManaged),
        },
    },
    {
        id: "extension.skill", aliases: ["skill"],
        summary: "列出、检查或加载固定版本技能；加载文本不授予脚本权限",
        params: [S("action", REQ, "动作：list、inspect 或 load"), S("id", OPT, "技能 ID"), S("version", OPT, "固定版本；inspect/load 必需")],
        actions: ["list", "inspect", "load"], availability: LOCAL,
        example: ["查找可用技能", "--action list", "返回技能清单及来源"],
        prerequisite: "读取当前技能目录及随包清单。inspect 和 load 需要已列出的固定版本。",
        output: "list 返回清单，inspect 返回来源和版本等元数据，load 返回技能文本。",
        effect: "list 列出技能，inspect 读取元数据，load 返回文本。三个动作均不执行脚本。",
        rules: [{ whenAction: { inspect: ["id", "version"], load: ["id", "version"], list: [] } }],
    },
    {
        id: "extension.plugin", aliases: ["plugin"],
        summary: "查看 Pi 插件（包）清单与来源版本；启用/停用未随本发行提供",
        params: [S("action", REQ, "动作：list、inspect、enable 或 disable"), S("id", OPT, "包来源 ID"), S("scope", OPT, "项目/工作区上下文")],
        actions: ["list", "inspect", "enable", "disable"], availability: LOCAL,
        example: ["查看插件来源", "--action list", "返回已配置的插件包列表"],
        prerequisite: "按当前目录与用户的 Pi 设置查询。inspect 需要包来源 ID。",
        output: "list 返回配置中的包清单，inspect 返回指定包的配置条目。",
        effect: "list 和 inspect 只读取配置，不加载插件或改变启用状态。",
        actionAvailability: { enable: unavailable(service.pluginToggle), disable: unavailable(service.pluginToggle) },
        rules: [{ whenAction: { list: [], inspect: ["id"], enable: ["id", "scope"], disable: ["id", "scope"] } }],
    },
    {
        id: "memory.manage", aliases: ["memory"],
        summary: "记忆查询、候选与变更/导出预览；跨项目共享不改变来源访问权",
        params: [S("action", REQ, "动作：list/search/inspect/propose/feedback/confirm/revise/retract/share/forget/import/export"),
            S("id", OPT, "记忆 ID"), S("query", OPT, "检索词"), S("scope", OPT, "范围：working/session/project/user/shared-collection"),
            S("collection", OPT, "shared-collection 的集合 ID"), S("plan", OPT, "现成计划引用"), S("digest", OPT, "计划摘要"),
            S("input-file", OPT, "结构化输入文件"), S("preview", FLAG, "预览"), S("preview-id", OPT, "预览 ID"),
            S("preview-digest", OPT, "预览摘要"), S("operation-id", OPT, "幂等操作 ID")],
        actions: ["list", "search", "inspect", "propose", "feedback", "confirm", "revise", "retract", "share", "forget", "import", "export"],
        availability: unavailable(service.memory),
    },
    {
        id: "system.manage", aliases: ["system"],
        summary: "系统图、配置检查、部署、运行证据与导出；各动作显示实际副作用",
        params: [S("action", REQ, "动作：inspect/validate/configure/deploy/diagnose/test/export"),
            S("input-file", OPT, "结构化输入文件"), S("plan", OPT, "现成计划引用"), S("digest", OPT, "计划摘要"),
            S("preview", FLAG, "预览"), S("preview-id", OPT, "预览 ID"), S("preview-digest", OPT, "预览摘要"),
            S("operation-id", OPT, "幂等操作 ID")],
        actions: ["inspect", "validate", "configure", "deploy", "diagnose", "test", "export"],
        availability: unavailable(service.system),
    },
    {
        id: "knowledge.manage", aliases: ["knowledge"],
        summary: "本地知识维护状态、检查与接收候选；检查/研究不会自动接收生效",
        params: [S("action", REQ, "动作：status/check/accept/policy/research"), S("policy", OPT, "策略 ID"),
            S("cursor", OPT, "分页游标"), S("limit", OPT, "条数，默认 20，范围 1..100"),
            S("input-file", OPT, "结构化输入文件"), S("plan", OPT, "现成计划引用"), S("digest", OPT, "计划摘要"),
            S("preview", FLAG, "预览"), S("preview-id", OPT, "预览 ID"), S("preview-digest", OPT, "预览摘要"),
            S("operation-id", OPT, "幂等操作 ID")],
        actions: ["status", "check", "accept", "policy", "research"],
        availability: unavailable(service.knowledge),
    },
    {
        id: "engineering.choose", aliases: ["choose"],
        summary: "方案准备/评测/记录/采用；prepare 与 adopt 不安装或修改源码",
        params: [S("action", REQ, "动作：prepare/evaluate/record/adopt"), S("input-file", OPT, "结构化输入文件"),
            S("preview", FLAG, "预览"), S("preview-id", OPT, "预览 ID"), S("preview-digest", OPT, "预览摘要"),
            S("operation-id", OPT, "幂等操作 ID")],
        actions: ["prepare", "evaluate", "record", "adopt"],
        availability: unavailable(service.choose),
    },
    {
        id: "project.files", aliases: ["files"],
        summary: "文件分类、依赖/影响查询、上下文包与归属预览；只有 rules 修改分类配置",
        params: [S("action", REQ, "动作：list/inspect/dependencies/impact/pack/rules/ownership"),
            S("category", OPT, "分类：source/config/generated/vendor/test/docs/asset/evidence/secret/unknown"),
            S("cursor", OPT, "分页游标"), S("limit", OPT, "条数，list 默认 100，范围 1..500"),
            S("input-file", OPT, "结构化输入文件"), S("preview", FLAG, "预览"), S("preview-id", OPT, "预览 ID"),
            S("preview-digest", OPT, "预览摘要"), S("operation-id", OPT, "幂等操作 ID")],
        actions: ["list", "inspect", "dependencies", "impact", "pack", "rules", "ownership"],
        availability: unavailable(service.files),
    },
    {
        id: "model.manage", aliases: ["models"],
        summary: "本地查阅/校验模型配置；写入、探测、发布、回滚与角色绑定待 S04 接通；/model 选择会话绑定",
        params: [S("action", REQ, "动作：list/inspect/validate/effective/draft/test/publish/rollback/bind-role"),
            S("id", OPT, "配置 ID"), S("revision", OPT, "版本"), S("cursor", OPT, "分页游标"),
            S("limit", OPT, "条数，list 默认 50，范围 1..200"), S("input-file", OPT, "结构化输入文件"),
            S("plan", OPT, "现成计划引用"), S("digest", OPT, "计划摘要"), S("preview", FLAG, "预览"),
            S("preview-id", OPT, "预览 ID"), S("preview-digest", OPT, "预览摘要"), S("operation-id", OPT, "幂等操作 ID")],
        actions: ["list", "inspect", "validate", "effective", "draft", "test", "publish", "rollback", "bind-role"],
        // 当前仅 validate 接受 input-file；draft/publish 等写入动作由 actionAvailability 拒绝，接通时须改回 preview: "write"。
        preview: "read",
        example: ["查看模型配置", "--action list", "返回本地配置摘要列表"],
        prerequisite: "inspect 需要配置 ID，validate 需要 --input-file 指向配置草稿。",
        rules: [{ whenAction: { inspect: ["id"], validate: ["input-file"] } }],
        output: "list 返回本地配置摘要，inspect 返回指定修订的详情，validate 返回草稿校验结果。",
        effect: "list 和 inspect 读取本地配置，validate 校验草稿，不请求模型或发布配置。",
        availability: LOCAL,
        actionAvailability: {
            effective: unavailable(service.modelConfig),
            draft: unavailable("模型配置写入需要 S04 预览/Journal 与单写者，本 CLI 尚未接通"),
            test: unavailable("模型探测需要 S04 ProbePlan 与授权，本 CLI 尚未接通"),
            publish: unavailable("发布需要 S04 能力证据门禁与 OperationJournal 回执，本 CLI 尚未接通"),
            rollback: unavailable("回滚需要 S04 预览/Journal 与单写者，本 CLI 尚未接通"),
            "bind-role": unavailable("角色绑定需要 S04 发布/角色服务，本 CLI 尚未接通"),
        },
    },
    {
        id: "project.integrate", aliases: ["integrate"],
        summary: "分阶段接入现有工程/集合；源目录保持原位，导出不含秘密与旧授权",
        params: [S("action", REQ, "动作：list/inspect/scan/candidates/attach/export/import-manifest"),
            S("cursor", OPT, "分页游标"), S("limit", OPT, "条数，默认 50，范围 1..200"),
            S("inventory-id", OPT, "盘点 ID"), S("digest", OPT, "盘点摘要"), S("input-file", OPT, "结构化输入文件"),
            S("preview", FLAG, "预览"), S("preview-id", OPT, "预览 ID"), S("preview-digest", OPT, "预览摘要"),
            S("operation-id", OPT, "幂等操作 ID")],
        actions: ["list", "inspect", "scan", "candidates", "attach", "export", "import-manifest"],
        availability: unavailable(service.integrate),
    },
    {
        id: "project.task", aliases: ["project-task"],
        summary: "受管 Python/Node/C 主机测试与文档出版；计划明确输入、环境、时限与产物",
        params: [S("action", REQ, "动作：inspect 或 run"), S("input-file", OPT, "结构化输入文件"),
            S("plan", OPT, "现成计划引用"), S("digest", OPT, "计划摘要"), S("preview", FLAG, "预览"),
            S("preview-id", OPT, "预览 ID"), S("preview-digest", OPT, "预览摘要"), S("operation-id", OPT, "幂等操作 ID")],
        actions: ["inspect", "run"], availability: unavailable(service.projectTask),
    },
    {
        id: "command.help", aliases: ["help"],
        summary: "查询当前注册版本的命令说明、示例与可用性；无模型、无设备也可用",
        params: [S("command", OPT, "按规范 ID 或唯一别名查询命令详情"),
            S("notices", FLAG, "离线查看许可和版权声明，与 --command 互斥")],
        example: ["查阅指定命令", "--command mcp", "返回 MCP 命令的参数、动作和限制"],
        prerequisite: "使用当前发行版中的规范 ID 或唯一别名。",
        output: "默认返回命令目录。指定 --command 返回同版帮助、用法、动作与限制；--notices 返回随包许可和版权声明。",
        effect: "离线读取注册表，不执行示例、请求模型或准备设备。",
        availability: LOCAL,
    },
    {
        id: "device.resource", aliases: ["resource"],
        summary: "设备资源 list/inspect/prepare/open/capture/read/subscribe/send/reconfigure/close/export（待实现定义）",
        params: [S("action", REQ, "资源动作；见资源专项 §2–7")],
        actions: ["list", "inspect", "prepare", "open", "capture", "read", "subscribe", "unsubscribe", "send", "reconfigure", "close", "export"],
        availability: unavailable("设备资源接入（E10）为待实现定义，不是当前可运行命令"),
    },
    {
        id: "host.network", aliases: ["network"],
        summary: "主机网络 status/prepare/scan/connect/disconnect（待实现定义）",
        params: [S("action", REQ, "网络动作；见资源专项 §2–7")],
        actions: ["status", "prepare", "scan", "connect", "disconnect"],
        availability: unavailable("主机网络接入（E10）为待实现定义，不是当前可运行命令"),
    },
];

export const CONVENIENCES = [
    { name: "doctor", summary: "检查运行环境，使用 doctor --usb 诊断 Windows 串口与驱动" },
    { name: "help", summary: "等同 command.help" },
    { name: "version", summary: "输出 embit CLI 版本" },
    { name: "project list", summary: "列出已记录的工程关联（只读，不打开工程）" },
    { name: "agent sessions", summary: "列出 Pi 会话存储中的真实会话头（只读，不选最近会话）" },
];

export function findCommand(idOrAlias) {
    const key = String(idOrAlias ?? "").trim();
    if (!key) return undefined;
    return COMMANDS.find((c) => c.id === key || c.aliases.includes(key));
}

export function validateRegistry(commands = COMMANDS) {
    const names = new Set();
    for (const command of commands) {
        if (!/^[a-z]+\.[a-z-]+$/.test(command?.id ?? "")) throw new InvalidCommandDefinition(command?.id, "commandId");
        if (!Array.isArray(command.aliases) || !command.aliases.length ||
            command.aliases.some(alias => typeof alias !== "string" || !/^[a-z][a-z0-9-]*$/.test(alias))) {
            throw new InvalidCommandDefinition(command.id, "aliases");
        }
        for (const name of [command.id, ...command.aliases]) {
            if (names.has(name)) throw new InvalidCommandDefinition(command.id, "重复的命令 ID 或别名 " + name);
            names.add(name);
        }
        validateCommandHelp(command);
    }
    return true;
}
