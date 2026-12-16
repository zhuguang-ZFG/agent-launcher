// E07 bounded repair-loop controller: inert proposals require explicit approval before
// build callbacks run; no model, network, process or file I/O is performed here.
import { createHash } from "node:crypto";

export interface RepairDiagnostic {
    readonly id: string;
    readonly path?: string;
    readonly line?: number;
    readonly messageDigest: string;
    readonly blocking?: boolean;
}

export interface ValidationFailure {
    readonly sourceRevision: string;
    readonly diagnostics: readonly RepairDiagnostic[];
}

export interface RepairProposal {
    readonly patchDigest: string;
    readonly previewRef?: string;
    readonly baseSourceRevision: string;
    readonly targetSourceRevision: string;
}

export interface BuildOutcome {
    readonly sourceRevision: string;
    readonly outcome: "passed" | "failed" | "unknown";
    readonly diagnostics: readonly RepairDiagnostic[];
    readonly buildDigest: string;
}

export interface RepairLoopOptions {
    readonly initialFailure: ValidationFailure;
    readonly currentSourceRevision: string;
    readonly maxRounds?: number;
    readonly budgetRemaining?: number;
    readonly sourceRevision?: () => string;
    readonly propose: (failure: ValidationFailure, round: number) => RepairProposal | null;
    readonly approve: (proposal: RepairProposal) => boolean;
    readonly build: (proposal: RepairProposal) => BuildOutcome | null;
}

export interface RepairRoundRecord {
    readonly round: number;
    readonly baseSourceRevision: string;
    readonly failureFingerprint: string;
    readonly proposal: RepairProposal | null;
    readonly approved: boolean;
    readonly build: BuildOutcome | null;
}

export type RepairStopReason =
    | "converged"
    | "max-rounds"
    | "no-progress"
    | "stale-input"
    | "unapproved"
    | "build-unknown"
    | "budget-exhausted"
    | "no-proposal";

export interface RepairLoopResult {
    readonly stopReason: RepairStopReason;
    readonly rounds: readonly RepairRoundRecord[];
    readonly finalSourceRevision: string;
    readonly finalFailure: ValidationFailure | null;
    readonly originalFailure: ValidationFailure;
}

function digest(value: unknown): string {
    return createHash("sha256").update(JSON.stringify(value)).digest("hex");
}

function canonicalDiagnostics(diagnostics: readonly RepairDiagnostic[]): RepairDiagnostic[] {
    return diagnostics
        .filter((diagnostic) => diagnostic.blocking !== false)
        .map((diagnostic) => ({
            id: diagnostic.id,
            ...(diagnostic.path === undefined ? {} : { path: diagnostic.path }),
            ...(diagnostic.line === undefined ? {} : { line: diagnostic.line }),
            messageDigest: diagnostic.messageDigest,
            blocking: true,
        }))
        .sort((left, right) => {
            const a = JSON.stringify(left);
            const b = JSON.stringify(right);
            return a < b ? -1 : a > b ? 1 : 0;
        });
}

export function diagnosticFingerprint(failure: ValidationFailure): string {
    return digest(canonicalDiagnostics(failure.diagnostics));
}

function cloneFailure(failure: ValidationFailure): ValidationFailure {
    return { sourceRevision: failure.sourceRevision, diagnostics: canonicalDiagnostics(failure.diagnostics) };
}

function preserveFailure(failure: ValidationFailure): ValidationFailure {
    return {
        sourceRevision: failure.sourceRevision,
        diagnostics: failure.diagnostics.map((diagnostic) => ({ ...diagnostic })),
    };
}

export function runRepairLoop(options: RepairLoopOptions): RepairLoopResult {
    const maxRounds = Math.max(1, Math.min(3, Math.trunc(options.maxRounds ?? 3)));
    const originalFailure = preserveFailure(options.initialFailure);
    const rounds: RepairRoundRecord[] = [];
    let currentRevision = options.currentSourceRevision;
    let failure = cloneFailure(options.initialFailure);
    let budget = options.budgetRemaining ?? Number.POSITIVE_INFINITY;
    const seenPatches = new Set<string>();
    const seenFailureStates = new Set<string>();
    let previousFingerprint = diagnosticFingerprint(failure);
    seenFailureStates.add(`${previousFingerprint}@${failure.sourceRevision}`);
    if (canonicalDiagnostics(failure.diagnostics).length === 0) {
        return { stopReason: "converged", rounds, finalSourceRevision: currentRevision, finalFailure: null, originalFailure };
    }

    const currentSource = (): string => options.sourceRevision ? options.sourceRevision() : currentRevision;
    for (let round = 1; round <= maxRounds; round++) {
        if (currentSource() !== currentRevision) {
            return { stopReason: "stale-input", rounds, finalSourceRevision: currentSource(), finalFailure: failure, originalFailure };
        }
        if (budget <= 0) {
            return { stopReason: "budget-exhausted", rounds, finalSourceRevision: currentRevision, finalFailure: failure, originalFailure };
        }
        const proposal = options.propose(cloneFailure(failure), round);
        if (proposal === null) {
            return { stopReason: "no-proposal", rounds, finalSourceRevision: currentRevision, finalFailure: failure, originalFailure };
        }
        if (proposal.baseSourceRevision !== currentRevision || currentSource() !== currentRevision) {
            rounds.push({ round, baseSourceRevision: currentRevision, failureFingerprint: previousFingerprint, proposal, approved: false, build: null });
            return { stopReason: "stale-input", rounds, finalSourceRevision: currentSource(), finalFailure: failure, originalFailure };
        }
        const patchKey = `${previousFingerprint}:${proposal.patchDigest}:${proposal.targetSourceRevision}`;
        if (seenPatches.has(patchKey)) {
            return { stopReason: "no-progress", rounds, finalSourceRevision: currentRevision, finalFailure: failure, originalFailure };
        }
        seenPatches.add(patchKey);
        const approved = options.approve(proposal) === true;
        const record: RepairRoundRecord = {
            round,
            baseSourceRevision: currentRevision,
            failureFingerprint: previousFingerprint,
            proposal,
            approved,
            build: null,
        };
        rounds.push(record);
        if (!approved) {
            return { stopReason: "unapproved", rounds, finalSourceRevision: currentRevision, finalFailure: failure, originalFailure };
        }
        budget -= 1;
        if (currentSource() !== currentRevision) {
            return { stopReason: "stale-input", rounds, finalSourceRevision: currentSource(), finalFailure: failure, originalFailure };
        }
        const outcome = options.build(proposal);
        rounds[rounds.length - 1] = { ...record, build: outcome };
        if (outcome === null) {
            return { stopReason: "build-unknown", rounds, finalSourceRevision: currentRevision, finalFailure: failure, originalFailure };
        }
        if (outcome.sourceRevision !== proposal.targetSourceRevision) {
            return { stopReason: "stale-input", rounds, finalSourceRevision: outcome.sourceRevision, finalFailure: failure, originalFailure };
        }
        currentRevision = outcome.sourceRevision;
        if (outcome.outcome === "unknown") {
            return { stopReason: "build-unknown", rounds, finalSourceRevision: currentRevision, finalFailure: failure, originalFailure };
        }
        const blocking = canonicalDiagnostics(outcome.diagnostics);
        const nextFailure: ValidationFailure = { sourceRevision: outcome.sourceRevision, diagnostics: blocking };
        if (outcome.outcome === "passed" && blocking.length === 0) {
            return { stopReason: "converged", rounds, finalSourceRevision: currentRevision, finalFailure: null, originalFailure };
        }
        const nextFingerprint = diagnosticFingerprint(nextFailure);
        const stateKey = `${nextFingerprint}@${outcome.sourceRevision}`;
        if (blocking.length === 0 || seenFailureStates.has(stateKey)) {
            return { stopReason: "no-progress", rounds, finalSourceRevision: currentRevision, finalFailure: nextFailure, originalFailure };
        }
        seenFailureStates.add(stateKey);
        failure = nextFailure;
        previousFingerprint = nextFingerprint;
    }
    return { stopReason: "max-rounds", rounds, finalSourceRevision: currentRevision, finalFailure: failure, originalFailure };
}
