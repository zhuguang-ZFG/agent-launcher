import assert from 'node:assert/strict';
import { copyFileSync, mkdirSync, mkdtempSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { checkCases, workspaceExecutors } from '../../../scripts/lib/package-workspace.mjs';
import { buildWorkspaceRuntime } from '../../../scripts/lib/workspace-runtime.mjs';

const root = fileURLToPath(new URL('../../../', import.meta.url));
const execute = workspaceExecutors.find(([key]) => key.endsWith('/initial-modes'))[1];

function fixture(t) {
    const directory = mkdtempSync(join(tmpdir(), 'Embit-'));
    t.after(() => rmSync(directory, { recursive: true, force: true, maxRetries: 3 }));
    mkdirSync(join(directory, 'runtime'));
    copyFileSync(process.execPath, join(directory, 'runtime/node.exe'));
    return { directory };
}

test('S16 candidate driver uses packaged modules even when a checkout is available', t => {
    const candidate = fixture(t);
    const targetDirectory = join(candidate.directory, 'runtime/workspace-runtime');
    buildWorkspaceRuntime({ sourceRoot: root, targetDirectory });
    const [result] = execute(candidate, root).drivers;
    assert.equal(result.cases.length, 11);
    assert.equal(result.exitCode, 0);
    assert.match(result.tapSha256, /^[0-9a-f]{64}$/);
    const modes = join(targetDirectory, 'packages/workspace-service/src/sessions/modes.ts');
    renameSync(modes, modes + '.missing');
    assert.throws(() => execute(candidate, root), /sessions\/modes failed/);
});

test('S16 driver refuses missing product imports and direct checkout dependencies', t => {
    const candidate = fixture(t);
    const path = join(candidate.directory, 'tests/platform/sessions');
    mkdirSync(path, { recursive: true });
    const cases = Array.from({ length: 11 }, (_, i) => 'test("AP16.04 mode ' + i + '", () => {});').join('\n');
    for (const line of ["// import { x } from '../../../packages/contracts/src/index.ts';",
        "import 'node:fs';", "await import('file:///outside.ts');", "import 'other';"]) {
        writeFileSync(join(path, 'modes.test.ts'), "import test from 'node:test';\n" + line + '\n' + cases);
        assert.throws(() => execute(candidate, candidate.directory), /sessions\/modes failed/);
    }
});

test('S16 rejects skipped, blocked, missing, duplicate and substituted cases', () => {
    const source = 'test("AP01.01 first", f);\ntest("AP01.01 second", f);';
    const tap = 'ok 1 - AP01.01 first\nok 2 - AP01.01 second\n# tests 2\n# pass 2\n# fail 0\n# cancelled 0\n# skipped 0\n# todo 0\n';
    const check = value => checkCases(value, 'AP01.01', 2, source);
    assert.deepEqual(check(tap), ['AP01.01 first', 'AP01.01 second']);
    for (const bad of [tap.replace('second', 'first'), tap.replace('second', 'different'), tap.split('\n').slice(1).join('\n'),
        tap + '# blocked: no devices\n', tap.replace('pass 2', 'pass 0').replace('skipped 0', 'skipped 2')]) {
        assert.throws(() => check(bad), /Incomplete candidate checks/);
    }
});
