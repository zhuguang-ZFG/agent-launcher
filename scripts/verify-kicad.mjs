// Probe and, when available, run a real KiCad CLI netlist export.
// This command is deliberately fail-closed: a missing or unusable kicad-cli
// produces a blocked receipt and never reports synthetic parser fixtures as
// real KiCad validation.
import fs from 'node:fs/promises';
import path from 'node:path';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { createHash } from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { schematicDependencies } from '../packages/embedded-tools/src/hardware-context/parsers/kicad-schematic.ts';

const execFileAsync = promisify(execFile);
export const KICAD_VALIDATION_SCHEMA = 'chipdeck.kicad-real-validation.v1';

function usage() {
    return [
        'Usage: node scripts/verify-kicad.mjs --schematic <file.kicad_sch> [--artifact-dir <dir>] [--kicad-cli <path>]',
        'Runs netlist export. Add --erc to require an electrical rules report and fail on findings.',
        'Missing CLI, invalid input, or a failed export produces a blocked receipt (exit 4).',
    ].join('\n');
}

function parseArgs(argv) {
    const out = { artifactDir: null, schematic: null, kicadCli: null };
    const seen = new Set();
    for (let i = 0; i < argv.length; i += 1) {
        const arg = argv[i];
        if (arg === '--help' || arg === '-h') return { help: true };
        if (arg === '--erc' && !out.erc) { out.erc = true; continue; }
        if (!['--schematic', '--artifact-dir', '--kicad-cli'].includes(arg)) throw new Error(`unknown argument: ${arg}`);
        if (seen.has(arg)) throw new Error(`duplicate argument: ${arg}`);
        seen.add(arg);
        const value = argv[++i];
        if (!value || value.startsWith('--')) throw new Error(`${arg} requires a value`);
        if (arg === '--schematic') out.schematic = value;
        else if (arg === '--artifact-dir') out.artifactDir = value;
        else out.kicadCli = value;
    }
    if (!out.schematic) throw new Error('--schematic is required');
    return out;
}

async function sha256(file) {
    const bytes = await fs.readFile(file);
    return createHash('sha256').update(bytes).digest('hex');
}

async function projectInputs(schematic) {
    const root = await fs.realpath(path.dirname(schematic));
    schematic = path.join(root, path.basename(schematic));
    const files = new Map();
    const visiting = new Set();
    let remaining = 64 * 1024 * 1024;
    async function visit(file, project = false) {
        if (visiting.has(file)) throw new Error('sheet cycle');
        if (files.has(file)) return;
        const name = path.relative(root, file).split(path.sep).join('/');
        if (name.startsWith('../') || path.isAbsolute(name) || await fs.realpath(file) !== file || files.size >= 256) throw new Error('unsupported input');
        const stat = await fs.stat(file);
        if (!stat.isFile() || (remaining -= stat.size) < 0) throw new Error('invalid input');
        const bytes = await fs.readFile(file);
        files.set(file, { name, sha256: createHash('sha256').update(bytes).digest('hex') });
        if (project) return;
        visiting.add(file);
        for (const ref of schematicDependencies(new TextDecoder('utf8', { fatal: true }).decode(bytes))) {
            if (/[$:\\]/u.test(ref) || path.isAbsolute(ref)) throw new Error('unsupported sheet reference');
            await visit(path.resolve(path.dirname(file), ref));
        }
        visiting.delete(file);
    }
    await visit(schematic);
    const project = schematic.replace(/\.kicad_sch$/iu, '.kicad_pro');
    const exists = await fs.lstat(project).catch(error => { if (error.code !== 'ENOENT') throw error; });
    if (exists) await visit(project, true);
    const inputs = [...files.values()];
    return { inputs, projectSha256: createHash('sha256').update(JSON.stringify(inputs)).digest('hex') };
}

async function run(executable, args, options = {}) {
    try {
        const result = await execFileAsync(executable, args, {
            cwd: options.cwd,
            windowsHide: true,
            shell: false,
            timeout: options.timeoutMs ?? 120_000,
            maxBuffer: 8 * 1024 * 1024,
        });
        return { ok: true, code: 0, stdout: result.stdout ?? '', stderr: result.stderr ?? '' };
    } catch (error) {
        return {
            ok: false,
            code: Number.isInteger(error?.code) ? error.code : null,
            reason: error?.code === 'ENOENT' ? 'command-not-found' : 'command-failed',
            stdout: error?.stdout ?? '',
            stderr: error?.stderr ?? '',
        };
    }
}

async function findCli(explicit, runCommand = run) {
    if (explicit) return explicit;
    const candidates = process.platform === 'win32'
        ? ['kicad-cli.exe', 'kicad-cli.cmd', 'kicad-cli']
        : ['kicad-cli'];
    for (const candidate of candidates) {
        const result = await runCommand(candidate, ['--version'], { timeoutMs: 10_000 });
        if (result.ok) return candidate;
    }
    return null;
}

export async function validateKiCad(options) {
    const generatedAt = new Date().toISOString();
    const schematic = path.resolve(options.schematic);
    const artifactDir = path.resolve(options.artifactDir ?? path.join(process.cwd(), 'artifacts', 'kicad-real-validation'));
    const receipt = {
        schemaVersion: KICAD_VALIDATION_SCHEMA,
        generatedAt,
        status: 'blocked',
        validationKind: 'real-kicad-cli',
        input: { schematic, exists: false, sha256: null },
        tool: { command: null, version: null },
        export: { command: null, exitCode: null, output: null, outputSha256: null },
        blockedReasons: [],
    };
    try {
        const stat = await fs.stat(schematic);
        receipt.input.exists = stat.isFile();
        if (receipt.input.exists) receipt.input.sha256 = await sha256(schematic);
    } catch {
        receipt.blockedReasons.push('schematic-not-found');
    }
    if (!receipt.input.exists) return receipt;
    try {
        Object.assign(receipt.input, await projectInputs(schematic));
        if (receipt.input.inputs[0].sha256 !== receipt.input.sha256) throw new Error('root changed');
    } catch {
        receipt.blockedReasons.push('invalid-project-inputs');
        return receipt;
    }

    const runCommand = options.runCommand ?? run;
    const cli = await findCli(options.kicadCli, runCommand);
    if (!cli) {
        receipt.blockedReasons.push('kicad-cli-not-installed');
        return receipt;
    }
    receipt.tool.command = cli;
    const version = await runCommand(cli, ['--version'], { timeoutMs: 10_000 });
    receipt.tool.version = (version.stdout || version.stderr).trim().split(/\r?\n/u)[0] || null;
    if (!version.ok) {
        receipt.blockedReasons.push('kicad-cli-version-check-failed');
        return receipt;
    }

    await fs.mkdir(artifactDir, { recursive: true });
    const key = receipt.input.inputs.length === 1 ? receipt.input.sha256 : receipt.input.projectSha256;
    const output = path.join(artifactDir, `${path.basename(schematic, path.extname(schematic))}.${key.slice(0, 12)}.real.net`);
    await fs.rm(output, { force: true });
    const args = ['sch', 'export', 'netlist', '--output', output, schematic];
    receipt.export.command = [cli, ...args];
    const exported = await runCommand(cli, args, { cwd: artifactDir, timeoutMs: 120_000 });
    receipt.export.exitCode = exported.code;
    if (!exported.ok) {
        receipt.blockedReasons.push('kicad-cli-netlist-export-failed');
        return receipt;
    }
    try {
        const stat = await fs.stat(output);
        if (!stat.isFile() || stat.size === 0) throw new Error('empty-output');
        receipt.export.output = output;
        receipt.export.outputSha256 = await sha256(output);
        if ((await projectInputs(schematic)).projectSha256 !== receipt.input.projectSha256) {
            receipt.blockedReasons.push('project-inputs-changed');
            return receipt;
        }
        receipt.status = 'verified';
    } catch {
        receipt.blockedReasons.push('kicad-cli-export-missing-or-empty');
    }
    if (!options.erc || receipt.status !== 'verified') return receipt;
    receipt.status = 'blocked';
    const report = output + '.erc.json';
    await fs.rm(report, { force: true });
    const ercArgs = ['sch', 'erc', '--format', 'json', '--output', report, schematic];
    const checked = await runCommand(cli, ercArgs, { cwd: artifactDir, timeoutMs: 120_000 });
    receipt.erc = { command: [cli, ...ercArgs], exitCode: checked.code, status: 'blocked' };
    if (!checked.ok) {
        receipt.blockedReasons.push('kicad-cli-erc-failed');
        return receipt;
    }
    try {
        const bytes = await fs.readFile(report);
        const data = JSON.parse(bytes.toString('utf8'));
        if (data.source !== path.basename(schematic) || data.kicad_version !== receipt.tool.version ||
            !Array.isArray(data.sheets) || !data.sheets.length ||
            !data.sheets.every(sheet => Array.isArray(sheet.violations)) ||
            (await projectInputs(schematic)).projectSha256 !== receipt.input.projectSha256 ||
            await sha256(output) !== receipt.export.outputSha256) throw new Error('invalid report');
        const issues = data.sheets.flatMap(sheet => sheet.violations);
        if (issues.some(issue => !['error', 'warning'].includes(issue.severity))) throw new Error('invalid severity');
        const errors = issues.filter(issue => issue.severity === 'error').length;
        Object.assign(receipt.erc, { report, sha256: createHash('sha256').update(bytes).digest('hex'),
            errors, warnings: issues.length - errors, status: issues.length ? 'violations' : 'clean' });
        receipt.status = issues.length ? 'violations' : 'verified';
    } catch {
        receipt.blockedReasons.push('kicad-cli-erc-invalid-report');
    }
    return receipt;
}

if (process.argv[1] && path.resolve(fileURLToPath(import.meta.url)) === path.resolve(process.argv[1])) {
    let options;
    try {
        options = parseArgs(process.argv.slice(2));
        if (options.help) {
            process.stdout.write(`${usage()}\n`);
            process.exit(0);
        }
        const receipt = await validateKiCad(options);
        const artifactDir = path.resolve(options.artifactDir ?? path.join(process.cwd(), 'artifacts', 'kicad-real-validation'));
        await fs.mkdir(artifactDir, { recursive: true });
        const receiptId = (receipt.input.inputs?.length > 1 ? receipt.input.projectSha256 : receipt.input.sha256)?.slice(0, 12)
            ?? createHash('sha256').update(receipt.input.schematic).digest('hex').slice(0, 12);
        await fs.writeFile(path.join(artifactDir, `kicad-real-validation.${receiptId}.json`), `${JSON.stringify(receipt, null, 2)}\n`, 'utf8');
        process.stdout.write(`${JSON.stringify(receipt, null, 2)}\n`);
        process.exit(receipt.status === 'verified' ? 0 : receipt.status === 'violations' ? 5 : 4);
    } catch (error) {
        process.stderr.write(`${error instanceof Error ? error.message : String(error)}\n${usage()}\n`);
        process.exit(2);
    }
}
