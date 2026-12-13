// S01 配置核心：草稿契约、执行摘要、引用解析、CAS、原子持久化与能力证据记录。
// 发布/回滚/角色绑定与真实探测编排尚未实现，不得在此伪造通过。

import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import type {
    ModelCapabilityCandidate, ModelConfigurationDraftRequest, ModelIdentityDraft, ModelParameterProfileDraft, ModelProviderDraft,
} from "../../../packages/contracts/src/models.ts";
import type { ImmutableReference } from "../../../packages/contracts/src/operations.ts";
import { ModelConfigurationStore, validateCapabilityCandidate, validateDraftRequest } from "../../../packages/model-router/src/index.ts";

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

function capability(configurationId: string, executionSubject: string, overrides: Partial<ModelCapabilityCandidate> = {}): ModelCapabilityCandidate {
    return {
        configurationId,
        executionSubject,
        features: {
            text: {
                support: "supported",
                declaredEvidenceRefs: [ref(10, "b".repeat(64))],
                measuredEvidenceRefs: [],
                reportedEvidenceRefs: [],
            },
        },
        inputModalities: ["text"],
        outputModalities: ["text"],
        ...overrides,
    };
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

    for (const endpointBase of [
        "https://example.test/v1?api_key=sk-test",
        "https://example.test/v1?key=sk-test",
        "https://example.test/v1?access_token=sk-test",
        "https://example.test/v1?client_secret=sk-test",
        "https://example.test/v1?authToken=sk-test",
    ]) {
        const keyQuery = validateDraftRequest(draft({ provider: { ...provider, endpointBase } }));
        assert.equal(keyQuery.ok, false);
        assert.ok(keyQuery.issues.some(entry => entry.path === "provider.endpointBase"));
    }

    for (const endpointBase of [
        "https://example.test/v1?alt=sse",
        "https://example.test/v1?tokenizer=fixture",
        "https://example.test/v1?monkey=fixture",
    ]) {
        const benignQuery = validateDraftRequest(draft({ provider: { ...provider, endpointBase } }));
        assert.equal(benignQuery.ok, true);
    }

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

test("S01 capability evidence binds the revision subject and records idempotently", t => {
    const { store } = fixture(t);
    const model = store();
    const created = model.saveDraft(draft());
    const candidate = capability(created.id, created.executionSubject);
    const recorded = model.recordCapability(candidate);
    assert.equal(recorded.executionSubject, created.executionSubject);
    assert.deepEqual(recorded.configurationRef, { id: created.id, version: "1", digest: created.digest });
    assert.deepEqual(recorded.providerRef, created.providerRef);
    assert.deepEqual(recorded.parametersRef, created.parametersRef);
    assert.equal(recorded.modelIdentity.requestModelId, "fixture-model");
    assert.match(recorded.digest, /^[0-9a-f]{64}$/u);
    assert.equal(recorded.testedExecutionSubjectRef, undefined, "仅声明证据不得伪造探测主体");

    const repeated = model.recordCapability(candidate);
    assert.equal(repeated.id, recorded.id);
    assert.equal(model.capabilities(created.id).length, 1);
    assert.equal(store().capabilities(created.id).length, 1, "证据需要跨实例持久化");
    assert.equal(model.capabilitySummary(created.id)[0]?.measured, false, "声明支持不得显示为实测");

    assert.throws(
        () => model.recordCapability({ ...candidate, executionSubject: "c".repeat(64) }),
        (error: unknown) => (error as { code?: string }).code === "ModelSourceBindingMismatch",
    );
});

test("S01 capability summary marks expired evidence and never leaks across subjects", t => {
    const { store } = fixture(t);
    const model = store();
    const created = model.saveDraft(draft());
    const measured = capability(created.id, created.executionSubject, {
        features: {
            text: {
                support: "supported",
                declaredEvidenceRefs: [],
                measuredEvidenceRefs: [ref(11, "d".repeat(64))],
                reportedEvidenceRefs: [],
                testedAt: "2026-12-09T00:00:00.000Z",
                expiresAt: "2026-12-10T00:00:00.000Z",
            },
            "parallel-tool-calls": {
                support: "unverified",
                declaredEvidenceRefs: [],
                measuredEvidenceRefs: [],
                reportedEvidenceRefs: [],
            },
        },
        contextWindow: 131072,
        maxOutputTokens: 8192,
    });
    const recorded = model.recordCapability(measured);
    assert.equal(recorded.contextWindow, 131072);
    assert.equal(recorded.maxOutputTokens, 8192);
    assert.deepEqual(recorded.testedExecutionSubjectRef, {
        id: created.id, version: "1", digest: created.executionSubject,
    });

    const summary = model.capabilitySummary(created.id);
    const text = summary.find(entry => entry.feature === "text");
    assert.equal(text?.support, "supported");
    assert.equal(text?.measured, true);
    assert.equal(text?.stale, true, "过期实测不得显示为当前支持");
    const tools = summary.find(entry => entry.feature === "parallel-tool-calls");
    assert.equal(tools?.support, "unverified");
    assert.equal(tools?.measured, false);
    assert.equal(tools?.stale, false);

    const next = model.saveDraft(draft({ configurationId: created.id, expectedRevision: 1, parameters: parameters(0.9) }));
    assert.equal(next.revision, 2);
    assert.deepEqual(model.capabilities(created.id), []);
    assert.equal(model.capabilities(created.id, 1).length, 1);
    assert.deepEqual(model.capabilitySummary(created.id), []);
});

test("S01 request capabilities only accept measured current evidence", t => {
    const { store } = fixture(t);
    const model = store();
    const created = model.saveDraft(draft());
    assert.deepEqual(model.requestCapabilities(created.id), {
        text: "unverified", imageInput: "unverified", tools: "unverified",
        parallelToolCalls: "unverified", streaming: "unverified",
    });

    model.recordCapability(capability(created.id, created.executionSubject));
    assert.equal(model.requestCapabilities(created.id).text, "unverified", "仅声明支持不能准入");

    model.recordCapability(capability(created.id, created.executionSubject, {
        features: {
            text: {
                support: "supported",
                declaredEvidenceRefs: [],
                measuredEvidenceRefs: [ref(14, "f".repeat(64))],
                reportedEvidenceRefs: [],
                testedAt: "2026-12-10T00:00:00.000Z",
                expiresAt: "2026-12-11T00:00:00.000Z",
            },
        },
    }));
    assert.equal(model.requestCapabilities(created.id).text, "supported");

    model.recordCapability(capability(created.id, created.executionSubject, {
        features: {
            text: {
                support: "supported",
                declaredEvidenceRefs: [],
                measuredEvidenceRefs: [ref(15, "f".repeat(64))],
                reportedEvidenceRefs: [],
                testedAt: "2026-12-09T00:00:00.000Z",
                expiresAt: "2026-12-10T00:00:00.000Z",
            },
            tools: {
                support: "unsupported",
                declaredEvidenceRefs: [],
                measuredEvidenceRefs: [],
                reportedEvidenceRefs: [],
            },
        },
    }));
    const after = model.requestCapabilities(created.id);
    assert.equal(after.text, "unverified", "过期实测不得继续准入");
    assert.equal(after.tools, "unsupported");
});

test("S01 capability candidates reject unevidenced support and inconsistent evidence", () => {
    const configurationId = "00000000-0000-4000-8000-000000000101";
    const subject = "a".repeat(64);
    const noEvidence = validateCapabilityCandidate(capability(configurationId, subject, {
        features: {
            text: {
                support: "supported",
                declaredEvidenceRefs: [],
                measuredEvidenceRefs: [],
                reportedEvidenceRefs: [],
            },
        },
    }));
    assert.equal(noEvidence.ok, false);
    assert.ok(noEvidence.issues.some(entry => entry.path === "features.text"));

    const measuredWithoutTest = validateCapabilityCandidate(capability(configurationId, subject, {
        features: {
            text: {
                support: "supported",
                declaredEvidenceRefs: [],
                measuredEvidenceRefs: [ref(12, "e".repeat(64))],
                reportedEvidenceRefs: [],
            },
        },
    }));
    assert.equal(measuredWithoutTest.ok, false);
    assert.ok(measuredWithoutTest.issues.some(entry => entry.path === "features.text.testedAt"));

    const reversed = validateCapabilityCandidate(capability(configurationId, subject, {
        features: {
            text: {
                support: "supported",
                declaredEvidenceRefs: [],
                measuredEvidenceRefs: [],
                reportedEvidenceRefs: [],
                testedAt: "2026-12-10T00:00:00.000Z",
                expiresAt: "2026-12-09T00:00:00.000Z",
            },
        },
    }));
    assert.equal(reversed.ok, false);
    assert.ok(reversed.issues.some(entry => entry.path === "features.text.expiresAt"));

    const unknownFeature = validateCapabilityCandidate(capability(configurationId, subject, {
        features: {
            Telepathy: {
                support: "supported",
                declaredEvidenceRefs: [ref(13)],
                measuredEvidenceRefs: [],
                reportedEvidenceRefs: [],
            },
        } as never,
    }));
    assert.equal(unknownFeature.ok, false);
    assert.ok(unknownFeature.issues.some(entry => entry.path === "features.Telepathy"));

    const emptyModalities = validateCapabilityCandidate(capability(configurationId, subject, { inputModalities: [] }));
    assert.equal(emptyModalities.ok, false);

    const unknownField = validateCapabilityCandidate({ ...capability(configurationId, subject), endpoint: "x" });
    assert.equal(unknownField.ok, false);
    assert.ok(unknownField.issues.some(entry => entry.path === "endpoint"));
});
