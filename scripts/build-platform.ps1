param(
    [Parameter(Mandatory=$true)][ValidateSet('source','candidate','product')][string]$Phase,
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [string]$PayloadDirectory,
    [string]$FrozenInputs,
    [string]$SourceDirectory,
    [string]$SourceManifestDigest
)
$ErrorActionPreference = 'Stop'
$node = (Get-Command node.exe -CommandType Application).Source
$arguments = @($Phase, $OutputDirectory)
if ($Phase -eq 'candidate') {
    if (!$PayloadDirectory -or !$FrozenInputs) { throw 'Candidate requires -PayloadDirectory and -FrozenInputs' }
    $arguments += @($PayloadDirectory, $FrozenInputs)
} elseif ($PayloadDirectory -or $FrozenInputs) { throw 'Payload inputs are only valid for the candidate phase' }
if ($SourceDirectory -or $SourceManifestDigest) {
    if ($Phase -ne 'product' -or !$SourceDirectory -or !$SourceManifestDigest) { throw 'Product requires both source options when reusing a frozen F03 build' }
    $arguments += @($SourceDirectory, $SourceManifestDigest)
}
& $node (Join-Path $PSScriptRoot 'lib/platform-build.mjs') @arguments
exit $LASTEXITCODE
