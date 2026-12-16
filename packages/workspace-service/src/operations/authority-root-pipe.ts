import { createHmac, randomBytes, randomUUID, timingSafeEqual } from "node:crypto";
import { connect, type Socket } from "node:net";
import { canonicalize, ContractError, MAX_FRAME_BYTES, validateContract } from "../../../contracts/src/index.ts";
import { parseFrame } from "../../../contracts/src/json.ts";
import type { ExecutorDispatchRequest, ExecutorDispatchResult, RootOwnerBinding, Uuid } from "../../../contracts/src/index.ts";
import { checkedRootDrainIntent, type RootDrainIntent } from "../lifecycle/root-drain.ts";

const requestLimit = 65_536;
const pipeDeadlineMs = 2_000;

function writeFrame(socket: Socket, bytes: Buffer): Promise<void> {
    if (!bytes.length || bytes.length > requestLimit) return Promise.reject(new ContractError("FrameTooLarge"));
    const header = Buffer.alloc(4);
    header.writeUInt32LE(bytes.length);
    return new Promise((resolve, reject) => {
        const failed = (error: Error) => reject(error);
        socket.once("error", failed);
        socket.write(Buffer.concat([header, bytes]), error => {
            socket.off("error", failed);
            if (error) reject(error); else resolve();
        });
    });
}

class FrameReader {
    readonly #chunks: AsyncIterator<unknown>;
    #buffered: Buffer = Buffer.alloc(0);

    constructor(socket: Socket) { this.#chunks = socket[Symbol.asyncIterator](); }

    async frame(limit: number): Promise<Buffer> {
        const length = (await this.#read(4)).readUInt32LE();
        if (!length || length > limit) throw new ContractError("FrameTooLarge");
        return this.#read(length);
    }

    async #read(length: number): Promise<Buffer> {
        while (this.#buffered.length < length) {
            const next = await this.#chunks.next();
            if (next.done || !Buffer.isBuffer(next.value)) throw new ContractError("HostAuthorityUnavailable");
            this.#buffered = this.#buffered.length ? Buffer.concat([this.#buffered, next.value]) : next.value;
        }
        const bytes = this.#buffered.subarray(0, length);
        this.#buffered = this.#buffered.subarray(length);
        return bytes;
    }
}

/**
 * The single-instance Host pipe re-arms its listen between commands; a fresh name connect landing
 * in that window fails immediately. Retry only the connect (no bytes are ever written twice)
 * within the exchange deadline; aborting the deadline cancels the retry and any live socket so a
 * command is never sent after the caller already observed a failure.
 */
function connectBefore(path: string, until: number, signal: AbortSignal): Promise<Socket> {
    return new Promise((resolve, reject) => {
        if (signal.aborted) return reject(new ContractError("HostAuthorityUnavailable"));
        const attempt = () => {
            if (signal.aborted) return reject(new ContractError("HostAuthorityUnavailable"));
            const socket = connect({ path });
            const onAbort = () => { socket.destroy(); reject(new ContractError("HostAuthorityUnavailable")); };
            signal.addEventListener("abort", onAbort, { once: true });
            const failed = (error: Error) => {
                signal.removeEventListener("abort", onAbort);
                socket.destroy();
                if (signal.aborted || Date.now() >= until) reject(error);
                else setTimeout(attempt, 5);
            };
            socket.once("error", failed);
            socket.once("connect", () => {
                signal.removeEventListener("abort", onAbort);
                socket.off("error", failed);
                if (signal.aborted) { socket.destroy(); reject(new ContractError("HostAuthorityUnavailable")); return; }
                resolve(socket);
            });
        };
        attempt();
    });
}

/** Prove the Host before sending exactly one bound command. Failures never retry beginDrain. */
export class AuthorityRootPipe {
    readonly #path: string;
    readonly #owner: RootOwnerBinding;
    readonly #claimId: Uuid;
    // A lost reply cannot prove the helper never ran. Never re-submit that run on this binding.
    readonly #submittedRuns = new Set<string>();
    #key: Buffer | undefined;

    constructor(endpoint: string, owner: RootOwnerBinding, workspaceClaimId: Uuid, key: Buffer) {
        if (typeof endpoint !== "string" || !/^[A-Za-z0-9-]{1,128}$/u.test(endpoint) || !Buffer.isBuffer(key) || key.length !== 32) {
            throw new ContractError("InvalidInput");
        }
        this.#path = "\\\\.\\pipe\\" + endpoint;
        this.#owner = structuredClone(validateContract("RootOwnerBinding", owner));
        this.#claimId = validateContract("Uuid", workspaceClaimId);
        this.#key = Buffer.from(key);
    }

    dispose(): void { this.#key?.fill(0); this.#key = undefined; }
    beginDrain(operationId: Uuid): Promise<RootDrainIntent> {
        return this.#exchange("root.beginDrain", operationId,
            result => checkedRootDrainIntent(result, this.#owner, this.#claimId, operationId));
    }
    queryDrain(operationId: Uuid): Promise<RootDrainIntent> {
        return this.#exchange("root.queryDrain", operationId,
            result => checkedRootDrainIntent(result, this.#owner, this.#claimId, operationId));
    }
    stopChildren(operationId: Uuid): Promise<unknown> { return this.#exchange("root.stopChildren", operationId, result => result); }
    queryChildren(operationId: Uuid): Promise<unknown> { return this.#exchange("root.queryChildren", operationId, result => result); }
    readyWriter(operationId: Uuid): Promise<unknown> { return this.#exchange("root.readyWriter", operationId, result => result); }
    stopWriter(operationId: Uuid): Promise<unknown> { return this.#exchange("root.stopWriter", operationId, result => result); }
    queryWriter(operationId: Uuid): Promise<unknown> { return this.#exchange("root.queryWriter", operationId, result => result); }

    async dispatchExecutor(input: ExecutorDispatchRequest): Promise<ExecutorDispatchResult> {
        const request = structuredClone(validateContract("ExecutorDispatchRequest", input));
        const { parentOperationId, authorityBinding: authority } = request.binding;
        if (authority.rootId !== this.#owner.rootId || authority.restoreGeneration !== this.#owner.restoreGeneration ||
            authority.authorityId !== this.#owner.hostAuthorityId || authority.authorityEpoch !== this.#owner.authorityEpoch)
            throw new ContractError("OwnerIdentityMismatch");
        const timeout = request.timeoutMs ?? 30_000;
        if (timeout > 2_147_483_647 || request.executable.includes("\0") || request.args.some(arg => arg.includes("\0")))
            throw new ContractError("InvalidContract");
        validateContract("Uuid", parentOperationId);
        const runId = request.binding.remoteRunId;
        if (!runId || !request.binding.processClaimId || !request.binding.executorBootId || !authority.fencingToken)
            throw new ContractError("InvalidContract");
        if (this.#submittedRuns.has(runId)) throw new ContractError("OperationConflict");
        return this.#exchange("executor.dispatch", parentOperationId, value => {
            const result = validateContract("ExecutorDispatchResult", value);
            if ((result.status === "succeeded" && result.exitCode !== 0) ||
                (result.status === "running" ? result.exitCode !== null : result.timedOut) ||
                (result.exitCode !== null && (result.exitCode < -2_147_483_648 || result.exitCode > 2_147_483_647)))
                throw new ContractError("InvalidContract");
            return { ...result };
        }, { request }, () => {
            if (this.#submittedRuns.has(runId)) throw new ContractError("OperationConflict");
            this.#submittedRuns.add(runId);
            return Math.min(2_147_483_647, timeout + pipeDeadlineMs);
        });
    }

    resolveCredential(credentialId: Uuid, providerId: string, bindingRevision: number): Promise<{ secretVersion: number; secret: string }> {
        validateContract("Uuid", credentialId);
        if (typeof providerId !== "string" || providerId.length === 0 ||
            !Number.isInteger(bindingRevision) || bindingRevision < 1)
            throw new ContractError("InvalidInput", "credential resolve needs a provider and a positive binding revision");
        return this.#exchange("credential.resolve", randomUUID(), result => {
            if (!result || typeof result !== "object" || Array.isArray(result) ||
                Object.keys(result).sort().join(",") !== "bindingRevision,credentialId,providerId,secret,secretVersion")
                throw new ContractError("InvalidContract");
            const value = result as Record<string, unknown>;
            if (value.credentialId !== credentialId || value.providerId !== providerId ||
                value.bindingRevision !== bindingRevision ||
                !Number.isInteger(value.secretVersion) || (value.secretVersion as number) < 1 ||
                typeof value.secret !== "string" || value.secret.length === 0)
                throw new ContractError("OwnerIdentityMismatch");
            return { secretVersion: value.secretVersion as number, secret: value.secret as string };
        }, { credentialId, providerId, bindingRevision });
    }

    async #exchange<T>(name: RootPipeName, operationId: Uuid, accept: (result: unknown) => T,
        extra?: Record<string, unknown>, beforeSend?: () => number): Promise<T> {
        validateContract("Uuid", operationId);
        if (!this.#key) throw new ContractError("HostAuthorityUnavailable");
        const until = Date.now() + pipeDeadlineMs;
        const abort = new AbortController();
        let timer: NodeJS.Timeout | undefined;
        let started!: () => void;
        const deadline = new Promise<never>((_, reject) => {
            const expire = () => {
                abort.abort();
                reject(new ContractError("HostAuthorityUnavailable"));
            };
            timer = setTimeout(expire, pipeDeadlineMs);
            started = () => {
                if (!beforeSend) return;
                const budget = beforeSend();
                clearTimeout(timer);
                timer = setTimeout(expire, budget);
            };
        });
        try { return await Promise.race([this.#call(until, abort.signal, name, operationId, accept, started, extra), deadline]); }
        catch (error) { throw error instanceof ContractError ? error : new ContractError("HostAuthorityUnavailable"); }
        finally { clearTimeout(timer); }
    }

    async #call<T>(until: number, signal: AbortSignal, name: RootPipeName, operationId: Uuid,
        accept: (result: unknown) => T, started: () => void, extra?: Record<string, unknown>): Promise<T> {
        const socket = await connectBefore(this.#path, until, signal);
        // A deadline that fires mid-protocol destroys the socket; no command is half-sent and replayed.
        const onAbort = () => socket.destroy();
        signal.addEventListener("abort", onAbort, { once: true });
        try {
            const reader = new FrameReader(socket);
            const challenge = randomBytes(32);
            await writeFrame(socket, challenge);
            const proof = await reader.frame(32);
            const key = this.#key;
            if (!key) throw new ContractError("HostAuthorityUnavailable");
            const expected = createHmac("sha256", key).update(challenge).digest();
            if (proof.length !== expected.length || !timingSafeEqual(proof, expected)) throw new ContractError("OwnerIdentityMismatch");
            const nonce = challenge.toString("hex");
            const command = Buffer.from(canonicalize({ protocolVersion: 1, name, nonce,
                authorityId: this.#owner.hostAuthorityId, authorityEpoch: this.#owner.authorityEpoch,
                owner: this.#owner, workspaceClaimId: this.#claimId, operationId, ...extra }));
            if (command.length > requestLimit) throw new ContractError("FrameTooLarge");
            if (signal.aborted) throw new ContractError("HostAuthorityUnavailable");
            started();
            await writeFrame(socket, command);
            const response = parseFrame(await reader.frame(MAX_FRAME_BYTES));
            if (!response || typeof response !== "object" || Array.isArray(response) ||
                Object.keys(response).sort().join(",") !== "error,nonce,operationId,protocolVersion,result") throw new ContractError("InvalidContract");
            if (response.protocolVersion !== 1 || response.nonce !== nonce || response.operationId !== operationId) throw new ContractError("OwnerIdentityMismatch");
            if (response.error === null && response.result !== null) return accept(response.result);
            if (response.result === null && typeof response.error === "string") throw new ContractError(validateContract("OperationErrorCode", response.error));
            throw new ContractError("InvalidContract");
        } finally {
            signal.removeEventListener("abort", onAbort);
            socket.destroy();
        }
    }
}

type RootPipeName = "root.beginDrain" | "root.queryDrain" | "root.stopChildren" | "root.queryChildren"
    | "root.readyWriter" | "root.stopWriter" | "root.queryWriter" | "credential.resolve" | "executor.dispatch";
