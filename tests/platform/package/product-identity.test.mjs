import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const repo = fileURLToPath(new URL('../../../', import.meta.url));
const product = JSON.parse(readFileSync(join(repo, 'runtime/product.json'), 'utf8'));
const brand = JSON.parse(readFileSync(join(repo, product.brandManifest), 'utf8'));

// Exercise the real checker with isolated version metadata and the reviewed brand sources.
function fixture(t) {
    const root = mkdtempSync(join(tmpdir(), 'embit-product-identity-'));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    mkdirSync(join(root, 'runtime'));
    const script = 'scripts/check-product-identity.mjs';
    for (const file of [script, product.brandManifest, ...Object.keys(brand.exports.sourceHashes)]) {
        mkdirSync(dirname(join(root, file)), { recursive: true });
        copyFileSync(join(repo, file), join(root, file));
    }
    return (version, channel, buildNumber = 1) => {
        const windowsFileVersion = version.split('-')[0] + '.' + buildNumber;
        writeFileSync(join(root, 'runtime/product.json'), JSON.stringify({ ...product, version, channel, buildNumber, windowsFileVersion }));
        writeFileSync(join(root, 'package.json'), JSON.stringify({ version }));
        writeFileSync(join(root, 'package-lock.json'), JSON.stringify({ version, packages: { '': { version } } }));
        const result = spawnSync(process.execPath, [script, '--source-only'], {
            cwd: root, encoding: 'utf8', timeout: 15_000, windowsHide: true,
        });
        assert.ifError(result.error);
        return result;
    };
}

test('AP13.07 numeric prereleases use the product channel and match the Windows build number', t => {
    const check = fixture(t);
    for (const [version, channel, build] of [['0.1.0-1', 'alpha', 1], ['0.1.0-12', 'beta', 12], ['0.1.0-13', 'rc', 13]]) {
        const result = check(version, channel, build);
        assert.equal(result.status, 0, result.stderr);
        const receipt = JSON.parse(result.stdout);
        assert.equal(receipt.channel, channel);
        assert.equal(receipt.releaseTag, 'embit-v' + version);
        assert.equal(receipt.windowsFileVersion, '0.1.0.' + build);
    }
    assert.match(check('0.1.0-2', 'alpha', 1).stderr, /buildNumber/);
    assert.match(check('0.1.0-01', 'alpha').stderr, /SemVer/);
    assert.match(check('0.1.0-1.2', 'alpha').stderr, /channel/);
});

test('AP13.07 stable and named prereleases require matching channels', t => {
    const check = fixture(t);
    for (const [version, channel] of [['1.0.0', 'stable'], ['0.1.0-alpha.1', 'alpha'], ['0.1.0-rc.1', 'rc']]) {
        const result = check(version, channel);
        assert.equal(result.status, 0, result.stderr);
    }
    for (const [version, channel] of [
        ['1.0.0', 'beta'], ['0.1.0-1', 'stable'], ['0.1.0-1', 'nightly'], ['0.1.0-stable.1', 'stable'],
        ['0.1.0-beta.1', 'rc'], ['0.1.0-nightly.1', 'nightly'],
    ]) {
        const result = check(version, channel);
        assert.equal(result.status, 1, version + ' / ' + channel);
        assert.match(result.stderr, /channel/);
    }
});
