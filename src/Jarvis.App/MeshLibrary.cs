using System.Numerics;
using System.Text;
using System.Text.Json;
using Windows.UI;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;
using Color = Windows.UI.Color;

namespace Jarvis.App;

// Milestone 5: procedural solid mesh library + glTF/GLB loader.
// Meshes are multi-part triangle soups with per-part material colour.
// Coordinate system: x right, y up, z toward camera. Normalised so the
// largest dimension is ~2.3 units, centred on origin.

// v3.0 decoded embedded glTF texture (RGBA pixels, CPU sampled by the
// Win2D PBR pipeline at vertices, interpolated across subdivided tris).
public sealed class DecodedTexture
{
    public string Name = ""; public int Width, Height; public byte[] Rgba = Array.Empty<byte>();
    // Bilinear wrap sampling (was nearest: blocky skin/earth texels).
    public (float r, float g, float b, float a) Sample(float u, float v)
    {
        if (Width == 0 || Height == 0 || Rgba.Length < Width * Height * 4)
            return (1, 1, 1, 1);
        u -= MathF.Floor(u); v -= MathF.Floor(v);
        float fx = u * Width - 0.5f, fy = v * Height - 0.5f;
        int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
        float tx = fx - x0, ty = fy - y0;
        int xa = ((x0 % Width) + Width) % Width, xb = (xa + 1) % Width;
        int ya = Math.Clamp(y0, 0, Height - 1), yb = Math.Clamp(y0 + 1, 0, Height - 1);
        (float r, float g, float b, float a) Px(int x, int y)
        {
            int o = (y * Width + x) * 4;
            return (Rgba[o] / 255f, Rgba[o + 1] / 255f,
                    Rgba[o + 2] / 255f, Rgba[o + 3] / 255f);
        }
        var p00 = Px(xa, ya); var p10 = Px(xb, ya);
        var p01 = Px(xa, yb); var p11 = Px(xb, yb);
        float L(float a, float b, float c, float d) =>
            (a + (b - a) * tx) * (1 - ty) + (c + (d - c) * tx) * ty;
        return (L(p00.r, p10.r, p01.r, p11.r), L(p00.g, p10.g, p01.g, p11.g),
                L(p00.b, p10.b, p01.b, p11.b), L(p00.a, p10.a, p01.a, p11.a));
    }
}

public sealed class MeshPart
{
    public string Name = "";
    public Color Base;
    public byte Alpha = 255; // v5.7 solid, not washed
    public bool DoubleSided;
    // v3.0 PBR material (glTF metallic/roughness + emissive + textures)
    public float Metallic, Roughness = 0.55f;
    public Color Emissive; public float EmissiveStrength;
    // Premium-material flags: FresnelGlow = atmosphere/corona shell
    // (colour+alpha only at the rim); Unlit = self-lit surface
    // (accretion disc, sun, galaxy) that must not go dark on one side.
    public float FresnelGlow;
    public bool Unlit;
    public string MaterialName = "";
    public DecodedTexture? BaseTexture, NormalTexture, MetalRoughTexture;
    public readonly List<Vector3> V = new();
    public readonly List<Vector3> N = new();   // per-vertex normals (smooth)
    public readonly List<Vector2> UV = new();  // per-vertex UVs
    public readonly List<(int a, int b, int c)> T = new();
    // v3.2 pooled render scratch (no per-frame array allocations)
    public Vector3[]? RTVerts, RTNorms;
    public Vector2[]? RTPos;
    public (float r, float g, float b, float a)[]? RTCols;
    Vector3? _center;
    public Vector3 Center => _center ??= V.Count == 0 ? Vector3.Zero
        : V.Count == 0 ? Vector3.Zero : V.Aggregate(Vector3.Zero, (s, v) => s + v) / V.Count;
    // Crease-aware smooth normals: weld duplicated vertices by
    // position, but only average face normals within ~55 degrees of
    // each other. Curved forms (sphere, cylinder, human skin, car
    // loft) shade smooth; box/panel edges stay sharp instead of
    // melting into a blob (the old plain average did both wrong).
    static (int, int, int) WeldKey(Vector3 v) => ((int)Math.Round(v.X * 4000),
        (int)Math.Round(v.Y * 4000), (int)Math.Round(v.Z * 4000));

    // Per-vertex crease-cluster average of incident face normals.
    Vector3[] CreaseAverages()
    {
        var byPos = new Dictionary<(int, int, int), List<Vector3>>();
        var seedOf = new Vector3[V.Count];
        var haveSeed = new bool[V.Count];
        for (int i = 0; i < T.Count; i++)
        {
            var t = T[i];
            var fn = Vector3.Cross(V[t.b] - V[t.a], V[t.c] - V[t.a]);
            var unit = fn.LengthSquared() > 1e-14f
                ? Vector3.Normalize(fn) : Vector3.UnitZ;
            foreach (int vi in new[] { t.a, t.b, t.c })
            {
                if (vi < 0 || vi >= V.Count) continue;
                if (!haveSeed[vi]) { seedOf[vi] = unit; haveSeed[vi] = true; }
                var k = WeldKey(V[vi]);
                if (!byPos.TryGetValue(k, out var list))
                    byPos[k] = list = new List<Vector3>();
                list.Add(unit);
            }
        }
        var result = new Vector3[V.Count];
        const float cosCrease = 0.57f; // ~55 degrees
        for (int i = 0; i < V.Count; i++)
        {
            Vector3 seed = seedOf[i];
            if (!haveSeed[i] || !byPos.TryGetValue(WeldKey(V[i]), out var list))
            { result[i] = Vector3.UnitZ; continue; }
            var acc = Vector3.Zero;
            foreach (var fn in list)
                if (Vector3.Dot(fn, seed) >= cosCrease) acc += fn;
            result[i] = acc.LengthSquared() > 1e-12f
                ? Vector3.Normalize(acc) : seed;
        }
        return result;
    }

    public void ComputeSmoothNormals()
    {
        var avg = CreaseAverages();
        N.Clear(); N.AddRange(avg);
        while (UV.Count < V.Count) UV.Add(Vector2.Zero);
    }

    // GLB/imported normals are often flat-shaded per face (faceted
    // human/car). Blend each toward its crease-cluster average so
    // organic surfaces go smooth while real creases survive.
    public void SmoothExistingNormals(float blend = 0.82f)
    {
        if (N.Count != V.Count || V.Count == 0) { ComputeSmoothNormals(); return; }
        var avg = CreaseAverages();
        for (int i = 0; i < V.Count; i++)
        {
            if (Vector3.Dot(N[i], avg[i]) < 0.35f) continue; // hard edge / seam
            var n = N[i] * (1 - blend) + avg[i] * blend;
            N[i] = n.LengthSquared() > 1e-12f
                ? Vector3.Normalize(n) : avg[i];
        }
        while (UV.Count < V.Count) UV.Add(Vector2.Zero);
    }
}

public sealed class Mesh
{
    public string Name = "";
    public string Source = "Jarvis procedural library", Format = "procedural",
                  License = "Jarvis built-in", Status = "ready";
    public Vector3 Dimensions; public int MaterialCount, TextureCount, AnimationCount;
    public readonly List<MeshPart> Parts = new();
    public string InfoText() =>
        $"{Name}  ·  {Format}\nPolygons: {TriangleCount:N0}   Vertices: {VertexCount:N0}\n" +
        $"Materials: {Math.Max(MaterialCount, Parts.Count)}   Textures: {TextureCount}   Animations: {AnimationCount}\n" +
        $"Dimensions: {Dimensions.X:F2} × {Dimensions.Y:F2} × {Dimensions.Z:F2} units\n" +
        $"Source: {Source}\nLicence: {License}   Status: {Status}";
    public int VertexCount => Parts.Sum(p => p.V.Count);
    public int TriangleCount => Parts.Sum(p => p.T.Count);
    Vector3[]? _samples;
    // v3.2 adaptive LOD: full mesh stays untouched (still frame = full
    // quality dynamo accepted); decimated clones are used only while
    // rotating/dragging/building. Cached per target, built once.
    readonly Dictionary<int, Mesh> _lods = new();
    readonly object _lodLock = new();
    public Mesh Clone()
    {
        var m = new Mesh
        {
            Name = Name, Source = Source, Format = Format, License = License,
            Status = Status, Dimensions = Dimensions,
            MaterialCount = MaterialCount, TextureCount = TextureCount,
            AnimationCount = AnimationCount,
        };
        foreach (var p in Parts)
        {
            var q = new MeshPart
            {
                Name = p.Name, Base = p.Base, Alpha = p.Alpha,
                DoubleSided = p.DoubleSided, Metallic = p.Metallic,
                Roughness = p.Roughness, Emissive = p.Emissive,
                EmissiveStrength = p.EmissiveStrength,
                FresnelGlow = p.FresnelGlow, Unlit = p.Unlit,
                MaterialName = p.MaterialName,
                BaseTexture = p.BaseTexture, NormalTexture = p.NormalTexture,
                MetalRoughTexture = p.MetalRoughTexture,
            };
            q.V.AddRange(p.V); q.N.AddRange(p.N);
            q.UV.AddRange(p.UV); q.T.AddRange(p.T);
            m.Parts.Add(q);
        }
        return m;
    }
    public Mesh Lod(int targetTris)
    {
        if (TriangleCount <= targetTris) return this;
        lock (_lodLock)
        {
            if (_lods.TryGetValue(targetTris, out var cached)) return cached;
            var lod = Clone().DecimateIfNeeded(targetTris);
            _lods[targetTris] = lod;
            return lod;
        }
    }
    // Build motion LODs off the draw thread so first rotation is smooth.
    public void PrebuildLodsAsync()
    {
        if (TriangleCount <= 24000) return;
        Task.Run(() => { try { Lod(24000); Lod(16000); } catch { } });
    }
    // Deterministic surface sample points for particle build-in.
    // v3.0 vertex-clustering decimation for very detailed GLB models
    // (e.g. ToyCar 109k tris) so integrated GPU stays smooth. Keeps
    // averaged position/normal/UV per grid cell; drops degenerate tris.
    public Mesh DecimateIfNeeded(int targetTris = 58000)
    {
        if (TriangleCount <= targetTris) return this;
        float cell = 0.005f;
        for (int attempt = 0; attempt < 8 && TriangleCount > targetTris; attempt++)
        {
            foreach (var part in Parts)
            {
                var map = new Dictionary<(int, int, int), int>();
                var vs = new List<Vector3>(); var ns = new List<Vector3>();
                var uvs = new List<Vector2>(); var counts = new List<int>();
                var rep = new List<Vector3>(); var repDist = new List<float>();
                var repN = new List<Vector3>(); var repUv = new List<Vector2>();
                var remap = new int[part.V.Count];
                for (int i = 0; i < part.V.Count; i++)
                {
                    var v = part.V[i];
                    var key = ((int)Math.Floor(v.X / cell),
                               (int)Math.Floor(v.Y / cell),
                               (int)Math.Floor(v.Z / cell));
                    if (!map.TryGetValue(key, out int idx))
                    {
                        idx = vs.Count; map[key] = idx;
                        vs.Add(Vector3.Zero); ns.Add(Vector3.Zero);
                        uvs.Add(Vector2.Zero); counts.Add(0);
                        rep.Add(v); repDist.Add(float.MaxValue);
                        repN.Add(Vector3.UnitZ); repUv.Add(Vector2.Zero);
                    }
                    vs[idx] += v;
                    var centre = new Vector3((key.Item1 + 0.5f) * cell,
                        (key.Item2 + 0.5f) * cell, (key.Item3 + 0.5f) * cell);
                    float rd = Vector3.DistanceSquared(v, centre);
                    if (rd < repDist[idx]) { repDist[idx] = rd; rep[idx] = v;
                        repN[idx] = i < part.N.Count ? part.N[i] : Vector3.UnitZ;
                        repUv[idx] = i < part.UV.Count ? part.UV[i] : Vector2.Zero; }
                    ns[idx] += i < part.N.Count ? part.N[i] : Vector3.UnitZ;
                    uvs[idx] += i < part.UV.Count ? part.UV[i] : Vector2.Zero;
                    counts[idx]++; remap[i] = idx;
                }
                for (int i = 0; i < vs.Count; i++)
                {
                    vs[i] = rep[i]; uvs[i] = repUv[i];
                    ns[i] = repN[i].LengthSquared() > 1e-12f
                        ? Vector3.Normalize(repN[i]) : Vector3.UnitZ;
                }
                var tris = new List<(int, int, int)>();
                var seen = new HashSet<(int, int, int)>();
                foreach (var t in part.T)
                {
                    var nt = (remap[t.a], remap[t.b], remap[t.c]);
                    if (nt.Item1 == nt.Item2 || nt.Item2 == nt.Item3 ||
                        nt.Item1 == nt.Item3) continue;
                    if (seen.Add(nt)) tris.Add(nt);
                }
                part.V.Clear(); part.V.AddRange(vs);
                part.N.Clear(); part.N.AddRange(ns);
                part.UV.Clear(); part.UV.AddRange(uvs);
                part.T.Clear(); part.T.AddRange(tris);
            }
            cell *= 1.35f;
        }
        // decimation leaves representative normals -> faceted motion;
        // crease-smooth the LOD so rotating looks like the still frame
        foreach (var part in Parts) part.SmoothExistingNormals(0.6f);
        Status += $" (decimated to {TriangleCount:N0} tris for smooth GPU)";
        return this;
    }
    public Vector3[] SamplePoints(int n)
    {
        if (_samples != null && _samples.Length >= n) return _samples;
        var rnd = new Random(Name.GetHashCode() & 0x7fffffff);
        var tris = new List<(MeshPart p, (int a, int b, int c) t, float area)>();
        float total = 0;
        foreach (var p in Parts)
            foreach (var t in p.T)
            {
                float area = Vector3.Cross(p.V[t.b] - p.V[t.a], p.V[t.c] - p.V[t.a]).Length() / 2;
                if (area <= 0) continue;
                tris.Add((p, t, area)); total += area;
            }
        var pts = new Vector3[Math.Max(n, 3000)];
        // cumulative-area table + binary search (was O(points x tris),
        // a first-frame hitch on 50k-tri premium models)
        var cum = new float[tris.Count];
        float run = 0;
        for (int i = 0; i < tris.Count; i++) { run += tris[i].area; cum[i] = run; }
        for (int i = 0; i < pts.Length; i++)
        {
            float pick = (float)rnd.NextDouble() * total;
            int lo = 0, hi = cum.Length - 1;
            while (lo < hi) { int mid = (lo + hi) / 2;
                if (cum[mid] < pick) lo = mid + 1; else hi = mid; }
            var chosen = tris[lo];
            float r1 = (float)Math.Sqrt(rnd.NextDouble()), r2 = (float)rnd.NextDouble();
            var (p, t, _) = chosen;
            pts[i] = p.V[t.a] * (1 - r1) + p.V[t.b] * (r1 * (1 - r2)) + p.V[t.c] * (r1 * r2);
        }
        _samples = pts;
        return pts;
    }
    public Mesh Normalized(float target = 2.3f)
    {
        var all = Parts.SelectMany(p => p.V).ToList();
        if (all.Count == 0) return this;
        var min = new Vector3(all.Min(v => v.X), all.Min(v => v.Y), all.Min(v => v.Z));
        var max = new Vector3(all.Max(v => v.X), all.Max(v => v.Y), all.Max(v => v.Z));
        Dimensions = max - min;
        var c = (min + max) / 2;
        float s = target / Math.Max(0.001f, Math.Max(max.X - min.X, Math.Max(max.Y - min.Y, max.Z - min.Z)));
        foreach (var p in Parts)
            for (int i = 0; i < p.V.Count; i++) p.V[i] = (p.V[i] - c) * s;
        Dimensions *= s;
        foreach (var p in Parts) p.SmoothExistingNormals();
        return this;
    }
}

// Part builder with primitives. Winding is outward so backface culling works.
public sealed class PartBuilder
{
    public readonly MeshPart Part;
    public PartBuilder(string name, Color color, byte alpha = 255, bool doubleSided = false)
    {
        Part = new MeshPart { Name = name, Base = color, Alpha = alpha, DoubleSided = doubleSided };
        // Material inference by part name (PBR metallic/roughness).
        // Order matters: skin/cloth/organic before generic body/paint,
        // self-lit space parts (sun/disc/galaxy) become Unlit.
        string n = name.ToLowerInvariant();
        bool Has(params string[] words) => words.Any(w => n.Contains(w));
        (Part.Metallic, Part.Roughness) =
            Has("screen", "display", "monitor")
                ? (0.10f, 0.12f)
            : Has("glass", "window", "visor", "cabin", "lens", "crystal", "ice", "canopy", "porthole", "windshield")
                ? (0.05f, 0.05f)
            : Has("chrome", "hub", "rim", "spoke", "blade", "silver", "metal",
                  "grille", "exhaust", "mirror", "steel", "iron", "aluminium")
                ? (0.92f, 0.22f)
            : Has("gold") ? (1.0f, 0.30f)
            : Has("skin", "face", "hand") ? (0.0f, 0.62f)
            : Has("hair") ? (0.0f, 0.82f)
            : Has("shirt", "trousers", "cloth", "fabric", "dress", "sofa",
                  "cushion", "pillow", "blanket", "scarf", "canopy", "velvet")
                ? (0.0f, 0.92f)
            : Has("ocean", "water", "sea", "lake") ? (0.0f, 0.18f)
            : Has("land", "leaf", "leaves", "grass", "bush", "tree", "earth",
                  "planet", "moon", "mars", "rock", "stone", "sand", "brain",
                  "snow", "cloud", "marble", "ceramic", "porcelain")
                ? (0.0f, 0.72f)
            : Has("body", "paint", "roof", "tank", "fender", "spoiler", "door",
                  "hull", "fuselage", "plastic", "shell", "nose", "fin",
                  "wing", "band", "stripe", "cab", "bonnet", "trunk lid")
                ? (0.18f, 0.16f) // clearcoat paint (v5.7)
            : Has("tire", "tyre", "wheel", "rubber", "grip", "seat", "shoe",
                  "boot", "strap", "leather")
                ? (0.0f, 0.94f)
            : Has("wood", "trunk", "walls", "roof tile", "paper", "pages",
                  "book", "brick", "concrete")
                ? (0.0f, 0.86f)
            : (0.12f, 0.52f);
        if (Has("light", "eye", "bulb", "lamp", "flame", "led", "chest",
                "mouth", "beacon", "glow", "photon", "corona", "lava"))
        { Part.Emissive = color; Part.EmissiveStrength = 0.9f; Part.Roughness = 0.25f; }
        if (Has("sun", "accretion", "galaxy", "nebula", "starfield", "disc glow"))
        { Part.Unlit = true; Part.Emissive = color; Part.EmissiveStrength = 0.55f; }
        if (Has("glass", "window", "visor", "cabin", "lens", "canopy", "porthole", "windshield"))
            Part.Alpha = Math.Min(alpha, (byte)218); // v5.7 glass reads blue, not white
        // v5.2 screens glow gently so phone/laptop/robot faces read
        if (Has("screen", "display", "monitor"))
        { Part.Emissive = color; Part.EmissiveStrength = 0.38f; }
    }
    public PartBuilder Material(float metallic, float roughness, byte? alpha = null)
    { Part.Metallic = metallic; Part.Roughness = roughness;
      if (alpha != null) Part.Alpha = alpha.Value; return this; }
    public PartBuilder Texture(DecodedTexture tex)
    { Part.BaseTexture = tex; return this; }
    public PartBuilder Fresnel(float strength)
    { Part.FresnelGlow = strength; Part.DoubleSided = true; return this; }
    public PartBuilder UnlitMat(float emissive = 0.55f)
    { Part.Unlit = true; Part.Emissive = Part.Base;
      Part.EmissiveStrength = emissive; return this; }

    // v5.2 ALL-hologram quality: every curved primitive is built
    // ~1.5x finer (capped) so silhouettes stop looking faceted on
    // all 61 library objects at once. Still frame is static-cached
    // and motion uses LOD, so the extra tris cost no frame rate.
    static int Boost(int seg, int cap) => Math.Min(cap, seg + seg / 2);
    int Add(Vector3 v) { Part.V.Add(v); return Part.V.Count - 1; }
    public PartBuilder Tri(Vector3 a, Vector3 b, Vector3 c)
    { int i = Add(a), j = Add(b), k = Add(c); Part.T.Add((i, j, k)); return this; }
    public PartBuilder Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    { Tri(a, b, c); Tri(a, c, d); return this; }

    static Vector3 Xf(Vector3 v, Matrix4x4 m) => Vector3.Transform(v, m);

    // v5.7 universal bevel: EVERY box in every object gets rounded
    // edges (light catches the bevel = manufactured, not CG-sharp).
    // Thin panels keep a small radius; tiny trim stays sharp-cheap.
    public PartBuilder Box(Vector3 center, Vector3 size, float rotX = 0, float rotY = 0, float rotZ = 0)
    {
        float minDim = Math.Min(size.X, Math.Min(size.Y, size.Z));
        float maxDim = Math.Max(size.X, Math.Max(size.Y, size.Z));
        if (minDim < 0.018f || maxDim < 0.05f)
            return SharpBox(center, size, rotX, rotY, rotZ);
        float radius = Math.Min(minDim * 0.32f, 0.045f);
        int sub = maxDim > 0.55f ? 6 : maxDim > 0.22f ? 5 : 4;
        return RoundedBox(center, size, radius, rotX, rotY, rotZ, sub);
    }
    public PartBuilder SharpBox(Vector3 center, Vector3 size, float rotX = 0, float rotY = 0, float rotZ = 0)
    {
        var m = Matrix4x4.CreateRotationX(rotX) * Matrix4x4.CreateRotationY(rotY)
              * Matrix4x4.CreateRotationZ(rotZ) * Matrix4x4.CreateTranslation(center);
        float x = size.X / 2, y = size.Y / 2, z = size.Z / 2;
        Vector3 P(float a, float b, float c) => Xf(new Vector3(a, b, c), m);
        Quad(P(-x,-y, z), P( x,-y, z), P( x, y, z), P(-x, y, z)); // front +z
        Quad(P( x,-y,-z), P(-x,-y,-z), P(-x, y,-z), P( x, y,-z)); // back
        Quad(P( x,-y, z), P( x,-y,-z), P( x, y,-z), P( x, y, z)); // right
        Quad(P(-x,-y,-z), P(-x,-y, z), P(-x, y, z), P(-x, y,-z)); // left
        Quad(P(-x, y, z), P( x, y, z), P( x, y,-z), P(-x, y,-z)); // top
        Quad(P(-x,-y,-z), P( x,-y,-z), P( x,-y, z), P(-x,-y, z)); // bottom
        return this;
    }

    static (Vector3 u, Vector3 v) Basis(Vector3 axis)
    {
        var a = Vector3.Normalize(axis);
        var helper = Math.Abs(a.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var u = Vector3.Normalize(Vector3.Cross(helper, a));
        return (u, Vector3.Cross(a, u));
    }

    public PartBuilder Cylinder(Vector3 p1, Vector3 p2, float r1, float r2 = -1, int seg = 28, bool caps = true)
    {
        seg = Boost(seg, r1 < 0.05f ? 28 : r1 < 0.16f ? 52 : 84);
        if (r2 < 0) r2 = r1;
        var axis = p2 - p1; var (u, v) = Basis(axis);
        float len = axis.Length();
        // v5.7 height segments: shading/detail gradient along the
        // body (was one tall quad strip = vertical stripe look).
        int hSeg = len < 0.08f ? 1
            : Math.Clamp((int)MathF.Round(len / Math.Max(r1, 0.03f) * 1.6f), 2, 10);
        // strong taper (rocket nose / cone) gets a curved ogive
        // profile instead of a straight party-hat cone.
        bool ogive = r1 > 0.05f && r2 < r1 * 0.25f && len > r1 * 1.2f;
        float RadiusAt(float t)
        {
            if (!ogive) return r1 + (r2 - r1) * t;
            float curve = MathF.Pow(1 - t, 0.62f);
            return Math.Max(r2, r1 * curve);
        }
        Vector3 RingPt(float t, float a)
        {
            var d = u * MathF.Cos(a) + v * MathF.Sin(a);
            return p1 + axis * t + d * RadiusAt(t);
        }
        for (int j = 0; j < hSeg; j++)
        {
            float t0 = j / (float)hSeg, t1 = (j + 1) / (float)hSeg;
            for (int i = 0; i < seg; i++)
            {
                float a0 = i * MathF.Tau / seg, a1 = (i + 1) * MathF.Tau / seg;
                Quad(RingPt(t0, a0), RingPt(t0, a1),
                     RingPt(t1, a1), RingPt(t1, a0));
            }
        }
        if (caps)
            for (int i = 0; i < seg; i++)
            {
                float a0 = i * MathF.Tau / seg, a1 = (i + 1) * MathF.Tau / seg;
                var d0 = u * MathF.Cos(a0) + v * MathF.Sin(a0);
                var d1 = u * MathF.Cos(a1) + v * MathF.Sin(a1);
                if (r1 > 0.001f) Tri(p1, p1 + d1 * r1, p1 + d0 * r1);
                if (r2 > 0.001f) Tri(p2, p2 + d0 * r2, p2 + d1 * r2);
            }
        return this;
    }
    public PartBuilder Cone(Vector3 baseC, Vector3 tip, float r, int seg = 28)
        => Cylinder(baseC, tip, r, 0.001f, seg);

    public PartBuilder Sphere(Vector3 center, float r, int seg = 32, int rings = 22, Vector3 scale = default)
    {
        // radius-aware cap: a 2 cm knob/dna bead gains nothing from
        // 48 segments, the big body sphere does
        int capS = r < 0.07f ? 28 : r < 0.16f ? 44 : r < 0.38f ? 64 : 88;
        int capR = r < 0.07f ? 20 : r < 0.16f ? 30 : r < 0.38f ? 44 : 58;
        seg = Boost(seg, capS); rings = Boost(rings, capR);
        if (scale == default) scale = Vector3.One;
        Vector3 P(int i, int j)
        {
            float th = i * MathF.Tau / seg, ph = j * MathF.PI / rings;
            return center + new Vector3(
                r * MathF.Sin(ph) * MathF.Cos(th) * scale.X,
                r * MathF.Cos(ph) * scale.Y,
                r * MathF.Sin(ph) * MathF.Sin(th) * scale.Z);
        }
        for (int j = 0; j < rings; j++)
            for (int i = 0; i < seg; i++)
                Quad(P(i, j + 1), P(i + 1, j + 1), P(i + 1, j), P(i, j));
        return this;
    }

    // Vertex with explicit normal + UV (textured premium spheres/discs).
    int AddUv(Vector3 v, Vector3 normal, Vector2 uv)
    {
        // keep N/UV aligned if plain Tri() verts came first in this part
        while (Part.N.Count < Part.V.Count) Part.N.Add(Vector3.UnitZ);
        while (Part.UV.Count < Part.V.Count) Part.UV.Add(Vector2.Zero);
        Part.V.Add(v); Part.N.Add(normal); Part.UV.Add(uv);
        return Part.V.Count - 1;
    }
    public PartBuilder QuadUv((Vector3 p, Vector3 n, Vector2 uv) a,
                              (Vector3 p, Vector3 n, Vector2 uv) b,
                              (Vector3 p, Vector3 n, Vector2 uv) c,
                              (Vector3 p, Vector3 n, Vector2 uv) d)
    {
        int i = AddUv(a.p, a.n, a.uv), j = AddUv(b.p, b.n, b.uv),
            k = AddUv(c.p, c.n, c.uv), l = AddUv(d.p, d.n, d.uv);
        Part.T.Add((i, j, k)); Part.T.Add((i, k, l));
        return this;
    }

    // Equirectangular UV sphere for generated planet textures.
    // u = (lon+180)/360, v = (90-lat)/180; lonCentreDeg faces +Z
    // (camera) at RotY=0, so the builder chooses the visible face.
    public PartBuilder UvSphere(Vector3 center, float r, int seg = 96,
                                int rings = 64, float lonCentreDeg = 0,
                                Vector3 scale = default)
    {
        if (scale == default) scale = Vector3.One;
        (Vector3 p, Vector3 n, Vector2 uv) P(int i, int j)
        {
            float u = i / (float)seg, v = j / (float)rings;
            float lat = (0.5f - v) * MathF.PI;
            float lon = (u * 360f - 180f - lonCentreDeg) * MathF.PI / 180f;
            var dir = new Vector3(MathF.Cos(lat) * MathF.Sin(lon),
                                  MathF.Sin(lat),
                                  MathF.Cos(lat) * MathF.Cos(lon));
            var p = center + new Vector3(dir.X * r * scale.X,
                                         dir.Y * r * scale.Y,
                                         dir.Z * r * scale.Z);
            var n = Vector3.Normalize(new Vector3(dir.X / scale.X,
                                                  dir.Y / scale.Y,
                                                  dir.Z / scale.Z));
            return (p, n, new Vector2(u, v));
        }
        for (int j = 0; j < rings; j++)
            for (int i = 0; i < seg; i++)
                QuadUv(P(i, j + 1), P(i + 1, j + 1), P(i + 1, j), P(i, j));
        return this;
    }

    // Flat annulus (accretion disc / planet ring) in XZ, tilted by
    // rotX/rotZ. UV: u around, v inner->outer for radial texture.
    public PartBuilder Disc(Vector3 center, float rInner, float rOuter,
                            int seg = 128, int rings = 10,
                            float rotX = 0, float rotZ = 0,
                            bool planarUv = false)
    {
        var m = Matrix4x4.CreateRotationX(rotX) * Matrix4x4.CreateRotationZ(rotZ)
              * Matrix4x4.CreateTranslation(center);
        var normal = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, m));
        (Vector3 p, Vector3 n, Vector2 uv) P(int i, int j)
        {
            float a = i * MathF.Tau / seg;
            float rr = rInner + (rOuter - rInner) * j / rings;
            var local = new Vector3(rr * MathF.Cos(a), 0, rr * MathF.Sin(a));
            var p = Xf(local, m);
            var uv = planarUv
                ? new Vector2(local.X / (2 * rOuter) + 0.5f,
                              local.Z / (2 * rOuter) + 0.5f)
                : new Vector2(i / (float)seg, j / (float)rings);
            return (p, normal, uv);
        }
        for (int j = 0; j < rings; j++)
            for (int i = 0; i < seg; i++)
                QuadUv(P(i, j), P(i + 1, j), P(i + 1, j + 1), P(i, j + 1));
        return this;
    }

    // Noise-displaced sphere (brain gyri, asteroid, rocky moon):
    // radius modulated by layered sine noise; optional centre fissure
    // groove along x=0 (brain hemispheres).
    public PartBuilder DisplacedSphere(Vector3 center, float r, Vector3 scale,
                                       float amp, float freq, int seed = 1,
                                       int seg = 72, int rings = 48,
                                       float fissure = 0)
    {
        float Noise(Vector3 d)
        {
            float n = MathF.Sin(d.X * freq + seed) *
                      MathF.Sin(d.Y * freq * 1.31f + seed * 2.1f) *
                      MathF.Sin(d.Z * freq * 0.87f + seed * 0.7f);
            n += 0.55f * MathF.Sin(d.X * freq * 2.3f + d.Y * freq * 1.7f) *
                          MathF.Sin(d.Z * freq * 2.1f - seed);
            n += 0.28f * MathF.Sin((d.X + d.Y + d.Z) * freq * 4.1f + seed * 3f);
            return n / 1.83f;
        }
        (Vector3 p, Vector3 n, Vector2 uv) P(int i, int j)
        {
            float th = i * MathF.Tau / seg, ph = j * MathF.PI / rings;
            var dir = new Vector3(MathF.Sin(ph) * MathF.Cos(th),
                                  MathF.Cos(ph),
                                  MathF.Sin(ph) * MathF.Sin(th));
            float rr = r * (1 + amp * Noise(dir));
            if (fissure > 0)
                rr *= 1 - fissure * MathF.Exp(-dir.X * dir.X * 90f) *
                      Math.Clamp(dir.Y + 0.55f, 0, 1);
            var p = center + new Vector3(dir.X * rr * scale.X,
                                         dir.Y * rr * scale.Y,
                                         dir.Z * rr * scale.Z);
            return (p, dir, new Vector2(i / (float)seg, j / (float)rings));
        }
        for (int j = 0; j < rings; j++)
            for (int i = 0; i < seg; i++)
                QuadUv(P(i, j + 1), P(i + 1, j + 1), P(i + 1, j), P(i, j));
        return this;
    }

    public PartBuilder Torus(Vector3 center, float bigR, float smallR, int seg = 48, int sides = 16,
                             float rotX = 0, float rotY = 0, float rotZ = 0, float arc = MathF.Tau)
    {
        seg = Boost(seg, 96); sides = Boost(sides, 32);
        var m = Matrix4x4.CreateRotationX(rotX) * Matrix4x4.CreateRotationY(rotY)
              * Matrix4x4.CreateRotationZ(rotZ) * Matrix4x4.CreateTranslation(center);
        Vector3 P(int i, int j)
        {
            float a = i * arc / seg, b = j * MathF.Tau / sides;
            float rr = bigR + smallR * MathF.Cos(b);
            return Xf(new Vector3(rr * MathF.Cos(a), rr * MathF.Sin(a), smallR * MathF.Sin(b)), m);
        }
        for (int i = 0; i < seg; i++)
            for (int j = 0; j < sides; j++)
                Quad(P(i, j), P(i + 1, j), P(i + 1, j + 1), P(i, j + 1));
        return this;
    }

    // Extrude a 2D polygon (x,y) along z by depth, centred at center.
    // v5.7 bevelled front/back rims (inset scaled layers) so fins,
    // hearts, stars, shields catch light on their edges.
    public PartBuilder Extrude(Vector2[] pts, float depth, Vector3 center, float rotZ = 0)
    {
        var m = Matrix4x4.CreateRotationZ(rotZ) * Matrix4x4.CreateTranslation(center);
        Vector3 F(Vector2 p, float z) => Xf(new Vector3(p.X, p.Y, z), m);
        var cen = new Vector2(pts.Average(p => p.X), pts.Average(p => p.Y));
        float bev = Math.Min(depth * 0.28f, 0.035f);
        Vector2 Inset(Vector2 p, float k) => cen + (p - cen) * k;
        // layers: back-inset, back, front, front-inset
        var layers = new (float z, float k)[]
        {
            (-depth / 2, 0.93f), (-depth / 2 + bev, 1f),
            (depth / 2 - bev, 1f), (depth / 2, 0.93f),
        };
        for (int i = 0; i < pts.Length; i++)
        {
            var a = pts[i]; var b = pts[(i + 1) % pts.Length];
            Tri(F(cen, depth / 2), F(Inset(a, 0.93f), depth / 2),
                F(Inset(b, 0.93f), depth / 2));
            Tri(F(cen, -depth / 2), F(Inset(b, 0.93f), -depth / 2),
                F(Inset(a, 0.93f), -depth / 2));
            for (int l = 0; l < layers.Length - 1; l++)
                Quad(F(Inset(a, layers[l].k), layers[l].z),
                     F(Inset(b, layers[l].k), layers[l].z),
                     F(Inset(b, layers[l + 1].k), layers[l + 1].z),
                     F(Inset(a, layers[l + 1].k), layers[l + 1].z));
        }
        return this;
    }

    // Lathe profile (radius, y) around Y axis.
    public PartBuilder Lathe((float r, float y)[] profile, Vector3 center, int seg = 40)
    {
        seg = Boost(seg, 96);
        // v5.7 Catmull-Rom profile smoothing (cup/vase/bottle curves)
        if (profile.Length > 2)
        {
            var smooth = new List<(float r, float y)>();
            for (int j = 0; j < profile.Length - 1; j++)
            {
                var p0 = profile[Math.Max(0, j - 1)]; var p1 = profile[j];
                var p2 = profile[j + 1];
                var p3 = profile[Math.Min(profile.Length - 1, j + 2)];
                for (int k = 0; k < 4; k++)
                {
                    float t = k / 4f, t2 = t * t, t3 = t2 * t;
                    float Cat(float a, float b, float c, float d) =>
                        0.5f * (2 * b + (-a + c) * t +
                        (2 * a - 5 * b + 4 * c - d) * t2 +
                        (-a + 3 * b - 3 * c + d) * t3);
                    smooth.Add((Math.Max(0.001f,
                        Cat(p0.r, p1.r, p2.r, p3.r)),
                        Cat(p0.y, p1.y, p2.y, p3.y)));
                }
            }
            smooth.Add(profile[^1]);
            profile = smooth.ToArray();
        }
        for (int j = 0; j < profile.Length - 1; j++)
            for (int i = 0; i < seg; i++)
            {
                float a0 = i * MathF.Tau / seg, a1 = (i + 1) * MathF.Tau / seg;
                Vector3 P(float a, (float r, float y) p) =>
                    center + new Vector3(p.r * MathF.Cos(a), p.y, p.r * MathF.Sin(a));
                Quad(P(a0, profile[j]), P(a1, profile[j]), P(a1, profile[j + 1]), P(a0, profile[j + 1]));
            }
        return this;
    }

    // v3.0 rounded box: subdivided faces pushed onto a rounded-corner
    // surface (bevelled edges, smooth normals) instead of a sharp cube.
    public PartBuilder RoundedBox(Vector3 center, Vector3 size, float radius,
                                  float rotX = 0, float rotY = 0, float rotZ = 0, int sub = 5)
    {
        sub = Math.Min(10, sub + 3); // v5.7 smoother bevels
        var m = Matrix4x4.CreateRotationX(rotX) * Matrix4x4.CreateRotationY(rotY)
              * Matrix4x4.CreateRotationZ(rotZ) * Matrix4x4.CreateTranslation(center);
        var half = size / 2;
        float r = Math.Min(radius, Math.Min(half.X, Math.Min(half.Y, half.Z)) * 0.95f);
        Vector3 Round(Vector3 v)
        {
            var inner = new Vector3(
                Math.Clamp(v.X, -half.X + r, half.X - r),
                Math.Clamp(v.Y, -half.Y + r, half.Y - r),
                Math.Clamp(v.Z, -half.Z + r, half.Z - r));
            var d = v - inner;
            return d.LengthSquared() > 1e-10f ? inner + Vector3.Normalize(d) * r : v;
        }
        // six faces, each a subdivided grid in face-local (u,v,normal)
        var faces = new (Vector3 n, Vector3 u, Vector3 v)[]
        {
            (Vector3.UnitZ, Vector3.UnitX, Vector3.UnitY),
            (-Vector3.UnitZ, -Vector3.UnitX, Vector3.UnitY),
            (Vector3.UnitX, -Vector3.UnitZ, Vector3.UnitY),
            (-Vector3.UnitX, Vector3.UnitZ, Vector3.UnitY),
            (Vector3.UnitY, Vector3.UnitX, -Vector3.UnitZ),
            (-Vector3.UnitY, Vector3.UnitX, Vector3.UnitZ),
        };
        foreach (var (n, u, v) in faces)
        {
            float hu = Math.Abs(Vector3.Dot(u, half)), hv = Math.Abs(Vector3.Dot(v, half));
            var c = new Vector3(n.X * half.X, n.Y * half.Y, n.Z * half.Z);
            Vector3 P(int i, int j) => Xf(Round(c + u * (-hu + 2 * hu * i / sub)
                                                  + v * (-hv + 2 * hv * j / sub)), m);
            for (int i = 0; i < sub; i++)
                for (int j = 0; j < sub; j++)
                    Quad(P(i, j), P(i + 1, j), P(i + 1, j + 1), P(i, j + 1));
        }
        return this;
    }

    // v3.0 loft: smooth body through rounded-rectangle cross-sections
    // along X. Each section: (x, centreY, halfHeight, halfWidth, corner).
    public PartBuilder Loft((float x, float cy, float hh, float hw, float corner)[] sections,
                            int around = 48)
    {
        around = Boost(around, 80);
        Vector3[] Ring((float x, float cy, float hh, float hw, float corner) s)
        {
            var pts = new Vector3[around];
            for (int i = 0; i < around; i++)
            {
                float a = i * MathF.Tau / around;
                // superellipse = rounded rectangle cross-section
                float c = MathF.Cos(a), sn = MathF.Sin(a);
                float e = 0.55f; // <1 squarer, rounder corners
                float y = MathF.Sign(sn) * MathF.Pow(Math.Abs(sn), e) * s.hh;
                float z = MathF.Sign(c) * MathF.Pow(Math.Abs(c), e) * s.hw;
                pts[i] = new Vector3(s.x, s.cy + y, z);
            }
            return pts;
        }
        var rings = sections.Select(Ring).ToArray();
        for (int sIdx = 0; sIdx < rings.Length - 1; sIdx++)
            for (int i = 0; i < around; i++)
            {
                int j = (i + 1) % around;
                Quad(rings[sIdx][i], rings[sIdx][j],
                     rings[sIdx + 1][j], rings[sIdx + 1][i]);
            }
        // end caps (fan to section centre)
        var first = sections[0]; var last = sections[^1];
        var c0 = new Vector3(first.x, first.cy, 0);
        var c1 = new Vector3(last.x, last.cy, 0);
        for (int i = 0; i < around; i++)
        {
            int j = (i + 1) % around;
            Tri(c0, rings[0][j], rings[0][i]);
            Tri(c1, rings[^1][i], rings[^1][j]);
        }
        return this;
    }

    public PartBuilder Tube(Vector3[] pts, float r, int seg = 18)
    {
        seg = Boost(seg, r < 0.03f ? 14 : 36);
        for (int i = 0; i < pts.Length - 1; i++) Cylinder(pts[i], pts[i + 1], r, r, seg, caps: false);
        // joint spheres only where visible (orbit-ring tubes r=0.006
        // added 300k invisible tris before this guard)
        if (r > 0.02f) foreach (var p in pts) Sphere(p, r, 20, 14);
        return this;
    }
}

// ---- Premium textures: Earth uses the real NASA Blue Marble
// equirectangular map bundled as Assets/earth.jpg (see Earth below;
// credit NASA Earth Observatory, public domain). The rest are
// generated in code (cloud alpha, moon craters, accretion-disc
// radial gradient, galaxy spiral). Cached once; sampled bilinearly
// at subdivided vertices.
public static class ProcTextures
{
    static float Hash(int x, int y, int seed)
    {
        uint h = (uint)(x * 374761393 + y * 668265263 + seed * 2246822519u);
        h = (h ^ (h >> 13)) * 1274126177u;
        return ((h ^ (h >> 16)) & 0xFFFFFF) / 16777215f;
    }
    // Value-noise fbm, wraps in u so sphere seams match.
    static float Fbm(float u, float v, int seed, int octaves = 5)
    {
        float sum = 0, amp = 1, tot = 0;
        int gx = 4, gy = 2;
        for (int o = 0; o < octaves; o++)
        {
            float fx = u * gx, fy = v * gy;
            int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
            float tx = fx - x0, ty = fy - y0;
            tx = tx * tx * (3 - 2 * tx); ty = ty * ty * (3 - 2 * ty);
            int Wrap(int x) => ((x % gx) + gx) % gx;
            float a = Hash(Wrap(x0), y0, seed + o), b = Hash(Wrap(x0 + 1), y0, seed + o);
            float c = Hash(Wrap(x0), y0 + 1, seed + o), d = Hash(Wrap(x0 + 1), y0 + 1, seed + o);
            sum += ((a + (b - a) * tx) * (1 - ty) + (c + (d - c) * tx) * ty) * amp;
            tot += amp; amp *= 0.55f; gx *= 2; gy *= 2;
        }
        return sum / tot;
    }
    static float Smooth(float a, float b, float x)
    {
        float t = Math.Clamp((x - a) / (b - a), 0, 1);
        return t * t * (3 - 2 * t);
    }
    static byte B(float v) => (byte)Math.Clamp(v, 0, 255);
    static DecodedTexture Make(string name, int w, int h,
        Func<float, float, (float r, float g, float b, float a)> px)
    {
        var rgba = new byte[w * h * 4];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                var (r, g, b, a) = px((x + 0.5f) / w, (y + 0.5f) / h);
                int o = (y * w + x) * 4;
                rgba[o] = B(r); rgba[o + 1] = B(g); rgba[o + 2] = B(b);
                rgba[o + 3] = B(a * 255);
            }
        });
        return new DecodedTexture { Name = name, Width = w, Height = h, Rgba = rgba };
    }
    static (float r, float g, float b) Mix(
        (float r, float g, float b) a, (float r, float g, float b) b, float t) =>
        (a.r + (b.r - a.r) * t, a.g + (b.g - a.g) * t, a.b + (b.b - a.b) * t);

    // Simplified continent coastlines (lon,lat), hand-authored.
    static readonly (float lon, float lat)[][] Continents =
    {
        new[]{(-168f,65f),(-158f,71f),(-140f,70f),(-128f,70f),(-115f,68f),(-102f,69f),(-92f,66f),(-85f,66f),(-82f,60f),(-78f,58f),(-72f,58f),(-65f,52f),(-60f,47f),(-66f,44f),(-70f,42f),(-74f,40f),(-76f,36f),(-79f,33f),(-81f,29f),(-80f,25f),(-83f,27f),(-85f,30f),(-89f,30f),(-94f,30f),(-97f,27f),(-97f,23f),(-95f,19f),(-91f,19f),(-87f,21f),(-88f,16f),(-83f,9f),(-79f,9f),(-83f,14f),(-88f,14f),(-92f,15f),(-97f,16f),(-102f,18f),(-105f,21f),(-109f,24f),(-112f,29f),(-117f,33f),(-121f,35f),(-124f,40f),(-124f,46f),(-128f,51f),(-133f,56f),(-145f,60f),(-155f,59f),(-162f,61f),(-168f,65f)},
        new[]{(-58f,64f),(-52f,60f),(-44f,60f),(-40f,63f),(-32f,68f),(-22f,70f),(-20f,76f),(-28f,80f),(-45f,80f),(-58f,76f),(-55f,70f),(-58f,64f)},
        new[]{(-79f,9f),(-72f,12f),(-64f,10f),(-52f,5f),(-44f,-3f),(-35f,-8f),(-39f,-14f),(-40f,-21f),(-48f,-26f),(-52f,-33f),(-58f,-39f),(-65f,-41f),(-65f,-45f),(-67f,-50f),(-68f,-54f),(-71f,-54f),(-74f,-50f),(-73f,-44f),(-73f,-37f),(-71f,-30f),(-70f,-20f),(-70f,-15f),(-75f,-15f),(-79f,-8f),(-81f,-4f),(-80f,1f),(-77f,4f),(-79f,9f)},
        new[]{(-6f,35f),(3f,37f),(10f,37f),(11f,34f),(20f,32f),(30f,31f),(34f,28f),(35f,24f),(38f,21f),(40f,15f),(43f,12f),(48f,11f),(51f,12f),(48f,5f),(42f,-2f),(40f,-10f),(39f,-18f),(35f,-24f),(31f,-29f),(26f,-34f),(19f,-35f),(16f,-29f),(13f,-20f),(12f,-15f),(13f,-7f),(9f,-1f),(6f,4f),(-3f,5f),(-8f,5f),(-13f,8f),(-16f,12f),(-17f,16f),(-16f,21f),(-15f,26f),(-10f,31f),(-6f,35f)},
        new[]{(44f,-16f),(48f,-14f),(50f,-17f),(48f,-22f),(45f,-25f),(44f,-21f),(43f,-18f),(44f,-16f)},
        new[]{(-9f,37f),(-9f,43f),(-2f,44f),(-4f,48f),(0f,50f),(5f,53f),(8f,55f),(10f,58f),(5f,59f),(5f,61f),(10f,64f),(14f,67f),(20f,69f),(28f,71f),(35f,68f),(45f,68f),(55f,69f),(68f,70f),(78f,72f),(92f,75f),(104f,77f),(114f,73f),(127f,72f),(140f,72f),(152f,70f),(163f,69f),(173f,67f),(179f,65f),(170f,60f),(162f,58f),(157f,52f),(151f,46f),(142f,43f),(141f,37f),(136f,35f),(129f,34f),(126f,38f),(122f,31f),(120f,26f),(113f,22f),(109f,18f),(107f,12f),(104f,8f),(101f,3f),(99f,7f),(97f,13f),(94f,17f),(91f,22f),(88f,22f),(84f,19f),(80f,14f),(77f,8f),(74f,14f),(70f,21f),(66f,25f),(61f,25f),(57f,27f),(52f,28f),(49f,30f),(51f,25f),(56f,24f),(59f,22f),(56f,17f),(50f,15f),(44f,13f),(42f,15f),(39f,20f),(35f,28f),(36f,34f),(30f,36f),(27f,37f),(26f,38f),(23f,36f),(22f,38f),(19f,41f),(16f,39f),(18f,40f),(15f,42f),(12f,44f),(8f,44f),(7f,44f),(3f,43f),(1f,40f),(-1f,38f),(-6f,36f),(-9f,37f)},
        new[]{(-5f,50f),(-3f,53f),(-5f,56f),(-3f,58f),(-1f,55f),(1f,52f),(0f,51f),(-5f,50f)},
        new[]{(131f,30f),(135f,32f),(138f,33f),(141f,34f),(143f,35f),(144f,38f),(145f,41f),(147f,44f),(145f,46f),(142f,42f),(140f,36f),(136f,33f),(132f,31f),(131f,30f)},
        new[]{(95f,5f),(99f,2f),(103f,-2f),(106f,-5f),(102f,-4f),(97f,1f),(95f,5f)},
        new[]{(109f,1f),(113f,3f),(117f,4f),(119f,1f),(117f,-3f),(112f,-3f),(109f,-1f),(109f,1f)},
        new[]{(106f,-6f),(112f,-7f),(118f,-8f),(114f,-9f),(107f,-8f),(106f,-6f)},
        new[]{(119f,-1f),(123f,0f),(124f,-3f),(120f,-5f),(119f,-3f),(119f,-1f)},
        new[]{(131f,-1f),(137f,-2f),(143f,-4f),(148f,-7f),(150f,-10f),(145f,-8f),(139f,-7f),(133f,-4f),(131f,-1f)},
        new[]{(120f,18f),(122f,16f),(121f,13f),(123f,10f),(121f,8f),(120f,12f),(119f,16f),(120f,18f)},
        new[]{(114f,-22f),(113f,-26f),(115f,-33f),(118f,-35f),(124f,-33f),(130f,-32f),(135f,-35f),(138f,-36f),(140f,-38f),(145f,-38f),(150f,-37f),(153f,-31f),(153f,-26f),(151f,-22f),(149f,-20f),(146f,-19f),(143f,-15f),(142f,-11f),(141f,-14f),(140f,-18f),(136f,-15f),(135f,-12f),(132f,-11f),(129f,-14f),(126f,-14f),(122f,-17f),(118f,-20f),(114f,-22f)},
        new[]{(167f,-45f),(171f,-42f),(174f,-39f),(176f,-37f),(178f,-37f),(175f,-40f),(172f,-43f),(168f,-47f),(167f,-45f)},
    };

    static float[] LandMask(int w, int h)
    {
        var mask = new float[w * h];
        for (int y = 0; y < h; y++)
        {
            float lat = 90 - (y + 0.5f) / h * 180;
            if (lat < -68) { for (int x = 0; x < w; x++) mask[y * w + x] = 1; continue; }
            foreach (var poly in Continents)
            {
                var hits = new List<float>();
                for (int i = 0; i < poly.Length - 1; i++)
                {
                    var (lon1, lat1) = poly[i]; var (lon2, lat2) = poly[i + 1];
                    if ((lat1 <= lat && lat2 > lat) || (lat2 <= lat && lat1 > lat))
                        hits.Add(lon1 + (lat - lat1) / (lat2 - lat1) * (lon2 - lon1));
                }
                hits.Sort();
                for (int k = 0; k + 1 < hits.Count; k += 2)
                {
                    int x0 = Math.Max(0, (int)((hits[k] + 180) / 360 * w));
                    int x1 = Math.Min(w - 1, (int)((hits[k + 1] + 180) / 360 * w));
                    for (int x = x0; x <= x1; x++) mask[y * w + x] = 1;
                }
            }
        }
        return mask;
    }
    static float[] Blur(float[] src, int w, int h, int radius)
    {
        var tmp = new float[src.Length]; var dst = new float[src.Length];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float s = 0;
                for (int k = -radius; k <= radius; k++)
                    s += src[y * w + ((x + k) % w + w) % w];
                tmp[y * w + x] = s / (2 * radius + 1);
            }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float s = 0;
                for (int k = -radius; k <= radius; k++)
                    s += tmp[Math.Clamp(y + k, 0, h - 1) * w + x];
                dst[y * w + x] = s / (2 * radius + 1);
            }
        return dst;
    }

    // Earth texture: real NASA Blue Marble Next Generation (July
    // 2004, topography + bathymetry), equirectangular, public
    // domain. Credit: NASA Earth Observatory / Reto Stockli.
    // Source: https://eoimages.gsfc.nasa.gov/images/imagerecords/
    // 73000/73751/world.topo.bathy.200407.3x5400x2700.jpg
    // (5400x2700, downscaled to 2048x1024 as Assets/earth.jpg,
    // copied to output/publish by the csproj Content item).
    // UVs already match: UvSphere u=(lon+180)/360, v=(90-lat)/180.
    // If the asset is missing/corrupt, fall back to the generated
    // continent texture below so Earth still renders offline.
    static DecodedTexture? LoadEarthAsset()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory,
                                       "Assets", "earth.jpg");
            if (!File.Exists(path)) return null;
            using var image = SixLabors.ImageSharp.Image
                .Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(path);
            // sanity: equirectangular 2:1, big enough to be the
            // real map (not a placeholder)
            if (image.Width < 1024 ||
                Math.Abs(image.Width - 2 * image.Height) > 2)
                return null;
            var rgba = new byte[image.Width * image.Height * 4];
            image.CopyPixelDataTo(rgba);
            return new DecodedTexture
            {
                Name = "earth-nasa-blue-marble",
                Width = image.Width, Height = image.Height, Rgba = rgba,
            };
        }
        catch { return null; }
    }

    static readonly Lazy<DecodedTexture> _earth = new(() =>
        LoadEarthAsset() ?? GeneratedEarth());

    static DecodedTexture GeneratedEarth()
    {
        const int w = 1024, h = 512;
        var mask = LandMask(w, h);
        var soft = Blur(mask, w, h, 2);
        var coast = Blur(mask, w, h, 5);
        return Make("earth-procedural", w, h, (u, v) =>
        {
            int x = Math.Min(w - 1, (int)(u * w)), y = Math.Min(h - 1, (int)(v * h));
            float lat = 90 - v * 180, alon = Math.Abs(lat);
            float n = Fbm(u, v, 7), n2 = Fbm(u, v, 13);
            // fractal coast: noise breaks the straight polygon edges
            float land = Smooth(0.40f, 0.60f, soft[y * w + x] + (n - 0.5f) * 0.34f);
            float depth = 0.55f + 0.45f * n2;
            var ocean = (8 + 22 * depth, 42 + 52 * depth, 96 + 78 * depth);
            float shallow = Math.Clamp(coast[y * w + x] * 1.6f, 0, 1) * 0.45f;
            ocean = Mix(ocean, (28f, 120f, 150f), shallow);
            var green = (34f, 104f, 52f); var trop = (24f, 92f, 44f);
            var cold = (96f, 104f, 78f); var dry = (168f, 132f, 70f);
            var baseCol = (green.Item1 * (0.75f + 0.5f * n),
                           green.Item2 * (0.75f + 0.5f * n),
                           green.Item3 * (0.75f + 0.5f * n));
            baseCol = Mix(baseCol, (trop.Item1 * (0.8f + 0.45f * n),
                trop.Item2 * (0.8f + 0.45f * n), trop.Item3 * (0.8f + 0.45f * n)),
                Smooth(24, 10, alon));
            baseCol = Mix(baseCol, (cold.Item1 * (0.8f + 0.4f * n),
                cold.Item2 * (0.8f + 0.4f * n), cold.Item3 * (0.8f + 0.4f * n)),
                Smooth(46, 62, alon));
            float desert = Math.Clamp(1 - Math.Abs(alon - 25) / 14f, 0, 1) *
                           Math.Clamp(n * 1.7f - 0.35f, 0, 1);
            baseCol = Mix(baseCol, dry, desert * 0.85f);
            float shade = 0.82f + 0.36f * n2;
            baseCol = (baseCol.Item1 * shade, baseCol.Item2 * shade,
                       baseCol.Item3 * shade);
            var col = Mix(ocean, baseCol, land);
            float ice = Smooth(66 + 7 * n, 73 + 7 * n, alon);
            col = Mix(col, (238f, 244f, 248f), ice);
            return (col.Item1, col.Item2, col.Item3, 1f);
        });
    }
    public static DecodedTexture Earth => _earth.Value;

    static readonly Lazy<DecodedTexture> _clouds = new(() =>
        Make("clouds-procedural", 512, 256, (u, v) =>
        {
            float n = Fbm(u, v, 31, 6) * 0.65f + Fbm(u, v, 47, 4) * 0.35f;
            float a = Smooth(0.56f, 0.82f, n) * 0.60f;
            float shade = 225 + 30 * n;
            return (shade, shade, shade + 4, a);
        }));
    public static DecodedTexture Clouds => _clouds.Value;

    static DecodedTexture Rocky(string name, (float, float, float) dark,
        (float, float, float) light, int seed, float maria = 0) =>
        Make(name, 512, 256, (u, v) =>
        {
            float n = Fbm(u, v, seed, 6), n2 = Fbm(u, v, seed + 5, 8);
            float t = Math.Clamp(n * 0.8f + n2 * 0.45f - 0.12f, 0, 1);
            var col = Mix(dark, light, t);
            if (maria > 0)
                col = Mix(col, (52f, 54f, 60f),
                          Smooth(0.58f, 0.72f, Fbm(u, v, seed + 9, 3)) * maria);
            float crater = Smooth(0.86f, 0.95f, n2) * 0.25f;
            col = Mix(col, dark, crater);
            float lat = Math.Abs(90 - v * 180);
            col = Mix(col, (240f, 242f, 245f), Smooth(78, 86, lat));
            return (col.Item1, col.Item2, col.Item3, 1f);
        });

    // Moon: mid-grey regolith, small/subtle maria (the old Rocky
    // maria read as two big cartoon spots on the small moon beside
    // Earth, and its white polar cap blew out to a white disc),
    // plus a stamped field of small craters (dark bowl, bright rim)
    // so it still reads as the Moon up close. No polar ice cap.
    static DecodedTexture MoonTexture()
    {
        const int w = 1024, h = 512;
        var tex = Make("moon-craters", w, h, (u, v) =>
        {
            float n = Fbm(u, v, 61, 6), n2 = Fbm(u, v, 66, 8);
            float fine = Fbm(u * 3 % 1, v, 67, 5);
            float g = 118 + 52 * n + 26 * n2 + 18 * (fine - 0.5f);
            // maria: smaller patches, gentle darkening only
            float maria = Smooth(0.60f, 0.78f,
                                 Fbm(u * 2 % 1, v, 70, 4));
            g *= 1 - 0.24f * maria;
            return (g, g + 2, g + 7, 1f);
        });
        // stamp craters (seeded, deterministic; wraps in x)
        var rng = new Random(61);
        for (int i = 0; i < 1100; i++)
        {
            float cx = (float)rng.NextDouble() * w;
            // bias away from poles (equirect stretch)
            float cy = h * (0.06f + 0.88f * (float)rng.NextDouble());
            float r = 1.2f + 13f * MathF.Pow((float)rng.NextDouble(), 3f);
            int x0 = (int)MathF.Floor(cx - r * 1.6f);
            int x1 = (int)MathF.Ceiling(cx + r * 1.6f);
            int y0 = Math.Max(0, (int)MathF.Floor(cy - r * 1.6f));
            int y1 = Math.Min(h - 1, (int)MathF.Ceiling(cy + r * 1.6f));
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    float dx = (x - cx) / r, dy = (y - cy) / r;
                    float t = MathF.Sqrt(dx * dx + dy * dy);
                    if (t > 1.6f) continue;
                    float shade = 1f;
                    if (t < 1f) shade -= 0.13f * (1 - t * t); // bowl
                    float rim = MathF.Exp(-MathF.Pow((t - 1f) / 0.20f, 2f));
                    // rim catches light on the sun (+x) side
                    shade += 0.15f * rim * (0.55f + 0.45f * dx);
                    int xx = ((x % w) + w) % w;
                    int o = (y * w + xx) * 4;
                    for (int c = 0; c < 3; c++)
                        tex.Rgba[o + c] = B(tex.Rgba[o + c] * shade);
                }
        }
        return tex;
    }
    static readonly Lazy<DecodedTexture> _moon = new(MoonTexture);
    public static DecodedTexture Moon => _moon.Value;
    static readonly Lazy<DecodedTexture> _mars = new(() =>
        Rocky("mars-procedural", (112f, 52f, 30f), (216f, 128f, 76f), 71, 0.35f));
    public static DecodedTexture Mars => _mars.Value;

    static readonly Lazy<DecodedTexture> _sun = new(() =>
        Make("sun-procedural", 512, 256, (u, v) =>
        {
            float n = Fbm(u, v, 83, 7), n2 = Fbm(u, v, 89, 9);
            var col = Mix((214f, 96f, 12f), (255f, 196f, 64f),
                          Math.Clamp(n * 0.9f + n2 * 0.4f - 0.1f, 0, 1));
            col = Mix(col, (255f, 240f, 180f), Smooth(0.78f, 0.92f, n2) * 0.8f);
            col = Mix(col, (150f, 54f, 8f), Smooth(0.72f, 0.85f, Fbm(u, v, 97, 3)) * 0.55f);
            return (col.Item1, col.Item2, col.Item3, 1f);
        }));
    public static DecodedTexture Sun => _sun.Value;

    static DecodedTexture Banded(string name, (float, float, float)[] bands,
        int seed, bool redSpot = false) =>
        Make(name, 512, 256, (u, v) =>
        {
            float warp = (Fbm(u, v, seed, 4) - 0.5f) * 0.06f;
            float t = (v + warp) * (bands.Length - 1);
            int i = Math.Clamp((int)MathF.Floor(t), 0, bands.Length - 2);
            var col = Mix(bands[i], bands[i + 1], Smooth(0.25f, 0.75f, t - i));
            float n = Fbm(u, v, seed + 3, 6);
            col = (col.Item1 * (0.9f + 0.2f * n), col.Item2 * (0.9f + 0.2f * n),
                   col.Item3 * (0.9f + 0.2f * n));
            if (redSpot)
            {
                float du = (u - 0.68f) * 2.6f, dv = (v - 0.62f) * 5.2f;
                float d = du * du + dv * dv;
                col = Mix(col, (196f, 84f, 52f), Smooth(1.0f, 0.35f, d) * 0.9f);
            }
            return (col.Item1, col.Item2, col.Item3, 1f);
        });

    static readonly Lazy<DecodedTexture> _jupiter = new(() => Banded(
        "jupiter-procedural",
        new[] { (150f, 128f, 104f), (222f, 202f, 172f), (176f, 140f, 104f),
                (238f, 222f, 192f), (196f, 154f, 112f), (230f, 210f, 182f),
                (158f, 128f, 100f), (214f, 192f, 162f), (140f, 118f, 96f) },
        101, redSpot: true));
    public static DecodedTexture Jupiter => _jupiter.Value;
    static readonly Lazy<DecodedTexture> _saturn = new(() => Banded(
        "saturn-procedural",
        new[] { (172f, 152f, 118f), (226f, 206f, 168f), (200f, 178f, 140f),
                (238f, 224f, 192f), (206f, 184f, 146f), (228f, 210f, 176f),
                (176f, 156f, 122f) },
        103));
    public static DecodedTexture Saturn => _saturn.Value;

    // Accretion disc: u around, v inner->outer. White-hot inner edge,
    // orange/gold mid, transparent outer; azimuthal streak noise.
    static readonly Lazy<DecodedTexture> _disc = new(() =>
        Make("accretion-disc", 512, 128, (u, v) =>
        {
            float streak = Fbm(u * 3 % 1, v, 113, 5);
            float bright = MathF.Pow(1 - v, 1.6f);
            var col = Mix((120f, 44f, 10f), (255f, 150f, 44f),
                          Math.Clamp(bright * 1.5f, 0, 1));
            col = Mix(col, (255f, 244f, 214f), Smooth(0.16f, 0.0f, v));
            float a = Math.Clamp((1 - v * 0.92f) * (0.55f + 0.65f * streak), 0, 1);
            a *= Smooth(0.0f, 0.05f, v) * 0.35f + 0.65f;
            float glow = 0.75f + 0.55f * bright + 0.35f * streak;
            return (col.Item1 * glow, col.Item2 * glow, col.Item3 * glow, a);
        }));
    public static DecodedTexture Disc => _disc.Value;

    // Saturn rings: u around, v inner->outer, banded alpha.
    static readonly Lazy<DecodedTexture> _rings = new(() =>
        Make("planet-rings", 256, 128, (u, v) =>
        {
            float band = 0.55f + 0.45f * MathF.Sin(v * 46 + Fbm(u, v, 127, 3) * 3);
            float a = Smooth(0.02f, 0.14f, v) * Smooth(1.0f, 0.78f, v) *
                      (0.35f + 0.6f * band);
            if (v is > 0.58f and < 0.66f) a *= 0.25f; // Cassini gap
            var col = Mix((150f, 132f, 104f), (232f, 218f, 190f), band);
            return (col.Item1, col.Item2, col.Item3, a);
        }));
    public static DecodedTexture Rings => _rings.Value;

    // Spiral galaxy face-on texture (alpha), for a flat disc mesh.
    static readonly Lazy<DecodedTexture> _galaxy = new(() =>
        Make("galaxy-procedural", 512, 512, (u, v) =>
        {
            float x = (u - 0.5f) * 2, y = (v - 0.5f) * 2;
            float r = MathF.Sqrt(x * x + y * y);
            float ang = MathF.Atan2(y, x);
            float arm = MathF.Pow(0.5f + 0.5f *
                MathF.Cos(2 * ang + r * 7.5f), 3f);
            float n = Fbm(u, v, 131, 6);
            float density = MathF.Exp(-r * 2.6f) * (0.25f + 1.15f * arm) *
                            (0.55f + 0.8f * n);
            float core = MathF.Exp(-r * r * 22f);
            var col = Mix((96f, 128f, 220f), (255f, 214f, 160f),
                          Math.Clamp(core * 1.4f + (1 - r) * 0.35f, 0, 1));
            float a = Math.Clamp(density + core, 0, 1) * Smooth(1.0f, 0.82f, r);
            return (col.Item1, col.Item2, col.Item3, a);
        }));
    public static DecodedTexture Galaxy => _galaxy.Value;
}

public static class MeshLibrary
{
    static Color C(byte r, byte g, byte b) => Color.FromArgb(255, r, g, b);
    static readonly Color Orange = C(255, 138, 31), Amber = C(255, 190, 90), Red = C(225, 45, 40),
        DarkRed = C(150, 28, 26), Blue = C(45, 110, 220), DeepBlue = C(25, 60, 140),
        Cyan = C(60, 210, 235), Green = C(55, 185, 85), DarkGreen = C(32, 120, 58),
        White = C(242, 240, 236), Silver = C(185, 190, 198), Dark = C(38, 40, 48),
        Black = C(18, 18, 22), Gold = C(240, 185, 60), Brown = C(130, 82, 45),
        Cream = C(240, 228, 205), Purple = C(150, 80, 220), Pink = C(245, 120, 175),
        GlassBlue = C(90, 170, 230), Skin = C(240, 195, 160);

    static Mesh M(string name, params PartBuilder[] parts)
    {
        var mesh = new Mesh { Name = name };
        mesh.Parts.AddRange(parts.Select(p => p.Part));
        mesh.MaterialCount = mesh.Parts.Count;
        mesh.TextureCount = mesh.Parts
            .Select(pt => pt.BaseTexture).Where(t => t != null)
            .Distinct().Count();
        return mesh.Normalized();
    }
    static PartBuilder B(string n, Color c, byte a = 255, bool ds = false) => new(n, c, a, ds);
    static Vector3 V(float x, float y, float z = 0) => new(x, y, z);

    public static readonly Dictionary<string, Func<Mesh>> Builders = new()
    {
        ["car"] = Car, ["rocket"] = Rocket, ["plane"] = Plane, ["bike"] = Bike,
        ["heart"] = Heart, ["earth"] = Earth, ["house"] = House, ["tree"] = Tree,
        ["phone"] = Phone, ["laptop"] = Laptop, ["chair"] = Chair, ["table"] = Table,
        ["cup"] = Cup, ["key"] = Key, ["shield"] = Shield, ["clock"] = Clock,
        ["music note"] = MusicNote, ["sword"] = Sword, ["robot"] = Robot,
        ["taj mahal"] = TajMahal, ["dna"] = Dna, ["cube"] = Cube,
        ["sphere"] = SphereObj, ["torus"] = TorusObj, ["star"] = Star,
        // v2.7 Top5: +25 objects (50 total), detailed multi-part meshes
        ["train"] = Train, ["ship"] = Ship, ["helicopter"] = Helicopter,
        ["bus"] = Bus, ["truck"] = Truck, ["camera"] = CameraObj,
        ["watch"] = Watch, ["glasses"] = Glasses, ["book"] = Book,
        ["guitar"] = Guitar, ["football"] = Football, ["umbrella"] = Umbrella,
        ["lamp"] = Lamp, ["sofa"] = Sofa, ["bed"] = Bed, ["bridge"] = Bridge,
        ["castle"] = Castle, ["lighthouse"] = Lighthouse, ["windmill"] = Windmill,
        ["satellite"] = Satellite, ["telescope"] = Telescope,
        ["microscope"] = Microscope, ["atom"] = Atom, ["snowman"] = Snowman,
        ["penguin"] = Penguin,
        // premium space / body objects (textured procedural, exact names)
        ["black hole"] = BlackHole, ["moon"] = MoonObj, ["sun"] = SunObj,
        ["mars"] = MarsObj, ["jupiter"] = JupiterObj, ["saturn"] = SaturnObj,
        ["planet"] = SaturnObj, ["brain"] = BrainObj, ["galaxy"] = GalaxyObj,
        ["solar system"] = SolarSystem, ["asteroid"] = AsteroidObj,
        // v5.8.1 red/gold armored hero (Iron Man-style, honest
        // procedural fallback when no free exact model exists)
        ["armor"] = Armor,
    };
    public static string[] Names => Builders.Keys.OrderBy(k => k).ToArray();
    public static Mesh Build(string name) => Builders[name]();

    // v3.0 detailed sports car: lofted smooth body + glass cabin,
    // grille slats, LED lights, mirrors, door lines/handles, spoked
    // wheels with brake discs, exhausts, bumpers, spoiler.
    static Mesh Car()
    {
        var body = B("body paint", Red).Loft(new[]
        {
            (-1.28f,-0.10f,0.16f,0.34f,0.10f), (-1.22f,-0.08f,0.24f,0.47f,0.12f),
            (-0.95f,-0.05f,0.27f,0.50f,0.13f), (-0.45f,-0.03f,0.28f,0.51f,0.13f),
            ( 0.10f,-0.03f,0.27f,0.51f,0.13f), ( 0.60f,-0.05f,0.25f,0.50f,0.12f),
            ( 0.98f,-0.09f,0.21f,0.47f,0.11f), ( 1.22f,-0.14f,0.16f,0.42f,0.10f),
            ( 1.32f,-0.17f,0.11f,0.34f,0.08f),
        }, 30);
        var cabin = B("cabin glass", GlassBlue).Loft(new[]
        {
            (-0.78f,0.24f,0.04f,0.28f,0.04f), (-0.55f,0.31f,0.13f,0.40f,0.09f),
            (-0.18f,0.34f,0.15f,0.42f,0.10f), ( 0.22f,0.33f,0.14f,0.41f,0.10f),
            ( 0.55f,0.27f,0.09f,0.36f,0.07f), ( 0.76f,0.20f,0.03f,0.26f,0.03f),
        }, 28);
        var roof = B("roof paint", DarkRed).RoundedBox(V(-0.02f,0.475f), V(0.82f,0.055f,0.76f), 0.028f);
        var pillars = B("pillars", Dark);
        foreach (float pz in new[]{-0.42f,0.42f})
        {
            pillars.Tube(new[]{V(-0.58f,0.20f,pz),V(-0.40f,0.46f,pz*0.92f)},0.032f);
            pillars.Tube(new[]{V(0.52f,0.20f,pz),V(0.30f,0.46f,pz*0.92f)},0.032f);
            pillars.Box(V(-0.02f,0.33f,pz),V(0.045f,0.26f,0.035f));
        }
        var grille = B("grille chrome", Dark).RoundedBox(V(1.30f,-0.16f),V(0.10f,0.20f,0.62f),0.04f);
        for (int i=0;i<5;i++)
            grille.Box(V(1.36f,-0.23f+i*0.045f),V(0.03f,0.018f,0.54f));
        var lights = B("headlights led", C(210,235,255));
        var tails = B("taillights led", C(255,60,60));
        foreach (float lz in new[]{-0.32f,0.32f})
        {
            lights.RoundedBox(V(1.27f,0.02f,lz),V(0.12f,0.11f,0.26f),0.04f,rotZ:-0.15f);
            lights.Sphere(V(1.33f,0.02f,lz),0.045f,28, 20);
            tails.RoundedBox(V(-1.28f,0.04f,lz),V(0.08f,0.09f,0.28f),0.035f);
        }
        var trim = B("trim chrome", Silver);
        var darkTrim = B("dark trim", Dark);
        foreach (float sz in new[]{-0.515f,0.515f})
        {
            darkTrim.Box(V(-0.05f,-0.02f,sz),V(0.015f,0.26f,0.008f)); // door shut line
            darkTrim.Box(V(0.42f,-0.02f,sz),V(0.015f,0.26f,0.008f));
            trim.RoundedBox(V(0.28f,0.13f,sz),V(0.20f,0.035f,0.03f),0.015f); // handle
            darkTrim.RoundedBox(V(0f,-0.34f,sz*0.98f),V(1.55f,0.10f,0.05f),0.03f); // skirt
            trim.Tube(new[]{V(0.52f,0.28f,sz),V(0.58f,0.36f,sz*1.12f)},0.022f); // mirror stalk
        }
        var mirrors = B("mirrors", Red);
        foreach (float mz in new[]{-0.60f,0.60f})
            mirrors.RoundedBox(V(0.58f,0.38f,mz),V(0.15f,0.10f,0.06f),0.028f);
        var bumpers = B("bumpers paint", DarkRed)
            .RoundedBox(V(1.24f,-0.34f),V(0.22f,0.14f,0.92f),0.05f)
            .RoundedBox(V(-1.24f,-0.32f),V(0.20f,0.16f,0.92f),0.05f);
        var exhaust = B("exhaust chrome", Silver);
        foreach (float ez in new[]{-0.28f,0.28f})
            exhaust.Cylinder(V(-1.38f,-0.34f,ez),V(-1.24f,-0.34f,ez),0.055f,0.06f,32);
        var spoiler = B("spoiler paint", Dark)
            .RoundedBox(V(-1.12f,0.40f),V(0.34f,0.045f,1.02f),0.02f,rotZ:0.16f)
            .Box(V(-1.04f,0.26f,0.34f),V(0.06f,0.24f,0.06f))
            .Box(V(-1.04f,0.26f,-0.34f),V(0.06f,0.24f,0.06f));
        var tires = B("tires rubber", Black); var rims = B("rims chrome", Silver);
        var brakes = B("brake discs", C(150,150,158));
        foreach (float wx in new[]{-0.82f,0.82f})
            foreach (float wz in new[]{-0.48f,0.48f})
            {
                tires.Torus(V(wx,-0.42f,wz),0.20f,0.085f,32,12);
                brakes.Cylinder(V(wx,-0.42f,wz-0.035f),V(wx,-0.42f,wz+0.035f),0.14f,0.14f,40);
                rims.Torus(V(wx,-0.42f,wz + Math.Sign(wz)*0.055f),0.155f,0.028f,28,10);
                rims.Sphere(V(wx,-0.42f,wz + Math.Sign(wz)*0.07f),0.05f,16,12);
                for (int i=0;i<5;i++)
                {
                    float a=i*MathF.Tau/5+0.4f;
                    rims.Tube(new[]{V(wx,-0.42f,wz+Math.Sign(wz)*0.06f),
                        V(wx+0.15f*MathF.Cos(a),-0.42f+0.15f*MathF.Sin(a),wz+Math.Sign(wz)*0.06f)},0.026f);
                }
            }
        return M("car", body, cabin, roof, pillars, grille, lights, tails,
                 trim, darkTrim, mirrors, bumpers, exhaust, spoiler,
                 tires, brakes, rims);
    }

    static Mesh Rocket()
    {
        var body = B("body", White).Cylinder(V(0, -0.75f), V(0, 0.55f), 0.34f, 0.34f, 36)
            .Sphere(V(0, -0.75f), 0.34f, 36, 18, V(1, 0.45f, 1));
        var nose = B("nose", Red).Cone(V(0, 0.55f), V(0, 1.25f), 0.34f, 36);
        var band = B("band", Orange).Cylinder(V(0, 0.42f), V(0, 0.56f), 0.355f, 0.355f, 36);
        var window = B("window", DeepBlue).Sphere(V(0, 0.12f, 0.30f), 0.15f, 30, 20, V(1, 1, 0.55f));
        var rim = B("rim", Gold).Torus(V(0, 0.12f, 0.34f), 0.155f, 0.028f, 24, 8);
        var fins = B("fins", Red);
        for (int i = 0; i < 3; i++)
        {
            float a = i * MathF.Tau / 3 + 0.5f;
            var dir = V(MathF.Cos(a), 0, MathF.Sin(a));
            var side = V(-MathF.Sin(a), 0, MathF.Cos(a));
            var p0 = dir * 0.30f + V(0, -0.25f); var p1 = dir * 0.72f + V(0, -0.95f);
            var p2 = dir * 0.30f + V(0, -0.85f);
            fins.Tri(p0 - side * 0.035f, p1 - side * 0.035f, p2 - side * 0.035f);
            fins.Tri(p0 + side * 0.035f, p2 + side * 0.035f, p1 + side * 0.035f);
            fins.Quad(p0 - side * 0.035f, p0 + side * 0.035f, p1 + side * 0.035f, p1 - side * 0.035f);
            fins.Quad(p1 - side * 0.035f, p1 + side * 0.035f, p2 + side * 0.035f, p2 - side * 0.035f);
        }
        var flame = B("flame", Orange, 200).Cone(V(0, -1.28f), V(0, -0.82f), 0.20f, 30);
        var flameCore = B("flame core", Amber, 220).Cone(V(0, -1.12f), V(0, -0.82f), 0.11f, 26);
        var portholes = B("portholes", GlassBlue);
        foreach (float pa in new[] { 2.2f, 4.2f })
            portholes.Sphere(V(0.30f * MathF.Sin(pa), -0.28f, 0.30f * MathF.Cos(pa)),
                             0.085f, 26, 18, V(1, 1, 0.6f));
        var nozzle = B("nozzle metal", Dark)
            .Cylinder(V(0, -0.92f), V(0, -0.72f), 0.20f, 0.13f, 32);
        return M("rocket", body, nose, band, window, rim, fins, flame, flameCore,
                 portholes, nozzle);
    }

    static Mesh Plane()
    {
        var fus = B("fuselage", White).Cylinder(V(-1.05f, 0), V(0.75f, 0), 0.24f, 0.24f, 34)
            .Sphere(V(-1.05f, 0), 0.24f, 30, 20, V(0.8f, 1, 1));
        var nose = B("nose", Silver).Cone(V(0.75f, 0), V(1.35f, 0), 0.24f, 34);
        var cockpit = B("cockpit", DeepBlue).Sphere(V(0.72f, 0.13f), 0.17f, 28, 18, V(1.3f, 0.75f, 0.95f));
        var stripe = B("stripe", Blue).Cylinder(V(-0.9f, 0.02f), V(0.7f, 0.02f), 0.245f, 0.245f, 34);
        // wings: swept boxes each side
        var wings = B("wings", Silver)
            .Box(V(-0.05f, -0.06f, 0.72f), V(0.62f, 0.05f, 1.15f), rotY: 0.42f)
            .Box(V(-0.05f, -0.06f, -0.72f), V(0.62f, 0.05f, 1.15f), rotY: -0.42f);
        var tail = B("tail", Blue)
            .Box(V(-1.12f, 0.28f), V(0.42f, 0.55f, 0.05f), rotZ: -0.35f)
            .Box(V(-1.08f, 0.05f, 0.34f), V(0.36f, 0.04f, 0.62f), rotY: 0.4f)
            .Box(V(-1.08f, 0.05f, -0.34f), V(0.36f, 0.04f, 0.62f), rotY: -0.4f);
        var paxWindows = B("windows", GlassBlue);
        for (int i = 0; i < 9; i++)
        {
            float wx = -0.82f + i * 0.17f;
            paxWindows.Sphere(V(wx, 0.10f, 0.225f), 0.045f, 20, 14, V(1.25f, 0.8f, 0.4f));
            paxWindows.Sphere(V(wx, 0.10f, -0.225f), 0.045f, 20, 14, V(1.25f, 0.8f, 0.4f));
        }
        var winglets = B("winglets", Blue)
            .Box(V(-0.42f, 0.08f, 1.22f), V(0.30f, 0.34f, 0.045f), rotY: 0.42f)
            .Box(V(-0.42f, 0.08f, -1.22f), V(0.30f, 0.34f, 0.045f), rotY: -0.42f);
        var engines = B("engines", Dark)
            .Cylinder(V(0.12f, -0.24f, 0.62f), V(0.48f, -0.24f, 0.62f), 0.13f, 0.13f, 28)
            .Cylinder(V(0.12f, -0.24f, -0.62f), V(0.48f, -0.24f, -0.62f), 0.13f, 0.13f, 28);
        var intakes = B("intakes metal", Silver)
            .Cylinder(V(0.46f, -0.24f, 0.62f), V(0.52f, -0.24f, 0.62f), 0.105f, 0.105f, 28)
            .Cylinder(V(0.46f, -0.24f, -0.62f), V(0.52f, -0.24f, -0.62f), 0.105f, 0.105f, 28);
        return M("plane", fus, nose, cockpit, stripe, wings, tail, engines,
                 paxWindows, winglets, intakes);
    }

    static Mesh Bike()
    {
        var wheels = B("wheels", Black)
            .Torus(V(-0.85f, -0.45f), 0.42f, 0.09f, 22, 9)
            .Torus(V(0.85f, -0.45f), 0.42f, 0.09f, 22, 9);
        var spokes = B("spokes", Silver);
        foreach (float wx in new[] { -0.85f, 0.85f })
        {
            spokes.Sphere(V(wx, -0.45f), 0.09f, 24, 17);
            for (int i = 0; i < 6; i++)
            {
                float a = i * MathF.PI / 3;
                spokes.Cylinder(V(wx, -0.45f), V(wx + 0.40f * MathF.Cos(a), -0.45f + 0.40f * MathF.Sin(a)), 0.022f, 0.022f, 18, caps: false);
            }
        }
        var frame = B("frame", Orange).Tube(new[]
        {
            V(-0.85f,-0.45f), V(-0.25f,0.18f), V(0.45f,0.22f), V(0.85f,-0.45f),
        }, 0.045f).Tube(new[] { V(-0.25f,0.18f), V(0.05f,-0.42f), V(0.45f,0.22f) }, 0.045f)
         .Tube(new[] { V(0.05f,-0.42f), V(-0.85f,-0.45f) }, 0.04f);
        var seat = B("seat", Dark).Box(V(-0.32f, 0.30f), V(0.42f, 0.09f, 0.20f), rotZ: 0.06f);
        var tank = B("tank", Red).Sphere(V(0.18f, 0.16f), 0.24f, 30, 20, V(1.5f, 0.75f, 0.8f));
        var engine = B("engine", Silver).Box(V(0.05f, -0.38f), V(0.45f, 0.34f, 0.30f));
        var bars = B("handlebar", Dark)
            .Cylinder(V(0.45f, 0.22f), V(0.55f, 0.52f), 0.035f, 0.035f, 20)
            .Cylinder(V(0.55f, 0.52f, -0.34f), V(0.55f, 0.52f, 0.34f), 0.03f, 0.03f, 20)
            .Cylinder(V(0.55f, 0.52f), V(0.85f, -0.45f), 0.04f, 0.04f, 20);
        var lamp = B("lamp", Amber).Sphere(V(0.66f, 0.38f), 0.10f, 26, 18);
        return M("bike", wheels, spokes, frame, seat, tank, engine, bars, lamp);
    }

    static Vector2[] HeartPts(float s = 1)
    {
        var pts = new List<Vector2>();
        for (int i = 0; i < 96; i++)
        {
            double t = i * Math.PI * 2 / 96;
            double x = 16 * Math.Pow(Math.Sin(t), 3);
            double y = 13 * Math.Cos(t) - 5 * Math.Cos(2 * t) - 2 * Math.Cos(3 * t) - Math.Cos(4 * t);
            pts.Add(new Vector2((float)(x / 17 * s), (float)(y / 17 * s)));
        }
        pts.Reverse();
        return pts.ToArray();
    }
    static Mesh Heart() => M("heart",
        B("heart", Red).Extrude(HeartPts(), 0.55f, V(0, 0.05f)),
        // v5.2 stepped bevel layers front+back (not a flat slab)
        B("heart bevel", C(232, 60, 70)).Extrude(HeartPts(0.90f), 0.14f, V(0, 0.05f, 0.33f)),
        B("heart bevel back", C(190, 35, 48)).Extrude(HeartPts(0.90f), 0.14f, V(0, 0.05f, -0.33f)),
        B("shine", Pink).Sphere(V(-0.38f, 0.42f, 0.42f), 0.16f, 26, 18, V(1, 1.4f, 0.4f)));

    // Premium Earth: high-res UV sphere with the real NASA Blue
    // Marble texture (Assets/earth.jpg; generated continent texture
    // only as missing-asset fallback), Asia/India face at default
    // camera, cloud alpha shell, fresnel atmosphere, small grey
    // crater-textured moon, subtle orbit ring.
    static Mesh Earth()
    {
        var surface = B("earth surface", White).Material(0.0f, 0.42f)
            .Texture(ProcTextures.Earth)
            .UvSphere(V(0, 0), 1.0f, 128, 84, lonCentreDeg: 56f);
        var clouds = B("clouds", White, 200, ds: true).Material(0.0f, 0.9f)
            .Texture(ProcTextures.Clouds)
            .UvSphere(V(0, 0), 1.018f, 72, 48, lonCentreDeg: 20f);
        var atmo = B("atmosphere", C(70, 150, 255), 255, ds: true)
            .Material(0.0f, 0.2f).Fresnel(0.85f)
            .Sphere(V(0, 0), 1.07f, 56, 38);
        var moon = B("moon surface", White).Material(0.0f, 0.85f)
            .Texture(ProcTextures.Moon)
            .UvSphere(V(1.18f, 0.62f, 0.28f), 0.16f, 40, 28, lonCentreDeg: 0f);
        var ring = B("orbit ring", Amber, 120).Material(0.4f, 0.4f)
            .Torus(V(0, 0), 1.26f, 0.010f, 96, 6, rotX: 1.25f, rotZ: 0.3f);
        var mesh = M("earth", surface, clouds, atmo, moon, ring);
        mesh.Source = ProcTextures.Earth.Name == "earth-nasa-blue-marble"
            ? "Earth texture: NASA Blue Marble (public domain)"
            : "Jarvis procedural premium (generated continent texture)";
        return mesh;
    }

    // Black hole: true black event horizon, white-hot photon ring,
    // tilted accretion disc (radial-gradient alpha texture, unlit),
    // lensed disc arc over the top, faint outer glow shell.
    static Mesh BlackHole()
    {
        var horizon = B("event horizon", Black).Material(0.0f, 1.0f)
            .UnlitMat(0f)
            .Sphere(V(0, 0), 0.52f, 72, 48);
        var photon = B("photon ring glow", C(255, 236, 200), 255, ds: true)
            .Material(0.0f, 0.2f).UnlitMat(1.1f)
            .Torus(V(0, 0), 0.56f, 0.035f, 96, 14, rotX: 0.10f, rotZ: -0.10f);
        var disc = B("accretion disc glow", White, 255, ds: true)
            .Material(0.0f, 0.6f).Texture(ProcTextures.Disc).UnlitMat(0.35f)
            .Disc(V(0, 0), 0.58f, 1.55f, 160, 14, rotX: 0.42f, rotZ: -0.10f);
        // gravitational-lensing arc: disc light bent over the horizon
        var lens = B("lensed arc glow", C(255, 190, 110), 190, ds: true)
            .Material(0.0f, 0.4f).UnlitMat(0.8f)
            .Torus(V(0, 0.06f), 0.66f, 0.045f, 96, 12, rotX: 0.18f, arc: MathF.PI);
        var glow = B("outer glow", C(255, 150, 60), 255, ds: true)
            .Material(0.0f, 0.3f).Fresnel(0.55f)
            .Sphere(V(0, 0), 0.78f, 48, 32);
        var mesh = M("black hole", horizon, photon, disc, lens, glow);
        mesh.Source = "Jarvis procedural premium (accretion disc)";
        return mesh;
    }

    static Mesh MoonObj()
    {
        var surface = B("moon surface", White).Material(0.0f, 0.88f)
            .Texture(ProcTextures.Moon)
            .UvSphere(V(0, 0), 1.0f, 96, 64, lonCentreDeg: 0f);
        var glow = B("moon glow", C(190, 205, 230), 255, ds: true)
            .Material(0.0f, 0.3f).Fresnel(0.35f)
            .Sphere(V(0, 0), 1.05f, 48, 32);
        return M("moon", surface, glow);
    }

    static Mesh SunObj()
    {
        var surface = B("sun surface", White).Material(0.0f, 0.7f)
            .Texture(ProcTextures.Sun).UnlitMat(0.65f)
            .UvSphere(V(0, 0), 0.92f, 96, 64, lonCentreDeg: 0f);
        var corona = B("corona glow", C(255, 170, 60), 255, ds: true)
            .Material(0.0f, 0.3f).Fresnel(1.0f)
            .Sphere(V(0, 0), 1.10f, 56, 38);
        var corona2 = B("corona outer glow", C(255, 120, 30), 255, ds: true)
            .Material(0.0f, 0.3f).Fresnel(0.5f)
            .Sphere(V(0, 0), 1.28f, 48, 32);
        return M("sun", surface, corona, corona2);
    }

    static Mesh MarsObj()
    {
        var surface = B("mars surface", White).Material(0.0f, 0.8f)
            .Texture(ProcTextures.Mars)
            .UvSphere(V(0, 0), 1.0f, 96, 64, lonCentreDeg: 0f);
        var atmo = B("mars atmosphere", C(230, 140, 90), 255, ds: true)
            .Material(0.0f, 0.3f).Fresnel(0.4f)
            .Sphere(V(0, 0), 1.05f, 48, 32);
        return M("mars", surface, atmo);
    }

    static Mesh JupiterObj()
    {
        var surface = B("jupiter surface", White).Material(0.0f, 0.65f)
            .Texture(ProcTextures.Jupiter)
            .UvSphere(V(0, 0), 1.0f, 96, 64, lonCentreDeg: 65f);
        var atmo = B("jupiter atmosphere", C(230, 200, 160), 255, ds: true)
            .Material(0.0f, 0.3f).Fresnel(0.35f)
            .Sphere(V(0, 0), 1.05f, 48, 32);
        return M("jupiter", surface, atmo);
    }

    static Mesh SaturnObj()
    {
        var surface = B("saturn surface", White).Material(0.0f, 0.65f)
            .Texture(ProcTextures.Saturn)
            .UvSphere(V(0, 0), 0.72f, 96, 64, lonCentreDeg: 0f);
        var rings = B("saturn rings", White, 255, ds: true)
            .Material(0.1f, 0.55f).Texture(ProcTextures.Rings)
            .Disc(V(0, 0), 0.92f, 1.62f, 160, 12, rotX: 0.38f, rotZ: -0.12f);
        var atmo = B("saturn atmosphere", C(235, 215, 180), 255, ds: true)
            .Material(0.0f, 0.3f).Fresnel(0.3f)
            .Sphere(V(0, 0), 0.76f, 48, 32);
        return M("saturn", surface, rings, atmo);
    }

    // Brain: two noise-displaced hemispheres with centre fissure,
    // cerebellum + stem, wet-look pink material.
    static Mesh BrainObj()
    {
        var cortex = B("brain cortex", C(232, 150, 158)).Material(0.0f, 0.38f)
            .DisplacedSphere(V(0, 0.08f), 0.92f, V(0.86f, 0.78f, 1.05f),
                             amp: 0.055f, freq: 7.5f, seed: 3,
                             seg: 96, rings: 64, fissure: 0.16f);
        var cerebellum = B("cerebellum", C(216, 128, 138)).Material(0.0f, 0.45f)
            .DisplacedSphere(V(0, -0.52f, -0.55f), 0.42f, V(1.15f, 0.62f, 0.8f),
                             amp: 0.04f, freq: 14f, seed: 8, seg: 56, rings: 38);
        var stem = B("brain stem", C(226, 170, 160)).Material(0.0f, 0.5f)
            .Cylinder(V(0, -0.55f, -0.25f), V(0, -1.05f, -0.38f),
                      0.14f, 0.11f, 24);
        var glow = B("brain glow", C(255, 160, 180), 255, ds: true)
            .Material(0.0f, 0.3f).Fresnel(0.30f)
            .Sphere(V(0, 0.05f), 1.02f, 48, 32, V(0.9f, 0.82f, 1.08f));
        return M("brain", cortex, cerebellum, stem, glow);
    }

    static Mesh GalaxyObj()
    {
        var disc = B("galaxy disc", White, 255, ds: true)
            .Material(0.0f, 0.8f).Texture(ProcTextures.Galaxy).UnlitMat(0.5f)
            .Disc(V(0, 0), 0.02f, 1.45f, 128, 16, rotX: 0.55f, rotZ: -0.18f, planarUv: true);
        var core = B("galaxy core glow", C(255, 226, 180))
            .Material(0.0f, 0.4f).UnlitMat(0.9f)
            .Sphere(V(0, 0), 0.20f, 40, 28, V(1, 0.55f, 1));
        return M("galaxy", disc, core);
    }

    static Mesh SolarSystem()
    {
        var sun = B("sun surface", White).Material(0.0f, 0.7f)
            .Texture(ProcTextures.Sun).UnlitMat(0.65f)
            .UvSphere(V(0, 0), 0.42f, 56, 38);
        var corona = B("corona glow", C(255, 170, 60), 255, ds: true)
            .Material(0.0f, 0.3f).Fresnel(0.9f)
            .Sphere(V(0, 0), 0.52f, 40, 28);
        var parts = new List<PartBuilder> { sun, corona };
        var orbits = B("orbit rings", Cyan, 110);
        var planets = new (float r, float size, DecodedTexture tex, float ang)[]
        {
            (0.68f, 0.055f, ProcTextures.Mars, 0.6f),
            (0.88f, 0.085f, ProcTextures.Earth, 2.4f),
            (1.10f, 0.07f, ProcTextures.Mars, 4.2f),
            (1.38f, 0.16f, ProcTextures.Jupiter, 1.5f),
            (1.72f, 0.13f, ProcTextures.Saturn, 5.3f),
        };
        int pi = 0;
        foreach (var (r, size, tex, ang) in planets)
        {
            var ringPts = new Vector3[49];
            for (int k = 0; k < ringPts.Length; k++)
            {
                float aa = k * MathF.Tau / 48;
                ringPts[k] = V(r * MathF.Cos(aa), r * MathF.Sin(aa) * 0.42f,
                               r * MathF.Sin(aa) * 0.91f);
            }
            orbits.Tube(ringPts, 0.006f, 6);
            var pos = V(r * MathF.Cos(ang), r * MathF.Sin(ang) * 0.42f,
                        r * MathF.Sin(ang) * 0.91f);
            parts.Add(B($"planet {++pi} surface", White).Material(0.0f, 0.6f)
                .Texture(tex).UvSphere(pos, size, 36, 24));
        }
        parts.Add(orbits);
        return M("solar system", parts.ToArray());
    }

    static Mesh AsteroidObj()
    {
        var rock = B("asteroid rock", C(128, 116, 104)).Material(0.05f, 0.92f)
            .DisplacedSphere(V(0, 0), 0.95f, V(1.05f, 0.82f, 0.9f),
                             amp: 0.16f, freq: 3.2f, seed: 17,
                             seg: 80, rings: 54);
        return M("asteroid", rock);
    }

    // v3.0 detailed house: framed windows+mullions, roof tile rows,
    // panelled door, porch pillars/steps, gutters, foundation, path.
    static Mesh House()
    {
        var walls = B("walls", Cream).RoundedBox(V(0,-0.22f),V(1.55f,1.05f,1.25f),0.04f);
        var foundation = B("foundation", C(120,118,112)).Box(V(0,-0.80f),V(1.70f,0.16f,1.40f));
        var roofProfile = new[]{new Vector2(-0.98f,0),new Vector2(0.98f,0),new Vector2(0,0.74f)};
        var roof = B("roof tile", DarkRed).Extrude(roofProfile,1.50f,V(0,0.30f));
        var tiles = B("roof tile rows", C(120,34,30));
        for (int i=0;i<6;i++)
        {
            float t=i/6f, y=0.36f+t*0.62f, x=0.88f*(1-t);
            tiles.Box(V(-x/1.0f,y,0),V(0.05f,0.035f,1.52f),rotZ:0.65f);
            tiles.Box(V(x/1.0f,y,0),V(0.05f,0.035f,1.52f),rotZ:-0.65f);
        }
        var ridge = B("ridge", C(100,28,26)).Cylinder(V(0,1.05f,-0.76f),V(0,1.05f,0.76f),0.055f,0.055f,28);
        var gutters = B("gutters metal", Silver);
        foreach (float gx in new[]{-0.97f,0.97f})
            gutters.Cylinder(V(gx,0.30f,-0.76f),V(gx,0.30f,0.76f),0.035f,0.035f,26);
        var door = B("door wood", Brown).RoundedBox(V(-0.34f,-0.45f,0.64f),V(0.38f,0.62f,0.07f),0.03f);
        var doorPanels = B("door panels", C(105,64,34));
        foreach (float py in new[]{-0.30f,-0.58f})
            doorPanels.Box(V(-0.34f,py,0.69f),V(0.26f,0.20f,0.02f));
        var knob = B("knob gold", Gold).Sphere(V(-0.20f,-0.45f,0.70f),0.038f,26, 18);
        var frames = B("window frames", White); var glass = B("windows glass", GlassBlue);
        void Window(Vector3 c, Vector3 size, bool side=false)
        {
            frames.Box(c,size);
            var gs = side ? V(size.X+0.02f,size.Y-0.10f,size.Z-0.10f)
                          : V(size.X-0.10f,size.Y-0.10f,size.Z+0.02f);
            glass.Box(c,gs);
            if (side) { frames.Box(c,V(size.X+0.03f,0.035f,size.Z-0.06f));
                        frames.Box(c,V(size.X+0.03f,size.Y-0.06f,0.035f)); }
            else { frames.Box(c,V(size.X-0.06f,0.035f,size.Z+0.03f));
                   frames.Box(c,V(0.035f,size.Y-0.06f,size.Z+0.03f)); }
        }
        Window(V(0.42f,-0.10f,0.64f),V(0.48f,0.48f,0.07f));
        Window(V(-0.48f,0.08f,0.64f),V(0.36f,0.36f,0.07f));
        Window(V(0.79f,-0.10f,0.05f),V(0.07f,0.48f,0.56f),side:true);
        Window(V(-0.79f,-0.10f,-0.05f),V(0.07f,0.42f,0.48f),side:true);
        Window(V(0.30f,-0.10f,-0.64f),V(0.48f,0.48f,0.07f));
        var chimney = B("chimney brick", C(160,90,80)).RoundedBox(V(0.52f,0.85f,-0.22f),V(0.26f,0.60f,0.26f),0.03f);
        var chimneyCap = B("chimney cap", Dark).Box(V(0.52f,1.17f,-0.22f),V(0.34f,0.07f,0.34f));
        var porch = B("porch", C(210,198,178)).Box(V(-0.34f,0.02f,0.86f),V(0.85f,0.07f,0.55f),rotX:0.18f);
        var pillars = B("porch pillars", White);
        foreach (float px in new[]{-0.68f,0.0f})
            pillars.Cylinder(V(px,-0.78f,1.05f),V(px,-0.02f,1.05f),0.045f,0.045f,28);
        var steps = B("steps", C(150,148,140));
        for (int i=0;i<3;i++)
            steps.Box(V(-0.34f,-0.86f+i*0.09f,1.02f-i*0.13f),V(0.62f,0.09f,0.30f));
        var basePart = B("garden base", DarkGreen).RoundedBox(V(0,-0.95f),V(2.15f,0.14f,1.95f),0.05f);
        var path = B("path", C(175,170,158)).Box(V(-0.34f,-0.87f,1.35f),V(0.42f,0.03f,0.75f));
        var bushes = B("bushes", Green);
        foreach (var bp in new[]{V(0.72f,-0.72f,0.72f),V(-0.85f,-0.74f,0.55f),V(0.85f,-0.74f,-0.5f)})
            bushes.Sphere(bp,0.20f,36, 24,V(1.2f,0.75f,1));
        return M("house", walls, foundation, roof, tiles, ridge, gutters, door,
                 doorPanels, knob, frames, glass, chimney, chimneyCap, porch,
                 pillars, steps, basePart, path, bushes);
    }

    static Mesh Tree()
    {
        var trunk = B("trunk", Brown).Cylinder(V(0, -1.0f), V(0, -0.1f), 0.17f, 0.12f, 26)
            .Cylinder(V(0, -0.35f), V(0.42f, 0.15f, 0.1f), 0.07f, 0.045f, 22)
            .Cylinder(V(0, -0.25f), V(-0.40f, 0.22f, -0.08f), 0.07f, 0.045f, 22);
        var leaves = B("leaves", Green)
            .Sphere(V(0, 0.55f), 0.72f, 30, 21)
            .Sphere(V(0.52f, 0.28f, 0.18f), 0.48f, 30, 21)
            .Sphere(V(-0.50f, 0.34f, -0.12f), 0.50f, 30, 21)
            .Sphere(V(0.05f, 1.02f, -0.05f), 0.48f, 30, 21);
        var dark = B("leaves dark", DarkGreen)
            .Sphere(V(-0.28f, 0.72f, 0.42f), 0.40f, 28, 20)
            .Sphere(V(0.42f, 0.78f, -0.35f), 0.38f, 28, 20);
        var apples = B("apples", Red);
        var rnd = new Random(9);
        for (int i = 0; i < 12; i++)
        {
            float a = rnd.NextSingle() * MathF.Tau, y = 0.15f + rnd.NextSingle() * 0.95f;
            float rr = 0.62f * MathF.Sin(MathF.Acos(Math.Clamp((y - 0.55f) / 0.72f, -1, 1))) + 0.08f;
            apples.Sphere(V(rr * MathF.Cos(a), y, rr * MathF.Sin(a)), 0.065f, 10, 8);
        }
        return M("tree", trunk, leaves, dark, apples);
    }

    static Mesh Phone() => M("phone",
        B("body", Dark).RoundedBox(V(0, 0), V(0.78f, 1.6f, 0.10f), 0.045f),
        B("screen", Cyan).RoundedBox(V(0, 0.02f, 0.06f), V(0.68f, 1.42f, 0.03f), 0.03f),
        B("back cameras", Black).RoundedBox(V(-0.20f, 0.55f, -0.065f), V(0.30f, 0.34f, 0.03f), 0.04f),
        B("side buttons metal", Silver).Box(V(0.40f, 0.35f), V(0.025f, 0.28f, 0.05f))
            .Box(V(0.40f, 0.02f), V(0.025f, 0.16f, 0.05f)),
        B("camera", Black).Sphere(V(0, 0.68f, 0.085f), 0.035f, 22, 16),
        B("bar", White).Box(V(0, -0.62f, 0.085f), V(0.30f, 0.035f, 0.02f)),
        B("icon", Orange).Sphere(V(0, 0.25f, 0.085f), 0.13f, 28, 20, V(1, 1, 0.35f)));

    static Mesh Laptop() => M("laptop",
        B("base", Silver).RoundedBox(V(0, -0.55f, 0.12f), V(1.7f, 0.09f, 1.15f), 0.04f),
        B("keys", Dark).Box(V(0, -0.50f, 0.02f), V(1.45f, 0.03f, 0.62f)),
        B("pad", C(160, 165, 175)).Box(V(0, -0.50f, 0.48f), V(0.55f, 0.03f, 0.34f)),
        B("lid", Dark).RoundedBox(V(0, 0.12f, -0.52f), V(1.7f, 1.25f, 0.08f), 0.035f, rotX: -0.22f),
        B("screen", Cyan).RoundedBox(V(0, 0.14f, -0.46f), V(1.52f, 1.08f, 0.03f), 0.02f, rotX: -0.22f),
        B("hinge metal", Dark).Cylinder(V(-0.7f, -0.50f, -0.42f), V(0.7f, -0.50f, -0.42f), 0.045f, 0.045f, 24),
        B("logo", Orange).Sphere(V(0, 0.18f, -0.42f), 0.14f, 28, 20, V(1, 1, 0.3f)));

    static Mesh Chair()
    {
        var seat = B("seat", Brown).RoundedBox(V(0, -0.05f, 0.05f), V(0.95f, 0.12f, 0.9f), 0.04f);
        var back = B("back", Brown).RoundedBox(V(0, 0.55f, -0.42f), V(0.95f, 1.05f, 0.11f), 0.04f, rotX: 0.10f);
        var cushion = B("cushion", Orange).RoundedBox(V(0, 0.05f, 0.08f), V(0.82f, 0.10f, 0.76f), 0.04f);
        var legs = B("legs", Dark);
        foreach (float lx in new[] { -0.4f, 0.4f })
            foreach (float lz in new[] { -0.32f, 0.42f })
                legs.Cylinder(V(lx, -0.95f, lz), V(lx, -0.1f, lz), 0.05f, 0.05f, 22);
        return M("chair", seat, back, cushion, legs);
    }

    static Mesh Table()
    {
        var top = B("top", Brown).RoundedBox(V(0, 0.42f), V(1.9f, 0.12f, 1.1f), 0.04f);
        var legs = B("legs", Dark);
        foreach (float lx in new[] { -0.82f, 0.82f })
            foreach (float lz in new[] { -0.42f, 0.42f })
                legs.Cylinder(V(lx, -0.85f, lz), V(lx, 0.38f, lz), 0.06f, 0.06f, 22);
        var shelf = B("shelf", C(105, 66, 38)).Box(V(0, -0.45f), V(1.65f, 0.07f, 0.9f));
        var book = B("book", Blue).Box(V(-0.45f, 0.56f, 0.1f), V(0.5f, 0.09f, 0.36f), rotY: 0.3f);
        var mug = B("mug", Red).Cylinder(V(0.5f, 0.48f, -0.15f), V(0.5f, 0.72f, -0.15f), 0.11f, 0.095f, 28);
        return M("table", top, legs, shelf, book, mug);
    }

    static Mesh Cup() => M("cup",
        B("cup", White).Lathe(new[] { (0.02f,-0.55f), (0.34f,-0.55f), (0.42f,-0.2f), (0.46f,0.35f), (0.44f,0.42f), (0.38f,0.42f), (0.36f,0.1f) }, V(0, 0)),
        B("coffee", Brown).Cylinder(V(0, 0.34f), V(0, 0.38f), 0.38f, 0.38f, 34),
        B("handle", White).Torus(V(0.58f, -0.02f), 0.27f, 0.055f, 24, 10),
        B("saucer", Silver).Lathe(new[] { (0.02f,-0.68f), (0.55f,-0.66f), (0.72f,-0.56f), (0.74f,-0.52f), (0.5f,-0.58f) }, V(0, 0)),
        B("band", Orange).Cylinder(V(0, -0.12f), V(0, 0.08f), 0.445f, 0.455f, 36, caps: false));

    static Mesh Key() => M("key",
        B("ring", Gold).Torus(V(-0.72f, 0.25f), 0.42f, 0.10f, 30, 12),
        B("shaft", Gold).Cylinder(V(-0.35f, 0.25f), V(1.05f, 0.25f), 0.10f, 0.10f, 28),
        B("collar", C(205, 150, 40)).Cylinder(V(-0.28f, 0.25f), V(-0.10f, 0.25f), 0.16f, 0.16f, 28),
        B("teeth", Gold).Box(V(0.78f, -0.02f), V(0.14f, 0.42f, 0.12f))
            .Box(V(1.02f, 0.05f), V(0.14f, 0.28f, 0.12f)));

    static Vector2[] ShieldPts(float s)
    {
        var pts = new List<Vector2> { new(-0.62f * s, 0.75f * s), new(0.62f * s, 0.75f * s), new(0.62f * s, 0.05f * s) };
        for (int i = 1; i <= 10; i++)
        {
            float t = i / 10f;
            pts.Add(new Vector2(0.62f * s * MathF.Cos(t * MathF.PI / 2), (0.05f - 0.95f * MathF.Sin(t * MathF.PI / 2)) * s));
        }
        for (int i = 9; i >= 0; i--)
        {
            float t = i / 10f;
            pts.Add(new Vector2(-0.62f * s * MathF.Cos(t * MathF.PI / 2), (0.05f - 0.95f * MathF.Sin(t * MathF.PI / 2)) * s));
        }
        return pts.ToArray();
    }
    static Vector2[] StarPts(float s)
    {
        var pts = new List<Vector2>();
        for (int i = 0; i < 10; i++)
        {
            float a = MathF.PI / 2 + i * MathF.PI / 5;
            float r = (i % 2 == 0 ? 1f : 0.45f) * s;
            pts.Add(new Vector2(r * MathF.Cos(a), r * MathF.Sin(a)));
        }
        return pts.ToArray();
    }
    static Mesh Shield() => M("shield",
        B("shield", DeepBlue).Extrude(ShieldPts(1.15f), 0.22f, V(0, 0.05f)),
        B("rim silver", Silver).Extrude(ShieldPts(1.04f), 0.28f, V(0, 0.06f)),
        B("inner", Blue).Extrude(ShieldPts(0.95f), 0.32f, V(0, 0.08f)),
        B("star", Gold).Extrude(StarPts(0.42f), 0.40f, V(0, 0.18f)),
        B("boss gold", Gold).Sphere(V(0, 0.18f, 0.22f), 0.13f, 28, 20, V(1, 1, 0.55f)));
    static Mesh Star() => M("star",
        B("star", Gold).Extrude(StarPts(1.05f), 0.34f, V(0, 0)),
        B("core", Amber).Sphere(V(0, 0, 0.2f), 0.16f, 26, 18));

    static Mesh Clock()
    {
        var rim = B("rim", Orange).Torus(V(0, 0), 0.92f, 0.10f, 40, 12);
        var face = B("face", White).Cylinder(V(0, 0, -0.07f), V(0, 0, 0.07f), 0.90f, 0.90f, 40);
        var ticks = B("ticks", Dark);
        for (int i = 0; i < 12; i++)
        {
            float a = i * MathF.Tau / 12;
            ticks.Box(V(0.74f * MathF.Sin(a), 0.74f * MathF.Cos(a), 0.09f),
                      V(0.045f, i % 3 == 0 ? 0.16f : 0.10f, 0.03f), rotZ: -a);
        }
        var hands = B("hands", Dark)
            .Box(V(0.16f, 0.20f, 0.11f), V(0.07f, 0.55f, 0.035f), rotZ: -0.65f)   // hour ~2
            .Box(V(-0.20f, 0.28f, 0.12f), V(0.05f, 0.78f, 0.035f), rotZ: 0.55f); // minute
        var pin = B("pin", Red).Sphere(V(0, 0, 0.14f), 0.07f, 24, 17);
        return M("clock", rim, face, ticks, hands, pin);
    }

    static Mesh MusicNote() => M("music note",
        B("head", Purple).Sphere(V(-0.35f, -0.62f), 0.34f, 32, 22, V(1.25f, 0.85f, 0.7f)),
        B("stem", Purple).Cylinder(V(0.02f, -0.62f), V(0.02f, 0.85f), 0.07f, 0.07f, 24),
        B("flag", Pink).Extrude(new[]
        {
            new Vector2(0, 0.85f), new Vector2(0.55f, 0.68f), new Vector2(0.58f, 0.30f),
            new Vector2(0.30f, 0.48f), new Vector2(0, 0.45f),
        }, 0.14f, V(0.02f, 0)),
        B("ring", Amber, 170).Torus(V(-0.1f, 0), 1.05f, 0.02f, 44, 6, rotX: 1.2f, rotZ: 0.25f));

    static Mesh Sword() => M("sword",
        B("blade", Silver).Extrude(new[]
        {
            new Vector2(-0.11f, -0.25f), new Vector2(0.11f, -0.25f), new Vector2(0.09f, 0.85f),
            new Vector2(0, 1.25f), new Vector2(-0.09f, 0.85f),
        }, 0.07f, V(0, 0)),
        B("edge", Cyan).Box(V(0, 0.35f, 0.05f), V(0.035f, 1.25f, 0.03f)),
        B("guard", Gold).Box(V(0, -0.32f), V(0.78f, 0.11f, 0.16f)),
        B("grip", Brown).Cylinder(V(0, -0.95f), V(0, -0.38f), 0.085f, 0.085f, 26),
        B("pommel", Gold).Sphere(V(0, -1.05f), 0.14f, 28, 20));

    // v3.0 detailed robot: rounded shell, visor, joint spheres,
    // articulated arms/fingers, chest panel, vents, backpack, toe feet.
    static Mesh Robot()
    {
        var head = B("head paint", Silver).RoundedBox(V(0,0.74f),V(0.80f,0.64f,0.64f),0.14f);
        var visor = B("visor glass", Dark).RoundedBox(V(0,0.76f,0.30f),V(0.64f,0.40f,0.10f),0.05f);
        var eyes = B("eyes led", Cyan).Sphere(V(-0.16f,0.84f,0.36f),0.075f,32, 22)
            .Sphere(V(0.16f,0.84f,0.36f),0.075f,32, 22);
        var mouth = B("mouth led", Cyan);
        for (int i=0;i<4;i++) mouth.Box(V(-0.12f+i*0.08f,0.64f,0.36f),V(0.045f,0.03f,0.02f));
        var antenna = B("antenna metal", Dark).Cylinder(V(0,1.06f),V(0,1.34f),0.028f,0.028f,24);
        var bulb = B("bulb led", Red).Sphere(V(0,1.40f),0.09f,32, 22);
        var ears = B("ear discs", Orange);
        foreach (float ex in new[]{-0.44f,0.44f})
        {
            ears.Cylinder(V(ex-0.06f*Math.Sign(ex),0.74f),V(ex+0.06f*Math.Sign(ex),0.74f),0.14f,0.14f,36);
            ears.Sphere(V(ex+0.07f*Math.Sign(ex),0.74f),0.055f,16,12);
        }
        var neck = B("neck metal", Dark).Cylinder(V(0,0.34f),V(0,0.48f),0.16f,0.16f,36);
        var body = B("body paint", Blue).RoundedBox(V(0,-0.06f),V(0.94f,0.86f,0.64f),0.16f);
        var chestPanel = B("chest panel", DeepBlue).RoundedBox(V(0,0.02f,0.31f),V(0.62f,0.58f,0.08f),0.05f);
        var chest = B("chest light led", Amber).Sphere(V(0,0.14f,0.37f),0.16f,36, 24,V(1,1,0.45f));
        var buttons = B("buttons led", Cyan);
        foreach (float bx in new[]{-0.18f,0f,0.18f})
            buttons.Sphere(V(bx,-0.16f,0.36f),0.045f,28, 20);
        var vents = B("vents", Dark);
        for (int i=0;i<4;i++) vents.Box(V(0,-0.30f-i*0.055f,0.33f),V(0.44f,0.025f,0.03f));
        var backpack = B("backpack", Dark).RoundedBox(V(0,-0.02f,-0.42f),V(0.66f,0.72f,0.24f),0.08f);
        var packLights = B("pack lights led", Green);
        foreach (float py in new[]{0.16f,0f,-0.16f})
            packLights.Sphere(V(0.20f,py,-0.55f),0.04f,26, 18);
        var arms = B("arms paint", Silver); var joints = B("joints metal", Dark);
        var hands = B("hands", Dark);
        foreach (float sx in new[]{-1f,1f})
        {
            joints.Sphere(V(sx*0.52f,0.26f),0.17f,36, 24);
            arms.Tube(new[]{V(sx*0.52f,0.26f),V(sx*0.72f,-0.08f)},0.115f);
            joints.Sphere(V(sx*0.72f,-0.08f),0.13f,34, 23);
            arms.Tube(new[]{V(sx*0.72f,-0.08f),V(sx*0.80f,-0.42f)},0.10f);
            hands.Sphere(V(sx*0.81f,-0.50f),0.13f,32, 22,V(1,1.15f,1));
            for (int f=0;f<3;f++)
                hands.Tube(new[]{V(sx*0.81f+(f-1)*0.07f,-0.60f,0.03f),
                                 V(sx*0.81f+(f-1)*0.09f,-0.74f,0.06f)},0.028f);
        }
        var hips = B("hips", Dark).RoundedBox(V(0,-0.54f),V(0.70f,0.20f,0.52f),0.07f);
        var legs = B("legs paint", Silver); var feet = B("feet", Dark);
        foreach (float sx in new[]{-0.26f,0.26f})
        {
            joints.Sphere(V(sx,-0.62f),0.14f,34, 23);
            legs.Tube(new[]{V(sx,-0.62f),V(sx,-0.88f)},0.115f);
            feet.RoundedBox(V(sx,-0.98f,0.10f),V(0.36f,0.13f,0.56f),0.05f);
            feet.RoundedBox(V(sx,-0.96f,0.40f),V(0.34f,0.10f,0.16f),0.04f);
        }
        return M("robot", head, visor, eyes, mouth, antenna, bulb, ears, neck,
                 body, chestPanel, chest, buttons, vents, backpack, packLights,
                 arms, joints, hands, hips, legs, feet);
    }

    // v5.8.1 Iron Man-STYLE armor (honest procedural fallback:
    // the exact Marvel model is not legally free, so Jarvis first
    // searches the free CC0 catalogs online and only shows this
    // red/gold armored hero, labelled "Iron Man-style armor",
    // when nothing usable is found). Heroic proportions, gold
    // faceplate, glowing eyes + arc reactor, shoulder pads,
    // segmented arms/legs, repulsor palms, boots.
    static Mesh Armor()
    {
        var red = C(178, 24, 20); var redDark = C(128, 16, 20);
        var goldC = C(232, 170, 62); var goldDark = C(196, 138, 44);
        var joint = C(52, 54, 62); var glowC = C(190, 240, 255);
        // helmet: red shell + gold faceplate + glowing eye slits
        var helmet = B("helmet red armor metal", red)
            .Sphere(V(0, 0.94f, -0.02f), 0.205f, 20, 12, V(0.88f, 1.12f, 0.96f));
        helmet.Box(V(0, 0.80f, -0.10f), V(0.30f, 0.20f, 0.24f));
        var face = B("faceplate gold armor", goldC)
            .Sphere(V(0, 0.92f, 0.085f), 0.175f, 20, 12, V(0.80f, 1.08f, 0.62f));
        face.Box(V(0, 0.76f, 0.13f), V(0.20f, 0.14f, 0.10f), rotX: 0.15f);
        var eyes = B("eyes led glow", glowC);
        foreach (float sx in new[] { -1f, 1f })
            eyes.Box(V(sx * 0.072f, 0.985f, 0.205f), V(0.085f, 0.022f, 0.02f),
                     rotZ: sx * -0.18f);
        var mouth = B("mouth slit metal", joint)
            .Box(V(0, 0.795f, 0.205f), V(0.11f, 0.018f, 0.02f));
        var ears = B("helmet ear discs gold", goldDark);
        foreach (float sx in new[] { -1f, 1f })
            ears.Cylinder(V(sx * 0.16f, 0.92f), V(sx * 0.205f, 0.92f),
                          0.055f, 0.055f, 20);
        var neck = B("neck joint metal", joint)
            .Cylinder(V(0, 0.66f), V(0, 0.78f), 0.095f, 0.105f, 20);
        // torso: broad red chest, gold pec trim, arc reactor
        var chest = B("chest red armor metal", red)
            .RoundedBox(V(0, 0.44f), V(0.74f, 0.52f, 0.40f), 0.10f);
        chest.RoundedBox(V(0, 0.60f, 0.10f), V(0.80f, 0.26f, 0.34f), 0.09f);
        var pecs = B("pec plates gold armor", goldC);
        foreach (float sx in new[] { -1f, 1f })
            pecs.RoundedBox(V(sx * 0.20f, 0.52f, 0.20f),
                            V(0.32f, 0.24f, 0.10f), 0.04f, rotZ: sx * 0.10f);
        var reactorRing = B("arc reactor ring gold", goldC)
            .Torus(V(0, 0.46f, 0.26f), 0.085f, 0.022f, 28, 10);
        var reactor = B("arc reactor chest glow led", glowC)
            .Sphere(V(0, 0.46f, 0.255f), 0.072f, 22, 14, V(1, 1, 0.45f));
        var abdomen = B("abdomen gold armor", goldDark);
        for (int i = 0; i < 3; i++)
            abdomen.RoundedBox(V(0, 0.14f - i * 0.105f, 0.02f),
                               V(0.46f - i * 0.03f, 0.09f, 0.30f), 0.035f);
        var pelvis = B("pelvis red armor metal", redDark)
            .RoundedBox(V(0, -0.22f), V(0.52f, 0.24f, 0.34f), 0.07f);
        var belt = B("belt gold armor", goldC)
            .Box(V(0, -0.115f, 0.10f), V(0.50f, 0.055f, 0.26f));
        var back = B("back plate red armor metal", redDark)
            .RoundedBox(V(0, 0.42f, -0.24f), V(0.58f, 0.52f, 0.14f), 0.06f);
        // arms: big shoulder pads, red upper/forearm, gold joints,
        // red gauntlet hands with glowing repulsor palms
        var shoulders = B("shoulder pads red armor metal", red);
        var armRed = B("arms red armor metal", red);
        var armGold = B("arm joints gold armor", goldC);
        var hands = B("gauntlets red armor metal", redDark);
        var repulsors = B("repulsor palm glow led", glowC);
        foreach (float sx in new[] { -1f, 1f })
        {
            shoulders.Sphere(V(sx * 0.50f, 0.62f), 0.20f, 24, 16,
                             V(1.05f, 0.92f, 1.05f));
            shoulders.Torus(V(sx * 0.50f, 0.50f), 0.155f, 0.028f, 24, 10,
                            rotX: MathF.PI / 2);
            armRed.Tube(new[] { V(sx * 0.54f, 0.54f), V(sx * 0.63f, 0.22f) }, 0.125f);
            armGold.Sphere(V(sx * 0.64f, 0.18f), 0.105f, 20, 14);
            armRed.Tube(new[] { V(sx * 0.64f, 0.16f), V(sx * 0.68f, -0.16f) }, 0.135f);
            armGold.Torus(V(sx * 0.68f, -0.20f), 0.115f, 0.026f, 22, 10,
                          rotX: MathF.PI / 2);
            hands.RoundedBox(V(sx * 0.69f, -0.34f, 0.02f),
                             V(0.17f, 0.24f, 0.19f), 0.05f);
            repulsors.Sphere(V(sx * 0.69f, -0.36f, 0.125f), 0.052f,
                             20, 12, V(1, 1, 0.45f));
            for (int f = 0; f < 4; f++)
                hands.Tube(new[] { V(sx * 0.69f + (f - 1.5f) * 0.04f, -0.46f, 0.03f),
                                   V(sx * 0.69f + (f - 1.5f) * 0.045f, -0.57f, 0.05f) },
                           0.021f);
        }
        // legs: red thighs, gold knees, red/gold shins, red boots
        var legRed = B("legs red armor metal", red);
        var legGold = B("knee calf gold armor", goldC);
        var boots = B("boots red armor metal", redDark);
        var legJoint = B("hip joint metal", joint);
        foreach (float sx in new[] { -1f, 1f })
        {
            legJoint.Sphere(V(sx * 0.20f, -0.32f), 0.13f, 20, 14);
            legRed.Tube(new[] { V(sx * 0.21f, -0.34f), V(sx * 0.23f, -0.66f) }, 0.145f);
            legGold.Sphere(V(sx * 0.23f, -0.70f, 0.05f), 0.115f, 20, 14,
                           V(1, 1, 0.85f));
            legRed.Tube(new[] { V(sx * 0.23f, -0.72f), V(sx * 0.24f, -1.02f) }, 0.125f);
            legGold.Box(V(sx * 0.24f, -0.90f, 0.11f), V(0.15f, 0.30f, 0.07f));
            boots.RoundedBox(V(sx * 0.24f, -1.10f, 0.07f),
                             V(0.22f, 0.13f, 0.42f), 0.045f);
            boots.RoundedBox(V(sx * 0.24f, -1.12f, 0.28f),
                             V(0.20f, 0.09f, 0.16f), 0.035f);
        }
        // dark panel seams on chest/thighs (manufactured look)
        var seams = B("panel seams metal", joint);
        seams.Box(V(0, 0.30f, 0.215f), V(0.56f, 0.018f, 0.02f));
        foreach (float sx in new[] { -1f, 1f })
        {
            seams.Box(V(sx * 0.23f, -0.52f, 0.145f), V(0.16f, 0.018f, 0.02f));
            seams.Box(V(sx * 0.20f, 0.66f, 0.24f), V(0.24f, 0.018f, 0.02f),
                      rotZ: sx * 0.35f);
        }
        return M("Iron Man-style armor", helmet, face, eyes, mouth, ears,
                 neck, chest, pecs, reactorRing, reactor, abdomen, pelvis,
                 belt, back, shoulders, armRed, armGold, hands, repulsors,
                 legRed, legGold, boots, legJoint, seams);
    }

    static Mesh TajMahal()
    {
        var marble = Cream; var shade = C(215, 200, 178);
        var platform = B("platform", shade).Box(V(0, -0.88f), V(2.2f, 0.22f, 1.5f));
        var hall = B("hall", marble).Box(V(0, -0.38f), V(1.25f, 0.85f, 1.05f));
        var arch = B("arch", Dark).Box(V(0, -0.48f, 0.54f), V(0.42f, 0.68f, 0.05f))
            .Box(V(-0.45f, -0.48f, 0.54f), V(0.24f, 0.5f, 0.05f))
            .Box(V(0.45f, -0.48f, 0.54f), V(0.24f, 0.5f, 0.05f));
        var dome = B("dome", White).Sphere(V(0, 0.28f), 0.52f, 38, 26, V(1, 1.25f, 1))
            .Cylinder(V(0, 0.02f), V(0, 0.22f), 0.50f, 0.46f, 38);
        var finial = B("finial", Gold).Cone(V(0, 0.88f), V(0, 1.22f), 0.07f, 24)
            .Sphere(V(0, 0.92f), 0.07f, 24, 17);
        var sideDomes = B("side domes", White)
            .Sphere(V(-0.72f, 0.02f), 0.27f, 30, 21, V(1, 1.2f, 1))
            .Sphere(V(0.72f, 0.02f), 0.27f, 30, 21, V(1, 1.2f, 1));
        var minarets = B("minarets", marble);
        var minTops = B("minaret tops", White);
        foreach (float mx in new[] { -1.0f, 1.0f })
            foreach (float mz in new[] { -0.58f, 0.58f })
            {
                minarets.Cylinder(V(mx, -0.78f, mz), V(mx, 0.55f, mz), 0.10f, 0.085f, 26);
                minTops.Sphere(V(mx, 0.62f, mz), 0.15f, 26, 18, V(1, 1.25f, 1));
                minTops.Cone(V(mx, 0.78f, mz), V(mx, 0.95f, mz), 0.045f, 22);
            }
        return M("taj mahal", platform, hall, arch, dome, finial, sideDomes, minarets, minTops);
    }

    static Mesh Dna()
    {
        var strandA = B("strand a", Cyan); var strandB = B("strand b", Orange);
        var rungs = B("rungs", Purple);
        const int n = 30;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)(n - 1);
            float y = -1.05f + t * 2.1f, a = t * MathF.Tau * 2.2f;
            var pa = V(0.45f * MathF.Cos(a), y, 0.45f * MathF.Sin(a));
            var pb = V(-0.45f * MathF.Cos(a), y, -0.45f * MathF.Sin(a));
            strandA.Sphere(pa, 0.105f, 20, 14);
            strandB.Sphere(pb, 0.105f, 20, 14);
            if (i % 2 == 0) rungs.Cylinder(pa, pb, 0.035f, 0.035f, 20, caps: false);
        }
        return M("dna", strandA, strandB, rungs);
    }

    static Mesh Cube() => M("cube",
        B("cube", Blue).Box(V(0, 0), V(1.35f, 1.35f, 1.35f), rotY: 0.5f, rotX: 0.25f),
        B("core", Amber).Sphere(V(0, 0), 0.30f, 30, 21));
    static Mesh SphereObj() => M("sphere",
        B("sphere", Purple).Sphere(V(0, 0), 1.0f, 36, 25),
        B("ring", Amber, 180).Torus(V(0, 0), 1.3f, 0.03f, 48, 8, rotX: 1.35f, rotZ: 0.3f));
    static Mesh TorusObj() => M("torus",
        B("torus", Cyan).Torus(V(0, 0), 0.85f, 0.34f, 40, 20, rotX: 0.5f),
        B("core", Orange).Sphere(V(0, 0), 0.22f, 28, 20));


    // ---- v2.7 new objects ----
    static Mesh Train()
    {
        var body = B("body", DeepBlue).RoundedBox(V(0, 0.05f), V(2.2f, 0.75f, 0.8f), 0.10f);
        var stripe = B("stripe", Cyan).Box(V(0, -0.12f, 0.41f), V(2.2f, 0.14f, 0.02f))
            .Box(V(0, -0.12f, -0.41f), V(2.2f, 0.14f, 0.02f));
        var wins = B("windows", GlassBlue);
        for (int i = 0; i < 6; i++)
            wins.Box(V(-0.88f + i * 0.35f, 0.22f, 0.41f), V(0.24f, 0.28f, 0.02f))
                .Box(V(-0.88f + i * 0.35f, 0.22f, -0.41f), V(0.24f, 0.28f, 0.02f));
        var nose = B("nose", Silver).Box(V(1.22f, -0.02f), V(0.28f, 0.6f, 0.78f), rotZ: -0.25f);
        var light = B("light", Amber).Sphere(V(1.38f, 0.05f, 0.22f), 0.07f, 24, 17)
            .Sphere(V(1.38f, 0.05f, -0.22f), 0.07f, 24, 17);
        var wheels = B("wheels", Black); var hubs = B("hubs", Silver);
        foreach (float wx in new[] { -0.85f, -0.45f, 0.55f, 0.95f })
            foreach (float wz in new[] { -0.42f, 0.42f })
            { wheels.Torus(V(wx, -0.52f, wz), 0.14f, 0.055f, 14, 8);
              hubs.Cylinder(V(wx, -0.52f, wz - 0.04f), V(wx, -0.52f, wz + 0.04f), 0.08f, 0.08f, 24); }
        var roof = B("roof", Dark).Box(V(0, 0.48f), V(2.0f, 0.12f, 0.7f));
        var pant = B("pantograph", Silver).Tube(new[]{V(-0.3f,0.54f),V(0,0.85f),V(0.3f,0.54f)}, 0.03f);
        var rails = B("rails metal", Silver)
            .Box(V(0, -0.72f, 0.42f), V(2.9f, 0.045f, 0.07f))
            .Box(V(0, -0.72f, -0.42f), V(2.9f, 0.045f, 0.07f));
        var sleepers = B("sleepers wood", Brown);
        for (int i = 0; i < 9; i++)
            sleepers.Box(V(-1.3f + i * 0.325f, -0.78f), V(0.16f, 0.05f, 1.15f));
        return M("train", body, stripe, wins, nose, light, wheels, hubs, roof, pant,
                 rails, sleepers);
    }
    static Mesh Ship()
    {
        var hullPts = new[]{new Vector2(-1.15f,0.15f),new Vector2(1.25f,0.15f),new Vector2(0.85f,-0.45f),new Vector2(-0.85f,-0.45f)};
        var hull = B("hull", DarkRed).Extrude(hullPts, 0.75f, V(0,0));
        var deck = B("deck", Cream).RoundedBox(V(-0.1f, 0.42f), V(1.5f, 0.5f, 0.62f), 0.05f);
        var bridge = B("bridge", White).RoundedBox(V(0.35f, 0.82f), V(0.7f, 0.35f, 0.66f), 0.05f);
        var wake = B("wake water", Cyan, 150, ds: true)
            .Box(V(-0.2f, -0.52f), V(2.9f, 0.035f, 1.25f));
        var glass = B("glass", GlassBlue).Box(V(0.72f, 0.85f), V(0.04f, 0.22f, 0.55f));
        var funnels = B("funnels", Dark).Cylinder(V(-0.45f,0.65f),V(-0.45f,1.05f),0.13f,0.15f,28)
            .Cylinder(V(-0.05f,0.65f),V(-0.05f,1.05f),0.13f,0.15f,28);
        var bands = B("bands", Red).Cylinder(V(-0.45f,0.95f),V(-0.45f,1.06f),0.155f,0.155f,28)
            .Cylinder(V(-0.05f,0.95f),V(-0.05f,1.06f),0.155f,0.155f,28);
        var ports = B("portholes", Amber);
        for (int i=0;i<7;i++) ports.Sphere(V(-0.9f+i*0.3f,-0.05f,0.39f),0.05f,22, 16);
        var mast = B("mast", Silver).Cylinder(V(0.85f,0.15f),V(0.85f,1.1f),0.03f,0.03f,20);
        var flag = B("flag", Cyan).Box(V(0.98f,1.0f),V(0.28f,0.16f,0.02f));
        return M("ship", hull, deck, bridge, glass, funnels, bands, ports, mast, flag, wake);
    }
    static Mesh Helicopter()
    {
        var body = B("body", Orange).Sphere(V(0,0), 0.55f, 34, 23, V(1.45f,0.85f,0.85f));
        var glass = B("glass", GlassBlue).Sphere(V(0.45f,0.08f), 0.42f, 32, 21, V(1.0f,0.8f,0.82f));
        var tail = B("tail", Dark).Cylinder(V(-1.45f,0.18f), V(-0.55f,0.08f), 0.09f, 0.16f, 26);
        var fin = B("fin", Red).Box(V(-1.5f,0.38f), V(0.08f,0.5f,0.05f), rotZ:0.2f);
        var tailRotor = B("tail rotor", Silver).Box(V(-1.52f,0.35f,0.08f), V(0.05f,0.55f,0.03f))
            .Box(V(-1.52f,0.35f,0.08f), V(0.5f,0.05f,0.03f));
        var mast = B("mast", Dark).Cylinder(V(0,0.42f),V(0,0.68f),0.06f,0.06f,22);
        var rotor = B("rotor", Dark).Box(V(0,0.72f),V(2.6f,0.035f,0.16f),rotY:0.4f)
            .Box(V(0,0.72f),V(0.16f,0.035f,2.6f),rotY:0.4f);
        var skids = B("skids", Silver).Cylinder(V(-0.65f,-0.72f,0.38f),V(0.75f,-0.72f,0.38f),0.035f,0.035f,20)
            .Cylinder(V(-0.65f,-0.72f,-0.38f),V(0.75f,-0.72f,-0.38f),0.035f,0.035f,20)
            .Cylinder(V(-0.4f,-0.72f,0.38f),V(-0.3f,-0.42f,0.25f),0.03f,0.03f,20)
            .Cylinder(V(0.5f,-0.72f,0.38f),V(0.4f,-0.42f,0.25f),0.03f,0.03f,20)
            .Cylinder(V(-0.4f,-0.72f,-0.38f),V(-0.3f,-0.42f,-0.25f),0.03f,0.03f,20)
            .Cylinder(V(0.5f,-0.72f,-0.38f),V(0.4f,-0.42f,-0.25f),0.03f,0.03f,20);
        return M("helicopter", body, glass, tail, fin, tailRotor, mast, rotor, skids);
    }
    static Mesh Bus()
    {
        var body = B("body", Gold).RoundedBox(V(0,0.05f),V(2.3f,0.95f,0.85f),0.12f);
        var wins = B("windows", GlassBlue);
        for (int i=0;i<6;i++) wins.Box(V(-0.92f+i*0.37f,0.30f,0.44f),V(0.28f,0.34f,0.02f))
            .Box(V(-0.92f+i*0.37f,0.30f,-0.44f),V(0.28f,0.34f,0.02f));
        var shield = B("windshield", GlassBlue).Box(V(1.16f,0.28f),V(0.03f,0.4f,0.7f));
        var stripe = B("stripe", Dark).Box(V(0,-0.28f,0.44f),V(2.3f,0.12f,0.02f));
        var wheels = B("wheels", Black); var hubs = B("hubs", Silver);
        foreach (float wx in new[]{-0.8f,0.8f}) foreach (float wz in new[]{-0.44f,0.44f})
        { wheels.Torus(V(wx,-0.55f,wz),0.17f,0.07f,16,8);
          hubs.Cylinder(V(wx,-0.55f,wz-0.05f),V(wx,-0.55f,wz+0.05f),0.1f,0.1f,26); }
        var lights = B("lights", Amber).Sphere(V(1.16f,-0.18f,0.28f),0.07f,24, 17)
            .Sphere(V(1.16f,-0.18f,-0.28f),0.07f,24, 17);
        return M("bus", body, wins, shield, stripe, wheels, hubs, lights);
    }
    static Mesh Truck()
    {
        var cab = B("cab", Blue).RoundedBox(V(0.85f,0.02f),V(0.75f,0.85f,0.85f),0.10f);
        var glass = B("glass", GlassBlue).Box(V(1.24f,0.22f),V(0.03f,0.38f,0.68f))
            .Box(V(0.9f,0.22f,0.44f),V(0.55f,0.36f,0.02f));
        var cargo = B("cargo", White).RoundedBox(V(-0.55f,0.18f),V(1.85f,1.15f,0.95f),0.06f);
        var logo = B("logo", Orange).Sphere(V(-0.55f,0.25f,0.49f),0.28f,30, 20,V(1,1,0.25f));
        var wheels = B("wheels", Black); var hubs = B("hubs", Silver);
        foreach (float wx in new[]{-1.05f,-0.65f,0.85f}) foreach (float wz in new[]{-0.46f,0.46f})
        { wheels.Torus(V(wx,-0.62f,wz),0.18f,0.075f,16,8);
          hubs.Cylinder(V(wx,-0.62f,wz-0.05f),V(wx,-0.62f,wz+0.05f),0.1f,0.1f,26); }
        var lights = B("lights", Amber).Sphere(V(1.24f,-0.25f,0.3f),0.07f,24, 17)
            .Sphere(V(1.24f,-0.25f,-0.3f),0.07f,24, 17);
        return M("truck", cab, glass, cargo, logo, wheels, hubs, lights);
    }
    static Mesh CameraObj() => M("camera",
        B("body", Dark).RoundedBox(V(0,0),V(1.5f,0.95f,0.55f),0.09f),
        B("grip", Black).RoundedBox(V(0.72f,-0.05f),V(0.28f,0.85f,0.62f),0.09f),
        B("lens barrel", Black).Cylinder(V(0,0,0.25f),V(0,0,0.75f),0.34f,0.30f,26),
        B("lens ring", Silver).Cylinder(V(0,0,0.68f),V(0,0,0.80f),0.31f,0.31f,26),
        B("lens glass", DeepBlue).Cylinder(V(0,0,0.78f),V(0,0,0.84f),0.24f,0.24f,26),
        B("lens shine", Cyan).Sphere(V(0.09f,0.1f,0.86f),0.07f,24, 17),
        B("prism", Dark).Box(V(0,0.58f),V(0.55f,0.28f,0.5f)),
        B("flash", Amber).Box(V(-0.55f,0.38f,0.29f),V(0.3f,0.18f,0.03f)),
        B("dial", Silver).Cylinder(V(-0.6f,0.48f),V(-0.6f,0.62f),0.13f,0.13f,28),
        B("button", Red).Cylinder(V(0.62f,0.48f),V(0.62f,0.60f),0.07f,0.07f,24));
    static Mesh Watch() => M("watch",
        B("strap top", Dark).RoundedBox(V(0,0.85f),V(0.42f,0.85f,0.10f),0.045f),
        B("strap bottom", Dark).RoundedBox(V(0,-0.85f),V(0.42f,0.85f,0.10f),0.045f),
        B("bezel metal", Gold).Torus(V(0,0,0.12f),0.50f,0.035f,40,10),
        B("case", Silver).Cylinder(V(0,0,-0.10f),V(0,0,0.10f),0.55f,0.55f,32),
        B("face", DeepBlue).Cylinder(V(0,0,0.08f),V(0,0,0.13f),0.47f,0.47f,32),
        B("hands", White).Box(V(0.10f,0.14f,0.15f),V(0.05f,0.38f,0.02f),rotZ:-0.6f)
            .Box(V(-0.14f,0.18f,0.15f),V(0.04f,0.5f,0.02f),rotZ:0.55f),
        B("crown", Gold).Cylinder(V(0.55f,0),V(0.68f,0),0.09f,0.09f,24),
        B("dot", Cyan).Sphere(V(0,0,0.16f),0.05f,24, 17));
    static Mesh Glasses()
    {
        var frames = B("frames", Dark)
            .Torus(V(-0.48f,0,0),0.36f,0.045f,28,10).Torus(V(0.48f,0,0),0.36f,0.045f,28,10)
            .Box(V(0,0.12f,0),V(0.3f,0.06f,0.06f))
            .Cylinder(V(-0.84f,0.1f,0),V(-0.95f,0.12f,-0.95f),0.035f,0.035f,8)
            .Cylinder(V(0.84f,0.1f,0),V(0.95f,0.12f,-0.95f),0.035f,0.035f,8);
        var lenses = B("lenses", GlassBlue, 110)
            .Cylinder(V(-0.48f,0,-0.02f),V(-0.48f,0,0.02f),0.33f,0.33f,28)
            .Cylinder(V(0.48f,0,-0.02f),V(0.48f,0,0.02f),0.33f,0.33f,28);
        return M("glasses", frames, lenses);
    }
    static Mesh Book() => M("book",
        B("pages", Cream).RoundedBox(V(0.04f,0),V(1.05f,1.45f,0.22f),0.03f),
        B("cover", DeepBlue).RoundedBox(V(-0.03f,0,-0.13f),V(1.15f,1.55f,0.05f),0.02f)
            .RoundedBox(V(-0.03f,0,0.13f),V(1.15f,1.55f,0.05f),0.02f)
            .RoundedBox(V(-0.60f,0),V(0.08f,1.55f,0.30f),0.03f),
        B("spine bands gold", Gold)
            .Box(V(-0.60f,0.45f),V(0.10f,0.07f,0.32f))
            .Box(V(-0.60f,-0.45f),V(0.10f,0.07f,0.32f)),
        B("title", Gold).Box(V(0,0.35f,0.17f),V(0.7f,0.10f,0.02f))
            .Box(V(0,0.12f,0.17f),V(0.5f,0.07f,0.02f)),
        B("bookmark", Red).Box(V(0.35f,-0.85f,0.05f),V(0.12f,0.35f,0.02f)));
    static Mesh Guitar()
    {
        var bodyPts = new List<Vector2>();
        for (int i=0;i<36;i++){ double a=i*Math.PI*2/36;
            double r=0.62+0.18*Math.Sin(a*2+0.6);
            bodyPts.Add(new Vector2((float)(r*Math.Cos(a)*0.95),(float)(r*Math.Sin(a)-0.35))); }
        var body = B("body", Brown).Extrude(bodyPts.ToArray(),0.30f,V(0,0));
        var hole = B("sound hole", Black).Cylinder(V(0,-0.25f,0.14f),V(0,-0.25f,0.18f),0.20f,0.20f,34);
        var neck = B("neck", C(90,55,30)).RoundedBox(V(0.28f,0.72f),V(0.20f,1.15f,0.10f),0.03f,rotZ:-0.28f);
        var head = B("head", Dark).RoundedBox(V(0.48f,1.32f),V(0.24f,0.38f,0.10f),0.03f,rotZ:-0.28f);
        var frets = B("frets", Silver);
        for (int i=0;i<6;i++)
            frets.Box(V(0.10f+i*0.065f,0.38f+i*0.14f,0.07f),V(0.19f,0.018f,0.02f),rotZ:-0.28f);
        var strings = B("strings", Silver);
        for (int i=-1;i<=1;i++) strings.Cylinder(V(i*0.05f,-0.75f,0.18f),V(0.48f+i*0.04f,1.35f,0.08f),0.012f,0.012f,18,caps:false);
        var bridge = B("bridge", Dark).Box(V(0,-0.68f,0.17f),V(0.42f,0.09f,0.04f));
        return M("guitar", body, hole, neck, head, strings, bridge, frets);
    }
    static Mesh Football()
    {
        var ball = B("ball", White).Sphere(V(0,0),0.95f,38, 26);
        var patches = B("patches", Black);
        var rnd = new Random(7);
        for (int i=0;i<14;i++){ float a=rnd.NextSingle()*MathF.Tau, y=rnd.NextSingle()*1.6f-0.8f;
            float rr=MathF.Sqrt(Math.Max(0,1-y*y));
            var dir=Vector3.Normalize(V(rr*MathF.Cos(a),y,rr*MathF.Sin(a)));
            patches.Cylinder(dir*0.88f,dir*0.97f,0.20f,0.17f,17); }
        return M("football", ball, patches);
    }
    static Mesh Umbrella()
    {
        var canopy = B("canopy", Red).Lathe(new[]{(0.02f,0.85f),(0.45f,0.72f),(0.95f,0.42f),(1.25f,0.05f),(1.28f,-0.02f),(0.95f,0.30f),(0.45f,0.58f)},V(0,0),42);
        var ribs = B("ribs", Dark);
        for (int i=0;i<8;i++){ float a=i*MathF.Tau/8;
            ribs.Cylinder(V(0,0.82f),V(1.24f*MathF.Cos(a),0.0f,1.24f*MathF.Sin(a)),0.018f,0.018f,18,caps:false); }
        var shaft = B("shaft", Silver).Cylinder(V(0,-0.95f),V(0,0.95f),0.035f,0.035f,22);
        var tip = B("tip", Gold).Cone(V(0,0.85f),V(0,1.15f),0.05f,22);
        var handle = B("handle", Brown).Torus(V(0.14f,-1.02f),0.14f,0.04f,18,8);
        return M("umbrella", canopy, ribs, shaft, tip, handle);
    }
    static Mesh Lamp() => M("lamp",
        B("base", Dark).Cylinder(V(0,-0.95f),V(0,-0.82f),0.42f,0.34f,36),
        B("stem", Silver).Cylinder(V(0,-0.85f),V(0,0.25f),0.045f,0.045f,24),
        B("shade", Amber, 215).Lathe(new[]{(0.30f,0.85f),(0.62f,0.22f),(0.66f,0.16f),(0.58f,0.20f),(0.28f,0.78f)},V(0,0),42),
        B("bulb", C(255,240,190)).Sphere(V(0,0.28f),0.17f,30, 20),
        B("glow ring", Amber, 140).Torus(V(0,0.28f),0.85f,0.02f,40,6,rotX:1.35f));
    static Mesh Sofa() => M("sofa",
        B("seat", DeepBlue).RoundedBox(V(0,-0.35f,0.08f),V(1.9f,0.42f,0.95f),0.10f),
        B("back", DeepBlue).RoundedBox(V(0,0.18f,-0.42f),V(1.9f,0.85f,0.28f),0.10f),
        B("arms", Blue).RoundedBox(V(-1.02f,-0.12f,0.05f),V(0.30f,0.75f,1.0f),0.10f)
            .RoundedBox(V(1.02f,-0.12f,0.05f),V(0.30f,0.75f,1.0f),0.10f),
        B("cushions", Cyan).RoundedBox(V(-0.47f,-0.10f,0.14f),V(0.85f,0.18f,0.8f),0.07f)
            .RoundedBox(V(0.47f,-0.10f,0.14f),V(0.85f,0.18f,0.8f),0.07f),
        B("pillows", Orange).RoundedBox(V(-0.62f,0.22f,-0.18f),V(0.45f,0.45f,0.16f),0.06f,rotZ:0.25f)
            .RoundedBox(V(0.62f,0.22f,-0.18f),V(0.45f,0.45f,0.16f),0.06f,rotZ:-0.25f),
        B("legs", Dark).Cylinder(V(-0.85f,-0.85f,0.4f),V(-0.85f,-0.56f,0.4f),0.05f,0.05f,22)
            .Cylinder(V(0.85f,-0.85f,0.4f),V(0.85f,-0.56f,0.4f),0.05f,0.05f,22)
            .Cylinder(V(-0.85f,-0.85f,-0.35f),V(-0.85f,-0.56f,-0.35f),0.05f,0.05f,22)
            .Cylinder(V(0.85f,-0.85f,-0.35f),V(0.85f,-0.56f,-0.35f),0.05f,0.05f,22));
    static Mesh Bed() => M("bed",
        B("frame", Brown).RoundedBox(V(0,-0.55f),V(1.7f,0.30f,2.3f),0.05f),
        B("headboard", C(100,62,36)).RoundedBox(V(0,0.05f,-1.12f),V(1.7f,1.1f,0.14f),0.05f),
        B("mattress", White).RoundedBox(V(0,-0.28f,0.05f),V(1.58f,0.28f,2.15f),0.09f),
        B("blanket", Blue).RoundedBox(V(0,-0.18f,0.45f),V(1.62f,0.16f,1.45f),0.07f),
        B("pillow", Cream).RoundedBox(V(-0.4f,-0.08f,-0.82f),V(0.65f,0.16f,0.45f),0.07f)
            .RoundedBox(V(0.4f,-0.08f,-0.82f),V(0.65f,0.16f,0.45f),0.07f),
        B("legs", Dark).Cylinder(V(-0.75f,-0.95f,1.0f),V(-0.75f,-0.7f,1.0f),0.05f,0.05f,22)
            .Cylinder(V(0.75f,-0.95f,1.0f),V(0.75f,-0.7f,1.0f),0.05f,0.05f,22));
    static Mesh Bridge()
    {
        var deck = B("deck", Dark).Box(V(0,0),V(2.6f,0.14f,0.8f));
        var towers = B("towers", Red).Box(V(-0.85f,0.45f,0.32f),V(0.14f,1.5f,0.14f))
            .Box(V(-0.85f,0.45f,-0.32f),V(0.14f,1.5f,0.14f))
            .Box(V(0.85f,0.45f,0.32f),V(0.14f,1.5f,0.14f))
            .Box(V(0.85f,0.45f,-0.32f),V(0.14f,1.5f,0.14f))
            .Box(V(-0.85f,1.05f),V(0.14f,0.12f,0.78f)).Box(V(0.85f,1.05f),V(0.14f,0.12f,0.78f));
        var cables = B("cables", Silver);
        foreach (float z in new[]{-0.36f,0.36f})
        {
            var pts=new List<Vector3>();
            for(int i=0;i<=16;i++){float x=-1.3f+i*2.6f/16;
                float y=MathF.Abs(x)<0.85f? 0.18f+1.0f*(x/0.85f)*(x/0.85f) : 1.18f-(MathF.Abs(x)-0.85f)*1.6f;
                pts.Add(V(x,Math.Max(0.1f,y),z));}
            cables.Tube(pts.ToArray(),0.025f,7);
            for(int i=0;i<=8;i++){float x=-1.2f+i*0.3f;
                float y=MathF.Abs(x)<0.85f? 0.18f+1.0f*(x/0.85f)*(x/0.85f):1.0f;
                cables.Cylinder(V(x,0.07f,z),V(x,y,z),0.014f,0.014f,18,caps:false);}
        }
        var water = B("water", Blue, 170).Box(V(0,-0.55f),V(2.7f,0.08f,1.3f));
        var piers = B("piers", Silver).Box(V(-0.85f,-0.35f),V(0.3f,0.6f,0.9f))
            .Box(V(0.85f,-0.35f),V(0.3f,0.6f,0.9f));
        return M("bridge", deck, towers, cables, water, piers);
    }
    static Mesh Castle()
    {
        var walls = B("walls", C(175,170,165)).Box(V(0,-0.35f),V(1.7f,1.0f,1.1f));
        var towers = B("towers", C(160,155,150));
        var roofs = B("roofs", DeepBlue);
        foreach (float tx in new[]{-0.85f,0.85f}) foreach (float tz in new[]{-0.5f,0.5f})
        { towers.Cylinder(V(tx,-0.85f,tz),V(tx,0.55f,tz),0.30f,0.27f,30);
          roofs.Cone(V(tx,0.55f,tz),V(tx,1.15f,tz),0.38f,30); }
        var keep = B("keep", C(185,180,175)).Box(V(0,0.25f,-0.1f),V(0.8f,0.9f,0.8f));
        var keepRoof = B("keep roof", Red).Cone(V(0,0.7f,-0.1f),V(0,1.35f,-0.1f),0.62f,16);
        var gate = B("gate", Dark).Box(V(0,-0.58f,0.57f),V(0.45f,0.62f,0.05f));
        var wins = B("windows", Amber).Box(V(-0.5f,-0.1f,0.57f),V(0.14f,0.26f,0.04f))
            .Box(V(0.5f,-0.1f,0.57f),V(0.14f,0.26f,0.04f))
            .Box(V(0,0.35f,0.32f),V(0.16f,0.3f,0.04f));
        var flag = B("flag", Red).Box(V(0.18f,1.28f,-0.1f),V(0.38f,0.2f,0.02f));
        var pole = B("pole", Dark).Cylinder(V(0,1.1f,-0.1f),V(0,1.45f,-0.1f),0.025f,0.025f,20);
        return M("castle", walls, towers, roofs, keep, keepRoof, gate, wins, flag, pole);
    }
    static Mesh Lighthouse()
    {
        var tower = B("tower", White).Lathe(new[]{(0.42f,-1.0f),(0.34f,-0.3f),(0.28f,0.45f),(0.30f,0.55f)},V(0,0),40);
        var stripes = B("stripes", Red).Cylinder(V(0,-0.72f),V(0,-0.42f),0.395f,0.365f,36,caps:false)
            .Cylinder(V(0,-0.08f),V(0,0.22f),0.325f,0.30f,36,caps:false);
        var gallery = B("gallery", Dark).Cylinder(V(0,0.55f),V(0,0.65f),0.42f,0.42f,36);
        var lampRoom = B("lamp room", Amber).Cylinder(V(0,0.65f),V(0,0.98f),0.27f,0.27f,30);
        var roof = B("roof", Dark).Cone(V(0,0.98f),V(0,1.30f),0.36f,30);
        var door = B("door", Brown).Box(V(0,-0.78f,0.40f),V(0.24f,0.42f,0.05f));
        var beam = B("beam", Amber, 90).Cone(V(1.45f,0.82f),V(0.28f,0.82f),0.34f,30);
        var rocks = B("rocks", C(110,110,115)).Sphere(V(-0.45f,-1.05f,0.2f),0.34f,24, 17,V(1.3f,0.55f,1))
            .Sphere(V(0.5f,-1.05f,-0.1f),0.30f,24, 17,V(1.2f,0.5f,1));
        return M("lighthouse", tower, stripes, gallery, lampRoom, roof, door, beam, rocks);
    }
    static Mesh Windmill()
    {
        var tower = B("tower", Cream).Lathe(new[]{(0.48f,-1.0f),(0.36f,0.2f),(0.30f,0.55f)},V(0,0),36);
        var cap = B("cap", Brown).Cone(V(0,0.55f),V(0,1.05f),0.40f,32);
        var door = B("door", Brown).Box(V(0,-0.72f,0.44f),V(0.26f,0.5f,0.05f));
        var win = B("window", GlassBlue).Box(V(0,0.05f,0.38f),V(0.22f,0.28f,0.04f));
        var blades = B("blades", White);
        for (int i=0;i<4;i++){ float a=i*MathF.PI/2+0.4f;
            var dir=V(MathF.Cos(a),MathF.Sin(a),0);
            blades.Box(dir*0.62f+V(0,0.62f,0.42f),V(1.05f,0.20f,0.04f),rotZ:a); }
        var hub = B("hub", Dark).Sphere(V(0,0.62f,0.45f),0.11f,26, 18);
        return M("windmill", tower, cap, door, win, blades, hub);
    }
    static Mesh Satellite()
    {
        var bus = B("bus", Gold).Box(V(0,0),V(0.65f,0.8f,0.65f));
        var dish = B("dish", White).Lathe(new[]{(0.02f,0),(0.25f,0.06f),(0.45f,0.20f)},V(0,-0.62f),38);
        var panels = B("solar panels", DeepBlue).Box(V(-1.05f,0),V(1.25f,0.65f,0.05f))
            .Box(V(1.05f,0),V(1.25f,0.65f,0.05f));
        var grid = B("panel grid", Cyan);
        for (int i=-2;i<=2;i++){ grid.Box(V(-1.05f+i*0.25f,0,0.035f),V(0.025f,0.65f,0.01f));
            grid.Box(V(1.05f+i*0.25f,0,0.035f),V(0.025f,0.65f,0.01f)); }
        var arms = B("arms", Silver).Cylinder(V(-0.45f,0),V(-0.32f,0),0.04f,0.04f,20)
            .Cylinder(V(0.32f,0),V(0.45f,0),0.04f,0.04f,20)
            .Cylinder(V(0,0.4f),V(0,0.85f),0.03f,0.03f,20);
        var beacon = B("beacon", Red).Sphere(V(0,0.92f),0.07f,24, 17);
        var cam = B("camera", Dark).Cylinder(V(0,-0.4f,0.2f),V(0,-0.62f,0.2f),0.12f,0.16f,26);
        return M("satellite", bus, dish, panels, grid, arms, beacon, cam);
    }
    static Mesh Telescope()
    {
        var tube = B("tube", DeepBlue).Cylinder(V(-0.75f,-0.35f),V(0.65f,0.75f),0.20f,0.24f,34);
        var rim = B("rim", Silver).Cylinder(V(0.58f,0.68f),V(0.72f,0.82f),0.26f,0.26f,34);
        var lens = B("lens", Cyan).Cylinder(V(0.70f,0.80f),V(0.76f,0.86f),0.20f,0.20f,34);
        var finder = B("finder", Dark).Cylinder(V(-0.45f,0.02f,0.22f),V(0.35f,0.62f,0.22f),0.06f,0.07f,24);
        var mount = B("mount", Dark).Sphere(V(-0.15f,-0.42f),0.16f,28, 20);
        var legs = B("tripod", Silver);
        foreach (float a in new[]{0.4f,2.5f,4.6f})
            legs.Cylinder(V(-0.15f,-0.45f),V(-0.15f+0.65f*MathF.Cos(a),-1.15f,0.65f*MathF.Sin(a)),0.04f,0.035f,22);
        var eye = B("eyepiece", Black).Cylinder(V(-0.85f,-0.42f),V(-0.72f,-0.32f),0.06f,0.08f,24);
        return M("telescope", tube, rim, lens, finder, mount, legs, eye);
    }
    static Mesh Microscope() => M("microscope",
        B("base", Dark).Box(V(0,-0.95f,0.05f),V(0.95f,0.16f,1.15f)),
        B("stage", Silver).Box(V(0,-0.35f,0.18f),V(0.85f,0.08f,0.85f)),
        B("slide", GlassBlue,150).Box(V(0,-0.29f,0.18f),V(0.55f,0.025f,0.30f)),
        B("arm", Dark).Box(V(0,0.15f,-0.42f),V(0.22f,1.25f,0.22f),rotX:0.12f),
        B("tube", Silver).Cylinder(V(0,-0.05f,0.18f),V(0,0.78f,-0.08f),0.13f,0.15f,30),
        B("eyepiece", Black).Cylinder(V(0,0.78f,-0.08f),V(0,0.98f,-0.15f),0.10f,0.12f,28),
        B("objective", Gold).Cone(V(0,-0.22f,0.20f),V(0,0.02f,0.15f),0.09f,26),
        B("knobs", Black).Cylinder(V(-0.30f,0.05f,-0.42f),V(-0.16f,0.05f,-0.42f),0.11f,0.11f,26)
            .Cylinder(V(0.16f,0.05f,-0.42f),V(0.30f,0.05f,-0.42f),0.11f,0.11f,26),
        B("light", Amber).Sphere(V(0,-0.72f,0.18f),0.11f,26, 18));
    static Mesh Atom()
    {
        var nucleus = B("nucleus", Red).Sphere(V(-0.14f,0.1f),0.30f,32, 22)
            .Sphere(V(0.18f,-0.08f,0.1f),0.27f,32, 22);
        var protons = B("protons", Blue).Sphere(V(0.05f,0.24f,-0.12f),0.24f,30, 20)
            .Sphere(V(-0.05f,-0.22f,-0.05f),0.24f,30, 20);
        var orbits = B("orbits", Cyan, 190).Torus(V(0,0),1.05f,0.022f,48,7,rotX:1.15f)
            .Torus(V(0,0),1.05f,0.022f,48,7,rotX:1.15f,rotZ:1.05f)
            .Torus(V(0,0),1.05f,0.022f,48,7,rotX:1.15f,rotZ:2.1f);
        var electrons = B("electrons", Amber).Sphere(V(1.0f,0.35f,0.25f),0.11f,26, 18)
            .Sphere(V(-0.75f,0.72f,-0.3f),0.11f,26, 18).Sphere(V(-0.3f,-0.95f,0.4f),0.11f,26, 18);
        return M("atom", nucleus, protons, orbits, electrons);
    }
    static Mesh Snowman() => M("snowman",
        B("body", White).Sphere(V(0,-0.62f),0.62f,36, 25)
            .Sphere(V(0,0.18f),0.45f,34, 23).Sphere(V(0,0.82f),0.33f,32, 22),
        B("hat", Black).Cylinder(V(0,1.05f),V(0,1.42f),0.30f,0.30f,34)
            .Cylinder(V(0,1.02f),V(0,1.08f),0.46f,0.46f,36),
        B("carrot", Orange).Cone(V(0,0.80f,0.30f),V(0,0.80f,0.72f),0.07f,24),
        B("eyes", Black).Sphere(V(-0.12f,0.95f,0.29f),0.04f,22, 16)
            .Sphere(V(0.12f,0.95f,0.29f),0.04f,22, 16)
            .Sphere(V(0,0.32f,0.44f),0.05f,22, 16).Sphere(V(0,0.08f,0.46f),0.05f,22, 16),
        B("scarf", Red).Torus(V(0,0.55f),0.30f,0.09f,24,10,rotX:1.35f)
            .Box(V(0.28f,0.22f,0.30f),V(0.18f,0.5f,0.06f),rotZ:0.15f),
        B("arms", Brown).Cylinder(V(-0.4f,0.25f),V(-1.0f,0.65f),0.035f,0.025f,20)
            .Cylinder(V(0.4f,0.25f),V(1.0f,0.55f),0.035f,0.025f,20));
    static Mesh Penguin() => M("penguin",
        B("body", Dark).Sphere(V(0,-0.05f),0.62f,36, 25,V(0.82f,1.25f,0.78f)),
        B("belly", White).Sphere(V(0,-0.18f,0.30f),0.48f,34, 23,V(0.72f,1.15f,0.55f)),
        B("face", White).Sphere(V(0,0.62f,0.34f),0.30f,32, 22,V(0.9f,0.85f,0.55f)),
        B("eyes", Black).Sphere(V(-0.13f,0.72f,0.55f),0.045f,22, 16)
            .Sphere(V(0.13f,0.72f,0.55f),0.045f,22, 16),
        B("beak", Orange).Cone(V(0,0.58f,0.52f),V(0,0.58f,0.78f),0.08f,24),
        B("flippers", Dark).Sphere(V(-0.58f,0.02f),0.34f,28, 19,V(0.35f,1.25f,0.55f))
            .Sphere(V(0.58f,0.02f),0.34f,28, 19,V(0.35f,1.25f,0.55f)),
        B("feet", Orange).Box(V(-0.24f,-0.88f,0.22f),V(0.34f,0.09f,0.52f))
            .Box(V(0.24f,-0.88f,0.22f),V(0.34f,0.09f,0.52f)),
        B("scarf", Cyan).Torus(V(0,0.42f),0.34f,0.08f,24,10,rotX:1.35f));

    public static Mesh Placeholder(string name) => M("placeholder:" + name,
        B("orb", Orange, 150).Sphere(V(0, 0), 0.85f, 36, 25),
        B("ring1", Amber, 190).Torus(V(0, 0), 1.15f, 0.03f, 44, 8, rotX: 1.2f),
        B("ring2", Cyan, 190).Torus(V(0, 0), 1.15f, 0.03f, 44, 8, rotY: 1.2f, rotX: 0.4f));
}

// ---- glTF / GLB loading v3.0 (own loader: positions, normals, UVs,
// indices, node TRS/matrix, PBR metallic/roughness/emissive, embedded
// baseColor/normal/metalRough textures decoded via ImageSharp) ----
public static class GltfLoader
{
    static readonly Dictionary<string, (DateTime mtime, Mesh mesh)> Cache = new();
    static readonly object CacheLock = new();
    public static Mesh LoadCached(string path)
    {
        string full = Path.GetFullPath(path);
        var mtime = File.GetLastWriteTimeUtc(full);
        lock (CacheLock)
            if (Cache.TryGetValue(full, out var hit) && hit.mtime == mtime)
                return hit.mesh;
        var mesh = Load(full);
        lock (CacheLock) Cache[full] = (mtime, mesh);
        return mesh;
    }
    // Async load off the UI thread (v3.0: UI never freezes on big GLB).
    public static Task<Mesh> LoadAsync(string path, CancellationToken ct = default) =>
        Task.Run(() => LoadCached(path), ct);
    public static Mesh Load(string path)
    {
        if (new FileInfo(path).Length > DecodeCaps.MaxGlbBytes)
            throw new InvalidDataException("model file too large");
        byte[] data = File.ReadAllBytes(path);
        string json; byte[]? bin = null;
        if (data.Length > 12 && Encoding.ASCII.GetString(data, 0, 4) == "glTF")
        {
            int jsonLen = BitConverter.ToInt32(data, 12);
            if (jsonLen <= 0 || 20L + jsonLen > data.Length)
                throw new InvalidDataException("bad GLB json chunk");
            json = Encoding.UTF8.GetString(data, 20, jsonLen);
            int off = 20 + jsonLen;
            if (off + 8 <= data.Length)
            {
                int binLen = BitConverter.ToInt32(data, off);
                bin = data.AsSpan(off + 8, Math.Min(binLen, data.Length - off - 8)).ToArray();
            }
        }
        else json = Encoding.UTF8.GetString(data);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string fileLower = Path.GetFileName(path).ToLowerInvariant();
        // v5.4 GLB index guards: every index from the file is checked
        // (negative / out-of-range = InvalidData, never a crash), and
        // node children cycles are detected instead of recursing
        // until the stack dies.
        JsonElement At(string array, int idx)
        {
            if (!root.TryGetProperty(array, out var arr) ||
                arr.ValueKind != JsonValueKind.Array ||
                idx < 0 || idx >= arr.GetArrayLength())
                throw new InvalidDataException(
                    $"bad GLB {array} index {idx}");
            return arr[idx];
        }
        int CountOf(string array) =>
            root.TryGetProperty(array, out var arr) &&
            arr.ValueKind == JsonValueKind.Array
                ? arr.GetArrayLength() : 0;
        byte[] Buffer(int idx)
        {
            var b = At("buffers", idx);
            if (b.TryGetProperty("uri", out var uri))
            {
                string u = uri.GetString() ?? "";
                if (u.StartsWith("data:"))
                {
                    if (u.Length > 90_000_000)
                        throw new InvalidDataException("embedded buffer too large");
                    return Convert.FromBase64String(u[(u.IndexOf(',') + 1)..]);
                }
                // M4: external buffer must stay inside model folder.
                string? ext = PathSafety.SafeExternalUri(path, u);
                if (ext == null || !File.Exists(ext))
                    throw new InvalidDataException("external buffer blocked/missing");
                if (new FileInfo(ext).Length > DecodeCaps.MaxGlbBytes)
                    throw new InvalidDataException("external buffer too large");
                return File.ReadAllBytes(ext);
            }
            return bin ?? throw new InvalidDataException("GLB binary chunk missing");
        }
        var buffers = new Dictionary<int, byte[]>();
        byte[] Buf(int i) => buffers.TryGetValue(i, out var v) ? v : buffers[i] = Buffer(i);

        (byte[] buf, int offset, int stride) View(int accessorIdx, out JsonElement acc)
        {
            acc = At("accessors", accessorIdx);
            var view = At("bufferViews",
                acc.GetProperty("bufferView").GetInt32());
            long off = (view.TryGetProperty("byteOffset", out var vo) ? vo.GetInt64() : 0)
                     + (acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt64() : 0);
            int stride = view.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : 0;
            byte[] buf = Buf(view.GetProperty("buffer").GetInt32());
            if (off < 0 || off > buf.Length || stride < 0 || stride > 4096)
                throw new InvalidDataException("bad GLB accessor offset/stride");
            return (buf, (int)off, stride);
        }
        // Bounds for one accessor read: count elements of elemBytes
        // at stride must fit inside the buffer.
        void CheckSpan(byte[] buf, int off, int stride, int count,
            int elemBytes)
        {
            if (count < 0)
                throw new InvalidDataException("bad GLB accessor count");
            if (count == 0) return;
            long need = off + (long)(count - 1) * stride + elemBytes;
            if (need > buf.Length)
                throw new InvalidDataException("GLB accessor past buffer end");
        }
        // v5.8 KHR_mesh_quantization: POSITION/NORMAL/TEXCOORD may
        // be int8/int16/uint8/uint16 (normalized or raw) instead of
        // float32. Floats() dequantizes per glTF spec (normalized
        // signed -> max(v/max,-1), unsigned -> v/max, raw -> value);
        // the node scale/translation then maps to real size, which
        // AddPrimitive already applies. Float models unchanged.
        Vector3[] Positions(int accessorIdx)
        {
            var f = Floats(accessorIdx, 3);
            if (f.Length / 3 > 400_000)
                throw new InvalidDataException("model too large");
            var arr = new Vector3[f.Length / 3];
            for (int i = 0; i < arr.Length; i++)
                arr[i] = new Vector3(f[i * 3], f[i * 3 + 1], f[i * 3 + 2]);
            return arr;
        }
        Vector3[] Vec3s(int accessorIdx)
        {
            var f = Floats(accessorIdx, 3);
            var arr = new Vector3[f.Length / 3];
            for (int i = 0; i < arr.Length; i++)
                arr[i] = new Vector3(f[i * 3], f[i * 3 + 1], f[i * 3 + 2]);
            return arr;
        }
        Vector2[] Vec2s(int accessorIdx)
        {
            var f = Floats(accessorIdx, 2);
            var arr = new Vector2[f.Length / 2];
            for (int i = 0; i < arr.Length; i++)
                arr[i] = new Vector2(f[i * 2], f[i * 2 + 1]);
            return arr;
        }
        int[] Indices(int accessorIdx)
        {
            var (buf, off, _) = View(accessorIdx, out var acc);
            int count = acc.GetProperty("count").GetInt32();
            if (count < 0 || count > DecodeCaps.MaxAccessorCount * 3)
                throw new InvalidDataException("index accessor too large");
            int type = acc.GetProperty("componentType").GetInt32();
            int elemBytes = type switch
            {
                5125 => 4, 5123 => 2, 5121 => 1,
                _ => throw new InvalidDataException("index type " + type),
            };
            CheckSpan(buf, off, elemBytes, count, elemBytes);
            var arr = new int[count];
            for (int i = 0; i < count; i++)
                arr[i] = type switch
                {
                    5125 => (int)BitConverter.ToUInt32(buf, off + i * 4),
                    5123 => BitConverter.ToUInt16(buf, off + i * 2),
                    5121 => buf[off + i],
                    _ => throw new InvalidDataException("index type " + type),
                };
            return arr;
        }
        float[] Floats(int accessorIdx, int comps)
        {
            var acc0 = At("accessors", accessorIdx);
            int count = acc0.GetProperty("count").GetInt32();
            if (count < 0 || count > DecodeCaps.MaxAccessorCount)
                throw new InvalidDataException("accessor too large");
            int type = acc0.GetProperty("componentType").GetInt32();
            bool norm = acc0.TryGetProperty("normalized", out var ne) && ne.GetBoolean();
            if (comps is < 1 or > 16)
                throw new InvalidDataException("bad GLB component count");
            int elem = type switch
            {
                5126 => 4, 5123 or 5122 => 2, 5121 or 5120 => 1,
                _ => throw new InvalidDataException(
                    "unsupported GLB componentType " + type),
            };
            float ReadOne(byte[] buf, int o) => type switch
            {
                5126 => BitConverter.ToSingle(buf, o),
                5123 => norm ? BitConverter.ToUInt16(buf, o) / 65535f
                             : BitConverter.ToUInt16(buf, o),
                5122 => norm ? Math.Max(BitConverter.ToInt16(buf, o) / 32767f, -1f)
                             : BitConverter.ToInt16(buf, o),
                5121 => norm ? buf[o] / 255f : buf[o],
                _ => norm ? Math.Max((sbyte)buf[o] / 127f, -1f) : (sbyte)buf[o],
            };
            var arr = new float[count * comps];
            // No bufferView = all-zero base (sparse-only accessor).
            if (acc0.TryGetProperty("bufferView", out _))
            {
                var (buf, off, stride) = View(accessorIdx, out _);
                if (stride == 0) stride = elem * comps;
                if (stride < elem * comps)
                    throw new InvalidDataException("bad GLB accessor stride");
                CheckSpan(buf, off, stride, count, elem * comps);
                for (int i = 0; i < count; i++)
                    for (int c = 0; c < comps; c++)
                        arr[i * comps + c] = ReadOne(buf,
                            off + i * stride + c * elem);
            }
            // Sparse overlay (glTF accessor.sparse): replace listed
            // elements; indices uint8/16/32, values same type/comps.
            if (acc0.TryGetProperty("sparse", out var sparse))
            {
                int scount = sparse.GetProperty("count").GetInt32();
                if (scount < 0 || scount > count)
                    throw new InvalidDataException("bad GLB sparse count");
                var sIdx = sparse.GetProperty("indices");
                var sVal = sparse.GetProperty("values");
                var idxView = At("bufferViews",
                    sIdx.GetProperty("bufferView").GetInt32());
                var valView = At("bufferViews",
                    sVal.GetProperty("bufferView").GetInt32());
                byte[] idxBuf = Buf(idxView.GetProperty("buffer").GetInt32());
                byte[] valBuf = Buf(valView.GetProperty("buffer").GetInt32());
                long idxOff = (idxView.TryGetProperty("byteOffset", out var io) ? io.GetInt64() : 0)
                    + (sIdx.TryGetProperty("byteOffset", out var io2) ? io2.GetInt64() : 0);
                long valOff = (valView.TryGetProperty("byteOffset", out var vo) ? vo.GetInt64() : 0)
                    + (sVal.TryGetProperty("byteOffset", out var vo2) ? vo2.GetInt64() : 0);
                int idxType = sIdx.GetProperty("componentType").GetInt32();
                int idxElem = idxType switch
                {
                    5125 => 4, 5123 => 2, 5121 => 1,
                    _ => throw new InvalidDataException("bad sparse index type"),
                };
                if (idxOff < 0 || valOff < 0 ||
                    idxOff + (long)scount * idxElem > idxBuf.Length ||
                    valOff + (long)scount * elem * comps > valBuf.Length)
                    throw new InvalidDataException("GLB sparse past buffer end");
                for (int i = 0; i < scount; i++)
                {
                    int io3 = (int)idxOff + i * idxElem;
                    long target = idxType switch
                    {
                        5125 => BitConverter.ToUInt32(idxBuf, io3),
                        5123 => BitConverter.ToUInt16(idxBuf, io3),
                        _ => idxBuf[io3],
                    };
                    if (target < 0 || target >= count)
                        throw new InvalidDataException("bad GLB sparse target");
                    for (int c = 0; c < comps; c++)
                        arr[target * comps + c] = ReadOne(valBuf,
                            (int)valOff + (i * comps + c) * elem);
                }
            }
            foreach (float v in arr)
                if (!float.IsFinite(v))
                    throw new InvalidDataException("non-finite GLB value");
            return arr;
        }
        int[] Ints(int accessorIdx, int comps)
        {
            var f = Floats(accessorIdx, comps);
            var arr = new int[f.Length];
            for (int i = 0; i < f.Length; i++) arr[i] = (int)f[i];
            return arr;
        }
        var texCache = new Dictionary<int, DecodedTexture?>();
        DecodedTexture? DecodeTexture(int texIdx)
        {
            if (texCache.TryGetValue(texIdx, out var cached)) return cached;
            DecodedTexture? result = null;
            try
            {
                var tex = At("textures", texIdx);
                // v3.4 EXT_texture_webp: source lives in extension
                int imgIdx = tex.TryGetProperty("source", out var srcEl)
                    ? srcEl.GetInt32()
                    : tex.GetProperty("extensions")
                         .GetProperty("EXT_texture_webp")
                         .GetProperty("source").GetInt32();
                var img = At("images", imgIdx);
                byte[]? bytes = null;
                if (img.TryGetProperty("bufferView", out var bvIdx))
                {
                    var view = At("bufferViews", bvIdx.GetInt32());
                    long offL = view.TryGetProperty("byteOffset", out var vo) ? vo.GetInt64() : 0;
                    long lenL = view.GetProperty("byteLength").GetInt64();
                    byte[] raw = Buf(view.GetProperty("buffer").GetInt32());
                    if (offL < 0 || lenL < 0 || offL + lenL > raw.Length)
                        throw new InvalidDataException("bad GLB image span");
                    bytes = raw.AsSpan((int)offL, (int)lenL).ToArray();
                }
                else if (img.TryGetProperty("uri", out var uriEl))
                {
                    string u = uriEl.GetString() ?? "";
                    if (u.StartsWith("data:"))
                    {
                        if (u.Length <= 32_000_000)
                            bytes = Convert.FromBase64String(u[(u.IndexOf(',') + 1)..]);
                    }
                    else
                    {
                        string? ext = PathSafety.SafeExternalUri(path, u);
                        if (ext != null && File.Exists(ext) &&
                            new FileInfo(ext).Length < 24 * 1024 * 1024)
                            bytes = File.ReadAllBytes(ext);
                    }
                }
                if (bytes != null && bytes.Length < 24 * 1024 * 1024 &&
                    SixLabors.ImageSharp.Image.Identify(bytes) is { } info &&
                    DecodeCaps.ImageOk(info.Width, info.Height))
                {
                    using var image = SixLabors.ImageSharp.Image
                        .Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(bytes);
                    // cap decode size for CPU sampling, keep aspect
                    // (2048 keeps human face/shirt texture detail)
                    if (image.Width > 2048 || image.Height > 2048)
                    {
                        float k = Math.Min(2048f / image.Width,
                                           2048f / image.Height);
                        image.Mutate(x => x.Resize(
                            new SixLabors.ImageSharp.Size(
                                Math.Max(1, (int)(image.Width * k)),
                                Math.Max(1, (int)(image.Height * k)))));
                    }
                    var rgba = new byte[image.Width * image.Height * 4];
                    image.CopyPixelDataTo(rgba);
                    result = new DecodedTexture
                    {
                        Name = img.TryGetProperty("name", out var nm)
                            ? nm.GetString() ?? "texture" : "texture",
                        Width = image.Width, Height = image.Height, Rgba = rgba,
                    };
                }
            }
            catch { result = null; }
            texCache[texIdx] = result;
            return result;
        }
        void ApplyMaterial(MeshPart part, int? matIdx)
        {
            part.Base = Color.FromArgb(255, 230, 232, 238);
            part.Metallic = 0.1f; part.Roughness = 0.55f;
            if (matIdx == null) return;
            try
            {
                var mat = At("materials", matIdx.Value);
                part.MaterialName = mat.TryGetProperty("name", out var mn)
                    ? mn.GetString() ?? "" : "";
                part.DoubleSided = mat.TryGetProperty("doubleSided", out var ds)
                    && ds.GetBoolean();
                if (mat.TryGetProperty("pbrMetallicRoughness", out var pbr))
                {
                    if (pbr.TryGetProperty("baseColorFactor", out var f))
                    {
                        byte Ch(int i) => (byte)Math.Clamp(
                            Math.Pow(f[i].GetDouble(), 1 / 2.2) * 255, 0, 255);
                        part.Base = Color.FromArgb(255, Ch(0), Ch(1), Ch(2));
                        if (f.GetArrayLength() > 3)
                            part.Alpha = (byte)Math.Clamp(f[3].GetDouble() * 255, 0, 255);
                    }
                    if (pbr.TryGetProperty("metallicFactor", out var mf))
                        part.Metallic = (float)mf.GetDouble();
                    if (pbr.TryGetProperty("roughnessFactor", out var rf))
                        part.Roughness = (float)rf.GetDouble();
                    if (pbr.TryGetProperty("baseColorTexture", out var bct))
                        part.BaseTexture = DecodeTexture(bct.GetProperty("index").GetInt32());
                    if (pbr.TryGetProperty("metallicRoughnessTexture", out var mrt))
                        part.MetalRoughTexture = DecodeTexture(mrt.GetProperty("index").GetInt32());
                }
                if (mat.TryGetProperty("normalTexture", out var nt))
                    part.NormalTexture = DecodeTexture(nt.GetProperty("index").GetInt32());
                if (mat.TryGetProperty("emissiveFactor", out var ef))
                {
                    byte Ch(int i) => (byte)Math.Clamp(ef[i].GetDouble() * 255, 0, 255);
                    part.Emissive = Color.FromArgb(255, Ch(0), Ch(1), Ch(2));
                    part.EmissiveStrength = mat.TryGetProperty("emissiveTexture", out _)
                        ? 0f
                        : (part.Emissive.R + part.Emissive.G + part.Emissive.B) / 255f;
                }
                if (mat.TryGetProperty("alphaMode", out var am) &&
                    am.GetString() == "BLEND" && part.Alpha > 200)
                    part.Alpha = 190;
                // v3.1 material-name PBR: source factors are often flat
                // (metal 0 / rough .8) and glass has no colour at all.
                string mn2 = part.MaterialName.ToLowerInvariant();
                if (mn2.Contains("glass") || mn2.Contains("windshield"))
                { part.Base = Color.FromArgb(255, 90, 140, 175);
                  part.Alpha = 150; part.Metallic = 0.1f; part.Roughness = 0.08f; }
                else if (mn2.Contains("paint") || mn2.Contains("clearcoat") || mn2.Contains("carpaint") || mn2.Contains("body_color")
                         || mn2.Contains("body color"))
                { part.Metallic = 0.05f; part.Roughness = 0.30f; }
                else if (mn2.Contains("chrome") || mn2.Contains("mirror")
                         || mn2.Contains("rim") || mn2.Contains("disc")
                         || mn2.Contains("hardware") || mn2.Contains("metal"))
                { part.Metallic = 0.92f; part.Roughness = 0.2f;
                  if (part.Base.R < 60 && part.Base.G < 60 && part.Base.B < 60)
                      part.Base = Color.FromArgb(255, 185, 190, 198); }
                else if (mn2.Contains("tire") || mn2.Contains("tyre")
                         || mn2.Contains("rubber"))
                { part.Metallic = 0f; part.Roughness = 0.94f;
                  if (part.BaseTexture == null)
                      part.Base = Color.FromArgb(255, 28, 28, 32); }
                else if (mn2.Contains("headlight") || mn2.Contains("brakelight")
                         || mn2.Contains("signallight") || mn2.Contains("light"))
                { part.Roughness = 0.18f; }
                else if (mn2 == "top_shirt")
                { part.Base = Color.FromArgb(255, 150, 190, 235); part.Roughness = 0.85f; part.Metallic = 0f; }
                else if (mn2 == "top_tee")
                {   // athletic man: tee geometry tinted skin = bare torso
                    part.Base = fileLower.Contains("athletic-man")
                        ? Color.FromArgb(255, 165, 115, 82)
                        : Color.FromArgb(255, 40, 180, 170);
                    part.Roughness = 0.85f; part.Metallic = 0f; }
                else if (mn2 == "trousers")
                { part.Base = Color.FromArgb(255, 45, 55, 85); part.Roughness = 0.9f; part.Metallic = 0f; }
                else if (mn2.Contains("skin") || mn2.Contains("face") ||
                         mn2.Contains("body") && part.BaseTexture != null)
                { part.Metallic = 0f; part.Roughness = 0.62f; }
                else if (mn2.Contains("hair"))
                { part.Metallic = 0f; part.Roughness = 0.82f; }
                else if (mn2.Contains("shirt") || mn2.Contains("cloth") ||
                         mn2.Contains("fabric") || mn2.Contains("dress") ||
                         mn2.Contains("pants") || mn2.Contains("jeans"))
                { part.Metallic = 0f; part.Roughness = 0.92f; }
                else if (mn2.Contains("shoe") || mn2.Contains("boot"))
                { part.Metallic = 0f; part.Roughness = 0.7f; }
                else if (mn2.Contains("eye"))
                { part.Metallic = 0f; part.Roughness = 0.15f; }
                else if (mn2.Contains("interior") || mn2.Contains("leather")
                         || mn2.Contains("dashboard") || mn2.Contains("floormat"))
                { part.Metallic = 0f; part.Roughness = 0.85f; }
                // own procedural GLB round-trip flags (WriteGlb)
                var fres = System.Text.RegularExpressions.Regex.Match(
                    part.MaterialName, @"\|fresnel=([0-9.]+)");
                if (fres.Success && float.TryParse(fres.Groups[1].Value,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out float fv))
                { part.FresnelGlow = fv; part.DoubleSided = true; }
                if (part.MaterialName.Contains("|unlit=1")) part.Unlit = true;
            }
            catch { }
        }

        var mesh = new Mesh { Name = Path.GetFileNameWithoutExtension(path) };
        void AddPrimitive(JsonElement prim, Matrix4x4 xf, string partName, int? skinIdx = null)
        {
            if (!prim.TryGetProperty("attributes", out var attrs) ||
                !attrs.TryGetProperty("POSITION", out var posAcc)) return;
            var pos = Positions(posAcc.GetInt32());
            Vector3[]? normals = attrs.TryGetProperty("NORMAL", out var nAcc)
                ? Vec3s(nAcc.GetInt32()) : null;
            Vector2[]? uvs = attrs.TryGetProperty("TEXCOORD_0", out var uvAcc)
                ? Vec2s(uvAcc.GetInt32()) : null;
            int[] idx = prim.TryGetProperty("indices", out var idxAcc)
                ? Indices(idxAcc.GetInt32())
                : Enumerable.Range(0, pos.Length).ToArray();
            int? mat = prim.TryGetProperty("material", out var m) ? m.GetInt32() : null;
            var part = new MeshPart { Name = partName, DoubleSided = true };
            ApplyMaterial(part, mat);
            // v3.3 skinned primitive: blend joint matrices (idle pose)
            Matrix4x4[]? jm = null; int[]? joints = null; float[]? weights = null;
            if (skinIdx != null && attrs.TryGetProperty("JOINTS_0", out var jAcc) &&
                attrs.TryGetProperty("WEIGHTS_0", out var wAcc))
            {
                jm = SkinMats(skinIdx.Value);
                if (jm != null)
                {
                    joints = Ints(jAcc.GetInt32(), 4);
                    weights = Floats(wAcc.GetInt32(), 4);
                }
            }
            for (int i = 0; i < pos.Length; i++)
            {
                Vector3 vp; Vector3 vn = Vector3.UnitZ;
                bool hasN = normals != null && i < normals.Length;
                if (jm != null && joints != null && weights != null &&
                    (i + 1) * 4 <= joints.Length)
                {
                    vp = Vector3.Zero; vn = Vector3.Zero;
                    float wsum = 0;
                    for (int k = 0; k < 4; k++)
                    {
                        float wgt = weights[i * 4 + k];
                        int ji = joints[i * 4 + k];
                        if (wgt <= 0 || ji < 0 || ji >= jm.Length) continue;
                        vp += Vector3.Transform(pos[i], jm[ji]) * wgt;
                        if (hasN) vn += Vector3.TransformNormal(normals![i], jm[ji]) * wgt;
                        wsum += wgt;
                    }
                    if (wsum > 1e-6f) { vp /= wsum; vn /= wsum; }
                    else vp = Vector3.Transform(pos[i], xf);
                }
                else
                {
                    vp = Vector3.Transform(pos[i], xf);
                    if (hasN) vn = Vector3.TransformNormal(normals![i], xf);
                }
                part.V.Add(vp);
                if (hasN)
                {
                    var n = vn;
                    part.N.Add(n.LengthSquared() > 1e-12f
                        ? Vector3.Normalize(n) : Vector3.UnitZ);
                }
                part.UV.Add(uvs != null && i < uvs.Length ? uvs[i] : Vector2.Zero);
            }
            for (int i = 0; i + 2 < idx.Length; i += 3)
                if (idx[i] >= 0 && idx[i] < pos.Length &&
                    idx[i + 1] >= 0 && idx[i + 1] < pos.Length &&
                    idx[i + 2] >= 0 && idx[i + 2] < pos.Length)
                    part.T.Add((idx[i], idx[i + 1], idx[i + 2]));
            if (part.T.Count > 0) mesh.Parts.Add(part);
        }
        void AddMesh(int meshIdx, Matrix4x4 xf, int? skinIdx = null)
        {
            var m = At("meshes", meshIdx);
            string name = m.TryGetProperty("name", out var n) ? n.GetString() ?? "mesh" : "mesh";
            foreach (var prim in m.GetProperty("primitives").EnumerateArray())
                AddPrimitive(prim, xf, name, skinIdx);
        }
        // v3.3 skinning + idle-pose sampling: CesiumMan was a faceted
        // stick figure; premium humans (Soldier/Michelle/Xbot) are
        // skinned meshes whose bind pose is a T-pose and whose real
        // shape only appears after joint transforms + an idle frame.
        var poseT = new Dictionary<int, Vector3>();
        var poseR = new Dictionary<int, Quaternion>();
        var poseS = new Dictionary<int, Vector3>();
        try
        {
            if (root.TryGetProperty("animations", out var animList) &&
                animList.GetArrayLength() > 0)
            {
                JsonElement anim = animList[0]; int bestScore = -1;
                foreach (var a in animList.EnumerateArray())
                {
                    string nm = (a.TryGetProperty("name", out var an)
                        ? an.GetString() ?? "" : "").ToLowerInvariant();
                    int score = nm == "idle" ? 100
                        : nm.Contains("idle") ? 90
                        : nm == "standing" ? 80
                        : nm.Contains("tpose") || nm.Contains("t-pose") ? -50
                        : nm.Contains("dance") || nm.Contains("samba") ? 10
                        : 20;
                    if (score > bestScore) { bestScore = score; anim = a; }
                }
                // sample a little into the clip (first frame can be bind)
                double sampleT = 0.4;
                foreach (var ch in anim.GetProperty("channels").EnumerateArray())
                {
                    var target = ch.GetProperty("target");
                    if (!target.TryGetProperty("node", out var nodeEl)) continue;
                    int nodeIdx = nodeEl.GetInt32();
                    string path2 = target.GetProperty("path").GetString() ?? "";
                    var samplers = anim.GetProperty("samplers");
                    int samplerIdx = ch.GetProperty("sampler").GetInt32();
                    if (samplerIdx < 0 ||
                        samplerIdx >= samplers.GetArrayLength())
                        continue;
                    var sampler = samplers[samplerIdx];
                    var times = Floats(sampler.GetProperty("input").GetInt32(), 1);
                    if (times.Length == 0) continue;
                    int comps = path2 == "rotation" ? 4 : 3;
                    var vals = Floats(sampler.GetProperty("output").GetInt32(), comps);
                    string interp = sampler.TryGetProperty("interpolation", out var ip)
                        ? ip.GetString() ?? "LINEAR" : "LINEAR";
                    double t = Math.Min(sampleT, times[^1]);
                    int k = 0;
                    while (k + 1 < times.Length && times[k + 1] < t) k++;
                    int k2 = Math.Min(k + 1, times.Length - 1);
                    float f = (interp == "STEP" || k2 == k || times[k2] <= times[k])
                        ? 0f : (float)((t - times[k]) / (times[k2] - times[k]));
                    float L(int c) => vals[k * comps + c] +
                        (vals[k2 * comps + c] - vals[k * comps + c]) * f;
                    if (path2 == "translation")
                        poseT[nodeIdx] = new Vector3(L(0), L(1), L(2));
                    else if (path2 == "scale")
                        poseS[nodeIdx] = new Vector3(L(0), L(1), L(2));
                    else if (path2 == "rotation")
                    {
                        var qa = new Quaternion(vals[k * 4], vals[k * 4 + 1],
                            vals[k * 4 + 2], vals[k * 4 + 3]);
                        var qb = new Quaternion(vals[k2 * 4], vals[k2 * 4 + 1],
                            vals[k2 * 4 + 2], vals[k2 * 4 + 3]);
                        poseR[nodeIdx] = Quaternion.Normalize(
                            Quaternion.Slerp(qa, qb, f));
                    }
                }
            }
        }
        catch { poseT.Clear(); poseR.Clear(); poseS.Clear(); }

        Matrix4x4 NodeXf(JsonElement node, int nodeIdx = -1)
        {
            if (node.TryGetProperty("matrix", out var mx) &&
                mx.ValueKind == JsonValueKind.Array &&
                mx.GetArrayLength() >= 16) // v5.1.2: matrix nodes (CarConcept axis) must not be ignored
            {
                var v = mx.EnumerateArray().Select(e => (float)e.GetDouble()).ToArray();
                return new Matrix4x4(v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7],
                                     v[8], v[9], v[10], v[11], v[12], v[13], v[14], v[15]);
            }
            var t = Vector3.Zero; var sc = Vector3.One; var q = Quaternion.Identity;
            if (node.TryGetProperty("translation", out var tr) &&
                tr.ValueKind == JsonValueKind.Array && tr.GetArrayLength() >= 3)
                t = new Vector3((float)tr[0].GetDouble(), (float)tr[1].GetDouble(), (float)tr[2].GetDouble());
            if (node.TryGetProperty("scale", out var sce) &&
                sce.ValueKind == JsonValueKind.Array && sce.GetArrayLength() >= 3)
                sc = new Vector3((float)sce[0].GetDouble(), (float)sce[1].GetDouble(), (float)sce[2].GetDouble());
            if (node.TryGetProperty("rotation", out var ro) &&
                ro.ValueKind == JsonValueKind.Array && ro.GetArrayLength() >= 4)
                q = new Quaternion((float)ro[0].GetDouble(), (float)ro[1].GetDouble(),
                                   (float)ro[2].GetDouble(), (float)ro[3].GetDouble());
            if (nodeIdx >= 0)
            {
                if (poseT.TryGetValue(nodeIdx, out var pt)) t = pt;
                if (poseR.TryGetValue(nodeIdx, out var pr)) q = pr;
                if (poseS.TryGetValue(nodeIdx, out var ps)) sc = ps;
            }
            return Matrix4x4.CreateScale(sc) * Matrix4x4.CreateFromQuaternion(q)
                 * Matrix4x4.CreateTranslation(t);
        }
        // world transforms for every node (parents from children lists)
        var nodeWorld = new Dictionary<int, Matrix4x4>();
        if (root.TryGetProperty("nodes", out var allNodes))
        {
            var parentOf = new Dictionary<int, int>();
            int nodeCount = allNodes.GetArrayLength();
            for (int i = 0; i < nodeCount; i++)
                if (allNodes[i].TryGetProperty("children", out var chs) &&
                    chs.ValueKind == JsonValueKind.Array)
                    foreach (var c in chs.EnumerateArray())
                    {
                        int child = c.GetInt32();
                        if (child >= 0 && child < nodeCount && child != i)
                            parentOf[child] = i;
                    }
            var worldVisiting = new HashSet<int>();
            Matrix4x4 World(int idx, int depth)
            {
                if (nodeWorld.TryGetValue(idx, out var w)) return w;
                var local = NodeXf(allNodes[idx], idx);
                // Cycle in parent chain: stop at the repeat instead
                // of recursing forever.
                if (depth > 64 || !worldVisiting.Add(idx))
                    return local;
                var world = !parentOf.TryGetValue(idx, out int par)
                    ? local : local * World(par, depth + 1);
                worldVisiting.Remove(idx);
                nodeWorld[idx] = world;
                return world;
            }
            for (int i = 0; i < allNodes.GetArrayLength(); i++) World(i, 0);
        }
        // joint matrices per skin: IBM * jointWorld (row-vector form)
        var skinMats = new Dictionary<int, Matrix4x4[]>();
        Matrix4x4[]? SkinMats(int skinIdx)
        {
            if (skinMats.TryGetValue(skinIdx, out var hit)) return hit;
            Matrix4x4[]? result = null;
            try
            {
                var skin = At("skins", skinIdx);
                var joints = skin.GetProperty("joints").EnumerateArray()
                    .Select(e => e.GetInt32()).ToArray();
                float[]? ibm = skin.TryGetProperty("inverseBindMatrices", out var ib)
                    ? Floats(ib.GetInt32(), 16) : null;
                result = new Matrix4x4[joints.Length];
                for (int j = 0; j < joints.Length; j++)
                {
                    var ibmM = Matrix4x4.Identity;
                    if (ibm != null && (j + 1) * 16 <= ibm.Length)
                    {
                        var v = ibm.AsSpan(j * 16, 16);
                        ibmM = new Matrix4x4(v[0], v[1], v[2], v[3], v[4], v[5],
                            v[6], v[7], v[8], v[9], v[10], v[11], v[12], v[13],
                            v[14], v[15]);
                    }
                    var jw = nodeWorld.TryGetValue(joints[j], out var w)
                        ? w : Matrix4x4.Identity;
                    result[j] = ibmM * jw;
                }
            }
            catch { result = null; }
            if (result != null) skinMats[skinIdx] = result;
            return result;
        }
        // v3.4 Rocketbox outfit variants: one GLB contains formal /
        // original / shirt / tee outfit meshes; showing all overlaps.
        // Select one outfit by cache filename (normal-*/athletic-*).
        bool hasOutfitVariants = root.TryGetProperty("nodes", out var outfitNodes) &&
            outfitNodes.EnumerateArray().Any(n =>
                n.TryGetProperty("name", out var nn) &&
                ((nn.GetString() ?? "").StartsWith("Outfit_") ||
                 (nn.GetString() ?? "").StartsWith("Top_")));
        HashSet<string> outfitAllow = fileLower.Contains("athletic-man")
            ? new() { "Body", "Hair", "Shoes", "Skin_tee", "Top_tee", "Trousers" }
            : fileLower.Contains("athletic-woman")
            ? new() { "Body", "Hair", "Shoes", "Skin_tee", "Top_tee", "Trousers" }
            : new() { "Body", "Hair", "Shoes", "Skin_shirt", "Top_shirt", "Trousers" };
        var walkPath = new HashSet<int>();
        int walkTotal = 0;
        void WalkNode(int nodeIdx, Matrix4x4 parent)
        {
            // v5.4: cycle / depth / total-node guards. A node that is
            // its own ancestor is skipped, never recursed forever.
            if (nodeIdx < 0 || nodeIdx >= CountOf("nodes")) return;
            if (walkPath.Count > 128) return; // depth cap
            if (!walkPath.Add(nodeIdx)) return;
            if (++walkTotal > 200_000) { walkPath.Remove(nodeIdx); return; }
            try { WalkNodeInner(nodeIdx, parent); }
            finally { walkPath.Remove(nodeIdx); }
        }
        void WalkNodeInner(int nodeIdx, Matrix4x4 parent)
        {
            var node = At("nodes", nodeIdx);
            if (hasOutfitVariants && node.TryGetProperty("mesh", out _) &&
                node.TryGetProperty("name", out var nodeNameEl) &&
                !outfitAllow.Contains(nodeNameEl.GetString() ?? ""))
            {
                if (node.TryGetProperty("children", out var skipCh))
                    foreach (var c in skipCh.EnumerateArray())
                        WalkNode(c.GetInt32(), parent);
                return;
            }
            var xf = nodeWorld.TryGetValue(nodeIdx, out var w)
                ? w : NodeXf(node, nodeIdx) * parent;
            if (node.TryGetProperty("mesh", out var mi))
            {
                int? skin = node.TryGetProperty("skin", out var sk)
                    ? sk.GetInt32() : null;
                AddMesh(mi.GetInt32(), xf, skin);
            }
            if (node.TryGetProperty("children", out var ch))
                foreach (var c in ch.EnumerateArray()) WalkNode(c.GetInt32(), xf);
        }
        bool walked = false;
        if (root.TryGetProperty("scenes", out var scenes) && scenes.GetArrayLength() > 0 &&
            scenes[0].TryGetProperty("nodes", out var sceneNodes))
        {
            foreach (var n in sceneNodes.EnumerateArray()) { WalkNode(n.GetInt32(), Matrix4x4.Identity); walked = true; }
        }
        if (!walked && root.TryGetProperty("meshes", out var meshes))
            for (int i = 0; i < meshes.GetArrayLength(); i++) AddMesh(i, Matrix4x4.Identity);
        if (mesh.TriangleCount == 0) throw new InvalidDataException("no triangles in model");
        if (mesh.TriangleCount > 450_000) throw new InvalidDataException("model too complex");
        mesh.Format = Path.GetExtension(path).TrimStart('.').ToUpperInvariant() + " (glTF 2.0)";
        mesh.Source = "file: " + Path.GetFileName(path);
        mesh.MaterialCount = root.TryGetProperty("materials", out var mats)
            ? mats.GetArrayLength() : mesh.Parts.Count;
        mesh.TextureCount = root.TryGetProperty("textures", out var texs)
            ? texs.GetArrayLength() : 0;
        mesh.AnimationCount = root.TryGetProperty("animations", out var anims)
            ? anims.GetArrayLength() : 0;
        return mesh.Normalized().DecimateIfNeeded();
    }

    // GLB writer: multi-part primitives with normals, UVs, PBR
    // materials and embedded PNG textures, so procedural premium
    // meshes (earth/black hole/...) survive a library round-trip
    // with their quality intact (was: one orange untextured blob).
    public static void WriteGlb(Mesh mesh, string path)
    {
        var bin = new MemoryStream();
        var views = new List<string>();
        var accessors = new List<string>();
        int AddView(byte[] bytes, int? target = null)
        {
            while (bin.Length % 4 != 0) bin.WriteByte(0);
            int off = (int)bin.Length;
            bin.Write(bytes, 0, bytes.Length);
            views.Add("{\"buffer\":0,\"byteOffset\":" + off +
                      ",\"byteLength\":" + bytes.Length +
                      (target != null ? ",\"target\":" + target : "") + "}");
            return views.Count - 1;
        }
        string F(float v) => v.ToString("R",
            System.Globalization.CultureInfo.InvariantCulture);
        string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        int AddVec3(IReadOnlyList<Vector3> vs, bool withMinMax)
        {
            var bytes = new byte[vs.Count * 12];
            for (int i = 0; i < vs.Count; i++)
            {
                BitConverter.GetBytes(vs[i].X).CopyTo(bytes, i * 12);
                BitConverter.GetBytes(vs[i].Y).CopyTo(bytes, i * 12 + 4);
                BitConverter.GetBytes(vs[i].Z).CopyTo(bytes, i * 12 + 8);
            }
            int view = AddView(bytes, 34962);
            string mm = "";
            if (withMinMax && vs.Count > 0)
                mm = ",\"min\":[" + F(vs.Min(v => v.X)) + "," +
                     F(vs.Min(v => v.Y)) + "," + F(vs.Min(v => v.Z)) +
                     "],\"max\":[" + F(vs.Max(v => v.X)) + "," +
                     F(vs.Max(v => v.Y)) + "," + F(vs.Max(v => v.Z)) + "]";
            accessors.Add("{\"bufferView\":" + view +
                ",\"componentType\":5126,\"count\":" + vs.Count +
                ",\"type\":\"VEC3\"" + mm + "}");
            return accessors.Count - 1;
        }
        // textures (dedupe by reference)
        var texIndex = new Dictionary<DecodedTexture, int>();
        var images = new List<string>(); var textures = new List<string>();
        int? TextureIdx(DecodedTexture? tex)
        {
            if (tex == null || tex.Width == 0) return null;
            if (texIndex.TryGetValue(tex, out int hit)) return hit;
            using var img = SixLabors.ImageSharp.Image.LoadPixelData<
                SixLabors.ImageSharp.PixelFormats.Rgba32>(
                tex.Rgba, tex.Width, tex.Height);
            using var ms = new MemoryStream();
            img.SaveAsPng(ms);
            int view = AddView(ms.ToArray());
            images.Add("{\"bufferView\":" + view +
                       ",\"mimeType\":\"image/png\",\"name\":\"" +
                       Esc(tex.Name) + "\"}");
            textures.Add("{\"source\":" + (images.Count - 1) + "}");
            texIndex[tex] = textures.Count - 1;
            return textures.Count - 1;
        }
        var materials = new List<string>();
        var primitives = new List<string>();
        foreach (var part in mesh.Parts)
        {
            if (part.V.Count == 0 || part.T.Count == 0) continue;
            int posAcc = AddVec3(part.V, withMinMax: true);
            int normAcc = part.N.Count == part.V.Count
                ? AddVec3(part.N, withMinMax: false) : -1;
            int uvAcc = -1;
            if (part.UV.Count == part.V.Count && part.BaseTexture != null)
            {
                var bytes = new byte[part.UV.Count * 8];
                for (int i = 0; i < part.UV.Count; i++)
                {
                    BitConverter.GetBytes(part.UV[i].X).CopyTo(bytes, i * 8);
                    BitConverter.GetBytes(part.UV[i].Y).CopyTo(bytes, i * 8 + 4);
                }
                int view = AddView(bytes, 34962);
                accessors.Add("{\"bufferView\":" + view +
                    ",\"componentType\":5126,\"count\":" + part.UV.Count +
                    ",\"type\":\"VEC2\"}");
                uvAcc = accessors.Count - 1;
            }
            var idxBytes = new byte[part.T.Count * 12];
            for (int i = 0; i < part.T.Count; i++)
            {
                BitConverter.GetBytes((uint)part.T[i].a).CopyTo(idxBytes, i * 12);
                BitConverter.GetBytes((uint)part.T[i].b).CopyTo(idxBytes, i * 12 + 4);
                BitConverter.GetBytes((uint)part.T[i].c).CopyTo(idxBytes, i * 12 + 8);
            }
            int idxView = AddView(idxBytes, 34963);
            accessors.Add("{\"bufferView\":" + idxView +
                ",\"componentType\":5125,\"count\":" + part.T.Count * 3 +
                ",\"type\":\"SCALAR\"}");
            int idxAcc = accessors.Count - 1;
            // baseColorFactor stored linear (loader gamma-decodes back)
            double Lin(byte c) => Math.Pow(c / 255.0, 2.2);
            string matName = part.Name +
                (part.FresnelGlow > 0
                    ? "|fresnel=" + F(part.FresnelGlow) : "") +
                (part.Unlit ? "|unlit=1" : "");
            int? texIdx = TextureIdx(part.BaseTexture);
            string mat = "{\"name\":\"" + Esc(matName) + "\"" +
                (part.DoubleSided ? ",\"doubleSided\":true" : "") +
                (part.Alpha < 250 ? ",\"alphaMode\":\"BLEND\"" : "") +
                ",\"pbrMetallicRoughness\":{\"baseColorFactor\":[" +
                F((float)Lin(part.Base.R)) + "," + F((float)Lin(part.Base.G)) +
                "," + F((float)Lin(part.Base.B)) + "," + F(part.Alpha / 255f) +
                "],\"metallicFactor\":" + F(part.Metallic) +
                ",\"roughnessFactor\":" + F(part.Roughness) +
                (texIdx != null
                    ? ",\"baseColorTexture\":{\"index\":" + texIdx + "}" : "") +
                "}" +
                (part.EmissiveStrength > 0
                    ? ",\"emissiveFactor\":[" +
                      F(part.Emissive.R / 255f * Math.Min(1f, part.EmissiveStrength)) + "," +
                      F(part.Emissive.G / 255f * Math.Min(1f, part.EmissiveStrength)) + "," +
                      F(part.Emissive.B / 255f * Math.Min(1f, part.EmissiveStrength)) + "]"
                    : "") + "}";
            materials.Add(mat);
            primitives.Add("{\"attributes\":{\"POSITION\":" + posAcc +
                (normAcc >= 0 ? ",\"NORMAL\":" + normAcc : "") +
                (uvAcc >= 0 ? ",\"TEXCOORD_0\":" + uvAcc : "") +
                "},\"indices\":" + idxAcc +
                ",\"material\":" + (materials.Count - 1) + "}");
        }
        var binBytes = bin.ToArray();
        string json = "{\"asset\":{\"version\":\"2.0\",\"generator\":\"JarvisNew\"}," +
            "\"scene\":0,\"scenes\":[{\"nodes\":[0]}]," +
            "\"nodes\":[{\"mesh\":0,\"name\":\"" + Esc(mesh.Name) + "\"}]," +
            "\"meshes\":[{\"name\":\"" + Esc(mesh.Name) +
            "\",\"primitives\":[" + string.Join(",", primitives) + "]}]," +
            "\"materials\":[" + string.Join(",", materials) + "]," +
            (images.Count > 0
                ? "\"images\":[" + string.Join(",", images) +
                  "],\"textures\":[" + string.Join(",", textures) + "],"
                : "") +
            "\"buffers\":[{\"byteLength\":" + binBytes.Length + "}]," +
            "\"bufferViews\":[" + string.Join(",", views) + "]," +
            "\"accessors\":[" + string.Join(",", accessors) + "]}";
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        int jsonPad = (4 - jsonBytes.Length % 4) % 4;
        int binPad = (4 - binBytes.Length % 4) % 4;
        using var fs = File.Create(path);
        void W(byte[] b) => fs.Write(b, 0, b.Length);
        void WI(int i) => W(BitConverter.GetBytes(i));
        W(Encoding.ASCII.GetBytes("glTF")); WI(2);
        WI(12 + 8 + jsonBytes.Length + jsonPad + 8 + binBytes.Length + binPad);
        WI(jsonBytes.Length + jsonPad); W(Encoding.ASCII.GetBytes("JSON")); W(jsonBytes);
        for (int i = 0; i < jsonPad; i++) fs.WriteByte((byte)' ');
        WI(binBytes.Length + binPad); W(Encoding.ASCII.GetBytes("BIN\0")); W(binBytes);
        for (int i = 0; i < binPad; i++) fs.WriteByte(0);
    }
}

public sealed class ModelStore
{
    public string Dir { get; }
    readonly string[] _allowedRoots;
    public ModelStore(string? dir = null, string[]? allowedRoots = null)
    {
        Dir = dir ?? Path.Combine(JarvisCore.DataDir, "models");
        _allowedRoots = allowedRoots ?? new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Dir,
        };
    }
    public void EnsureSamples()
    {
        Directory.CreateDirectory(Dir);
        foreach (var name in new[] { "rocket", "car", "heart" })
        {
            string p = Path.Combine(Dir, "sample-" + name + ".glb");
            // regenerate old single-colour samples with new writer
            if (!File.Exists(p) || new FileInfo(p).Length < 30000)
                try { GltfLoader.WriteGlb(MeshLibrary.Build(name), p); } catch { }
        }
    }
    public string[] List()
    {
        EnsureSamples();
        var files = Directory.GetFiles(Dir).AsEnumerable();
        string lib = Path.Combine(Dir, "library");
        if (Directory.Exists(lib))
            files = files.Concat(Directory.GetFiles(lib)
                .Select(f => "library/" + Path.GetFileName(f)));
        return files
            .Where(f => f.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Contains('/') ? f : Path.GetFileName(f))
            .Where(n => n != null).Cast<string>()
            .OrderBy(n => n).ToArray();
    }
    // v2.8 downloaded web models (models\library\<name>.glb)
    public string[] LibraryNames()
    {
        string lib = Path.Combine(Dir, "library");
        if (!Directory.Exists(lib)) return Array.Empty<string>();
        return Directory.GetFiles(lib, "*.glb")
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .OrderBy(n => n).ToArray();
    }
    public (bool ok, string msg, string? savedPath) Import(string rawPath)
    {
        string path = rawPath.Trim().Trim('"', '\'');
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext != ".glb" && ext != ".gltf") return (false, "Only .glb or .gltf models, Sir.", null);
        if (!File.Exists(path)) return (false, "File not found: " + path, null);
        string full = Path.GetFullPath(path);
        bool allowed = _allowedRoots.Any(r => r.Length > 0 &&
            full.StartsWith(Path.GetFullPath(r).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        if (!allowed) return (false, "Import only from Desktop, Downloads, Documents or Pictures, Sir.", null);
        long size = new FileInfo(full).Length;
        if (size > 50 * 1024 * 1024) return (false, "Model too big (max 50 MB), Sir.", null);
        EnsureSamples();
        string dest = Path.Combine(Dir, Path.GetFileName(full));
        int n = 2;
        while (File.Exists(dest) && !string.Equals(dest, full, StringComparison.OrdinalIgnoreCase))
            dest = Path.Combine(Dir, Path.GetFileNameWithoutExtension(full) + "-" + n++ + ext);
        if (!string.Equals(dest, full, StringComparison.OrdinalIgnoreCase))
            File.Copy(full, dest);
        return (true, $"Imported {Path.GetFileName(dest)} ({size / 1024} KB) to hologram models, Sir.", dest);
    }
    public string? Find(string name)
    {
        EnsureSamples();
        string want = name.Trim().ToLowerInvariant().Replace(" ", "-");
        return List().Select(f => Path.Combine(Dir, f.Replace('/', Path.DirectorySeparatorChar)))
            .FirstOrDefault(f =>
            Path.GetFileNameWithoutExtension(f).ToLowerInvariant() == want ||
            Path.GetFileNameWithoutExtension(f).ToLowerInvariant().Replace("sample-", "") == want ||
            Path.GetFileName(f).ToLowerInvariant() == want);
    }
}
