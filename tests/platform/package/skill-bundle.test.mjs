// AP19.02/AP25.04 bundled skill provenance: every shipped skill is byte-pinned,
// carries a per-file Apache license/NOTICE reference, and an empty or fake
// official bundle is refused before packaging. Synthetic fixtures prove the
// gate only; the real repository bundle is checked separately.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { cpSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { after, test } from 'node:test';
import { verifySkillBundle } from '../../../scripts/lib/skill-bundle.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const licenseText = '                                 Apache License\n                           Version 2.0\n';
const copyright = 'Copyright 2026 Agent Launcher contributors';
const noticeText = `Agent Launcher\n${copyright}\n\nLicensed under the Apache License, Version 2.0.\n`;
const digest = (bytes) => createHash('sha256').update(bytes).digest('hex');
const scratch = [];

after(() => {
    for (const directory of scratch) rmSync(directory, { recursive: true, force: true });
});

function repository(t) {
    const directory = mkdtempSync(join(tmpdir(), 'embit-skill-provenance-'));
    scratch.push(directory);
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    const source = join(directory, 'skills');
    mkdirSync(source, { recursive: true });
    writeFileSync(join(directory, 'LICENSE'), licenseText);
    writeFileSync(join(directory, 'NOTICE'), noticeText);
    return { directory, source };
}

function body(marker = 'BODY') {
    return `---\nname: chipdeck.fixture\nversion: 1.0.0-design\n---\n${marker}\n`;
}

function bundle(t, options = {}) {
    const { directory, source } = repository(t);
    const decisionBytes = JSON.stringify({
        schemaVersion: 1,
        decision: 'approved',
        scope: ['chipdeck.fixture'],
        license: { path: 'LICENSE', sha256: digest(Buffer.from(licenseText)) },
        notice: { path: 'NOTICE', sha256: digest(Buffer.from(noticeText)) },
    });
    // The decision travels with the bundle so an installed package can re-verify it.
    writeFileSync(join(source, 'DECISION.json'), decisionBytes);
    const content = options.body ?? body();
    const relative = options.path ?? 'fixture/SKILL.md';
    const file = join(source, ...relative.split('/'));
    mkdirSync(dirname(file), { recursive: true });
    writeFileSync(file, content);
    const manifest = {
        schemaVersion: 1,
        product: 'Embit',
        bundleVersion: '1.0.0-design',
        authorship: 'original-chipdeck-design',
        upstreamTextCopied: false,
        source: { kind: 'original', repositoryPath: 'skills' },
        licenseReview: {
            state: 'approved',
            basis: 'synthetic-fixture-only',
            decisionPath: 'DECISION.json',
            decisionRef: { id: 'fixture-decision', version: '1', digest: digest(Buffer.from(decisionBytes)) },
        },
        skills: [{
            id: 'chipdeck.fixture',
            version: '1.0.0-design',
            path: relative,
            sha256: digest(Buffer.from(content)),
            bytes: Buffer.byteLength(content),
            status: 'design-assets-not-runtime-installed',
            authorship: 'original-chipdeck-design',
            license: {
                spdx: 'Apache-2.0', licensePath: 'LICENSE', noticePath: 'NOTICE', copyright,
            },
            ...options.skill,
        }],
        ...options.manifest,
    };
    if (options.mutate) options.mutate(manifest);
    writeFileSync(join(source, 'manifest.json'), `${JSON.stringify(manifest, null, 2)}\n`);
    return { directory, source, manifest, manifestPath: join(source, 'manifest.json'), file };
}

function rejects(source, directory, code) {
    assert.throws(() => verifySkillBundle({ sourceRoot: source, repositoryRoot: directory }),
        (error) => error instanceof Error && error.code === code && error.message.startsWith(`${code}:`),
        `expected ${code}`);
}

test('AP19.02 real bundled skills expose byte and license receipts after owner approval', () => {
    const receipt = verifySkillBundle({
        sourceRoot: join(root, 'docs/assets/chipdeck/skills'),
        repositoryRoot: root,
    });
    assert.equal(receipt.bundleVersion, '1.1.0-design');
    assert.deepEqual(receipt.skills.map((skill) => skill.id), [
        'chipdeck.build-diagnose', 'chipdeck.code-review', 'chipdeck.datasheet-check',
        'chipdeck.device-diagnose', 'chipdeck.poteto-method', 'chipdeck.project-inspect',
    ]);
    assert.equal(receipt.manifestSha256,
        digest(readFileSync(join(root, 'docs/assets/chipdeck/skills/manifest.json'))));
    for (const skill of receipt.skills) {
        assert.equal(skill.license.spdx, 'Apache-2.0');
        assert.equal(skill.license.licenseSha256, digest(readFileSync(join(root, 'LICENSE'))));
        assert.equal(skill.license.noticeSha256, digest(readFileSync(join(root, 'NOTICE'))));
        assert.equal(skill.sha256, digest(readFileSync(join(root, 'docs/assets/chipdeck/skills', skill.path))));
    }
    assert.ok(Object.isFrozen(receipt) && Object.isFrozen(receipt.skills) && Object.isFrozen(receipt.skills[0].license));
    const manifest = JSON.parse(readFileSync(join(root, 'docs/assets/chipdeck/skills/manifest.json'), 'utf8'));
    assert.equal(manifest.licenseReview.decisionPath, 'LICENSE-REVIEW.json');
    assert.match(readFileSync(join(root, 'docs/assets/chipdeck/skills/LICENSE-REVIEW.json'), 'utf8'),
        /"decision": "approved"/u);
});

test('AP25.04 the installed package layout carries and verifies the same license payload', () => {
    const product = mkdtempSync(join(tmpdir(), 'embit-package-layout-'));
    scratch.push(product);
    const packagedBundle = join(product, 'runtime', 'skills');
    cpSync(join(root, 'docs/assets/chipdeck/skills'), packagedBundle, { recursive: true });
    cpSync(join(root, 'LICENSE'), join(product, 'LICENSE'));
    cpSync(join(root, 'NOTICE'), join(product, 'NOTICE'));
    const receipt = verifySkillBundle({ sourceRoot: packagedBundle, repositoryRoot: product });
    assert.equal(receipt.skills.length, 6);
    for (const skill of receipt.skills) {
        assert.equal(skill.license.licenseSha256, digest(readFileSync(join(product, 'LICENSE'))));
        assert.equal(skill.license.noticeSha256, digest(readFileSync(join(product, 'NOTICE'))));
        assert.equal(skill.sha256, digest(readFileSync(join(packagedBundle, skill.path))));
    }
    const cli = spawnSync(process.execPath, [join(root, 'scripts/verify-skill-bundle.mjs'),
        '--bundle', packagedBundle, '--repository', product], {
        encoding: 'utf8', timeout: 60_000, windowsHide: true,
    });
    assert.equal(cli.status, 0, `${cli.stdout}\n${cli.stderr}`);
    assert.deepEqual(JSON.parse(cli.stdout).skills, receipt.skills);
});

test('AP25.04 Windows path casing preserves the physical bundle receipt', t => {
    if (process.platform !== 'win32') return;
    const { directory, source } = bundle(t);
    const receipt = verifySkillBundle({ sourceRoot: source, repositoryRoot: directory });
    assert.deepEqual(verifySkillBundle({ sourceRoot: join(directory, 'SKILLS'), repositoryRoot: directory }), receipt);
});

test('AP25.04 the package gate refuses an empty body or empty official directory', (t) => {
    const empty = bundle(t, { body: '', skill: { bytes: 1 } });
    rejects(empty.source, empty.directory, 'SKILL_BUNDLE_BODY');

    for (const content of [body('   '), '---\nname: fixture\n']) {
        const headerOnly = bundle(t, { body: content });
        rejects(headerOnly.source, headerOnly.directory, 'SKILL_BUNDLE_BODY');
    }

    const noSkills = bundle(t, { mutate: (manifest) => { manifest.skills = []; } });
    rejects(noSkills.source, noSkills.directory, 'SKILL_BUNDLE_EMPTY');
});

test('AP25.04 a missing license, NOTICE, or copyright line blocks packaging', (t) => {
    const missing = bundle(t, { mutate: (manifest) => { delete manifest.skills[0].license; } });
    rejects(missing.source, missing.directory, 'SKILL_BUNDLE_LICENSE');

    const badNotice = bundle(t);
    writeFileSync(join(badNotice.directory, 'NOTICE'), 'No copyright retained here.\n');
    rejects(badNotice.source, badNotice.directory, 'SKILL_BUNDLE_LICENSE');

    const unknownNotice = bundle(t, { skill: { license: {
        spdx: 'Apache-2.0', licensePath: 'LICENSE', noticePath: 'MISSING-NOTICE', copyright,
    } } });
    rejects(unknownNotice.source, unknownNotice.directory, 'SKILL_BUNDLE_LICENSE');
});

test('AP25.04 pending or rejected license review blocks packaging', (t) => {
    for (const state of ['pending', 'rejected']) {
        const review = bundle(t, { manifest: { licenseReview: { state, basis: 'unresolved' } } });
        rejects(review.source, review.directory, 'SKILL_BUNDLE_LICENSE_REVIEW');
    }
    const noDecision = bundle(t, { mutate: (manifest) => { delete manifest.licenseReview.decisionRef; } });
    rejects(noDecision.source, noDecision.directory, 'SKILL_BUNDLE_LICENSE_REVIEW');

    const noArtifact = bundle(t, { mutate: (manifest) => { delete manifest.licenseReview.decisionPath; } });
    rejects(noArtifact.source, noArtifact.directory, 'SKILL_BUNDLE_LICENSE_REVIEW');

    const wrongDigest = bundle(t, { mutate: (manifest) => {
        manifest.licenseReview.decisionRef.digest = '0'.repeat(64);
    } });
    rejects(wrongDigest.source, wrongDigest.directory, 'SKILL_BUNDLE_LICENSE_REVIEW');

    const changedLicense = bundle(t);
    writeFileSync(join(changedLicense.directory, 'LICENSE'), `${licenseText}changed\n`);
    rejects(changedLicense.source, changedLicense.directory, 'SKILL_BUNDLE_LICENSE_REVIEW');

    const outOfScope = bundle(t);
    const decisionPath = join(outOfScope.source, 'DECISION.json');
    const decision = JSON.parse(readFileSync(decisionPath, 'utf8'));
    decision.scope = ['another-skill'];
    const changedDecision = JSON.stringify(decision);
    writeFileSync(decisionPath, changedDecision);
    outOfScope.manifest.licenseReview.decisionRef.digest = digest(Buffer.from(changedDecision));
    writeFileSync(outOfScope.manifestPath, `${JSON.stringify(outOfScope.manifest, null, 2)}\n`);
    rejects(outOfScope.source, outOfScope.directory, 'SKILL_BUNDLE_LICENSE_REVIEW');
});

test('AP25.04 fake official or unreviewed provenance is refused', (t) => {
    const official = bundle(t, { skill: { authorship: 'official-vendor' } });
    rejects(official.source, official.directory, 'SKILL_BUNDLE_AUTHORSHIP');

    const copied = bundle(t, { manifest: { source: { kind: 'official' } } });
    rejects(copied.source, copied.directory, 'SKILL_BUNDLE_SOURCE');

    const unreviewed = bundle(t, { skill: { license: {
        spdx: 'GPL-3.0-only', licensePath: 'LICENSE', noticePath: 'NOTICE', copyright,
    } } });
    rejects(unreviewed.source, unreviewed.directory, 'SKILL_BUNDLE_LICENSE');
});

test('AP25.04 path escape, duplicate ids, version drift, and body drift are refused', (t) => {
    const escape = bundle(t, { path: '../escape/SKILL.md' });
    rejects(escape.source, escape.directory, 'SKILL_BUNDLE_PATH');

    const duplicate = bundle(t, { mutate: (manifest) => { manifest.skills.push({ ...manifest.skills[0] }); } });
    rejects(duplicate.source, duplicate.directory, 'SKILL_BUNDLE_ENTRY');

    const drift = bundle(t, { skill: { version: '9.9.9' } });
    rejects(drift.source, drift.directory, 'SKILL_BUNDLE_VERSION');

    const tampered = bundle(t);
    writeFileSync(tampered.file, body('TAMPERED'));
    rejects(tampered.source, tampered.directory, 'SKILL_BUNDLE_BODY');
});

test('AP25.04 the packaging CLI passes only after the recorded license decision', () => {
    const cli = spawnSync(process.execPath, [join(root, 'scripts/verify-skill-bundle.mjs')], {
        cwd: root, encoding: 'utf8', timeout: 60_000, windowsHide: true,
    });
    assert.equal(cli.status, 0, `${cli.stdout}\n${cli.stderr}`);
    const receipt = JSON.parse(cli.stdout);
    assert.equal(receipt.skills.length, 6);
    assert.match(receipt.manifestSha256, /^[0-9a-f]{64}$/u);
});
