import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, realpathSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { verifyProductLayout } from './product-package.mjs';

// The candidate's Node loads its own templates, SDK, contracts and context store.
async function checkPrompt(withImage) {
    const assert = (await import('node:assert/strict')).default;
    const { createHash, randomUUID } = await import('node:crypto');
    const { mkdirSync, readdirSync, readFileSync, writeFileSync } = await import('node:fs');
    const { join } = await import('node:path');
    const { pathToFileURL } = await import('node:url');
    const { createServer } = await import('node:http');
    const runtime = join(process.env.PI_PACKAGE_DIR, 'runtime');
    const load = name => import(pathToFileURL(join(runtime, 'workspace-runtime/packages', name)).href);
    const { canonicalize, validateContract } = await load('contracts/src/index.ts');
    const { buildCliPromptProfile } = await load('prompt-system/src/profile.ts');
    const { loadTemplateBundle } = await load('prompt-system/src/templates.ts');
    const { effectiveHashOf } = await load('prompt-system/src/compose/provenance.ts');
    const { createWorkbenchResourceLoader } = await load('agent-runtime/src/resources.ts');
    const { createWorkbenchSession, createModelEgressGate } = await load('agent-runtime/src/main.ts');
    const { loadPiSdk } = await load('agent-runtime/src/sdk.ts');
    const { ContentStore } = await load('workspace-service/src/content/store.ts');
    const { EgressPolicyEngine } = await load('workspace-service/src/policies/egress.ts');
    const sha = bytes => createHash('sha256').update(bytes).digest('hex');
    const hash = object => sha(canonicalize(object));
    const agentDir = process.env.PI_CODING_AGENT_DIR;
    const projectRoot = join(process.cwd(), 'project'), sessionDirectory = join(agentDir, 'sessions');
    mkdirSync(projectRoot);
    mkdirSync(sessionDirectory);
    const bundleDirectory = join(runtime, 'prompts/modes-v2');
    const toolNames = ['firmware_inspect', 'project_inspect', 'project_read'];
    const { systemPrompt, manifest, sessionId } = buildCliPromptProfile({ bundleDirectory, workMode: 'build',
        domainTemplateId: 'chipdeck.domains.mcu', toolNames, projectRoot });
    validateContract('PromptCompositionManifestV3', manifest);
    assert.equal(manifest.schemaVersion, 3);
    assert.equal(effectiveHashOf(manifest), manifest.effectiveHash);
    const templates = loadTemplateBundle(bundleDirectory).templates;
    const ids = ['chipdeck.core', 'chipdeck.roles.build', 'chipdeck.domains.mcu', 'chipdeck.runtime-context'];
    assert.deepEqual(manifest.templateRefs.map(ref => ref.id), ids);
    assert.deepEqual(manifest.sections.map(section => section.id), [...ids, 'tool.cli-readonly']);
    const projection = validateContract('ChipDeckRuntimePromptContextV2',
        JSON.parse(systemPrompt.split('\n').find(line => line.startsWith('{'))));
    assert.equal(projection.session.id, sessionId);
    assert.equal(projection.mode.selection.workMode, 'build');
    assert.equal(projection.toolSchemaDigest, hash({ toolSet: 'cli-readonly-v1', tools: toolNames }));
    const { modeBindingRef, modeRevision } = manifest.runtimeContext;
    assert.deepEqual(projection.mode.bindingRef, modeBindingRef);
    assert.equal(projection.mode.revision, modeRevision);
    const systemPromptSections = manifest.templateRefs.map(ref => {
        const template = templates.find(t => t.id === ref.id);
        assert.equal(ref.digest, sha(template.bytes));
        assert.equal(ref.version, template.version);
        return { id: ref.id, text: template.text.replace('{{runtime_context_json}}', () => canonicalize(projection)) };
    });
    const prefix = systemPromptSections.map(section => section.text.trim()).join('\n\n') + '\n\n';
    assert.ok(systemPrompt.startsWith(prefix));
    systemPromptSections.push({ id: 'tool.cli-readonly', text: systemPrompt.slice(prefix.length) });
    for (const [index, section] of systemPromptSections.entries()) {
        assert.equal(sha(section.text), manifest.sections[index].contentDigest);
    }
    const resourceLoader = createWorkbenchResourceLoader({ systemPromptSections });
    assert.equal(resourceLoader.getSystemPrompt(), systemPrompt);
    assert.deepEqual(resourceLoader.getAppendSystemPrompt(), []);
    const { SessionManager, ModelRuntime } = await loadPiSdk();
    const png = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=';
    let storage = { sessionDirectory };
    if (withImage) {
        // The workbench accepts text prompts and can resume a Pi transcript containing an image.
        const history = SessionManager.create(projectRoot, sessionDirectory);
        history.appendMessage({ role: 'user', timestamp: Date.now(), content: [
            { type: 'text', text: 'Board reference' }, { type: 'image', mimeType: 'image/png', data: png },
        ] });
        history.appendMessage({ role: 'assistant', timestamp: Date.now(), content: [{ type: 'text', text: 'Received' }],
            provider: 'local', model: 'probe', api: 'openai-completions', stopReason: 'stop',
            usage: { input: 1, output: 1, cacheRead: 0, cacheWrite: 0, totalTokens: 2 } });
        storage = { sessionFile: history.getSessionFile() };
    }
    const requests = [], decisions = [];
    const server = createServer(async (req, res) => {
        assert.equal(req.method, 'POST');
        assert.equal(req.url, '/v1/chat/completions');
        let body = '';
        req.setEncoding('utf8');
        for await (const chunk of req) body += chunk;
        requests.push(JSON.parse(body));
        res.writeHead(200, { 'content-type': 'text/event-stream' });
        const send = (delta, finish_reason) => res.write('data: ' + JSON.stringify({
            id: 'probe', object: 'chat.completion.chunk', created: 1, model: 'probe', choices: [{ index: 0, delta, finish_reason }],
        }) + '\n\n');
        send({ role: 'assistant', content: 'verified' }, null);
        send({}, 'stop');
        res.end('data: [DONE]\n\n');
    });
    await new Promise((ready, reject) => server.once('error', reject).listen(0, '127.0.0.1', ready));
    let session;
    try {
        const baseUrl = 'http://127.0.0.1:' + server.address().port + '/v1';
        const modelsPath = join(agentDir, 'models.json');
        writeFileSync(modelsPath, JSON.stringify({ providers: { local: { api: 'openai-completions', baseUrl, apiKey: 'fixture',
            models: [{ id: 'probe', name: 'Probe', input: ['text', 'image'], contextWindow: 32768, maxTokens: 2048 }] } } }));
        const modelRuntime = await ModelRuntime.create({ authPath: join(agentDir, 'auth.json'), modelsPath, refreshOnCreate: false });
        const destination = { providerId: 'local', endpointIdentity: baseUrl };
        const policy = { id: randomUUID(), revision: 1, projectId: randomUUID(), mode: 'allowed-destinations',
            destinations: [{ ...destination, purposes: ['chat'] }], allowedSourceScopes: ['project:test'], permissionEpoch: 1 };
        const egress = createModelEgressGate({ engine: new EgressPolicyEngine(policy, [], [destination]), destination,
            sourceScopes: policy.allowedSourceScopes, persist: decision => decisions.push(decision) });
        session = await createWorkbenchSession({ projectRoot, agentDir, ...storage, sessionId, modelRuntime, resourceLoader,
            egress, model: modelRuntime.getModel('local', 'probe') });
        session.setModeGuard(binding => assert.deepEqual(binding, { bindingRef: modeBindingRef, revision: modeRevision }));
        const operationId = randomUUID(), attemptId = randomUUID(), prompt = '检查工程 ' + randomUUID();
        assert.equal(await session.prompt(prompt, { operationId, attemptId, admissionEpoch: 1, modeBindingRef, modeRevision }), 'verified');
        assert.equal(requests.length, 1);
        const [{ messages, tools }] = requests;
        assert.deepEqual(tools.map(tool => tool.function.name).sort(), toolNames);
        assert.deepEqual(messages.map(message => message.role), withImage ? ['system', 'user', 'assistant', 'user'] : ['system', 'user']);
        assert.deepEqual(messages.at(-1).content, [{ type: 'text', text: prompt }]);
        // Pi appends the physical project path after the exact managed prompt.
        assert.equal(messages[0].content, systemPrompt + '\n\n<cwd>\n' + projectRoot.replaceAll('\\', '/') + '\n</cwd>');
        const files = readdirSync(sessionDirectory).filter(name => name.endsWith('.model-request.json'));
        assert.equal(files.length, 1);
        const read = file => JSON.parse(readFileSync(file, 'utf8'));
        const { link, settlement } = read(join(sessionDirectory, files[0]));
        validateContract('ModelRequestLink', link);
        assert.equal(link.parentPromptOperationId, operationId);
        assert.equal(link.attemptId, attemptId);
        assert.equal(link.sessionId, sessionId);
        assert.equal(settlement.state, 'settled');
        const verified = { model: 'loopback-fixture', operationId, sessionId, effectiveHash: manifest.effectiveHash,
            templates: ids, systemPromptSha256: sha(systemPrompt), sentSystemSha256: sha(messages[0].content) };
        if (!withImage) return verified;
        assert.equal(messages[1].content[1].image_url.url, 'data:image/png;base64,' + png);
        const context = join(sessionDirectory, 'context', sessionId);
        const store = ContentStore.open(context);
        const snapshot = validateContract('ContextSnapshot', read(join(context, 'snapshots', link.contextSnapshotRef.id + '.context.json')));
        const { digest, ...fields } = snapshot;
        assert.equal(hash(fields), digest);
        assert.deepEqual(link.contextSnapshotRef, { id: snapshot.id, digest });
        assert.equal(snapshot.sessionId, sessionId);
        assert.equal(decisions.length, 1);
        assert.equal(decisions[0].decision, 'allowed');
        assert.equal(decisions[0].decisionId, snapshot.egressDecisionId);
        assert.equal(decisions[0].manifestDigest, snapshot.messageManifestDigest);
        assert.equal(snapshot.sourceRefs.length, messages.length + 1, 'CONTEXT_SOURCE_COUNT');
        let index = 0;
        function sealed(bytes) {
            const ref = snapshot.sourceRefs[index++];
            assert.equal(ref.digest, sha(bytes), 'CONTEXT_SOURCE_DIGEST');
            assert.equal(ref.byteLength, bytes.length);
            assert.ok(Buffer.from(store.get(ref)).equals(bytes));
            return ref;
        }
        const entries = messages.map(({ role, content }) => {
            const text = typeof content === 'string' ? content : content[0].text;
            const ref = sealed(Buffer.from(text));
            const entry = { role, text: { digest: ref.digest, byteLength: ref.byteLength } };
            if (Array.isArray(content) && content.length > 1) {
                assert.equal(content.length, 2);
                assert.equal(content[1].image_url.url, 'data:image/png;base64,' + png);
                entry.attachments = [sealed(Buffer.from(png, 'base64'))];
            }
            return entry;
        });
        assert.equal(index, snapshot.sourceRefs.length);
        assert.equal(hash({ schemaVersion: 1, messages: entries }), snapshot.messageManifestDigest);
        assert.equal(entries[1].attachments[0].mimeType, 'image/png');
        const { messageManifestDigest, modelCapabilityDigest, toolSchemaDigest, promptSnapshotDigest } = snapshot;
        const schemas = tools.map(tool => ({ name: tool.function.name, digest: hash(tool.function) }))
            .sort((a, b) => a.name.localeCompare(b.name));
        assert.equal(hash({ schemaVersion: 1, supportsTools: true, schemas }), toolSchemaDigest, 'CONTEXT_TOOL_SCHEMA');
        assert.equal(hash({ schemaVersion: 1, messageManifestDigest, modelCapabilityDigest, toolSchemaDigest }), promptSnapshotDigest);
        return { ...verified, promptSnapshotDigest, messageManifestDigest, toolSchemaDigest,
            contextSnapshotRef: link.contextSnapshotRef, sealedSources: index,
            resumedPngSha256: entries[1].attachments[0].digest };
    } finally {
        session?.dispose();
        server.closeAllConnections();
        server.close();
    }
}

export function probePrompt(directory, withImage) {
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit Prompt '));
    const agent = join(cwd, 'agent');
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '', HOME: cwd, USERPROFILE: cwd,
        TEMP: cwd, TMP: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming'), PI_PACKAGE_DIR: directory,
        PI_CODING_AGENT_DIR: agent, EMBIT_CODING_AGENT_DIR: agent, PI_OFFLINE: '1', PI_SKIP_VERSION_CHECK: '1', NO_PROXY: '127.0.0.1' };
    try {
        for (const path of [agent, env.APPDATA, env.LOCALAPPDATA]) mkdirSync(path);
        const result = spawnSync(join(directory, 'runtime/node.exe'), ['--input-type=module', '-'], {
            env, cwd, windowsHide: true, timeout: 60_000, encoding: 'utf8', maxBuffer: 1024 * 1024,
            input: 'console.log(JSON.stringify(await (' + checkPrompt.toString() + ')(' + Boolean(withImage) + ')));',
        });
        if (result.error || result.status !== 0) {
            const code = result.stderr?.match(/AssertionError \[ERR_ASSERTION\]: (CONTEXT_[A-Z_]+)/u)?.[1];
            throw new Error('Packaged prompt failed (' + (result.error?.code ?? code ?? result.status) + ')');
        }
        return JSON.parse(result.stdout);
    } finally {
        rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
    }
}

function execute({ directory, digest }, withImage) {
    const product = verifyProductLayout(directory, digest);
    const evidence = probePrompt(product.directory, withImage);
    verifyProductLayout(product.directory, digest);
    return { ...evidence, packageManifestDigest: digest };
}

export const promptExecutors = [
    ['pre-publication/runtime/F09/AP02.08/actual-context-snapshot', candidate => execute(candidate, true)],
    ['pre-publication/runtime/F09/AP21.05/effective-prompt', candidate => execute(candidate, false)],
];
