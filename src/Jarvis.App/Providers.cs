using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Jarvis.App;

// All AI keys (since v4.5): Gemini, OpenAI, Claude (Anthropic), Groq,
// OpenRouter, DeepSeek, Mistral, custom OpenAI-compatible endpoint.
// One selected cloud provider is main brain; Ollama local + offline
// knowledge stay as fallback. Keys: DPAPI per provider (BrainSettings),
// pasted in Settings/wizard only, never logged/returned/exported.
// Streaming: real SSE for every cloud provider. Vision: only where the
// provider/model really supports it; otherwise honest OCR-only reply.

public enum AiKind { Gemini, Anthropic, OpenAiCompat }

public sealed record AiProviderDef(
    string Id, string Display, AiKind Kind, string BaseUrl,
    string DefaultModel, bool VisionDefault, string VisionNote, string KeyHint);

public static class AiProviders
{
    public static readonly AiProviderDef[] All =
    {
        new("gemini", "Gemini", AiKind.Gemini,
            "https://generativelanguage.googleapis.com/v1beta",
            "gemini-2.5-flash", true, "vision yes", "Google AI Studio key"),
        new("openai", "OpenAI", AiKind.OpenAiCompat,
            "https://api.openai.com/v1",
            "gpt-4o-mini", true, "vision yes (gpt-4o family)", "OpenAI sk- key"),
        new("claude", "Claude (Anthropic)", AiKind.Anthropic,
            "https://api.anthropic.com/v1",
            "claude-sonnet-4-5", true, "vision yes", "Anthropic sk-ant- key"),
        new("groq", "Groq", AiKind.OpenAiCompat,
            "https://api.groq.com/openai/v1",
            "llama-3.3-70b-versatile", false,
            "vision only with a vision model (e.g. llama-4)", "Groq gsk_ key"),
        new("openrouter", "OpenRouter", AiKind.OpenAiCompat,
            "https://openrouter.ai/api/v1",
            "openai/gpt-4o-mini", true,
            "vision depends on model (default yes)", "OpenRouter sk-or- key"),
        new("deepseek", "DeepSeek", AiKind.OpenAiCompat,
            "https://api.deepseek.com/v1",
            "deepseek-chat", false, "vision no (text model)", "DeepSeek sk- key"),
        new("mistral", "Mistral", AiKind.OpenAiCompat,
            "https://api.mistral.ai/v1",
            "mistral-small-latest", false,
            "vision only with pixtral model", "Mistral key"),
        new("custom", "Custom (OpenAI-compatible)", AiKind.OpenAiCompat,
            "", "", false,
            "vision depends on your endpoint/model", "your endpoint key"),
    };

    public static AiProviderDef ById(string? id) =>
        All.FirstOrDefault(p => p.Id.Equals(id?.Trim(),
            StringComparison.OrdinalIgnoreCase)) ?? All[0];

    public static bool IsKnown(string? id) =>
        All.Any(p => p.Id.Equals(id?.Trim(), StringComparison.OrdinalIgnoreCase));

    // Vision capability for the chosen model: provider default, plus
    // well-known vision model names; text-only defaults stay honest no.
    public static bool VisionCapable(AiProviderDef def, string model)
    {
        string m = (model ?? "").ToLowerInvariant();
        if (m.Contains("pixtral") || m.Contains("llama-4") ||
            m.Contains("vision") || m.Contains("gpt-4o") ||
            m.Contains("claude") || m.Contains("gemini"))
            return def.Kind != AiKind.OpenAiCompat || def.Id != "deepseek";
        return def.VisionDefault;
    }

    // Custom base URL: https anywhere, http only for localhost.
    // No userinfo/query/fragment (keys never ride in the URL).
    public static (bool ok, string url, string error) ValidateCustomBaseUrl(string? raw)
    {
        string u = (raw ?? "").Trim().TrimEnd('/');
        if (u.Length == 0) return (false, "", "Custom base URL is empty.");
        if (!Uri.TryCreate(u, UriKind.Absolute, out var uri) ||
            uri.Host.Length == 0)
            return (false, "", "Custom base URL is not a valid URL.");
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 ||
            uri.Fragment.Length > 0)
            return (false, "", "Custom base URL must not contain user, query or # part.");
        bool local = uri.Host is "localhost" or "127.0.0.1" or "::1";
        if (uri.Scheme != "https" && !(uri.Scheme == "http" && local))
            return (false, "", "Custom base URL must be https (http only for localhost).");
        if (u.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            u = u[..^"/chat/completions".Length].TrimEnd('/');
        return (true, u, "");
    }

    public static string ChatEndpoint(AiProviderDef def, BrainSettings s)
    {
        string baseUrl = def.Id == "custom"
            ? ValidateCustomBaseUrl(s.CustomBaseUrl).url
            : def.BaseUrl;
        return baseUrl.TrimEnd('/') + "/chat/completions";
    }
}

// Shared message shaping for cloud providers.
// v5.4: EVERY cloud-bound text (history, memory context inside the
// question, mail/screen summaries) is secret-redacted here, at the
// provider boundary, before it leaves the PC. Local Ollama does not
// use this path and is not redacted.
public static class AiMessages
{
    public static List<(string role, string text)> Turns(
        IReadOnlyList<ChatTurn> history, string question)
    {
        var list = new List<(string, string)>();
        foreach (var t in history.TakeLast(12))
            list.Add((t.Role == "user" ? "user" : "assistant",
                      SecretRedactor.RedactForCloud(t.Text)));
        list.Add(("user", SecretRedactor.RedactForCloud(question)));
        return list;
    }

    // Anthropic needs first=user and alternating roles: merge neighbours.
    public static List<(string role, string text)> AnthropicTurns(
        IReadOnlyList<ChatTurn> history, string question)
    {
        var merged = new List<(string role, string text)>();
        foreach (var t in Turns(history, question))
        {
            if (merged.Count == 0 && t.role != "user") continue;
            if (merged.Count > 0 && merged[^1].role == t.role)
                merged[^1] = (t.role, merged[^1].text + "\n" + t.text);
            else merged.Add(t);
        }
        if (merged.Count == 0) merged.Add(("user", question));
        return merged;
    }
}

// OpenAI-compatible chat (OpenAI/Groq/OpenRouter/DeepSeek/Mistral/custom).
public sealed class OpenAiCompatProvider : IAIProvider
{
    readonly BrainSettings _s;
    readonly AiProviderDef _def;
    readonly HttpClient _http;
    public string Name => _def.Display;
    public OpenAiCompatProvider(BrainSettings s, AiProviderDef def,
        HttpMessageHandler? handler = null)
    {
        _s = s; _def = def;
        _http = handler == null ? SharedHttp.Instance : new HttpClient(handler);
    }

    public HttpRequestMessage BuildRequest(IReadOnlyList<ChatTurn> history,
        string question, bool stream)
    {
        string key = _s.LoadKeyFor(_def.Id) ??
            throw new InvalidOperationException($"no {_def.Display} key saved");
        string model = _s.ModelFor(_def.Id);
        if (model.Length == 0)
            throw new InvalidOperationException($"{_def.Display} model is empty");
        if (_def.Id == "custom")
        {
            var (ok, _, error) = AiProviders.ValidateCustomBaseUrl(_s.CustomBaseUrl);
            if (!ok) throw new InvalidOperationException(error);
        }
        bool hard = Reasoning.NormalizeMode(V42Settings.Load(_s.Dir).ReasoningMode) == "Hard";
        var messages = new List<object>
            { new { role = "system", content = JarvisPrompt.System } };
        foreach (var t in AiMessages.Turns(history, question))
            messages.Add(new { role = t.role, content = t.text });
        var body = new Dictionary<string, object>
        {
            ["model"] = model,
            ["messages"] = messages,
            ["stream"] = stream,
            ["temperature"] = hard ? 0.35 : 0.7,
            ["max_tokens"] = hard ? 2048 : 1024,
        };
        var req = new HttpRequestMessage(HttpMethod.Post,
            AiProviders.ChatEndpoint(_def, _s));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (_def.Id == "openrouter")
        {
            req.Headers.Add("X-Title", "Jarvis New");
            req.Headers.Add("HTTP-Referer", "https://github.com/DEVIL1433/jarvis");
        }
        req.Content = new StringContent(JsonSerializer.Serialize(body),
            Encoding.UTF8, "application/json");
        return req;
    }

    public static string ParseResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("choices", out var c) &&
            c.GetArrayLength() > 0 &&
            c[0].TryGetProperty("message", out var msg) &&
            msg.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.String)
            return (content.GetString() ?? "").Trim();
        return "";
    }

    public static string ParseStreamLine(string line)
    {
        string t = line.Trim();
        if (!t.StartsWith("data:")) return "";
        string data = t[5..].Trim();
        if (data.Length == 0 || data == "[DONE]") return "";
        try
        {
            using var doc = JsonDocument.Parse(data);
            if (doc.RootElement.TryGetProperty("choices", out var c) &&
                c.GetArrayLength() > 0 &&
                c[0].TryGetProperty("delta", out var delta) &&
                delta.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
                return content.GetString() ?? "";
        }
        catch { }
        return "";
    }

    public async Task<string> GenerateAsync(IReadOnlyList<ChatTurn> history,
        string question, CancellationToken ct)
    {
        using var req = BuildRequest(history, question, stream: false);
        using var resp = await _http.SendAsync(req, ct);
        string json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"{_def.Display} HTTP {(int)resp.StatusCode}");
        string text = ParseResponse(json);
        if (text.Length == 0)
            throw new InvalidOperationException($"{_def.Display} empty reply");
        return text;
    }

    public async Task<string> GenerateStreamingAsync(IReadOnlyList<ChatTurn> history,
        string question, Action<string> onChunk, CancellationToken ct)
    {
        using var req = BuildRequest(history, question, stream: true);
        using var resp = await _http.SendAsync(req,
            HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"{_def.Display} HTTP {(int)resp.StatusCode}");
        var sb = new StringBuilder();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(ct) is string line)
        {
            string piece = ParseStreamLine(line);
            if (piece.Length > 0) { sb.Append(piece); onChunk(sb.ToString()); }
        }
        string text = sb.ToString().Trim();
        if (text.Length == 0)
            throw new InvalidOperationException($"{_def.Display} empty reply");
        return text;
    }
}

// Anthropic Messages API (Claude).
public sealed class AnthropicProvider : IAIProvider
{
    readonly BrainSettings _s;
    readonly HttpClient _http;
    public string Name => "Claude";
    public AnthropicProvider(BrainSettings s, HttpMessageHandler? handler = null)
    {
        _s = s;
        _http = handler == null ? SharedHttp.Instance : new HttpClient(handler);
    }

    public HttpRequestMessage BuildRequest(IReadOnlyList<ChatTurn> history,
        string question, bool stream)
    {
        string key = _s.LoadKeyFor("claude") ??
            throw new InvalidOperationException("no Claude key saved");
        bool hard = Reasoning.NormalizeMode(V42Settings.Load(_s.Dir).ReasoningMode) == "Hard";
        var messages = AiMessages.AnthropicTurns(history, question)
            .Select(t => (object)new { role = t.role, content = t.text }).ToList();
        var body = new Dictionary<string, object>
        {
            ["model"] = _s.ModelFor("claude"),
            ["max_tokens"] = hard ? 2048 : 1024,
            ["temperature"] = hard ? 0.35 : 0.7,
            ["system"] = JarvisPrompt.System,
            ["messages"] = messages,
            ["stream"] = stream,
        };
        var req = new HttpRequestMessage(HttpMethod.Post,
            "https://api.anthropic.com/v1/messages");
        req.Headers.Add("x-api-key", key);
        req.Headers.Add("anthropic-version", "2023-06-01");
        req.Content = new StringContent(JsonSerializer.Serialize(body),
            Encoding.UTF8, "application/json");
        return req;
    }

    public static string ParseResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var sb = new StringBuilder();
        if (doc.RootElement.TryGetProperty("content", out var blocks))
            foreach (var b in blocks.EnumerateArray())
                if (b.TryGetProperty("type", out var ty) &&
                    ty.GetString() == "text" &&
                    b.TryGetProperty("text", out var t))
                    sb.Append(t.GetString());
        return sb.ToString().Trim();
    }

    public static string ParseStreamLine(string line)
    {
        string t = line.Trim();
        if (!t.StartsWith("data:")) return "";
        string data = t[5..].Trim();
        if (data.Length == 0) return "";
        try
        {
            using var doc = JsonDocument.Parse(data);
            var r = doc.RootElement;
            if (r.TryGetProperty("type", out var ty) &&
                ty.GetString() == "content_block_delta" &&
                r.TryGetProperty("delta", out var delta) &&
                delta.TryGetProperty("type", out var dt) &&
                dt.GetString() == "text_delta" &&
                delta.TryGetProperty("text", out var text))
                return text.GetString() ?? "";
        }
        catch { }
        return "";
    }

    public async Task<string> GenerateAsync(IReadOnlyList<ChatTurn> history,
        string question, CancellationToken ct)
    {
        using var req = BuildRequest(history, question, stream: false);
        using var resp = await _http.SendAsync(req, ct);
        string json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Claude HTTP {(int)resp.StatusCode}");
        string text = ParseResponse(json);
        if (text.Length == 0)
            throw new InvalidOperationException("Claude empty reply");
        return text;
    }

    public async Task<string> GenerateStreamingAsync(IReadOnlyList<ChatTurn> history,
        string question, Action<string> onChunk, CancellationToken ct)
    {
        using var req = BuildRequest(history, question, stream: true);
        using var resp = await _http.SendAsync(req,
            HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Claude HTTP {(int)resp.StatusCode}");
        var sb = new StringBuilder();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(ct) is string line)
        {
            string piece = ParseStreamLine(line);
            if (piece.Length > 0) { sb.Append(piece); onChunk(sb.ToString()); }
        }
        string text = sb.ToString().Trim();
        if (text.Length == 0)
            throw new InvalidOperationException("Claude empty reply");
        return text;
    }
}

public static class SharedHttp
{
    // M3: credential-bearing traffic never follows redirects.
    public static readonly HttpClient Instance = NetGuard.CredentialClient(120);
}

// Factory: selected provider -> concrete IAIProvider.
public static class AiProviderFactory
{
    public static IAIProvider Create(BrainSettings s,
        HttpMessageHandler? handler = null)
    {
        var def = AiProviders.ById(s.Provider);
        return def.Kind switch
        {
            AiKind.Gemini => new GeminiProvider(s, handler),
            AiKind.Anthropic => new AnthropicProvider(s, handler),
            _ => new OpenAiCompatProvider(s, def, handler),
        };
    }
}

// Vision for the selected provider, only when really supported.
// Returns null (caller falls back to OCR + honest note) when no key or
// the provider/model has no vision. Image bytes go only to that provider.
public static class AiVision
{
    public static bool Supported(BrainSettings s) =>
        s.HasKeyFor(s.Provider) &&
        AiProviders.VisionCapable(AiProviders.ById(s.Provider), s.ModelFor(s.Provider));

    public static string CapabilityText(BrainSettings s)
    {
        var def = AiProviders.ById(s.Provider);
        return $"{def.Display} vision: " +
            (AiProviders.VisionCapable(def, s.ModelFor(def.Id))
                ? "yes with model " + s.ModelFor(def.Id)
                : "no for model " + s.ModelFor(def.Id) +
                  " (" + def.VisionNote + "); OCR only");
    }

    public static async Task<string?> DescribeAsync(byte[] imageBytes, string mime,
        string prompt, BrainSettings? settings = null,
        HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        var s = settings ?? BrainSettings.Load();
        if (!Supported(s)) return null;
        var def = AiProviders.ById(s.Provider);
        string key = s.LoadKeyFor(def.Id)!;
        prompt = SecretRedactor.RedactForCloud(prompt);
        string b64 = Convert.ToBase64String(imageBytes);
        var http = handler == null ? SharedHttp.Instance : new HttpClient(handler);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var req = BuildVisionRequest(def, s, key, b64, mime, prompt);
        using var resp = await http.SendAsync(req, timeout.Token);
        string json = await resp.Content.ReadAsStringAsync(timeout.Token);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"{def.Display} vision HTTP {(int)resp.StatusCode}");
        string text = def.Kind switch
        {
            AiKind.Gemini => GeminiProvider.ParseResponse(json),
            AiKind.Anthropic => AnthropicProvider.ParseResponse(json),
            _ => OpenAiCompatProvider.ParseResponse(json),
        };
        return text.Length == 0 ? null : text;
    }

    public static HttpRequestMessage BuildVisionRequest(AiProviderDef def,
        BrainSettings s, string key, string b64, string mime, string prompt)
    {
        string model = s.ModelFor(def.Id);
        HttpRequestMessage req;
        object body;
        switch (def.Kind)
        {
            case AiKind.Gemini:
                req = new HttpRequestMessage(HttpMethod.Post,
                    $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent");
                req.Headers.Add("x-goog-api-key", key);
                body = new
                {
                    contents = new[]
                    {
                        new { parts = new object[]
                        {
                            new { text = prompt },
                            new { inline_data = new { mime_type = mime, data = b64 } },
                        } },
                    },
                    generationConfig = new { maxOutputTokens = 700, temperature = 0.4 },
                };
                break;
            case AiKind.Anthropic:
                req = new HttpRequestMessage(HttpMethod.Post,
                    "https://api.anthropic.com/v1/messages");
                req.Headers.Add("x-api-key", key);
                req.Headers.Add("anthropic-version", "2023-06-01");
                body = new
                {
                    model,
                    max_tokens = 700,
                    messages = new[]
                    {
                        new { role = "user", content = new object[]
                        {
                            new { type = "image",
                                  source = new { type = "base64", media_type = mime, data = b64 } },
                            new { type = "text", text = prompt },
                        } },
                    },
                };
                break;
            default:
                req = new HttpRequestMessage(HttpMethod.Post,
                    AiProviders.ChatEndpoint(def, s));
                req.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", key);
                body = new
                {
                    model,
                    max_tokens = 700,
                    messages = new[]
                    {
                        new { role = "user", content = new object[]
                        {
                            new { type = "text", text = prompt },
                            new { type = "image_url",
                                  image_url = new { url = $"data:{mime};base64,{b64}" } },
                        } },
                    },
                };
                break;
        }
        req.Content = new StringContent(JsonSerializer.Serialize(body),
            Encoding.UTF8, "application/json");
        return req;
    }
}

// Mock-provider selftests: fake HTTP handler, dummy keys, temp dir only.
// No real key, no network. Covers request shape/headers, parse, stream
// parse, defaults, DPAPI isolation, custom URL rules, vision capability.
public static class ProvidersSelfTest
{
    sealed class MockHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Last;
        public string LastBody = "";
        readonly Func<HttpRequestMessage, string, HttpResponseMessage> _reply;
        public MockHandler(Func<HttpRequestMessage, string, HttpResponseMessage> reply) =>
            _reply = reply;
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            Last = request;
            LastBody = request.Content == null ? ""
                : await request.Content.ReadAsStringAsync(ct);
            return _reply(request, LastBody);
        }
    }

    static HttpResponseMessage Json(string body) => new(System.Net.HttpStatusCode.OK)
    { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    static HttpResponseMessage Sse(string body) => new(System.Net.HttpStatusCode.OK)
    { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };

    public static List<string> Run()
    {
        var fails = new List<string>();
        void T(bool ok, string name) { if (!ok) fails.Add(name); }
        string tmp = Path.Combine(Path.GetTempPath(),
            "jarvis-providers-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Catalog defaults.
            T(AiProviders.All.Length == 8, "catalog-8");
            T(AiProviders.ById("gemini").DefaultModel == "gemini-2.5-flash" &&
              AiProviders.ById("openai").BaseUrl == "https://api.openai.com/v1" &&
              AiProviders.ById("claude").DefaultModel.StartsWith("claude-") &&
              AiProviders.ById("groq").BaseUrl.Contains("groq.com/openai") &&
              AiProviders.ById("openrouter").BaseUrl.Contains("openrouter.ai") &&
              AiProviders.ById("deepseek").DefaultModel == "deepseek-chat" &&
              AiProviders.ById("mistral").BaseUrl.Contains("mistral.ai") &&
              AiProviders.ById("nope").Id == "gemini", "catalog-defaults");
            // Custom URL validation.
            T(AiProviders.ValidateCustomBaseUrl("https://api.example.com/v1/").ok &&
              AiProviders.ValidateCustomBaseUrl("https://api.example.com/v1/chat/completions").url
                  == "https://api.example.com/v1" &&
              AiProviders.ValidateCustomBaseUrl("http://127.0.0.1:1234/v1").ok &&
              !AiProviders.ValidateCustomBaseUrl("http://api.example.com/v1").ok &&
              !AiProviders.ValidateCustomBaseUrl("https://user:pass@api.example.com/v1").ok &&
              !AiProviders.ValidateCustomBaseUrl("https://api.example.com/v1?key=x").ok &&
              !AiProviders.ValidateCustomBaseUrl("").ok &&
              !AiProviders.ValidateCustomBaseUrl("not a url").ok, "custom-url-validation");
            // Vision capability honesty.
            // v5.4 cloud redaction at the provider boundary.
            var cloudTurns = AiMessages.Turns(
                new List<ChatTurn> { new("user",
                    "my password is hunter2x and aadhaar 1234 5678 9012") },
                "mail says otp: 482913, summarize");
            T(!cloudTurns[0].text.Contains("hunter2x") &&
              !cloudTurns[0].text.Contains("5678") &&
              !cloudTurns[1].text.Contains("482913"),
              "cloud-redaction-history-question");
            T(AiProviders.VisionCapable(AiProviders.ById("gemini"), "gemini-2.5-flash") &&
              AiProviders.VisionCapable(AiProviders.ById("openai"), "gpt-4o-mini") &&
              AiProviders.VisionCapable(AiProviders.ById("claude"), "claude-sonnet-4-5") &&
              !AiProviders.VisionCapable(AiProviders.ById("deepseek"), "deepseek-chat") &&
              !AiProviders.VisionCapable(AiProviders.ById("groq"), "llama-3.3-70b-versatile") &&
              AiProviders.VisionCapable(AiProviders.ById("groq"), "meta-llama/llama-4-scout") &&
              !AiProviders.VisionCapable(AiProviders.ById("mistral"), "mistral-small-latest") &&
              AiProviders.VisionCapable(AiProviders.ById("mistral"), "pixtral-12b") &&
              !AiProviders.VisionCapable(AiProviders.ById("custom"), "some-text-model"),
              "vision-capability");

            // DPAPI per-provider isolation + settings roundtrip.
            var s = new BrainSettings(tmp) { Provider = "openai" };
            s.SetModel("openai", "gpt-4o-mini");
            s.SetModel("groq", "llama-3.3-70b-versatile");
            s.CustomBaseUrl = "https://api.example.com/v1";
            s.SaveKeyFor("openai", "dummy-openai-key");
            s.SaveKeyFor("claude", "dummy-claude-key");
            s.Save(null);
            var back = BrainSettings.Load(tmp);
            T(back.Provider == "openai" && back.ModelFor("groq") == "llama-3.3-70b-versatile" &&
              back.CustomBaseUrl == "https://api.example.com/v1", "settings-roundtrip");
            T(back.LoadKeyFor("openai") == "dummy-openai-key" &&
              back.LoadKeyFor("claude") == "dummy-claude-key" &&
              back.LoadKeyFor("groq") == null && !back.HasKeyFor("groq") &&
              back.SavedProviderIds().OrderBy(x => x).SequenceEqual(
                  new[] { "claude", "openai" }), "dpapi-isolation");
            string settingsJson = File.ReadAllText(Path.Combine(tmp, "brain-settings.json"));
            T(!settingsJson.Contains("dummy-openai-key") &&
              !settingsJson.Contains("dummy-claude-key"), "keys-not-in-settings-json");
            back.DeleteKeyFor("openai");
            T(!BrainSettings.Load(tmp).HasKeyFor("openai") &&
              BrainSettings.Load(tmp).HasKeyFor("claude"), "dpapi-delete-one");

            // OpenAI-compatible mock: headers, body shape, parse.
            var s2 = BrainSettings.Load(tmp);
            s2.Provider = "groq"; s2.SaveKeyFor("groq", "dummy-groq-key"); s2.Save(null);
            var mock = new MockHandler((req, body) => Json(
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"groq ok\"}}]}"));
            var groq = new OpenAiCompatProvider(s2, AiProviders.ById("groq"), mock);
            string ans = groq.GenerateAsync(
                new List<ChatTurn> { new("user", "hi"), new("jarvis", "hello") },
                "say ok", CancellationToken.None).GetAwaiter().GetResult();
            T(ans == "groq ok" &&
              mock.Last!.RequestUri!.ToString() ==
                  "https://api.groq.com/openai/v1/chat/completions" &&
              mock.Last.Headers.Authorization?.Scheme == "Bearer" &&
              mock.Last.Headers.Authorization?.Parameter == "dummy-groq-key" &&
              mock.LastBody.Contains("\"model\":\"llama-3.3-70b-versatile\"") &&
              mock.LastBody.Contains("\"role\":\"system\"") &&
              mock.LastBody.Contains("\"stream\":false"), "openai-compat-request");
            // Stream parse (SSE deltas).
            var mockSse = new MockHandler((req, body) => Sse(
                "data: {\"choices\":[{\"delta\":{\"content\":\"Hel\"}}]}\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"lo\"}}]}\n" +
                "data: [DONE]\n"));
            var chunks = new List<string>();
            string streamed = new OpenAiCompatProvider(s2, AiProviders.ById("groq"), mockSse)
                .GenerateStreamingAsync(new List<ChatTurn>(), "hi",
                    chunks.Add, CancellationToken.None).GetAwaiter().GetResult();
            T(streamed == "Hello" && chunks.Count == 2 && chunks[^1] == "Hello" &&
              mockSse.LastBody.Contains("\"stream\":true"), "openai-compat-stream");

            // Anthropic mock: headers, alternating merge, parse + stream.
            var mockClaude = new MockHandler((req, body) => Json(
                "{\"content\":[{\"type\":\"text\",\"text\":\"claude ok\"}]}"));
            string cans = new AnthropicProvider(s2, mockClaude).GenerateAsync(
                new List<ChatTurn> { new("jarvis", "first"), new("user", "a"), new("user", "b") },
                "say ok", CancellationToken.None).GetAwaiter().GetResult();
            T(cans == "claude ok" &&
              mockClaude.Last!.RequestUri!.ToString() ==
                  "https://api.anthropic.com/v1/messages" &&
              mockClaude.Last.Headers.GetValues("x-api-key").Single() == "dummy-claude-key" &&
              mockClaude.Last.Headers.GetValues("anthropic-version").Single() == "2023-06-01" &&
              mockClaude.LastBody.Contains("\"system\":") &&
              mockClaude.LastBody.Contains("a\\nb") &&
              !mockClaude.LastBody.Contains("first"), "anthropic-request");
            T(AnthropicProvider.ParseStreamLine(
                  "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Hi\"}}")
                  == "Hi" &&
              AnthropicProvider.ParseStreamLine("event: ping") == "",
              "anthropic-stream-parse");

            // Gemini mock: header + parse + stream parse.
            s2.SaveKeyFor("gemini", "dummy-gemini-key");
            var mockGem = new MockHandler((req, body) => Json(
                "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"gem ok\"}]}}]}"));
            string gans = new GeminiProvider(s2, mockGem).GenerateAsync(
                new List<ChatTurn>(), "say ok", CancellationToken.None)
                .GetAwaiter().GetResult();
            T(gans == "gem ok" &&
              mockGem.Last!.Headers.GetValues("x-goog-api-key").Single() == "dummy-gemini-key" &&
              mockGem.Last.RequestUri!.ToString().Contains("gemini-2.5-flash:generateContent") &&
              mockGem.LastBody.Contains("systemInstruction"), "gemini-request");
            T(GeminiProvider.ParseStreamLine(
                  "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Yo\"}]}}]}")
                  == "Yo", "gemini-stream-parse");

            // Custom endpoint mock + bad custom URL refused before send.
            s2.Provider = "custom"; s2.SetModel("custom", "my-model");
            s2.SaveKeyFor("custom", "dummy-custom-key"); s2.Save(null);
            var mockCustom = new MockHandler((req, body) => Json(
                "{\"choices\":[{\"message\":{\"content\":\"custom ok\"}}]}"));
            string cuans = AiProviderFactory.Create(s2, mockCustom).GenerateAsync(
                new List<ChatTurn>(), "hi", CancellationToken.None)
                .GetAwaiter().GetResult();
            T(cuans == "custom ok" &&
              mockCustom.Last!.RequestUri!.ToString() ==
                  "https://api.example.com/v1/chat/completions", "custom-request");
            s2.CustomBaseUrl = "http://evil.example.com/v1";
            bool refused = false;
            try
            {
                AiProviderFactory.Create(s2, mockCustom).GenerateAsync(
                    new List<ChatTurn>(), "hi", CancellationToken.None)
                    .GetAwaiter().GetResult();
            }
            catch (InvalidOperationException) { refused = true; }
            T(refused, "custom-http-refused");

            // Vision request shapes + unsupported returns null, no send.
            var s3 = BrainSettings.Load(tmp);
            s3.Provider = "openai"; s3.SaveKeyFor("openai", "dummy-openai-key"); s3.Save(null);
            var mockVis = new MockHandler((req, body) => Json(
                "{\"choices\":[{\"message\":{\"content\":\"a cat\"}}]}"));
            string? vis = AiVision.DescribeAsync(new byte[] { 1, 2, 3 }, "image/png",
                "what is this", s3, mockVis).GetAwaiter().GetResult();
            T(vis == "a cat" && mockVis.LastBody.Contains("image_url") &&
              mockVis.LastBody.Contains("data:image/png;base64,"), "vision-openai-shape");
            s3.Provider = "deepseek"; s3.SaveKeyFor("deepseek", "dummy-ds-key"); s3.Save(null);
            var mockNo = new MockHandler((req, body) => Json("{}"));
            string? noVis = AiVision.DescribeAsync(new byte[] { 1 }, "image/png",
                "what", s3, mockNo).GetAwaiter().GetResult();
            T(noVis == null && mockNo.Last == null &&
              AiVision.CapabilityText(s3).Contains("vision: no"), "vision-unsupported-honest");

            // Fallback: selected cloud fails -> Ollama answers (router).
            var s4 = BrainSettings.Load(tmp);
            s4.Provider = "openai"; s4.Save(null);
            var router = new BrainRouter(s4,
                new FakeProvider("OpenAI", null),
                new FakeProvider("Ollama", "local fallback ok"),
                (st, ct) => Task.FromResult(new OllamaEnsureResult(
                    true, true, true, "Ollama running", null)),
                (q, ct) => Task.FromResult(new List<WebResult>()));
            var reply = router.AskAsync(
                "compare and design architecture in detail for a rain app",
                new List<ChatTurn>()).GetAwaiter().GetResult();
            T(reply.Brain == "Ollama" && reply.Text.Contains("local fallback ok"),
                "fallback-cloud-to-ollama");
            // No cloud key at all -> offline still answers, reminder generic.
            string tmp2 = Path.Combine(tmp, "fresh");
            var router2 = new BrainRouter(new BrainSettings(tmp2),
                new FakeProvider("Gemini", null), new FakeProvider("Ollama", null),
                (st, ct) => Task.FromResult(new OllamaEnsureResult(
                    false, false, false, "Ollama not found on this PC", null)),
                (q, ct) => Task.FromResult(new List<WebResult>()));
            var reply2 = router2.AskAsync("what is xss attack ?",
                new List<ChatTurn>()).GetAwaiter().GetResult();
            T(reply2.Brain == "Offline" && reply2.Text.Contains("AI key in Settings"),
                "fallback-offline-no-key");
        }
        catch (Exception ex) { fails.Add("exception-" + ex.GetType().Name); }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        return fails;
    }
}
