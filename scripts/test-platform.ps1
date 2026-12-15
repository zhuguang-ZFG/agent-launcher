param(
    [string]$Suite = 'all',
    [string]$ArtifactDirectory = '',
    [ValidateSet('development','foundation','full-product')][string]$GateScope = 'development',
    [string]$PackageDirectory = '',
    [string]$PackageManifestDigest = '',
    [string]$SourceDirectory = ''
)
$ErrorActionPreference = 'Stop'
if (-not $ArtifactDirectory) {
    $name = 'platform-check-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '-' + [guid]::NewGuid().ToString('N')
    $ArtifactDirectory = Join-Path $PSScriptRoot "../artifacts/$name"
}
$node = (Get-Command node.exe -CommandType Application).Source
$checkArguments = @('--suite', $Suite, '--scope', $GateScope, '--artifacts', $ArtifactDirectory)
if ($PackageDirectory) { $checkArguments += @('--package-directory', $PackageDirectory) }
if ($PackageManifestDigest) { $checkArguments += @('--package-digest', $PackageManifestDigest) }
if ($SourceDirectory) { $checkArguments += @('--source-directory', $SourceDirectory) }
& $node (Join-Path $PSScriptRoot 'lib/platform-test.mjs') @checkArguments
exit $LASTEXITCODE
