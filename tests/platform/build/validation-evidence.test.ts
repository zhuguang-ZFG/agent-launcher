import assert from "node:assert/strict";
import { test } from "node:test";
import {
    admitValidationEvidence,
    evaluateValidationEvidence,
    normalizeValidationEvidence,
    validationEvidenceDigest,
    type ValidationAdmissionContext,
    type ValidationEvidence,
} from "../../../packages/workspace-service/src/build/validation-evidence.ts";

const SRC = "b".repeat(64);
const INPUT = "c".repeat(64);
const ENV = "d".repeat(64);
const ART = "e".repeat(64);

function evidence(overrides: Record<string, unknown> = {}): Record<string, unknown> {
    return {
        subjectId: "subj-1",
        sourceRevision: "rev-1",
        finalSourceManifestDigest: SRC,
        buildResultRef: "build-result-1",
        buildSourceDigest: SRC,
        planInputSnapshotSourceDigest: SRC,
        inputManifestDigest: INPUT,
        inputProof: { state: "sealed", inputManifestDigest: INPUT, sourceManifestDigest: SRC },
        environmentDigest: ENV,
        runnerRef: "runner-win-1",
        runnerVersion: "2.0.0",
        method: { id: "unit-tests", version: "1.2.0", kind: "test-execution", executionRequired: true },
        requiredAssertionIds: ["assert-a", "assert-b"],
        assertionResults: [
            { assertionId: "assert-a", outcome: "passed" },
            { assertionId: "assert-b", outcome: "passed" },
        ],
        testCounts: { discovered: 2, passed: 2, failed: 0, skipped: 0, blocked: 0, notRun: 0 },
        executed: true,
        exitCode: 0,
        producedArtifacts: [{ manifestRef: "manifest-1", manifestDigest: ART }],
        ...overrides,
    };
}

function context(overrides: Partial<ValidationAdmissionContext> = {}): ValidationAdmissionContext {
    return {
        subjectId: "subj-1",
        sourceRevision: "rev-1",
        finalSourceManifestDigest: SRC,
        buildSourceDigest: SRC,
        planInputSnapshotSourceDigest: SRC,
        inputManifestDigest: INPUT,
        environmentDigest: ENV,
        runnerRef: "runner-win-1",
        runnerVersion: "2.0.0",
        methodId: "unit-tests",
        methodVersion: "1.2.0",
        executionRequired: true,
        requiredAssertionIds: ["assert-a", "assert-b"],
        requiredArtifacts: [{ manifestRef: "manifest-1", manifestDigest: ART }],
        currentArtifacts: [{ manifestRef: "manifest-1", manifestDigest: ART }],
        ...overrides,
    };
}

test("valid complete evidence is admitted with deterministic digest", () => {
    const result = admitValidationEvidence(evidence(), context());
    assert.equal(result.status, "admitted");
    assert.equal(result.verdict, "passed");
    assert.equal(result.reasonCode, null);
    assert.equal(result.automaticUseEligible, true);
    assert.deepEqual(result.passedAssertionIds, ["assert-a", "assert-b"]);
    assert.match(result.evidenceDigest ?? "", /^[0-9a-f]{64}$/);

    const normalized = normalizeValidationEvidence(evidence());
    assert.equal(result.evidenceDigest, validationEvidenceDigest(normalized));
    // Reordered keys/arrays normalize to the same digest.
    const reordered = evidence({
        requiredAssertionIds: ["assert-b", "assert-a"],
        assertionResults: [
            { assertionId: "assert-b", outcome: "passed" },
            { assertionId: "assert-a", outcome: "passed" },
        ],
    });
    assert.equal(validationEvidenceDigest(normalizeValidationEvidence(reordered)), result.evidenceDigest);
    // evaluate alias behaves identically.
    assert.equal(evaluateValidationEvidence(evidence(), context()).status, "admitted");
});

test("source digest mismatch between subject, build result, and plan is blocked", () => {
    const wrongBuild = admitValidationEvidence(evidence({ buildSourceDigest: "f".repeat(64) }), context());
    assert.equal(wrongBuild.status, "blocked");
    assert.ok(wrongBuild.issues.some((i) => i.code === "source-digest-mismatch"));

    const wrongPlan = admitValidationEvidence(evidence({ planInputSnapshotSourceDigest: "f".repeat(64) }), context());
    assert.ok(wrongPlan.issues.some((i) => i.code === "source-digest-mismatch"));

    const wrongSubject = admitValidationEvidence(evidence(), context({ finalSourceManifestDigest: "f".repeat(64) }));
    assert.equal(wrongSubject.status, "blocked");
    assert.ok(wrongSubject.issues.some((i) => i.code === "source-digest-mismatch"));

    const staleRevision = admitValidationEvidence(evidence(), context({ sourceRevision: "rev-2" }));
    assert.ok(staleRevision.issues.some((i) => i.code === "stale-evidence"));
});

test("stale or missing artifact digest is blocked", () => {
    const stale = admitValidationEvidence(
        evidence({ producedArtifacts: [{ manifestRef: "manifest-1", manifestDigest: "f".repeat(64) }] }),
        context(),
    );
    assert.equal(stale.status, "blocked");
    assert.ok(stale.issues.some((i) => i.code === "stale-artifact"));

    const missing = admitValidationEvidence(evidence({ producedArtifacts: [] }), context());
    assert.ok(missing.issues.some((i) => i.code === "missing-artifact"));

    const replaced = admitValidationEvidence(
        evidence(),
        context({ currentArtifacts: [{ manifestRef: "manifest-1", manifestDigest: "9".repeat(64) }] }),
    );
    assert.ok(replaced.issues.some((i) => i.code === "stale-artifact"));
});

test("zero discovered tests is blocked even with exit 0", () => {
    const result = admitValidationEvidence(
        evidence({
            assertionResults: [],
            testCounts: { discovered: 0, passed: 0, failed: 0, skipped: 0, blocked: 0, notRun: 0 },
        }),
        context(),
    );
    assert.equal(result.status, "blocked");
    assert.ok(result.issues.some((i) => i.code === "zero-tests"));
});

test("skipped or blocked required assertions are blocked", () => {
    const skipped = admitValidationEvidence(
        evidence({
            assertionResults: [
                { assertionId: "assert-a", outcome: "passed" },
                { assertionId: "assert-b", outcome: "skipped" },
            ],
            testCounts: { discovered: 2, passed: 1, failed: 0, skipped: 1, blocked: 0, notRun: 0 },
        }),
        context(),
    );
    assert.equal(skipped.status, "blocked");
    assert.ok(skipped.issues.some((i) => i.code === "required-assertion-skipped" && i.assertionId === "assert-b"));

    const blocked = admitValidationEvidence(
        evidence({
            assertionResults: [
                { assertionId: "assert-a", outcome: "blocked" },
                { assertionId: "assert-b", outcome: "passed" },
            ],
            testCounts: { discovered: 2, passed: 1, failed: 0, skipped: 0, blocked: 1, notRun: 0 },
        }),
        context(),
    );
    assert.ok(blocked.issues.some((i) => i.code === "required-assertion-blocked" && i.assertionId === "assert-a"));

    const failed = admitValidationEvidence(
        evidence({
            assertionResults: [
                { assertionId: "assert-a", outcome: "failed" },
                { assertionId: "assert-b", outcome: "passed" },
            ],
            testCounts: { discovered: 2, passed: 1, failed: 1, skipped: 0, blocked: 0, notRun: 0 },
        }),
        context(),
    );
    assert.ok(failed.issues.some((i) => i.code === "required-assertion-failed"));
    assert.ok(failed.issues.some((i) => i.code === "test-failed"));
});

test("compile-only exit 0 does not satisfy a required execution method", () => {
    const compileOnly = admitValidationEvidence(
        evidence({
            method: { id: "unit-tests", version: "1.2.0", kind: "compile-only", executionRequired: false },
            executed: false,
            testCounts: undefined,
        }),
        context(),
    );
    assert.equal(compileOnly.status, "blocked");
    assert.ok(compileOnly.issues.some((i) => i.code === "compile-only-not-sufficient" || i.code === "method-mismatch"));

    // Compile-only is admitted only when the frozen method is compile-only itself.
    const compileContext = context({
        methodId: "compile-check",
        executionRequired: false,
        requiredAssertionIds: ["assert-a"],
    });
    const compiled = admitValidationEvidence(
        evidence({
            method: { id: "compile-check", version: "1.2.0", kind: "compile-only", executionRequired: false },
            executed: true,
            requiredAssertionIds: ["assert-a"],
            assertionResults: [{ assertionId: "assert-a", outcome: "passed" }],
            testCounts: undefined,
        }),
        compileContext,
    );
    assert.equal(compiled.status, "admitted", JSON.stringify(compiled.issues));
});

test("unknown or missing input proof is insufficient-evidence, never passed", () => {
    for (const state of ["unknown", "missing"] as const) {
        const result = admitValidationEvidence(evidence({ inputProof: { state } }), context());
        assert.equal(result.status, "blocked");
        assert.equal(result.verdict, "insufficient-evidence");
        assert.equal(result.reasonCode, "insufficient-evidence");
        assert.equal(result.automaticUseEligible, false);
        assert.ok(result.issues.some((i) => i.code === "insufficient-evidence"));
    }
    // Sealed proof whose digests disagree with the evidence is also insufficient.
    const mismatched = admitValidationEvidence(
        evidence({ inputProof: { state: "sealed", inputManifestDigest: "f".repeat(64), sourceManifestDigest: SRC } }),
        context(),
    );
    assert.equal(mismatched.verdict, "insufficient-evidence");
});

test("environment and runner mismatch are blocked", () => {
    const env = admitValidationEvidence(evidence(), context({ environmentDigest: "f".repeat(64) }));
    assert.ok(env.issues.some((i) => i.code === "environment-mismatch"));
    const runner = admitValidationEvidence(evidence(), context({ runnerRef: "runner-other" }));
    assert.ok(runner.issues.some((i) => i.code === "runner-mismatch"));
});

test("missing raw result for a required assertion is blocked, malformed evidence never admitted", () => {
    const missing = admitValidationEvidence(
        evidence({ assertionResults: [{ assertionId: "assert-a", outcome: "passed" }] }),
        context(),
    );
    assert.equal(missing.status, "blocked");
    assert.ok(missing.issues.some((i) => i.code === "required-assertion-missing"));

    const malformed = admitValidationEvidence({ finalSourceManifestDigest: "nope" }, context());
    assert.equal(malformed.status, "blocked");
    assert.equal(malformed.evidenceDigest, null);
    assert.equal(malformed.verdict, "insufficient-evidence");

    const typed: ValidationEvidence = normalizeValidationEvidence(evidence());
    assert.equal(Object.isFrozen(typed), true);
    assert.throws(() => normalizeValidationEvidence(evidence({ finalSourceManifestDigest: "xyz" })), /SHA-256/);
});
