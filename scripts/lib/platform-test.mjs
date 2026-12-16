import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { lstatSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { buildSource, proposedOutput, testCounts } from './platform-build.mjs';
import { verifyProductLayout, verifyProductPackage } from './product-package.mjs';
import { verifyProductSkillBundle } from './skill-bundle.mjs';
import { validateFullProductRequirements } from './package-requirements.mjs';
import { executePackageScenarios, packageBlockers, packageCoverage, pendingRequirements } from './package-executors.mjs';

const root = fileURLToPath(new URL('../../', import.meta.url));
const sha256 = (bytes) => createHash('sha256').update(bytes).digest('hex');
const baseline = 'tests/platform/runtime/source-baseline.test.ts';
const publishedCatalog = 'tests/platform/runtime/published-catalog.test.ts';
const compatibility = 'tests/platform/runtime/runtime-compatibility.test.ts';
const buildEvidence = 'build-evidence';
const buildSteps = `${buildEvidence}/build-steps.json`;
const sdkTap = `${buildEvidence}/sdk-compatibility.tap`;
const suites = new Map([
    ['source', [baseline, publishedCatalog, compatibility]],
    ['contracts', []],
    ['operations', []],
    ['host-control', ['tests/platform/host/root-drain.test.ts']],
    ['engineering-E01', ['tests/platform/projects/import-relink.test.ts', 'tests/platform/documents/document-lifecycle.test.ts']],
    ['engineering-E02', ['tests/platform/changeset/changeset.test.ts', 'tests/platform/changeset/rename.test.ts', 'tests/platform/changeset/hunks.test.ts']],
    ['engineering-E21', ['tests/platform/files/e21-files.test.ts']],
    ['engineering-E07', ['tests/platform/tasks/repair.test.ts']],
    ['engineering-E11', ['tests/platform/flash/esp32.test.ts']],
    ['build', ['tests/platform/build/build-plan.test.ts', 'tests/platform/build/switch-and-attestation.test.ts', 'tests/platform/build/validation-evidence.test.ts', 'tests/platform/build/adapters.test.ts', 'tests/platform/build/esp-idf-build.test.ts']],
    ['services-S01', [
        'tests/platform/model-router/protocols.test.ts',
        'tests/platform/model-router/roundtrip.test.ts',
        'tests/platform/model-router/tool-admission.test.ts',
        'tests/platform/model-router/egress-transport.test.ts',
    ]],
    ['services-S04', [
        'tests/platform/model-router/configuration.test.ts',
        'tests/platform/model-router/routing.test.ts',
        'tests/platform/model-router/egress.test.ts',
        'tests/platform/budgets/reservation.test.ts',
        'tests/platform/budgets/relay-policy.test.ts',
    ]],
    ['services-S10', ['tests/platform/orchestration/run-tree.test.ts']],
    ['engineering-E17', [
        'tests/platform/hardware-context/context.test.ts',
        'tests/platform/hardware-context/coverage.test.ts',
        'tests/platform/hardware-context/easyeda-eagle.test.ts',
        'tests/platform/hardware-context/function-patterns.test.ts',
        'tests/platform/hardware-context/gate.test.ts',
        'tests/platform/hardware-context/inspection.test.ts',
        'tests/platform/hardware-context/parse-worker.test.ts',
        'tests/platform/hardware-context/project-schematic.test.ts',
        'tests/platform/hardware-context/projection.test.ts',
        'tests/platform/hardware-context/review-store.test.ts',
        'tests/platform/hardware-context/review.test.ts',
        'tests/platform/hardware-context/schematic-context.test.ts',
        'tests/platform/hardware-context/schematic-netlist-comparison.test.ts',
        'tests/platform/hardware-context/schematic-routing.test.ts',
        'tests/platform/hardware-context/source-manifest.test.ts',
        'tests/platform/hardware-context/source-store.test.ts',
        'tests/platform/hardware-context/sources.test.ts',
        'tests/platform/hardware-context/symbol-mapping.test.ts',
        'tests/platform/embedded-tools/kicad-netlist.test.ts',
        'tests/platform/embedded-tools/verify-kicad.test.mjs',
    ]],
    ['engineering-E19', [
        'tests/platform/embedded-tools/yocto.test.ts',
        'tests/platform/embedded-tools/buildroot.test.ts',
        'tests/platform/linux-executor/inspect.test.ts',
        'tests/platform/linux-executor/runs.test.ts',
        'tests/platform/linux-executor/e19-a1.test.ts',
        'tests/platform/executors/bridge.test.ts',
    ]],
    ['desktop', [
        'tests/platform/desktop/dependency-lock.test.ts',
        'tests/platform/desktop/runtime-pins.test.ts',
        'tests/platform/desktop/bridge-isolation.test.ts',
        'tests/platform/desktop/host-connection.test.ts',
        'tests/platform/desktop/host-summary.test.ts',
        'tests/platform/desktop/start-screen.test.ts',
        'tests/platform/desktop/untrusted-content.test.ts',
        'tests/platform/desktop/selection-identity.test.ts',
        'tests/platform/desktop/draft-persistence.test.ts',
        'tests/platform/desktop/model-config.test.ts',
        'tests/platform/desktop/panel-compatibility.test.ts',
        'tests/platform/desktop/brand-help.test.ts',
        'tests/platform/desktop/about.test.ts',
        'tests/platform/desktop/modes.test.ts',
        'tests/platform/desktop/workbench-journeys.test.ts',
        'tests/platform/desktop/action-availability.test.ts',
        'tests/platform/desktop/binding-outcomes.test.ts',
    ]],
    ['embedded-tools', [
        'tests/platform/embedded-tools/elf.test.ts',
        'tests/platform/embedded-tools/intel-hex.test.ts',
        'tests/platform/embedded-tools/inspect.test.ts',
        'tests/platform/embedded-tools/yocto.test.ts',
        'tests/platform/embedded-tools/buildroot.test.ts',
        'tests/platform/embedded-tools/kicad-netlist.test.ts',
        'tests/platform/embedded-tools/verify-kicad.test.mjs',
        'tests/platform/embedded-tools/check-usb-serial.test.mjs',
        'tests/platform/embedded-tools/build-diagnostics.test.ts',
        'tests/platform/hardware-context/sources.test.ts',
        'tests/platform/hardware-context/context.test.ts',
        'tests/platform/hardware-context/projection.test.ts',
        'tests/platform/hardware-context/review.test.ts',
        'tests/platform/hardware-context/gate.test.ts',
        'tests/platform/hardware-context/coverage.test.ts',
        'tests/platform/hardware-context/source-store.test.ts',
        'tests/platform/hardware-context/review-store.test.ts',
        'tests/platform/hardware-context/parse-worker.test.ts',
        'tests/platform/hardware-context/schematic-routing.test.ts',
        'tests/platform/hardware-context/symbol-mapping.test.ts',
        'tests/platform/hardware-context/project-schematic.test.ts',
        'tests/platform/hardware-context/source-manifest.test.ts',
        'tests/platform/hardware-context/inspection.test.ts',
        'tests/platform/hardware-context/schematic-context.test.ts',
        'tests/platform/hardware-context/function-patterns.test.ts',
        'tests/platform/hardware-context/schematic-netlist-comparison.test.ts',
        'tests/platform/hardware-context/easyeda-eagle.test.ts',
        'tests/platform/linux-executor/inspect.test.ts',
        'tests/platform/linux-executor/runs.test.ts',
        'tests/platform/linux-executor/e19-a1.test.ts',
        'tests/platform/executors/bridge.test.ts',
        'tests/platform/executors/pool.test.ts',
        'tests/platform/executors/completion.test.ts',
    ]],
    ['commands-cli', [
        'tests/platform/commands/parser.test.ts',
        'tests/platform/commands/help.test.ts',
        'tests/platform/commands/preview.test.ts',
        'tests/platform/commands/availability.test.ts',
        'tests/platform/commands/compatibility.test.ts',
        'tests/platform/cli/onboarding.test.ts',
        'tests/platform/cli/esp-idf.test.ts',
        'tests/platform/cli/terminal.test.ts',
        'tests/platform/cli/output.test.ts',
        'tests/platform/cli/hardware-inspect.test.ts',
        'tests/platform/cli/hardware-inspect-failures.test.ts',
        'apps/cli/test/home-theme.test.mjs',
        'apps/cli/test/hardware-formats.test.mjs',
        'apps/cli/test/command-help.test.mjs',
        'apps/cli/test/notices.test.mjs',
        'tests/platform/cli/product-runtime.test.ts',
        'tests/platform/cli/setup.test.ts',
        'tests/platform/cli/skills.test.ts',
        'tests/platform/cli/host-launcher.test.ts',
    ]],
    ['sessions', [
        'tests/platform/sessions/input-admission.test.ts',
        'tests/platform/sessions/receipt-identity.test.ts',
        'tests/platform/sessions/reconnect.test.ts',
        'tests/platform/sessions/recovery.test.ts',
        'tests/platform/sessions/history.test.ts',
        'tests/platform/sessions/runtime-events.test.ts',
        'tests/platform/sessions/shutdown.test.ts',
        'tests/platform/sessions/terminal-tail.test.ts',
        'tests/platform/terminals/reconnect.test.ts',
        'tests/platform/terminals/service.test.ts',
        'tests/platform/terminals/input.test.ts',
    ]],
    ['orchestration', [
        'tests/platform/orchestration/run-tree.test.ts',
    ]],
    ['context-egress', [
        'tests/platform/runtime/context.test.ts',
        'tests/platform/egress/dispatch.test.ts',
        'tests/platform/budgets/reservation.test.ts',
        'tests/platform/budgets/relay-policy.test.ts',
        'tests/platform/model-router/credentials.test.ts',
        'tests/platform/model-router/configuration.test.ts',
        'tests/platform/model-router/egress.test.ts',
        'tests/platform/model-router/routing.test.ts',
    ]],
    ['runtime', [
        'tests/platform/runtime/session.test.ts',
        'tests/platform/runtime/session-host.test.ts',
        'tests/platform/runtime/workbench-workspace.test.ts',
        'tests/platform/runtime/read-tool.test.ts',
        'tests/platform/runtime/prompt.test.ts',
        'tests/platform/runtime/modes.test.ts',
        'tests/platform/runtime/model-requests.test.ts',
        'tests/platform/runtime/model-context-sections.test.ts',
        'tests/platform/runtime/tool-admission.test.ts',
        'tests/platform/sessions/modes.test.ts',
        'tests/platform/prompts/system.test.ts',
        'tests/platform/prompts/composition.test.ts',
        'tests/platform/prompts/runtime-context-versions.test.ts',
        'tests/platform/prompts/profile.test.ts',
        'tests/platform/runtime/history-boundary.test.ts',
        'tests/platform/runtime/sdk-locator.test.ts',
    ]],
    ['data-lifecycle', [
        'tests/platform/storage/capacity.test.ts',
        'tests/platform/storage/maintenance-runtime.test.mjs',
        'tests/platform/backup/recovery.test.ts',
        'tests/platform/backup/pi-session.test.ts',
    ]],
    ['distribution', [
        'tests/platform/package/workspace-runtime.test.mjs',
        'tests/platform/package/skill-bundle.test.mjs',
        'tests/platform/package/verifier.test.mjs',
        'tests/platform/package/manifest.test.ts',
        'tests/platform/package/product-identity.test.mjs',
        'tests/platform/release/full-product.test.ts',
        'tests/platform/release/package-executors.test.mjs',
        'tests/platform/release/package-hardware.test.mjs',
        'tests/platform/release/package-relocation.test.mjs',
        'tests/platform/release/package-commands.test.mjs',
        'tests/platform/release/package-runtime.test.mjs',
        'tests/platform/release/package-source.test.mjs',
        'tests/platform/release/package-contracts.test.mjs',
        'tests/platform/release/package-workspace.test.mjs',
        'tests/platform/release/package-prompt.test.mjs',
        'tests/platform/release/package-service.test.mjs',
        'tests/platform/release/package-backup.test.mjs',
        'tests/platform/release/package-resume.test.mjs',
        'tests/platform/release/package-legacy.test.mjs',
        'tests/platform/release/package-desktop.test.mjs',
        'tests/platform/release/package-offline.test.mjs',
        'tests/platform/release/package-f03.test.mjs',
        'tests/platform/release/package-cli-status.test.mjs',
        'tests/platform/release/package-project.test.mjs',
        'tests/platform/release/package-operations.test.mjs',
        'tests/platform/package/maintenance.test.ts',
        'tests/platform/runtime/gate-report.test.ts',
    ]],
]);

function verifyProduct(path, expected) {
    const receipt = verifyProductPackage(path, expected);
    return { directory: receipt.directory, digest: receipt.manifestDigest, consumed: false };
}

// These checks read the exact requested bytes. They cannot clear a pending
// runtime scenario, even when the package and every bundled license match.
function inspectReleasePackage({ directory, digest }, requirements) {
    const probes = [ ['product-layout', () => ({ files: verifyProductLayout(directory, digest).files.length })] ];
    if (requirements.some(row => row.owner === 'F13' && row.suite === 'package' && row.evidencePhase === 'pre-publication' &&
        row.scenarios['AP25.04']?.includes('builtin-skill-package-provenance'))) {
        probes.push(['builtin-skill-package-provenance', () => {
            const result = verifyProductSkillBundle(directory, digest, root);
            return { manifestSha256: result.manifestSha256, skills: result.skills.map(({ id, version, sha256 }) => ({ id, version, sha256 })) };
        }]);
    }
    return probes.map(([name, probe]) => {
        const item = { name, kind: 'static', packageManifestDigest: digest };
        try { return { ...item, state: 'passed', evidence: probe() }; }
        catch (error) { return { ...item, state: 'failed', error: error.message }; }
    });
}

function runSourceCheck(artifactDirectory, { file, tap, name, timeout, expected }) {
    const child = spawnSync(process.execPath, ['--test', '--test-reporter=tap', join(root, file)], {
        cwd: root, encoding: 'utf8', timeout, maxBuffer: 1024 * 1024, windowsHide: true,
    });
    const stdout = child.stdout ?? '';
    writeFileSync(join(artifactDirectory, tap), stdout + (child.stderr ?? ''), { flag: 'wx' });
    let counts = null;
    try { counts = testCounts(stdout); } catch { /* A crash before the summary is still a failed check. */ }
    const passed = child.status === 0 && counts !== null && counts.total === counts.passed &&
        (expected === undefined || (counts.total === expected && counts.passed === expected));
    return { file, state: passed ? 'passed' : 'failed', exitCode: child.status, counts, tap,
        error: passed ? null : child.error?.message ?? `${name} did not pass every discovered test` };
}

function checkSdkAttempt(artifactDirectory) {
    const stepsPath = join(artifactDirectory, buildSteps);
    if (!lstatSync(stepsPath, { throwIfNoEntry: false })?.isFile()) return null;
    const evidence = JSON.parse(readFileSync(stepsPath, 'utf8'));
    if (evidence.schemaVersion !== 1 || !Array.isArray(evidence.steps)) throw new Error('Invalid build steps evidence');
    const step = evidence.steps.find(({ name }) => name === 'sdk-compatibility');
    if (!step) return null;

    let counts = null;
    try { counts = testCounts(readFileSync(join(artifactDirectory, sdkTap), 'utf8')); } catch { /* An interrupted run may lack a TAP summary. */ }
    const passed = step.state === 'passed' && step.exitCode === 0 && counts !== null && counts.total === counts.passed;
    return { state: passed ? 'passed' : 'failed', exitCode: step.exitCode, counts, tap: sdkTap,
        error: passed ? null : step.error ?? 'SDK compatibility did not pass every discovered test' };
}

const { values } = parseArgs({ options: Object.fromEntries([
    'suite', 'scope', 'artifacts', 'package-directory', 'package-digest', 'source-directory',
].map(name => [name, { type: 'string' }])) });
const artifactDir = proposedOutput(values.artifacts);
mkdirSync(artifactDir, { recursive: true });
const report = { schemaVersion: 1, gateScope: values.scope, requestedSuite: values.suite, state: 'failed', exitCode: 1,
    requirementsSha256: null, requirements: [], registeredSuites: [...suites.keys()], missingSuites: [],
    sourcePinSha256: null, package: null, checks: [], pending: [], error: null };

try {
    if (!['development', 'foundation', 'full-product'].includes(values.scope)) throw new Error('Unknown platform gate scope');
    const bytes = readFileSync(join(root, 'tests/platform/gate-requirements.json'));
    report.requirementsSha256 = sha256(bytes);
    report.sourcePinSha256 = sha256(readFileSync(join(root, 'runtime/pi-upstream.json')));
    const requirements = JSON.parse(bytes);
    if (requirements?.schemaVersion !== 1 || !Array.isArray(requirements.foundation) || requirements.foundation.length === 0) {
        throw new Error('Invalid foundation requirements');
    }
    validateFullProductRequirements(root, requirements.fullProduct, requirements.foundation);
    report.requirements = values.scope === 'full-product' ? requirements.fullProduct?.requirements ?? [] : requirements.foundation;
    const requiredSuites = [...new Set(report.requirements.map(({ suite }) => suite))];
    report.missingSuites = requiredSuites.filter(suite => !suites.has(suite));
    // The original fields describe development suite registration only. Static
    // package probes cannot execute any of the required scenarios on a candidate.
    report.developmentSuites = { registered: report.registeredSuites, missing: report.missingSuites };
    if (values.scope !== 'development') report.packageExecutors = packageCoverage(report.requirements);
    report.pending = [...report.requirements];
    if (values.scope !== 'development' && values.suite !== 'all') throw new Error('Release gate scopes require -Suite all');
    if (values['package-directory'] || values['package-digest'] || values.scope !== 'development') {
        report.package = verifyProduct(values['package-directory'], values['package-digest']);
    }
    if (values.scope === 'full-product' && report.requirements.length === 0) {
        throw new Error('Full-product coverage requirements are not registered by S16');
    }
    if (values.scope !== 'development') {
        if (values['source-directory']) report.package.sourceDirectory = values['source-directory'];
        report.packageChecks = inspectReleasePackage(report.package, report.requirements);
        const failures = report.packageChecks.filter(check => check.state === 'failed');
        report.packageRuns = failures.length ? [] : executePackageScenarios(report.package, report.requirements, root);
        report.package.consumed = report.packageRuns.length > 0;
        report.pending = pendingRequirements(report.requirements, report.packageRuns, report.package.digest);
        report.pendingScenarios = Object.fromEntries(['pre-publication', 'post-publication'].map(phase => [phase,
            report.pending.filter(row => row.evidencePhase === phase).reduce((count, row) => count + Object.values(row.scenarios).flat().length, 0)]));
        const failedRun = report.packageRuns.find(run => run.state === 'failed');
        const blockers = [];
        if (failures.length) blockers.push('Product package check failed: ' + failures[0].error);
        if (failedRun) blockers.push(failedRun.key + ': ' + failedRun.error);
        blockers.push(...packageBlockers(report));
        if (blockers.length) throw new Error(blockers.join('. '));
    } else await runDevelopment();
    report.state = 'passed';
    report.exitCode = 0;
} catch (error) {
    report.error = error.message;
    console.error(report.error);
} finally {
    writeFileSync(join(artifactDir, 'gate-report.json'), JSON.stringify(report, null, 2) + '\n', { flag: 'wx' });
    console.log(join(artifactDir, 'gate-report.json'));
    process.exitCode = report.exitCode;
}

async function runDevelopment() {
    if (report.package) throw new Error('Product-package execution is not registered in development scope');
    if (values.suite === 'host') {
        const { observeHostFoundation } = await import('./platform-host-admission.mjs');
        const requirement = report.pending.find(({ suite }) => suite === 'host');
        if (!requirement) throw new Error('Required Host acceptance scenarios are missing');
        report.host = observeHostFoundation(root, artifactDir, requirement);
        report.state = report.host.state;
        throw new Error(report.host.error);
    }
    if (values.suite !== 'all' && !suites.has(values.suite)) throw new Error(`Unknown or not implemented suite: ${values.suite}`);
    if (values.suite === 'host-control' || values.suite === 'all') {
        for (const file of suites.get('host-control')) {
            if (!lstatSync(join(root, file), { throwIfNoEntry: false })?.isFile()) throw new Error(`Required Host control test missing: ${file}`);
            const check = runSourceCheck(artifactDir, { file, tap: 'host-root-drain.tap',
                name: 'Authenticated root drain control client', timeout: 120_000 });
            report.checks.push(check);
            if (check.state !== 'passed') throw new Error(check.error);
        }
        report.hostControl = { state: 'passed', scope: 'internal-root-drain-barrier-and-query' };
    }
    for (const [suite, entries, timeout] of [
        ['engineering-E01', [
            ['tests/platform/projects/import-relink.test.ts', 'engineering-e01-projects.tap'],
            ['tests/platform/documents/document-lifecycle.test.ts', 'engineering-e01-documents.tap'],
        ], 120_000],
        ['engineering-E02', [
            ['tests/platform/changeset/changeset.test.ts', 'engineering-e02-changeset.tap'],
            ['tests/platform/changeset/rename.test.ts', 'engineering-e02-rename.tap'],
            ['tests/platform/changeset/hunks.test.ts', 'engineering-e02-hunks.tap'],
        ], 120_000],
        ['engineering-E21', [['tests/platform/files/e21-files.test.ts', 'engineering-e21-files.tap']], 180_000],
        ['engineering-E07', [['tests/platform/tasks/repair.test.ts', 'engineering-e07-repair.tap']], 120_000],
        ['engineering-E11', [['tests/platform/flash/esp32.test.ts', 'engineering-e11-flash.tap']], 120_000],
        ['build', [
            ['tests/platform/build/build-plan.test.ts', 'build-plan.tap'],
            ['tests/platform/build/switch-and-attestation.test.ts', 'build-switch-attestation.tap'],
            ['tests/platform/build/validation-evidence.test.ts', 'build-validation-evidence.tap'],
            ['tests/platform/build/adapters.test.ts', 'build-adapters.tap'],
            ['tests/platform/build/esp-idf-build.test.ts', 'build-esp-idf-build.tap'],
        ], 120_000],
        ['services-S01', null, 120_000],
        ['services-S04', null, 120_000],
        ['services-S10', null, 180_000],
        ['engineering-E17', null, 180_000],
        ['engineering-E19', null, 120_000],
    ]) {
        if (values.suite !== suite && values.suite !== 'all') continue;
        for (const file of suites.get(suite)) {
            if (!lstatSync(join(root, file), { throwIfNoEntry: false })?.isFile()) throw new Error(`Required ${suite} test missing: ${file}`);
        }
        const plan = entries ?? suites.get(suite).map(file => [
            file,
            `${suite}-${file.split('/').pop().replace(/\.test\.(ts|mjs)$/u, '')}.tap`,
        ]);
        for (const [file, tap] of plan) {
            const check = runSourceCheck(artifactDir, { file, tap, name: `${suite} core probes`, timeout });
            report.checks.push(check);
            if (check.state !== 'passed') throw new Error(check.error);
        }
        report[suite] = { state: 'passed' };
    }
    if (values.suite === 'source' || values.suite === 'all') {
    for (const file of suites.get('source')) {
        if (!lstatSync(join(root, file), { throwIfNoEntry: false })?.isFile()) throw new Error(`Required source test missing: ${file}`);
    }
    const sourceCheck = runSourceCheck(artifactDir, {
        file: baseline, tap: 'source-baseline.tap', name: 'Source admission', timeout: 15_000,
    });
    report.checks.push(sourceCheck);
    if (sourceCheck.state !== 'passed') throw new Error(sourceCheck.error);
    const catalogCheck = { file: publishedCatalog, state: 'not-run', exitCode: null, counts: null };
    const sdkCheck = { file: compatibility, state: 'not-run', exitCode: null, counts: null };
    report.checks.push(catalogCheck, sdkCheck);
    if (!lstatSync(join(root, 'runtime/pi-model-data.lock.json'), { throwIfNoEntry: false })?.isFile()) {
        report.state = 'blocked';
        throw new Error('Source suite cannot run the published catalog checks or built SDK probe without the licensed Pi catalog lock');
    }
    Object.assign(catalogCheck, runSourceCheck(artifactDir, {
        file: publishedCatalog, tap: 'published-catalog.tap', name: 'Published catalog', timeout: 90_000,
    }));
    if (catalogCheck.state !== 'passed') throw new Error(catalogCheck.error);
    let build;
    try {
        build = await buildSource(join(artifactDir, 'source'), { evidenceDirectory: join(artifactDir, buildEvidence) });
    } catch (error) {
        try {
            Object.assign(sdkCheck, checkSdkAttempt(artifactDir));
        } catch (evidenceError) {
            report.buildEvidenceError = evidenceError.message;
        }
        throw error;
    } finally {
        if (lstatSync(join(artifactDir, buildSteps), { throwIfNoEntry: false })?.isFile()) report.buildSteps = buildSteps;
    }
    sdkCheck.state = 'passed';
    sdkCheck.exitCode = 0;
    sdkCheck.counts = build.compatibilityTests;
    sdkCheck.tap = sdkTap;
    report.source = { manifest: 'source/source-manifest.json', digest: build.sha256 };
    report.pending = report.pending.filter(({ suite }) => suite !== 'source');
    }
    if (values.suite === 'contracts' || values.suite === 'all') {
        const { runContracts } = await import('./platform-contracts.mjs');
        report.contracts = runContracts(root, join(artifactDir, 'contracts'), report.checks);
        report.pending = report.pending.filter(({ suite }) => suite !== 'contracts');
    }
    if (values.suite === 'operations' || values.suite === 'all') {
        const { runOperations } = await import('./platform-operations.mjs');
        report.operations = runOperations(root, join(artifactDir, 'operations'), report.checks);
        report.pending = report.pending.filter(({ suite }) => suite !== 'operations');
    }
    if (values.suite === 'desktop' || values.suite === 'all') {
        for (const file of suites.get('desktop')) {
            if (!lstatSync(join(root, file), { throwIfNoEntry: false })?.isFile()) throw new Error(`Required desktop test missing: ${file}`);
        }
        for (const [file, tap] of [
            ['tests/platform/desktop/dependency-lock.test.ts', 'desktop-dependency-lock.tap'],
            ['tests/platform/desktop/runtime-pins.test.ts', 'desktop-runtime-pins.tap'],
            ['tests/platform/desktop/bridge-isolation.test.ts', 'desktop-bridge-isolation.tap'],
            ['tests/platform/desktop/host-connection.test.ts', 'desktop-host-connection.tap'],
            ['tests/platform/desktop/host-summary.test.ts', 'desktop-host-summary.tap'],
            ['tests/platform/desktop/start-screen.test.ts', 'desktop-start-screen.tap'],
            ['tests/platform/desktop/untrusted-content.test.ts', 'desktop-untrusted-content.tap'],
            ['tests/platform/desktop/selection-identity.test.ts', 'desktop-selection-identity.tap'],
            ['tests/platform/desktop/draft-persistence.test.ts', 'desktop-draft-persistence.tap'],
            ['tests/platform/desktop/model-config.test.ts', 'desktop-model-config.tap'],
            ['tests/platform/desktop/panel-compatibility.test.ts', 'desktop-panel-compatibility.tap'],
            ['tests/platform/desktop/brand-help.test.ts', 'desktop-brand-help.tap'],
            ['tests/platform/desktop/about.test.ts', 'desktop-about.tap'],
            ['tests/platform/desktop/modes.test.ts', 'desktop-modes.tap'],
            ['tests/platform/desktop/workbench-journeys.test.ts', 'desktop-workbench-journeys.tap'],
            ['tests/platform/desktop/action-availability.test.ts', 'desktop-action-availability.tap'],
            ['tests/platform/desktop/binding-outcomes.test.ts', 'desktop-binding-outcomes.tap'],
        ]) {
            const check = runSourceCheck(artifactDir, { file, tap, name: 'Desktop bridge and pin probes', timeout: 30_000 });
            report.checks.push(check);
            if (check.state !== 'passed') throw new Error(check.error);
        }
        const { evaluateWebView2 } = await import('./platform-desktop-pins.mjs');
        const webview2 = evaluateWebView2(root);
        report.desktop = { state: 'passed', webview2, openItems: webview2.state === 'ready' ? [] : [webview2.reason] };
        report.pending = report.pending.filter(({ suite }) => suite !== 'desktop');
    }
    if (values.suite === 'embedded-tools' || values.suite === 'all') {
        for (const file of suites.get('embedded-tools')) {
            if (!lstatSync(join(root, file), { throwIfNoEntry: false })?.isFile()) throw new Error(`Required embedded-tools test missing: ${file}`);
        }
        for (const [file, tap] of [
            ['tests/platform/embedded-tools/elf.test.ts', 'embedded-tools-elf.tap'],
            ['tests/platform/embedded-tools/intel-hex.test.ts', 'embedded-tools-intel-hex.tap'],
            ['tests/platform/embedded-tools/inspect.test.ts', 'embedded-tools-inspect.tap'],
            ['tests/platform/embedded-tools/yocto.test.ts', 'embedded-tools-yocto.tap'],
            ['tests/platform/embedded-tools/buildroot.test.ts', 'embedded-tools-buildroot.tap'],
            ['tests/platform/embedded-tools/kicad-netlist.test.ts', 'embedded-tools-kicad-netlist.tap'],
            ['tests/platform/embedded-tools/verify-kicad.test.mjs', 'embedded-tools-verify-kicad.tap'],
            ['tests/platform/embedded-tools/check-usb-serial.test.mjs', 'embedded-tools-check-usb-serial.tap'],
            ['tests/platform/embedded-tools/build-diagnostics.test.ts', 'embedded-tools-build-diagnostics.tap'],
            ['tests/platform/hardware-context/sources.test.ts', 'hardware-context-sources.tap'],
            ['tests/platform/hardware-context/context.test.ts', 'hardware-context-context.tap'],
            ['tests/platform/hardware-context/projection.test.ts', 'hardware-context-projection.tap'],
            ['tests/platform/hardware-context/review.test.ts', 'hardware-context-review.tap'],
            ['tests/platform/hardware-context/gate.test.ts', 'hardware-context-gate.tap'],
            ['tests/platform/hardware-context/coverage.test.ts', 'hardware-context-coverage.tap'],
            ['tests/platform/hardware-context/source-store.test.ts', 'hardware-context-source-store.tap'],
            ['tests/platform/hardware-context/review-store.test.ts', 'hardware-context-review-store.tap'],
            ['tests/platform/hardware-context/parse-worker.test.ts', 'hardware-context-parse-worker.tap'],
            ['tests/platform/hardware-context/schematic-routing.test.ts', 'hardware-context-schematic-routing.tap'],
            ['tests/platform/hardware-context/symbol-mapping.test.ts', 'hardware-context-symbol-mapping.tap'],
            ['tests/platform/hardware-context/project-schematic.test.ts', 'hardware-context-project-schematic.tap'],
            ['tests/platform/hardware-context/source-manifest.test.ts', 'hardware-context-source-manifest.tap'],
            ['tests/platform/hardware-context/inspection.test.ts', 'hardware-context-inspection.tap'],
            ['tests/platform/hardware-context/schematic-context.test.ts', 'hardware-context-schematic-context.tap'],
            ['tests/platform/hardware-context/function-patterns.test.ts', 'hardware-context-function-patterns.tap'],
            ['tests/platform/hardware-context/schematic-netlist-comparison.test.ts', 'hardware-context-schematic-netlist-comparison.tap'],
            ['tests/platform/hardware-context/easyeda-eagle.test.ts', 'hardware-context-easyeda-eagle.tap'],
            ['tests/platform/executors/pool.test.ts', 'executor-pool.tap'],
            ['tests/platform/executors/completion.test.ts', 'executor-completion.tap'],
        ]) {
            const check = runSourceCheck(artifactDir, {
                file, tap, name: 'Embedded firmware inspection probes', timeout: 30_000,
                expected: file === 'tests/platform/hardware-context/source-store.test.ts' ? 10
                    : file === 'tests/platform/hardware-context/review-store.test.ts' ? 12
                    : undefined,
            });
            report.checks.push(check);
            if (check.state !== 'passed') throw new Error(check.error);
        }
        const executorCheck = runSourceCheck(artifactDir, { file: 'tests/platform/linux-executor/inspect.test.ts', tap: 'linux-executor-inspect.tap', name: 'Linux executor inspect probes', timeout: 30_000 });
        report.checks.push(executorCheck);
        if (executorCheck.state !== 'passed') throw new Error(executorCheck.error);
        const runsCheck = runSourceCheck(artifactDir, { file: 'tests/platform/linux-executor/runs.test.ts', tap: 'linux-executor-runs.tap', name: 'Linux executor run lifecycle probes', timeout: 30_000 });
        report.checks.push(runsCheck);
        if (runsCheck.state !== 'passed') throw new Error(runsCheck.error);
        const bridgeCheck = runSourceCheck(artifactDir, { file: 'tests/platform/executors/bridge.test.ts', tap: 'executor-bridge.tap', name: 'Workspace executor bridge probes', timeout: 30_000 });
        report.checks.push(bridgeCheck);
        if (bridgeCheck.state !== 'passed') throw new Error(bridgeCheck.error);
        const e19FreezeCheck = runSourceCheck(artifactDir, { file: 'tests/platform/linux-executor/e19-a1.test.ts', tap: 'engineering-e19-e19-a1.tap', name: 'engineering-E19 E19-A1 error-sample and dependency-plan freeze', timeout: 30_000 });
        report.checks.push(e19FreezeCheck);
        if (e19FreezeCheck.state !== 'passed') throw new Error(e19FreezeCheck.error);
        report.embeddedTools = { state: 'passed' };
        report.pending = report.pending.filter(({ suite }) => suite !== 'embedded-tools');
    }
    if (values.suite === 'commands-cli' || values.suite === 'all') {
        for (const file of suites.get('commands-cli')) {
            if (!lstatSync(join(root, file), { throwIfNoEntry: false })?.isFile()) throw new Error(`Required commands-cli test missing: ${file}`);
        }
        for (const [file, tap] of [
            ['tests/platform/commands/parser.test.ts', 'commands-parser.tap'],
            ['tests/platform/commands/help.test.ts', 'commands-help.tap'],
            ['tests/platform/commands/preview.test.ts', 'commands-preview.tap'],
            ['tests/platform/commands/availability.test.ts', 'commands-availability.tap'],
            ['tests/platform/commands/compatibility.test.ts', 'commands-compatibility.tap'],
            ['tests/platform/cli/onboarding.test.ts', 'commands-cli-onboarding.tap'],
            ['tests/platform/cli/esp-idf.test.ts', 'commands-cli-esp-idf.tap'],
            ['tests/platform/cli/terminal.test.ts', 'commands-cli-terminal.tap'],
            ['tests/platform/cli/output.test.ts', 'commands-cli-output.tap'],
            ['tests/platform/cli/hardware-inspect.test.ts', 'commands-cli-hardware-inspect.tap'],
            ['tests/platform/cli/hardware-inspect-failures.test.ts', 'commands-cli-hardware-inspect-failures.tap'],
            ['apps/cli/test/home-theme.test.mjs', 'commands-cli-home-theme.tap'],
            ['apps/cli/test/hardware-formats.test.mjs', 'commands-cli-hardware-formats.tap'],
            ['apps/cli/test/command-help.test.mjs', 'commands-cli-command-help.tap'],
            ['apps/cli/test/notices.test.mjs', 'commands-cli-notices.tap'],
            ['tests/platform/cli/product-runtime.test.ts', 'commands-cli-product-runtime.tap'],
            ['tests/platform/cli/setup.test.ts', 'commands-cli-setup.tap'],
            ['tests/platform/cli/skills.test.ts', 'commands-cli-skills.tap'],
            ['tests/platform/cli/host-launcher.test.ts', 'commands-cli-host-launcher.tap'],
        ]) {
            const check = runSourceCheck(artifactDir, { file, tap, name: 'Shared command registry, parser, preview and CLI probes', timeout: 120_000 });
            report.checks.push(check);
            if (check.state !== 'passed') throw new Error(check.error);
        }
        report.commandsCli = { state: 'passed' };
        report.pending = report.pending.filter(({ suite }) => suite !== 'commands-cli');
    }
    if (values.suite === 'sessions' || values.suite === 'all') {
        for (const file of suites.get('sessions')) {
            if (!lstatSync(join(root, file), { throwIfNoEntry: false })?.isFile()) throw new Error(`Required sessions test missing: ${file}`);
        }
        for (const [file, tap] of [
            ['tests/platform/sessions/input-admission.test.ts', 'sessions-input-admission.tap'],
            ['tests/platform/sessions/receipt-identity.test.ts', 'sessions-receipt-identity.tap'],
            ['tests/platform/sessions/reconnect.test.ts', 'sessions-reconnect.tap'],
            ['tests/platform/sessions/recovery.test.ts', 'sessions-recovery.tap'],
            ['tests/platform/sessions/history.test.ts', 'sessions-history.tap'],
            ['tests/platform/sessions/runtime-events.test.ts', 'sessions-runtime-events.tap'],
            ['tests/platform/sessions/shutdown.test.ts', 'sessions-shutdown.tap'],
            ['tests/platform/sessions/terminal-tail.test.ts', 'sessions-terminal-tail.tap'],
            ['tests/platform/terminals/reconnect.test.ts', 'sessions-terminal-reconnect.tap'],
            ['tests/platform/terminals/service.test.ts', 'sessions-terminal-service.tap'],
            ['tests/platform/terminals/input.test.ts', 'sessions-terminal-input.tap'],
        ]) {
            const check = runSourceCheck(artifactDir, { file, tap, name: 'Session admission, recovery and terminal watermarks', timeout: 180_000 });
            report.checks.push(check);
            if (check.state !== 'passed') throw new Error(check.error);
        }
        report.sessions = { state: 'passed' };
        report.pending = report.pending.filter(({ suite }) => suite !== 'sessions');
    }
    if (values.suite === 'orchestration' || values.suite === 'all') {
        for (const file of suites.get('orchestration')) {
            if (!lstatSync(join(root, file), { throwIfNoEntry: false })?.isFile()) throw new Error(`Required orchestration test missing: ${file}`);
        }
        for (const [file, tap] of [
            ['tests/platform/orchestration/run-tree.test.ts', 'orchestration-run-tree.tap'],
        ]) {
            const check = runSourceCheck(artifactDir, { file, tap, name: 'Task run tree registration, paging and cancellation', timeout: 180_000 });
            report.checks.push(check);
            if (check.state !== 'passed') throw new Error(check.error);
        }
        report.orchestration = { state: 'passed' };
        report.pending = report.pending.filter(({ suite }) => suite !== 'orchestration');
    }
    if (values.suite === 'context-egress' || values.suite === 'all') {
        for (const file of suites.get('context-egress')) {
            if (!lstatSync(join(root, file), { throwIfNoEntry: false })?.isFile()) throw new Error(`Required context-egress test missing: ${file}`);
        }
        for (const [file, tap] of [
            ['tests/platform/runtime/context.test.ts', 'context-egress-runtime-context.tap'],
            ['tests/platform/egress/dispatch.test.ts', 'context-egress-egress-dispatch.tap'],
            ['tests/platform/budgets/reservation.test.ts', 'context-egress-budgets-reservation.tap'],
            ['tests/platform/model-router/credentials.test.ts', 'context-egress-model-credentials.tap'],
            ['tests/platform/model-router/configuration.test.ts', 'context-egress-model-configuration.tap'],
            ['tests/platform/model-router/egress.test.ts', 'context-egress-model-egress.tap'],
            ['tests/platform/model-router/routing.test.ts', 'context-egress-model-routing.tap'],
        ]) {
            const check = runSourceCheck(artifactDir, { file, tap, name: 'Sealed context, egress dispatch and budget ledger probes', timeout: 120_000 });
            report.checks.push(check);
            if (check.state !== 'passed') throw new Error(check.error);
        }
        report.contextEgress = { state: 'passed' };
        report.pending = report.pending.filter(({ suite }) => suite !== 'context-egress');
    }
    if (values.suite === 'runtime' || values.suite === 'all') {
        for (const file of suites.get('runtime')) {
            if (!lstatSync(join(root, file), { throwIfNoEntry: false })?.isFile()) throw new Error(`Required runtime test missing: ${file}`);
        }
        for (const [file, tap] of [
            ['tests/platform/runtime/model-requests.test.ts', 'runtime-model-requests.tap'],
            ['tests/platform/runtime/model-context-sections.test.ts', 'runtime-model-context-sections.tap'],
            ['tests/platform/runtime/tool-admission.test.ts', 'runtime-tool-admission.tap'],
            ['tests/platform/runtime/modes.test.ts', 'runtime-modes.tap'],
            ['tests/platform/runtime/read-tool.test.ts', 'runtime-read-tool.tap'],
            ['tests/platform/prompts/system.test.ts', 'prompts-system.tap'],
            ['tests/platform/prompts/composition.test.ts', 'prompts-composition.tap'],
            ['tests/platform/prompts/runtime-context-versions.test.ts', 'prompts-runtime-context-versions.tap'],
            ['tests/platform/prompts/profile.test.ts', 'prompts-profile.tap'],
            ['tests/platform/sessions/modes.test.ts', 'sessions-modes.tap'],
            ['tests/platform/runtime/prompt.test.ts', 'runtime-prompt.tap'],
            ['tests/platform/runtime/session.test.ts', 'runtime-session.tap'],
            ['tests/platform/runtime/session-host.test.ts', 'runtime-session-host.tap'],
            ['tests/platform/runtime/workbench-workspace.test.ts', 'runtime-workbench-workspace.tap'],
            ['tests/platform/runtime/history-boundary.test.ts', 'runtime-history-boundary.tap'],
            ['tests/platform/runtime/sdk-locator.test.ts', 'runtime-sdk-locator.tap'],
        ]) {
            const check = runSourceCheck(artifactDir, { file, tap, name: 'Pi runtime session, tool, prompt and mode probes', timeout: 600_000 });
            report.checks.push(check);
            if (check.state !== 'passed') throw new Error(check.error);
        }
        report.runtime = { state: 'passed' };
        report.pending = report.pending.filter(({ suite }) => suite !== 'runtime');
    }
    if (values.suite === 'distribution' || values.suite === 'all') {
        for (const file of suites.get('distribution')) {
            if (!lstatSync(join(root, file), { throwIfNoEntry: false })?.isFile()) throw new Error(`Required distribution test missing: ${file}`);
        }
        for (const [file, tap] of [
            ['tests/platform/package/verifier.test.mjs', 'distribution-product-package.tap'],
            ['tests/platform/package/manifest.test.ts', 'distribution-manifest.tap'],
            ['tests/platform/package/product-identity.test.mjs', 'distribution-identity.tap'],
            ['tests/platform/package/workspace-runtime.test.mjs', 'distribution-workspace-runtime.tap'],
            ['tests/platform/package/skill-bundle.test.mjs', 'distribution-skill-bundle.tap'],
            ['tests/platform/release/full-product.test.ts', 'distribution-product-skills.tap'],
            ['tests/platform/release/package-executors.test.mjs', 'distribution-executors.tap'],
            ['tests/platform/release/package-hardware.test.mjs', 'distribution-package-hardware.tap'],
            ['tests/platform/release/package-relocation.test.mjs', 'distribution-package-relocation.tap'],
            ['tests/platform/release/package-commands.test.mjs', 'distribution-package-commands.tap'],
            ['tests/platform/release/package-runtime.test.mjs', 'distribution-package-runtime.tap'],
            ['tests/platform/release/package-source.test.mjs', 'distribution-package-source.tap'],
            ['tests/platform/release/package-contracts.test.mjs', 'distribution-package-contract.tap'],
            ['tests/platform/release/package-workspace.test.mjs', 'distribution-package-workspace.tap'],
            ['tests/platform/release/package-prompt.test.mjs', 'distribution-package-prompt.tap'],
            ['tests/platform/release/package-service.test.mjs', 'distribution-package-service.tap'],
            ['tests/platform/release/package-backup.test.mjs', 'distribution-package-backup.tap'],
            ['tests/platform/release/package-resume.test.mjs', 'distribution-package-resume.tap'],
            ['tests/platform/release/package-legacy.test.mjs', 'distribution-package-legacy.tap'],
            ['tests/platform/release/package-desktop.test.mjs', 'distribution-package-desktop.tap'],
            ['tests/platform/release/package-offline.test.mjs', 'distribution-package-offline.tap'],
            ['tests/platform/release/package-f03.test.mjs', 'distribution-package-f03.tap'],
            ['tests/platform/release/package-cli-status.test.mjs', 'distribution-package-cli-status.tap'],
            ['tests/platform/release/package-project.test.mjs', 'distribution-package-project.tap'],
            ['tests/platform/release/package-operations.test.mjs', 'distribution-package-operations.tap'],
            ['tests/platform/package/maintenance.test.ts', 'distribution-maintenance.tap'],
            ['tests/platform/runtime/gate-report.test.ts', 'distribution-gate-report.tap'],
        ]) {
            const check = runSourceCheck(artifactDir, { file, tap, name: 'Product package manifest and payload verification', timeout: 120_000 });
            report.checks.push(check);
            if (check.state !== 'passed') throw new Error(check.error);
        }
        report.distribution = { state: 'passed' };
        report.pending = report.pending.filter(({ suite }) => suite !== 'distribution');
    }
    if (values.suite === 'data-lifecycle' || values.suite === 'all') {
        for (const file of suites.get('data-lifecycle')) {
            if (!lstatSync(join(root, file), { throwIfNoEntry: false })?.isFile()) throw new Error(`Required data lifecycle test missing: ${file}`);
        }
        for (const [file, tap] of [
            ['tests/platform/storage/capacity.test.ts', 'storage-capacity.tap'],
            ['tests/platform/storage/maintenance-runtime.test.mjs', 'storage-maintenance-runtime.tap'],
            ['tests/platform/backup/recovery.test.ts', 'backup-recovery.tap'],
            ['tests/platform/backup/pi-session.test.ts', 'backup-pi-session.tap'],
        ]) {
            const check = runSourceCheck(artifactDir, { file, tap, name: 'Capacity, retention and writer backup recovery', timeout: 600_000 });
            report.checks.push(check);
            if (check.state !== 'passed') throw new Error(check.error);
        }
        report.dataLifecycle = { state: 'passed' };
        report.pending = report.pending.filter(({ suite }) => suite !== 'data-lifecycle');
    }
}
