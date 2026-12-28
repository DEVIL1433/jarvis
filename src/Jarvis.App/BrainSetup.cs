using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Jarvis.App;

// First-time brain setup (v4.4, providers v4.5). Fresh users choose any
// AI provider key paste (Gemini/OpenAI/Claude/Groq/OpenRouter/DeepSeek/
// Mistral/custom) OR
// local brain auto setup: detect Ollama, download official installer only
// after approval in UI, silent per-user install, start, pull model with
// progress, verify a real answer. Existing ready brain skips wizard.
public sealed record BrainSetupStatus(bool CloudReady, bool OllamaInstalled,
    bool OllamaRunning, bool ModelReady, string Model, string Text)
{
    public bool Ready => CloudReady || ModelReady;
}
public sealed record BrainSetupProgress(string Stage, int Percent, string Text);

public sealed class BrainSetupState
{
    public string Choice { get; set; } = ""; // gemini | local | offline
    public string Model { get; set; } = "";
    public string CompletedAt { get; set; } = "";
    readonly string _dir;
    public BrainSetupState(string? dir = null) => _dir = dir ?? JarvisCore.DataDir;
    string JsonPath => Path.Combine(_dir, "brain-setup.json");
    public static BrainSetupState Load(string? dir = null)
    {
        var s = new BrainSetupState(dir);
        try {
            if (File.Exists(s.JsonPath)) {
                using var d = JsonDocument.Parse(File.ReadAllText(s.JsonPath));
                string? G(string n) => d.RootElement.TryGetProperty(n, out var v) &&
                    v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                s.Choice = G("Choice") ?? ""; s.Model = G("Model") ?? "";
                s.CompletedAt = G("CompletedAt") ?? "";
            }
        } catch { }
        return s;
    }
    public void Save(string choice, string model)
    {
        Choice = choice; Model = model;
        CompletedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JsonPath, JsonSerializer.Serialize(
            new { Choice, Model, CompletedAt },
            new JsonSerializerOptions { WriteIndented = true }));
    }
}

public static class BrainSetup
{
    public const string OllamaInstallerUrl = "https://ollama.com/download/OllamaSetup.exe";
    // v5.4: pinned SSRF client (no auto-redirect; hops re-validated
    // against the host allowlist below). Model pull to loopback
    // Ollama uses its own credential client, never this one.
    static readonly HttpClient Http = SsrfGuard.PinnedClient(1800);
    static readonly HttpClient LocalHttp = NetGuard.CredentialClient(1800);

    // The official download redirects ollama.com -> github.com ->
    // release-assets.githubusercontent.com. Anything else is refused.
    static readonly HashSet<string> InstallerHosts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "ollama.com", "www.ollama.com", "github.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com",
            "github-releases.githubusercontent.com",
        };
    public static bool InstallerHostAllowed(Uri u) =>
        u.Scheme == "https" && u.Port == 443 &&
        string.IsNullOrEmpty(u.UserInfo) && InstallerHosts.Contains(u.Host);

    // Best free local model for the system (no account needed):
    // 14GB+ RAM -> stronger 8B, normal -> 3B, low RAM -> 1B.
    public static string ChooseModel(double totalRamGb) =>
        totalRamGb >= 14 ? "llama3.1:8b" :
        totalRamGb >= 6.5 ? "llama3.2:3b" : "llama3.2:1b";
    public static double TotalRamGb()
    {
        try { return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0; }
        catch { return 8; }
    }
    public static int PullPercent(long completed, long total) =>
        total <= 0 ? 0 : (int)Math.Clamp(completed * 100 / total, 0, 100);
    public static (int pct, string status) ParsePullLine(string line)
    {
        try {
            using var d = JsonDocument.Parse(line);
            var r = d.RootElement;
            string st = r.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
            long c = r.TryGetProperty("completed", out var cv) ? cv.GetInt64() : 0;
            long t = r.TryGetProperty("total", out var tv) ? tv.GetInt64() : 0;
            if (st == "success") return (100, st);
            return (PullPercent(c, t), st);
        } catch { return (0, ""); }
    }
    public static bool ShouldShowWizard(bool firstRunDone, BrainSetupStatus st) =>
        !firstRunDone && !st.Ready;

    // v5.8.2 (dynamo reinstall bug): EVERY launch checks the brain
    // for real. Not ready -> wizard opens (even after upgrade /
    // reinstall kept old flags). Ready -> one clear status line so
    // he can SEE the brain is set up. Offline choice is respected.
    public static string LaunchAction(bool firstRunDone, string choice,
        BrainSetupStatus st) =>
        st.Ready ? "ready" :
        choice == "offline" && firstRunDone ? "offline" : "wizard";
    public static string ReadyLine(BrainSetupStatus st) =>
        st.CloudReady ? "Brain ready: " + st.Text.Replace("Brain ready: ", "")
        : st.ModelReady ? $"Local brain ready: {st.Model}"
        : st.Text;

    public static async Task<BrainSetupStatus> StatusAsync(string? dir = null,
        CancellationToken ct = default)
    {
        var s = BrainSettings.Load(dir);
        string model = ChooseModel(TotalRamGb());
        // Keep user's chosen model if already set to a llama3.2 variant.
        if (s.OllamaModel.StartsWith("llama")) model = s.OllamaModel;
        bool installed = OllamaLauncher.FindExe() != null;
        var (up, models) = await new OllamaProvider(s).HealthAsync(ct);
        bool modelReady = up && models.Split(',').Select(m => m.Trim())
            .Any(m => m.Equals(model, StringComparison.OrdinalIgnoreCase));
        string text = s.HasKey
            ? $"Brain ready: {s.Selected.Display} key saved, model {s.ModelFor(s.Provider)}."
            : s.HasAnyCloudKey
            ? "Brain: key saved for " + string.Join(", ", s.SavedProviderIds()
                  .Select(id => AiProviders.ById(id).Display)) +
              $", but selected {s.Selected.Display} has no key. Pick it in Settings."
            : modelReady ? $"Brain ready: local {model}."
            : installed ? $"Ollama installed. Local model {model} not ready yet."
            : "Brain not set up yet. Choose an AI provider key or local brain.";
        return new BrainSetupStatus(s.HasKey, installed, up, modelReady, model, text);
    }

    // Full local setup. Caller (UI) must get approval first: this downloads
    // and runs the official Ollama installer and pulls a ~1-2 GB model.
    public static async Task<string> SetupLocalAsync(
        Action<BrainSetupProgress> progress, string? dir = null,
        CancellationToken ct = default)
    {
        dir ??= JarvisCore.DataDir;
        var s = BrainSettings.Load(dir);
        string model = ChooseModel(TotalRamGb());
        s.OllamaModel = model; s.Save(null);
        progress(new("check", 2, "Checking Ollama…"));
        if (OllamaLauncher.FindExe() == null)
        {
            string setupDir = Path.Combine(dir, "brain-setup");
            Directory.CreateDirectory(setupDir);
            string exe = Path.Combine(setupDir, "OllamaSetup.exe");
            progress(new("download", 5, "Downloading official Ollama installer…"));
            var uri = new Uri(OllamaInstallerUrl);
            for (int hop = 0; ; hop++)
            {
                if (hop > 5 || !InstallerHostAllowed(uri))
                    throw new InvalidOperationException(
                        "Ollama download host not allowed, stopped.");
                using var resp = await Http.GetAsync(uri,
                    HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)resp.StatusCode is >= 300 and < 400 &&
                    resp.Headers.Location != null)
                {
                    uri = resp.Headers.Location.IsAbsoluteUri
                        ? resp.Headers.Location
                        : new Uri(uri, resp.Headers.Location);
                    continue;
                }
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? 0;
                if (total > 2_000_000_000L)
                    throw new InvalidOperationException(
                        "Ollama download too big, stopped.");
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(exe + ".tmp");
                byte[] buf = new byte[81920]; long done = 0; int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    done += n;
                    if (done > 2_000_000_000L)
                        throw new InvalidOperationException(
                            "Ollama download too big, stopped.");
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    if (total > 0) progress(new("download",
                        5 + PullPercent(done, total) / 4,
                        $"Downloading Ollama… {PullPercent(done, total)}%"));
                }
                break;
            }
            if (new FileInfo(exe + ".tmp").Length < 1_000_000)
            {
                try { File.Delete(exe + ".tmp"); } catch { }
                throw new InvalidOperationException("Ollama download too small, stopped.");
            }
            File.Move(exe + ".tmp", exe, true);
            // v5.4: Authenticode-verify before running anything. A
            // tampered/unsigned/wrong-signer installer is deleted and
            // never executed.
            progress(new("verify", 30, "Checking Ollama installer signature…"));
            if (!AuthenticodeVerifier.Verify(exe, "Ollama", out string sigDetail))
            {
                try { File.Delete(exe); } catch { }
                throw new InvalidOperationException(
                    "Ollama installer signature check failed (" + sigDetail +
                    "). Deleted, not run. Download Ollama yourself from ollama.com.");
            }
            progress(new("install", 32, "Installing Ollama for this user (no admin)…"));
            // Ollama Windows installer is per-user; silent Inno switches.
            var psi = new ProcessStartInfo(exe,
                "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-")
            { UseShellExecute = false, CreateNoWindow = true };
            using var proc = Process.Start(psi) ??
                throw new InvalidOperationException("Could not start Ollama installer.");
            await proc.WaitForExitAsync(ct);
            if (OllamaLauncher.FindExe() == null)
                throw new InvalidOperationException(
                    "Ollama install did not finish. It may need you to click through " +
                    "its installer once — offline answers still work meanwhile.");
        }
        progress(new("start", 40, "Starting Ollama…"));
        var ensure = await OllamaLauncher.EnsureRunningAsync(s, ct);
        if (!ensure.Up)
            throw new InvalidOperationException(ensure.Status +
                ". Offline answers still work; try Brain setup again.");
        if (!ensure.ModelPresent)
        {
            progress(new("pull", 45, $"Downloading local brain {model}…"));
            await PullModelAsync(s, model, progress, ct);
        }
        progress(new("verify", 96, "Checking brain answer…"));
        string answer = await new OllamaProvider(s).GenerateAsync(
            Array.Empty<ChatTurn>(), "Say only: brain ok", ct);
        if (string.IsNullOrWhiteSpace(answer))
            throw new InvalidOperationException("Local brain gave empty answer.");
        BrainSetupState.Load(dir).Save("local", model);
        progress(new("done", 100, $"Local brain ready: {model}"));
        return $"Local brain ready, Sir. {model} answered: {answer.Trim()}";
    }

    static async Task PullModelAsync(BrainSettings s, string model,
        Action<BrainSetupProgress> progress, CancellationToken ct)
    {
        var body = new StringContent(
            JsonSerializer.Serialize(new { model, stream = true }),
            Encoding.UTF8, "application/json");
        if (!NetGuard.IsLoopbackUrl(s.OllamaUrl))
            throw new InvalidOperationException("Ollama URL must be loopback — model pull blocked.");
        using var req = new HttpRequestMessage(HttpMethod.Post, s.OllamaUrl.TrimEnd('/') + "/api/pull")
            { Content = body };
        using var resp = await LocalHttp.SendAsync(req,
            HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        int last = 45;
        while (await reader.ReadLineAsync(ct) is string line)
        {
            if (line.Contains("\"error\""))
                throw new InvalidOperationException("Model download failed: " + line);
            var (pct, status) = ParsePullLine(line);
            int shown = 45 + pct / 2; // pull occupies 45..95
            if (shown > last || status == "success")
            {
                last = shown;
                progress(new("pull", Math.Min(shown, 95),
                    $"Downloading {model}… {pct}% {status}"));
            }
        }
    }

    public static List<string> SelfTest()
    {
        var fails = new List<string>();
        void T(bool ok, string name) { if (!ok) fails.Add(name); }
        T(ChooseModel(8) == "llama3.2:3b" && ChooseModel(16) == "llama3.1:8b", "model-8gb");
        T(ChooseModel(4) == "llama3.2:1b", "model-lowram");
        T(PullPercent(50, 200) == 25 && PullPercent(5, 0) == 0, "pull-pct");
        T(ParsePullLine("{\"status\":\"pulling\",\"completed\":25,\"total\":100}").pct == 25,
            "pull-parse");
        T(ParsePullLine("{\"status\":\"success\"}").pct == 100, "pull-success");
        T(OllamaInstallerUrl.StartsWith("https://ollama.com/"), "official-url");
        T(InstallerHostAllowed(new Uri("https://ollama.com/download/OllamaSetup.exe")) &&
          InstallerHostAllowed(new Uri("https://release-assets.githubusercontent.com/x")) &&
          !InstallerHostAllowed(new Uri("https://evil.example/OllamaSetup.exe")) &&
          !InstallerHostAllowed(new Uri("http://ollama.com/x")) &&
          !InstallerHostAllowed(new Uri("https://ollama.com:8443/x")),
          "installer-host-allowlist");
        var ready = new BrainSetupStatus(false, true, true, true, "llama3.2:3b", "ok");
        var notReady = new BrainSetupStatus(false, false, false, false, "llama3.2:3b", "no");
        T(!ShouldShowWizard(false, ready) && ShouldShowWizard(false, notReady) &&
          !ShouldShowWizard(true, notReady), "wizard-skip-existing");
        // v5.8.2 launch check: reinstall/upgrade with dead brain
        // must show wizard again; ready brain shows a status line.
        T(LaunchAction(true, "local", notReady) == "wizard" &&
          LaunchAction(false, "", notReady) == "wizard" &&
          LaunchAction(true, "local", ready) == "ready" &&
          LaunchAction(true, "offline", notReady) == "offline" &&
          ReadyLine(ready) == "Local brain ready: llama3.2:3b",
          "v582-brain-launch-check");
        string tmp = Path.Combine(Path.GetTempPath(),
            "jarvis-brainsetup-" + Guid.NewGuid().ToString("N"));
        try {
            BrainSetupState.Load(tmp).Save("local", "llama3.2:1b");
            var back = BrainSetupState.Load(tmp);
            T(back.Choice == "local" && back.Model == "llama3.2:1b" &&
              back.CompletedAt.Length > 0, "state-roundtrip");
            // Fresh profile: no key, setup not completed.
            T(!BrainSettings.Load(tmp).HasKey &&
              BrainSetupState.Load(Path.Combine(tmp, "fresh")).CompletedAt == "",
              "fresh-profile");
        } finally { try { Directory.Delete(tmp, true); } catch { } }
        return fails;
    }
}
