import { createHash, randomUUID } from "node:crypto";
import { isAbsolute } from "node:path";
import { ContractError } from "../../../contracts/src/index.ts";
import {
    buildSshArgs,
    ExecutorClient,
    ExecutorClientError,
    type ExecutorTransport,
    type LocalExecutorOptions,
    type SshExecutorOptions,
} from "./client.ts";

export type ExecutorConnectionSpec =
    | ({ kind: "ssh" } & SshExecutorOptions)
    | ({ kind: "local" } & LocalExecutorOptions);

export interface ExecutorControlDeps {
    /** Resolves a validated connection to a transport. The Host remains the credential owner. */
    createTransport(connection: ExecutorConnectionSpec): ExecutorTransport;
}

export type ExecutorSessionMethod = "inspect" | "prepare" | "run" | "status" | "cancel" | "readArtifact" | "readArtifactChunk";

export interface ExecutorControlHostOptions {
    /** Maximum concurrently open helper sessions. */
    maxSessions?: number;
    /** Test seam; production uses crypto.randomUUID. */
    createSessionId?: () => string;
}

interface ExecutorSession {
    kind: ExecutorConnectionSpec["kind"];
    transport: ExecutorTransport;
    client: ExecutorClient;
    readingChunk?: boolean;
    artifact?: ReturnType<typeof parseReadArtifact> & { bytes: Buffer; sha256: string; nextOffset: number };
}

function invalid(message: string): never {
    throw new ContractError("InvalidContract", message);
}

function record(value: unknown, label: string): Record<string, unknown> {
    if (value === null || typeof value !== "object" || Array.isArray(value)) invalid(`${label} must be an object`);
    return value as Record<string, unknown>;
}

function text(source: Record<string, unknown>, key: string, label: string): string {
    const value = source[key];
    if (typeof value !== "string" || value === "" || value.includes("\0")) {
        invalid(`${label}.${key} must be a non-empty string`);
    }
    return value;
}

function optionalText(source: Record<string, unknown>, key: string, label: string): string | undefined {
    const value = source[key];
    if (value === undefined || value === null) return undefined;
    if (typeof value !== "string" || value === "" || value.includes("\0")) {
        invalid(`${label}.${key} must be a non-empty string`);
    }
    return value;
}

function onlyKeys(source: Record<string, unknown>, allowed: readonly string[], label: string): void {
    for (const key of Object.keys(source)) {
        if (!allowed.includes(key)) invalid(`${label}.${key} is not supported`);
    }
}

function absoluteLocalPath(value: string, label: string): string {
    if (!isAbsolute(value)) invalid(`${label} must be an absolute local path`);
    return value;
}

function parseConnection(value: unknown): ExecutorConnectionSpec {
    const connection = record(value, "connection");
    const kind = text(connection, "kind", "connection");
    if (kind === "ssh") {
        onlyKeys(connection, ["kind", "destination", "nodeCommand", "helperMainPath", "manifestPath", "port", "identityFile", "nodeSha256", "helperSha256", "manifestSha256", "sshHostKeyDigest", "sshHostPublicKey"], "connection");
        const port = connection.port;
        if (port !== undefined && port !== null
            && (typeof port !== "number" || !Number.isInteger(port) || port < 1 || port > 65535)) {
            invalid("connection.port must be an integer in 1..65535");
        }
        const identityFile = optionalText(connection, "identityFile", "connection");
        const nodeSha256 = text(connection, "nodeSha256", "connection");
        const helperSha256 = text(connection, "helperSha256", "connection");
        const manifestSha256 = text(connection, "manifestSha256", "connection");
        const sshHostKeyDigest = text(connection, "sshHostKeyDigest", "connection");
        const sshHostPublicKey = text(connection, "sshHostPublicKey", "connection");
        for (const digest of [nodeSha256, helperSha256, manifestSha256]) {
            if (!/^[0-9a-f]{64}$/u.test(digest)) invalid("connection digests must be 64 lowercase hex characters");
        }
        const spec: { kind: "ssh" } & SshExecutorOptions = {
            kind: "ssh",
            destination: text(connection, "destination", "connection"),
            nodeCommand: text(connection, "nodeCommand", "connection"),
            helperMainPath: text(connection, "helperMainPath", "connection"),
            manifestPath: text(connection, "manifestPath", "connection"),
            nodeSha256,
            helperSha256,
            manifestSha256,
            sshHostKeyDigest,
            sshHostPublicKey,
            ...(typeof port === "number" ? { port } : {}),
            ...(identityFile !== undefined ? { identityFile } : {}),
        };
        try {
            buildSshArgs(spec);
        } catch (error) {
            if (error instanceof ExecutorClientError && error.code === "InvalidContract") invalid(error.message);
            throw error;
        }
        return spec;
    }
    if (kind === "local") {
        onlyKeys(connection, ["kind", "nodeCommand", "helperMainPath", "manifestPath"], "connection");
        const nodeCommand = text(connection, "nodeCommand", "connection");
        return {
            kind: "local",
            nodeCommand: nodeCommand.includes("/") || nodeCommand.includes("\\")
                ? absoluteLocalPath(nodeCommand, "connection.nodeCommand")
                : nodeCommand,
            helperMainPath: absoluteLocalPath(text(connection, "helperMainPath", "connection"), "connection.helperMainPath"),
            manifestPath: absoluteLocalPath(text(connection, "manifestPath", "connection"), "connection.manifestPath"),
        };
    }
    invalid(`connection.kind is not supported: ${kind}`);
}

function requireRemoteRoot(kind: ExecutorConnectionSpec["kind"], value: unknown): string {
    if (typeof value !== "string" || value === "" || value.includes("\0")) invalid("remoteRoot must be a non-empty string");
    if (kind === "ssh") {
        if (!value.startsWith("/")) invalid("remoteRoot must be an absolute remote path");
    } else {
        absoluteLocalPath(value, "remoteRoot");
    }
    return value;
}

interface ExecutorAuthority {
    rootId: string;
    restoreGeneration: string;
    authorityId: string;
    authorityEpoch: string;
    fencingToken: string;
}

function parseAuthority(value: unknown): ExecutorAuthority {
    const authority = record(value, "authority");
    onlyKeys(authority, ["rootId", "restoreGeneration", "authorityId", "authorityEpoch", "fencingToken"], "authority");
    return {
        rootId: text(authority, "rootId", "authority"),
        restoreGeneration: text(authority, "restoreGeneration", "authority"),
        authorityId: text(authority, "authorityId", "authority"),
        authorityEpoch: text(authority, "authorityEpoch", "authority"),
        fencingToken: text(authority, "fencingToken", "authority"),
    };
}

function executableFor(kind: ExecutorConnectionSpec["kind"], value: unknown): string {
    const executable = typeof value === "string" ? value : "";
    if (executable === "" || executable.includes("\0")) invalid("executable must be a non-empty string");
    if (kind === "ssh") {
        if (!executable.startsWith("/")) invalid("executable must be an absolute remote path");
    } else {
        absoluteLocalPath(executable, "executable");
    }
    return executable;
}

function parsePrepareParams(value: unknown, kind: ExecutorConnectionSpec["kind"]): {
    remoteRoot: string;
    remoteRunId: string;
    executable: string;
    args: string[];
    authority: ExecutorAuthority;
} {
    const params = record(value, "params");
    onlyKeys(params, ["remoteRoot", "remoteRunId", "executable", "args", "authority"], "params");
    const remoteRoot = requireRemoteRoot(kind, params.remoteRoot);
    const remoteRunId = text(params, "remoteRunId", "params");
    const executable = executableFor(kind, params.executable);
    const rawArgs = params.args;
    if (!Array.isArray(rawArgs) || rawArgs.some((arg) => typeof arg !== "string" || arg.includes("\0"))) {
        invalid("params.args must be an array of non-NUL strings");
    }
    return { remoteRoot, remoteRunId, executable, args: rawArgs as string[], authority: parseAuthority(params.authority) };
}

function parseRunParams(
    value: unknown,
    kind: ExecutorConnectionSpec["kind"],
    allowTimeout: boolean,
): { remoteRoot: string; remoteRunId: string; timeoutMs?: number } {
    const params = record(value, "params");
    onlyKeys(params, allowTimeout ? ["remoteRoot", "remoteRunId", "timeoutMs"] : ["remoteRoot", "remoteRunId"], "params");
    const remoteRoot = requireRemoteRoot(kind, params.remoteRoot);
    const remoteRunId = text(params, "remoteRunId", "params");
    if (!allowTimeout || params.timeoutMs === undefined) return { remoteRoot, remoteRunId };
    if (typeof params.timeoutMs !== "number" || !Number.isFinite(params.timeoutMs)) {
        invalid("params.timeoutMs must be a finite number");
    }
    return { remoteRoot, remoteRunId, timeoutMs: params.timeoutMs };
}

function parseReadArtifact(
    value: unknown,
    kind: ExecutorConnectionSpec["kind"],
): { remoteRoot: string; remoteRunId: string; path: string } {
    const params = record(value, "params");
    onlyKeys(params, ["remoteRoot", "remoteRunId", "path"], "params");
    return {
        remoteRoot: requireRemoteRoot(kind, params.remoteRoot),
        remoteRunId: text(params, "remoteRunId", "params"),
        path: text(params, "path", "params"),
    };
}

// Matches LinuxExecutorSession.ReadArtifactAsync. Only the internal workspace pipe
// needs chunking. Read and verify the helper's immutable snapshot exactly once.
const chunkSize = 384 * 1024;

async function readArtifactChunk(session: ExecutorSession, params: Record<string, unknown>) {
    if (session.readingChunk) throw new ContractError("ResourceBusy", "artifact read in progress");
    session.readingChunk = true;
    let artifact = session.artifact;
    delete session.artifact;
    try {
        const { offset, ...request } = params;
        const target = parseReadArtifact(request, session.kind);
        if (typeof offset !== "number" || !Number.isSafeInteger(offset) || offset !== (artifact?.nextOffset ?? 0)) {
            invalid("unexpected artifact offset");
        }
        if (!artifact) {
            const { contentBase64, sha256 } = await session.client.readArtifact(target);
            artifact = { ...target, bytes: Buffer.from(contentBase64, "base64"), sha256, nextOffset: 0 };
        } else if (target.remoteRoot !== artifact.remoteRoot || target.remoteRunId !== artifact.remoteRunId || target.path !== artifact.path) {
            invalid("artifact identity changed during read");
        }
        const chunk = artifact.bytes.subarray(offset, offset + chunkSize);
        artifact.nextOffset += chunk.length;
        if (artifact.nextOffset < artifact.bytes.length) session.artifact = artifact;
        return { path: target.path, remoteRunId: target.remoteRunId, offset, size: artifact.bytes.length,
            sha256: artifact.sha256, contentBase64: chunk.toString("base64"),
            chunkSha256: createHash("sha256").update(chunk).digest("hex") };
    } finally {
        delete session.readingChunk;
    }
}

async function invokeSessionMethod(
    client: ExecutorClient,
    kind: ExecutorConnectionSpec["kind"],
    method: ExecutorSessionMethod,
    params: Record<string, unknown>,
): Promise<unknown> {
    if (method === "inspect") {
        onlyKeys(params, ["remoteRoot"], "params");
        return client.inspect(requireRemoteRoot(kind, params.remoteRoot));
    }
    if (method === "prepare") {
        return client.prepare(parsePrepareParams(params, kind));
    }
    if (method === "run" || method === "status") {
        const target = parseRunParams(params, kind, false);
        return method === "run"
            ? client.run(target.remoteRoot, target.remoteRunId)
            : client.status(target.remoteRoot, target.remoteRunId);
    }
    if (method === "cancel") {
        const target = parseRunParams(params, kind, true);
        return client.cancel(target);
    }
    if (method === "readArtifact") {
        return client.readArtifact(parseReadArtifact(params, kind));
    }
    invalid(`method is not supported: ${method}`);
}

/**
 * Internal Host→workspace executor control. One-shot inspect/prepare remain
 * available; the session API keeps one helper process alive across
 * prepare/run/status/cancel/readArtifact so child exit handlers can persist
 * terminal state. The Host resolves S02 credentials to connection options;
 * the workspace never persists or logs them.
 */
export async function handleExecutorControl(
    request: Record<string, unknown>,
    deps: ExecutorControlDeps,
): Promise<unknown> {
    const name = request.name;
    if (name === "executor.inspect") {
        onlyKeys(request, ["name", "connection", "remoteRoot"], "request");
        const connection = parseConnection(request.connection);
        const remoteRoot = requireRemoteRoot(connection.kind, request.remoteRoot);
        const transport = deps.createTransport(connection);
        const client = new ExecutorClient(transport);
        try {
            return await client.inspect(remoteRoot);
        } finally {
            await client.close();
        }
    }
    if (name === "executor.prepare") {
        onlyKeys(request, ["name", "connection", "remoteRoot", "remoteRunId", "executable", "args", "authority"], "request");
        const connection = parseConnection(request.connection);
        const params = parsePrepareParams({
            remoteRoot: request.remoteRoot,
            remoteRunId: request.remoteRunId,
            executable: request.executable,
            args: request.args,
            authority: request.authority,
        }, connection.kind);
        const transport = deps.createTransport(connection);
        const client = new ExecutorClient(transport);
        try {
            return await client.prepare(params);
        } finally {
            await client.close();
        }
    }
    invalid("unsupported executor control request");
}

export class ExecutorControlHost {
    private readonly sessions = new Map<string, ExecutorSession>();
    private readonly deps: ExecutorControlDeps;
    private readonly maxSessions: number;
    private readonly createSessionId: () => string;

    constructor(deps: ExecutorControlDeps, options: ExecutorControlHostOptions = {}) {
        this.deps = deps;
        this.maxSessions = options.maxSessions ?? 4;
        if (!Number.isInteger(this.maxSessions) || this.maxSessions < 1) {
            invalid("maxSessions must be a positive integer");
        }
        this.createSessionId = options.createSessionId ?? randomUUID;
    }

    async handle(request: Record<string, unknown>): Promise<unknown> {
        const name = request.name;
        if (name === "executor.session.open") return this.open(request);
        if (name === "executor.session.invoke") return this.invoke(request);
        if (name === "executor.session.close") return this.close(request);
        return handleExecutorControl(request, this.deps);
    }

    async closeAll(): Promise<void> {
        const sessions = [...this.sessions.values()];
        this.sessions.clear();
        await Promise.all(sessions.map((session) => session.transport.close().catch(() => {})));
    }

    private async open(request: Record<string, unknown>): Promise<{ sessionId: string }> {
        onlyKeys(request, ["name", "connection"], "request");
        if (this.sessions.size >= this.maxSessions) {
            throw new ContractError("ResourceBusy", "executor session limit reached");
        }
        const connection = parseConnection(request.connection);
        const transport = this.deps.createTransport(connection);
        const sessionId = this.createSessionId();
        if (typeof sessionId !== "string" || sessionId === "") {
            await transport.close().catch(() => {});
            invalid("session id generation failed");
        }
        if (this.sessions.has(sessionId)) {
            await transport.close().catch(() => {});
            invalid(`duplicate session id: ${sessionId}`);
        }
        this.sessions.set(sessionId, { kind: connection.kind, transport, client: new ExecutorClient(transport) });
        return { sessionId };
    }

    private async invoke(request: Record<string, unknown>): Promise<unknown> {
        onlyKeys(request, ["name", "sessionId", "method", "params"], "request");
        const sessionId = text(request, "sessionId", "request");
        const session = this.sessions.get(sessionId);
        if (!session) invalid(`unknown executor session: ${sessionId}`);
        const method = text(request, "method", "request") as ExecutorSessionMethod;
        const params = record(request.params, "params");
        try {
            if (method === "readArtifactChunk") return await readArtifactChunk(session, params);
            return await invokeSessionMethod(session.client, session.kind, method, params);
        } catch (error) {
            if (error instanceof ExecutorClientError
                && (error.code === "TransportError" || error.code === "ProtocolMismatch")) {
                this.sessions.delete(sessionId);
                await session.transport.close().catch(() => {});
            }
            throw error;
        }
    }

    private async close(request: Record<string, unknown>): Promise<{ closed: true }> {
        onlyKeys(request, ["name", "sessionId"], "request");
        const sessionId = text(request, "sessionId", "request");
        const session = this.sessions.get(sessionId);
        if (!session) invalid(`unknown executor session: ${sessionId}`);
        this.sessions.delete(sessionId);
        await session.transport.close();
        return { closed: true };
    }
}
