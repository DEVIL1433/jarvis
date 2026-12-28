using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Windows.UI;

namespace Jarvis.App;

/// <summary>v5.5 reference-quality solar-system hologram. A dedicated
/// Win2D scene (not the generic low-poly mesh): layered glow, textured
/// procedural planet surfaces, tilted orbit rings, asteroid belt, star
/// field, glass HUD panels, planet selection and rotate/pause/reset
/// controls matching dynamo's reference image as closely as Win2D allows.</summary>
public sealed record SolarBody(string Name, float Orbit, float Size,
    float Speed, float Phase, Color Light, Color Dark, string Diameter,
    string Distance, string Temp, string Kind);

public static class SolarSystemRenderer
{
    public static readonly SolarBody[] Bodies =
    {
        new("Sun",0,104,0,0,Color.FromArgb(255,255,214,92),Color.FromArgb(255,232,84,8),"1,392,700 km","0 km","5,505°C","G-Type Main Sequence"),
        new("Mercury",184,17,.62f,-.74f,Color.FromArgb(255,214,196,176),Color.FromArgb(255,92,78,66),"4,879 km","57.9 M km","167°C","Rocky planet"),
        new("Venus",252,27,.46f,1.98f,Color.FromArgb(255,255,205,128),Color.FromArgb(255,164,92,42),"12,104 km","108.2 M km","464°C","Rocky planet"),
        new("Earth",326,31,.38f,1.49f,Color.FromArgb(255,118,205,255),Color.FromArgb(255,10,62,132),"12,742 km","149.6 M km","15°C","Rocky planet"),
        new("Mars",398,24,.31f,-.47f,Color.FromArgb(255,255,150,92),Color.FromArgb(255,132,48,24),"6,779 km","227.9 M km","-65°C","Rocky planet"),
        new("Jupiter",512,66,.18f,.59f,Color.FromArgb(255,246,218,178),Color.FromArgb(255,138,88,54),"139,820 km","778.5 M km","-110°C","Gas giant"),
        new("Saturn",632,56,.135f,-1.37f,Color.FromArgb(255,244,224,184),Color.FromArgb(255,142,112,76),"116,460 km","1,434 M km","-140°C","Gas giant"),
        new("Uranus",724,40,.10f,-.45f,Color.FromArgb(255,178,242,238),Color.FromArgb(255,54,132,146),"50,724 km","2,871 M km","-195°C","Ice giant"),
        new("Neptune",800,39,.082f,-.71f,Color.FromArgb(255,112,164,255),Color.FromArgb(255,24,54,150),"49,244 km","4,495 M km","-200°C","Ice giant"),
    };

    static readonly Color Cyan = Color.FromArgb(255, 64, 210, 255);
    static readonly Color Pale = Color.FromArgb(255, 220, 246, 255);
    static CanvasTextFormat? _title, _sub, _body, _small, _label;

    static void Formats()
    {
        _title ??= new() { FontFamily = "Segoe UI Semibold", FontSize = 40 };
        _sub ??= new() { FontFamily = "Segoe UI Semilight", FontSize = 19 };
        _body ??= new() { FontFamily = "Segoe UI Semilight", FontSize = 20 };
        _small ??= new() { FontFamily = "Segoe UI Semilight", FontSize = 17 };
        _label ??= new() { FontFamily = "Segoe UI Semilight", FontSize = 16,
            HorizontalAlignment = CanvasHorizontalAlignment.Center };
    }

    public static Vector2 Centre(HologramState h) =>
        new(1015 + h.PanX, 438 + h.PanY);
    public static Vector2 BodyPos(HologramState h, int i)
    {
        var c = Centre(h); var b = Bodies[i];
        if (i == 0) return c;
        float a = b.Phase + (float)h.SolarTime * b.Speed + h.RotY * .55f;
        float rx = b.Orbit * h.ScaleFactor, ry = rx * .42f;
        float x = MathF.Cos(a) * rx, y = MathF.Sin(a) * ry;
        float tilt = -.115f, cs = MathF.Cos(tilt), sn = MathF.Sin(tilt);
        return c + new Vector2(x * cs - y * sn, x * sn + y * cs);
    }

    /// <summary>Returns select:&lt;name&gt;, rotate, pause or reset.</summary>
    public static string? HitTest(HologramState h, double x, double y)
    {
        for (int i = 0; i < Bodies.Length; i++)
        {
            float ly = 252 + i * 43;
            if (x >= 38 && x <= 238 && y >= ly - 20 && y <= ly + 20)
                return "select:" + Bodies[i].Name;
            var p = BodyPos(h, i);
            float r = Math.Max(24, Bodies[i].Size * h.ScaleFactor + 8);
            if ((x - p.X) * (x - p.X) + (y - p.Y) * (y - p.Y) <= r * r)
                return "select:" + Bodies[i].Name;
        }
        if (x >= 1632 && x <= 1870)
        {
            if (y >= 716 && y <= 756) return "rotate";
            if (y >= 756 && y <= 796) return "pause";
            if (y >= 796 && y <= 836) return "reset";
        }
        return null;
    }

    static void Panel(CanvasDrawingSession ds, float x, float y, float w, float h,
                      byte alpha = 112)
    {
        using var bg = new CanvasLinearGradientBrush(ds,
            Color.FromArgb(alpha, 8, 42, 78), Color.FromArgb((byte)(alpha * .55), 2, 12, 30));
        bg.StartPoint = new Vector2(x, y); bg.EndPoint = new Vector2(x + w, y + h);
        // clipped-corner sci-fi glass panel like the reference
        using var path = new CanvasPathBuilder(ds);
        float c = 18;
        path.BeginFigure(x + c, y); path.AddLine(x + w - c, y);
        path.AddLine(x + w, y + c); path.AddLine(x + w, y + h - c);
        path.AddLine(x + w - c, y + h); path.AddLine(x + c, y + h);
        path.AddLine(x, y + h - c); path.AddLine(x, y + c);
        path.EndFigure(CanvasFigureLoop.Closed);
        using var geo = CanvasGeometry.CreatePath(path);
        ds.FillGeometry(geo, bg);
        ds.DrawGeometry(geo, Color.FromArgb(210, 52, 190, 255), 1.6f);
        ds.DrawLine(x + 14, y + 7, x + w - 44, y + 7,
                    Color.FromArgb(90, 170, 240, 255), 1f);
    }

    static void GlowEllipse(CanvasDrawingSession ds, Vector2 c, float rx, float ry,
                            Color col, float width)
    {
        for (int i = 3; i >= 1; i--)
            ds.DrawEllipse(c, rx, ry,
                Color.FromArgb((byte)(col.A / (i + 1)), col.R, col.G, col.B),
                width + i * 3.2f);
        ds.DrawEllipse(c, rx, ry, col, width);
    }

    static Color Mix(Color a, Color b, float t) => Color.FromArgb(255,
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t),
        (byte)(a.B + (b.B - a.B) * t));

    // front-half arc of a tilted orbit ellipse (brighter = nearer viewer)
    static void FrontArc(CanvasDrawingSession ds, Vector2 c, float rx, float ry,
                         Color col, float width)
    {
        using var path = new CanvasPathBuilder(ds);
        path.BeginFigure(c.X - rx, c.Y);
        path.AddArc(new Vector2(c.X + rx, c.Y), rx, ry, 0,
                    CanvasSweepDirection.Clockwise, CanvasArcSize.Large);
        path.EndFigure(CanvasFigureLoop.Open);
        using var geo = CanvasGeometry.CreatePath(path);
        ds.DrawGeometry(geo, col, width);
    }

    static void Planet(CanvasDrawingSession ds, HologramState h, int i, double time)
    {
        var b = Bodies[i]; var p = BodyPos(h, i);
        float depthA = b.Phase + (float)h.SolarTime * b.Speed + h.RotY * .55f;
        float depth = MathF.Sin(depthA); // -1 back .. +1 front
        float r = b.Size * h.ScaleFactor * (1f + .09f * depth);
        bool selected = string.Equals(h.SolarSelected, b.Name,
                                      StringComparison.OrdinalIgnoreCase);
        // atmosphere / halo
        using (var halo = new CanvasRadialGradientBrush(ds,
            Color.FromArgb(selected ? (byte)120 : (byte)58, b.Light.R, b.Light.G, b.Light.B),
            Color.FromArgb(0, b.Light.R, b.Light.G, b.Light.B)))
        {
            halo.Center = p; halo.RadiusX = r * 2.15f; halo.RadiusY = r * 2.15f;
            ds.FillCircle(p, r * 2.15f, halo);
        }
        if (b.Name == "Saturn")
        {
            var old = ds.Transform;
            ds.Transform = Matrix3x2.CreateRotation(-.32f, p) * old;
            GlowEllipse(ds, p, r * 2.05f, r * .52f,
                        Color.FromArgb(190, 238, 220, 188), 5);
            ds.DrawEllipse(p, r * 1.72f, r * .42f,
                           Color.FromArgb(130, 190, 168, 132), 3);
            ds.Transform = old;
        }
        // lit sphere: radial gradient offset toward the sun (centre)
        var c = Centre(h);
        var toSun = c - p; float len = Math.Max(1, toSun.Length());
        var lightAt = p + toSun / len * r * .48f;
        using (var sph = new CanvasRadialGradientBrush(ds, new[]
        {
            new CanvasGradientStop { Position = 0, Color = b.Light },
            new CanvasGradientStop { Position = .52f, Color =
                Color.FromArgb(255, (byte)((b.Light.R + b.Dark.R) / 2),
                    (byte)((b.Light.G + b.Dark.G) / 2),
                    (byte)((b.Light.B + b.Dark.B) / 2)) },
            new CanvasGradientStop { Position = 1, Color = b.Dark },
        }))
        {
            sph.Center = lightAt; sph.RadiusX = r * 1.55f; sph.RadiusY = r * 1.55f;
            ds.FillCircle(p, r, sph);
        }
        // surface detail clipped to the disc
        using var discClip = CanvasGeometry.CreateEllipse(ds, p, r, r);
        using (ds.CreateLayer(1f, discClip))
        {
            var rnd = new Random(1000 + i * 77);
            if (b.Name is "Jupiter" or "Saturn" or "Venus" or "Uranus" or "Neptune")
            {
                // many thin turbulent bands (wavy, varied tone = gas texture)
                for (int band = -14; band <= 14; band++)
                {
                    float by = band * r * .075f;
                    float wave = MathF.Sin(band * 1.7f + i) * r * .05f;
                    var col = Mix(b.Light, b.Dark,
                        .5f + .5f * MathF.Sin(band * 2.3f + i * 2f));
                    byte a = (byte)(26 + 30 * Math.Abs(MathF.Sin(band * 1.3f)));
                    ds.FillEllipse(p.X + wave, p.Y + by, r * 1.06f, r * .055f,
                        Color.FromArgb(a, col.R, col.G, col.B));
                }
                // swirling storm ovals
                for (int s2 = 0; s2 < 9; s2++)
                {
                    float ang = (float)(rnd.NextDouble() * Math.Tau);
                    float rad = r * (float)Math.Sqrt(rnd.NextDouble()) * .8f;
                    var q = p + new Vector2(MathF.Cos(ang) * rad,
                                            MathF.Sin(ang) * rad * .8f);
                    var col = s2 % 2 == 0 ? b.Light : b.Dark;
                    ds.FillEllipse(q, r * (.14f + (float)rnd.NextDouble() * .2f),
                                   r * .06f,
                        Color.FromArgb(52, col.R, col.G, col.B));
                }
                if (b.Name == "Jupiter")
                {
                    ds.FillEllipse(p.X + r * .34f, p.Y + r * .34f, r * .34f, r * .20f,
                                   Color.FromArgb(120, 226, 140, 96));
                    ds.FillEllipse(p.X + r * .34f, p.Y + r * .34f, r * .27f, r * .15f,
                                   Color.FromArgb(205, 198, 84, 48));
                    ds.FillEllipse(p.X + r * .30f, p.Y + r * .30f, r * .13f, r * .07f,
                                   Color.FromArgb(170, 240, 170, 120));
                }
                if (b.Name == "Neptune")
                    ds.FillEllipse(p.X - r * .25f, p.Y - r * .2f, r * .3f, r * .16f,
                                   Color.FromArgb(150, 18, 40, 110));
            }
            else
            {
                // large tonal patches (maria / continents base)
                for (int s2 = 0; s2 < 12; s2++)
                {
                    float ang = (float)(rnd.NextDouble() * Math.Tau);
                    float rad = r * (float)Math.Sqrt(rnd.NextDouble()) * .72f;
                    var q = p + new Vector2(MathF.Cos(ang) * rad, MathF.Sin(ang) * rad);
                    var col = b.Name == "Earth"
                        ? Color.FromArgb(150, 46, 140, 78)
                        : Color.FromArgb(66, b.Dark.R, b.Dark.G, b.Dark.B);
                    ds.FillEllipse(q, r * (.22f + (float)rnd.NextDouble() * .3f),
                                   r * (.15f + (float)rnd.NextDouble() * .2f), col);
                }
                // fine grain + craters with rim light
                for (int s2 = 0; s2 < 90; s2++)
                {
                    float ang = (float)(rnd.NextDouble() * Math.Tau);
                    float rad = r * (float)Math.Sqrt(rnd.NextDouble()) * .9f;
                    var q = p + new Vector2(MathF.Cos(ang) * rad, MathF.Sin(ang) * rad);
                    float sr = r * (0.03f + (float)rnd.NextDouble() * .11f);
                    var col = b.Name == "Earth" && s2 % 3 != 0
                        ? Color.FromArgb(165, 70, 175, 96)
                        : Color.FromArgb(96, b.Dark.R, b.Dark.G, b.Dark.B);
                    ds.FillEllipse(q, sr, sr * .7f, col);
                    if (b.Name != "Earth" && sr > r * .07f)
                        ds.DrawEllipse(q - new Vector2(sr * .25f, sr * .25f),
                                       sr * .8f, sr * .55f,
                                       Color.FromArgb(90, 255, 244, 226), 1f);
                }
                if (b.Name == "Earth")
                {
                    // polar caps + cloud streaks
                    ds.FillEllipse(p.X, p.Y - r * .92f, r * .55f, r * .18f,
                                   Color.FromArgb(190, 240, 250, 255));
                    ds.FillEllipse(p.X, p.Y + r * .94f, r * .5f, r * .15f,
                                   Color.FromArgb(170, 240, 250, 255));
                    for (int s2 = 0; s2 < 22; s2++)
                    {
                        float ang = (float)(rnd.NextDouble() * Math.Tau);
                        float rad = r * (float)Math.Sqrt(rnd.NextDouble()) * .88f;
                        var q = p + new Vector2(MathF.Cos(ang) * rad, MathF.Sin(ang) * rad);
                        ds.FillEllipse(q, r * (.16f + (float)rnd.NextDouble() * .26f),
                                       r * .055f, Color.FromArgb(105, 255, 255, 255));
                    }
                }
            }
            // terminator shadow away from sun
            var shadowAt = p - toSun / len * r * .72f;
            using var sh = new CanvasRadialGradientBrush(ds,
                Color.FromArgb(150, 0, 0, 10), Color.FromArgb(0, 0, 0, 10));
            sh.Center = shadowAt; sh.RadiusX = r * 1.25f; sh.RadiusY = r * 1.25f;
            ds.FillCircle(p, r, sh);
        }
        // specular highlight + atmosphere rim (sharpness/depth)
        var spec = p + toSun / len * r * .55f - new Vector2(0, r * .18f);
        using (var sp = new CanvasRadialGradientBrush(ds,
            Color.FromArgb(120, 255, 255, 255), Color.FromArgb(0, 255, 255, 255)))
        {
            sp.Center = spec; sp.RadiusX = r * .5f; sp.RadiusY = r * .5f;
            ds.FillCircle(spec, r * .5f, sp);
        }
        ds.DrawCircle(p, r + 1.5f, Color.FromArgb(70, b.Light.R, b.Light.G, b.Light.B), 2.4f);
        ds.DrawCircle(p, r, Color.FromArgb(185, 205, 244, 255), 1.1f);
        if (selected)
        {
            float pulse = 1 + .06f * MathF.Sin((float)time * 3f);
            GlowEllipse(ds, p, (r + 13) * pulse, (r + 13) * pulse,
                        Color.FromArgb(220, 80, 225, 255), 2f);
            ds.DrawLine(p.X, p.Y - r - 18, p.X, p.Y - r - 42, Cyan, 1.6f);
        }
        var labelRect = new Windows.Foundation.Rect(p.X - 70, p.Y + r + 8, 140, 22);
        ds.DrawText(b.Name.ToUpperInvariant(),
                    new Windows.Foundation.Rect(labelRect.X + 1, labelRect.Y + 1, 140, 22),
                    Color.FromArgb(200, 0, 6, 18), _label);
        ds.DrawText(b.Name.ToUpperInvariant(), labelRect,
                    Color.FromArgb(232, 205, 242, 255), _label);
    }

    static void Sun(CanvasDrawingSession ds, HologramState h, double time)
    {
        var c = Centre(h); float r = Bodies[0].Size * h.ScaleFactor;
        for (int i = 5; i >= 1; i--)
        {
            using var glow = new CanvasRadialGradientBrush(ds,
                Color.FromArgb((byte)(34 + i * 9), 255, 150, 30),
                Color.FromArgb(0, 255, 90, 0));
            glow.Center = c; glow.RadiusX = r * (1.25f + i * .42f);
            glow.RadiusY = r * (1.25f + i * .42f);
            ds.FillCircle(c, r * (1.25f + i * .42f), glow);
        }
        // corona flames
        var rnd = new Random(9);
        for (int i = 0; i < 170; i++)
        {
            float a = i / 170f * MathF.Tau + (float)time * .05f;
            float len = r * (.07f + (float)rnd.NextDouble() * .20f) *
                        (1 + .18f * MathF.Sin((float)time * 2.4f + i));
            var p1 = c + new Vector2(MathF.Cos(a), MathF.Sin(a)) * r * .96f;
            var p2 = c + new Vector2(MathF.Cos(a + .035f), MathF.Sin(a + .035f)) * (r + len);
            ds.DrawLine(p1, p2, Color.FromArgb(96, 255, 166, 42), 2.2f);
        }
        using (var body = new CanvasRadialGradientBrush(ds, new[]
        {
            new CanvasGradientStop { Position = 0, Color = Color.FromArgb(255, 255, 248, 196) },
            new CanvasGradientStop { Position = .38f, Color = Color.FromArgb(255, 255, 196, 64) },
            new CanvasGradientStop { Position = .78f, Color = Color.FromArgb(255, 248, 116, 18) },
            new CanvasGradientStop { Position = 1, Color = Color.FromArgb(255, 214, 62, 4) },
        }))
        {
            body.Center = c - new Vector2(r * .22f, r * .25f);
            body.RadiusX = r * 1.45f; body.RadiusY = r * 1.45f;
            ds.FillCircle(c, r, body);
        }
        // granulation
        rnd = new Random(31);
        for (int i = 0; i < 720; i++)
        {
            float a = (float)(rnd.NextDouble() * Math.Tau);
            float rad = r * (float)Math.Sqrt(rnd.NextDouble()) * .94f;
            var q = c + new Vector2(MathF.Cos(a) * rad, MathF.Sin(a) * rad);
            byte alpha = (byte)(18 + rnd.NextDouble() * 46);
            ds.FillCircle(q, .8f + (float)rnd.NextDouble() * 2.8f,
                i % 3 == 0 ? Color.FromArgb(alpha, 255, 240, 170)
                           : Color.FromArgb(alpha, 196, 64, 6));
        }
        rnd = new Random(77);
        for (int i = 0; i < 10; i++)
        {
            float a = (float)(rnd.NextDouble() * Math.Tau);
            float rad = r * (float)Math.Sqrt(rnd.NextDouble()) * .78f;
            var q = c + new Vector2(MathF.Cos(a) * rad, MathF.Sin(a) * rad);
            float sr = 1.2f + (float)rnd.NextDouble() * 3.2f;
            ds.FillCircle(q, sr * 1.7f, Color.FromArgb(38, 160, 52, 4));
            ds.FillCircle(q, sr, Color.FromArgb(72, 110, 32, 2));
        }
        ds.DrawCircle(c, r - 3, Color.FromArgb(90, 255, 120, 20), 7f);
        ds.DrawCircle(c, r, Color.FromArgb(235, 255, 206, 96), 1.6f);
    }

    public static void Draw(CanvasDrawingSession ds, HologramState h,
                            double time, string quality)
    {
        Formats();
        ds.Antialiasing = CanvasAntialiasing.Antialiased;
        float build = Math.Clamp(h.Build, 0, 1);
        // deep-space backdrop over the room/cards (pill stays below)
        using (var bg = new CanvasRadialGradientBrush(ds,
            Color.FromArgb(255, 7, 24, 52), Color.FromArgb(255, 1, 3, 12)))
        {
            bg.Center = new Vector2(1015, 430); bg.RadiusX = 1150; bg.RadiusY = 620;
            ds.FillRectangle(0, 0, 1920, 1080, bg);
        }
        var rnd = new Random(1234);
        int stars = quality == "Low" ? 260 : quality == "Medium" ? 520 : 900;
        for (int i = 0; i < stars; i++)
        {
            float x = (float)rnd.NextDouble() * 1920;
            float y = (float)rnd.NextDouble() * 900;
            float tw = .55f + .45f * MathF.Sin((float)time * 2 + i * 1.7f);
            byte a = (byte)((35 + rnd.NextDouble() * 170) * tw * build);
            bool big = rnd.NextDouble() < .06;
            var scol = i % 5 == 0 ? Color.FromArgb(a, 255, 232, 196)
                     : i % 3 == 0 ? Color.FromArgb(a, 170, 216, 255)
                     : Color.FromArgb(a, 220, 242, 255);
            ds.FillCircle(x, y, big ? 2.0f : 1.0f, scol);
            if (big)
            {
                ds.DrawLine(x - 6, y, x + 6, y, Color.FromArgb((byte)(a / 2), 200, 238, 255), 1f);
                ds.DrawLine(x, y - 6, x, y + 6, Color.FromArgb((byte)(a / 2), 200, 238, 255), 1f);
            }
        }
        // nebula wisps
        for (int i = 0; i < 7; i++)
        {
            var nc = new Vector2(260 + i * 245, 150 + (i % 3) * 230);
            using var neb = new CanvasRadialGradientBrush(ds,
                Color.FromArgb(46, 40, 130, 255), Color.FromArgb(0, 40, 130, 255));
            neb.Center = nc; neb.RadiusX = 300; neb.RadiusY = 120;
            ds.FillEllipse(nc, 300, 120, neb);
        }

        // vignette for depth
        using (var vig = new CanvasRadialGradientBrush(ds,
            Color.FromArgb(0, 0, 0, 8), Color.FromArgb(150, 0, 0, 8)))
        {
            vig.Center = new Vector2(960, 500); vig.RadiusX = 1050; vig.RadiusY = 640;
            ds.FillRectangle(0, 0, 1920, 1080, vig);
        }
        var centre = Centre(h);
        // orbit rings (tilted ellipses, layered glow)
        var oldT = ds.Transform;
        ds.Transform = Matrix3x2.CreateRotation(-.115f, centre) * oldT;
        for (int i = 1; i < Bodies.Length; i++)
        {
            float rx = Bodies[i].Orbit * h.ScaleFactor, ry = rx * .42f;
            bool sel = string.Equals(h.SolarSelected, Bodies[i].Name,
                                     StringComparison.OrdinalIgnoreCase);
            GlowEllipse(ds, centre, rx, ry,
                Color.FromArgb(sel ? (byte)170 : (byte)96, 52, 190, 255),
                sel ? 2.0f : 1.25f);
            FrontArc(ds, centre, rx, ry,
                Color.FromArgb(sel ? (byte)255 : (byte)205, 110, 225, 255),
                sel ? 2.4f : 1.6f);
            ds.DrawEllipse(centre, rx * 1.012f, ry * 1.03f,
                           Color.FromArgb(30, 120, 225, 255), 1f);
            // moving sparkle nodes on the ring
            var nrnd = new Random(300 + i);
            for (int n = 0; n < 7; n++)
            {
                float na = (float)(nrnd.NextDouble() * Math.Tau) +
                           (float)h.SolarTime * Bodies[i].Speed;
                var np = centre + new Vector2(MathF.Cos(na) * rx,
                                              MathF.Sin(na) * ry);
                float tw = .5f + .5f * MathF.Sin((float)time * 3 + n * 2.1f + i);
                ds.FillCircle(np, 1.6f + tw * 1.8f,
                    Color.FromArgb((byte)(90 + tw * 150), 190, 242, 255));
            }
        }
        // asteroid belt between Mars and Jupiter
        rnd = new Random(555);
        int rocks = quality == "Low" ? 350 : 950;
        for (int i = 0; i < rocks; i++)
        {
            float a = (float)(rnd.NextDouble() * Math.Tau) +
                      (float)h.SolarTime * .045f;
            float rr = (452 + (float)rnd.NextDouble() * 38) * h.ScaleFactor;
            var q = centre + new Vector2(MathF.Cos(a) * rr,
                                         MathF.Sin(a) * rr * .42f);
            float front = .5f + .5f * MathF.Sin(a);
            byte shade = (byte)(96 + rnd.NextDouble() * 90 + front * 52);
            float rockR = (.6f + (float)rnd.NextDouble() * 2.2f) * (.7f + front * .65f);
            ds.FillCircle(q, rockR,
                Color.FromArgb((byte)(58 + rnd.NextDouble() * 80 + front * 92),
                               shade, (byte)(shade * .92f), (byte)(shade * .8f)));
            if (rockR > 2.4f)
                ds.FillCircle(q - new Vector2(rockR * .3f, rockR * .3f), rockR * .45f,
                              Color.FromArgb(120, 255, 244, 224));
        }
        ds.Transform = oldT;

        // planets behind sun first, then sun, then front planets
        for (int i = 1; i < Bodies.Length; i++)
            if (BodyPos(h, i).Y < centre.Y) Planet(ds, h, i, time);
        Sun(ds, h, time);
        for (int i = 1; i < Bodies.Length; i++)
            if (BodyPos(h, i).Y >= centre.Y) Planet(ds, h, i, time);

        // hologram platform rings + light cone
        using (var cone = new CanvasLinearGradientBrush(ds,
            Color.FromArgb(54, 70, 205, 255), Color.FromArgb(0, 70, 205, 255)))
        {
            cone.StartPoint = new Vector2(1015, 560);
            cone.EndPoint = new Vector2(1015, 900);
            using var path = new CanvasPathBuilder(ds);
            path.BeginFigure(955, 575); path.AddLine(1075, 575);
            path.AddLine(1330, 900); path.AddLine(700, 900);
            path.EndFigure(CanvasFigureLoop.Closed);
            using var geo = CanvasGeometry.CreatePath(path);
            ds.FillGeometry(geo, cone);
        }
        for (int i = 0; i < 4; i++)
            GlowEllipse(ds, new Vector2(1015, 884), 190 + i * 92, 26 + i * 13,
                        Color.FromArgb((byte)(170 - i * 32), 52, 200, 255), 2f);

        // extra cinematic tilted orbit sweeps (reference depth)
        foreach (var (rrx, rot, alpha) in new[] { (860f, -.34f, (byte)92), (760f, .28f, (byte)64), (620f, -.52f, (byte)52) })
        {
            var o = ds.Transform;
            ds.Transform = Matrix3x2.CreateRotation(rot, centre) * o;
            GlowEllipse(ds, centre, rrx * h.ScaleFactor, rrx * .30f * h.ScaleFactor,
                        Color.FromArgb(alpha, 64, 205, 255), 1.4f);
            ds.Transform = o;
        }
        // own glass Ask pill (solar backdrop covers base pill/cards)
        // v5.8.4: same AskGlass geometry/centreline as home scene,
        // translucent fill, single soft edge, glass orbs, centred text
        ds.DrawRoundedRectangle(AskGlass.PillX, AskGlass.PillY,
            AskGlass.PillW, AskGlass.PillH, 48, 48,
            Color.FromArgb(36, 60, 180, 255), 9f);
        using (var pill = new CanvasLinearGradientBrush(ds, new[]
        {
            new CanvasGradientStop { Position = 0f,
                Color = Color.FromArgb(84, 70, 160, 240) },
            new CanvasGradientStop { Position = 0.45f,
                Color = Color.FromArgb(52, 14, 64, 130) },
            new CanvasGradientStop { Position = 1f,
                Color = Color.FromArgb(86, 5, 30, 78) },
        }))
        {
            pill.StartPoint = new Vector2(AskGlass.PillX, AskGlass.PillY);
            pill.EndPoint = new Vector2(AskGlass.PillX, AskGlass.PillY + AskGlass.PillH);
            ds.FillRoundedRectangle(AskGlass.PillX, AskGlass.PillY,
                AskGlass.PillW, AskGlass.PillH, 48, 48, pill);
        }
        ds.DrawRoundedRectangle(AskGlass.PillX, AskGlass.PillY,
            AskGlass.PillW, AskGlass.PillH, 48, 48,
            Color.FromArgb(215, 170, 228, 255), 2f);
        foreach (float dx in new[] { AskGlass.DividerL, AskGlass.DividerR })
            ds.DrawLine(dx, AskGlass.CentreY - 30, dx, AskGlass.CentreY + 30,
                Color.FromArgb(110, 150, 220, 255), 1.6f);
        foreach (var (ox, rr) in new[] { (AskGlass.AttachX, AskGlass.SmallOrbR),
                (AskGlass.MicX, AskGlass.OrbR), (AskGlass.ChatX, AskGlass.SmallOrbR),
                (AskGlass.SendX, AskGlass.OrbR) })
        {
            ds.FillCircle(ox, AskGlass.CentreY, rr,
                Color.FromArgb(120, 30, 105, 190));
            ds.DrawCircle(ox, AskGlass.CentreY, rr,
                Color.FromArgb(205, 165, 228, 255), 1.7f);
            ds.FillEllipse(ox - 11, AskGlass.CentreY - 16, 9.5f, 5f,
                Color.FromArgb(160, 255, 255, 255));
        }
        ds.DrawText("📎", AskGlass.AttachX - 17, AskGlass.CentreY - 21, Pale, _body);
        ds.DrawText("🎙", AskGlass.MicX - 19, AskGlass.CentreY - 23, Pale, _body);
        ds.DrawText("💬", AskGlass.ChatX - 17, AskGlass.CentreY - 21, Pale, _body);
        ds.DrawText("➤", AskGlass.SendX - 16, AskGlass.CentreY - 23, Pale, _body);
        ds.DrawText("Ask Jarvis anything",
                    new Windows.Foundation.Rect(710, AskGlass.CentreY - 23, 500, 46),
                    Color.FromArgb(215, 210, 238, 255), _label);

        // ---- HUD panels (reference layout) ----
        Panel(ds, 28, 26, 430, 104);
        ds.DrawText("SOLAR SYSTEM", 52, 40, Cyan, _title);
        ds.DrawText("3D HOLOGRAPHIC VIEW  ///", 54, 90, Pale, _sub);

        Panel(ds, 28, 196, 218, 430);
        for (int i = 0; i < Bodies.Length; i++)
        {
            float y = 252 + i * 43;
            bool sel = string.Equals(h.SolarSelected, Bodies[i].Name,
                                     StringComparison.OrdinalIgnoreCase);
            if (sel) ds.FillRoundedRectangle(40, y - 19, 194, 38, 9, 9,
                        Color.FromArgb(90, 28, 150, 255));
            ds.FillCircle(66, y, 8, Bodies[i].Light);
            ds.DrawCircle(66, y, 8, Color.FromArgb(190, 220, 245, 255), 1f);
            ds.DrawText(Bodies[i].Name, 88, y - 13,
                        sel ? Cyan : Pale, _body);
        }

        var selBody = Bodies.FirstOrDefault(b => string.Equals(
            b.Name, h.SolarSelected, StringComparison.OrdinalIgnoreCase)) ?? Bodies[3];
        Panel(ds, 1138, 26, 382, 132);
        ds.DrawText(selBody.Name.ToUpperInvariant(), 1262, 40, Cyan, _body);
        ds.DrawText($"Diameter : {selBody.Diameter}", 1262, 70, Pale, _small);
        ds.DrawText($"Distance : {selBody.Distance}", 1262, 96, Pale, _small);
        ds.DrawText($"Temp.    : {selBody.Temp}", 1262, 122, Pale, _small);
        // mini selected planet
        var mini = new Vector2(1198, 92);
        using (var sph = new CanvasRadialGradientBrush(ds, selBody.Light, selBody.Dark))
        {
            sph.Center = mini - new Vector2(12, 12);
            sph.RadiusX = 62; sph.RadiusY = 62;
            ds.FillCircle(mini, 34, sph);
        }
        for (int band = -3; band <= 3; band++)
            ds.FillEllipse(mini.X, mini.Y + band * 9, 33, 4.5f,
                Color.FromArgb(46, selBody.Dark.R, selBody.Dark.G, selBody.Dark.B));
        ds.DrawCircle(mini, 34, Color.FromArgb(180, 205, 244, 255), 1.1f);
        if (selBody.Name == "Saturn")
            ds.DrawEllipse(mini, 58, 15, Color.FromArgb(190, 238, 220, 188), 4);

        Panel(ds, 28, 716, 430, 142);
        ds.DrawText("THE SUN", 150, 730, Pale, _body);
        ds.DrawText("Type    : G-Type Main Sequence", 150, 762, Pale, _small);
        ds.DrawText("Radius  : 695,700 km", 150, 788, Pale, _small);
        ds.DrawText("Temp.   : 5,778 K", 150, 814, Pale, _small);
        using (var sph = new CanvasRadialGradientBrush(ds,
            Color.FromArgb(255, 255, 226, 130), Color.FromArgb(255, 226, 82, 8)))
        {
            sph.Center = new Vector2(78, 772); sph.RadiusX = 70; sph.RadiusY = 70;
            ds.FillCircle(92, 787, 42, sph);
        }

        Panel(ds, 1624, 690, 262, 140);
        ds.DrawText("CONTROL", 1648, 700, Cyan, _small);
        string[] rows = { "▶  Rotate", "❚❚  Pause", "↻  Reset" };
        for (int i = 0; i < 3; i++)
        {
            float y = 706 + i * 40;
            bool active = (i == 0 && !h.SolarPaused) || (i == 1 && h.SolarPaused);
            if (active) ds.FillRoundedRectangle(1638, y + 14, 234, 36, 8, 8,
                            Color.FromArgb(110, 24, 140, 255));
            ds.DrawText(rows[i], 1652, y + 20, Pale, _body);
        }
        if (h.SolarPaused)
            ds.DrawText("PAUSED", new Windows.Foundation.Rect(860, 132, 310, 30),
                        Color.FromArgb(220, 160, 230, 255), _label);
    }
}
