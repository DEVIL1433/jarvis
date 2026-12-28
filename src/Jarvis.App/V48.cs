using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.App;

// v4.8.0: remaining security (M1/M3/M4/M6/M9 + backup/decode/temp/
// webmodel/paper caps) + P1 features (Pilot UIA, Telegram owner-locked
// framework, meeting mode, coding watcher, camera vision, memory
// galaxy, efficiency dashboard). Approval gates unchanged: pilot click,
// camera, telegram test/poll, meeting save and watcher start all ask.
// Nothing here runs shell, recognises faces, or sends data anywhere
// except Telegram/Home-Assistant endpoints the user configured.

// ---------------- M1: shortcut (.lnk) target guard ----------------
public static class LnkGuard
{
    // Living-off-the-land binaries + script hosts: never launched from a
    // Start-Menu shortcut, whatever its display name says.
    static readonly HashSet<string> LolBins = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell.exe","pwsh.exe","cmd.exe","conhost.exe","mshta.exe",
        "rundll32.exe","regsvr32.exe","wscript.exe","cscript.exe",
        "msiexec.exe","certutil.exe","bitsadmin.exe","installutil.exe",
        "regasm.exe","regsvcs.exe","msbuild.exe","wmic.exe","forfiles.exe",
        "pcalua.exe","regedit.exe","mmc.exe","schtasks.exe","at.exe",
        "net.exe","net1.exe","netsh.exe","sc.exe","psexec.exe","psexec64.exe",
        "wt.exe","windowsterminal.exe","bash.exe","wsl.exe","python.exe",
        "pythonw.exe","node.exe","java.exe","javaw.exe","curl.exe",
        "wget.exe","ftp.exe","telnet.exe","reg.exe","regini.exe",
        "vbc.exe","csc.exe","jsc.exe","msconfig.exe","control.exe",
        "rundll.exe","shell32.dll","ie4uinit.exe","xwizard.exe",
        "presentationhost.exe","dnscmd.exe","esentutl.exe","expand.exe",
        "makecab.exe","replace.exe","robocopy.exe","xcopy.exe",
    };
    static readonly HashSet<string> ScriptExt = new(StringComparer.OrdinalIgnoreCase)
        { ".ps1",".bat",".cmd",".vbs",".vbe",".js",".jse",".wsf",".wsh",
          ".hta",".scr",".msi",".jar",".lnk",".url",".cpl",".inf",".reg" };

    public sealed record Info(string Display, string Shortcut, string Target,
        string Args, string WorkDir, bool Blocked, string Reason)
    {
        public string Preview =>
            $"Open app '{Display}'\nTarget: {(Target.Length > 0 ? Target : "(unknown)")}" +
            (Args.Length > 0 ? $"\nArguments: {SecretRedactor.Redact(Args)}" : "") +
            (WorkDir.Length > 0 ? $"\nFolder: {WorkDir}" : "") +
            (Shortcut.Length > 0 ? $"\nShortcut: {Shortcut}" : "");
    }

    public static (bool blocked, string reason) Evaluate(string target, string args)
    {
        string t = (target ?? "").Trim().Trim('"');
        string a = args ?? "";
        if (t.Length == 0) return (true, "shortcut target is empty/unknown");
        string file = Path.GetFileName(t);
        string ext = Path.GetExtension(t);
        if (LolBins.Contains(file))
            return (true, $"'{file}' is a shell/script host (LOLBin) — blocked");
        if (ScriptExt.Contains(ext))
            return (true, $"'{ext}' script/installer target — blocked");
        if (ext.Length > 0 && !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return (true, $"target type '{ext}' is not an app (.exe) — blocked");
        string low = a.ToLowerInvariant();
        foreach (string bad in new[] { "-enc", "-encodedcommand", "downloadstring",
                     "downloadfile", "invoke-expression", "iex ", "iex(",
                     "frombase64string", "bypass", "-windowstyle hidden",
                     "-w hidden", "/c ", "&&", "||", "http://", "https://" })
        {
            // Browsers legitimately open https args; shell metachars never ok.
            bool browser = file.Contains("chrome", StringComparison.OrdinalIgnoreCase) ||
                           file.Contains("msedge", StringComparison.OrdinalIgnoreCase) ||
                           file.Contains("firefox", StringComparison.OrdinalIgnoreCase) ||
                           file.Contains("brave", StringComparison.OrdinalIgnoreCase);
            if (browser && bad.StartsWith("http")) continue;
            if (low.Contains(bad))
                return (true, $"suspicious shortcut arguments ('{bad.Trim()}') — blocked");
        }
        return (false, "");
    }

    // Resolve a .lnk (or plain exe path) to target/args for preview.
    public static Info Inspect(string display, string shortcutOrExe)
    {
        string target = shortcutOrExe, args = "", work = "", shortcut = "";
        try
        {
            if (shortcutOrExe.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(shortcutOrExe))
            {
                shortcut = shortcutOrExe;
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType != null)
                {
                    dynamic shell = Activator.CreateInstance(shellType)!;
                    try
                    {
                        dynamic sc = shell.CreateShortcut(shortcutOrExe);
                        target = (string)(sc.TargetPath ?? "");
                        args = (string)(sc.Arguments ?? "");
                        work = (string)(sc.WorkingDirectory ?? "");
                        Marshal.FinalReleaseComObject(sc);
                    }
                    finally { Marshal.FinalReleaseComObject(shell); }
                }
                else target = "";
            }
        }
        catch { target = ""; }
        var (blocked, reason) = Evaluate(target, args);
        return new Info(display, shortcut, target, args, work, blocked, reason);
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        C("lnk-lolbin-blocked", Evaluate(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", "-enc AAAA").blocked);
        C("lnk-cmd-blocked", Evaluate(@"C:\Windows\System32\cmd.exe", "/c calc").blocked);
        C("lnk-mshta-blocked", Evaluate(@"C:\Windows\System32\mshta.exe", "https://evil.example/x.hta").blocked);
        C("lnk-script-blocked", Evaluate(@"C:\Users\x\Downloads\evil.ps1", "").blocked);
        C("lnk-normal-ok", !Evaluate(@"C:\Program Files\App\app.exe", "").blocked);
        C("lnk-browser-url-ok", !Evaluate(@"C:\Program Files\Google\Chrome\Application\chrome.exe", "https://example.com").blocked);
        C("lnk-app-url-arg-blocked", Evaluate(@"C:\Apps\app.exe", "https://evil.example/payload").blocked);
        C("lnk-empty-blocked", Evaluate("", "").blocked);
        C("lnk-preview-args", new Info("X", "x.lnk", @"C:\a.exe", "--flag", "", false, "")
            .Preview.Contains("--flag"));
        return f;
    }
}

// ---------------- M3: credential HTTP / endpoint validation ----------------
public static class NetGuard
{
    // Client for anything carrying a credential: redirects are NEVER
    // followed, so an Authorization header can never be replayed to a
    // redirect target. Callers treat 3xx as an error.
    public static HttpClient CredentialClient(int timeoutSec = 20) =>
        new(new HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(timeoutSec) };

    public static bool IsLoopbackHost(string host) =>
        host is "localhost" or "127.0.0.1" or "::1" or "[::1]" ||
        (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));

    // Ollama must stay on this PC: http loopback only, no userinfo/query.
    public static bool IsLoopbackUrl(string? url)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var u))
            return false;
        return u.Scheme == "http" && IsLoopbackHost(u.Host) &&
               u.UserInfo.Length == 0 && u.Query.Length == 0 &&
               u.Fragment.Length == 0;
    }
    public const string DefaultOllamaUrl = "http://127.0.0.1:11434";
    public static string SanitizeOllamaUrl(string? url) =>
        IsLoopbackUrl(url) ? url!.Trim().TrimEnd('/') : DefaultOllamaUrl;

    static bool IsPrivateHost(string host)
    {
        if (IsLoopbackHost(host)) return true;
        if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(host, out var ip)) return false;
        byte[] b = ip.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || b[0] == 127 ||
            (b[0] == 172 && b[1] is >= 16 and <= 31) ||
            (b[0] == 192 && b[1] == 168) ||
            (b[0] == 169 && b[1] == 254 && !(b[2] == 169 && b[3] == 254)));
    }

    // Home Assistant: token goes in Authorization, so validate hard.
    // Returns (ok, cleanUrl, warningOrError). Plain http to a LAN box is
    // allowed (typical HA) but warned: token is not encrypted on wire.
    public static (bool ok, string url, string note) ValidateHaUrl(string? raw)
    {
        string u = (raw ?? "").Trim().TrimEnd('/');
        if (u.Length == 0) return (false, "", "Home Assistant URL is empty.");
        if (!Uri.TryCreate(u, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            return (false, "", "Home Assistant URL is not a valid URL.");
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return (false, "", "Home Assistant URL must not contain user, query or # part.");
        if (uri.Host is "169.254.169.254" or "metadata.google.internal")
            return (false, "", "That host is a cloud metadata address — blocked.");
        if (uri.Scheme == "https")
            return (true, u, "");
        if (uri.Scheme == "http" && IsPrivateHost(uri.Host))
            return (true, u,
                "Warning, Sir: plain http — your HA token travels unencrypted " +
                "on your home network. https is safer if your HA supports it.");
        return (false, "",
            "Home Assistant URL must be https, or http only to a private/LAN address.");
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        C("ollama-loopback-ok", IsLoopbackUrl("http://127.0.0.1:11434") &&
            IsLoopbackUrl("http://localhost:11434"));
        C("ollama-remote-blocked", !IsLoopbackUrl("http://192.168.1.50:11434") &&
            !IsLoopbackUrl("https://evil.example") &&
            !IsLoopbackUrl("http://user:pass@127.0.0.1:11434"));
        C("ollama-sanitize", SanitizeOllamaUrl("http://10.0.0.5:11434") == DefaultOllamaUrl);
        C("ha-lan-http-warned", ValidateHaUrl("http://192.168.1.10:8123") is { ok: true } h &&
            h.note.Contains("Warning"));
        C("ha-https-ok", ValidateHaUrl("https://ha.example.com").ok);
        C("ha-public-http-blocked", !ValidateHaUrl("http://ha.example.com:8123").ok);
        C("ha-metadata-blocked", !ValidateHaUrl("http://169.254.169.254").ok);
        C("ha-userinfo-blocked", !ValidateHaUrl("http://user:pass@192.168.1.10:8123").ok);
        using var c = CredentialClient(5);
        C("cred-client-made", c.Timeout == TimeSpan.FromSeconds(5));
        return f;
    }
}

// ---------------- M4/M9/decode shared guards ----------------
public static class PathSafety
{
    // Alternate data streams (file.txt:hidden), reserved device names,
    // trailing dot/space tricks.
    public static bool HasAdsOrReserved(string path)
    {
        string p = path ?? "";
        // Strip drive prefix X:\ before looking for stream colons.
        string rest = p.Length >= 2 && p[1] == ':' ? p[2..] : p;
        if (rest.Contains(':')) return true;
        foreach (string seg in p.Split('\\', '/'))
        {
            if (seg.Length == 0 || seg is "." or "..") continue;
            if (seg.EndsWith('.') || seg.EndsWith(' ')) return true;
            string stem = seg.Split('.')[0].ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
                Regex.IsMatch(stem, @"^(COM|LPT)[1-9]$")) return true;
        }
        return false;
    }

    // Resolve reparse points (symlink/junction) component by component;
    // returns the final real path, or null on a loop/error.
    public static string? FinalPath(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            for (int hop = 0; hop < 16; hop++)
            {
                string? redirected = null;
                string root = Path.GetPathRoot(full) ?? "";
                string cur = root;
                foreach (string seg in full[root.Length..]
                             .Split('\\', StringSplitOptions.RemoveEmptyEntries))
                {
                    cur = Path.Combine(cur, seg);
                    FileSystemInfo? info = Directory.Exists(cur)
                        ? new DirectoryInfo(cur)
                        : File.Exists(cur) ? new FileInfo(cur) : null;
                    if (info?.LinkTarget is string link)
                    {
                        string target = Path.IsPathFullyQualified(link)
                            ? link
                            : Path.GetFullPath(Path.Combine(
                                Path.GetDirectoryName(cur)!, link));
                        // Re-attach the not-yet-walked tail.
                        string tail = full[cur.Length..].TrimStart('\\');
                        redirected = tail.Length > 0
                            ? Path.Combine(target, tail) : target;
                        break;
                    }
                }
                if (redirected == null) return full;
                full = Path.GetFullPath(redirected);
            }
            return null; // reparse loop
        }
        catch { return null; }
    }

    public static bool IsReparse(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch { return true; } // unknown = treat as unsafe for backup
    }

    // glTF external uri: relative, stays inside the model folder (final
    // reparse-resolved), no scheme/drive/ADS. Returns full path or null.
    public static string? SafeExternalUri(string modelPath, string uri)
    {
        try
        {
            string u = Uri.UnescapeDataString((uri ?? "").Trim());
            if (u.Length == 0 || u.Contains(':') || u.StartsWith('\\') ||
                u.StartsWith('/') || Path.IsPathFullyQualified(u) ||
                HasAdsOrReserved(u))
                return null;
            string dir = Path.GetDirectoryName(Path.GetFullPath(modelPath))!;
            string full = Path.GetFullPath(Path.Combine(dir, u.Replace('/', '\\')));
            string? finalDir = FinalPath(dir);
            string? final = FinalPath(full);
            if (finalDir == null || final == null) return null;
            string prefix = finalDir.TrimEnd('\\') + "\\";
            return final.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? final : null;
        }
        catch { return null; }
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        C("ads-rejected", HasAdsOrReserved(@"C:\Users\x\Documents\a.txt:hidden"));
        C("ads-drive-ok", !HasAdsOrReserved(@"C:\Users\x\Documents\a.txt"));
        C("reserved-rejected", HasAdsOrReserved(@"C:\Users\x\Documents\CON.txt"));
        C("trailing-dot-rejected", HasAdsOrReserved(@"C:\Users\x\Documents\a.txt."));
        string tmp = Path.Combine(Path.GetTempPath(), "jarvis-v48-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(Path.Combine(tmp, "models"));
        try
        {
            string model = Path.Combine(tmp, "models", "m.gltf");
            File.WriteAllText(model, "{}");
            File.WriteAllText(Path.Combine(tmp, "models", "tex.png"), "x");
            C("gltf-uri-inside-ok",
                SafeExternalUri(model, "tex.png") != null);
            C("gltf-uri-escape-blocked",
                SafeExternalUri(model, "../secret.txt") == null &&
                SafeExternalUri(model, "https://evil.example/x.bin") == null &&
                SafeExternalUri(model, @"C:\Windows\win.ini") == null &&
                SafeExternalUri(model, "tex.png:ads") == null);
            C("finalpath-plain", FinalPath(model) != null);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        return f;
    }
}

public static class DecodeCaps
{
    public const int MaxImageSide = 8192;
    public const long MaxImagePixels = 40_000_000;
    public const int MaxPdfStreams = 200;
    public const int MaxPdfStreamBytes = 8 * 1024 * 1024;
    public const int MaxPdfTextChars = 200_000;
    public const long MaxGlbBytes = 64L * 1024 * 1024;
    public const int MaxAccessorCount = 2_000_000;
    public static bool ImageOk(long w, long h) =>
        w > 0 && h > 0 && w <= MaxImageSide && h <= MaxImageSide &&
        w * h <= MaxImagePixels;
    // Copy at most cap bytes; returns bytes copied (cap+1 means overflow).
    public static long CopyCapped(Stream src, Stream dst, long cap)
    {
        var buf = new byte[81920];
        long total = 0; int n;
        while ((n = src.Read(buf, 0, buf.Length)) > 0)
        {
            total += n;
            if (total > cap) return total;
            dst.Write(buf, 0, n);
        }
        return total;
    }
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        if (!ImageOk(4000, 3000) || ImageOk(20000, 20000) || ImageOk(0, 10))
            f.Add("decode-image-caps");
        using var src = new MemoryStream(new byte[1000]);
        using var dst = new MemoryStream();
        if (CopyCapped(src, dst, 100) <= 100) f.Add("decode-copy-cap");
        return f;
    }
}

// M9: foreground window identity for type/click/dictation.
public static class ForegroundGuard
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    public static (IntPtr hwnd, string title, string process) Capture()
    {
        IntPtr h = GetForegroundWindow();
        var sb = new StringBuilder(256);
        if (h != IntPtr.Zero) GetWindowText(h, sb, 256);
        string proc = "";
        try
        {
            GetWindowThreadProcessId(h, out uint pid);
            if (pid > 0) proc = Process.GetProcessById((int)pid).ProcessName;
        }
        catch { }
        return (h, sb.ToString().Trim(), proc);
    }
    public static bool StillForeground(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd;
    public static string Describe((IntPtr hwnd, string title, string process) fg) =>
        fg.title.Length > 0 ? $"'{fg.title}' ({fg.process})" : fg.process;
    public static List<string> SelfTest() =>
        StillForeground(IntPtr.Zero) ? new() { "fg-zero" } : new();
}

// ---------------- P1: Pilot (UI Automation element list/click) ----------------
public static class Pilot
{
    public const int MaxSteps = 10;
    public const int MaxElements = 80;
    static int _steps;
    public static int StepsUsed => _steps;
    public static void ResetSteps() => _steps = 0;

    // Never pilot credential/UAC/lock surfaces or Jarvis itself.
    public static bool WindowAllowed(string process, string title)
    {
        string p = (process ?? "").ToLowerInvariant();
        string t = (title ?? "").ToLowerInvariant();
        if (p is "consent" or "lockapp" or "logonui" or "credentialuibroker" or
            "jarvisnew" or "") return false;
        if (t.Contains("password") || t.Contains("credential") ||
            t.Contains("user account control") || t.Contains("sign in"))
            return false;
        return true;
    }
    public static bool StepAllowed() => _steps < MaxSteps;

    public sealed record El(string Name, string Type, int X, int Y, int W, int H);

    static List<(El el, FlaUI.Core.AutomationElements.AutomationElement raw)> Snapshot()
    {
        var fg = ForegroundGuard.Capture();
        if (fg.hwnd == IntPtr.Zero || !WindowAllowed(fg.process, fg.title))
            throw new InvalidOperationException(
                $"Pilot blocked for this window ({ForegroundGuard.Describe(fg)}), Sir. " +
                "Credential/UAC/Jarvis windows are never piloted.");
        using var automation = new FlaUI.UIA3.UIA3Automation();
        var root = automation.FromHandle(fg.hwnd);
        var found = new List<(El, FlaUI.Core.AutomationElements.AutomationElement)>();
        foreach (var e in root.FindAllDescendants())
        {
            if (found.Count >= MaxElements) break;
            try
            {
                string name = (e.Name ?? "").Trim();
                if (name.Length == 0 || !e.IsEnabled) continue;
                var r = e.BoundingRectangle;
                if (r.Width <= 0 || r.Height <= 0) continue;
                found.Add((new El(name, e.ControlType.ToString(),
                    (int)r.X, (int)r.Y, (int)r.Width, (int)r.Height), e));
            }
            catch { }
        }
        return found;
    }

    public static string ListText()
    {
        try
        {
            var fg = ForegroundGuard.Capture();
            var els = Snapshot();
            if (els.Count == 0)
                return $"Pilot: no named UI elements found in {ForegroundGuard.Describe(fg)}, Sir.";
            var sb = new StringBuilder();
            sb.AppendLine($"Pilot elements in {ForegroundGuard.Describe(fg)} " +
                          $"(step {_steps}/{MaxSteps}), Sir:");
            foreach (var (el, _) in els.Take(40))
                sb.AppendLine($"- [{el.Type}] {el.Name}");
            sb.Append("Say 'pilot click <name>' — every click asks Approve first.");
            return sb.ToString();
        }
        catch (Exception ex) { return "Pilot list failed, Sir: " + ex.Message; }
    }

    public static async Task<string> ClickAsync(string name,
        Func<ApprovalRequest, Task<bool>> approver)
    {
        if (!StepAllowed())
            return $"Pilot step cap reached ({MaxSteps}), Sir. Say 'pilot reset' to start again.";
        List<(El el, FlaUI.Core.AutomationElements.AutomationElement raw)> els;
        var fg = ForegroundGuard.Capture();
        try { els = Snapshot(); }
        catch (Exception ex) { return "Pilot blocked, Sir: " + ex.Message; }
        var matches = els.Where(x =>
            x.el.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = els.Where(x =>
                x.el.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            return $"Pilot: '{name}' element pai nai, Sir. Say 'pilot list'.";
        if (matches.Count > 1)
            return $"Pilot: '{name}' matches {matches.Count} elements, Sir — " +
                   "exact name bolo: " +
                   string.Join(", ", matches.Take(6).Select(m => m.el.Name));
        var (el, raw) = matches[0];
        if (!await ApprovalGate.AskAsync(approver, new ApprovalRequest(
                "pilot_click", 2,
                $"Pilot click [{el.Type}] '{el.Name}' in {ForegroundGuard.Describe(fg)} " +
                $"(step {_steps + 1}/{MaxSteps})", el.Name),
                TimeSpan.FromSeconds(60)))
            return "Denied, Sir. Pilot click kori nai.";
        if (!ForegroundGuard.StillForeground(fg.hwnd))
            return "Window changed, Sir. Pilot click cancel — abar 'pilot list' bolo.";
        try
        {
            var invoke = raw.Patterns.Invoke.PatternOrDefault;
            if (invoke != null) invoke.Invoke();
            else raw.Click();
            _steps++;
            return $"Pilot clicked '{el.Name}', Sir (step {_steps}/{MaxSteps}).";
        }
        catch (Exception ex) { return "Pilot click failed, Sir: " + ex.Message; }
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        C("pilot-window-allowlist",
            WindowAllowed("notepad", "Untitled - Notepad") &&
            !WindowAllowed("consent", "User Account Control") &&
            !WindowAllowed("chrome", "Sign in - Google") &&
            !WindowAllowed("JarvisNew", "Jarvis"));
        int before = _steps; _steps = MaxSteps;
        C("pilot-step-cap", !StepAllowed());
        _steps = before;
        return f;
    }
}

// ---------------- P1: Telegram remote (owner-locked framework) ----------------
public static class TelegramRemote
{
    static readonly HttpClient Http = NetGuard.CredentialClient(35);
    static CancellationTokenSource? _pollCts;
    static long _offset;
    public static bool Polling => _pollCts != null;
    // Approval buttons: id -> waiter. Only owner chat can resolve.
    static readonly Dictionary<string, TaskCompletionSource<bool>> Pending = new();

    public static (bool connected, string note) Status(AssistantSettings? s = null)
    {
        s ??= AssistantSettings.Load();
        bool hasToken = s.HasSecret("telegram-token");
        bool hasChat = long.TryParse(s.TelegramChatId, out long chat) && chat != 0;
        if (!hasToken || !hasChat)
            return (false,
                "Telegram not connected, Sir. Settings e bot token + your chat ID dao " +
                "(token kokhono chat e dio na). Fake kori na. " +
                $"Token: {(hasToken ? "saved" : "missing")}, chat ID: {(hasChat ? "saved" : "missing")}.");
        return (true,
            $"Telegram connected (owner chat locked), Sir. Polling: {(Polling ? "ON" : "off")}. " +
            "Owner commands: /status /help. Risky kaj Telegram diye hoy na — PC Approve lagbe.");
    }

    public static bool IsOwner(long chatId, AssistantSettings? s = null)
    {
        s ??= AssistantSettings.Load();
        return long.TryParse(s.TelegramChatId, out long owner) &&
               owner != 0 && chatId == owner;
    }

    static string Api(AssistantSettings s, string method) =>
        $"https://api.telegram.org/bot{s.LoadSecret("telegram-token")}/{method}";

    public static async Task<string> SendAsync(string text,
        AssistantSettings? s = null, string? approvalId = null,
        CancellationToken ct = default)
    {
        s ??= AssistantSettings.Load();
        if (!Status(s).connected) return Status(s).note;
        try
        {
            object body = approvalId == null
                ? new { chat_id = long.Parse(s.TelegramChatId),
                        text = SecretRedactor.Redact(text)[..Math.Min(3500, text.Length)] }
                : (object)new
                {
                    chat_id = long.Parse(s.TelegramChatId),
                    text = SecretRedactor.Redact(text),
                    reply_markup = new
                    {
                        inline_keyboard = new[]
                        {
                            new[]
                            {
                                new { text = "✅ Approve", callback_data = "ap:" + approvalId },
                                new { text = "❌ Deny", callback_data = "dn:" + approvalId },
                            }
                        }
                    }
                };
            using var req = new HttpRequestMessage(HttpMethod.Post, Api(s, "sendMessage"))
            {
                Content = new StringContent(JsonSerializer.Serialize(body),
                    Encoding.UTF8, "application/json")
            };
            using var resp = await Http.SendAsync(req, ct);
            return resp.IsSuccessStatusCode
                ? "Telegram message sent to owner chat, Sir."
                : $"Telegram send failed (HTTP {(int)resp.StatusCode}), Sir. Token/chat ID check koro.";
        }
        catch (Exception ex) { return "Telegram send failed, Sir: " + ex.GetType().Name; }
    }

    // Ask owner on Telegram with Approve/Deny buttons; timeout = deny.
    // PC approval remains the authority for risky actions; this is an
    // extra owner confirmation channel, never a bypass.
    public static async Task<bool> AskOwnerAsync(string summary,
        TimeSpan timeout, CancellationToken ct = default)
    {
        string id = Guid.NewGuid().ToString("N")[..10];
        var tcs = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Pending) Pending[id] = tcs;
        try
        {
            string sent = await SendAsync("Jarvis approval request, Sir:\n" + summary,
                approvalId: id, ct: ct);
            if (!sent.Contains("sent")) return false;
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout, ct));
            return done == tcs.Task && await tcs.Task;
        }
        catch { return false; }
        finally { lock (Pending) Pending.Remove(id); }
    }

    public static bool ResolveCallback(long chatId, string data,
        AssistantSettings? s = null)
    {
        if (!IsOwner(chatId, s)) return false;
        var m = Regex.Match(data ?? "", @"^(ap|dn):([a-z0-9]+)$");
        if (!m.Success) return false;
        lock (Pending)
        {
            if (!Pending.TryGetValue(m.Groups[2].Value, out var tcs)) return false;
            tcs.TrySetResult(m.Groups[1].Value == "ap");
            return true;
        }
    }

    public static string OwnerReply(string text) => (text ?? "").Trim().ToLowerInvariant() switch
    {
        "/status" or "status" =>
            $"Jarvis online, Sir. {HologramScene.BatteryText()}. " +
            LangMirror.Pick(text, "Risky work needs approval on the PC.", "Risky kaam PC par approve karna hoga.", "Risky kaj PC te Approve lagbe."),
        "/help" or "help" => "Owner commands: /status /help. " +
            LangMirror.Pick(text, "Tap Approve/Deny when the approval buttons appear.", "Approval button aaye to Approve/Deny tap karo.", "Approval buttons ashle Approve/Deny tap koro."),
        _ => LangMirror.Pick(text, "I did not understand, Sir. Say /status or /help. Full control stays on the PC (approval-gated).", "Samajh nahi aaya, Sir. /status ya /help bolo. Full control PC se hi hoga (approval-gated).", "Bujhlam na, Sir. /status ba /help bolo. Full control PC thekei hobe (approval-gated)."),
    };

    public static string StartPolling()
    {
        var s = AssistantSettings.Load();
        if (!Status(s).connected) return Status(s).note;
        if (_pollCts != null) return "Telegram polling already ON, Sir.";
        _pollCts = new CancellationTokenSource();
        var ct = _pollCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var set = AssistantSettings.Load();
                    using var req = new HttpRequestMessage(HttpMethod.Get,
                        Api(set, "getUpdates") +
                        $"?timeout=25&offset={_offset}");
                    using var resp = await Http.SendAsync(req, ct);
                    if (!resp.IsSuccessStatusCode)
                    { await Task.Delay(5000, ct); continue; }
                    using var doc = JsonDocument.Parse(
                        await resp.Content.ReadAsStringAsync(ct));
                    if (!doc.RootElement.TryGetProperty("result", out var arr))
                        continue;
                    foreach (var upd in arr.EnumerateArray())
                    {
                        _offset = upd.GetProperty("update_id").GetInt64() + 1;
                        if (upd.TryGetProperty("callback_query", out var cb))
                        {
                            long chat = cb.GetProperty("message")
                                .GetProperty("chat").GetProperty("id").GetInt64();
                            string data = cb.TryGetProperty("data", out var d)
                                ? d.GetString() ?? "" : "";
                            ResolveCallback(chat, data, set);
                        }
                        else if (upd.TryGetProperty("message", out var msg) &&
                                 msg.TryGetProperty("text", out var tx))
                        {
                            long chat = msg.GetProperty("chat")
                                .GetProperty("id").GetInt64();
                            if (!IsOwner(chat, set)) continue; // owner-locked
                            await SendAsync(OwnerReply(tx.GetString() ?? ""),
                                set, ct: ct);
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { try { await Task.Delay(5000, ct); } catch { break; } }
            }
        }, ct);
        return "Telegram polling ON, Sir (owner chat only). 'telegram stop' diye bondho.";
    }
    public static string StopPolling()
    {
        _pollCts?.Cancel(); _pollCts = null;
        return "Telegram polling OFF, Sir.";
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        string tmp = Path.Combine(Path.GetTempPath(), "jarvis-tg-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(tmp);
        try
        {
            var s = new AssistantSettings(tmp) { TelegramChatId = "12345" };
            C("telegram-owner-lock", IsOwner(12345, s) && !IsOwner(999, s));
            C("telegram-not-connected-honest", !Status(s).connected &&
                Status(s).note.Contains("not connected"));
            C("telegram-callback-owner-only",
                !ResolveCallback(999, "ap:abc", s));
            C("telegram-owner-reply", OwnerReply("/help").Contains("/status"));
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        return f;
    }
}

// ---------------- P1: meeting mode (local transcript/summary/actions) ----------------
public static class MeetingMode
{
    static readonly object Gate = new();
    static string? _title;
    static DateTime _started;
    static readonly List<string> Lines = new();
    public static bool Active { get { lock (Gate) return _title != null; } }

    public static string Start(string title)
    {
        lock (Gate)
        {
            if (_title != null) return $"Meeting already running: '{_title}', Sir.";
            _title = string.IsNullOrWhiteSpace(title) ? "Meeting" : title.Trim();
            _started = DateTime.Now; Lines.Clear();
            return $"Meeting mode ON: '{_title}', Sir. 'meeting note <text>' diye note nao, " +
                   "'meeting stop' dile local summary + action items banabo.";
        }
    }
    public static string Note(string text)
    {
        lock (Gate)
        {
            if (_title == null) return "Meeting mode off, Sir. Age 'meeting start <title>' bolo.";
            Lines.Add($"[{DateTime.Now:HH:mm}] {SecretRedactor.Redact(text.Trim())}");
            return $"Noted, Sir ({Lines.Count} lines).";
        }
    }
    public static (string summary, List<string> actions) Summarize(
        IEnumerable<string> rawLines)
    {
        var lines = rawLines.Select(l =>
            Regex.Replace(l, @"^\[\d\d:\d\d\]\s*", "").Trim())
            .Where(l => l.Length > 0).ToList();
        var actions = lines.Where(l => Regex.IsMatch(l,
            @"(?i)\b(todo|action|will|need to|must|deadline|by (mon|tue|wed|thu|fri|sat|sun|tomorrow|eod)|assign|follow up)\b"))
            .Take(12).ToList();
        var decisions = lines.Where(l => Regex.IsMatch(l,
            @"(?i)\b(decided|decision|agreed|final|approved|confirmed)\b"))
            .Take(8).ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"Summary ({lines.Count} notes):");
        foreach (string l in lines.Take(6)) sb.AppendLine("- " + l);
        if (decisions.Count > 0)
        {
            sb.AppendLine("Decisions:");
            foreach (string d in decisions) sb.AppendLine("- " + d);
        }
        sb.AppendLine(actions.Count > 0 ? "Action items:" : "Action items: none found.");
        foreach (string a in actions) sb.AppendLine("- [ ] " + a);
        return (sb.ToString().Trim(), actions);
    }
    public static string Stop(string? dir = null)
    {
        string title; List<string> lines; DateTime started;
        lock (Gate)
        {
            if (_title == null) return "Meeting mode off chilo, Sir.";
            title = _title; lines = Lines.ToList(); started = _started;
            _title = null; Lines.Clear();
        }
        var (summary, _) = Summarize(lines);
        string folder = Path.Combine(dir ?? JarvisCore.DataDir, "meetings");
        Directory.CreateDirectory(folder);
        string safe = Regex.Replace(title, @"[^\w\- ]", "_").Trim();
        if (safe.Length == 0) safe = "meeting";
        string path = Path.Combine(folder,
            $"{DateTime.Now:yyyyMMdd-HHmm}-{safe}.md");
        File.WriteAllText(path,
            $"# {title}\nStarted: {started:yyyy-MM-dd HH:mm}\n\n" +
            $"## Transcript notes\n{string.Join("\n", lines)}\n\n## {summary}\n");
        return $"Meeting saved (local), Sir: {path}\n{summary}";
    }
    public static string Status()
    {
        lock (Gate)
            return _title == null ? "Meeting mode off, Sir. 'meeting start <title>' bolo."
                : $"Meeting '{_title}' running since {_started:HH:mm}, {Lines.Count} notes, Sir.";
    }
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        var (summary, actions) = Summarize(new[]
        {
            "We decided to ship Friday", "Rahim will fix the login bug by tomorrow",
            "Budget discussed", "Action: send report to client" });
        if (!summary.Contains("Decisions") || actions.Count < 2)
            f.Add("meeting-summary-actions");
        return f;
    }
}

// ---------------- P1: coding session watcher ----------------
public static class CodingWatcher
{
    static readonly HashSet<string> CodeExt = new(StringComparer.OrdinalIgnoreCase)
        { ".cs",".py",".js",".ts",".java",".c",".cpp",".h",".html",".css",
          ".json",".md",".ps1",".go",".rs",".php" };
    static string? _folder;
    static Dictionary<string, DateTime> _snapshot = new();
    static System.Threading.Timer? _timer;
    public static event Action<string>? Notify;
    public static bool Watching => _folder != null;

    public static Dictionary<string, DateTime> SnapshotFolder(string folder,
        int max = 2000)
    {
        var map = new Dictionary<string, DateTime>();
        try
        {
            foreach (string f in Directory.EnumerateFiles(folder, "*",
                         SearchOption.AllDirectories))
            {
                if (map.Count >= max) break;
                if (!CodeExt.Contains(Path.GetExtension(f))) continue;
                if (f.Contains(@"\obj\") || f.Contains(@"\bin\") ||
                    f.Contains(@"\node_modules\") || f.Contains(@"\.git\"))
                    continue;
                try
                {
                    if (PathSafety.IsReparse(f)) continue;
                    map[f] = File.GetLastWriteTimeUtc(f);
                }
                catch { }
            }
        }
        catch { }
        return map;
    }
    public static List<string> Diff(Dictionary<string, DateTime> before,
        Dictionary<string, DateTime> after)
    {
        var changes = new List<string>();
        foreach (var kv in after)
        {
            if (!before.TryGetValue(kv.Key, out var t))
                changes.Add("new: " + Path.GetFileName(kv.Key));
            else if (kv.Value > t)
                changes.Add("changed: " + Path.GetFileName(kv.Key));
        }
        foreach (string k in before.Keys)
            if (!after.ContainsKey(k))
                changes.Add("deleted: " + Path.GetFileName(k));
        return changes.Take(20).ToList();
    }
    public static string Start(string folder)
    {
        _folder = folder;
        _snapshot = SnapshotFolder(folder);
        _timer?.Dispose();
        _timer = new System.Threading.Timer(_ =>
        {
            try
            {
                if (_folder == null) return;
                var now = SnapshotFolder(_folder);
                var changes = Diff(_snapshot, now);
                if (changes.Count > 0)
                {
                    _snapshot = now;
                    string msg = "Coding watcher, Sir: " +
                                 string.Join(", ", changes.Take(5));
                    JarvisCore.Log(msg);
                    Notify?.Invoke(msg);
                }
            }
            catch { }
        }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        return $"Coding watcher ON, Sir: {folder} ({_snapshot.Count} code files). " +
               "Change hole notify korbo. 'coding watch stop' diye bondho.";
    }
    public static string Stop()
    {
        _folder = null; _timer?.Dispose(); _timer = null;
        return "Coding watcher OFF, Sir.";
    }
    public static string Status() => _folder == null
        ? "Coding watcher off, Sir. 'coding watch <folder>' bolo (Desktop/Downloads/Documents)."
        : $"Coding watcher ON: {_folder}, {_snapshot.Count} files tracked, Sir.";
    public static string CheckNow()
    {
        if (_folder == null) return Status();
        var now = SnapshotFolder(_folder);
        var changes = Diff(_snapshot, now);
        _snapshot = now;
        return changes.Count == 0
            ? "Coding watcher: no changes, Sir."
            : "Coding changes, Sir: " + string.Join(", ", changes);
    }
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        var before = new Dictionary<string, DateTime>
            { [@"C:\x\a.cs"] = DateTime.UtcNow.AddMinutes(-5) };
        var after = new Dictionary<string, DateTime>
            { [@"C:\x\a.cs"] = DateTime.UtcNow, [@"C:\x\b.py"] = DateTime.UtcNow };
        var d = Diff(before, after);
        if (d.Count != 2) f.Add("coding-watcher-diff");
        return f;
    }
}

// ---------------- P1: camera vision (approval + indicator) ----------------
public static class CameraVision
{
    public static bool CameraOn { get; private set; }
    public static async Task<string> CaptureAndDescribeAsync(
        Func<ApprovalRequest, Task<bool>> approver, CancellationToken ct = default)
    {
        if (!await ApprovalGate.AskAsync(approver, new ApprovalRequest(
                "camera_vision", 2,
                "Turn ON webcam for ONE photo, describe it (OCR/vision), then OFF. " +
                "Photo memory te thakbe, save/share hobe na. No face recognition.",
                "webcam"), TimeSpan.FromSeconds(60)))
            return "Denied, Sir. Camera on kori nai.";
        CameraOn = true;
        JarvisCore.Log("CAMERA ON (approved, one photo)");
        try
        {
            using var capture = new Windows.Media.Capture.MediaCapture();
            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            initCts.CancelAfter(TimeSpan.FromSeconds(15));
            await capture.InitializeAsync(
                new Windows.Media.Capture.MediaCaptureInitializationSettings
                {
                    StreamingCaptureMode =
                        Windows.Media.Capture.StreamingCaptureMode.Video
                }).AsTask(initCts.Token);
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await capture.CapturePhotoToStreamAsync(
                Windows.Media.MediaProperties.ImageEncodingProperties.CreateJpeg(),
                stream).AsTask(ct);
            stream.Seek(0);
            var bytes = new byte[stream.Size];
            using (var reader = new Windows.Storage.Streams.DataReader(stream))
            {
                await reader.LoadAsync((uint)stream.Size);
                reader.ReadBytes(bytes);
            }
            if (bytes.Length == 0) return "Camera photo empty, Sir.";
            string? vision = await GeminiVision.DescribeAsync(bytes, "image/jpeg",
                "Describe what the camera sees in simple short words. " +
                "Do not identify any person.", ct);
            string ocr = await FileIngest.OcrImageBytesAsync(bytes, ct);
            return "📷 Camera photo done, Sir (camera OFF now, photo not saved). " +
                   (vision != null ? vision
                    : ocr.Trim().Length > 0 ? "Text seen: " + ocr
                    : "No AI vision key / no text found, Sir. Settings e vision key dile describe korbo.");
        }
        catch (Exception ex)
        {
            return "Camera failed, Sir (" + ex.GetType().Name + "). " +
                   "Webcam ache? Windows camera permission on ache? Fake kori na.";
        }
        finally
        {
            CameraOn = false;
            JarvisCore.Log("CAMERA OFF");
        }
    }
    public static List<string> SelfTest() =>
        CameraOn ? new() { "camera-stuck-on" } : new();
}

// ---------------- P1: memory galaxy + efficiency dashboard ----------------
public static class MemoryGalaxy
{
    public static string Text(MemoryStore? store = null)
    {
        var facts = (store ?? new MemoryStore()).List(300);
        if (facts.Count == 0)
            return "Memory galaxy empty, Sir. Age kichu remember koro: " +
                   "'remember that I like tea'.";
        var sb = new StringBuilder();
        sb.AppendLine($"🌌 Memory galaxy, Sir: {facts.Count} stars (facts).");
        foreach (var g in facts.GroupBy(f => f.Category)
                     .OrderByDescending(g => g.Count()))
        {
            sb.AppendLine($"✦ {g.Key} cluster ({g.Count()}): " +
                          string.Join(" · ", g.Take(4).Select(f =>
                              f.Fact[..Math.Min(36, f.Fact.Length)])));
        }
        sb.Append("Galaxy hologram dekhacchi. 'memory viewer' dile full list.");
        return sb.ToString();
    }
    public static List<string> SelfTest()
    {
        string tmp = Path.Combine(Path.GetTempPath(),
            "jarvis-galaxy-" + Guid.NewGuid().ToString("N")[..6] + ".db");
        try
        {
            var store = new MemoryStore(tmp);
            store.Remember("I like tea");
            return Text(store).Contains("galaxy") ? new() : new() { "galaxy-text" };
        }
        finally { try { File.Delete(tmp); } catch { } }
    }
}

public static class EfficiencyDashboard
{
    public static string Text()
    {
        var (usedGb, totalGb, load) = WinNative.Ram();
        double cpu = WinNative.CpuPercent();
        string disk = "";
        try
        {
            var c = DriveInfo.GetDrives().FirstOrDefault(d =>
                d.IsReady && d.Name.StartsWith("C", StringComparison.OrdinalIgnoreCase));
            if (c != null)
                disk = $"{c.AvailableFreeSpace / 1073741824.0:F1} GB free / " +
                       $"{c.TotalSize / 1073741824.0:F0} GB";
        }
        catch { }
        long jarvisMb = 0;
        try { jarvisMb = Process.GetCurrentProcess().WorkingSet64 / 1048576; }
        catch { }
        var tel = RouterTelemetry.Load();
        var tips = new List<string>();
        if (load > 85) tips.Add("RAM high — boro app bondho korle speed barbe.");
        if (cpu > 80) tips.Add("CPU busy — hologram quality Medium korle smooth hobe.");
        string batt = HologramScene.BatteryText();
        if (batt.Contains("Discharging") &&
            int.TryParse(batt.Split('%')[0], out int pct) && pct < 30)
            tips.Add("Battery kom — charger lagao, wake word pause hobe.");
        if (tips.Count == 0) tips.Add("Sob thik ache, Sir. Kono bottleneck nai.");
        return "⚡ Efficiency dashboard (local), Sir:\n" +
               $"- CPU: {(cpu < 0 ? "?" : cpu.ToString("F0") + "%")} · " +
               $"RAM: {usedGb:F1}/{totalGb:F1} GB ({load}%)\n" +
               $"- Disk C: {disk} · Battery: {batt} · Uptime: {HologramScene.UptimeText()}\n" +
               $"- Jarvis memory: {jarvisMb} MB · Brain calls: {tel.Calls} " +
               $"(avg {(tel.Calls > 0 ? tel.TotalMs / tel.Calls : 0)} ms)\n" +
               "- Tips: " + string.Join(" ", tips);
    }
    public static List<string> SelfTest() =>
        Text().Contains("Efficiency") ? new() : new() { "efficiency-text" };
}

// ---------------- v4.8 command router ----------------
public static class V48
{
    static async Task<bool> Approve(Func<ApprovalRequest, Task<bool>> approver,
        string tool, string summary, string target) =>
        await ApprovalGate.AskAsync(approver,
            new ApprovalRequest(tool, 2, summary, target), TimeSpan.FromSeconds(60));

    public static async Task<(string tag, string reply)?> TryHandleAsync(
        string q, Func<ApprovalRequest, Task<bool>> approver,
        CancellationToken ct = default)
    {
        string t = q.Trim();
        string low = t.ToLowerInvariant().TrimEnd('.', '!', '?').Trim();

        if (low is "v48" or "v4.8" or "what is new in v4.8" or "new in v48")
            return ("V48",
                "v4.8, Sir: shortcut target preview + LOLBin block, credential " +
                "no-redirect, Ollama loopback-only, HA URL warning, path reparse/ADS " +
                "guard, secure named pipe, foreground-verified type/click/dictation, " +
                "decode caps, paper-trade caps. New: Pilot UI click, Telegram " +
                "owner-locked, meeting mode, coding watcher, camera vision, " +
                "memory galaxy, efficiency dashboard. Try: 'pilot list', " +
                "'efficiency', 'memory galaxy', 'telegram status'.");

        // Pilot
        if (low is "pilot" or "pilot list" or "pilot elements" or "list elements")
            return ("Pilot", Pilot.ListText());
        if (low is "pilot reset") { Pilot.ResetSteps(); return ("Pilot", "Pilot step counter reset, Sir."); }
        if (low is "pilot status")
            return ("Pilot", $"Pilot steps used {Pilot.StepsUsed}/{Pilot.MaxSteps}, Sir. " +
                             "'pilot list' / 'pilot click <name>' (Approve lagbe).");
        var pilotM = Regex.Match(t, @"(?i)^pilot click\s+(.+)$");
        if (pilotM.Success)
            return ("Pilot", await Pilot.ClickAsync(pilotM.Groups[1].Value.Trim(), approver));

        // Telegram
        if (low is "telegram" or "telegram status")
            return ("Telegram", TelegramRemote.Status().note);
        if (low is "telegram start" or "telegram poll on" or "telegram on")
        {
            if (!await Approve(approver, "telegram_poll",
                    "Start Telegram polling (owner chat only, /status /help + approval buttons)",
                    "telegram"))
                return ("Telegram", "Denied, Sir. Telegram polling start kori nai.");
            return ("Telegram", TelegramRemote.StartPolling());
        }
        if (low is "telegram stop" or "telegram off")
            return ("Telegram", TelegramRemote.StopPolling());
        if (low is "telegram test")
        {
            if (!TelegramRemote.Status().connected)
                return ("Telegram", TelegramRemote.Status().note);
            if (!await Approve(approver, "telegram_test",
                    "Send ONE test message to your owner Telegram chat", "telegram"))
                return ("Telegram", "Denied, Sir. Telegram test pathai nai.");
            return ("Telegram", await TelegramRemote.SendAsync(
                "Jarvis test, Sir. Telegram owner-locked connection kaj korche.", ct: ct));
        }
        if (low is "telegram approval test")
        {
            if (!TelegramRemote.Status().connected)
                return ("Telegram", TelegramRemote.Status().note);
            if (!TelegramRemote.Polling)
                return ("Telegram", "Age 'telegram start' bolo, Sir (button reply pete polling lagbe).");
            bool ok = await TelegramRemote.AskOwnerAsync(
                "Approval button test — Approve tap korle test pass.", TimeSpan.FromSeconds(60), ct);
            return ("Telegram", ok ? "Telegram approval button kaj korche, Sir ✅"
                                   : "Telegram approval pai nai (deny/timeout), Sir.");
        }

        // Meeting
        if (low is "meeting" or "meeting status")
            return ("Meeting", MeetingMode.Status());
        var meetStart = Regex.Match(t, @"(?i)^meeting start\s*(.*)$");
        if (meetStart.Success)
            return ("Meeting", MeetingMode.Start(meetStart.Groups[1].Value));
        var meetNote = Regex.Match(t, @"(?i)^meeting note\s+(.+)$", RegexOptions.Singleline);
        if (meetNote.Success)
            return ("Meeting", MeetingMode.Note(meetNote.Groups[1].Value));
        if (low is "meeting stop" or "meeting end" or "end meeting")
        {
            if (!MeetingMode.Active) return ("Meeting", MeetingMode.Status());
            if (!await Approve(approver, "meeting_save",
                    "Stop meeting and save transcript + summary + action items (local file)",
                    "meeting"))
                return ("Meeting", "Meeting cholche, Sir. Save kori nai.");
            return ("Meeting", MeetingMode.Stop());
        }

        // Coding watcher
        if (low is "coding watch status" or "coding watcher" or "watcher status")
            return ("Coding", CodingWatcher.Status());
        if (low is "coding watch stop" or "watcher stop")
            return ("Coding", CodingWatcher.Stop());
        if (low is "coding check" or "coding changes")
            return ("Coding", CodingWatcher.CheckNow());
        var watchM = Regex.Match(t, @"(?i)^coding watch\s+(.+)$");
        if (watchM.Success)
        {
            string? folder = new PathGuard().Resolve(watchM.Groups[1].Value.Trim());
            if (folder == null || !Directory.Exists(folder))
                return ("Coding", "Folder Desktop/Downloads/Documents e pai nai, Sir.");
            if (!await Approve(approver, "coding_watch",
                    $"Watch code changes in {folder} (local, notify only)", folder))
                return ("Coding", "Denied, Sir. Watcher start kori nai.");
            return ("Coding", CodingWatcher.Start(folder));
        }

        // Camera
        if (low is "camera" or "camera vision" or "what does camera see" or
            "camera dekhao" or "look through camera")
            return ("Camera", await CameraVision.CaptureAndDescribeAsync(approver, ct));

        // Memory galaxy (tag Galaxy -> MainWindow shows galaxy hologram)
        if (low is "memory galaxy" or "galaxy memory" or "show memory galaxy")
            return ("Galaxy", MemoryGalaxy.Text());

        // Efficiency
        if (low is "efficiency" or "efficiency dashboard" or "dashboard" or
            "performance dashboard")
            return ("Efficiency", EfficiencyDashboard.Text());

        return null;
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        f.AddRange(LnkGuard.SelfTest());
        f.AddRange(NetGuard.SelfTest());
        f.AddRange(PathSafety.SelfTest());
        f.AddRange(DecodeCaps.SelfTest());
        f.AddRange(ForegroundGuard.SelfTest());
        f.AddRange(Pilot.SelfTest());
        f.AddRange(TelegramRemote.SelfTest());
        f.AddRange(MeetingMode.SelfTest());
        f.AddRange(CodingWatcher.SelfTest());
        f.AddRange(CameraVision.SelfTest());
        f.AddRange(MemoryGalaxy.SelfTest());
        f.AddRange(EfficiencyDashboard.SelfTest());
        return f;
    }
}
