using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Jarvis.App;

// v4.6.0 — full system control, safe approval-gated.
// Open any installed app, windows/type/click/media/file ops, email
// (Gmail API + optional SMTP/IMAP), website visit/read/summarize,
// Instagram/Facebook post, market info + paper trade + real-trade
// prepare-confirm only. Rules that never bend:
//  - shell/admin apps blocked, no shell commands ever
//  - risky actions (type/click/file write/send/post/trade) ALWAYS ask
//    approval with exact preview, at every permission level
//  - Safe level blocks risky writes; Normal asks; Full skips approval
//    only for low-risk open/focus/media
//  - tokens/passwords only from Settings (DPAPI), never chat/logs
//  - not connected = honest "not connected", never a fake success
//  - every action writes the tool audit log
//  - emergency stop (Ctrl+Shift+Esc / "stop all") cancels typing,
//    pending approval, voice and in-flight system-control work
public static class EmergencyStop
{
    static CancellationTokenSource _cts = new();
    static int _generation;
    public static CancellationToken Token => _cts.Token;
    public static int Generation => Volatile.Read(ref _generation);
    public static bool IsStopped(int generation) => generation != Generation;
    public static void StopAll()
    {
        Interlocked.Increment(ref _generation);
        var old = Interlocked.Exchange(ref _cts, new CancellationTokenSource());
        try { old.Cancel(); } catch { }
        JarvisCore.Log("emergency stop: system control cancelled");
    }
}

public sealed record Quote(string Symbol, double Price, string Source, string When);

public static class PaperTrade
{
    public const double StartBalance = 100000; // virtual rupees
    static SqliteConnection Open(string? dbPath)
    {
        string path = dbPath ?? JarvisCore.DbPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var c = new SqliteConnection($"Data Source={path}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS trade_watchlist(symbol TEXT PRIMARY KEY, added_at TEXT);
CREATE TABLE IF NOT EXISTS paper_account(id INTEGER PRIMARY KEY CHECK(id=1), balance REAL);
CREATE TABLE IF NOT EXISTS paper_positions(symbol TEXT PRIMARY KEY, qty REAL, avg_price REAL);
CREATE TABLE IF NOT EXISTS paper_trades(id INTEGER PRIMARY KEY, symbol TEXT, side TEXT, qty REAL, price REAL, created_at TEXT);
INSERT OR IGNORE INTO paper_account(id,balance) VALUES(1,$b);";
        cmd.Parameters.AddWithValue("$b", StartBalance);
        cmd.ExecuteNonQuery();
        return c;
    }
    public static string NormalizeSymbol(string s) =>
        Regex.Replace((s ?? "").Trim().ToUpperInvariant(), @"[^A-Z0-9.\-]", "");
    public static bool ValidSymbol(string s) =>
        Regex.IsMatch(NormalizeSymbol(s), @"^[A-Z0-9][A-Z0-9.\-]{0,14}$");
    public const int MaxWatchlist = 50;
    public const int MaxPositions = 50;
    public const double MaxQty = 100_000;
    public const double MaxPrice = 10_000_000;
    public static bool WatchAdd(string symbol, string? dbPath = null)
    {
        symbol = NormalizeSymbol(symbol);
        if (!ValidSymbol(symbol)) return false;
        if (WatchList(dbPath).Count >= MaxWatchlist &&
            !WatchList(dbPath).Contains(symbol)) return false; // cap
        using var c = Open(dbPath);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO trade_watchlist(symbol,added_at) VALUES($s,$d)";
        cmd.Parameters.AddWithValue("$s", symbol);
        cmd.Parameters.AddWithValue("$d", DateTimeOffset.Now.ToString("o"));
        return cmd.ExecuteNonQuery() > 0;
    }
    public static bool WatchRemove(string symbol, string? dbPath = null)
    {
        using var c = Open(dbPath);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM trade_watchlist WHERE symbol=$s";
        cmd.Parameters.AddWithValue("$s", NormalizeSymbol(symbol));
        return cmd.ExecuteNonQuery() > 0;
    }
    public static List<string> WatchList(string? dbPath = null)
    {
        using var c = Open(dbPath);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT symbol FROM trade_watchlist ORDER BY symbol";
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }
    public static double Balance(string? dbPath = null)
    {
        using var c = Open(dbPath);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT balance FROM paper_account WHERE id=1";
        return Convert.ToDouble(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
    public static List<(string symbol, double qty, double avg)> Positions(string? dbPath = null)
    {
        using var c = Open(dbPath);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT symbol,qty,avg_price FROM paper_positions WHERE qty>0 ORDER BY symbol";
        using var r = cmd.ExecuteReader();
        var list = new List<(string, double, double)>();
        while (r.Read()) list.Add((r.GetString(0), r.GetDouble(1), r.GetDouble(2)));
        return list;
    }
    // Returns (ok, message). Virtual money only; price injected by caller
    // (live quote in app, fixed price in selftest).
    public static (bool ok, string msg) Trade(string side, string symbol, double qty,
        double price, string? dbPath = null)
    {
        symbol = NormalizeSymbol(symbol);
        if (!ValidSymbol(symbol)) return (false, "Symbol thik nai, Sir.");
        if (!double.IsFinite(qty) || !double.IsFinite(price) ||
            qty <= 0 || price <= 0) return (false, "Qty/price thik nai, Sir.");
        if (qty > MaxQty || price > MaxPrice || qty * price > StartBalance * 10)
            return (false, $"Paper cap, Sir: max qty {MaxQty:N0}, max price {MaxPrice:N0}.");
        using var c = Open(dbPath);
        using var tx = c.BeginTransaction();
        double bal, held = 0, avg = 0;
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT balance FROM paper_account WHERE id=1";
            bal = Convert.ToDouble(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT qty,avg_price FROM paper_positions WHERE symbol=$s";
            cmd.Parameters.AddWithValue("$s", symbol);
            using var r = cmd.ExecuteReader();
            if (r.Read()) { held = r.GetDouble(0); avg = r.GetDouble(1); }
        }
        double cost = qty * price;
        if (side == "buy")
        {
            if (held == 0)
            {
                using var pc = c.CreateCommand(); pc.Transaction = tx;
                pc.CommandText = "SELECT COUNT(*) FROM paper_positions WHERE qty>0";
                if (Convert.ToInt32(pc.ExecuteScalar()) >= MaxPositions)
                    return (false, $"Paper positions cap ({MaxPositions}), Sir. Age kichu sell koro.");
            }
            if (cost > bal) return (false,
                $"Paper balance kom, Sir. Lagbe ₹{cost:N0}, ache ₹{bal:N0} (virtual).");
            bal -= cost;
            avg = held + qty > 0 ? (held * avg + cost) / (held + qty) : price;
            held += qty;
        }
        else
        {
            if (qty > held) return (false,
                $"Paper holding kom, Sir. {symbol} ache {held}, sell chaicho {qty}.");
            bal += cost; held -= qty;
            if (held <= 0) avg = 0;
        }
        void Exec(string sql, params (string, object)[] ps)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx; cmd.CommandText = sql;
            foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v);
            cmd.ExecuteNonQuery();
        }
        Exec("UPDATE paper_account SET balance=$b WHERE id=1", ("$b", bal));
        if (held > 0)
            Exec("INSERT INTO paper_positions(symbol,qty,avg_price) VALUES($s,$q,$a) " +
                 "ON CONFLICT(symbol) DO UPDATE SET qty=$q,avg_price=$a",
                 ("$s", symbol), ("$q", held), ("$a", avg));
        else Exec("DELETE FROM paper_positions WHERE symbol=$s", ("$s", symbol));
        Exec("INSERT INTO paper_trades(symbol,side,qty,price,created_at) VALUES($s,$side,$q,$p,$d)",
             ("$s", symbol), ("$side", side), ("$q", qty), ("$p", price),
             ("$d", DateTimeOffset.Now.ToString("o")));
        tx.Commit();
        return (true, $"Paper {side} done, Sir: {qty} × {symbol} @ {price:N2} = ₹{cost:N0} virtual. " +
                      $"Balance ₹{bal:N0}. Real taka na.");
    }
    public static void Reset(string? dbPath = null)
    {
        using var c = Open(dbPath);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM paper_positions; DELETE FROM paper_trades; " +
                          "UPDATE paper_account SET balance=$b WHERE id=1";
        cmd.Parameters.AddWithValue("$b", StartBalance);
        cmd.ExecuteNonQuery();
    }
    public static string PortfolioText(string? dbPath = null)
    {
        var pos = Positions(dbPath);
        string body = pos.Count == 0 ? "No paper positions."
            : string.Join("\n", pos.Select(p =>
                $"- {p.symbol}: {p.qty} @ avg {p.avg:N2} (cost ₹{p.qty * p.avg:N0})"));
        return $"Paper portfolio (virtual ₹{StartBalance:N0} start), Sir:\n" +
               $"Balance: ₹{Balance(dbPath):N0}\n{body}\n" +
               "Real taka na. Profit guarantee nai — eta practice only.";
    }
}

public static class MarketData
{
    static readonly HttpClient Http = NetGuard.CredentialClient(20);
    // Stooq free delayed quotes (no key). US symbols get .us suffix;
    // symbols already carrying a suffix (.NS/.BO/.US) pass through;
    // BTC-USD style crypto maps to btcusd.
    public static string StooqSymbol(string symbol)
    {
        string s = PaperTrade.NormalizeSymbol(symbol);
        if (s.EndsWith("-USD")) return s[..^4].ToLowerInvariant() + "usd";
        if (s.Contains('.')) return s.ToLowerInvariant();
        return s.ToLowerInvariant() + ".us";
    }
    public static Quote? ParseStooqCsv(string symbol, string csv)
    {
        try
        {
            var lines = csv.Trim().Split('\n');
            if (lines.Length < 2) return null;
            var f = lines[1].Trim().Split(',');
            // Symbol,Date,Time,Open,High,Low,Close,Volume
            if (f.Length < 7 || !double.TryParse(f[6], NumberStyles.Any,
                    CultureInfo.InvariantCulture, out double close) || close <= 0)
                return null;
            return new Quote(PaperTrade.NormalizeSymbol(symbol), close,
                "Stooq free delayed quote", f[1] + " " + f[2]);
        }
        catch { return null; }
    }
    public static async Task<Quote?> QuoteAsync(string symbol, CancellationToken ct = default)
        => await QuoteRawAsync(StooqSymbol(symbol), symbol, ct);
    // Raw Stooq symbol (xauusd gold, xagusd silver) with display label.
    public static async Task<Quote?> QuoteRawAsync(string stooqSymbol, string label,
        CancellationToken ct = default)
    {
        try
        {
            string url = "https://stooq.com/q/l/?s=" +
                Uri.EscapeDataString(stooqSymbol) + "&f=sd2t2ohlcv&h&e=csv";
            string csv = await Http.GetStringAsync(url, ct);
            var q = ParseStooqCsv(label, csv);
            return q == null ? null : q with { Symbol = label };
        }
        catch { return null; }
    }
}

public static class SystemControl
{
    // v5.4 pinned SSRF client: connect only to validated public IPs.
    static readonly HttpClient Http = SsrfGuard.PinnedClient(30);
    static void Audit(string tool, string summary, bool? approved, string result) =>
        new ToolStore().Audit(tool, summary, 2, approved, result);
    public static string Level() =>
        AssistantSettings.Load().PermissionLevel is "Safe" or "Full"
            ? AssistantSettings.Load().PermissionLevel : "Normal";
    static bool IsShellOrAdmin(string name)
    {
        string n = name.ToLowerInvariant();
        return new[] { "powershell", "cmd", "command prompt", "regedit",
            "registry editor", "windows terminal", "terminal", "msconfig",
            "services", "computer management", "event viewer", "wsl",
            "bash", "run as admin", "admin" }.Any(x => n.Contains(x));
    }
    public static bool ValidEmail(string s) =>
        s != null && !s.Contains('\r') && !s.Contains('\n') &&
        Regex.IsMatch(s, @"^[^@\s<>]+@[^@\s<>]+\.[^@\s<>]+$");
    // M5: header values can never carry CRLF (header injection).
    public static string HeaderSafe(string s) =>
        Regex.Replace(s ?? "", @"[\r\n]+", " ").Trim();
    public static string StatusText()
    {
        var s = AssistantSettings.Load();
        string St(bool ok) => ok ? "connected (saved in Settings)" : "not connected";
        string smtp = s.SmtpHost.Length > 0 && s.HasSecret("smtp-password") ? "configured" : "not configured";
        string imap = s.ImapHost.Length > 0 && s.HasSecret("imap-password") ? "configured" : "not configured";
        string broker = s.HasSecret("broker-token")
            ? "token saved, kintu broker API connected na - real order jabe na"
            : "not connected - real order jabe na";
        return "System control, Sir:\n" +
            $"- Permission: {Level()} (Safe = read/open only, Normal = approval, " +
            "Full = low-risk no-ask; send/post/trade/type/click ALWAYS approval)\n" +
            "- Gmail: " + St(s.HasSecret("gmail-token")) + "\n" +
            "- SMTP custom: " + smtp + " - IMAP custom: " + imap + "\n" +
            "- Facebook: " + St(s.HasSecret("facebook-token") && s.FacebookPageId.Length > 0) + "\n" +
            "- Instagram: " + St(s.HasSecret("instagram-token") && s.InstagramUserId.Length > 0) + "\n" +
            "- Broker (real trade): " + broker + "\n" +
            "- Emergency stop: Ctrl+Shift+Esc or bolo 'stop all'.\n" +
            "Bolo: 'system control help' sob command dekhte.";
    }
    public static string HelpText() =>
        "System control commands, Sir:\n" +
        "PC: list apps · open app <name> · list windows · focus <name> · close window <name> · type <text> · click <x> <y> · media play/next/previous\n" +
        "File: copy file <name> to <folder/name> · move file ... · rename file <name> to <new> · delete file <name> (recycle bin, approval)\n" +
        "Email: gmail inbox · read email · read email 2 · summarize inbox · send email to a@b.com subject Hi body Hello\n" +
        "Web: visit website example.com · read website example.com · summarize website example.com\n" +
        "Social: post on facebook: <text> · post on instagram: <caption> image https://...\n" +
        "Trade: price AAPL · watchlist · watchlist add AAPL · paper buy AAPL 2 · paper sell AAPL 1 · paper portfolio · real buy AAPL 1 (prepare-confirm, broker lagbe)\n" +
        "Safety: permission level safe/normal/full · audit log · stop all (Ctrl+Shift+Esc)\n" +
        "Code: write code ... · save code name.py · run code (approval, safe sandbox)";

    static async Task<bool> Approve(Func<ApprovalRequest, Task<bool>> approver,
        string tool, string summary, string target)
    {
        bool ok = await ApprovalGate.AskAsync(approver,
            new ApprovalRequest(tool, 2, summary, target), TimeSpan.FromSeconds(90));
        Audit(tool, summary, ok, ok ? "approved" : "denied/timeout");
        return ok;
    }
    // Risky gate: Safe blocks, else approval always.
    static async Task<string?> RiskyGate(Func<ApprovalRequest, Task<bool>> approver,
        string tool, string summary, string target)
    {
        if (Level() == "Safe")
        {
            Audit(tool, summary, false, "blocked: Safe permission level");
            return "Safe permission level e eta blocked, Sir. Settings / 'permission level normal' kore abar bolo. Approval chara risky kaj kori na.";
        }
        return await Approve(approver, tool, summary, target)
            ? null : "Denied, Sir. Kori nai.";
    }
    // Low-risk gate: Full skips, Safe/Normal ask.
    static async Task<string?> LowRiskGate(Func<ApprovalRequest, Task<bool>> approver,
        string tool, string summary, string target)
    {
        if (Level() == "Full") { Audit(tool, summary, null, "auto: Full level low-risk"); return null; }
        return await Approve(approver, tool, summary, target)
            ? null : "Denied, Sir. Kori nai.";
    }

    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    static bool CloseWindow(string namePart)
    {
        var hit = PcControl.Windows().FirstOrDefault(w =>
            w.title.Contains(namePart, StringComparison.OrdinalIgnoreCase));
        return hit.h != IntPtr.Zero && PostMessage(hit.h, 0x0010, IntPtr.Zero, IntPtr.Zero);
    }

    // ---- Website (SSRF-guarded fetch, same policy as deep research) ----
    public static Uri? NormalizeUrl(string input)
    {
        string s = (input ?? "").Trim().Trim('"', '\'');
        if (s.Length == 0 || s.Contains(' ')) return null;
        if (!s.Contains("://")) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return null;
        if (!SsrfGuard.UrlShapeOk(uri)) return null; // H6: 443/no-userinfo/non-public
        return uri;
    }
    static Task<bool> PublicHttpsAsync(Uri uri, CancellationToken ct) =>
        SsrfGuard.PublicHttpsAsync(uri, ct);
    public static async Task<string> FetchPageTextAsync(Uri uri, CancellationToken ct)
    {
        for (int hop = 0; hop <= 3; hop++)
        {
            if (!await PublicHttpsAsync(uri, ct)) return "";
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 JarvisNew/4.6");
            using var resp = await Http.SendAsync(req,
                HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location != null)
            {
                uri = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location : new Uri(uri, resp.Headers.Location);
                continue;
            }
            if (!resp.IsSuccessStatusCode) return "";
            string type = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (type.Length > 0 && !type.Contains("html") && !type.Contains("text"))
                return "";
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[512 * 1024];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(total), ct);
                if (read == 0) break;
                total += read;
            }
            return DeepResearch.HtmlToText(Encoding.UTF8.GetString(buffer, 0, total));
        }
        return "";
    }

    // ---- Email ----
    sealed record MailItem(string From, string Subject, string Date, string Snippet, string Body);
    static async Task<List<MailItem>?> GmailListAsync(int n, bool full, CancellationToken ct)
    {
        var s = AssistantSettings.Load();
        if (s.LoadSecret("gmail-token") is not string tok) return null;
        async Task<JsonDocument> Get(string url)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tok);
            using var resp = await Http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        }
        using var list = await Get(
            $"https://gmail.googleapis.com/gmail/v1/users/me/messages?maxResults={n}&q=in:inbox");
        var items = new List<MailItem>();
        if (!list.RootElement.TryGetProperty("messages", out var msgs)) return items;
        foreach (var m in msgs.EnumerateArray())
        {
            string id = m.GetProperty("id").GetString() ?? "";
            string fmt = full ? "full" : "metadata";
            using var doc = await Get(
                $"https://gmail.googleapis.com/gmail/v1/users/me/messages/{Uri.EscapeDataString(id)}?format={fmt}");
            var root = doc.RootElement;
            string snippet = root.TryGetProperty("snippet", out var sn)
                ? sn.GetString() ?? "" : "";
            string from = "", subject = "", date = "";
            if (root.TryGetProperty("payload", out var payload) &&
                payload.TryGetProperty("headers", out var headers))
                foreach (var h in headers.EnumerateArray())
                {
                    string name = h.GetProperty("name").GetString() ?? "";
                    string val = h.GetProperty("value").GetString() ?? "";
                    if (name.Equals("From", StringComparison.OrdinalIgnoreCase)) from = val;
                    else if (name.Equals("Subject", StringComparison.OrdinalIgnoreCase)) subject = val;
                    else if (name.Equals("Date", StringComparison.OrdinalIgnoreCase)) date = val;
                }
            string body = full ? ExtractGmailBody(root) : "";
            items.Add(new MailItem(from, subject, date, snippet, body));
        }
        return items;
    }
    static string B64UrlDecode(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        while (s.Length % 4 != 0) s += "=";
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch { return ""; }
    }
    static string ExtractGmailBody(JsonElement root)
    {
        var sb = new StringBuilder();
        void Walk(JsonElement part)
        {
            if (part.TryGetProperty("mimeType", out var mt) &&
                (mt.GetString() ?? "").StartsWith("text/plain") &&
                part.TryGetProperty("body", out var b) &&
                b.TryGetProperty("data", out var d))
                sb.AppendLine(B64UrlDecode(d.GetString() ?? ""));
            if (part.TryGetProperty("parts", out var parts))
                foreach (var p in parts.EnumerateArray()) Walk(p);
        }
        if (root.TryGetProperty("payload", out var payload)) Walk(payload);
        string text = sb.ToString().Trim();
        return text.Length > 4000 ? text[..4000] + "…" : text;
    }
    public static string BuildRawEmail(string to, string subject, string body)
    {
        string raw = $"To: {HeaderSafe(to)}\r\nSubject: {HeaderSafe(subject)}\r\n" +
                     "Content-Type: text/plain; charset=UTF-8\r\n\r\n" + body;
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(raw))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
    static async Task<string> SendEmailAsync(string to, string subject, string body,
        CancellationToken ct)
    {
        var s = AssistantSettings.Load();
        if (s.LoadSecret("gmail-token") is string tok)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                "https://gmail.googleapis.com/gmail/v1/users/me/messages/send");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tok);
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { raw = BuildRawEmail(to, subject, body) }),
                Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req, ct);
            return resp.IsSuccessStatusCode
                ? $"Email pathano holo, Sir: {to} — \"{subject}\"."
                : $"Gmail send failed ({(int)resp.StatusCode}), Sir. Token expire/scope nai hote pare. Fake kori nai.";
        }
        if (s.SmtpHost.Length > 0 && s.LoadSecret("smtp-password") is string pw)
        {
            try
            {
                using var client = new SmtpClient(s.SmtpHost, s.SmtpPort > 0 ? s.SmtpPort : 587)
                {
                    EnableSsl = true,
                    Credentials = new NetworkCredential(
                        s.SmtpUser.Length > 0 ? s.SmtpUser : s.SmtpFrom, pw)
                };
                string from = s.SmtpFrom.Length > 0 ? s.SmtpFrom : s.SmtpUser;
                await client.SendMailAsync(new MailMessage(from, to, subject, body), ct);
                return $"Email pathano holo (SMTP), Sir: {to} — \"{subject}\".";
            }
            catch (Exception ex) { return "SMTP send failed, Sir: " + ex.Message; }
        }
        return "Email not connected, Sir. Settings e Gmail OAuth token dao, " +
               "ba custom SMTP host/user/password dao. Fake pathai nai.";
    }
    // Minimal IMAP EXAMINE (count only) for custom mailbox status.
    static async Task<string> ImapStatusAsync(CancellationToken ct)
    {
        var s = AssistantSettings.Load();
        if (s.ImapHost.Length == 0 || s.LoadSecret("imap-password") is not string pw)
            return "IMAP not configured, Sir. Settings e IMAP host/user/password dao.";
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(s.ImapHost, s.ImapPort > 0 ? s.ImapPort : 993, ct);
            using var ssl = new SslStream(tcp.GetStream());
            await ssl.AuthenticateAsClientAsync(s.ImapHost);
            using var reader = new StreamReader(ssl, Encoding.ASCII);
            using var writer = new StreamWriter(ssl, Encoding.ASCII) { AutoFlush = true };
            await reader.ReadLineAsync(ct);
            // M5: IMAP quoted-string escaping; CRLF refused outright.
            if (s.ImapUser.Contains('\r') || s.ImapUser.Contains('\n') ||
                pw.Contains('\r') || pw.Contains('\n'))
                return "IMAP user/password e newline ache, Sir. Settings check koro.";
            string Esc(string v) => v.Replace("\\", "\\\\").Replace("\"", "\\\"");
            await writer.WriteLineAsync($"a1 LOGIN \"{Esc(s.ImapUser)}\" \"{Esc(pw)}\"");
            string login = await reader.ReadLineAsync(ct) ?? "";
            if (!login.Contains("a1 OK")) return "IMAP login failed, Sir. Settings check koro.";
            await writer.WriteLineAsync("a2 EXAMINE INBOX");
            string count = "";
            for (int i = 0; i < 20; i++)
            {
                string line = await reader.ReadLineAsync(ct) ?? "";
                var m = Regex.Match(line, @"\* (\d+) EXISTS");
                if (m.Success) count = m.Groups[1].Value;
                if (line.StartsWith("a2 ")) break;
            }
            await writer.WriteLineAsync("a3 LOGOUT");
            return count.Length > 0
                ? $"IMAP inbox e {count} mail ache, Sir ({s.ImapHost})."
                : "IMAP connected, Sir, kintu count pai nai.";
        }
        catch { return "IMAP check failed, Sir (host/port/password check koro)."; }
    }

    // ---- Social post (Graph API, prepare -> confirm exact preview) ----
    static async Task<string> FacebookPostAsync(string text, string? imageUrl, CancellationToken ct)
    {
        var s = AssistantSettings.Load();
        if (s.LoadSecret("facebook-token") is not string tok || s.FacebookPageId.Length == 0)
            return "Facebook not connected, Sir. Settings e Facebook Page ID + Page access token dao. Password dio na, fake post kori nai.";
        try
        {
            string url = imageUrl != null
                ? $"https://graph.facebook.com/v21.0/{Uri.EscapeDataString(s.FacebookPageId)}/photos"
                : $"https://graph.facebook.com/v21.0/{Uri.EscapeDataString(s.FacebookPageId)}/feed";
            var form = new Dictionary<string, string>
            {
                ["access_token"] = tok,
                [imageUrl != null ? "caption" : "message"] = text
            };
            if (imageUrl != null) form["url"] = imageUrl;
            using var resp = await Http.PostAsync(url, new FormUrlEncodedContent(form), ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            return resp.IsSuccessStatusCode
                ? "Facebook post holo, Sir. " + body[..Math.Min(160, body.Length)]
                : $"Facebook post failed ({(int)resp.StatusCode}), Sir. Token/page permission check koro. Fake kori nai.";
        }
        catch { return "Facebook post failed (offline?), Sir. Fake kori nai."; }
    }
    static async Task<string> InstagramPostAsync(string caption, string? imageUrl, CancellationToken ct)
    {
        var s = AssistantSettings.Load();
        if (s.LoadSecret("instagram-token") is not string tok || s.InstagramUserId.Length == 0)
            return "Instagram not connected, Sir. Settings e Instagram user ID + token dao (Meta app theke). Password dio na, fake post kori nai.";
        if (imageUrl == null)
            return "Instagram post e public image URL lagbe, Sir. Bolo: post on instagram: <caption> image https://...";
        try
        {
            using var create = await Http.PostAsync(
                $"https://graph.facebook.com/v21.0/{Uri.EscapeDataString(s.InstagramUserId)}/media",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["access_token"] = tok, ["image_url"] = imageUrl, ["caption"] = caption
                }), ct);
            string createBody = await create.Content.ReadAsStringAsync(ct);
            if (!create.IsSuccessStatusCode)
                return $"Instagram media create failed ({(int)create.StatusCode}), Sir. Token/image URL check koro. Fake kori nai.";
            using var doc = JsonDocument.Parse(createBody);
            string creationId = doc.RootElement.GetProperty("id").GetString() ?? "";
            using var publish = await Http.PostAsync(
                $"https://graph.facebook.com/v21.0/{Uri.EscapeDataString(s.InstagramUserId)}/media_publish",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["access_token"] = tok, ["creation_id"] = creationId
                }), ct);
            return publish.IsSuccessStatusCode
                ? "Instagram post holo, Sir."
                : $"Instagram publish failed ({(int)publish.StatusCode}), Sir. Fake kori nai.";
        }
        catch { return "Instagram post failed (offline?), Sir. Fake kori nai."; }
    }

    // v5.8.2 app-open intent, Hindi/English mix:
    // "VS Code open karo", "WhatsApp kholo", "open Chrome",
    // "open app WhatsApp". Returns app name or null.
    public static string? ParseAppOpen(string q)
    {
        string t = q.Trim().TrimEnd('.', '!', '?').Trim();
        string low = t.ToLowerInvariant();
        var m = Regex.Match(low,
            @"^(.+?)\s+(open karo|open koro|kholo|chalu karo|start karo|open kar do)$");
        if (m.Success)
        {
            string name = m.Groups[1].Value.Trim();
            if (name is "settings" or "chat" or "desktop" or
                "downloads" or "documents") return null;
            return name;
        }
        m = Regex.Match(low, @"^open app\s+(.+)$");
        if (m.Success) return m.Groups[1].Value.Trim();
        m = Regex.Match(low, @"^open\s+(.+)$");
        if (m.Success)
        {
            string name = m.Groups[1].Value.Trim();
            if (name is "settings" or "chat" or "desktop" or
                "downloads" or "documents" or "desktop folder" or
                "downloads folder" or "documents folder" ||
                name.StartsWith("http")) return null;
            return name;
        }
        return null;
    }

    public static async Task<(string tag, string reply)?> TryHandleAsync(
        string q, Func<ApprovalRequest, Task<bool>> approver,
        Func<string, Task<(string reply, string brain)>> brainAsk)
    {
        string t = q.Trim();
        string low = t.ToLowerInvariant().TrimEnd('.', '!', '?').Trim();
        var ct = EmergencyStop.Token;
        int gen = EmergencyStop.Generation;

        if (low is "stop all" or "emergency stop" or "stop jarvis actions" or
            "sob bondho koro" or "stop everything")
        {
            EmergencyStop.StopAll();
            Audit("emergency_stop", low, null, "stopped by command");
            return ("System", "Stopped, Sir. Sob system-control kaj, typing ar pending approval cancel. Ctrl+Shift+Esc o same kaj kore.");
        }
        if (low is "system control" or "system control status" or "full control status")
            return ("System", StatusText());
        if (low is "system control help" or "full control help" or "control help")
            return ("System", HelpText());
        var permM = Regex.Match(low, @"^permission level (safe|normal|full)$");
        if (permM.Success)
        {
            var s = AssistantSettings.Load();
            s.PermissionLevel = CultureInfo.InvariantCulture.TextInfo
                .ToTitleCase(permM.Groups[1].Value);
            s.Save();
            Audit("permission_level", s.PermissionLevel, null, "set by command");
            return ("System", $"Permission level {s.PermissionLevel}, Sir. " +
                (s.PermissionLevel == "Safe" ? "Risky write blocked."
                 : s.PermissionLevel == "Full" ? "Low-risk open/focus no-ask; send/post/trade/type/click ekhono approval lagbe."
                 : "Risky kaje approval lagbe."));
        }
        if (low is "audit log" or "show audit log" or "system audit")
            return ("System", "Audit log (last 15), Sir:\n" +
                    string.Join("\n", new ToolStore().AuditLast(15)));

        // ---- PC control ----
        if (low is "list apps" or "installed apps" or "apps list")
        {
            var apps = PcControl.InstalledApps();
            return ("PC", $"{apps.Count} apps found, Sir. Example: " +
                   string.Join(", ", apps.Take(25).Select(a => a.name)) +
                   "\nSay 'open app <name>'.");
        }
        if (low is "list windows" or "windows list" or "open windows")
        {
            var wins = PcControl.Windows();
            return ("PC", wins.Count == 0 ? "No windows found, Sir."
                : "Windows: " + string.Join(" | ", wins.Select(w => w.title).Take(15)) +
                  "\nSay 'focus <name>' / 'close window <name>'.");
        }
        if (ParseAppOpen(t) is string appName)
        {
            string name = appName;
            if (IsShellOrAdmin(name))
            {
                Audit("pc_open_app", name, false, "blocked shell/admin");
                return ("PC", "Blocked, Sir. Shell/admin app khuli na (powershell/cmd/regedit/terminal). Normal app bolo.");
            }
            var app = PcControl.FindApp(name);
            string? target = app?.target ?? ToolRegistry.ResolveApp(name);
            string display = app?.name ?? name;
            if (target == null)
                return ("PC", $"'{name}' installed nahi mila, Sir — random app nahi kholunga. " +
                    "'list apps' bolo, ya web version chahiye to bolo 'web par kholo'.");
            var lnk = LnkGuard.Inspect(display, target);
            if (lnk.Blocked)
            {
                Audit("pc_open_app", display, false, "blocked: " + lnk.Reason);
                return ("PC", $"Blocked, Sir. {lnk.Preview}\n{lnk.Reason}.");
            }
            if (await LowRiskGate(approver, "pc_open_app",
                    lnk.Preview, lnk.Target) is string denied)
                return ("PC", denied);
            bool ok = PcControl.Launch(target);
            // Verify a window actually appeared before claiming.
            bool seen = false;
            if (ok)
            {
                for (int i = 0; i < 6 && !seen; i++)
                {
                    await Task.Delay(500, ct).ContinueWith(_ => { });
                    seen = PcControl.Windows().Any(w =>
                        w.title.Contains(display, StringComparison.OrdinalIgnoreCase) ||
                        w.title.Contains(name, StringComparison.OrdinalIgnoreCase));
                }
            }
            Audit("pc_open_app", display, true,
                ok ? (seen ? "opened+window-seen" : "launched-window-not-seen")
                   : "open failed");
            return ("PC", !ok ? $"Open failed: {display}, Sir."
                : seen ? $"{display} khul gaya, Sir."
                : $"{display} start kiya, Sir — window abhi dikha nahi, thoda wait karo.");
        }
        if (low.StartsWith("focus ") || low.StartsWith("switch to "))
        {
            string name = t[(low.StartsWith("focus ") ? 6 : 10)..].Trim();
            if (await LowRiskGate(approver, "pc_focus",
                    $"Focus window matching '{name}'", name) is string denied)
                return ("PC", denied);
            bool ok = PcControl.Focus(name);
            Audit("pc_focus", name, true, ok ? "focused" : "not found");
            return ("PC", ok ? $"Focused '{name}', Sir."
                : $"'{name}' window pai nai, Sir. 'list windows' bolo.");
        }
        if (low.StartsWith("close window "))
        {
            string name = t[13..].Trim();
            if (await RiskyGate(approver, "pc_close_window",
                    $"Close window matching '{name}' (unsaved kaj harate pare)", name)
                is string denied) return ("PC", denied);
            bool ok = CloseWindow(name);
            Audit("pc_close_window", name, true, ok ? "close sent" : "not found");
            return ("PC", ok ? $"Close pathalam '{name}', Sir."
                : $"'{name}' window pai nai, Sir.");
        }
        if (low.StartsWith("type ") && low.Length > 5)
        {
            string text = t[5..];
            var fgType = ForegroundGuard.Capture(); // M9
            if (await RiskyGate(approver, "pc_type",
                    $"Type this FULL text into {ForegroundGuard.Describe(fgType)}:\n{text}",
                    ForegroundGuard.Describe(fgType)) is string denied) return ("PC", denied);
            await Task.Delay(600, ct).ContinueWith(_ => { });
            if (EmergencyStop.IsStopped(gen)) return ("PC", "Stopped, Sir. Type kori nai.");
            if (!ForegroundGuard.StillForeground(fgType.hwnd))
                return ("PC", "Window changed, Sir. Type cancel — target app focus kore abar bolo.");
            bool typedOk = PcControl.TypeText(text, fgType.hwnd);
            Audit("pc_type", $"{text.Length} chars", true,
                typedOk ? "typed" : "stopped mid-type");
            return ("PC", typedOk ? "Typed, Sir."
                : "Typing stopped, Sir (window changed / emergency stop).");
        }
        var clickM = Regex.Match(low, @"^click (\d{1,5})[ ,]+(\d{1,5})$");
        if (clickM.Success)
        {
            int x = int.Parse(clickM.Groups[1].Value), y = int.Parse(clickM.Groups[2].Value);
            var fgClick = ForegroundGuard.Capture(); // M9
            if (await RiskyGate(approver, "pc_click",
                    $"Click mouse at screen {x},{y} in {ForegroundGuard.Describe(fgClick)}",
                    $"{x},{y}") is string denied)
                return ("PC", denied);
            if (!ForegroundGuard.StillForeground(fgClick.hwnd))
                return ("PC", "Window changed, Sir. Click cancel.");
            PcControl.Click(x, y);
            Audit("pc_click", $"{x},{y}", true, "clicked");
            return ("PC", $"Clicked {x},{y}, Sir.");
        }
        if (low is "media play" or "media pause" or "play pause" or "next song" or
            "previous song" or "media next" or "media previous" or "media stop")
        {
            string act = low.Contains("next") ? "next" : low.Contains("previous") ? "previous"
                : low.Contains("stop") ? "stop" : "play";
            PcControl.MediaKey(act);
            Audit("pc_media", act, null, "media key");
            return ("PC", $"Media {act}, Sir.");
        }
        // File ops inside Desktop/Downloads/Documents only.
        var fileM = Regex.Match(t, @"^(copy|move|rename|delete) file (.+?)(?: to (.+))?$",
            RegexOptions.IgnoreCase);
        if (fileM.Success)
        {
            string op = fileM.Groups[1].Value.ToLowerInvariant();
            string srcName = fileM.Groups[2].Value.Trim();
            string dstName = fileM.Groups[3].Success ? fileM.Groups[3].Value.Trim() : "";
            var guard = new PathGuard();
            string? src = guard.Resolve(srcName);
            if (src == null)
                return ("File", $"'{srcName}' Desktop/Downloads/Documents e pai nai, Sir. System folder e haat di na.");
            if (op != "delete" && dstName.Length == 0)
                return ("File", $"Bolo: {op} file {srcName} to <folder/name>, Sir.");
            string? dst = op == "delete" ? null
                : guard.Resolve(dstName.Contains('\\') || dstName.Contains('/')
                    ? dstName : Path.Combine(Path.GetDirectoryName(src)!, dstName),
                    mustExist: false);
            if (op != "delete" && dst == null)
                return ("File", "Destination allowed folder er baire, Sir. Desktop/Downloads/Documents only.");
            string summary = op == "delete"
                ? $"Delete (recycle bin) file: {src}"
                : $"{CultureInfo.InvariantCulture.TextInfo.ToTitleCase(op)} file: {src} -> {dst}";
            if (await RiskyGate(approver, "file_" + op, summary, src) is string denied)
                return ("File", denied);
            try
            {
                string result = op switch
                {
                    "copy" => CopyNoOverwrite(src, dst!),
                    "move" or "rename" => MoveNoOverwrite(src, dst!),
                    _ => WinNative.Recycle(src) ? "Recycle bin e gelo, Sir: " + src
                                                  : "Delete failed, Sir."
                };
                Audit("file_" + op, summary, true, result);
                return ("File", result);
            }
            catch (Exception ex)
            {
                Audit("file_" + op, summary, true, "error: " + ex.Message);
                return ("File", "File kaj failed, Sir: " + ex.Message);
            }
        }

        // ---- Email ----
        if (low is "gmail inbox" or "check gmail" or "my email" or "email inbox" or
            "inbox" or "check email" or "mail check")
        {
            try
            {
                var items = await GmailListAsync(5, false, ct);
                if (items == null)
                    return ("Email", await ImapStatusAsync(ct) +
                        "\nGmail not connected, Sir. Settings e Gmail OAuth token dao. Fake kori nai.");
                Audit("gmail_inbox", "list 5", null, $"{items.Count} mails");
                return ("Email", items.Count == 0 ? "Inbox khali, Sir."
                    : "Latest mail, Sir:\n" + string.Join("\n", items.Select((m, i) =>
                        $"{i + 1}. {m.Subject} — {m.From}\n   {m.Snippet[..Math.Min(120, m.Snippet.Length)]}")) +
                      "\nBolo 'read email' / 'summarize inbox'.");
            }
            catch { return ("Email", "Gmail check failed, Sir. Token expire hote pare."); }
        }
        var readM = Regex.Match(low, @"^read email(?: (\d))?$|^email poro$|^mail poro$");
        if (readM.Success || low is "read mail" or "latest email")
        {
            int idx = readM.Groups[1].Success ? int.Parse(readM.Groups[1].Value) - 1 : 0;
            try
            {
                var items = await GmailListAsync(Math.Max(1, idx + 1), true, ct);
                if (items == null)
                    return ("Email", "Gmail not connected, Sir. Settings e Gmail OAuth token dao. Fake kori nai.");
                if (idx < 0 || idx >= items.Count)
                    return ("Email", "Oi number er mail nai, Sir. 'gmail inbox' bolo.");
                var m = items[idx];
                string text = m.Body.Length > 0 ? m.Body : m.Snippet;
                var (reply, _) = await brainAsk(
                    "Explain this email in simple short words (roman Bengali mix ok). " +
                    $"From: {m.From}\nSubject: {m.Subject}\nBody:\n{text[..Math.Min(3000, text.Length)]}");
                Audit("gmail_read", m.Subject, null, "read+explained");
                return ("Email", $"Mail, Sir:\nFrom: {m.From}\nSubject: {m.Subject}\n{m.Date}\n\n{text[..Math.Min(1500, text.Length)]}\n\nBujhiye boli: {reply}");
            }
            catch { return ("Email", "Gmail read failed, Sir. Token expire hote pare."); }
        }
        if (low is "summarize inbox" or "summarise inbox" or "inbox summary")
        {
            try
            {
                var items = await GmailListAsync(5, false, ct);
                if (items == null)
                    return ("Email", "Gmail not connected, Sir. Settings e Gmail OAuth token dao. Fake kori nai.");
                string digest = string.Join("\n", items.Select(m =>
                    $"- {m.Subject} from {m.From}: {m.Snippet}"));
                var (reply, _) = await brainAsk(
                    "Summarize this inbox in simple short bullet points, urgent first:\n" + digest);
                Audit("gmail_summarize", "inbox 5", null, "summarized");
                return ("Email", "Inbox summary, Sir:\n" + reply);
            }
            catch { return ("Email", "Gmail summary failed, Sir. Token expire hote pare."); }
        }
        var sendM = Regex.Match(t,
            @"^send email to (\S+@\S+)(?: subject (.+?))?(?: body (.+))?$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (sendM.Success || low.StartsWith("send email"))
        {
            if (!sendM.Success)
                return ("Email", "Format bolo, Sir: send email to a@b.com subject Hi body Hello");
            string to = sendM.Groups[1].Value.Trim().TrimEnd('.', ',');
            string subject = sendM.Groups[2].Success ? sendM.Groups[2].Value.Trim() : "(no subject)";
            string body = sendM.Groups[3].Success ? sendM.Groups[3].Value.Trim() : "";
            if (!ValidEmail(to)) return ("Email", "Email address thik nai, Sir.");
            if (await RiskyGate(approver, "email_send",
                    $"SEND EMAIL exactly:\nTo: {to}\nSubject: {subject}\nBody: {body}",
                    to) is string denied) return ("Email", denied);
            string result = await SendEmailAsync(to, subject, body, ct);
            Audit("email_send", $"to={to} subject={subject}", true, result);
            return ("Email", result);
        }

        // ---- Website ----
        var webM = Regex.Match(t,
            @"^(visit|open|read|summarize|summarise) (?:website|site|page|url) (\S+)$",
            RegexOptions.IgnoreCase);
        if (webM.Success || Regex.IsMatch(low, @"^(visit|open) \S+\.[a-z]{2,}(/\S*)?$"))
        {
            string verb = webM.Success ? webM.Groups[1].Value.ToLowerInvariant() : "visit";
            string rawUrl = webM.Success ? webM.Groups[2].Value
                : t.Split(' ', 2)[1].Trim();
            var uri = NormalizeUrl(rawUrl);
            if (uri == null)
                return ("Web", "Oi URL khuli na, Sir. Public https website bolo (localhost/private/file blocked).");
            if (verb is "visit" or "open")
            {
                if (await LowRiskGate(approver, "web_open",
                        $"Open website in your default browser: {uri}", uri.Host)
                    is string denied) return ("Web", denied);
                bool ok = PcControl.Launch(uri.ToString());
                Audit("web_open", uri.ToString(), true, ok ? "opened" : "failed");
                return ("Web", ok ? $"Browser e khullam, Sir: {uri.Host}"
                                   : "Browser open failed, Sir.");
            }
            string text = await FetchPageTextAsync(uri, ct);
            if (text.Length < 40)
            {
                Audit("web_read", uri.ToString(), null, "fetch empty/blocked");
                return ("Web", $"Page porte parlam na, Sir ({uri.Host}). Site block/offline hote pare. 'visit website {uri.Host}' diye nije dekho.");
            }
            Audit("web_read", uri.ToString(), null, $"{text.Length} chars");
            if (verb.StartsWith("summar"))
            {
                var (reply, _) = await brainAsk(
                    "Summarize this web page in simple short words:\n" +
                    text[..Math.Min(6000, text.Length)]);
                return ("Web", $"{uri.Host} summary, Sir:\n{reply}");
            }
            return ("Web", $"{uri.Host}, Sir:\n{text[..Math.Min(1800, text.Length)]}");
        }

        // ---- Social post ----
        var postM = Regex.Match(t,
            @"^(?:post on|post to) (facebook|instagram):?\s+(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var postM2 = Regex.Match(t, @"^(facebook|instagram) post:?\s+(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (postM.Success || postM2.Success)
        {
            var m = postM.Success ? postM : postM2;
            string platform = m.Groups[1].Value.ToLowerInvariant();
            string content = m.Groups[2].Value.Trim();
            string? imageUrl = null;
            var imgM = Regex.Match(content, @"\s+image\s+(https://\S+)$", RegexOptions.IgnoreCase);
            if (imgM.Success)
            {
                imageUrl = imgM.Groups[1].Value;
                content = content[..imgM.Index].Trim();
                if (NormalizeUrl(imageUrl) == null)
                    return ("Social", "Image URL public https hote hobe, Sir.");
            }
            if (content.Length == 0) return ("Social", "Post er text bolo, Sir.");
            if (await RiskyGate(approver, platform + "_post",
                    $"POST on {platform} exactly:\n\"{content}\"" +
                    (imageUrl != null ? $"\nImage: {imageUrl}" : "\n(no image)"),
                    platform) is string denied) return ("Social", denied);
            string result = platform == "facebook"
                ? await FacebookPostAsync(content, imageUrl, ct)
                : await InstagramPostAsync(content, imageUrl, ct);
            Audit(platform + "_post", content[..Math.Min(120, content.Length)], true, result);
            return ("Social", result);
        }
        if (low is "facebook status")
        {
            var s = AssistantSettings.Load();
            return ("Social", s.HasSecret("facebook-token") && s.FacebookPageId.Length > 0
                ? "Facebook token+Page ID saved, Sir. Post hobe prepare -> confirm, kokhono auto na."
                : "Facebook not connected, Sir. Settings e Page ID + Page token dao. Fake kori nai.");
        }

        // ---- Trade ----
        var priceM = Regex.Match(low,
            @"^(?:price|quote|market price|share price) ([a-z0-9.\-]+)$");
        if (priceM.Success || low is "market" or "market status")
        {
            if (low.StartsWith("market") && !priceM.Success)
                return ("Trade", "Bolo 'price AAPL' ba 'price RELIANCE.NS', Sir. " +
                    "Free delayed quote (Stooq). Watchlist: 'watchlist'. " +
                    "Eta financial advice na, profit guarantee nai.");
            string symbol = priceM.Groups[1].Value;
            var quote = await MarketData.QuoteAsync(symbol, ct);
            Audit("market_quote", symbol, null, quote == null ? "no quote" : quote.Price.ToString("F2"));
            return ("Trade", quote == null
                ? $"'{symbol.ToUpperInvariant()}' quote pai nai, Sir. Symbol check koro (US: AAPL, India: RELIANCE.NS). Fake price di na."
                : $"{quote.Symbol}: {quote.Price:N2} ({quote.Source}, {quote.When}), Sir. " +
                  "Delayed hote pare. Financial advice na.");
        }
        if (low is "watchlist" or "my watchlist")
        {
            var list = PaperTrade.WatchList();
            if (list.Count == 0)
                return ("Trade", "Watchlist khali, Sir. 'watchlist add AAPL' bolo.");
            var lines = new List<string>();
            foreach (string sym in list.Take(10))
            {
                var quote = await MarketData.QuoteAsync(sym, ct);
                lines.Add(quote == null ? $"- {sym}: quote nai"
                                        : $"- {sym}: {quote.Price:N2}");
            }
            return ("Trade", "Watchlist (Stooq delayed), Sir:\n" + string.Join("\n", lines));
        }
        var watchM = Regex.Match(low, @"^watchlist (add|remove) ([a-z0-9.\-]+)$");
        if (watchM.Success)
        {
            string sym = watchM.Groups[2].Value.ToUpperInvariant();
            bool ok = watchM.Groups[1].Value == "add"
                ? PaperTrade.WatchAdd(sym) : PaperTrade.WatchRemove(sym);
            Audit("watchlist_" + watchM.Groups[1].Value, sym, null, ok ? "done" : "no change");
            return ("Trade", ok ? $"Watchlist {watchM.Groups[1].Value} holo: {sym}, Sir."
                                : $"Watchlist change hoi nai, Sir ({sym} age thekei ache/nai).");
        }
        if (low is "paper portfolio" or "paper balance" or "my portfolio")
            return ("Trade", PaperTrade.PortfolioText());
        if (low is "paper reset")
        {
            if (await RiskyGate(approver, "paper_reset",
                    "Reset paper portfolio to virtual ₹1,00,000 (positions/trades muche jabe)",
                    "paper") is string denied) return ("Trade", denied);
            PaperTrade.Reset();
            Audit("paper_reset", "reset", true, "done");
            return ("Trade", "Paper portfolio reset, Sir. Virtual ₹1,00,000.");
        }
        var paperM = Regex.Match(low, @"^paper (buy|sell) ([a-z0-9.\-]+) (\d+(?:\.\d+)?)$");
        if (paperM.Success)
        {
            string side = paperM.Groups[1].Value;
            string sym = paperM.Groups[2].Value.ToUpperInvariant();
            double qty = double.Parse(paperM.Groups[3].Value, CultureInfo.InvariantCulture);
            var quote = await MarketData.QuoteAsync(sym, ct);
            if (quote == null)
                return ("Trade", $"'{sym}' live quote pai nai, Sir, tai paper trade kori nai. Fake price e trade kori na.");
            if (await RiskyGate(approver, "paper_" + side,
                    $"PAPER {side.ToUpperInvariant()} exactly: {qty} × {sym} @ {quote.Price:N2} " +
                    $"= ₹{qty * quote.Price:N0} VIRTUAL (real taka na)",
                    sym) is string denied) return ("Trade", denied);
            var (ok, msg) = PaperTrade.Trade(side, sym, qty, quote.Price);
            Audit("paper_" + side, $"{sym} qty={qty} price={quote.Price:F2}", true, msg);
            return ("Trade", msg);
        }
        var realM = Regex.Match(low,
            @"^(?:real (buy|sell)|(buy|sell) real) ([a-z0-9.\-]+) (\d+(?:\.\d+)?)$");
        if (realM.Success)
        {
            string side = realM.Groups[1].Success ? realM.Groups[1].Value : realM.Groups[2].Value;
            string sym = realM.Groups[3].Value.ToUpperInvariant();
            double qty = double.Parse(realM.Groups[4].Value, CultureInfo.InvariantCulture);
            var quote = await MarketData.QuoteAsync(sym, ct);
            string priceText = quote == null ? "price unknown (quote pai nai)"
                : $"{quote.Price:N2} ({quote.Source}), approx ₹{qty * quote.Price:N0}";
            if (await RiskyGate(approver, "real_trade_prepare",
                    $"REAL {side.ToUpperInvariant()} prepare exactly: {qty} × {sym} @ {priceText}. " +
                    "Approve mane order pathano na — broker connected thakle tobei next step.",
                    sym) is string denied) return ("Trade", denied);
            Audit("real_trade_prepare", $"{side} {sym} qty={qty}", true,
                "broker not connected, no order placed");
            return ("Trade",
                $"Prepare confirm holo, Sir: {side} {qty} × {sym}. Kintu broker connected na, " +
                "tai REAL order jai nai. Settings e broker token dileo ekhon broker API connected na — " +
                "fake order kori na. Paper trade diye practice koro: 'paper {side} {sym} {qty}'. " +
                "Financial advice na, profit guarantee nai.");
        }
        return null;
    }
    static string CopyNoOverwrite(string src, string dst)
    {
        if (Directory.Exists(dst)) dst = Path.Combine(dst, Path.GetFileName(src));
        if (File.Exists(dst)) return "Destination e file ache, Sir. Overwrite kori nai: " + dst;
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Copy(src, dst);
        return "Copied, Sir: " + dst;
    }
    static string MoveNoOverwrite(string src, string dst)
    {
        if (Directory.Exists(dst)) dst = Path.Combine(dst, Path.GetFileName(src));
        if (File.Exists(dst)) return "Destination e file ache, Sir. Overwrite kori nai: " + dst;
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Move(src, dst);
        return "Moved, Sir: " + dst;
    }

    public static List<string> SelfTest()
    {
        var fails = new List<string>();
        void Check(string name, bool ok) { if (!ok) fails.Add(name); }
        Check("sysctl-shell-blocked", IsShellOrAdmin("powershell") &&
              IsShellOrAdmin("regedit") && !IsShellOrAdmin("notepad"));
        Check("sysctl-email-valid", ValidEmail("a@b.com") && !ValidEmail("a@b") &&
              !ValidEmail("a b@c.com"));
        Check("sysctl-raw-email", B64UrlDecode(BuildRawEmail("a@b.com", "Hi", "Hello"))
              .Contains("Subject: Hi"));
        Check("sysctl-url-guard", NormalizeUrl("example.com")?.Host == "example.com" &&
              NormalizeUrl("http://example.com") == null &&
              NormalizeUrl("https://localhost/x") == null &&
              NormalizeUrl("https://127.0.0.1/x") == null &&
              NormalizeUrl("https://192.168.1.1/x") == null &&
              NormalizeUrl("file:///c:/x") == null);
        Check("sysctl-stooq-parse",
            MarketData.ParseStooqCsv("AAPL",
                "Symbol,Date,Time,Open,High,Low,Close,Volume\nAAPL.US,2026-12-19,22:00,1,2,1,273.5,100")
                ?.Price == 273.5 &&
            MarketData.ParseStooqCsv("X", "Symbol\nX.US,N/D,N/D,N/D,N/D,N/D,N/D,N/D") == null &&
            MarketData.StooqSymbol("AAPL") == "aapl.us" &&
            MarketData.StooqSymbol("RELIANCE.NS") == "reliance.ns" &&
            MarketData.StooqSymbol("BTC-USD") == "btcusd");
        string tmpDb = Path.Combine(Path.GetTempPath(),
            "jarvis-sysctl-" + Guid.NewGuid().ToString("N")[..8] + ".db");
        try
        {
            Check("sysctl-watchlist", PaperTrade.WatchAdd("aapl", tmpDb) &&
                  PaperTrade.WatchList(tmpDb).Contains("AAPL") &&
                  PaperTrade.WatchRemove("AAPL", tmpDb) &&
                  PaperTrade.WatchList(tmpDb).Count == 0);
            var buy = PaperTrade.Trade("buy", "AAPL", 2, 100, tmpDb);
            var sell = PaperTrade.Trade("sell", "AAPL", 1, 120, tmpDb);
            var overSell = PaperTrade.Trade("sell", "AAPL", 99, 120, tmpDb);
            var overBuy = PaperTrade.Trade("buy", "AAPL", 99999, 100, tmpDb);
            Check("sysctl-paper-trade", buy.ok && sell.ok && !overSell.ok && !overBuy.ok &&
                  Math.Abs(PaperTrade.Balance(tmpDb) - (100000 - 200 + 120)) < 0.01 &&
                  PaperTrade.Positions(tmpDb)[0].qty == 1);
            PaperTrade.Reset(tmpDb);
            Check("sysctl-paper-reset", PaperTrade.Balance(tmpDb) == PaperTrade.StartBalance &&
                  PaperTrade.Positions(tmpDb).Count == 0);
        }
        finally { try { File.Delete(tmpDb); } catch { } }
        int gen = EmergencyStop.Generation;
        EmergencyStop.StopAll();
        Check("sysctl-emergency-stop", EmergencyStop.IsStopped(gen) &&
              !EmergencyStop.IsStopped(EmergencyStop.Generation));
        Check("sysctl-status-honest", StatusText().Contains("Permission:") &&
              StatusText().Contains("Ctrl+Shift+Esc"));
        Check("sysctl-help", HelpText().Contains("paper buy") &&
              HelpText().Contains("send email"));
        // Command routing with deny-all approver: risky must not run,
        // read-only must answer, unknown must fall through.
        Task<bool> Deny(ApprovalRequest _) => Task.FromResult(false);
        Task<(string, string)> Brain(string _) => Task.FromResult(("ok", "Local"));
        var denied = TryHandleAsync("send email to a@b.com subject Hi body Hello",
            Deny, Brain).GetAwaiter().GetResult();
        Check("sysctl-send-denied", denied != null &&
              denied.Value.reply.Contains("Denied"));
        var deniedPost = TryHandleAsync("post on facebook: hello sir",
            Deny, Brain).GetAwaiter().GetResult();
        Check("sysctl-post-denied", deniedPost != null &&
              deniedPost.Value.reply.Contains("Denied"));
        var deniedReal = TryHandleAsync("real buy AAPL 1", Deny, Brain)
            .GetAwaiter().GetResult();
        Check("sysctl-real-trade-denied", deniedReal != null &&
              deniedReal.Value.reply.Contains("Denied"));
        var shell = TryHandleAsync("open app powershell", Deny, Brain)
            .GetAwaiter().GetResult();
        Check("sysctl-open-shell-blocked", shell != null &&
              shell.Value.reply.Contains("Blocked"));
        var unknown = TryHandleAsync("explain gravity", Deny, Brain)
            .GetAwaiter().GetResult();
        Check("sysctl-unknown-null", unknown == null);
        var stop = TryHandleAsync("stop all", Deny, Brain).GetAwaiter().GetResult();
        Check("sysctl-stop-all-cmd", stop != null &&
              stop.Value.reply.Contains("Stopped"));
        return fails;
    }
}
