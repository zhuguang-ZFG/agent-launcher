import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { lstatSync, mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { verifyContractTap } from './platform-contracts.mjs';

const hash = path => createHash('sha256').update(readFileSync(path)).digest('hex');
const integrationCases = [
    'AP02.05 concurrent clients share one durable side effect and receipt',
    'AP02.05 durable result survives reply loss and current definition removal',
    ...['before-commit-1', 'after-commit-1', 'after-commit-2', 'after-commit-3', 'after-effect']
        .map(point => `AP16.02 crash recovery preserves no-replay boundary at ${point}`),
    'AP19.06 revocation wins before dispatch admission across clients',
];
const cases = {
    store: [
        'F05 namespaces store by established root and never recreates a missing ledger',
        'F05 another process cannot acquire writer authority before the first process closes',
        ...['before-write', 'before-commit', 'after-commit'].map(point => `F05 process exit at ${point} preserves the last durable projection`),
        'F05 invalid, asynchronous and failed transactions leave the committed state intact',
        'F05 reading or keeping a successful draft cannot rewrite committed state',
        'F05 new writes cannot erase unresolved history or its hold',
        'F05 moving the database during a commit cannot establish a second live writer at the original path',
        'F05 rejects corrupt database, future schema and invalid authenticated projection without rewriting',
        'F05 capacity protects recovery of several admitted effects from new work',
        'F05 old bounded recovery evidence remains readable while new proofs require a digest',
    ],
    digests: [
        'F05 intent preserves effective parameters and normalizes resource set and property order',
        'F05 approval binds only the request digest',
        'F05 malformed values and credential material cannot be frozen',
        'F05 replay validates provided digests and returns a deeply frozen clone',
    ],
    revocation: [
        'F05 fresh secret version can dispatch with exact approved credential binding',
        'F05 rebind and scope shrink deny an approved operation',
        'F05 expired credential and changed definition or revision deny dispatch',
        'F05 revoked capability or epoch denies dispatch while current read rights still apply',
    ],
    authorization: [
        'F05 grant and approval require affirmative operation and resource permissions',
        'F05 trusted resources reject omission replacement and surplus before approval consumption',
        'F05 trusted credential binding rejects missing replaced and unexpected credentials',
        'F05 dispatch compares the live credential store after the preview binding passes',
        'F05 reordered resources and refreshed secret execute once and historical replay survives restart',
        'F05 recovery control retains resource bounds while a revoked business action can be settled',
    ],
    capacity: [
        'F05 low projection capacity refuses admission before the counter effect',
        'F05 one large result cannot consume another admitted operation recovery budget',
        'F05 protected capacity permits revocation and cancellation before uncertain recovery',
    ],
    'credential-source': [
        'live credential source drives usedSecretVersion instead of the persisted snapshot',
        'live rebind, revocation and disappearance deny dispatch',
    ],
    'credential-projection': [
        'credential projection exposes non-secret fields only',
        'rotation keeps the binding and dispatch uses the projected secretVersion',
        'revocation keeps the binding and denies dispatch as CredentialExpired',
        'projection fails closed on mismatched ids and rethrows unknown failures',
    ],
    dispatcher: [
        'F05 effect sees frozen inputs only after approval consumption and holds are committed',
        'F05 historical exact replay rechecks reading rights and keeps transport out of operation identity',
        'F05 revoke between authorization and admission rejects without effect',
        'F05 capability-only context cannot bypass capability revocation',
        'F05 current scope limits operation names, caller capabilities, and resources',
        'F05 trusted resource and credential bindings cannot be omitted or replaced by the caller',
        'F05 a cancelled authorized operation cannot enter dispatch',
        'F05 an uncertain effect retains holds until current control rights and trusted proof',
        'F05 oversized authoritative receipt persists an unknown hold through restart',
        'F05 a result commit with a lost acknowledgement is recovered from the durable receipt',
        'F05 a rolled-back result write persists unknown without repeating the effect',
        'F05 persistent result write failure attempts unknown once and recovers after restart',
        'F05 cancellation acknowledgement keeps running state and the held resource',
        'F06 terminal transport fails closed on a wrong proof or a disposed capability',
    ],
    journal: integrationCases,
    'owner-binding': [
        'F06 validated RootOwnerBinding shares the F05 durable operation identity across owner epochs',
        'F06 numeric restore generation cannot create or open a workspace ledger',
        'F06 legacy numeric ledger is refused without rewriting or inventing a restore UUID',
    ],
};

function inputs(root) {
    const files = [];
    function walk(path) {
        for (const entry of readdirSync(join(root, path), { withFileTypes: true })) {
            if (['node_modules', 'bin', 'obj'].includes(entry.name)) continue;
            const next = `${path}/${entry.name}`;
            if (entry.isDirectory()) walk(next);
            else if (entry.isFile()) files.push({ path: next, sha256: hash(join(root, next)) });
            else throw new Error('Linked operations input: ' + next);
        }
    }
    for (const path of ['packages/contracts', 'packages/workspace-service', 'tests/platform/operations']) walk(path);
    files.push({ path: 'tests/platform/host/owner-binding.test.ts', sha256: hash(join(root, 'tests/platform/host/owner-binding.test.ts')) });
    for (const path of ['package.json', 'package-lock.json', 'tsconfig.base.json', 'runtime/dependencies.json',
        'scripts/test-platform.ps1', 'scripts/lib/platform-test.mjs', 'scripts/lib/platform-operations.mjs',
        'scripts/lib/platform-contracts.mjs', 'scripts/lib/platform-build.mjs']) files.push({ path, sha256: hash(join(root, path)) });
    return files.sort((a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0);
}

export function runOperations(root, output, allChecks) {
    mkdirSync(output, { recursive: true });
    const evidenceDirectory = join(output, 'child-evidence');
    mkdirSync(evidenceDirectory);
    const report = { schemaVersion: 1, state: 'running', checks: [], inputsSha256: null, evidence: [], error: null };
    const save = () => writeFileSync(join(output, 'operations-report.json'), JSON.stringify(report, null, 2) + '\n');
    const env = { ...process.env, CHIPDECK_OPERATIONS_EVIDENCE_DIR: evidenceDirectory };
    delete env.NODE_TEST_CONTEXT;
    const frozen = inputs(root);
    writeFileSync(join(output, 'inputs.json'), JSON.stringify(frozen, null, 2) + '\n', { flag: 'wx' });
    save();
    function run(name, argv, required) {
        const child = spawnSync(process.execPath, argv, { cwd: root, env, windowsHide: true, encoding: 'utf8',
            timeout: 120_000, maxBuffer: 4 * 1024 * 1024 });
        const stdout = child.stdout ?? '';
        const out = name + (required ? '.tap' : '.stdout.log');
        const err = name + '.stderr.log';
        writeFileSync(join(output, out), stdout, { flag: 'wx' });
        writeFileSync(join(output, err), child.stderr ?? '', { flag: 'wx' });
        let counts = null;
        let error = child.error?.message ?? (child.status === 0 ? null : `Process exited ${child.status}`);
        try { if (required) counts = verifyContractTap(stdout, required); } catch (failure) { error ??= failure.message; }
        const check = { file: name, state: error ? 'failed' : 'passed', exitCode: child.status, counts, error,
            command: { executable: process.execPath, executableSha256: hash(process.execPath), argv, cwd: root },
            stdout: 'operations/' + out, stderr: 'operations/' + err };
        report.checks.push(check); allChecks.push(check); save();
        if (error) throw new Error(name + ': ' + error);
    }
    try {
        const pins = JSON.parse(readFileSync(join(root, 'runtime/dependencies.json'), 'utf8'));
        const compiler = join(root, 'node_modules/typescript');
        if (JSON.parse(readFileSync(join(compiler, 'package.json'), 'utf8')).version !== pins.packages.typescript.version) throw new Error('Pinned TypeScript is required');
        run('operations-typescript', [join(compiler, 'bin/tsc'), '-p', join(root, 'tsconfig.base.json'), '--pretty', 'false']);
        for (const name of ['store', 'digests', 'revocation', 'authorization', 'credential-source', 'credential-projection',
            'capacity', 'dispatcher', 'journal', 'owner-binding']) {
            const path = join(root, `tests/platform/${name === 'owner-binding' ? 'host' : 'operations'}/${name}.test.ts`);
            if (!lstatSync(path, { throwIfNoEntry: false })?.isFile()) throw new Error('Missing required operations file: ' + name);
            run('operations-' + name, ['--test', '--test-reporter=tap', path], cases[name]);
        }
        const evidence = readdirSync(evidenceDirectory).filter(file => file.endsWith('.json'));
        if (evidence.length !== integrationCases.length) throw new Error('Missing cross-process counting evidence');
        report.evidence = evidence.map(file => ({ path: 'child-evidence/' + file, sha256: hash(join(evidenceDirectory, file)) }));
        if (JSON.stringify(inputs(root)) !== JSON.stringify(frozen)) throw new Error('Operation source or test inputs changed during gate');
        report.inputsSha256 = hash(join(output, 'inputs.json'));
        report.state = 'passed'; save();
        return { report: 'operations/operations-report.json', sha256: hash(join(output, 'operations-report.json')) };
    } catch (error) { report.state = 'failed'; report.error = error.message; save(); throw error; }
}
