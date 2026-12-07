import assert from "node:assert/strict";
import { test } from "node:test";
import * as contracts from "../../../packages/contracts/src/index.ts";

const command = JSON.stringify({
    protocolVersion: 1, negotiationDigest: "a".repeat(64), operationId: "00000000-0000-0000-0000-000000000001",
    workspaceId: "00000000-0000-0000-0000-000000000002", name: "status", payload: {},
});

test("protocol frames reject overlong bytes and duplicate keys before dispatch", () => {
    let dispatches = 0;
    const dispatcher = new contracts.FrameDispatcher("CommandEnvelope", () => dispatches++);
    assert.throws(() => dispatcher.protocol(Buffer.alloc(1024 * 1024 + 1)), { code: "FrameTooLarge" });
    assert.throws(() => dispatcher.protocol('{"name":"status","name":"cancel"}'), { code: "DuplicateJsonKey" });
    assert.throws(() => dispatcher.protocol("[".repeat(65) + "0" + "]".repeat(65)), { code: "FrameTooDeep" });
    assert.equal(dispatches, 0);
    dispatcher.protocol(command);
    assert.equal(dispatches, 1);
});

test("diagnostics that resemble valid frames stay on the diagnostic channel", () => {
    let protocol = 0;
    const diagnostics: string[] = [];
    const dispatcher = new contracts.FrameDispatcher("CommandEnvelope", () => protocol++, text => diagnostics.push(text));
    dispatcher.diagnostic(command);
    assert.equal(protocol, 0);
    assert.deepEqual(diagnostics, [command]);
});

test("32 outstanding requests apply backpressure until a request settles", async () => {
    const control = new contracts.ControlRequests();
    let complete: () => void = () => {};
    const waiting = new Promise<void>(resolve => { complete = resolve; });
    const pending = Array.from({ length: 32 }, () => control.run(() => waiting));
    let called = false;
    await assert.rejects(() => control.run(() => { called = true; }), { code: "ResourceBusy" });
    assert.equal(called, false);
    complete();
    await Promise.all(pending);
    assert.equal(await control.run(() => "resumed"), "resumed");
    await assert.rejects(control.run(() => { throw Error("callback failed"); }), /callback failed/);
    assert.equal(control.pending, 0);
});

test("the frame cap counts UTF-8 bytes", () => {
    const prefix = command.slice(0, -3) + '"';
    const suffix = '"}';
    const bytes = contracts.MAX_FRAME_BYTES - Buffer.byteLength(prefix + suffix);
    const text = "中".repeat(Math.floor(bytes / 3)) + "x".repeat(bytes % 3);
    assert.doesNotThrow(() => contracts.decodeContract("CommandEnvelope", prefix + text + suffix));
    assert.throws(() => contracts.decodeContract("CommandEnvelope", prefix + text + "中" + suffix), { code: "FrameTooLarge" });
});

test("named command decoding checks the original payload tokens", () => {
    const frame = command.slice(0, -3) +
        '{"draftId":"00000000-0000-0000-0000-000000000003","draftRevision":1.0000000000000001}}';
    assert.throws(() => contracts.decodeCommand(frame, "status", "DraftReference"), { code: "InvalidContract" });
    const exact = frame.replace("1.0000000000000001", "10e-1");
    assert.equal(contracts.decodeCommand(exact, "status", "DraftReference").payload.draftRevision, 1);
    assert.throws(() => contracts.decodeCommand(exact, "cancel", "DraftReference"), { code: "InvalidContract" });
});
