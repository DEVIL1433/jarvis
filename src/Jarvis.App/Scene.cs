using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Windows.UI;

namespace Jarvis.App;

public enum JarvisState { Idle, Listening, Thinking, Speaking, Object }

/// <summary>v2.3 theme: BLUE default (dynamo's blue MARK II core, full blue
/// UI), orange restorable exact previous. Map() rotates warm orange colours
/// to cyan/blue; white/cream text stays readable (slight cool tint).</summary>
public static class JarvisTheme
{
    public static bool Blue = true;
    public static string Name => Blue ? "blue" : "orange";
    public static Color Map(byte a, byte r, byte g, byte b)
    {
        if (!Blue) return Color.FromArgb(a, r, g, b);
        if (r >= g && g >= b && r > 40) // warm orange/gold/cream
            return Color.FromArgb(a, b, (byte)Math.Min(255, g + 42), r);
        return Color.FromArgb(a, r, g, b);
    }
    public static Color Accent => Blue ? Color.FromArgb(255, 45, 175, 255)
                                       : Color.FromArgb(255, 255, 138, 31);
}

/// <summary>v5.8.5 Design B dock (dynamo chose 29 Dec 01:10): ONE
/// frosted-glass dock, no side buttons outside. Left segment
/// attach+mic orbs, divider, centre text, divider, right segment
/// chat+send orbs. Dock 488,912 944x96, centre (960,960).</summary>
public static class AskGlass
{
    public const float PillX = 488, PillY = 912, PillW = 944, PillH = 96;
    public const float CentreX = 960, CentreY = 960;
    public const float AttachX = 548, MicX = 632, ChatX = 1288, SendX = 1372;
    public const float OrbR = 30, SmallOrbR = 26;
    public const float DividerL = 692, DividerR = 1228;
    // frosted glass: tint over blurred scene backdrop, never opaque
    public const byte TintAlphaMax = 86;
    public const byte OrbFillAlphaMax = 160;
}


/// <summary>Cinematic layers derived from dynamo's locked target mockup
/// (make_assets.py): photoreal room/floor, glass platform, core texture,
/// glass card textures, chip and pill. Live animation + live text are
/// drawn over them in HologramScene — not a static picture.</summary>
public sealed class SceneAssets
{
    public CanvasBitmap? Base, BaseBlue, CoreBlue, Bg, Platform, Core, Clock, Agenda, Memory, System, Chip, Pill;
    public readonly List<CanvasBitmap> Chips = new();
    public bool Ready => Base != null || (Bg != null && Core != null && Platform != null);
    public static async Task<SceneAssets> Load(ICanvasResourceCreator device)
    {
        var a = new SceneAssets();
        async Task<CanvasBitmap?> L(string n)
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", n);
            return File.Exists(path) ? await CanvasBitmap.LoadAsync(device, path) : null;
        }
        a.Base = await L("scene-base.png");
        a.BaseBlue = await L("scene-base-blue.png");
        a.CoreBlue = await L("core-blue.png");
        a.Bg = await L("scene-bg.png"); a.Platform = await L("platform.png");
        a.Core = await L("core-layer.png"); a.Clock = await L("card-clock.png");
        a.Agenda = await L("card-agenda.png"); a.Memory = await L("card-memory.png");
        a.System = await L("card-system.png"); a.Chip = await L("chip.png");
        a.Pill = await L("pill.png");
        for (int i = 1; i <= 8; i++) { var c = await L($"chip{i}.png"); if (c != null) a.Chips.Add(c); }
        return a;
    }
}

public sealed class HologramScene
{
    public const int ParticleCount = 35000;
    readonly float[] _cx = new float[ParticleCount], _cy = new float[ParticleCount];
    readonly float[] _rx = new float[ParticleCount], _ry = new float[ParticleCount];
    readonly float[] _seed = new float[ParticleCount];
    CanvasBitmap? _dot;

    static Color C(byte a, byte r, byte g, byte b) => JarvisTheme.Map(a, r, g, b);
    public static Color Orange => C(255, 255, 138, 31);
    public static Color Amber => C(255, 242, 176, 110);
    static Color Cream => C(255, 245, 238, 228);

    public HologramScene()
    {
        var rnd = new Random(42);
        for (int i = 0; i < ParticleCount; i++)
        {
            double th = rnd.NextDouble() * Math.PI * 2;
            double ph = Math.Acos(2 * rnd.NextDouble() - 1);
            double rad = 0.45 + 0.55 * Math.Pow(rnd.NextDouble(), 0.5);
            _cx[i] = (float)(rad * Math.Sin(ph) * Math.Cos(th));
            _cy[i] = (float)(rad * Math.Cos(ph) * 0.94);
            _seed[i] = (float)rnd.NextDouble();
            double t = rnd.NextDouble();
            double y, halfW;
            if (t < 0.72) { y = -1.0 + t / 0.72 * 1.45; halfW = 0.30 * Math.Sin(Math.PI * Math.Min(1, (y + 1) / 1.7)) + 0.03; if (y < -0.55) halfW *= (y + 1) / 0.45; }
            else if (t < 0.92) { y = 0.45 + rnd.NextDouble() * 0.5; double side = rnd.NextDouble() < 0.5 ? -1 : 1; halfW = 0; _rx[i] = (float)(side * (0.20 + rnd.NextDouble() * 0.34 * (y - 0.45) / 0.5)); _ry[i] = (float)y; continue; }
            else { y = 0.95 + rnd.NextDouble() * 0.45; halfW = 0.16 * (1 - (y - 0.95) / 0.45); }
            _rx[i] = (float)((rnd.NextDouble() * 2 - 1) * halfW);
            _ry[i] = (float)y;
        }
    }

    // Design space is always 1920x1080 (target photo proportions), scaled to fit.
    public void Draw(CanvasDrawingSession ds, float w, float h, double time, JarvisState state, float morph, CanvasBitmap? coreImage, bool drawCards, string reply = "", SceneAssets? assets = null, string pillText = "Ask Jarvis anything", HologramState? holo = null, string holoQuality = "High", int particleLimit = ParticleCount, bool hideRightCards = false)
    {
        float scale = Math.Min(w / 1920f, h / 1080f);
        float ox = (w - 1920f * scale) / 2, oy = (h - 1080f * scale) / 2;
        ds.Clear(C(255, 4, 3, 3));
        ds.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(ox, oy);

        float cx = 970, cy = 447; // measured target core centre
        double pulse = 1 + 0.015 * Math.Sin(time * 2.2) + (state == JarvisState.Speaking ? 0.025 * Math.Sin(time * 9) : 0);
        float rr = (float)(292 * pulse);

        bool exactBase = assets?.Base != null;
        bool cinematic = assets?.Ready == true;
        if (exactBase)
        {
            // v1.5 EXACT BASE SCENE: the design image itself (sample text
            // inpainted out, make_assets_v5.py) so room/core/platform/
            // cards glass/pill/chips/reflections pixel-match the design.
            var baseBmp = JarvisTheme.Blue && assets!.BaseBlue != null ? assets.BaseBlue : assets!.Base!;
            ds.DrawImage(baseBmp, new Windows.Foundation.Rect(0, 0, 1920, 1080), baseBmp.Bounds, 1f);
            if (hideRightCards)
            {
                // v2.6: Memory/System glass is baked into the base image.
                // Cover it fully when chat is open so no ghost card shows
                // through the glass chat panel. Dark room-colour mask with
                // soft gradient edges over both card bboxes.
                using var mask = new CanvasLinearGradientBrush(ds,
                    Color.FromArgb(235, 3, 6, 12), Color.FromArgb(200, 2, 4, 9));
                mask.StartPoint = new Vector2(1420, 200);
                mask.EndPoint = new Vector2(1920, 760);
                ds.FillRoundedRectangle(1415, 215, 505, 545, 28, 28, mask);
            }
        }
        else if (cinematic)
        {
            ds.DrawImage(assets!.Bg!, new Windows.Foundation.Rect(0, 0, 1920, 1080), assets.Bg!.Bounds, 1f);
            ds.DrawImage(assets.Platform!, new Windows.Foundation.Rect(316, 685, 1292, 232), assets.Platform!.Bounds, 1f); // measured platform bbox
        }
        else
        {
            DrawRoom(ds, time);
            DrawFloor(ds, time);
            DrawPlatform(ds, cx, time);
        }

        // ambient glow behind core
        using (var brush = new CanvasRadialGradientBrush(ds, C((byte)((exactBase ? 26 + 14 * Math.Sin(time * 2.2) + (state == JarvisState.Speaking ? 22 : state == JarvisState.Listening ? 14 : 0) : 70) * (1-morph*0.65f)), 255, 125, 20), C(0, 255, 100, 0)))
        {
            brush.Center = new Vector2(cx, cy); brush.RadiusX = rr * 1.9f; brush.RadiusY = rr * 1.9f;
            ds.FillCircle(cx, cy, rr * 1.9f, brush);
        }

        if (!exactBase) DrawOrbitRings(ds, cx, cy, rr, time, behind: true);

        // particles: fine dust inside core only (target core is clean, not a dust cloud)
        _dot ??= MakeDot(ds);
        bool holoActive = holo?.Active == true;
        float ease = holoActive ? 0 : morph * morph * (3 - 2 * morph);
        float rot = (float)(time * 0.06);
        float cos = MathF.Cos(rot), sin = MathF.Sin(rot);
        using (var batch = ds.CreateSpriteBatch(CanvasSpriteSortMode.None))
        {
            int pLimit = Math.Clamp(particleLimit, 0, ParticleCount); // M8 auto quality
            // v3.2: big hologram model -> sparkles only, stride-sampled
            // (loop itself was 35k iterations/frame behind the car)
            bool bigHolo = holoActive && holo!.Mesh!.TriangleCount > 15000;
            if (bigHolo) pLimit = Math.Min(pLimit, 5000);
            int pStride = pLimit > 0
                ? Math.Max(1, (ParticleCount + pLimit - 1) / pLimit) : int.MaxValue;
            for (int i = 0; i < ParticleCount; i += pStride)
            {
                if (exactBase && (morph <= 0.05f || holoActive) && _seed[i] < 0.72f) continue; // subtle sparkles only
                float x = _cx[i] * cos - _cy[i] * sin * 0.22f;
                float y = _cy[i];
                float px = x + (_rx[i] - x) * ease;
                float py = y + (_ry[i] - y) * ease;
                float alpha = ease > 0.05f ? 0.55f : exactBase ? 0.10f + 0.16f * _seed[i] : 0.07f + 0.09f * _seed[i];
                var tint = JarvisTheme.Blue
                    ? (_seed[i] > 0.88f ? new Vector4(0.75f, 0.95f, 1f, alpha + 0.2f)
                                        : new Vector4(0.2f, 0.65f, 1f, alpha))
                    : (_seed[i] > 0.88f ? new Vector4(1f, 0.9f, 0.7f, alpha + 0.2f)
                                        : new Vector4(1f, 0.6f, 0.2f, alpha));
                float sz = ease > 0.05f ? 1.6f : 1.15f;
                batch.Draw(_dot, new Vector2(cx + px * rr * 0.86f, cy + py * rr * 0.86f), tint,
                    new Vector2(sz, sz), 0f, new Vector2(0.75f, 0.75f), CanvasSpriteFlip.None);
            }
        }

        float dim = holoActive ? Math.Clamp(holo!.Build * 1.15f, 0, 1) : morph;
        float coreAlpha = 1 - dim;
        if (exactBase && dim > 0.02f)
        {
            // fade exact core out with dark radial mask, rocket over platform
            using var maskBrush = new CanvasRadialGradientBrush(ds, new[]
            {
                new CanvasGradientStop { Position = 0f, Color = C((byte)(212 * dim), 5, 4, 4) },
                new CanvasGradientStop { Position = 0.55f, Color = C((byte)(198 * dim), 5, 4, 4) },
                new CanvasGradientStop { Position = 1f, Color = C(0, 5, 4, 4) },
            });
            maskBrush.Center = new Vector2(cx, cy); maskBrush.RadiusX = 580; maskBrush.RadiusY = 490;
            ds.FillEllipse(cx, cy, 580, 490, maskBrush);
        }
        if (exactBase && JarvisTheme.Blue && assets!.CoreBlue != null && coreAlpha > 0.02f)
            DrawBlueCore(ds, assets.CoreBlue, cx, cy, time, state, coreAlpha, pulse);
        if (cinematic && !exactBase && coreAlpha > 0.02f)
        {
            float sw = 710f * (float)pulse, sh = 594f * (float)pulse; // measured core bbox
            ds.DrawImage(assets!.Core!, new Windows.Foundation.Rect(cx - sw / 2, cy - sh / 2, sw, sh), assets.Core!.Bounds, coreAlpha);
        }
        else if (!exactBase && coreImage != null && coreAlpha > 0.02f)
        {
            float s = rr * 1.92f;
            ds.DrawImage(coreImage, new Windows.Foundation.Rect(cx - s / 2, cy - s / 2, s, s), coreImage.Bounds, coreAlpha * 0.96f);
        }
        if (coreAlpha > 0.02f && !cinematic) DrawCoreRings(ds, cx, cy, rr, time, coreAlpha);

        if (!holoActive && morph > 0.55f) DrawRocketSolid(ds, cx, cy, rr, (morph - 0.55f) / 0.45f);

        if (exactBase)
        {
            DrawBaseGlowOverlays(ds, cx, cy, time, state, dim);
        }
        else
        {
            DrawOrbitRings(ds, cx, cy, rr, time, behind: false);
            DrawChips(ds, cx, cy, rr, time, assets);
            DrawComets(ds, cx, cy, rr, time);
        }

        // Old structure (dynamo order): solar scene ONLY gets the
        // solar title/list/info/detail/control structure; every
        // other object stays on the home core scene with floating
        // cards, top toolbar and model info card.
        if (holoActive && holo!.IsSolar)
            SolarSystemRenderer.Draw(ds, holo, time, holoQuality);
        else if (holoActive) HologramRenderer.Draw(ds, holo!, time, holoQuality, _dot);

        // light beam core -> platform (exact base already has it; morph only)
        if (!holoActive && (!exactBase || dim > 0.3f)) using (var beam = new CanvasLinearGradientBrush(ds, C(90, 255, 170, 70), C(0, 255, 120, 20)))
        {
            beam.StartPoint = new Vector2(cx, cy + rr * 0.7f);
            beam.EndPoint = new Vector2(cx, 800);
            ds.FillRectangle(cx - 3, cy + rr * 0.7f, 6, 800 - (cy + rr * 0.7f), beam);
        }

        if (drawCards && !(holoActive && holo!.IsSolar)) { if (cinematic) DrawTexturedCards(ds, assets!, state, reply, pillText, exactBase, hideRightCards); else DrawCards(ds, state, reply, hideRightCards); }
        ds.Transform = Matrix3x2.Identity;
    }

    void DrawRoom(CanvasDrawingSession ds, double time)
    {
        using (var bg = new CanvasLinearGradientBrush(ds, C(255, 10, 9, 10), C(255, 2, 2, 2)))
        {
            bg.StartPoint = new Vector2(960, 0); bg.EndPoint = new Vector2(960, 1080);
            ds.FillRectangle(0, 0, 1920, 1080, bg);
        }
        // ceiling beams / room depth
        var beamCol = C(46, 190, 170, 150);
        ds.DrawLine(60, 0, 620, 210, beamCol, 7);
        ds.DrawLine(1860, 0, 1320, 200, beamCol, 7);
        ds.DrawLine(420, 0, 760, 150, C(30, 190, 170, 150), 4);
        ds.DrawLine(1560, 0, 1200, 145, C(30, 190, 170, 150), 4);
        ds.DrawLine(0, 120, 480, 260, C(22, 190, 170, 150), 3);
        ds.DrawLine(1920, 110, 1460, 250, C(22, 190, 170, 150), 3);
        // distant dust stars
        var rnd = new Random(7);
        for (int i = 0; i < 130; i++)
        {
            float x = (float)(rnd.NextDouble() * 1920), y = (float)(rnd.NextDouble() * 700);
            byte a = (byte)(25 + rnd.NextDouble() * 70);
            ds.FillCircle(x, y, 1.1f, C(a, 255, 220, 190));
        }
        // side wall glow strips
        ds.DrawLine(18, 300, 150, 700, C(36, 255, 150, 60), 2);
        ds.DrawLine(1902, 290, 1780, 700, C(36, 255, 150, 60), 2);
    }

    void DrawFloor(CanvasDrawingSession ds, double time)
    {
        // reflective dark floor below horizon ~705
        using (var fl = new CanvasLinearGradientBrush(ds, C(255, 16, 11, 8), C(255, 3, 2, 2)))
        {
            fl.StartPoint = new Vector2(960, 700); fl.EndPoint = new Vector2(960, 1080);
            ds.FillRectangle(0, 700, 1920, 380, fl);
        }
        // perspective grid lines to vanishing point
        for (int i = -10; i <= 10; i++)
            ds.DrawLine(960 + i * 95, 705, 960 + i * 330, 1080, C(52, 255, 140, 45), 1.2f);
        float[] rows = { 718, 745, 782, 830, 892, 972, 1080 };
        foreach (float y in rows)
            ds.DrawLine(0, y, 1920, y, C(40, 255, 140, 45), 1.2f);
        // warm sheen under platform
        using (var sheen = new CanvasRadialGradientBrush(ds, C(80, 255, 130, 30), C(0, 255, 110, 10)))
        {
            sheen.Center = new Vector2(960, 830); sheen.RadiusX = 760; sheen.RadiusY = 190;
            ds.FillEllipse(960, 830, 760, 190, sheen);
        }
        // card reflections on floor (faint flipped quads, bottom corners like target)
        Reflection(ds, new[] { new Vector2(120, 1080), new Vector2(470, 930), new Vector2(500, 1080) });
        Reflection(ds, new[] { new Vector2(1480, 1080), new Vector2(1520, 915), new Vector2(1870, 955), new Vector2(1860, 1080) });
        // core reflection below ask pill
        using (var cr = new CanvasRadialGradientBrush(ds, C(95, 255, 150, 50), C(0, 255, 110, 10)))
        {
            cr.Center = new Vector2(960, 1065); cr.RadiusX = 300; cr.RadiusY = 85;
            ds.FillEllipse(960, 1065, 300, 85, cr);
        }
        ds.DrawEllipse(960, 1078, 210, 58, C(90, 255, 170, 80), 2);
    }

    void Reflection(CanvasDrawingSession ds, Vector2[] pts)
    {
        using var g = CanvasGeometry.CreatePolygon(ds, pts);
        ds.FillGeometry(g, C(13, 255, 180, 110));
        ds.DrawGeometry(g, C(28, 255, 180, 110), 1.2f);
        // faint reflected text lines
        float x0 = pts.Min(p => p.X) + 35, y0 = pts.Min(p => p.Y) + 28;
        for (int i = 0; i < 4; i++)
            ds.DrawLine(x0, y0 + i * 26, x0 + 210 - i * 28, y0 + 12 + i * 26, C(24, 255, 225, 200), 3);
    }

    void DrawPlatform(CanvasDrawingSession ds, float cx, double time)
    {
        float py = 798;
        // two small glass blocks behind disc
        GlassBlock(ds, 545, 700, 285, 34);
        GlassBlock(ds, 1095, 700, 285, 34);
        // disc side thickness
        ds.FillEllipse(cx, py + 26, 598, 104, C(110, 34, 22, 14));
        ds.FillEllipse(cx, py + 14, 598, 104, C(70, 55, 38, 24));
        // glass top
        using (var top = new CanvasRadialGradientBrush(ds, C(72, 255, 165, 70), C(20, 90, 58, 32)))
        {
            top.Center = new Vector2(cx, py); top.RadiusX = 598; top.RadiusY = 104;
            ds.FillEllipse(cx, py, 598, 104, top);
        }
        // concentric rings
        for (int i = 0; i < 7; i++)
        {
            float rx = 90 + i * 82, ry = rx * 0.174f;
            byte a = (byte)(215 - i * 24);
            ds.DrawEllipse(cx, py, rx, ry, C(a, 255, 175, 85), i == 6 ? 2.6f : 1.6f);
        }
        // radial spokes faint
        for (int i = 0; i < 24; i++)
        {
            double a = i * Math.PI / 12;
            ds.DrawLine(cx + 120 * (float)Math.Cos(a), py + 21 * (float)Math.Sin(a),
                        cx + 585 * (float)Math.Cos(a), py + 102 * (float)Math.Sin(a), C(34, 255, 180, 100), 1);
        }
        // bright front rim
        ds.DrawEllipse(cx, py + 24, 598, 104, C(230, 255, 190, 110), 2.4f);
        // centre glow
        using (var cg = new CanvasRadialGradientBrush(ds, C(200, 255, 215, 150), C(0, 255, 140, 40)))
        {
            cg.Center = new Vector2(cx, py); cg.RadiusX = 240; cg.RadiusY = 46;
            ds.FillEllipse(cx, py, 240, 46, cg);
        }
        ds.FillCircle(cx, py, 7, C(255, 255, 240, 210));
    }

    void GlassBlock(CanvasDrawingSession ds, float x, float y, float w, float h)
    {
        var topFace = new[] { new Vector2(x + 22, y), new Vector2(x + w, y - 8), new Vector2(x + w - 18, y + 14), new Vector2(x, y + 20) };
        var front = new[] { new Vector2(x, y + 20), new Vector2(x + w - 18, y + 14), new Vector2(x + w - 18, y + 14 + h), new Vector2(x, y + 20 + h) };
        using var g1 = CanvasGeometry.CreatePolygon(ds, front);
        ds.FillGeometry(g1, C(78, 200, 170, 140));
        ds.DrawGeometry(g1, C(150, 255, 205, 160), 1.4f);
        using var g2 = CanvasGeometry.CreatePolygon(ds, topFace);
        ds.FillGeometry(g2, C(115, 255, 215, 175));
        ds.DrawGeometry(g2, C(190, 255, 220, 180), 1.4f);
    }

    void DrawCoreRings(CanvasDrawingSession ds, float cx, float cy, float rr, double time, float alpha)
    {
        byte A(float v) => (byte)Math.Clamp(v * alpha, 0, 255);
        float[] radii = { 0.22f, 0.34f, 0.47f, 0.62f, 0.78f, 0.93f, 1.02f };
        for (int i = 0; i < radii.Length; i++)
        {
            float r = rr * radii[i];
            ds.DrawCircle(cx, cy, r, C(A(i % 2 == 0 ? 190 : 120), 255, 175, 85), i == radii.Length - 1 ? 3f : 1.7f);
        }
        // tick marks on outer ring
        for (int i = 0; i < 72; i++)
        {
            double a = i * Math.PI / 36 + time * 0.05;
            float r1 = rr * 0.96f, r2 = rr * (i % 6 == 0 ? 1.06f : 1.01f);
            ds.DrawLine(cx + r1 * (float)Math.Cos(a), cy + r1 * (float)Math.Sin(a),
                        cx + r2 * (float)Math.Cos(a), cy + r2 * (float)Math.Sin(a), C(A(150), 255, 190, 110), 1.6f);
        }
        // small square data marks inside core
        var rnd = new Random(11);
        for (int i = 0; i < 46; i++)
        {
            double a = rnd.NextDouble() * Math.PI * 2, r = rr * (0.35 + rnd.NextDouble() * 0.58);
            float x = cx + (float)(r * Math.Cos(a)), y = cy + (float)(r * Math.Sin(a));
            float s = 5 + (float)rnd.NextDouble() * 9;
            ds.FillRectangle(x - s / 2, y - s / 2, s, s, C(A(120), 255, 205, 150));
        }
        // bright centre
        using (var cg = new CanvasRadialGradientBrush(ds, C(A(255), 255, 245, 220), C(0, 255, 150, 50)))
        {
            cg.Center = new Vector2(cx, cy); cg.RadiusX = rr * 0.30f; cg.RadiusY = rr * 0.30f;
            ds.FillCircle(cx, cy, rr * 0.30f, cg);
        }
        ds.FillCircle(cx, cy, 9, C(A(255), 255, 252, 240));
        // cross flare
        ds.DrawLine(cx - rr * 0.42f, cy, cx + rr * 0.42f, cy, C(A(110), 255, 220, 170), 1.6f);
        ds.DrawLine(cx, cy - rr * 0.42f, cx, cy + rr * 0.42f, C(A(110), 255, 220, 170), 1.6f);
    }


    // v2.3: dynamo's exact blue MARK II core centre. Dark radial mask hides
    // the old orange core in the blue base; circular-alpha core image on top
    // (no black square), rotating outer rings + state glow/pulse.
    void DrawBlueCore(CanvasDrawingSession ds, CanvasBitmap core, float cx, float cy,
                      double time, JarvisState state, float alpha, double pulse)
    {
        using (var mask = new CanvasRadialGradientBrush(ds, new[]
        {
            new CanvasGradientStop { Position = 0f, Color = Color.FromArgb((byte)(238 * alpha), 2, 6, 12) },
            new CanvasGradientStop { Position = 0.72f, Color = Color.FromArgb((byte)(228 * alpha), 2, 6, 12) },
            new CanvasGradientStop { Position = 1f, Color = Color.FromArgb(0, 2, 6, 12) },
        }))
        {
            mask.Center = new Vector2(cx, cy); mask.RadiusX = 475; mask.RadiusY = 405;
            ds.FillEllipse(cx, cy, 475, 405, mask);
        }
        float size = (float)(662 * pulse);
        ds.DrawImage(core, new Windows.Foundation.Rect(cx - size / 2, cy - size / 2, size, size),
                     core.Bounds, alpha);
        // rotating outer rings (opposite directions; faster thinking/listening)
        double speed = state switch
        {
            JarvisState.Thinking => 0.85, JarvisState.Listening => 0.55,
            JarvisState.Speaking => 0.45, _ => 0.22,
        };
        byte ringA = (byte)((state == JarvisState.Idle ? 120 : 190) * alpha);
        foreach (var (rad, dir, wdt) in new[] { (338f, 1.0, 2.2f), (316f, -1.4, 1.6f) })
        {
            for (int i = 0; i < 36; i++)
            {
                if (i % 3 == 2) continue; // dashed arc segments
                double a0 = time * speed * dir + i * Math.PI * 2 / 36;
                double a1 = a0 + Math.PI * 2 / 36 * 0.72;
                ds.DrawLine(cx + rad * (float)Math.Cos(a0), cy + rad * (float)Math.Sin(a0),
                            cx + rad * (float)Math.Cos(a1), cy + rad * (float)Math.Sin(a1),
                            Color.FromArgb(ringA, 70, 195, 255), wdt);
            }
        }
        // state glow ring: listening cyan bright, speaking pulses, thinking sweeps
        float glowR = 292 + (state == JarvisState.Speaking ? (float)(14 * Math.Sin(time * 9)) : 0);
        byte glowA = (byte)((state == JarvisState.Idle ? 46 : 120) * alpha);
        ds.DrawCircle(cx, cy, glowR, Color.FromArgb(glowA, 60, 210, 255), 3f);
        if (state == JarvisState.Thinking)
        {
            double a0 = time * 2.4;
            for (int i = 0; i < 14; i++)
            {
                double a = a0 - i * 0.07;
                ds.FillCircle(cx + 292 * (float)Math.Cos(a), cy + 292 * (float)Math.Sin(a),
                              4.5f - i * 0.22f,
                              Color.FromArgb((byte)((220 - i * 14) * alpha), 120, 225, 255));
            }
        }
    }

    // Subtle animated overlays over exact base: orbit ring glow pulse +
    // chip glow at measured chip positions. No cartoon chips/rings.
    void DrawBaseGlowOverlays(CanvasDrawingSession ds, float cx, float cy, double time, JarvisState state, float morph)
    {
        float fade = 1 - morph * 0.8f;
        double speed = state == JarvisState.Thinking ? 0.55 : state == JarvisState.Speaking ? 0.4 : 0.22;
        foreach (var (rx, ry, rot) in new[] { (462f, 198f, -0.30f), (432f, 234f, 0.20f) })
        {
            var old = ds.Transform;
            ds.Transform = Matrix3x2.CreateRotation(rot + (float)(time * 0.015), new Vector2(cx, cy)) * old;
            byte a = (byte)((26 + 16 * Math.Sin(time * speed * 6)) * fade);
            ds.DrawEllipse(cx, cy, rx, ry, C(a, 255, 205, 155), 2.2f);
            ds.Transform = old;
        }
        // measured chip centres (design px)
        var chips = new[] { (558,208),(813,222),(1153,234),(1284,467),(1244,650),(337,474),(727,714),(970,736),(660,168),(1278,300) };
        for (int i = 0; i < chips.Length; i++)
        {
            double ph = time * 2.0 + i * 1.37;
            byte a = (byte)((20 + 18 * (0.5 + 0.5 * Math.Sin(ph))) * fade);
            using var g = new CanvasRadialGradientBrush(ds, C(a, 255, 140, 50), C(0, 255, 120, 30));
            g.Center = new Vector2(chips[i].Item1, chips[i].Item2); g.RadiusX = 52; g.RadiusY = 42;
            ds.FillEllipse(chips[i].Item1, chips[i].Item2, 52, 42, g);
        }
        // one comet sparkle travelling the main orbit
        float ca = (float)(time * speed);
        float px = cx + 462 * MathF.Cos(ca), py = cy + 198 * MathF.Sin(ca) - 60 * MathF.Sin(ca) * MathF.Cos(ca);
        ds.FillCircle(px, py, 3.6f, C((byte)(200 * fade), 255, 235, 200));
    }

    void DrawOrbitRings(CanvasDrawingSession ds, float cx, float cy, float rr, double time, bool behind)
    {
        var rings = new[]
        {
            (rx: 1.58f, ry: 0.64f, rot: -0.30f, a: (byte)185),
            (rx: 1.48f, ry: 0.80f, rot: 0.20f, a: (byte)140),
            (rx: 1.26f, ry: 1.08f, rot: 0.06f, a: (byte)90),
        };
        foreach (var (rx, ry, rot, a) in rings)
        {
            var old = ds.Transform;
            ds.Transform = Matrix3x2.CreateRotation(rot + (float)(time * 0.02), new Vector2(cx, cy)) * old;
            ds.DrawEllipse(cx, cy, rr * rx, rr * ry, C(behind ? (byte)(a / 2) : a, 255, 205, 155), 1.7f);
            ds.Transform = old;
        }
    }

    void DrawChips(CanvasDrawingSession ds, float cx, float cy, float rr, double time, SceneAssets? assets = null)
    {
        // larger red-orange rectangular chips orbiting (target)
        for (int i = 0; i < 12; i++)
        {
            double a = time * 0.14 + i * Math.PI * 2 / 12 + 0.35;
            float x = cx + rr * 1.48f * (float)Math.Cos(a);
            float y = cy + rr * 0.94f * (float)Math.Sin(a);
            float depth = 0.78f + 0.30f * (float)(Math.Sin(a) * 0.5 + 0.5);
            float w = 48 * depth, h = 37 * depth; // measured chip ~79x66 incl glow
            var old = ds.Transform;
            ds.Transform = Matrix3x2.CreateRotation((float)a * 0.55f + 0.5f, new Vector2(x, y)) * old;
            var chipBmp = assets != null && assets.Chips.Count > 0 ? assets.Chips[(i * 3 + 2) % assets.Chips.Count] : null;
            if (chipBmp != null)
            {
                ds.FillRoundedRectangle(x - w/2 - 8, y - h/2 - 8, w + 16, h + 16, 10, 10, C(72, 255, 110, 30));
                float bw = w * 1.18f, bh = bw * (float)(chipBmp.Bounds.Height / chipBmp.Bounds.Width);
                ds.DrawImage(chipBmp, new Windows.Foundation.Rect(x - bw/2, y - bh/2, bw, bh), chipBmp.Bounds, 0.98f);
                ds.Transform = old;
                continue;
            }
            // glow
            ds.FillRoundedRectangle(x - w / 2 - 5, y - h / 2 - 5, w + 10, h + 10, 6, 6, C(55, 255, 90, 20));
            using (var fill = new CanvasLinearGradientBrush(ds, C(235, 215, 70, 18), C(235, 120, 32, 8)))
            {
                fill.StartPoint = new Vector2(x - w / 2, y - h / 2);
                fill.EndPoint = new Vector2(x + w / 2, y + h / 2);
                ds.FillRoundedRectangle(x - w / 2, y - h / 2, w, h, 4, 4, fill);
            }
            ds.DrawRoundedRectangle(x - w / 2, y - h / 2, w, h, 4, 4, C(255, 255, 190, 120), 1.8f);
            ds.DrawRoundedRectangle(x - w / 2 + 7, y - h / 2 + 6, w - 14, h - 12, 3, 3, C(190, 255, 215, 170), 1.2f);
            ds.DrawLine(x - w * 0.28f, y, x + w * 0.28f, y, C(230, 255, 225, 185), 3);
            ds.FillCircle(x, y, 3.2f, C(255, 255, 240, 210));
            ds.Transform = old;
        }
    }

    void DrawComets(CanvasDrawingSession ds, float cx, float cy, float rr, double time)
    {
        for (int i = 0; i < 3; i++)
        {
            float a0 = (float)(time * 0.35 + i * 2.1);
            float rad = rr * (1.58f + 0.1f * i);
            Vector2 P(float a) => new(cx + rad * MathF.Cos(a), cy + rad * 0.72f * MathF.Sin(a));
            for (int s = 0; s < 10; s++)
            {
                float t0 = a0 + s * 0.035f;
                ds.DrawLine(P(t0), P(t0 + 0.035f), C((byte)(40 + s * 20), 255, 195, 120), 2.6f);
            }
            ds.FillCircle(P(a0 + 0.36f), 4.5f, C(255, 255, 235, 200));
        }
    }

    void DrawRocketSolid(CanvasDrawingSession ds, float cx, float cy, float rr, float k)
    {
        byte a = (byte)(92 * k);
        ds.FillEllipse(cx, cy - rr * 0.22f, rr * 0.21f, rr * 0.72f, C(a, 255, 195, 130));
        ds.FillCircle(cx, cy - rr * 0.42f, rr * 0.105f, C((byte)Math.Min(255, a + 70), 28, 58, 88));
        ds.DrawCircle(cx, cy - rr * 0.42f, rr * 0.105f, C((byte)Math.Min(255, a + 70), 255, 200, 140), 2.5f);
        foreach (float side in new[] { -1f, 1f })
        {
            var fin = new[]
            {
                new Vector2(cx + side * rr * 0.18f, cy + rr * 0.28f),
                new Vector2(cx + side * rr * 0.52f, cy + rr * 0.78f),
                new Vector2(cx + side * rr * 0.16f, cy + rr * 0.72f),
            };
            using var g = CanvasGeometry.CreatePolygon(ds, fin);
            ds.FillGeometry(g, C(a, 225, 95, 30));
        }
    }

    static CanvasBitmap MakeDot(CanvasDrawingSession ds)
    {
        var rt = new CanvasRenderTarget(ds, 3, 3, 96);
        using (var d = rt.CreateDrawingSession()) { d.Clear(C(0, 0, 0, 0)); d.FillCircle(1.5f, 1.5f, 1.4f, C(255, 255, 255, 255)); }
        return rt;
    }

    // ---- Floating glass cards: perspective quads like target photo ----
    // Local card space: polygon with perspective insets, drawn under rotation+skew transform.
    void GlassCard(CanvasDrawingSession ds, float x, float y, float w, float h, float rotDeg,
                   float insetTop, float insetBottom, Action<CanvasDrawingSession, float, float> content)
    {
        var pts = new[]
        {
            new Vector2(insetTop, 0), new Vector2(w, h * 0.045f),
            new Vector2(w - insetBottom, h), new Vector2(0, h * 0.94f),
        };
        var old = ds.Transform;
        var m = Matrix3x2.CreateRotation(rotDeg * MathF.PI / 180f, new Vector2(w / 2, h / 2))
                * Matrix3x2.CreateTranslation(x, y) * old;
        ds.Transform = m;
        using var g = CanvasGeometry.CreatePolygon(ds, pts);
        // outer glow
        ds.DrawGeometry(g, C(70, 255, 150, 60), 7);
        // translucent glass fill, brighter top-left
        using (var fill = new CanvasLinearGradientBrush(ds, C(118, 52, 42, 36), C(88, 14, 12, 12)))
        {
            fill.StartPoint = new Vector2(0, 0); fill.EndPoint = new Vector2(w, h);
            ds.FillGeometry(g, fill);
        }
        // faint inner grid (target cards have hologram grid)
        for (int i = 1; i < 6; i++)
            ds.DrawLine(w * i / 6, 6, w * i / 6 - 8, h - 6, C(20, 255, 220, 190), 1);
        for (int i = 1; i < 5; i++)
            ds.DrawLine(6, h * i / 5, w - 6, h * i / 5 + 4, C(16, 255, 220, 190), 1);
        // bright edge + inner edge
        ds.DrawGeometry(g, C(235, 255, 195, 130), 2.2f);
        var inner = pts.Select(p => new Vector2(
            p.X + (w / 2 - p.X) * 0.035f, p.Y + (h / 2 - p.Y) * 0.05f)).ToArray();
        using var gi = CanvasGeometry.CreatePolygon(ds, inner);
        ds.DrawGeometry(gi, C(90, 255, 220, 185), 1.1f);
        // corner ticks
        ds.DrawLine(pts[0], pts[0] + new Vector2(26, 2), C(255, 255, 225, 185), 3);
        ds.DrawLine(pts[2], pts[2] + new Vector2(-26, -2), C(255, 255, 225, 185), 3);
        content(ds, w, h);
        ds.Transform = old;
    }

    // Target text (zoom analysis v1.4): clean humanist sans, light weight,
    // NOT squared Rajdhani. Segoe UI Light/Semilight (Windows system font)
    // matches target glyph shapes; headers Semilight semibold + tracking.
    static CanvasTextFormat Fmt(float size, bool bold = false) => new()
    {
        FontSize = size,
        FontFamily = bold ? "Segoe UI Semibold" : "Segoe UI Semilight",
        FontWeight = new Windows.UI.Text.FontWeight { Weight = (ushort)(bold ? 600 : 400) },
    };
    static CanvasTextFormat FmtLight(float size) => new()
    {
        FontSize = size,
        FontFamily = "Segoe UI Light",
        FontWeight = new Windows.UI.Text.FontWeight { Weight = 300 },
    };
    static CanvasTextFormat FmtPill(float size) => new()
    {
        FontSize = size,
        FontFamily = "Segoe UI",
        FontWeight = new Windows.UI.Text.FontWeight { Weight = 400 },
    };
    // plain white text, soft dark shadow only (target has NO orange glow;
    // v1.3 glow made text blurry/bold)
    static void GlowText(CanvasDrawingSession d, string t, float x, float y, Color c, CanvasTextFormat f)
    {
        d.DrawText(t, x + 0.8f, y + 0.8f, C(120, 0, 0, 0), f);
        d.DrawText(t, x, y, c, f);
    }
    // Text-fit fix: text must never overflow its card. Measure real glyph width,
    // shrink font to fit maxW, ellipsis-truncate only as last resort.
    static float TextWidth(CanvasDrawingSession d, string t, CanvasTextFormat f)
    {
        using var l = new CanvasTextLayout(d.Device, t, f, 3000, 300);
        return (float)l.LayoutBounds.Width;
    }
    static void FitGlowText(CanvasDrawingSession d, string t, float x, float y, float maxW, Color c, float size, bool bold = false)
    {
        float sz = size;
        while (sz > 12 && TextWidth(d, t, Fmt(sz, bold)) > maxW) sz -= 0.5f;
        while (t.Length > 4 && TextWidth(d, t, Fmt(sz, bold)) > maxW) t = t[..^2].TrimEnd() + "\u2026";
        GlowText(d, t, x, y, c, Fmt(sz, bold));
    }
    static void Divider(CanvasDrawingSession d, float x, float y, float w)
    {
        using var g = new CanvasLinearGradientBrush(d, C(150, 255, 190, 120), C(0, 255, 170, 90));
        g.StartPoint = new Vector2(x, y); g.EndPoint = new Vector2(x + w, y);
        d.FillRectangle(x, y, w, 1.1f, g);
    }
    static void CalIcon(CanvasDrawingSession d, float x, float y)
    {
        d.DrawRoundedRectangle(x, y, 21, 19, 2, 2, Amber, 1.7f);
        d.DrawLine(x, y + 6, x + 21, y + 6, Amber, 1.7f);
        d.DrawLine(x + 7, y - 3, x + 7, y + 3, Amber, 2.4f);
        d.DrawLine(x + 15, y - 3, x + 15, y + 3, Amber, 1.9f);
        d.FillCircle(x + 6, y + 12, 1.4f, Amber); d.FillCircle(x + 12, y + 12, 1.4f, Amber);
    }
    static void BrainIcon(CanvasDrawingSession d, float x, float y)
    {
        d.DrawCircle(x, y, 11, Amber, 1.7f);
        d.DrawLine(x, y - 11, x, y + 11, Amber, 1.4f);
        d.DrawEllipse(x - 5, y - 3.5f, 4.5f, 3.8f, Amber, 1.3f);
        d.DrawEllipse(x + 5, y - 3.5f, 4.5f, 3.8f, Amber, 1.3f);
        d.DrawEllipse(x - 5, y + 4.5f, 4.5f, 3.8f, Amber, 1.3f);
        d.DrawEllipse(x + 5, y + 4.5f, 4.5f, 3.8f, Amber, 1.3f);
    }
    static void GearIcon(CanvasDrawingSession d, float x, float y)
    {
        for (int i = 0; i < 8; i++)
        {
            float a = i * MathF.PI / 4;
            d.DrawLine(x + 8.5f * MathF.Cos(a), y + 8.5f * MathF.Sin(a),
                       x + 12.5f * MathF.Cos(a), y + 12.5f * MathF.Sin(a), Amber, 2.8f);
        }
        d.DrawCircle(x, y, 9, Amber, 1.9f);
        d.FillCircle(x, y, 2.8f, Amber);
    }


    // Live glass cards v1.4: text rendered to offscreen plane, then TRUE
    // perspective homography warp (PerspectiveTransformEffect) onto the
    // measured card quad corners, so glyphs foreshorten with the card.
    readonly Dictionary<string, (string sig, CanvasRenderTarget rt,
        Transform3DEffect fx)> _textCache = new();
    void TexturedCard(CanvasDrawingSession ds, CanvasBitmap? bmp, float x, float y, float w, float h,
                      Vector2[] corners, string sig, Action<CanvasDrawingSession> text)
    {
        var center = new Vector2(w / 2, h / 2);
        var old = ds.Transform;
        if (bmp != null)
        {
            float ry = 1086;
            ds.Transform = Matrix3x2.CreateScale(1f, -0.38f, new Vector2(0, 0))
                * Matrix3x2.CreateTranslation(x, ry) * old;
            ds.DrawImage(bmp, new Windows.Foundation.Rect(0, 0, w, h), bmp.Bounds, 0.05f);
        }
        var m = Matrix3x2.CreateTranslation(x, y) * old;
        ds.Transform = m;
        if (bmp != null)
        {
            using (var glow = new CanvasRadialGradientBrush(ds, C(88, 255, 165, 75), C(0, 255, 120, 30)))
            {
                glow.Center = center; glow.RadiusX = w * 0.62f; glow.RadiusY = h * 0.72f;
                ds.FillEllipse(center, w * 0.62f, h * 0.72f, glow);
            }
            ds.DrawImage(bmp, new Windows.Foundation.Rect(0, 0, w, h), bmp.Bounds, 1f);
        }
        string key = $"{x},{y},{w},{h}";
        if (!_textCache.TryGetValue(key, out var entry) || entry.sig != sig)
        {
            entry.rt?.Dispose();
            var rt = new CanvasRenderTarget(ds, w, h, 192); // 2x supersample
            using (var tds = rt.CreateDrawingSession())
            {
                tds.Clear(C(0, 0, 0, 0));
                text(tds);
            }
            // v3.2: homography solve + effect object cached per card
            // (was: 8x8 solve + new effect, 4 cards, every frame)
            var fx = entry.fx ?? new Transform3DEffect
            {
                TransformMatrix = Homography(w, h, corners),
            };
            fx.Source = rt;
            entry = (sig, rt, fx);
            _textCache[key] = entry;
        }
        ds.DrawImage(entry.fx);
        ds.Transform = old;
    }
    static System.Numerics.Matrix4x4 Homography(float w, float h, Vector2[] q)
    {
        // solve (0,0)->q0 (w,0)->q1 (w,h)->q2 (0,h)->q3, X=ax+by+c Y=dx+ey+f W=gx+hy+1
        double[,] A = new double[8, 9];
        var src = new[] { (0.0, 0.0), ((double)w, 0.0), ((double)w, (double)h), (0.0, (double)h) };
        for (int i = 0; i < 4; i++)
        {
            double x = src[i].Item1, y = src[i].Item2, X = q[i].X, Y = q[i].Y;
            A[2*i,0]=x; A[2*i,1]=y; A[2*i,2]=1; A[2*i,6]=-x*X; A[2*i,7]=-y*X; A[2*i,8]=X;
            A[2*i+1,3]=x; A[2*i+1,4]=y; A[2*i+1,5]=1; A[2*i+1,6]=-x*Y; A[2*i+1,7]=-y*Y; A[2*i+1,8]=Y;
        }
        for (int col = 0; col < 8; col++)
        {
            int piv = col; for (int r = col; r < 8; r++) if (Math.Abs(A[r,col]) > Math.Abs(A[piv,col])) piv = r;
            for (int c = 0; c < 9; c++) (A[col,c], A[piv,c]) = (A[piv,c], A[col,c]);
            double d = A[col,col];
            for (int c = 0; c < 9; c++) A[col,c] /= d;
            for (int r = 0; r < 8; r++) if (r != col) { double f = A[r,col]; for (int c = 0; c < 9; c++) A[r,c] -= f * A[col,c]; }
        }
        float a=(float)A[0,8], b=(float)A[1,8], c2=(float)A[2,8], d2=(float)A[3,8],
              e=(float)A[4,8], f2=(float)A[5,8], g=(float)A[6,8], hh=(float)A[7,8];
        return new System.Numerics.Matrix4x4(a, d2, 0, g,  b, e, 0, hh,  0, 0, 1, 0,  c2, f2, 0, 1);
    }
    // inset quad corners toward centroid (text plane inside glass edge)
    static Vector2[] Quad(float inset, params Vector2[] c)
    {
        var cen = new Vector2(c.Average(p => p.X), c.Average(p => p.Y));
        return c.Select(p => p + (cen - p) * inset).ToArray();
    }

    // v3.2: card data was 3 SQLite queries + battery/uptime EVERY frame.
    // Cache 1s; clock/battery text still updates within a second.
    DateTime _cardDataAt = DateTime.MinValue;
    (int count, string last) _cardStats;
    List<string>? _cardAgenda;
    (int count, string recent) _cardMem;
    string _cardBatt = "", _cardUptime = "";
    void DrawTexturedCards(CanvasDrawingSession ds, SceneAssets a, JarvisState state, string reply, string pillText = "Ask Jarvis anything", bool baseMode = false, bool hideRightCards = false)
    {
        // Exact measured target bboxes + alpha-measured card corners.
        // Text plane layout/sizes from zoom crops: header 20, body 19,
        // small 16.5, clock 47 Light, status 15.5 tracked caps.
        string clock = DateTime.Now.ToString("hh:mm"), ampm = DateTime.Now.ToString("tt");
        if ((DateTime.Now - _cardDataAt).TotalMilliseconds > 1000)
        {
            _cardDataAt = DateTime.Now;
            _cardStats = JarvisCore.ChatStats();
            _cardAgenda = ToolStore.AgendaLines();
            _cardMem = MemoryStore.CardInfo();
            _cardBatt = BatteryText(); _cardUptime = UptimeText();
        }
        var stats = _cardStats; var agenda = _cardAgenda; var mem = _cardMem;
        string sig = JarvisTheme.Name + clock + ampm + stats.count + stats.last + _cardBatt + _cardUptime + state +
                     mem.count + mem.recent +
                     (agenda == null ? "empty" : string.Join("|", agenda));
        // Alignment audit v1.9.1: every card uses ONE left column
        // (icon/divider/body share the inset), headers fit-measured so
        // they never clip, body maxW reaches the inner right edge,
        // even line spacing, empty states vertically balanced.
        TexturedCard(ds, baseMode ? null : a.Clock, 150, 46, 325, 195,
            Quad(0.02f, new Vector2(51, 8), new Vector2(307, 70), new Vector2(283, 185), new Vector2(6, 143)), sig, d =>
        {
            GlowText(d, clock, 62, 24, Cream, Fmt(52));
            float clockW = TextWidth(d, clock, Fmt(52));
            GlowText(d, ampm, 62 + clockW + 10, 50, Cream, Fmt(19, true));
            d.DrawCircle(74, 122, 11, Cream, 1.7f);
            d.DrawLine(74, 122, 74, 114, Cream, 1.7f); d.DrawLine(74, 122, 80, 126, Cream, 1.7f);
            FitGlowText(d, "STATUS: ONLINE", 96, 104, 150, Cream, 16.5f, true);
            float statusW = TextWidth(d, "STATUS: ONLINE", Fmt(16.5f, true));
            d.FillCircle(96 + Math.Min(statusW, 150) + 14, 113, 3.6f, C(255, 80, 255, 150));
            FitGlowText(d, "LINK: SECURE", 96, 130, 150, Cream, 16.5f, true);
        });
        TexturedCard(ds, baseMode ? null : a.Agenda, 104, 390, 404, 315,
            Quad(0.02f, new Vector2(27, 13), new Vector2(371, 68), new Vector2(389, 294), new Vector2(9, 245)), sig, d =>
        {
            CalIcon(d, 54, 40);
            FitGlowText(d, "TODAY'S AGENDA", 86, 38, 270, Amber, 22, true);
            Divider(d, 54, 74, 302);
            if (agenda != null)
            {
                float y = 106;
                foreach (var line in agenda)
                {
                    FitGlowText(d, line, 54, y, 302, Cream, 20.5f);
                    y += 60;
                }
            }
            else
            {
                FitGlowText(d, "No reminders today", 54, 112, 302, Cream, 21);
                FitGlowText(d, "Say: remind me to call", 58, 182, 298, C(255, 216, 202, 186), 18.5f);
                FitGlowText(d, "in 2 minutes", 62, 214, 294, C(255, 216, 202, 186), 18.5f);
            }
        });
        if (!hideRightCards) {
        TexturedCard(ds, baseMode ? null : a.Memory, 1509, 246, 370, 272,
            Quad(0.02f, new Vector2(26, 36), new Vector2(363, 10), new Vector2(357, 264), new Vector2(13, 245)), sig, d =>
        {
            BrainIcon(d, 60, 48);
            FitGlowText(d, "MEMORY", 84, 36, 256, Amber, 22, true);
            Divider(d, 48, 70, 292);
            FitGlowText(d, "Recent:", 48, 88, 292, Cream, 20.5f);
            FitGlowText(d, mem.recent.Length > 0 ? mem.recent : stats.last, 48, 118, 292, Cream, 20.5f);
            FitGlowText(d, $"Memories: {mem.count}  ·  Chats: {stats.count}", 48, 150, 292, Cream, 20.5f);
            FitGlowText(d, "Last updated: " + DateTime.Now.ToString("hh:mm tt"), 48, 188, 292, Cream, 18);
        });
        if (!baseMode && a.Memory != null)
            ds.DrawImage(a.Memory, new Windows.Foundation.Rect(1392, 518, 104, 124), a.Memory.Bounds, 0.38f);
        TexturedCard(ds, baseMode ? null : a.System, 1451, 498, 428, 206,
            Quad(0.02f, new Vector2(30, 25), new Vector2(425, 5), new Vector2(406, 185), new Vector2(13, 161)), sig, d =>
        {
            GearIcon(d, 60, 46);
            FitGlowText(d, "SYSTEM", 84, 34, 294, Amber, 22, true);
            Divider(d, 48, 66, 330);
            string batt = BatteryText(); // e.g. "35% Discharging"
            string pct = batt.Split(' ')[0];
            string battState = batt.Contains(' ') ? batt[(batt.IndexOf(' ') + 1)..] : "";
            FitGlowText(d, $"Power: {pct}  |  Cooling: Nominal", 48, 88, 330, Cream, 19.5f);
            FitGlowText(d, $"Uptime: {UptimeText()}" + (battState.Length > 0 ? $"  \u00b7  {battState}" : ""), 48, 122, 330, Cream, 19.5f);
        });
        }
        if (!string.IsNullOrEmpty(reply))
        {
            var rf = Fmt(22); rf.HorizontalAlignment = CanvasHorizontalAlignment.Center;
            ds.DrawText(reply, new Windows.Foundation.Rect(560, 858, 800, 38), C(255, 255, 235, 210), rf);
        }
        // v5.8.4 frosted-glass Ask pill: blurred scene backdrop
        // sampled through the pill, single soft edge, blue platform
        // reflection, centred text, glass mic/send orbs. No opaque
        // mask, no black shadow blob, no double neon ring.
        var backdrop = baseMode
            ? (JarvisTheme.Blue && a.BaseBlue != null ? a.BaseBlue : a.Base)
            : null;
        DrawRealGlassPill(ds, pillText, backdrop);
    }

    // Cached blurred backdrop for the pill (scene behind the glass).
    CanvasRenderTarget? _pillBackdrop;
    bool _pillBackdropBlue;
    CanvasRenderTarget? PillBackdrop(CanvasDrawingSession ds, CanvasBitmap? backdrop)
    {
        if (backdrop == null) return null;
        if (_pillBackdrop != null && _pillBackdropBlue == JarvisTheme.Blue)
            return _pillBackdrop;
        try
        {
            _pillBackdrop?.Dispose();
            var rt = new CanvasRenderTarget(ds, AskGlass.PillW, AskGlass.PillH, 96);
            using (var bds = rt.CreateDrawingSession())
            {
                using var blur = new GaussianBlurEffect
                { Source = backdrop, BlurAmount = 10f,
                  BorderMode = EffectBorderMode.Soft };
                // sample the exact scene region behind the pill, blurred
                bds.DrawImage(blur,
                    new Windows.Foundation.Rect(0, 0, AskGlass.PillW, AskGlass.PillH),
                    new Windows.Foundation.Rect(AskGlass.PillX, AskGlass.PillY,
                                                AskGlass.PillW, AskGlass.PillH),
                    1f, CanvasImageInterpolation.Linear);
            }
            _pillBackdrop = rt;
            _pillBackdropBlue = JarvisTheme.Blue;
            return rt;
        }
        catch { _pillBackdrop = null; return null; }
    }

    static Color GlassCol(byte a, byte br, byte bg, byte bb,
                          byte or, byte og, byte ob) =>
        JarvisTheme.Blue ? Color.FromArgb(a, br, bg, bb)
                         : Color.FromArgb(a, or, og, ob);

    void DrawRealGlassPill(CanvasDrawingSession ds, string pillText,
                           CanvasBitmap? backdrop)
    {
        float px = AskGlass.PillX, py = AskGlass.PillY;
        float pw = AskGlass.PillW, ph = AskGlass.PillH, rad = ph / 2;
        float cx = AskGlass.CentreX, cy = AskGlass.CentreY;

        // soft BLUE glow/reflection on the platform under the pill
        // (never a black shadow blob)
        using (var refl = new CanvasRadialGradientBrush(ds, new[]
        {
            new CanvasGradientStop { Position = 0f,
                Color = GlassCol(74, 45, 160, 255, 255, 150, 60) },
            new CanvasGradientStop { Position = 0.55f,
                Color = GlassCol(34, 30, 120, 235, 235, 110, 35) },
            new CanvasGradientStop { Position = 1f,
                Color = GlassCol(0, 20, 90, 220, 220, 90, 25) },
        }))
        {
            refl.Center = new Vector2(cx, py + ph + 12);
            refl.RadiusX = pw * 0.55f; refl.RadiusY = 30;
            ds.FillEllipse(cx, py + ph + 12, pw * 0.55f, 30, refl);
        }
        using (var core = new CanvasRadialGradientBrush(ds,
            GlassCol(88, 130, 215, 255, 255, 205, 150),
            GlassCol(0, 60, 160, 255, 255, 140, 50)))
        {
            core.Center = new Vector2(cx, py + ph + 7);
            core.RadiusX = pw * 0.36f; core.RadiusY = 15;
            ds.FillEllipse(cx, py + ph + 7, pw * 0.36f, 15, core);
        }

        // single soft glowing edge: halo strokes share the pill
        // centreline (falloff only, no second offset ring)
        ds.DrawRoundedRectangle(px, py, pw, ph, rad, rad,
            GlassCol(24, 60, 175, 255, 255, 150, 60), 11f);
        ds.DrawRoundedRectangle(px, py, pw, ph, rad, rad,
            GlassCol(42, 70, 190, 255, 255, 165, 75), 5.5f);

        // frosted glass body, clipped to the pill shape
        using var clip = CanvasGeometry.CreateRoundedRectangle(
            ds, px, py, pw, ph, rad, rad);
        using (ds.CreateLayer(1f, clip))
        {
            var blurred = PillBackdrop(ds, backdrop);
            if (blurred != null)
                ds.DrawImage(blurred, px, py);
            // translucent tint over the blurred scene (see-through)
            using (var tint = new CanvasLinearGradientBrush(ds, new[]
            {
                new CanvasGradientStop { Position = 0f,
                    Color = GlassCol(52, 96, 175, 255, 255, 190, 120) },
                new CanvasGradientStop { Position = 0.42f,
                    Color = GlassCol(27, 18, 74, 145, 145, 74, 18) },
                new CanvasGradientStop { Position = 1f,
                    Color = GlassCol(62, 6, 34, 86, 86, 34, 6) },
            }))
            {
                tint.StartPoint = new Vector2(px, py);
                tint.EndPoint = new Vector2(px, py + ph);
                ds.FillRoundedRectangle(px, py, pw, ph, rad, rad, tint);
            }
            // diagonal sheen from top-left, fading out mid-pill
            using (var sheen = new CanvasLinearGradientBrush(ds, new[]
            {
                new CanvasGradientStop { Position = 0f,
                    Color = Color.FromArgb(36, 255, 255, 255) },
                new CanvasGradientStop { Position = 0.38f,
                    Color = Color.FromArgb(16, 255, 255, 255) },
                new CanvasGradientStop { Position = 0.62f,
                    Color = Color.FromArgb(0, 255, 255, 255) },
            }))
            {
                sheen.StartPoint = new Vector2(px, py);
                sheen.EndPoint = new Vector2(px + pw * 0.72f, py + ph);
                ds.FillRoundedRectangle(px, py, pw, ph, rad, rad, sheen);
            }
            // inner top highlight: bright at the top rim, gone by 40%
            using (var hi = new CanvasLinearGradientBrush(ds, new[]
            {
                new CanvasGradientStop { Position = 0f,
                    Color = GlassCol(185, 225, 248, 255, 255, 240, 220) },
                new CanvasGradientStop { Position = 0.35f,
                    Color = GlassCol(46, 170, 225, 255, 255, 215, 170) },
                new CanvasGradientStop { Position = 1f,
                    Color = GlassCol(0, 140, 210, 255, 255, 200, 140) },
            }))
            {
                hi.StartPoint = new Vector2(px, py);
                hi.EndPoint = new Vector2(px, py + ph);
                ds.DrawRoundedRectangle(px + 2, py + 2, pw - 4, ph - 4,
                    rad - 2, rad - 2, hi, 1.5f);
            }
        }

        // the one crisp edge: gradient, brightest on top
        using (var edge = new CanvasLinearGradientBrush(ds, new[]
        {
            new CanvasGradientStop { Position = 0f,
                Color = GlassCol(238, 218, 246, 255, 255, 242, 222) },
            new CanvasGradientStop { Position = 0.5f,
                Color = GlassCol(175, 92, 198, 255, 255, 178, 92) },
            new CanvasGradientStop { Position = 1f,
                Color = GlassCol(155, 58, 162, 255, 255, 148, 58) },
        }))
        {
            edge.StartPoint = new Vector2(px, py);
            edge.EndPoint = new Vector2(px, py + ph);
            ds.DrawRoundedRectangle(px, py, pw, ph, rad, rad, edge, 2f);
        }

        // Design B segment dividers (soft glass lines)
        foreach (float dx in new[] { AskGlass.DividerL, AskGlass.DividerR })
        {
            ds.DrawLine(dx, cy - 30, dx, cy + 30,
                GlassCol(90, 150, 220, 255, 255, 200, 140), 1.6f);
            ds.DrawLine(dx + 1.6f, cy - 30, dx + 1.6f, cy + 30,
                Color.FromArgb(38, 255, 255, 255), 1f);
        }
        DrawGlassOrb(ds, AskGlass.AttachX, cy, mic: false, kind: 2);
        DrawGlassOrb(ds, AskGlass.MicX, cy, mic: true);
        DrawPillText(ds, pillText);
        DrawGlassOrb(ds, AskGlass.ChatX, cy, mic: false, kind: 3);
        DrawGlassOrb(ds, AskGlass.SendX, cy, mic: false);
    }

    // Mic/send as glass orbs inside the pill: translucent radial
    // fill, specular highlight, soft accent glow, crisp icon.
    void DrawGlassOrb(CanvasDrawingSession ds, float ox, float oy, bool mic, int kind = 0)
    {
        float r = kind >= 2 ? AskGlass.SmallOrbR : AskGlass.OrbR;
        using (var halo = new CanvasRadialGradientBrush(ds,
            GlassCol(72, 55, 180, 255, 255, 165, 70),
            GlassCol(0, 40, 150, 255, 255, 140, 45)))
        {
            halo.Center = new Vector2(ox, oy);
            halo.RadiusX = r + 15; halo.RadiusY = r + 15;
            ds.FillCircle(ox, oy, r + 15, halo);
        }
        using (var fill = new CanvasRadialGradientBrush(ds, new[]
        {
            new CanvasGradientStop { Position = 0f,
                Color = GlassCol(118, 155, 218, 255, 255, 218, 155) },
            new CanvasGradientStop { Position = 0.55f,
                Color = GlassCol(104, 34, 96, 175, 175, 96, 34) },
            new CanvasGradientStop { Position = 1f,
                Color = GlassCol(122, 10, 46, 98, 98, 46, 10) },
        }))
        {
            fill.Center = new Vector2(ox - 11, oy - 13);
            fill.RadiusX = r + 16; fill.RadiusY = r + 16;
            ds.FillCircle(ox, oy, r, fill);
        }
        ds.DrawCircle(ox, oy, r,
            GlassCol(205, 165, 228, 255, 255, 222, 165), 1.7f);
        // specular highlight, tilted like light on a glass sphere
        var oldT = ds.Transform;
        ds.Transform = Matrix3x2.CreateRotation(-0.45f, new Vector2(ox - 11, oy - 16)) * oldT;
        ds.FillEllipse(ox - 12, oy - 18, 6f, 3.2f,
            Color.FromArgb(135, 255, 255, 255));
        ds.Transform = oldT;
        var icon = GlassCol(255, 242, 251, 255, 255, 250, 242);
        if (kind == 2)
        {
            // paperclip: tilted rounded strokes
            var oldT2 = ds.Transform;
            ds.Transform = Matrix3x2.CreateRotation(0.6f, new Vector2(ox, oy)) * oldT2;
            ds.DrawRoundedRectangle(ox - 5, oy - 15, 10, 30, 5, 5, icon, 3f);
            ds.DrawRoundedRectangle(ox - 10, oy - 10, 20, 26, 10, 10, icon, 3f);
            ds.Transform = oldT2;
        }
        else if (kind == 3)
        {
            // chat bubble with tail + dots
            ds.FillRoundedRectangle(ox - 15, oy - 12, 30, 22, 8, 8, icon);
            var tail = new[] { new Vector2(ox - 8, oy + 9),
                new Vector2(ox - 12, oy + 18), new Vector2(ox + 2, oy + 10) };
            using var gt = CanvasGeometry.CreatePolygon(ds, tail);
            ds.FillGeometry(gt, icon);
            var dot = GlassCol(255, 20, 90, 160, 160, 90, 20);
            foreach (float ddx in new[] { -8f, 0f, 8f })
                ds.FillCircle(ox + ddx, oy - 1, 2.6f, dot);
        }
        else if (mic)
        {
            ds.FillRoundedRectangle(ox - 6.5f, oy - 17, 13, 23, 6.5f, 6.5f, icon);
            for (int si = 0; si < 12; si++)
            {
                float a1 = si * MathF.PI / 12, a2 = (si + 1) * MathF.PI / 12;
                ds.DrawLine(ox + 13.5f * MathF.Cos(a1), oy + 3 + 12.5f * MathF.Sin(a1),
                            ox + 13.5f * MathF.Cos(a2), oy + 3 + 12.5f * MathF.Sin(a2),
                            icon, 2.8f);
            }
            ds.DrawLine(ox, oy + 15.5f, ox, oy + 21, icon, 2.8f);
            ds.DrawLine(ox - 6, oy + 21, ox + 6, oy + 21, icon, 2.8f);
        }
        else
        {
            var arrow = new[]
            {
                new Vector2(ox - 10, oy - 12), new Vector2(ox + 15, oy),
                new Vector2(ox - 10, oy + 12), new Vector2(ox - 4.5f, oy),
            };
            using var ga = CanvasGeometry.CreatePolygon(ds, arrow);
            ds.FillGeometry(ga, icon);
        }
    }

    // Ask text optically centred on the pill centre (960,960):
    // centre the glyph ink box, not the line box.
    void DrawPillText(CanvasDrawingSession ds, string pillText)
    {
        if (string.IsNullOrEmpty(pillText)) return;
        var f = FmtPill(32);
        using var layout = new CanvasTextLayout(ds.Device, pillText, f, 500, 80);
        var ink = layout.DrawBounds;
        float x = AskGlass.CentreX - (float)(ink.X + ink.Width / 2);
        float y = AskGlass.CentreY - (float)(ink.Y + ink.Height / 2);
        bool placeholder = pillText == "Ask Jarvis anything";
        var col = placeholder
            ? GlassCol(222, 208, 234, 255, 255, 236, 214)
            : Color.FromArgb(255, 252, 251, 248);
        ds.DrawText(pillText, x, y + 1.2f,
            GlassCol(105, 3, 20, 44, 44, 20, 3), f);
        ds.DrawText(pillText, x, y, col, f);
        float caretX = x + (float)(ink.X + ink.Width) + 9;
        ds.FillRoundedRectangle(caretX, AskGlass.CentreY - 15, 2.4f, 30,
            1.2f, 1.2f, GlassCol(175, 190, 232, 255, 255, 226, 190));
    }

    void DrawCards(CanvasDrawingSession ds, JarvisState state, string reply, bool hideRightCards = false)
    {
        string clock = DateTime.Now.ToString("hh:mm");
        string ampm = DateTime.Now.ToString("tt");
        // Clock top-left, tilted clockwise like target
        GlassCard(ds, 205, 42, 242, 158, 7.5f, 16, 26, (d, w, h) =>
        {
            d.DrawText(clock, 34, 20, Cream, Fmt(40, true));
            d.DrawText(ampm, 158, 38, Cream, Fmt(19, true));
            // clock icon
            d.DrawCircle(48, 96, 13, Cream, 2);
            d.DrawLine(48, 96, 48, 87, Cream, 2);
            d.DrawLine(48, 96, 55, 100, Cream, 2);
            FitGlowText(d, "STATUS: ONLINE", 72, 82, 128, Cream, 16);
            d.FillCircle(212, 92, 4, C(255, 80, 255, 150));
            FitGlowText(d, "LINK: SECURE", 72, 108, 128, Cream, 16);
        });
        // Agenda left
        GlassCard(ds, 68, 352, 382, 292, 3.6f, 22, 34, (d, w, h) =>
        {
            d.DrawRectangle(30, 30, 24, 22, Amber, 2);
            d.DrawLine(30, 38, 54, 38, Amber, 2);
            FitGlowText(d, "TODAY'S AGENDA", 66, 27, 282, Amber, 21, true);
            FitGlowText(d, "10:30  \u2022  Energy Grid Sync", 34, 92, 314, Cream, 20.5f);
            FitGlowText(d, "12:00  \u2022  Priority: System Diagnostics", 34, 150, 314, Cream, 20.5f);
            FitGlowText(d, "15:45  \u2022  Coordinate with Orbital Unit", 34, 208, 314, Cream, 20.5f);
        });
        var stats = JarvisCore.ChatStats();
        if (!hideRightCards) {
        // Memory right
        GlassCard(ds, 1492, 208, 372, 246, -4.2f, 30, 18, (d, w, h) =>
        {
            d.DrawText("◎", 30, 24, Amber, Fmt(26, true));
            FitGlowText(d, "MEMORY", 72, 28, 266, Amber, 21, true);
            var memFb = MemoryStore.CardInfo();
            FitGlowText(d, "Recent:", 34, 82, 304, Cream, 20.5f);
            FitGlowText(d, Trunc(memFb.recent.Length > 0 ? memFb.recent : stats.last, 30), 34, 114, 304, Cream, 20.5f);
            FitGlowText(d, $"Memories: {memFb.count}  ·  Chats: {stats.count}", 34, 146, 304, Cream, 20.5f);
            FitGlowText(d, "Last updated: " + DateTime.Now.ToString("hh:mm tt"), 34, 186, 304, Cream, 17);
        });
        // ghost card behind system (target has small card peeking left)
        GlassCard(ds, 1422, 508, 120, 132, -2f, 14, 10, (d, w, h) =>
        {
            for (int i = 0; i < 5; i++)
                d.DrawLine(22, 30 + i * 24, w - 30, 30 + i * 24, C(90, 240, 230, 220), 3);
        });
        // System right
        GlassCard(ds, 1496, 488, 382, 196, -5f, 32, 16, (d, w, h) =>
        {
            d.DrawText("⚙", 30, 24, Amber, Fmt(26, true));
            FitGlowText(d, "SYSTEM", 72, 28, 276, Amber, 21, true);
            FitGlowText(d, $"Power: {BatteryText()}", 34, 84, 314, Cream, 18);
            FitGlowText(d, "Cooling: Nominal", 34, 114, 314, Cream, 18);
            FitGlowText(d, $"Uptime: {UptimeText()}", 34, 148, 314, Cream, 18);
        });

        }
        if (!string.IsNullOrEmpty(reply))
        {
            var rf = new CanvasTextFormat { FontSize = 21, HorizontalAlignment = CanvasHorizontalAlignment.Center, FontFamily = "Segoe UI" };
            ds.DrawText(reply, new Windows.Foundation.Rect(560, 868, 800, 40), C(255, 255, 235, 210), rf);
        }
        DrawAskPill(ds);
    }

    void DrawAskPill(CanvasDrawingSession ds)
    {
        // fallback scene (no base bitmap): same frosted glass pill,
        // layered translucency instead of sampled backdrop
        DrawRealGlassPill(ds, "Ask Jarvis anything", null);
    }

    public static string Trunc(string s, int n) => s.Length <= n ? s : s[..n] + "…";
    public static string BatteryText()
    {
        try { return Windows.System.Power.PowerManager.RemainingChargePercent + "% " + Windows.System.Power.PowerManager.BatteryStatus; }
        catch { return "unknown"; }
    }
    public static string UptimeText()
    {
        var t = TimeSpan.FromMilliseconds(Environment.TickCount64);
        return $"{(int)t.TotalHours}h {t.Minutes}m";
    }
}
