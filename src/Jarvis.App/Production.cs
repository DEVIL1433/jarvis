using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace Jarvis.App;

// Milestone 8 — production polish: first-run setup state, autostart
// (HKCU Run, user only, default OFF, approval-gated in UI), backup/export
// (never includes brain-key*.dpapi), crash log + safe mode, health check,
// version/about, local-file update check (honest: no update server),
// auto quality by FPS/battery, log rotation. Design/features unchanged.

public static class AppInfo
{
    public const string Version = "5.9.2.0";
    public const string VersionShort = "5.9.2";
    public static string AboutText() =>
        $"Jarvis v{Version}, Sir. Native Windows hologram assistant: " +
        "AI brain (Gemini/OpenAI/Claude/Groq/OpenRouter/DeepSeek/Mistral/custom) " +
        "+ Ollama backup, local Whisper/Piper voice, " +
        "Windows tools with approval policy, 3D hologram objects, " +
        "agents + long-term memory, defensive cyber mode. " +
        "Data folder: " + JarvisCore.DataDir + ". " +
        "Say 'health check', 'backup jarvis', 'setup', or 'settings'. " +
        "F11 or Alt+Enter toggles full screen / window mode. " +
        "Say 'chat' or press Ctrl+H for the chat panel. Ctrl+Space show/hide from any app; " +
        "say 'Jarvis' wake word; tap the call button or say 'call mode' for a continuous voice call " +
        "(barge-in, short spoken replies, corrections saved to memory/rules); " +
        "drop a file/photo/PDF to read it; ask 'what is on my screen'; " +
        "61 hologram objects, drag to rotate.";
}

public sealed class ProdSettings
{
    public bool FirstRunDone { get; set; } = false;
    public bool AutoQuality { get; set; } = true;
    public bool SafeMode { get; set; } = false;
    public string Theme { get; set; } = "blue"; // v2.3 default blue, orange restorable
    // v2.4 window mode: start full screen (current behaviour) first time,
    // then remember last mode + window bounds (physical pixels).
    public bool StartFullScreen { get; set; } = false; // v5.8.2 fresh install = normal window; choice remembered after
    public int WindowX { get; set; } = 0;
    public int WindowY { get; set; } = 0;
    public int WindowWidth { get; set; } = 0;
    public int WindowHeight { get; set; } = 0;
    // v2.5 chat panel: open by default (he asked to see chats), persist choice.
    public bool ChatPanelOpen { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true; // v2.7 close X -> tray
    public string SetupCompletedAt { get; set; } = "";
    // v5.8.2 user profile: never assume Sir. Asked first run,
    // editable in Settings. Honorific: Sir|Madam|Name|None.
    public string UserName { get; set; } = "";
    public string CallName { get; set; } = "";
    public string Gender { get; set; } = "";
    public string Honorific { get; set; } = "Sir";
    public bool ProfileAsked { get; set; } = false;
    // v5.9.0 incoming call (Jarvis khud call kare): laptop scope.
    public bool IncomingCallEnabled { get; set; } = true;
    public bool IncomingImportantOnly { get; set; } = true;
    public string QuietHours { get; set; } = "23-7";
    // v5.9.1 morning briefing on open (once per day).
    public bool BriefingOnOpen { get; set; } = true;
    public string LastBriefingDate { get; set; } = "";
    public string Address =>
        Honorific == "Madam" ? "Madam" :
        Honorific == "Name" && CallName.Length > 0 ? CallName :
        Honorific == "None" ? "" : "Sir";
    public string ApplyHonorific(string text)
    {
        string a = Address;
        if (a == "Sir") return text;
        if (a.Length == 0)
            return text.Replace(", Sir", "").Replace(" Sir.", ".")
                       .Replace("Sir, ", "").Replace("Sir ", "");
        return text.Replace(", Sir", ", " + a)
                   .Replace(" Sir.", " " + a + ".")
                   .Replace("Sir, ", a + ", ")
                   .Replace("Hello Sir", "Hello " + a);
    }

    readonly string _dir;
    public ProdSettings(string? dir = null) => _dir = dir ?? JarvisCore.DataDir;
    string JsonPath => Path.Combine(_dir, "production-settings.json");
    public string SafeModeFlagPath => Path.Combine(_dir, "safemode.flag");

    public static ProdSettings Load(string? dir = null)
    {
        var s = new ProdSettings(dir);
        try
        {
            if (File.Exists(s.JsonPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(s.JsonPath));
                var r = doc.RootElement;
                // v5.3: wrong-typed fields keep defaults, never nuke all settings.
                bool B(string n, bool dflt) =>
                    r.TryGetProperty(n, out var e) &&
                    e.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? e.GetBoolean() : dflt;
                int I(string n, int dflt) =>
                    r.TryGetProperty(n, out var e) && e.TryGetInt32(out int v) ? v : dflt;
                s.FirstRunDone = B("FirstRunDone", s.FirstRunDone);
                s.AutoQuality = B("AutoQuality", s.AutoQuality);
                s.SafeMode = B("SafeMode", s.SafeMode);
                if (r.TryGetProperty("SetupCompletedAt", out var d) &&
                    d.ValueKind == JsonValueKind.String)
                    s.SetupCompletedAt = d.GetString() ?? "";
                string S(string n) =>
                    r.TryGetProperty(n, out var e) &&
                    e.ValueKind == JsonValueKind.String
                        ? e.GetString() ?? "" : "";
                s.UserName = S("UserName"); s.CallName = S("CallName");
                s.Gender = S("Gender");
                s.Honorific = S("Honorific") is "Madam" or "Name" or "None"
                    ? S("Honorific") : "Sir";
                s.ProfileAsked = B("ProfileAsked", false);
                if (r.TryGetProperty("Theme", out var th) &&
                    th.ValueKind == JsonValueKind.String)
                    s.Theme = th.GetString() == "orange" ? "orange" : "blue";
                s.StartFullScreen = B("StartFullScreen", s.StartFullScreen);
                s.WindowX = Math.Clamp(I("WindowX", 0), -10000, 10000);
                s.WindowY = Math.Clamp(I("WindowY", 0), -10000, 10000);
                s.WindowWidth = Math.Clamp(I("WindowWidth", 0), 0, 10000);
                s.WindowHeight = Math.Clamp(I("WindowHeight", 0), 0, 10000);
                s.ChatPanelOpen = B("ChatPanelOpen", s.ChatPanelOpen);
                s.MinimizeToTray = B("MinimizeToTray", s.MinimizeToTray);
            }
            else if (IsExistingUser(s._dir))
            {
                // Upgrade from v2.1 or earlier: dynamo already set Jarvis up,
                // do not pop first-run wizard over his working app.
                s.FirstRunDone = true;
                s.SetupCompletedAt = "migrated-existing-user";
                s.Save();
            }
        }
        catch { /* corrupt -> defaults */ }
        if (File.Exists(s.SafeModeFlagPath)) s.SafeMode = true;
        return s;
    }

    // Existing data (db + brain settings) means this is not a first run.
    public static bool IsExistingUser(string dir) =>
        File.Exists(Path.Combine(dir, "jarvis.db")) &&
        new FileInfo(Path.Combine(dir, "jarvis.db")).Length > 0 &&
        File.Exists(Path.Combine(dir, "brain-settings.json"));

    public void Save()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JsonPath, JsonSerializer.Serialize(
            new { FirstRunDone, AutoQuality, SafeMode, SetupCompletedAt, Theme,
                  StartFullScreen, WindowX, WindowY, WindowWidth, WindowHeight, ChatPanelOpen, MinimizeToTray,
                  UserName, CallName, Gender, Honorific, ProfileAsked },
            new JsonSerializerOptions { WriteIndented = true }));
        try
        {
            if (SafeMode) File.WriteAllText(SafeModeFlagPath, DateTime.Now.ToString("o"));
            else if (File.Exists(SafeModeFlagPath)) File.Delete(SafeModeFlagPath);
        }
        catch { }
    }

    public void CompleteSetup()
    {
        FirstRunDone = true;
        SetupCompletedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        Save();
    }
}

// v2.4 window-mode pure logic (selftested without a GUI).
public static class WindowModePolicy
{
    public const int MinWidth = 960, MinHeight = 540;
    public static bool Toggle(bool fullScreen) => !fullScreen;
    // Command text -> true=full screen, false=window, null=not a window command.
    public static bool? ParseCommand(string t) => Fuzzy.Fix(t) switch
    {
        "window mode" or "window" or "windowed" or "windowed mode" or
        "exit full screen" or "exit fullscreen" or "leave full screen" => false,
        "full screen" or "fullscreen" or "full-screen" or
        "full screen mode" or "fullscreen mode" => true,
        _ => null,
    };
    public static bool IsToggleCommand(string t) =>
        Fuzzy.Fix(t) is "toggle full screen" or "toggle fullscreen" or "toggle window mode";
    // Default window: 1280x720 (or work-area fit), centred.
    public static (int x, int y, int w, int h) DefaultBounds(
        int workX, int workY, int workW, int workH)
    {
        int w = Math.Clamp(1280, MinWidth, Math.Max(MinWidth, workW));
        int h = Math.Clamp(720, MinHeight, Math.Max(MinHeight, workH));
        if (w > workW) w = workW;
        if (h > workH) h = workH;
        return (workX + Math.Max(0, (workW - w) / 2),
                workY + Math.Max(0, (workH - h) / 2), w, h);
    }
    // Clamp saved bounds into the work area; invalid size -> default.
    public static (int x, int y, int w, int h) ClampBounds(
        int x, int y, int w, int h, int workX, int workY, int workW, int workH)
    {
        if (w < MinWidth || h < MinHeight)
            return DefaultBounds(workX, workY, workW, workH);
        w = Math.Min(w, workW); h = Math.Min(h, workH);
        x = Math.Clamp(x, workX, workX + Math.Max(0, workW - w));
        y = Math.Clamp(y, workY, workY + Math.Max(0, workH - h));
        return (x, y, w, h);
    }
}

// Autostart: HKCU Run key, current user only, no admin. Default OFF.
public static class Autostart
{
    public const string DefaultValueName = "JarvisNew";
    const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    public static string ExePath =>
        Environment.ProcessPath ?? Path.Combine(JarvisCore.DataDir, "JarvisNew.exe");

    // v5.3: autostart counts only when it points at THIS exe exactly.
    // A stale value for another folder (test install / old copy) is OFF.
    public static string? ParseExePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string v = value.Trim();
        if (v.StartsWith("\""))
        {
            int end = v.IndexOf('"', 1);
            return end > 1 ? v[1..end] : null;
        }
        int exe = v.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? v[..(exe + 4)] : null;
    }
    public static bool ValueMatchesExe(string? value, string exePath)
    {
        string? parsed = ParseExePath(value);
        if (parsed == null) return false;
        try
        {
            return string.Equals(Path.GetFullPath(parsed),
                Path.GetFullPath(exePath), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
    public static bool IsEnabled(string valueName = DefaultValueName,
        string? expectedExePath = null)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(valueName) is string v &&
                   ValueMatchesExe(v, expectedExePath ?? ExePath);
        }
        catch { return false; }
    }
    public static bool HasStaleValue(string valueName = DefaultValueName) =>
        CurrentValue(valueName) is string v && v.Length > 0 && !IsEnabled(valueName);

    public static string? CurrentValue(string valueName = DefaultValueName)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(valueName) as string;
        }
        catch { return null; }
    }

    public static void Set(bool enabled, string? exePath = null,
        string valueName = DefaultValueName)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey)
            ?? throw new InvalidOperationException("HKCU Run key unavailable");
        if (enabled) k.SetValue(valueName, "\"" + (exePath ?? ExePath) + "\"");
        else k.DeleteValue(valueName, throwOnMissingValue: false);
    }

    public static string StatusText() => IsEnabled()
        ? "Autostart with Windows: ON (HKCU Run, this user only)"
        : HasStaleValue()
            ? "Autostart with Windows: OFF (stale entry for another folder ignored; say 'autostart on' to fix)"
            : "Autostart with Windows: OFF (default)";
}

public static class CrashLog
{
    public static string PathFor(string? dir = null) =>
        Path.Combine(dir ?? JarvisCore.DataDir, "crash.log");

    public static void Write(Exception ex, string where, string? dir = null)
    {
        try
        {
            string d = dir ?? JarvisCore.DataDir;
            Directory.CreateDirectory(d);
            string text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} CRASH {where}: " +
                $"{ex.GetType().Name}: {Scrub(ex.Message)}\n" +
                Scrub(ex.StackTrace ?? "") + "\n---\n";
            File.AppendAllText(PathFor(dir), text);
            LogRotation.Rotate(PathFor(dir), 1_000_000, keep: 2);
        }
        catch { /* crash logging must never crash */ }
    }

    // Never let a key/token-shaped string into the crash log.
    public static string Scrub(string s) => SecretRedactor.Redact(
        System.Text.RegularExpressions.Regex.Replace(s ?? "",
            @"(?i)(api[_-]?key|token|secret|password)\s*[:=]\s*\S+", "$1=***"));

    public static string LastLines(int n = 12, string? dir = null)
    {
        try
        {
            if (!File.Exists(PathFor(dir))) return "No crash log yet, Sir. Good.";
            var lines = File.ReadAllLines(PathFor(dir));
            return string.Join("\n", lines.TakeLast(n));
        }
        catch (Exception ex) { return "Crash log unreadable, Sir: " + FriendlyError.Safe(ex); }
    }
}

public static class LogRotation
{
    // Rotate path -> path.1 -> path.2 ... when over maxBytes. Best effort.
    public static void Rotate(string path, long maxBytes, int keep = 3)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length <= maxBytes) return;
            for (int i = keep - 1; i >= 1; i--)
            {
                string src = path + "." + i, dst = path + "." + (i + 1);
                if (File.Exists(src)) File.Move(src, dst, overwrite: true);
            }
            File.Move(path, path + ".1", overwrite: true);
        }
        catch { }
    }
}

// Auto quality: user setting is the ceiling; FPS/battery can step down.
public static class QualityPolicy
{
    public static int Rank(string q) => q switch { "Low" => 0, "Medium" => 1, _ => 2 };
    public static string Name(int r) => r switch { <= 0 => "Low", 1 => "Medium", _ => "High" };
    public static int ParticleBudget(string q) => q switch
    { "Low" => 8000, "Medium" => 18000, _ => HologramScene.ParticleCount };

    public static string Decide(string userQuality, string current,
        double fps, int batteryPercent, bool charging)
    {
        int ceiling = Rank(userQuality);
        if (!charging && batteryPercent >= 0)
        {
            if (batteryPercent < 15) ceiling = Math.Min(ceiling, 0);
            else if (batteryPercent < 30) ceiling = Math.Min(ceiling, 1);
        }
        int cur = Math.Min(Rank(current), ceiling);
        if (fps > 0 && fps < 30 && cur > 0) cur--;          // v3.2: below 30 step down (LOD target drops)
        else if (fps >= 50 && cur < ceiling) cur++;          // headroom: step up
        return Name(cur);
    }
}

public static class BackupService
{
    // Files/folders that go into a backup. Provider keys
    // (brain-key.dpapi, brain-key-<provider>.dpapi) are NEVER included.
    public static readonly string[] ForbiddenNames =
        { "brain-key.dpapi", "jarvis.log", "crash.log", "selftest.log" };
    public static bool IsForbiddenName(string name) =>
        ForbiddenNames.Contains(name, StringComparer.OrdinalIgnoreCase) ||
        (name.StartsWith("brain-key", StringComparison.OrdinalIgnoreCase) &&
         name.EndsWith(".dpapi", StringComparison.OrdinalIgnoreCase)) ||
        (name.StartsWith("secret-", StringComparison.OrdinalIgnoreCase) &&
         name.EndsWith(".dpapi", StringComparison.OrdinalIgnoreCase)) ||
        name.EndsWith(".dpapi", StringComparison.OrdinalIgnoreCase);

    public static string CreateBackup(string? dataDir = null, string? destFolder = null)
    {
        string data = dataDir ?? JarvisCore.DataDir;
        string dest = destFolder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "JarvisNotes");
        Directory.CreateDirectory(dest);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string zipPath = Path.Combine(dest, $"jarvis-backup-{stamp}.zip");
        for (int i = 2; File.Exists(zipPath); i++)
            zipPath = Path.Combine(dest, $"jarvis-backup-{stamp}-{i}.zip"); // no overwrite

        var included = new List<string>();
        string? dbSnapshot = null;
        try
        {
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            void AddFile(string fullPath, string entry, bool skipInsideCheck = false)
            {
                if (IsForbiddenName(Path.GetFileName(fullPath))) return;
                if (!File.Exists(fullPath)) return;
                if (new FileInfo(fullPath).Length > 200_000_000) return; // cap
                if (skipInsideCheck)
                {
                    zip.CreateEntryFromFile(fullPath, entry.Replace('\\', '/'),
                        CompressionLevel.Optimal);
                    included.Add(entry); return;
                }
                if (PathSafety.IsReparse(fullPath)) return; // skip links
                // Final target must stay inside data dir.
                string? fin = PathSafety.FinalPath(fullPath);
                string? finData = PathSafety.FinalPath(data);
                if (fin == null || finData == null ||
                    !fin.StartsWith(finData.TrimEnd('\\') + "\\",
                        StringComparison.OrdinalIgnoreCase)) return;
                zip.CreateEntryFromFile(fullPath, entry.Replace('\\', '/'),
                    CompressionLevel.Optimal);
                included.Add(entry);
            }
            void AddFolder(string folder, string entryPrefix)
            {
                if (!Directory.Exists(folder) || PathSafety.IsReparse(folder)) return;
                // Manual walk: reparse dirs are never descended into.
                var stack = new Stack<string>(); stack.Push(folder);
                while (stack.Count > 0)
                {
                    string dir = stack.Pop();
                    string[] files, dirs;
                    try
                    {
                        files = Directory.GetFiles(dir);
                        dirs = Directory.GetDirectories(dir);
                    }
                    catch { continue; }
                    foreach (string d in dirs)
                        if (!PathSafety.IsReparse(d)) stack.Push(d);
                    foreach (string f in files)
                    {
                        string rel = Path.GetRelativePath(folder, f);
                        AddFile(f, entryPrefix + "/" + rel.Replace('\\', '/'));
                    }
                }
            }

            // v5.3 WAL-safe DB: SQLite online backup snapshot so
            // un-checkpointed -wal data is not lost; raw+wal fallback.
            string dbPath = Path.Combine(data, "jarvis.db");
            bool dbDone = false;
            if (File.Exists(dbPath))
            {
                try
                {
                    dbSnapshot = Path.Combine(dest,
                        ".jarvis-db-snapshot-" + Guid.NewGuid().ToString("N") + ".tmp");
                    var srcB = new SqliteConnectionStringBuilder
                        { DataSource = dbPath, Pooling = false };
                    var dstB = new SqliteConnectionStringBuilder
                        { DataSource = dbSnapshot, Pooling = false };
                    using var src = new SqliteConnection(srcB.ToString());
                    using var dst = new SqliteConnection(dstB.ToString());
                    src.Open(); dst.Open();
                    src.BackupDatabase(dst);
                    dst.Close(); src.Close();
                    AddFile(dbSnapshot, "jarvis.db", skipInsideCheck: true);
                    dbDone = included.Contains("jarvis.db");
                }
                catch { dbDone = false; }
            }
            if (!dbDone && File.Exists(dbPath))
            {
                AddFile(dbPath, "jarvis.db");
                AddFile(dbPath + "-wal", "jarvis.db-wal");
                AddFile(dbPath + "-shm", "jarvis.db-shm");
            }
            foreach (string f in Directory.Exists(data)
                         ? Directory.GetFiles(data, "*-settings.json") : Array.Empty<string>())
                AddFile(f, Path.GetFileName(f));
            // v5.3 state files (never *.dpapi keys)
            foreach (string name in new[]
                { "brain-setup.json", "assistant10.json", "reasoning-cache.json",
                  "answer-cache.json", "skills-store-state.json",
                  "dictation-dictionary.json", "dictation-history.json",
                  "rag-index.json", "voice-id-profile.json",
                  "router-telemetry.json", "safemode.flag",
                  "call-adaptation.json" }) // Call Mode rules/mistakes
                AddFile(Path.Combine(data, name), name);
            AddFolder(Path.Combine(data, "skills"), "skills");
            AddFolder(Path.Combine(data, "plugins"), "plugins");
            AddFolder(Path.Combine(data, "training"), "training");
            AddFolder(Path.Combine(data, "brain5"), "brain5");
            // Models: list only (name + size), model files stay on the PC.
            var modelLines = new List<string>();
            string modelsDir = Path.Combine(data, "models");
            if (Directory.Exists(modelsDir))
                foreach (string f in Directory.GetFiles(modelsDir))
                    if (!PathSafety.IsReparse(f))
                    modelLines.Add($"{Path.GetFileName(f)}\t{new FileInfo(f).Length} bytes");
            var listEntry = zip.CreateEntry("models-list.txt");
            using (var w = new StreamWriter(listEntry.Open()))
                w.Write(modelLines.Count == 0 ? "(no imported models)\n"
                    : string.Join("\n", modelLines) + "\n");
            included.Add("models-list.txt");

            var manifest = zip.CreateEntry("backup-manifest.txt");
            using (var w = new StreamWriter(manifest.Open()))
            {
                w.WriteLine($"Jarvis backup v{AppInfo.Version}");
                w.WriteLine($"Created: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                w.WriteLine("Contains: database (WAL-safe snapshot), settings/state, skills, plugins, training, brain5, models list.");
                w.WriteLine("NOT included (by design): brain-key*.dpapi (AI provider keys), " +
                            "voice models, hologram model files, logs.");
                w.WriteLine("Files:");
                foreach (string e in included) w.WriteLine("- " + e);
            }
        }
        return zipPath;
        }
        catch
        {
            // v5.3: never leave a partial/corrupt backup zip behind.
            try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            throw;
        }
        finally
        {
            try { if (dbSnapshot != null && File.Exists(dbSnapshot)) File.Delete(dbSnapshot); }
            catch { }
            try
            {
                if (dbSnapshot != null)
                    foreach (string suf in new[] { "-wal", "-shm", "-journal" })
                        if (File.Exists(dbSnapshot + suf)) File.Delete(dbSnapshot + suf);
            }
            catch { }
        }
    }

    public static List<string> ListEntries(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        return zip.Entries.Select(e => e.FullName).ToList();
    }

    public static string RestoreInfoText() =>
        "Restore is manual and approval-gated, Sir (never automatic):\n" +
        "1. Close Jarvis.\n" +
        "2. Keep a copy of the current jarvis.db first.\n" +
        "3. Unzip the backup and copy jarvis.db, *-settings.json, state json, skills\\, " +
        "plugins\\, training\\ and brain5\\ into " + JarvisCore.DataDir + ".\n" +
        "4. AI provider keys are not in any backup: paste again in Settings if needed.\n" +
        "5. Open Jarvis and say 'health check'.";
}

// v5.3 unified update check: GitHub Releases (DEVIL1433/jarvis) is the
// one source; this sync check also scans Downloads for an installer
// already downloaded. 'check update' online path uses AutoUpdate.
public static class UpdateCheck
{
    public const string GitHubReleasesUrl =
        "https://github.com/DEVIL1433/jarvis/releases/latest";
    public static Version? ParseInstallerVersion(string fileName)
    {
        var m = System.Text.RegularExpressions.Regex.Match(
            fileName ?? "", @"v(\d{1,4})\.(\d{1,4})(?:\.(\d{1,4}))?(?:\.(\d{1,4}))?");
        if (!m.Success) return null;
        int P(int i) => m.Groups[i].Success &&
            int.TryParse(m.Groups[i].Value, out int v) ? v : 0;
        return new Version(P(1), P(2), P(3), P(4));
    }
    public static (bool newerFound, string text) Check(string? folder = null)
    {
        string dir = folder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var current = Version.Parse(AppInfo.Version);
        string? bestName = null; Version? best = null;
        try
        {
            if (Directory.Exists(dir))
                foreach (string f in Directory.GetFiles(dir, "JarvisNew-Setup-v*.exe"))
                {
                    var v = ParseInstallerVersion(Path.GetFileName(f));
                    if (v == null) continue;
                    if (best == null || v > best) { best = v; bestName = Path.GetFileName(f); }
                }
        }
        catch { }
        if (best != null && best > current)
            return (true, $"Newer installer found in Downloads: {bestName} " +
                $"(v{best}), Sir. Current is v{AppInfo.Version}. " +
                "Run it to upgrade; your data is kept. Latest releases: " + GitHubReleasesUrl);
        return (false, $"No newer Jarvis installer in Downloads, Sir. " +
            $"Current v{AppInfo.Version}" +
            (bestName != null ? $", newest installer file is {bestName}." : ".") +
            " Say check update for online GitHub check.");
    }
}

public static class HealthCheck
{
    static (int chats, int memories) DbCounts(string dbPath)
    {
        try
        {
            if (!File.Exists(dbPath)) return (0, 0);
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            c.Open();
            int Count(string sql)
            {
                try
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = sql;
                    return (int)Math.Min(int.MaxValue, Convert.ToInt64(cmd.ExecuteScalar() ?? 0));
                }
                catch { return 0; }
            }
            return (Count("SELECT COUNT(*) FROM messages"),
                    Count("SELECT COUNT(*) FROM memory_facts"));
        }
        catch { return (0, 0); }
    }

    public static string Run(string? dataDir = null)
    {
        string data = dataDir ?? JarvisCore.DataDir;
        var sb = new StringBuilder();
        sb.AppendLine($"Health check, Sir — Jarvis v{AppInfo.Version}");
        var prod = ProdSettings.Load(data);
        sb.AppendLine($"- App: v{AppInfo.Version}, first-run setup " +
            $"{(prod.FirstRunDone ? "done" : "not done (say setup)")}, " +
            $"safe mode {(prod.SafeMode ? "ON" : "off")}, " +
            $"auto quality {(prod.AutoQuality ? "on" : "off")}");
        var (chats, memories) = DbCounts(Path.Combine(data, "jarvis.db"));
        sb.AppendLine(File.Exists(Path.Combine(data, "jarvis.db"))
            ? $"- Database: OK, {chats} chats, {memories} memories"
            : "- Database: WARN, jarvis.db missing (created on first chat)");
        var brain = BrainSettings.Load(data);
        sb.AppendLine($"- Brain: {brain.Selected.Display} {brain.ModelFor(brain.Provider)} " +
            $"(key {(brain.HasKey ? "saved, encrypted" : "not saved — Ollama/local only")}; " +
            $"keys saved: {(brain.SavedProviderIds().Count == 0 ? "none" : string.Join(",", brain.SavedProviderIds()))}), " +
            $"Ollama backup {brain.OllamaModel}. {AiVision.CapabilityText(brain)}");
        bool whisper = File.Exists(Path.Combine(data, "voice", "ggml-base.en.bin"));
        bool piper = File.Exists(Path.Combine(data, "voice", "piper", "piper.exe"));
        sb.AppendLine($"- Voice: Whisper {(whisper ? "ready" : "WARN model missing")}, " +
            $"Piper {(piper ? "ready" : "WARN missing")}, " +
            $"mic devices {NAudio.Wave.WaveInEvent.DeviceCount}");
        sb.AppendLine($"- Tools: {(ToolSettings.Load(data).ToolsEnabled ? "enabled" : "disabled")}, " +
            "approval for sensitive actions locked on, shell blocked");
        sb.AppendLine($"- Hologram: {MeshLibrary.Names.Length} library objects, " +
            $"quality {HologramSettings.Load(data).Quality}");
        var agents = AgentSettings.Load(data);
        sb.AppendLine($"- Agents/memory: agents {(agents.AgentsEnabled ? "on" : "off")}, " +
            $"memory {(agents.MemoryEnabled ? "on" : "off")}");
        sb.AppendLine($"- Theme: {prod.Theme} (say theme blue / theme orange)");
        sb.AppendLine($"- Cyber: {(CyberSettings.Load(data).CyberEnabled ? "on (defensive only)" : "off")}");
        sb.AppendLine("- " + Autostart.StatusText());
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(data) ?? "C:\\");
            sb.AppendLine($"- Disk: {drive.AvailableFreeSpace / 1_000_000_000.0:F1} GB free, " +
                $"battery {HologramScene.BatteryText()}");
        }
        catch { sb.AppendLine("- Disk: unknown"); }
        long logSize = File.Exists(Path.Combine(data, "jarvis.log"))
            ? new FileInfo(Path.Combine(data, "jarvis.log")).Length : 0;
        sb.AppendLine($"- Logs: jarvis.log {logSize / 1024} KB (rotates at 2 MB), " +
            $"crash log {(File.Exists(CrashLog.PathFor(data)) ? "present (say crash log)" : "none")}");
        sb.AppendLine("- " + UpdateCheck.Check().text);
        return sb.ToString().TrimEnd();
    }

    public static string SetupStateText(string? dataDir = null)
    {
        string data = dataDir ?? JarvisCore.DataDir;
        var brain = BrainSettings.Load(data);
        bool whisper = File.Exists(Path.Combine(data, "voice", "ggml-base.en.bin"));
        bool piper = File.Exists(Path.Combine(data, "voice", "piper", "piper.exe"));
        return "Welcome to Jarvis, Sir.\n" +
            $"- Mic devices found: {NAudio.Wave.WaveInEvent.DeviceCount} " +
            "(allow microphone in Windows Settings > Privacy if 0)\n" +
            $"- Voice listen (Whisper local): {(whisper ? "ready" : "model missing")}\n" +
            $"- Voice speak (Piper local): {(piper ? "ready" : "missing")}\n" +
            $"- Brain key ({brain.Selected.Display}, optional): {(brain.HasKey ? "saved" : "not saved — Ollama/local works without it")}\n" +
            "- Pick provider (Gemini/OpenAI/Claude/Groq/OpenRouter/DeepSeek/Mistral/custom) and paste its key only here/Settings, never in chat.\n" +
            "Buttons: Test voice, Open settings, Finish setup.";
    }
}
