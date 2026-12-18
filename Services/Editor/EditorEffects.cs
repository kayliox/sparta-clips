// The effects pack maths, shared by the render engine (EditorRender) and the project builder (EditorEngineProject).
// web/editor-core.js (E.fx) has the same functions line for line, so the preview and the export agree: text / item
// animations, camera effects on a clip (shake, zoom punch, flash), colour (brightness, contrast, saturation, warmth,
// vignette, looks), counters and typewriter text, shapes (paths and draw-on) and the glitch transition's noise.
// docs/EDITOR_PROJECT.md "Effects" is the contract.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static class EditorEffects
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static double Num(JToken? t, double def)
        {
            if (t == null || t.Type == JTokenType.Null) return def;
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) { double v = t.Value<double>(); return double.IsFinite(v) ? v : def; }
            return double.TryParse(t.ToString(), NumberStyles.Float, Inv, out var d) && double.IsFinite(d) ? d : def;
        }
        private static string Str(JToken? t, string def) => t == null || t.Type == JTokenType.Null ? def : t.ToString();
        private static double Clamp01(double v) => Math.Clamp(v, 0, 1);

        /// <summary>Same curves as the keyframes (EditorRender.Ease).</summary>
        public static double Ease(string? e, double u)
        {
            u = Clamp01(u);
            switch ((e ?? "").ToLowerInvariant())
            {
                case "in": return u * u * u;
                case "out": { double v = 1 - u; return 1 - v * v * v; }
                case "inout": if (u < 0.5) return 4 * u * u * u; { double v = -2 * u + 2; return 1 - v * v * v / 2; }
                default: return u;
            }
        }
        public static double BackOut(double u) { double x = u - 1; return 1 + 2.70158 * x * x * x + 1.70158 * x * x; }
        public static double BounceOut(double u)
        {
            u = Clamp01(u);
            const double n1 = 7.5625, d1 = 2.75;
            if (u < 1 / d1) return n1 * u * u;
            if (u < 2 / d1) { u -= 1.5 / d1; return n1 * u * u + 0.75; }
            if (u < 2.5 / d1) { u -= 2.25 / d1; return n1 * u * u + 0.9375; }
            u -= 2.625 / d1; return n1 * u * u + 0.984375;
        }

        // ───────────────────────────── animations (anim.in / anim.out) ─────────────────────────────

        public static readonly string[] AnimTypes = { "fade", "pop", "scale", "slideleft", "slideright", "slideup", "slidedown", "typewriter", "bounce" };

        public struct AnimState
        {
            public double S, Dx, Dy, Alpha, Reveal;   // scale about the box centre, offset (canvas fractions), alpha, typewriter 0..1
            public static AnimState Rest => new AnimState { S = 1, Alpha = 1, Reveal = 1 };
            public bool Moves => Math.Abs(S - 1) > 1e-9 || Math.Abs(Dx) > 1e-9 || Math.Abs(Dy) > 1e-9;
        }

        /// <summary>(in, out) durations after clamping: each at least 0.05 s, together at most the item length.</summary>
        public static (double din, double dout) AnimDurs(JObject? anim, double d)
        {
            double din = anim?["in"] is JObject ai && Type(ai) != "" ? Math.Max(0.05, Num(ai["dur"], 0.5)) : 0;
            double dout = anim?["out"] is JObject ao && Type(ao) != "" ? Math.Max(0.05, Num(ao["dur"], 0.5)) : 0;
            if (din + dout > d && din + dout > 0) { double k = d / (din + dout); din *= k; dout *= k; }
            return (din, dout);
        }
        private static string Type(JObject a) { string t = Str(a["type"], "").ToLowerInvariant(); return AnimTypes.Contains(t) ? t : ""; }

        /// <summary>The animation state at item-local time lt of an item lasting d seconds. The out-animation is the
        /// in-animation played backwards.</summary>
        public static AnimState Anim(JObject? anim, double lt, double d)
        {
            var st = AnimState.Rest;
            if (anim == null) return st;
            var (din, dout) = AnimDurs(anim, d);
            if (din > 0 && lt < din) Apply(ref st, (JObject)anim["in"]!, lt / din);
            if (dout > 0 && lt > d - dout) Apply(ref st, (JObject)anim["out"]!, (d - lt) / dout);
            return st;
        }
        private static void Apply(ref AnimState st, JObject a, double u)
        {
            u = Clamp01(u);
            double e = Ease(Str(a["ease"], "out"), u);
            switch (Type(a))
            {
                case "fade": st.Alpha *= e; break;
                case "scale": st.S *= Math.Max(0.001, e); st.Alpha *= Math.Min(1, e * 4); break;
                case "pop": st.S *= Math.Max(0.001, 0.5 + 0.5 * BackOut(e)); st.Alpha *= Math.Min(1, e * 3); break;
                case "slideleft": st.Dx += (1 - e) * 0.3; st.Alpha *= e; break;
                case "slideright": st.Dx -= (1 - e) * 0.3; st.Alpha *= e; break;
                case "slideup": st.Dy += (1 - e) * 0.3; st.Alpha *= e; break;
                case "slidedown": st.Dy -= (1 - e) * 0.3; st.Alpha *= e; break;
                case "bounce": st.Dy -= (1 - BounceOut(u)) * 0.4; st.Alpha *= Math.Min(1, u * 5); break;
                case "typewriter": st.Reveal = Math.Min(st.Reveal, e); break;
            }
        }
        /// <summary>Does the animation move the box or change the alpha (typewriter alone only changes the picture)?</summary>
        public static bool AnimMoves(JObject? anim) =>
            anim != null && new[] { anim["in"], anim["out"] }.OfType<JObject>().Any(a => Type(a) is not "" and not "typewriter");
        public static bool HasTypewriter(JObject? anim) =>
            anim != null && new[] { anim["in"], anim["out"] }.OfType<JObject>().Any(a => Type(a) == "typewriter");

        /// <summary>A box (fractions) after the animation: scaled about its centre, then offset.</summary>
        public static (double x, double y, double w, double h) AnimBox(double x, double y, double w, double h, AnimState s)
        {
            double cx = x + w / 2, cy = y + h / 2, nw = w * s.S, nh = h * s.S;
            return (cx - nw / 2 + s.Dx, cy - nh / 2 + s.Dy, nw, nh);
        }

        // ───────────────────────────── camera effects on a clip (fx[]) ─────────────────────────────

        public static readonly string[] FxTypes = { "shake", "punch", "flash" };

        private static double N1(double x) => 0.5 * Math.Sin(2 * Math.PI * 1.00 * x + 1.3) + 0.3 * Math.Sin(2 * Math.PI * 2.31 * x + 0.7) + 0.2 * Math.Sin(2 * Math.PI * 4.13 * x + 2.1);
        private static double N2(double x) => 0.5 * Math.Sin(2 * Math.PI * 1.13 * x + 0.4) + 0.3 * Math.Sin(2 * Math.PI * 2.07 * x + 2.6) + 0.2 * Math.Sin(2 * Math.PI * 3.89 * x + 1.1);

        /// <summary>The crop (fractions of the source) after the shake and zoom-punch effects at item-local time lt.</summary>
        public static (double x, double y, double w, double h) CameraCrop(JArray? fx, double lt, double x, double y, double w, double h)
        {
            if (fx == null || fx.Count == 0) return (x, y, w, h);
            double z = 1, ox = 0, oy = 0;
            foreach (var f in fx.OfType<JObject>())
            {
                string type = Str(f["type"], "").ToLowerInvariant();
                double t0 = Num(f["t"], 0), dur = Math.Max(0.05, Num(f["dur"], type == "punch" ? 0.6 : 1));
                double u = (lt - t0) / dur;
                if (u < 0 || u > 1) continue;
                if (type == "punch")
                {
                    double k = u < 0.2 ? Ease("out", u / 0.2) : 1 - Ease("inout", (u - 0.2) / 0.8);
                    z *= 1 + Math.Clamp(Num(f["amount"], 0.15), 0, 1) * k;
                }
                else if (type == "shake")
                {
                    double env = Math.Min(1, Math.Min(u * 6, (1 - u) * 6));
                    double a = 0.04 * Math.Clamp(Num(f["amount"], 0.5), 0, 1) * env;
                    double sx = (lt - t0) * Math.Clamp(Num(f["speed"], 8), 0.5, 30);
                    z *= 1 + 2.2 * a; ox += N1(sx) * a; oy += N2(sx) * a;
                }
            }
            if (Math.Abs(z - 1) < 1e-12 && ox == 0 && oy == 0) return (x, y, w, h);
            double nw = w / z, nh = h / z;
            return (x + (w - nw) / 2 + ox * w, y + (h - nh) / 2 + oy * h, nw, nh);
        }
        public static bool CameraMoves(JArray? fx) => fx != null && fx.OfType<JObject>().Any(f => Str(f["type"], "").ToLowerInvariant() is "shake" or "punch");

        /// <summary>White-out amount (0..1) of the flash effects at lt, and the flash colour.</summary>
        public static double Flash(JArray? fx, double lt, out string color)
        {
            color = "#ffffff"; double a = 0;
            if (fx == null) return 0;
            foreach (var f in fx.OfType<JObject>())
            {
                if (Str(f["type"], "").ToLowerInvariant() != "flash") continue;
                double t0 = Num(f["t"], 0), dur = Math.Max(0.05, Num(f["dur"], 0.35));
                double u = (lt - t0) / dur;
                if (u < 0 || u > 1) continue;
                double v = u < 0.12 ? u / 0.12 : Math.Pow(1 - (u - 0.12) / 0.88, 2);
                v *= Math.Clamp(Num(f["amount"], 1), 0, 1);
                if (v > a) { a = v; color = Str(f["color"], "#ffffff"); }
            }
            return a;
        }
        public static bool HasFlash(JArray? fx) => fx != null && fx.OfType<JObject>().Any(f => Str(f["type"], "").ToLowerInvariant() == "flash");

        // ───────────────────────────── colour ─────────────────────────────

        public sealed class ColorFx
        {
            public double Brightness, Contrast = 1, Saturation = 1, Warmth, Vignette;
            public bool Identity => Math.Abs(Brightness) < 1e-6 && Math.Abs(Contrast - 1) < 1e-6 && Math.Abs(Saturation - 1) < 1e-6 && Math.Abs(Warmth) < 1e-6 && Vignette < 1e-6;
            public bool PerChannel => Math.Abs(Brightness) > 1e-6 || Math.Abs(Contrast - 1) > 1e-6 || Math.Abs(Warmth) > 1e-6;
            /// <summary>Step 1, per channel (r, g, b): v' = clamp(v * slope + intercept).</summary>
            public (double slope, double icept) Channel(int c)
            {
                double gain = c == 0 ? 1 + 0.18 * Warmth : c == 2 ? 1 - 0.18 * Warmth : 1;
                return (Contrast * gain, (0.5 - 0.5 * Contrast + 0.35 * Brightness) * gain);
            }
            /// <summary>Step 2, saturation around the BT.709 luma: row-major 3x3.</summary>
            public double[] SatMatrix()
            {
                double s = Saturation, lr = 0.2126, lg = 0.7152, lb = 0.0722;
                return new[] { lr + (1 - lr) * s, lg * (1 - s), lb * (1 - s),
                               lr * (1 - s), lg + (1 - lg) * s, lb * (1 - s),
                               lr * (1 - s), lg * (1 - s), lb + (1 - lb) * s };
            }
            /// <summary>Step 3, vignette: multiply by f(d), d = 0 in the centre, 1 in the corners.</summary>
            public double VignetteAt(double d) => 1 - 0.9 * Vignette * SmoothStep(0.3, 1.0, d);
        }
        public static double SmoothStep(double e0, double e1, double x) { double t = Clamp01((x - e0) / (e1 - e0)); return t * t * (3 - 2 * t); }

        public static readonly Dictionary<string, (double b, double c, double s, double w, double v)> Looks = new(StringComparer.OrdinalIgnoreCase)
        {
            ["vivid"] = (0.02, 1.12, 1.4, 0.05, 0),
            ["cinematic"] = (-0.03, 1.18, 0.82, 0.18, 0.35),
            ["warm"] = (0.02, 1.04, 1.08, 0.55, 0.1),
            ["cold"] = (0, 1.06, 0.92, -0.55, 0.1),
            ["bw"] = (0, 1.12, 0, 0, 0.2),
        };

        public static ColorFx? ParseColor(JToken? t)
        {
            if (t is not JObject o) return null;
            var c = new ColorFx
            {
                Brightness = Math.Clamp(Num(o["brightness"], 0), -1, 1),
                Contrast = Math.Clamp(Num(o["contrast"], 1), 0, 2),
                Saturation = Math.Clamp(Num(o["saturation"], 1), 0, 2),
                Warmth = Math.Clamp(Num(o["warmth"], 0), -1, 1),
                Vignette = Math.Clamp(Num(o["vignette"], 0), 0, 1),
            };
            return c.Identity ? null : c;
        }

        // ───────────────────────────── text: counter + typewriter ─────────────────────────────

        /// <summary>The counter's value at item-local time lt (null when the text has no counter).</summary>
        public static double? CounterValue(JObject? text, double lt, double itemStart, JArray? markers)
        {
            if (text?["counter"] is not JObject cn || (bool?)cn["on"] == false) return null;
            string mode = Str(cn["mode"], "markers").ToLowerInvariant();
            if (mode == "keys" && cn["keys"] is JArray ka && ka.Count > 0)
            {
                var keys = ka.OfType<JObject>().Select(k => (t: Num(k["t"], 0), v: Num(k["v"], 0), e: Str(k["ease"], "linear").ToLowerInvariant()))
                             .OrderBy(k => k.t).ToList();
                if (lt <= keys[0].t) return keys[0].v;
                for (int i = 0; i + 1 < keys.Count; i++)
                {
                    var a = keys[i]; var b = keys[i + 1];
                    if (lt >= b.t) continue;
                    if (a.e == "hold" || b.t - a.t <= 1e-9) return a.v;
                    return a.v + (b.v - a.v) * Ease(a.e, (lt - a.t) / (b.t - a.t));
                }
                return keys[^1].v;
            }
            double from = Num(cn["from"], 0), step = Num(cn["step"], 1);
            int n = 0;
            if (markers != null)
                foreach (var m in markers.OfType<JObject>())
                {
                    double mt = Num(m["t"], double.NaN);
                    if (double.IsFinite(mt) && mt >= itemStart - 1e-6 && mt <= itemStart + lt + 1e-6) n++;
                }
            return from + step * n;
        }
        public static string FormatNumber(double v, int decimals)
        {
            decimals = Math.Clamp(decimals, 0, 3);
            double p = Math.Pow(10, decimals);
            double r = Math.Floor(v * p + 0.5) / p;
            return r.ToString("F" + decimals, Inv);
        }
        /// <summary>The text shown at lt: the counter's value goes in place of "{n}" (or after the text).</summary>
        public static string TextValue(JObject? text, double lt, double itemStart, JArray? markers)
        {
            string value = Str(text?["value"], "");
            var cv = CounterValue(text, lt, itemStart, markers);
            if (cv == null) return value;
            string num = FormatNumber(cv.Value, (int)Num(text!["counter"]?["decimals"], 0));
            return value.Contains("{n}", StringComparison.Ordinal) ? value.Replace("{n}", num, StringComparison.Ordinal) : (value.Length > 0 ? value + " " + num : num);
        }
        /// <summary>Characters the typewriter shows of a text (line breaks do not count).</summary>
        public static int RevealCount(string shown, double reveal)
        {
            int total = shown.EnumerateRunes().Count(r => r.Value != '\n' && r.Value != '\r');   // code points, as JS [...s]
            return reveal >= 1 ? total : Math.Clamp((int)Math.Floor(total * reveal + 1e-6), 0, total);
        }

        // ───────────────────────────── shapes ─────────────────────────────

        public static readonly string[] ShapeKinds = { "rect", "ellipse", "line", "arrow" };

        /// <summary>Draw-on progress at lt (1 = fully drawn).</summary>
        public static double DrawProgress(JObject? shape, double lt)
        {
            if (shape?["draw"] is not JObject dr || (bool?)dr["on"] != true) return 1;
            double dur = Math.Max(0.05, Num(dr["dur"], 0.6));
            return Ease("inout", lt / dur);
        }
        /// <summary>Draw-on progress quantised to the steps the engine renders pictures for (also used by the preview).</summary>
        public static double QuantProgress(double p) => p >= 1 ? 1 : Math.Floor(p * 60) / 60;

        public sealed class ShapeGeo
        {
            public List<(double x, double y)> Path = new();
            public bool Closed;
            public List<(double x, double y)>? Head;      // arrow head polyline (open), already scaled for draw-on
            public double Width;                          // stroke width in pixels
        }

        /// <summary>The shape's outline in the box's pixels (bw x bh), cut to the draw-on progress p.</summary>
        public static ShapeGeo Shape(JObject shape, double bw, double bh, double unit, double p)
        {
            string kind = Str(shape["kind"], "rect").ToLowerInvariant();
            var stroke = shape["stroke"] as JObject;
            bool strokeOn = stroke == null || (bool?)stroke["on"] != false;
            double width = strokeOn ? Math.Max(0.5, Num(stroke?["width"], 0.008) * unit) : 0;
            var g = new ShapeGeo { Width = width };
            double ins = width / 2 + 1;
            var pts = new List<(double x, double y)>();
            if (kind == "ellipse")
            {
                double cx = bw / 2, cy = bh / 2, rx = Math.Max(1, bw / 2 - ins), ry = Math.Max(1, bh / 2 - ins);
                for (int i = 0; i <= 96; i++) { double a = -Math.PI / 2 + 2 * Math.PI * i / 96; pts.Add((cx + rx * Math.Cos(a), cy + ry * Math.Sin(a))); }
                g.Closed = true;
            }
            else if (kind == "line" || kind == "arrow")
            {
                var ln = shape["line"] as JObject;
                pts.Add((Num(ln?["x1"], 0.05) * bw, Num(ln?["y1"], 0.5) * bh));
                pts.Add((Num(ln?["x2"], 0.95) * bw, Num(ln?["y2"], 0.5) * bh));
            }
            else
            {
                double x0 = ins, y0 = ins, x1 = bw - ins, y1 = bh - ins;
                double r = Math.Clamp(Num(shape["radius"], 0), 0, 0.5) * Math.Min(x1 - x0, y1 - y0);
                void Arc(double cx, double cy, double a0)
                {
                    for (int i = 0; i <= 8; i++) { double a = a0 + Math.PI / 2 * i / 8; pts.Add((cx + r * Math.Cos(a), cy + r * Math.Sin(a))); }
                }
                if (r < 0.5) { pts.Add((x0, y0)); pts.Add((x1, y0)); pts.Add((x1, y1)); pts.Add((x0, y1)); pts.Add((x0, y0)); }
                else
                {
                    Arc(x0 + r, y0 + r, Math.PI); Arc(x1 - r, y0 + r, -Math.PI / 2); Arc(x1 - r, y1 - r, 0); Arc(x0 + r, y1 - r, Math.PI / 2);
                    pts.Add(pts[0]);
                }
                g.Closed = true;
            }
            g.Path = Cut(pts, p);
            if (kind == "arrow" && pts.Count == 2)
            {
                double hs = Math.Clamp((p - 0.85) / 0.15, 0, 1);
                if (hs > 0)
                {
                    var (ax, ay) = pts[0]; var (bx, by) = pts[1];
                    double len = Math.Max(1e-6, Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay)));
                    double ux = (bx - ax) / len, uy = (by - ay) / len;
                    double hl = Math.Max(3 * width, Num(shape["head"], 0.035) * unit) * hs, ang = 28 * Math.PI / 180;
                    double c = Math.Cos(ang), s = Math.Sin(ang);
                    var l = (bx - hl * (ux * c - uy * s), by - hl * (uy * c + ux * s));
                    var r = (bx - hl * (ux * c + uy * s), by - hl * (uy * c - ux * s));
                    g.Head = new List<(double x, double y)> { l, (bx, by), r };
                }
            }
            return g;
        }
        /// <summary>The first p (0..1) of a polyline's length.</summary>
        public static List<(double x, double y)> Cut(List<(double x, double y)> pts, double p)
        {
            if (p >= 1 || pts.Count < 2) return pts;
            if (p <= 0) return new List<(double x, double y)> { pts[0] };
            double total = 0;
            for (int i = 1; i < pts.Count; i++) total += Dist(pts[i - 1], pts[i]);
            double want = total * p, acc = 0;
            var r = new List<(double x, double y)> { pts[0] };
            for (int i = 1; i < pts.Count; i++)
            {
                double d = Dist(pts[i - 1], pts[i]);
                if (acc + d >= want)
                {
                    double f = d > 0 ? (want - acc) / d : 0;
                    r.Add((pts[i - 1].x + (pts[i].x - pts[i - 1].x) * f, pts[i - 1].y + (pts[i].y - pts[i - 1].y) * f));
                    return r;
                }
                acc += d; r.Add(pts[i]);
            }
            return r;
        }
        private static double Dist((double x, double y) a, (double x, double y) b) => Math.Sqrt((b.x - a.x) * (b.x - a.x) + (b.y - a.y) * (b.y - a.y));

        // ───────────────────────────── transitions ─────────────────────────────

        /// <summary>The glitch transition's noise in [-1, 1] (the preview and the ffmpeg expression use the same formula).</summary>
        public static double Rnd(double a, double b) { double v = Math.Sin(a * 12.9898 + b * 78.233) * 43758.5453; return 2 * (v - Math.Floor(v)) - 1; }
        public const int GlitchSlices = 14, GlitchSteps = 12;
    }
}
