// F11① 供应形态（已定）：产品包携带 lease 能校验的固定 TS 源树与 workspace-runtime.json，
// 而不是编译后的 JS 图谱。清单逐文件 SHA-256，根摘要 = 清单字节的 SHA-256。
import { createHash } from "node:crypto";
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";

export const workspaceRuntimeEntry = "packages/workspace-service/src/bootstrap.ts";

/** Bounds the Host lease enforces when it opens a runtime manifest. */
export const workspaceRuntimeLimits = Object.freeze({ maxFiles: 512, maxManifestBytes: 65_536 });

const packageNames = ["contracts", "workspace-service", "agent-runtime", "embedded-tools", "prompt-system", "linux-executor"];
const runtimePath = new RegExp("^(?:packages/(?:" + packageNames.join("|") +
    ")/(?:package\\.json|src/.+\\.ts)|packages/contracts/schemas/.+\\.json)$", "u");

const sha256 = bytes => createHash("sha256").update(bytes).digest("hex");

function compare(left, right) {
    return left < right ? -1 : left > right ? 1 : 0;
}

/** Every file the lease may pin, relative to the runtime root, sorted. */
export function listWorkspaceRuntimeFiles(sourceRoot) {
    const files = [];
    const walk = relativeDirectory => {
        if (!existsSync(join(sourceRoot, relativeDirectory))) return;
        for (const entry of readdirSync(join(sourceRoot, relativeDirectory), { withFileTypes: true })) {
            const relativePath = `${relativeDirectory}/${entry.name}`;
            if (entry.isDirectory()) {
                walk(relativePath);
            } else if (entry.isFile() && runtimePath.test(relativePath)) {
                files.push(relativePath);
            }
        }
    };
    for (const name of packageNames) walk(`packages/${name}`);
    const missing = [workspaceRuntimeEntry, "packages/contracts/package.json", "packages/workspace-service/package.json"]
        .filter(path => !files.includes(path));
    if (missing.length > 0) throw new Error(`workspace runtime source is missing: ${missing.join(", ")}`);
    return files.sort(compare);
}

/**
 * Copy the frozen runtime tree into an empty directory and write its manifest.
 * Returns the manifest bytes digest the Host `start` verb expects.
 */
export function buildWorkspaceRuntime({ sourceRoot, targetDirectory }) {
    const files = listWorkspaceRuntimeFiles(sourceRoot);
    if (files.length > workspaceRuntimeLimits.maxFiles) {
        throw new Error(`workspace runtime tree exceeds the lease file limit: ${files.length} > ${workspaceRuntimeLimits.maxFiles}`);
    }
    // Hash first: both lease bounds must be known before the target is created, so a
    // rejected manifest can never leave a partial tree that blocks retries.
    const sources = files.map(relativePath => ({
        relativePath, bytes: readFileSync(join(sourceRoot, relativePath)),
    }));
    const manifest = {
        schemaVersion: 1,
        files: sources.map(({ relativePath, bytes }) => ({ path: relativePath, sha256: sha256(bytes) })),
    };
    const manifestBytes = Buffer.from(JSON.stringify(manifest), "utf8");
    if (manifestBytes.length > workspaceRuntimeLimits.maxManifestBytes) {
        throw new Error(`workspace runtime manifest exceeds the lease size limit: ${manifestBytes.length} > ${workspaceRuntimeLimits.maxManifestBytes}`);
    }
    // Reserve the target exclusively; a concurrent writer must never be merged into
    // or cleaned up as if this build owned it.
    try {
        mkdirSync(targetDirectory);
    } catch (error) {
        if (error?.code === "EEXIST") {
            throw new Error(`workspace runtime target already exists: ${targetDirectory}`);
        }
        throw error;
    }
    try {
        for (const { relativePath, bytes } of sources) {
            const target = join(targetDirectory, relativePath.split("/").join(process.platform === "win32" ? "\\" : "/"));
            mkdirSync(dirname(target), { recursive: true });
            writeFileSync(target, bytes);
        }
        writeFileSync(join(targetDirectory, "workspace-runtime.json"), manifestBytes);
    } catch (error) {
        rmSync(targetDirectory, { recursive: true, force: true });
        throw error;
    }
    return { manifestPath: join(targetDirectory, "workspace-runtime.json"),
        manifestSha256: sha256(manifestBytes), fileCount: sources.length };
}

/** Recomputed digest of an already-built runtime manifest. */
export function workspaceRuntimeManifestDigest(runtimeDirectory) {
    return sha256(readFileSync(join(runtimeDirectory, "workspace-runtime.json")));
}

/** Verify every pinned file still matches its manifest entry (read-only). */
export function verifyWorkspaceRuntime(runtimeDirectory) {
    const manifest = JSON.parse(readFileSync(join(runtimeDirectory, "workspace-runtime.json"), "utf8"));
    for (const entry of manifest.files) {
        const bytes = readFileSync(join(runtimeDirectory, ...entry.path.split("/")));
        if (sha256(bytes) !== entry.sha256) throw new Error(`workspace runtime file changed: ${entry.path}`);
    }
    return true;
}
