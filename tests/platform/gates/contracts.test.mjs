import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { verifyContractTap, verifyHostSummary } from '../../../scripts/lib/platform-contracts.mjs';

test('empty Node test files cannot satisfy a required contract suite', () => {
    const directory = mkdtempSync(join(tmpdir(), 'AgentLauncher-tests-contract-gate-'));
    const file = join(directory, 'required.test.mjs');
    const env = { ...process.env };
    delete env.NODE_TEST_CONTEXT;
    const execute = () => spawnSync(process.execPath, ['--test', '--test-reporter=tap', file],
        { env, encoding: 'utf8', windowsHide: true, timeout: 15_000 });
    try {
        writeFileSync(file, 'export {};\n');
        const empty = execute();
        assert.equal(empty.status, 0);
        assert.throws(() => verifyContractTap(empty.stdout, ['valid control frame']), /Required contract case/);

        writeFileSync(file, "import { test } from 'node:test';\nimport assert from 'node:assert/strict';\n" +
            "test('valid control frame', () => assert.equal(1, 1));\n");
        const complete = execute();
        assert.equal(complete.status, 0);
        assert.equal(verifyContractTap(complete.stdout, ['valid control frame']).passed, 1);
        assert.throws(() => verifyContractTap(complete.stdout, ['valid control frame', 'reject invalid frame']), /Required contract case/);

        writeFileSync(file, "import { test } from 'node:test';\ntest.skip('valid control frame', () => {});\n");
        const skipped = execute();
        assert.equal(skipped.status, 0);
        assert.throws(() => verifyContractTap(skipped.stdout, ['valid control frame']), /must execute and pass/);
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
});

test('Host coverage must reconcile every loaded corpus category', () => {
    const coverage = { fixtureCount: 7, canonicalCount: 3, scenarioCount: 4 };
    const good = { ...coverage, passed: 18, failed: 0, exitCode: 0 };
    assert.equal(verifyHostSummary(JSON.stringify(good), coverage).passed, 18);
    for (const key of ['fixtureCount', 'canonicalCount', 'scenarioCount']) {
        assert.throws(() => verifyHostSummary(JSON.stringify({ ...good, [key]: 1 }), coverage), /coverage/);
    }
    assert.throws(() => verifyHostSummary(JSON.stringify({ ...good, passed: 14 }), coverage), /coverage/);
    assert.throws(() => verifyHostSummary(JSON.stringify({ ...good, failed: 1 }), coverage), /coverage/);
    assert.throws(() => verifyHostSummary(JSON.stringify({ ...good, exitCode: 1 }), coverage), /coverage/);
});
