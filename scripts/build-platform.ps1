param(
    [Parameter(Mandatory=$true)][ValidateSet('source','product')][string]$Phase,
    [Parameter(Mandatory=$true)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$node = (Get-Command node.exe -CommandType Application).Source
& $node (Join-Path $PSScriptRoot 'lib/platform-build.mjs') $Phase $OutputDirectory
exit $LASTEXITCODE
