// Reusable isolated desktop smoke probe.
//
// Builds the probe in Probe.cs.txt against the candidate package's own
// Host/Core/Windows assemblies, starts a live same-SID HostSessionRuntime
// root in an isolated scratch tree, attaches one CLI session, then drives
// the candidate's embit-desktop.exe through desktop.ps1 (UIAutomation)
// until the visible authenticated status and refresh button appear. The
// probe asserts the desktop exits cleanly, the owner file is unchanged,
// the writer stays alive, and the session list shows the single idle
// session. No machine service and no production data are touched.
//
// Usage (all four arguments are required, no defaults are substituted):
//   node run.mjs --candidate <package-dir> --manifest-sha256 <64-hex>
//                --sdk <dotnet-sdk-dir> --evidence <new-evidence-dir>
//
// The expected SDK/runtime versions are read from the repository pin
// (runtime/dotnet-host.json), never from the candidate. The evidence
// directory must not already exist; the report is written there.
import fs from 'node:fs';
import path from 'node:path';
import assert from 'node:assert/strict';
import {createHash, randomUUID} from 'node:crypto';
import {spawn, spawnSync} from 'node:child_process';
import http from 'node:http';

const base = import.meta.dirname;
const repoRoot = path.resolve(base, '../../..');

function arg(name) {
    const i = process.argv.indexOf('--' + name);
    assert(i >= 0 && process.argv[i + 1], `missing required --${name}`);
    return process.argv.slice(i + 1)[0];
}

function sha256Text(text) {
    return createHash('sha256').update(text).digest('hex');
}

function startLoopbackModelServer(expectedApiKey) {
    const expectedAuthorization = `Bearer ${expectedApiKey}`;
    const state = {
        requestCount: 0,
        authorizationMatched: false,
        authorizationSha256: null,
        sawSecretInBody: false,
        requestBody: null,
        lastPath: null,
        lastMethod: null,
    };

    const server = http.createServer(async (request, response) => {
        if (request.method === 'GET' && request.url === '/__probe__') {
            response.writeHead(200, {'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store'});
            response.end(JSON.stringify({
                requestCount: state.requestCount,
                authorizationMatched: state.authorizationMatched,
                authorizationSha256: state.authorizationSha256,
            }));
            return;
        }

        if (request.method !== 'POST') {
            response.writeHead(404, {'content-type': 'application/json; charset=utf-8'});
            response.end(JSON.stringify({error: {message: 'not found'}}));
            return;
        }

        state.requestCount += 1;
        state.lastPath = String(request.url ?? '');
        state.lastMethod = String(request.method ?? '');
        const authorization = String(request.headers.authorization ?? '');
        state.authorizationMatched = authorization === expectedAuthorization;
        state.authorizationSha256 = sha256Text(authorization);

        let raw = '';
        request.setEncoding('utf8');
        for await (const part of request) raw += part;
        state.sawSecretInBody = raw.includes(expectedApiKey);
        try {
            state.requestBody = JSON.parse(raw);
        } catch {
            state.requestBody = null;
        }

        response.writeHead(200, {
            'content-type': 'text/event-stream; charset=utf-8',
            'cache-control': 'no-store',
            connection: 'close',
        });
        const send = (delta, finish_reason = null) => response.write('data: ' + JSON.stringify({
            id: 'probe-connection',
            object: 'chat.completion.chunk',
            created: 1,
            model: 'probe-model',
            choices: [{index: 0, delta, finish_reason}],
        }) + '\n\n');
        send({role: 'assistant', content: ''});
        send({content: 'probe-ok'});
        send({}, 'stop');
        response.end('data: [DONE]\n\n');
    });

    return new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(0, '127.0.0.1', () => {
            server.off('error', reject);
            const address = server.address();
            assert(address && typeof address === 'object', 'loopback server address unavailable');
            const baseUrl = `http://127.0.0.1:${address.port}/v1`;
            resolve({
                server,
                baseUrl,
                state,
                close: () => new Promise(done => {
                    server.closeAllConnections?.();
                    server.close(() => done());
                }),
            });
        });
    });
}

function runSyncCommand(work, env, label, exe, args, extra = {}) {
    const r = spawnSync(exe, args, {cwd: work, env: {...env, ...extra}, windowsHide: true, encoding: 'utf8', timeout: 120000});
    for (const stream of ['stdout', 'stderr']) fs.writeFileSync(path.join(work, label + '.' + stream), r[stream] || '');
    const record = {label, exe, args, exitCode: r.status};
    if (r.error) throw Object.assign(r.error, {record, stdout: r.stdout || '', stderr: r.stderr || ''});
    assert.equal(r.status, 0, label + ' ' + (r.stdout || '').slice(0, 1000) + ' ' + (r.stderr || '').slice(0, 500));
    return {record, stdout: (r.stdout || '').trim(), stderr: r.stderr || ''};
}

function runAsyncCommand(work, env, label, exe, args, extra = {}) {
    return new Promise((resolve, reject) => {
        const child = spawn(exe, args, {cwd: work, env: {...env, ...extra}, windowsHide: true});
        let stdout = '';
        let stderr = '';
        child.stdout.setEncoding('utf8');
        child.stderr.setEncoding('utf8');
        child.stdout.on('data', chunk => { stdout += chunk; });
        child.stderr.on('data', chunk => { stderr += chunk; });
        child.on('error', error => {
            fs.writeFileSync(path.join(work, label + '.stdout'), stdout);
            fs.writeFileSync(path.join(work, label + '.stderr'), stderr);
            reject(Object.assign(error, {record: {label, exe, args, exitCode: null}, stdout, stderr}));
        });
        child.on('close', (status, signal) => {
            fs.writeFileSync(path.join(work, label + '.stdout'), stdout);
            fs.writeFileSync(path.join(work, label + '.stderr'), stderr);
            const record = {label, exe, args, exitCode: status, signal};
            if (status !== 0) {
                reject(Object.assign(new Error(label + ' ' + stdout.slice(0, 1000) + ' ' + stderr.slice(0, 500)), {record, stdout, stderr}));
                return;
            }
            resolve({record, stdout: stdout.trim(), stderr});
        });
    });
}

export async function runDesktopProbe({candidate, manifestSha256, sdkDirectory, evidenceDirectory}) {
    const pkg = path.resolve(candidate);
    const pin = manifestSha256.toLowerCase();
    assert(/^[0-9a-f]{64}$/.test(pin), '--manifest-sha256 must be 64 lowercase hex chars');
    const sdk = path.resolve(sdkDirectory);
    const dotnet = path.join(sdk, 'dotnet.exe');
    assert(fs.existsSync(dotnet), `--sdk does not contain dotnet.exe: ${sdk}`);
    const evidence = path.resolve(evidenceDirectory);
    assert(!fs.existsSync(evidence), `--evidence must be a new directory: ${evidence}`);
    fs.mkdirSync(path.dirname(evidence), {recursive: true});
    fs.mkdirSync(evidence);

    const hostPin = JSON.parse(fs.readFileSync(path.join(repoRoot, 'runtime/dotnet-host.json'), 'utf8'));

    const hash = file => createHash('sha256').update(fs.readFileSync(file)).digest('hex');
    const manifestPath = path.join(pkg, 'package-manifest.json');
    function verify() {
        assert.equal(hash(manifestPath), pin, 'package-manifest.json digest mismatch');
        const {files} = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
        for (const f of files) assert.equal(hash(path.join(pkg, f.path)), f.sha256, f.path);
        return {sha256: pin, verifiedFiles: files.length};
    }

    const work = path.join(evidence, 'work');
    fs.mkdirSync(work, {recursive: true});
    const mk = name => {
        const p = path.join(work, name);
        fs.mkdirSync(p, {recursive: true});
        return p;
    };
    const scratch = mk('AgentLauncher-tests-f06');
    const runtimeDir = path.join(pkg, 'runtime/workspace-runtime');
    const nodeExe = path.join(pkg, 'runtime/node.exe');
    const modelSecret = `probe-${randomUUID().replace(/-/g, '')}`;
    const modelServer = await startLoopbackModelServer(modelSecret);
    const env = {
        SystemRoot: process.env.SystemRoot, windir: process.env.SystemRoot, ComSpec: process.env.ComSpec,
        PATH: path.join(process.env.SystemRoot, 'System32'),
        TEMP: work, TMP: work,
        USERPROFILE: mk('home'), HOME: mk('home'), APPDATA: mk('roaming'), LOCALAPPDATA: mk('local'),
        DOTNET_ROOT: sdk, DOTNET_CLI_HOME: mk('sdk-home'), DOTNET_CLI_TELEMETRY_OPTOUT: '1',
        DOTNET_NOLOGO: '1', DOTNET_GENERATE_ASPNET_CERTIFICATE: 'false',
        AGENT_LAUNCHER_DATA_DIRECTORY: mk('data'),
        PI_PACKAGE_DIR: pkg, EMBIT_PI_SDK_ENTRY: path.join(pkg, 'dist/bundle/index.js'),
        DESKTOP_MODEL_BASE_URL: modelServer.baseUrl,
        DESKTOP_MODEL_API_KEY: modelSecret,
        DESKTOP_MODEL_CONTROL_URL: modelServer.baseUrl.replace(/\/v1$/, '/__probe__'),
    };

    const dlls = ['AgentLauncher.Host.dll', 'AgentLauncher.Core.dll', 'AgentLauncher.Windows.dll'];
    const out = {
        candidate: pkg,
        scope: 'Isolated desktop UIA to live same-SID owner, no machine service',
        work,
        sdkVersion: hostPin.sdkVersion,
        runtimeVersion: hostPin.runtimeVersion,
        runs: [],
    };

    function run(label, exe, args, extra = {}) {
        const result = runSyncCommand(work, env, label, exe, args, extra);
        out.runs.push(result.record);
        return result.stdout;
    }

    async function runAsync(label, exe, args, extra = {}) {
        const result = await runAsyncCommand(work, env, label, exe, args, extra);
        out.runs.push(result.record);
        return result.stdout;
    }

    try {
        out.before = verify();
        out.sdkVersion = run('sdk', dotnet, ['--version']);
        assert.equal(out.sdkVersion, hostPin.sdkVersion, 'SDK version differs from repository pin');
        out.assemblies = Object.fromEntries(dlls.map(name => [name, hash(path.join(pkg, 'runtime', name))]));
        out.nodeSha256 = hash(nodeExe);
        out.runtimeSha256 = hash(path.join(runtimeDir, 'workspace-runtime.json'));
        assert.equal(fs.readFileSync(path.join(pkg, 'runtime/workspace-runtime.sha256'), 'utf8').trim(), out.runtimeSha256);

        env.WEBVIEW2_USER_DATA_FOLDER = mk('webview');
        const webview = path.resolve(pkg, 'webview2-fixed');
        env.WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--force-renderer-accessibility --disable-background-networking';
        env.DESKTOP_TEST_SCRIPT = path.join(base, 'desktop.ps1');
        env.PSModulePath = path.join(process.env.SystemRoot, 'System32/WindowsPowerShell/v1.0/Modules');
        env.ProgramData = mk('programdata');
        env.ProgramFiles = process.env.ProgramFiles;
        env['ProgramFiles(x86)'] = process.env['ProgramFiles(x86)'];

        out.desktopHash = hash(path.join(pkg, 'embit-desktop.exe'));
        out.webviewHash = hash(path.join(webview, 'msedgewebview2.exe'));

        {
            const probeDir = mk('probe');
            for (const name of dlls) {
                fs.copyFileSync(path.join(pkg, 'runtime', name), path.join(probeDir, name));
                assert.equal(hash(path.join(probeDir, name)), out.assemblies[name]);
            }
            fs.writeFileSync(path.join(probeDir, 'AgentLauncher.Host.Tests.runtimeconfig.json'), JSON.stringify({
                runtimeOptions: {
                    tfm: 'net10.0',
                    rollForward: 'Disable',
                    framework: {name: 'Microsoft.NETCore.App', version: hostPin.runtimeVersion},
                    configProperties: {
                        'System.Reflection.Metadata.MetadataUpdater.IsSupported': false,
                        'System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization': false,
                        'CSWINRT_USE_WINDOWS_UI_XAML_PROJECTIONS': false,
                    },
                },
            }, null, 2));
            fs.writeFileSync(path.join(probeDir, 'AgentLauncher.Host.Tests.deps.json'), JSON.stringify({
                runtimeTarget: {name: '.NETCoreApp,Version=v10.0', signature: ''},
                compilationOptions: {},
                targets: {
                    '.NETCoreApp,Version=v10.0': {
                        'AgentLauncher.Host.Tests/1.0.0': {
                            dependencies: {'AgentLauncher.Host': '0.1.0-1', 'AgentLauncher.Core': '1.0.0.0', 'AgentLauncher.Windows': '1.0.0.0'},
                            runtime: {'AgentLauncher.Host.Tests.dll': {}},
                        },
                        'AgentLauncher.Host/0.1.0-1': {runtime: {'AgentLauncher.Host.dll': {assemblyVersion: '0.1.0.0', fileVersion: '0.1.0.0'}}},
                        'AgentLauncher.Core/1.0.0.0': {runtime: {'AgentLauncher.Core.dll': {assemblyVersion: '1.0.0.0', fileVersion: '1.0.0.0'}}},
                        'AgentLauncher.Windows/1.0.0.0': {runtime: {'AgentLauncher.Windows.dll': {assemblyVersion: '1.0.0.0', fileVersion: '1.0.0.0'}}},
                    },
                },
                libraries: {
                    'AgentLauncher.Host.Tests/1.0.0': {type: 'project', serviceable: false, sha512: ''},
                    'AgentLauncher.Host/0.1.0-1': {type: 'project', serviceable: false, sha512: ''},
                    'AgentLauncher.Core/1.0.0.0': {type: 'reference', serviceable: false, sha512: ''},
                    'AgentLauncher.Windows/1.0.0.0': {type: 'reference', serviceable: false, sha512: ''},
                },
            }, null, 2));
            const target = path.join(probeDir, 'AgentLauncher.Host.Tests.dll');
            const ref = path.join(sdk, `packs/Microsoft.NETCore.App.Ref/${hostPin.runtimeVersion}/ref/net10.0`);
            const refs = fs.readdirSync(ref).filter(f => f.endsWith('.dll')).map(f => path.join(ref, f));
            refs.push(...dlls.map(name => path.join(probeDir, name)));
            run('compile', dotnet, [path.join(sdk, `sdk/${hostPin.sdkVersion}/Roslyn/bincore/csc.dll`), '-nologo', '-nullable:enable', '-warnaserror+', '-out:' + target, ...refs.map(r => '-r:' + r), path.join(base, 'Probe.cs.txt')]);
            out.probe = JSON.parse(await runAsync('probe', dotnet, [target, scratch, nodeExe, out.nodeSha256, runtimeDir, out.runtimeSha256]));
            assert.equal(out.probe.hostDigest, out.assemblies['AgentLauncher.Host.dll']);
        }

        out.after = verify();
        out.screenshotSha256 = hash(path.join(work, 'desktop.png'));
        assert.equal(out.probe.desktop.exitCode, 0);
        assert.equal(out.probe.desktop.status, 'Host 已认证 · 1 个会话');
        assert.deepEqual(out.probe.desktop, JSON.parse(fs.readFileSync(path.join(work, 'desktop.json'), 'utf8').replace(/^﻿/, '')));
        assert.equal(out.probe.desktop.button, '刷新 Host 状态');
        assert.equal(out.probe.desktop.printWindow, true);
        assert.equal(out.probe.desktop.isolatedWebview, true);
        const model = out.probe.desktop.model;
        assert.equal(model?.dialog, true);
        assert.equal(model?.saved, true);
        assert.equal(model?.closed, true);
        assert.equal(model?.provider, 'embit');
        assert.equal(model?.model, 'probe-model');
        assert.equal(model?.baseUrl, modelServer.baseUrl);
        assert.equal(model?.placeholder, '$EMBIT_MODEL_API_KEY');
        assert.equal(model?.credentialFilePresent, true);
        assert.equal(model?.secretInFiles, false);
        assert.equal(model?.sessionFilesInAgentDir, 0);
        const connectionTest = out.probe.desktop.connectionTest ?? {};
        // Server-side observation is authoritative (no secret in evidence); keep UI-observed fields.
        connectionTest.requestCount = modelServer.state.requestCount;
        connectionTest.authorizationMatched = modelServer.state.authorizationMatched;
        out.probe.desktop.connectionTest = connectionTest;
        assert.equal(connectionTest.ok, true);
        assert.equal(typeof connectionTest.text, 'string');
        assert.match(connectionTest.text, /probe-ok/);
        assert.equal(connectionTest.authorizationMatched, true);
        assert.equal(connectionTest.requestCount, 1);
        assert.equal(typeof connectionTest.elapsedMs, 'number');
        assert(connectionTest.elapsedMs >= 0);
        assert.equal(out.probe.desktop.exited, true);
        out.modelServer = {
            requestCount: modelServer.state.requestCount,
            authorizationMatched: modelServer.state.authorizationMatched,
            sawSecretInBody: modelServer.state.sawSecretInBody,
            lastPath: modelServer.state.lastPath,
            lastMethod: modelServer.state.lastMethod,
        };
        assert.equal(modelServer.state.requestCount, 1);
        assert.equal(modelServer.state.authorizationMatched, true);
        assert.equal(modelServer.state.sawSecretInBody, false);

        const logs = out.runs.flatMap(run => {
            const prefix = path.join(work, run.label);
            return ['stdout', 'stderr'].map(stream => {
                const file = prefix + '.' + stream;
                return fs.existsSync(file) ? fs.readFileSync(file, 'utf8') : '';
            });
        }).join('\n');
        assert.equal(logs.includes(modelSecret), false, 'model API key leaked into probe logs');
        out.passed = true;
    } catch (e) {
        out.error = String(e);
        out.modelServer = {
            requestCount: modelServer.state.requestCount,
            authorizationMatched: modelServer.state.authorizationMatched,
            sawSecretInBody: modelServer.state.sawSecretInBody,
            lastPath: modelServer.state.lastPath,
            lastMethod: modelServer.state.lastMethod,
        };
    } finally {
        await modelServer.close();
        fs.writeFileSync(path.join(evidence, 'report.json'), JSON.stringify(out, null, 2) + '\n');
    }
    if (!out.passed) throw new Error(out.error || 'probe failed');
    return {passed: true, report: path.join(evidence, 'report.json'), verifiedFiles: out.before.verifiedFiles};
}

if (import.meta.main) {
    try {
        console.log(JSON.stringify(await runDesktopProbe({
            candidate: arg('candidate'), manifestSha256: arg('manifest-sha256'),
            sdkDirectory: arg('sdk'), evidenceDirectory: arg('evidence'),
        })));
    } catch (error) {
        console.error(error.message);
        process.exitCode = 1;
    }
}
