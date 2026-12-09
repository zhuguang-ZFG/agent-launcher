// F09 模板资源：受管 modes-v2 bundle 逐文件 SHA-256/UTF-8/LF 校验、篡改/缺文件/链接目录拒绝，
// 以及发布到全新物理目录后摘要不变、独占创建不覆盖。

import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import {
    cpSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, unlinkSync, writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { ContractError } from "../../../packages/contracts/src/index.ts";
import {
    isV2RuntimeContextTemplate, loadTemplateBundle, publishTemplateBundle,
    selectDomainTemplate, selectRoleTemplate, selectRuntimeContextTemplate,
} from "../../../packages/prompt-system/src/templates.ts";
import type { PromptTemplateBundle } from "../../../packages/prompt-system/src/templates.ts";
import {
    readBundleManifest, resourcesDirectory, writeBundleManifest, writeVariableBundle,
} from "./fixtures.ts";

function tempDirectory(label: string): string {
    return mkdtempSync(join(tmpdir(), `AgentLauncher-tests-prompt-${label}-`));
}

function expectInvalidInput(action: () => unknown, label: string): void {
    assert.throws(action, (error: unknown) => {
        assert.ok(error instanceof ContractError, `${label}: expected ContractError, got ${String(error)}`);
        assert.equal(error.code, "InvalidInput", `${label}: expected InvalidInput, got ${error.code}`);
        return true;
    });
}

function rewriteTemplateFile(directory: string, path: string, content: Buffer): void {
    const manifest = readBundleManifest(directory);
    const templates = manifest.templates as Array<Record<string, unknown>>;
    const entry = templates.find(candidate => candidate.path === path);
    assert.ok(entry, `fixture manifest must list ${path}`);
    writeFileSync(join(directory, path), content);
    entry.sha256 = createHash("sha256").update(content).digest("hex");
    entry.bytes = content.byteLength;
    writeBundleManifest(directory, manifest);
}

function countKinds(bundle: PromptTemplateBundle): Record<string, number> {
    const counts: Record<string, number> = {};
    for (const template of bundle.templates) counts[template.kind] = (counts[template.kind] ?? 0) + 1;
    return counts;
}

test("F09 managed modes-v2 bundle loads all 16 sealed templates with exactly-one role selection", () => {
    const bundle = loadTemplateBundle(resourcesDirectory);
    assert.equal(bundle.templates.length, 16);
    assert.equal(bundle.bundleVersion, "2.0.0-design");
    assert.match(bundle.manifestSha256, /^[0-9a-f]{64}$/u);
    assert.deepEqual(countKinds(bundle), {
        core: 1, role: 9, domain: 5, "runtime-context": 1,
    });
    assert.ok(Object.isFrozen(bundle));
    assert.ok(Object.isFrozen(bundle.templates));
    for (const template of bundle.templates) {
        assert.ok(Object.isFrozen(template), `template ${template.id} must be frozen`);
        assert.match(template.sha256, /^[0-9a-f]{64}$/u);
        assert.equal(template.locale, "zh-CN");
        assert.ok(template.text.length > 0);
        assert.ok(!template.text.includes("\r"));
    }
    assert.equal(selectRoleTemplate(bundle, { role: "plan", workMode: "ask" }).id, "chipdeck.roles.plan.ask");
    assert.equal(selectRoleTemplate(bundle, { role: "plan", workMode: "plan" }).id, "chipdeck.roles.plan");
    assert.equal(selectRoleTemplate(bundle, { role: "debug", workMode: "optimize" }).id, "chipdeck.roles.debug.optimize");
    assert.equal(selectRoleTemplate(bundle, { role: "build" }).id, "chipdeck.roles.build");
    const runtime = selectRuntimeContextTemplate(bundle);
    assert.ok(runtime);
    assert.equal(isV2RuntimeContextTemplate(runtime), true);
    assert.equal(runtime.variables[0].schemaId, "ChipDeckRuntimePromptContext.v2");
    assert.equal(selectDomainTemplate(bundle)?.id, undefined);
    assert.equal(selectDomainTemplate(bundle, "chipdeck.domains.plc")?.kind, "domain");
    assert.equal(bundle.modeBindings.length, 9);
    assert.equal(new Set(bundle.modeBindings.map(binding => binding.requiredMode)).size, 9);
});

test("F09 tampered managed copy is rejected before any template is served", () => {
    const directory = tempDirectory("tamper");
    try {
        const copy = join(directory, "bundle");
        cpSync(resourcesDirectory, copy, { recursive: true });
        writeFileSync(join(copy, "core.zh-CN.md"), "tampered core\n");
        expectInvalidInput(() => loadTemplateBundle(copy), "tampered template");
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("F09 BOM and CRLF bundles are rejected even when the manifest hashes match", () => {
    const directory = tempDirectory("encoding");
    try {
        writeVariableBundle(join(directory, "bom"));
        writeVariableBundle(join(directory, "crlf"));
        const original = readFileSync(join(directory, "crlf", "core.zh-CN.md"));
        rewriteTemplateFile(join(directory, "bom"), "core.zh-CN.md",
            Buffer.concat([Buffer.from([0xEF, 0xBB, 0xBF]), original]));
        rewriteTemplateFile(join(directory, "crlf"), "core.zh-CN.md",
            Buffer.from(original.toString("utf8").replace(/\n/gu, "\r\n"), "utf8"));
        expectInvalidInput(() => loadTemplateBundle(join(directory, "bom")), "BOM bundle");
        expectInvalidInput(() => loadTemplateBundle(join(directory, "crlf")), "CRLF bundle");
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("F09 a bundle with a missing template file is rejected", () => {
    const directory = tempDirectory("missing");
    try {
        writeVariableBundle(join(directory, "bundle"));
        unlinkSync(join(directory, "bundle", "core.zh-CN.md"));
        expectInvalidInput(() => loadTemplateBundle(join(directory, "bundle")), "missing file");
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("F09 an unpublished directory is not a loadable template bundle", () => {
    const directory = tempDirectory("unpublished");
    try {
        expectInvalidInput(() => loadTemplateBundle(directory), "empty directory");
        mkdirSync(join(directory, "empty"), { recursive: true });
        expectInvalidInput(() => loadTemplateBundle(join(directory, "empty")), "directory without manifest");
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("F09 a linked bundle directory is rejected as non-physical", () => {
    const directory = tempDirectory("linked");
    try {
        const link = join(directory, "link");
        symlinkSync(resourcesDirectory, link, "junction");
        assert.equal(lstatSync(link).isSymbolicLink(), true);
        expectInvalidInput(() => loadTemplateBundle(link), "junction bundle");
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test("F09 publish copies the verified bundle into a new physical directory and reloads identically", () => {
    const directory = tempDirectory("publish");
    try {
        const target = join(directory, "published");
        const receipt = publishTemplateBundle(resourcesDirectory, target);
        assert.equal(receipt.directory, target);
        assert.equal(lstatSync(target).isSymbolicLink(), false);
        const published = loadTemplateBundle(target);
        const original = loadTemplateBundle(resourcesDirectory);
        assert.equal(published.manifestSha256, original.manifestSha256);
        assert.equal(receipt.manifestSha256, original.manifestSha256);
        assert.equal(published.bundleVersion, original.bundleVersion);
        assert.deepEqual(
            published.templates.map(template => [template.id, template.version, template.sha256]),
            original.templates.map(template => [template.id, template.version, template.sha256]),
        );
        assert.ok(lstatSync(join(target, "bundle-manifest.json")).isFile());
        expectInvalidInput(() => publishTemplateBundle(resourcesDirectory, target), "existing publish target");
        writeFileSync(join(target, "core.zh-CN.md"), "tampered after publish\n");
        expectInvalidInput(() => loadTemplateBundle(target), "tampered published bundle");
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});
