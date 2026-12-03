param([Parameter(Mandatory=$true)][string]$RuntimeDirectory, [string]$ArtifactDirectory = (Join-Path $PSScriptRoot '../artifacts'))
$ErrorActionPreference='Stop'
$runtime=[IO.Path]::GetFullPath($RuntimeDirectory)
$artifactDirectory=[IO.Path]::GetFullPath($ArtifactDirectory)
$diagnostics=Join-Path $artifactDirectory 'ci-diagnostics/soak-preflight'
$testRoot=Join-Path $env:TEMP ('AgentLauncher-tests-soak-preflight-'+[guid]::NewGuid().ToString('N'))
$output=Join-Path $testRoot 'evidence'
$previousTestRoot=$env:AGENT_LAUNCHER_TEST_ROOT
$previousFakeSample=$env:AGENT_LAUNCHER_FAKE_SAMPLE
try {
  $env:AGENT_LAUNCHER_TEST_ROOT=$testRoot
  Remove-Item Env:AGENT_LAUNCHER_FAKE_SAMPLE -ErrorAction SilentlyContinue
  & (Join-Path $runtime 'SoakRunner.exe') observe --root $testRoot --runtime $runtime --admission-only --startup-seconds 20 --out $output
  $runnerExit=$LASTEXITCODE
  $report=Get-Content -LiteralPath (Join-Path $output 'soak-result.json') -Encoding UTF8 -Raw | ConvertFrom-Json
  if($runnerExit -ne 0){throw "Soak preflight failed (exit $runnerExit): $($report.failure)"}
  if($report.status -ne 'admission-allowed' -or $report.stability.eligible -or $report.rounds.Count -ne 0){throw 'Invalid admission-only result'}
  $admission=$report.preflight
  if($admission.decision -ne 'Allow' -or $admission.policy.mode -ne 'unlimited' -or $admission.policy.cpuRate -ne 0 -or $admission.policy.jobMemoryLimit -ne 0 -or $admission.policy.planningBytes -ne 0){throw 'Soak preflight used an obsolete resource policy'}
  if(-not $admission.rootCpuMatches -or $admission.monitoredRootCpuRate -ne 0 -or $admission.nativeRootCpuFlags -ne 0 -or $admission.nativeRootCpuRate -ne 0 -or $admission.nativeRootMemoryLimit -ne 0){throw 'Unlimited root Job policy was not verified in the kernel'}
  if($admission.requested.Count -ne 2 -or @($admission.requested | Where-Object {-not $_.unlimited -or $_.jobMemoryLimit -ne 0 -or $_.planningBytes -ne 0}).Count){throw 'Preflight budgets are not explicitly unlimited'}
  $reservation=$report.preflightReservation
  if(-not $reservation.ok -or $reservation.entries.Count -ne 2 -or @($reservation.entries | Where-Object {$_.state -ne 'Pending' -or $_.mode -ne 'unlimited' -or $_.cpuRate -ne 0 -or $_.budget -ne 0 -or $_.jobMemoryLimit -ne 0 -or $_.planningBytes -ne 0}).Count){throw 'Current soak plans were not reserved with unlimited resources'}
  if(-not $report.preflightReservationsRevoked -or -not $report.cleanup.verified -or @($report.cleanup.errors).Count -or $report.cleanup.monitorLeftRunning){throw 'Soak preflight cleanup was not verified'}
  Write-Host 'PASS S0.6 real soak preflight: unlimited root Job, two reservations, verified cleanup (no stability claim)'
} finally {
  $env:AGENT_LAUNCHER_TEST_ROOT=$previousTestRoot
  $env:AGENT_LAUNCHER_FAKE_SAMPLE=$previousFakeSample
  New-Item -ItemType Directory -Path $diagnostics -Force | Out-Null
  foreach($source in @($output,(Join-Path $testRoot 'control.json'),(Join-Path $testRoot 'monitor-error.json'))){
    if(Test-Path -LiteralPath $source){Copy-Item -LiteralPath $source -Destination $diagnostics -Recurse -Force}
  }
}
