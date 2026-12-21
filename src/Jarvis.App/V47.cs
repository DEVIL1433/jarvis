using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.App;

// v4.7.0 long mission: security hardening (H2-H8, M5/M7/M8/M10) +
// P0 features (redaction, dictation dictionary/history, MCP catalog,
// monitor agents, local RAG, voice-ID filter, memory viewer/graph,
// local router telemetry). Approval gates remain; nothing here can
// run shell, bypass approval, or send data anywhere new. Telemetry
// and RAG are local-only and opt-in where they store content.

// ---------------- H7: secret redaction gate ----------------
public static class SecretRedactor
{
    public const string Mask = "•••";
    static readonly (Regex rx, string rep)[] Rules =
    {
        // labelled secrets: password=..., otp: 123456, api key is ...
        (new Regex(@"(?i)\b(password|passwd|pwd|otp|one[- ]time code|pin|api[- ]?key|access[- ]?token|auth[- ]?token|token|secret|client[- ]?secret|private[- ]?key)\b(\s*(?:is|:|=)\s*)(\S+)", RegexOptions.Compiled), "$1$2" + Mask),
        (new Regex(@"(?i)\bBearer\s+[A-Za-z0-9._\-]{8,}", RegexOptions.Compiled), "Bearer " + Mask),
        (new Regex(@"\bsk-[A-Za-z0-9_\-]{16,}\b", RegexOptions.Compiled), Mask),
        (new Regex(@"\bgh[pousr]_[A-Za-z0-9]{20,}\b", RegexOptions.Compiled), Mask),
        (new Regex(@"\bsk-ant-[A-Za-z0-9_\-]{16,}\b", RegexOptions.Compiled), Mask),
        (new Regex(@"\bgsk_[A-Za-z0-9_\-]{16,}\b", RegexOptions.Compiled), Mask),
        (new Regex(@"\bxai-[A-Za-z0-9_\-]{16,}\b", RegexOptions.Compiled), Mask),
        (new Regex(@"\bgithub_pat_[A-Za-z0-9_]{20,}\b", RegexOptions.Compiled), Mask),
        (new Regex(@"\bAKIA[A-Z0-9]{16}\b", RegexOptions.Compiled), Mask),
        (new Regex(@"\bAIza[A-Za-z0-9_\-]{20,}\b", RegexOptions.Compiled), Mask),
        (new Regex(@"\bxox[baprs]-[A-Za-z0-9\-]{10,}\b", RegexOptions.Compiled), Mask),
        // JWT shape
        (new Regex(@"\beyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\b", RegexOptions.Compiled), Mask),
        // PEM private key block
        (new Regex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled), Mask),
        // URL userinfo password
        (new Regex(@"(?i)(https?://[^/\s:@]+:)[^@\s/]+(@)", RegexOptions.Compiled), "$1" + Mask + "$2"),
    };

    static bool Luhn(string digits)
    {
        int sum = 0; bool alt = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int d = digits[i] - '0';
            if (alt) { d *= 2; if (d > 9) d -= 9; }
            sum += d; alt = !alt;
        }
        return digits.Length >= 13 && sum % 10 == 0;
    }

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        string s = text;
        foreach (var (rx, rep) in Rules) s = rx.Replace(s, rep);
        // Card numbers: 13-19 digits (spaces/dashes allowed), Luhn-checked
        // so normal long numbers/dates are not destroyed.
        s = Regex.Replace(s, @"\b(?:\d[ \-]?){12,18}\d\b", m =>
        {
            string digits = Regex.Replace(m.Value, @"\D", "");
            return digits.Length is >= 13 and <= 19 && Luhn(digits)
                ? Mask + digits[^4..] : m.Value;
        });
        return s;
    }

    public static bool ContainsSecret(string? text) =>
        !string.IsNullOrEmpty(text) && Redact(text) != text;

    // v5.4 cloud-bound redaction: everything Redact does, plus
    // memory/mail/screen shapes that must not leave the PC in a cloud
    // prompt: Aadhaar-style 12-digit numbers, long OTP/PIN runs next
    // to their label, and email addresses in bulk context are kept
    // only when the user typed them in the current question (caller
    // redacts history/context, see Providers/Brain).
    public static string RedactForCloud(string? text)
    {
        string s = Redact(text);
        // Aadhaar: 4-4-4 digit groups (spaces or dashes).
        s = Regex.Replace(s, @"\b\d{4}[ \-]\d{4}[ \-]\d{4}\b", Mask);
        // Labelled codes with spaces: "otp is 4 8 2 9 1 3".
        s = Regex.Replace(s,
            @"(?i)\b(otp|pin|code)\b(\s*(?:is|:|=)\s*)(?:\d[ \-]?){4,8}\d",
            "$1$2" + Mask);
        return s;
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        C("redact-password", !Redact("my password is hunter2x ok").Contains("hunter2x"));
        C("redact-otp", !Redact("otp: 482913").Contains("482913"));
        C("redact-apikey", !Redact("api_key=sk-" + "abcdefghijklmnopqrstuv").Contains("sk-abc"));
        C("redact-bearer", !Redact("Authorization Bearer abcdefgh12345678").Contains("abcdefgh12345678"));
        C("redact-jwt", !Redact("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signaturepart123").Contains("eyJ"));
        C("redact-card", !Redact("card 4242 4242 4242 4242 end").Contains("4242 4242"));
        C("redact-keep-normal", Redact("lesson 5 subnet 192.168.1.0 in 2026") == "lesson 5 subnet 192.168.1.0 in 2026");
        C("redact-contains", ContainsSecret("token=abcdef123456") && !ContainsSecret("hello sir"));
        return f;
    }
}

// ---------------- H2: approval queue (one at a time, FIFO) ----------------
// Race before: a second AskApprovalAsync overwrote _approvalTcs, so the
// first request could be approved by a click meant for the second (or
// hang). Now requests queue; only the head is shown; resolving it can
// never complete another request. Emergency stop denies the whole queue.
public sealed class ApprovalQueue
{
    public sealed record Item(ApprovalRequest Req, TaskCompletionSource<bool> Tcs);
    readonly Queue<Item> _q = new();
    Item? _current;
    public int Pending { get { lock (_q) return _q.Count + (_current == null ? 0 : 1); } }
    public Item? Current { get { lock (_q) return _current; } }

    // Enqueue; returns (item, becameCurrent). Caller shows UI only when
    // becameCurrent; otherwise the item waits its turn.
    public (Item item, bool becameCurrent) Enqueue(ApprovalRequest req)
    {
        var item = new Item(req, new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_q)
        {
            if (_current == null) { _current = item; return (item, true); }
            _q.Enqueue(item);
            return (item, false);
        }
    }

    // Resolve ONLY the current item; returns next item to show, or null.
    public Item? ResolveCurrent(bool ok)
    {
        Item? done, next;
        lock (_q)
        {
            done = _current;
            _current = _q.Count > 0 ? _q.Dequeue() : null;
            next = _current;
        }
        done?.Tcs.TrySetResult(ok);
        return next;
    }

    // Timeout/deny a specific queued item without touching the current one.
    public bool Deny(Item item)
    {
        lock (_q)
        {
            if (_current == item) { /* caller resolves via ResolveCurrent */ return false; }
            var kept = _q.Where(x => x != item).ToList();
            if (kept.Count == _q.Count) return false;
            _q.Clear();
            foreach (var k in kept) _q.Enqueue(k);
        }
        item.Tcs.TrySetResult(false);
        return true;
    }

    public int DenyAll()
    {
        List<Item> all;
        lock (_q)
        {
            all = new List<Item>();
            if (_current != null) all.Add(_current);
            all.AddRange(_q);
            _current = null; _q.Clear();
        }
        foreach (var i in all) i.Tcs.TrySetResult(false);
        return all.Count;
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        var q = new ApprovalQueue();
        var (a, aCur) = q.Enqueue(new ApprovalRequest("a", 2, "A", "a"));
        var (b, bCur) = q.Enqueue(new ApprovalRequest("b", 2, "B", "b"));
        if (!aCur || bCur || q.Pending != 2) f.Add("approval-queue-order");
        var next = q.ResolveCurrent(true); // approve A only
        if (!a.Tcs.Task.IsCompletedSuccessfully || !a.Tcs.Task.Result) f.Add("approval-queue-a");
        if (b.Tcs.Task.IsCompleted) f.Add("approval-queue-b-not-resolved-by-a");
        if (next != b) f.Add("approval-queue-next-is-b");
        q.ResolveCurrent(false);
        if (!b.Tcs.Task.IsCompleted || b.Tcs.Task.Result) f.Add("approval-queue-b-deny");
        var (c, _) = q.Enqueue(new ApprovalRequest("c", 2, "C", "c"));
        var (d, _) = q.Enqueue(new ApprovalRequest("d", 2, "D", "d"));
        if (q.DenyAll() != 2 || c.Tcs.Task.Result || d.Tcs.Task.Result)
            f.Add("approval-queue-deny-all");
        return f;
    }
}

// ---------------- H3: phone LAN guard ----------------
public static class PhoneGuard
{
    public const int MaxBodyBytes = 8192;
    public const int MaxFails = 5;
    public static readonly TimeSpan Lockout = TimeSpan.FromMinutes(5);
    static readonly Dictionary<string, (int fails, DateTime until)> _state = new();

    public static bool IsLockedOut(string ip, DateTime? now = null)
    {
        lock (_state)
            return _state.TryGetValue(ip, out var s) && (now ?? DateTime.Now) < s.until;
    }
    public static void RecordFail(string ip, DateTime? now = null)
    {
        lock (_state)
        {
            var t = now ?? DateTime.Now;
            // Count fails inside a rolling lockout window; a stale
            // entry (window passed, not locked) starts fresh.
            int fails = 1;
            if (_state.TryGetValue(ip, out var s) &&
                (s.until == DateTime.MinValue || t < s.until.Add(Lockout)))
                fails = s.fails + 1;
            _state[ip] = (fails, fails >= MaxFails ? t.Add(Lockout) : DateTime.MinValue);
        }
    }
    public static void RecordSuccess(string ip) { lock (_state) _state.Remove(ip); }
    public static void ResetForTest() { lock (_state) _state.Clear(); }

    // CSRF: a cross-site form/fetch cannot set a custom header without a
    // CORS preflight (which this server never approves), and Origin, when
    // present, must match our own host. Same-origin phone page passes.
    public static bool CsrfOk(string? origin, string? referer, string? host,
        string? customHeader)
    {
        if (customHeader != "1") return false;
        foreach (string? v in new[] { origin, referer })
        {
            if (string.IsNullOrEmpty(v)) continue;
            if (!Uri.TryCreate(v, UriKind.Absolute, out var u)) return false;
            if (host == null || !u.Authority.Equals(host, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    // v5.4: plain http on the LAN is NOT encrypted. Anyone on the same
    // WiFi could read the PIN/session and commands. Said plainly in
    // the start reply, the phone page and Settings; risky commands
    // still need a human Approve on the PC itself.
    public const string PlaintextWarning =
        "Warning, Sir: phone control is plain http on your WiFi (not " +
        "encrypted). Use only your own trusted WiFi, turn it off when " +
        "done ('phone off'), and risky commands still need PC Approve.";

    static string NormPhone(string text) =>
        Regex.Replace((text ?? "").Trim().ToLowerInvariant(),
            @"\s+", " ").TrimEnd('.', '!', '?').Trim();

    // Commands a phone may NEVER run, even with PC approval: changing
    // the safety settings themselves, credentials, code execution and
    // self-update. These are PC-only.
    public static bool BlockedFromPhone(string text)
    {
        string t = NormPhone(text);
        return Regex.IsMatch(t,
            @"^(permission level|set permission|settings|open settings|safe mode|autostart|update jarvis|download update|run code|create .* model|export (memory|chat|training)|backup jarvis)\b") ||
               Regex.IsMatch(t,
            @"\b(api key|password|token|secret|otp|pin set|set pin|brain setup)\b.*\b(set|save|show|tell|what|give)\b");
    }

    // Phone may chat/ask, but anything that sends, posts, trades,
    // types, clicks, opens, deletes, reads private data or changes
    // PC/phone state needs a human Approve on the PC itself (wired in
    // MainWindow). v5.4: every real command phrasing is covered --
    // "facebook post: hi" and "phone off" used to slip past the old
    // keyword list ("post on facebook" / "phone control off" only).
    public static bool NeedsPcApproval(string text)
    {
        string t = NormPhone(text);
        if (BlockedFromPhone(t)) return true; // caller blocks outright
        return Regex.IsMatch(t,
            @"\b(gmail|inbox|read email|read mail|latest email|email poro|mail poro|send email|send mail|" +
            @"post on facebook|post to facebook|facebook post|post on instagram|post to instagram|instagram post|" +
            @"real buy|real sell|paper buy|paper sell|buy \S+ \d|sell \S+ \d|" +
            @"phone off|phone on|phone control|type |click |pilot click|open app|close window|focus |" +
            @"copy file|move file|rename file|delete file|delete |forget |remember that|search memory|what do you remember|" +
            @"screenshot|screen|camera|clipboard|lock pc|sleep pc|shutdown|shut down|restart pc|reboot|" +
            @"visit |open https?://|light on|light off|audit log|list windows|installed apps|scan |" +
            @"consolidate memory|memory clean|learn skill|install skill|enable skill|disable skill|run skill|run plugin|agent:)\b") ||
               Regex.IsMatch(t, @"^(open|visit|go to) \S+\.[a-z]{2,}");
    }

    // ---- v5.4 phone session: PIN is sent once, then a short-lived
    // random session token (hashed at rest in memory, bound to the
    // phone IP, 30 min sliding expiry) replaces it, so the PIN does
    // not ride every plaintext request. Stop() revokes all sessions.
    static readonly Dictionary<string, (string ip, DateTime until)> _sessions = new();
    public static readonly TimeSpan SessionTtl = TimeSpan.FromMinutes(30);

    public static string IssueSession(string ip, DateTime? now = null)
    {
        string token = Convert.ToHexString(
            RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(token)));
        lock (_sessions)
        {
            // Cap live sessions; drop expired ones first.
            var t = now ?? DateTime.Now;
            foreach (string k in _sessions
                         .Where(kv => kv.Value.until <= t)
                         .Select(kv => kv.Key).ToList())
                _sessions.Remove(k);
            if (_sessions.Count >= 4) _sessions.Clear();
            _sessions[hash] = (ip, t.Add(SessionTtl));
        }
        return token;
    }

    public static bool ValidateSession(string? token, string ip,
        DateTime? now = null)
    {
        if (string.IsNullOrEmpty(token) || token.Length != 64) return false;
        string hash = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(token)));
        lock (_sessions)
        {
            var t = now ?? DateTime.Now;
            if (!_sessions.TryGetValue(hash, out var s)) return false;
            if (t >= s.until)
            {
                _sessions.Remove(hash);
                return false;
            }
            // Wrong IP: refuse but keep the session, so a stray
            // request cannot kill the real phone's session.
            if (s.ip != ip) return false;
            _sessions[hash] = (ip, t.Add(SessionTtl)); // sliding
            return true;
        }
    }

    public static void RevokeSessions() { lock (_sessions) _sessions.Clear(); }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        ResetForTest();
        var now = new DateTime(2026, 12, 20, 2, 0, 0);
        for (int i = 0; i < MaxFails; i++) RecordFail("1.2.3.4", now);
        if (!IsLockedOut("1.2.3.4", now.AddMinutes(1))) f.Add("phone-lockout");
        if (IsLockedOut("1.2.3.4", now.AddMinutes(6))) f.Add("phone-lockout-expires");
        RecordSuccess("1.2.3.4");
        if (IsLockedOut("1.2.3.4", now)) f.Add("phone-lockout-clear");
        ResetForTest();
        if (!CsrfOk("http://192.168.1.5:8899", null, "192.168.1.5:8899", "1")) f.Add("phone-csrf-same-origin");
        if (CsrfOk("http://evil.example", null, "192.168.1.5:8899", "1")) f.Add("phone-csrf-cross-origin");
        if (CsrfOk(null, null, "192.168.1.5:8899", null)) f.Add("phone-csrf-header-required");
        if (!NeedsPcApproval("permission level full") || !NeedsPcApproval("gmail inbox") ||
            NeedsPcApproval("what is xss")) f.Add("phone-pc-approval-policy");
        // v5.4 bypass phrasings must need PC approval / be blocked.
        foreach (string cmd in new[]
                 {
                     "facebook post: hello", "instagram post hi",
                     "post to facebook hello", "phone off", "phone on",
                     "send mail to a@b.com", "type hello", "click 100 200",
                     "delete file x.txt", "real buy AAPL 1",
                     "open https://example.com", "lock pc",
                 })
            if (!NeedsPcApproval(cmd)) f.Add("phone-approval-" + cmd.Split(' ')[0]);
        if (NeedsPcApproval("what is the gold price") ||
            NeedsPcApproval("remind me to call mom in 30 minutes"))
            f.Add("phone-approval-safe-asks-free");
        if (!BlockedFromPhone("permission level full") ||
            !BlockedFromPhone("settings") ||
            !BlockedFromPhone("update jarvis") ||
            !BlockedFromPhone("run code") ||
            BlockedFromPhone("facebook post: hello"))
            f.Add("phone-blocked-pc-only");
        // Session: issue/validate/bind/expire/revoke.
        RevokeSessions();
        string tok = IssueSession("192.168.1.9", now);
        if (!ValidateSession(tok, "192.168.1.9", now.AddMinutes(5)) ||
            ValidateSession(tok, "192.168.1.10", now.AddMinutes(5)) ||
            ValidateSession("deadbeef", "192.168.1.9", now))
            f.Add("phone-session-bind");
        string tok2 = IssueSession("192.168.1.9", now);
        if (ValidateSession(tok2, "192.168.1.9", now.AddMinutes(31)))
            f.Add("phone-session-expires");
        RevokeSessions();
        if (ValidateSession(tok, "192.168.1.9", now))
            f.Add("phone-session-revoked");
        return f;
    }
}

// ---------------- H4: update download validation ----------------
public static class UpdateGuard
{
    public const long MaxBytes = 800L * 1024 * 1024;
    static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com", "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com",
    };
    public static bool HostAllowed(Uri u) =>
        u.Scheme == "https" && string.IsNullOrEmpty(u.UserInfo) &&
        u.Port == 443 && Hosts.Contains(u.Host);
    public static string? SafeAssetName(string? name)
    {
        string b = Path.GetFileName((name ?? "").Trim());
        return Regex.IsMatch(b, @"^JarvisNew-Setup-v\d+\.\d+\.\d+\.exe$")
            ? b : null;
    }
    public static bool DigestOk(string? digest) =>
        digest != null && Regex.IsMatch(digest.Trim(),
            @"^sha256:[0-9a-fA-F]{64}$");
    // Never overwrite an existing file in Downloads: pick a fresh name.
    public static string UniquePath(string dir, string name)
    {
        string dst = Path.Combine(dir, name);
        if (!File.Exists(dst)) return dst;
        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        for (int i = 1; ; i++)
        {
            string cand = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(cand)) return cand;
        }
    }
    // v5.4: re-hash the downloaded installer immediately before it is
    // launched (the approval wait is a TOCTOU window: the file in
    // Downloads could be swapped after the download-time check).
    public static async Task<bool> VerifyFileHashAsync(string path,
        string? digest, CancellationToken ct = default)
    {
        if (!DigestOk(digest) || !File.Exists(path)) return false;
        try
        {
            await using var fs = File.OpenRead(path);
            string hash = Convert.ToHexString(
                await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(hash),
                Encoding.ASCII.GetBytes(digest![7..].ToLowerInvariant()));
        }
        catch { return false; }
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        if (SafeAssetName("../../evil.exe") != null) f.Add("update-basename-traversal");
        if (SafeAssetName("JarvisNew-Setup-v4.7.0.exe") == null) f.Add("update-basename-ok");
        if (SafeAssetName("JarvisNew-Setup-v4.7.0.exe.exe") != null) f.Add("update-basename-double-ext");
        if (!DigestOk("sha256:" + new string('a', 64)) || DigestOk(null) ||
            DigestOk("sha256:xyz")) f.Add("update-digest-required");
        if (!HostAllowed(new Uri("https://github.com/x/y")) ||
            HostAllowed(new Uri("https://evil.example/x")) ||
            HostAllowed(new Uri("http://github.com/x")) ||
            HostAllowed(new Uri("https://github.com:8443/x")) ||
            HostAllowed(new Uri("https://user@github.com/x"))) f.Add("update-host-allowlist");
        // Re-hash before launch: good file passes, swapped file fails.
        string tmp = Path.Combine(Path.GetTempPath(),
            "jarvis-update-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            File.WriteAllText(tmp, "installer-bytes");
            string digest = "sha256:" + Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes("installer-bytes")))
                .ToLowerInvariant();
            bool okHash = VerifyFileHashAsync(tmp, digest)
                .GetAwaiter().GetResult();
            File.WriteAllText(tmp, "swapped-bytes!!");
            bool badHash = VerifyFileHashAsync(tmp, digest)
                .GetAwaiter().GetResult();
            if (!okHash || badHash ||
                VerifyFileHashAsync(tmp, null).GetAwaiter().GetResult())
                f.Add("update-rehash-before-launch");
        }
        finally { try { File.Delete(tmp); } catch { } }
        return f;
    }
}

// ---------------- H6: SSRF address classification ----------------
public static class SsrfGuard
{
    public static IPAddress Unwrap(IPAddress ip) =>
        ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    public static bool IsNonPublic(IPAddress raw)
    {
        IPAddress ip = Unwrap(raw);
        if (IPAddress.IsLoopback(ip)) return true;
        byte[] b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return b[0] == 0 || b[0] == 10 || b[0] == 127 ||
                (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||        // CGNAT
                (b[0] == 169 && b[1] == 254) ||                       // link-local/metadata
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                (b[0] == 192 && b[1] == 0 && b[2] == 0) ||            // 192.0.0.0/24
                (b[0] == 192 && b[1] == 0 && b[2] == 2) ||            // TEST-NET-1
                (b[0] == 192 && b[1] == 88 && b[2] == 99) ||          // 6to4 relay (deprecated)
                (b[0] == 192 && b[1] == 168) ||
                (b[0] == 198 && (b[1] == 18 || b[1] == 19)) ||        // benchmarking
                (b[0] == 198 && b[1] == 51 && b[2] == 100) ||         // TEST-NET-2
                (b[0] == 203 && b[1] == 0 && b[2] == 113) ||          // TEST-NET-3
                b[0] >= 224;                                          // multicast/reserved
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6Loopback) || ip.Equals(IPAddress.IPv6Any) ||
                ip.Equals(IPAddress.IPv6None)) return true;
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
                return true;
            if ((b[0] & 0xfe) == 0xfc) return true;                   // ULA fc00::/7
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8)
                return true;                                          // documentation
            // 6to4 / Teredo embed an IPv4: classify by the embedded one.
            if (b[0] == 0x20 && b[1] == 0x02)
                return IsNonPublic(new IPAddress(new[] { b[2], b[3], b[4], b[5] }));
            return false;
        }
        return true;
    }

    // Public https URL shape: https, port 443, no userinfo, real host.
    public static bool UrlShapeOk(Uri uri)
    {
        if (uri.Scheme != "https" || uri.Port != 443 ||
            !string.IsNullOrEmpty(uri.UserInfo) || uri.Host.Length == 0)
            return false;
        string host = uri.Host.TrimEnd('.').ToLowerInvariant();
        if (host is "localhost" || host.EndsWith(".local") ||
            host.EndsWith(".internal") || host.EndsWith(".lan") ||
            host.EndsWith(".home")) return false;
        if (IPAddress.TryParse(uri.Host, out var ip) && IsNonPublic(ip))
            return false;
        return true;
    }

    // v5.4 open_url (browser launch): https, no userinfo, and never a
    // private/localhost/metadata target. Non-443 public ports are
    // allowed here (a real site may use one); fetches Jarvis makes
    // itself stay 443-only via UrlShapeOk.
    public static bool BrowserUrlOk(Uri uri)
    {
        if (uri.Scheme != "https" || !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.Host.Length == 0)
            return false;
        string host = uri.Host.TrimEnd('.').ToLowerInvariant();
        if (host is "localhost" or "metadata.google.internal" ||
            host.EndsWith(".local") || host.EndsWith(".internal") ||
            host.EndsWith(".lan") || host.EndsWith(".home") ||
            host.EndsWith(".localhost"))
            return false;
        if (IPAddress.TryParse(uri.Host, out var ip) && IsNonPublic(ip))
            return false;
        return true;
    }

    // Resolve and require EVERY address public (a name that returns
    // one public + one private address is a rebinding attempt).
    public static async Task<IPAddress[]?> ResolvePublicAsync(
        string host, CancellationToken ct)
    {
        try
        {
            var addrs = await Dns.GetHostAddressesAsync(host, ct);
            if (addrs.Length == 0 || addrs.Any(IsNonPublic)) return null;
            return addrs;
        }
        catch { return null; }
    }

    public static async Task<bool> PublicHttpsAsync(Uri uri, CancellationToken ct)
    {
        if (!UrlShapeOk(uri)) return false;
        return await ResolvePublicAsync(uri.Host, ct) != null;
    }

    // v5.4 DNS-rebinding pinning: the socket connects ONLY to an
    // address that was resolved and validated public in the same
    // connect, so a second (rebound) DNS answer can never steer the
    // connection to a private IP. TLS SNI/certificate validation
    // still use the original host name (SocketsHttpHandler does TLS
    // after ConnectCallback with the request host). Redirects are
    // never auto-followed: callers re-validate every hop, and each
    // hop connects through this same pinned callback.
    // allowRedirect only for fixed public hosts (web search/price):
    // every redirect hop still connects through the pinned callback,
    // so a redirect to a private address is blocked at connect time.
    // User-URL fetchers keep manual hops + shape/host re-validation.
    public static HttpClient PinnedClient(int timeoutSec = 20,
        bool allowRedirect = false)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = allowRedirect,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (ctx, ct) =>
            {
                var addrs = await ResolvePublicAsync(
                    ctx.DnsEndPoint.Host, ct)
                    ?? throw new HttpRequestException(
                        "blocked: host resolves to a non-public address");
                Exception? last = null;
                foreach (var addr in addrs)
                {
                    var socket = new Socket(addr.AddressFamily,
                        SocketType.Stream, ProtocolType.Tcp)
                    { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(
                            new IPEndPoint(addr, ctx.DnsEndPoint.Port), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        last = ex;
                        socket.Dispose();
                        if (ct.IsCancellationRequested) throw;
                    }
                }
                throw last ?? new HttpRequestException("connect failed");
            },
        };
        return new HttpClient(handler)
            { Timeout = TimeSpan.FromSeconds(timeoutSec) };
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        string[] blocked = { "127.0.0.1", "10.0.0.5", "192.168.1.1", "172.16.0.1",
            "169.254.169.254", "100.64.1.1", "100.127.1.1", "0.0.0.0",
            "224.0.0.1", "198.18.0.1", "::1", "fe80::1", "fc00::1", "fd12::1",
            "::ffff:127.0.0.1", "::ffff:192.168.1.1", "::ffff:100.64.0.1",
            "2001:db8::1", "ff02::1" };
        foreach (string s in blocked)
            if (!IsNonPublic(IPAddress.Parse(s))) f.Add("ssrf-block-" + s);
        foreach (string s in new[] { "8.8.8.8", "1.1.1.1", "100.63.1.1", "2606:4700:4700::1111" })
            if (IsNonPublic(IPAddress.Parse(s))) f.Add("ssrf-allow-" + s);
        if (UrlShapeOk(new Uri("https://example.com:8443/x"))) f.Add("ssrf-port443");
        if (UrlShapeOk(new Uri("https://user:pass@example.com/x"))) f.Add("ssrf-userinfo");
        if (UrlShapeOk(new Uri("https://localhost/x"))) f.Add("ssrf-localhost");
        if (!UrlShapeOk(new Uri("https://example.com/x"))) f.Add("ssrf-public-ok");
        // v5.4 browser open_url shape.
        foreach (string bad in new[]
                 {
                     "https://localhost/x", "https://127.0.0.1/x",
                     "https://192.168.1.1/admin", "https://10.0.0.5/",
                     "https://169.254.169.254/latest/meta-data/",
                     "https://metadata.google.internal/",
                     "https://[::1]/", "https://router.local/",
                     "https://user:pass@example.com/",
                     "http://example.com/",
                 })
            if (BrowserUrlOk(new Uri(bad))) f.Add("open-url-block-" + bad);
        if (!BrowserUrlOk(new Uri("https://example.com/x")) ||
            !BrowserUrlOk(new Uri("https://example.com:8443/x")))
            f.Add("open-url-public-ok");
        using var pinned = PinnedClient(5);
        if (pinned.Timeout != TimeSpan.FromSeconds(5))
            f.Add("ssrf-pinned-client-made");
        return f;
    }
}

// ---------------- H8: LIKE escaping ----------------
public static class LikeEscape
{
    public static string Escape(string s) => s
        .Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
    public static List<string> SelfTest() =>
        Escape(@"a%b_c\d") == @"a\%b\_c\\d" ? new() : new() { "like-escape" };
}

// ---------------- Dictation dictionary / filler / history ----------------
public static class DictationPlus
{
    static string Dir(string? dir) => dir ?? JarvisCore.DataDir;
    static string DictPath(string? dir) => Path.Combine(Dir(dir), "dictation-dictionary.json");
    static string HistPath(string? dir) => Path.Combine(Dir(dir), "dictation-history.json");
    static readonly string[] Fillers = { "um", "uh", "erm", "hmm", "uhh", "umm" };

    public static Dictionary<string, string> Dictionary(string? dir = null)
    {
        try
        {
            if (File.Exists(DictPath(dir)))
                return JsonSerializer.Deserialize<Dictionary<string, string>>(
                    File.ReadAllText(DictPath(dir))) ?? new();
        }
        catch { }
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }
    public static void AddWord(string heard, string written, string? dir = null)
    {
        var d = Dictionary(dir);
        d[heard.Trim().ToLowerInvariant()] = written.Trim();
        Directory.CreateDirectory(Dir(dir));
        File.WriteAllText(DictPath(dir), JsonSerializer.Serialize(d,
            new JsonSerializerOptions { WriteIndented = true }));
    }
    // Filler removal + personal dictionary + spacing. Pure for tests.
    public static string Clean(string heard, string? dir = null)
    {
        string s = Regex.Replace((heard ?? "").Trim().Trim('"'), @"\s+", " ");
        foreach (string f in Fillers)
            s = Regex.Replace(s, $@"(?i)(^|\s){f}[,.]?(?=\s|$)", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        s = Regex.Replace(s, @"\s+([,.!?])", "$1");
        foreach (var kv in Dictionary(dir).OrderByDescending(k => k.Key.Length))
            s = Regex.Replace(s, $@"(?i)\b{Regex.Escape(kv.Key)}\b",
                kv.Value.Replace("$", "$$"));
        return s.Trim();
    }
    public static List<string> History(string? dir = null)
    {
        try
        {
            if (File.Exists(HistPath(dir)))
                return JsonSerializer.Deserialize<List<string>>(
                    File.ReadAllText(HistPath(dir))) ?? new();
        }
        catch { }
        return new();
    }
    public static void AddHistory(string text, string? dir = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var h = History(dir);
        h.Add(SecretRedactor.Redact(text.Trim()));
        if (h.Count > 20) h = h.Skip(h.Count - 20).ToList();
        Directory.CreateDirectory(Dir(dir));
        File.WriteAllText(HistPath(dir), JsonSerializer.Serialize(h,
            new JsonSerializerOptions { WriteIndented = true }));
    }
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        string tmp = Path.Combine(Path.GetTempPath(), "jarvis-dict-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(tmp);
        try
        {
            AddWord("dynamo", "DYNAMO", tmp);
            if (Clean("um hello dynamo uh sir", tmp) != "hello DYNAMO sir") f.Add("dictation-filler-dictionary");
            AddHistory("hello sir", tmp);
            if (History(tmp).Count != 1) f.Add("dictation-history");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        return f;
    }
}

// ---------------- MCP catalog (curated, import = disabled config) ----
public sealed record McpCatalogEntry(string Name, string Description,
    string Command, string[] Args, string Risk);
public static class McpCatalog
{
    // Curated well-known MCP servers. Import only writes config DISABLED;
    // enabling + starting still needs approval, and npx/uvx must already
    // be installed by the user (Jarvis never installs packages).
    public static readonly McpCatalogEntry[] Entries =
    {
        new("time", "Current time in any timezone (built-in, no install)",
            "{jarvisExe}", new[] { "--mcp-time" }, "low"),
        new("filesystem", "Read files inside Documents (built-in, read-only)",
            "{jarvisExe}", new[] { "--mcp-filesystem", "{documents}" }, "low"),
        new("memory", "Knowledge-graph memory (modelcontextprotocol server-memory, needs npx)",
            "npx", new[] { "-y", "@modelcontextprotocol/server-memory" }, "medium: writes its own memory file"),
        new("sequential-thinking", "Step-by-step reasoning helper (needs npx)",
            "npx", new[] { "-y", "@modelcontextprotocol/server-sequential-thinking" }, "low"),
        new("fetch", "Fetch web pages as markdown (needs uvx; SSRF risk — approval every call)",
            "uvx", new[] { "mcp-server-fetch" }, "high: network"),
        new("git", "Git repo read/status tools (needs uvx; point it at your repo)",
            "uvx", new[] { "mcp-server-git", "--repository", "{documents}" }, "medium: repo access"),
    };
    public static List<McpCatalogEntry> Filter(string query) =>
        Entries.Where(e => query.Length == 0 ||
            (e.Name + " " + e.Description).Contains(query,
                StringComparison.OrdinalIgnoreCase)).ToList();
    public static string Text(string query = "")
    {
        var list = Filter(query);
        if (list.Count == 0) return $"MCP catalog e '{query}' match nai, Sir. Say 'mcp catalog'.";
        return "MCP catalog, Sir (import = config e disabled hoye add hobe, " +
               "enable + start e Approve lagbe; npx/uvx age theke install thakte hobe):\n" +
               string.Join("\n", list.Select(e =>
                   $"- {e.Name} [{e.Risk}]: {e.Description}  (say 'mcp import {e.Name}')"));
    }
    // Merge one catalog entry into the settings JSON, disabled.
    public static string? Import(string name, string? dir = null)
    {
        var entry = Entries.FirstOrDefault(e =>
            e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return null;
        var settings = V42Settings.Load(dir);
        var (servers, err) = McpConfig.Parse(settings.McpConfigJson);
        if (err != null) return "MCP config problem, Sir: " + err;
        if (servers.Any(s => s.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)))
            return $"MCP '{entry.Name}' already in config, Sir. Say 'mcp status'.";
        // Rebuild JSON preserving existing servers (command/args/enabled).
        var map = new Dictionary<string, object>();
        foreach (var s in servers)
            map[s.Name] = new { command = s.Command, args = s.Args, enabled = s.Enabled };
        map[entry.Name] = new { command = entry.Command, args = entry.Args, enabled = false };
        settings.McpConfigJson = JsonSerializer.Serialize(
            new { mcpServers = map }, new JsonSerializerOptions { WriteIndented = true });
        settings.Save();
        return $"Imported MCP '{entry.Name}' DISABLED, Sir. Settings e enable kore " +
               $"'mcp tools {entry.Name}' bolo — start e Approve lagbe.";
    }
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        if (Filter("time").Count == 0 || Filter("zzzz").Count != 0) f.Add("mcp-catalog-filter");
        string tmp = Path.Combine(Path.GetTempPath(), "jarvis-mcpcat-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(tmp);
        try
        {
            string? r = Import("memory", tmp);
            var servers = McpConfig.Servers(V42Settings.Load(tmp));
            if (r == null || !servers.Any(s => s.Name == "memory" && !s.Enabled))
                f.Add("mcp-catalog-import-disabled");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        return f;
    }
}

// ---------------- Monitor agents (scheduled local notify) -----------
public sealed class MonitorSettings
{
    public bool Enabled { get; set; } = false; // opt-in
    public bool Battery { get; set; } = true;
    public bool Security { get; set; } = true;
    public bool Downloads { get; set; } = true;
    public bool Calendar { get; set; } = true;
    readonly string _dir;
    public MonitorSettings(string? dir = null) => _dir = dir ?? JarvisCore.DataDir;
    string JsonPath => Path.Combine(_dir, "monitor-settings.json");
    public static MonitorSettings Load(string? dir = null)
    {
        try
        {
            string p = Path.Combine(dir ?? JarvisCore.DataDir, "monitor-settings.json");
            if (File.Exists(p))
            {
                var v = JsonSerializer.Deserialize<MonitorSettings>(File.ReadAllText(p));
                if (v != null) return new MonitorSettings(dir)
                {
                    Enabled = v.Enabled, Battery = v.Battery,
                    Security = v.Security, Downloads = v.Downloads,
                    Calendar = v.Calendar,
                };
            }
        }
        catch { }
        return new MonitorSettings(dir);
    }
    public void Save()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JsonPath, JsonSerializer.Serialize(new
        { Enabled, Battery, Security, Downloads, Calendar },
            new JsonSerializerOptions { WriteIndented = true }));
    }
    public string Text() =>
        $"Monitor agents {(Enabled ? "ON" : "OFF")}, Sir: battery {(Battery ? "on" : "off")}, " +
        $"security {(Security ? "on" : "off")}, downloads {(Downloads ? "on" : "off")}, " +
        $"calendar {(Calendar ? "on" : "off")}. Local check every few minutes, " +
        "notify only on change. Say 'monitor on' / 'monitor off'.";
}

public sealed record MonitorSnapshot(int BatteryPct, bool Charging,
    int ListeningPorts, string? NewestDownload, string? NextCalendar);
public static class MonitorLogic
{
    // Pure decision: alerts for changes since last snapshot (throttling
    // is the caller's job). First snapshot never alerts.
    public static List<string> Decide(MonitorSettings s,
        MonitorSnapshot? prev, MonitorSnapshot now)
    {
        var alerts = new List<string>();
        if (!s.Enabled || prev == null) return alerts;
        if (s.Battery && !now.Charging && now.BatteryPct >= 0 &&
            now.BatteryPct <= 20 && prev.BatteryPct > 20)
            alerts.Add($"Battery {now.BatteryPct}%, Sir — charger lagao.");
        if (s.Security && now.ListeningPorts > prev.ListeningPorts)
            alerts.Add($"Security: listening ports {prev.ListeningPorts} -> {now.ListeningPorts}, Sir. " +
                       "Say 'listening ports' to check.");
        if (s.Downloads && now.NewestDownload != null &&
            now.NewestDownload != prev.NewestDownload)
            alerts.Add($"New download finished: {now.NewestDownload}, Sir.");
        if (s.Calendar && now.NextCalendar != null &&
            now.NextCalendar != prev.NextCalendar)
            alerts.Add($"Calendar soon: {now.NextCalendar}, Sir.");
        return alerts;
    }
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        var on = new MonitorSettings { Enabled = true };
        var prev = new MonitorSnapshot(50, false, 5, "a.zip", null);
        var now = new MonitorSnapshot(18, false, 7, "b.exe", "Class 10 AM");
        var alerts = Decide(on, prev, now);
        if (alerts.Count != 4) f.Add("monitor-decide-4");
        if (Decide(new MonitorSettings(), prev, now).Count != 0) f.Add("monitor-off-silent");
        if (Decide(on, null, now).Count != 0) f.Add("monitor-first-silent");
        return f;
    }
}

// ---------------- Local RAG (opt-in folder index, citations) --------
public sealed record RagChunk(string File, int Index, string Text);
public static class LocalRag
{
    static string IndexPath(string? dir) =>
        Path.Combine(dir ?? JarvisCore.DataDir, "rag-index.json");
    static readonly string[] Exts = { ".txt", ".md", ".cs", ".py", ".js", ".json", ".csv", ".log" };
    public const int MaxFiles = 200, MaxChunks = 4000;

    public static List<RagChunk> Chunk(string file, string text)
    {
        var chunks = new List<RagChunk>();
        string clean = SecretRedactor.Redact(text);
        for (int i = 0, idx = 0; i < clean.Length && chunks.Count < 200; i += 700, idx++)
        {
            string part = clean.Substring(i, Math.Min(900, clean.Length - i)).Trim();
            if (part.Length > 40) chunks.Add(new RagChunk(file, idx, part));
        }
        return chunks;
    }
    public static (int files, int chunks, string? error) IndexFolder(
        string folder, string? dir = null)
    {
        var guard = new PathGuard();
        string? full = guard.Resolve(folder, mustExist: false);
        // Resolve() maps bare names into Documents; require the result to
        // be an existing allowed directory either way.
        if (full == null || !Directory.Exists(full))
            return (0, 0, "folder Desktop/Downloads/Documents er bhitore hote hobe, Sir");
        var all = new List<RagChunk>();
        int files = 0;
        foreach (string path in Directory.EnumerateFiles(full, "*",
                     new EnumerationOptions
                     {
                         RecurseSubdirectories = true, MaxRecursionDepth = 3,
                         IgnoreInaccessible = true,
                     }))
        {
            if (files >= MaxFiles || all.Count >= MaxChunks) break;
            if (!Exts.Contains(Path.GetExtension(path).ToLowerInvariant())) continue;
            if (new FileInfo(path).Length > 2_000_000) continue;
            string name = Path.GetFileName(path);
            if (name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".dpapi", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                all.AddRange(Chunk(name, File.ReadAllText(path)));
                files++;
            }
            catch { }
        }
        Directory.CreateDirectory(dir ?? JarvisCore.DataDir);
        File.WriteAllText(IndexPath(dir), JsonSerializer.Serialize(all));
        return (files, all.Count, null);
    }
    public static List<RagChunk> Load(string? dir = null)
    {
        try
        {
            if (File.Exists(IndexPath(dir)))
                return JsonSerializer.Deserialize<List<RagChunk>>(
                    File.ReadAllText(IndexPath(dir))) ?? new();
        }
        catch { }
        return new();
    }
    public static string Search(string query, string? dir = null)
    {
        var chunks = Load(dir);
        if (chunks.Count == 0)
            return "Local RAG index empty, Sir. Say 'rag index documents' (Approve lagbe) — " +
                   "txt/md/code files only, sob local, internet e jay na.";
        var hits = chunks
            .Select(c => (c, score: TextVector.Rank(query, c.Text)))
            .Where(x => x.score > 0.05)
            .OrderByDescending(x => x.score).Take(3).ToList();
        if (hits.Count == 0) return $"RAG index e '{query}' match pai nai, Sir.";
        return "From your local files, Sir:\n" + string.Join("\n", hits.Select((h, i) =>
            $"[{i + 1}] {h.c.Text[..Math.Min(280, h.c.Text.Length)]}… " +
            $"({h.c.File} #{h.c.Index})"));
    }
    public static string Status(string? dir = null)
    {
        var c = Load(dir);
        return c.Count == 0
            ? "Local RAG: no index, Sir (opt-in). Say 'rag index documents'."
            : $"Local RAG: {c.Count} chunks from {c.Select(x => x.File).Distinct().Count()} files, Sir. " +
              "Say 'rag search <question>' or 'rag clear'.";
    }
    public static int Clear(string? dir = null)
    {
        int n = Load(dir).Count;
        try { File.Delete(IndexPath(dir)); } catch { }
        return n;
    }
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        string tmp = Path.Combine(Path.GetTempPath(), "jarvis-rag-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(tmp);
        try
        {
            var chunks = Chunk("notes.txt",
                "Subnetting splits a network into smaller parts. " +
                "A /24 mask gives 254 usable hosts for devices. " +
                "ARP finds the MAC address from an IP inside the LAN only.");
            File.WriteAllText(IndexPath(tmp), JsonSerializer.Serialize(chunks));
            string ans = Search("subnet mask hosts", tmp);
            if (!ans.Contains("notes.txt")) f.Add("rag-search-citation");
            if (!Status(tmp).Contains("chunks")) f.Add("rag-status");
            if (Clear(tmp) == 0 || Load(tmp).Count != 0) f.Add("rag-clear");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        return f;
    }
}

// ---------------- Voice ID (local speaker filter, honest limits) ----
// Simple MFCC-ish features: log-mel filterbank means over voiced frames.
// This is a convenience FILTER (ignore other voices), NOT security:
// recordings/replay can fool it, so it never gates approvals.
public static class VoiceId
{
    public const double Threshold = 0.82;
    static string ProfilePath(string? dir) =>
        Path.Combine(dir ?? JarvisCore.DataDir, "voice-id-profile.json");

    public static double[] Features(float[] samples, int sampleRate = 16000)
    {
        const int bands = 16, frame = 512;
        var sums = new double[bands];
        int used = 0;
        // Mel band edges 100Hz..7000Hz
        double Mel(double hz) => 2595 * Math.Log10(1 + hz / 700.0);
        double InvMel(double m) => 700 * (Math.Pow(10, m / 2595.0) - 1);
        var edges = Enumerable.Range(0, bands + 1)
            .Select(i => InvMel(Mel(100) + (Mel(7000) - Mel(100)) * i / bands)).ToArray();
        for (int start = 0; start + frame <= samples.Length; start += frame / 2)
        {
            double energy = 0;
            for (int i = 0; i < frame; i++) energy += samples[start + i] * samples[start + i];
            if (energy / frame < 0.0004) continue; // skip silence
            used++;
            for (int bnd = 0; bnd < bands; bnd++)
            {
                // Goertzel at band centre — cheap MFCC-ish band energy.
                double freq = (edges[bnd] + edges[bnd + 1]) / 2;
                double w = 2 * Math.PI * freq / sampleRate;
                double coeff = 2 * Math.Cos(w), s0 = 0, s1 = 0, s2 = 0;
                for (int i = 0; i < frame; i++)
                {
                    double win = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (frame - 1));
                    s0 = samples[start + i] * win + coeff * s1 - s2;
                    s2 = s1; s1 = s0;
                }
                double power = Math.Max(1e-12, s1 * s1 + s2 * s2 - coeff * s1 * s2);
                sums[bnd] += Math.Log(power);
            }
        }
        if (used == 0) return Array.Empty<double>();
        var mean = sums.Select(s => s / used).ToArray();
        double avg = mean.Average();
        var centred = mean.Select(v => v - avg).ToArray();
        double norm = Math.Sqrt(centred.Sum(v => v * v));
        return norm < 1e-9 ? Array.Empty<double>()
            : centred.Select(v => v / norm).ToArray();
    }
    public static double Similarity(double[] a, double[] b) =>
        a.Length == 0 || a.Length != b.Length ? 0
        : a.Zip(b, (x, y) => x * y).Sum();
    public static bool Enrol(float[] samples, string? dir = null)
    {
        var f = Features(samples);
        if (f.Length == 0) return false;
        Directory.CreateDirectory(dir ?? JarvisCore.DataDir);
        File.WriteAllText(ProfilePath(dir), JsonSerializer.Serialize(f));
        return true;
    }
    public static double[]? Profile(string? dir = null)
    {
        try
        {
            if (File.Exists(ProfilePath(dir)))
                return JsonSerializer.Deserialize<double[]>(File.ReadAllText(ProfilePath(dir)));
        }
        catch { }
        return null;
    }
    public static (bool enrolled, double score, bool match) Check(
        float[] samples, string? dir = null)
    {
        var p = Profile(dir);
        if (p == null) return (false, 0, false);
        double score = Similarity(p, Features(samples));
        return (true, score, score >= Threshold);
    }
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        float[] Tone(double hz, double seconds = 1.0)
        {
            var s = new float[(int)(16000 * seconds)];
            for (int i = 0; i < s.Length; i++)
                s[i] = (float)(0.5 * Math.Sin(2 * Math.PI * hz * i / 16000) +
                               0.3 * Math.Sin(2 * Math.PI * hz * 2 * i / 16000));
            return s;
        }
        string tmp = Path.Combine(Path.GetTempPath(), "jarvis-vid-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(tmp);
        try
        {
            if (!Enrol(Tone(140), tmp)) f.Add("voiceid-enrol");
            var same = Check(Tone(145), tmp);
            var diff = Check(Tone(320), tmp);
            if (!same.enrolled || same.score <= diff.score) f.Add("voiceid-similarity-order");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        return f;
    }
}

// ---------------- Memory viewer / graph list ------------------------
public static class MemoryGraph
{
    public static string Text(MemoryStore? store = null)
    {
        var facts = (store ?? new MemoryStore()).List(200);
        if (facts.Count == 0)
            return "Memory empty, Sir. Say 'remember that I like tea'.";
        var sb = new StringBuilder();
        sb.AppendLine($"Memory viewer, Sir: {facts.Count} facts.");
        foreach (var group in facts.GroupBy(f => f.Category).OrderBy(g => g.Key))
        {
            sb.AppendLine($"[{group.Key}] ({group.Count()})");
            foreach (var fact in group.Take(8))
                sb.AppendLine($"  - {fact.Fact}");
        }
        // Graph edges: facts sharing a meaningful keyword.
        var edges = new List<string>();
        for (int i = 0; i < facts.Count && edges.Count < 8; i++)
        for (int j = i + 1; j < facts.Count && edges.Count < 8; j++)
        {
            var shared = TextVector.Tokens(facts[i].Fact)
                .Intersect(TextVector.Tokens(facts[j].Fact))
                .Where(w => w.Length > 3).FirstOrDefault();
            if (shared != null)
                edges.Add($"  {facts[i].Fact[..Math.Min(40, facts[i].Fact.Length)]}" +
                          $" --{shared}--> {facts[j].Fact[..Math.Min(40, facts[j].Fact.Length)]}");
        }
        if (edges.Count > 0)
        {
            sb.AppendLine("Links:");
            foreach (string e in edges) sb.AppendLine(e);
        }
        sb.Append("Say 'search memory <word>', 'forget <word>', 'export memory'.");
        return sb.ToString();
    }
}

// ---------------- Local router telemetry (counts only) --------------
public static class RouterTelemetry
{
    static readonly object Gate = new();
    static string PathFor(string? dir) =>
        Path.Combine(dir ?? JarvisCore.DataDir, "router-telemetry.json");
    public sealed class Data
    {
        public bool Enabled { get; set; } = true;
        public Dictionary<string, int> Routes { get; set; } = new();
        public Dictionary<string, int> Brains { get; set; } = new();
        public long TotalMs { get; set; }
        public int Calls { get; set; }
    }
    public static Data Load(string? dir = null)
    {
        try
        {
            if (File.Exists(PathFor(dir)))
                return JsonSerializer.Deserialize<Data>(File.ReadAllText(PathFor(dir))) ?? new();
        }
        catch { }
        return new Data();
    }
    static void Save(Data d, string? dir)
    {
        Directory.CreateDirectory(dir ?? JarvisCore.DataDir);
        File.WriteAllText(PathFor(dir), JsonSerializer.Serialize(d));
    }
    // Counts + latency only. Never stores question/answer text.
    public static void Record(string route, string brain, long ms, string? dir = null)
    {
        lock (Gate)
        {
            try
            {
                var d = Load(dir);
                if (!d.Enabled) return;
                d.Routes[route] = d.Routes.GetValueOrDefault(route) + 1;
                d.Brains[brain] = d.Brains.GetValueOrDefault(brain) + 1;
                d.TotalMs += Math.Max(0, ms);
                d.Calls++;
                Save(d, dir);
            }
            catch { }
        }
    }
    public static string Text(string? dir = null)
    {
        var d = Load(dir);
        if (!d.Enabled) return "Router telemetry OFF, Sir (local counts only when on). Say 'telemetry on'.";
        if (d.Calls == 0) return "Router stats: no calls recorded yet, Sir (local only, no text stored).";
        string Top(Dictionary<string, int> m) => string.Join(", ",
            m.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"{kv.Key} {kv.Value}"));
        return $"Router stats (local only, counts — no question text stored), Sir:\n" +
               $"- Calls: {d.Calls}, avg {d.TotalMs / Math.Max(1, d.Calls)} ms\n" +
               $"- Routes: {Top(d.Routes)}\n- Brains: {Top(d.Brains)}\n" +
               "Say 'telemetry off' or 'telemetry reset'.";
    }
    public static void SetEnabled(bool on, string? dir = null)
    {
        lock (Gate) { var d = Load(dir); d.Enabled = on; Save(d, dir); }
    }
    public static void Reset(string? dir = null)
    {
        lock (Gate) Save(new Data { Enabled = Load(dir).Enabled }, dir);
    }
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        string tmp = Path.Combine(Path.GetTempPath(), "jarvis-tel-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(tmp);
        try
        {
            Record("price", "Web", 120, tmp);
            Record("question", "Ollama", 800, tmp);
            if (!Text(tmp).Contains("Calls: 2")) f.Add("telemetry-counts");
            SetEnabled(false, tmp);
            Record("price", "Web", 10, tmp);
            if (Load(tmp).Calls != 2) f.Add("telemetry-off-stops");
            Reset(tmp);
            if (Load(tmp).Calls != 0) f.Add("telemetry-reset");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        return f;
    }
}

// ---------------- v4.7 command router ----------------
public static class V47
{
    static async Task<bool> Approve(Func<ApprovalRequest, Task<bool>> approver,
        string tool, string summary, string target) =>
        await ApprovalGate.AskAsync(approver,
            new ApprovalRequest(tool, 2, summary, target), TimeSpan.FromSeconds(60));

    public static async Task<(string tag, string reply)?> TryHandleAsync(
        string q, Func<ApprovalRequest, Task<bool>> approver)
    {
        string t = q.Trim();
        string low = t.ToLowerInvariant().TrimEnd('.', '!', '?').Trim();

        if (low is "v47" or "v4.7" or "new features" or "what is new" or "security status v47")
            return ("V47",
                "v4.7, Sir: secret redaction gate (chat/memory/audit/log), approval queue fix, " +
                "phone LAN lockout+CSRF+8-char PIN, safe update download (digest/host/size), " +
                "SSRF hardening, forget approval, dictation dictionary/history, MCP catalog, " +
                "monitor agents, local RAG, voice-ID filter, memory viewer, router stats. " +
                "Try: 'memory viewer', 'router stats', 'mcp catalog', 'monitor on', 'rag status'.");

        // Redaction
        if (low is "redaction status" or "redaction" or "secret redaction")
            return ("Security",
                "Secret redaction ON, Sir: passwords/OTP/API keys/tokens/cards/JWT in chat, " +
                "memory, audit and logs are masked before saving. Clipboard audit = length only. " +
                "Try: 'redact my password is test123'.");
        var redactM = Regex.Match(t, @"(?i)^redact\s+(.+)$", RegexOptions.Singleline);
        if (redactM.Success)
            return ("Security", "Redacted, Sir: " + SecretRedactor.Redact(redactM.Groups[1].Value));

        // Dictation dictionary/history
        if (low is "dictation dictionary" or "dictation words")
        {
            var d = DictationPlus.Dictionary();
            return ("Dictation", d.Count == 0
                ? "Dictation dictionary empty, Sir. Say 'add dictation word dynamo = DYNAMO'. " +
                  "Filler words (um/uh) auto-remove hoy."
                : "Dictation dictionary, Sir:\n" + string.Join("\n",
                    d.Select(kv => $"- {kv.Key} -> {kv.Value}")));
        }
        var dictM = Regex.Match(t, @"(?i)^add dictation word\s+(.+?)\s*=\s*(.+)$");
        if (dictM.Success)
        {
            DictationPlus.AddWord(dictM.Groups[1].Value, dictM.Groups[2].Value);
            return ("Dictation",
                $"Saved, Sir: dictation e '{dictM.Groups[1].Value.Trim()}' shunle " +
                $"'{dictM.Groups[2].Value.Trim()}' likhbo.");
        }
        if (low is "dictation history" or "last dictation")
        {
            var h = DictationPlus.History();
            return ("Dictation", h.Count == 0
                ? "Dictation history empty, Sir. Ctrl+Shift+D diye bolo, history ekhane thakbe (last 20, local)."
                : "Dictation history (local), Sir:\n" + string.Join("\n",
                    h.AsEnumerable().Reverse().Take(10).Select(x => "- " + x)));
        }

        // MCP catalog
        if (low is "mcp catalog" or "mcp catalogue" or "mcp store")
            return ("MCP", McpCatalog.Text());
        var mcpCatM = Regex.Match(low, @"^mcp catalog (?:search )?(.+)$");
        if (mcpCatM.Success) return ("MCP", McpCatalog.Text(mcpCatM.Groups[1].Value.Trim()));
        var mcpImpM = Regex.Match(low, @"^mcp import\s+([a-z0-9_-]+)$");
        if (mcpImpM.Success)
        {
            string name = mcpImpM.Groups[1].Value;
            var entry = McpCatalog.Entries.FirstOrDefault(e => e.Name == name);
            if (entry == null) return ("MCP", $"MCP catalog e '{name}' nai, Sir. Say 'mcp catalog'.");
            if (!await Approve(approver, "mcp_import",
                    $"Import MCP '{entry.Name}' into config DISABLED. Command: {entry.Command} " +
                    $"{string.Join(" ", entry.Args)}. Risk: {entry.Risk}. " +
                    "Enable + start e abar Approve lagbe.",
                    entry.Name))
                return ("MCP", "Denied, Sir. MCP import kori nai.");
            return ("MCP", McpCatalog.Import(name) ?? "Import failed, Sir.");
        }

        // Monitor agents
        if (low is "monitor" or "monitor agents" or "monitor status")
            return ("Monitor", MonitorSettings.Load().Text());
        if (low is "monitor on" or "monitor agents on")
        {
            var s = MonitorSettings.Load(); s.Enabled = true; s.Save();
            return ("Monitor", "Monitor agents ON, Sir: battery/security/downloads/calendar " +
                               "local check, change hole notify korbo. " + s.Text());
        }
        if (low is "monitor off" or "monitor agents off")
        {
            var s = MonitorSettings.Load(); s.Enabled = false; s.Save();
            return ("Monitor", "Monitor agents OFF, Sir.");
        }

        // Local RAG
        if (low is "rag" or "rag status" or "local rag")
            return ("RAG", LocalRag.Status());
        if (low is "rag clear" or "rag off" or "clear rag")
        {
            if (!await Approve(approver, "rag_clear",
                    "Delete the local RAG index (your files are NOT deleted)", "JarvisNew RAG"))
                return ("RAG", "Cancelled, Sir. RAG index kept.");
            return ("RAG", $"RAG index cleared, Sir ({LocalRag.Clear()} chunks). Files untouched.");
        }
        var ragIdxM = Regex.Match(t, @"(?i)^rag index\s+(.+)$");
        if (ragIdxM.Success)
        {
            string folder = ragIdxM.Groups[1].Value.Trim();
            if (!await Approve(approver, "rag_index",
                    $"Index txt/md/code files in '{folder}' into local RAG " +
                    "(Desktop/Downloads/Documents only, secrets masked, nothing uploaded)",
                    folder))
                return ("RAG", "Denied, Sir. Index kori nai.");
            var (files, chunks, error) = LocalRag.IndexFolder(folder);
            return ("RAG", error ?? $"RAG indexed, Sir: {files} files, {chunks} chunks (local). " +
                                     "Say 'rag search <question>'.");
        }
        var ragSearchM = Regex.Match(t, @"(?i)^rag search\s+(.+)$");
        if (ragSearchM.Success)
            return ("RAG", LocalRag.Search(ragSearchM.Groups[1].Value.Trim()));

        // Voice ID (file-based enrol/check; filter only, not security)
        if (low is "voice id" or "voice id status" or "speaker id")
            return ("VoiceId", VoiceId.Profile() == null
                ? "Voice ID not enrolled, Sir. Documents e nijer voice er .wav rakho, " +
                  "bolo 'voice id enrol <file.wav>'. Eta filter only, security na — " +
                  "approval kokhono voice diye pass hoy na."
                : "Voice ID enrolled, Sir (local profile). 'voice id check <file.wav>' diye test koro. " +
                  "Filter only, security na.");
        var vidM = Regex.Match(t, @"(?i)^voice id (enrol|enroll|check)\s+(.+)$");
        if (vidM.Success)
        {
            string? path = new PathGuard().Resolve(vidM.Groups[2].Value.Trim());
            if (path == null || !path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                return ("VoiceId", "WAV file Desktop/Downloads/Documents e pai nai, Sir.");
            float[] samples;
            try { samples = VoiceService.ReadWavTo16kMono(path); }
            catch { return ("VoiceId", "WAV porte parlam na, Sir."); }
            if (vidM.Groups[1].Value.StartsWith("enro"))
            {
                if (!await Approve(approver, "voice_id_enrol",
                        $"Enrol voice-ID profile from {Path.GetFileName(path)} " +
                        "(local feature vector only, recording saved hoy na)",
                        Path.GetFileName(path)))
                    return ("VoiceId", "Denied, Sir. Enrol kori nai.");
                return ("VoiceId", VoiceId.Enrol(samples)
                    ? "Voice ID enrolled, Sir. Filter only — security hisebe use kori na."
                    : "Voice too quiet/short, Sir. Abar try koro.");
            }
            var (enrolled, score, match) = VoiceId.Check(samples);
            return ("VoiceId", !enrolled
                ? "Voice ID not enrolled, Sir. Age 'voice id enrol <file.wav>' bolo."
                : $"Voice match score {score:F2}, Sir — {(match ? "tomar voice mone hoy" : "onno voice mone hoy")} " +
                  "(filter only, proof na).");
        }

        // Memory viewer / graph
        if (low is "memory viewer" or "memory graph" or "show memory graph" or "memory map")
            return ("Memory", MemoryGraph.Text());

        // Router telemetry
        if (low is "router stats" or "telemetry" or "telemetry status" or "router telemetry")
            return ("Stats", RouterTelemetry.Text());
        if (low is "telemetry on") { RouterTelemetry.SetEnabled(true); return ("Stats", "Telemetry ON, Sir (local counts only)."); }
        if (low is "telemetry off") { RouterTelemetry.SetEnabled(false); return ("Stats", "Telemetry OFF, Sir."); }
        if (low is "telemetry reset") { RouterTelemetry.Reset(); return ("Stats", "Telemetry reset, Sir."); }

        return null;
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        f.AddRange(SecretRedactor.SelfTest().Select(x => "v47-" + x));
        f.AddRange(ApprovalQueue.SelfTest());
        f.AddRange(PhoneGuard.SelfTest());
        f.AddRange(UpdateGuard.SelfTest());
        f.AddRange(SsrfGuard.SelfTest());
        f.AddRange(LikeEscape.SelfTest());
        f.AddRange(DictationPlus.SelfTest());
        f.AddRange(McpCatalog.SelfTest());
        f.AddRange(MonitorLogic.SelfTest());
        f.AddRange(LocalRag.SelfTest());
        f.AddRange(VoiceId.SelfTest());
        f.AddRange(RouterTelemetry.SelfTest());
        return f;
    }
}
