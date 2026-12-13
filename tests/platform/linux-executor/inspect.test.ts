import assert from "node:assert/strict";
import { test } from "node:test";
import {
    assertFilesystemSemantics,
    collectInspectFacts,
    handleRequestLine,
    HelperError,
    type ProcessRunner,
    type SystemFactsProvider,
} from "../../../packages/linux-executor/src/index.ts";

function fakeProvider(overrides: Partial<SystemFactsProvider> = {}): SystemFactsProvider {
    return {
        machineId: () => "machine-1",
        bootId: () => "boot-1",
        userId: () => "dev",
        distributionId: () => "ubuntu",
        statfs: () => ({ type: 4208, bsize: 4096, bfree: 262144 }),
        probeCaseSensitive: () => true,
        symlinksSupported: () => true,
        unixModesSupported: () => true,
        ...overrides,
    };
}

const neverRunner: ProcessRunner = {
    spawn: () => { throw new Error("unexpected spawn"); },
    groupAlive: () => false,
    terminateGroup: () => {},
};

test("inspect collector assembles host facts from provider values", () => {
    const facts = collectInspectFacts(fakeProvider(), "/srv/chipdeck/runs/run-1");
    assert.equal(facts.agentProtocolVersion, "1");
    assert.deepEqual(facts.identity, {
        hostId: "machine-1",
        bootId: "boot-1",
        distributionId: "ubuntu",
        userId: "dev",
    });
    assert.equal(facts.filesystem.identity, "statfs:4208:4096");
    assert.equal(facts.filesystem.caseSensitive, true);
    assert.equal(facts.filesystem.symlinks, true);
    assert.equal(facts.filesystem.unixModes, true);
    assert.equal(facts.filesystem.freeBytes, 4096 * 262144);
    assert.deepEqual(facts.capabilities, ["inspect", "prepare", "run", "status", "cancel", "readArtifact"]);
});

test("preflight probes symlink and unix-mode semantics on the target directory", () => {
    const seen: Array<[string, string]> = [];
    const facts = fakeProvider({
        symlinksSupported: (directory) => { seen.push(["symlink", directory]); return true; },
        unixModesSupported: (directory) => { seen.push(["mode", directory]); return true; },
    });
    assertFilesystemSemantics(facts, "/srv/target");
    assert.deepEqual(seen, [["symlink", "/srv/target"], ["mode", "/srv/target"]]);
});

test("inspect collector omits distributionId when the provider has none", () => {
    const facts = collectInspectFacts(fakeProvider({ distributionId: () => undefined }), "/work");
    assert.equal("distributionId" in facts.identity, false);
});

test("inspect collector converts provider failures to InspectUnavailable", () => {
    const cases: Array<Partial<SystemFactsProvider>> = [
        { machineId: () => "" },
        { bootId: () => "  " },
        { userId: () => { throw new Error("no user"); } },
        { statfs: () => { throw new Error("ENOENT"); } },
        { probeCaseSensitive: () => { throw new HelperError("InspectUnavailable", "case probe"); } },
    ];
    for (const overrides of cases) {
        assert.throws(
            () => collectInspectFacts(fakeProvider(overrides), "/work"),
            (error: unknown) => error instanceof HelperError && error.code === "InspectUnavailable",
        );
    }
});

test("request dispatch answers inspect and rejects bad input without throwing", async () => {
    const handle = (line: string, provider: SystemFactsProvider = fakeProvider()) =>
        handleRequestLine(line, { facts: provider, runner: neverRunner });
    const ok = JSON.parse(await handle(
        JSON.stringify({ id: "1", method: "inspect", params: { remoteRoot: "/work" } }),
    )) as { id: string; ok: boolean; result?: { identity: { hostId: string } } };
    assert.equal(ok.id, "1");
    assert.equal(ok.ok, true);
    assert.equal(ok.result?.identity.hostId, "machine-1");

    const malformed = JSON.parse(await handle("not json")) as { ok: boolean; error: { code: string } };
    assert.equal(malformed.ok, false);
    assert.equal(malformed.error.code, "InvalidRequest");

    const missingRoot = JSON.parse(await handle(
        JSON.stringify({ id: "2", method: "inspect", params: {} }),
    )) as { ok: boolean; error: { code: string } };
    assert.equal(missingRoot.error.code, "InvalidRequest");

    const unsupported = JSON.parse(await handle(
        JSON.stringify({ id: "3", method: "deploy", params: {} }),
    )) as { ok: boolean; error: { code: string } };
    assert.equal(unsupported.error.code, "UnsupportedMethod");

    const unavailable = JSON.parse(await handle(
        JSON.stringify({ id: "4", method: "inspect", params: { remoteRoot: "/work" } }),
        fakeProvider({ machineId: () => "" }),
    )) as { ok: boolean; error: { code: string } };
    assert.equal(unavailable.ok, false);
    assert.equal(unavailable.error.code, "InspectUnavailable");
});
