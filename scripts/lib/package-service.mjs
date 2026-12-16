import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, realpathSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { verifyProductLayout } from './product-package.mjs';

// These drivers run under the packaged Node. The direct model adapter ships as
// compiled JS while the durable budget service ships in workspace-runtime.
async function egress({ load, assert, uuid, hash }) {
    const { createServer } = await import('node:http');
    const { EgressPolicyEngine, nodeHttpTransport, EgressDispatch } = await load('packages/workspace-service/src/policies/egress.js');
    const { ModelEgressAdapter } = await load('packages/model-router/src/egress-adapter.js');
    const { MemoryCredentialStore } = await load('packages/model-router/src/credentials.js');
    const received = [], decisions = [];
    const receiver = createServer(async (req, res) => {
        const chunks = [];
        for await (const chunk of req) chunks.push(chunk);
        received.push({ method: req.method, digest: hash(Buffer.concat(chunks)) });
        res.end('ok');
    });
    await new Promise((ready, reject) => receiver.once('error', reject).listen(0, '127.0.0.1', ready));
    try {
        const purposes = ['chat', 'embedding', 'ocr', 'rerank', 'evaluation'];
        const endpointIdentity = 'http://127.0.0.1:' + receiver.address().port;
        const destination = { providerId: 'loopback', endpointIdentity };
        const policy = { id: uuid(), projectId: uuid(), revision: 1, permissionEpoch: 1, mode: 'local-only',
            allowedSourceScopes: ['project:test'], destinations: [] };
        const engine = new EgressPolicyEngine(policy);
        const credentials = new MemoryCredentialStore();
        const { ref } = credentials.create({ provider: destination.providerId, principalIdentity: 'probe', scope: purposes, secret: uuid() });
        const transport = nodeHttpTransport(() => new URL(endpointIdentity));
        let opened = 0;
        const adapter = new ModelEgressAdapter(credentials, engine, () => { opened++; return transport; });
        function request(purpose, target = destination) {
            const bytes = Buffer.from(JSON.stringify({ purpose, marker: uuid() }));
            const digest = hash(bytes);
            return [{ purpose, credential: ref, destination: target, manifestDigest: digest, sourceScopes: ['project:test'] }, { bytes, digest }];
        }
        async function allow(purpose) {
            const [input, payload] = request(purpose);
            const { status, decision } = await adapter.send(input, payload);
            assert.equal(status, 200);
            assert.deepEqual(decision.destination, destination);
            assert.equal(decision.decision, 'allowed');
            assert.equal(decision.purpose, purpose);
            assert.equal(decision.manifestDigest, payload.digest);
            assert.deepEqual(received[decisions.length], { method: 'POST', digest: payload.digest });
            decisions.push(decision);
        }
        const reject = (...args) => assert.rejects(adapter.send(...args), { code: 'EgressDenied' });
        await reject(...request('chat'));
        engine.invalidate(policy, { verifiedLocalEndpoints: [endpointIdentity] });
        await allow('chat');
        const bound = { ...policy, revision: 2, mode: 'allowed-destinations', destinations: [{ ...destination, purposes }] };
        engine.invalidate(bound);
        await reject(...request('chat', { ...destination, endpointIdentity: endpointIdentity + '/other' }));
        await reject(...request('chat', { ...destination, providerId: 'other' }));
        for (const purpose of purposes) await allow(purpose);
        const [input, payload] = request('chat');
        const queued = engine.evaluate(input);
        engine.invalidate({ ...bound, revision: 3, permissionEpoch: 2, allowedSourceScopes: [] });
        await assert.rejects(new EgressDispatch(engine, transport).send(queued, payload), { code: 'PermissionDenied' });
        engine.invalidate({ ...bound, revision: 4, permissionEpoch: 3,
            destinations: [{ ...destination, purposes: ['model-auth', 'model-catalog'] }] });
        await reject(...request('chat'));
        assert.equal(received.length, 6);
        assert.equal(opened, 6);
        return { boundary: 'loopback HTTP, in-memory fixture credential', decisions, received };
    } finally {
        receiver.closeAllConnections();
        receiver.close();
    }
}

async function budget({ load, assert, uuid, hash }) {
    const { BudgetLedger } = await load('workspace-runtime/packages/workspace-service/src/budgets/ledger.ts');
    const options = { directory: process.cwd(), limitTokens: 500, pricingVersion: 'test-v1' };
    const modelBindingRef = { id: uuid(), version: '1', digest: hash('model') };
    const request = () => ({ schemaVersion: 1, operationId: uuid(), parentPromptOperationId: uuid(), sessionId: uuid(),
        attemptId: uuid(), requestOrdinal: 1, contextSnapshotRef: { id: uuid(), digest: hash(uuid()) }, modelBindingRef,
        requestDigest: hash(uuid()), admissionEpoch: 1, inputEstimate: 100, reservedOutput: 200, safetyMargin: 10 });
    let ledger = new BudgetLedger(options);
    try {
        const sessions = [request(), request()];
        const race = await Promise.allSettled(sessions.map(async item => { await Promise.resolve(); return ledger.reserve(item); }));
        const winner = race.findIndex(item => item.status === 'fulfilled');
        assert.notEqual(winner, -1);
        assert.equal(race[1 - winner].reason.code, 'ResourceBusy');
        const first = sessions[winner];
        assert.equal(ledger.receipt(sessions[1 - winner].operationId), undefined);
        assert.deepEqual(ledger.reserve(first), race[winner].value);
        assert.throws(() => ledger.reserve({ ...first, requestDigest: hash('changed') }), { code: 'OperationConflict' });
        const unknown = ledger.settle(first.operationId, { outcome: 'unknown' });
        assert.equal(unknown.state, 'usage-unknown');
        assert.equal(unknown.cost, 310);
        ledger.close();
        ledger = new BudgetLedger(options);
        assert.deepEqual(ledger.receipt(first.operationId), unknown);
        assert.equal(ledger.remainingTokens(), 190);
        assert.throws(() => ledger.reserve(sessions[1 - winner]), { code: 'ResourceBusy' });
        const second = ledger.reserve({ ...first, operationId: uuid(), requestOrdinal: 2, previousModelOperationId: first.operationId,
            requestDigest: hash(uuid()), contextSnapshotRef: { id: uuid(), digest: hash(uuid()) }, reservedOutput: 50 });
        assert.equal(ledger.remainingTokens(), 30);
        const usage = { outcome: 'exact', inputTokens: 80, outputTokens: 40, billingUnit: 'token' };
        const late = ledger.settle(first.operationId, usage);
        assert.equal(late.cost, 120);
        assert.deepEqual(ledger.settle(first.operationId, usage), late);
        assert.deepEqual(ledger.receipt(second.operationId), second);
        const summary = ledger.byParent(first.parentPromptOperationId);
        assert.deepEqual(summary.children, [late, second]);
        assert.equal(summary.totalCost, 280);
        assert.equal(ledger.remainingTokens(), 220);
        return { boundary: 'two sessions, shared durable ledger, synthetic usage', unknown, summary,
            competing: race[1 - winner].reason.code, remainingTokens: ledger.remainingTokens() };
    } finally { ledger.close(); }
}

async function routing({ load, assert, uuid, hash }) {
    const { publishRoleModelPolicy, decideRouting, createRoutingDecisionJournal, planUpgrade, rollbackRoleModelPolicy } =
        await load('packages/model-router/src/policy/routing.js');
    const ref = () => ({ id: uuid(), version: '1', digest: hash(uuid()) });
    const main = ref(), worker = ref(), reviewer = ref(), budgetScopeRef = ref(), permissionScopeRef = ref();
    const policy = publishRoleModelPolicy({ id: uuid(), revision: 1, scope: { rootId: uuid(), projectId: uuid() },
        bindings: { main: { configurationRef: main, requiredCapabilities: [] },
            worker: { configurationRef: worker, requiredCapabilities: ['tools'] },
            reviewer: { configurationRef: reviewer, requiredCapabilities: ['tools'] } },
        routingRules: [{ id: uuid(), revision: 1, order: 1, workflow: 'single', trigger: 'required-capability',
            evidenceRequirementRef: ref(), roleRefs: [main, worker], maxAdditionalCalls: 2, budgetScopeRef }],
        upgrades: [{ fromRole: 'worker', toConfigurationRef: reviewer, trigger: 'evidence-failed',
            maxAdditionalCalls: 2, budgetScopeRef, permissionScopeRef }] });
    const decision = decideRouting(policy, { id: uuid(), operationId: uuid(), evidence: { trigger: 'required-capability',
        workflow: 'single', requiredCapabilities: ['tools'], evidenceRef: ref() } });
    assert.equal(decision.outcome, 'selected');
    assert.deepEqual(decision.candidateSelectionRefs, [worker]);
    assert.deepEqual(decision.skippedCandidateRefs, [main]);
    const journal = createRoutingDecisionJournal();
    journal.commit(decision);
    assert.throws(() => journal.commit(decision), { code: 'OperationConflict' });
    const request = { fromRole: 'worker', trigger: 'evidence-failed', attemptOutcome: 'failed', failureEvidenceRef: ref(),
        requestedCalls: 2, parentBudget: { tokensRemaining: 100, callsRemaining: 3 }, newOperationId: uuid() };
    for (const [change, code] of [
        [{ attemptOutcome: 'unknown' }, 'ResultUnknown'], [{ attemptOutcome: 'cancelled' }, 'OperationConflict'],
        [{ requestedCalls: 3 }, 'BudgetExhausted'], [{ parentBudget: { tokensRemaining: 1, callsRemaining: 1 } }, 'BudgetExhausted'],
        [{ parentBudget: { tokensRemaining: 0, callsRemaining: 3 } }, 'BudgetExhausted'],
    ]) assert.throws(() => planUpgrade(policy, { ...request, ...change }), { code });
    const plan = planUpgrade(policy, request);
    assert.deepEqual(plan, { operationId: request.newOperationId, failureEvidenceRef: request.failureEvidenceRef,
        toConfigurationRef: reviewer, trigger: 'evidence-failed', calls: 2, budgetScopeRef, permissionScopeRef });
    const rolled = rollbackRoleModelPolicy(policy, { revision: 2, revokeRoles: ['worker'] });
    assert.throws(() => planUpgrade(rolled, request), { code: 'CapabilityUnsupported' });
    assert.throws(() => journal.replay(decision.operationId, rolled.digest), { code: 'OperationConflict' });
    assert.deepEqual(journal.replay(decision.operationId, policy.digest), decision);
    return { boundary: 'model policy and in-memory decision journal, no provider calls', decision, plan, rolledDigest: rolled.digest };
}

const drivers = {
    'S02/AP09.06/local-only-and-destination-bound-dispatch': egress,
    'S04/AP09.05/concurrent-budget-reservations-and-unknown-usage': budget,
    'S04/AP09.09/model-policy-bounded-upgrade-and-no-replay': routing,
};

export function probeService(directory, key) {
    assert.ok(Object.hasOwn(drivers, key));
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit service '));
    try {
        const input = [
            "import assert from 'node:assert/strict'; import { randomUUID as uuid, createHash } from 'node:crypto';",
            "import { pathToFileURL } from 'node:url'; import { join } from 'node:path';",
            "const hash = bytes => createHash('sha256').update(bytes).digest('hex');",
            'const load = file => import(pathToFileURL(join(process.env.RUNTIME, file)).href);',
            'const report = await (' + drivers[key].toString() + ')({ load, assert, uuid, hash });',
            'console.log(JSON.stringify(report));',
        ].join('\n');
        const result = spawnSync(join(directory, 'runtime/node.exe'), ['--input-type=module', '-'], {
            cwd, input, env: { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '', HOME: cwd,
                USERPROFILE: cwd, TEMP: cwd, TMP: cwd, LOCALAPPDATA: cwd, APPDATA: cwd, RUNTIME: join(directory, 'runtime') },
            windowsHide: true, timeout: 30_000, encoding: 'utf8',
        });
        if (result.error || result.status !== 0) {
            const reason = result.error?.code ?? result.stderr?.match(/ERR_[A-Z_]+/u)?.[0] ?? result.status;
            throw new Error('Packaged service ' + key + ' failed (' + reason + ')');
        }
        return JSON.parse(result.stdout);
    } finally { rmSync(cwd, { recursive: true, force: true, maxRetries: 3 }); }
}

export const serviceExecutors = Object.keys(drivers).map(key => ['pre-publication/services-' + key.split('/')[0] + '/' + key,
    ({ directory, digest }, root) => {
        const candidate = verifyProductLayout(directory, digest);
        const evidence = probeService(candidate.directory, key);
        verifyProductLayout(candidate.directory, digest);
        return { packageManifestDigest: digest, ...evidence };
    },
]);
