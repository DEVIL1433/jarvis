using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NAudio.Wave;
using Whisper.net;

namespace Jarvis.App;

// Milestone 3 — voice: mic (NAudio WaveIn 16kHz mono), local Whisper STT
// (Whisper.net + ggml-base.en in JarvisNew\voice), Piper TTS (official
// piper.exe + en_GB northern male voice copied side-by-side from old Jarvis).
// Wake word is a prototype (VAD segment + Whisper keyword check), default OFF.
// Nothing here touches old Jarvis; models live in JarvisNew\voice.

public sealed class VoiceSettings
{
    public bool SpeakReplies { get; set; } = true;
    public bool Muted { get; set; } = false;
    public bool WakeWord { get; set; } = true; // v2.7 default ON (pause <30% battery)
    public bool WakeWordConfigured { get; set; } = false;
    public double Speed { get; set; } = 1.0;

    readonly string _dir;
    public VoiceSettings(string? dir = null) => _dir = dir ?? JarvisCore.DataDir;
    string JsonPath => Path.Combine(_dir, "voice-settings.json");

    public static VoiceSettings Load(string? dir = null)
    {
        var s = new VoiceSettings(dir);
        try
        {
            if (File.Exists(s.JsonPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(s.JsonPath));
                var r = doc.RootElement;
                if (r.TryGetProperty("SpeakReplies", out var a)) s.SpeakReplies = a.GetBoolean();
                if (r.TryGetProperty("Muted", out var b)) s.Muted = b.GetBoolean();
                if (r.TryGetProperty("WakeWordConfigured", out var wc) && wc.GetBoolean())
                { s.WakeWordConfigured = true;
                  if (r.TryGetProperty("WakeWord", out var c)) s.WakeWord = c.GetBoolean(); }
                // else: upgrade to v2.7 -> wake default ON once, user can turn off
                if (r.TryGetProperty("Speed", out var d) && d.TryGetDouble(out double sp)) s.Speed = Math.Clamp(sp, 0.5, 2.0);
            }
        }
        catch { /* corrupt -> defaults */ }
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JsonPath, JsonSerializer.Serialize(
            new { SpeakReplies, Muted, WakeWord, WakeWordConfigured = true, Speed },
            new JsonSerializerOptions { WriteIndented = true }));
    }
}

public static class VoicePaths
{
    public static string VoiceDir => Path.Combine(JarvisCore.DataDir, "voice");
    public static string WhisperModel => Path.Combine(VoiceDir, "ggml-base.en.bin");
    public static string PiperExe => Path.Combine(VoiceDir, "piper", "piper.exe");
    public static string PiperVoice => Path.Combine(VoiceDir, "en_GB-northern_english_male-medium.onnx");
    public static bool WhisperReady => File.Exists(WhisperModel) && new FileInfo(WhisperModel).Length > 50_000_000;
    public static bool PiperReady => File.Exists(PiperExe) && File.Exists(PiperVoice);
    public static string StatusText() =>
        $"Bengali voice: {(Bengali.VoiceReady ? "ready (bn_BD)" : "not downloaded — say download bengali voice")} • " +
        $"Whisper: {(WhisperReady ? "ready (base.en, local)" : "model missing")} • " +
        $"Piper: {(PiperReady ? "ready (northern male)" : "missing")} • " +
        $"Mic devices: {WaveInEvent.DeviceCount}, speakers: {WaveOut.DeviceCount}";
}

public sealed class VoiceService
{
    public event Action<float>? Level;                 // 0..1 mic level
    public event Action<float[]>? UtteranceReady;      // 16kHz mono samples
    public event Action<string>? Error;
    public event Action? PlaybackFinished;
    public event Action? PlaybackStarted;   // Call Mode barge-in watch
    public event Action? BargeInDetected;   // Call Mode user spoke over TTS
    public event Action? CallSegmentEmpty;  // Call Mode: nobody spoke

    WaveInEvent? _mic;
    readonly List<float> _samples = new();
    readonly object _samplesGate = new();
    readonly object _stopGate = new();
    bool _speechSeen;
    int _silenceMs, _totalMs;
    WaveOutEvent? _out;
    WaveFileReader? _reader;
    string? _replyWav; // GUID temp, deleted on stop
    Process? _piper;
    WhisperFactory? _whisper;

    public bool IsListening => _mic != null;
    bool _wakeMode; int _speechMs;
    // Call Mode mode: continuous turns + barge-in watch while
    // Jarvis speaks (mic open, higher threshold, echo guard).
    bool _callMode, _bargeWatch;
    int _bargeSpeechMs;
    DateTime _playbackStart = DateTime.MinValue;
    public bool IsCallListening => _mic != null && _callMode && !_bargeWatch;
    public bool IsWakeListening => _mic != null && _wakeMode;
    // v5.4: speaking includes the synth phase, so wake listening
    // never starts (and kills Piper) while a reply is being made.
    volatile bool _synthActive;
    int _speakGen;
    public bool IsSpeaking => _out != null || _synthActive;

    // v5.2 lip-sync: RMS amplitude envelope of the reply wav
    // (50 ms windows), sampled against playback elapsed time so
    // the avatar mouth follows the real Piper voice.
    float[] _ampEnvelope = Array.Empty<float>();
    DateTime _ampStart = DateTime.MinValue;
    public float CurrentAmplitude
    {
        get
        {
            if (_out == null || _ampEnvelope.Length == 0) return 0f;
            int idx = (int)((DateTime.Now - _ampStart).TotalMilliseconds / 50);
            return idx >= 0 && idx < _ampEnvelope.Length
                ? _ampEnvelope[idx] : 0f;
        }
    }
    public static float[] AmplitudeEnvelope(float[]? samples16k)
    {
        if (samples16k == null || samples16k.Length == 0) return Array.Empty<float>();
        const int win = 800; // 50 ms at 16 kHz
        var env = new float[Math.Max(1, samples16k.Length / win)];
        for (int i = 0; i < env.Length; i++)
        {
            double sum = 0;
            for (int j = 0; j < win; j++)
            {
                float v = samples16k[i * win + j];
                sum += v * v;
            }
            env[i] = Math.Clamp((float)Math.Sqrt(sum / win) * 3.2f, 0f, 1f);
        }
        return env;
    }

    // ---- Mic capture (push-to-talk / toggle) ----
    public void StartListening(bool wakeMode = false, bool callMode = false)
    {
        if (_mic != null) return;
        StopSpeaking();
        _wakeMode = wakeMode; _callMode = callMode; _bargeWatch = false;
        _speechMs = 0; _bargeSpeechMs = 0;
        lock (_samplesGate) _samples.Clear(); _speechSeen = false; _silenceMs = 0; _totalMs = 0;
        try
        {
            if (WaveInEvent.DeviceCount == 0)
            { Error?.Invoke("No microphone found, Sir. Check Windows mic settings."); return; }
            _mic = new WaveInEvent
            {
                WaveFormat = new WaveFormat(16000, 16, 1),
                BufferMilliseconds = 100
            };
            _mic.DataAvailable += OnMicData;
            _mic.RecordingStopped += (s, e) =>
            {
                if (e.Exception != null)
                    Error?.Invoke("Mic error: " + FriendlyError.Safe(e.Exception) +
                        " — allow microphone access in Windows Settings > Privacy > Microphone.");
            };
            _mic.StartRecording();
        }
        catch (Exception ex)
        {
            _mic = null;
            Error?.Invoke("Mic could not start: " + FriendlyError.Safe(ex) +
                " — allow microphone access in Windows Settings > Privacy > Microphone.");
        }
    }

    // Call Mode barge-in watch: open the mic WHILE Jarvis speaks.
    // Samples are only kept from the moment real user speech is
    // confirmed (CallMode.ShouldBargeIn), then capture continues
    // as a normal call turn so the user's words are not lost.
    public void StartBargeWatch()
    {
        if (_mic != null || !IsSpeaking) return;
        _wakeMode = false; _callMode = true; _bargeWatch = true;
        _speechMs = 0; _bargeSpeechMs = 0; _silenceMs = 0; _totalMs = 0;
        _speechSeen = false;
        lock (_samplesGate) _samples.Clear();
        try
        {
            if (WaveInEvent.DeviceCount == 0) { _bargeWatch = false; return; }
            _mic = new WaveInEvent
            {
                WaveFormat = new WaveFormat(16000, 16, 1),
                BufferMilliseconds = 100
            };
            _mic.DataAvailable += OnMicData;
            _mic.StartRecording();
        }
        catch { _mic = null; _bargeWatch = false; }
    }

    void OnMicData(object? sender, WaveInEventArgs e)
    {
        int n = e.BytesRecorded / 2;
        double sum = 0;
        for (int i = 0; i < n; i++)
        {
            float v = BitConverter.ToInt16(e.Buffer, i * 2) / 32768f;
            lock (_samplesGate)
            {
                if (_samples.Count < 16000 * 20) _samples.Add(v); // 20s cap
            }
            sum += v * v;
        }
        float rms = n > 0 ? (float)Math.Sqrt(sum / n) : 0;
        Level?.Invoke(Math.Min(1f, rms * 6f));
        _totalMs += 100;
        if (_bargeWatch)
        {
            // Jarvis is speaking: only sustained loud voice counts.
            if (rms > CallMode.BargeThreshold) _bargeSpeechMs += 100;
            else _bargeSpeechMs = 0;
            int sinceStart = (int)(DateTime.Now - _playbackStart)
                .TotalMilliseconds;
            if (CallMode.ShouldBargeIn(rms, _bargeSpeechMs, sinceStart))
            {
                _bargeWatch = false; // now a normal call turn
                _speechSeen = true; _speechMs = _bargeSpeechMs;
                _silenceMs = 0; _totalMs = _bargeSpeechMs;
                StopSpeaking();       // user wins, reply stops
                BargeInDetected?.Invoke();
            }
            else if (!IsSpeaking)
            {
                // Reply ended on its own; UI re-arms call listening
                // via PlaybackFinished. Drop the watch mic quietly.
                StopListening(send: false, silentRestart: true);
            }
            else
            {
                // Echo / silence: keep only a 300 ms tail so the
                // start of a barge-in sentence is not clipped,
                // without keeping the whole TTS reply as samples.
                lock (_samplesGate)
                {
                    if (_samples.Count > 4800)
                        _samples.RemoveRange(0, _samples.Count - 4800);
                }
            }
            return;
        }
        float thresh = _wakeMode ? 0.028f : CallMode.SpeechThreshold;
        if (rms > thresh) { _speechSeen = true; _silenceMs = 0; _speechMs += 100; }
        else if (_speechSeen) _silenceMs += 100;
        if (_wakeMode)
        {
            // Low CPU: only Whisper a real speech segment (>=300ms voice,
            // ends after 700ms silence, max 7s). No speech in 25s: silent
            // restart WITHOUT transcription (send=false, no error).
            if (_speechSeen && _speechMs >= 300 && (_silenceMs >= 700 || _totalMs >= 7000))
                StopListening(send: true);
            else if (!_speechSeen && _totalMs >= 25000)
                StopListening(send: false, silentRestart: true);
            else if (_speechSeen && _speechMs < 300 && _silenceMs >= 900)
                StopListening(send: false, silentRestart: true); // click/noise, ignore
        }
        else if (_callMode)
        {
            // Call Mode VAD: short silence ends the turn; long
            // silence with no speech prompts instead of erroring;
            // a click/cough is ignored and listening continues.
            switch (CallMode.Decide(_speechMs, _silenceMs, _totalMs))
            {
                case CallMode.VadAction.EndTurn:
                    StopListening(send: true); break;
                case CallMode.VadAction.NoSpeech:
                    StopListening(send: false, silentRestart: true); break;
                case CallMode.VadAction.IgnoreNoise:
                    _speechSeen = false; _speechMs = 0;
                    _silenceMs = 0; _totalMs = 0;
                    lock (_samplesGate) _samples.Clear();
                    break;
            }
        }
        // Silence stop after speech, hard caps otherwise.
        else if ((_speechSeen && _silenceMs >= 1200) || _totalMs >= 15000 || (!_speechSeen && _totalMs >= 8000))
            StopListening(send: true);
    }

    public event Action? WakeSegmentEmpty; // wake VAD heard nothing: re-arm
    public void StopListening(bool send, bool silentRestart = false)
    {
        var mic = _mic; _mic = null;
        bool wasWake = _wakeMode; _wakeMode = false;
        bool wasCall = _callMode; _callMode = false; _bargeWatch = false;
        if (mic == null) return;
        try { mic.StopRecording(); } catch { }
        mic.Dispose();
        float[] snapshot;
        lock (_samplesGate) { snapshot = _samples.ToArray(); _samples.Clear(); }
        if (send && snapshot.Length > 4000) UtteranceReady?.Invoke(snapshot);
        else if (silentRestart && wasCall) CallSegmentEmpty?.Invoke();
        else if (silentRestart && wasWake) WakeSegmentEmpty?.Invoke();
        else if (send) Error?.Invoke("I heard nothing, Sir — mic se awaz nahi aayi. " +
                "Closer to the mic bolo, ya Settings > Test microphone se check karo.");
    }

    public void CancelListening() => StopListening(send: false);

    // ---- Speech to text: Whisper local, Windows speech fallback ----
    public async Task<(string text, string engine)> TranscribeAsync(float[]? samples16k, CancellationToken ct = default)
    {
        if (samples16k == null || samples16k.Length == 0)
            throw new InvalidOperationException("no audio samples");
        if (VoicePaths.WhisperReady)
        {
            _whisper ??= WhisperFactory.FromPath(VoicePaths.WhisperModel);
            using var processor = _whisper.CreateBuilder().WithLanguage("en").Build();
            var sb = new StringBuilder();
            await foreach (var seg in processor.ProcessAsync(samples16k, ct))
                sb.Append(seg.Text);
            string text = sb.ToString().Trim();
            if (text.Length > 0) return (text, "Whisper");
            throw new InvalidOperationException("Whisper heard no words");
        }
        // Fallback: Windows built-in speech recognition (honest label).
        string wav = Path.Combine(Path.GetTempPath(),
            "jarvisnew-mic-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            WriteWav16k(wav, samples16k);
            string win = await Task.Run(() => WindowsSpeechTranscribe(wav), ct);
            if (win.Length > 0) return (win, "WindowsSpeech");
            throw new InvalidOperationException("Whisper model missing and Windows speech heard nothing");
        }
        finally { try { File.Delete(wav); } catch { } }
    }

    public async Task<(string text, string engine)> TranscribeWavAsync(string wavPath, CancellationToken ct = default)
    {
        float[] samples = ReadWavTo16kMono(wavPath);
        return await TranscribeAsync(samples, ct);
    }

    static string WindowsSpeechTranscribe(string wavPath)
    {
        try
        {
            using var engine = new System.Speech.Recognition.SpeechRecognitionEngine(
                new System.Globalization.CultureInfo("en-US"));
            engine.LoadGrammar(new System.Speech.Recognition.DictationGrammar());
            engine.SetInputToWaveFile(wavPath);
            var result = engine.Recognize();
            return result?.Text?.Trim() ?? "";
        }
        catch { return ""; }
    }

    public static void WriteWav16k(string path, float[]? samples)
    {
        samples ??= Array.Empty<float>();
        using var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1));
        var bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            short v = (short)Math.Clamp(samples[i] * 32767f, -32768f, 32767f);
            bytes[i * 2] = (byte)(v & 0xff);
            bytes[i * 2 + 1] = (byte)((v >> 8) & 0xff);
        }
        writer.Write(bytes, 0, bytes.Length);
    }

    public static float[] ReadWavTo16kMono(string path)
    {
        using var reader = new WaveFileReader(path);
        var fmt = reader.WaveFormat;
        if (fmt.Channels <= 0 || fmt.SampleRate <= 0 ||
            fmt.BitsPerSample is not (16 or 32))
            return Array.Empty<float>();
        var raw = new List<float>();
        var buf = new byte[8192];
        int read;
        // Decode PCM16 / float32, downmix to mono.
        while ((read = reader.Read(buf, 0, buf.Length)) > 0)
        {
            int frameSize = fmt.Channels * (fmt.BitsPerSample / 8);
            for (int i = 0; i + frameSize <= read; i += frameSize)
            {
                double acc = 0;
                for (int ch = 0; ch < fmt.Channels; ch++)
                {
                    int off = i + ch * (fmt.BitsPerSample / 8);
                    acc += fmt.BitsPerSample == 32 && fmt.Encoding == WaveFormatEncoding.IeeeFloat
                        ? BitConverter.ToSingle(buf, off)
                        : BitConverter.ToInt16(buf, off) / 32768.0;
                }
                raw.Add((float)(acc / fmt.Channels));
            }
        }
        if (raw.Count == 0 || fmt.SampleRate == 16000) return raw.ToArray();
        // Linear resample to 16kHz.
        int outLen = (int)((long)raw.Count * 16000 / fmt.SampleRate);
        var outSamples = new float[outLen];
        for (int i = 0; i < outLen; i++)
        {
            double pos = (double)i * fmt.SampleRate / 16000;
            int j = (int)pos;
            float frac = (float)(pos - j);
            float a = raw[Math.Min(j, raw.Count - 1)];
            float b = raw[Math.Min(j + 1, raw.Count - 1)];
            outSamples[i] = a + (b - a) * frac;
        }
        return outSamples;
    }

    // ---- Text to speech: Piper synth to wav, then play ----
    public static string CleanForSpeech(string text)
    {
        var sb = new StringBuilder();
        foreach (char c in text ?? "")
        {
            if (c is '*' or '#' or '`' or '_' or '[' or ']') continue;
            sb.Append(c);
        }
        string t = sb.ToString().Replace("\n", " ").Trim();
        return t.Length > 600 ? t[..600] : t;
    }

    public async Task<string> SynthToWavAsync(string text, string outWav, double speed = 1.0, CancellationToken ct = default)
    {
        if (!VoicePaths.PiperReady)
            throw new InvalidOperationException("Piper voice missing in JarvisNew\\voice");
        Directory.CreateDirectory(Path.GetDirectoryName(outWav)!);
        var psi = new ProcessStartInfo(VoicePaths.PiperExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(VoicePaths.PiperExe)!
        };
        string model = Bengali.IsBangla(text) && Bengali.VoiceReady && AssistantSettings.Load().BengaliVoice ? Bengali.VoicePath : VoicePaths.PiperVoice;
        psi.ArgumentList.Add("--model"); psi.ArgumentList.Add(model);
        psi.ArgumentList.Add("--output_file"); psi.ArgumentList.Add(outWav);
        if (Math.Abs(speed - 1.0) > 0.01)
        {
            // Piper length-scale: >1 slower, <1 faster.
            psi.ArgumentList.Add("--length-scale");
            psi.ArgumentList.Add((1.0 / Math.Clamp(speed, 0.5, 2.0)).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
        }
        var proc = Process.Start(psi) ?? throw new InvalidOperationException("piper start failed");
        _piper = proc;
        using var kill = ct.Register(() => { try { proc.Kill(); } catch { } });
        await proc.StandardInput.WriteLineAsync(CleanForSpeech(text));
        proc.StandardInput.Close();
        string err = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        int exit = proc.ExitCode; if (_piper == proc) _piper = null;
        if (exit != 0 || !File.Exists(outWav) || new FileInfo(outWav).Length < 1000)
            throw new InvalidOperationException("Piper synth failed: " +
                FriendlyError.Safe(new Exception(err), "voice synth failed"));
        return outWav;
    }

    public async Task SpeakAsync(string? text, double speed = 1.0, CancellationToken ct = default)
    {
        text = CleanForSpeech(text ?? "");
        if (text.Length == 0) return;
        // v5.4 speech race: each SpeakAsync gets a generation. A
        // superseded synth never starts playback, and a stale
        // PlaybackStopped never stops the newer reply.
        int gen = Interlocked.Increment(ref _speakGen);
        StopSpeaking(keepGen: true);
        _synthActive = true;
        string wav = Path.Combine(Path.GetTempPath(),
            "jarvisnew-reply-" + Guid.NewGuid().ToString("N") + ".wav");
        _replyWav = wav;
        try
        {
            try { await SynthToWavAsync(text, wav, speed, ct); }
            catch (Exception piperEx)
            {
                if (gen != Volatile.Read(ref _speakGen)) return;
                JarvisCore.Log("piper failed, windows speech fallback: " + piperEx.Message);
                try
                {
                    using var synth = new System.Speech.Synthesis.SpeechSynthesizer();
                    synth.Rate = (int)Math.Clamp((speed - 1) * 5, -5, 5);
                    synth.SetOutputToWaveFile(wav);
                    synth.Speak(CleanForSpeech(text));
                    synth.SetOutputToNull();
                    if (!File.Exists(wav) || new FileInfo(wav).Length < 1000)
                        throw new InvalidOperationException("windows speech produced no audio");
                }
                catch
                {
                    try { File.Delete(wav); } catch { }
                    if (_replyWav == wav) _replyWav = null;
                    throw;
                }
            }
            if (gen != Volatile.Read(ref _speakGen) ||
                ct.IsCancellationRequested)
            {
                try { File.Delete(wav); } catch { }
                return; // superseded while synthesising: stay silent
            }
            try { _ampEnvelope = AmplitudeEnvelope(ReadWavTo16kMono(wav)); }
            catch { _ampEnvelope = Array.Empty<float>(); }
            var reader = new WaveFileReader(wav);
            var outDev = new WaveOutEvent();
            outDev.Init(reader);
            outDev.PlaybackStopped += (s, e) =>
            {
                if (gen != Volatile.Read(ref _speakGen)) return;
                StopSpeaking(keepGen: true);
                PlaybackFinished?.Invoke();
            };
            _reader = reader;
            _out = outDev;
            _ampStart = DateTime.Now;
            _playbackStart = DateTime.Now; // Call Mode barge echo guard
            outDev.Play();
            PlaybackStarted?.Invoke();
        }
        finally
        {
            if (gen == Volatile.Read(ref _speakGen)) _synthActive = false;
        }
    }

    bool _stopping;
    public void StopSpeaking() => StopSpeaking(keepGen: false);
    void StopSpeaking(bool keepGen)
    {
        if (!keepGen) Interlocked.Increment(ref _speakGen);
        _synthActive = false;
        lock (_stopGate)
        {
            if (_stopping) return;
            _stopping = true;
        }
        try { StopSpeakingLocked(); }
        finally { lock (_stopGate) _stopping = false; }
    }
    void StopSpeakingLocked()
    {
        _ampEnvelope = Array.Empty<float>();
        try { _piper?.Kill(); } catch { }
        _piper = null;
        var outDev = _out; _out = null;
        var reader = _reader; _reader = null;
        string? wav = _replyWav; _replyWav = null;
        try { outDev?.Stop(); } catch { }
        outDev?.Dispose();
        reader?.Dispose();
        if (wav != null) try { File.Delete(wav); } catch { }
    }
}
