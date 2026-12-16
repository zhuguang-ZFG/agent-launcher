import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { verifyProductLayout, verifyProductPackage } from './product-package.mjs';

const hash = data => createHash('sha256').update(data).digest('hex');
const key = 'pre-publication/services-S16/S16/LEG-10/separate-historical-gates-from-candidate-evidence';

function isolated(probe) {
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit-LEG-'));
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '', HOME: cwd, USERPROFILE: cwd,
        TEMP: cwd, TMP: cwd, TMPDIR: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming'),
        EMBIT_CLI_STATE_DIR: join(cwd, 'state'), EMBIT_CODING_AGENT_DIR: join(cwd, 'agent'), EMBIT_SESSION_DIR: join(cwd, 'sessions') };
    try {
        for (const path of [env.LOCALAPPDATA, env.APPDATA, env.EMBIT_CODING_AGENT_DIR]) mkdirSync(path);
        return probe({ cwd, env, encoding: 'utf8', timeout: 60_000, windowsHide: true, maxBuffer: 1024 * 1024 });
    } finally { rmSync(cwd, { recursive: true, force: true, maxRetries: 3 }); }
}

export function probeGateIsolation({ directory, digest }, root) {
    const product = verifyProductPackage(directory, digest);
    const bytes = readFileSync(join(root, 'tests/platform/gate-requirements.json'));
    const { fullProduct, foundation } = JSON.parse(bytes);
    const gate = resolve(root, 'scripts/lib/platform-test.mjs');
    return isolated(options => {
        const stale = hash('legacy package fixture');
        const history = join(options.cwd, 'legacy');
        const reportFile = path => join(path, 'gate-report.json');
        mkdirSync(history);
        const fixture = JSON.stringify({ schemaVersion: 1, gateScope: 'legacy', state: 'passed', exitCode: 0,
            packageRuns: [{ key, state: 'passed', packageManifestDigest: stale, evidence: { fixture: true } }] });
        writeFileSync(reportFile(history), fixture, { flag: 'wx' });

        function run(scope, output, expectedDigest) {
            const result = spawnSync(process.execPath, [gate, '--suite', 'all', '--scope', scope, '--artifacts', output,
                '--package-directory', product.directory, '--package-digest', expectedDigest], options);
            assert.equal(result.error?.code ?? result.status, 1, 'LEG-10 gate did not reject invalid evidence');
            if (output === history) {
                assert.match(result.stderr, /Use a new output directory/);
                return;
            }
            const report = JSON.parse(readFileSync(reportFile(output)));
            const expected = scope === 'full-product' ? fullProduct.requirements : foundation;
            assert.equal(report.gateScope, scope);
            assert.equal(report.requirementsSha256, hash(bytes));
            assert.equal(report.state, 'failed');
            assert.equal(report.exitCode, result.status);
            assert.deepEqual(report.requirements, expected);
            assert.deepEqual(report.pending, expected);
            assert.deepEqual(report.checks, []);
            assert.deepEqual(report.packageRuns ?? [], []);
            return { report, pending: expected.reduce((n, row) => n + Object.values(row.scenarios).flat().length, 0) };
        }
        run('full-product', history, stale);
        const rejected = run('full-product', join(options.cwd, 'stale'), stale);
        assert.equal(rejected.report.package, null);
        assert.match(rejected.report.error, /^PRODUCT_PACKAGE_MANIFEST_DIGEST:/);
        assert.ok(rejected.report.error.includes(digest) && rejected.report.error.includes(stale));
        const dev = run('development', join(options.cwd, 'development'), digest);
        assert.match(dev.report.error, /Product-package execution is not registered in development scope/);
        assert.deepEqual(dev.report.package, { directory: product.directory, digest, consumed: false });
        assert.equal(hash(readFileSync(reportFile(history))), hash(fixture));
        return { packageManifestDigest: digest, requirementsSha256: hash(bytes), historyFixtureSha256: hash(fixture),
            reuseRejected: true, staleDigest: { error: 'PRODUCT_PACKAGE_MANIFEST_DIGEST', pending: rejected.pending },
            development: { consumed: dev.report.package.consumed, pending: dev.pending } };
    });
}

// These names exercise only the CLI. They cannot settle the UI, automatic
// task, MCP or migration exclusions required by AP10.06 and AP11.01/.03.
const retired = [
    'launcher', 'toolbox', 'newapi.channel', 'account.pool', 'newapi.billing', 'newapi.admin',
    'ccs.takeover', 'agent.login-bridge', 'runtime.bridge', 'gateway.cutover', 'client.migrate',
    'launcher.template', 'broadcast', 'workspace.sync', 'security.center', 'system.cleanup', 'clash',
];

export function probeLegacyCli(directory, version) {
    const node = resolve(directory, 'runtime/node.exe');
    const cli = resolve(directory, 'app/bin/embit.mjs');
    return isolated(options => {
        const calls = [];
        function query(id, expectedExit) {
            const result = spawnSync(node, [cli, 'command', id, '--json'], options);
            assert.equal(result.error?.code ?? result.status, expectedExit, 'Unexpected CLI exit for ' + id);
            assert.deepEqual(readdirSync(options.cwd, { recursive: true }).sort(), ['agent', 'local', 'roaming'],
                'CLI wrote state during a read or rejection');
            const receipt = JSON.parse(result.stdout);
            assert.ok(receipt.schemaVersion === 1 && receipt.commandId === id && !receipt.operationId);
            calls.push({ id, exitCode: result.status, stdoutSha256: hash(result.stdout) });
            return receipt;
        }
        const catalog = query('command.help', 0);
        assert.ok(catalog.kind === 'QueryResult' && catalog.state === 'completed' && !catalog.error &&
            version && catalog.data.version === version && Array.isArray(catalog.data.commands));
        const names = new Set();
        for (const command of catalog.data.commands) {
            assert.ok(Array.isArray(command.aliases) && command.aliases.length);
            for (const name of [command.id, ...command.aliases]) {
                assert.ok(typeof name === 'string' && name && !names.has(name));
                assert.ok(!retired.includes(name.toLowerCase()), 'CLI catalog includes a retired name');
                names.add(name);
            }
        }
        for (const id of ['command.help', 'extension.mcp', 'embedded.build', 'session.select-model']) assert.ok(names.has(id));
        for (const id of retired) {
            const receipt = query(id, 2);
            assert.ok(receipt.kind === 'OperationReceipt' && receipt.state === 'failed' &&
                receipt.error?.code === 'UnknownCommand' && !receipt.data, 'CLI did not reject ' + id);
        }
        return { scope: 'cli-only', version, commandCount: catalog.data.commands.length,
            rejected: [...retired], calls };
    });
}

function executeLegacy({ directory, digest }, root) {
    const product = verifyProductLayout(directory, digest);
    const result = probeGateIsolation({ directory: product.directory, digest }, root);
    verifyProductLayout(product.directory, digest);
    return result;
}

export const legacyExecutors = [[key, executeLegacy]];
