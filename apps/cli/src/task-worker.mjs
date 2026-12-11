// 后台任务工作进程：父进程必须先持久 accepted 才能启动本进程。
// 通过 stdin 接收冻结输入端到端校验摘要；先 CAS accepted→running，再启动 Pi --print。
// 输出直接写任务日志文件；终态只写一次；父进程取消时由 task-store 终止整棵进程树。

import { closeSync, mkdirSync, openSync, readFileSync } from "node:fs";
import { dirname } from "node:path";
import { spawn } from "node:child_process";
import { sha256Hex } from "./args.mjs";
import { readTaskRecord, updateTask, taskOutputPaths } from "./task-store.mjs";
import { assertProjectConfigCompatible, piAvailable, piBundlePath, piEnv } from "./backends/pi.mjs";
import { resolveRuntimeProfile, runtimeArguments, runtimeEnvironment } from "./runtime-profile.mjs";

const root = process.env.EMBIT_TASK_ROOT;
const operationId = process.env.EMBIT_TASK_OPERATION;
if (!root || !operationId) process.exit(5);
const SESSION_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function now() {
    return new Date().toISOString();
}

async function failAccepted(code, message, exitCode) {
    try {
        await updateTask(root, operationId, (record) => {
            if (!record || record.state !== "accepted") return undefined;
            return { ...record, state: "failed", finishedAt: now(), updatedAt: now(), errorCode: code, errorMessage: message };
        });
    } catch { /* 记录不可写时仍以退出码表达失败，父进程会看到 accepted/unknown 并如实报告 */ }
    process.exit(exitCode);
}

let record;
try {
    record = readTaskRecord(root, operationId);
} catch (error) {
    process.exit(error.exitCode ?? 5);
}
if (!record) process.exit(5);
if (record.state !== "accepted") process.exit(0);

let prompt;
try {
    prompt = readFileSync(0, "utf8");
} catch (error) {
    await failAccepted("OperationFailed", `无法读取冻结输入（${error.code ?? "unknown"}）；未运行代理`, 1);
}

const promptDigest = `sha256:${sha256Hex(prompt)}`;
if (promptDigest !== record.promptDigest) {
    await failAccepted("OperationFailed", "输入摘要与冻结记录不一致；未运行代理", 1);
}

try {
    assertProjectConfigCompatible(process.cwd());
} catch (error) {
    await failAccepted(error.code ?? "InvalidInput", error.message, error.exitCode ?? 2);
}
if (!piAvailable(process.env)) {
    await failAccepted("CapabilityUnavailable", `Pi 运行时未构建或缺失：${piBundlePath(process.env)}`, 4);
}

// 记录里的档案只含选择值，资源与扩展路径在启动前按当前发行目录重算；缺失即失败，不退化到默认 Pi。
let runtimeProfile;
try {
    runtimeProfile = resolveRuntimeProfile(record.runtime ?? {}, process.env);
} catch (error) {
    await failAccepted(error.code ?? "CapabilityUnavailable", error.message, error.exitCode ?? 4);
}

// Host 附着成功时把同一会话语义交给 Pi；没有 Host 会话则维持 Pi 自行生成。
const hostSessionId = record.hostSessionId;
if (hostSessionId !== undefined && (typeof hostSessionId !== "string" || !SESSION_ID.test(hostSessionId))) {
    await failAccepted("OperationFailed", "任务记录的 Host 会话 ID 无效；未运行代理", 1);
}
const sessionArguments = hostSessionId === undefined ? [] : ["--session-id", hostSessionId];

const claim = await updateTask(root, operationId, (current) => {
    if (!current || current.state !== "accepted") return undefined;
    return {
        ...current,
        state: "running",
        workerPid: process.pid,
        // 取消前用这条启动时刻证明 PID 仍是本 worker；进程自身启动时刻比“写入记录的时刻”更接近真实身份。
        workerStartedAt: new Date(Date.now() - process.uptime() * 1000).toISOString(),
        startedAt: now(),
        updatedAt: now(),
    };
});
if (!claim.applied) process.exit(0);

const output = taskOutputPaths(root, operationId);
mkdirSync(dirname(output.stdout), { recursive: true });
const stdoutFd = openSync(output.stdout, "a");
const stderrFd = openSync(output.stderr, "a");

let cancelled = false;
let settled = false;
let child;

function requestCancel() {
    if (cancelled) return;
    cancelled = true;
    if (child?.pid) {
        try {
            if (process.platform === "win32") {
                spawn("taskkill", ["/PID", String(child.pid), "/T", "/F"], { stdio: "ignore", windowsHide: true }).unref();
            } else {
                try { process.kill(-child.pid, "SIGKILL"); } catch { try { process.kill(child.pid, "SIGKILL"); } catch { /* 已退出 */ } }
            }
        } catch { /* 取消仍由父进程的进程树终止兜底 */ }
    }
}

process.on("SIGINT", requestCancel);
process.on("SIGTERM", requestCancel);

function closeOutput() {
    for (const handle of [stdoutFd, stderrFd]) {
        try { closeSync(handle); } catch { /* 已关闭 */ }
    }
}

async function finalize(patch) {
    if (settled) return;
    settled = true;
    closeOutput();
    try {
        await updateTask(root, operationId, (current) => {
            if (!current || current.state !== "running") return undefined;
            return { ...current, ...patch, updatedAt: now(), finishedAt: now() };
        });
    } catch { /* 记录写入失败由父进程按进程存活与终态核对 */ }
    process.exit(0);
}

try {
    child = spawn(process.execPath, [piBundlePath(process.env), "--print", "--stdin-raw",
        ...runtimeArguments(runtimeProfile), ...sessionArguments], {
        cwd: process.cwd(),
        env: runtimeEnvironment(runtimeProfile, piEnv(process.env), process.cwd()),
        stdio: ["pipe", stdoutFd, stderrFd],
        windowsHide: true,
    });
    // 提示走 stdin：Windows 命令行长 32K 上限，大提示放在 argv 会直接 ENAMETOOLONG。
    child.stdin.on("error", () => { /* 子进程已退出时由 exit/error 结算 */ });
    child.stdin.end(prompt, "utf8");
} catch (error) {
    await finalize({ state: "failed", errorCode: "OperationFailed", errorMessage: `无法启动代理进程：${error.code ?? error.message}` });
}

child.on("error", (error) => {
    finalize({ state: "failed", errorCode: "OperationFailed", errorMessage: `代理进程启动失败：${error.code ?? error.message}` });
});
child.on("exit", (code, signal) => {
    if (cancelled) {
        finalize({ state: "cancelled", cancelReason: "worker-signal" });
        return;
    }
    if (signal) {
        finalize({ state: "unknown", unknownReason: `agent-process-signal:${signal}` });
        return;
    }
    if (code === 0) {
        finalize({ state: "succeeded", exitCode: 0 });
        return;
    }
    finalize({
        state: "failed",
        exitCode: code,
        errorCode: "OperationFailed",
        errorMessage: `代理运行退出码 ${code}；查看 ${output.stderr}`,
    });
});
