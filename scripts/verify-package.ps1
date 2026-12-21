param(
    [string]$Version = "0.5.1"
)
$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$PkgName = "Kitecue-$Version-win-x64"
$ZipPath = Join-Path $RepoRoot "artifacts\$PkgName.zip"
if (-not (Test-Path $ZipPath)) { throw "Missing package ZIP: $ZipPath" }

# Extract to a path containing BOTH spaces AND Unicode!
$TestExtractDir = Join-Path $RepoRoot (".work\pkg test ü " + [guid]::NewGuid())
New-Item -ItemType Directory -Force -Path $TestExtractDir | Out-Null

Write-Host "Extracting $ZipPath -> $TestExtractDir ..."
Expand-Archive -Path $ZipPath -DestinationPath $TestExtractDir -Force

$Exe = Join-Path $TestExtractDir "Kitecue.exe"
if (-not (Test-Path $Exe)) { throw "Kitecue.exe missing after extraction!" }

# Run completely WITHOUT DOTNET_ROOT to prove true self-contained packaging!
$savedDotnetRoot = $env:DOTNET_ROOT
Remove-Item Env:DOTNET_ROOT -ErrorAction SilentlyContinue
$OutEv = Join-Path $TestExtractDir "verification"
New-Item -ItemType Directory -Force -Path $OutEv | Out-Null

try {
    Write-Host "Launching extracted self-contained Kitecue.exe --selftest slice ..."
    $p = Start-Process -FilePath $Exe -ArgumentList "--selftest","slice", "--out", ('"' + $OutEv + '"') -WindowStyle Hidden -PassThru
    $done = $p.WaitForExit(120000)
    if (-not $done) {
        $p.Kill()
        throw "Packaged self-test timed out!"
    }
    Write-Host "Packaged Kitecue.exe exited with code $($p.ExitCode)"
    if ($p.ExitCode -ne 0) { throw "Packaged self-test failed (exit $($p.ExitCode))" }
}
finally {
    if ($savedDotnetRoot) { $env:DOTNET_ROOT = $savedDotnetRoot }
}

$evJson = Join-Path $OutEv "slice-evidence.json"
if (-not (Test-Path $evJson)) { throw "Missing packaged slice-evidence.json!" }
$ev = Get-Content $evJson | ConvertFrom-Json
if (-not $ev.pass) { throw "Packaged slice-evidence.json reported pass=false!" }

Write-Host "PASSED: Self-contained portable package verified from Unicode+spaces path without DOTNET_ROOT!"
