using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.App;

// v2.6 understanding fix. Root bug: "are you able to search anything from
// online" went to the brain, the small local model replied with tool JSON
// (search_files "online search") and it executed. Rule now: QUESTIONS go
// to the brain / capability answer first and can NEVER trigger a tool.
// A brain tool suggestion only runs for clear command-like input, and its
// arguments must be sane (a file search needs a filename-like query).

public enum RouteKind { Question, Command, WebSearch, Capability }

public static class Router
{
    static string Norm(string q) =>
        Regex.Replace(q.Trim().ToLowerInvariant(), @"\s+", " ").TrimEnd('.', '!', '?').Trim();

    // Clear command verbs that may run a tool (local intent or suggestion).
    static readonly string[] CommandStarts =
    {
        "open ", "close ", "list ", "show downloads", "show desktop", "show documents",
        "search file", "find file", "volume", "brightness", "mute", "unmute",
        "lock", "sleep pc", "shutdown", "shut down", "restart pc", "reboot",
        "remind me", "set timer", "timer ", "add note", "note ", "create file",
        "delete file", "take a screenshot", "screenshot", "system status",
        "disk space", "top process", "network status", "tools", "run skill",
        "run plugin", "agent:", "morning briefing", "system checkup",
        "security status", "listening ports", "scan ", "hash file", "check file",
        "generate password", "password strength", "encode", "decode", "jwt",
        "dns lookup", "startup programs", "installed apps", "wifi info",
        "public ip", "event logs", "audit log", "network map", "list plugins",
        "list skills", "list tasks", "cancel task", "resume task", "focus mode",
        "remember that", "forget", "export memory", "search memory",
        "search chats", "summarise today", "summarize today", "quiz",
        "lab checklist", "backup jarvis", "health check", "autostart",
        "safe mode", "window mode", "full screen", "fullscreen", "minimize",
        "quit", "chat", "show chat", "hide chat", "theme", "setup", "version",
        "about", "update check", "restore", "explain phishing", // cyber tutor intents
        "brain status", "ollama status", "check brain",
    };

    public static bool IsCommandLike(string q)
    {
        string t = Norm(Fuzzy.Fix(q));
        t = Regex.Replace(t, @"^(jarvis[, ]+|please |can you |could you |will you )", "");
        return CommandStarts.Any(c => t == c.Trim() || t.StartsWith(c));
    }

    public static bool IsQuestion(string q)
    {
        string t = Norm(Fuzzy.Fix(q));
        if (IsCommandLike(q)) return false;
        if (q.Trim().EndsWith("?")) return true;
        return Regex.IsMatch(t,
            @"^(are you|can you|could you|do you|will you|what|why|how|when|where|who|which|is it|is there|explain|tell me|describe|define|meaning of)\b");
    }

    public static RouteKind Classify(string q)
    {
        if (CapabilityAnswer(q) != null) return RouteKind.Capability;
        if (WebIntent.Parse(q) != null) return RouteKind.WebSearch;
        if (IsQuestion(q)) return RouteKind.Question;
        if (IsCommandLike(q)) return RouteKind.Command;
        return RouteKind.Question; // unsure -> talk, never a wrong tool
    }

    // Built-in capability answers: never depend on a small model guessing.
    public static string? CapabilityAnswer(string q)
    {
        string t = Norm(q);
        bool asks = Regex.IsMatch(t,
            @"^(are you able|are you|can you|could you|do you|will you|is it possible)") ||
            t.Contains("able to") || t is "what can you do" or "help";
        if (!asks) return null;
        if (t.Contains("online") || t.Contains("internet") || t.Contains("web") ||
            t.Contains("google") || t.Contains("search"))
            return "Yes, Sir. I can search online now. Say: search online <topic>, " +
                   "for example 'search online latest cyber security news'. " +
                   "I show top results with links. No internet = I say so honestly.";
        if (t.Contains("hologram") || t.Contains("3d") || t.Contains("show"))
            return "Yes, Sir. Say 'show me a car' (50 objects: car, rocket, train, castle, penguin, " +
                   "Earth, Taj Mahal and more), drag to rotate, wheel to zoom, 'make it red', 'core'. " +
                   "You can also import your own .glb model.";
        if (t.Contains("voice") || t.Contains("talk") || t.Contains("listen") || t.Contains("speak"))
            return "Yes, Sir. Click the mic or hold Space and talk. I listen locally (Whisper) " +
                   "and speak back (Piper). Just say 'Jarvis' then your command — wake word is on, pauses under 30% battery.";
        if (t.Contains("screen") || t.Contains("error"))
            return "Yes, Sir. Ask 'what is on my screen' or 'explain this error'. " +
                   "I ask your approval every time, hide myself, look once, and never save the picture.";
        if (t.Contains("file") || t.Contains("pdf") || t.Contains("photo") || t.Contains("read"))
            return "Yes, Sir. Drag a txt, code, PDF or photo onto Jarvis, or tap the paperclip. " +
                   "I read and summarise it. I never run dropped files.";
        if (t.Contains("remember") || t.Contains("memory"))
            return "Yes, Sir. Say 'remember that I like tea', 'what do you remember', " +
                   "'search memory tea', or 'forget tea'.";
        if (t.Contains("open") || t.Contains("control") || t.Contains("pc") || t.Contains("computer"))
            return "Yes, Sir. I can open apps/folders, volume, reminders, notes, file search, " +
                   "system and security status. Sensitive actions ask Approve/Deny first. " +
                   "No free shell commands, ever.";
        if (t is "what can you do" or "help")
            return "I can chat and answer questions, search online (say 'search online <topic>'), " +
                   "show 61 hologram objects (drag rotate), talk by voice or say Jarvis, read dropped files/PDF/photos, " +
                   "look at your screen with approval, remember facts, set reminders, " +
                   "control this PC safely, and check security. Say 'tools' for the full list, Sir.";
        return null;
    }

    // v5.4: a brain tool suggestion must MATCH what the user actually
    // asked. Before, any command-like text ("open notepad") let the
    // brain run any L0/L1 tool with invented arguments (open_url to a
    // site never named, volume change, file search for other words)
    // with no approval. Now:
    //   Allow   - clear command naming this tool + its arguments:
    //             L0/L1 may run without approval.
    //   Confirm - command-like, but tool/args do not clearly match:
    //             caller must ask Approve/Deny with the exact tool+args
    //             (L2 tools already ask inside ToolExecutor).
    //   Refuse  - question, unknown/blocked tool, private URL, or a
    //             destructive (L2) tool the user did not ask for.
    public enum SuggestionDecision { Allow, Confirm, Refuse }

    static HashSet<string> Tokens(string text) =>
        Regex.Split(Norm(text), @"[^a-z0-9]+")
            .Where(w => w.Length > 0).ToHashSet();

    // Every significant argument word must appear in the user's words.
    static bool ArgInText(string arg, HashSet<string> userTokens)
    {
        var words = Regex.Split(arg.ToLowerInvariant(), @"[^a-z0-9]+")
            .Where(w => w.Length >= 2 &&
                        w is not ("the" or "file" or "folder" or "app"))
            .ToList();
        return words.Count > 0 && words.All(userTokens.Contains);
    }

    static string Arg(IReadOnlyDictionary<string, string> args,
        params string[] keys)
    {
        foreach (string k in keys)
            if (args.TryGetValue(k, out var v) && v.Trim().Length > 0)
                return v.Trim();
        return "";
    }

    public static SuggestionDecision DecideSuggestion(string userText,
        string tool, IReadOnlyDictionary<string, string> args,
        out string reason)
    {
        reason = "";
        tool = (tool ?? "").Trim().ToLowerInvariant();
        if (tool is "shell" or "powershell" or "cmd" or "run_command" or
            "install_software" or "admin_action")
        { reason = "shell-blocked"; return SuggestionDecision.Refuse; }
        if (!ToolRegistry.All.TryGetValue(tool, out var def) || def.Level >= 3)
        { reason = "unknown-or-blocked-tool"; return SuggestionDecision.Refuse; }
        if (IsQuestion(userText) || !IsCommandLike(userText))
        { reason = "question-not-command"; return SuggestionDecision.Refuse; }

        string t = Norm(Fuzzy.Fix(userText));
        t = Regex.Replace(t, @"^(jarvis[, ]+|please |can you |could you |will you )", "");
        var tok = Tokens(t);
        bool Has(params string[] words) => words.Any(tok.Contains);
        bool Phrase(params string[] phrases) =>
            phrases.Any(p => t.Contains(p));

        bool match = tool switch
        {
            "open_app" => Has("open", "launch", "start") &&
                ArgInText(Arg(args, "app"), tok),
            "open_folder" => Has("open", "show") &&
                ArgInText(Arg(args, "folder"), tok),
            "list_folder" => Has("list", "show") &&
                ArgInText(Arg(args, "folder"), tok),
            "search_files" => Phrase("search file", "find file",
                    "search for", "find for") &&
                FilenameLike(Arg(args, "query")) &&
                ArgInText(Arg(args, "query"), tok),
            "open_url" => UrlMatches(t, Arg(args, "url"), out reason),
            "volume" => VolumeMatches(t, tok, args),
            "brightness" => Has("brightness") &&
                (Arg(args, "action") is "up" or "down"
                    ? tok.Contains(Arg(args, "action"))
                    : Arg(args, "percent").Length > 0 &&
                      tok.Contains(Arg(args, "percent"))),
            "volume_read" => Has("volume"),
            "system_status" => Phrase("system status", "system info",
                "pc status", "cpu", "ram", "check system"),
            "disk_space" => Phrase("disk", "storage", "free space"),
            "top_processes" => Phrase("top process", "running processes",
                "processes"),
            "network_status" => Phrase("network status", "ip address",
                "network", "my ip"),
            "list_reminders" => Phrase("reminder", "agenda"),
            "list_notes" => Phrase("note"),
            "add_reminder" => Has("remind") &&
                ArgInText(Arg(args, "title"), tok),
            "set_timer" => Has("timer") &&
                Arg(args, "minutes").Length > 0 &&
                Regex.IsMatch(t, @"\d"),
            "add_note" => Has("note", "remember") &&
                ArgInText(Arg(args, "text"), tok),
            "lock_pc" => Has("lock"),
            "sleep_pc" => Has("sleep"),
            "shutdown_pc" => Phrase("shutdown", "shut down"),
            "restart_pc" => Phrase("restart", "reboot"),
            "screenshot" => Has("screenshot"),
            "clipboard_read" => Has("clipboard"),
            "create_file" => Phrase("create file", "create text file") &&
                ArgInText(Arg(args, "name"), tok),
            "rename_file" => Has("rename") &&
                ArgInText(Arg(args, "path"), tok),
            "copy_file" => Has("copy") && ArgInText(Arg(args, "path"), tok),
            "move_file" => Has("move") && ArgInText(Arg(args, "path"), tok),
            "delete_file" => Has("delete") &&
                ArgInText(Arg(args, "path"), tok),
            "security_status" => Phrase("security status", "security"),
            "listening_ports" => Phrase("listening ports", "ports"),
            "startup_programs" => Phrase("startup"),
            "installed_apps" => Phrase("installed apps", "apps"),
            "wifi_info" => Phrase("wifi"),
            "hash_file" => Has("hash") && ArgInText(Arg(args, "path", "name", "file"), tok),
            "check_file" => Has("check") && ArgInText(Arg(args, "path", "name", "file"), tok),
            "event_logs" => Phrase("event log"),
            _ => false,
        };
        if (match) return SuggestionDecision.Allow;
        if (reason == "url-private-or-invalid")
            return SuggestionDecision.Refuse;
        if (reason.Length == 0) reason = "tool-or-args-mismatch";
        // Destructive/confirm-level tools the user did not clearly ask
        // for are refused outright; read/safe tools may proceed only
        // after an explicit Approve showing the exact tool + args.
        return def.Level >= 2
            ? SuggestionDecision.Refuse
            : SuggestionDecision.Confirm;
    }

    static bool UrlMatches(string t, string url, out string reason)
    {
        reason = "";
        if (!Regex.IsMatch(t, @"^(open|visit|go to|browse)\b"))
        { reason = "url-not-asked"; return false; }
        if (!ToolRegistry.IsValidHttpsUrl(url, out var uri) || uri == null)
        { reason = "url-private-or-invalid"; return false; }
        // The user must have named this host (brain-invented URLs ask).
        string host = uri.Host.ToLowerInvariant();
        string bare = host.StartsWith("www.") ? host[4..] : host;
        return t.Contains(host) || t.Contains(bare);
    }

    static bool VolumeMatches(string t, HashSet<string> tok,
        IReadOnlyDictionary<string, string> args)
    {
        string action = Arg(args, "action").ToLowerInvariant();
        return action switch
        {
            "mute" => tok.Contains("mute"),
            "unmute" => tok.Contains("unmute"),
            "up" => tok.Contains("volume") &&
                    (tok.Contains("up") || tok.Contains("badao") ||
                     tok.Contains("increase")),
            "down" => tok.Contains("volume") &&
                      (tok.Contains("down") || tok.Contains("komao") ||
                       tok.Contains("decrease")),
            "set" => tok.Contains("volume") &&
                     Arg(args, "percent").Length > 0 &&
                     tok.Contains(Arg(args, "percent")),
            _ => false,
        };
    }

    // Back-compat: true only for a clear Allow (no-approval) match.
    public static bool SuggestionAllowed(string userText, string tool,
        IReadOnlyDictionary<string, string> args, out string reason) =>
        DecideSuggestion(userText, tool, args, out reason) ==
            SuggestionDecision.Allow;

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        Dictionary<string, string> A(params (string, string)[] kv) =>
            kv.ToDictionary(x => x.Item1, x => x.Item2);
        C("suggest-match-allow",
            DecideSuggestion("open notepad", "open_app",
                A(("app", "notepad")), out _) == SuggestionDecision.Allow &&
            DecideSuggestion("search file budget", "search_files",
                A(("query", "budget")), out _) == SuggestionDecision.Allow &&
            DecideSuggestion("open https://example.com", "open_url",
                A(("url", "https://example.com")), out _) ==
                SuggestionDecision.Allow &&
            DecideSuggestion("volume up", "volume",
                A(("action", "up")), out _) == SuggestionDecision.Allow);
        C("suggest-mismatch-confirm",
            DecideSuggestion("open notepad", "open_url",
                A(("url", "https://evil.example")), out _) ==
                SuggestionDecision.Confirm &&
            DecideSuggestion("open notepad", "volume",
                A(("action", "set"), ("percent", "0")), out _) ==
                SuggestionDecision.Confirm &&
            DecideSuggestion("list downloads", "search_files",
                A(("query", "budget")), out _) ==
                SuggestionDecision.Confirm &&
            DecideSuggestion("open calculator", "open_app",
                A(("app", "notepad")), out _) ==
                SuggestionDecision.Confirm);
        C("suggest-refuse",
            DecideSuggestion("what is the gold price", "open_url",
                A(("url", "https://example.com")), out _) ==
                SuggestionDecision.Refuse &&
            DecideSuggestion("open notepad", "delete_file",
                A(("path", "budget.xlsx")), out _) ==
                SuggestionDecision.Refuse &&
            DecideSuggestion("open notepad", "shell",
                A(("command", "dir")), out _) ==
                SuggestionDecision.Refuse &&
            DecideSuggestion("open https://192.168.1.1/admin", "open_url",
                A(("url", "https://192.168.1.1/admin")), out _) ==
                SuggestionDecision.Refuse);
        return f;
    }

    public static bool FilenameLike(string s)
    {
        if (s.Length is < 2 or > 80) return false;
        string t = s.ToLowerInvariant();
        if (t.Contains("online") || t.Contains("internet") || t.Contains("web") ||
            t.Contains("google") || t.Contains("anything") || t.Contains("something"))
            return false;
        // filename-like: has an extension, or 1-3 plain words, no question words
        if (Regex.IsMatch(t, @"\.[a-z0-9]{2,5}$")) return true;
        string[] words = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length <= 3 &&
               !words.Any(w => w is "what" or "why" or "how" or "search" or "find" or "the" or "from");
    }
}

public static class WebIntent
{
    // Returns the web query, or null. Capability questions are handled
    // before this ("are you able to search online" is not a search).
    public static string? Parse(string q)
    {
        string raw = Fuzzy.Fix(q.Trim()).TrimEnd('.', '!', '?').Trim();
        string t = raw.ToLowerInvariant();
        if (Router.CapabilityAnswer(q) != null) return null;
        var m = Regex.Match(raw,
            @"^(?:jarvis[, ]+|please )?(?:search|find|look up|check)\s+(?:online|on the internet|on internet|on the web|web|internet)\s+(?:for\s+)?(.+)$",
            RegexOptions.IgnoreCase);
        if (m.Success) return Clean(m.Groups[1].Value);
        m = Regex.Match(raw, @"^(?:google|bing|duckduckgo)\s+(.+)$", RegexOptions.IgnoreCase);
        if (m.Success) return Clean(m.Groups[1].Value);
        m = Regex.Match(raw, @"^(?:search|find)\s+(.+?)\s+(?:online|on the internet|on the web)$",
            RegexOptions.IgnoreCase);
        if (m.Success) return Clean(m.Groups[1].Value);
        if (Regex.IsMatch(t, @"\b(latest|today'?s|breaking)\b.*\bnews\b") ||
            Regex.IsMatch(t, @"^news\b"))
        {
            string topic = Regex.Replace(raw,
                @"(?i)\b(latest|today'?s|breaking|news|about|on|please|tell me|what is|what's)\b", " ");
            topic = Regex.Replace(topic, @"\s+", " ").Trim();
            return topic.Length > 2 ? topic + " news today" : "latest news today";
        }
        if (Regex.IsMatch(t, @"\bweather\b") &&
            Regex.IsMatch(t, @"^(what|how|weather|today|tell)"))
            return Clean(Regex.Replace(raw, @"(?i)^(what is|what's|how is|tell me|please)\s+", "")) + " today";
        m = Regex.Match(raw, @"^(?:what is )?(?:the )?price of (.+)$", RegexOptions.IgnoreCase);
        if (m.Success) return Clean(m.Groups[1].Value) + " price today";
        return null;
    }
    static string Clean(string s) => Regex.Replace(s.Trim(), @"\s+", " ");
}

public sealed record WebResult(string Title, string Snippet, string Url);

public sealed class WebSettings
{
    public bool WebSearchEnabled { get; set; } = true;
    readonly string _dir;
    public WebSettings(string? dir = null) => _dir = dir ?? JarvisCore.DataDir;
    string JsonPath => Path.Combine(_dir, "web-settings.json");
    public static WebSettings Load(string? dir = null)
    {
        var s = new WebSettings(dir);
        try
        {
            if (File.Exists(s.JsonPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(s.JsonPath));
                if (doc.RootElement.TryGetProperty("WebSearchEnabled", out var v) &&
                    v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    s.WebSearchEnabled = v.GetBoolean();
            }
        }
        catch { }
        return s;
    }
    public void Save()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JsonPath, JsonSerializer.Serialize(
            new { WebSearchEnabled }, new JsonSerializerOptions { WriteIndented = true }));
    }
}

public static class WebSearch
{
    static readonly HttpClient Http = SsrfGuard.PinnedClient(15, allowRedirect: true);

    public static async Task<List<WebResult>> SearchAsync(string query, CancellationToken ct = default)
    {
        // DuckDuckGo lite first (no key), Bing RSS fallback.
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                "https://lite.duckduckgo.com/lite/?q=" + Uri.EscapeDataString(query));
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) JarvisNew/2.6");
            using var resp = await Http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                var hits = ParseDuckLite(await resp.Content.ReadAsStringAsync(ct));
                if (hits.Count > 0) return hits;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* fall through to Bing */ }
        using var req2 = new HttpRequestMessage(HttpMethod.Get,
            "https://www.bing.com/search?format=rss&q=" + Uri.EscapeDataString(query));
        req2.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) JarvisNew/2.6");
        using var resp2 = await Http.SendAsync(req2, ct);
        resp2.EnsureSuccessStatusCode();
        return ParseBingRss(await resp2.Content.ReadAsStringAsync(ct));
    }

    public static List<WebResult> ParseDuckLite(string html)
    {
        var results = new List<WebResult>();
        var links = Regex.Matches(html,
            @"<a[^>]+class='result-link'[^>]+href='([^']+)'[^>]*>(.*?)</a>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var snippets = Regex.Matches(html,
            @"<td[^>]+class='result-snippet'[^>]*>(.*?)</td>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        for (int i = 0; i < links.Count && results.Count < 5; i++)
        {
            string url = WebUtility.HtmlDecode(links[i].Groups[1].Value);
            // DDG lite wraps targets: //duckduckgo.com/l/?uddg=<encoded>
            var uddg = Regex.Match(url, @"uddg=([^&]+)");
            if (uddg.Success) url = Uri.UnescapeDataString(uddg.Groups[1].Value);
            if (url.StartsWith("//")) url = "https:" + url;
            string title = Strip(links[i].Groups[2].Value);
            string snippet = i < snippets.Count ? Strip(snippets[i].Groups[1].Value) : "";
            if (title.Length > 0 && url.StartsWith("http"))
                results.Add(new WebResult(title, snippet, url));
        }
        return results;
    }

    public static List<WebResult> ParseBingRss(string xml)
    {
        var results = new List<WebResult>();
        foreach (Match item in Regex.Matches(xml, @"<item>(.*?)</item>",
                     RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            string Get(string tag)
            {
                var m = Regex.Match(item.Groups[1].Value,
                    $@"<{tag}>(?:<!\[CDATA\[)?(.*?)(?:\]\]>)?</{tag}>",
                    RegexOptions.Singleline | RegexOptions.IgnoreCase);
                return m.Success ? Strip(m.Groups[1].Value) : "";
            }
            string title = Get("title"), link = Get("link"), desc = Get("description");
            if (title.Length > 0 && link.StartsWith("http"))
                results.Add(new WebResult(title, desc, link));
            if (results.Count >= 5) break;
        }
        return results;
    }

    static string Strip(string s) => Regex.Replace(
        WebUtility.HtmlDecode(Regex.Replace(s, "<[^>]+>", " ")), @"\s+", " ").Trim();

    // Extractive summary for the dead-brain web fallback: when Gemini and
    // Ollama are both down, pick the snippet sentences that best match the
    // question (keyword overlap, original order kept) and cite sources.
    // Pure function of the hits — unit-tested with mock results.
    public static string SummarizeExtract(string query, List<WebResult> hits)
    {
        var stop = new HashSet<string>
        {
            "what", "is", "are", "the", "a", "an", "how", "why", "when",
            "where", "who", "does", "do", "can", "you", "tell", "me",
            "explain", "please", "sir", "jarvis",
        };
        var keywords = Regex.Split(query.ToLowerInvariant(), @"[^a-z0-9]+")
            .Where(w => w.Length > 2 && !stop.Contains(w))
            .Distinct().ToList();
        var sentences = new List<(int order, int score, string text)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int order = 0;
        foreach (var hit in hits.Take(5))
        {
            foreach (string raw in Regex.Split(hit.Snippet ?? "", @"(?<=[.!?])\s+"))
            {
                string s = Regex.Replace(raw, @"\s+", " ").Trim();
                if (s.Length is < 25 or > 280 || !seen.Add(s)) continue;
                string low = s.ToLowerInvariant();
                int score = keywords.Count(k =>
                    Regex.IsMatch(low, @"\b" + Regex.Escape(k) + @"\b"));
                sentences.Add((order++, score, s));
            }
        }
        var picked = sentences.Where(s => s.score > 0)
            .OrderByDescending(s => s.score).ThenBy(s => s.order)
            .Take(3).OrderBy(s => s.order).Select(s => s.text).ToList();
        if (picked.Count == 0)
            picked = sentences.Take(2).Select(s => s.text).ToList();
        string extract = string.Join(" ", picked);
        if (extract.Length == 0 && hits.Count > 0)
            extract = hits[0].Title + ".";
        if (extract.Length > 650)
        {
            int cut = extract.LastIndexOf(' ', 650);
            extract = extract[..(cut > 200 ? cut : 650)].TrimEnd() + "…";
        }
        var lines = new List<string>
        {
            "Sir, my main brain is offline, so I searched online.",
            "Short answer from the web: " + extract,
            "Sources:",
        };
        for (int i = 0; i < Math.Min(3, hits.Count); i++)
            lines.Add($"{i + 1}. {hits[i].Title} — {hits[i].Url}");
        return string.Join("\n", lines);
    }

    public static string Format(string query, List<WebResult> hits)
    {
        var lines = new List<string> { $"Online results for \"{query}\", Sir:" };
        for (int i = 0; i < Math.Min(3, hits.Count); i++)
        {
            var h = hits[i];
            lines.Add($"{i + 1}. {h.Title}");
            if (h.Snippet.Length > 0)
                lines.Add("   " + (h.Snippet.Length > 180 ? h.Snippet[..180] + "…" : h.Snippet));
            lines.Add("   " + h.Url);
        }
        return string.Join("\n", lines);
    }
}
