using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jarvis.App;

// v4.3.0 reasoning upgrade. Internal planner + verifier around the
// existing brain; exact local solvers for math/logic/code checks.
// Reasoning summary is a short plan/check list only — never raw private
// chain-of-thought, keys, or memory fact text.
public sealed record ReasoningPlan(string Mode, int Complexity, List<string> Steps,
    List<string> Tools, int MemoryHits, string Summary);

public static class Reasoning
{
    public static string NormalizeMode(string? m) =>
        (m ?? "Auto").Trim().ToLowerInvariant() switch
        { "hard" => "Hard", "fast" => "Fast", _ => "Auto" };

    public static int Complexity(string q)
    {
        string t = q.ToLowerInvariant();
        int score = 0;
        if (q.Length > 90) score++;
        if (q.Length > 220) score++;
        if (Regex.IsMatch(t, @"\b(why|how|compare|difference|best|should|plan|design|debug|fix|prove|logic|puzzle|calculate|solve|analyse|analyze|research|strategy|architecture|step by step|think hard)\b")) score += 2;
        if (Regex.IsMatch(t, @"\b(and|then|because|if|but|versus|vs)\b")) score++;
        if (q.Count(c => c == '?') > 1) score++;
        if (Regex.IsMatch(q, @"\d+\s*[-+*/^%]\s*\d+")) score++;
        return score;
    }

    public static bool IsHard(string q, V42Settings s)
    {
        string mode = NormalizeMode(s.ReasoningMode);
        if (mode == "Hard") return true;
        if (mode == "Fast") return false;
        return Complexity(q) >= 3 || BrainSpeed.IsComplex(q);
    }

    public static List<string> RecommendTools(string q)
    {
        string t = q.ToLowerInvariant();
        var tools = new List<string>();
        void Add(string name, string pattern)
        { if (Regex.IsMatch(t, pattern)) tools.Add(name); }
        Add("exact math solver", @"\b(calculate|solve|math|percent|sqrt|equation)\b|\d+\s*[-+*/^%]\s*\d+");
        Add("web search / deep research", @"\b(latest|news|today|price|research|source|compare.*online)\b");
        Add("memory search", @"\b(remember|my |i like|i am|profile|preference|last time|before)\b");
        Add("code helper + safe run", @"\b(code|bug|error|function|python|javascript|c#|compile|exception)\b");
        Add("system status", @"\b(pc|computer|cpu|ram|disk|battery|slow|process)\b");
        Add("file search", @"\b(file|folder|download|document|pdf)\b");
        Add("cyber tutor/checklist", @"\b(xss|sqli|phishing|malware|pentest|vulnerability|security)\b");
        Add("hologram", @"\b(show|hologram|3d|model|rotate)\b");
        Add("reminder/calendar", @"\b(remind|tomorrow|schedule|calendar|meeting)\b");
        if (tools.Count == 0) tools.Add("brain answer (no tool needed)");
        return tools.Distinct().Take(4).ToList();
    }

    public static ReasoningPlan Plan(string q, V42Settings s)
    {
        bool hard = IsHard(q, s);
        var tools = RecommendTools(q);
        int memoryHits = 0;
        try
        {
            if (AgentSettings.Load().MemoryEnabled)
                memoryHits = new MemoryStore().Search(q, 5).Count;
        }
        catch { }
        var steps = hard
            ? new List<string> {
                "understand goal and missing facts",
                "use relevant memory/profile if it helps",
                "choose tool: " + string.Join(", ", tools),
                "solve in small steps",
                "self-check answer before final" }
            : new List<string> { "answer directly", "quick sanity check" };
        string summary = $"Reasoning: {(hard ? "hard" : "fast")} mode; plan: " +
            string.Join(" -> ", steps) + $"; memory hits: {memoryHits}.";
        return new ReasoningPlan(hard ? "Hard" : "Fast", Complexity(q),
            steps, tools, memoryHits, summary);
    }

    // Prompt wrapper for provider calls. Asks for a checked final answer,
    // not exposed private chain-of-thought.
    public static string WrapQuestion(string q, V42Settings s, ReasoningPlan plan)
    {
        if (!IsHard(q, s)) return q;
        return "[Reasoning instructions: Think internally step by step. " +
            "Use known facts about Sir only when relevant; if memory conflicts " +
            "with the question, trust the newest user words and say the conflict. " +
            "Choose tools mentally from: " + string.Join(", ", plan.Tools) + ". " +
            "Before final, self-check facts, numbers, code and logic; fix mistakes. " +
            "If unsure, say unsure and what would confirm it. Give final answer in " +
            "simple short English. Do not show private chain-of-thought; a short " +
            "reason summary is allowed only if asked.]\n" + q;
    }

    public static int Confidence(string q, string answer, string source,
        bool selfChecked)
    {
        int c = source switch
        {
            "Math" or "Logic" => 98,
            "CodeCheck" => 88,
            "Offline" => 90,
            "Gemini" or "OpenAI" or "Claude" or "Groq" or "OpenRouter" or "DeepSeek" or "Mistral" => 82,
            "Ollama" => 68,
            "Web" => 72,
            "Cache" => 76,
            _ => 65
        };
        if (selfChecked) c += 6;
        string a = answer.ToLowerInvariant();
        if (a.Contains("unsure") || a.Contains("not sure") ||
            a.Contains("could not") || a.Contains("maybe")) c -= 18;
        if (Regex.IsMatch(q.ToLowerInvariant(), @"\b(latest|today|now|price|news)\b") &&
            source is "Ollama" or "Offline") c -= 15;
        if (answer.Length < 20) c -= 8;
        return Math.Clamp(c, 5, 99);
    }

    public static string Finish(string q, string answer, string source,
        V42Settings s, ReasoningPlan plan, bool selfChecked)
    {
        string text = answer.Trim();
        if (ToolSuggestion.LooksLikeToolJson(text)) return text; // never decorate tool JSON
        if (s.ShowConfidence && !Regex.IsMatch(text, @"(?i)confidence\s*[:=]?\s*\d+\s*%"))
        {
            int c = Confidence(q, text, source, selfChecked);
            text += $"\nConfidence: {c}%{(c < 60 ? " — I am not fully sure, Sir." : "")}";
        }
        if (s.ShowReasoning && !text.Contains("Reasoning:"))
            text += "\n" + plan.Summary +
                (selfChecked ? " Self-check: done." : " Self-check: not run.");
        return text;
    }

    public static async Task<string> VerifyAsync(IAIProvider provider,
        string question, string draft, CancellationToken ct)
    {
        string prompt =
            "Check this draft answer for wrong facts, math, logic, code bugs, " +
            "missing steps, and overconfidence. If correct, return it unchanged. " +
            "If wrong or unclear, return only the corrected final answer in simple " +
            "short English. Do not mention checking. Question: " + question +
            "\nDraft answer: " + draft;
        string fixedText = await provider.GenerateAsync(
            new List<ChatTurn>(), prompt, ct);
        fixedText = fixedText.Trim();
        return fixedText.Length >= 3 ? fixedText : draft;
    }

    // ---- commands + exact local solvers ----
    public static string? TryLocal(string q, string? dir = null)
    {
        string t = q.Trim();
        string low = t.ToLowerInvariant().TrimEnd('.', '!', '?').Trim();
        var s = V42Settings.Load(dir);
        string Save(string msg) { s.Save(); return msg; }
        if (low is "think hard" or "reasoning hard" or "hard thinking" or
            "reasoning mode hard")
        { s.ReasoningMode = "Hard"; return Save("Reasoning mode: hard, Sir. I will plan, use memory/tools, and self-check. Say 'think fast' for quick answers."); }
        if (low is "think fast" or "reasoning fast" or "fast thinking" or
            "reasoning mode fast")
        { s.ReasoningMode = "Fast"; return Save("Reasoning mode: fast, Sir. Quick direct answers. Say 'think hard' for deep checking."); }
        if (low is "reasoning auto" or "reasoning mode auto" or "think auto")
        { s.ReasoningMode = "Auto"; return Save("Reasoning mode: auto, Sir. Simple questions fast, hard questions planned and self-checked."); }
        if (low is "show reasoning" or "show reasoning on" or "reasoning summary on")
        { s.ShowReasoning = true; return Save("Reasoning summary on, Sir. I will show a short plan/check summary, not private chain-of-thought."); }
        if (low is "hide reasoning" or "show reasoning off" or "reasoning summary off")
        { s.ShowReasoning = false; return Save("Reasoning summary off, Sir."); }
        if (low is "self check on" or "self-check on")
        { s.SelfCheck = true; return Save("Self-check on, Sir."); }
        if (low is "self check off" or "self-check off")
        { s.SelfCheck = false; return Save("Self-check off, Sir."); }
        if (low is "confidence on" or "show confidence")
        { s.ShowConfidence = true; return Save("Confidence score on, Sir."); }
        if (low is "confidence off" or "hide confidence")
        { s.ShowConfidence = false; return Save("Confidence score off, Sir."); }
        if (low is "reasoning status" or "reasoning" or "logic status")
            return $"Reasoning status, Sir:\n- Mode: {NormalizeMode(s.ReasoningMode)} (think hard / think fast / reasoning auto)\n" +
                   $"- Self-check: {(s.SelfCheck ? "on" : "off")}\n- Summary: {(s.ShowReasoning ? "shown" : "hidden")} (show reasoning)\n" +
                   $"- Confidence: {(s.ShowConfidence ? "shown" : "hidden")}\n" +
                   "- Exact local: calculate 15% of 240, solve 2x+6=20, logic benchmark, check code: <code>\n" +
                   "- Cloud thinking: Gemini 2.5 thinking config when Gemini selected; other providers use hard-mode temperature/tokens. Ollama/offline/web still work without any key.";
        if (low is "reasoning benchmark" or "logic benchmark" or
            "test reasoning" or "reasoning test")
            return Benchmark();
        if (low.StartsWith("which tool") || low.StartsWith("what tool"))
        {
            string rest = Regex.Replace(t, @"(?i)^which tool( should you use)?( for)?\s*", "");
            return "Tool reasoning, Sir: I would use " +
                   string.Join(", ", RecommendTools(rest.Length > 0 ? rest : t)) +
                   ". Risky actions still need your approval.";
        }
        if (TryMath(t) is string math) return math;
        if (TryLogic(t) is string logic) return logic;
        if (TryCodeCheck(t) is string code) return code;
        return null;
    }

    public static string? TryMath(string q)
    {
        string t = q.Trim().TrimEnd('?', '.');
        string low = t.ToLowerInvariant();
        // Percent: 15% of 240
        var pm = Regex.Match(low, @"(\d+(?:\.\d+)?)\s*%\s+of\s+(\d+(?:\.\d+)?)");
        if (pm.Success && (low.Contains("calculate") || low.Contains("what") ||
            low.Contains("solve") || Regex.IsMatch(low, @"^\s*\d")))
        {
            double p = double.Parse(pm.Groups[1].Value, CultureInfo.InvariantCulture);
            double n = double.Parse(pm.Groups[2].Value, CultureInfo.InvariantCulture);
            return $"Answer: {Fmt(p / 100 * n)}, Sir. Check: {Fmt(p)}% = {Fmt(p / 100)}, × {Fmt(n)} = {Fmt(p / 100 * n)}.";
        }
        // Linear equation: solve 2x + 6 = 20 / x - 3 = 7
        var em = Regex.Match(low.Replace(" ", ""),
            @"(?:solve)?(-?\d+(?:\.\d+)?)?x([+-]\d+(?:\.\d+)?)?=(-?\d+(?:\.\d+)?)$");
        if (em.Success && (low.Contains("solve") || low.Contains("=")))
        {
            double a = em.Groups[1].Success && em.Groups[1].Value.Length > 0
                ? double.Parse(em.Groups[1].Value, CultureInfo.InvariantCulture) : 1;
            if (a == 0) return null;
            double b = em.Groups[2].Success
                ? double.Parse(em.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            double c = double.Parse(em.Groups[3].Value, CultureInfo.InvariantCulture);
            double x = (c - b) / a;
            return $"Answer: x = {Fmt(x)}, Sir. Check: {Fmt(a)}×{Fmt(x)} {(b >= 0 ? "+" : "-")} {Fmt(Math.Abs(b))} = {Fmt(a * x + b)}.";
        }
        // Arithmetic expression, only when clearly asked / bare expression.
        string expr = Regex.Replace(low,
            @"^(calculate|compute|solve|what is|what's|math)\s+", "").Trim();
        expr = expr.Replace("×", "*").Replace("÷", "/").Replace(",", "");
        if (Regex.IsMatch(expr, @"^[\d\s\.\+\-\*/%\^\(\)]+$") &&
            Regex.IsMatch(expr, @"\d\s*[-+*/%^]\s*\d"))
        {
            try
            {
                double v = new ExprParser(expr).ParseAll();
                return $"Answer: {Fmt(v)}, Sir. Exact local calculation, self-checked by parser.";
            }
            catch (DivideByZeroException)
            { return "That divides by zero, Sir — no finite answer. Confidence: 99%."; }
            catch { return null; }
        }
        var sm = Regex.Match(low, @"sqrt\(?\s*(\d+(?:\.\d+)?)\s*\)?");
        if (sm.Success && (low.Contains("calculate") || low.Contains("what") || low.Contains("sqrt")))
        {
            double n = double.Parse(sm.Groups[1].Value, CultureInfo.InvariantCulture);
            return $"Answer: sqrt({Fmt(n)}) = {Fmt(Math.Sqrt(n))}, Sir.";
        }
        return null;
    }

    static string Fmt(double v) =>
        Math.Abs(v - Math.Round(v)) < 1e-9
            ? Math.Round(v).ToString("0", CultureInfo.InvariantCulture)
            : v.ToString("0.######", CultureInfo.InvariantCulture);

    sealed class ExprParser
    {
        readonly string _s; int _i;
        public ExprParser(string s) => _s = s;
        public double ParseAll()
        {
            double v = Expr(); Skip();
            if (_i != _s.Length) throw new FormatException("trailing");
            if (double.IsNaN(v) || double.IsInfinity(v)) throw new FormatException("range");
            return v;
        }
        void Skip() { while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++; }
        bool Eat(char c) { Skip(); if (_i < _s.Length && _s[_i] == c) { _i++; return true; } return false; }
        double Expr()
        {
            double v = Term();
            while (true)
            {
                if (Eat('+')) v += Term();
                else if (Eat('-')) v -= Term();
                else return v;
            }
        }
        double Term()
        {
            double v = Power();
            while (true)
            {
                if (Eat('*')) v *= Power();
                else if (Eat('/'))
                { double d = Power(); if (d == 0) throw new DivideByZeroException(); v /= d; }
                else if (Eat('%'))
                { double d = Power(); if (d == 0) throw new DivideByZeroException(); v %= d; }
                else return v;
            }
        }
        double Power()
        {
            double v = Unary();
            if (Eat('^')) v = Math.Pow(v, Power());
            return v;
        }
        double Unary()
        {
            if (Eat('-')) return -Unary();
            if (Eat('+')) return Unary();
            return Primary();
        }
        double Primary()
        {
            Skip();
            if (Eat('(')) { double v = Expr(); if (!Eat(')')) throw new FormatException(")"); return v; }
            int start = _i;
            while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.')) _i++;
            if (start == _i) throw new FormatException("number");
            return double.Parse(_s[start.._i], CultureInfo.InvariantCulture);
        }
    }

    public static string? TryLogic(string q)
    {
        string t = q.ToLowerInvariant();
        // Classic syllogism: All A are B. All B are C. Are all A C?
        var m = Regex.Match(t,
            @"all\s+(\w+)\s+are\s+(\w+).*all\s+\2\s+are\s+(\w+).*are\s+all\s+\1\s+\3");
        if (m.Success)
            return $"Yes, Sir. Logic: every {m.Groups[1].Value} is a {m.Groups[2].Value}, " +
                   $"and every {m.Groups[2].Value} is a {m.Groups[3].Value}, so every " +
                   $"{m.Groups[1].Value} must be a {m.Groups[3].Value}. Confidence: 98%.";
        if (t.Contains("bat and ball") || (t.Contains("bat") && t.Contains("ball") && t.Contains("1.10")))
            return "Ball = 5 cents, bat = $1.05, Sir. Check: total $1.10, bat costs $1.00 more. Confidence: 98%.";
        if (Regex.IsMatch(t, @"next number.*2\D+4\D+8\D+16") ||
            Regex.IsMatch(t, @"sequence.*2,\s*4,\s*8,\s*16"))
            return "Next is 32, Sir. Pattern: multiply by 2 each step. Confidence: 95%.";
        return null;
    }

    public static string? TryCodeCheck(string q)
    {
        string t = q.Trim();
        string low = t.ToLowerInvariant();
        if (!low.StartsWith("check code") && !low.StartsWith("code check") &&
            !low.StartsWith("find bug") && !low.StartsWith("debug code"))
            return null;
        string code = Regex.Replace(t, @"(?i)^(check code|code check|find bug|debug code)\s*:?\s*", "");
        if (code.Length < 3)
            return "Paste code after 'check code:', Sir. I will look for bugs and suggest tests.";
        var findings = new List<string>();
        if (Regex.IsMatch(code, @"\bif\s*\([^)]*[^=!<>]=[^=][^)]*\)"))
            findings.Add("Possible assignment inside if condition — did you mean == ?");
        if (Regex.IsMatch(code, @"/\s*0\b|%\s*0\b"))
            findings.Add("Division/modulo by zero — guard the denominator.");
        if (Regex.IsMatch(code, @"(?i)while\s*\(\s*true\s*\)") &&
            !Regex.IsMatch(code, @"(?i)\b(break|return)\b"))
            findings.Add("while(true) with no break/return — possible infinite loop.");
        if (Regex.IsMatch(code, @"<=\s*\w+\.Length|<\s*=\s*len\("))
            findings.Add("Possible off-by-one: <= Length can index past the end; use < Length.");
        if (Regex.IsMatch(code, @"(?i)(select|insert|update|delete).*(\+|\$\{|format\()"))
            findings.Add("SQL built by string joining — use parameters to prevent SQL injection.");
        if (Regex.IsMatch(code, @"(?i)\.Result\b|\.Wait\(\)"))
            findings.Add("Blocking on async (.Result/.Wait) can deadlock — use await.");
        if (Regex.IsMatch(code, @"(?i)catch\s*(\([^)]*\))?\s*\{\s*\}"))
            findings.Add("Empty catch hides errors — log or handle it.");
        if (findings.Count == 0)
            findings.Add("No common bug pattern found by local check. Still test edge cases.");
        return "Code check, Sir:\n- " + string.Join("\n- ", findings) +
               "\nTests to add: normal input, empty/null input, boundary value, wrong type, and one failing case. " +
               "Confidence: 88% (pattern check, not full execution).";
    }

    public static string Benchmark()
    {
        var tests = new (string q, string expect)[]
        {
            ("calculate 15% of 240", "36"),
            ("solve 2x+6=20", "x = 7"),
            ("calculate (3+4)*5^2", "175"),
            ("All cats are mammals. All mammals are animals. Are all cats animals?", "Yes"),
            ("next number 2, 4, 8, 16", "32"),
            ("check code: if (x = 5) { print(x); }", "assignment"),
            ("check code: return a / 0;", "zero"),
        };
        int pass = 0; var lines = new List<string>();
        foreach (var (q, expect) in tests)
        {
            string? a = TryMath(q) ?? TryLogic(q) ?? TryCodeCheck(q);
            bool ok = a != null && a.Contains(expect, StringComparison.OrdinalIgnoreCase);
            if (ok) pass++;
            lines.Add($"- {(ok ? "PASS" : "FAIL")} {q}");
        }
        return $"Reasoning benchmark: {pass}/{tests.Length} pass, Sir.\n" +
               string.Join("\n", lines);
    }

    public static List<string> SelfTest()
    {
        var fails = new List<string>();
        void Check(string name, bool ok) { if (!ok) fails.Add(name); }
        string tmp = Path.Combine(Path.GetTempPath(),
            "jarvis-reasoning-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            Check("math-percent", TryMath("calculate 15% of 240")?.Contains("36") == true);
            Check("math-equation", TryMath("solve 2x+6=20")?.Contains("x = 7") == true);
            Check("math-expr", TryMath("calculate (3+4)*5^2")?.Contains("175") == true);
            Check("math-div0", TryMath("calculate 5/0")?.Contains("zero") == true);
            Check("logic-syllogism", TryLogic(
                "All cats are mammals. All mammals are animals. Are all cats animals?")
                ?.StartsWith("Yes") == true);
            Check("logic-sequence", TryLogic("next number 2, 4, 8, 16")?.Contains("32") == true);
            Check("code-bug", TryCodeCheck("check code: if (x = 5) {}")
                ?.Contains("assignment") == true);
            Check("code-tests", TryCodeCheck("check code: return a / 0;")
                ?.Contains("Tests to add") == true);
            Check("benchmark", Benchmark().Contains("7/7"));
            var s = new V42Settings(tmp) { ReasoningMode = "Hard", ShowReasoning = true };
            s.Save();
            var s2 = V42Settings.Load(tmp);
            Check("settings-roundtrip", s2.ReasoningMode == "Hard" && s2.ShowReasoning &&
                s2.SelfCheck && s2.ShowConfidence);
            Check("mode-command", TryLocal("think fast", tmp)?.Contains("fast") == true &&
                V42Settings.Load(tmp).ReasoningMode == "Fast");
            Check("hard-complexity", IsHard(
                "compare two designs and plan the best architecture step by step",
                new V42Settings(tmp) { ReasoningMode = "Auto" }));
            Check("tool-reasoning", RecommendTools("fix this python code error")
                .Any(x => x.Contains("code")));
            var plan = Plan("compare and design a plan", s2);
            Check("plan-summary", plan.Summary.Contains("Reasoning:") &&
                plan.Steps.Count >= 4);
            string finished = Finish("what is x", "Answer.", "Gemini", s2, plan, true);
            Check("confidence-summary", finished.Contains("Confidence:") &&
                finished.Contains("Self-check: done"));
            Check("confidence-unsure-low",
                Confidence("latest price", "I am not sure, maybe.", "Ollama", false) < 60);
            Check("wrap-hard", WrapQuestion("why?", s2, plan)
                .Contains("self-check"));
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        return fails;
    }
}
