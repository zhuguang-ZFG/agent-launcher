param(
    [Parameter(Mandatory=$true)][string]$Archive,
    [Parameter(Mandatory=$true)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$pin = Get-Content -Raw -Encoding UTF8 (Join-Path $repository 'runtime/dotnet-host.json') | ConvertFrom-Json
$archivePath = (Resolve-Path -LiteralPath $Archive).Path
if ((Get-Item -LiteralPath $archivePath).Length -ne $pin.archiveByteLength) { throw 'Pinned .NET SDK archive length mismatch.' }
if ((Get-FileHash -LiteralPath $archivePath -Algorithm SHA512).Hash.ToLowerInvariant() -ne $pin.archiveSha512) {
    throw 'Pinned .NET SDK archive SHA-512 mismatch.'
}
$outputPath = [IO.Path]::GetFullPath($OutputDirectory)
$artifactRoot = [IO.Path]::GetFullPath((Join-Path $repository 'artifacts')) + [IO.Path]::DirectorySeparatorChar
if (-not $outputPath.StartsWith($artifactRoot, [StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $outputPath)) {
    throw 'Choose a new SDK directory under this repository artifacts/.'
}
$ancestor = Split-Path $outputPath -Parent
while (-not (Test-Path -LiteralPath $ancestor)) { $ancestor = Split-Path $ancestor -Parent }
$current = Get-Item -LiteralPath $ancestor
while ($current) {
    if (($current.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'SDK directory ancestor is a reparse point.' }
    $current = $current.Parent
}
New-Item -ItemType Directory -Path $outputPath | Out-Null
& (Join-Path $env:SystemRoot 'System32/tar.exe') -xf $archivePath -C $outputPath
if ($LASTEXITCODE -ne 0) { throw "SDK extraction failed: $LASTEXITCODE" }
$executable = Join-Path $outputPath 'dotnet.exe'
$executableDigest = (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash.ToLowerInvariant()
if ($executableDigest -ne $pin.executableSha256) { throw 'Extracted .NET executable digest mismatch.' }
$sdkVersion = (& $executable --version | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $sdkVersion -ne $pin.sdkVersion) { throw 'Extracted .NET SDK version mismatch.' }
$sdkInfo = @(& $executable --list-runtimes)
if ($LASTEXITCODE -ne 0 -or -not ($sdkInfo | Where-Object { $_ -match "^Microsoft.NETCore.App $([regex]::Escape($pin.runtimeVersion)) " })) {
    throw 'Extracted .NET Host runtime mismatch.'
}
$result = [ordered]@{
    schemaVersion = 1
    sdkVersion = $sdkVersion
    runtimeVersion = $pin.runtimeVersion
    executable = $executable
    executableSha256 = $executableDigest
    archiveSha512 = $pin.archiveSha512
    targetFramework = $pin.targetFramework
}
$json = $result | ConvertTo-Json -Depth 4
[IO.File]::WriteAllText((Join-Path $outputPath 'chipdeck-sdk.json'), $json + "`n", (New-Object Text.UTF8Encoding($false)))
$json
