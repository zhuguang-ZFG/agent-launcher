import { createHash } from 'node:crypto';
import { constants, copyFileSync, lstatSync, mkdirSync, readdirSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

// Build-time byte checks only. Authentication of the external maintenance
// envelope and execution under HostAuthority remain separate release gates.
const root = fileURLToPath(new URL('../../', import.meta.url));
const marker = 'maintenance-package-manifest.json';
const index = 'maintenance-runtime.json';
const digest = bytes => createHash('sha256').update(bytes).digest('hex');
const json = path => JSON.parse(readFileSync(path, 'utf8'));
const sourceJson = path => json(join(root, path));
const domains = ['sessions', 'operations', 'artifacts', 'knowledge', 'extensions', 'prompts', 'memory', 'models', 'credentials', 'workspaces'];
const requiredService = ['data-lifecycle-service.mjs', 'help/maintenance.md', 'licenses/node.txt', 'licenses/dotnet.txt',
    ...domains.map(domain => 'adapters/' + domain + '.mjs')];

function check(ok, message) {
    if (!ok) throw new Error('MAINTENANCE_PACKAGE: ' + message);
}

function physicalDirectory(directory) {
    check(typeof directory === 'string' && directory.length, 'explicit directory required');
    const path = resolve(directory);
    check(lstatSync(path).isDirectory() && relative(path, realpathSync.native(path)) === '', 'linked directory: ' + path);
    return path;
}

function entry(directory, path) {
    const file = join(directory, path);
    const stats = lstatSync(file);
    check(stats.isFile() && stats.nlink === 1, 'linked or non-regular file: ' + path);
    return { path, size: stats.size, sha256: digest(readFileSync(file)) };
}

// Always discover paths on disk before comparing an inventory. No string
// supplied by a manifest is used to locate a file outside this enumeration.
function inventory(directory, omit) {
    const files = new Map();
    const keys = new Set();
    function visit(prefix) {
        for (const name of readdirSync(join(directory, prefix))) {
            const path = prefix + name;
            const key = path.toUpperCase();
            check(/^[a-z0-9._-]+$/i.test(name) && !name.endsWith('.') && !/^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\.|$)/i.test(name)
                && !keys.has(key), 'unsafe or duplicate path: ' + path);
            keys.add(key);
            const stat = lstatSync(join(directory, path));
            check(!stat.isSymbolicLink(), 'linked path: ' + path);
            if (stat.isDirectory()) visit(path + '/');
            else if (path !== omit) files.set(path, entry(directory, path));
        }
    }
    visit('');
    return files;
}

function match(actual, expected) {
    check(Array.isArray(expected) && actual.size === expected.length, 'inventory size mismatch');
    const seen = new Set();
    for (const { path, size, sha256 } of expected) {
        const file = actual.get(path);
        check(!seen.has(path) && file && file.sha256 === sha256 && file.size === size, 'inventory mismatch: ' + path);
        seen.add(path);
    }
}

function checkService(manifest, files, sourceCommit) {
    const { min, max } = manifest.schemaRange ?? {};
    check(manifest.schemaVersion === 1 && manifest.sourceCommit === sourceCommit, 'S13 service source commit mismatch');
    check(Number.isSafeInteger(min) && min > 0 && Number.isSafeInteger(max) && max >= min, 'invalid S13 schema range');
    for (const path of requiredService) check(files.get(path)?.size > 0, 'missing S13 component: ' + path);
    for (const path of files.keys()) check(requiredService.includes(path) || /^(lib\/.+\.(mjs|js|json|node)|licenses\/.+\.txt)$/.test(path),
        'unexpected service component: ' + path);
    match(files, manifest.files);
}

function manifestBytes(directory, sourceCommit, frozen) {
    const schema = sourceJson('runtime/distribution-schema.json');
    const { productName: product, version, protocolMajor } = sourceJson('runtime/product.json');
    const host = sourceJson('runtime/dotnet-host.json');
    const { node } = sourceJson('runtime/dependencies.json');
    check(typeof sourceCommit === 'string' && new RegExp(schema.$defs.commit.pattern).test(sourceCommit), 'invalid source commit');
    check(product === schema.properties.product.const && new RegExp(schema.$defs.version.pattern).test(version) &&
        Number.isSafeInteger(protocolMajor) && protocolMajor > 0 && host.runtimeIdentifier === 'win-x64', 'invalid product identity');
    const files = inventory(directory, marker);
    if (frozen !== undefined) match(files, frozen);
    for (const path of ['runtime/product.json', 'LICENSE', 'NOTICE']) {
        check(files.get(path)?.size && files.get(path).sha256 === digest(readFileSync(join(root, path))), 'source mismatch: ' + path);
    }
    check(files.get('runtime/node.exe')?.size && files.get('runtime/node.exe').sha256 === node.executableSha256, 'Node digest mismatch');
    const guard = 'omp-memory-guard.mjs';
    check(files.get('runtime/' + guard)?.sha256 === digest(readFileSync(join(root, 'src/AgentLauncher.Windows', guard))),
        'Host content mismatch: ' + guard);
    const deps = json(join(directory, 'runtime/AgentLauncher.Host.deps.json'));
    const target = deps.targets?.[deps.runtimeTarget?.name];
    const pack = target?.['runtimepack.Microsoft.NETCore.App.Runtime.win-x64/' + host.runtimeVersion];
    check(pack?.native?.['createdump.exe'], 'missing win-x64 runtimepack createdump.exe declaration');
    const declared = new Set(['runtime/AgentLauncher.Host.exe', 'runtime/AgentLauncher.Host.deps.json',
        'runtime/AgentLauncher.Host.runtimeconfig.json', 'runtime/' + guard]);
    for (const library of Object.values(target)) {
        for (const name of [...Object.keys(library.runtime ?? {}), ...Object.keys(library.native ?? {})]) {
            check((name === 'createdump.exe' || /^[^/]+\.dll$/i.test(name)) && files.get('runtime/' + name)?.size > 0,
                'unexpected or missing Host dependency: ' + name);
            declared.add('runtime/' + name);
        }
    }
    const service = new Map();
    for (const [path, file] of files) {
        if (path.startsWith('service/')) {
            if (path !== 'service/' + index) service.set(path.slice(8), file);
        } else check(['runtime/product.json', 'runtime/node.exe', 'LICENSE', 'NOTICE'].includes(path) || declared.has(path),
            'unexpected payload: ' + path);
    }
    check(files.has('service/' + index), 'missing S13 DataLifecycleService and domain adapters inventory');
    checkService(json(join(directory, 'service', index)), service, sourceCommit);
    for (const path of schema['x-requiredFiles'].filter(path => /^runtime\/(?:AgentLauncher\.Host\.|[^/]+\.dll$)/i.test(path))) {
        check(files.get(path)?.size > 0, 'missing Host component: ' + path);
    }
    const options = json(join(directory, 'runtime/AgentLauncher.Host.runtimeconfig.json')).runtimeOptions;
    check(options?.tfm === 'net10.0' && !('framework' in options) && !('frameworks' in options) &&
        options.includedFrameworks?.some(f => f.name === 'Microsoft.NETCore.App' && f.version === host.runtimeVersion) &&
        deps.runtimeTarget?.name?.endsWith('/win-x64'), 'self-contained win-x64 Host required');
    const ordered = [...files.keys()].sort().map(path => files.get(path));
    return Buffer.from(JSON.stringify({ schemaVersion: 1, phase: 'product', payloadRole: 'maintenance', product, version,
        sourceCommit, target: 'win-x64', protocolMajor, files: ordered }, null, 2) + '\n');
}

export function verifyMaintenancePackage(directory, expectedManifestDigest, { sourceCommit }) {
    const target = physicalDirectory(directory);
    const manifestPath = join(target, marker);
    const stat = lstatSync(manifestPath);
    check(stat.isFile() && stat.nlink === 1, 'linked or invalid manifest');
    const bytes = readFileSync(manifestPath);
    check(digest(bytes) === expectedManifestDigest, 'manifest digest mismatch');
    check(bytes.equals(manifestBytes(target, sourceCommit)), 'maintenance manifest mismatch');
    return { directory: target, manifestPath, manifestDigest: expectedManifestDigest, files: JSON.parse(bytes).files.map(file => file.path) };
}

export function writeMaintenanceManifest(directory, { sourceCommit, files }) {
    const target = physicalDirectory(directory);
    check(Array.isArray(files), 'frozen inventory required');
    const bytes = manifestBytes(target, sourceCommit, files);
    writeFileSync(join(target, marker), bytes, { flag: 'wx' });
    return verifyMaintenancePackage(target, digest(bytes), { sourceCommit });
}

// Consume the compiled S13 handoff and reuse the exact self-contained F06
// Host publish. Neither the coordinator manifest nor a bootstrap is embedded.
export function buildMaintenancePackage(directory, { productDirectory, sourceCommit, serviceDirectory = join(root, 'artifacts/maintenance-runtime') }) {
    const service = resolve(serviceDirectory);
    check(lstatSync(join(service, index), { throwIfNoEntry: false }),
        'S13 maintenance runtime missing: compiled DataLifecycleService and domain adapters required in ' + service);
    const serviceFiles = inventory(physicalDirectory(service));
    const indexEntry = serviceFiles.get(index);
    check(indexEntry, 'missing S13 service index');
    serviceFiles.delete(index);
    checkService(json(join(service, index)), serviceFiles, sourceCommit);
    serviceFiles.set(index, indexEntry);

    const product = physicalDirectory(productDirectory);
    const host = physicalDirectory(join(product, 'runtime/coordinator-payload'));
    const hostFiles = inventory(host);
    check(hostFiles.delete('payload-manifest.json'), 'missing F06 manifest');
    const manifest = json(join(host, 'payload-manifest.json'));
    check(manifest.schemaVersion === 1 && manifest.runtimeIdentifier === 'win-x64' && manifest.selfContained === true &&
        manifest.runtimeVersion === sourceJson('runtime/dotnet-host.json').runtimeVersion && manifest.entryPoint === 'AgentLauncher.Host.exe' &&
        manifest.protocolVersion === sourceJson('runtime/product.json').protocolMajor, 'incompatible Host manifest');
    match(hostFiles, manifest.files.map(({ path, length, sha256 }) => ({ path, size: length, sha256 })));

    const target = resolve(directory);
    physicalDirectory(dirname(target));
    for (const source of [service, product]) {
        const path = relative(source, target);
        check(path === '..' || path.startsWith('..' + sep), 'maintenance output must be independent of inputs');
    }
    mkdirSync(target);
    try {
        const files = [];
        function copy(source, file, prefix = '') {
            const path = prefix + file.path;
            mkdirSync(dirname(join(target, path)), { recursive: true });
            copyFileSync(join(source, file.path), join(target, path), constants.COPYFILE_EXCL);
            files.push({ ...file, path });
        }
        for (const file of serviceFiles.values()) copy(service, file, 'service/');
        for (const file of hostFiles.values()) copy(host, file, 'runtime/');
        for (const path of ['runtime/product.json', 'LICENSE', 'NOTICE']) copy(root, entry(root, path));
        copy(product, entry(product, 'runtime/node.exe'));
        return writeMaintenanceManifest(target, { sourceCommit, files });
    } catch (error) {
        rmSync(target, { recursive: true, force: true });
        throw error;
    }
}
