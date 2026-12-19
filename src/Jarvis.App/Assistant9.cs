using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Jarvis.App;

// v4.2.0 features 1-9: MCP client + built-in sample MCP servers,
// opt-in self-learning, skills store/GitHub import, deep research with
// citations, dictation anywhere, screen-context help, parallel
// multi-agent, plugin sandbox, faster brain routing/cache/streaming.
// Safety: external processes, installs, typing, screen capture, plugin
// execution and risky multi-agent steps are approval-gated. No shell.
// Secrets are never learned, cached, logged or sent to plugins/MCP by us.

public sealed class V42Settings
{
    public bool McpEnabled { get; set; } = true;
    public bool SelfLearning { get; set; } = false; // opt-in only
    public bool DictationEnabled { get; set; } = true;
    public string BrainMode { get; set; } = "Auto"; // Auto|Cloud|Ollama|Offline (legacy Gemini=Cloud)
    public bool AnswerCache { get; set; } = true;
    public bool Streaming { get; set; } = true;
    public string ReasoningMode { get; set; } = "Auto"; // Auto|Hard|Fast
    public bool ShowReasoning { get; set; } = false;
    public bool SelfCheck { get; set; } = true;
    public bool ShowConfidence { get; set; } = true;
    public string McpConfigJson { get; set; } = DefaultMcpConfig;
    public const string DefaultMcpConfig =
        "{\n  \"mcpServers\": {\n" +
        "    \"time\": { \"command\": \"{jarvisExe}\", \"args\": [\"--mcp-time\"], \"enabled\": true },\n" +
        "    \"filesystem\": { \"command\": \"{jarvisExe}\", \"args\": [\"--mcp-filesystem\", \"{documents}\"], \"enabled\": true }\n" +
        "  }\n}";
    readonly string _dir;
    public V42Settings(string? dir = null) => _dir = dir ?? JarvisCore.DataDir;
    string JsonPath => Path.Combine(_dir, "v42-settings.json");
    public static V42Settings Load(string? dir = null)
    {
        var s = new V42Settings(dir);
        try
        {
            if (!File.Exists(s.JsonPath)) return s;
            using var doc = JsonDocument.Parse(File.ReadAllText(s.JsonPath));
            var r = doc.RootElement;
            bool? B(string n) => r.TryGetProperty(n, out var v) &&
                v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
            string? S(string n) => r.TryGetProperty(n, out var v) &&
                v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (B("McpEnabled") is bool a) s.McpEnabled = a;
            if (B("SelfLearning") is bool b) s.SelfLearning = b;
            if (B("DictationEnabled") is bool c) s.DictationEnabled = c;
            if (B("AnswerCache") is bool d) s.AnswerCache = d;
            if (B("Streaming") is bool e) s.Streaming = e;
            if (B("ShowReasoning") is bool f) s.ShowReasoning = f;
            if (B("SelfCheck") is bool g) s.SelfCheck = g;
            if (B("ShowConfidence") is bool h) s.ShowConfidence = h;
            if (S("ReasoningMode") is string rm && rm.Length > 0) s.ReasoningMode = Reasoning.NormalizeMode(rm);
            if (S("BrainMode") is string m && m.Length > 0) s.BrainMode = m;
            if (S("McpConfigJson") is string j && j.Trim().Length > 0) s.McpConfigJson = j;
        }
        catch { }
        return s;
    }
    public void Save()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JsonPath, JsonSerializer.Serialize(new
        {
            McpEnabled, SelfLearning, DictationEnabled, BrainMode,
            AnswerCache, Streaming, McpConfigJson,
            ReasoningMode, ShowReasoning, SelfCheck, ShowConfidence
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}

// ---------------- 1) MCP client (stdio JSON-RPC) ----------------
public sealed record McpServerConfig(string Name, string Command,
    List<string> Args, bool Enabled);
public sealed record McpTool(string Name, string Description, string SchemaJson);

public static class McpConfig
{
    static readonly HashSet<string> ShellCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "cmd.exe", "powershell", "powershell.exe", "pwsh", "pwsh.exe",
        "bash", "bash.exe", "sh", "wscript", "wscript.exe", "cscript",
        "cscript.exe", "mshta", "mshta.exe", "rundll32", "rundll32.exe"
    };
    public static string Expand(string value) => value
        .Replace("{jarvisExe}", Environment.ProcessPath ?? "JarvisNew.exe")
        .Replace("{documents}", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))
        .Replace("{dataDir}", JarvisCore.DataDir);
    public static (List<McpServerConfig> servers, string? error) Parse(string json)
    {
        var list = new List<McpServerConfig>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement serversEl;
            if (root.TryGetProperty("mcpServers", out var a)) serversEl = a;
            else if (root.TryGetProperty("servers", out var b)) serversEl = b;
            else return (list, "config needs an \"mcpServers\" object");
            if (serversEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in serversEl.EnumerateObject())
                {
                    var (cfg, err) = ParseOne(prop.Name, prop.Value);
                    if (err != null) return (list, err);
                    if (cfg != null) list.Add(cfg);
                }
            }
            else if (serversEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in serversEl.EnumerateArray())
                {
                    string name = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    var (cfg, err) = ParseOne(name, el);
                    if (err != null) return (list, err);
                    if (cfg != null) list.Add(cfg);
                }
            }
            else return (list, "mcpServers must be an object or array");
            return (list, null);
        }
        catch (Exception ex) { return (list, "MCP config JSON error: " + ex.Message); }
    }
    static (McpServerConfig?, string?) ParseOne(string name, JsonElement el)
    {
        name = name.Trim();
        if (!Regex.IsMatch(name, @"^[A-Za-z0-9][A-Za-z0-9_-]{0,40}$"))
            return (null, $"bad MCP server name '{name}'");
        string command = el.TryGetProperty("command", out var c) &&
            c.ValueKind == JsonValueKind.String ? Expand(c.GetString() ?? "").Trim() : "";
        if (command.Length == 0) return (null, $"MCP server '{name}' has no command");
        string exeName = Path.GetFileName(command);
        if (ShellCommands.Contains(exeName) || ShellCommands.Contains(command))
            return (null, $"MCP server '{name}' uses a shell command — refused");
        var args = new List<string>();
        if (el.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
            foreach (var x in argsEl.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String)
                    args.Add(Expand(x.GetString() ?? ""));
        bool enabled = !el.TryGetProperty("enabled", out var en) ||
            en.ValueKind != JsonValueKind.False;
        return (new McpServerConfig(name, command, args, enabled), null);
    }
    public static List<McpServerConfig> Servers(V42Settings? settings = null) =>
        Parse((settings ?? V42Settings.Load()).McpConfigJson).servers;
    public static string StatusText(V42Settings? settings = null)
    {
        var s = settings ?? V42Settings.Load();
        var (servers, err) = Parse(s.McpConfigJson);
        if (err != null) return "MCP config problem, Sir: " + err +
            ". Fix it in Settings (Assistant v4.2 section).";
        return $"MCP {(s.McpEnabled ? "ON" : "OFF")}, Sir. Servers: " +
            string.Join("; ", servers.Select(x =>
                $"{x.Name} [{(x.Enabled ? "enabled" : "disabled")}] {Path.GetFileName(x.Command)} {string.Join(" ", x.Args)}")) +
            ". Built-in samples: time + filesystem (Documents, read-only). " +
            "Say 'mcp tools time' or 'mcp call time get_current_time'. " +
            "Starting a server and every tool call ask approval first.";
    }
}

public sealed class McpClient : IDisposable
{
    readonly McpServerConfig _cfg;
    Process? _proc;
    int _id;
    public McpClient(McpServerConfig cfg) => _cfg = cfg;

    public async Task StartAsync(CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _cfg.Command,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = JarvisCore.DataDir,
        };
        foreach (string arg in _cfg.Args) psi.ArgumentList.Add(arg);
        _proc = Process.Start(psi) ?? throw new InvalidOperationException("MCP server did not start");
        _ = Task.Run(async () =>
        {
            try { while (await _proc.StandardError.ReadLineAsync() != null) { } }
            catch { }
        });
        var init = await RequestAsync("initialize", new
        {
            protocolVersion = "2024-11-05",
            capabilities = new { },
            clientInfo = new { name = "JarvisNew", version = AppInfo.VersionShort }
        }, ct);
        if (init.TryGetProperty("error", out var err))
            throw new InvalidOperationException("MCP initialize error: " + err.ToString());
        await NotifyAsync("notifications/initialized", new { }, ct);
    }
    async Task NotifyAsync(string method, object parameters, CancellationToken ct)
    {
        string line = JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params = parameters });
        await _proc!.StandardInput.WriteLineAsync(line.AsMemory(), ct);
        await _proc.StandardInput.FlushAsync(ct);
    }
    async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct)
    {
        int id = ++_id;
        string line = JsonSerializer.Serialize(new
        { jsonrpc = "2.0", id, method, @params = parameters });
        await _proc!.StandardInput.WriteLineAsync(line.AsMemory(), ct);
        await _proc.StandardInput.FlushAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            string? reply = await _proc.StandardOutput.ReadLineAsync(timeout.Token);
            if (reply == null) throw new InvalidOperationException("MCP server closed the connection");
            if (reply.Length > 2_000_000) throw new InvalidOperationException("MCP reply too big");
            using var doc = JsonDocument.Parse(reply);
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var rid)) continue; // notification
            if (rid.ValueKind == JsonValueKind.Number && rid.GetInt32() != id) continue;
            return root.Clone();
        }
    }
    public async Task<List<McpTool>> ListToolsAsync(CancellationToken ct)
    {
        var reply = await RequestAsync("tools/list", new { }, ct);
        if (reply.TryGetProperty("error", out var err))
            throw new InvalidOperationException("MCP tools/list error: " + err.ToString());
        var tools = new List<McpTool>();
        if (reply.TryGetProperty("result", out var result) &&
            result.TryGetProperty("tools", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var t in arr.EnumerateArray())
            {
                string name = t.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                string desc = t.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                string schema = t.TryGetProperty("inputSchema", out var s) ? s.GetRawText() : "{}";
                if (name.Length > 0) tools.Add(new McpTool(name, desc, schema));
            }
        return tools;
    }
    public async Task<string> CallToolAsync(string tool, JsonElement arguments, CancellationToken ct)
    {
        var reply = await RequestAsync("tools/call",
            new { name = tool, arguments }, ct);
        if (reply.TryGetProperty("error", out var err))
            return "MCP error, Sir: " + err.ToString();
        if (!reply.TryGetProperty("result", out var result)) return "MCP returned no result, Sir.";
        var parts = new List<string>();
        if (result.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.Array)
            foreach (var item in content.EnumerateArray())
            {
                if (item.TryGetProperty("text", out var text))
                    parts.Add(text.GetString() ?? "");
                else parts.Add(item.GetRawText());
            }
        string body = parts.Count > 0 ? string.Join("\n", parts) : result.GetRawText();
        if (body.Length > 6000) body = body[..6000] + "\n[truncated]";
        bool isError = result.TryGetProperty("isError", out var ie) &&
            ie.ValueKind == JsonValueKind.True;
        return (isError ? "MCP tool error, Sir:\n" : "") + body;
    }
    public void Dispose()
    {
        try
        {
            if (_proc is { HasExited: false }) _proc.Kill(entireProcessTree: true);
        }
        catch { }
        _proc?.Dispose();
    }
}

// Built-in sample MCP servers (same exe): --mcp-time / --mcp-filesystem <root>.
// Filesystem is read-only and locked to its root folder.
public static class BuiltinMcpServer
{
    public static int Run(string kind, string? rootArg)
    {
        string root = Path.GetFullPath(rootArg ??
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        string? line;
        while ((line = Console.ReadLine()) != null)
        {
            if (line.Trim().Length == 0) continue;
            JsonElement id = default; bool hasId = false;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                hasId = r.TryGetProperty("id", out id);
                string method = r.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "";
                if (!hasId) continue; // notification
                object result = method switch
                {
                    "initialize" => new
                    {
                        protocolVersion = "2024-11-05",
                        capabilities = new { tools = new { } },
                        serverInfo = new { name = "jarvis-" + kind, version = AppInfo.VersionShort }
                    },
                    "ping" => new { },
                    "tools/list" => new { tools = Tools(kind) },
                    "tools/call" => Call(kind, root, r),
                    _ => throw new InvalidOperationException("method not found: " + method)
                };
                Write(new { jsonrpc = "2.0", id = CloneId(id), result });
            }
            catch (Exception ex)
            {
                if (hasId)
                    Write(new
                    {
                        jsonrpc = "2.0",
                        id = CloneId(id),
                        error = new { code = -32603, message = ex.Message }
                    });
            }
        }
        return 0;
    }
    static object? CloneId(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.Number => id.GetInt64(),
        JsonValueKind.String => id.GetString(),
        _ => null
    };
    static void Write(object value)
    {
        Console.WriteLine(JsonSerializer.Serialize(value));
        Console.Out.Flush();
    }
    static object[] Tools(string kind) => kind == "time"
        ? new object[]
        {
            new
            {
                name = "get_current_time",
                description = "Current local date/time and timezone",
                inputSchema = new { type = "object", properties = new { } }
            }
        }
        : new object[]
        {
            new
            {
                name = "list_directory",
                description = "List files in a folder inside the allowed root (read-only)",
                inputSchema = new
                {
                    type = "object",
                    properties = new { path = new { type = "string" } }
                }
            },
            new
            {
                name = "read_text_file",
                description = "Read a small text file inside the allowed root (read-only)",
                inputSchema = new
                {
                    type = "object",
                    properties = new { path = new { type = "string" } },
                    required = new[] { "path" }
                }
            }
        };
    static object TextResult(string text, bool error = false) => new
    {
        content = new[] { new { type = "text", text } },
        isError = error
    };
    static string GuardPath(string root, string requested)
    {
        string full = Path.GetFullPath(Path.IsPathFullyQualified(requested)
            ? requested : Path.Combine(root, requested));
        string rootFull = Path.GetFullPath(root).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!full.Equals(rootFull, StringComparison.OrdinalIgnoreCase) &&
            !full.StartsWith(rootFull + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("path is outside the allowed root");
        return full;
    }
    static object Call(string kind, string root, JsonElement request)
    {
        if (!request.TryGetProperty("params", out var p))
            return TextResult("missing params", true);
        string tool = p.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        JsonElement args = p.TryGetProperty("arguments", out var a) ? a : default;
        string Arg(string name) => args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";
        try
        {
            if (kind == "time" && tool == "get_current_time")
                return TextResult($"{DateTime.Now:dddd, d MMMM yyyy, h:mm:ss tt} " +
                    $"({TimeZoneInfo.Local.StandardName}, UTC{DateTimeOffset.Now:zzz})");
            if (kind == "filesystem" && tool == "list_directory")
            {
                string dir = GuardPath(root, Arg("path").Length == 0 ? "." : Arg("path"));
                var names = Directory.EnumerateFileSystemEntries(dir).Take(100)
                    .Select(x => (Directory.Exists(x) ? "[folder] " : "") + Path.GetFileName(x));
                return TextResult(string.Join("\n", names.DefaultIfEmpty("(empty folder)")));
            }
            if (kind == "filesystem" && tool == "read_text_file")
            {
                string file = GuardPath(root, Arg("path"));
                var info = new FileInfo(file);
                if (!info.Exists) return TextResult("file not found", true);
                if (info.Length > 256 * 1024) return TextResult("file too big (256 KB limit)", true);
                return TextResult(File.ReadAllText(file));
            }
            return TextResult("unknown tool: " + tool, true);
        }
        catch (Exception ex) { return TextResult(ex.Message, true); }
    }
    public static bool GuardPathForTest(string root, string requested)
    {
        try { GuardPath(root, requested); return true; } catch { return false; }
    }
}

// ---------------- 2) Self-learning memory (opt-in) ----------------
public sealed class SelfLearningStore
{
    readonly string _db;
    readonly string _dir;
    public SelfLearningStore(string? dir = null)
    {
        _dir = dir ?? JarvisCore.DataDir;
        _db = Path.Combine(_dir, "jarvis.db");
    }
    SqliteConnection Open()
    {
        Directory.CreateDirectory(_dir);
        var c = new SqliteConnection($"Data Source={_db}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS learning_events(kind TEXT, value TEXT, count INTEGER,
  last_at TEXT, PRIMARY KEY(kind,value));
CREATE TABLE IF NOT EXISTS learning_prefs(key TEXT PRIMARY KEY, value TEXT);";
        cmd.ExecuteNonQuery();
        return c;
    }
    void Bump(SqliteConnection c, string kind, string value)
    {
        if (value.Length == 0 || value.Length > 80) return;
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"INSERT INTO learning_events(kind,value,count,last_at)
            VALUES($k,$v,1,$d) ON CONFLICT(kind,value)
            DO UPDATE SET count=count+1,last_at=$d";
        cmd.Parameters.AddWithValue("$k", kind);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.Parameters.AddWithValue("$d", DateTimeOffset.Now.ToString("o"));
        cmd.ExecuteNonQuery();
    }
    public static string CategoryOf(string q)
    {
        string t = q.ToLowerInvariant();
        if (Regex.IsMatch(t, @"\b(show|hologram|car|earth|human|rocket)\b")) return "hologram";
        if (Regex.IsMatch(t, @"\b(security|cyber|xss|sqli|phishing|scan|port)\b")) return "cyber";
        if (Regex.IsMatch(t, @"\b(code|python|javascript|bug|program)\b")) return "code";
        if (Regex.IsMatch(t, @"\b(study|lesson|quiz|networking|learn)\b")) return "study";
        if (Regex.IsMatch(t, @"\b(open|volume|battery|system|file|app)\b")) return "pc-control";
        if (Regex.IsMatch(t, @"\b(search|news|weather|research)\b")) return "web";
        if (Regex.IsMatch(t, @"\b(remember|memory|profile)\b")) return "memory";
        return "chat";
    }
    // Learns counts only (topics/categories/language/time), never raw
    // secrets and never the full sentence.
    public void Observe(string q, bool force = false)
    {
        try
        {
            if (!force && !V42Settings.Load(_dir == JarvisCore.DataDir ? null : _dir).SelfLearning)
                return;
            if (ChatPanelPolicy.IsSensitiveText(q) ||
                Regex.IsMatch(q, @"(?i)\b(password|api key|token|secret|otp|pin)\b")) return;
            using var c = Open();
            Bump(c, "category", CategoryOf(q));
            foreach (string topic in TextVector.Tokens(q).Distinct().Take(6))
                Bump(c, "topic", topic);
            Bump(c, "language", Bengali.IsBangla(q) ? "bangla" :
                Bengali.IsRomanBengali(q) ? "roman-bengali" : "english");
            int h = DateTime.Now.Hour;
            Bump(c, "time", h < 6 ? "night" : h < 12 ? "morning" :
                h < 18 ? "afternoon" : "evening");
            Bump(c, "length", q.Length < 35 ? "short-asks" : "detailed-asks");
        }
        catch { }
    }
    public void Feedback(bool good)
    {
        using var c = Open();
        Bump(c, "feedback", good ? "good" : "bad");
        if (!good) SetPref(c, "answer_style", "shorter");
    }
    public void SetStyle(string style)
    {
        using var c = Open();
        SetPref(c, "answer_style", style);
        Bump(c, "feedback", "style-" + style);
    }
    static void SetPref(SqliteConnection c, string key, string value)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"INSERT INTO learning_prefs(key,value) VALUES($k,$v)
            ON CONFLICT(key) DO UPDATE SET value=$v";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }
    public string? GetPref(string key)
    {
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT value FROM learning_prefs WHERE key=$k";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        }
        catch { return null; }
    }
    public List<(string value, int count)> Top(string kind, int n = 5)
    {
        var list = new List<(string, int)>();
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"SELECT value,count FROM learning_events
                WHERE kind=$k ORDER BY count DESC,last_at DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$n", n);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetString(0), r.GetInt32(1)));
        }
        catch { }
        return list;
    }
    public int ForgetAll()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM learning_events; DELETE FROM learning_prefs;";
        return cmd.ExecuteNonQuery();
    }
    public string InsightsText()
    {
        bool on = V42Settings.Load(_dir == JarvisCore.DataDir ? null : _dir).SelfLearning;
        string Join(string kind) => string.Join(", ",
            Top(kind).Select(x => $"{x.value} ({x.count})").DefaultIfEmpty("none yet"));
        return $"Self-learning {(on ? "ON" : "OFF (opt-in in Settings)")}, Sir.\n" +
            $"- Top categories: {Join("category")}\n" +
            $"- Top topics: {Join("topic")}\n" +
            $"- Language: {Join("language")}; active time: {Join("time")}\n" +
            $"- Feedback: {Join("feedback")}; answer style: {GetPref("answer_style") ?? "normal"}\n" +
            "I learn counts only, never passwords/keys/full sentences. " +
            "Say 'good answer' / 'bad answer', 'answer shorter', or 'forget learning'.";
    }
    public string ContextHint()
    {
        try
        {
            if (!V42Settings.Load().SelfLearning) return "";
            string style = GetPref("answer_style") ?? "";
            var topics = Top("topic", 3).Select(x => x.value);
            if (style.Length == 0 && !topics.Any()) return "";
            return "[Sir preference: answer style " +
                (style.Length == 0 ? "normal" : style) +
                "; frequent topics: " + string.Join(", ", topics) + "]";
        }
        catch { return ""; }
    }
}

// ---------------- 3) Skills store + GitHub import ----------------
public sealed record StoreSkill(string Name, string Trigger, string Description,
    List<AgentStep> Steps, string Source);
public static class SkillsStore9
{
    public static readonly StoreSkill[] Catalog =
    {
        new("daily-security", "daily security",
            "Security status, listening ports, startup programs",
            new() { new("security_status", new()), new("listening_ports", new()),
                    new("startup_programs", new()) }, "built-in catalog"),
        new("pc-health-plus", "pc health plus",
            "System, disk, processes, network and reminders",
            new() { new("system_status", new()), new("disk_space", new()),
                    new("top_processes", new()), new("network_status", new()),
                    new("list_reminders", new()) }, "built-in catalog"),
        new("study-focus", "study focus",
            "Lower volume, show earth, list reminders",
            new()
            {
                new("volume", new() { ["action"] = "set", ["percent"] = "25" }),
                new("hologram_show", new() { ["object"] = "earth" }),
                new("list_reminders", new())
            }, "built-in catalog"),
        new("downloads-clean-check", "downloads check",
            "List Downloads and Documents (read-only)",
            new()
            {
                new("list_folder", new() { ["folder"] = "downloads" }),
                new("list_folder", new() { ["folder"] = "documents" })
            }, "built-in catalog"),
    };
    static string StatePath(string? dir) =>
        Path.Combine(dir ?? JarvisCore.DataDir, "skills-store-state.json");
    public static Dictionary<string, bool> State(string? dir = null)
    {
        try
        {
            if (File.Exists(StatePath(dir)))
                return JsonSerializer.Deserialize<Dictionary<string, bool>>(
                    File.ReadAllText(StatePath(dir))) ?? new();
        }
        catch { }
        return new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
    }
    static void SaveState(Dictionary<string, bool> state, string? dir)
    {
        Directory.CreateDirectory(dir ?? JarvisCore.DataDir);
        File.WriteAllText(StatePath(dir), JsonSerializer.Serialize(state,
            new JsonSerializerOptions { WriteIndented = true }));
    }
    public static bool IsEnabled(string name, string? dir = null) =>
        State(dir).TryGetValue(name, out bool on) && on;
    public static string SkillJson(StoreSkill skill) => JsonSerializer.Serialize(new
    {
        name = skill.Name,
        trigger = skill.Trigger,
        description = skill.Description,
        source = skill.Source,
        steps = skill.Steps.Select(s => new { tool = s.Tool, args = s.Args })
    }, new JsonSerializerOptions { WriteIndented = true });
    public static (StoreSkill? skill, string? error) ParseSkillJson(string json, string source)
    {
        if (json.Length > 64 * 1024) return (null, "skill file too big (64 KB limit)");
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            string Get(string n) => r.TryGetProperty(n, out var v) &&
                v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
            string name = Get("name").ToLowerInvariant().Replace(' ', '-');
            if (!Regex.IsMatch(name, @"^[a-z0-9][a-z0-9_-]{1,50}$"))
                return (null, "bad skill name");
            var steps = new List<AgentStep>();
            if (!r.TryGetProperty("steps", out var stepsEl) ||
                stepsEl.ValueKind != JsonValueKind.Array)
                return (null, "skill has no steps array");
            foreach (var el in stepsEl.EnumerateArray())
            {
                string tool = el.TryGetProperty("tool", out var t) &&
                    t.ValueKind == JsonValueKind.String
                    ? (t.GetString() ?? "").Trim().ToLowerInvariant() : "";
                var args = new Dictionary<string, string>();
                if (el.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object)
                    foreach (var p in a.EnumerateObject())
                        args[p.Name] = p.Value.ValueKind == JsonValueKind.String
                            ? p.Value.GetString() ?? "" : p.Value.ToString();
                steps.Add(new AgentStep(tool, args));
            }
            var skill = new StoreSkill(name,
                Get("trigger").Length > 0 ? Get("trigger") : name.Replace('-', ' '),
                Get("description"), steps, source);
            string? err = AgentPlanner.Validate(new AgentPlan(name, steps, "skill-store"));
            return err == null ? (skill, null) : (null, err);
        }
        catch (Exception ex) { return (null, "skill JSON error: " + ex.Message); }
    }
    public static string Install(StoreSkill skill, bool enabled, string? dir = null)
    {
        string skillsDir = Path.Combine(dir ?? JarvisCore.DataDir, "skills");
        Directory.CreateDirectory(skillsDir);
        string path = Path.Combine(skillsDir, skill.Name + ".json");
        File.WriteAllText(path, SkillJson(skill));
        var state = State(dir);
        state[skill.Name] = enabled;
        SaveState(state, dir);
        return path;
    }
    public static bool SetEnabled(string name, bool enabled, string? dir = null)
    {
        string path = Path.Combine(dir ?? JarvisCore.DataDir, "skills", name + ".json");
        if (!File.Exists(path)) return false;
        var state = State(dir);
        state[name] = enabled;
        SaveState(state, dir);
        return true;
    }
    public static string CatalogText(string? dir = null)
    {
        var state = State(dir);
        var lines = Catalog.Select(s =>
            $"- {s.Name} [{(state.TryGetValue(s.Name, out bool on) ? on ? "enabled" : "installed, disabled" : "not installed")}]: {s.Description} (say '{s.Trigger}')");
        return "Skills store, Sir:\n" + string.Join("\n", lines) +
            "\nSay 'install skill daily-security', 'enable skill <name>', " +
            "'disable skill <name>', or 'install skill from github owner/repo/path/skill.json'. " +
            "Every install/enable asks approval; skills can only use safe registered tools, never shell.";
    }
    public static string? GithubRawUrl(string input)
    {
        string t = input.Trim();
        var m = Regex.Match(t,
            @"^https://raw\.githubusercontent\.com/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+)/(.+)$");
        if (m.Success) return t;
        m = Regex.Match(t,
            @"^https://github\.com/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+)/blob/([^/]+)/(.+)$");
        if (m.Success)
            return $"https://raw.githubusercontent.com/{m.Groups[1].Value}/{m.Groups[2].Value}/{m.Groups[3].Value}/{m.Groups[4].Value}";
        m = Regex.Match(t, @"^([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+)/(.+\.json)$");
        if (m.Success)
            return $"https://raw.githubusercontent.com/{m.Groups[1].Value}/{m.Groups[2].Value}/main/{m.Groups[3].Value}";
        return null;
    }
    public static async Task<(StoreSkill? skill, string? error)> FetchGithubAsync(
        string input, CancellationToken ct)
    {
        string? url = GithubRawUrl(input);
        if (url == null)
            return (null, "use owner/repo/path/skill.json or a github.com/raw URL");
        // M7: no auto-redirect off raw.githubusercontent.com, streamed cap.
        using var http = new HttpClient(new HttpClientHandler
            { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("JarvisNew/4.7");
        string current = url;
        for (int hop = 0; hop <= 3; hop++)
        {
            if (!Uri.TryCreate(current, UriKind.Absolute, out var uri) ||
                uri.Scheme != "https" || uri.Port != 443 ||
                !string.IsNullOrEmpty(uri.UserInfo) ||
                !uri.Host.Equals("raw.githubusercontent.com",
                    StringComparison.OrdinalIgnoreCase))
                return (null, "skill URL host not allowed");
            using var resp = await http.GetAsync(uri,
                HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode is >= 300 and < 400 &&
                resp.Headers.Location != null)
            {
                current = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location.ToString()
                    : new Uri(uri, resp.Headers.Location).ToString();
                continue;
            }
            if (!resp.IsSuccessStatusCode)
                return (null, $"GitHub download failed HTTP {(int)resp.StatusCode}");
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[64 * 1024 + 1];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = await stream.ReadAsync(
                    buffer.AsMemory(total, buffer.Length - total), ct);
                if (read == 0) break;
                total += read;
            }
            if (total > 64 * 1024)
                return (null, "skill file too big (64 KB limit)");
            return ParseSkillJson(Encoding.UTF8.GetString(buffer, 0, total), url);
        }
        return (null, "too many redirects");
    }
}

// ---------------- 4) Deep research with citations ----------------
public sealed record ResearchSource(string Title, string Url, string Text);
public static class DeepResearch
{
    static readonly HttpClient Http = new(new HttpClientHandler
    { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    public static List<string> Queries(string topic) => new()
    {
        topic,
        topic + " explained",
        topic + " latest information",
        topic + " pros cons risks"
    };
    // H6: mapped-IPv6/ULA/CGNAT/link-local/documentation all non-public.
    public static bool IsPrivateIp(IPAddress ip) => SsrfGuard.IsNonPublic(ip);
    static Task<bool> PublicHttpsAsync(Uri uri, CancellationToken ct) =>
        SsrfGuard.PublicHttpsAsync(uri, ct); // https+443, no userinfo
    public static string HtmlToText(string html)
    {
        string noScript = Regex.Replace(html,
            @"<(script|style|noscript|svg)[^>]*>.*?</\1>", " ",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        string text = Regex.Replace(noScript, "<[^>]+>", " ");
        return Regex.Replace(WebUtility.HtmlDecode(text), @"\s+", " ").Trim();
    }
    static async Task<string> FetchTextAsync(string url, CancellationToken ct)
    {
        Uri uri = new(url);
        for (int hop = 0; hop <= 3; hop++)
        {
            if (!await PublicHttpsAsync(uri, ct)) return "";
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 JarvisNew/4.2");
            using var resp = await Http.SendAsync(req,
                HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode is >= 300 and < 400 &&
                resp.Headers.Location != null)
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
                int read = await stream.ReadAsync(
                    buffer.AsMemory(total, buffer.Length - total), ct);
                if (read == 0) break;
                total += read;
            }
            return HtmlToText(Encoding.UTF8.GetString(buffer, 0, total));
        }
        return "";
    }
    public static string ExtractAnswer(string topic, List<ResearchSource> sources)
    {
        var keywords = TextVector.Tokens(topic).Distinct().ToList();
        var picked = new List<string>();
        for (int i = 0; i < sources.Count && picked.Count < 6; i++)
        {
            var sentences = Regex.Split(sources[i].Text, @"(?<=[.!?])\s+")
                .Select(s => s.Trim())
                .Where(s => s.Length is >= 45 and <= 320)
                .OrderByDescending(s => keywords.Count(k =>
                    s.Contains(k, StringComparison.OrdinalIgnoreCase)))
                .Take(2);
            foreach (string s in sentences)
                if (!picked.Any(p => p.Contains(s[..Math.Min(60, s.Length)])))
                    picked.Add($"{s} [{i + 1}]");
        }
        if (picked.Count == 0)
            picked.Add("I found sources but could not extract a clear answer. Open the sources below. [1]");
        return "Deep research: " + topic + ", Sir.\n" +
               string.Join("\n", picked.Select(p => "- " + p)) +
               "\nSources:\n" + string.Join("\n", sources.Select((s, i) =>
                   $"[{i + 1}] {s.Title} — {s.Url}"));
    }
    public static async Task<string> RunAsync(string topic,
        Func<string, Task<(string reply, string brain)>> brainAsk,
        Action<string>? progress, CancellationToken ct)
    {
        if (!WebSettings.Load().WebSearchEnabled)
            return "Web search is off in Settings, Sir. Deep research needs it on.";
        progress?.Invoke("Deep research: searching multiple sources, Sir…");
        var searches = Queries(topic).Select(q => WebSearch.SearchAsync(q, ct)).ToArray();
        List<WebResult>[] results;
        try { results = await Task.WhenAll(searches); }
        catch { results = Array.Empty<List<WebResult>>(); }
        var hits = results.SelectMany(x => x)
            .GroupBy(h => h.Url, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First()).Take(6).ToList();
        if (hits.Count == 0)
            return $"Deep research found no online sources for '{topic}', Sir. Check internet or try other words.";
        progress?.Invoke($"Deep research: reading {hits.Count} sources, Sir…");
        var sourceTasks = hits.Select(async h =>
        {
            string text = "";
            try { text = await FetchTextAsync(h.Url, ct); } catch { }
            if (text.Length < 120) text = h.Snippet;
            return new ResearchSource(h.Title, h.Url, text);
        }).ToArray();
        var sources = (await Task.WhenAll(sourceTasks))
            .Where(s => s.Text.Trim().Length > 20).Take(5).ToList();
        if (sources.Count == 0) sources = hits.Take(3)
            .Select(h => new ResearchSource(h.Title, h.Url, h.Snippet)).ToList();
        string extract = ExtractAnswer(topic, sources);
        try
        {
            string sourceText = string.Join("\n\n", sources.Select((s, i) =>
                $"[{i + 1}] {s.Title} {s.Url}\n{s.Text[..Math.Min(1800, s.Text.Length)]}"));
            var (summary, brain) = await brainAsk(
                "Deep research answer in simple short English. Use ONLY these sources. " +
                "Every fact needs citation like [1]. Say if sources disagree. Topic: " +
                topic + "\nSources:\n" + sourceText);
            if (brain != "Local" && summary.Length > 80 &&
                ToolSuggestion.TryParse(summary) == null)
                return summary + "\n\nSources:\n" + string.Join("\n",
                    sources.Select((s, i) => $"[{i + 1}] {s.Title} — {s.Url}"));
        }
        catch { }
        return extract;
    }
}

// ---------------- 8) Plugin sandbox ----------------
// External plugins are JSON manifests + optional entry file. They never
// run as shell. A plugin runs in an isolated Jarvis child process
// (--plugin-sandbox <manifest>) with a timeout; the child can only use
// registered safe tools named in the manifest, and only when the
// manifest permissions allow them. Network/file-write tools need the
// matching permission AND user approval before launch.
public sealed record SandboxPlugin(string Name, string Description, string Version,
    List<string> Permissions, List<AgentStep> Steps, string Path);
public static class PluginSandbox
{
    public static readonly HashSet<string> AllowedPermissions =
        new(StringComparer.OrdinalIgnoreCase)
        { "read", "tools", "hologram", "memory", "network", "file-write" };
    public static string Dir(string? dir = null) =>
        Path.Combine(dir ?? JarvisCore.DataDir, "plugins");
    public static (SandboxPlugin? plugin, string? error) LoadFile(string path)
    {
        try
        {
            string json = File.ReadAllText(path);
            if (json.Length > 128 * 1024) return (null, "plugin manifest too big");
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            string Get(string n) => r.TryGetProperty(n, out var v) &&
                v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
            string name = Get("name");
            if (name.Length == 0) name = Path.GetFileNameWithoutExtension(path);
            if (!Regex.IsMatch(name, @"^[A-Za-z0-9][A-Za-z0-9_-]{0,50}$"))
                return (null, "bad plugin name");
            var permissions = new List<string>();
            if (r.TryGetProperty("permissions", out var permEl) &&
                permEl.ValueKind == JsonValueKind.Array)
                foreach (var el in permEl.EnumerateArray())
                    if (el.ValueKind == JsonValueKind.String)
                        permissions.Add((el.GetString() ?? "").Trim().ToLowerInvariant());
            foreach (string perm in permissions)
                if (!AllowedPermissions.Contains(perm))
                    return (null, $"plugin '{name}' asks unknown permission '{perm}' — refused");
            var steps = new List<AgentStep>();
            if (r.TryGetProperty("steps", out var stepsEl) &&
                stepsEl.ValueKind == JsonValueKind.Array)
                foreach (var el in stepsEl.EnumerateArray())
                {
                    string tool = el.TryGetProperty("tool", out var t) &&
                        t.ValueKind == JsonValueKind.String
                        ? (t.GetString() ?? "").Trim().ToLowerInvariant() : "";
                    var args = new Dictionary<string, string>();
                    if (el.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object)
                        foreach (var p in a.EnumerateObject())
                            args[p.Name] = p.Value.ValueKind == JsonValueKind.String
                                ? p.Value.GetString() ?? "" : p.Value.ToString();
                    steps.Add(new AgentStep(tool, args));
                }
            string? err = ValidatePermissions(name, permissions, steps);
            if (err != null) return (null, err);
            return (new SandboxPlugin(name, Get("description"), Get("version"),
                permissions, steps, path), null);
        }
        catch (Exception ex) { return (null, "plugin manifest error: " + ex.Message); }
    }
    public static string? ValidatePermissions(string name,
        List<string> permissions, List<AgentStep> steps)
    {
        string? err = AgentPlanner.Validate(new AgentPlan(name, steps, "plugin-sandbox"));
        if (err != null) return $"plugin '{name}' invalid: {err}";
        foreach (var step in steps)
        {
            string tool = step.Tool.ToLowerInvariant();
            int level = AgentPlanner.LevelOf(tool);
            if (level > 0 && !permissions.Contains("tools"))
                return $"plugin '{name}' step '{tool}' needs 'tools' permission";
            if (tool == "open_url" && !permissions.Contains("network"))
                return $"plugin '{name}' step '{tool}' needs 'network' permission";
            if ((tool is "create_file" or "copy_file" or "move_file" or
                "rename_file" or "delete_file") && !permissions.Contains("file-write"))
                return $"plugin '{name}' step '{tool}' needs 'file-write' permission";
            if (tool.StartsWith("memory_") && !permissions.Contains("memory"))
                return $"plugin '{name}' step '{tool}' needs 'memory' permission";
            if (tool == "hologram_show" && !permissions.Contains("hologram"))
                return $"plugin '{name}' step '{tool}' needs 'hologram' permission";
        }
        return null;
    }
    public static List<SandboxPlugin> List(string? dir = null)
    {
        string pluginDir = Dir(dir);
        Directory.CreateDirectory(pluginDir);
        string sample = Path.Combine(pluginDir, "security-checkup.json");
        if (!File.Exists(sample))
            new PluginStore(pluginDir).EnsureSamples();
        var list = new List<SandboxPlugin>();
        foreach (string file in Directory.GetFiles(pluginDir, "*.json").OrderBy(f => f))
        {
            var (plugin, _) = LoadFile(file);
            if (plugin != null) list.Add(plugin);
        }
        return list;
    }
    public static SandboxPlugin? Find(string name, string? dir = null) =>
        List(dir).FirstOrDefault(p =>
            p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            p.Name.Replace('-', ' ').Equals(name, StringComparison.OrdinalIgnoreCase));
    public static async Task<string> RunIsolatedAsync(SandboxPlugin plugin,
        CancellationToken ct)
    {
        string exe = Environment.ProcessPath ?? "JarvisNew.exe";
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(plugin.Path) ?? JarvisCore.DataDir,
        };
        psi.ArgumentList.Add("--plugin-sandbox");
        psi.ArgumentList.Add(plugin.Path);
        // Child gets no inherited secret-looking environment values from us.
        foreach (string key in psi.Environment.Keys.ToList())
            if (Regex.IsMatch(key, @"(?i)(key|token|secret|password|credential)"))
                psi.Environment.Remove(key);
        using var proc = Process.Start(psi) ??
            throw new InvalidOperationException("plugin sandbox did not start");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            string output = await proc.StandardOutput.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
            if (output.Length > 8000) output = output[..8000] + "\n[truncated]";
            return output.Trim().Length > 0 ? output.Trim()
                : $"Plugin '{plugin.Name}' finished with no output, Sir.";
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            return $"Plugin '{plugin.Name}' stopped, Sir: sandbox timeout 30 seconds.";
        }
    }
    // Child-process entry: --plugin-sandbox <manifest>. Runs only the
    // manifest steps through the normal policy executor (level-2 steps
    // have no approver here, so they are denied inside the sandbox).
    public static int RunChild(string manifestPath)
    {
        var (plugin, error) = LoadFile(manifestPath);
        if (plugin == null)
        {
            Console.WriteLine("Plugin refused: " + error);
            return 1;
        }
        var runner = new AgentRunner(
            new ToolExecutor(approver: null), new MemoryStore(), new TaskStore());
        string result = runner.RunAsync(
            new AgentPlan(plugin.Name, plugin.Steps, "plugin-sandbox"))
            .GetAwaiter().GetResult();
        Console.WriteLine(result);
        return result.Contains("stopped") || result.Contains("refused") ? 1 : 0;
    }
}

// ---------------- 7) Multi-agent (parallel safe subtasks) ----------------
public sealed record Subtask(string Title, AgentPlan Plan);
public static class MultiAgent
{
    public static List<Subtask> Split(string task)
    {
        string t = task.Trim();
        var parts = Regex.Split(t, @"(?i)\s+(?:and then|then|and|\+|;)\s+")
            .Select(p => p.Trim()).Where(p => p.Length > 2).Take(4).ToList();
        if (parts.Count == 0) parts.Add(t);
        var subtasks = new List<Subtask>();
        foreach (string part in parts)
        {
            var plan = AgentPlanner.LocalPlan(part) ??
                AgentPlanner.LocalPlan("agent " + part);
            if (plan != null)
                subtasks.Add(new Subtask(part, plan));
        }
        if (subtasks.Count == 0)
        {
            // Safe research-style split: memory + chats + system in parallel.
            subtasks.Add(new Subtask("memory search", new AgentPlan("memory search",
                new() { new("memory_search", new() { ["query"] = t }) }, "multi-agent")));
            subtasks.Add(new Subtask("chat search", new AgentPlan("chat search",
                new() { new("chat_search", new() { ["query"] = t }) }, "multi-agent")));
            subtasks.Add(new Subtask("system check", AgentPlanner.SystemCheckup()));
        }
        return subtasks.Take(4).ToList();
    }
    public static bool NeedsApproval(List<Subtask> subtasks) =>
        subtasks.Any(s => s.Plan.Steps.Any(step => AgentPlanner.LevelOf(step.Tool) >= 1));
    public static async Task<string> RunAsync(string task,
        Func<ApprovalRequest, Task<bool>> approver,
        Action<string>? progress, CancellationToken ct)
    {
        var subtasks = Split(task);
        if (NeedsApproval(subtasks))
        {
            string summary = string.Join("; ", subtasks.Select(s =>
                s.Title + " [" + string.Join(",", s.Plan.Steps.Select(x => x.Tool)) + "]"));
            bool ok = await ApprovalGate.AskAsync(approver,
                new ApprovalRequest("multi_agent", 2,
                    $"Run {subtasks.Count} parallel agents: {summary}", task),
                TimeSpan.FromSeconds(60));
            if (!ok) return "Multi-agent cancelled, Sir. Nothing ran.";
        }
        progress?.Invoke($"Multi-agent: {subtasks.Count} agents working in parallel, Sir…");
        var tasks = subtasks.Select(async (sub, index) =>
        {
            progress?.Invoke($"Agent {index + 1}/{subtasks.Count} started: {sub.Title}");
            var runner = new AgentRunner(
                new ToolExecutor(approver: approver), new MemoryStore(), new TaskStore())
            {
                Progress = msg => progress?.Invoke($"Agent {index + 1}: {msg}")
            };
            string result = await runner.RunAsync(sub.Plan, ct);
            progress?.Invoke($"Agent {index + 1}/{subtasks.Count} done: {sub.Title}");
            return $"Agent {index + 1} ({sub.Title}):\n{result}";
        }).ToArray();
        try
        {
            string[] results = await Task.WhenAll(tasks);
            return $"Multi-agent done, Sir ({subtasks.Count} agents).\n\n" +
                   string.Join("\n\n", results);
        }
        catch (OperationCanceledException)
        {
            return "Multi-agent cancelled, Sir.";
        }
    }
}

// ---------------- 9) Faster brain: routing + cache + streaming ----------------
public static class BrainSpeed
{
    public static bool IsComplex(string q)
    {
        string t = q.ToLowerInvariant();
        return q.Length > 180 ||
            Regex.IsMatch(t, @"\b(compare|analyse|analyze|research|design|architecture|debug|optimise|optimize|plan|strategy|explain in detail|write code|fix code|essay|report)\b") ||
            t.Count(c => c == '?') > 1;
    }
    // Returns "Gemini" as the legacy name for the selected cloud provider.
    public static string Route(string q, V42Settings settings, bool hasCloudKey)
    {
        string mode = settings.BrainMode.Trim().ToLowerInvariant();
        if (mode == "offline") return "Offline";
        if (mode == "ollama") return "Ollama";
        if (mode is "gemini" or "cloud") return hasCloudKey ? "Gemini" : "Ollama";
        // Auto: simple -> local Ollama/offline first (fast, private),
        // complex -> selected cloud provider when a key exists.
        if (IsComplex(q) && hasCloudKey) return "Gemini";
        return "Ollama";
    }
    static string CachePath(string? dir) =>
        Path.Combine(dir ?? JarvisCore.DataDir, "answer-cache.json");
    static string Key(string q, string model) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            model + "|" + Regex.Replace(q.Trim().ToLowerInvariant(), @"\s+", " "))));
    public static bool Cacheable(string q) =>
        q.Length is >= 8 and <= 300 &&
        !ChatPanelPolicy.IsSensitiveText(q) &&
        !Regex.IsMatch(q, @"(?i)\b(password|api key|token|secret|otp|today|now|latest|news|weather|price|time|date|battery)\b") &&
        !Router.IsCommandLike(q);
    public static string? CacheGet(string q, string model, string? dir = null)
    {
        try
        {
            if (!File.Exists(CachePath(dir))) return null;
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(CachePath(dir))) ?? new();
            return map.TryGetValue(Key(q, model), out string? value) ? value : null;
        }
        catch { return null; }
    }
    public static void CachePut(string q, string model, string answer, string? dir = null)
    {
        try
        {
            if (!Cacheable(q) || answer.Length is < 10 or > 6000) return;
            Directory.CreateDirectory(dir ?? JarvisCore.DataDir);
            var map = File.Exists(CachePath(dir))
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(
                    File.ReadAllText(CachePath(dir))) ?? new()
                : new Dictionary<string, string>();
            map[Key(q, model)] = answer;
            while (map.Count > 200) map.Remove(map.Keys.First());
            File.WriteAllText(CachePath(dir), JsonSerializer.Serialize(map));
        }
        catch { }
    }
    public static int CacheClear(string? dir = null)
    {
        try
        {
            if (!File.Exists(CachePath(dir))) return 0;
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(CachePath(dir))) ?? new();
            File.Delete(CachePath(dir));
            return map.Count;
        }
        catch { return 0; }
    }
    // Word-chunk streaming for UI: yields growing text so the chat bubble
    // fills progressively even when a provider returns one block.
    public static IEnumerable<string> Chunks(string text, int wordsPerChunk = 6)
    {
        var words = Regex.Matches(text, @"\S+\s*").Select(m => m.Value).ToList();
        var sb = new StringBuilder();
        for (int i = 0; i < words.Count; i++)
        {
            sb.Append(words[i]);
            if ((i + 1) % wordsPerChunk == 0 || i == words.Count - 1)
                yield return sb.ToString();
        }
        if (words.Count == 0) yield return text;
    }
}

// ---------------- 5) Dictation anywhere helpers ----------------
public static class Dictation
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint type; public InputUnion u; }
    [StructLayout(LayoutKind.Explicit)]
    struct InputUnion { [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT
    {
        public ushort wVk; public ushort wScan; public uint dwFlags;
        public uint time; public IntPtr extra;
    }
    public static (IntPtr hwnd, string title) Foreground()
    {
        IntPtr h = GetForegroundWindow();
        var sb = new StringBuilder(256);
        if (h != IntPtr.Zero) GetWindowText(h, sb, 256);
        return (h, sb.ToString().Trim());
    }
    public static bool Restore(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && SetForegroundWindow(hwnd);
    public static void Paste()
    {
        // Ctrl+V into the restored focused app (clipboard set by caller).
        var inputs = new[]
        {
            new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = 0x11 } } },
            new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = 0x56 } } },
            new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = 0x56, dwFlags = 0x0002 } } },
            new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = 0x11, dwFlags = 0x0002 } } },
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }
    public static string Clean(string heard) => DictationPlus.Clean(heard);
}

// ---------------- Command router for features 1-9 ----------------
public static class Assistant9
{
    static async Task<bool> Approve(Func<ApprovalRequest, Task<bool>> approver,
        string tool, string summary, string target) =>
        await ApprovalGate.AskAsync(approver,
            new ApprovalRequest(tool, 2, summary, target), TimeSpan.FromSeconds(60));

    public static async Task<(string tag, string reply)?> TryHandleAsync(
        string q, Func<ApprovalRequest, Task<bool>> approver,
        Func<string, Task<(string reply, string brain)>> brainAsk,
        Action<string>? progress = null, CancellationToken ct = default)
    {
        string t = q.Trim();
        string low = t.ToLowerInvariant().TrimEnd('.', '!', '?').Trim();
        var settings = V42Settings.Load();

        // 2) Self-learning feedback / insights
        if (low is "good answer" or "good reply" or "that was good" or "bhalo answer")
        {
            new SelfLearningStore().Feedback(true);
            return ("Learn", "Thank you, Sir. Feedback saved. I will keep this style.");
        }
        if (low is "bad answer" or "bad reply" or "that was bad" or "wrong answer")
        {
            new SelfLearningStore().Feedback(false);
            return ("Learn", "Sorry, Sir. Feedback saved — I will answer shorter and clearer. " +
                             "Tell me the correct thing and I will remember it.");
        }
        if (low is "answer shorter" or "short answer please" or "choto kore bolo")
        {
            new SelfLearningStore().SetStyle("shorter");
            return ("Learn", "Ok, Sir. Shorter answers from now.");
        }
        if (low is "answer detailed" or "detailed answer please" or "details e bolo")
        {
            new SelfLearningStore().SetStyle("detailed");
            return ("Learn", "Ok, Sir. More detailed answers from now.");
        }
        if (low is "learning" or "self learning" or "what have you learned" or
            "profile insights" or "my habits")
            return ("Learn", new SelfLearningStore().InsightsText());
        if (low is "learning on" or "self learning on")
        {
            settings.SelfLearning = true; settings.Save();
            return ("Learn", "Self-learning ON, Sir. I learn topic/category counts only — " +
                             "never passwords, keys or full sentences. Say 'learning' to see, 'forget learning' to clear.");
        }
        if (low is "learning off" or "self learning off")
        {
            settings.SelfLearning = false; settings.Save();
            return ("Learn", "Self-learning OFF, Sir.");
        }
        if (low is "forget learning" or "clear learning" or "delete learning")
        {
            if (!await Approve(approver, "learning_forget",
                    "Delete all self-learning counts and preferences", "JarvisNew learning"))
                return ("Learn", "Cancelled, Sir. Learning kept.");
            new SelfLearningStore().ForgetAll();
            return ("Learn", "Forgot all learning, Sir.");
        }

        // 9) Faster brain commands
        if (low is "brain speed" or "model picker" or "list models" or "brain models")
        {
            var brain = BrainSettings.Load();
            string route = BrainSpeed.Route("explain in detail", settings, brain.HasKey);
            return ("Brain",
                $"Brain mode: {settings.BrainMode}, Sir. Provider: {brain.Selected.Display}, " +
                $"model {brain.ModelFor(brain.Provider)} ({(brain.HasKey ? "key saved" : "no key")}). " +
                $"Keys saved: {(brain.SavedProviderIds().Count == 0 ? "none" : string.Join(", ", brain.SavedProviderIds()))}. " +
                $"Ollama model: {brain.OllamaModel}. {AiVision.CapabilityText(brain)}. " +
                $"Complex questions route to {(route == "Gemini" ? brain.Selected.Display : route)}; simple stay local/offline first. " +
                $"Answer cache {(settings.AnswerCache ? "ON" : "OFF")}, streaming {(settings.Streaming ? "ON" : "OFF")}. " +
                "Say 'brain mode auto/cloud/ollama/offline', 'set provider openai', 'set model gpt-4o-mini', " +
                "'set ollama model llama3.1:8b', 'clear answer cache'. Keys only in Settings, never chat.");
        }
        var modeM = Regex.Match(low, @"^brain mode (auto|cloud|gemini|ollama|offline)$");
        if (modeM.Success)
        {
            settings.BrainMode = char.ToUpperInvariant(modeM.Groups[1].Value[0]) +
                                 modeM.Groups[1].Value[1..];
            settings.Save();
            return ("Brain", $"Brain mode {settings.BrainMode}, Sir.");
        }
        var ollamaModelM = Regex.Match(t, @"(?i)^set ollama model\s+(\S+)$");
        if (ollamaModelM.Success)
        {
            var brain = BrainSettings.Load();
            brain.OllamaModel = ollamaModelM.Groups[1].Value;
            brain.Save(null);
            return ("Brain", $"Ollama model set to {brain.OllamaModel}, Sir. " +
                             "If it is not downloaded, Ollama will say so — I never pull models without you.");
        }
        var geminiModelM = Regex.Match(t, @"(?i)^set gemini model\s+(\S+)$");
        if (geminiModelM.Success)
        {
            var brain = BrainSettings.Load();
            brain.GeminiModel = geminiModelM.Groups[1].Value;
            brain.Save(null);
            return ("Brain", $"Gemini model set to {brain.GeminiModel}, Sir.");
        }
        var provM = Regex.Match(low,
            @"^set provider (gemini|openai|claude|groq|openrouter|deepseek|mistral|custom)$");
        if (provM.Success)
        {
            var brain = BrainSettings.Load();
            brain.Provider = provM.Groups[1].Value;
            brain.Save(null);
            return ("Brain",
                $"Provider set to {brain.Selected.Display}, model {brain.ModelFor(brain.Provider)}, Sir. " +
                (brain.HasKey ? "Key already saved for it."
                              : "No key saved for it yet — paste in Settings only, never chat. " +
                                "Ollama/offline fallback meanwhile."));
        }
        var modelM = Regex.Match(t, @"(?i)^set model\s+(\S+)$");
        if (modelM.Success)
        {
            var brain = BrainSettings.Load();
            brain.SetModel(brain.Provider, modelM.Groups[1].Value);
            brain.Save(null);
            return ("Brain",
                $"{brain.Selected.Display} model set to {brain.ModelFor(brain.Provider)}, Sir.");
        }
        if (low is "clear answer cache" or "clear cache")
        {
            int n = BrainSpeed.CacheClear();
            return ("Brain", $"Answer cache cleared, Sir ({n} answers).");
        }

        // 1) MCP
        if (low is "mcp" or "mcp status" or "mcp servers" or "list mcp" or "list mcp servers")
            return ("MCP", McpConfig.StatusText(settings));
        var mcpToolsM = Regex.Match(low, @"^mcp tools\s+([a-z0-9_-]+)$");
        if (mcpToolsM.Success)
        {
            if (!settings.McpEnabled) return ("MCP", "MCP is off in Settings, Sir.");
            string name = mcpToolsM.Groups[1].Value;
            var cfg = McpConfig.Servers(settings).FirstOrDefault(s =>
                s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (cfg == null) return ("MCP", $"MCP server '{name}' not in config, Sir. Say 'mcp status'.");
            if (!cfg.Enabled) return ("MCP", $"MCP server '{name}' is disabled in config, Sir.");
            if (!await Approve(approver, "mcp_start",
                    $"Start MCP server '{cfg.Name}': {cfg.Command} {string.Join(" ", cfg.Args)}",
                    cfg.Name))
                return ("MCP", "Denied, Sir. MCP server start kori nai.");
            try
            {
                using var client = new McpClient(cfg);
                await client.StartAsync(ct);
                var tools = await client.ListToolsAsync(ct);
                return ("MCP", tools.Count == 0
                    ? $"MCP server '{cfg.Name}' has no tools, Sir."
                    : $"MCP tools on '{cfg.Name}', Sir:\n" + string.Join("\n",
                        tools.Select(x => $"- {x.Name}: {x.Description}")) +
                      $"\nSay 'mcp call {cfg.Name} <tool> {{json}}'.");
            }
            catch (Exception ex) { return ("MCP", $"MCP '{cfg.Name}' failed, Sir: {ex.Message}"); }
        }
        var mcpCallM = Regex.Match(t, @"(?i)^mcp call\s+([a-z0-9_-]+)\s+([a-z0-9_-]+)(?:\s+(\{.*\}))?$",
            RegexOptions.Singleline);
        if (mcpCallM.Success)
        {
            if (!settings.McpEnabled) return ("MCP", "MCP is off in Settings, Sir.");
            string name = mcpCallM.Groups[1].Value;
            string tool = mcpCallM.Groups[2].Value;
            string argsJson = mcpCallM.Groups[3].Success ? mcpCallM.Groups[3].Value : "{}";
            JsonElement args;
            try { args = JsonDocument.Parse(argsJson).RootElement.Clone(); }
            catch { return ("MCP", "MCP arguments must be JSON, Sir. Example: mcp call time get_current_time"); }
            var cfg = McpConfig.Servers(settings).FirstOrDefault(s =>
                s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (cfg == null || !cfg.Enabled)
                return ("MCP", $"MCP server '{name}' not found/enabled, Sir. Say 'mcp status'.");
            if (!await Approve(approver, "mcp_call",
                    $"Start MCP '{cfg.Name}' ({cfg.Command} {string.Join(" ", cfg.Args)}) and call tool '{tool}' with FULL args:\n{SecretRedactor.Redact(argsJson)}",
                    cfg.Name + "/" + tool))
                return ("MCP", "Denied, Sir. MCP call kori nai.");
            try
            {
                using var client = new McpClient(cfg);
                await client.StartAsync(ct);
                var tools = await client.ListToolsAsync(ct);
                if (!tools.Any(x => x.Name.Equals(tool, StringComparison.OrdinalIgnoreCase)))
                    return ("MCP", $"Tool '{tool}' not on MCP server '{cfg.Name}', Sir. " +
                                   "Tools: " + string.Join(", ", tools.Select(x => x.Name)));
                string result = await client.CallToolAsync(tool, args, ct);
                return ("MCP", result);
            }
            catch (Exception ex) { return ("MCP", $"MCP call failed, Sir: {ex.Message}"); }
        }

        // 3) Skills store
        if (low is "skills store" or "skill store" or "store skills" or "skill catalog")
            return ("Skills", SkillsStore9.CatalogText());
        var installGithubM = Regex.Match(t,
            @"(?i)^install skill from github\s+(.+)$");
        if (installGithubM.Success)
        {
            progress?.Invoke("Downloading skill from GitHub, Sir…");
            var (skill, error) = await SkillsStore9.FetchGithubAsync(
                installGithubM.Groups[1].Value.Trim(), ct);
            if (skill == null) return ("Skills", "Skill import refused, Sir: " + error);
            if (!await Approve(approver, "skill_install_github",
                    $"Install + enable GitHub skill '{skill.Name}' ({skill.Description}) " +
                    $"steps: {string.Join(",", skill.Steps.Select(s => s.Tool))}",
                    skill.Source))
                return ("Skills", "Denied, Sir. Skill install kori nai.");
            SkillsStore9.Install(skill, enabled: true);
            return ("Skills", $"Installed + enabled skill '{skill.Name}', Sir. Say '{skill.Trigger}'.");
        }
        var installM = Regex.Match(low, @"^install skill\s+([a-z0-9_-]+)$");
        if (installM.Success)
        {
            string name = installM.Groups[1].Value;
            var skill = SkillsStore9.Catalog.FirstOrDefault(s => s.Name == name);
            if (skill == null)
                return ("Skills", $"Skill '{name}' not in store, Sir. Say 'skills store'.");
            if (!await Approve(approver, "skill_install",
                    $"Install + enable skill '{skill.Name}': {skill.Description} " +
                    $"steps: {string.Join(",", skill.Steps.Select(s => s.Tool))}",
                    skill.Name))
                return ("Skills", "Denied, Sir. Skill install kori nai.");
            SkillsStore9.Install(skill, enabled: true);
            return ("Skills", $"Installed + enabled '{skill.Name}', Sir. Say '{skill.Trigger}'.");
        }
        var enableM = Regex.Match(low, @"^(enable|disable) skill\s+([a-z0-9_-]+)$");
        if (enableM.Success)
        {
            bool enable = enableM.Groups[1].Value == "enable";
            string name = enableM.Groups[2].Value;
            if (enable && !await Approve(approver, "skill_enable",
                    $"Enable installed skill '{name}'", name))
                return ("Skills", "Denied, Sir. Skill enable kori nai.");
            return ("Skills", SkillsStore9.SetEnabled(name, enable)
                ? $"Skill '{name}' {(enable ? "enabled" : "disabled")}, Sir."
                : $"Skill '{name}' is not installed, Sir. Say 'skills store'.");
        }

        // 4) Deep research
        var researchM = Regex.Match(t,
            @"(?i)^(?:deep research|research|deep search)\s+(?:on\s+|about\s+)?(.+)$");
        if (researchM.Success)
        {
            string topic = researchM.Groups[1].Value.Trim().TrimEnd('?', '.');
            string reply = await DeepResearch.RunAsync(topic, brainAsk, progress, ct);
            return ("Research", reply);
        }

        // 6) Screen context help (approval handled by MainWindow flow)
        if (low is "screen help" or "help me on screen" or "what should i click" or
            "screen context" or "explain my screen")
            return ("Screen", "__SCREEN_CONTEXT__");

        // 5) Dictation command (hotkey is Ctrl+Shift+D anywhere)
        if (low is "dictation" or "dictate" or "voice typing" or "dictation help")
            return ("Dictation",
                settings.DictationEnabled
                    ? "Dictation ready, Sir. In any app press Ctrl+Shift+D, speak, " +
                      "then Approve — I paste the text into that app. " +
                      "Text is transcribed locally by Whisper."
                    : "Dictation is off in Settings, Sir.");

        // 8) Plugin sandbox (list/run; Cyber handler also has list/run,
        // this router runs first and adds sandbox isolation)
        if (low is "list plugins" or "plugins" or "plugin sandbox")
        {
            var plugins = PluginSandbox.List();
            return ("Plugin", plugins.Count == 0
                ? "No valid plugins, Sir. Manifests live in " + PluginSandbox.Dir()
                : "Plugins (sandboxed), Sir: " + string.Join("; ", plugins.Select(p =>
                    $"{p.Name} v{p.Version} [{string.Join(",", p.Permissions)}] {p.Description}")) +
                  ". Say 'run plugin <name>'. Sandbox: isolated process, 30s timeout, " +
                  "no shell, permissions enforced, approval before launch.");
        }
        var pluginM = Regex.Match(low, @"^run plugin\s+(.+)$");
        if (pluginM.Success)
        {
            string name = pluginM.Groups[1].Value.Trim();
            var plugin = PluginSandbox.Find(name);
            if (plugin == null)
                return ("Plugin", $"Plugin '{name}' not found or invalid, Sir. Say 'list plugins'.");
            if (!await Approve(approver, "plugin_sandbox",
                    $"Run plugin '{plugin.Name}' in sandbox. Permissions: " +
                    $"{string.Join(",", plugin.Permissions)}. FULL steps+args:\n" +
                    SecretRedactor.Redact(string.Join("\n", plugin.Steps.Select(s =>
                        s.Tool + " " + JsonSerializer.Serialize(s.Args)))),
                    plugin.Path))
                return ("Plugin", "Denied, Sir. Plugin run kori nai.");
            progress?.Invoke($"Running plugin '{plugin.Name}' in sandbox, Sir…");
            return ("Plugin", await PluginSandbox.RunIsolatedAsync(plugin, ct));
        }

        // 7) Multi-agent
        var multiM = Regex.Match(t,
            @"(?i)^(?:multi agent|multi-agent|agents|parallel agents)[:\s]+(.+)$");
        if (multiM.Success)
        {
            string task = multiM.Groups[1].Value.Trim();
            string reply = await MultiAgent.RunAsync(task, approver, progress, ct);
            return ("MultiAgent", reply);
        }
        return null;
    }

    public static List<string> SelfTest()
    {
        var fails = new List<string>();
        void Check(string name, bool ok) { if (!ok) fails.Add(name); }
        string tmp = Path.Combine(Path.GetTempPath(),
            "jarvis-v42-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            // Settings roundtrip
            var s = new V42Settings(tmp)
            { SelfLearning = true, BrainMode = "Ollama", AnswerCache = false };
            s.Save();
            var s2 = V42Settings.Load(tmp);
            Check("v42-settings", s2.SelfLearning && s2.BrainMode == "Ollama" &&
                                  !s2.AnswerCache && s2.McpEnabled);
            // MCP config parse + shell refusal + samples
            var (servers, err) = McpConfig.Parse(V42Settings.DefaultMcpConfig);
            Check("mcp-config-samples", err == null && servers.Count == 2 &&
                  servers.Any(x => x.Name == "time") &&
                  servers.Any(x => x.Name == "filesystem"));
            var (_, shellErr) = McpConfig.Parse(
                "{\"mcpServers\":{\"bad\":{\"command\":\"powershell.exe\",\"args\":[\"-c\",\"x\"]}}}");
            Check("mcp-shell-refused", shellErr != null);
            Check("mcp-filesystem-guard",
                BuiltinMcpServer.GuardPathForTest(tmp, "ok.txt") &&
                !BuiltinMcpServer.GuardPathForTest(tmp, "..\\escape.txt"));
            // Self-learning opt-in counts + feedback + forget
            var learn = new SelfLearningStore(tmp);
            learn.Observe("show me a car and explain xss", force: true);
            learn.Observe("show me earth hologram", force: true);
            learn.Feedback(false);
            Check("learning-insights", learn.Top("category").Count > 0 &&
                  learn.GetPref("answer_style") == "shorter" &&
                  learn.InsightsText().Contains("counts only"));
            learn.ForgetAll();
            Check("learning-forget", learn.Top("category").Count == 0);
            // Skills store parse/install/enable + bad tool refusal
            var catalogSkill = SkillsStore9.Catalog[0];
            SkillsStore9.Install(catalogSkill, enabled: false, tmp);
            Check("skill-install-disabled", !SkillsStore9.IsEnabled(catalogSkill.Name, tmp));
            Check("skill-enable", SkillsStore9.SetEnabled(catalogSkill.Name, true, tmp) &&
                  SkillsStore9.IsEnabled(catalogSkill.Name, tmp));
            var (_, badSkillErr) = SkillsStore9.ParseSkillJson(
                "{\"name\":\"bad\",\"steps\":[{\"tool\":\"run_command\",\"args\":{}}]}", "test");
            Check("skill-shell-refused", badSkillErr != null);
            Check("skill-github-url",
                SkillsStore9.GithubRawUrl("owner/repo/skills/a.json") ==
                "https://raw.githubusercontent.com/owner/repo/main/skills/a.json" &&
                SkillsStore9.GithubRawUrl("https://evil.example/a.json") == null);
            // Deep research helpers
            Check("research-queries", DeepResearch.Queries("xss").Count == 4);
            Check("research-private-ip",
                DeepResearch.IsPrivateIp(IPAddress.Parse("192.168.1.5")) &&
                DeepResearch.IsPrivateIp(IPAddress.Parse("127.0.0.1")) &&
                !DeepResearch.IsPrivateIp(IPAddress.Parse("8.8.8.8")));
            string extract = DeepResearch.ExtractAnswer("xss defence", new()
            {
                new("Guide", "https://example.com/xss",
                    "XSS defence starts with output encoding for every user input value. " +
                    "A content security policy also reduces XSS impact in modern browsers.")
            });
            Check("research-citations", extract.Contains("[1]") &&
                  extract.Contains("Sources:"));
            // Plugin sandbox permissions
            Check("plugin-permission-gate",
                PluginSandbox.ValidatePermissions("p", new() { "read" },
                    new() { new("create_file", new()) }) != null &&
                PluginSandbox.ValidatePermissions("p",
                    new() { "tools", "file-write" },
                    new() { new("create_file", new()) }) == null);
            // Multi-agent split
            var subs = MultiAgent.Split("system checkup and list downloads");
            Check("multiagent-split", subs.Count >= 2);
            // Brain speed routing/cache/chunks
            var auto = new V42Settings(tmp) { BrainMode = "Auto" };
            Check("brain-route",
                BrainSpeed.Route("hi", auto, true) == "Ollama" &&
                BrainSpeed.Route("compare and design architecture in detail", auto, true) == "Gemini" &&
                BrainSpeed.Route("hi", new V42Settings(tmp) { BrainMode = "Offline" }, true) == "Offline");
            BrainSpeed.CachePut("what is gravity in simple words", "test-model",
                "Gravity pulls objects toward Earth.", tmp);
            Check("brain-cache",
                BrainSpeed.CacheGet("what is gravity in simple words", "test-model", tmp) != null &&
                !BrainSpeed.Cacheable("what is my password today"));
            Check("brain-stream-chunks",
                BrainSpeed.Chunks("one two three four five six seven").Count() == 2);
            Check("dictation-clean", Dictation.Clean("  hello   sir ") == "hello sir");
        }
        catch (Exception ex) { fails.Add("exception:" + ex.GetType().Name); }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        return fails;
    }
}
