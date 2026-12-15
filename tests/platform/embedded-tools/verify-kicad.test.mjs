import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, readdir, rm, writeFile } from 'node:fs/promises';
import { spawnSync } from 'node:child_process';
import os from 'node:os';
import path from 'node:path';
import { createHash } from 'node:crypto';
import test from 'node:test';
import { validateKiCad } from '../../../scripts/verify-kicad.mjs';
import { fileURLToPath } from 'node:url';

const validatorPath = fileURLToPath(new URL('../../../scripts/verify-kicad.mjs', import.meta.url));

const digest = value => createHash('sha256').update(value).digest('hex');

test('ERC separates violations, clean reports and mismatched evidence', async t => {
    const input = await setup(t);
    const data = { source: 'sample.kicad_sch', kicad_version: '10.0.9', sheets: [{ violations: [{ severity: 'error' }] }] };
    const check = () => validateKiCad({ ...input, erc: true, runCommand: async (_, args) => {
        if (args.includes('--output')) await writeFile(args[args.indexOf('--output') + 1],
            args.includes('erc') ? JSON.stringify(data) : '(export (nets))');
        return { ok: true, code: 0, stdout: '10.0.9', stderr: '' };
    } });
    const result = await check();
    assert.equal(result.status, 'violations');
    assert.equal(result.erc.errors, 1);
    assert.equal(result.erc.sha256, digest(JSON.stringify(data)));
    data.sheets[0].violations = [];
    assert.equal((await check()).erc.status, 'clean');
    data.source = 'other.kicad_sch';
    assert.equal((await check()).status, 'blocked');
});

test('ERC binds child sheets and project settings and rejects drift or missing dependencies', async t => {
    const input = await setup(t);
    const child = path.join(input.root, 'child.kicad_sch');
    await writeFile(input.schematic, '(kicad_sch (sheet (property "Sheetfile" "child.kicad_sch")))');
    await writeFile(path.join(input.root, 'sample.kicad_pro'), '{}');
    let calls = 0;
    const check = (change = false) => validateKiCad({ ...input, erc: true, runCommand: async (_, args) => {
        calls++;
        if (args.includes('erc') && change) await writeFile(child, '(kicad_sch (uuid "changed"))');
        if (args.includes('--output')) await writeFile(args[args.indexOf('--output') + 1], args.includes('erc')
            ? JSON.stringify({ source: 'sample.kicad_sch', kicad_version: '10', sheets: [{ violations: [] }] }) : '(export)');
        return { ok: true, code: 0, stdout: '10' };
    } });
    assert.equal((await check()).status, 'blocked');
    await writeFile(child, '(kicad_sch (sheet (property "Sheetfile" "sample.kicad_sch")))');
    assert.equal((await check()).status, 'blocked');
    assert.equal(calls, 0);
    await writeFile(child, '(kicad_sch)');
    const first = await check();
    assert.equal(first.status, 'verified');
    assert.equal(first.input.inputs.length, 3);
    assert.equal((await check(true)).status, 'blocked');
    const second = await check();
    assert.notEqual(second.input.projectSha256, first.input.projectSha256);
    assert.notEqual(second.export.output, first.export.output);
});

async function setup(t) {
    const root = await mkdtemp(path.join(os.tmpdir(), 'chipdeck-kicad-'));
    t.after(() => rm(root, { recursive: true, force: true }));
    const schematic = path.join(root, 'sample.kicad_sch');
    const artifactDir = path.join(root, 'receipt');
    await writeFile(schematic, '(kicad_sch (version 20250114))\n', 'utf8');
    return { root, schematic, artifactDir };
}

test('real KiCad validator blocks when no CLI can be resolved', async t => {
    const input = await setup(t);
    const calls = [];
    const receipt = await validateKiCad({ ...input, runCommand: async (command, args) => {
        calls.push([command, args]);
        return { ok: false, code: null, reason: 'command-not-found', stdout: '', stderr: '' };
    } });

    assert.equal(receipt.status, 'blocked');
    assert.deepEqual(receipt.blockedReasons, ['kicad-cli-not-installed']);
    assert.equal(receipt.input.sha256, digest(await readFile(input.schematic)));
    assert.ok(calls.length > 0);
    assert.equal(receipt.export.output, null);
});

test('real KiCad validator records an export failure without claiming verification', async t => {
    const input = await setup(t);
    const receipt = await validateKiCad({ ...input, kicadCli: 'kicad-cli', runCommand: async (_command, args) => {
        if (args[0] === '--version') return { ok: true, code: 0, stdout: 'KiCad 9.0.0', stderr: '' };
        return { ok: false, code: 1, stdout: '', stderr: 'export failed' };
    } });

    assert.equal(receipt.status, 'blocked');
    assert.deepEqual(receipt.blockedReasons, ['kicad-cli-netlist-export-failed']);
    assert.equal(receipt.export.exitCode, 1);
});

test('real KiCad validator rejects an empty export', async t => {
    const input = await setup(t);
    const receipt = await validateKiCad({ ...input, kicadCli: 'kicad-cli', runCommand: async (_command, args) => {
        if (args[0] === '--version') return { ok: true, code: 0, stdout: 'KiCad 9.0.0', stderr: '' };
        const output = args[args.indexOf('--output') + 1];
        await writeFile(output, '');
        return { ok: true, code: 0, stdout: '', stderr: '' };
    } });

    assert.equal(receipt.status, 'blocked');
    assert.deepEqual(receipt.blockedReasons, ['kicad-cli-export-missing-or-empty']);
});

test('real KiCad validator does not accept a stale export when the CLI writes nothing', async t => {
    const input = await setup(t);
    const inputDigest = digest(await readFile(input.schematic));
    const staleOutput = path.join(input.artifactDir, `sample.${inputDigest.slice(0, 12)}.real.net`);
    const receipt = await validateKiCad({ ...input, kicadCli: 'kicad-cli', runCommand: async (_command, args) => {
        if (args[0] === '--version') {
            await mkdir(input.artifactDir, { recursive: true });
            await writeFile(staleOutput, '(stale netlist)');
            return { ok: true, code: 0, stdout: 'KiCad 9.0.0', stderr: '' };
        }
        return { ok: true, code: 0, stdout: '', stderr: '' };
    } });

    assert.equal(receipt.status, 'blocked');
    assert.deepEqual(receipt.blockedReasons, ['kicad-cli-export-missing-or-empty']);
});

test('real KiCad validator verifies only a non-empty CLI export and binds receipt digests', async t => {
    const input = await setup(t);
    const netlist = '(export (version "E") (nets))\n';
    const receipt = await validateKiCad({ ...input, kicadCli: 'kicad-cli', runCommand: async (_command, args) => {
        if (args[0] === '--version') return { ok: true, code: 0, stdout: 'KiCad 9.0.0', stderr: '' };
        const output = args[args.indexOf('--output') + 1];
        await writeFile(output, netlist, 'utf8');
        return { ok: true, code: 0, stdout: '', stderr: '' };
    } });

    assert.equal(receipt.status, 'verified');
    assert.deepEqual(receipt.blockedReasons, []);
    assert.equal(receipt.tool.version, 'KiCad 9.0.0');
    assert.equal(receipt.input.sha256, digest(await readFile(input.schematic)));
    assert.equal(receipt.export.outputSha256, digest(netlist));
});

test('real KiCad CLI rejects missing values, duplicate options, and unknown options', () => {
    for (const args of [
        ['--schematic'],
        ['--schematic', 'input.kicad_sch', '--artifact-dir'],
        ['--schematic', 'input.kicad_sch', '--schematic', 'other.kicad_sch'],
        ['--schematic', 'input.kicad_sch', '--unknown', 'value'],
    ]) {
        const result = spawnSync(process.execPath, [validatorPath, ...args], { encoding: 'utf8' });
        assert.equal(result.status, 2, result.stderr);
    }
});

test('same-basename schematics produce distinct content-addressed exports', async t => {
    const input = await setup(t);
    const other = path.join(input.root, 'other', 'sample.kicad_sch');
    await mkdir(path.dirname(other), { recursive: true });
    await writeFile(other, '(kicad_sch (version 20250114) (uuid "other"))\n', 'utf8');
    const runCommand = async (_command, args) => {
        if (args[0] === '--version') return { ok: true, code: 0, stdout: 'KiCad 9.0.0', stderr: '' };
        await writeFile(args[args.indexOf('--output') + 1], '(export (nets))', 'utf8');
        return { ok: true, code: 0, stdout: '', stderr: '' };
    };
    const first = await validateKiCad({ ...input, runCommand });
    const second = await validateKiCad({ ...input, schematic: other, runCommand });
    assert.equal(first.status, 'verified');
    assert.equal(second.status, 'verified');
    assert.notEqual(first.export.output, second.export.output);
    assert.notEqual(first.input.sha256, second.input.sha256);
    assert.equal((await readdir(input.artifactDir)).length, 2);
});
