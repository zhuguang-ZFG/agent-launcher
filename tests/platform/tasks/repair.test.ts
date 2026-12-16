import assert from "node:assert/strict";
import test from "node:test";
import {
    diagnosticFingerprint, runRepairLoop,
    type BuildOutcome, type RepairDiagnostic, type RepairProposal, type ValidationFailure,
} from "../../../packages/workspace-service/src/tasks/repair.ts";

const A: RepairDiagnostic = { id: "d1", path: "src/main.c", line: 10, messageDigest: "a".repeat(64) };
const B: RepairDiagnostic = { id: "d2", path: "src/uart.c", line: 22, messageDigest: "b".repeat(64) };
const initial = (diagnostic = A): ValidationFailure => ({ sourceRevision: "rev-0", diagnostics: [diagnostic] });

test("repair loop converges on round 2 after an approved failed build", () => {
    const proposals: RepairProposal[] = [
        { patchDigest: "p1".repeat(32), previewRef: "preview-1", baseSourceRevision: "rev-0", targetSourceRevision: "rev-1" },
        { patchDigest: "p2".repeat(32), previewRef: "preview-2", baseSourceRevision: "rev-1", targetSourceRevision: "rev-2" },
    ];
    const builds: BuildOutcome[] = [
        { sourceRevision: "rev-1", outcome: "failed", diagnostics: [B], buildDigest: "build-1" },
        { sourceRevision: "rev-2", outcome: "passed", diagnostics: [], buildDigest: "build-2" },
    ];
    let rev = "rev-0";
    let buildCalls = 0;
    const result = runRepairLoop({
        initialFailure: initial(), currentSourceRevision: "rev-0", sourceRevision: () => rev,
        propose: (_failure, round) => proposals[round - 1] ?? null,
        approve: () => true,
        build: () => {
            const outcome = builds[buildCalls++];
            rev = outcome.sourceRevision;
            return outcome;
        },
    });
    assert.equal(result.stopReason, "converged");
    assert.equal(result.rounds.length, 2);
    assert.equal(result.finalSourceRevision, "rev-2");
    assert.equal(result.finalFailure, null);
    assert.equal(buildCalls, 2);
    assert.deepEqual(result.rounds.map((round) => [round.round, round.approved, round.build?.outcome]), [
        [1, true, "failed"], [2, true, "passed"],
    ]);
    assert.deepEqual(result.originalFailure, initial());
});

test("repair loop caps rounds at 3 and stops on max-rounds with changing diagnostics", () => {
    let calls = 0;
    const result = runRepairLoop({
        initialFailure: initial(), currentSourceRevision: "rev-0", maxRounds: 10,
        propose: (failure, round) => ({
            patchDigest: `patch-${round}`, baseSourceRevision: failure.sourceRevision, targetSourceRevision: `rev-${round}`,
        }),
        approve: () => true,
        build: (proposal) => {
            calls++;
            return {
                sourceRevision: proposal.targetSourceRevision, outcome: "failed", buildDigest: `build-${calls}`,
                diagnostics: [{ id: `d${calls + 1}`, messageDigest: String(calls).repeat(64) }],
            };
        },
    });
    assert.equal(result.stopReason, "max-rounds");
    assert.equal(result.rounds.length, 3);
    assert.equal(calls, 3);
    assert.equal(result.finalSourceRevision, "rev-3");
    assert.notEqual(result.finalFailure, null);
});

test("repair loop stops on no-progress when the same failure state repeats", () => {
    let builds = 0;
    const result = runRepairLoop({
        initialFailure: initial(), currentSourceRevision: "rev-0",
        propose: (failure) => ({
            patchDigest: "noop-patch", baseSourceRevision: failure.sourceRevision, targetSourceRevision: "rev-0",
        }),
        approve: () => true,
        build: () => {
            builds++;
            return { sourceRevision: "rev-0", outcome: "failed", diagnostics: [A], buildDigest: "b1" };
        },
    });
    assert.equal(result.stopReason, "no-progress");
    assert.equal(result.rounds.length, 1);
    assert.equal(builds, 1);
    assert.equal(result.finalFailure?.sourceRevision, "rev-0");
});

test("repair loop allows distinct patches and revisions with the same diagnostic until max-rounds", () => {
    let builds = 0;
    const result = runRepairLoop({
        initialFailure: initial(), currentSourceRevision: "rev-0",
        propose: (failure, round) => ({
            patchDigest: `patch-${round}`, baseSourceRevision: failure.sourceRevision, targetSourceRevision: `rev-${round}`,
        }),
        approve: () => true,
        build: (proposal) => {
            builds++;
            return { sourceRevision: proposal.targetSourceRevision, outcome: "failed", diagnostics: [A], buildDigest: `b-${builds}` };
        },
    });
    assert.equal(result.stopReason, "max-rounds");
    assert.equal(result.rounds.length, 3);
    assert.equal(builds, 3);
    assert.equal(result.finalSourceRevision, "rev-3");
});

test("repair loop rejects stale proposal when a manual edit changes source before approval", () => {
    let rev = "rev-0";
    let built = false;
    const result = runRepairLoop({
        initialFailure: initial(), currentSourceRevision: "rev-0", sourceRevision: () => rev,
        propose: () => ({ patchDigest: "p1", baseSourceRevision: "rev-0", targetSourceRevision: "rev-1" }),
        approve: () => { rev = "manual-edit"; return true; },
        build: () => { built = true; return null; },
    });
    assert.equal(result.stopReason, "stale-input");
    assert.equal(built, false);
    assert.equal(result.finalSourceRevision, "manual-edit");
    assert.equal(result.rounds.length, 1);
    assert.equal(result.rounds[0].approved, true);
    assert.equal(result.rounds[0].build, null);
});

test("repair loop refuses to build an unapproved proposal", () => {
    let built = false;
    const result = runRepairLoop({
        initialFailure: initial(), currentSourceRevision: "rev-0",
        propose: () => ({ patchDigest: "p1", baseSourceRevision: "rev-0", targetSourceRevision: "rev-1" }),
        approve: () => false,
        build: () => { built = true; return null; },
    });
    assert.equal(result.stopReason, "unapproved");
    assert.equal(built, false);
    assert.equal(result.rounds.length, 1);
    assert.equal(result.rounds[0].approved, false);
});

test("repair loop keeps unknown build and missing build outcomes unresolved", () => {
    const unknown = runRepairLoop({
        initialFailure: initial(), currentSourceRevision: "rev-0",
        propose: () => ({ patchDigest: "p1", baseSourceRevision: "rev-0", targetSourceRevision: "rev-1" }),
        approve: () => true,
        build: () => ({ sourceRevision: "rev-1", outcome: "unknown", diagnostics: [], buildDigest: "b1" }),
    });
    assert.equal(unknown.stopReason, "build-unknown");
    assert.equal(unknown.rounds[0].build?.outcome, "unknown");

    const missing = runRepairLoop({
        initialFailure: initial(), currentSourceRevision: "rev-0",
        propose: () => ({ patchDigest: "p1", baseSourceRevision: "rev-0", targetSourceRevision: "rev-1" }),
        approve: () => true,
        build: () => null,
    });
    assert.equal(missing.stopReason, "build-unknown");
    assert.equal(missing.rounds[0].build, null);
});

test("repair loop stops on exhausted budget and builds deterministic history", () => {
    let built = false;
    const exhausted = runRepairLoop({
        initialFailure: initial(), currentSourceRevision: "rev-0", budgetRemaining: 0,
        propose: () => ({ patchDigest: "p1", baseSourceRevision: "rev-0", targetSourceRevision: "rev-1" }),
        approve: () => true,
        build: () => { built = true; return null; },
    });
    assert.equal(exhausted.stopReason, "budget-exhausted");
    assert.equal(built, false);
    assert.equal(exhausted.rounds.length, 0);

    const run = () => runRepairLoop({
        initialFailure: initial(), currentSourceRevision: "rev-0",
        propose: (failure, round) => ({
            patchDigest: `p${round}`, baseSourceRevision: failure.sourceRevision, targetSourceRevision: `rev-${round}`,
        }),
        approve: () => true,
        build: (proposal) => ({
            sourceRevision: proposal.targetSourceRevision, outcome: "failed", buildDigest: `b-${proposal.patchDigest}`,
            diagnostics: [{ id: `d${proposal.patchDigest}`, messageDigest: "c".repeat(64) }],
        }),
    });
    const first = run();
    const second = run();
    assert.deepEqual(first, second);
    assert.equal(diagnosticFingerprint(initial()), diagnosticFingerprint(initial()));
    assert.notEqual(diagnosticFingerprint(initial(A)), diagnosticFingerprint(initial(B)));
});
