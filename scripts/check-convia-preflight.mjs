import { spawnSync } from 'node:child_process';
import { join } from 'node:path';
import assert from 'node:assert/strict';

// Run only against the bundle being assembled by build-cli.ps1.
const [, , product, version] = process.argv;
assert.ok(product && version);
const runtime = join(product, 'runtime', 'node.exe');
const cli = join(product, 'app', 'bin', 'embit.mjs');
for (const args of [['--version'], ['help', '--command', 'model.manage'], ['help', '--command', 'task.status']]) {
    const result = spawnSync(runtime, [cli, ...args], {
        windowsHide: true, timeout: 5000, maxBuffer: 65536, stdio: ['ignore', 'pipe', 'pipe'],
    });
    const label = args.join(' ');
    assert.ok(!result.error && result.status === 0, 'Convia preflight failed for ' + label);
    const decoder = new TextDecoder('utf8', { fatal: true });
    decoder.decode(result.stderr);
    const output = decoder.decode(result.stdout).trim();
    assert.ok(args[0] === '--version' ? output === 'embit ' + version : output.includes(args[2]),
        'Unexpected Convia preflight response for ' + label);
}
