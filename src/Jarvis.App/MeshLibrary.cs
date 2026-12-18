using System.Numerics;
using System.Text;
using System.Text.Json;
using Windows.UI;
using SixLabors.ImageSharp.Processing;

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
    public (float r, float g, float b, float a) Sample(float u, float v)
    {
        if (Width == 0 || Height == 0) return (1, 1, 1, 1);
        u -= MathF.Floor(u); v -= MathF.Floor(v);
        int x = Math.Min(Width - 1, (int)(u * Width));
        int y = Math.Min(Height - 1, (int)(v * Height));
        int o = (y * Width + x) * 4;
        return (Rgba[o] / 255f, Rgba[o + 1] / 255f, Rgba[o + 2] / 255f, Rgba[o + 3] / 255f);
    }
}

public sealed class MeshPart
{
    public string Name = "";
    public Color Base;
    public byte Alpha = 235;
    public bool DoubleSided;
    // v3.0 PBR material (glTF metallic/roughness + emissive + textures)
    public float Metallic, Roughness = 0.55f;
    public Color Emissive; public float EmissiveStrength;
    public string MaterialName = "";
    public DecodedTexture? BaseTexture, NormalTexture, MetalRoughTexture;
    public readonly List<Vector3> V = new();
    public readonly List<Vector3> N = new();   // per-vertex normals (smooth)
    public readonly List<Vector2> UV = new();  // per-vertex UVs
    public readonly List<(int a, int b, int c)> T = new();
    // v3.2 pooled render scratch (no per-frame array allocations)
    public Vector3[]? RTVerts, RTNorms;
    public Vector2[]? RTPos;
    public (float r, float g, float b)[]? RTCols;
    Vector3? _center;
    public Vector3 Center => _center ??= V.Count == 0 ? Vector3.Zero
        : V.Aggregate(Vector3.Zero, (s, v) => s + v) / V.Count;
    // Smooth normals: weld duplicated vertices by position, average face
    // normals. Sharp parts (glass panels, boxes) keep a crease threshold
    // via face-normal weighting; result is visibly smooth on curved forms.
    public void ComputeSmoothNormals()
    {
        N.Clear();
        var acc = new Dictionary<(int, int, int), Vector3>();
        (int, int, int) Key(Vector3 v) => ((int)Math.Round(v.X * 4000),
            (int)Math.Round(v.Y * 4000), (int)Math.Round(v.Z * 4000));
        foreach (var t in T)
        {
            var fn = Vector3.Cross(V[t.b] - V[t.a], V[t.c] - V[t.a]);
            foreach (int i in new[] { t.a, t.b, t.c })
            {
                var k = Key(V[i]);
                acc[k] = acc.TryGetValue(k, out var cur) ? cur + fn : fn;
            }
        }
        foreach (var v in V)
        {
            var n = acc.TryGetValue(Key(v), out var a) && a.LengthSquared() > 1e-12f
                ? Vector3.Normalize(a) : Vector3.UnitZ;
            N.Add(n);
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
    // quality the user accepted); decimated clones are used only while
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
        for (int i = 0; i < pts.Length; i++)
        {
            float pick = (float)rnd.NextDouble() * total, acc = 0;
            var chosen = tris[^1];
            foreach (var tr in tris) { acc += tr.area; if (pick <= acc) { chosen = tr; break; } }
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
        foreach (var p in Parts) if (p.N.Count != p.V.Count) p.ComputeSmoothNormals();
        return this;
    }
}

// Part builder with primitives. Winding is outward so backface culling works.
public sealed class PartBuilder
{
    public readonly MeshPart Part;
    public PartBuilder(string name, Color color, byte alpha = 235, bool doubleSided = false)
    {
        Part = new MeshPart { Name = name, Base = color, Alpha = alpha, DoubleSided = doubleSided };
        // v3.0 material inference by part name (PBR metallic/roughness)
        string n = name.ToLowerInvariant();
        (Part.Metallic, Part.Roughness) =
            n.Contains("glass") || n.Contains("window") || n.Contains("visor") || n.Contains("cabin")
                ? (0.1f, 0.08f)
            : n.Contains("chrome") || n.Contains("hub") || n.Contains("rim") || n.Contains("spoke")
                || n.Contains("blade") || n.Contains("silver") || n.Contains("metal")
                || n.Contains("grille") || n.Contains("exhaust") || n.Contains("mirror")
                ? (0.9f, 0.28f)
            : n.Contains("body") || n.Contains("paint") || n.Contains("roof") || n.Contains("tank")
                || n.Contains("fender") || n.Contains("spoiler") || n.Contains("door")
                ? (0.35f, 0.32f)
            : n.Contains("tire") || n.Contains("tyre") || n.Contains("wheel") || n.Contains("rubber")
                || n.Contains("grip") || n.Contains("seat")
                ? (0.0f, 0.92f)
            : n.Contains("gold") ? (1.0f, 0.32f)
            : n.Contains("wood") || n.Contains("trunk") || n.Contains("walls") || n.Contains("roof tile")
                ? (0.0f, 0.85f)
            : (0.15f, 0.55f);
        if (n.Contains("light") || n.Contains("eye") || n.Contains("bulb") ||
            n.Contains("lamp") || n.Contains("flame") || n.Contains("led") ||
            n.Contains("chest") || n.Contains("mouth"))
        { Part.Emissive = color; Part.EmissiveStrength = 0.85f; Part.Roughness = 0.25f; }
        if (n.Contains("glass") || n.Contains("window") || n.Contains("visor") || n.Contains("cabin"))
            Part.Alpha = Math.Min(alpha, (byte)165);
    }
    public PartBuilder Material(float metallic, float roughness, byte? alpha = null)
    { Part.Metallic = metallic; Part.Roughness = roughness;
      if (alpha != null) Part.Alpha = alpha.Value; return this; }

    int Add(Vector3 v) { Part.V.Add(v); return Part.V.Count - 1; }
    public PartBuilder Tri(Vector3 a, Vector3 b, Vector3 c)
    { int i = Add(a), j = Add(b), k = Add(c); Part.T.Add((i, j, k)); return this; }
    public PartBuilder Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    { Tri(a, b, c); Tri(a, c, d); return this; }

    static Vector3 Xf(Vector3 v, Matrix4x4 m) => Vector3.Transform(v, m);

    public PartBuilder Box(Vector3 center, Vector3 size, float rotX = 0, float rotY = 0, float rotZ = 0)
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

    public PartBuilder Cylinder(Vector3 p1, Vector3 p2, float r1, float r2 = -1, int seg = 18, bool caps = true)
    {
        if (r2 < 0) r2 = r1;
        var axis = p2 - p1; var (u, v) = Basis(axis);
        for (int i = 0; i < seg; i++)
        {
            float a0 = i * MathF.Tau / seg, a1 = (i + 1) * MathF.Tau / seg;
            var d0 = u * MathF.Cos(a0) + v * MathF.Sin(a0);
            var d1 = u * MathF.Cos(a1) + v * MathF.Sin(a1);
            Quad(p1 + d0 * r1, p1 + d1 * r1, p2 + d1 * r2, p2 + d0 * r2);
            if (caps)
            {
                if (r1 > 0.001f) Tri(p1, p1 + d1 * r1, p1 + d0 * r1);
                if (r2 > 0.001f) Tri(p2, p2 + d0 * r2, p2 + d1 * r2);
            }
        }
        return this;
    }
    public PartBuilder Cone(Vector3 baseC, Vector3 tip, float r, int seg = 18)
        => Cylinder(baseC, tip, r, 0.001f, seg);

    public PartBuilder Sphere(Vector3 center, float r, int seg = 20, int rings = 14, Vector3 scale = default)
    {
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

    public PartBuilder Torus(Vector3 center, float bigR, float smallR, int seg = 28, int sides = 10,
                             float rotX = 0, float rotY = 0, float rotZ = 0, float arc = MathF.Tau)
    {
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
    public PartBuilder Extrude(Vector2[] pts, float depth, Vector3 center, float rotZ = 0)
    {
        var m = Matrix4x4.CreateRotationZ(rotZ) * Matrix4x4.CreateTranslation(center);
        Vector3 F(Vector2 p, float z) => Xf(new Vector3(p.X, p.Y, z), m);
        var cen = new Vector2(pts.Average(p => p.X), pts.Average(p => p.Y));
        for (int i = 0; i < pts.Length; i++)
        {
            var a = pts[i]; var b = pts[(i + 1) % pts.Length];
            Tri(F(cen, depth / 2), F(a, depth / 2), F(b, depth / 2));       // front
            Tri(F(cen, -depth / 2), F(b, -depth / 2), F(a, -depth / 2));    // back
            Quad(F(a, -depth / 2), F(b, -depth / 2), F(b, depth / 2), F(a, depth / 2));
        }
        return this;
    }

    // Lathe profile (radius, y) around Y axis.
    public PartBuilder Lathe((float r, float y)[] profile, Vector3 center, int seg = 22)
    {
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
                                  float rotX = 0, float rotY = 0, float rotZ = 0, int sub = 3)
    {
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
                            int around = 36)
    {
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

    public PartBuilder Tube(Vector3[] pts, float r, int seg = 12)
    {
        for (int i = 0; i < pts.Length - 1; i++) Cylinder(pts[i], pts[i + 1], r, r, seg, caps: false);
        foreach (var p in pts) Sphere(p, r, 10, 8);
        return this;
    }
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
        return mesh.Normalized();
    }
    static PartBuilder B(string n, Color c, byte a = 235, bool ds = false) => new(n, c, a, ds);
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
            lights.Sphere(V(1.33f,0.02f,lz),0.045f,16,12);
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
            exhaust.Cylinder(V(-1.38f,-0.34f,ez),V(-1.24f,-0.34f,ez),0.055f,0.06f,20);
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
                brakes.Cylinder(V(wx,-0.42f,wz-0.035f),V(wx,-0.42f,wz+0.035f),0.14f,0.14f,28);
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
        var body = B("body", White).Cylinder(V(0, -0.75f), V(0, 0.55f), 0.34f, 0.34f, 24)
            .Sphere(V(0, -0.75f), 0.34f, 24, 10, V(1, 0.45f, 1));
        var nose = B("nose", Red).Cone(V(0, 0.55f), V(0, 1.25f), 0.34f, 24);
        var band = B("band", Orange).Cylinder(V(0, 0.42f), V(0, 0.56f), 0.355f, 0.355f, 24);
        var window = B("window", DeepBlue).Sphere(V(0, 0.12f, 0.30f), 0.15f, 18, 12, V(1, 1, 0.55f));
        var rim = B("rim", Gold).Torus(V(0, 0.12f, 0.34f), 0.155f, 0.028f, 24, 8);
        var fins = B("fins", Red);
        for (int i = 0; i < 3; i++)
        {
            float a = i * MathF.Tau / 3 + 0.5f;
            var dir = V(MathF.Cos(a), 0, MathF.Sin(a));
            var side = V(-MathF.Sin(a), 0, MathF.Cos(a));
            var p0 = dir * 0.30f + V(0, -0.25f); var p1 = dir * 0.72f + V(0, -0.95f);
            var p2 = dir * 0.30f + V(0, -0.85f);
            fins.Quad(p0 - side * 0.035f, p1 - side * 0.035f, p2 - side * 0.035f, p2 - side * 0.035f);
            fins.Tri(p0 + side * 0.035f, p2 + side * 0.035f, p1 + side * 0.035f);
            fins.Quad(p0 - side * 0.035f, p0 + side * 0.035f, p1 + side * 0.035f, p1 - side * 0.035f);
            fins.Quad(p1 - side * 0.035f, p1 + side * 0.035f, p2 + side * 0.035f, p2 - side * 0.035f);
        }
        var flame = B("flame", Orange, 200).Cone(V(0, -1.28f), V(0, -0.82f), 0.20f, 18);
        var flameCore = B("flame core", Amber, 220).Cone(V(0, -1.12f), V(0, -0.82f), 0.11f, 14);
        return M("rocket", body, nose, band, window, rim, fins, flame, flameCore);
    }

    static Mesh Plane()
    {
        var fus = B("fuselage", White).Cylinder(V(-1.05f, 0), V(0.75f, 0), 0.24f, 0.24f, 22)
            .Sphere(V(-1.05f, 0), 0.24f, 18, 12, V(0.8f, 1, 1));
        var nose = B("nose", Silver).Cone(V(0.75f, 0), V(1.35f, 0), 0.24f, 22);
        var cockpit = B("cockpit", DeepBlue).Sphere(V(0.72f, 0.13f), 0.17f, 16, 10, V(1.3f, 0.75f, 0.95f));
        var stripe = B("stripe", Blue).Cylinder(V(-0.9f, 0.02f), V(0.7f, 0.02f), 0.245f, 0.245f, 22);
        // wings: swept boxes each side
        var wings = B("wings", Silver)
            .Box(V(-0.05f, -0.06f, 0.72f), V(0.62f, 0.05f, 1.15f), rotY: 0.42f)
            .Box(V(-0.05f, -0.06f, -0.72f), V(0.62f, 0.05f, 1.15f), rotY: -0.42f);
        var tail = B("tail", Blue)
            .Box(V(-1.12f, 0.28f), V(0.42f, 0.55f, 0.05f), rotZ: -0.35f)
            .Box(V(-1.08f, 0.05f, 0.34f), V(0.36f, 0.04f, 0.62f), rotY: 0.4f)
            .Box(V(-1.08f, 0.05f, -0.34f), V(0.36f, 0.04f, 0.62f), rotY: -0.4f);
        var engines = B("engines", Dark)
            .Cylinder(V(0.12f, -0.24f, 0.62f), V(0.48f, -0.24f, 0.62f), 0.13f, 0.13f, 16)
            .Cylinder(V(0.12f, -0.24f, -0.62f), V(0.48f, -0.24f, -0.62f), 0.13f, 0.13f, 16);
        return M("plane", fus, nose, cockpit, stripe, wings, tail, engines);
    }

    static Mesh Bike()
    {
        var wheels = B("wheels", Black)
            .Torus(V(-0.85f, -0.45f), 0.42f, 0.09f, 22, 9)
            .Torus(V(0.85f, -0.45f), 0.42f, 0.09f, 22, 9);
        var spokes = B("spokes", Silver);
        foreach (float wx in new[] { -0.85f, 0.85f })
        {
            spokes.Sphere(V(wx, -0.45f), 0.09f, 12, 9);
            for (int i = 0; i < 6; i++)
            {
                float a = i * MathF.PI / 3;
                spokes.Cylinder(V(wx, -0.45f), V(wx + 0.40f * MathF.Cos(a), -0.45f + 0.40f * MathF.Sin(a)), 0.022f, 0.022f, 6, caps: false);
            }
        }
        var frame = B("frame", Orange).Tube(new[]
        {
            V(-0.85f,-0.45f), V(-0.25f,0.18f), V(0.45f,0.22f), V(0.85f,-0.45f),
        }, 0.045f).Tube(new[] { V(-0.25f,0.18f), V(0.05f,-0.42f), V(0.45f,0.22f) }, 0.045f)
         .Tube(new[] { V(0.05f,-0.42f), V(-0.85f,-0.45f) }, 0.04f);
        var seat = B("seat", Dark).Box(V(-0.32f, 0.30f), V(0.42f, 0.09f, 0.20f), rotZ: 0.06f);
        var tank = B("tank", Red).Sphere(V(0.18f, 0.16f), 0.24f, 18, 12, V(1.5f, 0.75f, 0.8f));
        var engine = B("engine", Silver).Box(V(0.05f, -0.38f), V(0.45f, 0.34f, 0.30f));
        var bars = B("handlebar", Dark)
            .Cylinder(V(0.45f, 0.22f), V(0.55f, 0.52f), 0.035f, 0.035f, 8)
            .Cylinder(V(0.55f, 0.52f, -0.34f), V(0.55f, 0.52f, 0.34f), 0.03f, 0.03f, 8)
            .Cylinder(V(0.55f, 0.52f), V(0.85f, -0.45f), 0.04f, 0.04f, 8);
        var lamp = B("lamp", Amber).Sphere(V(0.66f, 0.38f), 0.10f, 14, 10);
        return M("bike", wheels, spokes, frame, seat, tank, engine, bars, lamp);
    }

    static Vector2[] HeartPts(float s = 1)
    {
        var pts = new List<Vector2>();
        for (int i = 0; i < 48; i++)
        {
            double t = i * Math.PI * 2 / 48;
            double x = 16 * Math.Pow(Math.Sin(t), 3);
            double y = 13 * Math.Cos(t) - 5 * Math.Cos(2 * t) - 2 * Math.Cos(3 * t) - Math.Cos(4 * t);
            pts.Add(new Vector2((float)(x / 17 * s), (float)(y / 17 * s)));
        }
        pts.Reverse();
        return pts.ToArray();
    }
    static Mesh Heart() => M("heart",
        B("heart", Red).Extrude(HeartPts(), 0.55f, V(0, 0.05f)),
        B("shine", Pink).Sphere(V(-0.38f, 0.42f, 0.30f), 0.16f, 14, 10, V(1, 1.4f, 0.4f)));

    static Mesh Earth()
    {
        var ocean = B("ocean", Blue).Sphere(V(0, 0), 1.0f, 24, 17);
        var land = B("land", C(38, 138, 68));
        var rnd = new Random(5);
        // continent patches: small flattened discs hugging the surface
        var spots = new[]
        {
            (0.5f,0.45f,0.75f), (-0.55f,0.25f,0.78f), (0.15f,-0.45f,0.85f),
            (-0.25f,0.72f,0.55f), (0.85f,-0.15f,0.42f), (-0.85f,-0.35f,0.35f),
            (0.35f,0.15f,-0.9f), (-0.45f,-0.55f,-0.65f), (0.7f,0.55f,-0.4f),
            (-0.1f,-0.8f,0.5f), (0.9f,0.3f,-0.2f),
        };
        foreach (var (x, y, z) in spots)
        {
            var dir = Vector3.Normalize(V(x, y, z));
            var tangent = Vector3.Normalize(Vector3.Cross(dir, Vector3.UnitY) + V(0.01f, 0.2f, 0));
            var tangent2 = Vector3.Cross(dir, tangent);
            for (int k = 0; k < 6; k++)
            {
                var off = tangent * (rnd.NextSingle() - 0.5f) * 0.55f
                        + tangent2 * (rnd.NextSingle() - 0.5f) * 0.55f;
                var d2 = Vector3.Normalize(dir + off);
                float r = 0.13f + rnd.NextSingle() * 0.13f;
                land.Cylinder(d2 * 0.93f, d2 * 1.005f, r, r * 0.90f, 10);
            }
        }
        var ice = B("ice", White)
            .Sphere(V(0, 0.94f), 0.42f, 18, 10, V(1, 0.35f, 1))
            .Sphere(V(0, -0.94f), 0.48f, 18, 10, V(1, 0.35f, 1));
        var ring = B("orbit ring", Amber, 160).Torus(V(0, 0), 1.28f, 0.016f, 48, 6, rotX: 1.25f, rotZ: 0.3f);
        var moon = B("moon", Silver).Sphere(V(1.15f, 0.62f, 0.35f), 0.17f, 16, 12);
        return M("earth", ocean, land, ice, ring, moon);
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
        var ridge = B("ridge", C(100,28,26)).Cylinder(V(0,1.05f,-0.76f),V(0,1.05f,0.76f),0.055f,0.055f,16);
        var gutters = B("gutters metal", Silver);
        foreach (float gx in new[]{-0.97f,0.97f})
            gutters.Cylinder(V(gx,0.30f,-0.76f),V(gx,0.30f,0.76f),0.035f,0.035f,14);
        var door = B("door wood", Brown).RoundedBox(V(-0.34f,-0.45f,0.64f),V(0.38f,0.62f,0.07f),0.03f);
        var doorPanels = B("door panels", C(105,64,34));
        foreach (float py in new[]{-0.30f,-0.58f})
            doorPanels.Box(V(-0.34f,py,0.69f),V(0.26f,0.20f,0.02f));
        var knob = B("knob gold", Gold).Sphere(V(-0.20f,-0.45f,0.70f),0.038f,14,10);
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
            pillars.Cylinder(V(px,-0.78f,1.05f),V(px,-0.02f,1.05f),0.045f,0.045f,16);
        var steps = B("steps", C(150,148,140));
        for (int i=0;i<3;i++)
            steps.Box(V(-0.34f,-0.86f+i*0.09f,1.02f-i*0.13f),V(0.62f,0.09f,0.30f));
        var basePart = B("garden base", DarkGreen).RoundedBox(V(0,-0.95f),V(2.15f,0.14f,1.95f),0.05f);
        var path = B("path", C(175,170,158)).Box(V(-0.34f,-0.87f,1.35f),V(0.42f,0.03f,0.75f));
        var bushes = B("bushes", Green);
        foreach (var bp in new[]{V(0.72f,-0.72f,0.72f),V(-0.85f,-0.74f,0.55f),V(0.85f,-0.74f,-0.5f)})
            bushes.Sphere(bp,0.20f,24,16,V(1.2f,0.75f,1));
        return M("house", walls, foundation, roof, tiles, ridge, gutters, door,
                 doorPanels, knob, frames, glass, chimney, chimneyCap, porch,
                 pillars, steps, basePart, path, bushes);
    }

    static Mesh Tree()
    {
        var trunk = B("trunk", Brown).Cylinder(V(0, -1.0f), V(0, -0.1f), 0.17f, 0.12f, 14)
            .Cylinder(V(0, -0.35f), V(0.42f, 0.15f, 0.1f), 0.07f, 0.045f, 10)
            .Cylinder(V(0, -0.25f), V(-0.40f, 0.22f, -0.08f), 0.07f, 0.045f, 10);
        var leaves = B("leaves", Green)
            .Sphere(V(0, 0.55f), 0.72f, 18, 13)
            .Sphere(V(0.52f, 0.28f, 0.18f), 0.48f, 18, 13)
            .Sphere(V(-0.50f, 0.34f, -0.12f), 0.50f, 18, 13)
            .Sphere(V(0.05f, 1.02f, -0.05f), 0.48f, 18, 13);
        var dark = B("leaves dark", DarkGreen)
            .Sphere(V(-0.28f, 0.72f, 0.42f), 0.40f, 16, 12)
            .Sphere(V(0.42f, 0.78f, -0.35f), 0.38f, 16, 12);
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
        B("body", Dark).Box(V(0, 0), V(0.78f, 1.6f, 0.10f)),
        B("screen", Cyan).Box(V(0, 0.02f, 0.06f), V(0.68f, 1.42f, 0.03f)),
        B("camera", Black).Sphere(V(0, 0.68f, 0.085f), 0.035f, 10, 8),
        B("bar", White).Box(V(0, -0.62f, 0.085f), V(0.30f, 0.035f, 0.02f)),
        B("icon", Orange).Sphere(V(0, 0.25f, 0.085f), 0.13f, 16, 12, V(1, 1, 0.35f)));

    static Mesh Laptop() => M("laptop",
        B("base", Silver).Box(V(0, -0.55f, 0.12f), V(1.7f, 0.09f, 1.15f)),
        B("keys", Dark).Box(V(0, -0.50f, 0.02f), V(1.45f, 0.03f, 0.62f)),
        B("pad", C(160, 165, 175)).Box(V(0, -0.50f, 0.48f), V(0.55f, 0.03f, 0.34f)),
        B("lid", Dark).Box(V(0, 0.12f, -0.52f), V(1.7f, 1.25f, 0.08f), rotX: -0.22f),
        B("screen", Cyan).Box(V(0, 0.14f, -0.46f), V(1.52f, 1.08f, 0.03f), rotX: -0.22f),
        B("logo", Orange).Sphere(V(0, 0.18f, -0.42f), 0.14f, 16, 12, V(1, 1, 0.3f)));

    static Mesh Chair()
    {
        var seat = B("seat", Brown).Box(V(0, -0.05f, 0.05f), V(0.95f, 0.12f, 0.9f));
        var back = B("back", Brown).Box(V(0, 0.55f, -0.42f), V(0.95f, 1.05f, 0.11f), rotX: 0.10f);
        var cushion = B("cushion", Orange).Box(V(0, 0.05f, 0.08f), V(0.82f, 0.10f, 0.76f));
        var legs = B("legs", Dark);
        foreach (float lx in new[] { -0.4f, 0.4f })
            foreach (float lz in new[] { -0.32f, 0.42f })
                legs.Cylinder(V(lx, -0.95f, lz), V(lx, -0.1f, lz), 0.05f, 0.05f, 10);
        return M("chair", seat, back, cushion, legs);
    }

    static Mesh Table()
    {
        var top = B("top", Brown).Box(V(0, 0.42f), V(1.9f, 0.12f, 1.1f));
        var legs = B("legs", Dark);
        foreach (float lx in new[] { -0.82f, 0.82f })
            foreach (float lz in new[] { -0.42f, 0.42f })
                legs.Cylinder(V(lx, -0.85f, lz), V(lx, 0.38f, lz), 0.06f, 0.06f, 10);
        var shelf = B("shelf", C(105, 66, 38)).Box(V(0, -0.45f), V(1.65f, 0.07f, 0.9f));
        var book = B("book", Blue).Box(V(-0.45f, 0.56f, 0.1f), V(0.5f, 0.09f, 0.36f), rotY: 0.3f);
        var mug = B("mug", Red).Cylinder(V(0.5f, 0.48f, -0.15f), V(0.5f, 0.72f, -0.15f), 0.11f, 0.095f, 16);
        return M("table", top, legs, shelf, book, mug);
    }

    static Mesh Cup() => M("cup",
        B("cup", White).Lathe(new[] { (0.02f,-0.55f), (0.34f,-0.55f), (0.42f,-0.2f), (0.46f,0.35f), (0.44f,0.42f), (0.38f,0.42f), (0.36f,0.1f) }, V(0, 0)),
        B("coffee", Brown).Cylinder(V(0, 0.34f), V(0, 0.38f), 0.38f, 0.38f, 22),
        B("handle", White).Torus(V(0.58f, -0.02f), 0.27f, 0.055f, 24, 10),
        B("saucer", Silver).Lathe(new[] { (0.02f,-0.68f), (0.55f,-0.66f), (0.72f,-0.56f), (0.74f,-0.52f), (0.5f,-0.58f) }, V(0, 0)),
        B("band", Orange).Cylinder(V(0, -0.12f), V(0, 0.08f), 0.445f, 0.455f, 24, caps: false));

    static Mesh Key() => M("key",
        B("ring", Gold).Torus(V(-0.72f, 0.25f), 0.42f, 0.10f, 30, 12),
        B("shaft", Gold).Cylinder(V(-0.35f, 0.25f), V(1.05f, 0.25f), 0.10f, 0.10f, 16),
        B("collar", C(205, 150, 40)).Cylinder(V(-0.28f, 0.25f), V(-0.10f, 0.25f), 0.16f, 0.16f, 16),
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
        B("inner", Blue).Extrude(ShieldPts(0.95f), 0.26f, V(0, 0.08f)),
        B("star", Gold).Extrude(StarPts(0.42f), 0.34f, V(0, 0.18f)));
    static Mesh Star() => M("star",
        B("star", Gold).Extrude(StarPts(1.05f), 0.34f, V(0, 0)),
        B("core", Amber).Sphere(V(0, 0, 0.2f), 0.16f, 14, 10));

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
        var pin = B("pin", Red).Sphere(V(0, 0, 0.14f), 0.07f, 12, 9);
        return M("clock", rim, face, ticks, hands, pin);
    }

    static Mesh MusicNote() => M("music note",
        B("head", Purple).Sphere(V(-0.35f, -0.62f), 0.34f, 20, 14, V(1.25f, 0.85f, 0.7f)),
        B("stem", Purple).Cylinder(V(0.02f, -0.62f), V(0.02f, 0.85f), 0.07f, 0.07f, 12),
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
        B("grip", Brown).Cylinder(V(0, -0.95f), V(0, -0.38f), 0.085f, 0.085f, 14),
        B("pommel", Gold).Sphere(V(0, -1.05f), 0.14f, 16, 12));

    // v3.0 detailed robot: rounded shell, visor, joint spheres,
    // articulated arms/fingers, chest panel, vents, backpack, toe feet.
    static Mesh Robot()
    {
        var head = B("head paint", Silver).RoundedBox(V(0,0.74f),V(0.80f,0.64f,0.64f),0.14f);
        var visor = B("visor glass", Dark).RoundedBox(V(0,0.76f,0.30f),V(0.64f,0.40f,0.10f),0.05f);
        var eyes = B("eyes led", Cyan).Sphere(V(-0.16f,0.84f,0.36f),0.075f,20,14)
            .Sphere(V(0.16f,0.84f,0.36f),0.075f,20,14);
        var mouth = B("mouth led", Cyan);
        for (int i=0;i<4;i++) mouth.Box(V(-0.12f+i*0.08f,0.64f,0.36f),V(0.045f,0.03f,0.02f));
        var antenna = B("antenna metal", Dark).Cylinder(V(0,1.06f),V(0,1.34f),0.028f,0.028f,12);
        var bulb = B("bulb led", Red).Sphere(V(0,1.40f),0.09f,20,14);
        var ears = B("ear discs", Orange);
        foreach (float ex in new[]{-0.44f,0.44f})
        {
            ears.Cylinder(V(ex-0.06f*Math.Sign(ex),0.74f),V(ex+0.06f*Math.Sign(ex),0.74f),0.14f,0.14f,24);
            ears.Sphere(V(ex+0.07f*Math.Sign(ex),0.74f),0.055f,16,12);
        }
        var neck = B("neck metal", Dark).Cylinder(V(0,0.34f),V(0,0.48f),0.16f,0.16f,24);
        var body = B("body paint", Blue).RoundedBox(V(0,-0.06f),V(0.94f,0.86f,0.64f),0.16f);
        var chestPanel = B("chest panel", DeepBlue).RoundedBox(V(0,0.02f,0.31f),V(0.62f,0.58f,0.08f),0.05f);
        var chest = B("chest light led", Amber).Sphere(V(0,0.14f,0.37f),0.16f,24,16,V(1,1,0.45f));
        var buttons = B("buttons led", Cyan);
        foreach (float bx in new[]{-0.18f,0f,0.18f})
            buttons.Sphere(V(bx,-0.16f,0.36f),0.045f,16,12);
        var vents = B("vents", Dark);
        for (int i=0;i<4;i++) vents.Box(V(0,-0.30f-i*0.055f,0.33f),V(0.44f,0.025f,0.03f));
        var backpack = B("backpack", Dark).RoundedBox(V(0,-0.02f,-0.42f),V(0.66f,0.72f,0.24f),0.08f);
        var packLights = B("pack lights led", Green);
        foreach (float py in new[]{0.16f,0f,-0.16f})
            packLights.Sphere(V(0.20f,py,-0.55f),0.04f,14,10);
        var arms = B("arms paint", Silver); var joints = B("joints metal", Dark);
        var hands = B("hands", Dark);
        foreach (float sx in new[]{-1f,1f})
        {
            joints.Sphere(V(sx*0.52f,0.26f),0.17f,24,16);
            arms.Tube(new[]{V(sx*0.52f,0.26f),V(sx*0.72f,-0.08f)},0.115f);
            joints.Sphere(V(sx*0.72f,-0.08f),0.13f,22,15);
            arms.Tube(new[]{V(sx*0.72f,-0.08f),V(sx*0.80f,-0.42f)},0.10f);
            hands.Sphere(V(sx*0.81f,-0.50f),0.13f,20,14,V(1,1.15f,1));
            for (int f=0;f<3;f++)
                hands.Tube(new[]{V(sx*0.81f+(f-1)*0.07f,-0.60f,0.03f),
                                 V(sx*0.81f+(f-1)*0.09f,-0.74f,0.06f)},0.028f);
        }
        var hips = B("hips", Dark).RoundedBox(V(0,-0.54f),V(0.70f,0.20f,0.52f),0.07f);
        var legs = B("legs paint", Silver); var feet = B("feet", Dark);
        foreach (float sx in new[]{-0.26f,0.26f})
        {
            joints.Sphere(V(sx,-0.62f),0.14f,22,15);
            legs.Tube(new[]{V(sx,-0.62f),V(sx,-0.88f)},0.115f);
            feet.RoundedBox(V(sx,-0.98f,0.10f),V(0.36f,0.13f,0.56f),0.05f);
            feet.RoundedBox(V(sx,-0.96f,0.40f),V(0.34f,0.10f,0.16f),0.04f);
        }
        return M("robot", head, visor, eyes, mouth, antenna, bulb, ears, neck,
                 body, chestPanel, chest, buttons, vents, backpack, packLights,
                 arms, joints, hands, hips, legs, feet);
    }

    static Mesh TajMahal()
    {
        var marble = Cream; var shade = C(215, 200, 178);
        var platform = B("platform", shade).Box(V(0, -0.88f), V(2.2f, 0.22f, 1.5f));
        var hall = B("hall", marble).Box(V(0, -0.38f), V(1.25f, 0.85f, 1.05f));
        var arch = B("arch", Dark).Box(V(0, -0.48f, 0.54f), V(0.42f, 0.68f, 0.05f))
            .Box(V(-0.45f, -0.48f, 0.54f), V(0.24f, 0.5f, 0.05f))
            .Box(V(0.45f, -0.48f, 0.54f), V(0.24f, 0.5f, 0.05f));
        var dome = B("dome", White).Sphere(V(0, 0.28f), 0.52f, 26, 18, V(1, 1.25f, 1))
            .Cylinder(V(0, 0.02f), V(0, 0.22f), 0.50f, 0.46f, 26);
        var finial = B("finial", Gold).Cone(V(0, 0.88f), V(0, 1.22f), 0.07f, 12)
            .Sphere(V(0, 0.92f), 0.07f, 12, 9);
        var sideDomes = B("side domes", White)
            .Sphere(V(-0.72f, 0.02f), 0.27f, 18, 13, V(1, 1.2f, 1))
            .Sphere(V(0.72f, 0.02f), 0.27f, 18, 13, V(1, 1.2f, 1));
        var minarets = B("minarets", marble);
        var minTops = B("minaret tops", White);
        foreach (float mx in new[] { -1.0f, 1.0f })
            foreach (float mz in new[] { -0.58f, 0.58f })
            {
                minarets.Cylinder(V(mx, -0.78f, mz), V(mx, 0.55f, mz), 0.10f, 0.085f, 14);
                minTops.Sphere(V(mx, 0.62f, mz), 0.15f, 14, 10, V(1, 1.25f, 1));
                minTops.Cone(V(mx, 0.78f, mz), V(mx, 0.95f, mz), 0.045f, 10);
            }
        return M("taj mahal", platform, hall, arch, dome, finial, sideDomes, minarets, minTops);
    }

    static Mesh Dna()
    {
        var strandA = B("strand a", Cyan); var strandB = B("strand b", Orange);
        var rungs = B("rungs", Purple);
        const int n = 22;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)(n - 1);
            float y = -1.05f + t * 2.1f, a = t * MathF.Tau * 2.2f;
            var pa = V(0.45f * MathF.Cos(a), y, 0.45f * MathF.Sin(a));
            var pb = V(-0.45f * MathF.Cos(a), y, -0.45f * MathF.Sin(a));
            strandA.Sphere(pa, 0.105f, 8, 6);
            strandB.Sphere(pb, 0.105f, 8, 6);
            if (i % 2 == 0) rungs.Cylinder(pa, pb, 0.035f, 0.035f, 8, caps: false);
        }
        return M("dna", strandA, strandB, rungs);
    }

    static Mesh Cube() => M("cube",
        B("cube", Blue).Box(V(0, 0), V(1.35f, 1.35f, 1.35f), rotY: 0.5f, rotX: 0.25f),
        B("core", Amber).Sphere(V(0, 0), 0.30f, 18, 13));
    static Mesh SphereObj() => M("sphere",
        B("sphere", Purple).Sphere(V(0, 0), 1.0f, 24, 17),
        B("ring", Amber, 180).Torus(V(0, 0), 1.3f, 0.03f, 48, 8, rotX: 1.35f, rotZ: 0.3f));
    static Mesh TorusObj() => M("torus",
        B("torus", Cyan).Torus(V(0, 0), 0.85f, 0.34f, 40, 20, rotX: 0.5f),
        B("core", Orange).Sphere(V(0, 0), 0.22f, 16, 12));


    // ---- v2.7 new objects ----
    static Mesh Train()
    {
        var body = B("body", DeepBlue).Box(V(0, 0.05f), V(2.2f, 0.75f, 0.8f));
        var stripe = B("stripe", Cyan).Box(V(0, -0.12f, 0.41f), V(2.2f, 0.14f, 0.02f))
            .Box(V(0, -0.12f, -0.41f), V(2.2f, 0.14f, 0.02f));
        var wins = B("windows", GlassBlue);
        for (int i = 0; i < 6; i++)
            wins.Box(V(-0.88f + i * 0.35f, 0.22f, 0.41f), V(0.24f, 0.28f, 0.02f))
                .Box(V(-0.88f + i * 0.35f, 0.22f, -0.41f), V(0.24f, 0.28f, 0.02f));
        var nose = B("nose", Silver).Box(V(1.22f, -0.02f), V(0.28f, 0.6f, 0.78f), rotZ: -0.25f);
        var light = B("light", Amber).Sphere(V(1.38f, 0.05f, 0.22f), 0.07f, 12, 9)
            .Sphere(V(1.38f, 0.05f, -0.22f), 0.07f, 12, 9);
        var wheels = B("wheels", Black); var hubs = B("hubs", Silver);
        foreach (float wx in new[] { -0.85f, -0.45f, 0.55f, 0.95f })
            foreach (float wz in new[] { -0.42f, 0.42f })
            { wheels.Torus(V(wx, -0.52f, wz), 0.14f, 0.055f, 14, 8);
              hubs.Cylinder(V(wx, -0.52f, wz - 0.04f), V(wx, -0.52f, wz + 0.04f), 0.08f, 0.08f, 12); }
        var roof = B("roof", Dark).Box(V(0, 0.48f), V(2.0f, 0.12f, 0.7f));
        var pant = B("pantograph", Silver).Tube(new[]{V(-0.3f,0.54f),V(0,0.85f),V(0.3f,0.54f)}, 0.03f);
        return M("train", body, stripe, wins, nose, light, wheels, hubs, roof, pant);
    }
    static Mesh Ship()
    {
        var hullPts = new[]{new Vector2(-1.15f,0.15f),new Vector2(1.25f,0.15f),new Vector2(0.85f,-0.45f),new Vector2(-0.85f,-0.45f)};
        var hull = B("hull", DarkRed).Extrude(hullPts, 0.75f, V(0,0));
        var deck = B("deck", Cream).Box(V(-0.1f, 0.42f), V(1.5f, 0.5f, 0.62f));
        var bridge = B("bridge", White).Box(V(0.35f, 0.82f), V(0.7f, 0.35f, 0.66f));
        var glass = B("glass", GlassBlue).Box(V(0.72f, 0.85f), V(0.04f, 0.22f, 0.55f));
        var funnels = B("funnels", Dark).Cylinder(V(-0.45f,0.65f),V(-0.45f,1.05f),0.13f,0.15f,16)
            .Cylinder(V(-0.05f,0.65f),V(-0.05f,1.05f),0.13f,0.15f,16);
        var bands = B("bands", Red).Cylinder(V(-0.45f,0.95f),V(-0.45f,1.06f),0.155f,0.155f,16)
            .Cylinder(V(-0.05f,0.95f),V(-0.05f,1.06f),0.155f,0.155f,16);
        var ports = B("portholes", Amber);
        for (int i=0;i<7;i++) ports.Sphere(V(-0.9f+i*0.3f,-0.05f,0.39f),0.05f,10,8);
        var mast = B("mast", Silver).Cylinder(V(0.85f,0.15f),V(0.85f,1.1f),0.03f,0.03f,8);
        var flag = B("flag", Cyan).Box(V(0.98f,1.0f),V(0.28f,0.16f,0.02f));
        return M("ship", hull, deck, bridge, glass, funnels, bands, ports, mast, flag);
    }
    static Mesh Helicopter()
    {
        var body = B("body", Orange).Sphere(V(0,0), 0.55f, 22, 15, V(1.45f,0.85f,0.85f));
        var glass = B("glass", GlassBlue).Sphere(V(0.45f,0.08f), 0.42f, 20, 13, V(1.0f,0.8f,0.82f));
        var tail = B("tail", Dark).Cylinder(V(-1.45f,0.18f), V(-0.55f,0.08f), 0.09f, 0.16f, 14);
        var fin = B("fin", Red).Box(V(-1.5f,0.38f), V(0.08f,0.5f,0.05f), rotZ:0.2f);
        var tailRotor = B("tail rotor", Silver).Box(V(-1.52f,0.35f,0.08f), V(0.05f,0.55f,0.03f))
            .Box(V(-1.52f,0.35f,0.08f), V(0.5f,0.05f,0.03f));
        var mast = B("mast", Dark).Cylinder(V(0,0.42f),V(0,0.68f),0.06f,0.06f,10);
        var rotor = B("rotor", Dark).Box(V(0,0.72f),V(2.6f,0.035f,0.16f),rotY:0.4f)
            .Box(V(0,0.72f),V(0.16f,0.035f,2.6f),rotY:0.4f);
        var skids = B("skids", Silver).Cylinder(V(-0.65f,-0.72f,0.38f),V(0.75f,-0.72f,0.38f),0.035f,0.035f,8)
            .Cylinder(V(-0.65f,-0.72f,-0.38f),V(0.75f,-0.72f,-0.38f),0.035f,0.035f,8)
            .Cylinder(V(-0.4f,-0.72f,0.38f),V(-0.3f,-0.42f,0.25f),0.03f,0.03f,8)
            .Cylinder(V(0.5f,-0.72f,0.38f),V(0.4f,-0.42f,0.25f),0.03f,0.03f,8)
            .Cylinder(V(-0.4f,-0.72f,-0.38f),V(-0.3f,-0.42f,-0.25f),0.03f,0.03f,8)
            .Cylinder(V(0.5f,-0.72f,-0.38f),V(0.4f,-0.42f,-0.25f),0.03f,0.03f,8);
        return M("helicopter", body, glass, tail, fin, tailRotor, mast, rotor, skids);
    }
    static Mesh Bus()
    {
        var body = B("body", Gold).Box(V(0,0.05f),V(2.3f,0.95f,0.85f));
        var wins = B("windows", GlassBlue);
        for (int i=0;i<6;i++) wins.Box(V(-0.92f+i*0.37f,0.30f,0.44f),V(0.28f,0.34f,0.02f))
            .Box(V(-0.92f+i*0.37f,0.30f,-0.44f),V(0.28f,0.34f,0.02f));
        var shield = B("windshield", GlassBlue).Box(V(1.16f,0.28f),V(0.03f,0.4f,0.7f));
        var stripe = B("stripe", Dark).Box(V(0,-0.28f,0.44f),V(2.3f,0.12f,0.02f));
        var wheels = B("wheels", Black); var hubs = B("hubs", Silver);
        foreach (float wx in new[]{-0.8f,0.8f}) foreach (float wz in new[]{-0.44f,0.44f})
        { wheels.Torus(V(wx,-0.55f,wz),0.17f,0.07f,16,8);
          hubs.Cylinder(V(wx,-0.55f,wz-0.05f),V(wx,-0.55f,wz+0.05f),0.1f,0.1f,14); }
        var lights = B("lights", Amber).Sphere(V(1.16f,-0.18f,0.28f),0.07f,12,9)
            .Sphere(V(1.16f,-0.18f,-0.28f),0.07f,12,9);
        return M("bus", body, wins, shield, stripe, wheels, hubs, lights);
    }
    static Mesh Truck()
    {
        var cab = B("cab", Blue).Box(V(0.85f,0.02f),V(0.75f,0.85f,0.85f));
        var glass = B("glass", GlassBlue).Box(V(1.24f,0.22f),V(0.03f,0.38f,0.68f))
            .Box(V(0.9f,0.22f,0.44f),V(0.55f,0.36f,0.02f));
        var cargo = B("cargo", White).Box(V(-0.55f,0.18f),V(1.85f,1.15f,0.95f));
        var logo = B("logo", Orange).Sphere(V(-0.55f,0.25f,0.49f),0.28f,18,12,V(1,1,0.25f));
        var wheels = B("wheels", Black); var hubs = B("hubs", Silver);
        foreach (float wx in new[]{-1.05f,-0.65f,0.85f}) foreach (float wz in new[]{-0.46f,0.46f})
        { wheels.Torus(V(wx,-0.62f,wz),0.18f,0.075f,16,8);
          hubs.Cylinder(V(wx,-0.62f,wz-0.05f),V(wx,-0.62f,wz+0.05f),0.1f,0.1f,14); }
        var lights = B("lights", Amber).Sphere(V(1.24f,-0.25f,0.3f),0.07f,12,9)
            .Sphere(V(1.24f,-0.25f,-0.3f),0.07f,12,9);
        return M("truck", cab, glass, cargo, logo, wheels, hubs, lights);
    }
    static Mesh CameraObj() => M("camera",
        B("body", Dark).Box(V(0,0),V(1.5f,0.95f,0.55f)),
        B("grip", Black).Box(V(0.72f,-0.05f),V(0.28f,0.85f,0.62f)),
        B("lens barrel", Black).Cylinder(V(0,0,0.25f),V(0,0,0.75f),0.34f,0.30f,26),
        B("lens ring", Silver).Cylinder(V(0,0,0.68f),V(0,0,0.80f),0.31f,0.31f,26),
        B("lens glass", DeepBlue).Cylinder(V(0,0,0.78f),V(0,0,0.84f),0.24f,0.24f,26),
        B("lens shine", Cyan).Sphere(V(0.09f,0.1f,0.86f),0.07f,12,9),
        B("prism", Dark).Box(V(0,0.58f),V(0.55f,0.28f,0.5f)),
        B("flash", Amber).Box(V(-0.55f,0.38f,0.29f),V(0.3f,0.18f,0.03f)),
        B("dial", Silver).Cylinder(V(-0.6f,0.48f),V(-0.6f,0.62f),0.13f,0.13f,16),
        B("button", Red).Cylinder(V(0.62f,0.48f),V(0.62f,0.60f),0.07f,0.07f,12));
    static Mesh Watch() => M("watch",
        B("strap top", Dark).Box(V(0,0.85f),V(0.42f,0.85f,0.10f)),
        B("strap bottom", Dark).Box(V(0,-0.85f),V(0.42f,0.85f,0.10f)),
        B("case", Silver).Cylinder(V(0,0,-0.10f),V(0,0,0.10f),0.55f,0.55f,32),
        B("face", DeepBlue).Cylinder(V(0,0,0.08f),V(0,0,0.13f),0.47f,0.47f,32),
        B("hands", White).Box(V(0.10f,0.14f,0.15f),V(0.05f,0.38f,0.02f),rotZ:-0.6f)
            .Box(V(-0.14f,0.18f,0.15f),V(0.04f,0.5f,0.02f),rotZ:0.55f),
        B("crown", Gold).Cylinder(V(0.55f,0),V(0.68f,0),0.09f,0.09f,12),
        B("dot", Cyan).Sphere(V(0,0,0.16f),0.05f,12,9));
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
        B("pages", Cream).Box(V(0.04f,0),V(1.05f,1.45f,0.22f)),
        B("cover", DeepBlue).Box(V(-0.03f,0,-0.13f),V(1.15f,1.55f,0.05f))
            .Box(V(-0.03f,0,0.13f),V(1.15f,1.55f,0.05f))
            .Box(V(-0.60f,0),V(0.08f,1.55f,0.30f)),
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
        var hole = B("sound hole", Black).Cylinder(V(0,-0.25f,0.14f),V(0,-0.25f,0.18f),0.20f,0.20f,22);
        var neck = B("neck", C(90,55,30)).Box(V(0.28f,0.72f),V(0.20f,1.15f,0.10f),rotZ:-0.28f);
        var head = B("head", Dark).Box(V(0.48f,1.32f),V(0.24f,0.38f,0.10f),rotZ:-0.28f);
        var strings = B("strings", Silver);
        for (int i=-1;i<=1;i++) strings.Cylinder(V(i*0.05f,-0.75f,0.18f),V(0.48f+i*0.04f,1.35f,0.08f),0.012f,0.012f,6,caps:false);
        var bridge = B("bridge", Dark).Box(V(0,-0.68f,0.17f),V(0.42f,0.09f,0.04f));
        return M("guitar", body, hole, neck, head, strings, bridge);
    }
    static Mesh Football()
    {
        var ball = B("ball", White).Sphere(V(0,0),0.95f,26,18);
        var patches = B("patches", Black);
        var rnd = new Random(7);
        for (int i=0;i<14;i++){ float a=rnd.NextSingle()*MathF.Tau, y=rnd.NextSingle()*1.6f-0.8f;
            float rr=MathF.Sqrt(Math.Max(0,1-y*y));
            var dir=Vector3.Normalize(V(rr*MathF.Cos(a),y,rr*MathF.Sin(a)));
            patches.Cylinder(dir*0.88f,dir*0.97f,0.20f,0.17f,5); }
        return M("football", ball, patches);
    }
    static Mesh Umbrella()
    {
        var canopy = B("canopy", Red).Lathe(new[]{(0.02f,0.85f),(0.45f,0.72f),(0.95f,0.42f),(1.25f,0.05f),(1.28f,-0.02f),(0.95f,0.30f),(0.45f,0.58f)},V(0,0),26);
        var ribs = B("ribs", Dark);
        for (int i=0;i<8;i++){ float a=i*MathF.Tau/8;
            ribs.Cylinder(V(0,0.82f),V(1.24f*MathF.Cos(a),0.0f,1.24f*MathF.Sin(a)),0.018f,0.018f,6,caps:false); }
        var shaft = B("shaft", Silver).Cylinder(V(0,-0.95f),V(0,0.95f),0.035f,0.035f,10);
        var tip = B("tip", Gold).Cone(V(0,0.85f),V(0,1.15f),0.05f,10);
        var handle = B("handle", Brown).Torus(V(0.14f,-1.02f),0.14f,0.04f,18,8);
        return M("umbrella", canopy, ribs, shaft, tip, handle);
    }
    static Mesh Lamp() => M("lamp",
        B("base", Dark).Cylinder(V(0,-0.95f),V(0,-0.82f),0.42f,0.34f,24),
        B("stem", Silver).Cylinder(V(0,-0.85f),V(0,0.25f),0.045f,0.045f,12),
        B("shade", Amber, 215).Lathe(new[]{(0.30f,0.85f),(0.62f,0.22f),(0.66f,0.16f),(0.58f,0.20f),(0.28f,0.78f)},V(0,0),26),
        B("bulb", C(255,240,190)).Sphere(V(0,0.28f),0.17f,18,12),
        B("glow ring", Amber, 140).Torus(V(0,0.28f),0.85f,0.02f,40,6,rotX:1.35f));
    static Mesh Sofa() => M("sofa",
        B("seat", DeepBlue).Box(V(0,-0.35f,0.08f),V(1.9f,0.42f,0.95f)),
        B("back", DeepBlue).Box(V(0,0.18f,-0.42f),V(1.9f,0.85f,0.28f)),
        B("arms", Blue).Box(V(-1.02f,-0.12f,0.05f),V(0.30f,0.75f,1.0f))
            .Box(V(1.02f,-0.12f,0.05f),V(0.30f,0.75f,1.0f)),
        B("cushions", Cyan).Box(V(-0.47f,-0.10f,0.14f),V(0.85f,0.18f,0.8f))
            .Box(V(0.47f,-0.10f,0.14f),V(0.85f,0.18f,0.8f)),
        B("pillows", Orange).Box(V(-0.62f,0.22f,-0.18f),V(0.45f,0.45f,0.16f),rotZ:0.25f)
            .Box(V(0.62f,0.22f,-0.18f),V(0.45f,0.45f,0.16f),rotZ:-0.25f),
        B("legs", Dark).Cylinder(V(-0.85f,-0.85f,0.4f),V(-0.85f,-0.56f,0.4f),0.05f,0.05f,10)
            .Cylinder(V(0.85f,-0.85f,0.4f),V(0.85f,-0.56f,0.4f),0.05f,0.05f,10)
            .Cylinder(V(-0.85f,-0.85f,-0.35f),V(-0.85f,-0.56f,-0.35f),0.05f,0.05f,10)
            .Cylinder(V(0.85f,-0.85f,-0.35f),V(0.85f,-0.56f,-0.35f),0.05f,0.05f,10));
    static Mesh Bed() => M("bed",
        B("frame", Brown).Box(V(0,-0.55f),V(1.7f,0.30f,2.3f)),
        B("headboard", C(100,62,36)).Box(V(0,0.05f,-1.12f),V(1.7f,1.1f,0.14f)),
        B("mattress", White).Box(V(0,-0.28f,0.05f),V(1.58f,0.28f,2.15f)),
        B("blanket", Blue).Box(V(0,-0.18f,0.45f),V(1.62f,0.16f,1.45f)),
        B("pillow", Cream).Box(V(-0.4f,-0.08f,-0.82f),V(0.65f,0.16f,0.45f))
            .Box(V(0.4f,-0.08f,-0.82f),V(0.65f,0.16f,0.45f)),
        B("legs", Dark).Cylinder(V(-0.75f,-0.95f,1.0f),V(-0.75f,-0.7f,1.0f),0.05f,0.05f,10)
            .Cylinder(V(0.75f,-0.95f,1.0f),V(0.75f,-0.7f,1.0f),0.05f,0.05f,10));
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
                cables.Cylinder(V(x,0.07f,z),V(x,y,z),0.014f,0.014f,6,caps:false);}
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
        { towers.Cylinder(V(tx,-0.85f,tz),V(tx,0.55f,tz),0.30f,0.27f,18);
          roofs.Cone(V(tx,0.55f,tz),V(tx,1.15f,tz),0.38f,18); }
        var keep = B("keep", C(185,180,175)).Box(V(0,0.25f,-0.1f),V(0.8f,0.9f,0.8f));
        var keepRoof = B("keep roof", Red).Cone(V(0,0.7f,-0.1f),V(0,1.35f,-0.1f),0.62f,4);
        var gate = B("gate", Dark).Box(V(0,-0.58f,0.57f),V(0.45f,0.62f,0.05f));
        var wins = B("windows", Amber).Box(V(-0.5f,-0.1f,0.57f),V(0.14f,0.26f,0.04f))
            .Box(V(0.5f,-0.1f,0.57f),V(0.14f,0.26f,0.04f))
            .Box(V(0,0.35f,0.32f),V(0.16f,0.3f,0.04f));
        var flag = B("flag", Red).Box(V(0.18f,1.28f,-0.1f),V(0.38f,0.2f,0.02f));
        var pole = B("pole", Dark).Cylinder(V(0,1.1f,-0.1f),V(0,1.45f,-0.1f),0.025f,0.025f,8);
        return M("castle", walls, towers, roofs, keep, keepRoof, gate, wins, flag, pole);
    }
    static Mesh Lighthouse()
    {
        var tower = B("tower", White).Lathe(new[]{(0.42f,-1.0f),(0.34f,-0.3f),(0.28f,0.45f),(0.30f,0.55f)},V(0,0),24);
        var stripes = B("stripes", Red).Cylinder(V(0,-0.72f),V(0,-0.42f),0.395f,0.365f,24,caps:false)
            .Cylinder(V(0,-0.08f),V(0,0.22f),0.325f,0.30f,24,caps:false);
        var gallery = B("gallery", Dark).Cylinder(V(0,0.55f),V(0,0.65f),0.42f,0.42f,24);
        var lampRoom = B("lamp room", Amber).Cylinder(V(0,0.65f),V(0,0.98f),0.27f,0.27f,18);
        var roof = B("roof", Dark).Cone(V(0,0.98f),V(0,1.30f),0.36f,18);
        var door = B("door", Brown).Box(V(0,-0.78f,0.40f),V(0.24f,0.42f,0.05f));
        var beam = B("beam", Amber, 90).Cone(V(1.45f,0.82f),V(0.28f,0.82f),0.34f,18);
        var rocks = B("rocks", C(110,110,115)).Sphere(V(-0.45f,-1.05f,0.2f),0.34f,12,9,V(1.3f,0.55f,1))
            .Sphere(V(0.5f,-1.05f,-0.1f),0.30f,12,9,V(1.2f,0.5f,1));
        return M("lighthouse", tower, stripes, gallery, lampRoom, roof, door, beam, rocks);
    }
    static Mesh Windmill()
    {
        var tower = B("tower", Cream).Lathe(new[]{(0.48f,-1.0f),(0.36f,0.2f),(0.30f,0.55f)},V(0,0),20);
        var cap = B("cap", Brown).Cone(V(0,0.55f),V(0,1.05f),0.40f,20);
        var door = B("door", Brown).Box(V(0,-0.72f,0.44f),V(0.26f,0.5f,0.05f));
        var win = B("window", GlassBlue).Box(V(0,0.05f,0.38f),V(0.22f,0.28f,0.04f));
        var blades = B("blades", White);
        for (int i=0;i<4;i++){ float a=i*MathF.PI/2+0.4f;
            var dir=V(MathF.Cos(a),MathF.Sin(a),0);
            blades.Box(dir*0.62f+V(0,0.62f,0.42f),V(1.05f,0.20f,0.04f),rotZ:a); }
        var hub = B("hub", Dark).Sphere(V(0,0.62f,0.45f),0.11f,14,10);
        return M("windmill", tower, cap, door, win, blades, hub);
    }
    static Mesh Satellite()
    {
        var bus = B("bus", Gold).Box(V(0,0),V(0.65f,0.8f,0.65f));
        var dish = B("dish", White).Lathe(new[]{(0.02f,0),(0.25f,0.06f),(0.45f,0.20f)},V(0,-0.62f),22);
        var panels = B("solar panels", DeepBlue).Box(V(-1.05f,0),V(1.25f,0.65f,0.05f))
            .Box(V(1.05f,0),V(1.25f,0.65f,0.05f));
        var grid = B("panel grid", Cyan);
        for (int i=-2;i<=2;i++){ grid.Box(V(-1.05f+i*0.25f,0,0.035f),V(0.025f,0.65f,0.01f));
            grid.Box(V(1.05f+i*0.25f,0,0.035f),V(0.025f,0.65f,0.01f)); }
        var arms = B("arms", Silver).Cylinder(V(-0.45f,0),V(-0.32f,0),0.04f,0.04f,8)
            .Cylinder(V(0.32f,0),V(0.45f,0),0.04f,0.04f,8)
            .Cylinder(V(0,0.4f),V(0,0.85f),0.03f,0.03f,8);
        var beacon = B("beacon", Red).Sphere(V(0,0.92f),0.07f,12,9);
        var cam = B("camera", Dark).Cylinder(V(0,-0.4f,0.2f),V(0,-0.62f,0.2f),0.12f,0.16f,14);
        return M("satellite", bus, dish, panels, grid, arms, beacon, cam);
    }
    static Mesh Telescope()
    {
        var tube = B("tube", DeepBlue).Cylinder(V(-0.75f,-0.35f),V(0.65f,0.75f),0.20f,0.24f,22);
        var rim = B("rim", Silver).Cylinder(V(0.58f,0.68f),V(0.72f,0.82f),0.26f,0.26f,22);
        var lens = B("lens", Cyan).Cylinder(V(0.70f,0.80f),V(0.76f,0.86f),0.20f,0.20f,22);
        var finder = B("finder", Dark).Cylinder(V(-0.45f,0.02f,0.22f),V(0.35f,0.62f,0.22f),0.06f,0.07f,12);
        var mount = B("mount", Dark).Sphere(V(-0.15f,-0.42f),0.16f,16,12);
        var legs = B("tripod", Silver);
        foreach (float a in new[]{0.4f,2.5f,4.6f})
            legs.Cylinder(V(-0.15f,-0.45f),V(-0.15f+0.65f*MathF.Cos(a),-1.15f,0.65f*MathF.Sin(a)),0.04f,0.035f,10);
        var eye = B("eyepiece", Black).Cylinder(V(-0.85f,-0.42f),V(-0.72f,-0.32f),0.06f,0.08f,12);
        return M("telescope", tube, rim, lens, finder, mount, legs, eye);
    }
    static Mesh Microscope() => M("microscope",
        B("base", Dark).Box(V(0,-0.95f,0.05f),V(0.95f,0.16f,1.15f)),
        B("stage", Silver).Box(V(0,-0.35f,0.18f),V(0.85f,0.08f,0.85f)),
        B("slide", GlassBlue,150).Box(V(0,-0.29f,0.18f),V(0.55f,0.025f,0.30f)),
        B("arm", Dark).Box(V(0,0.15f,-0.42f),V(0.22f,1.25f,0.22f),rotX:0.12f),
        B("tube", Silver).Cylinder(V(0,-0.05f,0.18f),V(0,0.78f,-0.08f),0.13f,0.15f,18),
        B("eyepiece", Black).Cylinder(V(0,0.78f,-0.08f),V(0,0.98f,-0.15f),0.10f,0.12f,16),
        B("objective", Gold).Cone(V(0,-0.22f,0.20f),V(0,0.02f,0.15f),0.09f,14),
        B("knobs", Black).Cylinder(V(-0.30f,0.05f,-0.42f),V(-0.16f,0.05f,-0.42f),0.11f,0.11f,14)
            .Cylinder(V(0.16f,0.05f,-0.42f),V(0.30f,0.05f,-0.42f),0.11f,0.11f,14),
        B("light", Amber).Sphere(V(0,-0.72f,0.18f),0.11f,14,10));
    static Mesh Atom()
    {
        var nucleus = B("nucleus", Red).Sphere(V(-0.14f,0.1f),0.30f,20,14)
            .Sphere(V(0.18f,-0.08f,0.1f),0.27f,20,14);
        var protons = B("protons", Blue).Sphere(V(0.05f,0.24f,-0.12f),0.24f,18,12)
            .Sphere(V(-0.05f,-0.22f,-0.05f),0.24f,18,12);
        var orbits = B("orbits", Cyan, 190).Torus(V(0,0),1.05f,0.022f,48,7,rotX:1.15f)
            .Torus(V(0,0),1.05f,0.022f,48,7,rotX:1.15f,rotZ:1.05f)
            .Torus(V(0,0),1.05f,0.022f,48,7,rotX:1.15f,rotZ:2.1f);
        var electrons = B("electrons", Amber).Sphere(V(1.0f,0.35f,0.25f),0.11f,14,10)
            .Sphere(V(-0.75f,0.72f,-0.3f),0.11f,14,10).Sphere(V(-0.3f,-0.95f,0.4f),0.11f,14,10);
        return M("atom", nucleus, protons, orbits, electrons);
    }
    static Mesh Snowman() => M("snowman",
        B("body", White).Sphere(V(0,-0.62f),0.62f,24,17)
            .Sphere(V(0,0.18f),0.45f,22,15).Sphere(V(0,0.82f),0.33f,20,14),
        B("hat", Black).Cylinder(V(0,1.05f),V(0,1.42f),0.30f,0.30f,22)
            .Cylinder(V(0,1.02f),V(0,1.08f),0.46f,0.46f,24),
        B("carrot", Orange).Cone(V(0,0.80f,0.30f),V(0,0.80f,0.72f),0.07f,12),
        B("eyes", Black).Sphere(V(-0.12f,0.95f,0.29f),0.04f,10,8)
            .Sphere(V(0.12f,0.95f,0.29f),0.04f,10,8)
            .Sphere(V(0,0.32f,0.44f),0.05f,10,8).Sphere(V(0,0.08f,0.46f),0.05f,10,8),
        B("scarf", Red).Torus(V(0,0.55f),0.30f,0.09f,24,10,rotX:1.35f)
            .Box(V(0.28f,0.22f,0.30f),V(0.18f,0.5f,0.06f),rotZ:0.15f),
        B("arms", Brown).Cylinder(V(-0.4f,0.25f),V(-1.0f,0.65f),0.035f,0.025f,8)
            .Cylinder(V(0.4f,0.25f),V(1.0f,0.55f),0.035f,0.025f,8));
    static Mesh Penguin() => M("penguin",
        B("body", Dark).Sphere(V(0,-0.05f),0.62f,24,17,V(0.82f,1.25f,0.78f)),
        B("belly", White).Sphere(V(0,-0.18f,0.30f),0.48f,22,15,V(0.72f,1.15f,0.55f)),
        B("face", White).Sphere(V(0,0.62f,0.34f),0.30f,20,14,V(0.9f,0.85f,0.55f)),
        B("eyes", Black).Sphere(V(-0.13f,0.72f,0.55f),0.045f,10,8)
            .Sphere(V(0.13f,0.72f,0.55f),0.045f,10,8),
        B("beak", Orange).Cone(V(0,0.58f,0.52f),V(0,0.58f,0.78f),0.08f,12),
        B("flippers", Dark).Sphere(V(-0.58f,0.02f),0.34f,16,11,V(0.35f,1.25f,0.55f))
            .Sphere(V(0.58f,0.02f),0.34f,16,11,V(0.35f,1.25f,0.55f)),
        B("feet", Orange).Box(V(-0.24f,-0.88f,0.22f),V(0.34f,0.09f,0.52f))
            .Box(V(0.24f,-0.88f,0.22f),V(0.34f,0.09f,0.52f)),
        B("scarf", Cyan).Torus(V(0,0.42f),0.34f,0.08f,24,10,rotX:1.35f));

    public static Mesh Placeholder(string name) => M("placeholder:" + name,
        B("orb", Orange, 150).Sphere(V(0, 0), 0.85f, 24, 17),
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
        byte[] data = File.ReadAllBytes(path);
        string json; byte[]? bin = null;
        if (data.Length > 12 && Encoding.ASCII.GetString(data, 0, 4) == "glTF")
        {
            int jsonLen = BitConverter.ToInt32(data, 12);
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
        byte[] Buffer(int idx)
        {
            var b = root.GetProperty("buffers")[idx];
            if (b.TryGetProperty("uri", out var uri))
            {
                string u = uri.GetString() ?? "";
                if (u.StartsWith("data:"))
                    return Convert.FromBase64String(u[(u.IndexOf(',') + 1)..]);
                string ext = Path.Combine(Path.GetDirectoryName(path) ?? "", Uri.UnescapeDataString(u));
                if (!File.Exists(ext)) throw new InvalidDataException("missing buffer " + u);
                return File.ReadAllBytes(ext);
            }
            return bin ?? throw new InvalidDataException("GLB binary chunk missing");
        }
        var buffers = new Dictionary<int, byte[]>();
        byte[] Buf(int i) => buffers.TryGetValue(i, out var v) ? v : buffers[i] = Buffer(i);

        (byte[] buf, int offset, int stride) View(int accessorIdx, out JsonElement acc)
        {
            acc = root.GetProperty("accessors")[accessorIdx];
            var view = root.GetProperty("bufferViews")[acc.GetProperty("bufferView").GetInt32()];
            int off = (view.TryGetProperty("byteOffset", out var vo) ? vo.GetInt32() : 0)
                    + (acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
            int stride = view.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : 0;
            return (Buf(view.GetProperty("buffer").GetInt32()), off, stride);
        }
        Vector3[] Positions(int accessorIdx)
        {
            var (buf, off, stride) = View(accessorIdx, out var acc);
            int count = acc.GetProperty("count").GetInt32();
            if (count > 400_000) throw new InvalidDataException("model too large");
            if (stride == 0) stride = 12;
            var arr = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                int o = off + i * stride;
                arr[i] = new Vector3(BitConverter.ToSingle(buf, o),
                                     BitConverter.ToSingle(buf, o + 4),
                                     BitConverter.ToSingle(buf, o + 8));
            }
            return arr;
        }
        Vector3[] Vec3s(int accessorIdx)
        {
            var (buf, off, stride) = View(accessorIdx, out var acc);
            int count = acc.GetProperty("count").GetInt32();
            if (stride == 0) stride = 12;
            var arr = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                int o = off + i * stride;
                arr[i] = new Vector3(BitConverter.ToSingle(buf, o),
                    BitConverter.ToSingle(buf, o + 4), BitConverter.ToSingle(buf, o + 8));
            }
            return arr;
        }
        Vector2[] Vec2s(int accessorIdx)
        {
            var (buf, off, stride) = View(accessorIdx, out var acc);
            int count = acc.GetProperty("count").GetInt32();
            if (stride == 0) stride = 8;
            var arr = new Vector2[count];
            for (int i = 0; i < count; i++)
            {
                int o = off + i * stride;
                arr[i] = new Vector2(BitConverter.ToSingle(buf, o),
                                     BitConverter.ToSingle(buf, o + 4));
            }
            return arr;
        }
        int[] Indices(int accessorIdx)
        {
            var (buf, off, _) = View(accessorIdx, out var acc);
            int count = acc.GetProperty("count").GetInt32();
            int type = acc.GetProperty("componentType").GetInt32();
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
            var (buf, off, stride) = View(accessorIdx, out var acc);
            int count = acc.GetProperty("count").GetInt32();
            int type = acc.GetProperty("componentType").GetInt32();
            bool norm = acc.TryGetProperty("normalized", out var ne) && ne.GetBoolean();
            int elem = type switch { 5126 => 4, 5123 or 5122 => 2, _ => 1 };
            if (stride == 0) stride = elem * comps;
            var arr = new float[count * comps];
            for (int i = 0; i < count; i++)
                for (int c = 0; c < comps; c++)
                {
                    int o = off + i * stride + c * elem;
                    arr[i * comps + c] = type switch
                    {
                        5126 => BitConverter.ToSingle(buf, o),
                        5123 => norm ? BitConverter.ToUInt16(buf, o) / 65535f
                                     : BitConverter.ToUInt16(buf, o),
                        5122 => norm ? Math.Max(BitConverter.ToInt16(buf, o) / 32767f, -1f)
                                     : BitConverter.ToInt16(buf, o),
                        5121 => norm ? buf[o] / 255f : buf[o],
                        5120 => norm ? Math.Max((sbyte)buf[o] / 127f, -1f) : (sbyte)buf[o],
                        _ => 0f,
                    };
                }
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
                var tex = root.GetProperty("textures")[texIdx];
                // v3.4 EXT_texture_webp: source lives in extension
                int imgIdx = tex.TryGetProperty("source", out var srcEl)
                    ? srcEl.GetInt32()
                    : tex.GetProperty("extensions")
                         .GetProperty("EXT_texture_webp")
                         .GetProperty("source").GetInt32();
                var img = root.GetProperty("images")[imgIdx];
                byte[]? bytes = null;
                if (img.TryGetProperty("bufferView", out var bvIdx))
                {
                    var view = root.GetProperty("bufferViews")[bvIdx.GetInt32()];
                    int off = view.TryGetProperty("byteOffset", out var vo) ? vo.GetInt32() : 0;
                    int len = view.GetProperty("byteLength").GetInt32();
                    bytes = Buf(view.GetProperty("buffer").GetInt32())
                        .AsSpan(off, len).ToArray();
                }
                else if (img.TryGetProperty("uri", out var uriEl))
                {
                    string u = uriEl.GetString() ?? "";
                    if (u.StartsWith("data:"))
                        bytes = Convert.FromBase64String(u[(u.IndexOf(',') + 1)..]);
                    else
                    {
                        string ext = Path.Combine(Path.GetDirectoryName(path) ?? "",
                            Uri.UnescapeDataString(u));
                        if (File.Exists(ext)) bytes = File.ReadAllBytes(ext);
                    }
                }
                if (bytes != null && bytes.Length < 24 * 1024 * 1024)
                {
                    using var image = SixLabors.ImageSharp.Image
                        .Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(bytes);
                    // cap decode size for integrated-GPU/CPU sampling
                    if (image.Width > 1024 || image.Height > 1024)
                        image.Mutate(x => x.Resize(
                            new SixLabors.ImageSharp.Size(
                                Math.Min(1024, image.Width), Math.Min(1024, image.Height))));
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
                var mat = root.GetProperty("materials")[matIdx.Value];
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
                else if (mn2.Contains("paint") || mn2.Contains("body_color")
                         || mn2.Contains("body color"))
                { part.Metallic = 0.28f; part.Roughness = 0.27f; }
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
                else if (mn2.Contains("interior") || mn2.Contains("leather")
                         || mn2.Contains("dashboard") || mn2.Contains("floormat"))
                { part.Metallic = 0f; part.Roughness = 0.85f; }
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
                if (idx[i] < pos.Length && idx[i + 1] < pos.Length && idx[i + 2] < pos.Length)
                    part.T.Add((idx[i], idx[i + 1], idx[i + 2]));
            if (part.T.Count > 0) mesh.Parts.Add(part);
        }
        void AddMesh(int meshIdx, Matrix4x4 xf, int? skinIdx = null)
        {
            var m = root.GetProperty("meshes")[meshIdx];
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
                    var sampler = anim.GetProperty("samplers")[
                        ch.GetProperty("sampler").GetInt32()];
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
            if (node.TryGetProperty("matrix", out var mx) && nodeIdx < 0)
            {
                var v = mx.EnumerateArray().Select(e => (float)e.GetDouble()).ToArray();
                return new Matrix4x4(v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7],
                                     v[8], v[9], v[10], v[11], v[12], v[13], v[14], v[15]);
            }
            var t = Vector3.Zero; var sc = Vector3.One; var q = Quaternion.Identity;
            if (node.TryGetProperty("translation", out var tr))
                t = new Vector3((float)tr[0].GetDouble(), (float)tr[1].GetDouble(), (float)tr[2].GetDouble());
            if (node.TryGetProperty("scale", out var sce))
                sc = new Vector3((float)sce[0].GetDouble(), (float)sce[1].GetDouble(), (float)sce[2].GetDouble());
            if (node.TryGetProperty("rotation", out var ro))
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
            for (int i = 0; i < allNodes.GetArrayLength(); i++)
                if (allNodes[i].TryGetProperty("children", out var chs))
                    foreach (var c in chs.EnumerateArray()) parentOf[c.GetInt32()] = i;
            Matrix4x4 World(int idx, int depth)
            {
                if (nodeWorld.TryGetValue(idx, out var w)) return w;
                var local = NodeXf(allNodes[idx], idx);
                var world = depth > 64 || !parentOf.TryGetValue(idx, out int par)
                    ? local : local * World(par, depth + 1);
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
                var skin = root.GetProperty("skins")[skinIdx];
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
        void WalkNode(int nodeIdx, Matrix4x4 parent)
        {
            var node = root.GetProperty("nodes")[nodeIdx];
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

    // Minimal GLB writer (own sample models + selftest round-trip).
    public static void WriteGlb(Mesh mesh, string path)
    {
        var pos = new List<float>(); var idx = new List<uint>();
        foreach (var part in mesh.Parts)
        {
            uint baseIdx = (uint)(pos.Count / 3);
            foreach (var v in part.V) { pos.Add(v.X); pos.Add(v.Y); pos.Add(v.Z); }
            foreach (var t in part.T)
            { idx.Add(baseIdx + (uint)t.a); idx.Add(baseIdx + (uint)t.b); idx.Add(baseIdx + (uint)t.c); }
        }
        var bin = new MemoryStream();
        foreach (float f in pos) bin.Write(BitConverter.GetBytes(f));
        int posBytes = (int)bin.Length;
        foreach (uint i in idx) bin.Write(BitConverter.GetBytes(i));
        var binBytes = bin.ToArray();
        float[] mn = { pos.Where((_, i) => i % 3 == 0).Min(), pos.Where((_, i) => i % 3 == 1).Min(), pos.Where((_, i) => i % 3 == 2).Min() };
        float[] mx = { pos.Where((_, i) => i % 3 == 0).Max(), pos.Where((_, i) => i % 3 == 1).Max(), pos.Where((_, i) => i % 3 == 2).Max() };
        string F(float v) => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        string json = "{\"asset\":{\"version\":\"2.0\",\"generator\":\"JarvisNew\"}," +
            "\"scene\":0,\"scenes\":[{\"nodes\":[0]}],\"nodes\":[{\"mesh\":0,\"name\":\"" + mesh.Name + "\"}]," +
            "\"meshes\":[{\"name\":\"" + mesh.Name + "\",\"primitives\":[{\"attributes\":{\"POSITION\":0},\"indices\":1,\"material\":0}]}]," +
            "\"materials\":[{\"pbrMetallicRoughness\":{\"baseColorFactor\":[1,0.55,0.15,1]}}]," +
            "\"buffers\":[{\"byteLength\":" + binBytes.Length + "}]," +
            "\"bufferViews\":[{\"buffer\":0,\"byteOffset\":0,\"byteLength\":" + posBytes + "}," +
            "{\"buffer\":0,\"byteOffset\":" + posBytes + ",\"byteLength\":" + (binBytes.Length - posBytes) + "}]," +
            "\"accessors\":[{\"bufferView\":0,\"componentType\":5126,\"count\":" + (pos.Count / 3) +
            ",\"type\":\"VEC3\",\"min\":[" + F(mn[0]) + "," + F(mn[1]) + "," + F(mn[2]) +
            "],\"max\":[" + F(mx[0]) + "," + F(mx[1]) + "," + F(mx[2]) + "]}," +
            "{\"bufferView\":1,\"componentType\":5125,\"count\":" + idx.Count + ",\"type\":\"SCALAR\"}]}";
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
            if (!File.Exists(p))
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
