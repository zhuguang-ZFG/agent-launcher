import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { pickProject, sendPrompt } from '../../../apps/desktop/src/bridge.ts';
import { callCommand, encodeCommandArguments } from '../../../apps/desktop/src/bridge/client.ts';
import {
    BridgeValidationError, commandSchemas, isCommandName, MAX_COMMAND_ARGUMENT_BYTES, platformIdentitySchema,
} from '../../../apps/desktop/src/bridge/schemas.ts';

const repository = fileURLToPath(new URL('../../../', import.meta.url));

function readJson(path: string): any {
    return JSON.parse(readFileSync(join(repository, path), 'utf8'));
}

function collectRendererSources(directory: string): string[] {
    const files: string[] = [];
    for (const entry of readdirSync(directory, { withFileTypes: true })) {
        const path = join(directory, entry.name);
        if (entry.isDirectory()) files.push(...collectRendererSources(path));
        else if (/\.(ts|tsx)$/.test(entry.name)) files.push(path);
    }
    return files;
}

test('F12.2 window capability admits only the named core permission', () => {
    const capability = readJson('apps/desktop/src-tauri/capabilities/default.json');
    assert.equal(capability.identifier, 'default');
    assert.deepEqual(capability.windows, ['main']);
    assert.deepEqual(capability.permissions, ['core:default']);
});

test('F12.2 content policy keeps a self-only CSP without remote script sources', () => {
    const tauri = readJson('apps/desktop/src-tauri/tauri.conf.json');
    const csp: string = tauri.app.security.csp;
    assert.match(csp, /default-src 'self'/);
    assert.match(csp, /script-src 'self'/);
    assert.doesNotMatch(csp, /unsafe-eval/);
    assert.doesNotMatch(csp, /script-src[^;]*https?:/);
});

test('F12.2 native invoke surface matches the typed command allowlist', () => {
    const source = readFileSync(join(repository, 'apps/desktop/src-tauri/src/lib.rs'), 'utf8');
    const handler = /generate_handler!\[([^\]]*)\]/.exec(source);
    assert.ok(handler, 'lib.rs registers a named handler list');
    const commands = handler![1].split(',')
        .map((entry) => entry.trim())
        .filter(Boolean)
        .map((entry) => entry.replace(/^.*::/, ''))
        .sort();
    assert.deepEqual(commands, Object.keys(commandSchemas).sort());
});

test('F12.2 renderer has no shell, filesystem or node import surface', () => {
    const files = collectRendererSources(join(repository, 'apps/desktop/src'));
    assert.ok(files.length >= 4);
    for (const file of files) {
        const text = readFileSync(file, 'utf8');
        assert.doesNotMatch(text, /@tauri-apps\/plugin-/, file);
        assert.doesNotMatch(text, /from "node:|require\("node:/, file);
        assert.doesNotMatch(text, /@tauri-apps\/api\/(?!core)/, file);
    }
});

test('F12.2 bridge rejects unknown commands before any native invoke', async () => {
    let calls = 0;
    const invoke = async () => { calls += 1; return undefined; };
    await assert.rejects(callCommand('shell_open', undefined, invoke), BridgeValidationError);
    await assert.rejects(callCommand('__TAURI_INTERNALS__', undefined, invoke), /Unknown bridge command/);
    assert.equal(calls, 0);
    assert.equal(isCommandName('platform_identity'), true);
    assert.equal(isCommandName('fs_read'), false);
});

test('F12.2 Host status rejects session identifiers at either level of the response', async () => {
    const phases = {
        starting: 0, idle: 0, running: 1, 'awaiting-approval': 0,
        cancelling: 0, interrupted: 0, faulted: 0, closed: 0,
    };
    const status = { state: 'authenticated', sessions: 1, phases };
    for (const result of [
        { ...status, sessionId: 'private' },
        { ...status, phases: { ...phases, sessionId: 'private' } },
    ]) {
        await assert.rejects(callCommand('host_status', undefined, async () => result), /Invalid result for host_status/);
    }
});

test('F12 project picker accepts no renderer input and returns a validated native selection', async () => {
    const selection = { state: 'selected', project: 1, path: 'D:\\work\\demo', model: 'provider/model' };
    for (const result of [selection, { ...selection, path: 'C:/work', model: null },
        { ...selection, path: '\\\\server\\share' }, { ...selection, path: '\\\\?\\C:\\work' },
        { ...selection, path: '\\\\?\\UNC\\server\\share\\work' },
        ...['cancelled', 'managed', 'unavailable', 'busy'].map(state => ({ state }))]) {
        const actual = await pickProject(async (name, args) => {
            assert.equal(name, 'project_pick');
            assert.equal(args, undefined);
            return result;
        });
        assert.deepEqual(actual, result);
    }
    for (const args of [null, {}, { path: selection.path }, { project: 1 }]) {
        await assert.rejects(callCommand('project_pick', args, async () => assert.fail()), /Invalid arguments/);
    }
    for (const result of [
        ...['', ' ', '/work', 'work', 'D:work', '\\work', '\\\\server', '\\\\server\\ ',
            '\\\\.\\pipe\\name', 'D:\\x\0', 'D:\\x?'].map(path => ({ ...selection, path })),
        ...[0, -1, 1.5, 2 ** 32, Number.MAX_SAFE_INTEGER + 1].map(project => ({ ...selection, project })),
        ...['', '  ', undefined, 1].map(model => ({ ...selection, model })),
        { ...selection, sessionId: 'private' }, { state: 'cancelled', path: selection.path }, { state: 'failed' },
    ]) {
        await assert.rejects(callCommand('project_pick', undefined, async () => result), /Invalid result/);
    }
    assert.deepEqual(await pickProject(async () => { throw Error('private'); }), { state: 'unavailable' });
    assert.deepEqual(await pickProject(), { state: 'unavailable' });
});

test('F12 agent prompt admits only the project handle and nonblank text within the UTF-8 limit', async () => {
    const text = '\u4efb'.repeat(4_000);
    const answer = { state: 'answered', text: '\u{1F600}'.repeat(65_536) };
    let calls = 0;
    const invoke = async (name: string, args?: Record<string, unknown>) => {
        calls++;
        assert.equal(name, 'agent_prompt');
        assert.deepEqual(args, { project: 2, text });
        return answer;
    };
    for (const args of [
        null, {}, { project: 2, text, path: 'C:/work' }, { project: 2, text, sessionId: 'private' },
        ...[0, -1, 1.5, '2', 2 ** 32, Number.MAX_SAFE_INTEGER + 1].map(project => ({ project, text })),
        ...[null, 1, '', ' \r\n ', text + 'x'].map(text => ({ project: 2, text })),
    ]) {
        await assert.rejects(callCommand('agent_prompt', args, invoke), /Invalid arguments/);
    }
    assert.deepEqual(await sendPrompt(2, text + 'x', invoke), { state: 'too-long' });
    assert.deepEqual(await sendPrompt(2, '\u0007'.repeat(12_000), invoke), { state: 'too-long' });
    assert.deepEqual(await sendPrompt(2, '   ', invoke), { state: 'failed' });
    assert.equal(calls, 0);
    assert.deepEqual(await sendPrompt(2, text, invoke), answer);
    assert.equal(calls, 1);
    assert.deepEqual(await sendPrompt(2, text), { state: 'unavailable' });
});

test('F12 agent prompt preserves native outcomes and never retries after an uncertain result', async () => {
    for (const state of ['unavailable', 'managed', 'busy', 'stale', 'failed', 'too-long', 'unknown']) {
        assert.deepEqual(await sendPrompt(1, 'go', async () => ({ state })), { state });
    }
    for (const result of [
        null, { state: 'answered' }, { state: 'answered', text: 1 },
        { state: 'answered', text: '' }, { state: 'answered', text: ' \r\n\t ' },
        { state: 'answered', text: 'a'.repeat(262_143) + '\u4efb' },
        { state: 'answered', text: 'ok', sessionId: 'private' }, { state: 'busy', text: 'private' },
        { state: 'cancelled' }, new Error('private'),
    ]) {
        let calls = 0;
        const actual = await sendPrompt(1, 'go', async () => {
            calls++;
            if (result instanceof Error) throw result;
            return result;
        });
        assert.deepEqual(actual, { state: 'unknown' });
        assert.equal(calls, 1);
    }
});

test('F12.2 bridge validates arguments, result shape and the DTO size cap', async () => {
    const identity = { product: 'Embit', version: '0.1.0-1', shell: 'tauri', host: 'not-connected' };
    assert.equal(platformIdentitySchema(identity), true);
    assert.equal(platformIdentitySchema({ ...identity, extra: true }), false);
    assert.equal(platformIdentitySchema({ ...identity, shell: 'electron' }), false);
    let calls = 0;
    const counts = async () => { calls += 1; return identity; };
    await assert.rejects(callCommand('platform_identity', { unexpected: true }, counts), /Invalid arguments/);
    assert.equal(calls, 0);
    const result = await callCommand('platform_identity', undefined, async (name) => {
        assert.equal(name, 'platform_identity');
        return identity;
    });
    assert.deepEqual(result, identity);
    await assert.rejects(callCommand('platform_identity', undefined, async () => ({ product: 1 })), /Invalid result/);
    assert.equal(MAX_COMMAND_ARGUMENT_BYTES, 65_536);
    const oversized = encodeCommandArguments({ blob: 'x'.repeat(MAX_COMMAND_ARGUMENT_BYTES + 1) });
    assert.ok(oversized.byteLength > MAX_COMMAND_ARGUMENT_BYTES);
});
