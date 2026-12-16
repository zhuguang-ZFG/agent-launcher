import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { testCounts } from './platform-build.mjs';

// Test drivers stay outside the product. Only imports of the candidate's own
// workspace modules and built-in Node APIs are allowed in these drivers.
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
async function loadCases(runtime, driver, registerHooks) {
    let bound = false;
    registerHooks({ resolve(id, context, next) {
        if (context.parentURL !== driver || id.startsWith('node:')) return next(id, context);
        const local = /^\.\.\/\.\.\/\.\.\/(packages\/[a-z-]+\/src\/(?:[A-Za-z0-9_-]+\/)*[A-Za-z0-9_-]+\.ts)$/.exec(id);
        if (!local) throw new Error('Unexpected test driver dependency');
        const resolved = next(new URL(local[1], runtime).href, context);
        bound = true;
        return resolved;
    } });
    await import(driver);
    if (!bound) throw new Error('Unbound workspace driver');
}

export function checkCases(tap, prefix, count, source) {
    const counts = testCounts(tap);
    const expected = [...source.matchAll(/^test\((["'])(.+?)\1,/gm)].map(match => match[2]).filter(name => name.startsWith(prefix + ' '));
    const cases = [...tap.matchAll(/^ok \d+ - (.+?)\r?$/gm)].map(match => match[1]);
    if (counts.passed !== count || counts.total !== count || new Set(cases).size !== count || cases.length !== count ||
        expected.length !== count || cases.some((name, index) => name !== expected[index]) || /^# .*blocked:/mi.test(tap)) {
        throw new Error('Incomplete candidate checks for ' + prefix);
    }
    return cases;
}

function run(candidate, root, file, prefix, count) {
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 工作区 '));
    try {
        const source = readFileSync(join(root, 'tests/platform', file + '.test.ts'), 'utf8');
        const runtime = pathToFileURL(join(candidate.directory, 'runtime/workspace-runtime')).href + '/';
        const driver = "import { registerHooks } from 'node:module';\nawait (" + loadCases.toString() + ')(' +
            JSON.stringify(runtime) + ", new URL('./cases.ts', import.meta.url).href, registerHooks);";
        writeFileSync(join(cwd, 'cases.ts'), source, { flag: 'wx' });
        writeFileSync(join(cwd, 'driver.test.mjs'), driver, { flag: 'wx' });
        const result = spawnSync(join(candidate.directory, 'runtime/node.exe'), ['--test', '--test-reporter=tap',
            '--test-name-pattern=^' + prefix.replaceAll('.', '[.]') + ' ', 'driver.test.mjs'], {
            cwd, encoding: 'utf8', timeout: 90_000, windowsHide: true, maxBuffer: 2 ** 20,
            env: { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '', HOME: cwd, USERPROFILE: cwd,
                LOCALAPPDATA: cwd, APPDATA: cwd, TMP: cwd, TEMP: cwd },
        });
        if (result.error || result.status !== 0) {
            const failing = result.stdout?.match(/^not ok \d+ - (.+)$/m)?.[1];
            throw new Error(file + ' failed at ' + (failing ?? result.error?.code ?? result.status));
        }
        return { file, prefix, cases: checkCases(result.stdout, prefix, count, source), testSha256: sha256(source),
            driverSha256: sha256(driver), tapSha256: sha256(result.stdout), exitCode: result.status };
    } finally { rmSync(cwd, { recursive: true, force: true, maxRetries: 3 }); }
}

// Register only module-level acceptance. A fixture cannot attest sleep, real
// ConPTY, a full volume, or a restore on another Windows account.
const cases = [
    ['sessions/F07/AP02.02/concurrent-prompt-admission', 'prompt runtime fixture', ['sessions/input-admission', 2], ['sessions/receipt-identity', 2]],
    ['sessions/F07/AP02.03/runtime-cancel-and-recovery', 'prompt runtime fixture', ['sessions/input-admission', 4], ['sessions/receipt-identity', 6]],
    ['sessions/F07/AP02.06/snapshot-cursor-reconnect', 'SQLite session store', ['sessions/reconnect', 5], ['sessions/recovery', 2]],
    ['sessions/F07/AP12.04/root-shutdown-session-tail-writer-last', 'Host control fixture', ['sessions/shutdown', 24], ['sessions/terminal-tail', 4]],
    ['sessions/F07/AP12.07/input-receipt', 'prompt runtime fixture', ['sessions/input-admission', 1], ['sessions/input-admission', 2, 'AP02.02']],
    ['sessions/F07/AP16.02/session-recovery', 'reopened session ledger', ['sessions/recovery', 2]],
    ['context-egress/F08/AP02.08/sealed-context', 'content store', ['runtime/context', 6]],
    ['context-egress/F08/AP09.05/atomic-budget', 'budget ledger', ['budgets/reservation', 8]],
    ['context-egress/F08/AP09.06/dispatch-egress', 'loopback HTTP', ['egress/dispatch', 7]],
    ['context-egress/F08/AP15.06/revoked-source-denied', 'loopback HTTP', ['egress/dispatch', 1]],
    ['runtime/F09/AP16.04/initial-modes', 'mode service', ['sessions/modes', 11]],
    ['data-lifecycle/F10/AP16.02/restore-identity', 'local restore with volume and authority fixtures', ['backup/recovery', 15, 'F10']],
];

export const workspaceExecutors = cases.map(([binding, boundary, ...drivers]) => ['pre-publication/' + binding,
    (candidate, root) => ({ boundary, drivers: drivers.map(([file, count, prefix = binding.split('/')[2]]) =>
        run(candidate, root, file, prefix, count)) })]);
