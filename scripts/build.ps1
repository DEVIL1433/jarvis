# v3.4.0 premium real-GLB car + installer pipeline (runs on the user laptop).
# 1) build-laptop.ps1: publish v3.4.0, deploy live with backup, selftest, GUI launch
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
$log = "$tools\v340.log"
"V340 START $(Get-Date -Format o)" | Set-Content $log
function Log($m) { $m | Add-Content $log; Write-Output $m }
function Fail($m) { Log "V340 FAIL: $m"; exit 1 }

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

# ---- 1) publish + deploy live + selftest + GUI (existing proven script) ----
Log "STEP1 build-laptop.ps1"
& powershell -NoProfile -ExecutionPolicy Bypass -File "$build\build-laptop.ps1"
$buildLog = Get-Content "$tools\build.log" -Raw
if ($buildLog -notmatch "BUILD DONE") { Fail "build-laptop did not finish" }
if ($buildLog -notmatch "SELFTEST PASS") { Fail "live selftest not PASS" }
if ($buildLog -notmatch "guiAlive=true") { Fail "live GUI not alive" }
if ($buildLog -notmatch "liveDllVersion=3.4.0.0") { Fail "live DLL not 3.4.0.0" }
$checks = ([regex]::Matches($buildLog, "(?m)^PASS ")).Count
$fails = ([regex]::Matches($buildLog, "(?m)^FAIL ")).Count
Log "liveSelftest PASS=$checks FAIL=$fails"
Get-Content "$live\selftest.log" | Where-Object { $_ -match "prod-|theme-|window-|chat-|route-|web-|webmodel-|engine-|fuzzy-|top5-|holo-|BRAIN|render-blue|render-orange|BENCH|SELFTEST" } |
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
Jarvis New v3.4.0.0
User-scope install to %LOCALAPPDATA%\JarvisNew. No admin needed.
Unsigned exe: Windows SmartScreen may warn (More info -> Run anyway).
Upgrade keeps data. Fresh backs data up inside the install folder first.
First run shows setup wizard. F11 / Alt+Enter = full screen / window mode.
Say Jarvis + command (wake word), Ctrl+Space show/hide, drop file/PDF/photo, what is on my screen, list objects (50). Car/BMW: real detailed model. Human/man/woman: normal shirt+pant person; man without shirt = athletic; soldier = soldier model. Unknown object: Jarvis searches web free model catalogs, downloads, adds to library (Settings Web models).
Uninstall: Uninstall-JarvisNew.exe (keep-data option default on).
"@ | Set-Content "$payload\INSTALL.txt"

# Personal-data scan: payload must contain no db/key/settings/logs/data dirs.
$forbidden = @()
Get-ChildItem $payload -Recurse -File | ForEach-Object {
    $rel = $_.FullName.Substring($payload.Length + 1)
    if ($_.Name -eq "jarvis.db" -or $_.Name -eq "brain-key.dpapi" -or
        $_.Name -like "*-settings.json" -or $_.Name -like "*.log" -or
        $_.Name -like "render-*.png" -or $_.Name -eq "voice-test.wav" -or
        $_.Name -like "*.bak-*" -or $rel -like "skills\*" -or
        $rel -like "plugins\*" -or $rel -like "models\*" -or
        $rel -like "captures\*") { $forbidden += $rel }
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

$stub = "$build\JarvisNew-Setup-v3.4.0-stub.exe"
& $csc /nologo /target:winexe /platform:x64 /optimize+ "/win32icon:$build\src\Jarvis.App\Assets\jarvis.ico" $refs `
    "/out:$stub" "$build\installer\JarvisNewSetup.cs" >> $log 2>&1
if ($LASTEXITCODE -ne 0) { Fail "installer stub compile failed" }
$setupExe = "$build\JarvisNew-Setup-v3.4.0.exe"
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
if ($testReg -ne "3.4.0.0") { Fail "test registry entry wrong" }
$realRegMid = $null
try { $realRegMid = (Get-ItemProperty "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\JarvisNew" -ErrorAction Stop).DisplayVersion } catch { $realRegMid = "(none)" }
Log "realUninstallRegAfterTest=$realRegMid (before=$realRegBefore)"
if ($realRegMid -ne $realRegBefore) { Fail "test install touched real registry entry" }
$lnkMid = if (Test-Path $desktopLnk) { (Get-FileHash $desktopLnk).Hash } else { "(none)" }
Log "desktopShortcutUnchanged=$($lnkMid -eq $lnkBefore)"
if ($lnkMid -ne $lnkBefore) { Fail "test install touched Desktop shortcut" }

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
$dlExe = "$downloads\JarvisNew-Setup-v3.4.0.exe"
Copy-Item $setupExe $dlExe -Force
Log "downloadsExe=$dlExe MB=$([math]::Round((Get-Item $dlExe).Length/1MB,1)) sha256=$((Get-FileHash $dlExe).Hash)"
$zipStage = "$build\zip-stage"
if (Test-Path $zipStage) { Remove-Item $zipStage -Recurse -Force }
New-Item -ItemType Directory -Force $zipStage | Out-Null
Copy-Item $setupExe "$zipStage\JarvisNew-Setup-v3.4.0.exe"
Copy-Item "$payload\INSTALL.txt" "$zipStage\README-INSTALL.txt"
$dlZip = "$downloads\JarvisNew-Setup-v3.4.0.zip"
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
Log "protoExists=$(Test-Path "$env:LOCALAPPDATA\JarvisNewPrototype\JarvisNewPrototype.exe") oldBackupExists=$(Test-Path '$env:USERPROFILE\Jarvis-backup\RESTORE.txt')"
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
    $l.Description = "Jarvis New hologram assistant v3.4.0.0"; $l.Save()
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
Log "V340 DONE"
