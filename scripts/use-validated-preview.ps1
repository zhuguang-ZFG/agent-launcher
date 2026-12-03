param([ValidateNotNullOrEmpty()][string]$PackageDirectory, [string]$DesktopDirectory = [Environment]::GetFolderPath('Desktop'), [switch]$CheckOnly, [switch]$ReplaceShortcut)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'preview-selection.ps1')
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifacts = Join-Path $repository 'artifacts'
$selectionPath = Join-Path $artifacts 'current-preview.json'
$pendingPath = Join-Path $artifacts 'current-preview.pending.json'
$backupRoot = Join-Path $artifacts 'launcher-entry-backups'
$entry = Join-Path $repository 'Start-AgentLauncher.cmd'
$launch = Join-Path $PSScriptRoot 'launch-preview.ps1'
$powershell = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
$desktop = [IO.Path]::GetFullPath($DesktopDirectory)
$shortcutPath = Join-Path $desktop (([string][char]0x591A)+' Agent '+([string][char]0x542F)+([string][char]0x52A8)+([string][char]0x5668)+'.lnk')
$activationLock = $null
try {
if (-not $CheckOnly) {
    [void][IO.Directory]::CreateDirectory($artifacts)
    $activationLock = [IO.File]::Open(($selectionPath+'.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
}
$resuming = Test-Path -LiteralPath $pendingPath
$explicitPackage = $PSBoundParameters.ContainsKey('PackageDirectory')
$publishSelection = $explicitPackage -or $resuming -or -not (Test-Path -LiteralPath $selectionPath)
if ($explicitPackage) { $package = [IO.Path]::GetFullPath($PackageDirectory) }
elseif ($resuming) { $package = Resolve-PreviewPackage $pendingPath }
else { $package = Resolve-PreviewPackage $selectionPath }
& $powershell -NoProfile -ExecutionPolicy Bypass -File $launch -PackageDirectory $package -CheckOnly
if ($LASTEXITCODE -ne 0) { throw 'Package checks failed; the desktop entry was not changed.' }
if (-not (Test-Path -LiteralPath $entry -PathType Leaf) -or -not (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'launch-current.ps1') -PathType Leaf)) { throw 'Repository launch entry is missing; no entry was changed.' }
if ($CheckOnly) { Write-Output ('Validated desktop target: '+$package); exit 0 }
. (Join-Path $PSScriptRoot 'windows-shortcut.ps1')
New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
$previousShortcut = $null
if ($resuming) {
    $pending = Read-PreviewRecord $pendingPath
    if ($pending.ShortcutPath -ne $shortcutPath) { throw 'The interrupted selection belongs to another desktop; retry with its original DesktopDirectory.' }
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
    $manifestSha256 = Get-PackageSha256 (Join-Path $package 'distribution.json')
    if ($publishSelection) {
        $selection = [ordered]@{SchemaVersion=1;PackageDirectory=$package;ManifestSha256=$manifestSha256;SelectedAtUtc=[DateTime]::UtcNow.ToString('o')}
        $bytes = [Text.Encoding]::UTF8.GetBytes(($selection | ConvertTo-Json))
        $stream = [IO.File]::Open($selectionTemp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
    }
    if (-not $reuseShortcut) {
        [AgentLauncher.Entry.Shortcut]::Write($temporary,$entry,'',$repository,(Join-Path $package 'AgentLauncher.App.exe'),'Multi-Agent Launcher - validated package')
        if (-not $resuming -or $explicitPackage -and ($pending.PackageDirectory -ne $package -or $pending.ManifestSha256 -ne $manifestSha256)) {
            $pending = [ordered]@{SchemaVersion=1;ShortcutPath=$shortcutPath;PreviousShortcut=$previousShortcut;PackageDirectory=$package;ManifestSha256=$manifestSha256}
            $journalBytes = [Text.Encoding]::UTF8.GetBytes(($pending | ConvertTo-Json))
            $journal = [IO.File]::Open($journalTemp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
            try { $journal.Write($journalBytes,0,$journalBytes.Length); $journal.Flush($true) } finally { $journal.Dispose() }
            if ($resuming) { [IO.File]::Replace($journalTemp,$pendingPath,[System.Management.Automation.Language.NullString]::Value) }
            else { [IO.File]::Move($journalTemp,$pendingPath) }
            $journalReady = $true
        }
        if ($rollbackShortcut) {
            # The durable backup is already in the repository. Pass a CLR null so Replace needs only the desktop volume.
            $changedShortcut = $true
            [IO.File]::Replace($temporary,$shortcutPath,[System.Management.Automation.Language.NullString]::Value)
        } else {
            [IO.File]::Move($temporary,$shortcutPath)
            $changedShortcut = $true
        }
    }
    # Re-read reused entries too: their target, arguments and working directory must still select this repository.
    # The icon may name an older complete package; it does not affect launch selection.
    $saved = [AgentLauncher.Entry.Shortcut]::Read($shortcutPath)
    if ($saved.TargetPath -ne $entry -or $saved.Arguments -ne '' -or $saved.WorkingDirectory -ne $repository) {
        # Identify mismatched fields without logging user-specific paths or arguments.
        throw ('Desktop entry verification failed: targetMatch='+($saved.TargetPath -eq $entry)+'; argumentsMatch='+($saved.Arguments -eq '')+'; directoryMatch='+($saved.WorkingDirectory -eq $repository))
    }
    # Commit the shared selection last. An ordinary desktop repair keeps the original pin.
    if ($publishSelection) {
        if (Test-Path -LiteralPath $selectionPath) { [IO.File]::Replace($selectionTemp,$selectionPath,(Join-Path $backupRoot ('selection-'+[guid]::NewGuid().ToString('N')+'.json'))) }
        else { [IO.File]::Move($selectionTemp,$selectionPath) }
    }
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
            if ($rollbackShortcut) {
                # Replace can fail before writing (for example on a sharing violation) or after moving the original.
                if (-not (Test-Path -LiteralPath $shortcutPath -PathType Leaf) -or (Get-PackageSha256 $shortcutPath) -ne (Get-PackageSha256 $rollbackShortcut)) {
                    Copy-Item -LiteralPath $rollbackShortcut -Destination $shortcutPath -Force
                }
            }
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
} finally { if ($activationLock) { $activationLock.Dispose() } }
