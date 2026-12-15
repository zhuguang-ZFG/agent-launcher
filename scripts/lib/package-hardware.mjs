import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { verifyProductPackage } from './product-package.mjs';

const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
const fixtures = 'tests/platform/embedded-tools/fixtures/hardware-context/schematic';

function check(condition, message) {
    if (!condition) throw new Error('KiCad hardware.inspect: ' + message);
}

function verifyMapping(data, file) {
    const schematic = file === 'root.kicad_sch';
    const format = schematic ? 'kicad-schematic' : 'kicad-netlist';
    check(data.format === format && data.parserVersion?.startsWith(format + '/') &&
        /^[a-f0-9]{64}$/.test(data.contextDigest) && data.ok === true && data.completeness === 'partial' &&
        data.errors === 0 && data.components === (schematic ? 3 : 1) && data.nets === (schematic ? 3 : 2) &&
        data.edges === (schematic ? 1 : 2), 'unexpected context for ' + file);
    const { lookup } = data;
    check(lookup?.ref === 'U1' && lookup.truncated === false && lookup.status === (schematic ? 'multiple' : 'partial') &&
        Array.isArray(lookup.symbols) && lookup.symbols.length === (schematic ? 2 : 1) &&
        Array.isArray(lookup.pins) && lookup.pins.length === 2, 'incomplete U1 lookup for ' + file);
    const lines = schematic ? [54, 63] : [105];
    check(lookup.symbols.every((symbol, i) => symbol.value === 'Pair' && symbol.line === lines[i] &&
        (!schematic || symbol.unit === i + 1)), 'wrong U1 component or source line for ' + file);
    const [first, second] = lookup.pins;
    check(first.number === '1' && first.line === (schematic ? 59 : 198) && first.connection === 'connected' &&
        first.net === (schematic ? 'CTRL' : '/CTRL'), 'wrong U1 pin 1 mapping for ' + file);
    check(second.number === '2' && second.line === (schematic ? 68 : 209) && second.connection === 'unknown' &&
        second.net === null, 'unconfirmed U1 pin 2 must remain unknown for ' + file);
    check(Array.isArray(data.diagnosticCodes), 'missing diagnostics for ' + file);
    if (schematic) {
        check(data.pins === 2 && first.unit === 1 && first.name === 'A' && second.unit === 2 && second.name === 'B',
            'incorrect schematic units');
        check(data.childSheets === 1 && data.unresolvedChildSheets === 1 && data.unknownComponents === 1 &&
            data.diagnosticCodes.includes('hierarchy-not-aggregated') && data.diagnosticCodes.includes('missing-library-symbol'),
            'unresolved schematic hierarchy or component lost');
    } else {
        check(data.diagnosticCodes.includes('missing-footprint') && data.diagnosticCodes.includes('unconnected-placeholder'),
            'missing netlist warnings');
    }
}

// Component-only probes work on CLI builds too. Only the release runner can
// settle a scenario after checking the product layout before and after execution.
export function probeKiCadCli(directory, root) {
    const node = resolve(directory, 'runtime/node.exe');
    const cli = resolve(directory, 'app/bin/embit.mjs');
    // The source CLI backend prefers this sibling development tree if present.
    check(!existsSync(resolve(directory, '../packages/embedded-tools/src/hardware-context/inspection.ts')),
        'development parser would override the packaged parser');
    const cwd = mkdtempSync(join(realpathSync.native(tmpdir()), 'Embit KiCad 只读 '));
    const env = { SystemRoot: process.env.SystemRoot, WINDIR: process.env.WINDIR, PATH: '',
        HOME: cwd, USERPROFILE: cwd, TEMP: cwd, TMP: cwd, LOCALAPPDATA: join(cwd, 'local'), APPDATA: join(cwd, 'roaming'),
        EMBIT_CLI_STATE_DIR: join(cwd, 'state'), EMBIT_CODING_AGENT_DIR: join(cwd, 'agent'), EMBIT_SESSION_DIR: join(cwd, 'sessions') };
    try {
        for (const folder of [env.LOCALAPPDATA, env.APPDATA, env.EMBIT_CODING_AGENT_DIR]) mkdirSync(folder);
        const calls = ['root.kicad_sch', 'root.net'].map(file => {
            const path = join(cwd, file);
            const bytes = readFileSync(join(root, fixtures, file));
            writeFileSync(path, bytes, { flag: 'wx' });
            const args = ['command', 'hardware.inspect', '--path', path, '--ref', 'U1', '--json'];
            const result = spawnSync(node, [cli, ...args], { cwd, env, encoding: 'utf8', windowsHide: true,
                timeout: 20_000, maxBuffer: 1024 * 1024 });
            check(!result.error && result.status === 0, 'CLI failed for ' + file + ' (' + (result.error?.code ?? result.status) + ')');
            let receipt;
            try { receipt = JSON.parse(result.stdout); } catch { throw new Error('KiCad hardware.inspect returned invalid JSON'); }
            check(receipt?.schemaVersion === 1 && receipt.kind === 'QueryResult' && receipt.commandId === 'hardware.inspect' &&
                receipt.state === 'completed' && receipt.data && !receipt.error, 'missing completed query for ' + file);
            const { data } = receipt;
            check(data.path === path && data.sourceDigest === sha256(bytes) && data.sizeBytes === bytes.length &&
                readFileSync(path).equals(bytes), 'input provenance mismatch for ' + file);
            verifyMapping(data, file);
            const { sourceDigest, contextDigest, parserVersion, lookup, diagnosticCodes } = data;
            return { file, exitCode: result.status, stdoutSha256: sha256(result.stdout), sourceDigest, contextDigest,
                parserVersion, lookup, diagnosticCodes };
        });
        return { commandId: 'hardware.inspect', fixtures, calls };
    } finally {
        rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
    }
}

export function executeKiCad({ directory, digest }, root) {
    const receipt = verifyProductPackage(directory, digest);
    return probeKiCadCli(receipt.directory, root);
}
