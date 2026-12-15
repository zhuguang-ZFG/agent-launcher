import { spawnSync } from 'node:child_process';
import { constants, copyFileSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, isAbsolute, join, relative, resolve, sep } from 'node:path';
import { probeKiCadCli } from './package-hardware.mjs';
import { verifyProductLayout } from './product-package.mjs';

// Run this test controller in a separate Node process so the loopback server
// can respond while the synchronous release gate waits. No checkout imports.
async function projectReadTurn() {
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
            const cli = execFile(process.execPath, [process.argv[2], 'agent', 'run', '--mode', 'build', '--skill', 'build-diagnose',
                '--operation-id', operationId, '--json'], { windowsHide: true, timeout: 60_000 },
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
    return result.stdout.trim();
}

// This component probe is also usable before sealing a product. It does not
// establish the presence or identity of the entire distribution on its own.
export function probeRelocatedRuntime(directory, { version, nodeVersion }, root) {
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
        const nodeIdentity = run(node, ['--version'], cwd, env);
        if (nodeIdentity !== 'v' + nodeVersion) throw new Error('Relocated Node version mismatch');
        const hostIdentity = run(host, ['--version'], cwd, env);
        if (hostIdentity.split('+')[0] !== 'ChipDeck Host ' + version) throw new Error('Relocated Host version mismatch');
        const turn = JSON.parse(run(node, ['--input-type=module', '-', cli], cwd, env,
            'await (' + projectReadTurn.toString() + ')();'));
        const hardware = probeKiCadCli(directory, root);
        return { nodeIdentity, hostIdentity, turn, hardware };
    } finally {
        rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
    }
}

export function executeRelocation({ directory, digest }, root) {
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
        const result = probeRelocatedRuntime(target, manifest, root);
        verifyProductLayout(target, digest);
        return { packageManifestDigest: digest, files: copy.files.length, isolatedChinesePath: true, developmentPath: false,
            ...result };
    } finally {
        rmSync(work, { recursive: true, force: true, maxRetries: 3 });
    }
}
