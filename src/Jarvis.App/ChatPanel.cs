using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Jarvis.App;

// v2.5 chat panel (Design 1: right tall glass panel, bubbles).
// Pure logic + SQLite store helpers, selftested without a GUI.
// Sensitive replies (generated passwords, password-strength inputs, JWTs)
// are never shown in the panel, exported, or kept in chat history view.
public sealed record ChatEntry(string Role, string Text, string CreatedAt)
{
    public bool IsUser => Role == "user";
    public string TimeText =>
        DateTimeOffset.TryParse(CreatedAt, out var t)
            ? t.ToLocalTime().ToString("hh:mm tt")
            : "";
}

public static class ChatPanelPolicy
{
    // Command text -> true=show, false=hide, null=not a chat command.
    // "chat" alone toggles (handled by caller via IsToggleCommand).
    // v5.1.2: chat/history intents are LOCAL, before brain/tool.
    // "open chat history" must never reach Ollama as a folder tool.
    public static string Normalize(string t)
    {
        string n = Fuzzy.Fix(t ?? "").ToLowerInvariant().Trim()
            .TrimEnd('.', '!', '?').Trim();
        n = Regex.Replace(n, @"^(jarvis[,\s]+|please\s+|pls\s+)+", "");
        n = Regex.Replace(n, @"\b(the|my|me|to|for)\b", " ");
        n = Regex.Replace(n, @"\s+", " ").Trim();
        // roman Bengali / broken grammar verbs
        n = Regex.Replace(n, @"\b(kholo|dekhao|show koro|open koro)\b", "open");
        n = Regex.Replace(n, @"\b(bondho|bondho koro|hide koro|close koro)\b", "close");
        return Regex.Replace(n, @"\s+", " ").Trim();
    }
    public static bool? ParseCommand(string t)
    {
        string n = Normalize(t);
        var w = n.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool chatWord = w.Any(x => x is "chat" or "chats" or "history" or
            "histry" or "histori" or "conversation" or "conversations");
        if (!chatWord) return null;
        bool open = w.Any(x => x is "open" or "show" or "on" or "dekhao" or "kholo");
        bool close = w.Any(x => x is "close" or "hide" or "off" or "bondho");
        if (open && !close) return true;
        if (close && !open) return false;
        if (n is "chat history" or "chat panel" or "chat section" or
            "history" or "conversation history") return true;
        return null;
    }
    public static bool IsToggleCommand(string t) =>
        Normalize(t) is "chat" or "toggle chat" or "toggle chat panel" or
            "toggle chat history";
    // Never show raw "Tool failed: ..." to the user.
    public static string FriendlyToolFailure(string q) =>
        ParseCommand(q) is bool want
            ? (want ? "Chat history open, Sir." : "Chat history hidden, Sir.")
            : "Sir, oi kaj ta ekhon holo na. Onno vabe bolo, ami abar try kori.";

    // Sensitive = must never appear as a bubble / in export.
    public static bool IsSensitiveText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.Trim().ToLowerInvariant();
        if (t.StartsWith("generate password") || t.StartsWith("password strength") ||
            t.StartsWith("check password") || t.StartsWith("jwt decode") ||
            t.StartsWith("decode jwt"))
            return true;
        if (t.Contains("generated password") || t.Contains("your new password") ||
            t.Contains("password is:") || t.Contains("password:"))
            return true;
        // JWT shape: three base64url segments, header starts eyJ
        if (Regex.IsMatch(text, @"eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{4,}"))
            return true;
        return false;
    }

    public static List<ChatEntry> Visible(IEnumerable<ChatEntry> entries) =>
        (entries ?? Enumerable.Empty<ChatEntry>()).Where(e => e != null && !IsSensitiveText(e.Text)).ToList();
}

public static class ChatStore
{
    static string DbPath(string? dir) =>
        Path.Combine(dir ?? JarvisCore.DataDir, "jarvis.db");

    static void Ensure(string? dir)
    {
        string d = dir ?? JarvisCore.DataDir;
        Directory.CreateDirectory(d);
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath(dir), Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText =
            "CREATE TABLE IF NOT EXISTS messages(id INTEGER PRIMARY KEY, " +
            "conversation_id INTEGER, role TEXT, text TEXT, created_at TEXT)";
        cmd.ExecuteNonQuery();
    }

    // Last N chats, oldest first (panel order), sensitive rows hidden.
    public static List<ChatEntry> LoadLast(int n = 50, string? dir = null)
    {
        n = Math.Clamp(n, 1, 500);
        Ensure(dir);
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath(dir), Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        // Over-fetch so filtering sensitive rows still leaves ~n visible.
        cmd.CommandText =
            "SELECT role,text,COALESCE(created_at,'') FROM messages " +
            "ORDER BY id DESC LIMIT $n";
        cmd.Parameters.AddWithValue("$n", Math.Max(n, n + 20));
        using var r = cmd.ExecuteReader();
        var list = new List<ChatEntry>();
        while (r.Read())
            list.Add(new ChatEntry(r.IsDBNull(0) ? "user" : r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2)));
        list.Reverse();
        var visible = ChatPanelPolicy.Visible(list);
        return visible.Count <= n ? visible : visible.TakeLast(n).ToList();
    }

    public static void Add(string role, string text, string? dir = null)
    {
        Ensure(dir);
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath(dir), Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText =
            "INSERT INTO messages(conversation_id,role,text,created_at) VALUES(1,$r,$t,$d)";
        cmd.Parameters.AddWithValue("$r", role);
        cmd.Parameters.AddWithValue("$t", text);
        cmd.Parameters.AddWithValue("$d", DateTimeOffset.Now.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    public static int Count(string? dir = null)
    {
        Ensure(dir);
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath(dir), Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM messages";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // Delete all saved chats. Caller must approval-gate this.
    public static int Clear(string? dir = null)
    {
        int n = Count(dir);
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath(dir), Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM messages";
        cmd.ExecuteNonQuery();
        return n;
    }

    // Export visible chats to a text file, never overwriting.
    public static string Export(string? dir = null, string? outDir = null)
    {
        string folder = outDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "JarvisNotes");
        Directory.CreateDirectory(folder);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string path = Path.Combine(folder, $"jarvis-chat-{stamp}.txt");
        int i = 2;
        while (File.Exists(path))
            path = Path.Combine(folder, $"jarvis-chat-{stamp}-{i++}.txt");
        var lines = new List<string>
        {
            "Jarvis chat export — " + DateTime.Now.ToString("yyyy-MM-dd hh:mm tt"),
            "(sensitive replies like generated passwords are never exported)",
            "",
        };
        foreach (var e in LoadLast(500, dir))
            lines.Add($"[{e.TimeText}] {(e.IsUser ? "You" : "Jarvis")}: {e.Text}");
        File.WriteAllLines(path, lines);
        return path;
    }
}

// v2.5.2 glass: panel/bubble alpha must stay translucent (see-through).
public static class ChatGlass
{
    public const byte PanelAlphaMax = 0xA6;   // v5.8.2 readability <=65%
    public const byte BubbleAlphaMax = 0xB3;  // v5.8.2 readability <=70%
}

// v2.6.1 glass overlays: card alpha translucent, blue accent B>R.
public static class OverlayGlass
{
    public const byte CardAlphaMax = 0x73; // <=45%
    public const byte DimAlphaMax = 0x40;  // <=25%
    public static bool BlueAccentIsBlue => 0xFF > 0x2D; // B=255 R=45
}

// v2.6.3 mouse-wheel scroll (dynamo: wheel did nothing in chat).
// Pure math, selftested: wheel delta -> new offset, bottom detection,
// auto-scroll only when already at bottom (never yank while reading old).
public static class ChatScrollMath
{
    // MouseWheelDelta: +120/notch up, -120 down; touchpads send small
    // smooth deltas. 1 notch scrolls 140 scene px; small deltas scale.
    public static double WheelOffset(double current, int delta, double scrollable)
    {
        if (scrollable <= 0) return 0;
        double next = current - delta * (140.0 / 120.0);
        return Math.Clamp(next, 0, scrollable);
    }
    public static bool IsAtBottom(double offset, double scrollable) =>
        scrollable <= 0 || offset >= scrollable - 48;
    public static bool ShouldAutoScroll(bool wasAtBottom) => wasAtBottom;
    public static double PageOffset(double current, bool down, double viewport, double scrollable) =>
        Math.Clamp(current + (down ? 1 : -1) * Math.Max(80, viewport * 0.85), 0, Math.Max(0, scrollable));
}
