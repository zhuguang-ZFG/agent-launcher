import {
    createHash,
    createPrivateKey,
    createPublicKey,
    sign as signBytes,
    verify as verifyBytes,
    type KeyObject,
} from "node:crypto";
import {
    existsSync,
    lstatSync,
    mkdirSync,
    mkdtempSync,
    readFileSync,
    readdirSync,
    realpathSync,
    renameSync,
    rmSync,
    statSync,
    writeFileSync,
    type Stats,
} from "node:fs";
import { basename, dirname, isAbsolute, join, relative, resolve, sep } from "node:path";

export const HELPER_DISTRIBUTION_SCHEMA_VERSION = "e19-a1.helper-distribution.v1";

export type DistributionErrorCode =
    | "DistributionInvalid"
    | "DistributionIntegrityFailed"
    | "DistributionTargetBusy"
    | "DistributionWriteFailed"
    | "DistributionSignatureRequired"
    | "DistributionSignatureInvalid";

export class DistributionError extends Error {
    readonly code: DistributionErrorCode;

    constructor(code: DistributionErrorCode, message: string) {
        super(message);
        this.name = "DistributionError";
        this.code = code;
    }
}

export interface DistributionFile {
    /** POSIX-style path relative to the bundle root. */
    path: string;
    sha256: string;
    size: number;
}

export interface HelperDistribution {
    schemaVersion: typeof HELPER_DISTRIBUTION_SCHEMA_VERSION;
    helperVersion: string;
    platform: string;
    nodeVersion: string;
    entry: string;
    bundleDigest: string;
    files: DistributionFile[];
    /** Presence only; cryptographic verification and key distribution are not implemented here. */
    signature: string | null;
    signatureRequiredForRelease: true;
}

export interface BuildDistributionOptions {
    sourceRoot: string;
    outputRoot: string;
    helperVersion?: string;
    platform?: string;
    nodeVersion?: string;
}

export interface DistributionReceipt {
    distributionRoot: string;
    bundleDigest: string;
    files: number;
    entry: string;
    helperVersion: string;
    platform: string;
    nodeVersion: string;
    signaturePresent: boolean;
}

export interface InstallTool {
    toolId: string;
    path: string;
    sha256: string;
}

export interface InstallDistributionOptions {
    distributionRoot: string;
    targetRoot: string;
    /** Target userland ABI written into the helper manifest, e.g. glibc-2.39. */
    abi: string;
    tools?: InstallTool[];
    /** Reject an unsigned distribution before touching the target. */
    requireSignature?: boolean;
    /** Ed25519 public key (PEM) used to verify the distribution signature. */
    publicKeyPath?: string;
}

export interface InstallReceipt {
    targetRoot: string;
    entry: string;
    manifestPath: string;
    manifestSha256: string;
    files: number;
    tools: number;
    signaturePresent: boolean;
    signatureVerified: boolean;
}

const SHA256_PATTERN = /^[0-9a-f]{64}$/u;
const TOOL_ID_PATTERN = /^[a-z0-9][a-z0-9._-]{0,63}$/u;
const BUNDLE_ROOT_NAME = "bundle";

function invalid(message: string): never {
    throw new DistributionError("DistributionInvalid", message);
}

function sha256(value: Buffer | string): string {
    return createHash("sha256").update(value).digest("hex");
}

function normalizeRelative(path: string): string {
    if (path === "" || path.includes("\0") || isAbsolute(path)) invalid(`invalid bundle path: ${path}`);
    const normalized = path.split("\\").join("/");
    if (normalized === ".." || normalized.startsWith("../") || normalized.includes("/../") || normalized.endsWith("/..")) {
        invalid(`bundle path escapes the root: ${path}`);
    }
    return normalized;
}

function bundlePath(root: string, relativePath: string): string {
    return join(root, ...normalizeRelative(relativePath).split("/"));
}

export function computeBundleDigest(files: readonly DistributionFile[]): string {
    return sha256(JSON.stringify(files.map((file) => [file.path, file.sha256, file.size])));
}

function listBundleSourceFiles(sourceRoot: string): string[] {
    const files: string[] = [];
    for (const name of ["package.json", "README.md", "tsconfig.json"]) {
        const path = join(sourceRoot, name);
        if (!existsSync(path)) continue;
        const stats = lstatSync(path);
        if (stats.isSymbolicLink() || !stats.isFile()) invalid(`${name} must be a regular file`);
        files.push(name);
    }
    const srcRoot = join(sourceRoot, "src");
    if (!existsSync(srcRoot) || !statSync(srcRoot).isDirectory()) invalid("source root has no src directory");
    const walk = (directory: string, prefix: string): void => {
        for (const entry of readdirSync(directory, { withFileTypes: true }).sort((a, b) => a.name.localeCompare(b.name))) {
            const relativePath = `${prefix}/${entry.name}`;
            const absolute = join(directory, entry.name);
            if (entry.isSymbolicLink()) invalid(`source symlink is not allowed: ${relativePath}`);
            if (entry.isDirectory()) {
                walk(absolute, relativePath);
                continue;
            }
            if (!entry.isFile()) invalid(`source entry is not a regular file: ${relativePath}`);
            if (relativePath.endsWith(".ts")) files.push(relativePath);
        }
    };
    walk(srcRoot, "src");
    files.sort();
    return files;
}

function readDistribution(distributionRoot: string): HelperDistribution {
    let parsed: unknown;
    try {
        parsed = JSON.parse(readFileSync(join(distributionRoot, "distribution.json"), "utf8")) as unknown;
    } catch (error) {
        invalid(`cannot read distribution.json: ${(error as Error).message}`);
    }
    if (parsed === null || typeof parsed !== "object" || Array.isArray(parsed)) invalid("distribution.json must be an object");
    const distribution = parsed as Partial<HelperDistribution>;
    if (distribution.schemaVersion !== HELPER_DISTRIBUTION_SCHEMA_VERSION) {
        invalid(`distribution.schemaVersion must be ${HELPER_DISTRIBUTION_SCHEMA_VERSION}`);
    }
    for (const [key, value] of [
        ["helperVersion", distribution.helperVersion],
        ["platform", distribution.platform],
        ["nodeVersion", distribution.nodeVersion],
        ["entry", distribution.entry],
        ["bundleDigest", distribution.bundleDigest],
    ] as const) {
        if (typeof value !== "string" || value === "") invalid(`distribution.${key} must be a non-empty string`);
    }
    if (!SHA256_PATTERN.test(distribution.bundleDigest!)) invalid("distribution.bundleDigest must be a SHA-256 digest");
    if (!Array.isArray(distribution.files) || distribution.files.length === 0) invalid("distribution.files must be non-empty");
    if (distribution.signature !== null && typeof distribution.signature !== "string") {
        invalid("distribution.signature must be null or a string");
    }
    if (distribution.signatureRequiredForRelease !== true) {
        invalid("distribution.signatureRequiredForRelease must be true");
    }
    const seen = new Set<string>();
    const files: DistributionFile[] = [];
    for (const file of distribution.files) {
        if (file === null || typeof file !== "object") invalid("distribution.files entries must be objects");
        const path = normalizeRelative(String(file.path));
        if (seen.has(path)) invalid(`duplicate bundle path: ${path}`);
        seen.add(path);
        if (!SHA256_PATTERN.test(String(file.sha256))) invalid(`invalid digest for ${path}`);
        if (!Number.isSafeInteger(file.size) || file.size < 0) invalid(`invalid size for ${path}`);
        files.push({ path, sha256: file.sha256, size: file.size });
    }
    const entry = normalizeRelative(distribution.entry!);
    if (!files.some((file) => file.path === entry)) invalid(`distribution entry is not in files: ${entry}`);
    if (computeBundleDigest(files) !== distribution.bundleDigest) {
        throw new DistributionError("DistributionIntegrityFailed", "distribution bundle digest does not match its file list");
    }
    return {
        schemaVersion: HELPER_DISTRIBUTION_SCHEMA_VERSION,
        helperVersion: distribution.helperVersion!,
        platform: distribution.platform!,
        nodeVersion: distribution.nodeVersion!,
        entry,
        bundleDigest: distribution.bundleDigest!,
        files,
        signature: distribution.signature ?? null,
        signatureRequiredForRelease: true,
    };
}

function assertBundleFile(bundleRoot: string, file: DistributionFile): void {
    const absolute = bundlePath(bundleRoot, file.path);
    let stats: Stats;
    try {
        stats = lstatSync(absolute);
    } catch {
        throw new DistributionError("DistributionIntegrityFailed", `bundle file is missing: ${file.path}`);
    }
    if (stats.isSymbolicLink() || !stats.isFile()) {
        throw new DistributionError("DistributionIntegrityFailed", `bundle file is not a regular file: ${file.path}`);
    }
    const content = readFileSync(absolute);
    if (content.byteLength !== file.size || sha256(content) !== file.sha256) {
        throw new DistributionError("DistributionIntegrityFailed", `bundle file digest mismatch: ${file.path}`);
    }
}

function validateTools(tools: readonly InstallTool[] | undefined): Array<{ toolId: string; path: string; sha256: string }> {
    const ids = new Set<string>();
    const paths = new Set<string>();
    const validated: Array<{ toolId: string; path: string; sha256: string }> = [];
    for (const tool of tools ?? []) {
        if (!TOOL_ID_PATTERN.test(tool.toolId)) invalid(`invalid toolId: ${tool.toolId}`);
        if (ids.has(tool.toolId)) invalid(`duplicate toolId: ${tool.toolId}`);
        ids.add(tool.toolId);
        if (!isAbsolute(tool.path) || tool.path.includes("\0")) invalid(`tool path must be absolute: ${tool.toolId}`);
        if (!SHA256_PATTERN.test(tool.sha256)) invalid(`invalid tool digest: ${tool.toolId}`);
        let resolved: string;
        try {
            resolved = realpathSync(tool.path);
            if (!statSync(resolved).isFile()) invalid(`tool path is not a regular file: ${tool.toolId}`);
        } catch (error) {
            if (error instanceof DistributionError) throw error;
            invalid(`tool path does not exist: ${tool.toolId}`);
        }
        if (paths.has(resolved)) invalid(`duplicate tool path: ${resolved}`);
        paths.add(resolved);
        if (sha256(readFileSync(resolved)) !== tool.sha256) {
            throw new DistributionError("DistributionIntegrityFailed", `tool digest mismatch: ${tool.toolId}`);
        }
        validated.push({ toolId: tool.toolId, path: resolved, sha256: tool.sha256 });
    }
    return validated;
}

/** Canonical bytes signed/verified for a distribution; bundleDigest covers every file digest. */
export function helperDistributionSignaturePayload(distribution: HelperDistribution): Buffer {
    return Buffer.from(JSON.stringify({
        schemaVersion: distribution.schemaVersion,
        helperVersion: distribution.helperVersion,
        platform: distribution.platform,
        nodeVersion: distribution.nodeVersion,
        entry: distribution.entry,
        bundleDigest: distribution.bundleDigest,
    }), "utf8");
}

export interface SignDistributionOptions {
    distributionRoot: string;
    /** Ed25519 private key (PKCS#8 PEM). */
    privateKeyPath: string;
}

export interface SignDistributionReceipt {
    distributionRoot: string;
    bundleDigest: string;
    signatureSha256: string;
}

/**
 * Signs the canonical metadata (including bundleDigest) with an operator
 * Ed25519 key and writes the signature into distribution.json. Key
 * generation, custody, trust-root publication and release approval are
 * operational steps and are not performed here.
 */
export function signHelperDistribution(options: SignDistributionOptions): SignDistributionReceipt {
    const distributionRoot = realpathSync(options.distributionRoot);
    const distribution = readDistribution(distributionRoot);
    let privateKey: KeyObject;
    try {
        privateKey = createPrivateKey(readFileSync(options.privateKeyPath));
    } catch (error) {
        throw new DistributionError("DistributionSignatureInvalid", `cannot read signing key: ${(error as Error).message}`);
    }
    let signature: string;
    try {
        signature = signBytes(null, helperDistributionSignaturePayload(distribution), privateKey).toString("base64");
    } catch (error) {
        throw new DistributionError("DistributionSignatureInvalid", `cannot sign distribution: ${(error as Error).message}`);
    }
    const updated: HelperDistribution = { ...distribution, signature };
    try {
        writeFileSync(join(distributionRoot, "distribution.json"), JSON.stringify(updated, null, 2) + "\n", "utf8");
    } catch (error) {
        throw new DistributionError("DistributionWriteFailed", `cannot write signed distribution: ${(error as Error).message}`);
    }
    return {
        distributionRoot,
        bundleDigest: distribution.bundleDigest,
        signatureSha256: sha256(Buffer.from(signature, "utf8")),
    };
}

function verifyDistributionSignature(distribution: HelperDistribution, publicKeyPath: string): void {
    if (distribution.signature === null) {
        throw new DistributionError("DistributionSignatureRequired", "distribution is not signed");
    }
    let publicKey: KeyObject;
    try {
        publicKey = createPublicKey(readFileSync(publicKeyPath));
    } catch (error) {
        throw new DistributionError("DistributionSignatureInvalid", `cannot read verification key: ${(error as Error).message}`);
    }
    let valid = false;
    try {
        valid = verifyBytes(null, helperDistributionSignaturePayload(distribution), publicKey,
            Buffer.from(distribution.signature, "base64"));
    } catch {
        valid = false;
    }
    if (!valid) throw new DistributionError("DistributionSignatureInvalid", "distribution signature does not verify");
}

export function verifyHelperDistributionSignature(distributionRoot: string, publicKeyPath: string): void {
    verifyDistributionSignature(readDistribution(realpathSync(distributionRoot)), publicKeyPath);
}

/**
 * True when child is the same path as parent or nested inside it. On Windows,
 * relative() returns the absolute target across drives, which is never nested
 * inside a path on another drive (CI checks out on one drive, TEMP on another).
 */
function isSameOrNested(child: string, parent: string): boolean {
    const rel = relative(parent, child);
    return rel === "" || (!isAbsolute(rel) && rel !== ".." && !rel.startsWith(`..${sep}`));
}

/**
 * Builds a deterministic helper bundle and digest manifest. No timestamps,
 * network access or install-root paths are embedded; install writes the
 * absolute helper manifest. Rebuilding the same source yields the same
 * bundleDigest.
 */
export function buildHelperDistribution(options: BuildDistributionOptions): DistributionReceipt {
    const sourceRoot = realpathSync(options.sourceRoot);
    const outputRoot = resolve(options.outputRoot);
    if (isSameOrNested(outputRoot, sourceRoot)) {
        invalid("output root must be outside the source root");
    }
    if (existsSync(outputRoot)) {
        throw new DistributionError("DistributionTargetBusy", `output root already exists: ${outputRoot}`);
    }
    const packageJson = JSON.parse(readFileSync(join(sourceRoot, "package.json"), "utf8")) as { version?: unknown };
    const helperVersion = options.helperVersion ?? (typeof packageJson.version === "string" ? packageJson.version : "");
    if (helperVersion === "") invalid("helper version is missing");
    const platform = options.platform ?? "linux-x64";
    const nodeVersion = options.nodeVersion ?? "24.14.0";
    const sourceFiles = listBundleSourceFiles(sourceRoot);
    if (!sourceFiles.includes("package.json")) invalid("package.json is required");
    if (!sourceFiles.includes("src/main.ts")) invalid("src/main.ts is required");
    const files: DistributionFile[] = sourceFiles.map((path) => {
        const content = readFileSync(bundlePath(sourceRoot, path));
        return { path, sha256: sha256(content), size: content.byteLength };
    });
    const distribution: HelperDistribution = {
        schemaVersion: HELPER_DISTRIBUTION_SCHEMA_VERSION,
        helperVersion,
        platform,
        nodeVersion,
        entry: "src/main.ts",
        bundleDigest: computeBundleDigest(files),
        files,
        signature: null,
        signatureRequiredForRelease: true,
    };
    const bundleRoot = join(outputRoot, BUNDLE_ROOT_NAME);
    try {
        mkdirSync(bundleRoot, { recursive: true });
        for (const file of files) {
            const target = bundlePath(bundleRoot, file.path);
            mkdirSync(dirname(target), { recursive: true });
            writeFileSync(target, readFileSync(bundlePath(sourceRoot, file.path)));
        }
        writeFileSync(join(outputRoot, "distribution.json"), JSON.stringify(distribution, null, 2) + "\n", "utf8");
    } catch (error) {
        rmSync(outputRoot, { recursive: true, force: true });
        if (error instanceof DistributionError) throw error;
        throw new DistributionError("DistributionWriteFailed", `cannot build helper distribution: ${(error as Error).message}`);
    }
    return {
        distributionRoot: outputRoot,
        bundleDigest: distribution.bundleDigest,
        files: files.length,
        entry: distribution.entry,
        helperVersion,
        platform,
        nodeVersion,
        signaturePresent: false,
    };
}

/**
 * Installs a built distribution into a new absolute target root and writes
 * the helper startup manifest with absolute paths and the operator-supplied
 * tool allowlist. The install is staged beside the target and renamed into
 * place; an existing target is never overwritten.
 */
export function installHelperDistribution(options: InstallDistributionOptions): InstallReceipt {
    const distributionRoot = realpathSync(options.distributionRoot);
    const distribution = readDistribution(distributionRoot);
    const targetRoot = resolve(options.targetRoot);
    if (basename(targetRoot) === "" || dirname(targetRoot) === targetRoot) invalid("target root must not be a filesystem root");
    if (isSameOrNested(targetRoot, distributionRoot)) {
        invalid("target root must be outside the distribution root");
    }
    if (existsSync(targetRoot)) {
        throw new DistributionError("DistributionTargetBusy", `target root already exists: ${targetRoot}`);
    }
    if (typeof options.abi !== "string" || options.abi.trim() === "") invalid("abi is required");
    const parent = dirname(targetRoot);
    if (!existsSync(parent) || !statSync(parent).isDirectory()) invalid("target parent directory must exist");
    const parentReal = realpathSync(parent);
    const finalTarget = join(parentReal, basename(targetRoot));
    if (existsSync(finalTarget)) {
        throw new DistributionError("DistributionTargetBusy", `target root already exists: ${finalTarget}`);
    }
    const bundleRoot = join(distributionRoot, BUNDLE_ROOT_NAME);
    let signatureVerified = false;
    if (options.publicKeyPath !== undefined || options.requireSignature === true) {
        if (options.publicKeyPath === undefined) {
            throw new DistributionError("DistributionSignatureRequired", "publicKeyPath is required to verify the distribution signature");
        }
        verifyDistributionSignature(distribution, options.publicKeyPath);
        signatureVerified = true;
    }
    for (const file of distribution.files) assertBundleFile(bundleRoot, file);
    const tools = validateTools(options.tools);
    let staging: string;
    try {
        staging = mkdtempSync(join(parentReal, ".e19-helper-"));
    } catch (error) {
        throw new DistributionError("DistributionWriteFailed", `cannot create staging root: ${(error as Error).message}`);
    }
    try {
        for (const file of distribution.files) {
            const target = bundlePath(staging, file.path);
            mkdirSync(dirname(target), { recursive: true });
            writeFileSync(target, readFileSync(bundlePath(bundleRoot, file.path)));
            assertBundleFile(staging, file);
        }
        const entryPath = bundlePath(finalTarget, distribution.entry);
        const entryFile = distribution.files.find((file) => file.path === distribution.entry);
        if (!entryFile) invalid("distribution entry is missing");
        const manifest = {
            schemaVersion: 1,
            helper: {
                version: distribution.helperVersion,
                platform: distribution.platform,
                abi: options.abi,
                installRoot: finalTarget,
                entry: entryPath,
                sha256: entryFile.sha256,
            },
            tools,
        };
        const manifestPath = join(staging, "executor-manifest.json");
        const manifestBytes = JSON.stringify(manifest, null, 2) + "\n";
        writeFileSync(manifestPath, manifestBytes, "utf8");
        renameSync(staging, finalTarget);
        return {
            targetRoot: finalTarget,
            entry: entryPath,
            manifestPath: join(finalTarget, "executor-manifest.json"),
            manifestSha256: sha256(manifestBytes),
            files: distribution.files.length,
            tools: tools.length,
            signaturePresent: distribution.signature !== null,
            signatureVerified,
        };
    } catch (error) {
        rmSync(staging, { recursive: true, force: true });
        if (error instanceof DistributionError) throw error;
        throw new DistributionError("DistributionWriteFailed", `cannot install helper distribution: ${(error as Error).message}`);
    }
}
