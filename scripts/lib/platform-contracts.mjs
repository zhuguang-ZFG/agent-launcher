import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { lstatSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, isAbsolute, join, resolve } from 'node:path';
import { testCounts } from './platform-build.mjs';

export const contractTests = ['canonical', 'command-availability', 'compatibility', 'envelope',
    'hardware', 'hardware-context', 'hooks', 'host-executor-dispatch', 'input-admission', 'schema-registry', 'session', 'terminal', 'transport', 'firmware-inspect']
    .map(name => `tests/platform/contracts/${name}.test.ts`);
const hash = file => createHash('sha256').update(readFileSync(file)).digest('hex');

export function contractCoverage(root) {
    const directory = join(root, 'tests/platform/contracts');
    function ids(file) {
        const data = JSON.parse(readFileSync(join(directory, file), 'utf8'));
        if (!Array.isArray(data) || data.length === 0 || data.some(row => typeof row.id !== 'string' || row.id.length === 0)) {
            throw new Error('Missing required contract cases: ' + file);
        }
        const names = data.map(row => row.id);
        if (new Set(names).size !== names.length) throw new Error('Duplicate contract case: ' + file);
        return names;
    }
    const fixtureNames = ['commands', 'compatibility', 'data', 'envelopes', 'hooks', 'input', 'session', 'terminal', 'review-regressions', 'terminal-reservation', 'input-sync'];
    const fixtureFiles = readdirSync(join(directory, 'fixtures')).filter(file => file.endsWith('.json')).sort();
    for (const name of fixtureNames) if (!fixtureFiles.includes(name + '.json')) throw new Error('Missing required contract fixtures: ' + name);
    const fixtures = fixtureFiles.flatMap(file => ids('fixtures/' + file));
    if (new Set(fixtures).size !== fixtures.length) throw new Error('Duplicate fixture identity across files');
    const canonical = ids('canonical-vectors.json');
    const scenarios = Object.fromEntries(['compatibility', 'input-admission', 'input-sync', 'session', 'terminal', 'terminal-transfer', 'terminal-settlement'].map(name => [name, ids(`scenarios/${name}.json`)]));
    const required = {
        canonical,
        'command-availability': ['availability binds the exact view and input digests'],
        compatibility: [...scenarios.compatibility, 'upgrade preserves exact status and cancel for in-flight operations'],
        envelope: fixtures,
        hooks: ['hooks bind exact v1 schema closures', 'hooks restrict outcomes by event and state',
            'hooks refuse stale bindings, repeated dispatch and expanded permissions'],
        'firmware-inspect': ['firmware.inspect requires sealed references', 'firmware.inspect constrains static results',
            'firmware.inspect separates ELF and Intel HEX reports', 'firmware.inspect enforces artifact and control limits',
            'firmware.inspect negotiates exact v1 schemas'],
        'hardware-context': [
            'the wire schema accepts the embedded-tools context and coverage projection',
            'the wire schema accepts sheet-scoped schematic pins and their provenance',
            'the schema rejects malformed context and coverage payloads',
            'schema bundle includes the hardware-context file and its sha256 dependency',
        ],
        'host-executor-dispatch': [
            'executor.dispatch contracts accept valid request/result samples',
            'executor.dispatch request mutations are rejected',
            'executor.dispatch result mutations are rejected',
        ],
        hardware: ['hardware catalog contracts accept a source-backed catalog and exact identity',
            'hardware catalog contracts reject unknown fields and missing user-local owner',
            'mixed catalogs containing root-local sources require a matching root and principal owner',
            'target identity domain must carry exactly its matching payload',
            'exact, ambiguous, unresolved, and custom identity states preserve their evidence shape',
            'board identity rejects self-reference and duplicate component identities',
            'catalog entries require provenance and their domain-specific fields',
            'materialized catalog references resolve within the snapshot manifest and matching domains',
            'mixed snapshots still require selected and candidate entries to match the identity domain',
            'materialized provenance compares complete source references',
            'custom-unverified identities require a user-local snapshot',
            'identity canonical projections cannot contradict the selected catalog entry',
            'boards resolve real component identities across independently pinned snapshots',
            'user-local custom components and board identities retain their actual domain',
            'materialized immutable references bind IDs versions and digests at every join',
            'ambiguous and unresolved identities stay bound to their exact catalog',
            'board selected and candidate entries only refer to board domain entries',
            'entry sources must exist in the same snapshot while identities may use verified artifacts',
            'catalog and identity provenance cannot spoof source revisions or digests',
            'alias lifecycle and PLC module provenance preserve complete source references',
            'canonical projections agree while raw observations and additional evidence stay independent',
            'materialized objects and manifests reject inconsistent metadata duplicates and malformed references'],
        'input-admission': [...scenarios['input-admission'], 'late acceptance clears only the matching draft in the same session',
            'two windows fence stale input until the required snapshot watermark'],
        'schema-registry': ['schema digest binds the exact transitive raw files with stable UTF-16 ordering',
            'schema registration rejects unsupported keywords and cyclic references'],
        session: [...scenarios.session, 'accepted and settled only update the tracked operation',
            'the pure reducer advances across an ignored old attempt', 'install at the same epoch keeps retired attempts rejected',
            'receiver validates raw integer identity before projecting authority', 'a newer snapshot can recover at the retired-attempt limit'],
        terminal: [...scenarios.terminal, ...scenarios['terminal-transfer'], ...scenarios['terminal-settlement'], 'a new writer cannot rewind terminal input or resize watermarks'],
        transport: ['protocol frames reject overlong bytes and duplicate keys before dispatch',
            'diagnostics that resemble valid frames stay on the diagnostic channel',
            '32 outstanding requests apply backpressure until a request settles', 'the frame cap counts UTF-8 bytes'],
    };
    return { required, fixtureCount: fixtures.length, canonicalCount: canonical.length,
        scenarioCount: Object.values(scenarios).reduce((sum, cases) => sum + cases.length, 0) };
}

export function verifyContractTap(tap, requiredNames) {
    const counts = testCounts(tap);
    if (counts.total !== counts.passed) throw new Error('Every contract test must execute and pass');
    const names = [...tap.matchAll(/^ok \d+ - (.+)\r?$/gm)].map(match => match[1].trimEnd());
    for (const name of requiredNames) {
        if (names.filter(actual => actual === name).length !== 1) throw new Error('Required contract case did not pass exactly once: ' + name);
    }
    return counts;
}

export function verifyHostSummary(stdout, coverage) {
    const summary = JSON.parse(stdout);
    if (!Number.isSafeInteger(summary.passed) || summary.failed !== 0 || summary.exitCode !== 0 ||
        !['fixtureCount', 'canonicalCount', 'scenarioCount'].every(key => summary[key] === coverage[key]) ||
        summary.passed < coverage.fixtureCount + coverage.canonicalCount + coverage.scenarioCount + 4) {
        throw new Error('Host contract coverage is missing or failed');
    }
    return summary;
}

function sourceIdentity(root) {
    const files = [];
    function walk(path) {
        for (const item of readdirSync(join(root, path), { withFileTypes: true })) {
            if (['bin', 'obj', 'node_modules'].includes(item.name)) continue;
            const name = `${path}/${item.name}`;
            if (item.isDirectory()) walk(name);
            else if (item.isFile()) files.push({ path: name, sha256: hash(join(root, name)) });
            else throw new Error('Linked contract input: ' + name);
        }
    }
    for (const path of ['packages/contracts', 'tests/platform/contracts', 'tests/platform/gates', 'src/AgentLauncher.Host/Protocol', 'tests/AgentLauncher.Host.Protocol.Tests']) walk(path);
    for (const path of ['package.json', 'package-lock.json', 'tsconfig.base.json', 'Directory.Build.props', '.gitattributes',
        'runtime/dotnet-host.json', 'runtime/dependencies.json', 'scripts/test-platform.ps1', 'scripts/prepare-dotnet-host.ps1',
        'scripts/lib/platform-build.mjs', 'scripts/lib/platform-test.mjs', 'scripts/lib/platform-contracts.mjs']) {
        files.push({ path, sha256: hash(join(root, path)) });
    }
    return files.sort((a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0);
}

export function runContracts(root, output, checks) {
    mkdirSync(output, { recursive: true });
    const stage = mkdtempSync(join(realpathSync.native(tmpdir()), 'AgentLauncher-tests-contracts-'));
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR,
        SystemDrive: process.env.SystemDrive, ProgramFiles: process.env.ProgramFiles,
        'ProgramFiles(x86)': process.env['ProgramFiles(x86)'], ProgramW6432: process.env.ProgramW6432,
        ProgramData: stage, ALLUSERSPROFILE: stage,
        PATH: dirname(process.execPath) + ';' + join(process.env.SystemRoot, 'System32'),
        HOME: stage, USERPROFILE: stage, APPDATA: stage, LOCALAPPDATA: stage, TEMP: stage, TMP: stage,
        DOTNET_CLI_HOME: stage, DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE: '1',
        DOTNET_ADD_GLOBAL_TOOLS_TO_PATH: 'false',
        DOTNET_NOLOGO: '1', DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE: '1', MSBUILDDISABLENODEREUSE: '1' };
    const report = { schemaVersion: 1, state: 'running', checks: [], error: null };
    const save = () => writeFileSync(join(output, 'contracts-report.json'), JSON.stringify(report, null, 2) + '\n');
    save();
    function run(name, executable, argv, parse) {
        const child = spawnSync(executable, argv, { cwd: root, env, windowsHide: true, encoding: 'utf8', timeout: 180_000, maxBuffer: 8 * 1024 * 1024 });
        const stdout = child.stdout ?? '';
        const stdoutFile = `${name}.${name.startsWith('test-') ? 'tap' : 'stdout.log'}`;
        const stderrFile = `${name}.stderr.log`;
        writeFileSync(join(output, stdoutFile), stdout, { flag: 'wx' });
        writeFileSync(join(output, stderrFile), child.stderr ?? '', { flag: 'wx' });
        let result = null, error = child.error?.message ?? (child.status === 0 ? null : `Process exited ${child.status}`);
        try { if (parse) result = parse(stdout); } catch (failure) { error ??= failure.message; }
        const check = { file: name, state: error ? 'failed' : 'passed', exitCode: child.status, counts: result,
            command: { executable, executableSha256: hash(executable), argv, cwd: root },
            stdout: `contracts/${stdoutFile}`, stderr: `contracts/${stderrFile}`, error };
        report.checks.push(check);
        checks.push(check);
        save();
        if (error) throw new Error(`${name}: ${error}`);
    }
    try {
        for (const file of contractTests) if (!lstatSync(join(root, file), { throwIfNoEntry: false })?.isFile()) throw new Error(`Missing required contract test: ${file}`);
        const coverage = contractCoverage(root);
        report.coverage = coverage;
        const frozen = sourceIdentity(root);
        writeFileSync(join(output, 'inputs.json'), JSON.stringify(frozen, null, 2) + '\n', { flag: 'wx' });
        const pin = JSON.parse(readFileSync(join(root, 'runtime/dotnet-host.json'), 'utf8'));
        const tools = JSON.parse(readFileSync(join(root, 'runtime/dependencies.json'), 'utf8'));
        if (process.versions.node !== tools.node.version || hash(process.execPath) !== tools.node.executableSha256) throw new Error('Contracts gate requires the pinned Node executable');
        const dotnet = process.env.EMBIT_HOST_DOTNET ?? process.env.CHIPDECK_HOST_DOTNET ?? join(root, 'artifacts', 'toolchains', `dotnet-${pin.sdkVersion}`, 'dotnet.exe');
        if (!isAbsolute(dotnet) || realpathSync.native(dotnet) !== resolve(dotnet) || hash(dotnet) !== pin.executableSha256) throw new Error('Prepare the pinned independent .NET Host SDK first');
        const typescript = join(root, 'node_modules/typescript');
        if (JSON.parse(readFileSync(join(typescript, 'package.json'), 'utf8')).version !== tools.packages.typescript.version) throw new Error('Install the pinned workspace TypeScript first');
        run('typescript-compile', process.execPath, [join(typescript, 'bin/tsc'), '-p', join(root, 'tsconfig.base.json'), '--pretty', 'false']);
        run('dotnet-version', dotnet, ['--version'], value => {
            if (value.trim() !== pin.sdkVersion) throw new Error('Unexpected .NET SDK version');
            return null;
        });
        const restoreConfig = join(stage, 'NuGet.Config');
        writeFileSync(restoreConfig, '<?xml version="1.0" encoding="utf-8"?><configuration><packageSources><clear /></packageSources></configuration>');
        const hostOutput = join(output, 'host');
        run('host-compile', dotnet, ['build', join(root, 'tests/AgentLauncher.Host.Protocol.Tests/AgentLauncher.Host.Protocol.Tests.csproj'),
            '-m:1', '--nologo', '--configuration', 'Release', '--output', hostOutput,
            '-p:RestoreConfigFile=' + restoreConfig, '-p:UseSharedCompilation=false', '-nodeReuse:false']);
        for (const file of contractTests) {
            const name = file.split('/').at(-1).replace('.test.ts', '');
            run('test-' + name, process.execPath, ['--test', '--test-reporter=tap', join(root, file)],
                tap => verifyContractTap(tap, coverage.required[name]));
        }
        run('test-gate', process.execPath, ['--test', '--test-reporter=tap', join(root, 'tests/platform/gates/contracts.test.mjs')],
            tap => verifyContractTap(tap, ['empty Node test files cannot satisfy a required contract suite',
                'Host coverage must reconcile every loaded corpus category']));
        run('host-tests', dotnet, [join(hostOutput, 'AgentLauncher.Host.Protocol.Tests.dll'), root],
            stdout => verifyHostSummary(stdout, coverage));
        if (JSON.stringify(sourceIdentity(root)) !== JSON.stringify(frozen)) throw new Error('Contract source or fixtures changed during the gate');
        report.inputsSha256 = hash(join(output, 'inputs.json'));
        report.state = 'passed';
        save();
        return { report: 'contracts/contracts-report.json', sha256: hash(join(output, 'contracts-report.json')) };
    } catch (error) {
        report.state = 'failed';
        report.error = error.message;
        save();
        throw error;
    } finally {
        if (realpathSync.native(stage) !== stage || dirname(stage) !== realpathSync.native(tmpdir())) throw new Error('Unexpected contract scratch directory identity');
        rmSync(stage, { recursive: true, force: true });
    }
}
