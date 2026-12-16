// F10 容量/钉/清理：AP13.05 并发预留与 AP13.06 低水位/写阻塞/恢复边界。
// 真实填盘只在隔离临时卷执行；CI 默认卷使用明确 skip 并记录原因，绝不伪造填盘结果。

import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import {
    existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, renameSync, rmdirSync, rmSync, statSync, writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import type { DataRootIdentity } from "../../../packages/contracts/src/index.ts";
import { CapacityLedger, capacityLedgerFiles } from "../../../packages/workspace-service/src/storage/capacity.ts";
import type { CapacityPolicy, VolumeProbe } from "../../../packages/workspace-service/src/storage/capacity.ts";
import { RetentionPinRegistry } from "../../../packages/workspace-service/src/storage/pins.ts";
import { CleanupService } from "../../../packages/workspace-service/src/storage/cleanup.ts";
import type { CleanupCandidateInput, CleanupPreviewInput } from "../../../packages/workspace-service/src/storage/cleanup.ts";

function uuid(n: number): string {
    return `00000000-0000-4000-8000-${n.toString(16).padStart(12, "0")}`;
}

function sha(bytes: Uint8Array | string): string {
    return createHash("sha256").update(bytes).digest("hex");
}

function tempDirectory(): string {
    return mkdtempSync(join(realpathSync.native(tmpdir()), "AgentLauncher-tests-F10-storage-"));
}

// Force a real atomic replacement failure without filling the shared test volume.
function blockReplacement(path: string, run: () => void): void {
    const saved = path + ".saved";
    renameSync(path, saved);
    mkdirSync(path);
    try {
        run();
    } finally {
        rmdirSync(path);
        renameSync(saved, path);
    }
}

interface FakeVolume extends VolumeProbe {
    free: number;
}

function fakeVolume(free: number): FakeVolume {
    const probe: FakeVolume = {
        free,
        identify() {
            return { volumeIdentity: "vol-test", realPathIdentity: "fixture:root" };
        },
        freeBytes() {
            return probe.free;
        },
    };
    return probe;
}

const policy: CapacityPolicy = {
    lowWaterBytes: 1_000, controlReserveBytes: 2_000, writeBlockFloorBytes: 500, batchBytes: 256,
};

function ledgerOptions(directory: string, volume: FakeVolume, overrides: { authorityEpoch?: string } = {}) {
    return {
        directory,
        hostAuthorityId: uuid(1),
        authorityEpoch: overrides.authorityEpoch ?? uuid(2),
        volumePath: directory,
        probe: volume,
        policy,
    };
}

function request(ordinal: number, maxBytes: number, overrides: Record<string, unknown> = {}) {
    return {
        rootId: uuid(10), operationId: uuid(100 + ordinal), purpose: `writer-${ordinal}`,
        estimatedBytes: Math.floor(maxBytes / 2), maxBytes,
        expiresAt: new Date(Date.now() + 3_600_000).toISOString(),
        ...overrides,
    };
}

test("AP13.05 sixteen concurrent reservations settle as distinct durable commitments", () => {
    const directory = tempDirectory();
    try {
        const volume = fakeVolume(100_000);
        const ledger = new CapacityLedger(ledgerOptions(directory, volume));
        try {
            const reservations = Array.from({ length: 16 }, (_, index) => ledger.reserve(request(index, 1_000)));
            assert.equal(new Set(reservations.map(record => record.id)).size, 16);
            assert.ok(reservations.every(record => record.state === "reserved" && record.consumedBytes === 0));
            const snapshot = ledger.snapshot();
            assert.equal(snapshot.reservedBytes, 16_000);
            assert.equal(snapshot.state, "normal");
            assert.equal(snapshot.volumeIdentity, "vol-test");
            assert.deepEqual(snapshot.blockedProducers, []);
            assert.ok(capacityLedgerFiles(directory).includes("capacity-state.json"));
        } finally {
            ledger.close();
        }
        const reopened = new CapacityLedger(ledgerOptions(directory, volume));
        try {
            assert.equal(reopened.snapshot().reservedBytes, 16_000);
            assert.equal(reopened.snapshot().observationToken, 2);
            const persisted = JSON.parse(readFileSync(join(directory, "capacity-state.json"), "utf8")) as {
                payload: { reservations: Array<{ id: string }> };
            };
            assert.equal(persisted.payload.reservations.length, 16);
            assert.equal(reopened.reservation(persisted.payload.reservations[0].id)?.state, "reserved");
        } finally {
            reopened.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.05 concurrent reservations never oversubscribe the same observation budget", () => {
    const directory = tempDirectory();
    try {
        // ordinary available = 12000 - 2000 control - 1000 low water = 9000.
        const ledger = new CapacityLedger(ledgerOptions(directory, fakeVolume(12_000)));
        try {
            const accepted = [];
            const rejected = [];
            for (let index = 0; index < 16; index += 1) {
                try {
                    accepted.push(ledger.reserve(request(index, 1_000)));
                } catch (error) {
                    rejected.push(error);
                }
            }
            assert.equal(accepted.length, 9);
            assert.equal(rejected.length, 7);
            assert.ok(rejected.every(error => (error as { code?: string }).code === "StorageCapacityExceeded"));
            assert.equal(ledger.snapshot().reservedBytes, 9_000);
            assert.equal(new Set(ledger.snapshot().blockedProducers).size, 0);
            assert.throws(() => ledger.reserve(request(30, 1)), { code: "StorageCapacityExceeded" });
        } finally {
            ledger.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.05 control receipts keep a reserved budget ordinary writers cannot consume", () => {
    const directory = tempDirectory();
    try {
        // ordinary available = 10000 - 2000 - 1000 = 7000.
        const ledger = new CapacityLedger(ledgerOptions(directory, fakeVolume(10_000)));
        try {
            const ordinary = ledger.reserve(request(1, 7_000, { purpose: "attachment-log" }));
            assert.equal(ordinary.control, false);
            assert.throws(() => ledger.reserve(request(2, 7_001, { purpose: "attachment-log-2" })), { code: "StorageCapacityExceeded" });
            const control = ledger.reserve(request(3, 2_000, { purpose: "control-receipt", control: true }));
            assert.equal(control.control, true);
            assert.throws(() => ledger.reserve(request(4, 2_001, { purpose: "control-receipt-2", control: true })),
                { code: "StorageCapacityExceeded" });
            // 控制预留不进入普通可用额度，普通预留也不消耗控制预算。
            assert.equal(ledger.snapshot().reservedBytes, 9_000);
            const released = ledger.release(control.id, { producerStopped: true });
            assert.equal(released.state, "released");
            assert.equal(ledger.snapshot().reservedBytes, 7_000);
            const controlAgain = ledger.reserve(request(5, 2_000, { purpose: "control-receipt-3", control: true }));
            assert.equal(controlAgain.state, "reserved");
        } finally {
            ledger.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.06 low water and write-blocked escalate, recovering requires explicit recovery", () => {
    const directory = tempDirectory();
    try {
        const volume = fakeVolume(100_000);
        const ledger = new CapacityLedger(ledgerOptions(directory, volume));
        try {
            const first = ledger.reserve(request(1, 1_000));
            volume.free = 800;
            const low = ledger.observe();
            assert.equal(low.state, "low");
            assert.deepEqual(low.blockedProducers, [first.id]);
            assert.throws(() => ledger.reserve(request(2, 1_000)), { code: "StorageCapacityExceeded" });
            const control = ledger.reserve(request(3, 1_000, { purpose: "control-receipt", control: true }));
            assert.equal(control.state, "reserved");

            volume.free = 400;
            assert.equal(ledger.observe().state, "write-blocked");
            assert.throws(() => ledger.reserve(request(4, 1_000)), { code: "StorageCapacityExceeded" });

            volume.free = 100_000;
            assert.equal(ledger.observe().state, "recovering");
            assert.throws(() => ledger.reserve(request(5, 1_000)), { code: "StorageCapacityExceeded" });
            assert.equal(ledger.acknowledgeRecovery().state, "normal");
            const recovered = ledger.reserve(request(6, 1_000));
            assert.equal(recovered.state, "reserved");
        } finally {
            ledger.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.06 admission rechecks actual free space before another root can reuse consumed bytes", () => {
    const directory = tempDirectory();
    try {
        const volume = fakeVolume(4_000);
        const ledger = new CapacityLedger(ledgerOptions(directory, volume));
        try {
            const first = ledger.reserve(request(1, 1_000));
            ledger.consume(first.id, 200);
            volume.free -= 200;
            const second = request(2, 200, { rootId: uuid(11) });
            assert.throws(() => ledger.reserve(second), { code: "StorageCapacityExceeded" });
            assert.equal(ledger.snapshot().freeBytes, 3_800);
            assert.equal(ledger.snapshot().reservedBytes, 800);
            ledger.commit(first.id);
            const observed = ledger.snapshot();
            volume.free = 3_200;
            assert.throws(() => ledger.reserve({ ...second, expectedObservationToken: observed.observationToken }),
                { code: "StorageReservationConflict" });
            assert.equal(ledger.reserve(second).maxBytes, 200);
            volume.identify = () => undefined;
            assert.throws(() => ledger.reserve(request(3, 1)), { code: "StorageUnavailable" });
        } finally {
            ledger.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.06 refused admission keeps the recovery barrier after reopening the ledger", () => {
    const directory = tempDirectory();
    try {
        const volume = fakeVolume(4_000);
        const options = ledgerOptions(directory, volume);
        const ledger = new CapacityLedger(options);
        try {
            ledger.reserve(request(1, 500));
            volume.free = 400;
            assert.throws(() => ledger.reserve(request(2, 100)), { code: "StorageCapacityExceeded" });
            assert.equal(ledger.snapshot().state, "write-blocked");
        } finally {
            ledger.close();
        }
        volume.free = 4_000;
        const reopened = new CapacityLedger(options);
        try {
            assert.equal(reopened.snapshot().state, "recovering");
            assert.equal(reopened.snapshot().reservedBytes, 500);
            assert.throws(() => reopened.reserve(request(2, 100)), { code: "StorageCapacityExceeded" });
            assert.equal(reopened.acknowledgeRecovery().state, "normal");
            assert.equal(reopened.reserve(request(2, 100)).state, "reserved");
        } finally {
            reopened.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

for (const retryFree of [400, 4_000]) {
    test(`AP13.06 failed barrier write is retried before refusing admission at ${retryFree} free bytes`, () => {
        const directory = tempDirectory();
        try {
            const volume = fakeVolume(4_000);
            const options = ledgerOptions(directory, volume);
            const ledger = new CapacityLedger(options);
            try {
                ledger.reserve(request(1, 500));
                volume.free = 400;
                const retry = request(2, 100);
                blockReplacement(join(directory, "capacity-state.json"), () => {
                    assert.throws(() => ledger.reserve(retry), { code: "StorageWriteFailed" });
                });
                volume.free = retryFree;
                assert.throws(() => ledger.reserve(retry), { code: "StorageCapacityExceeded" });
                assert.equal(ledger.snapshot().state, retryFree === 400 ? "write-blocked" : "recovering");
            } finally {
                ledger.close();
            }
            volume.free = 4_000;
            const reopened = new CapacityLedger(options);
            try {
                assert.equal(reopened.snapshot().state, "recovering");
                assert.equal(reopened.snapshot().reservedBytes, 500);
                assert.throws(() => reopened.reserve(request(3, 100)), { code: "StorageCapacityExceeded" });
                assert.equal(reopened.acknowledgeRecovery().state, "normal");
                assert.equal(reopened.reserve(request(3, 100)).state, "reserved");
            } finally {
                reopened.close();
            }
        } finally {
            rmSync(directory, { recursive: true, force: true });
        }
    });
}

test("AP13.06 gradual recovery still needs a durable acknowledgement before admitting writers", () => {
    const directory = tempDirectory();
    try {
        const volume = fakeVolume(4_000);
        const ledger = new CapacityLedger(ledgerOptions(directory, volume));
        try {
            const producer = ledger.reserve(request(1, 500));
            ledger.reserve(request(2, 100, { control: true }));
            volume.free = 400;
            assert.equal(ledger.observe().state, "write-blocked");
            volume.free = 800;
            ledger.observe();
            volume.free = 4_000;
            const recovered = ledger.observe();
            assert.equal(recovered.state, "recovering");
            assert.deepEqual(recovered.blockedProducers, [producer.id]);
            blockReplacement(join(directory, "capacity-state.json"), () => {
                assert.throws(() => ledger.acknowledgeRecovery(), { code: "StorageWriteFailed" });
            });
            assert.throws(() => ledger.reserve(request(3, 1)), { code: "StorageCapacityExceeded" });
            assert.equal(ledger.acknowledgeRecovery().state, "normal");
            assert.equal(ledger.reserve(request(3, 1)).state, "reserved");
        } finally {
            ledger.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.06 release refuses active producers until stopped, and commit keeps consumed bytes", () => {
    const directory = tempDirectory();
    try {
        const ledger = new CapacityLedger(ledgerOptions(directory, fakeVolume(100_000)));
        try {
            const active = ledger.reserve(request(1, 1_000));
            ledger.consume(active.id, 128);
            assert.throws(() => ledger.release(active.id), { code: "StorageReservationConflict" });
            assert.equal(ledger.release(active.id, { producerStopped: true }).state, "released");

            const expired = ledger.reserve(request(2, 1_000, {
                expiresAt: new Date(Date.now() - 1_000).toISOString(),
            }));
            assert.throws(() => ledger.release(expired.id), { code: "StorageReservationConflict" });
            assert.equal(ledger.release(expired.id, { producerStopped: true }).state, "released");

            const committed = ledger.reserve(request(3, 1_000));
            ledger.consume(committed.id, 400);
            const settled = ledger.commit(committed.id, { consumedBytes: 400 });
            assert.equal(settled.state, "committed");
            assert.equal(settled.consumedBytes, 400);
            assert.equal(ledger.snapshot().reservedBytes, 0);
            assert.throws(() => ledger.consume(committed.id, 1), { code: "StorageReservationConflict" });
            assert.throws(() => ledger.reserve(request(4, 0)), { code: "InvalidContract" });
        } finally {
            ledger.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.06 failed capacity writes preserve commitments and allow a single retry", () => {
    const directory = tempDirectory();
    try {
        const volume = fakeVolume(4_000);
        const ledger = new CapacityLedger(ledgerOptions(directory, volume));
        try {
            const first = ledger.reserve(request(1, 700));
            const second = request(2, 300, { rootId: uuid(11) });
            blockReplacement(join(directory, "capacity-state.json"), () => {
                for (const action of [
                    () => ledger.consume(first.id, 100),
                    () => ledger.commit(first.id),
                    () => ledger.release(first.id, { producerStopped: true }),
                    () => ledger.reserve(second),
                ]) {
                    assert.throws(action, { code: "StorageWriteFailed" });
                    assert.deepEqual(ledger.reservation(first.id), first);
                    assert.equal(ledger.snapshot().reservedBytes, 700);
                }
            });
            assert.throws(() => ledger.reserve(request(3, 301)), { code: "StorageCapacityExceeded" });
            ledger.reserve(second);
            assert.equal(ledger.snapshot().reservedBytes, 1_000);
        } finally {
            ledger.close();
        }
        const reopened = new CapacityLedger(ledgerOptions(directory, volume));
        try {
            assert.equal(reopened.snapshot().reservedBytes, 1_000);
        } finally {
            reopened.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.05 observation-token CAS rejects reservations planned against a stale snapshot", () => {
    const directory = tempDirectory();
    try {
        const volume = fakeVolume(100_000);
        const ledger = new CapacityLedger(ledgerOptions(directory, volume));
        try {
            const observed = ledger.observe();
            volume.free = 90_000;
            ledger.observe();
            assert.throws(() => ledger.reserve(request(1, 1_000, { expectedObservationToken: observed.observationToken })),
                { code: "StorageReservationConflict" });
            const current = ledger.snapshot();
            const accepted = ledger.reserve(request(2, 1_000, { expectedObservationToken: current.observationToken }));
            assert.equal(accepted.state, "reserved");
        } finally {
            ledger.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.05 capacity state survives reopen, rejects double-open, wrong authority and tampering", () => {
    const directory = tempDirectory();
    try {
        const volume = fakeVolume(100_000);
        const ledger = new CapacityLedger(ledgerOptions(directory, volume));
        const reservation = ledger.reserve(request(1, 1_000));
        assert.ok(capacityLedgerFiles(directory).includes("capacity.lock"));
        assert.throws(() => new CapacityLedger(ledgerOptions(directory, volume)), { code: "OperationConflict" });
        ledger.close();
        assert.equal(capacityLedgerFiles(directory).includes("capacity.lock"), false);
        const reopened = new CapacityLedger(ledgerOptions(directory, volume));
        try {
            assert.deepEqual(reopened.reservation(reservation.id), reservation);
            assert.equal(reopened.snapshot().reservedBytes, 1_000);
        } finally {
            reopened.close();
        }
        assert.throws(() => new CapacityLedger(ledgerOptions(directory, volume, { authorityEpoch: uuid(99) })),
            { code: "HostAuthorityConflict" });

        const statePath = join(directory, "capacity-state.json");
        const parsed = JSON.parse(readFileSync(statePath, "utf8")) as { checksum: string; payload: { reservations: unknown[] } };
        parsed.checksum = sha("tampered");
        writeFileSync(statePath, JSON.stringify(parsed));
        assert.throws(() => new CapacityLedger(ledgerOptions(directory, volume)), { code: "StateCorrupt" });
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.06 write-blocked volume still admits control receipts; real fill stays blocked without an isolated volume", t => {
    // 真实写满会破坏共享测试盘：仅当显式提供专用隔离卷时才允许做真实填充试验。
    // 当前环境没有隔离卷，如实记录受阻证据，不伪造写满结果。
    const isolatedRoot = process.env.EMBIT_CAPACITY_TRIAL_ROOT;
    if (isolatedRoot === undefined || isolatedRoot.length === 0) {
        t.diagnostic("blocked: real disk-fill trial needs EMBIT_CAPACITY_TRIAL_ROOT on a dedicated isolated volume; " +
            "probe-level write-blocked and control-budget behavior are asserted instead");
    } else {
        t.diagnostic(`isolated volume supplied at ${isolatedRoot}; probe-level assertions still run under the fixture double`);
    }
    const directory = tempDirectory();
    try {
        const volume = fakeVolume(100_000);
        const ledger = new CapacityLedger(ledgerOptions(directory, volume));
        try {
            volume.free = 100;
            ledger.observe();
            assert.equal(ledger.snapshot().state, "write-blocked");
            // 普通写入持有，控制回执预算仍可预留：停止控制不被满盘拖住。
            assert.throws(() => ledger.reserve(request(9, 1_000)), { code: "StorageCapacityExceeded" });
            const control = ledger.reserve(request(10, 1_500, { control: true }));
            assert.equal(control.control, true);
            assert.equal(control.state, "reserved");
        } finally {
            ledger.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

function shaFile(path: string): string {
    return sha(readFileSync(path));
}

function candidate(root: string, name: string, content: string, overrides: Partial<CleanupCandidateInput> = {}): CleanupCandidateInput {
    const path = join(root, name);
    writeFileSync(path, content);
    return {
        ref: `cache:${name}`, path, kind: "content-cache", hash: sha(content),
        bytes: Buffer.byteLength(content), containsUserContent: false, ...overrides,
    };
}

function rootIdentity(root: string): DataRootIdentity {
    return {
        schemaVersion: 1, rootId: uuid(700), canonicalPath: realpathSync.native(root),
        volumeIdentity: "vol-test", realPathIdentity: "fixture:root",
    };
}

test("AP13.06 pins protect active references and cleanup only deletes provably regenerable content", () => {
    const directory = tempDirectory();
    const root = join(directory, "root");
    const quarantine = join(directory, "quarantine");
    try {
        mkdirSync(root, { recursive: true });
        const pins = new RetentionPinRegistry({ directory: join(directory, "pins") });
        const cleanup = new CleanupService(pins, { quarantineDirectory: quarantine });
        const active = candidate(root, "active.cache", "active bytes");
        const stale = candidate(root, "stale.cache", "stale bytes");
        pins.pin({
            artifactOrGenerationId: active.ref, reason: "active-operation", ownerRef: uuid(800),
            releaseCondition: "operation settles",
        });
        const plan = cleanup.preview({
            rootIdentity: rootIdentity(root),
            candidates: [active, stale],
            activeReaderRevision: 3,
            permissionEpoch: 1,
        } satisfies CleanupPreviewInput);
        assert.deepEqual(plan.excludedRefs, [{ ref: active.ref, reason: "pinned" }]);
        assert.deepEqual(plan.candidateRefs, [stale.ref]);

        assert.throws(() => pins.verifyCandidate(active.ref, pins.revision()), { code: "RetentionPinned" });
        const receipt = cleanup.apply(plan, { operationId: uuid(801), planHash: plan.planHash });
        assert.deepEqual(receipt.removedRefs, [stale.ref]);
        assert.equal(receipt.reclaimedBytes, stale.bytes);
        assert.equal(existsSync(stale.path), false);
        assert.equal(existsSync(active.path), true);

        const userOriginal = candidate(root, "document.txt", "user original", { containsUserContent: true });
        assert.throws(() => cleanup.preview({
            rootIdentity: rootIdentity(root), candidates: [userOriginal],
            activeReaderRevision: 4, permissionEpoch: 1,
        }), { code: "PermissionDenied" });
        const notRegenerable = candidate(root, "notes.db", "notes", { kind: "user-document" as CleanupCandidateInput["kind"] });
        assert.throws(() => cleanup.preview({
            rootIdentity: rootIdentity(root), candidates: [notRegenerable],
            activeReaderRevision: 4, permissionEpoch: 1,
        }), { code: "PermissionDenied" });
        const outside = join(directory, "outside.cache");
        writeFileSync(outside, "outside bytes");
        assert.throws(() => cleanup.preview({
            rootIdentity: rootIdentity(root),
            candidates: [{
                ref: "cache:outside", path: outside, kind: "content-cache", hash: shaFile(outside),
                bytes: statSync(outside).size, containsUserContent: false,
            }],
            activeReaderRevision: 4, permissionEpoch: 1,
        }), { code: "PermissionDenied" });
        pins.close();
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.06 cleanup retains every alias of a pinned file regardless of candidate order", () => {
    const directory = tempDirectory();
    try {
        const pins = new RetentionPinRegistry({ directory: join(directory, "pins") });
        const cleanup = new CleanupService(pins, { quarantineDirectory: join(directory, "quarantine") });
        const live = candidate(directory, "live.cache", "evidence");
        const alias = { ...live, ref: "cache:other" };
        pins.pin({
            artifactOrGenerationId: live.ref, reason: "effect-unknown", ownerRef: uuid(800),
            releaseCondition: "operation reconciled",
        });
        for (const candidates of [[live, alias], [alias, live]]) {
            const plan = cleanup.preview({
                rootIdentity: rootIdentity(directory), candidates, activeReaderRevision: 1, permissionEpoch: 1,
            });
            const receipt = cleanup.apply(plan, { operationId: randomUUID(), planHash: plan.planHash });
            assert.equal(existsSync(live.path), true);
            assert.equal(shaFile(live.path), live.hash);
            assert.equal(receipt.reclaimedBytes, 0);
            assert.equal(plan.bytes, 0);
            assert.deepEqual(receipt.retainedRefs.map(entry => entry.ref).sort(), [live.ref, alias.ref].sort());
        }
        pins.close();
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.06 incomplete cleanup inventory cannot omit a protected file or dependency after reopen", () => {
    const directory = tempDirectory();
    try {
        const options = { directory: join(directory, "pins") };
        const quarantine = { quarantineDirectory: join(directory, "quarantine") };
        const pins = new RetentionPinRegistry(options);
        const cleanup = new CleanupService(pins, quarantine);
        const live = candidate(directory, "active.cache", "unknown effect");
        const dependency = candidate(directory, "dep.cache", "evidence");
        const alias = { ...live, ref: "cache:alias" };
        const input = { rootIdentity: rootIdentity(directory), activeReaderRevision: 1, permissionEpoch: 1 };
        const pin = pins.pin({
            artifactOrGenerationId: live.ref, reason: "effect-unknown", ownerRef: uuid(800),
            dependencyRefs: [dependency.ref], releaseCondition: "operation reconciled",
        });
        assert.equal(cleanup.preview({ ...input, candidates: [live, dependency, alias] }).bytes, 0);
        pins.close();
        const reopened = new RetentionPinRegistry(options);
        try {
            const service = new CleanupService(reopened, quarantine);
            const earlier = new RetentionPinRegistry({ directory: join(directory, "earlier") });
            earlier.pin({
                artifactOrGenerationId: dependency.ref, reason: "session", ownerRef: uuid(801),
                releaseCondition: "session archived",
            });
            const oldPlan = new CleanupService(earlier, quarantine).preview({ ...input, candidates: [dependency, alias] });
            earlier.close();
            assert.equal(oldPlan.pinSnapshotRevision, reopened.revision());
            assert.deepEqual(oldPlan.candidateRefs, [alias.ref]);
            assert.throws(() => service.apply(oldPlan, { operationId: randomUUID(), planHash: oldPlan.planHash }),
                { code: "CleanupPlanStale" });
            const absent = { ...live, path: join(directory, "absent.cache") };
            for (const candidates of [[alias], [dependency, alias], [absent, dependency, alias],
                [live, { ...dependency, ref: "cache:other" }]]) {
                const plan = service.preview({ ...input, candidates });
                const receipt = service.apply(plan, { operationId: randomUUID(), planHash: plan.planHash });
                assert.deepEqual(receipt.removedRefs, []);
                assert.equal(receipt.reclaimedBytes, 0);
                assert.ok(receipt.retainedRefs.some(entry => entry.reason === "pin-mapping-incomplete"));
                assert.equal(shaFile(live.path), live.hash);
                assert.equal(shaFile(dependency.path), dependency.hash);
            }
            assert.throws(() => service.preview({ ...input, candidates: [{ ...live, path: directory }, dependency, alias] }),
                { code: "PermissionDenied" });
            reopened.release(pin.id);
            const fresh = service.preview({ ...input, candidates: [alias] });
            assert.deepEqual(fresh.candidateRefs, [alias.ref]);
        } finally {
            reopened.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.06 cleanup rechecks pin generation and per-item identity before deleting", () => {
    const directory = tempDirectory();
    const root = join(directory, "root");
    try {
        mkdirSync(root, { recursive: true });
        const pins = new RetentionPinRegistry({ directory: join(directory, "pins") });
        const cleanup = new CleanupService(pins, { quarantineDirectory: join(directory, "quarantine") });
        const stalePlanCandidate = candidate(root, "generation.cache", "generation bytes");
        const evidenceCandidate = candidate(root, "evidence.cache", "evidence bytes");
        const plan = cleanup.preview({
            rootIdentity: rootIdentity(root),
            candidates: [stalePlanCandidate, evidenceCandidate],
            activeReaderRevision: 1, permissionEpoch: 1,
        });
        // 预览后又出现新引用：生成代推进使旧计划整体 stale。
        pins.pin({
            artifactOrGenerationId: "session:new", reason: "session", ownerRef: uuid(900),
            releaseCondition: "session archived",
        });
        assert.throws(() => cleanup.apply(plan, { operationId: uuid(901), planHash: plan.planHash }),
            { code: "CleanupPlanStale" });

        const session = candidate(root, "session.cache", "session bytes", { ref: "session:new" });
        const fresh = cleanup.preview({
            rootIdentity: rootIdentity(root),
            candidates: [stalePlanCandidate, evidenceCandidate, session],
            activeReaderRevision: 1, permissionEpoch: 1,
        });
        // 内容被改写后执行：逐项保留而不是删除未验证字节。
        writeFileSync(evidenceCandidate.path, "rewritten bytes");
        const receipt = cleanup.apply(fresh, { operationId: uuid(902), planHash: fresh.planHash });
        assert.deepEqual(receipt.removedRefs, [stalePlanCandidate.ref]);
        assert.deepEqual(receipt.retainedRefs, [
            { ref: session.ref, reason: "pinned" }, { ref: evidenceCandidate.ref, reason: "content-changed" },
        ]);
        assert.equal(shaFile(session.path), session.hash);
        assert.equal(existsSync(evidenceCandidate.path), true);
        assert.throws(() => cleanup.apply(fresh, { operationId: uuid(903), planHash: "0".repeat(64) }),
            { code: "PreviewStale" });
        pins.close();
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.06 failed pin writes cannot clear live dependencies or fake a durable retry", () => {
    const directory = tempDirectory();
    try {
        const pins = new RetentionPinRegistry({ directory });
        const cleanup = new CleanupService(pins, { quarantineDirectory: join(directory, "quarantine") });
        const live = candidate(directory, "live.cache", "live bytes");
        const pin = pins.pin({
            artifactOrGenerationId: "backup:b1", reason: "backup", ownerRef: uuid(910),
            dependencyRefs: [live.ref], releaseCondition: "backup retention release",
        });
        const next = {
            artifactOrGenerationId: "session:s2", reason: "session" as const,
            ownerRef: uuid(911), releaseCondition: "session closed",
        };
        const revision = pins.revision();
        blockReplacement(join(directory, "retention-pins.json"), () => {
            for (const action of [() => pins.release(pin.id), () => pins.releaseByOwner(pin.ownerRef), () => pins.pin(next)]) {
                assert.throws(action, { code: "StorageWriteFailed" });
                assert.equal(pins.revision(), revision);
                assert.deepEqual(pins.pins(), [pin]);
            }
        });
        const plan = cleanup.preview({
            rootIdentity: rootIdentity(directory), candidates: [live], activeReaderRevision: 1, permissionEpoch: 1,
        });
        assert.deepEqual(plan.excludedRefs, [{ ref: live.ref, reason: "pinned" }]);
        const added = pins.pin(next);
        pins.close();
        const reopened = new RetentionPinRegistry({ directory });
        try {
            assert.equal(reopened.revision(), revision + 1);
            assert.deepEqual(reopened.pinsFor(next.artifactOrGenerationId), [added]);
            assert.deepEqual(reopened.pinsFor(live.ref), [pin]);
        } finally {
            reopened.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("AP13.06 pinned artifacts persist across registry reopen with the same generation", () => {
    const directory = tempDirectory();
    try {
        const pins = new RetentionPinRegistry({ directory });
        const pin = pins.pin({
            artifactOrGenerationId: "backup:b1", reason: "backup", ownerRef: uuid(910),
            dependencyRefs: ["session:s1"], releaseCondition: "backup retention release",
        });
        const revision = pins.revision();
        pins.close();
        const reopened = new RetentionPinRegistry({ directory });
        try {
            assert.equal(reopened.revision(), revision);
            assert.equal(reopened.isPinned("session:s1"), true);
            assert.deepEqual(reopened.pinsFor("backup:b1").map(item => item.id), [pin.id]);
            assert.equal(reopened.release(pin.id).id, pin.id);
            assert.equal(reopened.revision(), revision + 1);
            assert.equal(reopened.isPinned("session:s1"), false);
            assert.throws(() => reopened.release(randomUUID()), { code: "OperationConflict" });
        } finally {
            reopened.close();
        }
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});
