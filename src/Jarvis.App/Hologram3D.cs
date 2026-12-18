using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Windows.UI;

namespace Jarvis.App;

// v3.0 Professional 3D engine (see renderer note below). Win2D GPU canvas
// (Direct2D/Direct3D-backed) with a custom 3D pipeline — perspective
// projection, backface culling, painter depth sort, per-face
// diffuse + specular + fresnel-rim shading, scanlines, glow,
// shadow blob + floor reflection. Not raw Direct3D11/HLSL: compositing
// a separate D3D11 swapchain over the accepted exact-base Win2D scene
// is not practical in this app structure; objects are solid shaded
// meshes, not photoreal.

public sealed class HologramSettings
{
    public string Quality { get; set; } = "High"; // Low | Medium | High
    public bool AutoRotate { get; set; } = true;
    public bool WebModels { get; set; } = true; // v2.8 web model library
    public string Mode { get; set; } = "hologram"; // v3.0 hologram | realistic
    string _dir = JarvisCore.DataDir;
    public HologramSettings() { }
    public HologramSettings(string? dir) => _dir = dir ?? JarvisCore.DataDir;
    string FilePath => Path.Combine(_dir, "hologram-settings.json");
    public static HologramSettings Load(string? dir = null)
    {
        var s = new HologramSettings(dir);
        try
        {
            if (File.Exists(s.FilePath))
            {
                var loaded = JsonSerializer.Deserialize<HologramSettings>(File.ReadAllText(s.FilePath));
                if (loaded != null) { loaded._dir = s._dir; return loaded; }
            }
        }
        catch { }
        return s;
    }
    public void Save()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
    }
}

public enum HoloMode { Hologram, Realistic }

public sealed class HologramState
{
    public HoloMode Mode = HoloMode.Hologram;
    public float PanX, PanY;          // right-drag / pan commands (scene px)
    public float TargetY;             // camera target offset (zoom wheels)
    public float Spin360;             // remaining radians of rotate-360
    public bool InfoVisible = true;
    public string ViewName = "orbit";
    public Mesh? Mesh;
    public string Name = "";
    public bool Active => Mesh != null;
    public float Build;              // 0..1 particle build-in
    public float RotY = -0.55f, RotX = 0.18f;
    public float ScaleFactor = 1f;
    public Color? Tint;
    public string TintName = "";
    public bool Wireframe;
    public float Explode, ExplodeTarget;
    public bool AutoRotate = true;
    public bool SpinPaused;
    public bool SuppressLabel; // reply strip showing: hide object label
    // v3.2 adaptive LOD motion state
    public bool Dragging;
    public float StillTime = 1f;
    float _lastRotY, _lastRotX, _lastScale = 1f;
    public bool Moving => Dragging || Spin360 > 0 || Build < 0.98f ||
        Math.Abs(ExplodeTarget - Explode) > 0.01f || StillTime < 0.35f;

    public void Show(Mesh mesh, string name)
    {
        Mesh = mesh; Name = name; Build = 0; StillTime = 0;
        mesh.PrebuildLodsAsync();
        // v3.1: real car GLB length runs along Z -> 3/4 front view,
        // not the flat side wagon view the user rejected.
        bool lengthZ = mesh.Dimensions.Z > mesh.Dimensions.X * 1.25f;
        RotY = lengthZ ? -0.82f : -0.55f; RotX = lengthZ ? 0.24f : 0.18f;
        Explode = ExplodeTarget = 0;
        Wireframe = false; SpinPaused = false;
        PanX = 0; PanY = 0; TargetY = 0; Spin360 = 0; ViewName = "orbit";
        Tint = null; TintName = ""; ScaleFactor = 1f;
    }
    public void Clear() { Mesh = null; Name = ""; Build = 0; Tint = null; TintName = ""; }
    public void ResetCamera()
    {
        bool lengthZ = Mesh != null &&
            Mesh.Dimensions.Z > Mesh.Dimensions.X * 1.25f;
        RotY = lengthZ ? -0.82f : -0.55f; RotX = lengthZ ? 0.24f : 0.18f;
        ScaleFactor = 1f;
        PanX = 0; PanY = 0; TargetY = 0; Spin360 = 0;
        ViewName = "orbit"; SpinPaused = false;
    }
    public void SetView(string view)
    {
        ViewName = view; SpinPaused = true; Spin360 = 0;
        (RotY, RotX) = view switch
        {
            "front" => (0f, 0.05f), "back" => (MathF.PI, 0.05f),
            "left" => (-MathF.PI / 2, 0.05f), "right" => (MathF.PI / 2, 0.05f),
            "top" => (0f, 1.25f), "bottom" => (0f, -1.25f),
            _ => (RotY, RotX),
        };
    }
    public void Update(float dt)
    {
        if (!Active) return;
        float moved = Math.Abs(RotY - _lastRotY) + Math.Abs(RotX - _lastRotX)
                    + Math.Abs(ScaleFactor - _lastScale);
        StillTime = (moved > 0.0004f || Dragging) ? 0 : StillTime + dt;
        _lastRotY = RotY; _lastRotX = RotX; _lastScale = ScaleFactor;
        Build = Math.Min(1f, Build + dt / 1.7f);
        if (Spin360 > 0)
        {
            float step = Math.Min(Spin360, dt * 1.9f);
            RotY += step; Spin360 -= step;
        }
        else if (AutoRotate && !SpinPaused && Build > 0.4f) RotY += dt * 0.55f;
        Explode += Math.Clamp(ExplodeTarget - Explode, -dt * 1.6f, dt * 1.6f);
    }
}

public static class HologramCommands
{
    static readonly Dictionary<string, string> Aliases = new()
    {
        ["motorbike"] = "bike", ["motorcycle"] = "bike", ["bicycle"] = "bike",
        ["airplane"] = "plane", ["aeroplane"] = "plane", ["aircraft"] = "plane",
        ["mobile"] = "phone", ["smartphone"] = "phone", ["cellphone"] = "phone",
        ["globe"] = "earth", ["planet"] = "earth", ["world"] = "earth",
        ["home"] = "house", ["building"] = "house", ["mug"] = "cup", ["coffee"] = "cup",
        ["note"] = "music note", ["music"] = "music note", ["song"] = "music note",
        ["taj"] = "taj mahal", ["dna helix"] = "dna", ["helix"] = "dna",
        ["box"] = "cube", ["donut"] = "torus", ["doughnut"] = "torus",
        ["spaceship"] = "rocket", ["space ship"] = "rocket", ["vehicle"] = "car",
        ["boat"] = "ship", ["chopper"] = "helicopter", ["lorry"] = "truck",
        ["spectacles"] = "glasses", ["soccer ball"] = "football", ["ball"] = "football",
        ["couch"] = "sofa", ["railway"] = "train", ["photo camera"] = "camera",
    };
    public static readonly Dictionary<string, Color> Colors = new()
    {
        ["red"] = Color.FromArgb(255, 225, 45, 40), ["blue"] = Color.FromArgb(255, 45, 110, 235),
        ["gold"] = Color.FromArgb(255, 240, 185, 60), ["golden"] = Color.FromArgb(255, 240, 185, 60),
        ["green"] = Color.FromArgb(255, 55, 190, 90), ["purple"] = Color.FromArgb(255, 150, 80, 225),
        ["cyan"] = Color.FromArgb(255, 60, 210, 235), ["white"] = Color.FromArgb(255, 245, 245, 245),
        ["orange"] = Color.FromArgb(255, 255, 138, 31), ["pink"] = Color.FromArgb(255, 245, 120, 175),
        ["black"] = Color.FromArgb(255, 35, 35, 42), ["silver"] = Color.FromArgb(255, 195, 200, 208),
        ["yellow"] = Color.FromArgb(255, 250, 215, 60),
    };

    static string Clean(string q) =>
        Regex.Replace(q.ToLowerInvariant().Trim(), @"[.!?,]+$", "").Trim();


    static readonly HashSet<string> ShowVerbs = new()
    {
        "show", "create", "make", "build", "display", "draw", "hologram",
        "dekhao", "dakhao", "kholo", "chalao",
    };
    // Filler ignored around the object. NOTE: lock/look/like are within
    // edit-distance 1 of clock/book/bike, so they must be excluded
    // BEFORE any fuzzy object match.
    static readonly HashSet<string> Filler = new()
    {
        "a", "an", "the", "me", "please", "sir", "jarvis", "lock", "look",
        "like", "looks", "looking", "mujhe", "mujko", "ek", "ekta", "ta",
        "ti", "karo", "kor", "dao", "ekhon", "to", "for", "of", "with",
        "and", "in", "on", "at", "is", "it", "this", "that",
    };

    // First known object (50 library + aliases) anywhere in the tokens.
    // Exact / alias / multi-word first at each position, then a unique
    // edit-distance-1 fuzzy token (care->car in show context, rokcet).
    static (string key, int index)? FindObject(string[] tokens)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            string tok = tokens[i];
            if (Filler.Contains(tok) || ShowVerbs.Contains(tok)) continue;
            if (i + 1 < tokens.Length)
            {
                string two = tok + " " + tokens[i + 1];
                if (MeshLibrary.Builders.ContainsKey(two)) return (two, i);
                if (Aliases.TryGetValue(two, out var a2)) return (a2, i);
            }
            if (MeshLibrary.Builders.ContainsKey(tok)) return (tok, i);
            if (Aliases.TryGetValue(tok, out var a1)) return (a1, i);
            if (tok == "care") return ("car", i); // voice mishear
            string sing = tok.EndsWith("s") && tok.Length > 3 ? tok[..^1] : tok;
            if (sing != tok && MeshLibrary.Builders.ContainsKey(sing))
                return (sing, i);
            if (tok.Length >= 4 && !Colors.ContainsKey(tok))
            {
                string? best = null; bool tie = false;
                foreach (string name in MeshLibrary.Builders.Keys
                             .Concat(Aliases.Keys).Where(k => !k.Contains(' ')))
                {
                    if (Math.Abs(name.Length - tok.Length) > 1) continue;
                    if (Fuzzy.Levenshtein(tok, name) <= 1)
                    {
                        string key = Aliases.TryGetValue(name, out var av) ? av : name;
                        if (best != null && best != key) tie = true;
                        best = key;
                    }
                }
                if (best != null && !tie) return (best, i);
            }
        }
        return null;
    }

    // v2.8: unknown show-object candidate ('show a bmw lock like' ->
    // 'bmw'), or null when known / not a show command. MainWindow uses
    // this to search the web model library before giving up.
    public static string? UnknownCandidate(string q)
    {
        string t = Clean(Fuzzy.Fix(q.Trim()));
        string[] tokens = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!tokens.Any(tok => ShowVerbs.Contains(tok))) return null;
        if (FindObject(tokens) != null) return null;
        var rest = tokens.Where(tok => !ShowVerbs.Contains(tok) &&
            !Filler.Contains(tok) && !Colors.ContainsKey(tok) &&
            tok is not ("bigger" or "smaller" or "big" or "small" or
                        "large" or "wireframe" or "solid")).ToList();
        string candidate = string.Join(" ", rest.Take(3)).Trim();
        var notObject = new HashSet<string>
        {
            "weather", "news", "time", "date", "settings", "chat", "core",
            "downloads", "desktop", "documents", "reminders", "notes",
            "tasks", "skills", "plugins", "memory", "agenda", "file",
            "folder", "note", "model", "models", "objects", "it", "me",
        };
        return candidate.Length is > 0 and <= 40 &&
               !rest.Any(tok => notObject.Contains(tok)) ? candidate : null;
    }

    // Returns reply text if this was a hologram command, else null.
    public static string? TryHandle(string q, HologramState holo, ModelStore models)
    {
        string raw = Fuzzy.Fix(q.Trim());
        string t = Clean(raw);

        var import = Regex.Match(raw, @"^import model\s+(.+)$", RegexOptions.IgnoreCase);
        if (import.Success)
        {
            var (ok, msg, saved) = models.Import(import.Groups[1].Value);
            if (!ok || saved == null) return msg;
            try
            {
                var mesh = GltfLoader.LoadCached(saved);
                holo.Show(mesh, mesh.Name);
                return msg + $" Showing {mesh.Name} hologram ({mesh.TriangleCount} triangles), Sir.";
            }
            catch (Exception ex) { return msg + " But I could not load it: " + ex.Message; }
        }
        var showModel = Regex.Match(t, @"^(?:show|load|open) model\s+(.+)$");
        if (showModel.Success)
        {
            string? path = models.Find(showModel.Groups[1].Value);
            if (path == null)
                return $"No model '{showModel.Groups[1].Value}' in hologram models, Sir. Say 'list models'.";
            try
            {
                var mesh = GltfLoader.LoadCached(path);
                holo.Show(mesh, mesh.Name);
                return $"Showing model {mesh.Name} hologram, Sir.";
            }
            catch (Exception ex) { return "Could not load model, Sir: " + ex.Message; }
        }
        if (t is "list models" or "models" or "hologram models")
            return "Hologram models: " + string.Join(", ", models.List()) +
                   ". Say 'show model sample-rocket' or 'import model <path>', Sir.";
        if (t is "list objects" or "objects" or "hologram list" or "what objects" or "object list")
        {
            var downloaded = models.LibraryNames();
            return "Hologram library, Sir: " + string.Join(", ", MeshLibrary.Names) +
                   (downloaded.Length > 0
                       ? ". Downloaded web models: " + string.Join(", ", downloaded)
                       : "") +
                   ". Say 'show me a car', or any other thing and I search the web for a free model.";
        }
        // ---- v3.0 professional engine commands ----
        if (t is "realistic mode" or "realistic" or "real mode" or "studio mode")
        { holo.Mode = HoloMode.Realistic;
          return "Realistic mode, Sir — solid materials, studio light. Say 'hologram mode' to switch back."; }
        if (t is "hologram mode" or "holo mode" or "holographic mode")
        { holo.Mode = HoloMode.Hologram;
          return "Hologram mode, Sir — cyan glow, scan beam, particles."; }
        var viewM = Regex.Match(t, @"^(?:show )?(front|back|left|right|top|bottom)(?: view| side)?$");
        if (viewM.Success && (t.Contains("view") || t.Contains("side") || t.StartsWith("show ")))
        {
            if (holo.Mesh == null) return "No model shown yet, Sir. Say 'show me a car' first.";
            holo.SetView(viewM.Groups[1].Value);
            return $"{char.ToUpper(viewM.Groups[1].Value[0])}{viewM.Groups[1].Value[1..]} view, Sir.";
        }
        if (t is "reset camera" or "reset view" or "reset model")
        { holo.ResetCamera(); return "Camera reset, Sir."; }
        if (t is "rotate 360" or "rotate model 360" or "full rotate" or "spin 360" or "rotate full")
        {
            if (holo.Mesh == null) return "No model shown yet, Sir.";
            holo.Spin360 = MathF.Tau; holo.SpinPaused = false;
            return "Rotating 360 degrees, Sir.";
        }
        if (t is "rotate model" or "rotate" or "spin model" or "start rotating")
        { holo.SpinPaused = false; return "Rotating, Sir. Say 'stop rotating' to hold."; }
        if (t is "zoom wheels" or "zoom into wheels" or "zoom wheel" or "show wheels" or "wheels")
        {
            if (holo.Mesh == null) return "No model shown yet, Sir.";
            holo.TargetY = 0.55f; holo.ScaleFactor = Math.Min(1.8f, holo.ScaleFactor * 1.45f);
            holo.SpinPaused = true;
            return "Zoomed into the wheels, Sir. Say 'reset camera' to go back.";
        }
        if (t is "zoom in" or "zoom")
        { holo.ScaleFactor = Math.Min(1.8f, holo.ScaleFactor * 1.25f); return "Zoomed in, Sir."; }
        if (t is "zoom out")
        { holo.ScaleFactor = Math.Max(0.45f, holo.ScaleFactor * 0.8f); return "Zoomed out, Sir."; }
        var panM = Regex.Match(t, @"^pan (left|right|up|down)$");
        if (panM.Success)
        {
            switch (panM.Groups[1].Value)
            {
                case "left": holo.PanX -= 90; break;
                case "right": holo.PanX += 90; break;
                case "up": holo.PanY -= 70; break;
                default: holo.PanY += 70; break;
            }
            return $"Panned {panM.Groups[1].Value}, Sir.";
        }
        if (t is "model info" or "info panel" or "show info" or "material inspection"
              or "inspect material" or "materials" or "model details")
        {
            if (holo.Mesh == null) return "No model shown yet, Sir.";
            holo.InfoVisible = true;
            return holo.Mesh.InfoText().Replace("\n", " · ") + ", Sir.";
        }
        if (t is "hide info" or "close info")
        { holo.InfoVisible = false; return "Info panel hidden, Sir."; }
        var colourM = Regex.Match(t,
            @"^(?:change )?(?:colour|color) (?:to |is )?([a-z]+)$|^(?:make it|paint it) ([a-z]+)$");
        if (colourM.Success && holo.Mesh != null)
        {
            string cname = colourM.Groups[1].Success ? colourM.Groups[1].Value
                                                      : colourM.Groups[2].Value;
            if (Colors.TryGetValue(cname, out var col))
            {
                holo.Tint = col; holo.TintName = cname;
                return $"Colour changed to {cname}, Sir. Say 'original colour' to restore.";
            }
        }
        if (t is "core" or "back to core" or "close hologram" or "hide object" or "hide hologram" or "stop hologram")
        {
            if (!holo.Active) return null; // let brain/local answer
            holo.Clear();
            return "Returning to core, Sir.";
        }
        if (holo.Active)
        {
            if (t is "wireframe" or "wireframe on" or "show wireframe") { holo.Wireframe = true; return "Wireframe on, Sir."; }
            if (t is "solid" or "wireframe off" or "solid mode") { holo.Wireframe = false; return "Solid mode, Sir."; }
            if (t is "explode" or "explode view" or "parts") { holo.ExplodeTarget = 1; return "Exploded view, Sir. Say 'assemble' to rebuild."; }
            if (t is "assemble" or "rebuild" or "together") { holo.ExplodeTarget = 0; return "Assembled, Sir."; }
            if (t is "bigger" or "make it bigger" or "larger" or "zoom in")
            { holo.ScaleFactor = Math.Min(1.8f, holo.ScaleFactor * 1.25f); return "Bigger, Sir."; }
            if (t is "smaller" or "make it smaller" or "zoom out")
            { holo.ScaleFactor = Math.Max(0.45f, holo.ScaleFactor / 1.25f); return "Smaller, Sir."; }
            if (t is "rotate left" or "turn left") { holo.RotY -= 0.7f; holo.SpinPaused = true; return "Rotated left, Sir."; }
            if (t is "rotate right" or "turn right") { holo.RotY += 0.7f; holo.SpinPaused = true; return "Rotated right, Sir."; }
            if (t is "stop rotating" or "stop rotation" or "stop spin") { holo.SpinPaused = true; return "Rotation stopped, Sir."; }
            if (t is "rotate" or "spin" or "start rotating" or "auto rotate") { holo.SpinPaused = false; holo.AutoRotate = true; return "Rotating, Sir."; }
            var color = Regex.Match(t, @"^(?:make it|color it|colour it|paint it|change color to|change colour to)\s+(\w+)$");
            if (color.Success && Colors.TryGetValue(color.Groups[1].Value, out var col))
            {
                holo.Tint = col; holo.TintName = color.Groups[1].Value;
                return $"Made it {holo.TintName}, Sir.";
            }
            if (t is "original color" or "original colour" or "reset color" or "reset colour")
            { holo.Tint = null; holo.TintName = ""; return "Original colours, Sir."; }
        }

        // v2.7.1 hologram understanding (the user photos): find a known
        // object ANYWHERE in the sentence, ignore filler. 'show a car
        // lock like' (look like) -> car; 'car' alone -> car; 'red car
        // bigger' -> red, bigger car. First object wins.
        string[] tokens = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool hasVerb = tokens.Any(tok => ShowVerbs.Contains(tok));
        var found = FindObject(tokens);
        if (found is { } f)
        {
            bool onlyModifiers = tokens.All(tok =>
                ShowVerbs.Contains(tok) || Filler.Contains(tok) ||
                Colors.ContainsKey(tok) || tok is "bigger" or "smaller" or
                "large" or "big" or "small" ||
                MeshLibrary.Builders.ContainsKey(tok) || Aliases.ContainsKey(tok) ||
                MeshLibrary.Builders.Keys.Any(k => k.Split(' ').Contains(tok)) ||
                tok == "care");
            // Gate: a show verb, a lone object word, or a short
            // object+modifier phrase. A normal sentence that merely
            // mentions a car stays chat.
            if (hasVerb || tokens.Length == 1 ||
                (tokens.Length <= 5 && onlyModifiers))
            {
                holo.Show(MeshLibrary.Build(f.key), f.key);
                string? colorName = tokens.FirstOrDefault(tok => Colors.ContainsKey(tok));
                if (colorName != null)
                { holo.Tint = Colors[colorName]; holo.TintName = colorName; }
                if (tokens.Contains("bigger") || tokens.Contains("big") || tokens.Contains("large"))
                    holo.ScaleFactor = Math.Min(1.8f, Math.Max(1.25f, holo.ScaleFactor * 1.25f));
                if (tokens.Contains("smaller") || tokens.Contains("small"))
                    holo.ScaleFactor = Math.Max(0.45f, Math.Min(0.8f, holo.ScaleFactor * 0.8f));
                string label = (colorName != null ? colorName + " " : "") + f.key;
                return $"Building {label} hologram, Sir. Say 'make it red', 'bigger', 'wireframe', or 'core'.";
            }
            return null;
        }
        // Unknown object: honest message, NO placeholder orb — the exact
        // core stays centre. Candidate = non-filler words after the verb.
        if (hasVerb)
        {
            var rest = tokens.Where(tok => !ShowVerbs.Contains(tok) &&
                !Filler.Contains(tok) && !Colors.ContainsKey(tok) &&
                tok is not ("bigger" or "smaller" or "big" or "small" or
                            "large" or "wireframe" or "solid")).ToList();
            string candidate = string.Join(" ", rest.Take(3)).Trim();
            var notObject = new HashSet<string>
            {
                "weather", "news", "time", "date", "settings", "chat", "core",
                "downloads", "desktop", "documents", "reminders", "notes",
                "tasks", "skills", "plugins", "memory", "agenda", "file",
                "folder", "note", "model", "models", "objects", "it", "me",
            };
            if (candidate.Length is > 0 and <= 40 &&
                !rest.Any(tok => notObject.Contains(tok)))
            {
                return $"'{candidate}' is not in my hologram library yet, Sir. " +
                       "Say 'list objects', or 'import model <path to .glb>'.";
            }
        }
        return null;
    }
}

public static class HologramRenderer
{
    static Color C(byte a, byte r, byte g, byte b) => JarvisTheme.Map(a, r, g, b);

    // v3.2 perf stats (benchmark/selftest + honest reporting)
    public static int LastFaces, LastRuns, LastDrawTris, LastSourceTris;
    public static bool LastMoving, LastCacheHit;
    static int _frame;

    struct Face
    {
        public Vector2 A, B, Cc;
        public float Depth;
        public Color Fill;
    }
    static Face[] _faces = new Face[65536];
    static Face[] _facesTmp = new Face[65536];
    static readonly int[] _radixCounts = new int[256];

    // static-frame model cache: camera still -> reuse bitmap, only
    // glow/rings/scan/label effects redraw (full-quality mesh, 60 FPS)
    static CanvasRenderTarget? _modelCache;
    static (Mesh? mesh, HoloMode mode, float rotY, float rotX, float scale,
            float panX, float panY, float targetY, Color? tint, bool wire,
            float explode, string quality, bool blue) _cacheKey;
    static bool _cacheValid;

    static CanvasDrawingSession? _brushDs;
    static CanvasRadialGradientBrush? _studioBrush, _glowBrush, _shadowBrush;
    static CanvasLinearGradientBrush? _beamBrush;
    static Microsoft.Graphics.Canvas.Text.CanvasTextFormat? _labelFmt;

    static void EnsureBrushes(CanvasDrawingSession ds)
    {
        if (_brushDs == ds && _glowBrush != null) return;
        _studioBrush?.Dispose(); _glowBrush?.Dispose();
        _shadowBrush?.Dispose(); _beamBrush?.Dispose();
        _brushDs = ds;
        _studioBrush = new CanvasRadialGradientBrush(ds,
            Color.FromArgb(120, 52, 64, 84), Color.FromArgb(0, 10, 14, 24));
        _glowBrush = new CanvasRadialGradientBrush(ds,
            C(70, 255, 140, 40), C(0, 255, 120, 30));
        _shadowBrush = new CanvasRadialGradientBrush(ds, C(150, 0, 0, 0), C(0, 0, 0, 0));
        _beamBrush = new CanvasLinearGradientBrush(ds, new[]
        {
            new CanvasGradientStop { Position = 0f, Color = C(0, 80, 220, 255) },
            new CanvasGradientStop { Position = 0.5f, Color = C(42, 80, 220, 255) },
            new CanvasGradientStop { Position = 1f, Color = C(0, 80, 220, 255) },
        });
    }

    public static void Draw(CanvasDrawingSession ds, HologramState holo, double time,
                            string quality, CanvasBitmap? dot)
    {
        if (holo.Mesh == null) return;
        _frame++;
        float cx = 970 + holo.PanX, cy = 452 + holo.PanY + holo.TargetY * 150f;
        bool realistic = holo.Mode == HoloMode.Realistic;
        bool moving = holo.Moving;
        int sourceTris = holo.Mesh.TriangleCount;
        int lodTarget = quality switch { "Low" => 9000, "Medium" => 16000, _ => 24000 };
        Mesh drawMesh = moving ? holo.Mesh.Lod(lodTarget)
                        : quality == "Low" ? holo.Mesh.Lod(24000)
                        : holo.Mesh;
        LastMoving = moving; LastSourceTris = sourceTris;
        LastDrawTris = drawMesh.TriangleCount; LastCacheHit = false;
        bool bigModel = sourceTris > 15000;
        // frame-skip expensive effects while a big model moves
        bool effectsFrame = !moving || !bigModel || (_frame & 1) == 0;
        ds.Antialiasing = CanvasAntialiasing.Antialiased;
        float scale = 218f * holo.ScaleFactor;
        float bob = (float)Math.Sin(time * 1.4) * 9f;
        float build = holo.Build;
        float solidAlpha = Math.Clamp((build - 0.35f) / 0.6f, 0, 1);
        solidAlpha = solidAlpha * solidAlpha * (3 - 2 * solidAlpha);
        EnsureBrushes(ds);

        if (realistic && _studioBrush != null)
        {
            _studioBrush.Center = new Vector2(cx, cy - 40);
            _studioBrush.RadiusX = 520; _studioBrush.RadiusY = 420;
            ds.FillEllipse(cx, cy - 40, 520, 420, _studioBrush);
        }
        if (_glowBrush != null)
        {
            _glowBrush.Center = new Vector2(cx, cy);
            _glowBrush.RadiusX = 430; _glowBrush.RadiusY = 360;
            ds.FillEllipse(cx, cy, 430, 360, _glowBrush);
        }
        if (_shadowBrush != null)
        {
            _shadowBrush.Center = new Vector2(cx, 792);
            _shadowBrush.RadiusX = 330 * holo.ScaleFactor; _shadowBrush.RadiusY = 52;
            ds.FillEllipse(cx, 792, 330 * holo.ScaleFactor, 52, _shadowBrush);
        }
        for (int i = 0; i < 2; i++)
        {
            float rx = (355 + i * 42) * holo.ScaleFactor, ry = rx * 0.30f;
            var old = ds.Transform;
            ds.Transform = Matrix3x2.CreateRotation(-0.22f + i * 0.35f + (float)(time * 0.03), new Vector2(cx, cy + bob)) * old;
            ds.DrawEllipse(cx, cy + bob, rx, ry, C((byte)(90 * Math.Max(solidAlpha, build)), 255, 190, 110), 1.8f);
            ds.Transform = old;
        }

        bool cacheable = !moving && build >= 0.98f && solidAlpha > 0.98f;
        if (cacheable)
        {
            var key = (drawMesh, holo.Mode, holo.RotY, holo.RotX, holo.ScaleFactor,
                       holo.PanX, holo.PanY, holo.TargetY, holo.Tint, holo.Wireframe,
                       holo.Explode, quality, JarvisTheme.Blue);
            if (!_cacheValid || _modelCache == null || !_cacheKey.Equals(key))
            {
                _modelCache?.Dispose();
                _modelCache = new CanvasRenderTarget(ds, 1920, 900, 96);
                using (var cds = _modelCache.CreateDrawingSession())
                {
                    cds.Clear(Color.FromArgb(0, 0, 0, 0));
                    cds.Antialiasing = CanvasAntialiasing.Antialiased;
                    if (quality == "High" && drawMesh.TriangleCount <= 14000)
                        DrawMesh(cds, holo, drawMesh, cx, 806 + holo.PanY, scale,
                                 realistic ? 0.22f : 0.16f, reflection: true, quality, moving: false);
                    DrawMesh(cds, holo, drawMesh, cx, cy, scale, 1f,
                             reflection: false, quality, moving: false);
                }
                _cacheKey = key; _cacheValid = true;
            }
            else LastCacheHit = true;
            ds.DrawImage(_modelCache, new Windows.Foundation.Rect(0, bob, 1920, 900),
                         _modelCache.Bounds, 1f);
        }
        else
        {
            _cacheValid = false;
            int reflCap = moving ? 9000 : 14000;
            if (quality == "High" && solidAlpha > 0.05f && drawMesh.TriangleCount <= reflCap)
                DrawMesh(ds, holo, drawMesh, cx, 806 + holo.PanY, scale,
                         solidAlpha * (realistic ? 0.22f : 0.16f), reflection: true, quality, moving);
            if (solidAlpha > 0.02f)
                DrawMesh(ds, holo, drawMesh, cx, cy + bob, scale, solidAlpha,
                         reflection: false, quality, moving);
        }
        if (!realistic && solidAlpha > 0.3f && quality != "Low" && effectsFrame)
        {
            float sweep = (float)((time * 0.35) % 1.0);
            float beamY = cy - 300 * holo.ScaleFactor + sweep * 600 * holo.ScaleFactor;
            if (_beamBrush != null)
            {
                _beamBrush.StartPoint = new Vector2(cx, beamY - 26);
                _beamBrush.EndPoint = new Vector2(cx, beamY + 26);
                ds.FillRectangle(cx - 340 * holo.ScaleFactor, beamY - 26,
                                 680 * holo.ScaleFactor, 52, _beamBrush);
            }
            ds.DrawLine(cx - 340 * holo.ScaleFactor, beamY,
                        cx + 340 * holo.ScaleFactor, beamY, C(150, 140, 235, 255), 1.6f);
        }
        if (build < 0.98f && dot != null)
            DrawBuildParticles(ds, holo, cx, cy + bob, scale, quality, dot, time);
        if (!realistic && quality != "Low" && solidAlpha > 0.3f && !holo.Wireframe && effectsFrame)
        {
            float half = 300 * holo.ScaleFactor;
            float step = bigModel && moving ? 16f : 7f;
            for (float y = cy - half; y < cy + half; y += step)
                ds.DrawLine(cx - half * 0.92f, y + bob, cx + half * 0.92f, y + bob, C(9, 140, 230, 255), 1.4f);
        }
        if (build > 0.5f && !holo.SuppressLabel)
        {
            _labelFmt ??= new Microsoft.Graphics.Canvas.Text.CanvasTextFormat
            {
                FontSize = 24, FontFamily = "Segoe UI Semilight",
                HorizontalAlignment = Microsoft.Graphics.Canvas.Text.CanvasHorizontalAlignment.Center,
            };
            string label = holo.Name.ToUpperInvariant() +
                (holo.TintName.Length > 0 ? " · " + holo.TintName.ToUpperInvariant() : "") +
                (holo.Wireframe ? " · WIREFRAME" : "") +
                (realistic ? " · REALISTIC" : " · HOLOGRAM");
            ds.DrawText(label, new Windows.Foundation.Rect(cx - 300, 704, 600, 34),
                        C((byte)(220 * solidAlpha), 255, 205, 150), _labelFmt);
        }
    }

    static void DrawBuildParticles(CanvasDrawingSession ds, HologramState holo, float cx, float cy,
                                   float scale, string quality, CanvasBitmap dot, double time)
    {
        var mesh = holo.Mesh!;
        int n = mesh.TriangleCount > 15000 ? 1600
              : quality == "High" ? 3000 : quality == "Medium" ? 1800 : 900;
        var pts = mesh.SamplePoints(n);
        float e = holo.Build;
        float ease = e * e * (3 - 2 * e);
        var rot = Matrix4x4.CreateRotationX(holo.RotX) * Matrix4x4.CreateRotationY(holo.RotY);
        using var batch = ds.CreateSpriteBatch(CanvasSpriteSortMode.None);
        for (int i = 0; i < Math.Min(n, pts.Length); i++)
        {
            float seed = (i * 2654435761u % 10000) / 10000f;
            float seed2 = (i * 40503u % 10000) / 10000f;
            float ang = seed * MathF.Tau, rad = 90 + seed2 * 210;
            var start = new Vector2(cx + rad * MathF.Cos(ang), cy + rad * 0.82f * MathF.Sin(ang));
            var v = Vector3.Transform(pts[i], rot);
            float persp = 1f / (1f - v.Z * 0.13f);
            var end = new Vector2(cx + v.X * scale * persp, cy - v.Y * scale * persp);
            var mid = (start + end) / 2;
            var rel = start + (end - start) * ease - mid;
            float swirl = (1 - ease) * 1.1f;
            float cs = MathF.Cos(swirl), sn = MathF.Sin(swirl);
            var p = mid + new Vector2(rel.X * cs - rel.Y * sn, rel.X * sn + rel.Y * cs);
            float alpha = 0.25f + 0.65f * ease;
            var tint = JarvisTheme.Blue
                ? (i % 7 == 0 ? new Vector4(0.8f, 0.97f, 1f, alpha)
                              : new Vector4(0.22f, 0.68f, 1f, alpha))
                : (i % 7 == 0 ? new Vector4(0.55f, 0.9f, 1f, alpha)
                              : new Vector4(1f, 0.62f, 0.22f, alpha));
            batch.Draw(dot, p, tint, new Vector2(2.1f, 2.1f), 0f,
                       new Vector2(0.75f, 0.75f), CanvasSpriteFlip.None);
        }
    }

    // PBR-approx vertex shading: smooth normals, metallic/roughness,
    // env gradient reflection, fresnel, AO, emissive, texture sampling.
    static (float r, float g, float b) ShadeVertex(MeshPart part, Color baseCol,
        Vector3 normal, Vector2 uv, float worldY, bool realistic)
    {
        float ar = baseCol.R, ag = baseCol.G, ab = baseCol.B;
        if (part.BaseTexture != null)
        {
            var t = part.BaseTexture.Sample(uv.X, uv.Y);
            ar = t.r * baseCol.R; ag = t.g * baseCol.G; ab = t.b * baseCol.B;
            if (baseCol.R > 200 && baseCol.G > 200 && baseCol.B > 200)
            { ar = t.r * 255; ag = t.g * 255; ab = t.b * 255; }
        }
        float metallic = part.Metallic, roughness = part.Roughness;
        if (part.MetalRoughTexture != null)
        {
            var mr = part.MetalRoughTexture.Sample(uv.X, uv.Y);
            roughness *= mr.g; metallic *= mr.b;
        }
        if (part.NormalTexture != null)
        {
            var nm = part.NormalTexture.Sample(uv.X, uv.Y);
            normal = Vector3.Normalize(normal + new Vector3(
                (nm.r - 0.5f) * 0.7f, (nm.g - 0.5f) * 0.7f, 0));
        }
        var light = Vector3.Normalize(new Vector3(-0.45f, 0.8f, 0.65f));
        var light2 = Vector3.Normalize(new Vector3(0.6f, 0.25f, 0.45f));
        float ndl = Math.Max(0, Vector3.Dot(normal, light));
        float ndl2 = Math.Max(0, Vector3.Dot(normal, light2)) * 0.35f;
        var half = Vector3.Normalize(light + Vector3.UnitZ);
        float shininess = 8 + (1 - roughness) * (1 - roughness) * 220;
        float spec = MathF.Pow(Math.Max(0, Vector3.Dot(normal, half)), shininess)
                     * (0.25f + 0.75f * metallic) * (1 - roughness * 0.75f);
        float fresnel = MathF.Pow(1 - Math.Abs(normal.Z), 2.4f);
        float env = 0.5f + 0.5f * normal.Y;
        float envR = (36 + 120 * env) * (0.30f + metallic);
        float envG = (54 + 140 * env) * (0.30f + metallic);
        float envB = (84 + 165 * env) * (0.30f + metallic);
        float ao = 0.72f + 0.28f * Math.Clamp(normal.Y * 0.5f + 0.5f, 0, 1);
        ao *= 0.88f + 0.12f * Math.Clamp(worldY + 0.8f, 0, 1.6f) / 1.6f;
        float diffuse = (0.30f + 0.85f * ndl + 0.30f * ndl2) * (1 - metallic * 0.72f) * ao;
        float r = ar * diffuse + envR * fresnel + spec * 255;
        float g = ag * diffuse + envG * fresnel + spec * 250;
        float b = ab * diffuse + envB * fresnel + spec * 240;
        if (part.EmissiveStrength > 0)
        {
            r += part.Emissive.R * part.EmissiveStrength * 0.55f;
            g += part.Emissive.G * part.EmissiveStrength * 0.55f;
            b += part.Emissive.B * part.EmissiveStrength * 0.55f;
        }
        if (!realistic)
        {
            var acc = JarvisTheme.Accent;
            r = r * 0.88f + acc.R * 0.12f * (0.4f + ndl) + fresnel * acc.R * 0.5f;
            g = g * 0.88f + acc.G * 0.12f * (0.4f + ndl) + fresnel * acc.G * 0.5f;
            b = b * 0.88f + acc.B * 0.12f * (0.4f + ndl) + fresnel * acc.B * 0.5f;
        }
        return (Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255));
    }

    static void EnsureFaceCapacity(int n)
    {
        if (_faces.Length >= n) return;
        int size = Math.Max(n, _faces.Length * 2);
        _faces = new Face[size]; _facesTmp = new Face[size];
    }

    // Radix sort by depth (far first), pooled buffers, no delegate sort.
    static void RadixSortFaces(int count)
    {
        static uint Key(float depth) =>
            (uint)Math.Clamp((depth + 2f) * 10000f, 0, 40000);
        Face[] src = _faces, dst = _facesTmp;
        for (int pass = 0; pass < 2; pass++)
        {
            Array.Clear(_radixCounts);
            int shift = pass * 8;
            for (int i = 0; i < count; i++)
                _radixCounts[(Key(src[i].Depth) >> shift) & 0xFF]++;
            int sum = 0;
            for (int i = 0; i < 256; i++)
            { int c = _radixCounts[i]; _radixCounts[i] = sum; sum += c; }
            for (int i = 0; i < count; i++)
            {
                uint k = (Key(src[i].Depth) >> shift) & 0xFF;
                dst[_radixCounts[k]++] = src[i];
            }
            (src, dst) = (dst, src);
        }
        // 2 passes: result back in _faces
    }

    // v3.2 software rasterizer for moving big meshes: Win2D run-merge
    // produced ~9k FillGeometry calls for 11k faces (92ms/frame).
    // Parallel scanline fill in painter order, supersampled for AA,
    // one DrawImage. Still/small meshes keep the exact Win2D path.
    static CanvasRenderTarget? _rasterBmp;
    static byte[]? _rasterBuf;
    const float RasterX = 320f, RasterY = 90f, RasterW = 1280f, RasterH = 720f;
    const float RasterSS = 1.25f;

    static bool RasterizeFaces(CanvasDrawingSession ds, int count)
    {
        int w = (int)(RasterW * RasterSS), h = (int)(RasterH * RasterSS);
        if (_rasterBmp == null || _rasterBuf == null || _rasterBuf.Length != w * h * 4)
        {
            _rasterBmp?.Dispose();
            _rasterBmp = new CanvasRenderTarget(ds, w, h, 96,
                Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
                CanvasAlphaMode.Premultiplied);
            _rasterBuf = new byte[w * h * 4];
        }
        var buf = _rasterBuf;
        Array.Clear(buf);
        int bands = Math.Max(4, Environment.ProcessorCount * 2);
        Parallel.For(0, bands, band =>
        {
            int y0 = h * band / bands, y1 = h * (band + 1) / bands;
            for (int i = 0; i < count; i++)
            {
                var f = _faces[i];
                float ax = (f.A.X - RasterX) * RasterSS, ay = (f.A.Y - RasterY) * RasterSS;
                float bx = (f.B.X - RasterX) * RasterSS, by = (f.B.Y - RasterY) * RasterSS;
                float cx2 = (f.Cc.X - RasterX) * RasterSS, cy2 = (f.Cc.Y - RasterY) * RasterSS;
                // sort by y
                if (ay > by) { (ax, bx) = (bx, ax); (ay, by) = (by, ay); }
                if (ay > cy2) { (ax, cx2) = (cx2, ax); (ay, cy2) = (cy2, ay); }
                if (by > cy2) { (bx, cx2) = (cx2, bx); (by, cy2) = (cy2, by); }
                int rowStart = Math.Max(y0, (int)MathF.Ceiling(ay - 0.5f));
                int rowEnd = Math.Min(y1 - 1, (int)MathF.Floor(cy2 - 0.5f));
                if (rowEnd < rowStart) continue;
                byte sa = f.Fill.A;
                if (sa == 0) continue;
                float inv = 1f - sa / 255f;
                byte sr = (byte)(f.Fill.R * sa / 255), sg = (byte)(f.Fill.G * sa / 255),
                     sb = (byte)(f.Fill.B * sa / 255);
                for (int y = rowStart; y <= rowEnd; y++)
                {
                    float py = y + 0.5f;
                    // edge intersections at py
                    float xMin = float.MaxValue, xMax = float.MinValue;
                    void Edge(float x1, float y1e, float x2, float y2e)
                    {
                        if (py < Math.Min(y1e, y2e) || py > Math.Max(y1e, y2e)) return;
                        float t = Math.Abs(y2e - y1e) < 1e-6f ? 0 : (py - y1e) / (y2e - y1e);
                        float x = x1 + (x2 - x1) * t;
                        if (x < xMin) xMin = x;
                        if (x > xMax) xMax = x;
                    }
                    Edge(ax, ay, bx, by); Edge(bx, by, cx2, cy2); Edge(cx2, cy2, ax, ay);
                    if (xMax < xMin) continue;
                    int xs = Math.Max(0, (int)MathF.Ceiling(xMin - 0.5f));
                    int xe = Math.Min(w - 1, (int)MathF.Floor(xMax - 0.5f));
                    int o = (y * w + xs) * 4;
                    if (sa >= 250)
                    {
                        for (int x = xs; x <= xe; x++, o += 4)
                        { buf[o] = sb; buf[o + 1] = sg; buf[o + 2] = sr; buf[o + 3] = sa; }
                    }
                    else
                    {
                        for (int x = xs; x <= xe; x++, o += 4)
                        {
                            buf[o] = (byte)(sb + buf[o] * inv);
                            buf[o + 1] = (byte)(sg + buf[o + 1] * inv);
                            buf[o + 2] = (byte)(sr + buf[o + 2] * inv);
                            buf[o + 3] = (byte)(sa + buf[o + 3] * inv);
                        }
                    }
                }
            }
        });
        _rasterBmp.SetPixelBytes(buf);
        ds.DrawImage(_rasterBmp,
            new Windows.Foundation.Rect(RasterX, RasterY, RasterW, RasterH),
            _rasterBmp.Bounds, 1f, CanvasImageInterpolation.Linear);
        LastRuns = 1;
        return true;
    }

    static void DrawMesh(CanvasDrawingSession ds, HologramState holo, Mesh mesh,
                         float cx, float cy, float scale, float alphaMul,
                         bool reflection, string quality, bool moving)
    {
        bool realistic = holo.Mode == HoloMode.Realistic;
        var rot = Matrix4x4.CreateRotationX(holo.RotX) * Matrix4x4.CreateRotationY(holo.RotY);
        float yFlip = reflection ? -0.34f : 1f;
        bool subdivide = !reflection && quality == "High" && mesh.TriangleCount <= 4000
                         && !holo.Wireframe && !moving;
        int totalTris = mesh.TriangleCount;
        EnsureFaceCapacity(subdivide ? totalTris * 4 : totalTris);
        float cullArea2 = reflection ? 6f : moving ? 2.4f : 0.7f;

        // per-part face segment offsets for parallel fill
        var offsets = new int[mesh.Parts.Count + 1];
        for (int i = 0; i < mesh.Parts.Count; i++)
            offsets[i + 1] = offsets[i] + mesh.Parts[i].T.Count * (subdivide ? 4 : 1);

        void ProcessPart(int pi)
        {
            var part = mesh.Parts[pi];
            int outIdx = offsets[pi];
            var partCenter = part.Center;
            var explodeDir = partCenter.LengthSquared() > 0.001f
                ? Vector3.Normalize(partCenter) : Vector3.UnitY;
            var offset = explodeDir * (holo.Explode * 0.38f);
            int vc = part.V.Count;
            if (part.RTVerts == null || part.RTVerts.Length < vc)
            {
                part.RTVerts = new Vector3[vc]; part.RTNorms = new Vector3[vc];
                part.RTPos = new Vector2[vc];
                part.RTCols = new (float, float, float)[vc];
            }
            var verts = part.RTVerts; var norms = part.RTNorms!;
            var vpos = part.RTPos!; var vcol = part.RTCols!;
            for (int i = 0; i < vc; i++)
            {
                verts[i] = Vector3.Transform(part.V[i] + offset, rot);
                var n = i < part.N.Count ? part.N[i] : Vector3.UnitZ;
                norms[i] = Vector3.Normalize(Vector3.TransformNormal(n, rot));
            }
            Color baseCol = part.Base;
            if (holo.Tint is Color tint && part.BaseTexture == null)
            {
                float lum = (baseCol.R + baseCol.G + baseCol.B) / 765f;
                float k = lum < 0.16f ? 0.35f : 0.74f;
                baseCol = Color.FromArgb(255,
                    (byte)(baseCol.R + (tint.R - baseCol.R) * k),
                    (byte)(baseCol.G + (tint.G - baseCol.G) * k),
                    (byte)(baseCol.B + (tint.B - baseCol.B) * k));
            }
            byte alpha = (byte)Math.Clamp(part.Alpha * alphaMul *
                (realistic ? 1f : 0.88f), 0, 255);
            for (int i = 0; i < vc; i++)
            {
                var uv = i < part.UV.Count ? part.UV[i] : Vector2.Zero;
                vcol[i] = ShadeVertex(part, baseCol, norms[i], uv, verts[i].Y, realistic);
                float persp = 1f / (1f - verts[i].Z * 0.13f);
                vpos[i] = new Vector2(cx + verts[i].X * scale * persp,
                                      cy - verts[i].Y * scale * persp * yFlip);
            }
            bool keepTiny = part.Alpha < 200 || part.EmissiveStrength > 0;
            foreach (var (ia, ib, ic) in part.T)
            {
                var a = verts[ia]; var b = verts[ib]; var c = verts[ic];
                var fn = Vector3.Cross(b - a, c - a);
                float fnLen2 = fn.LengthSquared();
                var pa = vpos[ia]; var pb = vpos[ib]; var pc = vpos[ic];
                float area2 = Math.Abs((pb.X - pa.X) * (pc.Y - pa.Y)
                                     - (pc.X - pa.X) * (pb.Y - pa.Y));
                bool cull = fnLen2 < 1e-14f
                    || (!part.DoubleSided && fn.Z / MathF.Sqrt(fnLen2) < -0.015f && !reflection)
                    || (!keepTiny && area2 < cullArea2);
                if (cull)
                {
                    int slots = subdivide ? 4 : 1;
                    for (int s = 0; s < slots; s++)
                        _faces[outIdx++] = new Face { Depth = float.NaN };
                    continue;
                }
                var ca = vcol[ia]; var cb = vcol[ib]; var cc = vcol[ic];
                float depth = (a.Z + b.Z + c.Z) / 3;
                Color Mix((float r, float g, float b) x, (float r, float g, float b) y,
                          (float r, float g, float b) z) => Color.FromArgb(alpha,
                    (byte)((x.r + y.r + z.r) / 3), (byte)((x.g + y.g + z.g) / 3),
                    (byte)((x.b + y.b + z.b) / 3));
                if (subdivide)
                {
                    var mab = (pa + pb) / 2; var mbc = (pb + pc) / 2; var mca = (pc + pa) / 2;
                    (float, float, float) Avg((float r, float g, float b) x,
                        (float r, float g, float b) y) =>
                        ((x.r + y.r) / 2, (x.g + y.g) / 2, (x.b + y.b) / 2);
                    var cab = Avg(ca, cb); var cbc = Avg(cb, cc); var cca = Avg(cc, ca);
                    _faces[outIdx++] = new Face { A = pa, B = mab, Cc = mca, Depth = depth, Fill = Mix(ca, cab, cca) };
                    _faces[outIdx++] = new Face { A = mab, B = pb, Cc = mbc, Depth = depth, Fill = Mix(cab, cb, cbc) };
                    _faces[outIdx++] = new Face { A = mca, B = mbc, Cc = pc, Depth = depth, Fill = Mix(cca, cbc, cc) };
                    _faces[outIdx++] = new Face { A = mab, B = mbc, Cc = mca, Depth = depth, Fill = Mix(cab, cbc, cca) };
                }
                else
                {
                    _faces[outIdx++] = new Face { A = pa, B = pb, Cc = pc, Depth = depth,
                        Fill = Mix(ca, cb, cc) };
                }
            }
        }

        if (totalTris > 6000 && mesh.Parts.Count > 4)
            Parallel.For(0, mesh.Parts.Count, ProcessPart);
        else
            for (int i = 0; i < mesh.Parts.Count; i++) ProcessPart(i);

        // compact culled (NaN depth) faces
        int total = offsets[^1], count = 0;
        for (int i = 0; i < total; i++)
            if (!float.IsNaN(_faces[i].Depth)) _faces[count++] = _faces[i];
        LastFaces = count;
        RadixSortFaces(count);

        if (holo.Wireframe && !reflection)
        {
            var edge = JarvisTheme.Blue ? Color.FromArgb(200, 90, 220, 255)
                                         : Color.FromArgb(200, 255, 190, 110);
            for (int i = 0; i < count; i++)
            {
                var f = _faces[i];
                ds.DrawLine(f.A, f.B, edge, 1.0f);
                ds.DrawLine(f.B, f.Cc, edge, 1.0f);
                ds.DrawLine(f.Cc, f.A, edge, 1.0f);
            }
            LastRuns = count;
            return;
        }
        // v3.2: moving big mesh -> software rasterizer (1 DrawImage)
        if (moving && !reflection && count > 3500)
        {
            RasterizeFaces(ds, count);
            return;
        }
        // Run-merge consecutive similar-colour faces (painter order kept).
        int tol = moving ? 26 : 16;
        int runs = 0, i0 = 0;
        while (i0 < count)
        {
            var first = _faces[i0].Fill;
            using var path = new CanvasPathBuilder(ds);
            int run = 0;
            while (i0 + run < count && run < 6000)
            {
                var f = _faces[i0 + run];
                if (run > 0 && (Math.Abs(f.Fill.R - first.R) > tol ||
                                Math.Abs(f.Fill.G - first.G) > tol ||
                                Math.Abs(f.Fill.B - first.B) > tol ||
                                Math.Abs(f.Fill.A - first.A) > 14)) break;
                path.BeginFigure(f.A); path.AddLine(f.B); path.AddLine(f.Cc);
                path.EndFigure(CanvasFigureLoop.Closed);
                run++;
            }
            using var geo = CanvasGeometry.CreatePath(path);
            ds.FillGeometry(geo, first);
            i0 += run; runs++;
        }
        LastRuns = runs;
        if (!reflection && count < 6000 && (!moving || (_frame & 1) == 0))
        {
            var overlay = realistic ? Color.FromArgb(26, 255, 255, 255)
                : (JarvisTheme.Blue ? Color.FromArgb(38, 90, 220, 255)
                                    : Color.FromArgb(38, 255, 190, 110));
            for (int i = 0; i < count; i++)
            {
                var f = _faces[i];
                ds.DrawLine(f.A, f.B, overlay, 0.55f);
                ds.DrawLine(f.B, f.Cc, overlay, 0.55f);
            }
        }
    }
}
