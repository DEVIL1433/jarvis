using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jarvis.App;

// Milestone 2 — hybrid brain: Gemini main, Ollama backup, local intents first.
// Key rule: Gemini key is pasted by dynamo in Settings only, stored DPAPI
// (CurrentUser) in JarvisNew folder, never logged/printed/returned.

public sealed record ChatTurn(string Role, string Text); // role: user | jarvis
public sealed record BrainReply(string Text, string Brain); // Brain: Gemini | Ollama | Local

public interface IAIProvider
{
    string Name { get; }
    Task<string> GenerateAsync(IReadOnlyList<ChatTurn> history, string question, CancellationToken ct);
}

public sealed class BrainSettings
{
    public string GeminiModel { get; set; } = "gemini-2.5-flash";
    public string OllamaModel { get; set; } = "llama3.2:3b";
    public string OllamaUrl { get; set; } = "http://127.0.0.1:11434";

    readonly string _dir;
    public BrainSettings(string? dir = null) => _dir = dir ?? JarvisCore.DataDir;
    string JsonPath => Path.Combine(_dir, "brain-settings.json");
    string KeyPath => Path.Combine(_dir, "brain-key.dpapi");
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasKey => File.Exists(KeyPath) && new FileInfo(KeyPath).Length > 0;

    public static BrainSettings Load(string? dir = null)
    {
        var s = new BrainSettings(dir);
        try
        {
            if (File.Exists(s.JsonPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(s.JsonPath));
                string? Get(string name) =>
                    doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                        ? v.GetString() : null;
                if (Get("GeminiModel") is string g && !string.IsNullOrWhiteSpace(g)) s.GeminiModel = g.Trim();
                if (Get("OllamaModel") is string o && !string.IsNullOrWhiteSpace(o)) s.OllamaModel = o.Trim();
                if (Get("OllamaUrl") is string u && !string.IsNullOrWhiteSpace(u)) s.OllamaUrl = u.Trim().TrimEnd('/');
            }
        }
        catch { /* corrupt settings -> defaults, key file untouched */ }
        return s;
    }

    public void Save(string? newKey)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JsonPath, JsonSerializer.Serialize(
            new { GeminiModel, OllamaModel, OllamaUrl },
            new JsonSerializerOptions { WriteIndented = true }));
        if (!string.IsNullOrWhiteSpace(newKey))
        {
            byte[] plain = Encoding.UTF8.GetBytes(newKey.Trim());
            byte[] cipher = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(KeyPath, cipher);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public string? LoadKey()
    {
        try
        {
            if (!HasKey) return null;
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(KeyPath), null, DataProtectionScope.CurrentUser);
            string key = Encoding.UTF8.GetString(plain);
            CryptographicOperations.ZeroMemory(plain);
            return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
        }
        catch { return null; }
    }

    public void DeleteKey() { try { File.Delete(KeyPath); } catch { } }
}

public static class JarvisPrompt
{
    public const string System =
        "You are Jarvis, dynamo's personal AI assistant. Call him Sir sometimes, not every line. " +
        "Answer in simple, short, clear English. Short sentences. Simple words. " +
        "Dynamo may write broken English, spelling mistakes, or roman Bengali (like 'tumi ki paro', 'seting open karo', 'volum badao') — FIRST interpret the intended meaning, ignore spelling/grammar errors, reply in simple English. " +
        "NEVER reply that you do not understand because of spelling. Make your best guess of the meaning and answer it; if useful say 'Understood as: ...'. " +
        "Ask one short clarifying question ONLY if truly ambiguous or a destructive action. " +
        "Be helpful and honest. If you do not know, say so. Never claim you did an action you did not do. " +
        "You CAN search online: if he asks to search online, the app does it. " +
        "QUESTIONS are never tool actions. Examples: 'are you able to search anything from online' -> answer in words: yes, say search online topic. " +
        "'explain gravity' -> explain in words. 'what is phishing' -> explain in words. " +
        "ONLY for a clear command (open, list, volume up, lock, remind me, search file X) reply with ONLY one JSON object " +
        "from this list: system_status, disk_space, top_processes, network_status, list_folder{folder}, " +
        "search_files{query filename only}, open_app{app}, open_folder{folder}, open_url{url https only}, " +
        "volume{action,percent}, brightness{action,percent}, add_reminder{title,minutes}, set_timer{minutes}, " +
        "add_note{text}, list_reminders, list_notes, lock_pc, screenshot, clipboard_read, create_file{name,text} " +
        "like {\"tool\":\"open_app\",\"args\":{\"app\":\"notepad\"}} and no other text. " +
        "Never suggest shell, PowerShell, cmd, admin or install actions; those are blocked. " +
        "If he writes roman Bengali or Bangla, reply in same style simple short. For code requests give short explanation + one code block, safe code only.";
}

public sealed class GeminiProvider : IAIProvider
{
    public string Name => "Gemini";
    readonly BrainSettings _s;
    static readonly HttpClient Http = new();
    public GeminiProvider(BrainSettings s) => _s = s;

    public async Task<string> GenerateAsync(IReadOnlyList<ChatTurn> history, string question, CancellationToken ct)
    {
        string key = _s.LoadKey() ?? throw new InvalidOperationException("no Gemini key saved");
        var contents = new List<object>();
        foreach (var t in history.TakeLast(12))
            contents.Add(new { role = t.Role == "user" ? "user" : "model", parts = new[] { new { text = t.Text } } });
        contents.Add(new { role = "user", parts = new[] { new { text = question } } });
        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = JarvisPrompt.System } } },
            contents,
            generationConfig = new { maxOutputTokens = 1024, temperature = 0.7 }
        };
        using var req = new HttpRequestMessage(HttpMethod.Post,
            $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(_s.GeminiModel)}:generateContent");
        req.Headers.Add("x-goog-api-key", key);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req, ct);
        string json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Gemini HTTP {(int)resp.StatusCode}");
        using var doc = JsonDocument.Parse(json);
        var sb = new StringBuilder();
        if (doc.RootElement.TryGetProperty("candidates", out var cands) && cands.GetArrayLength() > 0 &&
            cands[0].TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts))
            foreach (var p in parts.EnumerateArray())
                if (p.TryGetProperty("text", out var t)) sb.Append(t.GetString());
        string text = sb.ToString().Trim();
        if (text.Length == 0) throw new InvalidOperationException("Gemini empty reply");
        return text;
    }
}

public sealed class OllamaProvider : IAIProvider
{
    public string Name => "Ollama";
    readonly BrainSettings _s;
    static readonly HttpClient Http = new();
    public OllamaProvider(BrainSettings s) => _s = s;

    public async Task<string> GenerateAsync(IReadOnlyList<ChatTurn> history, string question, CancellationToken ct)
    {
        var messages = new List<object> { new { role = "system", content = JarvisPrompt.System } };
        foreach (var t in history.TakeLast(12))
            messages.Add(new { role = t.Role == "user" ? "user" : "assistant", content = t.Text });
        messages.Add(new { role = "user", content = question });
        var body = new { model = _s.OllamaModel, messages, stream = false };
        using var resp = await Http.PostAsync(_s.OllamaUrl + "/api/chat",
            new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"), ct);
        string json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Ollama HTTP {(int)resp.StatusCode} (model '{_s.OllamaModel}' present?)");
        using var doc = JsonDocument.Parse(json);
        string text = doc.RootElement.GetProperty("message").GetProperty("content").GetString()?.Trim() ?? "";
        if (text.Length == 0) throw new InvalidOperationException("Ollama empty reply");
        return text;
    }

    public async Task<(bool up, string models)> HealthAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(_s.OllamaUrl + "/api/tags", ct);
            if (!resp.IsSuccessStatusCode) return (false, $"HTTP {(int)resp.StatusCode}");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var names = new List<string>();
            if (doc.RootElement.TryGetProperty("models", out var m))
                foreach (var x in m.EnumerateArray())
                    if (x.TryGetProperty("name", out var n)) names.Add(n.GetString() ?? "");
            return (true, names.Count == 0 ? "(no models)" : string.Join(",", names));
        }
        catch (Exception ex) { return (false, ex.GetType().Name); }
    }
}

public sealed class BrainRouter
{
    readonly BrainSettings _s;
    readonly IAIProvider _gemini, _ollama;
    public BrainRouter(BrainSettings? s = null, IAIProvider? gemini = null, IAIProvider? ollama = null)
    {
        _s = s ?? BrainSettings.Load();
        _gemini = gemini ?? new GeminiProvider(_s);
        _ollama = ollama ?? new OllamaProvider(_s);
    }
    public BrainSettings Settings => _s;

    public static string? LocalIntent(string q)
    {
        string t = Fuzzy.Fix(q).Trim().ToLowerInvariant().TrimEnd('.', '!', '?');
        if (t == "ping") return "pong";
        if (t is "hi" or "hello" or "hey" or "hello jarvis" or "hi jarvis")
            return "Hello, Sir. Jarvis online.";
        if (t is "time" or "what is the time" or "what time is it" or "current time")
            return $"Time is {DateTime.Now:h:mm tt}, Sir.";
        if (t is "date" or "what is the date" or "what date is it" or "today date" or "today's date")
            return $"Today is {DateTime.Now:dddd, d MMMM yyyy}, Sir.";
        if (t.Contains("battery"))
            return $"Battery: {HologramScene.BatteryText()}, Sir.";
        if (t.Contains("rocket")) return "Building rocket hologram, Sir.";
        if (t == "core" || t.Contains("back to core")) return "Returning to core, Sir.";
        if (t is "help" or "what can you do")
            return "Ask me anything, Sir. Try: hello, time, battery, system status, open notepad, " +
                   "remind me to call mom in 30 minutes, show me a car, make it red, wireframe, list objects, core, settings. " +
                   "Memory: remember that I like tea, what do you remember, search memory tea, forget tea. " +
                   "Agents: morning briefing, system checkup, agent: check my pc and list downloads, list skills, list tasks. " +
                   "Type 'tools' for Windows tools. Gemini is main brain, Ollama is local backup.";
        if (t is "settings" or "open settings" or "setting")
            return "Opening settings, Sir. Paste Gemini key there only, never in chat.";
        if (t is "who are you" or "your name")
            return "I am Jarvis, your personal assistant, Sir.";
        if (t is "thank you" or "thanks") return "Anytime, Sir.";
        return null;
    }

    // Relevant long-term memories injected into the provider question only
    // (local hash-vector ranking; facts never leave except to chosen brain).
    public static string WithMemories(string question)
    {
        try
        {
            if (!AgentSettings.Load().MemoryEnabled) return question;
            var hits = new MemoryStore().Search(question, 3);
            if (hits.Count == 0) return question;
            return "[Known facts about Sir: " + string.Join("; ", hits.Select(h => h.Fact)) +
                   "]\n" + question;
        }
        catch { return question; }
    }

    public async Task<BrainReply> AskAsync(string question, IReadOnlyList<ChatTurn> history, CancellationToken ct = default)
    {
        if (LocalIntent(question) is string local) return new BrainReply(local, "Local");
        question = SmartBrain.ContextFor(question);
        var errors = new List<string>();
        if (_s.HasKey)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                return new BrainReply(await _gemini.GenerateAsync(history, question, timeout.Token), "Gemini");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { errors.Add("Gemini failed (" + Short(ex) + ")"); }
        }
        else errors.Add("no Gemini key saved (type settings to add)");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            return new BrainReply(await _ollama.GenerateAsync(history, question, timeout.Token), "Ollama");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { errors.Add("Ollama failed (" + Short(ex) + ")"); }
        return new BrainReply(
            "Sir, no brain could answer. " + string.Join("; ", errors) +
            ". Add Gemini key in settings, or start Ollama with model " + _s.OllamaModel + ".", "Local");
    }

    // Agent planner: ask brain for a JSON plan (validated by AgentPlanner).
    // Returns null when no brain answers or plan is invalid; caller falls
    // back to the local heuristic planner. Never executes anything itself.
    public async Task<AgentPlan?> PlanAsync(string task, CancellationToken ct = default)
    {
        string prompt = AgentPlanner.PlanPrompt + task;
        var errors = new List<string>();
        if (_s.HasKey)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                string reply = await _gemini.GenerateAsync(new List<ChatTurn>(), prompt, timeout.Token);
                var plan = AgentPlanner.ParsePlanJson(reply, task, out string? err);
                if (plan != null) return plan;
                errors.Add("Gemini plan invalid: " + err);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { errors.Add("Gemini " + Short(ex)); }
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            string reply = await _ollama.GenerateAsync(new List<ChatTurn>(), prompt, timeout.Token);
            var plan = AgentPlanner.ParsePlanJson(reply, task, out string? err);
            if (plan != null) return plan;
            errors.Add("Ollama plan invalid: " + err);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { errors.Add("Ollama " + Short(ex)); }
        JarvisCore.Log("agent plan failed: " + string.Join("; ", errors));
        return null;
    }

    static string Short(Exception ex) =>
        ex is TaskCanceledException ? "timeout" : ex.Message.Length > 90 ? ex.Message[..90] : ex.Message;
}
