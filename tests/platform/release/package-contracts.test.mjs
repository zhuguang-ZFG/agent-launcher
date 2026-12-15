import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, sep } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { contractExecutors } from '../../../scripts/lib/package-contracts.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
const firmware = 'firmware-inspect-schema-negotiation';

// Component fixture. The real product is exercised separately by the release gate.
function fixture(t, change = () => {}, changePins = () => {}) {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 契约 '));
    t.after(() => rmSync(directory, { recursive: true, force: true, maxRetries: 3 }));
    const runtime = join(directory, 'runtime/workspace-runtime');
    const contracts = join(runtime, 'packages/contracts');
    mkdirSync(contracts, { recursive: true });
    copyFileSync(process.execPath, join(directory, 'runtime/node.exe'));
    copyFileSync(join(root, 'packages/contracts/package.json'), join(contracts, 'package.json'));
    for (const dir of ['src', 'schemas']) {
        const source = join(root, 'packages/contracts', dir);
        mkdirSync(join(contracts, dir));
        for (const file of readdirSync(source, { recursive: true })) {
            if (statSync(join(source, file)).isDirectory()) mkdirSync(join(contracts, dir, file));
            else copyFileSync(join(source, file), join(contracts, dir, file));
        }
    }
    change(contracts);
    function inventory(dir) {
        return readdirSync(dir, { recursive: true }).filter(path => statSync(join(dir, path)).isFile())
            .map(path => ({ path: path.split(sep).join('/'), sha256: sha256(readFileSync(join(dir, path))) }));
    }
    const files = inventory(runtime);
    changePins(files);
    const workspace = JSON.stringify({ schemaVersion: 1, files });
    writeFileSync(join(runtime, 'workspace-runtime.json'), workspace);
    writeFileSync(join(directory, 'runtime/workspace-runtime.sha256'), sha256(workspace));
    const manifest = JSON.stringify({ schemaVersion: 1, phase: 'product', files: inventory(directory) });
    writeFileSync(join(directory, 'package-manifest.json'), manifest);
    return { directory, digest: sha256(manifest) };
}

test('F04 covers all nine same-package scenarios with synchronous executors', () => {
    const { fullProduct } = JSON.parse(readFileSync(join(root, 'tests/platform/gate-requirements.json'), 'utf8'));
    const suite = fullProduct.requirements.find(row => row.owner === 'F04' && row.suite === 'contracts');
    const names = Object.values(suite.scenarios).flat();
    assert.equal(names.length, 9);
    assert.deepEqual(Object.keys(contractExecutors).sort(), names.sort());
});

test('F04 runs all nine scenarios in the isolated component and returns bound evidence', t => {
    const candidate = fixture(t);
    for (const [name, run] of Object.entries(contractExecutors)) {
        const evidence = run(candidate, root);
        assert.equal(evidence.scenario, name);
        assert.equal(evidence.exitCode, 0);
        assert.equal(evidence.nodeVersion, process.version);
        assert.equal(evidence.packageDigest, candidate.digest);
        assert.ok(evidence.checks.length >= 2);
        if (name === firmware) {
            for (const schema of ['FirmwareInspectRequest', 'FirmwareInspectResult', 'FirmwareInspectReport', 'FirmwareInspection']) {
                assert.ok(evidence.checks.includes(schema) && evidence.checks.includes(schema + '-negotiated'));
            }
        }
        for (const key of ['inputSha256', 'workspaceSha256', 'stdoutSha256']) assert.match(evidence[key], /^[0-9a-f]{64}$/);
    }
});

test('AP22.02 generic agreement cannot substitute for missing firmware schemas', t => {
    const candidate = fixture(t, contracts => {
        const path = join(contracts, 'src/index.ts');
        const source = readFileSync(path, 'utf8').replace('schemaDigest = registry.schemaDigest;',
            "schemaDigest = (name: string) => registry.schemaDigest(name.startsWith('Firmware') ? 'MissingFirmware' : name);");
        writeFileSync(path, source);
    });
    assert.equal(contractExecutors['protocol-rejection'](candidate, root).exitCode, 0);
    assert.throws(() => contractExecutors[firmware](candidate, root), error => {
        assert.match(error.message, /UnknownContract/);
        assert.equal(error.evidence.exitCode, 1);
        assert.equal(error.evidence.packageDigest, candidate.digest);
        return true;
    });
});

test('AP02.05 admits no component that accepts a conflicting operation, even with a matching manifest', t => {
    const candidate = fixture(t, contracts => {
        const path = join(contracts, 'src/input-admission.ts');
        const source = readFileSync(path, 'utf8');
        const changed = source.replace('throw new ContractError("OperationConflict")', 'return "existing"');
        assert.notEqual(source, changed);
        writeFileSync(path, changed);
    });
    assert.throws(() => contractExecutors['operation-identity'](candidate, root), /ERR_ASSERTION/);
});

test('F04 rejects a changed package or manifest before any scenario starts', t => {
    const candidate = fixture(t);
    const run = contractExecutors['authority-identity'];
    assert.throws(() => run({ ...candidate, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    writeFileSync(join(candidate.directory, 'runtime/workspace-runtime/packages/contracts/src/index.ts'), 'process.exit(0)');
    assert.throws(() => run(candidate, root), /PRODUCT_PACKAGE_PAYLOAD/);
});

test('F04 rejects a workspace contract that differs from the runtime pins even when the product digest matches', t => {
    const candidate = fixture(t, undefined, files => {
        files.find(row => row.path === 'packages/contracts/src/index.ts').sha256 = '0'.repeat(64);
    });
    assert.throws(() => contractExecutors['event-reset'](candidate, root), /workspace manifest mismatch/);
});
