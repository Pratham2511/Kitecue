param(
    [string]$Configuration = "Release",
    [switch]$UpdateLockFiles
)
$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$DotnetDir = Join-Path $RepoRoot ".build\dotnet"
$DotnetExe = Join-Path $DotnetDir "dotnet.exe"
if (-not (Test-Path $DotnetExe)) {
    & (Join-Path $PSScriptRoot "bootstrap.ps1")
}

$env:DOTNET_ROOT = $DotnetDir
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
$env:NUGET_PACKAGES = Join-Path $RepoRoot ".build\nuget"
$env:DOTNET_CLI_HOME = Join-Path $RepoRoot ".build\home"
$env:DOTNET_MULTILEVEL_LOOKUP = "0"

# Compute deterministic source hash as build ID (no git dependency)
$sha = [System.Security.Cryptography.SHA256]::Create()
$srcFiles = Get-ChildItem -Path (Join-Path $RepoRoot "src"), (Join-Path $RepoRoot "fixtures") -Recurse -File -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    Sort-Object FullName
$ms = New-Object System.IO.MemoryStream
$utf8 = [System.Text.Encoding]::UTF8
foreach ($f in $srcFiles) {
    $rel = $f.FullName.Substring($RepoRoot.Length + 1).Replace('\', '/')
    $nameBytes = $utf8.GetBytes($rel + "`n")
    $ms.Write($nameBytes, 0, $nameBytes.Length)
    $bytes = [System.IO.File]::ReadAllBytes($f.FullName)
    $ms.Write($bytes, 0, $bytes.Length)
}
$ms.Position = 0
$hashBytes = $sha.ComputeHash($ms)
$buildId = ([BitConverter]::ToString($hashBytes) -replace '-', '').ToLowerInvariant().Substring(0, 12)
$ms.Dispose()
$sha.Dispose()

Write-Host "Building Kitecue ($Configuration) buildId=$buildId ..."
$sln = Join-Path $RepoRoot "Kitecue.sln"

$lockFilesExist = (Get-ChildItem -Path (Join-Path $RepoRoot "src") -Filter "packages.lock.json" -Recurse -ErrorAction SilentlyContinue).Count -gt 0
$restoreArgs = @("restore", $sln)
if ($lockFilesExist -and -not $UpdateLockFiles) {
    $restoreArgs += "--locked-mode"
}

& $DotnetExe @restoreArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed ($LASTEXITCODE)" }

& $DotnetExe build $sln -c $Configuration --no-restore "-p:KitecueBuildId=$buildId"
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed ($LASTEXITCODE)" }

Write-Host "Build succeeded (buildId=$buildId)."
