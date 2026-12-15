import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, cpSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, sep } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { executeKiCad, probeKiCadCli } from '../../../scripts/lib/package-hardware.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');

// Exercise the actual command, using the test Node binary and compiled runtime.
// This isolated component does not establish release package readiness.
function component(t, compile = true) {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit KiCad test '));
    t.after(() => rmSync(directory, { recursive: true, force: true, maxRetries: 3 }));
    const runtime = join(directory, 'runtime');
    mkdirSync(runtime);
    if (compile) {
        execFileSync(process.execPath, [join(root, 'scripts/build-cli-runtime.mjs'), '--target', runtime],
            { cwd: root, windowsHide: true, timeout: 90_000 });
        cpSync(join(root, 'packages/contracts/schemas'), join(runtime, 'packages/contracts/schemas'), { recursive: true });
    }
    writeFileSync(join(directory, 'package.json'), JSON.stringify({ name: 'embit', type: 'module' }));
    copyFileSync(process.execPath, join(runtime, 'node.exe'));
    copyFileSync(join(root, 'runtime/product.json'), join(runtime, 'product.json'));
    for (const part of ['src', 'bin']) cpSync(join(root, 'apps/cli', part), join(directory, 'app', part), { recursive: true });
    return directory;
}

test('AP08.01 packaged hardware inspection checks both KiCad files and their source locations', t => {
    const directory = component(t);
    const files = readdirSync(directory, { recursive: true, encoding: 'utf8' })
        .filter(file => statSync(join(directory, file)).isFile())
        .map(file => ({ path: file.split(sep).join('/'), sha256: sha256(readFileSync(join(directory, file))) }));
    const manifest = JSON.stringify({ schemaVersion: 1, phase: 'product', files });
    writeFileSync(join(directory, 'package-manifest.json'), manifest);
    const { calls, fixtures } = executeKiCad({ directory, digest: sha256(manifest) }, root);
    assert.deepEqual(calls.map(call => call.file), ['root.kicad_sch', 'root.net']);
    for (const call of calls) {
        assert.equal(call.sourceDigest, sha256(readFileSync(join(root, fixtures, call.file))));
        assert.equal(call.exitCode, 0);
        assert.match(call.stdoutSha256, /^[a-f0-9]{64}$/);
        assert.equal(call.lookup.pins[1].connection, 'unknown');
        assert.equal(call.lookup.pins[1].net, null);
    }
    const inputs = join(directory, fixtures);
    mkdirSync(inputs, { recursive: true });
    const source = readFileSync(join(root, fixtures, 'root.kicad_sch'), 'utf8');
    writeFileSync(join(inputs, 'root.kicad_sch'), source.replace('CTRL', 'WRONG'));
    assert.throws(() => probeKiCadCli(directory, directory), /wrong U1 pin 1/);
    writeFileSync(join(inputs, 'root.kicad_sch'), '\n' + source);
    assert.throws(() => probeKiCadCli(directory, directory), /source line/);
});

test('AP08.01 rejects wrong manifest digest, unbound CLI bytes and success without query evidence', t => {
    const directory = component(t, false);
    const cli = join(directory, 'app/bin/embit.mjs');
    const bytes = JSON.stringify({ schemaVersion: 1, phase: 'product', files: [
        { path: 'app/bin/embit.mjs', sha256: sha256(readFileSync(cli)) },
    ] });
    writeFileSync(join(directory, 'package-manifest.json'), bytes);
    assert.throws(() => executeKiCad({ directory, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    writeFileSync(cli, 'console.log("{}")');
    assert.throws(() => executeKiCad({ directory, digest: sha256(bytes) }, root), /PRODUCT_PACKAGE_PAYLOAD/);
    assert.throws(() => probeKiCadCli(directory, root), /missing completed query/);
    rmSync(join(directory, 'runtime/node.exe'));
    assert.throws(() => probeKiCadCli(directory, root), /CLI failed/);
});
