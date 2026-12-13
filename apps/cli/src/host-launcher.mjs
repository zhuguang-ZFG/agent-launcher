// F11① 产品启动器：解析打包产品内的 node/runtime/manifest 供应，并用
// Host `start` 的固定参数启动 owner。只读文件与摘要；不伪造供应、不改 lease 契约。
import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync, readFileSync, statSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { ChipdeckError } from "./errors.mjs";
import { queryHostSessions } from "./host-session.mjs";

const sha256File = path => createHash("sha256").update(readFileSync(path)).digest("hex");

/** The packaged product root; dev checkouts have no runtime payload and fail closed. */
export function packagedProductRoot(env = process.env) {
    if (typeof env.CHIPDECK_PRODUCT_ROOT === "string" && env.CHIPDECK_PRODUCT_ROOT.length > 0)
        return resolve(env.CHIPDECK_PRODUCT_ROOT);
    return resolve(dirname(fileURLToPath(import.meta.url)), "../..");
}

function requireFile(label, path) {
    if (!existsSync(path) || !statSync(path).isFile())
        throw new ChipdeckError("CapabilityUnavailable", `产品包缺少 ${label}：${path}`, { path });
    return path;
}

/**
 * Resolve and verify the packaged launch supply. The manifest digest is recomputed
 * from the packaged bytes and must match the recorded digest when present.
 */
export function packagedHostSupply(productRoot = packagedProductRoot()) {
    const root = resolve(productRoot);
    const hostExe = requireFile("Host 可执行文件", join(root, "runtime", "AgentLauncher.Host.exe"));
    const nodeExe = requireFile("Node 运行时", join(root, "runtime", "node.exe"));
    const manifestPath = requireFile("工作区运行时清单", join(root, "runtime", "workspace-runtime", "workspace-runtime.json"));
    const sdkEntry = requireFile("Pi SDK 入口", join(root, "dist", "bundle", "index.js"));
    const manifestDigest = sha256File(manifestPath);
    const recordedPath = join(root, "runtime", "workspace-runtime.sha256");
    if (existsSync(recordedPath)) {
        const recorded = readFileSync(recordedPath, "utf8").trim().toLowerCase();
        if (recorded !== manifestDigest)
            throw new ChipdeckError("OwnerIdentityMismatch", "工作区运行时清单摘要与包内记录不一致", { path: recordedPath });
    }
    return {
        productRoot: root, hostExe, nodeExe, nodeDigest: sha256File(nodeExe),
        runtimeDirectory: dirname(manifestPath), manifestDigest,
        env: { ...process.env, PI_PACKAGE_DIR: root, EMBIT_PI_SDK_ENTRY: sdkEntry },
    };
}

/** The exact Host `start` invocation the packaged supply supports. */
export function hostStartInvocation(supply, { rootPath, operationId }) {
    return {
        command: supply.hostExe,
        args: ["start", "--root", resolve(rootPath), "--operation-id", operationId,
            "--node", supply.nodeExe, "--node-digest", supply.nodeDigest,
            "--runtime", supply.runtimeDirectory, "--manifest-digest", supply.manifestDigest],
        env: supply.env,
    };
}

/**
 * Spawn the packaged Host detached and report success only after the native
 * client accepts the new owner over the authenticated pipe. An existing owner
 * is never adopted: a stale descriptor must not mask a failed launch.
 */
export function startPackagedHost(supply, { rootPath, operationId, timeoutMs = 30_000, verifyOwner = undefined }) {
    const root = resolve(rootPath);
    const ownerPath = join(root, ".chipdeck-owner.json");
    if (existsSync(ownerPath)) {
        throw new ChipdeckError("HostAuthorityUnavailable", "root 已有 Host owner；不自动重复启动", { ownerPath });
    }
    const verify = verifyOwner ?? (async () => {
        await queryHostSessions({
            cwd: root, ownerPath, hostExecutable: supply.hostExe, env: supply.env,
            timeoutMs: Math.min(8_000, timeoutMs),
        });
    });
    const invocation = hostStartInvocation(supply, { rootPath: root, operationId });
    const child = spawn(invocation.command, invocation.args,
        { env: invocation.env, detached: true, stdio: "ignore", windowsHide: true });
    child.unref();
    return new Promise((resolvePromise, reject) => {
        const started = Date.now();
        let timer;
        let done = false;
        let polling = false;
        let exitCode = null;
        let verifyError;
        const finish = (error, value) => {
            if (done) return;
            done = true;
            clearTimeout(timer);
            if (error) reject(error); else resolvePromise(value);
        };
        child.once("exit", code => { exitCode = code; });
        child.once("error", error => finish(new ChipdeckError("HostAuthorityUnavailable",
            `Host 无法启动：${error?.message ?? error}`, { command: invocation.command })));
        const poll = async () => {
            if (done || polling) return;
            polling = true;
            try {
                if (existsSync(ownerPath)) {
                    if (exitCode !== null) return finish(new ChipdeckError("HostAuthorityUnavailable",
                        `Host start 退出码 ${exitCode}，owner 未被认证`, { ownerPath, exitCode }));
                    try {
                        await verify({ ownerPath, rootPath: root });
                        // The probe can outlive the launched Host: never report a dead
                        // child or an expired deadline as a successful start.
                        if (exitCode !== null) {
                            return finish(new ChipdeckError("HostAuthorityUnavailable",
                                `Host start 退出码 ${exitCode}，owner 未被认证`, { ownerPath, exitCode }));
                        }
                        if (Date.now() - started > timeoutMs) {
                            return finish(new ChipdeckError("HostAuthorityUnavailable",
                                "Host start 在限定时间内未产生已认证 owner", { ownerPath, timeoutMs }));
                        }
                        return finish(undefined, { pid: child.pid, ownerPath });
                    } catch (error) {
                        verifyError = error;
                    }
                } else if (exitCode !== null) {
                    return finish(new ChipdeckError("HostAuthorityUnavailable",
                        `Host start 退出码 ${exitCode}，未产生 owner`, { ownerPath, exitCode }));
                }
                if (Date.now() - started > timeoutMs) {
                    return finish(new ChipdeckError("HostAuthorityUnavailable",
                        "Host start 在限定时间内未产生已认证 owner",
                        { ownerPath, timeoutMs, verifyCode: verifyError?.code }));
                }
                timer = setTimeout(() => { polling = false; void poll(); }, 100);
            } finally {
                if (!done) polling = false;
            }
        };
        void poll();
    });
}
