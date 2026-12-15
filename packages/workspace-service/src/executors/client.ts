import { spawn, type ChildProcess } from "node:child_process";
import { createHash } from "node:crypto";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { isAbsolute } from "node:path";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { createInterface } from "node:readline";
import { setTimeout as delay } from "node:timers/promises";
import type {
    ArtifactContent,
    CancelRequestParams,
    InspectFacts,
    ReadArtifactParams,
    RunRecordView,
} from "../../../linux-executor/src/index.ts";
import type { PrepareParams } from "../../../linux-executor/src/index.ts";
import { canonicalize, ContractError, validateContract, type ExecutorDispatchRequest, type OperationReceipt } from "../../../contracts/src/index.ts";
import type { BoundRootControl } from "../lifecycle/root-drain.ts";
import { requireOperationRead, type OperationContext } from "../operations/authorization.ts";
import { OperationDispatcher, type DispatcherOptions } from "../operations/dispatcher.ts";
import type { AuthorizationBinding, OperationIntent } from "../operations/types.ts";
import type { WorkspaceStore } from "../store.ts";
import type { ExecutorDispatchResult } from "../../../contracts/src/system-integration.ts";

export interface HostRunAdmission {
    store: WorkspaceStore;
    context: OperationContext;
    authorizationBinding: AuthorizationBinding;
    policy: Pick<DispatcherOptions, "checkCurrent" | "fence" | "reserved">;
    currentFencingToken: (claimId: string) => string;
    beforeDispatch?: () => void;
    verifyTerminal?: (result: Readonly<ExecutorDispatchResult>) => Promise<boolean>;
}

/** Project the trusted task and its submission identically, without persisting argv or authority tokens. */
export function hostRunIntent(request: ExecutorDispatchRequest): OperationIntent {
    const { binding } = request;
    return {
        name: "executor.dispatch", parameters: { remoteRunId: binding.remoteRunId },
        resourceKeys: ["executor:" + binding.processClaimId], contentDigest: binding.inputManifestRef.digest,
        definitionDigest: binding.executorProfileRef.digest,
        configurationDigest: createHash("sha256").update(canonicalize(request)).digest("hex"), preconditions: {},
    };
}

/** Only the journal's admitted effect may submit a command. Existing operations return their durable receipt. */
export async function dispatchHostRun(control: BoundRootControl, input: ExecutorDispatchRequest,
    admission: HostRunAdmission): Promise<OperationReceipt> {
    const request = structuredClone(validateContract("ExecutorDispatchRequest", input));
    const { store, context, currentFencingToken, authorizationBinding } = admission;
    const { processClaimId, authorityBinding, parentOperationId: operationId, remoteRunId } = request.binding;
    const state = store.read();
    requireOperationRead(state, context);
    if (context.binding.rootId !== control.owner.rootId || context.binding.restoreGeneration !== control.owner.restoreGeneration ||
        authorityBinding.rootId !== control.owner.rootId || authorityBinding.restoreGeneration !== control.owner.restoreGeneration)
        throw new ContractError("OwnerIdentityMismatch");
    // The store has a single writer. No asynchronous boundary precedes submit's synchronous prepare.
    if (state.operations.some(({ request: existing }) => {
        const params = existing.intent.parameters;
        return existing.operationId !== operationId && existing.intent.name === "executor.dispatch" &&
            params !== null && typeof params === "object" && !Array.isArray(params) && params.remoteRunId === remoteRunId;
    })) throw new ContractError("OperationConflict");
    const assertLive = () => {
        if (currentFencingToken(processClaimId) !== authorityBinding.fencingToken) throw new ContractError("OperationConflict");
    };
    const dispatcher = new OperationDispatcher(store, {
        ...admission.policy,
        async effect() {
            if (!control.dispatchExecutor) throw new ContractError("HostAuthorityUnavailable");
            admission.beforeDispatch?.();
            assertLive();
            const result = Object.freeze({ ...await control.dispatchExecutor(request) });
            assertLive();
            if (result.timedOut || result.status === "running") return { operationId, state: "interrupted" };
            if (admission.verifyTerminal) {
                if (!await admission.verifyTerminal(result)) return { operationId, state: "interrupted" };
                assertLive();
            }
            return { operationId, state: result.status, result: { ...result } };
        },
    });
    return dispatcher.submit(context, { operationId, authorizationBinding, intent: hostRunIntent(request) });
}

export class ExecutorClientError extends Error {
    readonly code: string;

    constructor(code: string, message: string) {
        super(message);
        this.name = "ExecutorClientError";
        this.code = code;
    }
}

/** Line-oriented request/response channel to the helper's stdio protocol. */
export interface ExecutorTransport {
    request(line: string): Promise<string>;
    close(): Promise<void>;
}

/** Frozen by the caller from an admitted task and its authenticated completion receipt. */
export interface FirmwareExpectation extends ReadArtifactParams {
    tenantId: string;
    taskId: string;
    executorId: string;
    projectId: string;
    target: string;
    inputSha256: string;
    toolchainSha256: string;
    manifestSha256: string;
}

interface ErrorBody {
    code?: unknown;
    message?: unknown;
}

/**
 * Sequential client for the linux-executor stdio protocol. Requests are
 * serialized (the helper serves one line at a time); helper error codes are
 * propagated as ExecutorClientError with the original code preserved.
 */
export class ExecutorClient {
    private sequence = 0;
    private tail: Promise<unknown> = Promise.resolve();

    private readonly transport: ExecutorTransport;

    constructor(transport: ExecutorTransport) {
        this.transport = transport;
    }

    private call<Result>(method: string, params: unknown): Promise<Result> {
        const run = async (): Promise<Result> => {
            const id = String(++this.sequence);
            const line = await this.transport.request(JSON.stringify({ id, method, params }));
            let parsed: unknown;
            try {
                parsed = JSON.parse(line) as unknown;
            } catch {
                throw new ExecutorClientError("ProtocolMismatch", "executor response is not valid JSON");
            }
            const response = parsed as { id?: unknown; ok?: unknown; result?: unknown; error?: ErrorBody };
            if (response.id !== id) {
                throw new ExecutorClientError("ProtocolMismatch", `executor response id ${String(response.id)} != ${id}`);
            }
            if (response.ok !== true) {
                const code = typeof response.error?.code === "string" ? response.error.code : "ExecutorError";
                const message = typeof response.error?.message === "string"
                    ? response.error.message
                    : "executor request failed";
                throw new ExecutorClientError(code, message);
            }
            return response.result as Result;
        };
        const result = this.tail.then(run, run);
        this.tail = result.then(
            () => undefined,
            () => undefined,
        );
        return result;
    }

    inspect(remoteRoot: string): Promise<InspectFacts> {
        return this.call<InspectFacts>("inspect", { remoteRoot });
    }

    prepare(params: PrepareParams & { remoteRoot: string }): Promise<RunRecordView> {
        return this.call<RunRecordView>("prepare", params);
    }

    run(remoteRoot: string, remoteRunId: string): Promise<RunRecordView> {
        return this.call<RunRecordView>("run", { remoteRoot, remoteRunId });
    }

    status(remoteRoot: string, remoteRunId: string): Promise<RunRecordView> {
        return this.call<RunRecordView>("status", { remoteRoot, remoteRunId });
    }

    cancel(params: CancelRequestParams): Promise<RunRecordView> {
        return this.call<RunRecordView>("cancel", params);
    }

    async readArtifact(params: ReadArtifactParams): Promise<ArtifactContent> {
        const request = { ...params };
        const artifact = await this.call<ArtifactContent>("readArtifact", request);
        // Mirror the helper limit without importing the Linux runtime into the client.
        if (!artifact || artifact.path !== request.path || !Number.isSafeInteger(artifact.size)
            || artifact.size < 0 || artifact.size > 8 * 1024 * 1024
            || typeof artifact.contentBase64 !== "string"
            || artifact.contentBase64.length !== 4 * Math.ceil(artifact.size / 3)) {
            throw new ExecutorClientError("ProtocolMismatch", "invalid artifact metadata");
        }
        const bytes = Buffer.from(artifact.contentBase64, "base64");
        if (bytes.length !== artifact.size || bytes.toString("base64") !== artifact.contentBase64
            || createHash("sha256").update(bytes).digest("hex") !== artifact.sha256) {
            throw new ExecutorClientError("ProtocolMismatch", "artifact integrity check failed");
        }
        return artifact;
    }

    /** Never derive the expected manifest hash from the download channel. */
    async readFirmware(expected: Readonly<FirmwareExpectation>): Promise<ArtifactContent> {
        const frozen = { ...expected };
        const { remoteRoot, remoteRunId, path, manifestSha256 } = frozen;
        const keys = ["tenantId", "taskId", "executorId", "projectId", "target", "remoteRunId",
            "inputSha256", "toolchainSha256", "path"] as const;
        const digest = (s: unknown) => typeof s === "string" && /^[a-f0-9]{64}$/u.test(s);
        if (!digest(manifestSha256) || !digest(frozen.inputSha256) || !digest(frozen.toolchainSha256)
            || keys.some(k => typeof frozen[k] !== "string" || !frozen[k].trim())
            || !remoteRoot || path === "firmware-manifest.json" || /[\\:\x00-\x1f]/u.test(path)
            || path.split("/").some(segment => !segment || segment === "." || segment === "..")) {
            throw new ExecutorClientError("InvalidRequest", "invalid firmware expectation");
        }
        const manifest = await this.readArtifact({ remoteRoot, remoteRunId, path: "firmware-manifest.json" });
        if (manifest.sha256 !== manifestSha256 || manifest.size > 64 * 1024) {
            throw new ExecutorClientError("ProtocolMismatch", "untrusted firmware manifest");
        }
        let entry;
        try {
            entry = JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(Buffer.from(manifest.contentBase64, "base64")));
        } catch {
            throw new ExecutorClientError("ProtocolMismatch", "invalid firmware manifest");
        }
        if (entry?.schemaVersion !== 1 || entry.status !== "completed" || keys.some(k => entry[k] !== frozen[k])
            || !digest(entry.sha256) || !Number.isSafeInteger(entry.size) || entry.size < 1 || entry.size > 16 * 1024 * 1024) {
            throw new ExecutorClientError("ProtocolMismatch", "firmware build binding mismatch");
        }
        // Large merged images are published as fixed-size siblings of the logical output.
        // Never follow paths supplied by individual parts or raise the generic RPC size limit.
        const partSize = 4 * 1024 * 1024;
        if (entry.size > 8 * 1024 * 1024) {
            if (!Array.isArray(entry.parts) || entry.parts.length !== Math.ceil(entry.size / partSize)
                || !entry.parts.every(digest)) {
                throw new ExecutorClientError("ProtocolMismatch", "invalid firmware parts");
            }
            const bytes = Buffer.alloc(entry.size);
            for (const [index, hash] of entry.parts.entries()) {
                const offset = index * partSize;
                const part = await this.readArtifact({ remoteRoot, remoteRunId, path: path + ".part" + index });
                if (part.sha256 !== hash || part.size !== Math.min(partSize, bytes.length - offset)) {
                    throw new ExecutorClientError("ProtocolMismatch", "firmware part mismatch");
                }
                Buffer.from(part.contentBase64, "base64").copy(bytes, offset);
            }
            if (createHash("sha256").update(bytes).digest("hex") !== entry.sha256) {
                throw new ExecutorClientError("ProtocolMismatch", "merged firmware digest mismatch");
            }
            return { path, size: bytes.length, sha256: entry.sha256, contentBase64: bytes.toString("base64") };
        }
        const payload = await this.readArtifact({ remoteRoot, remoteRunId, path });
        if (payload.sha256 !== entry.sha256 || payload.size !== entry.size) {
            throw new ExecutorClientError("ProtocolMismatch", "firmware content mismatch");
        }
        return payload;
    }

    close(): Promise<void> {
        return this.transport.close();
    }
}

export interface SshExecutorOptions {
    /** SSH destination as understood by the local ssh client (alias or user@host). No secret material lives in code. */
    destination: string;
    /** Absolute Node binary path on the remote host (pinned install, not a bare PATH lookup). */
    nodeCommand: string;
    /** Absolute path of the helper's src/main.ts on the remote host. */
    helperMainPath: string;
    /** Absolute path of the installed executor-manifest.json on the remote host. */
    manifestPath: string;
    nodeSha256: string;
    helperSha256: string;
    manifestSha256: string;
    sshHostKeyDigest: string;
    sshHostPublicKey: string;
    port?: number;
    identityFile?: string;
}

export interface LocalExecutorOptions {
    /** Absolute Node binary path; the product uses the pinned runtime. */
    nodeCommand: string;
    /** Absolute path of the helper's src/main.ts. */
    helperMainPath: string;
    /** Absolute path of the installed executor-manifest.json. */
    manifestPath: string;
    /** Extra environment overrides; the manifest variable always wins. */
    env?: NodeJS.ProcessEnv;
}

const REMOTE_SAFE_TOKEN = /^[A-Za-z0-9_./@%+=:,-]+$/u;
const DEFAULT_CLOSE_TIMEOUT_MS = 2000;
const KILL_GRACE_MS = 1000;

function waitForExit(child: ChildProcess, timeoutMs: number): Promise<boolean> {
    if (child.exitCode !== null) return Promise.resolve(true);
    return Promise.race([
        new Promise<boolean>((resolve) => child.once("exit", () => resolve(true))),
        delay(timeoutMs, undefined, { ref: false }).then(() => false),
    ]);
}

function requireRemotePath(name: string, value: string): string {
    if (!value.startsWith("/") || value.includes("\0") || !REMOTE_SAFE_TOKEN.test(value)) {
        throw new ExecutorClientError(
            "InvalidContract",
            `${name} must be an absolute remote path with safe characters`,
        );
    }
    return value;
}

function requireDestination(value: string): string {
    if (value === "" || value.startsWith("-") || /[\s\0]/u.test(value)) {
        throw new ExecutorClientError("InvalidContract", "ssh destination is invalid");
    }
    return value;
}

function requireLocalPath(name: string, value: string): string {
    if (value === "" || value.includes("\0") || !isAbsolute(value)) {
        throw new ExecutorClientError("InvalidContract", `${name} must be an absolute local path`);
    }
    return value;
}

function parseHostKeyPin(options: Pick<SshExecutorOptions, "sshHostKeyDigest" | "sshHostPublicKey">): { alias: string; line: string } {
    const parts = options.sshHostPublicKey.trim().split(/\s+/u);
    const algorithm = parts[0];
    const encoded = parts[1];
    const extra = parts.slice(2);
    if (!algorithm || !encoded || extra.length !== 0 || !/^[A-Za-z0-9][A-Za-z0-9@._+-]*$/u.test(algorithm)) {
        throw new ExecutorClientError("InvalidContract", "SSH host public key is invalid");
    }
    const blob = Buffer.from(encoded, "base64");
    if (blob.length < 4 || blob.length > 16 * 1024
        || blob.toString("base64").replace(/=+$/u, "") !== encoded.replace(/=+$/u, "")) {
        throw new ExecutorClientError("InvalidContract", "SSH host public key is invalid");
    }
    const algorithmLength = blob.readUInt32BE(0);
    if (algorithmLength === 0 || algorithmLength > blob.length - 4
        || blob.subarray(4, 4 + algorithmLength).toString("ascii") !== algorithm) {
        throw new ExecutorClientError("InvalidContract", "SSH host public key is invalid");
    }
    if (algorithm === "ssh-ed25519" && (blob.length - 4 - algorithmLength !== 36
        || blob.readUInt32BE(4 + algorithmLength) !== 32)) {
        throw new ExecutorClientError("InvalidContract", "SSH host public key is invalid");
    }
    const digest = `SHA256:${createHash("sha256").update(blob).digest("base64").replace(/=+$/u, "")}`;
    if (digest !== options.sshHostKeyDigest) {
        throw new ExecutorClientError("ExecutorIdentityMismatch", "SSH host key pin digest mismatch");
    }
    const alias = `chipdeck-${createHash("sha256").update(blob).digest("hex")}`;
    return { alias, line: `${alias} ${algorithm} ${encoded}` };
}

/**
 * Builds the SSH argv. The remote command is `env VAR=... node helper` with
 * every token validated: OpenSSH executes the remote command through the
 * user's shell, so spaces or metacharacters are rejected rather than quoted.
 */
export function buildSshArgs(options: SshExecutorOptions): string[] {
    return buildPinnedSshArgs(options, "none");
}

function buildPinnedSshArgs(options: SshExecutorOptions, knownHostsFile: string): string[] {
    const destination = requireDestination(options.destination);
    const nodeCommand = requireRemotePath("nodeCommand", options.nodeCommand);
    const helperMainPath = requireRemotePath("helperMainPath", options.helperMainPath);
    const manifestPath = requireRemotePath("manifestPath", options.manifestPath);
    if (options.port !== undefined && (!Number.isInteger(options.port) || options.port < 1 || options.port > 65535)) {
        throw new ExecutorClientError("InvalidContract", "ssh port must be an integer in 1..65535");
    }
    if (options.identityFile !== undefined && (options.identityFile === "" || options.identityFile.includes("\0"))) {
        throw new ExecutorClientError("InvalidContract", "ssh identity file is invalid");
    }
    const pin = parseHostKeyPin(options);
    return [
        "-o", "BatchMode=yes",
        "-o", "StrictHostKeyChecking=yes",
        "-o", "GlobalKnownHostsFile=none",
        "-o", `UserKnownHostsFile=${knownHostsFile}`,
        "-o", "KnownHostsCommand=none",
        "-o", "VerifyHostKeyDNS=no",
        "-o", "UpdateHostKeys=no",
        "-o", `HostKeyAlias=${pin.alias}`,
        ...(options.port !== undefined ? ["-p", String(options.port)] : []),
        ...(options.identityFile !== undefined ? ["-i", options.identityFile] : []),
        destination,
        "env",
        `EMBIT_EXECUTOR_MANIFEST=${manifestPath}`,
        nodeCommand,
        helperMainPath,
    ];
}

/** SSH argv for the one-shot installation digest preflight (same validated
 * destination/options as the helper session, remote sha256sum command). */
export function buildSshPreflightArgs(options: SshExecutorOptions): string[] {
    return buildPinnedSshPreflightArgs(options, "none");
}

function buildPinnedSshPreflightArgs(options: SshExecutorOptions, knownHostsFile: string): string[] {
    const args = buildPinnedSshArgs(options, knownHostsFile);
    args.splice(args.length - 4, 4,
        "sha256sum", "--", options.nodeCommand, options.helperMainPath, options.manifestPath);
    return args;
}

/** Verifies sha256sum stdout rows against the pinned digests; any missing or
 * mismatched row fails closed as ExecutorIdentityMismatch. */
export function verifySshInstallPins(stdout: string, options: SshExecutorOptions): void {
    const rows = new Map<string, string>();
    for (const line of stdout.split(/\r?\n/u)) {
        const match = /^([0-9a-f]{64})  (.+)$/u.exec(line);
        if (!match) continue;
        if (rows.has(match[2]!)) {
            throw new ExecutorClientError("ExecutorIdentityMismatch", "SSH installation digest mismatch");
        }
        rows.set(match[2]!, match[1]!);
    }
    if (rows.get(options.nodeCommand) !== options.nodeSha256
        || rows.get(options.helperMainPath) !== options.helperSha256
        || rows.get(options.manifestPath) !== options.manifestSha256) {
        throw new ExecutorClientError("ExecutorIdentityMismatch", "SSH installation digest mismatch");
    }
}

/**
 * Shared line protocol over a duplex child process. The helper serves one
 * request at a time; a child failure rejects every pending and future call
 * instead of silently reconnecting.
 */
abstract class ProcessExecutorTransport implements ExecutorTransport {
    private child: ChildProcess | undefined;
    private failure: ExecutorClientError | undefined;
    private closePromise: Promise<void> | undefined;
    private readonly closeTimeoutMs: number;
    private readonly bufferedLines: string[] = [];
    private readonly waiters: Array<{
        resolve: (line: string) => void;
        reject: (error: Error) => void;
    }> = [];
    private readonly label: string;

    protected constructor(label: string, closeTimeoutMs = DEFAULT_CLOSE_TIMEOUT_MS) {
        if (!Number.isFinite(closeTimeoutMs) || closeTimeoutMs <= 0) {
            throw new ExecutorClientError("InvalidContract", "close timeout must be positive");
        }
        this.label = label;
        this.closeTimeoutMs = closeTimeoutMs;
    }

    protected abstract spawnChild(): ChildProcess;

    protected async prepareRequest(): Promise<void> {}

    private ensureChild(): ChildProcess {
        if (this.child) return this.child;
        const child = this.spawnChild();
        this.child = child;
        if (!child.stdout || !child.stdin) {
            throw new ExecutorClientError("TransportError", `${this.label} pipes unavailable`);
        }
        child.stdin.on("error", () => {});
        createInterface({ input: child.stdout }).on("line", (line) => {
            const waiter = this.waiters.shift();
            if (waiter) waiter.resolve(line);
            else this.bufferedLines.push(line);
        });
        const fail = (message: string) => {
            this.failure = new ExecutorClientError("TransportError", message);
            for (const waiter of this.waiters.splice(0)) waiter.reject(this.failure);
            this.bufferedLines.length = 0;
        };
        child.once("error", (error) => fail(error.message));
        child.once("exit", (code) => {
            if (!this.failure) fail(code === 0 ? `${this.label} closed unexpectedly` : `${this.label} exited with code ${code}`);
        });
        return child;
    }

    async request(line: string): Promise<string> {
        if (this.failure) throw this.failure;
        await this.prepareRequest();
        if (this.failure) throw this.failure;
        const child = this.ensureChild();
        const buffered = this.bufferedLines.shift();
        const response = buffered !== undefined
            ? Promise.resolve(buffered)
            : new Promise<string>((resolve, reject) => this.waiters.push({ resolve, reject }));
        child.stdin!.write(line + "\n");
        return response;
    }

    async close(): Promise<void> {
        if (this.closePromise) return this.closePromise;
        const child = this.child;
        if (!child || child.exitCode !== null) return;
        this.closePromise = this.closeChild(child);
        return this.closePromise;
    }

    private async closeChild(child: ChildProcess): Promise<void> {
        child.stdin?.end();
        if (await waitForExit(child, this.closeTimeoutMs)) return;
        try {
            child.kill("SIGKILL");
        } catch {
            return;
        }
        await waitForExit(child, KILL_GRACE_MS);
    }
}

/**
 * Runs the helper over SSH. Credential resolution to these connection
 * options belongs to the Host bridge / S02 layer.
 */
export class SshExecutorTransport extends ProcessExecutorTransport {
    private readonly options: SshExecutorOptions;
    private preflightPromise: Promise<void> | undefined;
    private readonly knownHostsDirectory: string;
    private readonly knownHostsFile: string;
    private cleaned = false;
    private readonly exitCleanup: () => void;

    constructor(options: SshExecutorOptions, closeTimeoutMs?: number) {
        super("ssh", closeTimeoutMs);
        const pin = parseHostKeyPin(options);
        this.knownHostsDirectory = mkdtempSync(join(tmpdir(), "chipdeck-known-hosts-"));
        this.exitCleanup = () => this.cleanupKnownHosts();
        this.knownHostsFile = join(this.knownHostsDirectory, "known_hosts");
        try {
            writeFileSync(this.knownHostsFile, `${pin.line}\n`, { encoding: "utf8", mode: 0o600, flag: "wx" });
        } catch (error) {
            rmSync(this.knownHostsDirectory, { recursive: true, force: true });
            throw error;
        }
        this.options = { ...options };
        process.once("exit", this.exitCleanup);
    }

    protected async prepareRequest(): Promise<void> {
        if (this.cleaned) throw new ExecutorClientError("TransportError", "SSH transport is closed");
        this.preflightPromise ??= this.preflight();
        await this.preflightPromise;
        if (this.cleaned) throw new ExecutorClientError("TransportError", "SSH transport is closed");
    }

    private async preflight(): Promise<void> {
        let outcome: { code: number; stdout: string };
        try {
            outcome = await this.runPreflightCommand(buildPinnedSshPreflightArgs(this.options, this.knownHostsFile));
        } catch {
            throw new ExecutorClientError("ExecutorIdentityMismatch", "SSH installation preflight failed");
        }
        if (outcome.code !== 0) {
            throw new ExecutorClientError("ExecutorIdentityMismatch", "SSH installation preflight failed");
        }
        verifySshInstallPins(outcome.stdout, this.options);
    }

    /** One-shot bounded remote command used by the preflight (test seam). */
    protected runPreflightCommand(args: string[]): Promise<{ code: number; stdout: string }> {
        // Executor form: Promise.withResolvers is outside this repo's configured lib target.
        return new Promise((resolve, reject) => {
            const child = spawn("ssh", args, { shell: false, stdio: ["ignore", "pipe", "inherit"] });
            const output: Buffer[] = [];
            let size = 0;
            const timer = setTimeout(() => child.kill("SIGKILL"), 30_000);
            child.stdout!.on("data", (chunk: Buffer) => {
                size += chunk.length;
                if (size > 64 * 1024) { child.kill("SIGKILL"); return; }
                output.push(chunk);
            });
            child.once("error", (error) => {
                clearTimeout(timer);
                reject(error);
            });
            child.once("close", (exitCode) => {
                clearTimeout(timer);
                if (size > 64 * 1024) resolve({ code: -1, stdout: "" });
                else resolve({ code: exitCode ?? -1, stdout: Buffer.concat(output).toString("utf8") });
            });
        });
    }

    protected spawnChild(): ChildProcess {
        return spawn("ssh", buildPinnedSshArgs(this.options, this.knownHostsFile), {
            shell: false,
            stdio: ["pipe", "pipe", "inherit"],
        });
    }

    async close(): Promise<void> {
        try {
            await this.preflightPromise?.catch(() => {});
            await super.close();
        } finally {
            this.cleanupKnownHosts();
        }
    }

    private cleanupKnownHosts(): void {
        if (this.cleaned) return;
        this.cleaned = true;
        process.removeListener("exit", this.exitCleanup);
        rmSync(this.knownHostsDirectory, { recursive: true, force: true });
    }
}

/**
 * Runs the helper as a local child process (Linux host or WSL2 branch). The
 * caller supplies the pinned Node binary and the installed absolute manifest.
 */
export class LocalExecutorTransport extends ProcessExecutorTransport {
    private readonly options: LocalExecutorOptions;

    constructor(options: LocalExecutorOptions, closeTimeoutMs?: number) {
        super("local executor", closeTimeoutMs);
        requireLocalPath("nodeCommand", options.nodeCommand);
        requireLocalPath("helperMainPath", options.helperMainPath);
        requireLocalPath("manifestPath", options.manifestPath);
        this.options = options;
    }

    protected spawnChild(): ChildProcess {
        return spawn(this.options.nodeCommand, [this.options.helperMainPath], {
            shell: false,
            stdio: ["pipe", "pipe", "inherit"],
            windowsHide: true,
            env: {
                ...process.env,
                ...this.options.env,
                EMBIT_EXECUTOR_MANIFEST: this.options.manifestPath,
            },
        });
    }
}
