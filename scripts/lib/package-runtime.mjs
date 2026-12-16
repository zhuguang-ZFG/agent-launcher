import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, realpathSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { verifyProductLayout } from './product-package.mjs';

// Sent over stdin to the candidate's Node. Only the loopback model is scripted.
async function runSession(cancel) {
    const { createServer } = await import('node:http');
    const { randomUUID, createHash } = await import('node:crypto');
    const { readFileSync, readdirSync, mkdirSync, writeFileSync } = await import('node:fs');
    const { join } = await import('node:path');
    const { pathToFileURL } = await import('node:url');
    const assert = (await import('node:assert/strict')).default;
    const packages = join(process.env.PI_PACKAGE_DIR, 'runtime/workspace-runtime/packages');
    const load = file => import(pathToFileURL(join(packages, file)).href);
    const { createWorkbenchSession, createModelEgressGate } = await load('agent-runtime/src/main.ts');
    const { createWorkbenchResourceLoader } = await load('agent-runtime/src/resources.ts');
    const { loadPiSdk } = await load('agent-runtime/src/sdk.ts');
    const { EgressPolicyEngine } = await load('workspace-service/src/policies/egress.ts');
    const { deriveModelChildOperationId } = await load('workspace-service/src/runtime-events.ts');
    const { validateContract } = await load('contracts/src/index.ts');
    const { ModelRuntime } = await loadPiSdk();
    const agentDir = process.env.PI_CODING_AGENT_DIR;
    const projectRoot = join(process.cwd(), 'project');
    const sessionDirectory = join(agentDir, 'sessions');
    const marker = randomUUID(), callId = 'read_' + randomUUID();
    const operationId = randomUUID(), attemptId = randomUUID();
    mkdirSync(projectRoot);
    writeFileSync(join(projectRoot, 'README.md'), marker, { flag: 'wx' });
    const requests = [], events = [], decisions = [];
    const second = Promise.withResolvers(), disconnected = Promise.withResolvers();
    const server = createServer(async (request, response) => {
        assert.equal(request.method, 'POST');
        assert.equal(request.url, '/v1/chat/completions');
        let raw = '';
        request.setEncoding('utf8');
        for await (const part of request) raw += part;
        const body = JSON.parse(raw);
        assert.equal(body.model, 'probe');
        assert.equal(body.stream, true);
        requests.push(body);
        assert.ok(requests.length <= 2);
        if (requests.length === 2 && cancel) {
            response.once('close', () => disconnected.resolve());
            second.resolve();
            return;
        }
        response.writeHead(200, { 'content-type': 'text/event-stream' });
        const send = (delta, finish_reason = null) => response.write('data: ' + JSON.stringify({
            id: 'probe', object: 'chat.completion.chunk', created: 1, model: 'probe', choices: [{ index: 0, delta, finish_reason }],
        }) + '\n\n');
        if (requests.length === 1) {
            send({ role: 'assistant', tool_calls: [{ index: 0, id: callId, type: 'function',
                function: { name: 'project_read', arguments: JSON.stringify({ path: 'README.md' }) } }] });
            send({}, 'tool_calls');
        } else {
            send({ role: 'assistant', content: 'read ' });
            send({ content: marker });
            send({}, 'stop');
        }
        response.end('data: [DONE]\n\n');
    });
    await new Promise((ready, reject) => server.once('error', reject).listen(0, '127.0.0.1', ready));
    let session;
    try {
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
        session = await createWorkbenchSession({ projectRoot, agentDir, sessionDirectory, modelRuntime, resourceLoader, egress,
            model: modelRuntime.getModel('local', 'probe') });
        session.subscribe(event => events.push(event));
        const prompt = session.prompt('Read README.md using project_read.', { operationId, attemptId, admissionEpoch: 1 });
        if (cancel) {
            await Promise.race([second.promise, prompt.then(() => assert.fail('premature completion'))]);
            await session.cancel();
            await prompt.catch(() => undefined); // The settled receipt determines the outcome.
            await disconnected.promise;
        } else {
            assert.equal(await prompt, 'read ' + marker);
            assert.equal(session.getLastAssistantText(), 'read ' + marker);
            assert.ok(events.some(e => e.kind === 'text' && e.payload.text === 'read ' + marker &&
                e.operationId === deriveModelChildOperationId(operationId, 2)));
        }
        assert.equal(requests.length, 2);
        assert.ok(!JSON.stringify(requests[0]).includes(marker));
        assert.ok(requests[0].tools.some(tool => tool.function.name === 'project_read'));
        const results = requests[1].messages.filter(message => message.role === 'tool');
        assert.equal(results.length, 1);
        assert.equal(results[0].tool_call_id, callId);
        assert.ok(JSON.stringify(results[0].content).includes(marker));
        assert.equal(readFileSync(join(projectRoot, 'README.md'), 'utf8'), marker);
        const read = path => JSON.parse(readFileSync(path, 'utf8'));
        const snapshot = id => validateContract('ContextSnapshot', read(join(sessionDirectory, 'context', session.sessionId,
            'snapshots', id + '.context.json')));
        const records = readdirSync(sessionDirectory).filter(file => file.endsWith('.model-request.json'))
            .map(file => read(join(sessionDirectory, file))).sort((a, b) => a.link.requestOrdinal - b.link.requestOrdinal);
        assert.equal(records.length, 2);
        assert.equal(decisions.length, 2);
        const modelRequests = records.map(({ link, settlement }, index) => {
            validateContract('ModelRequestLink', link);
            const context = snapshot(link.contextSnapshotRef.id);
            assert.equal(context.id, link.contextSnapshotRef.id);
            assert.equal(context.digest, link.contextSnapshotRef.digest);
            assert.equal(context.sessionId, session.sessionId);
            assert.equal(context.egressDecisionId, decisions[index].decisionId);
            assert.equal(context.messageManifestDigest, decisions[index].manifestDigest);
            assert.equal(decisions[index].decision, 'allowed');
            return { ...link, state: settlement.state, parentContextId: context.parentContextId };
        });
        const toolContext = snapshot(modelRequests[1].parentContextId);
        assert.equal(toolContext.sessionId, session.sessionId);
        const single = kind => {
            const found = events.filter(event => event.kind === kind);
            assert.equal(found.length, 1);
            return found[0];
        };
        const start = single('tool-start'), result = single('tool-result'), settled = single('settled');
        assert.equal(start.payload.toolCallId, callId);
        assert.equal(result.payload.toolCallId, callId);
        assert.equal(result.operationId, start.operationId);
        assert.deepEqual(result.payload.source, start.payload.source);
        // Events derive their child IDs from the parent and ordinal. Ledger records have independent IDs.
        assert.equal(start.payload.source.sourceModelOperationId, deriveModelChildOperationId(operationId, 1));
        assert.equal(result.payload.receipt.state, 'succeeded');
        assert.equal(settled.operationId, operationId);
        assert.equal(settled.payload.receipt.operationId, operationId);
        return { operationId, attemptId, sessionId: session.sessionId, state: settled.payload.receipt.state,
            toolOperationId: start.operationId, source: start.payload.source, toolContextId: toolContext.id,
            toolParentContextId: toolContext.parentContextId, modelRequests, requests: requests.length,
            contentSha256: createHash('sha256').update(marker).digest('hex') };
    } finally {
        session?.dispose();
        server.closeAllConnections();
        server.close();
    }
}

export function verifyRuntimeTrace(trace, cancel) {
    const { modelRequests, operationId, sessionId, attemptId, source, toolOperationId } = trace;
    assert.equal(trace.requests, 2);
    assert.equal(trace.state, cancel ? 'cancelled' : 'succeeded');
    assert.deepEqual(modelRequests.map(item => item.state), ['settled', cancel ? 'cancelled' : 'settled']);
    assert.deepEqual(modelRequests.map(item => item.requestOrdinal), [1, 2]);
    const [first, second] = modelRequests;
    assert.equal(new Set([operationId, toolOperationId, first.operationId, second.operationId]).size, 4);
    for (const item of modelRequests) {
        assert.equal(item.parentPromptOperationId, operationId);
        assert.equal(item.attemptId, attemptId);
        assert.equal(item.sessionId, sessionId);
        assert.equal(item.admissionEpoch, 1);
    }
    assert.equal(second.previousModelOperationId, first.operationId);
    assert.notEqual(first.requestDigest, second.requestDigest);
    assert.notEqual(first.contextSnapshotRef.digest, second.contextSnapshotRef.digest);
    assert.equal(source.kind, 'model');
    assert.notEqual(source.sourceModelOperationId, toolOperationId);
    assert.equal(source.parentPromptOperationId, operationId);
    assert.equal(trace.toolParentContextId, first.contextSnapshotRef.id);
    assert.equal(second.parentContextId, trace.toolContextId);
}

// Component checks may exercise an unsealed build. Only executeRuntime binds evidence to a product.
export function probeRuntime(directory, cancel) {
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit SDK '));
    const agent = join(cwd, 'agent');
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '',
        HOME: cwd, USERPROFILE: cwd, TEMP: cwd, TMP: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming'),
        PI_PACKAGE_DIR: directory, PI_CODING_AGENT_DIR: agent, EMBIT_CODING_AGENT_DIR: agent,
        PI_OFFLINE: '1', PI_SKIP_VERSION_CHECK: '1', NO_PROXY: '127.0.0.1' };
    try {
        for (const path of [agent, env.APPDATA, env.LOCALAPPDATA]) mkdirSync(path);
        const result = spawnSync(join(directory, 'runtime/node.exe'), ['--input-type=module', '-'], {
            env, cwd, windowsHide: true, timeout: 75_000, encoding: 'utf8', maxBuffer: 1024 * 1024,
            input: 'console.log(JSON.stringify(await (' + runSession.toString() + ')(' + cancel + ')));',
        });
        if (result.error || result.status !== 0) {
            const code = result.stderr?.match(/Error \[(ERR_[A-Z_]+)\]/u)?.[1];
            throw new Error('Packaged SDK failed (' + (result.error?.code ?? code ?? result.status) + ')');
        }
        const trace = JSON.parse(result.stdout);
        verifyRuntimeTrace(trace, cancel);
        return { model: 'loopback-fixture', tool: 'project_read', ...trace };
    } finally {
        rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
    }
}

function executeRuntime({ directory, digest }, cancel) {
    const candidate = verifyProductLayout(directory, digest);
    const evidence = probeRuntime(candidate.directory, cancel);
    verifyProductLayout(candidate.directory, digest);
    return { ...evidence, packageManifestDigest: digest };
}

export function executeRuntimeTurn(candidate, root) {
    return executeRuntime(candidate, false);
}

export function executeRuntimeCancel(candidate, root) {
    return executeRuntime(candidate, true);
}
