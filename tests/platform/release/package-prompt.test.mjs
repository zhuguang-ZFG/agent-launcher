import assert from 'node:assert/strict';
import { copyFileSync, mkdirSync, mkdtempSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { probePrompt, promptExecutors } from '../../../scripts/lib/package-prompt.mjs';
import { buildWorkspaceRuntime } from '../../../scripts/lib/workspace-runtime.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));

function temporary(t) {
    const path = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 提示词 '));
    t.after(() => rmSync(path, { recursive: true, force: true, maxRetries: 3 }));
    return path;
}

function copyTree(source, destination) {
    mkdirSync(destination, { recursive: true });
    for (const item of readdirSync(source, { withFileTypes: true })) {
        const from = join(source, item.name), to = join(destination, item.name);
        if (item.isDirectory()) copyTree(from, to);
        else if (item.isFile()) copyFileSync(from, to);
        else assert.fail('Unexpected link in component');
    }
}

// The component exercises the product assembly inputs without changing a release candidate.
function component(t) {
    const directory = temporary(t);
    const runtime = join(directory, 'runtime');
    mkdirSync(runtime);
    writeFileSync(join(directory, 'package.json'), JSON.stringify({ name: 'embit', type: 'module' }));
    copyFileSync(process.execPath, join(runtime, 'node.exe'));
    copyTree(join(root, 'packages/prompt-system/resources/modes-v2'), join(runtime, 'prompts/modes-v2'));
    copyTree(join(root, 'vendor/pi/packages/coding-agent/dist/bundle'), join(directory, 'dist/bundle'));
    buildWorkspaceRuntime({ sourceRoot: root, targetDirectory: join(runtime, 'workspace-runtime') });
    return directory;
}

test('F09 prompt executors reject a substituted product digest before startup', t => {
    const directory = temporary(t);
    writeFileSync(join(directory, 'package-manifest.json'), '{}');
    assert.deepEqual(promptExecutors.map(([key]) => key), [
        'pre-publication/runtime/F09/AP02.08/actual-context-snapshot',
        'pre-publication/runtime/F09/AP21.05/effective-prompt',
    ]);
    for (const [, execute] of promptExecutors) {
        assert.throws(() => execute({ directory, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    }
    assert.throws(() => probePrompt(directory, true), /Packaged prompt failed/);
});

test('F09 AP21.05 Pi sends the managed build and MCU prompt and rejects template drift', t => {
    const directory = component(t);
    const evidence = probePrompt(directory, false);
    assert.deepEqual(evidence.templates, ['chipdeck.core', 'chipdeck.roles.build', 'chipdeck.domains.mcu', 'chipdeck.runtime-context']);
    assert.match(evidence.effectiveHash, /^[a-f0-9]{64}$/u);
    assert.notEqual(evidence.systemPromptSha256, evidence.sentSystemSha256);
    writeFileSync(join(directory, 'runtime/prompts/modes-v2/roles/build.zh-CN.md'), 'changed');
    assert.throws(() => probePrompt(directory, false), /Packaged prompt failed/);
});

test('F09 AP02.08 real Pi request binds system, resumed PNG, user history and current text to sealed context', t => {
    const evidence = probePrompt(component(t), true);
    assert.equal(evidence.sealedSources, 5);
    assert.equal(evidence.model, 'loopback-fixture');
    for (const digest of [evidence.resumedPngSha256, evidence.contextSnapshotRef.digest, evidence.messageManifestDigest,
        evidence.promptSnapshotDigest, evidence.toolSchemaDigest]) assert.match(digest, /^[a-f0-9]{64}$/u);
});
