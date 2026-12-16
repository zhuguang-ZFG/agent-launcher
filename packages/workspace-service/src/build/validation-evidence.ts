import {
    BuildValidationError,
    deepFreeze,
    digestOf,
    expectPinnedString,
    expectRecord,
    expectSha256,
    expectVersion,
    fail,
} from "./common.ts";

/**
 * Pure validation-evidence admission (E03).
 *
 * No process execution, IO, or clock access: a candidate evidence record is
 * normalized, bound to a frozen subject/build/plan/environment/runner/method
 * and to current artifact manifests, and either admitted (all required
 * methods/assertions passed with complete raw results) or blocked with
 * deterministic issue codes. Unknown/missing input proof is always
 * `insufficient-evidence` (never passed); model self-reports cannot admit.
 */

export type ValidationMethodKind =
    | "compile-only"
    | "static-analysis"
    | "test-execution"
    | "host-execution"
    | "hardware-execution";

export type AssertionOutcome = "passed" | "failed" | "skipped" | "blocked" | "not-run";
export type InputProofState = "sealed" | "unknown" | "missing";

export interface ValidationMethodRef {
    readonly id: string;
    readonly version: string;
    readonly kind: ValidationMethodKind;
    readonly executionRequired: boolean;
}

export interface InputProof {
    readonly state: InputProofState;
    /** Required when state is "sealed". */
    readonly inputManifestDigest?: string;
    readonly sourceManifestDigest?: string;
}

export interface AssertionResult {
    readonly assertionId: string;
    readonly outcome: AssertionOutcome;
}

export interface RawTestCounts {
    readonly discovered: number;
    readonly passed: number;
    readonly failed: number;
    readonly skipped: number;
    readonly blocked: number;
    readonly notRun: number;
}

export interface ProducedArtifactRef {
    readonly manifestRef: string;
    readonly manifestDigest: string;
}

export interface ValidationEvidence {
    readonly subjectId?: string;
    readonly sourceRevision?: string;
    readonly finalSourceManifestDigest: string;
    readonly buildResultRef: string;
    readonly buildSourceDigest: string;
    readonly planInputSnapshotSourceDigest: string;
    readonly inputManifestDigest: string;
    readonly inputProof: InputProof;
    readonly environmentDigest: string;
    readonly runnerRef: string;
    readonly runnerVersion: string;
    readonly method: ValidationMethodRef;
    readonly requiredAssertionIds: readonly string[];
    readonly assertionResults: readonly AssertionResult[];
    readonly testCounts?: RawTestCounts;
    readonly executed: boolean;
    readonly exitCode?: number;
    readonly producedArtifacts: readonly ProducedArtifactRef[];
}

export type AdmissionReasonCode =
    | "insufficient-evidence"
    | "source-digest-mismatch"
    | "stale-evidence"
    | "stale-artifact"
    | "missing-artifact"
    | "environment-mismatch"
    | "runner-mismatch"
    | "method-mismatch"
    | "compile-only-not-sufficient"
    | "exit-nonzero"
    | "zero-tests"
    | "test-failed"
    | "required-assertion-failed"
    | "required-assertion-skipped"
    | "required-assertion-blocked"
    | "required-assertion-not-run"
    | "required-assertion-missing"
    | "invalid-evidence";

export interface AdmissionIssue {
    readonly code: AdmissionReasonCode;
    readonly field: string;
    readonly message: string;
    readonly assertionId?: string;
}

export interface ValidationAdmissionContext {
    /** Frozen subject this evidence must bind to. */
    readonly subjectId?: string;
    readonly sourceRevision?: string;
    readonly finalSourceManifestDigest: string;
    readonly buildSourceDigest?: string;
    readonly planInputSnapshotSourceDigest?: string;
    readonly inputManifestDigest?: string;
    readonly environmentDigest?: string;
    readonly runnerRef?: string;
    readonly runnerVersion?: string;
    readonly methodId?: string;
    readonly methodVersion?: string;
    readonly executionRequired?: boolean;
    readonly requiredAssertionIds?: readonly string[];
    /** Artifacts that must have been produced with exactly these digests. */
    readonly requiredArtifacts?: readonly ProducedArtifactRef[];
    /** Current artifact manifests; produced artifacts must still match them. */
    readonly currentArtifacts?: readonly ProducedArtifactRef[];
}

export interface ValidationAdmission {
    readonly status: "admitted" | "blocked";
    /** "passed" only when admitted; unknown input proof yields "insufficient-evidence". */
    readonly verdict: "passed" | "blocked" | "insufficient-evidence";
    readonly reasonCode: AdmissionReasonCode | null;
    readonly issues: readonly AdmissionIssue[];
    /** Deterministic digest of the normalized evidence; null when structurally invalid. */
    readonly evidenceDigest: string | null;
    readonly evidence: ValidationEvidence | null;
    readonly passedAssertionIds: readonly string[];
    readonly automaticUseEligible: boolean;
}

const METHOD_KINDS: readonly ValidationMethodKind[] = [
    "compile-only",
    "static-analysis",
    "test-execution",
    "host-execution",
    "hardware-execution",
];
const OUTCOMES: readonly AssertionOutcome[] = ["passed", "failed", "skipped", "blocked", "not-run"];
const EXECUTION_KINDS: readonly ValidationMethodKind[] = ["test-execution", "host-execution", "hardware-execution"];

function expectCount(value: unknown, field: string): number {
    if (typeof value !== "number" || !Number.isInteger(value) || value < 0) {
        fail("invalid_count", field, `${field} must be a non-negative integer`);
    }
    return value;
}

function expectBool(value: unknown, field: string): boolean {
    if (typeof value !== "boolean") fail("invalid_type", field, `${field} must be a boolean`);
    return value;
}

function normalizeInputProof(value: unknown, field: string): InputProof {
    const rec = expectRecord(value, field);
    const state = expectPinnedString(rec.state, `${field}.state`);
    if (state !== "sealed" && state !== "unknown" && state !== "missing") {
        fail("invalid_format", `${field}.state`, `${field}.state must be sealed, unknown, or missing`);
    }
    if (state !== "sealed") return deepFreeze({ state });
    return deepFreeze({
        state,
        inputManifestDigest: expectSha256(rec.inputManifestDigest, `${field}.inputManifestDigest`),
        sourceManifestDigest: expectSha256(rec.sourceManifestDigest, `${field}.sourceManifestDigest`),
    });
}

function normalizeMethod(value: unknown, field: string): ValidationMethodRef {
    const rec = expectRecord(value, field);
    const kind = expectPinnedString(rec.kind, `${field}.kind`);
    if (!(METHOD_KINDS as readonly string[]).includes(kind)) {
        fail("invalid_format", `${field}.kind`, `${field}.kind is not a known validation method kind`);
    }
    const executionRequired = expectBool(rec.executionRequired, `${field}.executionRequired`);
    const k = kind as ValidationMethodKind;
    if (k === "compile-only" && executionRequired) {
        fail("invalid_format", `${field}.executionRequired`, "compile-only methods cannot require execution");
    }
    if (EXECUTION_KINDS.includes(k) && !executionRequired) {
        fail("invalid_format", `${field}.executionRequired`, `${k} methods must require execution`);
    }
    return deepFreeze({
        id: expectPinnedString(rec.id, `${field}.id`, { maxLength: 512 }),
        version: expectVersion(rec.version, `${field}.version`),
        kind: k,
        executionRequired,
    });
}

function normalizeCounts(value: unknown, field: string): RawTestCounts {
    const rec = expectRecord(value, field);
    const discovered = expectCount(rec.discovered, `${field}.discovered`);
    const passed = expectCount(rec.passed, `${field}.passed`);
    const failed = expectCount(rec.failed, `${field}.failed`);
    const skipped = expectCount(rec.skipped, `${field}.skipped`);
    const blocked = expectCount(rec.blocked, `${field}.blocked`);
    const accounted = passed + failed + skipped + blocked;
    if (accounted > discovered) {
        fail("invalid_count", field, `${field} counts exceed discovered`);
    }
    const notRun = rec.notRun === undefined ? discovered - accounted : expectCount(rec.notRun, `${field}.notRun`);
    if (accounted + notRun !== discovered) {
        fail("invalid_count", field, `${field} counts must sum to discovered`);
    }
    return deepFreeze({ discovered, passed, failed, skipped, blocked, notRun });
}

function normalizeIds(value: unknown, field: string): readonly string[] {
    if (!Array.isArray(value)) fail("invalid_type", field, `${field} must be an array`);
    const ids = value.map((v, i) => expectPinnedString(v, `${field}[${i}]`, { maxLength: 512 }));
    if (new Set(ids).size !== ids.length) fail("duplicate", field, `${field} contains duplicates`);
    return deepFreeze([...ids].sort());
}

function normalizeArtifacts(value: unknown, field: string): readonly ProducedArtifactRef[] {
    if (!Array.isArray(value)) fail("invalid_type", field, `${field} must be an array`);
    const out = value.map((item, i) => {
        const rec = expectRecord(item, `${field}[${i}]`);
        return deepFreeze({
            manifestRef: expectPinnedString(rec.manifestRef, `${field}[${i}].manifestRef`, { maxLength: 512 }),
            manifestDigest: expectSha256(rec.manifestDigest, `${field}[${i}].manifestDigest`),
        });
    });
    const refs = out.map((a) => a.manifestRef);
    if (new Set(refs).size !== refs.length) fail("duplicate", field, `${field} contains duplicate manifestRefs`);
    return deepFreeze(out.sort((a, b) => (a.manifestRef < b.manifestRef ? -1 : 1)));
}

export function normalizeValidationEvidence(candidate: unknown): ValidationEvidence {
    const rec = expectRecord(candidate, "evidence");
    const assertionResultsRaw = rec.assertionResults;
    if (!Array.isArray(assertionResultsRaw)) fail("invalid_type", "evidence.assertionResults", "evidence.assertionResults must be an array");
    const assertionResults = assertionResultsRaw.map((item, i) => {
        const r = expectRecord(item, `evidence.assertionResults[${i}]`);
        const outcome = expectPinnedString(r.outcome, `evidence.assertionResults[${i}].outcome`);
        if (!(OUTCOMES as readonly string[]).includes(outcome)) {
            fail("invalid_format", `evidence.assertionResults[${i}].outcome`, "unknown assertion outcome");
        }
        return deepFreeze({
            assertionId: expectPinnedString(r.assertionId, `evidence.assertionResults[${i}].assertionId`, { maxLength: 512 }),
            outcome: outcome as AssertionOutcome,
        });
    });
    const seen = new Set<string>();
    for (const r of assertionResults) {
        if (seen.has(r.assertionId)) fail("duplicate", "evidence.assertionResults", `duplicate result for ${r.assertionId}`);
        seen.add(r.assertionId);
    }
    assertionResults.sort((a, b) => (a.assertionId < b.assertionId ? -1 : 1));

    let exitCode: number | undefined;
    if (rec.exitCode !== undefined) {
        if (typeof rec.exitCode !== "number" || !Number.isInteger(rec.exitCode)) {
            fail("invalid_type", "evidence.exitCode", "evidence.exitCode must be an integer");
        }
        exitCode = rec.exitCode;
    }

    const evidence: ValidationEvidence = {
        ...(rec.subjectId !== undefined ? { subjectId: expectPinnedString(rec.subjectId, "evidence.subjectId", { maxLength: 512 }) } : {}),
        ...(rec.sourceRevision !== undefined ? { sourceRevision: expectPinnedString(rec.sourceRevision, "evidence.sourceRevision", { maxLength: 512 }) } : {}),
        finalSourceManifestDigest: expectSha256(rec.finalSourceManifestDigest, "evidence.finalSourceManifestDigest"),
        buildResultRef: expectPinnedString(rec.buildResultRef, "evidence.buildResultRef", { maxLength: 512 }),
        buildSourceDigest: expectSha256(rec.buildSourceDigest, "evidence.buildSourceDigest"),
        planInputSnapshotSourceDigest: expectSha256(rec.planInputSnapshotSourceDigest, "evidence.planInputSnapshotSourceDigest"),
        inputManifestDigest: expectSha256(rec.inputManifestDigest, "evidence.inputManifestDigest"),
        inputProof: normalizeInputProof(rec.inputProof, "evidence.inputProof"),
        environmentDigest: expectSha256(rec.environmentDigest, "evidence.environmentDigest"),
        runnerRef: expectPinnedString(rec.runnerRef, "evidence.runnerRef", { maxLength: 512 }),
        runnerVersion: expectVersion(rec.runnerVersion, "evidence.runnerVersion"),
        method: normalizeMethod(rec.method, "evidence.method"),
        requiredAssertionIds: normalizeIds(rec.requiredAssertionIds, "evidence.requiredAssertionIds"),
        assertionResults: deepFreeze(assertionResults),
        ...(rec.testCounts !== undefined ? { testCounts: normalizeCounts(rec.testCounts, "evidence.testCounts") } : {}),
        executed: expectBool(rec.executed, "evidence.executed"),
        ...(exitCode !== undefined ? { exitCode } : {}),
        producedArtifacts: normalizeArtifacts(rec.producedArtifacts, "evidence.producedArtifacts"),
    };
    return deepFreeze(evidence);
}

/** Deterministic digest over the normalized evidence (sorted keys/arrays). */
export function validationEvidenceDigest(evidence: ValidationEvidence): string {
    return digestOf(normalizeValidationEvidence(evidence));
}

function normalizeContext(context: ValidationAdmissionContext): ValidationAdmissionContext {
    const rec = expectRecord(context, "context");
    const out: Record<string, unknown> = {};
    for (const k of ["subjectId", "sourceRevision", "runnerRef"] as const) {
        if (rec[k] !== undefined) out[k] = expectPinnedString(rec[k], `context.${k}`, { maxLength: 512 });
    }
    for (const k of ["finalSourceManifestDigest", "buildSourceDigest", "planInputSnapshotSourceDigest", "inputManifestDigest", "environmentDigest"] as const) {
        if (rec[k] !== undefined) out[k] = expectSha256(rec[k], `context.${k}`);
    }
    if (rec.finalSourceManifestDigest === undefined) fail("missing", "context.finalSourceManifestDigest", "context.finalSourceManifestDigest is required");
    if (rec.runnerVersion !== undefined) out.runnerVersion = expectVersion(rec.runnerVersion, "context.runnerVersion");
    if (rec.methodVersion !== undefined) out.methodVersion = expectVersion(rec.methodVersion, "context.methodVersion");
    if (rec.methodId !== undefined) out.methodId = expectPinnedString(rec.methodId, "context.methodId", { maxLength: 512 });
    if (rec.executionRequired !== undefined) out.executionRequired = expectBool(rec.executionRequired, "context.executionRequired");
    if (rec.requiredAssertionIds !== undefined) out.requiredAssertionIds = normalizeIds(rec.requiredAssertionIds, "context.requiredAssertionIds");
    if (rec.requiredArtifacts !== undefined) out.requiredArtifacts = normalizeArtifacts(rec.requiredArtifacts, "context.requiredArtifacts");
    if (rec.currentArtifacts !== undefined) out.currentArtifacts = normalizeArtifacts(rec.currentArtifacts, "context.currentArtifacts");
    return out as unknown as ValidationAdmissionContext;
}

export function admitValidationEvidence(candidate: unknown, contextInput: ValidationAdmissionContext): ValidationAdmission {
    const context = normalizeContext(contextInput);
    const issues: AdmissionIssue[] = [];
    const push = (code: AdmissionReasonCode, field: string, message: string, assertionId?: string) => {
        issues.push(assertionId === undefined ? { code, field, message } : { code, field, message, assertionId });
    };

    let evidence: ValidationEvidence | null = null;
    try {
        evidence = normalizeValidationEvidence(candidate);
    } catch (err) {
        const message = err instanceof Error ? err.message : "invalid evidence";
        const field = err instanceof BuildValidationError ? err.field : "evidence";
        push("invalid-evidence", field, message);
        // Structurally invalid raw evidence can never prove anything.
        issues.unshift({ code: "insufficient-evidence", field, message: `insufficient-evidence: ${message}` });
        return finish(issues, null, []);
    }

    const ev = evidence;

    // Input proof: unknown/missing can never be passed.
    if (ev.inputProof.state !== "sealed") {
        push("insufficient-evidence", "evidence.inputProof.state", `insufficient-evidence: input proof is ${ev.inputProof.state} (unknown input)`);
    } else {
        if (ev.inputProof.inputManifestDigest !== ev.inputManifestDigest || ev.inputProof.sourceManifestDigest !== ev.finalSourceManifestDigest) {
            push("insufficient-evidence", "evidence.inputProof", "insufficient-evidence: sealed input proof digests do not match evidence input/source digests");
        }
    }
    if (context.inputManifestDigest !== undefined && context.inputManifestDigest !== ev.inputManifestDigest) {
        push("insufficient-evidence", "evidence.inputManifestDigest", "insufficient-evidence: input manifest digest does not match frozen subject");
    }

    // Source chain: subject final == build result == plan snapshot == frozen subject.
    if (ev.finalSourceManifestDigest !== context.finalSourceManifestDigest) {
        push("source-digest-mismatch", "evidence.finalSourceManifestDigest", "final source manifest digest does not match frozen subject");
    }
    if (ev.buildSourceDigest !== ev.finalSourceManifestDigest) {
        push("source-digest-mismatch", "evidence.buildSourceDigest", "build result source digest does not match subject final source digest");
    }
    if (ev.planInputSnapshotSourceDigest !== ev.finalSourceManifestDigest) {
        push("source-digest-mismatch", "evidence.planInputSnapshotSourceDigest", "plan input snapshot source digest does not match subject final source digest");
    }
    if (context.buildSourceDigest !== undefined && context.buildSourceDigest !== ev.buildSourceDigest) {
        push("source-digest-mismatch", "evidence.buildSourceDigest", "build source digest does not match frozen build result");
    }
    if (context.planInputSnapshotSourceDigest !== undefined && context.planInputSnapshotSourceDigest !== ev.planInputSnapshotSourceDigest) {
        push("source-digest-mismatch", "evidence.planInputSnapshotSourceDigest", "plan snapshot source digest does not match frozen plan");
    }
    if (context.subjectId !== undefined && ev.subjectId !== context.subjectId) {
        push("stale-evidence", "evidence.subjectId", "evidence subject does not match frozen subject");
    }
    if (context.sourceRevision !== undefined && ev.sourceRevision !== context.sourceRevision) {
        push("stale-evidence", "evidence.sourceRevision", "evidence source revision is stale relative to frozen revision (source changed)");
    }

    // Environment / runner / method binding.
    if (context.environmentDigest !== undefined && context.environmentDigest !== ev.environmentDigest) {
        push("environment-mismatch", "evidence.environmentDigest", "environment digest does not match frozen environment");
    }
    if (context.runnerRef !== undefined && context.runnerRef !== ev.runnerRef) {
        push("runner-mismatch", "evidence.runnerRef", "runner does not match frozen runner");
    }
    if (context.runnerVersion !== undefined && context.runnerVersion !== ev.runnerVersion) {
        push("runner-mismatch", "evidence.runnerVersion", "runner version does not match frozen runner");
    }
    if (context.methodId !== undefined && context.methodId !== ev.method.id) {
        push("method-mismatch", "evidence.method.id", "method id does not match frozen method");
    }
    if (context.methodVersion !== undefined && context.methodVersion !== ev.method.version) {
        push("method-mismatch", "evidence.method.version", "method version does not match frozen method");
    }

    const executionRequired = context.executionRequired ?? ev.method.executionRequired;
    if (context.executionRequired !== undefined && context.executionRequired && !ev.method.executionRequired) {
        push("method-mismatch", "evidence.method.executionRequired", "evidence method does not require the execution demanded by the frozen method");
    }
    if (executionRequired && (ev.method.kind === "compile-only" || !ev.executed)) {
        push("compile-only-not-sufficient", "evidence.executed", "compile-only exit 0 cannot satisfy a method that requires execution");
    }
    if (ev.exitCode !== undefined && ev.exitCode !== 0) {
        push("exit-nonzero", "evidence.exitCode", `process exited with code ${ev.exitCode}`);
    }

    // Produced artifacts must still exist with the bound digests.
    const produced = new Map(ev.producedArtifacts.map((a) => [a.manifestRef, a.manifestDigest]));
    const checkArtifacts = (list: readonly ProducedArtifactRef[] | undefined, label: string) => {
        if (list === undefined) return;
        for (const req of list) {
            const got = produced.get(req.manifestRef);
            if (got === undefined) push("missing-artifact", "evidence.producedArtifacts", `${label} artifact ${req.manifestRef} was not produced / is missing (stale artifact)`);
            else if (got !== req.manifestDigest) push("stale-artifact", "evidence.producedArtifacts", `${label} artifact ${req.manifestRef} digest is stale or replaced`);
        }
    };
    checkArtifacts(context.requiredArtifacts, "required");
    if (context.currentArtifacts !== undefined) {
        checkArtifacts(context.currentArtifacts, "current");
        const currentRefs = new Set(context.currentArtifacts.map((a) => a.manifestRef));
        for (const a of ev.producedArtifacts) {
            if (!currentRefs.has(a.manifestRef)) push("stale-artifact", "evidence.producedArtifacts", `produced artifact ${a.manifestRef} is not in current artifact manifests (stale artifact)`);
        }
        if (context.currentArtifacts.length > 0 && ev.producedArtifacts.length === 0) {
            push("missing-artifact", "evidence.producedArtifacts", "no artifacts produced against current manifests");
        }
    }

    // Raw test counts.
    if (executionRequired) {
        if (ev.testCounts === undefined) {
            push("insufficient-evidence", "evidence.testCounts", "insufficient-evidence: missing raw test counts for an execution method");
        } else if (ev.testCounts.discovered === 0) {
            push("zero-tests", "evidence.testCounts.discovered", "zero tests discovered; exit 0 proves nothing");
        } else {
            if (ev.testCounts.failed > 0) push("test-failed", "evidence.testCounts.failed", `${ev.testCounts.failed} test(s) failed`);
            if (ev.testCounts.passed === 0) push("zero-tests", "evidence.testCounts.passed", "no tests passed (all skipped/blocked/not-run)");
        }
    } else if (ev.testCounts !== undefined && ev.testCounts.failed > 0) {
        push("test-failed", "evidence.testCounts.failed", `${ev.testCounts.failed} test(s) failed`);
    }

    // Required assertions: union of evidence-declared and context-required.
    const required = [...new Set([...ev.requiredAssertionIds, ...(context.requiredAssertionIds ?? [])])].sort();
    const byId = new Map(ev.assertionResults.map((r) => [r.assertionId, r.outcome]));
    for (const id of required) {
        const outcome = byId.get(id);
        if (outcome === undefined) {
            push("required-assertion-missing", "evidence.assertionResults", `required assertion ${id} has no raw result`, id);
        } else if (outcome === "failed") {
            push("required-assertion-failed", "evidence.assertionResults", `required assertion ${id} failed`, id);
        } else if (outcome === "skipped") {
            push("required-assertion-skipped", "evidence.assertionResults", `required assertion ${id} was skipped`, id);
        } else if (outcome === "blocked") {
            push("required-assertion-blocked", "evidence.assertionResults", `required assertion ${id} was blocked`, id);
        } else if (outcome === "not-run") {
            push("required-assertion-not-run", "evidence.assertionResults", `required assertion ${id} was not run`, id);
        }
    }
    // Any failed raw result blocks, even if not in the required list.
    for (const r of ev.assertionResults) {
        if (r.outcome === "failed" && !required.includes(r.assertionId)) {
            push("required-assertion-failed", "evidence.assertionResults", `assertion ${r.assertionId} failed`, r.assertionId);
        }
    }

    const passedAssertionIds = ev.assertionResults.filter((r) => r.outcome === "passed").map((r) => r.assertionId).sort();
    return finish(issues, ev, passedAssertionIds);
}

function finish(issues: AdmissionIssue[], evidence: ValidationEvidence | null, passedAssertionIds: readonly string[]): ValidationAdmission {
    const frozenIssues = deepFreeze([...issues]);
    const admitted = issues.length === 0 && evidence !== null;
    const insufficient = issues.some((i) => i.code === "insufficient-evidence");
    return deepFreeze({
        status: admitted ? "admitted" : "blocked",
        verdict: admitted ? "passed" : insufficient ? "insufficient-evidence" : "blocked",
        reasonCode: admitted ? null : (issues[0]?.code ?? "insufficient-evidence"),
        issues: frozenIssues,
        evidenceDigest: evidence === null ? null : validationEvidenceDigest(evidence),
        evidence,
        passedAssertionIds: deepFreeze([...passedAssertionIds]),
        automaticUseEligible: admitted,
    } satisfies ValidationAdmission);
}

/** Evaluate a candidate against a frozen subject/revision + current artifacts. */
export const evaluateValidationEvidence = admitValidationEvidence;
