import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const repository = fileURLToPath(new URL('../../../', import.meta.url));

interface LockPackage {
    version?: string;
    integrity?: string;
}

interface LockFile {
    lockfileVersion?: number;
    packages?: Record<string, LockPackage>;
}

function readJson(path: string): any {
    return JSON.parse(readFileSync(join(repository, path), 'utf8'));
}

function versionParts(value: string): [number, number, number] {
    const parts = value.split('.').map(Number);
    return [parts[0] ?? 0, parts[1] ?? 0, parts[2] ?? 0];
}

function satisfiesCaret(requirement: string, version: string): boolean {
    const [requirementMajor, requirementMinor, requirementPatch] = versionParts(requirement);
    const [major, minor, patch] = versionParts(version);
    if (major !== requirementMajor) return false;
    if (minor !== requirementMinor) return minor > requirementMinor;
    return patch >= requirementPatch;
}

test('F12 desktop npm dependencies are pinned exactly and resolved by the workspace lockfile', () => {
    const lock: LockFile = readJson('package-lock.json');
    assert.equal(lock.lockfileVersion, 3);
    assert.ok(lock.packages?.['apps/desktop'], 'workspace entry for apps/desktop');
    const manifest = readJson('apps/desktop/package.json');
    const declared: Record<string, string> = { ...manifest.dependencies, ...manifest.devDependencies };
    delete declared['@chipdeck/contracts'];
    assert.ok(Object.keys(declared).length >= 9, 'every desktop dependency is checked');
    for (const [name, spec] of Object.entries(declared)) {
        assert.match(spec, /^\d+\.\d+\.\d+$/, `${name} must be an exact version`);
        const resolved: LockPackage | undefined = lock.packages?.[`node_modules/${name}`];
        assert.ok(resolved, `${name} must be resolved by package-lock.json`);
        assert.equal(resolved.version, spec, `${name} lock version`);
        assert.match(resolved.integrity ?? '', /^sha512-/, `${name} integrity`);
    }
});

test('F12 desktop cargo crates resolve to the committed lockfile versions', () => {
    const toml = readFileSync(join(repository, 'apps/desktop/src-tauri/Cargo.toml'), 'utf8');
    const lockText = readFileSync(join(repository, 'apps/desktop/src-tauri/Cargo.lock'), 'utf8');
    const locked = new Map<string, string>();
    for (const block of lockText.split('[[package]]').slice(1)) {
        const name = /name = "([^"]+)"/.exec(block)?.[1];
        const version = /version = "([^"]+)"/.exec(block)?.[1];
        if (name && version) locked.set(name, version);
    }
    assert.ok(locked.size > 300, 'Cargo.lock must contain the full crate graph');
    for (const name of ['tauri', 'tauri-build', 'serde', 'serde_json']) {
        const requirement = new RegExp(`^${name} = (?:\\{ version = )?"([^"]+)"`, 'm').exec(toml)?.[1];
        const version = locked.get(name);
        assert.ok(requirement, `${name} declared in Cargo.toml`);
        assert.ok(version, `${name} present in Cargo.lock`);
        assert.ok(satisfiesCaret(requirement!, version!), `${name} ${version} satisfies ${requirement}`);
    }
    assert.ok(locked.has('wry'), 'webview runtime crate stays in the locked graph');
});
