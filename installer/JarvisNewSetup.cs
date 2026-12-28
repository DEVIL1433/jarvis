// Jarvis Setup v5.9.2.0 — GUI installer + uninstaller (same source).
// Clean Dark Pro style, orange accent. User-scope only, NO admin:
// installs to %LOCALAPPDATA%\JarvisNew, Desktop + Start Menu shortcuts,
// HKCU uninstall registry entry. Upgrade keeps all user data (database,
// settings, AI provider keys, voice, models, skills, plugins) because data
// files are never in the payload. Fresh moves data to a backup folder
// inside the install dir first. Unsigned: Windows SmartScreen will warn.
//
// Payload: zip appended to this exe + 24-byte footer
// (Int64 payload length + 16-byte magic "JARVISNWPAYLOAD1").
// The uninstaller in the payload is this same source compiled without
// payload (small), named Uninstall-JarvisNew.exe.
//
// Test mode: /silent /testdir %LOCALAPPDATA%\JarvisNewTestInstall
//   - shortcuts go to <testdir>\_shortcuts (real shortcuts untouched)
//   - registry key is JarvisNewTestInstall (real entry untouched)
//   - running live JarvisNew is never closed (different folder)
// Compiled with .NET Framework csc (C# 7.3 compatible), WinForms.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Jarvis Setup")]
[assembly: AssemblyProduct("Jarvis")]
[assembly: AssemblyCompany("xdynamo25")]
[assembly: AssemblyVersion("5.9.2.0")]
[assembly: AssemblyFileVersion("5.9.2.0")]

namespace JarvisNewSetup
{
    static class Program
    {
        public const string Version = "5.9.2.0";
        public const string Magic = "JARVISNWPAYLOAD1"; // 16 bytes
        public static readonly Color Bg = Color.FromArgb(17, 17, 19);
        public static readonly Color Panel = Color.FromArgb(28, 28, 32);
        public static readonly Color Orange = Color.FromArgb(45, 175, 255);
        public static readonly Color TextMain = Color.FromArgb(232, 244, 252);
        public static readonly Color TextDim = Color.FromArgb(165, 190, 210);
        public static Icon AppIcon()
        {
            try { return Icon.ExtractAssociatedIcon(
                Process.GetCurrentProcess().MainModule.FileName); }
            catch { return null; }
        }

        [STAThread]
        static int Main(string[] args)
        {
            var opt = Options.Parse(args);
            if (opt.ParseError != null)
            {
                if (!opt.Silent)
                    MessageBox.Show("Jarvis Setup: " + opt.ParseError,
                        "Jarvis Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }
            string exeName = Path.GetFileNameWithoutExtension(
                Process.GetCurrentProcess().MainModule.FileName) ?? "";
            bool uninstallMode = opt.Uninstall ||
                exeName.IndexOf("Uninstall", StringComparison.OrdinalIgnoreCase) >= 0;
            try
            {
                if (opt.Silent)
                {
                    var log = new InstallLog(opt.TargetDir);
                    bool ok = uninstallMode
                        ? Installer.Uninstall(opt, log, null)
                        : Installer.Install(opt, log, null);
                    log.Line(ok ? "RESULT: PASS" : "RESULT: FAIL");
                    log.Save();
                    return ok ? 0 : 1;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Form form = uninstallMode
                    ? (Form)new UninstallForm(opt)
                    : new InstallForm(opt);
                Application.Run(form);
                // v5.8.2: real exit code (0 = success/cancel-clean,
                // 1 = failed) so Windows PCA / callers see success.
                var uf = form as UninstallForm;
                return uf != null ? uf.ExitCode : 0;
            }
            catch (Exception ex)
            {
                if (!opt.Silent)
                    MessageBox.Show("Jarvis Setup failed:\n" + ex.Message,
                        "Jarvis Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }

    sealed class Options
    {
        public bool Silent, Fresh, Uninstall, KeepData = true, Launch, NoShortcuts;
        public bool AutoBrain = true; // one install consent: free local brain auto setup
        public string TestDir;
        public string ParseError;
        public string TargetDir
        {
            get
            {
                if (!string.IsNullOrEmpty(TestDir)) return Path.GetFullPath(TestDir);
                // Uninstaller run from install dir: target is its own folder
                // when that folder looks like a JarvisNew install.
                string selfDir = Path.GetDirectoryName(
                    Process.GetCurrentProcess().MainModule.FileName);
                string exeName = Path.GetFileNameWithoutExtension(
                    Process.GetCurrentProcess().MainModule.FileName) ?? "";
                if (exeName.IndexOf("Uninstall", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    Installer.IsJarvisNewFolder(selfDir))
                    return selfDir;
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "JarvisNew");
            }
        }
        public bool TestMode { get { return !string.IsNullOrEmpty(TestDir); } }

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "/silent" || a == "-silent" || a == "/s") o.Silent = true;
                else if (a == "/fresh") o.Fresh = true;
                else if (a == "/upgrade") o.Fresh = false;
                else if (a == "/uninstall") o.Uninstall = true;
                else if (a == "/noautobrain") o.AutoBrain = false;
                else if (a == "/keepdata") o.KeepData = true;
                else if (a == "/removedata" || a == "/removeall") o.KeepData = false;
                else if (a == "/launch") o.Launch = true;
                else if (a == "/no-shortcuts") o.NoShortcuts = true;
                else if (a == "/testdir" || a == "/dir")
                {
                    // v5.3: missing value must FAIL, never silently
                    // fall back to the real install folder.
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("/"))
                        o.ParseError = a + " needs a folder path value";
                    else o.TestDir = args[++i];
                }
            }
            return o;
        }
    }

    sealed class InstallLog
    {
        readonly List<string> _lines = new List<string>();
        readonly string _target;
        public Action<string> OnLine;
        public InstallLog(string target) { _target = target; }
        public void Line(string s)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + " " + s;
            _lines.Add(line);
            if (OnLine != null) OnLine(line);
        }
        public string Text { get { return string.Join("\r\n", _lines.ToArray()); } }
        public void Save()
        {
            try
            {
                Directory.CreateDirectory(_target);
                File.AppendAllText(Path.Combine(_target, "install.log"),
                    "=== Jarvis Setup v" + Program.Version + " " +
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===\r\n" +
                    Text + "\r\n");
            }
            catch { }
        }
    }

    static class Installer
    {
        static readonly string[] DataItems =
        {
            "jarvis.db", "brain-settings.json", "brain-key.dpapi",
            "brain-key-openai.dpapi", "brain-key-claude.dpapi",
            "brain-key-groq.dpapi", "brain-key-openrouter.dpapi",
            "brain-key-deepseek.dpapi", "brain-key-mistral.dpapi",
            "brain-key-custom.dpapi", "brain-setup.json",
            "voice-settings.json", "tool-settings.json", "hologram-settings.json",
            "agent-settings.json", "cyber-settings.json", "production-settings.json",
            "skills", "plugins", "models", "captures",
            // v4.7 M10: every settings/state/secret file is user data
            "assistant-settings.json", "v42-settings.json", "web-settings.json",
            "reasoning-cache.json", "answer-cache.json", "skills-store-state.json",
            "assistant10.json", "dictation-dictionary.json", "dictation-history.json",
            "monitor-settings.json", "rag-index.json", "voice-id-profile.json",
            "router-telemetry.json", "jarvis.log", "selftest.log",
            // v5.3 audit: training/brain state was lost on fresh/uninstall
            "training", "brain5", "safemode.flag", "crash.log",
            "jarvis.db-wal", "jarvis.db-shm", "jarvis.db-journal",
            "install.log", "install-info.txt"
        };
        // Patterns: secret-*.dpapi, brain-key*.dpapi, *-settings.json
        static bool IsDataItem(string name)
        {
            foreach (string item in DataItems)
                if (string.Equals(item, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            string n = name.ToLowerInvariant();
            return (n.StartsWith("secret-") && n.EndsWith(".dpapi")) ||
                   (n.StartsWith("brain-key") && n.EndsWith(".dpapi")) ||
                   n.EndsWith("-settings.json") || n.EndsWith(".dpapi") ||
                   n.StartsWith("backup-before-fresh-") ||
                   n == "training" || n == "brain5" ||
                   n == "safemode.flag" || n == "crash.log" ||
                   n.StartsWith("jarvis.db-") || n.EndsWith(".log");
        }

        public static bool IsJarvisNewFolder(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            string name = new DirectoryInfo(dir).Name;
            string local = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
            // Folder must be JarvisNew* under LocalAppData. This can never
            // match old Jarvis (%LOCALAPPDATA%\Jarvis).
            string localFull = Path.GetFullPath(local).TrimEnd('\\') + "\\";
            return name.StartsWith("JarvisNew", StringComparison.OrdinalIgnoreCase) &&
                   Path.GetFullPath(dir).StartsWith(localFull,
                       StringComparison.OrdinalIgnoreCase);
        }

        static bool CheckSystem(string target, InstallLog log)
        {
            bool ok = true;
            int build = 0;
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    int.TryParse(Convert.ToString(k.GetValue("CurrentBuild")), out build);
            }
            catch { }
            log.Line("Windows build=" + build + " (need 17763+, Windows 10 1809+/11)");
            if (build > 0 && build < 17763) { log.Line("FAIL: Windows too old, need build 17763+"); ok = false; }
            if (build == 0) { log.Line("FAIL: could not read Windows build"); ok = false; }
            log.Line("64-bit Windows=" + Environment.Is64BitOperatingSystem +
                     " 64-bit process=" + Environment.Is64BitProcess);
            if (!Environment.Is64BitOperatingSystem || !Environment.Is64BitProcess)
            { log.Line("FAIL: need 64-bit Windows (x64)"); ok = false; }
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(target));
                long freeMb = drive.AvailableFreeSpace / (1024 * 1024);
                log.Line("Free disk=" + freeMb + " MB (need about 900 MB)");
                if (freeMb < 900) { log.Line("FAIL: not enough free disk"); ok = false; }
            }
            catch (Exception ex) { log.Line("Disk check skipped: " + ex.Message); }
            log.Line("Admin rights: not needed (user-scope install)");
            return ok;
        }

        // Payload zip appended to this exe; returns temp zip path or null.
        static string ExtractPayloadToTemp(InstallLog log, out long payloadBytes)
        {
            payloadBytes = 0;
            string self = Process.GetCurrentProcess().MainModule.FileName;
            using (var fs = new FileStream(self, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (fs.Length < 24) { log.Line("FAIL: installer file too small, no payload"); return null; }
                fs.Seek(-24, SeekOrigin.End);
                var footer = new byte[24];
                fs.Read(footer, 0, 24);
                long len = BitConverter.ToInt64(footer, 0);
                string magic = Encoding.ASCII.GetString(footer, 8, 16);
                if (magic != Program.Magic || len <= 0 || len > fs.Length - 24)
                { log.Line("FAIL: no payload in this exe (magic/length check)"); return null; }
                payloadBytes = len;
                log.Line("Payload zip=" + (len / (1024 * 1024)) + " MB");
                string tmp = Path.Combine(Path.GetTempPath(),
                    "jarvisnew-payload-" + Guid.NewGuid().ToString("N") + ".zip");
                fs.Seek(fs.Length - 24 - len, SeekOrigin.Begin);
                using (var outFs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                {
                    var buf = new byte[1024 * 256];
                    long left = len;
                    while (left > 0)
                    {
                        int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left));
                        if (n <= 0) break;
                        outFs.Write(buf, 0, n);
                        left -= n;
                    }
                }
                return tmp;
            }
        }

        static void CloseRunningFrom(string target, InstallLog log)
        {
            foreach (var p in Process.GetProcessesByName("JarvisNew"))
            {
                try
                {
                    string path = p.MainModule.FileName;
                    if (path != null && Path.GetFullPath(path).StartsWith(
                            Path.GetFullPath(target).TrimEnd('\\') + "\\",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        log.Line("Closing running Jarvis from target folder (pid " + p.Id + ")");
                        // v5.3 graceful first so DB/settings flush.
                        bool graceful = false;
                        try { graceful = p.CloseMainWindow(); } catch { }
                        if (graceful) p.WaitForExit(8000);
                        if (!p.HasExited)
                        {
                            log.Line("Graceful close timed out, force closing pid " + p.Id);
                            p.Kill();
                            p.WaitForExit(5000);
                        }
                        else log.Line("Closed gracefully pid " + p.Id);
                    }
                    else log.Line("Jarvis running from another folder: left alone");
                }
                catch { }
            }
        }

        static void FreshBackupData(string target, InstallLog log)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string backup = Path.Combine(target, "backup-before-fresh-" + stamp);
            bool any = false;
            var items = new List<string>(DataItems);
            try
            {
                foreach (string f in Directory.GetFiles(target))
                {
                    string n = Path.GetFileName(f);
                    if (IsDataItem(n) && !items.Contains(n)) items.Add(n);
                }
                foreach (string d in Directory.GetDirectories(target))
                {
                    string n = Path.GetFileName(d);
                    if (IsDataItem(n) && !items.Contains(n)) items.Add(n);
                }
            }
            catch { }
            foreach (string item in items)
            {
                if (item.StartsWith("backup-before-fresh-",
                        StringComparison.OrdinalIgnoreCase)) continue;
                string src = Path.Combine(target, item);
                if (!File.Exists(src) && !Directory.Exists(src)) continue;
                Directory.CreateDirectory(backup);
                string dst = Path.Combine(backup, item);
                if (Directory.Exists(src)) Directory.Move(src, dst);
                else File.Move(src, dst);
                log.Line("Fresh: moved " + item + " to backup folder");
                any = true;
            }
            log.Line(any ? "Fresh backup kept at " + backup
                         : "Fresh: no old data found, nothing to back up");
        }

        static void CreateShortcut(string lnkPath, string targetExe, string workDir)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(lnkPath));
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(shellType);
            object link = shellType.InvokeMember("CreateShortcut",
                BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
            Type linkType = link.GetType();
            linkType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, link,
                new object[] { targetExe });
            linkType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link,
                new object[] { workDir });
            linkType.InvokeMember("Description", BindingFlags.SetProperty, null, link,
                new object[] { "Jarvis hologram assistant v" + Program.Version });
            string ico = Path.Combine(workDir, "Assets", "jarvis.ico");
            linkType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, link,
                new object[] { (File.Exists(ico) ? ico : targetExe) + ",0" });
            linkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
        }

        static string RegistryKeyName(Options opt)
        {
            // Test installs get their own uninstall entry; real one untouched.
            return opt.TestMode
                ? new DirectoryInfo(opt.TargetDir).Name
                : "JarvisNew";
        }

        public static bool Install(Options opt, InstallLog log, Action<int> progress)
        {
            string target = opt.TargetDir;
            log.Line("Install target=" + target + (opt.TestMode ? " (TEST MODE)" : ""));
            log.Line(opt.Fresh ? "Mode=Fresh (data backed up first)"
                               : "Mode=Upgrade (data kept)");
            if (!IsJarvisNewFolder(target))
            { log.Line("FAIL: target must be a JarvisNew folder under LocalAppData"); return false; }
            if (!CheckSystem(target, log)) return false;
            // v5.3 block downgrade: newer installed version stays.
            try
            {
                string existingExe = Path.Combine(target, "JarvisNew.exe");
                string existingVer = File.Exists(existingExe)
                    ? FileVersionInfo.GetVersionInfo(existingExe).FileVersion : null;
                Version curV, newV;
                if (existingVer != null &&
                    Version.TryParse(existingVer, out curV) &&
                    Version.TryParse(Program.Version, out newV) && curV > newV)
                {
                    log.Line("FAIL: downgrade blocked, installed v" + existingVer +
                             " is newer than setup v" + Program.Version);
                    return false;
                }
                if (existingVer != null)
                    log.Line("Existing version=" + existingVer + " setup=" + Program.Version);
            }
            catch (Exception ex) { log.Line("Existing version check skipped: " + ex.Message); }

            long payloadBytes;
            string payloadZip = ExtractPayloadToTemp(log, out payloadBytes);
            if (payloadZip == null) return false;
            try
            {
                CloseRunningFrom(target, log);
                Directory.CreateDirectory(target);
                if (opt.Fresh) FreshBackupData(target, log);

                int files = 0; long bytes = 0;
                var seenEntries = new HashSet<string>();
                // H5 zip-slip: trailing-separator prefix, caps, reparse reject.
                string targetFull = Path.GetFullPath(target).TrimEnd('\\') + "\\";
                using (var zip = ZipFile.OpenRead(payloadZip))
                {
                    int total = zip.Entries.Count;
                    log.Line("Payload files=" + total);
                    if (total > 20000)
                    { log.Line("FAIL: payload too many files"); return false; }
                    foreach (var entry in zip.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name)) continue;
                        string rel = entry.FullName.Replace('/', '\\');
                        if (Path.IsPathRooted(rel) || rel.Contains(":") ||
                            rel.StartsWith("\\"))
                        { log.Line("FAIL: unsafe payload path " + entry.FullName); return false; }
                        string dest = Path.GetFullPath(Path.Combine(target, rel));
                        if (!dest.StartsWith(targetFull,
                                StringComparison.OrdinalIgnoreCase))
                        { log.Line("FAIL: unsafe payload path " + entry.FullName); return false; }
                        if (entry.Length > 1073741824L || bytes + entry.Length > 2147483648L)
                        { log.Line("FAIL: payload size cap"); return false; }
                        // Reject reparse points (junction/symlink) anywhere
                        // on the existing path below target.
                        string parent = Path.GetDirectoryName(dest);
                        bool reparse = false;
                        for (string cur = parent;
                             cur != null && cur.Length >= targetFull.Length - 1;
                             cur = Path.GetDirectoryName(cur))
                        {
                            if (Directory.Exists(cur) &&
                                (File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                            { reparse = true; break; }
                            if (string.Equals(cur.TrimEnd('\\') + "\\", targetFull,
                                    StringComparison.OrdinalIgnoreCase)) break;
                        }
                        if (reparse || (File.Exists(dest) &&
                            (File.GetAttributes(dest) & FileAttributes.ReparsePoint) != 0))
                        { log.Line("FAIL: reparse point in payload path " + entry.FullName); return false; }
                        // v5.3 payload must never carry personal data.
                        string topSeg = rel.Split('\\')[0];
                        if (entry.Name.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
                            entry.Name.EndsWith(".dpapi", StringComparison.OrdinalIgnoreCase) ||
                            topSeg.Equals("training", StringComparison.OrdinalIgnoreCase) ||
                            topSeg.Equals("brain5", StringComparison.OrdinalIgnoreCase) ||
                            topSeg.Equals("skills", StringComparison.OrdinalIgnoreCase) ||
                            topSeg.Equals("plugins", StringComparison.OrdinalIgnoreCase) ||
                            topSeg.Equals("captures", StringComparison.OrdinalIgnoreCase) ||
                            topSeg.StartsWith("backup-before-fresh-",
                                StringComparison.OrdinalIgnoreCase) ||
                            IsDataItem(entry.Name))
                        { log.Line("FAIL: personal data in payload " + entry.FullName); return false; }
                        if (!seenEntries.Add(rel.ToLowerInvariant()))
                        { log.Line("FAIL: duplicate payload entry " + entry.FullName); return false; }
                        Directory.CreateDirectory(parent);
                        entry.ExtractToFile(dest, true);
                        files++; bytes += entry.Length;
                        if (progress != null && total > 0)
                            progress((int)(files * 100L / total));
                    }
                }
                log.Line("Extracted files=" + files + " sizeMB=" + (bytes / (1024 * 1024)));

                // v5.3 verify BEFORE shortcuts/registry: a bad payload
                // must not leave shortcuts/registry pointing at it.
                // Verify
                string exePath = Path.Combine(target, "JarvisNew.exe");
                if (!File.Exists(exePath)) { log.Line("FAIL: JarvisNew.exe missing after extract"); return false; }
                string fv = FileVersionInfo.GetVersionInfo(exePath).FileVersion ?? "";
                log.Line("JarvisNew.exe FileVersion=" + fv);
                if (fv != Program.Version) { log.Line("FAIL: version mismatch"); return false; }
                foreach (string must in new[]
                    { "JarvisNew.dll", "JarvisNew.pri", "resources.pri",
                      "Uninstall-JarvisNew.exe",
                      @"voice\ggml-base.en.bin", @"voice\piper\piper.exe" })
                {
                    bool exists = File.Exists(Path.Combine(target, must));
                    log.Line("Check " + must + "=" + exists);
                    if (!exists) { log.Line("FAIL: missing " + must); return false; }
                }

                // Shortcuts (test mode: inside test folder only)
                if (!opt.NoShortcuts)
                {
                    string exe = Path.Combine(target, "JarvisNew.exe");
                    if (opt.TestMode)
                    {
                        string dir = Path.Combine(target, "_shortcuts");
                        CreateShortcut(Path.Combine(dir, "Jarvis.lnk"), exe, target);
                        CreateShortcut(Path.Combine(dir, "StartMenu-Jarvis.lnk"), exe, target);
                        log.Line("Shortcuts (test): " + dir + " (real Desktop/Start untouched)");
                    }
                    else
                    {
                        string desktop = Environment.GetFolderPath(
                            Environment.SpecialFolder.DesktopDirectory);
                        string startMenu = Path.Combine(Environment.GetFolderPath(
                            Environment.SpecialFolder.StartMenu), "Programs");
                        CreateShortcut(Path.Combine(desktop, "Jarvis.lnk"), exe, target);
                        CreateShortcut(Path.Combine(startMenu, "Jarvis.lnk"), exe, target);
                        log.Line("Shortcuts: Desktop + Start Menu 'Jarvis'");
                    }
                }
                else log.Line("Shortcuts skipped (/no-shortcuts)");

                // HKCU uninstall entry (user scope, no admin)
                string keyName = RegistryKeyName(opt);
                using (var k = Registry.CurrentUser.CreateSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + keyName))
                {
                    k.SetValue("DisplayName", opt.TestMode
                        ? "Jarvis (test install)" : "Jarvis");
                    k.SetValue("DisplayVersion", Program.Version);
                    k.SetValue("Publisher", "xdynamo25"); // dynamo order 28 Dec: exact publisher name
                    k.SetValue("InstallLocation", target);
                    k.SetValue("UninstallString", "\"" +
                        Path.Combine(target, "Uninstall-JarvisNew.exe") + "\" /uninstall" +
                        (opt.TestMode ? " /testdir \"" + target + "\"" : ""));
                    k.SetValue("DisplayIcon", Path.Combine(target, "Assets", "jarvis.ico") + ",0");
                    k.SetValue("EstimatedSize", (int)(bytes / 1024), RegistryValueKind.DWord);
                    k.SetValue("QuietUninstallString", "\"" +
                        Path.Combine(target, "Uninstall-JarvisNew.exe") +
                        "\" /uninstall /silent" +
                        (opt.TestMode ? " /testdir \"" + target + "\"" : ""));
                    k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                }
                log.Line("Registry uninstall entry HKCU ...\\Uninstall\\" + keyName);
                // v5.8.2 one-consent auto local brain: app reads this
                // on first run and sets up Ollama+model automatically.
                string consent = Path.Combine(target, "brain-auto-consent.txt");
                if (opt.AutoBrain)
                    File.WriteAllText(consent,
                        "auto local brain setup approved at install " +
                        DateTime.Now.ToString("o"));
                else if (File.Exists(consent)) File.Delete(consent);
                log.Line("Auto local brain consent: " + opt.AutoBrain);

                File.WriteAllText(Path.Combine(target, "install-info.txt"),
                    "Jarvis v" + Program.Version + "\r\nInstalled " +
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n" +
                    "User-scope install, no admin. Unsigned exe: SmartScreen may warn.\r\n" +
                    "Upgrade keeps data. Uninstall: Uninstall-JarvisNew.exe\r\n");

                log.Line("Data kept: database/settings/key/voice/models/skills/plugins " +
                         "(payload contains no personal data)");
                if (opt.Launch && !opt.Silent)
                {
                    Process.Start(new ProcessStartInfo(exePath)
                        { WorkingDirectory = target, UseShellExecute = true });
                    log.Line("Launched Jarvis");
                }
                if (progress != null) progress(100);
                return true;
            }
            catch (Exception ex)
            {
                log.Line("FAIL: " + ex.Message);
                return false;
            }
            finally
            {
                try { if (payloadZip != null && File.Exists(payloadZip)) File.Delete(payloadZip); }
                catch { }
            }
        }

        public static bool Uninstall(Options opt, InstallLog log, Action<int> progress)
        {
            string target = opt.TargetDir;
            log.Line("Uninstall target=" + target + (opt.TestMode ? " (TEST MODE)" : ""));
            log.Line(opt.KeepData ? "Keep user data" : "Remove ALL data");
            if (!IsJarvisNewFolder(target))
            { log.Line("FAIL: refusing, target is not a JarvisNew folder under LocalAppData"); return false; }
            if (!Directory.Exists(target))
            { log.Line("FAIL: folder not found"); return false; }
            try
            {
                CloseRunningFrom(target, log);
                // Shortcuts
                if (opt.TestMode)
                {
                    string dir = Path.Combine(target, "_shortcuts");
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    log.Line("Removed test shortcuts");
                }
                else
                {
                    string desktop = Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.DesktopDirectory), "Jarvis.lnk");
                    string start = Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.StartMenu), "Programs", "Jarvis.lnk");
                    if (File.Exists(desktop)) File.Delete(desktop);
                    if (File.Exists(start)) File.Delete(start);
                    string oldDesktop = Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.DesktopDirectory), "Jarvis New.lnk");
                    string oldStart = Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.StartMenu), "Programs", "Jarvis New.lnk");
                    if (File.Exists(oldDesktop)) File.Delete(oldDesktop);
                    if (File.Exists(oldStart)) File.Delete(oldStart);
                    log.Line("Removed Desktop + Start Menu shortcuts");
                }
                // Registry: uninstall entry + autostart only if it points here
                string keyName = RegistryKeyName(opt);
                Registry.CurrentUser.DeleteSubKeyTree(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + keyName, false);
                // v5.8.2 verify entry really gone (PCA popup fix):
                // Windows shows "might not have uninstalled
                // correctly" when the entry survives the process.
                using (var check = Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + keyName))
                {
                    if (check != null)
                    {
                        log.Line("FAIL: registry uninstall entry still present");
                        return false;
                    }
                }
                log.Line("Removed registry uninstall entry " + keyName + " (verified gone)");
                using (var run = Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    string val = run != null ? run.GetValue("JarvisNew") as string : null;
                    // v5.3 exact path only (substring matched test folders)
                    string expectedAuto = "\"" + Path.Combine(target, "JarvisNew.exe") + "\"";
                    if (val != null && string.Equals(val.Trim(), expectedAuto,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        run.DeleteValue("JarvisNew", false);
                        log.Line("Removed autostart (pointed to this folder)");
                    }
                }
                // Delete files (keep data items if requested; keep self for now)
                string self = Process.GetCurrentProcess().MainModule.FileName;
                var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (opt.KeepData)
                    foreach (string item in DataItems) keep.Add(item);
                int deleted = 0;
                foreach (string entry in Directory.GetFileSystemEntries(target))
                {
                    string name = Path.GetFileName(entry);
                    if (keep.Contains(name) || (opt.KeepData && IsDataItem(name)))
                    { log.Line("Kept data: " + name); continue; }
                    if (string.Equals(Path.GetFullPath(entry), Path.GetFullPath(self),
                            StringComparison.OrdinalIgnoreCase)) continue;
                    if (Directory.Exists(entry)) Directory.Delete(entry, true);
                    else File.Delete(entry);
                    deleted++;
                }
                log.Line("Deleted entries=" + deleted);
                if (progress != null) progress(90);
                // Self-delete via delayed batch (uninstaller cannot delete itself)
                string batch = Path.Combine(Path.GetTempPath(),
                    "jarvisnew-uninstall-" + Guid.NewGuid().ToString("N") + ".bat");
                string script;
                if (opt.KeepData)
                    script = "@echo off\r\nping 127.0.0.1 -n 3 >nul\r\n" +
                             "del /f /q \"" + self + "\"\r\ndel /f /q \"%~f0\"\r\n";
                else
                    script = "@echo off\r\nping 127.0.0.1 -n 3 >nul\r\n" +
                             "rmdir /s /q \"" + target + "\"\r\ndel /f /q \"%~f0\"\r\n";
                File.WriteAllText(batch, script);
                Process.Start(new ProcessStartInfo("cmd.exe", "/c \"" + batch + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                log.Line(opt.KeepData
                    ? "Uninstaller will remove itself; data kept in " + target
                    : "Folder will be removed: " + target);
                if (progress != null) progress(100);
                return true;
            }
            catch (Exception ex)
            {
                log.Line("FAIL: " + ex.Message);
                return false;
            }
        }
    }

    // ---------- GUI: Clean Dark Pro, orange accent ----------
    sealed class InstallForm : Form
    {
        readonly Options _opt;
        readonly RadioButton _upgrade, _fresh;
        readonly CheckBox _shortcuts, _launch, _autoBrain;
        readonly ProgressBar _progress;
        readonly TextBox _logBox;
        readonly Label _result;
        readonly Button _installBtn;
        readonly Button _closeBtn;
        bool _busy;

        public InstallForm(Options opt)
        {
            _opt = opt;
            Text = "Jarvis Setup v" + Program.Version;
            Icon = Program.AppIcon();
            Width = 720; Height = 620;
            BackColor = Program.Bg; ForeColor = Program.TextMain;
            Font = new Font("Segoe UI", 10f);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;

            var title = new Label
            {
                Text = "JARVIS", Font = new Font("Segoe UI Semibold", 26f),
                ForeColor = Program.Orange, Left = 28, Top = 18, Width = 500, Height = 44
            };
            var sub = new Label
            {
                Text = "Hologram assistant v" + Program.Version +
                       "  •  user install, no admin  •  unsigned (SmartScreen may warn)",
                ForeColor = Program.TextDim, Left = 30, Top = 64, Width = 640, Height = 22
            };
            var targetLabel = new Label
            {
                Text = "Install to: " + opt.TargetDir,
                ForeColor = Program.TextMain, Left = 30, Top = 94, Width = 640, Height = 22
            };
            _upgrade = new RadioButton
            {
                Text = "Upgrade — keep my data (database, settings, key, voice, models, skills)",
                Checked = !opt.Fresh, Left = 30, Top = 126, Width = 640,
                ForeColor = Program.TextMain
            };
            _fresh = new RadioButton
            {
                Text = "Fresh — back up old data into the install folder first, then start clean",
                Checked = opt.Fresh, Left = 30, Top = 154, Width = 640,
                ForeColor = Program.TextMain
            };
            _shortcuts = new CheckBox
            {
                Text = "Desktop + Start Menu shortcuts", Checked = !opt.NoShortcuts,
                Left = 30, Top = 188, Width = 400, ForeColor = Program.TextMain
            };
            _launch = new CheckBox
            {
                Text = "Launch Jarvis after install", Checked = opt.Launch,
                Left = 30, Top = 214, Width = 400, ForeColor = Program.TextMain
            };
            _autoBrain = new CheckBox
            {
                Text = "Set up free local AI brain automatically (Ollama + best free model for this PC, no account needed)",
                Checked = opt.AutoBrain, Left = 30, Top = 240, Width = 640,
                ForeColor = Program.TextMain
            };
            _progress = new ProgressBar
            {
                Left = 30, Top = 272, Width = 640, Height = 18, Minimum = 0, Maximum = 100
            };
            _logBox = new TextBox
            {
                Left = 30, Top = 298, Width = 640, Height = 198, Multiline = true,
                ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                BackColor = Program.Panel, ForeColor = Program.TextMain,
                Font = new Font("Consolas", 9f)
            };
            DoubleBuffered = true;
            _result = new Label
            {
                Text = "", Left = 30, Top = 506, Width = 430, Height = 26,
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI Semibold", 12f), ForeColor = Program.Orange
            };
            _installBtn = new Button
            {
                Text = "Install", Left = 470, Top = 500, Width = 120, Height = 38,
                BackColor = Program.Orange, ForeColor = Color.Black,
                FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI Semibold", 11f)
            };
            _installBtn.Click += OnInstall;
            _closeBtn = new Button
            {
                Text = "Close", Left = 600, Top = 500, Width = 90, Height = 38,
                BackColor = Program.Panel, ForeColor = Program.TextMain,
                FlatStyle = FlatStyle.Flat
            };
            _closeBtn.Click += delegate { if (!_busy) Close(); };
            FormClosing += delegate(object s, FormClosingEventArgs e)
            { if (_busy) e.Cancel = true; };
            var closeBtn = _closeBtn;
            Controls.AddRange(new Control[]
                { title, sub, targetLabel, _upgrade, _fresh, _shortcuts, _launch, _autoBrain,
                  _progress, _logBox, _result, _installBtn, closeBtn });
            _installBtn.BringToFront(); closeBtn.BringToFront();
            Invalidate(true); Update();
        }

        void OnInstall(object sender, EventArgs e)
        {
            if (_busy) return;
            _busy = true;
            _installBtn.Enabled = false;
            _closeBtn.Enabled = false;
            _upgrade.Enabled = _fresh.Enabled = false;
            _shortcuts.Enabled = _launch.Enabled = false;
            _opt.Fresh = _fresh.Checked;
            _opt.NoShortcuts = !_shortcuts.Checked;
            _opt.Launch = _launch.Checked;
            _opt.AutoBrain = _autoBrain.Checked;
            var log = new InstallLog(_opt.TargetDir);
            log.OnLine = delegate(string line)
            {
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        _logBox.AppendText(line + "\r\n");
                    });
                } catch { }
            };
            var thread = new Thread(delegate()
            {
                bool ok = Installer.Install(_opt, log, delegate(int pct)
                {
                    BeginInvoke((Action)delegate { _progress.Value = Math.Max(0, Math.Min(100, pct)); });
                });
                log.Line(ok ? "RESULT: PASS" : "RESULT: FAIL");
                log.Save();
                BeginInvoke((Action)delegate
                {
                    _result.Text = ok ? "PASS — Jarvis installed, Sir."
                                      : "FAIL — see log above.";
                    _result.ForeColor = ok ? Color.LimeGreen : Color.Red;
                    _busy = false;
                    _installBtn.Enabled = true;
                    _closeBtn.Enabled = true;
                    _upgrade.Enabled = _fresh.Enabled = true;
                    _shortcuts.Enabled = _launch.Enabled = true;
                });
            });
            thread.IsBackground = true;
            thread.Start();
        }
    }

    sealed class UninstallForm : Form
    {
        readonly Options _opt;
        readonly CheckBox _keepData;
        readonly TextBox _logBox;
        readonly Label _result;
        bool _busy;
        public int ExitCode; // 0 success/cancel, 1 failed
        System.Windows.Forms.Timer _autoClose;
        int _closeIn;

        public UninstallForm(Options opt)
        {
            _opt = opt;
            Text = "Uninstall Jarvis";
            Icon = Program.AppIcon();
            Width = 640; Height = 520;
            BackColor = Program.Bg; ForeColor = Program.TextMain;
            Font = new Font("Segoe UI", 10f);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;

            var title = new Label
            {
                Text = "UNINSTALL JARVIS",
                Font = new Font("Segoe UI Semibold", 20f),
                ForeColor = Program.Orange, Left = 28, Top = 18, Width = 520, Height = 38
            };
            var sub = new Label
            {
                Text = "Folder: " + opt.TargetDir,
                ForeColor = Program.TextDim, Left = 30, Top = 62, Width = 560, Height = 22
            };
            _keepData = new CheckBox
            {
                Text = "Keep my data (database, settings, key, skills, plugins, models)",
                Checked = opt.KeepData, Left = 30, Top = 96, Width = 560,
                ForeColor = Program.TextMain
            };
            _logBox = new TextBox
            {
                Left = 30, Top = 132, Width = 560, Height = 220, Multiline = true,
                ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                BackColor = Program.Panel, ForeColor = Program.TextMain,
                Font = new Font("Consolas", 9f)
            };
            // v5.8.5 ROOT CAUSE of black box: this label was Width=360
            // (x 30..390) overlapping Uninstall button (x 360..480) and
            // earlier in Controls order = in front in WinForms z-order,
            // painting dark rectangle over button's left 30px.
            // Fix: width 320 (ends x=350, 10px gap), transparent, and
            // buttons BringToFront after AddRange below.
            _result = new Label
            {
                Text = "", Left = 30, Top = 362, Width = 320, Height = 26,
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI Semibold", 12f), ForeColor = Program.Orange
            };
            DoubleBuffered = true;
            var btn = new Button
            {
                Text = "Uninstall", Left = 360, Top = 356, Width = 120, Height = 38,
                BackColor = Program.Orange, ForeColor = Color.Black,
                FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI Semibold", 11f),
                UseVisualStyleBackColor = false
            };
            btn.FlatAppearance.BorderSize = 0;
            btn.FlatAppearance.MouseOverBackColor = Program.Orange;
            btn.FlatAppearance.MouseDownBackColor = Program.Orange;
            btn.Click += delegate
            {
                if (_busy) return;
                _busy = true;
                btn.Enabled = false;
                _keepData.Enabled = false;
                _opt.KeepData = _keepData.Checked;
                var log = new InstallLog(_opt.TargetDir);
                log.OnLine = delegate(string line)
                {
                    BeginInvoke((Action)delegate { _logBox.AppendText(line + "\r\n"); });
                };
                var thread = new Thread(delegate()
                {
                    bool ok = Installer.Uninstall(_opt, log, null);
                    log.Line(ok ? "RESULT: PASS" : "RESULT: FAIL");
                    BeginInvoke((Action)delegate
                    {
                        _busy = false;
                        ExitCode = ok ? 0 : 1;
                        _result.ForeColor = ok ? Color.LimeGreen : Color.Red;
                        if (ok)
                        {
                            // v5.8.2: hide Uninstall (cannot click
                            // again), show PASS, auto-close in 3s.
                            btn.Visible = false;
                            _closeIn = 3;
                            _result.Text = "PASS — uninstalled, Sir. Closing in 3…";
                            _autoClose = new System.Windows.Forms.Timer
                                { Interval = 1000 };
                            _autoClose.Tick += delegate
                            {
                                _closeIn--;
                                if (_closeIn <= 0)
                                { _autoClose.Stop(); Close(); }
                                else _result.Text =
                                    "PASS — uninstalled, Sir. Closing in " +
                                    _closeIn + "…";
                            };
                            _autoClose.Start();
                        }
                        else
                        {
                            _result.Text = "FAIL — see log.";
                            btn.Enabled = true;
                            _keepData.Enabled = true;
                        }
                        Invalidate(true); // repaint, no black box
                    });
                });
                thread.IsBackground = true;
                thread.Start();
            };
            var closeBtn = new Button
            {
                Text = "Close", Left = 490, Top = 356, Width = 90, Height = 38,
                BackColor = Program.Panel, ForeColor = Program.TextMain,
                FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false
            };
            closeBtn.FlatAppearance.BorderSize = 0;
            closeBtn.Click += delegate { if (!_busy) Close(); };
            FormClosing += delegate(object s, FormClosingEventArgs e)
            { if (_busy) e.Cancel = true; };
            Controls.AddRange(new Control[]
                { title, sub, _keepData, _logBox, _result, btn, closeBtn });
            btn.BringToFront(); closeBtn.BringToFront();
            Invalidate(true); Update();
        }
    }
}
