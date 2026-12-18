# Jarvis New Milestone 3 voice setup (side-by-side; old Jarvis read-only copy of voice model only)
$ErrorActionPreference = "Continue"
$dest = "$env:LOCALAPPDATA\JarvisNew\voice"
New-Item -ItemType Directory -Force $dest | Out-Null
New-Item -ItemType Directory -Force "$dest\piper" | Out-Null

# 1) Piper voice model: copy from old Jarvis (allowed side-by-side), else report
$voice = "en_GB-northern_english_male-medium.onnx"
if (-not (Test-Path "$dest\$voice")) {
  $src = "$env:LOCALAPPDATA\Jarvis\jarvis-offline\$voice"
  if (Test-Path $src) {
    Copy-Item $src "$dest\$voice" -Force
    Copy-Item "$src.json" "$dest\$voice.json" -Force -ErrorAction SilentlyContinue
    Write-Output "voice copied from old Jarvis"
  } else { Write-Output "voice NOT found in old Jarvis" }
} else { Write-Output "voice already present" }

# 2) Piper exe: official rhasspy/piper windows amd64 zip
if (-not (Test-Path "$dest\piper\piper.exe")) {
  $zip = "$env:TEMP\piper_windows_amd64.zip"
  Write-Output "downloading piper_windows_amd64.zip ..."
  curl.exe -L --fail -o $zip "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip"
  Write-Output "piper zip bytes=$((Get-Item $zip).Length)"
  Expand-Archive $zip -DestinationPath "$env:TEMP\piper-extract" -Force
  $inner = Get-ChildItem "$env:TEMP\piper-extract" -Recurse -Filter piper.exe | Select-Object -First 1
  if ($inner) {
    Copy-Item "$($inner.DirectoryName)\*" "$dest\piper" -Recurse -Force
    Write-Output "piper installed"
  } else { Write-Output "piper.exe not found in zip" }
} else { Write-Output "piper already present" }

# 3) Whisper model: official ggml-base.en (148 MB) from ggerganov/whisper.cpp
$model = "$dest\ggml-base.en.bin"
if (-not (Test-Path $model) -or (Get-Item $model).Length -lt 50000000) {
  Write-Output "downloading ggml-base.en.bin (~148 MB) ..."
  curl.exe -L --fail -o $model "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en.bin"
} else { Write-Output "whisper model already present" }

Get-ChildItem $dest -Recurse -File | ForEach-Object { Write-Output "voicefile $($_.FullName) $($_.Length)" }
$b = Get-CimInstance Win32_Battery
Write-Output "battery=$($b.EstimatedChargeRemaining) status=$($b.BatteryStatus) freeGB=$([math]::Round((Get-PSDrive C).Free/1GB,1))"
Write-Output "SETUP-VOICE DONE"
