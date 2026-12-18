// Editor render engine, format v2 motion: speed / speed ramps (time maps), keyframes with easing (crop, box, opacity),
// and the piecewise-linear ffmpeg expressions that carry them into the filter graph.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static partial class EditorRender
    {
        private const double MinSpeed = 0.1, MaxSpeed = 4;
        /// <summary>Below this speed an item's sound is muted (pitch-preserving stretch gets too smeared to be useful).</summary>
        public const double MuteBelowSpeed = 0.25;

        // ───────────────────────────── keyframes ─────────────────────────────

        private sealed class Key
        {
            public double T;
            public double[] V = Array.Empty<double>();
            public string Ease = "linear";
        }

        private static string NormEase(string? e)
        {
            e = (e ?? "").Trim().ToLowerInvariant();
            return e switch { "in" or "out" or "inout" or "hold" => e, "easein" => "in", "easeout" => "out", "easeinout" => "inout", _ => "linear" };
        }

        /// <summary>The easing curves (u = 0..1 between two keyframes; the ease of a keyframe shapes the segment that
        /// LEAVES it). Simple cubics so the editor preview can reproduce them exactly.</summary>
        internal static double Ease(string ease, double u)
        {
            u = Math.Clamp(u, 0, 1);
            switch (ease)
            {
                case "hold": return 0;
                case "in": return u * u * u;
                case "out": { double v = 1 - u; return 1 - v * v * v; }
                case "inout": if (u < 0.5) return 4 * u * u * u; { double v = -2 * u + 2; return 1 - v * v * v / 2; }
                default: return u;
            }
        }

        /// <summary>Keyframes from a JSON array: each {t, fields..., ease}. Missing fields take <paramref name="defaults"/>.
        /// Sorted by time (stable); invalid entries skipped; null when nothing usable.</summary>
        private static List<Key>? ParseKeys(JToken? t, string[] fields, double[] defaults)
        {
            if (t is not JArray a) return null;
            var list = new List<Key>();
            foreach (var o in a.OfType<JObject>())
            {
                double kt = Num(o["t"], double.NaN);
                if (!double.IsFinite(kt)) continue;
                var v = new double[fields.Length];
                for (int i = 0; i < fields.Length; i++) v[i] = Num(o[fields[i]], defaults[i]);
                list.Add(new Key { T = Math.Max(0, kt), V = v, Ease = NormEase(Str(o["ease"])) });
            }
            list = list.Select((k, i) => (k, i)).OrderBy(p => p.k.T).ThenBy(p => p.i).Select(p => p.k).ToList();
            return list.Count == 0 ? null : list;
        }

        /// <summary>Moves every key <paramref name="by"/> seconds earlier (keys may end up before 0: evaluation stays
        /// exact, including eased segments that cross 0).</summary>
        private static void ShiftKeys(List<Key>? keys, double by)
        {
            if (keys == null || by == 0) return;
            foreach (var k in keys) k.T -= by;
        }

        private static double[] EvalKeys(List<Key> keys, double t)
        {
            if (t <= keys[0].T) return keys[0].V;
            for (int i = 0; i + 1 < keys.Count; i++)
            {
                var a = keys[i]; var b = keys[i + 1];
                if (t >= b.T) continue;
                double span = b.T - a.T;
                if (span <= 1e-9) return b.V;
                double e = Ease(a.Ease, (t - a.T) / span);
                var r = new double[a.V.Length];
                for (int j = 0; j < r.Length; j++) r[j] = a.V[j] + (b.V[j] - a.V[j]) * e;
                return r;
            }
            return keys[keys.Count - 1].V;
        }

        private static bool KeysConstant(List<Key>? keys)
        {
            if (keys == null || keys.Count < 2) return true;
            var f = keys[0].V;
            return keys.All(k => k.V.Zip(f, (x, y) => Math.Abs(x - y) < 1e-9).All(b => b));
        }

        // ───────────────────────────── speed / time map ─────────────────────────────

        /// <summary>Item-local OUTPUT time -> source offset (seconds after the item's "in"). Speed 1 without a ramp is
        /// the identity (the v1 path). With a ramp the speed curve is integrated per output frame.</summary>
        private sealed class TimeMap
        {
            public double Speed = 1;
            public List<Key>? Ramp;
            public double[]? Sigma;          // Sigma[k] = source offset at output frame k (k = 0..N)
            public double FrameSec;
            public bool Identity => Ramp == null && Math.Abs(Speed - 1) < 1e-9;
            public double MinV = 1, MaxV = 1;

            public double SpeedAt(double t) => Ramp == null ? Speed : Math.Clamp(EvalKeys(Ramp, t)[0], MinSpeed, MaxSpeed);

            public void Prepare(double frameSec, long n)
            {
                FrameSec = frameSec;
                if (Identity) return;
                Sigma = new double[n + 1];
                if (Ramp == null) { for (long k = 0; k <= n; k++) Sigma[k] = Speed * k * frameSec; MinV = MaxV = Speed; return; }
                const int sub = 8;
                double acc = 0, mn = double.MaxValue, mx = 0;
                Sigma[0] = 0;
                for (long k = 0; k < n; k++)
                {
                    for (int s = 0; s < sub; s++)
                    {
                        double v = SpeedAt((k + (s + 0.5) / sub) * frameSec);
                        acc += v * frameSec / sub;
                        mn = Math.Min(mn, v); mx = Math.Max(mx, v);
                    }
                    Sigma[k + 1] = acc;
                }
                MinV = n > 0 ? mn : SpeedAt(0); MaxV = n > 0 ? mx : SpeedAt(0);
            }

            /// <summary>Source offset at output frame k (past the end: continues at the last speed).</summary>
            public double Src(long k)
            {
                if (Identity || Sigma == null) return k * FrameSec;
                long n = Sigma.Length - 1;
                if (k <= 0) return k * FrameSec * SpeedAt(0);
                if (k <= n) return Sigma[k];
                return Sigma[n] + (k - n) * FrameSec * SpeedAt(n * FrameSec);
            }

            /// <summary>Constant speed below the mute threshold: the item is silent.</summary>
            public bool MuteAll => Ramp == null && Speed < MuteBelowSpeed - 1e-9;
        }

        /// <summary>setpts for a piece of a sped-up / slowed item: input frame time T (seconds after the seek point,
        /// which is source offset Src(localStart)) -> output pts relative to the piece start.</summary>
        private static string SpeedSetpts(ItemDef it, long localStart, long n)
        {
            var m = it.Map;
            if (m.Ramp == null) return $"setpts='T/{F(m.Speed)}/TB'";
            double s0 = m.Src(localStart);
            var pts = new List<(double x, double y)>();
            for (long k = localStart; k <= localStart + n + 2; k++) pts.Add((m.Src(k) - s0, (k - localStart) * m.FrameSec));
            pts = Simplify(pts, 0.0002);
            return "setpts='(" + Pwl("T", pts, true) + ")/TB'";
        }

        private static string? InterpFilter(Ctx c, ItemDef it)
        {
            if (it.Interp == "none" || it.Probe == null || it.Probe.Fps <= 0) return null;
            double outFps = (double)c.FpsNum / c.FpsDen;
            double minV = it.Map.Identity ? 1 : it.Map.MinV;
            if (it.Probe.Fps * minV >= outFps * 0.999) return null;   // enough real frames: plain frame sampling
            return it.Interp == "mci"
                ? $"minterpolate=fps={c.Rate}:mi_mode=mci:mc_mode=aobmc:me_mode=bidir:vsbmc=1:scd=none"
                : $"framerate=fps={c.Rate}:interp_start=0:interp_end=255:scene=100";
        }

        // ───────────────────────────── animated geometry ─────────────────────────────

        private enum AnimMode { None, Crop, Layer }

        /// <summary>Per-frame placement of an animated item. Crop mode: the picture rectangle on the canvas is fixed
        /// (Geo = its visible part) and only the source rectangle moves (one perspective pass). Layer mode: the
        /// picture moves or resizes inside a fixed transparent layer (Geo = the layer; a second perspective pass maps
        /// the picture into its rectangle per frame).</summary>
        private sealed class Anim
        {
            public AnimMode Mode;
            public RectD[] R = Array.Empty<RectD>();      // source rect per item frame (visible part in Crop mode)
            public RectD[] P = Array.Empty<RectD>();      // picture rect on the canvas per item frame (Layer mode)
            public double[]? Op;                           // opacity per item frame when animated
            public int Ux, Uy, Uw, Uh;                     // fixed source window read by the first pass (even)
            public RectD P0;                               // picture rect of the first frame (Crop mode: every frame)
            public bool RStatic;
        }

        private static bool HasMotion(ItemDef it) =>
            (it.KfCrop != null && !KeysConstant(it.KfCrop)) || (it.KfBox != null && !KeysConstant(it.KfBox)) ||
            (it.KfOpacity != null && !KeysConstant(it.KfOpacity)) || EditorEffects.AnimMoves(it.AnimJ) || EditorEffects.CameraMoves(it.Fx);

        /// <summary>Animation state at item-local render time t (the cut-off front counts, so a range render matches).</summary>
        private static EditorEffects.AnimState AnimAt(ItemDef it, double t) =>
            it.AnimJ == null ? EditorEffects.AnimState.Rest : EditorEffects.Anim(it.AnimJ, t + it.Cut, it.FullDur);

        /// <summary>Picture rect (canvas px, unclipped) and source rect (source px) of an item at local time t,
        /// following the same crop / box / fit rules as <see cref="Geometry"/>. False = nothing to draw.</summary>
        private static bool Place(ItemDef it, Ctx c, double t, out RectD p, out RectD r)
        {
            var pr = it.Probe!;
            double sw = pr.Width, sh = pr.Height;
            RectD crop = it.KfCrop != null ? ToRect(EvalKeys(it.KfCrop, t)) : it.Crop;
            RectD box = it.KfBox != null ? ToRect(EvalKeys(it.KfBox, t)) : it.Box;
            if (it.AnimJ != null)
            {
                var st = AnimAt(it, t);
                if (st.Moves) { var (ax, ay, aw, ah) = EditorEffects.AnimBox(box.X, box.Y, box.W, box.H, st); box = new RectD(ax, ay, aw, ah); }
            }
            if (it.Fx != null) { var (qx, qy, qw, qh) = EditorEffects.CameraCrop(it.Fx, t + it.Cut, crop.X, crop.Y, crop.W, crop.H); crop = new RectD(qx, qy, qw, qh); }
            p = default; r = default;
            double cx0 = Math.Clamp(crop.X, 0, 1) * sw, cy0 = Math.Clamp(crop.Y, 0, 1) * sh;
            double cx1 = Math.Clamp(crop.X + crop.W, 0, 1) * sw, cy1 = Math.Clamp(crop.Y + crop.H, 0, 1) * sh;
            if (cx1 - cx0 < 2 || cy1 - cy0 < 2) { cx0 = 0; cy0 = 0; cx1 = sw; cy1 = sh; }
            double cw = cx1 - cx0, ch = cy1 - cy0;
            double bx = box.X * c.W, by = box.Y * c.H, bw = box.W * c.W, bh = box.H * c.H;
            if (bw < 1 || bh < 1) return false;
            if (it.Fit == "fill") { p = new RectD(bx, by, bw, bh); r = new RectD(cx0, cy0, cw, ch); }
            else if (it.Fit == "cover")
            {
                double s = Math.Max(bw / cw, bh / ch);
                double sW = bw / s, sH = bh / s;
                p = new RectD(bx, by, bw, bh); r = new RectD(cx0 + (cw - sW) / 2, cy0 + (ch - sH) / 2, sW, sH);
            }
            else
            {
                double s = Math.Min(bw / cw, bh / ch);
                double dw = cw * s, dh = ch * s;
                p = new RectD(bx + (bw - dw) / 2, by + (bh - dh) / 2, dw, dh); r = new RectD(cx0, cy0, cw, ch);
            }
            return true;
        }

        private static RectD ToRect(double[] v) => new RectD(v[0], v[1], v[2], v[3]);

        /// <summary>Works out an animated item's mode, fixed layer (returned as its Geo) and per-frame rectangles.
        /// Null = never visible. Items whose motion turns out constant fall back to the static path (it.Anim stays null).</summary>
        private static Geo? AnimGeometry(ItemDef it, Ctx c)
        {
            var pr = it.Probe!;
            if (pr.Width < 2 || pr.Height < 2) return null;
            long n = Math.Max(1, it.N);
            var P = new RectD[n]; var R = new RectD[n]; var ok = new bool[n];
            bool animAlpha = EditorEffects.AnimMoves(it.AnimJ);
            double[]? op = (it.KfOpacity != null && !KeysConstant(it.KfOpacity)) || animAlpha ? new double[n] : null;
            for (long k = 0; k < n; k++)
            {
                double t = c.Sec(k);
                ok[k] = Place(it, c, t, out P[k], out R[k]);
                if (op != null)
                {
                    double b = it.KfOpacity != null ? EvalKeys(it.KfOpacity, t)[0] : it.Opacity;
                    op[k] = Math.Clamp(b * (animAlpha ? AnimAt(it, t).Alpha : 1), 0, 1);
                }
            }
            if (op != null && animAlpha && it.KfOpacity == null && op.All(v => Math.Abs(v - op[0]) < 1e-9)) op = null;
            if (!ok.Any(b => b)) return null;
            // frames with an empty box: reuse the nearest drawable placement at zero opacity
            if (ok.Any(b => !b))
            {
                op ??= Enumerable.Repeat(1.0, (int)n).ToArray();
                long last = Array.IndexOf(ok, true);
                for (long k = 0; k < n; k++) { if (ok[k]) last = k; else { P[k] = P[last]; R[k] = R[last]; op[k] = 0; } }
            }
            bool pStatic = P.All(q => Near(q, P[0], 0.5));
            bool rStatic = R.All(q => Near(q, R[0], 0.25));
            if (pStatic && rStatic && op == null)
            {
                // keyframes that do not actually move anything: the plain static path
                if (it.KfCrop != null) it.Crop = ToRect(EvalKeys(it.KfCrop, 0));
                if (it.KfBox != null) it.Box = ToRect(EvalKeys(it.KfBox, 0));
                return Geometry(it, c);
            }
            var a = new Anim { Op = op, RStatic = rStatic, P0 = P[0] };
            Geo g;
            if (pStatic)
            {
                // fixed picture rect: cut to the canvas, carry the cut back to every frame's source rect
                var p0 = P[0];
                double vx0 = Math.Max(p0.X, 0), vy0 = Math.Max(p0.Y, 0), vx1 = Math.Min(p0.X + p0.W, c.W), vy1 = Math.Min(p0.Y + p0.H, c.H);
                if (vx1 - vx0 < 2 || vy1 - vy0 < 2) return null;
                g = new Geo { DstX = Even(vx0), DstY = Even(vy0) };
                g.DstW = Math.Min(Even(vx1), Even(c.W)) - g.DstX; g.DstH = Math.Min(Even(vy1), Even(c.H)) - g.DstY;
                if (g.DstW < 2 || g.DstH < 2) return null;
                a.Mode = AnimMode.Crop;
                a.R = new RectD[n];
                for (long k = 0; k < n; k++)
                {
                    var r = R[k];
                    double kx = r.W / p0.W, ky = r.H / p0.H;
                    a.R[k] = new RectD(r.X + (g.DstX - p0.X) * kx, r.Y + (g.DstY - p0.Y) * ky, g.DstW * kx, g.DstH * ky);
                }
            }
            else
            {
                double lx0 = double.MaxValue, ly0 = double.MaxValue, lx1 = double.MinValue, ly1 = double.MinValue;
                foreach (var q in P) { lx0 = Math.Min(lx0, q.X); ly0 = Math.Min(ly0, q.Y); lx1 = Math.Max(lx1, q.X + q.W); ly1 = Math.Max(ly1, q.Y + q.H); }
                lx0 = Math.Max(lx0, 0); ly0 = Math.Max(ly0, 0); lx1 = Math.Min(lx1, c.W); ly1 = Math.Min(ly1, c.H);
                if (lx1 - lx0 < 2 || ly1 - ly0 < 2) return null;
                g = new Geo { DstX = (int)Math.Floor(lx0 / 2) * 2, DstY = (int)Math.Floor(ly0 / 2) * 2 };
                g.DstW = Math.Min((int)Math.Ceiling(lx1 / 2) * 2, c.W) - g.DstX;   // canvas sizes are even
                g.DstH = Math.Min((int)Math.Ceiling(ly1 / 2) * 2, c.H) - g.DstY;
                if (g.DstW < 2 || g.DstH < 2) return null;
                a.Mode = AnimMode.Layer;
                a.R = R; a.P = P;
            }
            // the source window the first pass reads: union of every frame's source rect, clamped, even
            double ux0 = double.MaxValue, uy0 = double.MaxValue, ux1 = double.MinValue, uy1 = double.MinValue;
            foreach (var q in a.R) { ux0 = Math.Min(ux0, q.X); uy0 = Math.Min(uy0, q.Y); ux1 = Math.Max(ux1, q.X + q.W); uy1 = Math.Max(uy1, q.Y + q.H); }
            int sw = pr.Width & ~1, sh = pr.Height & ~1;
            a.Ux = Math.Clamp((int)Math.Floor(ux0 / 2) * 2, 0, Math.Max(0, sw - 2));
            a.Uy = Math.Clamp((int)Math.Floor(uy0 / 2) * 2, 0, Math.Max(0, sh - 2));
            a.Uw = Math.Clamp((int)Math.Ceiling(ux1 / 2) * 2, a.Ux + 2, sw) - a.Ux;
            a.Uh = Math.Clamp((int)Math.Ceiling(uy1 / 2) * 2, a.Uy + 2, sh) - a.Uy;
            g.SrcX = a.Ux; g.SrcY = a.Uy; g.SrcW = a.Uw; g.SrcH = a.Uh;
            it.Anim = a;
            return g;
        }

        private static bool Near(RectD a, RectD b, double tol) =>
            Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol && Math.Abs(a.W - b.W) <= tol && Math.Abs(a.H - b.H) <= tol;

        /// <summary>Filters after the frame-exact head of an animated piece (input: the source window U at source
        /// resolution, n frames numbered from 0): ends as a yuva420p picture of the item's Geo size.</summary>
        private static void AnimTail(List<string> f, ItemDef it, long localStart, long n, Action<int, int, RectD>? colour = null)
        {
            var a = it.Anim!; var g = it.Geo!;
            string Coord(Func<long, double> val)
            {
                var pts = new List<(double x, double y)>();
                // perspective's "in" counts frames from 1
                for (long k = 0; k < n; k++) pts.Add((k + 1, val(localStart + k)));
                return Pwl("in", Simplify(pts, 0.05), false);
            }
            RectD Ra(long k) => a.R[Math.Clamp(k, 0, a.R.Length - 1)];
            if (!a.RStatic)
            {
                // pass 1: the current source rect (relative to the window U) fills the frame, sub-pixel exact
                string l = Coord(k => Ra(k).X - a.Ux), t = Coord(k => Ra(k).Y - a.Uy);
                string r = Coord(k => Ra(k).X + Ra(k).W - a.Ux), b = Coord(k => Ra(k).Y + Ra(k).H - a.Uy);
                f.Add($"perspective=x0='{l}':y0='{t}':x1='{r}':y1='{t}':x2='{l}':y2='{b}':x3='{r}':y3='{b}':sense=source:interpolation=cubic:eval=frame");
            }
            if (a.Mode == AnimMode.Crop)
            {
                f.Add($"scale={g.DstW}:{g.DstH}:flags=bicubic");
                f.Add("format=yuva420p");
                f.Add("setsar=1");
                colour?.Invoke(g.DstW, g.DstH, new RectD(a.P0.X - g.DstX, a.P0.Y - g.DstY, a.P0.W, a.P0.H));
                return;
            }
            // layer mode: the picture, stretched to the layer, is mapped into its per-frame rectangle (pass 2);
            // the 2 px transparent border makes everything outside the picture transparent
            int lw = g.DstW, lh = g.DstH;
            RectD Pa(long k) => a.P[Math.Clamp(k, 0, a.P.Length - 1)];
            double Ax(long k) => Math.Max(1, Pa(k).W) / lw;
            double Ay(long k) => Math.Max(1, Pa(k).H) / lh;
            double Ox(long k) => Pa(k).X - g.DstX + 2;
            double Oy(long k) => Pa(k).Y - g.DstY + 2;
            string x0 = Coord(k => Ox(k) - 2 * Ax(k)), x1 = Coord(k => Ox(k) + (lw + 2) * Ax(k));
            string y0 = Coord(k => Oy(k) - 2 * Ay(k)), y1 = Coord(k => Oy(k) + (lh + 2) * Ay(k));
            f.Add($"scale={lw}:{lh}:flags=bicubic");
            f.Add("format=yuva420p");
            colour?.Invoke(lw, lh, new RectD(0, 0, lw, lh));   // here the frame is the whole picture, stretched
            f.Add($"pad={lw + 4}:{lh + 4}:2:2:color=black@0");
            f.Add($"perspective=x0='{x0}':y0='{y0}':x1='{x1}':y1='{y0}':x2='{x0}':y2='{y1}':x3='{x1}':y3='{y1}':sense=destination:interpolation=cubic:eval=frame");
            f.Add($"crop={lw}:{lh}:2:2");
            f.Add("setsar=1");
        }

        /// <summary>Animated opacity: a tiny generated alpha mask (value per frame), scaled to the piece and multiplied
        /// into the piece's alpha with blend. Returns the new label.</summary>
        private static string OpacityMask(Ctx c, ItemDef it, string piece, long localStart, long n)
        {
            var g = it.Geo!; var op = it.Anim!.Op!;
            var pts = new List<(double x, double y)>();
            for (long k = 0; k < n; k++) pts.Add((k, 255 * op[Math.Clamp(localStart + k, 0, op.Length - 1)]));
            string expr = Pwl("N", Simplify(pts, 0.5), false);
            string m = c.L("m"), o = c.L("p");
            c.Chains.Add($"color=c=white:s=16x16:r={c.Rate},trim=end_frame={n},format=yuva420p,geq=lum='255':cb='128':cr='128':a='clip({expr},0,255)',scale={g.DstW}:{g.DstH},setsar=1{m}");
            c.Chains.Add($"{piece}{m}blend=c0_mode=normal:c1_mode=normal:c2_mode=normal:c3_mode=multiply{o}");
            return o;
        }

        // ───────────────────────────── expressions ─────────────────────────────

        /// <summary>Douglas-Peucker: keeps the points needed so that linear interpolation stays within tol of every
        /// sample.</summary>
        private static List<(double x, double y)> Simplify(List<(double x, double y)> pts, double tol)
        {
            if (pts.Count <= 2) return pts;
            var keep = new bool[pts.Count];
            keep[0] = keep[pts.Count - 1] = true;
            var stack = new Stack<(int a, int b)>();
            stack.Push((0, pts.Count - 1));
            while (stack.Count > 0)
            {
                var (a, b) = stack.Pop();
                if (b - a < 2) continue;
                double x0 = pts[a].x, y0 = pts[a].y, x1 = pts[b].x, y1 = pts[b].y;
                double worst = -1; int wi = -1;
                for (int i = a + 1; i < b; i++)
                {
                    double yl = x1 == x0 ? y0 : y0 + (y1 - y0) * (pts[i].x - x0) / (x1 - x0);
                    double d = Math.Abs(pts[i].y - yl);
                    if (d > worst) { worst = d; wi = i; }
                }
                if (worst > tol) { keep[wi] = true; stack.Push((a, wi)); stack.Push((wi, b)); }
            }
            var r = new List<(double x, double y)>();
            for (int i = 0; i < pts.Count; i++) if (keep[i]) r.Add(pts[i]);
            return r;
        }

        /// <summary>Piecewise-linear ffmpeg expression in <paramref name="v"/> through the points (sorted by x).
        /// Before the first point: its value; after the last: its value, or the last slope continued when
        /// <paramref name="extrapolate"/>. Written as a balanced sum of non-overlapping segments, so neither parsing nor
        /// evaluation recurses deeply however many points there are.</summary>
        private static string Pwl(string v, List<(double x, double y)> p, bool extrapolate)
        {
            if (p.Count == 0) return "0";
            if (p.Count == 1 || p.All(q => Math.Abs(q.y - p[0].y) < 1e-9 && !extrapolate)) return N(p[0].y);
            var terms = new List<string>();
            double firstSlope = p.Count > 1 && p[1].x > p[0].x ? (p[1].y - p[0].y) / (p[1].x - p[0].x) : 0;
            terms.Add(extrapolate ? $"lt({v},{N(p[0].x)})*({N(p[0].y)}+({v}-{N(p[0].x)})*{N(firstSlope)})" : $"lt({v},{N(p[0].x)})*{N(p[0].y)}");
            for (int i = 0; i + 1 < p.Count; i++)
            {
                var (x0, y0) = p[i]; var (x1, y1) = p[i + 1];
                if (x1 <= x0) continue;
                double s = (y1 - y0) / (x1 - x0);
                string seg = $"gte({v},{N(x0)})*lt({v},{N(x1)})";
                terms.Add(Math.Abs(s) < 1e-12 ? $"{seg}*{N(y0)}" : $"{seg}*({N(y0)}+({v}-{N(x0)})*{N(s)})");
            }
            var (xl, yl) = p[p.Count - 1];
            double lastSlope = p.Count > 1 && xl > p[p.Count - 2].x ? (yl - p[p.Count - 2].y) / (xl - p[p.Count - 2].x) : 0;
            terms.Add(extrapolate ? $"gte({v},{N(xl)})*({N(yl)}+({v}-{N(xl)})*{N(lastSlope)})" : $"gte({v},{N(xl)})*{N(yl)}");
            return Balanced(terms, 0, terms.Count);
        }

        private static string Balanced(List<string> t, int a, int b)
        {
            if (b - a == 1) return t[a];
            int m = (a + b) / 2;
            return "(" + Balanced(t, a, m) + ")+(" + Balanced(t, m, b) + ")";
        }

        /// <summary>A number for an expression (negative values in parentheses).</summary>
        private static string N(double v)
        {
            string s = (Math.Abs(v) < 5e-9 ? 0 : v).ToString("0.########", CultureInfo.InvariantCulture);
            return s.StartsWith("-", StringComparison.Ordinal) ? "(" + s + ")" : s;
        }
    }
}
