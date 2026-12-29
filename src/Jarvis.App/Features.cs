using System.Text.RegularExpressions;

namespace Jarvis.App;

// v5.9.1 morning briefing on open + later sequential features.
// Pure logic here (selftested); UI/brain wiring in MainWindow.
public static class BriefingOnOpen
{
    public static string Greeting(DateTime now, string lang) =>
        now.Hour < 12 ? lang switch { "hi" => "Good morning", "bn" => "Shubho shokal", _ => "Good morning" }
        : now.Hour < 17 ? lang switch { "hi" => "Good afternoon", "bn" => "Shubho dupur", _ => "Good afternoon" }
        : lang switch { "hi" => "Good evening", "bn" => "Shubho shondha", _ => "Good evening" };

    // Once per day on first open; never in safe mode / during call.
    public static bool ShouldBrief(bool enabled, string lastDate,
        DateTime now, bool safeMode, bool inCall) =>
        enabled && !safeMode && !inCall &&
        lastDate != now.ToString("yyyy-MM-dd");

    public static string Compose(DateTime now, string lang, string honorific,
        string weather, List<string> agenda, string battery,
        string brainStatus)
    {
        string addr = honorific.Length > 0 ? ", " + honorific : "";
        var lines = new List<string>
        {
            $"{Greeting(now, lang)}{addr}. {now:dddd, d MMMM}, {now:h:mm tt}.",
            weather.Length > 0 ? weather
                : (lang == "hi" ? "Weather abhi nahi mil raha (offline ho sakta hai)."
                   : lang == "bn" ? "Weather ekhon pachhi na (offline hote pare)."
                   : "Weather is not available right now (may be offline)."),
            agenda.Count == 0
                ? (lang == "hi" ? "Aaj ka agenda khali hai, koi reminder nahi."
                   : lang == "bn" ? "Aaj agenda khali, kono reminder nai."
                   : "Today's agenda is empty, no reminders.")
                : (lang == "hi" ? "Aaj ka kaam: " : lang == "bn" ? "Aaj kaaj: " : "Today: ")
                  + string.Join("; ", agenda),
            (lang == "hi" ? "Battery: " : "Battery: ") + battery + ".",
            (lang == "hi" ? "Brain: " : "Brain: ") + brainStatus + ".",
        };
        return string.Join("\n", lines);
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        var morning = new DateTime(2026, 12, 29, 8, 0, 0);
        C("briefing-once-day", ShouldBrief(true, "2026-12-28", morning, false, false) &&
            !ShouldBrief(true, "2026-12-29", morning, false, false) &&
            !ShouldBrief(false, "", morning, false, false) &&
            !ShouldBrief(true, "", morning, true, false) &&
            !ShouldBrief(true, "", morning, false, true));
        string text = Compose(morning, "en", "Sir", "", new(), "87% Charging", "local llama3.2:3b ready");
        C("briefing-compose-honest", text.Contains("Good morning, Sir") &&
            text.Contains("Weather is not available") &&
            text.Contains("agenda is empty") && text.Contains("87%") &&
            text.Contains("llama3.2:3b"));
        string hi = Compose(morning, "hi", "Sir", "Weather 20C",
            new() { "class 10 baje" }, "50%", "local ready");
        C("briefing-lang-hi", hi.Contains("Aaj ka kaam") && hi.Contains("class"));
        return f;
    }
}

// v5.9.2 screenshot explain: approval every time (MainWindow
// ConfirmAsync), capture memory-only, OCR/vision via brain,
// simple explain, never save/send without approval.
public static class ScreenshotExplain
{
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        C("screen-intent-en", ScreenSeeIntent.IsScreenRequest("explain this error") &&
            ScreenSeeIntent.IsScreenRequest("what is on my screen"));
        C("screen-intent-hindi", ScreenSeeIntent.IsScreenRequest("screenshot explain karo") &&
            ScreenSeeIntent.IsScreenRequest("screen par kya hai") &&
            ScreenSeeIntent.IsScreenRequest("error samjhao"));
        C("screen-intent-no-hijack", !ScreenSeeIntent.IsScreenRequest("explain gravity") &&
            !ScreenSeeIntent.IsScreenRequest("screenshot ka matlab kya hai"));
        return f;
    }
}

// v5.9.3 file finder: natural search in Documents/Downloads/
// Desktop only, show matches, open only on confirm, never delete.
public static class FileFinder
{
    static readonly string[] Stop =
        { "mera","meri","my","file","kahan","hai","kaha","find","search",
          "dhundo","dhoondo","khojo","please","jarvis","the","a","an",
          "wala","wali","document","documents","download","downloads",
          "desktop","me","mein","par","ko","ka","ki" };
    public static string? ParseQuery(string? text)
    {
        string t = Regex.Replace((text ?? "").ToLowerInvariant()
            .Trim().TrimEnd('.', '!', '?'), @"\s+", " ");
        bool intent = t.Contains("kahan hai") || t.Contains("kaha hai") ||
            t.StartsWith("find ") || t.StartsWith("search ") ||
            t.Contains("dhundo") || t.Contains("dhoondo") ||
            t.Contains("khojo") || t.StartsWith("file finder");
        if (!intent) return null;
        if (t.Contains("delete") || t.Contains("hatao")) return "__DELETE__";
        var words = t.Split(' ').Where(w => !Stop.Contains(w) && w.Length > 1)
            .ToList();
        return words.Count == 0 ? null : string.Join(" ", words);
    }
    public static List<string> Rank(IEnumerable<string> paths, string query)
    {
        var terms = query.ToLowerInvariant().Split(' ',
            StringSplitOptions.RemoveEmptyEntries);
        return paths
            .Select(p => (p, score: terms.Count(term =>
                Path.GetFileName(p).ToLowerInvariant().Contains(term))))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score)
            .ThenByDescending(x => { try { return File.GetLastWriteTime(x.p); }
                                      catch { return DateTime.MinValue; } })
            .Take(8).Select(x => x.p).ToList();
    }
    public static List<string> Search(string query)
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile), "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        };
        var found = new List<string>();
        foreach (string r in roots)
        {
            try
            {
                if (!Directory.Exists(r)) continue;
                found.AddRange(Directory.EnumerateFiles(r, "*",
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        MaxRecursionDepth = 4,
                        IgnoreInaccessible = true,
                    }).Take(4000));
            }
            catch { }
        }
        return Rank(found, query);
    }
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        C("filefinder-parse", ParseQuery("mera resume kahan hai") == "resume" &&
            ParseQuery("find my tax pdf") == "tax pdf" &&
            ParseQuery("what is a file") == null &&
            ParseQuery("resume delete karo dhundo") == "__DELETE__");
        var ranked = Rank(new[]
            { @"C:\Users\x\Downloads\resume-old.pdf",
              @"C:\Users\x\Documents\photo.png",
              @"C:\Users\x\Desktop\my-resume.docx" }, "resume");
        C("filefinder-rank", ranked.Count == 2 &&
            ranked.All(x => x.Contains("resume")));
        return f;
    }
}

// v5.9.4 clipboard helper: explain/translate on command only,
// approval before reading, result in chat only, never auto-send.
public static class ClipboardHelper
{
    public static (string action, string target)? Parse(string? text)
    {
        string t = Regex.Replace((text ?? "").ToLowerInvariant()
            .Trim().TrimEnd('.', '!', '?'), @"\s+", " ");
        if (!t.Contains("clipboard") && !t.Contains("copy kiya") &&
            !t.Contains("copied text")) return null;
        if (t.Contains("translate") || t.Contains("hindi me") ||
            t.Contains("english me") || t.Contains("bangla") ||
            t.Contains("bengali"))
        {
            string target = t.Contains("english") ? "English"
                : t.Contains("bangla") || t.Contains("bengali") ? "Bengali"
                : "Hindi (Roman)";
            return ("translate", target);
        }
        if (t.Contains("explain") || t.Contains("samjhao") ||
            t.Contains("matlab") || t.Contains("summary") ||
            t.Contains("padho") || t.Contains("read"))
            return ("explain", "");
        return null;
    }
    public static string BrainPrompt(string action, string target, string clip) =>
        action == "translate"
            ? $"Translate this clipboard text to {target}, simple words. " +
              "Give only the translation + one line meaning if hard:\n" + clip
            : "Explain this clipboard text in simple short words, same " +
              "language as the text. What it means, any important point:\n" + clip;
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        C("clipboard-parse", Parse("clipboard explain karo")?.action == "explain" &&
            Parse("clipboard translate karo hindi me")?.target == "Hindi (Roman)" &&
            Parse("clipboard english me translate karo")?.target == "English" &&
            Parse("what is clipboard") == null &&
            Parse("explain gravity") == null);
        C("clipboard-prompt", BrainPrompt("translate", "Hindi (Roman)", "hello")
            .Contains("Hindi") && BrainPrompt("explain", "", "x").Contains("Explain"));
        return f;
    }
}

// v5.9.5 study mode plus: lessons/Q&A/quiz/flashcards/mistake
// notebook, simple language, progress saved (StudyMode DB).
public static class StudyPlus
{
    public static string Menu(int done, int quizOk, int next) =>
        $"Study mode, Sir. Progress saved: {done}/14 lessons, {quizOk} quiz correct.\n" +
        $"Next: Lesson {next}. Bolo: 'lesson {next}' (padho), 'quiz' (sawal), " +
        "'flashcard' (yaad karo), 'mistake notebook' (galtiyaan), " +
        "ya koi sawal pucho simple me samjhaunga.";
    public static (string front, string back) Flashcard(int lesson)
    {
        var l = StudyMode.Lessons[Math.Clamp(lesson, 1, StudyMode.Lessons.Length) - 1];
        return ($"Lesson {l.N} {l.Title}: {l.Quiz}",
                $"{(char)('A' + l.Answer)}) {l.Options[l.Answer]} — {l.Body}");
    }
    public static string? Parse(string? text)
    {
        string t = Regex.Replace((text ?? "").ToLowerInvariant()
            .Trim().TrimEnd('.', '!', '?'), @"\s+", " ");
        return t switch
        {
            "study mode" or "study" or "padhai" or "porashona" or
            "study shuru karo" => "menu",
            "flashcard" or "flashcards" or "study flashcard" => "flashcard",
            "quiz" or "study quiz" or "quiz do" => "quiz",
            "mistake notebook" or "meri galtiyaan" or "my mistakes" => "mistakes",
            "study progress" or "mera progress" => "progress",
            _ => null,
        };
    }
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        C("study-parse", Parse("study mode") == "menu" &&
            Parse("flashcard") == "flashcard" && Parse("quiz do") == "quiz" &&
            Parse("mistake notebook") == "mistakes" &&
            Parse("what is study") == null);
        var card = Flashcard(4);
        C("study-flashcard", card.front.Contains("DHCP") &&
            card.back.Contains("Discover"));
        C("study-menu", Menu(3, 2, 4).Contains("3/14") &&
            Menu(3, 2, 4).Contains("flashcard"));
        return f;
    }
}

// v5.9.7 PC health: battery/charging, RAM/CPU heavy apps, disk,
// temperature honest (usually unavailable without admin/sensor),
// warning thresholds + charger reminder.
public static class PcHealth
{
    public static List<string> Warnings(int batteryPct, bool charging,
        int ramLoadPct, double cpuPct, double diskFreeGb)
    {
        var w = new List<string>();
        if (!charging && batteryPct >= 0 && batteryPct < 30)
            w.Add($"Battery {batteryPct}% hai, Sir — charger lagao.");
        if (ramLoadPct > 85)
            w.Add($"RAM {ramLoadPct}% full hai — heavy app band karne se speed badhegi.");
        if (cpuPct > 85)
            w.Add($"CPU {cpuPct:F0}% busy hai — thoda ruk ke heavy kaam karo.");
        if (diskFreeGb >= 0 && diskFreeGb < 10)
            w.Add($"Disk C me sirf {diskFreeGb:F1} GB free hai — purani badi file saaf karo.");
        return w;
    }
    public static string? Parse(string? text)
    {
        string t = Regex.Replace((text ?? "").ToLowerInvariant()
            .Trim().TrimEnd('.', '!', '?'), @"\s+", " ");
        return t is "pc health" or "laptop health" or "pc check karo" or
            "laptop check karo" or "system health" or "health check pc" or
            "laptop garam hai kya" or "pc slow kyun hai" or
            "battery check karo" ? "health" : null;
    }
    public static string Report()
    {
        int batt = -1; bool charging = true;
        try
        {
            batt = Windows.System.Power.PowerManager.RemainingChargePercent;
            charging = Windows.System.Power.PowerManager.BatteryStatus !=
                       Windows.System.Power.BatteryStatus.Discharging;
        }
        catch { }
        var (used, total, load) = WinNative.Ram();
        double cpu = WinNative.CpuPercent();
        double freeGb = -1, totalGb = 0;
        try
        {
            var c = DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady &&
                d.Name.StartsWith("C", StringComparison.OrdinalIgnoreCase));
            if (c != null)
            {
                freeGb = c.AvailableFreeSpace / 1073741824.0;
                totalGb = c.TotalSize / 1073741824.0;
            }
        }
        catch { }
        string heavy = "";
        try
        {
            heavy = string.Join(", ", System.Diagnostics.Process.GetProcesses()
                .Select(pr => { try { return (pr.ProcessName,
                    mb: pr.WorkingSet64 / 1048576); } catch { return (ProcessName: "", mb: 0L); } })
                .Where(x => x.mb > 150)
                .GroupBy(x => x.ProcessName)
                .Select(g => (name: g.Key, mb: g.Sum(x => x.mb)))
                .OrderByDescending(x => x.mb).Take(5)
                .Select(x => $"{x.name} {x.mb} MB"));
        }
        catch { }
        var warn = Warnings(batt, charging, (int)load, cpu, freeGb);
        return "PC health, Sir:\n" +
            $"- Battery: {(batt < 0 ? "pata nahi" : batt + "%")} " +
            $"{(charging ? "(charging/plugged)" : "(battery par hai)")}\n" +
            $"- RAM: {used:F1}/{total:F1} GB ({load}%) · CPU: " +
            $"{(cpu < 0 ? "?" : cpu.ToString("F0") + "%")}\n" +
            $"- Disk C: {(freeGb < 0 ? "pata nahi" : $"{freeGb:F1} GB free / {totalGb:F0} GB")}\n" +
            $"- Heavy apps: {(heavy.Length == 0 ? "koi bada nahi" : heavy)}\n" +
            "- Temperature: is laptop par bina admin/sensor ke sahi temp nahi milta, guess nahi karunga.\n" +
            (warn.Count == 0 ? "- Warning: koi nahi, sab theek hai."
                             : "- Warning: " + string.Join(" ", warn));
    }
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        C("pchealth-warn", Warnings(20, false, 90, 95, 5).Count == 4 &&
            Warnings(20, false, 50, 10, 100)[0].Contains("charger") &&
            Warnings(87, true, 50, 10, 100).Count == 0);
        C("pchealth-parse", Parse("pc health") == "health" &&
            Parse("laptop garam hai kya") == "health" &&
            Parse("what is health") == null);
        C("pchealth-report", Report().Contains("PC health") &&
            Report().Contains("Temperature"));
        return f;
    }
}
