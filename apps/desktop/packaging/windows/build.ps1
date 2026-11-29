# Build tasks for the Windows client (run on Windows, from anywhere):
#   pwsh build.ps1 -Task test      dotnet test of the whole solution
#   pwsh build.ps1 -Task publish   tests (unless -SkipTests), then self-contained win-x64 publish to out\windows
param(
    [ValidateSet('test', 'publish')][string]$Task = 'test',
    [switch]$SkipTests
)
$ErrorActionPreference = 'Stop'
$desktop = Resolve-Path (Join-Path $PSScriptRoot '..\..')
Set-Location $desktop

if ($Task -eq 'test' -or ($Task -eq 'publish' -and -not $SkipTests)) {
    dotnet test
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
if ($Task -eq 'publish') {
    $out = Join-Path $desktop 'out\windows'
    if (Test-Path $out) { Remove-Item -Recurse -Force $out }
    dotnet publish src/Synclet.Windows.App -c Release -r win-x64 --self-contained true -o $out
    exit $LASTEXITCODE
}
