import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { cpSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { homedir } from 'node:os';

const root = fileURLToPath(new URL('../', import.meta.url));
const { values } = parseArgs({ options: { target: { type: 'string' }, 'source-commit': { type: 'string' } } });
const target = resolve(values.target ?? join(root, 'artifacts/maintenance-runtime'));
const parent = dirname(target);
const source = join(root, 'packages/workspace-service/src/maintenance');
const json = path => JSON.parse(readFileSync(join(root, path), 'utf8'));
const sha = bytes => createHash('sha256').update(bytes).digest('hex');
const run = (file, args) => execFileSync(file, args, { cwd: root, windowsHide: true, maxBuffer: 16 * 1024 * 1024 });
const commit = () => run('git', ['rev-parse', 'HEAD']).toString().trim();
const sourceCommit = commit();
if (!/^[a-f0-9]{40}$/.test(sourceCommit) || (values['source-commit'] ?? sourceCommit) !== sourceCommit)
    throw Error('Maintenance source commit mismatch');
if (lstatSync(target, { throwIfNoEntry: false })) throw Error('Maintenance output already exists');
const { node } = json('runtime/dependencies.json');
const host = json('runtime/dotnet-host.json');
const sdk = join(root, 'artifacts/toolchains/dotnet-' + host.sdkVersion);
const archive = resolve(process.env.CHIPDECK_NODE_ARCHIVE ?? (process.env.EMBIT_F03_TOOL_ARCHIVES
    ? join(process.env.EMBIT_F03_TOOL_ARCHIVES, 'node-win-x64.zip')
    : join(root, 'artifacts/runtime-cache', new URL(node.archive).pathname.split('/').at(-1))));
if (sha(readFileSync(archive)) !== node.sha256 || sha(readFileSync(process.execPath)) !== node.executableSha256 ||
    sha(readFileSync(join(sdk, 'dotnet.exe'))) !== host.executableSha256) throw Error('Maintenance toolchain digest mismatch');
const nodeLicense = run(join(process.env.SystemRoot, 'System32/tar.exe'), ['-xOf', archive, 'node-v' + node.version + '-win-x64/LICENSE']);
const runtime = join(process.env.NUGET_PACKAGES ?? join(homedir(), '.nuget/packages'),
    'microsoft.netcore.app.runtime.' + host.runtimeIdentifier, host.runtimeVersion);
const dotnetLicense = readFileSync(join(runtime, 'LICENSE.TXT'));
if (![nodeLicense, dotnetLicense].every(bytes => /permission is hereby granted/i.test(bytes))) throw Error('Runtime license missing');
mkdirSync(parent, { recursive: true });
if (relative(parent, realpathSync.native(parent))) throw Error('Maintenance output parent is linked');
const stage = mkdtempSync(join(parent, '.maintenance-'));
try {
    const service = join(stage, 'service');
    const lib = join(service, 'lib');
    const packages = join(root, 'packages');
    const config = join(stage, 'tsconfig.json');
    writeFileSync(config, JSON.stringify({ compilerOptions: {
        target: 'ES2022', module: 'ESNext', moduleResolution: 'Bundler', rootDir: packages, outDir: lib,
        rewriteRelativeImportExtensions: true, allowImportingTsExtensions: true, noCheck: true, types: [],
    }, files: [join(packages, 'workspace-service/src/backup/manifest.ts')] }));
    run(process.execPath, [join(root, 'node_modules/typescript/bin/tsc'), '-p', config]);
    writeFileSync(join(lib, 'package.json'), '{"type":"module"}\n');
    cpSync(join(packages, 'contracts/schemas'), join(lib, 'contracts/schemas'), { recursive: true });
    for (const name of ['data-lifecycle-service.mjs', 'adapters', 'help']) {
        cpSync(join(source, name), join(service, name), { recursive: true });
    }
    mkdirSync(join(service, 'licenses'));
    writeFileSync(join(service, 'licenses/node.txt'), nodeLicense);
    writeFileSync(join(service, 'licenses/dotnet.txt'), dotnetLicense);
    cpSync(join(runtime, 'THIRD-PARTY-NOTICES.TXT'), join(service, 'licenses/dotnet-third-party.txt'));
    const capabilities = JSON.parse(run(process.execPath, [join(service, 'data-lifecycle-service.mjs'), 'capabilities']));
    if (capabilities.domains.length !== 10 || capabilities.readOnly !== true) throw Error('Maintenance smoke failed');
    const files = [];
    for (const name of readdirSync(service, { recursive: true }).sort()) {
        const file = join(service, name);
        const stat = lstatSync(file);
        if (stat.isDirectory()) continue;
        if (!stat.isFile() || stat.nlink !== 1) throw Error('Linked maintenance runtime input');
        files.push({ path: name.replaceAll('\\', '/'), size: stat.size, sha256: sha(readFileSync(file)) });
    }
    const index = JSON.stringify({ schemaVersion: 1, sourceCommit, schemaRange: { min: 1, max: 1 }, files }, null, 2) + '\n';
    writeFileSync(join(service, 'maintenance-runtime.json'), index, { flag: 'wx' });
    if (commit() !== sourceCommit) throw Error('Maintenance source commit changed');
    renameSync(service, target);
    console.log(JSON.stringify({ target, sourceCommit, files: files.length, digest: sha(index) }));
} finally {
    rmSync(stage, { recursive: true, force: true });
}
