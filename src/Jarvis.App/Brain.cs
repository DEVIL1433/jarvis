using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.App;

// Hybrid brain: selected cloud provider main (v4.5: Gemini/OpenAI/Claude/
// Groq/OpenRouter/DeepSeek/Mistral/custom), Ollama backup, local first.
// Dead-brain fix: known definition questions answer from built-in offline
// knowledge first (instant, works with no key/Ollama/internet), Ollama is
// auto-started hidden when installed, and when Gemini+Ollama both fail a
// web-search extract answers instead. The user never sees a raw connection
// error or a dead end — worst case is a short fix-it guide.
// Key rule: AI keys are pasted by dynamo in Settings/wizard only, stored
// DPAPI (CurrentUser) per provider, never logged/printed/returned.

public sealed record ChatTurn(string Role, string Text); // role: user | jarvis
public sealed record BrainReply(string Text, string Brain); // Brain: Gemini | Ollama | Offline | Web | Local

public interface IAIProvider
{
    string Name { get; }
    Task<string> GenerateAsync(IReadOnlyList<ChatTurn> history, string question, CancellationToken ct);
    // Default streaming: chunk the completed reply for progressive UI.
    // Gemini/Ollama override with real token streaming.
    async Task<string> GenerateStreamingAsync(IReadOnlyList<ChatTurn> history,
        string question, Action<string> onChunk, CancellationToken ct)
    {
        string text = await GenerateAsync(history, question, ct);
        foreach (string chunk in BrainSpeed.Chunks(text)) onChunk(chunk);
        return text;
    }
}

public sealed class BrainSettings
{
    // Selected cloud provider id (AiProviders.All). Default Gemini keeps
    // old installs working: legacy brain-key.dpapi is the Gemini key.
    public string Provider { get; set; } = "gemini";
    public Dictionary<string, string> Models { get; set; } = new();
    public string CustomBaseUrl { get; set; } = "";
    public string OllamaModel { get; set; } = "llama3.2:3b";
    public string OllamaUrl { get; set; } = "http://127.0.0.1:11434";

    // Legacy alias: Gemini model lives in Models["gemini"].
    [System.Text.Json.Serialization.JsonIgnore]
    public string GeminiModel
    {
        get => ModelFor("gemini");
        set => SetModel("gemini", value);
    }

    readonly string _dir;
    public string Dir => _dir;
    public BrainSettings(string? dir = null) => _dir = dir ?? JarvisCore.DataDir;
    string JsonPath => Path.Combine(_dir, "brain-settings.json");

    // Gemini keeps the legacy file name; others brain-key-<id>.dpapi.
    public string KeyPathFor(string providerId) => Path.Combine(_dir,
        AiProviders.ById(providerId).Id == "gemini"
            ? "brain-key.dpapi"
            : $"brain-key-{AiProviders.ById(providerId).Id}.dpapi");
    string KeyPath => KeyPathFor(Provider);

    public string ModelFor(string providerId)
    {
        var def = AiProviders.ById(providerId);
        return Models.TryGetValue(def.Id, out string? m) &&
               !string.IsNullOrWhiteSpace(m) ? m.Trim() : def.DefaultModel;
    }
    public void SetModel(string providerId, string? model)
    {
        var def = AiProviders.ById(providerId);
        if (string.IsNullOrWhiteSpace(model)) Models.Remove(def.Id);
        else Models[def.Id] = model.Trim();
    }
    public AiProviderDef Selected => AiProviders.ById(Provider);

    public bool HasKeyFor(string providerId)
    {
        string path = KeyPathFor(providerId);
        return File.Exists(path) && new FileInfo(path).Length > 0;
    }
    // Selected provider has a key (cloud main ready).
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasKey => HasKeyFor(Provider);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasAnyCloudKey => AiProviders.All.Any(p => HasKeyFor(p.Id));
    public List<string> SavedProviderIds() =>
        AiProviders.All.Where(p => HasKeyFor(p.Id)).Select(p => p.Id).ToList();

    public static BrainSettings Load(string? dir = null)
    {
        var s = new BrainSettings(dir);
        try
        {
            if (File.Exists(s.JsonPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(s.JsonPath));
                var root = doc.RootElement;
                string? Get(string name) =>
                    root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                        ? v.GetString() : null;
                if (Get("Provider") is string prov && AiProviders.IsKnown(prov))
                    s.Provider = AiProviders.ById(prov).Id;
                if (root.TryGetProperty("Models", out var models) &&
                    models.ValueKind == JsonValueKind.Object)
                    foreach (var m in models.EnumerateObject())
                        if (AiProviders.IsKnown(m.Name) &&
                            m.Value.ValueKind == JsonValueKind.String)
                            s.SetModel(m.Name, m.Value.GetString());
                if (Get("CustomBaseUrl") is string c) s.CustomBaseUrl = c.Trim();
                // Legacy v4.4 fields.
                if (Get("GeminiModel") is string g && !s.Models.ContainsKey("gemini"))
                    s.SetModel("gemini", g);
                if (Get("OllamaModel") is string o && !string.IsNullOrWhiteSpace(o)) s.OllamaModel = o.Trim();
                if (Get("OllamaUrl") is string u && !string.IsNullOrWhiteSpace(u)) s.OllamaUrl = NetGuard.SanitizeOllamaUrl(u); // M3 loopback only
            }
        }
        catch { /* corrupt settings -> defaults, key files untouched */ }
        return s;
    }

    public void Save(string? newKey)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JsonPath, JsonSerializer.Serialize(
            new { Provider, Models, CustomBaseUrl, GeminiModel, OllamaModel, OllamaUrl },
            new JsonSerializerOptions { WriteIndented = true }));
        if (!string.IsNullOrWhiteSpace(newKey)) SaveKeyFor(Provider, newKey);
    }

    public void SaveKeyFor(string providerId, string key)
    {
        Directory.CreateDirectory(_dir);
        byte[] plain = Encoding.UTF8.GetBytes(key.Trim());
        byte[] cipher = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(KeyPathFor(providerId), cipher);
        CryptographicOperations.ZeroMemory(plain);
    }

    public string? LoadKeyFor(string providerId)
    {
        try
        {
            if (!HasKeyFor(providerId)) return null;
            byte[] plain = ProtectedData.Unprotect(
                File.ReadAllBytes(KeyPathFor(providerId)), null,
                DataProtectionScope.CurrentUser);
            string key = Encoding.UTF8.GetString(plain);
            CryptographicOperations.ZeroMemory(plain);
            return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
        }
        catch { return null; }
    }
    public string? LoadKey() => LoadKeyFor(Provider);
    public void DeleteKeyFor(string providerId)
    { try { File.Delete(KeyPathFor(providerId)); } catch { } }
    public void DeleteKey() => DeleteKeyFor(Provider);
}

public static class JarvisPrompt
{
    public const string System =
        "You are Jarvis, dynamo's personal AI assistant. Call him Sir sometimes, not every line. " +
        "LANGUAGE MIRRORING (strict): reply in the SAME language the user used in THIS message. English question = English answer. Default English. Hindi only if user writes Hindi, Bengali only if user writes Bengali. Never switch language on your own, never mix Bengali/Hindi into an English answer. Simple short sentences, simple words. " +
        "User may write broken English, spelling mistakes, roman Hindi or roman Bengali — FIRST interpret the intended meaning, ignore spelling/grammar errors, reply in that same language. " +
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
        "For code requests give short explanation + one code block, safe code only.";
}

/// <summary>v5.8.5 language mirroring (dynamo 29 Dec 01:23: English
/// 'how its look like' got a Roman Bengali reply). Detect the user's
/// language from THIS message; default English; Hindi/Bengali only
/// when the user actually used them.</summary>
public static class LangMirror
{
    public enum Lang { En, Hi, Bn }
    static readonly string[] BnWords = { "tumi","ami","amar","kemon","acho","bolo","koro","korbo","hobe","bujhlam","bujhi","chai","dekhau","dekhao","eta","ota","kothay","keno","bhalo","thik","ache","nao","dao","shono","ekhon","pore","lagbe","parbo","parbe","jano","mane","ki","ke","ta","te","theke","hole","ashbe","gelo","kore","diye","naki","accha","sob","kuchu","kichu" };
    static readonly string[] HiWords = { "kya","hai","hain","karo","karna","mujhe","mera","meri","tum","aap","kaise","kyun","kyu","batao","dikhao","chahiye","nahi","nahin","aur","yeh","ye","woh","wo","kaisa","kaisi","lagta","lagti","hoga","hogi","abhi","phir","bolna","sunna","dekho","samjha","samajh","accha","theek","thik","matlab","kaun","kahan","kab","kitna","bahut","jaldi","kuch","bhi","toh","bhi" };
    public static Lang Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Lang.En;
        foreach (char c in text)
        {
            if (c >= '\u0980' && c <= '\u09FF') return Lang.Bn;
            if (c >= '\u0900' && c <= '\u097F') return Lang.Hi;
        }
        var words = text.ToLowerInvariant()
            .Split(new[] { ' ', ',', '.', '?', '!', ';', ':', '\'', '"' },
                   StringSplitOptions.RemoveEmptyEntries);
        int bn = words.Count(w => BnWords.Contains(w));
        int hi = words.Count(w => HiWords.Contains(w));
        // 'karo/bolo/thik/accha' overlap: need 2+ markers to leave English
        if (bn >= 2 && bn > hi) return Lang.Bn;
        if (hi >= 2 && hi > bn) return Lang.Hi;
        if (bn >= 3) return Lang.Bn;
        if (hi >= 3) return Lang.Hi;
        return Lang.En;
    }
    public static string Pick(string? userText, string en, string hi, string bn) =>
        Detect(userText) switch { Lang.Hi => hi, Lang.Bn => bn, _ => en };
}

public sealed class GeminiProvider : IAIProvider
{
    public string Name => "Gemini";
    readonly BrainSettings _s;
    readonly HttpClient Http;
    public GeminiProvider(BrainSettings s, HttpMessageHandler? handler = null)
    { _s = s; Http = handler == null ? SharedHttp.Instance : new HttpClient(handler); }

    public static string ParseResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var sb = new StringBuilder();
        if (doc.RootElement.TryGetProperty("candidates", out var cands) &&
            cands.GetArrayLength() > 0 &&
            cands[0].TryGetProperty("content", out var content) &&
            content.TryGetProperty("parts", out var parts))
            foreach (var p in parts.EnumerateArray())
                if (p.TryGetProperty("text", out var t)) sb.Append(t.GetString());
        return sb.ToString().Trim();
    }
    public static string ParseStreamLine(string line)
    {
        string t = line.Trim();
        if (!t.StartsWith("data:")) return "";
        string data = t[5..].Trim();
        if (data.Length == 0 || data == "[DONE]") return "";
        try { return ParseResponse(data); } catch { return ""; }
    }

    public async Task<string> GenerateAsync(IReadOnlyList<ChatTurn> history, string question, CancellationToken ct)
    {
        string key = _s.LoadKeyFor("gemini") ?? throw new InvalidOperationException("no Gemini key saved");
        // v5.4 cloud redaction before anything leaves the PC.
        var contents = new List<object>();
        foreach (var t in history.TakeLast(12))
            contents.Add(new { role = t.Role == "user" ? "user" : "model",
                parts = new[] { new { text = SecretRedactor.RedactForCloud(t.Text) } } });
        contents.Add(new { role = "user",
            parts = new[] { new { text = SecretRedactor.RedactForCloud(question) } } });
        var v42 = V42Settings.Load(_s.Dir);
        bool hard = Reasoning.NormalizeMode(v42.ReasoningMode) == "Hard";
        var genCfg = new Dictionary<string, object>
        {
            ["maxOutputTokens"] = hard ? 2048 : 1024,
            ["temperature"] = hard ? 0.35 : 0.7
        };
        // Gemini 2.5 thinking config (key saved only; thoughts not shown).
        if (_s.GeminiModel.Contains("2.5"))
            genCfg["thinkingConfig"] = new
            {
                thinkingBudget = Reasoning.NormalizeMode(v42.ReasoningMode) switch
                    { "Hard" => 4096, "Fast" => 0, _ => 1024 },
                includeThoughts = false
            };
        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = JarvisPrompt.System } } },
            contents,
            generationConfig = genCfg
        };
        using var req = new HttpRequestMessage(HttpMethod.Post,
            $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(_s.GeminiModel)}:generateContent");
        req.Headers.Add("x-goog-api-key", key);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req, ct);
        string json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Gemini HTTP {(int)resp.StatusCode}");
        string text = ParseResponse(json);
        if (text.Length == 0) throw new InvalidOperationException("Gemini empty reply");
        return text;
    }

    // Real Gemini SSE streaming (:streamGenerateContent?alt=sse).
    public async Task<string> GenerateStreamingAsync(IReadOnlyList<ChatTurn> history,
        string question, Action<string> onChunk, CancellationToken ct)
    {
        string key = _s.LoadKeyFor("gemini") ?? throw new InvalidOperationException("no Gemini key saved");
        // v5.4 cloud redaction before anything leaves the PC.
        var contents = new List<object>();
        foreach (var t in history.TakeLast(12))
            contents.Add(new { role = t.Role == "user" ? "user" : "model",
                parts = new[] { new { text = SecretRedactor.RedactForCloud(t.Text) } } });
        contents.Add(new { role = "user",
            parts = new[] { new { text = SecretRedactor.RedactForCloud(question) } } });
        var v42 = V42Settings.Load(_s.Dir);
        bool hard = Reasoning.NormalizeMode(v42.ReasoningMode) == "Hard";
        var genCfg = new Dictionary<string, object>
        {
            ["maxOutputTokens"] = hard ? 2048 : 1024,
            ["temperature"] = hard ? 0.35 : 0.7
        };
        // Gemini 2.5 thinking config (key saved only; thoughts not shown).
        if (_s.GeminiModel.Contains("2.5"))
            genCfg["thinkingConfig"] = new
            {
                thinkingBudget = Reasoning.NormalizeMode(v42.ReasoningMode) switch
                    { "Hard" => 4096, "Fast" => 0, _ => 1024 },
                includeThoughts = false
            };
        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = JarvisPrompt.System } } },
            contents,
            generationConfig = genCfg
        };
        using var req = new HttpRequestMessage(HttpMethod.Post,
            $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(_s.GeminiModel)}:streamGenerateContent?alt=sse");
        req.Headers.Add("x-goog-api-key", key);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Gemini HTTP {(int)resp.StatusCode}");
        var sb = new StringBuilder();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
        {
            string piece = ParseStreamLine(line);
            if (piece.Length > 0 && sb.Length < 200000) { sb.Append(piece); onChunk(sb.ToString()); }
        }
        string text = sb.ToString().Trim();
        if (text.Length == 0) throw new InvalidOperationException("Gemini empty reply");
        return text;
    }
}

public sealed class OllamaProvider : IAIProvider
{
    public string Name => "Ollama";
    readonly BrainSettings _s;
    static readonly HttpClient Http = NetGuard.CredentialClient(180);
    public OllamaProvider(BrainSettings s) => _s = s;
    string Url => NetGuard.IsLoopbackUrl(_s.OllamaUrl) ? _s.OllamaUrl.TrimEnd('/')
        : throw new InvalidOperationException("Ollama URL must be loopback (127.0.0.1/localhost) — remote Ollama blocked");

    public async Task<string> GenerateAsync(IReadOnlyList<ChatTurn> history, string question, CancellationToken ct)
    {
        var messages = new List<object> { new { role = "system", content = JarvisPrompt.System } };
        foreach (var t in history.TakeLast(12))
            messages.Add(new { role = t.Role == "user" ? "user" : "assistant", content = t.Text });
        messages.Add(new { role = "user", content = question });
        bool hardO = Reasoning.NormalizeMode(V42Settings.Load(_s.Dir).ReasoningMode) == "Hard";
        var body = new { model = _s.OllamaModel, messages, stream = false,
            options = new { temperature = hardO ? 0.35 : 0.7, num_predict = hardO ? 900 : 512 } };
        using var resp = await Http.PostAsync(Url + "/api/chat",
            new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"), ct);
        string json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Ollama HTTP {(int)resp.StatusCode} (model '{_s.OllamaModel}' present?)");
        using var doc = JsonDocument.Parse(json);
        string text = doc.RootElement.TryGetProperty("message", out var msgEl) &&
            msgEl.TryGetProperty("content", out var contentEl) &&
            contentEl.ValueKind == System.Text.Json.JsonValueKind.String
            ? contentEl.GetString()?.Trim() ?? "" : "";
        if (text.Length == 0) throw new InvalidOperationException("Ollama empty reply");
        return text;
    }


    // Real Ollama NDJSON streaming (stream=true).
    public async Task<string> GenerateStreamingAsync(IReadOnlyList<ChatTurn> history,
        string question, Action<string> onChunk, CancellationToken ct)
    {
        var messages = new List<object> { new { role = "system", content = JarvisPrompt.System } };
        foreach (var t in history.TakeLast(12))
            messages.Add(new { role = t.Role == "user" ? "user" : "assistant", content = t.Text });
        messages.Add(new { role = "user", content = question });
        bool hardO = Reasoning.NormalizeMode(V42Settings.Load(_s.Dir).ReasoningMode) == "Hard";
        var body = new { model = _s.OllamaModel, messages, stream = true,
            options = new { temperature = hardO ? 0.35 : 0.7, num_predict = hardO ? 900 : 512 } };
        using var req = new HttpRequestMessage(HttpMethod.Post, Url + "/api/chat")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Ollama HTTP {(int)resp.StatusCode} (model '{_s.OllamaModel}' present?)");
        var sb = new StringBuilder();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
        {
            if (line.Trim().Length == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var c) &&
                    c.GetString() is string piece && piece.Length > 0)
                {
                    if (sb.Length < 200000) { sb.Append(piece); onChunk(sb.ToString()); }
                }
            }
            catch { /* partial NDJSON line */ }
        }
        string text = sb.ToString().Trim();
        if (text.Length == 0) throw new InvalidOperationException("Ollama empty reply");
        return text;
    }

    public async Task<(bool up, string models)> HealthAsync(CancellationToken ct)
    {
        try
        {
            // Short probe: a dead Ollama must fail fast, never hang the ask.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var resp = await Http.GetAsync(Url + "/api/tags", timeout.Token);
            if (!resp.IsSuccessStatusCode) return (false, $"HTTP {(int)resp.StatusCode}");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(timeout.Token));
            var names = new List<string>();
            if (doc.RootElement.TryGetProperty("models", out var m))
                foreach (var x in m.EnumerateArray())
                    if (x.TryGetProperty("name", out var n)) names.Add(n.GetString() ?? "");
            return (true, names.Count == 0 ? "(no models)" : string.Join(",", names));
        }
        catch (Exception ex) { return (false, ex.GetType().Name); }
    }
}

// Result of trying to make Ollama usable. TryProvider=false means the
// caller should skip the chat call (not installed / did not start / model
// missing) and go straight to the next fallback instead of waiting on a
// connection error. Status is always user-safe plain words.
public sealed record OllamaEnsureResult(
    bool Up, bool ModelPresent, bool TryProvider, string Status, string? ExePath);

// Auto-start Ollama when it is installed but not running. Finds ollama.exe
// in the normal Windows install places + PATH, starts `ollama serve`
// hidden (tray app `ollama app.exe` as second try), then health-checks
// /api/tags with backoff. Never downloads/installs anything, never pulls
// a model, never starts anything for a non-local Ollama URL.
public static class OllamaLauncher
{
    static readonly SemaphoreSlim Gate = new(1, 1);
    static DateTime _lastFailUtc = DateTime.MinValue;
    static string _lastFailStatus = "";
    public static string LastStatus { get; private set; } = "Ollama not checked yet";
    public static void ResetCooldownForTests()
    { _lastFailUtc = DateTime.MinValue; _lastFailStatus = ""; }

    // Pure/testable: candidate ollama.exe paths in priority order.
    public static List<string> CandidatePaths(string? localAppData,
        string? programFiles, string? programFilesX86, string? userProfile,
        string? pathEnv)
    {
        var list = new List<string>();
        void Add(string? dir, params string[] parts)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            string p = dir;
            foreach (string part in parts) p = Path.Combine(p, part);
            if (!list.Contains(p, StringComparer.OrdinalIgnoreCase)) list.Add(p);
        }
        Add(localAppData, "Programs", "Ollama", "ollama.exe"); // default per-user install
        Add(localAppData, "Ollama", "ollama.exe");
        Add(programFiles, "Ollama", "ollama.exe");
        Add(programFilesX86, "Ollama", "ollama.exe");
        Add(userProfile, ".ollama", "ollama.exe");
        if (!string.IsNullOrWhiteSpace(pathEnv))
            foreach (string dir in pathEnv.Split(';',
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                Add(dir, "ollama.exe");
        return list;
    }

    public static string? FindExe(Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var candidates = CandidatePaths(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable("PATH"));
        return candidates.FirstOrDefault(c =>
        { try { return exists(c); } catch { return false; } });
    }

    public static bool IsLocalUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Host is "localhost" or "127.0.0.1" or "::1" or "[::1]";

    static bool ModelInList(string model, string modelsCsv)
    {
        if (string.IsNullOrWhiteSpace(modelsCsv) || modelsCsv == "(no models)")
            return false;
        string wanted = model.Trim();
        string family = wanted.Split(':')[0];
        return modelsCsv.Split(',').Select(m => m.Trim()).Any(m =>
            m.Equals(wanted, StringComparison.OrdinalIgnoreCase) ||
            (!wanted.Contains(':') &&
             m.StartsWith(family + ":", StringComparison.OrdinalIgnoreCase)));
    }

    static OllamaEnsureResult UpResult(BrainSettings s, string models, string? exe)
    {
        bool present = ModelInList(s.OllamaModel, models);
        string status = present
            ? $"Ollama running, model {s.OllamaModel} ready"
            : $"Ollama running, but model {s.OllamaModel} is not downloaded";
        LastStatus = status;
        return new OllamaEnsureResult(true, present, present, status, exe);
    }

    static bool StartHidden(ProcessStartInfo psi)
    {
        try
        {
            using var proc = Process.Start(psi);
            return proc != null; // disposing the handle never kills Ollama
        }
        catch { return false; }
    }

    static ProcessStartInfo ServeInfo(BrainSettings s, string exe)
    {
        var psi = new ProcessStartInfo(exe, "serve")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
        };
        // Bind exactly where Jarvis will look (custom port in Settings).
        if (Uri.TryCreate(s.OllamaUrl, UriKind.Absolute, out var uri))
            psi.Environment["OLLAMA_HOST"] = $"127.0.0.1:{uri.Port}";
        return psi;
    }

    // Fire-and-forget warm-up on Jarvis start; result only logged.
    public static void WarmUp(BrainSettings s)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var r = await EnsureRunningAsync(s);
                JarvisCore.Log("ollama warmup: " + r.Status);
            }
            catch (Exception ex) { JarvisCore.Log("ollama warmup: " + ex.GetType().Name); }
        });
    }

    public static Task<OllamaEnsureResult> EnsureRunningAsync(
        BrainSettings s, CancellationToken ct = default) =>
        EnsureCoreAsync(s,
            c => new OllamaProvider(s).HealthAsync(c),
            () => FindExe(), StartHidden,
            new[]
            {
                TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(600),
                TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1500),
                TimeSpan.FromMilliseconds(2500), TimeSpan.FromSeconds(4),
            }, ct, useCooldown: true);

    // Test seam: health/find/start/delays injected, no real process/network.
    public static Task<OllamaEnsureResult> EnsureRunningAsync(
        BrainSettings s,
        Func<CancellationToken, Task<(bool up, string models)>> health,
        Func<string?> findExe,
        Func<ProcessStartInfo, bool> starter,
        IReadOnlyList<TimeSpan> delays,
        CancellationToken ct = default) =>
        EnsureCoreAsync(s, health, findExe, starter, delays, ct, useCooldown: false);

    static async Task<OllamaEnsureResult> EnsureCoreAsync(
        BrainSettings s,
        Func<CancellationToken, Task<(bool up, string models)>> health,
        Func<string?> findExe,
        Func<ProcessStartInfo, bool> starter,
        IReadOnlyList<TimeSpan> delays,
        CancellationToken ct, bool useCooldown)
    {
        var (up, models) = await health(ct);
        if (up) return UpResult(s, models, findExe());
        if (!IsLocalUrl(s.OllamaUrl))
        {
            // Remote Ollama is someone else's machine: let the provider
            // call decide, never start a local copy behind its back.
            LastStatus = "Ollama URL is not local, auto-start skipped";
            return new OllamaEnsureResult(false, false, true, LastStatus, null);
        }
        string? exe = findExe();
        if (exe == null)
        {
            LastStatus = "Ollama not found on this PC";
            return new OllamaEnsureResult(false, false, false, LastStatus, null);
        }
        await Gate.WaitAsync(ct);
        try
        {
            // Another ask/warm-up may have started it while we waited.
            (up, models) = await health(ct);
            if (up) return UpResult(s, models, exe);
            if (useCooldown && DateTime.UtcNow - _lastFailUtc < TimeSpan.FromSeconds(20))
            {
                LastStatus = _lastFailStatus;
                return new OllamaEnsureResult(false, false, false, LastStatus, exe);
            }
            bool started = starter(ServeInfo(s, exe));
            if (!started)
            {
                // Tray app build: `ollama app.exe` beside ollama.exe
                // starts the same local server.
                string appExe = Path.Combine(
                    Path.GetDirectoryName(exe) ?? "", "ollama app.exe");
                var psi = new ProcessStartInfo(appExe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                };
                started = starter(psi);
            }
            if (started)
            {
                foreach (var delay in delays) // backoff health retry
                {
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
                    (up, models) = await health(ct);
                    if (up) return UpResult(s, models, exe);
                }
            }
            LastStatus = started
                ? "Ollama found, but it did not start in time"
                : "Ollama found, but Jarvis could not start it";
            _lastFailUtc = DateTime.UtcNow;
            _lastFailStatus = LastStatus;
            return new OllamaEnsureResult(false, false, false, LastStatus, exe);
        }
        finally { Gate.Release(); }
    }
}

// Built-in offline knowledge: common cyber + general definition questions
// answered instantly with no Gemini key, no Ollama and no internet.
// Cyber topics reuse CyberTutor (single source, defence-first, no attack
// steps/payloads). Only question/explain phrasing or a bare topic matches,
// so commands like 'hash file x', 'show me earth' or 'open python' are
// never hijacked. 'How to attack...' gets the defence, never instructions.
public static class OfflineKnowledge
{
    static readonly Dictionary<string, string> Answers = new()
    {
        ["virus"] = "A virus is malware that copies itself into other files or programs and spreads when they run. Defence: Defender on, updates on, download only from official sites, and keep an offline backup.",
        ["trojan"] = "A trojan is malware hiding inside something that looks useful, like a fake free app or game cheat. It can steal passwords or open a back door. Defence: official downloads only, check the publisher, keep Defender on.",
        ["ddos"] = "DDoS means many machines flood one site or server with traffic so real users cannot reach it. Defence for owners: rate limiting, a CDN/anti-DDoS service, and enough bandwidth headroom.",
        ["social engineering"] = "Social engineering tricks people, not computers: fake calls, messages or emails that push you to share a password, OTP or money. Defence: slow down, verify through a known number/site yourself, never share OTPs.",
        ["brute force"] = "Brute force is guessing a password again and again until one works. Defence: long unique passwords, 2FA, and login rate limiting / lockout on your own systems.",
        ["vulnerability"] = "A vulnerability is a weakness in software or settings that an attacker could misuse, like an unpatched bug or a weak password. Defence: update fast, remove what you do not use, least privilege.",
        ["antivirus"] = "Antivirus (like Windows Defender) watches files and behaviour for known and suspicious malware and blocks it. Keep it on and updated, Sir. It helps a lot, but it cannot stop every phishing trick, so careful clicks still matter.",
        ["backup"] = "A backup is a spare copy of your files. The safe rule is 3-2-1: 3 copies, 2 different places, 1 offline. Offline copy is what saves you from ransomware. Test restore sometimes, Sir.",
        ["https"] = "HTTPS is HTTP with TLS encryption. Your browser and the site scramble data, so people on the network cannot read or change it. The padlock means encrypted, not that the site is honest. Still check the domain name.",
        ["http"] = "HTTP is how browsers ask websites for pages. Plain HTTP is not encrypted, so others on the network can read it. Prefer HTTPS sites, especially for login and payment.",
        ["dns"] = "DNS is the internet phone book. It changes a name like example.com into an IP address your computer can connect to. Fake DNS answers can send you to a fake site, so use trusted DNS and HTTPS.",
        ["ip address"] = "An IP address is the number address of a device on a network, like 192.168.1.5 at home. Your router gives private IPs inside home, and your internet provider gives one public IP outside.",
        ["wifi"] = "WiFi connects devices to your router by radio. Use WPA2 or WPA3 with a long password, change the router admin password, and update router firmware. Open WiFi with no password is risky for everyone on it.",
        ["internet"] = "The internet is a huge network of networks. Your device asks your router, the router asks your provider, and data travels in small packets to servers around the world and back, usually in milliseconds.",
        ["cookie"] = "A web cookie is a small file a site saves in your browser to remember you, like staying logged in. Some cookies track you across sites. You can clear cookies in browser settings; HttpOnly cookies are safer for sessions.",
        ["browser"] = "A browser (Chrome, Edge, Firefox) shows websites. It runs HTML, CSS and JavaScript from sites, so keep it updated, use few trusted extensions, and check the domain before typing a password.",
        ["server"] = "A server is a computer or program that gives a service to others, like a website, files or email. Your PC can be a server too. Fewer open ports and strong updates keep a server safer.",
        ["database"] = "A database stores data in an organised way so apps can search and update it fast, like user accounts or orders. Protect it with strong passwords, least privilege, backups and parameterised queries.",
        ["api"] = "An API is a fixed way for two programs to talk. Example: a weather app asks a weather API and gets temperature data back. API keys are like passwords, Sir. Never share or post them.",
        ["cloud"] = "Cloud means computers and storage in a data centre that you use over the internet, instead of only your own PC. It is convenient, but your account password and 2FA protect everything there.",
        ["operating system"] = "An operating system (Windows, Linux, Android) runs the computer: it starts apps, manages files, memory and devices, and shows the screen you use. Keep it updated, Sir. Updates fix security holes.",
        ["linux"] = "Linux is a free, open-source operating system family used on servers, phones (Android is based on it) and desktops. It is popular for security labs because tools and permissions are transparent.",
        ["cpu"] = "The CPU is the brain chip of a computer. It does calculations and runs program instructions, billions of steps per second. More cores help it do more jobs at the same time.",
        ["ram"] = "RAM is fast short-term memory. Apps you open live in RAM, so more RAM means smoother multitasking. RAM clears when power goes off; files stay on the SSD/HDD.",
        ["ai"] = "AI (artificial intelligence) is software that learns patterns from data and uses them to answer, recognise images, write text or predict. It is powerful but can be wrong, so check important answers, Sir.",
        ["machine learning"] = "Machine learning is a part of AI. Instead of only fixed rules, the program learns from many examples, like thousands of photos, then guesses for new ones. Good data in, good guesses out; bad data, bad guesses.",
        ["python"] = "Python is a popular, easy-to-read programming language used for automation, websites, data and security tools. Example: print(\"Hello, Sir\") shows text on screen. It is a great first language to learn.",
        ["javascript"] = "JavaScript is the programming language of web pages. It runs in your browser to make buttons, menus and live updates work. Because it runs in the browser, XSS bugs misuse it, so sites must encode output safely.",
        ["html"] = "HTML is the structure language of web pages. Tags for paragraph, heading and link tell the browser what each part is. CSS makes it look good, JavaScript makes it move.",
        ["computer"] = "A computer is a machine that takes input, processes it with a CPU and memory, stores data, and gives output on screen or speaker. Your laptop and phone are both computers, Sir.",
        ["email"] = "Email is electronic mail sent over the internet between addresses like name@example.com. Phishing often comes by email, so check the sender domain carefully and never login from an email link.",
        ["website"] = "A website is a set of pages on a server that your browser loads using an address like example.com. The browser reads HTML, CSS and JavaScript to show the page.",
        ["programming"] = "Programming means writing step-by-step instructions a computer follows. You write code, test it, fix errors, and repeat. Start small, Sir: one tiny program that works beats a big broken one.",
        ["gravity"] = "Gravity is the pull between things with mass. Earth pulls you down, so you stay on the ground, and the Sun's gravity keeps Earth in orbit. Bigger mass means stronger pull; more distance means weaker pull.",
        ["black hole"] = "A black hole is a place where huge mass is squeezed into a tiny space, so gravity is extreme. Inside its edge (the event horizon) even light cannot escape. It is not a cosmic vacuum cleaner; far away, its gravity acts like any other mass.",
        ["earth"] = "Earth is our planet, third from the Sun. About 71% of its surface is water, it has one Moon, it spins once in about 24 hours, and it goes around the Sun in about 365 days. It is the only planet known to have life.",
        ["moon"] = "The Moon is Earth's natural satellite. It circles Earth in about 27 days, its gravity helps cause ocean tides, and we always see nearly the same side of it. Moonlight is reflected sunlight.",
        ["sun"] = "The Sun is a star, a huge ball of hot gas. Its light and heat power almost all life on Earth, and its gravity holds the solar system together. Never look straight at it, Sir; it can damage eyes.",
        ["solar system"] = "The solar system is the Sun plus everything its gravity holds: 8 planets (Mercury to Neptune), moons, asteroids and comets. Earth is the third planet from the Sun.",
        ["photosynthesis"] = "Photosynthesis is how green plants make food. Using sunlight, water and carbon dioxide, they make sugar for energy and release oxygen. That oxygen is most of what we breathe.",
        ["evolution"] = "Evolution is how living things change slowly over many generations. Small inherited differences that help survival get passed on more often, so species adapt over very long time.",
        ["dna"] = "DNA is the instruction molecule inside cells. Its code (A, C, G, T letters) tells the body how to build and run itself, and children inherit DNA from their parents.",
        ["cell"] = "A cell is the smallest living unit. Your body has trillions of them. Each cell takes in energy, does a job, and carries DNA instructions in its nucleus (most cells).",
        ["heart"] = "The heart is a muscle pump in your chest. It pushes blood around the body, carrying oxygen and food to every part and taking waste away. Exercise, sleep and less smoking keep it strong.",
        ["human brain"] = "The human brain is the control centre of the body: thinking, memory, feelings and movement. It has about 86 billion neurons sending electrical and chemical signals. Sleep helps it store memories, Sir.",
        ["electricity"] = "Electricity is moving electric charge, usually electrons flowing in a wire. Voltage pushes, current flows, resistance slows it. It powers lights and computers, but mains electricity can kill, so treat it with respect.",
        ["atom"] = "An atom is the smallest unit of an element, like hydrogen or iron. It has a nucleus (protons and neutrons) with electrons around it. Everything around you is made of atoms.",
        ["climate change"] = "Climate change is the long-term warming of Earth, mainly from greenhouse gases like carbon dioxide from burning coal, oil and gas. It brings hotter days, stronger rain and rising seas. Using less fossil fuel slows it.",
        ["sex"] = "Sex, in biology, is how many living things reproduce and pass genes to children. In humans it is a private activity between consenting adults. It can lead to pregnancy, and infections can spread without protection, so contraception and condoms matter. Consent means both adults freely say yes, and either person can stop at any time.",
        ["quantum computing"] = "A quantum computer uses qubits, which can hold a mix of 0 and 1, to solve some special problems much faster than normal computers. They are rare and delicate today, and normal computers are still better for everyday work.",
        ["blockchain"] = "A blockchain is a shared record book copied on many computers. New entries are added in blocks linked by hashes, so quietly changing old entries is very hard. Bitcoin uses one, but blockchain itself is just the record system.",
        ["bitcoin"] = "Bitcoin is a digital currency with no central bank. Transactions are recorded on a public blockchain, and owning bitcoin means holding a private key. Lose the key or get phished, and the coins are gone, so wallet security matters most.",
    };

    // alias (normalised) -> canonical answer key / CyberTutor topic
    static readonly Dictionary<string, string> Aliases = new()
    {
        ["xss"] = "xss", ["cross site scripting"] = "xss",
        ["sqli"] = "sqli", ["sql injection"] = "sqli",
        ["csrf"] = "csrf", ["cross site request forgery"] = "csrf",
        ["phishing"] = "phishing", ["malware"] = "malware",
        ["ransomware"] = "ransomware", ["2fa"] = "2fa",
        ["two factor authentication"] = "2fa", ["two factor"] = "2fa",
        ["totp"] = "2fa", ["vpn"] = "vpn",
        ["virtual private network"] = "vpn", ["firewall"] = "firewall",
        ["hash"] = "hash", ["hashing"] = "hash", ["hash function"] = "hash",
        ["encryption"] = "encryption", ["encrypt"] = "encryption",
        ["password"] = "password", ["strong password"] = "password",
        ["port scan"] = "port scan", ["port scanning"] = "port scan",
        ["virus"] = "virus", ["trojan"] = "trojan", ["ddos"] = "ddos",
        ["denial of service"] = "ddos",
        ["distributed denial of service"] = "ddos",
        ["social engineering"] = "social engineering",
        ["brute force"] = "brute force", ["vulnerability"] = "vulnerability",
        ["antivirus"] = "antivirus", ["backup"] = "backup",
        ["https"] = "https", ["http"] = "http", ["dns"] = "dns",
        ["domain name system"] = "dns", ["ip address"] = "ip address",
        ["ip"] = "ip address", ["wifi"] = "wifi", ["wi fi"] = "wifi",
        ["internet"] = "internet", ["cookie"] = "cookie",
        ["cookies"] = "cookie", ["browser"] = "browser",
        ["server"] = "server", ["database"] = "database",
        ["api"] = "api", ["cloud"] = "cloud",
        ["operating system"] = "operating system", ["os"] = "operating system",
        ["linux"] = "linux", ["cpu"] = "cpu", ["ram"] = "ram",
        ["ai"] = "ai", ["artificial intelligence"] = "ai",
        ["machine learning"] = "machine learning", ["python"] = "python",
        ["javascript"] = "javascript", ["js"] = "javascript",
        ["html"] = "html", ["computer"] = "computer", ["email"] = "email",
        ["website"] = "website", ["programming"] = "programming",
        ["coding"] = "programming", ["gravity"] = "gravity",
        ["black hole"] = "black hole", ["blackhole"] = "black hole",
        ["earth"] = "earth", ["planet earth"] = "earth",
        ["moon"] = "moon", ["sun"] = "sun",
        ["solar system"] = "solar system",
        ["photosynthesis"] = "photosynthesis", ["evolution"] = "evolution",
        ["dna"] = "dna", ["cell"] = "cell", ["heart"] = "heart",
        ["human brain"] = "human brain", ["electricity"] = "electricity",
        ["atom"] = "atom", ["climate change"] = "climate change",
        ["sex"] = "sex", ["quantum computing"] = "quantum computing",
        ["quantum computer"] = "quantum computing",
        ["blockchain"] = "blockchain", ["bitcoin"] = "bitcoin",
    };

    static readonly HashSet<string> CyberKeys = new()
    {
        "xss", "sqli", "csrf", "phishing", "malware", "ransomware", "2fa",
        "vpn", "firewall", "hash", "encryption", "password", "port scan",
        "virus", "trojan", "ddos", "social engineering", "brute force",
        "vulnerability",
    };

    public static string? AnswerForKey(string key) =>
        CyberTutor.Explain(key) ??
        (Answers.TryGetValue(key, out var text) ? text : null);

    static string Norm(string q)
    {
        string t = Fuzzy.Fix(q.Trim()).ToLowerInvariant();
        t = Regex.Replace(t, @"[^a-z0-9+# ]", " ");
        return Regex.Replace(t, @"\s+", " ").Trim();
    }

    static string StripQuestion(string t)
    {
        string s = t;
        for (int i = 0; i < 4; i++)
        {
            string before = s;
            s = Regex.Replace(s, @"^(jarvis|please|sir)\s+", "");
            s = Regex.Replace(s,
                @"^how (to|do i|can i) (protect|prevent|defend|secure|stop|fix|learn|use)( from| against)?\s+",
                "");
            s = Regex.Replace(s,
                @"^(what is|what are|what was|what does|explain|tell me about|tell me|define|definition of|meaning of|describe|how does|how do|how is|why is|why does|give me info about|info about|about)\s+",
                "");
            s = Regex.Replace(s, @"^(a|an|the)\s+", "");
            s = Regex.Replace(s,
                @"\s+(attack|attacks|meaning|in simple words|simply|please|sir|work|works|used for)$",
                "");
            if (s == before) break;
        }
        return s.Trim();
    }

    static string? FindKey(string stripped, bool containsOk)
    {
        if (Aliases.TryGetValue(stripped, out var exact)) return exact;
        if (!containsOk) return null;
        int words = stripped.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        foreach (var alias in Aliases.Keys
                     .Where(a => a.Length >= 3)
                     .OrderByDescending(a => a.Length))
        {
            int aliasWords = alias.Split(' ').Length;
            if (words > aliasWords + 3) continue; // long sentence: not a definition ask
            if (Regex.IsMatch(stripped, @"\b" + Regex.Escape(alias) + @"\b"))
                return Aliases[alias];
        }
        return null;
    }

    public static string? TryAnswer(string question)
    {
        if (string.IsNullOrWhiteSpace(question)) return null;
        string t = Norm(question);
        if (t.Length == 0) return null;
        // Commands and live-info asks are never offline definitions.
        if (Regex.IsMatch(t,
                @"^(open|show|list|search|find|hash file|check file|generate|scan|run|create|delete|volume|brightness|lock|remind|set|add|download|install|buy|play|close|import|export|remember|forget|google|price|weather|news)\b") ||
            Regex.IsMatch(t, @"\b(price|weather|latest|news today|score)\b"))
            return null;
        bool questionLike =
            Regex.IsMatch(t,
                @"^(what|explain|tell me|define|definition of|meaning of|describe|how|why|who)\b") ||
            question.Trim().EndsWith("?");
        string stripped = StripQuestion(t);
        // 'how to attack/hack...' -> defence only, never instructions.
        // 'how to protect/stop/learn...' falls through to the topic answer.
        if (Regex.IsMatch(t, @"^how (to|do i|can i)\b") &&
            !Regex.IsMatch(t, @"\b(protect|prevent|stop|defend|secure|fix|learn|use|make|create)\b"))
        {
            string? key = FindKey(stripped, containsOk: true);
            if (key != null && CyberKeys.Contains(key))
                return "I cannot help with attacking, Sir. I can explain the defence: " +
                       AnswerForKey(key);
            if (Regex.IsMatch(t, @"\b(hack|attack|exploit|bypass|steal|crack)\b"))
                return "I cannot help with attacking or stealing, Sir. " +
                       "I can explain how to defend: ask 'explain phishing', 'what is XSS' or 'security status'.";
            return null; // other how-to: brain/web answers, not a definition
        }
        if (!questionLike)
        {
            // Bare topic only ('xss', 'gravity', 'xss attack').
            string? bare = FindKey(stripped, containsOk: false);
            return bare == null ? null : AnswerForKey(bare);
        }
        string? found = FindKey(stripped, containsOk: true);
        return found == null ? null : AnswerForKey(found);
    }
}

public sealed class BrainRouter
{
    readonly BrainSettings _s;
    readonly IAIProvider _cloud, _ollama;
    readonly Func<BrainSettings, CancellationToken, Task<OllamaEnsureResult>> _ensureOllama;
    readonly Func<string, CancellationToken, Task<List<WebResult>>> _webSearch;
    // ensureOllama/webSearch are test seams (selftest injects stubs so no
    // real process or network is touched); production uses the real ones.
    public BrainRouter(BrainSettings? s = null, IAIProvider? gemini = null,
        IAIProvider? ollama = null,
        Func<BrainSettings, CancellationToken, Task<OllamaEnsureResult>>? ensureOllama = null,
        Func<string, CancellationToken, Task<List<WebResult>>>? webSearch = null)
    {
        _s = s ?? BrainSettings.Load();
        _cloud = gemini ?? AiProviderFactory.Create(_s);
        _ollama = ollama ?? new OllamaProvider(_s);
        _ensureOllama = ensureOllama ??
            ((settings, ct) => OllamaLauncher.EnsureRunningAsync(settings, ct));
        _webSearch = webSearch ?? (async (query, ct) =>
            WebSettings.Load().WebSearchEnabled
                ? await WebSearch.SearchAsync(query, ct)
                : new List<WebResult>());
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
                   "Type 'tools' for Windows tools. Your selected AI provider (Settings) is main brain, Ollama is local backup. " +
                   "Say 'brain status' to check both. Offline answers work too: try 'what is XSS'.";
        if (t is "settings" or "open settings" or "setting")
            return "Opening settings, Sir. Pick your AI provider and paste its key there only, never in chat.";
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

    string GeminiReminder() => _s.HasKey
        ? ""
        : $" Tip: add a {_s.Selected.Display} AI key in Settings for full answers.";

    static bool IsBrainStatusAsk(string q)
    {
        string t = Fuzzy.Fix(q).Trim().ToLowerInvariant().TrimEnd('.', '!', '?').Trim();
        return t is "brain status" or "ollama status" or "check brain" or
               "brain health" or "is ollama running" or "is brain working";
    }

    // 'brain status': auto-starts Ollama if needed, then plain-words state.
    public async Task<BrainReply> BrainStatusAsync(CancellationToken ct = default)
    {
        string ollama;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            ollama = (await _ensureOllama(_s, timeout.Token)).Status;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { ollama = OllamaLauncher.LastStatus; }
        string web;
        try { web = WebSettings.Load().WebSearchEnabled ? "on" : "off in Settings"; }
        catch { web = "on"; }
        return new BrainReply(
            "Brain status, Sir:\n" +
            $"- {_s.Selected.Display} (main): " + (_s.HasKey
                ? $"key saved, model {_s.ModelFor(_s.Provider)}."
                : "no key saved yet. Type settings, pick provider, paste key there, never in chat.") + "\n" +
            "- Keys saved for: " + (_s.SavedProviderIds().Count == 0
                ? "none yet (Gemini/OpenAI/Claude/Groq/OpenRouter/DeepSeek/Mistral/custom)."
                : string.Join(", ", _s.SavedProviderIds()
                    .Select(id => AiProviders.ById(id).Display))) + ". " +
            AiVision.CapabilityText(_s) + ".\n" +
            $"- Ollama (local backup): {ollama}.\n" +
            "- Offline knowledge: ready (XSS, phishing, gravity, Python and more, no internet needed).\n" +
            $"- Web fallback: {web} (answers from online results if both brains are down).\n" +
            $"- Mode: {V42Settings.Load(_s.Dir).BrainMode} (simple local, complex cloud), " +
            $"cache {(V42Settings.Load(_s.Dir).AnswerCache ? "on" : "off")}, " +
            $"streaming {(V42Settings.Load(_s.Dir).Streaming ? "on" : "off")}.\n" +
            $"- Reasoning: {Reasoning.NormalizeMode(V42Settings.Load(_s.Dir).ReasoningMode)} mode, " +
            $"self-check {(V42Settings.Load(_s.Dir).SelfCheck ? "on" : "off")}, " +
            $"confidence {(V42Settings.Load(_s.Dir).ShowConfidence ? "shown" : "hidden")}. " +
            "Say 'think hard', 'reasoning status', or 'reasoning benchmark'.",
            "Local");
    }

    // Web fallback only for real user questions: never internal prompts
    // (web-summary/file-summary/planner), commands, or secret-looking text.
    static bool WebFallbackEligible(string q)
    {
        string t = q.Trim();
        if (t.Length is < 3 or > 220) return false;
        string low = t.ToLowerInvariant();
        if (low.StartsWith("answer in simple") || low.StartsWith("summarise") ||
            low.StartsWith("summarize") || low.StartsWith("explain this") ||
            low.Contains("using only these web results") ||
            low.Contains("[known facts") || low.Contains("return only") ||
            low.Contains("password") || low.Contains("api key") ||
            low.Contains("secret") || low.Contains("token"))
            return false;
        return Router.IsQuestion(t) || !Router.IsCommandLike(t);
    }

    async Task<string> GenerateWithStreaming(IAIProvider provider,
        IReadOnlyList<ChatTurn> history, string question,
        Action<string>? onChunk, CancellationToken ct)
    {
        // v5.4 streaming quality gate: chunks are buffered/checked by
        // StreamGate before display, so tool JSON / URL-only / refusal
        // / secret text never appears in the bubble while streaming.
        // The final GateAllows check still runs on the full answer.
        Action<string>? gated = null;
        if (onChunk != null)
        {
            var gate = new StreamGate();
            gated = chunk =>
            {
                if (gate.Feed(chunk) is string safe) onChunk(safe);
            };
        }
        if (gated != null && V42Settings.Load(_s.Dir).Streaming)
            return await provider.GenerateStreamingAsync(history, question, gated, ct);
        string text = await provider.GenerateAsync(history, question, ct);
        if (gated != null)
            foreach (string chunk in BrainSpeed.Chunks(text)) gated(chunk);
        return text;
    }

    // Answer chain: local intent -> brain status -> offline knowledge ->
    // cache -> routed provider (Auto: simple Ollama/local, complex
    // Gemini; explicit mode honoured) -> other provider fallback ->
    // web extract -> short fix-it guide. Raw errors never shown.
    public async Task<BrainReply> AskAsync(string question,
        IReadOnlyList<ChatTurn> history, CancellationToken ct = default,
        Action<string>? onChunk = null)
    {
        if (LocalIntent(question) is string local) return new BrainReply(local, "Local");
        if (IsBrainStatusAsk(question)) return await BrainStatusAsync(ct);
        if (Reasoning.TryLocal(question, _s.Dir) is string reasoned)
        {
            string src = reasoned.Contains("Code check") ? "CodeCheck"
                : reasoned.Contains("Logic:") || reasoned.Contains("Pattern:") ? "Logic"
                : reasoned.Contains("Answer:") ? "Math" : "Local";
            return new BrainReply(reasoned, src);
        }
        if (OfflineKnowledge.TryAnswer(question) is string offline)
        {
            BrainV5.Record(question, offline, "Offline", 0, _s.Dir);
            return new BrainReply(offline + GeminiReminder(), "Offline");
        }
        var v42 = V42Settings.Load(_s.Dir);
        string route = BrainSpeed.Route(question, v42, _s.HasKey);
        string cacheModel = route + "|" + _s.Provider + "|" + _s.ModelFor(_s.Provider) + "|" + _s.OllamaModel;
        if (history.Count == 0 && v42.AnswerCache && BrainSpeed.Cacheable(question) &&
            BrainSpeed.CacheGet(question, cacheModel, _s.Dir) is string cached)
        {
            if (onChunk != null)
            {
                var gate = new StreamGate();
                foreach (string chunk in BrainSpeed.Chunks(cached))
                    if (gate.Feed(chunk) is string safe) onChunk(safe);
            }
            return new BrainReply(cached, "Cache");
        }
        var plan = Reasoning.Plan(question, v42);
        bool hard = Reasoning.IsHard(question, v42);
        string providerQuestion = SmartBrain.ContextFor(question);
        string learnHint = new SelfLearningStore(_s.Dir).ContextHint();
        if (learnHint.Length > 0) providerQuestion = learnHint + "\n" + providerQuestion;
        string v5Hint = BrainV5.ContextHint(_s.Dir);
        if (v5Hint.Length > 0) providerQuestion = v5Hint + "\n" + providerQuestion;
        // Call Mode adaptation: corrections/preferences/rules and
        // repeated mistakes learned on calls apply to every next
        // answer (memory+rules, honestly not live retraining).
        string callHint = new CallAdaptStore(_s.Dir).ContextHint();
        if (callHint.Length > 0) providerQuestion = callHint + "\n" + providerQuestion;
        if (CallMode.Active)
            providerQuestion = CallMode.BrainInstruction(question) +
                "\n" + providerQuestion;
        // v5.1 smart router decision recorded for learning/stats.
        try { BrainV51.RouterDecision(question, _s.Dir, _s.HasKey); } catch { }
        providerQuestion = Reasoning.WrapQuestion(providerQuestion, v42, plan);
        OllamaEnsureResult? ensure = null;
        var order = new List<string>();
        if (route == "Gemini") { order.Add("Cloud"); order.Add("Ollama"); }
        else if (route == "Ollama")
        {
            order.Add("Ollama");
            if (!v42.BrainMode.Equals("Ollama", StringComparison.OrdinalIgnoreCase))
                order.Add("Cloud");
        }
        foreach (string providerName in order)
        {
            if (providerName == "Cloud")
            {
                if (!_s.HasKey) continue;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(45));
                    string answer = await GenerateWithStreaming(
                        _cloud, history, providerQuestion,
                        hard && v42.SelfCheck ? null : onChunk, timeout.Token);
                    bool verified = false;
                    if (hard && v42.SelfCheck &&
                        !answer.TrimStart().StartsWith("{\"tool\""))
                    {
                        try
                        {
                            using var vt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            vt.CancelAfter(TimeSpan.FromSeconds(35));
                            answer = await Reasoning.VerifyAsync(
                                _cloud, question, answer, vt.Token);
                            verified = true;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch { /* keep draft */ }
                    }
                    answer = Reasoning.Finish(question, answer, _cloud.Name, v42, plan, verified);
                    // v5.1 quality gate: block tool-JSON/URL/refusal/low
                    // answers, fall through to next provider/web fallback.
                    if (!answer.TrimStart().StartsWith("{\"tool\"") &&
                        !BrainV51.GateAllows(question, answer, _s.Dir))
                    {
                        BrainV5.Record(question, answer, _cloud.Name, 0, _s.Dir);
                        JarvisCore.Log("brain51 gate blocked cloud answer");
                        continue;
                    }
                    if (onChunk != null && hard && v42.SelfCheck)
                        foreach (string chunk in BrainSpeed.Chunks(answer)) onChunk(chunk);
                    if (history.Count == 0 && v42.AnswerCache)
                        BrainSpeed.CachePut(question, cacheModel, answer, _s.Dir);
                    BrainV5.Record(question, answer, _cloud.Name, 0, _s.Dir);
                    return new BrainReply(answer, _cloud.Name);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { JarvisCore.Log("brain cloud failed: " + ex.GetType().Name); }
            }
            else
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(25));
                    ensure = await _ensureOllama(_s, timeout.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { JarvisCore.Log("brain ollama ensure failed: " + ex.GetType().Name); }
                if (ensure?.TryProvider != true) continue;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(90));
                    string answer = await GenerateWithStreaming(
                        _ollama, history, providerQuestion,
                        hard && v42.SelfCheck ? null : onChunk, timeout.Token);
                    bool verified = false;
                    if (hard && v42.SelfCheck &&
                        !answer.TrimStart().StartsWith("{\"tool\""))
                    {
                        try
                        {
                            using var vt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            vt.CancelAfter(TimeSpan.FromSeconds(45));
                            answer = await Reasoning.VerifyAsync(
                                _ollama, question, answer, vt.Token);
                            verified = true;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch { /* keep draft */ }
                    }
                    answer = Reasoning.Finish(question, answer, "Ollama", v42, plan, verified);
                    if (!answer.TrimStart().StartsWith("{\"tool\"") &&
                        !BrainV51.GateAllows(question, answer, _s.Dir))
                    {
                        BrainV5.Record(question, answer, "Ollama", 0, _s.Dir);
                        JarvisCore.Log("brain51 gate blocked ollama answer");
                        continue;
                    }
                    if (onChunk != null && hard && v42.SelfCheck)
                        foreach (string chunk in BrainSpeed.Chunks(answer)) onChunk(chunk);
                    if (history.Count == 0 && v42.AnswerCache)
                        BrainSpeed.CachePut(question, cacheModel, answer, _s.Dir);
                    BrainV5.Record(question, answer, "Ollama", 0, _s.Dir);
                    return new BrainReply(answer, "Ollama");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { JarvisCore.Log("brain ollama failed: " + ex.GetType().Name); }
            }
        }
        if (WebFallbackEligible(question))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                var hits = await _webSearch(question.Trim(), timeout.Token);
                if (hits.Count > 0)
                    return new BrainReply(
                        WebSearch.SummarizeExtract(question.Trim(), hits) + GeminiReminder(),
                        "Web");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { JarvisCore.Log("brain web fallback failed: " + ex.GetType().Name); }
        }
        string ollamaNote =
            ensure is { Up: true, ModelPresent: false }
                ? $" Ollama is running, but model {_s.OllamaModel} is not downloaded yet."
            : ensure != null && ensure.Status.Contains("not found")
                ? " Ollama was not found on this PC."
            : "";
        return new BrainReply(
            "Sir, I could not answer that one yet. My main brain is offline right now." +
            (_s.HasKey
                ? $" Short fix: check internet, or check the {_s.Selected.Display} key/model in Settings."
                : " Short fix: type settings, pick your AI provider and paste its key there, never in chat.") +
            ollamaNote +
            " I can still answer offline topics like 'what is XSS', 'explain phishing' " +
            "and 'what is gravity', run commands like 'system status', " +
            "or try 'search online <topic>'. Say 'brain status' to check.",
            "Local");
    }

    // Direct test of the SELECTED cloud provider (Settings/wizard Test
    // brain): no offline/Ollama masking, honest provider name + error.
    public async Task<BrainReply> TestSelectedAsync(CancellationToken ct = default)
    {
        if (!_s.HasKey)
            return new BrainReply(
                $"No {_s.Selected.Display} key saved yet, Sir. Paste it above " +
                "(Settings only, never chat), then Test brain again. " +
                "Ollama/offline still answer meanwhile.", "Local");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            string answer = await _cloud.GenerateAsync(
                new List<ChatTurn>(), "Say only: brain ok", timeout.Token);
            return new BrainReply(
                $"{answer.Trim()} — {_s.Selected.Display} model " +
                $"{_s.ModelFor(_s.Provider)} works, Sir.", _cloud.Name);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new BrainReply(
                $"{_s.Selected.Display} test failed ({Short(ex)}), Sir. " +
                "Check key, model name and internet in Settings. " +
                "Ollama/offline fallback still works.", "Local");
        }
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
                string reply = await _cloud.GenerateAsync(new List<ChatTurn>(), prompt, timeout.Token);
                var plan = AgentPlanner.ParsePlanJson(reply, task, out string? err);
                if (plan != null) return plan;
                errors.Add("Cloud plan invalid: " + err);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { errors.Add("Cloud " + Short(ex)); }
        }
        // Auto-start Ollama for the planner too; skip the call (and its
        // connection wait) when it is absent/down/model-missing.
        OllamaEnsureResult? ensure = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            ensure = await _ensureOllama(_s, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { errors.Add("Ollama ensure " + ex.GetType().Name); }
        if (ensure?.TryProvider == true)
        {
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
        }
        else errors.Add("Ollama unavailable: " + (ensure?.Status ?? "check failed"));
        JarvisCore.Log("agent plan failed: " + string.Join("; ", errors));
        return null;
    }

    static string Short(Exception ex) =>
        ex is TaskCanceledException ? "timeout" : ex.Message.Length > 90 ? ex.Message[..90] : ex.Message;
}
