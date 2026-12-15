import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { existsSync, linkSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test, type TestContext } from 'node:test';
import { fileURLToPath, pathToFileURL } from 'node:url';

const repo = fileURLToPath(new URL('../../../', import.meta.url));
const digest = (content: string | Buffer) => createHash('sha256').update(content).digest('hex');
const sourceCommit = 'a'.repeat(40);
const domains = ['sessions', 'operations', 'artifacts', 'knowledge', 'extensions', 'prompts', 'memory', 'models', 'credentials', 'workspaces'];

// Synthetic F06 and S13 inventories. These bytes are never executed or signed.
async function fixture(t: TestContext) {
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'embit-S16-'));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const productDirectory = join(root, 'product');
    const host = join(productDirectory, 'runtime/coordinator-payload');
    const service = join(root, 'artifacts/maintenance-runtime');
    const directory = join(root, 'maintenance');
    function write(path: string, content: string | Buffer) {
        mkdirSync(dirname(path), { recursive: true });
        writeFileSync(path, content);
    }
    const module = 'scripts/lib/maintenance-package.mjs';
    for (const path of [module, 'runtime/product.json', 'runtime/dotnet-host.json', 'runtime/distribution-schema.json', 'LICENSE', 'NOTICE'])
        write(join(root, path), readFileSync(join(repo, path)));
    write(join(root, 'runtime/dependencies.json'), JSON.stringify({ node: { version: '24.14.0', executableSha256: digest('node') } }));
    write(join(productDirectory, 'runtime/node.exe'), 'node');
    write(join(root, 'src/AgentLauncher.Windows/omp-memory-guard.mjs'), 'omp-memory-guard.mjs');
    const libraries = ['AgentLauncher.Host.dll', 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'System.Private.CoreLib.dll', 'clrjit.dll'];
    const files = ['AgentLauncher.Host.exe', ...libraries, 'createdump.exe', 'omp-memory-guard.mjs',
        'AgentLauncher.Host.runtimeconfig.json', 'AgentLauncher.Host.deps.json'].map(path => {
        let content = path;
        if (path.endsWith('.runtimeconfig.json')) content = JSON.stringify({ runtimeOptions: { tfm: 'net10.0',
            includedFrameworks: [{ name: 'Microsoft.NETCore.App', version: '10.0.15' }] } });
        if (path.endsWith('.deps.json')) content = JSON.stringify({ runtimeTarget: { name: 'test/win-x64' }, targets: {
            'test/win-x64': { 'runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.15': {
                native: { 'createdump.exe': {} }, runtime: Object.fromEntries(libraries.map(name => [name, {}])) } } } });
        write(join(host, path), content);
        return { path, length: Buffer.byteLength(content), sha256: digest(content) };
    });
    write(join(host, 'payload-manifest.json'), JSON.stringify({ schemaVersion: 1, runtimeIdentifier: 'win-x64', selfContained: true,
        entryPoint: 'AgentLauncher.Host.exe', runtimeVersion: '10.0.15', protocolVersion: 1, files }));
    const inputs = ['data-lifecycle-service.mjs', 'help/maintenance.md', 'licenses/node.txt', 'licenses/dotnet.txt',
        ...domains.map(domain => 'adapters/' + domain + '.mjs')].map(path => {
        write(join(service, path), path);
        return { path, size: Buffer.byteLength(path), sha256: digest(path) };
    });
    const freeze = (commit = sourceCommit) => write(join(service, 'maintenance-runtime.json'), JSON.stringify({ schemaVersion: 1,
        sourceCommit: commit, schemaRange: { min: 1, max: 2 }, files: inputs }));
    freeze();
    const api: typeof import('../../../scripts/lib/maintenance-package.mjs') = await import(pathToFileURL(join(root, module)).href);
    const build = () => api.buildMaintenancePackage(directory, { productDirectory, sourceCommit });
    return { ...api, build, directory, service, productDirectory, host, freeze, inputs };
}

test('S16 independent manifest survives removal of build inputs and rejects cross-role replay', async t => {
    const { build, directory, service, productDirectory, verifyMaintenancePackage } = await fixture(t);
    const result = build();
    for (const input of [productDirectory, service]) rmSync(input, { recursive: true });
    const verify = (hash = result.manifestDigest, commit = sourceCommit) => verifyMaintenancePackage(directory, hash, { sourceCommit: commit });
    assert.deepEqual(verify(), result);
    const manifest = JSON.parse(readFileSync(result.manifestPath, 'utf8'));
    assert.equal(manifest.payloadRole, 'maintenance');
    assert.equal(manifest.phase, 'product');
    assert.equal(manifest.sourceCommit, sourceCommit);
    assert.ok(result.files.includes('runtime/AgentLauncher.Host.exe'));
    assert.ok(!result.files.some((path: string) => path.includes('payload-manifest.json')));
    assert.throws(() => verify('b'.repeat(64)), /digest/);
    assert.throws(() => verify(result.manifestDigest, 'b'.repeat(40)), /commit|manifest/);
    for (const patch of [{ payloadRole: 'product' }, { payloadRole: 'machine-coordinator' }, { protocolMajor: 42 },
        { target: 'win-arm64' }, { files: [...manifest.files, manifest.files[0]] }, { files: manifest.files.slice(1) }]) {
        const forged = JSON.stringify({ ...manifest, ...patch }, null, 2) + '\n';
        writeFileSync(result.manifestPath, forged);
        assert.throws(() => verify(digest(forged)), /manifest|inventory/);
    }
});

test('S16 absent or stale S13 input and incomplete service, domain, help or license block staging', async t => {
    const { build, directory, service, inputs, freeze } = await fixture(t);
    freeze('c'.repeat(40));
    assert.throws(build, /commit/);
    for (const path of ['data-lifecycle-service.mjs', 'adapters/credentials.mjs', 'help/maintenance.md', 'licenses/node.txt']) {
        const index = inputs.findIndex(file => file.path === path);
        const [removed] = inputs.splice(index, 1);
        freeze();
        rmSync(join(service, path));
        assert.throws(build, error => String(error).includes(path));
        assert.ok(!existsSync(directory));
        inputs.push(removed!);
        writeFileSync(join(service, path), path);
    }
    rmSync(service, { recursive: true });
    assert.throws(build, /DataLifecycleService.*adapters/);
});

test('S16 checks pinned Node and complete F06 and S13 input bytes before accepting a package', async t => {
    const { build, host, service, directory, productDirectory } = await fixture(t);
    for (const path of [join(host, 'clrjit.dll'), join(service, 'adapters/memory.mjs'), join(productDirectory, 'runtime/node.exe')]) {
        const original = readFileSync(path);
        writeFileSync(path, 'changed');
        assert.throws(build, /mismatch|differs/);
        assert.ok(!existsSync(directory));
        writeFileSync(path, original);
    }
    build();
    assert.throws(build, /exist|empty/i);
});

test('S16 rejects link, bootstrap, external envelope, unlisted files and replaced or removed dependencies', async t => {
    const { build, directory, verifyMaintenancePackage } = await fixture(t);
    const { manifestDigest } = build();
    const verify = () => verifyMaintenancePackage(directory, manifestDigest, { sourceCommit });
    for (const name of ['bootstrap.exe', 'maintenance-payload-envelope.json', 'release.sig', 'runtime/extra.dll']) {
        writeFileSync(join(directory, name), 'extra');
        assert.throws(verify);
        rmSync(join(directory, name));
    }
    const node = join(directory, 'runtime/node.exe');
    const linked = join(directory, 'runtime/node-copy.exe');
    linkSync(node, linked);
    assert.throws(verify, /link/);
    rmSync(linked);
    writeFileSync(node, 'fake');
    assert.throws(verify);
    rmSync(node);
    assert.throws(verify);
});

test('S16 requires separate output, a frozen inventory and a non-overwriting manifest write', async t => {
    const { build, directory, productDirectory, buildMaintenancePackage, writeMaintenanceManifest } = await fixture(t);
    assert.throws(() => buildMaintenancePackage(join(productDirectory, 'offline'), { productDirectory, sourceCommit }), /independent/);
    const { manifestPath, manifestDigest } = build();
    const { files } = JSON.parse(readFileSync(manifestPath, 'utf8'));
    const write = () => writeMaintenanceManifest(directory, { sourceCommit, files });
    assert.throws(write, /exist/i);
    assert.equal(digest(readFileSync(manifestPath)), manifestDigest);
    rmSync(manifestPath);
    const original = files[0].path;
    files[0].path = '../escape';
    assert.throws(write, /inventory/);
    assert.ok(!existsSync(manifestPath));
    files[0].path = original;
    files.reverse();
    assert.equal(write().manifestDigest, manifestDigest);
});

test('S16 rechecks self-contained Host configuration even when the F06 inventory was refreshed', async t => {
    const { build, host, directory } = await fixture(t);
    const path = 'AgentLauncher.Host.runtimeconfig.json';
    const value = JSON.stringify({ runtimeOptions: { tfm: 'net10.0', framework: { name: 'Microsoft.NETCore.App' } } });
    writeFileSync(join(host, path), value);
    const marker = join(host, 'payload-manifest.json');
    const manifest = JSON.parse(readFileSync(marker, 'utf8'));
    const file = manifest.files.find((entry: { path: string }) => entry.path === path);
    file.length = Buffer.byteLength(value);
    file.sha256 = digest(value);
    writeFileSync(marker, JSON.stringify(manifest));
    assert.throws(build, /self-contained/);
    assert.ok(!existsSync(directory));
});

test('S16 consumes only the selected S13 run and preserves published Host dependencies', async t => {
    const { buildMaintenancePackage, directory, productDirectory, service, build } = await fixture(t);
    const serviceDirectory = join(dirname(service), 'run-specific');
    renameSync(service, serviceDirectory);
    assert.throws(build, /S13 maintenance runtime missing/);
    const result = buildMaintenancePackage(directory, { productDirectory, sourceCommit, serviceDirectory });
    assert.ok(result.files.includes('runtime/createdump.exe'));
    assert.ok(result.files.includes('runtime/omp-memory-guard.mjs'));
});

test('S16 rejects a missing .NET component or changed guard even with a refreshed F06 inventory', async t => {
    const { build, host } = await fixture(t);
    const marker = join(host, 'payload-manifest.json');
    const manifest = JSON.parse(readFileSync(marker, 'utf8'));
    const guard = manifest.files.find((file: { path: string }) => file.path === 'omp-memory-guard.mjs');
    writeFileSync(join(host, guard.path), 'changed');
    guard.length = 7;
    guard.sha256 = digest('changed');
    writeFileSync(marker, JSON.stringify(manifest));
    assert.throws(build, /omp-memory-guard/);
    writeFileSync(join(host, guard.path), guard.path);
    guard.length = guard.path.length;
    guard.sha256 = digest(guard.path);
    manifest.files = manifest.files.filter((file: { path: string }) => file.path !== 'createdump.exe');
    rmSync(join(host, 'createdump.exe'));
    writeFileSync(marker, JSON.stringify(manifest));
    assert.throws(build, /createdump/);
});
