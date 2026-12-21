$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$EvidenceDir = Join-Path $RepoRoot "docs\evidence"
New-Item -ItemType Directory -Force -Path $EvidenceDir | Out-Null

function Redact-Path([string]$p) {
    if ([string]::IsNullOrWhiteSpace($p)) { return $p }
    $userProfile = $env:USERPROFILE
    if ($userProfile -and $p.StartsWith($userProfile, [System.StringComparison]::OrdinalIgnoreCase)) {
        return "%USERPROFILE%" + $p.Substring($userProfile.Length)
    }
    return $p
}

$DotnetExe = Join-Path $RepoRoot ".build\dotnet\dotnet.exe"
$env:DOTNET_ROOT = Join-Path $RepoRoot ".build\dotnet"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
$env:DOTNET_MULTILEVEL_LOOKUP = "0"

$sdkVersion = if (Test-Path $DotnetExe) { (& $DotnetExe --version).Trim() } else { "not-installed" }

# Discover Kdenlive via known install locations / registry / Start Menu without hardcoding user name
$kdenliveDir = $null
$candidates = @(
    (Join-Path $env:LOCALAPPDATA "Programs\Kdenlive"),
    (Join-Path $env:ProgramFiles "kdenlive")
)
foreach ($c in $candidates) {
    if (Test-Path (Join-Path $c "bin\kdenlive.exe")) {
        $kdenliveDir = $c
        break
    }
}

$kdenliveVer = "not-found"
$ffmpegVer = "not-found"
$ffprobeVer = "not-found"
$meltVer = "not-found"
if ($kdenliveDir) {
    $bin = Join-Path $kdenliveDir "bin"
    $tmpOut = Join-Path $env:TEMP "kitecue_inv_kver.txt"
    $p = Start-Process (Join-Path $bin "kdenlive.exe") -ArgumentList "-v" -RedirectStandardOutput $tmpOut -PassThru -WindowStyle Hidden
    $p.WaitForExit(15000) | Out-Null
    if (Test-Path $tmpOut) { $kdenliveVer = ((Get-Content $tmpOut) -join " ").Trim(); Remove-Item $tmpOut -EA SilentlyContinue }
    $ffmpegVer = ((& (Join-Path $bin "ffmpeg.exe") -hide_banner -version 2>&1) | Select-Object -First 1).ToString().Trim()
    $ffprobeVer = ((& (Join-Path $bin "ffprobe.exe") -hide_banner -version 2>&1) | Select-Object -First 1).ToString().Trim()
    $meltVer = ((& (Join-Path $bin "melt.exe") -version 2>&1) | Select-Object -First 1).ToString().Trim()
}

# Check existing owner kdenliverc (read-only stat for safety baseline)
$kdenliveRcPaths = @()
foreach ($root in @($env:LOCALAPPDATA, $env:APPDATA)) {
    $found = Get-ChildItem -Path $root -Filter "kdenliverc" -ErrorAction SilentlyContinue
    foreach ($f in $found) {
        $kdenliveRcPaths += [ordered]@{
            path = Redact-Path $f.FullName
            exists = $true
            lastWriteTimeUtc = $f.LastWriteTimeUtc.ToString("o")
            length = $f.Length
        }
    }
}

$osReg = Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion"
$cs = Get-CimInstance Win32_ComputerSystem
$gpus = @(Get-CimInstance Win32_VideoController | ForEach-Object {
    [ordered]@{
        name = $_.Name
        driverVersion = $_.DriverVersion
        adapterRamBytes = $_.AdapterRAM
    }
})

$audioEndpoints = @(Get-PnpDevice -Class AudioEndpoint -Status OK -ErrorAction SilentlyContinue | ForEach-Object { $_.FriendlyName })

Add-Type -AssemblyName System.Speech
$synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
$voices = @($synth.GetInstalledVoices() | ForEach-Object {
    [ordered]@{
        name = $_.VoiceInfo.Name
        culture = $_.VoiceInfo.Culture.Name
        enabled = $_.Enabled
    }
})
$synth.Dispose()

$inventory = [ordered]@{
    recordedAtUtc = (Get-Date).ToUniversalTime().ToString("o")
    os = [ordered]@{
        productName = $osReg.ProductName
        displayVersion = $osReg.DisplayVersion
        currentBuild = $osReg.CurrentBuild
        ubr = $osReg.UBR
        architecture = $env:PROCESSOR_ARCHITECTURE
    }
    hardware = [ordered]@{
        logicalProcessors = [Environment]::ProcessorCount
        totalPhysicalMemoryBytes = [int64]$cs.TotalPhysicalMemory
        gpus = $gpus
    }
    audioEndpoints = $audioEndpoints
    installedVoices = $voices
    toolchain = [ordered]@{
        dotnetSdk = $sdkVersion
        kdenliveInstall = Redact-Path $kdenliveDir
        kdenliveVersion = $kdenliveVer
        ffmpegVersion = $ffmpegVer
        ffprobeVersion = $ffprobeVer
        meltVersion = $meltVer
    }
    ownerKdenliveRcBaseline = $kdenliveRcPaths
}

$outFile = Join-Path $EvidenceDir "inventory.json"
$inventory | ConvertTo-Json -Depth 6 | Set-Content -Path $outFile -Encoding UTF8
Write-Host "Inventory written to $outFile"
