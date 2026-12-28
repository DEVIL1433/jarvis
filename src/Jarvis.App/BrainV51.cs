using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.App;

// v5.1.0 brain maturity: auto daily benchmark, error notebook with fix
// suggestions, memory clean/conflict report, stronger feedback learning
// (reason capture), smart model router decision, answer quality gate,
// 100-case regression pack, brain health score. All local; traces and
// notebook entries are secret-scrubbed and capped. Ideas only.
public sealed class Brain51State
{
    public string LastAutoBenchmarkDay { get; set; } = "";
    public List<string> BenchmarkHistory { get; set; } = new(); // day:score
    public string RegressionDay { get; set; } = "";
    public int RegressionScore { get; set; } = -1;
    public int GatePassed { get; set; }
    public int GateBlocked { get; set; }
    public int FeedbackReasons { get; set; }
    public Dictionary<string, int> RouterDecisions { get; set; } = new();
}

public sealed class ErrorEntry
{
    public string Id { get; set; } = "";
    public string At { get; set; } = DateTimeOffset.Now.ToString("o");
    public string Q { get; set; } = "";
    public string A { get; set; } = "";
    public string Source { get; set; } = "";
    public string Topic { get; set; } = "general";
    public int Eval { get; set; }
    public string Reason { get; set; } = "";
    public string Fix { get; set; } = "";
}

public static class BrainV51
{
    static string Dir(string? dir = null) =>
        Path.Combine(dir ?? JarvisCore.DataDir, "brain5");
    static string StatePath(string? dir = null) =>
        Path.Combine(Dir(dir), "brain51-state.json");
    static string ErrorsPath(string? dir = null) =>
        Path.Combine(Dir(dir), "error-notebook.jsonl");
    const int MaxErrors = 300;
    static readonly object Gate = new();

    static string Clean(string s, int max = 400)
    {
        s = SecretRedactor.Redact(s ?? "").Replace("\r", " ").Trim();
        return s.Length > max ? s[..max] : s;
    }

    public static Brain51State Load(string? dir = null)
    {
        try
        {
            if (File.Exists(StatePath(dir)))
                return JsonSerializer.Deserialize<Brain51State>(
                    File.ReadAllText(StatePath(dir))) ?? new();
        }
        catch { }
        return new();
    }
    static void Save(Brain51State s, string? dir = null)
    {
        try
        {
            Directory.CreateDirectory(Dir(dir));
            File.WriteAllText(StatePath(dir), JsonSerializer.Serialize(s,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    // ---- auto daily benchmark: runs once per day, silently ----
    public static string? MaybeAutoBenchmark(string? dir = null)
    {
        lock (Gate)
        {
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            var s = Load(dir);
            if (s.LastAutoBenchmarkDay == today) return null;
            var (score, _) = BrainV5.Benchmark(dir);
            s = Load(dir);
            s.LastAutoBenchmarkDay = today;
            s.BenchmarkHistory.Add(today + ":" + score);
            if (s.BenchmarkHistory.Count > 60)
                s.BenchmarkHistory = s.BenchmarkHistory[^60..];
            Save(s, dir);
            try { JarvisCore.Log($"brain51 auto benchmark {score}/100"); }
            catch { }
            return $"Daily brain benchmark auto cholse, Sir: {score}/100. " +
                   "'brain health' bolle full score dekhbo.";
        }
    }

    // ---- error notebook + fix suggestions ----
    public static string FixSuggestion(string q, string a, string source, int eval)
    {
        string t = (a ?? "").Trim();
        if (t.Contains("\"tool\":") || t.StartsWith("{\"tool\""))
            return "Tool JSON leak: sanitize gate diye answer block korte hobe, direct answer fallback.";
        if (Regex.IsMatch(t, @"^https?://\S+$"))
            return "URL-only answer: price/web extract diye direct answer dite hobe, URL na.";
        if (Regex.IsMatch(t, @"(?i)\b(sorry|i cannot|i can't|as an ai)\b"))
            return "Refusal-style answer: offline knowledge/web fallback age try korte hobe.";
        if (t.Length > 1200)
            return "Answer beshi lomba: short style weight barano, first sentence e answer.";
        if (t.Length < 25)
            return "Answer beshi choto: detail style, example shoho answer.";
        if (source == "Ollama" && eval < 55)
            return "Choto local model durbol: cloud key (Settings) ba boro Ollama model hole valo hobe.";
        var qw = TextVector.Tokens(q).ToHashSet();
        var aw = TextVector.Tokens(t).ToHashSet();
        if (qw.Count > 0 && qw.Count(aw.Contains) * 2 < qw.Count)
            return "Question er keyword answer e kom: memory/RAG search diye context ante hobe.";
        return "Feedback note rakha holo: ei topic e onno source/style try hobe.";
    }

    public static List<ErrorEntry> Errors(string? dir = null, int n = 50)
    {
        var list = new List<ErrorEntry>();
        try
        {
            if (!File.Exists(ErrorsPath(dir))) return list;
            foreach (string line in File.ReadAllLines(ErrorsPath(dir)).TakeLast(n))
            {
                try
                {
                    if (JsonSerializer.Deserialize<ErrorEntry>(line) is { } e)
                        list.Add(e);
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    static void AddError(ErrorEntry e, string? dir = null)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Dir(dir));
                var existing = Errors(dir, MaxErrors);
                if (existing.Any(x => x.Id == e.Id)) return;
                File.AppendAllText(ErrorsPath(dir),
                    JsonSerializer.Serialize(e) + "\n");
                var lines = File.ReadAllLines(ErrorsPath(dir));
                if (lines.Length > MaxErrors)
                    File.WriteAllLines(ErrorsPath(dir), lines[^MaxErrors..]);
            }
            catch { }
        }
    }

    // Call Mode mode: user-corrected mistake goes into the same
    // error/mistake notebook (secret-scrubbed by Clean/AddError).
    public static void AddCallMistake(string question, string reason,
        string? dir = null)
    {
        AddError(new ErrorEntry
        {
            Id = "call-" + Guid.NewGuid().ToString("N")[..12],
            Q = Clean(question, 220),
            A = "",
            Source = "CallMode",
            Topic = "call",
            Eval = 0,
            Reason = Clean(reason, 220),
            Fix = "Call correction note: agli baar ye galti repeat " +
                  "nahi karni; rule call-adaptation me bhi hai.",
        }, dir);
    }

    // Pull bad-feedback / low-eval traces into the notebook.
    public static int SyncErrors(string? dir = null)
    {
        int before = Errors(dir, MaxErrors).Count;
        foreach (var tr in BrainV5.Traces(dir, 500))
        {
            if (tr.Feedback >= 0 && tr.Eval >= 45) continue;
            AddError(new ErrorEntry
            {
                Id = tr.Id, At = tr.At, Q = Clean(tr.Q, 220),
                A = Clean(tr.A, 220), Source = tr.Source, Topic = tr.Topic,
                Eval = tr.Eval,
                Reason = tr.Feedback < 0 ? "Sir bad answer boleche" : "low eval",
                Fix = FixSuggestion(tr.Q, tr.A, tr.Source, tr.Eval),
            }, dir);
        }
        return Math.Max(0, Errors(dir, MaxErrors).Count - before);
    }

    public static string ErrorNotebookText(string? dir = null)
    {
        int added = SyncErrors(dir);
        var errors = Errors(dir, 8);
        if (errors.Count == 0)
            return "Error notebook khali, Sir. Vul answer pele 'bad answer' bolo, " +
                   "ami note kore fix suggestion rakhbo.";
        var sb = new StringBuilder(
            $"Error notebook, Sir ({Errors(dir, MaxErrors).Count} entries" +
            (added > 0 ? $", {added} notun" : "") + "):\n");
        foreach (var e in errors.AsEnumerable().Reverse())
            sb.AppendLine($"- [{e.Topic}/{e.Source} eval{e.Eval}] Q: {Clean(e.Q, 70)}\n" +
                          $"  Fix: {e.Fix}" +
                          (e.Reason.Length > 0 ? $" (reason: {Clean(e.Reason, 80)})" : ""));
        sb.Append("Ei fix gulo router/style weight e kaj kore, Sir.");
        return sb.ToString();
    }

    // ---- stronger feedback: reason capture + notebook ----
    public static string FeedbackStrong(bool good, string reason = "",
        string? dir = null)
    {
        string baseReply = BrainV5.Feedback(good, dir);
        var last = BrainV5.Traces(dir, 500).LastOrDefault();
        if (!good && last != null)
        {
            AddError(new ErrorEntry
            {
                Id = last.Id, At = last.At, Q = Clean(last.Q, 220),
                A = Clean(last.A, 220), Source = last.Source,
                Topic = last.Topic, Eval = last.Eval,
                Reason = reason.Length > 0 ? Clean(reason, 160)
                    : "Sir bad answer boleche",
                Fix = FixSuggestion(last.Q, last.A, last.Source, last.Eval),
            }, dir);
        }
        if (reason.Length > 0)
        {
            var s = Load(dir);
            s.FeedbackReasons++;
            Save(s, dir);
            baseReply += $" Reason note korlam: \"{Clean(reason, 120)}\".";
        }
        if (!good)
            baseReply += " Error notebook e fix suggestion shoho rakha holo " +
                         "('error notebook' bolle dekhbe).";
        return baseReply;
    }

    // ---- answer quality gate ----
    public static (bool pass, int score, List<string> issues) QualityGate(
        string q, string a)
    {
        var issues = new List<string>();
        string t = (a ?? "").Trim();
        int score = BrainV5.EvalAnswer(q, a);
        if (t.Length == 0) issues.Add("empty answer");
        if (t.Contains("\"tool\":") || t.StartsWith("{\"tool\""))
            issues.Add("tool JSON leak");
        if (Regex.IsMatch(t, @"^https?://\S+$")) issues.Add("URL-only answer");
        if (Regex.IsMatch(t, @"(?i)\b(sorry|i cannot|i can't|as an ai)\b"))
            issues.Add("refusal-style wording");
        if (t.Length > 2500) issues.Add("too long");
        if (SecretRedactor.Redact(t) != t) issues.Add("secret-like text");
        bool pass = issues.Count == 0 && score >= 45;
        return (pass, score, issues);
    }

    // Gate used by BrainRouter: block bad answers, caller falls back.
    public static bool GateAllows(string q, string a, string? dir = null)
    {
        var (pass, _, _) = QualityGate(q, a);
        lock (Gate)
        {
            var s = Load(dir);
            if (pass) s.GatePassed++; else s.GateBlocked++;
            Save(s, dir);
        }
        return pass;
    }

    public static string QualityGateText(string? dir = null)
    {
        var s = Load(dir);
        var traces = BrainV5.Traces(dir, 500);
        int low = traces.Count(t => !QualityGate(t.Q, t.A).pass);
        return $"Answer quality gate, Sir: pass {s.GatePassed}, block {s.GateBlocked}. " +
               $"Last {traces.Count} answer er {low} ta gate e atke jeto " +
               "(tool JSON / URL-only / refusal / secret / low eval). " +
               "Block hole Jarvis offline/web fallback e jay, vul answer dekhay na.";
    }

    // ---- smart model router decision ----
    public static (string route, string why) RouterDecision(
        string q, string? dir = null, bool? hasCloudKey = null)
    {
        bool cloud = hasCloudKey ?? BrainSettings.Load(dir).HasKey;
        string topic = BrainV5.TopicOf(q);
        int complexity = Reasoning.Complexity(q);
        var traces = BrainV5.Traces(dir, 500);
        var weights = BrainV5.Load(dir);
        double SourceScore(string src)
        {
            var g = traces.Where(t => t.Source == src).ToList();
            double eval = g.Count > 0 ? g.Average(t => t.Eval) : 60;
            double fb = g.Sum(t => t.Feedback) * 4;
            double w = weights.SourceWeight.GetValueOrDefault(src) * 3;
            double topicW = weights.TopicSource
                .GetValueOrDefault(topic + "|" + src) * 5;
            return eval + fb + w + topicW;
        }
        string route, why;
        if (PriceIntent.Parse(q) != null)
        { route = "Price/Web"; why = "price question, real quote lagbe"; }
        else if (Reasoning.TryMath(q) != null || Reasoning.TryLogic(q) != null)
        { route = "Local solver"; why = "exact math/logic, model lagbe na"; }
        else if (OfflineKnowledge.TryAnswer(q) != null)
        { route = "Offline"; why = "known topic, offline answer ready"; }
        else if (complexity >= 3 || BrainSpeed.IsComplex(q))
        {
            if (cloud && SourceScore("Ollama") < 75)
            { route = "Cloud"; why = $"kothin question (complexity {complexity}), cloud strong"; }
            else if (cloud)
            { route = "Cloud"; why = $"kothin question (complexity {complexity})"; }
            else
            { route = "Ollama"; why = "kothin question kintu cloud key nai, local model"; }
        }
        else if (SourceScore("Ollama") >= 55)
        { route = "Ollama"; why = "sohoj question, local fast + private"; }
        else
        { route = cloud ? "Cloud" : "Ollama"; why = "local score kom, tai strong source"; }
        lock (Gate)
        {
            var s = Load(dir);
            s.RouterDecisions[route] =
                s.RouterDecisions.GetValueOrDefault(route) + 1;
            Save(s, dir);
        }
        return (route, why + $" (topic {topic}, complexity {complexity})");
    }

    public static string RouterDecisionText(string q, string? dir = null)
    {
        if (string.IsNullOrWhiteSpace(q))
        {
            var s = Load(dir);
            string hist = s.RouterDecisions.Count == 0 ? "ekhono decision nai"
                : string.Join(", ", s.RouterDecisions
                    .OrderByDescending(kv => kv.Value)
                    .Select(kv => $"{kv.Key}:{kv.Value}"));
            return "Smart router, Sir: sohoj=local/offline, kothin=cloud, " +
                   "price=real quote, math=local solver. Feedback/eval diye " +
                   $"weight bodlay. Decisions: {hist}. " +
                   "Test: 'router decision what is quantum computing'";
        }
        var (route, why) = RouterDecision(q, dir);
        return $"Router decision, Sir: {route} — {why}.";
    }

    // ---- memory clean / conflict ----
    public static string MemoryCleanText(string? dbPath = null,
        string? dir = null)
    {
        var (report, dupIds) = BrainV5.Consolidate(dbPath, dir);
        var store = new MemoryStore(dbPath);
        var facts = store.List(1000);
        int shortFacts = facts.Count(f => f.Fact.Trim().Length < 8);
        int secretLike = facts.Count(f =>
            SecretRedactor.Redact(f.Fact) != f.Fact);
        var sb = new StringBuilder(report);
        sb.AppendLine();
        sb.AppendLine($"Memory clean check: choto/odd fact {shortFacts}, " +
                      $"secret-like fact {secretLike} (thakle delete kora uchit).");
        sb.Append(dupIds.Count > 0
            ? "Duplicate delete: 'memory clean delete' bolo, Approve lagbe."
            : "Duplicate nai, memory clean ache, Sir.");
        return sb.ToString();
    }

    // ---- 100-case regression pack (deterministic, local) ----
    public static List<(string name, bool ok)> RegressionCases(string? dir = null)
    {
        var cases = new List<(string, bool)>();
        void C(string n, bool ok) => cases.Add((n, ok));
        // 40 offline knowledge Q&A
        string[] topics = { "xss", "sql injection", "csrf", "phishing",
            "ransomware", "dns", "https", "http", "wifi", "cookie",
            "browser", "server", "database", "api", "cloud", "linux",
            "cpu", "ram", "ai", "machine learning", "python", "javascript",
            "html", "computer", "email", "website", "gravity", "black hole",
            "earth", "moon", "sun", "solar system", "photosynthesis", "dna",
            "cell", "heart", "electricity", "atom", "bitcoin", "blockchain" };
        foreach (string t in topics)
            C("offline-" + t, OfflineKnowledge.TryAnswer("what is " + t) != null);
        // 15 math
        (string q, string a)[] maths = { ("calculate 2+3", "5"),
            ("calculate 17*6+8", "110"), ("calculate 100/4", "25"),
            ("calculate 9*9", "81"), ("calculate 50-13", "37"),
            ("calculate 12*12", "144"), ("calculate 7+8+9", "24"),
            ("calculate 1000/8", "125"), ("calculate 15% of 200", "30"),
            ("calculate 3*3*3", "27"), ("calculate 81/9", "9"),
            ("calculate 45+55", "100"), ("calculate 6*7", "42"),
            ("calculate 200-75", "125"), ("calculate 11*11", "121") };
        foreach (var (q, a) in maths)
            C("math-" + q, Reasoning.TryMath(q)?.Contains(a) == true);
        // 10 price intent
        (string q, string kind)[] prices = { ("what is the gold price", "gold"),
            ("silver price", "silver"), ("bitcoin price", "crypto"),
            ("btc price", "crypto"), ("ethereum price", "crypto"),
            ("dollar price", "currency"), ("usd to inr", "currency"),
            ("AAPL share price", "stock"), ("price RELIANCE.NS", "stock"),
            ("gold rate today", "gold") };
        foreach (var (q, kind) in prices)
            C("price-" + q, PriceIntent.Parse(q)?.Kind == kind);
        // 10 fuzzy / understanding
        (string q, string want)[] fuzzy = { ("securty statas", "security"),
            ("seting open", "setting"), ("opne notpad", "notepad"),
            ("sho me a care", "car"), ("serch onlien nws", "search"),
            ("explin gravty", "explain"), ("fulscreen", "fullscreen"),
            ("list taks", "task"), ("volum badao", "volume"),
            ("chat show", "chat") };
        foreach (var (q, want) in fuzzy)
            C("fuzzy-" + q, Fuzzy.Fix(q).Contains(want));
        // 10 quality gate / eval
        C("gate-good", QualityGate("what is dns",
            "DNS turns website names into IP addresses, Sir.").pass);
        C("gate-url", !QualityGate("gold price", "https://example.com").pass);
        C("gate-tooljson", !QualityGate("gold price",
            "{\"tool\":\"open_url\",\"args\":{\"url\":\"https://x.example\"}}").pass);
        C("gate-empty", !QualityGate("hi", "").pass);
        C("gate-refusal", !QualityGate("what is xss",
            "Sorry, I cannot provide information about that.").pass);
        C("eval-good", BrainV5.EvalAnswer("what is dns",
            "DNS turns website names into IP addresses, Sir.") >= 60);
        C("eval-bad", BrainV5.EvalAnswer("what is dns",
            "https://example.com") < 40);
        C("sanitize-leak", !ToolSuggestion.Sanitize(
            "{\"tool\":\"open_url\",\"args\":{\"url\":\"https://bing.com/x\"}}",
            "fallback answer").Contains("bing.com"));
        C("topic-cyber", BrainV5.TopicOf("what is xss") == "cyber");
        C("topic-trading", BrainV5.TopicOf("gold price") == "trading");
        // 15 router / vector / misc
        C("router-price", RouterDecision("what is the gold price",
            dir, false).route == "Price/Web");
        C("router-math", RouterDecision("calculate 2+3",
            dir, false).route == "Local solver");
        C("router-offline", RouterDecision("what is dns",
            dir, false).route == "Offline");
        C("router-complex-cloud", RouterDecision(
            "compare and analyse in detail the architecture strategy " +
            "for a distributed system design report with tradeoffs",
            dir, true).route == "Cloud");
        C("vector-rank", BrainV5.HybridRank("network pentesting study",
            "Sir is learning network pentesting") >
            BrainV5.HybridRank("network pentesting study", "tea in the morning"));
        C("embed512", BrainV5.Embed512("jarvis brain").Length == 512);
        C("logic-syllogism", Reasoning.TryLogic(
            "all cats are animals, tom is a cat, is tom an animal") != null);
        C("offline-not-command", OfflineKnowledge.TryAnswer("open python") == null);
        C("offline-not-hologram", OfflineKnowledge.TryAnswer("show me earth") == null);
        C("fix-url", FixSuggestion("gold price", "https://example.com",
            "Web", 10).Contains("direct answer"));
        C("fix-tooljson", FixSuggestion("gold price",
            "{\"tool\":\"open_url\"}", "Ollama", 10).Contains("sanitize"));
        C("fix-long", FixSuggestion("hi", new string('x', 1500),
            "Ollama", 50).Contains("lomba"));
        C("health-range", HealthScore(null, dir).score is >= 0 and <= 100);
        C("benchmark-shape", BrainV5.Benchmark(
            Path.Combine(Path.GetTempPath(),
                "jarvis-reg-" + Guid.NewGuid().ToString("N")[..8])).score >= 80);
        C("status-v51", StatusText(dir).Contains("Brain v5.1"));
        return cases;
    }

    public static (int score, string report) Regression(string? dir = null)
    {
        var cases = RegressionCases(dir);
        int pass = cases.Count(c => c.ok);
        int score = (int)Math.Round(100.0 * pass / cases.Count);
        var s = Load(dir);
        string prev = s.RegressionScore >= 0
            ? $" Ager {s.RegressionScore}/100 ({s.RegressionDay})." : "";
        s.RegressionDay = DateTime.Now.ToString("yyyy-MM-dd");
        s.RegressionScore = score;
        Save(s, dir);
        string fails = string.Join(", ",
            cases.Where(c => !c.ok).Select(c => c.name).Take(10));
        return (score,
            $"Regression pack, Sir: {pass}/{cases.Count} pass = {score}/100.{prev}" +
            (fails.Length > 0 ? $" Fail: {fails}." : " Sob 100 case pass.") +
            " Offline/math/price/fuzzy/gate/router/vector sob check holo.");
    }

    // ---- brain health score ----
    public static (int score, string report) HealthScore(
        string? dbPath = null, string? dir = null)
    {
        var s51 = Load(dir);
        var s5 = BrainV5.Load(dir);
        var traces = BrainV5.Traces(dir, 500);
        double avgEval = traces.Count > 0 ? traces.Average(t => t.Eval) : 60;
        int bench = s5.LastBenchmarkScore >= 0 ? s5.LastBenchmarkScore : 70;
        int reg = s51.RegressionScore >= 0 ? s51.RegressionScore : 70;
        double fbRatio = s5.Good + s5.Bad == 0 ? 0.7
            : (double)s5.Good / (s5.Good + s5.Bad);
        int errors = Errors(dir, MaxErrors).Count;
        int gateTotal = s51.GatePassed + s51.GateBlocked;
        double gateRatio = gateTotal == 0 ? 0.9
            : (double)s51.GatePassed / gateTotal;
        int facts = 0;
        try { facts = new MemoryStore(dbPath).List(1000).Count; } catch { }
        double score =
            bench * 0.25 + reg * 0.25 + avgEval * 0.20 +
            fbRatio * 100 * 0.15 + gateRatio * 100 * 0.10 +
            Math.Min(facts, 50) / 50.0 * 100 * 0.05 -
            Math.Min(errors, 20) * 0.5;
        int total = (int)Math.Clamp(Math.Round(score), 0, 100);
        string verdict = total >= 85 ? "Brain khub mature, Sir."
            : total >= 70 ? "Brain valo, aro feedback/test dile mature hobe."
            : total >= 50 ? "Majhari. Gemini key + daily feedback lagbe."
            : "Durbol. Settings e AI key dao, 'brain regression' chalao.";
        return (total,
            $"Brain health, Sir: {total}/100. {verdict}\n" +
            $"- Benchmark {bench}/100, regression {reg}/100, avg eval {avgEval:0}/100\n" +
            $"- Feedback good {s5.Good} / bad {s5.Bad}, error notebook {errors} entries\n" +
            $"- Quality gate pass {s51.GatePassed} / block {s51.GateBlocked}, memory facts {facts}\n" +
            "- Mature korte: daily 'good/bad answer', 'brain regression', " +
            "'memory clean', cloud key.");
    }

    public static string StatusText(string? dir = null)
    {
        var s = Load(dir);
        var (health, _) = HealthScore(null, dir);
        return "Brain v5.1 maturity, Sir:\n" +
            $"- Health score: {health}/100 ('brain health')\n" +
            $"- Auto daily benchmark: {(s.LastAutoBenchmarkDay.Length > 0 ? s.LastAutoBenchmarkDay : "ajke cholbe")} " +
            $"({s.BenchmarkHistory.Count} diner history)\n" +
            $"- Error notebook: {Errors(dir, MaxErrors).Count} entries + fix suggestion ('error notebook')\n" +
            "- Memory clean/conflict: 'memory clean', delete approval diye\n" +
            $"- Feedback: 'good answer' / 'bad answer because <reason>' ({s.FeedbackReasons} reason note)\n" +
            "- Smart router: 'router decision <question>'\n" +
            $"- Quality gate: pass {s.GatePassed} / block {s.GateBlocked} ('quality gate')\n" +
            $"- Regression 100 Q&A: {(s.RegressionScore >= 0 ? s.RegressionScore + "/100 (" + s.RegressionDay + ")" : "chalao 'brain regression'")}";
    }

    public static async Task<(string tag, string reply)?> TryHandleAsync(
        string q, Func<ApprovalRequest, Task<bool>> approver,
        CancellationToken ct = default)
    {
        string t = q.Trim();
        string low = t.ToLowerInvariant().TrimEnd('.', '!', '?').Trim();

        if (low is "v5.1" or "brain v5.1" or "brain maturity" or
            "maturity status" or "brain mature")
            return ("Brain5.1", StatusText());
        if (low is "brain health" or "health score" or "brain score" or
            "maturity score")
            return ("Health", HealthScore().report);
        if (low is "error notebook" or "brain errors" or "mistake notebook brain" or
            "error list" or "fix suggestions")
            return ("Errors", ErrorNotebookText());
        if (low is "brain regression" or "regression test" or
            "regression pack" or "100 test" or "brain 100 test")
            return ("Regression", Regression().report);
        if (low is "quality gate" or "answer gate" or "gate status")
            return ("Gate", QualityGateText());
        if (low is "memory clean" or "clean memory brain" or
            "memory conflict" or "memory health")
            return ("Memory", MemoryCleanText());
        if (low is "memory clean delete" or "clean memory delete")
        {
            var (report, dupIds) = BrainV5.Consolidate();
            if (dupIds.Count == 0)
                return ("Memory", MemoryCleanText() +
                    "\nDelete korar duplicate nai, Sir.");
            if (!await approver(new ApprovalRequest("brain51_memory_clean", 2,
                    $"Delete {dupIds.Count} duplicate memories?\n" + report,
                    "memory clean")))
                return ("Memory", "Approve pao ni, kichu delete kori ni, Sir.");
            var store = new MemoryStore();
            int deleted = 0;
            foreach (long id in dupIds)
            {
                var fact = store.List(1000).FirstOrDefault(f => f.Id == id);
                if (fact != null) deleted += store.Forget(fact.Fact) > 0 ? 1 : 0;
            }
            return ("Memory", $"Memory clean holo, Sir: {deleted} duplicate delete. " +
                "Asol fact ache.");
        }
        var routerM = Regex.Match(t,
            @"^(?:router decision|which model|model decision)(?:\s+(.+))?$",
            RegexOptions.IgnoreCase);
        if (routerM.Success)
            return ("Router", RouterDecisionText(
                routerM.Groups[1].Success ? routerM.Groups[1].Value.Trim() : ""));
        var badM = Regex.Match(t,
            @"^(?:bad answer|wrong answer|kharap answer)(?:\s+because\s+(.+))?$",
            RegexOptions.IgnoreCase);
        if (badM.Success)
            return ("Learn", FeedbackStrong(false,
                badM.Groups[1].Success ? badM.Groups[1].Value.Trim() : ""));
        var goodM = Regex.Match(t,
            @"^(?:good answer|valo answer|bhalo answer)(?:\s+because\s+(.+))?$",
            RegexOptions.IgnoreCase);
        if (goodM.Success)
            return ("Learn", FeedbackStrong(true,
                goodM.Groups[1].Success ? goodM.Groups[1].Value.Trim() : ""));
        if (low is "auto benchmark" or "daily benchmark" or
            "benchmark history")
        {
            var s = Load();
            string hist = s.BenchmarkHistory.Count == 0 ? "history nai"
                : string.Join(", ", s.BenchmarkHistory.TakeLast(7));
            return ("Benchmark",
                $"Auto daily benchmark, Sir: protidin first khulle nije chole. " +
                $"Last: {(s.LastAutoBenchmarkDay.Length > 0 ? s.LastAutoBenchmarkDay : "ajke")}. " +
                $"History: {hist}.");
        }
        return null;
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        string dir = Path.Combine(Path.GetTempPath(),
            "jarvis-brain51-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            // Auto benchmark once per day.
            string? first = MaybeAutoBenchmark(dir);
            C("auto-benchmark-first", first != null &&
                first.Contains("/100"));
            C("auto-benchmark-once", MaybeAutoBenchmark(dir) == null);
            C("benchmark-history", Load(dir).BenchmarkHistory.Count == 1);
            // Error notebook from bad trace.
            BrainV5.Record("what is the gold price", "https://example.com",
                "Web", 0, dir);
            string fb = FeedbackStrong(false, "url diso, price dao ni", dir);
            C("feedback-reason", fb.Contains("Reason note") &&
                fb.Contains("Error notebook"));
            C("error-notebook", Errors(dir).Count >= 1 &&
                Errors(dir)[0].Fix.Contains("direct answer"));
            C("error-text", ErrorNotebookText(dir).Contains("Error notebook"));
            C("feedback-good-reason", FeedbackStrong(true, "short chilo", dir)
                .Contains("Reason note"));
            // Quality gate.
            C("gate-pass", GateAllows("what is dns",
                "DNS turns website names into IP addresses, Sir.", dir));
            C("gate-block-url", !GateAllows("gold price",
                "https://example.com", dir));
            C("gate-counts", Load(dir).GatePassed >= 1 &&
                Load(dir).GateBlocked >= 1);
            C("gate-text", QualityGateText(dir).Contains("quality gate"));
            // Smart router.
            C("router-price", RouterDecision("gold price", dir, false)
                .route == "Price/Web");
            C("router-math", RouterDecision("calculate 2+3", dir, false)
                .route == "Local solver");
            C("router-offline", RouterDecision("what is dns", dir, false)
                .route == "Offline");
            C("router-text", RouterDecisionText("what is dns", dir)
                .Contains("Router decision"));
            // Memory clean/conflict.
            string db = Path.Combine(dir, "t.db");
            var store = new MemoryStore(db);
            store.Remember("Sir is learning network pentesting");
            store.Remember("Sir is learning network pentesting deeply");
            store.Remember("Sir likes tea");
            C("memory-clean", MemoryCleanText(db, dir)
                .Contains("Memory clean check"));
            // Regression 100 pack.
            var cases = RegressionCases(dir);
            C("regression-100-count", cases.Count == 100);
            var (rscore, rreport) = Regression(dir);
            if (!(rscore >= 90 && rreport.Contains("/100")))
                f.Add($"regression-score[{rscore} " +
                    string.Join(",", cases.Where(c => !c.ok)
                        .Select(c => c.name).Take(8)) + "]");
            // Health + status.
            var (health, hreport) = HealthScore(db, dir);
            C("health", health is >= 0 and <= 100 &&
                hreport.Contains("Brain health"));
            C("status", StatusText(dir).Contains("Brain v5.1"));
            // Commands.
            var handled = TryHandleAsync("brain health",
                _ => Task.FromResult(false)).GetAwaiter().GetResult();
            C("command-health", handled?.reply.Contains("Brain health") == true);
            var handled51 = TryHandleAsync("v5.1",
                _ => Task.FromResult(false)).GetAwaiter().GetResult();
            C("command-v51", handled51?.reply.Contains("Brain v5.1") == true);
            var none = TryHandleAsync("what is gravity",
                _ => Task.FromResult(false)).GetAwaiter().GetResult();
            C("command-passthrough", none == null);
            // Secret scrub in notebook.
            BrainV5.Record("my password is hunter2x", "https://example.com",
                "Web", 0, dir);
            SyncErrors(dir);
            C("error-secret-scrub", !Errors(dir, MaxErrors)
                .Any(e => e.Q.Contains("hunter2x")));
        }
        catch (Exception ex) { f.Add("exception:" + ex.GetType().Name +
            ":" + Clean(ex.Message, 120)); }
        finally { try { Directory.Delete(dir, true); } catch { } }
        return f;
    }
}
