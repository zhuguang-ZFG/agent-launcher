param([switch]$CheckOnly)
$ErrorActionPreference = 'Stop'
try {
    . (Join-Path $PSScriptRoot 'preview-selection.ps1')
    $repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
    $selectionPath = Join-Path $repository 'artifacts/current-preview.json'
    if (Test-Path -LiteralPath (Join-Path $repository 'artifacts/current-preview.pending.json')) { throw 'Package selection was interrupted; run Activate-AgentLauncher.cmd or use-validated-preview.ps1 again to complete it.' }
    $package = Resolve-PreviewPackage $selectionPath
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
