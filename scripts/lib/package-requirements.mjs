import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { verifyProductPackage } from './product-package.mjs';

// Exercise the same release validators on isolated copies of the real inventory.
export function executeGateRejections({ directory, digest }, root) {
    const { fullProduct, foundation } = JSON.parse(readFileSync(join(root, 'tests/platform/gate-requirements.json')));
    validateFullProductRequirements(root, fullProduct, foundation);
    const checked = verifyProductPackage(directory, digest);
    const rejected = {};
    function reject(name, check, reason) {
        try { check(); } catch (error) {
            if (!reason.test(error.message)) throw error;
            rejected[name] = error.message;
            return;
        }
        throw new Error('Gate accepted invalid ' + name);
    }
    const other = (digest.startsWith('0') ? '1' : '0') + digest.slice(1);
    reject('substitution', () => verifyProductPackage(directory, other), /^PRODUCT_PACKAGE_MANIFEST_DIGEST:/);
    const omitted = structuredClone(fullProduct);
    omitted.requirements = omitted.requirements.filter(row => row.suite !== 'package');
    reject('missingSuite', () => validateFullProductRequirements(root, omitted, foundation),
        /^Full-product (required|foundation) scenario missing: package\/F13\//);
    const reduced = structuredClone(fullProduct);
    const mandatory = reduced.requiredScenarios.find(row => row.owner === 'F13' && row.suite === 'package');
    const [ap, names] = Object.entries(mandatory.scenarios)[0];
    const row = reduced.requirements.find(item => item.owner === mandatory.owner && item.suite === mandatory.suite &&
        item.evidencePhase === mandatory.evidencePhase && item.scenarios[ap]?.includes(names[0]));
    row.scenarios[ap] = row.scenarios[ap].filter(name => name !== names[0]);
    if (!row.scenarios[ap].length) delete row.scenarios[ap];
    reject('missingScenario', () => validateFullProductRequirements(root, reduced, foundation),
        /^Full-product required scenario missing: package\/F13\//);
    return { manifestDigest: checked.manifestDigest, rejected };
}

function acceptanceCases(root, file, pattern, bindings) {
    const matrix = readFileSync(join(root, 'docs', file), 'utf8');
    const cases = new Set();
    // Match the canonical rows used by check-agent-context, excluding fenced examples.
    let fence;
    for (const line of matrix.split(/\r?\n/)) {
        const marker = line.match(/^\s*(`{3,}|~{3,})(.*)$/);
        if (fence) {
            if (marker && marker[1][0] === fence[0] && marker[1].length >= fence.length && !marker[2].trim()) fence = undefined;
            continue;
        }
        if (marker) { fence = marker[1]; continue; }
        const binding = bindings && line.match(/^\| (AP\d{2}\.\d{2}) \/ ([FSE]\d{2}) \/ ([\w-]+) \| ([a-z0-9-]+) \|/);
        if (binding) {
            const [, ap, owner, suite, scenario] = binding;
            bindings.add([suite, owner, ap, scenario].join('/'));
        }
        const id = line.match(pattern)?.[1];
        if (!id) continue;
        if (cases.has(id)) throw new Error(`Duplicate acceptance case: ${id}`);
        cases.add(id);
    }
    if (!cases.size) throw new Error('Empty full-product acceptance matrix');
    return cases;
}

export function validateFullProductRequirements(root, fullProduct, foundation) {
    const required = fullProduct?.requiredScenarios;
    const inventory = fullProduct?.requirements;
    const valid = rows => Array.isArray(rows) && rows.length > 0 && rows.every(row =>
        row !== null && typeof row === 'object' &&
        ['suite', 'owner', 'evidencePhase'].every(key => typeof row[key] === 'string' && row[key].trim().length > 0) &&
        row.scenarios !== null && typeof row.scenarios === 'object' && !Array.isArray(row.scenarios) &&
        Object.keys(row.scenarios).length > 0 && Object.entries(row.scenarios).every(([ap, scenarios]) =>
            /^(?:AP\d{2}\.\d{2}|LEG-\d{2})$/.test(ap) && Array.isArray(scenarios) && scenarios.length > 0 &&
            scenarios.every(scenario => typeof scenario === 'string' && /^[a-z0-9]+(?:-[a-z0-9]+)*$/.test(scenario))));
    if (!valid(foundation) || foundation.some(row => row.evidencePhase !== 'pre-publication')) {
        throw new Error('Invalid foundation requirements');
    }
    if (fullProduct?.owner !== 'S16' || !valid(required) || inventory !== null && !valid(inventory)) {
        throw new Error('Invalid full-product coverage requirements');
    }
    const postPublicationCases = new Set(['AP13.08', 'AP13.10']);
    for (const row of [...required, ...(inventory ?? [])]) {
        if (!['pre-publication', 'post-publication'].includes(row.evidencePhase) ||
            row.evidencePhase === 'post-publication' && Object.keys(row.scenarios).some(ap => !postPublicationCases.has(ap))) {
            throw new Error(`Invalid full-product evidence phase: ${row.owner}/${row.evidencePhase}`);
        }
    }
    if (inventory === null) return;
    const mandatory = new Set();
    const expected = acceptanceCases(root, 'AGENT-PLATFORM-ACCEPTANCE.md', /^\| (AP\d{2}\.\d{2}) \|/, mandatory);
    const legacy = acceptanceCases(root, 'AGENT-PLATFORM-LEGACY-GAPS.md', /^\| (LEG-\d{2}) \|/);
    if (!mandatory.size) throw new Error('Empty mandatory binding table');
    const bindings = rows => {
        const seen = new Set();
        for (const { suite, owner, evidencePhase, scenarios } of rows) {
            if (!/^[FSE]\d{2}$/.test(owner) || !/^[a-zA-Z0-9-]+$/.test(suite)) throw new Error('Invalid full-product suite or owner');
            for (const [id, names] of Object.entries(scenarios)) {
                for (const name of names) {
                    const key = [evidencePhase, suite, owner, id, name].join('/');
                    if (seen.has(key)) throw new Error('Duplicate full-product binding: ' + key);
                    seen.add(key);
                }
            }
        }
        return seen;
    };
    const declared = bindings(required);
    const registeredBindings = bindings(inventory);
    for (const key of declared) {
        if (!registeredBindings.has(key)) throw new Error('Full-product required scenario missing: ' + key.slice(key.indexOf('/') + 1));
    }
    for (const binding of mandatory) {
        if (!declared.has('pre-publication/' + binding)) throw new Error('Mandatory binding missing: ' + binding);
    }
    const byPhase = phase => new Set(inventory.filter(row => row.evidencePhase === phase).flatMap(row => Object.keys(row.scenarios)));
    const registered = byPhase('pre-publication');
    for (const id of legacy) expected.add(id);
    const missing = [...expected].filter(id => !registered.has(id));
    const unknown = [...registered].filter(id => !expected.has(id));
    if (missing.length) throw new Error(`Full-product acceptance cases missing: ${missing.join(', ')}`);
    if (unknown.length) throw new Error(`Full-product acceptance cases undefined: ${unknown.join(', ')}`);
    const published = byPhase('post-publication');
    for (const id of postPublicationCases) {
        if (!published.has(id)) throw new Error('Full-product post-publication case missing: ' + id);
    }
    for (const key of bindings(foundation)) {
        if (!registeredBindings.has(key)) throw new Error('Full-product foundation scenario missing: ' + key);
    }
}

