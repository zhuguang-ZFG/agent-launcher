import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { cpSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, sep } from 'node:path';
import { test, type TestContext } from 'node:test';
import { fileURLToPath } from 'node:url';

const repo = fileURLToPath(new URL('../../../', import.meta.url));
const digest = (bytes: Buffer | string) => createHash('sha256').update(bytes).digest('hex');

// Real reviewed assets in a synthetic product tree. No installed product is executed.
function fixture(t: TestContext) {
    const directory = mkdtempSync(join(tmpdir(), 'chipdeck-release-'));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    const skills = join(directory, 'runtime/skills');
    cpSync(join(repo, 'docs/assets/chipdeck/skills'), skills, { recursive: true });
    for (const name of ['LICENSE', 'NOTICE']) cpSync(join(repo, name), join(directory, name));
    function freeze() {
        const files = readdirSync(directory, { recursive: true, encoding: 'utf8' })
            .filter(file => file !== 'package-manifest.json' && statSync(join(directory, file)).isFile())
            .map(file => ({ path: file.split(sep).join('/'), sha256: digest(readFileSync(join(directory, file))) }));
        const manifest = JSON.stringify({ schemaVersion: 1, phase: 'product', files });
        writeFileSync(join(directory, 'package-manifest.json'), manifest);
        return digest(manifest);
    }
    function run(...args: string[]) {
        const result = spawnSync(process.execPath, [join(repo, 'scripts/verify-skill-bundle.mjs'),
            '--package-directory', directory, ...args], { cwd: directory, encoding: 'utf8', timeout: 15_000, windowsHide: true });
        assert.ifError(result.error);
        return result;
    }
    return { skills, freeze, run };
}

test('S16 same-package static evidence cannot stand in for offline CLI execution', t => {
    const { skills, freeze } = fixture(t);
    const directory = join(skills, '../..');
    const artifacts = mkdtempSync(join(realpathSync.native(tmpdir()), 'embit-full-gate-'));
    t.after(() => rmSync(artifacts, { recursive: true, force: true }));
    const pin = freeze();
    const run = (name: string, digest: string) => {
        const output = join(artifacts, name);
        const result = spawnSync(process.execPath, [join(repo, 'scripts/lib/platform-test.mjs'), '--suite', 'all',
            '--scope', 'full-product', '--artifacts', output, '--package-directory', directory, '--package-digest', digest],
            { cwd: artifacts, encoding: 'utf8', timeout: 20000, windowsHide: true });
        assert.ifError(result.error);
        assert.equal(result.status, 1, result.stderr);
        assert.equal(result.stdout.trim(), join(output, 'gate-report.json'), result.stderr);
        return JSON.parse(readFileSync(join(output, 'gate-report.json'), 'utf8'));
    };
    const report = run('same', pin);
    assert.equal(report.package.consumed, false);
    assert.equal(report.packageChecks[0].state, 'failed');
    const skillsCheck = report.packageChecks[1];
    assert.equal(skillsCheck.state, 'passed');
    assert.equal(skillsCheck.packageManifestDigest, pin);
    assert.equal(skillsCheck.evidence.skills.length, 6);
    assert.deepEqual(report.pending, report.requirements);
    writeFileSync(join(skills, 'manifest.json'), 'changed');
    assert.match(run('changed', pin).error, /PRODUCT_PACKAGE_PAYLOAD/);
    assert.equal(run('repinned', freeze()).packageChecks[1].state, 'failed');
});

test('AP25.04 builtin-skill-package-provenance requires the exact candidate bytes and reviewed decision', t => {
    const { skills, freeze, run } = fixture(t);
    const pin = freeze();
    const result = run('--package-digest', pin);
    assert.equal(result.status, 0, result.stderr);
    const receipt = JSON.parse(result.stdout);
    assert.equal(receipt.packageManifestDigest, pin);
    assert.ok(receipt.files.includes('LICENSE-REVIEW.json'));
    assert.equal(receipt.skills.length, 6);
    assert.match(run().stderr, /PRODUCT_PACKAGE_ARGUMENT/);
    assert.match(run('--package-digest', '0'.repeat(64)).stderr, /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    assert.match(run('--package-digest', pin, '--bundle', skills).stderr, /cannot override/);
    const manifest = join(skills, 'manifest.json');
    writeFileSync(manifest, readFileSync(manifest, 'utf8') + ' ');
    assert.match(run('--package-digest', pin).stderr, /PRODUCT_PACKAGE_PAYLOAD/);
    assert.match(run('--package-digest', freeze()).stderr, /SKILL_BUNDLE_SOURCE/);
});

test('AP25.04 repinning the product cannot authorize an extra skill or a changed notice', t => {
    const { skills, freeze, run } = fixture(t);
    mkdirSync(join(skills, 'extra'));
    writeFileSync(join(skills, 'extra/SKILL.md'), 'unapproved');
    assert.match(run('--package-digest', freeze()).stderr, /SKILL_BUNDLE_PATH/);
    writeFileSync(join(skills, '../../NOTICE'), 'replaced');
    assert.match(run('--package-digest', freeze()).stderr, /SKILL_BUNDLE_LICENSE/);
});
