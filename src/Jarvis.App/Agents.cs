using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Jarvis.App;

// Milestone 6 — agents + long-term memory.
// Memory: SQLite memory_facts (fact/category/source/created), local hash-vector
// (TF cosine over 256 hashed token dims) + keyword ranking. No cloud embedding;
// Ollama embeddings are NOT used (no embedding model guaranteed) — honest local.
// Agents: planner (brain JSON or local heuristic) -> validated plan (max 5 steps,
// registry tools + hologram/memory/chat only, shell/admin always refused) ->
// runner with per-step policy (L2 approval inside ToolExecutor), progress,
// cancel, task history + resume-after-restart (never auto-resume).
// Skills: JSON files in JarvisNew\skills, validated the same way, no shell.

public sealed class AgentSettings
{
    public bool MemoryEnabled { get; set; } = true;
    public bool AgentsEnabled { get; set; } = true;
    public bool AutoExtract { get; set; } = true;

    readonly string _dir;
    public AgentSettings(string? dir = null) => _dir = dir ?? JarvisCore.DataDir;
    string JsonPath => Path.Combine(_dir, "agent-settings.json");

    public static AgentSettings Load(string? dir = null)
    {
        var s = new AgentSettings(dir);
        try
        {
            if (File.Exists(s.JsonPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(s.JsonPath));
                bool? Get(string n) => doc.RootElement.TryGetProperty(n, out var v) &&
                    (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
                    ? v.GetBoolean() : null;
                if (Get("MemoryEnabled") is bool a) s.MemoryEnabled = a;
                if (Get("AgentsEnabled") is bool b) s.AgentsEnabled = b;
                if (Get("AutoExtract") is bool c) s.AutoExtract = c;
            }
        }
        catch { /* corrupt -> defaults */ }
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JsonPath, JsonSerializer.Serialize(
            new { MemoryEnabled, AgentsEnabled, AutoExtract },
            new JsonSerializerOptions { WriteIndented = true }));
    }
}

public sealed record MemoryFact(long Id, string Fact, string Category, string Source, string CreatedAt, double Score = 0);

public static class TextVector
{
    const int Dims = 256;
    static readonly HashSet<string> Stop = new()
    {
        "the","a","an","is","are","was","were","i","you","my","me","to","of","in","on","for",
        "and","or","it","that","this","what","who","when","where","how","do","does","did","sir",
        "jarvis","please","tell","about","with","at","by","from","be","am","have","has"
    };

    public static List<string> Tokens(string text) =>
        Regex.Matches(text.ToLowerInvariant(), @"[a-z0-9]+")
            .Select(m => m.Value)
            .Where(w => w.Length > 1 && !Stop.Contains(w))
            .ToList();

    // Hashed TF vector, L2-normalised. Deterministic, fully local.
    public static double[] Embed(string text)
    {
        var v = new double[Dims];
        foreach (string w in Tokens(text))
        {
            uint h = 2166136261;
            foreach (char ch in w) { h ^= ch; h *= 16777619; }
            v[h % Dims] += 1.0;
        }
        double norm = Math.Sqrt(v.Sum(x => x * x));
        if (norm > 0) for (int i = 0; i < Dims; i++) v[i] /= norm;
        return v;
    }

    public static double Cosine(double[] a, double[] b)
    {
        double s = 0;
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++) s += a[i] * b[i];
        return s;
    }

    // Vector cosine + exact keyword overlap boost.
    public static double Rank(string query, string text)
    {
        double cos = Cosine(Embed(query), Embed(text));
        var q = Tokens(query).ToHashSet();
        var t = Tokens(text).ToHashSet();
        double overlap = q.Count == 0 ? 0 : (double)q.Count(t.Contains) / q.Count;
        return cos + 0.5 * overlap;
    }
}

public sealed class MemoryStore
{
    readonly string _db;
    public MemoryStore(string? dbPath = null) => _db = dbPath ?? JarvisCore.DbPath;
    public string DbPath => _db;

    SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_db)!);
        var c = new SqliteConnection($"Data Source={_db}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS memory_facts(id INTEGER PRIMARY KEY, fact TEXT, confirmed INTEGER,
  created_at TEXT, expires_at TEXT, category TEXT, source TEXT);
CREATE TABLE IF NOT EXISTS messages(id INTEGER PRIMARY KEY, conversation_id INTEGER,
  role TEXT, text TEXT, created_at TEXT);
CREATE TABLE IF NOT EXISTS tasks(id INTEGER PRIMARY KEY, title TEXT, status TEXT,
  payload TEXT, created_at TEXT, updated_at TEXT, result TEXT);";
        cmd.ExecuteNonQuery();
        // Migrate older DBs that lack the new columns.
        EnsureColumn(c, "memory_facts", "category", "TEXT");
        EnsureColumn(c, "memory_facts", "source", "TEXT");
        EnsureColumn(c, "tasks", "updated_at", "TEXT");
        EnsureColumn(c, "tasks", "result", "TEXT");
        return c;
    }

    static void EnsureColumn(SqliteConnection c, string table, string col, string type)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var r = cmd.ExecuteReader();
        bool has = false;
        while (r.Read()) if (r.GetString(1) == col) has = true;
        r.Close();
        if (!has)
        {
            using var alter = c.CreateCommand();
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {col} {type}";
            alter.ExecuteNonQuery();
        }
    }

    public static string Categorize(string fact)
    {
        string t = fact.ToLowerInvariant();
        if (t.Contains("name is") || t.Contains("call me")) return "identity";
        if (Regex.IsMatch(t, @"\b(likes?|loves?|prefers?|hates?|favourite|favorite)\b")) return "preference";
        if (Regex.IsMatch(t, @"\b(work|job|study|studying|learn|learning|exam|course|college|school)\b")) return "work-study";
        if (Regex.IsMatch(t, @"\b(live|lives|from|city|home)\b")) return "location";
        if (Regex.IsMatch(t, @"\b(birthday|age|born)\b")) return "identity";
        return "general";
    }

    // Returns id; exact-duplicate facts are not stored twice.
    public long Remember(string fact, string? category = null, string source = "user")
    {
        fact = fact.Trim().TrimEnd('.');
        if (fact.Length == 0) return -1;
        if (SecretRedactor.ContainsSecret(fact)) return -2; // H7: never store secrets
        if (fact.Length > 300) fact = fact[..300];
        using var c = Open();
        using (var dup = c.CreateCommand())
        {
            dup.CommandText = "SELECT id FROM memory_facts WHERE lower(fact)=lower($f) LIMIT 1";
            dup.Parameters.AddWithValue("$f", fact);
            if (dup.ExecuteScalar() is long existing) return existing;
        }
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"INSERT INTO memory_facts(fact,confirmed,created_at,category,source)
            VALUES($f,1,$d,$c,$s); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$f", fact);
        cmd.Parameters.AddWithValue("$d", DateTimeOffset.Now.ToString("o"));
        cmd.Parameters.AddWithValue("$c", category ?? Categorize(fact));
        cmd.Parameters.AddWithValue("$s", source);
        long id = Convert.ToInt64(cmd.ExecuteScalar());
        _cardCacheAt = DateTime.MinValue;
        return id;
    }

    static MemoryFact ReadFact(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1),
        r.IsDBNull(2) ? "general" : r.GetString(2),
        r.IsDBNull(3) ? "user" : r.GetString(3),
        r.IsDBNull(4) ? "" : r.GetString(4));

    public List<MemoryFact> List(int n = 20)
    {
        var list = new List<MemoryFact>();
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id,fact,category,source,created_at FROM memory_facts ORDER BY id DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$n", n);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(ReadFact(r));
        }
        catch { }
        return list;
    }

    public int Count()
    {
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM memory_facts";
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
        catch { return 0; }
    }

    // Ranked retrieval: local hash-vector cosine + keyword overlap.
    public List<MemoryFact> Search(string query, int n = 5)
    {
        var all = List(500);
        return all
            .Select(f => f with { Score = TextVector.Rank(query, f.Fact + " " + f.Category) })
            .Where(f => f.Score > 0.05)
            .OrderByDescending(f => f.Score)
            .Take(n)
            .ToList();
    }

    // H8: count first so caller can approval-gate multi-delete.
    public int CountForgetMatches(string match)
    {
        match = match.Trim();
        if (match.Length == 0) return 0;
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"SELECT COUNT(*) FROM memory_facts
            WHERE lower(fact) LIKE '%' || lower($m) || '%' ESCAPE '\'";
        cmd.Parameters.AddWithValue("$m", LikeEscape.Escape(match));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
    // Forget facts matching text (substring, case-insensitive). Returns count.
    public int Forget(string match)
    {
        match = match.Trim();
        if (match.Length == 0) return 0;
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"DELETE FROM memory_facts
            WHERE lower(fact) LIKE '%' || lower($m) || '%' ESCAPE '\'";
        cmd.Parameters.AddWithValue("$m", LikeEscape.Escape(match));
        int n = cmd.ExecuteNonQuery();
        _cardCacheAt = DateTime.MinValue;
        return n;
    }

    public int ForgetAll()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM memory_facts";
        int n = cmd.ExecuteNonQuery();
        _cardCacheAt = DateTime.MinValue;
        return n;
    }

    public string ExportText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Jarvis memory export — " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        sb.AppendLine();
        foreach (var f in List(1000).AsEnumerable().Reverse())
            sb.AppendLine($"- [{f.Category}] {f.Fact}  (source: {f.Source}, {f.CreatedAt[..Math.Min(10, f.CreatedAt.Length)]})");
        if (Count() == 0) sb.AppendLine("(no memories saved)");
        return sb.ToString();
    }

    // Export to a folder, never overwrite. Returns path.
    public string ExportTo(string folder)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"jarvis-memory-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        File.WriteAllText(path, ExportText());
        return path;
    }

    // ---- Chat search / today summary (local extract) ----
    public List<(string role, string text, string when)> SearchChats(string query, int n = 8)
    {
        var list = new List<(string, string, string)>();
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"SELECT role,text,created_at FROM messages
                WHERE lower(text) LIKE '%' || lower($q) || '%' ESCAPE '\' ORDER BY id DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$q", LikeEscape.Escape(query.Trim()));
            cmd.Parameters.AddWithValue("$n", n);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2)));
        }
        catch { }
        list.Reverse();
        return list;
    }

    public List<(string role, string text)> TodayChats()
    {
        var list = new List<(string, string)>();
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT role,text,created_at FROM messages ORDER BY id DESC LIMIT 200";
            using var r = cmd.ExecuteReader();
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            while (r.Read())
            {
                string when = r.IsDBNull(2) ? "" : r.GetString(2);
                // created_at is local-offset ISO; compare local date prefix.
                if (when.StartsWith(today)) list.Add((r.GetString(0), r.GetString(1)));
            }
        }
        catch { }
        list.Reverse();
        return list;
    }

    public string SummariseTodayLocal()
    {
        var chats = TodayChats();
        if (chats.Count == 0) return "No chats today yet, Sir.";
        var userQs = chats.Where(x => x.role == "user").Select(x => x.text).ToList();
        var words = chats.SelectMany(x => TextVector.Tokens(x.text))
            .GroupBy(w => w).OrderByDescending(g => g.Count()).Take(6).Select(g => g.Key);
        string topics = string.Join(", ", words);
        string last = userQs.Count > 0 ? userQs[^1] : "";
        if (last.Length > 90) last = last[..90] + "…";
        return $"Today, Sir: {chats.Count} messages ({userQs.Count} from you). " +
               $"Main topics: {topics}. Last you asked: \"{last}\"";
    }

    // Memory-card info, cached 5s for the draw loop.
    static (int count, string recent) _cardCache;
    static DateTime _cardCacheAt = DateTime.MinValue;
    public static (int count, string recent) CardInfo()
    {
        if ((DateTime.Now - _cardCacheAt).TotalSeconds < 5) return _cardCache;
        _cardCacheAt = DateTime.Now;
        try
        {
            var store = new MemoryStore();
            var recent = store.List(1);
            _cardCache = (store.Count(), recent.Count > 0 ? recent[0].Fact : "");
        }
        catch { _cardCache = (0, ""); }
        return _cardCache;
    }
}

// Auto-extract clear personal facts from normal chat. Conservative patterns
// only; returns the fact to save, or null. Never extracts secrets.
public static class MemoryExtract
{
    public static string? TryExtract(string q)
    {
        string raw = q.Trim().TrimEnd('.', '!', '?');
        string t = raw.ToLowerInvariant();
        if (Regex.IsMatch(t, @"(key|password|token|secret|otp|pin)\b")) return null;
        var m = Regex.Match(raw, @"^(?:my name is|i am called|call me)\s+(.+)$", RegexOptions.IgnoreCase);
        if (m.Success) return "Sir's name is " + m.Groups[1].Value.Trim();
        m = Regex.Match(raw, @"^i live in\s+(.+)$", RegexOptions.IgnoreCase);
        if (m.Success) return "Sir lives in " + m.Groups[1].Value.Trim();
        m = Regex.Match(raw, @"^i (?:work as|am a|am an)\s+(.+)$", RegexOptions.IgnoreCase);
        if (m.Success && m.Groups[1].Value.Length <= 60) return "Sir is a " + m.Groups[1].Value.Trim();
        m = Regex.Match(raw, @"^i (like|love|prefer|hate)\s+(.+)$", RegexOptions.IgnoreCase);
        if (m.Success && m.Groups[2].Value.Length <= 80)
            return $"Sir {m.Groups[1].Value.ToLowerInvariant()}s {m.Groups[2].Value.Trim()}";
        m = Regex.Match(raw, @"^my favou?rite\s+(.+?)\s+is\s+(.+)$", RegexOptions.IgnoreCase);
        if (m.Success) return $"Sir's favourite {m.Groups[1].Value.Trim()} is {m.Groups[2].Value.Trim()}";
        m = Regex.Match(raw, @"^i am (?:studying|learning)\s+(.+)$", RegexOptions.IgnoreCase);
        if (m.Success) return "Sir is learning " + m.Groups[1].Value.Trim();
        return null;
    }
}

// ---------------- Agents ----------------

public sealed record AgentStep(string Tool, Dictionary<string, string> Args, string Note = "");
public sealed record AgentPlan(string Title, List<AgentStep> Steps, string Source);

public static class AgentPlanner
{
    public const int MaxSteps = 5;
    // Non-registry step kinds the runner understands.
    public static readonly HashSet<string> SpecialSteps = new()
        { "hologram_show", "memory_remember", "memory_search", "chat_search" };

    public static bool IsAllowedTool(string tool) =>
        SpecialSteps.Contains(tool) ||
        (ToolRegistry.All.TryGetValue(tool, out var def) && def.Level < 3);

    public static int LevelOf(string tool) =>
        SpecialSteps.Contains(tool) ? (tool == "memory_remember" ? 1 : 0)
        : ToolRegistry.All.TryGetValue(tool, out var d) ? d.Level : 3;

    // Validate a plan: 1..5 steps, every tool allowed, args are plain strings,
    // internal flags stripped. Returns error text or null when valid.
    public static string? Validate(AgentPlan plan)
    {
        if (plan.Steps.Count == 0) return "plan has no steps";
        if (plan.Steps.Count > MaxSteps) return $"plan has {plan.Steps.Count} steps (max {MaxSteps})";
        foreach (var step in plan.Steps)
        {
            string tool = step.Tool.Trim().ToLowerInvariant();
            if (!IsAllowedTool(tool))
                return $"'{tool}' is not an allowed agent tool (shell/admin/unknown are blocked)";
            step.Args.Remove("dryRun");
            foreach (var kv in step.Args)
                if (kv.Value.Length > 500) return $"argument '{kv.Key}' is too long";
        }
        return null;
    }

    // Parse brain JSON: {"title":"...","steps":[{"tool":"...","args":{...}}]}
    public static AgentPlan? ParsePlanJson(string reply, string fallbackTitle, out string? error)
    {
        error = null;
        string s = reply.Trim();
        if (s.StartsWith("```"))
            s = Regex.Replace(s, @"^```(?:json)?\s*|\s*```$", "", RegexOptions.IgnoreCase).Trim();
        int start = s.IndexOf('{'), end = s.LastIndexOf('}');
        if (start < 0 || end <= start) { error = "no JSON plan in brain reply"; return null; }
        s = s[start..(end + 1)];
        try
        {
            using var doc = JsonDocument.Parse(s);
            var root = doc.RootElement;
            string title = root.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString() ?? fallbackTitle : fallbackTitle;
            if (!root.TryGetProperty("steps", out var stepsEl) || stepsEl.ValueKind != JsonValueKind.Array)
            { error = "plan JSON has no steps array"; return null; }
            var steps = new List<AgentStep>();
            foreach (var el in stepsEl.EnumerateArray())
            {
                if (!el.TryGetProperty("tool", out var toolEl) || toolEl.ValueKind != JsonValueKind.String)
                { error = "a step has no tool"; return null; }
                string tool = toolEl.GetString()!.Trim().ToLowerInvariant();
                var args = new Dictionary<string, string>();
                if (el.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object)
                    foreach (var p in argsEl.EnumerateObject())
                        args[p.Name] = p.Value.ValueKind == JsonValueKind.String
                            ? p.Value.GetString() ?? "" : p.Value.ToString();
                string note = el.TryGetProperty("note", out var nEl) && nEl.ValueKind == JsonValueKind.String
                    ? nEl.GetString() ?? "" : "";
                steps.Add(new AgentStep(tool, args, note));
            }
            var plan = new AgentPlan(title, steps, "brain");
            error = Validate(plan);
            return error == null ? plan : null;
        }
        catch (Exception ex) { error = "plan JSON parse failed: " + ex.Message; return null; }
    }

    static AgentStep S(string tool, params (string, string)[] kv) =>
        new(tool, kv.ToDictionary(x => x.Item1, x => x.Item2));

    // Built-in routines (also used as local planner fallbacks).
    public static AgentPlan MorningBriefing() => new("Morning briefing", new()
    {
        S("system_status"), S("list_reminders"),
        S("memory_search", ("query", "today preference study work")),
        S("disk_space"),
    }, "routine");

    public static AgentPlan SystemCheckup() => new("System checkup", new()
    {
        S("system_status"), S("disk_space"), S("top_processes"), S("network_status"),
    }, "routine");

    public static AgentPlan StudyHelper() => new("Study helper", new()
    {
        S("memory_search", ("query", "learning study exam course")),
        S("chat_search", ("query", "learn")),
    }, "routine");

    public static AgentPlan FileFinder(string query) => new("File finder", new()
    {
        S("search_files", ("query", query)),
    }, "routine");

    // Local heuristic planner: clear keyword tasks, no brain needed.
    public static AgentPlan? LocalPlan(string task)
    {
        string raw = task.Trim();
        string t = raw.ToLowerInvariant();
        if (t.Contains("morning briefing") || t.Contains("briefing")) return MorningBriefing();
        if (t.Contains("checkup") || t.Contains("check my pc") || t.Contains("system check")) return SystemCheckup();
        if (t.Contains("study") || t.Contains("quiz")) return StudyHelper();
        var find = Regex.Match(raw, @"(?:find|search)(?:\s+my)?\s+(?:file\s+)?(.+?)(?:\s+file)?$",
            RegexOptions.IgnoreCase);
        if ((t.Contains("find") || t.Contains("search")) && find.Success && find.Groups[1].Value.Length > 1)
            return FileFinder(find.Groups[1].Value.Trim());
        var open = Regex.Match(t, @"open\s+(notepad|calculator|calc|explorer|browser|edge|chrome|vscode|vs code|code|paint)\b");
        var show = Regex.Match(t, @"(?:show|create|hologram)\s+(?:me\s+)?(?:a\s+|an\s+)?(\w+(?:\s\w+)?)");
        var steps = new List<AgentStep>();
        if (t.Contains("system") || t.Contains("pc status") || t.Contains("battery")) steps.Add(S("system_status"));
        if (t.Contains("disk") || t.Contains("storage")) steps.Add(S("disk_space"));
        if (t.Contains("reminder") || t.Contains("agenda")) steps.Add(S("list_reminders"));
        if (t.Contains("download")) steps.Add(S("list_folder", ("folder", "downloads")));
        if (open.Success) steps.Add(S("open_app", ("app", open.Groups[1].Value)));
        if (show.Success && MeshLibrary.Builders.ContainsKey(show.Groups[1].Value.Trim()))
            steps.Add(S("hologram_show", ("object", show.Groups[1].Value.Trim())));
        if (steps.Count == 0) return null;
        return new AgentPlan(raw.Length > 60 ? raw[..60] : raw, steps.Take(MaxSteps).ToList(), "local");
    }

    public const string PlanPrompt =
        "Plan this task for Jarvis as ONLY one JSON object, no other text: " +
        "{\"title\":\"short title\",\"steps\":[{\"tool\":\"<id>\",\"args\":{...}}]}. " +
        "Max 5 steps. Allowed tools ONLY: system_status, disk_space, top_processes, network_status, " +
        "list_folder{folder}, search_files{query}, open_app{app}, open_folder{folder}, open_url{url https}, " +
        "volume{action,percent}, brightness{action,percent}, add_reminder{title,minutes}, set_timer{minutes}, " +
        "add_note{text}, list_reminders, list_notes, lock_pc, screenshot, clipboard_read, create_file{name,text}, " +
        "hologram_show{object}, memory_remember{fact}, memory_search{query}, chat_search{query}. " +
        "Never shell/PowerShell/cmd/admin/install/delete. Task: ";
}

// Task history in SQLite tasks table; payload = JSON {steps,next,results}.
public sealed class TaskStore
{
    readonly string _db;
    public TaskStore(string? dbPath = null) => _db = dbPath ?? JarvisCore.DbPath;

    SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_db)!);
        var c = new SqliteConnection($"Data Source={_db}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"CREATE TABLE IF NOT EXISTS tasks(id INTEGER PRIMARY KEY, title TEXT,
            status TEXT, payload TEXT, created_at TEXT, updated_at TEXT, result TEXT);";
        cmd.ExecuteNonQuery();
        return c;
    }

    static string StepsJson(AgentPlan plan, int next, List<string> results) => JsonSerializer.Serialize(new
    {
        title = plan.Title,
        source = plan.Source,
        next,
        steps = plan.Steps.Select(s => new { tool = s.Tool, args = s.Args, note = s.Note }),
        results
    });

    public long Create(AgentPlan plan)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"INSERT INTO tasks(title,status,payload,created_at,updated_at)
            VALUES($t,'running',$p,$d,$d); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$t", plan.Title);
        cmd.Parameters.AddWithValue("$p", StepsJson(plan, 0, new List<string>()));
        cmd.Parameters.AddWithValue("$d", DateTimeOffset.Now.ToString("o"));
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public void Update(long id, string status, AgentPlan plan, int next, List<string> results, string result = "")
    {
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE tasks SET status=$s,payload=$p,updated_at=$d,result=$r WHERE id=$id";
            cmd.Parameters.AddWithValue("$s", status);
            cmd.Parameters.AddWithValue("$p", StepsJson(plan, next, results));
            cmd.Parameters.AddWithValue("$d", DateTimeOffset.Now.ToString("o"));
            cmd.Parameters.AddWithValue("$r", result.Length > 1000 ? result[..1000] : result);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    public List<(long id, string title, string status, string when)> List(int n = 10)
    {
        var list = new List<(long, string, string, string)>();
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id,title,status,created_at FROM tasks ORDER BY id DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$n", n);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add((r.GetInt64(0), r.IsDBNull(1) ? "" : r.GetString(1),
                          r.IsDBNull(2) ? "" : r.GetString(2), r.IsDBNull(3) ? "" : r.GetString(3)));
        }
        catch { }
        return list;
    }

    // On startup: tasks left 'running' by a crash/close become 'interrupted'.
    // They are never auto-resumed; dynamo says "resume task".
    public int MarkInterrupted()
    {
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE tasks SET status='interrupted' WHERE status='running'";
            return cmd.ExecuteNonQuery();
        }
        catch { return 0; }
    }

    public (long id, AgentPlan plan, int next, List<string> results)? LatestInterrupted()
    {
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id,payload FROM tasks WHERE status='interrupted' ORDER BY id DESC LIMIT 1";
            using var r = cmd.ExecuteReader();
            if (!r.Read() || r.IsDBNull(1)) return null;
            long id = r.GetInt64(0);
            using var doc = JsonDocument.Parse(r.GetString(1));
            var root = doc.RootElement;
            string title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "task" : "task";
            int next = root.TryGetProperty("next", out var nx) ? nx.GetInt32() : 0;
            var steps = new List<AgentStep>();
            if (root.TryGetProperty("steps", out var stepsEl))
                foreach (var el in stepsEl.EnumerateArray())
                {
                    var args = new Dictionary<string, string>();
                    if (el.TryGetProperty("args", out var aEl) && aEl.ValueKind == JsonValueKind.Object)
                        foreach (var p in aEl.EnumerateObject()) args[p.Name] = p.Value.ToString();
                    steps.Add(new AgentStep(
                        el.TryGetProperty("tool", out var toolEl) ? toolEl.GetString() ?? "" : "", args));
                }
            var results = new List<string>();
            if (root.TryGetProperty("results", out var resEl))
                foreach (var el in resEl.EnumerateArray()) results.Add(el.GetString() ?? "");
            return (id, new AgentPlan(title, steps, "resume"), next, results);
        }
        catch { return null; }
    }
}

public sealed class AgentRunner
{
    readonly ToolExecutor _tools;
    readonly MemoryStore _memory;
    readonly TaskStore _tasks;
    readonly HologramState? _holo;
    public bool DryRun { get; set; }
    public Action<string>? Progress { get; set; }

    public AgentRunner(ToolExecutor tools, MemoryStore memory, TaskStore tasks, HologramState? holo = null)
    {
        _tools = tools; _memory = memory; _tasks = tasks; _holo = holo;
    }

    async Task<(bool ok, string text)> RunStep(AgentStep step, CancellationToken ct)
    {
        string tool = step.Tool.Trim().ToLowerInvariant();
        string Arg(string k) => step.Args.TryGetValue(k, out var v) ? v : "";
        switch (tool)
        {
            case "hologram_show":
            {
                string obj = Arg("object").Trim().ToLowerInvariant();
                if (!MeshLibrary.Builders.ContainsKey(obj))
                    return (false, $"'{obj}' is not in the hologram library");
                if (!DryRun && _holo != null) _holo.Show(MeshLibrary.Build(obj), obj);
                return (true, $"Showing {obj} hologram");
            }
            case "memory_remember":
            {
                string fact = Arg("fact");
                if (fact.Length == 0) return (false, "no fact to remember");
                if (!DryRun) _memory.Remember(fact, source: "agent");
                return (true, "Remembered: " + fact);
            }
            case "memory_search":
            {
                var hits = _memory.Search(Arg("query"), 4);
                return (true, hits.Count == 0 ? "No matching memories"
                    : "Memories: " + string.Join("; ", hits.Select(h => h.Fact)));
            }
            case "chat_search":
            {
                var hits = _memory.SearchChats(Arg("query"), 5);
                return (true, hits.Count == 0 ? "No matching chats"
                    : "Chats: " + string.Join(" | ", hits.Select(h =>
                        h.text.Length > 80 ? h.text[..80] + "…" : h.text)));
            }
            default:
            {
                var args = new Dictionary<string, string>(step.Args);
                if (DryRun) args["dryRun"] = "1";
                var result = await _tools.ExecuteAsync(tool, args, "agent");
                return (result.Ok, result.Text);
            }
        }
    }

    // Runs a validated plan. L2 steps ask approval inside ToolExecutor.
    public async Task<string> RunAsync(AgentPlan plan, CancellationToken ct = default,
        long resumeId = -1, int startAt = 0, List<string>? priorResults = null)
    {
        if (AgentPlanner.Validate(plan) is string err)
            return "Agent plan refused, Sir: " + err + ".";
        long taskId = resumeId > 0 ? resumeId : _tasks.Create(plan);
        var results = priorResults ?? new List<string>();
        _tasks.Update(taskId, "running", plan, startAt, results);
        for (int i = startAt; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            if (ct.IsCancellationRequested)
            {
                _tasks.Update(taskId, "cancelled", plan, i, results, "cancelled by Sir");
                return $"Task '{plan.Title}' cancelled at step {i + 1}/{plan.Steps.Count}, Sir.";
            }
            Progress?.Invoke($"Step {i + 1}/{plan.Steps.Count}: {step.Tool} (level {AgentPlanner.LevelOf(step.Tool)})…");
            bool ok; string text;
            try { (ok, text) = await RunStep(step, ct); }
            catch (OperationCanceledException)
            {
                _tasks.Update(taskId, "cancelled", plan, i, results, "cancelled by Sir");
                return $"Task '{plan.Title}' cancelled at step {i + 1}/{plan.Steps.Count}, Sir.";
            }
            catch (Exception ex) { ok = false; text = ex.Message; }
            results.Add($"{i + 1}. {step.Tool}: {text}");
            _tasks.Update(taskId, "running", plan, i + 1, results);
            if (!ok)
            {
                _tasks.Update(taskId, "failed", plan, i + 1, results, text);
                return $"Task '{plan.Title}' stopped at step {i + 1} ({step.Tool}), Sir: {text}\n" +
                       string.Join("\n", results);
            }
        }
        string summary = string.Join("\n", results);
        _tasks.Update(taskId, "done", plan, plan.Steps.Count, results, summary);
        Progress?.Invoke($"Task '{plan.Title}' done ({plan.Steps.Count} steps).");
        return $"Task '{plan.Title}' done, Sir.\n{summary}";
    }
}

// ---------------- Skills (JSON files, validated, no shell) ----------------

public sealed record SkillDef(string Name, string Trigger, string Description, List<AgentStep> Steps);

public sealed class SkillStore
{
    readonly string _dir;
    public SkillStore(string? dir = null) =>
        _dir = dir ?? Path.Combine(JarvisCore.DataDir, "skills");
    public string Dir => _dir;

    static string SkillJson(string name, string trigger, string desc, params string[] tools) =>
        JsonSerializer.Serialize(new
        {
            name, trigger, description = desc,
            steps = tools.Select(t => new { tool = t, args = new Dictionary<string, string>() })
        }, new JsonSerializerOptions { WriteIndented = true });

    public void EnsureSamples()
    {
        Directory.CreateDirectory(_dir);
        void Write(string file, string json)
        {
            string p = Path.Combine(_dir, file);
            if (!File.Exists(p)) File.WriteAllText(p, json);
        }
        Write("morning-briefing.json", SkillJson("morning-briefing", "morning briefing",
            "Time, system, reminders and memory summary", "system_status", "list_reminders", "disk_space"));
        Write("system-checkup.json", SkillJson("system-checkup", "system checkup",
            "CPU/RAM/disk/process/network check", "system_status", "disk_space", "top_processes", "network_status"));
        Write("focus-mode.json", SkillJson("focus-mode", "focus mode",
            "Lower volume and show earth hologram", "volume", "hologram_show"));
        // focus-mode needs args; rewrite properly if it is still the sample.
        string focus = Path.Combine(_dir, "focus-mode.json");
        try
        {
            if (File.ReadAllText(focus).Contains("\"args\": {}"))
                File.WriteAllText(focus, JsonSerializer.Serialize(new
                {
                    name = "focus-mode", trigger = "focus mode",
                    description = "Lower volume and show earth hologram",
                    steps = new object[]
                    {
                        new { tool = "volume", args = new Dictionary<string, string> { ["action"] = "set", ["percent"] = "25" } },
                        new { tool = "hologram_show", args = new Dictionary<string, string> { ["object"] = "earth" } },
                    }
                }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public List<SkillDef> List()
    {
        EnsureSamples();
        var list = new List<SkillDef>();
        foreach (string file in Directory.GetFiles(_dir, "*.json").OrderBy(f => f))
        {
            var (skill, _) = LoadFile(file);
            if (skill != null) list.Add(skill);
        }
        return list;
    }

    public (SkillDef? skill, string? error) LoadFile(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            string Get(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? "" : "";
            string name = Get("name");
            if (name.Length == 0) name = Path.GetFileNameWithoutExtension(path);
            var steps = new List<AgentStep>();
            if (root.TryGetProperty("steps", out var stepsEl) && stepsEl.ValueKind == JsonValueKind.Array)
                foreach (var el in stepsEl.EnumerateArray())
                {
                    string tool = el.TryGetProperty("tool", out var tEl) && tEl.ValueKind == JsonValueKind.String
                        ? (tEl.GetString() ?? "").Trim().ToLowerInvariant() : "";
                    var args = new Dictionary<string, string>();
                    if (el.TryGetProperty("args", out var aEl) && aEl.ValueKind == JsonValueKind.Object)
                        foreach (var p in aEl.EnumerateObject())
                            args[p.Name] = p.Value.ValueKind == JsonValueKind.String
                                ? p.Value.GetString() ?? "" : p.Value.ToString();
                    steps.Add(new AgentStep(tool, args));
                }
            var skill = new SkillDef(name, Get("trigger"), Get("description"), steps);
            string? err = AgentPlanner.Validate(new AgentPlan(name, steps, "skill"));
            return err == null ? (skill, null) : (null, $"skill '{name}' invalid: {err}");
        }
        catch (Exception ex) { return (null, "skill file error: " + ex.Message); }
    }

    public SkillDef? Find(string nameOrTrigger)
    {
        string q = nameOrTrigger.Trim().ToLowerInvariant();
        return List().FirstOrDefault(s =>
            s.Name.ToLowerInvariant() == q ||
            s.Name.Replace('-', ' ').ToLowerInvariant() == q ||
            s.Trigger.ToLowerInvariant() == q);
    }
}
