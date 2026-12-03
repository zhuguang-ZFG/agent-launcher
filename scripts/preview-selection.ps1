function Get-PackageSha256([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-', '') }
    finally { $algorithm.Dispose(); $stream.Dispose() }
}

function Read-PreviewRecord([string]$Path) {
    if ((Get-Item -LiteralPath $Path).Length -gt 16KB) { throw 'The package selection record is too large.' }
    $record = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($record.SchemaVersion -ne 1) { throw 'The package selection record is invalid.' }
    return $record
}

function Resolve-PreviewPackage([string]$RecordPath) {
    if (-not (Test-Path -LiteralPath $RecordPath)) { return (Join-Path ([IO.Path]::GetDirectoryName($RecordPath)) 'preview') }
    $record = Read-PreviewRecord $RecordPath
    if (-not [IO.Path]::IsPathRooted([string]$record.PackageDirectory) -or $record.ManifestSha256 -notmatch '^[A-Fa-f0-9]{64}$') {
        throw 'The record does not identify a validated package. Run use-validated-preview.ps1 with -PackageDirectory to select it explicitly.'
    }
    $package = [IO.Path]::GetFullPath($record.PackageDirectory)
    $manifest = Join-Path $package 'distribution.json'
    if (-not (Test-Path -LiteralPath $manifest -PathType Leaf) -or (Get-PackageSha256 $manifest) -ne $record.ManifestSha256) {
        throw 'The selected package has changed or is missing. Run use-validated-preview.ps1 with -PackageDirectory to select a complete package.'
    }
    return $package
}
