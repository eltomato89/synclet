# Build tasks for the Windows client (run on Windows, from anywhere):
#   pwsh build.ps1 -Task test          dotnet test of the whole solution
#   pwsh build.ps1 -Task publish       tests (unless -SkipTests), then self-contained win-x64 publish to out\windows
#   pwsh build.ps1 -Task setup         publish, then Inno Setup 6 builds out\setup\Synclet-Setup-<version>.exe
#                                      (the version comes from Directory.Build.props; ISCC is looked up in the usual places)
#   pwsh build.ps1 -Task integration [-TestArgs '--filter-class','*SmokeTests']
#                                      builds here, then runs Synclet.Sync.Windows.Tests in the user's interactive
#                                      session through a one-off scheduled task (schtasks /it) and prints its output
# The Cloud Files tests themselves also run from an SSH logon (session 0); -Task integration is for checks
# that need the user's desktop session (Explorer). The user must be logged on at the machine (a disconnected
# session is enough).
param(
    [ValidateSet('test', 'publish', 'setup', 'integration')][string]$Task = 'test',
    [switch]$SkipTests,
    # Extra dotnet test arguments for -Task integration; -TestArgs64 is the same as base64 of the
    # newline-joined UTF-8 list (used by windows-remote.sh, so no quoting survives two shells).
    [string[]]$TestArgs = @(),
    [string]$TestArgs64 = ''
)
$ErrorActionPreference = 'Stop'
$desktop = Resolve-Path (Join-Path $PSScriptRoot '..\..')
Set-Location $desktop

if ($Task -eq 'integration') {
    $project = 'tests/Synclet.Sync.Windows.Tests'
    if ($TestArgs64) { $TestArgs = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($TestArgs64)) -split "`n" }
    dotnet build $project
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $run = "synclet-integration-$([guid]::NewGuid().ToString('N').Substring(0, 12))"
    $work = Join-Path $env:TEMP $run
    New-Item -ItemType Directory -Force $work | Out-Null
    $log = Join-Path $work 'output.log'
    $done = Join-Path $work 'exitcode'
    $runner = Join-Path $work 'run.ps1'
    $quoted = ($TestArgs | ForEach-Object { "'" + ($_ -replace "'", "''") + "'" }) -join ' '
    # The runner writes the exit code last, so its presence means "finished".
    @"
Set-Location '$desktop'
& dotnet test --project $project --no-build $quoted *> '$log'
# No exit code at all (dotnet did not run) counts as failure.
Set-Content -Path '$done' -Value `$(if (`$null -eq `$LASTEXITCODE) { 1 } else { `$LASTEXITCODE })
"@ | Set-Content -Path $runner -Encoding utf8

    $pwsh = (Get-Process -Id $PID).Path
    $action = "`"$pwsh`" -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$runner`""
    $exit = 1
    try {
        # /it: only in the user's interactive session. /sc once at a past time: never fires by itself, /run starts it.
        schtasks.exe /create /tn $run /tr $action /sc once /st 00:00 /it /ru $env:USERNAME /f 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "schtasks /create failed ($LASTEXITCODE)" }
        schtasks.exe /run /tn $run | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "schtasks /run failed ($LASTEXITCODE)" }
        $started = Get-Date
        while (-not (Test-Path $done)) {
            $elapsed = (Get-Date) - $started
            $scheduled = Get-ScheduledTask -TaskName $run -ErrorAction SilentlyContinue
            if ($elapsed.TotalSeconds -gt 30 -and -not (Test-Path $log) -and $scheduled.State -ne 'Running') {
                $result = (Get-ScheduledTaskInfo -TaskName $run -ErrorAction SilentlyContinue).LastTaskResult
                throw "the scheduled task did not start (state $($scheduled.State), last result $result): $env:USERNAME must be logged on interactively"
            }
            if ($elapsed.TotalMinutes -gt 20) { throw 'the integration tests did not finish within 20 minutes' }
            Start-Sleep -Seconds 2
        }
        Get-Content $log
        $code = Get-Content $done | Select-Object -First 1
        $exit = if ($code -match '^-?\d+$') { [int]$code } else { 1 }
    }
    finally {
        schtasks.exe /delete /tn $run /f 2>&1 | Out-Null
        Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
    }
    exit $exit
}

if ($Task -eq 'test' -or ($Task -in 'publish', 'setup' -and -not $SkipTests)) {
    dotnet test
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
if ($Task -in 'publish', 'setup') {
    # Publish next to the target and swap it in only when it succeeded: a failed publish keeps the previous output.
    $out = Join-Path $desktop 'out\windows'
    $staging = "$out.new"
    if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
    dotnet publish src/Synclet.Windows.App -c Release -r win-x64 --self-contained true -o $staging
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    if (-not (Test-Path (Join-Path $staging 'Synclet.exe'))) { throw "the publish produced no Synclet.exe in $staging" }
    if (Test-Path $out) { Remove-Item -Recurse -Force $out }
    Move-Item $staging $out
}
if ($Task -eq 'setup') {
    $version = ([xml](Get-Content (Join-Path $desktop 'Directory.Build.props'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    if (-not $version) { throw 'no <Version> in Directory.Build.props' }
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'))
    $iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) { $iscc = (Get-Command iscc -ErrorAction SilentlyContinue).Source }
    if (-not $iscc) { throw 'Inno Setup 6 not found (winget install JRSoftware.InnoSetup, or choco install innosetup)' }
    $setupOut = Join-Path $desktop 'out\setup'
    if (Test-Path $setupOut) { Remove-Item -Recurse -Force $setupOut }
    & $iscc "/DAppVersion=$version" "/DPublishDir=$out" "/DOutputDir=$setupOut" (Join-Path $PSScriptRoot 'Synclet.iss')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $exe = Join-Path $setupOut "Synclet-Setup-$version.exe"
    if (-not (Test-Path $exe)) { throw "Inno Setup produced no $exe" }
    Write-Host "setup: $exe"
}
