param([string]$PackageDirectory = (Join-Path $PSScriptRoot '../artifacts/preview'), [string]$DesktopDirectory = [Environment]::GetFolderPath('Desktop'), [switch]$CheckOnly, [switch]$ReplaceShortcut)
$ErrorActionPreference = 'Stop'
function Get-PackageSha256([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-', '') }
    finally { $algorithm.Dispose(); $stream.Dispose() }
}
$package = [IO.Path]::GetFullPath($PackageDirectory)
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$entry = Join-Path $repository 'Start-AgentLauncher.cmd'
$launch = Join-Path $PSScriptRoot 'launch-preview.ps1'
$powershell = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
& $powershell -NoProfile -ExecutionPolicy Bypass -File $launch -PackageDirectory $package -CheckOnly
if ($LASTEXITCODE -ne 0) { throw 'Package checks failed; the desktop entry was not changed.' }
if (-not (Test-Path -LiteralPath $entry -PathType Leaf) -or -not (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'launch-current.ps1') -PathType Leaf)) { throw 'Repository launch entry is missing; no entry was changed.' }
$desktop = [IO.Path]::GetFullPath($DesktopDirectory)
$shortcutPath = Join-Path $desktop (([string][char]0x591A)+' Agent '+([string][char]0x542F)+([string][char]0x52A8)+([string][char]0x5668)+'.lnk')
if ($CheckOnly) { Write-Output ('Validated desktop target: '+$package); exit 0 }
. (Join-Path $PSScriptRoot 'windows-shortcut.ps1')
$backupRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts/launcher-entry-backups'))
New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
$selectionPath = Join-Path $repository 'artifacts/current-preview.json'
$pendingPath = Join-Path $repository 'artifacts/current-preview.pending.json'
$activationLock = [IO.File]::Open(($selectionPath+'.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try {
$previousShortcut = $null
$resuming = Test-Path -LiteralPath $pendingPath
if ($resuming) {
    if ((Get-Item -LiteralPath $pendingPath).Length -gt 16KB) { throw 'The interrupted selection record is invalid; restore the saved entry before retrying.' }
    $pending = Get-Content -LiteralPath $pendingPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($pending.SchemaVersion -ne 1 -or $pending.ShortcutPath -ne $shortcutPath) { throw 'The interrupted selection belongs to another desktop; retry with its original DesktopDirectory.' }
    if ($pending.PreviousShortcut) {
        $previousShortcut = [IO.Path]::GetFullPath([string]$pending.PreviousShortcut)
        if ([IO.Path]::GetDirectoryName($previousShortcut) -ne $backupRoot -or -not (Test-Path -LiteralPath $previousShortcut -PathType Leaf)) { throw 'The original shortcut backup is missing; interrupted selection was preserved.' }
    }
}
$rollbackShortcut = $null
$reuseShortcut = $false
if (Test-Path -LiteralPath $shortcutPath) {
    $existing = [AgentLauncher.Entry.Shortcut]::Read($shortcutPath)
    if ($existing.TargetPath -notmatch 'AgentLauncher|powershell' -and $existing.Arguments -notmatch 'AgentLauncher|Launch.ps1') { throw 'The desktop shortcut has an unexpected target; it was not replaced.' }
    $reuseShortcut = -not $ReplaceShortcut -and -not $resuming -and $existing.TargetPath -eq $entry -and $existing.Arguments -eq '' -and $existing.WorkingDirectory -eq $repository
    if (-not $reuseShortcut) {
        $rollbackShortcut = Join-Path $backupRoot ('before-'+[guid]::NewGuid().ToString('N')+'.lnk')
        Copy-Item -LiteralPath $shortcutPath -Destination $rollbackShortcut
        if (-not $resuming) { $previousShortcut = $rollbackShortcut }
    }
}
$temporary = Join-Path $desktop ('AgentLauncher-'+[guid]::NewGuid().ToString('N')+'.lnk')
$selectionTemp = $selectionPath+'.tmp-'+[guid]::NewGuid().ToString('N')
$journalTemp = $pendingPath+'.tmp-'+[guid]::NewGuid().ToString('N')
$changedShortcut = $false
$selectionCommitted = $false
$journalReady = $resuming
try {
    $selection = [ordered]@{SchemaVersion=1;PackageDirectory=$package;ManifestSha256=(Get-PackageSha256 (Join-Path $package 'distribution.json'));SelectedAtUtc=[DateTime]::UtcNow.ToString('o')}
    $bytes = [Text.Encoding]::UTF8.GetBytes(($selection | ConvertTo-Json))
    $stream = [IO.File]::Open($selectionTemp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
    if (-not $reuseShortcut) {
        [AgentLauncher.Entry.Shortcut]::Write($temporary,$entry,'',$repository,(Join-Path $package 'AgentLauncher.App.exe'),'Multi-Agent Launcher - validated package')
        if (-not $resuming) {
            $pending = [ordered]@{SchemaVersion=1;ShortcutPath=$shortcutPath;PreviousShortcut=$previousShortcut}
            $journalBytes = [Text.Encoding]::UTF8.GetBytes(($pending | ConvertTo-Json))
            $journal = [IO.File]::Open($journalTemp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
            try { $journal.Write($journalBytes,0,$journalBytes.Length); $journal.Flush($true) } finally { $journal.Dispose() }
            [IO.File]::Move($journalTemp,$pendingPath)
            $journalReady = $true
        }
        # Explicit backup path: ReplaceFile with a $null backup name throws "illegal path format" in some environments.
        $replaceBackup = Join-Path $backupRoot ('replace-'+[guid]::NewGuid().ToString('N')+'.lnk')
        $changedShortcut = $true
        if (Test-Path -LiteralPath $shortcutPath) { [IO.File]::Replace($temporary,$shortcutPath,$replaceBackup); Remove-Item -LiteralPath $replaceBackup -ErrorAction SilentlyContinue }
        else { [IO.File]::Move($temporary,$shortcutPath) }
    }
    # Re-read reused entries too: their target, arguments and working directory must still select this repository.
    # The icon may name an older complete package; it does not affect launch selection.
    $saved = [AgentLauncher.Entry.Shortcut]::Read($shortcutPath)
    if ($saved.TargetPath -ne $entry -or $saved.Arguments -ne '' -or $saved.WorkingDirectory -ne $repository) {
        # Identify mismatched fields without logging user-specific paths or arguments.
        throw ('Desktop entry verification failed: targetMatch='+($saved.TargetPath -eq $entry)+'; argumentsMatch='+($saved.Arguments -eq '')+'; directoryMatch='+($saved.WorkingDirectory -eq $repository))
    }
    # Commit the shared selection last. Reusing a correct entry changes only this atomic selection.
    if (Test-Path -LiteralPath $selectionPath) { [IO.File]::Replace($selectionTemp,$selectionPath,(Join-Path $backupRoot ('selection-'+[guid]::NewGuid().ToString('N')+'.json'))) }
    else { [IO.File]::Move($selectionTemp,$selectionPath) }
    $selectionCommitted = $true
    $changedShortcut = $false
    if ($journalReady) { Remove-Item -LiteralPath $pendingPath }
    if ($reuseShortcut) { Write-Output ('Existing desktop entry preserved: '+$shortcutPath) }
    else { Write-Output ('Desktop entry updated: '+$shortcutPath) }
    Write-Output ('Repository and desktop select: '+$package)
    Write-Output 'Existing processes and their resource limits were preserved.'
} catch {
    if (-not $selectionCommitted) {
        if ($changedShortcut) {
            if ($rollbackShortcut) { Copy-Item -LiteralPath $rollbackShortcut -Destination $shortcutPath -Force }
            elseif (Test-Path -LiteralPath $shortcutPath) { Remove-Item -LiteralPath $shortcutPath }
        }
        # A failed retry cannot prove that the original interrupted migration rolled back.
        if ($journalReady -and -not $resuming) { Remove-Item -LiteralPath $pendingPath }
    }
    throw
} finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
    if (Test-Path -LiteralPath $selectionTemp) { Remove-Item -LiteralPath $selectionTemp }
    if (Test-Path -LiteralPath $journalTemp) { Remove-Item -LiteralPath $journalTemp }
}
} finally { $activationLock.Dispose() }
