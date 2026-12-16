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
$stagingParent=Join-Path $artifactDirectory 'staging'
New-Item -ItemType Directory -Path $stagingParent -Force | Out-Null
$vendor=Join-Path $stagingParent ('pi-'+[guid]::NewGuid().ToString('N'))
if(-not$CacheDirectory){$CacheDirectory=Join-Path $root 'artifacts/npm-cache-pi'}
$productInfo=Get-Content -LiteralPath (Join-Path $root 'runtime/product.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$deps=Get-Content -LiteralPath (Join-Path $root 'runtime/dependencies.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$productVersion=$productInfo.version
try{
& node (Join-Path $root 'scripts/prepare-pi-runtime.mjs') --input-manifest (Join-Path $root 'runtime/pi-model-data.lock.json') --output-directory $vendor
if($LASTEXITCODE -ne 0){throw 'Pinned Pi runtime preparation failed'}
# The lockfile pins every version; the cache only avoids repeat downloads. Workspaces are
# limited to the build:offline chain so unrelated apps/examples never enter node_modules.
$workspaces=@('packages/telemetry','packages/schema','packages/chord','packages/tui','packages/codemode','packages/mcp','packages/ai','packages/durable','packages/env','packages/agent','packages/coding-agent')
$workspaceArgs=@()
foreach($w in $workspaces){$workspaceArgs+='-w';$workspaceArgs+=$w}

if(-not(Test-Path -LiteralPath (Join-Path $vendor 'node_modules/.package-lock.json'))){
    Push-Location $vendor
    # Workspace filters skip the monorepo root, but every build script needs root TypeScript.
    try{& npm ci --prefer-offline --cache $CacheDirectory --ignore-scripts --no-audit --no-fund --include-workspace-root @workspaceArgs;if($LASTEXITCODE -ne 0){throw 'npm ci failed'}}finally{Pop-Location}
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
$dotnetPin=Get-Content -LiteralPath (Join-Path $root 'runtime/dotnet-host.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$pinnedDotnet=Join-Path $root ('artifacts/toolchains/dotnet-'+$dotnetPin.sdkVersion+'/dotnet.exe')
if(-not(Test-Path -LiteralPath $pinnedDotnet -PathType Leaf)){throw 'The pinned .NET SDK is missing; run scripts/prepare-dotnet-host.ps1 first.'}
$dotnetPath=(Resolve-Path -LiteralPath $pinnedDotnet).Path
$dotnetDigest=(Get-FileHash -LiteralPath $dotnetPath -Algorithm SHA256).Hash.ToLowerInvariant()
if($dotnetDigest -ne $dotnetPin.executableSha256){throw 'Pinned .NET executable digest mismatch.'}
$hostPublish=Join-Path $stagingParent ('host-'+[guid]::NewGuid().ToString('N'))
$hostPackageFiles=@()
try{
    Push-Location $root
    try{
        $sdkVersion=(& $dotnetPath --version | Out-String).Trim()
        if($LASTEXITCODE -ne 0 -or $sdkVersion -ne $dotnetPin.sdkVersion){throw 'The selected .NET SDK does not match runtime/dotnet-host.json.'}
        $hostBuildArtifacts=Join-Path $stagingParent ('host-build-'+[guid]::NewGuid().ToString('N'))
        & $dotnetPath publish (Join-Path $root 'src/AgentLauncher.Host/AgentLauncher.Host.csproj') -c Release -r win-x64 --self-contained true --artifacts-path $hostBuildArtifacts -o $hostPublish -p:UseAppHost=true -p:DebugSymbols=false -p:DebugType=None
        if($LASTEXITCODE -ne 0){throw 'Host publish failed'}
    }finally{Pop-Location}
    $hostExecutable=Join-Path $hostPublish 'AgentLauncher.Host.exe'
    if(-not(Test-Path -LiteralPath $hostExecutable -PathType Leaf)){throw 'Host apphost missing after publish'}
    $hostRuntimeConfig=Get-Content -LiteralPath (Join-Path $hostPublish 'AgentLauncher.Host.runtimeconfig.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $hostRuntimeOptions=$hostRuntimeConfig.runtimeOptions
    $hostRuntimeOptionNames=@($hostRuntimeOptions.PSObject.Properties.Name)
    if(($hostRuntimeOptionNames -contains 'framework') -or ($hostRuntimeOptionNames -contains 'frameworks')){throw 'Host publish still requires an installed shared .NET runtime'}
    if($hostRuntimeOptions.tfm -ne 'net10.0'){throw 'Host publish does not target net10.0'}
    foreach($requiredRuntimeFile in @('AgentLauncher.Host.dll','AgentLauncher.Host.deps.json','hostfxr.dll','hostpolicy.dll','coreclr.dll','System.Private.CoreLib.dll','clrjit.dll')){
        $requiredRuntimePath=Join-Path $hostPublish $requiredRuntimeFile
        if(-not(Test-Path -LiteralPath $requiredRuntimePath -PathType Leaf) -or (Get-Item -LiteralPath $requiredRuntimePath).Length -eq 0){throw "Required self-contained Host file is missing: $requiredRuntimeFile"}
    }
    $hostDepsText=Get-Content -LiteralPath (Join-Path $hostPublish 'AgentLauncher.Host.deps.json') -Raw -Encoding UTF8
    if(-not [regex]::IsMatch($hostDepsText,'"runtimeTarget"\s*:\s*\{\s*"name"\s*:\s*"[^"]*/win-x64"')){throw 'Host publish does not select the win-x64 runtime'}
    foreach($file in Get-ChildItem -LiteralPath $hostPublish -Recurse -File | Where-Object { $_.Extension -ne '.pdb' }){
        $relative=$file.FullName.Substring($hostPublish.Length+1).Replace('\','/')
        $packageRelative='runtime/'+$relative
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $product $packageRelative) -Force
        $hostPackageFiles+=$packageRelative
    }
}finally{
    if(Test-Path -LiteralPath $hostPublish){Remove-Item -LiteralPath $hostPublish -Recurse -Force}
}
if(-not($hostPackageFiles -contains 'runtime/AgentLauncher.Host.exe')){throw 'Host apphost missing from CLI runtime package'}
Copy-Item -LiteralPath (Join-Path $vendor 'pi-runtime-patches.json') -Destination (Join-Path $product 'runtime/pi-runtime-patches.json')
$shim="@echo off`r`n`"%~dp0runtime\node.exe`" `"%~dp0app\bin\embit.mjs`" %*`r`n"
foreach($entryName in @('embit.cmd','chipdeck.cmd')){[IO.File]::WriteAllText((Join-Path $product $entryName),$shim,$utf8)}
$productFiles=[ordered]@{schemaVersion=1;name='embit';version=$productVersion;files=[ordered]@{}}
foreach($rel in @('embit.cmd','chipdeck.cmd','runtime/node.exe','runtime/product.json','runtime/pi-runtime-patches.json','app/bin/embit.mjs','app/bin/chipdeck.mjs','dist/bundle/cli.js')){
    $productFiles.files[$rel]=(Get-FileHash -LiteralPath (Join-Path $product $rel) -Algorithm SHA256).Hash.ToLowerInvariant()
}


# Runtime payload: assets plus TypeScript compiled to ESM JavaScript, preserving
# the relative layout expected by runtime/packages/cli-runtime/src/extension.js.
$runtime=Join-Path $product 'runtime'
$jitiSource=Join-Path $root 'vendor/pi/node_modules/jiti'
if(-not (Test-Path -LiteralPath $jitiSource)){throw 'Missing vendor/pi/node_modules/jiti: the Pi bundle always loads extensions through jiti'}
# Pi 的 bundled Node 构建把 jiti 留作 external（scripts/build-coding-agent-bundle.mjs 的
# lazyJitiPlugin），扩展装载由 dist/bundle/chunks/jiti-static-loader 通过 require("jiti") 完成；
# 因此 jiti 不是可选项。按 Pi 的依赖锁核对版本，避免带入不匹配的装载器。
$jitiVersion=(Get-Content -LiteralPath (Join-Path $jitiSource 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json).version
# Windows PowerShell 5.1 的 ConvertFrom-Json 不能处理该锁文件的重复键，改用 Node 读取。
$lockedJitiVersion=(& node -e "process.stdout.write(require(process.argv[1]).packages['node_modules/jiti'].version)" (Join-Path $root 'vendor/pi/package-lock.json'))
if($LASTEXITCODE -ne 0){throw 'Failed to read vendor/pi/package-lock.json'}
if(-not $lockedJitiVersion -or $jitiVersion -ne $lockedJitiVersion){throw "jiti version mismatch: installed [$jitiVersion] != Pi lock [$lockedJitiVersion]"}
$runtimeAssets=@(
    @{Source='packages/prompt-system/resources/modes-v2'; Destination='prompts/modes-v2'; Label='prompt bundle modes-v2'},
    @{Source='docs/assets/chipdeck/skills'; Destination='skills'; Label='bundled skills'},
    @{Source='packages/contracts/schemas'; Destination='packages/contracts/schemas'; Label='contracts schemas'}
)
foreach($entry in $runtimeAssets){
    $sourcePath=Join-Path $root $entry.Source
    if(-not (Test-Path -LiteralPath $sourcePath)){throw "Runtime payload source missing: $($entry.Source)"}
}
# AP19.02/AP25.04: byte-, license-, and NOTICE-pinned skills only. The gate fails
# closed on an empty directory, unreviewed license, or any body/license drift.
& node (Join-Path $root 'scripts/verify-skill-bundle.mjs')
if($LASTEXITCODE -ne 0){throw 'Bundled skill provenance verification failed'}
if(-not (Test-Path -LiteralPath $runtime)){New-Item -ItemType Directory -Path $runtime -Force | Out-Null}
foreach($name in @('packages','prompts','skills')){$target=Join-Path $runtime $name;if(Test-Path -LiteralPath $target){Remove-Item -LiteralPath $target -Recurse -Force}}
& node (Join-Path $root 'scripts/build-cli-runtime.mjs') --target $runtime
if($LASTEXITCODE -ne 0){throw 'Runtime payload compilation failed'}
New-Item -ItemType Directory -Path (Join-Path $runtime 'prompts') -Force | Out-Null
# Compilation clears runtime/packages, so schemas are copied after it.
foreach($entry in $runtimeAssets){
    $sourcePath=Join-Path $root $entry.Source
    $destinationPath=Join-Path $runtime $entry.Destination
    $destinationParent=Split-Path -Parent $destinationPath
    if(-not (Test-Path -LiteralPath $destinationParent)){New-Item -ItemType Directory -Path $destinationParent -Force | Out-Null}
    Copy-Item -LiteralPath $sourcePath -Destination $destinationPath -Recurse
}
# AP25.04: the installed package must carry the exact LICENSE/NOTICE bytes its
# skill manifest references, and the copied skill bundle must still verify there.
$legalFiles=[ordered]@{'LICENSE'='LICENSE';'NOTICE'='NOTICE';'PI-LICENSE.txt'='vendor/pi/LICENSE'}
foreach($legalName in $legalFiles.Keys){
    $legalSource=Join-Path $root $legalFiles[$legalName]
    if(-not (Test-Path -LiteralPath $legalSource)){throw "Repository legal file missing: $legalName"}
    Copy-Item -LiteralPath $legalSource -Destination (Join-Path $product $legalName) -Force
}
& node (Join-Path $root 'scripts/verify-skill-bundle.mjs') --bundle (Join-Path $runtime 'skills') --repository $product
if($LASTEXITCODE -ne 0){throw 'Packaged skill license and NOTICE verification failed'}
# F11① supply: the Host lease verifies a fixed TS source tree plus a per-file manifest,
# so the package carries that tree (not the compiled JS graph) next to the Node runtime.
$workspaceRuntime=Join-Path $runtime 'workspace-runtime'
& node (Join-Path $root 'scripts/build-workspace-runtime.mjs') --target $workspaceRuntime
if($LASTEXITCODE -ne 0){throw 'Workspace runtime supply build failed'}
$workspaceRuntimeManifest=Join-Path $workspaceRuntime 'workspace-runtime.json'
if(-not(Test-Path -LiteralPath $workspaceRuntimeManifest)){throw 'Workspace runtime manifest missing'}
$workspaceRuntimeDigest=(Get-FileHash -LiteralPath $workspaceRuntimeManifest -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText((Join-Path $runtime 'workspace-runtime.sha256'),$workspaceRuntimeDigest,$utf8)

$nodeModules=Join-Path $product 'node_modules'
if(Test-Path -LiteralPath $nodeModules){Remove-Item -LiteralPath $nodeModules -Recurse -Force}
New-Item -ItemType Directory -Path $nodeModules -Force | Out-Null
Copy-Item -LiteralPath $jitiSource -Destination (Join-Path $nodeModules 'jiti') -Recurse

foreach($rel in @('runtime/packages/cli-runtime/src/extension.js','runtime/packages/package.json','runtime/prompts/modes-v2/manifest.json','runtime/skills/manifest.json')){
    $productFiles.files[$rel]=(Get-FileHash -LiteralPath (Join-Path $product $rel) -Algorithm SHA256).Hash.ToLowerInvariant()
}
# AP25.04: pin the installed skill payload (bodies, manifest, decision file) and
# the repository legal texts the manifest references, so package bytes cannot drift.
foreach($legalName in $legalFiles.Keys){
    $productFiles.files[$legalName]=(Get-FileHash -LiteralPath (Join-Path $product $legalName) -Algorithm SHA256).Hash.ToLowerInvariant()
}
$piPin=Get-Content -LiteralPath (Join-Path $root 'runtime/pi-upstream.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if($productFiles.files['PI-LICENSE.txt'] -ne $piPin.source.licenseSha256){throw 'Pi license digest mismatch'}
$skillsRoot=Join-Path $runtime 'skills'
$skillsPrefixLength=$skillsRoot.Length+1
foreach($file in Get-ChildItem -LiteralPath $skillsRoot -Recurse -File){
    $rel='runtime/skills/'+$file.FullName.Substring($skillsPrefixLength).Replace('\','/')
    $productFiles.files[$rel]=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
}
foreach($rel in $hostPackageFiles){
    $productFiles.files[$rel]=(Get-FileHash -LiteralPath (Join-Path $product $rel) -Algorithm SHA256).Hash.ToLowerInvariant()
}
# jiti 是扩展装载的硬依赖：逐文件纳入 product-files.json，缺失或被替换都能在核对时暴露。
$jitiRoot=Join-Path $nodeModules 'jiti'
$jitiPrefixLength=$jitiRoot.Length+1
foreach($file in Get-ChildItem -LiteralPath $jitiRoot -Recurse -File){
    $rel='node_modules/jiti/'+$file.FullName.Substring($jitiPrefixLength).Replace('\','/')
    $productFiles.files[$rel]=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
}
# Pin every supplied runtime file and its manifest digest in the product inventory.
$workspaceRuntimePrefixLength=$workspaceRuntime.Length+1
foreach($file in Get-ChildItem -LiteralPath $workspaceRuntime -Recurse -File){
    $rel='runtime/workspace-runtime/'+$file.FullName.Substring($workspaceRuntimePrefixLength).Replace('\','/')
    $productFiles.files[$rel]=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
}
$productFiles.files['runtime/workspace-runtime.sha256']=(Get-FileHash -LiteralPath (Join-Path $runtime 'workspace-runtime.sha256') -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText((Join-Path $product 'product-files.json'),($productFiles | ConvertTo-Json -Depth 5),$utf8)

# Smoke: package-local Node only, isolated state/agent dirs; never touches the user's production configuration.
$smokeRoot=Join-Path $env:TEMP ('AgentLauncher-tests-cli-smoke-'+[guid]::NewGuid().ToString('N'))
$previousState=$env:EMBIT_CLI_STATE_DIR;$previousAgent=$env:EMBIT_CODING_AGENT_DIR;$previousSession=$env:EMBIT_SESSION_DIR;$previousBundle=$env:EMBIT_PI_BUNDLE;$previousLegacyBundle=$env:CHIPDECK_PI_BUNDLE;$previousPackage=$env:PI_PACKAGE_DIR;$previousRuntimeRoot=$env:EMBIT_CLI_RUNTIME_ROOT
$previousConsoleEncoding=[Console]::OutputEncoding
$escapedVersion=[regex]::Escape($productVersion)
try{
    # PS 5.1 decodes native stdout with the OEM code page; the CLI emits UTF-8 JSON with
    # Chinese detail text, so decode as UTF-8 or ConvertFrom-Json receives invalid bytes.
    [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
    $env:EMBIT_CLI_STATE_DIR=Join-Path $smokeRoot 'state'
    $env:EMBIT_CODING_AGENT_DIR=Join-Path $smokeRoot 'agent'
    $env:EMBIT_SESSION_DIR=Join-Path $smokeRoot 'sessions'
    $env:EMBIT_CLI_RUNTIME_ROOT=$null
    $env:EMBIT_PI_BUNDLE=$null
    $env:CHIPDECK_PI_BUNDLE=$null
    $env:PI_PACKAGE_DIR=$null
    $nodeExe=Join-Path $product 'runtime/node.exe'
    $nodeVersion=& $nodeExe --version
    if($LASTEXITCODE -ne 0 -or $nodeVersion -ne "v$($deps.node.version)"){throw "Smoke failed: bundled node printed [$nodeVersion]"}
    $cli=Join-Path $product 'app/bin/embit.mjs'
    $hostExecutable=Join-Path $product 'runtime/AgentLauncher.Host.exe'
    $hostVersion=& $hostExecutable --version
    if($LASTEXITCODE -ne 0 -or $hostVersion -notmatch '^ChipDeck Host '){throw "Smoke failed: packaged Host printed [$hostVersion]"}
    & $nodeExe (Join-Path $PSScriptRoot 'check-convia-preflight.mjs') $product $productVersion
    if($LASTEXITCODE -ne 0){throw 'Smoke failed: Convia version/help compatibility'}
    $version="embit $productVersion"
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
    if($catalogExit -ne 0 -or @($catalog.data.commands).Count -ne 38){throw "Smoke failed: command count $(@($catalog.data.commands).Count) != 38"}
    foreach($required in @('session.history','session.fork','session.answer','project.git')) {
        if ($required -notin $catalog.data.commands.id) { throw "Smoke failed: missing command $required" }
    }
    $mcpRaw=& $nodeExe $cli command extension.mcp --action list --json
    $mcpExit=$LASTEXITCODE
    $mcp=($mcpRaw -join "`n") | ConvertFrom-Json
    if($mcpExit -ne 0 -or $mcp.state -ne 'completed'){throw 'Smoke failed: extension.mcp list did not run through the Pi runtime'}
    # AP25.04: the packaged CLI must expose the packaged skill directory and fixed provenance
    # without an installed agent directory shadowing it.
    $skillListRaw=& $nodeExe $cli command extension.skill --action list --json
    $skillListExit=$LASTEXITCODE
    $skillList=($skillListRaw -join "`n") | ConvertFrom-Json
    if($skillListExit -ne 0 -or $skillList.state -ne 'completed'){throw "Smoke failed: extension.skill list exit $skillListExit"}
    $expectedBundledRoot=[IO.Path]::GetFullPath((Join-Path $product 'runtime/skills'))
    $actualBundledRoot=[IO.Path]::GetFullPath([string]$skillList.data.bundledRoot)
    if(-not [string]::Equals($actualBundledRoot,$expectedBundledRoot,[StringComparison]::OrdinalIgnoreCase)){throw "Smoke failed: skill list read $actualBundledRoot instead of $expectedBundledRoot"}
    if($skillList.data.bundle.version -ne '1.1.0-design' -or $skillList.data.bundle.authorship -ne 'original-chipdeck-design' -or $skillList.data.bundle.upstreamTextCopied -ne $false -or $skillList.data.bundle.licenseReview.state -ne 'approved'){throw 'Smoke failed: bundled skill review metadata is incomplete'}
    $packagedSkills=@($skillList.data.skills)
    if($packagedSkills.Count -ne 6){throw "Smoke failed: packaged skill count $($packagedSkills.Count) != 6"}
    foreach($skillId in @('chipdeck.build-diagnose','chipdeck.code-review','chipdeck.datasheet-check','chipdeck.device-diagnose','chipdeck.project-inspect','chipdeck.poteto-method')){
        $skill=@($packagedSkills | Where-Object {$_.id -eq $skillId})
        if($skill.Count -ne 1){throw "Smoke failed: packaged skill $skillId count $($skill.Count) != 1"}
        if($skill[0].version -ne '1.1.0-design' -or $skill[0].source -ne 'bundled' -or $skill[0].error -ne $null){throw "Smoke failed: packaged skill $skillId provenance mismatch"}
        if($skill[0].sha256 -notmatch '^[0-9a-f]{64}$' -or [int64]$skill[0].bytes -le 0){throw "Smoke failed: packaged skill $skillId bytes or digest missing"}
        if($skill[0].license.spdx -ne 'Apache-2.0' -or $skill[0].license.licensePath -ne 'LICENSE' -or $skill[0].license.noticePath -ne 'NOTICE'){throw "Smoke failed: packaged skill $skillId license mismatch"}
    }
    $skillInspectRaw=& $nodeExe $cli command extension.skill --action inspect --id chipdeck.code-review --version $skillList.data.bundle.version --json
    $skillInspectExit=$LASTEXITCODE
    $skillInspect=($skillInspectRaw -join "`n") | ConvertFrom-Json
    if($skillInspectExit -ne 0 -or $skillInspect.state -ne 'completed' -or $skillInspect.data.source -ne 'bundled' -or $skillInspect.data.sha256 -notmatch '^[0-9a-f]{64}$' -or [int64]$skillInspect.data.size -le 0 -or $skillInspect.data.license.spdx -ne 'Apache-2.0'){throw 'Smoke failed: packaged skill inspect receipt mismatch'}
    foreach($runtimeRel in @('packages/cli-runtime/src/extension.js','packages/package.json','packages/contracts/schemas','prompts/modes-v2/manifest.json','skills/manifest.json','skills/LICENSE-REVIEW.json')){
        $runtimePath=Join-Path $runtime $runtimeRel
        if(-not (Test-Path -LiteralPath $runtimePath)){throw "Smoke failed: runtime payload missing $runtimePath"}
    }
    $noticesRaw=& $nodeExe $cli help --notices --json
    if($LASTEXITCODE -ne 0){throw 'Smoke failed: offline notices unavailable'}
    $notices=($noticesRaw -join "`n") | ConvertFrom-Json
    if($notices.data.version -ne $productVersion -or @($notices.data.notices).Count -ne $legalFiles.Count){throw 'Smoke failed: unexpected notices version or count'}
    $index=0
    foreach($legalName in $legalFiles.Keys){
        $entry=$notices.data.notices[$index]
        $original=[IO.File]::ReadAllText((Join-Path $root $legalFiles[$legalName]))
        if($entry.path -cne $legalName -or $entry.sha256 -cne $productFiles.files[$legalName] -or $entry.text -cne $original){
            throw "Smoke failed: offline notice differs from source: $legalName"
        }
        $index++
    }
    # 预编译产物必须能被原生 Node ESM 装载（不经过 jiti），否则编译/相对导入已损坏。
    $extensionUrl=[Uri]::new((Join-Path $runtime 'packages/cli-runtime/src/extension.js')).AbsoluteUri
    & $nodeExe --input-type=module -e "await import('$extensionUrl')"
    if($LASTEXITCODE -ne 0){throw 'Smoke failed: compiled runtime extension does not load as native ESM'}
    # 包内 Pi SDK 只携带 bundle 入口；dist/index.js 需要产品未随包的 workspace 依赖。
    $sdkUrl=[Uri]::new((Join-Path $product 'dist/bundle/index.js')).AbsoluteUri
    & $nodeExe --input-type=module -e "await import('$sdkUrl')"
    if($LASTEXITCODE -ne 0){throw 'Smoke failed: packaged Pi SDK bundle does not load as native ESM'}
    $jitiPackagePath=Join-Path $product 'node_modules/jiti/package.json'
    if(-not (Test-Path -LiteralPath $jitiPackagePath)){throw "Smoke failed: runtime payload missing $jitiPackagePath"}
    # 扩展装载最终由 Pi 的 jiti-static-loader 执行 require("jiti")；用同包 node 验证这份副本可加载。
    & $nodeExe -e "require(process.argv[1])" (Join-Path $product 'node_modules/jiti')
    if($LASTEXITCODE -ne 0){throw 'Smoke failed: packaged node cannot load node_modules/jiti'}
    Write-Output ("SMOKE version=$version entry=$entryVersion pi=$piVersion node=$nodeVersion host=$hostVersion nodeSha=$($exeHash.Substring(0,12)) doctor=ok commands=$(@($catalog.data.commands).Count) mcp=ok skills=6 product=$product smokeRoot=$smokeRoot")
}finally{
    [Console]::OutputEncoding=$previousConsoleEncoding
    $env:EMBIT_CLI_STATE_DIR=$previousState
    $env:EMBIT_CODING_AGENT_DIR=$previousAgent
    $env:EMBIT_SESSION_DIR=$previousSession
    $env:EMBIT_PI_BUNDLE=$previousBundle
    $env:CHIPDECK_PI_BUNDLE=$previousLegacyBundle
    $env:PI_PACKAGE_DIR=$previousPackage
    $env:EMBIT_CLI_RUNTIME_ROOT=$previousRuntimeRoot
}
}finally{
    if(Test-Path -LiteralPath $vendor){Remove-Item -LiteralPath $vendor -Recurse -Force}
}
