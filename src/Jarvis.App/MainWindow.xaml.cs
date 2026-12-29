using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Jarvis.App;

public sealed partial class MainWindow : Window
{
    readonly HologramScene _scene = new();
    CanvasBitmap? _core;
    SceneAssets? _assets;
    JarvisState _state = JarvisState.Idle;
    float _morph, _morphTarget;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    CancellationTokenSource? _askCts;
    int _questionGen; // v5.4 question re-entrancy: latest question wins
    int _speakGen;    // v5.4 speech race: latest reply wins
    readonly WheelGate _wheelGate = new(); // v5.4 wheel 4x fix
    DateTime _wakeFailUntil = DateTime.MinValue; // wake mic loop backoff
    int _wakeFailCount;
    readonly VoiceService _voice = new();
    VoiceSettings _voiceSettings = VoiceSettings.Load();
    bool _spaceHeld, _wakeArmed;
    ToolExecutor? _tools;
    readonly HologramState _holo = new();
    // v5.2 avatar centre (default off, blue core stays default)
    readonly AvatarAnimator _avatar = new();
    readonly HologramState _avatarHolo = new();
    readonly Dictionary<string, Mesh> _avatarMeshes = new();
    volatile float _micLevel;
    HologramSettings _holoSettings = HologramSettings.Load();
    readonly ModelStore _models = new();
    readonly ApprovalQueue _approvals = new(); // H2 FIFO, one shown
    readonly MemoryStore _memory = new();
    readonly TaskStore _taskStore = new();
    readonly SkillStore _skills = new();
    AgentSettings _agentSettings = AgentSettings.Load();
    CancellationTokenSource? _agentCts;
    bool _agentRunning;
    // Milestone 8 production state
    ProdSettings _prod = ProdSettings.Load();
    // v2.4 window mode state
    bool _isFullScreen = true;
    // v2.5 chat panel state
    volatile bool _chatOpen = true;
    bool _chatAtBottom = true, _chatHover; // v2.6.3 wheel scroll
    Border? _thinkingBubble;
    TextBlock? _thinkingText;
    int _thinkingDots;
    bool _applyingWindowMode;
    DateTime _lastBoundsSave = DateTime.MinValue;
    string _effectiveQuality = "High";
    double _fpsEma;
    DateTime _lastQualityCheck = DateTime.MinValue;
    ToolExecutor Tools => _tools ??= new ToolExecutor(approver: AskApprovalAsync);
    // v2.7 Top5 state
    readonly TrayHotkeyService _tray = new();
    bool _reallyQuit, _hiddenToTray, _wakePausedBattery;
    bool _draggingHolo; bool _panningHolo; Windows.Foundation.Point _dragLast; DateTime _lastTap = DateTime.MinValue;
    // v4.2 dictation anywhere state
    bool _dictating;
    bool _micTest; // v5.8.2 Settings mic test: transcribe only, no command
    // Call Mode (next version) state (continuous conversation)
    bool _callActive;
    volatile bool _incomingVisible; // UI-thread cached; OnUpdate game-loop must never touch XAML (v5.9.6 crash 0x8001010E)
    bool _callMuted;
    bool _avatarWasOnBeforeCall;
    string _incomingKind = "", _incomingReason = "";
    List<string> _fileMatches = new(); // v5.9.3 file finder
    int _flashcardLesson; // v5.9.5 study flashcard
    DateTime _lastBatteryWarn = DateTime.MinValue; // v5.9.6
    System.Threading.CancellationTokenSource? _ringCts;
    int _callSilences;
    string _lastCallHeard = "";
    readonly CallAdaptStore _callStore = new();
    // v4.5 provider picker: per-provider model text kept while switching;
    // key box is cleared on switch so a key never lands on wrong provider.
    readonly Dictionary<string, string> _uiModels = new();
    string _uiProvider = "gemini";
    bool _loadingProviderUi;
    static int ProviderIndex(string id) =>
        Math.Max(0, Array.FindIndex(AiProviders.All, x => x.Id == id));
    static string ProviderIdAt(int index) =>
        AiProviders.All[Math.Clamp(index, 0, AiProviders.All.Length - 1)].Id;
    string KeyStateText(BrainSettings bs)
    {
        var def = AiProviders.ById(_uiProvider);
        string saved = bs.SavedProviderIds().Count == 0 ? "none"
            : string.Join(", ", bs.SavedProviderIds()
                .Select(id => AiProviders.ById(id).Display));
        return $"{def.Display} key: {(bs.HasKeyFor(def.Id) ? "saved •••• (encrypted)" : "not saved yet")}" +
               $"  ·  keys saved: {saved}  ·  {AiVision.CapabilityText(
                   new BrainSettings(bs.Dir) { Provider = def.Id, Models = bs.Models })}";
    }
    void RefreshProviderUi(BrainSettings bs)
    {
        var def = AiProviders.ById(_uiProvider);
        GeminiModelBox.Header = $"{def.Display} model";
        GeminiModelBox.Text = _uiModels.TryGetValue(def.Id, out string? m)
            ? m : bs.ModelFor(def.Id);
        KeyBox.Header = $"{def.Display} API key ({def.KeyHint})";
        KeyBox.Password = "";
        CustomBaseUrlBox.Visibility = def.Id == "custom"
            ? Visibility.Visible : Visibility.Collapsed;
        KeyState.Text = KeyStateText(bs);
    }
    void OnProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingProviderUi || ProviderBox.SelectedIndex < 0) return;
        _uiModels[_uiProvider] = GeminiModelBox.Text.Trim();
        _uiProvider = ProviderIdAt(ProviderBox.SelectedIndex);
        RefreshProviderUi(BrainSettings.Load());
    }
    void OnDeleteProviderKey(object sender, RoutedEventArgs e)
    {
        var bs = BrainSettings.Load();
        bs.DeleteKeyFor(_uiProvider);
        KeyBox.Password = "";
        KeyState.Text = KeyStateText(bs);
        SettingsStatus.Text =
            $"{AiProviders.ById(_uiProvider).Display} key deleted, Sir. " +
            "Other provider keys untouched.";
    }
    void OnSetupProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingProviderUi || SetupProviderBox.SelectedIndex < 0) return;
        var bs = BrainSettings.Load();
        string id = ProviderIdAt(SetupProviderBox.SelectedIndex);
        var def = AiProviders.ById(id);
        SetupModelBox.Header = $"{def.Display} model";
        SetupModelBox.Text = bs.ModelFor(id);
        SetupKeyBox.Header =
            $"Paste {def.Display} API key ({def.KeyHint}, stored encrypted)";
        SetupKeyBox.Password = "";
        SetupCustomUrlBox.Visibility = id == "custom"
            ? Visibility.Visible : Visibility.Collapsed;
        if (id == "custom") SetupCustomUrlBox.Text = bs.CustomBaseUrl;
    }
    IntPtr _dictationTarget;
    string _dictationTargetTitle = "";

    Task<bool> AskApprovalAsync(ApprovalRequest req)
    {
        // H2: queue FIFO — a click can only resolve the shown request.
        var (item, becameCurrent) = _approvals.Enqueue(req);
        if (becameCurrent) ShowApproval(item);
        return item.Tcs.Task;
    }
    void ShowApproval(ApprovalQueue.Item item)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            int queued = _approvals.Pending - 1;
            ApprovalText.Text = $"Level {item.Req.Level} action:\n{item.Req.Summary}\n\nTarget: {item.Req.Target}" +
                (queued > 0 ? $"\n\n({queued} more approval(s) waiting)" : "");
            ApprovalPanel.Visibility = Visibility.Visible;
            _state = JarvisState.Thinking;
        });
    }
    void ResolveApproval(bool ok)
    {
        var next = _approvals.ResolveCurrent(ok);
        if (next != null) ShowApproval(next);
        else ApprovalPanel.Visibility = Visibility.Collapsed;
    }
    void EmergencyStopUi()
    {
        EmergencyStop.StopAll();
        _approvals.DenyAll(); // H2: every queued approval denied
        ApprovalPanel.Visibility = Visibility.Collapsed;
        try { _voice.StopSpeaking(); _voice.CancelListening(); } catch { }
        if (_callActive) EndCall(speak: false);
        _state = JarvisState.Idle;
        SetReply("[System] Emergency stop, Sir. Sob kaj cancel.",
                 "Emergency stop, Sir. Sob system-control kaj cancel.");
        JarvisCore.Log("emergency stop UI");
    }
    void OnApprove(object sender, RoutedEventArgs e) => ResolveApproval(true);
    void OnDeny(object sender, RoutedEventArgs e) => ResolveApproval(false);
    DateTime _lastLevelUi = DateTime.MinValue;

    public MainWindow()
    {
        JarvisCore.Log("mainwindow ctor start");
        try { InitializeComponent(); JarvisCore.Log("mainwindow xaml ok"); }
        catch (Exception ex) { JarvisCore.Log("mainwindow xaml FAIL: " + ex); throw; }
        try { AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "jarvis.ico")); } catch { }
        JarvisTheme.Blue = _prod.Theme != "orange"; // v2.3 default blue
        ApplyOverlayTheme();
        // v2.4: full screen first time / remembered choice after that.
        // --window / --fullscreen launch args override + persist.
        bool startFull = Program.StartFullScreenOverride ?? _prod.StartFullScreen;
        ApplyWindowMode(startFull, persist: true);
        InitChatPanel();
        InitScrollHandlers();
        InitTop5();
        AppWindow.Changed += OnAppWindowChanged;
        Closed += (s, e) =>
        {
            SaveWindowBounds(force: true);
            try { WebModels.ClearTempModels(_models); } catch { }
        };
        _timer.Tick += (s, e) => RefreshCards();
        _timer.Start();
        RefreshCards();
        _voice.Level += OnVoiceLevel;
        _voice.UtteranceReady += OnUtterance;
        _voice.Error += msg => DispatcherQueue.TryEnqueue(() =>
        {
            if (_state == JarvisState.Listening) _state = JarvisState.Idle;
            ReplyText.Text = "[Voice] " + msg;
            if (_callActive) { EndCall(speak: false); return; }
            // v5.4 wake mic loop fix: a failing mic (no device / no
            // permission) must not re-arm in a tight loop. Back off
            // 5s, 15s, 30s... and only then retry wake.
            _wakeArmed = false;
            _wakeFailCount++;
            _wakeFailUntil = DateTime.Now.AddSeconds(
                Math.Min(60, 5 * _wakeFailCount));
            _ = Task.Delay(TimeSpan.FromSeconds(
                    Math.Min(60, 5 * _wakeFailCount)))
                .ContinueWith(_ => DispatcherQueue.TryEnqueue(MaybeRestartWake));
        });
        _voice.PlaybackFinished += () => DispatcherQueue.TryEnqueue(() =>
        {
            if (_state == JarvisState.Speaking) _state = _holo.Active ? JarvisState.Object : JarvisState.Idle;
            if (_callActive) CallRelisten(); // next call turn
            else MaybeRestartWake();
        });
        // Call Mode: barge-in watch while speaking, silence prompt
        _voice.PlaybackStarted += () => DispatcherQueue.TryEnqueue(() =>
        {
            if (_callActive)
            {
                SetCallState(CallState.Speaking);
                _voice.StartBargeWatch();
            }
        });
        _voice.BargeInDetected += () => DispatcherQueue.TryEnqueue(() =>
        {
            if (!_callActive) return;
            _callSilences = 0;
            _avatar.NotifyBargeIn(); // avatar reacts: mouth shut, haan bolo
            SetCallState(CallState.Listening);
            ReplyText.Text = "[Call] Sun raha hu, Sir — bolo.";
        });
        _voice.CallSegmentEmpty += () => DispatcherQueue.TryEnqueue(() =>
        {
            if (!_callActive) return;
            // Barge-watch mic teardown right after a reply ends is
            // a turn transition, not user silence.
            if (CallMode.State == CallState.Speaking)
            { CallRelisten(); return; }
            _callSilences++;
            if (_callSilences >= 3)
            {
                EndCall(speak: false);
                SetReply("[Call] Awaz nahi aayi, Sir. Call band kar diya. " +
                         "Phir baat karni ho to 📞 dabao.",
                         "Awaz nahi aayi, Sir. Call band kar diya.");
            }
            else
            {
                ReplyText.Text = "[Call] Sun raha hu, Sir — kuch bolo, " +
                    "ya 'call band karo' bolo.";
                CallRelisten();
            }
        });
        _effectiveQuality = _prod.SafeMode ? "Low" : _holoSettings.Quality;
        _holo.Mode = _holoSettings.Mode == "realistic" ? HoloMode.Realistic : HoloMode.Hologram;
        if (_holoSettings.AvatarMode) _ = SetAvatarAsync(true, null);
        _voice.WakeSegmentEmpty += () => DispatcherQueue.TryEnqueue(MaybeRestartWake);
        PhoneControl.Handler = async text =>
        {
            // v5.4: safety-setting/credential/code/update commands are
            // PC-only, never from the phone (even with approval).
            if (PhoneGuard.BlockedFromPhone(text))
                return LangMirror.Pick(text, "This cannot be done from the phone, Sir. Please do it on the PC (settings/permission/code/update are PC-only).", "Ye phone se nahi hoga, Sir. PC par khud karo (settings/permission/code/update PC-only hai).", "Eta phone theke hobe na, Sir. PC te nije koro (settings/permission/code/update PC-only).");
            // H3: permission/mail/post/trade from phone needs PC Approve.
            if (PhoneGuard.NeedsPcApproval(text) &&
                !await ConfirmAsync("phone_pc_approval",
                    $"Phone theke request: \"{text}\"\nPC te Approve korle tobei hobe.",
                    "phone request"))
                return LangMirror.Pick(text, "No approval received on the PC, Sir. This cannot be done from the phone.", "PC par approval nahi mila, Sir. Phone se ye nahi hoga.", "PC te approval pai nai, Sir. Phone theke eta hobe na.");
            if (PriceIntent.Parse(text) is { } phonePrice)
                return await PriceAnswer.AnswerAsync(phonePrice);
            if (await BrainV51.TryHandleAsync(text, AskApprovalAsync) is { } b51p)
                return b51p.reply;
            if (await BrainV5.TryHandleAsync(text, AskApprovalAsync) is { } b5p)
                return b5p.reply;
            if (await Training.TryHandleAsync(text, AskApprovalAsync) is { } trp)
                return trp.reply;
            if (await V48.TryHandleAsync(text, AskApprovalAsync) is { } v48p)
                return v48p.reply;
            if (await V47.TryHandleAsync(text, AskApprovalAsync) is { } v47p)
                return v47p.reply;
            var hitSc = await SystemControl.TryHandleAsync(text, AskApprovalAsync,
                async prompt => { var r = await new BrainRouter().AskAsync(prompt, JarvisCore.RecentHistory()); return (r.Text, r.Brain); });
            if (hitSc != null) return hitSc.Value.reply;
            var hit9 = await Assistant9.TryHandleAsync(text, AskApprovalAsync,
                async prompt => { var r = await new BrainRouter().AskAsync(prompt, JarvisCore.RecentHistory()); return (r.Text, r.Brain); });
            if (hit9 != null && hit9.Value.reply != "__SCREEN_CONTEXT__") return hit9.Value.reply;
            var hit = await Assistant10.TryHandleAsync(text, AskApprovalAsync,
                async prompt => { var r = await new BrainRouter().AskAsync(prompt, JarvisCore.RecentHistory()); return (r.Text, r.Brain); });
            if (hit != null) return hit.Value.reply;
            if (BrainRouter.LocalIntent(text) is string local) return local;
            var br = await new BrainRouter().AskAsync(text, JarvisCore.RecentHistory());
            return ToolSuggestion.Sanitize(br.Text,
                "Sir, I did not get a proper answer. Please say it again.");
        };
        if (AssistantSettings.Load().PhoneEnabled) PhoneControl.Start();
        CodingWatcher.Notify += msg => DispatcherQueue.TryEnqueue(() =>
            SetReply("[Coding] " + msg, msg));
        MaybeRestartWake(); // v2.7 wake default ON, battery/safe-mode guarded
        // Dead-brain fix: start Ollama hidden in background if installed
        // (no-op if absent/remote); offline+web fallback cover the rest.
        OllamaLauncher.WarmUp(BrainSettings.Load());
        // v5.9.1 morning briefing on open: once per day, spoken+shown.
        _ = Task.Run(async () =>
        {
            await Task.Delay(4000);
            DispatcherQueue.TryEnqueue(() => _ = MaybeMorningBriefingAsync());
        });
        // v5.1: auto daily benchmark once per day (silent, background).
        _ = Task.Run(() => { try { BrainV51.MaybeAutoBenchmark(); } catch { } });
        if (_prod.SafeMode)
            ReplyText.Text = "[Local] Safe mode ON, Sir. Wake word off, low quality. " +
                             "Say 'safe mode off' to return to normal.";
        // Task recovery: interrupted tasks are offered, never auto-resumed.
        try
        {
            int interrupted = _taskStore.MarkInterrupted();
            if (interrupted > 0 && _taskStore.LatestInterrupted() is { } last)
                ReplyText.Text = $"[Agent] Interrupted task '{last.plan.Title}' found, Sir. " +
                                 "Say 'resume task' to continue it, or 'list tasks'.";
        }
        catch { }
        // v5.8.2 brain check EVERY launch (dynamo reinstall bug:
        // setup silently skipped / no sign brain was ready).
        // Not ready -> wizard. Ready -> clear status line.
        _ = CheckBrainOnLaunchAsync();
    }

    // ---- v2.4 window mode / full screen ----
    // Full screen: hologram room, no title bar. Window: normal title bar
    // (min/max/close), resizable, scene letterboxed by Viewbox Uniform.
    // Choice + bounds persist in production-settings.json.
    void ApplyWindowMode(bool fullScreen, bool persist = true)
    {
        _applyingWindowMode = true;
        try
        {
            if (!fullScreen && _isFullScreen) { /* leaving full screen */ }
            if (fullScreen && !_isFullScreen) SaveWindowBounds(force: true);
            _isFullScreen = fullScreen;
            if (fullScreen)
            {
                ExtendsContentIntoTitleBar = true;
                AppWindow.SetPresenter(
                    Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen);
            }
            else
            {
                ExtendsContentIntoTitleBar = false; // normal title bar
                AppWindow.SetPresenter(
                    Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped);
                if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter op)
                {
                    op.IsResizable = true;
                    op.IsMaximizable = true;
                    op.IsMinimizable = true;
                    if (op.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
                        op.Restore();
                }
                // Restore saved bounds (clamped to work area) or centred default.
                var work = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
                    AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
                var b = WindowModePolicy.ClampBounds(
                    _prod.WindowX, _prod.WindowY, _prod.WindowWidth, _prod.WindowHeight,
                    work.X, work.Y, work.Width, work.Height);
                AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(b.x, b.y, b.w, b.h));
                _prod.WindowX = b.x; _prod.WindowY = b.y;
                _prod.WindowWidth = b.w; _prod.WindowHeight = b.h;
            }
            Title = "Jarvis";
            try { WindowToggleButton.Content =
                fullScreen ? "⛶ Window" : "⛶ Full screen"; } catch { }
            if (persist)
            {
                _prod.StartFullScreen = fullScreen;
                _prod.Save();
            }
            JarvisCore.Log($"windowMode={(fullScreen ? "fullscreen" : "window")} " +
                $"pos={AppWindow.Position.X},{AppWindow.Position.Y} " +
                $"size={AppWindow.Size.Width}x{AppWindow.Size.Height}");
        }
        catch (Exception ex) { JarvisCore.Log("windowMode FAIL: " + ex.Message); }
        finally { _applyingWindowMode = false; }
    }
    void ToggleWindowMode() => ApplyWindowMode(WindowModePolicy.Toggle(_isFullScreen));
    void SaveWindowBounds(bool force = false)
    {
        try
        {
            if (_isFullScreen || _applyingWindowMode) return;
            if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter op &&
                op.State != Microsoft.UI.Windowing.OverlappedPresenterState.Restored)
                return; // minimized/maximized: keep last restored bounds
            if (!force && (DateTime.Now - _lastBoundsSave).TotalMilliseconds < 800) return;
            _lastBoundsSave = DateTime.Now;
            _prod.WindowX = AppWindow.Position.X;
            _prod.WindowY = AppWindow.Position.Y;
            _prod.WindowWidth = AppWindow.Size.Width;
            _prod.WindowHeight = AppWindow.Size.Height;
            _prod.StartFullScreen = false;
            _prod.Save();
        }
        catch { }
    }
    void OnAppWindowChanged(Microsoft.UI.Windowing.AppWindow sender,
        Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
    {
        if (_applyingWindowMode || _isFullScreen) return;
        if (!args.DidPositionChange && !args.DidSizeChange) return;
        // Enforce sensible minimum size in window mode.
        if (AppWindow.Size.Width < WindowModePolicy.MinWidth ||
            AppWindow.Size.Height < WindowModePolicy.MinHeight)
        {
            _applyingWindowMode = true;
            try
            {
                AppWindow.Resize(new Windows.Graphics.SizeInt32(
                    Math.Max(AppWindow.Size.Width, WindowModePolicy.MinWidth),
                    Math.Max(AppWindow.Size.Height, WindowModePolicy.MinHeight)));
            }
            catch { }
            finally { _applyingWindowMode = false; }
        }
        SaveWindowBounds();
    }

    int _heartbeats;
    // Cards/clock/battery/memory are drawn live by the scene (textured glass).
    int _monitorTicks;
    MonitorSnapshot? _monitorPrev;
    DateTime _monitorLastAlert = DateTime.MinValue;
    void MonitorCheck()
    {
        try
        {
            var settings = MonitorSettings.Load();
            if (!settings.Enabled) { _monitorPrev = null; return; }
            int batt = -1; bool charging = false;
            try
            {
                var report = Windows.Devices.Power.Battery.AggregateBattery.GetReport();
                if (report.FullChargeCapacityInMilliwattHours is int full && full > 0 &&
                    report.RemainingCapacityInMilliwattHours is int rem)
                    batt = (int)(100L * rem / full);
                charging = report.Status ==
                    Windows.System.Power.BatteryStatus.Charging;
            }
            catch { }
            int ports = 0;
            try
            {
                ports = System.Net.NetworkInformation.IPGlobalProperties
                    .GetIPGlobalProperties().GetActiveTcpListeners().Length;
            }
            catch { }
            string? newest = null;
            try
            {
                string dl = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile), "Downloads");
                newest = Directory.EnumerateFiles(dl)
                    .Select(f => new FileInfo(f))
                    .OrderByDescending(f => f.LastWriteTime)
                    .FirstOrDefault()?.Name;
            }
            catch { }
            string? nextCal = null;
            try
            {
                var upcoming = Briefing.UpcomingCalendar(1);
                if (upcoming.Count > 0 &&
                    upcoming[0].When - DateTimeOffset.Now < TimeSpan.FromHours(2))
                    nextCal = upcoming[0].Title + " " +
                              upcoming[0].When.ToLocalTime().ToString("h:mm tt");
            }
            catch { }
            var now = new MonitorSnapshot(batt, charging, ports, newest, nextCal);
            var alerts = MonitorLogic.Decide(settings, _monitorPrev, now);
            _monitorPrev = now;
            if (alerts.Count > 0 &&
                (DateTime.Now - _monitorLastAlert).TotalMinutes > 10)
            {
                _monitorLastAlert = DateTime.Now;
                string msg = string.Join(" ", alerts);
                SetReply("[Monitor] " + msg, msg);
                JarvisCore.Log("monitor alert: " + msg);
            }
        }
        catch { }
    }
    void RefreshCards()
    {
        if (++_monitorTicks % 480 == 0) MonitorCheck(); // ~every 2 min
        if (++_heartbeats <= 5) JarvisCore.Log("heartbeat " + _heartbeats);
        // reply strip show/hide + hide hologram label while reply shown
        if (_thinkingText != null)
            _thinkingText.Text = "Jarvis is thinking" + new string('.', 1 + (_thinkingDots++ % 3));
        UpdateWakeIndicator();
        // Old structure: top toolbar + MODEL INFO panel for normal
        // objects; solar scene has its own structure instead.
        bool holoUi = _holo.Active;
        HoloToolbar.Visibility = holoUi && !_holo.IsSolar ? Visibility.Visible : Visibility.Collapsed;
        HoloInfoPanel.Visibility = holoUi && !_holo.IsSolar && _holo.InfoVisible
            ? Visibility.Visible : Visibility.Collapsed;
        if (holoUi && _holo.Mesh != null)
        {
            ModeButton.Content = _holo.Mode == HoloMode.Realistic ? "Hologram" : "Realistic";
            string info = _holo.Mesh.InfoText() +
                $"\nMode: {_holo.Mode}   View: {_holo.ViewName}";
            if (HoloInfoText.Text != info) HoloInfoText.Text = info;
        }
        bool hasReply = ReplyText.Text.Length > 0;
        ReplyStrip.Visibility = hasReply ? Visibility.Visible : Visibility.Collapsed;
        _holo.SuppressLabel = hasReply;
        // v5.9.6 charger reminder: battery <30% discharging, 30 min gap.
        try
        {
            if ((DateTime.Now - _lastBatteryWarn).TotalMinutes > 30 &&
                !_callActive)
            {
                int bp = Windows.System.Power.PowerManager.RemainingChargePercent;
                bool chg = Windows.System.Power.PowerManager.BatteryStatus !=
                           Windows.System.Power.BatteryStatus.Discharging;
                if (!chg && bp >= 0 && bp < 30)
                {
                    _lastBatteryWarn = DateTime.Now;
                    string warn = $"Battery {bp}% hai, Sir — charger lagao.";
                    ReplyText.Text = "[PC] " + warn;
                    SpeakReply(warn);
                }
            }
        }
        catch { }
        try
        {
            foreach (var (id, title) in new ToolStore().DueReminders())
            {
                new ToolStore().MarkNotified(id);
                bool important = title.Contains("important", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("urgent", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("class", StringComparison.OrdinalIgnoreCase);
                if (ShowIncomingCall("reminder", "Reminder: " + title, important))
                    continue; // Accept = call, Decline = message + snooze
                ReplyText.Text = "[Reminder] " + title + ", Sir.";
                _state = JarvisState.Thinking;
                SpeakReply("Reminder, Sir: " + title);
            }
        }
        catch { }
    }

    void OnCreateResources(CanvasAnimatedControl sender, CanvasCreateResourcesEventArgs args)
    {
        JarvisCore.Log("create resources");
        args.TrackAsyncAction(LoadCore(sender).AsAsyncAction());
    }
    async Task LoadCore(CanvasAnimatedControl sender)
    {
        try
        {
            JarvisCore.Log("loadcore start");
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", "core-alpha.png");
            if (File.Exists(path)) _core = await CanvasBitmap.LoadAsync(sender, path);
            JarvisCore.Log("core image loaded");
            _assets = await SceneAssets.Load(sender);
            JarvisCore.Log("scene assets loaded ready=" + _assets.Ready);
        }
        catch (Exception ex) { JarvisCore.Log("loadcore FAIL: " + ex); }
    }

    void OnUpdate(ICanvasAnimatedControl sender, CanvasAnimatedUpdateEventArgs args)
    {
        try { OnUpdateInner(sender, args); }
        catch (Exception ex) { if (!_updateFailLogged) { _updateFailLogged = true; JarvisCore.Log("update FAIL: " + ex); } }
    }
    bool _updateFailLogged;
    void OnUpdateInner(ICanvasAnimatedControl sender, CanvasAnimatedUpdateEventArgs args)
    {
        float dt = (float)args.Timing.ElapsedTime.TotalSeconds;
        _morph += Math.Clamp(_morphTarget - _morph, -dt * 0.7f, dt * 0.7f);
        _holo.AutoRotate = _holoSettings.AutoRotate;
        _holo.Update(dt);
        if ((_holoSettings.AvatarMode || _callActive ||
             _incomingVisible) && _avatarHolo.Active)
        {
            _avatar.CallModeOn = _callActive;
            _avatar.Update(dt, _state, _voice.CurrentAmplitude, _micLevel);
            _avatar.ApplyTo(_avatarHolo);
        }
        // M8 auto quality: FPS EMA + battery, user setting is the ceiling.
        if (dt > 0.001f && dt < 1f)
        {
            double fps = 1.0 / dt;
            _fpsEma = _fpsEma == 0 ? fps : _fpsEma * 0.95 + fps * 0.05;
        }
        if (_prod.AutoQuality && !_prod.SafeMode &&
            (DateTime.Now - _lastQualityCheck).TotalSeconds > 5)
        {
            _lastQualityCheck = DateTime.Now;
            int batt = -1; bool charging = true;
            try
            {
                batt = Windows.System.Power.PowerManager.RemainingChargePercent;
                charging = Windows.System.Power.PowerManager.BatteryStatus !=
                           Windows.System.Power.BatteryStatus.Discharging;
            }
            catch { }
            string next = QualityPolicy.Decide(_holoSettings.Quality,
                _effectiveQuality, _fpsEma, batt, charging);
            if (next != _effectiveQuality)
            {
                JarvisCore.Log($"auto quality {_effectiveQuality}->{next} fps={_fpsEma:F0} batt={batt} charging={charging}");
                _effectiveQuality = next;
            }
        }
    }

    // Cached on UI thread: OnDraw runs on Win2D game-loop thread and must
    // never touch XAML controls (AskBox.Text there threw COM 0x8001010E
    // wrong-thread and crashed the exe on launch in v1.7.0.0).
    volatile string _askTextCache = "";
    void OnAskTextChanged(object sender, Microsoft.UI.Xaml.Controls.TextChangedEventArgs e) =>
        _askTextCache = AskBox.Text;

    int _draws;
    void OnDraw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
    {
        try
        {
            if (++_draws <= 3) JarvisCore.Log($"draw {_draws} size={sender.Size.Width}x{sender.Size.Height} assets={_assets != null}");
            var size = sender.Size;
            _scene.Draw(args.DrawingSession, (float)size.Width, (float)size.Height,
                args.Timing.TotalTime.TotalSeconds, _state, _morph, _core, drawCards: true, reply: "", assets: _assets, pillText: _askTextCache.Length == 0 ? "Ask Jarvis anything" : "", holo: _holo.Active && !_callActive ? _holo : ((_holoSettings.AvatarMode || _callActive) && _avatarHolo.Active ? _avatarHolo : _holo), holoQuality: _effectiveQuality, particleLimit: QualityPolicy.ParticleBudget(_effectiveQuality), hideRightCards: _chatOpen);
            if (_draws <= 3) JarvisCore.Log("draw ok " + _draws);
        }
        catch (Exception ex) { if (_draws <= 3) JarvisCore.Log("draw FAIL: " + ex); }
    }

    void Send() => SendQuestion(AskBox.Text.Trim());

    async void SendQuestion(string q)
    {
        if (q.Length == 0) return;
        // v5.4 re-entrancy: a new question supersedes the previous
        // one. The old flow checks its generation after awaits and
        // quietly stops instead of overwriting the new reply/state.
        int gen = ++_questionGen;
        bool Stale() => gen != _questionGen;
        AskBox.Text = "";
        // v2.6.2 typo-tolerant commands: safe corrections just run
        // ('setting' -> settings); destructive/ambiguous ask first.
        var fuzzy = Fuzzy.Normalize(q);
        if (fuzzy.Confirm is string confirmMsg)
        {
            if (!ChatPanelPolicy.IsSensitiveText(q)) AppendChat("user", q);
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", confirmMsg);
            SetReply("[Local] " + confirmMsg, confirmMsg);
            _state = JarvisState.Speaking; SpeakReply(confirmMsg); return;
        }
        string originalQ = q;
        q = fuzzy.Text;
        _understoodNote = fuzzy.Changed &&
            q.ToLowerInvariant() != originalQ.Trim().ToLowerInvariant()
            ? q : null;
        string low = q.ToLowerInvariant();
        // Call Mode commands first (exact phrases only). Works
        // typed, wake-word, push-to-talk and inside a call.
        if (CallMode.IsStartCommand(originalQ) || CallMode.IsStartCommand(q))
        {
            if (!ChatPanelPolicy.IsSensitiveText(originalQ))
                AppendChat("user", originalQ);
            StartCall();
            return;
        }
        if (_callActive && (CallMode.IsEndCommand(originalQ) ||
                            CallMode.IsEndCommand(q)))
        {
            AppendChat("user", originalQ);
            EndCall(speak: true);
            return;
        }
        // v5.9.6 PC health.
        if (PcHealth.Parse(originalQ) != null)
        {
            AppendChat("user", originalQ);
            string healthReply = PcHealth.Report();
            JarvisCore.SaveChat("user", originalQ);
            JarvisCore.SaveChat("jarvis", healthReply);
            SetReply("[PC] " + healthReply.Split('\n')[1], healthReply);
            _state = JarvisState.Speaking;
            SpeakReply(healthReply.Split('\n')[1]);
            return;
        }
        // v5.9.5 study mode plus (lessons/quiz/flashcard/mistakes).
        if (StudyPlus.Parse(originalQ) is string studyCmd)
        {
            AppendChat("user", originalQ);
            var prog = StudyMode.Progress();
            string studyReply = studyCmd switch
            {
                "menu" => StudyPlus.Menu(prog.done, prog.quizOk, prog.next),
                "progress" => $"Progress, Sir: {prog.done}/14 lessons, {prog.quizOk} quiz correct. Next lesson {prog.next}. Progress saved hai.",
                "flashcard" => "Flashcard, Sir:\nFront: " +
                    StudyPlus.Flashcard(prog.next).front +
                    "\nSoch ke bolo 'answer dikhao', ya 'lesson " + prog.next + "' padho.",
                "quiz" => StudyMode.LessonText(prog.next),
                "mistakes" => _callStore.NotebookText(),
                _ => StudyPlus.Menu(prog.done, prog.quizOk, prog.next),
            };
            if (studyCmd == "quiz") StudyMode.SetQuiz(prog.next);
            if (studyCmd == "flashcard") _flashcardLesson = prog.next;
            JarvisCore.SaveChat("user", originalQ);
            JarvisCore.SaveChat("jarvis", studyReply);
            SetReply("[Study] " + studyReply.Split('\n')[0], studyReply);
            _state = JarvisState.Speaking;
            SpeakReply(studyReply.Split('\n')[0]);
            return;
        }
        if (low.Trim().TrimEnd('.', '!', '?') is "answer dikhao" or "show answer"
            && _flashcardLesson > 0)
        {
            string back = "Answer, Sir: " + StudyPlus.Flashcard(_flashcardLesson).back;
            _flashcardLesson = 0;
            AppendChat("user", originalQ);
            JarvisCore.SaveChat("user", originalQ);
            JarvisCore.SaveChat("jarvis", back);
            SetReply("[Study] " + back.Split('\n')[0], back);
            _state = JarvisState.Speaking;
            SpeakReply(back.Split('\n')[0]);
            return;
        }
        // v5.9.4 clipboard helper: approval, chat only, never send.
        if (ClipboardHelper.Parse(originalQ) is { } clipReq)
        {
            AppendChat("user", originalQ);
            if (!await ConfirmAsync("clipboard_read",
                    "Read your clipboard text now and " + clipReq.action +
                    " it here in chat (never sent anywhere)",
                    "Clipboard"))
            {
                SetReply("[Clipboard] Theek hai, Sir. Clipboard nahi padha.",
                         "Theek hai, Sir. Clipboard nahi padha.");
                return;
            }
            string clip = "";
            try
            {
                var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
                if (content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
                    clip = await content.GetTextAsync() ?? "";
            }
            catch { }
            if (clip.Trim().Length == 0)
            {
                SetReply("[Clipboard] Clipboard me text nahi hai, Sir. Pehle kuch copy karo.",
                         "Clipboard me text nahi hai, Sir.");
                return;
            }
            if (clip.Length > 4000) clip = clip[..4000];
            _state = JarvisState.Thinking;
            ReplyText.Text = "[Clipboard] Samajh raha hu, Sir…";
            var (clipReply, _) = await BrainSummariseAsync(
                ClipboardHelper.BrainPrompt(clipReq.action, clipReq.target,
                    SecretRedactor.Redact(clip)));
            string full = clipReply +
                "\n(Note: clipboard sirf yahi chat me use hua, kahi bheja nahi.)";
            JarvisCore.SaveChat("user", originalQ);
            JarvisCore.SaveChat("jarvis", full);
            SetReply("[Clipboard] " + full.Split('\n')[0], full);
            _state = JarvisState.Speaking;
            SpeakReply(full.Split('\n')[0]);
            return;
        }
        // v5.9.3 file finder: show matches, open only on confirm.
        if (FileFinder.ParseQuery(originalQ) is string fq)
        {
            AppendChat("user", originalQ);
            if (fq == "__DELETE__")
            {
                SetReply("[Files] File finder se delete nahi hota, Sir. Sirf dhundh ke dikhata hu.",
                         "File finder se delete nahi hota, Sir.");
                return;
            }
            _fileMatches = FileFinder.Search(fq);
            string fileReply = _fileMatches.Count == 0
                ? $"Sir, '{fq}' Documents/Downloads/Desktop me nahi mila."
                : $"Sir, '{fq}' ke matches:\n" + string.Join("\n",
                    _fileMatches.Select((m, i) => $"{i + 1}. {Path.GetFileName(m)} — {Path.GetDirectoryName(m)}")) +
                  "\nOpen karna hai to bolo 'open 1' (confirm ke baad hi khulega, delete kabhi nahi).";
            JarvisCore.SaveChat("user", originalQ);
            JarvisCore.SaveChat("jarvis", fileReply);
            SetReply("[Files] " + fileReply.Split('\n')[0], fileReply);
            _state = JarvisState.Speaking;
            SpeakReply(fileReply.Split('\n')[0]);
            return;
        }
        var openMatch = System.Text.RegularExpressions.Regex.Match(
            low.Trim().TrimEnd('.', '!', '?'), @"^open ([1-8])$");
        if (openMatch.Success && _fileMatches.Count > 0)
        {
            int idx = int.Parse(openMatch.Groups[1].Value) - 1;
            if (idx < _fileMatches.Count)
            {
                string path = _fileMatches[idx];
                AppendChat("user", originalQ);
                if (await ConfirmAsync("open_file",
                        "Open this file: " + path, path))
                {
                    try
                    {
                        System.Diagnostics.Process.Start(
                            new System.Diagnostics.ProcessStartInfo(path)
                            { UseShellExecute = true });
                        SetReply("[Files] Khola, Sir: " + Path.GetFileName(path),
                                 "Khola, Sir: " + Path.GetFileName(path));
                    }
                    catch (Exception ex)
                    {
                        SetReply("[Files] Open nahi hua, Sir: " + FriendlyError.Safe(ex),
                                 "Open nahi hua, Sir.");
                    }
                }
                else SetReply("[Files] Theek hai, Sir. File nahi kholi.",
                              "Theek hai, Sir. File nahi kholi.");
                return;
            }
        }
        if (low.Trim().TrimEnd('.', '!', '?') is "test incoming call" or
            "jarvis mujhe call karo" or "mujhe call karo")
        {
            OnTestIncomingCall(this, new RoutedEventArgs());
            return;
        }
        if (low.Trim().TrimEnd('.', '!', '?') is "call notebook" or
            "call rules" or "kya seekha" or "what did you learn")
        {
            string nb = _callStore.NotebookText();
            JarvisCore.SaveChat("user", originalQ);
            JarvisCore.SaveChat("jarvis", nb);
            SetReply("[Call] " + nb.Split('\n')[0], nb);
            _state = JarvisState.Speaking;
            SpeakReply(CallMode.ShortSpoken(nb));
            return;
        }
        // v2.5: clear/export chat handled before append+save, so a clear
        // really clears (no command rows saved back into history).
        string lowTrim = low.Trim().TrimEnd('.', '!', '?').Trim();
        if (lowTrim is "clear chat" or "clear chats" or "delete chats" or "delete chat history")
        { OnClearChat(this, new RoutedEventArgs());
          if (_callActive) CallRelisten(); return; }
        if (lowTrim is "export chat" or "export chats")
        { OnExportChat(this, new RoutedEventArgs());
          if (_callActive) CallRelisten(); return; }
        // v5.1.2 chat/history local priority before brain/tool/web
        if (ChatPanelPolicy.IsToggleCommand(q) ||
            ChatPanelPolicy.ParseCommand(q) is not null)
        {
            bool wantChat = ChatPanelPolicy.IsToggleCommand(q)
                ? !_chatOpen : ChatPanelPolicy.ParseCommand(q)!.Value;
            SetChatOpen(wantChat);
            string chatReply = wantChat ? "Chat history open, Sir."
                                        : "Chat history hidden, Sir.";
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", chatReply);
            SetReply("[Local] " + chatReply, chatReply);
            _state = JarvisState.Speaking; SpeakReply(chatReply); return;
        }
        bool sensitiveQ = ChatPanelPolicy.IsSensitiveText(originalQ);
        if (!sensitiveQ) AppendChat("user", originalQ);
        if (!sensitiveQ) new SelfLearningStore().Observe(originalQ);
        ShowThinkingBubble();
        // v5.5.1 solar intent local before every brain/tool route:
        // 'solor system' must switch scene, never brain "Displaying".
        if (HologramCommands.IsSolarIntent(originalQ) ||
            HologramCommands.IsSolarIntent(q))
        {
            string solarReply = HologramCommands.TryHandle(
                "solar system", _holo, _models) ?? "Solar system, Sir.";
            _morphTarget = 1; _state = JarvisState.Object;
            JarvisCore.SaveChat("user", originalQ);
            JarvisCore.SaveChat("jarvis", solarReply);
            SetReply("[Hologram] " + solarReply, solarReply);
            SpeakReply(solarReply);
            return;
        }
        // v5.8.1 library size commands (cap/LRU in WebModels)
        if (lowTrim is "library size" or "model library size" or
            "hologram library size" or "downloaded models size")
        {
            string libReply = WebModels.LibraryStatusText(_models);
            JarvisCore.SaveChat("user", originalQ);
            JarvisCore.SaveChat("jarvis", libReply);
            SetReply("[Hologram] " + libReply, libReply);
            _state = JarvisState.Speaking; SpeakReply(libReply);
            return;
        }
        if (lowTrim is "clear model cache" or "clear downloaded models" or
            "clear hologram cache" or "clear library cache")
        {
            var (libBytes, libCount) = WebModels.LibraryStats(_models);
            bool okClear = await ConfirmAsync("clear_model_cache",
                $"Delete {libCount} downloaded hologram model(s) " +
                $"({libBytes / 1048576.0:F1} MB)? Pinned, imported and " +
                "built-in objects stay. They can download again later.",
                "models\\library");
            string clearReply;
            if (okClear)
            {
                int removed = WebModels.ClearDownloadedLibrary(_models);
                clearReply = $"Model cache cleared, Sir. Removed {removed} " +
                    "downloaded model(s). " +
                    WebModels.LibraryStatusText(_models);
            }
            else clearReply = "Model cache not cleared, Sir.";
            JarvisCore.SaveChat("user", originalQ);
            JarvisCore.SaveChat("jarvis", clearReply);
            SetReply("[Hologram] " + clearReply, clearReply);
            _state = JarvisState.Speaking; SpeakReply(clearReply);
            return;
        }
        // v5.8.2 MODE commands first: 'make the holo gram
        // realistic' changes current object mode, never searches
        // for a 'hole glam' object / overwrites the shown model.
        if (HologramCommands.TryModeCommand(originalQ, _holo) is string modeReply)
        {
            _askCts?.Cancel(); // stale download must not overwrite
            JarvisCore.SaveChat("user", originalQ);
            JarvisCore.SaveChat("jarvis", modeReply);
            SetReply("[Hologram] " + modeReply, modeReply);
            _state = _holo.Active ? JarvisState.Object : JarvisState.Speaking;
            SpeakReply(modeReply);
            return;
        }
        // v5.8.1 GENERAL object objIntent, local before brain/tool:
        // any visual ask (show/diagram/picture/look like/dekhao,
        // typos, broken grammar) resolves to the canonical object
        // Jarvis understands, then premium/online/procedural route
        // shows it in the OLD structure. No per-object manual add.
        {
            var objIntent = WebModels.ResolveObjectIntent(originalQ) ??
                         WebModels.ResolveObjectIntent(q);
            if (objIntent != null)
            {
                if (objIntent.Confidence < 0.65 ||
                    (!WebModels.IsKnownObject(objIntent.Canonical) &&
                     objIntent.Confidence < 0.9))
                {
                    string askReply = "Sir, object ta clear bujhlam na — " +
                        $"'{objIntent.Canonical}' bujhlam. Thik hole exact " +
                        "name ta bolo, ami hologram dekhai. " +
                        "Nothing downloaded, guess korbo na.";
                    JarvisCore.SaveChat("user", originalQ);
                    JarvisCore.SaveChat("jarvis", askReply);
                    SetReply("[Hologram] " + askReply, askReply);
                    _state = JarvisState.Speaking; SpeakReply(askReply);
                    return;
                }
                var earlyPremium = WebModels.PremiumRoute(q) ??
                    WebModels.PremiumRoute("show " + objIntent.Canonical);
                if (earlyPremium is { } ep)
                {
                    if (ep.realistic ||
                        low.Contains("realistic") || low.Contains("premium"))
                        _holo.Mode = HoloMode.Realistic;
                    await HandleWebModelAsync(q, ep.query, ep.label, Stale);
                    return;
                }
                string canon = objIntent.Canonical;
                bool stayProcedural = canon is "earth" or "globe" or
                    "world" or "moon" or "sun" or "mars" or "jupiter" or
                    "saturn" or "planet" or "brain" or "galaxy" or
                    "asteroid" or "black hole" or "solar system" or
                    "cube" or "sphere" or "torus" or "star" or "dna" or
                    "atom" or "music note" or "taj mahal" or "robot";
                if (stayProcedural &&
                    HologramCommands.TryHandle("show " + canon, _holo,
                        _models) is string stayReply)
                {
                    ApplyShowModifiers(q);
                    _morphTarget = 1; _state = JarvisState.Object;
                    JarvisCore.SaveChat("user", originalQ);
                    JarvisCore.SaveChat("jarvis", stayReply);
                    SetReply("[Hologram] " + stayReply, stayReply);
                    SpeakReply(stayReply);
                    return;
                }
                await HandleWebModelAsync(q, objIntent.Query, objIntent.Label, Stale);
                return;
            }
        }
        if (low is "settings" or "open settings" or "setting") { OpenSettings(); SetReply("[Local] Settings open, Sir.", "Settings open, Sir."); return; }
        // v5.2 avatar / core mode commands (local, before brain)
        {
            var av = AvatarAnimator.ParseCommand(q);
            if (!av.handled && lowTrim == "core" && _holoSettings.AvatarMode)
                av = (true, false, null);
            if (av.handled)
            {
                string avReply = await SetAvatarAsync(av.enable, av.who);
                JarvisCore.SaveChat("user", q);
                JarvisCore.SaveChat("jarvis", avReply);
                SetReply("[Avatar] " + avReply, avReply);
                _state = JarvisState.Speaking; SpeakReply(avReply);
                return;
            }
        }
        if (ScreenSeeIntent.IsScreenRequest(q)) { await HandleScreenSeeAsync(q); return; }
        // v2.6 understanding: capability questions answered from built-in
        // list; web search is real. Questions NEVER run a tool.
        if (Router.CapabilityAnswer(q) is string cap)
        {
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", cap);
            SetReply("[Local] " + cap, cap); _state = JarvisState.Speaking; SpeakReply(cap); return;
        }
        // v4.6.1 price questions: real market answer, never URL/tool JSON
        if (PriceIntent.Parse(q) is { } priceAsk)
        {
            _state = JarvisState.Thinking; ReplyText.Text = "Price check kori, Sir…";
            string priceReply;
            RouterTelemetry.Record("price", "Web", 0);
            try { priceReply = await PriceAnswer.AnswerAsync(priceAsk); }
            catch { priceReply = "Price check korte parlam na, Sir. Internet check kore abar bolo."; }
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", priceReply);
            SetReply("[Price] " + priceReply.Split('\n')[0], priceReply);
            _state = JarvisState.Speaking; SpeakReply(priceReply.Split('\n')[0]);
            return;
        }
        if (WebIntent.Parse(q) is string webQuery)
        {
            await HandleWebSearchAsync(q, webQuery); return;
        }
        if (await TryProductionAsync(q) is { } prodReply)
        {
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", prodReply.reply);
            SetReply($"[{prodReply.tag}] {prodReply.reply}", prodReply.reply);
            _state = JarvisState.Speaking;
            SpeakReply(prodReply.reply.Length > 220 ? prodReply.reply[..220] : prodReply.reply);
            return;
        }
        // v4.3 reasoning commands + exact math/logic/code check first.
        if (Reasoning.TryLocal(q) is string reasonReply)
        {
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", reasonReply);
            SetReply("[Reasoning] " + reasonReply.Split('\n')[0], reasonReply);
            _state = JarvisState.Speaking;
            SpeakReply(reasonReply.Length > 220 ? reasonReply[..220] : reasonReply);
            return;
        }
        // v4.6 full system control (approval-gated, audit, emergency stop)
        if (await SystemControl.TryHandleAsync(q, AskApprovalAsync,
                async prompt => { var r = await new BrainRouter().AskAsync(prompt, JarvisCore.RecentHistory()); return (r.Text, r.Brain); }) is { } sc)
        {
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", sc.reply);
            SetReply($"[{sc.tag}] " + sc.reply.Split('\n')[0], sc.reply);
            _state = JarvisState.Speaking;
            SpeakReply(sc.reply.Length > 220 ? sc.reply[..220] : sc.reply);
            return;
        }
        // v5.1 brain maturity (health/regression/errors/router/gate)
        if (await BrainV51.TryHandleAsync(q, AskApprovalAsync) is { } b51)
        {
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", b51.reply);
            SetReply($"[{b51.tag}] " + b51.reply.Split('\n')[0], b51.reply);
            _state = JarvisState.Speaking;
            SpeakReply(b51.reply.Length > 220 ? b51.reply[..220] : b51.reply);
            return;
        }
        // v5.0 brain upgrade (learning loop/feedback/trace/planner/router)
        if (await BrainV5.TryHandleAsync(q, AskApprovalAsync) is { } b5)
        {
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", b5.reply);
            SetReply($"[{b5.tag}] " + b5.reply.Split('\n')[0], b5.reply);
            _state = JarvisState.Speaking;
            SpeakReply(b5.reply.Length > 220 ? b5.reply[..220] : b5.reply);
            return;
        }
        // v4.2 features 1-9 (MCP/learning/skills/research/dictation/
        // screen-context/multi-agent/plugin-sandbox/brain-speed)
        if (await Assistant9.TryHandleAsync(q, AskApprovalAsync,
                async prompt => { var r = await new BrainRouter().AskAsync(prompt, JarvisCore.RecentHistory()); return (r.Text, r.Brain); },
                msg => DispatcherQueue.TryEnqueue(() =>
                {
                    ReplyText.Text = "[Jarvis] " + msg;
                    if (_thinkingText != null) _thinkingText.Text = msg;
                })) is { } a9)
        {
            if (a9.reply == "__SCREEN_CONTEXT__")
            { await HandleScreenSeeAsync("Screen context help: explain what is on my screen, " +
                "what I should do next, and what to click. Question: " + q); return; }
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", a9.reply);
            SetReply($"[{a9.tag}] " + a9.reply.Split('\n')[0], a9.reply);
            _state = JarvisState.Speaking;
            SpeakReply(a9.reply.Length > 220 ? a9.reply[..220] : a9.reply);
            return;
        }
        // v4.9 training system
        if (await Training.TryHandleAsync(q, AskApprovalAsync) is { } tr)
        {
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", tr.reply);
            SetReply($"[{tr.tag}] " + tr.reply.Split('\n')[0], tr.reply);
            _state = JarvisState.Speaking;
            SpeakReply(tr.reply.Length > 220 ? tr.reply[..220] : tr.reply);
            return;
        }
        // v4.8 security + P1 features
        if (await V48.TryHandleAsync(q, AskApprovalAsync) is { } v48)
        {
            if (v48.tag == "Galaxy")
            {
                try
                {
                    _holo.Show(MeshLibrary.Build("galaxy"), "memory galaxy");
                    _morphTarget = 1; _state = JarvisState.Object;
                }
                catch { }
            }
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", v48.reply);
            SetReply($"[{v48.tag}] " + v48.reply.Split('\n')[0], v48.reply);
            if (v48.tag != "Galaxy") _state = JarvisState.Speaking;
            SpeakReply(v48.reply.Length > 220 ? v48.reply[..220] : v48.reply);
            return;
        }
        // v4.7 security + P0 features
        if (await V47.TryHandleAsync(q, AskApprovalAsync) is { } v47)
        {
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", v47.reply);
            SetReply($"[{v47.tag}] " + v47.reply.Split('\n')[0], v47.reply);
            _state = JarvisState.Speaking;
            SpeakReply(v47.reply.Length > 220 ? v47.reply[..220] : v47.reply);
            return;
        }
        // v4.0 all-10 assistant (briefing/PC/code/study/phone/connect/home/update)
        if (await Assistant10.TryHandleAsync(q, AskApprovalAsync,
                async prompt => { var r = await new BrainRouter().AskAsync(prompt, JarvisCore.RecentHistory()); return (r.Text, r.Brain); }) is { } a10)
        {
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", a10.reply);
            SetReply($"[{a10.tag}] " + a10.reply.Split('\n')[0], a10.reply);
            _state = JarvisState.Speaking;
            SpeakReply(a10.reply.Length > 220 ? a10.reply[..220] : a10.reply);
            return;
        }
        // Milestone 7 cyber (defensive only, scope-gated scans)
        if (await CyberCommands.TryHandleAsync(q, AskApprovalAsync,
                new ToolStore(), new PathGuard()) is { } cyber)
        {
            string cyberReply = cyber.Text;
            if (cyber.Plan != null)
                cyberReply = await RunPlanUiAsync(cyber.Plan);
            if (cyber.Mesh != null)
            {
                _holo.Show(cyber.Mesh, cyber.MeshName);
                _morphTarget = 1; _state = JarvisState.Object;
            }
            else _state = JarvisState.Speaking;
            if (cyber.CopyText != null)
            {
                try
                {
                    var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    pkg.SetText(cyber.CopyText);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
                }
                catch { /* clipboard busy; password still shown once */ }
            }
            // Sensitive replies (passwords/JWT) are never saved or spoken.
            if (!cyber.Sensitive)
            {
                JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", cyberReply);
                SpeakReply(cyberReply);
            }
            SetReply("[Cyber] " + cyberReply, cyberReply, sensitive: cyber.Sensitive);
            // Call Mode: sensitive content stays unspoken, but the
            // call must not stall — speak only a safe pointer.
            if (_callActive && cyber.Sensitive)
                SpeakReply("Screen par dikha diya, Sir. Bolna safe nahi hai.");
            return;
        }
        if (await TryAgentMemoryAsync(q) is { } am)
        {
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", am.reply);
            SetReply($"[{am.tag}] {am.reply}", am.reply);
            _state = _holo.Active ? JarvisState.Object : JarvisState.Speaking;
            _morphTarget = _holo.Active ? 1 : _morphTarget;
            SpeakReply(am.reply);
            return;
        }
        // v3.1 premium route: car/sports/brand/robot -> REAL detailed
        // GLB first, never procedural (dynamo rejected boxy car).
        if (WebModels.PremiumRoute(q) is { } premium)
        {
            if (premium.realistic) _holo.Mode = HoloMode.Realistic;
            await HandleWebModelAsync(q, premium.query, premium.label, Stale);
            return;
        }
        // v2.8 web model library: unknown object -> search web ->
        // download -> add to library -> show. Brand fallback honest.
        // v3.0 realistic/detailed request -> detailed web GLB first
        if (WebModels.RealisticQuery(q.ToLowerInvariant()) is string realQ)
        {
            _holo.Mode = HoloMode.Realistic;
            await HandleWebModelAsync(q, realQ, null, Stale);
            return;
        }
        if (HologramCommands.UnknownCandidate(q) is string unknownObj)
        {
            await HandleWebModelAsync(q, unknownObj, null, Stale);
            return;
        }
        // v5.8 dynamo order: object library te na thakle / known
        // procedural object holeo online search kore dekhabe.
        // Known builder objects (train/guitar/ship/phone/house...)
        // search online first; procedural is honest fallback only.
        // Structure unchanged: same old-structure hologram scene.
        if (WebModels.OnlineRoute(q) is { } online)
        {
            await HandleWebModelAsync(q, online.query, online.label, Stale);
            return;
        }
        if (HologramCommands.TryHandle(q, _holo, _models) is string holoReply)
        {
            _morphTarget = _holo.Active ? 1 : 0;
            _state = _holo.Active ? JarvisState.Object : JarvisState.Idle;
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", holoReply);
            SetReply("[Hologram] " + holoReply, holoReply);
            SpeakReply(holoReply);
            return;
        }
        if (ToolIntent.Parse(q) is { } intent)
        {
            _state = JarvisState.Thinking; ReplyText.Text = "Working, Sir…";
            string toolReply;
            if (intent.tool == "__help") toolReply = ToolRegistry.HelpText();
            else
            {
                var result = await Tools.ExecuteAsync(intent.tool, intent.args, "local-intent");
                toolReply = result.Ok ? result.Text
                    : ChatPanelPolicy.FriendlyToolFailure(q);
            }
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", toolReply);
            SetReply("[Tool] " + toolReply, toolReply);
            _state = JarvisState.Speaking;
            SpeakReply(toolReply);
            return;
        }
        _state = JarvisState.Thinking; ReplyText.Text = "Thinking… (Esc to cancel)";
        _askCts?.Cancel();
        var askCts = new CancellationTokenSource(); _askCts = askCts;
        string reply, brain;
        try
        {
            // v4.2 streaming reply: tokens fill the thinking bubble live
            // (v5.4 StreamGate inside BrainRouter checks before display).
            var history = JarvisCore.RecentHistory();
            var streamed = await new BrainRouter().AskAsync(q, history, askCts.Token,
                chunk => DispatcherQueue.TryEnqueue(() =>
                {
                    if (Stale()) return; // superseded question
                    // v4.6.1 never stream raw tool JSON to the user
                    if (ToolSuggestion.LooksLikeToolJson(chunk) ||
                        chunk.TrimStart().StartsWith("{"))
                    {
                        if (_thinkingText != null) _thinkingText.Text = "Thinking, Sir…";
                        ReplyText.Text = "Thinking, Sir…";
                        return;
                    }
                    if (_thinkingText != null)
                        _thinkingText.Text = chunk.Length > 900 ? chunk[^900..] : chunk;
                    ReplyText.Text = chunk.Split('\n')[0];
                }));
            if (Stale()) return;
            reply = streamed.Text; brain = streamed.Brain;
            RouterTelemetry.Record("question", brain, 0);
            // save only after tool-JSON sanitising below
        }
        catch (OperationCanceledException)
        {
            if (Stale()) return;
            SetReply("[Local] Cancelled, Sir.", "Cancelled, Sir.");
            _state = JarvisState.Idle; return;
        }
        catch (Exception ex)
        {
            JarvisCore.Log("brain fallback: " + ex.Message);
            reply = JarvisCore.MockBrain(q); brain = "Local";
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", reply);
        }
        // Brain tool suggestion: strict JSON only, validated by registry+policy.
        // v2.6: only for clear commands with sane args. A question can
        // never trigger a tool (the "online search" file-search bug).
        // v5.4: the suggested tool+args must match the user's words.
        // Allow = run (L0/L1 no approval). Confirm = ask Approve/Deny
        // with the exact tool+args first. Refuse = never run.
        var parsedSuggestion = ToolSuggestion.TryParse(reply);
        var decision = parsedSuggestion is { } ps
            ? Router.DecideSuggestion(q, ps.tool, ps.args, out string blockReason)
            : Router.SuggestionDecision.Refuse;
        bool suggestionApproved = decision == Router.SuggestionDecision.Allow;
        if (decision == Router.SuggestionDecision.Confirm &&
            parsedSuggestion is { } cs)
        {
            string argsText = string.Join(", ", cs.args.Select(kv =>
                kv.Key + "=" + SecretRedactor.Redact(kv.Value)));
            suggestionApproved = await ConfirmAsync("brain_tool_confirm",
                $"Brain wants to run tool '{cs.tool}' ({argsText}). " +
                "This does not clearly match your words. Run it?",
                cs.tool);
            if (Stale()) return;
            if (!suggestionApproved)
                JarvisCore.Log($"tool suggestion confirm denied tool={cs.tool}");
        }
        if (parsedSuggestion is { } suggestion && suggestionApproved)
        {
            var result = await Tools.ExecuteAsync(suggestion.tool, suggestion.args, "brain-suggestion");
            if (Stale()) return;
            reply = result.Ok
                ? ToolSuggestion.Sanitize(result.Text, "Done, Sir.")
                : ChatPanelPolicy.FriendlyToolFailure(q);
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", reply);
            SetReply($"[Tool via {brain}] {reply}", reply);
        }
        else
        {
            if (ToolSuggestion.TryParse(reply) is { } blocked ||
                ToolSuggestion.LooksLikeToolJson(reply))
            {
                JarvisCore.Log($"tool suggestion blocked reason=question-or-bad-args qlen={q.Length}");
                // v4.6.1 answer the question directly: web extract first,
                // capability list only for capability asks. No URL, no JSON.
                reply = Router.CapabilityAnswer(q) ?? "";
                if (reply.Length == 0 && WebSettings.Load().WebSearchEnabled)
                {
                    try
                    {
                        var hits = await WebSearch.SearchAsync(q);
                        if (hits.Count > 0)
                            reply = WebSearch.SummarizeExtract(q, hits);
                    }
                    catch { }
                }
                if (reply.Length == 0)
                    reply = "Sir, ekhon sothik answer pelam na. Internet check kore abar bolo, " +
                            "ba 'search online " + q + "' bolo.";
                brain = "Web";
            }
            reply = ToolSuggestion.Sanitize(reply,
                "Sir, I did not get a proper answer. Please say it again.");
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", reply);
            SetReply($"[{brain}] {reply}", reply);
        }
        if (Stale()) return;
        if (low.Contains("rocket")) { _holo.Show(MeshLibrary.Build("rocket"), "rocket"); _morphTarget = 1; _state = JarvisState.Object; }
        else if (low == "core" || low.Contains("back to core")) { _holo.Clear(); _morphTarget = 0; _state = JarvisState.Idle; }
        else _state = JarvisState.Speaking;
        SpeakReply(reply);
    }




    // v3.1 colour/size words in the same sentence ('red car bigger')
    void ApplyShowModifiers(string q)
    {
        string[] tok = q.ToLowerInvariant()
            .Split(new[] { ' ', ',', '.' }, StringSplitOptions.RemoveEmptyEntries);
        string? cname = tok.FirstOrDefault(t => HologramCommands.Colors.ContainsKey(t));
        if (cname != null)
        { _holo.Tint = HologramCommands.Colors[cname]; _holo.TintName = cname; }
        if (tok.Contains("bigger") || tok.Contains("big") || tok.Contains("large"))
            _holo.ScaleFactor = 1.25f;
        if (tok.Contains("smaller") || tok.Contains("small"))
            _holo.ScaleFactor = 0.8f;
    }

    // v5.2 avatar on/off. Mesh = modest normal man/woman GLB from
    // the library (preseeded); missing file = honest message, core
    // stays. Settings persist; default remains core.
    async Task<string> SetAvatarAsync(bool enable, string? who)
    {
        if (who != null) _holoSettings.AvatarWho = who;
        _avatar.Who = _holoSettings.AvatarWho;
        if (!enable)
        {
            _holoSettings.AvatarMode = false; _holoSettings.Save();
            return "Core mode, Sir. Blue core is back at centre.";
        }
        string file = Path.Combine(_models.Dir, "library",
                                   $"normal-{_avatar.Who}.glb");
        if (!_avatarMeshes.TryGetValue(_avatar.Who, out var mesh))
        {
            if (!File.Exists(file))
                return $"Avatar model normal-{_avatar.Who} is not in the " +
                       "library yet, Sir. Say 'show me a " +
                       (_avatar.Who == "woman" ? "woman" : "man") +
                       "' once with internet, then 'avatar mode'.";
            try
            {
                mesh = await Task.Run(() => GltfLoader.LoadCached(file));
                _avatarMeshes[_avatar.Who] = mesh;
            }
            catch (Exception ex)
            {
                return "Avatar model could not load, Sir: " + FriendlyError.Safe(ex);
            }
        }
        _avatarHolo.Show(mesh, $"avatar {_avatar.Who}");
        _avatarHolo.Mode = HoloMode.Realistic;
        _avatar.ApplyTo(_avatarHolo);
        _holoSettings.AvatarMode = true; _holoSettings.Save();
        return $"Avatar mode, Sir — {(_avatar.Who == "woman" ? "woman" : "man")} " +
               "avatar at centre, lip-sync with my voice. " +
               "Say 'core mode' for the blue core.";
    }

    // v5.2 premium fallback: the RIGHT procedural object per label
    // (a failed plane download shows the procedural plane, not a car).
    static string PremiumFallbackObject(string label)
    {
        string l = label.ToLowerInvariant();
        // v5.8: exact builder object first (train/guitar/ship/...)
        if (MeshLibrary.Builders.ContainsKey(l)) return l;
        if (l.Contains("train") || l.Contains("locomotive")) return "train";
        foreach (string k in new[] { "plane", "glasses", "chair", "sofa",
                     "watch", "camera", "lamp", "cup", "truck", "house" })
            if (l.Contains(k)) return k;
        if (l.Contains("iron") || l.Contains("armor") ||
            l.Contains("armour")) return "armor";
        if (l.Contains("superhero") || l.Contains("spider") ||
            l.Contains("super") || l.Contains("batman") ||
            l.Contains("hulk") || l.Contains("thor")) return "robot";
        if (l.Contains("plant")) return "tree";
        if (l.Contains("vase") || l.Contains("flower")) return "cup";
        if (l.Contains("robot") || l.Contains("human") ||
            l.Contains("woman") || l.Contains("man") ||
            l.Contains("soldier") || l.Contains("michelle")) return "robot";
        if (l.Contains("car") || l.Contains("bmw") ||
            l.Contains("vehicle") || l.Contains("buggy")) return "car";
        return ""; // v5.8.2 unknown: NO random model, fail honestly
    }

    // v2.8 web model library flow (progress in reply strip + chat).
    async Task HandleWebModelAsync(string q, string candidate, string? label = null,
        Func<bool>? stale = null)
    {
        string reply;
        if (!HologramSettings.Load().WebModels)
        {
            if (label != null)
            {
                // premium ask but web off: procedural only as fallback
                string obj = PremiumFallbackObject(label);
                if (obj.Length == 0)
                {
                    reply = $"'{label}' ka model nahi mila, Sir, aur web " +
                        "models off hain. Random model nahi dikhaunga.";
                    JarvisCore.SaveChat("user", q);
                    JarvisCore.SaveChat("jarvis", reply);
                    SetReply("[Hologram] " + reply, reply);
                    SpeakReply(reply);
                    return;
                }
                _holo.Show(MeshLibrary.Build(obj), label);
                _morphTarget = 1; _state = JarvisState.Object;
                reply = $"Web models are off in Settings, Sir, so this is the " +
                        $"basic {obj}. Turn on 'Web models' for the real detailed model.";
            }
            else
                reply = $"'{candidate}' is not in my hologram library yet, Sir, " +
                        "and web models are off in Settings. Turn on 'Web models' there.";
        }
        else
        {
            _state = JarvisState.Thinking;
            _askCts?.Cancel(); _askCts = new CancellationTokenSource();
            try
            {
                var result = await WebModels.FetchAsync(candidate, _models,
                    msg => { if (stale?.Invoke() != true) ReplyText.Text = msg; },
                    _askCts.Token);
                // v5.8.2: a newer command already ran — this late
                // download must NOT replace what is on screen now
                // (cat downloaded, then mode command, rocket stayed).
                if (stale?.Invoke() == true)
                {
                    JarvisCore.Log($"holoShow stale-skip candidate={candidate}");
                    return;
                }
                if (result.Ok && result.Path != null)
                {
                    var mesh = await GltfLoader.LoadAsync(result.Path, _askCts.Token);
                    if (mesh == null || mesh.TriangleCount == 0)
                    {
                        reply = $"'{candidate}' model load nahi hua, Sir. " +
                            "Purana hologram hi rakha hai, jhootha 'downloaded' nahi bolunga.";
                        _state = _holo.Active
                            ? JarvisState.Object : JarvisState.Speaking;
                        JarvisCore.SaveChat("user", q);
                        JarvisCore.SaveChat("jarvis", reply);
                        SetReply("[Hologram] " + reply, reply);
                        SpeakReply(reply);
                        return;
                    }
                    mesh.Source = result.Source; mesh.License = result.License;
                    mesh.Status = result.FromCache ? "ready (library cache)" : "ready (downloaded)";
                    _holo.Show(mesh, label ?? result.DisplayName);
                    JarvisCore.Log($"holoShow name={_holo.Name} " +
                        $"tris={mesh.TriangleCount} source={result.Source}");
                    ApplyShowModifiers(q);
                    _morphTarget = 1; _state = JarvisState.Object;
                    // Never claim "real model" for procedural fallback.
                    bool realModel = result.Source != "Jarvis procedural premium";
                    reply = (label != null && realModel
                        ? $"Showing {label} — real detailed 3D model, Sir. "
                        : label != null
                            ? $"Showing {label}, Sir. " : "") + result.Message;
                }
                else if (label != null || WebModels.BrandFallback.ContainsKey(
                             WebModels.Slug(candidate)))
                {
                    // download failed (offline): procedural fallback only
                    var fb = label == null
                        ? WebModels.BrandFallback[WebModels.Slug(candidate)]
                        : (obj: PremiumFallbackObject(label), label: label);
                    string obj = fb.obj;
                    string lbl = fb.label;
                    if (obj.Length == 0)
                    {
                        // v5.8.2: no match = honest fail, current
                        // hologram stays, never a random model.
                        reply = result.Message +
                            $" '{lbl}' ka sahi model nahi mila, Sir. " +
                            "Random model nahi dikhaunga — exact name bolo.";
                        _state = _holo.Active
                            ? JarvisState.Object : JarvisState.Speaking;
                        JarvisCore.SaveChat("user", q);
                        JarvisCore.SaveChat("jarvis", reply);
                        SetReply("[Hologram] " + reply.Split('.')[0] + ".", reply);
                        SpeakReply(reply.Length > 220 ? reply[..220] : reply);
                        return;
                    }
                    _holo.Show(MeshLibrary.Build(obj), lbl);
                    ApplyShowModifiers(q);
                    _morphTarget = 1; _state = JarvisState.Object;
                    reply = result.Message + $" Showing basic {lbl} for now, Sir. " +
                            "Connect internet and ask again for the real detailed model.";
                }
                else
                {
                    reply = result.Message +
                            " Say 'list objects', or 'import model <path to .glb>'.";
                    _state = JarvisState.Speaking;
                }
            }
            catch (OperationCanceledException)
            { SetReply("[Local] Cancelled, Sir.", "Cancelled, Sir."); _state = JarvisState.Idle; return; }
            catch (Exception ex)
            {
                JarvisCore.Log("web model fail: " + ex.GetType().Name);
                reply = $"Sir, web model search for {candidate} failed. Check internet and try again.";
                _state = JarvisState.Speaking;
            }
        }
        JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", reply);
        SetReply("[Hologram] " + reply.Split('.')[0] + ".", reply);
        SpeakReply(reply.Length > 220 ? reply[..220] : reply);
    }

    // v2.6 real web search: DuckDuckGo lite / Bing RSS, no key.
    // Brain summarises with sources when it answers; else top results.
    async Task HandleWebSearchAsync(string q, string webQuery)
    {
        _state = JarvisState.Thinking; ReplyText.Text = "Searching online, Sir…";
        string reply; string tag = "Web";
        if (!WebSettings.Load().WebSearchEnabled)
        {
            reply = "Web search is off in Settings, Sir. Turn on 'Web search' there.";
        }
        else
        {
            try
            {
                _askCts?.Cancel(); _askCts = new CancellationTokenSource();
                var hits = await WebSearch.SearchAsync(webQuery, _askCts.Token);
                if (hits.Count == 0)
                    reply = $"No online results for \"{webQuery}\", Sir. Try other words.";
                else
                {
                    string formatted = WebSearch.Format(webQuery, hits);
                    // Brain summary with sources (best effort, short timeout).
                    try
                    {
                        string src = string.Join("\n", hits.Take(3).Select((h, i) =>
                            $"{i + 1}. {h.Title} — {h.Snippet} ({h.Url})"));
                        string prompt = "Answer in simple short English using ONLY these web results. " +
                            "Give the main answer in 2-3 short lines, then 'Sources:' with the links. " +
                            "Question: " + q + "\nResults:\n" + src;
                        var (summary, brainName) = await JarvisCore.AskViaPipeAsync(
                            prompt, timeoutMs: 45000, ct: _askCts.Token);
                        reply = ToolSuggestion.TryParse(summary) == null &&
                                summary.Length > 20 && !summary.Contains("main brain is offline")
                            ? summary + "\n\n" + formatted
                            : formatted;
                        tag = "Web via " + brainName;
                    }
                    catch { reply = formatted; }
                }
            }
            catch (OperationCanceledException)
            { SetReply("[Local] Cancelled, Sir.", "Cancelled, Sir."); _state = JarvisState.Idle; return; }
            catch (Exception ex)
            {
                JarvisCore.Log("web search fail: " + ex.GetType().Name);
                reply = "Sir, I could not reach the internet. Check WiFi and try again.";
            }
        }
        JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", reply);
        SetReply($"[{tag}] " + reply.Split('\n')[0], reply);
        _state = JarvisState.Speaking;
        SpeakReply(reply.Split('\n')[0]);
    }

    // ---- v2.5 chat panel (Design 1: right tall glass panel) ----
    void InitChatPanel()
    {
        _chatOpen = _prod.ChatPanelOpen; // default open, remembered after
        try
        {
            ChatList.Children.Clear();
            foreach (var e in ChatStore.LoadLast(50))
                ChatList.Children.Add(MakeBubble(e.Role, e.Text, e.TimeText));
            if (ChatList.Children.Count == 0)
                ChatList.Children.Add(MakeBubble("jarvis",
                    "Hello, Sir. Jarvis online. Ask me anything.", ""));
        }
        catch (Exception ex) { JarvisCore.Log("chat load FAIL: " + ex.Message); }
        ChatPanel.Visibility = _chatOpen ? Visibility.Visible : Visibility.Collapsed;
        ApplyChatTheme();
        ScrollChatToEnd();
        JarvisCore.Log("chatPanel open=" + _chatOpen);
    }
    Border MakeBubble(string role, string text, string time)
    {
        bool user = role == "user";
        var stack = new StackPanel { Spacing = 2,
            HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Left };
        var border = new Border
        {
            MaxWidth = 300, CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 8, 12, 8),
            Background = ChatBrush(user ? "userBg" : "jarvisBg"),
            BorderBrush = ChatBrush(user ? "userBorder" : "jarvisBorder"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = text, FontSize = 16, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe UI"),
                Foreground = ChatBrush("text"),
                TextWrapping = TextWrapping.Wrap,
            },
        };
        stack.Children.Add(border);
        if (!user && CodeHelper.ExtractCode(text) is string codeBlock)
        {
            var copyBtn = new Button { Content = "📋 Copy code", FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Left };
            copyBtn.Click += (s, e) =>
            {
                try { var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
                      pkg.SetText(codeBlock);
                      Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
                      copyBtn.Content = "✅ Copied"; } catch { }
            };
            stack.Children.Add(copyBtn);
        }
        if (time.Length > 0)
            stack.Children.Add(new TextBlock
            {
                Text = time, FontSize = 11,
                Foreground = ChatBrush("time"),
                HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            });
        var wrap = new Border { Child = stack, Tag = role,
            HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Left };
        return wrap;
    }
    void AppendChat(string role, string text)
    {
        if (string.IsNullOrWhiteSpace(text) || ChatPanelPolicy.IsSensitiveText(text)) return;
        try
        {
            bool wasBottom = _chatAtBottom;
            ChatList.Children.Add(MakeBubble(role, text, DateTime.Now.ToString("hh:mm tt")));
            while (ChatList.Children.Count > 80) ChatList.Children.RemoveAt(0);
            if (ChatScrollMath.ShouldAutoScroll(wasBottom)) ScrollChatToEnd();
            else ChatNewBtn.Visibility = Visibility.Visible; // reading old: don't yank
        }
        catch (Exception ex) { JarvisCore.Log("chat append FAIL: " + ex.Message); }
    }
    void ScrollChatToEnd() => DispatcherQueue.TryEnqueue(() =>
    {
        try { ChatScroll.ChangeView(null, double.MaxValue, null, true);
              _chatAtBottom = true; ChatNewBtn.Visibility = Visibility.Collapsed; } catch { }
    });
    void OnChatNewMsg(object sender, RoutedEventArgs e) => ScrollChatToEnd();

    // v2.6.3: mouse wheel / touchpad over chat (and Settings) must scroll.
    // Viewbox + PlaneProjection + canvas can swallow the wheel before the
    // ScrollViewer sees it, so handle PointerWheelChanged with
    // handledEventsToo on panel, scrollviewer AND scene root, hit-test by
    // pointer position in scene coords, and ChangeView ourselves.
    void InitScrollHandlers()
    {
        var wheel = Microsoft.UI.Xaml.UIElement.PointerWheelChangedEvent;
        void Hook(UIElement el, Microsoft.UI.Xaml.Input.PointerEventHandler h) =>
            el.AddHandler(wheel, h, handledEventsToo: true);
        Hook(ChatPanel, OnChatWheel);
        Hook(ChatScroll, OnChatWheel);
        Hook(SceneGrid, OnSceneWheel);
        Hook(RootGrid, OnSceneWheel);
        Hook(SettingsPanel, OnSettingsWheel);
        ChatPanel.PointerEntered += (s, e) => _chatHover = true;
        ChatPanel.PointerExited += (s, e) => _chatHover = false;
        ChatScroll.ViewChanged += (s, e) =>
        {
            _chatAtBottom = ChatScrollMath.IsAtBottom(
                ChatScroll.VerticalOffset, ChatScroll.ScrollableHeight);
            if (_chatAtBottom) ChatNewBtn.Visibility = Visibility.Collapsed;
        };
        JarvisCore.Log("scroll handlers ready (chat+settings wheel)");
    }
    static int WheelDelta(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e, UIElement rel) =>
        e.GetCurrentPoint(rel).Properties.MouseWheelDelta;
    void ScrollBy(ScrollViewer sv, int delta)
    {
        if (delta == 0 || sv.ScrollableHeight <= 0) return;
        double next = ChatScrollMath.WheelOffset(
            sv.VerticalOffset, delta, sv.ScrollableHeight);
        sv.ChangeView(null, next, null, disableAnimation: true);
    }
    // v5.4: one physical wheel event reaches up to four
    // handledEventsToo handlers; the gate lets only the first act.
    bool WheelOnce(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(RootGrid);
        return _wheelGate.TryAccept(pt.Timestamp,
            pt.Properties.MouseWheelDelta, pt.Position.X, pt.Position.Y);
    }
    void OnChatWheel(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_chatOpen || SettingsPanel.Visibility == Visibility.Visible) return;
        if (!WheelOnce(e)) { e.Handled = true; return; }
        ScrollBy(ChatScroll, WheelDelta(e, ChatPanel));
        e.Handled = true;
    }
    void OnSettingsWheel(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (SettingsPanel.Visibility != Visibility.Visible) return;
        if (!WheelOnce(e)) { e.Handled = true; return; }
        ScrollBy(SettingsScroll, WheelDelta(e, SettingsPanel));
        e.Handled = true;
    }
    void OnSceneWheel(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        // Root catch-all: only act when pointer is over the chat panel
        // (scene coords 1920x1080; panel right side x~1445-1875 y150-770,
        // widened for tilt) or Settings overlay is open.
        try
        {
            if (!WheelOnce(e)) { e.Handled = true; return; }
            if (SettingsPanel.Visibility == Visibility.Visible)
            { ScrollBy(SettingsScroll, WheelDelta(e, SceneGrid)); e.Handled = true; return; }
            var pt = e.GetCurrentPoint(SceneGrid).Position;
            // v2.7 wheel zoom over hologram (not over chat panel)
            if (_holo.Active && HoloDragMath.InHoloZone(pt.X, pt.Y) &&
                !(pt.X >= 1420 && _chatOpen))
            { _holo.ScaleFactor = HoloDragMath.Zoom(_holo.ScaleFactor, WheelDelta(e, SceneGrid));
              e.Handled = true; return; }
            if (!_chatOpen) return;
            if (pt.X >= 1420 && pt.X <= 1900 && pt.Y >= 130 && pt.Y <= 800)
            { ScrollBy(ChatScroll, WheelDelta(e, SceneGrid)); e.Handled = true; }
        }
        catch { }
    }
    void ShowThinkingBubble()
    {
        RemoveThinkingBubble();
        _thinkingText = new TextBlock
        {
            Text = "Jarvis is thinking…", FontSize = 15,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe UI Semilight"),
            Foreground = ChatBrush("header"),
        };
        _thinkingBubble = new Border
        {
            CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 8, 12, 8),
            Background = ChatBrush("jarvisBg"),
            BorderBrush = ChatBrush("jarvisBorder"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = _thinkingText,
        };
        ChatList.Children.Add(_thinkingBubble);
        if (_chatAtBottom) ScrollChatToEnd();
    }
    void RemoveThinkingBubble()
    {
        if (_thinkingBubble != null) ChatList.Children.Remove(_thinkingBubble);
        _thinkingBubble = null; _thinkingText = null;
    }
    // Reply strip + chat bubble together. Sensitive replies: strip only.
    string? _understoodNote;
    void SetReply(string tagged, string bubble, bool sensitive = false)
    {
        // v4.6.1 last line of defence: tool JSON never reaches chat/strip
        bubble = ToolSuggestion.Sanitize(bubble, "Sir, I did not get a proper answer. Please say it again.");
        tagged = ToolSuggestion.Sanitize(tagged, "[Jarvis] " + bubble);
        // Typo correction is shown, never hidden: 'Understood as: ...'
        if (_understoodNote is string note && !sensitive)
        {
            bubble = $"Understood as: {note}. " + bubble;
            tagged = tagged + $"  (understood as: {note})";
            _understoodNote = null;
        }
        tagged = _prod.ApplyHonorific(tagged);
        bubble = _prod.ApplyHonorific(bubble);
        ReplyText.Text = tagged;
        RemoveThinkingBubble();
        if (!sensitive) AppendChat("jarvis", bubble);
    }
    // Chat colours set directly per theme (overlay mapper cannot map
    // dark browns: r<40 stays brown, which looked orange in blue theme).
    static Microsoft.UI.Xaml.Media.SolidColorBrush ChatBrush(string kind)
    {
        bool b = JarvisTheme.Blue;
        var c = kind switch
        {
            "panelBg" => b ? Windows.UI.Color.FromArgb(0x59, 0x06, 0x14, 0x24)
                           : Windows.UI.Color.FromArgb(0x59, 0x1A, 0x0E, 0x06),
            "panelBorder" => b ? Windows.UI.Color.FromArgb(0xB8, 0x2D, 0xAF, 0xFF)
                               : Windows.UI.Color.FromArgb(0xFF, 0xFF, 0x9A, 0x3C),
            "header" => b ? Windows.UI.Color.FromArgb(0xFF, 0x8A, 0xD8, 0xFF)
                          : Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xC9, 0x8A),
            "userBg" => b ? Windows.UI.Color.FromArgb(0x73, 0x08, 0x3A, 0x7A)
                          : Windows.UI.Color.FromArgb(0x73, 0x7A, 0x3A, 0x08),
            "userBorder" => b ? Windows.UI.Color.FromArgb(0xCC, 0x3C, 0xB4, 0xFF)
                              : Windows.UI.Color.FromArgb(0xFF, 0xFF, 0x9A, 0x3C),
            "jarvisBg" => b ? Windows.UI.Color.FromArgb(0x59, 0x2A, 0x36, 0x42)
                            : Windows.UI.Color.FromArgb(0x59, 0x42, 0x36, 0x2A),
            "jarvisBorder" => b ? Windows.UI.Color.FromArgb(0xAA, 0x9A, 0xC8, 0xE8)
                                : Windows.UI.Color.FromArgb(0xAA, 0xE8, 0xC8, 0x9A),
            "time" => b ? Windows.UI.Color.FromArgb(0xFF, 0x6B, 0xB3, 0xFF)
                        : Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xB3, 0x6B),
            _ => b ? Windows.UI.Color.FromArgb(0xFF, 0xE2, 0xF3, 0xFF)
                   : Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xF3, 0xE2),
        };
        return new Microsoft.UI.Xaml.Media.SolidColorBrush(c);
    }
    void ApplyChatTheme()
    {
        try
        {
            // v2.5.2 true glass: translucent gradient, scene shows through
            bool bl = JarvisTheme.Blue;
            var grad = new Microsoft.UI.Xaml.Media.LinearGradientBrush
            { StartPoint = new Windows.Foundation.Point(0, 0),
              EndPoint = new Windows.Foundation.Point(1, 1) };
            grad.GradientStops.Add(new Microsoft.UI.Xaml.Media.GradientStop
            { Offset = 0, Color = bl ? Windows.UI.Color.FromArgb(0x4D,0x1A,0x3A,0x5A)
                                     : Windows.UI.Color.FromArgb(0x4D,0x5A,0x3A,0x1A) });
            grad.GradientStops.Add(new Microsoft.UI.Xaml.Media.GradientStop
            { Offset = 0.45, Color = bl ? Windows.UI.Color.FromArgb(0x40,0x06,0x14,0x24)
                                        : Windows.UI.Color.FromArgb(0x40,0x24,0x14,0x06) });
            grad.GradientStops.Add(new Microsoft.UI.Xaml.Media.GradientStop
            { Offset = 1, Color = bl ? Windows.UI.Color.FromArgb(0x66,0x08,0x20,0x3A)
                                     : Windows.UI.Color.FromArgb(0x66,0x3A,0x20,0x08) });
            ChatPanel.Background = grad;
            foreach (var btn in new[] { ChatExportBtn, ChatClearBtn, ChatCloseBtn })
            {
                btn.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    Windows.UI.Color.FromArgb(0x2E,0xFF,0xFF,0xFF));
                btn.BorderBrush = ChatBrush("userBorder");
                btn.Foreground = ChatBrush("text");
            }
            // v2.6 reply strip follows theme (was brown in blue theme)
            ReplyStrip.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                bl ? Windows.UI.Color.FromArgb(0xB3,0x06,0x1A,0x30)
                   : Windows.UI.Color.FromArgb(0xB3,0x26,0x16,0x06));
            ReplyStrip.BorderBrush = ChatBrush("userBorder");
            ReplyText.Foreground = ChatBrush("text");
            ChatPanel.BorderBrush = ChatBrush("panelBorder");
            ChatHeader.Foreground = ChatBrush("header");
            // v5.8.4 side round buttons: same frosted-glass family
            // as the Ask pill (translucent gradient, soft single edge)
            // v5.8.5 Design B: attach/chat orbs drawn in dock scene;
            // XAML buttons stay transparent hit targets.
            AttachButton.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0,0,0,0));
            AttachButton.BorderThickness = new Microsoft.UI.Xaml.Thickness(0);
            ChatButton.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0,0,0,0));
            ChatButton.BorderThickness = new Microsoft.UI.Xaml.Thickness(0);
            foreach (var child in ChatList.Children)
            {
                if (child is Border wrap && wrap.Child is StackPanel stack &&
                    stack.Children.Count > 0 && stack.Children[0] is Border bubble)
                {
                    bool user = (wrap.Tag as string) == "user";
                    bubble.Background = ChatBrush(user ? "userBg" : "jarvisBg");
                    bubble.BorderBrush = ChatBrush(user ? "userBorder" : "jarvisBorder");
                    if (bubble.Child is TextBlock bt) bt.Foreground = ChatBrush("text");
                    if (stack.Children.Count > 1 && stack.Children[1] is TextBlock tt)
                        tt.Foreground = ChatBrush("time");
                }
            }
            if (_thinkingBubble != null)
            {
                _thinkingBubble.Background = ChatBrush("jarvisBg");
                _thinkingBubble.BorderBrush = ChatBrush("jarvisBorder");
                if (_thinkingText != null) _thinkingText.Foreground = ChatBrush("header");
            }
        }
        catch (Exception ex) { JarvisCore.Log("chat theme FAIL: " + ex.Message); }
    }
    void SetChatOpen(bool open)
    {
        _chatOpen = open;
        _prod.ChatPanelOpen = open;
        _prod.Save();
        ChatPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) ScrollChatToEnd();
        JarvisCore.Log("chatPanel open=" + open);
    }
    void OnToggleChat(object sender, RoutedEventArgs e) => SetChatOpen(!_chatOpen);
    void OnCloseChat(object sender, RoutedEventArgs e) => SetChatOpen(false);
    async void OnExportChat(object sender, RoutedEventArgs e)
    {
        string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "JarvisNotes");
        if (!await ConfirmAsync("chat_export",
                "Export visible chats to a text file (sensitive replies never exported)", folder))
        { ReplyText.Text = "[Local] Chat export cancelled, Sir."; return; }
        try { SetReply("[Local] Chat exported, Sir: " + ChatStore.Export(),
                       "Chat exported, Sir."); }
        catch (Exception ex) { ReplyText.Text = "[Local] Chat export failed: " + FriendlyError.Safe(ex); }
    }
    async void OnClearChat(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync("chat_clear",
                $"Delete ALL {ChatStore.Count()} saved chats permanently", "JarvisNew chats"))
        { ReplyText.Text = "[Local] Clear chats cancelled, Sir."; return; }
        int n = ChatStore.Clear();
        ChatList.Children.Clear();
        SetReply($"[Local] Cleared {n} chats, Sir.", $"Cleared {n} chats, Sir.");
    }

    // ---- Milestone 8: production commands ----
    string _setupNote = "";
    async void OpenSetup()
    {
        var bs0 = BrainSettings.Load();
        _loadingProviderUi = true;
        SetupProviderBox.SelectedIndex = ProviderIndex(bs0.Provider);
        _loadingProviderUi = false;
        OnSetupProviderChanged(this, null!);
        SetupText.Text = HealthCheck.SetupStateText();
        SetupStatus.Text = "Checking brain…";
        SetupProgress.Visibility = Visibility.Collapsed;
        SetupPanel.Visibility = Visibility.Visible;
        try {
            var st = await BrainSetup.StatusAsync();
            SetupStatus.Text = _setupNote + st.Text + (st.Ready
                ? " You can finish setup." :
                " AI provider = smart cloud. Local = private, downloads Ollama + model once.");
        } catch { SetupStatus.Text = "Brain check failed; offline answers still work."; }
    }
    void OnBrainSetup(object sender, RoutedEventArgs e)
    { SettingsPanel.Visibility = Visibility.Collapsed; OpenSetup(); }
    async Task CheckBrainOnLaunchAsync()
    {
        try
        {
            var st = await BrainSetup.StatusAsync();
            string choice = BrainSetupState.Load().Choice;
            string act = BrainSetup.LaunchAction(
                _prod.FirstRunDone, choice, st);
            JarvisCore.Log($"brainLaunch action={act} ready={st.Ready} " +
                           $"model={st.Model} choice={choice}");
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_prod.ProfileAsked && act != "wizard")
                {
                    _setupNote = "Ek minute, Sir/Madam — profile batao " +
                        "taki Jarvis sahi naam se bulaye. ";
                    OpenSetup();
                }
                BrainStatusLabel.Text = act == "ready"
                    ? "🧠 " + BrainSetup.ReadyLine(st)
                    : act == "offline" ? "🧠 Offline mode"
                    : "🧠 Brain setup baki hai — screen par choose karo";
                if (act == "wizard")
                {
                    OpenSetup();
                    // v5.8.2 one install consent: auto local brain,
                    // no manual steps, progress on setup screen.
                    string consent = Path.Combine(
                        JarvisCore.DataDir, "brain-auto-consent.txt");
                    if (File.Exists(consent) && choice.Length == 0)
                        _ = AutoLocalBrainAsync();
                }
                else if (act == "ready" && !_prod.FirstRunDone &&
                         choice.Length > 0)
                {
                    // v5.8.2 old settings found (kept data after
                    // uninstall/reinstall): ask on screen, never
                    // silently reuse. Finish = keep, or change it.
                    _setupNote = "Purani settings mili, Sir — " +
                        BrainSetup.ReadyLine(st) +
                        ". Yehi rakhu to 'Finish setup' dabao, " +
                        "badalna hai to neeche se choose karo. ";
                    OpenSetup();
                }
                else if (act == "ready")
                    ReplyText.Text = "[Brain] " + BrainSetup.ReadyLine(st) +
                        ", Sir. Settings me 'Run brain setup again' bhi hai.";
                else
                    ReplyText.Text = "[Brain] Offline mode, Sir. " +
                        "Settings se brain setup kar sakte ho.";
            });
        }
        catch (Exception ex)
        { JarvisCore.Log("brainLaunch check fail: " + ex.Message); }
    }
    async Task AutoLocalBrainAsync()
    {
        SetupProgress.Visibility = Visibility.Visible;
        SetupProgress.Value = 0;
        SetupStatus.Text = "Free local brain auto setup shuru, Sir — " +
            "Ollama + best free model is PC ke liye. Koi account nahi chahiye.";
        try
        {
            string msg = await BrainSetup.SetupLocalAsync(pr =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    SetupProgress.Value = pr.Percent;
                    SetupStatus.Text = $"{pr.Percent}% {pr.Text}";
                });
            });
            SetupStatus.Text = msg + " Finish setup dabao, Sir.";
            BrainStatusLabel.Text = "🧠 " + msg;
            ReplyText.Text = "[Brain] " + msg;
        }
        catch (Exception ex)
        {
            SetupStatus.Text = "Local brain auto setup nahi hua, Sir: " +
                FriendlyError.Safe(ex) +
                " Internet check karke 'Local brain auto setup' fir dabao. " +
                "Tab tak hologram/commands/offline answers chalte rahenge.";
            BrainStatusLabel.Text = "🧠 Brain setup baki hai — retry karo";
        }
    }
    void OnWindowToggle(object sender, RoutedEventArgs e)
    {
        ToggleWindowMode();
        ReplyText.Text = _isFullScreen
            ? "[Local] Full screen, Sir. Upar 'Window' button ya Esc dabao normal view ke liye."
            : "[Local] Window mode, Sir. Upar 'Full screen' button se bada kar sakte ho.";
    }
    void OnMicTest(object sender, RoutedEventArgs e)
    {
        if (_voice.IsListening) { _voice.StopListening(send: true); return; }
        _micTest = true;
        VoiceState.Text = "Mic test: bolo kuch, Sir… (3-4 second, fir ruk jao)";
        StartListeningUi("Mic test — bolo, Sir…");
    }
    async void OnSetupProvider(object sender, RoutedEventArgs e)
    {
        string id = ProviderIdAt(Math.Max(0, SetupProviderBox.SelectedIndex));
        var def = AiProviders.ById(id);
        if (SetupKeyBox.Password.Trim().Length < 8)
        { SetupStatus.Text = $"Paste {def.Display} key first, Sir."; return; }
        if (id == "custom")
        {
            var (ok, _, error) =
                AiProviders.ValidateCustomBaseUrl(SetupCustomUrlBox.Text);
            if (!ok) { SetupStatus.Text = error; return; }
            if (SetupModelBox.Text.Trim().Length == 0)
            { SetupStatus.Text = "Type custom model name first, Sir."; return; }
        }
        var s = BrainSettings.Load();
        s.Provider = id;
        s.SetModel(id, SetupModelBox.Text);
        if (id == "custom")
            s.CustomBaseUrl =
                AiProviders.ValidateCustomBaseUrl(SetupCustomUrlBox.Text).url;
        s.Save(SetupKeyBox.Password);
        SetupKeyBox.Password = "";
        BrainSetupState.Load().Save(id, s.ModelFor(id));
        SetupStatus.Text = $"Testing {def.Display}…";
        try {
            var r = await new BrainRouter().TestSelectedAsync();
            SetupStatus.Text = $"[{r.Brain}] {r.Text} Finish setup, Sir.";
        } catch (Exception ex) { SetupStatus.Text = "Key saved, test failed: " + FriendlyError.Safe(ex); }
    }
    async void OnSetupLocalBrain(object sender, RoutedEventArgs e)
    {
        var st = await BrainSetup.StatusAsync();
        if (!await ConfirmAsync("brain_local_setup",
            $"Download official Ollama if missing, install for this user (no admin), download local model {st.Model} (about 1-2 GB), start and verify",
            "ollama.com + local model")) { SetupStatus.Text = "Local setup cancelled, Sir."; return; }
        SetupProgress.Visibility = Visibility.Visible; SetupProgress.Value = 0;
        try {
            string msg = await BrainSetup.SetupLocalAsync(pr => {
                DispatcherQueue.TryEnqueue(() => {
                    SetupProgress.Value = pr.Percent;
                    SetupStatus.Text = $"{pr.Percent}% {pr.Text}"; });
            });
            SetupStatus.Text = msg + " Finish setup, Sir.";
            ReplyText.Text = "[Brain] " + msg;
        } catch (Exception ex) {
            SetupStatus.Text = "Local setup nahi hua, Sir: " +
                FriendlyError.Safe(ex) +
                " Internet check karke 'Local brain auto setup' fir dabao (retry). " +
                "Tab tak hologram, commands aur offline answers chalte rahenge. " +
                "Brain ready ka jhootha dawa nahi karunga.";
        }
    }
    void OnSetupOffline(object sender, RoutedEventArgs e)
    {
        BrainSetupState.Load().Save("offline", "");
        SetupStatus.Text = "Offline only, Sir. Built-in answers work; Brain setup anytime in Settings.";
    }
    void OnOpenSetup(object sender, RoutedEventArgs e)
    {
        SettingsPanel.Visibility = Visibility.Collapsed;
        OpenSetup();
    }
    void SaveProfileFromSetup()
    {
        _prod.UserName = SetupNameBox.Text.Trim();
        _prod.CallName = SetupCallNameBox.Text.Trim();
        _prod.Gender = (SetupGenderBox.SelectedItem as ComboBoxItem)
            ?.Content?.ToString() ?? "";
        _prod.Honorific = SetupHonorificBox.SelectedIndex switch
        { 1 => "Madam", 2 => "Name", 3 => "None", _ => "Sir" };
        _prod.ProfileAsked = true;
        _prod.Save();
    }
    void OnSaveProfile(object sender, RoutedEventArgs e)
    {
        _prod.UserName = ProfileNameBox.Text.Trim();
        _prod.CallName = ProfileCallNameBox.Text.Trim();
        _prod.Honorific = ProfileHonorificBox.SelectedIndex switch
        { 1 => "Madam", 2 => "Name", 3 => "None", _ => "Sir" };
        _prod.ProfileAsked = true;
        _prod.Save();
        SettingsStatus.Text = "Profile saved. Hello" +
            (_prod.Address.Length > 0 ? ", " + _prod.Address : "") + ".";
    }
    void OnFinishSetup(object sender, RoutedEventArgs e)
    {
        SaveProfileFromSetup();
        _prod.CompleteSetup();
        SetupPanel.Visibility = Visibility.Collapsed;
        _ = CheckBrainOnLaunchAsync(); // show clear brain-ready line
        ReplyText.Text = "[Local] Setup done, Sir. Say 'health check' any time.";
    }
    void OnSetupOpenSettings(object sender, RoutedEventArgs e)
    {
        SetupPanel.Visibility = Visibility.Collapsed;
        OpenSettings();
    }
    async void OnSetupTestVoice(object sender, RoutedEventArgs e)
    {
        SetupStatus.Text = "Testing voice (Piper)…";
        try
        {
            await _voice.SpeakAsync("Jarvis voice online, Sir.", _voiceSettings.Speed);
            SetupStatus.Text = "Voice test playing, Sir. " + VoicePaths.StatusText();
        }
        catch (Exception ex) { SetupStatus.Text = "Voice test failed: " + FriendlyError.Safe(ex); }
    }
    async void OnBackupNow(object sender, RoutedEventArgs e)
    {
        string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "JarvisNotes");
        if (!await ConfirmAsync("backup_jarvis",
                "Create backup zip (database/settings/skills/plugins/models list; AI provider keys NOT included)",
                folder))
        { SettingsStatus.Text = "Backup cancelled, Sir."; return; }
        try { SettingsStatus.Text = "Backup saved, Sir: " + BackupService.CreateBackup(); }
        catch (Exception ex) { SettingsStatus.Text = "Backup failed: " + FriendlyError.Safe(ex); }
    }
    void OnHealthCheck(object sender, RoutedEventArgs e) =>
        SettingsStatus.Text = HealthCheck.Run();

    async Task<(string reply, string tag)?> TryProductionAsync(string q)
    {
        q = Fuzzy.Fix(q);
        string t = q.Trim().ToLowerInvariant().TrimEnd('.', '!', '?').Trim();
        t = System.Text.RegularExpressions.Regex.Replace(t, @"^(jarvis[,\s]+|please\s+)", "");
        if (ChatPanelPolicy.IsToggleCommand(t))
        {
            SetChatOpen(!_chatOpen);
            return (_chatOpen ? "Chat panel open, Sir. Ctrl+H hides it."
                              : "Chat panel hidden, Sir. Ctrl+H shows it.", "Local");
        }
        if (ChatPanelPolicy.ParseCommand(t) is bool wantChat)
        {
            SetChatOpen(wantChat);
            return (wantChat ? "Chat panel open, Sir." : "Chat panel hidden, Sir.", "Local");
        }
        if (t is "theme" or "theme status" or "what theme")
            return ($"Theme is {JarvisTheme.Name}, Sir. Say 'theme blue' or 'theme orange'.", "Local");
        if (t is "theme blue" or "blue theme" or "theme cyan")
        { SetTheme(true); return ("Blue theme on, Sir. Blue core centre.", "Local"); }
        if (t is "theme orange" or "orange theme")
        { SetTheme(false); return ("Orange theme back, Sir. Exact previous design.", "Local"); }
        if (WindowModePolicy.IsToggleCommand(t))
        {
            ToggleWindowMode();
            return (_isFullScreen
                ? "Full screen, Sir. F11 or Esc for window mode."
                : "Window mode, Sir. F11 or Alt+Enter for full screen.", "Local");
        }
        if (WindowModePolicy.ParseCommand(t) is bool wantFull)
        {
            ApplyWindowMode(wantFull);
            return (wantFull
                ? "Full screen, Sir. F11 or Esc for window mode."
                : "Window mode, Sir. Drag edges to resize; F11 for full screen.", "Local");
        }
        if (t is "window status" or "screen mode" or "display mode")
            return ($"Jarvis is in {(_isFullScreen ? "full screen" : "window")} mode, Sir. " +
                    "F11 or Alt+Enter toggles; choice is remembered.", "Local");
        if (t is "setup" or "setup wizard" or "first run" or "first run setup" or "open setup" or "brain setup" or "setup brain" or "local brain setup")
        { OpenSetup(); return ("Setup wizard open, Sir.", "Local"); }
        if (t is "version" or "about" or "about jarvis" or "what version" or
            "jarvis version" or "your version")
            return (AppInfo.AboutText(), "Local");
        if (t is "health check" or "jarvis health" or "health" or "check health")
            return (HealthCheck.Run(), "Local");
        if (t is "backup jarvis" or "backup now" or "create backup" or "backup")
        {
            string folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "JarvisNotes");
            if (!await ConfirmAsync("backup_jarvis",
                    "Create backup zip (database/settings/skills/plugins/models list; AI provider keys NOT included)",
                    folder))
                return ("Backup cancelled, Sir.", "Local");
            try { return ("Backup saved, Sir: " + BackupService.CreateBackup(), "Local"); }
            catch (Exception ex) { return ("Backup failed, Sir: " + FriendlyError.Safe(ex), "Local"); }
        }
        if (t is "restore" or "restore jarvis" or "restore info" or "restore backup")
        {
            if (!await ConfirmAsync("restore_info",
                    "Show manual restore steps (nothing is overwritten automatically)",
                    JarvisCore.DataDir))
                return ("Restore cancelled, Sir. Nothing changed.", "Local");
            return (BackupService.RestoreInfoText(), "Local");
        }
        if (t is "update check" or "check update" or "check for update" or
            "check for updates" or "any update")
            return (UpdateCheck.Check().text, "Local");
        if (t is "autostart" or "autostart status" or "start with windows status")
            return (Autostart.StatusText() + ", Sir. Say 'autostart on' or 'autostart off'.", "Local");
        if (t is "autostart on" or "start with windows on" or "enable autostart")
        {
            if (!await ConfirmAsync("autostart_on",
                    "Start Jarvis automatically when you sign in to Windows (HKCU Run, this user only, no admin)",
                    Autostart.ExePath))
                return ("Autostart unchanged, Sir.", "Local");
            Autostart.Set(true);
            return ("Autostart ON, Sir. Jarvis will start when you sign in.", "Local");
        }
        if (t is "autostart off" or "start with windows off" or "disable autostart")
        {
            if (!await ConfirmAsync("autostart_off",
                    "Stop Jarvis starting automatically with Windows", "HKCU Run / JarvisNew"))
                return ("Autostart unchanged, Sir.", "Local");
            Autostart.Set(false);
            return ("Autostart OFF, Sir.", "Local");
        }
        if (t is "safe mode" or "safe mode status")
            return ($"Safe mode is {(_prod.SafeMode ? "ON" : "OFF")}, Sir. " +
                    "Say 'safe mode on' or 'safe mode off' (applies next start for wake word).", "Local");
        if (t is "safe mode on" or "enable safe mode")
        {
            if (!await ConfirmAsync("safe_mode_on",
                    "Turn safe mode ON (no wake word, low quality)", "Jarvis"))
                return ("Safe mode unchanged, Sir.", "Local");
            _prod.SafeMode = true; _prod.Save(); _effectiveQuality = "Low";
            return ("Safe mode ON, Sir. Restart Jarvis for full effect.", "Local");
        }
        if (t is "safe mode off" or "disable safe mode")
        {
            if (!await ConfirmAsync("safe_mode_off",
                    "Turn safe mode OFF (normal wake word and quality)", "Jarvis"))
                return ("Safe mode unchanged, Sir.", "Local");
            _prod.SafeMode = false; _prod.Save();
            _effectiveQuality = _holoSettings.Quality;
            return ("Safe mode OFF, Sir. Restart Jarvis for full effect.", "Local");
        }
        if (t is "auto quality" or "auto quality status")
            return ($"Auto quality is {(_prod.AutoQuality ? "ON" : "OFF")}, Sir. " +
                    $"Current quality {_effectiveQuality}, FPS about {_fpsEma:F0}.", "Local");
        if (t is "crash log" or "show crash log" or "last crash")
            return (CrashLog.LastLines(), "Local");
        if (t is "minimize" or "minimise" or "minimize jarvis")
        {
            try
            {
                if (_isFullScreen) ApplyWindowMode(false);
                (AppWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter)?.Minimize();
                return ("Minimized, Sir. Click Jarvis in the taskbar to return.", "Local");
            }
            catch (Exception ex) { return ("Could not minimize, Sir: " + FriendlyError.Safe(ex), "Local"); }
        }
        if (t is "quit" or "exit" or "close jarvis" or "quit jarvis")
        { _reallyQuit = true; Close(); return ("Closing, Sir.", "Local"); }
        return null;
    }

    // ---- Milestone 6: memory + agents + skills ----
    void OnCancelTask(object sender, RoutedEventArgs e) => _agentCts?.Cancel();

    async Task<bool> ConfirmAsync(string tool, string summary, string target) =>
        await ApprovalGate.AskAsync(AskApprovalAsync,
            new ApprovalRequest(tool, 2, summary, target), TimeSpan.FromSeconds(60));

    async void OnExportMemory(object sender, RoutedEventArgs e)
    {
        string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "JarvisNotes");
        if (!await ConfirmAsync("memory_export", "Export all memories to a text file", folder))
        { SettingsStatus.Text = "Export cancelled, Sir."; return; }
        try { SettingsStatus.Text = "Memory exported, Sir: " + _memory.ExportTo(folder); }
        catch (Exception ex) { SettingsStatus.Text = "Export failed: " + FriendlyError.Safe(ex); }
    }

    async void OnClearMemory(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync("memory_clear",
                $"Delete ALL {_memory.Count()} saved memories permanently", "JarvisNew memory"))
        { SettingsStatus.Text = "Clear cancelled, Sir."; return; }
        int n = _memory.ForgetAll();
        MemoryState.Text = "Memories saved: 0";
        SettingsStatus.Text = $"Cleared {n} memories, Sir.";
    }

    async Task<string> RunPlanUiAsync(AgentPlan plan, long resumeId = -1, int startAt = 0,
        List<string>? prior = null)
    {
        if (!_agentSettings.AgentsEnabled)
            return "Agents are off in Settings, Sir.";
        _agentCts?.Cancel();
        _agentCts = new CancellationTokenSource();
        _agentRunning = true;
        _state = JarvisState.Thinking;
        TaskText.Text = $"Task: {plan.Title} ({plan.Steps.Count} steps, plan: {plan.Source})";
        TaskPanel.Visibility = Visibility.Visible;
        var runner = new AgentRunner(Tools, _memory, _taskStore, _holo)
        {
            Progress = msg => DispatcherQueue.TryEnqueue(() =>
            {
                TaskText.Text = $"Task: {plan.Title}\n{msg}";
                ReplyText.Text = "[Agent] " + msg;
            })
        };
        try
        {
            return await runner.RunAsync(plan, _agentCts.Token, resumeId, startAt, prior);
        }
        finally
        {
            _agentRunning = false;
            TaskPanel.Visibility = Visibility.Collapsed;
            if (_holo.Active) { _morphTarget = 1; _state = JarvisState.Object; }
        }
    }

    // Returns (reply, tag) when q is a memory/agent/skill command, else null.
    async Task<(string reply, string tag)?> TryAgentMemoryAsync(string q)
    {
        q = Fuzzy.Fix(q);
        string raw = q.Trim();
        string t = raw.ToLowerInvariant().TrimEnd('.', '!', '?').Trim();
        t = System.Text.RegularExpressions.Regex.Replace(t, @"^(jarvis[,\s]+|please\s+)", "");
        bool memOn = _agentSettings.MemoryEnabled;

        // ---- Memory commands ----
        var remember = System.Text.RegularExpressions.Regex.Match(raw,
            @"^remember(?:\s+that|\s+this)?[:\s]+(.+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (remember.Success && !t.StartsWith("remember me"))
        {
            if (!memOn) return ("Memory is off in Settings, Sir.", "Memory");
            string fact = remember.Groups[1].Value.Trim();
            // "remember that I like tea" -> store as Sir-fact when possible.
            string stored = MemoryExtract.TryExtract(fact) ?? fact;
            if (_memory.Remember(stored, source: "user") == -2)
                return ("Eta secret mone hoy, Sir — password/OTP/key memory te save kori na. " +
                        "Settings e secret rakho.", "Memory");
            return ($"Remembered, Sir: {stored}. Memories saved: {_memory.Count()}.", "Memory");
        }
        if (t is "what do you remember" or "list memories" or "show memories" or "my memories" or
            "list memory" or "show memory" or "memory list")
        {
            var facts = _memory.List(10);
            return (facts.Count == 0
                ? "No memories saved yet, Sir. Say 'remember that I like tea'."
                : $"I remember {_memory.Count()} facts, Sir:\n" +
                  string.Join("\n", facts.Select(f => $"- [{f.Category}] {f.Fact}")), "Memory");
        }
        var searchMem = System.Text.RegularExpressions.Regex.Match(raw,
            @"^(?:search memory(?:\s+for)?|what do you know about|do you remember)\s+(.+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (searchMem.Success)
        {
            string query = searchMem.Groups[1].Value.Trim().TrimEnd('?');
            var hits = _memory.Search(query, 5);
            return (hits.Count == 0
                ? $"No memory about '{query}', Sir."
                : "From memory, Sir:\n" + string.Join("\n", hits.Select(h => "- " + h.Fact)), "Memory");
        }
        if (t is "forget all" or "forget everything" or "clear memory" or "clear all memory" or
            "delete all memories" or "forget all memories")
        {
            if (!await ConfirmAsync("memory_clear",
                    $"Delete ALL {_memory.Count()} saved memories permanently", "JarvisNew memory"))
                return ("Cancelled, Sir. Memories kept.", "Memory");
            int n = _memory.ForgetAll();
            return ($"Forgot all {n} memories, Sir.", "Memory");
        }
        var forget = System.Text.RegularExpressions.Regex.Match(raw,
            @"^forget\s+(.+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (forget.Success)
        {
            string match = forget.Groups[1].Value.Trim();
            int matches = _memory.CountForgetMatches(match);
            // H8: deleting more than one fact needs approval.
            if (matches > 1 && !await ConfirmAsync("memory_forget_many",
                    $"Forget {matches} memories matching '{match}' permanently",
                    "JarvisNew memory"))
                return ("Cancelled, Sir. Memories kept.", "Memory");
            int n = _memory.Forget(match);
            return (n == 0 ? $"No memory matching '{match}', Sir."
                           : $"Forgot {n} memor{(n == 1 ? "y" : "ies")} matching '{match}', Sir.", "Memory");
        }
        if (t is "export memory" or "export memories" or "save memory to file")
        {
            string folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "JarvisNotes");
            if (!await ConfirmAsync("memory_export", "Export all memories to a text file", folder))
                return ("Export cancelled, Sir.", "Memory");
            try { return ("Memory exported, Sir: " + _memory.ExportTo(folder), "Memory"); }
            catch (Exception ex) { return ("Export failed, Sir: " + FriendlyError.Safe(ex), "Memory"); }
        }

        // ---- Chat search / today summary ----
        var searchChats = System.Text.RegularExpressions.Regex.Match(raw,
            @"^search chats?(?:\s+for)?\s+(.+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (searchChats.Success)
        {
            string query = searchChats.Groups[1].Value.Trim();
            var hits = _memory.SearchChats(query, 6);
            return (hits.Count == 0 ? $"No chats about '{query}', Sir."
                : $"Chats about '{query}', Sir:\n" + string.Join("\n", hits.Select(h =>
                    $"- {h.role}: {(h.text.Length > 110 ? h.text[..110] + "…" : h.text)}")), "Memory");
        }
        if (t is "summarise today" or "summarize today" or "summary of today" or
            "what did we talk about today" or "today summary")
        {
            string local = _memory.SummariseTodayLocal();
            var chats = _memory.TodayChats();
            if (chats.Count >= 4)
            {
                try
                {
                    string transcript = string.Join("\n", chats.TakeLast(30)
                        .Select(c => c.role + ": " + (c.text.Length > 160 ? c.text[..160] : c.text)));
                    var brain = await new BrainRouter().AskAsync(
                        "Summarise today's chat in 3 short simple lines:\n" + transcript,
                        new List<ChatTurn>());
                    if (brain.Brain != "Local") return (brain.Text, brain.Brain);
                }
                catch { /* local summary below */ }
            }
            return (local, "Local");
        }
        var talked = System.Text.RegularExpressions.Regex.Match(raw,
            @"^what did we talk about\s+(.+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (talked.Success)
        {
            string query = talked.Groups[1].Value.Trim().TrimEnd('?');
            var hits = _memory.SearchChats(query, 6);
            var facts = _memory.Search(query, 3);
            if (hits.Count == 0 && facts.Count == 0)
                return ($"We have not talked about '{query}' in saved chats, Sir.", "Memory");
            string reply = $"About '{query}', Sir:";
            if (facts.Count > 0) reply += "\nMemory: " + string.Join("; ", facts.Select(f => f.Fact));
            if (hits.Count > 0) reply += "\nChats:\n" + string.Join("\n", hits.Select(h =>
                $"- {h.role}: {(h.text.Length > 110 ? h.text[..110] + "…" : h.text)}"));
            return (reply, "Memory");
        }

        // ---- Agents / routines / skills / tasks ----
        if (t is "list tasks" or "task history" or "show tasks" or "my tasks")
        {
            var tasks = _taskStore.List(10);
            return (tasks.Count == 0 ? "No agent tasks yet, Sir."
                : "Agent tasks, Sir:\n" + string.Join("\n", tasks.Select(x =>
                    $"- #{x.id} [{x.status}] {x.title}")), "Agent");
        }
        if (t is "cancel task" or "stop task" or "cancel agent")
        {
            if (_agentRunning) { _agentCts?.Cancel(); return ("Cancelling task, Sir.", "Agent"); }
            return ("No task is running, Sir.", "Agent");
        }
        if (t is "resume task" or "continue task" or "resume interrupted task")
        {
            if (_taskStore.LatestInterrupted() is not { } last)
                return ("No interrupted task to resume, Sir.", "Agent");
            string resumed = await RunPlanUiAsync(last.plan, last.id, last.next, last.results);
            return (resumed, "Agent");
        }
        if (t is "list skills" or "skills" or "show skills")
        {
            var skills = _skills.List();
            return ("Skills, Sir:\n" + string.Join("\n", skills.Select(s =>
                $"- {s.Name} (say '{s.Trigger}'): {s.Description} [{s.Steps.Count} steps]")) +
                "\nSay 'run skill <name>'. Skill files: " + _skills.Dir, "Agent");
        }
        var runSkill = System.Text.RegularExpressions.Regex.Match(raw,
            @"^(?:run\s+)?skill\s+(.+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (runSkill.Success)
        {
            var skill = _skills.Find(runSkill.Groups[1].Value);
            if (skill == null) return ($"No skill '{runSkill.Groups[1].Value}', Sir. Say 'list skills'.", "Agent");
            if (SkillsStore9.State().TryGetValue(skill.Name, out bool skillOn) && !skillOn)
                return ($"Skill '{skill.Name}' is disabled, Sir. Say 'enable skill {skill.Name}'.", "Agent");
            return (await RunPlanUiAsync(new AgentPlan(skill.Name, skill.Steps, "skill")), "Agent");
        }
        if (t is "morning briefing" or "briefing" or "good morning jarvis" or "good morning")
        {
            string head = $"Good morning, Sir. {DateTime.Now:dddd h:mm tt}, battery {HologramScene.BatteryText()}.\n";
            return (head + await RunPlanUiAsync(AgentPlanner.MorningBriefing()), "Agent");
        }
        if (t is "system checkup" or "checkup" or "pc checkup" or "health check")
            return (await RunPlanUiAsync(AgentPlanner.SystemCheckup()), "Agent");
        if (t is "study helper" or "quiz me" or "study quiz" or "help me study")
        {
            string result = await RunPlanUiAsync(AgentPlanner.StudyHelper());
            var facts = _memory.Search("learning study exam course", 3);
            string quiz = facts.Count > 0
                ? $"\nQuiz, Sir: explain in your words — {facts[0].Fact}. Then tell me one example."
                : "\nQuiz, Sir: tell me what topic you are studying, and say 'remember that I am learning <topic>'.";
            return (result + quiz, "Agent");
        }
        // Skill trigger phrase (e.g. "focus mode")
        if (_skills.Find(t) is { } byTrigger && byTrigger.Trigger.ToLowerInvariant() == t &&
            !(SkillsStore9.State().TryGetValue(byTrigger.Name, out bool trigOn) && !trigOn))
            return (await RunPlanUiAsync(new AgentPlan(byTrigger.Name, byTrigger.Steps, "skill")), "Agent");

        var agentCmd = System.Text.RegularExpressions.Regex.Match(raw,
            @"^(?:agent[:\s]+|do task[:\s]+|task[:\s]+)(.+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (agentCmd.Success)
        {
            string task = agentCmd.Groups[1].Value.Trim();
            if (!_agentSettings.AgentsEnabled) return ("Agents are off in Settings, Sir.", "Agent");
            _state = JarvisState.Thinking; ReplyText.Text = "[Agent] Planning, Sir…";
            var plan = AgentPlanner.LocalPlan(task);
            if (plan == null)
            {
                try { plan = await new BrainRouter().PlanAsync(task); }
                catch (OperationCanceledException) { return ("Planning cancelled, Sir.", "Agent"); }
            }
            if (plan == null)
                return ($"I could not make a safe plan for '{task}', Sir. Try: agent: system checkup, " +
                        "agent: find my budget file, agent: open notepad and show earth. " +
                        "Shell/admin plans are always refused.", "Agent");
            return (await RunPlanUiAsync(plan), "Agent");
        }

        // ---- Auto-extract clear personal facts ----
        if (memOn && _agentSettings.AutoExtract && MemoryExtract.TryExtract(raw) is string extractedFact)
        {
            _memory.Remember(extractedFact, source: "auto");
            return ($"Noted and remembered, Sir: {extractedFact}.", "Memory");
        }
        return null;
    }

    // ---- Call Mode (next version): continuous conversation ----
    void SetCallState(CallState state)
    {
        CallMode.State = state;
        _state = state switch
        {
            CallState.Listening => JarvisState.Listening,
            CallState.Thinking => JarvisState.Thinking,
            CallState.Speaking => JarvisState.Speaking,
            _ => _holo.Active ? JarvisState.Object : JarvisState.Idle,
        };
        CallStateLabel.Text = state switch
        {
            CallState.Listening => "📞 Call — Listening… bolo, Sir",
            CallState.Thinking => "📞 Call — Thinking…",
            CallState.Speaking => "📞 Call — Speaking… (beech me bolo, ruk jaunga)",
            _ => "📞 Call",
        };
    }

    void OnCallButton(object sender, RoutedEventArgs e)
    {
        if (_callActive) { EndCall(speak: true); return; }
        SettingsPanel.Visibility = Visibility.Collapsed;
        StartCall();
    }
    void OnEndCall(object sender, RoutedEventArgs e) => EndCall(speak: true);

    void OnCallMute(object sender, RoutedEventArgs e)
    {
        _callMuted = !_callMuted;
        CallMuteButton.Content = _callMuted ? "🔊 Unmute" : "🔇 Mute";
        if (_callMuted)
        {
            try { _voice.StopSpeaking(); _voice.CancelListening(); } catch { }
            CallStateLabel.Text = "📞 Call — Muted (Unmute dabao)";
        }
        else CallRelisten();
    }

    // ---- v5.9.0 incoming call: Jarvis khud call kare ----
    bool ShowIncomingCall(string kind, string reason, bool important)
    {
        if (!IncomingCallPolicy.ShouldCall(_prod.IncomingCallEnabled,
                _prod.IncomingImportantOnly, _prod.QuietHours, kind,
                important, DateTime.Now, _callActive))
            return false;
        _incomingKind = kind; _incomingReason = reason;
        IncomingCallReason.Text = reason;
        IncomingCallPanel.Visibility = Visibility.Visible; _incomingVisible = true;
        _avatarWasOnBeforeCall = _holoSettings.AvatarMode;
        _ = SetAvatarAsync(true, null);
        _state = JarvisState.Listening;
        JarvisCore.Log("incoming call shown kind=" + kind);
        _ringCts?.Cancel();
        _ringCts = new System.Threading.CancellationTokenSource();
        var token = _ringCts.Token;
        _ = Task.Run(async () =>
        {
            // Ringtone: gentle double-beep, 30 s max, then decline path.
            for (int i = 0; i < 15 && !token.IsCancellationRequested; i++)
            {
                try { Console.Beep(880, 220); await Task.Delay(180, token);
                      Console.Beep(880, 220); await Task.Delay(1400, token); }
                catch { break; }
            }
            if (!token.IsCancellationRequested)
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (IncomingCallPanel.Visibility == Visibility.Visible)
                        DeclineIncoming(auto: true);
                });
        });
        return true;
    }

    void StopRinging()
    {
        try { _ringCts?.Cancel(); } catch { }
        IncomingCallPanel.Visibility = Visibility.Collapsed; _incomingVisible = false;
    }

    // Update summary from connected sources only, honest gaps.
    string BuildUpdateSummary()
    {
        var upcoming = new ToolStore().UpcomingReminders(3);
        string today = upcoming.Count == 0
            ? "Aaj ka kaam: koi reminder/agenda nahi hai"
            : "Aaj ka kaam: " + string.Join("; ",
                upcoming.Select(r => r.title + " (" +
                    r.due.ToLocalTime().ToString("h:mm tt") + ")"));
        var aSet = AssistantSettings.Load();
        string mail = aSet.HasSecret("gmail-token") || aSet.ImapHost.Length > 0
            ? "Mail connected hai, 'mail check karo' bolo to padh dunga"
            : "Mail connected nahi hai, isliye mail update nahi de sakta";
        string project = "Project progress ke liye koi connected project source nahi hai, jo bataoge wahi yaad rakhunga";
        return "Hello, Sir. Update call hai. " + today + ". " +
               mail + ". " + project + ". Bolo, kya karna hai?";
    }

    void OnIncomingAccept(object sender, RoutedEventArgs e)
    {
        StopRinging();
        SettingsPanel.Visibility = Visibility.Collapsed;
        StartCall(BuildUpdateSummary());
    }

    void DeclineIncoming(bool auto)
    {
        StopRinging();
        if (!_avatarWasOnBeforeCall && !_callActive)
            _ = SetAvatarAsync(false, null);
        string msg = IncomingCallPolicy.DeclineMessage(_incomingReason);
        try
        {
            new ToolStore().AddReminder(_incomingReason,
                DateTimeOffset.Now.AddMinutes(
                    IncomingCallPolicy.DeclineSnoozeMinutes));
        }
        catch { }
        JarvisCore.SaveChat("jarvis", msg);
        SetReply("[Call] " + msg, msg);
        _state = JarvisState.Idle;
        MaybeRestartWake();
    }
    void OnIncomingDecline(object sender, RoutedEventArgs e) =>
        DeclineIncoming(auto: false);
    void OnTestIncomingCall(object sender, RoutedEventArgs e)
    {
        SettingsPanel.Visibility = Visibility.Collapsed;
        if (!ShowIncomingCall("today",
                "Test update call: aaj ka kaam, project progress, mail update.",
                important: true))
            SetReply("[Call] Incoming call abhi band hai ya quiet hours hai, Sir. Settings me check karo.",
                     "Incoming call abhi band hai ya quiet hours hai, Sir. Settings me check karo.");
    }

    void StartCall(string? firstLine = null)
    {
        if (_callActive) { CallRelisten(); return; }
        _callActive = true;
        _callMuted = false;
        CallMuteButton.Content = "🔇 Mute";
        CallMode.Active = true;
        _callSilences = 0;
        // Animated avatar saamne: modest man/woman, lip-sync + blink
        // + nod/lean/gesture. Previous core/avatar choice restored
        // on End. Model missing = honest note, call still works.
        _avatarWasOnBeforeCall = _holoSettings.AvatarMode;
        _ = SetAvatarAsync(true, null).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && !_avatarHolo.Active)
                DispatcherQueue.TryEnqueue(() =>
                    CallNoteLabel.Text = "Avatar model library me nahi hai, Sir — core dikhega, call chalegi. " + CallMode.HonestNote);
        });
        _wakeArmed = false;
        _dictating = false; _micTest = false;
        try { _voice.CancelListening(); _voice.StopSpeaking(); } catch { }
        CallPanel.Visibility = Visibility.Visible;
        string greet = firstLine ?? ("Hello, Sir. Call mode on hai. Bolo, mai sun raha hu. " +
            "Beech me bolne se mai ruk jaunga. Band karna ho to bolo, bye.");
        JarvisCore.SaveChat("jarvis", greet);
        SetReply("[Call] " + greet, greet);
        SetCallState(CallState.Speaking);
        SpeakReply(greet); // PlaybackFinished -> CallRelisten
        JarvisCore.Log("call mode started");
    }

    void EndCall(bool speak)
    {
        if (!_callActive) return;
        _callActive = false;
        _callMuted = false;
        CallMode.Active = false;
        CallMode.State = CallState.Off;
        CallPanel.Visibility = Visibility.Collapsed;
        if (!_avatarWasOnBeforeCall) _ = SetAvatarAsync(false, null);
        try { _voice.CancelListening(); } catch { }
        _state = _holo.Active ? JarvisState.Object : JarvisState.Idle;
        JarvisCore.Log("call mode ended");
        if (speak)
        {
            string bye = "Theek hai, Sir. Call band. Phir baat karte hain.";
            JarvisCore.SaveChat("jarvis", bye);
            SetReply("[Call] " + bye, bye);
            SpeakReply(bye); // call inactive: no re-listen, wake resumes
        }
        else MaybeRestartWake();
    }

    // Next turn: listen again (VAD ends the turn on silence).
    void CallRelisten()
    {
        if (!_callActive || _callMuted) return;
        if (_voice.IsListening) return; // barge capture already running
        SetCallState(CallState.Listening);
        ReplyText.Text = "[Call] Listening… bolo, Sir.";
        _voice.StartListening(callMode: true);
        if (!_voice.IsListening && _callActive)
        {
            // Mic failed to open; Error handler ends the call.
            SetCallState(CallState.Thinking);
        }
    }

    // A heard call turn: end/adaptation handled locally, anything
    // else goes through the normal intent-first pipeline
    // (commands, holograms, brain) with short spoken replies.
    void HandleCallTurn(string heardRaw)
    {
        string heard = CallMode.NormalizeHeard(heardRaw);
        if (heard.Length == 0) { CallRelisten(); return; }
        _callSilences = 0;
        _lastCallHeard = heard;
        if (CallMode.IsEndCommand(heard)) { EndCall(speak: true); return; }
        if (CallAdaptParser.Parse(heard) is { } adapt)
        {
            // Save everywhere it must survive: rules/mistake store,
            // long-term memory, and (for mistakes) the brain
            // mistake notebook. Secrets already refused by parser.
            _callStore.Add(adapt.Kind,
                adapt.Kind == "mistake" ? adapt.Value : adapt.MemoryFact);
            try
            {
                _memory.Remember(adapt.MemoryFact,
                    category: adapt.Kind == "preference" ? "preference"
                        : adapt.Kind == "name" || adapt.Kind == "callname"
                            ? "identity" : "general",
                    source: "call-mode");
            }
            catch { }
            if (adapt.Kind == "mistake")
                BrainV51.AddCallMistake(heard, adapt.Value);
            if (adapt.Kind == "callname")
            {
                _prod.CallName = adapt.Value;
                _prod.Honorific = "Name";
                _prod.ProfileAsked = true;
                _prod.Save();
            }
            if (adapt.Kind == "name" && _prod.UserName.Length == 0)
            {
                _prod.UserName = adapt.Value;
                _prod.Save();
            }
            AppendChat("user", heard);
            JarvisCore.SaveChat("user", heard);
            JarvisCore.SaveChat("jarvis", adapt.Reply);
            SetReply("[Call] " + adapt.Reply, adapt.Reply);
            SetCallState(CallState.Speaking);
            SpeakReply(adapt.Reply); // finished -> re-listen
            JarvisCore.Log("call adaptation saved kind=" + adapt.Kind);
            return;
        }
        SetCallState(CallState.Thinking);
        SendQuestion(heard);
    }

    async Task MaybeMorningBriefingAsync()
    {
        try
        {
            if (!BriefingOnOpen.ShouldBrief(_prod.BriefingOnOpen,
                    _prod.LastBriefingDate, DateTime.Now,
                    _prod.SafeMode, _callActive)) return;
            _prod.LastBriefingDate = DateTime.Now.ToString("yyyy-MM-dd");
            _prod.Save();
            string lastUser = JarvisCore.RecentHistory(6)
                .LastOrDefault(t => t.Role == "user")?.Text ?? "";
            string lang = LangMirror.Detect(lastUser) switch
            { LangMirror.Lang.Hi => "hi", LangMirror.Lang.Bn => "bn", _ => "en" };
            string weather = "";
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(12000);
                weather = await Briefing.WeatherAsync(cts.Token);
                if (weather.Contains("could not fetch")) weather = "";
            }
            catch { weather = ""; }
            var agenda = new ToolStore().UpcomingReminders(5)
                .Where(r => r.due.ToLocalTime().Date == DateTime.Today)
                .Select(r => r.title + " " + r.due.ToLocalTime().ToString("h:mm tt"))
                .ToList();
            agenda.AddRange(Briefing.UpcomingCalendar(1)
                .Select(e => e.Title + " " + e.When.ToLocalTime().ToString("h:mm tt")));
            var brainState = BrainSetupState.Load();
            string brainStatus = brainState.Model.Length > 0
                ? "local " + brainState.Model + " ready"
                : BrainSettings.Load().HasKey ? "cloud key saved, local backup ready"
                : "not set up yet — Settings me brain setup karo";
            string text = BriefingOnOpen.Compose(DateTime.Now, lang,
                _prod.Address, weather, agenda,
                HologramScene.BatteryText(), brainStatus);
            JarvisCore.SaveChat("jarvis", text);
            SetReply("[Briefing] " + text.Split('\n')[0], text);
            _state = JarvisState.Speaking;
            SpeakReply(string.Join(" ", text.Split('\n').Take(3)));
            JarvisCore.Log("morning briefing on open done");
        }
        catch (Exception ex) { JarvisCore.Log("briefing failed: " + ex.Message); }
    }

    async void SpeakReply(string reply)
    {
        // v5.4 speech race + stuck-Speaking fix: latest reply wins;
        // muted/empty/failed speech always returns the state to Idle
        // (callers set Speaking before calling), and a watchdog
        // clears Speaking if playback-finished never arrives.
        int gen = ++_speakGen;
        // Call Mode: spoken reply is short (full text stays in
        // chat) and uses the profile honorific (Sir/Madam/name).
        if (_callActive) reply = CallMode.ShortSpoken(reply);
        reply = _prod.ApplyHonorific(reply);
        if (!_voiceSettings.SpeakReplies || _voiceSettings.Muted ||
            (_callActive && _callMuted) ||
            string.IsNullOrWhiteSpace(reply))
        {
            if (_state == JarvisState.Speaking)
                _state = _holo.Active ? JarvisState.Object : JarvisState.Idle;
            if (_callActive)
            {
                // Muted call still continues: brief pause, listen.
                await Task.Delay(600);
                if (gen == _speakGen && !_callMuted) CallRelisten();
            }
            else MaybeRestartWake();
            return;
        }
        try
        {
            _state = JarvisState.Speaking;
            await _voice.SpeakAsync(reply.Length > 400 ? reply[..400] : reply, _voiceSettings.Speed);
            if (gen != _speakGen) return; // newer reply took over
            if (!_voice.IsSpeaking)
            {
                if (_state == JarvisState.Speaking)
                    _state = _holo.Active ? JarvisState.Object : JarvisState.Idle;
                if (_callActive) CallRelisten(); else MaybeRestartWake();
                return;
            }
            // Watchdog: poll until playback ends (normal path is the
            // PlaybackFinished event); never stay Speaking forever.
            for (int i = 0; i < 240 && gen == _speakGen &&
                            _voice.IsSpeaking; i++)
                await Task.Delay(500);
            if (gen == _speakGen && _state == JarvisState.Speaking &&
                !_voice.IsSpeaking)
            {
                _state = _holo.Active ? JarvisState.Object : JarvisState.Idle;
                if (_callActive) CallRelisten(); else MaybeRestartWake();
            }
        }
        catch (Exception ex)
        {
            if (gen != _speakGen) return;
            JarvisCore.Log("voice speak failed: " + ex.Message);
            ReplyText.Text += "\n[Voice] Voice unavailable, Sir.";
            if (_state == JarvisState.Speaking) _state = JarvisState.Idle;
            if (_callActive) CallRelisten(); else MaybeRestartWake();
        }
    }

    // ---- Voice: mic push-to-talk / toggle, barge-in, wake prototype ----
    void StartListeningUi(string label)
    {
        _wakeArmed = false;
        _state = JarvisState.Listening;
        ReplyText.Text = label;
        _voice.StartListening();
        if (!_voice.IsListening && _state == JarvisState.Listening) _state = JarvisState.Idle;
    }

    void OnMic(object sender, RoutedEventArgs e)
    {
        if (_callActive)
        {
            // Mic tap during a call sends the turn now (or barges).
            if (_voice.IsSpeaking) _voice.StopSpeaking();
            if (_voice.IsCallListening) _voice.StopListening(send: true);
            else CallRelisten();
            return;
        }
        if (_voice.IsListening) { _voice.StopListening(send: true); return; }
        if (_voice.IsSpeaking) _voice.StopSpeaking(); // barge-in
        StartListeningUi("Listening… click mic again to send, Esc to cancel.");
    }

    void OnVoiceLevel(float level)
    {
        _micLevel = level; // v5.2 avatar listening nod
        if ((DateTime.Now - _lastLevelUi).TotalMilliseconds < 150) return;
        _lastLevelUi = DateTime.Now;
        int bars = (int)Math.Round(level * 10);
        string meter = new string('█', bars) + new string('░', 10 - bars);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_callActive && CallMode.State == CallState.Listening)
                ReplyText.Text = $"[Call] Listening… {meter}  (bolo, rukne par mai jawab dunga)";
            else if (_state == JarvisState.Listening)
                ReplyText.Text = $"Listening… {meter}  (click mic / release Space to send, Esc cancel)";
        });
    }

    async void OnUtterance(float[] samples)
    {
        if (_micTest)
        {
            _micTest = false;
            try
            {
                var (heard, engine) = await _voice.TranscribeAsync(samples);
                DispatcherQueue.TryEnqueue(() =>
                {
                    VoiceState.Text = $"Mic test OK ({engine}): \"{heard.Trim()}\" — " +
                        VoicePaths.StatusText();
                    ReplyText.Text = $"[Voice] Mic test OK, Sir. Heard: {heard.Trim()}";
                    _state = JarvisState.Idle; MaybeRestartWake();
                });
            }
            catch (Exception ex)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    VoiceState.Text = "Mic test: awaz nahi aayi, Sir. " +
                        "Windows Settings > Privacy > Microphone me access ON karo, " +
                        "sahi mic select karo. " + VoicePaths.StatusText();
                    ReplyText.Text = "[Voice] Mic test fail, Sir: " +
                        FriendlyError.Safe(ex);
                    _state = JarvisState.Idle; MaybeRestartWake();
                });
            }
            return;
        }
        if (_dictating)
        {
            _dictating = false;
            try
            {
                var (heard, _) = await _voice.TranscribeAsync(samples);
                string text = Dictation.Clean(heard);
                if (text.Length == 0)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    { ShowFromTray(); SetReply("[Dictation] No words heard, Sir.", "No words heard, Sir."); });
                    return;
                }
                DispatcherQueue.TryEnqueue(async () =>
                {
                    ShowFromTray();
                    string target = _dictationTargetTitle.Length > 0
                        ? _dictationTargetTitle : "focused app";
                    if (!await ConfirmAsync("dictation_paste",
                            $"Paste dictated text into '{target}':\n{text}",
                            target))
                    {
                        SetReply("[Dictation] Cancelled, Sir. Text not pasted.",
                                 "Dictation cancelled, Sir.");
                        return;
                    }
                    // M9: save clipboard text, verify target foreground,
                    // paste, then restore the user's clipboard.
                    string? savedClip = null;
                    try
                    {
                        var view = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
                        if (view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
                            savedClip = await view.GetTextAsync();
                    }
                    catch { }
                    try
                    {
                        var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
                        pkg.SetText(text);
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
                    }
                    catch { }
                    HideToTray();
                    await Task.Delay(350);
                    Dictation.Restore(_dictationTarget);
                    await Task.Delay(250);
                    if (!ForegroundGuard.StillForeground(_dictationTarget))
                    {
                        SetReply("[Dictation] Window changed, Sir. Paste cancel.",
                                 "Dictation paste cancelled, Sir.");
                    }
                    else
                    {
                        Dictation.Paste();
                        DictationPlus.AddHistory(text);
                        JarvisCore.Log("dictation pasted chars=" + text.Length);
                        await Task.Delay(400);
                    }
                    try
                    {
                        if (savedClip != null)
                        {
                            var back = new Windows.ApplicationModel.DataTransfer.DataPackage();
                            back.SetText(savedClip);
                            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(back);
                        }
                        else Windows.ApplicationModel.DataTransfer.Clipboard.Clear();
                    }
                    catch { }
                });
            }
            catch (Exception ex)
            {
                DispatcherQueue.TryEnqueue(() =>
                { ShowFromTray(); SetReply("[Dictation] Failed, Sir: " + FriendlyError.Safe(ex), "Dictation failed, Sir."); });
            }
            return;
        }
        // Call Mode turn: transcribe, then HandleCallTurn loops.
        if (_callActive)
        {
            DispatcherQueue.TryEnqueue(async () =>
            {
                SetCallState(CallState.Thinking);
                ReplyText.Text = "[Call] Samajh raha hu, Sir…";
                try
                {
                    var (text, _) = await _voice.TranscribeAsync(samples);
                    HandleCallTurn(text);
                }
                catch (Exception ex)
                {
                    JarvisCore.Log("call transcribe failed: " + ex.Message);
                    ReplyText.Text = "[Call] Awaz clear nahi aayi, Sir. " +
                        "Phir se bolo.";
                    CallRelisten();
                }
            });
            return;
        }
        // v2.7 wake word: "Jarvis" alone -> listen; "Jarvis, open
        // notepad" -> command in same sentence. Wake word must start
        // the sentence (false-wake guard).
        if (_wakeArmed)
        {
            _wakeArmed = false;
            try
            {
                var (heard, _) = await _voice.TranscribeAsync(samples);
                var (wake, command) = WakePolicy.Parse(heard);
                if (wake && command.Length > 0)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        ShowFromTray();
                        ReplyText.Text = "[Wake] Jarvis, " + command;
                        SendQuestion(command);
                    });
                    return;
                }
                if (wake)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    { ShowFromTray(); StartListeningUi("Yes, Sir? Listening…"); });
                    return;
                }
                JarvisCore.Log("wake ignored (no wake word at start)");
            }
            catch { /* not wake word; keep waiting */ }
            MaybeRestartWake();
            return;
        }
        DispatcherQueue.TryEnqueue(async () =>
        {
            _state = JarvisState.Thinking;
            ReplyText.Text = "Heard you, Sir. Transcribing (Whisper, local)…";
            try
            {
                var (text, engine) = await _voice.TranscribeAsync(samples);
                string q = text.Trim().Trim('"');
                if (q.Length == 0) { ReplyText.Text = "[Voice] I heard no words, Sir."; _state = JarvisState.Idle; MaybeRestartWake(); return; }
                AskBox.Text = q;
                ReplyText.Text = $"[{engine}] {q}";
                SendQuestion(q);
            }
            catch (Exception ex)
            {
                ReplyText.Text = "[Voice] Could not transcribe: " + FriendlyError.Safe(ex);
                _state = JarvisState.Idle;
                MaybeRestartWake();
            }
        });
    }

    void StartWake()
    {
        if (_voice.IsListening || _voice.IsSpeaking || _state == JarvisState.Thinking) return;
        if (DateTime.Now < _wakeFailUntil) return; // mic backoff
        _wakeArmed = true;
        _voice.StartListening(wakeMode: true);
        if (!_voice.IsListening) _wakeArmed = false;
        else _wakeFailCount = 0;
    }

    (int batt, bool charging) BatteryNow()
    {
        try
        {
            return (Windows.System.Power.PowerManager.RemainingChargePercent,
                Windows.System.Power.PowerManager.BatteryStatus !=
                    Windows.System.Power.BatteryStatus.Discharging);
        }
        catch { return (-1, true); }
    }
    void MaybeRestartWake()
    {
        if (_callActive) return; // call owns the mic
        var (batt, charging) = BatteryNow();
        _wakePausedBattery = _voiceSettings.WakeWord && !charging && batt >= 0 && batt < 30;
        if (WakePolicy.ShouldRun(_voiceSettings.WakeWord, _prod.SafeMode, batt, charging)
            && !_voice.IsListening && !_voice.IsSpeaking
            && DateTime.Now >= _wakeFailUntil
            && _state != JarvisState.Thinking && SettingsPanel.Visibility != Visibility.Visible)
            StartWake();
    }
    void UpdateWakeIndicator()
    {
        try
        {
            var (batt, charging) = BatteryNow();
            bool should = WakePolicy.ShouldRun(_voiceSettings.WakeWord, _prod.SafeMode, batt, charging);
            if (should && !_wakeArmed && !_voice.IsListening && !_voice.IsSpeaking
                && _state != JarvisState.Thinking) MaybeRestartWake();
            if (_callActive)
            {
                WakeLabel.Text = "📞 Call mode — " + CallMode.State;
                WakeLabel.Foreground = ChatBrush("header");
                return;
            }
            bool listening = _wakeArmed && _voice.IsWakeListening;
            WakeDot.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                listening ? Windows.UI.Color.FromArgb(255, 53, 224, 101)
                : _wakePausedBattery ? Windows.UI.Color.FromArgb(255, 255, 176, 32)
                : Windows.UI.Color.FromArgb(160, 120, 130, 140));
            WakeLabel.Text = listening ? "Jarvis listening — say 'Jarvis'"
                : _wakePausedBattery ? "Wake paused (battery under 30%)"
                : _voiceSettings.WakeWord ? "Wake word on" : "Wake word off";
            WakeLabel.Foreground = ChatBrush("header");
        }
        catch { }
    }

    void OpenSettings()
    {
        if (_callActive) EndCall(speak: false);
        _voice.CancelListening(); _wakeArmed = false;
        var s = BrainSettings.Load();
        _uiProvider = s.Provider;
        _uiModels.Clear();
        foreach (var def in AiProviders.All) _uiModels[def.Id] = s.ModelFor(def.Id);
        _loadingProviderUi = true;
        ProviderBox.SelectedIndex = ProviderIndex(s.Provider);
        _loadingProviderUi = false;
        CustomBaseUrlBox.Text = s.CustomBaseUrl;
        RefreshProviderUi(s);
        OllamaModelBox.Text = s.OllamaModel;
        OllamaUrlBox.Text = s.OllamaUrl;
        BrainSetupStateText.Text = "Brain setup: checking…";
        _ = BrainSetup.StatusAsync().ContinueWith(task => DispatcherQueue.TryEnqueue(() =>
            BrainSetupStateText.Text = "Brain setup: " + (task.IsCompletedSuccessfully ? task.Result.Text : "check failed")));
        _voiceSettings = VoiceSettings.Load();
        SpeakToggle.IsOn = _voiceSettings.SpeakReplies;
        MuteToggle.IsOn = _voiceSettings.Muted;
        WakeToggle.IsOn = _voiceSettings.WakeWord;
        VoiceState.Text = VoicePaths.StatusText();
        CallNotebookState.Text = _callStore.NotebookText();
        IncomingCallToggle.IsOn = _prod.IncomingCallEnabled;
        IncomingImportantOnlyToggle.IsOn = _prod.IncomingImportantOnly;
        QuietHoursBox.Text = _prod.QuietHours;
        BriefingToggle.IsOn = _prod.BriefingOnOpen;
        ToolsToggle.IsOn = ToolSettings.Load().ToolsEnabled;
        _holoSettings = HologramSettings.Load();
        AutoRotateToggle.IsOn = _holoSettings.AutoRotate;
        WebModelsToggle.IsOn = _holoSettings.WebModels;
        LibraryCapBox.Text = _holoSettings.LibraryCapMB.ToString();
        ProfileNameBox.Text = _prod.UserName;
        ProfileCallNameBox.Text = _prod.CallName;
        ProfileHonorificBox.SelectedIndex = _prod.Honorific switch
        { "Madam" => 1, "Name" => 2, "None" => 3, _ => 0 };
        LibraryMaxItemsBox.Text = _holoSettings.LibraryMaxItems.ToString();
        LibraryStateText.Text = WebModels.LibraryStatusText(_models, _holoSettings);
        AvatarToggle.IsOn = _holoSettings.AvatarMode;
        AvatarWhoBox.SelectedIndex = _holoSettings.AvatarWho == "woman" ? 1 : 0;
        RealisticModeToggle.IsOn = _holoSettings.Mode == "realistic";
        QualityBox.SelectedIndex = _holoSettings.Quality switch { "Low" => 0, "Medium" => 1, _ => 2 };
        HoloListText.Text = "Objects: " + string.Join(", ", MeshLibrary.Names) +
            "\nModels: " + string.Join(", ", _models.List());
        ApprovalToggle.IsOn = true;
        _agentSettings = AgentSettings.Load();
        MemoryToggle.IsOn = _agentSettings.MemoryEnabled;
        AgentsToggle.IsOn = _agentSettings.AgentsEnabled;
        AutoExtractToggle.IsOn = _agentSettings.AutoExtract;
        MemoryState.Text = $"Memories saved: {_memory.Count()}  ·  Skills: " +
            string.Join(", ", _skills.List().Select(x => x.Name)) +
            "\nSay: remember that…, what do you remember, morning briefing, agent: <task>";
        CyberToggle.IsOn = CyberSettings.Load().CyberEnabled;
        CyberState.Text = "Say: security status, listening ports, scan my pc ports, " +
            "network map, list plugins. LAN/external scans ask scope approval first; " +
            "every scope decision is in the audit log below.";
        AuditText.Text = string.Join("\n", new ToolStore().AuditLast(20));
        _prod = ProdSettings.Load();
        BlueThemeToggle.IsOn = JarvisTheme.Blue;
        FullScreenToggle.IsOn = _isFullScreen;
        ChatToggle.IsOn = _chatOpen;
        TrayToggle.IsOn = _prod.MinimizeToTray;
        WebToggle.IsOn = WebSettings.Load().WebSearchEnabled;
        AutostartToggle.IsOn = Autostart.IsEnabled();
        AutoQualityToggle.IsOn = _prod.AutoQuality;
        SafeModeToggle.IsOn = _prod.SafeMode;
        ProdState.Text = $"Jarvis v{AppInfo.Version}. {Autostart.StatusText()}. " +
            $"Setup {( _prod.FirstRunDone ? "done" : "not done")}. " +
            "Backup never includes your AI provider keys.";
        var aSet = AssistantSettings.Load();
        CityBox.Text = aSet.City;
        BengaliVoiceToggle.IsOn = aSet.BengaliVoice;
        HaUrlBox.Text = aSet.HaUrl;
        TelegramChatIdBox.Text = aSet.TelegramChatId;
        PermissionBox.SelectedIndex = aSet.PermissionLevel switch { "Safe" => 0, "Full" => 2, _ => 1 };
        FacebookPageIdBox.Text = aSet.FacebookPageId;
        InstagramUserIdBox.Text = aSet.InstagramUserId;
        SmtpHostBox.Text = aSet.SmtpHost; SmtpPortBox.Text = aSet.SmtpPort.ToString();
        SmtpUserBox.Text = aSet.SmtpUser; SmtpFromBox.Text = aSet.SmtpFrom;
        ImapHostBox.Text = aSet.ImapHost; ImapPortBox.Text = aSet.ImapPort.ToString();
        ImapUserBox.Text = aSet.ImapUser; BrokerNameBox.Text = aSet.BrokerName;
        SysControlState.Text = SystemControl.StatusText();
        PhoneState.Text = PhoneControl.Running ? "Phone: ON " + PhoneControl.Link()
            : aSet.HasPhonePin ? "Phone: PIN set. Say 'phone control on'." : "Phone: PIN not set.";
        var v42 = V42Settings.Load();
        McpToggle.IsOn = v42.McpEnabled;
        McpConfigBox.Text = v42.McpConfigJson;
        LearningToggle.IsOn = v42.SelfLearning;
        DictationToggle.IsOn = v42.DictationEnabled;
        BrainModeBox.SelectedIndex = v42.BrainMode switch
            { "Cloud" or "Gemini" => 1, "Ollama" => 2, "Offline" => 3, _ => 0 };
        CacheToggle.IsOn = v42.AnswerCache;
        StreamingToggle.IsOn = v42.Streaming;
        ReasoningModeBox.SelectedIndex = Reasoning.NormalizeMode(v42.ReasoningMode) switch
            { "Hard" => 1, "Fast" => 2, _ => 0 };
        ShowReasoningToggle.IsOn = v42.ShowReasoning;
        SelfCheckToggle.IsOn = v42.SelfCheck;
        ConfidenceToggle.IsOn = v42.ShowConfidence;
        V42State.Text = "Say: mcp status, skills store, deep research <topic>, " +
            "multi agent <task>, learning, brain speed, think hard, reasoning benchmark. Dictation: Ctrl+Shift+D.";
        SettingsStatus.Text = "";
        SettingsPanel.Visibility = Visibility.Visible;
        KeyBox.Focus(FocusState.Programmatic);
    }
    void OnCloseSettings(object sender, RoutedEventArgs e)
    {
        SettingsPanel.Visibility = Visibility.Collapsed;
        MaybeRestartWake();
    }
    async void OnSaveSettings(object sender, RoutedEventArgs e)
    {
        var s = BrainSettings.Load();
        _uiModels[_uiProvider] = GeminiModelBox.Text.Trim();
        s.Provider = _uiProvider;
        foreach (var kv in _uiModels) s.SetModel(kv.Key, kv.Value);
        if (_uiProvider == "custom")
        {
            var (urlOk, cleanUrl, urlError) =
                AiProviders.ValidateCustomBaseUrl(CustomBaseUrlBox.Text);
            if (!urlOk)
            {
                SettingsStatus.Text = urlError + " Not saved, Sir.";
                return;
            }
            s.CustomBaseUrl = cleanUrl;
            CustomBaseUrlBox.Text = cleanUrl;
        }
        s.OllamaModel = OllamaModelBox.Text.Trim();
        s.OllamaUrl = NetGuard.SanitizeOllamaUrl(OllamaUrlBox.Text);
        if (s.OllamaUrl != OllamaUrlBox.Text.Trim().TrimEnd('/'))
            OllamaUrlBox.Text = s.OllamaUrl; // M3 loopback only, shown honestly
        s.Save(KeyBox.Password);
        KeyBox.Password = "";
        KeyState.Text = KeyStateText(s);
        _voiceSettings.SpeakReplies = SpeakToggle.IsOn;
        _voiceSettings.Muted = MuteToggle.IsOn;
        _voiceSettings.WakeWord = WakeToggle.IsOn;
        _voiceSettings.Save();
        var toolSettings = ToolSettings.Load();
        toolSettings.ToolsEnabled = ToolsToggle.IsOn;
        toolSettings.Save();
        _tools = null; // reload settings on next tool call
        _holoSettings.AutoRotate = AutoRotateToggle.IsOn;
        _holoSettings.WebModels = WebModelsToggle.IsOn;
        if (int.TryParse(LibraryCapBox.Text.Trim(), out int capMb))
            _holoSettings.LibraryCapMB = Math.Clamp(capMb, 50, 5000);
        if (int.TryParse(LibraryMaxItemsBox.Text.Trim(), out int capItems))
            _holoSettings.LibraryMaxItems = Math.Clamp(capItems, 5, 500);
        LibraryCapBox.Text = _holoSettings.LibraryCapMB.ToString();
        LibraryMaxItemsBox.Text = _holoSettings.LibraryMaxItems.ToString();
        WebModels.EnforceLibraryCap(_models, _holoSettings);
        LibraryStateText.Text = WebModels.LibraryStatusText(_models, _holoSettings);
        _holoSettings.Mode = RealisticModeToggle.IsOn ? "realistic" : "hologram";
        _holo.Mode = RealisticModeToggle.IsOn ? HoloMode.Realistic : HoloMode.Hologram;
        _holoSettings.Quality = QualityBox.SelectedIndex switch { 0 => "Low", 1 => "Medium", _ => "High" };
        _holoSettings.Save();
        _ = SetAvatarAsync(AvatarToggle.IsOn,
                           AvatarWhoBox.SelectedIndex == 1 ? "woman" : "man");
        _agentSettings.MemoryEnabled = MemoryToggle.IsOn;
        _agentSettings.AgentsEnabled = AgentsToggle.IsOn;
        _agentSettings.AutoExtract = AutoExtractToggle.IsOn;
        _agentSettings.Save();
        var cyberSettings = CyberSettings.Load();
        cyberSettings.CyberEnabled = CyberToggle.IsOn;
        cyberSettings.Save();
        // M8 production: autostart change needs approval (HKCU Run).
        if (AutostartToggle.IsOn != Autostart.IsEnabled())
        {
            bool want = AutostartToggle.IsOn;
            if (await ConfirmAsync(want ? "autostart_on" : "autostart_off",
                    want ? "Start Jarvis automatically when you sign in to Windows (HKCU Run, this user only, no admin)"
                         : "Stop Jarvis starting automatically with Windows",
                    want ? Autostart.ExePath : "HKCU Run / JarvisNew"))
                Autostart.Set(want);
            else
                AutostartToggle.IsOn = Autostart.IsEnabled(); // denied: revert
        }
        SetTheme(BlueThemeToggle.IsOn);
        if (FullScreenToggle.IsOn != _isFullScreen)
            ApplyWindowMode(FullScreenToggle.IsOn);
        if (ChatToggle.IsOn != _chatOpen) SetChatOpen(ChatToggle.IsOn);
        var webSettings = WebSettings.Load();
        webSettings.WebSearchEnabled = WebToggle.IsOn; webSettings.Save();
        _prod.IncomingCallEnabled = IncomingCallToggle.IsOn;
        _prod.IncomingImportantOnly = IncomingImportantOnlyToggle.IsOn;
        _prod.QuietHours = QuietHoursBox.Text.Trim();
        _prod.BriefingOnOpen = BriefingToggle.IsOn;
        _prod.MinimizeToTray = TrayToggle.IsOn;
        _prod.AutoQuality = AutoQualityToggle.IsOn;
        _prod.SafeMode = SafeModeToggle.IsOn;
        _prod.Save();
        _effectiveQuality = _prod.SafeMode ? "Low" : _holoSettings.Quality;
        ProdState.Text = $"Jarvis v{AppInfo.Version}. {Autostart.StatusText()}.";
        MemoryState.Text = $"Memories saved: {_memory.Count()}";
        AuditText.Text = string.Join("\n", new ToolStore().AuditLast(20));
        VoiceState.Text = VoicePaths.StatusText();
        var aSave = AssistantSettings.Load();
        aSave.City = CityBox.Text.Trim();
        aSave.BengaliVoice = BengaliVoiceToggle.IsOn;
        var haCheck = NetGuard.ValidateHaUrl(HaUrlBox.Text);
        aSave.HaUrl = HaUrlBox.Text.Trim().Length == 0 ? ""
            : haCheck.ok ? haCheck.url : aSave.HaUrl; // invalid HA URL not saved
        aSave.TelegramChatId = TelegramChatIdBox.Text.Trim();
        aSave.Save();
        bool pinTooShort = PhonePinBox.Password.Length is > 0 and < 8;
        if (PhonePinBox.Password.Length >= 8) aSave.SetPhonePin(PhonePinBox.Password);
        if (pinTooShort)
            PhoneState.Text = "Phone PIN 8+ character hote hobe, Sir. Old PIN unchanged.";
        aSave.SaveSecret("ha-token", HaTokenBox.Password);
        aSave.SaveSecret("telegram-token", TelegramTokenBox.Password);
        aSave.SaveSecret("gmail-token", GmailTokenBox.Password);
        aSave.SaveSecret("spotify-token", SpotifyTokenBox.Password);
        aSave.SaveSecret("github-token", GithubTokenBox.Password);
        aSave.SaveSecret("instagram-token", InstagramTokenBox.Password);
        aSave.PermissionLevel = PermissionBox.SelectedIndex switch { 0 => "Safe", 2 => "Full", _ => "Normal" };
        aSave.FacebookPageId = FacebookPageIdBox.Text.Trim();
        aSave.InstagramUserId = InstagramUserIdBox.Text.Trim();
        aSave.SmtpHost = SmtpHostBox.Text.Trim();
        aSave.SmtpPort = int.TryParse(SmtpPortBox.Text.Trim(), out int smtpPort) ? smtpPort : 587;
        aSave.SmtpUser = SmtpUserBox.Text.Trim(); aSave.SmtpFrom = SmtpFromBox.Text.Trim();
        aSave.ImapHost = ImapHostBox.Text.Trim();
        aSave.ImapPort = int.TryParse(ImapPortBox.Text.Trim(), out int imapPort) ? imapPort : 993;
        aSave.ImapUser = ImapUserBox.Text.Trim(); aSave.BrokerName = BrokerNameBox.Text.Trim();
        aSave.Save();
        aSave.SaveSecret("facebook-token", FacebookTokenBox.Password);
        aSave.SaveSecret("smtp-password", SmtpPasswordBox.Password);
        aSave.SaveSecret("imap-password", ImapPasswordBox.Password);
        aSave.SaveSecret("broker-token", BrokerTokenBox.Password);
        FacebookTokenBox.Password = SmtpPasswordBox.Password =
            ImapPasswordBox.Password = BrokerTokenBox.Password = "";
        SysControlState.Text = SystemControl.StatusText();
        PhonePinBox.Password = HaTokenBox.Password = GmailTokenBox.Password =
            SpotifyTokenBox.Password = GithubTokenBox.Password = InstagramTokenBox.Password = "";
        TelegramTokenBox.Password = "";
        if (HaUrlBox.Text.Trim().Length > 0 && !haCheck.ok)
            SettingsStatus.Text = "Saved, Sir. " + haCheck.note;
        else if (haCheck.note.Length > 0)
            SettingsStatus.Text = "Saved, Sir. " + haCheck.note;
        var v42Save = V42Settings.Load();
        v42Save.McpEnabled = McpToggle.IsOn;
        v42Save.McpConfigJson = McpConfigBox.Text.Trim().Length > 0
            ? McpConfigBox.Text : V42Settings.DefaultMcpConfig;
        v42Save.SelfLearning = LearningToggle.IsOn;
        v42Save.DictationEnabled = DictationToggle.IsOn;
        v42Save.BrainMode = BrainModeBox.SelectedIndex switch
            { 1 => "Cloud", 2 => "Ollama", 3 => "Offline", _ => "Auto" };
        v42Save.AnswerCache = CacheToggle.IsOn;
        v42Save.Streaming = StreamingToggle.IsOn;
        v42Save.ReasoningMode = ReasoningModeBox.SelectedIndex switch
            { 1 => "Hard", 2 => "Fast", _ => "Auto" };
        v42Save.ShowReasoning = ShowReasoningToggle.IsOn;
        v42Save.SelfCheck = SelfCheckToggle.IsOn;
        v42Save.ShowConfidence = ConfidenceToggle.IsOn;
        v42Save.Save();
        var (_, mcpErr) = McpConfig.Parse(v42Save.McpConfigJson);
        SettingsStatus.Text = mcpErr == null ? "Saved, Sir."
            : "Saved, Sir. MCP config problem: " + mcpErr;
        if (!_voiceSettings.WakeWord) { _voice.CancelListening(); _wakeArmed = false; }
        else MaybeRestartWake();
    }
    async void OnTestBrain(object sender, RoutedEventArgs e)
    {
        OnSaveSettings(sender, e);
        SettingsStatus.Text = "Testing brain…";
        try
        {
            var r = await new BrainRouter().TestSelectedAsync();
            SettingsStatus.Text = $"[{r.Brain}] {r.Text}";
        }
        catch (Exception ex) { SettingsStatus.Text = "Test failed: " + FriendlyError.Safe(ex); }
    }
    async void OnTestVoice(object sender, RoutedEventArgs e)
    {
        OnSaveSettings(sender, e);
        SettingsStatus.Text = "Testing voice (Piper)…";
        try
        {
            await _voice.SpeakAsync("Jarvis voice online, Sir.", _voiceSettings.Speed);
            SettingsStatus.Text = "Voice test playing, Sir. " + VoicePaths.StatusText();
        }
        catch (Exception ex) { SettingsStatus.Text = "Voice test failed: " + FriendlyError.Safe(ex); }
    }

    async void OnClearModelCache(object sender, RoutedEventArgs e)
    {
        var (libBytes, libCount) = WebModels.LibraryStats(_models);
        bool okClear = await ConfirmAsync("clear_model_cache",
            $"Delete {libCount} downloaded hologram model(s) " +
            $"({libBytes / 1048576.0:F1} MB)? Pinned, imported and " +
            "built-in objects stay.",
            "models\\library");
        if (okClear)
        {
            int removed = WebModels.ClearDownloadedLibrary(_models);
            SettingsStatus.Text =
                $"Model cache cleared, Sir. Removed {removed} model(s).";
        }
        LibraryStateText.Text =
            WebModels.LibraryStatusText(_models, _holoSettings);
    }
    void OnSend(object sender, RoutedEventArgs e) => Send();
    void OnAskKey(object sender, KeyRoutedEventArgs e)
    {
        bool alt = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
                    & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (e.Key == VirtualKey.Enter && !alt) Send(); // Alt+Enter = window toggle (grid handler)
    }

    void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space && _spaceHeld)
        {
            _spaceHeld = false;
            if (_voice.IsListening && !_wakeArmed) _voice.StopListening(send: true);
            e.Handled = true;
        }
    }

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                     & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        bool alt = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
                    & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        // v2.4: F11 / Alt+Enter toggles full screen <-> window, anywhere.
        if (e.Key == VirtualKey.F11 || (alt && e.Key == VirtualKey.Enter))
        { ToggleWindowMode(); e.Handled = true; return; }
        bool shift = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                     & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (ctrl && shift && e.Key == VirtualKey.Escape) { EmergencyStopUi(); e.Handled = true; return; }
        if (ctrl && e.Key == VirtualKey.H) { SetChatOpen(!_chatOpen); e.Handled = true; return; }
        if (e.Key == VirtualKey.F2 || (ctrl && e.Key == VirtualKey.O)) { OpenSettings(); return; }
        if (ApprovalPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == VirtualKey.Escape) { ResolveApproval(false); e.Handled = true; }
            return;
        }
        if (SetupPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == VirtualKey.Escape) SetupPanel.Visibility = Visibility.Collapsed;
            return;
        }
        if (SettingsPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == VirtualKey.Escape) OnCloseSettings(sender, e);
            else if (e.Key is VirtualKey.PageDown or VirtualKey.PageUp)
            { ScrollBy(SettingsScroll, e.Key == VirtualKey.PageDown ? -360 : 360); e.Handled = true; }
            return;
        }
        if (_chatOpen && _chatHover && e.Key is VirtualKey.PageDown or VirtualKey.PageUp
            or VirtualKey.Home or VirtualKey.End)
        {
            if (e.Key == VirtualKey.End) ScrollChatToEnd();
            else if (e.Key == VirtualKey.Home)
                ChatScroll.ChangeView(null, 0, null, true);
            else
                ChatScroll.ChangeView(null, ChatScrollMath.PageOffset(
                    ChatScroll.VerticalOffset, e.Key == VirtualKey.PageDown,
                    ChatScroll.ViewportHeight, ChatScroll.ScrollableHeight), null, true);
            e.Handled = true; return;
        }
        if (e.Key == VirtualKey.Escape && _callActive)
        { EndCall(speak: true); e.Handled = true; return; }
        // Space hold = push-to-talk (only when not typing a question).
        if (e.Key == VirtualKey.Space && AskBox.Text.Length == 0 && !_spaceHeld && !_callActive)
        {
            _spaceHeld = true;
            if (_voice.IsSpeaking) _voice.StopSpeaking(); // barge-in
            if (!_voice.IsListening) StartListeningUi("Listening… release Space to send, Esc to cancel.");
            e.Handled = true;
            return;
        }
        if (e.Key == VirtualKey.Escape)
        {
            if (_voice.IsListening) { _voice.CancelListening(); _wakeArmed = false; _state = JarvisState.Idle; ReplyText.Text = "[Voice] Listening cancelled, Sir."; MaybeRestartWake(); }
            else if (_voice.IsSpeaking) { _voice.StopSpeaking(); _state = JarvisState.Idle; MaybeRestartWake(); }
            else if (_agentRunning) { _agentCts?.Cancel(); }
            else if (_state == JarvisState.Thinking) { _askCts?.Cancel(); _state = JarvisState.Idle; }
            else if (_isFullScreen)
            {
                ApplyWindowMode(false); // Esc 1: exit full screen
                ReplyText.Text = "[Local] Window mode, Sir. Esc again to close, F11 for full screen.";
            }
            else if (_prod.MinimizeToTray) HideToTray(); // Esc hides to tray
            else { _reallyQuit = true; Close(); }
            e.Handled = true;
            return;
        }
        if (AskBox.FocusState != FocusState.Unfocused) return;
        switch (e.Key)
        {
            case VirtualKey.Number1: _holo.Clear(); _state = JarvisState.Idle; _morphTarget = 0; break;
            case VirtualKey.Number2: _state = JarvisState.Listening; break;
            case VirtualKey.Number3: _state = JarvisState.Thinking; break;
            case VirtualKey.Number4: _state = JarvisState.Speaking; break;
            case VirtualKey.Number5: case VirtualKey.R: _holo.Show(MeshLibrary.Build("rocket"), "rocket"); _state = JarvisState.Object; _morphTarget = 1; break;
            case VirtualKey.C: _holo.Clear(); _state = JarvisState.Idle; _morphTarget = 0; break;
        }
        RefreshCards();
    }


    // ---- v2.7 Top5: tray/hotkey, drop file, screen see, holo drag ----
    void InitTop5()
    {
        try
        {
            _tray.ToggleRequested += () => DispatcherQueue.TryEnqueue(ToggleShowHide);
            _tray.ShowRequested += () => DispatcherQueue.TryEnqueue(ShowFromTray);
            _tray.VoiceRequested += () => DispatcherQueue.TryEnqueue(() =>
            { ShowFromTray(); OnMic(this, new RoutedEventArgs()); });
            _tray.QuitRequested += () => DispatcherQueue.TryEnqueue(() =>
            { _reallyQuit = true; Close(); });
            _tray.DictationRequested += () => DispatcherQueue.TryEnqueue(StartDictation);
            _tray.EmergencyStopRequested += () => DispatcherQueue.TryEnqueue(EmergencyStopUi);
            _tray.Start();
            AppWindow.Closing += (sender, args) =>
            {
                if (_reallyQuit || !_prod.MinimizeToTray) { _tray.Dispose(); return; }
                args.Cancel = true; // close X -> tray, Ctrl+Space brings back
                HideToTray();
            };
            // Hologram drag rotate / double-tap reset (centre zone only)
            SceneGrid.PointerPressed += OnHoloPointerPressed;
            SceneGrid.PointerMoved += OnHoloPointerMoved;
            SceneGrid.PointerReleased += (s2, e2) => { _draggingHolo = false; _panningHolo = false; _holo.Dragging = false; };
            JarvisCore.Log($"top5 init tray={_tray.TrayOk} hotkey={_tray.HotkeyOk} emergencyHotkey={_tray.EmergencyHotkeyOk}");
        }
        catch (Exception ex) { JarvisCore.Log("top5 init FAIL: " + ex.Message); }
    }
    void StartDictation()
    {
        if (!V42Settings.Load().DictationEnabled)
        { ShowFromTray(); SetReply("[Dictation] Off in Settings, Sir.", "Dictation off in Settings, Sir."); return; }
        if (_dictating || _voice.IsListening) return;
        (_dictationTarget, _dictationTargetTitle) = Dictation.Foreground();
        _dictating = true;
        _wakeArmed = false;
        _state = JarvisState.Listening;
        _voice.StartListening();
        if (!_voice.IsListening)
        {
            _dictating = false;
            ShowFromTray();
            SetReply("[Dictation] Mic could not start, Sir.", "Mic could not start, Sir.");
        }
        else JarvisCore.Log("dictation listening target=" + _dictationTargetTitle);
    }
    void HideToTray()
    {
        try { SaveWindowBounds(force: true); AppWindow.Hide(); _hiddenToTray = true;
              JarvisCore.Log("hidden to tray"); } catch { }
    }
    void ShowFromTray()
    {
        try
        {
            AppWindow.Show(); Activate(); _hiddenToTray = false;
            AskBox.Focus(FocusState.Programmatic);
        }
        catch { }
    }
    void ToggleShowHide()
    {
        bool minimized = AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter op
            && op.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized;
        if (_hiddenToTray || minimized) ShowFromTray();
        else HideToTray();
    }
    // v3.0 toolbar buttons (same actions as voice commands)
    void OnHoloMode(object sender, RoutedEventArgs e)
    {
        _holo.Mode = _holo.Mode == HoloMode.Realistic ? HoloMode.Hologram : HoloMode.Realistic;
        _holoSettings.Mode = _holo.Mode == HoloMode.Realistic ? "realistic" : "hologram";
        _holoSettings.Save();
        ReplyText.Text = $"[Hologram] {_holo.Mode} mode, Sir.";
        RefreshCards();
    }
    void OnHoloView(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string view)
        { _holo.SetView(view); ReplyText.Text = $"[Hologram] {view} view, Sir."; RefreshCards(); }
    }
    void OnHoloWire(object sender, RoutedEventArgs e)
    { _holo.Wireframe = !_holo.Wireframe;
      ReplyText.Text = _holo.Wireframe ? "[Hologram] Wireframe, Sir." : "[Hologram] Solid, Sir."; }
    void OnHoloReset(object sender, RoutedEventArgs e)
    { _holo.ResetCamera(); ReplyText.Text = "[Hologram] Camera reset, Sir."; RefreshCards(); }
    void OnHoloInfo(object sender, RoutedEventArgs e)
    { _holo.InfoVisible = !_holo.InfoVisible; RefreshCards(); }
    void OnHoloPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_holo.Active || SettingsPanel.Visibility == Visibility.Visible) return;
        var pt = e.GetCurrentPoint(SceneGrid).Position;
        if (_holo.IsSolar && SolarSystemRenderer.HitTest(_holo, pt.X, pt.Y) is string act)
        {
            if (act.StartsWith("select:"))
            {
                _holo.SolarSelected = act[7..];
                var b = SolarSystemRenderer.Bodies.First(x => x.Name == _holo.SolarSelected);
                ReplyText.Text = $"[Hologram] {b.Name} selected, Sir. Diameter {b.Diameter}, distance {b.Distance}, temp {b.Temp}.";
            }
            else if (act == "pause") { _holo.SolarPaused = true; ReplyText.Text = "[Hologram] Solar system paused, Sir."; }
            else if (act == "rotate") { _holo.SolarPaused = false; ReplyText.Text = "[Hologram] Solar system rotating, Sir."; }
            else if (act == "reset")
            { _holo.SolarTime = 2.0; _holo.SolarSelected = "Earth"; _holo.SolarPaused = false; _holo.ResetCamera(); _holo.ScaleFactor = 1f;
              ReplyText.Text = "[Hologram] Solar system reset, Sir."; }
            RefreshCards(); return;
        }
        if (!HoloDragMath.InHoloZone(pt.X, pt.Y) && !_holo.IsSolar) return;
        if ((DateTime.Now - _lastTap).TotalMilliseconds < 350)
        { // double-click reset view
            _holo.ResetCamera();
            _draggingHolo = false;
            ReplyText.Text = "[Hologram] View reset, Sir. Drag to rotate, wheel to zoom.";
            return;
        }
        _lastTap = DateTime.Now;
        _draggingHolo = true; _dragLast = pt; _holo.SpinPaused = true; _holo.Dragging = true; // v3.2 LOD while dragging
        // v3.0 right-drag = pan camera
        _panningHolo = e.GetCurrentPoint(SceneGrid).Properties.IsRightButtonPressed;
    }
    void OnHoloPointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_draggingHolo || !_holo.Active) return;
        var pt = e.GetCurrentPoint(SceneGrid).Position;
        if (_panningHolo)
        {
            _holo.PanX = Math.Clamp(_holo.PanX + (float)(pt.X - _dragLast.X), -420, 420);
            _holo.PanY = Math.Clamp(_holo.PanY + (float)(pt.Y - _dragLast.Y), -300, 300);
        }
        else
            (_holo.RotY, _holo.RotX) = HoloDragMath.Drag(
                _holo.RotY, _holo.RotX, pt.X - _dragLast.X, pt.Y - _dragLast.Y);
        _dragLast = pt;
    }

    // Drop / attach: read txt/code/PDF/photo, summarise. Never execute.
    void OnDragOver(object sender, Microsoft.UI.Xaml.DragEventArgs e)
    {
        if (e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
        { e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
          e.DragUIOverride.Caption = "Jarvis will read this file (never run it)"; }
    }
    async void OnDrop(object sender, Microsoft.UI.Xaml.DragEventArgs e)
    {
        try
        {
            if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.OfType<Windows.Storage.StorageFile>().Select(f => f.Path).Take(3).ToList();
            if (paths.Count == 0) { SetReply("[Local] Drop a file, Sir, not a folder.", "Drop a file, Sir."); return; }
            foreach (string path in paths) await HandleFileAsync(path);
        }
        catch (Exception ex) { SetReply("[Local] Drop failed, Sir: " + FriendlyError.Safe(ex), "Drop failed, Sir."); }
    }
    async void OnAttach(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker
            { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary };
            foreach (string ext in new[] { ".txt",".md",".pdf",".png",".jpg",".jpeg",".webp",
                    ".cs",".py",".js",".json",".csv",".log",".html",".xml" })
                picker.FileTypeFilter.Add(ext);
            WinRT.Interop.InitializeWithWindow.Initialize(picker,
                WinRT.Interop.WindowNative.GetWindowHandle(this));
            var files = await picker.PickMultipleFilesAsync();
            foreach (var f in files.Take(3)) await HandleFileAsync(f.Path);
        }
        catch (Exception ex) { SetReply("[Local] Attach failed, Sir: " + FriendlyError.Safe(ex), "Attach failed, Sir."); }
    }
    async Task HandleFileAsync(string path)
    {
        string name = Path.GetFileName(path);
        long size = 0; try { size = new FileInfo(path).Length; } catch { }
        AppendChat("user", $"📎 {name} ({size / 1024} KB)");
        ShowThinkingBubble();
        _state = JarvisState.Thinking; ReplyText.Text = $"Reading {name}, Sir…";
        var read = await FileIngest.ReadAsync(path);
        string reply;
        if (!read.Ok)
        {
            reply = $"Sir, I could not read {name}: {read.Note}. " +
                    "Drop txt, code, PDF or photo (max 25 MB). I never run dropped files.";
        }
        else if (read.Kind == "image")
        {
            string? vision = null;
            try
            {
                byte[] bytes = await File.ReadAllBytesAsync(path);
                string mime = Path.GetExtension(path).ToLowerInvariant() switch
                { ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp",
                  ".bmp" => "image/bmp", ".gif" => "image/gif", _ => "image/png" };
                vision = await GeminiVision.DescribeAsync(bytes, mime,
                    "Describe this image in simple short English. If there is an error " +
                    "message, explain the error and the fix in simple words.");
            }
            catch (Exception ex) { JarvisCore.Log("provider vision file: " + ex.Message); }
            if (vision != null) reply = vision;
            else if (read.Text.Trim().Length > 0)
            {
                var (brainReply, _) = await BrainSummariseAsync(
                    "Explain this text from a photo in simple short English. " +
                    "If it is an error, explain error + fix:\n" + read.Text);
                reply = brainReply + "\n\n[OCR text] " + TrimForChat(read.Text, 600);
            }
            else reply = "Sir, no text found in this photo by local OCR. " +
                "For full photo understanding add a vision AI key in Settings " +
                "(Gemini/OpenAI/Claude, or OpenRouter vision model). " +
                AiVision.CapabilityText(BrainSettings.Load()) + ".";
        }
        else
        {
            var (brainReply, _) = await BrainSummariseAsync(
                $"Summarise this {read.Kind} file '{name}' in simple short English. " +
                "Main points first. If it contains an error, explain error + fix:\n" + read.Text);
            reply = brainReply;
        }
        JarvisCore.SaveChat("user", "📎 " + name);
        JarvisCore.SaveChat("jarvis", reply);
        SetReply("[File] " + reply.Split('\n')[0], reply);
        _state = JarvisState.Speaking;
        SpeakReply(reply.Split('\n')[0]);
    }
    static string TrimForChat(string s, int n) => s.Length > n ? s[..n] + "…" : s;
    async Task<(string, string)> BrainSummariseAsync(string prompt)
    {
        try
        {
            _askCts?.Cancel(); _askCts = new CancellationTokenSource();
            var (reply, brain) = await JarvisCore.AskViaPipeAsync(
                prompt, timeoutMs: 60000, ct: _askCts.Token);
            if (ToolSuggestion.TryParse(reply) == null && reply.Length > 10 &&
                !reply.Contains("main brain is offline"))
                return (reply, brain);
        }
        catch (Exception ex) { JarvisCore.Log("file brain: " + ex.Message); }
        // Honest local fallback: first lines of the file itself.
        string body = prompt.Contains('\n') ? prompt[(prompt.IndexOf('\n') + 1)..] : prompt;
        return ("Brain could not summarise, Sir. File starts with:\n" +
                TrimForChat(body.Trim(), 900), "Local");
    }

    // Screen see: approval EVERY time, hide Jarvis, capture in memory
    // only, OCR + provider vision if supported, temp never saved/shared.
    async Task HandleScreenSeeAsync(string q)
    {
        if (!await ConfirmAsync("screen_see",
                "Take ONE screenshot of your screen now and read it " +
                "(Jarvis hides first; image stays in memory, never saved or shared" +
                (AiVision.Supported(BrainSettings.Load())
                    ? $"; sent to {BrainSettings.Load().Selected.Display} vision " +
                      "(hide passwords/OTP on screen first)"
                    : "; local OCR only, text secret-redacted before any cloud brain") + ")",
                "Primary screen"))
        {
            SetReply("[Local] Screen look cancelled, Sir.", "Screen look cancelled, Sir.");
            _state = JarvisState.Idle; return;
        }
        _state = JarvisState.Thinking; ReplyText.Text = "Looking at your screen, Sir…";
        bool wasHidden = _hiddenToTray;
        try
        {
            AppWindow.Hide(); _hiddenToTray = true;
            await Task.Delay(650); // let Jarvis leave the screen
            using var bmp = ScreenCapture.CaptureBitmap();
            byte[] png = await FileIngest.EncodePngAsync(bmp);
            string ocr = await FileIngest.OcrBitmapAsync(bmp);
            if (!wasHidden) ShowFromTray();
            string? vision = null;
            try
            {
                vision = await GeminiVision.DescribeAsync(png, "image/png",
                    "This is dynamo's PC screen. Answer in the SAME language as the question (Hindi/English/Roman/Bengali), simple short sentences: " +
                    "what is on the screen? If there is an error message, explain " +
                    "the error and the fix step by step in simple words. Question: " + q);
            }
            catch (Exception ex) { JarvisCore.Log("provider vision screen: " + ex.Message); }
            string reply;
            if (vision != null) reply = vision;
            else if (ocr.Trim().Length > 0)
            {
                var (brainReply, _) = await BrainSummariseAsync(
                    "Explain this screen text simply, in the SAME language as this instruction's user question: " + q + ". If it is " +
                    "an error, explain error + fix:\n" + ocr);
                reply = brainReply + "\n\n[Screen OCR] " + TrimForChat(ocr, 700);
            }
            else reply = "Sir, I saw the screen but found no readable text by local OCR. " +
                "For full screen understanding add a vision AI key in Settings " +
                "(Gemini/OpenAI/Claude). " +
                AiVision.CapabilityText(BrainSettings.Load()) + ".";
            reply += "\n(Note: screenshot memory me tha, save/send nahi kiya.)";
            JarvisCore.SaveChat("user", q); JarvisCore.SaveChat("jarvis", reply);
            SetReply("[Screen] " + reply.Split('\n')[0], reply);
            _state = JarvisState.Speaking;
            SpeakReply(reply.Split('\n')[0]);
        }
        catch (Exception ex)
        {
            if (!wasHidden) ShowFromTray();
            SetReply("[Local] Screen look failed, Sir: " + FriendlyError.Safe(ex),
                     "Screen look failed, Sir.");
            _state = JarvisState.Idle;
        }
    }

    // v2.3 theme switch: persist + recolour overlays immediately.
    void SetTheme(bool blue)
    {
        JarvisTheme.Blue = blue;
        _prod.Theme = blue ? "blue" : "orange";
        _prod.Save();
        ApplyOverlayTheme();
        ApplyChatTheme();
        JarvisCore.Log("theme=" + JarvisTheme.Name);
    }

    // v2.6.1 glass overlays (Design 1): Settings/setup/task/approval are
    // translucent glass like chat panel. Direct per-theme colours (mapper
    // left dark browns brown + collapsed panels are not in visual tree,
    // so walk LOGICAL tree). Blue: cyan glass, no brown. Orange: orange glass.
    void ApplyOverlayTheme()
    {
        try
        {
            bool bl = JarvisTheme.Blue;
            Windows.UI.Color C(byte a, byte r, byte g, byte b) => Windows.UI.Color.FromArgb(a, r, g, b);
            var accent = bl ? C(0xFF,0x2D,0xAF,0xFF) : C(0xFF,0xFF,0x9A,0x3C);
            var head   = bl ? C(0xFF,0x8A,0xD8,0xFF) : C(0xFF,0xFF,0xC9,0x8A);
            var text   = bl ? C(0xFF,0xF2,0xFA,0xFF) : C(0xFF,0xFF,0xF6,0xEA);
            var muted  = bl ? C(0xFF,0xA8,0xD4,0xF2) : C(0xFF,0xF2,0xC8,0xA8);
            Microsoft.UI.Xaml.Media.SolidColorBrush B(Windows.UI.Color c) =>
                new Microsoft.UI.Xaml.Media.SolidColorBrush(c);
            Microsoft.UI.Xaml.Media.LinearGradientBrush GlassGrad()
            {
                var g = new Microsoft.UI.Xaml.Media.LinearGradientBrush
                { StartPoint = new Windows.Foundation.Point(0,0),
                  EndPoint = new Windows.Foundation.Point(1,1) };
                g.GradientStops.Add(new Microsoft.UI.Xaml.Media.GradientStop{Offset=0,
                    Color = bl ? C(0x59,0x1A,0x3E,0x66) : C(0x59,0x66,0x3E,0x1A)});
                g.GradientStops.Add(new Microsoft.UI.Xaml.Media.GradientStop{Offset=0.45,
                    Color = bl ? C(0x4D,0x06,0x1A,0x30) : C(0x4D,0x30,0x1A,0x06)});
                g.GradientStops.Add(new Microsoft.UI.Xaml.Media.GradientStop{Offset=1,
                    Color = bl ? C(0x73,0x08,0x24,0x42) : C(0x73,0x42,0x24,0x08)});
                return g;
            }
            var inputBg = B(bl ? C(0x40,0x0A,0x2C,0x52) : C(0x40,0x52,0x2C,0x0A));
            var inputBgHover = B(bl ? C(0x59,0x0E,0x38,0x66) : C(0x59,0x66,0x38,0x0E));
            var borderSoft = B(bl ? C(0x99,0x2D,0xAF,0xFF) : C(0x99,0xFF,0x9A,0x3C));
            void Res(FrameworkElement el, params (string, Microsoft.UI.Xaml.Media.Brush)[] items)
            { foreach (var (k,v) in items) el.Resources[k] = v; }

            IEnumerable<DependencyObject> Kids(DependencyObject el)
            {
                switch (el)
                {
                    case Panel p: foreach (var c in p.Children) yield return c; break;
                    case Border b when b.Child != null: yield return b.Child; break;
                    case ScrollViewer sv when sv.Content is DependencyObject sc: yield return sc; break;
                    case ContentControl cc when cc.Content is DependencyObject co: yield return co; break;
                }
            }
            void Style(DependencyObject el)
            {
                switch (el)
                {
                    case TextBlock tb:
                        tb.Foreground = B(tb.FontSize >= 20 ? head : tb.FontSize >= 16 ? text : muted);
                        break;
                    case PasswordBox pb:
                        pb.Background = inputBg; pb.BorderBrush = borderSoft;
                        pb.Foreground = B(text);
                        pb.CornerRadius = new CornerRadius(10);
                        Res(pb, ("TextControlBackground",inputBg),("TextControlBackgroundPointerOver",inputBgHover),
                            ("TextControlBackgroundFocused",inputBgHover),("TextControlBorderBrush",borderSoft),
                            ("TextControlBorderBrushPointerOver",B(accent)),("TextControlBorderBrushFocused",B(accent)),
                            ("TextControlForeground",B(text)),("TextControlPlaceholderForeground",B(muted)),
                            ("TextControlHeaderForeground",B(head)));
                        break;
                    case TextBox tx:
                        tx.Background = inputBg; tx.BorderBrush = borderSoft;
                        tx.Foreground = B(text); tx.PlaceholderForeground = B(muted);
                        tx.CornerRadius = new CornerRadius(10);
                        Res(tx, ("TextControlBackground",inputBg),("TextControlBackgroundPointerOver",inputBgHover),
                            ("TextControlBackgroundFocused",inputBgHover),("TextControlBorderBrush",borderSoft),
                            ("TextControlBorderBrushPointerOver",B(accent)),("TextControlBorderBrushFocused",B(accent)),
                            ("TextControlForeground",B(text)),("TextControlPlaceholderForeground",B(muted)),
                            ("TextControlHeaderForeground",B(head)));
                        break;
                    case ToggleSwitch ts:
                        ts.Foreground = B(text);
                        Res(ts, ("ToggleSwitchFillOn",B(accent)),("ToggleSwitchFillOnPointerOver",B(accent)),
                            ("ToggleSwitchFillOnPressed",B(accent)),("ToggleSwitchStrokeOn",B(accent)),
                            ("ToggleSwitchKnobFillOn",B(C(0xFF,0xFF,0xFF,0xFF))),
                            ("ToggleSwitchHeaderForeground",B(text)),
                            ("ToggleSwitchForeground",B(text)));
                        break;
                    case ComboBox cb:
                        cb.Background = inputBg; cb.BorderBrush = borderSoft; cb.Foreground = B(text);
                        cb.CornerRadius = new CornerRadius(10);
                        Res(cb, ("ComboBoxBackground",inputBg),("ComboBoxBackgroundPointerOver",inputBgHover),
                            ("ComboBoxBackgroundFocused",inputBgHover),("ComboBoxBorderBrush",borderSoft),
                            ("ComboBoxBorderBrushPointerOver",B(accent)),("ComboBoxForeground",B(text)),
                            ("ComboBoxHeaderForeground",B(head)));
                        break;
                    case Button btn:
                    {
                        string label = btn.Content as string ?? "";
                        bool primary = label is "Save" or "Approve" or "Finish setup";
                        var bg = primary ? B(bl ? C(0x99,0x0E,0x4A,0x8A) : C(0x99,0x8A,0x4A,0x0E))
                                         : B(C(0x2E,0xFF,0xFF,0xFF));
                        btn.Background = bg; btn.BorderBrush = B(accent); btn.Foreground = B(text);
                        btn.CornerRadius = new CornerRadius(10);
                        Res(btn, ("ButtonBackground",bg),("ButtonBackgroundPointerOver",inputBgHover),
                            ("ButtonBackgroundPressed",bg),("ButtonBorderBrush",B(accent)),
                            ("ButtonBorderBrushPointerOver",B(accent)),("ButtonForeground",B(text)),
                            ("ButtonForegroundPointerOver",B(text)));
                        break;
                    }
                    case ScrollViewer sv:
                        Res(sv, ("ScrollBarThumbFill",borderSoft),
                            ("ScrollBarThumbFillPointerOver",B(accent)),
                            ("ScrollBarTrackFill",B(C(0x14,0xFF,0xFF,0xFF))));
                        break;
                }
                foreach (var k in Kids(el)) Style(k);
            }

            foreach (var panel in new Grid[]{ SettingsPanel, SetupPanel, TaskPanel, ApprovalPanel })
            {
                panel.Background = B(bl ? C(0x40,0x02,0x0A,0x18) : C(0x40,0x18,0x0A,0x02));
                if (panel.Children.Count > 0 && panel.Children[0] is Border card)
                {
                    card.Background = GlassGrad();
                    card.BorderBrush = B(accent);
                    card.BorderThickness = new Thickness(1.5);
                    card.CornerRadius = new CornerRadius(22);
                    // diagonal shine streak behind content (once)
                    if (card.Child is not Grid)
                    {
                        var content = card.Child; card.Child = null;
                        var wrap = new Grid();
                        var streak = new Border { CornerRadius = new CornerRadius(22),
                            Margin = new Thickness(-36), IsHitTestVisible = false,
                            BorderBrush = B(C(0x55,0xFF,0xFF,0xFF)), BorderThickness = new Thickness(1) };
                        var sg = new Microsoft.UI.Xaml.Media.LinearGradientBrush
                        { StartPoint = new Windows.Foundation.Point(0,0),
                          EndPoint = new Windows.Foundation.Point(1,1) };
                        sg.GradientStops.Add(new Microsoft.UI.Xaml.Media.GradientStop{Offset=0,Color=C(0x33,0xFF,0xFF,0xFF)});
                        sg.GradientStops.Add(new Microsoft.UI.Xaml.Media.GradientStop{Offset=0.35,Color=C(0x10,0xFF,0xFF,0xFF)});
                        sg.GradientStops.Add(new Microsoft.UI.Xaml.Media.GradientStop{Offset=0.6,Color=C(0x00,0xFF,0xFF,0xFF)});
                        sg.GradientStops.Add(new Microsoft.UI.Xaml.Media.GradientStop{Offset=1,Color=C(0x14,0xFF,0xFF,0xFF)});
                        streak.Background = sg;
                        wrap.Children.Add(streak);
                        if (content != null) wrap.Children.Add(content);
                        card.Child = wrap;
                    }
                }
                Style(panel);
            }
            JarvisCore.Log("glass overlays theme=" + JarvisTheme.Name);
        }
        catch (Exception ex) { JarvisCore.Log("glass overlays FAIL: " + ex.Message); }
    }
}
