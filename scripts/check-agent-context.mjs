// Documentation checks only: no application, network, user configuration, or hardware access.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { parsePacketDependencies } from './lib/agent-plan-dependencies.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const packets = [
    'docs/superpowers/plans/2026-12-05-flash-foundation.md',
    'docs/superpowers/plans/2026-12-05-flash-services-release.md',
    'docs/superpowers/plans/2026-12-05-flash-engineering.md',
];
const files = [
    'AGENTS.md', 'README.md', 'DESIGN.md', 'docs/README.md',
    'docs/development/legacy-wpf.md', 'docs/AGENT-PLATFORM-HANDOFF.md',
    'docs/AGENT-PLATFORM-EXECUTION.md', 'docs/AGENT-PLATFORM-PARALLEL.md', 'docs/AGENT-PLATFORM-ACCEPTANCE.md',
    'docs/AGENT-PLATFORM-LEGACY-GAPS.md', ...packets,
    'docs/CHIPDECK-COMMANDS.md',
    'docs/superpowers/specs/2026-12-05-chipdeck-brand-commands.md',
    'docs/superpowers/specs/2026-12-05-agent-platform-memory.md',
    'docs/superpowers/specs/2026-12-05-embedded-system-integration.md',
    'docs/superpowers/specs/2026-12-05-knowledge-maintenance-selection.md',
    'CONTRIBUTING.md', 'docs/development/legacy-readme.md',
    'docs/superpowers/specs/2026-12-05-file-dependency-context.md',
    'docs/superpowers/specs/2026-12-05-chipdeck-prompt-system.md',
    'docs/superpowers/specs/2026-12-05-model-configuration.md',
    'docs/superpowers/specs/2026-12-05-agent-model-bridge.md',
    'docs/research/agent-capability-evidence.md',
    'docs/INSTALL.md',
    'docs/superpowers/specs/2026-12-05-github-distribution.md',
    'docs/superpowers/specs/2026-12-05-local-project-integration.md',
    'docs/superpowers/specs/2026-12-05-agent-modes.md',
    'docs/superpowers/specs/2026-12-05-agent-resource-access.md',
    'docs/research/magpie-bridge-reference.md',
    'docs/AGENT-PLATFORM-REVIEW.md', 'docs/product-completion-20261205.md',
    'docs/superpowers/specs/2026-12-05-embedded-agent-workbench-design.md',
    'docs/superpowers/specs/2026-12-05-agent-platform-contracts.md',
    'docs/superpowers/specs/2026-12-05-fpga-plc-engineering.md',
    'docs/contracts/agent-platform-v1.md', 'docs/contracts/extension-api-v1.md',
    'docs/superpowers/specs/2026-12-05-agent-platform-ui.md',
    'docs/superpowers/specs/2026-12-05-agent-platform-references.md',
    'docs/superpowers/specs/2026-12-05-agent-platform-data-lifecycle.md',
    'docs/superpowers/specs/2026-12-05-agent-platform-project-lifecycle.md',
    'docs/superpowers/specs/2026-12-05-commands-build-simulation-performance.md',
    'docs/superpowers/plans/2026-12-05-pi-agent-platform-development.md',
    'docs/superpowers/plans/2026-12-05-embedded-agent-workbench-m1.md',
];
const failures = [];
const texts = new Map();
let linksChecked = 0;
for (const file of files) {
    const absolute = path.join(root, file);
    if (!fs.existsSync(absolute)) {
        failures.push(`${file}: missing`);
        continue;
    }
    const content = fs.readFileSync(absolute, 'utf8');
    texts.set(file, content);
    if (content.includes('\uFFFD')) failures.push(`${file}: invalid UTF-8 replacement character`);
    let fence;
    for (const [index, line] of content.split(/\r?\n/).entries()) {
        const match = line.match(/^\s*(`{3,}|~{3,})/);
        if (match) {
            if (!fence) fence = match[1];
            else if (fence[0] === match[1][0] && fence.length <= match[1].length) fence = undefined;
            continue;
        }
        if (fence) continue;
        for (const link of line.matchAll(/\[[^\]\n]+\]\(([^)\s]+)(?:\s+"[^"\n]*")?\)/g)) {
            const target = link[1];
            if (/^(?:[a-z]+:|#)/i.test(target)) continue;
            const local = decodeURIComponent(target.split('#')[0]);
            linksChecked++;
            if (!fs.existsSync(path.resolve(path.dirname(absolute), local))) {
                failures.push(`${file}:${index + 1}: broken link ${target}`);
            }
        }
    }
    if (fence) failures.push(`${file}: unclosed fence`);
}

const entry = texts.get('AGENTS.md') ?? '';
const entryBytes = Buffer.byteLength(entry);
const entryLines = entry.split(/\r?\n/).length;
if (entryBytes > 6000 || entryLines > 70) failures.push('AGENTS.md exceeds focused-entry budget (6000 bytes / 70 lines)');
if (!entry.includes('docs/AGENT-PLATFORM-HANDOFF.md')) failures.push('AGENTS.md does not point to the canonical handoff');
if (!entry.includes('AGENT-PLATFORM-PARALLEL.md') || !entry.includes('subagent')) failures.push('AGENTS.md lacks required subagent orchestration');
if (entry.includes('Latest user decision (2026-11-29)')) failures.push('AGENTS.md still labels the old stage as latest');
for (const file of ['README.md', 'DESIGN.md', 'docs/README.md', 'docs/AGENT-PLATFORM-EXECUTION.md']) {
    if (!(texts.get(file) ?? '').includes('AGENT-PLATFORM-HANDOFF.md')) failures.push(`${file}: missing handoff route`);
}

// Keep line positions, but never treat fenced examples as acceptance/scope data.
function unfencedLines(content) {
    let fence;
    return content.split(/\r?\n/).map(line => {
        const marker = line.match(/^\s*(`{3,}|~{3,})(.*)$/);
        if (fence) {
            if (marker && marker[1][0] === fence[0] && marker[1].length >= fence.length && !marker[2].trim()) fence = undefined;
            return '';
        }
        if (marker) { fence = marker[1]; return ''; }
        return line;
    });
}
const acceptance = unfencedLines(texts.get('docs/AGENT-PLATFORM-ACCEPTANCE.md') ?? '').join('\n');
const cases = [...acceptance.matchAll(/^\| (AP\d{2}\.\d{2}) \|/gm)].map(match => match[1]);
const knownCases = new Set(cases);
if (!cases.length) failures.push('docs/AGENT-PLATFORM-ACCEPTANCE.md: empty acceptance (no acceptance case rows)');
if (cases.length !== knownCases.size) failures.push('Duplicate acceptance IDs');
const requiredGroups = new Set(cases.map(id => id.split('.')[0]));

// AP IDs remain stable, but a heading/blank line ends a Markdown table.
// Reject orphaned rows even when their IDs are still visible to the coverage regex.
const acceptanceLines = acceptance.split('\n');
let acceptanceTableWidth = 0;
for (let i = 0; i < acceptanceLines.length; i++) {
    const cells = tableCells(acceptanceLines[i]);
    const separator = tableCells(acceptanceLines[i + 1] ?? '');
    if (cells && separator?.length === cells.length && separator.every(cell => /^:?-{3,}:?$/.test(cell))) {
        acceptanceTableWidth = cells.length;
        i++;
        continue;
    }
    if (!cells) acceptanceTableWidth = 0;
    const id = acceptanceLines[i].match(/^\| (AP\d{2}\.\d{2}) \|/)?.[1];
    if (id && (acceptanceTableWidth !== 3 || cells?.length !== 3)) {
        failures.push(`docs/AGENT-PLATFORM-ACCEPTANCE.md:${i + 1}: ${id} outside a valid three-column acceptance table`);
    }
}

function tableCells(line) {
    const value = line.trim();
    return value.startsWith('|') && value.endsWith('|') ? value.slice(1, -1).split('|').map(cell => cell.trim()) : null;
}

// Only the designated acceptance column establishes group coverage, not semantic completeness.
function checkScopeTable(file, name, heading, headers, acceptanceColumn) {
    const label = `${file}: ${name}`;
    const lines = unfencedLines(texts.get(file) ?? '');
    const sections = lines.flatMap((line, index) => line.trim() === heading ? [index] : []);
    if (sections.length !== 1) {
        failures.push(`${label}: expected exactly one section ${heading}; found ${sections.length}`);
        return [];
    }
    const start = sections[0] + 1;
    let end = start;
    while (end < lines.length && !/^\s*#{1,6}\s/.test(lines[end])) end++;
    const tables = [];
    for (let i = start; i < end; i++) {
        const cells = tableCells(lines[i]);
        if (cells?.length === headers.length && cells.every((cell, column) => cell === headers[column])) tables.push(i);
    }
    if (tables.length !== 1) {
        failures.push(`${label}: expected exactly one table (${headers.join(' | ')}); found ${tables.length}`);
        return [];
    }
    const table = tables[0];
    const separator = tableCells(lines[table + 1] ?? '');
    if (separator?.length !== headers.length || !separator.every(cell => /^:?-{3,}:?$/.test(cell))) {
        failures.push(`${label}:${table + 2}: malformed table separator`);
        return [];
    }
    const covered = new Set();
    for (let i = table + 2; i < end; i++) {
        const cells = tableCells(lines[i]);
        if (!cells && !lines[i].includes('|')) break;
        if (cells?.length !== headers.length) {
            failures.push(`${label}:${i + 1}: malformed table row; expected ${headers.length} cells`);
            continue;
        }
        const value = cells[acceptanceColumn];
        // Ranges and shorthand must not masquerade as complete coverage.
        const reference = value.match(/^(AP\d{2}(?:\/AP\d{2})*)(?:\s+([\p{L}\s（）()]+))?$/u);
        if (!reference || /(?:^|[^\p{L}])AP(?:$|[^\p{L}])/iu.test(reference[2] ?? '')) {
            failures.push(`${label}:${i + 1}: malformed acceptance reference ${JSON.stringify(value)}; use AP01/AP03 with an optional text-only suffix, not ranges or case IDs`);
            continue;
        }
        for (const group of reference[1].split('/')) {
            if (!requiredGroups.has(group)) failures.push(`${label}:${i + 1}: unknown AP group ${group}`);
            else covered.add(group); // Shared phase mappings may legitimately repeat groups.
        }
    }
    const missing = [...requiredGroups].filter(group => !covered.has(group)).sort();
    if (missing.length) failures.push(`${label}: missing ${missing.join(', ')} in acceptance column ${headers[acceptanceColumn]}`);
    return [...covered].sort();
}
const scopeCoverage = {
    requiredGroups: [...requiredGroups].sort(),
    featureTableGroups: checkScopeTable(
        'docs/superpowers/specs/2026-12-05-embedded-agent-workbench-design.md',
        'SPEC §6 complete scope table', '## 6. 完整功能范围', ['模块', '必交付能力', '验收 ID'], 2),
    stageTableGroups: checkScopeTable(
        'docs/superpowers/plans/2026-12-05-pi-agent-platform-development.md',
        'PLAN stage table', '## 总任务与依赖', ['阶段', '交付模块', '主要验收', '依赖'], 2),
    semanticCoverageVerified: false,
};
const tasks = new Map();
const taskStepScenarios = new Map();
const coveredCases = new Set();
const caseTasks = new Map(cases.map(id => [id, []]));
for (const file of packets) {
    const content = unfencedLines(texts.get(file) ?? '').join('\n');
    const headings = [...content.matchAll(/^## ([FSE]\d{2})[：:].+$/gm)];
    if (!headings.length) failures.push(`${file}: no task packets`);
    for (let i = 0; i < headings.length; i++) {
        const id = headings[i][1];
        const body = content.slice(headings[i].index, headings[i + 1]?.index ?? content.length);
        if (tasks.has(id)) failures.push(`Duplicate task ID ${id}`);
        const scopeDeclarations = [...unfencedLines(body).join('\n').matchAll(/^[ \t]*\*\*scope:\*\*([^\r\n]*)$/gm)];
        let scope = 'active';
        if (scopeDeclarations.length > 1) failures.push(`${id}: duplicate scope declarations`);
        else if (scopeDeclarations.length === 1) {
            const declaredScope = scopeDeclarations[0][1].trim();
            if (declaredScope === 'active' || declaredScope === 'user-removed') scope = declaredScope;
            else failures.push(`${id}: invalid scope ${JSON.stringify(declaredScope)}; expected active or user-removed`);
        }
        let dependencies = [];
        try {
            dependencies = parsePacketDependencies(body, id);
        } catch (error) {
            failures.push(error.message);
        }
        tasks.set(id, { file, dependencies, scope });
        taskStepScenarios.set(id, new Set(unfencedLines(body)
            .filter(line => /^\s*(?:-\s+\[[ xX]\]\s+)?\d+[a-z]?[.)、]\s+/.test(line))
            .flatMap(line => line.match(/\b[a-z0-9]+(?:-[a-z0-9]+)*\b/g) ?? [])));
        // Support explicit AP IDs and compact same-group ranges, e.g. AP04.01–.07.
        const references = new Set(body.match(/\bAP\d{2}\.\d{2}\b/g) ?? []);
        for (const match of body.matchAll(/\b(AP\d{2})\.(\d{2})\s*[–—-]\s*(?:AP\d{2})?\.(\d{2})/g)) {
            for (let n = Number(match[2]); n <= Number(match[3]); n++) references.add(`${match[1]}.${String(n).padStart(2, '0')}`);
        }
        for (const match of body.matchAll(/\b(AP\d{2})\.\d{2}(?:\/\.\d{2})+/g)) {
            for (const suffix of match[0].matchAll(/\.(\d{2})/g)) references.add(`${match[1]}.${suffix[1]}`);
        }
        for (const reference of references) {
            if (!knownCases.has(reference)) failures.push(`${id}: undefined case ${reference}`);
            else {
                if (scope === 'active') coveredCases.add(reference);
                caseTasks.get(reference).push(id);
            }
        }
        if (!references.size && !/\bLEG-\d{2}\b/.test(body)) failures.push(`${id}: missing acceptance responsibility`);
    }
}
for (const [id, task] of tasks) {
    for (const dependency of task.dependencies) {
        const prerequisite = tasks.get(dependency);
        if (!prerequisite) failures.push(`${id}: unknown dependency ${dependency}`);
        else if (task.scope === 'active' && prerequisite.scope === 'user-removed') {
            failures.push(`${id}: retired dependency ${dependency} cannot be an active prerequisite`);
        }
    }
}
const visiting = new Set();
const visited = new Set();
function visit(id) {
    if (visiting.has(id)) { failures.push(`Task dependency cycle at ${id}`); return; }
    if (visited.has(id) || !tasks.has(id)) return;
    visiting.add(id);
    for (const dependency of tasks.get(id).dependencies) visit(dependency);
    visiting.delete(id);
    visited.add(id);
}
for (const id of tasks.keys()) visit(id);
const uncoveredCases = cases.filter(id => !coveredCases.has(id));
if (uncoveredCases.length) failures.push(`Cases without active packet references: ${uncoveredCases.join(', ')}`);

// A structural binding check: these declarations do not establish behavior or release readiness.
function checkRequiredScenarioBindings() {
    const manifestFile = 'tests/platform/gate-requirements.json';
    const label = 'docs/AGENT-PLATFORM-ACCEPTANCE.md: required scenario bindings';
    let manifest;
    try { manifest = JSON.parse(fs.readFileSync(path.join(root, manifestFile), 'utf8')); }
    catch (error) { failures.push(`${manifestFile}: cannot read required scenarios: ${error.message}`); return 0; }
    const required = manifest?.fullProduct?.requiredScenarios;
    if (manifest?.schemaVersion !== 1 || !Array.isArray(required) || required.length === 0) {
        failures.push(`${manifestFile}: missing fullProduct.requiredScenarios`);
        return 0;
    }
    const expected = new Set();
    for (const row of required) {
        if (!row || typeof row.suite !== 'string' || !row.suite || !/^[FSE]\d{2}$/.test(row.owner ?? '') ||
            typeof row.evidencePhase !== 'string' || !row.evidencePhase || !row.scenarios ||
            typeof row.scenarios !== 'object' || Array.isArray(row.scenarios) || Object.keys(row.scenarios).length === 0) {
            failures.push(`${manifestFile}: malformed required scenario entry`);
            continue;
        }
        const owner = tasks.get(row.owner);
        if (!owner || owner.scope !== 'active') failures.push(`${manifestFile}: required scenario owner ${row.owner} is not an active task`);
        if (!['pre-publication', 'post-publication'].includes(row.evidencePhase) ||
            row.evidencePhase === 'post-publication' && Object.keys(row.scenarios).some(ap => !['AP13.08', 'AP13.10'].includes(ap))) {
            failures.push(`${manifestFile}: invalid required evidence phase ${row.owner}/${row.evidencePhase}`);
        }
        for (const [ap, scenarios] of Object.entries(row.scenarios)) {
            if (!knownCases.has(ap)) failures.push(`${manifestFile}: required scenario references undefined case ${ap}`);
            else if (!caseTasks.get(ap).includes(row.owner)) failures.push(`${row.owner}: required scenario case ${ap} missing from owner responsibility`);
            if (!Array.isArray(scenarios) || scenarios.length === 0 || scenarios.some(scenario =>
                typeof scenario !== 'string' || !/^[a-z0-9]+(?:-[a-z0-9]+)*$/.test(scenario))) {
                failures.push(`${manifestFile}: malformed scenarios for ${row.owner}/${ap}`);
                continue;
            }
            for (const scenario of scenarios) {
                const binding = `${ap} / ${row.owner} / ${row.suite} / ${scenario}`;
                if (expected.has(binding)) failures.push(`${manifestFile}: duplicate required scenario ${binding}`);
                expected.add(binding);
                if (!taskStepScenarios.get(row.owner)?.has(scenario)) failures.push(`${row.owner}: required scenario ${scenario} missing from an unfenced task step`);
            }
        }
    }
    const heading = '### 必需场景补充门禁（设计范围，尚未实现）';
    const sections = acceptanceLines.flatMap((line, index) => line.trim() === heading ? [index] : []);
    if (sections.length !== 1) {
        failures.push(`${label}: expected exactly one section ${heading}; found ${sections.length}`);
        return expected.size;
    }
    const start = sections[0] + 1;
    let end = start;
    while (end < acceptanceLines.length && !/^\s*#{1,6}\s/.test(acceptanceLines[end])) end++;
    const headers = ['AP / owner / suite', '必需 scenario', '场景与判据'];
    const tables = [];
    for (let i = start; i < end; i++) {
        const cells = tableCells(acceptanceLines[i]);
        if (cells?.length === headers.length && cells.every((cell, column) => cell === headers[column])) tables.push(i);
    }
    if (tables.length !== 1) {
        failures.push(`${label}: expected exactly one binding table; found ${tables.length}`);
        return expected.size;
    }
    const separator = tableCells(acceptanceLines[tables[0] + 1] ?? '');
    if (separator?.length !== headers.length || !separator.every(cell => /^:?-{3,}:?$/.test(cell))) {
        failures.push(`${label}: malformed table separator`);
        return expected.size;
    }
    const actual = new Set();
    for (let i = tables[0] + 2; i < end; i++) {
        const cells = tableCells(acceptanceLines[i]);
        if (!cells && !acceptanceLines[i].includes('|')) break;
        if (cells?.length !== 3 || !/^AP\d{2}\.\d{2} \/ [FSE]\d{2} \/ [a-zA-Z0-9-]+$/.test(cells[0]) ||
            !/^[a-z0-9]+(?:-[a-z0-9]+)*$/.test(cells[1]) || !cells[2]) {
            failures.push(`${label}:${i + 1}: malformed scenario binding row`);
            continue;
        }
        const binding = `${cells[0]} / ${cells[1]}`;
        if (actual.has(binding)) failures.push(`${label}: duplicate scenario binding ${binding}`);
        actual.add(binding);
        if (!expected.has(binding)) failures.push(`${label}: scenario binding not in fullProduct.requiredScenarios: ${binding}`);
    }
    for (const binding of expected) {
        if (!actual.has(binding)) failures.push(`${label}: missing scenario binding ${binding}`);
    }
    return expected.size;
}
const requiredScenarioBindings = checkRequiredScenarioBindings();

const retiredTaskPackets = [...tasks.values()].filter(task => task.scope === 'user-removed').length;
const report = {
    kind: 'agent-context-document-check', entryBytes, entryLines,
    files: files.length, linksChecked, taskPackets: tasks.size,
    activeTaskPackets: tasks.size - retiredTaskPackets, retiredTaskPackets,
    acceptanceCases: cases.length, referencedCases: coveredCases.size,
    requiredScenarioBindings,
    scopeCoverage,
    dependencyScope: 'unconditional-packet-prerequisites-only',
    conditionalReadinessVerified: false,
    applicationTestsRun: false, failures,
};
// The optional output stays inside ignored artifacts and never changes task status.
if (process.argv[2]) {
    const artifactRoot = path.join(root, 'artifacts');
    const output = path.resolve(root, process.argv[2]);
    const relative = path.relative(artifactRoot, output);
    if (!relative || relative.startsWith('..') || path.isAbsolute(relative)) {
        throw new Error('Report path must be a file under repository artifacts/');
    }
    fs.mkdirSync(path.dirname(output), { recursive: true });
    const physicalArtifacts = fs.realpathSync(artifactRoot);
    const physicalParent = fs.realpathSync(path.dirname(output));
    const physicalRelative = path.relative(physicalArtifacts, physicalParent);
    if (physicalRelative.startsWith('..') || path.isAbsolute(physicalRelative)) throw new Error('Report path escapes artifacts through a link');
    if (fs.existsSync(output) && fs.lstatSync(output).isSymbolicLink()) throw new Error('Report destination cannot be a link');
    fs.writeFileSync(output, JSON.stringify({
        ...report, checkedAt: new Date().toISOString(),
        tasks: Object.fromEntries(tasks), caseReferences: Object.fromEntries(caseTasks),
        limitation: 'References and unconditional packet graph checked; conditional branches, substep readiness, semantic coverage and implementation require review and execution.',
    }, null, 2) + '\n');
}
console.log(JSON.stringify(report, null, 2));
process.exitCode = failures.length ? 1 : 0;
