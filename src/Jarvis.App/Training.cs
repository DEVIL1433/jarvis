using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.App;

// v4.9.0 training system: local-only learning for Jarvis + dynamo.
// Modes: hacking (defensive/lab only), trading (paper only), coding,
// networking, custom topic. Knowledge packs are indexed locally (RAG
// chunks), never uploaded. Dataset export is for a FUTURE fine-tune and
// is secret-scrubbed. Ollama Modelfile creation needs approval and only
// wraps an already-installed local model with a persona + summary.
public sealed class TrainingState
{
    public string Mode { get; set; } = "";
    public int Xp { get; set; }
    public int Streak { get; set; }
    public string LastDay { get; set; } = "";
    public Dictionary<string, int> LessonDone { get; set; } = new();
    public List<string> Mistakes { get; set; } = new();
    public List<string> Packs { get; set; } = new();
    public int QuizMode { get; set; } = -1;      // index into Modes, -1 none
    public int QuizIndex { get; set; }
    public int QuizScore { get; set; }
    public string TeachTopic { get; set; } = "";
    public int Level => 1 + Xp / 200;
}

public sealed record TrainLesson(string Title, string Body, string[] Keys);
public sealed record TrainQuiz(string Q, string[] Options, int Answer, string Why);
public sealed record TrainMode(string Id, string Name, string Safety,
    TrainLesson[] Lessons, TrainQuiz[] Quizzes, (string, string)[] Cards);

public static class Training
{
    static string Dir(string? dir = null) =>
        Path.Combine(dir ?? JarvisCore.DataDir, "training");
    static string StatePath(string? dir = null) => Path.Combine(Dir(dir), "training-state.json");
    static string IndexPath(string? dir = null) => Path.Combine(Dir(dir), "training-index.json");

    public static readonly TrainMode[] Modes =
    {
        new("hacking", "Hacking (defensive / lab only)",
            "Rule: sudhu nijer lab, nijer PC, permission thaka target. " +
            "Real site/manush attack na. Defence age, attack pore.",
            new[]
            {
                new TrainLesson("Lab setup",
                    "Age safe lab: nijer PC te VM, Metasploitable/DVWA local, " +
                    "snapshot nao. Internet target e test na. Scope likhe rakho: " +
                    "kon IP/host, ki allowed, ki na.",
                    new[]{"lab","vm","scope","permission","snapshot"}),
                new TrainLesson("Recon defensive view",
                    "Nijer network e ki khola ache dekho: listening ports, " +
                    "service version, purano software. Defender/firewall on " +
                    "ache kina check. Ja dorkar nai, bondho koro.",
                    new[]{"port","service","firewall","defender","version"}),
                new TrainLesson("Web vuln bujha",
                    "XSS = browser e script dhoke, output encode korle bache. " +
                    "SQLi = query te data dhoke, parameterized query bache. " +
                    "CSRF = token check na thakle onno site theke request jay.",
                    new[]{"xss","sqli","csrf","encode","parameterized","token"}),
                new TrainLesson("Password + 2FA defence",
                    "Strong unique password, password manager, 2FA on. " +
                    "Hash mane password ultano jay na, salt thakle rainbow " +
                    "table kaj kore na. Login fail beshi hole alert.",
                    new[]{"password","2fa","hash","salt","manager"}),
                new TrainLesson("Report likha",
                    "Finding likho: ki problem, kothay, proman (lab), risk, " +
                    "fix. Screenshot lab er. Fix er por abar test kore " +
                    "confirm koro bondho hoyeche.",
                    new[]{"report","finding","risk","fix","retest"}),
            },
            new[]
            {
                new TrainQuiz("Lab chara real website e test kora jabe?",
                    new[]{"Ha, choto test","Na, permission + scope lagbe","VPN thakle jabe"}, 1,
                    "Permission + scope chara test illegal hote pare."),
                new TrainQuiz("SQLi theke bachar best upay?",
                    new[]{"Input lukano","Parameterized query","Password boro kora"}, 1,
                    "Parameterized query data ke code theke alada rakhe."),
                new TrainQuiz("XSS defence konta?",
                    new[]{"Output encode","Port bondho","RAM barano"}, 0,
                    "Output encode korle script text hoye jay, run hoy na."),
                new TrainQuiz("Hash er sathe salt keno?",
                    new[]{"Fast korar jonno","Rainbow table atkate","Size komate"}, 1,
                    "Salt prottek password alada kore, precomputed table kaj kore na."),
            },
            new[]{("XSS defence?","Output encode + CSP"),
                  ("SQLi defence?","Parameterized query"),
                  ("Lab rule 1?","Permission + scope likha"),
                  ("2FA keno?","Password churi holeo dhoka kothin")}),
        new("trading", "Trading (paper only)",
            "Rule: paper trade age. Real taka Jarvis auto lagabe na, " +
            "profit guarantee nai. Risk bujhe, choto kore shikho.",
            new[]
            {
                new TrainLesson("Candle + trend",
                    "Candle = open/high/low/close. Uptrend e high-low upore " +
                    "uthe, downtrend e name. Trend er biporite jawa risky.",
                    new[]{"candle","trend","high","low","close"}),
                new TrainLesson("Support resistance",
                    "Support = dam pore jekhane theme jay, resistance = " +
                    "uthe jekhane atke jay. Break hole volume dekho, fake " +
                    "break onek hoy.",
                    new[]{"support","resistance","break","volume"}),
                new TrainLesson("Risk management",
                    "Ek trade e capital er 1-2% er beshi risk na. Stop loss " +
                    "age thik koro. Loss hole revenge trade na, journal likho.",
                    new[]{"risk","stop loss","capital","journal","percent"}),
                new TrainLesson("Indicator simple",
                    "Moving average trend bujhte, RSI overbought/oversold " +
                    "hint. Indicator signal na, confirmation. Price age.",
                    new[]{"moving average","rsi","indicator","confirmation"}),
                new TrainLesson("Paper trade routine",
                    "Plan likho: entry, stop, target, karon. Paper buy/sell " +
                    "koro, result journal e. 20 trade por review: ki kaj " +
                    "korlo, ki bhul.",
                    new[]{"paper","entry","stop","target","review","journal"}),
            },
            new[]
            {
                new TrainQuiz("Ek trade e koto risk safe?",
                    new[]{"Capital er 50%","Capital er 1-2%","Sob taka"}, 1,
                    "Choto risk hole bhul holeo bache thaka jay."),
                new TrainQuiz("Stop loss keno?",
                    new[]{"Profit barate","Loss sima thik rakhte","Tax komate"}, 1,
                    "Stop loss boro loss theke bachay."),
                new TrainQuiz("RSI beshi mane?",
                    new[]{"Guarantee dam barbe","Overbought hint, confirmation lagbe","Kena uchit ekhoni"}, 1,
                    "Indicator hint matro, price confirmation lagbe."),
                new TrainQuiz("Loss er por ki korba?",
                    new[]{"Boro revenge trade","Journal likhe review","Loan niye trade"}, 1,
                    "Review korle bhul theke shikha jay."),
            },
            new[]{("Risk rule?","Ek trade e 1-2%"),
                  ("Support?","Dam pore theme jay jekhane"),
                  ("Paper trade keno?","Taka chara ovvas"),
                  ("Journal e ki?","Entry, stop, target, karon, result")}),
        new("coding", "Coding",
            "Rule: code bujhe likho, copy-paste na. Choto kore test koro.",
            new[]
            {
                new TrainLesson("Variable + condition",
                    "Variable = naam deya box. If/else diye decision. " +
                    "Comparison e ==, assignment e =. Bhul hole print kore dekho.",
                    new[]{"variable","if","else","condition"}),
                new TrainLesson("Loop",
                    "Loop ek kaj bar bar kore. For = jana bar, while = " +
                    "shorto jotokhon. Infinite loop theke bacho: counter baraw.",
                    new[]{"loop","for","while","counter"}),
                new TrainLesson("Function",
                    "Function = choto machine: input nao, kaj koro, output " +
                    "dao. Ek function ek kaj. Naam clear rakho.",
                    new[]{"function","input","output","return"}),
                new TrainLesson("Debug",
                    "Error poro, line number dekho, choto ongsho test koro. " +
                    "Print/log diye value dekho. Ekbare sob bodlio na.",
                    new[]{"debug","error","log","test"}),
                new TrainLesson("Git basic",
                    "Commit = save point. Branch = alada line. Push = " +
                    "GitHub e pathano. Secret commit koro na.",
                    new[]{"git","commit","branch","push","secret"}),
            },
            new[]
            {
                new TrainQuiz("== ar = er parthokko?",
                    new[]{"Ek-i","== compare, = assign","= compare"}, 1,
                    "== milay, = value bosay."),
                new TrainQuiz("Infinite loop keno hoy?",
                    new[]{"Counter na barle / shorto na bodlale","RAM kom","File boro"}, 0,
                    "Shorto sotti theke gele loop theme na."),
                new TrainQuiz("Secret git e commit?",
                    new[]{"Ha","Na, kokhono na","Private hole ha"}, 1,
                    "Secret ekbar gele history te theke jay."),
            },
            new[]{("Function ki?","Input-kaj-output machine"),
                  ("Debug step 1?","Error + line poro"),
                  ("Commit ki?","Save point")}),
        new("networking", "Networking",
            "Rule: nijer network e practice. Onner WiFi te dhoka na.",
            new[]
            {
                new TrainLesson("IP + MAC",
                    "IP = barir thikana (bodlay), MAC = device er serial " +
                    "(fixed). Router IP dey DHCP diye (DORA).",
                    new[]{"ip","mac","dhcp","dora","router"}),
                new TrainLesson("ARP",
                    "ARP IP theke MAC khuje: 'ke ei IP?' broadcast, " +
                    "malik reply dey. Cache e thake.",
                    new[]{"arp","mac","broadcast","cache"}),
                new TrainLesson("Subnet",
                    "Subnet network ke choto bhage bhange. /24 mane 256 " +
                    "address, 254 usable. Mask bole konta network, konta host.",
                    new[]{"subnet","mask","24","host","network"}),
                new TrainLesson("TCP vs UDP",
                    "TCP reliable, order thik, slow ektu (web/file). UDP " +
                    "fast, guarantee nai (video/game/voice).",
                    new[]{"tcp","udp","reliable","fast"}),
                new TrainLesson("DNS + port",
                    "DNS naam ke IP banay. Port = dorja number: web 80/443, " +
                    "SSH 22, DNS 53.",
                    new[]{"dns","port","443","22","53"}),
            },
            new[]
            {
                new TrainQuiz("/24 e usable host koto?",
                    new[]{"256","254","24"}, 1, "256 - network - broadcast = 254."),
                new TrainQuiz("ARP ki khuje?",
                    new[]{"IP theke MAC","Password","WiFi naam"}, 0,
                    "ARP IP diye MAC ber kore."),
                new TrainQuiz("Video call e konta?",
                    new[]{"TCP","UDP","FTP"}, 1, "UDP fast, ektu loss cholbe."),
                new TrainQuiz("HTTPS port?",
                    new[]{"80","22","443"}, 2, "HTTPS = 443."),
            },
            new[]{("DHCP kaj?","IP deya (DORA)"),
                  ("MAC ki?","Device serial"),
                  ("DNS kaj?","Naam -> IP")}),
    };

    static TrainMode? FindMode(string id) =>
        Modes.FirstOrDefault(m => m.Id == id) ??
        (id.StartsWith("custom") ? CustomMode(id) : null);

    static TrainMode CustomMode(string id)
    {
        string topic = id.Length > 7 ? id[7..].Replace('-', ' ') : "custom";
        return new TrainMode(id, "Custom: " + topic,
            "Rule: nijer note/file theke shikho, source check koro.",
            new[]
            {
                new TrainLesson(topic + " basic",
                    $"'{topic}' niye age basic word gulo bujho. " +
                    "'add training file <path>' diye note/PDF dao, Jarvis " +
                    "index kore quiz banabe. Tarpor 'quiz training'.",
                    new[]{topic}),
                new TrainLesson(topic + " practice",
                    "Choto kore practice koro, bhul gulo mistake notebook e " +
                    "jabe. 'teach back' diye amake bujhiye bolo.",
                    new[]{topic, "practice"}),
            },
            new[]
            {
                new TrainQuiz($"'{topic}' shikhar first step?",
                    new[]{"Basic bujha + note add","Skip kore expert","Guess kora"}, 0,
                    "Basic clear hole baki sohoj."),
            },
            new[]{("First step?","Basic + note add kora")});
    }

    public static TrainingState Load(string? dir = null)
    {
        try
        {
            string p = StatePath(dir);
            if (File.Exists(p))
                return JsonSerializer.Deserialize<TrainingState>(
                    File.ReadAllText(p)) ?? new TrainingState();
        }
        catch { }
        return new TrainingState();
    }

    public static void Save(TrainingState s, string? dir = null)
    {
        Directory.CreateDirectory(Dir(dir));
        File.WriteAllText(StatePath(dir), JsonSerializer.Serialize(s,
            new JsonSerializerOptions { WriteIndented = true }));
    }

    static void TouchDay(TrainingState s)
    {
        string today = DateTime.Now.ToString("yyyy-MM-dd");
        if (s.LastDay == today) return;
        s.Streak = s.LastDay == DateTime.Now.AddDays(-1).ToString("yyyy-MM-dd")
            ? s.Streak + 1 : 1;
        s.LastDay = today;
    }

    static string StatusText(TrainingState s)
    {
        var mode = FindMode(s.Mode);
        return $"Training status, Sir: mode {(mode?.Name ?? "none")} · " +
               $"Level {s.Level} · XP {s.Xp} · streak {s.Streak} din · " +
               $"lesson done {s.LessonDone.Values.Sum()} · " +
               $"mistake {s.Mistakes.Count} · pack {s.Packs.Count}.\n" +
               "Commands: 'train hacking/trading/coding/networking', " +
               "'train custom <topic>', 'next training lesson', " +
               "'quiz training', 'flashcards', 'daily practice', " +
               "'mistake notebook', 'teach back', " +
               "'add training file <path>', 'training search <word>', " +
               "'export training dataset', 'create jarvis-hacking model'.";
    }

    // ---- knowledge packs: local RAG index over training files ----
    public sealed record TrainChunk(string Pack, string File, string Text);

    static List<TrainChunk> LoadIndex(string? dir = null)
    {
        try
        {
            string p = IndexPath(dir);
            if (File.Exists(p))
                return JsonSerializer.Deserialize<List<TrainChunk>>(
                    File.ReadAllText(p)) ?? new();
        }
        catch { }
        return new();
    }

    static readonly string[] PackExts =
        { ".txt", ".md", ".pdf", ".cs", ".py", ".js", ".ts", ".java",
          ".c", ".cpp", ".h", ".json", ".csv", ".html", ".css", ".ps1" };

    public static async Task<string> AddPackAsync(string pathInput,
        TrainingState s, string? dir = null, CancellationToken ct = default)
    {
        string? path = new PathGuard().Resolve(pathInput.Trim().Trim('"'));
        if (path == null || !File.Exists(path))
            return "File pai nai, Sir. Desktop/Downloads/Documents e rakho, " +
                   "tarpor 'add training file <name>' bolo.";
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (!PackExts.Contains(ext))
            return $"Ei type cholbe na, Sir ({ext}). txt/md/pdf/code dao.";
        var fi = new FileInfo(path);
        if (fi.Length > 25 * 1024 * 1024)
            return "File 25 MB er beshi, Sir. Choto kore dao.";
        string text;
        if (ext == ".pdf")
            text = FileIngest.ExtractPdfText(await File.ReadAllBytesAsync(path, ct));
        else
        {
            byte[] bytes = await File.ReadAllBytesAsync(path, ct);
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch { text = Encoding.Latin1.GetString(bytes); }
        }
        text = SecretRedactor.Redact(text);
        if (text.Trim().Length < 40)
            return "File e porar moto text pai nai, Sir (scanned PDF?).";
        string pack = (s.Mode.Length > 0 ? s.Mode : "general");
        var chunks = LoadIndex(dir);
        chunks.RemoveAll(c => c.File == Path.GetFileName(path) && c.Pack == pack);
        int added = 0;
        for (int i = 0; i < text.Length && added < 400; i += 900)
        {
            string part = text.Substring(i, Math.Min(1000, text.Length - i)).Trim();
            if (part.Length > 40)
            { chunks.Add(new TrainChunk(pack, Path.GetFileName(path), part)); added++; }
        }
        Directory.CreateDirectory(Dir(dir));
        File.WriteAllText(IndexPath(dir), JsonSerializer.Serialize(chunks));
        string label = pack + "/" + Path.GetFileName(path);
        if (!s.Packs.Contains(label)) s.Packs.Add(label);
        s.Xp += 20; TouchDay(s); Save(s, dir);
        return $"Knowledge pack add holo, Sir: {Path.GetFileName(path)} " +
               $"({added} chunk, mode {pack}). +20 XP. " +
               "'training search <word>' diye khujo, 'quiz training' dao.";
    }

    public static string SearchPacks(string query, string? dir = null)
    {
        var chunks = LoadIndex(dir);
        if (chunks.Count == 0)
            return "Training pack khali, Sir. 'add training file <path>' dao age.";
        string[] words = query.ToLowerInvariant()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hits = chunks
            .Select(c => (c, score: words.Count(w =>
                c.Text.ToLowerInvariant().Contains(w))))
            .Where(x => x.score > 0).OrderByDescending(x => x.score)
            .Take(3).ToList();
        if (hits.Count == 0) return $"'{query}' pack e pai nai, Sir.";
        return "Pack theke, Sir:\n" + string.Join("\n---\n", hits.Select(h =>
            $"[{h.c.Pack}/{h.c.File}] " +
            (h.c.Text.Length > 350 ? h.c.Text[..350] + "…" : h.c.Text)));
    }

    // ---- dataset export (future fine-tune, secret-scrubbed JSONL) ----
    public static string ExportDataset(TrainingState s, string? dir = null)
    {
        Directory.CreateDirectory(Dir(dir));
        string outPath = Path.Combine(Dir(dir),
            "training-dataset-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".jsonl");
        var lines = new List<string>();
        void Add(string q, string a, string src)
        {
            q = SecretRedactor.Redact(q.Trim());
            a = SecretRedactor.Redact(a.Trim());
            if (q.Length < 3 || a.Length < 3) return;
            lines.Add(JsonSerializer.Serialize(new
            {
                messages = new[]
                {
                    new { role = "user", content = q },
                    new { role = "assistant", content = a },
                },
                source = src,
            }));
        }
        foreach (var m in Modes)
        {
            foreach (var l in m.Lessons)
                Add($"Explain {l.Title} in {m.Id}, simple words", l.Body, "lesson:" + m.Id);
            foreach (var qz in m.Quizzes)
                Add(qz.Q, qz.Options[qz.Answer] + ". " + qz.Why, "quiz:" + m.Id);
            foreach (var (front, back) in m.Cards)
                Add(front, back, "card:" + m.Id);
        }
        foreach (var c in LoadIndex(dir).Take(200))
            Add($"From my {c.Pack} notes ({c.File}), summarise this part",
                c.Text.Length > 600 ? c.Text[..600] : c.Text, "pack:" + c.Pack);
        foreach (var mistake in s.Mistakes.Take(50))
            Add("What mistake should I avoid? " + mistake,
                "Mone rakho, Sir: " + mistake, "mistake");
        // Approved chats only: recent history, scrubbed, Q/A pairs.
        try
        {
            var hist = JarvisCore.RecentHistory(40);
            for (int i = 0; i + 1 < hist.Count; i++)
                if (hist[i].Role == "user" && hist[i + 1].Role == "jarvis" &&
                    !hist[i + 1].Text.Contains("•••"))
                    Add(hist[i].Text, hist[i + 1].Text, "chat");
        }
        catch { }
        File.WriteAllLines(outPath, lines);
        return $"Dataset export holo, Sir: {lines.Count} Q&A JSONL, " +
               $"secret scrub kora.\n{outPath}\n" +
               "Eta future fine-tune er jonno. Ekhon model train hoy nai, " +
               "sudhu data ready.";
    }

    // ---- Ollama Modelfile (persona + knowledge summary, approval) ----
    public static string ModelfileText(string modeId, TrainingState s, string? dir = null)
    {
        var mode = FindMode(modeId) ?? Modes[0];
        var sb = new StringBuilder();
        sb.AppendLine("FROM llama3.2:3b");
        sb.AppendLine("PARAMETER temperature 0.4");
        sb.AppendLine("SYSTEM \"\"\"You are Jarvis, dynamo's assistant, " +
            $"specialised in {mode.Name}. Answer in simple short English, " +
            "roman Bengali mix when user uses it. " + mode.Safety +
            " Never help attack real people/sites, never auto-trade real " +
            "money, risky action always ask approval. Knowledge summary:");
        foreach (var l in mode.Lessons)
            sb.AppendLine("- " + l.Title + ": " +
                (l.Body.Length > 220 ? l.Body[..220] : l.Body));
        var packChunks = LoadIndex(dir).Where(c => c.Pack == modeId).Take(6);
        foreach (var c in packChunks)
            sb.AppendLine("- Note (" + c.File + "): " +
                (c.Text.Length > 220 ? c.Text[..220].Replace("\n", " ") : c.Text.Replace("\n", " ")));
        sb.AppendLine("\"\"\"");
        return sb.ToString();
    }

    public static async Task<string> CreateOllamaModelAsync(string modeId,
        TrainingState s, string? dir = null, CancellationToken ct = default)
    {
        string name = "jarvis-" + modeId;
        Directory.CreateDirectory(Dir(dir));
        string mfPath = Path.Combine(Dir(dir), "Modelfile." + name);
        await File.WriteAllTextAsync(mfPath, ModelfileText(modeId, s, dir), ct);
        string? exe = OllamaLauncher.FindExe();
        if (exe == null)
            return $"Modelfile ready, Sir: {mfPath}\n" +
                   "Ollama install nai, tai model create hoy nai. " +
                   "'brain setup' diye local brain age setup koro.";
        try
        {
            var psi = new ProcessStartInfo(exe, $"create {name} -f \"{mfPath}\"")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return "Ollama start holo na, Sir.";
            string outText = await p.StandardOutput.ReadToEndAsync(ct);
            string errText = await p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            if (p.ExitCode == 0)
                return $"Model create holo, Sir: {name} (llama3.2:3b base + " +
                       $"{modeId} persona/knowledge). Settings e model " +
                       $"'{name}' bosale ei brain cholbe. Eta fine-tune na, " +
                       "persona wrap.";
            return "Model create fail, Sir: " +
                   SecretRedactor.Redact((errText + outText).Trim()
                       .Split('\n').LastOrDefault() ?? "unknown") +
                   $"\nModelfile: {mfPath}";
        }
        catch (Exception ex)
        {
            return "Model create fail, Sir: " + ex.Message + $"\nModelfile: {mfPath}";
        }
    }

    // ---- command router ----
    public static async Task<(string tag, string reply)?> TryHandleAsync(
        string q, Func<ApprovalRequest, Task<bool>> approver,
        CancellationToken ct = default)
    {
        string t = q.Trim();
        string low = t.ToLowerInvariant().TrimEnd('.', '!', '?').Trim();
        var s = Load();

        if (low is "v49" or "v4.9" or "training" or "training help" or
            "training status" or "train status")
            return ("Training", StatusText(s));

        var trainM = Regex.Match(low,
            @"^(?:train|training mode|start training)\s+(hacking|trading|coding|networking|custom)(?:\s+(.+))?$");
        if (trainM.Success)
        {
            string id = trainM.Groups[1].Value;
            if (id == "custom")
            {
                string topic = (trainM.Groups[2].Value ?? "").Trim();
                if (topic.Length == 0)
                    return ("Training", "Topic bolo, Sir: 'train custom <topic>' " +
                                        "(jemon train custom english).");
                id = "custom-" + Regex.Replace(topic, @"[^a-z0-9]+", "-").Trim('-');
            }
            s.Mode = id; TouchDay(s); Save(s);
            var mode = FindMode(id)!;
            return ("Training",
                $"{mode.Name} training start, Sir. {mode.Safety}\n" +
                $"'next training lesson' bolo, ba 'quiz training'. " +
                $"Level {s.Level}, XP {s.Xp}.");
        }

        if (low is "next training lesson" or "training lesson" or
            "next lesson training" or "lesson training")
        {
            var mode = FindMode(s.Mode);
            if (mode == null)
                return ("Training", "Age mode choose koro, Sir: 'train hacking' / " +
                                    "'train trading' / 'train coding' / " +
                                    "'train networking' / 'train custom <topic>'.");
            int done = s.LessonDone.GetValueOrDefault(mode.Id);
            if (done >= mode.Lessons.Length)
                return ("Training", $"{mode.Name} sob lesson sesh, Sir 🎉 " +
                                    "'quiz training' ba 'daily practice' dao, " +
                                    "ba notun pack add koro.");
            var lesson = mode.Lessons[done];
            s.LessonDone[mode.Id] = done + 1;
            s.Xp += 30; TouchDay(s); Save(s);
            return ("Training",
                $"Lesson {done + 1}/{mode.Lessons.Length}: {lesson.Title}\n" +
                lesson.Body + $"\n+30 XP (total {s.Xp}, Level {s.Level}). " +
                "'quiz training' ba 'teach back' try koro.");
        }

        if (low is "quiz training" or "training quiz" or "quiz me training")
        {
            var mode = FindMode(s.Mode);
            if (mode == null)
                return ("Training", "Age mode choose koro, Sir: 'train hacking' etc.");
            s.QuizMode = Array.IndexOf(Modes, mode);
            if (s.QuizMode < 0) s.QuizMode = 99; // custom
            s.QuizIndex = 0; s.QuizScore = 0; Save(s);
            return ("Training", QuizText(mode, 0));
        }

        // quiz answer: "answer a/b/c" or bare a/b/c while quiz running
        var ansM = Regex.Match(low, @"^(?:answer\s+)?([abc])$");
        if (ansM.Success && s.QuizMode >= 0)
        {
            var mode = s.QuizMode == 99 ? FindMode(s.Mode) : Modes[s.QuizMode];
            if (mode == null || s.QuizIndex >= mode.Quizzes.Length)
            { s.QuizMode = -1; Save(s); return null; }
            var quiz = mode.Quizzes[s.QuizIndex];
            int pick = ansM.Groups[1].Value[0] - 'a';
            bool ok = pick == quiz.Answer;
            if (ok) { s.QuizScore++; s.Xp += 20; }
            else
            {
                s.Mistakes.Add($"{mode.Id}: {quiz.Q} Sothik: " +
                               quiz.Options[quiz.Answer]);
                if (s.Mistakes.Count > 100) s.Mistakes.RemoveAt(0);
            }
            s.QuizIndex++; TouchDay(s);
            string head = ok ? "Sothik, Sir ✅ +20 XP. " : "Bhul, Sir. ";
            head += quiz.Why;
            if (s.QuizIndex >= mode.Quizzes.Length)
            {
                int total = mode.Quizzes.Length, score = s.QuizScore;
                s.QuizMode = -1; Save(s);
                return ("Training", head +
                    $"\nQuiz sesh: {score}/{total}, XP {s.Xp}, Level {s.Level}. " +
                    (score < total ? "'mistake notebook' dekho." : "Perfect 🎉"));
            }
            Save(s);
            return ("Training", head + "\n" + QuizText(mode, s.QuizIndex));
        }

        if (low is "flashcards" or "flashcard" or "training flashcards")
        {
            var mode = FindMode(s.Mode);
            if (mode == null) return ("Training", "Age mode choose koro, Sir.");
            s.Xp += 10; TouchDay(s); Save(s);
            return ("Training", mode.Name + " flashcards (+10 XP):\n" +
                string.Join("\n", mode.Cards.Select(c => $"Q: {c.Item1}\nA: {c.Item2}")));
        }

        if (low is "daily practice" or "practice today" or "training practice")
        {
            var mode = FindMode(s.Mode);
            if (mode == null) return ("Training", "Age mode choose koro, Sir.");
            var card = mode.Cards[DateTime.Now.DayOfYear % mode.Cards.Length];
            var quiz = mode.Quizzes[DateTime.Now.DayOfYear % mode.Quizzes.Length];
            TouchDay(s); Save(s);
            return ("Training",
                $"Daily practice ({mode.Name}), Sir. Streak {s.Streak} din.\n" +
                $"Flashcard: {card.Item1} -> {card.Item2}\n" +
                $"Quiz: {quiz.Q}\n" +
                string.Join("\n", quiz.Options.Select((o, i) =>
                    $"  {(char)('a' + i)}) {o}")) +
                "\n'quiz training' diye full quiz dao.");
        }

        if (low is "mistake notebook" or "my mistakes" or "mistakes")
            return ("Training", s.Mistakes.Count == 0
                ? "Mistake notebook khali, Sir. Quiz dao, bhul hole ekhane jabe."
                : "Mistake notebook, Sir:\n" +
                  string.Join("\n", s.Mistakes.TakeLast(10).Select(m => "- " + m)));

        if (low is "teach back" or "teachback")
        {
            var mode = FindMode(s.Mode);
            if (mode == null) return ("Training", "Age mode choose koro, Sir.");
            int done = Math.Max(1, s.LessonDone.GetValueOrDefault(mode.Id));
            var lesson = mode.Lessons[Math.Min(done, mode.Lessons.Length) - 1];
            s.TeachTopic = mode.Id + "|" + lesson.Title; Save(s);
            return ("Training",
                $"Teach-back, Sir: '{lesson.Title}' amake nijer bhashay " +
                "bujhiye bolo. 'teach: <tomar explanation>' likho.");
        }
        var teachM = Regex.Match(t, @"(?i)^teach:\s*(.+)$", RegexOptions.Singleline);
        if (teachM.Success && s.TeachTopic.Length > 0)
        {
            string[] parts = s.TeachTopic.Split('|');
            var mode = FindMode(parts[0]);
            var lesson = mode?.Lessons.FirstOrDefault(l => l.Title == parts[1]);
            string text = teachM.Groups[1].Value.ToLowerInvariant();
            int hit = lesson?.Keys.Count(k => text.Contains(k)) ?? 0;
            int total = lesson?.Keys.Length ?? 1;
            s.TeachTopic = "";
            if (hit >= Math.Max(1, total / 2))
            {
                s.Xp += 40; TouchDay(s); Save(s);
                return ("Training",
                    $"Bhalo bujhiyecho, Sir ✅ {hit}/{total} key point mileche. " +
                    $"+40 XP (total {s.Xp}).");
            }
            s.Mistakes.Add($"{parts[0]} teach-back: {parts[1]} key point miss");
            Save(s);
            return ("Training",
                $"Ektu baki ache, Sir: {hit}/{total} key point. Lesson ta " +
                "abar pore 'teach back' try koro. Mistake notebook e gelo.");
        }

        var packM = Regex.Match(t, @"(?i)^add training file\s+(.+)$");
        if (packM.Success)
            return ("Training", await AddPackAsync(packM.Groups[1].Value, s, ct: ct));

        var searchM = Regex.Match(t, @"(?i)^training search\s+(.+)$");
        if (searchM.Success)
            return ("Training", SearchPacks(searchM.Groups[1].Value.Trim()));

        if (low is "export training dataset" or "training dataset" or
            "export dataset")
        {
            if (!await ApprovalGate.AskAsync(approver, new ApprovalRequest(
                    "training_dataset_export", 2,
                    "Export training dataset JSONL (secret-scrubbed, local file)",
                    "training"), TimeSpan.FromSeconds(60)))
                return ("Training", "Denied, Sir. Dataset export kori nai.");
            return ("Training", ExportDataset(s));
        }

        var modelM = Regex.Match(low,
            @"^create (?:jarvis-)?(hacking|trading|coding|networking) model$");
        if (modelM.Success)
        {
            string modeId = modelM.Groups[1].Value;
            if (!await ApprovalGate.AskAsync(approver, new ApprovalRequest(
                    "ollama_create_model", 2,
                    $"Create local Ollama model jarvis-{modeId} " +
                    "(persona + knowledge summary, base llama3.2:3b)",
                    "jarvis-" + modeId), TimeSpan.FromSeconds(60)))
                return ("Training", "Denied, Sir. Model create kori nai.");
            return ("Training", await CreateOllamaModelAsync(modeId, s, ct: ct));
        }

        return null;
    }

    static string QuizText(TrainMode mode, int i)
    {
        var quiz = mode.Quizzes[i];
        return $"Quiz {i + 1}/{mode.Quizzes.Length} ({mode.Name}): {quiz.Q}\n" +
               string.Join("\n", quiz.Options.Select((o, j) =>
                   $"  {(char)('a' + j)}) {o}")) +
               "\n'answer a/b/c' bolo.";
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void T(bool ok, string name) { if (!ok) f.Add(name); }
        string dir = Path.Combine(Path.GetTempPath(),
            "jarvis-training-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            T(Modes.Length == 4 && Modes.All(m => m.Lessons.Length >= 3 &&
              m.Quizzes.Length >= 3 && m.Cards.Length >= 3), "modes-shape");
            T(Modes.All(m => m.Quizzes.All(q => q.Answer >= 0 &&
              q.Answer < q.Options.Length)), "quiz-answers");
            T(FindMode("custom-english") != null, "custom-mode");
            var s = new TrainingState { Mode = "hacking", Xp = 250 };
            Save(s, dir);
            var back = Load(dir);
            T(back.Mode == "hacking" && back.Level == 2, "state-roundtrip");
            // pack index + search (temp file inside training dir is not in
            // PathGuard roots, so test chunk logic via direct index write)
            var chunks = new List<TrainChunk>
            {
                new("hacking", "notes.txt",
                    "XSS defence is output encoding and CSP headers."),
            };
            Directory.CreateDirectory(Dir(dir));
            File.WriteAllText(IndexPath(dir), JsonSerializer.Serialize(chunks));
            T(SearchPacks("xss encoding", dir).Contains("output encoding"),
                "pack-search");
            string mf = ModelfileText("trading", s, dir);
            T(mf.Contains("FROM llama3.2:3b") && mf.Contains("paper") &&
              !mf.Contains("sk-"), "modelfile");
            string export = ExportDataset(s, dir);
            T(export.Contains("JSONL"), "dataset-export");
            string? ds = Directory.GetFiles(Dir(dir), "training-dataset-*.jsonl")
                .FirstOrDefault();
            T(ds != null && File.ReadAllText(ds).Contains("\"messages\"") &&
              !File.ReadAllText(ds).Contains("password="), "dataset-content");
        }
        catch (Exception ex) { f.Add("exception:" + ex.GetType().Name); }
        finally { try { Directory.Delete(dir, true); } catch { } }
        return f;
    }
}
