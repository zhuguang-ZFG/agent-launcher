param(
    [string]$OutputDirectory = '',
    [string]$Dotnet = ''
)
$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$pin = Get-Content -Raw -Encoding UTF8 (Join-Path $repository 'runtime/dotnet-host.json') | ConvertFrom-Json
# The Host freezes these contract values in CoordinatorPayloadInspection. Refuse to stage a payload the Host would reject.
if ($pin.runtimeIdentifier -ne 'win-x64' -or $pin.runtimeVersion -ne '10.0.15') {
    throw 'runtime/dotnet-host.json no longer matches the frozen payload contract; update this stager together with the Host.'
}
$artifactsRoot = [IO.Path]::GetFullPath((Join-Path $repository 'artifacts'))
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $artifactsRoot ('coordinator-payload-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
$outputPath = [IO.Path]::GetFullPath($OutputDirectory)
while ($outputPath.Length -gt 3 -and ($outputPath.EndsWith('\') -or $outputPath.EndsWith('/'))) {
    $outputPath = $outputPath.Substring(0, $outputPath.Length - 1)
}
$artifactPrefix = $artifactsRoot + [IO.Path]::DirectorySeparatorChar
if (-not $outputPath.StartsWith($artifactPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Choose a new staging directory under this repository artifacts/.'
}
if (Test-Path -LiteralPath $outputPath) {
    if ((Get-ChildItem -LiteralPath $outputPath -Force | Measure-Object).Count -ne 0) {
        throw 'The staging directory already contains files; choose a new directory instead of overwriting evidence.'
    }
}

$pinnedDotnet = Join-Path $repository ('artifacts/toolchains/dotnet-' + $pin.sdkVersion + '/dotnet.exe')
if (-not $Dotnet) { $Dotnet = $pinnedDotnet }
if (-not (Test-Path -LiteralPath $Dotnet -PathType Leaf)) { throw 'The pinned .NET SDK is missing; run scripts/prepare-dotnet-host.ps1 first.' }
$dotnetPath = (Resolve-Path -LiteralPath $Dotnet).Path
if ($dotnetPath -ieq [IO.Path]::GetFullPath($pinnedDotnet)) {
    $executableDigest = (Get-FileHash -LiteralPath $dotnetPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($executableDigest -ne $pin.executableSha256) { throw 'Pinned .NET executable digest mismatch.' }
}
$sdkVersion = (& $dotnetPath --version | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $sdkVersion -ne $pin.sdkVersion) { throw 'The selected .NET SDK does not match runtime/dotnet-host.json.' }

$project = Join-Path $repository 'src/AgentLauncher.Host/AgentLauncher.Host.csproj'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:MSBUILDDISABLENODEREUSE = '1'
New-Item -ItemType Directory -Path $outputPath -Force | Out-Null

# The Host that runs plan/apply stays framework-dependent and is launched with the pinned SDK. Its payload must sit beside it.
& $dotnetPath publish $project --configuration Release --nologo -m:1 --output $outputPath `
    -p:UseAppHost=false -p:DebugType=None -p:DebugSymbols=false -p:GenerateDocumentationFile=false
if ($LASTEXITCODE -ne 0) { throw "Framework-dependent Host publish failed: $LASTEXITCODE" }

$payloadPath = [IO.Path]::GetFullPath((Join-Path $outputPath 'coordinator-payload'))
$payloadPrefix = $payloadPath + [IO.Path]::DirectorySeparatorChar
if (-not $payloadPath.StartsWith($outputPath + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The payload directory must remain inside the staging directory.'
}
& $dotnetPath publish $project --configuration Release --nologo -m:1 --output $payloadPath `
    --runtime win-x64 --self-contained true `
    -p:UseAppHost=true -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false -p:GenerateDocumentationFile=false
if ($LASTEXITCODE -ne 0) { throw "Self-contained payload publish failed: $LASTEXITCODE" }

$required = @('AgentLauncher.Host.exe', 'AgentLauncher.Host.dll', 'AgentLauncher.Host.deps.json',
    'AgentLauncher.Host.runtimeconfig.json', 'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'System.Private.CoreLib.dll', 'clrjit.dll')
foreach ($name in $required) {
    $file = Join-Path $payloadPath $name
    if (-not (Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) {
        throw "Required self-contained runtime component is missing: $name"
    }
}
$runtimeConfig = Get-Content -Raw -Encoding UTF8 (Join-Path $payloadPath 'AgentLauncher.Host.runtimeconfig.json') | ConvertFrom-Json
$runtimeOptions = $runtimeConfig.runtimeOptions
$optionNames = @($runtimeOptions.PSObject.Properties.Name)
if (($optionNames -contains 'framework') -or ($optionNames -contains 'frameworks')) { throw 'Published runtimeconfig still requests a shared framework.' }
if ($runtimeOptions.tfm -ne 'net10.0') { throw 'Published runtimeconfig does not target net10.0.' }
$depsPath = Join-Path $payloadPath 'AgentLauncher.Host.deps.json'
if ((Get-Item -LiteralPath $depsPath).Length -gt 4MB) { throw 'Published deps.json exceeds the Host inspection bound.' }
$depsText = Get-Content -Raw -Encoding UTF8 $depsPath
if (-not [regex]::IsMatch($depsText, '"runtimeTarget"\s*:\s*\{\s*"name"\s*:\s*"[^"]*/win-x64"')) {
    throw 'Published deps.json does not select the win-x64 runtime target.'
}

$manifestPath = Join-Path $payloadPath 'payload-manifest.json'
if (Test-Path -LiteralPath $manifestPath) { throw 'The staging directory already contains a payload manifest.' }
$seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
$entries = @()
$total = 0L
foreach ($item in Get-ChildItem -LiteralPath $payloadPath -Recurse -Force -File) {
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Payload contains a reparse point: $($item.FullName)" }
    if (-not $item.FullName.StartsWith($payloadPath + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Payload file escapes its directory: $($item.FullName)"
    }
    $relative = $item.FullName.Substring($payloadPath.Length + 1).Replace('\', '/')
    $unsafeSegments = @($relative.Split('/') | Where-Object { $_ -eq '' -or $_ -eq '.' -or $_ -eq '..' -or $_.EndsWith('.') })
    if ($relative -notmatch '^[A-Za-z0-9._/-]+$' -or $unsafeSegments.Count -ne 0) {
        throw "Payload path needs escaping or normalization: $relative"
    }
    if (-not $seen.Add($relative)) { throw "Payload paths collide: $relative" }
    if ($seen.Count -gt 5000) { throw 'Payload exceeds 5000 files.' }
    if ($item.Length -gt 256MB) { throw "Payload file exceeds 256 MiB: $relative" }
    $total += $item.Length
    if ($total -gt 1GB) { throw 'Payload exceeds its 1 GiB aggregate bound.' }
    $hash = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $entries += [pscustomobject]@{ path = $relative; length = $item.Length; sha256 = $hash }
}
if ($entries.Count -eq 0) { throw 'The staged payload is empty.' }
$entries = @($entries | Sort-Object -Property path)
$builder = New-Object Text.StringBuilder
[void]$builder.Append('{"schemaVersion":1,"runtimeIdentifier":"win-x64","selfContained":true,"entryPoint":"AgentLauncher.Host.exe","trustKind":"admin-reviewed-digest","runtimeVersion":"10.0.15","protocolVersion":1,"resourceNamespaceVersion":1,"files":[')
for ($index = 0; $index -lt $entries.Count; $index++) {
    if ($index -gt 0) { [void]$builder.Append(',') }
    $entry = $entries[$index]
    [void]$builder.Append('{"path":"').Append($entry.path).Append('","length":').Append($entry.length).Append(',"sha256":"').Append($entry.sha256).Append('"}')
}
[void]$builder.Append(']}')
[IO.File]::WriteAllText($manifestPath, $builder.ToString() + "`n", (New-Object Text.UTF8Encoding($false)))

$manifestDigest = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash.ToLowerInvariant()
$result = [ordered]@{
    schemaVersion = 1
    outputDirectory = $outputPath
    payloadDirectory = $payloadPath
    manifestPath = $manifestPath
    manifestSha256 = $manifestDigest
    runtimeVersion = $pin.runtimeVersion
    runtimeIdentifier = $pin.runtimeIdentifier
    entryPoint = 'AgentLauncher.Host.exe'
    fileCount = $entries.Count
    totalBytes = $total
    runCommand = '"' + $dotnetPath + '" "' + (Join-Path $outputPath 'AgentLauncher.Host.dll') + '" authority plan'
}
$json = $result | ConvertTo-Json -Depth 4
[IO.File]::WriteAllText((Join-Path $outputPath 'staging.json'), $json + "`n", (New-Object Text.UTF8Encoding($false)))
$json
