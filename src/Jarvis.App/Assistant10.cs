using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace Jarvis.App;

// v4.1.0 — all-10 assistant upgrade. Defensive/safe defaults:
// approval for PC control writes, code run/save, phone risky, smart-home
// control, connector writes, update download/launch. No shell. No secrets
// in chat/logs. Connectors/smart-home honest "not connected" until user
// pastes tokens in Settings (DPAPI). Phone = LAN only + PIN + rate limit.
public sealed class AssistantSettings
{
    public string City { get; set; } = "";
    public bool BengaliVoice { get; set; } = true;
    public bool PhoneEnabled { get; set; } = false;
    public int PhonePort { get; set; } = 8899;
    public string HaUrl { get; set; } = "";
    public string GmailClientId { get; set; } = "";
    public string SpotifyClientId { get; set; } = "";
    public string GithubClientId { get; set; } = "";
    public string InstagramClientId { get; set; } = "";
    // v4.6 system control (secrets are DPAPI slots: facebook-token,
    // smtp-password, imap-password, broker-token + gmail/instagram).
    public string PermissionLevel { get; set; } = "Normal"; // Safe|Normal|Full
    public string FacebookPageId { get; set; } = "";
    public string InstagramUserId { get; set; } = "";
    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 587;
    public string SmtpUser { get; set; } = "";
    public string SmtpFrom { get; set; } = "";
    public string ImapHost { get; set; } = "";
    public int ImapPort { get; set; } = 993;
    public string ImapUser { get; set; } = "";
    public string BrokerName { get; set; } = "";
    public string TelegramChatId { get; set; } = ""; // v4.8 owner chat; token = DPAPI telegram-token
    readonly string _dir;
    public AssistantSettings(string? dir = null) => _dir = dir ?? JarvisCore.DataDir;
    string JsonPath => Path.Combine(_dir, "assistant-settings.json");
    public static AssistantSettings Load(string? dir = null)
    {
        var s = new AssistantSettings(dir);
        try
        {
            if (File.Exists(s.JsonPath))
            {
                var v = JsonSerializer.Deserialize<AssistantSettings>(File.ReadAllText(s.JsonPath));
                if (v != null) { v._dirInit(s._dir); return v; }
            }
        }
        catch { }
        return s;
    }
    void _dirInit(string d) { /* dir fixed by ctor in normal path */ }
    public void Save()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JsonPath, JsonSerializer.Serialize(this,
            new JsonSerializerOptions { WriteIndented = true }));
    }
    // DPAPI secret slots (ha-token, gmail-token, spotify-token, github-token,
    // instagram-token, phone-pin-hash is salted hash, not reversible).
    string SecretPath(string name) => Path.Combine(_dir, "secret-" + name + ".dpapi");
    public bool HasSecret(string name) => File.Exists(SecretPath(name));
    public void SaveSecret(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        Directory.CreateDirectory(_dir);
        byte[] plain = Encoding.UTF8.GetBytes(value.Trim());
        File.WriteAllBytes(SecretPath(name),
            ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
        CryptographicOperations.ZeroMemory(plain);
    }
    public string? LoadSecret(string name)
    {
        try
        {
            if (!HasSecret(name)) return null;
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(SecretPath(name)),
                null, DataProtectionScope.CurrentUser);
            string v = Encoding.UTF8.GetString(plain);
            CryptographicOperations.ZeroMemory(plain);
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }
        catch { return null; }
    }
    // H3/v5.4: NEW pins must be 8+ chars and not weak (all-same,
    // straight sequence, repeated pattern). Stored as PBKDF2-HMAC-
    // SHA256 (210k iterations, DPAPI-wrapped at rest). Existing
    // legacy salted-SHA256 pins still verify once and are upgraded
    // to PBKDF2 on success, so nobody is locked out.
    public static bool IsWeakPhonePin(string? pin)
    {
        if (pin == null || pin.Length < 8) return true;
        if (pin.All(c => c == pin[0])) return true;
        bool seqUp = true, seqDown = true;
        for (int i = 1; i < pin.Length; i++)
        {
            if (pin[i] != pin[i - 1] + 1) seqUp = false;
            if (pin[i] != pin[i - 1] - 1) seqDown = false;
        }
        if (seqUp || seqDown) return true;
        // Repeated half/pattern: 12341234, abababab, 12121212.
        for (int k = 1; k <= pin.Length / 2; k++)
            if (pin.Length % k == 0 &&
                string.Concat(Enumerable.Repeat(pin[..k], pin.Length / k)) == pin)
                return true;
        return false;
    }

    const int PinIterations = 210_000;
    void SavePhonePinPbkdf2(string pin)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(pin, salt, PinIterations,
            HashAlgorithmName.SHA256, 32);
        SaveSecret("phone-pin",
            $"pbkdf2${PinIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
    }

    public bool SetPhonePin(string pin)
    {
        if (IsWeakPhonePin(pin)) return false;
        SavePhonePinPbkdf2(pin);
        return true;
    }
    public bool CheckPhonePin(string pin)
    {
        string? stored = LoadSecret("phone-pin");
        if (stored == null || pin == null || pin.Length < 4) return false;
        try
        {
            if (stored.StartsWith("pbkdf2$"))
            {
                var p = stored.Split('$');
                if (p.Length != 4 ||
                    !int.TryParse(p[1], out int iter) ||
                    iter is < 50_000 or > 2_000_000) return false;
                byte[] salt = Convert.FromBase64String(p[2]);
                byte[] want = Convert.FromBase64String(p[3]);
                byte[] hash = Rfc2898DeriveBytes.Pbkdf2(pin, salt, iter,
                    HashAlgorithmName.SHA256, want.Length);
                return CryptographicOperations.FixedTimeEquals(hash, want);
            }
            // Legacy salted SHA256: verify, then upgrade in place.
            var lp = stored.Split(':'); if (lp.Length != 2) return false;
            byte[] lsalt = Convert.FromBase64String(lp[0]);
            byte[] lhash = SHA256.HashData(
                lsalt.Concat(Encoding.UTF8.GetBytes(pin)).ToArray());
            bool ok = CryptographicOperations.FixedTimeEquals(
                lhash, Convert.FromBase64String(lp[1]));
            if (ok && !IsWeakPhonePin(pin)) SavePhonePinPbkdf2(pin);
            return ok;
        }
        catch { return false; }
    }
    public bool HasPhonePin => HasSecret("phone-pin");
}

public static class Bengali
{
    static readonly string[] RomanWords = { "tumi", "ami", "koro", "korbo", "kemon", "acho",
        "bhalo", "valo", "dhonnobad", "bolo", "dekhao", "kholo", "bondho", "badao", "kamao",
        "lagbe", "chai", "hobe", "ache", "na", "ha", "kothay", "keno", "kivabe", "sob",
        "ekhon", "pore", "ajke", "kalke", "ghum", "khabo", "porbo", "shikbo" };
    public static bool IsBangla(string t) => t.Any(c => c >= '\u0980' && c <= '\u09FF');
    public static bool IsRomanBengali(string t)
    {
        var tok = Regex.Split(t.ToLowerInvariant(), @"[^a-z]+").Where(x => x.Length > 0).ToHashSet();
        return tok.Count(x => RomanWords.Contains(x)) >= 2 ||
               (tok.Count <= 4 && tok.Any(x => RomanWords.Contains(x) && x.Length >= 4));
    }
    public static string ReplyHint(string q) =>
        IsBangla(q) ? "Reply in Bangla script, simple short." :
        IsRomanBengali(q) ? "Reply in roman Bengali mix, simple short, like dynamo writes." : "";
    public const string VoiceFile = "bn_BD-google-medium.onnx";
    public static string VoicePath => Path.Combine(VoicePaths.VoiceDir, VoiceFile);
    public static bool VoiceReady => File.Exists(VoicePath) && File.Exists(VoicePath + ".json");
    public static async Task<string> DownloadVoiceAsync(CancellationToken ct = default)
    {
        // Official rhasspy/piper-voices bn_BD-google-medium (CC BY-SA 4.0).
        // v5.3: manual https redirects to allowlisted hosts only,
        // size cap, tmp cleanup, validate before replacing.
        string baseUrl = "https://huggingface.co/rhasspy/piper-voices/resolve/main/bn/bn_BD/google/medium/";
        Directory.CreateDirectory(VoicePaths.VoiceDir);
        using var http = NetGuard.CredentialClient(300);
        bool HostOk(Uri u) => u.Scheme == "https" &&
            (u.Host == "huggingface.co" || u.Host.EndsWith(".huggingface.co") ||
             u.Host.EndsWith(".hf.co") || u.Host.Contains("cdn-lfs"));
        foreach (string f in new[] { VoiceFile, VoiceFile + ".json" })
        {
            string dst = Path.Combine(VoicePaths.VoiceDir, f);
            if (File.Exists(dst) && new FileInfo(dst).Length > 1000) continue;
            string tmp = dst + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
            try
            {
                var uri = new Uri(baseUrl + f);
                bool done = false;
                for (int hop = 0; hop <= 5 && !done; hop++)
                {
                    if (!HostOk(uri)) throw new InvalidOperationException("voice download host blocked");
                    using var resp = await http.GetAsync(uri,
                        HttpCompletionOption.ResponseHeadersRead, ct);
                    if ((int)resp.StatusCode is >= 300 and < 400 &&
                        resp.Headers.Location != null)
                    {
                        uri = resp.Headers.Location.IsAbsoluteUri
                            ? resp.Headers.Location : new Uri(uri, resp.Headers.Location);
                        continue;
                    }
                    resp.EnsureSuccessStatusCode();
                    if (resp.Content.Headers.ContentLength > 250_000_000)
                        throw new InvalidOperationException("voice file too big");
                    long total = 0;
                    await using (var fs = File.Create(tmp))
                    await using (var stream = await resp.Content.ReadAsStreamAsync(ct))
                    {
                        var buf = new byte[81920]; int read;
                        while ((read = await stream.ReadAsync(buf, ct)) > 0)
                        {
                            total += read;
                            if (total > 250_000_000)
                                throw new InvalidOperationException("voice file too big");
                            await fs.WriteAsync(buf.AsMemory(0, read), ct);
                        }
                    }
                    if (total < 1000) throw new InvalidOperationException("voice file too small");
                    if (f.EndsWith(".json"))
                    {
                        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(tmp, ct));
                    }
                    File.Move(tmp, dst, true);
                    done = true;
                }
                if (!done) throw new InvalidOperationException("voice download too many redirects");
            }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
        }
        return "Bengali voice ready, Sir (bn_BD-google-medium, Piper). Say: bengali te bolo ami bhalo achi.";
    }
}

public static class SmartBrain
{
    public static string Profile()
    {
        var facts = new MemoryStore().List(100);
        var brain = BrainSettings.Load();
        var sb = new StringBuilder();
        sb.AppendLine("Your profile in my memory, Sir:");
        if (facts.Count == 0) sb.AppendLine("- No facts saved yet. Say: remember that I like tea.");
        foreach (var g in facts.GroupBy(f => f.Category).OrderBy(g => g.Key))
            sb.AppendLine($"- {g.Key}: " + string.Join("; ", g.Take(8).Select(f => f.Fact)));
        sb.AppendLine(brain.HasKey
            ? $"- Brain: {brain.Selected.Display} key saved (main, {brain.ModelFor(brain.Provider)}), Ollama backup."
            : $"- Brain: {brain.Selected.Display} key NOT saved yet — Ollama answers. Pick provider + paste key in Settings only, never chat.");
        sb.AppendLine($"- Memories: {facts.Count}, chats saved: {JarvisCore.ChatStats().count}.");
        return sb.ToString().Trim();
    }
    public static string ConversationSummary(int n = 30)
    {
        var h = JarvisCore.RecentHistory(n);
        if (h.Count == 0) return "No conversation yet, Sir.";
        var topics = h.Where(t => t.Role == "user").Select(t => t.Text.Trim())
            .Where(t => t.Length > 3).TakeLast(8);
        return "Recent conversation summary, Sir:\n- You asked: " +
               string.Join("\n- You asked: ", topics) +
               $"\n- Total turns checked: {h.Count}. Say 'summarise today' for today, or 'search chats <word>'.";
    }
    // Richer context for providers: profile categories + top memories + summary hint.
    public static string ContextFor(string question)
    {
        try
        {
            var store = new MemoryStore();
            var hits = store.Search(question, 5);
            var identity = store.List(100).Where(f => f.Category is "identity" or "preference")
                .Take(4).Select(f => f.Fact);
            var parts = identity.Concat(hits.Select(h => h.Fact)).Distinct().Take(7).ToList();
            string hint = Bengali.ReplyHint(question);
            if (parts.Count == 0 && hint.Length == 0) return question;
            return "[Known facts about Sir: " + string.Join("; ", parts) + "]" +
                   (hint.Length > 0 ? "\n[" + hint + "]" : "") + "\n" + question;
        }
        catch { return question; }
    }
}

public sealed record CalendarEvent(string Title, DateTimeOffset When);
public static class Briefing
{
    static readonly HttpClient Http = NetGuard.CredentialClient(20);
    public static List<CalendarEvent> ParseIcs(string text)
    {
        var list = new List<CalendarEvent>();
        string unfolded = Regex.Replace(text.Replace("\r\n", "\n"), "\n[ \t]", "");
        foreach (Match m in Regex.Matches(unfolded, @"BEGIN:VEVENT(.*?)END:VEVENT",
                     RegexOptions.Singleline))
        {
            string block = m.Groups[1].Value;
            string title = Regex.Match(block, @"(?m)^SUMMARY[^:]*:(.+)$").Groups[1].Value.Trim();
            string dt = Regex.Match(block, @"(?m)^DTSTART[^:]*:(.+)$").Groups[1].Value.Trim();
            if (title.Length == 0 || dt.Length == 0) continue;
            DateTimeOffset when;
            if (DateTime.TryParseExact(dt.TrimEnd('Z'), new[] { "yyyyMMddTHHmmss", "yyyyMMdd" },
                    null, System.Globalization.DateTimeStyles.AssumeLocal, out var d))
                when = new DateTimeOffset(d);
            else if (!DateTimeOffset.TryParse(dt, out when)) continue;
            list.Add(new CalendarEvent(title, when));
        }
        return list.OrderBy(e => e.When).ToList();
    }
    public static string IcsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "JarvisNotes", "calendar.ics");
    public static List<CalendarEvent> UpcomingCalendar(int days = 7)
    {
        try
        {
            if (!File.Exists(IcsPath)) return new();
            return ParseIcs(File.ReadAllText(IcsPath))
                .Where(e => e.When >= DateTimeOffset.Now.AddHours(-2) &&
                            e.When <= DateTimeOffset.Now.AddDays(days)).Take(10).ToList();
        }
        catch { return new(); }
    }
    public static async Task<string> WeatherAsync(CancellationToken ct = default)
    {
        var s = AssistantSettings.Load();
        double lat, lon; string place;
        try
        {
            if (!string.IsNullOrWhiteSpace(s.City))
            {
                string url = "https://geocoding-api.open-meteo.com/v1/search?count=1&name=" +
                             Uri.EscapeDataString(s.City);
                using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct));
                var r = doc.RootElement.GetProperty("results")[0];
                lat = r.GetProperty("latitude").GetDouble();
                lon = r.GetProperty("longitude").GetDouble();
                place = r.GetProperty("name").GetString() ?? s.City;
            }
            else
            {
                // Approx by public IP, said honestly. Set city in Settings for exact.
                using var doc = JsonDocument.Parse(await Http.GetStringAsync("https://ipapi.co/json/", ct));
                lat = doc.RootElement.GetProperty("latitude").GetDouble();
                lon = doc.RootElement.GetProperty("longitude").GetDouble();
                place = (doc.RootElement.TryGetProperty("city", out var c) ? c.GetString() : "your area") +
                        " (approx by IP — set city in Settings)";
            }
            string wurl = $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}" +
                          "&current=temperature_2m,relative_humidity_2m,weather_code,wind_speed_10m" +
                          "&daily=temperature_2m_max,temperature_2m_min,precipitation_probability_max&timezone=auto&forecast_days=1";
            using var w = JsonDocument.Parse(await Http.GetStringAsync(wurl, ct));
            var cur = w.RootElement.GetProperty("current");
            var day = w.RootElement.GetProperty("daily");
            return $"Weather {place}: {cur.GetProperty("temperature_2m").GetDouble():0}°C, " +
                   $"humidity {cur.GetProperty("relative_humidity_2m").GetInt32()}%, " +
                   $"wind {cur.GetProperty("wind_speed_10m").GetDouble():0} km/h, " +
                   $"today {day.GetProperty("temperature_2m_min")[0].GetDouble():0}–" +
                   $"{day.GetProperty("temperature_2m_max")[0].GetDouble():0}°C, rain chance " +
                   $"{day.GetProperty("precipitation_probability_max")[0].GetInt32()}%.";
        }
        catch { return "Weather: could not fetch (offline?), Sir. Set city in Settings."; }
    }
    public static List<string> ParseRss(string xml, int n = 5)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            return doc.Descendants("item").Take(n)
                .Select(i => (string?)i.Element("title") ?? "").Where(t => t.Length > 0).ToList();
        }
        catch { return new(); }
    }
    public static async Task<string> NewsAsync(CancellationToken ct = default)
    {
        var lines = new List<string>();
        foreach (var (name, url) in new[] {
            ("World", "https://feeds.bbci.co.uk/news/world/rss.xml"),
            ("Cyber", "https://feeds.feedburner.com/TheHackersNews") })
        {
            try
            {
                var titles = ParseRss(await Http.GetStringAsync(url, ct), 3);
                if (titles.Count > 0) lines.Add(name + ": " + string.Join(" | ", titles));
            }
            catch { }
        }
        return lines.Count > 0 ? string.Join("\n", lines) : "News: could not fetch (offline?), Sir.";
    }
    public static async Task<string> MorningAsync(CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Good morning, Sir. {DateTime.Now:dddd, d MMMM}, {DateTime.Now:h:mm tt}.");
        sb.AppendLine(await WeatherAsync(ct));
        var rem = new ToolStore().UpcomingReminders(5);
        sb.AppendLine(rem.Count == 0 ? "Reminders: none today." :
            "Reminders: " + string.Join("; ", rem.Select(r => $"{r.title} {r.due.ToLocalTime():h:mm tt}")));
        var cal = UpcomingCalendar(1);
        sb.AppendLine(cal.Count == 0
            ? $"Calendar: no events (import: put calendar.ics in Documents\\JarvisNotes, say 'import calendar')."
            : "Calendar: " + string.Join("; ", cal.Select(e => $"{e.Title} {e.When.ToLocalTime():h:mm tt}")));
        sb.AppendLine(await NewsAsync(ct));
        sb.AppendLine($"Battery: {HologramScene.BatteryText()}.");
        try { sb.AppendLine($"Security: {CyberTools.SecurityStatus().Score}/100."); } catch { }
        var brain = BrainSettings.Load();
        if (!brain.HasKey) sb.AppendLine($"Brain note: {brain.Selected.Display} key not saved — Ollama answering. Settings e provider pick kore key paste koro, chat e na.");
        return sb.ToString().Trim();
    }
}

public static class PcControl
{
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr p);
    delegate bool EnumProc(IntPtr h, IntPtr p);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint f, uint x, uint y, uint d, IntPtr e);
    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint type; public InputUnion u; }
    [StructLayout(LayoutKind.Explicit)]
    struct InputUnion { [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr extra; }
    const uint KEYEVENTF_UNICODE = 0x0004, KEYEVENTF_KEYUP = 0x0002;

    public static List<(IntPtr h, string title)> Windows()
    {
        var list = new List<(IntPtr, string)>();
        EnumWindows((h, p) =>
        {
            if (!IsWindowVisible(h)) return true;
            var sb = new StringBuilder(256);
            GetWindowText(h, sb, 256);
            string t = sb.ToString().Trim();
            if (t.Length > 2) list.Add((h, t));
            return true;
        }, IntPtr.Zero);
        return list.Take(30).ToList();
    }
    public static bool Focus(string namePart)
    {
        var hit = Windows().FirstOrDefault(w =>
            w.title.Contains(namePart, StringComparison.OrdinalIgnoreCase));
        if (hit.h == IntPtr.Zero) return false;
        ShowWindow(hit.h, 9); return SetForegroundWindow(hit.h);
    }
    // M9: returns false if foreground changed mid-type (aborted).
    public static bool TypeText(string text, IntPtr expectedHwnd = default)
    {
        int gen = EmergencyStop.Generation;
        int i = 0;
        foreach (char c in text.Take(2000))
        {
            if (EmergencyStop.IsStopped(gen)) return false;
            if (expectedHwnd != IntPtr.Zero && (i++ % 25 == 0) &&
                !ForegroundGuard.StillForeground(expectedHwnd))
                return false; // window changed: stop typing into wrong app
            var inputs = new[] {
                new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE } } },
                new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } } };
            SendInput(2, inputs, Marshal.SizeOf<INPUT>());
            Thread.Sleep(8);
        }
        return true;
    }
    public static void Click(int x, int y)
    {
        SetCursorPos(x, y); Thread.Sleep(120);
        mouse_event(0x0002, 0, 0, 0, IntPtr.Zero);
        mouse_event(0x0004, 0, 0, 0, IntPtr.Zero);
    }
    public static void MediaKey(string action)
    {
        ushort vk = action switch { "play" or "pause" => 0xB3, "next" => 0xB0,
            "previous" or "prev" => 0xB1, "stop" => 0xB2, _ => (ushort)0 };
        if (vk == 0) return;
        var inputs = new[] {
            new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk } } },
            new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = KEYEVENTF_KEYUP } } } };
        SendInput(2, inputs, Marshal.SizeOf<INPUT>());
    }
    // Installed apps: Start Menu shortcuts + uninstall registry names.
    public static List<(string name, string target)> InstalledApps()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in new[] {
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu) })
        {
            try
            {
                foreach (string lnk in Directory.EnumerateFiles(root, "*.lnk",
                             SearchOption.AllDirectories).Take(600))
                {
                    string name = Path.GetFileNameWithoutExtension(lnk);
                    if (!map.ContainsKey(name)) map[name] = lnk;
                }
            }
            catch { }
        }
        return map.Select(kv => (kv.Key, kv.Value)).OrderBy(x => x.Key).ToList();
    }
    public static (string name, string target)? FindApp(string query)
    {
        var apps = InstalledApps();
        return apps.FirstOrDefault(a => a.name.Equals(query, StringComparison.OrdinalIgnoreCase)) is var exact && exact.name != null
            ? exact
            : apps.Where(a => a.name.Contains(query, StringComparison.OrdinalIgnoreCase))
                  .OrderBy(a => a.name.Length).Select(a => ((string, string)?)a).FirstOrDefault();
    }
    public static bool Launch(string target)
    {
        // M1 central gate: resolved .lnk target/args, LOLBins blocked.
        var info = LnkGuard.Inspect(Path.GetFileNameWithoutExtension(target), target);
        if (info.Blocked)
        {
            JarvisCore.Log("open-app blocked: " + info.Reason);
            return false;
        }
        try
        {
            // Launch resolved exe directly (not the .lnk) with its args.
            var psi = new ProcessStartInfo(info.Target) { UseShellExecute = true };
            if (info.Args.Length > 0) psi.Arguments = info.Args;
            if (info.WorkDir.Length > 0 && Directory.Exists(info.WorkDir))
                psi.WorkingDirectory = info.WorkDir;
            Process.Start(psi);
            return true;
        }
        catch { return false; }
    }
}

public static class CodeHelper
{
    public static string? ExtractCode(string text)
    {
        var m = Regex.Match(text, @"```[a-zA-Z0-9+#-]*\n(.*?)```", RegexOptions.Singleline);
        return m.Success ? m.Groups[1].Value.TrimEnd() : null;
    }
    public static string? LastCode()
    {
        foreach (var t in JarvisCore.RecentHistory(30).AsEnumerable().Reverse())
            if (ExtractCode(t.Text) is string c) return c;
        return null;
    }
    static readonly string[] Danger = { "os.system", "subprocess", "shutil.rmtree",
        "os.remove", "os.unlink", "eval(", "exec(", "child_process", "fs.rm",
        "fs.unlink", "process.exit", "socket", "urllib", "requests.", "fetch(",
        "open(", "writeFile", "powershell", "cmd.exe", "reg delete", "format " };
    public static string? DangerReason(string code)
    {
        string low = code.ToLowerInvariant();
        foreach (string d in Danger)
            if (low.Contains(d.ToLowerInvariant())) return d;
        return null;
    }
    public static async Task<string> RunAsync(string code, string lang)
    {
        if (DangerReason(code) is string bad)
            return $"Blocked, Sir. Code has risky part: {bad}. I run only safe snippets.";
        string dir = Path.Combine(Path.GetTempPath(), "jarvis-code-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string exe, file;
            if (lang.Contains("js") || lang.Contains("javascript") || lang.Contains("node"))
            { exe = "node"; file = Path.Combine(dir, "main.js"); }
            else { exe = "python"; file = Path.Combine(dir, "main.py"); }
            File.WriteAllText(file, code);
            var psi = new ProcessStartInfo(exe, "\"" + file + "\"")
            {
                UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true,
                WorkingDirectory = dir
            };
            // Not a sandbox: runs as the user. Scrub secret-looking env,
            // temp cwd, 5s timeout; approval shows the FULL code.
            foreach (string key in psi.Environment.Keys.ToList())
                if (Regex.IsMatch(key, @"(?i)(key|token|secret|password|credential|auth)"))
                    psi.Environment.Remove(key);
            psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
            using var p = Process.Start(psi);
            if (p == null) return $"Could not start {exe}, Sir. Is it installed?";
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await p.WaitForExitAsync(cts.Token); }
            catch { try { p.Kill(true); } catch { } return "Stopped, Sir. Code took over 5 seconds."; }
            string o = (await outTask).Trim(), e = (await errTask).Trim();
            if (o.Length > 1500) o = o[..1500] + "…";
            if (e.Length > 800) e = e[..800] + "…";
            o = SecretRedactor.Redact(o); e = SecretRedactor.Redact(e);
            return (o.Length > 0 ? "Output:\n" + o : "No output, Sir.") +
                   (e.Length > 0 ? "\nError:\n" + e : "") + $"\n(exit {p.ExitCode})";
        }
        catch (Exception ex) { return "Run failed, Sir: " + ex.Message; }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
    public static string Save(string code, string name)
    {
        string folder = Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.MyDocuments), "JarvisNotes", "code");
        Directory.CreateDirectory(folder);
        string safe = Regex.Replace(Path.GetFileName(name), @"[^\w.\- ]", "_");
        if (!safe.Contains('.')) safe += ".py";
        string path = Path.Combine(folder, safe);
        int i = 2;
        while (File.Exists(path))
            path = Path.Combine(folder, Path.GetFileNameWithoutExtension(safe) +
                   "-" + i++ + Path.GetExtension(safe));
        File.WriteAllText(path, code);
        return path;
    }
}

public sealed record Lesson(int N, string Title, string Body, string Quiz,
    string[] Options, int Answer);
public static class StudyMode
{
    public static readonly Lesson[] Lessons =
    {
        new(1, "What is a network", "A network connects devices so they can talk. Your phone, laptop and router are one home network. LAN = local, WAN = big (internet).", "LAN means?", new[]{"Local Area Network","Large Area Net","Link Access Node"}, 0),
        new(2, "IP address", "IP is the address of a device, like a house number. Example 192.168.1.5. Private IP works inside home; public IP works on internet.", "192.168.1.5 is?", new[]{"Public IP","Private IP","MAC address"}, 1),
        new(3, "MAC address", "MAC is the hardware ID of a network card. It works inside LAN only. Example AA:BB:CC:DD:EE:FF.", "MAC works where?", new[]{"Internet","LAN only","Cloud"}, 1),
        new(4, "DHCP and DORA", "DHCP gives IP automatically. DORA: Discover, Offer, Request, Acknowledge. Your router is usually the DHCP server.", "DORA first step?", new[]{"Offer","Discover","Request"}, 1),
        new(5, "Subnetting basics", "Subnet mask splits network part and host part. /24 = 255.255.255.0 = 254 usable hosts. Same subnet talks direct; different subnet needs router.", "/24 usable hosts?", new[]{"254","256","24"}, 0),
        new(6, "ARP", "ARP finds MAC from IP inside LAN. 'Who has 192.168.1.1?' — owner replies with its MAC. ARP spoofing is an attack; defend with monitoring.", "ARP finds?", new[]{"IP from name","MAC from IP","Password"}, 1),
        new(7, "DNS", "DNS turns names into IP. google.com -> IP address. DNS uses port 53, mostly UDP.", "DNS port?", new[]{"80","53","443"}, 1),
        new(8, "TCP vs UDP", "TCP is reliable, ordered, slower (web, files). UDP is fast, no guarantee (video, games, DNS).", "Video call best?", new[]{"TCP","UDP","ARP"}, 1),
        new(9, "Ports and services", "Port = door number of a service. HTTP 80, HTTPS 443, SSH 22, DNS 53, SMB 445. Open port = service listening.", "HTTPS port?", new[]{"80","22","443"}, 2),
        new(10, "OSI model", "7 layers: Physical, Data Link, Network, Transport, Session, Presentation, Application. IP = layer 3, TCP/UDP = layer 4, HTTP = layer 7.", "IP is layer?", new[]{"2","3","7"}, 1),
        new(11, "Routing and gateway", "Gateway is the door to other networks, usually your router 192.168.1.1. Router chooses best path using routing table.", "Gateway usually?", new[]{"Printer","Router","Switch only"}, 1),
        new(12, "WiFi security", "Use WPA2/WPA3, strong password, WPS off. Evil twin = fake WiFi with same name. Never join unknown open WiFi for banking.", "Safest WiFi?", new[]{"WEP","Open","WPA3"}, 2),
        new(13, "Firewalls", "Firewall filters traffic by rules: allow or block by IP, port, app. Windows Defender Firewall is your first wall.", "Firewall does?", new[]{"Speed up","Filter traffic","Give IP"}, 1),
        new(14, "Pentest basics (legal)", "Pentest = authorised security test. Rules: written permission, scope, own lab first (TryHackMe, HTB, Metasploitable). No permission = illegal.", "First rule?", new[]{"Fast attack","Written permission","Hide IP"}, 1),
    };
    static SqliteConnection Open()
    {
        JarvisCore.EnsureDb();
        var c = new SqliteConnection($"Data Source={JarvisCore.DbPath}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS study_progress(lesson INTEGER PRIMARY KEY, done INTEGER, quiz_ok INTEGER, updated_at TEXT)";
        cmd.ExecuteNonQuery();
        return c;
    }
    public static void Mark(int lesson, bool quizOk)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO study_progress VALUES($l,1,$q,$d) " +
            "ON CONFLICT(lesson) DO UPDATE SET done=1, quiz_ok=max(quiz_ok,$q), updated_at=$d";
        cmd.Parameters.AddWithValue("$l", lesson);
        cmd.Parameters.AddWithValue("$q", quizOk ? 1 : 0);
        cmd.Parameters.AddWithValue("$d", DateTimeOffset.Now.ToString("o"));
        cmd.ExecuteNonQuery();
    }
    public static (int done, int quizOk, int next) Progress()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(done),0), COALESCE(SUM(quiz_ok),0), COALESCE(MAX(lesson),0) FROM study_progress";
        using var r = cmd.ExecuteReader(); r.Read();
        int done = r.GetInt32(0), ok = r.GetInt32(1), max = r.GetInt32(2);
        return (done, ok, Math.Min(max + 1, Lessons.Length));
    }
    public static string LessonText(int n)
    {
        var l = Lessons[Math.Clamp(n, 1, Lessons.Length) - 1];
        Mark(l.N, false);
        return $"Lesson {l.N}: {l.Title}\n{l.Body}\n\nQuiz: {l.Quiz}\n" +
               string.Join("\n", l.Options.Select((o, i) => $"{(char)('A' + i)}) {o}")) +
               "\nSay: answer A / B / C. Or 'next lesson'.";
    }
    static int _quizLesson;
    public static void SetQuiz(int n) => _quizLesson = n;
    public static int QuizLesson => _quizLesson;
    public static string Answer(char letter)
    {
        if (_quizLesson == 0) return "No study quiz running, Sir. Say 'study mode' first.";
        var l = Lessons[_quizLesson - 1];
        bool ok = letter - 'A' == l.Answer;
        Mark(l.N, ok);
        int done = _quizLesson; _quizLesson = 0;
        if (!ok)
        {
            try { BrainV51.AddCallMistake(
                $"Study lesson {done} quiz: {l.Quiz}",
                $"Correct: {(char)('A' + l.Answer)}) {l.Options[l.Answer]}"); }
            catch { }
        }
        return ok ? $"Correct, Sir! Lesson {done} done. Say 'next lesson'."
                  : $"Wrong, Sir. Correct is {(char)('A' + l.Answer)}) {l.Options[l.Answer]}. Mistake notebook me note kar liya. Say 'lesson {done}' again, or 'next lesson'.";
    }
}

public static class PhoneControl
{
    static HttpListener? _listener;
    static CancellationTokenSource? _cts;
    public static Func<string, Task<string>>? Handler;
    static readonly Dictionary<string, List<DateTime>> _hits = new();
    public static bool Running => _listener?.IsListening == true;
    public static string LanIp()
    {
        try
        {
            foreach (var ip in Dns.GetHostAddresses(Dns.GetHostName()))
                if (ip.AddressFamily == AddressFamily.InterNetwork &&
                    !ip.ToString().StartsWith("169.254")) return ip.ToString();
        }
        catch { }
        return "127.0.0.1";
    }
    public static string Link() => $"http://{LanIp()}:{AssistantSettings.Load().PhonePort}/";
    static bool RateOk(string ip)
    {
        lock (_hits)
        {
            var now = DateTime.Now;
            if (!_hits.TryGetValue(ip, out var list)) _hits[ip] = list = new();
            list.RemoveAll(t => (now - t).TotalMinutes > 1);
            if (list.Count >= 30) return false;
            list.Add(now); return true;
        }
    }
    public static string Start()
    {
        var s = AssistantSettings.Load();
        if (!s.HasPhonePin)
            return "Set phone PIN first in Settings (Assistant section), Sir. Then say 'phone control on'.";
        if (Running) return "Phone control already on, Sir: " + Link();
        try
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://+:{s.PhonePort}/");
            _listener.Start();
        }
        catch
        {
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://127.0.0.1:{s.PhonePort}/");
                _listener.Start();
                return "Phone server started on this PC only (Windows blocked LAN port without admin). " +
                       "Allow Jarvis in Windows Firewall, or run once as admin: netsh http add urlacl. Link: " + Link();
            }
            catch (Exception ex) { return "Phone server failed, Sir: " + ex.Message; }
        }
        _cts = new CancellationTokenSource();
        _ = Loop(_cts.Token);
        s.PhoneEnabled = true; s.Save();
        return "Phone control ON, Sir. Same WiFi te phone browser e kholo: " + Link() +
               " PIN lagbe. LAN only, internet e na. Risky kaj e PC te Approve lagbe. " +
               PhoneGuard.PlaintextWarning;
    }
    public static string Stop()
    {
        PhoneGuard.RevokeSessions(); // v5.4: sessions die with the server
        try { _cts?.Cancel(); _listener?.Stop(); _listener?.Close(); } catch { }
        _listener = null;
        var s = AssistantSettings.Load(); s.PhoneEnabled = false; s.Save();
        return "Phone control OFF, Sir.";
    }
    static async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { break; }
            _ = Handle(ctx);
        }
    }
    static async Task Handle(HttpListenerContext ctx)
    {
        try
        {
            string ip = ctx.Request.RemoteEndPoint?.Address.ToString() ?? "?";
            if (!RateOk(ip)) { await Reply(ctx, 429, "Too many requests"); return; }
            if (ctx.Request.HttpMethod == "GET")
            {
                await Reply(ctx, 200, Page, "text/html"); return;
            }
            // H3: CSRF (custom header + Origin/Referer must be our host),
            // JSON only, body cap, PIN lockout.
            string? host = ctx.Request.Headers["Host"];
            if (!PhoneGuard.CsrfOk(ctx.Request.Headers["Origin"],
                    ctx.Request.Headers["Referer"], host,
                    ctx.Request.Headers["X-Jarvis-Phone"]) ||
                !(ctx.Request.ContentType ?? "").StartsWith(
                    "application/json", StringComparison.OrdinalIgnoreCase))
            { await Reply(ctx, 403, JsonSerializer.Serialize(new { reply = "Forbidden" })); return; }
            if (PhoneGuard.IsLockedOut(ip))
            { await Reply(ctx, 429, JsonSerializer.Serialize(new { reply = "Locked out. 5 minute pore try koro." })); return; }
            if (ctx.Request.ContentLength64 > PhoneGuard.MaxBodyBytes)
            { await Reply(ctx, 413, JsonSerializer.Serialize(new { reply = "Too big" })); return; }
            var buffer = new byte[PhoneGuard.MaxBodyBytes + 1];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = await ctx.Request.InputStream.ReadAsync(
                    buffer.AsMemory(total, buffer.Length - total));
                if (read == 0) break;
                total += read;
            }
            if (total > PhoneGuard.MaxBodyBytes)
            { await Reply(ctx, 413, JsonSerializer.Serialize(new { reply = "Too big" })); return; }
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, total));
            string pin = doc.RootElement.TryGetProperty("pin", out var p) ? p.GetString() ?? "" : "";
            string session = doc.RootElement.TryGetProperty("session", out var sp) ? sp.GetString() ?? "" : "";
            string text = doc.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            // v5.4: PIN once -> IP-bound 30-min session token; after
            // that the PIN itself is not sent on every request.
            string? issued = null;
            if (!PhoneGuard.ValidateSession(session, ip))
            {
                if (!AssistantSettings.Load().CheckPhonePin(pin))
                {
                    PhoneGuard.RecordFail(ip);
                    await Reply(ctx, 401, JsonSerializer.Serialize(new { reply = "Wrong PIN" }));
                    return;
                }
                issued = PhoneGuard.IssueSession(ip);
            }
            PhoneGuard.RecordSuccess(ip);
            if (text.Length == 0 || text.Length > 500)
            { await Reply(ctx, 400, JsonSerializer.Serialize(new { reply = "Bad text" })); return; }
            string reply = Handler != null ? await Handler(text) : "Jarvis busy, Sir.";
            reply = ToolSuggestion.Sanitize(reply, "Sir, answer ta pelam na.");
            await Reply(ctx, 200, JsonSerializer.Serialize(
                issued != null ? new { reply, session = issued }
                               : (object)new { reply }));
        }
        catch { try { await Reply(ctx, 500, "error"); } catch { } }
    }
    static async Task Reply(HttpListenerContext ctx, int code, string body,
        string type = "application/json")
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.StatusCode = code;
        ctx.Response.ContentType = type + "; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }
    const string Page = @"<!doctype html><meta name=viewport content='width=device-width,initial-scale=1'>
<title>Jarvis Phone</title><body style='background:#020a18;color:#eaf6ff;font-family:sans-serif;padding:20px'>
<h2>🔵 Jarvis Phone Control</h2><p>Same WiFi only. PIN + command.</p><p style='color:#ffb020'>Warning: plain http on your WiFi, not encrypted. Use only your own trusted WiFi. Risky commands need PC Approve.</p>
<input id=pin type=password inputmode=numeric placeholder=PIN style='width:100%;padding:14px;font-size:18px'>
<input id=txt placeholder='hello / morning briefing / remind me...' style='width:100%;padding:14px;font-size:18px;margin-top:10px'>
<button onclick=send() style='width:100%;padding:14px;font-size:18px;margin-top:10px;background:#0a5cff;color:white;border:0;border-radius:10px'>Send</button>
<pre id=out style='white-space:pre-wrap;margin-top:16px'></pre>
<script>let sess='';async function send(){out.textContent='...';let r=await fetch('/api',{method:'POST',headers:{'Content-Type':'application/json','X-Jarvis-Phone':'1'},body:JSON.stringify({pin:sess?'':pin.value,session:sess,text:txt.value})});let j=await r.json().catch(()=>({reply:'error'}));if(j.session){sess=j.session;pin.value=''}out.textContent=j.reply}</script>";
}

public static class Connectors
{
    static readonly HttpClient Http = NetGuard.CredentialClient(25);
    public static string Status()
    {
        var s = AssistantSettings.Load();
        string St(string name, string slot) =>
            $"{name}: {(s.HasSecret(slot) ? "connected (token saved)" : "not connected — Settings e token/client id dao")}";
        return "Connectors, Sir:\n- " + St("Gmail", "gmail-token") +
               "\n- " + St("Spotify", "spotify-token") +
               "\n- GitHub: public repo read ready (DEVIL1433/jarvis), token " +
               (s.HasSecret("github-token") ? "saved" : "not saved") +
               "\n- " + St("Instagram", "instagram-token") +
               "\nWrites always prepare -> confirm. Say 'github status', 'spotify search <song>', 'gmail inbox', 'instagram status'.";
    }
    public static async Task<string> GithubAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                "https://api.github.com/repos/DEVIL1433/jarvis");
            req.Headers.UserAgent.ParseAdd("JarvisNew");
            var s = AssistantSettings.Load();
            if (s.LoadSecret("github-token") is string tok)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tok);
            using var doc = JsonDocument.Parse(
                await (await Http.SendAsync(req, ct)).Content.ReadAsStringAsync(ct));
            var r = doc.RootElement;
            return $"GitHub DEVIL1433/jarvis: ★{r.GetProperty("stargazers_count").GetInt32()}, " +
                   $"forks {r.GetProperty("forks_count").GetInt32()}, " +
                   $"updated {r.GetProperty("updated_at").GetString()?[..10]}, " +
                   $"open issues {r.GetProperty("open_issues_count").GetInt32()}.";
        }
        catch { return "GitHub check failed (offline?), Sir."; }
    }
    public static async Task<string> SpotifySearchAsync(string q, CancellationToken ct = default)
    {
        var s = AssistantSettings.Load();
        if (s.LoadSecret("spotify-token") is not string tok)
            return "Spotify not connected, Sir. Settings e Spotify token dao (developer.spotify.com app theke). Fake kori na.";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                "https://api.spotify.com/v1/search?type=track&limit=5&q=" + Uri.EscapeDataString(q));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tok);
            using var doc = JsonDocument.Parse(
                await (await Http.SendAsync(req, ct)).Content.ReadAsStringAsync(ct));
            var items = doc.RootElement.GetProperty("tracks").GetProperty("items");
            var lines = items.EnumerateArray().Select(i =>
                i.GetProperty("name").GetString() + " — " +
                i.GetProperty("artists")[0].GetProperty("name").GetString());
            return "Spotify: " + string.Join(" | ", lines) +
                   "\nPlay korte chaile bolo, confirm kore chalabo.";
        }
        catch { return "Spotify search failed, Sir. Token expire hote pare — Settings e new token dao."; }
    }
    public static async Task<string> GmailInboxAsync(CancellationToken ct = default)
    {
        var s = AssistantSettings.Load();
        if (s.LoadSecret("gmail-token") is not string tok)
            return "Gmail not connected, Sir. Settings e Gmail OAuth token dao. Fake kori na.";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                "https://gmail.googleapis.com/gmail/v1/users/me/messages?maxResults=5&q=in:inbox");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tok);
            using var doc = JsonDocument.Parse(
                await (await Http.SendAsync(req, ct)).Content.ReadAsStringAsync(ct));
            int n = doc.RootElement.TryGetProperty("messages", out var m) ? m.GetArrayLength() : 0;
            return $"Gmail inbox: latest {n} mail ache, Sir. Subject porte chaile bolo.";
        }
        catch { return "Gmail check failed, Sir. Token expire hote pare."; }
    }
    public static string InstagramStatus()
    {
        var s = AssistantSettings.Load();
        return s.HasSecret("instagram-token")
            ? "Instagram token saved, Sir. Post hobe prepare -> confirm, kokhono auto na."
            : "Instagram not connected, Sir. Settings e token dao. Account link na hole post hobe na, fake kori na.";
    }
}

public static class SmartHome
{
    static readonly HttpClient Http = NetGuard.CredentialClient(15);
    static (string url, string token)? Config()
    {
        var s = AssistantSettings.Load();
        string? tok = s.LoadSecret("ha-token");
        if (string.IsNullOrWhiteSpace(s.HaUrl) || tok == null) return null;
        var (ok, url, _) = NetGuard.ValidateHaUrl(s.HaUrl); // M3
        if (!ok) return null;
        return (url, tok);
    }
    public static string ConfigNote()
    {
        var s = AssistantSettings.Load();
        if (string.IsNullOrWhiteSpace(s.HaUrl)) return "";
        var (ok, _, note) = NetGuard.ValidateHaUrl(s.HaUrl);
        return ok ? note : "Home Assistant URL blocked, Sir: " + note;
    }
    public static async Task<string> LightsAsync(CancellationToken ct = default)
    {
        if (Config() is not { } cfg)
            return "Smart home not connected, Sir. Settings e Home Assistant URL + token dao. Fake kori na.";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, cfg.url + "/api/states");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.token);
            using var doc = JsonDocument.Parse(
                await (await Http.SendAsync(req, ct)).Content.ReadAsStringAsync(ct));
            var lights = doc.RootElement.EnumerateArray()
                .Where(e => (e.GetProperty("entity_id").GetString() ?? "").StartsWith("light."))
                .Select(e => $"{e.GetProperty("entity_id").GetString()} = {e.GetProperty("state").GetString()}");
            var list = lights.ToList();
            string warn = ConfigNote();
            return (warn.Length > 0 ? warn + "\n" : "") + (list.Count == 0 ? "Home Assistant connected, but no lights found, Sir."
                : "Lights: " + string.Join(", ", list) + ". Say 'light on <name>' / 'light off <name>' (Approve lagbe).");
        }
        catch { return "Home Assistant check failed, Sir. URL/token thik ache? Same network e acho?"; }
    }
    public static async Task<string> SetLightAsync(string entity, bool on, CancellationToken ct = default)
    {
        if (Config() is not { } cfg) return "Smart home not connected, Sir.";
        if (!entity.StartsWith("light.")) entity = "light." + entity.Replace(' ', '_');
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                cfg.url + "/api/services/light/turn_" + (on ? "on" : "off"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.token);
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { entity_id = entity }),
                Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req, ct);
            return resp.IsSuccessStatusCode
                ? $"{entity} {(on ? "ON" : "OFF")} done, Sir."
                : $"Home Assistant error {(int)resp.StatusCode}, Sir.";
        }
        catch { return "Light control failed, Sir."; }
    }
}

public static class AutoUpdate
{
    static readonly HttpClient Http = SsrfGuard.PinnedClient(600);
    public sealed record Release(string Tag, string Url, string AssetUrl,
        string AssetName, string? Digest);
    public static async Task<Release?> LatestAsync(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get,
            "https://api.github.com/repos/DEVIL1433/jarvis/releases/latest");
        req.Headers.UserAgent.ParseAdd("JarvisNew");
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        if (resp.Content.Headers.ContentLength > 2_000_000) return null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var r = doc.RootElement;
        string Str(JsonElement e, string n) =>
            e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? "" : "";
        string tag = Str(r, "tag_name");
        string url = Str(r, "html_url");
        if (!url.StartsWith("https://github.com/DEVIL1433/jarvis", StringComparison.Ordinal))
            url = UpdateCheck.GitHubReleasesUrl;
        if (r.TryGetProperty("assets", out var assets) &&
            assets.ValueKind == JsonValueKind.Array)
            foreach (var a in assets.EnumerateArray())
            {
                string name = Str(a, "name");
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return new Release(tag, url,
                        Str(a, "browser_download_url"), name,
                        a.TryGetProperty("digest", out var d) &&
                        d.ValueKind == JsonValueKind.String ? d.GetString() : null);
            }
        return new Release(tag, url, "", "", null);
    }
    public static bool IsNewer(string tag)
    {
        string t = (tag ?? "").Trim().TrimStart('v', 'V');
        return Version.TryParse(t, out var v) &&
               Version.TryParse(AppInfo.VersionShort, out var cur) && v > cur;
    }
    public static async Task<string> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            var rel = await LatestAsync(ct);
            if (rel == null) return "Update check failed, Sir (no release / offline).";
            return IsNewer(rel.Tag)
                ? $"Jarvis {rel.Tag} ache, Sir! Current v{AppInfo.VersionShort}. Say 'update jarvis' — download + install Approve kore hobe. {rel.Url}"
                : $"Jarvis up to date, Sir. Current v{AppInfo.VersionShort}, latest {rel.Tag}.";
        }
        catch { return "Update check failed (offline?), Sir."; }
    }
    public static async Task<string> DownloadAsync(Release rel, CancellationToken ct = default)
    {
        // H4: basename pattern, digest REQUIRED, host allowlist on every
        // redirect hop, size cap, never overwrite an existing file.
        string? safeName = UpdateGuard.SafeAssetName(rel.AssetName);
        if (safeName == null) return "Update asset name safe na, Sir. Download kori nai.";
        if (!UpdateGuard.DigestOk(rel.Digest))
            return "Update digest nai, Sir. Hash verify chara download kori na.";
        if (!Uri.TryCreate(rel.AssetUrl, UriKind.Absolute, out var uri) ||
            !UpdateGuard.HostAllowed(uri))
            return "Update URL host allowed na, Sir. Download kori nai.";
        string dir = Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.UserProfile), "Downloads");
        Directory.CreateDirectory(dir);
        string dst = UpdateGuard.UniquePath(dir, safeName);
        string tmp = dst + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            for (int hop = 0; hop <= 5; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.UserAgent.ParseAdd("JarvisNew");
                using var resp = await Http.SendAsync(req,
                    HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)resp.StatusCode is >= 300 and < 400 &&
                    resp.Headers.Location != null)
                {
                    uri = resp.Headers.Location.IsAbsoluteUri
                        ? resp.Headers.Location : new Uri(uri, resp.Headers.Location);
                    if (!UpdateGuard.HostAllowed(uri))
                        return "Update redirect host allowed na, Sir. Download kori nai.";
                    continue;
                }
                resp.EnsureSuccessStatusCode();
                if (resp.Content.Headers.ContentLength > UpdateGuard.MaxBytes)
                    return "Update file too big, Sir. Download kori nai.";
                long total = 0;
                await using (var fs = File.Create(tmp))
                await using (var stream = await resp.Content.ReadAsStreamAsync(ct))
                {
                    var buf = new byte[81920];
                    int read;
                    while ((read = await stream.ReadAsync(buf, ct)) > 0)
                    {
                        total += read;
                        if (total > UpdateGuard.MaxBytes)
                        {
                            fs.Close();
                            File.Delete(tmp);
                            return "Update file too big, Sir. Deleted.";
                        }
                        await fs.WriteAsync(buf.AsMemory(0, read), ct);
                    }
                }
                string hash;
                await using (var fs = File.OpenRead(tmp))
                    hash = Convert.ToHexString(
                        await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
                if (hash != rel.Digest![7..].ToLowerInvariant())
                {
                    File.Delete(tmp);
                    return "Download hash mismatch, Sir. File deleted. Safe na, install kori nai.";
                }
                File.Move(tmp, dst, overwrite: false);
                return dst;
            }
            return "Update download: too many redirects, Sir.";
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return "Update download failed, Sir: " + FriendlyError.Safe(ex);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }
}

public static class Assistant10
{
    static async Task<bool> Approve(Func<ApprovalRequest, Task<bool>> approver,
        string tool, string summary, string target) =>
        await ApprovalGate.AskAsync(approver,
            new ApprovalRequest(tool, 2, summary, target), TimeSpan.FromSeconds(60));

    // Returns (tag, reply) or null = not an assistant-10 command.
    public static async Task<(string tag, string reply)?> TryHandleAsync(
        string q, Func<ApprovalRequest, Task<bool>> approver,
        Func<string, Task<(string reply, string brain)>> brainAsk)
    {
        string t = q.Trim();
        string low = t.ToLowerInvariant().TrimEnd('.', '!', '?').Trim();

        // 1 Smart brain
        if (low is "my profile" or "profile" or "what do you know about me" or "brain status")
            return ("Brain", SmartBrain.Profile());
        if (low is "conversation summary" or "summarise conversation" or "summarize conversation")
            return ("Brain", SmartBrain.ConversationSummary());

        // 2 Briefing / weather / news / calendar
        if (low is "morning briefing" or "briefing" or "good morning jarvis" or "daily briefing")
            return ("Briefing", await Briefing.MorningAsync());
        if (low is "weather" or "weather today" or "ajker weather")
            return ("Briefing", await Briefing.WeatherAsync());
        if (low is "news" or "latest news" or "ajker news")
            return ("Briefing", await Briefing.NewsAsync());
        if (low is "calendar" or "my calendar" or "today calendar" or "import calendar")
        {
            var cal = Briefing.UpcomingCalendar(7);
            return ("Briefing", cal.Count == 0
                ? $"Calendar empty, Sir. Google Calendar theke .ics export kore Documents\\JarvisNotes\\calendar.ics rakho, tarpor 'calendar' bolo."
                : "Calendar: " + string.Join("; ", cal.Select(e =>
                    $"{e.Title} {e.When.ToLocalTime():ddd h:mm tt}")));
        }
        if (low.StartsWith("set city "))
        {
            var s = AssistantSettings.Load();
            s.City = t[9..].Trim(); s.Save();
            return ("Briefing", $"City set: {s.City}, Sir. " + await Briefing.WeatherAsync());
        }

        // 6 Bengali
        if (low is "bengali voice" or "download bengali voice" or "bangla voice")
        {
            try { return ("Voice", await Bengali.DownloadVoiceAsync()); }
            catch { return ("Voice", "Bengali voice download failed (offline?), Sir. English voice cholbe."); }
        }
        if (low.StartsWith("bengali te bolo ") || low.StartsWith("banglay bolo "))
            return ("Voice", "ঠিক আছে স্যার, আমি বাংলায় বলতে পারি। " + t.Split(' ', 3)[2]);

        // 5 Study
        if (low is "study mode" or "study" or "networking lesson" or "porashona")
        {
            var p = StudyMode.Progress();
            StudyMode.SetQuiz(p.next);
            return ("Study", $"Study mode, Sir. Done {p.done}/14, quiz correct {p.quizOk}.\n" +
                             StudyMode.LessonText(p.next));
        }
        if (low is "next lesson")
        {
            var p = StudyMode.Progress();
            StudyMode.SetQuiz(p.next);
            return ("Study", StudyMode.LessonText(p.next));
        }
        if (low is "study progress" or "my progress")
        {
            var p = StudyMode.Progress();
            return ("Study", $"Progress, Sir: {p.done}/14 lessons, {p.quizOk} quiz correct. Next lesson {p.next}.");
        }
        var lessonM = Regex.Match(low, @"^lesson (\d{1,2})$");
        if (lessonM.Success)
        {
            int n = int.Parse(lessonM.Groups[1].Value);
            StudyMode.SetQuiz(n);
            return ("Study", StudyMode.LessonText(n));
        }
        var ansM = Regex.Match(low, @"^answer ([abc])$");
        if (ansM.Success && StudyMode.QuizLesson > 0)
            return ("Study", StudyMode.Answer(char.ToUpperInvariant(ansM.Groups[1].Value[0])));

        // 3 PC control
        if (low is "list windows" or "windows list" or "open windows")
        {
            var wins = PcControl.Windows();
            return ("PC", wins.Count == 0 ? "No windows found, Sir."
                : "Windows: " + string.Join(" | ", wins.Select(w => w.title).Take(15)) +
                  "\nSay 'focus <name>'.");
        }
        if (low.StartsWith("focus ") || low.StartsWith("switch to "))
        {
            string name = t[(low.StartsWith("focus ") ? 6 : 10)..].Trim();
            if (!await Approve(approver, "pc_focus", $"Focus window matching '{name}'", name))
                return ("PC", "Denied, Sir. Window focus kori nai.");
            return ("PC", PcControl.Focus(name) ? $"Focused '{name}', Sir."
                : $"'{name}' window pai nai, Sir. 'list windows' bolo.");
        }
        if (low.StartsWith("type ") && low.Length > 5)
        {
            string text = t[5..];
            var fgType = ForegroundGuard.Capture(); // M9
            if (!await Approve(approver, "pc_type",
                    $"Type into {ForegroundGuard.Describe(fgType)}:\n{text}",
                    ForegroundGuard.Describe(fgType)))
                return ("PC", "Denied, Sir. Type kori nai.");
            await Task.Delay(600);
            if (!ForegroundGuard.StillForeground(fgType.hwnd))
                return ("PC", "Window changed, Sir. Type cancel — target app focus kore abar bolo.");
            return ("PC", PcControl.TypeText(text, fgType.hwnd)
                ? "Typed, Sir." : "Typing stopped, Sir (window changed / emergency stop).");
        }
        var clickM = Regex.Match(low, @"^click (\d{1,5})[ ,]+(\d{1,5})$");
        if (clickM.Success)
        {
            int x = int.Parse(clickM.Groups[1].Value), y = int.Parse(clickM.Groups[2].Value);
            var fgClick = ForegroundGuard.Capture(); // M9
            if (!await Approve(approver, "pc_click",
                    $"Click mouse at screen {x},{y} in {ForegroundGuard.Describe(fgClick)}",
                    $"{x},{y}"))
                return ("PC", "Denied, Sir. Click kori nai.");
            if (!ForegroundGuard.StillForeground(fgClick.hwnd))
                return ("PC", "Window changed, Sir. Click cancel.");
            PcControl.Click(x, y);
            return ("PC", $"Clicked {x},{y}, Sir.");
        }
        if (low is "media play" or "media pause" or "play pause" or "next song" or
            "previous song" or "media next" or "media previous")
        {
            string act = low.Contains("next") ? "next" :
                         low.Contains("previous") ? "previous" : "play";
            PcControl.MediaKey(act);
            return ("PC", $"Media {act}, Sir.");
        }
        if (low is "list apps" or "installed apps" or "apps list")
        {
            var apps = PcControl.InstalledApps();
            return ("PC", $"{apps.Count} apps found, Sir. Example: " +
                   string.Join(", ", apps.Take(20).Select(a => a.name)) +
                   "\nSay 'open app <name>'.");
        }
        if (low.StartsWith("open app "))
        {
            string name = t[9..].Trim();
            var app = PcControl.FindApp(name);
            if (app == null) return ("PC", $"'{name}' app pai nai, Sir. 'list apps' bolo.");
            var lnk = LnkGuard.Inspect(app.Value.name, app.Value.target); // M1
            if (lnk.Blocked)
                return ("PC", $"Blocked, Sir. {lnk.Preview}\n{lnk.Reason}.");
            if (!await Approve(approver, "pc_open_app", lnk.Preview, lnk.Target))
                return ("PC", "Denied, Sir. App khuli nai.");
            return ("PC", PcControl.Launch(app.Value.target)
                ? $"Opening {app.Value.name}, Sir." : $"Open failed: {app.Value.name}, Sir.");
        }

        // 4 Code helper
        if (low.StartsWith("write code ") || low.StartsWith("code likho ") ||
            low.StartsWith("fix code") || low.StartsWith("explain code"))
        {
            string prompt = "You are a code helper. Simple short explanation, then ONE code block. " +
                            "Safe code only, no file delete/network/shell. Request: " + t;
            var (reply, brain) = await brainAsk(prompt);
            if (CodeHelper.ExtractCode(reply) == null && brain == "Local")
                reply += "\n\n```python\nprint('Hello, Sir')\n```\n(Brain offline, simple example dilam. AI key Settings e dile real code likhbo.)";
            return ("Code", reply + "\n\nCopy button chat bubble e ache. 'save code <name>.py' / 'run code' bolo (Approve lagbe).");
        }
        if (low.StartsWith("save code"))
        {
            string? code = CodeHelper.LastCode();
            if (code == null) return ("Code", "Save korar moto code nai, Sir. Age 'write code ...' bolo.");
            string name = low.Length > 10 ? t[10..].Trim() : "jarvis-code.py";
            if (name.Length == 0) name = "jarvis-code.py";
            if (!await Approve(approver, "code_save", $"Save last code block as {name}",
                    "Documents\\JarvisNotes\\code"))
                return ("Code", "Denied, Sir. Save kori nai.");
            return ("Code", "Saved, Sir: " + CodeHelper.Save(code, name));
        }
        if (low is "run code" or "run last code" || low.StartsWith("run code "))
        {
            string? code = CodeHelper.LastCode();
            if (code == null) return ("Code", "Run korar moto code nai, Sir. Age 'write code ...' bolo.");
            string lang = low.Contains("js") || low.Contains("javascript") ? "js" : "python";
            if (CodeHelper.DangerReason(code) is string bad)
                return ("Code", $"Blocked, Sir. Code e risky part ache: {bad}. Safe snippet chara run kori na.");
            if (!await Approve(approver, "code_run",
                    $"Run last {lang} code. NOT a sandbox — runs as you, temp folder, " +
                    $"env scrubbed, 5s timeout. FULL code:\n{code}",
                    $"{lang} code ({code.Length} chars)"))
                return ("Code", "Denied, Sir. Run kori nai.");
            return ("Code", await CodeHelper.RunAsync(code, lang));
        }

        // 7 Phone
        if (low is "phone control" or "phone control on" or "phone on")
            return ("Phone", PhoneControl.Start());
        if (low is "phone control off" or "phone off")
            return ("Phone", PhoneControl.Stop());
        if (low is "phone status")
            return ("Phone", PhoneControl.Running
                ? "Phone control ON: " + PhoneControl.Link()
                : "Phone control OFF, Sir. Settings e PIN set kore 'phone control on' bolo.");

        // 8 Connectors
        if (low is "connectors" or "connector status" or "connect status")
            return ("Connect", Connectors.Status());
        if (low is "github status" or "github repo")
            return ("Connect", await Connectors.GithubAsync());
        if (low.StartsWith("spotify search "))
            return ("Connect", await Connectors.SpotifySearchAsync(t[15..].Trim()));
        if (low is "gmail inbox" or "check gmail" or "my email")
            return ("Connect", await Connectors.GmailInboxAsync());
        if (low is "instagram status")
            return ("Connect", Connectors.InstagramStatus());

        // 9 Smart home
        if (low is "lights" or "list lights" or "smart home" or "home status")
            return ("Home", await SmartHome.LightsAsync());
        var lightM = Regex.Match(low, @"^light (on|off) (.+)$");
        if (lightM.Success)
        {
            bool on = lightM.Groups[1].Value == "on";
            string name = lightM.Groups[2].Value.Trim();
            if (!await Approve(approver, "home_light",
                    $"Turn light '{name}' {(on ? "ON" : "OFF")} via Home Assistant", name))
                return ("Home", "Denied, Sir. Light change kori nai.");
            return ("Home", await SmartHome.SetLightAsync(name, on));
        }

        // 10 Auto update
        if (low is "check update" or "update check" or "jarvis update")
            return ("Update", await AutoUpdate.CheckAsync());
        if (low is "update jarvis" or "download update")
        {
            var rel = await AutoUpdate.LatestAsync();
            if (rel == null || rel.AssetUrl.Length == 0)
                return ("Update", "Update download pai nai, Sir.");
            if (!AutoUpdate.IsNewer(rel.Tag))
                return ("Update", $"Already latest, Sir (v{AppInfo.VersionShort}).");
            if (!await Approve(approver, "update_download",
                    $"Download Jarvis {rel.Tag} installer from GitHub Release", rel.AssetName))
                return ("Update", "Denied, Sir. Download kori nai.");
            string path = await AutoUpdate.DownloadAsync(rel);
            if (!path.Contains("Downloads"))
                return ("Update", path);
            if (!await Approve(approver, "update_install",
                    $"Launch installer {rel.AssetName} now (upgrade keeps your data)", path))
                return ("Update", $"Downloaded, Sir: {path}. Install korte file ta open koro.");
            // v5.4: re-hash immediately before launch (approval wait
            // is a swap window). Mismatch = never launch.
            if (!await UpdateGuard.VerifyFileHashAsync(path, rel.Digest))
                return ("Update",
                    "Installer hash mismatch, Sir. File ta launch kori nai. " +
                    "Downloads theke delete kore abar 'update jarvis' bolo.");
            PcControl.Launch(path);
            return ("Update", "Installer open holo, Sir. Upgrade e data thakbe.");
        }
        return null;
    }

    public static List<string> SelfTest()
    {
        var fails = new List<string>();
        void Check(string name, bool ok) { if (!ok) fails.Add(name); }
        Check("bn-roman", Bengali.IsRomanBengali("tumi kemon acho"));
        Check("bn-script", Bengali.IsBangla("আমি ভালো"));
        Check("ics", Briefing.ParseIcs(
            "BEGIN:VEVENT\nSUMMARY:Class\nDTSTART:20261220T100000\nEND:VEVENT").Count == 1);
        Check("rss", Briefing.ParseRss(
            "<rss><channel><item><title>Hi</title></item></channel></rss>")[0] == "Hi");
        Check("code-extract", CodeHelper.ExtractCode("x\n```python\nprint(1)\n```") == "print(1)");
        Check("code-danger", CodeHelper.DangerReason("import os; os.system('x')") != null);
        Check("code-safe", CodeHelper.DangerReason("print(1+1)") == null);
        Check("study-14", StudyMode.Lessons.Length == 14);
        Check("update-newer", AutoUpdate.IsNewer("v99.0.0") && !AutoUpdate.IsNewer("v1.0.0"));
        string tmp = Path.Combine(Path.GetTempPath(), "jarvis-a10-" + Guid.NewGuid().ToString("N")[..6]);
        var s = new AssistantSettings(tmp);
        Check("phone-pin-short-refused", !s.SetPhonePin("1234"));
        Check("phone-pin-weak-refused",
            !s.SetPhonePin("12345678") && !s.SetPhonePin("11111111") &&
            !s.SetPhonePin("12341234") && !s.SetPhonePin("87654321"));
        s.SetPhonePin("73928461");
        Check("phone-pin", s.CheckPhonePin("73928461") && !s.CheckPhonePin("99999999"));
        s.SaveSecret("ha-token", "dummy-token");
        Check("secret-dpapi", s.LoadSecret("ha-token") == "dummy-token");
        try { Directory.Delete(tmp, true); } catch { }
        Check("connectors-honest", Connectors.Status().Contains("GitHub"));
        Check("profile", SmartBrain.Profile().Contains("Brain:"));
        return fails;
    }
}
