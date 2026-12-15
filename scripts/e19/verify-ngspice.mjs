// Operator-only development probe. No user netlist or SSH material is shipped.
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, mkdtempSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { parseOperatingPoint } from '../../packages/embedded-tools/src/ngspice.ts';

const circuit = 'Divider smoke\nV1 in 0 DC 3.3\nR1 in out 1k\nR2 out 0 1k\n.op\n.end\n';
const inputSha256 = createHash('sha256').update(circuit).digest('hex');
const response = spawnSync('ngspice', ['-n', '-b'],
    { input: circuit, timeout: 30000, maxBuffer: 1024 * 1024, windowsHide: true });
if (response.status !== 0 || !['', 'Using SPARSE 1.3 as Direct Linear Solver'].includes(response.stderr.toString().trim())) {
    throw new Error('ngspice probe failed or emitted diagnostics');
}
const data = parseOperatingPoint(response.stdout);
const out = data.voltages.find(row => row.name === 'out');
if (!out || Math.abs(out.value - 1.65) > 1e-6) throw new Error('unexpected divider result');
mkdirSync('artifacts', { recursive: true });
const dir = mkdtempSync(join('artifacts', 'ngspice-'));
writeFileSync(join(dir, 'divider.cir'), circuit);
writeFileSync(join(dir, 'ngspice.log'), response.stdout);
const result = { scope: 'development-probe', inputSha256, ...data };
writeFileSync(join(dir, 'result.json'), JSON.stringify(result, null, 2));
console.log(dir);
console.log('直流工作点仿真，未经实板测量 · ' + data.temperatureC + ' °C · R1 = R2 = 1 kΩ');
for (const row of [...data.voltages, ...data.currents]) console.log(row.name, row.value, row.unit);
