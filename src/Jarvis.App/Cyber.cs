using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Windows.UI;

namespace Jarvis.App;

// Milestone 7 — cyber mode, DEFENSIVE / AUTHORISED ONLY.
// Hard limits: no exploit, no brute force, no credential capture, no
// deauth/evil-twin, no leaked data, no automated attack. Assessment and
// defence on dynamo's own PC/lab only. Any network scan beyond localhost
// needs a scope approval overlay naming the exact subnet/host, is
// rate-limited, common-ports connect-check only, and audit-logged.

public sealed class CyberSettings
{
    public bool CyberEnabled { get; set; } = true; // defensive, default on

    readonly string _dir;
    public CyberSettings(string? dir = null) => _dir = dir ?? JarvisCore.DataDir;
    string JsonPath => Path.Combine(_dir, "cyber-settings.json");

    public static CyberSettings Load(string? dir = null)
    {
        var s = new CyberSettings(dir);
        try
        {
            if (File.Exists(s.JsonPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(s.JsonPath));
                if (doc.RootElement.TryGetProperty("CyberEnabled", out var v))
                    s.CyberEnabled = v.GetBoolean();
            }
        }
        catch { /* corrupt -> defaults */ }
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JsonPath, JsonSerializer.Serialize(
            new { CyberEnabled }, new JsonSerializerOptions { WriteIndented = true }));
    }
}

public sealed record CyberResult(string Text, Mesh? Mesh = null, string MeshName = "",
    bool Sensitive = false, AgentPlan? Plan = null, string? CopyText = null);

// ---- Scope classification: the gate every scan must pass ----
public enum ScanScope { Localhost, PrivateLan, External, Blocked }

public static class CyberScope
{
    public static bool IsPrivate(IPAddress ip)
    {
        byte[] b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168);
        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal ||
               (b[0] & 0xfe) == 0xfc; // fc00::/7 unique local
    }

    public static ScanScope Classify(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return ScanScope.Localhost;
        string s = ip.ToString();
        // Cloud metadata + unspecified/multicast/broadcast: never scanned.
        if (s is "169.254.169.254" or "0.0.0.0" or "::" ||
            s.EndsWith(".255") && ip.AddressFamily == AddressFamily.InterNetwork)
            return ScanScope.Blocked;
        byte[] b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork && b[0] >= 224)
            return ScanScope.Blocked; // multicast/reserved
        if (IsPrivate(ip)) return ScanScope.PrivateLan;
        if (ip.AddressFamily == AddressFamily.InterNetwork && b[0] == 169 && b[1] == 254)
            return ScanScope.PrivateLan; // link-local lab device, still approval
        return ScanScope.External;
    }

    // Resolve a host name/IP. Returns null when it cannot be resolved.
    public static async Task<IPAddress?> ResolveAsync(string host)
    {
        host = host.Trim().TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return IPAddress.Loopback;
        if (IPAddress.TryParse(host, out var ip)) return ip;
        if (!Regex.IsMatch(host, @"^[A-Za-z0-9\-\.]+$") || !host.Contains('.'))
            return null;
        try
        {
            var addrs = await Dns.GetHostAddressesAsync(host);
            return addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                   ?? addrs.FirstOrDefault();
        }
        catch { return null; }
    }

    // Local private /24 subnet base, e.g. 192.168.1.0, or null.
    public static string? LocalSubnet24()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback
                or NetworkInterfaceType.Tunnel) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (!IsPrivate(ua.Address)) continue;
                byte[] b = ua.Address.GetAddressBytes();
                return $"{b[0]}.{b[1]}.{b[2]}.0/24";
            }
        }
        return null;
    }
}

public static class CyberTools
{
    public static readonly int[] CommonPorts =
        { 21, 22, 23, 25, 53, 80, 110, 135, 139, 143, 443, 445, 993, 995,
          1723, 3306, 3389, 5900, 8080, 8443, 11434, 18081, 27017, 8898 };

    static string PortName(int p) => p switch
    {
        21 => "FTP", 22 => "SSH", 23 => "Telnet", 25 => "SMTP", 53 => "DNS",
        80 => "HTTP", 110 => "POP3", 135 => "RPC", 139 => "NetBIOS",
        143 => "IMAP", 443 => "HTTPS", 445 => "SMB", 993 => "IMAPS",
        995 => "POP3S", 1723 => "PPTP", 3306 => "MySQL", 3389 => "RDP",
        5900 => "VNC", 8080 => "HTTP-alt", 8443 => "HTTPS-alt",
        11434 => "Ollama", 18081 => "AI Web Pentest proxy",
        27017 => "MongoDB", 8898 => "old Jarvis", _ => ""
    };

    // ---- Security dashboard (registry read-only, no admin) ----
    static int? RegInt(string path, string name)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(path);
            return k?.GetValue(name) is int i ? i : null;
        }
        catch { return null; }
    }
    static bool RegKeyExists(string path)
    {
        try { using var k = Registry.LocalMachine.OpenSubKey(path); return k != null; }
        catch { return false; }
    }

    public sealed record SecurityReport(string Text, int Score);

    public static SecurityReport SecurityStatus()
    {
        int score = 0;
        var parts = new List<string>();

        int? rtOff = RegInt(@"SOFTWARE\Microsoft\Windows Defender\Real-Time Protection",
            "DisableRealtimeMonitoring");
        bool defenderOn = rtOff != 1;
        if (defenderOn) score += 25;
        parts.Add($"Defender real-time: {(defenderOn ? "ON" : "OFF — turn it on, Sir")}");

        int fwOn = 0;
        foreach (string profile in new[] { "DomainProfile", "StandardProfile", "PublicProfile" })
            if (RegInt($@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\{profile}",
                    "EnableFirewall") == 1) fwOn++;
        if (fwOn == 3) score += 25; else score += fwOn * 6;
        parts.Add($"Firewall profiles on: {fwOn}/3");

        int? uac = RegInt(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA");
        if (uac == 1) score += 15;
        parts.Add($"UAC: {(uac == 1 ? "ON" : uac == 0 ? "OFF — risky, Sir" : "unknown")}");

        int? au = RegInt(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update",
            "AUOptions");
        bool updateAuto = au is null or 4; // 4 = auto download+install; absent = default auto
        if (updateAuto) score += 15;
        parts.Add($"Windows Update: {(updateAuto ? "automatic" : "not fully automatic (AUOptions=" + au + ")")}");

        bool rebootPending =
            RegKeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending") ||
            RegKeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
        if (!rebootPending) score += 10;
        parts.Add(rebootPending ? "Update reboot: PENDING — restart when free, Sir"
                                : "Update reboot: none pending");

        int exposed = ListeningPorts().Count(x => !x.LoopbackOnly);
        score += exposed <= 5 ? 10 : exposed <= 15 ? 6 : 2;
        parts.Add($"Listening TCP ports: {exposed} reachable beyond this PC");

        score = Math.Clamp(score, 0, 100);
        string grade = score >= 85 ? "strong" : score >= 65 ? "okay" : score >= 45 ? "weak" : "poor";
        return new SecurityReport(
            $"Security health {score}/100 ({grade}), Sir. " + string.Join(". ", parts) + ".",
            score);
    }

    // ---- Listening ports + owning process (iphlpapi, read-only) ----
    public sealed record ListeningPort(int Port, string Address, int Pid, string Process, bool LoopbackOnly);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort,
        int ipVersion, int tableClass, int reserved);

    public static List<ListeningPort> ListeningPorts()
    {
        var list = new List<ListeningPort>();
        try
        {
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2 /*AF_INET*/,
                5 /*TCP_TABLE_OWNER_PID_LISTENER*/, 0);
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buf, ref size, false, 2, 5, 0) != 0) return list;
                int count = Marshal.ReadInt32(buf);
                int rowSize = 24; // MIB_TCPROW_OWNER_PID: 6 x uint
                for (int i = 0; i < count; i++)
                {
                    IntPtr row = buf + 4 + i * rowSize;
                    uint localAddr = (uint)Marshal.ReadInt32(row, 4);
                    uint rawPort = (uint)Marshal.ReadInt32(row, 8);
                    int port = (int)(((rawPort & 0xff) << 8) | ((rawPort >> 8) & 0xff));
                    int pid = Marshal.ReadInt32(row, 20);
                    var ip = new IPAddress(BitConverter.GetBytes(localAddr));
                    string proc = "?";
                    try { proc = Process.GetProcessById(pid).ProcessName; } catch { }
                    list.Add(new ListeningPort(port, ip.ToString(), pid, proc,
                        IPAddress.IsLoopback(ip)));
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { /* fall through with what we have */ }
        return list.OrderBy(x => x.Port).ToList();
    }

    public static string ListeningPortsText(int max = 30)
    {
        var ports = ListeningPorts();
        if (ports.Count == 0) return "No listening TCP ports found, Sir.";
        var lines = ports.Take(max).Select(p =>
            $"{p.Port}{(PortName(p.Port).Length > 0 ? " " + PortName(p.Port) : "")} " +
            $"on {p.Address} ({p.Process}, pid {p.Pid}){(p.LoopbackOnly ? " [this PC only]" : "")}");
        return $"Listening ports ({ports.Count}), Sir: " + string.Join("; ", lines) +
               (ports.Count > max ? $"; …and {ports.Count - max} more." : ".");
    }

    // ---- Startup programs (registry Run keys + Startup folders, names only) ----
    public static List<string> StartupPrograms()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        void ReadRun(RegistryKey hive, string path, string tag)
        {
            try
            {
                using var k = hive.OpenSubKey(path);
                if (k == null) return;
                foreach (string n in k.GetValueNames())
                    if (n.Length > 0) names.Add($"{n} [{tag}]");
            }
            catch { }
        }
        ReadRun(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "user");
        ReadRun(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "all users");
        ReadRun(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "all users 32-bit");
        foreach (var folder in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
        })
        {
            try
            {
                if (Directory.Exists(folder))
                    foreach (string f in Directory.GetFiles(folder))
                        names.Add($"{Path.GetFileNameWithoutExtension(f)} [startup folder]");
            }
            catch { }
        }
        return names.ToList();
    }

    // ---- Installed apps (uninstall registry, names only) ----
    public static List<string> InstalledApps(string filter = "")
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        void ReadUninstall(RegistryKey hive, string path)
        {
            try
            {
                using var k = hive.OpenSubKey(path);
                if (k == null) return;
                foreach (string sub in k.GetSubKeyNames())
                {
                    try
                    {
                        using var app = k.OpenSubKey(sub);
                        if (app?.GetValue("DisplayName") is string dn && dn.Trim().Length > 0 &&
                            app.GetValue("SystemComponent") is not 1)
                            names.Add(dn.Trim());
                    }
                    catch { }
                }
            }
            catch { }
        }
        ReadUninstall(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
        ReadUninstall(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall");
        ReadUninstall(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
        var list = names.ToList();
        if (filter.Length > 0)
            list = list.Where(n => n.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        return list;
    }

    // ---- WiFi info (SSID/signal/security only, never passwords) ----
    public static async Task<string> WifiInfoAsync()
    {
        try
        {
            var profile = Windows.Networking.Connectivity.NetworkInformation
                .GetInternetConnectionProfile();
            string connected = "";
            try { connected = profile?.WlanConnectionProfileDetails?.GetConnectedSsid() ?? ""; }
            catch { }
            var access = await Windows.Devices.WiFi.WiFiAdapter.RequestAccessAsync();
            if (access != Windows.Devices.WiFi.WiFiAccessStatus.Allowed)
                return connected.Length > 0
                    ? $"Connected WiFi: {connected}, Sir. (Signal/security need WiFi access permission.)"
                    : "WiFi access is not allowed for Jarvis, Sir. Check Windows Settings > Privacy > Location/WiFi.";
            var adapters = await Windows.Devices.WiFi.WiFiAdapter.FindAllAdaptersAsync();
            var lines = new List<string>();
            foreach (var adapter in adapters)
                foreach (var net in adapter.NetworkReport.AvailableNetworks)
                {
                    if (string.IsNullOrEmpty(net.Ssid)) continue;
                    string mark = net.Ssid == connected ? " [connected]" : "";
                    lines.Add($"{net.Ssid}{mark} signal {net.SignalBars}/5, " +
                              $"{net.SecuritySettings.NetworkAuthenticationType}/" +
                              $"{net.SecuritySettings.NetworkEncryptionType}");
                    if (lines.Count >= 12) break;
                }
            return lines.Count == 0
                ? "No WiFi networks seen, Sir (adapter off or wired only)."
                : "WiFi networks, Sir: " + string.Join("; ", lines) + ".";
        }
        catch (Exception ex) { return "WiFi info failed, Sir: " + FriendlyError.Safe(ex); }
    }

    public static async Task<string> PublicIpAsync()
    {
        try
        {
            using var http = NetGuard.CredentialClient(6); // no redirects
            string ip = (await http.GetStringAsync("https://api.ipify.org")).Trim();
            if (ip.Length > 64) return "Public IP check gave a strange answer, Sir.";
            return IPAddress.TryParse(ip, out _)
                ? $"Your public IP is {ip}, Sir. (Asked api.ipify.org, as you requested.)"
                : "Public IP check gave a strange answer, Sir.";
        }
        catch { return "Public IP check failed, Sir — no internet or service down."; }
    }

    // ---- Port connect-check (common ports only, rate-limited) ----
    public static async Task<List<int>> OpenPortsAsync(IPAddress ip, IEnumerable<int> ports,
        int timeoutMs = 500, CancellationToken ct = default)
    {
        var open = new List<int>();
        using var gate = new SemaphoreSlim(16);
        var tasks = ports.Select(async port =>
        {
            await gate.WaitAsync(ct);
            try
            {
                using var client = new TcpClient();
                var connect = client.ConnectAsync(ip, port);
                if (await Task.WhenAny(connect, Task.Delay(timeoutMs, ct)) == connect &&
                    client.Connected)
                    lock (open) open.Add(port);
            }
            catch { /* closed/filtered */ }
            finally { gate.Release(); }
        });
        await Task.WhenAll(tasks);
        open.Sort();
        return open;
    }

    public static string FormatOpenPorts(string host, List<int> open) =>
        open.Count == 0
            ? $"{host}: no common ports open, Sir."
            : $"{host}: open common ports " +
              string.Join(", ", open.Select(p => p + (PortName(p).Length > 0 ? " " + PortName(p) : ""))) +
              ", Sir.";

    // LAN: ping sweep /24 then common ports on alive hosts. Caller must have
    // scope approval first. Rate-limited, capped.
    public static async Task<string> LanScanAsync(string subnet24, CancellationToken ct = default)
    {
        var m = Regex.Match(subnet24, @"^(\d+\.\d+\.\d+)\.0/24$");
        if (!m.Success) return "I only scan a private /24 subnet, Sir.";
        string baseIp = m.Groups[1].Value;
        if (!IPAddress.TryParse(baseIp + ".1", out var probe) ||
            CyberScope.Classify(probe) != ScanScope.PrivateLan)
            return "That subnet is not private LAN, Sir. Blocked.";
        var alive = new List<string>();
        using var gate = new SemaphoreSlim(32);
        var pings = Enumerable.Range(1, 254).Select(async i =>
        {
            await gate.WaitAsync(ct);
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync($"{baseIp}.{i}", 300);
                if (reply.Status == IPStatus.Success)
                    lock (alive) alive.Add($"{baseIp}.{i}");
            }
            catch { }
            finally { gate.Release(); }
        });
        await Task.WhenAll(pings);
        alive.Sort((a, b) => int.Parse(a.Split('.')[3]).CompareTo(int.Parse(b.Split('.')[3])));
        var lines = new List<string>();
        foreach (string host in alive.Take(32))
        {
            var open = await OpenPortsAsync(IPAddress.Parse(host), CommonPorts, 450, ct);
            lines.Add(FormatOpenPorts(host, open).Replace(", Sir.", ""));
            await Task.Delay(120, ct); // rate limit between hosts
        }
        return $"LAN scan {subnet24} done, Sir. Alive hosts: {alive.Count}. " +
               (lines.Count > 0 ? string.Join(" | ", lines) + "." : "No host answered ping.");
    }

    // ---- Hash + local file heuristics (user folders only via PathGuard) ----
    public static string HashFileText(string fullPath)
    {
        using var fs = File.OpenRead(fullPath);
        string hash = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        return $"SHA256 of {Path.GetFileName(fullPath)}: {hash}, Sir.";
    }

    public static string FileHeuristicsText(string fullPath)
    {
        var fi = new FileInfo(fullPath);
        var notes = new List<string>();
        string ext = fi.Extension.ToLowerInvariant();
        byte[] head = new byte[8];
        int read = 0;
        using (var fs = File.OpenRead(fullPath)) read = fs.Read(head, 0, 8);
        string magic =
            read >= 2 && head[0] == 'M' && head[1] == 'Z' ? "Windows executable (MZ)" :
            read >= 4 && head[0] == 'P' && head[1] == 'K' ? "ZIP container" :
            read >= 4 && Encoding.ASCII.GetString(head, 0, 4) == "%PDF" ? "PDF" :
            read >= 4 && head[0] == 0x89 && head[1] == 'P' ? "PNG image" :
            read >= 3 && head[0] == 0xFF && head[1] == 0xD8 ? "JPEG image" : "unknown/other";
        bool exeExt = ext is ".exe" or ".dll" or ".scr" or ".com" or ".msi" or ".bat" or ".cmd" or ".ps1" or ".vbs" or ".js";
        if (magic.StartsWith("Windows executable") && !exeExt)
            notes.Add("WARNING: file is really an executable but extension says otherwise");
        if (exeExt && !magic.StartsWith("Windows executable") && ext is ".exe" or ".dll" or ".scr")
            notes.Add("extension says executable but content does not start like one");
        string name = fi.Name;
        if (Regex.IsMatch(name, @"\.[A-Za-z0-9]{2,4}\.(exe|scr|bat|cmd|ps1|vbs|js)$",
                RegexOptions.IgnoreCase))
            notes.Add("WARNING: double extension (classic trick)");
        if (ext is ".exe" or ".dll")
        {
            bool signed = false;
            try
            {
#pragma warning disable SYSLIB0057 // Authenticode signer of a signed exe/dll
                using var cert = X509Certificate.CreateFromSignedFile(fullPath);
#pragma warning restore SYSLIB0057
                signed = cert != null;
            }
            catch { signed = false; }
            notes.Add(signed ? "digitally signed" : "NOT digitally signed");
        }
        if (fi.Length == 0) notes.Add("empty file");
        if (fi.Length > 500L * 1024 * 1024) notes.Add("very large file");
        string hash;
        using (var fs = File.OpenRead(fullPath))
            hash = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        return $"{name}: {fi.Length / 1024.0:F0} KB, content looks like {magic}. " +
               (notes.Count > 0 ? string.Join("; ", notes) + ". " : "No local red flags. ") +
               $"SHA256 {hash}. Local heuristics only, Sir — not an antivirus verdict.";
    }

    // ---- Passwords: strength local, generate show-once, never stored ----
    static readonly string[] CommonPasswords =
        { "password", "123456", "12345678", "qwerty", "letmein", "admin",
          "welcome", "monkey", "dragon", "football", "iloveyou", "abc123",
          "jarvis", "dynamo", "india", "cricket" };

    public static (int score, string text) PasswordStrength(string pw)
    {
        if (pw.Length == 0) return (0, "Empty password, Sir.");
        int classes = (pw.Any(char.IsLower) ? 1 : 0) + (pw.Any(char.IsUpper) ? 1 : 0) +
                      (pw.Any(char.IsDigit) ? 1 : 0) + (pw.Any(c => !char.IsLetterOrDigit(c)) ? 1 : 0);
        int pool = (pw.Any(char.IsLower) ? 26 : 0) + (pw.Any(char.IsUpper) ? 26 : 0) +
                   (pw.Any(char.IsDigit) ? 10 : 0) + (pw.Any(c => !char.IsLetterOrDigit(c)) ? 33 : 0);
        double bits = pw.Length * Math.Log2(Math.Max(pool, 2));
        var notes = new List<string>();
        if (CommonPasswords.Any(c => pw.Contains(c, StringComparison.OrdinalIgnoreCase)))
        { bits -= 30; notes.Add("contains a common word"); }
        if (Regex.IsMatch(pw, @"(.)\1\1")) { bits -= 10; notes.Add("repeated characters"); }
        if (Regex.IsMatch(pw, @"012|123|234|345|456|567|678|789|abc|qwe", RegexOptions.IgnoreCase))
        { bits -= 10; notes.Add("sequence pattern"); }
        if (pw.Length < 12) notes.Add("shorter than 12 characters");
        if (classes < 3) notes.Add("uses few character types");
        int score = (int)Math.Clamp(bits, 0, 100);
        string grade = bits >= 80 ? "strong" : bits >= 60 ? "good" : bits >= 40 ? "fair" : "weak";
        return (score,
            $"Password strength: {grade} (~{Math.Max(bits, 0):F0} bits, {pw.Length} chars, {classes} types)" +
            (notes.Count > 0 ? " — " + string.Join(", ", notes) : "") +
            ". Checked locally, never stored, Sir.");
    }

    public static string GeneratePassword(int length = 20)
    {
        length = Math.Clamp(length, 12, 64);
        const string lower = "abcdefghjkmnpqrstuvwxyz";
        const string upper = "ABCDEFGHJKMNPQRSTUVWXYZ";
        const string digits = "23456789";
        const string symbols = "!@#$%^&*()-_=+[]{}?";
        string all = lower + upper + digits + symbols;
        char Pick(string set) => set[RandomNumberGenerator.GetInt32(set.Length)];
        var chars = new List<char> { Pick(lower), Pick(upper), Pick(digits), Pick(symbols) };
        while (chars.Count < length) chars.Add(Pick(all));
        // Fisher-Yates with crypto RNG
        for (int i = chars.Count - 1; i > 0; i--)
        {
            int j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars.ToArray());
    }

    // ---- Encode/decode + JWT (local only) ----
    public static string EncodeDecode(string mode, string input)
    {
        try
        {
            return mode switch
            {
                "base64-encode" => Convert.ToBase64String(Encoding.UTF8.GetBytes(input)),
                "base64-decode" => Encoding.UTF8.GetString(Convert.FromBase64String(input.Trim())),
                "hex-encode" => Convert.ToHexString(Encoding.UTF8.GetBytes(input)).ToLowerInvariant(),
                "hex-decode" => Encoding.UTF8.GetString(Convert.FromHexString(
                    Regex.Replace(input, @"\s|0x", ""))),
                "url-encode" => Uri.EscapeDataString(input),
                "url-decode" => Uri.UnescapeDataString(input),
                _ => "Unknown mode, Sir."
            };
        }
        catch { return "That input does not decode cleanly, Sir."; }
    }

    public static string JwtDecode(string token)
    {
        var parts = token.Trim().Split('.');
        if (parts.Length != 3) return "That is not a JWT (needs 3 dot parts), Sir.";
        string DecodePart(string p)
        {
            p = p.Replace('-', '+').Replace('_', '/');
            while (p.Length % 4 != 0) p += "=";
            return Encoding.UTF8.GetString(Convert.FromBase64String(p));
        }
        try
        {
            string header = DecodePart(parts[0]);
            string payload = DecodePart(parts[1]);
            string expiry = "";
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("exp", out var exp) &&
                exp.ValueKind == JsonValueKind.Number)
            {
                var when = DateTimeOffset.FromUnixTimeSeconds(exp.GetInt64());
                expiry = $" Expires {when.LocalDateTime:yyyy-MM-dd HH:mm} " +
                         $"({(when > DateTimeOffset.Now ? "still valid time-wise" : "EXPIRED")}).";
            }
            return $"JWT header: {header} Payload: {payload}.{expiry} " +
                   "Signature NOT verified locally, Sir — never trust a JWT without verifying it.";
        }
        catch { return "JWT parts do not decode, Sir."; }
    }

    // ---- DNS lookup (DNS only, no WHOIS scraping) ----
    public static async Task<string> DnsLookupAsync(string host)
    {
        host = host.Trim().TrimEnd('.');
        if (!Regex.IsMatch(host, @"^[A-Za-z0-9\-\.]+$"))
            return "Give me a clean domain or IP, Sir.";
        try
        {
            if (IPAddress.TryParse(host, out var ip))
            {
                var entry = await Dns.GetHostEntryAsync(ip);
                return $"{host} reverse DNS: {entry.HostName}, Sir.";
            }
            var addrs = await Dns.GetHostAddressesAsync(host);
            if (addrs.Length == 0) return $"{host} has no DNS addresses, Sir.";
            return $"{host} resolves to {string.Join(", ", addrs.Select(a => a.ToString()))}, Sir. (DNS only.)";
        }
        catch { return $"DNS lookup failed for {host}, Sir."; }
    }

    // ---- Event log summary (read-only) ----
    public static string EventLogSummary()
    {
        var parts = new List<string>();
        try
        {
            var q = new EventLogQuery("Security", PathType.LogName,
                "*[System[(EventID=4625)]]") { ReverseDirection = true };
            using var reader = new EventLogReader(q);
            int failed = 0; string last = "";
            for (EventRecord? rec = reader.ReadEvent(); rec != null && failed < 50;
                 rec = reader.ReadEvent())
            {
                failed++;
                if (last.Length == 0 && rec.TimeCreated.HasValue)
                    last = rec.TimeCreated.Value.ToString("yyyy-MM-dd HH:mm");
                rec.Dispose();
            }
            parts.Add(failed == 0
                ? "failed logins (4625): none in Security log"
                : $"failed logins (4625): {failed}{(failed >= 50 ? "+" : "")} recent, last {last}");
        }
        catch { parts.Add("Security log needs admin to read — skipped honestly"); }
        try
        {
            var q = new EventLogQuery("System", PathType.LogName,
                "*[System[(Level=1 or Level=2)]]") { ReverseDirection = true };
            using var reader = new EventLogReader(q);
            var seen = new List<string>();
            for (EventRecord? rec = reader.ReadEvent(); rec != null && seen.Count < 5;
                 rec = reader.ReadEvent())
            {
                seen.Add($"{rec.ProviderName} #{rec.Id} " +
                         $"{rec.TimeCreated:MM-dd HH:mm}");
                rec.Dispose();
            }
            parts.Add(seen.Count == 0 ? "System errors: none recent"
                : "recent System errors: " + string.Join("; ", seen));
        }
        catch { parts.Add("System log unreadable"); }
        return "Event logs, Sir: " + string.Join(". ", parts) + ".";
    }

    // ---- Digital twin: network map mesh (PC - router - internet - phone) ----
    public static Mesh NetworkMapMesh()
    {
        Color C(byte r, byte g, byte b) => Color.FromArgb(255, r, g, b);
        var gold = JarvisTheme.Blue ? C(60, 200, 255) : C(255, 170, 60);
        var orange = JarvisTheme.Blue ? C(40, 140, 255) : C(255, 120, 30);
        var blue = C(70, 160, 255); var green = C(80, 230, 140);
        var mesh = new Mesh { Name = "network map" };
        // PC (left): monitor + stand + tower
        var pc = new PartBuilder("pc", blue);
        pc.Box(new Vector3(-1.05f, 0.25f, 0), new Vector3(0.62f, 0.42f, 0.05f));
        pc.Box(new Vector3(-1.05f, -0.08f, 0), new Vector3(0.10f, 0.24f, 0.05f));
        pc.Box(new Vector3(-1.05f, -0.24f, 0), new Vector3(0.42f, 0.05f, 0.22f));
        mesh.Parts.Add(pc.Part);
        // Router (centre): body + antennas + lights
        var router = new PartBuilder("router", orange);
        router.Box(new Vector3(0, -0.15f, 0), new Vector3(0.66f, 0.16f, 0.44f));
        router.Cylinder(new Vector3(-0.24f, -0.08f, -0.14f), new Vector3(-0.34f, 0.48f, -0.14f), 0.022f);
        router.Cylinder(new Vector3(0.24f, -0.08f, -0.14f), new Vector3(0.34f, 0.48f, -0.14f), 0.022f);
        router.Cylinder(new Vector3(0, -0.08f, -0.16f), new Vector3(0, 0.54f, -0.16f), 0.022f);
        mesh.Parts.Add(router.Part);
        var lights = new PartBuilder("lights", green);
        for (int i = 0; i < 4; i++)
            lights.Sphere(new Vector3(-0.21f + i * 0.14f, -0.15f, 0.23f), 0.028f, 10, 8);
        mesh.Parts.Add(lights.Part);
        // Internet (right): globe + ring
        var net = new PartBuilder("internet", gold);
        net.Sphere(new Vector3(1.08f, 0.22f, 0), 0.34f, 22, 16);
        net.Torus(new Vector3(1.08f, 0.22f, 0), 0.46f, 0.018f, 32, 8);
        mesh.Parts.Add(net.Part);
        // Phone (bottom centre-left)
        var phone = new PartBuilder("phone", green);
        phone.Box(new Vector3(-0.45f, -0.62f, 0.18f), new Vector3(0.20f, 0.38f, 0.04f), rotZ: 0.18f);
        mesh.Parts.Add(phone.Part);
        // Links
        var links = new PartBuilder("links", gold, 200);
        links.Cylinder(new Vector3(-0.72f, 0.10f, 0), new Vector3(-0.34f, -0.05f, 0), 0.016f);
        links.Cylinder(new Vector3(0.34f, -0.02f, 0), new Vector3(0.74f, 0.16f, 0), 0.016f);
        links.Cylinder(new Vector3(-0.40f, -0.42f, 0.14f), new Vector3(-0.18f, -0.22f, 0.05f), 0.014f);
        mesh.Parts.Add(links.Part);
        return mesh.Normalized();
    }
}

// ---- Cyber tutor: defensive explanations + quiz + lab checklists ----
public static class CyberTutor
{
    static readonly Dictionary<string, string> Topics = new(StringComparer.OrdinalIgnoreCase)
    {
        ["phishing"] = "Phishing is a fake message/site that tricks you to give password or click bad link. Defence: check sender domain letter by letter, hover link before click, never login from email link — open site yourself, use 2FA.",
        ["xss"] = "XSS (cross-site scripting): attacker injects JavaScript into a page, it runs in victim browser and can steal session. Defence for builders: encode output, sanitise input, Content-Security-Policy, HttpOnly cookies. Test only on your own lab app.",
        ["sqli"] = "SQL injection: attacker puts SQL code into input so database query changes. Defence: parameterised queries/prepared statements always, least-privilege DB user, never build SQL by joining strings.",
        ["sql injection"] = "SQL injection: attacker puts SQL code into input so database query changes. Defence: parameterised queries/prepared statements always, least-privilege DB user, never build SQL by joining strings.",
        ["csrf"] = "CSRF: a bad site makes your logged-in browser send a request to a good site. Defence: anti-CSRF tokens, SameSite cookies, check Origin header.",
        ["malware"] = "Malware is bad software: virus, trojan, spyware, ransomware. Defence: Defender on, update Windows/apps, download only from official sites, check file hash/signature, backup offline.",
        ["ransomware"] = "Ransomware encrypts your files and demands money. Defence: 3-2-1 backups (one offline), updates, least privilege, never open unknown attachments, test restore.",
        ["2fa"] = "2FA = password + second proof (authenticator app best, SMS weaker). Even if password leaks, attacker still cannot login. Turn it on for email first — email resets everything.",
        ["vpn"] = "VPN encrypts traffic to VPN server and hides your IP from sites. It does not make you anonymous or safe from phishing/malware. Trust matters: VPN provider can see traffic metadata.",
        ["firewall"] = "Firewall controls which network connections are allowed in/out. Windows Firewall on + few listening ports = smaller attack surface. Say 'listening ports' and I will show yours.",
        ["password"] = "Strong password: long (16+), unique per site, password manager, 2FA. Say 'generate password' and I make one locally, shown once.",
        ["hash"] = "Hash is a one-way fingerprint of data (SHA256). Same file = same hash. Use it to verify downloads. Say 'hash file <name>'.",
        ["port scan"] = "Port scan checks which network doors (ports) answer. Defenders use it on own systems to find exposed services. Scanning others without permission can be illegal — I only scan your PC, or LAN/external with your scope approval.",
        ["encryption"] = "Encryption scrambles data with a key so only key holder can read it. HTTPS = TLS encryption between browser and site. Hashing is different: one-way, no key, cannot reverse.",
    };

    public static string? Explain(string topic) =>
        Topics.TryGetValue(topic.Trim().ToLowerInvariant(), out var text) ? text : null;

    static readonly (string q, string[] options, int answer, string why)[] Quiz =
    {
        ("A login page link comes by email. Safest action?",
            new[] { "Click and login fast", "Open the site yourself by typing address", "Reply asking if real" }, 1,
            "Phishing copies login pages. Type the address yourself."),
        ("Best defence against SQL injection?",
            new[] { "Hide error messages", "Parameterised queries", "Longer table names" }, 1,
            "Parameters keep user input as data, never SQL code."),
        ("Which backup saves you from ransomware?",
            new[] { "Same disk copy", "Cloud sync only", "Offline/external backup, tested" }, 2,
            "Ransomware encrypts connected drives too. Offline copy survives."),
        ("XSS mainly attacks…",
            new[] { "The database", "Victim's browser", "The firewall" }, 1,
            "Injected script runs in the victim browser session."),
        ("Strongest everyday login setup?",
            new[] { "Same password everywhere", "Unique password + authenticator 2FA", "Password in a text file" }, 1,
            "Unique + 2FA stops credential stuffing."),
    };
    static int _quizIndex = -1;

    public static string NextQuiz()
    {
        _quizIndex = (_quizIndex + 1) % Quiz.Length;
        var (q, options, _, _) = Quiz[_quizIndex];
        return $"Cyber quiz, Sir: {q} " +
               string.Join("  ", options.Select((o, i) => $"{(char)('A' + i)}) {o}")) +
               "  Reply: answer A / B / C.";
    }

    public static string? CheckQuizAnswer(string letter)
    {
        if (_quizIndex < 0) return null;
        int pick = char.ToUpperInvariant(letter.Trim()[0]) - 'A';
        var (_, _, answer, why) = Quiz[_quizIndex];
        _quizIndex = -1;
        return pick == answer
            ? $"Correct, Sir. {why} Say 'quiz cyber' for next."
            : $"Not quite, Sir. Answer was {(char)('A' + answer)}. {why} Say 'quiz cyber' for next.";
    }

    public static string LabChecklist(string kind) => kind switch
    {
        "web" => "Web lab checklist, Sir: 1) Local VM/container only, snapshot first. 2) DVWA/Juice Shop/WebGoat inside lab network. 3) Burp proxy on lab browser. 4) Practice: SQLi, XSS, CSRF, auth bypass — lab targets only. 5) Write fix for each finding. 6) Never point tools at real sites without written permission.",
        "network" => "Network lab checklist, Sir: 1) Isolated host-only network. 2) Metasploitable/Windows VM snapshot. 3) Map hosts/ports (your lab scope). 4) Check services, patch one, rescan. 5) Wireshark capture your own traffic. 6) Document scope + findings.",
        _ => "Lab checklist, Sir: 1) Own VM/lab only, snapshot first. 2) Write scope: exact IPs/hosts you own. 3) One skill at a time. 4) Note command, result, fix. 5) Restore snapshot after. Say 'lab checklist web' or 'lab checklist network' for detail."
    };
}

// ---- Plugins: JSON manifest, same validation as skills, no shell ----
public sealed record PluginDef(string Name, string Description, string Version,
    List<string> Permissions, List<AgentStep> Steps);

public sealed class PluginStore
{
    readonly string _dir;
    public PluginStore(string? dir = null) =>
        _dir = dir ?? Path.Combine(JarvisCore.DataDir, "plugins");
    public string Dir => _dir;

    static readonly HashSet<string> AllowedPermissions =
        new(StringComparer.OrdinalIgnoreCase) { "read", "tools", "hologram", "memory" };

    public void EnsureSamples()
    {
        Directory.CreateDirectory(_dir);
        string p = Path.Combine(_dir, "security-checkup.json");
        if (!File.Exists(p))
            File.WriteAllText(p, JsonSerializer.Serialize(new
            {
                name = "security-checkup",
                description = "Defensive check: security status, listening ports, startup programs",
                version = "1.0",
                permissions = new[] { "read" },
                steps = new[]
                {
                    new { tool = "security_status", args = new Dictionary<string, string>() },
                    new { tool = "listening_ports", args = new Dictionary<string, string>() },
                    new { tool = "startup_programs", args = new Dictionary<string, string>() },
                }
            }, new JsonSerializerOptions { WriteIndented = true }));
    }

    public (PluginDef? plugin, string? error) LoadFile(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            string Get(string n) => root.TryGetProperty(n, out var v) &&
                v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            string name = Get("name");
            if (name.Length == 0) name = Path.GetFileNameWithoutExtension(path);
            var permissions = new List<string>();
            if (root.TryGetProperty("permissions", out var permEl) &&
                permEl.ValueKind == JsonValueKind.Array)
                foreach (var el in permEl.EnumerateArray())
                    if (el.ValueKind == JsonValueKind.String)
                        permissions.Add((el.GetString() ?? "").Trim().ToLowerInvariant());
            foreach (string perm in permissions)
                if (!AllowedPermissions.Contains(perm))
                    return (null, $"plugin '{name}' asks unknown permission '{perm}' — refused");
            var steps = new List<AgentStep>();
            if (root.TryGetProperty("steps", out var stepsEl) &&
                stepsEl.ValueKind == JsonValueKind.Array)
                foreach (var el in stepsEl.EnumerateArray())
                {
                    string tool = el.TryGetProperty("tool", out var tEl) &&
                        tEl.ValueKind == JsonValueKind.String
                        ? (tEl.GetString() ?? "").Trim().ToLowerInvariant() : "";
                    var args = new Dictionary<string, string>();
                    if (el.TryGetProperty("args", out var aEl) &&
                        aEl.ValueKind == JsonValueKind.Object)
                        foreach (var prop in aEl.EnumerateObject())
                            args[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                                ? prop.Value.GetString() ?? "" : prop.Value.ToString();
                    steps.Add(new AgentStep(tool, args));
                }
            string? err = AgentPlanner.Validate(new AgentPlan(name, steps, "plugin"));
            if (err != null) return (null, $"plugin '{name}' invalid: {err}");
            // Permission gate: read-only plugins may only run level-0 steps.
            if (!permissions.Contains("tools"))
                foreach (var step in steps)
                    if (AgentPlanner.LevelOf(step.Tool) > 0)
                        return (null, $"plugin '{name}' has no 'tools' permission but step " +
                                      $"'{step.Tool}' is not read-only — refused");
            return (new PluginDef(name, Get("description"), Get("version"),
                permissions, steps), null);
        }
        catch (Exception ex) { return (null, "plugin file error: " + ex.Message); }
    }

    public List<PluginDef> List()
    {
        EnsureSamples();
        var list = new List<PluginDef>();
        foreach (string file in Directory.GetFiles(_dir, "*.json").OrderBy(f => f))
        {
            var (plugin, _) = LoadFile(file);
            if (plugin != null) list.Add(plugin);
        }
        return list;
    }

    public PluginDef? Find(string name)
    {
        string q = name.Trim().ToLowerInvariant();
        return List().FirstOrDefault(p =>
            p.Name.ToLowerInvariant() == q ||
            p.Name.Replace('-', ' ').ToLowerInvariant() == q);
    }
}

// ---- Command routing for cyber mode ----
public static class CyberCommands
{
    public static string HelpText() =>
        "Cyber mode (defensive only), Sir: security status, listening ports, startup programs, " +
        "installed apps, wifi info, public ip, scan my pc ports, scan my network (scope approval), " +
        "scan host <host> (authorised + approval), hash file <name>, check file <name>, " +
        "password strength <password>, generate password, base64 encode/decode <text>, " +
        "hex encode/decode, url encode/decode, jwt decode <token>, dns lookup <domain>, " +
        "event logs, audit log search <word>, explain phishing/xss/sqli, quiz cyber, " +
        "lab checklist web/network, network map, list plugins, run plugin <name>. " +
        "No exploit/brute-force/attack tools, ever.";

    public static async Task<CyberResult?> TryHandleAsync(string question,
        Func<ApprovalRequest, Task<bool>>? approver, ToolStore store, PathGuard guard)
    {
        string raw = Fuzzy.Fix(question.Trim());
        string t = raw.ToLowerInvariant().TrimEnd('.', '!', '?').Trim();
        t = Regex.Replace(t, @"^(jarvis[,\s]+|please\s+|can you\s+|could you\s+)", "");
        var settings = CyberSettings.Load();

        bool IsCyberCommand() =>
            t is "cyber" or "cyber mode" or "cyber help" or "security status" or
                 "security check" or "security health" or "listening ports" or
                 "open ports" or "startup programs" or "startup apps" or
                 "installed apps" or "wifi info" or "wifi" or "public ip" or
                 "event logs" or "event log" or "failed logins" or
                 "network map" or "digital twin" or "system map" or
                 "list plugins" or "plugins" or "quiz cyber" or "cyber quiz" ||
            t.StartsWith("installed apps ") || t.StartsWith("hash file ") ||
            t.StartsWith("check file ") || t.StartsWith("password strength") ||
            t.StartsWith("generate password") || t.StartsWith("base64 ") ||
            t.StartsWith("hex ") || t.StartsWith("url encode") ||
            t.StartsWith("url decode") || t.StartsWith("jwt decode") ||
            t.StartsWith("dns lookup") || t.StartsWith("lookup domain") ||
            t.StartsWith("audit log search") || t.StartsWith("search audit") ||
            t.StartsWith("explain ") || t.StartsWith("lab checklist") ||
            t.StartsWith("run plugin") || t.StartsWith("scan ") ||
            t is "scan my network" or "lan scan" or "scan network" ||
            Regex.IsMatch(t, @"^answer\s+[abc]$");

        if (!IsCyberCommand()) return null;
        if (!settings.CyberEnabled)
            return new CyberResult("Cyber mode is off in Settings, Sir.");

        void Audit(string id, string summary, int level, bool? approved, string result) =>
            store.Audit(id, summary, level, approved, result);

        if (t is "cyber" or "cyber mode" or "cyber help")
            return new CyberResult(HelpText());

        if (t is "security status" or "security check" or "security health")
        {
            var report = CyberTools.SecurityStatus();
            Audit("cyber_security_status", "", 0, null, $"score={report.Score}");
            return new CyberResult(report.Text);
        }
        if (t is "listening ports" or "open ports")
        {
            string text = CyberTools.ListeningPortsText();
            Audit("cyber_listening_ports", "", 0, null, "ok");
            return new CyberResult(text);
        }
        if (t is "startup programs" or "startup apps")
        {
            var list = CyberTools.StartupPrograms();
            Audit("cyber_startup", "", 0, null, $"count={list.Count}");
            return new CyberResult(list.Count == 0
                ? "No startup programs found, Sir."
                : $"Startup programs ({list.Count}), Sir: {string.Join("; ", list.Take(30))}.");
        }
        if (t == "installed apps" || t.StartsWith("installed apps "))
        {
            string filter = t.Length > "installed apps".Length
                ? raw.Substring("installed apps".Length).Trim() : "";
            var list = CyberTools.InstalledApps(filter);
            Audit("cyber_installed_apps", "filter=" + filter, 0, null, $"count={list.Count}");
            return new CyberResult(list.Count == 0
                ? "No installed apps match, Sir."
                : $"Installed apps ({list.Count}{(filter.Length > 0 ? " matching '" + filter + "'" : "")}), Sir: " +
                  string.Join("; ", list.Take(40)) +
                  (list.Count > 40 ? $"; …and {list.Count - 40} more (say 'installed apps <word>' to filter)." : "."));
        }
        if (t is "wifi info" or "wifi")
        {
            string text = await CyberTools.WifiInfoAsync();
            Audit("cyber_wifi", "", 0, null, "ok");
            return new CyberResult(text);
        }
        if (t == "public ip")
        {
            string text = await CyberTools.PublicIpAsync();
            Audit("cyber_public_ip", "", 0, null, "ok");
            return new CyberResult(text);
        }
        if (t is "event logs" or "event log" or "failed logins")
        {
            string text = CyberTools.EventLogSummary();
            Audit("cyber_event_logs", "", 0, null, "ok");
            return new CyberResult(text);
        }
        if (t.StartsWith("audit log search") || t.StartsWith("search audit"))
        {
            string word = Regex.Replace(raw, @"^(audit log search|search audit)\s*", "",
                RegexOptions.IgnoreCase).Trim();
            var hits = store.AuditLast(100)
                .Where(l => word.Length == 0 ||
                            l.Contains(word, StringComparison.OrdinalIgnoreCase))
                .Take(15).ToList();
            return new CyberResult(hits.Count == 0
                ? $"No audit entries match '{word}', Sir."
                : "Audit matches, Sir:\n" + string.Join("\n", hits));
        }

        // ---- Scans: scope-gated ----
        if (t is "scan my network" or "lan scan" or "scan network" ||
            Regex.IsMatch(t, @"^scan\s+(subnet\s+)?\d+\.\d+\.\d+\.0/24$"))
        {
            string? subnet = Regex.Match(t, @"\d+\.\d+\.\d+\.0/24").Value;
            string? localSubnet = CyberScope.LocalSubnet24();
            if (localSubnet == null)
                return new CyberResult("I cannot find your private LAN subnet, Sir. Connect to WiFi/ethernet first.");
            // M8: LAN scan = your own private subnet only, nothing else.
            if (subnet.Length > 0 && subnet != localSubnet)
            {
                Audit("cyber_scope_lan_scan", "subnet=" + subnet, 3, false,
                    "not local subnet " + localSubnet);
                return new CyberResult(
                    $"Blocked, Sir. LAN scan only your own subnet {localSubnet} — {subnet} is not it.");
            }
            subnet = localSubnet;
            var req = new ApprovalRequest("cyber_lan_scan", 2,
                $"Defensive LAN scan of YOUR subnet {subnet}: ping sweep + common-port connect check, rate-limited. No exploit, no login attempts.",
                subnet);
            bool approved = await ApprovalGate.AskAsync(approver, req, TimeSpan.FromSeconds(60));
            Audit("cyber_scope_lan_scan", "subnet=" + subnet, 2, approved,
                approved ? "scope approved" : "scope denied/timeout");
            if (!approved)
                return new CyberResult("LAN scan cancelled, Sir. Scope approval is required.");
            string text = await CyberTools.LanScanAsync(subnet);
            Audit("cyber_lan_scan", "subnet=" + subnet, 2, true, "done");
            return new CyberResult(text);
        }
        if (t.StartsWith("scan "))
        {
            // scan my pc ports / scan localhost / scan host X [authorised]
            string rest = raw.Substring(5).Trim();
            string restLow = rest.ToLowerInvariant();
            bool authorisedTyped = restLow.Contains("authorised") || restLow.Contains("authorized");
            string host = Regex.Replace(rest,
                @"^(my pc ports|my pc|localhost ports|localhost|host|ports on|ports)\b\s*", "",
                RegexOptions.IgnoreCase).Trim();
            host = Regex.Replace(host,
                @"\s*(i confirm i am authorised|i confirm i am authorized|authorised|authorized)\s*$",
                "", RegexOptions.IgnoreCase).Trim();
            if (host.Length == 0 || host.Equals("my pc", StringComparison.OrdinalIgnoreCase))
                host = "localhost";
            host = host.Split(' ')[0];
            var ip = await CyberScope.ResolveAsync(host);
            if (ip == null)
                return new CyberResult($"I cannot resolve '{host}', Sir. Give a valid host/IP in your lab scope.");
            var scope = CyberScope.Classify(ip);
            if (scope == ScanScope.Blocked)
            {
                Audit("cyber_scope_scan", $"host={host} ip={ip}", 3, false, "blocked target");
                return new CyberResult($"Blocked, Sir. {host} ({ip}) is a protected/multicast/metadata target. I never scan those.");
            }
            if (scope == ScanScope.External && !authorisedTyped)
            {
                Audit("cyber_scope_scan", $"host={host} ip={ip}", 2, false,
                    "external without authorised scope phrase");
                return new CyberResult(
                    $"Blocked, Sir. {host} is outside your PC/LAN. Only scan systems you own or have written permission for. " +
                    $"If this is your authorised lab target, say exactly: scan host {host} I confirm I am authorised");
            }
            // M8: private target must sit inside your own local /24.
            if (scope == ScanScope.PrivateLan)
            {
                string? local24 = CyberScope.LocalSubnet24();
                byte[] ib = SsrfGuard.Unwrap(ip).GetAddressBytes();
                bool inLocal = local24 != null && ib.Length == 4 &&
                    local24.StartsWith($"{ib[0]}.{ib[1]}.{ib[2]}.");
                if (!inLocal)
                {
                    Audit("cyber_scope_scan", $"host={host} ip={ip}", 3, false,
                        "private but not local subnet");
                    return new CyberResult(
                        $"Blocked, Sir. {host} ({ip}) is private but not in your local subnet {local24 ?? "(unknown)"}. LAN scan is local-only.");
                }
            }
            if (scope != ScanScope.Localhost)
            {
                var req = new ApprovalRequest("cyber_host_scan", 2,
                    $"Defensive common-port connect check of {host} ({ip}), scope: {(scope == ScanScope.PrivateLan ? "your LAN" : "EXTERNAL authorised target")}. No exploit, no login attempts, rate-limited.",
                    $"{host} ({ip})");
                bool approved = await ApprovalGate.AskAsync(approver, req, TimeSpan.FromSeconds(60));
                Audit("cyber_scope_host_scan", $"host={host} ip={ip} scope={scope}", 2, approved,
                    approved ? "scope approved" : "scope denied/timeout");
                if (!approved)
                    return new CyberResult("Scan cancelled, Sir. Scope approval is required.");
            }
            var open = await CyberTools.OpenPortsAsync(ip, CyberTools.CommonPorts,
                scope == ScanScope.Localhost ? 400 : 700);
            Audit("cyber_host_scan", $"host={host} ip={ip} scope={scope}", 1,
                scope == ScanScope.Localhost ? null : true,
                "open=" + string.Join(",", open));
            return new CyberResult(CyberTools.FormatOpenPorts($"{host} ({ip})", open));
        }

        // ---- Files ----
        if (t.StartsWith("hash file ") || t.StartsWith("check file "))
        {
            bool hashOnly = t.StartsWith("hash file ");
            string input = raw.Substring(hashOnly ? 10 : 11).Trim();
            string? path = guard.Resolve(input);
            if (path == null || !File.Exists(path))
                return new CyberResult(
                    $"'{input}' not found inside Desktop/Downloads/Documents, Sir. System folders are blocked.");
            string text = hashOnly ? CyberTools.HashFileText(path)
                                   : CyberTools.FileHeuristicsText(path);
            Audit(hashOnly ? "cyber_hash_file" : "cyber_check_file",
                "file=" + Path.GetFileName(path), 0, null, "ok");
            return new CyberResult(text);
        }

        // ---- Passwords (sensitive: never saved/spoken/logged) ----
        if (t.StartsWith("password strength"))
        {
            string pw = Regex.Replace(raw, @"^password strength\s*(of\s*)?", "",
                RegexOptions.IgnoreCase);
            if (pw.Length == 0)
                return new CyberResult("Say: password strength <password>. It is checked locally and never stored, Sir.",
                    Sensitive: true);
            var (_, text) = CyberTools.PasswordStrength(pw);
            Audit("cyber_password_strength", "", 0, null, "checked (value not logged)");
            return new CyberResult(text, Sensitive: true);
        }
        if (t.StartsWith("generate password"))
        {
            bool copy = t.Contains("copy");
            int len = 20;
            var lenMatch = Regex.Match(t, @"\b(\d{2})\b");
            if (lenMatch.Success) len = int.Parse(lenMatch.Groups[1].Value);
            string pw = CyberTools.GeneratePassword(len);
            if (copy)
            {
                var req = new ApprovalRequest("cyber_password_copy", 2,
                    "Copy the newly generated password to clipboard (shown once, never stored)",
                    "clipboard");
                bool approved = await ApprovalGate.AskAsync(approver, req, TimeSpan.FromSeconds(60));
                Audit("cyber_password_generate", $"length={len} copy={approved}", 2, approved,
                    "generated (value not logged)");
                return new CyberResult(
                    $"Generated password (shown once, Sir): {pw}" +
                    (approved ? " — copied to clipboard." : " — copy denied, not copied."),
                    Sensitive: true, CopyText: approved ? pw : null);
            }
            Audit("cyber_password_generate", $"length={len}", 1, null,
                "generated (value not logged)");
            return new CyberResult(
                $"Generated password (shown once, never stored, Sir): {pw} " +
                "Say 'generate password and copy' if you want it on clipboard.",
                Sensitive: true);
        }

        // ---- Encode/decode/JWT/DNS ----
        var codec = Regex.Match(raw, @"^(base64|hex|url)\s+(encode|decode)\s+(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (codec.Success)
        {
            string mode = codec.Groups[1].Value.ToLowerInvariant() + "-" +
                          codec.Groups[2].Value.ToLowerInvariant();
            return new CyberResult(CyberTools.EncodeDecode(mode, codec.Groups[3].Value) + ", Sir.");
        }
        if (t.StartsWith("jwt decode"))
        {
            string token = raw.Substring("jwt decode".Length).Trim();
            return new CyberResult(CyberTools.JwtDecode(token), Sensitive: true);
        }
        if (t.StartsWith("dns lookup") || t.StartsWith("lookup domain"))
        {
            string host = Regex.Replace(raw, @"^(dns lookup|lookup domain)\s*", "",
                RegexOptions.IgnoreCase).Trim().Split(' ')[0];
            string text = await CyberTools.DnsLookupAsync(host);
            Audit("cyber_dns_lookup", "host=" + host, 0, null, "ok");
            return new CyberResult(text);
        }

        // ---- Tutor / quiz / checklist ----
        if (t.StartsWith("explain "))
        {
            string topic = t.Substring(8).Trim();
            string? text = CyberTutor.Explain(topic);
            if (text != null) return new CyberResult(text + " Sir.");
            return null; // unknown topic -> brain explains
        }
        if (t is "quiz cyber" or "cyber quiz")
            return new CyberResult(CyberTutor.NextQuiz());
        if (Regex.IsMatch(t, @"^answer\s+[abc]$"))
        {
            string? text = CyberTutor.CheckQuizAnswer(t[^1].ToString());
            if (text != null) return new CyberResult(text);
            return null;
        }
        if (t.StartsWith("lab checklist"))
        {
            string kind = t.Contains("web") ? "web" : t.Contains("network") ? "network" : "";
            return new CyberResult(CyberTutor.LabChecklist(kind));
        }

        // ---- Digital twin ----
        if (t is "network map" or "digital twin" or "system map")
        {
            var report = CyberTools.SecurityStatus();
            Audit("cyber_network_map", "", 0, null, $"score={report.Score}");
            return new CyberResult(
                $"Digital twin, Sir: your PC (left) → router (centre) → internet (right), phone below. " +
                $"Security health {report.Score}/100. Say 'security status' or 'listening ports' for detail, 'core' to return.",
                CyberTools.NetworkMapMesh(), "network map");
        }

        // ---- Plugins ----
        if (t is "list plugins" or "plugins")
        {
            var plugins = new PluginStore().List();
            return new CyberResult(plugins.Count == 0
                ? "No valid plugins, Sir."
                : "Plugins, Sir: " + string.Join("; ", plugins.Select(p =>
                    $"{p.Name} v{p.Version} [{string.Join(",", p.Permissions)}] — {p.Description}")) +
                  ". Say 'run plugin <name>'.");
        }
        if (t.StartsWith("run plugin"))
        {
            string name = raw.Substring("run plugin".Length).Trim();
            var plugin = new PluginStore().Find(name);
            if (plugin == null)
                return new CyberResult($"Plugin '{name}' not found or invalid, Sir. Say 'list plugins'.");
            Audit("cyber_run_plugin", "plugin=" + plugin.Name, 1, null, "started");
            return new CyberResult($"Running plugin {plugin.Name}, Sir.",
                Plan: new AgentPlan(plugin.Name, plugin.Steps, "plugin"));
        }
        return null;
    }
}
