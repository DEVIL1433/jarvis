using System.Text.RegularExpressions;

namespace Jarvis.App;

// v5.3.0 full-audit helpers: user-visible errors are friendly and
// secret/path/tool-JSON free; raw exception text only goes to the
// (already redacted) local log.
public static class FriendlyError
{
    public static string Safe(Exception? ex, string fallback = "something went wrong, Sir. Try again.")
    {
        if (ex == null) return fallback;
        string m = SecretRedactor.Redact(ex.Message ?? "");
        // Never leak tool JSON, stack-ish text, local paths or URLs with query.
        if (m.Contains("{\"tool\"") || m.Contains("Tool failed") ||
            m.Contains(" at Jarvis.") || m.Length == 0)
            return fallback;
        m = Regex.Replace(m, @"[A-Za-z]:\\[^\s'\""]+", "(local file)");
        m = Regex.Replace(m, @"https?://\S+", "(link)");
        m = Regex.Replace(m, @"\s+", " ").Trim();
        if (m.Length > 160) m = m[..160] + "…";
        return m.Length == 0 ? fallback : m;
    }
    public static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    public static float Finite(float v, float fallback = 0f) =>
        IsFinite(v) ? v : fallback;
    public static double Finite(double v, double fallback = 0) =>
        double.IsNaN(v) || double.IsInfinity(v) ? fallback : v;

    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        C("friendly-tooljson", Safe(new Exception("{\"tool\":\"open_url\"}")) ==
            "something went wrong, Sir. Try again.");
        C("friendly-secret", !Safe(new Exception("api_key=sk-abcdefghijklmnopqrstuv"))
            .Contains("sk-abc"));
        C("friendly-path", !Safe(new Exception(@"failed C:\Users\devil\secret.txt"))
            .Contains("devil"));
        C("friendly-null", Safe(null).Contains("Sir"));
        C("finite-nan", Finite(float.NaN) == 0f && Finite(double.PositiveInfinity) == 0);
        return f;
    }
}
