// F07 终端屏幕与输出：attach/snapshot 同水位、断管不结束、移交推进 lease、退出只读。

import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import test from "node:test";
import type { TerminalTarget } from "../../../packages/contracts/src/index.ts";
import { TerminalService } from "../../../packages/workspace-service/src/terminals/service.ts";

const encoder = new TextEncoder();

function target(): TerminalTarget {
    return { rootId: randomUUID(), restoreGeneration: randomUUID(), terminalId: randomUUID(),
        terminalGeneration: 1, processClaimId: randomUUID() };
}

function lease(target: TerminalTarget, epoch = 1) {
    return { id: randomUUID(), epoch, clientId: randomUUID() };
}

function source() {
    const queue: Uint8Array[] = [];
    let wake: (() => void) | undefined;
    let closed = false;
    const notify = () => { wake?.(); wake = undefined; };
    return {
        push(chunk: Uint8Array) { queue.push(chunk); notify(); },
        end() { closed = true; notify(); },
        async *[Symbol.asyncIterator](): AsyncGenerator<Uint8Array> {
            for (;;) {
                const chunk = queue.shift();
                if (chunk !== undefined) { yield chunk; continue; }
                if (closed) return;
                await new Promise<void>(resolve => { wake = resolve; });
            }
        },
    };
}

async function until(check: () => boolean): Promise<void> {
    for (let attempt = 0; attempt < 200 && !check(); attempt++) await new Promise(resolve => setTimeout(resolve, 5));
    assert.ok(check(), "condition not reached");
}

test("AP12.04 attach exposes a snapshot whose screen and cursor advance together while output replays", async () => {
    const service = new TerminalService();
    const input = source();
    const terminal = target();
    const first = service.attach({ target: terminal, cols: 20, rows: 4, writerLease: lease(terminal),
        lastInputSequence: 7, resizeRevision: 2, inputFrozen: false, output: input });
    assert.equal(first.phase, "running");
    assert.equal(first.lastInputSequence, 7);
    assert.equal(first.resizeRevision, 2);
    assert.equal(first.inputFrozen, false);
    const start = first.outputCursor;

    const bytes = encoder.encode("第一段");
    input.push(bytes.subarray(0, 4));
    await until(() => service.snapshot(terminal).outputCursor.sequence === 4);
    const split = service.snapshot(terminal);
    assert.equal(split.screenStateRef.digest, service.screenStateRef(terminal).digest);

    input.push(bytes.subarray(4));
    await until(() => service.snapshot(terminal).outputCursor.sequence === bytes.length);
    input.end();
    await service.drain(terminal);
    const settled = service.snapshot(terminal);
    assert.notEqual(settled.screenStateRef.digest, first.screenStateRef.digest);
    assert.equal(settled.phase, "running");
    assert.throws(() => service.attach({ target: terminal, cols: 20, rows: 4, lastInputSequence: 0,
        resizeRevision: 0, inputFrozen: false, output: source() }), { code: "OperationConflict" });

    const replay = service.output(terminal, start, 1024);
    assert.equal(replay.bytes.toString("utf8"), "第一段");
    assert.equal(replay.truncated, false);
    assert.equal(replay.cursor.sequence, bytes.length);
    assert.throws(() => service.attach({ target: target(), cols: 0, rows: 4, lastInputSequence: 7,
        resizeRevision: 2, inputFrozen: false, output: source() }), { code: "InvalidContract" });
});

test("AP12.04 a writer transfer advances only the lease epoch and detach keeps the terminal running", () => {
    const service = new TerminalService();
    const terminal = target();
    const current = lease(terminal);
    const attached = service.attach({ target: terminal, cols: 10, rows: 3, writerLease: current,
        lastInputSequence: 3, resizeRevision: 1, inputFrozen: false, output: source() });
    const next = lease(terminal, 2);
    const transferred = service.transfer(terminal, { target: terminal, expectedWriterLeaseId: current.id,
        expectedWriterLeaseEpoch: 1, nextWriterLease: next });
    assert.deepEqual(transferred.writerLease, next);
    for (const key of ["lastInputSequence", "resizeRevision", "inputFrozen", "outputCursor", "screenStateRef"] as const) {
        assert.deepEqual(transferred[key], attached[key]);
    }
    assert.throws(() => service.transfer(terminal, { target: terminal, expectedWriterLeaseId: current.id,
        expectedWriterLeaseEpoch: 1, nextWriterLease: lease(terminal, 2) }), { code: "WriterLeaseStale" });
    assert.equal(service.detach(terminal).phase, "running");
    assert.equal(service.snapshot(terminal).phase, "running");
});

test("AP12.04 exit keeps history readable while recovery-required freezes input", async () => {
    const service = new TerminalService();
    const terminal = target();
    const input = source();
    service.attach({ target: terminal, cols: 10, rows: 3, writerLease: lease(terminal),
        lastInputSequence: 0, resizeRevision: 0, inputFrozen: false, output: input });
    input.push(encoder.encode("gone"));
    await until(() => service.snapshot(terminal).outputCursor.sequence === 4);
    input.end();
    await service.drain(terminal);
    const exited = service.markExited(terminal);
    assert.equal(exited.phase, "exited");
    input.push(encoder.encode("late"));
    await new Promise(resolve => setTimeout(resolve, 20));
    assert.equal(service.snapshot(terminal).outputCursor.sequence, 4);
    assert.throws(() => service.transfer(terminal, { target: terminal, expectedWriterLeaseId: "x",
        expectedWriterLeaseEpoch: 1, nextWriterLease: lease(terminal, 2) }), { code: "TerminalTargetStale" });

    const other = target();
    service.attach({ target: other, cols: 10, rows: 3, lastInputSequence: 0,
        resizeRevision: 0, inputFrozen: false, output: source() });
    const recovery = service.markRecoveryRequired(other);
    assert.equal(recovery.phase, "recovery-required");
    assert.equal(recovery.inputFrozen, true);
    assert.throws(() => service.snapshot({ ...other, processClaimId: randomUUID() }), { code: "TerminalTargetStale" });
});
