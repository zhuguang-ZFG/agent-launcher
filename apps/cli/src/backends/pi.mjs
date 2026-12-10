// Pi 运行时定位与委托：embit 发行目录下 dist/bundle/cli.js（构建自 vendor/pi 1.7.0），
// 以 PI_PACKAGE_DIR 指向品牌 package.json，使 APP_NAME/配置目录为 embit（旧数据另按明确兼容规则选择）。

import { spawn, spawnSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { agentDir } from "./skills.mjs";
import { ChipdeckError } from "../errors.mjs";

export function productRoot(startDirectory = dirname(fileURLToPath(import.meta.url))) {
    let dir = startDirectory;
    let sourceRoot;
    while (true) {
        const manifest = join(dir, "package.json");
        if (existsSync(manifest)) {
            try {
                const parsed = JSON.parse(readFileSync(manifest, "utf-8").replace(/^\uFEFF/, ""));
                if (["embit", "chipdeck"].includes(parsed?.piConfig?.name) || ["embit", "chipdeck"].includes(parsed?.name)) {
                    sourceRoot ??= dir;
                    if (existsSync(join(dir, "dist", "bundle", "cli.js"))) return dir;
                }
            } catch { /* 继续向上寻找品牌 package.json */ }
        }
        const parent = dirname(dir);
        if (parent === dir) return sourceRoot ?? startDirectory;
        dir = parent;
    }
}

export function piBundlePath(env = process.env) {
    if (env.EMBIT_PI_BUNDLE || env.CHIPDECK_PI_BUNDLE) return env.EMBIT_PI_BUNDLE || env.CHIPDECK_PI_BUNDLE;
    return join(productRoot(), "dist", "bundle", "cli.js");
}

export function piAvailable(env = process.env) {
    return existsSync(piBundlePath(env));
}

export function assertProjectConfigCompatible(cwd) {
    if (existsSync(join(cwd, ".chipdeck")) && !existsSync(join(cwd, ".embit"))) {
        throw new ChipdeckError("InvalidInput", "工程仅有旧 .chipdeck 配置；Embit 不会静默忽略或复制旧设置、技能和扩展。请先审阅并显式迁移到 .embit 后再启动 Agent；帮助和只读目录仍可使用。");
    }
}

export function piEnv(env) {
    const directory = agentDir(env);
    const sessionDirectory = env.EMBIT_SESSION_DIR || env.CHIPDECK_SESSION_DIR;
    return { ...env, PI_PACKAGE_DIR: productRoot(), EMBIT_CODING_AGENT_DIR: directory, CHIPDECK_CODING_AGENT_DIR: directory,
        ...(sessionDirectory ? { EMBIT_CODING_AGENT_SESSION_DIR: sessionDirectory, CHIPDECK_CODING_AGENT_SESSION_DIR: sessionDirectory } : {}) };
}

function missingRuntime() {
    return new ChipdeckError("CapabilityUnavailable", `Pi 运行时未构建或缺失：${piBundlePath()}；先运行 scripts/build-cli.ps1 组装发行目录`);
}

export function runPiJson(ctx, args, { timeoutMs = 60_000 } = {}) {
    assertProjectConfigCompatible(ctx.cwd);
    if (!piAvailable(ctx.env)) throw missingRuntime();
    const result = spawnSync(process.execPath, [piBundlePath(ctx.env), ...args], {
        cwd: ctx.cwd, env: piEnv(ctx.env), encoding: "utf-8", timeout: timeoutMs, windowsHide: true,
    });
    if (result.error) {
        if (result.error.code === "ETIMEDOUT") throw new ChipdeckError("ResultUnknown", `Pi ${args.join(" ")} 超时（${timeoutMs}ms）；查询权威状态后再决定`);
        throw new ChipdeckError("OperationFailed", `Pi 启动失败：${result.error.code ?? result.error.message}`);
    }
    if (result.status !== 0) {
        const detail = (result.stderr || result.stdout || "").trim().split("\n").slice(-3).join("\n");
        throw new ChipdeckError("OperationFailed", `Pi ${args[0]} 退出码 ${result.status}${detail ? `：${detail}` : ""}`);
    }
    const text = (result.stdout || "").trim();
    if (!text) return undefined;
    try {
        return JSON.parse(text);
    } catch {
        throw new ChipdeckError("OperationFailed", `Pi ${args[0]} 未返回可解析的 JSON；原始输出保留在 stderr 供核对`);
    }
}

// --json 下的代理运行：子进程 stdout 改写到诊断流，保证本进程 stdout 只有一份回执 JSON。
export function runPiStdoutTo(ctx, args, stream) {
    assertProjectConfigCompatible(ctx.cwd);
    if (!piAvailable(ctx.env)) throw missingRuntime();
    return new Promise((resolve) => {
        const child = spawn(process.execPath, [piBundlePath(ctx.env), ...args], {
            cwd: ctx.cwd, env: piEnv(ctx.env), stdio: ["inherit", "pipe", "inherit"], windowsHide: false,
        });
        child.stdout.on("data", (chunk) => stream.write(chunk));
        child.on("error", (error) => resolve({ status: 1, signal: null, error }));
        child.on("exit", (status, signal) => resolve({ status, signal }));
    });
}

export function runPiInherit(ctx, args, env = piEnv(ctx.env)) {
    assertProjectConfigCompatible(ctx.cwd);
    if (!piAvailable(ctx.env)) throw missingRuntime();
    return new Promise((resolve) => {
        const child = spawn(process.execPath, [piBundlePath(ctx.env), ...args], {
            cwd: ctx.cwd, env, stdio: "inherit", windowsHide: false,
        });
        child.on("error", (error) => resolve({ status: 1, signal: null, error }));
        child.on("exit", (status, signal) => resolve({ status, signal }));
    });
}
