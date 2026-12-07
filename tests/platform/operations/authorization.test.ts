import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { WorkspaceStore } from "../../../packages/workspace-service/src/store.ts";
import { OperationDispatcher, type DispatcherOptions } from "../../../packages/workspace-service/src/operations/dispatcher.ts";
import { freezeOperationRequest } from "../../../packages/workspace-service/src/operations/digests.ts";
import type { CurrentCredential, OperationIntent, OperationRequest, PermissionScope } from "../../../packages/workspace-service/src/operations/types.ts";

const at = "2026-12-05T12:00:00.000Z";
const sha = "a".repeat(64);
const context = {
    binding: { rootId: "22ea1785-c6ed-4398-89e7-a35a87aba46c", restoreGeneration: "44444444-4444-4444-8444-444444444444" },
    scopeId: "counter-session", actor: "fixture-user",
};
const definition: OperationIntent = {
    name: "counter.increment", parameters: { count: 1 }, resourceKeys: ["counter:1", "counter:2"],
    definitionDigest: sha, configurationDigest: sha, preconditions: { document: 3 },
    credential: {
        id: "fixture-account", provider: "fixture", principalIdentity: "account-a", bindingRevision: 2,
        scope: ["counter.read", "counter.write"], storeKind: "fixture",
    },
};

function request(binding: "approval" | "scope-grant" = "approval"): OperationRequest {
    return {
        operationId: randomUUID(), intent: structuredClone(definition),
        authorizationBinding: binding === "approval" ? { kind: "approval", approvalId: randomUUID() } :
            { kind: "scope-grant", scopeId: context.scopeId, grantVersion: 1, approvedEpoch: 1 },
    };
}

function fixture(t: TestContext, overrides: Partial<DispatcherOptions> = {}) {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-f05-authorization-"));
    const database = join(directory, "workspace.sqlite");
    const store = WorkspaceStore.create(database, context.binding);
    t.after(() => {
        store.close();
        rmSync(directory, { recursive: true, force: true });
    });
    store.transaction(state => {
        state.policies.push({
            scopeId: context.scopeId, epoch: 1, grantVersion: 1, principals: [context.actor],
            allowedCapabilities: [definition.name, "counter-use"],
            allowedResourceKeys: ["counter:1", "counter:2", "counter:3"],
            revokedCapabilities: [], revokedSources: [], canRead: true, canDispatch: true,
        });
        state.credentials.push({ ...structuredClone(definition.credential!), secretVersion: 1, valid: true });
    });
    let effects = 0;
    let resolutions = 0;
    // The adapter projects its own current definition; it never copies the submitted intent.
    const trusted = structuredClone(definition);
    const dispatcher = new OperationDispatcher(store, {
        now: () => at,
        checkCurrent: () => { resolutions++; return trusted; },
        effect: input => ({ operationId: input.operationId, state: "succeeded", result: { count: ++effects } }),
        ...overrides,
    });
    function approve(input: OperationRequest): void {
        const binding = input.authorizationBinding;
        if (binding.kind !== "approval") return;
        const frozen = freezeOperationRequest(input);
        store.transaction(state => state.approvals.push({
            approvalId: binding.approvalId, operationId: input.operationId, intentDigest: frozen.intentDigest,
            resourceKeys: frozen.intent.resourceKeys, permissionSnapshot: { scopeId: context.scopeId, epoch: 1 },
            expiresAtUtc: "2026-12-05T12:01:00.000Z", actor: context.actor, state: "approved",
        }));
    }
    async function denied(input: OperationRequest, errorCode: string): Promise<void> {
        approve(input);
        const receipt = await dispatcher.submit(context, input);
        assert.equal(receipt.state, "failed");
        assert.equal(receipt.error?.code, errorCode);
        assert.equal(effects, 0);
        const state = store.read();
        const record = state.operations.find(item => item.request.operationId === input.operationId)!;
        assert.equal(record.dispatchDecision?.allow, false);
        assert.deepEqual(record.history.map(entry => entry.kind), ["prepared", "authorized", "result"]);
        assert.deepEqual(state.holds, []);
        assert.ok(state.approvals.every(item => item.state === "approved"));
    }
    return { store, database, trusted, dispatcher, approve, denied, effects: () => effects, resolutions: () => resolutions };
}

test("F05 grant and approval require affirmative operation and resource permissions", async t => {
    const exclusions: Array<{ name: string; change: (policy: PermissionScope) => void }> = [
        { name: "operation", change: policy => { policy.allowedCapabilities = ["counter-use"]; } },
        { name: "resource", change: policy => { policy.allowedResourceKeys = ["counter:1"]; } },
    ];
    for (const exclusion of exclusions) {
        const subject = fixture(t);
        subject.store.transaction(state => exclusion.change(state.policies[0]));
        for (const binding of ["scope-grant", "approval"] as const) {
            await subject.denied(request(binding), "PermissionDenied");
        }
        assert.equal(subject.resolutions(), 0, exclusion.name + " must be rejected before definition lookup");
    }
});

test("F05 trusted resources reject omission replacement and surplus before approval consumption", async t => {
    const subject = fixture(t);
    for (const resourceKeys of [[], ["counter:1"], ["counter:1", "counter:3"], ["counter:1", "counter:2", "counter:3"]]) {
        for (const binding of ["scope-grant", "approval"] as const) {
            const input = request(binding);
            input.intent.resourceKeys = resourceKeys;
            await subject.denied(input, "PreviewStale");
        }
    }
});

test("F05 trusted credential binding rejects missing replaced and unexpected credentials", async t => {
    const subject = fixture(t);
    const replacements = [
        undefined,
        { ...definition.credential!, id: "other-ref" },
        { ...definition.credential!, provider: "other-provider" },
        { ...definition.credential!, principalIdentity: "account-b" },
        { ...definition.credential!, bindingRevision: 3 },
        { ...definition.credential!, scope: ["counter.read"] },
        { ...definition.credential!, storeKind: "other-store" },
    ];
    for (const credential of replacements) {
        for (const binding of ["scope-grant", "approval"] as const) {
            const input = request(binding);
            if (credential) input.intent.credential = structuredClone(credential);
            else delete input.intent.credential;
            await subject.denied(input, "CredentialRebindRequired");
        }
    }
    delete subject.trusted.credential;
    for (const binding of ["scope-grant", "approval"] as const) {
        await subject.denied(request(binding), "CredentialRebindRequired");
    }
});

test("F05 dispatch compares the live credential store after the preview binding passes", async t => {
    const changes: Array<{ change?: Partial<CurrentCredential>; code: string }> = [
        { code: "CredentialExpired" },
        { change: { valid: false }, code: "CredentialExpired" },
        { change: { provider: "other-provider" }, code: "CredentialRebindRequired" },
        { change: { principalIdentity: "account-b" }, code: "CredentialRebindRequired" },
        { change: { bindingRevision: 3 }, code: "CredentialRebindRequired" },
        { change: { scope: ["counter.read"] }, code: "CredentialRebindRequired" },
        { change: { storeKind: "other-store" }, code: "CredentialRebindRequired" },
    ];
    for (const scenario of changes) {
        const subject = fixture(t, {
            beforeAdmission: () => subject.store.transaction(state => {
                if (scenario.change) Object.assign(state.credentials[0], scenario.change);
                else state.credentials = [];
            }),
        });
        for (const binding of ["scope-grant", "approval"] as const) {
            await subject.denied(request(binding), scenario.code);
        }
        assert.equal(subject.resolutions(), 2);
        assert.ok(subject.store.read().operations.every(record => record.dispatchDecision?.usedSecretVersion === undefined));
    }
});

test("F05 reordered resources and refreshed secret execute once and historical replay survives restart", async t => {
    const subject = fixture(t, {
        beforeAdmission: () => subject.store.transaction(state => { state.credentials[0].secretVersion = 9; }),
    });
    const input = request();
    input.intent.resourceKeys.reverse();
    input.intent.credential!.scope.reverse();
    const frozen = freezeOperationRequest(input);
    subject.trusted.resourceKeys.reverse();
    subject.trusted.credential!.scope.reverse();
    subject.approve(input);
    const receipt = await subject.dispatcher.submit(context, input);
    assert.equal(receipt.state, "succeeded");
    assert.equal(subject.effects(), 1);
    const record = subject.store.read().operations[0];
    assert.equal(record.dispatchDecision?.usedSecretVersion, 9);
    assert.equal(record.request.requestDigest, frozen.requestDigest);
    assert.equal(record.request.intentDigest, frozen.intentDigest);
    assert.deepEqual(record.request.intent.credential, frozen.intent.credential);
    assert.equal(subject.store.read().approvals[0].state, "consumed");
    subject.store.close();

    const reopened = WorkspaceStore.open(subject.database, context.binding);
    try {
        reopened.transaction(state => {
            const policy = state.policies[0];
            policy.epoch++;
            policy.grantVersion++;
            policy.canDispatch = false;
            policy.allowedCapabilities = [];
            policy.allowedResourceKeys = [];
            state.credentials = [];
        });
        const recovery = new OperationDispatcher(reopened, {
            now: () => at,
            checkCurrent: () => assert.fail("historical replay resolved a removed definition"),
            effect: () => assert.fail("historical replay dispatched a second effect"),
        });
        assert.deepEqual(await recovery.submit({ ...context, source: "other-transport" }, frozen), receipt);
        assert.deepEqual(recovery.status(context, input.operationId), receipt);
        const changed = structuredClone(input);
        changed.intent.parameters = { count: 2 };
        await assert.rejects(recovery.submit(context, changed), { code: "OperationConflict" });
        reopened.transaction(state => { state.policies[0].canRead = false; });
        await assert.rejects(recovery.submit(context, frozen), { code: "PermissionDenied" });
        assert.throws(() => recovery.status(context, input.operationId), { code: "PermissionDenied" });
        assert.equal(subject.effects(), 1);
        assert.equal(reopened.read().operations.length, 1);
        assert.equal(reopened.read().approvals[0].state, "consumed");
    } finally {
        reopened.close();
    }
});

test("F05 recovery control retains resource bounds while a revoked business action can be settled", async t => {
    const subject = fixture(t, {
        effect: () => { throw new Error("fixture result unavailable"); },
        verifyEvidence: (_, evidence) => evidence === sha ? "completed" : undefined,
    });
    const input = request();
    subject.approve(input);
    const receipt = await subject.dispatcher.submit(context, input);
    assert.equal(receipt.state, "interrupted");
    subject.dispatcher.revoke({ scopeId: context.scopeId, revokedSources: [], revokedCapabilities: [definition.name] });
    subject.store.transaction(state => { state.policies[0].allowedResourceKeys = ["counter:1"]; });
    assert.throws(() => subject.dispatcher.verify(context, input.operationId, sha), { code: "PermissionDenied" });
    assert.equal(subject.store.read().holds.length, 2);
    subject.store.transaction(state => { state.policies[0].allowedResourceKeys.push("counter:2"); });
    assert.deepEqual(subject.dispatcher.verify(context, input.operationId, sha), receipt);
    assert.deepEqual(subject.store.read().holds, []);
    assert.equal(subject.store.read().operations[0].history.at(-1)?.kind, "verified");
});
