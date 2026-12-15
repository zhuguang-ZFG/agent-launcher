import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { probeService, serviceExecutors } from '../../../scripts/lib/package-service.mjs';
import { buildWorkspaceRuntime } from '../../../scripts/lib/workspace-runtime.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const egress = 'S02/AP09.06/local-only-and-destination-bound-dispatch';
const budget = 'S04/AP09.05/concurrent-budget-reservations-and-unknown-usage';
const routing = 'S04/AP09.09/model-policy-bounded-upgrade-and-no-replay';

function temporaryDirectory(t) {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 服务 '));
    t.after(() => rmSync(directory, { recursive: true, force: true, maxRetries: 3 }));
    return directory;
}

test('S02/S04 bind only their exact service keys and reject a changed product manifest', t => {
    const directory = temporaryDirectory(t);
    writeFileSync(join(directory, 'package-manifest.json'), '{}');
    const keys = [egress, budget, routing].map(key => 'pre-publication/services-' + key.slice(0, 3) + '/' + key);
    assert.deepEqual(serviceExecutors.map(([key]) => key), keys);
    for (const [, execute] of serviceExecutors) {
        assert.throws(() => execute({ directory, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/u);
    }
    assert.throws(() => probeService(directory, egress), /Packaged service/u);
});

test('S04 AP09.05 competing reservations survive reopen and late R1 usage leaves R2 held', t => {
    const directory = temporaryDirectory(t);
    const runtime = join(directory, 'runtime');
    mkdirSync(runtime);
    copyFileSync(process.execPath, join(runtime, 'node.exe'));
    buildWorkspaceRuntime({ sourceRoot: root, targetDirectory: join(runtime, 'workspace-runtime') });
    const evidence = probeService(directory, budget);
    assert.equal(evidence.competing, 'ResourceBusy');
    assert.equal(evidence.unknown.cost, 310);
    assert.equal(evidence.remainingTokens, 220);
    assert.deepEqual(evidence.summary.children.map(item => [item.state, item.cost]), [['settled', 120], ['reserved', 160]]);
    assert.equal(evidence.summary.children[0].operationId, evidence.unknown.operationId);
});

test('S02 AP09.06 and S04 AP09.09 use isolated compiled service modules with no source fallback', t => {
    const directory = temporaryDirectory(t);
    const runtime = join(directory, 'runtime');
    execFileSync(process.execPath, [join(root, 'scripts/build-cli-runtime.mjs'), '--target', runtime], { windowsHide: true });
    copyFileSync(process.execPath, join(runtime, 'node.exe'));
    const schemas = join(runtime, 'packages/contracts/schemas');
    mkdirSync(schemas, { recursive: true });
    const source = join(root, 'packages/contracts/schemas');
    for (const name of readdirSync(source)) {
        if (name.endsWith('.json')) copyFileSync(join(source, name), join(schemas, name));
    }
    const { received, decisions } = probeService(directory, egress);
    assert.deepEqual(decisions.map(item => item.purpose), ['chat', 'chat', 'embedding', 'ocr', 'rerank', 'evaluation']);
    assert.deepEqual(received.map(item => item.digest), decisions.map(item => item.manifestDigest));
    const { decision, plan, rolledDigest } = probeService(directory, routing);
    assert.notEqual(rolledDigest, decision.policyDigest);
    assert.notEqual(plan.operationId, decision.operationId);
    assert.equal(plan.calls, 2);
    rmSync(join(runtime, 'packages/model-router/src/policy/routing.js'));
    assert.throws(() => probeService(directory, routing), /ERR_MODULE_NOT_FOUND/u);
});
