import assert from 'node:assert/strict';
import { copyFileSync, mkdirSync, mkdtempSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { executeRuntimeCancel, executeRuntimeTurn, probeRuntime, verifyRuntimeTrace } from '../../../scripts/lib/package-runtime.mjs';
import { buildWorkspaceRuntime } from '../../../scripts/lib/workspace-runtime.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));

function directoryFor(t) {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit SDK 组件 '));
    t.after(() => rmSync(directory, { recursive: true, force: true, maxRetries: 3 }));
    return directory;
}

test('F09 AP02.01/03 require the submitted manifest and bundled Node', t => {
    const directory = directoryFor(t);
    writeFileSync(join(directory, 'package-manifest.json'), '{}');
    for (const execute of [executeRuntimeTurn, executeRuntimeCancel]) {
        assert.throws(() => execute({ directory, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    }
    assert.throws(() => probeRuntime(directory, false), /Packaged SDK failed/);
});

// Independently build just the workspace runtime and copy the pinned SDK. This is component evidence only.
test('F09 AP02.01/03 bundled Pi reads an isolated project, settles R2 and cancels a held R2', t => {
    const directory = directoryFor(t);
    const runtime = join(directory, 'runtime');
    mkdirSync(runtime);
    copyFileSync(process.execPath, join(runtime, 'node.exe'));
    writeFileSync(join(directory, 'package.json'), JSON.stringify({ name: 'embit', type: 'module' }));
    buildWorkspaceRuntime({ sourceRoot: root, targetDirectory: join(runtime, 'workspace-runtime') });
    const bundle = join(root, 'vendor/pi/packages/coding-agent/dist/bundle');
    const target = join(directory, 'dist/bundle');
    mkdirSync(join(target, 'chunks'), { recursive: true });
    copyFileSync(join(bundle, 'index.js'), join(target, 'index.js'));
    for (const name of readdirSync(join(bundle, 'chunks'))) {
        copyFileSync(join(bundle, 'chunks', name), join(target, 'chunks', name));
    }
    const turn = probeRuntime(directory, false);
    const cancel = probeRuntime(directory, true);
    assert.equal(turn.model, 'loopback-fixture');
    assert.equal(turn.state, 'succeeded');
    assert.equal(cancel.state, 'cancelled');
    assert.notEqual(turn.contentSha256, cancel.contentSha256);
    assert.deepEqual(cancel.modelRequests.map(item => item.state), ['settled', 'cancelled']);
    assert.throws(() => verifyRuntimeTrace(turn, true));
    assert.throws(() => verifyRuntimeTrace({ ...cancel, requests: 3 }, true));
    assert.throws(() => verifyRuntimeTrace({ ...cancel, state: 'succeeded' }, false));
    assert.throws(() => verifyRuntimeTrace({ ...turn, toolParentContextId: turn.toolContextId }, false));
    for (const property of ['attemptId', 'parentPromptOperationId', 'previousModelOperationId', 'parentContextId']) {
        const broken = structuredClone(turn);
        broken.modelRequests[1][property] = turn.toolOperationId;
        assert.throws(() => verifyRuntimeTrace(broken, false));
    }
    rmSync(join(directory, 'dist/bundle/index.js'));
    assert.throws(() => probeRuntime(directory, false), /Packaged SDK failed/);
});
