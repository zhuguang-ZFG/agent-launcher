import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, sep } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { cliStatusExecutors } from '../../../scripts/lib/package-cli-status.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const [[key, execute]] = cliStatusExecutors;
const digest = bytes => createHash('sha256').update(bytes).digest('hex');

// Real CLI and task store, test Node and minimal inert runtime markers. No
// prompt should get as far as a model or a worker during these checks.
function component(t, entry = readFileSync(join(root, 'apps/cli/bin/embit.mjs'))) {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 状态组件 '));
    t.after(() => rmSync(directory, { recursive: true, force: true, maxRetries: 3 }));
    function put(name, value) {
        const path = join(directory, name);
        mkdirSync(dirname(path), { recursive: true });
        writeFileSync(path, value);
    }
    put('package.json', JSON.stringify({ name: 'embit', type: 'module', version: '1.0.0' }));
    put('dist/bundle/cli.js', 'throw new Error("unexpected model call")');
    put('runtime/packages/cli-runtime/src/extension.js', '');
    put('runtime/prompts/modes-v2/manifest.json', JSON.stringify({ modeBindings: [{ requiredMode: 'ask' }] }));
    put('runtime/skills/manifest.json', JSON.stringify({ skills: [] }));
    copyFileSync(process.execPath, join(directory, 'runtime/node.exe'));
    const source = join(root, 'apps/cli/src');
    for (const name of readdirSync(source, { recursive: true })) {
        if (statSync(join(source, name)).isFile()) put(join('app/src', name), readFileSync(join(source, name)));
    }
    put('app/bin/embit.mjs', entry);
    const files = readdirSync(directory, { recursive: true }).filter(name => statSync(join(directory, name)).isFile())
        .map(name => ({ path: name.split(sep).join('/'), sha256: digest(readFileSync(join(directory, name))) }));
    const manifest = JSON.stringify({ schemaVersion: 1, phase: 'product', files });
    put('package-manifest.json', manifest);
    return { directory, digest: digest(manifest) };
}

test('AP22.02 CLI component returns single JSON, requires approval and confirms cancellation before dispatch', t => {
    assert.equal(key, 'pre-publication/commands-cli/F11/AP22.02/json-and-exit-status');
    const evidence = execute(component(t), root);
    assert.equal(evidence.cancellation, 'accepted-before-dispatch');
    assert.deepEqual(evidence.calls.map(item => item.exitCode), [2, 2, 2, 2, 2, 4, 3, 0, 5, 5, 0, 130, 0, 130, 1]);
    assert.deepEqual(evidence.calls.filter(item => item.exitCode === 130).map(item => item.label), ['cancel', 'recover']);
    for (const item of evidence.calls) {
        assert.match(item.stdoutSha256, /^[a-f0-9]{64}$/);
        assert.match(item.stderrSha256, /^[a-f0-9]{64}$/);
    }
    assert.match(evidence.recordSha256, /^[a-f0-9]{64}$/);
    assert.doesNotMatch(JSON.stringify(evidence), /测试输入/);
});

test('AP22.02 refuses a substituted manifest, multiple JSON documents and changed package bytes', t => {
    const candidate = component(t, 'console.log("{} {}"); process.exitCode = 2');
    assert.throws(() => execute({ ...candidate, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    assert.throws(() => execute(candidate, root), /single JSON/);
    writeFileSync(join(candidate.directory, 'app/bin/embit.mjs'), 'process.exit(0)');
    assert.throws(() => execute(candidate, root), /PRODUCT_PACKAGE_PAYLOAD/);
});

test('AP22.02 refuses an input echo on stderr even when the receipt and exit code are correct', t => {
    const entry = [
        'import { main, defaultContext } from "../src/main.mjs";',
        'import { readFileSync } from "node:fs";',
        'import { Readable } from "node:stream";',
        'const bytes = readFileSync(0);',
        'process.stderr.write(bytes.toString());',
        'process.exitCode = await main(process.argv.slice(2), { ...defaultContext(), stdin: Readable.from([bytes]) });',
    ].join('\n');
    assert.throws(() => execute(component(t, entry), root), /invalid-utf8 disclosed input/);
});

test('AP22.02 refuses exit 130 for an unconfirmed cancel', t => {
    const entry = [
        'import { main } from "../src/main.mjs";',
        'const status = await main(process.argv.slice(2));',
        'process.exitCode = process.argv.includes("task.cancel") ? 130 : status;',
    ].join('\n');
    assert.throws(() => execute(component(t, entry), root), /unconfirmed-cancel exited 130/);
});
