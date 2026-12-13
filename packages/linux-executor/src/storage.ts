import { closeSync, mkdirSync, openSync, readFileSync, renameSync, unlinkSync, writeFileSync, writeSync } from "node:fs";
import { join } from "node:path";
import { HelperError } from "./inspect.ts";

export type RunStatus = "prepared" | "running" | "succeeded" | "failed" | "cancelled";

export interface RunAuthority {
    rootId: string;
    restoreGeneration: string;
    authorityId: string;
    authorityEpoch: string;
    fencingToken: string;
}

export interface RunRecord {
    remoteRunId: string;
    status: RunStatus;
    executable: string;
    args: string[];
    toolId: string;
    toolSha256: string;
    authority: RunAuthority;
    pid?: number;
    pgid?: number;
    cancelRequested?: boolean;
    exitCode?: number | null;
    signal?: string | null;
    createdAt: string;
    startedAt?: string;
    endedAt?: string;
    error?: string;
}

export interface RunLock {
    remoteRunId: string;
    rootId: string;
    authorityId: string;
    fencingToken: string;
    pid: number;
    createdAt: string;
}

const RUN_ID_PATTERN = /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/u;

export function isValidRunId(remoteRunId: string): boolean {
    return RUN_ID_PATTERN.test(remoteRunId) && remoteRunId !== "." && remoteRunId !== "..";
}

export function runDir(remoteRoot: string, remoteRunId: string): string {
    return join(remoteRoot, "runs", remoteRunId);
}

function statePath(remoteRoot: string, remoteRunId: string): string {
    return join(remoteRoot, "state", `${remoteRunId}.json`);
}

function lockPath(remoteRoot: string, remoteRunId: string): string {
    return join(remoteRoot, "locks", `${remoteRunId}.lock`);
}

export function ensureRunDirs(
    remoteRoot: string,
    remoteRunId: string,
): { workDir: string; outputDir: string; logsDir: string } {
    const base = runDir(remoteRoot, remoteRunId);
    const dirs = {
        workDir: join(base, "work"),
        outputDir: join(base, "output"),
        logsDir: join(base, "logs"),
    };
    mkdirSync(join(remoteRoot, "state"), { recursive: true });
    mkdirSync(join(remoteRoot, "locks"), { recursive: true });
    for (const dir of Object.values(dirs)) mkdirSync(dir, { recursive: true });
    return dirs;
}

export function saveRecord(remoteRoot: string, record: RunRecord): void {
    const target = statePath(remoteRoot, record.remoteRunId);
    const tmp = `${target}.tmp-${process.pid}`;
    writeFileSync(tmp, JSON.stringify(record) + "\n", "utf8");
    renameSync(tmp, target);
}

export function loadRecord(remoteRoot: string, remoteRunId: string): RunRecord | undefined {
    let text: string;
    try {
        text = readFileSync(statePath(remoteRoot, remoteRunId), "utf8");
    } catch {
        return undefined;
    }
    try {
        return JSON.parse(text) as RunRecord;
    } catch {
        throw new HelperError("RunUnavailable", `run record for ${remoteRunId} is corrupt`);
    }
}

export function processAlive(pid: number): boolean {
    try {
        process.kill(pid, 0);
        return true;
    } catch (error) {
        return (error as NodeJS.ErrnoException).code === "EPERM";
    }
}

/**
 * Acquires the per-run remote lock. Returns true when the caller owns it
 * (freshly created, same-identity replay, or reclaimed from a dead helper);
 * false when a live different authority holds it or the lock is corrupt.
 */
export function acquireLock(remoteRoot: string, lock: RunLock): boolean {
    const path = lockPath(remoteRoot, lock.remoteRunId);
    for (let attempt = 0; attempt < 2; attempt++) {
        try {
            const fd = openSync(path, "wx");
            try {
                writeSync(fd, JSON.stringify(lock) + "\n");
            } finally {
                closeSync(fd);
            }
            return true;
        } catch (error) {
            if ((error as NodeJS.ErrnoException).code !== "EEXIST") throw error;
        }
        let existing: RunLock;
        try {
            existing = JSON.parse(readFileSync(path, "utf8")) as RunLock;
        } catch {
            return false;
        }
        const sameIdentity = existing.rootId === lock.rootId
            && existing.authorityId === lock.authorityId
            && existing.fencingToken === lock.fencingToken;
        if (processAlive(existing.pid)) return sameIdentity;
        try {
            unlinkSync(path);
        } catch {
            return false;
        }
    }
    return false;
}

export function releaseLock(remoteRoot: string, remoteRunId: string): void {
    try {
        unlinkSync(lockPath(remoteRoot, remoteRunId));
    } catch {
        // Already released or never held; releasing stays idempotent.
    }
}
