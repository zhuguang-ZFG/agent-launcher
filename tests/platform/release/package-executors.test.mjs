import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { executeGateRejections } from '../../../scripts/lib/package-requirements.mjs';
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { executePackageScenarios, packageBlockers, packageCoverage, pendingRequirements, probeSkillCli } from '../../../scripts/lib/package-executors.mjs';

const name = 'builtin-skill-package-provenance';
const row = { suite: 'package', owner: 'F13', evidencePhase: 'pre-publication', scenarios: { 'AP25.04': [name] } };
const key = 'pre-publication/package/F13/AP25.04/' + name;
const digest = 'a'.repeat(64);

test('AP13.01 real gate validators reject substituted manifest, missing suite and missing scenario', t => {
    const root = fileURLToPath(new URL('../../../', import.meta.url));
    const directory = mkdtempSync(join(tmpdir(), 'Embit-gate-'));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    const hash = data => createHash('sha256').update(data).digest('hex');
    const payload = 'fixture';
    const manifest = JSON.stringify({ schemaVersion: 1, phase: 'product', files: [{ path: 'payload', sha256: hash(payload) }] });
    writeFileSync(join(directory, 'payload'), payload);
    writeFileSync(join(directory, 'package-manifest.json'), manifest);
    const candidate = { directory, digest: hash(manifest) };
    const result = executeGateRejections(candidate, root);
    assert.equal(result.manifestDigest, candidate.digest);
    assert.deepEqual(Object.keys(result.rejected), ['substitution', 'missingSuite', 'missingScenario']);
    writeFileSync(join(directory, 'payload'), 'modified');
    assert.throws(() => executeGateRejections(candidate, root), /PRODUCT_PACKAGE_PAYLOAD/);
});

test('S16 exact package admission binds owner, phase, scenario and a single matching result', () => {
    const sibling = { ...row, scenarios: { 'AP25.04': ['another'] } };
    const others = [sibling, { ...row, evidencePhase: 'post-publication' }, { ...row, owner: 'S16' }, { ...row, suite: 'another' }];
    const rows = [row, ...others];
    assert.deepEqual(packageCoverage(rows), { registered: [], partial: ['package'], missing: ['another'], scenarios: [key] });
    assert.deepEqual(packageCoverage([row]).registered, ['package']);
    const success = { key, packageManifestDigest: digest, state: 'passed', evidence: { calls: [{}] } };
    assert.deepEqual(pendingRequirements(rows, [success], digest), others);
    for (const results of [[], [success, success], [{ ...success, packageManifestDigest: 'b'.repeat(64) }],
        [{ ...success, state: 'failed' }], [{ ...success, key: key + '-other' }],
        ...[null, {}, 'ok', { then() {} }].map(evidence => [{ ...success, evidence }])]) {
        assert.deepEqual(pendingRequirements(rows, results, digest), rows);
    }
});

test('S16 a candidate cannot pass the product gate with only public downloads or required suites pending', () => {
    const pendingScenarios = { 'pre-publication': 0, 'post-publication': 2 };
    assert.match(packageBlockers({ pendingScenarios, missingSuites: [] }).join(), /post-publication.*2/);
    pendingScenarios['post-publication'] = 0;
    assert.match(packageBlockers({ pendingScenarios, missingSuites: ['host'] }).join(), /not registered: host/);
    assert.deepEqual(packageBlockers({ pendingScenarios, missingSuites: [] }), []);
});

test('S16 local-only resume evidence cannot settle OS recovery, even if reported as passed', () => {
    const local = { suite: 'sessions', owner: 'F07', evidencePhase: 'pre-publication', scenarios: { 'AP13.04': ['local-resume'] } };
    assert.deepEqual(packageCoverage([local]), { registered: [], partial: ['sessions'], missing: [], scenarios: [] });
    const receipt = { key: 'pre-publication/sessions/F07/AP13.04/local-resume', packageManifestDigest: digest,
        evidence: { osLockSleepTested: false } };
    for (const state of ['partial', 'passed']) {
        assert.deepEqual(pendingRequirements([local], [{ ...receipt, state }], digest), [local]);
    }
});

test('S16 rejects missing inventory before starting a package executable', t => {
    const directory = mkdtempSync(join(tmpdir(), 'Embit-missing-'));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    const runs = executePackageScenarios({ directory, digest }, [row], directory);
    assert.equal(runs[0].state, 'failed');
    assert.equal(runs[0].packageManifestDigest, digest);
    assert.deepEqual(pendingRequirements([row], runs, digest), [row]);
});

test('AP25.04 packaged CLI checks every inspect result and isolates local state and inherited overrides', t => {
    const directory = mkdtempSync(join(tmpdir(), 'Embit 组件 '));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    mkdirSync(join(directory, 'runtime/skills'), { recursive: true });
    mkdirSync(join(directory, 'app/bin'), { recursive: true });
    copyFileSync(process.execPath, join(directory, 'runtime/node.exe'));
    const license = { spdx: 'Apache-2.0', copyright: 'test', licensePath: 'LICENSE', noticePath: 'NOTICE' };
    const skills = ['a', 'b'].map(id => ({ id, version: '1', source: 'bundled', sha256: id.repeat(64), bytes: 42, license }));
    const expected = { bundleVersion: '1', manifestSha256: digest, skills };
    const list = { skills, bundledRoot: join(directory, 'runtime/skills'), bundle: { version: '1', authorship: 'original-chipdeck-design',
        upstreamTextCopied: false, licenseReview: { state: 'approved', decisionPath: 'LICENSE-REVIEW.json' } } };
    const cli = join(directory, 'app/bin/embit.mjs');
    const fixture = (size = 42) => writeFileSync(cli,         `
        import { join } from 'node:path';
        const args = process.argv.slice(2);
        if (process.env.EMBIT_CLI_RUNTIME_ROOT || process.env.NODE_OPTIONS || process.env.EMBIT_CLI_STATE_DIR !== join(process.cwd(), 'state')) process.exit(2);
        if (args[0] === '--version') console.log('embit 1');
        else {
            const list = ${JSON.stringify(list)};
            const id = args[args.indexOf('--id') + 1];
            const data = args[3] === 'list' ? list : { ...list.skills.find(skill => skill.id === id), size: id === 'b' ? ${size} : 42 };
            console.log(JSON.stringify({ state: 'completed', data }));
        }
    `);
    fixture();
    const receipt = probeSkillCli(directory, expected, '1');
    assert.equal(receipt.calls.length, 4);
    assert.deepEqual(receipt.inspected, ['a', 'b']);
    assert.throws(() => probeSkillCli(directory, expected, '2'), /version mismatch/);
    fixture(43);
    assert.throws(() => probeSkillCli(directory, expected, '1'), /size mismatch for b/);
    writeFileSync(cli, 'console.log("embit 1")');
    assert.throws(() => probeSkillCli(directory, expected, '1'), /Invalid CLI JSON/);
});
