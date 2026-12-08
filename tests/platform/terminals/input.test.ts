// F07 终端输入：真实命名管道上的提交、重复 OperationId、旧 lease 拒绝、partial/断开冻结与核对不回放。

import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import type { ChildProcess } from "node:child_process";
import { createHash, randomBytes, randomUUID } from "node:crypto";
import { existsSync, mkdtempSync, readFileSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { validateContract } from "../../../packages/contracts/src/index.ts";
import type { RootOwnerBinding, TerminalTarget, Uuid } from "../../../packages/contracts/src/index.ts";
import { bindTerminal } from "../../../packages/workspace-service/src/lifecycle/terminal.ts";
import { terminalResourceKey } from "../../../packages/workspace-service/src/operations/terminal.ts";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";

const fixturePath = fileURLToPath(new URL("./pipe-host-fixture.ts", import.meta.url));
const sha = "a".repeat(64);
const shaOther = "b".repeat(64);

interface Receipt {
    operationId: string;
    state: string;
    result?: { writeResult: string; writtenBytes?: number };
}

interface LogEntry {
    name: string;
    operationId: string;
    inputSequence: number;
    byteLength: number;
    writerLeaseEpoch: number;
}

interface Fixture {
    target: TerminalTarget;
    writer: { id: Uuid; epoch: number; clientId: Uuid };
    dispatch(input: unknown): Promise<unknown>;
    write(operationId: Uuid, sequence: number, text: string): Promise<Receipt>;
    log(): LogEntry[];
    close(): void;
}

async function startFixture(mode: string): Promise<Fixture> {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-terminal-input-"));
    const endpoint = `cd-f07-${randomUUID().slice(0, 8)}`;
    const launchKey = randomBytes(32).toString("hex");
    const logPath = join(directory, "exchanges.ndjson");
    const readyPath = join(directory, "ready");
    const child: ChildProcess = spawn(process.execPath,
        [fixturePath, endpoint, launchKey, mode, logPath, readyPath], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    let stderr = "";
    child.stderr?.on("data", chunk => { stderr += String(chunk); });
    for (let attempt = 0; attempt < 400 && !existsSync(readyPath); attempt++) await new Promise(resolve => setTimeout(resolve, 10));
    assert.ok(existsSync(readyPath), `pipe fixture did not start: ${stderr}`);

    const binding = validateContract("RootOwnerBinding", {
        rootId: randomUUID(), restoreGeneration: randomUUID(), ownerId: randomUUID(), ownerEpoch: randomUUID(),
        userSid: "S-1-5-21-9-9-9-1001", hostAuthorityId: randomUUID(), authorityEpoch: randomUUID(), rootClaimId: randomUUID(),
    }) as RootOwnerBinding;
    const store = WorkspaceStore.create(join(directory, "workspace.sqlite"),
        { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration });
    const target: TerminalTarget = { rootId: binding.rootId, restoreGeneration: binding.restoreGeneration,
        terminalId: randomUUID(), terminalGeneration: 1, processClaimId: randomUUID() };
    const writer = { id: randomUUID(), epoch: 1, clientId: randomUUID() };
    store.transaction(state => state.policies.push({ scopeId: "native-test", epoch: 1, grantVersion: 1,
        principals: ["fixture-operator"], allowedCapabilities: ["terminal.write"],
        allowedResourceKeys: [terminalResourceKey(target)], revokedSources: [], revokedCapabilities: [],
        canRead: true, canDispatch: true }));
    const terminal = bindTerminal({ endpoint, launchKey, target, writer, lastInputSequence: 0,
        resizeRevision: 0, inputFrozen: false, scopeId: "native-test", actor: "fixture-operator",
        grantVersion: 1, approvedEpoch: 1, definitionDigest: sha, configurationDigest: shaOther }, binding, store);

    const dispatch = (input: unknown) => terminal.dispatch(input);
    return {
        target, writer, dispatch,
        write: async (operationId, sequence, text) => {
            const bytes = Buffer.from(text, "utf8");
            return await dispatch({ name: "terminal.write", operationId, payload: { target,
                writerLeaseId: writer.id, writerLeaseEpoch: writer.epoch, inputSequence: sequence,
                bytesDigest: createHash("sha256").update(bytes).digest("hex"), bytesBase64: bytes.toString("base64") } }) as Receipt;
        },
        log: () => existsSync(logPath)
            ? readFileSync(logPath, "utf8").split("\n").filter(line => line.length > 0).map(line => JSON.parse(line) as LogEntry)
            : [],
        close: () => {
            terminal.dispose();
            store.close();
            child.kill();
            rmSync(directory, { recursive: true, force: true });
        },
    };
}

test("AP12.04 a committed write crosses a real named pipe once and a duplicate OperationId never resends", async t => {
    const fixture = await startFixture("written");
    t.after(() => fixture.close());
    const operationId = randomUUID();
    const receipt = await fixture.write(operationId, 1, "分析\n");
    assert.equal(receipt.state, "succeeded");
    assert.equal(receipt.result?.writeResult, "written");
    assert.equal(receipt.result?.writtenBytes, Buffer.byteLength("分析\n"));
    assert.equal(fixture.log().length, 1);
    assert.equal(fixture.log()[0].name, "terminal.write");
    assert.equal(fixture.log()[0].inputSequence, 1);

    const replay = await fixture.write(operationId, 1, "分析\n");
    assert.deepEqual(replay, receipt);
    assert.equal(fixture.log().length, 1);
    const status = await fixture.dispatch({ name: "terminal.status", operationId }) as Receipt;
    assert.deepEqual(status, receipt);

    const second = await fixture.write(randomUUID(), 2, "ok");
    assert.equal(second.state, "succeeded");
    assert.deepEqual(fixture.log().map(entry => entry.inputSequence), [1, 2]);
});

test("AP12.04 a stale lease or skipped sequence is rejected before any pipe exchange", async t => {
    const fixture = await startFixture("written");
    t.after(() => fixture.close());
    const bytes = Buffer.from("x", "utf8");
    await assert.rejects(fixture.dispatch({ name: "terminal.write", operationId: randomUUID(), payload: {
        target: fixture.target, writerLeaseId: randomUUID(), writerLeaseEpoch: fixture.writer.epoch,
        inputSequence: 1, bytesDigest: createHash("sha256").update(bytes).digest("hex"),
        bytesBase64: bytes.toString("base64") } }), { code: "WriterLeaseStale" });
    await assert.rejects(fixture.write(randomUUID(), 2, "x"), { code: "InputSequenceMismatch" });
    assert.equal(fixture.log().length, 0);

    const accepted = await fixture.write(randomUUID(), 1, "x");
    assert.equal(accepted.state, "succeeded");
    assert.equal(fixture.log().length, 1);
    const staleEpoch = await fixture.dispatch({ name: "terminal.write", operationId: randomUUID(), payload: {
        target: fixture.target, writerLeaseId: fixture.writer.id, writerLeaseEpoch: fixture.writer.epoch + 1,
        inputSequence: 2, bytesDigest: createHash("sha256").update(bytes).digest("hex"),
        bytesBase64: bytes.toString("base64") } }) as Receipt & { error?: { code: string } };
    assert.equal(staleEpoch.state, "failed");
    assert.equal(staleEpoch.error?.code, "PreviewStale");
    assert.equal(fixture.log().length, 1);
});

test("AP12.04 a partial write fails the receipt, freezes later sequences and replays the same failure", async t => {
    const fixture = await startFixture("partial");
    t.after(() => fixture.close());
    const operationId = randomUUID();
    const partial = await fixture.write(operationId, 1, "abcd");
    assert.equal(partial.state, "failed");
    assert.equal(partial.result?.writeResult, "partial");
    assert.equal(partial.result?.writtenBytes, 3);
    await assert.rejects(fixture.write(randomUUID(), 2, "z"), { code: "TerminalInputFrozen" });
    const replay = await fixture.write(operationId, 1, "abcd");
    assert.deepEqual(replay, partial);
    assert.equal(fixture.log().length, 1);
});

test("AP12.04 a dropped pipe leaves the write interrupted and reconcile queries it without resending", async t => {
    const fixture = await startFixture("close-once");
    t.after(() => fixture.close());
    const operationId = randomUUID();
    const interrupted = await fixture.write(operationId, 1, "zz");
    assert.equal(interrupted.state, "interrupted");
    assert.equal(interrupted.result?.writeResult, "unknown");
    assert.equal(fixture.log().length, 1);
    await assert.rejects(fixture.write(randomUUID(), 2, "z"), { code: "TerminalInputFrozen" });
    const duplicate = await fixture.write(operationId, 1, "zz");
    assert.deepEqual(duplicate, interrupted);
    assert.equal(fixture.log().length, 1);

    const reconciled = await fixture.dispatch({ name: "terminal.reconcileWrite", operationId });
    assert.deepEqual(reconciled, { writeResult: "written", writtenBytes: 2 });
    assert.deepEqual(fixture.log().map(entry => entry.name), ["terminal.write", "terminal.queryWrite"]);
    assert.equal(fixture.log()[1].operationId, operationId);

    const resumed = await fixture.write(randomUUID(), 2, "z");
    assert.equal(resumed.state, "succeeded");
    assert.deepEqual(fixture.log().map(entry => entry.name), ["terminal.write", "terminal.queryWrite", "terminal.write"]);
});
