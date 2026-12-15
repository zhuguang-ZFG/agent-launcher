import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, linkSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test, type TestContext } from 'node:test';
import { fileURLToPath, pathToFileURL } from 'node:url';

const repo = fileURLToPath(new URL('../../../', import.meta.url));
const digest = (bytes: Buffer | string) => createHash('sha256').update(bytes).digest('hex');
const schema = JSON.parse(readFileSync(join(repo, 'runtime/distribution-schema.json'), 'utf8'));
const marker = 'package-manifest.json';

// Isolated synthetic build pins and payload. No package code is executed.
async function fixture(t: TestContext) {
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'embit-F13-'));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const directory = join(root, 'artifacts', '候选包');
    const module = 'scripts/lib/product-package.mjs';
    function write(path: string, content: string | Buffer) {
        mkdirSync(dirname(path), { recursive: true });
        writeFileSync(path, content);
    }
    const source = (path: string, value: unknown) => write(join(root, path), JSON.stringify(value));
    write(join(root, module), readFileSync(join(repo, module)));
    const pins = 'scripts/lib/platform-desktop-pins.mjs';
    write(join(root, pins), readFileSync(join(repo, pins)));
    source('runtime/distribution-schema.json', schema);
    const product = { productName: 'Embit', version: '1.0.0-alpha.1', buildNumber: 1, protocolMajor: 1 };
    source('runtime/product.json', product);
    source('runtime/pi-upstream.json', { commit: 'c'.repeat(40), source: { licenseSha256: digest('PI-LICENSE.txt') } });
    source('runtime/dotnet-host.json', { runtimeIdentifier: 'win-x64', runtimeVersion: '10.0.15' });
    source('runtime/dependencies.json', { node: { version: '24.14.0', executableSha256: digest('runtime/node.exe') } });
    const web = 'apps/desktop/resources/webview2-fixed';
    const webFile = 'webview2-fixed/msedgewebview2.exe';
    write(join(root, web, 'msedgewebview2.exe'), webFile);
    source('runtime/webview2-fixed.json', { schemaVersion: 1, directory: web, runtime: { kind: 'webview2-fixed-version',
        state: 'unprovisioned', architecture: 'x64', version: '1.0.0.0', sha256: digest('msedgewebview2.exe:' + digest(webFile) + '\n'),
        files: [{ path: 'msedgewebview2.exe', sha256: digest(webFile) }] } });
    source('docs/assets/chipdeck/manifest.json', { productName: product.productName, exports: { files: [
        { path: 'embit.ico', sha256: digest('resources/brand/embit.ico') },
    ] } });
    source('docs/assets/chipdeck/skills/manifest.json', { skills: [{ path: 'example/SKILL.md', sha256: digest('example') }] });
    source('docs/assets/chipdeck/skills/LICENSE-REVIEW.json', { synthetic: true });
    source('package-lock.json', {});
    for (const path of ['runtime/PI-PATCHES.md', 'LICENSE', 'NOTICE']) write(join(root, path), path);
    const payload = new Map<string, string | Buffer>();
    for (const path of schema['x-requiredFiles']) payload.set(path, path);
    payload.set('runtime/product.json', JSON.stringify(product));
    for (const name of ['package.json', 'app/package.json']) payload.set(name, JSON.stringify({ version: product.version }));
    for (const file of ['manifest.json', 'LICENSE-REVIEW.json']) {
        payload.set('runtime/skills/' + file, readFileSync(join(root, 'docs/assets/chipdeck/skills', file)));
    }
    payload.set('runtime/skills/example/SKILL.md', 'example');
    payload.set('sbom.json', JSON.stringify({ synthetic: true }));
    payload.set('runtime/AgentLauncher.Host.runtimeconfig.json', JSON.stringify({ runtimeOptions: { tfm: 'net10.0',
        includedFrameworks: [{ name: 'Microsoft.NETCore.App', version: '10.0.15' }] } }));
    payload.set('runtime/AgentLauncher.Host.deps.json', JSON.stringify({ runtimeTarget: { name: 'test/win-x64' } }));
    const entry = 'packages/workspace-service/src/bootstrap.ts';
    const index = JSON.stringify({ schemaVersion: 1, files: [{ path: entry, sha256: digest('runtime/workspace-runtime/' + entry) }] });
    payload.set('runtime/workspace-runtime/workspace-runtime.json', index);
    payload.set('runtime/workspace-runtime.sha256', digest(index));
    payload.set('product-files.json', JSON.stringify({ schemaVersion: 1, name: 'embit', version: product.version,
        files: Object.fromEntries(['runtime/AgentLauncher.Host.exe', 'app/bin/embit.mjs', 'dist/bundle/cli.js']
            .map(path => [path, digest(payload.get(path)!)])) }));
    const coordinator = 'runtime/coordinator-payload/';
    const files = ['AgentLauncher.Host.exe', 'AgentLauncher.Host.dll', 'AgentLauncher.Host.deps.json',
        'AgentLauncher.Host.runtimeconfig.json', 'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'System.Private.CoreLib.dll', 'clrjit.dll']
        .map(path => {
            const content = payload.get('runtime/' + path)!;
            payload.set(coordinator + path, content);
            return { path, length: Buffer.byteLength(content), sha256: digest(content) };
        });
    payload.set(coordinator + 'payload-manifest.json', JSON.stringify({ schemaVersion: 1, runtimeIdentifier: 'win-x64',
        runtimeVersion: '10.0.15', entryPoint: 'AgentLauncher.Host.exe', selfContained: true, protocolVersion: 1,
        resourceNamespaceVersion: 1, trustKind: 'admin-reviewed-digest', files }));
    for (const [path, content] of payload) write(join(directory, path), content);
    const api: typeof import('../../../scripts/lib/product-package.mjs') = await import(pathToFileURL(join(root, module)).href);
    const coordinatorManifestDigest = digest(api.coordinatorManifestBytes(join(directory, coordinator), 'a'.repeat(40)));
    function inputs() {
        return { files: [...payload].map(([path, content]) => ({ path, sha256: digest(content) })),
            sourceCommit: 'a'.repeat(40), sourceManifestDigest: digest('source'), schemaRange: { min: 1, max: 2 },
            coordinatorManifestDigest, maintenanceManifestDigest: digest('maintenance') };
    }
    return { ...api, directory, root, payload, inputs, source };
}

test('F13 candidate command copies a frozen payload once, verifies its destination and cleans failed staging', async t => {
    const { directory, root, inputs, verifyProductManifest } = await fixture(t);
    const build = 'scripts/lib/platform-build.mjs';
    for (const file of [build, 'scripts/lib/pi-source.mjs', 'scripts/prepare-pi-runtime.mjs', 'scripts/prepare-pi-model-data.mjs'])
        writeFileSync(join(root, file), readFileSync(join(repo, file)));
    const frozen = join(root, 'frozen.json');
    const output = join(root, 'artifacts', '产品 候选');
    const run = (out: string, file = frozen) => spawnSync(process.execPath, [join(root, build), 'candidate', out, directory, file],
        { cwd: root, encoding: 'utf8', windowsHide: true, timeout: 15000 });
    writeFileSync(frozen, JSON.stringify({ ...inputs(), sourceCommit: 'wrong' }));
    assert.match(run(output).stderr, /invalid source commit/);
    assert.deepEqual(readdirSync(dirname(output)), [directory.slice(dirname(directory).length + 1)]);
    writeFileSync(frozen, JSON.stringify(inputs()));
    assert.match(run(join(directory, 'nested')).stderr, /must be separate/);
    assert.match(run(output, join(directory, 'package.json')).stderr, /separate physical/);
    const result = run(output);
    assert.equal(result.status, 0, result.stderr);
    const receipt = JSON.parse(result.stdout);
    assert.equal(verifyProductManifest(output, receipt.manifestDigest, inputs()).directory, output);
    assert.ok(!existsSync(join(directory, marker)));
    assert.match(run(output).stderr, /new output directory/);
    writeFileSync(join(directory, 'embit.cmd'), 'changed');
    assert.match(run(output + '-other').stderr, /PRODUCT_PACKAGE_PAYLOAD/);
    assert.equal(verifyProductManifest(output, receipt.manifestDigest, inputs()).manifestDigest, receipt.manifestDigest);
});

test('AP13.07 seal one raw manifest and recheck the same bytes after relocation', async t => {
    const { directory, root, inputs, writeProductManifest, verifyProductManifest, verifyProductLayout } = await fixture(t);
    const receipt = writeProductManifest(directory, inputs());
    const bytes = readFileSync(receipt.manifestPath);
    assert.equal(receipt.manifestDigest, digest(bytes));
    const manifest = JSON.parse(bytes.toString());
    assert.deepEqual(Object.keys(manifest).sort(), [...schema.required].sort());
    assert.equal(manifest.sourceManifestDigest, inputs().sourceManifestDigest);
    assert.equal(manifest.patchLedgerSha256, digest('runtime/PI-PATCHES.md'));
    assert.ok(!receipt.files.includes(marker));
    assert.deepEqual(receipt.files, inputs().files.map(f => f.path).sort());
    for (const file of manifest.files) {
        assert.match(file.path, new RegExp(schema.properties.files.items.properties.path.pattern));
        assert.equal(file.size, readFileSync(join(directory, file.path)).byteLength);
    }
    assert.throws(() => writeProductManifest(directory, inputs()), /already exists/);
    const moved = join(root, '中文 空格');
    renameSync(directory, moved);
    writeFileSync(join(root, 'apps/desktop/resources/webview2-fixed/msedgewebview2.exe'), 'changed after build');
    assert.equal(verifyProductManifest(moved, receipt.manifestDigest, inputs()).manifestDigest, receipt.manifestDigest);
    assert.equal(verifyProductLayout(moved, receipt.manifestDigest).manifestDigest, receipt.manifestDigest);
    writeFileSync(join(moved, 'embit-desktop.exe'), 'tampered');
    assert.throws(() => verifyProductManifest(moved, receipt.manifestDigest, inputs()), /PRODUCT_PACKAGE_PAYLOAD/);
});

test('F13 product requires the independent coordinator role and verifies every nested Host file and CLI pin', async t => {
    const { directory, inputs, payload, writeProductManifest } = await fixture(t);
    assert.throws(() => writeProductManifest(directory, { ...inputs(), coordinatorManifestDigest: digest('other role') }), /coordinator manifest/);
    for (const path of ['runtime/coordinator-payload/AgentLauncher.Host.dll', 'app/bin/embit.mjs']) {
        const previous = payload.get(path)!;
        writeFileSync(join(directory, path), 'changed');
        payload.set(path, 'changed');
        assert.throws(() => writeProductManifest(directory, inputs()), /PRODUCT_PACKAGE_(?:IDENTITY|PAYLOAD)/);
        writeFileSync(join(directory, path), previous);
        payload.set(path, previous);
    }
    assert.ok(!existsSync(join(directory, marker)));
});

test('AP13.07 reject local fixed runtime drift even with a matching staged copy', async t => {
    const { root, directory, inputs, writeProductManifest } = await fixture(t);
    writeFileSync(join(root, 'apps/desktop/resources/webview2-fixed/msedgewebview2.exe'), 'drift');
    assert.throws(() => writeProductManifest(directory, inputs()), /provisioned fixed WebView2/);
    assert.ok(!existsSync(join(directory, marker)));
});

test('AP13.07 repinning a modified manifest cannot replace the build identity or raw representation', async t => {
    const { directory, inputs, writeProductManifest, verifyProductManifest } = await fixture(t);
    const receipt = writeProductManifest(directory, inputs());
    const bytes = readFileSync(receipt.manifestPath, 'utf8');
    for (const content of [bytes + ' ', bytes.replace(inputs().sourceCommit, 'b'.repeat(40))]) {
        writeFileSync(receipt.manifestPath, content);
        assert.throws(() => verifyProductManifest(directory, receipt.manifestDigest, inputs()), /PRODUCT_PACKAGE_MANIFEST_DIGEST/);
        assert.throws(() => verifyProductManifest(directory, digest(content), inputs()), /PRODUCT_PACKAGE_IDENTITY/);
    }
});

test('AP20.01 undeclared files, unsafe aliases, duplicate names and hard links fail before writing', async t => {
    const { directory, inputs, writeProductManifest } = await fixture(t);
    const frozen = inputs();
    for (const path of ['aux.txt', 'a:stream', 'a/../b', 'b.', 'file ', 'PACKAGE-MANIFEST.JSON', 'EMBIT.CMD']) {
        const files = [...frozen.files, { path, sha256: digest(path) }];
        assert.throws(() => writeProductManifest(directory, { ...frozen, files }), /PRODUCT_PACKAGE_ENTRY/);
    }
    const extra = join(directory, 'extra.exe');
    writeFileSync(extra, 'extra');
    assert.throws(() => writeProductManifest(directory, frozen), /PRODUCT_PACKAGE_PAYLOAD/);
    rmSync(extra);
    linkSync(join(directory, 'embit.cmd'), extra);
    assert.throws(() => writeProductManifest(directory, frozen), /PRODUCT_PACKAGE_LINK/);
    assert.ok(!existsSync(join(directory, marker)));
});

test('AP13.07 a matching inventory cannot excuse missing components, source-only or envelope files', async t => {
    const { directory, payload, inputs, writeProductManifest } = await fixture(t);
    for (const path of ['embit-desktop.exe', 'runtime/coreclr.dll', 'runtime/workspace-runtime.sha256', 'LICENSE', 'sbom.json']) {
        const bytes = payload.get(path)!;
        payload.delete(path);
        rmSync(join(directory, path));
        assert.throws(() => writeProductManifest(directory, inputs()), /missing or empty component/);
        payload.set(path, bytes);
        writeFileSync(join(directory, path), bytes);
    }
    for (const path of ['source-manifest.json', 'payload-envelope.sig', 'release.json']) {
        payload.set(path, 'outside');
        writeFileSync(join(directory, path), 'outside');
        assert.throws(() => writeProductManifest(directory, inputs()), /external metadata/);
        rmSync(join(directory, path));
        payload.delete(path);
    }
    assert.ok(!existsSync(join(directory, marker)));
});

test('AP20.01 reject invalid roles and schema range, unprovisioned runtime and component drift', async t => {
    const { directory, payload, inputs, source, writeProductManifest } = await fixture(t);
    assert.throws(() => writeProductManifest(directory, { ...inputs(), schemaRange: { min: 3, max: 1 } }), /schema range/);
    assert.throws(() => writeProductManifest(directory, { ...inputs(), maintenanceManifestDigest: inputs().coordinatorManifestDigest }), /payload roles/);
    for (const path of ['sbom.json', 'app/package.json', 'runtime/node.exe', 'runtime/skills/example/SKILL.md', 'runtime/workspace-runtime.sha256',
        'runtime/AgentLauncher.Host.runtimeconfig.json', 'webview2-fixed/msedgewebview2.exe']) {
        const previous = payload.get(path)!;
        payload.set(path, '{}');
        writeFileSync(join(directory, path), '{}');
        assert.throws(() => writeProductManifest(directory, inputs()), /PRODUCT_PACKAGE_(?:IDENTITY|PAYLOAD)/);
        payload.set(path, previous);
        writeFileSync(join(directory, path), previous);
    }
    source('runtime/dotnet-host.json', { runtimeIdentifier: 'win-x64', runtimeVersion: '10.0.16' });
    assert.throws(() => writeProductManifest(directory, inputs()), /self-contained win-x64 Host|unexpected F06 coordinator/);
    source('runtime/webview2-fixed.json', { runtime: { version: '1.0.0.0', state: 'unprovisioned' } });
    assert.throws(() => writeProductManifest(directory, inputs()), /provisioned fixed WebView2/);
    assert.ok(!existsSync(join(directory, marker)));
});
