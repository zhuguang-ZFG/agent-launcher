import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, copyFileSync, writeFileSync, readFileSync, existsSync, realpathSync, readdirSync } from 'node:fs';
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
function ps(script, args = [], moduleMode = null) {
    const env = { ...process.env };
    delete env.AGENT_LAUNCHER_TEST_ROOT;
    delete env.AGENT_LAUNCHER_FAKE_SAMPLE;
    let command = ['-File', script, ...args];
    if (moduleMode) {
        const literal = value => "'" + value.replaceAll("'", "''") + "'";
        let setup = "$ErrorActionPreference='Stop'; $PSModuleAutoLoadingPreference='None'; ";
        if (moduleMode === 'binary-only') {
            setup += "Import-Module -Assembly ([Reflection.Assembly]::LoadWithPartialName('Microsoft.PowerShell.Commands.Utility')); Import-Module -Assembly ([Reflection.Assembly]::LoadWithPartialName('Microsoft.PowerShell.Commands.Management')); ";
            setup += "if(Get-Command Get-FileHash -ErrorAction SilentlyContinue){throw 'Fixture unexpectedly loaded the optional file hash function.'}; ";
        }
        const invocation = literal(script) + ' ' + args.map(value => /^-[A-Za-z][A-Za-z0-9]*$/.test(value) ? value : literal(value)).join(' ');
        command = ['-EncodedCommand', Buffer.from(setup + '& ' + invocation, 'utf16le').toString('base64')];
    }
    const result = spawnSync(powershell, ['-NoProfile', '-ExecutionPolicy', 'Bypass', ...command],
        { encoding: 'utf8', timeout: 20000, windowsHide: true, env });
    assert.equal(result.error, undefined, result.error?.message);
    return result;
}
function fixture(unicodeDirectories = false) {
    // CI TEMP may contain an 8.3 alias (RUNNER~1); COM/.NET return the expanded directory.
    const root = realpathSync.native(mkdtempSync(join(tmpdir(), 'AgentLauncher-tests-entry-')));
    const workspace = join(root, unicodeDirectories ? "repo 中文 🚀 space ' &" : "repo space ' &");
    mkdirSync(join(workspace, 'scripts'), { recursive: true });
    mkdirSync(join(workspace, 'artifacts'));
    const desktop = join(root, unicodeDirectories ? 'desktop 中文 🚀' : 'desktop'); mkdirSync(desktop);
    for (const file of ['use-validated-preview.ps1', 'launch-current.ps1', 'launch-preview.ps1', 'preview-selection.ps1', 'windows-shortcut.ps1']) {
        const source = join(repo, 'scripts', file);
        if (existsSync(source)) copyFileSync(source, join(workspace, 'scripts', file));
    }
    copyFileSync(join(repo, 'Start-AgentLauncher.cmd'), join(workspace, 'Start-AgentLauncher.cmd'));
    const readLink = join(root, 'read-link.ps1');
    const shortcutModule = "'" + join(workspace, 'scripts/windows-shortcut.ps1').replaceAll("'", "''") + "'";
    // Explorer's automation reader is independent of the production IShellLinkW declarations.
    writeFileSync(readLink, `param([string]$Path)
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
if(-not [IO.File]::Exists($Path)){throw "Shortcut is missing: $Path"}
Import-Module -Assembly ([Reflection.Assembly]::LoadWithPartialName('Microsoft.PowerShell.Commands.Utility'))
$shell=[Activator]::CreateInstance([type]::GetTypeFromProgID('Shell.Application'))
$folder=$null;$item=$null;$link=$null
try {
    $folder=$shell.Namespace([IO.Path]::GetDirectoryName($Path))
    $item=$folder.ParseName([IO.Path]::GetFileName($Path))
    $link=$item.GetLink
    $icon=''
    [void]$link.GetIconLocation([ref]$icon)
    @{Target=$link.Path;Arguments=$link.Arguments;Directory=$link.WorkingDirectory;Icon=$icon}|ConvertTo-Json
} finally {
    foreach($instance in @($link,$item,$folder,$shell)){if($null -ne $instance){[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($instance)}}
}
`);
    const createLink = join(root, 'create-link.ps1');
    writeFileSync(createLink, '\uFEFFparam([string]$Path,[string]$Target,[string]$Arguments="",[string]$Directory="")\n$ErrorActionPreference="Stop"\n[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)\n. ' + shortcutModule + '\nif($Directory -eq ""){$Directory=[IO.Path]::GetDirectoryName($Target)}\n[AgentLauncher.Entry.Shortcut]::Write($Path,$Target,$Arguments,$Directory,$Target,"Shortcut fixture")\nif(-not [IO.File]::Exists($Path)){throw "Shortcut was not saved: $Path"}\n');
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
    return { root, workspace, desktop, readLink, createLink, makePackage, select: join(workspace, 'scripts/use-validated-preview.ps1'),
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
    const read = ps(f.readLink, [join(f.desktop, '多 Agent 启动器.lnk')]);
    assert.equal(read.status, 0, read.stderr);
    const link = JSON.parse(read.stdout);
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

test('R17 an already-correct locked desktop entry stays byte-identical while shared selection advances', () => {
    const f = fixture(true); const first = f.makePackage('first'); const second = f.makePackage('second');
    let result = ps(f.select, ['-PackageDirectory', first, '-DesktopDirectory', f.desktop]);
    assert.equal(result.status, 0, result.stderr);
    const shortcut = join(f.desktop, '多 Agent 启动器.lnk');
    const originalShortcut = readFileSync(shortcut);
    const originalSelection = readFileSync(f.selection);
    const desktopFiles = readdirSync(f.desktop).sort();
    const lockedActivation = join(f.root, 'locked-activation.ps1');
    writeFileSync(lockedActivation, `param([string]$Shortcut,[string]$Select,[string]$Package,[string]$Desktop,[switch]$ReplaceShortcut)
$ErrorActionPreference='Stop'
$locked=[IO.File]::Open($Shortcut,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
try { & $Select -PackageDirectory $Package -DesktopDirectory $Desktop -ReplaceShortcut:$ReplaceShortcut } finally { $locked.Dispose() }
`);
    result = ps(lockedActivation, [shortcut, f.select, second, f.desktop]);
    assert.equal(result.status, 0, result.stderr);
    assert.match(result.stdout, /Existing desktop entry preserved:/);
    assert.deepEqual(readFileSync(shortcut), originalShortcut, 'correct shortcut was rewritten');
    assert.deepEqual(readdirSync(f.desktop).sort(), desktopFiles, 'activation left desktop files');
    assert.equal(existsSync(join(f.workspace, 'artifacts/current-preview.pending.json')), false);
    const selected = JSON.parse(readFileSync(f.selection, 'utf8').replace(/^\uFEFF/, ''));
    assert.equal(selected.PackageDirectory, second);
    assert.equal(selected.ManifestSha256.toLowerCase(), sha(readFileSync(join(second, 'distribution.json'))));
    const backupRoot = join(f.workspace, 'artifacts/launcher-entry-backups');
    const selectionBackups = readdirSync(backupRoot).filter(name => name.startsWith('selection-'));
    assert.equal(selectionBackups.length, 1);
    assert.deepEqual(readFileSync(join(backupRoot, selectionBackups[0])), originalSelection, 'old selection backup was not preserved');
    assert.equal(readdirSync(backupRoot).filter(name => name.endsWith('.lnk')).length, 0, 'reuse created an unnecessary shortcut backup');
    const read = ps(f.readLink, [shortcut]);
    assert.equal(read.status, 0, read.stderr);
    const link = JSON.parse(read.stdout);
    assert.equal(resolve(link.Target).toLowerCase(), resolve(join(f.workspace, 'Start-AgentLauncher.cmd')).toLowerCase());
    assert.equal(resolve(link.Directory).toLowerCase(), resolve(f.workspace).toLowerCase());
    assert.equal(link.Arguments, '');
    const checked = ps(f.launch, ['-CheckOnly']);
    assert.equal(checked.status, 0, checked.stderr);

    const beforeFailure = readFileSync(f.selection);
    const forced = ps(lockedActivation, [shortcut, f.select, first, f.desktop, '-ReplaceShortcut']);
    assert.notEqual(forced.status, 0, 'a locked shortcut cannot be replaced');
    assert.deepEqual(readFileSync(shortcut), originalShortcut);
    assert.deepEqual(readFileSync(f.selection), beforeFailure);
    const afterFailure = ps(f.launch, ['-CheckOnly']);
    assert.equal(afterFailure.status, 0, 'failed replacement blocked the working launcher: ' + afterFailure.stderr);
});

test('R17 mismatched shortcut target arguments or working directory still use the full activation transaction', () => {
    for (const field of ['target', 'arguments', 'directory']) {
        const f = fixture(); const packageDir = f.makePackage('preview');
        const shortcut = join(f.desktop, '多 Agent 启动器.lnk');
        const target = field === 'target' ? join(packageDir, 'AgentLauncher.App.exe') : join(f.workspace, 'Start-AgentLauncher.cmd');
        const args = field === 'arguments' ? 'stale-selection' : '';
        const directory = field === 'directory' ? packageDir : f.workspace;
        const creationArgs = ['-Path', shortcut, '-Target', target, '-Directory', directory];
        if (args) creationArgs.push('-Arguments', args);
        const created = ps(f.createLink, creationArgs);
        assert.equal(created.status, 0, created.stderr);
        const original = readFileSync(shortcut);
        const selected = ps(f.select, ['-PackageDirectory', packageDir, '-DesktopDirectory', f.desktop]);
        assert.equal(selected.status, 0, selected.stderr);
        assert.match(selected.stdout, /Desktop entry updated:/, field + ' incorrectly used the reuse path');
        const backupRoot = join(f.workspace, 'artifacts/launcher-entry-backups');
        const backups = readdirSync(backupRoot).filter(name => name.startsWith('before-') && name.endsWith('.lnk'));
        assert.equal(backups.length, 1, field + ' did not preserve the old shortcut');
        assert.deepEqual(readFileSync(join(backupRoot, backups[0])), original);
        const read = ps(f.readLink, [shortcut]);
        assert.equal(read.status, 0, read.stderr);
        const link = JSON.parse(read.stdout);
        assert.equal(resolve(link.Target).toLowerCase(), resolve(join(f.workspace, 'Start-AgentLauncher.cmd')).toLowerCase());
        assert.equal(resolve(link.Directory).toLowerCase(), resolve(f.workspace).toLowerCase());
        assert.equal(link.Arguments, '');
        assert.equal(existsSync(join(f.workspace, 'artifacts/current-preview.pending.json')), false);
    }
});

test('R17 activation hashes manifests when optional PowerShell modules cannot load', () => {
    const f = fixture(); const packageDir = f.makePackage('preview');
    const selected = ps(f.select, ['-PackageDirectory', packageDir, '-DesktopDirectory', f.desktop], 'binary-only');
    assert.equal(selected.status, 0, selected.stderr);
    const record = JSON.parse(readFileSync(f.selection, 'utf8').replace(/^\uFEFF/, ''));
    assert.equal(record.ManifestSha256.toLowerCase(), sha(readFileSync(join(packageDir, 'distribution.json'))));
    assert.ok(existsSync(join(f.desktop, '多 Agent 启动器.lnk')));
});

test('R17 selected entry verifies manifests when optional PowerShell modules cannot load', () => {
    const f = fixture(); const packageDir = f.makePackage('preview');
    const manifest = join(packageDir, 'distribution.json');
    writeFileSync(f.selection, JSON.stringify({ SchemaVersion: 1, PackageDirectory: packageDir, ManifestSha256: sha(readFileSync(manifest)) }));
    const good = ps(f.launch, ['-CheckOnly'], 'binary-only');
    assert.equal(good.status, 0, good.stderr);
    writeFileSync(manifest, readFileSync(manifest, 'utf8') + '\n');
    assert.notEqual(ps(f.launch, ['-CheckOnly'], 'binary-only').status, 0, 'changed manifest was accepted');
});

test('R17 shortcut fixture preserves Chinese paths without PowerShell module autoload', () => {
    const f = fixture(); const packageDir = f.makePackage('preview');
    const shortcut = join(f.desktop, '多 Agent 启动器.lnk');
    const created = ps(f.createLink, [shortcut, join(packageDir, 'AgentLauncher.App.exe')], 'none');
    assert.equal(created.status, 0, created.stderr);
    assert.equal(created.stderr, '');
    assert.ok(existsSync(shortcut), 'shortcut helper reported success without creating its exact Unicode path');
    const read = ps(f.readLink, [shortcut], 'none');
    assert.equal(read.status, 0, read.stderr);
    assert.equal(read.stderr, '');
    assert.equal(resolve(JSON.parse(read.stdout).Target).toLowerCase(), resolve(join(packageDir, 'AgentLauncher.App.exe')).toLowerCase());
});

test('R17 activation preserves Unicode shortcut names and directories outside the ANSI code page', () => {
    const f = fixture(true); const packageDir = f.makePackage('preview');
    const selected = ps(f.select, ['-PackageDirectory', packageDir, '-DesktopDirectory', f.desktop]);
    assert.equal(selected.status, 0, selected.stderr);
    const shortcut = join(f.desktop, '多 Agent 启动器.lnk');
    assert.ok(existsSync(shortcut), 'activation did not save the exact Chinese shortcut path');
    const read = ps(f.readLink, [shortcut]);
    assert.equal(read.status, 0, read.stderr);
    const actual = JSON.parse(read.stdout);
    assert.equal(resolve(actual.Target).toLowerCase(), resolve(join(f.workspace, 'Start-AgentLauncher.cmd')).toLowerCase());
    assert.equal(resolve(actual.Directory).toLowerCase(), resolve(f.workspace).toLowerCase());
    assert.equal(actual.Arguments, '');
    const replacement = ps(f.select, ['-PackageDirectory', packageDir, '-DesktopDirectory', f.desktop]);
    assert.equal(replacement.status, 0, replacement.stderr);
    assert.equal(ps(f.launch, ['-CheckOnly']).status, 0);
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

test('R17 default desktop repair recreates a missing shortcut for the pinned release', () => {
    const f = fixture(); f.makePackage('preview'); const selected = f.makePackage('workbench');
    const install = ps(f.select, ['-PackageDirectory', selected, '-DesktopDirectory', f.desktop]);
    assert.equal(install.status, 0, install.stderr);
    const before = readFileSync(f.selection);
    const newDesktop = join(f.root, 'new desktop'); mkdirSync(newDesktop);
    const repair = ps(f.select, ['-DesktopDirectory', newDesktop]);
    assert.equal(repair.status, 0, repair.stderr);
    assert.equal(JSON.parse(readFileSync(f.selection, 'utf8')).PackageDirectory, selected, 'desktop repair switched releases');
    assert.deepEqual(readFileSync(f.selection), before, 'desktop repair rewrote the pinned selection');
    const read = ps(f.readLink, [join(newDesktop, '多 Agent 启动器.lnk')]);
    assert.equal(read.status, 0, read.stderr);
    assert.equal(JSON.parse(read.stdout).Icon.toLowerCase(), join(selected, 'AgentLauncher.App.exe').toLowerCase());
    assert.equal(ps(f.launch, ['-CheckOnly']).status, 0);
});

test('R17 default desktop repair rejects a changed manifest or corrupt selection even with a valid fallback', () => {
    const f = fixture(); const fallback = f.makePackage('preview'); const selected = f.makePackage('workbench');
    const manifest = join(selected, 'distribution.json');
    const pin = JSON.stringify({ SchemaVersion: 1, PackageDirectory: selected, ManifestSha256: sha(readFileSync(manifest)) });
    writeFileSync(manifest, readFileSync(manifest, 'utf8') + '\n');
    for (const record of [pin, '{broken']) {
        writeFileSync(f.selection, record);
        for (const args of [['-CheckOnly'], []]) {
            const result = ps(f.select, ['-DesktopDirectory', f.desktop, ...args]);
            assert.notEqual(result.status, 0, 'invalid pinned release was accepted');
            assert.equal(readFileSync(f.selection, 'utf8'), record);
            assert.deepEqual(readdirSync(f.desktop), []);
        }
    }
    const explicit = ps(f.select, ['-PackageDirectory', fallback, '-DesktopDirectory', f.desktop]);
    assert.equal(explicit.status, 0, explicit.stderr);
    assert.equal(JSON.parse(readFileSync(f.selection, 'utf8')).PackageDirectory, fallback);
});

test('R17 default desktop activation uses preview on first install', () => {
    const f = fixture(); const fallback = f.makePackage('preview');
    const checked = ps(f.select, ['-DesktopDirectory', f.desktop, '-CheckOnly']);
    assert.equal(checked.status, 0, checked.stderr);
    assert.deepEqual(readdirSync(join(f.workspace, 'artifacts')), ['preview']);
    const installed = ps(f.select, ['-DesktopDirectory', f.desktop]);
    assert.equal(installed.status, 0, installed.stderr);
    assert.equal(JSON.parse(readFileSync(f.selection, 'utf8')).PackageDirectory, fallback);
    assert.ok(existsSync(join(f.desktop, '多 Agent 启动器.lnk')));
});

test('R17 default desktop repair preserves a legacy interrupted transaction until a package is supplied', () => {
    const f = fixture(); const fallback = f.makePackage('preview');
    const pending = join(f.workspace, 'artifacts/current-preview.pending.json');
    const record = JSON.stringify({ SchemaVersion: 1, ShortcutPath: join(f.desktop, '多 Agent 启动器.lnk'), PreviousShortcut: null });
    writeFileSync(pending, record);
    const implicit = ps(f.select, ['-DesktopDirectory', f.desktop]);
    assert.notEqual(implicit.status, 0, 'guessed the target of an interrupted migration');
    assert.match(implicit.stderr, /-PackageDirectory/);
    assert.equal(readFileSync(pending, 'utf8'), record);
    assert.equal(existsSync(f.selection), false);
    assert.deepEqual(readdirSync(f.desktop), []);
    const retried = ps(f.select, ['-PackageDirectory', fallback, '-DesktopDirectory', f.desktop]);
    assert.equal(retried.status, 0, retried.stderr);
    assert.equal(existsSync(pending), false);
});

for (const previouslySelected of [false, true]) {
    test(`R17 ${previouslySelected ? 'selected' : 'first'} migration interruption refuses launch and retains the original backup across retries`, () => {
        const f = fixture(); f.makePackage('preview');
        const oldPackage = f.makePackage('old'); const nextPackage = f.makePackage('next');
        const shortcut = join(f.desktop, '多 Agent 启动器.lnk');
        const pending = join(f.workspace, 'artifacts/current-preview.pending.json');
        if (previouslySelected) {
            assert.equal(ps(f.select, ['-PackageDirectory', oldPackage, '-DesktopDirectory', f.desktop]).status, 0);
            // Exercise the full shortcut-migration transaction; an already-correct entry now needs only an atomic selection update.
            const changed = ps(f.createLink, [shortcut, join(oldPackage, 'AgentLauncher.App.exe')]);
            assert.equal(changed.status, 0, changed.stderr);
        } else {
            const created = ps(f.createLink, [shortcut, join(oldPackage, 'AgentLauncher.App.exe')]);
            assert.equal(created.status, 0, created.stderr);
            assert.equal(created.stderr, '');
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
        const retry = ps(f.select, ['-DesktopDirectory', f.desktop]);
        assert.equal(retry.status, 0, retry.stderr);
        assert.equal(existsSync(pending), false, 'completed migration still refuses launch');
        assert.equal(JSON.parse(readFileSync(f.selection, 'utf8').replace(/^\uFEFF/, '')).PackageDirectory, nextPackage);
        assert.equal(ps(f.launch, ['-CheckOnly']).status, 0);
        assert.deepEqual(readFileSync(record.PreviousShortcut), originalShortcut);
    });
}

for (const afterSelection of [false, true]) {
    test(`R17 retargeted interrupted activation resumes the explicit package after ${afterSelection ? 'selection publication' : 'shortcut replacement'}`, () => {
        const f = fixture();
        const original = f.makePackage('original');
        const interruptedPackage = f.makePackage('interrupted');
        const replacement = f.makePackage('replacement');
        const shortcut = join(f.desktop, '多 Agent 启动器.lnk');
        const pending = join(f.workspace, 'artifacts/current-preview.pending.json');
        assert.equal(ps(f.select, ['-PackageDirectory', original, '-DesktopDirectory', f.desktop]).status, 0);
        const originalShortcut = readFileSync(shortcut);
        const script = readFileSync(f.select, 'utf8');
        const beforeCommit = '    # Commit the shared selection last.';
        const interruptBefore = script.replace(beforeCommit, '    [Environment]::Exit(83)\n' + beforeCommit);
        assert.notEqual(interruptBefore, script, 'pre-publication interruption point is missing');
        writeFileSync(f.select, interruptBefore);
        assert.equal(ps(f.select, ['-PackageDirectory', interruptedPackage, '-DesktopDirectory', f.desktop, '-ReplaceShortcut']).status, 83);
        const firstJournal = JSON.parse(readFileSync(pending, 'utf8').replace(/^\uFEFF/, ''));
        assert.equal(firstJournal.PackageDirectory, interruptedPackage);
        assert.deepEqual(readFileSync(firstJournal.PreviousShortcut), originalShortcut);

        const afterCommit = '    $selectionCommitted = $true';
        const secondInterruption = afterSelection
            ? script.replace(afterCommit, afterCommit + '\n    [Environment]::Exit(83)')
            : interruptBefore;
        assert.notEqual(secondInterruption, script, 'retry interruption point is missing');
        writeFileSync(f.select, secondInterruption);
        assert.equal(ps(f.select, ['-PackageDirectory', replacement, '-DesktopDirectory', f.desktop]).status, 83);
        const retriedJournal = JSON.parse(readFileSync(pending, 'utf8').replace(/^\uFEFF/, ''));
        assert.equal(retriedJournal.PreviousShortcut, firstJournal.PreviousShortcut, 'retargeting replaced the original backup identity');
        assert.deepEqual(readFileSync(retriedJournal.PreviousShortcut), originalShortcut);
        assert.notEqual(ps(f.launch, ['-CheckOnly']).status, 0, 'pending retargeted activation stopped refusing launch');

        writeFileSync(f.select, script);
        const resumed = ps(f.select, ['-DesktopDirectory', f.desktop]);
        assert.equal(resumed.status, 0, resumed.stderr);
        const selected = JSON.parse(readFileSync(f.selection, 'utf8').replace(/^\uFEFF/, ''));
        assert.equal(selected.PackageDirectory, replacement, 'implicit retry reverted the explicitly selected package');
        assert.equal(selected.ManifestSha256.toLowerCase(), sha(readFileSync(join(replacement, 'distribution.json'))));
        assert.equal(existsSync(pending), false);
        assert.equal(ps(f.launch, ['-CheckOnly']).status, 0);
        const read = ps(f.readLink, [shortcut]);
        assert.equal(read.status, 0, read.stderr);
        assert.equal(resolve(JSON.parse(read.stdout).Icon).toLowerCase(), resolve(join(replacement, 'AgentLauncher.App.exe')).toLowerCase());
    });
}

for (const blockRollback of [false, true]) {
    test(`R17 publication failure ${blockRollback ? 'retains refusal when rollback fails' : 'restores the original shortcut before clearing refusal'}`, () => {
        const f = fixture(); const packageDir = f.makePackage('preview');
        const shortcut = join(f.desktop, '多 Agent 启动器.lnk');
        const pending = join(f.workspace, 'artifacts/current-preview.pending.json');
        const created = ps(f.createLink, [shortcut, join(packageDir, 'AgentLauncher.App.exe')]);
        assert.equal(created.status, 0, created.stderr);
        assert.equal(created.stderr, '');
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

test('R17 -ReplaceShortcut backs up and replaces an already-matching desktop entry with fresh icon', () => {
    const f = fixture(); const first = f.makePackage('first'); const second = f.makePackage('second');
    let result = ps(f.select, ['-PackageDirectory', first, '-DesktopDirectory', f.desktop]);
    assert.equal(result.status, 0, result.stderr);
    const shortcut = join(f.desktop, '多 Agent 启动器.lnk');
    const originalShortcut = readFileSync(shortcut);
    result = ps(f.select, ['-PackageDirectory', second, '-DesktopDirectory', f.desktop, '-ReplaceShortcut']);
    assert.equal(result.status, 0, result.stderr);
    assert.match(result.stdout, /Desktop entry updated:/);
    const backupRoot = join(f.workspace, 'artifacts/launcher-entry-backups');
    const backups = readdirSync(backupRoot).filter(name => name.startsWith('before-') && name.endsWith('.lnk'));
    assert.equal(backups.length, 1);
    assert.deepEqual(readFileSync(join(backupRoot, backups[0])), originalShortcut);
    const read = ps(f.readLink, [shortcut]);
    assert.equal(read.status, 0, read.stderr);
    const link = JSON.parse(read.stdout);
    assert.equal(resolve(link.Icon).toLowerCase(), resolve(join(second, 'AgentLauncher.App.exe')).toLowerCase());
});
