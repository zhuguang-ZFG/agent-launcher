import { readSync, writeSync } from "node:fs";
import { ContractError, canonicalize, validateContract } from "../../contracts/src/index.ts";
import type { JsonValue } from "../../contracts/src/index.ts";
import { parseFrame } from "../../contracts/src/json.ts";
import { bindWorkspaceOwner } from "./lifecycle/owner.ts";
import { bindTerminal } from "./lifecycle/terminal.ts";
import type { BoundTerminal } from "./lifecycle/terminal.ts";
import { bindRootControl, type BoundRootControl, type RootDrainIntent } from "./lifecycle/root-drain.ts";
import type { StopRootAndExitRequest, SessionAttachRequest } from "../../contracts/src/index.ts";
import type { SessionAttributes } from "./events.ts";
import { SessionService, type PromptRuntime } from "./sessions.ts";
import type { WorkbenchWorkspace } from "../../agent-runtime/src/workbench-workspace.ts";
import { RootAdmissionGate } from "./lifecycle/shutdown.ts";
import { workspaceRootOperationLedger } from "./lifecycle/operation-ledger.ts";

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
    if (bytes.length > 1024 * 1024) throw new ContractError("FrameTooLarge");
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
    const { binding, nonce, claimId, store, sessions } = bindWorkspaceOwner(readFrame(65_536));
    const ledger = workspaceRootOperationLedger(store);
    const gate = new RootAdmissionGate();
    const reservedIds = new Set<string>();
    let terminal: BoundTerminal | undefined;
    let root: BoundRootControl | undefined;
    let workspace: WorkbenchWorkspace | undefined;
    let sessionService: SessionService | undefined;
    // Attach never starts a turn; a later runtime attachment replaces this fail-closed stub.
    const attachOnlyRuntime: PromptRuntime = {
        async start() { throw new ContractError("HostAuthorityUnavailable"); },
        async cancel() { throw new ContractError("HostAuthorityUnavailable"); },
    };
    try {
        respond({ protocolVersion: 1, nonce, owner: binding, claimId, pid: process.pid });
        for (;;) {
            const request = readFrame(1024 * 1024, true);
            if (request === undefined) break;
            let result;
            try {
                const name = request && typeof request === "object" && !Array.isArray(request) ? request.name : undefined;
                if (typeof name === "string" && name.startsWith("root.") && Buffer.byteLength(canonicalize(request)) > 65_536) {
                    throw new ContractError("FrameTooLarge");
                }
                if (name === "root.attach") {
                    if (root) throw new ContractError("OperationConflict");
                    root = bindRootControl(request, binding, claimId);
                    result = { result: null };
                } else if (name === undefined) {
                    if (terminal) throw new ContractError("OperationConflict");
                    terminal = bindTerminal(request, binding, store, gate, id => reservedIds.has(id));
                    result = { result: null };
                } else if (name === "session.attach") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    const attachRequest = validateContract("SessionAttachRequest",
                        (request as Record<string, unknown>).request) as SessionAttachRequest;
                    const attributes: SessionAttributes = {};
                    if (attachRequest.projectId !== undefined) attributes.projectId = attachRequest.projectId;
                    if (attachRequest.targetId !== undefined) attributes.targetId = attachRequest.targetId;
                    sessionService ??= new SessionService(sessions, attachOnlyRuntime, gate);
                    const attached = sessionService.attach(attachRequest.sessionId, attachRequest.create === true, attributes);
                    result = { result: validateContract("SessionAttachResult", {
                        sessionId: attachRequest.sessionId, created: attached.created, snapshot: attached.snapshot,
                    }) };
                } else if (name === "root.beginDrain" || name === "root.queryDrain") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    // The Host cannot see the workspace journal; refuse a reused operation id before
                    // any Host exchange and without fencing a drain that never began.
                    if (name === "root.beginDrain") {
                        const operationId = validateContract("Uuid", (request as Record<string, unknown>).operationId);
                        if (ledger.holds(operationId) ||
                            sessions.submission(operationId) !== undefined || sessions.receipt(operationId) !== undefined) {
                            throw new ContractError("OperationConflict");
                        }
                    }
                    // A confirmed query is the ACK-loss reconciliation path: the Host barrier is
                    // durable, so latch the same local fence instead of re-beginning or admitting input.
                    const intent = await root.dispatch(request) as RootDrainIntent;
                    reservedIds.add(intent.operationId);
                    gate.close(intent.operationId);
                    result = { result: intent };
                } else if (name === "root.stop") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    const operationId = validateContract("Uuid", (request as Record<string, unknown>).operationId);
                    const stopRequest: StopRootAndExitRequest = validateContract(
                        "StopRootAndExitRequest", (request as Record<string, unknown>).request);
                    // The workspace owns the same store/control/gate/ledger as this process. Import it
                    // lazily: agent-runtime depends on workspace-service, so a static import would cycle.
                    workspace ??= new (await import("../../agent-runtime/src/workbench-workspace.ts")).WorkbenchWorkspace({
                        store: sessions, control: root, ledger, gate, ownsStore: false,
                    });
                    result = { result: await workspace.stopRootAndExit(stopRequest, operationId) };
                } else if (name === "root.stopChildren" || name === "root.queryChildren" ||
                    name === "root.readyWriter" || name === "root.stopWriter" || name === "root.queryWriter") {
                    if (!root) throw new ContractError("HostAuthorityUnavailable");
                    result = { result: await root.dispatch(request) };
                } else {
                    if (!terminal) throw new ContractError("HostAuthorityUnavailable");
                    result = { result: await terminal.dispatch(request) };
                }
            } catch (error) { result = { error: error instanceof ContractError ? error.code : "HostAuthorityUnavailable" }; }
            respond(result);
        }
    } finally {
        workspace?.close();
        root?.dispose();
        terminal?.dispose();
        sessions.close();
        store.close();
    }
} catch (error) {
    process.stderr.write(error instanceof ContractError ? error.code : "HostAuthorityUnavailable");
    process.exitCode = 4;
}
