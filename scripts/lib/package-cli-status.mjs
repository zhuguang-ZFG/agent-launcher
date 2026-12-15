import { spawnSync } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { verifyProductPackage } from './product-package.mjs';

const hash = bytes => createHash('sha256').update(bytes).digest('hex');
const key = 'pre-publication/commands-cli/F11/AP22.02/json-and-exit-status';

function check(condition, message) {
    if (!condition) throw new Error('Packaged CLI status: ' + message);
}

// Create an accepted task using the packaged store. No worker is started. This
// exercises confirmed cancellation before dispatch, not termination of a live Pi.
const acceptTask = [
    'const { createTaskRecord } = await import(process.argv[1]);',
    'const result = await createTaskRecord(process.env.EMBIT_CLI_STATE_DIR, process.argv[2], { commandId: "agent.run" });',
    'if (!result.applied || result.record.state !== "accepted") process.exitCode = 1;',
].join('\n');

function executeCliStatus({ directory, digest }, root) {
    const pkg = verifyProductPackage(directory, digest);
    const node = join(pkg.directory, 'runtime/node.exe');
    const cli = join(pkg.directory, 'app/bin/embit.mjs');
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 命令状态 '));
    const state = join(cwd, '用户 状态');
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '',
        TEMP: cwd, TMP: cwd, HOME: cwd, USERPROFILE: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming'),
        EMBIT_CLI_STATE_DIR: state, EMBIT_CODING_AGENT_DIR: join(cwd, 'agent'), EMBIT_SESSION_DIR: join(cwd, 'sessions') };
    const marker = '测试输入-' + randomUUID();
    const calls = [];
    function run(args, input = '') {
        return spawnSync(node, args, { cwd, env, input, windowsHide: true, timeout: 20_000, maxBuffer: 1024 * 1024 });
    }
    function invoke(label, args, exitCode, kind, expectedState, errorCode, input) {
        const result = run([cli, ...args, '--json'], input);
        check(!result.error && result.status === exitCode, label + ' exited ' + (result.error?.code ?? result.status));
        let receipt, diagnostics;
        try {
            const decoder = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true });
            const output = decoder.decode(result.stdout);
            diagnostics = decoder.decode(result.stderr);
            receipt = JSON.parse(output);
        } catch { throw new Error('Packaged CLI status: invalid UTF-8 or single JSON at ' + label); }
        check(!JSON.stringify(receipt).includes(marker) && !diagnostics.includes(marker), label + ' disclosed input');
        const commandId = args[0] === 'command' ? args[1] : args.slice(0, 2).join('.');
        check(receipt?.schemaVersion === 1 && receipt.kind === kind && receipt.state === expectedState &&
            (receipt.commandId === commandId || (args[0] === 'agent' && errorCode && !receipt.commandId)), label + ' wrong receipt');
        if (errorCode) {
            check(receipt.error?.code === errorCode && receipt.error.hint && receipt.error.message &&
                diagnostics.includes(errorCode) && diagnostics.includes(receipt.error.hint) && !receipt.data,
                label + ' wrong error or missing diagnostic');
        } else check(!receipt.error, label + ' unexpected error');
        calls.push({ label, commandId: receipt.commandId, exitCode, kind, state: expectedState, errorCode,
            stdoutSha256: hash(result.stdout), stderrSha256: hash(result.stderr) });
        return receipt;
    }
    function reject(label, args, exit, code, input) {
        invoke(label, args, exit, 'OperationReceipt', exit === 4 ? 'unavailable' : 'failed', code, input);
    }
    try {
        const project = join(cwd, '测试 工程');
        for (const folder of [project, env.LOCALAPPDATA, env.APPDATA, env.EMBIT_CODING_AGENT_DIR]) mkdirSync(folder);
        writeFileSync(join(project, 'package.json'), '{}');
        const inputFile = join(cwd, '提示 输入.txt');
        const prompt = ['agent', 'run'];
        reject('empty-stdin', prompt, 2, 'InvalidInput');
        reject('invalid-utf8', prompt, 2, 'InvalidInput', Buffer.concat([Buffer.from(marker), Buffer.from([0xff])]));
        for (const [label, content] of [['bom', '\uFEFF' + marker], ['oversize', marker + 'x'.repeat(1024 * 1024)]]) {
            writeFileSync(inputFile, content);
            reject(label, [...prompt, '--input-file', inputFile], 2, 'InvalidInput');
            check(readFileSync(inputFile, 'utf8') === content, 'rejected input changed');
        }
        reject('exclusive-input', [...prompt, '--credential-stdin', '--input-file', inputFile], 2, 'InvalidInput', marker);
        reject('unavailable', ['command', 'extension.plugin', '--action', 'enable', '--id', 'demo', '--scope', 'project'],
            4, 'CapabilityUnavailable');
        check(!existsSync(state), 'rejected input created state');
        const preview = invoke('approval', ['command', 'project.open', '--path', project], 3, 'CommandPreview', 'approval-required');
        check(preview.dto?.path === project && preview.dto.commandId === 'project.open' && preview.previewId &&
            /^sha256:[0-9a-f]{64}$/.test(preview.previewDigest), 'wrong project preview');
        const list = invoke('projects', ['project', 'list'], 0, 'QueryResult', 'completed');
        check(list.data?.root === state && Array.isArray(list.data.projects) && !list.data.projects.length,
            'unapproved project was published or state root changed');

        const id = randomUUID(), cancelId = randomUUID();
        const status = ['command', 'task.status', '--operation', id];
        const cancel = ['command', 'task.cancel', '--operation', id, '--operation-id', cancelId];
        const file = join(state, 'CliState', 'tasks', id + '.json');
        reject('unknown-status', status, 5, 'ResultUnknown');
        reject('unconfirmed-cancel', cancel, 5, 'ResultUnknown');
        check(!existsSync(file), 'unknown task was created');
        const setup = run(['--input-type=module', '-e', acceptTask, pathToFileURL(join(pkg.directory, 'app/src/task-store.mjs')).href, id]);
        check(!setup.error && setup.status === 0, 'could not create an isolated accepted task');
        const accepted = invoke('accepted', status, 0, 'QueryResult', 'accepted');
        const taskId = accepted.data?.taskId;
        check(accepted.operationId === id && taskId && taskId !== id && accepted.data.recordState === 'accepted' &&
            accepted.data.workerPid === null, 'wrong accepted task');
        const cancelled = invoke('cancel', cancel, 130, 'OperationReceipt', 'cancelled');
        check(cancelled.operationId === id && cancelled.data?.taskId === taskId && cancelled.data.cancelOutcome === 'cancelled' &&
            cancelled.data.cancelOperationId === cancelId, 'cancellation did not match the original task');
        const bytes = readFileSync(file);
        const record = JSON.parse(bytes);
        check(record.state === 'cancelled' && record.operationId === id && record.taskId === taskId && record.finishedAt &&
            record.cancelOperationId === cancelId && record.cancelReason === 'client-before-run', 'missing cancellation settlement');
        const lookup = invoke('lookup', ['command', 'task.status', '--task', taskId], 0, 'QueryResult', 'cancelled');
        const replay = invoke('recover', ['agent', 'run', '--operation-id', id], 130, 'OperationReceipt', 'cancelled');
        check(lookup.operationId === id && lookup.data?.taskId === taskId && replay.operationId === id &&
            replay.data?.taskId === taskId && replay.data.resumed === true && bytes.equals(readFileSync(file)), 'recovery changed settlement');
        const damagedId = randomUUID();
        const damaged = join(state, 'CliState', 'tasks', damagedId + '.json');
        writeFileSync(damaged, marker, { flag: 'wx' });
        reject('damaged-record', ['command', 'task.status', '--operation', damagedId], 1, 'OperationFailed');
        check(readFileSync(damaged, 'utf8') === marker, 'damaged record was overwritten');
        return { calls, cancellation: 'accepted-before-dispatch', recordSha256: hash(bytes) };
    } finally {
        rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
    }
}

export const cliStatusExecutors = [[key, executeCliStatus]];
