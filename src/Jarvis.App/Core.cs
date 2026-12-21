using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Jarvis.App;

public static class JarvisCore
{
    public const string PipeName = "JarvisNewPipe.v1"; // legacy label only
    // M6: actual pipe is random per launch + current-user ACL + secret.
    public static string NewPipeName() =>
        "JarvisNewPipe." + Environment.ProcessId + "." +
        Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
    public static string NewPipeSecret() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    static PipeSecurity CurrentUserOnly()
    {
        var sec = new PipeSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        sec.AddAccessRule(new PipeAccessRule(identity.User!,
            PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        return sec;
    }
    // JARVISNEW_DATA_DIR override exists for isolated installer test installs
    // (test folder = its own data folder); normal use is %LOCALAPPDATA%\JarvisNew.
    public static string DataDir
    {
        get
        {
            string? over = Environment.GetEnvironmentVariable("JARVISNEW_DATA_DIR");
            // v5.3: override only to a JarvisNew* folder under
            // LocalAppData (isolated test install) — never old Jarvis
            // or an arbitrary path via environment.
            if (!string.IsNullOrWhiteSpace(over) && Path.IsPathFullyQualified(over))
            {
                try
                {
                    string full = Path.GetFullPath(over);
                    string local = Path.GetFullPath(Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData))
                        .TrimEnd('\\') + "\\";
                    if (full.StartsWith(local, StringComparison.OrdinalIgnoreCase) &&
                        new DirectoryInfo(full).Name.StartsWith("JarvisNew",
                            StringComparison.OrdinalIgnoreCase))
                        return full;
                }
                catch { }
            }
            return Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData), "JarvisNew");
        }
    }
    public static string DbPath => Path.Combine(DataDir, "jarvis.db");

    static readonly object DbGate = new();
    public static void EnsureDb()
    {
        lock (DbGate) { EnsureDbLocked(); }
    }
    static void EnsureDbLocked()
    {
        Directory.CreateDirectory(DataDir);
        using var c = new SqliteConnection($"Data Source={DbPath}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS conversations(id INTEGER PRIMARY KEY, created_at TEXT);
CREATE TABLE IF NOT EXISTS messages(id INTEGER PRIMARY KEY, conversation_id INTEGER, role TEXT, text TEXT, created_at TEXT);
CREATE TABLE IF NOT EXISTS memory_facts(id INTEGER PRIMARY KEY, fact TEXT, confirmed INTEGER, created_at TEXT, expires_at TEXT);
CREATE TABLE IF NOT EXISTS tasks(id INTEGER PRIMARY KEY, title TEXT, status TEXT, payload TEXT, created_at TEXT);
CREATE TABLE IF NOT EXISTS approvals(id INTEGER PRIMARY KEY, action TEXT, args_hash TEXT, target TEXT, decision TEXT, created_at TEXT);
CREATE TABLE IF NOT EXISTS tool_executions(id INTEGER PRIMARY KEY, tool_id TEXT, args_hash TEXT, result TEXT, created_at TEXT);
CREATE TABLE IF NOT EXISTS asset_cache(id INTEGER PRIMARY KEY, prompt TEXT, path TEXT, provenance TEXT, created_at TEXT);
CREATE TABLE IF NOT EXISTS tool_audit(id INTEGER PRIMARY KEY, created_at TEXT, tool_id TEXT, args_summary TEXT, level INTEGER, approved INTEGER, result TEXT);
CREATE TABLE IF NOT EXISTS reminders(id INTEGER PRIMARY KEY, title TEXT, due_at TEXT, created_at TEXT, done INTEGER DEFAULT 0, notified INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS notes(id INTEGER PRIMARY KEY, text TEXT, created_at TEXT);";
        cmd.ExecuteNonQuery();
    }

    public static void SaveChat(string role, string text)
    {
        EnsureDb();
        using var c = new SqliteConnection($"Data Source={DbPath}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO messages(conversation_id,role,text,created_at) VALUES(1,$r,$t,$d)";
        cmd.Parameters.AddWithValue("$r", role ?? "user");
        cmd.Parameters.AddWithValue("$t", SecretRedactor.Redact(text ?? "")); // H7
        cmd.Parameters.AddWithValue("$d", DateTimeOffset.Now.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    public static (int count, string last) ChatStats()
    {
        EnsureDb();
        using var c = new SqliteConnection($"Data Source={DbPath}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), COALESCE((SELECT text FROM messages ORDER BY id DESC LIMIT 1),'New Jarvis started') FROM messages";
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt32(0), r.GetString(1));
    }

    // Local-only fallback if pipe/core fails. Honest label: Local.
    public static string MockBrain(string q) =>
        BrainRouter.LocalIntent(q) ?? "Local fallback: core pipe failed, Sir. Try again.";

    public static List<ChatTurn> RecentHistory(int n = 12)
    {
        EnsureDb();
        using var c = new SqliteConnection($"Data Source={DbPath}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT role,text FROM messages ORDER BY id DESC LIMIT $n";
        cmd.Parameters.AddWithValue("$n", Math.Clamp(n, 1, 500));
        using var r = cmd.ExecuteReader();
        var list = new List<ChatTurn>();
        while (r.Read()) list.Add(new ChatTurn(r.GetString(0), r.GetString(1)));
        list.Reverse();
        return list;
    }

    static string ReadLineRaw(Stream s)
    {
        var buf = new List<byte>();
        int b;
        while ((b = s.ReadByte()) != -1)
        {
            if (b == '\n') break;
            if (b != '\r') buf.Add((byte)b);
            if (buf.Count > 1_048_576) break; // v5.3 cap
        }
        return Encoding.UTF8.GetString(buf.ToArray());
    }
    static void WriteLineRaw(Stream s, string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        s.Write(bytes, 0, bytes.Length);
        s.Flush();
    }

    // One-shot core process: serves exactly one pipe request, then exits.
    public static int RunCore()
    {
        try
        {
            Log("core start");
            string pipeName = Environment.GetEnvironmentVariable("JARVIS_PIPE_NAME")
                ?? PipeName;
            string? pipeSecret = Environment.GetEnvironmentVariable("JARVIS_PIPE_SECRET");
            using var server = NamedPipeServerStreamAcl.Create(pipeName,
                PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.None, 0, 0, CurrentUserOnly());
            var wait = Task.Run(() => server.WaitForConnection());
            if (!wait.Wait(15000)) { Log("core wait timeout"); return 2; }
            Log("core connected");
            string req = ReadLineRaw(server);
            // Secret is first field when launched by AskViaPipe; a local
            // squatter on the random name still cannot drive the brain.
            if (!string.IsNullOrEmpty(pipeSecret))
            {
                int cut = req.IndexOf('|');
                string given = cut > 0 ? req[..cut] : "";
                bool ok = given.Length == pipeSecret.Length &&
                    CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(given),
                        Encoding.UTF8.GetBytes(pipeSecret));
                if (!ok) { Log("core pipe secret mismatch, dropping"); return 3; }
                req = req[(cut + 1)..];
            }
            var parts = req.Split('|', 4);
            string payload = parts.Length == 4 ? parts[3] : req;
            var history = RecentHistory();
            var brain = new BrainRouter().AskAsync(payload, history).GetAwaiter().GetResult();
            if (payload.Trim().ToLowerInvariant() != "ping")
            {
                SaveChat("user", payload);
                SaveChat("jarvis", brain.Text);
            }
            string safeReply = ToolSuggestion.Sanitize(brain.Text,
                "Sir, answer ta thik moto pelam na. Abar bolo.");
            WriteLineRaw(server, "v1|ok|" + brain.Brain + "|" +
                safeReply.Replace("\r", " ").Replace("\n", " "));
            try { server.WaitForPipeDrain(); } catch { }
            Log("core done");
            return 0;
        }
        catch (Exception ex) { Log("core error: " + ex); return 1; }
    }

    public static (string reply, string brain) AskViaPipe(string question, int timeoutMs = 120000) =>
        AskViaPipeAsync(question, timeoutMs).GetAwaiter().GetResult();

    public static async Task<(string reply, string brain)> AskViaPipeAsync(
        string question, int timeoutMs = 120000, CancellationToken ct = default)
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("no exe path");
        string pipeName = NewPipeName();
        string pipeSecret = NewPipeSecret();
        var psi = new ProcessStartInfo(exe, "--core") { UseShellExecute = false, CreateNoWindow = true };
        psi.Environment["JARVIS_PIPE_NAME"] = pipeName;
        psi.Environment["JARVIS_PIPE_SECRET"] = pipeSecret;
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("core start failed");
        using var kill = ct.Register(() => { try { proc.Kill(); } catch { } });
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        await client.ConnectAsync(timeoutMs, ct);
        WriteLineRaw(client, $"{pipeSecret}|v1|{Guid.NewGuid():N}|ask|{question.Replace("\n", " ")}");
        var readTask = Task.Run(() => ReadLineRaw(client));
        var done = await Task.WhenAny(readTask, Task.Delay(timeoutMs, ct));
        if (done != readTask)
        {
            try { proc.Kill(); } catch { }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("core reply timeout");
        }
        string line = await readTask;
        proc.WaitForExit(5000);
        if (string.IsNullOrEmpty(line)) throw new InvalidOperationException("core no reply");
        var p = line.Split('|', 4);
        return p.Length == 4 ? (p[3], p[2]) : (line, "Local");
    }

    static readonly object LogGate = new();
    public static void Log(string msg)
    {
        lock (LogGate)
        try
        {
            Directory.CreateDirectory(DataDir);
            string path = Path.Combine(DataDir, "jarvis.log");
            LogRotation.Rotate(path, 2_000_000, keep: 3); // M8 log rotation
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {SecretRedactor.Redact(msg ?? "")}\n"); // H7
        }
        catch { }
    }
}
