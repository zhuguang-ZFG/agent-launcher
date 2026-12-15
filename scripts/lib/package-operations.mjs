import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { verifyProductLayout } from './product-package.mjs';

const scenarios = {
    'journal-recovery-and-no-replay': ['prepared', 'authorized', 'dispatching', 'result'],
    'revocation-before-dispatch': ['revoke'],
    'unknown-operation-recovery': ['after-effect'],
    'duplicate-side-effect-denied': ['duplicate'],
};

// Run twice under the candidate Node. Only the counter adapter, policy and fault points are fixtures.
async function operationChild({ binding, operationId, approvalId, point, reopen }) {
    const assert = (await import('node:assert/strict')).default;
    const { appendFileSync } = await import('node:fs');
    const { randomUUID } = await import('node:crypto');
    const { join } = await import('node:path');
    const { pathToFileURL } = await import('node:url');
    const load = path => import(pathToFileURL(join(process.env.RUNTIME_PACKAGES, path)).href);
    const { validateContract } = await load('contracts/src/index.ts');
    const { WorkspaceStore } = await load('workspace-service/src/store.ts');
    const { freezeOperationRequest } = await load('workspace-service/src/operations/digests.ts');
    const { OperationDispatcher } = await load('workspace-service/src/operations/dispatcher.ts');
    const { OperationJournal } = await load('workspace-service/src/operations/journal.ts');
    const database = join(process.cwd(), 'operations.sqlite');
    const scopeId = 'counter', actor = 'fixture-user', name = 'counter.increment', resourceKey = 'fixture:counter';
    const context = { binding, scopeId, actor };
    const current = { definitionDigest: 'a'.repeat(64), configurationDigest: 'b'.repeat(64),
        preconditions: { document: 1 }, resourceKeys: [resourceKey] };
    const request = freezeOperationRequest({ operationId, intent: { ...current, name, parameters: { amount: 1 } },
        authorizationBinding: { kind: 'approval', approvalId } });
    const commits = ['prepared', 'authorized', 'dispatching', 'result'];
    let commit = 0, armed = false;
    const store = reopen ? WorkspaceStore.open(database, binding) : WorkspaceStore.create(database, binding, {
        fault(stage) {
            if (armed && stage === 'after-commit' && commits[commit++] === point) process.exit(91);
        },
    });
    try {
        const options = {
            checkCurrent: () => reopen && point === 'result' ? undefined : current,
            effect(input) {
                appendFileSync('effects', input.operationId + '\n', { flush: true });
                if (!reopen && point === 'after-effect') process.exit(92);
                return { operationId: input.operationId, state: 'succeeded', result: { count: 1 } };
            },
        };
        const dispatcher = new OperationDispatcher(store, options);
        if (!reopen) {
            store.transaction(state => {
                state.policies.push({ scopeId, epoch: 1, grantVersion: 1, principals: [actor], revokedSources: [],
                    revokedCapabilities: [], canRead: true, canDispatch: true, allowedCapabilities: [name],
                    allowedResourceKeys: [resourceKey] });
                state.approvals.push({ approvalId, operationId, intentDigest: request.intentDigest, actor,
                    resourceKeys: [resourceKey], permissionSnapshot: { scopeId, epoch: 1 }, state: 'approved',
                    expiresAtUtc: new Date(Date.now() + 60_000).toISOString() });
            });
            armed = true;
            if (point === 'revoke') {
                const client = new OperationDispatcher(store, { ...options, beforeAdmission() {
                    assert.equal(store.read().operations[0].phase, 'authorized');
                    assert.equal(dispatcher.revoke({ scopeId, revokedCapabilities: [name], revokedSources: [] }), 2);
                } });
                const denied = await client.submit(context, request);
                assert.equal(denied.error.code, 'PermissionDenied');
                assert.equal(store.read().operations[0].dispatchDecision.allow, false);
            } else if (point === 'duplicate') {
                const pending = dispatcher.submit(context, request);
                const other = new OperationDispatcher(store, options);
                assert.deepEqual(await other.submit(context, request), { operationId, state: 'running' });
                assert.equal((await pending).state, 'succeeded');
            } else {
                await dispatcher.submit(context, request);
                assert.fail('missed journal fault point');
            }
            return;
        }

        const before = store.read();
        assert.equal(before.operations.length, 1);
        const prior = before.operations[0];
        assert.deepEqual(prior.request, request);
        assert.equal(prior.phase, commits.includes(point) ? point : point === 'after-effect' ? 'dispatching' : 'result');
        const unknown = prior.phase === 'dispatching';
        const holds = unknown ? [{ resourceKey, operationId }] : [];
        assert.deepEqual(before.holds, holds);
        const journal = new OperationJournal(store);
        journal.recover(new Date().toISOString());
        if (point === 'result') store.transaction(state => {
            state.policies[0].epoch++;
            state.policies[0].grantVersion++;
        });
        const recovered = store.read();
        const record = recovered.operations[0];
        assert.equal(record.phase, unknown ? 'effect-unknown' : prior.phase);
        const receipt = validateContract('OperationReceipt', dispatcher.status(context, operationId));
        assert.deepEqual(receipt, unknown ? { operationId, state: 'interrupted' } : prior.receipt);
        if (point === 'revoke') {
            assert.equal(receipt.state, 'failed');
            assert.equal(receipt.error.code, 'PermissionDenied');
            assert.deepEqual(recovered.policies[0].revokedCapabilities, [name]);
        } else if (prior.phase === 'result') {
            assert.deepEqual(receipt, { operationId, state: 'succeeded', result: { count: 1 } });
        } else if (!unknown) assert.deepEqual(receipt, { operationId, state: 'accepted' });
        assert.equal(recovered.approvals.length, 1);
        const approval = recovered.approvals[0].state;
        assert.equal(approval, point === 'revoke' ? 'revoked' : receipt.state === 'accepted' ? 'approved' : 'consumed');
        assert.deepEqual(await dispatcher.submit(context, request), receipt);
        const changed = { operationId, intent: { ...request.intent, parameters: { amount: 2 } },
            authorizationBinding: request.authorizationBinding };
        await assert.rejects(dispatcher.submit(context, changed), { code: 'OperationConflict' });
        journal.recover(new Date().toISOString());
        assert.deepEqual(store.read(), recovered);
        let competing;
        if (unknown) {
            const denied = await dispatcher.submit(context, { operationId: randomUUID(), intent: request.intent,
                authorizationBinding: { kind: 'scope-grant', scopeId, approvedEpoch: 1, grantVersion: 1 } });
            assert.equal(denied.state, 'failed');
            competing = denied.error.code;
            assert.equal(competing, 'ResourceBusy');
            assert.deepEqual(dispatcher.status(context, operationId), receipt);
        }
        assert.deepEqual(store.read().holds, holds);
        return { operationId, requestDigest: request.requestDigest, priorPhase: prior.phase, phase: record.phase,
            receipt, approval, holds, competing };
    } finally {
        store.close();
    }
}

function runPoint(directory, point) {
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit F05 '));
    const input = { point, operationId: randomUUID(), approvalId: randomUUID(),
        binding: { rootId: randomUUID(), restoreGeneration: randomUUID() } };
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '',
        HOME: cwd, USERPROFILE: cwd, TEMP: cwd, TMP: cwd, LOCALAPPDATA: cwd, APPDATA: cwd,
        RUNTIME_PACKAGES: join(directory, 'runtime/workspace-runtime/packages') };
    function run(reopen, expected) {
        const result = spawnSync(join(directory, 'runtime/node.exe'), ['--input-type=module', '-'], {
            env, cwd, windowsHide: true, timeout: 30_000, encoding: 'utf8',
            input: 'const report = await (' + operationChild.toString() + ')(' + JSON.stringify({ ...input, reopen }) +
                '); if (report) console.log(JSON.stringify(report));',
        });
        if (result.error || result.status !== expected) {
            const code = result.stderr?.match(/ERR_[A-Z_]+/u)?.[0];
            throw new Error('Packaged operation failed at ' + point + (reopen ? ' recovery' : ' submission') +
                ' (' + (result.error?.code ?? code ?? result.status) + ')');
        }
        return result;
    }
    try {
        const path = join(cwd, 'effects');
        writeFileSync(path, '', { flag: 'wx' });
        const submission = run(false, point === 'after-effect' ? 92 : ['revoke', 'duplicate'].includes(point) ? 0 : 91);
        const effects = ['result', 'after-effect', 'duplicate'].includes(point) ? 1 : 0;
        const expected = effects ? input.operationId + '\n' : '';
        assert.equal(readFileSync(path, 'utf8'), expected);
        const report = JSON.parse(run(true, 0).stdout);
        assert.equal(report.operationId, input.operationId);
        assert.equal(readFileSync(path, 'utf8'), expected);
        return { point, submissionExit: submission.status, effects, ...report };
    } finally {
        rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
    }
}

// Component tests can probe an isolated runtime. Product evidence always verifies both package snapshots.
export function probeOperations(directory, scenario) {
    assert.ok(Object.hasOwn(scenarios, scenario));
    return { adapter: 'isolated-file-counter', cases: scenarios[scenario].map(point => runPoint(directory, point)) };
}

export const operationExecutors = Object.fromEntries(Object.keys(scenarios).map(scenario => [scenario,
    ({ directory, digest }, root) => {
        const candidate = verifyProductLayout(directory, digest);
        const report = probeOperations(candidate.directory, scenario);
        verifyProductLayout(candidate.directory, digest);
        return { ...report, packageManifestDigest: digest };
    },
]));
