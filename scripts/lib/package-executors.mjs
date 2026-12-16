import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, relative } from 'node:path';
import { verifyProductLayout } from './product-package.mjs';
import { verifyProductSkillBundle } from './skill-bundle.mjs';
import { executeKiCad } from './package-hardware.mjs';
import { executeRelocation, relocateExecutors } from './package-relocation.mjs';
import { legacyExecutors } from './package-legacy.mjs';
import { resumeExecutors } from './package-resume.mjs';
import { backupExecutors } from './package-backup.mjs';
import { partialDesktopExecutors } from './package-desktop.mjs';
import { partialOfflineExecutors } from './package-offline.mjs';
import { executeGateRejections } from './package-requirements.mjs';
import { executeRuntimeTurn, executeRuntimeCancel } from './package-runtime.mjs';
import { executeCommandRegistry, executeCommandHelp } from './package-commands.mjs';
import { executeSourceIdentity, executeSourceEvidence } from './package-source.mjs';
import { contractExecutors } from './package-contracts.mjs';
import { projectExecutors, extraProjectExecutors } from './package-project.mjs';
import { operationExecutors } from './package-operations.mjs';
import { sourceExecutors } from './package-f03.mjs';
import { cliStatusExecutors } from './package-cli-status.mjs';
import { workspaceExecutors } from './package-workspace.mjs';
import { promptExecutors } from './package-prompt.mjs';
import { serviceExecutors } from './package-service.mjs';

// Local probes cannot settle requirements that also depend on external machines or OS events.
const partialExecutors = new Map([
    ...resumeExecutors, ...backupExecutors, ...partialDesktopExecutors, ...extraProjectExecutors, ...partialOfflineExecutors,
]);
const executors = new Map([
    ...relocateExecutors, ...legacyExecutors,
    ...sourceExecutors, ...cliStatusExecutors, ...workspaceExecutors,
    ...promptExecutors, ...serviceExecutors,
    ['pre-publication/contracts/F04/AP02.02/envelope-and-settlement', contractExecutors['envelope-and-settlement']],
    ['pre-publication/contracts/F04/AP02.03/event-reset', contractExecutors['event-reset']],
    ['pre-publication/contracts/F04/AP02.05/operation-identity', contractExecutors['operation-identity']],
    ['pre-publication/contracts/F04/AP02.06/cursor-order', contractExecutors['cursor-order']],
    ['pre-publication/contracts/F04/AP02.07/authority-identity', contractExecutors['authority-identity']],
    ['pre-publication/contracts/F04/AP02.08/context-admission', contractExecutors['context-admission']],
    ['pre-publication/contracts/F04/AP12.04/terminal-identity', contractExecutors['terminal-identity']],
    ['pre-publication/contracts/F04/AP22.02/protocol-rejection', contractExecutors['protocol-rejection']],
    ['pre-publication/contracts/F04/AP22.02/firmware-inspect-schema-negotiation', contractExecutors['firmware-inspect-schema-negotiation']],
    ['pre-publication/engineering-E17/E17/AP08.01/cross-sheet-project-source-identity', projectExecutors['cross-sheet-project-source-identity']],
    ['pre-publication/operations/F05/AP02.05/journal-recovery-and-no-replay', operationExecutors['journal-recovery-and-no-replay']],
    ['pre-publication/operations/F05/AP16.02/unknown-operation-recovery', operationExecutors['unknown-operation-recovery']],
    ['pre-publication/operations/F05/AP16.03/duplicate-side-effect-denied', operationExecutors['duplicate-side-effect-denied']],
    ['pre-publication/operations/F05/AP19.06/revocation-before-dispatch', operationExecutors['revocation-before-dispatch']],
    ['pre-publication/services-S16/S16/AP13.01/reject-substituted-package-and-missing-tests', executeGateRejections],
    ['pre-publication/runtime/F09/AP02.01/local-pi-sdk-turn', executeRuntimeTurn],
    ['pre-publication/runtime/F09/AP02.03/real-sdk-cancel', executeRuntimeCancel],
    ['pre-publication/commands-cli/F11/AP25.01/registry-and-admission', executeCommandRegistry],
    ['pre-publication/commands-cli/F11/AP25.02/command-help-and-input', executeCommandHelp],
    ['pre-publication/package/F13/AP20.01/published-source-identity', executeSourceIdentity],
    ['pre-publication/package/F13/AP20.04/package-source-evidence', executeSourceEvidence],
    ['pre-publication/package/F13/AP20.02/complete-product-relocation', executeRelocation],
    ['pre-publication/package/F13/AP25.04/builtin-skill-package-provenance', executeSkills],
    ['pre-publication/engineering-E17/E17/AP08.01/kicad-schematic-netlist-and-pin-mapping', executeKiCad],
]);

function requiredScenarios(rows) {
    return rows.flatMap(({ suite, owner, evidencePhase, scenarios }) => Object.entries(scenarios).flatMap(([ap, names]) =>
        names.map(name => ({ suite, key: [evidencePhase, suite, owner, ap, name].join('/') }))));
}

export function packageCoverage(rows) {
    const required = requiredScenarios(rows);
    const registered = [], missing = [], partial = [];
    for (const suite of new Set(required.map(item => item.suite))) {
        const keys = required.filter(item => item.suite === suite);
        const available = keys.filter(item => typeof executors.get(item.key) === 'function');
        if (available.length === keys.length) registered.push(suite);
        else if (available.length || keys.some(item => partialExecutors.has(item.key))) partial.push(suite);
        else missing.push(suite);
    }
    return { registered, partial, missing, scenarios: required.filter(item => typeof executors.get(item.key) === 'function').map(item => item.key) };
}

function requireReceipt(condition, message) {
    if (!condition) throw new Error(message);
}

export function packageBlockers({ pendingScenarios, missingSuites }) {
    const blockers = [];
    const pre = pendingScenarios['pre-publication'];
    const post = pendingScenarios['post-publication'];
    if (pre) blockers.push('Pending exact-package scenarios: ' + pre);
    if (post) blockers.push('Pending post-publication scenarios: ' + post);
    if (missingSuites.length) blockers.push('Development: Required suites are not registered: ' + missingSuites.join(', '));
    return blockers;
}

function hasEvidence(value) {
    return value !== null && typeof value === 'object' && typeof value.then !== 'function' && Object.keys(value).length > 0;
}

export function pendingRequirements(rows, results, digest) {
    const passed = new Set(results.filter(item => item.state === 'passed' && item.packageManifestDigest === digest &&
        executors.has(item.key) && hasEvidence(item.evidence) && results.filter(other => other.key === item.key).length === 1).map(item => item.key));
    return rows.flatMap(row => {
        const scenarios = {};
        for (const [ap, names] of Object.entries(row.scenarios)) {
            const pending = names.filter(name => !passed.has([row.evidencePhase, row.suite, row.owner, ap, name].join('/')));
            if (pending.length) scenarios[ap] = pending;
        }
        return Object.keys(scenarios).length ? [{ ...row, scenarios }] : [];
    });
}

// The CLI component can also run this probe before product assembly, without settling gate rows.
export function probeSkillCli(directory, expected, version) {
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 离线 CLI '));
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '',
        HOME: cwd, USERPROFILE: cwd, TEMP: cwd, TMP: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming'),
        EMBIT_CLI_STATE_DIR: join(cwd, 'state'), EMBIT_CODING_AGENT_DIR: join(cwd, 'agent'), EMBIT_SESSION_DIR: join(cwd, 'sessions') };
    const calls = [];
    function run(args) {
        const child = spawnSync(join(directory, 'runtime/node.exe'), [join(directory, 'app/bin/embit.mjs'), ...args], {
            cwd, env, encoding: 'utf8', timeout: 20_000, windowsHide: true, maxBuffer: 1024 * 1024,
        });
        requireReceipt(!child.error && child.status === 0, 'Packaged CLI failed at call ' + (calls.length + 1) + ' (' + (child.error?.code ?? child.status) + ')');
        calls.push({ args, exitCode: child.status, stdoutSha256: createHash('sha256').update(child.stdout).digest('hex') });
        return child.stdout.trim();
    }
    function skill(...args) {
        const output = run(['command', 'extension.skill', '--action', ...args, '--json']);
        let receipt;
        try { receipt = JSON.parse(output); } catch { throw new Error('Invalid CLI JSON'); }
        requireReceipt(receipt?.state === 'completed' && receipt.data, 'Skill command did not complete');
        return receipt.data;
    }
    function check(actual, wanted) {
        requireReceipt(actual?.source === 'bundled' && actual.error == null &&
            ['id', 'version', 'bytes', 'sha256'].every(key => actual[key] === wanted[key]) &&
            ['spdx', 'copyright', 'licensePath', 'noticePath'].every(key => actual.license?.[key] === wanted.license[key]),
            'Skill provenance mismatch for ' + wanted.id);
    }
    try {
        for (const folder of [env.LOCALAPPDATA, env.APPDATA, env.EMBIT_CODING_AGENT_DIR]) mkdirSync(folder);
        const identity = run(['--version']);
        requireReceipt(identity.split(/\s+/u).slice(0, 2).join(' ') === 'embit ' + version, 'CLI version mismatch');
        const list = skill('list');
        requireReceipt(typeof list.bundledRoot === 'string' && relative(join(directory, 'runtime/skills'), list.bundledRoot) === '' &&
            list.bundle?.version === expected.bundleVersion && list.bundle.authorship === 'original-chipdeck-design' &&
            list.bundle.upstreamTextCopied === false && list.bundle.licenseReview?.state === 'approved' &&
            list.bundle.licenseReview.decisionPath === 'LICENSE-REVIEW.json' && Array.isArray(list.skills) &&
            list.skills.length === expected.skills.length && list.skills.length > 0, 'CLI did not list the approved packaged skill directory');
        for (const wanted of expected.skills) {
            check(list.skills.find(entry => entry?.id === wanted.id), wanted);
            const inspected = skill('inspect', '--id', wanted.id, '--version', wanted.version);
            check(inspected, wanted);
            requireReceipt(inspected.size === wanted.bytes, 'Skill size mismatch for ' + wanted.id);
        }
        return { version, manifestSha256: expected.manifestSha256, inspected: expected.skills.map(entry => entry.id), calls };
    } finally { rmSync(cwd, { recursive: true, force: true, maxRetries: 3 }); }
}

function executeSkills({ directory, digest }, root) {
    const approved = verifyProductSkillBundle(directory, digest, root);
    return probeSkillCli(directory, approved, JSON.parse(readFileSync(join(directory, 'package-manifest.json'))).version);
}

export function executePackageScenarios(candidate, rows, root) {
    const results = [];
    for (const { key } of requiredScenarios(rows)) {
        const execute = executors.get(key) ?? partialExecutors.get(key);
        if (!execute) continue;
        const item = { key, packageManifestDigest: candidate.digest };
        try {
            verifyProductLayout(candidate.directory, candidate.digest);
            const evidence = execute(candidate, root);
            requireReceipt(hasEvidence(evidence), 'Package executor did not return synchronous evidence');
            verifyProductLayout(candidate.directory, candidate.digest);
            results.push({ ...item, state: executors.has(key) ? 'passed' : 'partial', evidence });
        } catch (error) {
            results.push({ ...item, state: 'failed', error: error.message, evidence: error.evidence });
        }
    }
    return results;
}
