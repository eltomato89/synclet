# Build tasks for the Windows client (run on Windows, from anywhere):
#   pwsh build.ps1 -Task test [-TestArgs ...]   dotnet test of the whole solution
# All dotnet calls run without MSBuild node reuse and with -p:UseSharedCompilation=false and are retried once on MSB4166
# (MSBuild child node crash); SYNCLET_FAKE_MSB4166=1 simulates that crash on the first attempt.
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
    # Extra dotnet test arguments (-Task test and integration); -TestArgs64 is the same as base64 of the
    # newline-joined UTF-8 list (used by windows-remote.sh, so no quoting survives two shells).
    [string[]]$TestArgs = @(),
    [string]$TestArgs64 = ''
)
$ErrorActionPreference = 'Stop'
$desktop = Resolve-Path (Join-Path $PSScriptRoot '..\..')
Set-Location $desktop

# MSBuild child nodes occasionally die with MSB4166 on the build server. No node reuse and no shared compiler
# server keep stray processes out of the picture; if it still happens, the whole command runs exactly once more
# and the exit code of the second run counts. SYNCLET_FAKE_MSB4166=1 simulates the crash on the first attempt
# (no dotnet run, fake MSB4166 line, exit 1) to test the retry path.
# `dotnet test` (Microsoft.Testing.Platform) passes an unknown -nodeReuse:false on to the test app (exit 5, handshake
# failure), so node reuse is switched off through the environment for every command, and the switch itself is
# only added for build and publish.
$env:MSBUILDDISABLENODEREUSE = '1'
function Get-MsbuildFlags([string[]]$DotnetArgs) {
    if ($DotnetArgs[0] -eq 'test') { return @('-p:UseSharedCompilation=false') }
    return @('-nodeReuse:false', '-p:UseSharedCompilation=false')
}
function Test-NodeCrash([string]$Text) { return $Text -match '(?m)error MSB4166:' }
function Invoke-Dotnet([string[]]$DotnetArgs) {
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        if ($attempt -eq 1 -and $env:SYNCLET_FAKE_MSB4166 -eq '1') {
            $lines = @('MSBUILD : error MSB4166: Child node "2" exited prematurely. (simulated by SYNCLET_FAKE_MSB4166)')
            $lines | ForEach-Object { Write-Host $_ }
            $code = 1
        }
        else {
            $lines = New-Object System.Collections.Generic.List[string]
            # Flags go right after the verb, so a `--` separator in the user's arguments stays intact.
            $full = @($DotnetArgs[0]) + @(Get-MsbuildFlags $DotnetArgs) + @($DotnetArgs | Select-Object -Skip 1)
            & dotnet @full 2>&1 | ForEach-Object { $l = "$_"; Write-Host $l; $lines.Add($l) }
            $code = $LASTEXITCODE
        }
        if ($code -eq 0 -or $attempt -eq 2 -or -not (Test-NodeCrash ($lines -join "`n"))) { return $code }
        Write-Host "build.ps1: MSBuild node crash (MSB4166) in 'dotnet $($DotnetArgs -join ' ')', retrying once"
    }
}

if ($Task -eq 'integration') {
    $project = 'tests/Synclet.Sync.Windows.Tests'
    if ($TestArgs64) { $TestArgs = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($TestArgs64)) -split "`n" }
    $code = Invoke-Dotnet @('build', $project)
    if ($code -ne 0) { exit $code }

    $run = "synclet-integration-$([guid]::NewGuid().ToString('N').Substring(0, 12))"
    $work = Join-Path $env:TEMP $run
    New-Item -ItemType Directory -Force $work | Out-Null
    $log = Join-Path $work 'output.log'
    $done = Join-Path $work 'exitcode'
    $runner = Join-Path $work 'run.ps1'
    # PowerShell also takes typographic quotes for single quotes; EscapeSingleQuotedStringContent doubles all of them.
    function Quote([string]$Text) { "'" + [Management.Automation.Language.CodeGeneration]::EscapeSingleQuotedStringContent($Text) + "'" }
    $quoted = ($TestArgs | ForEach-Object { Quote $_ }) -join ' '
    # The runner writes the exit code last, so its presence means "finished".
    @"
Set-Location -LiteralPath $(Quote $desktop)
& dotnet test --project $project --no-build $quoted *> $(Quote $log)
# No exit code at all (dotnet did not run) counts as failure.
Set-Content -LiteralPath $(Quote $done) -Value `$(if (`$null -eq `$LASTEXITCODE) { 1 } else { `$LASTEXITCODE })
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
    if ($TestArgs64) { $TestArgs = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($TestArgs64)) -split "`n" }
    $code = Invoke-Dotnet (@('test') + $TestArgs)
    if ($code -ne 0) { exit $code }
}
if ($Task -in 'publish', 'setup') {
    # Publish next to the target and swap it in only when it succeeded: a failed publish keeps the previous output.
    $out = Join-Path $desktop 'out\windows'
    $staging = "$out.new"
    if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
    $code = Invoke-Dotnet @('publish', 'src/Synclet.Windows.App', '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-o', $staging)
    if ($code -ne 0) { exit $code }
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
