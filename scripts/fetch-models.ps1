param(
    [switch]$IncludeSmallWhisper
)
$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$ModelsDir = Join-Path $RepoRoot ".build\models"
$AssetsDir = Join-Path $RepoRoot "assets\models"
New-Item -ItemType Directory -Force -Path $ModelsDir, $AssetsDir | Out-Null

function Get-FileSha256([string]$Path) {
    return (Get-FileHash -Path $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Download-Verified([string]$Url, [string]$OutPath, [string]$ExpectedSha256) {
    if (Test-Path $OutPath) {
        $existing = Get-FileSha256 $OutPath
        if (-not $ExpectedSha256 -or $existing -eq $ExpectedSha256) {
            Write-Host "Already verified: $(Split-Path -Leaf $OutPath) ($existing)"
            return $existing
        }
        Write-Warning "Checksum mismatch on existing $OutPath; re-downloading..."
        Remove-Item $OutPath -Force
    }

    $tmp = "$OutPath.part"
    Write-Host "Downloading $(Split-Path -Leaf $OutPath)..."
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $Url -OutFile $tmp -UseBasicParsing
    $actual = Get-FileSha256 $tmp
    if ($ExpectedSha256 -and $actual -ne $ExpectedSha256) {
        Remove-Item $tmp -Force -ErrorAction SilentlyContinue
        throw "SHA-256 mismatch for $OutPath! Expected $ExpectedSha256, got $actual"
    }
    Move-Item -Force $tmp $OutPath
    Write-Host "Verified: $(Split-Path -Leaf $OutPath) ($actual)"
    return $actual
}

$sileroPath = Join-Path $AssetsDir "silero_vad.onnx"
$sileroSha = Download-Verified `
    -Url "https://raw.githubusercontent.com/snakers4/silero-vad/master/src/silero_vad/data/silero_vad.onnx" `
    -OutPath $sileroPath `
    -ExpectedSha256 ""
Copy-Item -Force $sileroPath (Join-Path $ModelsDir "silero_vad.onnx")

$sileroLic = Join-Path $AssetsDir "SILERO-VAD-LICENSE.txt"
if (-not (Test-Path $sileroLic)) {
    Invoke-WebRequest -Uri "https://raw.githubusercontent.com/snakers4/silero-vad/master/LICENSE" -OutFile $sileroLic -UseBasicParsing
}

$baseSha = Download-Verified `
    -Url "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en-q5_1.bin" `
    -OutPath (Join-Path $ModelsDir "ggml-base.en-q5_1.bin") `
    -ExpectedSha256 "4baf70dd0d7c4247ba2b81fafd9c01005ac77c2f9ef064e00dcf195d0e2fdd2f"

$smallSha = $null
if ($IncludeSmallWhisper) {
    $smallSha = Download-Verified `
        -Url "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.en-q5_1.bin" `
        -OutPath (Join-Path $ModelsDir "ggml-small.en-q5_1.bin") `
        -ExpectedSha256 "bfdff4894dcb76bbf647d56263ea2a96645423f1669176f4844a1bf8e478ad30"
}

$manifest = [ordered]@{
    recordedAtUtc = (Get-Date).ToUniversalTime().ToString("o")
    models = @(
        [ordered]@{
            id = "silero-vad-v5"
            file = "silero_vad.onnx"
            license = "MIT"
            source = "https://github.com/snakers4/silero-vad"
            sizeBytes = (Get-Item $sileroPath).Length
            sha256 = $sileroSha
            bundledInPackage = $true
        },
        [ordered]@{
            id = "whisper-base.en-q5_1"
            file = "ggml-base.en-q5_1.bin"
            license = "MIT"
            source = "https://huggingface.co/ggerganov/whisper.cpp"
            sizeBytes = (Get-Item (Join-Path $ModelsDir "ggml-base.en-q5_1.bin")).Length
            sha256 = $baseSha
            bundledInPackage = $false
        },
        [ordered]@{
            id = "whisper-small.en-q5_1"
            file = "ggml-small.en-q5_1.bin"
            license = "MIT"
            source = "https://huggingface.co/ggerganov/whisper.cpp"
            sizeBytes = 190098681
            sha256 = "bfdff4894dcb76bbf647d56263ea2a96645423f1669176f4844a1bf8e478ad30"
            bundledInPackage = $false
        }
    )
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -Path (Join-Path $AssetsDir "model-manifest.json") -Encoding UTF8
Write-Host "Model manifest written."
