import assert from "node:assert/strict";
import { fork, type ChildProcess } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { basename, join } from "node:path";
import { fileURLToPath } from "node:url";
import { test } from "node:test";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";
import { freezeRequest } from "../../../packages/workspace-service/src/operations/digests.ts";
import type { OperationRequest, StoreState } from "../../../packages/workspace-service/src/operations/types.ts";

const binding = { rootId: "11111111-1111-4111-8111-111111111111", restoreGeneration: "44444444-4444-4444-8444-444444444444" };
const operationId = "22222222-2222-4222-8222-222222222222";
const approvalId = "33333333-3333-4333-8333-333333333333";
const digest = "a".repeat(64);
const childFile = fileURLToPath(new URL("./counting-child.ts", import.meta.url));
function request(): OperationRequest {
    return { operationId, intent: { name: "counter.increment", parameters: { amount: 1 }, resourceKeys: ["fixture:counter"],
        definitionDigest: digest, configurationDigest: digest, preconditions: { document: 1 } }, authorizationBinding: { kind: "approval", approvalId } };
}

function fixture() {
    const directory = mkdtempSync(join(tmpdir(), "AgentLauncher-tests-operation-crash-"));
    const database = join(directory, "operations.db");
    writeFileSync(join(directory, "counter.txt"), "0");
    const store = WorkspaceStore.create(database, binding);
    store.transaction(state => {
        state.policies.push({ scopeId: "counter", epoch: 1, grantVersion: 1, principals: ["fixture-user"], revokedSources: [],
            revokedCapabilities: [], canRead: true, canDispatch: true, allowedCapabilities: ["counter.increment"], allowedResourceKeys: ["fixture:counter"] });
        state.approvals.push({ approvalId, operationId, intentDigest: freezeRequest(request()).intentDigest,
            resourceKeys: ["fixture:counter"], permissionSnapshot: { scopeId: "counter", epoch: 1 },
            expiresAtUtc: "2026-12-06T12:00:00.000Z", actor: "fixture-user", state: "approved" });
    });
    store.close();
    const children: ChildProcess[] = [];
    const observations: unknown[] = [{ kind: "request", request: request() }];
    async function start(crash = "none") {
        const env = { ...process.env };
        delete env.NODE_TEST_CONTEXT;
        const forkOptions = { execArgv: [], env, windowsHide: true, silent: true };
        const child = fork(childFile, [database, crash], forkOptions);
        children.push(child);
        let stderr = "";
        child.stderr!.on("data", data => { stderr = (stderr + data.toString()).slice(-16_384); });
        child.stdout!.resume();
        let nextId = 0;
        const pending = new Map<number, { resolve: (value: any) => void; reject: (error: Error) => void }>();
        const events = new Map<string, (() => void)[]>();
        const observed = new Set<string>();
        let readyResolve!: () => void;
        let readyReject!: (error: Error) => void;
        const ready = new Promise<void>((resolve, reject) => { readyResolve = resolve; readyReject = reject; });
        const exited = new Promise<number | null>(resolve => child.once("exit", (code) => {
            observations.push({ kind: "child-exit", crashPoint: crash, code });
            readyReject(new Error(`Fixture exited before ready: ${code}; ${stderr}`));
            for (const item of pending.values()) item.reject(new Error(`Fixture exited ${code}`));
            pending.clear();
            resolve(code);
        }));
        child.on("error", error => readyReject(error));
        child.on("message", (message: any) => {
            observations.push({ kind: "child-message", crashPoint: crash, message });
            if (message.event === "ready") readyResolve();
            if (message.event) {
                observed.add(message.event);
                for (const resolve of events.get(message.event) ?? []) resolve();
            }
            if (!message.id) return;
            const response = pending.get(message.id);
            pending.delete(message.id);
            if (message.error) response?.reject(Object.assign(new Error(message.error.message), { code: message.error.code }));
            else response?.resolve(message.value);
        });
        await ready;
        return {
            child, exited,
            call(command: string, args: Record<string, unknown> = {}): Promise<any> {
                const id = ++nextId;
                return new Promise((resolve, reject) => { pending.set(id, { resolve, reject }); child.send({ id, command, ...args }); });
            },
            event(name: string) {
                if (observed.has(name)) return Promise.resolve();
                return new Promise<void>(resolve => { events.set(name, [...events.get(name) ?? [], resolve]); });
            },
            async close() { await this.call("close"); assert.equal(await exited, 0); },
        };
    }
    return { directory, database, start, count: () => Number(readFileSync(join(directory, "counter.txt"), "utf8")),
        async dispose() {
            for (const child of children) {
                if (child.exitCode === null && child.signalCode === null) {
                    const exited = new Promise(resolve => child.once("exit", resolve));
                    child.kill();
                    await exited;
                }
            }
            if (process.env.CHIPDECK_OPERATIONS_EVIDENCE_DIR) {
                writeFileSync(join(process.env.CHIPDECK_OPERATIONS_EVIDENCE_DIR, basename(directory) + ".json"),
                    JSON.stringify({ kind: "isolated-counting-child", counter: Number(readFileSync(join(directory, "counter.txt"), "utf8")), observations }, null, 2) + "\n", { flag: "wx" });
            }
            rmSync(directory, { recursive: true, force: true });
        } };
}

test("AP02.05 concurrent clients share one durable side effect and receipt", { timeout: 30_000 }, async () => {
    const f = fixture();
    try {
        const client = await f.start();
        const receipts = await Promise.all([client.call("submit", { request: request() }), client.call("submit", { request: request() })]);
        assert.ok(receipts.every(value => value.operationId === operationId));
        const final = await client.call("status", { operationId });
        assert.equal(final.state, "succeeded");
        assert.equal(f.count(), 1);
        assert.deepEqual(await client.call("submit", { request: request() }), final);
        const state: StoreState = await client.call("snapshot");
        assert.equal(state.operations.length, 1);
        assert.equal(state.approvals.filter(item => item.state === "consumed").length, 1);
        assert.equal(state.holds.length, 0);
        await client.close();
    } finally { await f.dispose(); }
});

test("AP02.05 durable result survives reply loss and current definition removal", { timeout: 30_000 }, async () => {
    const f = fixture();
    try {
        const first = await f.start("after-commit-4");
        await assert.rejects(first.call("submit", { request: request() }), /exited/);
        assert.equal(await first.exited, 91);
        assert.equal(f.count(), 1);
        const resumed = await f.start();
        await resumed.call("advance-policy");
        await resumed.call("definition-removed");
        const receipt = await resumed.call("submit", { request: request() });
        assert.equal(receipt.state, "succeeded");
        assert.deepEqual(receipt.result, { count: 1 });
        assert.equal(f.count(), 1);
        const changed = request(); changed.intent.parameters = { amount: 2 };
        await assert.rejects(resumed.call("submit", { request: changed }), error => (error as { code?: string }).code === "OperationConflict");
        await resumed.close();
    } finally { await f.dispose(); }
});

for (const point of ["before-commit-1", "after-commit-1", "after-commit-2", "after-commit-3", "after-effect"]) {
    test(`AP16.02 crash recovery preserves no-replay boundary at ${point}`, { timeout: 30_000 }, async () => {
        const f = fixture();
        try {
            const child = await f.start(point);
            await assert.rejects(child.call("submit", { request: request() }), /exited/);
            assert.equal(await child.exited, point === "after-effect" ? 92 : 91);
            assert.equal(f.count(), point === "after-effect" ? 1 : 0);
            const resumed = await f.start();
            const state: StoreState = await resumed.call("snapshot");
            if (point === "before-commit-1") {
                assert.equal(state.operations.length, 0);
                assert.equal(state.approvals[0].state, "approved");
            } else {
                const old = await resumed.call("submit", { request: request() });
                if (["after-commit-3", "after-effect"].includes(point)) {
                    assert.equal(old.state, "interrupted");
                    assert.equal(state.operations[0].phase, "effect-unknown");
                    assert.equal(state.holds.length, 1);
                    assert.equal(state.approvals[0].state, "consumed");
                    const fresh = request();
                    fresh.operationId = "44444444-4444-4444-8444-444444444444";
                    fresh.authorizationBinding = { kind: "scope-grant", scopeId: "counter", grantVersion: 1, approvedEpoch: 1 };
                    try {
                        const blocked = await resumed.call("submit", { request: fresh });
                        assert.equal(blocked.state, "failed");
                        assert.equal(blocked.error.code, "ResourceBusy");
                    } catch (error) { assert.equal((error as { code?: string }).code, "ResourceBusy"); }
                } else {
                    assert.equal(state.approvals[0].state, "approved");
                    assert.equal(state.holds.length, 0);
                    assert.notEqual(old.state, "succeeded");
                }
            }
            assert.equal(f.count(), point === "after-effect" ? 1 : 0);
            await resumed.close();
        } finally { await f.dispose(); }
    });
}

test("AP19.06 revocation wins before dispatch admission across clients", { timeout: 30_000 }, async () => {
    const f = fixture();
    try {
        const client = await f.start();
        await client.call("block-admission");
        const submit = client.call("submit", { request: request() });
        await client.event("admission-waiting");
        await client.call("revoke");
        await client.call("release-admission");
        const receipt = await submit;
        assert.equal(receipt.state, "failed");
        assert.equal(receipt.error.code, "PermissionDenied");
        assert.equal(f.count(), 0);
        const state: StoreState = await client.call("snapshot");
        assert.equal(state.operations[0].dispatchDecision?.allow, false);
        assert.notEqual(state.approvals[0].state, "consumed");
        await client.close();
    } finally { await f.dispose(); }
});
