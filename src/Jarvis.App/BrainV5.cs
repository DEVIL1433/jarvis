using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.App;

// v5.0.0 OpenJarvis-level brain upgrade (ideas only, no copied code):
// learning loop (good/bad feedback -> trace eval -> route/style weights),
// strong hybrid vector memory (512-dim token+trigram hash embeddings +
// keyword + recency over facts/chats), agent planner
// plan->execute(safe)->check->fix, model router stats with cost/latency/
// energy estimates, daily self-test benchmark score, memory
// consolidation (dedupe/conflict report + summary, delete only with
// approval), skill learning from successful tasks (approval to save),
// trace viewer. Everything local; traces secret-scrubbed + capped.
public sealed class BrainTrace
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string At { get; set; } = DateTimeOffset.Now.ToString("o");
    public string Q { get; set; } = "";
    public string A { get; set; } = "";
    public string Source { get; set; } = "";
    public string Topic { get; set; } = "general";
    public long Ms { get; set; }
    public int Feedback { get; set; } // +1 good, -1 bad, 0 none
    public int Eval { get; set; }     // 0-100 heuristic quality
}

public sealed class BrainV5State
{
    public Dictionary<string, double> SourceWeight { get; set; } = new();
    public Dictionary<string, double> TopicSource { get; set; } = new();
    public int Good { get; set; }
    public int Bad { get; set; }
    public string Style { get; set; } = ""; // short|detail|""
    public string LastBenchmarkDay { get; set; } = "";
    public int LastBenchmarkScore { get; set; } = -1;
    public string LastConsolidate { get; set; } = "";
    public List<string> LearnedSkills { get; set; } = new();
}

public static class BrainV5
{
    static string Dir(string? dir = null) =>
        Path.Combine(dir ?? JarvisCore.DataDir, "brain5");
    static string TracePath(string? dir = null) => Path.Combine(Dir(dir), "traces.jsonl");
    static string StatePath(string? dir = null) => Path.Combine(Dir(dir), "brain5-state.json");
    const int MaxTraces = 500;
    static readonly object Gate = new();

    static string Clean(string s, int max = 600)
    {
        s = SecretRedactor.Redact(s ?? "").Replace("\r", " ").Trim();
        return s.Length > max ? s[..max] : s;
    }

    public static BrainV5State Load(string? dir = null)
    {
        try
        {
            if (File.Exists(StatePath(dir)))
                return JsonSerializer.Deserialize<BrainV5State>(
                    File.ReadAllText(StatePath(dir))) ?? new();
        }
        catch { }
        return new();
    }
    static void Save(BrainV5State s, string? dir = null)
    {
        try
        {
            Directory.CreateDirectory(Dir(dir));
            File.WriteAllText(StatePath(dir),
                JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public static string TopicOf(string q)
    {
        string t = q.ToLowerInvariant();
        if (Regex.IsMatch(t, @"\b(xss|sqli|sql|hack|cyber|phishing|malware|password|security|pentest|network|dns|ip|port)\b")) return "cyber";
        if (Regex.IsMatch(t, @"\b(trade|trading|stock|share|price|gold|bitcoin|crypto|market|invest)\b")) return "trading";
        if (Regex.IsMatch(t, @"\b(code|python|c#|java|bug|function|program|script)\b")) return "coding";
        if (Regex.IsMatch(t, @"\b(study|lesson|exam|quiz|learn|training)\b")) return "study";
        if (Regex.IsMatch(t, @"\b(pc|computer|windows|file|app|battery|disk|volume)\b")) return "pc";
        return "general";
    }

    // Heuristic answer eval: direct, non-empty, no tool JSON/URL-only,
    // length sane, mentions question keywords.
    public static int EvalAnswer(string q, string a)
    {
        if (string.IsNullOrWhiteSpace(a)) return 0;
        string t = a.Trim();
        int score = 50;
        if (t.Length >= 30) score += 10;
        if (t.Length > 2500) score -= 10;
        if (t.StartsWith("{\"tool\"") || t.Contains("\"tool\":")) score -= 45;
        if (Regex.IsMatch(t, @"^https?://\S+$")) score -= 45;
        if (Regex.IsMatch(t, @"(?i)\b(sorry|i cannot|i can't|as an ai)\b")) score -= 10;
        var qw = TextVector.Tokens(q).ToHashSet();
        var aw = TextVector.Tokens(t).ToHashSet();
        if (qw.Count > 0) score += (int)(25.0 * qw.Count(aw.Contains) / qw.Count);
        return Math.Clamp(score, 0, 100);
    }

    public static BrainTrace Record(string q, string a, string source,
        long ms = 0, string? dir = null)
    {
        var tr = new BrainTrace
        {
            Q = Clean(q, 300), A = Clean(a), Source = Clean(source, 40),
            Topic = TopicOf(q), Ms = ms, Eval = EvalAnswer(q, a),
        };
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Dir(dir));
                File.AppendAllText(TracePath(dir),
                    JsonSerializer.Serialize(tr) + "\n");
                var lines = File.ReadAllLines(TracePath(dir));
                if (lines.Length > MaxTraces)
                    File.WriteAllLines(TracePath(dir), lines[^MaxTraces..]);
            }
            catch { }
        }
        return tr;
    }

    public static List<BrainTrace> Traces(string? dir = null, int n = 50)
    {
        var list = new List<BrainTrace>();
        try
        {
            if (!File.Exists(TracePath(dir))) return list;
            foreach (string line in File.ReadAllLines(TracePath(dir)).TakeLast(n))
            {
                try
                {
                    if (JsonSerializer.Deserialize<BrainTrace>(line) is { } tr)
                        list.Add(tr);
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    static void RewriteTraces(List<BrainTrace> all, string? dir = null)
    {
        try
        {
            Directory.CreateDirectory(Dir(dir));
            File.WriteAllLines(TracePath(dir),
                all.Select(t => JsonSerializer.Serialize(t)));
        }
        catch { }
    }

    // Learning loop: feedback on the last trace updates source/topic
    // weights + style preference; weights feed ContextHint + router.
    public static string Feedback(bool good, string? dir = null)
    {
        lock (Gate)
        {
            var all = Traces(dir, MaxTraces);
            var last = all.LastOrDefault(t => t.Feedback == 0) ?? all.LastOrDefault();
            var s = Load(dir);
            if (good) s.Good++; else s.Bad++;
            string note = "no recent answer trace yet";
            if (last != null)
            {
                last.Feedback = good ? 1 : -1;
                RewriteTraces(all, dir);
                string key = last.Topic + "|" + last.Source;
                s.TopicSource[key] = s.TopicSource.GetValueOrDefault(key) + (good ? 1 : -1);
                s.SourceWeight[last.Source] =
                    s.SourceWeight.GetValueOrDefault(last.Source) + (good ? 0.5 : -0.5);
                if (!good && last.A.Length > 700) s.Style = "short";
                if (good && last.A.Length > 700) s.Style = "detail";
                note = $"topic {last.Topic}, source {last.Source}, eval {last.Eval}/100";
            }
            Save(s, dir);
            return good
                ? $"Dhonnobad, Sir. Good answer shikhlam ({note}). " +
                  $"Score: good {s.Good}, bad {s.Bad}. Next time ei style/source beshi use korbo."
                : $"Sorry Sir, bad answer note korlam ({note}). " +
                  $"Score: good {s.Good}, bad {s.Bad}. Next time onno source/style try korbo. " +
                  "Chaile bolo ki bhul chilo, ami memory te rakhbo.";
        }
    }

    public static string ContextHint(string? dir = null)
    {
        try
        {
            var s = Load(dir);
            var bits = new List<string>();
            if (s.Style == "short") bits.Add("Sir prefers SHORT simple answers.");
            if (s.Style == "detail") bits.Add("Sir likes detailed answers with examples.");
            var best = s.TopicSource.Where(kv => kv.Value > 0)
                .OrderByDescending(kv => kv.Value).Take(2)
                .Select(kv => kv.Key.Replace("|", " via "));
            if (best.Any()) bits.Add("Past good answers: " + string.Join(", ", best) + ".");
            return bits.Count == 0 ? "" : "[Learning: " + string.Join(" ", bits) + "]";
        }
        catch { return ""; }
    }

    // ---- hybrid vector memory: 512-dim token+trigram hash embedding ----
    public static double[] Embed512(string text)
    {
        var v = new double[512];
        void Add(string w, double weight)
        {
            uint h = 2166136261;
            foreach (char ch in w) { h ^= ch; h *= 16777619; }
            v[h % 512] += weight;
        }
        foreach (string w in TextVector.Tokens(text))
        {
            Add(w, 1.0);
            string p = "^" + w + "$";
            for (int i = 0; i + 3 <= p.Length; i++) Add(p.Substring(i, 3), 0.35);
        }
        double norm = Math.Sqrt(v.Sum(x => x * x));
        if (norm > 0) for (int i = 0; i < 512; i++) v[i] /= norm;
        return v;
    }
    public static double HybridRank(string query, string text, double recency = 0)
    {
        double cos = TextVector.Cosine(Embed512(query), Embed512(text));
        var q = TextVector.Tokens(query).ToHashSet();
        var t = TextVector.Tokens(text).ToHashSet();
        double overlap = q.Count == 0 ? 0 : (double)q.Count(t.Contains) / q.Count;
        return cos + 0.6 * overlap + 0.1 * Math.Clamp(recency, 0, 1);
    }

    public static List<(string kind, string text, double score)> HybridSearch(
        string query, int n = 6, string? dbPath = null)
    {
        var store = new MemoryStore(dbPath);
        var hits = new List<(string, string, double)>();
        var facts = store.List(500);
        for (int i = 0; i < facts.Count; i++)
        {
            double rec = facts.Count <= 1 ? 1 : 1.0 - (double)i / facts.Count;
            double sc = HybridRank(query, facts[i].Fact + " " + facts[i].Category, rec);
            if (sc > 0.08) hits.Add(("memory", facts[i].Fact, sc));
        }
        foreach (var (role, text, _) in store.SearchChats(
                     TextVector.Tokens(query).FirstOrDefault() ?? query, 20))
        {
            double sc = HybridRank(query, text);
            if (sc > 0.08) hits.Add(("chat-" + role, Clean(text, 220), sc));
        }
        return hits.OrderByDescending(h => h.Item3).Take(n).ToList();
    }

    // Memory consolidation: group near-duplicates (cos>0.92), find
    // possible conflicts (same category, negation flip), write summary.
    // Deleting duplicates needs approval (handled by caller flag).
    public static (string report, List<long> dupIds) Consolidate(
        string? dbPath = null, string? dir = null)
    {
        var store = new MemoryStore(dbPath);
        var facts = store.List(1000);
        var dupIds = new List<long>();
        var groups = new List<string>();
        var used = new HashSet<long>();
        foreach (var f in facts)
        {
            if (used.Contains(f.Id)) continue;
            var near = facts.Where(o => o.Id != f.Id && !used.Contains(o.Id) &&
                TextVector.Cosine(Embed512(f.Fact), Embed512(o.Fact)) > 0.92).ToList();
            if (near.Count > 0)
            {
                groups.Add($"- \"{Clean(f.Fact, 90)}\" x{near.Count + 1}");
                foreach (var o in near) { dupIds.Add(o.Id); used.Add(o.Id); }
                used.Add(f.Id);
            }
        }
        var conflicts = new List<string>();
        foreach (var g in facts.GroupBy(f => f.Category))
        {
            var pos = g.Where(f => !Regex.IsMatch(f.Fact,
                @"(?i)\b(not|never|no longer|hate|dislike)\b")).ToList();
            var neg = g.Where(f => Regex.IsMatch(f.Fact,
                @"(?i)\b(not|never|no longer|hate|dislike)\b")).ToList();
            foreach (var p in pos) foreach (var n in neg)
                if (HybridRank(p.Fact, n.Fact) > 0.45)
                    conflicts.Add($"- [{g.Key}] \"{Clean(p.Fact, 70)}\" vs \"{Clean(n.Fact, 70)}\"");
        }
        var byCat = facts.GroupBy(f => f.Category)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Key}:{g.Count()}");
        string report =
            $"Memory consolidation, Sir: {facts.Count} facts ({string.Join(", ", byCat)}).\n" +
            $"Near-duplicate groups: {groups.Count} ({dupIds.Count} extra copies)\n" +
            (groups.Count > 0 ? string.Join("\n", groups.Take(8)) + "\n" : "") +
            $"Possible conflicts: {conflicts.Count}\n" +
            (conflicts.Count > 0 ? string.Join("\n", conflicts.Take(5)) + "\n" : "") +
            "Summary saved. Duplicate delete korte chaile bolo 'consolidate memory delete' (Approve lagbe).";
        try
        {
            Directory.CreateDirectory(Dir(dir));
            File.WriteAllText(Path.Combine(Dir(dir), "memory-summary.txt"),
                SecretRedactor.Redact(report));
            var s = Load(dir);
            s.LastConsolidate = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            Save(s, dir);
        }
        catch { }
        return (report, dupIds);
    }

    // ---- model router stats: cost/latency/energy estimates ----
    // Energy/cost are ESTIMATES (local Wh from ms, cloud $ per 1k chars),
    // labelled as such; never presented as a bill.
    public static string RouterStats(string? dir = null)
    {
        var traces = Traces(dir, MaxTraces);
        var s = Load(dir);
        if (traces.Count == 0)
            return "Model router, Sir: ekhono trace nai. Kichu question koro, " +
                   "ami cost/latency/energy hisab rakhbo. Simple kaj local/offline, " +
                   "kothin kaj cloud — etai router rule.";
        var sb = new StringBuilder("Model router stats, Sir (estimate):\n");
        foreach (var g in traces.GroupBy(t => t.Source)
                     .OrderByDescending(g => g.Count()))
        {
            double avgMs = g.Average(t => t.Ms);
            double avgEval = g.Average(t => t.Eval);
            int fb = g.Sum(t => t.Feedback);
            bool local = g.Key is "Ollama" or "Offline" or "Local" or "Cache";
            double wh = local ? g.Sum(t => t.Ms) / 3600000.0 * 25.0 : 0; // ~25W laptop
            double cost = local ? 0 : g.Sum(t => t.A.Length) / 1000.0 * 0.002;
            sb.AppendLine($"- {g.Key}: {g.Count()} answers, avg {avgMs:0}ms, " +
                $"eval {avgEval:0}/100, feedback {(fb >= 0 ? "+" : "")}{fb}, " +
                (local ? $"energy ~{wh:0.00}Wh, cost $0"
                       : $"cost ~${cost:0.000}"));
        }
        sb.Append($"Learning: good {s.Good}, bad {s.Bad}" +
            (s.Style.Length > 0 ? $", style {s.Style}" : "") +
            ". Router simple=local, complex=cloud, feedback diye weight bodlay.");
        return sb.ToString();
    }

    // ---- daily self-test benchmark (deterministic, local) ----
    public static (int score, string report) Benchmark(string? dir = null)
    {
        var checks = new List<(string name, bool ok)>();
        void C(string n, bool ok) => checks.Add((n, ok));
        C("math", Reasoning.TryMath("calculate 17*6+8")?.Contains("110") == true);
        C("logic", Reasoning.TryLogic("all cats are animals, tom is a cat, is tom an animal") != null);
        C("offline-xss", OfflineKnowledge.TryAnswer("what is xss attack") != null);
        C("price-intent", PriceIntent.Parse("what is the gold price")?.Kind == "gold");
        C("no-tool-leak", !ToolSuggestion.Sanitize(
            "{\"tool\":\"open_url\",\"args\":{\"url\":\"https://x.example\"}}",
            "fallback answer").Contains("x.example"));
        C("fuzzy", Fuzzy.Fix("securty statas").Contains("security"));
        C("eval-good", EvalAnswer("what is dns", "DNS turns website names into IP addresses, Sir.") >= 60);
        C("eval-bad", EvalAnswer("what is dns", "https://example.com") < 40);
        C("vector", HybridRank("network pentesting study",
            "Sir is learning network pentesting") >
            HybridRank("network pentesting study", "Sir likes tea in the morning"));
        C("topic", TopicOf("what is xss") == "cyber" && TopicOf("gold price") == "trading");
        C("planner-validate", AgentPlanner.Validate(new AgentPlan("t",
            new() { new AgentStep("system_status", new()) }, "test")) == null);
        C("planner-block-shell", AgentPlanner.Validate(new AgentPlan("t",
            new() { new AgentStep("shell", new()) }, "test")) != null);
        int score = (int)Math.Round(100.0 * checks.Count(c => c.ok) / checks.Count);
        var s = Load(dir);
        string prev = s.LastBenchmarkScore >= 0
            ? $" Ager score {s.LastBenchmarkScore}/100 ({s.LastBenchmarkDay})." : "";
        s.LastBenchmarkDay = DateTime.Now.ToString("yyyy-MM-dd");
        s.LastBenchmarkScore = score;
        Save(s, dir);
        string fails = string.Join(", ", checks.Where(c => !c.ok).Select(c => c.name));
        return (score,
            $"Brain benchmark, Sir: {score}/100 ({checks.Count(c => c.ok)}/{checks.Count} pass).{prev}" +
            (fails.Length > 0 ? $" Fail: {fails}." : " Sob pass.") +
            " Daily chalale score trend bujhbo.");
    }

    // ---- planner: plan -> execute safe -> check -> fix ----
    public static async Task<string> PlanExecuteAsync(string task,
        Func<ApprovalRequest, Task<bool>> approver, string? dir = null)
    {
        var plan = AgentPlanner.LocalPlan(task);
        if (plan == null)
        {
            // Heuristic plan for unknown tasks: memory + system + note.
            plan = new AgentPlan(task.Length > 60 ? task[..60] : task, new()
            {
                new AgentStep("memory_search",
                    new() { ["query"] = string.Join(" ", TextVector.Tokens(task).Take(4)) }),
                new AgentStep("system_status", new()),
            }, "brain5-heuristic");
        }
        string? err = AgentPlanner.Validate(plan);
        var sb = new StringBuilder();
        sb.AppendLine($"Plan, Sir: {plan.Title} ({plan.Steps.Count} steps)");
        for (int i = 0; i < plan.Steps.Count; i++)
            sb.AppendLine($"{i + 1}. {plan.Steps[i].Tool}" +
                (plan.Steps[i].Args.Count > 0
                    ? " (" + string.Join(", ", plan.Steps[i].Args.Select(kv => kv.Key + "=" + kv.Value)) + ")"
                    : ""));
        if (err != null)
        {
            // Fix loop: drop invalid steps, re-validate once.
            plan = plan with
            {
                Steps = plan.Steps.Where(st => AgentPlanner.IsAllowedTool(st.Tool)).ToList()
            };
            err = AgentPlanner.Validate(plan);
            sb.AppendLine(err == null
                ? "Check: invalid step bad diye plan fix korlam."
                : $"Check fail: {err}. Plan chalabo na.");
            if (err != null) return sb.ToString().TrimEnd();
        }
        else sb.AppendLine("Check: plan valid, shell/admin nai.");
        if (!await approver(new ApprovalRequest("brain5_plan", 2,
                "Run this plan?\n" + sb, "agent plan")))
            return sb + "Approve pao ni, tai chalai ni, Sir. 'agent: " + task + "' bolleo hobe.";
        var results = new List<string>();
        bool allOk = true;
        foreach (var step in plan.Steps)
        {
            try
            {
                string r = step.Tool switch
                {
                    "memory_search" => string.Join("; ",
                        HybridSearch(step.Args.GetValueOrDefault("query", task), 3)
                            .Select(h => h.text)) is { Length: > 0 } m ? m : "(memory te kichu nai)",
                    "chat_search" => string.Join("; ",
                        new MemoryStore().SearchChats(
                            step.Args.GetValueOrDefault("query", task), 3)
                            .Select(c => Clean(c.text, 120))),
                    "hologram_show" => "Hologram step: 'show me a " +
                        step.Args.GetValueOrDefault("object", "earth") + "' bolo, Sir.",
                    "memory_remember" => "(memory save approval chara kori ni)",
                    _ => await ExecuteToolAsync(step, approver),
                };
                results.Add($"✓ {step.Tool}: {Clean(r, 220)}");
            }
            catch (Exception ex)
            {
                allOk = false;
                results.Add($"✗ {step.Tool}: {ex.GetType().Name} — fix: step bad diye baki chalalam.");
            }
        }
        sb.AppendLine("Execute + check:");
        sb.AppendLine(string.Join("\n", results));
        sb.Append(allOk
            ? "Sob step ok, Sir. 'learn skill from last task' bolle ei plan skill hisabe save korbo (Approve lagbe)."
            : "Kichu step fail, Sir. Uporer fix note dekho.");
        // Remember last successful plan for skill learning.
        if (allOk)
        {
            try
            {
                Directory.CreateDirectory(Dir(dir));
                File.WriteAllText(Path.Combine(Dir(dir), "last-plan.json"),
                    JsonSerializer.Serialize(plan));
            }
            catch { }
        }
        Record("plan task " + task, sb.ToString(), "Brain5", 0, dir);
        return sb.ToString();
    }

    static async Task<string> ExecuteToolAsync(AgentStep step,
        Func<ApprovalRequest, Task<bool>> approver)
    {
        int level = AgentPlanner.LevelOf(step.Tool);
        if (level >= 2 && !await approver(new ApprovalRequest(
                "brain5_step", 2, $"Run step {step.Tool}?", step.Tool)))
            return "(Approve pao ni, step skip)";
        var exec = new ToolExecutor(approver: approver);
        var res = await exec.ExecuteAsync(step.Tool, step.Args, "brain5-plan");
        return res.Text;
    }

    // Skill learning from last successful task (approval to save).
    public static async Task<string> LearnSkillAsync(
        Func<ApprovalRequest, Task<bool>> approver, string? dir = null)
    {
        string path = Path.Combine(Dir(dir), "last-plan.json");
        if (!File.Exists(path))
            return "Age ekta successful plan chalao, Sir: 'plan task check my pc'. Tarpor skill shikhbo.";
        AgentPlan? plan;
        try { plan = JsonSerializer.Deserialize<AgentPlan>(File.ReadAllText(path)); }
        catch { plan = null; }
        if (plan == null || AgentPlanner.Validate(plan) != null)
            return "Last plan ta valid na, Sir. Abar plan chalao.";
        string name = "learned-" + Regex.Replace(plan.Title.ToLowerInvariant(),
            @"[^a-z0-9]+", "-").Trim('-');
        if (name.Length > 40) name = name[..40].TrimEnd('-');
        if (!await approver(new ApprovalRequest("brain5_skill", 2,
                $"Save skill '{name}'?\nTrigger: {plan.Title}\nSteps: " +
                string.Join(", ", plan.Steps.Select(s => s.Tool)), "skill learning")))
            return "Approve pao ni, skill save kori ni, Sir.";
        var store = new SkillStore();
        Directory.CreateDirectory(store.Dir);
        string file = Path.Combine(store.Dir, name + ".json");
        if (File.Exists(file)) return $"Skill '{name}' agei ache, Sir. 'run skill {name}' bolo.";
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            name,
            trigger = plan.Title.ToLowerInvariant(),
            description = "Learned from successful task (Brain v5)",
            steps = plan.Steps.Select(s => new { tool = s.Tool, args = s.Args }),
        }, new JsonSerializerOptions { WriteIndented = true }));
        var s = Load(dir);
        if (!s.LearnedSkills.Contains(name)) s.LearnedSkills.Add(name);
        Save(s, dir);
        return $"Skill shikhlam, Sir: '{name}'. 'run skill {name}' ba trigger phrase bollei cholbe.";
    }

    public static string StatusText(string? dir = null)
    {
        var s = Load(dir);
        var traces = Traces(dir, MaxTraces);
        double avgEval = traces.Count > 0 ? traces.Average(t => t.Eval) : 0;
        return "Brain v5, Sir:\n" +
            $"- Learning loop: good {s.Good}, bad {s.Bad}" +
            (s.Style.Length > 0 ? $", style {s.Style}" : "") + "\n" +
            $"- Traces: {traces.Count}, avg eval {avgEval:0}/100 ('trace' bolle dekho)\n" +
            "- Vector memory: 512-dim hybrid ('brain search <word>')\n" +
            "- Planner: 'plan task <kaj>' (plan-execute-check-fix, Approve lagbe)\n" +
            "- Router: 'model router' (cost/latency/energy estimate)\n" +
            $"- Benchmark: {(s.LastBenchmarkScore >= 0 ? s.LastBenchmarkScore + "/100 (" + s.LastBenchmarkDay + ")" : "chalao 'brain benchmark'")}\n" +
            $"- Memory consolidate: {(s.LastConsolidate.Length > 0 ? s.LastConsolidate : "kori ni")} ('consolidate memory')\n" +
            $"- Learned skills: {(s.LearnedSkills.Count > 0 ? string.Join(", ", s.LearnedSkills) : "nai ekhono")}";
    }

    public static async Task<(string tag, string reply)?> TryHandleAsync(
        string q, Func<ApprovalRequest, Task<bool>> approver,
        CancellationToken ct = default)
    {
        string t = q.Trim();
        string low = t.ToLowerInvariant().TrimEnd('.', '!', '?').Trim();

        if (low is "v5" or "v5.0" or "brain v5" or "brain upgrade" or
            "brain upgrade status" or "openjarvis brain")
            return ("Brain5", StatusText());
        if (low is "good answer" or "good reply" or "that was good" or
            "bhalo answer" or "valo answer")
            return ("Learn", Feedback(true));
        if (low is "bad answer" or "bad reply" or "that was bad" or
            "wrong answer" or "kharap answer")
            return ("Learn", Feedback(false));
        if (low is "trace" or "traces" or "trace viewer" or "last trace" or
            "show trace" or "brain trace")
        {
            var traces = Traces(null, 8);
            if (traces.Count == 0)
                return ("Trace", "Trace nai ekhono, Sir. Question koro, ami trace rakhbo.");
            var sb = new StringBuilder("Last traces, Sir:\n");
            foreach (var tr in traces.AsEnumerable().Reverse())
                sb.AppendLine($"[{tr.At[11..16]}] {tr.Source} eval{tr.Eval} " +
                    $"{(tr.Feedback > 0 ? "👍" : tr.Feedback < 0 ? "👎" : "")} " +
                    $"Q: {Clean(tr.Q, 70)}");
            sb.Append("'good answer'/'bad answer' bolle learning loop update hobe.");
            return ("Trace", sb.ToString());
        }
        if (low is "brain eval" or "learning score" or "eval score")
        {
            var traces = Traces(null, MaxTraces);
            var s = Load();
            double avg = traces.Count > 0 ? traces.Average(x => x.Eval) : 0;
            return ("Eval",
                $"Eval, Sir: avg {avg:0}/100 over {traces.Count} answers, " +
                $"good {s.Good}, bad {s.Bad}. " +
                (avg >= 75 ? "Brain valo cholche." :
                 avg >= 55 ? "Majhari. Gemini key dile aro valo hobe." :
                 "Durbol. Settings e AI key dao, ba 'brain benchmark' chalao."));
        }
        if (low is "model router" or "router stats" or "brain router" or
            "cost stats" or "energy stats")
            return ("Router", RouterStats());
        if (low is "brain benchmark" or "daily self test" or "self test brain" or
            "brain test" or "benchmark brain")
            return ("Benchmark", Benchmark().report);
        var searchM = Regex.Match(t, @"^(?:brain search|vector search|memory search v5)\s+(.+)$",
            RegexOptions.IgnoreCase);
        if (searchM.Success)
        {
            var hits = HybridSearch(searchM.Groups[1].Value.Trim());
            if (hits.Count == 0)
                return ("Memory", "Vector memory te kichu pelam na, Sir. " +
                    "'remember that ...' bolle shikhbo.");
            return ("Memory", "Hybrid vector search, Sir:\n" + string.Join("\n",
                hits.Select(h => $"- [{h.kind} {h.score:0.00}] {Clean(h.text, 160)}")));
        }
        if (low is "consolidate memory" or "memory consolidate" or
            "clean memory" or "memory cleanup")
            return ("Memory", Consolidate().report);
        if (low is "consolidate memory delete" or "delete duplicate memory")
        {
            var (report, dupIds) = Consolidate();
            if (dupIds.Count == 0)
                return ("Memory", report + "\nDelete korar moto duplicate nai, Sir.");
            if (!await approver(new ApprovalRequest("brain5_consolidate", 2,
                    $"Delete {dupIds.Count} duplicate memories?\n" + report,
                    "memory consolidation")))
                return ("Memory", "Approve pao ni, kichu delete kori ni, Sir.");
            var store = new MemoryStore();
            int deleted = 0;
            foreach (long id in dupIds)
            {
                var fact = store.List(1000).FirstOrDefault(f => f.Id == id);
                if (fact != null) deleted += store.Forget(fact.Fact) > 0 ? 1 : 0;
            }
            return ("Memory", $"Duplicate delete holo, Sir: {deleted} ta. " +
                "Asol fact gulo ache.");
        }
        var planM = Regex.Match(t, @"^(?:plan task|plan and do|brain plan)\s+(.+)$",
            RegexOptions.IgnoreCase);
        if (planM.Success)
            return ("Planner", await PlanExecuteAsync(planM.Groups[1].Value.Trim(), approver));
        if (low is "learn skill from last task" or "learn skill" or
            "save last task as skill")
            return ("Skill", await LearnSkillAsync(approver));
        return null;
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        string dir = Path.Combine(Path.GetTempPath(),
            "jarvis-brain5-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var tr = Record("what is dns", "DNS turns names into IP addresses, Sir.",
                "Offline", 12, dir);
            C("trace-record", Traces(dir).Count == 1 && tr.Eval >= 60);
            C("trace-secret-scrub", !Record("my password is hunter2x",
                "ok", "Local", 0, dir).Q.Contains("hunter2x"));
            string fb = Feedback(true, dir);
            C("feedback-good", fb.Contains("Good answer") && Load(dir).Good == 1);
            Record("gold price", "https://example.com", "Web", 0, dir);
            C("feedback-bad", Feedback(false, dir).Contains("bad answer") &&
                Load(dir).Bad == 1);
            C("context-hint", ContextHint(dir).Contains("Learning"));
            C("embed512", Embed512("network pentesting").Length == 512);
            C("hybrid-rank", HybridRank("network pentesting study",
                "Sir is learning network pentesting") >
                HybridRank("network pentesting study", "tea in the morning"));
            string db = Path.Combine(dir, "t.db");
            var store = new MemoryStore(db);
            store.Remember("Sir is learning network pentesting");
            store.Remember("Sir likes tea");
            var hits = HybridSearch("pentesting study", 3, db);
            C("hybrid-search", hits.Count > 0 &&
                hits[0].text.Contains("pentesting"));
            store.Remember("Sir is learning network pentesting deeply");
            var (report, _) = Consolidate(db, dir);
            C("consolidate", report.Contains("consolidation"));
            C("router-stats", RouterStats(dir).Contains("Model router"));
            var (score, bench) = Benchmark(dir);
            C("benchmark", score >= 80 && bench.Contains("/100"));
            C("status", StatusText(dir).Contains("Brain v5"));
            // Planner: approval denied -> nothing executes.
            string denied = PlanExecuteAsync("check my pc",
                _ => Task.FromResult(false), dir).GetAwaiter().GetResult();
            C("planner-approval-gate", denied.Contains("Approve pao ni"));
            // Planner: approved safe plan executes read-only steps.
            string ran = PlanExecuteAsync("check my pc",
                _ => Task.FromResult(true), dir).GetAwaiter().GetResult();
            if (!(ran.Contains("Execute + check") &&
                File.Exists(Path.Combine(dir, "brain5", "last-plan.json"))))
                f.Add("planner-execute[" + Clean(ran, 300).Replace("\n", " | ") + "]");
            string skillDenied = LearnSkillAsync(
                _ => Task.FromResult(false), dir).GetAwaiter().GetResult();
            C("skill-approval-gate", skillDenied.Contains("Approve pao ni"));
            var handled = TryHandleAsync("brain v5",
                _ => Task.FromResult(false)).GetAwaiter().GetResult();
            C("command-v5", handled?.reply.Contains("Brain v5") == true);
            var none = TryHandleAsync("what is gravity",
                _ => Task.FromResult(false)).GetAwaiter().GetResult();
            C("command-passthrough", none == null);
        }
        catch (Exception ex) { f.Add("exception:" + ex.GetType().Name); }
        finally { try { Directory.Delete(dir, true); } catch { } }
        return f;
    }
}
