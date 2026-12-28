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
