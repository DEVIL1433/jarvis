using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace Jarvis.App;

// v5.4.0 audit-bug helpers. Pure/testable pieces for the remaining
// audit list: streaming quality gate, wheel-event de-duplication and
// Authenticode verification. Approval gates are unchanged; nothing
// here can run a tool, bypass approval, or send data anywhere.

// ---- Streaming quality gate ----
// Brain chunks used to reach the chat bubble live, before the final
// quality gate ran, so a tool-JSON / URL-only / refusal answer was
// visible while it streamed even though the final answer was blocked.
// StreamGate buffers the head of the answer, releases text only once
// it is clearly a normal answer, and stops emitting if bad content
// appears later. Feed() takes the ACCUMULATED text (providers send
// cumulative chunks) and returns the text that may be shown, or null
// to keep showing "Thinking".
public sealed class StreamGate
{
    bool _released;
    bool _blocked;
    string _lastSafe = "";

    static readonly string[] RefusalStarts =
    {
        "sorry", "i cannot", "i can't", "i can not", "as an ai",
        "i am unable", "i'm unable", "i won't", "i will not",
    };

    static bool BadContent(string t)
    {
        if (ToolSuggestion.LooksLikeToolJson(t)) return true;
        if (t.StartsWith("{") || t.StartsWith("```")) return true;
        // URL-only so far (no words after the link yet).
        if (Regex.IsMatch(t, @"^(https?://|www\.)\S*$")) return true;
        string low = t.ToLowerInvariant();
        if (RefusalStarts.Any(r => low.StartsWith(r))) return true;
        if (Regex.IsMatch(low, @"\b(sorry|i cannot|i can't|as an ai)\b"))
            return true;
        if (SecretRedactor.ContainsSecret(t)) return true;
        return false;
    }

    // Could this short head still grow into a refusal / URL / tool JSON?
    static bool MaybeBadPrefix(string t)
    {
        string low = t.ToLowerInvariant();
        if (RefusalStarts.Any(r => r.StartsWith(low) || low.StartsWith(r)))
            return true;
        if ("https://".StartsWith(low) || "http://".StartsWith(low) ||
            "www.".StartsWith(low)) return true;
        return false;
    }

    public string? Feed(string accumulated)
    {
        string t = (accumulated ?? "").TrimStart();
        if (_blocked) return null;
        if (BadContent(t))
        {
            // Once released, keep the last safe text on screen; the
            // final gate/fallback replaces it. Never emit the bad part.
            _blocked = true;
            return _released ? _lastSafe : null;
        }
        if (!_released)
        {
            // Buffer/check before first display: wait for a real
            // sentence head so split chunks ("Sor" + "ry, I can" +
            // "not") and split tool JSON can never leak.
            bool sentenceHead = t.Length >= 15 &&
                (t.Contains(". ") || t.Contains("! ") || t.Contains("? ") ||
                 t.Contains('\n'));
            if (t.Length < 40 && !sentenceHead) return null;
            if (MaybeBadPrefix(t[..Math.Min(t.Length, 12)])) return null;
            _released = true;
        }
        _lastSafe = accumulated ?? "";
        return _lastSafe;
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }

        var g1 = new StreamGate();
        C("stream-tooljson-held",
            g1.Feed("{\"tool\":\"open_url\",\"args\":{\"url\":\"https://x.example\"}}") == null);
        var g2 = new StreamGate();
        C("stream-url-held", g2.Feed("https://example.com") == null &&
            g2.Feed("https://example.com/gold") == null);
        var g3 = new StreamGate();
        bool refusalHeld = g3.Feed("Sor") == null &&
            g3.Feed("Sorry, I can") == null &&
            g3.Feed("Sorry, I cannot provide that information today.") == null;
        C("stream-refusal-held", refusalHeld);
        var g4 = new StreamGate();
        string good = "DNS turns website names into IP addresses, Sir. " +
                      "It works like a phone book for the internet.";
        C("stream-good-released", g4.Feed(good[..20]) == null &&
            g4.Feed(good) == good);
        var g5 = new StreamGate();
        string first = g5.Feed(good) ?? "";
        string? after = g5.Feed(good +
            " {\"tool\":\"open_url\",\"args\":{\"url\":\"https://evil.example\"}}");
        C("stream-late-tooljson-stopped",
            first == good && after == good);
        var g6 = new StreamGate();
        C("stream-secret-held",
            g6.Feed("Your password is hunter2x and that is the answer here ok.") == null);
        return f;
    }
}

// ---- Wheel-event de-duplication ----
// The same PointerWheelChanged event was handled by up to four
// handledEventsToo handlers (chat panel, scroll viewer, scene root,
// window root), so one wheel notch scrolled ~4x. The gate accepts
// each physical wheel event once (same timestamp+delta+position =
// same event re-delivered to another handler).
public sealed class WheelGate
{
    ulong _stamp;
    int _delta;
    int _x, _y;
    bool _seen;

    public bool TryAccept(ulong timestamp, int delta, double x, double y)
    {
        int rx = (int)Math.Round(x), ry = (int)Math.Round(y);
        if (_seen && timestamp == _stamp && delta == _delta &&
            rx == _x && ry == _y)
            return false;
        _seen = true; _stamp = timestamp; _delta = delta; _x = rx; _y = ry;
        return true;
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        var g = new WheelGate();
        bool once = g.TryAccept(1000, -120, 1500, 400) &&
            !g.TryAccept(1000, -120, 1500, 400) &&
            !g.TryAccept(1000, -120, 1500, 400) &&
            !g.TryAccept(1000, -120, 1500, 400);
        bool nextOk = g.TryAccept(2000, -120, 1500, 400) &&
            g.TryAccept(2000, 120, 1500, 400);
        if (!once || !nextOk) f.Add("wheel-gate-once");
        return f;
    }
}

// ---- Authenticode verification (WinVerifyTrust) ----
// Used before running a downloaded installer (Ollama). Verifies the
// embedded signature over the file bytes + certificate chain, then
// checks the signer subject. A tampered/unsigned/wrong-signer file
// is refused, never run.
public static class AuthenticodeVerifier
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WinTrustFileInfo
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int WinVerifyTrust(IntPtr hwnd, ref Guid actionId,
        ref WinTrustData data);

    static readonly Guid GenericVerifyV2 =
        new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

    public static bool SignerMatches(string? subject, string expected) =>
        !string.IsNullOrEmpty(subject) &&
        subject.Contains(expected, StringComparison.OrdinalIgnoreCase);

    // True only when WinVerifyTrust passes AND the signer subject
    // contains expectedSigner (e.g. "Ollama").
    public static bool Verify(string path, string expectedSigner,
        out string detail)
    {
        detail = "";
        if (!File.Exists(path)) { detail = "file missing"; return false; }
        IntPtr pathPtr = Marshal.StringToCoTaskMemUni(Path.GetFullPath(path));
        var fileInfo = new WinTrustFileInfo
        {
            cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
            pcwszFilePath = pathPtr,
        };
        IntPtr filePtr = Marshal.AllocCoTaskMem(
            Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(fileInfo, filePtr, false);
            var data = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2,          // WTD_UI_NONE
                fdwRevocationChecks = 0, // WTD_REVOKE_NONE (offline-safe;
                                         // chain+signature still checked)
                dwUnionChoice = 1,       // WTD_CHOICE_FILE
                pFile = filePtr,
                dwStateAction = 1,       // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x1000,    // WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            Guid action = GenericVerifyV2;
            int hr = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            data.dwStateAction = 2;      // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            if (hr != 0)
            {
                detail = $"signature check failed (0x{hr:X8})";
                return false;
            }
        }
        catch (Exception ex)
        {
            detail = "signature check error: " + ex.GetType().Name;
            return false;
        }
        finally
        {
            Marshal.FreeCoTaskMem(filePtr);
            Marshal.FreeCoTaskMem(pathPtr);
        }
        try
        {
#pragma warning disable SYSLIB0057 // Authenticode signer of signed file
            using var cert = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            if (!SignerMatches(cert.Subject, expectedSigner))
            {
                detail = "signer is not " + expectedSigner;
                return false;
            }
            detail = "signed by " + cert.Subject;
            return true;
        }
        catch
        {
            detail = "no signer certificate";
            return false;
        }
    }

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        C("authenticode-signer-match",
            SignerMatches("CN=Ollama Inc., O=Ollama Inc.", "Ollama") &&
            !SignerMatches("CN=Evil Corp", "Ollama") &&
            !SignerMatches(null, "Ollama"));
        string tmp = Path.Combine(Path.GetTempPath(),
            "jarvis-unsigned-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            File.WriteAllBytes(tmp, new byte[] { 0x4D, 0x5A, 1, 2, 3, 4 });
            C("authenticode-unsigned-refused",
                !Verify(tmp, "Ollama", out _));
            C("authenticode-missing-refused",
                !Verify(tmp + ".missing", "Ollama", out _));
        }
        finally { try { File.Delete(tmp); } catch { } }
        return f;
    }
}

// Aggregated v5.4 selftest entry (Program.cs Check "audit-v540").
public static class AuditV54
{
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        f.AddRange(StreamGate.SelfTest());
        f.AddRange(WheelGate.SelfTest());
        f.AddRange(AuthenticodeVerifier.SelfTest());
        return f;
    }
}
