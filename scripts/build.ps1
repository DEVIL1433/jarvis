# v5.7.0 universal hologram quality engine + installer pipeline (runs on dynamo laptop).
# 1) build-laptop.ps1: publish v5.7.0, deploy live with backup, selftest, GUI launch
# 2) stage payload (publish + voice + uninstaller), personal-data scan, zip
# 3) compile installer stub (Framework csc), append payload zip + footer
# 4) TEST install into JarvisNewTestInstall only, run its selftest isolated
#    (JARVISNEW_DATA_DIR=test folder), test uninstall remove-all
# 5) copy installer + zip fallback to Downloads, hashes
# Old Jarvis / prototype / full backup are never touched.
$ErrorActionPreference = "Continue"
$tools = "$env:LOCALAPPDATA\JarvisNewTools"
$build = "$env:LOCALAPPDATA\JarvisNewBuild"
$live = "$env:LOCALAPPDATA\JarvisNew"
$log = "$tools\v570.log"
"V570 START $(Get-Date -Format o)" | Set-Content $log
function Log($m) { $m | Add-Content $log; Write-Output $m }
function Fail($m) { Log "V570 FAIL: $m"; exit 1 }

$b = Get-CimInstance Win32_Battery
Log "battery=$($b.EstimatedChargeRemaining) status=$($b.BatteryStatus) freeGB=$([math]::Round((Get-PSDrive C).Free/1GB,1))"
Log "liveDllBefore=$((Get-Item "$live\JarvisNew.dll").VersionInfo.FileVersion)"
$realRegBefore = $null
try { $realRegBefore = (Get-ItemProperty "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\JarvisNew" -ErrorAction Stop).DisplayVersion } catch { $realRegBefore = "(none)" }
Log "realUninstallRegBefore=$realRegBefore"
$desktopLnk = "$env:USERPROFILE\Desktop\Jarvis New.lnk"
$lnkBefore = if (Test-Path $desktopLnk) { (Get-FileHash $desktopLnk).Hash } else { "(none)" }
Log "desktopShortcutHashBefore=$lnkBefore"


# v3.4 preseed normal humans (Rocketbox MIT shirt+pant / athletic)
Log "STEP0 preseed normal human models"
$lib = "$live\models\library"; New-Item -ItemType Directory -Force $lib | Out-Null
foreach ($f in @("human.glb","human.json","cesium-man.glb","cesium-man.json")) {
  if (Test-Path "$lib\$f") { Remove-Item "$lib\$f" -Force; Log "removed rejected cache $f" }
}
$humans = @(
  @("normal-man","NormalMan","arjun_smart"),
  @("athletic-man","AthleticMan","arjun_smart"),
  @("normal-woman","NormalWoman","priya_casual"),
  @("athletic-woman","AthleticWoman","priya_casual"),
  @("soldier","Soldier","Soldier")
)
foreach ($m in $humans) {
  $slug=$m[0]; $name=$m[1]; $file=$m[2]; $dst="$lib\$slug.glb"
  $url = if ($name -eq "Soldier") { "https://raw.githubusercontent.com/mrdoob/three.js/dev/examples/models/gltf/Soldier.glb" }
         else { "https://raw.githubusercontent.com/memoriesrohit/avatar-studio/main/models/$file.glb" }
  # always refresh normal/athletic (outfit variants), soldier keep cache
  if ($name -ne "Soldier" -or -not (Test-Path $dst)) {
    try { Invoke-WebRequest -UseBasicParsing $url -OutFile "$dst.tmp" -TimeoutSec 180; Move-Item "$dst.tmp" $dst -Force }
    catch { Log "preseed $name download fail: $_" }
  }
  if (Test-Path $dst) {
    $lic = if ($name -eq "Soldier") { "three.js example model (see three.js repo credits)" } else { "MIT (Microsoft Rocketbox Avatar Library)" }
    $src = if ($name -eq "Soldier") { "three.js examples (GitHub)" } else { "Microsoft Rocketbox via avatar-studio (GitHub)" }
    $meta = @{name=($slug -replace '-',' '); model=$name; source=$src; url=$url; license=$lic; sha256=(Get-FileHash $dst).Hash.ToLower(); bytes=(Get-Item $dst).Length; triangles=0; downloadedUtc=(Get-Date).ToUniversalTime().ToString("o")} | ConvertTo-Json
    Set-Content "$lib\$slug.json" $meta
    Log "preseed $slug bytes=$((Get-Item $dst).Length)"
  } else { Fail "preseed $slug missing" }
}

# v4.0 preseed Bengali Piper voice (official rhasspy/piper-voices bn_BD)
Log "STEP0b preseed bengali voice"
$voiceDir = "$live\voice"; New-Item -ItemType Directory -Force $voiceDir | Out-Null
foreach ($f in @("bn_BD-google-medium.onnx","bn_BD-google-medium.onnx.json")) {
  $dst = "$voiceDir\$f"
  if (-not (Test-Path $dst) -or (Get-Item $dst).Length -lt 1000) {
    try { Invoke-WebRequest -UseBasicParsing "https://huggingface.co/rhasspy/piper-voices/resolve/main/bn/bn_BD/google/medium/$f" -OutFile "$dst.tmp" -TimeoutSec 300; Move-Item "$dst.tmp" $dst -Force }
    catch { Log "bn voice download fail $f : $_" }
  }
  Log "bnVoice $f exists=$(Test-Path $dst) bytes=$(if(Test-Path $dst){(Get-Item $dst).Length})"
}
# ---- 1) publish + deploy live + selftest + GUI (existing proven script) ----
Log "STEP1 build-laptop.ps1"
& powershell -NoProfile -ExecutionPolicy Bypass -File "$build\build-laptop.ps1"
$buildExit = $LASTEXITCODE
Log "buildLaptopExit=$buildExit"
if ($buildExit -ne 0) { Fail "build-laptop exit $buildExit" }
$buildLog = Get-Content "$tools\build.log" -Raw
if ($buildLog -notmatch "BUILD DONE") { Fail "build-laptop did not finish" }
if ($buildLog -notmatch "SELFTEST PASS") { Fail "live selftest not PASS" }
if ($buildLog -notmatch "guiAlive=true") { Fail "live GUI not alive" }
if ($buildLog -notmatch "liveDllVersion=5.7.0.0") { Fail "live DLL not 5.7.0.0" }
$checks = ([regex]::Matches($buildLog, "(?m)^PASS ")).Count
$fails = ([regex]::Matches($buildLog, "(?m)^FAIL ")).Count
Log "liveSelftest PASS=$checks FAIL=$fails"
Get-Content "$live\selftest.log" | Where-Object { $_ -match "old-structure-v570|audit-v550|brain-v51|brain-v50|training-|v48-|v47-|price-|sysctl-|providers-|brainsetup-|reasoning-|assistant9-|assistant10-|prod-|theme-|window-|chat-|route-|web-|webmodel-|engine-|fuzzy-|top5-|holo-|BRAIN|render-blue|render-orange|BENCH|SELFTEST" } |
    ForEach-Object { Log "live: $_" }

# ---- 2) stage payload ----
Log "STEP2 stage payload"
$publish = "$build\publish"
$payload = "$build\payload"
if (Test-Path $payload) { Remove-Item $payload -Recurse -Force }
New-Item -ItemType Directory -Force $payload | Out-Null
Copy-Item "$publish\*" $payload -Recurse -Force
$binDir = "$build\src\Jarvis.App\bin\Release\net10.0-windows10.0.19041.0\win-x64"
foreach ($f in @("JarvisNew.pri","resources.pri","App.xbf","MainWindow.xbf")) {
    if (-not (Test-Path "$payload\$f") -and (Test-Path "$binDir\$f")) {
        Copy-Item "$binDir\$f" "$payload\$f" -Force
    }
    if ($f -eq "JarvisNew.pri" -and -not (Test-Path "$payload\resources.pri")) {
        Copy-Item "$payload\JarvisNew.pri" "$payload\resources.pri" -Force
    }
    Log "payload $f exists=$(Test-Path "$payload\$f")"
}
# Voice models (Whisper + Piper) included: offline voice from first run.
if (-not (Test-Path "$live\voice\ggml-base.en.bin")) { Fail "live voice model missing" }
Copy-Item "$live\voice" "$payload\voice" -Recurse -Force
Log "payloadIcon exists=$(Test-Path "$payload\Assets\jarvis.ico") bytes=$(if(Test-Path "$payload\Assets\jarvis.ico"){(Get-Item "$payload\Assets\jarvis.ico").Length})"
if (-not (Test-Path "$payload\Assets\jarvis.ico")) { Fail "payload jarvis.ico missing" }
# Uninstaller: same installer source, no payload appended (small exe).
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { Fail "Framework csc missing" }
$refs = @("/reference:System.Windows.Forms.dll","/reference:System.Drawing.dll",
          "/reference:System.IO.Compression.dll","/reference:System.IO.Compression.FileSystem.dll")
& $csc /nologo /target:winexe /platform:x64 /optimize+ "/win32icon:$build\src\Jarvis.App\Assets\jarvis.ico" $refs `
    "/out:$payload\Uninstall-JarvisNew.exe" "$build\installer\JarvisNewSetup.cs" >> $log 2>&1
if ($LASTEXITCODE -ne 0) { Fail "uninstaller compile failed" }
Log "uninstallerBytes=$((Get-Item "$payload\Uninstall-JarvisNew.exe").Length)"
@"
Jarvis New v5.7.0.0
v5.7.0 UNIVERSAL HOLOGRAM QUALITY ENGINE: every hologram (all 61 library objects + GLB models) improved at renderer level in one place - per-pixel Gouraud PBR shading, 2.2x supersampled AA, solid opaque materials, procedural surface detail (panel seams, brushed metal, cloth, wood, rock), bevelled boxes/fins, curved rocket-nose profile, filmic tonemap, bloom postprocess, faded floor reflection, scanline stripes removed. Old structure kept for normal holograms; solar structure only for solar system. v5.6.1 old structure restored: normal hologram objects (human/car/rocket/earth/robot etc) are back on the home blue core scene with Agenda/Memory/System/Clock floating cards, top toolbar (Realistic/Front/Back/Left/Right/Top/Bottom/Wireframe/Reset/Info), MODEL INFO card, right glass chat and bottom Ask pill. Solar system ONLY keeps its solar title/list/info/detail/control scene. v5.2-v5.5 quality, camera, materials, solar quality and solor-system fuzzy fix kept.
User-scope install to %LOCALAPPDATA%\JarvisNew. No admin needed.
Unsigned exe: Windows SmartScreen may warn (More info -> Run anyway).
Upgrade keeps data. Fresh backs data up inside the install folder first.
First run brain wizard: pick AI provider (Gemini/OpenAI/Claude/Groq/OpenRouter/DeepSeek/Mistral/custom) + paste its key OR local brain auto setup (downloads official Ollama per-user + llama3.2 model with progress, approval first) OR offline only. Settings: provider picker, per-provider encrypted key + model, custom base URL, Test brain, delete key. Vision only on supported provider/model. Settings Brain setup button anytime. F11 / Alt+Enter = full screen / window mode.
v5.7.0 audit-bug fixes: brain tool suggestion must match your words (mismatch asks Approve, destructive mismatch refused); open_url blocks private/localhost/metadata; SSRF DNS-rebinding pinned connections for website/research/model/update fetches; phone control: facebook post:/phone off etc need PC Approve, settings/permission/code/update are PC-only, PBKDF2 PIN + weak PIN refused + 30-min IP-bound session, plain-http LAN warning; Ollama installer Authenticode signature verified before run (host allowlist redirects); update installer re-hashed before launch; cloud brain secret redaction for history/memory/mail/screen text; streaming quality gate (no tool JSON/URL-only/refusal shown while streaming); wheel scroll 4x fix, speech/wake/question races and stuck Speaking fixed; GLB cycle + negative/out-of-range index guards; hologram cache clip fix. Avatar mode: say 'avatar mode' / 'avatar man' / 'avatar woman' for a 3D man/woman at centre with lip-sync, blink, head/hand animation (Settings toggle, default off = blue core); 'core mode' brings the core back. Say Jarvis + command (wake word), Ctrl+Space show/hide, drop file/PDF/photo, what is on my screen, list objects (61). v5.2 hologram quality: finer geometry on all 61 objects, bevelled bodies, PBR clearcoat/bounce light, contact shadow + reflection, correct 3/4 camera for every object (never top), premium real models for car/human/plane/glasses/watch/camera/chair/sofa/lamp/cup/truck/plant/engine (free catalogs, licence shown, honest procedural fallback). Car/BMW: real detailed model. Human/man/woman: normal shirt+pant person; man without shirt = athletic; soldier = soldier model. Unknown object: Jarvis searches web free model catalogs, downloads, adds to library (Settings Web models).
v5.0 brain upgrade: learning loop good/bad feedback trace eval, 512-dim hybrid vector memory (brain search), planner plan task (plan-execute-check-fix approval), model router cost/latency/energy estimate, brain benchmark daily score, consolidate memory, learn skill from last task (approval), trace viewer. v4.9 training: train hacking (defensive/lab)/trading (paper)/coding/networking/custom topic, lessons, quiz, flashcards, XP/level/streak, daily practice, mistake notebook, teach-back, add training file PDF/txt/md/code local RAG pack, training search, export training dataset JSONL secret-scrubbed, create jarvis-hacking/trading model (Ollama Modelfile, approval).
v4.7 security+features: secret redaction gate, approval queue, phone lockout/CSRF/8-char PIN + PC approval for mail/permission, safe update (digest/host/size/no-overwrite), SSRF hardening, installer zip-slip/reparse/caps, forget approval, dictation dictionary/history, MCP catalog, monitor agents, local RAG citations, voice-ID filter, memory viewer/graph, router stats. Price any item direct answer, tool JSON never leaks.
v4.6 system control: open any installed app, list/focus/close windows, type/click/media, file copy/move/rename/delete (recycle, approval), Gmail inbox/read/summarize/send prepare-confirm (+custom SMTP/IMAP Settings), visit/read/summarize website, Facebook/Instagram post prepare-confirm (token+ID in Settings, no password), market price/watchlist/paper trade virtual, real trade prepare-confirm only (broker not connected = no order). Permission Safe/Normal/Full, audit log, emergency stop Ctrl+Shift+Esc / stop all. Shell/admin blocked.
v4.0 all-10: smart brain profile, morning briefing, code helper, study mode, Bengali voice, phone control, connectors, Home Assistant, auto-update.
Uninstall: Uninstall-JarvisNew.exe (keep-data option default on).
"@ | Set-Content "$payload\INSTALL.txt"

# Personal-data scan: payload must contain no db/key/settings/logs/data dirs.
$forbidden = @()
Get-ChildItem $payload -Recurse -File | ForEach-Object {
    $rel = $_.FullName.Substring($payload.Length + 1)
    if ($_.Name -like "*.db" -or $_.Name -like "*.dpapi" -or $_.Name -like "*.db-wal" -or $_.Name -like "*.db-shm" -or $_.Name -eq "safemode.flag" -or $_.Name -eq "crash.log" -or $rel -like "backup-before-fresh-*" -or $_.Name -like "brain-key*.dpapi" -or $_.Name -in @("v42-settings.json","reasoning-cache.json","answer-cache.json","skills-store-state.json","assistant10.json","phone-pin.dpapi","brain-setup.json","dictation-dictionary.json","dictation-history.json","monitor-settings.json","rag-index.json","voice-id-profile.json","router-telemetry.json","assistant-settings.json","web-settings.json") -or $_.Name -like "secret-*.dpapi" -or
        $_.Name -like "*-settings.json" -or $_.Name -like "*.log" -or
        $_.Name -like "render-*.png" -or $_.Name -eq "voice-test.wav" -or
        $_.Name -like "*.bak-*" -or $rel -like "skills\*" -or
        $rel -like "plugins\*" -or $rel -like "models\*" -or
        $rel -like "captures\*" -or $rel -like "training\*" -or $rel -like "brain5\*" -or $_.Name -like "training-*.json" -or $_.Name -like "training-*.jsonl") { $forbidden += $rel }
}
Log "payloadScan forbiddenCount=$($forbidden.Count) $($forbidden -join ',')"
if ($forbidden.Count -gt 0) { Fail "personal data in payload" }
$payloadFiles = (Get-ChildItem $payload -Recurse -File).Count
$payloadMB = [math]::Round(((Get-ChildItem $payload -Recurse -File |
    Measure-Object Length -Sum).Sum) / 1MB, 1)
$voiceMB = [math]::Round(((Get-ChildItem "$payload\voice" -Recurse -File |
    Measure-Object Length -Sum).Sum) / 1MB, 1)
Log "payloadFiles=$payloadFiles payloadMB=$payloadMB voiceMB=$voiceMB"

# ---- 3) zip payload + compile setup stub + append ----
Log "STEP3 zip + installer exe"
$payloadZip = "$build\payload.zip"
if (Test-Path $payloadZip) { Remove-Item $payloadZip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($payload, $payloadZip,
    [System.IO.Compression.CompressionLevel]::Optimal, $false)
Log "payloadZipMB=$([math]::Round((Get-Item $payloadZip).Length/1MB,1)) sha256=$((Get-FileHash $payloadZip).Hash)"

$stub = "$build\JarvisNew-Setup-v5.7.0-stub.exe"
& $csc /nologo /target:winexe /platform:x64 /optimize+ "/win32icon:$build\src\Jarvis.App\Assets\jarvis.ico" $refs `
    "/out:$stub" "$build\installer\JarvisNewSetup.cs" >> $log 2>&1
if ($LASTEXITCODE -ne 0) { Fail "installer stub compile failed" }
$setupExe = "$build\JarvisNew-Setup-v5.7.0.exe"
$outFs = [System.IO.File]::Create($setupExe)
try {
    $stubBytes = [System.IO.File]::ReadAllBytes($stub)
    $outFs.Write($stubBytes, 0, $stubBytes.Length)
    $zipFs = [System.IO.File]::OpenRead($payloadZip)
    try { $zipFs.CopyTo($outFs) } finally { $zipFs.Dispose() }
    $footer = New-Object byte[] 24
    [System.BitConverter]::GetBytes([long](Get-Item $payloadZip).Length).CopyTo($footer, 0)
    [System.Text.Encoding]::ASCII.GetBytes("JARVISNWPAYLOAD1").CopyTo($footer, 8)
    $outFs.Write($footer, 0, 24)
} finally { $outFs.Dispose() }
Log "setupExeMB=$([math]::Round((Get-Item $setupExe).Length/1MB,1)) sha256=$((Get-FileHash $setupExe).Hash) version=$((Get-Item $setupExe).VersionInfo.FileVersion)"

# ---- 4) isolated test install ----
Log "STEP4 test install (JarvisNewTestInstall only)"
$testDir = "$env:LOCALAPPDATA\JarvisNewTestInstall"
if (Test-Path $testDir) { Remove-Item $testDir -Recurse -Force }
$p = Start-Process $setupExe -ArgumentList @("/silent","/testdir",$testDir) -Wait -PassThru
Log "testInstallExit=$($p.ExitCode)"
if (Test-Path "$testDir\install.log") {
    Get-Content "$testDir\install.log" | ForEach-Object { Log "testInstall: $_" }
}
if ($p.ExitCode -ne 0) { Fail "test install exit nonzero" }
foreach ($f in @("JarvisNew.exe","Uninstall-JarvisNew.exe","_shortcuts\Jarvis New.lnk",
                 "_shortcuts\StartMenu-Jarvis New.lnk","voice\ggml-base.en.bin")) {
    Log "testCheck $f exists=$(Test-Path "$testDir\$f")"
    if (-not (Test-Path "$testDir\$f")) { Fail "test install missing $f" }
}
Log "testExeVersion=$((Get-Item "$testDir\JarvisNew.exe").VersionInfo.FileVersion)"
$shT = New-Object -ComObject WScript.Shell
$lnkT = $shT.CreateShortcut("$testDir\_shortcuts\Jarvis New.lnk")
Log "testShortcutIcon=$($lnkT.IconLocation)"
if ($lnkT.IconLocation -notmatch "jarvis.ico") { Fail "test shortcut icon not jarvis.ico" }
Log "testIconFile exists=$(Test-Path "$testDir\Assets\jarvis.ico")"
$testReg = $null
try { $testReg = (Get-ItemProperty "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\JarvisNewTestInstall" -ErrorAction Stop).DisplayVersion } catch { }
Log "testRegistryVersion=$testReg"
if ($testReg -ne "5.7.0.0") { Fail "test registry entry wrong" }
$realRegMid = $null
try { $realRegMid = (Get-ItemProperty "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\JarvisNew" -ErrorAction Stop).DisplayVersion } catch { $realRegMid = "(none)" }
Log "realUninstallRegAfterTest=$realRegMid (before=$realRegBefore)"
if ($realRegMid -ne $realRegBefore) { Fail "test install touched real registry entry" }
$lnkMid = if (Test-Path $desktopLnk) { (Get-FileHash $desktopLnk).Hash } else { "(none)" }
Log "desktopShortcutUnchanged=$($lnkMid -eq $lnkBefore)"
if ($lnkMid -ne $lnkBefore) { Fail "test install touched Desktop shortcut" }

# v5.3: /testdir missing value must fail (exit 2), never real install
$pBad = Start-Process $setupExe -ArgumentList @("/silent","/testdir") -Wait -PassThru
Log "testdirMissingExit=$($pBad.ExitCode)"
if ($pBad.ExitCode -eq 0) { Fail "testdir missing value should fail" }
# Test selftest isolated: data dir = test folder (fresh db, included voice).
Log "STEP4b test selftest isolated"
$bat = "$testDir\run-selftest.bat"
@"
@echo off
set JARVISNEW_DATA_DIR=$testDir
"$testDir\JarvisNew.exe" --selftest
exit /b %ERRORLEVEL%
"@ | Set-Content $bat
$task = "JarvisNewTestSelfTest"
Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue
$action = New-ScheduledTaskAction -Execute "cmd.exe" -Argument "/c `"$bat`"" -WorkingDirectory $testDir
$trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddSeconds(3)
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 6)
Register-ScheduledTask -TaskName $task -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName $task
# Wait for selftest.log verdict, not task result: trigger+manual start can
# report a refused second instance while the first run is still going.
$deadline = (Get-Date).AddMinutes(5)
do {
    Start-Sleep -Seconds 5
    $info = Get-ScheduledTaskInfo -TaskName $task
    $done = (Test-Path "$testDir\selftest.log") -and
        ((Get-Content "$testDir\selftest.log" -Raw) -match "SELFTEST (PASS|FAIL)")
} while (-not $done -and (Get-Date) -lt $deadline)
Log "testSelftestTaskResult=$($info.LastTaskResult) logDone=$done"
Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue
if (Test-Path "$testDir\selftest.log") {
    $st = Get-Content "$testDir\selftest.log" -Raw
    Log "testSelftest PASS=$(([regex]::Matches($st,'(?m)^PASS ')).Count) FAIL=$(([regex]::Matches($st,'(?m)^FAIL ')).Count)"
    Get-Content "$testDir\selftest.log" | Where-Object { $_ -match "SELFTEST|BENCH" } |
        ForEach-Object { Log "test: $_" }
    if ($st -notmatch "SELFTEST PASS") { Fail "test install selftest not PASS" }
} else { Fail "test selftest.log missing" }

# Test uninstall remove-all (only test folder).
Log "STEP4c test uninstall remove-all"
$uninst = "$testDir\Uninstall-JarvisNew.exe"
$p2 = Start-Process $uninst -ArgumentList @("/silent","/uninstall","/testdir",$testDir,"/removedata") -Wait -PassThru
Log "testUninstallExit=$($p2.ExitCode)"
$goneDeadline = (Get-Date).AddSeconds(40)
while ((Test-Path $testDir) -and (Get-Date) -lt $goneDeadline) { Start-Sleep -Seconds 2 }
Log "testFolderGone=$(-not (Test-Path $testDir))"
if (Test-Path $testDir) { Fail "test folder not removed by uninstaller" }
$testRegAfter = $null
try { $testRegAfter = (Get-ItemProperty "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\JarvisNewTestInstall" -ErrorAction Stop).DisplayVersion } catch { $testRegAfter = "(gone)" }
Log "testRegistryAfterUninstall=$testRegAfter"
if ($testRegAfter -ne "(gone)") { Fail "test registry entry not removed" }

# ---- 5) Downloads artifacts ----
Log "STEP5 Downloads artifacts"
$downloads = "$env:USERPROFILE\Downloads"
$dlExe = "$downloads\JarvisNew-Setup-v5.7.0.exe"
Copy-Item $setupExe $dlExe -Force
Log "downloadsExe=$dlExe MB=$([math]::Round((Get-Item $dlExe).Length/1MB,1)) sha256=$((Get-FileHash $dlExe).Hash)"
if ((Get-FileHash $dlExe).Hash -ne (Get-FileHash $setupExe).Hash) { Fail "downloads exe hash mismatch" }
if ((Get-Item $dlExe).VersionInfo.FileVersion -ne "5.7.0.0") { Fail "downloads exe version mismatch" }
$zipStage = "$build\zip-stage"
if (Test-Path $zipStage) { Remove-Item $zipStage -Recurse -Force }
New-Item -ItemType Directory -Force $zipStage | Out-Null
Copy-Item $setupExe "$zipStage\JarvisNew-Setup-v5.7.0.exe"
Copy-Item "$payload\INSTALL.txt" "$zipStage\README-INSTALL.txt"
$dlZip = "$downloads\JarvisNew-Setup-v5.7.0.zip"
if (Test-Path $dlZip) { Remove-Item $dlZip -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory($zipStage, $dlZip,
    [System.IO.Compression.CompressionLevel]::Fastest, $false)
Log "downloadsZip=$dlZip MB=$([math]::Round((Get-Item $dlZip).Length/1MB,1)) sha256=$((Get-FileHash $dlZip).Hash)"

# Final live checks
$proc = Get-Process JarvisNew -ErrorAction SilentlyContinue | Select-Object -First 1
Log "liveGuiAlive=$($null -ne $proc) title=$(if($proc){$proc.MainWindowTitle}) responding=$(if($proc){$proc.Responding})"
Log "liveDllVersion=$((Get-Item "$live\JarvisNew.dll").VersionInfo.FileVersion) liveExeVersion=$((Get-Item "$live\JarvisNew.exe").VersionInfo.FileVersion)"
$b2 = Get-CimInstance Win32_Battery
Log "batteryEnd=$($b2.EstimatedChargeRemaining) status=$($b2.BatteryStatus) freeGB=$([math]::Round((Get-PSDrive C).Free/1GB,1))"
Log "protoExists=$(Test-Path "$env:LOCALAPPDATA\JarvisNewPrototype\JarvisNewPrototype.exe") oldBackupExists=$(Test-Path 'C:\Users\devil\Jarvis-full-backup-2026-12-11\RESTORE.txt')"
try { Log "oldJarvisStatus=$((Invoke-WebRequest -UseBasicParsing http://127.0.0.1:8898/api/status -TimeoutSec 5).StatusCode)" }
catch { Log "oldJarvisStatus=fail (nothing old touched)" }

# ---- 5d) live Desktop + Start shortcuts get new icon, refresh cache ----
Log "STEP5d live shortcuts icon + cache refresh"
$shL = New-Object -ComObject WScript.Shell
foreach ($lnkPath in @("$env:USERPROFILE\Desktop\Jarvis New.lnk",
    "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Jarvis New.lnk")) {
    $dir = Split-Path $lnkPath; New-Item -ItemType Directory -Force $dir | Out-Null
    $l = $shL.CreateShortcut($lnkPath)
    $l.TargetPath = "$live\JarvisNew.exe"; $l.WorkingDirectory = $live
    $l.IconLocation = "$live\Assets\jarvis.ico,0"
    $l.Description = "Jarvis New hologram assistant v5.7.0.0"; $l.Save()
    Log "liveShortcut $lnkPath icon=$($l.IconLocation)"
}
try { Start-Process "$env:SystemRoot\System32\ie4uinit.exe" -ArgumentList "-show" -Wait -WindowStyle Hidden; Log "iconCacheRefresh=ie4uinit -show done" } catch { Log "iconCacheRefresh fail: $_" }

# ---- 6) leave open in WINDOW mode + screenshot proof ----
Log "STEP6 relaunch window mode"
Get-Process JarvisNew -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2
$wtask = "JarvisNewWindowLaunch"
Unregister-ScheduledTask -TaskName $wtask -Confirm:$false -ErrorAction SilentlyContinue
$waction = New-ScheduledTaskAction -Execute "$live\JarvisNew.exe" -Argument "--window" -WorkingDirectory $live
$wtrigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddSeconds(3)
$wsettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName $wtask -Action $waction -Trigger $wtrigger -Settings $wsettings -Force | Out-Null
Start-ScheduledTask -TaskName $wtask
Start-Sleep -Seconds 14
Unregister-ScheduledTask -TaskName $wtask -Confirm:$false -ErrorAction SilentlyContinue
$proc2 = Get-Process JarvisNew -ErrorAction SilentlyContinue | Select-Object -First 1
Log "windowGuiAlive=$($null -ne $proc2) title=$(if($proc2){$proc2.MainWindowTitle}) responding=$(if($proc2){$proc2.Responding})"
if ($null -eq $proc2) { Fail "final GUI not alive" }
if ((Get-Item "$live\JarvisNew.dll").VersionInfo.FileVersion -ne "5.7.0.0") { Fail "final live DLL not 5.7.0.0" }
Log "liveDllSha256=$((Get-FileHash "$live\JarvisNew.dll").Hash) publishDllSha256=$((Get-FileHash "$publish\JarvisNew.dll").Hash)"
if ((Get-FileHash "$live\JarvisNew.dll").Hash -ne (Get-FileHash "$publish\JarvisNew.dll").Hash) { Fail "live DLL hash != publish DLL hash" }
Get-Content "$live\jarvis.log" -Tail 20 -ErrorAction SilentlyContinue |
    Where-Object { $_ -match "windowMode|chatPanel|draw ok|heartbeat" } | ForEach-Object { Log "liveLog: $_" }
try {
    $ps = Get-Content "$live\production-settings.json" -Raw | ConvertFrom-Json
    Log "persisted StartFullScreen=$($ps.StartFullScreen) bounds=$($ps.WindowX),$($ps.WindowY) $($ps.WindowWidth)x$($ps.WindowHeight)"
} catch { Log "persisted settings read fail: $_" }
# Screenshot via interactive scheduled task (SSH session cannot capture).
try {
    $shot = "$build\window-shot.png"
    if (Test-Path $shot) { Remove-Item $shot -Force }
    $stask = "JarvisNewWindowShot"
    Unregister-ScheduledTask -TaskName $stask -Confirm:$false -ErrorAction SilentlyContinue
    $saction = New-ScheduledTaskAction -Execute "powershell.exe" -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$build\shot-window.ps1`""
    $strigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddSeconds(3)
    $ssettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    Register-ScheduledTask -TaskName $stask -Action $saction -Trigger $strigger -Settings $ssettings -Force | Out-Null
    Start-ScheduledTask -TaskName $stask
    $shotDeadline = (Get-Date).AddSeconds(40)
    while (-not (Test-Path $shot) -and (Get-Date) -lt $shotDeadline) { Start-Sleep -Seconds 2 }
    Unregister-ScheduledTask -TaskName $stask -Confirm:$false -ErrorAction SilentlyContinue
    if (Test-Path $shot) { Log "windowShot=$shot bytes=$((Get-Item $shot).Length)" }
    else { Log "windowShot fail: no file" }
} catch { Log "windowShot fail: $_" }
$b3 = Get-CimInstance Win32_Battery
Log "batteryFinal=$($b3.EstimatedChargeRemaining) status=$($b3.BatteryStatus)"
Log "V570 DONE"
