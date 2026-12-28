using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Jarvis.App;

// v2.8 web model library (dynamo idea): unknown hologram object ->
// search free no-key web catalogs -> download .glb -> validate ->
// save into models\library with metadata -> show. Next time offline.
//
// Sources researched 18 Dec 2026:
// - Khronos glTF Sample Assets (GitHub raw + API index): no key.
//   Per-model licences, mostly CC0 / CC-BY; known non-usable models
//   are deny-listed below (Duck SCEA, DamagedHelmet NC, BrainStem
//   Poser, Dragon* Stanford, Sponza CRYENGINE, EnvironmentTest Adobe,
//   PlaysetLightTest NC-SA, VirtualCity testing-only).
// - three.js example models (GitHub raw + API index): no key.
// - Poly Pizza: API needs a free account key -> not used (no key).
// - Poly Haven: no key, CC0, but models are .gltf + external .bin /
//   textures, not single .glb -> not used (glb-only safety rule).
// - Kenney / Quaternius: manual zip packs / via Poly Pizza key ->
//   not used directly.
// v5.8 wider online search (dynamo: object na thakle online search
// dekhabe): any object not in the library is searched online first.
// - 3dassets.dev public search API (no key): CC0-only results,
//   direct CDN .glb, stats checked before download (triangles,
//   size, no Draco/Meshopt), title must really match the object.
// - BabylonJS Assets + NASA 3D Resources GitHub indexes added to
//   the remote index beside Khronos + three.js.
// - Known procedural objects (train/guitar/ship/phone/...) also go
//   online first now; procedural is only the honest fallback.
// Safety: https allowlist hosts only, .glb only, max 30 MB streamed,
// GLB magic/version/length checked, no external buffer/image refs,
// triangle cap, SHA256 + source/licence metadata saved beside model.

public sealed record WebModelEntry(string Name, string Keywords, string Url,
                                   string Source, string License);

public sealed record WebModelResult(bool Ok, string Message, string? Path,
                                    string DisplayName, bool FromCache,
                                    string Source, string License);

public static class WebModels
{
    public const long MaxBytes = 30L * 1024 * 1024;
    public const int MaxTriangles = 450_000;
    static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "raw.githubusercontent.com", "api.github.com", "github.com",
        "3dassets.dev", "cdn.3dassets.dev",
    };
    static readonly HashSet<string> DenyKhronos = new(StringComparer.OrdinalIgnoreCase)
    {
        "Duck", "DamagedHelmet", "BrainStem", "DragonAttenuation", "CesiumMan",
        "DragonDispersion", "Sponza", "EnvironmentTest",
        "PlaysetLightTest", "VirtualCity",
    };
    const string KhronosRaw =
        "https://raw.githubusercontent.com/KhronosGroup/glTF-Sample-Assets/main/Models/";
    const string ThreeRaw =
        "https://raw.githubusercontent.com/mrdoob/three.js/dev/examples/models/gltf/";

    static WebModelEntry Khronos(string name, string kw, string license) => new(
        name, kw, KhronosRaw + name + "/glTF-Binary/" + name + ".glb",
        "Khronos glTF Sample Assets (GitHub)", license);
    static WebModelEntry Three(string name, string kw, string license,
                               string? path = null) => new(
        name, kw, ThreeRaw + (path ?? name + ".glb"),
        "three.js examples (GitHub)", license);

    // Curated no-key catalog (known-good names/licences).
    public static readonly WebModelEntry[] Catalog =
    {
        Khronos("Fox", "fox animal wild", "CC-BY 4.0 (PixelMannen, via Khronos)"),
        Khronos("Avocado", "avocado fruit food", "CC0 1.0 (Microsoft, via Khronos)"),
        Khronos("BoomBox", "boombox boom box radio speaker music stereo", "CC0 1.0 (Microsoft, via Khronos)"),
        Khronos("FlightHelmet", "flight helmet pilot", "CC0 1.0 (Microsoft, via Khronos)"),
        Khronos("WaterBottle", "water bottle drink", "CC0 1.0 (Microsoft, via Khronos)"),
        Khronos("AntiqueCamera", "antique camera old photo", "Per-model licence, see Khronos model README"),
        Khronos("Lantern", "lantern lamp light", "Per-model licence, see Khronos model README"),
        Khronos("CesiumMilkTruck", "milk truck delivery van", "CC-BY 4.0 (Cesium, via Khronos)"),
        Khronos("ToyCar", "toy small miniature", "Per-model licence, see Khronos model README"),
        Khronos("CarConcept", "car sports supercar concept premium detailed vehicle", "CC0 public-domain source (Unity Fan) via Khronos"),
        Khronos("MaterialsVariantsShoe", "shoe sneaker trainer", "Per-model licence, see Khronos model README"),
        Khronos("ChronographWatch", "chronograph watch wristwatch", "Per-model licence, see Khronos model README"),
        Khronos("SheenChair", "armchair sheen chair furniture", "Per-model licence, see Khronos model README"),
        Khronos("DiffuseTransmissionTeacup", "teacup tea cup", "Per-model licence, see Khronos model README"),
        Khronos("StainedGlassLamp", "stained glass lamp", "Per-model licence, see Khronos model README"),
        Khronos("MosquitoInAmber", "mosquito amber insect", "Per-model licence, see Khronos model README"),
        Khronos("BarramundiFish", "fish barramundi sea", "Per-model licence, see Khronos model README"),
        Khronos("Corset", "corset dress clothes", "Per-model licence, see Khronos model README"),
        Three("Horse", "horse animal", "three.js example model (see three.js repo credits)"),
        Three("Flamingo", "flamingo bird pink", "three.js example model (see three.js repo credits)"),
        Three("Parrot", "parrot bird", "three.js example model (see three.js repo credits)"),
        Three("Stork", "stork bird", "three.js example model (see three.js repo credits)"),
        Three("RobotExpressive", "robot expressive dance", "CC0 1.0 (Quaternius, via three.js)",
              "RobotExpressive/RobotExpressive.glb"),
        Three("Soldier", "soldier army military", "three.js example model (see three.js repo credits)"),
        Three("Michelle", "michelle dancer dance", "three.js example model (Mixamo character, see three.js repo credits)"),
        // v3.4 normal people: Microsoft Rocketbox avatars (MIT) via
        // avatar-studio; one GLB carries shirt/tee/trousers outfit
        // variants, GltfLoader selects by cache filename.
        new("NormalMan", "normal man human person shirt pant trousers casual",
            "https://raw.githubusercontent.com/memoriesrohit/avatar-studio/main/models/arjun_smart.glb",
            "Microsoft Rocketbox via avatar-studio (GitHub)", "MIT (Microsoft Rocketbox Avatar Library)"),
        new("NormalWoman", "normal woman girl lady female shirt pant trousers casual",
            "https://raw.githubusercontent.com/memoriesrohit/avatar-studio/main/models/priya_casual.glb",
            "Microsoft Rocketbox via avatar-studio (GitHub)", "MIT (Microsoft Rocketbox Avatar Library)"),
        new("AthleticMan", "athletic man without shirt body sports",
            "https://raw.githubusercontent.com/memoriesrohit/avatar-studio/main/models/arjun_smart.glb",
            "Microsoft Rocketbox via avatar-studio (GitHub)", "MIT (Microsoft Rocketbox Avatar Library)"),
        new("AthleticWoman", "athletic woman without shirt pant sports outfit",
            "https://raw.githubusercontent.com/memoriesrohit/avatar-studio/main/models/priya_casual.glb",
            "Microsoft Rocketbox via avatar-studio (GitHub)", "MIT (Microsoft Rocketbox Avatar Library)"),
        Three("Xbot", "xbot character android", "three.js example model (see three.js repo credits)"),
        Khronos("GlamVelvetSofa", "glam velvet sofa couch furniture",
                "CC-BY 4.0 (Wayfair, via Khronos)"),
        Khronos("Suzanne", "suzanne monkey head ape",
                "Per-model licence, see Khronos model README"),
        Three("LeePerrySmith", "head bust face scan portrait",
              "CC-BY 3.0 (Lee Perry-Smith / Infinite Realities, via three.js)",
              "LeePerrySmith/LeePerrySmith.glb"),
        Three("LittlestTokyo", "littlest tokyo city street japan",
              "CC-BY (Glen Fox, via three.js)"),
        // v5.2 more premium routes from the SAME curated free
        // sources (Khronos sample assets, per-model licence in the
        // model README, saved in metadata on download). If a model
        // is unavailable the procedural fallback below is shown and
        // labelled honestly — never a wrong object.
        Khronos("CesiumAir", "cesium air plane airplane aircraft jet",
                "Per-model licence, see Khronos model README"),
        Khronos("SunglassesKhronos", "sunglasses glasses shades",
                "Per-model licence, see Khronos model README"),
        Khronos("Buggy", "buggy dune offroad",
                "Per-model licence, see Khronos model README"),
        Khronos("DiffuseTransmissionPlant", "plant leaf leaves green",
                "Per-model licence, see Khronos model README"),
        Khronos("GlassVaseFlowers", "vase flowers flower",
                "Per-model licence, see Khronos model README"),
        Khronos("2CylinderEngine", "engine motor cylinder piston",
                "Per-model licence, see Khronos model README"),
        // v5.7 validated NASA Saturn V (927 KB, 34.8k tris, no
        // Draco, no external refs, embedded textures). NASA 3D
        // Resources are free/without copyright; no endorsement.
        new("SaturnV", "saturn rocket nasa spacecraft launch vehicle",
            "https://raw.githubusercontent.com/nasa/NASA-3D-Resources/master/3D%20Models/Saturn%20V/Saturn%20V.glb",
            "NASA 3D Resources (GitHub)",
            "NASA 3D Resources - free and without copyright (NASA usage guidelines apply)"),
        // v5.8 CC0 electric freight locomotive (10,052 tris, 391 KB,
        // KHR_mesh_quantization int16-normalized positions, no Draco,
        // no textures). Page: 3dassets.dev/assets/modern-rail-and-
        // metro-network-electric-freight-locomot-80264a6e
        new("ElectricFreightLocomotive",
            "train locomotive freight electric rail railway",
            "https://cdn.3dassets.dev/assets/13676/v1/model.glb",
            "3dassets.dev (Modern Rail and Metro Network)",
            "CC0 1.0 Universal (3dassets.dev, no attribution required)"),
    };

    // Common objects with a known-good detailed GLB in the catalog:
    // token -> (catalog query, honest label). Checked against catalog
    // keywords so MatchCatalog picks the intended model.
    static readonly Dictionary<string, (string query, string label)>
        PremiumObjects = new()
    {
        ["fox"] = ("fox", "fox"), ["horse"] = ("horse", "horse"),
        ["flamingo"] = ("flamingo", "flamingo"),
        ["parrot"] = ("parrot", "parrot"), ["stork"] = ("stork", "stork"),
        ["fish"] = ("barramundi fish", "fish"),
        ["shoe"] = ("shoe", "shoe"), ["sneaker"] = ("shoe", "sneaker"),
        ["watch"] = ("chronograph watch", "watch"),
        ["wristwatch"] = ("chronograph watch", "watch"),
        ["chair"] = ("sheen chair", "chair"),
        ["armchair"] = ("sheen chair", "armchair"),
        ["sofa"] = ("glam velvet sofa", "sofa"),
        ["couch"] = ("glam velvet sofa", "sofa"),
        ["camera"] = ("antique camera", "camera"),
        ["lamp"] = ("stained glass lamp", "lamp"),
        ["lantern"] = ("lantern", "lantern"),
        ["cup"] = ("teacup", "cup"), ["teacup"] = ("teacup", "teacup"),
        ["mug"] = ("teacup", "cup"),
        ["helmet"] = ("flight helmet", "flight helmet"),
        ["avocado"] = ("avocado", "avocado"),
        ["boombox"] = ("boombox", "boombox"),
        ["speaker"] = ("boombox", "speaker"),
        ["radio"] = ("boombox", "radio"),
        ["bottle"] = ("water bottle", "water bottle"),
        ["truck"] = ("milk truck", "truck"),
        ["van"] = ("milk truck", "delivery van"),
        ["monkey"] = ("suzanne monkey", "monkey head"),
        ["head"] = ("head bust", "head"),
        ["bust"] = ("head bust", "bust"),
        ["city"] = ("littlest tokyo", "city (Littlest Tokyo)"),
        ["tokyo"] = ("littlest tokyo", "Littlest Tokyo"),
        ["mosquito"] = ("mosquito amber", "mosquito in amber"),
        ["dress"] = ("corset dress", "dress"),
        // v5.2 premium GLB routes (existing curated sources only)
        ["plane"] = ("cesium air", "plane"),
        ["airplane"] = ("cesium air", "plane"),
        ["aircraft"] = ("cesium air", "plane"),
        ["jet"] = ("cesium air", "jet plane"),
        ["glasses"] = ("sunglasses", "glasses"),
        ["sunglasses"] = ("sunglasses", "sunglasses"),
        ["buggy"] = ("buggy", "buggy"),
        ["plant"] = ("plant", "plant"),
        ["vase"] = ("vase flowers", "vase with flowers"),
        ["flower"] = ("vase flowers", "flowers in a vase"),
        ["flowers"] = ("vase flowers", "flowers in a vase"),
        ["engine"] = ("engine", "engine"),
        ["rocket"] = ("saturn rocket", "rocket (NASA Saturn V)"),
        ["spacecraft"] = ("saturn rocket", "spacecraft (NASA Saturn V)"),
        ["motor"] = ("engine", "engine"),
        // v5.8 train premium route (CC0 quantized locomotive)
        ["train"] = ("train locomotive", "train (electric freight locomotive)"),
        ["locomotive"] = ("train locomotive", "locomotive"),
        ["railway"] = ("train locomotive", "train (electric freight locomotive)"),
    };

    // ============================================================
    // v5.8.1 GENERAL object intent (dynamo: "bar bar manually add
    // thik na, Jarvis nije bujhuk ami ki chaichi" - do not manually
    // add every object; Jarvis must understand what I want, and
    // adding everything to the library makes file size big).
    // So: NO per-object model routes are needed for a new object.
    // Any visual ask (show / diagram / picture / look like /
    // dekhao, typos, broken grammar, roman Bengali filler, token
    // order) is resolved to a canonical object name with a
    // confidence, then the generic online search below finds a
    // free model for THAT name. A small spelling dictionary of
    // common nouns (text only, no models) + phonetic key + edit
    // distance with first-letter/phonetic guard fixes misspellings
    // (elefant->elephant, dinosor->dinosaur, helcopter->
    // helicopter) while a misspelled proper name can never become
    // a different common noun (iroman -/-> woman: different first
    // letter, different phonetic key, *man proper-name guard).
    // Ambiguous/low-confidence corrections never download junk.
    // ============================================================
    public sealed record ObjectIntent(string Query, string Label,
        double Confidence, bool Branded, string Canonical);

    static readonly HashSet<string> IntentStop = new()
    {
        "settings", "setting", "chat", "core", "weather", "news",
        "time", "date", "agenda", "memory", "memories", "file",
        "files", "folder", "downloads", "desktop", "documents",
        "reminders", "reminder", "notes", "note", "tasks", "skills",
        "plugins", "battery", "volume", "brightness", "theme",
        "avatar", "library", "cache", "model", "models", "objects",
        "object", "hello", "hi", "help", "tools", "status",
        "security", "network", "wifi", "price", "email", "gmail",
        "inbox", "facebook", "instagram", "music", "song", "video",
        "window", "screen", "screenshot", "clipboard", "password",
        "update", "version", "about", "setup", "quit", "lock",
        "shutdown", "restart", "sleep", "mute", "unmute", "timer",
        "alarm", "calendar", "call", "message", "search", "google",
        "online", "website", "app", "apps", "list", "open", "close",
        "hide", "export", "clear", "delete", "forget", "remember",
        "explain", "what", "why", "when", "where", "who", "how",
        "training", "watchlist", "portfolio", "briefing", "named", "history",
        "name", "website", "chart", "graph", "report", "code",
        "tell", "give", "want", "need", "please", "thanks",
    };
    static readonly HashSet<string> IntentFiller = new()
    {
        "a", "an", "the", "me", "my", "amar", "amake", "mujhe",
        "mujko", "ek", "ekta", "ta", "ti", "to", "for", "of",
        "with", "and", "in", "on", "at", "is", "it", "this",
        "that", "does", "do", "did", "look", "looks", "looking",
        "like", "diagram", "picture", "photo", "image", "pic",
        "show", "display", "create", "make", "build", "draw",
        "hologram", "dekhao", "dakhao", "kholo", "chalao", "karo",
        "kor", "dao", "ekhon", "chai", "sir", "jarvis", "please",
        "realistic", "premium", "detailed", "professional", "real",
        "bigger", "smaller", "big", "small", "large", "wireframe",
        "solid", "normal", "style", "3d", "model",
    };
    // Spelling dictionary ONLY (common object/animal/vehicle words,
    // a few KB of text - not models, no file-size growth). Unknown
    // words not in here still pass through for online search.
    static readonly string[] CommonNouns =
    {
        "elephant", "dinosaur", "giraffe", "zebra", "lion", "tiger",
        "leopard", "cheetah", "bear", "wolf", "dog", "cat", "cow",
        "buffalo", "goat", "sheep", "pig", "duck", "chicken", "owl",
        "eagle", "penguin", "shark", "whale", "dolphin", "octopus",
        "turtle", "snake", "frog", "butterfly", "spider", "ant",
        "bee", "dragon", "unicorn", "mermaid", "robot", "android",
        "superhero", "hero", "knight", "armor", "armour", "helmet",
        "sword", "shield", "castle", "house", "building", "bridge",
        "tower", "temple", "mosque", "church", "pyramid", "lighthouse",
        "windmill", "car", "bus", "truck", "train", "plane",
        "airplane", "helicopter", "ship", "boat", "bike", "motorbike",
        "bicycle", "rocket", "satellite", "telescope", "microscope",
        "phone", "laptop", "computer", "camera", "watch", "glasses",
        "chair", "table", "sofa", "bed", "lamp", "cup", "book",
        "guitar", "piano", "violin", "drum", "football", "cricket",
        "tree", "flower", "plant", "mountain", "river", "waterfall",
        "island", "volcano", "earth", "moon", "sun", "mars",
        "jupiter", "saturn", "planet", "galaxy", "star", "heart",
        "brain", "eye", "hand", "skull", "skeleton", "man",
        "woman", "human", "person", "girl", "boy", "soldier",
        "king", "queen", "baby", "doctor", "teacher", "farmer",
        "apple", "banana", "mango", "orange", "grape", "avocado",
        "shoe", "dress", "hat", "bag", "key", "clock", "umbrella",
        "bottle", "box", "cube", "sphere", "cone", "cylinder",
        "taj", "mahal", "solar", "system", "black", "hole",
        "batman", "superman", "spiderman", "hulk", "thor",
    };
    static readonly Dictionary<string, string> IntentAliases = new()
    {
        ["iroman"] = "iron man", ["ironman"] = "iron man",
        ["iornman"] = "iron man", ["iromman"] = "iron man",
        ["spider-man"] = "spiderman", ["super-man"] = "superman",
        ["bat-man"] = "batman", ["tajmahal"] = "taj mahal",
        ["solarsystem"] = "solar system", ["blackhole"] = "black hole",
        ["aeroplane"] = "plane", ["aircraft"] = "plane",
        ["motorcycle"] = "bike", ["bicycle"] = "bike",
        ["mobile"] = "phone", ["smartphone"] = "phone",
        ["globe"] = "earth", ["world"] = "earth",
        ["home"] = "house", ["mug"] = "cup", ["couch"] = "sofa",
        ["lorry"] = "truck", ["boat"] = "ship",
        ["chopper"] = "helicopter", ["spectacles"] = "glasses",
        ["elefant"] = "elephant", ["dinosor"] = "dinosaur",
        ["helcopter"] = "helicopter",
    };
    // Copyrighted characters: exact models are not legally free,
    // so search a generic style and label honestly "X-style".
    static readonly Dictionary<string, (string query, string label)>
        CharacterStyle = new()
    {
        ["iron man"] = ("iron man style armor", "Iron Man-style armor"),
        ["spiderman"] = ("superhero", "Spider-Man-style superhero"),
        ["superman"] = ("superhero", "Superman-style superhero"),
        ["batman"] = ("superhero", "Batman-style superhero"),
        ["hulk"] = ("superhero", "Hulk-style superhero"),
        ["thor"] = ("superhero", "Thor-style superhero"),
        ["captain america"] = ("superhero", "Captain America-style superhero"),
        ["wonder woman"] = ("superhero", "Wonder Woman-style superhero"),
        ["black panther"] = ("superhero", "Black Panther-style superhero"),
        ["deadpool"] = ("superhero", "Deadpool-style superhero"),
        ["wolverine"] = ("superhero", "Wolverine-style superhero"),
    };

    // Phonetic key: ph=f, ck=k, qu=kw, x=ks, z=s, c=k, collapse
    // doubles, drop silent trailing e, drop inner vowels after
    // first letter (elefant/elephant -> elfn t same key).
    public static string PhoneticKey(string w)
    {
        string x = w.ToLowerInvariant()
            .Replace("ph", "f").Replace("ck", "k").Replace("qu", "kw")
            .Replace("x", "ks").Replace("z", "s").Replace("c", "k")
            .Replace("y", "i");
        x = Regex.Replace(x, @"(.)\1+", "$1");
        if (x.Length > 3 && x.EndsWith("e")) x = x[..^1];
        if (x.Length <= 2) return x;
        return x[0] + Regex.Replace(x[1..], "[aeiou]", "");
    }

    static HashSet<string> IntentVocab()
    {
        var v = new HashSet<string>(CommonNouns);
        foreach (string k in MeshLibrary.Builders.Keys)
            foreach (string t in k.Split(' ')) v.Add(t);
        foreach (var e in Catalog)
            foreach (string t in Tokens(e.Name + " " + e.Keywords)) v.Add(t);
        foreach (string k in PremiumObjects.Keys) v.Add(k);
        foreach (string k in BrandFallback.Keys) v.Add(k);
        foreach (string k in CharacterStyle.Keys)
            foreach (string t in k.Split(' ')) v.Add(t);
        v.RemoveWhere(t => t.Length < 3 || IntentStop.Contains(t) ||
                           IntentFiller.Contains(t));
        return v;
    }

    // Correct one token against the spelling dictionary.
    // Returns (word, confidence, ambiguous). Guards: first letter
    // or phonetic key must agree, person nouns need distance 1,
    // *man proper names are never rewritten to a common noun.
    static (string word, double conf, bool ambiguous) CorrectToken(
        string w, HashSet<string> vocab)
    {
        if (vocab.Contains(w)) return (w, 1.0, false);
        if (w.Length > 3 && w.EndsWith("s") &&
            vocab.Contains(w[..^1])) return (w[..^1], 0.95, false);
        if (IntentAliases.TryGetValue(w, out var alias))
            return (alias, 0.95, false);
        if (w.Length > 4 && w.EndsWith("man"))
        {
            // suparman/spidrman -> known character only, else keep
            foreach (string c in new[] { "superman", "spiderman", "batman" })
                if (Fuzzy.Levenshtein(w, c) <= 1) return (c, 0.9, false);
            return (w, 0.8, false); // proper name, search as-is
        }
        string pk = PhoneticKey(w);
        var phon = vocab.Where(v => PhoneticKey(v) == pk &&
                                    v[0] == w[0]).Distinct().ToList();
        if (phon.Count == 1) return (phon[0], 0.9, false);
        if (phon.Count > 1) return (w, 0.4, true);
        int maxDist = w.Length >= 6 ? 2 : w.Length >= 4 ? 1 : 0;
        if (maxDist == 0) return (w, 0.75, false);
        string? best = null; int bestD = int.MaxValue; bool tie = false;
        foreach (string v in vocab)
        {
            if (v[0] != w[0]) continue; // iroman -/-> woman guard
            if (Math.Abs(v.Length - w.Length) > maxDist) continue;
            int d = Fuzzy.Levenshtein(w, v);
            if (d < bestD) { bestD = d; best = v; tie = false; }
            else if (d == bestD && best != v) tie = true;
        }
        if (best == null || bestD > maxDist) return (w, 0.75, false);
        if (tie) return (w, 0.4, true);
        if ((best is "woman" or "man" or "human" or "girl" or "lady"
                or "female" or "person") && bestD > 1)
            return (w, 0.75, false);
        return (best, bestD == 1 ? 0.88 : 0.72, false);
    }

    public static bool IsVisualAsk(string raw)
    {
        string t = " " + Regex.Replace(raw.ToLowerInvariant(),
            @"[^a-z0-9]+", " ") + " ";
        return Regex.IsMatch(t,
            @"\b(show|display|create|make|build|draw|dekhao|dakhao|diagram|picture|photo|image|hologram)\b") ||
            t.Contains(" look like ") || t.Contains(" looks like ") ||
            t.Contains(" lock like ");
    }

    // Resolve any visual ask to a canonical object, or null when
    // it is not an object ask (settings/chat/weather/questions).
    public static ObjectIntent? ResolveObjectIntent(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string low = raw.ToLowerInvariant();
        string[] allTok = Regex.Split(low, @"[^a-z0-9-]+")
            .Where(x => x.Length > 0).ToArray();
        if (allTok.Length == 0) return null;
        bool visual = IsVisualAsk(raw);
        if (!visual && allTok.Any(t => IntentStop.Contains(t)))
            return null;
        // Protected command heads never become holograms:
        // create file / import model / show model / train / scan /
        // send / post / remind / search / open / list ...
        if (allTok[0] is "import" or "train" or "scan" or "send" or
            "post" or "remind" or "search" or "open" or "list" or
            "delete" or "hash" or "encode" or "decode" or "type" or
            "visit" or "read" or "summarize" or "summarise")
            return null;
        if (allTok.Length >= 2 &&
            (allTok[1] is "model" or "file" or "training" or
             "reminder" or "note" or "password" or "website" or
             "chart" or "report" or "code") &&
            (allTok[0] is "show" or "create" or "make" or "build" or
             "display" or "draw"))
            return null;
        var vocab = IntentVocab();
        // Strip filler/question/diagram/show words, keep object words.
        var rest = allTok.Where(t => !IntentFiller.Contains(t) &&
            !IntentStop.Contains(t) &&
            t is not ("red" or "blue" or "green" or "gold" or "golden"
                or "purple" or "cyan" or "white" or "black" or "pink"
                or "silver" or "yellow" or "orange")).ToList();
        // black is part of black hole / black panther: put it back
        if (allTok.Contains("black") &&
            (allTok.Contains("hole") || allTok.Contains("panther")))
            rest.Insert(0, "black");
        if (rest.Count == 0) return null;
        if (rest.Count > 4) rest = rest.Take(4).ToList();
        // Compound joined word: tajmahal / solarsystem / ironman
        string joined = string.Join("", rest);
        string? phrase = null; double conf = 1.0; bool ambiguous = false;
        if (IntentAliases.TryGetValue(joined, out var ja)) phrase = ja;
        else if (rest.Count == 1 &&
                 IntentAliases.TryGetValue(rest[0], out var ra))
            phrase = ra;
        if (phrase == null)
        {
            var corrected = new List<string>();
            foreach (string tok in rest)
            {
                var (word, c, amb) = CorrectToken(tok, vocab);
                corrected.Add(word);
                conf = Math.Min(conf, c);
                ambiguous |= amb;
            }
            phrase = string.Join(" ", corrected);
            // Token order: mahal taj -> taj mahal, system solar ->
            // solar system (known phrase in either order wins).
            if (corrected.Count == 2)
            {
                string rev = corrected[1] + " " + corrected[0];
                bool known(string p) => MeshLibrary.Builders.ContainsKey(p) ||
                    CharacterStyle.ContainsKey(p) ||
                    p is "taj mahal" or "solar system" or "black hole" ||
                    PremiumObjects.ContainsKey(p);
                if (!known(phrase) && known(rev)) phrase = rev;
            }
        }
        phrase = Regex.Replace(phrase.Trim(), @"\s+", " ");
        if (phrase.Length == 0 || phrase == "system") return null;
        bool knownObject = MeshLibrary.Builders.ContainsKey(phrase) ||
            CharacterStyle.ContainsKey(phrase) ||
            PremiumObjects.ContainsKey(phrase) ||
            BrandFallback.ContainsKey(phrase) ||
            phrase.Split(' ').All(t => vocab.Contains(t));
        // Not visual + not a lone known object = normal question /
        // command, never hijack it ("what is elephant", "hello").
        if (!visual && !(allTok.Length <= 3 && knownObject))
            return null;
        if (ambiguous) conf = Math.Min(conf, 0.4);
        if (CharacterStyle.TryGetValue(phrase, out var ch))
            return new ObjectIntent(ch.query, ch.label, conf, true, phrase);
        return new ObjectIntent(phrase, phrase, conf, false, phrase);
    }

    // v5.8.2 intent-first: is this a KNOWN object (library /
    // premium / brand / character / common noun)? Unknown +
    // low confidence must ask, never guess/download junk.
    public static bool IsKnownObject(string phrase)
    {
        string p = phrase.ToLowerInvariant().Trim();
        if (MeshLibrary.Builders.ContainsKey(p) ||
            CharacterStyle.ContainsKey(p) ||
            PremiumObjects.ContainsKey(p) ||
            BrandFallback.ContainsKey(p)) return true;
        var parts = p.Split(' ');
        if (parts.Length > 1)
            return MeshLibrary.Builders.ContainsKey(parts[^1]) ||
                   PremiumObjects.ContainsKey(parts[^1]);
        return IntentVocab().Contains(p);
    }

    public static bool IsIronManIntent(string raw) =>
        ResolveObjectIntent(raw)?.Canonical == "iron man";


    // Objects whose premium version is our textured procedural mesh:
    // never send these to the web catalog (earth/black hole/brain...).
    static bool ProceduralPremium(string[] tok) =>
        tok.Any(x => x is "earth" or "globe" or "world" or "moon" or
            "sun" or "mars" or "jupiter" or "saturn" or "planet" or
            "brain" or "galaxy" or "asteroid" or "blackhole") ||
        (tok.Contains("black") && tok.Contains("hole")) ||
        (tok.Contains("solar") && tok.Contains("system"));

    // "realistic X" -> detailed web GLB first (procedural-premium
    // objects stay procedural; HologramCommands sets realistic mode).
    public static string? RealisticQuery(string t)
    {
        if (!t.Contains("realistic") && !t.Contains("professional") &&
            !t.Contains("detailed") && !t.Contains("real model") &&
            !t.Contains("premium")) return null;
        string[] tok = Regex.Split(t, @"[^a-z0-9]+")
            .Where(x => x.Length > 0).ToArray();
        if (ProceduralPremium(tok)) return null;
        if (t.Contains("car")) return "car concept";
        if (t.Contains("robot")) return "robot expressive";
        // v5.8: train has a CC0 premium model (PremiumObjects);
        // ship/helicopter/house/phone/laptop go through the wider
        // online search (OnlineRoute) with procedural fallback.
        foreach (string x in tok)
            if (PremiumObjects.TryGetValue(x, out var hit)) return hit.query;
        return null;
    }

    // v3.1 premium route (dynamo rejected procedural car): car /
    // sports car / brand / robot show-commands load a REAL detailed
    // GLB (CarConcept CC0 / RobotExpressive CC0), never procedural.
    // three.js ferrari.glb was checked: Draco-compressed + 359k tris,
    // our loader cannot decode Draco, so CarConcept is the premium car.
    public static (string query, string label, bool realistic)? PremiumRoute(string raw)
    {
        string t = raw.ToLowerInvariant().Trim().TrimEnd('.', '!', '?');
        string[] tok = Regex.Split(t, @"[^a-z0-9]+")
            .Where(x => x.Length > 0).ToArray();
        if (tok.Length == 0) return null;
        // v5.8.1 general intent first: iron man / spiderman /
        // diagram / look-like asks resolve generically, never to
        // a wrong common noun (iroman -/-> woman).
        var intent = ResolveObjectIntent(raw);
        bool visual = IsVisualAsk(raw);
        if (intent is { Branded: true })
            return (intent.Query, intent.Label,
                    tok.Any(x => x is "realistic" or "professional"
                        or "detailed" or "premium" or "real"));
        if (tok[0] is "what" or "why" or "how" or "explain" or "who" or
            "when" or "where" or "tell")
        {
            // Question alone never shows a hologram, but a visual
            // ask does: "how does a car look like, show diagram".
            if (!visual) return null;
            // Re-route on the canonical object ("show <object>").
            if (intent != null && intent.Canonical != t)
                return PremiumRoute("show " + intent.Canonical);
            if (intent == null) return null;
        }
        bool verb = visual || tok.Any(x => x is "show" or "create" or "make" or
            "build" or "display" or "draw" or "hologram" or "dekhao" or
            "dakhao" or "kholo" or "open" or "load" or "diagram" or
            "picture" or "photo" or "look" or "looks");
        bool realistic = tok.Any(x => x is "realistic" or "professional"
            or "detailed" or "premium" or "real");
        // earth / black hole / moon / sun / planet / brain / galaxy:
        // premium textured procedural route (HologramCommands), not web.
        // Also stops "human brain" becoming a normal man.
        if (ProceduralPremium(tok)) return null;
        var brands = new Dictionary<string, string>
        {
            ["bmw"] = "BMW-style sports car",
            ["mercedes"] = "Mercedes-style car",
            ["lamborghini"] = "Lamborghini-style sports car",
            ["ferrari"] = "Ferrari-style sports car",
            ["audi"] = "Audi-style car", ["toyota"] = "Toyota-style car",
            ["tesla"] = "Tesla-style electric car",
            ["porsche"] = "Porsche-style sports car",
        };
        string? brand = tok.FirstOrDefault(x => brands.ContainsKey(x));
        bool carWord = brand != null || tok.Any(x => x is "car" or
            "vehicle" or "supercar" or "sports" or "care");
        bool shortPhrase = tok.Length <= 6;
        // v3.4 normal human (dynamo: normal man/woman, shirt pant;
        // soldier/dance models rejected as default). Rocketbox
        // normal man/woman in shirt + pant. "without shirt/pant"
        // = modest athletic outfit only (man: bare torso + trousers;
        // woman: sports tee + trousers), never nude.
        bool womanWord = tok.Any(x => x is "woman" or "girl" or "lady"
            or "female" or "women");
        bool soldierWord = tok.Any(x => x is "soldier" or "army" or "military");
        bool humanWord = womanWord || soldierWord || tok.Any(x => x is "human" or "man"
            or "person" or "people" or "boy" or "michelle");
        if (humanWord && (verb || realistic || shortPhrase || tok.Length <= 8))
        {
            if (soldierWord) return ("soldier", "soldier", realistic);
            if (tok.Contains("michelle")) return ("michelle", "Michelle (dancer)", realistic);
            bool athletic = tok.Contains("without") || tok.Contains("athletic")
                || tok.Contains("sports") || tok.Contains("gym")
                || tok.Contains("bodybuilder") || tok.Contains("muscular");
            if (womanWord)
                return athletic
                    ? ("athletic woman", "athletic woman (sports outfit)", realistic)
                    : ("normal woman", "normal woman (shirt + pant)", realistic);
            return athletic
                ? ("athletic man", "athletic man (without shirt, trousers)", realistic)
                : ("normal man", "normal man (shirt + pant)", realistic);
        }
        if (carWord && (verb || realistic || shortPhrase))
            return ("car concept",
                brand != null ? brands[brand]
                : tok.Contains("sports") || tok.Contains("supercar")
                    ? "sports car" : "car",
                realistic);
        // robot: RobotExpressive GLB rest pose has detached arms
        // (skinning/animation ignored) - procedural robot looks
        // better, so robot stays procedural. Checked render v3.1.1.
        if (tok.Contains("robot")) return null;
        // common objects with a detailed catalog GLB (fox, chair,
        // sofa, watch, camera, lamp, shoe, horse, truck, ...)
        foreach (string x in tok)
            if (PremiumObjects.TryGetValue(x, out var hit) &&
                (verb || realistic || shortPhrase))
                return (hit.query, hit.label, realistic);
        return null;
    }

    // Brand / category fallback: exact brand models are usually not
    // free, so show the closest library object, labelled honestly.
    public static readonly Dictionary<string, (string obj, string label)> BrandFallback = new()
    {
        ["bmw"] = ("car", "BMW-style car"), ["mercedes"] = ("car", "Mercedes-style car"),
        ["lamborghini"] = ("car", "Lamborghini-style sports car"),
        ["ferrari"] = ("car", "Ferrari-style sports car"),
        ["audi"] = ("car", "Audi-style car"), ["toyota"] = ("car", "Toyota-style car"),
        ["tesla"] = ("car", "Tesla-style electric car"),
        ["porsche"] = ("car", "Porsche-style sports car"),
        ["iphone"] = ("phone", "iPhone-style phone"),
        ["samsung"] = ("phone", "Samsung-style phone"),
        ["macbook"] = ("laptop", "MacBook-style laptop"),
        ["ipad"] = ("phone", "iPad-style tablet"),
        ["playstation"] = ("cube", "PlayStation-style console"),
        ["xbox"] = ("cube", "Xbox-style console"),
        ["dragon"] = ("rocket", "dragon (no free model found online, closest hologram)"),
    };

    // Name escape: only [a-z0-9-], capped, never empty/reserved, so a
    // model name can never traverse out of models\\library.
    public static string Slug(string s)
    {
        string slug = Regex.Replace((s ?? "").ToLowerInvariant().Trim(),
            @"[^a-z0-9]+", "-").Trim('-');
        if (slug.Length > 60) slug = slug[..60].Trim('-');
        if (slug.Length == 0 || slug is "con" or "prn" or "aux" or "nul")
            slug = "model";
        return slug;
    }
    public static string SafeLibraryPath(ModelStore models, string query,
        string ext = ".glb")
    {
        string dir = Path.GetFullPath(LibraryDir(models));
        string path = Path.GetFullPath(Path.Combine(dir, Slug(query) + ext));
        if (!path.StartsWith(dir.TrimEnd('\\') + "\\",
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("model path escape blocked");
        return path;
    }

    static string[] Tokens(string s) => Regex.Split(
        Regex.Replace(s, @"(?<=[a-z])(?=[A-Z])", " ").ToLowerInvariant(),
        @"[^a-z0-9]+").Where(t => t.Length > 1).ToArray();

    public static WebModelEntry? MatchCatalog(string query,
                                               IEnumerable<WebModelEntry>? extra = null)
    {
        var q = Tokens(query);
        if (q.Length == 0) return null;
        WebModelEntry? best = null; int bestScore = 0;
        foreach (var e in Catalog.Concat(extra ?? Enumerable.Empty<WebModelEntry>()))
        {
            var words = Tokens(e.Name + " " + e.Keywords);
            // v5.8.1 general junk guard: EVERY query word must be a
            // real word of the model. One shared generic word is
            // not enough ('how woman' must not match NormalWoman,
            // 'iron man style armor' must not match NormalMan).
            if (!q.All(t => words.Contains(t)) && Slug(e.Name) != Slug(query))
                continue;
            int score = 0;
            foreach (string t in q)
                score += 3 + Math.Min(3, words.Count(w => w == t));
            if (Slug(e.Name) == Slug(query)) score += 10;
            // Prefer the tighter name (less unrelated extra words),
            // without letting a toy/basic model tie the premium one.
            score = score * 10 - words.Distinct().Count();
            if (score > bestScore) { bestScore = score; best = e; }
        }
        return bestScore >= 3 ? best : null;
    }

    public static bool HostAllowed(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) &&
        u.Scheme == "https" && u.Port == 443 &&
        string.IsNullOrEmpty(u.UserInfo) && AllowedHosts.Contains(u.Host);

    // GLB validation: magic, version, declared length, JSON chunk,
    // asset 2.0, no external refs, triangle cap. Returns triangles.
    public static (bool ok, string error, int triangles) ValidateGlb(byte[] data)
    {
        if (data.Length < 20 || data.Length > MaxBytes)
            return (false, "size not allowed", 0);
        if (Encoding.ASCII.GetString(data, 0, 4) != "glTF")
            return (false, "not a GLB file", 0);
        if (BitConverter.ToUInt32(data, 4) != 2)
            return (false, "GLB version not 2", 0);
        if (BitConverter.ToUInt32(data, 8) != (uint)data.Length)
            return (false, "GLB length mismatch", 0);
        int jsonLen = BitConverter.ToInt32(data, 12);
        if (jsonLen <= 0 || 20 + jsonLen > data.Length ||
            Encoding.ASCII.GetString(data, 16, 4) != "JSON")
            return (false, "GLB JSON chunk bad", 0);
        try
        {
            using var doc = JsonDocument.Parse(
                Encoding.UTF8.GetString(data, 20, jsonLen));
            var root = doc.RootElement;
            string ver = root.GetProperty("asset").GetProperty("version").GetString() ?? "";
            if (!ver.StartsWith("2")) return (false, "glTF version not 2", 0);
            // KHR_mesh_quantization is supported (v5.8 loader);
            // Draco / Meshopt / KTX2 have no decoder -> refused.
            if (root.TryGetProperty("extensionsRequired", out var extReq) &&
                extReq.EnumerateArray().Any(e =>
                {
                    string x = (e.GetString() ?? "").ToLowerInvariant();
                    return x.Contains("draco") || x.Contains("meshopt") ||
                           x.Contains("ktx2") || x.Contains("basis");
                }))
                return (false, "compressed model (Draco/Meshopt/KTX2) not supported", 0);
            if (root.TryGetProperty("buffers", out var bufs))
                foreach (var b in bufs.EnumerateArray())
                    if (b.TryGetProperty("uri", out var uri) &&
                        !(uri.GetString() ?? "").StartsWith("data:"))
                        return (false, "external buffer reference refused", 0);
            if (root.TryGetProperty("images", out var imgs))
                foreach (var im in imgs.EnumerateArray())
                    if (im.TryGetProperty("uri", out var uri) &&
                        !(uri.GetString() ?? "").StartsWith("data:"))
                        return (false, "external image reference refused", 0);
            long tris = 0;
            var accessors = root.GetProperty("accessors");
            foreach (var mesh in root.GetProperty("meshes").EnumerateArray())
                foreach (var prim in mesh.GetProperty("primitives").EnumerateArray())
                {
                    int accIdx = prim.TryGetProperty("indices", out var ia)
                        ? ia.GetInt32()
                        : prim.GetProperty("attributes").GetProperty("POSITION").GetInt32();
                    if (accIdx < 0 || accIdx >= accessors.GetArrayLength())
                        return (false, "bad accessor index", 0);
                    long accCount = accessors[accIdx]
                        .GetProperty("count").GetInt64();
                    if (accCount < 0)
                        return (false, "bad accessor count", 0);
                    tris += accCount / 3;
                    if (tris > MaxTriangles)
                        return (false, "model too complex (triangle cap)", 0);
                }
            if (tris == 0) return (false, "no triangles", 0);
            return (true, "", (int)tris);
        }
        catch (Exception ex) { return (false, "GLB parse failed: " + ex.Message, 0); }
    }

    static HttpClient Client() => SsrfGuard.PinnedClient(45);

    static async Task<byte[]?> GetBytesAsync(string url, long cap,
                                             CancellationToken ct)
    {
        using var http = Client();
        for (int hop = 0; hop < 4; hop++)
        {
            if (!HostAllowed(url)) return null;
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("JarvisNew/3.4 (personal hologram library)");
            req.Headers.Accept.ParseAdd("application/octet-stream, application/json");
            using var resp = await http.SendAsync(req,
                HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode is >= 300 and < 400 &&
                resp.Headers.Location != null)
            { url = new Uri(new Uri(url), resp.Headers.Location).ToString(); continue; }
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength is long len && len > cap)
                return null;
            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buf = new byte[65536]; int n;
            while ((n = await stream.ReadAsync(buf, ct)) > 0)
            {
                if (ms.Length + n > cap) return null;
                ms.Write(buf, 0, n);
            }
            return ms.ToArray();
        }
        return null;
    }

    // Live remote indexes (GitHub API, no key): Khronos model folders +
    // three.js gltf files. Names only; download URL is constructed on
    // the allowlisted raw host, never taken from the response.
    static async Task<List<WebModelEntry>> RemoteIndexAsync(CancellationToken ct)
    {
        var list = new List<WebModelEntry>();
        try
        {
            var bytes = await GetBytesAsync(
                "https://api.github.com/repos/KhronosGroup/glTF-Sample-Assets/contents/Models",
                4 * 1024 * 1024, ct);
            if (bytes != null)
            {
                using var doc = JsonDocument.Parse(bytes);
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    string name = item.GetProperty("name").GetString() ?? "";
                    string type = item.TryGetProperty("type", out var t)
                        ? t.GetString() ?? "" : "";
                    if (type == "dir" && name.Length > 0 && !DenyKhronos.Contains(name))
                        list.Add(Khronos(name, "",
                            "Per-model licence, see Khronos model README"));
                }
            }
        }
        catch { }
        try
        {
            var bytes = await GetBytesAsync(
                "https://api.github.com/repos/mrdoob/three.js/contents/examples/models/gltf",
                4 * 1024 * 1024, ct);
            if (bytes != null)
            {
                using var doc = JsonDocument.Parse(bytes);
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    string name = item.GetProperty("name").GetString() ?? "";
                    if (name.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
                        list.Add(Three(Path.GetFileNameWithoutExtension(name), "",
                            "three.js example model (see three.js repo credits)", name));
                }
            }
        }
        catch { }
        // v5.8 BabylonJS Assets: top-level .glb files in meshes/.
        try
        {
            var bytes = await GetBytesAsync(
                "https://api.github.com/repos/BabylonJS/Assets/contents/meshes",
                4 * 1024 * 1024, ct);
            if (bytes != null)
            {
                using var doc = JsonDocument.Parse(bytes);
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    string name = item.GetProperty("name").GetString() ?? "";
                    string type = item.TryGetProperty("type", out var bt)
                        ? bt.GetString() ?? "" : "";
                    if (type == "file" &&
                        name.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("Test", StringComparison.OrdinalIgnoreCase))
                        list.Add(new WebModelEntry(
                            Path.GetFileNameWithoutExtension(name), "",
                            "https://raw.githubusercontent.com/BabylonJS/Assets/master/meshes/" +
                                Uri.EscapeDataString(name),
                            "BabylonJS Assets (GitHub)",
                            "Per-asset licence, see BabylonJS Assets repo"));
                }
            }
        }
        catch { }
        // v5.8 NASA 3D Resources index: one folder per model, the
        // .glb normally shares the folder name (Saturn V pattern).
        // A wrong guess 404s and FetchAsync tries the next source.
        try
        {
            var bytes = await GetBytesAsync(
                "https://api.github.com/repos/nasa/NASA-3D-Resources/contents/3D%20Models",
                4 * 1024 * 1024, ct);
            if (bytes != null)
            {
                using var doc = JsonDocument.Parse(bytes);
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    string name = item.GetProperty("name").GetString() ?? "";
                    string type = item.TryGetProperty("type", out var nt)
                        ? nt.GetString() ?? "" : "";
                    if (type == "dir" && name.Length > 0)
                        list.Add(new WebModelEntry(name, name,
                            "https://raw.githubusercontent.com/nasa/NASA-3D-Resources/master/3D%20Models/" +
                                Uri.EscapeDataString(name) + "/" +
                                Uri.EscapeDataString(name) + ".glb",
                            "NASA 3D Resources (GitHub)",
                            "NASA 3D Resources - free and without copyright (NASA usage guidelines apply)"));
                }
            }
        }
        catch { }
        return list;
    }

    // v5.8 online search: 3dassets.dev public API (no key). CC0
    // only, direct CDN .glb on the allowlisted host, stats checked
    // pre-download, and the title must contain the object words so
    // a scene/kit/egg/seal never poses as the asked object.
    public static List<WebModelEntry> RankAssetsDev(string query, string json)
    {
        var scored = new List<(int score, WebModelEntry entry)>();
        string[] q = Tokens(query);
        if (q.Length == 0) return new();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array) return new();
            foreach (var item in data.EnumerateArray())
            {
                string title = item.TryGetProperty("title", out var ti)
                    ? ti.GetString() ?? "" : "";
                // Real title is before the "(Pack Name)" suffix.
                string main = title.Split('(')[0].Trim();
                string[] words = Tokens(main);
                if (words.Length == 0) continue;
                // Every query word must be a whole title word.
                if (!q.All(w => words.Contains(w))) continue;
                string lic = item.TryGetProperty("license", out var li) &&
                    li.TryGetProperty("slug", out var ls)
                    ? ls.GetString() ?? "" : "";
                if (lic != "cc0-1.0") continue;
                string cdn = item.TryGetProperty("cdnUrl", out var cu)
                    ? cu.GetString() ?? "" : "";
                if (!HostAllowed(cdn) ||
                    !cdn.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
                    continue;
                long tris = 0, size = 0; bool draco = true, meshopt = true;
                if (item.TryGetProperty("stats", out var st))
                {
                    if (st.TryGetProperty("triangles", out var tr)) tris = tr.GetInt64();
                    if (st.TryGetProperty("fileSize", out var fs)) size = fs.GetInt64();
                    draco = st.TryGetProperty("hasDraco", out var hd) && hd.GetBoolean();
                    meshopt = st.TryGetProperty("hasMeshopt", out var hm) && hm.GetBoolean();
                }
                if (draco || meshopt || tris < 80 || tris > MaxTriangles ||
                    size <= 0 || size > MaxBytes) continue;
                string cat = item.TryGetProperty("category", out var ca) &&
                    ca.TryGetProperty("slug", out var cs)
                    ? cs.GetString() ?? "" : "";
                int score = 100;
                string mainLow = main.ToLowerInvariant();
                if (mainLow.StartsWith(string.Join(" ", q))) score += 40;
                if (mainLow.Contains(string.Join(" ", q))) score += 25;
                score -= Math.Max(0, words.Length - q.Length) * 6;
                // Scenes/kits/rooms are not the single object.
                if (cat is "environments" or "scenes") score -= 60;
                foreach (string bad in new[] { "scene", "kit", "set",
                        "room", "interior", "cove", "camp", "nest",
                        "egg", "seal", "sign", "poster", "icon" })
                    if (words.Contains(bad) && !q.Contains(bad)) score -= 80;
                // Prefer a detailed but light model (library size
                // control starts at candidate choice, v5.8.1).
                if (tris >= 800 && tris <= 120_000) score += 15;
                if (tris > 250_000) score -= 20;
                if (size < 1024 * 1024) score += 10;
                else if (size < 5 * 1024 * 1024) score += 5;
                else if (size > 15 * 1024 * 1024) score -= 12;
                string slug = item.TryGetProperty("slug", out var sl)
                    ? sl.GetString() ?? main : main;
                scored.Add((score, new WebModelEntry(main,
                    string.Join(" ", words), cdn,
                    "3dassets.dev online search (" + slug + ")",
                    "CC0 1.0 Universal (3dassets.dev, no attribution required)")));
            }
        }
        catch { return new(); }
        return scored.Where(s => s.score >= 90)
                     .OrderByDescending(s => s.score)
                     .Select(s => s.entry).Take(4).ToList();
    }

    static async Task<List<WebModelEntry>> SearchAssetsDevAsync(
        string query, CancellationToken ct)
    {
        try
        {
            string url = "https://3dassets.dev/api/v1/assets?q=" +
                Uri.EscapeDataString(query) + "&limit=12";
            var bytes = await GetBytesAsync(url, 4 * 1024 * 1024, ct);
            if (bytes == null) return new();
            return RankAssetsDev(query, Encoding.UTF8.GetString(bytes));
        }
        catch { return new(); }
    }

    // v5.8: known procedural objects also search online first
    // (dynamo order). Abstract/space/body objects stay procedural
    // premium; car/human/robot/premium routes run before this.
    static readonly HashSet<string> StayProcedural = new()
    {
        "earth", "globe", "world", "moon", "sun", "mars", "jupiter",
        "saturn", "planet", "brain", "galaxy", "asteroid",
        "black hole", "solar system", "cube", "sphere", "torus",
        "star", "dna", "atom", "music note", "taj mahal", "robot",
        "car", "rocket",
    };
    public static (string query, string label)? OnlineRoute(string raw)
    {
        string t = raw.ToLowerInvariant().Trim().TrimEnd('.', '!', '?');
        string[] tok = Regex.Split(t, @"[^a-z0-9]+")
            .Where(x => x.Length > 0).ToArray();
        if (tok.Length == 0 || tok.Length > 12) return null;
        // v5.8.1: canonical object from general intent (typos /
        // diagram / look-like / token order all handled there).
        var intent = ResolveObjectIntent(raw);
        if (intent == null || intent.Confidence < 0.65) return null;
        string[] ct = intent.Canonical.Split(' ');
        if (ct.Length == 1 && MeshLibrary.Builders.ContainsKey(ct[0]) &&
            !StayProcedural.Contains(ct[0]))
            return (ct[0], ct[0]);
        if (MeshLibrary.Builders.ContainsKey(intent.Canonical) &&
            !StayProcedural.Contains(intent.Canonical))
            return (intent.Canonical, intent.Canonical);
        bool verb = IsVisualAsk(raw);
        if (!verb && tok.Length > 3) return null;
        tok = ct;
        // Longest builder name present as whole words wins.
        string? best = null;
        foreach (string name in MeshLibrary.Builders.Keys)
        {
            if (StayProcedural.Contains(name)) continue;
            string[] nw = name.Split(' ');
            for (int i = 0; i + nw.Length <= tok.Length; i++)
                if (tok.Skip(i).Take(nw.Length).SequenceEqual(nw) &&
                    (best == null || name.Length > best.Length))
                    best = name;
        }
        return best == null ? null : (best, best);
    }

    // ============================================================
    // v5.8.1 library size control (dynamo: sob library add korle
    // file size boro - adding everything makes file size big).
    // Downloaded models live in models\library with metadata.
    // Cap: HologramSettings.LibraryCapMB (default 500 MB) and
    // LibraryMaxItems (default 60), both editable in Settings.
    // Over cap -> LRU delete oldest/least-used DOWNLOADED models
    // only. Never deleted: pinned (metadata pinned=true), the
    // avatar normal-man/woman, user-imported models (they live in
    // models\ root, not library\), built-in procedural objects
    // (code, no file). Dedupe: same model + same SHA256 under a
    // second name becomes a tiny alias .json, no second copy.
    // ============================================================
    static readonly HashSet<string> ProtectedSlugs = new()
        { "normal-man", "normal-woman" };

    static JsonObject? ReadMeta(string metaPath)
    {
        try
        {
            if (!File.Exists(metaPath)) return null;
            return JsonNode.Parse(File.ReadAllText(metaPath)) as JsonObject;
        }
        catch { return null; }
    }
    static void WriteMeta(string metaPath, JsonObject meta) =>
        File.WriteAllText(metaPath, meta.ToJsonString(
            new JsonSerializerOptions { WriteIndented = true }));

    public static (long bytes, int count) LibraryStats(ModelStore models)
    {
        string dir = LibraryDir(models);
        if (!Directory.Exists(dir)) return (0, 0);
        var files = Directory.GetFiles(dir, "*.glb");
        return (files.Sum(f => new FileInfo(f).Length), files.Length);
    }
    public static string LibraryStatusText(ModelStore models,
        HologramSettings? settings = null)
    {
        settings ??= HologramSettings.Load();
        var (bytes, count) = LibraryStats(models);
        return $"Hologram library: {count}/{settings.LibraryMaxItems} stored, " +
               $"{bytes / 1048576.0:F1} MB of {settings.LibraryCapMB} MB size guard. " +
               "Beyond cap new models are temporary only (not saved). " +
               "Say 'clear model cache' to remove downloaded models " +
               "(pinned/imported/built-in stay).";
    }

    static bool IsPinned(string dir, string slug)
    {
        if (ProtectedSlugs.Contains(slug)) return true;
        var meta = ReadMeta(Path.Combine(dir, slug + ".json"));
        return meta?["pinned"]?.GetValue<bool>() == true;
    }
    static DateTime LastUsed(string dir, string slug, string glbPath)
    {
        var meta = ReadMeta(Path.Combine(dir, slug + ".json"));
        string? s = meta?["lastUsedUtc"]?.GetValue<string>() ??
                    meta?["downloadedUtc"]?.GetValue<string>();
        if (s != null && DateTime.TryParse(s, null,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out var dt)) return dt.ToUniversalTime();
        return File.GetLastWriteTimeUtc(glbPath);
    }
    public static void TouchLibrary(ModelStore models, string query)
    {
        try
        {
            string dir = LibraryDir(models);
            string slug = Slug(query);
            string mp = Path.Combine(dir, slug + ".json");
            var meta = ReadMeta(mp) ?? new JsonObject { ["name"] = query };
            meta["lastUsedUtc"] = DateTime.UtcNow.ToString("o");
            int uses = 0;
            try { uses = meta["useCount"]?.GetValue<int>() ?? 0; } catch { }
            meta["useCount"] = uses + 1;
            Directory.CreateDirectory(dir);
            WriteMeta(mp, meta);
        }
        catch { }
    }

    // Delete LRU downloaded models until under cap. Returns count
    // deleted. keepSlug (just downloaded/shown) is never deleted.
    public static int EnforceLibraryCap(ModelStore models,
        HologramSettings? settings = null, string? keepSlug = null)
    {
        settings ??= HologramSettings.Load();
        long capBytes = Math.Max(1, settings.LibraryCapMB) * 1048576L;
        int capItems = Math.Max(1, settings.LibraryMaxItems);
        string dir = LibraryDir(models);
        if (!Directory.Exists(dir)) return 0;
        int deleted = 0;
        while (true)
        {
            var files = Directory.GetFiles(dir, "*.glb")
                .Select(f => (path: f,
                              slug: Path.GetFileNameWithoutExtension(f),
                              bytes: new FileInfo(f).Length))
                .ToList();
            long total = files.Sum(f => f.bytes);
            if (total <= capBytes && files.Count <= capItems) break;
            var victim = files
                .Where(f => f.slug != keepSlug && !IsPinned(dir, f.slug))
                .OrderBy(f => LastUsed(dir, f.slug, f.path))
                .ThenByDescending(f => f.bytes)
                .FirstOrDefault();
            if (victim.path == null) break; // only pinned/keep left
            try
            {
                File.Delete(victim.path);
                string mp = Path.Combine(dir, victim.slug + ".json");
                if (File.Exists(mp)) File.Delete(mp);
                deleted++;
            }
            catch { break; }
        }
        return deleted;
    }

    // Clear downloaded cache only (pinned/avatar stay; imported
    // models in models\ root and built-in objects untouched).
    public static int ClearDownloadedLibrary(ModelStore models)
    {
        ClearTempModels(models);
        string dir = LibraryDir(models);
        if (!Directory.Exists(dir)) return 0;
        int deleted = 0;
        foreach (string f in Directory.GetFiles(dir, "*.glb"))
        {
            string slug = Path.GetFileNameWithoutExtension(f);
            if (IsPinned(dir, slug)) continue;
            try
            {
                File.Delete(f);
                string mp = Path.Combine(dir, slug + ".json");
                if (File.Exists(mp)) File.Delete(mp);
                deleted++;
            }
            catch { }
        }
        // orphan alias metadata with no model file
        foreach (string mp in Directory.GetFiles(dir, "*.json"))
        {
            string slug = Path.GetFileNameWithoutExtension(mp);
            if (!IsPinned(dir, slug) &&
                !File.Exists(Path.Combine(dir, slug + ".glb")))
                try { File.Delete(mp); } catch { }
        }
        return deleted;
    }

    // Clean canonical query: strip question/show/diagram filler so
    // a garbage name like 'how-woman' can never be created again.
    public static string CleanFetchQuery(string query)
    {
        var tok = Regex.Split((query ?? "").ToLowerInvariant(),
                @"[^a-z0-9-]+").Where(x => x.Length > 0)
            .Where(x => x is not ("how" or "what" or "why" or "show"
                or "diagram" or "picture" or "photo" or "image"
                or "look" or "looks" or "like" or "me" or "a" or "an"
                or "the" or "please" or "dekhao" or "dakhao"))
            .ToArray();
        return string.Join(" ", tok).Trim();
    }

    public static string LibraryDir(ModelStore models) =>
        Path.Combine(models.Dir, "library");

    public static string? CachedPath(ModelStore models, string query)
    {
        string p = SafeLibraryPath(models, query);
        if (File.Exists(p)) return p;
        // dedupe alias: slug.json -> aliasOf another slug's file
        var meta = ReadMeta(Path.Combine(LibraryDir(models),
                                         Slug(query) + ".json"));
        string? alias = null;
        try { alias = meta?["aliasOf"]?.GetValue<string>(); } catch { }
        if (!string.IsNullOrEmpty(alias))
        {
            string ap = SafeLibraryPath(models, alias);
            if (File.Exists(ap)) return ap;
        }
        return null;
    }

    // Save already-downloaded bytes after validation + metadata.
    // v5.8.2: beyond 250 cap or poor quality (<300 triangles) the
    // model is TEMPORARY only: shown, never saved to library,
    // cleared on close / clear model cache.
    public static string TempDir(ModelStore models) =>
        Path.Combine(models.Dir, "temp");
    public static int ClearTempModels(ModelStore models)
    {
        int n = 0;
        try
        {
            string dir = TempDir(models);
            if (Directory.Exists(dir))
                foreach (string f in Directory.GetFiles(dir))
                { try { File.Delete(f); n++; } catch { } }
        }
        catch { }
        return n;
    }
    public static WebModelResult SaveValidated(ModelStore models, string query,
        WebModelEntry entry, byte[] data, HologramSettings? settings = null)
    {
        query = CleanFetchQuery(query);
        if (query.Length == 0)
            return new(false, "No clear object name, Sir. Nothing downloaded.",
                       null, query, false, entry.Source, entry.License);
        var (ok, error, tris) = ValidateGlb(data);
        if (!ok)
            return new(false, "Downloaded model refused: " + error + ".", null,
                       query, false, entry.Source, entry.License);
        settings ??= HologramSettings.Load();
        string slug0 = Slug(query);
        var (libBytes, libCount) = LibraryStats(models);
        bool alreadyStored = File.Exists(
            Path.Combine(LibraryDir(models), slug0 + ".glb"));
        if (!alreadyStored &&
            (tris < 300 || libCount >= settings.LibraryMaxItems ||
             libBytes + data.Length >
                 (long)settings.LibraryCapMB * 1048576))
        {
            string tdir = TempDir(models);
            Directory.CreateDirectory(tdir);
            string tpath = Path.Combine(tdir, slug0 + ".glb");
            File.WriteAllBytes(tpath, data);
            string why = tris < 300
                ? "quality low hai, library me save nahi kiya"
                : $"library full hai ({libCount}/{settings.LibraryMaxItems}), temporary dikha raha hu, save nahi kiya";
            return new(true,
                $"Found {entry.Name} on the web, Sir ({tris} triangles). " +
                why + ". Source: " + entry.Source +
                ". Licence: " + entry.License + ".",
                tpath, slug0, false, entry.Source, entry.License);
        }
        string dir = LibraryDir(models);
        Directory.CreateDirectory(dir);
        string slug = Slug(query);
        string path = SafeLibraryPath(models, query);
        string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        string now = DateTime.UtcNow.ToString("o");
        // Dedupe: same model + same hash already in library under
        // another name -> alias metadata only, no second copy.
        // (normal-man/athletic-man share bytes but are different
        // outfit variants selected by filename, so model name must
        // also match before aliasing.)
        foreach (string mp in Directory.GetFiles(dir, "*.json"))
        {
            string other = Path.GetFileNameWithoutExtension(mp);
            if (other == slug) continue;
            var om = ReadMeta(mp);
            string? oSha = null, oModel = null;
            try
            {
                oSha = om?["sha256"]?.GetValue<string>();
                oModel = om?["model"]?.GetValue<string>();
            }
            catch { }
            if (oSha == sha && oModel == entry.Name &&
                File.Exists(Path.Combine(dir, other + ".glb")))
            {
                var ameta = new JsonObject
                {
                    ["name"] = query, ["model"] = entry.Name,
                    ["source"] = entry.Source, ["url"] = entry.Url,
                    ["license"] = entry.License, ["sha256"] = sha,
                    ["bytes"] = data.Length, ["triangles"] = tris,
                    ["downloadedUtc"] = now, ["lastUsedUtc"] = now,
                    ["useCount"] = 1, ["pinned"] = false,
                    ["aliasOf"] = other,
                };
                WriteMeta(Path.Combine(dir, slug + ".json"), ameta);
                return new(true,
                    $"Found {entry.Name} on the web, Sir. Already in your " +
                    $"library as '{other}', so no duplicate download. " +
                    $"Source: {entry.Source}. Licence: {entry.License}.",
                    Path.Combine(dir, other + ".glb"), slug, true,
                    entry.Source, entry.License);
            }
        }
        string tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, path, overwrite: true);
        var meta = new JsonObject
        {
            ["name"] = query, ["model"] = entry.Name,
            ["source"] = entry.Source, ["url"] = entry.Url,
            ["license"] = entry.License, ["sha256"] = sha,
            ["bytes"] = data.Length, ["triangles"] = tris,
            ["downloadedUtc"] = now, ["lastUsedUtc"] = now,
            ["useCount"] = 1, ["pinned"] = false,
        };
        WriteMeta(Path.Combine(dir, slug + ".json"), meta);
        int evicted = EnforceLibraryCap(models, settings, keepSlug: slug);
        return new(true,
            $"Found {entry.Name} on the web, Sir. Downloaded and added to " +
            $"your library as '{slug}' ({data.Length / 1024} KB, {tris} triangles). " +
            $"Source: {entry.Source}. Licence: {entry.License}. " +
            "Next time it opens offline, no download." +
            (evicted > 0
                ? $" Library cap: removed {evicted} old unused model(s)."
                : ""),
            path, slug, false, entry.Source, entry.License);
    }

    // Offline/download-failed fallback: write the upgraded procedural
    // mesh as a real GLB (materials+textures preserved by WriteGlb)
    // so the user sees the right object, never a wrong placeholder.
    // Metadata model="procedural-fallback" so the next online ask
    // retries the real web model instead of caching the fallback.
    static readonly Dictionary<string, string> ProceduralFallback = new()
    {
        ["car-concept"] = "car", ["sheen-chair"] = "chair",
        ["glam-velvet-sofa"] = "sofa", ["antique-camera"] = "camera",
        ["stained-glass-lamp"] = "lamp", ["lantern"] = "lamp",
        ["teacup"] = "cup", ["chronograph-watch"] = "watch",
        ["milk-truck"] = "truck", ["robot-expressive"] = "robot",
        ["soldier"] = "robot", ["michelle"] = "robot",
        ["normal-man"] = "robot", ["normal-woman"] = "robot",
        ["athletic-man"] = "robot", ["athletic-woman"] = "robot",
        ["earth"] = "earth", ["black-hole"] = "black hole",
        ["moon"] = "moon", ["sun"] = "sun", ["brain"] = "brain",
        ["planet"] = "planet", ["galaxy"] = "galaxy",
        // closest procedural stand-in for every premium GLB route, so
        // a failed download never shows a wrong object (e.g. a car)
        ["fox"] = "penguin", ["horse"] = "penguin",
        ["flamingo"] = "penguin", ["parrot"] = "penguin",
        ["stork"] = "penguin", ["barramundi-fish"] = "penguin",
        ["shoe"] = "cube", ["flight-helmet"] = "shield",
        ["avocado"] = "sphere", ["boombox"] = "cube",
        ["water-bottle"] = "cup", ["suzanne-monkey"] = "penguin",
        ["head-bust"] = "robot", ["littlest-tokyo"] = "house",
        ["mosquito-amber"] = "atom", ["corset-dress"] = "sofa",
        // v5.2 routes: exact procedural stand-in per premium query
        ["cesium-air"] = "plane", ["sunglasses"] = "glasses",
        ["iron-man-style-armor"] = "armor", ["superhero"] = "robot",
        ["armor"] = "armor",
        ["buggy"] = "car", ["plant"] = "tree",
        ["vase-flowers"] = "cup", ["engine"] = "cube",
    };

    static WebModelResult? TryProceduralFallback(ModelStore models,
        string query, string reason)
    {
        query = CleanFetchQuery(query);
        string slug = Slug(query);
        if (query.Length == 0)
            return new(false,
                "No clear object name, Sir. Nothing downloaded.",
                null, slug, false, "", "");
        if (!ProceduralFallback.TryGetValue(slug, out string? obj))
        {
            // v5.8: any known builder object is its own fallback
            // (train/guitar/ship/phone/...), never a wrong object.
            string asName = slug.Replace('-', ' ');
            if (MeshLibrary.Builders.ContainsKey(asName)) obj = asName;
            else if (slug == "train-locomotive") obj = "train";
            else return null;
        }
        if (!MeshLibrary.Builders.ContainsKey(obj)) return null;
        try
        {
            string dir = LibraryDir(models);
            Directory.CreateDirectory(dir);
            string path = SafeLibraryPath(models, query);
            var mesh = MeshLibrary.Build(obj);
            GltfLoader.WriteGlb(mesh, path);
            var meta = new JsonObject
            {
                ["name"] = query, ["model"] = "procedural-fallback",
                ["source"] = "Jarvis procedural premium",
                ["url"] = "", ["license"] = "Jarvis built-in",
                ["sha256"] = "", ["bytes"] = new FileInfo(path).Length,
                ["triangles"] = mesh.TriangleCount,
                ["downloadedUtc"] = DateTime.UtcNow.ToString("o"),
                ["lastUsedUtc"] = DateTime.UtcNow.ToString("o"),
                ["useCount"] = 1, ["pinned"] = false,
            };
            WriteMeta(Path.Combine(dir, slug + ".json"), meta);
            EnforceLibraryCap(models, keepSlug: slug);
            return new(true,
                reason + $" Showing premium procedural {obj} for now, Sir. " +
                "Ask again with internet for the real detailed model.",
                path, slug, false, "Jarvis procedural premium",
                "Jarvis built-in");
        }
        catch { return null; }
    }

    public static async Task<WebModelResult> FetchAsync(string query,
        ModelStore models, Action<string>? progress = null,
        CancellationToken ct = default)
    {
        string slug = Slug(query);
        // v3.1 cache self-heal: old catalog matched ToyCar for
        // 'car concept'; if metadata model != current catalog match,
        // ignore the poisoned cache and download the right model.
        if (CachedPath(models, query) is string stale)
        {
            try
            {
                string metaPath = Path.Combine(LibraryDir(models), slug + ".json");
                var want = MatchCatalog(query);
                if (want != null && File.Exists(metaPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
                    string have = doc.RootElement.TryGetProperty("model", out var mv)
                        ? mv.GetString() ?? "" : "";
                    if ((have == "procedural-fallback" ||
                        (have.Length > 0 && have != want.Name)) &&
                        Path.GetFileNameWithoutExtension(stale) == slug)
                    {
                        File.Delete(stale);
                        File.Delete(metaPath);
                    }
                }
            }
            catch { }
        }
        if (CachedPath(models, query) is string cached)
        {
            bool fallbackCache = false;
            try
            {
                string mp = Path.Combine(LibraryDir(models), slug + ".json");
                fallbackCache = File.Exists(mp) &&
                    File.ReadAllText(mp).Contains("procedural-fallback");
            }
            catch { }
            if (!fallbackCache)
            {
                TouchLibrary(models, query);
                return new(true,
                    $"Showing {slug} from your library, Sir (downloaded before, offline).",
                    cached, slug, true, "your library", "");
            }
            // fallback cache: fall through and retry the web model;
            // if still offline, TryProceduralFallback rewrites it.
        }
        progress?.Invoke($"Searching online for {query} model, Sir…");
        // Candidate order: curated catalog -> 3dassets.dev CC0
        // search -> wider GitHub indexes (Khronos/three/Babylon/
        // NASA). Each candidate is downloaded + validated; a bad
        // or missing file falls through to the next source, never
        // a fake claim. Max 5 download attempts.
        var candidates = new List<WebModelEntry>();
        var curated = MatchCatalog(query);
        if (curated != null) candidates.Add(curated);
        // Generic online search for the canonical name. Branded /
        // copyrighted asks search a generic style instead (exact
        // Marvel/DC models are not legally free) and the result is
        // labelled "X-style", never fake-claimed as exact.
        string[] searchTerms = slug switch
        {
            "iron-man-style-armor" => new[]
                { "armored robot", "robot armor", "iron armor",
                  "armored man", "armor robot" },
            "superhero" => new[]
                { "superhero", "hero character", "caped hero" },
            _ => new[] { query },
        };
        foreach (string term in searchTerms)
        {
            foreach (var e in await SearchAssetsDevAsync(term, ct))
            {
                string title = e.Name.ToLowerInvariant();
                if (slug == "iron-man-style-armor" &&
                    (!Regex.IsMatch(title, @"armor|armour|robot|mech") ||
                     Regex.IsMatch(title,
                         @"helmet|sword|shield|gauntlet|chestplate|boots|gloves|piece")))
                    continue;
                if (slug == "superhero" &&
                    !Regex.IsMatch(title, @"superhero|hero"))
                    continue;
                if (!candidates.Any(c => c.Url == e.Url))
                    candidates.Add(e);
            }
            if (candidates.Count >= 4) break;
        }
        if (candidates.Count == 0)
        {
            var remote = await RemoteIndexAsync(ct);
            var entry = MatchCatalog(query, remote);
            if (entry != null) candidates.Add(entry);
        }
        string lastFail = "";
        foreach (var entry in candidates.Take(5))
        {
            progress?.Invoke($"Found {entry.Name} online. Downloading, Sir…");
            byte[]? data;
            try { data = await GetBytesAsync(entry.Url, MaxBytes, ct); }
            catch (OperationCanceledException) { throw; }
            catch { data = null; }
            if (data == null) { lastFail = entry.Name + " download failed"; continue; }
            var saved = SaveValidated(models, query, entry, data);
            if (saved.Ok) return saved;
            lastFail = saved.Message;
        }
        if (candidates.Count == 0)
            return TryProceduralFallback(models, query,
                       slug is "iron-man-style-armor" or "superhero"
                           ? "No free exact character model found online " +
                             "(that character model is not legally free), Sir."
                           : $"No free {query} model found online, Sir.")
                   ?? new(false,
                       $"No free {query} model found online, Sir. " +
                       "Searched 3dassets.dev CC0, Khronos, three.js, Babylon and NASA catalogs.",
                       null, slug, false, "", "");
        return TryProceduralFallback(models, query,
                   $"Found a {query} model online but it could not be used ({lastFail}), Sir.")
               ?? new(false,
                   $"Found a {query} model online but download/validation failed, Sir. Check internet and try again.",
                   null, slug, false, candidates[0].Source, candidates[0].License);
    }
}
