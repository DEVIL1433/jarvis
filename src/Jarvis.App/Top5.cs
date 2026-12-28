using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.App;

// v2.7 Top 5: wake-word policy, tray + Ctrl+Space hotkey + single
// instance, drop file/photo/PDF reading, screen-see (approval + OCR /
// AI provider vision), hologram drag math. Everything local except
// optional provider vision when dynamo saved a key. Dropped files are READ ONLY,
// never executed.

public static class WakePolicy
{
    // Default ON (dynamo ordered wake word); pause on low battery.
    public static bool ShouldRun(bool enabled, bool safeMode, int batteryPct, bool charging) =>
        enabled && !safeMode && (charging || batteryPct < 0 || batteryPct >= 30);

    static readonly string[] WakeWords = { "jarvis", "jervis", "jarvish", "jarvis sir" };

    // Returns (isWake, command-after-jarvis). Wake word must START the
    // sentence (hey/ok allowed) — false-wake guard for mentions inside
    // normal speech/TV. "Jarvis, open notepad" -> command in one breath.
    public static (bool wake, string command) Parse(string heard)
    {
        string t = (heard ?? "").Trim().Trim('"').ToLowerInvariant()
            .TrimEnd('.', '!', '?').Trim();
        t = Regex.Replace(t, @"^(hey|ok|okay|hello|hi)[,\s]+", "");
        foreach (string w in WakeWords)
        {
            if (t == w) return (true, "");
            if (t.StartsWith(w + " ") || t.StartsWith(w + ","))
            {
                string cmd = t[(w.Length)..].Trim().TrimStart(',', ' ').Trim();
                cmd = Regex.Replace(cmd, @"^(sir|please)[,\s]+", "");
                return (true, cmd);
            }
        }
        return (false, "");
    }
}

public static class ScreenSeeIntent
{
    public static bool IsScreenRequest(string q)
    {
        string raw = (q ?? "").Trim().ToLowerInvariant().TrimEnd('.', '!', '?').Trim();
        // Hindi/Roman forms checked on raw text (Fuzzy drops 'karo').
        if (raw is "screenshot explain karo" or "screenshot samjhao" or
            "screen explain karo" or "ye kya hai screen par" or
            "screen par kya hai" or "error samjhao" or
            "screen dekho samjhao" ||
            raw.Contains("screenshot") && (raw.Contains("explain") || raw.Contains("samjhao")))
            return true;
        string t = Fuzzy.Fix(q).Trim().ToLowerInvariant().TrimEnd('.', '!', '?').Trim();
        t = Regex.Replace(t, @"^(jarvis[,\s]+|please\s+)", "");
        return t is "what is on my screen" or "what is on the screen" or
            "what do you see on my screen" or "look at my screen" or
            "see my screen" or "screen dekho" or "explain this error" or
            "what is this error" or "explain the error on my screen" or
            "read my screen" or "what is this on my screen" or
            "screenshot explain karo" or "screenshot samjhao" or
            "screen explain karo" or "ye kya hai screen par" or
            "screen par kya hai" or "error samjhao" or
            "explain my screen" or "screen dekho samjhao" ||
            t.Contains("on my screen") && (t.Contains("what") || t.Contains("explain") || t.Contains("read"));
    }
}

public static class HoloDragMath
{
    // Drag pixels -> rotation. Clamp pitch so object never flips crazy.
    public static (float rotY, float rotX) Drag(float rotY, float rotX, double dx, double dy) =>
        (rotY + (float)(dx * 0.01), Math.Clamp(rotX + (float)(dy * 0.008), -1.2f, 1.2f));
    public static float Zoom(float scale, int wheelDelta) =>
        Math.Clamp(scale * (wheelDelta > 0 ? 1.12f : 0.89f), 0.45f, 1.8f);
    // Centre hologram zone in 1920x1080 scene coords (not chat/cards/pill).
    public static bool InHoloZone(double x, double y) =>
        x >= 480 && x <= 1420 && y >= 140 && y <= 840;
}

public sealed record FileReadResult(bool Ok, string Kind, string Text, string Note);

public static class FileIngest
{
    public const long MaxBytes = 25 * 1024 * 1024;
    static readonly HashSet<string> TextExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt",".md",".log",".csv",".json",".xml",".html",".htm",".cs",".py",".js",".ts",
        ".java",".c",".cpp",".h",".css",".ps1",".bat",".sh",".ini",".yaml",".yml",".toml",".sql"
    };
    static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif" };
    // Executables are never read as code and NEVER run.
    static readonly HashSet<string> BlockedExt = new(StringComparer.OrdinalIgnoreCase)
        { ".exe",".dll",".msi",".com",".scr",".jar",".apk",".bin",".sys" };

    public static string KindOf(string path)
    {
        string ext = Path.GetExtension(path);
        if (BlockedExt.Contains(ext)) return "blocked";
        if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return "pdf";
        if (ImageExt.Contains(ext)) return "image";
        if (TextExt.Contains(ext)) return "text";
        return "unknown";
    }
    public static bool Acceptable(string path, out string why)
    {
        why = "";
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) { why = "file not found"; return false; }
            if (fi.Length > MaxBytes) { why = $"too big ({fi.Length / 1048576} MB, limit 25 MB)"; return false; }
            if (KindOf(path) == "blocked") { why = "executable files are never opened"; return false; }
            if (KindOf(path) == "unknown") { why = "type not supported (txt/code/pdf/photo only)"; return false; }
            return true;
        }
        catch (Exception ex) { why = ex.Message; return false; }
    }

    public static async Task<FileReadResult> ReadAsync(string path, CancellationToken ct = default)
    {
        if (!Acceptable(path, out string why))
            return new FileReadResult(false, KindOf(path), "", why);
        string kind = KindOf(path);
        try
        {
            if (kind == "text")
            {
                byte[] bytes = await File.ReadAllBytesAsync(path, ct);
                string text = DecodeText(bytes);
                if (Path.GetExtension(path).StartsWith(".htm", StringComparison.OrdinalIgnoreCase))
                    text = Regex.Replace(text, "<[^>]+>", " ");
                return new FileReadResult(true, kind, Truncate(text), "");
            }
            if (kind == "pdf")
            {
                byte[] bytes = await File.ReadAllBytesAsync(path, ct);
                string text = ExtractPdfText(bytes);
                return text.Trim().Length > 20
                    ? new FileReadResult(true, kind, Truncate(text), "")
                    : new FileReadResult(false, kind, "",
                        "no readable text in this PDF (scanned image PDF?)");
            }
            if (kind == "image")
            {
                byte[] bytes = await File.ReadAllBytesAsync(path, ct);
                string ocr = await OcrImageBytesAsync(bytes, ct);
                return new FileReadResult(true, kind, Truncate(ocr),
                    ocr.Trim().Length == 0 ? "no text found by OCR" : "OCR text");
            }
            return new FileReadResult(false, kind, "", "unsupported");
        }
        catch (Exception ex) { return new FileReadResult(false, kind, "", ex.Message); }
    }

    static string Truncate(string s) => s.Length > 14000 ? s[..14000] + "\n[truncated]" : s;
    static string DecodeText(byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch { return Encoding.Latin1.GetString(bytes); }
    }

    // Minimal PDF text: FlateDecode streams + Tj/TJ string operators.
    public static string ExtractPdfText(byte[] pdf)
    {
        var sb = new StringBuilder();
        string latin = Encoding.Latin1.GetString(pdf);
        int streamCount = 0;
        foreach (Match m in Regex.Matches(latin, @"stream\r?\n", RegexOptions.None))
        {
            if (++streamCount > DecodeCaps.MaxPdfStreams) break;
            if (sb.Length > DecodeCaps.MaxPdfTextChars) break;
            int start = m.Index + m.Length;
            int end = latin.IndexOf("endstream", start, StringComparison.Ordinal);
            if (end < 0) continue;
            int len = end - start;
            while (len > 0 && (pdf[start + len - 1] == '\n' || pdf[start + len - 1] == '\r')) len--;
            byte[] chunk = pdf.AsSpan(start, len).ToArray();
            string content;
            try
            {
                using var ms = new MemoryStream(chunk);
                using var zs = new ZLibStream(ms, CompressionMode.Decompress);
                using var outMs = new MemoryStream();
                // Zip-bomb cap: decompressed stream bounded.
                if (DecodeCaps.CopyCapped(zs, outMs,
                        DecodeCaps.MaxPdfStreamBytes) > DecodeCaps.MaxPdfStreamBytes)
                    continue;
                content = Encoding.Latin1.GetString(outMs.ToArray());
            }
            catch { content = Encoding.Latin1.GetString(chunk); }
            foreach (Match s in Regex.Matches(content, @"\((?:\\.|[^()\\])*\)\s*(?:Tj|'|"")"))
                sb.Append(UnescapePdf(s.Value[1..s.Value.LastIndexOf(')')])).Append(' ');
            foreach (Match arr in Regex.Matches(content, @"\[((?:\((?:\\.|[^()\\])*\)|[^\]])*)\]\s*TJ"))
                foreach (Match s in Regex.Matches(arr.Groups[1].Value, @"\((?:\\.|[^()\\])*\)"))
                    sb.Append(UnescapePdf(s.Value[1..^1]));
            sb.Append('\n');
        }
        return Regex.Replace(sb.ToString(), @"[ \t]{2,}", " ").Trim();
    }
    static string UnescapePdf(string s) => Regex.Replace(s, @"\\([0-7]{1,3}|.)", m =>
    {
        string g = m.Groups[1].Value;
        if (g.Length > 1 || char.IsDigit(g[0]))
            try { return ((char)Convert.ToInt32(g, 8)).ToString(); } catch { return ""; }
        return g switch { "n" => "\n", "r" => "", "t" => "\t", _ => g };
    });

    // ---- OCR (Windows.Media.Ocr, local) ----
    public static async Task<string> OcrImageBytesAsync(byte[] bytes, CancellationToken ct = default)
    {
        try
        {
            var bmp = await DecodeBitmapAsync(bytes);
            if (bmp == null) return "";
            return await OcrBitmapAsync(bmp);
        }
        catch (Exception ex) { JarvisCore.Log("ocr fail: " + ex.GetType().Name); return ""; }
    }
    public static async Task<Windows.Graphics.Imaging.SoftwareBitmap?> DecodeBitmapAsync(byte[] bytes)
    {
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        using (var writer = new Windows.Storage.Streams.DataWriter(stream))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
        if (!DecodeCaps.ImageOk(decoder.PixelWidth, decoder.PixelHeight))
            return null; // decode bomb guard
        var transform = new Windows.Graphics.Imaging.BitmapTransform();
        uint maxSide = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
        if (maxSide > 2048)
        {
            double k = 2048.0 / maxSide;
            transform.ScaledWidth = Math.Max(1u, (uint)(decoder.PixelWidth * k));
            transform.ScaledHeight = Math.Max(1u, (uint)(decoder.PixelHeight * k));
        }
        return await decoder.GetSoftwareBitmapAsync(
            Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            transform,
            Windows.Graphics.Imaging.ExifOrientationMode.RespectExifOrientation,
            Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
    }
    public static async Task<string> OcrBitmapAsync(Windows.Graphics.Imaging.SoftwareBitmap bmp)
    {
        var engine = Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine == null) return "";
        var result = await engine.RecognizeAsync(bmp);
        return result?.Text?.Trim() ?? "";
    }
    public static async Task<byte[]> EncodePngAsync(Windows.Graphics.Imaging.SoftwareBitmap bmp)
    {
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
            Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetSoftwareBitmap(bmp);
        await encoder.FlushAsync();
        stream.Seek(0);
        var bytes = new byte[stream.Size];
        using var reader = new Windows.Storage.Streams.DataReader(stream);
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }
}

// Vision via selected AI provider (v4.5 AiVision): only when dynamo
// saved a key for a vision-capable provider/model; image goes to that
// provider then — caller must have approval for screen shots. Returns
// null when unsupported/no key (caller uses OCR + honest note).
public static class GeminiVision
{
    public static Task<string?> DescribeAsync(byte[] imageBytes, string mime,
        string prompt, CancellationToken ct = default) =>
        AiVision.DescribeAsync(imageBytes, mime, prompt, null, null, ct);
}

// Screen capture in-memory only (never saved/shared by screen-see).
public static class ScreenCapture
{
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h,
        IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfoHeader
    {
        public uint Size; public int Width, Height; public ushort Planes, BitCount;
        public uint Compression, SizeImage; public int XPels, YPels; public uint ClrUsed, ClrImportant;
    }
    [DllImport("gdi32.dll")]
    static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines,
        byte[]? bits, ref BitmapInfoHeader info, uint usage);

    public static Windows.Graphics.Imaging.SoftwareBitmap CaptureBitmap()
    {
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        if (w <= 0 || h <= 0) throw new InvalidOperationException("screen size unknown");
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen);
        IntPtr bmp = CreateCompatibleBitmap(screen, w, h);
        IntPtr old = SelectObject(mem, bmp);
        try
        {
            if (!BitBlt(mem, 0, 0, w, h, screen, 0, 0, 0x00CC0020))
                throw new InvalidOperationException("capture failed");
            var info = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(), Width = w, Height = -h,
                Planes = 1, BitCount = 32, Compression = 0
            };
            var pixels = new byte[w * h * 4]; // BGRA top-down
            if (GetDIBits(mem, bmp, 0, (uint)h, pixels, ref info, 0) == 0)
                throw new InvalidOperationException("capture read failed");
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255; // opaque
            var buffer = Windows.Security.Cryptography.CryptographicBuffer.CreateFromByteArray(pixels);
            return Windows.Graphics.Imaging.SoftwareBitmap.CreateCopyFromBuffer(buffer,
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, w, h,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
        }
        finally
        {
            SelectObject(mem, old); DeleteObject(bmp); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
        }
    }
}

// Tray icon (blue core) + global Ctrl+Space + single-instance show signal.
// Hidden message-only window on UI thread; WinUI pumps its messages.
public sealed class TrayHotkeyService : IDisposable
{
    public event Action? ToggleRequested;
    public event Action? ShowRequested;
    public event Action? VoiceRequested;
    public event Action? QuitRequested;
    public event Action? DictationRequested;
    public event Action? EmergencyStopRequested;
    public bool HotkeyOk { get; private set; }
    public bool TrayOk { get; private set; }
    public const int HotkeyId = 0x4A52; // 'JR'
    public const int DictationHotkeyId = 0x4A53;
    public const int EmergencyHotkeyId = 0x4A54;
    public bool EmergencyHotkeyOk { get; private set; }
    public bool DictationHotkeyOk { get; private set; }
    public const uint ModControl = 0x0002, ModShift = 0x0004, ModNoRepeat = 0x4000;
    public const uint VkSpace = 0x20, VkD = 0x44, VkEscape = 0x1B;
    public const string ShowEventName = @"Local\JarvisNewShowEvent";

    IntPtr _hwnd, _hicon, _kbHook;
    WndProcDelegate? _proc; // keep alive
    HookProcDelegate? _hookProc; // keep alive
    delegate IntPtr HookProcDelegate(int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProcDelegate proc, IntPtr inst, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    // WH_KEYBOARD_LL: Windows reserves Ctrl+Shift+Esc (Task Manager) so
    // RegisterHotKey fails; a low-level hook still sees the combo
    // globally. We trigger emergency stop and pass the key through
    // (Task Manager may also open - honest, nothing is suppressed).
    IntPtr KbHookProc(int code, IntPtr w, IntPtr l)
    {
        try
        {
            if (code >= 0 && (w.ToInt32() == 0x0100 || w.ToInt32() == 0x0104))
            {
                int vk = Marshal.ReadInt32(l);
                bool ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
                bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
                if (vk == 0x1B && ctrl && shift)
                    EmergencyStopRequested?.Invoke();
            }
        }
        catch { }
        return CallNextHookEx(_kbHook, code, w, l);
    }
    Thread? _signalThread;
    volatile bool _disposed;

    delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WndClassEx
    {
        public uint Size; public uint Style; public WndProcDelegate Proc;
        public int ClsExtra; public int WndExtra; public IntPtr Instance;
        public IntPtr Icon; public IntPtr Cursor; public IntPtr Background;
        public string? MenuName; public string ClassName; public IntPtr IconSm;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyIconData
    {
        public uint Size; public IntPtr Hwnd; public uint Id; public uint Flags;
        public uint CallbackMessage; public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State; public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags; public Guid Guid; public IntPtr BalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IconInfo { public bool IsIcon; public int XHotspot; public int YHotspot;
        public IntPtr Mask; public IntPtr Color; }
    [StructLayout(LayoutKind.Sequential)]
    struct Point { public int X; public int Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern ushort RegisterClassEx(ref WndClassEx wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(uint ex, string cls, string title, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern bool Shell_NotifyIcon(uint msg, ref NotifyIconData data);
    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool AppendMenu(IntPtr menu, uint flags, IntPtr id, string text);
    [DllImport("user32.dll")]
    static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int res, IntPtr hwnd, IntPtr rect);
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("gdi32.dll")] static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bpp, byte[] bits);
    [DllImport("user32.dll")] static extern IntPtr CreateIconIndirect(ref IconInfo info);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr LoadImage(IntPtr inst, string name, uint type, int cx, int cy, uint flags);

    const uint WM_HOTKEY = 0x0312, WM_COMMAND = 0x0111, WM_TRAY = 0x8001;
    const uint WM_LBUTTONDBLCLK = 0x0203, WM_RBUTTONUP = 0x0205, WM_LBUTTONUP = 0x0202;

    public void Start()
    {
        try
        {
            _proc = WndProc;
            var wc = new WndClassEx
            {
                Size = (uint)Marshal.SizeOf<WndClassEx>(),
                Proc = _proc,
                Instance = GetModuleHandle(null),
                ClassName = "JarvisNewTrayWindow",
            };
            RegisterClassEx(ref wc);
            _hwnd = CreateWindowEx(0, wc.ClassName, "JarvisNewTray", 0,
                0, 0, 0, 0, new IntPtr(-3) /*HWND_MESSAGE*/, IntPtr.Zero,
                GetModuleHandle(null), IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) { JarvisCore.Log("tray window FAIL"); return; }
            HotkeyOk = RegisterHotKey(_hwnd, HotkeyId, ModControl | ModNoRepeat, VkSpace);
            DictationHotkeyOk = RegisterHotKey(_hwnd, DictationHotkeyId, ModControl | ModShift | ModNoRepeat, VkD);
            // v4.6 emergency stop. Windows may reserve Ctrl+Shift+Esc
            // (Task Manager); failure is logged, in-window key + 'stop
            // all' command still work.
            EmergencyHotkeyOk = RegisterHotKey(_hwnd, EmergencyHotkeyId, ModControl | ModShift | ModNoRepeat, VkEscape);
            _hookProc = KbHookProc;
            _kbHook = SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, _hookProc, GetModuleHandle(null), 0);
            if (_kbHook != IntPtr.Zero) EmergencyHotkeyOk = true;
            _hicon = LoadJarvisIcon();
            var nid = new NotifyIconData
            {
                Size = (uint)Marshal.SizeOf<NotifyIconData>(),
                Hwnd = _hwnd, Id = 1,
                Flags = 0x1 | 0x2 | 0x4, // MESSAGE|ICON|TIP
                CallbackMessage = WM_TRAY,
                Icon = _hicon,
                Tip = "Jarvis — Ctrl+Space show/hide",
            };
            TrayOk = Shell_NotifyIcon(0 /*NIM_ADD*/, ref nid);
            JarvisCore.Log($"tray ok={TrayOk} hotkeyCtrlSpace ok={HotkeyOk} dictationCtrlShiftD ok={DictationHotkeyOk} emergencyCtrlShiftEsc ok={EmergencyHotkeyOk}");
            // Single-instance: second launch signals this event -> show.
            _signalThread = new Thread(() =>
            {
                try
                {
                    using var ev = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                    while (!_disposed)
                        if (ev.WaitOne(1000)) ShowRequested?.Invoke();
                }
                catch { }
            }) { IsBackground = true, Name = "JarvisShowSignal" };
            _signalThread.Start();
        }
        catch (Exception ex) { JarvisCore.Log("tray start FAIL: " + ex.Message); }
    }

    static IntPtr LoadJarvisIcon()
    {
        try
        {
            string ico = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "jarvis.ico");
            // IMAGE_ICON=1, LR_LOADFROMFILE=0x10
            IntPtr h = LoadImage(IntPtr.Zero, ico, 1, 32, 32, 0x10);
            if (h != IntPtr.Zero) return h;
        }
        catch { }
        return MakeBlueCoreIcon();
    }

    static IntPtr MakeBlueCoreIcon()
    {
        const int S = 32;
        var px = new byte[S * S * 4]; // BGRA
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                double dx = x - 15.5, dy = y - 15.5, d = Math.Sqrt(dx * dx + dy * dy);
                int i = (y * S + x) * 4;
                if (d > 15) { px[i + 3] = 0; continue; }
                double ring = Math.Abs(d - 12) < 1.6 || Math.Abs(d - 8) < 1.2 ? 1 : 0;
                double core = Math.Max(0, 1 - d / 6);
                px[i] = (byte)Math.Clamp(40 + ring * 120 + core * 180, 0, 255);     // B
                px[i + 1] = (byte)Math.Clamp(30 + ring * 90 + core * 200, 0, 255);  // G
                px[i + 2] = (byte)Math.Clamp(10 + ring * 30 + core * 120, 0, 255);  // R
                px[i + 3] = 255;
            }
        IntPtr color = CreateBitmap(S, S, 1, 32, px);
        IntPtr mask = CreateBitmap(S, S, 1, 1, new byte[S * 4]);
        var info = new IconInfo { IsIcon = true, Mask = mask, Color = color };
        IntPtr icon = CreateIconIndirect(ref info);
        DeleteObject(color); DeleteObject(mask);
        return icon;
    }

    IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l)
    {
        try
        {
            if (msg == WM_HOTKEY && w.ToInt32() == HotkeyId)
            { ToggleRequested?.Invoke(); return IntPtr.Zero; }
            if (msg == WM_HOTKEY && w.ToInt32() == DictationHotkeyId)
            { DictationRequested?.Invoke(); return IntPtr.Zero; }
            if (msg == WM_HOTKEY && w.ToInt32() == EmergencyHotkeyId)
            { EmergencyStopRequested?.Invoke(); return IntPtr.Zero; }
            if (msg == WM_TRAY)
            {
                uint ev = (uint)(l.ToInt64() & 0xFFFF);
                if (ev == WM_LBUTTONDBLCLK || ev == WM_LBUTTONUP)
                    ShowRequested?.Invoke();
                else if (ev == WM_RBUTTONUP)
                    ShowMenu();
                return IntPtr.Zero;
            }
            if (msg == WM_COMMAND)
            {
                switch (w.ToInt32() & 0xFFFF)
                {
                    case 1: ShowRequested?.Invoke(); break;
                    case 2: ToggleRequested?.Invoke(); break;
                    case 3: VoiceRequested?.Invoke(); break;
                    case 4: QuitRequested?.Invoke(); break;
                }
                return IntPtr.Zero;
            }
        }
        catch (Exception ex) { JarvisCore.Log("tray wndproc: " + ex.Message); }
        return DefWindowProc(hwnd, msg, w, l);
    }

    void ShowMenu()
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        AppendMenu(menu, 0, (IntPtr)1, "Open Jarvis");
        AppendMenu(menu, 0, (IntPtr)2, "Hide / Show  (Ctrl+Space)");
        AppendMenu(menu, 0, (IntPtr)3, "Voice — talk to Jarvis");
        AppendMenu(menu, 0x800, IntPtr.Zero, ""); // separator
        AppendMenu(menu, 0, (IntPtr)4, "Quit Jarvis");
        GetCursorPos(out var p);
        SetForegroundWindow(_hwnd);
        TrackPopupMenu(menu, 0x0002 /*RIGHTALIGN*/, p.X, p.Y, 0, _hwnd, IntPtr.Zero);
        DestroyMenu(menu);
    }

    public void Dispose()
    {
        _disposed = true;
        try
        {
            if (_hwnd != IntPtr.Zero)
            {
                var nid = new NotifyIconData
                { Size = (uint)Marshal.SizeOf<NotifyIconData>(), Hwnd = _hwnd, Id = 1 };
                Shell_NotifyIcon(2 /*NIM_DELETE*/, ref nid);
                UnregisterHotKey(_hwnd, HotkeyId);
                UnregisterHotKey(_hwnd, DictationHotkeyId);
                UnregisterHotKey(_hwnd, EmergencyHotkeyId);
                if (_kbHook != IntPtr.Zero) { UnhookWindowsHookEx(_kbHook); _kbHook = IntPtr.Zero; }
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
            if (_hicon != IntPtr.Zero) { DestroyIcon(_hicon); _hicon = IntPtr.Zero; }
        }
        catch { }
    }
}
