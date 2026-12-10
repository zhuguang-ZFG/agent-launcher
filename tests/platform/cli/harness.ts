// F11 commands-cli 夹具：真实子进程驱动 apps/cli/bin/embit.mjs，状态/会话/代理目录全部隔离；
// 假 Pi 运行时只用于验证 CLI 分发、冻结提交与零重放，不代表真实代理回合。

import { spawn, spawnSync } from "node:child_process";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { main } from "../../../apps/cli/src/main.mjs";
import { cancelTask, isTerminal, readTaskRecord, waitForExit } from "../../../apps/cli/src/task-store.mjs";
import { sharedRuntime } from "./runtime-assets.ts";

export const repository = fileURLToPath(new URL("../../../", import.meta.url));
export const cliEntry = join(repository, "apps/cli", "bin", "embit.mjs");

export function collector() {
    const chunks: string[] = [];
    return {
        chunks,
        write(text: string) { chunks.push(String(text)); return true; },
        get text() { return chunks.join(""); },
    };
}

type Cleanup = { after(fn: () => void | Promise<void>): void };
type RunResult = { status: number; stdout: string; stderr: string };
type AsyncRunOptions = {
    input?: string;
    env?: Record<string, string | undefined>;
    timeoutMs?: number;
    startup?: { ready: () => boolean; timeoutMs: number };
};

const OPERATION_ID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function operationIdOf(argv: string[]) {
    for (let index = 0; index < argv.length; index++) {
        const token = argv[index];
        const value = token === "--operation-id" ? argv[index + 1]
            : token.startsWith("--operation-id=") ? token.slice("--operation-id=".length) : undefined;
        if (value !== undefined) return OPERATION_ID_PATTERN.test(value) ? value : undefined;
    }
    return undefined;
}

export function fixture(t: Cleanup) {
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-cli-"));
    const activeRuns = new Set<() => Promise<void>>();
    let retainRoot = false;
    t.after(async () => {
        if (activeRuns.size > 0) {
            const results = await Promise.allSettled(Array.from(activeRuns, cleanup => cleanup()));
            const errors = results.flatMap(result => result.status === "rejected" ? [result.reason] : []);
            if (errors.length > 0) throw new AggregateError(errors, `fixture cleanup failed; retained ${root}`);
        }
        if (!retainRoot) rmSync(root, { recursive: true, force: true });
    });
    const env: Record<string, string | undefined> = {
        ...process.env,
        EMBIT_CLI_STATE_DIR: join(root, "state"),
        EMBIT_CODING_AGENT_DIR: join(root, "agent"),
        EMBIT_SESSION_DIR: join(root, "sessions"),
        EMBIT_PI_BUNDLE: join(root, "missing", "cli.js"),
        EMBIT_CLI_RUNTIME_ROOT: sharedRuntime(),
        FAKE_PI_SIDE_EFFECT: join(root, "side-effects.jsonl"),
    };
    function childEnvOf(options: { env?: Record<string, string | undefined> } = {}) {
        const childEnv: Record<string, string | undefined> = { ...env, ...options.env };
        delete childEnv.NODE_TEST_CONTEXT;
        return childEnv;
    }
    function run(argv: string[], options: { input?: string; env?: Record<string, string | undefined> } = {}) {
        const result = spawnSync(process.execPath, [cliEntry, ...argv], {
            cwd: root,
            env: childEnvOf(options),
            encoding: "utf8",
            input: options.input,
            timeout: 30_000,
            maxBuffer: 4 * 1024 * 1024,
            windowsHide: true,
        });
        if (result.error) throw result.error;
        return { status: result.status ?? -1, stdout: result.stdout ?? "", stderr: result.stderr ?? "" };
    }
    async function runAsync(argv: string[], options: AsyncRunOptions = {}) {
        const operationId = operationIdOf(argv);
        if (!operationId) throw new Error("fixture.runAsync requires an explicit operation id for cleanup");
        const childEnv = childEnvOf(options);
        const taskRoot = childEnv.EMBIT_CLI_STATE_DIR!;
        const timeoutMs = options.timeoutMs ?? 30_000;
        const child = spawn(process.execPath, [cliEntry, ...argv], {
            cwd: root, env: childEnv, stdio: ["pipe", "pipe", "pipe"], windowsHide: true,
        });
        let stdout = "";
        let stderr = "";
        let spawnError: Error | undefined;
        child.stdout.setEncoding("utf8");
        child.stderr.setEncoding("utf8");
        child.stdout.on("data", (chunk: string) => { stdout += chunk; });
        child.stderr.on("data", (chunk: string) => { stderr += chunk; });
        child.once("error", (error) => { spawnError = error; });
        const closed = new Promise<RunResult>((resolve) => {
            child.once("close", (code) => resolve({ status: code ?? -1, stdout, stderr }));
        });
        child.stdin.on("error", () => { /* process close supplies the authoritative outcome */ });
        child.stdin.end(options.input ?? "");

        let cleanupPromise: Promise<void> | undefined;
        const cleanup = () => cleanupPromise ??= (async () => {
            // Stop the owned frontend before examining the record so it cannot submit after cleanup.
            if (child.pid && child.exitCode === null && child.signalCode === null) child.kill("SIGKILL");
            let closeTimer: ReturnType<typeof setTimeout> | undefined;
            try {
                await Promise.race([closed, new Promise<never>((_, reject) => {
                    closeTimer = setTimeout(() => reject(new Error("fixture CLI did not close after termination")), 5_000);
                })]);
            } finally {
                clearTimeout(closeTimer);
            }
            const initial = readTaskRecord(taskRoot, operationId);
            if (!initial) return;
            if (initial.state === "running" && (!Number.isInteger(initial.workerPid) || initial.workerPid <= 0)) {
                throw new Error(`running task ${operationId} has no worker identity`);
            }
            const settled = isTerminal(initial.state) ? initial : (await cancelTask(taskRoot, operationId)).record;
            if (!settled || !isTerminal(settled.state) || settled.state === "unknown") {
                throw new Error(`could not confirm cleanup of task ${operationId}`);
            }
            const workerPid = initial.workerPid ?? settled.workerPid;
            if (workerPid && !await waitForExit(workerPid, 5_000)) {
                throw new Error(`fixture worker ${workerPid} remains alive for ${operationId}`);
            }
        })();
        activeRuns.add(cleanup);
        let timer: ReturnType<typeof setTimeout> | undefined;
        let failure: unknown;
        try {
            const startup = options.startup;
            if (startup) {
                const { ready, timeoutMs: startupTimeoutMs } = startup;
                const deadline = performance.now() + startupTimeoutMs;
                const started = await Promise.race([closed, new Promise<true>((resolve, reject) => {
                    function check() {
                        try {
                            const remaining = deadline - performance.now();
                            if (remaining <= 0) reject(new Error(`fixture Pi startup timed out after ${startupTimeoutMs}ms`));
                            else if (ready()) resolve(true);
                            else timer = setTimeout(check, Math.min(25, remaining));
                        } catch (error) {
                            reject(error);
                        }
                    }
                    check();
                })]);
                clearTimeout(timer);
                if (started !== true) {
                    throw spawnError ?? new Error(`fixture CLI exited with status ${started.status} before Pi startup`);
                }
            }
            const result = await Promise.race([closed, new Promise<never>((_, reject) => {
                timer = setTimeout(() => reject(new Error(`fixture CLI timed out after ${timeoutMs}ms`)), timeoutMs);
            })]);
            if (spawnError) throw spawnError;
            return result;
        } catch (error) {
            failure = new Error(`${(error as Error).message}\nstdout:\n${stdout}\nstderr:\n${stderr}`, { cause: error });
            throw failure;
        } finally {
            clearTimeout(timer);
            try {
                await cleanup();
            } catch (error) {
                retainRoot = true;
                const message = `fixture cleanup failed; retained ${root}`;
                if (failure) throw new AggregateError([failure, error], message);
                throw new Error(message, { cause: error });
            } finally {
                activeRuns.delete(cleanup);
            }
        }
    }
    function fakeBundle(options: { exit?: number; stdout?: string; sleepMs?: number } = {}) {
        const file = join(root, "fake-pi.cjs");
        const sleepMs = options.sleepMs ?? 0;
        writeFileSync(file, [
            `const { appendFileSync, readFileSync } = require("node:fs");`,
            `const log = process.env.FAKE_PI_SIDE_EFFECT;`,
            `const raw = process.argv.includes("--stdin-raw");`,
            `const stdin = readFileSync(0, "utf8");`,
            // 复刻固定 Pi 的 stdin 语义：没有 --stdin-raw 时 trim 后为空则不提交。
            `const prompt = raw ? (stdin || undefined) : (stdin.trim() || undefined);`,
            `if (log) appendFileSync(log, JSON.stringify({ argv: process.argv.slice(2), stdin: prompt, pid: process.pid }) + "\\n");`,
            `process.stdout.write(${JSON.stringify(options.stdout ?? "pi-run-output")} + "\\n");`,
            ...(sleepMs > 0 ? [`Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ${sleepMs});`] : []),
            `process.exit(${options.exit ?? 0});`,
        ].join("\n"), "utf8");
        return file;
    }
    function sideEffects() {
        const file = env.FAKE_PI_SIDE_EFFECT as string;
        if (!existsSync(file)) return [] as Array<{ argv: string[]; stdin?: string; pid: number }>;
        return readFileSync(file, "utf8").trim().split("\n").filter(Boolean)
            .map((line) => JSON.parse(line) as { argv: string[]; stdin?: string; pid: number });
    }
    function write(relativePath: string, content: string | Buffer) {
        const file = join(root, relativePath);
        mkdirSync(join(file, ".."), { recursive: true });
        writeFileSync(file, content);
        return file;
    }
    return { root, env, run, runAsync, fakeBundle, sideEffects, write };
}

type MainFn = (argv: string[], ctx: Record<string, unknown>) => Promise<number>;

// 真实子进程无法提供 TTY；TTY 分支用注入 ctx 覆盖，重定向分支必须走 fixture().run。
export async function runInProcess(env: Record<string, string | undefined>, cwd: string, argv: string[],
    options: { stdinIsTTY?: boolean } = {}) {
    const stdout = collector();
    const stderr = collector();
    const runMain = main as unknown as MainFn;
    const status = await runMain(argv, { env, cwd, stdout, stderr, stdinIsTTY: Boolean(options.stdinIsTTY) });
    return { status, stdout: stdout.text, stderr: stderr.text };
}
