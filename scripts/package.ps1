param(
    [string]$Version = "0.6.1",
    [switch]$UseRestoredEnvironment
)
$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$DotnetDir = Join-Path $RepoRoot ".build\dotnet"
if ($UseRestoredEnvironment) {
    if (!$env:DOTNET_ROOT -or !$env:NUGET_PACKAGES) { throw "Set DOTNET_ROOT and NUGET_PACKAGES for the restored SDK." }
    $DotnetDir = $env:DOTNET_ROOT
}
$DotnetExe = Join-Path $DotnetDir "dotnet.exe"
$env:DOTNET_ROOT = $DotnetDir
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
if (!$UseRestoredEnvironment) { $env:NUGET_PACKAGES = Join-Path $RepoRoot ".build\nuget" }
$env:DOTNET_CLI_HOME = Join-Path $RepoRoot ".build\home"
$env:DOTNET_MULTILEVEL_LOOKUP = "0"

$ArtifactsDir = Join-Path $RepoRoot "artifacts"
$PkgName = "Kitecue-$Version-win-x64"
$OutDir = Join-Path $ArtifactsDir $PkgName
$ZipPath = Join-Path $ArtifactsDir "$PkgName.zip"
$ShaPath = "$ZipPath.sha256"

if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a numbered version.' }
if ((Test-Path -LiteralPath $OutDir) -or (Test-Path -LiteralPath $ZipPath)) { throw "Output exists. Preserve it or move it before repackaging $PkgName." }
New-Item -ItemType Directory -Force -Path $ArtifactsDir, $OutDir | Out-Null

# Compute source build ID
$sha = [System.Security.Cryptography.SHA256]::Create()
$srcFiles = Get-ChildItem -Path (Join-Path $RepoRoot "src"), (Join-Path $RepoRoot "fixtures") -Recurse -File |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } | Sort-Object FullName
$ms = New-Object System.IO.MemoryStream
$utf8 = [System.Text.Encoding]::UTF8
foreach ($f in $srcFiles) {
    $rel = $f.FullName.Substring($RepoRoot.Length + 1).Replace('\', '/')
    $nb = $utf8.GetBytes($rel + "`n"); $ms.Write($nb, 0, $nb.Length)
    $b = [System.IO.File]::ReadAllBytes($f.FullName); $ms.Write($b, 0, $b.Length)
}
$ms.Position = 0
$buildId = ([BitConverter]::ToString($sha.ComputeHash($ms)) -replace '-', '').ToLowerInvariant().Substring(0, 12)
$ms.Dispose(); $sha.Dispose()

Write-Host "Publishing self-contained folder $PkgName (buildId=$buildId)..."
$extra = @()
if ($UseRestoredEnvironment) { $extra += "--no-restore" }
& $DotnetExe publish @extra -m:1 (Join-Path $RepoRoot "src\Kitecue.App\Kitecue.App.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false -p:DebugSymbols=false -p:DebugType=None "-p:PathMap=$RepoRoot=/_/Kitecue" `
    "-p:KitecueBuildId=$buildId" `
    -o $OutDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# Copy notices, Silero VAD model, and verified local Whisper speech models (ensure NO keys, NO logs, NO user settings)
Copy-Item -LiteralPath (Join-Path $RepoRoot "README.md") -Destination $OutDir
Copy-Item -Force (Join-Path $RepoRoot "THIRD-PARTY-NOTICES.txt") (Join-Path $OutDir "THIRD-PARTY-NOTICES.txt")
foreach ($entry in @("LICENSE", "NOTICE", "licenses", "SECURITY.md", "CONTRIBUTING.md", "CODE_OF_CONDUCT.md")) {
    Copy-Item -LiteralPath (Join-Path $RepoRoot $entry) -Recurse -Destination $OutDir
}
foreach ($item in @("brand/Kitecue.png", "docs/ready.png", "docs/caption.png", "docs/reply-example.png", "docs/working-example.png", "docs/Kitecue-0.5.0-architecture.md")) {
    $target = Join-Path $OutDir $item
    New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $RepoRoot $item) -Destination $target
}
$modelsOut = Join-Path $OutDir "assets\models"
New-Item -ItemType Directory -Force -Path $modelsOut | Out-Null
Copy-Item -Force (Join-Path $RepoRoot "assets\models\silero_vad.onnx") $modelsOut
Copy-Item -Force (Join-Path $RepoRoot "assets\models\SILERO-VAD-LICENSE.txt") $modelsOut
Copy-Item -Force (Join-Path $RepoRoot "assets\models\model-manifest.json") $modelsOut
Copy-Item -Force (Join-Path $RepoRoot "voice-cases.json") (Join-Path $OutDir "voice-cases.json")

$manifest = Get-Content -LiteralPath (Join-Path $modelsOut "model-manifest.json") -Raw | ConvertFrom-Json
foreach ($model in $manifest.models) {
    if ($model.file -notin @("silero_vad.onnx", "ggml-base.en-q5_1.bin", "ggml-small.en-q5_1.bin")) { throw "Unexpected model" }
    if ($model.file -ne "silero_vad.onnx") {
        Copy-Item -LiteralPath (Join-Path $RepoRoot ".build\models\$($model.file)") -Destination $modelsOut
    }
    if ((Get-FileHash -LiteralPath (Join-Path $modelsOut $model.file) -Algorithm SHA256).Hash -ne $model.sha256) { throw "Model hash mismatch for $($model.file)" }
}

# Safety audit: assert zero .dpapi secrets, zero .log files, zero user settings.json
$forbidden = Get-ChildItem $OutDir -Recurse -File | Where-Object {
    $_.Extension -in @(".dpapi", ".log", ".pdb", ".key", ".pem", ".pfx") -or $_.Name -eq "settings.json"
}
if ($forbidden) {
    throw "Refused to package forbidden file(s): $($forbidden.FullName -join ', ')"
}

Write-Host "Creating portable archive $ZipPath ..."
Compress-Archive -Path "$OutDir\*" -DestinationPath $ZipPath -Force
$zipHash = (Get-FileHash -Path $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path $ShaPath -Value "$zipHash  $PkgName.zip" -Encoding UTF8

Write-Host "Package complete (UNSIGNED build):"
Write-Host "  Folder: $OutDir\Kitecue.exe"
Write-Host "  ZIP:    $ZipPath"
Write-Host "  SHA256: $zipHash"
