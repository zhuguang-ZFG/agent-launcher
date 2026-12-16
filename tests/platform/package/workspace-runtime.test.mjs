// F11①: the packaged workspace runtime is a fixed TS tree plus a per-file manifest
// whose byte digest the Host lease pins. These checks run without building the product.
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { buildWorkspaceRuntime, listWorkspaceRuntimeFiles, verifyWorkspaceRuntime, workspaceRuntimeEntry,
    workspaceRuntimeLimits, workspaceRuntimeManifestDigest } from "../../../scripts/lib/workspace-runtime.mjs";

const root = fileURLToPath(new URL("../../../", import.meta.url));

function scratch(t) {
    const directory = mkdtempSync(join(realpathSync(tmpdir()), "AgentLauncher-tests-workspace-runtime-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    return directory;
}

test("F11 workspace runtime lists the lease-required files", () => {
    const files = listWorkspaceRuntimeFiles(root);
    for (const required of [workspaceRuntimeEntry, "packages/contracts/package.json",
        "packages/workspace-service/package.json"]) {
        assert.ok(files.includes(required), `missing ${required}`);
    }
    assert.ok(files.some(path => path.startsWith("packages/contracts/schemas/")), "schemas are missing");
    assert.deepEqual(files, [...files].sort((a, b) => (a < b ? -1 : a > b ? 1 : 0)));
    assert.ok(files.every(path => !path.includes("\\") && !path.split("/").some(segment => segment === "..")),
        "manifest paths must be normalized");
});

test("F11 workspace runtime build is deterministic and self-verifying", t => {
    const first = join(scratch(t), "first");
    const second = join(scratch(t), "second");
    const built = buildWorkspaceRuntime({ sourceRoot: root, targetDirectory: first });
    const again = buildWorkspaceRuntime({ sourceRoot: root, targetDirectory: second });
    assert.equal(built.fileCount, listWorkspaceRuntimeFiles(root).length);
    assert.equal(built.manifestSha256, again.manifestSha256);
    assert.equal(workspaceRuntimeManifestDigest(first), built.manifestSha256);
    assert.equal(verifyWorkspaceRuntime(first), true);
    const manifest = JSON.parse(readFileSync(join(first, "workspace-runtime.json"), "utf8"));
    assert.equal(manifest.schemaVersion, 1);
    assert.equal(manifest.files.length, built.fileCount);
    assert.match(built.manifestSha256, /^[0-9a-f]{64}$/u);
    assert.ok(built.fileCount <= workspaceRuntimeLimits.maxFiles, "manifest exceeds the lease file limit");
    assert.ok(readFileSync(join(first, "workspace-runtime.json")).length <= workspaceRuntimeLimits.maxManifestBytes,
        "manifest exceeds the lease byte limit");
});

test("F11 packaged workspace resolves Pi tools, prompts and execution modules outside the checkout", t => {
    const targetDirectory = join(scratch(t), "独立工作区");
    buildWorkspaceRuntime({ sourceRoot: root, targetDirectory });
    const modules = ["agent-runtime/src/main", "agent-runtime/src/tools/read", "prompt-system/src/sections",
        "workspace-service/src/executors/pool", "embedded-tools/src/hardware-context/inspection"];
    const child = spawnSync(process.execPath, ["--input-type=module", "--eval",
        modules.map(name => "await import('./packages/" + name + ".ts');").join("\n")], {
        cwd: targetDirectory, env: { SystemRoot: process.env.SystemRoot, PATH: "" }, encoding: "utf8", timeout: 20_000,
    });
    assert.equal(child.status, 0, child.stderr);
});

test("F11 workspace runtime refuses an oversized manifest before writing the target", t => {
    const directory = scratch(t);
    const source = join(directory, "source");
    for (const path of ["packages/contracts/package.json", "packages/workspace-service/package.json",
        "packages/workspace-service/src/bootstrap.ts"]) {
        mkdirSync(join(source, path, ".."), { recursive: true });
        writeFileSync(join(source, path), "{}\n");
    }
    mkdirSync(join(source, "packages", "contracts", "src"), { recursive: true });
    const longName = "x".repeat(110);
    for (let index = 0; index < 403; index += 1) {
        writeFileSync(join(source, "packages", "contracts", "src", `f${index}${longName}.ts`), "export {};\n");
    }
    const target = join(directory, "out");
    assert.throws(() => buildWorkspaceRuntime({ sourceRoot: source, targetDirectory: target }),
        /exceeds the lease size limit/u);
    assert.equal(existsSync(target), false, "a rejected manifest must not leave a partial target");
});

test("F11 workspace runtime refuses a tree beyond the lease file limit", t => {
    const directory = scratch(t);
    const source = join(directory, "source");
    for (const path of ["packages/contracts/package.json", "packages/workspace-service/package.json",
        "packages/workspace-service/src/bootstrap.ts"]) {
        mkdirSync(join(source, path, ".."), { recursive: true });
        writeFileSync(join(source, path), "{}\n");
    }
    mkdirSync(join(source, "packages", "contracts", "src"), { recursive: true });
    for (let index = 0; index <= workspaceRuntimeLimits.maxFiles; index += 1) {
        writeFileSync(join(source, "packages", "contracts", "src", `f${index}.ts`), "export {};\n");
    }
    assert.throws(() => buildWorkspaceRuntime({ sourceRoot: source, targetDirectory: join(directory, "out") }),
        /exceeds the lease file limit/u);
});

test("F11 workspace runtime rejects an occupied target and detects tampering", t => {
    const directory = scratch(t);
    const occupied = join(directory, "occupied");
    mkdirSync(occupied);
    assert.throws(() => buildWorkspaceRuntime({ sourceRoot: root, targetDirectory: occupied }),
        /target already exists/u);
    const built = join(directory, "built");
    buildWorkspaceRuntime({ sourceRoot: root, targetDirectory: built });
    const entry = join(built, "packages", "workspace-service", "src", "bootstrap.ts");
    writeFileSync(entry, "// tampered\n");
    assert.throws(() => verifyWorkspaceRuntime(built), /file changed/u);
});
