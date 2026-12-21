param(
    [string]$SdkVersion = "10.0.405"
)
$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$BuildDir = Join-Path $RepoRoot ".build"
$DotnetDir = Join-Path $BuildDir "dotnet"
$DotnetExe = Join-Path $DotnetDir "dotnet.exe"
$NugetDir = Join-Path $BuildDir "nuget"
$HomeDir = Join-Path $BuildDir "home"

New-Item -ItemType Directory -Force -Path $BuildDir, $DotnetDir, $NugetDir, $HomeDir | Out-Null

$env:DOTNET_ROOT = $DotnetDir
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
$env:NUGET_PACKAGES = $NugetDir
$env:DOTNET_CLI_HOME = $HomeDir
$env:DOTNET_MULTILEVEL_LOOKUP = "0"

$needInstall = $true
if (Test-Path $DotnetExe) {
    $sdks = & $DotnetExe --list-sdks 2>$null
    if ($sdks -match [regex]::Escape($SdkVersion)) {
        Write-Host "Pinned .NET SDK $SdkVersion already installed in $DotnetDir"
        $needInstall = $false
    }
}

if ($needInstall) {
    $installScript = Join-Path $BuildDir "dotnet-install.ps1"
    Write-Host "Downloading official dotnet-install.ps1..."
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri "https://dot.net/v1/dotnet-install.ps1" -OutFile $installScript -UseBasicParsing
    Write-Host "Installing .NET SDK $SdkVersion into $DotnetDir ..."
    & powershell -NoProfile -ExecutionPolicy Bypass -File $installScript -Version $SdkVersion -InstallDir $DotnetDir -NoPath
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet-install.ps1 failed with exit code $LASTEXITCODE"
    }
}

$actualVersion = (& $DotnetExe --version).Trim()
Write-Host "Active project-local dotnet version: $actualVersion"
if ($actualVersion -ne $SdkVersion) {
    throw "Expected SDK $SdkVersion but found $actualVersion"
}
