import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, copyFileSync, writeFileSync, readFileSync, existsSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createHash } from 'node:crypto';
import { spawnSync } from 'node:child_process';

const repo = fileURLToPath(new URL('../', import.meta.url));
const powershell = join(process.env.SystemRoot ?? 'C:/Windows', 'System32/WindowsPowerShell/v1.0/powershell.exe');
const required = ['AgentLauncher.App.exe', 'AgentLauncher.App.dll', 'AgentLauncher.App.deps.json',
    'AgentLauncher.App.runtimeconfig.json', 'AgentLauncher.Worker.exe', 'AgentLauncher.Worker.dll',
    'AgentLauncher.Worker.deps.json', 'AgentLauncher.Worker.runtimeconfig.json', 'AgentLauncher.Core.dll',
    'AgentLauncher.Windows.dll', 'omp-memory-guard.mjs', 'LICENSE', 'NOTICE', 'Launch.ps1', 'Start-AgentLauncher.cmd'];
const sha = bytes => createHash('sha256').update(bytes).digest('hex');
function ps(script, args = []) {
    const env = { ...process.env };
    delete env.AGENT_LAUNCHER_TEST_ROOT;
    delete env.AGENT_LAUNCHER_FAKE_SAMPLE;
    const result = spawnSync(powershell, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', script, ...args],
        { encoding: 'utf8', timeout: 20000, windowsHide: true, env });
    assert.equal(result.error, undefined, result.error?.message);
    return result;
}
function fixture() {
    const root = mkdtempSync(join(tmpdir(), 'AgentLauncher-tests-entry-'));
    const workspace = join(root, "repo space ' &");
    mkdirSync(join(workspace, 'scripts'), { recursive: true });
    mkdirSync(join(workspace, 'artifacts'));
    const desktop = join(root, 'desktop'); mkdirSync(desktop);
    for (const file of ['use-validated-preview.ps1', 'launch-current.ps1', 'launch-preview.ps1']) {
        const source = join(repo, 'scripts', file);
        if (existsSync(source)) copyFileSync(source, join(workspace, 'scripts', file));
    }
    copyFileSync(join(repo, 'Start-AgentLauncher.cmd'), join(workspace, 'Start-AgentLauncher.cmd'));
    const readLink = join(root, 'read-link.ps1');
    writeFileSync(readLink, 'param([string]$Path)\n$shell=New-Object -ComObject WScript.Shell\n$link=$shell.CreateShortcut($Path)\n@{Target=$link.TargetPath;Arguments=$link.Arguments;Directory=$link.WorkingDirectory}|ConvertTo-Json\n');
    const makePackage = name => {
        const dir = join(workspace, 'artifacts', name); mkdirSync(dir);
        for (const file of required) {
            if (file === 'Launch.ps1') copyFileSync(join(repo, 'scripts', 'launch-preview.ps1'), join(dir, file));
            else writeFileSync(join(dir, file), 'Package-check fixture only; never execute.');
        }
        const files = required.map(Name => { const bytes = readFileSync(join(dir, Name)); return { Name, Length: bytes.length, Sha256: sha(bytes) }; });
        writeFileSync(join(dir, 'distribution.json'), JSON.stringify({ SchemaVersion: 1, Architecture: 'x64',
            TargetFramework: 'net8.0-windows', SourceCommit: 'fixture', Files: files }));
        return dir;
    };
    return { root, workspace, desktop, readLink, makePackage, select: join(workspace, 'scripts/use-validated-preview.ps1'),
        launch: join(workspace, 'scripts/launch-current.ps1'), selection: join(workspace, 'artifacts/current-preview.json') };
}

test('R17 repository and desktop entries share the selected validated package; failed replacement preserves it', () => {
    const f = fixture(); const first = f.makePackage('first'); const second = f.makePackage('second');
    let result = ps(f.select, ['-PackageDirectory', first, '-DesktopDirectory', f.desktop]);
    assert.equal(result.status, 0, result.stderr);
    assert.ok(existsSync(f.selection), 'activation did not publish a shared package selection');
    const selected = JSON.parse(readFileSync(f.selection, 'utf8').replace(/^\uFEFF/, ''));
    assert.equal(resolve(selected.PackageDirectory), resolve(first));
    assert.equal(selected.ManifestSha256.toLowerCase(), sha(readFileSync(join(first, 'distribution.json'))));
    const link = JSON.parse(ps(f.readLink, [join(f.desktop, '多 Agent 启动器.lnk')]).stdout);
    assert.equal(resolve(link.Target).toLowerCase(), resolve(join(f.workspace, 'Start-AgentLauncher.cmd')).toLowerCase());
    assert.equal(link.Arguments, '');
    assert.equal(ps(f.launch, ['-CheckOnly']).status, 0);
    result = ps(f.select, ['-PackageDirectory', second, '-DesktopDirectory', f.desktop]);
    assert.equal(result.status, 0, result.stderr);
    const before = readFileSync(f.selection);
    writeFileSync(join(first, 'AgentLauncher.Worker.dll'), 'corrupt');
    result = ps(f.select, ['-PackageDirectory', first, '-DesktopDirectory', f.desktop]);
    assert.notEqual(result.status, 0);
    assert.deepEqual(readFileSync(f.selection), before, 'failed validation changed the selected package');
    assert.equal(ps(f.launch, ['-CheckOnly']).status, 0);
    assert.equal(JSON.parse(readFileSync(f.selection, 'utf8').replace(/^\uFEFF/, '')).PackageDirectory, second);
});

test('R17 corrupt selection or changed manifest refuses instead of silently launching an older package', () => {
    const f = fixture(); f.makePackage('preview'); const selected = f.makePackage('selected');
    assert.equal(ps(f.select, ['-PackageDirectory', selected, '-DesktopDirectory', f.desktop]).status, 0);
    assert.ok(existsSync(f.selection), 'shared selection missing');
    const good = readFileSync(f.selection);
    writeFileSync(f.selection, '{broken');
    assert.notEqual(ps(f.launch, ['-CheckOnly']).status, 0);
    writeFileSync(f.selection, good);
    const manifest = join(selected, 'distribution.json'); writeFileSync(manifest, readFileSync(manifest, 'utf8') + '\n');
    assert.notEqual(ps(f.launch, ['-CheckOnly']).status, 0);
});

test('R17 check-only leaves both selection and desktop untouched', () => {
    const f = fixture(); const packageDir = f.makePackage('preview');
    assert.equal(ps(f.select, ['-PackageDirectory', packageDir, '-DesktopDirectory', f.desktop, '-CheckOnly']).status, 0);
    assert.equal(existsSync(f.selection), false);
    assert.equal(existsSync(join(f.desktop, '多 Agent 启动器.lnk')), false);
});

for (const previouslySelected of [false, true]) {
    test(`R17 ${previouslySelected ? 'selected' : 'first'} migration interruption refuses launch and retains the original backup across retries`, () => {
        const f = fixture(); f.makePackage('preview');
        const oldPackage = f.makePackage('old'); const nextPackage = f.makePackage('next');
        const shortcut = join(f.desktop, '多 Agent 启动器.lnk');
        const pending = join(f.workspace, 'artifacts/current-preview.pending.json');
        if (previouslySelected) {
            assert.equal(ps(f.select, ['-PackageDirectory', oldPackage, '-DesktopDirectory', f.desktop]).status, 0);
        } else {
            const createLink = join(f.root, 'create-link.ps1');
            writeFileSync(createLink, 'param([string]$Path,[string]$Target)\n$shell=New-Object -ComObject WScript.Shell\n$link=$shell.CreateShortcut($Path)\n$link.TargetPath=$Target\n$link.Save()\n');
            assert.equal(ps(createLink, [shortcut, join(oldPackage, 'AgentLauncher.App.exe')]).status, 0);
        }
        const originalShortcut = readFileSync(shortcut);
        const originalSelection = previouslySelected ? readFileSync(f.selection) : null;
        const script = readFileSync(f.select, 'utf8');
        const interrupted = script.replace('    # Commit the shared selection last.', '    [Environment]::Exit(83)\n    # Commit the shared selection last.');
        assert.notEqual(interrupted, script, 'interruption point is missing');
        writeFileSync(f.select, interrupted);
        assert.equal(ps(f.select, ['-PackageDirectory', nextPackage, '-DesktopDirectory', f.desktop]).status, 83);
        assert.ok(existsSync(pending), 'interrupted migration did not leave a durable refusal marker');
        const journal = readFileSync(pending);
        const record = JSON.parse(journal.toString('utf8').replace(/^\uFEFF/, ''));
        assert.deepEqual(readFileSync(record.PreviousShortcut), originalShortcut, 'original shortcut backup was lost');
        assert.notEqual(ps(f.launch, ['-CheckOnly']).status, 0, 'interrupted migration silently selected a package');
        if (previouslySelected) assert.deepEqual(readFileSync(f.selection), originalSelection);
        else assert.equal(existsSync(f.selection), false);
        assert.equal(ps(f.select, ['-PackageDirectory', nextPackage, '-DesktopDirectory', f.desktop]).status, 83);
        assert.deepEqual(readFileSync(pending), journal, 'retry replaced the original migration journal');
        assert.deepEqual(readFileSync(record.PreviousShortcut), originalShortcut, 'retry replaced the original backup');
        writeFileSync(f.select, script.replace('    # Commit the shared selection last.', "    throw 'fixture selection publication failure'\n    # Commit the shared selection last."));
        assert.notEqual(ps(f.select, ['-PackageDirectory', nextPackage, '-DesktopDirectory', f.desktop]).status, 0);
        assert.deepEqual(readFileSync(pending), journal, 'caught retry failure cleared an unresolved migration');
        assert.notEqual(ps(f.launch, ['-CheckOnly']).status, 0);
        writeFileSync(f.select, script);
        const retry = ps(f.select, ['-PackageDirectory', nextPackage, '-DesktopDirectory', f.desktop]);
        assert.equal(retry.status, 0, retry.stderr);
        assert.equal(existsSync(pending), false, 'completed migration still refuses launch');
        assert.equal(JSON.parse(readFileSync(f.selection, 'utf8').replace(/^\uFEFF/, '')).PackageDirectory, nextPackage);
        assert.equal(ps(f.launch, ['-CheckOnly']).status, 0);
        assert.deepEqual(readFileSync(record.PreviousShortcut), originalShortcut);
    });
}

for (const blockRollback of [false, true]) {
    test(`R17 publication failure ${blockRollback ? 'retains refusal when rollback fails' : 'restores the original shortcut before clearing refusal'}`, () => {
        const f = fixture(); const packageDir = f.makePackage('preview');
        const shortcut = join(f.desktop, '多 Agent 启动器.lnk');
        const pending = join(f.workspace, 'artifacts/current-preview.pending.json');
        const createLink = join(f.root, 'create-link.ps1');
        writeFileSync(createLink, 'param([string]$Path,[string]$Target)\n$shell=New-Object -ComObject WScript.Shell\n$link=$shell.CreateShortcut($Path)\n$link.TargetPath=$Target\n$link.Save()\n');
        assert.equal(ps(createLink, [shortcut, join(packageDir, 'AgentLauncher.App.exe')]).status, 0);
        const originalShortcut = readFileSync(shortcut);
        const script = readFileSync(f.select, 'utf8');
        const lock = blockRollback ? '    $rollbackBlock=[IO.File]::Open($shortcutPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)\n' : '';
        writeFileSync(f.select, script.replace('    # Commit the shared selection last.', lock + "    throw 'fixture selection publication failure'\n    # Commit the shared selection last."));
        assert.notEqual(ps(f.select, ['-PackageDirectory', packageDir, '-DesktopDirectory', f.desktop]).status, 0);
        assert.equal(existsSync(f.selection), false, 'failed publication changed selection');
        assert.equal(existsSync(pending), blockRollback, 'refusal marker does not match rollback outcome');
        if (blockRollback) {
            assert.notEqual(ps(f.launch, ['-CheckOnly']).status, 0);
            const record = JSON.parse(readFileSync(pending, 'utf8').replace(/^\uFEFF/, ''));
            assert.deepEqual(readFileSync(record.PreviousShortcut), originalShortcut);
            writeFileSync(f.select, script);
            const retry = ps(f.select, ['-PackageDirectory', packageDir, '-DesktopDirectory', f.desktop]);
            assert.equal(retry.status, 0, retry.stderr);
            assert.equal(existsSync(pending), false);
        } else assert.deepEqual(readFileSync(shortcut), originalShortcut);
        assert.equal(ps(f.launch, ['-CheckOnly']).status, 0);
    });
}
