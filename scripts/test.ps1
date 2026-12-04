param([switch]$SkipUi, [switch]$SkipBrowser, [string]$ArtifactDirectory = (Join-Path $PSScriptRoot '../artifacts'), [string]$RuntimeDirectory = '')
$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifactDirectory=[IO.Path]::GetFullPath($ArtifactDirectory)
if(-not$RuntimeDirectory){$RuntimeDirectory=Join-Path $artifactDirectory 'test-runtime'}
$runtime=[IO.Path]::GetFullPath($RuntimeDirectory)
New-Item -ItemType Directory -Path $artifactDirectory -Force | Out-Null
# Exercise host-specific PowerShell/shortcut behavior before the longer native builds.
& node --test (Join-Path $root 'tests/launcher-entry.test.mjs')
if($LASTEXITCODE -ne 0){throw 'Launcher entry checks failed'}
& node --test (Join-Path $root 'tests/test-runner-artifacts.test.mjs')
if($LASTEXITCODE -ne 0){throw 'Test artifact routing checks failed'}
& dotnet run --project (Join-Path $root 'tests/AgentLauncher.TerminalModel.Tests/AgentLauncher.TerminalModel.Tests.csproj') -c Release
if($LASTEXITCODE -ne 0){throw 'Embedded terminal model tests failed'}
& dotnet run --project (Join-Path $root 'tests/AgentLauncher.ManualRelay.Tests/AgentLauncher.ManualRelay.Tests.csproj') -c Release
if($LASTEXITCODE -ne 0){throw 'Manual relay tests failed'}
foreach($project in @('tests/AgentLauncher.Soak','tests/AgentLauncher.Tests','src/AgentLauncher.Worker','src/AgentLauncher.App')){
  $name=Split-Path $project -Leaf
  & dotnet publish (Join-Path $root "$project/$name.csproj") -c Release -p:DefineConstants=INTEGRATION_TESTS -o $runtime --nologo -m:1
  if($LASTEXITCODE -ne 0){throw "Test publish failed: $name"}
}
& (Join-Path $PSScriptRoot 'test-soak-preflight.ps1') -RuntimeDirectory $runtime -ArtifactDirectory $artifactDirectory
$previousTestRoot=$env:AGENT_LAUNCHER_TEST_ROOT
$previousFakeSample=$env:AGENT_LAUNCHER_FAKE_SAMPLE
$env:AGENT_LAUNCHER_TEST_ROOT=Join-Path $env:TEMP ('AgentLauncher-tests-native-'+[guid]::NewGuid().ToString('N'))
$previousPiAgentDir=$env:PI_CODING_AGENT_DIR
try {
  # Even --version may initialize Pi's configuration. Tests must never write to the user's real agent directory.
  $env:PI_CODING_AGENT_DIR=Join-Path $env:AGENT_LAUNCHER_TEST_ROOT 'pi-config'
  Remove-Item Env:AGENT_LAUNCHER_FAKE_SAMPLE -ErrorAction SilentlyContinue
  & (Join-Path $runtime 'AgentLauncher.Tests.exe')
  if($LASTEXITCODE -ne 0){throw 'Native/model tests failed'}
  & (Join-Path $runtime 'AgentLauncher.Tests.exe') --sync-review-checks
  if($LASTEXITCODE -ne 0){throw 'Sync review checks failed'}
  & (Join-Path $runtime 'AgentLauncher.Tests.exe') --api-hub-checks
  if($LASTEXITCODE -ne 0){throw 'Account, browser and gateway checks failed'}
  $env:AGENT_LAUNCHER_FAKE_SAMPLE='1'
  $env:AGENT_LAUNCHER_TEST_ROOT=Join-Path $env:TEMP ('AgentLauncher-tests-repairs-'+[guid]::NewGuid().ToString('N'))
  & (Join-Path $runtime 'AgentLauncher.Tests.exe') --repair-checks
  if($LASTEXITCODE -ne 0){throw 'Repair checks failed'}
  Copy-Item (Join-Path $env:AGENT_LAUNCHER_TEST_ROOT 'repair-results.json') (Join-Path $artifactDirectory 'repair-results.json')
  $env:AGENT_LAUNCHER_TEST_ROOT=Join-Path $env:TEMP ('AgentLauncher-tests-stop-api-'+[guid]::NewGuid().ToString('N'))
  & (Join-Path $runtime 'AgentLauncher.Tests.exe') --managed-stop-api-checks
  if($LASTEXITCODE -ne 0){throw 'Managed stop API checks failed'}
  Copy-Item (Join-Path $env:AGENT_LAUNCHER_TEST_ROOT 'managed-stop-api-results.json') (Join-Path $artifactDirectory 'managed-stop-api-results.json')
  foreach($suite in @('unlimited-memory','local-execution','task-claim-archive','task-stop','admission-integration','startup-queue','parallel-batch','terminal-batch','integration')){
    $env:AGENT_LAUNCHER_TEST_ROOT=Join-Path $env:TEMP ('AgentLauncher-tests-'+$suite+'-'+[guid]::NewGuid().ToString('N'))
    $testArgument=if($suite -in @('integration','admission-integration','remote-execution-integration','remote-startup-e2e','sync-reliability-integration')){'--'+$suite}else{'--'+$suite+'-checks'}
    try { & (Join-Path $runtime 'AgentLauncher.Tests.exe') $testArgument }
    finally {
    $diagnostics=Join-Path $artifactDirectory ('ci-diagnostics/'+$suite)
    New-Item -ItemType Directory -Path $diagnostics -Force | Out-Null
    foreach($name in @('control.json','control.json.bak','monitor-pid.json','monitor-error.json','monitor-native-error.json','terminal-16-diagnostics.json','integration-results.json','unlimited-memory-results.json','task-stop-results.json','admission-integration-results.json','remote-execution-integration-results.json','remote-e2e-results.json','attempts')){
      $source=Join-Path $env:AGENT_LAUNCHER_TEST_ROOT $name
      if(Test-Path -LiteralPath $source){Copy-Item -LiteralPath $source -Destination $diagnostics -Recurse -Force}
    }
    }
    if($LASTEXITCODE -ne 0){throw "$suite checks failed"}
    if($suite -eq 'integration'){Copy-Item (Join-Path $env:AGENT_LAUNCHER_TEST_ROOT 'integration-results.json') (Join-Path $artifactDirectory 'integration-results.json')}
  }
  Remove-Item Env:AGENT_LAUNCHER_FAKE_SAMPLE
  if(-not $SkipUi){
    $env:AGENT_LAUNCHER_TEST_ROOT=Join-Path $env:TEMP ('AgentLauncher-tests-api-hub-'+[guid]::NewGuid().ToString('N'))
    $hubReport=Join-Path $artifactDirectory 'api-hub-ui'
    $p=Start-Process (Join-Path $runtime 'AgentLauncher.App.exe') -WindowStyle Hidden -ArgumentList '--api-hub-check',('"'+$hubReport+'"') -PassThru
    if(-not $p.WaitForExit(60000)){$p.Kill();throw 'Account and gateway UI check timed out'}
    if($p.ExitCode -ne 0 -or -not(Test-Path (Join-Path $hubReport 'api-hub-ui.json')) -or -not(Get-Content (Join-Path $hubReport 'api-hub-ui.json') -Raw | ConvertFrom-Json).Passed){throw 'Account and gateway UI check failed'}
    $env:AGENT_LAUNCHER_TEST_ROOT=Join-Path $env:TEMP ('AgentLauncher-tests-ui-'+[guid]::NewGuid().ToString('N'))
    $report=Join-Path $artifactDirectory 'ui'
    $progressPath=Join-Path $report 'ui-progress.json'
    $startedAt=[DateTime]::UtcNow;$lastProgressAt=$startedAt;$lastProgress='no UI progress recorded';$hardDeadline=$startedAt.AddSeconds(90)
    $p=Start-Process (Join-Path $runtime 'AgentLauncher.App.exe') -ArgumentList '--ui-check',('"'+$report+'"') -PassThru
    while(-not $p.WaitForExit(500)){
      try{$progressInfo=Get-Item $progressPath -ErrorAction Stop;if($progressInfo.LastWriteTimeUtc -ge $startedAt -and $progressInfo.LastWriteTimeUtc -gt $lastProgressAt){$lastProgressAt=$progressInfo.LastWriteTimeUtc;$lastProgress=Get-Content $progressPath -Raw -ErrorAction Stop}}catch{}
      $now=[DateTime]::UtcNow
      if($now -ge $hardDeadline -or ($now-$lastProgressAt).TotalSeconds -ge 30){try{$p.Kill()}catch{};if(-not $p.WaitForExit(5000)){throw "UI check could not stop after timeout; last progress: $lastProgress"};throw "UI check stalled or exceeded 90-second hard timeout; last progress: $lastProgress"}
    }
    if($p.ExitCode -ne 0 -or -not(Test-Path (Join-Path $report 'ui-checks.json'))){throw 'UI checks failed'}
    $env:AGENT_LAUNCHER_TEST_ROOT=Join-Path $env:TEMP ('AgentLauncher-tests-embedded-'+[guid]::NewGuid().ToString('N'))
    $env:AGENT_LAUNCHER_FAKE_SAMPLE='1'
    $embeddedReport=Join-Path $artifactDirectory 'embedded-ui.json'
    $p=Start-Process (Join-Path $runtime 'AgentLauncher.App.exe') -WindowStyle Hidden -ArgumentList '--embedded-check',('"'+$embeddedReport+'"') -PassThru
    if(-not $p.WaitForExit(60000)){$p.Kill();throw 'Embedded terminal UI check timed out'}
    if($p.ExitCode -ne 0 -or -not (Get-Content $embeddedReport -Raw | ConvertFrom-Json).Passed){$embeddedDetail=if(Test-Path -LiteralPath $embeddedReport){Get-Content $embeddedReport -Raw}else{'No embedded report was written'};throw "Embedded terminal UI check failed (exit $($p.ExitCode)): $embeddedDetail"}
    $env:AGENT_LAUNCHER_TEST_ROOT=Join-Path $env:TEMP ('AgentLauncher-tests-drain-four-'+[guid]::NewGuid().ToString('N'))
    $drainReport=Join-Path $env:AGENT_LAUNCHER_TEST_ROOT 'drain-four.json'
    $p=Start-Process (Join-Path $runtime 'AgentLauncher.App.exe') -WindowStyle Hidden -ArgumentList '--embedded-stage','drain-four',('"'+$drainReport+'"') -PassThru
    if(-not $p.WaitForExit(90000)){$p.Kill();throw "Four-pane drain timed out: $drainReport"}
    if($p.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $drainReport) -or -not (Get-Content -LiteralPath $drainReport -Raw | ConvertFrom-Json).Passed){throw "Four-pane drain failed (exit $($p.ExitCode)): $drainReport"}
    Copy-Item -LiteralPath $drainReport -Destination (Join-Path $artifactDirectory 'drain-four.json')
    $env:AGENT_LAUNCHER_TEST_ROOT=Join-Path $env:TEMP ('AgentLauncher-tests-close-'+[guid]::NewGuid().ToString('N'))
    $closeState=Join-Path $env:AGENT_LAUNCHER_TEST_ROOT 'close-state.json'
    $p=Start-Process (Join-Path $runtime 'AgentLauncher.App.exe') -WindowStyle Hidden -ArgumentList '--embedded-stage','close-window',('"'+$closeState+'"') -PassThru
    if(-not $p.WaitForExit(60000)){$p.Kill();throw 'Background-close and explicit-exit check timed out'}
    if($p.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $closeState)){throw 'Background-close and explicit-exit fixture failed'}
    $closed=Get-Content -LiteralPath $closeState -Raw -Encoding UTF8 | ConvertFrom-Json
    $receiptPath=Join-Path $env:AGENT_LAUNCHER_TEST_ROOT ('attempts/'+([guid]$closed.Attempt).ToString('N')+'/receipt.json')
    $receipt=Get-Content -LiteralPath $receiptPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $ledger=Get-Content -LiteralPath (Join-Path $env:AGENT_LAUNCHER_TEST_ROOT 'control.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $entries=@($ledger.Entries | Where-Object { $_.Plan.Id -eq $closed.Attempt })
    $sameAgentAlive=$false
    try{$agent=Get-Process -Id $closed.AgentPid -ErrorAction Stop;$sameAgentAlive=-not $agent.HasExited -and $agent.StartTime.ToUniversalTime().ToFileTimeUtc() -eq $receipt.ProcessTime}catch [Microsoft.PowerShell.Commands.ProcessCommandException]{}catch [System.InvalidOperationException]{}
    $passed=$closed.WindowCloseStoppedTask -eq $true -and $entries.Count -eq 1 -and $entries[0].State -eq 'Settled' -and $receipt.Phase -eq 'Finished' -and -not $sameAgentAlive
    $closeSummary=[ordered]@{Passed=$passed;WindowCloseStoppedTask=$closed.WindowCloseStoppedTask;Attempt=$closed.Attempt;State=if($entries.Count -gt 0){$entries[0].State}else{$null};Phase=$receipt.Phase;ExitCode=$receipt.ExitCode;SameAgentAlive=$sameAgentAlive;AppExitCode=$p.ExitCode} | ConvertTo-Json -Compress
    $closeSummary | Set-Content -LiteralPath (Join-Path $artifactDirectory 'close-ui.json') -Encoding UTF8
    if(-not $passed){throw ('Closing the launcher must stop and confirm the managed Agent before exiting: '+$closeSummary)}
  }
  & node --test (Join-Path $root 'tests/prototype.test.cjs')
  if($LASTEXITCODE -ne 0){throw 'Prototype model tests failed'}
  & node --test (Join-Path $root 'tests/omp-memory-guard.test.mjs')
  if($LASTEXITCODE -ne 0){throw 'Omp memory guard protocol checks failed'}
  if(-not $SkipBrowser){& node (Join-Path $root 'scripts/test-browser.mjs') $artifactDirectory;if($LASTEXITCODE -ne 0){throw 'Browser tests failed'}}
} finally {
  $env:PI_CODING_AGENT_DIR=$previousPiAgentDir
  $env:AGENT_LAUNCHER_FAKE_SAMPLE=$previousFakeSample
  $env:AGENT_LAUNCHER_TEST_ROOT=$previousTestRoot
  # Retain isolated evidence. Directory age cannot establish that another test process has stopped using it.
  # Cleanup is an explicit maintenance action after inspecting the concrete paths and active processes.
}
