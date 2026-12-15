import { spawnSync } from 'node:child_process';
import { constants, copyFileSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, isAbsolute, join, relative, resolve, sep } from 'node:path';
import { pathToFileURL } from 'node:url';
import { probeKiCadCli } from './package-hardware.mjs';
import { verifyProductLayout } from './product-package.mjs';

// Run this test controller in a separate Node process so the loopback server
// can respond while the synchronous release gate waits. No checkout imports.
async function projectReadTurn(options) {
    const { createServer } = await import('node:http');
    const { execFile } = await import('node:child_process');
    const { randomUUID, createHash } = await import('node:crypto');
    const { writeFileSync, readFileSync } = await import('node:fs');
    const { join } = await import('node:path');
    const assert = (await import('node:assert/strict')).default;
    const marker = randomUUID();
    const operationId = randomUUID();
    const requests = [];
    const server = createServer((request, response) => {
        let body = '';
        request.setEncoding('utf8');
        request.on('data', chunk => { body += chunk; });
        request.on('end', () => {
            if (request.url !== '/v1/chat/completions' || request.method !== 'POST' || requests.length >= 2) {
                response.writeHead(400).end();
                return;
            }
            requests.push(JSON.parse(body));
            response.writeHead(200, { 'content-type': 'text/event-stream', 'cache-control': 'no-cache' });
            const chunk = (delta, finish_reason = null) => response.write('data: ' + JSON.stringify({
                id: 'probe', object: 'chat.completion.chunk', created: 1, model: 'probe', choices: [{ index: 0, delta, finish_reason }],
            }) + '\n\n');
            if (requests.length === 1) {
                chunk({ role: 'assistant', content: null, tool_calls: [{ index: 0, id: 'read1', type: 'function',
                    function: { name: 'project_read', arguments: JSON.stringify({ path: 'README.md' }) } }] });
                chunk({}, 'tool_calls');
            } else {
                chunk({ role: 'assistant', content: '工程读取完成' });
                chunk({}, 'stop');
            }
            response.end('data: [DONE]\n\n');
        });
    });
    await new Promise((ready, reject) => server.once('error', reject).listen(0, '127.0.0.1', ready));
    try {
        const agent = process.env.EMBIT_CODING_AGENT_DIR;
        writeFileSync(join(agent, 'models.json'), JSON.stringify({ providers: { loopback: {
            baseUrl: 'http://127.0.0.1:' + server.address().port + '/v1', api: 'openai-completions', apiKey: 'fixture',
            models: [{ id: 'probe', name: 'Probe', contextWindow: 8192, maxTokens: 256 }],
        } } }));
        writeFileSync(join(agent, 'settings.json'), JSON.stringify({ defaultProvider: 'loopback', defaultModel: 'probe' }));
        writeFileSync('README.md', marker, { flag: 'wx' });
        const output = await new Promise((done, reject) => {
            const args = ['agent', 'run', '--mode', 'build', '--skill', 'build-diagnose', '--operation-id', operationId, '--json'];
            const executable = options ? join(process.env.SystemRoot, 'System32/cmd.exe') : process.execPath;
            // Only fixed switches and the generated UUID go through cmd.exe.
            const argv = options ? ['/d', '/v:off', '/s', '/c', '""%RELOCATED_ENTRY%" ' + args.join(' ') + '"'] : [process.argv[2], ...args];
            const cli = execFile(executable, argv, { windowsHide: true, timeout: 60_000,
                windowsVerbatimArguments: Boolean(options), env: { ...process.env, ...options } },
                (error, stdout) => error ? reject(new Error('Agent CLI failed: ' + error.code)) : done(stdout));
            cli.stdin.end('Read README.md with project_read.');
        });
        const receipt = JSON.parse(output);
        assert.equal(receipt.state, 'completed');
        assert.equal(receipt.operationId, operationId);
        assert.equal(requests.length, 2);
        const [first, second] = requests;
        assert.ok(!JSON.stringify(first).includes(marker));
        assert.ok(first.messages.some(message => message.role === 'system' && JSON.stringify(message.content).includes('构建失败定位')));
        assert.ok(first.tools.some(tool => tool.function?.name === 'project_read'));
        const messages = second.messages.filter(message => message.role === 'tool');
        assert.equal(messages.length, 1);
        assert.equal(messages[0].tool_call_id, 'read1');
        assert.ok(JSON.stringify(messages[0].content).includes(marker));
        assert.equal(readFileSync('README.md', 'utf8'), marker);
        console.log(JSON.stringify({ operationId, state: receipt.state, requests: requests.length, tool: 'project_read',
            model: 'loopback-fixture', contentSha256: createHash('sha256').update(marker).digest('hex') }));
    } finally {
        server.closeAllConnections();
        server.close();
    }
}

function run(program, args, cwd, env, input) {
    const result = spawnSync(program, args, { cwd, env, input, encoding: 'utf8', timeout: input ? 75_000 : 20_000,
        windowsHide: true, maxBuffer: 1024 * 1024 });
    if (result.error || result.status !== 0) throw new Error('Relocated ' + (input ? 'Pi project turn' : 'version check') +
        ' failed (' + (result.error?.code ?? result.status) + ')');
    return result;
}

// Match the actual load records emitted by the pinned self-contained Host.
// A deps.json listing or a successful file existence check is insufficient.
export function verifyRelocatedHostTrace(directory, trace) {
    const runtime = join(directory, 'runtime');
    const lines = trace.split(/\r?\n/u);
    const expected = [
        [/^Resolved fxr \[(.+)\]\.\.\.$/u, 'hostfxr.dll'],
        [/^Executing as a self-contained app as per config file \[(.+)\]$/u, 'AgentLauncher.Host.runtimeconfig.json'],
        [/^Loaded library from (.+hostpolicy\.dll)$/iu, 'hostpolicy.dll'],
        [/^CoreCLR path = '(.+)', CoreCLR dir = /u, 'coreclr.dll'],
    ];
    for (const [pattern, file] of expected) {
        const paths = lines.map(line => line.match(pattern)?.[1]).filter(Boolean);
        if (paths.length !== 1 || paths[0] !== join(runtime, file)) {
            throw new Error('Relocated Host runtime did not resolve ' + file + ' from the package');
        }
    }
    return ['hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll'];
}

// Observe both Node entrypoints from inside the actual command launcher.
// Keep the controller outside NODE_OPTIONS so it cannot supply either receipt.
async function observeEntry(directory, cwd) {
    const { join, dirname, relative } = await import('node:path');
    const { writeFileSync } = await import('node:fs');
    const assert = (await import('node:assert/strict')).default;
    assert.equal(relative(join(directory, 'runtime/node.exe'), process.execPath), '');
    assert.ok(!process.env.PATH && !process.env.NODE_PATH);
    assert.equal(process.permission.has('fs.read', dirname(directory)), false);
    assert.equal(process.permission.has('fs.write', directory), false);
    const entry = relative(directory, process.argv[1]).replaceAll('\\', '/');
    if (entry === 'dist/bundle/cli.js') {
        assert.equal(relative(directory, process.env.PI_PACKAGE_DIR), '');
        assert.equal(relative(join(directory, 'runtime'), process.env.EMBIT_CLI_RUNTIME_ROOT), '');
    }
    if (entry === 'app/bin/embit.mjs' || entry === 'dist/bundle/cli.js') {
        writeFileSync(join(cwd, entry.endsWith('.mjs') ? 'cli.entry' : 'pi.entry'), entry, { flag: 'wx' });
    }
}

function standaloneEnvironment(directory, cwd) {
    mkdirSync(join(cwd, '.git'));
    const observer = join(cwd, 'observe.mjs');
    writeFileSync(observer, 'await (' + observeEntry.toString() + ')(' + JSON.stringify(directory) + ',' + JSON.stringify(cwd) + ');', { flag: 'wx' });
    const options = ['--permission', '--allow-child-process', '--no-global-search-paths',
        '--allow-fs-read=' + JSON.stringify(directory), '--allow-fs-read=' + JSON.stringify(cwd),
        '--allow-fs-write=' + JSON.stringify(cwd), '--import=' + pathToFileURL(observer).href];
    // Pi checks ancestor skill directories even when discovery is disabled.
    for (let parent = dirname(cwd); ; parent = dirname(parent)) {
        const skills = join(parent, '.agents/skills');
        if (lstatSync(skills, { throwIfNoEntry: false })) throw new Error('Relocation requires TEMP without inherited skills');
        options.push('--allow-fs-read=' + JSON.stringify(skills));
        if (dirname(parent) === parent) break;
    }
    return { RELOCATED_ENTRY: join(directory, 'embit.cmd'), NODE_OPTIONS: options.join(' ') };
}

// This component probe is also usable before sealing a product. It does not
// establish the presence or identity of the entire distribution on its own.
export function probeRelocatedRuntime(directory, { version, nodeVersion }, root, standalone = false) {
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 只读工程 '));
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '',
        HOME: cwd, USERPROFILE: cwd, TEMP: cwd, TMP: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming'),
        EMBIT_CLI_STATE_DIR: join(cwd, 'state'), EMBIT_CODING_AGENT_DIR: join(cwd, 'agent'), EMBIT_SESSION_DIR: join(cwd, 'sessions'),
        PI_OFFLINE: '1', PI_SKIP_VERSION_CHECK: '1', NO_PROXY: '127.0.0.1,localhost', DOTNET_MULTILEVEL_LOOKUP: '0' };
    try {
        for (const folder of [env.LOCALAPPDATA, env.APPDATA, env.EMBIT_CODING_AGENT_DIR]) mkdirSync(folder);
        const node = resolve(directory, 'runtime/node.exe');
        const host = resolve(directory, 'runtime/AgentLauncher.Host.exe');
        const cli = resolve(directory, 'app/bin/embit.mjs');
        const nodeIdentity = run(node, ['--version'], cwd, env).stdout.trim();
        if (nodeIdentity !== 'v' + nodeVersion) throw new Error('Relocated Node version mismatch');
        const hostResult = run(host, ['--version'], cwd, standalone ? { ...env, DOTNET_HOST_TRACE: '1' } : env);
        const hostIdentity = hostResult.stdout.trim();
        if (hostIdentity.split('+')[0] !== 'ChipDeck Host ' + version) throw new Error('Relocated Host version mismatch');
        const hostLibraries = standalone && verifyRelocatedHostTrace(directory, hostResult.stderr);
        const options = standalone ? standaloneEnvironment(directory, cwd) : null;
        const turn = JSON.parse(run(node, ['--input-type=module', '-', cli], cwd, env,
            'await (' + projectReadTurn.toString() + ')(' + JSON.stringify(options) + ');').stdout);
        if (standalone) {
            const entries = ['cli.entry', 'pi.entry'].map(file => readFileSync(join(cwd, file), 'utf8'));
            if (entries[0] !== 'app/bin/embit.mjs' || entries[1] !== 'dist/bundle/cli.js') throw new Error('Relocated entry mismatch');
            return { nodeIdentity, hostIdentity, turn, hostLibraries, launcher: 'embit.cmd', entries, globalSearchPaths: false };
        }
        const hardware = probeKiCadCli(directory, root);
        return { nodeIdentity, hostIdentity, turn, hardware };
    } finally {
        rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
    }
}

function relocate({ directory, digest }, root, standalone) {
    const original = verifyProductLayout(directory, digest);
    const temp = realpathSync.native(tmpdir());
    for (const parent of [root, original.directory]) {
        const rel = relative(realpathSync.native(parent), temp);
        if (!isAbsolute(rel) && rel !== '..' && !rel.startsWith('..' + sep)) throw new Error('Relocation requires TEMP outside the checkout and candidate');
    }
    const work = mkdtempSync(join(temp, 'Embit 搬迁 '));
    try {
        const target = join(work, '独立发行包');
        for (const file of [...original.files, 'package-manifest.json']) {
            const destination = join(target, file);
            mkdirSync(dirname(destination), { recursive: true });
            copyFileSync(join(original.directory, file), destination, constants.COPYFILE_EXCL);
        }
        const copy = verifyProductLayout(target, digest);
        const manifest = JSON.parse(readFileSync(copy.manifestPath));
        const result = probeRelocatedRuntime(target, manifest, root, standalone);
        verifyProductLayout(target, digest);
        verifyProductLayout(original.directory, digest);
        return { packageManifestDigest: digest, files: copy.files.length, isolatedChinesePath: true, developmentPath: false,
            ...result };
    } finally {
        rmSync(work, { recursive: true, force: true, maxRetries: 3 });
    }
}

export function executeRelocation(candidate, root) {
    return relocate(candidate, root, false);
}

export const relocateExecutors = [
    ['pre-publication/services-S16/S16/AP20.02/relocate-product-without-development-dependencies',
        (candidate, root) => relocate(candidate, root, true)],
];
