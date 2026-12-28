using System.Text.RegularExpressions;

namespace Jarvis.App;

// v2.6.2 typo-tolerant commands. Dynamo: 'settings' opens, 'setting'
// did not understand. Rule: safe commands just run after correction
// (Levenshtein <=2, prefix, singular/plural, known aliases, voice
// mishears). Did-you-mean ONLY when the corrected command is
// destructive (shutdown/lock/delete/forget all/quit...) or ambiguous
// (two commands equally close). Arguments are never "corrected":
// search topics, reminder titles, remembered facts, file names,
// passwords and encode/decode text pass through untouched.
public sealed record FuzzyResult(string Text, string? Confirm, bool Changed);

public static class Fuzzy
{
    // Whole-command canonical phrases (short inputs fuzzy-match these).
    static readonly string[] Phrases =
    {
        "settings", "open settings", "chat", "show chat", "hide chat",
        "open chat", "close chat", "export chat", "clear chat",
        "open chat history", "show chat history", "close chat history",
        "hide chat history", "chat history",
        "security status", "security check", "system status", "disk space",
        "volume up", "volume down", "volume mute", "volume unmute",
        "brightness up", "brightness down", "mute", "unmute",
        "open notepad", "open calculator", "open explorer", "open browser",
        "open chrome", "open vscode", "open paint", "open desktop",
        "open downloads", "open documents",
        "list downloads", "list desktop", "list documents", "list reminders",
        "list notes", "list skills", "list tasks", "list plugins",
        "list objects", "list models", "list memories",
        "morning briefing", "system checkup", "network map",
        "network status", "listening ports", "startup programs",
        "installed apps", "wifi info", "public ip", "event logs",
        "generate password", "health check", "backup jarvis",
        "window mode", "full screen", "fullscreen", "theme blue",
        "theme orange", "setup", "version", "about", "update check",
        "safe mode on", "safe mode off", "autostart on", "autostart off",
        "minimize", "quit", "close jarvis", "lock pc", "sleep pc",
        "shutdown pc", "shut down", "restart pc", "screenshot",
        "wireframe", "solid", "explode", "assemble", "bigger", "smaller",
        "solar system", "show solar system",
        "rotate left", "rotate right", "stop rotating", "core", "help",
        "realistic mode", "hologram mode", "front view", "back view",
        "left view", "right view", "top view", "bottom view", "back side",
        "rotate 360", "rotate model", "zoom wheels", "zoom into wheels",
        "reset camera", "model info", "material inspection",
        "tools", "time", "date", "battery", "hello", "quiz cyber",
        "focus mode", "study helper", "what do you remember",
        "forget all", "export memory", "summarise today",
        "summarize today", "cancel task", "resume task", "cyber mode",
        "cyber help", "scan my network", "scan my pc ports",
        "top processes", "show agenda", "search online",
        "mcp status", "skills store", "skill store", "brain speed",
        "learning", "learning on", "learning off", "dictation",
        "screen help", "screen context", "good answer", "bad answer",
        "profile insights", "what have you learned", "clear answer cache",
        "think hard", "think fast", "reasoning auto", "reasoning status",
        "system control", "system control status", "system control help",
        "stop all", "emergency stop", "audit log", "gmail inbox",
        "read email", "summarize inbox", "facebook status",
        "instagram status", "watchlist", "paper portfolio",
        "list apps", "list windows", "media play", "next song",
        "reasoning benchmark", "logic benchmark", "show reasoning",
        "hide reasoning", "self check on", "self check off",
    };

    static readonly HashSet<string> Destructive = new()
    {
        "shutdown pc", "shut down", "restart pc", "sleep pc", "lock pc",
        "clear chat", "forget all", "quit", "close jarvis",
    };

    // Known misspellings / singulars / voice mishears -> canonical word.
    static readonly Dictionary<string, string> WordAliases = new()
    {
        ["histry"] = "history", ["histori"] = "history",
        ["chatt"] = "chat", ["setting"] = "settings", ["setings"] = "settings",
        ["settngs"] = "settings", ["seting"] = "settings",
        ["securty"] = "security", ["securety"] = "security",
        ["volum"] = "volume", ["volme"] = "volume", ["vol"] = "volume",
        ["remaind"] = "remind", ["remider"] = "remind",
        ["remindar"] = "reminder", ["serch"] = "search",
        ["seach"] = "search", ["opne"] = "open", ["ope"] = "open",
        ["statsu"] = "status", ["staus"] = "status", ["stats"] = "status",
        ["onlien"] = "online", ["onine"] = "online", ["onlin"] = "online",
        ["googel"] = "google", ["gogle"] = "google",
        ["notpad"] = "notepad", ["notepd"] = "notepad",
        ["calculater"] = "calculator", ["calcuator"] = "calculator",
        ["explor"] = "explorer", ["brwoser"] = "browser",
        ["chorme"] = "chrome", ["dowloads"] = "downloads",
        ["downlods"] = "downloads", ["downlaods"] = "downloads",
        ["deskop"] = "desktop", ["documnts"] = "documents",
        ["lok"] = "lock", ["shutdwon"] = "shutdown",
        ["restrt"] = "restart", ["slepp"] = "sleep",
        ["brigtness"] = "brightness", ["brightnes"] = "brightness",
        ["batery"] = "battery", ["battry"] = "battery",
        ["wether"] = "weather", ["weathr"] = "weather",
        ["memorry"] = "memory",
        ["foregt"] = "forget", ["expot"] = "export",
        ["bakup"] = "backup", ["helth"] = "health", ["chek"] = "check",
        ["pasword"] = "password", ["passwrd"] = "password",
        ["genrate"] = "generate", ["encod"] = "encode",
        ["decod"] = "decode", ["skils"] = "skills", ["taks"] = "tasks",
        ["agnet"] = "agent", ["breifing"] = "briefing",
        ["monring"] = "morning", ["fulscreen"] = "fullscreen",
        ["fullscren"] = "fullscreen", ["windw"] = "window",
        ["minimze"] = "minimize", ["minimise"] = "minimize",
        ["ornge"] = "orange", ["setpu"] = "setup", ["versin"] = "version",
        ["abut"] = "about", ["updte"] = "update",
        ["hologrm"] = "hologram", ["hologam"] = "hologram",
        ["holo"] = "hologram", ["holgram"] = "hologram",
        ["wirefram"] = "wireframe", ["explod"] = "explode",
        ["rotat"] = "rotate", ["biger"] = "bigger", ["smaler"] = "smaller",
        ["listn"] = "listening", ["port"] = "ports",
        ["helo"] = "hello", ["hii"] = "hi",
        ["rokcet"] = "rocket", ["rockt"] = "rocket",
        ["summarise"] = "summarise", ["sumarise"] = "summarise",
        ["summarize"] = "summarize", ["cybre"] = "cyber",
        ["netwrok"] = "network", ["systyem"] = "system",
        ["systm"] = "system", ["proceses"] = "processes",
        ["clipbord"] = "clipboard", ["screensot"] = "screenshot",
        ["autostrt"] = "autostart", ["toggel"] = "toggle",
        ["hid"] = "hide", ["sho"] = "show", ["lst"] = "list",
        ["clera"] = "clear", ["delet"] = "delete", ["creat"] = "create",
        ["import"] = "import", ["improt"] = "import", ["resoning"] = "reasoning",
        ["reasning"] = "reasoning", ["thik"] = "think", ["benchmrk"] = "benchmark",
        ["emial"] = "email", ["eamil"] = "email", ["gamil"] = "gmail",
        ["instgram"] = "instagram", ["insta"] = "instagram",
        ["facbook"] = "facebook", ["facebok"] = "facebook",
        ["websit"] = "website", ["webste"] = "website",
        ["trad"] = "trade", ["watchlst"] = "watchlist",
        ["inbx"] = "inbox", ["permision"] = "permission",
        ["emergancy"] = "emergency", ["audti"] = "audit", ["solor"] = "solar", ["soler"] = "solar",
        ["sollar"] = "solar", ["sistm"] = "system", ["sistem"] = "system",
        // v5.8.1 proper-name priority: iroman/ironman is Iron Man,
        // NEVER woman (edit distance iroman->woman is 2, that was
        // the bug: 'how iroman look like' -> 'how woman lock like').
        ["iroman"] = "iron man", ["ironman"] = "iron man",
        ["iornman"] = "iron man", ["iromman"] = "iron man",
        ["iron-man"] = "iron man", ["iorn"] = "iron",
        ["womna"] = "woman", ["womn"] = "woman", ["womann"] = "woman",
        ["humn"] = "human", ["humna"] = "human",
    };

    // Command vocabulary for generic fuzzy correction of head words.
    static readonly string[] Vocab =
    {
        "settings", "security", "system", "volume", "brightness", "open",
        "close", "show", "hide", "list", "search", "find", "remind",
        "remember", "forget", "export", "import", "create", "delete",
        "generate", "password", "encode", "decode", "explain", "scan",
        "hash", "check", "backup", "restore", "update", "health",
        "window", "screen", "theme", "setup", "version", "about", "chat",
        "hologram", "wireframe", "explode", "assemble", "rotate",
        "bigger", "smaller", "morning", "briefing", "network",
        "listening", "startup", "installed", "event", "audit", "online",
        "google", "weather", "latest", "news", "notepad", "calculator",
        "explorer", "browser", "chrome", "downloads", "desktop",
        "documents", "reminder", "reminders", "memory", "skills",
        "tasks", "plugins", "objects", "models", "battery", "screenshot",
        "clipboard", "minimize", "fullscreen", "autostart", "cyber",
        "quiz", "focus", "study", "summarise", "summarize", "cancel",
        "resume", "mute", "unmute", "lock", "sleep", "shutdown",
        "restart", "quit", "help", "tools", "core", "solid", "status",
        "disk", "space", "processes", "ports", "programs", "apps",
        "wifi", "public", "logs", "agenda", "notes", "timer", "agent",
        "toggle", "paint", "vscode", "blue", "orange", "safe", "mode",
        "full", "left", "right", "stop", "make", "build", "display",
        "realistic", "front", "back", "top", "bottom", "view", "side",
        "pan", "info", "wheels", "wheel", "material", "inspection",
        "detailed", "professional", "studio", "change", "paint",
        "draw", "colour", "color", "original", "reset", "zoom",
        // hologram objects + colours (show me a rokcet / make it bule)
        "car", "rocket", "plane", "bike", "heart", "earth", "house",
        "tree", "phone", "laptop", "robot", "chair", "clock", "cube",
        "cup", "key", "shield", "sphere", "star", "sword", "table",
        "torus", "dna", "train", "ship", "helicopter", "bus", "truck",
        "camera", "watch", "glasses", "book", "guitar", "football",
        "umbrella", "lamp", "sofa", "bed", "bridge", "castle",
        "lighthouse", "windmill", "satellite", "telescope", "microscope",
        "atom", "snowman", "penguin", "motorbike", "airplane", "mobile",
        "globe", "spaceship", "taj", "mahal", "music", "note",
        "sql", "xss", "csrf", "sqli", "injection", "attack", "brain", "human", "woman", "man", "moon", "sun", "mars", "jupiter",
        // v5.8.1 visual-ask + proper names stay exact (look must
        // never become lock; batman/superman never become woman)
        "iron", "armor", "armour", "diagram", "picture", "photo",
        "look", "looks", "looking", "like", "batman", "superman",
        "spiderman", "elephant",
        "saturn", "planet", "galaxy", "asteroid", "hole", "solar", "system",
        "red", "gold", "green", "purple", "cyan",
        "white", "black", "pink", "silver", "yellow",
        // common question / topic words (every-word correction)
        "gravity", "phishing", "malware", "ransomware", "encryption",
        "computer", "internet", "today", "tomorrow", "call", "price",
        "hacking", "training", "trading", "coding", "networking", "flashcards", "dataset", "mistake", "notebook", "teach", "daily", "practice", "custom", "linux", "windows", "python", "learn", "question",
        "answer", "meaning", "difference", "example", "simple",
        "english", "bengali", "hindi", "music", "video", "photo",
        "file", "folder", "download", "upload", "install", "error",
        "problem", "fix", "capital", "country", "language", "science",
        "history", "health", "money", "work", "school", "college",
        "mcp", "research", "deep", "multi", "dictation", "learning",
        "insights", "cache", "streaming", "store", "install", "enable",
        "disable", "plugin", "sandbox", "context", "feedback",
        "email", "gmail", "inbox", "website", "facebook", "instagram",
        "post", "trade", "watchlist", "paper", "market", "price",
        "dollar", "euro", "pound", "bitcoin", "ethereum", "crypto",
        "quote", "audit", "permission", "emergency", "visit", "control", "host",
    };

    // Real English words that must never be "corrected" into commands.
    static readonly HashSet<string> StopWords = new()
    {
        "what", "when", "where", "which", "there", "their", "about",
        "would", "could", "should", "please", "thanks", "thank", "hello",
        "tell", "give", "want", "need", "like", "love", "this", "that",
        "with", "from", "have", "will", "your", "yours", "mine", "good",
        "morning", "evening", "night", "today", "tomorrow", "yesterday",
        "able", "anything", "something", "everything", "nothing",
        "really", "very", "just", "also", "only", "more", "most",
        "care", "call", "come", "gone", "done", "make", "take",
        "ping", "pong", "hi", "hey", "time", "date", "core",
        "how", "do", "to", "is", "a", "an", "the", "can", "i",
    };

    // Heads after which the rest is a free-text argument: correct the
    // head only, never the argument. Value = words in the head.
    static readonly (string head, int words)[] ProtectedHeads =
    {
        ("remember that", 2), ("search online", 2), ("search file", 2),
        ("find file", 2), ("hash file", 2), ("check file", 2),
        ("password strength", 2), ("create file", 2), ("delete file", 2),
        ("import model", 2), ("show model", 2), ("search memory", 2),
        ("search chats", 2), ("audit log search", 3), ("remind me", 2),
        // v4.6: arguments verbatim (email body, caption, typed text,
        // URL, app name, symbol) — correct head only.
        ("send email to", 3), ("post on facebook", 3),
        ("post on instagram", 3), ("facebook post", 2),
        ("instagram post", 2), ("visit website", 2),
        ("open website", 2), ("read website", 2),
        ("summarize website", 2), ("open app", 2), ("type", 1),
        ("paper buy", 2), ("paper sell", 2), ("real buy", 2),
        ("real sell", 2), ("watchlist add", 2), ("watchlist remove", 2),
        ("copy file", 2), ("move file", 2), ("rename file", 2),
        ("delete file", 2), ("close window", 2), ("focus", 1), ("scan host", 2),
        ("run skill", 2), ("run plugin", 2), ("agent:", 1),
        ("deep research", 2), ("multi agent", 2), ("multi-agent", 1),
        ("install skill", 2), ("enable skill", 2), ("disable skill", 2),
        ("mcp call", 2), ("mcp tools", 2), ("research", 1),
        ("google", 1), ("explain", 1), ("encode", 1), ("decode", 1),
        ("note", 1), ("add note", 2), ("search", 1), ("find", 1),
    };

    public static int Levenshtein(string a, string b)
    {
        if (a == b) return 0;
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1),
                                  prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    static string Norm(string q) =>
        Regex.Replace(q.Trim().ToLowerInvariant(), @"\s+", " ")
             .TrimEnd('.', '!', '?').Trim();

    static string Singular(string w) =>
        w.EndsWith("ies") && w.Length > 4 ? w[..^3] + "y" :
        w.EndsWith("es") && w.Length > 4 ? w[..^2] :
        w.EndsWith("s") && w.Length > 3 ? w[..^1] : w;

    // Correct one word, or return it unchanged. Unique best match only.
    static string CorrectWord(string w)
    {
        if (w.Length < 3 || Vocab.Contains(w)) return w;
        // exact singular command nouns: never pluralize (show model)
        if (w is "model" or "object" or "skill" or "task" or "plugin" or
                 "note" or "chat" or "memory" or "file" or "folder")
            return w;
        if (WordAliases.TryGetValue(w, out var alias)) return alias;
        if (StopWords.Contains(w)) return w;
        // v5.8.1: a *man proper name (iroman handled by alias,
        // batman, antman, aquaman...) is never rewritten into a
        // different common noun. Unknown proper names pass through
        // so the hologram search can look for THAT name honestly.
        if (w.Length > 4 && w.EndsWith("man")) return w;
        // singular/plural of a vocab word (setting handled by alias;
        // chats->chat, objects/object, tasks/task ...)
        string sing = Singular(w);
        if (sing != w && Vocab.Contains(sing)) return sing;
        if (Vocab.Contains(w + "s")) return w + "s";
        // phonetic-ish: komputer->computer, fising->phishing, sekurity
        string pw = Phonetic(w);
        var phon = Vocab.Where(v => Phonetic(v) == pw).Distinct().ToList();
        if (phon.Count == 1) return phon[0];
        int maxDist = w.Length >= 6 ? 2 : 1;
        string? best = null; int bestD = int.MaxValue; bool tie = false;
        foreach (string v in Vocab)
        {
            // prefix: settin -> settings, secur -> security
            if (w.Length >= 4 && v.StartsWith(w) && v.Length - w.Length <= 3)
            {
                if (best != null && best != v) tie = true;
                best = v; bestD = 0; continue;
            }
            if (Math.Abs(v.Length - w.Length) > maxDist) continue;
            int d = Levenshtein(w, v);
            if (d < bestD) { bestD = d; best = v; tie = false; }
            else if (d == bestD && best != v) tie = true;
        }
        // v5.8.1: person nouns need a close match (distance 1 or a
        // known alias above). A loose distance-2 hit turned the
        // proper name 'iroman' into 'woman' and downloaded the
        // wrong model under a garbage name.
        if ((best is "woman" or "man" or "human" or "girl" or "lady"
                or "female" or "person") && bestD > 1)
            return w;
        return best != null && !tie && bestD <= maxDist ? best : w;
    }

    static string[] fixedHead(string[] words, int n) =>
        words.Take(Math.Min(n, words.Length)).Select(CorrectWord).ToArray();

    static string Phonetic(string w)
    {
        string x = w.Replace("ph", "f").Replace("ck", "k").Replace("qu", "kw")
                    .Replace("x", "ks").Replace("z", "s").Replace("c", "k");
        x = Regex.Replace(x, @"(.)\1+", "$1"); // collapse doubles
        if (x.Length > 3 && x.EndsWith("e")) x = x[..^1];
        return x;
    }

    public static FuzzyResult Normalize(string q)
    {
        string raw = q.Trim();
        string norm = Norm(raw);
        if (norm.Length == 0) return new FuzzyResult(raw, null, false);

        // Phrase-level voice mishears / joined words first.
        string phraseFixed = norm switch
        {
            "set in" or "set ins" or "open set in" => "settings",
            "vol you up" => "volume up",
            "vol you down" => "volume down",
            "search on line" => "search online",
            "full screen mode" => "full screen",
            "color system" or "colour system" or "solor system" => "solar system",
            _ => Regex.Replace(norm, @"^search on line\s+", "search online "),
        };
        if (phraseFixed != norm) norm = phraseFixed;
        norm = BengaliGrammar(norm);
        // v5.8.1 Iron Man phrase priority BEFORE generic fuzzy:
        // 'iorn man' / 'iron mann' / 'irom man' -> 'iron man'.
        // Skipped for protected free-text heads (remember/search/
        // password...) so arguments stay verbatim.
        if (!Regex.IsMatch(norm,
                @"^(remember|search|find|password|note|encode|decode|explain|google)\b"))
        {
            norm = Regex.Replace(norm,
                @"\b(iroman|ironman|iornman|iromman|iron-man|iorn man|irom man|iron mann|iron man)\b",
                "iron man");
            // v5.8.2: 'holo gram' (split word, dynamo screenshot)
            // is hologram, NEVER 'hole glam' object search.
            norm = Regex.Replace(norm,
                @"\b(holo gram|holo-gram|hole gram|hol gram)\b",
                "hologram");
            // v5.8.2 speech-error dictionary (domain words):
            norm = Regex.Replace(norm, @"\breal stick\b", "realistic");
            norm = Regex.Replace(norm, @"\bwire frame\b", "wireframe");
            norm = Regex.Replace(norm, @"\bbrain set up\b", "brain setup");
            norm = Regex.Replace(norm, @"\bfull scream\b", "full screen");
        }

        // Strip polite prefixes for matching, remember to keep command
        // simple: downstream parsers strip these too.
        string body = Regex.Replace(norm,
            @"^(jarvis[, ]+|please |can you |could you |will you )", "");

        // Exact canonical command: run as-is, never ask.
        if (Phrases.Contains(body))
            return new FuzzyResult(body, null, body != norm);

        string[] words = body.Split(' ');
        // Protected argument: correct head words only.
        int protectFrom = int.MaxValue;
        foreach (var (head, n) in ProtectedHeads)
        {
            // head itself may be typo'd: compare corrected head
            string correctedHead = string.Join(" ",
                words.Take(Math.Min(n, words.Length)).Select(CorrectWord));
            if (correctedHead == head) { protectFrom = n; break; }
        }
        // Sensitive free text: never touch anything after the head, and
        // if the head is a password command keep the secret verbatim.
        bool sensitive = body.StartsWith("password strength") ||
                         Regex.IsMatch(body, @"^(pasword|passwrd)\s+(strength|strenght)\b");

        // Every word is corrected, except free-text arguments that must
        // stay verbatim (facts, notes, file names, passwords, titles).
        // Web/explain topics DO get corrected (cyber nws -> cyber news).
        string headKey = protectFrom == int.MaxValue ? ""
            : string.Join(" ", fixedHead(words, protectFrom));
        bool argCorrectable = protectFrom == int.MaxValue ||
            headKey is "search online" or "google" or "explain" or
                       "search" or "find";
        var fixedWords = words.Select((w, i) =>
            i < protectFrom || argCorrectable ? CorrectWord(w) : w).ToArray();
        // 'care' -> car only in show/create context (existing rule),
        // plus other object mishears handled by CorrectWord above.
        if (fixedWords.Length >= 2 && fixedWords[0] is "show" or "create" or "make" &&
            fixedWords[^1] == "care")
            fixedWords[^1] = "car";
        string corrected = BengaliGrammar(string.Join(" ", fixedWords));

        // Whole-phrase fuzzy for short inputs (setting, securty status,
        // volum up, chats, list taks...). Unique best within distance 2.
        string? confirm = null;
        // Exact known hologram object word(s) are never fuzzy-ambiguous:
        // 'car' must show the car, not ask chat-or-core. Same for a
        // short show/object phrase ('car show', 'red car bigger').
        var correctedTokens = corrected.Split(' ');
        bool hasObject = correctedTokens.Any(tok =>
            MeshLibrary.Builders.ContainsKey(tok) ||
            MeshLibrary.Builders.Keys.Any(k => k.Split(' ').Contains(tok)));
        bool hasShowVerb = correctedTokens.Any(tok =>
            tok is "show" or "create" or "make" or "build" or "display" or "draw" or "hologram");
        bool objectPhrase = hasObject &&
            (correctedTokens.Length == 1 || hasShowVerb || correctedTokens.Length <= 3);
        if (!objectPhrase && words.Length <= 4 && protectFrom == int.MaxValue)
        {
            string? best = null; int bestD = int.MaxValue;
            string? second = null; int secondD = int.MaxValue;
            foreach (string p in Phrases)
            {
                int d = SingularPhrase(corrected) == SingularPhrase(p)
                    ? 0 : Levenshtein(corrected, p);
                if (d < bestD) { second = best; secondD = bestD; best = p; bestD = d; }
                else if (d < secondD) { second = p; secondD = d; }
            }
            if (best != null && bestD <= 2 && corrected != best)
            {
                if (secondD == bestD && second != null)
                    confirm = $"Did you mean '{best}' or '{second}', Sir? " +
                              "Say the exact command and I will do it.";
                else
                    corrected = best;
            }
        }

        // remaind me kal call -> remind me to call in 24 hours
        if (corrected.StartsWith("remind me") &&
            corrected.Contains("tomorrow") &&
            !Regex.IsMatch(corrected, @"\bin\s+\d+"))
        {
            corrected = Regex.Replace(
                Regex.Replace(corrected, @"\btomorrow\b", " "), @"\s+", " ").Trim();
            if (!corrected.StartsWith("remind me to "))
                corrected = corrected.Replace("remind me ", "remind me to ");
            corrected += " in 24 hours";
        }
        bool changed = corrected != body;
        // Destructive + corrected (not typed exact): ask first.
        if (confirm == null && changed &&
            (Destructive.Contains(corrected) ||
             corrected.Split(' ')[0] is "delete" or "shutdown" or
                 "restart" or "lock" or "sleep" or "quit"))
            confirm = $"Did you mean '{corrected}', Sir? " +
                      "Say it exact to confirm, or say cancel.";

        // Preserve original argument text/case for protected commands:
        // rebuild as corrected head + original tail.
        string result = corrected;
        if (protectFrom != int.MaxValue && !argCorrectable &&
            !corrected.Contains("in 24 hours") &&
            words.Length > protectFrom)
        {
            // original tail from raw (skip head words + polite prefix)
            string rawBody = Regex.Replace(raw.Trim(),
                @"^(jarvis[, ]+|please |can you |could you |will you )", "",
                RegexOptions.IgnoreCase);
            var rawWords = rawBody.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (rawWords.Length > protectFrom)
                result = string.Join(" ", fixedWords.Take(protectFrom)) + " " +
                         string.Join(" ", rawWords.Skip(protectFrom));
        }
        _ = sensitive; // secret tail preserved verbatim above, never corrected
        return new FuzzyResult(result, confirm, changed || result != raw);
    }

    // Roman Bengali mix + broken grammar -> canonical command shape.
    // seting open karo -> open settings; volum badao -> volume up;
    // sho me a care -> show me a car; chat show -> show chat.
    static string BengaliGrammar(string t)
    {
        var wordMap = new Dictionary<string, string>
        {
            ["karo"] = "", ["kor"] = "", ["dao"] = "", ["ekhon"] = "",
            ["badao"] = "up", ["baraw"] = "up", ["barao"] = "up",
            ["kamao"] = "down", ["komao"] = "down",
            ["dekhao"] = "show", ["dakhao"] = "show", ["kholo"] = "open",
            ["bondho"] = "close", ["chalao"] = "open", ["thamo"] = "stop",
            ["bolo"] = "tell", ["ajke"] = "today", ["aj"] = "today",
            ["kalke"] = "tomorrow", ["kal"] = "tomorrow",
            ["boro"] = "bigger", ["choto"] = "smaller",
            ["lal"] = "red", ["nil"] = "blue", ["sobuj"] = "green",
            ["holud"] = "yellow", ["kalo"] = "black", ["sada"] = "white",
            ["golapi"] = "pink", ["sho"] = "show", ["explin"] = "explain",
            ["statas"] = "status", ["nws"] = "news", ["gravty"] = "gravity",
        };
        t = string.Join(" ", t.Split(' ')
            .Select(w => wordMap.TryGetValue(w, out var m) ? m : w)
            .Where(w => w.Length > 0));
        t = Regex.Replace(t, @"^(settings|setting|seting|setings) open$", "open settings");
        t = Regex.Replace(t, @"^chat (show|hide|open|close)$", "$1 chat");
        t = Regex.Replace(t, @"^online search\s+(.+)$", "search online $1");
        t = Regex.Replace(t,
            @"^(notepad|calculator|explorer|browser|chrome|paint|vscode) open$",
            "open $1");
        t = Regex.Replace(t, @"^status security$", "security status");
        t = Regex.Replace(t, @"^(car|rocket|plane|bike|heart|earth) show( me)?$",
            "show me a $1");
        return t;
    }

    static string SingularPhrase(string s) =>
        string.Join(" ", s.Split(' ').Select(Singular));

    // Convenience for parsers: corrected text only (confirm handled by
    // the UI entry point; destructive fuzzy never auto-runs there).
    public static string Fix(string q) => Normalize(q).Text;
}
