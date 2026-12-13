import { spawn, type ChildProcess } from "node:child_process";
import { closeSync, openSync } from "node:fs";
import { HelperError } from "./inspect.ts";

export interface SpawnSpec {
    executable: string;
    args: string[];
    cwd: string;
    stdoutPath: string;
    stderrPath: string;
}

export interface SpawnOutcome {
    exitCode: number | null;
    signal: string | null;
}

export interface SpawnedProcess {
    pid: number;
    /** On Linux the detached child leads its own process group, so pgid equals pid. */
    pgid: number;
    exited: Promise<SpawnOutcome>;
}

export interface ProcessRunner {
    spawn(spec: SpawnSpec): SpawnedProcess;
    groupAlive(pgid: number): boolean;
    terminateGroup(pgid: number, signal: string): void;
}

export const realProcessRunner: ProcessRunner = {
    spawn(spec: SpawnSpec): SpawnedProcess {
        const stdoutFd = openSync(spec.stdoutPath, "a");
        const stderrFd = openSync(spec.stderrPath, "a");
        let child: ChildProcess;
        try {
            child = spawn(spec.executable, spec.args, {
                cwd: spec.cwd,
                shell: false,
                detached: process.platform !== "win32",
                stdio: ["ignore", stdoutFd, stderrFd],
                env: { PATH: "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin" },
            });
        } finally {
            closeSync(stdoutFd);
            closeSync(stderrFd);
        }
        if (child.pid === undefined) {
            throw new HelperError("RunUnavailable", `failed to spawn ${spec.executable}`);
        }
        const pid = child.pid;
        const exited = new Promise<SpawnOutcome>((resolve) => {
            let settled = false;
            const settle = (outcome: SpawnOutcome) => {
                if (!settled) {
                    settled = true;
                    resolve(outcome);
                }
            };
            child.once("error", () => settle({ exitCode: null, signal: "spawn-error" }));
            child.once("exit", (code, signal) => settle({ exitCode: code, signal }));
        });
        child.unref();
        return { pid, pgid: pid, exited };
    },
    groupAlive(pgid: number): boolean {
        try {
            process.kill(pgid, 0);
            return true;
        } catch (error) {
            return (error as NodeJS.ErrnoException).code === "EPERM";
        }
    },
    terminateGroup(pgid: number, signal: string): void {
        try {
            process.kill(-pgid, signal as NodeJS.Signals);
        } catch {
            try {
                process.kill(pgid, signal as NodeJS.Signals);
            } catch {
                // Group already gone; cancellation polling observes it as dead.
            }
        }
    },
};
