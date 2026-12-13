// F11① 产品启动器：解析打包产品内的 node/runtime/manifest 供应，并用
// Host `start` 的固定参数启动 owner。只读文件与摘要；不伪造供应、不改 lease 契约。
import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync, readFileSync, statSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { ChipdeckError } from "./errors.mjs";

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
    const sdkEntry = requireFile("Pi SDK 入口", join(root, "dist", "index.js"));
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
 * Spawn the packaged Host detached and wait until the root's owner descriptor
 * appears. A Host that exits first, or a timeout, fails closed without retry.
 */
export function startPackagedHost(supply, { rootPath, operationId, timeoutMs = 30_000 }) {
    const invocation = hostStartInvocation(supply, { rootPath, operationId });
    const child = spawn(invocation.command, invocation.args,
        { env: invocation.env, detached: true, stdio: "ignore", windowsHide: true });
    child.unref();
    const ownerPath = join(resolve(rootPath), ".chipdeck-owner.json");
    return new Promise((resolvePromise, reject) => {
        const started = Date.now();
        let timer;
        let done = false;
        let exitCode = null;
        const finish = (error, value) => {
            if (done) return;
            done = true;
            clearTimeout(timer);
            if (error) reject(error); else resolvePromise(value);
        };
        child.once("exit", code => { exitCode = code; });
        child.once("error", error => finish(new ChipdeckError("HostAuthorityUnavailable",
            `Host 无法启动：${error?.message ?? error}`, { command: invocation.command })));
        const poll = () => {
            if (done) return;
            if (existsSync(ownerPath)) return finish(undefined, { pid: child.pid, ownerPath });
            if (exitCode !== null) return finish(new ChipdeckError("HostAuthorityUnavailable",
                `Host start 退出码 ${exitCode}，未产生 owner`, { ownerPath, exitCode }));
            if (Date.now() - started > timeoutMs) return finish(new ChipdeckError("HostAuthorityUnavailable",
                "Host start 在限定时间内未产生 owner", { ownerPath, timeoutMs }));
            timer = setTimeout(poll, 100);
        };
        poll();
    });
}
