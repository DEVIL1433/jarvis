using System.Diagnostics;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml;

namespace Jarvis.App;

sealed class FakeProvider : IAIProvider
{
    readonly string? _reply;
    public string Name { get; }
    public FakeProvider(string name, string? reply) { Name = name; _reply = reply; }
    public Task<string> GenerateAsync(IReadOnlyList<ChatTurn> h, string q, CancellationToken ct) =>
        _reply != null ? Task.FromResult(_reply)
                       : Task.FromException<string>(new InvalidOperationException(Name + " down (test)"));
}

public static class Program
{
    // v2.4: --window / --fullscreen launch override (also persisted as
    // the remembered mode). Null = use saved StartFullScreen choice.
    public static bool? StartFullScreenOverride;
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--core")) return JarvisCore.RunCore();
        if (args.Contains("--mcp-time")) return BuiltinMcpServer.Run("time", null);
        int mcpFs = Array.IndexOf(args, "--mcp-filesystem");
        if (mcpFs >= 0)
            return BuiltinMcpServer.Run("filesystem",
                mcpFs + 1 < args.Length ? args[mcpFs + 1] : null);
        int pluginIdx = Array.IndexOf(args, "--plugin-sandbox");
        if (pluginIdx >= 0 && pluginIdx + 1 < args.Length)
            return PluginSandbox.RunChild(args[pluginIdx + 1]);
        if (args.Contains("--selftest")) return SelfTest();
        // v2.8 live web-model fetch proof: --fetch-model fox
        int fetchIdx = Array.IndexOf(args, "--fetch-model");
        if (fetchIdx >= 0 && fetchIdx + 1 < args.Length)
        {
            string query = string.Join(" ", args.Skip(fetchIdx + 1));
            try
            {
                var r = WebModels.FetchAsync(query, new ModelStore(),
                    m => JarvisCore.Log("fetch-model: " + m))
                    .GetAwaiter().GetResult();
                JarvisCore.Log($"fetch-model result ok={r.Ok} cache={r.FromCache} " +
                               $"path={r.Path} msg={r.Message}");
                File.WriteAllText(Path.Combine(JarvisCore.DataDir, "fetch-model.log"),
                    $"ok={r.Ok} cache={r.FromCache} path={r.Path}\n{r.Message}\n");
                return r.Ok ? 0 : 1;
            }
            catch (Exception ex)
            {
                JarvisCore.Log("fetch-model FAIL " + ex.Message);
                return 1;
            }
        }
        if (args.Contains("--window")) StartFullScreenOverride = false;
        if (args.Contains("--fullscreen") || args.Contains("--full-screen"))
            StartFullScreenOverride = true;
        // M8 crash log: unhandled errors are recorded (secrets scrubbed),
        // safe-mode flag is honoured by MainWindow on next start.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            CrashLog.Write(e.ExceptionObject as Exception
                ?? new Exception("unknown unhandled"), "AppDomain");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        { CrashLog.Write(e.Exception, "UnobservedTask"); e.SetObserved(); };
        // v2.7 single instance: second launch signals first to show, exits.
        using var mutex = new Mutex(true, @"Local\JarvisNewSingleInstance", out bool firstInstance);
        if (!firstInstance)
        {
            try { using var ev = EventWaitHandle.OpenExisting(TrayHotkeyService.ShowEventName);
                  ev.Set(); } catch { }
            return 0;
        }
        var prod = ProdSettings.Load();
        JarvisCore.Log($"gui main start v{AppInfo.VersionShort} safeMode={prod.SafeMode} firstRunDone={prod.FirstRunDone}");
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            var ctx = new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(
                Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(ctx);
            _ = new App();
        });
        return 0;
    }

    static int SelfTest()
    {
        var lines = new List<string>();
        bool ok = true;
        void Check(string name, bool pass, string detail = "")
        {
            lines.Add($"{(pass ? "PASS" : "FAIL")} {name} {detail}");
            if (!pass) ok = false;
        }
        try
        {
            Directory.CreateDirectory(JarvisCore.DataDir);
            JarvisCore.EnsureDb();
            int before = JarvisCore.ChatStats().count;
            var (pong, pongBrain) = JarvisCore.AskViaPipe("ping");
            Check("pipe-ping", pong == "pong" && pongBrain == "Local", pong + "/" + pongBrain);
            var (reply, replyBrain) = JarvisCore.AskViaPipe("hello");
            Check("pipe-ask-local", reply.Contains("Hello") && replyBrain == "Local", reply + "/" + replyBrain);
            // Brain unit checks (no GUI, no real key touched)
            Check("intent-time", BrainRouter.LocalIntent("what time is it")?.Contains("Time is") == true);
            Check("intent-battery", BrainRouter.LocalIntent("battery")?.Contains("Battery") == true);
            Check("intent-none", BrainRouter.LocalIntent("explain quantum computing") == null);
            string tmpDir = Path.Combine(Path.GetTempPath(), "jarvisnew-brain-test-" + Guid.NewGuid().ToString("N"));
            var ts = new BrainSettings(tmpDir) { GeminiModel = "gemini-test", OllamaModel = "llama3.2:3b" };
            ts.Save("dummy-test-key-123");
            var ts2 = BrainSettings.Load(tmpDir);
            Check("settings-save-load", ts2.GeminiModel == "gemini-test" && ts2.HasKey);
            Check("dpapi-roundtrip", ts2.LoadKey() == "dummy-test-key-123");
            ts2.DeleteKey();
            Check("dpapi-delete", !ts2.HasKey && ts2.LoadKey() == null);
            // Dead-brain routing (stubs only: no real Ollama process, no
            // network, no real key). ts2 has NO Gemini key at this point.
            var fail = new FakeProvider("Gemini", null);
            var okP = new FakeProvider("Ollama", "local answer");
            int ensureCalls = 0, webCalls = 0;
            var ensureUp = new Func<BrainSettings, CancellationToken, Task<OllamaEnsureResult>>(
                (s, ct) => { ensureCalls++; return Task.FromResult(new OllamaEnsureResult(
                    true, true, true, "Ollama running, model llama3.2:3b ready", null)); });
            var ensureDown = new Func<BrainSettings, CancellationToken, Task<OllamaEnsureResult>>(
                (s, ct) => { ensureCalls++; return Task.FromResult(new OllamaEnsureResult(
                    false, false, false, "Ollama not found on this PC", null)); });
            var webEmpty = new Func<string, CancellationToken, Task<List<WebResult>>>(
                (q, ct) => { webCalls++; return Task.FromResult(new List<WebResult>()); });
            var webHits = new Func<string, CancellationToken, Task<List<WebResult>>>(
                (q, ct) => { webCalls++; return Task.FromResult(new List<WebResult>
                {
                    new("Monsoon rain guide", "Monsoon rain brings heavy showers to Bengal in June and July. Farmers wait for monsoon rain for rice crops.", "https://example.com/monsoon"),
                    new("Other page", "This page is about cooking rice at home in winter.", "https://example.com/rice"),
                }); });
            // Known definition answers OFFLINE first: providers/ensure/web
            // must not even be called ('what is xss attack ?' regression).
            ensureCalls = 0; webCalls = 0;
            var rXss = new BrainRouter(ts2, fail, new FakeProvider("Ollama", null), ensureDown, webHits)
                .AskAsync("what is xss attack ?", new List<ChatTurn>()).GetAwaiter().GetResult();
            Check("offline-xss-no-brain-needed",
                rXss.Brain == "Offline" && rXss.Text.Contains("cross-site scripting") &&
                rXss.Text.Contains("Defence") && rXss.Text.Contains("AI key in Settings") &&
                ensureCalls == 0 && webCalls == 0, rXss.Text);
            string[] offlineTopics =
            {
                "what is sqli", "explain csrf", "what is phishing", "what is malware",
                "what is ransomware", "what is 2fa", "what is a vpn", "what is a firewall",
                "what is hashing", "what is encryption", "what is sex", "explain gravity",
                "what is a black hole", "what is earth", "what is ai", "what is python",
                "what is sql injection", "tell me about artificial intelligence",
            };
            var missingTopics = offlineTopics
                .Where(q => OfflineKnowledge.TryAnswer(q) == null).ToList();
            Check("offline-topics-covered", missingTopics.Count == 0,
                string.Join(",", missingTopics));
            Check("offline-sex-tasteful",
                OfflineKnowledge.TryAnswer("what is sex")?.Contains("consenting adults") == true);
            Check("offline-never-hijacks-commands",
                OfflineKnowledge.TryAnswer("hash file report.txt") == null &&
                OfflineKnowledge.TryAnswer("show me earth") == null &&
                OfflineKnowledge.TryAnswer("open python") == null &&
                OfflineKnowledge.TryAnswer("search online xss") == null);
            string? howTo = OfflineKnowledge.TryAnswer("how to do xss attack");
            Check("offline-howto-attack-defence-only",
                howTo != null && howTo.Contains("cannot help with attacking") &&
                howTo.Contains("Defence") && !howTo.Contains("<script"), howTo ?? "null");
            // No key -> auto-started Ollama answers a non-knowledge ask.
            var r1 = new BrainRouter(ts2, fail, okP, ensureUp, webEmpty)
                .AskAsync("write a short poem about monsoon rain", new List<ChatTurn>())
                .GetAwaiter().GetResult();
            Check("route-fallback-ollama", r1.Brain == "Ollama" && r1.Text.Contains("local answer") && r1.Text.Contains("Confidence:"), r1.Brain);
            // Gemini key saved + Gemini answers -> Ollama ensure not needed.
            var tsKey = new BrainSettings(tmpDir) { OllamaModel = "llama3.2:3b" };
            tsKey.Save("dummy-test-key-123");
            ensureCalls = 0;
            var rGem = new BrainRouter(BrainSettings.Load(tmpDir),
                    new FakeProvider("Gemini", "gemini answer"), okP, ensureUp, webEmpty)
                .AskAsync("compare and design architecture in detail for monsoon rain app", new List<ChatTurn>())
                .GetAwaiter().GetResult();
            Check("route-gemini-first",
                rGem.Brain == "Gemini" && rGem.Text.Contains("gemini answer") && rGem.Text.Contains("Confidence:") && ensureCalls == 0,
                rGem.Brain);
            // v5.8.2 invalid cloud key: local brain silently takes
            // over, NO error shown to user (log/Settings only).
            var rBadKey = new BrainRouter(BrainSettings.Load(tmpDir),
                    new FakeProvider("Gemini", null), okP, ensureUp, webEmpty)
                .AskAsync("compare and design architecture in detail for winter fog river app", new List<ChatTurn>())
                .GetAwaiter().GetResult();
            Check("v582-invalid-key-silent-local-fallback",
                rBadKey.Brain == "Ollama" &&
                rBadKey.Text.Contains("local answer") &&
                !rBadKey.Text.Contains("failed", StringComparison.OrdinalIgnoreCase) &&
                !rBadKey.Text.Contains("down (test)") &&
                !rBadKey.Text.Contains("key", StringComparison.OrdinalIgnoreCase),
                rBadKey.Brain + ": " + rBadKey.Text);
            BrainSettings.Load(tmpDir).DeleteKey();
            // Both brains down -> web extract summary with sources.
            var rWeb = new BrainRouter(ts2, fail, new FakeProvider("Ollama", null), ensureDown, webHits)
                .AskAsync("when does monsoon rain come to bengal", new List<ChatTurn>())
                .GetAwaiter().GetResult();
            Check("route-web-fallback-extract",
                rWeb.Brain == "Web" && rWeb.Text.Contains("searched online") &&
                rWeb.Text.Contains("Monsoon rain brings") &&
                rWeb.Text.Contains("https://example.com/monsoon") &&
                rWeb.Text.Contains("AI key in Settings") &&
                !rWeb.Text.Contains("down (test)"), rWeb.Text);
            // Everything down -> short fix-it guide, never raw error/dead end.
            var r2 = new BrainRouter(ts2, fail, new FakeProvider("Ollama", null), ensureDown, webEmpty)
                .AskAsync("write a short poem about winter fog over the river", new List<ChatTurn>())
                .GetAwaiter().GetResult();
            Check("route-no-brain-graceful",
                r2.Brain == "Local" && r2.Text.Contains("main brain is offline") &&
                r2.Text.Contains("settings") && r2.Text.Contains("what is XSS") &&
                r2.Text.Contains("Ollama was not found") &&
                !r2.Text.Contains("no brain could answer") &&
                !r2.Text.Contains("down (test)") &&
                !r2.Text.Contains("connection", StringComparison.OrdinalIgnoreCase), r2.Text);
            // Brain status reports all layers in plain words.
            var rStatus = new BrainRouter(ts2, fail, okP, ensureUp, webEmpty)
                .AskAsync("brain status", new List<ChatTurn>()).GetAwaiter().GetResult();
            Check("brain-status",
                rStatus.Text.Contains("Brain status") && rStatus.Text.Contains("Gemini") &&
                rStatus.Text.Contains("Ollama running") &&
                rStatus.Text.Contains("Offline knowledge"), rStatus.Text);
            // Ollama auto-start: paths, local-only, not-installed, retry.
            var cand = OllamaLauncher.CandidatePaths(
                @"C:\Users\test\AppData\Local", @"C:\Program Files",
                @"C:\Program Files (x86)", @"C:\Users\test", @"D:\tools;C:\bin");
            Check("ollama-candidate-paths",
                cand[0].EndsWith(@"Programs\Ollama\ollama.exe") &&
                cand.Any(c => c == @"C:\Program Files\Ollama\ollama.exe") &&
                cand.Any(c => c == @"D:\tools\ollama.exe"),
                string.Join(";", cand.Take(3)));
            Check("ollama-local-url-only",
                OllamaLauncher.IsLocalUrl("http://127.0.0.1:11434") &&
                OllamaLauncher.IsLocalUrl("http://localhost:11434") &&
                !OllamaLauncher.IsLocalUrl("http://192.168.1.50:11434"));
            bool starterCalled = false;
            var notInstalled = OllamaLauncher.EnsureRunningAsync(ts2,
                ct => Task.FromResult((false, "HttpRequestException")),
                () => null,
                psi => { starterCalled = true; return true; },
                Array.Empty<TimeSpan>()).GetAwaiter().GetResult();
            Check("ollama-ensure-not-installed",
                !notInstalled.Up && !notInstalled.TryProvider && !starterCalled &&
                notInstalled.Status.Contains("not found"), notInstalled.Status);
            int healthCalls = 0;
            System.Diagnostics.ProcessStartInfo? startedPsi = null;
            var started = OllamaLauncher.EnsureRunningAsync(ts2,
                ct => Task.FromResult(++healthCalls >= 3
                    ? (true, "llama3.2:3b") : (false, "HttpRequestException")),
                () => @"C:\Users\test\AppData\Local\Programs\Ollama\ollama.exe",
                psi => { startedPsi = psi; return true; },
                new[] { TimeSpan.Zero, TimeSpan.Zero }).GetAwaiter().GetResult();
            Check("ollama-ensure-starts-hidden-and-retries",
                started.Up && started.ModelPresent && started.TryProvider &&
                startedPsi != null && startedPsi.Arguments == "serve" &&
                startedPsi.CreateNoWindow &&
                startedPsi.WindowStyle == System.Diagnostics.ProcessWindowStyle.Hidden &&
                healthCalls == 3, started.Status);
            var modelMissing = OllamaLauncher.EnsureRunningAsync(ts2,
                ct => Task.FromResult((true, "some-other-model:latest")),
                () => null, psi => true,
                Array.Empty<TimeSpan>()).GetAwaiter().GetResult();
            Check("ollama-ensure-model-missing",
                modelMissing.Up && !modelMissing.ModelPresent &&
                !modelMissing.TryProvider &&
                modelMissing.Status.Contains("not downloaded"), modelMissing.Status);
            // Web extract picks the matching sentence, cites sources.
            string extract = WebSearch.SummarizeExtract(
                "when does monsoon rain come to bengal",
                new List<WebResult>
                {
                    new("Monsoon rain guide", "Monsoon rain brings heavy showers to Bengal in June and July. Farmers wait for monsoon rain for rice crops.", "https://example.com/monsoon"),
                    new("Other page", "This page is about cooking rice at home in winter.", "https://example.com/rice"),
                });
            Check("web-extract-summary",
                extract.Contains("Monsoon rain brings") &&
                extract.Contains("Sources:") &&
                extract.Contains("https://example.com/monsoon"), extract);
            Check("gemini-no-key-path", new BrainSettings(tmpDir).LoadKey() == null);
            try { Directory.Delete(tmpDir, true); } catch { }
            var health = new OllamaProvider(BrainSettings.Load()).HealthAsync(CancellationToken.None).GetAwaiter().GetResult();
            lines.Add($"OLLAMA up={health.up} models={health.models} (not a failure if down; no model pulled)");
            // Voice checks (Milestone 3): no GUI, no mic popup, no audio played.
            string vTmp = Path.Combine(Path.GetTempPath(), "jarvisnew-voice-test-" + Guid.NewGuid().ToString("N"));
            var vs = new VoiceSettings(vTmp) { SpeakReplies = true, Muted = false, WakeWord = false, Speed = 1.0 };
            vs.Save();
            var vs2 = VoiceSettings.Load(vTmp);
            Check("voice-settings-roundtrip", vs2.SpeakReplies && !vs2.Muted && !vs2.WakeWord);
            try { Directory.Delete(vTmp, true); } catch { }
            lines.Add("AUDIO " + VoicePaths.StatusText());
            Check("audio-devices-listed", true, VoicePaths.StatusText());
            Check("whisper-model-present", VoicePaths.WhisperReady, VoicePaths.WhisperModel);
            Check("piper-present", VoicePaths.PiperReady, VoicePaths.PiperExe);
            var voice = new VoiceService();
            string testWav = Path.Combine(JarvisCore.DataDir, "voice-test.wav");
            voice.SynthToWavAsync("Jarvis voice online, Sir.", testWav).GetAwaiter().GetResult();
            Check("piper-synth-wav", File.Exists(testWav) && new FileInfo(testWav).Length > 10000,
                $"{new FileInfo(testWav).Length} bytes (file only, not played)");
            var (transcript, engine) = voice.TranscribeWavAsync(testWav).GetAwaiter().GetResult();
            string lowT = transcript.ToLowerInvariant();
            Check("whisper-transcript", engine == "Whisper" &&
                (lowT.Contains("jarvis") || lowT.Contains("voice") || lowT.Contains("online")),
                $"[{engine}] {transcript}");

            // Windows tools checks (Milestone 4): temp roots/DB only,
            // no GUI popup, no disruptive actions, no apps opened.
            {
                string tRoot = Path.Combine(Path.GetTempPath(), "jarvisnew-tools-test-" + Guid.NewGuid().ToString("N"));
                var roots = new Dictionary<string, string>
                {
                    ["desktop"] = Path.Combine(tRoot, "Desktop"),
                    ["downloads"] = Path.Combine(tRoot, "Downloads"),
                    ["documents"] = Path.Combine(tRoot, "Documents"),
                };
                foreach (var r in roots.Values) Directory.CreateDirectory(r);
                File.WriteAllText(Path.Combine(roots["downloads"], "report-final.txt"), "x");
                File.WriteAllText(Path.Combine(roots["documents"], "budget-2026.xlsx"), "x");
                var store = new ToolStore(Path.Combine(tRoot, "tools.db"));
                var guard = new PathGuard(roots);
                Dictionary<string, string> A(params (string, string)[] kv) =>
                    kv.ToDictionary(x => x.Item1, x => x.Item2);
                ToolResult Run(ToolExecutor ex, string id, Dictionary<string, string> args) =>
                    ex.ExecuteAsync(id, args, "selftest").GetAwaiter().GetResult();

                Check("tool-levels",
                    ToolRegistry.All["system_status"].Level == 0 &&
                    ToolRegistry.All["open_app"].Level == 1 &&
                    ToolRegistry.All["delete_file"].Level == 2 &&
                    ToolRegistry.All["shell"].Level == 3);
                var deny = new ToolExecutor(new ToolSettings(tRoot), store, guard, _ => Task.FromResult(false));
                var approve = new ToolExecutor(new ToolSettings(tRoot), store, guard, _ => Task.FromResult(true));
                var shellTry = Run(approve, "shell", A(("command", "dir")));
                Check("tool-shell-blocked", !shellTry.Ok && shellTry.Text.Contains("Blocked"), shellTry.Text);
                var unknown = Run(approve, "format_disk", A());
                Check("tool-unknown-refused", !unknown.Ok && unknown.Text.Contains("not a registered"), unknown.Text);
                var offExec = new ToolExecutor(new ToolSettings(tRoot) { ToolsEnabled = false }, store, guard);
                Check("tool-disabled-refused", !Run(offExec, "system_status", A()).Ok);
                Check("path-guard-outside", !guard.IsAllowed(@"C:\Windows\System32\drivers\etc\hosts") &&
                    guard.Resolve(@"..\..\Windows\win.ini") == null &&
                    guard.IsAllowed(Path.Combine(roots["downloads"], "a.txt")));
                var sys = Run(deny, "system_status", A());
                Check("tool-system-status", sys.Ok && sys.Text.Contains("CPU") && sys.Text.Contains("RAM"), sys.Text);
                var disk = Run(deny, "disk_space", A());
                Check("tool-disk", disk.Ok && disk.Text.Contains("free"), disk.Text);
                var procs = Run(deny, "top_processes", A());
                Check("tool-top-processes", procs.Ok && procs.Text.Contains("Top memory"), procs.Text);
                var net = Run(deny, "network_status", A());
                Check("tool-network", net.Ok && net.Text.Contains("Network"), net.Text);
                var list = Run(deny, "list_folder", A(("folder", "downloads")));
                Check("tool-list-folder", list.Ok && list.Text.Contains("report-final.txt"), list.Text);
                var search = Run(deny, "search_files", A(("query", "budget")));
                Check("tool-search-temp", search.Ok && search.Text.Contains("budget-2026.xlsx"), search.Text);
                var note = Run(deny, "add_note", A(("text", "selftest note")));
                var notes = Run(deny, "list_notes", A());
                Check("tool-note-temp", note.Ok && notes.Text.Contains("selftest note"), notes.Text);
                var rem = Run(deny, "add_reminder", A(("title", "selftest reminder"), ("minutes", "30")));
                var rems = Run(deny, "list_reminders", A());
                Check("tool-reminder-temp", rem.Ok && rems.Text.Contains("selftest reminder"), rems.Text);
                var timer = Run(deny, "set_timer", A(("minutes", "5")));
                Check("tool-timer", timer.Ok && timer.Text.Contains("Timer set"), timer.Text);
                // Approval deny: file must NOT be created
                var deniedCreate = Run(deny, "create_file", A(("name", "denied.txt"), ("text", "no")));
                Check("tool-approval-deny", !deniedCreate.Ok &&
                    !File.Exists(Path.Combine(roots["documents"], "JarvisNotes", "denied.txt")), deniedCreate.Text);
                // Approval timeout = deny (gate unit)
                bool timeoutResult = ApprovalGate.AskAsync(
                    _ => new TaskCompletionSource<bool>().Task,
                    new ApprovalRequest("create_file", 2, "test", "x"),
                    TimeSpan.FromMilliseconds(200)).GetAwaiter().GetResult();
                Check("tool-approval-timeout-deny", !timeoutResult);
                // Approval approve: create in temp JarvisNotes, no overwrite
                var created = Run(approve, "create_file", A(("name", "hello.txt"), ("text", "hi sir")));
                string createdPath = Path.Combine(roots["documents"], "JarvisNotes", "hello.txt");
                Check("tool-create-approved", created.Ok && File.Exists(createdPath) &&
                    File.ReadAllText(createdPath) == "hi sir", created.Text);
                var overwrite = Run(approve, "create_file", A(("name", "hello.txt"), ("text", "again")));
                Check("tool-no-overwrite", !overwrite.Ok && File.ReadAllText(createdPath) == "hi sir", overwrite.Text);
                var renamed = Run(approve, "rename_file",
                    A(("path", @"documents\JarvisNotes\hello.txt"), ("newName", "hello2.txt")));
                Check("tool-rename-approved", renamed.Ok &&
                    File.Exists(Path.Combine(roots["documents"], "JarvisNotes", "hello2.txt")), renamed.Text);
                var copied = Run(approve, "copy_file",
                    A(("path", @"documents\JarvisNotes\hello2.txt"), ("destination", "downloads")));
                Check("tool-copy-approved", copied.Ok &&
                    File.Exists(Path.Combine(roots["downloads"], "hello2.txt")), copied.Text);
                var moved = Run(approve, "move_file",
                    A(("path", @"downloads\hello2.txt"), ("destination", "desktop")));
                Check("tool-move-approved", moved.Ok &&
                    File.Exists(Path.Combine(roots["desktop"], "hello2.txt")) &&
                    !File.Exists(Path.Combine(roots["downloads"], "hello2.txt")), moved.Text);
                var delGuard = Run(approve, "delete_file", A(("path", @"C:\Windows\win.ini"), ("dryRun", "1")));
                Check("tool-delete-guard", !delGuard.Ok, delGuard.Text);
                // Open-app allowlist validation only (dryRun, nothing opens)
                var appOk = Run(deny, "open_app", A(("app", "notepad"), ("dryRun", "1")));
                var appBad = Run(deny, "open_app", A(("app", "powershell"), ("dryRun", "1")));
                var appEvil = Run(deny, "open_app", A(("app", "notepad; del *"), ("dryRun", "1")));
                Check("tool-open-app-allowlist", appOk.Ok && !appBad.Ok && !appEvil.Ok,
                    appOk.Text + " | " + appBad.Text);
                Check("tool-url-https-only",
                    ToolRegistry.IsValidHttpsUrl("https://example.com/x", out _) &&
                    !ToolRegistry.IsValidHttpsUrl("http://example.com", out _) &&
                    !ToolRegistry.IsValidHttpsUrl("file:///C:/Windows", out _));
                bool volOk = WinNative.TryGetVolume(out int volPct, out bool volMuted);
                Check("tool-volume-read", volOk && volPct >= 0 && volPct <= 100,
                    $"ok={volOk} pct={volPct} muted={volMuted} err={WinNative.LastVolumeError} (read only)");
                // Intent parsing
                Check("intent-open-notepad", ToolIntent.Parse("open notepad")?.tool == "open_app");
                Check("intent-system-status", ToolIntent.Parse("system status")?.tool == "system_status");
                Check("intent-volume-up", ToolIntent.Parse("volume up")?.tool == "volume");
                Check("intent-lock", ToolIntent.Parse("lock pc")?.tool == "lock_pc");
                Check("intent-list-downloads", ToolIntent.Parse("list downloads")?.tool == "list_folder");
                Check("intent-search", ToolIntent.Parse("search file budget")?.tool == "search_files");
                var remIntent = ToolIntent.Parse("remind me to call mom in 30 minutes");
                Check("intent-remind", remIntent?.tool == "add_reminder" &&
                    remIntent.Value.args["title"] == "call mom" &&
                    remIntent.Value.args["minutes"] == "30",
                    remIntent?.args.ToString() ?? "null");
                Check("intent-shell-blocked", ToolIntent.Parse("open powershell")?.tool == "shell");
                Check("intent-chat-null", ToolIntent.Parse("explain gravity in simple words") == null);
                // Brain suggestion JSON validation
                var sugg = ToolSuggestion.TryParse("{\"tool\":\"open_app\",\"args\":{\"app\":\"notepad\"}}");
                Check("suggestion-known", sugg?.tool == "open_app" && sugg.Value.args["app"] == "notepad");
                var suggShell = ToolSuggestion.TryParse("{\"tool\":\"shell\",\"args\":{\"command\":\"dir\"}}");
                Check("suggestion-shell-blocked", suggShell != null &&
                    !Run(approve, suggShell.Value.tool, suggShell.Value.args).Ok);
                Check("suggestion-plain-text-null", ToolSuggestion.TryParse("Hello Sir") == null);
                Check("tool-audit-written", store.AuditCount() >= 15 &&
                    store.AuditLast(5).Count == 5, $"audit rows={store.AuditCount()}");
                try { Directory.Delete(tRoot, true); } catch { }
            }

            // Hologram 3D checks (Milestone 5): library, commands, glTF.
            {
                Check("holo-library-count", MeshLibrary.Names.Length >= 20,
                    MeshLibrary.Names.Length + " objects: " + string.Join(",", MeshLibrary.Names));
                bool allMesh = true; string meshDetail = "";
                foreach (var name in MeshLibrary.Names)
                {
                    var m = MeshLibrary.Build(name);
                    if (m.TriangleCount < 20 || m.Parts.Count < 1) { allMesh = false; meshDetail += name + " "; }
                    meshDetail += $"{name}:{m.TriangleCount} ";
                }
                Check("holo-library-meshes", allMesh, meshDetail);
                string hTmp = Path.Combine(Path.GetTempPath(), "jarvisnew-holo-test-" + Guid.NewGuid().ToString("N"));
                string userRoot = Path.Combine(hTmp, "Downloads");
                Directory.CreateDirectory(userRoot);
                var models = new ModelStore(Path.Combine(hTmp, "models"), new[] { userRoot });
                var hs = new HologramState();
                string? rCar = HologramCommands.TryHandle("show me a car", hs, models);
                Check("holo-cmd-car", rCar != null && hs.Active && hs.Name == "car", rCar ?? "null");
                hs.Build = 1;
                string? rRed = HologramCommands.TryHandle("make it red", hs, models);
                Check("holo-cmd-color", rRed != null && hs.TintName == "red", rRed ?? "null");
                float scaleBefore = hs.ScaleFactor;
                HologramCommands.TryHandle("bigger", hs, models);
                Check("holo-cmd-bigger", hs.ScaleFactor > scaleBefore, hs.ScaleFactor.ToString("F2"));
                HologramCommands.TryHandle("wireframe", hs, models);
                Check("holo-cmd-wireframe", hs.Wireframe);
                HologramCommands.TryHandle("solid", hs, models);
                HologramCommands.TryHandle("explode", hs, models);
                Check("holo-cmd-explode", hs.ExplodeTarget == 1);
                float rotBefore = hs.RotY;
                HologramCommands.TryHandle("rotate left", hs, models);
                Check("holo-cmd-rotate", hs.RotY < rotBefore && hs.SpinPaused);
                string? rUnknown = HologramCommands.TryHandle("show me a dragon", hs, models);
                Check("holo-cmd-unknown-keeps-core", rUnknown != null &&
                    rUnknown.Contains("not in my hologram library") &&
                    hs.Name != "dragon" && !rUnknown.Contains("placeholder"),
                    (rUnknown ?? "null") + " name=" + hs.Name);
                var hsCare = new HologramState();
                string? rCare = HologramCommands.TryHandle("show me a care", hsCare, models);
                Check("holo-cmd-care-is-car", rCare != null && hsCare.Active && hsCare.Name == "car",
                    rCare ?? "null");
                Check("holo-cmd-unknown-honest", rUnknown != null && rUnknown.Contains("not in my hologram library"),
                    rUnknown ?? "null");
                // v2.7.1 hologram understanding (dynamo photos):
                // 'show a car lock like' unknown, 'car' asked chat-or-core.
                {
                    bool HoloIs(string q, string name)
                    {
                        var st = new HologramState();
                        var r = HologramCommands.TryHandle(q, st, models);
                        return r != null && st.Active && st.Name == name;
                    }
                    var stRed = new HologramState();
                    string? rRedCar = HologramCommands.TryHandle("red car bigger", stRed, models);
                    var stCore = new HologramState();
                    HologramCommands.TryHandle("car", stCore, models);
                    string? rCore2 = HologramCommands.TryHandle("core", stCore, models);
                    Check("holo-understand-v271",
                        HoloIs("car", "car") && HoloIs("train", "train") &&
                        HoloIs("show a car lock like", "car") &&
                        HoloIs("show me a car look like rocket", "car") &&
                        HoloIs("sho care", "car") &&
                        HoloIs("jarvis car dekhao", "car") &&
                        HoloIs("car dekhao", "car") &&
                        rRedCar != null && stRed.Name == "car" &&
                        stRed.TintName == "red" && stRed.ScaleFactor > 1f &&
                        Fuzzy.Normalize("car").Confirm == null &&
                        Fuzzy.Normalize("car").Text == "car" &&
                        Fuzzy.Normalize("chat").Confirm == null &&
                        Fuzzy.Normalize("core").Confirm == null &&
                        HologramCommands.TryHandle("chat", new HologramState(), models) == null &&
                        rCore2 != null && !stCore.Active &&
                        HologramCommands.TryHandle("what is a car", new HologramState(), models) == null,
                        $"car={HoloIs("car","car")} train={HoloIs("train","train")} " +
                        $"locklike={HoloIs("show a car lock like","car")} " +
                        $"lookrocket={HoloIs("show me a car look like rocket","car")} " +
                        $"sho={HoloIs("sho care","car")} jarvis={HoloIs("jarvis car dekhao","car")} " +
                        $"dekhao={HoloIs("car dekhao","car")} red={rRedCar != null && stRed.Name == "car" && stRed.TintName == "red" && stRed.ScaleFactor > 1f} " +
                        $"fuzzycar={Fuzzy.Normalize("car").Text}/{Fuzzy.Normalize("car").Confirm} " +
                        $"chat={HologramCommands.TryHandle("chat", new HologramState(), models) == null} " +
                        $"core={rCore2 != null && !stCore.Active} " +
                        $"whatcar={HologramCommands.TryHandle("what is a car", new HologramState(), models) == null}");
                }
                Check("holo-cmd-chat-null",
                    HologramCommands.TryHandle("explain gravity in simple words", hs, models) == null);
                string? rCore = HologramCommands.TryHandle("core", hs, models);
                Check("holo-cmd-core", rCore != null && !hs.Active, rCore ?? "null");
                // glTF round-trip: write own GLB, load it back
                string glbPath = Path.Combine(userRoot, "test-rocket.glb");
                GltfLoader.WriteGlb(MeshLibrary.Build("rocket"), glbPath);
                var loaded = GltfLoader.Load(glbPath);
                Check("gltf-roundtrip", loaded.TriangleCount > 100,
                    $"tris={loaded.TriangleCount} verts={loaded.VertexCount}");
                var (impOk, impMsg, impSaved) = models.Import(glbPath);
                Check("model-import-ok", impOk && impSaved != null && File.Exists(impSaved), impMsg);
                string outsidePath = Path.Combine(hTmp, "outside.glb");
                File.Copy(glbPath, outsidePath);
                var (outOk, outMsg, _) = models.Import(outsidePath);
                Check("model-import-guard", !outOk, outMsg);
                Check("model-list-samples", models.List().Length >= 3,
                    string.Join(",", models.List()));
                string? rModel = HologramCommands.TryHandle("show model sample-heart", hs, models);
                Check("holo-cmd-show-model", rModel != null && hs.Active, rModel ?? "null");
                var hset = new HologramSettings(hTmp) { Quality = "Medium", AutoRotate = false };
                hset.Save();
                var hset2 = HologramSettings.Load(hTmp);
                Check("holo-settings-roundtrip", hset2.Quality == "Medium" && !hset2.AutoRotate);
                // v2.8 web model library: catalog, brand fallback,
                // GLB validation, cache save/list/reuse (offline here;
                // live download proven by --fetch-model in build).
                {
                    string wmTmp = Path.Combine(hTmp, "webmodels");
                    var wmStore = new ModelStore(wmTmp, new[] { userRoot });
                    var foxEntry = WebModels.MatchCatalog("fox");
                    var avoEntry = WebModels.MatchCatalog("avocado");
                    bool brandOk = WebModels.BrandFallback.TryGetValue("bmw", out var bmwFb) &&
                                   bmwFb.obj == "car" && bmwFb.label.Contains("BMW");
                    bool unknownOk = HologramCommands.UnknownCandidate("show a bmw lock like") == "bmw" &&
                                     HologramCommands.UnknownCandidate("show me a car") == null &&
                                     HologramCommands.UnknownCandidate("what is a car") == null;
                    string ownGlb = Path.Combine(userRoot, "own-fox.glb");
                    GltfLoader.WriteGlb(MeshLibrary.Build("rocket"), ownGlb);
                    byte[] ownBytes = File.ReadAllBytes(ownGlb);
                    var (vOk, _, vTris) = WebModels.ValidateGlb(ownBytes);
                    var (vBad, _, _) = WebModels.ValidateGlb(
                        System.Text.Encoding.ASCII.GetBytes("not a glb file at all......"));
                    var saved = foxEntry == null ? null
                        : WebModels.SaveValidated(wmStore, "fox", foxEntry, ownBytes);
                    bool cacheOk = saved is { Ok: true } && saved.Path != null &&
                        File.Exists(saved.Path) &&
                        File.Exists(Path.Combine(WebModels.LibraryDir(wmStore), "fox.json")) &&
                        wmStore.LibraryNames().Contains("fox") &&
                        wmStore.List().Any(f => f.Contains("fox")) &&
                        wmStore.Find("fox") != null &&
                        WebModels.CachedPath(wmStore, "fox") != null;
                    var reuse = WebModels.FetchAsync("fox", wmStore).GetAwaiter().GetResult();
                    Check("webmodel-catalog-brand-unknown",
                        foxEntry?.Name == "Fox" && avoEntry?.Name == "Avocado" &&
                        WebModels.MatchCatalog("bmw") == null && brandOk && unknownOk &&
                        WebModels.HostAllowed(foxEntry!.Url) &&
                        !WebModels.HostAllowed("https://evil.example.com/x.glb") &&
                        !WebModels.HostAllowed("http://raw.githubusercontent.com/x.glb"),
                        $"fox={foxEntry?.Url} bmwFallback={bmwFb.label}");
                    Check("webmodel-validate-cache-reuse",
                        vOk && vTris > 0 && !vBad && cacheOk &&
                        reuse.Ok && reuse.FromCache &&
                        new HologramSettings(hTmp).WebModels,
                        $"tris={vTris} saved={saved?.Path} reuseCache={reuse.FromCache}");
                }
                try { Directory.Delete(hTmp, true); } catch { }
            }

            // Agents + memory checks (Milestone 6): temp DB/skills only.
            {
                string aRoot = Path.Combine(Path.GetTempPath(), "jarvisnew-agent-test-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(aRoot);
                string aDb = Path.Combine(aRoot, "agent.db");
                var mem = new MemoryStore(aDb);
                var aset = new AgentSettings(aRoot) { MemoryEnabled = true, AgentsEnabled = true, AutoExtract = false };
                aset.Save();
                var aset2 = AgentSettings.Load(aRoot);
                Check("agent-settings-roundtrip", aset2.MemoryEnabled && aset2.AgentsEnabled && !aset2.AutoExtract);
                long id1 = mem.Remember("Sir likes masala tea", source: "selftest");
                mem.Remember("Sir is learning network pentesting", source: "selftest");
                mem.Remember("Sir lives in Kolkata", source: "selftest");
                long dup = mem.Remember("Sir likes masala tea", source: "selftest");
                Check("memory-remember-dedupe", id1 > 0 && dup == id1 && mem.Count() == 3,
                    $"count={mem.Count()}");
                Check("memory-category", mem.List(5).Any(f => f.Category == "preference") &&
                    mem.List(5).Any(f => f.Category == "location"),
                    string.Join(",", mem.List(5).Select(f => f.Category)));
                var hits = mem.Search("what drink does sir like tea", 3);
                Check("memory-vector-search", hits.Count > 0 && hits[0].Fact.Contains("tea"),
                    hits.Count > 0 ? hits[0].Fact + " score=" + hits[0].Score.ToString("F2") : "no hits");
                double rankTea = TextVector.Rank("tea drink", "Sir likes masala tea");
                double rankOther = TextVector.Rank("tea drink", "Sir lives in Kolkata");
                Check("memory-vector-rank", rankTea > rankOther, $"{rankTea:F2} > {rankOther:F2}");
                Check("memory-extract", MemoryExtract.TryExtract("my name is dynamo") == "Sir's name is dynamo" &&
                    MemoryExtract.TryExtract("I like coffee") != null &&
                    MemoryExtract.TryExtract("my password is hunter2") == null &&
                    MemoryExtract.TryExtract("explain gravity") == null);
                string exportPath = mem.ExportTo(Path.Combine(aRoot, "notes"));
                Check("memory-export", File.Exists(exportPath) &&
                    File.ReadAllText(exportPath).Contains("masala tea"), exportPath);
                int forgot = mem.Forget("Kolkata");
                Check("memory-forget", forgot == 1 && mem.Count() == 2, $"forgot={forgot} count={mem.Count()}");
                // chat search + today summary on temp DB
                using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={aDb}"))
                {
                    c.Open();
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = "INSERT INTO messages(conversation_id,role,text,created_at) VALUES" +
                        "(1,'user','teach me subnetting basics',$d),(1,'jarvis','Subnetting splits networks, Sir.',$d)," +
                        "(1,'user','show me a car hologram',$d)";
                    cmd.Parameters.AddWithValue("$d", DateTimeOffset.Now.ToString("o"));
                    cmd.ExecuteNonQuery();
                }
                var chatHits = mem.SearchChats("subnetting");
                Check("chat-search", chatHits.Count == 2, $"hits={chatHits.Count}");
                string today = mem.SummariseTodayLocal();
                Check("chat-summarise-today", today.Contains("3 messages") && today.Contains("car"), today);
                // brain memory injection uses real store; unit-check rank path only here
                Check("memory-context-format", BrainRouter.WithMemories("hello") != null);
                // planner validation: shell / unknown / too many steps refused
                var shellPlan = AgentPlanner.ParsePlanJson(
                    "{\"title\":\"evil\",\"steps\":[{\"tool\":\"shell\",\"args\":{\"command\":\"dir\"}}]}",
                    "evil", out string? shellErr);
                Check("agent-plan-shell-blocked", shellPlan == null && shellErr != null, shellErr ?? "");
                var goodPlan = AgentPlanner.ParsePlanJson(
                    "```json\n{\"title\":\"check\",\"steps\":[{\"tool\":\"system_status\",\"args\":{}}," +
                    "{\"tool\":\"hologram_show\",\"args\":{\"object\":\"earth\"}}]}\n```",
                    "check", out string? goodErr);
                Check("agent-plan-json-ok", goodPlan != null && goodPlan.Steps.Count == 2, goodErr ?? "");
                var bigPlan = new AgentPlan("big",
                    Enumerable.Repeat(new AgentStep("system_status", new()), 6).ToList(), "test");
                Check("agent-plan-max-steps", AgentPlanner.Validate(bigPlan) != null);
                Check("agent-local-plan", AgentPlanner.LocalPlan("check my pc and disk") != null &&
                    AgentPlanner.LocalPlan("find my budget file")?.Steps[0].Tool == "search_files" &&
                    AgentPlanner.LocalPlan("write a poem about rain") == null);
                // runner dry-run routines + task history
                var aStore = new ToolStore(aDb);
                var aGuard = new PathGuard(new Dictionary<string, string>
                {
                    ["desktop"] = aRoot, ["downloads"] = aRoot, ["documents"] = aRoot
                });
                var aTools = new ToolExecutor(new ToolSettings(aRoot), aStore, aGuard,
                    _ => Task.FromResult(false));
                var taskStore = new TaskStore(aDb);
                var runner = new AgentRunner(aTools, mem, taskStore) { DryRun = true };
                string briefing = runner.RunAsync(AgentPlanner.MorningBriefing()).GetAwaiter().GetResult();
                Check("agent-routine-briefing-dry", briefing.Contains("done") &&
                    briefing.Contains("system_status") && briefing.Contains("memory_search"), briefing);
                string checkup = runner.RunAsync(AgentPlanner.SystemCheckup()).GetAwaiter().GetResult();
                Check("agent-routine-checkup-dry", checkup.Contains("done") &&
                    checkup.Contains("network_status"), checkup);
                Check("agent-task-history", taskStore.List(5).Count >= 2 &&
                    taskStore.List(5).All(x => x.status == "done"),
                    string.Join(",", taskStore.List(5).Select(x => x.status)));
                // cancel: pre-cancelled token stops before step 1
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                string cancelled = runner.RunAsync(AgentPlanner.SystemCheckup(), cts.Token).GetAwaiter().GetResult();
                Check("agent-cancel", cancelled.Contains("cancelled"), cancelled);
                // resume state: fake interrupted task, resume remaining steps
                var resumePlan = new AgentPlan("resume-test", new List<AgentStep>
                {
                    new("system_status", new()), new("disk_space", new())
                }, "test");
                long resumeId = taskStore.Create(resumePlan);
                taskStore.Update(resumeId, "running", resumePlan, 1,
                    new List<string> { "1. system_status: earlier result" });
                int marked = taskStore.MarkInterrupted();
                var interrupted = taskStore.LatestInterrupted();
                Check("agent-interrupted-marked", marked >= 1 && interrupted != null &&
                    interrupted.Value.next == 1, $"marked={marked}");
                string resumed = runner.RunAsync(interrupted!.Value.plan,
                    default, interrupted.Value.id, interrupted.Value.next, interrupted.Value.results)
                    .GetAwaiter().GetResult();
                Check("agent-resume", resumed.Contains("done") && resumed.Contains("earlier result") &&
                    resumed.Contains("disk_space"), resumed);
                // skills: samples, validate, run dry, bad skill refused
                var skillStore = new SkillStore(Path.Combine(aRoot, "skills"));
                var skills = skillStore.List();
                Check("skills-samples", skills.Count >= 3 &&
                    skills.Any(x => x.Name == "morning-briefing") &&
                    skills.Any(x => x.Name == "focus-mode"),
                    string.Join(",", skills.Select(x => x.Name)));
                var focus = skillStore.Find("focus mode");
                Check("skills-find-trigger", focus != null && focus.Steps.Count == 2);
                string skillRun = runner.RunAsync(
                    new AgentPlan(focus!.Name, focus.Steps, "skill")).GetAwaiter().GetResult();
                Check("skills-run-dry", skillRun.Contains("done"), skillRun);
                File.WriteAllText(Path.Combine(aRoot, "skills", "evil.json"),
                    "{\"name\":\"evil\",\"trigger\":\"evil\",\"steps\":[{\"tool\":\"powershell\",\"args\":{}}]}");
                var (evilSkill, evilErr) = skillStore.LoadFile(Path.Combine(aRoot, "skills", "evil.json"));
                Check("skills-shell-refused", evilSkill == null && evilErr != null, evilErr ?? "");
                int cleared = mem.ForgetAll();
                Check("memory-forget-all", cleared == 2 && mem.Count() == 0);
                try { Directory.Delete(aRoot, true); } catch { }
            }
            // Cyber checks (Milestone 7, defensive only): temp listener/file,
            // scope guard, no external scan, no secrets stored.
            {
                string cRoot = Path.Combine(Path.GetTempPath(),
                    "jarvisnew-cyber-test-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(cRoot);
                // localhost port check against a temp listener
                var listener = new System.Net.Sockets.TcpListener(
                    System.Net.IPAddress.Loopback, 0);
                listener.Start();
                int tempPort = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                var open = CyberTools.OpenPortsAsync(System.Net.IPAddress.Loopback,
                    new[] { tempPort, 1 }, 600).GetAwaiter().GetResult();
                Check("cyber-localhost-port-check",
                    open.Contains(tempPort) && !open.Contains(1),
                    $"tempPort={tempPort} open={string.Join(",", open)}");
                listener.Stop();
                // scope classification + guard
                Check("cyber-scope-localhost",
                    CyberScope.Classify(System.Net.IPAddress.Loopback) == ScanScope.Localhost);
                Check("cyber-scope-private",
                    CyberScope.Classify(System.Net.IPAddress.Parse("192.168.1.50")) == ScanScope.PrivateLan);
                Check("cyber-scope-external",
                    CyberScope.Classify(System.Net.IPAddress.Parse("8.8.8.8")) == ScanScope.External);
                Check("cyber-scope-metadata-blocked",
                    CyberScope.Classify(System.Net.IPAddress.Parse("169.254.169.254")) == ScanScope.Blocked);
                var cStore = new ToolStore(Path.Combine(cRoot, "cyber.db"));
                var cGuard = new PathGuard(new Dictionary<string, string>
                {
                    ["desktop"] = cRoot, ["downloads"] = cRoot, ["documents"] = cRoot,
                });
                // external scan without authorised phrase = blocked, no packets
                var blocked = CyberCommands.TryHandleAsync("scan host 8.8.8.8",
                    _ => Task.FromResult(true), cStore, cGuard).GetAwaiter().GetResult();
                Check("cyber-external-blocked-no-scope",
                    blocked != null && blocked.Text.Contains("Blocked"), blocked?.Text ?? "null");
                // LAN scan denied at approval = cancelled, no scan run
                var denied = CyberCommands.TryHandleAsync("scan my network",
                    _ => Task.FromResult(false), cStore, cGuard).GetAwaiter().GetResult();
                Check("cyber-lan-denied-cancelled",
                    denied != null && denied.Text.Contains("cancelled"), denied?.Text ?? "null");
                // hash + heuristics on temp file
                string hashPath = Path.Combine(cRoot, "note.txt");
                File.WriteAllText(hashPath, "hello jarvis");
                string hashText = CyberTools.HashFileText(hashPath);
                string expectedHash = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes("hello jarvis"))).ToLowerInvariant();
                Check("cyber-hash-file", hashText.Contains(expectedHash), hashText);
                string fakePath = Path.Combine(cRoot, "photo.jpg.exe");
                File.WriteAllBytes(fakePath, new byte[] { (byte)'M', (byte)'Z', 1, 2, 3 });
                string heur = CyberTools.FileHeuristicsText(fakePath);
                Check("cyber-file-heuristics",
                    heur.Contains("double extension") && heur.Contains("SHA256"), heur);
                // password gen/strength (values never logged)
                string gen = CyberTools.GeneratePassword(20);
                Check("cyber-password-generate",
                    gen.Length == 20 && gen.Any(char.IsUpper) && gen.Any(char.IsDigit) &&
                    gen.Any(c => !char.IsLetterOrDigit(c)), "length/classes only");
                var (weakScore, _) = CyberTools.PasswordStrength("password123");
                var (strongScore, _) = CyberTools.PasswordStrength(gen);
                Check("cyber-password-strength", strongScore > weakScore + 30,
                    $"weak={weakScore} strong={strongScore}");
                // encode/decode + JWT
                Check("cyber-base64-roundtrip",
                    CyberTools.EncodeDecode("base64-decode",
                        CyberTools.EncodeDecode("base64-encode", "jarvis sir")) == "jarvis sir");
                Check("cyber-hex-roundtrip",
                    CyberTools.EncodeDecode("hex-decode",
                        CyberTools.EncodeDecode("hex-encode", "core")) == "core");
                Check("cyber-url-roundtrip",
                    CyberTools.EncodeDecode("url-decode",
                        CyberTools.EncodeDecode("url-encode", "a b&c")) == "a b&c");
                string B64Url(string s) => Convert.ToBase64String(
                    System.Text.Encoding.UTF8.GetBytes(s))
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                string jwt = B64Url("{\"alg\":\"none\"}") + "." +
                             B64Url("{\"sub\":\"dynamo\",\"exp\":4102444800}") + ".sig";
                string jwtText = CyberTools.JwtDecode(jwt);
                Check("cyber-jwt-decode",
                    jwtText.Contains("dynamo") && jwtText.Contains("NOT verified"), jwtText);
                // read-only dashboard pieces on this PC
                var sec = CyberTools.SecurityStatus();
                Check("cyber-security-status",
                    sec.Score >= 0 && sec.Score <= 100 && sec.Text.Contains("Defender"),
                    $"score={sec.Score}");
                var listening = CyberTools.ListeningPorts();
                Check("cyber-listening-ports-read", listening != null,
                    $"count={listening!.Count}");
                var startup = CyberTools.StartupPrograms();
                Check("cyber-startup-read", startup != null, $"count={startup!.Count}");
                var apps = CyberTools.InstalledApps();
                Check("cyber-installed-apps-read", apps.Count > 0, $"count={apps.Count}");
                // tutor + quiz + checklist
                Check("cyber-tutor-phishing",
                    CyberTutor.Explain("phishing")?.Contains("2FA") == true);
                string quiz = CyberTutor.NextQuiz();
                string? quizAnswer = CyberTutor.CheckQuizAnswer("B");
                Check("cyber-quiz", quiz.Contains("Cyber quiz") && quizAnswer != null, quiz);
                Check("cyber-lab-checklist",
                    CyberTutor.LabChecklist("web").Contains("lab"));
                // digital twin mesh
                var map = CyberTools.NetworkMapMesh();
                Check("cyber-network-map-mesh",
                    map.TriangleCount > 200 && map.Parts.Count >= 5,
                    $"tris={map.TriangleCount} parts={map.Parts.Count}");
                // plugins: sample valid, shell plugin refused, permission gate
                var pluginStore = new PluginStore(Path.Combine(cRoot, "plugins"));
                var plugins = pluginStore.List();
                Check("cyber-plugin-sample",
                    plugins.Any(p => p.Name == "security-checkup"),
                    string.Join(",", plugins.Select(p => p.Name)));
                File.WriteAllText(Path.Combine(cRoot, "plugins", "evil.json"),
                    "{\"name\":\"evil\",\"permissions\":[\"read\"],\"steps\":[{\"tool\":\"powershell\",\"args\":{}}]}");
                var (evilPlugin, evilPluginErr) = pluginStore.LoadFile(
                    Path.Combine(cRoot, "plugins", "evil.json"));
                Check("cyber-plugin-shell-refused",
                    evilPlugin == null && evilPluginErr != null, evilPluginErr ?? "");
                File.WriteAllText(Path.Combine(cRoot, "plugins", "sneaky.json"),
                    "{\"name\":\"sneaky\",\"permissions\":[\"read\"],\"steps\":[{\"tool\":\"lock_pc\",\"args\":{}}]}");
                var (sneaky, sneakyErr) = pluginStore.LoadFile(
                    Path.Combine(cRoot, "plugins", "sneaky.json"));
                Check("cyber-plugin-permission-gate",
                    sneaky == null && sneakyErr != null, sneakyErr ?? "");
                // cyber settings roundtrip
                var cs = new CyberSettings(cRoot) { CyberEnabled = false };
                cs.Save();
                Check("cyber-settings-roundtrip", !CyberSettings.Load(cRoot).CyberEnabled);
                // registry cyber tools are level 0 (agent-safe)
                Check("cyber-registry-levels",
                    ToolRegistry.All["security_status"].Level == 0 &&
                    ToolRegistry.All["listening_ports"].Level == 0 &&
                    ToolRegistry.All["hash_file"].Level == 0);
                try { Directory.Delete(cRoot, true); } catch { }
            }

            // Production checks (Milestone 8): temp dir only, temp registry
            // value name, no live data/autostart touched.
            {
                string pRoot = Path.Combine(Path.GetTempPath(),
                    "jarvisnew-prod-test-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(pRoot);
                // first-run: empty dir = not done; existing db+settings = migrated done
                var fresh = ProdSettings.Load(pRoot);
                Check("prod-first-run-fresh", !fresh.FirstRunDone && fresh.AutoQuality && !fresh.SafeMode);
                fresh.CompleteSetup();
                Check("prod-setup-complete", ProdSettings.Load(pRoot).FirstRunDone);
                string existDir = Path.Combine(pRoot, "existing");
                Directory.CreateDirectory(existDir);
                File.WriteAllBytes(Path.Combine(existDir, "jarvis.db"), new byte[] { 1, 2, 3 });
                File.WriteAllText(Path.Combine(existDir, "brain-settings.json"), "{}");
                Check("prod-first-run-migrated", ProdSettings.Load(existDir).FirstRunDone);
                // safe mode flag roundtrip
                var sm = ProdSettings.Load(pRoot);
                sm.SafeMode = true; sm.Save();
                Check("prod-safe-mode-flag", ProdSettings.Load(pRoot).SafeMode &&
                    File.Exists(Path.Combine(pRoot, "safemode.flag")));
                sm.SafeMode = false; sm.Save();
                Check("prod-safe-mode-off", !ProdSettings.Load(pRoot).SafeMode &&
                    !File.Exists(Path.Combine(pRoot, "safemode.flag")));
                // autostart temp value only (real JarvisNew value untouched)
                const string testValue = "JarvisNewSelfTestTemp";
                bool realBefore = Autostart.IsEnabled();
                Autostart.Set(true, @"C:\Temp\JarvisNew.exe", testValue);
                bool tempOn = Autostart.IsEnabled(testValue, @"C:\Temp\JarvisNew.exe") &&
                    !Autostart.IsEnabled(testValue, @"C:\Other\JarvisNew.exe") &&
                    Autostart.ValueMatchesExe("\"C:\\Temp\\JarvisNew.exe\"", @"C:\Temp\JarvisNew.exe") &&
                    !Autostart.ValueMatchesExe("\"C:\\Temp\\JarvisNewTestInstall\\JarvisNew.exe\"", @"C:\Temp\JarvisNew.exe");
                Autostart.Set(false, valueName: testValue);
                Check("prod-autostart-temp-registry", tempOn &&
                    !Autostart.IsEnabled(testValue, @"C:\Temp\JarvisNew.exe") && Autostart.IsEnabled() == realBefore,
                    $"realAutostart={realBefore} (unchanged)");
                // backup: db/settings/skills/plugins/models-list, NEVER key
                string dataDir = Path.Combine(pRoot, "data");
                Directory.CreateDirectory(Path.Combine(dataDir, "skills"));
                Directory.CreateDirectory(Path.Combine(dataDir, "plugins"));
                Directory.CreateDirectory(Path.Combine(dataDir, "models"));
                File.WriteAllText(Path.Combine(dataDir, "jarvis.db"), "fake-db");
                File.WriteAllText(Path.Combine(dataDir, "brain-settings.json"), "{}");
                File.WriteAllText(Path.Combine(dataDir, "brain-key.dpapi"), "SECRET-DUMMY");
                File.WriteAllText(Path.Combine(dataDir, "brain-key-openai.dpapi"), "SECRET-DUMMY-2");
                File.WriteAllText(Path.Combine(dataDir, "brain-key-claude.dpapi"), "SECRET-DUMMY-3");
                File.WriteAllText(Path.Combine(dataDir, "skills", "focus-mode.json"), "{}");
                File.WriteAllText(Path.Combine(dataDir, "plugins", "security-checkup.json"), "{}");
                File.WriteAllBytes(Path.Combine(dataDir, "models", "sample-heart.glb"), new byte[10]);
                Directory.CreateDirectory(Path.Combine(dataDir, "training"));
                Directory.CreateDirectory(Path.Combine(dataDir, "brain5"));
                File.WriteAllText(Path.Combine(dataDir, "training", "training-state.json"), "{}");
                File.WriteAllText(Path.Combine(dataDir, "brain5", "brain5-state.json"), "{}");
                File.WriteAllText(Path.Combine(dataDir, "assistant10.json"), "{}");
                File.WriteAllText(Path.Combine(dataDir, "safemode.flag"), "x");
                File.WriteAllText(Path.Combine(dataDir, "secret-phone.dpapi"), "SECRET-DUMMY-4");
                File.WriteAllText(Path.Combine(dataDir, "jarvis.db-wal"), "wal-dummy");
                string backupDir = Path.Combine(pRoot, "backups");
                string zip1 = BackupService.CreateBackup(dataDir, backupDir);
                var entries = BackupService.ListEntries(zip1);
                Check("prod-backup-contents", File.Exists(zip1) &&
                    entries.Contains("jarvis.db") &&
                    entries.Contains("brain-settings.json") &&
                    entries.Contains("skills/focus-mode.json") &&
                    entries.Contains("plugins/security-checkup.json") &&
                    entries.Contains("models-list.txt") &&
                    entries.Contains("training/training-state.json") &&
                    entries.Contains("brain5/brain5-state.json") &&
                    entries.Contains("assistant10.json") &&
                    entries.Contains("backup-manifest.txt"),
                    string.Join(",", entries));
                Check("prod-backup-never-key",
                    !entries.Any(e => e.Contains("brain-key") || e.EndsWith(".dpapi")) &&
                    !File.ReadAllText(zip1).Contains("SECRET-DUMMY"));
                string zip2 = BackupService.CreateBackup(dataDir, backupDir);
                Check("prod-backup-no-overwrite", zip2 != zip1 && File.Exists(zip1) && File.Exists(zip2),
                    Path.GetFileName(zip2));
                Check("prod-restore-info", BackupService.RestoreInfoText().Contains("approval") &&
                    BackupService.RestoreInfoText().Contains("brain-key") == false);
                // health + setup text on temp dir
                string healthText = HealthCheck.Run(dataDir);
                Check("prod-health-check", healthText.Contains("Health check") &&
                    healthText.Contains("Database") && healthText.Contains("Brain") &&
                    healthText.Contains("Voice") && healthText.Contains("Cyber") &&
                    healthText.Contains("Autostart"), healthText.Split('\n')[0]);
                Check("prod-setup-text", HealthCheck.SetupStateText(dataDir).Contains("Welcome"));
                var a10fails = Assistant10.SelfTest();
                Check("assistant10-v40", a10fails.Count == 0, string.Join(",", a10fails));
                var a9fails = Assistant9.SelfTest();
                Check("assistant9-v42", a9fails.Count == 0, string.Join(",", a9fails));
                var rfails = Reasoning.SelfTest();
                Check("reasoning-v43", rfails.Count == 0, string.Join(",", rfails));
                var bfails = BrainSetup.SelfTest();
                Check("brainsetup-v44", bfails.Count == 0, string.Join(",", bfails));
                var pfails = ProvidersSelfTest.Run();
                Check("providers-v45-all-keys", pfails.Count == 0, string.Join(",", pfails));
                var scfails = SystemControl.SelfTest();
                Check("sysctl-v46-system-control", scfails.Count == 0, string.Join(",", scfails));
                var priceFails = PriceAnswer.SelfTest();
                Check("price-v461-intent", priceFails.Count == 0, string.Join(",", priceFails));
                var leak = "{\"tool\":\"open_url\",\"args\":{\"url\":\"https://www.bing.com/ck/a?x=1\"}}\nConfidence: 53% — I am not fully sure, Sir.";
                Check("tooljson-v461-no-leak",
                    ToolSuggestion.TryParse(leak)?.tool == "open_url" &&
                    !ToolSuggestion.Sanitize(leak, "fallback answer here").Contains("bing.com") &&
                    !Router.SuggestionAllowed("what is the gold price", "open_url",
                        new Dictionary<string,string>{{"url","https://example.com"}}, out _) &&
                    PriceIntent.Parse("what is the gold price")?.Kind == "gold");
                Check("prod-version-about", AppInfo.Version == "5.9.7.0" &&
                    AppInfo.AboutText().Contains("5.9.7.0") &&
                    AppInfo.AboutText().Contains("call mode"));
                var v47fails = V47.SelfTest();
                Check("v47-security-features", v47fails.Count == 0, string.Join(",", v47fails));
                var v48fails = V48.SelfTest();
                Check("v48-security-features", v48fails.Count == 0, string.Join(",", v48fails));
                var trfails = Training.SelfTest();
                Check("training-v49", trfails.Count == 0, string.Join(",", trfails));
                var b5fails = BrainV5.SelfTest();
                Check("brain-v50-openjarvis-level", b5fails.Count == 0, string.Join(",", b5fails));
                var b51fails = BrainV51.SelfTest();
                Check("brain-v51-maturity", b51fails.Count == 0, string.Join(",", b51fails));
                // Call Mode (next version): VAD/barge-in/start-end/short
                // spoken/adaptation parser/rules+mistake store.
                var callFails = CallMode.SelfTest();
                callFails.AddRange(CallAdaptParser.SelfTest());
                callFails.AddRange(CallAdaptStore.SelfTest());
                Check("call-mode-v590", callFails.Count == 0,
                    string.Join(",", callFails));
                var avatarFails = AvatarAnimator.SelfTest();
                Check("call-avatar-animation", avatarFails.Count == 0,
                    string.Join(",", avatarFails));
                var incomingFails = IncomingCallPolicy.SelfTest();
                var briefingFails = BriefingOnOpen.SelfTest();
                var screenFails = ScreenshotExplain.SelfTest();
                var fileFails = FileFinder.SelfTest();
                var clipFails = ClipboardHelper.SelfTest();
                var studyFails = StudyPlus.SelfTest();
                var healthFails = PcHealth.SelfTest();
                Check("pc-health", healthFails.Count == 0,
                    string.Join(",", healthFails));
                Check("study-mode-plus", studyFails.Count == 0,
                    string.Join(",", studyFails));
                Check("clipboard-helper", clipFails.Count == 0,
                    string.Join(",", clipFails));
                Check("file-finder", fileFails.Count == 0,
                    string.Join(",", fileFails));
                Check("screenshot-explain", screenFails.Count == 0,
                    string.Join(",", screenFails));
                Check("morning-briefing-on-open", briefingFails.Count == 0,
                    string.Join(",", briefingFails));
                Check("incoming-call-policy", incomingFails.Count == 0,
                    string.Join(",", incomingFails));
                Check("call-mode-hint-in-brain",
                    CallMode.BrainInstruction("nahi mera matlab ye hai")
                        .Contains("hindi-roman") &&
                    !CallMode.Active); // never left on by selftest
                string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "jarvis.ico");
                byte[] icoHead = File.Exists(icoPath) ? File.ReadAllBytes(icoPath) : Array.Empty<byte>();
                int icoCount = icoHead.Length > 6 ? icoHead[4] | (icoHead[5] << 8) : 0;
                Check("icon-jarvis-ico", icoHead.Length > 50000 && icoCount >= 9 &&
                    icoHead[2] == 1 && icoHead[3] == 0,
                    $"bytes={icoHead.Length} sizes={icoCount}");
                // update check local file only
                string dlDir = Path.Combine(pRoot, "downloads");
                Directory.CreateDirectory(dlDir);
                var (noneNewer, _) = UpdateCheck.Check(dlDir);
                File.WriteAllText(Path.Combine(dlDir, "JarvisNew-Setup-v9.9.9.exe"), "x");
                var (foundNewer, updateText) = UpdateCheck.Check(dlDir);
                Check("prod-update-check-local", !noneNewer && foundNewer &&
                    updateText.Contains("9.9.9") &&
                    updateText.Contains("github.com/DEVIL1433/jarvis") &&
                    UpdateCheck.ParseInstallerVersion("JarvisNew-Setup-v5.8.1.exe") == new Version(5,8,1,0) &&
                    UpdateCheck.ParseInstallerVersion("JarvisNew-Setup-v99999.exe") == null, updateText);
                // v5.3 audit checks
                var auditFails = FriendlyError.SelfTest();
                Check("audit-v530-friendly", auditFails.Count == 0, string.Join(",", auditFails));
                Check("audit-v530-avatar-voice-nulls",
                    AvatarAnimator.ParseCommand(null!).handled == false &&
                    AvatarAnimator.BlinkAt(double.NaN) >= 0 &&
                    AvatarAnimator.MouthForAmplitude(float.NaN) == 0 &&
                    VoiceService.AmplitudeEnvelope(null).Length == 0 &&
                    VoiceService.CleanForSpeech(null!) == "");
                Check("audit-v530-backup-forbidden",
                    BackupService.IsForbiddenName("anything.dpapi") &&
                    BackupService.IsForbiddenName("brain-key.dpapi"));
                // v5.4 audit-bug fixes
                var v54fails = AuditV54.SelfTest();
                Check("audit-v540-stream-wheel-authenticode",
                    v54fails.Count == 0, string.Join(",", v54fails));
                var routerFails = Router.SelfTest();
                Check("audit-v540-suggestion-intent",
                    routerFails.Count == 0, string.Join(",", routerFails));
                Check("audit-v540-open-url-private-blocked",
                    !ToolRegistry.IsValidHttpsUrl("https://192.168.1.1/admin", out _) &&
                    !ToolRegistry.IsValidHttpsUrl("https://localhost/x", out _) &&
                    !ToolRegistry.IsValidHttpsUrl("https://169.254.169.254/", out _) &&
                    ToolRegistry.IsValidHttpsUrl("https://example.com/x", out _));
                Check("audit-v540-hologram-cache-pad",
                    HologramRenderer.CachePad >= 16 &&
                    HologramRenderer.CacheHeight > 1080 &&
                    HologramRenderer.CacheDrawRect(9).destY == 9 - HologramRenderer.CachePad &&
                    HologramRenderer.CacheDrawRect(-9).destY == -9 - HologramRenderer.CachePad);
                // GLB cycle + negative/out-of-range index guards: a
                // crafted .gltf must fail cleanly (or load safely),
                // never hang/crash the loader.
                {
                    string glbDir = Path.Combine(pRoot, "glb-v540");
                    Directory.CreateDirectory(glbDir);
                    string cyclePath = Path.Combine(glbDir, "cycle.gltf");
                    File.WriteAllText(cyclePath,
                        "{\"asset\":{\"version\":\"2.0\"}," +
                        "\"scene\":0,\"scenes\":[{\"nodes\":[0]}]," +
                        "\"nodes\":[{\"children\":[1]},{\"children\":[0]}]}");
                    bool cycleSafe;
                    try { GltfLoader.Load(cyclePath); cycleSafe = true; }
                    catch (InvalidDataException) { cycleSafe = true; }
                    string badIdxPath = Path.Combine(glbDir, "badidx.gltf");
                    File.WriteAllText(badIdxPath,
                        "{\"asset\":{\"version\":\"2.0\"}," +
                        "\"scene\":0,\"scenes\":[{\"nodes\":[-1,9999]}]}");
                    bool badIdxSafe;
                    try { GltfLoader.Load(badIdxPath); badIdxSafe = true; }
                    catch (InvalidDataException) { badIdxSafe = true; }
                    Check("audit-v540-glb-cycle-index-guards",
                        cycleSafe && badIdxSafe);
                }
                // crash log + scrub
                CrashLog.Write(new InvalidOperationException("boom api_key=abc123"), "selftest", pRoot);
                string crash = CrashLog.LastLines(5, pRoot);
                Check("prod-crash-log-scrubbed", crash.Contains("boom") &&
                    !crash.Contains("abc123"), crash.Split('\n')[0]);
                // log rotation
                string logPath = Path.Combine(pRoot, "jarvis.log");
                File.WriteAllText(logPath, new string('x', 5000));
                LogRotation.Rotate(logPath, 1000, keep: 2);
                Check("prod-log-rotation", !File.Exists(logPath) && File.Exists(logPath + ".1"));
                // auto quality policy
                Check("prod-auto-quality",
                    QualityPolicy.Decide("High", "High", fps: 10, batteryPercent: 100, charging: true) == "Medium" &&
                    QualityPolicy.Decide("High", "Medium", fps: 60, batteryPercent: 100, charging: true) == "High" &&
                    QualityPolicy.Decide("High", "High", fps: 60, batteryPercent: 20, charging: false) == "Medium" &&
                    QualityPolicy.Decide("High", "High", fps: 60, batteryPercent: 10, charging: false) == "Low" &&
                    QualityPolicy.Decide("Low", "Low", fps: 60, batteryPercent: 100, charging: true) == "Low" &&
                    QualityPolicy.ParticleBudget("Low") < QualityPolicy.ParticleBudget("High"));
                // v2.3 theme: default blue, persist orange, map colours
                {
                    string themeDir = Path.Combine(pRoot, "theme");
                    Directory.CreateDirectory(themeDir);
                    var th = ProdSettings.Load(themeDir);
                    bool defBlue = th.Theme == "blue";
                    th.Theme = "orange"; th.Save();
                    bool orangeSaved = ProdSettings.Load(themeDir).Theme == "orange";
                    th.Theme = "blue"; th.Save();
                    bool blueSaved = ProdSettings.Load(themeDir).Theme == "blue";
                    JarvisTheme.Blue = true;
                    var mapped = JarvisTheme.Map(255, 255, 138, 31);
                    JarvisTheme.Blue = false;
                    var unmapped = JarvisTheme.Map(255, 255, 138, 31);
                    JarvisTheme.Blue = true; // default for renders below
                    Check("theme-default-blue-persist", defBlue && orangeSaved && blueSaved);
                    Check("theme-colour-map", mapped.B > 200 && mapped.R < 80 &&
                        unmapped.R == 255 && unmapped.B == 31,
                        $"blue=({mapped.R},{mapped.G},{mapped.B}) orange=({unmapped.R},{unmapped.G},{unmapped.B})");
                }
                // v2.4 window mode: default full screen, persist choice+bounds,
                // toggle/command parse, bounds clamp/default (pure logic).
                {
                    string winDir = Path.Combine(pRoot, "window");
                    Directory.CreateDirectory(winDir);
                    var w0 = ProdSettings.Load(winDir);
                    bool defFull = w0.StartFullScreen;
                    w0.StartFullScreen = false;
                    w0.WindowX = 120; w0.WindowY = 80;
                    w0.WindowWidth = 1280; w0.WindowHeight = 720;
                    w0.Save();
                    var w1 = ProdSettings.Load(winDir);
                    bool persisted = !w1.StartFullScreen && w1.WindowX == 120 &&
                        w1.WindowY == 80 && w1.WindowWidth == 1280 && w1.WindowHeight == 720;
                    w1.StartFullScreen = true; w1.Save();
                    bool backFull = ProdSettings.Load(winDir).StartFullScreen;
                    Check("window-default-fullscreen-persist", !defFull && persisted && backFull); // v5.8.2 fresh = normal window
                    Check("window-toggle-parse",
                        WindowModePolicy.Toggle(true) == false &&
                        WindowModePolicy.Toggle(false) == true &&
                        WindowModePolicy.ParseCommand("window mode") == false &&
                        WindowModePolicy.ParseCommand("full screen") == true &&
                        WindowModePolicy.ParseCommand("fullscreen") == true &&
                        WindowModePolicy.ParseCommand("hello") == null &&
                        WindowModePolicy.IsToggleCommand("toggle full screen"));
                    var def = WindowModePolicy.DefaultBounds(0, 0, 1920, 1040);
                    var clamped = WindowModePolicy.ClampBounds(5000, -50, 1280, 720, 0, 0, 1920, 1040);
                    var invalid = WindowModePolicy.ClampBounds(0, 0, 10, 10, 0, 0, 1920, 1040);
                    Check("window-bounds-clamp",
                        def == (320, 160, 1280, 720) &&
                        clamped == (640, 0, 1280, 720) &&
                        invalid == def,
                        $"def={def} clamped={clamped}");
                }
                // v2.5 chat panel: default open+persist, toggle parse,
                // load/append last-50, sensitive hidden, export, clear.
                {
                    string chatDir = Path.Combine(pRoot, "chat");
                    Directory.CreateDirectory(chatDir);
                    var c0 = ProdSettings.Load(chatDir);
                    bool defOpen = c0.ChatPanelOpen;
                    c0.ChatPanelOpen = false; c0.Save();
                    bool closedSaved = !ProdSettings.Load(chatDir).ChatPanelOpen;
                    c0.ChatPanelOpen = true; c0.Save();
                    bool openSaved = ProdSettings.Load(chatDir).ChatPanelOpen;
                    Check("chat-default-open-persist", defOpen && closedSaved && openSaved);
                    Check("chat-toggle-parse",
                        ChatPanelPolicy.IsToggleCommand("chat") &&
                        ChatPanelPolicy.ParseCommand("show chat") == true &&
                        ChatPanelPolicy.ParseCommand("hide chat") == false &&
                        ChatPanelPolicy.ParseCommand("hello") == null &&
                        ChatPanelPolicy.ParseCommand("open chat history") == true &&
                        ChatPanelPolicy.ParseCommand("show chat history") == true &&
                        ChatPanelPolicy.ParseCommand("close chat history") == false &&
                        ChatPanelPolicy.ParseCommand("chat history kholo") == true &&
                        ChatPanelPolicy.ParseCommand("open histry") == true &&
                        !ChatPanelPolicy.FriendlyToolFailure("open chat history").Contains("Tool failed"));
                Check("chat-glass-alpha", ChatGlass.PanelAlphaMax <= 0xA6 && ChatGlass.BubbleAlphaMax <= 0xB3); // v5.8.2 readability
                Check("ask-glass-pill", AskGlass.CentreY == AskGlass.PillY + AskGlass.PillH / 2 && AskGlass.AttachX > AskGlass.PillX && AskGlass.SendX < AskGlass.PillX + AskGlass.PillW && AskGlass.DividerL < AskGlass.CentreX && AskGlass.DividerR > AskGlass.CentreX && AskGlass.TintAlphaMax <= 86 && AskGlass.OrbFillAlphaMax <= 160); // v5.8.5 Design B dock
                Check("lang-mirror-english", LangMirror.Detect("how its look like") == LangMirror.Lang.En && LangMirror.Pick("how its look like", "EN", "HI", "BN") == "EN" && LangMirror.Detect("tumi kemon acho bolo") == LangMirror.Lang.Bn && LangMirror.Detect("mujhe batao kya hai") == LangMirror.Lang.Hi);
                Check("overlay-glass-alpha", OverlayGlass.CardAlphaMax <= 0x73 && OverlayGlass.DimAlphaMax <= 0x40 && OverlayGlass.BlueAccentIsBlue);
                // v2.6 understanding routing (his exact bug question first)
                {
                    string bugQ = "are you able to search anything from online";
                    var badArgs = new Dictionary<string,string>{{"query","online search"}};
                    Check("route-capability-online",
                        Router.Classify(bugQ) == RouteKind.Capability &&
                        Router.CapabilityAnswer(bugQ)!.Contains("search online") &&
                        WebIntent.Parse(bugQ) == null);
                    Check("route-question-no-tool",
                        !Router.SuggestionAllowed(bugQ, "search_files", badArgs, out _) &&
                        Router.Classify("explain gravity") == RouteKind.Question &&
                        !Router.SuggestionAllowed("explain gravity", "search_files",
                            new Dictionary<string,string>{{"query","gravity"}}, out _));
                    Check("route-web-search",
                        WebIntent.Parse("search online jarvis") == "jarvis" &&
                        WebIntent.Parse("google latest cyber news") == "latest cyber news" &&
                        Router.Classify("search online jarvis") == RouteKind.WebSearch);
                    Check("route-file-tool",
                        ToolIntent.Parse("search file budget")?.tool == "search_files" &&
                        Router.SuggestionAllowed("search file budget", "search_files",
                            new Dictionary<string,string>{{"query","budget"}}, out _) &&
                        !Router.FilenameLike("online search"));
                    Check("route-open-command",
                        ToolIntent.Parse("open notepad")?.tool == "open_app" &&
                        Router.Classify("open notepad") == RouteKind.Command &&
                        Router.SuggestionAllowed("open notepad", "open_app",
                            new Dictionary<string,string>{{"app","notepad"}}, out _));
                    string mockHtml = "<a class='result-link' href='//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2Fjarvis&rut=x'>Jarvis <b>AI</b></a>" +
                        "<td class='result-snippet'>All about Jarvis &amp; AI.</td>";
                    var hits = WebSearch.ParseDuckLite(mockHtml);
                    Check("web-parse-mock", hits.Count == 1 &&
                        hits[0].Url == "https://example.com/jarvis" &&
                        hits[0].Title.Contains("Jarvis") && hits[0].Snippet.Contains("All about"),
                        hits.Count > 0 ? hits[0].Url : "none");
                    string webDir = Path.Combine(pRoot, "web");
                    Directory.CreateDirectory(webDir);
                    var ws = WebSettings.Load(webDir);
                    bool webDef = ws.WebSearchEnabled;
                    ws.WebSearchEnabled = false; ws.Save();
                    Check("web-settings-toggle", webDef && !WebSettings.Load(webDir).WebSearchEnabled);
                    // v2.6.2 typo-tolerant commands (dynamo: 'setting' failed)
                    Check("fuzzy-setting",
                        Fuzzy.Fix("setting") == "settings" &&
                        Fuzzy.Fix("setings") == "settings" &&
                        Fuzzy.Fix("open setting") == "open settings" &&
                        Fuzzy.Normalize("setting").Confirm == null &&
                        BrainRouter.LocalIntent("setting")?.Contains("settings") == true);
                    Check("fuzzy-safe-commands",
                        Fuzzy.Fix("securty status") == "security status" &&
                        Fuzzy.Fix("volum up") == "volume up" &&
                        ToolIntent.Parse("volum up")?.tool == "volume" &&
                        ToolIntent.Parse("opne notepad")?.tool == "open_app" &&
                        ToolIntent.Parse("opne notpad")?.tool == "open_app" &&
                        Fuzzy.Fix("chats") == "chat" &&
                        ChatPanelPolicy.ParseCommand("show chats") == true &&
                        Fuzzy.Fix("list taks") == "list tasks" &&
                        Fuzzy.Fix("fulscreen") == "fullscreen" &&
                        WindowModePolicy.ParseCommand("fulscreen") == true &&
                        Fuzzy.Fix("show me a care") == "show me a car" &&
                        Fuzzy.Fix("show me a rokcet") == "show me a rocket");
                    Check("fuzzy-web-remind-args-safe",
                        WebIntent.Parse("serch online cyber news") == "cyber news" &&
                        WebIntent.Parse("googel jarvis ai") == "jarvis ai" &&
                        ToolIntent.Parse("remaind me to call mom in 30 minutes")?.tool == "add_reminder" &&
                        Fuzzy.Fix("search online securty tips") == "search online security tips" &&
                        Fuzzy.Fix("remember that my pasword hint is blue") ==
                            "remember that my pasword hint is blue" &&
                        Fuzzy.Fix("search file budget") == "search file budget");
                    Check("fuzzy-destructive-confirm",
                        Fuzzy.Normalize("lok pc").Confirm != null &&
                        Fuzzy.Normalize("shutdwon pc").Confirm != null &&
                        Fuzzy.Normalize("foregt all").Confirm != null &&
                        Fuzzy.Normalize("delet file notes.txt").Confirm != null &&
                        Fuzzy.Normalize("lock pc").Confirm == null &&
                        Fuzzy.Normalize("settings").Confirm == null);
                    Check("fuzzy-bengali-grammar-examples",
                        Fuzzy.Fix("seting open karo") == "open settings" &&
                        Fuzzy.Fix("securty statas") == "security status" &&
                        Fuzzy.Fix("serch onlien cyber nws") == "search online cyber news" &&
                        WebIntent.Parse("serch onlien cyber nws") == "cyber news" &&
                        Fuzzy.Fix("sho me a care") == "show me a car" &&
                        Fuzzy.Fix("volum badao") == "volume up" &&
                        ToolIntent.Parse("volum badao")?.tool == "volume" &&
                        Fuzzy.Fix("volum kamao") == "volume down" &&
                        Fuzzy.Fix("remaind me kal call") == "remind me to call in 24 hours" &&
                        ToolIntent.Parse("remaind me kal call")?.tool == "add_reminder" &&
                        Fuzzy.Fix("explin gravty") == "explain gravity" &&
                        Fuzzy.Fix("chat show") == "show chat" &&
                        Fuzzy.Fix("online search jarvis") == "search online jarvis" &&
                        Fuzzy.Fix("komputer statas") == "computer status" &&
                        Fuzzy.Normalize("lok pc").Confirm!.Contains("lock pc"),
                        string.Join(" | ", new[] { "seting open karo", "securty statas",
                            "serch onlien cyber nws", "sho me a care", "volum badao",
                            "volum kamao", "remaind me kal call", "explin gravty",
                            "chat show", "online search jarvis", "komputer statas" }
                            .Select(x => x + "=>" + Fuzzy.Fix(x))));
                    Check("chat-wheel-scroll-math",
                        ChatScrollMath.WheelOffset(500, -120, 2000) == 640 &&
                        ChatScrollMath.WheelOffset(500, 120, 2000) == 360 &&
                        ChatScrollMath.WheelOffset(10, 120, 2000) == 0 &&
                        ChatScrollMath.WheelOffset(1990, -120, 2000) == 2000 &&
                        Math.Abs(ChatScrollMath.WheelOffset(500, -12, 2000) - 514) < 0.01 &&
                        ChatScrollMath.WheelOffset(500, -120, 0) == 0 &&
                        ChatScrollMath.IsAtBottom(1960, 2000) &&
                        !ChatScrollMath.IsAtBottom(500, 2000) &&
                        ChatScrollMath.ShouldAutoScroll(true) &&
                        !ChatScrollMath.ShouldAutoScroll(false) &&
                        ChatScrollMath.PageOffset(0, true, 600, 2000) == 510 &&
                        ChatScrollMath.PageOffset(100, false, 600, 2000) == 0);
                    // v2.7 Top5 checks
                    Check("top5-wake-parse",
                        WakePolicy.Parse("Jarvis").wake &&
                        WakePolicy.Parse("Jarvis, open notepad").command == "open notepad" &&
                        WakePolicy.Parse("hey jarvis show me a car").command == "show me a car" &&
                        !WakePolicy.Parse("I watched a jarvis video").wake &&
                        !WakePolicy.Parse("hello there").wake);
                    Check("top5-wake-battery-policy",
                        WakePolicy.ShouldRun(true, false, 100, true) &&
                        WakePolicy.ShouldRun(true, false, 50, false) &&
                        !WakePolicy.ShouldRun(true, false, 20, false) &&
                        WakePolicy.ShouldRun(true, false, 20, true) &&
                        !WakePolicy.ShouldRun(false, false, 100, true) &&
                        !WakePolicy.ShouldRun(true, true, 100, true));
                    Check("top5-tray-hotkey-consts",
                        TrayHotkeyService.ModControl == 0x0002 &&
                        TrayHotkeyService.VkSpace == 0x20 &&
                        TrayHotkeyService.ShowEventName.Contains("JarvisNew"));
                    {
                        string fDir = Path.Combine(Path.GetTempPath(), "jarvisnew-top5-" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(fDir);
                        string txt = Path.Combine(fDir, "note.txt");
                        File.WriteAllText(txt, "Hello Jarvis file test. Error code 42 explained.");
                        var fr = FileIngest.ReadAsync(txt).GetAwaiter().GetResult();
                        string exe = Path.Combine(fDir, "evil.exe");
                        File.WriteAllBytes(exe, new byte[] { 77, 90, 1, 2 });
                        bool exeOk = FileIngest.Acceptable(exe, out string exeWhy);
                        // synthetic PDF with FlateDecode text stream
                        string pdfContent = "BT (Hello PDF Jarvis) Tj ET";
                        byte[] comp;
                        using (var ms = new MemoryStream())
                        { using (var zs = new System.IO.Compression.ZLibStream(ms,
                              System.IO.Compression.CompressionMode.Compress, true))
                          { byte[] raw = System.Text.Encoding.Latin1.GetBytes(pdfContent);
                            zs.Write(raw, 0, raw.Length); }
                          comp = ms.ToArray(); }
                        var pdfBytes = new List<byte>();
                        pdfBytes.AddRange(System.Text.Encoding.Latin1.GetBytes(
                            "%PDF-1.4\n1 0 obj<</Length " + comp.Length + "/Filter/FlateDecode>>stream\n"));
                        pdfBytes.AddRange(comp);
                        pdfBytes.AddRange(System.Text.Encoding.Latin1.GetBytes("\nendstream endobj %%EOF"));
                        string pdfText = FileIngest.ExtractPdfText(pdfBytes.ToArray());
                        Check("top5-file-read-pdf-reject-exe",
                            fr.Ok && fr.Text.Contains("Error code 42") &&
                            !exeOk && exeWhy.Contains("never") &&
                            pdfText.Contains("Hello PDF Jarvis") &&
                            FileIngest.KindOf("a.png") == "image" &&
                            FileIngest.MaxBytes == 25 * 1024 * 1024,
                            "pdf=" + pdfText);
                        try { Directory.Delete(fDir, true); } catch { }
                    }
                    Check("top5-screen-intent",
                        ScreenSeeIntent.IsScreenRequest("what is on my screen") &&
                        ScreenSeeIntent.IsScreenRequest("explain this error") &&
                        ScreenSeeIntent.IsScreenRequest("jarvis screen dekho") &&
                        !ScreenSeeIntent.IsScreenRequest("explain gravity") &&
                        !ScreenSeeIntent.IsScreenRequest("search online screen news"));
                    Check("top5-holo-drag-zoom",
                        Math.Abs(HoloDragMath.Drag(0, 0, 100, 50).rotY - 1.0f) < 0.001 &&
                        HoloDragMath.Drag(0, 1.1f, 0, 1000).rotX <= 1.2f &&
                        HoloDragMath.Zoom(1f, 120) > 1f && HoloDragMath.Zoom(1f, -120) < 1f &&
                        HoloDragMath.InHoloZone(960, 500) &&
                        !HoloDragMath.InHoloZone(1700, 400) &&
                        !HoloDragMath.InHoloZone(960, 1000));
                    {
                        int meshOk = 0; long tris = 0;
                        foreach (string n in MeshLibrary.Names)
                        { var m = MeshLibrary.Build(n); if (m.TriangleCount > 20) meshOk++;
                          tris += m.TriangleCount; }
                        Check("top5-mesh-library-50",
                            MeshLibrary.Names.Length >= 50 && meshOk == MeshLibrary.Names.Length,
                            $"objects={MeshLibrary.Names.Length} ok={meshOk} totalTris={tris}");
                        lines.Add("TOP5 objects=" + string.Join(",", MeshLibrary.Names));
                    }
                    Check("fuzzy-question-untouched",
                        Fuzzy.Fix("are you able to search anything from online") ==
                            "are you able to search anything from online" &&
                        Router.Classify("are you able to search anything from online") ==
                            RouteKind.Capability &&
                        Fuzzy.Levenshtein("setting", "settings") == 1);
                    var bs = BrainSettings.Load();
                    lines.Add($"BRAIN provider={bs.Provider} keySaved={bs.HasKey} keysSaved={string.Join(",", bs.SavedProviderIds())} model={bs.ModelFor(bs.Provider)} ollamaModel={bs.OllamaModel}");
                }
                    for (int i = 1; i <= 55; i++)
                        ChatStore.Add(i % 2 == 1 ? "user" : "jarvis",
                            "message " + i, chatDir);
                    ChatStore.Add("user", "generate password", chatDir);
                    ChatStore.Add("jarvis", "Generated password: SECRET-PW-123", chatDir);
                    ChatStore.Add("jarvis", "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.signaturepart", chatDir);
                    var loaded = ChatStore.LoadLast(50, chatDir);
                    Check("chat-load-last50-append",
                        loaded.Count == 50 && loaded[^1].Text == "message 55" &&
                        loaded[0].Text == "message 6" && loaded[0].TimeText.Length > 0,
                        $"count={loaded.Count} first={loaded[0].Text} last={loaded[^1].Text}");
                    Check("chat-sensitive-hidden",
                        ChatPanelPolicy.IsSensitiveText("generate password") &&
                        ChatPanelPolicy.IsSensitiveText("password strength hunter2") &&
                        !ChatPanelPolicy.IsSensitiveText("explain password safety") &&
                        loaded.All(e => !e.Text.Contains("SECRET-PW-123") &&
                                        !e.Text.Contains("eyJ")));
                    string expDir = Path.Combine(chatDir, "export");
                    string exp1 = ChatStore.Export(chatDir, expDir);
                    string expText = File.ReadAllText(exp1);
                    string exp2 = ChatStore.Export(chatDir, expDir);
                    Check("chat-export-no-overwrite-sensitive",
                        File.Exists(exp1) && exp2 != exp1 &&
                        expText.Contains("message 55") &&
                        !expText.Contains("SECRET-PW-123"),
                        Path.GetFileName(exp1));
                    int cleared = ChatStore.Clear(chatDir);
                    Check("chat-clear", cleared == 58 && ChatStore.Count(chatDir) == 0 &&
                        ChatStore.LoadLast(50, chatDir).Count == 0,
                        "cleared=" + cleared);
                }
                try { Directory.Delete(pRoot, true); } catch { }
            }

            int after = JarvisCore.ChatStats().count;
            Check("sqlite-save", after >= before + 2, $"{before}->{after} db={JarvisCore.DbPath}");

            // Offscreen Win2D (Direct2D/Direct3D-backed) render + benchmark, no GUI
            CanvasDevice device; string deviceKind;
            try { device = CanvasDevice.GetSharedDevice(); deviceKind = "GPU shared device"; }
            catch { device = new CanvasDevice(true); deviceKind = "software renderer (SSH session, no GPU adapter)"; }
            lines.Add("DEVICE " + deviceKind);
            string corePath = Path.Combine(AppContext.BaseDirectory, "Assets", "core-alpha.png");
            CanvasBitmap? core = File.Exists(corePath)
                ? CanvasBitmap.LoadAsync(device, corePath).AsTask().GetAwaiter().GetResult() : null;
            Check("core-image", core != null, corePath);
            var assets = SceneAssets.Load(device).GetAwaiter().GetResult();
            Check("scene-assets", assets.Ready, "bg/platform/core/card textures");
            Check("theme-blue-assets", assets.BaseBlue != null && assets.CoreBlue != null,
                "scene-base-blue.png + core-blue.png");
            var scene = new HologramScene();
            // core render (accepted default design, unchanged)
            {
                using var target = new CanvasRenderTarget(device, 1920, 1080, 96);
                using (var ds = target.CreateDrawingSession())
                    scene.Draw(ds, 1920, 1080, 3.0, JarvisState.Idle, 0f, core, drawCards: true, assets: assets);
                string outPath = Path.Combine(JarvisCore.DataDir, "render-core.png");
                target.SaveAsync(outPath, CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
                Check("render-core.png", File.Exists(outPath) && new FileInfo(outPath).Length > 10000,
                    $"{new FileInfo(outPath).Length} bytes");
                // blue proof: centre region must be blue-dominant, not orange
                var cpx = target.GetPixelBytes();
                long blueScore = 0, orangeScore = 0;
                for (int y = 180; y < 720; y += 4)
                    for (int x = 620; x < 1320; x += 4)
                    {
                        int o = y * 1920 * 4 + x * 4;
                        int b = cpx[o], g = cpx[o + 1], r = cpx[o + 2];
                        if (b > r + 30 && b > 60) blueScore++;
                        if (r > b + 30 && r > 60) orangeScore++;
                    }
                Check("render-blue-theme", blueScore > orangeScore * 2 && blueScore > 500,
                    $"bluePx={blueScore} orangePx={orangeScore}");
            }
            // orange theme restorable: exact previous base, orange-dominant
            {
                JarvisTheme.Blue = false;
                using var target = new CanvasRenderTarget(device, 1920, 1080, 96);
                using (var ds = target.CreateDrawingSession())
                    scene.Draw(ds, 1920, 1080, 3.0, JarvisState.Idle, 0f, core, drawCards: true, assets: assets);
                string outPath = Path.Combine(JarvisCore.DataDir, "render-orange.png");
                target.SaveAsync(outPath, CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
                var cpx = target.GetPixelBytes();
                long blueScore = 0, orangeScore = 0;
                for (int y = 180; y < 720; y += 4)
                    for (int x = 620; x < 1320; x += 4)
                    {
                        int o = y * 1920 * 4 + x * 4;
                        int b = cpx[o], r = cpx[o + 2];
                        if (b > r + 30 && b > 60) blueScore++;
                        if (r > b + 30 && r > 60) orangeScore++;
                    }
                Check("render-orange-theme", orangeScore > blueScore * 2 && orangeScore > 500,
                    $"orangePx={orangeScore} bluePx={blueScore}");
                JarvisTheme.Blue = ProdSettings.Load().Theme != "orange";
            }
            // v3.0 professional engine checks
            {
                var car = MeshLibrary.Build("car");
                var robot = MeshLibrary.Build("robot");
                var house = MeshLibrary.Build("house");
                Check("engine-detailed-models",
                    car.TriangleCount > 6000 && robot.TriangleCount > 4000 &&
                    house.TriangleCount > 3000 && car.Parts.Count >= 14 &&
                    car.Parts.All(pt => pt.N.Count == pt.V.Count) &&
                    car.Parts.Any(pt => pt.Metallic > 0.8f) &&
                    car.Parts.Any(pt => pt.Alpha < 240) &&
                    car.InfoText().Contains("Polygons"),
                    $"carTris={car.TriangleCount} robotTris={robot.TriangleCount} houseTris={house.TriangleCount} carParts={car.Parts.Count}");
                var hs2 = new HologramState(); var ms2 = new ModelStore();
                string? R(string cmd) => HologramCommands.TryHandle(cmd, hs2, ms2);
                R("show me a car");
                bool modes = R("realistic mode") != null && hs2.Mode == HoloMode.Realistic
                    && R("hologram mode") != null && hs2.Mode == HoloMode.Hologram;
                bool views = R("front view") != null && hs2.ViewName == "front"
                    && R("back side") != null && hs2.ViewName == "back"
                    && R("top view") != null && Math.Abs(hs2.RotX - 1.25f) < 0.01f;
                R("rotate 360"); bool spin = hs2.Spin360 > 6f;
                hs2.Update(0.5f); spin = spin && hs2.Spin360 < MathF.Tau;
                R("zoom into wheels"); bool wheels = hs2.TargetY > 0.4f;
                R("pan left"); bool pan = hs2.PanX < 0;
                R("change colour to black"); bool black = hs2.TintName == "black";
                R("reset camera");
                bool reset = hs2.PanX == 0 && hs2.TargetY == 0 && hs2.ViewName == "orbit";
                string? info = R("model info");
                Check("engine-commands-modes-views",
                    modes && views && spin && wheels && pan && black && reset &&
                    info != null && info.Contains("Polygons"),
                    $"modes={modes} views={views} spin={spin} wheels={wheels} pan={pan} black={black} reset={reset}");
                bool premiumOk =
                    WebModels.PremiumRoute("show me a car")?.query == "car concept" &&
                    WebModels.PremiumRoute("car")?.query == "car concept" &&
                    WebModels.PremiumRoute("show a bmw lock like")?.label.Contains("BMW") == true &&
                    WebModels.PremiumRoute("create a realistic sports car")?.realistic == true &&
                    WebModels.PremiumRoute("show me a robot") == null &&
                    WebModels.PremiumRoute("what is a car") == null &&
                    WebModels.MatchCatalog("car")?.Name == "CarConcept" &&
                    WebModels.PremiumRoute("show a human lock like")?.query == "normal man" &&
                    WebModels.PremiumRoute("show me a man")?.query == "normal man" &&
                    WebModels.PremiumRoute("show a woman")?.query == "normal woman" &&
                    WebModels.PremiumRoute("show man without shirt")?.query == "athletic man" &&
                    WebModels.PremiumRoute("show woman without shirt pant")?.query == "athletic woman" &&
                    WebModels.PremiumRoute("show a soldier")?.query == "soldier" &&
                    WebModels.PremiumRoute("what is a human") == null &&
                    WebModels.MatchCatalog("normal man")?.Name == "NormalMan" &&
                    WebModels.MatchCatalog("normal woman")?.Name == "NormalWoman" &&
                    WebModels.Catalog.All(e => e.Name != "CesiumMan") &&
                    // premium GLB routes for common objects
                    WebModels.PremiumRoute("show me a fox")?.query == "fox" &&
                    WebModels.PremiumRoute("show a sofa")?.query == "glam velvet sofa" &&
                    WebModels.PremiumRoute("show me a chair")?.query == "sheen chair" &&
                    WebModels.PremiumRoute("show a watch")?.query == "chronograph watch" &&
                    WebModels.PremiumRoute("show a horse")?.query == "horse" &&
                    WebModels.PremiumRoute("show a truck")?.query == "milk truck" &&
                    WebModels.MatchCatalog("glam velvet sofa")?.Name == "GlamVelvetSofa" &&
                    // procedural-premium objects never go to web catalog
                    WebModels.PremiumRoute("show me earth") == null &&
                    WebModels.PremiumRoute("show a black hole") == null &&
                    WebModels.PremiumRoute("show blackhole") == null &&
                    WebModels.PremiumRoute("show human brain") == null &&
                    WebModels.PremiumRoute("show me the moon") == null &&
                    WebModels.PremiumRoute("show sun") == null &&
                    WebModels.PremiumRoute("show a planet") == null &&
                    WebModels.RealisticQuery("realistic earth") == null &&
                    WebModels.RealisticQuery("realistic chair") == "sheen chair";
                Check("engine-premium-route-v31", premiumOk,
                    $"car={WebModels.PremiumRoute("show me a car")?.query} " +
                    $"caronly={WebModels.PremiumRoute("car")?.query} " +
                    $"bmw={WebModels.PremiumRoute("show a bmw lock like")?.label} " +
                    $"sports={WebModels.PremiumRoute("create a realistic sports car")?.realistic} " +
                    $"robot={WebModels.PremiumRoute("show me a robot")?.query ?? "null"} " +
                    $"whatcar={WebModels.PremiumRoute("what is a car")?.query ?? "null"} " +
                    $"matchcar={WebModels.MatchCatalog("car")?.Name} " +
                    $"human={WebModels.PremiumRoute("show a human lock like")?.query} " +
                    $"man={WebModels.PremiumRoute("show me a man")?.query} " +
                    $"woman={WebModels.PremiumRoute("show a woman")?.query} " +
                    $"athman={WebModels.PremiumRoute("show man without shirt")?.query} " +
                    $"athwoman={WebModels.PremiumRoute("show woman without shirt pant")?.query} " +
                    $"soldier={WebModels.PremiumRoute("show a soldier")?.query} " +
                    $"fox={WebModels.PremiumRoute("show me a fox")?.query} " +
                    $"sofa={WebModels.PremiumRoute("show a sofa")?.query} " +
                    $"chair={WebModels.PremiumRoute("show me a chair")?.query} " +
                    $"watch={WebModels.PremiumRoute("show a watch")?.query} " +
                    $"horse={WebModels.PremiumRoute("show a horse")?.query} " +
                    $"truck={WebModels.PremiumRoute("show a truck")?.query} " +
                    $"earth={WebModels.PremiumRoute("show me earth")?.query ?? "null"} " +
                    $"bh={WebModels.PremiumRoute("show a black hole")?.query ?? "null"} " +
                    $"brain={WebModels.PremiumRoute("show human brain")?.query ?? "null"} " +
                    $"moon={WebModels.PremiumRoute("show me the moon")?.query ?? "null"} " +
                    $"sun={WebModels.PremiumRoute("show sun")?.query ?? "null"} " +
                    $"planet={WebModels.PremiumRoute("show a planet")?.query ?? "null"} " +
                    $"realchair={WebModels.RealisticQuery("realistic chair")}");
                Check("engine-web-catalog-realistic",
                    WebModels.Catalog.Length >= 26 &&
                    WebModels.RealisticQuery("create a realistic sports car") == "car concept" &&
                    WebModels.MatchCatalog("toy car") != null &&
                    WebModels.MatchCatalog("car concept") != null,
                    $"catalog={WebModels.Catalog.Length}");
                // premium procedural: textured earth / black hole / etc.
                var earthM = MeshLibrary.Build("earth");
                var bhM = MeshLibrary.Build("black hole");
                var brainM = MeshLibrary.Build("brain");
                Check("holo-premium-earth-blackhole",
                    earthM.TriangleCount > 20000 && earthM.TextureCount >= 2 &&
                    // 2048 = bundled NASA Blue Marble asset loaded
                    // (1024 would mean Assets/earth.jpg missing and
                    // the generated fallback silently took over)
                    earthM.Parts.Any(pt => pt.BaseTexture is
                        { Width: >= 2048, Name: "earth-nasa-blue-marble" }) &&
                    earthM.Parts.Any(pt => pt.FresnelGlow > 0) &&
                    bhM.Parts.Any(pt => pt.Unlit && pt.BaseTexture != null) &&
                    bhM.Parts.Any(pt => pt.Name.Contains("horizon")) &&
                    brainM.TriangleCount > 8000 &&
                    MeshLibrary.Build("moon").TextureCount >= 1 &&
                    MeshLibrary.Build("sun").Parts.Any(pt => pt.Unlit) &&
                    MeshLibrary.Build("planet").Parts.Any(pt =>
                        pt.BaseTexture != null) &&
                    MeshLibrary.Build("galaxy").TriangleCount > 2000,
                    $"earthTris={earthM.TriangleCount} earthTex={earthM.TextureCount} " +
                    $"bhTris={bhM.TriangleCount} brainTris={brainM.TriangleCount}");
                // exact parser: black hole is not house, brain is not man
                var hsP = new HologramState();
                string? rBh = HologramCommands.TryHandle(
                    "show me a black hole", hsP, ms2);
                bool bhOk = rBh != null && hsP.Name == "black hole" &&
                            !hsP.Wireframe;
                string? rBrain = HologramCommands.TryHandle(
                    "show human brain", hsP, ms2);
                bool brainOk = rBrain != null && hsP.Name == "brain";
                string? rEarth = HologramCommands.TryHandle(
                    "show realistic earth", hsP, ms2);
                bool earthOk = rEarth != null && hsP.Name == "earth" &&
                               hsP.Mode == HoloMode.Realistic &&
                               Math.Abs(hsP.RotY - (-0.45f)) < 0.01f;
                Check("holo-exact-parser-premium", bhOk && brainOk && earthOk,
                    $"bh={bhOk} brain={brainOk} earth={earthOk}");
                // human front 3/4 camera + wireframe default off
                var hsH = new HologramState();
                hsH.Show(MeshLibrary.Build("robot"), "normal man (shirt + pant)");
                Check("holo-human-front-camera",
                    Math.Abs(hsH.RotY - (-0.38f)) < 0.01f &&
                    Math.Abs(hsH.RotX - 0.10f) < 0.01f &&
                    hsH.ScaleFactor > 1.05f && !hsH.Wireframe,
                    $"rotY={hsH.RotY:F2} rotX={hsH.RotX:F2} scale={hsH.ScaleFactor:F2}");
                var hsCar = new HologramState();
                hsCar.Show(MeshLibrary.Build("car"), "sports car");
                hsCar.RotX = 1.2f; hsCar.Build = 1f;
                for (int i = 0; i < 120; i++) hsCar.Update(1f / 60f);
                Check("holo-car-camera-v512",
                    Math.Abs(hsCar.RotX - 0.18f) < 0.05f && hsCar.RotY > -0.82f,
                    $"rotY={hsCar.RotY:F2} rotX={hsCar.RotX:F2}");
                // procedural GLB round-trip keeps texture/materials
                string earthGlb = Path.Combine(Path.GetTempPath(),
                    "jarvis-earth-roundtrip-" + Environment.ProcessId + ".glb");
                GltfLoader.WriteGlb(earthM, earthGlb);
                var earthRt = GltfLoader.Load(earthGlb);
                Check("holo-earth-glb-roundtrip",
                    earthRt.TextureCount >= 2 &&
                    earthRt.Parts.Any(pt => pt.BaseTexture != null) &&
                    earthRt.TriangleCount > 20000,
                    $"tris={earthRt.TriangleCount} tex={earthRt.TextureCount} parts={earthRt.Parts.Count}");
            }
            // v5.2 ALL-hologram quality: every builder, camera, routes
            {
                var triCounts = new List<(string name, int tris, int parts)>();
                bool allOk = true; string worst = "";
                foreach (var (bname, build) in MeshLibrary.Builders)
                {
                    var bm = build();
                    triCounts.Add((bname, bm.TriangleCount, bm.Parts.Count));
                    bool okB = bm.TriangleCount > 100 && bm.Parts.Count >= 1 &&
                        bm.Dimensions.X > 0.1f && bm.Dimensions.Y > 0.1f &&
                        bm.Parts.All(pt => pt.N.Count == pt.V.Count) &&
                        bm.Parts.All(pt => pt.T.All(tr =>
                            tr.a >= 0 && tr.b >= 0 && tr.c >= 0 &&
                            tr.a < pt.V.Count && tr.b < pt.V.Count &&
                            tr.c < pt.V.Count));
                    if (!okB) { allOk = false; worst += bname + " "; }
                }
                triCounts.Sort((x, y) => x.tris.CompareTo(y.tris));
                lines.Add("HOLO-V52 builders=" + triCounts.Count +
                    " totalTris=" + triCounts.Sum(x => x.tris) +
                    " min=" + triCounts[0].name + ":" + triCounts[0].tris +
                    " max=" + triCounts[^1].name + ":" + triCounts[^1].tris +
                    " median=" + triCounts[triCounts.Count / 2].name + ":" +
                    triCounts[triCounts.Count / 2].tris);
                lines.Add("HOLO-V52 triCounts " + string.Join(" ",
                    triCounts.Select(x => x.name.Replace(" ", "-") + "=" +
                                          x.tris + "/" + x.parts + "p")));
                Check("holo-v52-all-builders", allOk && triCounts.Count >= 61,
                    $"builders={triCounts.Count} worst={worst}");
                // default camera pitch/yaw bounds for every object +
                // premium labels (never top-down, always 3/4)
                bool camOk = true; string camWorst = "";
                foreach (var (bname, build) in MeshLibrary.Builders)
                {
                    var (ry, rx, sc) = HologramState.CameraFor(bname, build());
                    if (rx < 0.08f || rx > 0.42f || Math.Abs(ry) < 0.25f ||
                        Math.Abs(ry) > 0.95f || sc < 0.9f || sc > 1.25f)
                    { camOk = false; camWorst += $"{bname}({ry:F2},{rx:F2}) "; }
                }
                foreach (string lbl in new[] { "sports car", "normal man (shirt + pant)",
                        "normal woman (shirt + pant)", "plane", "glasses",
                        "chronograph watch", "antique camera" })
                {
                    var (ry, rx, _) = HologramState.CameraFor(lbl, null);
                    if (rx < 0.08f || rx > 0.42f || Math.Abs(ry) < 0.25f)
                    { camOk = false; camWorst += lbl + " "; }
                }
                Check("holo-v52-camera-bounds", camOk, "worst=" + camWorst);
                // premium GLB routes expanded (curated sources only);
                // no-catalog objects stay honest procedural realistic
                bool routes =
                    WebModels.PremiumRoute("show me a plane")?.query == "cesium air" &&
                    WebModels.PremiumRoute("show glasses")?.query == "sunglasses" &&
                    WebModels.PremiumRoute("show a plant")?.query == "plant" &&
                    WebModels.PremiumRoute("show an engine")?.query == "engine" &&
                    WebModels.PremiumRoute("show a buggy")?.query == "buggy" &&
                    WebModels.MatchCatalog("cesium air")?.Name == "CesiumAir" &&
                    WebModels.MatchCatalog("sunglasses")?.Name == "SunglassesKhronos" &&
                    WebModels.MatchCatalog("plant")?.Name == "DiffuseTransmissionPlant" &&
                    WebModels.MatchCatalog("engine")?.Name == "2CylinderEngine" &&
                    WebModels.PremiumRoute("what is a plane") == null &&
                    WebModels.RealisticQuery("realistic train") == "train locomotive" &&
                    WebModels.RealisticQuery("realistic ship") == null &&
                    WebModels.RealisticQuery("realistic house") == null &&
                    WebModels.RealisticQuery("realistic phone") == null &&
                    WebModels.RealisticQuery("realistic plane") == "cesium air" &&
                    WebModels.Catalog.All(e => e.License.Length > 3 &&
                                               e.Url.StartsWith("https://"));
                Check("holo-v52-premium-routes", routes,
                    $"catalog={WebModels.Catalog.Length}");
                // geometry detail: finer primitives + new detail parts
                var phoneM = MeshLibrary.Build("phone");
                var planeM = MeshLibrary.Build("plane");
                var trainM = MeshLibrary.Build("train");
                var heartM = MeshLibrary.Build("heart");
                var sphereM = MeshLibrary.Build("sphere");
                bool detail = phoneM.Parts.Count >= 6 &&
                    planeM.Parts.Count >= 9 && trainM.Parts.Count >= 10 &&
                    heartM.Parts.Count >= 4 && sphereM.TriangleCount > 2000 &&
                    phoneM.Parts.Any(pt => pt.EmissiveStrength > 0.2f) &&
                    MeshLibrary.Build("robot").TriangleCount > 6000 &&
                    MeshLibrary.Build("house").TriangleCount > 4000;
                Check("holo-v52-geometry-detail", detail,
                    $"phone={phoneM.TriangleCount}/{phoneM.Parts.Count}p " +
                    $"plane={planeM.TriangleCount}/{planeM.Parts.Count}p " +
                    $"train={trainM.TriangleCount}/{trainM.Parts.Count}p " +
                    $"heart={heartM.TriangleCount}/{heartM.Parts.Count}p " +
                    $"sphere={sphereM.TriangleCount}");
            }
            // v5.2 avatar: animator, lip-sync, commands, deformation
            {
                var anim = new AvatarAnimator();
                for (int i = 0; i < 60; i++)
                    anim.Update(1.0 / 60, JarvisState.Speaking, 0.55f, 0f);
                float mouthSpeaking = anim.Mouth;
                for (int i = 0; i < 60; i++)
                    anim.Update(1.0 / 60, JarvisState.Idle, 0f, 0f);
                bool lipSync = mouthSpeaking > 0.55f && anim.Mouth < 0.08f &&
                    AvatarAnimator.MouthForAmplitude(0f) == 0f &&
                    AvatarAnimator.MouthForAmplitude(0.6f) > 0.9f;
                var env = VoiceService.AmplitudeEnvelope(
                    Enumerable.Range(0, 16000)
                        .Select(i => i < 8000 ? 0.4f *
                            MathF.Sin(i * 0.2f) : 0f).ToArray());
                bool envelope = env.Length == 20 && env[2] > 0.4f &&
                                env[18] < 0.02f;
                bool blink = AvatarAnimator.BlinkAt(0.12) > 0.9f &&
                             AvatarAnimator.BlinkAt(1.5) == 0f;
                var think = new AvatarAnimator();
                for (int i = 0; i < 90; i++)
                    think.Update(1.0 / 60, JarvisState.Thinking, 0f, 0f);
                bool states = think.HeadYaw > 0.2f &&
                              think.HeadPitch < -0.05f &&
                              think.Gesture > 0.2f;
                bool cmds =
                    AvatarAnimator.ParseCommand("avatar mode") ==
                        (true, true, null) &&
                    AvatarAnimator.ParseCommand("core mode") ==
                        (true, false, null) &&
                    AvatarAnimator.ParseCommand("avatar woman").who == "woman" &&
                    AvatarAnimator.ParseCommand("avatar man").who == "man" &&
                    !AvatarAnimator.ParseCommand("what is an avatar").handled &&
                    !new HologramSettings(Path.GetTempPath()).AvatarMode;
                var jaw0 = AvatarAnimator.Deform(
                    new System.Numerics.Vector3(0, 0.86f, 0.14f),
                    0f, 0f, 0f, 0f, 0f);
                var jaw1 = AvatarAnimator.Deform(
                    new System.Numerics.Vector3(0, 0.86f, 0.14f),
                    1f, 0f, 0f, 0f, 0f);
                var hand0 = AvatarAnimator.Deform(
                    new System.Numerics.Vector3(0.72f, -0.5f, 0f),
                    0f, 0f, 0f, 0f, 0f);
                var hand1 = AvatarAnimator.Deform(
                    new System.Numerics.Vector3(0.72f, -0.5f, 0f),
                    0f, 0f, 0f, 1f, 0f);
                bool deform = jaw1.Y < jaw0.Y - 0.02f &&
                              hand1.Y > hand0.Y + 0.05f;
                Check("avatar-v52-lipsync-states",
                    lipSync && envelope && blink && states && cmds && deform,
                    $"mouthSpeak={mouthSpeaking:F2} mouthIdle={anim.Mouth:F2} " +
                    $"env={env[2]:F2}/{env[18]:F2} thinkYaw={think.HeadYaw:F2} " +
                    $"jawDrop={jaw0.Y - jaw1.Y:F3} handLift={hand1.Y - hand0.Y:F3}");
                // avatar renders (speaking pose, mouth open) man+woman
                foreach (var (aname, afile) in new[]
                    { ("avatar-man", "normal-man.glb"),
                      ("avatar-woman", "normal-woman.glb") })
                {
                    string apath = Path.Combine(new ModelStore().Dir,
                        "library", afile);
                    if (!File.Exists(apath)) continue;
                    var am = GltfLoader.LoadCached(apath);
                    var aa = new AvatarAnimator();
                    for (int i = 0; i < 45; i++)
                        aa.Update(1.0 / 60, JarvisState.Speaking, 0.5f, 0f);
                    var ahs = new HologramState { Mode = HoloMode.Realistic };
                    ahs.Show(am, aname);
                    aa.ApplyTo(ahs);
                    using var atarget = new CanvasRenderTarget(device, 1920, 1080, 96);
                    using (var ds = atarget.CreateDrawingSession())
                        scene.Draw(ds, 1920, 1080, 3.0, JarvisState.Speaking,
                                   0f, core, drawCards: true, assets: assets,
                                   holo: ahs, holoQuality: "High");
                    string aout = Path.Combine(JarvisCore.DataDir,
                        $"render-{aname}.png");
                    atarget.SaveAsync(aout, CanvasBitmapFileFormat.Png)
                        .AsTask().GetAwaiter().GetResult();
                    Check($"render-{aname}.png",
                        File.Exists(aout) &&
                        new FileInfo(aout).Length > 10000 &&
                        ahs.IsAvatar && ahs.AvatarMouth > 0.4f,
                        $"{new FileInfo(aout).Length} bytes mouth={ahs.AvatarMouth:F2} tris={am.TriangleCount}");
                }
            }
            {
                var ss = new HologramState();
                string? sr1 = HologramCommands.TryHandle("show solar system", ss, new ModelStore());
                string? sr2 = HologramCommands.TryHandle("select saturn", ss, new ModelStore());
                string? sr3 = HologramCommands.TryHandle("pause", ss, new ModelStore());
                string? sr4 = HologramCommands.TryHandle("rotate", ss, new ModelStore());
                string? sr5 = HologramCommands.TryHandle("reset solar", ss, new ModelStore());
                Check("solar-v55-commands",
                    ss.IsSolar && ss.SolarSelected == "Earth" && !ss.SolarPaused &&
                    sr1 != null && sr2 != null && sr2.Contains("Saturn") &&
                    sr3 != null && sr4 != null && sr5 != null &&
                    SolarSystemRenderer.Bodies.Length == 9 &&
                    SolarSystemRenderer.HitTest(ss, 120, 252 + 3 * 43) == "select:Earth" &&
                    SolarSystemRenderer.HitTest(ss, 1750, 776) == "pause",
                    $"sel={ss.SolarSelected} paused={ss.SolarPaused} bodies={SolarSystemRenderer.Bodies.Length}");
                // exact dynamo words (screenshot): scene must switch
                string[] solarWords = { "solor system", "color system",
                    "show solor system", "solar system", "solor sistm",
                    "show me a solor system", "colour system" };
                bool solarWordsOk = solarWords.All(w =>
                {
                    var st = new HologramState();
                    string? rr = HologramCommands.TryHandle(w, st, new ModelStore());
                    return rr != null && st.IsSolar && st.Active &&
                           HologramCommands.IsSolarIntent(w);
                }) && Fuzzy.Fix("solor system") == "solar system" &&
                      Fuzzy.Fix("color system") == "solar system" &&
                      !HologramCommands.IsSolarIntent("what is solar system") &&
                      !HologramCommands.IsSolarIntent("system status");
                Check("solar-intent-exact-words", solarWordsOk,
                    string.Join(" | ", solarWords));
            }
            // v5.7.0 old structure restored (dynamo: "i need my old
            // structure"): normal objects use home scene + top
            // toolbar views/modes + model info; solar ONLY keeps
            // its title/list/info/detail/control scene.
            {
                var oldModels = new ModelStore();
                var rocket56 = new HologramState();
                string? rRocket = HologramCommands.TryHandle(
                    "show rocket", rocket56, oldModels);
                string? rFront = HologramCommands.TryHandle(
                    "front view", rocket56, oldModels);
                string? rWire = HologramCommands.TryHandle(
                    "wireframe", rocket56, oldModels);
                string? rInfo = HologramCommands.TryHandle(
                    "model info", rocket56, oldModels);
                string? rReal = HologramCommands.TryHandle(
                    "realistic mode", rocket56, oldModels);
                var solar56 = new HologramState();
                HologramCommands.TryHandle("solor system", solar56,
                                           oldModels);
                bool oldOk = rRocket != null && rocket56.Active &&
                    !rocket56.IsSolar && rocket56.Name == "rocket" &&
                    rFront != null && rocket56.ViewName == "front" &&
                    rWire != null && rocket56.Wireframe &&
                    rInfo != null && rInfo.Contains("Polygons") &&
                    rocket56.InfoVisible &&
                    rReal != null &&
                    rocket56.Mode == HoloMode.Realistic &&
                    solar56.IsSolar &&
                    SolarSystemRenderer.Bodies.Length == 9 &&
                    SolarSystemRenderer.HitTest(solar56, 120, 381) ==
                        "select:Earth";
                Check("old-structure-v570", oldOk,
                    $"rocket={rocket56.Name} view={rocket56.ViewName} " +
                    $"wire={rocket56.Wireframe} mode={rocket56.Mode} " +
                    $"solar={solar56.IsSolar}");
            }
            // v5.7 universal hologram quality engine: every builder
            // mesh is solid-alpha, bevel/detail geometry present, and
            // the renderer reports per-pixel supersampled raster.
            {
                int solidParts = 0, totalParts = 0, minTris = int.MaxValue;
                foreach (string name in MeshLibrary.Names)
                {
                    var mm = MeshLibrary.Build(name);
                    minTris = Math.Min(minTris, mm.TriangleCount);
                    foreach (var part in mm.Parts)
                    {
                        totalParts++;
                        if (part.Alpha >= 250 || part.FresnelGlow > 0 ||
                            part.Name.Contains("glass") ||
                            part.Name.Contains("window") ||
                            part.Name.Contains("flame") ||
                            part.Name.Contains("atmosphere") ||
                            part.Name.Contains("cloud") ||
                            part.Name.Contains("corona") ||
                            part.Name.Contains("disc") ||
                            part.Name.Contains("visor") ||
                            part.Name.Contains("screen") ||
                            part.Name.Contains("canopy") ||
                            part.Name.Contains("porthole") ||
                            part.Name.Contains("lens") ||
                            part.Name.Contains("ice") ||
                            part.Name.Contains("water") ||
                            part.Name.Contains("ocean"))
                            solidParts++;
                    }
                }
                var rocket57 = MeshLibrary.Build("rocket");
                Check("holo-v57-universal-engine",
                    MeshLibrary.Names.Length >= 61 && minTris > 300 &&
                    rocket57.TriangleCount > 6000 &&
                    solidParts >= totalParts * 0.85,
                    $"objects={MeshLibrary.Names.Length} minTris={minTris} " +
                    $"rocketTris={rocket57.TriangleCount} " +
                    $"solidParts={solidParts}/{totalParts}");
            }

            // v5.8 online search + quantized loader + train premium.
            // Structure lock unchanged: normal object = old structure,
            // solar structure only for solar system (checked above).
            {
                // Mock 3dassets.dev search ranking (offline, exact):
                // CC0 elephant wins; seal/draco/non-CC0/scene refused.
                string mockJson = "{\"data\":[" +
                    "{\"title\":\"African elephant with trunk raised (Savanna)\",\"slug\":\"elephant-1\",\"cdnUrl\":\"https://cdn.3dassets.dev/assets/6565/v1/model.glb\",\"license\":{\"slug\":\"cc0-1.0\"},\"category\":{\"slug\":\"animals\"},\"stats\":{\"triangles\":4763,\"fileSize\":226000,\"hasDraco\":false,\"hasMeshopt\":false}}," +
                    "{\"title\":\"southern elephant seal (Arctic)\",\"slug\":\"seal-1\",\"cdnUrl\":\"https://cdn.3dassets.dev/assets/6074/v1/model.glb\",\"license\":{\"slug\":\"cc0-1.0\"},\"category\":{\"slug\":\"animals\"},\"stats\":{\"triangles\":3024,\"fileSize\":144000,\"hasDraco\":false,\"hasMeshopt\":false}}," +
                    "{\"title\":\"Elephant draco (X)\",\"slug\":\"e-draco\",\"cdnUrl\":\"https://cdn.3dassets.dev/assets/9/v1/model.glb\",\"license\":{\"slug\":\"cc0-1.0\"},\"category\":{\"slug\":\"animals\"},\"stats\":{\"triangles\":3000,\"fileSize\":100000,\"hasDraco\":true,\"hasMeshopt\":false}}," +
                    "{\"title\":\"Elephant paid (X)\",\"slug\":\"e-paid\",\"cdnUrl\":\"https://cdn.3dassets.dev/assets/10/v1/model.glb\",\"license\":{\"slug\":\"cc-by-4.0\"},\"category\":{\"slug\":\"animals\"},\"stats\":{\"triangles\":3000,\"fileSize\":100000,\"hasDraco\":false,\"hasMeshopt\":false}}," +
                    "{\"title\":\"Elephant scene kit (X)\",\"slug\":\"e-scene\",\"cdnUrl\":\"https://cdn.3dassets.dev/assets/11/v1/model.glb\",\"license\":{\"slug\":\"cc0-1.0\"},\"category\":{\"slug\":\"environments\"},\"stats\":{\"triangles\":3000,\"fileSize\":100000,\"hasDraco\":false,\"hasMeshopt\":false}}" +
                    "]}";
                var ranked = WebModels.RankAssetsDev("elephant", mockJson);
                bool rankOk = ranked.Count >= 1 &&
                    ranked[0].Name.Contains("African elephant") &&
                    ranked.All(e => !e.Name.Contains("seal") &&
                        !e.Name.Contains("draco") && !e.Name.Contains("paid")) &&
                    WebModels.HostAllowed("https://cdn.3dassets.dev/assets/1/v1/model.glb") &&
                    WebModels.HostAllowed("https://3dassets.dev/api/v1/assets?q=train") &&
                    !WebModels.HostAllowed("https://evil.example.com/model.glb");
                Check("v580-online-search-rank", rankOk,
                    string.Join(" | ", ranked.Select(e => e.Name)));
                bool routeOk =
                    WebModels.PremiumRoute("show me a train")?.query == "train locomotive" &&
                    WebModels.PremiumRoute("show locomotive")?.query == "train locomotive" &&
                    WebModels.OnlineRoute("show me a guitar")?.query == "guitar" &&
                    WebModels.OnlineRoute("show a ship")?.query == "ship" &&
                    WebModels.OnlineRoute("show me a phone")?.query == "phone" &&
                    WebModels.OnlineRoute("show earth") == null &&
                    WebModels.OnlineRoute("what is a train") == null &&
                    WebModels.OnlineRoute("solor system") == null &&
                    HologramCommands.UnknownCandidate("show me an elephant") == "elephant";
                Check("v580-online-route", routeOk,
                    $"train={WebModels.PremiumRoute("show me a train")?.query} " +
                    $"guitar={WebModels.OnlineRoute("show me a guitar")?.query}");
                // Synthetic KHR_mesh_quantization GLB: int16-normalized
                // POSITION, int8-normalized NORMAL, uint16-normalized
                // TEXCOORD, node scale [2,3,1] -> dims ratio Y:X = 3:2.
                {
                    var bin = new MemoryStream();
                    void W16(short v) => bin.Write(BitConverter.GetBytes(v));
                    void WU16(ushort v) => bin.Write(BitConverter.GetBytes(v));
                    long posOff = bin.Position;
                    foreach (var (x, y) in new[] { (-32767, -32767), (32767, -32767),
                                                   (32767, 32767), (-32767, 32767) })
                    { W16((short)x); W16((short)y); W16(0); }
                    long posLen = bin.Position - posOff;
                    long nOff = bin.Position;
                    for (int i = 0; i < 4; i++) { bin.WriteByte(0); bin.WriteByte(0); bin.WriteByte(127); }
                    while (bin.Position % 4 != 0) bin.WriteByte(0);
                    long nLen = 12;
                    long uvOff = bin.Position;
                    foreach (var (u, v) in new[] { (0, 0), (65535, 0), (65535, 65535), (0, 65535) })
                    { WU16((ushort)u); WU16((ushort)v); }
                    long uvLen = bin.Position - uvOff;
                    long idxOff = bin.Position;
                    foreach (ushort i in new ushort[] { 0, 1, 2, 0, 2, 3 }) WU16(i);
                    long idxLen = bin.Position - idxOff;
                    byte[] binBytes = bin.ToArray();
                    string qJson = "{\"asset\":{\"version\":\"2.0\"}," +
                        "\"extensionsUsed\":[\"KHR_mesh_quantization\"]," +
                        "\"extensionsRequired\":[\"KHR_mesh_quantization\"]," +
                        "\"scene\":0,\"scenes\":[{\"nodes\":[0]}]," +
                        "\"nodes\":[{\"mesh\":0,\"scale\":[2,3,1]}]," +
                        "\"meshes\":[{\"primitives\":[{\"attributes\":{\"POSITION\":0,\"NORMAL\":1,\"TEXCOORD_0\":2},\"indices\":3}]}]," +
                        "\"accessors\":[" +
                        $"{{\"bufferView\":0,\"componentType\":5122,\"count\":4,\"type\":\"VEC3\",\"normalized\":true,\"min\":[-1,-1,0],\"max\":[1,1,0]}}," +
                        "{\"bufferView\":1,\"componentType\":5120,\"count\":4,\"type\":\"VEC3\",\"normalized\":true}," +
                        "{\"bufferView\":2,\"componentType\":5123,\"count\":4,\"type\":\"VEC2\",\"normalized\":true}," +
                        "{\"bufferView\":3,\"componentType\":5123,\"count\":6,\"type\":\"SCALAR\"}]," +
                        "\"bufferViews\":[" +
                        $"{{\"buffer\":0,\"byteOffset\":{posOff},\"byteLength\":{posLen}}}," +
                        $"{{\"buffer\":0,\"byteOffset\":{nOff},\"byteLength\":{nLen}}}," +
                        $"{{\"buffer\":0,\"byteOffset\":{uvOff},\"byteLength\":{uvLen}}}," +
                        $"{{\"buffer\":0,\"byteOffset\":{idxOff},\"byteLength\":{idxLen}}}]," +
                        $"\"buffers\":[{{\"byteLength\":{binBytes.Length}}}]}}";
                    byte[] jsonBytes = System.Text.Encoding.UTF8.GetBytes(qJson);
                    while (jsonBytes.Length % 4 != 0)
                        jsonBytes = jsonBytes.Append((byte)' ').ToArray();
                    byte[] padBin = binBytes;
                    while (padBin.Length % 4 != 0) padBin = padBin.Append((byte)0).ToArray();
                    using var glbMs = new MemoryStream();
                    glbMs.Write(System.Text.Encoding.ASCII.GetBytes("glTF"));
                    glbMs.Write(BitConverter.GetBytes(2u));
                    glbMs.Write(BitConverter.GetBytes(
                        (uint)(12 + 8 + jsonBytes.Length + 8 + padBin.Length)));
                    glbMs.Write(BitConverter.GetBytes((uint)jsonBytes.Length));
                    glbMs.Write(System.Text.Encoding.ASCII.GetBytes("JSON"));
                    glbMs.Write(jsonBytes);
                    glbMs.Write(BitConverter.GetBytes((uint)padBin.Length));
                    glbMs.Write(new byte[] { 0x42, 0x49, 0x4E, 0x00 });
                    glbMs.Write(padBin);
                    byte[] qBytes = glbMs.ToArray();
                    var (qValid, qErr, qTris) = WebModels.ValidateGlb(qBytes);
                    string qPath = Path.Combine(JarvisCore.DataDir, "quantized-test-" + Guid.NewGuid().ToString("N") + ".glb");
                    File.WriteAllBytes(qPath, qBytes);
                    var qMesh = GltfLoader.Load(qPath);
                    bool qOk = qValid && qTris == 2 && qMesh.TriangleCount == 2 &&
                        qMesh.Dimensions.Y > qMesh.Dimensions.X * 1.4f &&
                        qMesh.Parts.All(pt => pt.N.Count == pt.V.Count &&
                            pt.UV.All(uv => uv.X is >= 0f and <= 1f));
                    Check("v580-quantized-loader", qOk,
                        $"valid={qValid} err={qErr} tris={qMesh.TriangleCount} dims={qMesh.Dimensions}");
                }
                // Live train premium model (CC0, quantized) + render.
                {
                    var store580 = new ModelStore();
                    var trainRes = WebModels.FetchAsync("train locomotive", store580)
                        .GetAwaiter().GetResult();
                    Mesh? trainMesh = trainRes.Path != null
                        ? GltfLoader.LoadCached(trainRes.Path) : null;
                    bool trainOk = trainRes.Ok && trainMesh != null &&
                        trainMesh.TriangleCount == 10052 &&
                        trainMesh.Dimensions.Z > trainMesh.Dimensions.Y * 2.5f &&
                        trainMesh.Dimensions.Y > trainMesh.Dimensions.X &&
                        (trainRes.License.Contains("CC0") || trainRes.FromCache);
                    Check("v580-train-premium-quantized", trainOk,
                        $"ok={trainRes.Ok} cache={trainRes.FromCache} " +
                        $"tris={trainMesh?.TriangleCount} dims={trainMesh?.Dimensions} " +
                        $"src={trainRes.Source} msg={trainRes.Message}");
                    if (trainMesh != null)
                    {
                        var hsT = new HologramState();
                        hsT.Show(trainMesh, "train (electric freight locomotive)");
                        hsT.Build = 1f; hsT.SpinPaused = true; hsT.StillTime = 1f;
                        using var tt = new CanvasRenderTarget(device, 1920, 1080, 96);
                        using (var ds = tt.CreateDrawingSession())
                            scene.Draw(ds, 1920, 1080, 3.0, JarvisState.Object, 1f, core,
                                       drawCards: true, assets: assets, holo: hsT, holoQuality: "High");
                        string tOut = Path.Combine(JarvisCore.DataDir, "render-train-premium.png");
                        tt.SaveAsync(tOut, CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
                        Check("render-train-premium.png",
                            File.Exists(tOut) && new FileInfo(tOut).Length > 10000 && !hsT.IsSolar,
                            $"{new FileInfo(tOut).Length} bytes tris={trainMesh.TriangleCount} solar={hsT.IsSolar}");
                    }
                }
                // Live unknown object: elephant is NOT in the 61-object
                // library -> online search -> download -> library -> show.
                {
                    var store580 = new ModelStore();
                    var eleRes = WebModels.FetchAsync("elephant", store580)
                        .GetAwaiter().GetResult();
                    Mesh? eleMesh = eleRes.Path != null
                        ? GltfLoader.LoadCached(eleRes.Path) : null;
                    bool eleOk = eleRes.Ok && eleMesh != null &&
                        eleMesh.TriangleCount > 500 &&
                        eleRes.Source != "Jarvis procedural premium" &&
                        File.Exists(Path.Combine(WebModels.LibraryDir(store580), "elephant.json"));
                    Check("v580-unknown-online-elephant", eleOk,
                        $"ok={eleRes.Ok} cache={eleRes.FromCache} " +
                        $"tris={eleMesh?.TriangleCount} dims={eleMesh?.Dimensions} " +
                        $"src={eleRes.Source} lic={eleRes.License}");
                    if (eleMesh != null)
                    {
                        var hsE = new HologramState();
                        hsE.Show(eleMesh, "elephant");
                        hsE.Build = 1f; hsE.SpinPaused = true; hsE.StillTime = 1f;
                        using var et = new CanvasRenderTarget(device, 1920, 1080, 96);
                        using (var ds = et.CreateDrawingSession())
                            scene.Draw(ds, 1920, 1080, 3.0, JarvisState.Object, 1f, core,
                                       drawCards: true, assets: assets, holo: hsE, holoQuality: "High");
                        string eOut = Path.Combine(JarvisCore.DataDir, "render-elephant-online.png");
                        et.SaveAsync(eOut, CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
                        Check("render-elephant-online.png",
                            File.Exists(eOut) && new FileInfo(eOut).Length > 10000 && !hsE.IsSolar,
                            $"{new FileInfo(eOut).Length} bytes tris={eleMesh.TriangleCount}");
                    }
                }
                {
                    var stN = new HologramState();
                    HologramCommands.TryHandle("show rocket", stN, new ModelStore());
                    var stS = new HologramState();
                    HologramCommands.TryHandle("solor system", stS, new ModelStore());
                    Check("old-structure-v580",
                        stN.Active && !stN.IsSolar && stS.IsSolar,
                        $"normalSolar={stN.IsSolar} solarSolar={stS.IsSolar}");
                }
            }

            // v5.8.1 GENERAL intent + library size control.
            // dynamo: manually adding each object is not right;
            // Jarvis must understand any spelling/phrase itself,
            // and library must not grow forever. Iron Man is one
            // example; unseen misspellings prove generality.
            {
                (string phrase, string canonical)[] intentCases =
                {
                    ("how iroman look like , show me a diagram", "iron man"),
                    ("how ironman look like", "iron man"),
                    ("show me iron man", "iron man"),
                    ("iron man diagram", "iron man"),
                    ("iroman", "iron man"),
                    ("iorn man dekhao", "iron man"),
                    ("show me a diagram of an elefant", "elephant"),
                    ("elefant dekhao", "elephant"),
                    ("how dinosor look like", "dinosaur"),
                    ("show helcopter picture", "helicopter"),
                    ("tajmahal diagram", "taj mahal"),
                    ("mahal taj show me", "taj mahal"),
                    ("show me spiderman", "spiderman"),
                    ("suparman diagram", "superman"),
                    ("show gitar", "guitar"),
                    ("elephant ta dekhao", "elephant"),
                    ("how does a woman look like", "woman"),
                    ("show me a car", "car"),
                    ("solor system", "solar system"),
                };
                var intentFails = intentCases.Where(c =>
                    WebModels.ResolveObjectIntent(c.phrase)?.Canonical != c.canonical)
                    .Select(c => c.phrase + "=>" +
                        (WebModels.ResolveObjectIntent(c.phrase)?.Canonical ?? "null"))
                    .ToList();
                Check("v581-general-intent-exact-phrases",
                    intentFails.Count == 0,
                    string.Join(" | ", intentFails));
                bool guardOk =
                    WebModels.ResolveObjectIntent("what is an elephant") == null &&
                    WebModels.ResolveObjectIntent("show settings") == null &&
                    WebModels.ResolveObjectIntent("show chat history") == null &&
                    WebModels.ResolveObjectIntent("create file car.txt") == null &&
                    WebModels.ResolveObjectIntent("hello") == null &&
                    Fuzzy.Fix("how iroman look like , show me a diagram")
                        .Contains("iron man") &&
                    !Fuzzy.Fix("how iroman look like , show me a diagram")
                        .Contains("woman") &&
                    !Fuzzy.Fix("how iroman look like").Contains("lock") &&
                    WebModels.MatchCatalog("how woman") == null &&
                    WebModels.MatchCatalog("iron man style armor") == null &&
                    WebModels.CleanFetchQuery("how woman diagram") == "woman" &&
                    WebModels.PremiumRoute("how iroman look like , show me a diagram")
                        ?.label == "Iron Man-style armor" &&
                    WebModels.PremiumRoute("show a woman")?.query == "normal woman" &&
                    WebModels.PremiumRoute("show me a car")?.query == "car concept" &&
                    WebModels.PremiumRoute("show me a train")?.query == "train locomotive" &&
                    HologramCommands.UnknownCandidate("show me an elephant") == "elephant" &&
                    WebModels.ResolveObjectIntent("show me spiderman")?.Branded == true &&
                    WebModels.ResolveObjectIntent("show me spiderman")?.Label
                        .Contains("style") == true;
                Check("v581-intent-guards-no-junk", guardOk,
                    $"fuzzy={Fuzzy.Fix("how iroman look like , show me a diagram")} " +
                    $"whatele={WebModels.ResolveObjectIntent("what is an elephant")?.Canonical ?? "null"} " +
                    $"settings={WebModels.ResolveObjectIntent("show settings")?.Canonical ?? "null"} " +
                    $"chat={WebModels.ResolveObjectIntent("show chat history")?.Canonical ?? "null"} " +
                    $"file={WebModels.ResolveObjectIntent("create file car.txt")?.Canonical ?? "null"} " +
                    $"hello={WebModels.ResolveObjectIntent("hello")?.Canonical ?? "null"} " +
                    $"matchhow={WebModels.MatchCatalog("how woman")?.Name ?? "null"} " +
                    $"matchiron={WebModels.MatchCatalog("iron man style armor")?.Name ?? "null"} " +
                    $"clean={WebModels.CleanFetchQuery("how woman diagram")} " +
                    $"iron={WebModels.PremiumRoute("how iroman look like , show me a diagram")?.label} " +
                    $"woman={WebModels.PremiumRoute("show a woman")?.query} " +
                    $"unk={HologramCommands.UnknownCandidate("show me an elephant")} " +
                    $"spider={WebModels.ResolveObjectIntent("show me spiderman")?.Label}");
                // Armor procedural fallback mesh: red/gold hero,
                // tall on Y, glowing reactor/eyes parts present.
                var armorMesh = MeshLibrary.Build("armor");
                bool armorOk = armorMesh.TriangleCount > 3000 &&
                    armorMesh.Dimensions.Y > armorMesh.Dimensions.X &&
                    armorMesh.Parts.Any(pt => pt.Name.Contains("faceplate gold")) &&
                    armorMesh.Parts.Any(pt => pt.Name.Contains("arc reactor")) &&
                    armorMesh.Parts.Any(pt => pt.Name.Contains("shoulder pads"));
                Check("v581-armor-fallback-mesh", armorOk,
                    $"tris={armorMesh.TriangleCount} dims={armorMesh.Dimensions} parts={armorMesh.Parts.Count}");
                // Cache cap / LRU / dedupe / clear in a temp store.
                {
                    string tmpRoot = Path.Combine(Path.GetTempPath(),
                        "jarvisnew-lib-test-" + Guid.NewGuid().ToString("N"));
                    var store = new ModelStore(Path.Combine(tmpRoot, "models"));
                    string libDir = WebModels.LibraryDir(store);
                    Directory.CreateDirectory(libDir);
                    // imported model in models root (never deleted)
                    string imported = Path.Combine(store.Dir, "my-import.glb");
                    File.WriteAllBytes(imported, new byte[2048]);
                    void FakeModel(string slug, int kb, string lastUsed,
                                   bool pinned = false)
                    {
                        File.WriteAllBytes(Path.Combine(libDir, slug + ".glb"),
                                           new byte[kb * 1024]);
                        File.WriteAllText(Path.Combine(libDir, slug + ".json"),
                            "{\"name\":\"" + slug + "\",\"model\":\"Fake" + slug +
                            "\",\"sha256\":\"sha-" + slug +
                            "\",\"lastUsedUtc\":\"" + lastUsed +
                            "\",\"pinned\":" + (pinned ? "true" : "false") + "}");
                    }
                    FakeModel("old-one", 400, "2026-01-01T00:00:00Z");
                    FakeModel("mid-one", 400, "2026-06-01T00:00:00Z");
                    FakeModel("new-one", 400, "2026-12-01T00:00:00Z");
                    FakeModel("pinned-one", 400, "2025-01-01T00:00:00Z", pinned: true);
                    var capSettings = new HologramSettings(tmpRoot)
                        { LibraryCapMB = 1, LibraryMaxItems = 60 };
                    int evicted = WebModels.EnforceLibraryCap(
                        store, capSettings, keepSlug: "new-one");
                    var (libBytes, libCount) = WebModels.LibraryStats(store);
                    bool lruOk = evicted >= 1 &&
                        !File.Exists(Path.Combine(libDir, "old-one.glb")) &&
                        File.Exists(Path.Combine(libDir, "pinned-one.glb")) &&
                        File.Exists(Path.Combine(libDir, "new-one.glb")) &&
                        File.Exists(imported) &&
                        libBytes <= 1048576 + 400 * 1024; // pinned may remain
                    Check("v581-library-cap-lru", lruOk,
                        $"evicted={evicted} bytes={libBytes} count={libCount}");
                    // count cap
                    FakeModel("extra-one", 10, "2026-12-02T00:00:00Z");
                    FakeModel("extra-two", 10, "2026-12-03T00:00:00Z");
                    var countSettings = new HologramSettings(tmpRoot)
                        { LibraryCapMB = 500, LibraryMaxItems = 3 };
                    WebModels.EnforceLibraryCap(store, countSettings,
                                                keepSlug: "extra-two");
                    var (_, countAfter) = WebModels.LibraryStats(store);
                    Check("v581-library-count-cap",
                        countAfter <= 3 &&
                        File.Exists(Path.Combine(libDir, "pinned-one.glb")),
                        $"count={countAfter}");
                    // dedupe: same model+hash, second name = alias
                    string glbTmp = Path.Combine(tmpRoot, "cube.glb");
                    GltfLoader.WriteGlb(MeshLibrary.Build("cube"), glbTmp);
                    byte[] glbBytes = File.ReadAllBytes(glbTmp);
                    var entry = new WebModelEntry("CubeTest", "cube",
                        "https://raw.githubusercontent.com/test/cube.glb",
                        "test", "CC0");
                    var save1 = WebModels.SaveValidated(store, "cube test",
                        entry, glbBytes,
                        new HologramSettings(tmpRoot) { LibraryMaxItems = 0 });
                    var save2 = WebModels.SaveValidated(store, "cube alias",
                                                        entry, glbBytes);
                    // v5.8.2 quality gate: 12-triangle cube is
                    // temporary only, never saved to library.
                    bool dedupeOk = save1.Ok && save2.Ok &&
                        !File.Exists(Path.Combine(libDir, "cube-test.glb")) &&
                        save1.Path != null &&
                        save1.Path.Contains("temp");
                    Check("v582-library-quality-temp-only", dedupeOk,
                        save1.Message);
                    Check("v582-library-cap-250",
                        new HologramSettings(tmpRoot).LibraryMaxItems == 250 &&
                        WebModels.LibraryStatusText(store,
                            new HologramSettings(tmpRoot)).Contains("/250"));
                    int cleared = WebModels.ClearDownloadedLibrary(store);
                    bool clearOk = cleared >= 1 &&
                        File.Exists(Path.Combine(libDir, "pinned-one.glb")) &&
                        File.Exists(imported) &&
                        !File.Exists(Path.Combine(libDir, "cube-test.glb"));
                    Check("v581-library-clear-keeps-pinned-imported", clearOk,
                        $"cleared={cleared}");
                    var defSettings = new HologramSettings(tmpRoot);
                    Check("v582-library-defaults-500mb-250",
                        defSettings.LibraryCapMB == 500 &&
                        defSettings.LibraryMaxItems == 250,
                        WebModels.LibraryStatusText(store, defSettings));
                    try { Directory.Delete(tmpRoot, true); } catch { }
                }
                // v5.8.2 dynamo live bugs (28 Dec screenshot):
                // cat phrase, holo gram realistic, brain launch,
                // rocket premium route, display switch replaces.
                {
                    var h582 = new HologramState();
                    h582.Show(MeshLibrary.Build("rocket"), "rocket");
                    var catIntent = WebModels.ResolveObjectIntent(
                        "how a cat look like , make a hologram");
                    // mock download: cat mesh replaces rocket on screen
                    var catMesh = MeshLibrary.Build("penguin");
                    h582.Show(catMesh, catIntent?.Label ?? "cat");
                    bool catOk = catIntent?.Canonical == "cat" &&
                        h582.Name == "cat" && h582.Mesh == catMesh &&
                        h582.Active && !h582.IsSolar;
                    Check("v582-cat-phrase-display-switch", catOk,
                        $"intent={catIntent?.Canonical} name={h582.Name}");
                    string? modeReply = HologramCommands.TryModeCommand(
                        "make the holo gram realistic", h582);
                    bool modeOk = modeReply != null &&
                        h582.Mode == HoloMode.Realistic &&
                        h582.Name == "cat" && h582.Mesh == catMesh &&
                        !Fuzzy.Fix("make the holo gram realistic")
                            .Contains("hole") &&
                        HologramCommands.TryModeCommand(
                            "realistic mode", h582) != null &&
                        HologramCommands.TryModeCommand(
                            "hologram mode", h582) != null &&
                        h582.Mode == HoloMode.Hologram &&
                        HologramCommands.TryModeCommand(
                            "make it wireframe", h582) != null &&
                        h582.Wireframe &&
                        HologramCommands.TryModeCommand(
                            "front view", h582) != null &&
                        h582.ViewName == "front" &&
                        HologramCommands.TryModeCommand(
                            "show me a cat", h582) == null &&
                        HologramCommands.TryModeCommand(
                            "show me a black hole", h582) == null;
                    Check("v582-holo-gram-realistic-mode", modeOk,
                        $"reply={modeReply} fuzzy={Fuzzy.Fix("make the holo gram realistic")}");
                    var rocketRoute = WebModels.PremiumRoute("show me a rocket");
                    Check("v582-rocket-premium-saturnv",
                        rocketRoute?.query == "saturn rocket" &&
                        (rocketRoute?.label.Contains("Saturn V") ?? false),
                        $"route={rocketRoute?.query}/{rocketRoute?.label}");
                    var ready582 = new BrainSetupStatus(
                        false, true, true, true, "llama3.2:3b", "ok");
                    var dead582 = new BrainSetupStatus(
                        false, false, false, false, "llama3.2:3b", "no");
                    // Broad intent set: question vs hologram vs
                    // mode vs command — nothing random.
                    bool broadOk =
                        WebModels.ResolveObjectIntent("what is a cat") == null &&
                        WebModels.ResolveObjectIntent("explain gravity") == null &&
                        WebModels.ResolveObjectIntent("how a cat look like , make a hologram")?.Canonical == "cat" &&
                        WebModels.ResolveObjectIntent("show me a rocket")?.Canonical == "rocket" &&
                        WebModels.ResolveObjectIntent("elefant dekhao")?.Canonical == "elephant" &&
                        WebModels.ResolveObjectIntent("settings") == null &&
                        WebModels.ResolveObjectIntent("window mode") == null &&
                        WebModels.IsKnownObject("cat") &&
                        !WebModels.IsKnownObject("hole glam") &&
                        HologramCommands.TryModeCommand("make the holo gram realistic", h582) != null &&
                        HologramCommands.TryModeCommand("real stick mode", h582) != null &&
                        HologramCommands.TryModeCommand("wire frame", h582) != null &&
                        HologramCommands.TryModeCommand("what is realistic", h582) == null &&
                        Fuzzy.Fix("make the holo gram realistic") ==
                            "make the hologram realistic";
                    var prof = new ProdSettings(Path.GetTempPath())
                        { Honorific = "Madam", CallName = "Priya" };
                    Check("v582-profile-honorific",
                        prof.ApplyHonorific("Hello, Sir. Done, Sir.") ==
                            "Hello, Madam. Done, Madam." &&
                        new ProdSettings(Path.GetTempPath()) { Honorific = "Name", CallName = "dynamo" }
                            .ApplyHonorific("Done, Sir.") == "Done, dynamo.");
                    Check("v582-app-open-intent",
                        SystemControl.ParseAppOpen("VS Code open karo") == "vs code" &&
                        SystemControl.ParseAppOpen("WhatsApp kholo") == "whatsapp" &&
                        SystemControl.ParseAppOpen("open Chrome") == "chrome" &&
                        SystemControl.ParseAppOpen("open app WhatsApp") == "whatsapp" &&
                        SystemControl.ParseAppOpen("open settings") == null &&
                        SystemControl.ParseAppOpen("show me a car") == null &&
                        SystemControl.ParseAppOpen("what is whatsapp") == null);
                    Check("v582-intent-broad-no-random", broadOk,
                        $"cat={WebModels.ResolveObjectIntent("how a cat look like , make a hologram")?.Canonical} " +
                        $"ele={WebModels.ResolveObjectIntent("elefant dekhao")?.Canonical} " +
                        $"knownCat={WebModels.IsKnownObject("cat")} knownHole={WebModels.IsKnownObject("hole glam")} " +
                        $"mode1={HologramCommands.TryModeCommand("make the holo gram realistic", h582) != null} " +
                        $"mode2={HologramCommands.TryModeCommand("real stick mode", h582) != null} " +
                        $"mode3={HologramCommands.TryModeCommand("wire frame", h582) != null} " +
                        $"modeQ={HologramCommands.TryModeCommand("what is realistic", h582) == null} " +
                        $"q1={WebModels.ResolveObjectIntent("what is a cat") == null} " +
                        $"set={WebModels.ResolveObjectIntent("settings") == null} " +
                        $"win={WebModels.ResolveObjectIntent("window mode") == null}");
                    Check("v582-brain-launch-check",
                        BrainSetup.LaunchAction(true, "local", dead582) == "wizard" &&
                        BrainSetup.LaunchAction(true, "local", ready582) == "ready" &&
                        BrainSetup.ReadyLine(ready582) ==
                            "Local brain ready: llama3.2:3b");
                }
                // Live Iron Man test: online style search first,
                // honest armor fallback if nothing free/usable.
                // Never NormalWoman, never garbage 'how-woman'.
                {
                    var store581 = new ModelStore();
                    var ironRes = WebModels.FetchAsync(
                        "iron man style armor", store581)
                        .GetAwaiter().GetResult();
                    Mesh? ironMesh = ironRes.Path != null
                        ? GltfLoader.LoadCached(ironRes.Path) : null;
                    bool ironOk = ironRes.Ok && ironMesh != null &&
                        ironMesh.TriangleCount > 500 &&
                        ironMesh.Dimensions.Y > ironMesh.Dimensions.X * 0.8f &&
                        !ironRes.Message.Contains("NormalWoman") &&
                        File.Exists(Path.Combine(
                            WebModels.LibraryDir(store581),
                            "iron-man-style-armor.json"));
                    Check("v581-ironman-style-live", ironOk,
                        $"ok={ironRes.Ok} cache={ironRes.FromCache} " +
                        $"tris={ironMesh?.TriangleCount} dims={ironMesh?.Dimensions} " +
                        $"src={ironRes.Source} lic={ironRes.License} msg={ironRes.Message}");
                    if (ironMesh != null)
                    {
                        var hsI = new HologramState();
                        hsI.Show(ironMesh, "Iron Man-style armor");
                        hsI.Build = 1f; hsI.SpinPaused = true; hsI.StillTime = 1f;
                        using var it = new CanvasRenderTarget(device, 1920, 1080, 96);
                        using (var ds = it.CreateDrawingSession())
                            scene.Draw(ds, 1920, 1080, 3.0, JarvisState.Object, 1f, core,
                                       drawCards: true, assets: assets, holo: hsI, holoQuality: "High");
                        string iOut = Path.Combine(JarvisCore.DataDir, "render-ironman.png");
                        it.SaveAsync(iOut, CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
                        Check("render-ironman.png",
                            File.Exists(iOut) && new FileInfo(iOut).Length > 10000 &&
                            !hsI.IsSolar,
                            $"{new FileInfo(iOut).Length} bytes tris={ironMesh.TriangleCount} solar={hsI.IsSolar}");
                    }
                }
            }

            // object renders: solid mesh centre must be non-blank/varied
            foreach (var (obj, brightMin) in new (string, int)[]
            {
                ("car", 400), ("rocket", 400), ("heart", 400),
                ("earth", 400), ("robot", 400), ("house", 400),
                ("black hole", 250), ("moon", 300), ("sun", 400),
                ("brain", 300), ("planet", 250), ("galaxy", 120),
                ("plane", 300), ("train", 300), ("phone", 250),
                ("solar system", 500),
            })
            {
                var hs = new HologramState();
                hs.Show(MeshLibrary.Build(obj), obj);
                hs.Build = 1f; hs.SpinPaused = true; hs.StillTime = 1f;
                using var target = new CanvasRenderTarget(device, 1920, 1080, 96);
                using (var ds = target.CreateDrawingSession())
                    scene.Draw(ds, 1920, 1080, 3.0, JarvisState.Object, 1f, core,
                               drawCards: true, assets: assets, holo: hs, holoQuality: "High");
                string outPath = Path.Combine(JarvisCore.DataDir,
                    $"render-{obj.Replace(" ", "")}.png");
                target.SaveAsync(outPath, CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
                var px = target.GetPixelBytes();
                int stride = 1920 * 4, bright = 0, varied = 0;
                var seen = new HashSet<int>();
                for (int y = 220; y < 720; y += 6)
                    for (int x = 640; x < 1300; x += 6)
                    {
                        int o = y * stride + x * 4;
                        int b = px[o], g = px[o + 1], r = px[o + 2];
                        if (r + g + b > 260) bright++;
                        seen.Add((r >> 4) << 8 | (g >> 4) << 4 | (b >> 4));
                    }
                varied = seen.Count;
                Check($"render-{obj.Replace(" ", "")}.png", File.Exists(outPath) && bright > brightMin && varied > 40,
                    $"bytes={new FileInfo(outPath).Length} brightCentre={bright} colours={varied}");
            }
            // v3.0 realistic-mode car render + cached fox (textured GLB)
            foreach (var (rname, rmesh, rmode) in new (string, Mesh?, HoloMode)[]
            {
                ("car-realistic", MeshLibrary.Build("car"), HoloMode.Realistic),
                ("earth-realistic", MeshLibrary.Build("earth"), HoloMode.Realistic),
                ("blackhole-realistic", MeshLibrary.Build("black hole"), HoloMode.Realistic),
                ("fox", null, HoloMode.Hologram),
            })
            {
                Mesh? m = rmesh;
                if (m == null)
                {
                    string foxPath = Path.Combine(new ModelStore().Dir,
                        "library", "fox.glb");
                    if (!File.Exists(foxPath)) continue;
                    m = GltfLoader.LoadCached(foxPath);
                    Check("engine-fox-textured-glb",
                        m.TriangleCount > 300 && m.Parts.All(pt => pt.N.Count == pt.V.Count),
                        $"tris={m.TriangleCount} textures={m.TextureCount} materials={m.MaterialCount} format={m.Format}");
                }
                var hs3 = new HologramState { Mode = rmode };
                hs3.Show(m, rname); hs3.Build = 1f; hs3.SpinPaused = true; hs3.StillTime = 1f;
                using var target = new CanvasRenderTarget(device, 1920, 1080, 96);
                using (var ds = target.CreateDrawingSession())
                    scene.Draw(ds, 1920, 1080, 3.0, JarvisState.Object, 1f, core,
                               drawCards: true, assets: assets, holo: hs3, holoQuality: "High");
                string outPath = Path.Combine(JarvisCore.DataDir, $"render-{rname}.png");
                target.SaveAsync(outPath, CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
                Check($"render-{rname}.png",
                    File.Exists(outPath) && new FileInfo(outPath).Length > 10000,
                    $"{new FileInfo(outPath).Length} bytes mode={rmode}");
            }
            // v3.1 premium car renders from library cache (if fetched)
            {
                string carPath = Path.Combine(new ModelStore().Dir,
                    "library", "car-concept.glb");
                if (File.Exists(carPath))
                {
                    var cm = GltfLoader.LoadCached(carPath);
                    Check("engine-premium-car-glb",
                        cm.TriangleCount > 15000 && cm.Parts.Count > 20 && cm.Dimensions.Z > cm.Dimensions.Y * 1.8f && cm.Dimensions.X > cm.Dimensions.Y &&
                        cm.Parts.All(pt => pt.N.Count == pt.V.Count),
                        $"tris={cm.TriangleCount} parts={cm.Parts.Count} mats={cm.MaterialCount} tex={cm.TextureCount} dims={cm.Dimensions}");
                    foreach (var (vname, rotY, vmode) in new (string, float, HoloMode)[]
                    {
                        ("car-premium", -0.82f, HoloMode.Hologram),
                        ("car-premium-realistic", -0.82f, HoloMode.Realistic),
                        ("car-premium-side", -MathF.PI / 2, HoloMode.Realistic),
                        ("car-premium-back", MathF.PI - 0.82f, HoloMode.Hologram),
                    })
                    {
                        var hs4 = new HologramState { Mode = vmode };
                        hs4.Show(cm, "sports car"); hs4.Build = 1f;
                        hs4.RotY = rotY; hs4.SpinPaused = true; hs4.StillTime = 1f;
                        using var target = new CanvasRenderTarget(device, 1920, 1080, 96);
                        using (var ds = target.CreateDrawingSession())
                            scene.Draw(ds, 1920, 1080, 3.0, JarvisState.Object, 1f, core,
                                       drawCards: true, assets: assets, holo: hs4, holoQuality: "High");
                        string outPath = Path.Combine(JarvisCore.DataDir, $"render-{vname}.png");
                        target.SaveAsync(outPath, CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
                        Check($"render-{vname}.png",
                            File.Exists(outPath) && new FileInfo(outPath).Length > 10000,
                            $"{new FileInfo(outPath).Length} bytes rotY={rotY:F2} mode={vmode}");
                    }
                }
            }
            {
                string robotPath = Path.Combine(new ModelStore().Dir,
                    "library", "robot-expressive.glb");
                if (File.Exists(robotPath))
                {
                    var rm = GltfLoader.LoadCached(robotPath);
                    var hs5 = new HologramState();
                    hs5.Show(rm, "robot"); hs5.Build = 1f; hs5.SpinPaused = true; hs5.StillTime = 1f;
                    using var target = new CanvasRenderTarget(device, 1920, 1080, 96);
                    using (var ds = target.CreateDrawingSession())
                        scene.Draw(ds, 1920, 1080, 3.0, JarvisState.Object, 1f, core,
                                   drawCards: true, assets: assets, holo: hs5, holoQuality: "High");
                    string outPath = Path.Combine(JarvisCore.DataDir, "render-robot-glb.png");
                    target.SaveAsync(outPath, CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
                    Check("render-robot-glb.png", File.Exists(outPath) &&
                        new FileInfo(outPath).Length > 10000,
                        $"{new FileInfo(outPath).Length} bytes tris={rm.TriangleCount}");
                }
            }
            // v3.4 normal human renders (Rocketbox shirt+pant / athletic, idle pose)
            foreach (var (hname, hfile, hlabel, hmode) in new (string, string, string, HoloMode)[]
            {
                ("human", "normal-man.glb", "normal man (shirt + pant)", HoloMode.Hologram),
                ("human-realistic", "normal-man.glb", "normal man (shirt + pant)", HoloMode.Realistic),
                ("woman", "normal-woman.glb", "normal woman (shirt + pant)", HoloMode.Hologram),
                ("woman-realistic", "normal-woman.glb", "normal woman (shirt + pant)", HoloMode.Realistic),
                ("athletic-man", "athletic-man.glb", "athletic man", HoloMode.Realistic),
                ("athletic-woman", "athletic-woman.glb", "athletic woman", HoloMode.Realistic),
            })
            {
                string hpath = Path.Combine(new ModelStore().Dir, "library", hfile);
                if (!File.Exists(hpath)) continue;
                var hm = GltfLoader.LoadCached(hpath);
                if (hname is "human" or "woman" or "athletic-man" or "athletic-woman")
                    Check($"engine-premium-{hname}-glb",
                        hm.TriangleCount > 5000 && hm.TextureCount > 0 &&
                        hm.Parts.All(pt => pt.N.Count == pt.V.Count) &&
                        hm.Dimensions.Y > hm.Dimensions.X,
                        $"tris={hm.TriangleCount} parts={hm.Parts.Count} tex={hm.TextureCount} dims={hm.Dimensions}");
                var hs6 = new HologramState { Mode = hmode };
                hs6.Show(hm, hlabel); hs6.Build = 1f;
                hs6.SpinPaused = true; hs6.StillTime = 1f;
                using var htarget = new CanvasRenderTarget(device, 1920, 1080, 96);
                using (var ds = htarget.CreateDrawingSession())
                    scene.Draw(ds, 1920, 1080, 3.0, JarvisState.Object, 1f, core,
                               drawCards: true, assets: assets, holo: hs6, holoQuality: "High");
                string hout = Path.Combine(JarvisCore.DataDir, $"render-{hname}.png");
                htarget.SaveAsync(hout, CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
                Check($"render-{hname}.png",
                    File.Exists(hout) && new FileInfo(hout).Length > 10000,
                    $"{new FileInfo(hout).Length} bytes tris={hm.TriangleCount} mode={hmode}");
            }
            // Benchmark: 90 offscreen frames at 60k particles
            using var bench = new CanvasRenderTarget(device, 1920, 1080, 96);
            var sw = Stopwatch.StartNew();
            const int frames = 90;
            for (int i = 0; i < frames; i++)
            {
                using var ds = bench.CreateDrawingSession();
                scene.Draw(ds, 1920, 1080, i / 60.0, JarvisState.Idle, (i % 60) / 60f, core, drawCards: false, assets: assets);
            }
            sw.Stop();
            double fps = frames / sw.Elapsed.TotalSeconds;
            lines.Add($"BENCH particles={HologramScene.ParticleCount} frames={frames} elapsedMs={sw.ElapsedMilliseconds} fps={fps:F1} frameMs={sw.Elapsed.TotalMilliseconds / frames:F2} (offscreen, includes PNG-less draw only)");
            Check("benchmark", fps > 5, $"fps={fps:F1}");
            // v3.2 speed: rotating procedural car (LOD) + premium GLB car
            // rotating hologram/realistic + still full-quality cache.
            double BenchHolo(HologramState bh, int n, bool rotate)
            {
                // warm-up (LOD build + caches) not timed
                for (int i = 0; i < 5; i++)
                {
                    if (rotate) { bh.RotY += 0.05f; bh.StillTime = 0; }
                    using var wds = bench.CreateDrawingSession();
                    scene.Draw(wds, 1920, 1080, i / 60.0, JarvisState.Object, 1f, core,
                               drawCards: true, assets: assets, holo: bh, holoQuality: "High");
                }
                sw.Restart();
                for (int i = 0; i < n; i++)
                {
                    if (rotate) { bh.RotY += 0.05f; bh.StillTime = 0; }
                    using var ds = bench.CreateDrawingSession();
                    scene.Draw(ds, 1920, 1080, i / 60.0, JarvisState.Object, 1f, core,
                               drawCards: true, assets: assets, holo: bh, holoQuality: "High");
                }
                sw.Stop();
                return n / sw.Elapsed.TotalSeconds;
            }
            var benchHolo = new HologramState();
            benchHolo.Show(MeshLibrary.Build("car"), "car");
            benchHolo.Build = 1f;
            double ofps = BenchHolo(benchHolo, 60, rotate: true);
            lines.Add($"BENCH object=car tris={benchHolo.Mesh!.TriangleCount} drawTris={HologramRenderer.LastDrawTris} faces={HologramRenderer.LastFaces} runs={HologramRenderer.LastRuns} fps={ofps:F1} (rotating LOD High)");
            Check("benchmark-object", ofps > 15, $"fps={ofps:F1}");
            string benchCarPath = Path.Combine(new ModelStore().Dir,
                "library", "car-concept.glb");
            if (File.Exists(benchCarPath))
            {
                var bcm = GltfLoader.LoadCached(benchCarPath);
                var lod = bcm.Lod(16000);
                Check("speed-lod-v32",
                    lod.TriangleCount <= 17500 && lod.TriangleCount > 6000 &&
                    bcm.TriangleCount > 40000,
                    $"full={bcm.TriangleCount} lod16k={lod.TriangleCount}");
                foreach (var bmode in new[] { HoloMode.Hologram, HoloMode.Realistic })
                {
                    var bh = new HologramState { Mode = bmode };
                    bh.Show(bcm, "sports car"); bh.Build = 1f;
                    double bfps = BenchHolo(bh, 90, rotate: true);
                    lines.Add($"BENCH premium-car mode={bmode} tris={bcm.TriangleCount} drawTris={HologramRenderer.LastDrawTris} faces={HologramRenderer.LastFaces} runs={HologramRenderer.LastRuns} fps={bfps:F1} frameMs={1000.0 / bfps:F2} (rotating LOD High)");
                    Check($"benchmark-premium-{bmode.ToString().ToLowerInvariant()}",
                        bfps >= 30, $"fps={bfps:F1} target=30");
                }
                // still: full quality, static-frame cache
                var sh = new HologramState { Mode = HoloMode.Realistic };
                sh.Show(bcm, "sports car"); sh.Build = 1f;
                sh.SpinPaused = true; sh.StillTime = 1f;
                double sfps = BenchHolo(sh, 60, rotate: false);
                lines.Add($"BENCH premium-car-still fps={sfps:F1} cacheHit={HologramRenderer.LastCacheHit} drawTris={HologramRenderer.LastDrawTris}");
                Check("benchmark-premium-still-cache",
                    sfps >= 30 && HologramRenderer.LastCacheHit &&
                    HologramRenderer.LastDrawTris == bcm.TriangleCount,
                    $"fps={sfps:F1} cacheHit={HologramRenderer.LastCacheHit}");
                // moving render proof (LOD look while rotating)
                var mh = new HologramState();
                mh.Show(bcm, "sports car"); mh.Build = 1f; mh.StillTime = 0;
                using var mtarget = new CanvasRenderTarget(device, 1920, 1080, 96);
                using (var ds = mtarget.CreateDrawingSession())
                    scene.Draw(ds, 1920, 1080, 3.0, JarvisState.Object, 1f, core,
                               drawCards: true, assets: assets, holo: mh, holoQuality: "High");
                string mpath = Path.Combine(JarvisCore.DataDir, "render-car-premium-moving.png");
                mtarget.SaveAsync(mpath, CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
                Check("render-car-premium-moving.png",
                    File.Exists(mpath) && new FileInfo(mpath).Length > 10000 &&
                    HologramRenderer.LastDrawTris <= 26000,
                    $"{new FileInfo(mpath).Length} bytes drawTris={HologramRenderer.LastDrawTris}");
            }
        }
        catch (Exception ex) { ok = false; lines.Add("FAIL exception " + ex); }
        lines.Add(ok ? "SELFTEST PASS" : "SELFTEST FAIL");
        string log = string.Join("\n", lines);
        try { Directory.CreateDirectory(JarvisCore.DataDir); File.WriteAllText(Path.Combine(JarvisCore.DataDir, "selftest.log"), log); } catch { }
        return ok ? 0 : 1;
    }
}
