// 持久任务簿：accepted/running/终态记录、单写锁与进程树取消。
// 记录先于执行落盘；终态一次写入后不可覆盖；取消只在核验进程退出后写 cancelled。

import { closeSync, mkdirSync, openSync, readdirSync, statSync, unlinkSync, writeSync } from "node:fs";
import { spawnSync } from "node:child_process";
import { dirname, join } from "node:path";
import { ChipdeckError } from "./errors.mjs";
import { readJson, writeJsonAtomic } from "./state.mjs";

const TERMINAL_STATES = new Set(["succeeded", "failed", "cancelled", "unknown"]);
const ALL_STATES = new Set(["accepted", "running", ...TERMINAL_STATES]);
const TASK_ID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export const TASK_LOCK_STALE_MS = 30_000;

export function isTerminal(state) {
    return TERMINAL_STATES.has(state);
}

export function taskDirectory(root) {
    return join(root, "CliState", "tasks");
}

export function taskRecordPath(root, operationId) {
    return join(taskDirectory(root), `${operationId}.json`);
}

export function taskOutputPaths(root, operationId) {
    const directory = join(taskDirectory(root), operationId);
    return { stdout: join(directory, "stdout.log"), stderr: join(directory, "stderr.log") };
}

function now() {
    return new Date().toISOString();
}

function sleep(milliseconds) {
    return new Promise((resolve) => setTimeout(resolve, milliseconds));
}

export function readTaskRecord(root, operationId) {
    const record = readJson(taskRecordPath(root, operationId), "任务记录");
    if (record === undefined) return undefined;
    if (!record || record.schemaVersion !== 1 || record.operationId !== operationId || !ALL_STATES.has(record.state)) {
        throw new ChipdeckError("OperationFailed", `任务记录结构不受支持：${taskRecordPath(root, operationId)}；保留原文件并人工核对`);
    }
    if (record.taskId !== undefined && (typeof record.taskId !== "string" || !TASK_ID_PATTERN.test(record.taskId))) {
        throw new ChipdeckError("OperationFailed", `任务记录的任务 ID 无效：${taskRecordPath(root, operationId)}；保留原文件并人工核对`);
    }
    return record;
}

// 任务 ID 是 CLI 任务的稳定身份，operationId 只是提交/幂等身份。
// 旧记录没有 taskId 时仍可按 operationId 查询；按任务 ID 查询只命中带 taskId 的记录。
export function findTaskRecordByTaskId(root, taskId) {
    const directory = taskDirectory(root);
    let entries;
    try {
        entries = readdirSync(directory, { withFileTypes: true });
    } catch (error) {
        if (error.code === "ENOENT") return undefined;
        throw new ChipdeckError("OperationFailed", `读取任务目录失败（${error.code ?? "unknown"}）：${directory}`);
    }
    for (const entry of entries) {
        if (!entry.isFile() || !entry.name.endsWith(".json")) continue;
        const operationId = entry.name.slice(0, -".json".length);
        let candidate;
        try {
            candidate = readJson(taskRecordPath(root, operationId), "任务记录");
        } catch {
            // 无关记录的损坏不阻塞按任务 ID 查询；命中目标时 readTaskRecord 会如实报错。
            continue;
        }
        if (!candidate || candidate.taskId !== taskId) continue;
        return readTaskRecord(root, operationId);
    }
    return undefined;
}

export async function withTaskLock(root, operationId, fn) {
    const lock = `${taskRecordPath(root, operationId)}.lock`;
    mkdirSync(dirname(lock), { recursive: true });
    const deadline = Date.now() + 10_000;
    for (;;) {
        try {
            const handle = openSync(lock, "wx");
            try {
                writeSync(handle, `${process.pid} ${now()}\n`);
            } finally {
                closeSync(handle);
            }
            break;
        } catch (error) {
            if (error.code !== "EEXIST") {
                throw new ChipdeckError("OperationFailed", `无法锁定任务 ${operationId}（${error.code ?? "unknown"}）`);
            }
            try {
                if (Date.now() - statSync(lock).mtimeMs > TASK_LOCK_STALE_MS) {
                    unlinkSync(lock);
                    continue;
                }
            } catch {
                continue;
            }
            if (Date.now() >= deadline) {
                throw new ChipdeckError("OperationFailed", `任务 ${operationId} 正在被其他进程更新；稍后查询，不重放`);
            }
            await sleep(25);
        }
    }
    try {
        return fn();
    } finally {
        try { unlinkSync(lock); } catch { /* 锁文件已被清理时不影响结果 */ }
    }
}

// 返回 { applied, record }：applied=false 表示锁内复查后不需要写入（已终态或状态已变）。
export async function updateTask(root, operationId, mutate) {
    return withTaskLock(root, operationId, () => {
        const record = readTaskRecord(root, operationId);
        if (!record) return { applied: false, record };
        const next = mutate(record);
        if (next === undefined) return { applied: false, record };
        writeJsonAtomic(taskRecordPath(root, operationId), next);
        return { applied: true, record: next };
    });
}

export async function createTaskRecord(root, operationId, base) {
    return withTaskLock(root, operationId, () => {
        const existing = readTaskRecord(root, operationId);
        if (existing) return { applied: false, record: existing };
        const timestamp = now();
        const record = {
            schemaVersion: 1,
            operationId,
            taskId: globalThis.crypto.randomUUID(),
            state: "accepted",
            createdAt: timestamp,
            updatedAt: timestamp,
            startedAt: null,
            finishedAt: null,
            workerPid: null,
            workerStartedAt: null,
            cancelRequestedAt: null,
            cancelOperationId: null,
            ...base,
        };
        writeJsonAtomic(taskRecordPath(root, operationId), record);
        return { applied: true, record };
    });
}

export function isProcessAlive(pid) {
    if (!Number.isInteger(pid) || pid <= 0) return false;
    try {
        process.kill(pid, 0);
        return true;
    } catch (error) {
        return error.code === "EPERM";
    }
}

const IDENTITY_TOLERANCE_MS = 2_000;
const system32 = join(process.env.SystemRoot ?? "C:\\Windows", "System32");
const WINDOWS_POWERSHELL = join(system32, "WindowsPowerShell", "v1.0", "powershell.exe");
const START_TIME_SCRIPT = (pid) =>
    `$p=Get-Process -Id ${pid} -ErrorAction Stop;[int64](($p.StartTime.ToUniversalTime()-[datetime]::new(1970,1,1,0,0,0,[System.DateTimeKind]::Utc)).TotalMilliseconds)`;

// 进程启动时间：PID 会被复用，取消前必须比对“同一进程”而不只是“同号进程”。
// Linux 用 /proc/<pid>（目录 ctime 即启动时刻），Windows 用 Get-Process。
export function processStartMs(pid) {
    if (!Number.isInteger(pid) || pid <= 0) return undefined;
    if (process.platform === "linux") {
        try { return statSync(`/proc/${pid}`).ctimeMs; } catch { return undefined; }
    }
    const [command, commandArgs] = process.platform === "win32"
        ? [WINDOWS_POWERSHELL, ["-NoProfile", "-NonInteractive", "-Command", START_TIME_SCRIPT(pid)]]
        : ["ps", ["-o", "lstart=", "-p", String(pid)]];
    const result = spawnSync(command, commandArgs, { encoding: "utf8", windowsHide: true, timeout: 10_000 });
    if (result.status !== 0 || !result.stdout) return undefined;
    const raw = result.stdout.trim();
    const value = process.platform === "win32" ? Number(raw) : Date.parse(raw);
    return Number.isFinite(value) ? value : undefined;
}

// 身份可证明才允许终止；证明不了就一个进程都不动，也不假装取消成功。
function requireWorkerIdentity(record, operationId, root) {
    const expected = Date.parse(record.workerStartedAt ?? "");
    const actual = processStartMs(record.workerPid);
    if (Number.isFinite(expected) && Number.isFinite(actual) && Math.abs(actual - expected) <= IDENTITY_TOLERANCE_MS) return;
    const error = new ChipdeckError("ResultUnknown",
        `未终止任何进程：无法证明 PID ${record.workerPid} 仍是本任务的 worker（PID 可能被复用）；先核对 ${taskRecordPath(root, operationId)}`);
    error.operationId = operationId;
    throw error;
}

export function killProcessTree(pid) {
    if (!Number.isInteger(pid) || pid <= 0) return false;
    if (process.platform === "win32") {
        const result = spawnSync(join(system32, "taskkill.exe"), ["/PID", String(pid), "/T", "/F"],
            { stdio: "pipe", windowsHide: true, timeout: 10_000 });
        return result.status === 0;
    }
    try {
        process.kill(-pid, "SIGKILL");
    } catch { return false; }
    return true;
}

export async function waitForExit(pid, timeoutMs) {
    const deadline = Date.now() + timeoutMs;
    while (Date.now() < deadline) {
        if (!isProcessAlive(pid)) return true;
        await sleep(50);
    }
    return !isProcessAlive(pid);
}

// 取消状态机：accepted 直接取消；running 先标记请求、终止进程树，核验退出后才写 cancelled；
// 进程已死但记录仍为 running 时如实写 unknown，绝不假装取消成功。
export async function cancelTask(root, operationId, { callOperationId } = {}) {
    for (let round = 0; round < 3; round++) {
        const initial = readTaskRecord(root, operationId);
        if (!initial) return { outcome: "missing", record: undefined };
        if (isTerminal(initial.state)) return { outcome: "terminal", record: initial };

        if (initial.state === "accepted") {
            const result = await updateTask(root, operationId, (record) => {
                if (!record || isTerminal(record.state) || record.state !== "accepted") return undefined;
                return {
                    ...record,
                    state: "cancelled",
                    cancelRequestedAt: now(),
                    cancelOperationId: callOperationId ?? null,
                    cancelReason: "client-before-run",
                    finishedAt: now(),
                    updatedAt: now(),
                };
            });
            if (result.applied) return { outcome: "cancelled", record: result.record };
            continue;
        }

        if (!isProcessAlive(initial.workerPid)) {
            const result = await updateTask(root, operationId, (record) => {
                if (!record || isTerminal(record.state) || record.state !== "running") return undefined;
                return {
                    ...record,
                    state: "unknown",
                    unknownReason: "worker-exited-without-settlement",
                    finishedAt: now(),
                    updatedAt: now(),
                };
            });
            if (result.applied) return { outcome: "unknown", record: result.record };
            continue;
        }

        requireWorkerIdentity(initial, operationId, root);
        const marked = await updateTask(root, operationId, (record) => {
            if (!record || isTerminal(record.state) || record.state !== "running") return undefined;
            return {
                ...record,
                cancelRequestedAt: record.cancelRequestedAt ?? now(),
                cancelOperationId: record.cancelOperationId ?? callOperationId ?? null,
                updatedAt: now(),
            };
        });
        if (!marked.applied) {
            if (marked.record && isTerminal(marked.record.state)) return { outcome: "terminal", record: marked.record };
            continue;
        }
        const terminated = killProcessTree(initial.workerPid);
        if (!terminated || !await waitForExit(initial.workerPid, 5_000)) {
            const current = readTaskRecord(root, operationId);
            if (current && isTerminal(current.state)) return { outcome: "terminal", record: current };
            const error = new ChipdeckError("ResultUnknown", `取消未确认：无法确认进程树 ${initial.workerPid} 已退出；不重放，用 agent status --operation ${operationId} 核对`);
            error.operationId = operationId;
            throw error;
        }
        const settled = await updateTask(root, operationId, (record) => {
            if (!record || isTerminal(record.state) || record.state !== "running") return undefined;
            return {
                ...record,
                state: "cancelled",
                cancelReason: "process-tree-terminated",
                finishedAt: now(),
                updatedAt: now(),
            };
        });
        if (settled.applied) return { outcome: "cancelled", record: settled.record };
        return { outcome: "terminal", record: settled.record };
    }
    throw new ChipdeckError("ResultUnknown", `取消 ${operationId} 未能确认；先查询原操作，不重放`);
}
