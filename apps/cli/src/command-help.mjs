// 从同一份命令参数、动作及校验规则生成离线说明，不调用业务服务。
import { GLOBAL_FLAGS, WAIT_TIMEOUT_RANGE, canonicalJson, parseFlags, sha256Hex } from "./args.mjs";
import { ChipdeckError } from "./errors.mjs";

export class InvalidCommandDefinition extends ChipdeckError {
    constructor(id, detail) {
        super("InvalidCommandDefinition", id + " 缺少有效定义或中文说明，检查 " + detail);
        this.name = "InvalidCommandDefinition";
        this.commandId = id;
    }
}

export function controlFlagLines() {
    return [
        "会话控制参数（所有入口共用，与命令注册表同版）：",
        "  --json                  标准输出仅返回一份 JSON，诊断写入标准错误",
        "  --workspace / --project / --worktree / --session / --task-run / --attempt  指定上下文标识，不能授予访问权限",
        "  --data-root <绝对目录>  状态根目录；缺省取 %LOCALAPPDATA%\\Embit（已有旧目录时沿用 ChipDeck）；必须是绝对路径且不能是文件",
        "  --credential-stdin       从管道读取终端安全凭据；与 --input-file 互斥，终端直连会回显故拒绝读取；S02/S04 handler 未交接时返回 CapabilityUnavailable，不读取凭据",
        `  --wait-timeout <秒>     仅用于 agent run 跟随单次已提交请求：正整数 ${WAIT_TIMEOUT_RANGE.min}–${WAIT_TIMEOUT_RANGE.max}，默认 300；到期先查原操作，未终态保留 operationId 退出 5，不取消、不重发；不适用于 --detach/status/cancel/只读查询`,
    ];
}

export function validateCommandInput(command, values, flags) {
    const action = values.get("action");
    if (command.actions && !command.actions.includes(action)) {
        const detail = action === undefined ? "需要 --action" : "未知动作「" + action + "」";
        throw new ChipdeckError("InvalidInput", command.id + " " + detail + "，可选 " + command.actions.join("/"));
    }
    for (const param of command.params) {
        if (values.has(param.name) && !values.get(param.name).trim()) {
            throw new ChipdeckError("InvalidInput", "参数 --" + param.name + " 缺少值");
        }
        if (param.value === "required" && !values.has(param.name) && !(command.preview === "write" && values.has("preview-id"))) {
            throw new ChipdeckError("InvalidInput", command.id + " 需要 --" + param.name);
        }
    }
    validateRules(command, values, flags);
    validatePreviewCombinations(command, values, flags);
}

function validateRules(command, values, flags) {
    const present = (name) => values.has(name) || flags.has(name);
    for (const rule of command.rules ?? []) {
        if (rule.allOf && !rule.allOf.every(present)) {
            throw new ChipdeckError("InvalidInput", `${command.id} 缺少必需参数：${rule.allOf.filter((name) => !present(name)).map((name) => `--${name}`).join(" ")}`);
        }
        if (rule.exactlyOne) {
            const count = rule.exactlyOne.filter(present).length;
            if (count !== 1) throw new ChipdeckError("InvalidInput", `${command.id} 要求 --${rule.exactlyOne.join(" 或 --")} 二选一`);
        }
        if (rule.oneOfGroups) {
            const full = rule.oneOfGroups.filter((group) => group.every(present));
            const partial = rule.oneOfGroups.filter((group) => group.some(present) && !group.every(present));
            if (partial.length > 0) {
                throw new ChipdeckError("InvalidInput", `${command.id} 参数组不完整：${partial[0].map((name) => `--${name}`).join(" ")} 必须同时提供`);
            }
            if (full.length !== 1) {
                throw new ChipdeckError("InvalidInput", `${command.id} 要求互斥分支之一：${rule.oneOfGroups.map((group) => group.map((name) => `--${name}`).join("+")).join(" 或 ")}`);
            }
        }
        if (rule.whenAction) {
            const action = values.get("action");
            const required = rule.whenAction[action] ?? [];
            const missing = required.filter((name) => !present(name));
            if (missing.length > 0) {
                throw new ChipdeckError("InvalidInput", `${command.id} 的 ${action} 需要 ${missing.map((name) => `--${name}`).join(" ")}`);
            }
        }
    }
}

function validatePreviewCombinations(command, values, flags) {
    const hasInput = values.has("input-file");
    const hasPlan = values.has("plan");
    const hasPreviewId = values.has("preview-id");
    if (hasInput && hasPlan) throw new ChipdeckError("InvalidInput", "同时传入 input-file 与 plan；保留原稿，只选一条路径");
    if (hasPlan && !values.has("digest")) throw new ChipdeckError("InvalidInput", "--plan 必须携带 --digest");
    if ((hasInput || hasPlan) && command.preview !== "read" && !flags.has("preview") && !hasPreviewId) {
        throw new ChipdeckError("InvalidInput", "结构化输入或计划必须先 --preview 生成冻结预览");
    }
    if (hasPreviewId && !values.has("preview-digest")) {
        throw new ChipdeckError("InvalidInput", "执行必须同时携带 --preview-id 与 --preview-digest");
    }
    if (hasPreviewId) {
        const business = (command.params ?? []).filter((param) => !["preview-id", "preview-digest", "operation-id", "json"].includes(param.name));
        const conflicting = business.filter((param) => values.has(param.name));
        if (conflicting.length > 0) {
            throw new ChipdeckError("InvalidInput", `执行不接受新参数覆盖冻结内容：${conflicting.map((param) => `--${param.name}`).join(" ")}；更改参数须新预览`);
        }
    }
}

function exampleFor(command) {
    if (command.availability.state === "available") return command.example;
    const args = command.params.filter(p => p.value === "required")
        .flatMap(({ name }) => ["--" + name, name === "action" ? command.actions[0] : name === "revision" ? "1" : "demo"]);
    for (const rule of command.rules ?? []) {
        for (const name of rule.oneOfGroups?.[0] ?? []) args.push("--" + name, name === "intent" ? "incremental" : "demo");
    }
    return ["检查当前版本的限制", args.join(" "), "返回 CapabilityUnavailable，未执行该操作"];
}

export function validateCommandHelp(command) {
    const reject = field => { throw new InvalidCommandDefinition(command.id, field); };
    const chinese = (value, field) => {
        if (typeof value !== "string" || !/[\u4e00-\u9fff]/u.test(value)) reject(field);
    };
    const checkAvailability = availability => {
        if (availability?.state === "unavailable") chinese(availability.reason, "availability.reason");
        else if (availability?.state !== "available") reject("availability");
    };
    chinese(command.summary, "summary");
    checkAvailability(command.availability);
    const params = new Set();
    if (!Array.isArray(command.params)) reject("params");
    for (const param of command.params) {
        if (!/^[a-z][a-z0-9-]*$/.test(param?.name ?? "") || params.has(param.name) ||
            !["optional", "flag", "required"].includes(param.value)) reject("params");
        params.add(param.name);
        chinese(param.help, param.name);
    }
    const actions = command.actions ?? [];
    if (!Array.isArray(actions) || new Set(actions).size !== actions.length || actions.length > 64 ||
        actions.some(name => typeof name !== "string" || !/^[a-z][a-z0-9-]*$/.test(name)) || params.has("action") !== !!actions.length) reject("actions");
    for (const [name, availability] of Object.entries(command.actionAvailability ?? {})) {
        if (!actions.includes(name)) reject("actionAvailability");
        checkAvailability(availability);
    }
    for (const rule of command.rules ?? []) {
        for (const [name, required] of Object.entries(rule.whenAction ?? {})) {
            if (!actions.includes(name) || required.some(key => !params.has(key))) reject("whenAction");
        }
    }
    if (command.availability.state === "available") {
        chinese(command.prerequisite, "prerequisites");
        chinese(command.effect, "effects");
        if (command.output !== undefined) chinese(command.output, "outputDescription");
    }
    const example = exampleFor(command);
    if (!Array.isArray(example) || typeof example[1] !== "string") reject("examples");
    chinese(example[0], "examples.title");
    chinese(example[2], "examples.expected");
    try {
        const { values, flags } = parseFlags(example[1].split(" "), command);
        validateCommandInput(command, values, flags);
    } catch { reject("examples.invocation"); }
}

export function commandHelp(command, version) {
    const unavailable = command.availability.state === "unavailable";
    const [title, args, expected] = exampleFor(command);
    const invocation = "embit command " + command.id + " " + args;
    const prerequisites = [unavailable ? command.availability.reason : command.prerequisite];
    for (const action of command.actions ?? []) {
        const branch = command.actionAvailability?.[action] ?? command.availability;
        const required = (command.rules ?? []).flatMap(rule => rule.whenAction?.[action] ?? []);
        const condition = required.length ? "需要 --" + required.join("、--") + "。" : "";
        const state = branch.state === "unavailable" ? "不可用，" + branch.reason : "须核对当前参数和运行环境";
        prerequisites.push(action + "  " + condition + state);
    }
    for (const rule of command.rules ?? []) {
        if (rule.oneOfGroups) prerequisites.push("请选择一组完整参数，不能混用。" + rule.oneOfGroups.map(group => "--" + group.join("、--")).join(" 或 "));
    }
    if (command.params.some(p => p.name === "input-file") && command.preview !== "read") {
        prerequisites.push("使用 --input-file 时必须同时提供 --preview。");
    }
    if (command.params.some(p => p.name === "plan")) {
        prerequisites.push("使用 --plan 须同时提供 --digest，不能与 --input-file 同用。");
    }
    const help = {
        summary: command.summary,
        parameterDescriptions: Object.fromEntries(command.params.map(p => [p.name, p.help])),
        examples: [{ title, invocation, expected }], prerequisites,
        effects: [unavailable ? "仅提供说明和参数校验，本版本不会执行该命令。" : command.effect],
        outputDescription: unavailable ? "参数有效时返回不可用回执和缺项原因，退出码为 4。" : command.output ?? expected,
        cancellation: { supported: false, description: "此命令自身不提供异步取消接口。中断后如结果未知，请核对原操作状态，避免重复提交。" },
        errors: [
            { code: "InvalidInput", meaning: "缺少必填项或参数冲突", recovery: "按本页说明核对参数与动作" },
            { code: "CapabilityUnavailable", meaning: "所选能力或依赖不可用", recovery: "核对前置条件和发行版支持范围" },
        ],
        relatedCommandIds: command.id === "command.help" ? [] : ["command.help"], introducedIn: "0.1.0",
    };
    const syntax = command.params.map(p => {
        const flag = "--" + p.name + (p.value === "flag" ? "" : " <值>");
        return p.value === "required" ? flag : "[" + flag + "]";
    }).join(" ");
    const usage = { cli: "embit command " + command.id + " " + syntax + " [--json]", slash: "/" + command.aliases[0] + " " + syntax };
    const definitionDigest = sha256Hex(canonicalJson({ version, command, help, usage, flags: GLOBAL_FLAGS, controls: controlFlagLines() }));
    const identity = { commandId: command.id, commandVersion: version, definitionDigest };
    const overview = { ...identity, actionNames: command.actions ?? [], status: unavailable ? "unavailable" : "registered" };
    if (unavailable) Object.assign(overview, { reasonCode: "CapabilityUnavailable", explanation: command.availability.reason });
    return { registryRevision: 1, ...identity, help, overview, usage };
}
