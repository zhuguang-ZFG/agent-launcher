import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { verifyProductPackage } from './product-package.mjs';

const key = 'pre-publication/services-S16/S16/AP22.02/json-status-cancellation-and-stable-exit-codes';
const hash = bytes => createHash('sha256').update(bytes).digest('hex');

function check(condition, message) {
    if (!condition) throw new Error('Offline CLI: ' + message);
}

// Exercise the actual cmd launcher with redirected input, not the installer.
function executeOffline({ directory, digest }, root) {
    const pkg = verifyProductPackage(directory, digest);
    const { version } = JSON.parse(readFileSync(pkg.manifestPath));
    check(typeof version === 'string' && version, 'missing candidate version');
    const cmd = join(process.env.SystemRoot, 'System32/cmd.exe');
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 离线检查 '));
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '', HOME: cwd, USERPROFILE: cwd,
        TEMP: cwd, TMP: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming'),
        EMBIT_CLI_STATE_DIR: join(cwd, 'default'), EMBIT_CODING_AGENT_DIR: join(cwd, 'agent'), EMBIT_SESSION_DIR: join(cwd, 'sessions'),
        PI_OFFLINE: '1', PI_SKIP_VERSION_CHECK: '1', OFFLINE_ENTRY: join(pkg.directory, 'embit.cmd'), OFFLINE_DATA: join(cwd, '数据 根') };
    const calls = [];
    function run(label, flags, expectedExit = 0) {
        // Only constant switches enter cmd. Both paths are quoted environment references.
        const child = spawnSync(cmd, ['/d', '/v:off', '/s', '/c', '""%OFFLINE_ENTRY%" ' + flags + '"'],
            { cwd, env, input: '', windowsHide: true, windowsVerbatimArguments: true, timeout: 15_000, maxBuffer: 1024 * 1024 });
        check(!child.error && child.status === expectedExit, label + ' exited ' + (child.error?.code ?? child.status));
        check(readdirSync(cwd, { recursive: true }).sort().join(',') === 'local,roaming', label + ' wrote state');
        const decoder = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true });
        const out = decoder.decode(child.stdout), err = decoder.decode(child.stderr);
        check(!/[\u001b\u009b]/u.test(out + err), label + ' produced ANSI output');
        calls.push({ label, exitCode: child.status, stdoutSha256: hash(child.stdout), stderrSha256: hash(child.stderr) });
        if (!flags.includes('--json')) return out.trim();
        let receipt;
        try { receipt = JSON.parse(out); } catch { throw new Error('Offline CLI: expected a single JSON document for ' + label); }
        check(receipt?.schemaVersion === 1 && !receipt.operationId, label + ' unexpected operation');
        if (expectedExit === 2) {
            check(receipt.kind === 'OperationReceipt' && receipt.state === 'failed' && receipt.error?.code === 'InvalidInput' &&
                receipt.error.message?.includes('--input-file') && err.includes('InvalidInput'), 'wrong non-TTY diagnostic');
        } else {
            check(receipt.kind === 'QueryResult' && !receipt.error && receipt.data, label + ' missing query result');
        }
        return receipt;
    }
    try {
        for (const dir of [env.LOCALAPPDATA, env.APPDATA]) mkdirSync(dir);
        check(run('version', '--version') === 'embit ' + version, 'version mismatch');
        const help = run('help', '--help');
        check(help.includes('Embit ' + version) && help.includes('用法') && help.includes('退出码') &&
            ['embit doctor', 'embit --version', '--json', 'task.status'].every(item => help.includes(item)), 'incomplete Chinese help');
        const setup = run('setup', 'setup --data-root "%OFFLINE_DATA%" --json', 4);
        const steps = setup.data.setup;
        check(setup.commandId === 'setup' && setup.state === 'unavailable' && Array.isArray(steps) &&
            steps.some(step => step.id === 'runtime' && step.state === 'ready' && step.detail?.includes(pkg.directory)) &&
            steps.some(step => step.id === 'state' && step.state === 'missing' && step.detail?.includes(env.OFFLINE_DATA)) &&
            steps.some(step => step.id === 'model-config' && step.state === 'missing' && step.detail?.includes('--input-file')),
            'incorrect setup diagnostics');
        run('missing-input', 'setup --probe --json', 2);
        const list = run('projects', 'project list --data-root "%OFFLINE_DATA%" --json');
        check(list.commandId === 'project.list' && list.state === 'completed' && list.data.root === env.OFFLINE_DATA &&
            Array.isArray(list.data.projects) && !list.data.projects.length, 'unexpected project root or entries');
        verifyProductPackage(pkg.directory, digest);
        return { packageManifestDigest: digest, scope: 'cmd-offline-cli-only', launcher: 'embit.cmd', version,
            developmentPath: false, dataRootCreated: false, calls };
    } finally {
        rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
    }
}

export const partialOfflineExecutors = [[key, executeOffline]];
