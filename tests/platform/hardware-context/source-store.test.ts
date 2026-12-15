import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { FileHardwareSourceStore } from "../../../packages/embedded-tools/src/hardware-context/source-store.ts";
import {
    HardwareSourceError,
    type HardwareSourceInput,
} from "../../../packages/embedded-tools/src/hardware-context/sources.ts";

const at = "2026-12-12T00:00:00.000Z";
const digest = "a".repeat(64);
const principal = { rootId: "root-1", principalIdentity: "dev" };

function input(overrides: Partial<HardwareSourceInput> = {}): HardwareSourceInput {
    return {
        sourceId: "source-1",
        contentDigest: digest,
        format: "kicad-netlist",
        parserVersion: "kicad-netlist/1",
        project: "demo",
        target: "board",
        boardRevision: "rev-a",
        scope: { kind: "public" },
        ...overrides,
    };
}

function fileOf(sourceId: string): string {
    return createHash("sha256").update(sourceId, "utf8").digest("hex") + ".json";
}

function withStore(run: (root: string, store: FileHardwareSourceStore) => void): void {
    const root = mkdtempSync(join(tmpdir(), "embit-source-store-"));
    try { run(root, new FileHardwareSourceStore(root)); }
    finally { rmSync(root, { recursive: true, force: true }); }
}

test("source records persist exactly and exact re-registration does not rewrite bytes", () => {
    withStore((root, store) => {
        const first = store.register(input(), at);
        const path = join(root, "sources", fileOf("source-1"));
        const bytes = readFileSync(path);
        const second = store.register(input(), "2026-12-12T00:01:00.000Z");
        assert.deepEqual(second, first);
        assert.deepEqual(readFileSync(path), bytes);

        const reopened = new FileHardwareSourceStore(root);
        assert.deepEqual(reopened.get("source-1"), first);
        assert.deepEqual(reopened.list(), [first]);
    });
});

test("revocation survives reopen and cannot be silently reactivated", () => {
    withStore((root, store) => {
        store.register(input(), at);
        const revoked = store.revoke("source-1", "2026-12-12T00:05:00.000Z", "license withdrawn");
        assert.equal(revoked.status, "revoked");

        const reopened = new FileHardwareSourceStore(root);
        assert.deepEqual(reopened.get("source-1"), revoked);
        assert.throws(
            () => reopened.register(input(), "2026-12-12T00:06:00.000Z"),
            (error: unknown) => error instanceof HardwareSourceError && error.code === "SourceConflict",
        );
        const again = reopened.revoke("source-1", "2026-12-12T00:07:00.000Z", "second");
        assert.deepEqual(again, revoked);
    });
});

test("stale instances cannot overwrite another instance's registration", () => {
    withStore((root, store) => {
        const first = store.register(input(), at);
        const path = join(root, "sources", fileOf("source-1"));
        const bytes = readFileSync(path);
        const stale = new FileHardwareSourceStore(root);
        const again = stale.register(input(), "2026-12-12T00:01:00.000Z");
        assert.deepEqual(again, first);
        assert.deepEqual(readFileSync(path), bytes);
        assert.deepEqual(stale.list(), [first]);
        assert.deepEqual(readdirSync(join(root, "sources")).filter(name => name.endsWith(".lock")), []);
    });
});

test("stale instances cannot undo a durable revocation", () => {
    withStore((root, store) => {
        store.register(input(), at);
        const stale = new FileHardwareSourceStore(root);
        const revoked = new FileHardwareSourceStore(root).revoke("source-1", "2026-12-12T00:05:00.000Z", "withdrawn");
        assert.throws(
            () => stale.register(input(), "2026-12-12T00:06:00.000Z"),
            (error: unknown) => error instanceof HardwareSourceError && error.code === "SourceConflict",
        );
        assert.deepEqual(stale.revoke("source-1", "2026-12-12T00:07:00.000Z"), revoked);
        assert.deepEqual(new FileHardwareSourceStore(root).get("source-1"), revoked);
        assert.deepEqual(stale.query(principal), [], "default query must not return the stale active snapshot");
        assert.deepEqual(stale.query(principal, { status: "revoked" }), [revoked]);
    });
});

test("query sees sources registered by another store instance after this instance loaded", () => {
    withStore((root) => {
        const stale = new FileHardwareSourceStore(root);
        const current = new FileHardwareSourceStore(root);
        current.register(input(), at);
        assert.deepEqual(stale.query(principal).map(record => record.sourceId), ["source-1"]);
    });
});

test("query fails closed when a loaded durable record becomes corrupt", () => {
    withStore((root, store) => {
        store.register(input(), at);
        const path = join(root, "sources", fileOf("source-1"));
        writeFileSync(path, "{", "utf8");
        assert.throws(
            () => store.query(principal),
            (error: unknown) => error instanceof HardwareSourceError && error.code === "SourceInvalid",
        );
    });
});

test("query filters by visibility, identity fields and status", () => {
    withStore((root, store) => {
        store.register(input({ sourceId: "public" }), at);
        store.register(input({
            sourceId: "local-1", target: "board-2",
            scope: { kind: "root-local", rootId: "root-1", principalIdentity: "dev" },
        }), at);
        store.register(input({
            sourceId: "local-2",
            scope: { kind: "root-local", rootId: "root-2", principalIdentity: "dev" },
        }), at);
        store.register(input({ sourceId: "revoked" }), at);
        store.revoke("revoked", "2026-12-12T00:05:00.000Z");

        const visible = new FileHardwareSourceStore(root).query(principal);
        assert.deepEqual(visible.map(record => record.sourceId), ["local-1", "public"]);
        assert.deepEqual(store.query(principal, { target: "board-2" }).map(record => record.sourceId), ["local-1"]);
        assert.deepEqual(store.query(principal, { status: "revoked" }).map(record => record.sourceId), ["revoked"]);
        assert.deepEqual(store.query({ rootId: "root-2", principalIdentity: "dev" }).map(record => record.sourceId),
            ["local-2", "public"]);
    });
});

test("invalid query filters fail closed", () => {
    withStore((_root, store) => {
        store.register(input(), at);
        const invalid = [
            { project: "" },
            { boardRevision: " " },
            { status: "active " },
            { extra: "x" },
            { status: 1 },
            { status: null },
            null,
        ];
        for (const filters of invalid) {
            assert.throws(
                () => store.query(principal, filters as never),
                (error: unknown) => error instanceof HardwareSourceError && error.code === "SourceInvalid",
            );
        }
        assert.throws(
            () => store.query({ rootId: "", principalIdentity: "dev" }),
            (error: unknown) => error instanceof HardwareSourceError && error.code === "SourceInvalid",
        );
    });
});

test("corrupt, misfiled or mutated records fail closed on load", () => {
    const cases = [
        { name: "invalid JSON", mutate: (path: string) => writeFileSync(path, "{", "utf8") },
        { name: "unsupported schema", mutate: (path: string) => {
            const value = JSON.parse(readFileSync(path, "utf8"));
            value.schemaVersion = 2;
            writeFileSync(path, JSON.stringify(value), "utf8");
        } },
        { name: "unknown field", mutate: (path: string) => {
            const value = JSON.parse(readFileSync(path, "utf8"));
            value.record.extra = true;
            writeFileSync(path, JSON.stringify(value), "utf8");
        } },
        { name: "misfiled identity", mutate: (path: string) => {
            const value = JSON.parse(readFileSync(path, "utf8"));
            value.record.sourceId = "other-source";
            writeFileSync(path, JSON.stringify(value), "utf8");
        } },
    ];
    for (const item of cases) {
        const root = mkdtempSync(join(tmpdir(), "embit-source-store-corrupt-"));
        try {
            const store = new FileHardwareSourceStore(root);
            store.register(input(), at);
            item.mutate(join(root, "sources", fileOf("source-1")));
            assert.throws(
                () => new FileHardwareSourceStore(root),
                (error: unknown) => error instanceof HardwareSourceError && error.code === "SourceInvalid",
                item.name,
            );
        } finally { rmSync(root, { recursive: true, force: true }); }
    }
});

test("temporary and non-json files are ignored and arbitrary source IDs stay inside the library", () => {
    withStore((root, store) => {
        const sources = join(root, "sources");
        writeFileSync(join(sources, ".tmp-stale"), "partial", "utf8");
        writeFileSync(join(sources, "notes.txt"), "ignored", "utf8");
        const sourceId = "../../outside";
        const registered = store.register(input({ sourceId }), at);
        assert.equal(registered.sourceId, sourceId);
        assert.equal(store.query(principal).length, 1);
        assert.equal(new FileHardwareSourceStore(root).get(sourceId)?.sourceId, sourceId);
        assert.deepEqual(readFileSync(join(sources, fileOf(sourceId)), "utf8").includes(sourceId), true);
    });
});
