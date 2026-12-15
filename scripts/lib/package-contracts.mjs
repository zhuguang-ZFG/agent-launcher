import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { verifyProductPackage } from './product-package.mjs';

const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
const inputs = {
    'envelope-and-settlement': ['fixtures/envelopes', 'fixtures/session', 'scenarios/session'],
    'event-reset': ['scenarios/session'],
    'operation-identity': ['fixtures/session', 'scenarios/input-admission'],
    'cursor-order': ['fixtures/session', 'scenarios/session'],
    'authority-identity': [],
    'context-admission': ['scenarios/input-admission'],
    'terminal-identity': ['fixtures/terminal', 'scenarios/terminal', 'scenarios/terminal-settlement'],
    'protocol-rejection': ['fixtures/envelopes', 'fixtures/compatibility', 'scenarios/compatibility'],
    'firmware-inspect-schema-negotiation': ['scenarios/compatibility'],
};

// Run on stdin under the candidate's Node. Only fixture data comes from the checkout.
function exercise(c, assert, scenario, vectors) {
    const checks = [];
    const id = n => '00000000-0000-0000-0000-' + String(n).padStart(12, '0');
    const digest = 'a'.repeat(64);
    const reject = (run, code = 'InvalidContract') => assert.throws(run, { code });
    function vector(file, name) {
        const matches = vectors[file].filter(row => row.id === name);
        assert.equal(matches.length, 1, name);
        checks.push(name);
        return matches[0];
    }
    function wire(name, value, ...invalid) {
        const decode = input => c.decodeContract(name, JSON.stringify(input));
        assert.equal(c.canonicalize(decode(value)), c.canonicalize(value));
        for (const bad of invalid) reject(() => decode(bad));
        checks.push(name);
    }
    function fixtures(file, ...names) {
        for (const name of names) {
            const row = vector('fixtures/' + file, name);
            const bytes = row.rawBase64 ? Buffer.from(row.rawBase64, 'base64') : row.raw ?? JSON.stringify(row.input);
            const decode = () => c.decodeContract(row.contract, bytes);
            if (row.valid) assert.equal(c.canonicalize(decode()), c.canonicalize(row.input));
            else reject(decode, row.error);
        }
    }
    function session(name) {
        const { snapshot, steps } = vector('scenarios/session', name);
        const receiver = new c.SessionReceiver(snapshot);
        assert.ok(steps.length);
        for (const step of steps) {
            const receive = () => receiver.receive(JSON.stringify(step.event));
            if (step.error) {
                reject(receive, step.error);
                assert.equal(receiver.connectionState, 'resyncing');
                assert.equal(receiver.inputAccepting, false);
                reject(receive, 'ResyncRequired');
            } else assert.equal(receive(), step.result);
            assert.equal(receiver.snapshot.phase, step.phase);
            assert.equal(receiver.snapshot.attemptId, step.attemptId);
            if (step.revision !== undefined) assert.equal(receiver.snapshot.revision, step.revision);
            assert.equal(receiver.snapshot.cursor.sequence, step.sequence);
            assert.equal(receiver.receivedCursor.sequence, step.received);
        }
        return { receiver, steps };
    }
    function admission(...names) {
        for (const name of names) {
            const row = vector('scenarios/input-admission', name);
            const admit = () => c.checkP1Prompt(row.state, row.request, row.previous);
            if (row.error) reject(admit, row.error);
            else assert.equal(admit(), row.result);
        }
    }
    switch (scenario) {
        case 'envelope-and-settlement': {
            fixtures('envelopes', 'command-v1', 'duplicate-escaped-key', 'invalid-utf8', 'nonfinite', 'lone-surrogate');
            fixtures('session', 'accepted-cannot-be-succeeded', 'settled-pending-is-invalid', 'settled-v1');
            const row = vector('scenarios/session', 'duplicate-event-id-does-not-apply-twice');
            const receiver = new c.SessionReceiver(row.snapshot);
            const { event } = row.steps[0];
            const accepted = { ...event, kind: 'accepted', payload: { receipt: { operationId: event.operationId, state: 'accepted' } } };
            assert.equal(receiver.receive(JSON.stringify(accepted)), 'applied');
            assert.equal(receiver.snapshot.phase, 'running');
            assert.equal(receiver.snapshot.terminalReceipts.items.length, 0);
            assert.equal(receiver.snapshot.currentOperations.items[0].operationId, event.operationId);
            const settled = JSON.stringify({ ...event, sequence: event.sequence + 1, eventId: id(88) });
            assert.equal(receiver.receive(settled), 'applied');
            assert.equal(receiver.receive(settled), 'ignored');
            assert.equal(receiver.snapshot.currentOperations.items.length, 0);
            assert.equal(receiver.snapshot.terminalReceipts.items.length, 1);
            assert.equal(receiver.snapshot.terminalReceipts.items[0].state, 'succeeded');
            assert.equal(receiver.snapshot.terminalReceipts.items[0].operationId, event.operationId);
            checks.push('accepted-then-settled-once');
            break;
        }
        case 'event-reset': {
            const { receiver, steps } = session('epoch-reset-requires-resync');
            const snapshot = receiver.snapshot;
            const { event } = steps[0];
            receiver.install({ ...snapshot, cursor: { ...snapshot.cursor, streamEpoch: event.streamEpoch } });
            assert.equal(receiver.stale, false);
            assert.equal(receiver.receive(JSON.stringify(event)), 'applied');
            assert.equal(receiver.snapshot.terminalReceipts.items[0].state, 'succeeded');
            session('unknown-event-does-not-advance');
            session('old-attempt-cannot-block-current-stream');
            break;
        }
        case 'operation-identity': {
            fixtures('session', 'prompt-submission-associated', 'operation-id-mismatch', 'wrong-accepted-submission',
                'duplicate-current-operation', 'operation-event-attempt-required', 'first-model-request', 'model-operation-must-differ-from-parent');
            admission('first-window-prompt-admits', 'original-operation-lookup-precedes-epoch', 'old-id-with-different-digest-fails');
            const draft = { sessionId: id(1), draftId: id(2), draftRevision: 3, submittedContentDigest: digest, operationId: id(4) };
            assert.equal(c.matchesSubmission(draft, { ...draft }), true);
            for (const change of [{ draftRevision: 4 }, { operationId: id(5) }, { sessionId: id(6) }, { submittedContentDigest: 'f'.repeat(64) }]) {
                assert.equal(c.matchesSubmission({ ...draft, ...change }, draft), false);
            }
            checks.push('late-acceptance-bound-to-draft');
            break;
        }
        case 'cursor-order': {
            fixtures('session', 'same-watermark', 'wrong-page-watermark');
            session('event-gap-requires-resync');
            const { receiver } = session('duplicate-event-id-does-not-apply-twice');
            const snapshot = receiver.snapshot;
            receiver.disconnect();
            assert.equal(receiver.stale, true);
            assert.deepEqual(receiver.snapshot, snapshot);
            reject(() => receiver.install({ ...snapshot, cursor: { ...snapshot.cursor, sequence: 1 } }), 'CursorExpired');
            receiver.install({ ...snapshot, cursor: receiver.receivedCursor });
            assert.equal(receiver.stale, false);
            checks.push('cursor-reconnect');
            break;
        }
        case 'authority-identity': {
            const processIdentity = { pid: 42, startedAt: '2026-12-05T00:00:00.000Z', executableDigest: digest };
            const authority = { authorityId: id(1), authorityEpoch: id(2), machineIdentity: 'machine', bootIdentity: 'boot',
                coordinatorProcessIdentity: processIdentity, coordinationStoreIdentity: 'store', resourceNamespaceVersion: 1,
                protocolVersion: 1, endpoint: 'local', state: 'ready' };
            wire('HostAuthorityDescriptor', authority, { ...authority, authorityEpoch: undefined },
                { ...authority, coordinatorProcessIdentity: { ...processIdentity, startedAt: undefined } },
                { ...authority, coordinatorProcessIdentity: { ...processIdentity, executableDigest: 'missing' } });
            const owner = { rootId: id(3), restoreGeneration: id(4), ownerId: id(5), ownerEpoch: id(6), userSid: 'S-1-5-21-1000',
                hostAuthorityId: authority.authorityId, authorityEpoch: authority.authorityEpoch, rootClaimId: id(7) };
            wire('RootOwnerBinding', owner, ...Object.keys(owner).map(key => ({ ...owner, [key]: undefined })));
            reject(() => c.decodeContract('HostAuthorityDescriptor', JSON.stringify({ ...authority, protocolVersion: 2 })), 'UnsupportedProtocolVersion');
            break;
        }
        case 'context-admission': {
            const source = { artifactId: id(1), digest, mimeType: 'image/png', byteLength: 123, sourceId: id(2), sourceRevision: '1' };
            const request = { sessionId: id(3), expectedSessionRevision: 2, text: 'inspect', attachments: [source],
                contextSelectionIds: [id(4)], modelBindingRevision: 1, submittedContentDigest: digest };
            const snapshot = { id: id(5), sessionId: request.sessionId, sessionRevision: 2, piCheckpointRef: id(6),
                modelCapabilityDigest: digest, promptSnapshotDigest: digest, messageManifestDigest: digest, toolSchemaDigest: digest,
                sourceRefs: [source], tokenBudget: { inputEstimate: 32, exact: false, reservedOutput: 64, safetyMargin: 8, contextLimit: 256 },
                egressDecisionId: id(7), digest, parentContextId: id(8), compaction: { parentContextId: id(8), summaryDigest: digest, methodVersion: '1' } };
            const submission = { ...request, contextSnapshotId: snapshot.id, contextDigest: digest };
            wire('PromptRequest', request, submission, { ...request, attachments: [{ ...source, digest: undefined }] });
            wire('PromptSubmission', submission, request, { ...submission, contextDigest: 'unknown' });
            wire('ContextSnapshot', snapshot, { ...snapshot, parentContextId: id(9) }, { ...snapshot, egressDecisionId: undefined },
                { ...snapshot, tokenBudget: { ...snapshot.tokenBudget, safetyMargin: -1 } });
            admission('first-window-prompt-admits', 'second-window-sees-prompt-in-flight', 'old-admission-epoch',
                'no-new-prompt-after-close', 'queued-mode-unavailable-in-p1');
            break;
        }
        case 'terminal-identity': {
            fixtures('terminal', 'terminal-snapshot', 'write-bytes-digest', 'forged-write-digest', 'terminal-snapshot-requires-input-watermark');
            for (const name of ['live-lease-and-claim', 'old-process-claim', 'old-writer-lease', 'read-only-window-cannot-write',
                'input-sequence-must-be-contiguous', 'frozen-lease-cannot-write', 'resize-with-current-lease', 'stale-resize-cannot-replace-size']) {
                const row = vector('scenarios/terminal', name);
                const run = () => row.write ? c.checkTerminalWrite(row.state, row.clientId, row.write) : c.checkTerminalResize(row.state, row.clientId, row.resize);
                if (row.error) reject(run, row.error);
                else run();
            }
            for (const name of ['terminal-settles-accepted-sequence', 'terminal-settles-accepted-unknown', 'terminal-settlement-rejects-wrong-operation',
                'terminal-settlement-rejects-wrong-digest', 'terminal-settlement-keeps-admission-through-writer-transfer']) {
                const row = vector('scenarios/terminal-settlement', name);
                const state = c.reserveTerminalWrite(row.state, row.clientId, row.operationId, row.write);
                if (row.transfer) state.writerLease = c.transferTerminalWriter(row.transfer.snapshot, row.transfer.request).writerLease;
                const settle = () => c.recordTerminalWrite(state, row.settlement);
                if (row.error) reject(settle, row.error);
                else {
                    const result = settle();
                    assert.equal(result.inputFrozen, row.frozen);
                    assert.equal(result.lastInputSequence, row.write.inputSequence);
                    assert.deepEqual(result.writerLease, state.writerLease);
                    reject(() => c.recordTerminalWrite(result, row.settlement), 'OperationConflict');
                }
            }
            break;
        }
        case 'protocol-rejection': {
            fixtures('envelopes', 'unknown-major');
            fixtures('compatibility', 'hello-v1', 'hello-duplicate-major');
            const { client, host, contracts } = vector('scenarios/compatibility', 'exact-contract-intersection');
            const agreement = c.negotiateContracts(client, host);
            assert.deepEqual(agreement.contracts, contracts);
            c.verifyNegotiation(client, host, agreement);
            reject(() => c.verifyNegotiation(client, host, { ...agreement, negotiationDigest: digest }), 'CapabilityNegotiationFailed');
            const command = { ...vector('fixtures/envelopes', 'command-v1').input, negotiationDigest: agreement.negotiationDigest };
            c.checkNegotiatedCommand(command, agreement);
            reject(() => c.checkNegotiatedCommand({ ...command, negotiationDigest: digest }, agreement), 'CapabilityNegotiationFailed');
            for (const name of ['same-version-different-digest', 'missing-required-contract', 'unsupported-bootstrap-major']) {
                const row = vector('scenarios/compatibility', name);
                reject(() => c.negotiateContracts(row.client, row.host), 'CapabilityNegotiationFailed');
            }
            break;
        }
        case 'firmware-inspect-schema-negotiation': {
            // Existing v1 wire closures must not change when firmware schemas are added.
            assert.equal(c.schemaDigest('CommandEnvelope'), '2d089e70f6a8f7d5356df31d0f438a5c57a144bd42ca4d8927e1b9be7354f8ef');
            assert.equal(c.schemaDigest('OperationReceipt'), '2662e2ec4f2a005e781a016af0344ae5b561d52c58143e80c47b13390ff26193');
            checks.push('v1-envelope-and-receipt-digests');
            const row = vector('scenarios/compatibility', 'exact-contract-intersection');
            const refs = {};
            for (const name of ['FirmwareInspectRequest', 'FirmwareInspectResult', 'FirmwareInspectReport', 'FirmwareInspection']) {
                const ref = { id: 'firmware.inspect', schemaId: name, apiVersion: '1.0.0', schemaDigest: c.schemaDigest(name) };
                assert.match(ref.schemaDigest, /^[0-9a-f]{64}$/);
                refs[name] = ref;
                const client = { ...row.client, requiredContracts: [ref] };
                const host = { ...row.host, requiredContracts: [ref] };
                const agreement = c.negotiateContracts(client, host);
                assert.deepEqual(agreement.contracts, [ref]);
                c.verifyNegotiation(client, host, agreement);
                for (const wrong of [[], [{ ...ref, schemaDigest: digest }], [{ ...ref, apiVersion: '2.0.0' }]]) {
                    reject(() => c.negotiateContracts(client, { ...host, requiredContracts: wrong }), 'CapabilityNegotiationFailed');
                    reject(() => c.negotiateContracts({ ...client, requiredContracts: wrong }, host), 'CapabilityNegotiationFailed');
                }
                checks.push(name + '-negotiated');
            }
            const references = { artifactRef: { id: id(1), digest }, artifactManifestRef: { id: id(2), digest }, buildResultRef: { id: id(3), digest } };
            const request = { ...references, projectId: id(4), worktreeId: id(5), format: 'auto' };
            const analysis = { sourceDigest: digest, environmentDigest: digest, analysisContract: refs.FirmwareInspection };
            const result = { ...references, ...analysis, format: 'elf', fileBytes: 84, reportRef: { id: id(6), digest }, evidenceKind: 'static-analysis' };
            const inspection = { format: 'elf', fileBytes: 84, bitness: 32, endianness: 'little', elfType: 2, machine: 40,
                entryPoint: '0x1000', sectionCount: 0, loadSegments: [], limitations: ['static'] };
            const report = { schemaVersion: 1, request, ...analysis, inspection };
            wire('FirmwareInspectRequest', request, { ...request, path: 'fw.elf' }, { ...request, buildResultRef: undefined });
            wire('FirmwareInspectResult', result, { ...result, sourceDigest: 'bad' }, { ...result, evidenceKind: 'hardware' });
            wire('FirmwareInspectReport', report, { ...report, environmentDigest: 'bad' }, { ...report, inspection: { ...inspection, recordCount: 1 } });
            const hex = { format: 'intel-hex', fileBytes: 32, recordCount: 2, dataBytes: 1, entryPoint: null,
                entryPointKind: null, segments: [{ address: '0x1000', bytes: 1 }], limitations: ['static'] };
            wire('FirmwareInspection', hex, { ...hex, machine: 40 }, { ...inspection, entryPoint: 4096 });
            break;
        }
        default: assert.fail('Unknown F04 scenario');
    }
    return checks;
}

function execute(scenario, { directory, digest }, root) {
    const pkg = verifyProductPackage(directory, digest);
    const node = join(pkg.directory, 'runtime/node.exe');
    const runtime = join(pkg.directory, 'runtime/workspace-runtime');
    const entry = pathToFileURL(join(runtime, 'packages/contracts/src/index.ts')).href;
    const manifest = readFileSync(join(runtime, 'workspace-runtime.json'));
    const workspaceSha256 = sha256(manifest);
    assert.equal(workspaceSha256, readFileSync(join(pkg.directory, 'runtime/workspace-runtime.sha256'), 'utf8').trim());
    const pinned = JSON.parse(manifest);
    assert.equal(pinned.schemaVersion, 1);
    const contracts = pinned.files.filter(row => row.path.startsWith('packages/contracts/'));
    const files = pkg.files.filter(path => path.startsWith('runtime/workspace-runtime/packages/contracts/'));
    assert.deepEqual(contracts.map(row => 'runtime/workspace-runtime/' + row.path).sort(), files);
    for (const row of contracts) {
        assert.equal(sha256(readFileSync(join(runtime, row.path))), row.sha256, 'F04 workspace manifest mismatch for ' + row.path);
    }
    const vectors = Object.fromEntries(inputs[scenario].map(file => [file,
        JSON.parse(readFileSync(join(root, 'tests/platform/contracts', file + '.json'), 'utf8'))]));
    const input = [
        "import assert from 'node:assert/strict';",
        'import * as c from ' + JSON.stringify(entry) + ';',
        exercise.toString(),
        'const scenario = ' + JSON.stringify(scenario) + ';',
        'const checks = exercise(c, assert, scenario, ' + JSON.stringify(vectors) + ');',
        'console.log(JSON.stringify({ scenario, checks, nodeVersion: process.version }));',
    ].join('\n');
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit F04 '));
    const evidence = { scenario, workspaceSha256, inputSha256: sha256(input), packageDigest: pkg.manifestDigest };
    try {
        const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '', TEMP: cwd, TMP: cwd,
            HOME: cwd, USERPROFILE: cwd, APPDATA: cwd, LOCALAPPDATA: cwd };
        const result = spawnSync(node, ['--input-type=module', '-'], { input, cwd, env, windowsHide: true,
            encoding: 'utf8', timeout: 20_000, maxBuffer: 1024 * 1024 });
        evidence.exitCode = result.status;
        if (result.error) throw result.error;
        evidence.stdoutSha256 = sha256(result.stdout);
        if (result.status !== 0) {
            const code = result.stderr.match(/code: '([A-Za-z0-9_]+)'/)?.[1] ?? 'probe failed';
            throw new Error('F04 ' + scenario + ' exited ' + result.status + ' (' + code + ')');
        }
        const data = JSON.parse(result.stdout);
        assert.equal(data.scenario, scenario);
        assert.ok(Array.isArray(data.checks) && data.checks.length > 0 && data.checks.every(check => typeof check === 'string' && check));
        assert.match(data.nodeVersion, /^v[0-9]+[.]/);
        assert.deepEqual(readdirSync(cwd), []);
        return { ...evidence, checks: data.checks, nodeVersion: data.nodeVersion };
    } catch (error) {
        error.evidence = evidence;
        throw error;
    } finally {
        rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
    }
}

export const contractExecutors = Object.fromEntries(Object.keys(inputs).map(scenario =>
    [scenario, (candidate, root) => execute(scenario, candidate, root)]));
