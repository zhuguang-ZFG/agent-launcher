import { readSync, writeSync } from "node:fs";
import { ContractError, canonicalize } from "../../contracts/src/index.ts";
import type { JsonValue } from "../../contracts/src/index.ts";
import { parseFrame } from "../../contracts/src/json.ts";
import { bindWorkspaceOwner } from "./lifecycle/owner.ts";
import { bindTerminal } from "./lifecycle/terminal.ts";
import type { BoundTerminal } from "./lifecycle/terminal.ts";

const header = Buffer.alloc(4);

function readExactly(bytes: Buffer, allowEof = false): boolean {
    for (let offset = 0; offset < bytes.length;) {
        const count = readSync(0, bytes, offset, bytes.length - offset, null);
        if (count === 0) {
            if (allowEof && offset === 0) return false;
            throw new ContractError("HostAuthorityUnavailable");
        }
        offset += count;
    }
    return true;
}

function readFrame(limit: number, allowEof = false): JsonValue | undefined {
    if (!readExactly(header, allowEof)) return undefined;
    const length = header.readUInt32LE();
    if (length === 0 || length > limit) throw new ContractError("FrameTooLarge");
    const bytes = Buffer.allocUnsafe(length);
    readExactly(bytes);
    return parseFrame(bytes);
}

function respond(value: unknown): void {
    const bytes = Buffer.from(canonicalize(value));
    header.writeUInt32LE(bytes.length);
    for (const part of [header, bytes]) {
        for (let offset = 0; offset < part.length;) {
            const written = writeSync(1, part, offset, part.length - offset);
            if (written === 0) throw new ContractError("HostAuthorityUnavailable");
            offset += written;
        }
    }
}

try {
    const { binding, nonce, claimId, store } = bindWorkspaceOwner(readFrame(65_536));
    let terminal: BoundTerminal | undefined;
    try {
        respond({ protocolVersion: 1, nonce, owner: binding, claimId, pid: process.pid });
        const terminalBinding = readFrame(65_536, true);
        if (terminalBinding !== undefined) {
            terminal = bindTerminal(terminalBinding, binding, store);
            respond({ result: null });
            for (;;) {
                const request = readFrame(1024 * 1024, true);
                if (request === undefined) break;
                let result;
                try { result = { result: await terminal.dispatch(request) }; }
                catch (error) { result = { error: error instanceof ContractError ? error.code : "HostAuthorityUnavailable" }; }
                respond(result);
            }
        }
    } finally {
        terminal?.dispose();
        store.close();
    }
} catch (error) {
    process.stderr.write(error instanceof ContractError ? error.code : "HostAuthorityUnavailable");
    process.exitCode = 4;
}
