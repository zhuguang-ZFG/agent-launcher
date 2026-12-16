import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, cpSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test, type TestContext } from 'node:test';
import { fileURLToPath } from 'node:url';

const repository = fileURLToPath(new URL('../../../', import.meta.url));
const entry = 'scripts/lib/platform-test.mjs';
const build = 'scripts/lib/platform-build.mjs';
const baseline = 'tests/platform/runtime/source-baseline.test.ts';
const publishedCatalog = 'tests/platform/runtime/published-catalog.test.ts';
const compatibility = 'tests/platform/runtime/runtime-compatibility.test.ts';
const acceptance = 'docs/AGENT-PLATFORM-ACCEPTANCE.md';
const legacy = 'docs/AGENT-PLATFORM-LEGACY-GAPS.md';
type GateRequirement = { suite: string; owner: string; evidencePhase: string; scenarios: Record<string, string[]> };
type GateRequirements = { schemaVersion: number; foundation: GateRequirement[];
    fullProduct: { owner: string; requirements: GateRequirement[] | null; requiredScenarios: GateRequirement[] } };

const syntheticHostScope = 'isolated-process-ownership-read-only-authority-plan-and-store-creation-primitive';
// Explicit synthetic acceptance inputs; no native run or artifact is imported by these tests.
const syntheticHostCases = [
    'F06 ownership two processes racing one coordinator have exactly one winner',
    'F06 ownership two roots share one authority and retain distinct starting owners',
    'F06 legacy lost resume reply queries the original attempt without replay',
    'F06 legacy root drain fences resume while retaining stop control',
    'F06 legacy ledger failure cannot prevent original Host stop',
    'F06 populated legacy root preserves history and transfers original Job custody',
    'F06 populated legacy status preserves paged history after Host reservation',
    'F06 populated legacy enrollment refuses outstanding original attempts',
    'F06 populated legacy enrollment refuses a stale Monitor epoch unchanged',
    'F06 populated legacy enrollment rejects archived attempt reuse without changing history',
    'F06 populated legacy retirement publication failure preserves history and blocks fallback',
    'F06 interrupted legacy enrollment retains history and refuses ordinary fallback',
    'F06 populated legacy batch enrollment preserves history and transfers original Job custody',
    'F06 populated legacy batch enrollment refuses an outstanding member attempt unchanged',
    'F06 populated legacy batch enrollment rejects archived member reuse without changing history',
    'F06 populated legacy batch enrollment refuses a settled member attempt unchanged',
    'F06 populated legacy batch enrollment refuses a member matching a retained queue claim unchanged',
    'F06 interrupted legacy batch enrollment retains history and refuses ordinary fallback',
    'F06 enrolled legacy root refuses ordinary entries and privileged operations unchanged',
    'F06 enrolled legacy rollback refuses admission before acquiring Host claims',
    'F06 supported legacy worker refuses execution after monitor exit and ledger rollback',
    'F06 host exit rollback executes on a restored schema 6 root and stays open',
    'F06 planned rollback keeps a held resource reservation and records recovery-required',
    'F06 planned rollback records recovery-required without restoring the ledger',
    'F06 planned rollback does not commit while a legacy attempt is unsettled',
    'F06 planned rollback rereads the same recovery intent and refuses a different operation',
    'F06 planned rollback checks the root reservation fencing token and refuses a changed token',
    'F06 planned rollback repeat recover does not revive the execution claim',
    'F06 cross-batch catalog validates frozen content and protocol versions',
    'F06 three legacy batches share the original project and reconcile a lost join reply',
    'F06 enrolled legacy cross-batch joins preserve history and original custody',
    'F06 legacy independent batch owns separate suspended Jobs and per-member resumes',
    'F06 legacy batch lost member resume reply reconciles without duplicate execution',
    'F06 legacy root drain fences every batch resume and preserves targeted stop',
    'F06 terminal preparation respects root drain and failed claim publication',
    'F06 root drain persists original operation and freezes exact claims without stopping writer',
    'F06 root drain rejects identity and operation collisions while other roots remain available',
    'F06 root drain owner publication failure preserves barrier and original control',
    'F06 root drain intent publication failure preserves barrier and original control',
    'F06 root drain lost reply queries the original intent without repeating begin',
    'F06 root drain recovery reads the original intent and refuses reopening or corrupt records',
    'F06 root drain preflights record capacity before closing admission',
    'F06 root drain authenticates the actual Node peer and rejects altered or oversized requests',
    'F06 root terminal drain stops only its registered processes even if fence persistence fails',
    'F06 workspace Journal reconciles real terminal disconnect without writing the same input twice',
    'F06 ownership sixteen public slots arbitrate two claimed roots with durable replay and conflict',
    'F06 ownership shared project alias denies across roots without consuming a slot',
    'F06 device and DUT exclusions arbitrate with slots and projects without partial admission',
    'F06 legacy common admission owns actual process lifecycle and shared resources',
    'F06 legacy ledger publication failure retains original Host resource claims',
    'F06 legacy stop publication failure drains only its tree and retains claims',
    'F06 legacy batch capacity rejection preserves every original machine byte',
    'F06 explicit shared joins reject invalid provenance capacity and drain unchanged',
    'F06 cross-batch projection failure retains every joined claim before execution',
    'F06 legacy shared batch releases its physical project only after the last member',
    'F06 legacy batch old ledger failure retains the complete Host reservation',
    'F06 legacy shared batch last stop failure drains without releasing unknown claims',
    'F06 legacy shared project remains held for an uncreated batch sibling',
    'F06 ownership two roots reserve one physical volume without allocating fixture bytes',
];

function syntheticHostReport(names = syntheticHostCases, scope = syntheticHostScope) {
    return {
        schemaVersion: 1, packetId: 'F06', scope, state: 'passed',
        exitCode: 0, cleanup: { state: 'passed' }, authorityReady: false, fullHostSuitePassed: false,
        checks: [
            { name: 'host-diagnostics', state: 'passed', result: { authorityReady: false, executionAvailable: false } },
            { name: 'host-launch-unavailable', state: 'passed', exitCode: 4 },
            { name: 'host-native-tests', state: 'passed', exitCode: 0, result: {
                schemaVersion: 1, exitCode: 0, setupError: null, total: names.length, passed: names.length,
                failed: 0, skipped: 0, checks: names.map(name => ({ name, passed: true })),
            } },
        ],
    };
}

function syntheticInventory(required: GateRequirement[]): GateRequirement[] {
    const { foundation } = JSON.parse(readFileSync(join(repository, 'tests/platform/gate-requirements.json'), 'utf8')) as GateRequirements;
    const inventory = structuredClone([...required, ...foundation]);
    const covered = new Set(inventory.filter(row => row.evidencePhase === 'pre-publication').flatMap(row => Object.keys(row.scenarios)));
    const scenarios: Record<string, string[]> = {};
    for (const line of readFileSync(join(repository, acceptance), 'utf8').split(/\r?\n/)) {
        const id = line.split('|')[1]?.trim();
        if (id && /^AP\d{2}\.\d{2}$/.test(id) && !covered.has(id)) scenarios[id] = ['fixture-only'];
    }
    for (const line of readFileSync(join(repository, legacy), 'utf8').split(/\r?\n/)) {
        const id = line.split('|')[1]?.trim();
        if (id && /^LEG-[0-9]{2}$/.test(id)) scenarios[id] = ['fixture-exclusion'];
    }
    if (!inventory.some(row => row.evidencePhase === 'post-publication')) {
        inventory.push({ suite: 'release', owner: 'S16', evidencePhase: 'post-publication',
            scenarios: { 'AP13.08': ['public-download'], 'AP13.10': ['public-install'] } });
    }
    return [...inventory, { suite: 'fixture-release', owner: 'S16', evidencePhase: 'pre-publication', scenarios }];
}

function runGate(t: TestContext, suite: string, fixtureTest: string, { catalogTest, sdkTest, hostReport,
    scope = 'development', configureRequirements }: {
    catalogTest?: string;
    sdkTest?: string;
    hostReport?: object;
    scope?: string;
    configureRequirements?: (requirements: GateRequirements) => void;
} = {}) {
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'AgentLauncher-tests-gate-'));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    for (const path of [entry, build, 'scripts/lib/pi-source.mjs', 'scripts/lib/product-package.mjs', 'scripts/lib/package-executors.mjs',
        'scripts/lib/platform-desktop-pins.mjs', 'scripts/lib/skill-bundle.mjs', 'scripts/lib/package-hardware.mjs', 'scripts/lib/package-relocation.mjs', 'runtime/distribution-schema.json',
        'scripts/lib/package-requirements.mjs', 'scripts/lib/package-runtime.mjs', 'scripts/lib/package-commands.mjs',
        'scripts/lib/package-contracts.mjs',
        'scripts/lib/package-workspace.mjs', 'scripts/lib/package-f03.mjs', 'scripts/lib/package-cli-status.mjs',
        'scripts/lib/package-prompt.mjs', 'scripts/lib/package-service.mjs',
        'scripts/lib/package-backup.mjs', 'scripts/lib/package-resume.mjs', 'scripts/lib/package-legacy.mjs',
        'scripts/lib/package-desktop.mjs',
        'scripts/lib/package-offline.mjs',
        'scripts/lib/package-source.mjs', 'scripts/lib/workspace-runtime.mjs',
        'scripts/lib/package-project.mjs',
        'scripts/lib/package-operations.mjs',
        'scripts/prepare-pi-model-data.mjs', 'scripts/prepare-pi-runtime.mjs',
        'runtime/pi-upstream.json', 'tests/platform/gate-requirements.json', acceptance, legacy]) {
        const output = join(root, path);
        mkdirSync(dirname(output), { recursive: true });
        copyFileSync(join(repository, path), output);
    }
    for (const name of ['src', 'schemas']) cpSync(join(repository, 'packages/contracts', name),
        join(root, 'packages/contracts', name), { recursive: true });
    if (configureRequirements) {
        const path = join(root, 'tests/platform/gate-requirements.json');
        const requirements = JSON.parse(readFileSync(path, 'utf8')) as GateRequirements;
        configureRequirements(requirements);
        writeFileSync(path, JSON.stringify(requirements));
    }
    if (hostReport) {
        const module = 'scripts/lib/platform-host-admission.mjs';
        copyFileSync(join(repository, module), join(root, module));
        writeFileSync(join(root, 'scripts/lib/platform-host-foundation.mjs'), `
            import { mkdirSync, writeFileSync } from 'node:fs';
            import { join } from 'node:path';
            const output = process.argv[process.argv.indexOf('--artifacts') + 1];
            mkdirSync(output, { recursive: true });
            writeFileSync(join(output, 'host-foundation-report.json'), ${JSON.stringify(JSON.stringify(hostReport))});
        `);
    }
    mkdirSync(dirname(join(root, baseline)), { recursive: true });
    writeFileSync(join(root, baseline), `import { test } from 'node:test';\n${fixtureTest}\n`);
    writeFileSync(join(root, publishedCatalog), `import { test } from 'node:test';\n${catalogTest ?? "test('fixture catalog', () => {});"}\n`);
    writeFileSync(join(root, compatibility), sdkTest === undefined ? 'throw new Error("SDK test must not run in this fixture");\n' :
        `import { test } from 'node:test';\n${sdkTest}\n`);
    if (catalogTest !== undefined || sdkTest !== undefined) {
        copyFileSync(join(root, build), join(root, 'scripts/lib/platform-build-real.mjs'));
        writeFileSync(join(root, 'runtime/pi-model-data.lock.json'), '{"fixture":true}\n');
        writeFileSync(join(root, build), `
            import { spawnSync } from 'node:child_process';
            import { mkdirSync, writeFileSync } from 'node:fs';
            import { join } from 'node:path';
            export { physicalFiles, proposedOutput, testCounts, verifyProductSource } from './platform-build-real.mjs';

            export function buildSource(output, { evidenceDirectory } = {}) {
                const child = spawnSync(process.execPath, ['--test', '--test-reporter=tap', ${JSON.stringify(compatibility)}],
                    { encoding: 'utf8', timeout: 5_000, windowsHide: true });
                const tap = 'sdk-compatibility.tap';
                const stderr = 'sdk-compatibility.stderr.log';
                const error = child.status === 0 ? null : 'Fixture SDK probe failed';
                if (evidenceDirectory) {
                    mkdirSync(evidenceDirectory, { recursive: true });
                    writeFileSync(join(evidenceDirectory, tap), child.stdout);
                    writeFileSync(join(evidenceDirectory, stderr), child.stderr);
                    writeFileSync(join(evidenceDirectory, 'build-steps.json'), JSON.stringify({ schemaVersion: 1, steps: [{
                        name: 'sdk-compatibility', state: error ? 'failed' : 'passed', exitCode: child.status,
                        stdoutPath: tap, stderrPath: stderr, error,
                    }] }));
                }
                throw new Error(error ?? 'Fixture failure after the SDK probe');
            }
        `);
    }
    const artifacts = join(root, 'artifacts', 'gate');
    const env = { ...process.env };
    delete env.NODE_TEST_CONTEXT;
    const args = [join(root, entry), '--suite', suite, '--scope', scope, '--artifacts', artifacts];
    if (scope !== 'development') {
        const product = join(root, 'fixture-product');
        mkdirSync(product);
        const sha256 = (bytes: string) => createHash('sha256').update(bytes).digest('hex');
        writeFileSync(join(product, 'payload.txt'), 'synthetic package fixture');
        const manifest = JSON.stringify({ schemaVersion: 1, phase: 'product', files: [
            { path: 'payload.txt', sha256: sha256('synthetic package fixture') },
        ] });
        writeFileSync(join(product, 'package-manifest.json'), manifest);
        args.push('--package-directory', product, '--package-digest', sha256(manifest));
    }
    const result = spawnSync(process.execPath, args,
        { cwd: root, env, encoding: 'utf8', timeout: 20_000, windowsHide: true });
    assert.equal(result.error, undefined);
    const reportPath = join(artifacts, 'gate-report.json');
    assert.equal(result.stdout.trim(), reportPath, result.stderr);
    return { result, report: JSON.parse(readFileSync(reportPath, 'utf8')), artifacts };
}

test('AP13.01 S16 inventory includes every foundation and mandatory scenario without claiming execution', t => {
    const bytes = readFileSync(join(repository, 'tests/platform/gate-requirements.json'));
    const { foundation, fullProduct } = JSON.parse(bytes.toString('utf8')) as GateRequirements;
    const rows = fullProduct.requirements;
    assert.ok(rows);
    const before = rows.filter(row => row.evidencePhase === 'pre-publication');
    const after = rows.filter(row => row.evidencePhase === 'post-publication');
    const ids = new Set(before.flatMap(row => Object.keys(row.scenarios)));
    assert.equal([...ids].filter(id => id.startsWith('AP')).length, 208);
    assert.equal([...ids].filter(id => id.startsWith('LEG-')).length, 11);
    assert.deepEqual(after.flatMap(row => Object.keys(row.scenarios)).sort(), ['AP13.08', 'AP13.10']);
    for (const { owner, suite, evidencePhase, scenarios } of [...foundation, ...fullProduct.requiredScenarios]) {
        const matching = rows.filter(row => row.owner === owner && row.suite === suite && row.evidencePhase === evidencePhase);
        for (const [id, names] of Object.entries(scenarios)) {
            const registered = matching.flatMap(row => row.scenarios[id] ?? []);
            for (const name of names) assert.ok(registered.includes(name), [suite, owner, id, name].join('/'));
        }
    }
    for (const row of rows) {
        assert.ok(!['F02', 'S03'].includes(row.owner));
        assert.ok(!row.suite.startsWith('fixture-'));
        assert.ok(Object.values(row.scenarios).flat().every(name => !name.startsWith('fixture-')));
    }
    const { result, report } = runGate(t, 'all', "throw new Error('source must not run');", { scope: 'full-product' });
    assert.equal(result.status, 1);
    assert.equal(report.requirementsSha256, createHash('sha256').update(bytes).digest('hex'));
    assert.deepEqual(report.requirements, rows);
    assert.deepEqual(report.pending, rows);
    assert.equal(report.packageChecks[0].state, 'failed');
    assert.equal(report.package.consumed, false);
    assert.deepEqual(report.pendingScenarios, { 'pre-publication': 332, 'post-publication': 2 });
    assert.match(report.error, /Pending post-publication scenarios: 2/);
    assert.ok(report.missingSuites.length > 0);
    assert.deepEqual(report.developmentSuites, { registered: report.registeredSuites, missing: report.missingSuites });
    assert.ok(report.developmentSuites.registered.includes('runtime'));
    assert.ok(!report.developmentSuites.missing.includes('runtime'));
    const { registered, partial, missing } = report.packageExecutors;
    assert.ok(registered.includes('operations'));
    for (const suite of ['runtime', 'commands-cli', 'package', 'engineering-E17', 'services-S16']) assert.ok(partial.includes(suite));
    assert.deepEqual([...registered, ...partial, ...missing].sort(), [...new Set(rows.map(row => row.suite))].sort());
    assert.deepEqual(report.packageRuns, []);
    assert.ok(!missing.includes('runtime'));
    assert.match(report.error, /Required suites are not registered/);
    assert.deepEqual(report.checks, []);
});

test('AP13.01 retaining every AP cannot replace a foundation scenario, suite, owner or phase', t => {
    const mutations: Array<(row: GateRequirement) => void> = [
        row => { row.scenarios['AP12.04'].pop(); },
        row => { row.suite = 'desktop'; },
        row => { row.owner = 'F12'; },
        row => { row.scenarios['AP12.07'].push(row.scenarios['AP12.04'].pop()!); },
        row => { row.evidencePhase = 'post-publication'; },
    ];
    for (const mutate of mutations) {
        const { result, report } = runGate(t, 'all', '', { scope: 'full-product', configureRequirements(requirements) {
            const row = requirements.fullProduct.requirements!.find(row => row.suite === 'sessions')!;
            mutate(row);
        } });
        assert.equal(result.status, 1);
        assert.match(report.error, /Full-product foundation scenario missing: pre-publication\/sessions\/F07\/|Invalid full-product evidence phase/);
        assert.equal(report.package, null);
        assert.deepEqual(report.checks, []);
    }
});

test('AP19.03 full-product rejects a null inventory with only its mandatory scenario subset', (t) => {
    const { result, report } = runGate(t, 'all', "throw new Error('source must not run');", {
        scope: 'full-product', configureRequirements(requirements) {
            requirements.fullProduct.requirements = null;
        },
    });
    assert.equal(result.status, 1);
    assert.match(report.error, /Full-product coverage requirements are not registered by S16/);
    assert.deepEqual(report.requirements, []);
    assert.deepEqual(report.checks, []);
});

test('AP19.03 AP16.03 AP02.07 full-product rejects deleted mandatory Hook and subagent scenarios', (t) => {
    const removed = [
        ['services-S06', 'S06', 'AP19.03', 'hook-import-isolation-and-inspect-zero'],
        ['services-S10', 'S10', 'AP16.03', 'hook-backpressure-and-subagent-handoff'],
        ['services-S10', 'S10', 'AP16.03', 'subagent-configured-concurrency-and-fair-recovery'],
        ['host', 'F06', 'AP02.07', 'subagent-runtime-claim-capacity-separation'],
    ];
    for (const [suite, owner, ap, scenario] of removed) {
        const { result, report } = runGate(t, 'all', "throw new Error('source must not run');", {
            scope: 'full-product', configureRequirements(requirements) {
                const inventory = structuredClone(requirements.fullProduct.requiredScenarios);
                const row = inventory.find(row => row.suite === suite)!;
                row.scenarios[ap] = row.scenarios[ap].filter(value => value !== scenario);
                if (row.scenarios[ap].length === 0) delete row.scenarios[ap];
                requirements.fullProduct.requirements = inventory.filter(row => Object.keys(row.scenarios).length > 0);
            },
        });
        assert.equal(result.status, 1);
        assert.equal(report.error, `Full-product required scenario missing: ${suite}/${owner}/${ap}/${scenario}`);
        assert.deepEqual(report.checks, []);
    }
});

test('AP19.03 full-product requires the same suite owner and AP for mandatory Hook scenarios', (t) => {
    const mutations: ((row: GateRequirement) => void)[] = [
        row => { row.suite = 'services-other'; },
        row => { row.owner = 'S10'; },
        row => { row.scenarios['AP19.06'] = row.scenarios['AP19.03']; delete row.scenarios['AP19.03']; },
    ];
    for (const mutate of mutations) {
        const { result, report } = runGate(t, 'all', "throw new Error('source must not run');", {
            scope: 'full-product', configureRequirements(requirements) {
                const inventory = structuredClone(requirements.fullProduct.requiredScenarios);
                mutate(inventory.find(({ suite, scenarios }) => suite === 'services-S06' && scenarios['AP19.03'])!);
                requirements.fullProduct.requirements = inventory;
            },
        });
        assert.equal(result.status, 1);
        assert.match(report.error, /Full-product required scenario missing: services-S06\/S06\/AP19\.0[23]\//);
        assert.deepEqual(report.checks, []);
    }
});

test('AP19.03 mandatory phase cannot be deferred even when the inventory copies it', (t) => {
    for (const phase of ['post-publication', 'not-a-valid-phase']) {
        const { result, report } = runGate(t, 'all', "throw new Error('source must not run');", {
            scope: 'full-product', configureRequirements(requirements) {
                requirements.fullProduct.requiredScenarios[0].evidencePhase = phase;
                requirements.fullProduct.requirements = structuredClone(requirements.fullProduct.requiredScenarios);
            },
        });
        assert.equal(result.status, 1);
        assert.match(report.error, /Invalid full-product evidence phase/);
        assert.deepEqual(report.checks, []);
    }
});

test('AP19.03 inventory phase is validated before mandatory coverage', (t) => {
    for (const phase of ['post-publication', 'not-a-valid-phase']) {
        const { result, report } = runGate(t, 'all', "throw new Error('source must not run');", {
            scope: 'full-product', configureRequirements(requirements) {
                requirements.fullProduct.requirements = structuredClone(requirements.fullProduct.requiredScenarios);
                requirements.fullProduct.requirements[0].evidencePhase = phase;
            },
        });
        assert.equal(result.status, 1);
        assert.match(report.error, /Invalid full-product evidence phase/);
    }
});

test('AP13.08 AP13.10 publication-dependent evidence can remain post-publication', (t) => {
    const { result, report } = runGate(t, 'all', "throw new Error('source must not run');", {
        scope: 'full-product', configureRequirements(requirements) {
            requirements.fullProduct.requiredScenarios.push({ suite: 'release', owner: 'S16', evidencePhase: 'post-publication',
                scenarios: { 'AP13.08': ['public-download'], 'AP13.10': ['public-install'] } });
            requirements.fullProduct.requirements = syntheticInventory(requirements.fullProduct.requiredScenarios);
        },
    });
    assert.equal(result.status, 1);
    assert.match(report.error, /Required suites are not registered/);
});

test('AP13.01 copying only the mandatory subset cannot register full-product coverage', (t) => {
    const { result, report } = runGate(t, 'all', "throw new Error('source must not run');", {
        scope: 'full-product', configureRequirements(requirements) {
            requirements.fullProduct.requirements = structuredClone(requirements.fullProduct.requiredScenarios);
        },
    });
    assert.equal(result.status, 1);
    assert.match(report.error, /Full-product acceptance cases missing: AP01\.01/);
    assert.match(report.error, /AP33\.08/);
    assert.deepEqual(report.missingSuites, []);
    assert.deepEqual(report.checks, []);
});

test('AP13.01 full-product rejects missing LEG-11 exclusions and undefined acceptance cases', (t) => {
    for (const missing of [true, false]) {
        const { result, report } = runGate(t, 'all', "throw new Error('source must not run');", {
            scope: 'full-product', configureRequirements(requirements) {
                const inventory = syntheticInventory(requirements.fullProduct.requiredScenarios);
                const { scenarios } = inventory.at(-1)!;
                if (missing) delete scenarios['AP11.02'];
                else scenarios['AP99.99'] = ['undefined-case'];
                requirements.fullProduct.requirements = inventory;
            },
        });
        assert.equal(result.status, 1);
        assert.equal(report.error, missing ? 'Full-product acceptance cases missing: AP11.02' :
            'Full-product acceptance cases undefined: AP99.99');
        assert.deepEqual(report.checks, []);
    }
});

test('AP13.01 full-product requires legacy exclusions and both local and public evidence phases', (t) => {
    for (const [id, phase] of [['LEG-11', 'pre-publication'], ['AP13.08', 'pre-publication'], ['AP13.10', 'post-publication']]) {
        const { report } = runGate(t, 'all', '', { scope: 'full-product', configureRequirements(requirements) {
            const inventory = syntheticInventory(requirements.fullProduct.requiredScenarios);
            for (const row of inventory) if (row.evidencePhase === phase) delete row.scenarios[id];
            requirements.fullProduct.requirements = inventory;
        } });
        assert.match(report.error, new RegExp('missing: ' + id));
        assert.deepEqual(report.checks, []);
    }
});

test('AP13.01 full-product rejects coordinated changes to a mandatory owner and duplicate bindings', (t) => {
    for (const duplicate of [false, true]) {
        const { report } = runGate(t, 'all', '', { scope: 'full-product', configureRequirements(requirements) {
            const required = requirements.fullProduct.requiredScenarios;
            if (!duplicate) required[0].owner = 'S10';
            const inventory = syntheticInventory(required);
            if (duplicate) inventory.push(structuredClone(inventory[0]));
            requirements.fullProduct.requirements = inventory;
        } });
        assert.match(report.error, duplicate ? /Duplicate full-product binding/ : /Mandatory binding missing/);
        assert.deepEqual(report.checks, []);
    }
});

test('AP13.01 all acceptance IDs and mandatory bindings still require actual suite registration', (t) => {
    const { result, report } = runGate(t, 'all', "throw new Error('source must not run');", {
        scope: 'full-product', configureRequirements(requirements) {
            requirements.fullProduct.requirements = syntheticInventory(requirements.fullProduct.requiredScenarios);
        },
    });
    assert.equal(result.status, 1);
    assert.match(report.error, /Required suites are not registered:/);
    assert.ok(report.missingSuites.includes('services-S06'));
    assert.ok(report.missingSuites.includes('host'));
    assert.ok(!report.missingSuites.includes('services-S10'), 'registered orchestration suite covers services-S10');
    assert.deepEqual(report.checks, []);
});

test('AP19.03 AP16.03 foundation does not acquire later mandatory Hook or subagent scenarios', (t) => {
    const { result, report } = runGate(t, 'all', "throw new Error('source must not run');", { scope: 'foundation' });
    assert.equal(result.status, 1);
    assert.match(report.error, /Required suites are not registered: host, package/);
    assert.deepEqual(report.developmentSuites.missing, ['host', 'package']);
    assert.deepEqual(report.packageExecutors.partial, ['sessions', 'data-lifecycle', 'commands-cli', 'desktop', 'package']);
    assert.deepEqual(report.packageExecutors.registered, ['source', 'contracts', 'operations', 'context-egress', 'runtime']);
    assert.deepEqual([...report.packageExecutors.registered, ...report.packageExecutors.partial, ...report.packageExecutors.missing].sort(),
        report.requirements.map(({ suite }: GateRequirement) => suite).sort());
    assert.ok(report.requirements.every(({ suite }: GateRequirement) => !suite.startsWith('services-')));
    assert.ok(report.requirements.every(({ scenarios }: GateRequirement) =>
        Object.values(scenarios).flat().every(scenario => !scenario.startsWith('hook-') && !scenario.startsWith('subagent-'))));
    assert.deepEqual(report.checks, []);
});

test('AP20.01 unknown suite records the same failure and exit code as the command', (t) => {
    const { result, report } = runGate(t, 'unknown-suite', "test('fixture baseline', () => {});");
    assert.equal(result.status, 1);
    assert.equal(report.exitCode, result.status);
    assert.equal(report.state, 'failed');
    assert.equal(report.gateScope, 'development');
    assert.equal(report.requestedSuite, 'unknown-suite');
    assert.deepEqual(report.checks, []);
    assert.match(report.error, /Unknown or not implemented suite: unknown-suite/);
    assert.equal(result.stderr.trim(), report.error);
});

test('AP13.06 a passing native summary without the shared-volume case fails Host evidence admission', (t) => {
    const names = syntheticHostCases.filter(name =>
        name !== 'F06 ownership two roots reserve one physical volume without allocating fixture bytes');
    const { result, report } = runGate(t, 'host', "throw new Error('source must not run');",
        { hostReport: syntheticHostReport(names) });
    assert.equal(result.status, 1);
    assert.equal(report.state, 'failed');
    assert.match(report.error, /Isolated Host evidence missing for AP13\.06\/shared-capacity-reservation/);
    assert.ok(report.pending.some(({ suite }: { suite: string }) => suite === 'host'));
});

test('AP02.07 a complete passing synthetic Host report remains blocked for public execution', (t) => {
    const { result, report } = runGate(t, 'host', "throw new Error('source must not run');",
        { hostReport: syntheticHostReport() });
    assert.equal(result.status, 1);
    assert.equal(report.exitCode, result.status);
    assert.equal(report.state, 'blocked', report.error);
    assert.equal(report.host.state, 'blocked');
    assert.equal(report.host.foundation.exitCode, 0);
    assert.match(report.error, /Host acceptance blocked; isolated evidence does not establish public execution/);
    assert.deepEqual(report.host.scenarios.map(({ key, state }: { key: string; state: string }) => ({ key, state })), [
        { key: 'AP02.07/single-root-owner-and-shared-authority', state: 'blocked' },
        { key: 'AP12.04/conpty-claims-and-root-drain', state: 'blocked' },
        { key: 'AP05.05/shared-resource-claims', state: 'blocked' },
        { key: 'AP13.06/shared-capacity-reservation', state: 'blocked' },
    ]);
    assert.deepEqual(report.host.blockers.map(({ id }: { id: string }) => id),
        ['fixed-store', 'cross-sid', 'legacy-common-admission', 'public-start']);
    assert.ok(report.pending.some(({ suite }: { suite: string }) => suite === 'host'));
});

test('AP02.07 unknown and obsolete isolated scopes fail synthetic Host evidence admission', (t) => {
    for (const scope of ['isolated-process-ownership-unknown', 'isolated-process-and-ownership-foundation']) {
        const { result, report } = runGate(t, 'host', "throw new Error('source must not run');",
            { hostReport: syntheticHostReport(syntheticHostCases, scope) });
        assert.equal(result.status, 1);
        assert.equal(report.state, 'failed');
        assert.match(report.error, /Isolated Host evidence is incomplete or inconsistent/);
        assert.deepEqual(report.host.scenarios, []);
    }
});

test('AP02.07 readiness execution and full-suite claims fail synthetic isolated Host evidence admission', (t) => {
    for (const claim of ['authority-ready', 'execution-available', 'full-host-suite']) {
        const hostReport = syntheticHostReport();
        if (claim === 'authority-ready') hostReport.authorityReady = true;
        if (claim === 'execution-available') hostReport.checks[0].result!.executionAvailable = true;
        if (claim === 'full-host-suite') hostReport.fullHostSuitePassed = true;
        const { result, report } = runGate(t, 'host', "throw new Error('source must not run');", { hostReport });
        assert.equal(result.status, 1);
        assert.equal(report.state, 'failed');
        assert.match(report.error, /Isolated Host evidence is incomplete or inconsistent/);
        assert.deepEqual(report.host.scenarios, []);
    }
});

test('AP20.01 source admission failure retains the failed test counts and diagnostics', (t) => {
    const { result, report, artifacts } = runGate(t, 'source',
        "test('fixture baseline failure', () => { throw new Error('fixture admission failure'); });");
    assert.equal(result.status, 1);
    assert.equal(report.exitCode, result.status);
    assert.equal(report.state, 'failed');
    assert.equal(report.checks.length, 1);
    assert.equal(report.checks[0].file, baseline);
    assert.equal(report.checks[0].exitCode, 1);
    assert.equal(report.checks[0].state, 'failed');
    assert.deepEqual(report.checks[0].counts, { total: 1, passed: 0, failed: 1, cancelled: 0, skipped: 0, todo: 0 });
    assert.equal(report.error, report.checks[0].error);
    assert.match(readFileSync(join(artifacts, 'source-baseline.tap'), 'utf8'), /fixture admission failure/);
});

test('AP20.01 source admission with every test skipped fails the gate', (t) => {
    const { result, report } = runGate(t, 'source', "test('fixture skipped baseline', { skip: true }, () => {});");
    assert.equal(result.status, 1);
    assert.equal(report.state, 'failed');
    assert.equal(report.checks.length, 1);
    assert.equal(report.checks[0].exitCode, 0);
    assert.equal(report.checks[0].state, 'failed');
    assert.deepEqual(report.checks[0].counts, { total: 1, passed: 0, failed: 0, cancelled: 0, skipped: 1, todo: 0 });
});

test('AP20.02 absent catalog lock records a blocked source suite after successful admission', (t) => {
    const { result, report } = runGate(t, 'source', "test('fixture baseline', () => {});");
    assert.equal(result.status, 1);
    assert.equal(report.exitCode, result.status);
    assert.equal(report.state, 'blocked');
    assert.match(report.error, /without the licensed Pi catalog lock/);
    assert.equal(result.stderr.trim(), report.error);
    assert.deepEqual(report.checks, [
        { file: baseline, state: 'passed', exitCode: 0,
            counts: { total: 1, passed: 1, failed: 0, cancelled: 0, skipped: 0, todo: 0 }, error: null, tap: 'source-baseline.tap' },
        { file: publishedCatalog, state: 'not-run', exitCode: null, counts: null },
        { file: compatibility, state: 'not-run', exitCode: null, counts: null },
    ]);
    assert.ok(report.pending.some(({ suite }: { suite: string }) => suite === 'source'));
});

test('AP20.01 published catalog test failure prevents the SDK build and retains its TAP', (t) => {
    const { result, report, artifacts } = runGate(t, 'source', "test('fixture baseline', () => {});", {
        catalogTest: "test('fixture catalog failure', () => { throw new Error('fixture hydration failure'); });",
    });
    assert.equal(result.status, 1);
    assert.equal(report.state, 'failed');
    assert.equal(report.checks[0].state, 'passed');
    const catalog = report.checks[1];
    assert.equal(catalog.file, publishedCatalog);
    assert.equal(catalog.state, 'failed');
    assert.equal(catalog.exitCode, 1);
    assert.equal(catalog.error, report.error);
    assert.deepEqual(catalog.counts, { total: 1, passed: 0, failed: 1, cancelled: 0, skipped: 0, todo: 0 });
    assert.match(readFileSync(join(artifacts, catalog.tap), 'utf8'), /fixture hydration failure/);
    assert.deepEqual(report.checks[2], { file: compatibility, state: 'not-run', exitCode: null, counts: null });
    assert.equal(report.buildSteps, undefined);
});

test('AP20.02 executed SDK probe failure records the test exit code and TAP counts', (t) => {
    const { result, report, artifacts } = runGate(t, 'source', "test('fixture baseline', () => {});", {
        sdkTest: "test('fixture SDK failure', () => { throw new Error('fixture compatibility failure'); });",
    });
    assert.equal(result.status, 1);
    assert.equal(report.state, 'failed');
    assert.equal(report.error, 'Fixture SDK probe failed');
    assert.equal(report.checks[1].file, publishedCatalog);
    assert.equal(report.checks[1].state, 'passed');
    const sdk = report.checks[2];
    assert.equal(sdk.file, compatibility);
    assert.equal(sdk.state, 'failed');
    assert.equal(sdk.exitCode, 1);
    assert.equal(sdk.error, report.error);
    assert.deepEqual(sdk.counts, { total: 1, passed: 0, failed: 1, cancelled: 0, skipped: 0, todo: 0 });
    assert.match(readFileSync(join(artifacts, sdk.tap), 'utf8'), /fixture compatibility failure/);
});

test('AP20.02 SDK probe evidence survives a later build failure', (t) => {
    const { result, report } = runGate(t, 'source', "test('fixture baseline', () => {});", { sdkTest: "test('fixture SDK', () => {});" });
    assert.equal(result.status, 1);
    assert.equal(report.state, 'failed');
    assert.equal(report.error, 'Fixture failure after the SDK probe');
    assert.equal(report.checks[2].state, 'passed');
    assert.equal(report.checks[2].exitCode, 0);
    assert.deepEqual(report.checks[2].counts, { total: 1, passed: 1, failed: 0, cancelled: 0, skipped: 0, todo: 0 });
    assert.ok(report.pending.some(({ suite }: { suite: string }) => suite === 'source'));
});
