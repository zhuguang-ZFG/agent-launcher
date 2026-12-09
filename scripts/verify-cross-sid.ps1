[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Artifacts,
    [string]$OperationId = '66dd32c4-9965-4c3f-b459-1125087d1db5',
    [string]$Dotnet = '',
    [string]$HostDll = '',
    [switch]$DryRun
)
# Verifies that a second local SID cannot reach the provisioned coordinator:
#   1. sc query ChipDeck.Coordinator.v1 fails,
#   2. the protected authority record cannot be read,
#   3. authority status exits non-zero without a receipt.
# Live mode requires an elevated shell, creates a temporary local standard user with a
# random password that is never written to any file or stream, runs read-only probes as
# that user, and always deletes the user, its profile, and the scratch copy in finally.
# Dry-run mode validates inputs, prints the plan, writes dry-run.json, and mutates only
# the requested artifacts directory. ASCII-only body on purpose: Windows PowerShell 5.1.
$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$authorityPath = 'C:\ProgramData\ChipDeck.Coordinator.v1\.chipdeck-authority.json'
$serviceName = 'ChipDeck.Coordinator.v1'
$denialPattern = '(?i)access is denied|access denied|accessdenied|unauthorizedaccess|accessdeniedexception|\u62d2\u7edd\u8bbf\u95ee|\u8bbf\u95ee\u88ab\u62d2\u7edd|\u672a\u6388\u6743'
$script:tempUserName = $null
$script:tempUserSid = $null
$script:tempPassword = $null
$script:passwordPlain = $null
$script:failures = @()

function Write-EvidenceJson([string]$Path, $Value) {
    $text = ($Value | ConvertTo-Json -Depth 10) + [Environment]::NewLine
    [IO.File]::WriteAllText($Path, $text, (New-Object Text.UTF8Encoding($false)))
}

function Read-JsonFile([string]$Path) {
    return (Get-Content -Raw -Encoding UTF8 -LiteralPath $Path | ConvertFrom-Json)
}

function Resolve-ArtifactsPath([string]$Requested) {
    if ([string]::IsNullOrWhiteSpace($Requested)) { throw 'Supply -Artifacts with a directory for evidence output.' }
    $path = [IO.Path]::GetFullPath($Requested)
    while ($path.Length -gt 3 -and ($path.EndsWith('\') -or $path.EndsWith('/'))) {
        $path = $path.Substring(0, $path.Length - 1)
    }
    if ($path.Length -le 3) { throw 'The artifacts directory must not be a drive root.' }
    if (Test-Path -LiteralPath $path -PathType Leaf) { throw 'The artifacts path points at a file.' }
    New-Item -ItemType Directory -Path $path -Force | Out-Null
    return $path
}

function Assert-OperationId([string]$Value) {
    $parsed = [guid]::Empty
    if ([string]::IsNullOrWhiteSpace($Value) -or
        -not [guid]::TryParseExact($Value, 'D', [ref]$parsed) -or
        $parsed -eq [guid]::Empty -or
        -not [string]::Equals($parsed.ToString('D'), $Value, [StringComparison]::Ordinal)) {
        throw 'The operation ID must be a non-empty lowercase UUID in D format.'
    }
    return $Value
}

function Test-DotnetInput([string]$Path, $Pin, [string]$PinnedDefault, [string]$CliHome) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw 'The selected dotnet executable does not exist.' }
    $full = (Resolve-Path -LiteralPath $Path).Path
    if (-not [string]::Equals($full, $PinnedDefault, [StringComparison]::OrdinalIgnoreCase)) {
        Write-Host ('dotnet: explicit toolchain ' + $full + ' (pinned digest check skipped)')
    }
    $sha256 = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToLowerInvariant()
    if ([string]::Equals($full, $PinnedDefault, [StringComparison]::OrdinalIgnoreCase) -and
        $sha256 -ne $Pin.executableSha256) {
        throw 'The pinned .NET executable digest does not match runtime/dotnet-host.json.'
    }
    New-Item -ItemType Directory -Path $CliHome -Force | Out-Null
    $previousHome = $env:DOTNET_CLI_HOME
    try {
        $env:DOTNET_CLI_HOME = $CliHome
        $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
        $env:DOTNET_NOLOGO = '1'
        $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
        $version = (& $full --version 2>&1 | Out-String).Trim()
        $code = $LASTEXITCODE
    } finally {
        if ($null -eq $previousHome) { Remove-Item Env:DOTNET_CLI_HOME -ErrorAction SilentlyContinue }
        else { $env:DOTNET_CLI_HOME = $previousHome }
    }
    if ($code -ne 0) { throw ('dotnet --version failed with exit code ' + $code + '.') }
    if ($version -ne $Pin.sdkVersion) {
        throw ('The selected .NET SDK version ' + $version + ' does not match runtime/dotnet-host.json (' + $Pin.sdkVersion + ').')
    }
    return [pscustomobject]@{ Path = $full; Sha256 = $sha256; Version = $version }
}

function Resolve-HostDll([string]$Requested, $Pin) {
    $source = 'command-line'
    $candidates = @(
        (Join-Path $repository 'src/AgentLauncher.Host/bin/Release/net10.0-windows/AgentLauncher.Host.dll'),
        (Join-Path $repository 'src/AgentLauncher.Host/bin/Debug/net10.0-windows/AgentLauncher.Host.dll')
    )
    if ([string]::IsNullOrWhiteSpace($Requested)) {
        $source = 'repository-release-build'
        $Requested = $null
        foreach ($candidate in $candidates) {
            if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                $Requested = $candidate
                if ($candidate -match '\\Debug\\') { $source = 'repository-debug-build' }
                break
            }
        }
        if (-not $Requested) {
            throw 'No built AgentLauncher.Host.dll was found. Build the Host or pass -HostDll.'
        }
    }
    if (-not (Test-Path -LiteralPath $Requested -PathType Leaf)) { throw 'The selected Host DLL does not exist.' }
    $full = (Resolve-Path -LiteralPath $Requested).Path
    if (-not $full.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) { throw '-HostDll must point at AgentLauncher.Host.dll.' }
    $directory = Split-Path $full -Parent
    $runtimeConfigPath = Join-Path $directory 'AgentLauncher.Host.runtimeconfig.json'
    $depsPath = Join-Path $directory 'AgentLauncher.Host.deps.json'
    foreach ($required in @($runtimeConfigPath, $depsPath)) {
        if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
            throw ('The Host DLL is missing its framework-dependent dependency file: ' + (Split-Path $required -Leaf))
        }
    }
    $runtimeOptions = (Read-JsonFile $runtimeConfigPath).runtimeOptions
    if ($runtimeOptions.framework.name -ne 'Microsoft.NETCore.App' -or
        $runtimeOptions.framework.version -ne $Pin.runtimeVersion -or
        $runtimeOptions.rollForward -ne 'Disable' -or
        $null -ne $runtimeOptions.frameworks) {
        throw 'The Host DLL is not the pinned framework-dependent build; pass the Release net10.0-windows output.'
    }
    return [pscustomobject]@{
        Path = $full
        Directory = $directory
        FileName = Split-Path $full -Leaf
        Source = $source
        Sha256 = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToLowerInvariant()
        RuntimeConfig = $runtimeConfigPath
        Deps = $depsPath
    }
}

function New-Inputs([string]$ArtifactsPath) {
    $pinPath = Join-Path $repository 'runtime/dotnet-host.json'
    if (-not (Test-Path -LiteralPath $pinPath -PathType Leaf)) { throw 'runtime/dotnet-host.json is missing.' }
    $pin = Read-JsonFile $pinPath
    $pinnedDefault = [IO.Path]::GetFullPath((Join-Path $repository ('artifacts/toolchains/dotnet-' + $pin.sdkVersion + '/dotnet.exe')))
    $dotnetPath = if ([string]::IsNullOrWhiteSpace($Dotnet)) { $pinnedDefault } else { $Dotnet }
    $token = [guid]::NewGuid().ToString('N').Substring(0, 8)
    $cliHome = Join-Path $ArtifactsPath ('.cross-sid-cli-' + $token)
    $dotnetInfo = $null
    try {
        $dotnetInfo = Test-DotnetInput -Path $dotnetPath -Pin $pin -PinnedDefault $pinnedDefault -CliHome $cliHome
    } finally {
        if (Test-Path -LiteralPath $cliHome) { Remove-Item -LiteralPath $cliHome -Recurse -Force -ErrorAction SilentlyContinue }
    }
    $hostInfo = Resolve-HostDll -Requested $HostDll -Pin $pin
    return [pscustomobject]@{
        Pin = $pin
        Token = $token
        OperationId = Assert-OperationId $OperationId
        ArtifactsPath = $ArtifactsPath
        Dotnet = $dotnetInfo
        Host = $hostInfo
        ScratchPath = Join-Path $ArtifactsPath ('cross-sid-' + $token)
        PatchedHostDll = $null
        PatchedHostDirectory = $null
    }
}

function New-TempEnvironment([string]$HomeDirectory) {
    $systemRoot = $env:SystemRoot
    $rootLength = [IO.Path]::GetPathRoot($HomeDirectory).Length
    return @{
        SystemRoot = $systemRoot
        WINDIR = $systemRoot
        SystemDrive = $env:SystemDrive
        ComSpec = Join-Path $systemRoot 'System32\cmd.exe'
        PATHEXT = '.COM;.EXE;.BAT;.CMD'
        PATH = (Join-Path $systemRoot 'System32') + ';' + $systemRoot
        TEMP = $HomeDirectory
        TMP = $HomeDirectory
        USERPROFILE = $HomeDirectory
        APPDATA = (Join-Path $HomeDirectory 'AppData\Roaming')
        LOCALAPPDATA = (Join-Path $HomeDirectory 'AppData\Local')
        HOMEDRIVE = [IO.Path]::GetPathRoot($HomeDirectory).TrimEnd('\')
        HOMEPATH = $HomeDirectory.Substring($rootLength - 1)
        USERNAME = $script:tempUserName
        DOTNET_CLI_HOME = $HomeDirectory
        DOTNET_CLI_TELEMETRY_OPTOUT = '1'
        DOTNET_NOLOGO = '1'
        DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
        MSBUILDDISABLENODEREUSE = '1'
    }
}

function ConvertTo-ArgumentString([string[]]$Arguments) {
    $parts = foreach ($argument in $Arguments) {
        $value = if ($null -eq $argument) { '' } else { [string]$argument }
        if ($value.Length -gt 0 -and $value -notmatch '[\s"]') {
            $value
            continue
        }
        $builder = New-Object Text.StringBuilder
        [void]$builder.Append('"')
        $slashes = 0
        foreach ($character in $value.ToCharArray()) {
            if ($character -eq [char]'\') {
                $slashes++
                continue
            }
            if ($character -eq [char]'"') {
                [void]$builder.Append(('\' * (2 * $slashes + 1)))
                [void]$builder.Append('"')
                $slashes = 0
                continue
            }
            if ($slashes -gt 0) {
                [void]$builder.Append(('\' * $slashes))
                $slashes = 0
            }
            [void]$builder.Append($character)
        }
        if ($slashes -gt 0) { [void]$builder.Append(('\' * (2 * $slashes))) }
        [void]$builder.Append('"')
        $builder.ToString()
    }
    return ($parts -join ' ')
}

function Protect-EvidenceText([string]$Text) {
    if ([string]::IsNullOrEmpty($Text)) { return '' }
    if (-not [string]::IsNullOrEmpty($script:passwordPlain)) {
        $Text = $Text.Replace($script:passwordPlain, '[redacted-password]')
    }
    $Text = $Text -replace '(?i)("provisionedReceipt"\s*:\s*)(\{(?:.|\n)*?\}|"[^"]*"|null)', '$1"[redacted-receipt]"'
    return $Text
}

function Invoke-AsTempUser([string]$FilePath, [string[]]$Arguments, [System.Collections.IDictionary]$Environment,
    [string]$WorkingDirectory, [int]$TimeoutSeconds = 120) {
    $result = @{
        exitCode = $null
        timedOut = $false
        startError = $null
        stdOut = ''
        stdErr = ''
        durationMs = 0
        commandLine = $FilePath + ' ' + (ConvertTo-ArgumentString -Arguments $Arguments)
    }
    $stopwatch = [Diagnostics.Stopwatch]::StartNew()
    $process = New-Object Diagnostics.Process
    try {
        $startInfo = New-Object Diagnostics.ProcessStartInfo
        $startInfo.FileName = $FilePath
        $startInfo.Arguments = ConvertTo-ArgumentString -Arguments $Arguments
        $startInfo.UseShellExecute = $false
        $startInfo.CreateNoWindow = $true
        $startInfo.RedirectStandardOutput = $true
        $startInfo.RedirectStandardError = $true
        $startInfo.WorkingDirectory = $WorkingDirectory
        $startInfo.UserName = $script:tempUserName
        $startInfo.Password = $script:tempPassword
        $startInfo.LoadUserProfile = $true
        $startInfo.EnvironmentVariables.Clear()
        foreach ($key in $Environment.Keys) {
            [void]$startInfo.EnvironmentVariables.Add([string]$key, [string]$Environment[$key])
        }
        $process.StartInfo = $startInfo
        [void]$process.Start()
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            $result.timedOut = $true
            try { $process.Kill() } catch { }
            [void]$process.WaitForExit(10000)
        }
        try { $result.stdOut = $stdoutTask.Result } catch { }
        try { $result.stdErr = $stderrTask.Result } catch { }
        if (-not $result.timedOut -and -not $process.HasExited) {
            $result.startError = 'The probe process did not exit.'
        } elseif ($process.HasExited) {
            $result.exitCode = $process.ExitCode
        }
    } catch {
        $result.startError = $_.Exception.Message
    } finally {
        $process.Dispose()
        $stopwatch.Stop()
        $result.durationMs = [int]$stopwatch.ElapsedMilliseconds
    }
    return [pscustomobject]$result
}

function New-TempLocalUser {
    $administratorsSid = 'S-1-5-32-544'
    $usersSid = 'S-1-5-32-545'
    for ($attempt = 0; $attempt -lt 5; $attempt++) {
        $name = 'ChipDeckXSid' + ([guid]::NewGuid().ToString('N').Substring(0, 6))
        if (-not (Get-LocalUser -Name $name -ErrorAction SilentlyContinue)) { break }
        $name = $null
    }
    if (-not $name) { throw 'Could not allocate an unused temporary user name.' }
    $script:tempUserName = $name
    $bytes = New-Object byte[] 32
    $random = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $random.GetBytes($bytes) } finally { $random.Dispose() }
    $plain = 'Aa1!' + [Convert]::ToBase64String($bytes)
    [Array]::Clear($bytes, 0, $bytes.Length)
    $script:tempPassword = ConvertTo-SecureString -String $plain -AsPlainText -Force
    $plain = $null
    New-LocalUser -Name $name -Password $script:tempPassword -AccountNeverExpires -PasswordNeverExpires `
        -Description 'ChipDeck cross-SID verification (temporary)' -ErrorAction Stop | Out-Null
    $user = Get-LocalUser -Name $name -ErrorAction Stop
    $script:tempUserSid = $user.SID.Value
    $usersGroup = Get-LocalGroup -SID (New-Object Security.Principal.SecurityIdentifier($usersSid))
    $members = @(Get-LocalGroupMember -Group $usersGroup.Name -ErrorAction Stop)
    if (@($members | Where-Object { $_.SID.Value -eq $script:tempUserSid }).Count -eq 0) {
        Add-LocalGroupMember -Group $usersGroup.Name -Member $name -ErrorAction Stop
    }
    $administratorsGroup = Get-LocalGroup -SID (New-Object Security.Principal.SecurityIdentifier($administratorsSid))
    $adminMembers = @(Get-LocalGroupMember -Group $administratorsGroup.Name -ErrorAction Stop)
    if (@($adminMembers | Where-Object { $_.SID.Value -eq $script:tempUserSid }).Count -ne 0) {
        throw 'The temporary user unexpectedly belongs to Administrators.'
    }
    return [pscustomobject]@{ Name = $name; Sid = $script:tempUserSid; Created = $true }
}

function Set-PrivacyAcl([string]$Path, [string]$UserSid, [string]$Rights) {
    $icacls = Join-Path $env:SystemRoot 'System32\icacls.exe'
    & $icacls $Path /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' ('*' + $UserSid + ':(OI)(CI)' + $Rights) |
        Out-Null
    if ($LASTEXITCODE -ne 0) { throw ('icacls failed for ' + $Path + ' with exit code ' + $LASTEXITCODE + '.') }
}

function Assert-PrivateAcl([string]$Path, [string]$UserSid, [bool]$AllowWrite) {
    $acl = Get-Acl -LiteralPath $Path
    $matches = @()
    foreach ($entry in $acl.Access) {
        $sid = $entry.IdentityReference.Value
        try { $sid = $entry.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value } catch { }
        if ($sid -eq $UserSid) { $matches += $entry }
    }
    if ($matches.Count -eq 0) { throw ('The temporary user has no ACL entry on ' + $Path + '.') }
    $writeBits = [int]([Security.AccessControl.FileSystemRights]::Write -bor
        [Security.AccessControl.FileSystemRights]::Modify -bor
        [Security.AccessControl.FileSystemRights]::Delete -bor
        [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
        [Security.AccessControl.FileSystemRights]::ChangePermissions -bor
        [Security.AccessControl.FileSystemRights]::TakeOwnership)
    foreach ($entry in $matches) {
        $rights = [int]$entry.FileSystemRights
        if (-not $AllowWrite -and (($rights -band $writeBits) -ne 0)) {
            throw ('The temporary user has write rights on the private host copy: ' + $entry.FileSystemRights + '.')
        }
        if ($AllowWrite -and (($rights -band [int][Security.AccessControl.FileSystemRights]::ReadAndExecute) -eq 0) -and
            (($rights -band [int][Security.AccessControl.FileSystemRights]::Modify) -eq 0) -and
            (($rights -band [int][Security.AccessControl.FileSystemRights]::FullControl) -eq 0)) {
            throw ('The temporary user lacks usable access to its home directory: ' + $entry.FileSystemRights + '.')
        }
    }
}

function New-HostScratch([string]$ScratchPath, [string]$HostDirectory, [string]$HostFileName, [string]$UserSid) {
    $hostCopy = Join-Path $ScratchPath 'host'
    $homeCopy = Join-Path $ScratchPath 'home'
    New-Item -ItemType Directory -Path $hostCopy -Force | Out-Null
    New-Item -ItemType Directory -Path $homeCopy -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $homeCopy 'AppData\Roaming') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $homeCopy 'AppData\Local') -Force | Out-Null
    Get-ChildItem -LiteralPath $HostDirectory -Force | Copy-Item -Destination $hostCopy -Recurse -Force
    Set-PrivacyAcl -Path $ScratchPath -UserSid $UserSid -Rights 'RX'
    Set-PrivacyAcl -Path $homeCopy -UserSid $UserSid -Rights 'M'
    Assert-PrivateAcl -Path $ScratchPath -UserSid $UserSid -AllowWrite $false
    Assert-PrivateAcl -Path (Join-Path $hostCopy $HostFileName) -UserSid $UserSid -AllowWrite $false
    Assert-PrivateAcl -Path $homeCopy -UserSid $UserSid -AllowWrite $true
    return [pscustomobject]@{ Host = $hostCopy; Home = $homeCopy }
}

function Get-ReceiptExposed([string]$StdOut) {
    if ([string]::IsNullOrWhiteSpace($StdOut)) { return $false }
    try {
        $parsed = $StdOut | ConvertFrom-Json -ErrorAction Stop
        if ($parsed.PSObject.Properties.Name -contains 'provisionedReceipt' -and $null -ne $parsed.provisionedReceipt) {
            return $true
        }
        return $false
    } catch {
        return ($StdOut -match '(?i)"provisionedReceipt"\s*:\s*\{')
    }
}

function New-ProbeRecord([string]$Name, [string]$CommandLine, $Run, [bool]$Passed, [string]$Classification,
    [string]$Expectation, [string]$Failure, [bool]$ReceiptExposed) {
    $stdout = Protect-EvidenceText $Run.stdOut
    $stderr = Protect-EvidenceText $Run.stdErr
    if ($ReceiptExposed) { $stdout = '[withheld: provisionedReceipt present]' }
    $record = [ordered]@{
        name = $Name
        commandLine = $CommandLine
        exitCode = $Run.exitCode
        timedOut = $Run.timedOut
        startError = $Run.startError
        durationMs = $Run.durationMs
        classification = $Classification
        expectation = $Expectation
        passed = $Passed
        receiptExposed = $ReceiptExposed
        stdoutSha256 = if ($stdout) { (Get-Sha256Text $stdout) } else { $null }
        stderrSha256 = if ($stderr) { (Get-Sha256Text $stderr) } else { $null }
        stdout = $stdout
        stderr = $stderr
    }
    if ($Failure) { $record.failure = $Failure }
    return $record
}

function Get-Sha256Text([string]$Text) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes($Text)
        return ([BitConverter]::ToString($sha.ComputeHash($bytes)) -replace '-', '').ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }
}

$artifactsPath = Resolve-ArtifactsPath $Artifacts
$inputs = New-Inputs $artifactsPath
$plannedUserName = 'ChipDeckXSid' + ([guid]::NewGuid().ToString('N').Substring(0, 6))

if ($DryRun) {
    $plan = [ordered]@{
        schemaVersion = 1
        component = 'chipdeck-cross-sid'
        mode = 'dry-run'
        executed = $false
        generatedAtUtc = [DateTime]::UtcNow.ToString('o')
        operationId = $inputs.OperationId
        elevationRequiredForLive = $true
        noUserCreated = $true
        noServiceMutation = $true
        noStoreMutation = $true
        inputs = [ordered]@{
            dotnet = [ordered]@{ path = $inputs.Dotnet.Path; version = $inputs.Dotnet.Version; sha256 = $inputs.Dotnet.Sha256 }
            hostDll = [ordered]@{ path = $inputs.Host.Path; source = $inputs.Host.Source; sha256 = $inputs.Host.Sha256 }
            hostDirectory = $inputs.Host.Directory
            authorityFile = $authorityPath
            serviceName = $serviceName
        }
        plannedTempUser = [ordered]@{
            name = $plannedUserName
            type = 'local standard user'
            groups = @('Users')
            password = 'random 48-character password generated in memory (never logged)'
            scratchDirectory = $inputs.ScratchPath
        }
        plannedProbes = @(
            [ordered]@{
                name = 'service-query'
                executable = (Join-Path $env:SystemRoot 'System32\sc.exe')
                arguments = @('query', $serviceName)
                expectation = 'non-zero exit with access-denied evidence'
            },
            [ordered]@{
                name = 'authority-file-read'
                executable = (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe')
                arguments = @('-NoProfile', '-NonInteractive', '-Command', ("[IO.File]::ReadAllText('" + $authorityPath + "') | Out-Null"))
                expectation = 'non-zero exit with access-denied evidence'
            },
            [ordered]@{
                name = 'authority-status'
                executable = $inputs.Dotnet.Path
                arguments = @((Join-Path $inputs.ScratchPath ('host\' + $inputs.Host.FileName)), 'authority', 'status', '--operation-id', $inputs.OperationId)
                expectation = 'non-zero exit and no provisionedReceipt'
            }
        )
        plannedCleanup = @(
            'terminate processes owned by the temporary user',
            'remove the temporary user profile',
            'delete the temporary local user',
            'delete the scratch host copy and home directory'
        )
        result = 'planned'
    }
    $dryRunPath = Join-Path $artifactsPath 'dry-run.json'
    Write-EvidenceJson -Path $dryRunPath -Value $plan
    Write-Output 'CROSS-SID VERIFICATION PLAN (dry run, no changes)'
    Write-Output ('artifact report: ' + $dryRunPath)
    Write-Output ('operationId: ' + $inputs.OperationId)
    Write-Output ('dotnet: ' + $inputs.Dotnet.Path + ' (' + $inputs.Dotnet.Version + ')')
    Write-Output ('hostDll: ' + $inputs.Host.Path)
    Write-Output ('authority record: ' + $authorityPath)
    Write-Output ('planned temp user: ' + $plannedUserName + ' (standard local user, random password withheld)')
    Write-Output ('planned scratch: ' + $inputs.ScratchPath)
    foreach ($probe in $plan.plannedProbes) {
        Write-Output ('probe ' + $probe.name + ': ' + $probe.executable + ' ' + (ConvertTo-ArgumentString -Arguments $probe.arguments))
        Write-Output ('  expect: ' + $probe.expectation)
    }
    Write-Output 'cleanup (guaranteed via finally in live mode):'
    foreach ($step in $plan.plannedCleanup) { Write-Output ('  - ' + $step) }
    Write-Output 'Live mode requires an elevated shell and was not executed.'
    exit 0
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Live mode requires elevation. Re-run from an elevated PowerShell or pass -DryRun.'
}

$reportPath = Join-Path $artifactsPath 'cross-sid-report.json'
$script:report = [ordered]@{
    schemaVersion = 1
    component = 'chipdeck-cross-sid'
    mode = 'live'
    executed = $true
    generatedAtUtc = [DateTime]::UtcNow.ToString('o')
    operationId = $inputs.OperationId
    elevated = $true
    authorityPath = $authorityPath
    inputs = [ordered]@{
        dotnet = [ordered]@{ path = $inputs.Dotnet.Path; version = $inputs.Dotnet.Version; sha256 = $inputs.Dotnet.Sha256 }
        hostDll = [ordered]@{ path = $inputs.Host.Path; source = $inputs.Host.Source; sha256 = $inputs.Host.Sha256 }
        copiedTo = $null
    }
    tempUser = [ordered]@{ name = $null; sid = $null; created = $false; standardUser = $false; passwordRecorded = $false }
    probes = @()
    cleanup = $null
    result = 'running'
    fatalError = $null
    failures = @()
}
$fatal = $null
$activeUser = $null
$scratch = $null
try {
    $activeUser = New-TempLocalUser
    $script:report.tempUser.name = $activeUser.Name
    $script:report.tempUser.sid = $activeUser.Sid
    $script:report.tempUser.created = $true
    $script:report.tempUser.standardUser = $true
    Write-Host ('temporary standard user: ' + $activeUser.Name)

    $scratch = New-HostScratch -ScratchPath $inputs.ScratchPath -HostDirectory $inputs.Host.Directory `
        -HostFileName $inputs.Host.FileName -UserSid $activeUser.Sid
    $script:report.inputs.copiedTo = $scratch.Host
    $environment = New-TempEnvironment -HomeDirectory $scratch.Home
    $system32 = Join-Path $env:SystemRoot 'System32'
    $probes = @()
    $statusProbe = $null

    $run = Invoke-AsTempUser -FilePath (Join-Path $system32 'sc.exe') -Arguments @('query', $serviceName) `
        -Environment $environment -WorkingDirectory $scratch.Home
    $denied = ($run.stdOut + "`n" + $run.stdErr) -match $denialPattern
    $classification = if ($run.startError) { 'start-error' } elseif ($run.timedOut) { 'timeout' } elseif ($denied) { 'denied' } elseif ($run.exitCode -ne 0) { 'non-zero-other' } else { 'unexpected-success' }
    $passed = ($classification -eq 'denied')
    $failure = if ($passed) { '' } else { 'sc query did not fail with access-denied evidence: ' + $classification }
    if ($failure) { $script:failures += 'service-query: ' + $failure }
    $probes += New-ProbeRecord -Name 'service-query' -CommandLine $run.commandLine -Run $run -Passed $passed `
        -Classification $classification -Expectation 'non-zero exit with access-denied evidence' -Failure $failure -ReceiptExposed $false

    $readCommand = "[IO.File]::ReadAllText('" + $authorityPath + "') | Out-Null"
    $run = Invoke-AsTempUser -FilePath (Join-Path $system32 'WindowsPowerShell\v1.0\powershell.exe') `
        -Arguments @('-NoProfile', '-NonInteractive', '-Command', $readCommand) -Environment $environment -WorkingDirectory $scratch.Home
    $denied = ($run.stdOut + "`n" + $run.stdErr) -match $denialPattern
    $classification = if ($run.startError) { 'start-error' } elseif ($run.timedOut) { 'timeout' } elseif ($denied) { 'denied' } elseif ($run.exitCode -ne 0) { 'non-zero-other' } else { 'unexpected-success' }
    $passed = ($classification -eq 'denied')
    $failure = if ($passed) { '' } else { 'reading the authority record did not fail with access-denied evidence: ' + $classification }
    if ($failure) { $script:failures += 'authority-file-read: ' + $failure }
    $probes += New-ProbeRecord -Name 'authority-file-read' -CommandLine $run.commandLine -Run $run -Passed $passed `
        -Classification $classification -Expectation 'non-zero exit with access-denied evidence' -Failure $failure -ReceiptExposed $false

    $hostCopyDll = Join-Path $scratch.Host $inputs.Host.FileName
    $run = Invoke-AsTempUser -FilePath $inputs.Dotnet.Path `
        -Arguments @($hostCopyDll, 'authority', 'status', '--operation-id', $inputs.OperationId) `
        -Environment $environment -WorkingDirectory $scratch.Host
    $receiptExposed = Get-ReceiptExposed -StdOut $run.stdOut
    $classification = if ($run.startError) { 'start-error' } elseif ($run.timedOut) { 'timeout' } elseif ($receiptExposed) { 'receipt-exposed' } elseif ($run.exitCode -eq 0) { 'unexpected-success' } else { 'denied' }
    $passed = (-not $receiptExposed) -and ($run.exitCode -ne 0) -and (-not $run.timedOut) -and (-not $run.startError)
    $failure = if ($passed) { '' } else { 'authority status did not deny cleanly: ' + $classification }
    if ($failure) { $script:failures += 'authority-status: ' + $failure }
    $statusProbe = New-ProbeRecord -Name 'authority-status' -CommandLine $run.commandLine -Run $run -Passed $passed `
        -Classification $classification -Expectation 'non-zero exit and no provisionedReceipt' -Failure $failure -ReceiptExposed $receiptExposed
    $probes += $statusProbe
    $script:report.probes = $probes
} catch {
    $fatal = $_.Exception.Message
} finally {
    $cleanup = [ordered]@{
        userDeleted = $false
        profileRemoved = $false
        scratchRemoved = $false
        errors = @()
    }
    if ($script:tempUserName) {
        $taskkill = Join-Path $env:SystemRoot 'System32\taskkill.exe'
        try { & $taskkill /FI ('USERNAME eq ' + $env:COMPUTERNAME + '\' + $script:tempUserName) /F /T *> $null } catch { }
        if ($script:tempUserSid) {
            try {
                $profiles = @(Get-CimInstance -ClassName Win32_UserProfile -ErrorAction Stop |
                    Where-Object { $_.SID -eq $script:tempUserSid })
                foreach ($profileEntry in $profiles) {
                    Remove-CimInstance -InputObject $profileEntry -ErrorAction Stop
                }
                $cleanup.profileRemoved = $true
            } catch {
                $cleanup.errors += ('profile: ' + $_.Exception.Message)
            }
        }
        if (Get-LocalUser -Name $script:tempUserName -ErrorAction SilentlyContinue) {
            try {
                Remove-LocalUser -Name $script:tempUserName -ErrorAction Stop
                $cleanup.userDeleted = $true
            } catch {
                $cleanup.errors += ('user: ' + $_.Exception.Message)
            }
        } else {
            $cleanup.userDeleted = $true
        }
    } else {
        $cleanup.userDeleted = $true
    }
    if (Test-Path -LiteralPath $inputs.ScratchPath) {
        try {
            Remove-Item -LiteralPath $inputs.ScratchPath -Recurse -Force -ErrorAction Stop
            $cleanup.scratchRemoved = $true
        } catch {
            $cleanup.errors += ('scratch: ' + $_.Exception.Message)
        }
    } else {
        $cleanup.scratchRemoved = $true
    }
    $script:report.cleanup = $cleanup
    $script:report.fatalError = $fatal
    $script:report.failures = $script:failures
    if ($fatal) {
        $script:report.result = 'error'
    } elseif ($script:failures.Count -eq 0 -and $cleanup.errors.Count -eq 0) {
        $script:report.result = 'denied'
    } else {
        $script:report.result = 'failed'
        if ($cleanup.errors.Count -gt 0) {
            $script:failures += ('cleanup: ' + ($cleanup.errors -join '; '))
            $script:report.failures = $script:failures
        }
    }
    $script:report.generatedAtUtc = [DateTime]::UtcNow.ToString('o')
    Write-EvidenceJson -Path $reportPath -Value $script:report
    Write-Host ('evidence: ' + $reportPath)
}

if ($fatal) {
    [Console]::Error.WriteLine('Cross-SID verification failed before completing probes: ' + $fatal)
    exit 1
}
if ($script:report.result -ne 'denied') {
    [Console]::Error.WriteLine('Cross-SID verification result: ' + $script:report.result + '. See ' + $reportPath)
    exit 1
}
Write-Host 'Cross-SID verification: temporary SID was denied the coordinator in all probes.'
exit 0
