// S01 配置核心：草稿契约、执行摘要、引用解析、CAS 与原子持久化。
// 只覆盖本地结构校验；发布/回滚/角色绑定与能力证据尚未实现，不得在此伪造通过。

import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import type {
    ModelConfigurationDraftRequest, ModelIdentityDraft, ModelParameterProfileDraft, ModelProviderDraft,
} from "../../../packages/contracts/src/models.ts";
import type { ImmutableReference } from "../../../packages/contracts/src/operations.ts";
import { ModelConfigurationStore, validateDraftRequest } from "../../../packages/model-router/src/index.ts";

const ref = (suffix: number, digest = "a".repeat(64)): ImmutableReference => ({
    id: `00000000-0000-4000-8000-${String(suffix).padStart(12, "0")}`,
    version: "1",
    digest,
});

const provider: ModelProviderDraft = {
    displayName: "本地协议夹具",
    protocol: "openai-chat",
    endpointBase: "http://127.0.0.1:9/v1",
    adapterRef: ref(1),
    accountIdentityRef: ref(2),
    networkProfileRef: ref(3),
};

const identity = (alias = "主模型"): ModelIdentityDraft => ({
    alias,
    requestModelId: "fixture-model",
    version: { kind: "moving-alias" },
    catalogSnapshotRef: ref(4),
    capabilityRef: ref(5),
    tokenizerRef: ref(6),
});

const parameters = (temperature: number): ModelParameterProfileDraft => ({
    schemaRef: ref(7),
    clientContextLimit: { mode: "inherit" },
    maxOutputTokens: { mode: "explicit", value: 2048 },
    reasoning: { mode: "omit" },
    temperature: { mode: "explicit", value: temperature },
    topP: { mode: "inherit" },
    stream: { mode: "explicit", value: true },
    toolChoice: { mode: "omit" },
    parallelToolCalls: { mode: "inherit" },
    inputModalities: { mode: "explicit", value: ["text"] },
    seed: { mode: "omit" },
    adapterOptions: { responseFormat: { mode: "explicit", value: "text" } },
});

function draft(overrides: Partial<ModelConfigurationDraftRequest> = {}): ModelConfigurationDraftRequest {
    return { expectedRevision: 0, provider, model: identity(), parameters: parameters(0.2), ...overrides };
}

function fixture(t: TestContext) {
    const directory = mkdtempSync(join(tmpdir(), "AgentLauncher-model-config-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    let counter = 100;
    let clock = 0;
    const store = () => new ModelConfigurationStore({
        directory,
        idFactory: () => `00000000-0000-4000-8000-${String(counter++).padStart(12, "0")}`,
        now: () => new Date(Date.UTC(2026, 11, 10, 0, 0, clock++)).toISOString(),
    });
    return { directory, store };
}

test("S01 configuration draft freezes the execution subject without display fields", t => {
    const { store } = fixture(t);
    const model = store();

    const created = model.saveDraft(draft());
    assert.equal(created.revision, 1);
    assert.equal(created.status, "draft");
    assert.match(created.digest, /^[0-9a-f]{64}$/u);
    const validation = model.validate(draft());
    assert.equal(validation.ok, true);
    assert.equal(validation.executionSubject, created.executionSubject);

    const renamed = model.saveDraft(draft({
        configurationId: created.id,
        expectedRevision: 1,
        model: identity("显示别名"),
    }));
    assert.equal(renamed.revision, 2);
    assert.equal(renamed.executionSubject, created.executionSubject);
    assert.notEqual(renamed.digest, created.digest);
    assert.deepEqual(renamed.previousRef, { id: created.id, version: "1", digest: created.digest });

    const retuned = model.saveDraft(draft({
        configurationId: created.id,
        expectedRevision: 2,
        parameters: parameters(0.7),
    }));
    assert.equal(retuned.revision, 3);
    assert.notEqual(retuned.executionSubject, created.executionSubject);
});

test("S01 configuration draft rejects unknown fields, secrets and invalid settings", () => {
    const unknown = validateDraftRequest({ ...draft(), note: "x" });
    assert.equal(unknown.ok, false);
    assert.ok(unknown.issues.some(entry => entry.path === "note"));

    const secret = validateDraftRequest(draft({
        parameters: {
            ...parameters(0.2),
            adapterOptions: { apiKey: { mode: "explicit", value: "sk-test" } },
        },
    }));
    assert.equal(secret.ok, false);
    assert.ok(secret.issues.some(entry => entry.path.includes("apiKey")));

    const endpoint = validateDraftRequest(draft({
        provider: { ...provider, endpointBase: "https://user:pass@example.test/v1" },
    }));
    assert.equal(endpoint.ok, false);
    assert.ok(endpoint.issues.some(entry => entry.path === "provider.endpointBase"));

    const mode = validateDraftRequest(draft({
        parameters: { ...parameters(0.2), stream: { mode: "auto" } as never },
    }));
    assert.equal(mode.ok, false);
    assert.ok(mode.issues.some(entry => entry.path === "parameters.stream.mode"));

    const range = validateDraftRequest(draft({
        parameters: parameters(2.5),
    }));
    assert.equal(range.ok, false);
    assert.ok(range.issues.some(entry => entry.path === "parameters.temperature.value"));
});

test("S01 reference-only drafts reuse immutable provider and parameter records", t => {
    const { store } = fixture(t);
    const model = store();
    const source = model.saveDraft(draft());
    const providerRecord = model.inspectProvider(source.providerRef);
    const parameterRecord = model.inspectParameters(source.parametersRef);
    assert.deepEqual(providerRecord.displayName, provider.displayName);
    assert.equal(parameterRecord.revision, 1);

    const referencing = draft({ provider: source.providerRef, parameters: source.parametersRef });
    const validation = model.validate(referencing);
    assert.equal(validation.ok, true);
    assert.equal(validation.executionSubject, source.executionSubject);
    const second = model.saveDraft(referencing);
    assert.equal(second.executionSubject, source.executionSubject);
    assert.deepEqual(second.providerRef, source.providerRef);
});

test("S01 stale revisions and unknown references fail without writing", t => {
    const { directory, store } = fixture(t);
    const model = store();
    const created = model.saveDraft(draft());
    assert.throws(
        () => model.saveDraft(draft({ configurationId: created.id, expectedRevision: 0 })),
        (error: unknown) => (error as { code?: string }).code === "PreviewStale",
    );

    const dangling = draft({ provider: ref(99), expectedRevision: 0 });
    const validation = model.validate(dangling);
    assert.equal(validation.ok, false);
    assert.ok(validation.issues.some(entry => entry.path === "provider"));
    assert.throws(
        () => model.saveDraft(dangling),
        (error: unknown) => (error as { code?: string }).code === "InvalidInput",
    );

    const reopened = new ModelConfigurationStore({ directory });
    assert.equal(reopened.list().items.length, 1);
    assert.equal(reopened.inspect(created.id).revision, 1);
});

test("S01 configuration pages and corrupt state stay explicit", t => {
    const { directory, store } = fixture(t);
    const model = store();
    for (let index = 0; index < 3; index++) model.saveDraft(draft());
    const first = model.list({ limit: 2 });
    assert.equal(first.items.length, 2);
    assert.ok(first.nextCursor);
    const second = model.list({ limit: 2, cursor: first.nextCursor });
    assert.equal(second.items.length, 1);
    assert.equal(second.nextCursor, undefined);
    assert.throws(() => model.list({ limit: 0 }), (error: unknown) => (error as { code?: string }).code === "InvalidInput");

    const statePath = join(directory, "model-configuration.json");
    const state = JSON.parse(readFileSync(statePath, "utf8")) as { payload: { schemaVersion: number } };
    state.payload.schemaVersion = 2;
    writeFileSync(statePath, JSON.stringify(state), "utf8");
    assert.throws(
        () => new ModelConfigurationStore({ directory }),
        (error: unknown) => (error as { code?: string }).code === "StateCorrupt",
    );
});
