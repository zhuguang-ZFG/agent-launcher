// 模型配置本地只读面：list/inspect/validate 复用 packages/model-router 的同一个
// ModelConfigurationStore，不复制校验逻辑；写入、探测、发布、回滚与角色绑定仍由
// registry 单独门禁，未接通前不会伪造回执。
//
// 运行时有两个合法位置：源码树直接加载 TS（Node 类型剥离），打包产品加载
// scripts/build-cli-runtime.mjs 预编译的 runtime/packages 副本。

import { existsSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { ChipdeckError, EXIT } from "../errors.mjs";
import { readTypedInput } from "../input-file.mjs";
import { printHuman, printJson, queryResult } from "../receipts.mjs";

const here = dirname(fileURLToPath(import.meta.url));
let corePromise;

function corePath() {
    const source = join(here, "..", "..", "..", "..", "packages", "model-router", "src", "config", "store.ts");
    if (existsSync(source)) return source;
    const packaged = join(here, "..", "..", "..", "runtime", "packages", "model-router", "src", "config", "store.js");
    if (existsSync(packaged)) return packaged;
    throw new ChipdeckError("CapabilityUnavailable", "模型配置核心未随本 CLI 发行提供；重新运行 scripts/build-cli-runtime.mjs");
}

function loadCore() {
    corePromise ??= import(pathToFileURL(corePath()).href);
    return corePromise;
}

/** ContractError 的本地可恢复分支映射到 CLI 退出码；其余保留为 OperationFailed。 */
function raise(error, action) {
    if (error instanceof ChipdeckError) throw error;
    const code = error?.code;
    if (code === "InvalidInput") throw new ChipdeckError("InvalidInput", error.message);
    if (code === "PreviewStale") throw new ChipdeckError("PreviewStale", error.message);
    if (code === "OperationConflict") throw new ChipdeckError("OperationConflict", error.message);
    throw new ChipdeckError("OperationFailed", `模型配置 ${action} 失败：${error?.message ?? "unknown"}`);
}

async function openStore(root, action) {
    try {
        const { ModelConfigurationStore } = await loadCore();
        return new ModelConfigurationStore({ directory: join(root, "ModelConfiguration") });
    } catch (error) {
        raise(error, action);
    }
}

function emit(ctx, json, result, humanLines) {
    if (json) printJson(ctx.stdout, result);
    else printHuman(ctx.stdout, humanLines);
}

function parseLimit(values) {
    const raw = values.get("limit");
    if (raw === undefined) return undefined;
    const limit = Number(raw);
    if (!Number.isInteger(limit)) throw new ChipdeckError("InvalidInput", `--limit 需要整数，实际 ${JSON.stringify(raw)}`);
    return limit;
}

function parseRevision(values) {
    const raw = values.get("revision");
    if (raw === undefined) return undefined;
    const revision = Number(raw);
    if (!Number.isInteger(revision) || revision < 1) {
        throw new ChipdeckError("InvalidInput", `--revision 需要正整数，实际 ${JSON.stringify(raw)}`);
    }
    return revision;
}

function summaryLine(revision) {
    return `  ${revision.id}@${revision.revision}  ${revision.model.alias}  ${revision.status}  ${revision.digest.slice(0, 12)}`;
}

export async function runModelManage(root, values, ctx, json, action) {
    const store = await openStore(root, action);
    const directory = join(root, "ModelConfiguration");
    try {
        if (action === "list") {
            const page = store.list({ limit: parseLimit(values), cursor: values.get("cursor") });
            emit(ctx, json,
                queryResult({ commandId: "model.manage", action, data: { directory, ...page } }),
                page.items.length === 0
                    ? [`没有模型配置（${directory}）；草稿写入待 S04 接通`]
                    : [`模型配置 ${page.items.length} 项（${directory}）：`, ...page.items.map(summaryLine)]);
            return EXIT.OK;
        }
        if (action === "inspect") {
            const id = values.get("id");
            if (!id) throw new ChipdeckError("InvalidInput", "model.manage inspect 需要 --id");
            const revision = store.inspect(id, parseRevision(values));
            emit(ctx, json,
                queryResult({ commandId: "model.manage", action, data: { revision } }),
                [`模型配置 ${revision.id}@${revision.revision}`,
                    `别名：${revision.model.alias}`,
                    `状态：${revision.status}`,
                    `摘要：${revision.digest}`,
                    `执行主体：${revision.executionSubject}`]);
            return EXIT.OK;
        }
        if (action === "validate") {
            const inputFile = values.get("input-file");
            if (!inputFile) throw new ChipdeckError("InvalidInput", "model.manage validate 需要 --input-file");
            const { request } = readTypedInput(inputFile, "model.manage", "validate");
            const validation = store.validate(request);
            const note = "本地结构/引用校验，网络 0；通过不代表模型可用，探测与发布未接通";
            emit(ctx, json,
                queryResult({ commandId: "model.manage", action, data: { validation, note } }),
                validation.ok
                    ? ["配置结构与引用校验通过。", note,
                        ...(validation.executionSubject ? [`执行主体：${validation.executionSubject}`] : [])]
                    : ["配置校验未通过：", ...validation.issues.map((issue) => `  ${issue.path || "(根)"}: ${issue.message}`), note]);
            return EXIT.OK;
        }
        throw new ChipdeckError("CapabilityUnavailable", `model.manage 动作 ${action} 尚未接通`);
    } catch (error) {
        raise(error, action);
    }
}
