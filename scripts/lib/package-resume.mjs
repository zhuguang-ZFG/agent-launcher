import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, realpathSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { verifyProductLayout } from './product-package.mjs';

// Two separate candidate processes share only the isolated data root. The first
// exits while SQLite and the last model stream are still open.
async function checkResume(previous) {
    const assert = (await import('node:assert/strict')).default;
    const { createHash, randomUUID } = await import('node:crypto');
    const { mkdirSync, readdirSync, readFileSync, writeFileSync } = await import('node:fs');
    const { createServer } = await import('node:http');
    const { join } = await import('node:path');
    const { mock } = await import('node:test');
    const { pathToFileURL } = await import('node:url');
    const packages = join(process.env.PI_PACKAGE_DIR, 'runtime/workspace-runtime/packages');
    const load = file => import(pathToFileURL(join(packages, file)).href);
    const { validateContract } = await load('contracts/src/index.ts');
    const { SessionEventStore } = await load('workspace-service/src/events.ts');
    const { recoverSessions } = await load('workspace-service/src/lifecycle/recovery.ts');
    const { SessionService } = await load('workspace-service/src/sessions.ts');
    const database = join(process.cwd(), 'sessions.sqlite');
    const agentDir = process.env.PI_CODING_AGENT_DIR;
    const sessionDirectory = join(agentDir, 'sessions');
    const digest = value => createHash('sha256').update(value).digest('hex');
    const submit = (sessionId, prompt = 'Read README.md ' + randomUUID()) => {
        const operationId = randomUUID();
        return { sessionId, operationId, prompt, submission: { sessionId, operationId,
            draftId: randomUUID(), draftRevision: 1, submittedContentDigest: digest(prompt) } };
    };
    const modelRequests = () => readdirSync(sessionDirectory, { recursive: true }).sort()
        .filter(name => name.endsWith('.model-request.json')).map(name => JSON.parse(readFileSync(join(sessionDirectory, name), 'utf8')));
    const day = 86_400_000;
    if (previous) {
        const { binding, broken, fresh, active, before, approval, failed, succeeded, requests, clock } = previous;
        const { sessionId, operationId } = active;
        mock.timers.enable({ apis: ['Date'], now: clock - day });
        assert.throws(() => SessionEventStore.open(database, { ...binding, restoreGeneration: randomUUID() }),
            { code: 'StateCorrupt' });
        const store = SessionEventStore.open(database, binding);
        try {
            assert.deepEqual(store.inspect(sessionId), before);
            assert.deepEqual(recoverSessions(store), [{ sessionId, from: 'running', to: 'interrupted' }]);
            const after = store.inspect(sessionId);
            assert.equal(after.inputAccepting, false);
            assert.equal(after.attemptId, before.attemptId);
            assert.ok(after.admissionEpoch > before.admissionEpoch);
            assert.deepEqual(after.pendingApprovals.items, []);
            assert.deepEqual(after.currentOperations.items, [{ operationId, state: 'accepted' }]);
            const events = store.read(sessionId, before.cursor).events;
            assert.deepEqual(events.map(event => event.kind), ['approval', 'state', 'input-invalidated']);
            assert.deepEqual(events[0].payload.approval, { ...approval, state: 'expired' });
            assert.equal(events[1].payload.phase, 'interrupted');
            assert.equal(events[2].payload.admissionEpoch, after.admissionEpoch);
            let dispatches = 0;
            const service = new SessionService(store, {
                start() { dispatches++; assert.fail('RESUME_REDISPATCH'); },
                cancel() { assert.fail('RESUME_CANCEL'); },
            });
            assert.deepEqual(await service.submit(broken), { receipt: failed, resumed: true });
            assert.deepEqual(await service.submit(fresh), { receipt: succeeded, resumed: true });
            assert.deepEqual(await service.submit(active), { receipt: { operationId, state: 'accepted' }, resumed: true });
            await assert.rejects(service.submit(submit(sessionId)), { code: 'ResourceBusy' });
            assert.equal(dispatches, 0);
            mock.timers.setTime(clock + day);
            assert.deepEqual(recoverSessions(store), []);
            assert.deepEqual(store.inspect(sessionId), after);
            assert.deepEqual(modelRequests(), requests);
            return { boundary: 'Pi loopback stream loss and process restart with injected approval and process clock changes',
                osLockSleepTested: false, modelRequests: requests.length, recoveryDispatches: dispatches,
                freshOperationId: fresh.operationId, freshState: succeeded.state, freshSessionId: fresh.sessionId,
                failedSessionId: broken.sessionId,
                failedOperationId: broken.operationId, error: failed.error.code, sessionId, operationId,
                attemptId: after.attemptId, phase: after.phase, approvalState: events[0].payload.approval.state,
                before: { cursor: before.cursor, admissionEpoch: before.admissionEpoch },
                after: { cursor: after.cursor, admissionEpoch: after.admissionEpoch } };
        } finally { store.close(); }
    }

    const { createWorkbenchSession, createModelEgressGate } = await load('agent-runtime/src/main.ts');
    const { createWorkbenchResourceLoader } = await load('agent-runtime/src/resources.ts');
    const { loadPiSdk } = await load('agent-runtime/src/sdk.ts');
    const { WorkbenchSessionHost } = await load('agent-runtime/src/session-host.ts');
    const { EgressPolicyEngine } = await load('workspace-service/src/policies/egress.ts');
    const { ModelRuntime } = await loadPiSdk();
    const projectRoot = join(process.cwd(), 'project');
    mkdirSync(projectRoot);
    mkdirSync(sessionDirectory);
    writeFileSync(join(projectRoot, 'README.md'), randomUUID());
    const sessionId = randomUUID(), broken = submit(randomUUID()), active = submit(sessionId);
    const fresh = submit(broken.sessionId, 'Respond without tools ' + randomUUID());
    const callId = 'interrupted_' + randomUUID(), reply = 'fresh ' + randomUUID();
    const held = Promise.withResolvers(), received = [], decisions = [];
    const server = createServer(async (request, response) => {
        assert.equal(request.method, 'POST');
        assert.equal(request.url, '/v1/chat/completions');
        let body = '';
        request.setEncoding('utf8');
        for await (const chunk of request) body += chunk;
        const payload = JSON.parse(body);
        assert.equal(payload.stream, true);
        received.push(payload.messages.at(-1).content[0].text);
        response.writeHead(200, { 'content-type': 'text/event-stream' });
        const send = (delta, finish_reason = null) => response.write('data: ' + JSON.stringify({
            id: 'probe', object: 'chat.completion.chunk', created: 1, model: 'probe', choices: [{ index: 0, delta, finish_reason }],
        }) + '\n\n');
        if (received.length === 1) {
            send({ role: 'assistant', tool_calls: [{ index: 0, id: callId, type: 'function',
                function: { name: 'project_read', arguments: JSON.stringify({ path: 'README.md' }) } }] });
            send({}, 'tool_calls');
            response.end(); // Missing [DONE] must prevent tool execution and follow-up inference.
        } else if (received.length === 2) {
            assert.deepEqual(received, [broken.prompt, fresh.prompt]);
            assert.ok(!body.includes(callId));
            assert.ok(!payload.messages.some(message => message.role === 'tool' || message.tool_calls?.length));
            send({ role: 'assistant', content: reply });
            send({}, 'stop');
            response.end('data: [DONE]\n\n');
        } else {
            assert.deepEqual(received, [broken.prompt, fresh.prompt, active.prompt]);
            send({ role: 'assistant', content: 'partial' });
            held.resolve();
        }
    });
    await new Promise((ready, reject) => server.once('error', reject).listen(0, '127.0.0.1', ready));
    const baseUrl = 'http://127.0.0.1:' + server.address().port + '/v1';
    const modelsPath = join(agentDir, 'models.json');
    writeFileSync(modelsPath, JSON.stringify({ providers: { local: { api: 'openai-completions', baseUrl, apiKey: 'fixture',
        models: [{ id: 'probe', name: 'Probe', contextWindow: 8192, maxTokens: 1024 }] } } }));
    const modelRuntime = await ModelRuntime.create({ authPath: join(agentDir, 'auth.json'), modelsPath, refreshOnCreate: false });
    const destination = { providerId: 'local', endpointIdentity: baseUrl };
    const policy = { id: randomUUID(), revision: 1, projectId: randomUUID(), mode: 'allowed-destinations',
        destinations: [{ ...destination, purposes: ['chat'] }], allowedSourceScopes: ['project:test'], permissionEpoch: 1 };
    const egress = createModelEgressGate({ engine: new EgressPolicyEngine(policy, [], [destination]), destination,
        sourceScopes: policy.allowedSourceScopes, persist: decision => decisions.push(decision) });
    const resourceLoader = createWorkbenchResourceLoader({ systemPromptSections: [{ id: 'workbench', text: 'Read only.' }] });
    const binding = { rootId: randomUUID(), restoreGeneration: randomUUID() };
    const store = SessionEventStore.create(database, binding);
    async function openHost(id) {
        const session = await createWorkbenchSession({ sessionId: id, projectRoot, agentDir, modelRuntime,
            sessionDirectory: join(sessionDirectory, id), resourceLoader, egress, model: modelRuntime.getModel('local', 'probe') });
        return new WorkbenchSessionHost({ store, session });
    }
    const interrupted = await openHost(broken.sessionId);
    const ready = interrupted.open();
    const { receipt: failed, resumed } = await interrupted.prompt(broken);
    assert.equal(resumed, false);
    assert.equal(failed.operationId, broken.operationId);
    assert.equal(failed.state, 'failed');
    assert.equal(failed.error.code, 'ProviderInterrupted');
    assert.equal(failed.error.retryable, false);
    assert.deepEqual(await interrupted.prompt(broken), { receipt: failed, resumed: true });
    assert.deepEqual(received, [broken.prompt]);
    const result = await interrupted.prompt(fresh);
    assert.equal(received.length, 2, 'RESUME_FRESH_POST');
    const succeeded = result.receipt;
    assert.equal(result.resumed, false);
    assert.equal(succeeded.operationId, fresh.operationId);
    assert.equal(succeeded.state, 'succeeded');
    assert.deepEqual(await interrupted.prompt(broken), { receipt: failed, resumed: true });
    const first = store.read(broken.sessionId, ready.cursor).events;
    assert.equal(first.some(event => event.kind.startsWith('tool-')), false);
    assert.deepEqual(first.filter(event => event.kind === 'text').map(event => event.payload.text), [reply]);
    assert.deepEqual(first.filter(event => event.kind === 'settled').map(event => event.payload.receipt), [failed, succeeded]);
    const host = await openHost(sessionId);
    host.open();
    await Promise.race([held.promise, host.prompt(active).then(() => assert.fail('RESUME_EARLY_SETTLEMENT'))]);
    const { attemptId } = store.inspect(sessionId);
    const clock = Date.now();
    const approval = { approvalId: randomUUID(), operationId: active.operationId, intentDigest: digest(active.prompt),
        expiresAtUtc: new Date(clock + 60_000).toISOString(), state: 'pending' };
    store.append(sessionId, [{ kind: 'approval', attemptId, operationId: active.operationId, payload: { approval } }]);
    const before = store.inspect(sessionId);
    assert.equal(before.phase, 'running');
    assert.deepEqual(before.pendingApprovals.items, [approval]);
    mock.timers.enable({ apis: ['Date'], now: clock + day });
    assert.deepEqual(await host.prompt(active), { receipt: { operationId: active.operationId, state: 'accepted' }, resumed: true });
    assert.deepEqual(store.inspect(sessionId), before);
    assert.deepEqual(received, [broken.prompt, fresh.prompt, active.prompt]);
    assert.deepEqual(decisions.map(entry => entry.decision), ['allowed', 'allowed', 'allowed']);
    const requests = modelRequests();
    assert.equal(requests.length, 3);
    for (const { link } of requests) {
        validateContract('ModelRequestLink', link);
        assert.equal(link.sessionId, link.parentPromptOperationId === active.operationId ? sessionId : broken.sessionId);
        assert.equal(link.requestOrdinal, 1);
    }
    const pending = requests.find(item => item.link.parentPromptOperationId === active.operationId);
    assert.equal(pending.link.attemptId, attemptId);
    assert.equal(pending.link.admissionEpoch, before.admissionEpoch);
    assert.equal(pending.settlement, null);
    assert.equal(requests.find(item => item.link.parentPromptOperationId === broken.operationId).settlement.state, 'failed');
    assert.equal(requests.find(item => item.link.parentPromptOperationId === fresh.operationId).settlement.state, 'settled');
    return { binding, broken, fresh, active, before, approval, failed, succeeded, requests, clock };
}

export function probeResume(directory) {
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit Resume '));
    const agent = join(cwd, 'agent');
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '', HOME: cwd, USERPROFILE: cwd,
        TEMP: cwd, TMP: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming'), PI_PACKAGE_DIR: directory,
        PI_CODING_AGENT_DIR: agent, EMBIT_CODING_AGENT_DIR: agent, PI_OFFLINE: '1', PI_SKIP_VERSION_CHECK: '1', NO_PROXY: '127.0.0.1' };
    function run(previous) {
        const result = spawnSync(join(directory, 'runtime/node.exe'), ['--input-type=module', '-'], {
            env, cwd, windowsHide: true, timeout: 60_000, encoding: 'utf8', maxBuffer: 1024 * 1024,
            input: "import { writeFileSync } from 'node:fs';\nwriteFileSync(1, JSON.stringify(await (" +
                checkResume.toString() + ')(' + JSON.stringify(previous) + ')));\nprocess.exit(0);',
        });
        if (result.error || result.status !== 0) {
            const line = result.stderr?.match(/\[eval1\]:(\d+)/u)?.[1];
            const code = result.stderr?.match(/AssertionError \[ERR_ASSERTION\]: (RESUME_[A-Z_]+)/u)?.[1];
            throw new Error('Packaged resume failed (' + (result.error?.code ?? code ?? result.status) + ') at ' +
                (previous ? 'reopen' : 'stream') + ' line ' + line);
        }
        return JSON.parse(result.stdout);
    }
    try {
        for (const path of [agent, env.APPDATA, env.LOCALAPPDATA]) mkdirSync(path);
        return run(run(null));
    } finally {
        rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
    }
}

function execute({ directory, digest }) {
    const candidate = verifyProductLayout(directory, digest);
    const evidence = probeResume(candidate.directory);
    verifyProductLayout(candidate.directory, digest);
    return { ...evidence, packageManifestDigest: digest };
}

export const resumeExecutors = [
    ['pre-publication/sessions/F07/AP13.04/local-resume', execute],
];
