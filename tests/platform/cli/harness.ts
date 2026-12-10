// F11 commands-cli 夹具：真实子进程驱动 apps/cli/bin/embit.mjs，状态/会话/代理目录全部隔离；
// 假 Pi 运行时只用于验证 CLI 分发、冻结提交与零重放，不代表真实代理回合。

import { spawnSync } from "node:child_process";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { main } from "../../../apps/cli/src/main.mjs";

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

type Cleanup = { after(fn: () => void): void };

export function fixture(t: Cleanup) {
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-cli-"));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const env: Record<string, string | undefined> = {
        ...process.env,
        EMBIT_CLI_STATE_DIR: join(root, "state"),
        EMBIT_CODING_AGENT_DIR: join(root, "agent"),
        EMBIT_SESSION_DIR: join(root, "sessions"),
        EMBIT_PI_BUNDLE: join(root, "missing", "cli.js"),
        FAKE_PI_SIDE_EFFECT: join(root, "side-effects.jsonl"),
    };
    function run(argv: string[], options: { input?: string; env?: Record<string, string | undefined> } = {}) {
        const childEnv: Record<string, string | undefined> = { ...env, ...options.env };
        delete childEnv.NODE_TEST_CONTEXT;
        const result = spawnSync(process.execPath, [cliEntry, ...argv], {
            cwd: root,
            env: childEnv,
            encoding: "utf8",
            input: options.input,
            timeout: 30_000,
            maxBuffer: 4 * 1024 * 1024,
            windowsHide: true,
        });
        if (result.error) throw result.error;
        return { status: result.status ?? -1, stdout: result.stdout ?? "", stderr: result.stderr ?? "" };
    }
    function fakeBundle(options: { exit?: number; stdout?: string; sleepMs?: number } = {}) {
        const file = join(root, "fake-pi.cjs");
        const sleepMs = options.sleepMs ?? 0;
        writeFileSync(file, [
            `const { appendFileSync, readFileSync } = require("node:fs");`,
            `const log = process.env.FAKE_PI_SIDE_EFFECT;`,
            `const stdin = readFileSync(0, "utf8");`,
            `if (log) appendFileSync(log, JSON.stringify({ argv: process.argv.slice(2), stdin }) + "\\n");`,
            `process.stdout.write(${JSON.stringify(options.stdout ?? "pi-run-output")} + "\\n");`,
            ...(sleepMs > 0 ? [`Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ${sleepMs});`] : []),
            `process.exit(${options.exit ?? 0});`,
        ].join("\n"), "utf8");
        return file;
    }
    function sideEffects() {
        const file = env.FAKE_PI_SIDE_EFFECT as string;
        if (!existsSync(file)) return [] as Array<{ argv: string[]; stdin: string }>;
        return readFileSync(file, "utf8").trim().split("\n").filter(Boolean)
            .map((line) => JSON.parse(line) as { argv: string[]; stdin: string });
    }
    function write(relativePath: string, content: string | Buffer) {
        const file = join(root, relativePath);
        mkdirSync(join(file, ".."), { recursive: true });
        writeFileSync(file, content);
        return file;
    }
    return { root, env, run, fakeBundle, sideEffects, write };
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
