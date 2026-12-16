import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { isDeepStrictEqual } from 'node:util';
import { validateContract } from '../../packages/contracts/src/index.ts';
import { verifyProductPackage } from './product-package.mjs';

const chinese = value => typeof value === 'string' && /[\u4e00-\u9fff]/u.test(value);
const hash = value => createHash('sha256').update(value).digest('hex');
function check(condition, message) {
    if (!condition) throw new Error('Packaged commands: ' + message);
}

// Exercise the validator on copies in a child process. Never rewrite a candidate
// definition, load the product into the gate process or dispatch an example.
const rejectInvalidDefinitions = `
    const { COMMANDS, validateRegistry } = await import(process.argv[1]);
    const entry = COMMANDS.find(item => item.id === 'extension.mcp');
    const invalid = [{ ...entry }, { ...entry, id: 'test.clash' },
        { ...entry, summary: 'English only' }, { ...entry, params: [{ ...entry.params[0], help: '' }] }];
    const codes = invalid.map((item, i) => {
        try { validateRegistry(i < 2 ? [...COMMANDS, item] : [item]); }
        catch (error) { return error.name; }
        return 'accepted';
    });
    console.log(JSON.stringify(codes));
`;

function probe({ directory, digest }, inspect) {
    const pkg = verifyProductPackage(directory, digest);
    const { version } = JSON.parse(readFileSync(pkg.manifestPath, 'utf8'));
    const node = join(pkg.directory, 'runtime/node.exe');
    const cli = join(pkg.directory, 'app/bin/embit.mjs');
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit 命令测试 '));
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '',
        TEMP: cwd, TMP: cwd, HOME: cwd, USERPROFILE: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming'),
        EMBIT_CLI_STATE_DIR: join(cwd, 'state'), EMBIT_CODING_AGENT_DIR: join(cwd, 'agent'), EMBIT_SESSION_DIR: join(cwd, 'sessions') };
    const evidence = { version, calls: [] };
    function run(args, expectedExit = 0, validator = false) {
        const argv = validator ? ['--input-type=module', '-e', rejectInvalidDefinitions,
            pathToFileURL(join(pkg.directory, 'app/src/registry.mjs')).href] : [cli, ...args];
        const result = spawnSync(node, argv, { cwd, env, windowsHide: true, encoding: 'utf8', timeout: 20_000, maxBuffer: 1024 * 1024 });
        const index = evidence.calls.length + 1;
        check(!result.error && result.status === expectedExit, 'call ' + index + ' exited ' + (result.error?.code ?? result.status));
        evidence.calls.push({ args, exitCode: result.status, stdoutSha256: hash(result.stdout) });
        check(isDeepStrictEqual(readdirSync(cwd, { recursive: true }).sort(), ['agent', 'local', 'roaming']),
            'query or rejected input wrote state');
        if (!validator && !args.includes('--json')) return result.stdout;
        try { return JSON.parse(result.stdout); } catch { throw new Error('Packaged commands: invalid JSON at call ' + index); }
    }
    function command(id, args = [], action, errorCode) {
        const status = errorCode === 'CapabilityUnavailable' ? 4 : errorCode ? 2 : 0;
        const receipt = run(['command', id, ...args, '--json'], status);
        check(receipt?.schemaVersion === 1 && receipt.commandId === id && !receipt.operationId, 'wrong command receipt for ' + id);
        if (errorCode) {
            check(receipt.kind === 'OperationReceipt' && receipt.state === (status === 4 ? 'unavailable' : 'failed') &&
                receipt.error?.code === errorCode && chinese(receipt.error.message) && chinese(receipt.error.hint) &&
                !receipt.data, 'expected ' + errorCode + ' for ' + id);
            evidence.calls.at(-1).errorCode = errorCode;
            return;
        }
        check(receipt.kind === 'QueryResult' && receipt.state === 'completed' && !receipt.error &&
            receipt.action === action && receipt.data, 'invalid query result for ' + id);
        return receipt.data;
    }
    try {
        for (const folder of [env.LOCALAPPDATA, env.APPDATA, env.EMBIT_CODING_AGENT_DIR]) mkdirSync(folder);
        const catalog = command('command.help');
        check(typeof version === 'string' && version && catalog.version === version && Array.isArray(catalog.commands) &&
            catalog.commands.length > 0, 'missing or wrong-version catalog');
        const names = new Set();
        for (const entry of catalog.commands) {
            check(Array.isArray(entry.aliases) && entry.aliases.length && chinese(entry.summary) && Array.isArray(entry.params) &&
                entry.params.every(param => param.name && chinese(param.help)) && (entry.availability?.state === 'available' ||
                (entry.availability?.state === 'unavailable' && chinese(entry.availability.reason))), 'invalid Chinese catalog or availability');
            for (const name of [entry.id, ...entry.aliases]) {
                check(typeof name === 'string' && name && !names.has(name), 'missing or conflicting command name');
                names.add(name);
            }
        }
        evidence.commandCount = catalog.commands.length;
        const rejected = run(['validateRegistry'], 0, true);
        check(isDeepStrictEqual(rejected, Array(4).fill('InvalidCommandDefinition')), 'accepted duplicate or untranslated definition');
        const extra = inspect({ commands: catalog.commands, run, command });
        return { ...evidence, ...extra };
    } catch (error) {
        error.evidence = evidence;
        throw error;
    } finally {
        rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
    }
}

export function executeCommandRegistry(candidate, root) {
    return probe(candidate, ({ commands, command }) => {
        const query = command('extension.plugin', ['--action', 'list'], 'list');
        check(isDeepStrictEqual(query.packages, []), 'plugin query did not use isolated settings');
        command('unknown.command', [], undefined, 'UnknownCommand');
        command('extension.plugin', ['--action', 'invented'], undefined, 'InvalidInput');
        command('extension.plugin', ['--action', 'list', '--undeclared', '1'], undefined, 'InvalidInput');
        command('extension.plugin', ['--action', 'enable'], undefined, 'InvalidInput');
        command('extension.plugin', ['--action', 'enable', '--id', '测试 插件', '--scope', 'project'], undefined, 'CapabilityUnavailable');
        const missing = [];
        for (const id of ['session.history', 'session.fork', 'session.answer', 'project.git', 'extension.mcp']) {
            if (!commands.some(entry => entry.id === id)) missing.push(id);
        }
        const mcp = commands.find(entry => entry.id === 'extension.mcp');
        for (const action of ['login', 'reauthenticate', 'logout', 'discover']) {
            if (!mcp?.actions?.includes(action)) missing.push('extension.mcp ' + action);
        }
        check(!missing.length, 'missing typed commands: ' + missing.join(', '));
        const identities = commands.map(({ id, actions }) => {
            const detail = command('command.help', ['--command', id], id);
            validateContract('CommandHelpResult', detail);
            check(detail.commandId === id && detail.usage.cli && detail.usage.slash &&
                isDeepStrictEqual(detail.overview.actionNames.toSorted(), (actions ?? []).toSorted()), 'unbound registry identity for ' + id);
            return { id, version: detail.commandVersion, digest: detail.definitionDigest };
        });
        return { identities };
    });
}

export function executeCommandHelp(candidate, root) {
    return probe(candidate, ({ commands, command, run }) => {
        const mcp = commands.find(entry => entry.id === 'extension.mcp');
        check(mcp?.aliases.includes('mcp'), 'MCP alias missing');
        const alias = command('command.help', ['--command', 'mcp'], mcp.id);
        const canonical = command('command.help', ['--command', mcp.id], mcp.id);
        check(isDeepStrictEqual(alias, canonical), 'alias help differs from canonical help');
        const text = run(['help', '--command', 'mcp']);
        check(text.includes(mcp.summary) && mcp.params.every(param => text.includes('--' + param.name) && text.includes(param.help)) &&
            ['--data-root', '--credential-stdin', '--wait-timeout', 'discover', 'reauthenticate'].every(flag =>
                text.split(/\r?\n/).some(line => line.includes(flag) && chinese(line))), 'incomplete offline Chinese help');
        command('command.help', ['--command'], undefined, 'InvalidInput');
        command('command.help', ['--command', '中文 "带 空格"'], undefined, 'UnknownCommand');
        command('command.help', ['--command', 'mcp', '--command', 'mcp'], undefined, 'InvalidInput');
        const checked = [];
        for (const entry of [mcp, ...commands.filter(item => item !== mcp)]) {
            const detail = entry === mcp ? canonical : command('command.help', ['--command', entry.id], entry.id);
            check(detail.definitionDigest && detail.help, 'missing CommandHelpResult definitionDigest or help for ' + entry.id);
            validateContract('CommandHelpResult', detail);
            const { help } = detail;
            check(detail.commandId === entry.id && help.summary === entry.summary &&
                entry.params.every(param => Object.values(help.parameterDescriptions).includes(param.help)) &&
                Object.values(help.parameterDescriptions).every(chinese) && help.examples.length &&
                help.examples.every(example => chinese(example.title) && chinese(example.expected)) &&
                [...help.prerequisites, ...help.effects, help.outputDescription, help.cancellation.description].every(chinese) &&
                help.errors.every(error => chinese(error.meaning) && chinese(error.recovery)), 'incomplete Chinese CommandHelp for ' + entry.id);
            checked.push({ id: entry.id, definitionDigest: detail.definitionDigest });
        }
        return { checked };
    });
}
