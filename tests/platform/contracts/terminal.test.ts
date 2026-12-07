import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import * as contracts from "../../../packages/contracts/src/index.ts";
import type { TerminalControlState, TerminalResizeRequest, TerminalWriteRequest, TerminalWriteResult } from "../../../packages/contracts/src/index.ts";
import type { TerminalSnapshot, TerminalWriterTransferRequest, TerminalWriteSettlement } from "../../../packages/contracts/src/index.ts";

const operationId = "00000000-0000-0000-0000-000000000050";

const fixtures: {
    id: string; state: TerminalControlState; clientId: string; write?: TerminalWriteRequest;
    resize?: TerminalResizeRequest; result?: TerminalWriteResult; frozen?: boolean; error?: string;
}[] = JSON.parse(readFileSync(new URL("./scenarios/terminal.json", import.meta.url), "utf8"));
for (const fixture of fixtures) {
    test(fixture.id, () => {
        const check = () => fixture.write ? contracts.checkTerminalWrite(fixture.state, fixture.clientId, fixture.write) :
            contracts.checkTerminalResize(fixture.state, fixture.clientId, fixture.resize!);
        if (fixture.error) {
            assert.throws(check, { code: fixture.error });
        } else {
            assert.doesNotThrow(check);
            if (fixture.result) {
                const { bytesBase64, ...identity } = fixture.write!;
                const state = contracts.reserveTerminalWrite(fixture.state, fixture.clientId, operationId, fixture.write!);
                assert.equal(contracts.recordTerminalWrite(state, { ...identity, operationId, result: fixture.result }).inputFrozen, fixture.frozen);
            }
        }
    });
}

const transfers: { id: string; snapshot: TerminalSnapshot; request: TerminalWriterTransferRequest; expected?: TerminalSnapshot; error?: string }[] =
    JSON.parse(readFileSync(new URL("./scenarios/terminal-transfer.json", import.meta.url), "utf8"));
for (const transfer of transfers) {
    test(transfer.id, () => {
        const run = () => contracts.transferTerminalWriter(transfer.snapshot, transfer.request);
        if (transfer.error) assert.throws(run, { code: transfer.error });
        else assert.deepEqual(run(), transfer.expected);
    });
}

test("a new writer cannot rewind terminal input or resize watermarks", () => {
    const { snapshot, request } = transfers[0];
    const lease = request.nextWriterLease;
    const next = contracts.transferTerminalWriter(snapshot, request);
    const original = fixtures.find(fixture => fixture.id === "live-lease-and-claim")!;
    assert.throws(() => contracts.checkTerminalWrite(next, original.clientId, original.write!), { code: "WriterLeaseStale" });
    const write = { ...original.write!, writerLeaseId: lease.id, writerLeaseEpoch: lease.epoch, inputSequence: 1 };
    assert.throws(() => contracts.checkTerminalWrite(next, lease.clientId, write), { code: "TerminalInputFrozen" });
    const recovered = { ...next, inputFrozen: false };
    assert.throws(() => contracts.checkTerminalWrite(recovered, lease.clientId, write), { code: "InputSequenceMismatch" });
    assert.doesNotThrow(() => contracts.checkTerminalWrite(recovered, lease.clientId, { ...write, inputSequence: 8 }));
    const resize = { ...fixtures.find(fixture => fixture.resize)!.resize!, writerLeaseId: lease.id, writerLeaseEpoch: lease.epoch };
    assert.throws(() => contracts.checkTerminalResize(next, lease.clientId, resize), { code: "ResizeRevisionStale" });
    assert.doesNotThrow(() => contracts.checkTerminalResize(next, lease.clientId, { ...resize, resizeRevision: 4 }));
});

const settlements: {
    id: string; state: TerminalControlState; clientId: string; write: TerminalWriteRequest;
    operationId: string; settlement: TerminalWriteSettlement; frozen?: boolean; error?: string;
    transfer?: { snapshot: TerminalSnapshot; request: TerminalWriterTransferRequest };
}[] = JSON.parse(readFileSync(new URL("./scenarios/terminal-settlement.json", import.meta.url), "utf8"));
for (const fixture of settlements) {
    test(fixture.id, () => {
        const reserved = contracts.reserveTerminalWrite(fixture.state, fixture.clientId, fixture.operationId, fixture.write);
        assert.equal(reserved.lastInputSequence, fixture.write.inputSequence);
        assert.throws(() => contracts.checkTerminalWrite(reserved, fixture.clientId, {
            ...fixture.write, inputSequence: reserved.lastInputSequence + 1,
        }), { code: "ResourceBusy" });
        const liveState = fixture.transfer ? {
            ...reserved, writerLease: contracts.transferTerminalWriter(fixture.transfer.snapshot, fixture.transfer.request).writerLease,
        } : reserved;
        const settle = () => contracts.recordTerminalWrite(liveState, fixture.settlement);
        if (fixture.error) {
            assert.throws(settle, { code: fixture.error });
        } else {
            const result = settle();
            assert.equal(result.pendingWrite, undefined);
            assert.equal(result.lastInputSequence, reserved.lastInputSequence);
            assert.equal(result.inputFrozen, fixture.frozen);
            assert.deepEqual(result.writerLease, liveState.writerLease);
            assert.throws(() => contracts.recordTerminalWrite(result, fixture.settlement), { code: "OperationConflict" });
        }
    });
}
