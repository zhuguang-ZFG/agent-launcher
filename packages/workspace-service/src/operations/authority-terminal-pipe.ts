import { createHmac, randomBytes, timingSafeEqual } from "node:crypto";
import { connect } from "node:net";
import type { Socket } from "node:net";
import { ContractError, MAX_FRAME_BYTES } from "../../../contracts/src/index.ts";
import { parseFrame } from "../../../contracts/src/json.ts";
import type { TerminalWriteRequest, TerminalWriteResult, Uuid } from "../../../contracts/src/index.ts";
import { checkedTerminalResult } from "./terminal.ts";
import type { CommittedTerminalWrite } from "./terminal.ts";

const pipePrefix = "\\\\.\\pipe\\";
const pipeDeadlineMs = 2_000;
const responseLimit = 65_536;
const responseKeys = ["error", "nonce", "operationId", "protocolVersion", "result"] as const;

type TerminalPipeOperation = "terminal.write" | "terminal.queryWrite";

interface TerminalPipeRequest {
    protocolVersion: 1;
    name: TerminalPipeOperation;
    nonce: string;
    authorityId: Uuid;
    authorityEpoch: Uuid;
    reservation: CommittedTerminalWrite;
    payload?: TerminalWriteRequest;
}

function writeFrame(socket: Socket, bytes: Buffer, maxBytes: number): Promise<void> {
    if (bytes.length === 0 || bytes.length > maxBytes) return Promise.reject(new ContractError("FrameTooLarge"));
    const header = Buffer.allocUnsafe(4);
    header.writeInt32LE(bytes.length, 0);
    return new Promise((resolve, reject) => {
        const fail = (error: Error) => reject(error);
        socket.once("error", fail);
        socket.write(header, error => {
            if (error) {
                socket.off("error", fail);
                reject(error);
                return;
            }
            socket.write(bytes, written => {
                socket.off("error", fail);
                if (written) reject(written);
                else resolve();
            });
        });
    });
}

/** Reads length-prefixed frames off one connection; the challenge proof is bound to this socket. */
class FrameReader {
    readonly #chunks: AsyncIterator<unknown>;
    #buffered: Buffer = Buffer.alloc(0);

    constructor(socket: Socket) {
        this.#chunks = socket[Symbol.asyncIterator]();
    }

    async frame(maxBytes: number): Promise<Buffer> {
        const header = await this.#read(4);
        const length = header.readInt32LE(0);
        if (length <= 0 || length > maxBytes) throw new ContractError("FrameTooLarge");
        return this.#read(length);
    }

    async #read(length: number): Promise<Buffer> {
        while (this.#buffered.length < length) {
            const next = await this.#chunks.next();
            if (next.done) throw new ContractError("HostAuthorityUnavailable");
            if (!Buffer.isBuffer(next.value)) throw new ContractError("HostAuthorityUnavailable");
            this.#buffered = this.#buffered.length === 0 ? next.value : Buffer.concat([this.#buffered, next.value]);
        }
        const bytes = this.#buffered.subarray(0, length);
        this.#buffered = this.#buffered.subarray(length);
        return bytes;
    }
}

function isStrictResponse(value: unknown): value is Record<string, unknown> {
    if (typeof value !== "object" || value === null || Array.isArray(value)) return false;
    const keys = Object.keys(value).sort();
    return keys.length === responseKeys.length && keys.every((key, index) => key === responseKeys[index]);
}

function readTerminalResponse(bytes: Buffer, reservation: CommittedTerminalWrite, nonce: string): TerminalWriteResult {
    const value = parseFrame(bytes);
    if (!isStrictResponse(value) || value.protocolVersion !== 1 || value.nonce !== nonce ||
        value.operationId !== reservation.operationId) throw new ContractError("OwnerIdentityMismatch");
    if (value.result !== null && value.error === null) return checkedTerminalResult(value.result, reservation.byteLength);
    if (value.result === null && typeof value.error === "string" && value.error.length > 0)
        throw new ContractError(value.error);
    throw new ContractError("InvalidContract");
}

/** Authenticated client for the Host's bound terminal pipe: proof first, then exactly one command. */
export class AuthorityTerminalPipe {
    dispose(): void {
        this.#key?.fill(0);
        this.#key = undefined;
    }
    readonly #path: string;
    readonly #authorityId: Uuid;
    readonly #authorityEpoch: Uuid;
    #key: Buffer | undefined;

    constructor(endpoint: string, authorityId: Uuid, authorityEpoch: Uuid, key: Buffer) {
        if (typeof endpoint !== "string" || endpoint.length === 0 || endpoint.length > 128 ||
            !/^[A-Za-z0-9-]+$/.test(endpoint)) throw new ContractError("InvalidInput");
        if (!Buffer.isBuffer(key) || key.length !== 32) throw new ContractError("InvalidInput");
        this.#path = pipePrefix + endpoint;
        this.#authorityId = authorityId;
        this.#authorityEpoch = authorityEpoch;
        this.#key = Buffer.from(key);
    }

    write(reservation: CommittedTerminalWrite, payload: TerminalWriteRequest): Promise<TerminalWriteResult> {
        return this.#exchange("terminal.write", reservation, payload);
    }

    queryWrite(reservation: CommittedTerminalWrite): Promise<TerminalWriteResult> {
        return this.#exchange("terminal.queryWrite", reservation);
    }

    async #exchange(operation: TerminalPipeOperation, reservation: CommittedTerminalWrite,
        payload?: TerminalWriteRequest): Promise<TerminalWriteResult> {
        if (!this.#key) throw new ContractError("HostAuthorityUnavailable");
        const socket = connect({ path: this.#path });
        let timer: NodeJS.Timeout | undefined;
        const deadline = new Promise<never>((_, reject) => {
            timer = setTimeout(() => reject(new ContractError("HostAuthorityUnavailable")), pipeDeadlineMs);
        });
        try {
            return await Promise.race([this.#call(socket, operation, reservation, payload), deadline]);
        } catch (error) {
            if (error instanceof ContractError) throw error;
            throw new ContractError("HostAuthorityUnavailable");
        } finally {
            clearTimeout(timer);
            socket.destroy();
        }
    }

    async #call(socket: Socket, operation: TerminalPipeOperation, reservation: CommittedTerminalWrite,
        payload?: TerminalWriteRequest): Promise<TerminalWriteResult> {
        const reader = new FrameReader(socket);
        await new Promise<void>((resolve, reject) => {
            socket.once("connect", resolve);
            socket.once("error", reject);
        });
        const challenge = randomBytes(32);
        await writeFrame(socket, challenge, responseLimit);
        const proof = await reader.frame(responseLimit);
        const key = this.#key;
        if (!key) throw new ContractError("HostAuthorityUnavailable");
        const expectedProof = createHmac("sha256", key).update(challenge).digest();
        if (proof.length !== expectedProof.length || !timingSafeEqual(proof, expectedProof))
            throw new ContractError("OwnerIdentityMismatch");
        const nonce = challenge.toString("hex");
        const request: TerminalPipeRequest = { protocolVersion: 1, name: operation, nonce, authorityId: this.#authorityId,
            authorityEpoch: this.#authorityEpoch, reservation, ...(payload === undefined ? {} : { payload }) };
        const body = Buffer.from(JSON.stringify(request), "utf8");
        await writeFrame(socket, body, operation === "terminal.write" ? MAX_FRAME_BYTES : responseLimit);
        return readTerminalResponse(await reader.frame(responseLimit), reservation, nonce);
    }
}
