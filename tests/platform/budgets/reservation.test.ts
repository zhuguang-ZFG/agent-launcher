import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { appendFileSync, existsSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { canonicalize } from "../../../packages/contracts/src/index.ts";
import type { ModelRequestLink } from "../../../packages/contracts/src/index.ts";
import { BudgetLedger, budgetLedgerFiles } from "../../../packages/workspace-service/src/budgets/ledger.ts";
import type { BudgetReservationReceipt, ModelRequestReservation } from "../../../packages/workspace-service/src/budgets/ledger.ts";

function uuid(n: number): string {
    return `00000000-0000-4000-8000-${n.toString(16).padStart(12, "0")}`;
}

function sha(text: string): string {
    return createHash("sha256").update(text).digest("hex");
}

function request(operationId: string, parent: string, ordinal: number, previous?: string): ModelRequestLink {
    return {
        schemaVersion: 1,
        operationId,
        parentPromptOperationId: parent,
        sessionId: uuid(901),
        attemptId: uuid(902),
        requestOrdinal: ordinal,
        ...(previous === undefined ? {} : { previousModelOperationId: previous }),
        contextSnapshotRef: { id: uuid(800 + ordinal), digest: sha(`context:${parent}:${ordinal}`) },
        modelBindingRef: { id: uuid(950), version: "model-binding-v1", digest: sha("model-binding") },
        admissionEpoch: 7,
        requestDigest: sha(`request:${operationId}`),
    };
}

function reservation(link: ModelRequestLink, inputEstimate: number, reservedOutput: number, safetyMargin: number): ModelRequestReservation {
    return { ...link, inputEstimate, reservedOutput, safetyMargin };
}

function tempDirectory(): string {
    return mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-F08-budget-"));
}

function options(directory: string, limitTokens = 1_000): { directory: string; limitTokens: number; pricingVersion: string } {
    return { directory, limitTokens, pricingVersion: "pricing-v1" };
}

test("AP09.05 sequential R1/R2 keep distinct receipts and a non-double-counted parent total", () => {
    const directory = tempDirectory();
    try {
        const ledger = new BudgetLedger(options(directory));
        try {
            const parent = uuid(1);
            const first = ledger.reserve(reservation(request(uuid(11), parent, 1), 100, 200, 10));
            assert.equal(first.state, "reserved");
            assert.equal(first.cost, 310);
            assert.equal(first.sequence, 1);
            assert.equal(first.requestOrdinal, 1);
            assert.equal(ledger.remainingTokens(), 690);

            const settled = ledger.settle(uuid(11), { outcome: "exact", inputTokens: 90, outputTokens: 150, billingUnit: "token" });
            assert.equal(settled.state, "settled");
            assert.equal(settled.cost, 240);
            assert.equal(ledger.remainingTokens(), 760);

            const second = ledger.reserve(reservation(request(uuid(12), parent, 2, uuid(11)), 50, 100, 5));
            assert.equal(second.state, "reserved");
            assert.equal(second.cost, 155);
            assert.equal(second.requestOrdinal, 2);
            assert.notEqual(first.operationId, second.operationId);
            assert.notEqual(first.sequence, second.sequence);

            const summary = ledger.byParent(parent);
            assert.equal(summary.children.length, 2);
            assert.deepEqual(summary.children.map(child => child.requestOrdinal), [1, 2]);
            assert.deepEqual(summary.children.map(child => child.state), ["settled", "reserved"]);
            assert.equal(summary.totalCost, 395);
            assert.equal(ledger.remainingTokens(), 605);
            assert.equal(canonicalize(ledger.byParent(parent)), canonicalize(summary));
            assert.equal(ledger.remainingTokens(), 605);
            assert.deepEqual(ledger.pending(), [uuid(12)]);
            assert.equal(canonicalize(ledger.receipt(uuid(11))), canonicalize(settled));
            assert.equal(canonicalize(ledger.receipt(uuid(12))), canonicalize(second));
        } finally {
            ledger.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP09.05 identical replay returns a byte-identical receipt; a conflicting digest is rejected", () => {
    const directory = tempDirectory();
    try {
        const ledger = new BudgetLedger(options(directory));
        try {
            const parent = uuid(2);
            const original = reservation(request(uuid(21), parent, 1), 120, 180, 0);
            const first = ledger.reserve(original);
            assert.equal(first.cost, 300);
            const remainingAfterFirst = ledger.remainingTokens();
            assert.equal(remainingAfterFirst, 700);

            const replay = ledger.reserve(structuredClone(original));
            assert.equal(canonicalize(replay), canonicalize(first));
            assert.equal(ledger.remainingTokens(), remainingAfterFirst);

            const conflicting = structuredClone(original);
            conflicting.requestDigest = sha("different-request-manifest");
            assert.throws(() => ledger.reserve(conflicting), { code: "OperationConflict" });
            assert.equal(ledger.remainingTokens(), remainingAfterFirst);
            assert.equal(canonicalize(ledger.receipt(uuid(21))), canonicalize(first));

            const duplicateOrdinal = reservation(request(uuid(22), parent, 1), 10, 10, 0);
            assert.throws(() => ledger.reserve(duplicateOrdinal), { code: "OperationConflict" });
            assert.equal(ledger.remainingTokens(), remainingAfterFirst);
            assert.deepEqual(ledger.pending(), [uuid(21)]);
        } finally {
            ledger.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP09.05 racing reservations against one ledger admit exactly one under the shared limit", async () => {
    const directory = tempDirectory();
    try {
        const ledger = new BudgetLedger(options(directory, 500));
        try {
            const left = reservation(request(uuid(31), uuid(3), 1), 200, 190, 10);
            const right = reservation(request(uuid(32), uuid(4), 1), 200, 190, 10);
            const attempts = await Promise.all([
                Promise.resolve().then(() => ledger.reserve(left)).then(
                    receipt => ({ ok: true as const, receipt }),
                    error => ({ ok: false as const, error }),
                ),
                Promise.resolve().then(() => ledger.reserve(right)).then(
                    receipt => ({ ok: true as const, receipt }),
                    error => ({ ok: false as const, error }),
                ),
            ]);
            const accepted = attempts.filter(attempt => attempt.ok);
            const refused = attempts.filter(attempt => !attempt.ok);
            assert.equal(accepted.length, 1);
            assert.equal(refused.length, 1);
            assert.equal((refused[0] as { ok: false; error: { code: string } }).error.code, "ResourceBusy");
            assert.equal(ledger.remainingTokens(), 100);
            assert.ok(ledger.remainingTokens() >= 0);
            assert.equal(ledger.pending().length, 1);
            const winner = (accepted[0] as { ok: true; receipt: BudgetReservationReceipt }).receipt;
            assert.equal(ledger.byParent(winner.parentPromptOperationId).totalCost, 400);
        } finally {
            ledger.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP09.05 unknown usage and cancellation keep cost held until one explicit adjustment", () => {
    const directory = tempDirectory();
    try {
        const ledger = new BudgetLedger(options(directory));
        try {
            ledger.reserve(reservation(request(uuid(41), uuid(5), 1), 100, 100, 0));
            const unknown = ledger.settle(uuid(41), { outcome: "unknown" });
            assert.equal(unknown.state, "usage-unknown");
            assert.equal(unknown.cost, 200);
            assert.equal(ledger.remainingTokens(), 800);

            ledger.reserve(reservation(request(uuid(42), uuid(6), 1), 150, 150, 0));
            const cancelled = ledger.cancel(uuid(42));
            assert.equal(cancelled.state, "cancelled");
            assert.equal(cancelled.cost, 300);
            assert.equal(ledger.remainingTokens(), 500);
            assert.deepEqual(ledger.pending(), [uuid(41), uuid(42)]);

            assert.throws(() => ledger.adjust(uuid(42), { releaseTokens: 301 }), { code: "OperationConflict" });
            const released = ledger.adjust(uuid(42), { releaseTokens: 300 });
            assert.equal(released.cost, 0);
            assert.equal(released.state, "cancelled");
            assert.equal(ledger.remainingTokens(), 800);
            assert.throws(() => ledger.adjust(uuid(42), { releaseTokens: 1 }), { code: "OperationConflict" });
            assert.equal(ledger.remainingTokens(), 800);

            assert.throws(() => ledger.reserve(reservation(request(uuid(43), uuid(7), 1), 400, 400, 100)), { code: "ResourceBusy" });

            const reconciled = ledger.settle(uuid(41), { outcome: "exact", inputTokens: 40, outputTokens: 60, billingUnit: "token" });
            assert.equal(reconciled.state, "settled");
            assert.equal(reconciled.cost, 100);
            assert.equal(ledger.remainingTokens(), 900);
            assert.deepEqual(ledger.pending(), [uuid(42)]);
        } finally {
            ledger.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP09.05 late R1 usage during R2 reconciles only R1 and leaves R2 untouched", () => {
    const directory = tempDirectory();
    try {
        const ledger = new BudgetLedger(options(directory, 2_000));
        try {
            const parent = uuid(8);
            ledger.reserve(reservation(request(uuid(51), parent, 1), 100, 190, 10));
            ledger.reserve(reservation(request(uuid(52), parent, 2, uuid(51)), 150, 240, 10));
            const before = ledger.receipt(uuid(52));
            assert.ok(before);
            assert.equal(ledger.remainingTokens(), 1_300);

            const late = ledger.settle(uuid(51), { outcome: "exact", inputTokens: 100, outputTokens: 150, billingUnit: "token" });
            assert.equal(late.state, "settled");
            assert.equal(late.cost, 250);
            assert.equal(canonicalize(ledger.receipt(uuid(52))), canonicalize(before));
            assert.equal(ledger.receipt(uuid(52))?.state, "reserved");
            assert.equal(ledger.receipt(uuid(52))?.cost, 400);
            assert.equal(ledger.remainingTokens(), 1_350);

            const summary = ledger.byParent(parent);
            assert.deepEqual(summary.children.map(child => child.state), ["settled", "reserved"]);
            assert.equal(summary.totalCost, 650);
            assert.deepEqual(ledger.pending(), [uuid(52)]);
        } finally {
            ledger.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP09.05 reopening over the same directory restores identical receipts and tolerates a torn tail", () => {
    const directory = tempDirectory();
    try {
        const first = new BudgetLedger(options(directory, 2_000));
        let receipt1: BudgetReservationReceipt;
        let receipt2: BudgetReservationReceipt;
        let remaining: number;
        let pending: string[];
        try {
            const parent = uuid(9);
            first.reserve(reservation(request(uuid(61), parent, 1), 100, 200, 10));
            first.settle(uuid(61), { outcome: "exact", inputTokens: 90, outputTokens: 150, billingUnit: "token" });
            first.reserve(reservation(request(uuid(62), parent, 2, uuid(61)), 50, 100, 5));
            receipt1 = first.receipt(uuid(61))!;
            receipt2 = first.receipt(uuid(62))!;
            remaining = first.remainingTokens();
            pending = first.pending();
        } finally {
            first.close();
        }
        appendFileSync(join(directory, budgetLedgerFiles.journal), "{\"checksum\":\"torn-tail");

        const second = new BudgetLedger(options(directory, 2_000));
        let thirdReceipt: BudgetReservationReceipt;
        try {
            assert.equal(canonicalize(second.receipt(uuid(61))), canonicalize(receipt1));
            assert.equal(canonicalize(second.receipt(uuid(62))), canonicalize(receipt2));
            assert.equal(second.remainingTokens(), remaining);
            assert.deepEqual(second.pending(), pending);
            thirdReceipt = second.reserve(reservation(request(uuid(63), uuid(9), 3, uuid(62)), 10, 20, 1));
            assert.equal(thirdReceipt.sequence, receipt2.sequence + 1);
            assert.equal(second.remainingTokens(), remaining - 31);
            assert.equal(readFileSync(join(directory, budgetLedgerFiles.journal), "utf8").includes("torn-tail"), false);
        } finally {
            second.close();
        }

        const third = new BudgetLedger(options(directory, 2_000));
        try {
            assert.equal(canonicalize(third.receipt(uuid(61))), canonicalize(receipt1));
            assert.equal(canonicalize(third.receipt(uuid(62))), canonicalize(receipt2));
            assert.equal(canonicalize(third.receipt(uuid(63))), canonicalize(thirdReceipt));
            assert.equal(third.remainingTokens(), remaining - 31);
        } finally {
            third.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP09.05 a corrupted journal tail refuses recovery without touching persisted bytes", () => {
    const directory = tempDirectory();
    try {
        const ledger = new BudgetLedger(options(directory));
        try {
            ledger.reserve(reservation(request(uuid(71), uuid(10), 1), 10, 10, 0));
            ledger.reserve(reservation(request(uuid(72), uuid(11), 1), 10, 10, 0));
        } finally {
            ledger.close();
        }
        const journalPath = join(directory, budgetLedgerFiles.journal);
        const lines = readFileSync(journalPath, "utf8").split("\n").filter(line => line.length > 0);
        assert.ok(lines.length >= 2);
        const entry = JSON.parse(lines[0]) as { payload: { sequence: number } };
        entry.payload.sequence = 999;
        const corrupted = [canonicalize(entry), ...lines.slice(1)].join("\n") + "\n";
        writeFileSync(journalPath, corrupted);

        assert.throws(() => new BudgetLedger(options(directory)), { code: "StateCorrupt" });
        assert.equal(readFileSync(journalPath, "utf8"), corrupted);
        assert.equal(existsSync(join(directory, budgetLedgerFiles.lock)), false);
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP09.05 journal compaction folds entries into a snapshot without changing receipts", () => {
    const directory = tempDirectory();
    const limit = 10_000;
    const receipts: BudgetReservationReceipt[] = [];
    try {
        const ledger = new BudgetLedger(options(directory, limit));
        try {
            for (let index = 1; index <= 70; index++) {
                receipts.push(ledger.reserve(reservation(request(uuid(1_000 + index), uuid(index), 1), 10, 10, 0)));
            }
            assert.equal(ledger.remainingTokens(), limit - 70 * 20);
        } finally {
            ledger.close();
        }
        assert.equal(existsSync(join(directory, budgetLedgerFiles.snapshot)), true);

        const reopened = new BudgetLedger(options(directory, limit));
        try {
            for (const receipt of receipts) {
                assert.equal(canonicalize(reopened.receipt(receipt.operationId)), canonicalize(receipt));
            }
            assert.equal(reopened.remainingTokens(), limit - 70 * 20);
            assert.equal(reopened.pending().length, 70);
        } finally {
            reopened.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});
