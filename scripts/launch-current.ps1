param([switch]$CheckOnly)
$ErrorActionPreference = 'Stop'
function Get-PackageSha256([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-', '') }
    finally { $algorithm.Dispose(); $stream.Dispose() }
}
try {
    $repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
    $selectionPath = Join-Path $repository 'artifacts/current-preview.json'
    if (Test-Path -LiteralPath (Join-Path $repository 'artifacts/current-preview.pending.json')) { throw 'Package selection was interrupted; run Activate-AgentLauncher.cmd or use-validated-preview.ps1 again to complete it.' }
    $package = Join-Path $repository 'artifacts/preview'
    if (Test-Path -LiteralPath $selectionPath) {
        if ((Get-Item -LiteralPath $selectionPath).Length -gt 16KB) { throw 'The selected package record is too large; validate and select the package again.' }
        $selection = Get-Content -LiteralPath $selectionPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($selection.SchemaVersion -ne 1 -or -not [IO.Path]::IsPathRooted([string]$selection.PackageDirectory) -or $selection.ManifestSha256 -notmatch '^[A-Fa-f0-9]{64}$') { throw 'The selected package record is invalid; validate and select the package again.' }
        $package = [IO.Path]::GetFullPath($selection.PackageDirectory)
        $manifest = Join-Path $package 'distribution.json'
        if (-not (Test-Path -LiteralPath $manifest -PathType Leaf) -or (Get-PackageSha256 $manifest) -ne $selection.ManifestSha256) { throw 'The selected package has changed or is missing; validate and select the complete package again.' }
    }
    # Always use the repository validator, then launch only the selected complete package.
    $powershell = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
    $arguments = @('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $PSScriptRoot 'launch-preview.ps1'),'-PackageDirectory',$package)
    if ($CheckOnly) { $arguments += '-CheckOnly' }
    & $powershell @arguments
    exit $LASTEXITCODE
} catch {
    [Console]::Error.WriteLine('Launcher entry check failed: '+$_.Exception.Message)
    exit 1
}
