using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.App;

// Call Mode (next version) (dynamo's queued feature): continuous voice
// conversation like a phone call. Tap the call button (or say
// "call mode" / "baat karo"): Jarvis listens, you speak, a short
// silence ends your turn (VAD), Jarvis thinks, answers SHORT by
// voice, then listens again. Speaking while Jarvis talks barges
// in and stops the reply. End with the End button, Esc, or
// "call band karo" / "end call" / "bye Jarvis".
//
// Adaptation, honestly: the local model does NOT retrain live.
// Corrections ("nahi, mera matlab ..."), preferences, names and
// repeated mistakes are saved as memory facts + rules + mistake
// notebook entries and injected into the next brain prompt, so
// Jarvis applies them next time. An API key (Settings) makes the
// brain smarter; the local brain still works without one.
//
// This file is pure logic + a JSON store, selftested without a
// GUI or microphone. Mic/TTS plumbing lives in Voice.cs, the
// call state machine + UI in MainWindow.xaml.cs.

public enum CallState { Off, Listening, Thinking, Speaking }

public static class CallMode
{
    // Set by MainWindow while a call is live. BrainRouter reads it
    // to ask for short spoken replies; SpeakReply reads it to trim
    // long replies before TTS. Always reset on end-call.
    public static volatile bool Active;
    public static volatile CallState State = CallState.Off;

    public const string HonestNote =
        "Note: local model live retrain nahi hota — Jarvis memory + " +
        "rules + mistake notebook se seekhta hai aur agli baar apply " +
        "karta hai. API key (Settings) se brain aur smart hoga.";

    static string Norm(string? text) =>
        Regex.Replace((text ?? "").Trim().Trim('"').ToLowerInvariant()
            .TrimEnd('.', '!', '?').Trim(), @"\s+", " ");

    // ---- start / end commands (exact-ish phrases only, so normal
    // questions are never hijacked into a call) ----
    public static bool IsStartCommand(string? text)
    {
        string t = Norm(text);
        t = Regex.Replace(t, @"^(jarvis|hey jarvis|ok jarvis)[,\s]+", "");
        return t is "call mode" or "start call" or "start call mode" or
            "call karo" or "jarvis call karo" or "baat karo" or
            "mujhse baat karo" or "talk to me" or "lets talk" or
            "let's talk" or "phone call mode" or "voice call" or
            "call shuru karo" or "call start karo";
    }

    public static bool IsEndCommand(string? text)
    {
        string t = Norm(text);
        t = Regex.Replace(t, @"^(jarvis|hey jarvis|ok jarvis)[,\s]+", "");
        return t is "end call" or "stop call" or "call band karo" or
            "call khatam karo" or "call end karo" or "bye jarvis" or
            "bye" or "bas itna hi" or "bas" or "phone rakho" or
            "hang up" or "call cut karo";
    }

    // ---- VAD / end-of-speech (pure; Voice.cs feeds 100 ms frames) ----
    // Call turn ends after real speech + a short silence, so the
    // user never presses anything. Shorter silence than push-to-
    // talk (1200 ms) keeps the call feeling like a conversation.
    public const float SpeechThreshold = 0.02f;   // rms, normal mic
    public const float BargeThreshold = 0.055f;   // rms, over TTS echo
    public const int EndSilenceMs = 900;
    public const int MinSpeechMs = 300;
    public const int MaxTurnMs = 20000;
    public const int NoSpeechMs = 12000;          // then prompt/end
    public const int BargeSpeechMs = 300;         // sustained voice
    public const int BargeEchoGuardMs = 600;      // ignore TTS start

    public enum VadAction { KeepListening, EndTurn, NoSpeech, IgnoreNoise }

    public static VadAction Decide(int speechMs, int silenceMs, int totalMs)
    {
        if (speechMs >= MinSpeechMs &&
            (silenceMs >= EndSilenceMs || totalMs >= MaxTurnMs))
            return VadAction.EndTurn;
        if (speechMs == 0 && totalMs >= NoSpeechMs)
            return VadAction.NoSpeech;
        if (speechMs > 0 && speechMs < MinSpeechMs && silenceMs >= 900)
            return VadAction.IgnoreNoise; // click / cough, keep waiting
        return VadAction.KeepListening;
    }

    // Barge-in: user voice over Jarvis's own TTS. Higher threshold
    // + sustained speech + echo guard at playback start, so the
    // speaker hearing itself does not cut every reply. Headphones
    // make this most reliable; that is stated in the UI/docs.
    public static bool ShouldBargeIn(float rms, int sustainedMs,
        int msSincePlaybackStart) =>
        msSincePlaybackStart >= BargeEchoGuardMs &&
        rms > BargeThreshold && sustainedMs >= BargeSpeechMs;

    // ---- heard-text cleanup for Hindi/English/Roman mix ----
    // Whisper base.en is an English model: Roman Hindi arrives
    // approx. Fix the common call words deterministically; never
    // rewrite the user's meaning beyond these known phrases.
    static readonly (string from, string to)[] HeardFixes =
    {
        ("nahi mera matlab", "nahi, mera matlab"),
        ("nahin mera matlab", "nahi, mera matlab"),
        ("mera matlab hai", "mera matlab"),
        ("call band karo", "call band karo"),
        ("band karo", "band karo"),
        ("baat karo", "baat karo"),
        ("samajh gaya", "samajh gaya"),
        ("samajh gaye", "samajh gaya"),
    };

    public static string NormalizeHeard(string? heard)
    {
        string t = Regex.Replace((heard ?? "").Trim().Trim('"'),
            @"\s+", " ");
        string low = t.ToLowerInvariant();
        foreach (var (from, to) in HeardFixes)
            if (low.Contains(from))
            {
                int i = low.IndexOf(from, StringComparison.Ordinal);
                t = t[..i] + to + t[(i + from.Length)..];
                low = t.ToLowerInvariant();
            }
        return t.Trim();
    }

    // Language of the user's turn, for reply-style matching.
    public static string LanguageOf(string? text)
    {
        string t = " " + Norm(text) + " ";
        string[] hindi = { " nahi ", " mera ", " karo ", " bolo ",
            " hai ", " kya ", " mujhe ", " tum ", " aap ", " band ",
            " samajh ", " matlab ", " pasand ", " naam ", " bulao " };
        int hits = hindi.Count(w => t.Contains(w));
        return hits >= 2 ? "hindi-roman" : hits == 1 ? "mixed" : "english";
    }

    // ---- short spoken reply: first 1-2 sentences, hard cap ----
    // Full text still shows in chat; only the voice is shortened.
    public static string ShortSpoken(string? text, int maxChars = 280)
    {
        string t = VoiceService.CleanForSpeech(text ?? "");
        t = Regex.Replace(t, @"https?://\S+", "").Trim();
        t = Regex.Replace(t, @"\s+", " ");
        if (t.Length == 0) return "";
        // Drop list markers / headings that sound bad spoken.
        t = Regex.Replace(t, @"(^|\s)[-•]\s+", "$1");
        var sentences = Regex.Matches(t, @"[^.!?]+[.!?]?")
            .Select(m => m.Value.Trim())
            .Where(s => s.Length > 0).ToList();
        string picked = "";
        foreach (string s in sentences.Take(2))
        {
            if (picked.Length > 0 && picked.Length + 1 + s.Length > maxChars)
                break;
            picked = picked.Length == 0 ? s : picked + " " + s;
            if (picked.Length >= maxChars) break;
        }
        if (picked.Length == 0) picked = t;
        if (picked.Length > maxChars)
        {
            int cut = picked.LastIndexOf(' ', maxChars);
            picked = (cut > 80 ? picked[..cut] : picked[..maxChars])
                .TrimEnd(',', ';', ':') + ".";
        }
        return picked;
    }

    // Brain instruction while a call is live (injected by
    // BrainRouter, never saved to chat history as user text).
    public static string BrainInstruction(string? userText) =>
        "[Call mode: this is a live voice call. Reply SHORT and " +
        "spoken: 1-2 simple sentences, no lists, no links, no " +
        "markdown. Match the user's language mix (" +
        LanguageOf(userText) + ": Hindi/English/Roman as they " +
        "spoke). Apply the learned rules below. Never claim you " +
        "retrained; you learn via memory and rules.]";

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        C("call-start", IsStartCommand("call mode") &&
            IsStartCommand("Jarvis, baat karo") &&
            IsStartCommand("talk to me") &&
            !IsStartCommand("what is call mode in phones") &&
            !IsStartCommand("call mom in 5 minutes"));
        C("call-end", IsEndCommand("call band karo") &&
            IsEndCommand("end call") && IsEndCommand("bye Jarvis") &&
            !IsEndCommand("band karo volume") &&
            !IsEndCommand("what is hang up"));
        C("call-vad-end", Decide(800, 900, 2000) == VadAction.EndTurn &&
            Decide(800, 500, 2000) == VadAction.KeepListening &&
            Decide(5000, 0, 20000) == VadAction.EndTurn);
        C("call-vad-silence", Decide(0, 0, 12000) == VadAction.NoSpeech &&
            Decide(0, 0, 5000) == VadAction.KeepListening &&
            Decide(100, 900, 1500) == VadAction.IgnoreNoise);
        C("call-barge", ShouldBargeIn(0.09f, 300, 2000) &&
            !ShouldBargeIn(0.09f, 300, 300) &&      // echo guard
            !ShouldBargeIn(0.03f, 900, 2000) &&     // too quiet = echo
            !ShouldBargeIn(0.09f, 100, 2000));      // too short = noise
        C("call-heard-fix",
            NormalizeHeard("nahin mera matlab  VS Code open karo")
                .StartsWith("nahi, mera matlab"));
        C("call-language", LanguageOf("nahi mera matlab ye hai") ==
                "hindi-roman" &&
            LanguageOf("what is the time") == "english");
        string longReply = "First point is here. Second point follows. " +
            "Third point should not be spoken in a call. " +
            new string('x', 400);
        string shortReply = ShortSpoken(longReply);
        C("call-short-spoken", shortReply.Contains("First point") &&
            !shortReply.Contains("Third point") &&
            shortReply.Length <= 290);
        C("call-short-empty", ShortSpoken("") == "" &&
            ShortSpoken(null) == "");
        C("call-honest-note", HonestNote.Contains("retrain nahi") &&
            HonestNote.Contains("API key"));
        return f;
    }
}

// One thing Jarvis learned from the user during/after a call.
public sealed record CallAdaptation(string Kind, string Value,
    string MemoryFact, string Reply);

public static class CallAdaptParser
{
    static string Clean(string s) => Regex.Replace(
        (s ?? "").Trim().Trim('"').TrimEnd('.', '!', '?'), @"\s+", " ");

    static bool Safe(string s) =>
        s.Length is >= 2 and <= 220 &&
        !SecretRedactor.ContainsSecret(s) &&
        !Regex.IsMatch(s, @"(?i)\b(password|api key|otp|pin|token|secret)\b");

    // Returns null when the turn is a normal question/command.
    // Order matters: correction > name > preference > mistake.
    public static CallAdaptation? Parse(string? text)
    {
        string t = Clean(text ?? "");
        if (t.Length < 4) return null;
        string low = t.ToLowerInvariant();

        // Correction: "nahi, mera matlab X" / "no, I mean X" /
        // "galat samjhe, X" / "wrong, X chahiye tha".
        var m = Regex.Match(t,
            @"(?i)^(?:nahi|nahin|no|galat samjhe|galat|wrong)[,\s]+" +
            @"(?:mera matlab(?: hai)?|i mean|matlab)?[,\s:]*(.+)$");
        if (m.Success && (low.Contains("matlab") || low.Contains("i mean") ||
                          low.StartsWith("galat") || low.StartsWith("wrong")))
        {
            string v = Clean(m.Groups[1].Value);
            if (Safe(v))
                return new CallAdaptation("correction", v,
                    "Correction from user: when this comes up, user means: " + v,
                    "Samajh gaya, Sir. Note kar liya: " + v +
                    ". Agli baar yahi samjhunga.");
        }
        m = Regex.Match(t, @"(?i)^mera matlab(?: hai)?[,\s:]*(.+)$");
        if (m.Success)
        {
            string v = Clean(m.Groups[1].Value);
            if (Safe(v))
                return new CallAdaptation("correction", v,
                    "Correction from user: when this comes up, user means: " + v,
                    "Samajh gaya, Sir. Note kar liya: " + v + ".");
        }

        // Name: "mera naam X hai" / "my name is X" /
        // "mujhe X bulao" / "call me X".
        m = Regex.Match(t,
            @"(?i)^(?:mera naam|my name is)\s+(.+?)(?:\s+hai)?$");
        if (m.Success)
        {
            string v = Clean(m.Groups[1].Value);
            if (Safe(v) && v.Split(' ').Length <= 4)
                return new CallAdaptation("name", v,
                    "User name is " + v,
                    "Note kar liya, Sir. Aapka naam " + v + " hai.");
        }
        m = Regex.Match(t,
            @"(?i)^(?:mujhe|call me)\s+(.+?)(?:\s+(?:bulao|bolo|kaho))?$");
        if (m.Success && (low.Contains("bulao") || low.StartsWith("call me")))
        {
            string v = Clean(m.Groups[1].Value);
            if (Safe(v) && v.Split(' ').Length <= 3)
                return new CallAdaptation("callname", v,
                    "Call the user " + v,
                    "Theek hai, Sir. Ab se aapko " + v + " bulaunga.");
        }

        // Style preference, explicit and common in calls.
        if (Regex.IsMatch(low,
                @"\b(short|chota|chhota|brief)\b.*\b(bolo|jawab|answer|reply)\b") ||
            low is "short me bolo" or "chota jawab do")
            return new CallAdaptation("preference", "short replies",
                "User prefers short replies",
                "Theek hai, Sir. Ab se short jawab dunga.");
        if (Regex.IsMatch(low, @"\b(detail|details|vistar|bistar)\b.*\b(bolo|batao|jawab)\b"))
            return new CallAdaptation("preference", "detailed replies",
                "User prefers detailed replies",
                "Theek hai, Sir. Detail me bataunga.");

        // Preference: "mujhe X pasand hai" / "I like X" /
        // "I prefer X" / "hamesha X" / "always X" /
        // "kabhi X mat karo" / "never X".
        m = Regex.Match(t, @"(?i)^mujhe\s+(.+?)\s+pasand hai$");
        if (!m.Success) m = Regex.Match(t, @"(?i)^i (?:like|love|prefer)\s+(.+)$");
        if (m.Success)
        {
            string v = Clean(m.Groups[1].Value);
            if (Safe(v))
                return new CallAdaptation("preference", v,
                    "User likes/prefer: " + v,
                    "Note kar liya, Sir. Aapko " + v + " pasand hai.");
        }
        m = Regex.Match(t, @"(?i)^(?:hamesha|always)\s+(.+)$");
        if (m.Success)
        {
            string v = Clean(m.Groups[1].Value);
            if (Safe(v))
                return new CallAdaptation("rule", "always " + v,
                    "Rule from user: always " + v,
                    "Rule note kar liya, Sir: hamesha " + v + ".");
        }
        m = Regex.Match(t,
            @"(?i)^(?:kabhi\s+(.+?)\s+mat \w+|never\s+(.+))$");
        if (m.Success)
        {
            string v = Clean(m.Groups[1].Success && m.Groups[1].Value.Length > 0
                ? m.Groups[1].Value : m.Groups[2].Value);
            if (Safe(v))
                return new CallAdaptation("rule", "never " + v,
                    "Rule from user: never " + v,
                    "Rule note kar liya, Sir: kabhi " + v + " nahi.");
        }

        // Mistake feedback: "tumne galti ki X" / "ye galat hai X" /
        // "you made a mistake X" / "wrong answer X".
        m = Regex.Match(t,
            @"(?i)^(?:tumne galti ki|ye galat hai|you made a mistake|" +
            @"wrong answer|galti ho gayi)[,\s:]*(.*)$");
        if (m.Success)
        {
            string v = Clean(m.Groups[1].Value);
            if (v.Length == 0) v = "user said the last answer was wrong";
            if (Safe(v) || v.StartsWith("user said"))
                return new CallAdaptation("mistake", v,
                    "Mistake to avoid: " + v,
                    "Sorry, Sir. Galti mistake notebook me note kar li. " +
                    "Agli baar dhyan dunga.");
        }
        return null;
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        var corr = Parse("nahi, mera matlab VS Code open karo, Visual Studio nahi");
        C("adapt-correction", corr?.Kind == "correction" &&
            corr.Value.Contains("VS Code"));
        C("adapt-correction-en",
            Parse("no, I mean the blue one")?.Kind == "correction");
        C("adapt-name", Parse("mera naam Subhankar hai")?.Value ==
            "Subhankar");
        C("adapt-callname", Parse("mujhe dynamo bulao")?.Kind ==
            "callname");
        C("adapt-preference",
            Parse("mujhe masala chai pasand hai")?.Kind == "preference" &&
            Parse("I prefer short answers")?.Kind == "preference");
        C("adapt-rule", Parse("hamesha short me bolo") != null &&
            Parse("kabhi lamba jawab mat do")?.Kind == "rule" &&
            Parse("never use my real name in public")?.Kind == "rule");
        C("adapt-mistake",
            Parse("tumne galti ki, date galat batayi")?.Kind == "mistake");
        C("adapt-normal-null", Parse("what is the time") == null &&
            Parse("open notepad") == null &&
            Parse("show me a car") == null);
        C("adapt-secret-refused",
            Parse("mera naam password is hunter2x") == null &&
            Parse("hamesha password is hunter2x yaad rakho") == null);
        return f;
    }
}

// Rules + mistakes learned from calls, persisted as JSON in the
// data folder. Dedupe by normalised text; repeats bump a count
// (a repeated mistake is weighted higher in the brain hint).
// Secrets are refused here too, not only in the parser.
public sealed class CallAdaptStore
{
    public sealed class Entry
    {
        public string Kind { get; set; } = "";
        public string Text { get; set; } = "";
        public int Count { get; set; } = 1;
        public string LastAt { get; set; } = "";
    }
    public sealed class Data
    {
        public List<Entry> Rules { get; set; } = new();
        public List<Entry> Mistakes { get; set; } = new();
    }

    readonly string _dir;
    static readonly object Gate = new();
    public CallAdaptStore(string? dir = null) =>
        _dir = dir ?? JarvisCore.DataDir;
    string JsonPath => Path.Combine(_dir, "call-adaptation.json");
    public const int MaxRules = 200;
    public const int MaxMistakes = 100;

    public Data Load()
    {
        try
        {
            if (File.Exists(JsonPath))
                return JsonSerializer.Deserialize<Data>(
                    File.ReadAllText(JsonPath)) ?? new Data();
        }
        catch { /* corrupt -> empty, never crash a call */ }
        return new Data();
    }

    void Save(Data d)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JsonPath, JsonSerializer.Serialize(d,
            new JsonSerializerOptions { WriteIndented = true }));
    }

    static string Key(string s) => Regex.Replace(
        s.Trim().ToLowerInvariant().TrimEnd('.'), @"\s+", " ");

    // Returns the stored entry, or null if refused (secret/empty).
    public Entry? Add(string kind, string text)
    {
        text = Regex.Replace((text ?? "").Trim(), @"\s+", " ");
        if (text.Length is < 2 or > 300) return null;
        if (SecretRedactor.ContainsSecret(text) ||
            Regex.IsMatch(text, @"(?i)\b(password|api key|otp|pin|token|secret)\b"))
            return null;
        lock (Gate)
        {
            var d = Load();
            var list = kind == "mistake" ? d.Mistakes : d.Rules;
            var existing = list.FirstOrDefault(e => Key(e.Text) == Key(text));
            Entry entry;
            if (existing != null)
            {
                existing.Count++;
                existing.LastAt = DateTimeOffset.Now.ToString("o");
                entry = existing;
            }
            else
            {
                entry = new Entry
                {
                    Kind = kind, Text = text, Count = 1,
                    LastAt = DateTimeOffset.Now.ToString("o")
                };
                list.Add(entry);
            }
            int cap = kind == "mistake" ? MaxMistakes : MaxRules;
            while (list.Count > cap) list.RemoveAt(0); // oldest out
            Save(d);
            return entry;
        }
    }

    // Compact hint for the brain prompt: strongest rules first
    // (repeat count, then recent), capped so a small local model
    // is not flooded. Empty when nothing learned yet.
    public string ContextHint(int maxChars = 900)
    {
        try
        {
            var d = Load();
            if (d.Rules.Count == 0 && d.Mistakes.Count == 0) return "";
            var sb = new StringBuilder(
                "[Learned from user calls — apply these rules: ");
            var parts = d.Rules
                .OrderByDescending(e => e.Count)
                .ThenByDescending(e => e.LastAt)
                .Take(8)
                .Select(e => e.Text + (e.Count > 1 ? $" (x{e.Count})" : ""))
                .ToList();
            sb.Append(string.Join("; ", parts));
            if (d.Mistakes.Count > 0)
            {
                sb.Append(". Mistakes to avoid: ");
                sb.Append(string.Join("; ", d.Mistakes
                    .OrderByDescending(e => e.Count)
                    .ThenByDescending(e => e.LastAt)
                    .Take(5)
                    .Select(e => e.Text +
                        (e.Count > 1 ? $" (repeated x{e.Count})" : ""))));
            }
            sb.Append(']');
            string hint = sb.ToString();
            return hint.Length > maxChars ? hint[..maxChars] + "]" : hint;
        }
        catch { return ""; }
    }

    public string NotebookText()
    {
        var d = Load();
        if (d.Rules.Count == 0 && d.Mistakes.Count == 0)
            return "Call notebook khali hai, Sir. Call me correction " +
                   "ya preference bolo — 'nahi, mera matlab ...' — " +
                   "mai note karke agli baar apply karunga. " +
                   CallMode.HonestNote;
        var sb = new StringBuilder("Call notebook, Sir:\n");
        foreach (var e in d.Rules.TakeLast(10))
            sb.AppendLine($"- [{e.Kind} x{e.Count}] {e.Text}");
        foreach (var e in d.Mistakes.TakeLast(10))
            sb.AppendLine($"- [mistake x{e.Count}] {e.Text}");
        sb.Append(CallMode.HonestNote);
        return sb.ToString().Trim();
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        string dir = Path.Combine(Path.GetTempPath(),
            "jarvis-call-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new CallAdaptStore(dir);
            C("store-empty-hint", store.ContextHint() == "");
            store.Add("correction", "user means VS Code, not Visual Studio");
            store.Add("preference", "short replies");
            var again = store.Add("correction",
                "User means VS Code, not Visual Studio.");
            C("store-dedupe-count", again?.Count == 2 &&
                store.Load().Rules.Count == 2);
            store.Add("mistake", "wrong date given");
            store.Add("mistake", "wrong date given");
            string hint = store.ContextHint();
            C("store-hint", hint.Contains("VS Code") &&
                hint.Contains("Mistakes to avoid") &&
                hint.Contains("repeated x2"));
            C("store-secret-refused",
                store.Add("rule", "password is hunter2x") == null &&
                !store.ContextHint().Contains("hunter2x"));
            C("store-notebook", store.NotebookText()
                .Contains("Call notebook"));
            // Persistence: a fresh store over the same dir sees it.
            C("store-persist", new CallAdaptStore(dir).Load()
                .Mistakes.Count == 1);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
        return f;
    }
}

// v5.9.0 incoming call: Jarvis khud call kare — reminder / morning
// briefing / important alert / update (project progress, mail aaya,
// aaj ka kaam) par incoming-call screen + ringtone, Accept = Call
// Mode, Decline = message chat me + reminder baad me. No spam:
// settings-controlled, important-only option, quiet hours, never
// while already in a call. Laptop incoming/update call only.
public static class IncomingCallPolicy
{
    public static readonly string[] Kinds =
        { "reminder", "briefing", "alert", "project", "mail", "today" };

    // Quiet hours "23-7" (wraps midnight) or "13-14"; blank/bad = none.
    public static bool InQuietHours(string? spec, DateTime now)
    {
        var m = Regex.Match((spec ?? "").Trim(), @"^(\d{1,2})\s*-\s*(\d{1,2})$");
        if (!m.Success) return false;
        int from = int.Parse(m.Groups[1].Value), to = int.Parse(m.Groups[2].Value);
        if (from > 23 || to > 23 || from == to) return false;
        int h = now.Hour;
        return from < to ? h >= from && h < to : h >= from || h < to;
    }

    public static bool ShouldCall(bool enabled, bool importantOnly,
        string? quietHours, string kind, bool important,
        DateTime now, bool alreadyInCall)
    {
        if (!enabled || alreadyInCall) return false;
        if (!Kinds.Contains((kind ?? "").ToLowerInvariant())) return false;
        if (importantOnly && !important) return false;
        if (InQuietHours(quietHours, now)) return false;
        return true;
    }

    // Decline: reminder baad me (snooze minutes), message chat me.
    public const int DeclineSnoozeMinutes = 30;
    public static string DeclineMessage(string reason) =>
        "Call decline kiya, Sir. Message yahi hai: " + reason +
        " Reminder " + DeclineSnoozeMinutes + " minute baad phir dunga.";

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        var day = new DateTime(2026, 12, 29, 10, 0, 0);
        var night = new DateTime(2026, 12, 29, 23, 30, 0);
        var early = new DateTime(2026, 12, 29, 5, 0, 0);
        C("incoming-trigger", ShouldCall(true, false, "23-7", "reminder", false, day, false) &&
            ShouldCall(true, true, "23-7", "mail", true, day, false) &&
            ShouldCall(true, false, "", "project", false, day, false) &&
            ShouldCall(true, false, "", "today", false, day, false));
        C("incoming-important-only", !ShouldCall(true, true, "", "reminder", false, day, false));
        C("incoming-quiet-hours", !ShouldCall(true, false, "23-7", "alert", true, night, false) &&
            !ShouldCall(true, false, "23-7", "alert", true, early, false) &&
            ShouldCall(true, false, "23-7", "alert", true, day, false) &&
            !InQuietHours("", night) && !InQuietHours("bad", night));
        C("incoming-no-spam", !ShouldCall(false, false, "", "alert", true, day, false) &&
            !ShouldCall(true, false, "", "alert", true, day, true) &&
            !ShouldCall(true, false, "", "spam", true, day, false));
        C("incoming-decline", DeclineMessage("class hai").Contains("class hai") &&
            DeclineMessage("x").Contains("30 minute"));
        return f;
    }
}
