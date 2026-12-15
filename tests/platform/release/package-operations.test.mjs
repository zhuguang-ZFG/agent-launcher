import assert from 'node:assert/strict';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { operationExecutors, probeOperations } from '../../../scripts/lib/package-operations.mjs';
import { buildWorkspaceRuntime } from '../../../scripts/lib/workspace-runtime.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));

function isolatedDirectory(t) {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit F05 组件 '));
    t.after(() => rmSync(directory, { recursive: true, force: true, maxRetries: 3 }));
    return directory;
}

test('F05 each required operation executor rejects an unverified candidate', t => {
    const directory = isolatedDirectory(t);
    writeFileSync(join(directory, 'package-manifest.json'), '{}');
    const gate = JSON.parse(readFileSync(join(root, 'tests/platform/gate-requirements.json'), 'utf8'));
    const operations = gate.fullProduct.requirements.find(item => item.owner === 'F05' && item.suite === 'operations');
    assert.deepEqual(Object.keys(operationExecutors).sort(), Object.values(operations.scenarios).flat().sort());
    for (const execute of Object.values(operationExecutors)) {
        assert.throws(() => execute({ directory, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/u);
    }
    assert.throws(() => probeOperations(directory, 'duplicate-side-effect-denied'), /Packaged operation failed/u);
});

// Build only the runtime in isolation. The release gate checks the complete product separately.
test('F05 bundled dispatcher and journal recover across processes without repeating a file write', t => {
    const directory = isolatedDirectory(t);
    const runtime = join(directory, 'runtime');
    mkdirSync(runtime);
    copyFileSync(process.execPath, join(runtime, 'node.exe'));
    const targetDirectory = join(runtime, 'workspace-runtime');
    buildWorkspaceRuntime({ sourceRoot: root, targetDirectory });

    const journal = probeOperations(directory, 'journal-recovery-and-no-replay');
    assert.deepEqual(journal.cases.map(item => [item.point, item.submissionExit, item.phase, item.receipt.state, item.effects]), [
        ['prepared', 91, 'prepared', 'accepted', 0],
        ['authorized', 91, 'authorized', 'accepted', 0],
        ['dispatching', 91, 'effect-unknown', 'interrupted', 0],
        ['result', 91, 'result', 'succeeded', 1],
    ]);
    const [unknown] = probeOperations(directory, 'unknown-operation-recovery').cases;
    assert.equal(unknown.submissionExit, 92);
    assert.equal(unknown.effects, 1);
    assert.equal(unknown.competing, 'ResourceBusy');
    assert.deepEqual(unknown.holds, [{ resourceKey: 'fixture:counter', operationId: unknown.operationId }]);
    const [denied] = probeOperations(directory, 'revocation-before-dispatch').cases;
    assert.equal(denied.approval, 'revoked');
    assert.equal(denied.receipt.error.code, 'PermissionDenied');
    assert.equal(denied.effects, 0);
    const [duplicate] = probeOperations(directory, 'duplicate-side-effect-denied').cases;
    assert.equal(duplicate.effects, 1);
    assert.equal(duplicate.approval, 'consumed');
    assert.equal(duplicate.receipt.state, 'succeeded');

    rmSync(join(targetDirectory, 'packages/workspace-service/src/operations/journal.ts'));
    assert.throws(() => probeOperations(directory, 'duplicate-side-effect-denied'), /ERR_MODULE_NOT_FOUND/u);
});
