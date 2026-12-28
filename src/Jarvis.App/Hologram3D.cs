using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Effects;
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
    // v5.8.1 downloaded-model library size control (Settings):
    // LRU auto-delete oldest unused over cap; pinned/imported/
    // built-in never deleted. v5.8.2 dynamo rule: max 250 stored
    // holograms + 500 MB size guard; beyond cap = temporary only.
    public int LibraryCapMB { get; set; } = 500;
    public int LibraryMaxItems { get; set; } = 250;
    public string Mode { get; set; } = "hologram"; // v3.0 hologram | realistic
    // v5.2 avatar centre (default OFF: locked blue core stays default)
    public bool AvatarMode { get; set; } = false;
    public string AvatarWho { get; set; } = "man"; // man | woman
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
                if (loaded != null)
                {
                    loaded._dir = s._dir;
                    if (loaded.LibraryMaxItems == 60)
                        loaded.LibraryMaxItems = 250; // v5.8.2 new cap
                    return loaded;
                }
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
    // v5.5 solar-system scene state
    public string SolarSelected = "Earth";
    public bool SolarPaused;
    public double SolarTime = 2.0;
    public bool IsSolar => Name == "solar system";
    // v5.2 avatar pose (vertex deformation + mouth/blink overlay)
    public bool IsAvatar;
    public float AvatarMouth, AvatarBlink, AvatarHeadYaw,
                 AvatarHeadPitch, AvatarGesture, AvatarBreath;
    // v3.2 adaptive LOD motion state
    public bool Dragging;
    public float StillTime = 1f;
    float _lastRotY, _lastRotX, _lastScale = 1f;
    public bool Moving => Dragging || Spin360 > 0 || Build < 0.98f ||
        Math.Abs(ExplodeTarget - Explode) > 0.01f || StillTime < 0.35f;

    // Default camera per object kind. Human = front 3/4 (face and
    // shirt+pant readable, not side/back), Earth faces Asia/India,
    // black hole disc tilted toward viewer, car = 3/4 front.
    // v5.2: explicit table for every library/premium object; pitch
    // is ALWAYS 0.08..0.42 rad (gentle 3/4, never top-down, never
    // under the floor) and yaw shows front + one side.
    public static (float rotY, float rotX, float scale) CameraFor(
        string name, Mesh? mesh)
    {
        string n = name.ToLowerInvariant();
        bool human = n.Contains("human") || n.Contains("man") ||
                     n.Contains("woman") || n.Contains("soldier") ||
                     n.Contains("michelle") || n.Contains("person") ||
                     (mesh != null && mesh.Dimensions.Y >
                      mesh.Dimensions.X * 1.9f &&
                      mesh.Dimensions.Y > mesh.Dimensions.Z * 2.2f);
        if (human) return (-0.38f, 0.10f, 1.14f);
        if (n.Contains("black hole")) return (-0.30f, 0.34f, 1.05f);
        if (n.Contains("earth")) return (-0.45f, 0.16f, 1.02f);
        if (n.Contains("galaxy") || n.Contains("solar"))
            return (-0.35f, 0.38f, 1.0f); // disc tilted to viewer
        if (n.Contains("brain")) return (-0.48f, 0.22f, 1.05f);
        if (n.Contains("saturn") || n.Contains("planet"))
            return (-0.42f, 0.26f, 1.0f); // rings readable, not edge-on
        if (n.Contains("moon") || n.Contains("mars") ||
            n.Contains("jupiter") || n.Contains("sun") ||
            n.Contains("sphere") || n.Contains("asteroid") ||
            n.Contains("atom") || n.Contains("dna"))
            return (-0.45f, 0.18f, 1.02f);
        bool car = n.Contains("car") || n.Contains("bmw") ||
                   n.Contains("vehicle") || n.Contains("truck") ||
                   n.Contains("bus") || n.Contains("train") ||
                   n.Contains("buggy");
        if (car) return (-0.82f, 0.18f, 1f); // 3/4 front, never top
        // long along X (nose/front at +X): show front + side + top
        if (n.Contains("plane") || n.Contains("ship") ||
            n.Contains("helicopter") || n.Contains("bike") ||
            n.Contains("bridge") || n.Contains("sword") ||
            n.Contains("key") || n.Contains("guitar"))
            return (-0.68f, 0.22f, 1f);
        // flat front (+Z face must stay readable): phone screen,
        // laptop, camera lens, watch face, book cover, clock, heart
        if (n.Contains("phone") || n.Contains("laptop") ||
            n.Contains("camera") || n.Contains("watch") ||
            n.Contains("book") || n.Contains("clock") ||
            n.Contains("heart") || n.Contains("shield") ||
            n.Contains("star") || n.Contains("glasses") ||
            n.Contains("sunglasses") || n.Contains("music"))
            return (-0.34f, 0.12f, 1.06f);
        // tall objects: slight low angle, whole height in frame
        if (n.Contains("rocket") || n.Contains("tree") ||
            n.Contains("lighthouse") || n.Contains("castle") ||
            n.Contains("taj") || n.Contains("robot") ||
            n.Contains("snowman") || n.Contains("penguin") ||
            n.Contains("windmill") || n.Contains("lamp") ||
            n.Contains("satellite") || n.Contains("telescope") ||
            n.Contains("microscope"))
            return (-0.48f, 0.12f, 1.04f);
        // buildings / furniture: corner 3/4
        if (n.Contains("house") || n.Contains("chair") ||
            n.Contains("table") || n.Contains("sofa") ||
            n.Contains("bed") || n.Contains("cup") ||
            n.Contains("football") || n.Contains("umbrella") ||
            n.Contains("cube") || n.Contains("torus"))
            return (-0.58f, 0.24f, 1f);
        bool lengthZ = mesh != null &&
            mesh.Dimensions.Z > mesh.Dimensions.X * 1.25f;
        bool lengthX = mesh != null &&
            mesh.Dimensions.X > mesh.Dimensions.Z * 1.35f &&
            mesh.Dimensions.X > mesh.Dimensions.Y * 1.2f;
        if (lengthX) return (-0.68f, 0.20f, 1f);
        return lengthZ ? (-0.82f, 0.20f, 1f) : (-0.55f, 0.18f, 1f);
    }
    (float rotY, float rotX, float scale) DefaultCamera() =>
        CameraFor(Name, Mesh);
    public void Show(Mesh mesh, string name)
    {
        Mesh = mesh; Name = name; Build = 0; StillTime = 0;
        mesh.PrebuildLodsAsync();
        (RotY, RotX, ScaleFactor) = DefaultCamera();
        Explode = ExplodeTarget = 0;
        Wireframe = false; SpinPaused = false;
        PanX = 0; PanY = 0; TargetY = 0; Spin360 = 0; ViewName = "orbit";
        Tint = null; TintName = ""; IsAvatar = false;
        if (IsSolar) { SolarSelected = "Earth"; SolarPaused = false; SolarTime = 2.0; ScaleFactor = 1f; }
    }
    public void Clear() { Mesh = null; Name = ""; Build = 0; Tint = null; TintName = ""; IsAvatar = false; }
    public void ResetCamera()
    {
        (RotY, RotX, ScaleFactor) = DefaultCamera();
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
        if (IsSolar && !SolarPaused) SolarTime += dt;
        if (Spin360 > 0)
        {
            float step = Math.Min(Spin360, dt * 1.9f);
            RotY += step; Spin360 -= step;
        }
        else if (AutoRotate && !SpinPaused && Build > 0.4f)
        {
            RotY += dt * 0.55f;
            if (ViewName == "orbit") // auto-rotate around Y only, ease pitch home
                RotX += (DefaultCamera().rotX - RotX) * Math.Min(1f, dt * 2.5f);
        }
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
        ["globe"] = "earth", ["world"] = "earth", ["blackhole"] = "black hole",
        ["human brain"] = "brain", ["milky way"] = "galaxy",
        ["lunar"] = "moon", ["solar"] = "solar system",
        ["home"] = "house", ["building"] = "house", ["mug"] = "cup", ["coffee"] = "cup",
        ["note"] = "music note", ["music"] = "music note", ["song"] = "music note",
        ["taj"] = "taj mahal", ["dna helix"] = "dna", ["helix"] = "dna",
        ["box"] = "cube", ["donut"] = "torus", ["doughnut"] = "torus",
        ["spaceship"] = "rocket", ["space ship"] = "rocket", ["vehicle"] = "car",
        ["boat"] = "ship", ["chopper"] = "helicopter", ["lorry"] = "truck",
        ["spectacles"] = "glasses", ["soccer ball"] = "football", ["ball"] = "football",
        ["couch"] = "sofa", ["railway"] = "train", ["photo camera"] = "camera",
        ["iron man"] = "armor", ["armour"] = "armor",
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
        // v5.8.1 "show me a diagram/picture of X" = hologram of X
        "diagram", "picture", "photo", "image",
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
        "diagram", "picture", "photo",
        "image", "amar", "amake", "chai",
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
        // v5.8.1 general intent: canonical object name only, never
        // a garbage phrase ('how iroman look like, show diagram'
        // resolves via PremiumRoute iron man, not 'how woman').
        var intent = WebModels.ResolveObjectIntent(q);
        if (intent == null || intent.Confidence < 0.65) return null;
        if (MeshLibrary.Builders.ContainsKey(intent.Canonical))
            return null; // known object: premium/online/procedural route
        return intent.Query;
    }

    // v5.5.1 solar intent, local BEFORE brain: dynamo typed
    // 'solor system' / 'color system', brain said "Displaying..."
    // but core stayed. Any near-solar + near-system phrase, with or
    // without a show verb, switches the scene for real.
    public static bool IsSolarIntent(string q)
    {
        string t = Clean(q.ToLowerInvariant());
        string[] tok = t.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w is not ("please" or "sir" or "jarvis" or "me" or
                                  "a" or "the" or "show" or "create" or
                                  "make" or "build" or "display" or "draw" or
                                  "open" or "hologram" or "dekhao" or "kholo"))
            .ToArray();
        if (tok.Length == 1)
            return tok[0] is "solar" or "solor" or "soler" or "sollar";
        if (tok.Length != 2) return false;
        bool first = tok[0] is "solar" or "solor" or "soler" or "sollar" or
                     "color" or "colour" or "colar" ||
                     Fuzzy.Levenshtein(tok[0], "solar") <= 1;
        bool second = tok[1] is "system" or "sistm" or "sistem" or "systm" ||
                      Fuzzy.Levenshtein(tok[1], "system") <= 1;
        return first && second;
    }

    // v5.8.2 MODE commands for the CURRENT object. 'make the holo
    // gram realistic' / 'realistic mode' / 'hologram mode' /
    // wireframe / front view etc are never an object search.
    // Returns reply or null (not a mode command).
    public static string? TryModeCommand(string q, HologramState holo)
    {
        string t = Clean(Fuzzy.Fix(q.Trim()));
        t = Regex.Replace(t, @"\b(holo gram|holo-gram|hole gram)\b", "hologram");
        t = Regex.Replace(t, @"^(please |jarvis[, ]+)", "");
        string cur = holo.Active ? holo.Name : "hologram";
        if (Regex.IsMatch(t,
            @"^(make|set|turn|switch|change)? ?(it|the hologram|hologram|this|the model|model)? ?(to |into )?(realistic|real)( mode)?$") ||
            t is "realistic mode" or "studio mode")
        {
            holo.Mode = HoloMode.Realistic;
            return $"Realistic mode, Sir — {cur} with solid materials, studio light. Say 'hologram mode' to switch back.";
        }
        if (Regex.IsMatch(t,
            @"^(make|set|turn|switch|change)? ?(it|the hologram|hologram|this|the model|model)? ?(to |into )?hologram( mode)?$") ||
            t is "hologram mode" or "holo mode" or "holographic mode")
        {
            holo.Mode = HoloMode.Hologram;
            return $"Hologram mode, Sir — {cur} with cyan glow, scan beam, particles.";
        }
        if (t is "wireframe" or "wireframe on" or "show wireframe" or
            "make it wireframe" or "wireframe mode")
        { holo.Wireframe = true; return "Wireframe on, Sir."; }
        if (t is "solid" or "wireframe off" or "solid mode" or
            "make it solid")
        { holo.Wireframe = false; return "Solid mode, Sir."; }
        var vm = Regex.Match(t,
            @"^(?:show |make it |turn to )?(front|back|left|right|top|bottom)(?: view| side)?$");
        if (vm.Success && (t.Contains("view") || t.Contains("side") ||
            t.StartsWith("show ") || t.StartsWith("make it ") ||
            t.StartsWith("turn to ")))
        {
            if (holo.Mesh == null)
                return "No model shown yet, Sir. Say 'show me a car' first.";
            holo.SetView(vm.Groups[1].Value);
            return $"{char.ToUpper(vm.Groups[1].Value[0])}{vm.Groups[1].Value[1..]} view, Sir.";
        }
        return null;
    }

    // Returns reply text if this was a hologram command, else null.
    public static string? TryHandle(string q, HologramState holo, ModelStore models)
    {
        string raw = Fuzzy.Fix(q.Trim());
        string t = Clean(raw);
        if (IsSolarIntent(q) || IsSolarIntent(t))
        {
            holo.Show(MeshLibrary.Build("solar system"), "solar system");
            return "Solar system hologram, Sir. Say 'select saturn', 'pause', 'rotate', 'reset solar', or click a planet.";
        }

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
                   ". " + WebModels.LibraryStatusText(models) +
                   " Say 'show me a car', or any other thing and I search the web for a free model.";
        }
        // ---- v5.5 solar system controls / planet select ----
        if (holo.IsSolar)
        {
            if (t is "pause" or "pause solar" or "pause solar system" or "pause rotation")
            { holo.SolarPaused = true; return "Solar system paused, Sir."; }
            if (t is "resume" or "rotate" or "start rotating" or "resume solar")
            { holo.SolarPaused = false; return "Solar system rotating, Sir."; }
            if (t is "reset" or "reset solar" or "reset solar system")
            { holo.SolarTime = 2.0; holo.SolarSelected = "Earth"; holo.SolarPaused = false; holo.ResetCamera(); holo.ScaleFactor = 1f; return "Solar system reset, Sir."; }
            var selM = Regex.Match(t, @"^(?:select|show|open)? ?(sun|mercury|venus|earth|mars|jupiter|saturn|uranus|neptune)(?: planet)?$");
            if (selM.Success)
            {
                string nm = char.ToUpper(selM.Groups[1].Value[0]) + selM.Groups[1].Value[1..];
                holo.SolarSelected = nm;
                var b = SolarSystemRenderer.Bodies.First(x => x.Name == nm);
                return $"{nm} selected, Sir. {b.Kind}, diameter {b.Diameter}, distance {b.Distance}, temperature {b.Temp}.";
            }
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

        // v2.7.1 hologram understanding (dynamo photos): find a known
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
                "large" or "big" or "small" or "realistic" or "premium" or
                "detailed" or "professional" or "real" ||
                MeshLibrary.Builders.ContainsKey(tok) || Aliases.ContainsKey(tok) ||
                MeshLibrary.Builders.Keys.Any(k => k.Split(' ').Contains(tok)) ||
                tok == tokens[f.index] || tok == "care");
            // Gate: a show verb, a lone object word, or a short
            // object+modifier phrase. A normal sentence that merely
            // mentions a car stays chat.
            if (hasVerb || tokens.Length == 1 ||
                (tokens.Length <= 5 && onlyModifiers))
            {
                if (tokens.Any(tok => tok is "realistic" or "premium" or
                        "detailed" or "professional"))
                    holo.Mode = HoloMode.Realistic;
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
        // v5.7 universal quality engine: per-vertex colours are
        // interpolated per PIXEL in the rasterizer (true Gouraud),
        // so every mesh - procedural or GLB - gets smooth gradients
        // instead of one flat averaged colour per triangle.
        public Color CA, CB, CC;
    }
    public static int LastRasterSSx10;
    public static bool LastPerPixel;
    static Face[] _faces = new Face[65536];
    static Face[] _facesTmp = new Face[65536];
    static readonly int[] _radixCounts = new int[256];

    // static-frame model cache: camera still -> reuse bitmap, only
    // glow/rings/scan/label effects redraw (full-quality mesh, 60 FPS)
    static CanvasRenderTarget? _modelCache;
    static (Mesh? mesh, HoloMode mode, float rotY, float rotX, float scale,
            float panX, float panY, float targetY, Color? tint, bool wire,
            float explode, string quality, bool blue,
            bool avatar, float avMouth, float avYaw, float avPitch,
            float avGesture, float avBreath) _cacheKey;
    static bool _cacheValid;
    // v5.4 cache clip fix: the cache is rendered with vertical
    // padding and drawn offset by (bob - pad), so the bob animation
    // and the floor reflection are never clipped by the cache edge
    // (old 1920x900 cache drawn at y=bob clipped top/bottom).
    public const float CachePad = 32f;
    public const float CacheWidth = 1920f;
    public const float CacheHeight = 1080f + 2 * CachePad;
    public static (float destY, float srcH) CacheDrawRect(float bob) =>
        (bob - CachePad, CacheHeight);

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
            C(38, 255, 140, 40), C(0, 255, 120, 30));
        _shadowBrush = new CanvasRadialGradientBrush(ds, C(150, 0, 0, 0), C(0, 0, 0, 0));
        _beamBrush = new CanvasLinearGradientBrush(ds, new[]
        {
            new CanvasGradientStop { Position = 0f, Color = C(0, 80, 220, 255) },
            new CanvasGradientStop { Position = 0.5f, Color = C(20, 80, 220, 255) },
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
        // still frame keeps full quality, but a >65k-tri mesh is
        // decimated to 65k so the static-cache build stays fast
        Mesh drawMesh = moving ? holo.Mesh.Lod(lodTarget)
                        : quality == "Low" ? holo.Mesh.Lod(24000)
                        : sourceTris > 65000 ? holo.Mesh.Lod(65000)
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
            // v5.2 contact shadow sized to the object's footprint:
            // wide soft penumbra + tight dark core under the base
            float foot = holo.Mesh != null
                ? Math.Clamp(Math.Max(holo.Mesh.Dimensions.X,
                                     holo.Mesh.Dimensions.Z) / 2.3f,
                             0.45f, 1.15f)
                : 1f;
            float shRx = 340 * holo.ScaleFactor * foot;
            _shadowBrush.Center = new Vector2(cx, 792);
            _shadowBrush.RadiusX = shRx; _shadowBrush.RadiusY = 54;
            ds.FillEllipse(cx, 792, shRx, 54, _shadowBrush);
            _shadowBrush.RadiusX = shRx * 0.58f; _shadowBrush.RadiusY = 30;
            ds.FillEllipse(cx, 790, shRx * 0.58f, 30, _shadowBrush);
        }
        // v5.5 depth: layered cyan bloom + dust motes behind every object
        if (!realistic && quality != "Low")
        {
            for (int i = 3; i >= 1; i--)
                ds.DrawEllipse(cx, cy + bob, (300 + i * 46) * holo.ScaleFactor,
                    (225 + i * 34) * holo.ScaleFactor,
                    C((byte)(16 + i * 7), 80, 220, 255), 2.5f + i * 2f);
            var dust = new Random(77);
            for (int i = 0; i < 130; i++)
            {
                float a = (float)(dust.NextDouble() * Math.Tau);
                float rr2 = (180 + (float)dust.NextDouble() * 300) * holo.ScaleFactor;
                float tw = .5f + .5f * MathF.Sin((float)time * 2.2f + i);
                ds.FillCircle(cx + MathF.Cos(a) * rr2, cy + bob + MathF.Sin(a) * rr2 * .72f,
                    1.3f, C((byte)(70 * tw), 150, 235, 255));
            }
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
                       holo.Explode, quality, JarvisTheme.Blue,
                       holo.IsAvatar,
                       MathF.Round(holo.AvatarMouth, 2),
                       MathF.Round(holo.AvatarHeadYaw, 2),
                       MathF.Round(holo.AvatarHeadPitch, 2),
                       MathF.Round(holo.AvatarGesture, 2),
                       MathF.Round(holo.AvatarBreath, 2));
            if (!_cacheValid || _modelCache == null || !_cacheKey.Equals(key) ||
                _modelCache.Device != ds.Device)
            {
                _modelCache?.Dispose();
                _modelCache = new CanvasRenderTarget(
                    ds, CacheWidth, CacheHeight, 96);
                using (var cds = _modelCache.CreateDrawingSession())
                {
                    cds.Clear(Color.FromArgb(0, 0, 0, 0));
                    cds.Antialiasing = CanvasAntialiasing.Antialiased;
                    if (quality == "High" && drawMesh.TriangleCount <= 22000)
                        DrawMesh(cds, holo, drawMesh, cx,
                                 806 + holo.PanY + CachePad, scale,
                                 realistic ? 0.27f : 0.20f, reflection: true, quality, moving: false);
                    DrawMesh(cds, holo, drawMesh, cx, cy + CachePad, scale, 1f,
                             reflection: false, quality, moving: false);
                }
                _cacheKey = key; _cacheValid = true;
            }
            else LastCacheHit = true;
            var (destY, srcH) = CacheDrawRect(bob);
            var cacheRect = new Windows.Foundation.Rect(0, destY, CacheWidth, srcH);
            // v5.7 postprocess bloom: blurred additive copy under the
            // sharp model, every object, no per-object work.
            if (quality == "High")
            {
                try
                {
                    using var bloom = new GaussianBlurEffect
                    { Source = _modelCache, BlurAmount = 14f,
                      BorderMode = EffectBorderMode.Soft };
                    ds.DrawImage(bloom, cacheRect, _modelCache.Bounds,
                                 realistic ? 0.22f : 0.34f,
                                 CanvasImageInterpolation.Linear,
                                 CanvasComposite.Add);
                } catch { }
            }
            ds.DrawImage(_modelCache, cacheRect, _modelCache.Bounds, 1f);
        }
        else
        {
            _cacheValid = false;
            int reflCap = moving ? 9000 : 22000;
            if (quality == "High" && solidAlpha > 0.05f && drawMesh.TriangleCount <= reflCap)
                DrawMesh(ds, holo, drawMesh, cx, 806 + holo.PanY, scale,
                         solidAlpha * (realistic ? 0.27f : 0.20f), reflection: true, quality, moving);
            if (solidAlpha > 0.02f)
                DrawMesh(ds, holo, drawMesh, cx, cy + bob, scale, solidAlpha,
                         reflection: false, quality, moving);
        }
        if (holo.IsAvatar && solidAlpha > 0.5f)
        {
            // v5.2 lip-sync mouth opening + blink eyelids, projected
            // from the normalized human proportions (mouth y=0.88,
            // eyes y=1.00, scale = px per unit). Head yaw shifts x.
            float faceX = cx + MathF.Sin(holo.RotY + holo.AvatarHeadYaw)
                          * scale * 0.10f;
            float mouthY = cy + bob - scale * 0.885f +
                           holo.AvatarHeadPitch * scale * 0.10f;
            float mw = scale * 0.033f;
            float mh = 0.8f + holo.AvatarMouth * scale * 0.015f;
            if (holo.AvatarMouth > 0.04f)
                ds.FillEllipse(faceX, mouthY, mw, mh,
                               Color.FromArgb(190, 82, 34, 38));
            if (holo.AvatarBlink > 0.25f)
            {
                float eyeY = cy + bob - scale * 1.005f +
                             holo.AvatarHeadPitch * scale * 0.10f;
                float ex = scale * 0.058f, ew = scale * 0.030f;
                var lid = Color.FromArgb(
                    (byte)(200 * holo.AvatarBlink), 96, 66, 52);
                ds.DrawLine(faceX - ex - ew, eyeY, faceX - ex + ew, eyeY,
                            lid, 2.6f);
                ds.DrawLine(faceX + ex - ew, eyeY, faceX + ex + ew, eyeY,
                            lid, 2.6f);
            }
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
                        cx + 340 * holo.ScaleFactor, beamY, C(90, 140, 235, 255), 1.2f);
        }
        if (build < 0.98f && dot != null)
            DrawBuildParticles(ds, holo, cx, cy + bob, scale, quality, dot, time);
        // v5.7: scanline net removed - it striped every object and
        // was a main reason holograms looked cheap in screenshots.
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

    // PBR-approx vertex shading: smooth normals, wrap diffuse (soft
    // terminator on skin/planets), hemisphere ambient, key+fill+rim
    // lights, GGX-ish specular, fresnel env, gentle AO, emissive,
    // bilinear texture + texture alpha, fresnel-glow shells, unlit
    // self-lit surfaces (disc/sun/horizon stays true black).
    // v5.7 procedural material detail: deterministic 3D value noise
    // in object space gives EVERY untextured part micro-surface
    // (panel speckle, brushed metal, cloth weave, wood grain, rock)
    // with zero per-object authoring. Textured GLB parts keep their
    // real texture and only get a whisper of grain.
    static float Hash3(int x, int y, int z)
    {
        uint h = (uint)(x * 374761393 + y * 668265263 + z * 1274126177);
        h = (h ^ (h >> 13)) * 1103515245u;
        return ((h ^ (h >> 16)) & 0xFFFFFF) / 16777215f;
    }
    static float Noise3(Vector3 q)
    {
        int x0 = (int)MathF.Floor(q.X), y0 = (int)MathF.Floor(q.Y),
            z0 = (int)MathF.Floor(q.Z);
        float tx = q.X - x0, ty = q.Y - y0, tz = q.Z - z0;
        tx = tx * tx * (3 - 2 * tx); ty = ty * ty * (3 - 2 * ty);
        tz = tz * tz * (3 - 2 * tz);
        float L(float a, float b, float t) => a + (b - a) * t;
        return L(L(L(Hash3(x0,y0,z0), Hash3(x0+1,y0,z0), tx),
                   L(Hash3(x0,y0+1,z0), Hash3(x0+1,y0+1,z0), tx), ty),
                 L(L(Hash3(x0,y0,z0+1), Hash3(x0+1,y0,z0+1), tx),
                   L(Hash3(x0,y0+1,z0+1), Hash3(x0+1,y0+1,z0+1), tx), ty), tz);
    }
    static float Fbm3(Vector3 q) =>
        Noise3(q) * 0.55f + Noise3(q * 2.13f + new Vector3(7.3f)) * 0.30f
        + Noise3(q * 4.41f + new Vector3(13.7f)) * 0.15f;

    static (float r, float g, float b, float a) ShadeVertex(MeshPart part,
        Color baseCol, Vector3 normal, Vector2 uv, float worldY,
        bool realistic, Vector3 objPos = default)
    {
        float ar = baseCol.R, ag = baseCol.G, ab = baseCol.B, texA = 1f;
        if (part.BaseTexture != null)
        {
            var t = part.BaseTexture.Sample(uv.X, uv.Y);
            texA = t.a;
            if (baseCol.R > 200 && baseCol.G > 200 && baseCol.B > 200)
            { ar = t.r * 255; ag = t.g * 255; ab = t.b * 255; }
            else
            { ar = t.r * baseCol.R; ag = t.g * baseCol.G; ab = t.b * baseCol.B; }
        }
        if (part.Unlit)
        {
            float e = 0.55f + part.EmissiveStrength * 0.45f;
            float r0 = ar * e + part.Emissive.R * part.EmissiveStrength * 0.22f;
            float g0 = ag * e + part.Emissive.G * part.EmissiveStrength * 0.22f;
            float b0 = ab * e + part.Emissive.B * part.EmissiveStrength * 0.22f;
            if (!realistic && part.EmissiveStrength > 0)
            {
                var acc0 = JarvisTheme.Accent;
                r0 += acc0.R * 0.05f; g0 += acc0.G * 0.05f; b0 += acc0.B * 0.05f;
            }
            return (Math.Clamp(r0, 0, 255), Math.Clamp(g0, 0, 255),
                    Math.Clamp(b0, 0, 255), texA);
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
                (nm.r - 0.5f) * 0.55f, (nm.g - 0.5f) * 0.55f, 0));
        }
        // --- v5.7 universal detail (all objects, one place) ---
        float detail = 1f;
        {
            string mn = (part.Name + " " + part.MaterialName).ToLowerInvariant();
            bool textured = part.BaseTexture != null;
            float micro = Fbm3(objPos * 14f);
            float fine = Noise3(objPos * 46f);
            if (!textured)
            {
                if (mn.Contains("wood") || mn.Contains("trunk") || mn.Contains("door"))
                    detail = 0.90f + 0.20f * Fbm3(new Vector3(
                        objPos.X * 3f, objPos.Y * 22f, objPos.Z * 3f));
                else if (mn.Contains("cloth") || mn.Contains("shirt") ||
                         mn.Contains("fabric") || mn.Contains("sofa") ||
                         mn.Contains("cushion") || mn.Contains("trousers"))
                    detail = 0.94f + 0.10f * Noise3(objPos * 60f);
                else if (metallic > 0.55f)
                    detail = 0.96f + 0.07f * Noise3(new Vector3(
                        objPos.X * 90f, objPos.Y * 6f, objPos.Z * 90f));
                else if (mn.Contains("rock") || mn.Contains("stone") ||
                         mn.Contains("leaf") || mn.Contains("grass") ||
                         mn.Contains("brick") || mn.Contains("concrete"))
                    detail = 0.92f + 0.16f * micro;
                else
                    detail = 0.975f + 0.045f * micro + 0.015f * fine;
                // panel seams on painted/metal shells: thin darker
                // lines in object space, like real manufactured parts
                if (roughness < 0.42f && part.FresnelGlow == 0)
                {
                    float seam = MathF.Min(
                        Math.Abs(objPos.Y * 3.1f - MathF.Round(objPos.Y * 3.1f)),
                        Math.Abs(objPos.X * 2.3f - MathF.Round(objPos.X * 2.3f)));
                    detail *= 0.92f + 0.08f * Math.Clamp(seam * 14f, 0, 1);
                }
                // procedural bump: perturb normal by noise gradient
                if (roughness > 0.35f)
                {
                    float e = 0.045f;
                    var grad = new Vector3(
                        Fbm3((objPos + new Vector3(e,0,0)) * 16f) - micro,
                        Fbm3((objPos + new Vector3(0,e,0)) * 16f) - micro,
                        Fbm3((objPos + new Vector3(0,0,e)) * 16f) - micro);
                    var bumped = normal - grad * 0.45f;
                    if (bumped.LengthSquared() > 1e-9f)
                        normal = Vector3.Normalize(bumped);
                }
            }
            else detail = 0.985f + 0.03f * fine;
        }
        var light = Vector3.Normalize(new Vector3(-0.45f, 0.8f, 0.65f));
        var fill = Vector3.Normalize(new Vector3(0.65f, 0.15f, 0.55f));
        var rim = Vector3.Normalize(new Vector3(0.25f, 0.45f, -0.85f));
        // wrap diffuse: light wraps softly around curved forms
        float wrap = 0.14f; // v5.7 contrast, not flat
        float ndl = Math.Clamp((Vector3.Dot(normal, light) + wrap) /
                               (1 + wrap), 0, 1);
        ndl = ndl * ndl * (3 - 2 * ndl);
        float ndf = Math.Max(0, Vector3.Dot(normal, fill)) * 0.18f;
        float fresnel = MathF.Pow(1 - Math.Abs(normal.Z), 2.6f);
        float rimLight = MathF.Pow(Math.Max(0, Vector3.Dot(normal, rim)), 2f)
                         * fresnel * 0.85f;
        var half = Vector3.Normalize(light + Vector3.UnitZ);
        float ndh = Math.Max(0, Vector3.Dot(normal, half));
        float shininess = 10 + (1 - roughness) * (1 - roughness) * 320;
        float spec = MathF.Pow(ndh, shininess) *
                     (0.16f + 0.84f * metallic) * (1 - roughness * 0.72f);
        // v5.2 clearcoat lobe: tight second highlight on paint/glass/
        // screen (low roughness) — car paint and lenses pop
        if (roughness < 0.38f)
            spec += MathF.Pow(ndh, 420f) * (0.38f - roughness) * 1.5f;
        // v5.2 bounce light from the glowing platform below-front,
        // so undersides are tinted, never dead black
        var bounce = Vector3.Normalize(new Vector3(0.1f, -0.85f, 0.45f));
        float ndb = Math.Max(0, Vector3.Dot(normal, bounce)) * 0.16f;
        float env = 0.5f + 0.5f * normal.Y;
        // horizon band in the env reflection (studio softbox edge)
        env += 0.16f * MathF.Exp(-normal.Y * normal.Y * 9f);
        float envK = (0.06f + metallic * 0.72f) * (1 - roughness * 0.42f);
        float envR = (40 + 125 * env) * envK;
        float envG = (58 + 145 * env) * envK;
        float envB = (88 + 170 * env) * envK;
        // hemisphere ambient: sky above, ground bounce below
        float hemi = 0.15f + 0.09f * (normal.Y * 0.5f + 0.5f);
        float ao = 0.80f + 0.20f * Math.Clamp(normal.Y * 0.5f + 0.5f, 0, 1);
        ao *= 0.92f + 0.08f * Math.Clamp(worldY + 0.8f, 0, 1.6f) / 1.6f;
        float diffuse = (hemi + 0.98f * ndl + ndf + ndb) *
                        (1 - metallic * 0.70f) * ao;
        float r = ar * diffuse * detail + envR * fresnel + spec * 255 +
                  rimLight * 170;
        float g = ag * diffuse * detail + envG * fresnel + spec * 248 +
                  rimLight * 205;
        float b = ab * diffuse * detail + envB * fresnel + spec * 238 +
                  rimLight * 255;
        if (part.EmissiveStrength > 0)
        {
            r += part.Emissive.R * part.EmissiveStrength * 0.55f;
            g += part.Emissive.G * part.EmissiveStrength * 0.55f;
            b += part.Emissive.B * part.EmissiveStrength * 0.55f;
        }
        if (part.FresnelGlow > 0)
        {
            // atmosphere/corona shell: only the rim glows
            float glow = MathF.Pow(fresnel, 1.35f) * part.FresnelGlow;
            return (Math.Clamp(baseCol.R * glow * 1.5f, 0, 255),
                    Math.Clamp(baseCol.G * glow * 1.5f, 0, 255),
                    Math.Clamp(baseCol.B * glow * 1.5f, 0, 255),
                    Math.Clamp(glow, 0, 1) * texA);
        }
        if (!realistic)
        {
            // hologram tint kept subtle so textures/skin stay readable
            var acc = JarvisTheme.Accent;
            r = r * 0.93f + acc.R * 0.07f * (0.4f + ndl) +
                fresnel * acc.R * 0.34f;
            g = g * 0.93f + acc.G * 0.07f * (0.4f + ndl) +
                fresnel * acc.G * 0.34f;
            b = b * 0.93f + acc.B * 0.07f * (0.4f + ndl) +
                fresnel * acc.B * 0.34f;
        }
        // v5.7 filmic tonemap (ACES approx) + saturation: rich
        // colour, highlights roll off, whites stay white not grey.
        float lum = 0.2126f * r + 0.7152f * g + 0.0722f * b;
        float sat = realistic ? 1.22f : 1.30f;
        r = lum + (r - lum) * sat; g = lum + (g - lum) * sat;
        b = lum + (b - lum) * sat;
        static float Roll(float v)
        {
            float x = Math.Clamp(v, 0, 520) / 255f * 0.86f;
            float y = x * (2.51f * x + 0.03f) /
                      (x * (2.43f * x + 0.59f) + 0.14f);
            return Math.Clamp(y, 0, 1) * 255f;
        }
        return (Roll(r), Roll(g), Roll(b), texA);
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

    // v5.7 UNIVERSAL QUALITY ENGINE rasterizer: EVERY mesh draw
    // (still, moving, reflection; procedural or GLB) goes through
    // this per-pixel Gouraud rasterizer. Vertex colours (PBR +
    // texture + procedural detail) interpolate across each pixel,
    // supersampled for AA, painter order kept. This replaces the
    // old flat averaged-colour FillGeometry runs that made every
    // hologram look faceted/washed in screenshots.
    static CanvasRenderTarget? _rasterBmp;
    static byte[]? _rasterBuf;
    static int _rasterW, _rasterH;

    static bool RasterizeFaces(CanvasDrawingSession ds, int count,
                               float ss)
    {
        // dynamic bounds (object + reflection + cache-pad safe)
        float minX = float.MaxValue, minY = float.MaxValue,
              maxX = float.MinValue, maxY = float.MinValue;
        for (int i = 0; i < count; i++)
        {
            var f = _faces[i];
            minX = Math.Min(minX, Math.Min(f.A.X, Math.Min(f.B.X, f.Cc.X)));
            maxX = Math.Max(maxX, Math.Max(f.A.X, Math.Max(f.B.X, f.Cc.X)));
            minY = Math.Min(minY, Math.Min(f.A.Y, Math.Min(f.B.Y, f.Cc.Y)));
            maxY = Math.Max(maxY, Math.Max(f.A.Y, Math.Max(f.B.Y, f.Cc.Y)));
        }
        if (count == 0 || maxX <= minX || maxY <= minY) return true;
        float ox = MathF.Floor(minX - 3), oy = MathF.Floor(minY - 3);
        float rw = MathF.Ceiling(maxX + 3) - ox,
              rh = MathF.Ceiling(maxY + 3) - oy;
        int w = Math.Max(2, (int)MathF.Ceiling(rw * ss)),
            h = Math.Max(2, (int)MathF.Ceiling(rh * ss));
        if (_rasterBmp == null || _rasterW != w || _rasterH != h ||
            _rasterBmp.Device != ds.Device)
        {
            _rasterBmp?.Dispose();
            _rasterBmp = new CanvasRenderTarget(ds, w, h, 96,
                Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
                CanvasAlphaMode.Premultiplied);
            _rasterBuf = new byte[w * h * 4];
            _rasterW = w; _rasterH = h;
        }
        var buf = _rasterBuf!;
        Array.Clear(buf);
        LastRasterSSx10 = (int)(ss * 10); LastPerPixel = true;
        int bands = Math.Max(4, Environment.ProcessorCount * 2);
        Parallel.For(0, bands, band =>
        {
            int y0 = h * band / bands, y1 = h * (band + 1) / bands;
            for (int i = 0; i < count; i++)
            {
                var f = _faces[i];
                float ax = (f.A.X - ox) * ss, ay = (f.A.Y - oy) * ss;
                float bx = (f.B.X - ox) * ss, by = (f.B.Y - oy) * ss;
                float cx2 = (f.Cc.X - ox) * ss, cy2 = (f.Cc.Y - oy) * ss;
                float denom = (by - cy2) * (ax - cx2) +
                              (cx2 - bx) * (ay - cy2);
                if (Math.Abs(denom) < 1e-7f) continue;
                float invDen = 1f / denom;
                int rowStart = Math.Max(y0,
                    (int)MathF.Ceiling(Math.Min(ay, Math.Min(by, cy2)) - 0.5f));
                int rowEnd = Math.Min(y1 - 1,
                    (int)MathF.Floor(Math.Max(ay, Math.Max(by, cy2)) - 0.5f));
                if (rowEnd < rowStart) continue;
                int xs0 = Math.Max(0,
                    (int)MathF.Ceiling(Math.Min(ax, Math.Min(bx, cx2)) - 0.5f));
                int xe0 = Math.Min(w - 1,
                    (int)MathF.Floor(Math.Max(ax, Math.Max(bx, cx2)) - 0.5f));
                // premultiplied vertex colours
                float aA = f.CA.A, aB = f.CB.A, aC = f.CC.A;
                float rA = f.CA.R * aA / 255f, gA = f.CA.G * aA / 255f,
                      bA = f.CA.B * aA / 255f;
                float rB = f.CB.R * aB / 255f, gB = f.CB.G * aB / 255f,
                      bB = f.CB.B * aB / 255f;
                float rC = f.CC.R * aC / 255f, gC = f.CC.G * aC / 255f,
                      bC = f.CC.B * aC / 255f;
                for (int y = rowStart; y <= rowEnd; y++)
                {
                    float py = y + 0.5f;
                    float xMin = float.MaxValue, xMax = float.MinValue;
                    void Edge(float x1, float y1e, float x2, float y2e)
                    {
                        if (py < Math.Min(y1e, y2e) ||
                            py > Math.Max(y1e, y2e)) return;
                        float t = Math.Abs(y2e - y1e) < 1e-6f ? 0
                            : (py - y1e) / (y2e - y1e);
                        float x = x1 + (x2 - x1) * t;
                        if (x < xMin) xMin = x;
                        if (x > xMax) xMax = x;
                    }
                    Edge(ax, ay, bx, by); Edge(bx, by, cx2, cy2);
                    Edge(cx2, cy2, ax, ay);
                    if (xMax < xMin) continue;
                    int xs = Math.Max(xs0, (int)MathF.Ceiling(xMin - 0.5f));
                    int xe = Math.Min(xe0, (int)MathF.Floor(xMax - 0.5f));
                    int o = (y * w + xs) * 4;
                    for (int x = xs; x <= xe; x++, o += 4)
                    {
                        float px = x + 0.5f;
                        float wA = ((by - cy2) * (px - cx2) +
                                    (cx2 - bx) * (py - cy2)) * invDen;
                        float wB = ((cy2 - ay) * (px - cx2) +
                                    (ax - cx2) * (py - cy2)) * invDen;
                        float wC = 1f - wA - wB;
                        float sa = aA * wA + aB * wB + aC * wC;
                        if (sa < 0.5f) continue;
                        float inv = 1f - sa / 255f;
                        buf[o]     = (byte)Math.Clamp(
                            bA * wA + bB * wB + bC * wC + buf[o] * inv, 0, 255);
                        buf[o + 1] = (byte)Math.Clamp(
                            gA * wA + gB * wB + gC * wC + buf[o + 1] * inv, 0, 255);
                        buf[o + 2] = (byte)Math.Clamp(
                            rA * wA + rB * wB + rC * wC + buf[o + 2] * inv, 0, 255);
                        buf[o + 3] = (byte)Math.Clamp(
                            sa + buf[o + 3] * inv, 0, 255);
                    }
                }
            }
        });
        _rasterBmp.SetPixelBytes(buf);
        ds.DrawImage(_rasterBmp,
            new Windows.Foundation.Rect(ox, oy, rw, rh),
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
        int totalTris = mesh.TriangleCount;
        // Adaptive subdivision with RE-SHADED midpoints (interpolated
        // normal+UV), so texture/lighting gradients are smooth inside
        // each triangle (Gouraud), not flat per-face colour. Still
        // frame is static-cached, so it can afford 16x on small meshes
        // and 4x up to ~26k tris (human/earth); moving keeps LOD speed.
        // v5.7 per-pixel interpolation carries the gradient, so
        // subdivision now mainly feeds texture/detail sampling.
        int subLevel = reflection || holo.Wireframe ? 0
            : moving ? (quality == "High" && totalTris <= 12000 ? 1 : 0)
            : quality == "High" ? (totalTris <= 14000 ? 2
                                   : totalTris <= 60000 ? 1 : 0)
            : quality == "Medium" && totalTris <= 16000 ? 1 : 0;
        int subMul = 1 << (2 * subLevel);
        EnsureFaceCapacity(totalTris * subMul);
        float cullArea2 = reflection ? 5f : moving ? 1.6f : 0.16f;

        // per-part face segment offsets for parallel fill
        var offsets = new int[mesh.Parts.Count + 1];
        for (int i = 0; i < mesh.Parts.Count; i++)
            offsets[i + 1] = offsets[i] + mesh.Parts[i].T.Count * subMul;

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
                part.RTCols = new (float, float, float, float)[vc];
            }
            var verts = part.RTVerts; var norms = part.RTNorms!;
            var vpos = part.RTPos!; var vcol = part.RTCols!;
            for (int i = 0; i < vc; i++)
            {
                var srcV = part.V[i] + offset;
                if (holo.IsAvatar && !reflection)
                    srcV = AvatarAnimator.Deform(srcV, holo.AvatarMouth,
                        holo.AvatarHeadYaw, holo.AvatarHeadPitch,
                        holo.AvatarGesture, holo.AvatarBreath);
                verts[i] = Vector3.Transform(srcV, rot);
                var n = i < part.N.Count ? part.N[i] : Vector3.UnitZ;
                norms[i] = Vector3.Normalize(Vector3.TransformNormal(n, rot));
            }
            Color baseCol = part.Base;
            if (holo.Tint is Color tint && part.BaseTexture == null &&
                !part.Unlit && part.FresnelGlow == 0)
            {
                float lum = (baseCol.R + baseCol.G + baseCol.B) / 765f;
                float k = lum < 0.16f ? 0.35f : 0.74f;
                baseCol = Color.FromArgb(255,
                    (byte)(baseCol.R + (tint.R - baseCol.R) * k),
                    (byte)(baseCol.G + (tint.G - baseCol.G) * k),
                    (byte)(baseCol.B + (tint.B - baseCol.B) * k));
            }
            float alphaF = Math.Clamp(part.Alpha * alphaMul *
                (realistic ? 1f : 0.99f), 0, 255);
            for (int i = 0; i < vc; i++)
            {
                var uv = i < part.UV.Count ? part.UV[i] : Vector2.Zero;
                vcol[i] = ShadeVertex(part, baseCol, norms[i], uv, verts[i].Y, realistic, part.V[i]);
                float persp = 1f / (1f - verts[i].Z * 0.13f);
                vpos[i] = new Vector2(cx + verts[i].X * scale * persp,
                                      cy - verts[i].Y * scale * persp * yFlip);
            }
            bool keepTiny = part.Alpha < 210 || part.EmissiveStrength > 0 ||
                            part.FresnelGlow > 0 || part.Unlit;
            // corner carries everything needed to re-shade midpoints
            (Vector2 p, float depth, Vector3 n, Vector2 uv, float y,
             (float r, float g, float b, float a) col, Vector3 obj)
            Corner(int vi) =>
                (vpos[vi], verts[vi].Z, norms[vi],
                 vi < part.UV.Count ? part.UV[vi] : Vector2.Zero,
                 verts[vi].Y, vcol[vi], part.V[vi]);
            (Vector2 p, float depth, Vector3 n, Vector2 uv, float y,
             (float r, float g, float b, float a) col, Vector3 obj) Mid(
                (Vector2 p, float depth, Vector3 n, Vector2 uv, float y,
                 (float r, float g, float b, float a) col, Vector3 obj) x,
                (Vector2 p, float depth, Vector3 n, Vector2 uv, float y,
                 (float r, float g, float b, float a) col, Vector3 obj) y2)
            {
                var n = x.n + y2.n;
                n = n.LengthSquared() > 1e-12f
                    ? Vector3.Normalize(n) : x.n;
                var uv = (x.uv + y2.uv) / 2;
                float wy = (x.y + y2.y) / 2;
                var obj = (x.obj + y2.obj) / 2;
                return ((x.p + y2.p) / 2, (x.depth + y2.depth) / 2, n, uv,
                        wy, ShadeVertex(part, baseCol, n, uv, wy, realistic,
                                        obj), obj);
            }
            void Emit(
                (Vector2 p, float depth, Vector3 n, Vector2 uv, float y,
                 (float r, float g, float b, float a) col, Vector3 obj) x,
                (Vector2 p, float depth, Vector3 n, Vector2 uv, float y,
                 (float r, float g, float b, float a) col, Vector3 obj) y2,
                (Vector2 p, float depth, Vector3 n, Vector2 uv, float y,
                 (float r, float g, float b, float a) col, Vector3 obj) z,
                int level)
            {
                if (level == 0)
                {
                    float aAvg = (x.col.a + y2.col.a + z.col.a) / 3;
                    Color VC((float r, float g, float b, float a) c,
                             float wy) => Color.FromArgb(
                        (byte)Math.Clamp(alphaF * c.a *
                            (reflection
                                ? Math.Clamp(0.35f + wy * 0.45f, 0.12f, 1f)
                                : 1f), 0, 255),
                        (byte)Math.Clamp(c.r, 0, 255),
                        (byte)Math.Clamp(c.g, 0, 255),
                        (byte)Math.Clamp(c.b, 0, 255));
                    _faces[outIdx++] = new Face
                    {
                        A = x.p, B = y2.p, Cc = z.p,
                        Depth = (x.depth + y2.depth + z.depth) / 3,
                        Fill = Color.FromArgb(
                            (byte)Math.Clamp(alphaF * aAvg, 0, 255),
                            (byte)((x.col.r + y2.col.r + z.col.r) / 3),
                            (byte)((x.col.g + y2.col.g + z.col.g) / 3),
                            (byte)((x.col.b + y2.col.b + z.col.b) / 3)),
                        CA = VC(x.col, x.y), CB = VC(y2.col, y2.y),
                        CC = VC(z.col, z.y),
                    };
                    return;
                }
                var mxy = Mid(x, y2); var myz = Mid(y2, z); var mzx = Mid(z, x);
                Emit(x, mxy, mzx, level - 1);
                Emit(mxy, y2, myz, level - 1);
                Emit(mzx, myz, z, level - 1);
                Emit(mxy, myz, mzx, level - 1);
            }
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
                    for (int sIdx = 0; sIdx < subMul; sIdx++)
                        _faces[outIdx++] = new Face { Depth = float.NaN };
                    continue;
                }
                Emit(Corner(ia), Corner(ib), Corner(ic), subLevel);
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
        // v5.7: ALL mesh draws per-pixel rasterized + supersampled.
        // Still High gets 2.2x SS (static-cached once), moving 1.6x,
        // reflection 1.4x, Low 1.25x - quality everywhere, speed kept.
        float ss = reflection ? 1.4f
            : quality == "Low" ? 1.25f
            : moving ? 1.6f
            : quality == "High" ? 2.2f : 1.7f;
        RasterizeFaces(ds, count, ss);
    }
}
