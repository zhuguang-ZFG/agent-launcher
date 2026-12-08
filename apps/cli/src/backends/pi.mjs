// Pi 运行时定位与委托：chipdeck 发行目录下 dist/bundle/cli.js（构建自 vendor/pi 1.7.0），
// 以 PI_PACKAGE_DIR 指向品牌 package.json，使 APP_NAME/配置目录为 chipdeck。

import { spawn, spawnSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { ChipdeckError } from "../errors.mjs";

export function productRoot() {
    let dir = dirname(fileURLToPath(import.meta.url));
    while (true) {
        const manifest = join(dir, "package.json");
        if (existsSync(manifest)) {
            try {
                const parsed = JSON.parse(readFileSync(manifest, "utf-8").replace(/^\uFEFF/, ""));
                if (parsed?.piConfig?.name === "chipdeck" || parsed?.name === "chipdeck") return dir;
            } catch { /* 继续向上寻找品牌 package.json */ }
        }
        const parent = dirname(dir);
        if (parent === dir) return dirname(fileURLToPath(import.meta.url));
        dir = parent;
    }
}

export function piBundlePath(env = process.env) {
    if (env.CHIPDECK_PI_BUNDLE) return env.CHIPDECK_PI_BUNDLE;
    return join(productRoot(), "dist", "bundle", "cli.js");
}

export function piAvailable(env = process.env) {
    return existsSync(piBundlePath(env));
}

function piEnv(env) {
    return { ...env, PI_PACKAGE_DIR: productRoot() };
}

function missingRuntime() {
    return new ChipdeckError("CapabilityUnavailable", `Pi 运行时未构建或缺失：${piBundlePath()}；先运行 scripts/build-cli.ps1 组装发行目录`);
}

export function runPiJson(ctx, args, { timeoutMs = 60_000 } = {}) {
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

export function runPiInherit(ctx, args) {
    if (!piAvailable(ctx.env)) throw missingRuntime();
    return new Promise((resolve) => {
        const child = spawn(process.execPath, [piBundlePath(ctx.env), ...args], {
            cwd: ctx.cwd, env: piEnv(ctx.env), stdio: "inherit", windowsHide: false,
        });
        child.on("error", (error) => resolve({ status: 1, signal: null, error }));
        child.on("exit", (status, signal) => resolve({ status, signal }));
    });
}
