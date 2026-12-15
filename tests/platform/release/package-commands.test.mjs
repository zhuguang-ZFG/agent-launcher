import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, sep } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { executeCommandHelp, executeCommandRegistry } from '../../../scripts/lib/package-commands.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const digest = bytes => createHash('sha256').update(bytes).digest('hex');

// A copy of the CLI with the test runner's Node. Deliberately remove one
// contribution or field so these negative tests survive product improvements.
function fixture(t, entryPoint) {
    const directory = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 命令组件 '));
    t.after(() => rmSync(directory, { recursive: true, force: true, maxRetries: 3 }));
    mkdirSync(join(directory, 'runtime'));
    copyFileSync(process.execPath, join(directory, 'runtime/node.exe'));
    copyFileSync(join(root, 'runtime/product.json'), join(directory, 'runtime/product.json'));
    mkdirSync(join(directory, 'app/bin'), { recursive: true });
    const source = join(root, 'apps/cli/src');
    mkdirSync(join(directory, 'app/src'));
    for (const name of readdirSync(source, { recursive: true })) {
        const destination = join(directory, 'app/src', name);
        if (statSync(join(source, name)).isDirectory()) mkdirSync(destination);
        else copyFileSync(join(source, name), destination);
    }
    const version = '1.2.3-test';
    writeFileSync(join(directory, 'package.json'), JSON.stringify({ name: 'embit', type: 'module', version }));
    writeFileSync(join(directory, 'app/bin/embit.mjs'), entryPoint);
    const files = readdirSync(directory, { recursive: true }).filter(name => statSync(join(directory, name)).isFile())
        .map(name => ({ path: name.split(sep).join('/'), sha256: digest(readFileSync(join(directory, name))) }));
    const manifest = JSON.stringify({ schemaVersion: 1, phase: 'product', version, files });
    writeFileSync(join(directory, 'package-manifest.json'), manifest);
    return { directory, digest: digest(manifest) };
}

test('AP25.01 real CLI rejects invalid arguments and unavailable actions, incomplete catalog cannot settle the scenario', t => {
    const candidate = fixture(t, `
        import { COMMANDS } from '../src/registry.mjs';
        import { main } from '../src/main.mjs';
        const index = COMMANDS.findIndex(entry => entry.id === 'project.git');
        if (index >= 0) COMMANDS.splice(index, 1);
        process.exitCode = await main(process.argv.slice(2));
    `);
    assert.throws(() => executeCommandRegistry(candidate, root), error => {
        assert.match(error.message, /missing typed commands: .*project\.git/);
        const { calls } = error.evidence;
        assert.deepEqual(calls.map(call => call.exitCode), [0, 0, 0, 2, 2, 2, 2, 4]);
        assert.deepEqual(calls.slice(3).map(call => call.errorCode),
            ['UnknownCommand', 'InvalidInput', 'InvalidInput', 'InvalidInput', 'CapabilityUnavailable']);
        assert.ok(calls.every(call => /^[0-9a-f]{64}$/.test(call.stdoutSha256)));
        return true;
    });
});

test('AP25.02 offline help and alias comparison cannot settle a missing definition digest', t => {
    const candidate = fixture(t, `
        import { main, defaultContext } from '../src/main.mjs';
        const ctx = defaultContext();
        if (process.argv.includes('--json')) ctx.stdout = { write(text) {
            const receipt = JSON.parse(text);
            if (receipt.data) delete receipt.data.definitionDigest;
            console.log(JSON.stringify(receipt));
        }};
        process.exitCode = await main(process.argv.slice(2), ctx);
    `);
    assert.throws(() => executeCommandHelp(candidate, root), error => {
        assert.match(error.message, /missing CommandHelpResult definitionDigest/);
        const { calls } = error.evidence;
        assert.deepEqual(calls.map(call => call.exitCode), [0, 0, 0, 0, 0, 2, 2, 2]);
        assert.deepEqual(calls.slice(5).map(call => call.errorCode), ['InvalidInput', 'UnknownCommand', 'InvalidInput']);
        assert.equal(calls[2].stdoutSha256, calls[3].stdoutSha256);
        return true;
    });
});

test('AP25.01/02 refuse a wrong manifest, injected bytes or a successful exit without a query', t => {
    const candidate = fixture(t, 'console.log("{}")');
    assert.throws(() => executeCommandRegistry({ ...candidate, digest: '0'.repeat(64) }, root), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
    assert.throws(() => executeCommandHelp(candidate, root), /wrong command receipt/);
    writeFileSync(join(candidate.directory, 'app/bin/embit.mjs'), 'process.exit(0)');
    assert.throws(() => executeCommandRegistry(candidate, root), /PRODUCT_PACKAGE_PAYLOAD/);
});

test('AP25.02 rejects state created during offline help, including before an error', t => {
    const candidate = fixture(t, `
        import { mkdirSync } from 'node:fs';
        mkdirSync(process.env.EMBIT_CLI_STATE_DIR);
        console.log('{}');
    `);
    assert.throws(() => executeCommandHelp(candidate, root), /wrote state/);
});
