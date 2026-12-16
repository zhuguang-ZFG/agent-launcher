import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { legacyExecutors, probeGateIsolation, probeLegacyCli } from '../../../scripts/lib/package-legacy.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const hash = data => createHash('sha256').update(data).digest('hex');

function temporary(t) {
    const path = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit-LEG-'));
    t.after(() => rmSync(path, { recursive: true, force: true, maxRetries: 3 }));
    return path;
}

test('S16 LEG-10 refuses a substituted package before starting the gate', t => {
    const directory = temporary(t);
    writeFileSync(join(directory, 'package-manifest.json'), '{}');
    assert.deepEqual(legacyExecutors.map(([key]) => key), [
        'pre-publication/services-S16/S16/LEG-10/separate-historical-gates-from-candidate-evidence',
    ]);
    assert.throws(() => legacyExecutors[0][1]({ directory, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
});

test('S16 LEG-10 real gate isolates an old successful report, a stale digest and development scope', t => {
    const directory = temporary(t);
    writeFileSync(join(directory, 'payload'), 'component');
    const manifest = JSON.stringify({ schemaVersion: 1, phase: 'product', files: [{ path: 'payload', sha256: hash('component') }] });
    writeFileSync(join(directory, 'package-manifest.json'), manifest);
    const candidate = { directory, digest: hash(manifest) };
    const result = probeGateIsolation(candidate, root);
    assert.equal(result.packageManifestDigest, candidate.digest);
    assert.match(result.historyFixtureSha256, /^[a-f0-9]{64}$/u);
    assert.equal(result.reuseRejected, true);
    assert.equal(result.staleDigest.error, 'PRODUCT_PACKAGE_MANIFEST_DIGEST');
    assert.equal(result.development.consumed, false);
    assert.ok(result.staleDigest.pending > result.development.pending && result.development.pending > 0);
    writeFileSync(join(directory, 'payload'), 'drift');
    assert.throws(() => probeGateIsolation(candidate, root), /PRODUCT_PACKAGE_PAYLOAD/);
});

test('S16 CLI exclusion probe rejects a retired alias and state writes during rejected commands', t => {
    const directory = temporary(t);
    mkdirSync(join(directory, 'app/bin'), { recursive: true });
    mkdirSync(join(directory, 'runtime'));
    copyFileSync(process.execPath, join(directory, 'runtime/node.exe'));
    const fixture = mode => writeFileSync(join(directory, 'app/bin/embit.mjs'), `
        import { writeFileSync } from 'node:fs';
        const mode = ${JSON.stringify(mode)};
        const [, , verb, commandId] = process.argv;
        if (verb !== 'command' || !process.argv.includes('--json')) process.exit(1);
        const query = commandId === 'command.help';
        const commands = ['command.help', 'extension.mcp', 'embedded.build', 'session.select-model'].map(id =>
            ({ id, aliases: [id.split('.')[1]] }));
        if (mode === 'alias') commands[1].aliases.push('clash');
        if (mode === 'write' && !query) writeFileSync('activated', '1');
        console.log(JSON.stringify({ schemaVersion: 1, commandId, ...(query ?
            { kind: 'QueryResult', state: 'completed', data: { version: '1', commands } } :
            { kind: 'OperationReceipt', state: 'failed', error: { code: 'UnknownCommand' } }) }));
        process.exitCode = query ? 0 : 2;
    `);
    fixture('alias');
    assert.throws(() => probeLegacyCli(directory, '1'), /retired name/);
    fixture('write');
    assert.throws(() => probeLegacyCli(directory, '1'), /wrote state/);
    fixture('ok');
    const evidence = probeLegacyCli(directory, '1');
    assert.equal(evidence.scope, 'cli-only');
    assert.ok(evidence.rejected.includes('clash'));
    assert.ok(evidence.rejected.includes('newapi.channel'));
});
