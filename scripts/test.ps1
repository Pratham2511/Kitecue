param(
    [string]$Configuration = "Release",
    [switch]$IncludeWindowsUI,
    [switch]$IncludeLive,
    [switch]$NoBuild
)
$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$DotnetDir = Join-Path $RepoRoot ".build\dotnet"
$DotnetExe = Join-Path $DotnetDir "dotnet.exe"

$env:DOTNET_ROOT = $DotnetDir
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
$env:NUGET_PACKAGES = Join-Path $RepoRoot ".build\nuget"
$env:DOTNET_CLI_HOME = Join-Path $RepoRoot ".build\home"
$env:DOTNET_MULTILEVEL_LOOKUP = "0"

if (-not $NoBuild) {
    & (Join-Path $PSScriptRoot "build.ps1") -Configuration $Configuration
}

$projects = @(
    "tests\Kitecue.Tests.Unit\Kitecue.Tests.Unit.csproj",
    "tests\Kitecue.Tests.Replay\Kitecue.Tests.Replay.csproj",
    "tests\Kitecue.Tests.Contracts\Kitecue.Tests.Contracts.csproj",
    "tests\Kitecue.Tests.Media\Kitecue.Tests.Media.csproj",
    "tests\Kitecue.Tests.Windows\Kitecue.Tests.Windows.csproj"
)
if ($IncludeLive) {
    $projects += "tests\Kitecue.Tests.Live\Kitecue.Tests.Live.csproj"
}

$failed = 0
foreach ($proj in $projects) {
    $fullProj = Join-Path $RepoRoot $proj
    Write-Host "=== Running tests: $proj ==="
    & $DotnetExe test --project $fullProj -c $Configuration --no-build
    if ($LASTEXITCODE -ne 0) {
        $failed++
        Write-Error "Test project failed: $proj (exit $LASTEXITCODE)"
    }
}

if ($failed -gt 0) {
    throw "$failed test project(s) failed."
}
Write-Host "All $($projects.Count) test projects passed."
