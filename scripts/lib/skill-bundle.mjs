// AP19.02/AP25.04 bundled skill provenance gate: every shipped skill must be a
// non-empty, byte-pinned original whose per-skill license and NOTICE references
// resolve inside the repository. The packaging script calls this before the
// skill directory enters the product; this module never executes skill text.

import { createHash } from 'node:crypto';
import { lstatSync, readFileSync, realpathSync } from 'node:fs';
import { isAbsolute, join, posix, resolve, sep } from 'node:path';
import { verifyProductPackage } from './product-package.mjs';

const digestPattern = /^[a-f0-9]{64}$/u;
const sha256 = (bytes) => createHash('sha256').update(bytes).digest('hex');
const manifestName = 'manifest.json';
const maxSkillBytes = 256 * 1024;
const maxLegalBytes = 1024 * 1024;
const allowedAuthorship = 'original-chipdeck-design';
const allowedSpdx = new Set(['Apache-2.0']);

function failure(code, detail) {
    const error = new Error(`${code}: ${detail}`);
    error.code = code;
    return error;
}

function record(value, code, detail) {
    if (!value || typeof value !== 'object' || Array.isArray(value)) throw failure(code, detail);
    return value;
}

function text(value, code, detail) {
    if (typeof value !== 'string' || value.trim().length === 0) throw failure(code, detail);
    return value;
}

function exactKeys(value, allowed, code, detail) {
    for (const key of Object.keys(value)) {
        if (!allowed.has(key)) throw failure(code, `${detail} has unknown field ${JSON.stringify(key)}`);
    }
}

function safeRelativePath(value) {
    if (typeof value !== 'string' || value.length === 0) return false;
    if (value.includes('\0') || value.includes('\\')) return false;
    if (isAbsolute(value) || value.startsWith('/') || /^[A-Za-z]:/u.test(value)) return false;
    if (value.endsWith('/') || value === manifestName) return false;
    if (posix.normalize(value) !== value) return false;
    return value.split('/').every((segment) => segment !== '' && segment !== '.' && segment !== '..');
}

function within(base, relative, code, label) {
    if (!safeRelativePath(relative)) throw failure(code, `${label} must be a normalized relative POSIX path`);
    const realBase = realpathSync.native(base);
    // Resolve both sides against the same physical spelling (e.g. Temp vs temp on Windows).
    const target = resolve(realBase, ...relative.split('/'));
    if (target !== realBase && !target.startsWith(realBase.endsWith(sep) ? realBase : realBase + sep)) {
        throw failure(code, `${label} resolves outside its root`);
    }
    // Missing files are reported by readRegularFile; resolve existing paths to
    // reject an intermediate link that escapes the repository or bundle root.
    const stats = lstatSync(target, { throwIfNoEntry: false });
    if (stats) {
        const realTarget = realpathSync.native(target);
        if (realTarget !== realBase && !realTarget.startsWith(realBase.endsWith(sep) ? realBase : realBase + sep)) {
            throw failure(code, `${label} resolves outside its root`);
        }
    }
    return target;
}

function readRegularFile(file, limit, code, label) {
    const stats = lstatSync(file, { throwIfNoEntry: false });
    if (!stats) throw failure(code, `${label} is missing`);
    if (stats.isSymbolicLink()) throw failure(code, `${label} must not be a link`);
    if (!stats.isFile()) throw failure(code, `${label} must be a regular file`);
    if (stats.size === 0) throw failure(code, `${label} must not be empty`);
    if (stats.size > limit) throw failure(code, `${label} exceeds ${limit} bytes`);
    return readFileSync(file);
}

/**
 * Verify the bundled skill tree and return an immutable receipt binding every
 * skill body and its license/NOTICE bytes. `repositoryRoot` is the root that
 * `licensePath`/`noticePath` are resolved against; `sourceRoot` is the skill
 * bundle directory containing manifest.json, and `licenseReview.decisionPath`
 * resolves inside that bundle so the decision travels with the skills.
 */
export function verifySkillBundle({ sourceRoot, repositoryRoot, requireLicenseApproval = true }) {
    const source = resolve(text(sourceRoot, 'SKILL_BUNDLE_ARGUMENT', 'sourceRoot is required'));
    const repository = resolve(text(repositoryRoot, 'SKILL_BUNDLE_ARGUMENT', 'repositoryRoot is required'));
    const manifestBytes = readRegularFile(join(source, manifestName), maxLegalBytes,
        'SKILL_BUNDLE_MANIFEST', manifestName);
    let raw;
    try {
        raw = JSON.parse(manifestBytes.toString('utf8'));
    } catch {
        throw failure('SKILL_BUNDLE_MANIFEST', `${manifestName} is not valid JSON`);
    }
    const manifest = record(raw, 'SKILL_BUNDLE_MANIFEST', 'manifest must be a JSON object');
    if (manifest.schemaVersion !== 1) throw failure('SKILL_BUNDLE_MANIFEST', 'schemaVersion must be 1');
    const bundleVersion = text(manifest.bundleVersion, 'SKILL_BUNDLE_MANIFEST', 'bundleVersion is required');
    const sourceInfo = record(manifest.source, 'SKILL_BUNDLE_SOURCE', 'source must be an object');
    if (sourceInfo.kind !== 'original' || manifest.upstreamTextCopied !== false) {
        throw failure('SKILL_BUNDLE_SOURCE', 'bundled original skills must not claim copied upstream text');
    }
    if (manifest.authorship !== allowedAuthorship) {
        throw failure('SKILL_BUNDLE_AUTHORSHIP', `bundle authorship must be ${allowedAuthorship}`);
    }
    const review = record(manifest.licenseReview, 'SKILL_BUNDLE_LICENSE_REVIEW',
        'licenseReview is required before a skill bundle may enter a package');
    exactKeys(review, new Set(['state', 'basis', 'reason', 'decisionRef', 'decisionPath']),
        'SKILL_BUNDLE_LICENSE_REVIEW', 'licenseReview');
    const reviewState = text(review.state, 'SKILL_BUNDLE_LICENSE_REVIEW', 'licenseReview.state is required');
    if (!['pending', 'approved', 'rejected'].includes(reviewState)) {
        throw failure('SKILL_BUNDLE_LICENSE_REVIEW', 'licenseReview.state is not typed');
    }
    text(review.basis, 'SKILL_BUNDLE_LICENSE_REVIEW', 'licenseReview.basis is required');
    let approved;
    if (reviewState === 'approved') {
        const decision = record(review.decisionRef, 'SKILL_BUNDLE_LICENSE_REVIEW',
            'an approved license review requires a decision reference');
        exactKeys(decision, new Set(['id', 'version', 'digest']),
            'SKILL_BUNDLE_LICENSE_REVIEW', 'licenseReview.decisionRef');
        text(decision.id, 'SKILL_BUNDLE_LICENSE_REVIEW', 'licenseReview.decisionRef.id is required');
        text(decision.version, 'SKILL_BUNDLE_LICENSE_REVIEW', 'licenseReview.decisionRef.version is required');
        if (typeof decision.digest !== 'string' || !digestPattern.test(decision.digest)) {
            throw failure('SKILL_BUNDLE_LICENSE_REVIEW', 'licenseReview.decisionRef.digest must be lowercase 64-hex');
        }
        const decisionPath = text(review.decisionPath, 'SKILL_BUNDLE_LICENSE_REVIEW',
            'an approved license review requires decisionPath');
        const decisionBytes = readRegularFile(
            within(source, decisionPath, 'SKILL_BUNDLE_LICENSE_REVIEW', 'licenseReview.decisionPath'),
            maxLegalBytes, 'SKILL_BUNDLE_LICENSE_REVIEW', 'licenseReview.decisionPath');
        if (sha256(decisionBytes) !== decision.digest) {
            throw failure('SKILL_BUNDLE_LICENSE_REVIEW', 'licenseReview.decisionPath digest does not match its reference');
        }
        let document;
        try {
            document = JSON.parse(decisionBytes.toString('utf8'));
        } catch {
            throw failure('SKILL_BUNDLE_LICENSE_REVIEW', 'license decision is not valid JSON');
        }
        const approvedDocument = record(document, 'SKILL_BUNDLE_LICENSE_REVIEW', 'license decision must be an object');
        if (approvedDocument.schemaVersion !== 1 || approvedDocument.decision !== 'approved') {
            throw failure('SKILL_BUNDLE_LICENSE_REVIEW', 'license decision is not an approved schema 1 decision');
        }
        if (!Array.isArray(approvedDocument.scope) || approvedDocument.scope.length === 0) {
            throw failure('SKILL_BUNDLE_LICENSE_REVIEW', 'license decision scope must list the approved skills');
        }
        const approvedLicense = record(approvedDocument.license, 'SKILL_BUNDLE_LICENSE_REVIEW',
            'license decision license is required');
        const approvedNotice = record(approvedDocument.notice, 'SKILL_BUNDLE_LICENSE_REVIEW',
            'license decision notice is required');
        const approvedPath = (value, label) => text(value, 'SKILL_BUNDLE_LICENSE_REVIEW', `${label}.path is required`);
        const approvedDigest = (value, label) => {
            if (typeof value !== 'string' || !digestPattern.test(value)) {
                throw failure('SKILL_BUNDLE_LICENSE_REVIEW', `${label}.sha256 must be lowercase 64-hex`);
            }
            return value;
        };
        approved = Object.freeze({
            scope: new Set(approvedDocument.scope),
            licensePath: approvedPath(approvedLicense.path, 'license decision license'),
            licenseSha256: approvedDigest(approvedLicense.sha256, 'license decision license'),
            noticePath: approvedPath(approvedNotice.path, 'license decision notice'),
            noticeSha256: approvedDigest(approvedNotice.sha256, 'license decision notice'),
        });
    }
    if (requireLicenseApproval && reviewState !== 'approved') {
        throw failure('SKILL_BUNDLE_LICENSE_REVIEW',
            `bundled skills remain ${reviewState}; final package licensing is not approved`);
    }
    if (!Array.isArray(manifest.skills) || manifest.skills.length === 0) {
        throw failure('SKILL_BUNDLE_EMPTY', 'an empty official skill directory cannot enter the package');
    }

    const ids = new Set();
    const paths = new Set();
    const skills = [];
    const files = new Set([manifestName]);
    if (approved) files.add(review.decisionPath);
    for (const [index, rawSkill] of manifest.skills.entries()) {
        const skill = record(rawSkill, 'SKILL_BUNDLE_ENTRY', `skills[${index}] must be an object`);
        const id = text(skill.id, 'SKILL_BUNDLE_ENTRY', `skills[${index}].id is required`);
        if (ids.has(id)) throw failure('SKILL_BUNDLE_ENTRY', `duplicate skill id ${id}`);
        ids.add(id);
        const path = text(skill.path, 'SKILL_BUNDLE_ENTRY', `skills[${index}].path is required`);
        if (paths.has(path)) throw failure('SKILL_BUNDLE_ENTRY', `duplicate skill path ${path}`);
        paths.add(path);
        const version = text(skill.version, 'SKILL_BUNDLE_VERSION', `${id} must pin a version`);
        if (version !== bundleVersion) {
            throw failure('SKILL_BUNDLE_VERSION', `${id} version ${version} does not match bundle ${bundleVersion}`);
        }
        if (skill.authorship !== allowedAuthorship) {
            throw failure('SKILL_BUNDLE_AUTHORSHIP', `${id} must carry the original authorship marker`);
        }
        if (!Number.isSafeInteger(skill.bytes) || skill.bytes <= 0 || skill.bytes > maxSkillBytes) {
            throw failure('SKILL_BUNDLE_ENTRY', `${id} bytes must be a positive integer within the limit`);
        }
        if (typeof skill.sha256 !== 'string' || !digestPattern.test(skill.sha256)) {
            throw failure('SKILL_BUNDLE_ENTRY', `${id} sha256 must be lowercase 64-hex`);
        }

        const body = readRegularFile(within(source, path, 'SKILL_BUNDLE_PATH', `${id}.path`),
            maxSkillBytes, 'SKILL_BUNDLE_BODY', `${id}.path`);
        if (body.byteLength !== skill.bytes) throw failure('SKILL_BUNDLE_BODY', `${id} byte count changed`);
        const bodyDigest = sha256(body);
        if (bodyDigest !== skill.sha256) throw failure('SKILL_BUNDLE_BODY', `${id} digest changed`);
        const bodyText = body.toString('utf8');
        const header = /^\uFEFF?---\r?\n[\s\S]*?^---[ \t]*\r?$/mu.exec(bodyText);
        if (!header || header.index !== 0 || !bodyText.slice(header[0].length).trim()) {
            throw failure('SKILL_BUNDLE_BODY', `${id} must contain a non-empty frontmatter document`);
        }

        const license = record(skill.license, 'SKILL_BUNDLE_LICENSE', `${id} must declare a per-file license`);
        exactKeys(license, new Set(['spdx', 'licensePath', 'noticePath', 'copyright']),
            'SKILL_BUNDLE_LICENSE', `${id}.license`);
        const spdx = text(license.spdx, 'SKILL_BUNDLE_LICENSE', `${id}.license.spdx is required`);
        if (!allowedSpdx.has(spdx)) throw failure('SKILL_BUNDLE_LICENSE', `${id} has an unreviewed SPDX id ${spdx}`);
        const copyright = text(license.copyright, 'SKILL_BUNDLE_LICENSE', `${id}.license.copyright is required`);
        if (!copyright.includes('Copyright')) throw failure('SKILL_BUNDLE_LICENSE', `${id} copyright line is malformed`);
        const licenseBytes = readRegularFile(
            within(repository, license.licensePath, 'SKILL_BUNDLE_LICENSE', `${id}.license.licensePath`),
            maxLegalBytes, 'SKILL_BUNDLE_LICENSE', `${id}.license.licensePath`);
        const noticeBytes = readRegularFile(
            within(repository, license.noticePath, 'SKILL_BUNDLE_LICENSE', `${id}.license.noticePath`),
            maxLegalBytes, 'SKILL_BUNDLE_LICENSE', `${id}.license.noticePath`);
        const licenseDigest = sha256(licenseBytes);
        const noticeDigest = sha256(noticeBytes);
        // Shape first: a malformed license or NOTICE must report the licensing
        // defect itself, not merely that it diverges from the approved bytes.
        const licenseText = licenseBytes.toString('utf8');
        if (spdx === 'Apache-2.0' && !licenseText.includes('Apache License')) {
            throw failure('SKILL_BUNDLE_LICENSE', `${id} license text is not Apache-2.0`);
        }
        if (!noticeBytes.toString('utf8').includes(copyright)) {
            throw failure('SKILL_BUNDLE_LICENSE', `${id} NOTICE does not carry its copyright line`);
        }
        if (approved !== undefined) {
            if (!approved.scope.has(id)) {
                throw failure('SKILL_BUNDLE_LICENSE_REVIEW', `${id} is not listed in the approved license scope`);
            }
            if (license.licensePath !== approved.licensePath || licenseDigest !== approved.licenseSha256) {
                throw failure('SKILL_BUNDLE_LICENSE_REVIEW', `${id} LICENSE bytes differ from the approved bytes`);
            }
            if (license.noticePath !== approved.noticePath || noticeDigest !== approved.noticeSha256) {
                throw failure('SKILL_BUNDLE_LICENSE_REVIEW', `${id} NOTICE bytes differ from the approved bytes`);
            }
        }
        files.add(path);
        skills.push(Object.freeze({
            id, version, path, sha256: bodyDigest, bytes: body.byteLength,
            license: Object.freeze({
                spdx,
                copyright,
                licensePath: license.licensePath,
                licenseSha256: licenseDigest,
                noticePath: license.noticePath,
                noticeSha256: noticeDigest,
            }),
        }));
    }
    skills.sort((left, right) => (left.id < right.id ? -1 : left.id > right.id ? 1 : 0));
    return Object.freeze({
        schemaVersion: 1,
        bundleVersion,
        manifestSha256: sha256(manifestBytes),
        files: Object.freeze([...files].sort()),
        skills: Object.freeze(skills),
    });
}

// Static evidence only. A complete product gate must also run its offline CLI.
export function verifyProductSkillBundle(directory, manifestDigest, repositoryRoot) {
    const candidate = verifyProductPackage(directory, manifestDigest);
    const expected = verifySkillBundle({ sourceRoot: join(repositoryRoot, 'docs/assets/chipdeck/skills'), repositoryRoot });
    const installed = verifySkillBundle({ sourceRoot: join(candidate.directory, 'runtime/skills'), repositoryRoot: candidate.directory });
    if (installed.manifestSha256 !== expected.manifestSha256) {
        throw failure('SKILL_BUNDLE_SOURCE', 'packaged manifest differs from the reviewed source');
    }
    const paths = new Set(candidate.files);
    const approvedFiles = new Set(installed.files.map(path => 'runtime/skills/' + path));
    for (const path of [...approvedFiles, 'LICENSE', 'NOTICE']) {
        if (!paths.has(path)) throw failure('SKILL_BUNDLE_PATH', 'product manifest missing ' + path);
    }
    for (const path of paths) {
        if (/^runtime\/skills\/(?:.*\/)?SKILL\.md$/iu.test(path) && !approvedFiles.has(path)) {
            throw failure('SKILL_BUNDLE_PATH', 'unreviewed packaged skill ' + path);
        }
    }
    return Object.freeze({ ...installed, packageManifestDigest: candidate.manifestDigest });
}
