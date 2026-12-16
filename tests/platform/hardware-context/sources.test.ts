import assert from "node:assert/strict";
import { test } from "node:test";
import {
    HardwareSourceError,
    HardwareSourceRegistry,
    type HardwareSourceInput,
} from "../../../packages/embedded-tools/src/hardware-context/sources.ts";

const digest = "a".repeat(64);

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

test("source registration records identity and returns an isolated copy", () => {
    const registry = new HardwareSourceRegistry();
    const registered = registry.register(input(), "2026-12-12T00:00:00.000Z");
    assert.equal(registered.status, "active");
    assert.equal(registered.sourceId, "source-1");
    registered.scope = { kind: "root-local", rootId: "root-x", principalIdentity: "mallory" };
    assert.deepEqual(registry.get("source-1")?.scope, { kind: "public" });
    assert.equal(registry.list().length, 1);
});

test("source registration accepts the versioned native KiCad schematic format", () => {
    const registry = new HardwareSourceRegistry();
    const schematic = registry.register(input({
        sourceId: "schematic-source",
        format: "kicad-schematic",
        parserVersion: "kicad-schematic/1",
    }), "2026-12-14T00:00:00.000Z");

    assert.equal(schematic.format, "kicad-schematic");
    assert.equal(schematic.parserVersion, "kicad-schematic/1");
});

test("a source identity cannot be claimed by a different user scope", () => {
    const registry = new HardwareSourceRegistry();
    registry.register(input({
        sourceId: "shared-name",
        scope: { kind: "root-local", rootId: "root-alice", principalIdentity: "alice" },
    }), "2026-12-14T00:00:00.000Z");

    assert.throws(
        () => registry.register(input({
            sourceId: "shared-name",
            scope: { kind: "root-local", rootId: "root-bob", principalIdentity: "bob" },
        }), "2026-12-14T00:00:01.000Z"),
        (error: unknown) => error instanceof HardwareSourceError && error.code === "SourceConflict",
    );
});

test("exact re-registration is idempotent, a changed identity conflicts", () => {
    const registry = new HardwareSourceRegistry();
    const first = registry.register(input(), "2026-12-12T00:00:00.000Z");
    const second = registry.register(input(), "2026-12-12T00:01:00.000Z");
    assert.deepEqual(second, first);
    assert.equal(second.registeredAt, "2026-12-12T00:00:00.000Z");

    assert.throws(
        () => registry.register(input({ contentDigest: "b".repeat(64) }), "2026-12-12T00:02:00.000Z"),
        (error: unknown) => error instanceof HardwareSourceError && error.code === "SourceConflict",
    );
});

test("revocation is sticky and does not reactivate on re-registration", () => {
    const registry = new HardwareSourceRegistry();
    registry.register(input(), "2026-12-12T00:00:00.000Z");
    const revoked = registry.revoke("source-1", "2026-12-12T00:05:00.000Z", "license withdrawn");
    assert.equal(revoked.status, "revoked");
    assert.equal(revoked.revokedAt, "2026-12-12T00:05:00.000Z");
    assert.equal(revoked.revokeReason, "license withdrawn");

    const again = registry.revoke("source-1", "2026-12-12T00:06:00.000Z", "second");
    assert.deepEqual(again, revoked);
    assert.throws(
        () => registry.register(input(), "2026-12-12T00:07:00.000Z"),
        (error: unknown) => error instanceof HardwareSourceError && error.code === "SourceConflict",
    );
});

test("missing and malformed sources fail closed", () => {
    const registry = new HardwareSourceRegistry();
    assert.throws(
        () => registry.revoke("source-x", "2026-12-12T00:00:00.000Z"),
        (error: unknown) => error instanceof HardwareSourceError && error.code === "SourceNotFound",
    );
    const invalid = [
        input({ sourceId: " " }),
        input({ contentDigest: "A".repeat(64) }),
        input({ parserVersion: "" }),
        input({ boardRevision: "" }),
        input({ format: "eagle" as never }),
        input({ scope: { kind: "root-local", rootId: "", principalIdentity: "dev" } }),
        input({ scope: { kind: "unknown" } as never }),
    ];
    for (const value of invalid) {
        assert.throws(
            () => registry.register(value, "2026-12-12T00:00:00.000Z"),
            (error: unknown) => error instanceof HardwareSourceError && error.code === "SourceInvalid",
        );
    }
});
