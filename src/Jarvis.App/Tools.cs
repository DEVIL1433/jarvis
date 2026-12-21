using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using NAudio.CoreAudioApi;

namespace Jarvis.App;

// Milestone 4 — Windows tools with policy.
// Levels: 0 read (auto) / 1 safe action (auto) / 2 confirm (approval overlay,
// exact action+target, timeout = deny) / 3 blocked (admin/destructive/shell).
// AI/local intent can ONLY call this registry. No arbitrary shell/PowerShell/cmd.
// Every call is audit-logged to SQLite (args summary, no secrets).

public sealed class ToolSettings
{
    public bool ToolsEnabled { get; set; } = true;
    // Approval for level 2 is locked ON by design (not a real setting).
    public bool ApprovalAlwaysForLevel2 => true;

    readonly string _dir;
    public ToolSettings(string? dir = null) => _dir = dir ?? JarvisCore.DataDir;
    string JsonPath => Path.Combine(_dir, "tool-settings.json");

    public static ToolSettings Load(string? dir = null)
    {
        var s = new ToolSettings(dir);
        try
        {
            if (File.Exists(s.JsonPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(s.JsonPath));
                if (doc.RootElement.TryGetProperty("ToolsEnabled", out var v))
                    s.ToolsEnabled = v.GetBoolean();
            }
        }
        catch { /* corrupt -> defaults */ }
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JsonPath, JsonSerializer.Serialize(
            new { ToolsEnabled }, new JsonSerializerOptions { WriteIndented = true }));
    }
}

public sealed record ApprovalRequest(string ToolId, int Level, string Summary, string Target)
{
    public string Hash => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(ToolId + "|" + Summary + "|" + Target)))[..16];
}

public sealed record ToolResult(bool Ok, string Text, int Level, bool? Approved);

public sealed record ToolDef(string Id, int Level, string Description,
    Func<Dictionary<string, string>, ToolContext, Task<string>> Handler);

public sealed class ToolContext
{
    public required ToolStore Store { get; init; }
    public required PathGuard Guard { get; init; }
    public bool DryRun { get; init; }
}

// SQLite: audit + reminders/notes (real agenda). DB path injectable for tests.
public sealed class ToolStore
{
    readonly string _db;
    public ToolStore(string? dbPath = null) => _db = dbPath ?? JarvisCore.DbPath;
    public string DbPath => _db;

    SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_db)!);
        var c = new SqliteConnection($"Data Source={_db}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS tool_audit(id INTEGER PRIMARY KEY, created_at TEXT, tool_id TEXT,
  args_summary TEXT, level INTEGER, approved INTEGER, result TEXT);
CREATE TABLE IF NOT EXISTS reminders(id INTEGER PRIMARY KEY, title TEXT, due_at TEXT,
  created_at TEXT, done INTEGER DEFAULT 0, notified INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS notes(id INTEGER PRIMARY KEY, text TEXT, created_at TEXT);";
        cmd.ExecuteNonQuery();
        return c;
    }

    public static string Sanitize(string s)
    {
        s = SecretRedactor.Redact(s); // H7
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length > 200 ? s[..200] + "…" : s;
    }

    public void Audit(string toolId, string argsSummary, int level, bool? approved, string result)
    {
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO tool_audit(created_at,tool_id,args_summary,level,approved,result) VALUES($d,$t,$a,$l,$ap,$r)";
            cmd.Parameters.AddWithValue("$d", DateTimeOffset.Now.ToString("o"));
            cmd.Parameters.AddWithValue("$t", toolId);
            cmd.Parameters.AddWithValue("$a", Sanitize(argsSummary));
            cmd.Parameters.AddWithValue("$l", level);
            cmd.Parameters.AddWithValue("$ap", approved.HasValue ? (approved.Value ? 1 : 0) : DBNull.Value);
            cmd.Parameters.AddWithValue("$r", Sanitize(result));
            cmd.ExecuteNonQuery();
            using var cmd2 = c.CreateCommand();
            cmd2.CommandText = "INSERT INTO approvals(action,args_hash,target,decision,created_at) VALUES($a,$h,$tg,$de,$d)";
            cmd2.Parameters.AddWithValue("$a", toolId);
            cmd2.Parameters.AddWithValue("$h", Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(toolId + "|" + argsSummary)))[..16]);
            cmd2.Parameters.AddWithValue("$tg", Sanitize(argsSummary));
            cmd2.Parameters.AddWithValue("$de", approved == null ? "auto" : approved.Value ? "approved" : "denied");
            cmd2.Parameters.AddWithValue("$d", DateTimeOffset.Now.ToString("o"));
            cmd2.ExecuteNonQuery();
        }
        catch { /* audit must never crash the tool path */ }
    }

    public List<string> AuditLast(int n = 20)
    {
        var list = new List<string>();
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT created_at,tool_id,level,approved,result FROM tool_audit ORDER BY id DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$n", n);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string when = DateTimeOffset.TryParse(r.GetString(0), out var dto)
                    ? dto.ToLocalTime().ToString("dd MMM h:mm tt") : r.GetString(0);
                string ap = r.IsDBNull(3) ? "auto" : r.GetInt32(3) == 1 ? "approved" : "DENIED";
                list.Add($"{when}  {r.GetString(1)}  L{r.GetInt32(2)} {ap}  {r.GetString(4)}");
            }
        }
        catch { }
        if (list.Count == 0) list.Add("(no tool calls yet)");
        return list;
    }

    public int AuditCount()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM tool_audit";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public long AddReminder(string title, DateTimeOffset due)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO reminders(title,due_at,created_at) VALUES($t,$d,$c); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$t", title);
        cmd.Parameters.AddWithValue("$d", due.ToString("o"));
        cmd.Parameters.AddWithValue("$c", DateTimeOffset.Now.ToString("o"));
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public List<(long id, string title, DateTimeOffset due)> UpcomingReminders(int n = 5)
    {
        var list = new List<(long, string, DateTimeOffset)>();
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id,title,due_at FROM reminders WHERE done=0 ORDER BY due_at LIMIT $n";
            cmd.Parameters.AddWithValue("$n", n);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (DateTimeOffset.TryParse(r.GetString(2), out var due))
                    list.Add((r.GetInt64(0), r.GetString(1), due));
        }
        catch { }
        return list;
    }

    public List<(long id, string title)> DueReminders()
    {
        var list = new List<(long, string)>();
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id,title FROM reminders WHERE done=0 AND notified=0 AND due_at<=$now ORDER BY due_at";
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.Now.ToString("o"));
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetInt64(0), r.GetString(1)));
        }
        catch { }
        return list;
    }

    public void MarkNotified(long id)
    {
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE reminders SET notified=1, done=1 WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    public long AddNote(string text)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO notes(text,created_at) VALUES($t,$c); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$t", SecretRedactor.Redact(text)); // H7
        cmd.Parameters.AddWithValue("$c", DateTimeOffset.Now.ToString("o"));
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public List<string> Notes(int n = 10)
    {
        var list = new List<string>();
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT text FROM notes ORDER BY id DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$n", n);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
        }
        catch { }
        return list;
    }

    // Agenda card lines: real reminders if any, else null (scene shows sample).
    static List<string>? _agendaCache;
    static DateTime _agendaCacheAt = DateTime.MinValue;
    public static List<string>? AgendaLines()
    {
        if ((DateTime.Now - _agendaCacheAt).TotalSeconds < 5) return _agendaCache;
        _agendaCacheAt = DateTime.Now;
        var upcoming = new ToolStore().UpcomingReminders(3);
        _agendaCache = upcoming.Count == 0 ? null
            : upcoming.Select(r =>
                $"{r.due.ToLocalTime():HH:mm}  •  {r.title}").ToList();
        return _agendaCache;
    }
}

// File access only inside user folders (Desktop/Downloads/Documents).
public sealed class PathGuard
{
    public IReadOnlyDictionary<string, string> Roots { get; }
    public PathGuard(Dictionary<string, string>? roots = null)
    {
        Roots = roots ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["desktop"] = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            ["downloads"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            ["documents"] = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
    }

    public bool IsAllowed(string fullPath)
    {
        // M4: ADS/reserved rejected; final reparse-resolved path must
        // still be inside a (reparse-resolved) root — a junction inside
        // Documents pointing at C:\\Windows no longer passes.
        if (PathSafety.HasAdsOrReserved(fullPath)) return false;
        string? p = PathSafety.FinalPath(fullPath);
        if (p == null || PathSafety.HasAdsOrReserved(p)) return false;
        foreach (var root in Roots.Values)
        {
            string? fr = PathSafety.FinalPath(root);
            if (fr == null) continue;
            string r = fr.TrimEnd('\\') + "\\";
            if (p.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // Resolve "Downloads\a.txt", "documents/notes/a.txt", absolute-in-root,
    // or bare filename (unique search in roots) to a full allowed path.
    public string? Resolve(string input, bool mustExist = true)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        input = input.Trim().Trim('"').Replace('/', '\\');
        string? candidate = null;
        if (Path.IsPathFullyQualified(input)) candidate = input;
        else
        {
            var parts = input.Split('\\', 2);
            if (parts.Length == 2 && Roots.TryGetValue(parts[0], out var root))
                candidate = Path.Combine(root, parts[1]);
            else if (input.Contains('\\'))
                candidate = Path.Combine(Roots["documents"], input);
            else
            {
                // bare name: search roots (top 2 levels), unique hit wins
                var hits = Search(input, exact: true, max: 5);
                if (hits.Count == 1) candidate = hits[0];
                else if (hits.Count > 1) return null; // ambiguous
                else candidate = Path.Combine(Roots["documents"], input);
            }
        }
        if (candidate == null || PathSafety.HasAdsOrReserved(candidate)) return null;
        string full;
        try { full = Path.GetFullPath(candidate); } catch { return null; }
        if (!IsAllowed(full)) return null;
        if (mustExist && !File.Exists(full) && !Directory.Exists(full)) return null;
        // Return final resolved path so callers never act through a link.
        return PathSafety.FinalPath(full) ?? full;
    }

    public List<string> Search(string namePart, bool exact = false, int max = 20)
    {
        var hits = new List<string>();
        foreach (var root in Roots.Values)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                var opts = new EnumerationOptions
                {
                    RecurseSubdirectories = true, MaxRecursionDepth = 4,
                    IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
                };
                foreach (var f in Directory.EnumerateFiles(root, "*", opts))
                {
                    if (PathSafety.IsReparse(f) || !IsAllowed(f)) continue; // M4
                    string name = Path.GetFileName(f);
                    bool match = exact
                        ? name.Equals(namePart, StringComparison.OrdinalIgnoreCase)
                        : name.Contains(namePart, StringComparison.OrdinalIgnoreCase);
                    if (match) { hits.Add(f); if (hits.Count >= max) return hits; }
                }
            }
            catch { }
        }
        return hits;
    }
}

// ---- Native Windows helpers (no shell, direct Win32/COM only) ----
public static class WinNative
{
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatusEx
    {
        public uint Length; public uint MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile,
                     TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx s);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll")] static extern bool LockWorkStation();
    [DllImport("powrprof.dll")] static extern bool SetSuspendState(bool hibernate, bool force, bool wake);
    [DllImport("user32.dll")] static extern bool ExitWindowsEx(uint flags, uint reason);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(IntPtr proc, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool LookupPrivilegeValue(string? system, string name, out long luid);
    [StructLayout(LayoutKind.Sequential)]
    struct TokenPrivileges { public uint Count; public long Luid; public uint Attributes; }
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges tp,
        uint len, IntPtr prev, IntPtr retLen);

    public static double CpuPercent()
    {
        try
        {
            GetSystemTimes(out long i1, out long k1, out long u1);
            Thread.Sleep(300);
            GetSystemTimes(out long i2, out long k2, out long u2);
            long idle = i2 - i1, total = (k2 - k1) + (u2 - u1);
            return total <= 0 ? 0 : Math.Clamp(100.0 * (total - idle) / total, 0, 100);
        }
        catch { return -1; }
    }

    public static (double usedGb, double totalGb, uint loadPct) Ram()
    {
        var s = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref s)) return (0, 0, 0);
        return ((s.TotalPhys - s.AvailPhys) / 1073741824.0, s.TotalPhys / 1073741824.0, s.MemoryLoad);
    }

    const byte VK_VOLUME_MUTE = 0xAD, VK_VOLUME_DOWN = 0xAE, VK_VOLUME_UP = 0xAF;
    static void Tap(byte vk) { keybd_event(vk, 0, 0, 0); keybd_event(vk, 0, 2, 0); }
    public static void VolumeStep(int steps) // each tap = ~2%
    {
        byte vk = steps >= 0 ? VK_VOLUME_UP : VK_VOLUME_DOWN;
        for (int i = 0; i < Math.Min(Math.Abs(steps), 50); i++) { Tap(vk); Thread.Sleep(15); }
    }
    public static void VolumeMuteToggle() => Tap(VK_VOLUME_MUTE);
    public static bool Lock() => LockWorkStation();
    public static bool Sleep() => SetSuspendState(false, false, false);

    public static bool ShutdownOrRestart(bool restart)
    {
        try
        {
            if (OpenProcessToken(Process.GetCurrentProcess().Handle, 0x28, out var token) &&
                LookupPrivilegeValue(null, "SeShutdownPrivilege", out long luid))
            {
                var tp = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 0x2 };
                AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            return ExitWindowsEx(restart ? 0x2u : 0x1u, 0); // EWX_REBOOT / EWX_SHUTDOWN
        }
        catch { return false; }
    }

    // Core Audio endpoint volume via NAudio (already referenced for mic).
    // Enumerator/device must stay alive during use (RCW separation).
    public static string LastVolumeError { get; private set; } = "";

    static bool WithEndpoint(Func<AudioEndpointVolume, bool> action)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            using var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            LastVolumeError = "";
            return action(dev.AudioEndpointVolume);
        }
        catch (Exception ex) { LastVolumeError = ex.GetType().Name + ": " + ex.Message; return false; }
    }

    public static bool TryGetVolume(out int percent, out bool muted)
    {
        int pct = -1; bool m = false;
        bool ok = WithEndpoint(ep =>
        {
            pct = (int)Math.Round(Math.Clamp(ep.MasterVolumeLevelScalar, 0f, 1f) * 100);
            m = ep.Mute;
            return true;
        });
        percent = pct; muted = m;
        return ok;
    }

    public static bool TrySetVolume(int percent) => WithEndpoint(ep =>
    {
        ep.Mute = false;
        ep.MasterVolumeLevelScalar = Math.Clamp(percent, 0, 100) / 100f;
        return true;
    });

    public static bool TrySetMute(bool mute) => WithEndpoint(ep => { ep.Mute = mute; return true; });

    // Monitor brightness via dxva2 physical monitors. Many laptop panels
    // report unsupported here; caller reports honestly.
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr h, out uint count);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PhysicalMonitor
    {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
    }
    [DllImport("dxva2.dll")]
    static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr h, uint count, [Out] PhysicalMonitor[] monitors);
    [DllImport("dxva2.dll")]
    static extern bool GetMonitorBrightness(IntPtr h, out uint min, out uint cur, out uint max);
    [DllImport("dxva2.dll")] static extern bool SetMonitorBrightness(IntPtr h, uint brightness);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitors(uint count, PhysicalMonitor[] monitors);

    public static bool TryBrightness(out int percent, int? setPercent = null)
    {
        percent = -1;
        try
        {
            IntPtr hmon = MonitorFromWindow(GetForegroundWindow(), 2);
            if (hmon == IntPtr.Zero || !GetNumberOfPhysicalMonitorsFromHMONITOR(hmon, out uint count) || count == 0)
                return false;
            var mons = new PhysicalMonitor[count];
            if (!GetPhysicalMonitorsFromHMONITOR(hmon, count, mons)) return false;
            try
            {
                if (!GetMonitorBrightness(mons[0].Handle, out uint min, out uint cur, out uint max) || max <= min)
                    return false;
                if (setPercent.HasValue)
                {
                    uint target = min + (uint)Math.Round((max - min) * Math.Clamp(setPercent.Value, 0, 100) / 100.0);
                    if (!SetMonitorBrightness(mons[0].Handle, target)) return false;
                    cur = target;
                }
                percent = (int)Math.Round(100.0 * (cur - min) / (max - min));
                return true;
            }
            finally { DestroyPhysicalMonitors(count, mons); }
        }
        catch { return false; }
    }

    // Recycle-bin delete only (FOF_ALLOWUNDO), never permanent.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShFileOp
    {
        public IntPtr Hwnd; public uint Func; public string From; public string? To;
        public ushort Flags; public bool AnyAborted; public IntPtr NameMappings; public string? ProgressTitle;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperation(ref ShFileOp op);

    public static bool Recycle(string fullPath)
    {
        var op = new ShFileOp
        {
            Func = 3, // FO_DELETE
            From = fullPath + "\0\0",
            Flags = 0x40 | 0x10 | 0x400 | 0x4, // ALLOWUNDO|NOCONFIRMATION|NOERRORUI|SILENT
        };
        return SHFileOperation(ref op) == 0 && !File.Exists(fullPath) && !Directory.Exists(fullPath);
    }

    // Screenshot to BMP via GDI BitBlt (primary screen).
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h,
        IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfoHeader
    {
        public uint Size; public int Width, Height; public ushort Planes, BitCount;
        public uint Compression, SizeImage; public int XPels, YPels; public uint ClrUsed, ClrImportant;
    }
    [DllImport("gdi32.dll")]
    static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines,
        byte[]? bits, ref BitmapInfoHeader info, uint usage);

    public static string ScreenshotBmp(string folder)
    {
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        if (w <= 0 || h <= 0) throw new InvalidOperationException("screen size unknown");
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen);
        IntPtr bmp = CreateCompatibleBitmap(screen, w, h);
        IntPtr old = SelectObject(mem, bmp);
        try
        {
            if (!BitBlt(mem, 0, 0, w, h, screen, 0, 0, 0x00CC0020))
                throw new InvalidOperationException("capture failed");
            var info = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(), Width = w, Height = -h,
                Planes = 1, BitCount = 32, Compression = 0
            };
            var pixels = new byte[w * h * 4];
            if (GetDIBits(mem, bmp, 0, (uint)h, pixels, ref info, 0) == 0)
                throw new InvalidOperationException("capture read failed");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, $"capture-{DateTime.Now:yyyyMMdd-HHmmss}.bmp");
            using var fs = File.Create(path);
            using var bw = new BinaryWriter(fs);
            int dataSize = pixels.Length;
            bw.Write((ushort)0x4D42); bw.Write(54 + dataSize); bw.Write(0); bw.Write(54);
            bw.Write(info.Size); bw.Write(w); bw.Write(-h); bw.Write((ushort)1); bw.Write((ushort)32);
            bw.Write(0); bw.Write(dataSize); bw.Write(2835); bw.Write(2835); bw.Write(0); bw.Write(0);
            bw.Write(pixels);
            return path;
        }
        finally
        {
            SelectObject(mem, old); DeleteObject(bmp); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
        }
    }
}

// Approval with timeout: no answer in time = deny.
public static class ApprovalGate
{
    public static async Task<bool> AskAsync(
        Func<ApprovalRequest, Task<bool>>? approver, ApprovalRequest req, TimeSpan timeout)
    {
        if (approver == null) return false;
        try
        {
            var ask = approver(req);
            var done = await Task.WhenAny(ask, Task.Delay(timeout));
            return done == ask && await ask;
        }
        catch { return false; }
    }
}

public sealed class ToolExecutor
{
    readonly ToolSettings _settings;
    readonly ToolStore _store;
    readonly PathGuard _guard;
    readonly Func<ApprovalRequest, Task<bool>>? _approver;
    public TimeSpan ApprovalTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public ToolExecutor(ToolSettings? settings = null, ToolStore? store = null,
        PathGuard? guard = null, Func<ApprovalRequest, Task<bool>>? approver = null)
    {
        _settings = settings ?? ToolSettings.Load();
        _store = store ?? new ToolStore();
        _guard = guard ?? new PathGuard();
        _approver = approver;
    }

    public ToolStore Store => _store;
    public ToolSettings Settings => _settings;

    static string ArgsSummary(Dictionary<string, string>? args) =>
        args == null ? "" : string.Join(", ", args
            .Where(kv => kv.Key != "dryRun")
            .Select(kv => kv.Key + "=" +
                (kv.Key.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                 kv.Key.Contains("token", StringComparison.OrdinalIgnoreCase) ||
                 kv.Key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
                 kv.Key.Contains("api_key", StringComparison.OrdinalIgnoreCase) ||
                 kv.Key.Contains("apikey", StringComparison.OrdinalIgnoreCase)
                    ? "***" : SecretRedactor.Redact(kv.Value ?? ""))));

    public async Task<ToolResult> ExecuteAsync(string toolId, Dictionary<string, string> args, string source = "local")
    {
        toolId = (toolId ?? "").Trim().ToLowerInvariant();
        args ??= new Dictionary<string, string>();
        string summary = ArgsSummary(args);
        if (!_settings.ToolsEnabled)
        {
            _store.Audit(toolId, summary, -1, false, "refused: tools off in Settings");
            return new ToolResult(false, "Windows tools are off in Settings, Sir.", -1, false);
        }
        if (!ToolRegistry.All.TryGetValue(toolId, out var def))
        {
            _store.Audit(toolId, summary, 3, false, "refused: unknown tool");
            return new ToolResult(false,
                $"I cannot do that, Sir. '{toolId}' is not a registered tool. No shell commands, ever.", 3, false);
        }
        if (def.Level >= 3)
        {
            _store.Audit(toolId, summary, 3, false, "blocked: level 3");
            return new ToolResult(false,
                "Blocked, Sir. That is a level-3 action (admin/destructive/shell). I never run those.", 3, false);
        }
        bool? approved = null;
        if (def.Level == 2)
        {
            var req = new ApprovalRequest(toolId, 2, def.Description + " — " + summary, summary);
            approved = await ApprovalGate.AskAsync(_approver, req, ApprovalTimeout);
            if (!approved.Value)
            {
                _store.Audit(toolId, summary, 2, false, "denied/timeout");
                return new ToolResult(false, "Cancelled, Sir. Approval was denied or timed out.", 2, false);
            }
        }
        try
        {
            var ctx = new ToolContext
            {
                Store = _store, Guard = _guard,
                DryRun = args.TryGetValue("dryRun", out var d) && d == "1"
            };
            string text = await def.Handler(args, ctx);
            // H7: clipboard content never enters audit — length only.
            _store.Audit(toolId, summary, def.Level, approved,
                toolId == "clipboard_read" ? $"ok: clipboard chars={text.Length}" : "ok: " + text);
            return new ToolResult(true, text, def.Level, approved);
        }
        catch (Exception ex)
        {
            _store.Audit(toolId, summary, def.Level, approved, "error: " + ex.Message);
            return new ToolResult(false, "Sir, oi kaj ta ekhon holo na. Onno vabe bolo, ami abar try kori.", def.Level, approved);
        }
    }
}

public static class ToolRegistry
{
    static string Arg(Dictionary<string, string> a, string key, string fallback = "") =>
        a.TryGetValue(key, out var v) ? v.Trim() : fallback;

    static string FmtBytes(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / 1073741824.0:F1} GB" :
        bytes >= 1L << 20 ? $"{bytes / 1048576.0:F1} MB" : $"{bytes / 1024.0:F0} KB";

    public static string SystemStatusText()
    {
        double cpu = WinNative.CpuPercent();
        var (used, total, load) = WinNative.Ram();
        var c = DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady &&
            d.Name.StartsWith("C", StringComparison.OrdinalIgnoreCase));
        string disk = c == null ? "disk unknown"
            : $"Disk C: {c.AvailableFreeSpace / 1073741824.0:F1} GB free of {c.TotalSize / 1073741824.0:F0} GB";
        return $"CPU {(cpu < 0 ? "unknown" : cpu.ToString("F0") + "%")}, " +
               $"RAM {used:F1}/{total:F1} GB ({load}%), {disk}, " +
               $"battery {HologramScene.BatteryText()}, uptime {HologramScene.UptimeText()}, Sir.";
    }

    // Allowlist only. Returns exe path or null. Never user-supplied paths/args.
    public static string? ResolveApp(string name)
    {
        string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string? First(params string[] paths) => paths.FirstOrDefault(File.Exists);
        return name.Trim().ToLowerInvariant() switch
        {
            "notepad" => First(Path.Combine(sys32, "notepad.exe")),
            "calculator" or "calc" => First(Path.Combine(sys32, "calc.exe")),
            "explorer" or "file explorer" => First(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")),
            "browser" or "edge" => First(
                Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe")),
            "chrome" => First(Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe")),
            "vscode" or "vs code" or "code" => First(
                Path.Combine(local, "Programs", "Microsoft VS Code", "Code.exe"),
                Path.Combine(pf, "Microsoft VS Code", "Code.exe")),
            "paint" => First(Path.Combine(sys32, "mspaint.exe")),
            _ => null
        };
    }

    // v5.4: https only, no userinfo, and never a private / localhost /
    // link-local / cloud-metadata target (SsrfGuard.BrowserUrlOk).
    public static bool IsValidHttpsUrl(string url, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var u))
            return false;
        if (!SsrfGuard.BrowserUrlOk(u)) return false;
        uri = u;
        return true;
    }

    static void Launch(string exe, string? arg = null)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = true };
        if (arg != null) psi.ArgumentList.Add(arg);
        Process.Start(psi);
    }

    static string RequirePath(Dictionary<string, string> a, ToolContext ctx, string key = "path")
    {
        string input = Arg(a, key);
        return ctx.Guard.Resolve(input)
            ?? throw new InvalidOperationException(
                $"'{input}' is not found inside Desktop/Downloads/Documents (system folders are blocked)");
    }

    static readonly Dictionary<string, ToolDef> Defs = new(StringComparer.OrdinalIgnoreCase)
    {
        // ---------- Level 0: read ----------
        ["system_status"] = new("system_status", 0, "System status CPU/RAM/disk/battery/uptime",
            (a, ctx) => Task.FromResult(SystemStatusText())),
        ["disk_space"] = new("disk_space", 0, "Disk space", (a, ctx) =>
        {
            var parts = DriveInfo.GetDrives().Where(d => d.IsReady).Select(d =>
                $"{d.Name} {d.AvailableFreeSpace / 1073741824.0:F1} GB free of {d.TotalSize / 1073741824.0:F0} GB");
            return Task.FromResult(string.Join("; ", parts) + ", Sir.");
        }),
        ["top_processes"] = new("top_processes", 0, "Top processes by memory", (a, ctx) =>
        {
            var top = Process.GetProcesses()
                .Where(p => p.Id > 4)
                .Select(p => { try { return (Name: p.ProcessName, WorkingSet64: p.WorkingSet64); } catch { return (Name: "", WorkingSet64: 0L); } })
                .Where(x => x.Item1.Length > 0)
                .GroupBy(x => x.Item1).Select(g => (g.Key, Sum: g.Sum(x => x.WorkingSet64)))
                .OrderByDescending(x => x.Sum).Take(8)
                .Select(x => $"{x.Key} {FmtBytes(x.Sum)}");
            return Task.FromResult("Top memory: " + string.Join(", ", top) + ", Sir.");
        }),
        ["network_status"] = new("network_status", 0, "Network status and local IP", (a, ctx) =>
        {
            var lines = new List<string>();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = ni.GetIPProperties();
                var ips = props.UnicastAddresses
                    .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(u => u.Address.ToString()).ToList();
                if (ips.Count == 0) continue;
                if (ni.Name.Contains("WFP") || ni.Name.Contains("Npcap") ||
                    ni.Name.Contains("QoS") || ni.Name.Contains("Filter")) continue;
                var gw = props.GatewayAddresses
                    .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork)
                    ?.Address.ToString();
                lines.Add($"{ni.Name}: {string.Join(",", ips)}" + (gw != null ? $" via {gw}" : ""));
            }
            return Task.FromResult(lines.Count == 0
                ? "No active network found, Sir."
                : "Network: " + string.Join("; ", lines) + ", Sir.");
        }),
        ["list_folder"] = new("list_folder", 0, "List filenames in Desktop/Downloads/Documents", (a, ctx) =>
        {
            string folder = Arg(a, "folder", "downloads").ToLowerInvariant();
            if (!ctx.Guard.Roots.TryGetValue(folder, out var root))
                throw new InvalidOperationException("folder must be desktop, downloads or documents");
            if (!Directory.Exists(root)) return Task.FromResult($"{folder} folder not found, Sir.");
            var names = Directory.EnumerateFileSystemEntries(root)
                .Select(p => Path.GetFileName(p) + (Directory.Exists(p) ? "/" : ""))
                .OrderBy(n => n).Take(30).ToList();
            return Task.FromResult(names.Count == 0
                ? $"{folder} is empty, Sir."
                : $"{folder} ({names.Count} shown): " + string.Join(", ", names) + ", Sir.");
        }),
        ["search_files"] = new("search_files", 0, "Search files by name in user folders", (a, ctx) =>
        {
            string q = Arg(a, "query");
            if (q.Length < 2) throw new InvalidOperationException("search text too short");
            var hits = ctx.Guard.Search(q, max: 20);
            if (hits.Count == 0) return Task.FromResult($"No file matching '{q}' in Desktop/Downloads/Documents, Sir.");
            var shown = hits.Select(h =>
            {
                foreach (var (name, root) in ctx.Guard.Roots)
                    if (h.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        return name + h[root.Length..];
                return Path.GetFileName(h);
            });
            return Task.FromResult($"Found {hits.Count}: " + string.Join("; ", shown) + ", Sir.");
        }),
        ["list_reminders"] = new("list_reminders", 0, "List reminders/agenda", (a, ctx) =>
        {
            var list = ctx.Store.UpcomingReminders(10);
            return Task.FromResult(list.Count == 0
                ? "No reminders, Sir. Say: remind me to call mom in 30 minutes."
                : "Reminders: " + string.Join("; ", list.Select(r =>
                    $"{r.due.ToLocalTime():ddd h:mm tt} {r.title}")) + ", Sir.");
        }),
        ["list_notes"] = new("list_notes", 0, "List Jarvis notes", (a, ctx) =>
        {
            var notes = ctx.Store.Notes(10);
            return Task.FromResult(notes.Count == 0 ? "No notes yet, Sir."
                : "Notes: " + string.Join("; ", notes) + ", Sir.");
        }),
        ["volume_read"] = new("volume_read", 0, "Read volume", (a, ctx) =>
            Task.FromResult(WinNative.TryGetVolume(out int pct, out bool muted)
                ? $"Volume {pct}%{(muted ? " (muted)" : "")}, Sir."
                : "Volume could not be read, Sir.")),

        // ---------- Level 1: safe actions ----------
        ["open_app"] = new("open_app", 1, "Open allowlisted app", (a, ctx) =>
        {
            string name = Arg(a, "app");
            string? exe = ResolveApp(name);
            if (exe == null)
                throw new InvalidOperationException(
                    $"'{name}' is not in my allowlist (notepad, calculator, explorer, browser, chrome, vscode, paint)");
            if (!ctx.DryRun) Launch(exe);
            return Task.FromResult($"Opening {name}, Sir.");
        }),
        ["open_folder"] = new("open_folder", 1, "Open Desktop/Downloads/Documents folder", (a, ctx) =>
        {
            string folder = Arg(a, "folder").ToLowerInvariant();
            if (!ctx.Guard.Roots.TryGetValue(folder, out var root))
                throw new InvalidOperationException("folder must be desktop, downloads or documents");
            if (!ctx.DryRun) Launch(ResolveApp("explorer")!, root);
            return Task.FromResult($"Opening {folder} folder, Sir.");
        }),
        ["open_url"] = new("open_url", 1, "Open https URL", async (a, ctx) =>
        {
            string url = Arg(a, "url");
            if (!IsValidHttpsUrl(url, out var uri))
                throw new InvalidOperationException(
                    "only public https:// URLs are allowed (private/localhost/metadata blocked)");
            if (!ctx.DryRun)
            {
                // Resolve first: a public name pointing at a private
                // address (rebinding) is refused before the browser
                // ever sees it. (The browser resolves again itself, so
                // this is best-effort, not a pin.)
                if (await SsrfGuard.ResolvePublicAsync(uri!.Host, default) == null)
                    throw new InvalidOperationException(
                        "that site resolves to a private address, Sir. Blocked.");
                Process.Start(new ProcessStartInfo(uri.ToString())
                    { UseShellExecute = true });
            }
            return $"Opening {uri!.Host}, Sir.";
        }),
        ["volume"] = new("volume", 1, "Volume up/down/mute/set", (a, ctx) =>
        {
            string action = Arg(a, "action", "up").ToLowerInvariant();
            if (!ctx.DryRun)
            {
                switch (action)
                {
                    case "up": WinNative.VolumeStep(5); break;
                    case "down": WinNative.VolumeStep(-5); break;
                    case "mute": WinNative.TrySetMute(true); break;
                    case "unmute": WinNative.TrySetMute(false); break;
                    case "set":
                        if (!int.TryParse(Arg(a, "percent"), out int pct))
                            throw new InvalidOperationException("volume percent missing");
                        if (!WinNative.TrySetVolume(pct))
                            throw new InvalidOperationException("volume set failed");
                        break;
                    default: throw new InvalidOperationException("volume action must be up/down/mute/unmute/set");
                }
            }
            return Task.FromResult(WinNative.TryGetVolume(out int now, out bool muted)
                ? $"Volume {now}%{(muted ? " (muted)" : "")}, Sir."
                : "Volume changed, Sir.");
        }),
        ["brightness"] = new("brightness", 1, "Brightness up/down/set", (a, ctx) =>
        {
            if (!WinNative.TryBrightness(out int cur))
                return Task.FromResult(
                    "Brightness is not supported on this panel through Windows monitor control, Sir. Use the laptop brightness keys.");
            string action = Arg(a, "action", "up").ToLowerInvariant();
            int target = action switch
            {
                "up" => Math.Min(100, cur + 10),
                "down" => Math.Max(0, cur - 10),
                "set" => int.TryParse(Arg(a, "percent"), out int p) ? Math.Clamp(p, 0, 100)
                    : throw new InvalidOperationException("brightness percent missing"),
                _ => throw new InvalidOperationException("brightness action must be up/down/set")
            };
            if (!ctx.DryRun && !WinNative.TryBrightness(out int after, target))
                throw new InvalidOperationException("brightness set failed");
            return Task.FromResult($"Brightness {target}%, Sir.");
        }),
        ["add_reminder"] = new("add_reminder", 1, "Add reminder to agenda", (a, ctx) =>
        {
            string title = Arg(a, "title");
            if (title.Length == 0) throw new InvalidOperationException("reminder text missing");
            if (!DateTimeOffset.TryParse(Arg(a, "due"), out var due))
            {
                if (!double.TryParse(Arg(a, "minutes"), out double mins) || mins <= 0)
                    throw new InvalidOperationException("reminder time missing");
                due = DateTimeOffset.Now.AddMinutes(mins);
            }
            ctx.Store.AddReminder(title, due);
            return Task.FromResult($"Reminder set, Sir: {title} at {due.ToLocalTime():ddd h:mm tt}.");
        }),
        ["set_timer"] = new("set_timer", 1, "Set timer", (a, ctx) =>
        {
            if (!double.TryParse(Arg(a, "minutes"), out double mins) || mins <= 0 || mins > 24 * 60)
                throw new InvalidOperationException("timer minutes missing/invalid");
            var due = DateTimeOffset.Now.AddMinutes(mins);
            ctx.Store.AddReminder($"Timer done ({mins:0.##} min)", due);
            return Task.FromResult($"Timer set for {mins:0.##} minutes, Sir. I will tell you at {due.ToLocalTime():h:mm tt}.");
        }),
        ["add_note"] = new("add_note", 1, "Add note", (a, ctx) =>
        {
            string text = Arg(a, "text");
            if (text.Length == 0) throw new InvalidOperationException("note text missing");
            ctx.Store.AddNote(text);
            return Task.FromResult("Note saved, Sir.");
        }),

        // ---------- Level 2: confirm ----------
        ["lock_pc"] = new("lock_pc", 2, "Lock this PC", (a, ctx) =>
            Task.FromResult(!ctx.DryRun && !WinNative.Lock()
                ? throw new InvalidOperationException("lock failed") : "Locking PC, Sir.")),
        ["sleep_pc"] = new("sleep_pc", 2, "Sleep this PC", (a, ctx) =>
            Task.FromResult(!ctx.DryRun && !WinNative.Sleep()
                ? throw new InvalidOperationException("sleep failed") : "Sleeping, Sir.")),
        ["shutdown_pc"] = new("shutdown_pc", 2, "Shut down this PC", (a, ctx) =>
            Task.FromResult(!ctx.DryRun && !WinNative.ShutdownOrRestart(false)
                ? throw new InvalidOperationException("shutdown failed") : "Shutting down, Sir.")),
        ["restart_pc"] = new("restart_pc", 2, "Restart this PC", (a, ctx) =>
            Task.FromResult(!ctx.DryRun && !WinNative.ShutdownOrRestart(true)
                ? throw new InvalidOperationException("restart failed") : "Restarting, Sir.")),
        ["clipboard_read"] = new("clipboard_read", 2, "Read clipboard text", async (a, ctx) =>
        {
            if (ctx.DryRun) return "Clipboard read (dry run), Sir.";
            var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (!content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
                return "Clipboard has no text, Sir.";
            string text = await content.GetTextAsync().AsTask();
            text = text.Trim();
            if (text.Length > 300) text = text[..300] + "…";
            return text.Length == 0 ? "Clipboard text is empty, Sir." : $"Clipboard: {text}";
        }),
        ["screenshot"] = new("screenshot", 2, "Take screenshot to JarvisNew captures", (a, ctx) =>
        {
            if (ctx.DryRun) return Task.FromResult("Screenshot (dry run), Sir.");
            string folder = Path.Combine(JarvisCore.DataDir, "captures");
            string path = WinNative.ScreenshotBmp(folder);
            return Task.FromResult($"Screenshot saved, Sir: {path}");
        }),
        ["create_file"] = new("create_file", 2, "Create text file in Documents/JarvisNotes", (a, ctx) =>
        {
            string name = Path.GetFileName(Arg(a, "name"));
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidOperationException("file name invalid");
            if (!name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) name += ".txt";
            string dir = Path.Combine(ctx.Guard.Roots["documents"], "JarvisNotes");
            string path = Path.Combine(dir, name);
            if (!ctx.Guard.IsAllowed(path))
                throw new InvalidOperationException("path blocked by guard");
            if (File.Exists(path))
                throw new InvalidOperationException($"'{name}' already exists in JarvisNotes — I never overwrite");
            if (!ctx.DryRun)
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(path, Arg(a, "text"));
            }
            return Task.FromResult($"File created, Sir: Documents\\JarvisNotes\\{name}");
        }),
        ["rename_file"] = new("rename_file", 2, "Rename file inside user folders", (a, ctx) =>
        {
            string src = RequirePath(a, ctx);
            string newName = Path.GetFileName(Arg(a, "newName"));
            if (newName.Length == 0) throw new InvalidOperationException("new name missing");
            string dst = Path.Combine(Path.GetDirectoryName(src)!, newName);
            if (!ctx.Guard.IsAllowed(dst)) throw new InvalidOperationException("destination blocked by guard");
            if (File.Exists(dst) || Directory.Exists(dst))
                throw new InvalidOperationException($"'{newName}' already exists — I never overwrite");
            if (!ctx.DryRun) File.Move(src, dst);
            return Task.FromResult($"Renamed to {newName}, Sir.");
        }),
        ["copy_file"] = new("copy_file", 2, "Copy file inside user folders", (a, ctx) =>
            Task.FromResult(CopyMove(a, ctx, move: false))),
        ["move_file"] = new("move_file", 2, "Move file inside user folders", (a, ctx) =>
            Task.FromResult(CopyMove(a, ctx, move: true))),
        ["delete_file"] = new("delete_file", 2, "Delete file to Recycle Bin only", (a, ctx) =>
        {
            string src = RequirePath(a, ctx);
            if (!ctx.DryRun && !WinNative.Recycle(src))
                throw new InvalidOperationException("recycle bin delete failed");
            return Task.FromResult($"Moved to Recycle Bin, Sir: {Path.GetFileName(src)} (not permanent)");
        }),

        // ---------- Level 3: blocked ----------
        // ---------- Milestone 7 cyber (defensive read-only, level 0) ----------
        ["security_status"] = new("security_status", 0,
            "Security health: Defender/firewall/UAC/updates (read-only)",
            (a, ctx) => Task.FromResult(CyberTools.SecurityStatus().Text)),
        ["listening_ports"] = new("listening_ports", 0,
            "Listening TCP ports with owning process (read-only)",
            (a, ctx) => Task.FromResult(CyberTools.ListeningPortsText())),
        ["startup_programs"] = new("startup_programs", 0,
            "Startup programs list (read-only)",
            (a, ctx) =>
            {
                var list = CyberTools.StartupPrograms();
                return Task.FromResult(list.Count == 0
                    ? "No startup programs found, Sir."
                    : $"Startup programs ({list.Count}), Sir: {string.Join("; ", list.Take(30))}.");
            }),
        ["installed_apps"] = new("installed_apps", 0,
            "Installed apps list, optional filter (read-only)",
            (a, ctx) =>
            {
                var list = CyberTools.InstalledApps(Arg(a, "filter"));
                return Task.FromResult(list.Count == 0
                    ? "No installed apps match, Sir."
                    : $"Installed apps ({list.Count}), Sir: {string.Join("; ", list.Take(40))}.");
            }),
        ["wifi_info"] = new("wifi_info", 0,
            "WiFi SSID/signal/security, never passwords (read-only)",
            async (a, ctx) => await CyberTools.WifiInfoAsync()),
        ["hash_file"] = new("hash_file", 0,
            "SHA256 hash of a file in Desktop/Downloads/Documents",
            (a, ctx) => Task.FromResult(CyberTools.HashFileText(RequirePath(a, ctx)))),
        ["check_file"] = new("check_file", 0,
            "Local file heuristics + SHA256 (not an antivirus verdict)",
            (a, ctx) => Task.FromResult(CyberTools.FileHeuristicsText(RequirePath(a, ctx)))),
        ["event_logs"] = new("event_logs", 0,
            "Recent failed logins + System errors summary (read-only)",
            (a, ctx) => Task.FromResult(CyberTools.EventLogSummary())),
        ["shell"] = new("shell", 3, "Shell command (blocked)",
            (a, ctx) => throw new InvalidOperationException("blocked")),
        ["powershell"] = new("powershell", 3, "PowerShell (blocked)",
            (a, ctx) => throw new InvalidOperationException("blocked")),
        ["cmd"] = new("cmd", 3, "cmd (blocked)",
            (a, ctx) => throw new InvalidOperationException("blocked")),
        ["run_command"] = new("run_command", 3, "Arbitrary command (blocked)",
            (a, ctx) => throw new InvalidOperationException("blocked")),
        ["install_software"] = new("install_software", 3, "Install software (blocked)",
            (a, ctx) => throw new InvalidOperationException("blocked")),
        ["admin_action"] = new("admin_action", 3, "Admin action (blocked)",
            (a, ctx) => throw new InvalidOperationException("blocked")),
    };

    static string CopyMove(Dictionary<string, string> a, ToolContext ctx, bool move)
    {
        string src = RequirePath(a, ctx);
        string destInput = Arg(a, "destination");
        string? dst = null;
        // destination may be a folder name (downloads) or a path
        if (ctx.Guard.Roots.TryGetValue(destInput.ToLowerInvariant(), out var root))
            dst = Path.Combine(root, Path.GetFileName(src));
        else
        {
            dst = ctx.Guard.Resolve(destInput, mustExist: false);
            if (dst != null && Directory.Exists(dst))
                dst = Path.Combine(dst, Path.GetFileName(src));
        }
        if (dst == null || !ctx.Guard.IsAllowed(dst))
            throw new InvalidOperationException("destination must be inside Desktop/Downloads/Documents");
        if (File.Exists(dst) || Directory.Exists(dst))
            throw new InvalidOperationException($"'{Path.GetFileName(dst)}' already exists there — I never overwrite");
        if (!ctx.DryRun)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            if (move) File.Move(src, dst); else File.Copy(src, dst);
        }
        return $"{(move ? "Moved" : "Copied")} {Path.GetFileName(src)}, Sir.";
    }

    public static IReadOnlyDictionary<string, ToolDef> All => Defs;

    public static string HelpText() =>
        "Windows tools, Sir: system status, disk space, top processes, network status, " +
        "open notepad/calculator/explorer/browser/vscode, open downloads folder, open https://…, " +
        "volume up/down/mute/50, brightness up/down, list downloads, search file <name>, " +
        "remind me to <task> in 30 minutes, list reminders, add note <text>, timer 10 minutes, " +
        "lock pc, screenshot, read clipboard, create file <name>. " +
        "Sensitive actions ask your approval first. Shell/admin is always blocked.";
}

// Local intent parsing: common commands first, no LLM needed.
// Returns null when the question is normal chat for Gemini/Ollama.
public static class ToolIntent
{
    static Dictionary<string, string> Args(params (string, string)[] kv) =>
        kv.ToDictionary(x => x.Item1, x => x.Item2);

    static double ParseDurationMinutes(string text)
    {
        var m = Regex.Match(text, @"(\d+(?:\.\d+)?)\s*(seconds?|secs?|minutes?|mins?|hours?|hrs?)");
        if (!m.Success) return -1;
        double n = double.Parse(m.Groups[1].Value);
        string unit = m.Groups[2].Value;
        return unit.StartsWith("sec") ? n / 60.0 : unit.StartsWith("h") ? n * 60 : n;
    }

    public static (string tool, Dictionary<string, string> args)? Parse(string question)
    {
        string raw = Fuzzy.Fix(question.Trim());
        string t = raw.ToLowerInvariant().TrimEnd('.', '!', '?').Trim();
        t = Regex.Replace(t, @"^(jarvis[,\s]+|please\s+|can you\s+|could you\s+)", "");

        // Shell attempts are explicitly blocked, never passed to a brain.
        if (Regex.IsMatch(t, @"^(run|execute|open)\s+(powershell|cmd|command prompt|terminal|shell)\b") ||
            t.StartsWith("powershell ") || t.StartsWith("cmd ") || t.Contains("run command"))
            return ("shell", Args(("command", raw)));

        if (t is "tools" or "windows tools" or "tool list" or "list tools")
            return ("__help", Args());
        if (t is "system status" or "system info" or "pc status" or "cpu" or "cpu usage" or
            "ram" or "ram usage" or "memory usage" or "how is my pc" or "check system")
            return ("system_status", Args());
        if (t.Contains("disk space") || t is "disk" or "storage" or "free space")
            return ("disk_space", Args());
        if (t.Contains("top process") || t.Contains("running processes") || t is "processes")
            return ("top_processes", Args());
        if (t.Contains("network status") || t.Contains("ip address") || t is "network" or "my ip")
            return ("network_status", Args());
        if (t is "volume" or "current volume" or "volume level")
            return ("volume_read", Args());
        if (Regex.IsMatch(t, @"^volume\s+(up|down|mute|unmute)$"))
            return ("volume", Args(("action", t.Split(' ')[1])));
        var volSet = Regex.Match(t, @"^(?:set\s+)?volume\s+(?:to\s+)?(\d{1,3})\s*%?$");
        if (volSet.Success)
            return ("volume", Args(("action", "set"), ("percent", volSet.Groups[1].Value)));
        if (t is "mute" or "unmute")
            return ("volume", Args(("action", t)));
        if (Regex.IsMatch(t, @"^brightness\s+(up|down)$"))
            return ("brightness", Args(("action", t.Split(' ')[1])));
        var briSet = Regex.Match(t, @"^(?:set\s+)?brightness\s+(?:to\s+)?(\d{1,3})\s*%?$");
        if (briSet.Success)
            return ("brightness", Args(("action", "set"), ("percent", briSet.Groups[1].Value)));

        if (t is "lock pc" or "lock computer" or "lock my pc" or "lock screen")
            return ("lock_pc", Args());
        if (t is "sleep pc" or "sleep computer" or "put pc to sleep")
            return ("sleep_pc", Args());
        if (t is "shutdown pc" or "shut down pc" or "shutdown computer" or "shut down")
            return ("shutdown_pc", Args());
        if (t is "restart pc" or "restart computer" or "reboot pc")
            return ("restart_pc", Args());
        if (t.Contains("screenshot") || t is "take a screenshot")
            return ("screenshot", Args());
        if (t.Contains("clipboard"))
            return ("clipboard_read", Args());

        var openUrl = Regex.Match(raw, @"https://\S+", RegexOptions.IgnoreCase);
        if (t.StartsWith("open ") && openUrl.Success)
            return ("open_url", Args(("url", openUrl.Value.TrimEnd('.', ','))));
        var openFolder = Regex.Match(t, @"^open\s+(desktop|downloads|documents)(\s+folder)?$");
        if (openFolder.Success)
            return ("open_folder", Args(("folder", openFolder.Groups[1].Value)));
        var openApp = Regex.Match(t,
            @"^open\s+(notepad|calculator|calc|explorer|file explorer|browser|edge|chrome|vscode|vs code|code|paint)$");
        if (openApp.Success)
            return ("open_app", Args(("app", openApp.Groups[1].Value)));

        var listFolder = Regex.Match(t, @"^(?:list|show)\s+(desktop|downloads|documents)(\s+files|\s+folder)?$");
        if (listFolder.Success)
            return ("list_folder", Args(("folder", listFolder.Groups[1].Value)));
        var search = Regex.Match(raw, @"^(?:search|find)\s+(?:file\s+|for\s+file\s+)?(.+)$", RegexOptions.IgnoreCase);
        if (search.Success && (t.StartsWith("search file") || t.StartsWith("search for") ||
            t.StartsWith("find file") || t.StartsWith("find for")))
            return ("search_files", Args(("query", search.Groups[1].Value.Trim())));

        if (t is "list reminders" or "my reminders" or "agenda" or "show agenda" or "today agenda")
            return ("list_reminders", Args());
        if (t is "list notes" or "my notes" or "show notes")
            return ("list_notes", Args());

        var timer = Regex.Match(t, @"^(?:set\s+)?timer\s+(?:for\s+)?(.+)$");
        if (timer.Success)
        {
            double mins = ParseDurationMinutes(timer.Groups[1].Value);
            if (mins > 0) return ("set_timer", Args(("minutes", mins.ToString("0.###"))));
        }
        var remind = Regex.Match(raw, @"^remind me\s+(?:to\s+)?(.+)$", RegexOptions.IgnoreCase);
        if (remind.Success)
        {
            string rest = remind.Groups[1].Value.Trim();
            double mins = ParseDurationMinutes(rest.ToLowerInvariant());
            string title = Regex.Replace(rest,
                @"\s+in\s+\d+(?:\.\d+)?\s*(seconds?|secs?|minutes?|mins?|hours?|hrs?)\s*$", "",
                RegexOptions.IgnoreCase).Trim();
            title = Regex.Replace(title,
                @"^in\s+\d+(?:\.\d+)?\s*(seconds?|secs?|minutes?|mins?|hours?|hrs?)\s+(?:to\s+)?", "",
                RegexOptions.IgnoreCase).Trim();
            if (mins <= 0) mins = 60; // default 1 hour, said in reply time
            if (title.Length > 0)
                return ("add_reminder", Args(("title", title), ("minutes", mins.ToString("0.###"))));
        }
        var note = Regex.Match(raw, @"^(?:add note|note|remember this)[:\s]+(.+)$", RegexOptions.IgnoreCase);
        if (note.Success)
            return ("add_note", Args(("text", note.Groups[1].Value.Trim())));

        var createFile = Regex.Match(raw,
            @"^create\s+(?:text\s+)?file\s+(\S+)(?:\s+with\s+(?:text\s+)?(.+))?$", RegexOptions.IgnoreCase);
        if (createFile.Success)
            return ("create_file", Args(("name", createFile.Groups[1].Value),
                ("text", createFile.Groups[2].Success ? createFile.Groups[2].Value : "")));
        var deleteFile = Regex.Match(raw, @"^delete\s+(?:file\s+)?(.+)$", RegexOptions.IgnoreCase);
        if (deleteFile.Success)
            return ("delete_file", Args(("path", deleteFile.Groups[1].Value.Trim())));
        var rename = Regex.Match(raw, @"^rename\s+(?:file\s+)?(.+?)\s+to\s+(\S+)$", RegexOptions.IgnoreCase);
        if (rename.Success)
            return ("rename_file", Args(("path", rename.Groups[1].Value.Trim()),
                ("newName", rename.Groups[2].Value)));
        var copyMove = Regex.Match(raw, @"^(copy|move)\s+(?:file\s+)?(.+?)\s+to\s+(.+)$", RegexOptions.IgnoreCase);
        if (copyMove.Success)
            return (copyMove.Groups[1].Value.ToLowerInvariant() + "_file",
                Args(("path", copyMove.Groups[2].Value.Trim()),
                     ("destination", copyMove.Groups[3].Value.Trim())));
        return null;
    }
}

// Gemini/Ollama may suggest ONE tool as strict JSON. Validated against the
// registry only; unknown/blocked tools are refused by the executor.
public static class ToolSuggestion
{
    // True when text is/contains tool JSON — must NEVER reach the user.
    // Case variants + single quotes + function-call shapes all count.
    public static bool LooksLikeToolJson(string? text) =>
        text != null && Regex.IsMatch(text,
            @"(?i)\{\s*[""']?(tool|name|action|function)[""']?\s*:\s*[""'][a-z_][a-z0-9_]*[""']\s*[,}]");
    // Balanced-brace extract of first {..."tool"...} object (args nest).
    public static string? ExtractToolJson(string text)
    {
        int start = text.IndexOf('{');
        while (start >= 0)
        {
            int depth = 0; bool inStr = false, esc = false;
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (esc) { esc = false; continue; }
                if (c == '\\' && inStr) { esc = true; continue; }
                if (c == '"') inStr = !inStr;
                else if (!inStr && c == '{') depth++;
                else if (!inStr && c == '}' && --depth == 0)
                {
                    string obj = text[start..(i + 1)];
                    if (LooksLikeToolJson(obj))
                        return obj;
                    break;
                }
            }
            start = text.IndexOf('{', start + 1);
        }
        return null;
    }
    public static string Sanitize(string text, string fallback)
    {
        if (!LooksLikeToolJson(text)) return text;
        string clean = text;
        while (ExtractToolJson(clean) is string obj)
            clean = clean.Replace(obj, "");
        clean = Regex.Replace(clean, @"(?im)^\s*confidence\s*:\s*\d+%.*$", "").Trim();
        // Tool JSON carried a URL: that URL must never reach the user.
        clean = Regex.Replace(clean, @"https?://\S+", "").Trim();
        clean = Regex.Replace(clean, @"(?i)\b(www\.)?(bing|google|duckduckgo)\.com/\S*", "").Trim();
        return clean.Length > 20 ? clean : fallback;
    }
    public static (string tool, Dictionary<string, string> args)? TryParse(string brainReply)
    {
        string s = brainReply.Trim();
        if (s.StartsWith("```"))
            s = Regex.Replace(s, @"^```(?:json)?\s*|\s*```$", "", RegexOptions.IgnoreCase).Trim();
        // v4.6.1: JSON may be embedded / followed by a confidence line
        // (the gold-price leak). Extract the first {..."tool"...} object.
        if (!s.StartsWith("{") || !s.EndsWith("}"))
        {
            string? obj = ExtractToolJson(s);
            if (obj == null) return null;
            s = obj;
        }
        try
        {
            // Single-quoted pseudo-JSON from small models: normalise quotes.
            if (s.Contains('\'') && !s.Contains('"')) s = s.Replace('\'', '"');
            using var doc = JsonDocument.Parse(s);
            var root = doc.RootElement;
            JsonElement toolEl = default; bool hasTool = false;
            foreach (var prop in root.EnumerateObject())
                if (prop.Name.Equals("tool", StringComparison.OrdinalIgnoreCase) ||
                    prop.Name.Equals("name", StringComparison.OrdinalIgnoreCase) ||
                    prop.Name.Equals("action", StringComparison.OrdinalIgnoreCase))
                { toolEl = prop.Value; hasTool = true; break; }
            if (!hasTool || toolEl.ValueKind != JsonValueKind.String) return null;
            string tool = toolEl.GetString()!.Trim().ToLowerInvariant();
            var args = new Dictionary<string, string>();
            JsonElement argsEl = default; bool hasArgs = false;
            foreach (var prop in root.EnumerateObject())
                if (prop.Name.Equals("args", StringComparison.OrdinalIgnoreCase) ||
                    prop.Name.Equals("arguments", StringComparison.OrdinalIgnoreCase) ||
                    prop.Name.Equals("parameters", StringComparison.OrdinalIgnoreCase))
                { argsEl = prop.Value; hasArgs = true; break; }
            if (hasArgs && argsEl.ValueKind == JsonValueKind.Object)
                foreach (var p in argsEl.EnumerateObject())
                    args[p.Name] = p.Value.ValueKind == JsonValueKind.String
                        ? p.Value.GetString() ?? "" : p.Value.ToString();
            args.Remove("dryRun"); // AI can never set internal flags
            return (tool, args);
        }
        catch { return null; }
    }
}
