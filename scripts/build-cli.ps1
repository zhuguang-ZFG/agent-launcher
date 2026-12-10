param(
    [string]$ArtifactDirectory = (Join-Path $PSScriptRoot '../artifacts'),
    [string]$CacheDirectory = ''
)
# Assemble the chipdeck product: build the vendored Pi runtime (dist/bundle/cli.js),
# combine it with apps/cli under a root package.json whose version and piConfig come
# from runtime/product.json, and bundle the Node runtime pinned in runtime/dependencies.json
# so chipdeck.cmd never depends on a node on PATH. Pi receives PI_PACKAGE_DIR pointing
# at that root (APP_NAME/version/config dir).
$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifactDirectory=[IO.Path]::GetFullPath($ArtifactDirectory)
$vendor=Join-Path $root 'vendor/pi'
if(-not$CacheDirectory){$CacheDirectory=Join-Path $root 'artifacts/npm-cache-pi'}
$productInfo=Get-Content -LiteralPath (Join-Path $root 'runtime/product.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$deps=Get-Content -LiteralPath (Join-Path $root 'runtime/dependencies.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$productVersion=$productInfo.version
# The lockfile pins every version; the cache only avoids repeat downloads. Workspaces are
# limited to the build:offline chain so unrelated apps/examples never enter node_modules.
$workspaces=@('packages/telemetry','packages/schema','packages/chord','packages/tui','packages/codemode','packages/mcp','packages/ai','packages/durable','packages/env','packages/agent','packages/coding-agent')
$workspaceArgs=@()
foreach($w in $workspaces){$workspaceArgs+='-w';$workspaceArgs+=$w}

if(-not(Test-Path -LiteralPath (Join-Path $vendor 'node_modules/.package-lock.json'))){
    Push-Location $vendor
    try{& npm ci --prefer-offline --cache $CacheDirectory --ignore-scripts --no-audit --no-fund @workspaceArgs;if($LASTEXITCODE -ne 0){throw 'npm ci failed'}}finally{Pop-Location}
}
# Provider data is generated output, not vendored source: hydrate it offline from the pinned
# models.all.json snapshot and require every recorded output to match its locked SHA-256.
$modelDataLock=Get-Content -LiteralPath (Join-Path $root 'runtime/pi-model-data.lock.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$aiRoot=Join-Path $vendor 'packages/ai'
& node (Join-Path $aiRoot 'scripts/hydrate-model-catalog.ts') (Join-Path $root 'vendor/pi-model-data/models.all.json')
if($LASTEXITCODE -ne 0){throw 'Model data hydration failed'}
foreach($output in $modelDataLock.outputs){
    $outputPath=Join-Path $aiRoot $output.path
    if(-not(Test-Path -LiteralPath $outputPath)){throw "Model data output missing: $($output.path)"}
    $outputHash=(Get-FileHash -LiteralPath $outputPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if($outputHash -ne $output.sha256){throw "Model data hash mismatch: $($output.path)"}
}
Push-Location $vendor
try{& npm run build:offline;if($LASTEXITCODE -ne 0){throw 'Pi build:offline failed'}}finally{Pop-Location}
$bundle=Join-Path $vendor 'packages/coding-agent/dist/bundle/cli.js'
if(-not(Test-Path -LiteralPath $bundle)){throw "Pi runtime bundle missing: $bundle"}
# Pinned Node runtime from runtime/dependencies.json; verified against both recorded hashes.
$nodeArchiveDir=Join-Path $artifactDirectory 'runtime-cache'
New-Item -ItemType Directory -Path $nodeArchiveDir -Force | Out-Null
$nodeArchive=Join-Path $nodeArchiveDir ([IO.Path]::GetFileName($deps.node.archive))
if(-not(Test-Path -LiteralPath $nodeArchive)){
    $ProgressPreference='SilentlyContinue'
    Invoke-WebRequest -Uri $deps.node.archive -OutFile $nodeArchive -UseBasicParsing
}
$archiveHash=(Get-FileHash -LiteralPath $nodeArchive -Algorithm SHA256).Hash.ToLowerInvariant()
if($archiveHash -ne $deps.node.sha256.ToLowerInvariant()){throw "Node archive hash mismatch: $archiveHash"}
$extractDir=Join-Path $env:TEMP ('chipdeck-node-'+[guid]::NewGuid().ToString('N'))
try{
    Expand-Archive -LiteralPath $nodeArchive -DestinationPath $extractDir -Force
    $nodeSource=Get-ChildItem -LiteralPath $extractDir -Recurse -Filter 'node.exe' | Select-Object -First 1
    if(-not$nodeSource){throw 'node.exe missing from archive'}
    New-Item -ItemType Directory -Path (Join-Path $artifactDirectory 'staging') -Force | Out-Null
    Copy-Item -LiteralPath $nodeSource.FullName -Destination (Join-Path $artifactDirectory 'staging/node.exe') -Force
}finally{Remove-Item -LiteralPath $extractDir -Recurse -Force -ErrorAction SilentlyContinue}
$stagedNode=Join-Path $artifactDirectory 'staging/node.exe'
$exeHash=(Get-FileHash -LiteralPath $stagedNode -Algorithm SHA256).Hash.ToLowerInvariant()
if($exeHash -ne $deps.node.executableSha256.ToLowerInvariant()){throw "node.exe hash mismatch: $exeHash"}

$product=Join-Path $artifactDirectory 'cli-preview/embit'
if(Test-Path -LiteralPath $product){Remove-Item -LiteralPath $product -Recurse -Force}
New-Item -ItemType Directory -Path $product -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $product 'app') -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $product 'dist') -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $product 'runtime') -Force | Out-Null

$manifest=[ordered]@{
    name='embit'
    version=$productVersion
    private=$true
    type='module'
    description='Embit CLI built on the vendored Pi coding agent runtime'
    piConfig=[ordered]@{name='embit';configDir='.embit'}
    engines=[ordered]@{node='>=22'}
}
$utf8=[Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText((Join-Path $product 'package.json'),($manifest | ConvertTo-Json -Depth 5),$utf8)

foreach($name in @('bin','src','package.json')){Copy-Item -LiteralPath (Join-Path $root "apps/cli/$name") -Destination (Join-Path $product 'app') -Recurse}
$appManifestPath=Join-Path $product 'app/package.json'
$appManifest=Get-Content -LiteralPath $appManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$appManifest.version=$productVersion
[IO.File]::WriteAllText($appManifestPath,($appManifest | ConvertTo-Json -Depth 10),$utf8)
Copy-Item -Path (Join-Path $vendor 'packages/coding-agent/dist/*') -Destination (Join-Path $product 'dist') -Recurse
if(-not(Test-Path -LiteralPath (Join-Path $product 'dist/bundle/cli.js'))){throw 'dist/bundle/cli.js missing after assembly'}
Copy-Item -LiteralPath $stagedNode -Destination (Join-Path $product 'runtime/node.exe')
Copy-Item -LiteralPath (Join-Path $root 'runtime/product.json') -Destination (Join-Path $product 'runtime/product.json')
$shim="@echo off`r`n`"%~dp0runtime\node.exe`" `"%~dp0app\bin\embit.mjs`" %*`r`n"
foreach($entryName in @('embit.cmd','chipdeck.cmd')){[IO.File]::WriteAllText((Join-Path $product $entryName),$shim,$utf8)}
$productFiles=[ordered]@{schemaVersion=1;name='embit';version=$productVersion;files=[ordered]@{}}
foreach($rel in @('embit.cmd','chipdeck.cmd','runtime/node.exe','runtime/product.json','app/bin/embit.mjs','app/bin/chipdeck.mjs','dist/bundle/cli.js')){
    $productFiles.files[$rel]=(Get-FileHash -LiteralPath (Join-Path $product $rel) -Algorithm SHA256).Hash.ToLowerInvariant()
}
[IO.File]::WriteAllText((Join-Path $product 'product-files.json'),($productFiles | ConvertTo-Json -Depth 5),$utf8)

# Smoke: package-local Node only, isolated state/agent dirs; never touches the user's production configuration.
$smokeRoot=Join-Path $env:TEMP ('AgentLauncher-tests-cli-smoke-'+[guid]::NewGuid().ToString('N'))
$previousState=$env:EMBIT_CLI_STATE_DIR;$previousAgent=$env:EMBIT_CODING_AGENT_DIR;$previousSession=$env:EMBIT_SESSION_DIR;$previousBundle=$env:EMBIT_PI_BUNDLE;$previousLegacyBundle=$env:CHIPDECK_PI_BUNDLE;$previousPackage=$env:PI_PACKAGE_DIR
$previousConsoleEncoding=[Console]::OutputEncoding
$escapedVersion=[regex]::Escape($productVersion)
try{
    # PS 5.1 decodes native stdout with the OEM code page; the CLI emits UTF-8 JSON with
    # Chinese detail text, so decode as UTF-8 or ConvertFrom-Json receives invalid bytes.
    [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
    $env:EMBIT_CLI_STATE_DIR=Join-Path $smokeRoot 'state'
    $env:EMBIT_CODING_AGENT_DIR=Join-Path $smokeRoot 'agent'
    $env:EMBIT_SESSION_DIR=Join-Path $smokeRoot 'sessions'
    $env:EMBIT_PI_BUNDLE=$null
    $env:CHIPDECK_PI_BUNDLE=$null
    $env:PI_PACKAGE_DIR=$null
    $nodeExe=Join-Path $product 'runtime/node.exe'
    $nodeVersion=& $nodeExe --version
    if($LASTEXITCODE -ne 0 -or $nodeVersion -ne "v$($deps.node.version)"){throw "Smoke failed: bundled node printed [$nodeVersion]"}
    $cli=Join-Path $product 'app/bin/embit.mjs'
    $version=& $nodeExe $cli --version
    if($LASTEXITCODE -ne 0 -or $version -notmatch "^embit $escapedVersion"){throw "Smoke failed: --version printed [$version]"}
    foreach($entryName in @('embit.cmd','chipdeck.cmd')){
        $entry=Join-Path $product $entryName
        $entryVersion=& $entry --version
        if($LASTEXITCODE -ne 0 -or $entryVersion -notmatch "^embit $escapedVersion"){throw "Smoke failed: $entryName --version printed [$entryVersion]"}
    }
    $env:PI_PACKAGE_DIR=$product
    $piVersion=& $nodeExe (Join-Path $product 'dist/bundle/cli.js') --version
    if($LASTEXITCODE -ne 0 -or $piVersion -ne $productVersion){throw "Smoke failed: Pi branding --version printed [$piVersion]"}
    $env:PI_PACKAGE_DIR=$null
    $doctorRaw=& $nodeExe $cli doctor --json
    $doctorExit=$LASTEXITCODE
    $doctor=($doctorRaw -join "`n") | ConvertFrom-Json
    if($doctorExit -ne 0 -or $doctor.state -ne 'completed'){throw "Smoke failed: doctor exit $doctorExit"}
    $catalogRaw=& $nodeExe $cli command command.help --json
    $catalogExit=$LASTEXITCODE
    $catalog=($catalogRaw -join "`n") | ConvertFrom-Json
    if($catalogExit -ne 0 -or @($catalog.data.commands).Count -ne 32){throw "Smoke failed: command count $(@($catalog.data.commands).Count) != 32"}
    $mcpRaw=& $nodeExe $cli command extension.mcp --action list --json
    $mcpExit=$LASTEXITCODE
    $mcp=($mcpRaw -join "`n") | ConvertFrom-Json
    if($mcpExit -ne 0 -or $mcp.state -ne 'completed'){throw 'Smoke failed: extension.mcp list did not run through the Pi runtime'}
    Write-Output ("SMOKE version=$version entry=$entryVersion pi=$piVersion node=$nodeVersion nodeSha=$($exeHash.Substring(0,12)) doctor=ok commands=32 mcp=ok product=$product smokeRoot=$smokeRoot")
}finally{
    [Console]::OutputEncoding=$previousConsoleEncoding
    $env:EMBIT_CLI_STATE_DIR=$previousState
    $env:EMBIT_CODING_AGENT_DIR=$previousAgent
    $env:EMBIT_SESSION_DIR=$previousSession
    $env:EMBIT_PI_BUNDLE=$previousBundle
    $env:CHIPDECK_PI_BUNDLE=$previousLegacyBundle
    $env:PI_PACKAGE_DIR=$previousPackage
}
