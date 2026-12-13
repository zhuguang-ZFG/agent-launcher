// F11① launcher: the packaged supply is verified from real bytes, and the CLI
// refuses to start a Host whose supply is missing or inconsistent.
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { hostStartInvocation, packagedHostSupply, startPackagedHost }
    from "../../../apps/cli/src/host-launcher.mjs";
import { runInProcess } from "./harness.ts";

const digest = (bytes: Buffer): string => createHash("sha256").update(bytes).digest("hex");

function scratch(t: TestContext): string {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-host-launcher-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    return directory;
}

function fakeProduct(t: TestContext, { recordedDigest }: { recordedDigest?: string } = {}) {
    const root = scratch(t);
    mkdirSync(join(root, "runtime", "workspace-runtime"), { recursive: true });
    mkdirSync(join(root, "dist", "bundle"), { recursive: true });
    const manifest = Buffer.from(JSON.stringify({ schemaVersion: 1, files: [
        { path: "packages/workspace-service/src/bootstrap.ts", sha256: "0".repeat(64) },
    ] }), "utf8");
    writeFileSync(join(root, "runtime", "node.exe"), Buffer.from("node-bytes"));
    writeFileSync(join(root, "runtime", "AgentLauncher.Host.exe"), Buffer.from("host-bytes"));
    writeFileSync(join(root, "runtime", "workspace-runtime", "workspace-runtime.json"), manifest);
    writeFileSync(join(root, "runtime", "workspace-runtime.sha256"), recordedDigest ?? digest(manifest));
    writeFileSync(join(root, "dist", "bundle", "index.js"), Buffer.from("export {};\n"));
    return { root, manifestDigest: digest(manifest) };
}

test("F11 packaged supply derives exact digests and environment", t => {
    const { root, manifestDigest } = fakeProduct(t);
    const supply = packagedHostSupply(root);
    assert.equal(supply.manifestDigest, manifestDigest);
    assert.equal(supply.nodeDigest, digest(Buffer.from("node-bytes")));
    assert.equal(supply.env.PI_PACKAGE_DIR, root);
    assert.equal(supply.env.EMBIT_PI_SDK_ENTRY, join(root, "dist", "bundle", "index.js"));
    const invocation = hostStartInvocation(supply, { rootPath: root, operationId: "0".repeat(8) + "-0000-4000-8000-" + "0".repeat(12) });
    assert.deepEqual(invocation.args, ["start", "--root", root,
        "--operation-id", invocation.args[4], "--node", join(root, "runtime", "node.exe"),
        "--node-digest", supply.nodeDigest, "--runtime", join(root, "runtime", "workspace-runtime"),
        "--manifest-digest", manifestDigest]);
    assert.equal(invocation.env.PI_PACKAGE_DIR, root);
});

test("F11 packaged supply rejects a mismatched or incomplete layout", t => {
    const mismatched = fakeProduct(t, { recordedDigest: "f".repeat(64) });
    assert.throws(() => packagedHostSupply(mismatched.root), { code: "OwnerIdentityMismatch" });
    const incomplete = scratch(t);
    assert.throws(() => packagedHostSupply(incomplete), { code: "CapabilityUnavailable" });
});

test("F11 startPackagedHost fails closed when the Host exits without an owner", async t => {
    const root = scratch(t);
    const supply = {
        hostExe: process.execPath, nodeExe: process.execPath, nodeDigest: digest(Buffer.from("node")),
        runtimeDirectory: root, manifestDigest: "0".repeat(64), env: { ...process.env },
    };
    await assert.rejects(startPackagedHost(supply, { rootPath: root, operationId: "0".repeat(8) + "-0000-4000-8000-" + "0".repeat(12), timeoutMs: 10_000 }),
        { code: "HostAuthorityUnavailable" });
});

test("F11 agent host refuses a checkout without a packaged supply", async t => {
    const root = scratch(t);
    const result = await runInProcess({}, root, ["agent", "host", "--json"]);
    assert.notEqual(result.status, 0);
    assert.match(result.stdout + result.stderr, /RuntimeUnavailable|产品包缺少/u);
});

test("F11 agent host refuses a stale owner instead of reporting success", t => {
    const root = scratch(t);
    writeFileSync(join(root, ".chipdeck-owner.json"), JSON.stringify({ pid: 999999 }));
    assert.throws(() => startPackagedHost({ hostExe: process.execPath, nodeExe: process.execPath,
        nodeDigest: digest(Buffer.from("node")), runtimeDirectory: root, manifestDigest: "0".repeat(64),
        env: { ...process.env } }, { rootPath: root,
        operationId: "0".repeat(8) + "-0000-4000-8000-" + "0".repeat(12) }),
    /已有 Host owner/u);
});
