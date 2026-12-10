// 任务运行时：父进程先持久 accepted 再 detached 启动工作进程；前台跟随权威终态并转发日志。
// 等待超时只查询原操作，不取消、不重发；Ctrl+C 走独立取消通道，二次中断离开客户端。

import { closeSync, openSync, readSync, statSync } from "node:fs";
import { spawn } from "node:child_process";
import { fileURLToPath } from "node:url";
import { ChipdeckError, EXIT } from "./errors.mjs";
import { newOperationId } from "./args.mjs";
import {
    cancelTask, createTaskRecord, isProcessAlive, isTerminal, readTaskRecord, taskOutputPaths, updateTask,
} from "./task-store.mjs";

const WORKER = fileURLToPath(new URL("./task-worker.mjs", import.meta.url));
const POLL_MS = 120;

function sleep(milliseconds) {
    return new Promise((resolve) => setTimeout(resolve, milliseconds));
}

export async function startTask({ root, operationId, prompt, cwd, env, base }) {
    const created = await createTaskRecord(root, operationId, base);
    if (!created.applied) return { record: created.record, spawned: false };

    const child = spawn(process.execPath, [WORKER], {
        cwd,
        env: { ...env, EMBIT_TASK_ROOT: root, EMBIT_TASK_OPERATION: operationId },
        stdio: ["pipe", "ignore", "ignore"],
        detached: true,
        windowsHide: true,
    });
    let spawnError;
    child.on("error", (error) => {
        spawnError = error;
        updateTask(root, operationId, (record) => {
            if (!record || record.state !== "accepted") return undefined;
            return {
                ...record,
                state: "failed",
                errorCode: "OperationFailed",
                errorMessage: `后台工作进程启动失败：${error.code ?? error.message}`,
                finishedAt: new Date().toISOString(),
                updatedAt: new Date().toISOString(),
            };
        }).catch(() => { /* 父进程稍后按记录状态报告 */ });
    });
    await new Promise((resolve) => {
        let done = false;
        const timer = setTimeout(() => finish(), 10_000);
        function finish() {
            if (done) return;
            done = true;
            clearTimeout(timer);
            resolve();
        }
        child.stdin.on("error", finish);
        child.stdin.end(prompt, "utf8", finish);
    });
    child.unref();
    return { record: readTaskRecord(root, operationId) ?? created.record, spawned: !spawnError };
}

export async function waitForProgress(root, operationId, timeoutMs) {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
        const record = readTaskRecord(root, operationId);
        if (record && record.state !== "accepted") return record;
        if (Date.now() >= deadline) return record;
        await sleep(50);
    }
}

function createTails(root, operationId) {
    const paths = taskOutputPaths(root, operationId);
    const stdout = { path: paths.stdout, offset: 0 };
    const stderr = { path: paths.stderr, offset: 0 };
    function drainFile(state, stream) {
        for (;;) {
            let size;
            try { size = statSync(state.path).size; } catch { return; }
            if (size <= state.offset) return;
            const handle = openSync(state.path, "r");
            try {
                const length = Math.min(size - state.offset, 64 * 1024);
                const buffer = Buffer.allocUnsafe(length);
                const read = readSync(handle, buffer, 0, length, state.offset);
                if (read <= 0) return;
                state.offset += read;
                stream.write(buffer.subarray(0, read));
            } finally {
                closeSync(handle);
            }
        }
    }
    return {
        drain(stdoutStream, stderrStream) {
            drainFile(stdout, stdoutStream);
            drainFile(stderr, stderrStream);
        },
    };
}

// 前台跟随：日志先于终态转发；超时保留 operationId 退出 5；工作进程死亡但未结算时如实报 unknown。
export async function followTask({ root, operationId, timeoutMs, json, stdout, stderr, interrupt }) {
    const tails = createTails(root, operationId);
    const deadline = Date.now() + timeoutMs;
    let deadSince;
    for (;;) {
        const record = readTaskRecord(root, operationId);
        if (record) {
            tails.drain(json ? stderr : stdout, stderr);
            if (interrupt?.error) throw interrupt.error;
            if (interrupt?.record && isTerminal(interrupt.record.state)) return interrupt.record;
            if (isTerminal(record.state)) return record;
            if (record.state === "running" && !isProcessAlive(record.workerPid)) {
                deadSince ??= Date.now();
                if (Date.now() - deadSince > 1_500) {
                    return { ...record, state: "unknown", unknownReason: "worker-exited-without-settlement" };
                }
            } else {
                deadSince = undefined;
            }
        }
        if (Date.now() >= deadline) {
            const latest = readTaskRecord(root, operationId);
            if (latest && isTerminal(latest.state)) {
                tails.drain(json ? stderr : stdout, stderr);
                return latest;
            }
            const error = new ChipdeckError("ResultUnknown", `等待超时（${timeoutMs}ms）；操作 ${operationId} 可能仍在运行。不取消、不重发；用 embit agent status --operation ${operationId} 查询`);
            error.operationId = operationId;
            throw error;
        }
        await sleep(POLL_MS);
    }
}

export function installTaskInterrupt({ root, operationId, stderr, state }) {
    let count = 0;
    const onSigint = () => {
        count += 1;
        if (count > 1) {
            stderr.write(`二次中断：客户端离开；操作 ${operationId} 未被再次取消，用 embit agent status --operation ${operationId} 核对。\n`);
            process.exit(EXIT.UNKNOWN);
        }
        stderr.write(`收到中断：取消操作 ${operationId}（再次中断离开客户端；取消不回滚已发生副作用）\n`);
        cancelTask(root, operationId, { callOperationId: newOperationId() })
            .then((result) => {
                if (result.record) state.record = result.record;
                if (result.outcome === "missing") {
                    state.error = new ChipdeckError("ResultUnknown", `中断时未找到操作 ${operationId} 的本地记录；不生成新 ID`);
                }
            })
            .catch((error) => { state.error = error; });
    };
    process.on("SIGINT", onSigint);
    return () => process.off("SIGINT", onSigint);
}
