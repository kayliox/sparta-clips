// Editor render engine, effects pack: colour per clip (lutrgb + saturation matrix + vignette mask), flash, freeze
// frames and picture sequences (typewriter / counter text, shape draw-on), blur / pixelate regions and the flash,
// glitch and whip pan transitions. The maths lives in EditorEffects (shared with the preview's editor-core.js).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace SpartaClips
{
    internal static partial class EditorRender
    {
        // ───────────────────────────── colour ─────────────────────────────

        /// <summary>Colour on a picture of w x h pixels whose whole picture rectangle (in those pixels, it may reach past
        /// the edges) is rel. Appends to f; the vignette needs a second input, so it ends the chain so far (head moves).
        /// The picture leaves in gbrap: the caller converts it back.</summary>
        private static void ColorStage(Ctx c, ItemDef it, List<string> f, ref string head, int w, int h, RectD rel)
        {
            var col = it.Color; if (col == null) return;
            f.Add("format=gbrap");
            if (col.PerChannel)
            {
                string L(int ch) { var (s, i) = col.Channel(ch); return $"clip(val*{N(s)}+{N(i * 255 + 0.5)},0,255)"; }
                f.Add($"lutrgb=r='{L(0)}':g='{L(1)}':b='{L(2)}'");
            }
            if (Math.Abs(col.Saturation - 1) > 1e-6)
            {
                var m = col.SatMatrix();
                f.Add($"colorchannelmixer=rr={F(m[0])}:rg={F(m[1])}:rb={F(m[2])}:gr={F(m[3])}:gg={F(m[4])}:gb={F(m[5])}:br={F(m[6])}:bg={F(m[7])}:bb={F(m[8])}");
            }
            if (col.Vignette > 1e-6 && rel.W >= 1 && rel.H >= 1)
            {
                string pre = c.L("c");
                c.Chains.Add(head + string.Join(",", f) + pre);
                f.Clear();
                // a small mask (one frame, looped), scaled up: centre 1, corners 1 - 0.9 * amount
                int mw = Math.Clamp(w, 2, 160), mh = Math.Clamp(h, 2, 160);
                string ux = $"(((X+0.5)*{N((double)w / mw)}-{N(rel.X + rel.W / 2)})/{N(rel.W / 2)})";
                string vy = $"(((Y+0.5)*{N((double)h / mh)}-{N(rel.Y + rel.H / 2)})/{N(rel.H / 2)})";
                string t = $"clip((sqrt({ux}*{ux}+{vy}*{vy})/sqrt(2)-0.3)/0.7,0,1)";
                string e = $"255*(1-{N(0.9 * col.Vignette)}*{t}*{t}*(3-2*{t}))";
                string m = c.L("m"), o = c.L("c");
                c.Chains.Add($"color=c=white:s={mw}x{mh}:r={c.Rate},trim=end_frame=1,format=gbrp,geq=r='{e}':g='{e}':b='{e}',scale={w}:{h}:flags=bilinear,format=gbrap,setsar=1,loop=loop=-1:size=1:start=0{m}");
                c.Chains.Add($"{pre}{m}blend=all_mode=multiply:shortest=1{o}");
                head = o;
            }
        }

        /// <summary>The picture rectangle of a static item relative to its visible part (Geo), for the vignette.</summary>
        private static RectD PictureRel(ItemDef it, Ctx c)
        {
            var g = it.Geo!;
            if (!Place(it, c, 0, out var p, out _)) return new RectD(0, 0, g.DstW, g.DstH);
            return new RectD(p.X - g.DstX, p.Y - g.DstY, p.W, p.H);
        }

        // ───────────────────────────── flash ─────────────────────────────

        /// <summary>The flash effects of a piece (local frames [localStart, localStart+n), piece pts from 0): the flash
        /// colour laid over the picture with a per-frame strength, the picture's own alpha kept. Returns the new head (f
        /// is flushed into it) or the old one when no flash falls in the piece.</summary>
        private static string FlashStage(Ctx c, ItemDef it, string head, List<string> f, long localStart, long n)
        {
            if (!EditorEffects.HasFlash(it.Fx)) return head;
            var a = new double[n]; string color = "#ffffff"; long k0 = -1, k1 = -1;
            for (long k = 0; k < n; k++)
            {
                a[k] = EditorEffects.Flash(it.Fx, c.Sec(localStart + k) + it.Cut, out var col);
                if (a[k] > 1e-4) { if (k0 < 0) { k0 = k; color = col; } k1 = k; }
            }
            if (k0 < 0) return head;
            var g = it.Geo!;
            string p0 = c.L("p"), pa = c.L("s"), pb = c.L("s"), al = c.L("a"), rgb = c.L("s"), m = c.L("m"), o = c.L("p"), outL = c.L("p");
            c.Chains.Add(head + (f.Count > 0 ? string.Join(",", f) : "null") + p0);
            f.Clear();
            c.Chains.Add($"{p0}split{pa}{pb}");
            c.Chains.Add($"{pb}alphaextract{al}");
            c.Chains.Add($"{pa}format=yuv420p{rgb}");
            var pts = new List<(double x, double y)>();
            for (long k = k0; k <= k1; k++) pts.Add((k - k0, 255 * Math.Clamp(a[k], 0, 1)));
            string expr = Pwl("N", Simplify(pts, 0.5), false);
            c.Chains.Add($"color=c={ParseColor(color)}:s=16x16:r={c.Rate},trim=end_frame={k1 - k0 + 1},format=yuva420p," +
                         $"geq=lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)':a='clip({expr},0,255)',scale={g.DstW}:{g.DstH},setsar=1,setpts=PTS+{k0}{m}");
            c.Chains.Add($"{rgb}{m}overlay=x=0:y=0:format=yuv420:eof_action=pass{o}");
            c.Chains.Add($"{o}{al}alphamerge{outL}");
            return outL;
        }

        // ───────────────────────────── picture sequences ─────────────────────────────

        /// <summary>An image item whose picture changes over time (seq): an ffconcat list of the pictures for the piece's
        /// frames, each lasting whole frames. Returns the input index.</summary>
        private static int SeqInput(Ctx c, ItemDef it, long localStart, long n)
        {
            var seq = it.Seq!;
            var starts = seq.Select(e => (long)Math.Round(e.t * c.FpsNum / c.FpsDen)).ToList();
            int first = 0;
            for (int i = 0; i < seq.Count; i++) if (starts[i] <= localStart) first = i;
            static string Esc(string p) => p.Replace('\\', '/').Replace("'", "'\\''");
            var sb = new StringBuilder("ffconcat version 1.0\n");
            long cur = localStart, to = localStart + n; string last = seq[first].src;
            for (int i = first; i < seq.Count && cur < to; i++)
            {
                long end = i + 1 < seq.Count ? Math.Min(to, starts[i + 1]) : to;
                if (end <= cur) continue;
                sb.Append("file '").Append(Esc(seq[i].src)).Append("'\n");
                sb.Append("option framerate ").Append(c.Rate).Append('\n');
                sb.Append("duration ").Append(c.Sec(end - cur).ToString("0.#########", Inv)).Append('\n');
                last = seq[i].src; cur = end;
            }
            sb.Append("file '").Append(Esc(last)).Append("'\noption framerate ").Append(c.Rate).Append('\n');   // the last entry's duration only counts with a file after it
            string path = Path.Combine(Path.GetTempPath(), "sparta_editor_seq_" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            c.Temps?.Add(path);
            return c.AddInput("-an -sn -dn -f concat -safe 0", path);
        }

        // ───────────────────────────── regions ─────────────────────────────

        /// <summary>A blur / pixelate region: what lies below it on the canvas, blurred or pixelated inside its
        /// (keyframable) rectangle. Returns the new canvas label.</summary>
        private static string RegionOp(Ctx c, ItemDef it, string cur)
        {
            long n = it.N;
            var R = new RectD[n];
            double ux0 = double.MaxValue, uy0 = double.MaxValue, ux1 = double.MinValue, uy1 = double.MinValue;
            for (long k = 0; k < n; k++)
            {
                var b = it.KfBox != null ? ToRect(EvalKeys(it.KfBox, c.Sec(k))) : it.Box;
                double x0 = Math.Clamp(b.X * c.W, 0, c.W), y0 = Math.Clamp(b.Y * c.H, 0, c.H);
                double x1 = Math.Clamp((b.X + b.W) * c.W, 0, c.W), y1 = Math.Clamp((b.Y + b.H) * c.H, 0, c.H);
                R[k] = new RectD(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
                if (R[k].W >= 1 && R[k].H >= 1) { ux0 = Math.Min(ux0, x0); uy0 = Math.Min(uy0, y0); ux1 = Math.Max(ux1, x1); uy1 = Math.Max(uy1, y1); }
            }
            if (ux0 == double.MaxValue) return cur;
            bool pix = it.RegionMode == "pixelate";
            double amt = it.RegionAmount * c.H / 1080.0;
            int blk = pix ? Math.Max(2, Even(amt)) : 0;
            double sigma = pix ? 0 : Math.Min(300, amt);
            // the work area: the union grown by the blur's reach, or out to whole blocks (blocks sit on the canvas grid)
            int mx0, my0, mx1, my1;
            if (pix)
            {
                mx0 = (int)Math.Floor(ux0 / blk) * blk; my0 = (int)Math.Floor(uy0 / blk) * blk;
                mx1 = Math.Min(c.W, (int)Math.Ceiling(ux1 / blk) * blk); my1 = Math.Min(c.H, (int)Math.Ceiling(uy1 / blk) * blk);
            }
            else
            {
                int mg = (int)Math.Ceiling(3 * sigma);
                mx0 = Math.Max(0, (int)Math.Floor((ux0 - mg) / 2) * 2); my0 = Math.Max(0, (int)Math.Floor((uy0 - mg) / 2) * 2);
                mx1 = Math.Min(c.W, (int)Math.Ceiling((ux1 + mg) / 2) * 2); my1 = Math.Min(c.H, (int)Math.Ceiling((uy1 + mg) / 2) * 2);
            }
            int mw = mx1 - mx0, mh = my1 - my0;
            if (mw < 2 || mh < 2) return cur;
            string en = $"between(t,{F(c.Sec(it.Sf) - c.Sec(1) / 2)},{F(c.Sec(it.Ef) - c.Sec(1) / 2)})";
            string fx = pix ? $"pixelize=w={blk}:h={blk}:m=avg:enable='{en}'" : $"gblur=sigma={F(sigma)}:steps=3:enable='{en}'";
            string sa = c.L("r"), sb = c.L("r"), work = c.L("w"), next = c.L("v");
            c.Chains.Add($"{cur}split{sa}{sb}");
            bool still = R.All(q => Near(q, R[0], 0.25));
            if (still)
            {
                var r = R[0];
                int rx0 = Math.Clamp((int)Math.Floor(r.X / 2) * 2, mx0, mx1 - 2), ry0 = Math.Clamp((int)Math.Floor(r.Y / 2) * 2, my0, my1 - 2);
                int rx1 = Math.Clamp((int)Math.Ceiling((r.X + r.W) / 2) * 2, rx0 + 2, mx1), ry1 = Math.Clamp((int)Math.Ceiling((r.Y + r.H) / 2) * 2, ry0 + 2, my1);
                c.Chains.Add($"{sb}crop={mw}:{mh}:{mx0}:{my0},{fx},crop={rx1 - rx0}:{ry1 - ry0}:{rx0 - mx0}:{ry0 - my0}{work}");
                c.Chains.Add($"{sa}{work}overlay=x={rx0}:y={ry0}:eof_action=pass:enable='{en}'{next}");
                return next;
            }
            // a moving rectangle: an alpha mask, white inside the rectangle, made by sliding four black slabs over white
            c.Chains.Add($"{sb}crop={mw}:{mh}:{mx0}:{my0},{fx},format=yuva420p{work}");
            string Edge(Func<RectD, double> v)
            {
                var pts = new List<(double x, double y)>();
                for (long k = 0; k < n; k++) pts.Add((c.Sec(it.Sf + k), v(R[k])));
                return Pwl("t", Simplify(pts, 0.25), false);
            }
            string ex0 = Edge(q => q.X - mx0), ex1 = Edge(q => q.X + q.W - mx0), ey0 = Edge(q => q.Y - my0), ey1 = Edge(q => q.Y + q.H - my0);
            long total = it.Ef;   // the mask only matters up to the region's end
            string m = c.L("m");
            c.Chains.Add($"color=c=white:s={mw}x{mh}:r={c.Rate},trim=end_frame={total},format=gray{m}");
            (string x, string y)[] slabs =
            {
                ($"floor({ex0}+0.5)-{mw}", "0"), ($"floor({ex1}+0.5)", "0"),
                ("0", $"floor({ey0}+0.5)-{mh}"), ("0", $"floor({ey1}+0.5)"),
            };
            foreach (var (x, y) in slabs)
            {
                string s = c.L("k"), o = c.L("m");
                c.Chains.Add($"color=c=black:s={mw}x{mh}:r={c.Rate},trim=end_frame={total},format=gray{s}");
                c.Chains.Add($"{m}{s}overlay=x='{x}':y='{y}':eval=frame:eof_action=pass:enable='{en}'{o}");
                m = o;
            }
            string wm = c.L("w");
            c.Chains.Add($"{work}{m}alphamerge{wm}");
            c.Chains.Add($"{sa}{wm}overlay=x={mx0}:y={my0}:eof_action=pass:enable='{en}'{next}");
            return next;
        }

        // ───────────────────────────── transitions ─────────────────────────────

        // The three transitions below are built from cheap per-frame filters (overlay positions, enable switches, a
        // small alpha mask) rather than xfade's per-pixel custom expressions, which are slow at 3440x1440 and not
        // thread-safe with st()/ld(). Progress p = k / frames (k = 0 .. frames-1), as xfade's built-in transitions.

        /// <summary>Flash: A until halfway, then B, under a flash of white whose strength is 1 - |1 - 2p|.</summary>
        private static string FlashTrans(Ctx c, string fa, string fb, int rw, int rh, long frames)
        {
            string a = c.L("y"), b = c.L("y"), bs = c.L("y"), m = c.L("m"), o = c.L("y");
            c.Chains.Add($"{fa}setpts=PTS-STARTPTS{a}");
            c.Chains.Add($"{fb}setpts=PTS-STARTPTS{b}");
            c.Chains.Add($"{a}{b}overlay=x=0:y=0:format=yuv420:eof_action=pass:enable='gte(n,{N(frames / 2.0)})'{bs}");
            var pts = new List<(double x, double y)>();
            for (long k = 0; k < frames; k++) pts.Add((k, 255 * (1 - Math.Abs(1 - 2.0 * k / frames))));
            string w = Pwl("N", Simplify(pts, 0.5), false);
            c.Chains.Add($"color=c=white:s=16x16:r={c.Rate},trim=end_frame={frames},format=yuva420p,geq=lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)':a='clip({w},0,255)',scale={rw}:{rh},setsar=1{m}");
            c.Chains.Add($"{bs}{m}overlay=x=0:y=0:format=yuv420:eof_action=pass{o}");
            return o;
        }

        /// <summary>Glitch: the picture cut into horizontal slices; each slice jumps sideways (wrapping) by a random amount
        /// per time step, scaled by the intensity g = 1 - |1 - 2p|, and switches from A to B at its own random moment
        /// around the middle. EditorEffects.Rnd is the noise (the preview uses the same).</summary>
        private static string GlitchTrans(Ctx c, string fa, string fb, int rw, int rh, long frames)
        {
            int sl = EditorEffects.GlitchSlices, steps = EditorEffects.GlitchSteps;
            string a = c.L("y"), b = c.L("y");
            var al = Enumerable.Range(0, sl).Select(_ => c.L("s")).ToList();
            var bl = Enumerable.Range(0, sl).Select(_ => c.L("s")).ToList();
            c.Chains.Add($"{fa}setpts=PTS-STARTPTS,split={sl}" + string.Concat(al));
            c.Chains.Add($"{fb}setpts=PTS-STARTPTS,split={sl}" + string.Concat(bl));
            var outs = new List<string>();
            for (int i = 0; i < sl; i++)
            {
                int y0 = GlitchRow(i, rh), y1 = GlitchRow(i + 1, rh);
                if (y1 - y0 < 2) continue;
                var useB = new bool[frames]; var dx = new int[frames];
                for (long k = 0; k < frames; k++)
                {
                    double p = (double)k / frames, g = 1 - Math.Abs(1 - 2 * p);
                    int s = Math.Min(steps - 1, (int)Math.Floor(p * steps));
                    useB[k] = p > 0.5 + 0.35 * g * EditorEffects.Rnd(i + 31, s);
                    int d = (int)Math.Round(0.09 * rw * g * EditorEffects.Rnd(i, s));
                    dx[k] = ((d % rw) + rw) % rw;
                }
                string ca = c.L("y"), cb = c.L("y"), bs = c.L("y"), s1 = c.L("s"), s2 = c.L("s"), s3 = c.L("s"), o1 = c.L("y"), o2 = c.L("y");
                c.Chains.Add($"{al[i]}crop={rw}:{y1 - y0}:0:{y0}{ca}");
                c.Chains.Add($"{bl[i]}crop={rw}:{y1 - y0}:0:{y0}{cb}");
                c.Chains.Add($"{ca}{cb}overlay=x=0:y=0:format=yuv420:eof_action=pass:enable='{Runs(useB)}'{bs}");
                // shift right by dx with wrap-around: the slice drawn at dx and at dx - width over itself
                // by frame number from the time: overlay's own n in x / y counts from 1 (its enable n counts from 0)
                string X = Steps(dx, $"round(t*{c.FpsNum}/{c.FpsDen})");
                c.Chains.Add($"{bs}split=3{s1}{s2}{s3}");
                c.Chains.Add($"{s1}{s2}overlay=x='{X}':y=0:eval=frame:format=yuv420:eof_action=pass{o1}");
                c.Chains.Add($"{o1}{s3}overlay=x='{X}-{rw}':y=0:eval=frame:format=yuv420:eof_action=pass{o2}");
                outs.Add(o2);
            }
            if (outs.Count == 1) return outs[0];
            string o = c.L("y");
            c.Chains.Add(string.Concat(outs) + $"vstack=inputs={outs.Count}{o}");
            return o;
        }
        /// <summary>Top row of glitch slice i in a picture rh tall (even rows; the preview uses the same rows).</summary>
        public static int GlitchRow(int i, int rh) => i >= EditorEffects.GlitchSlices ? rh : (int)Math.Round(i * (double)rh / EditorEffects.GlitchSlices / 2) * 2;
        /// <summary>An expression in n that is 1 on the frames flagged in on (runs of between()).</summary>
        private static string Runs(bool[] on)
        {
            var terms = new List<string>();
            for (int k = 0; k < on.Length; k++)
            {
                if (!on[k]) continue;
                int e = k; while (e + 1 < on.Length && on[e + 1]) e++;
                terms.Add($"between(n,{k},{e})"); k = e;
            }
            return terms.Count == 0 ? "0" : Balanced(terms, 0, terms.Count);
        }
        /// <summary>An expression in the frame number nv (default n) holding v[nv] (runs of equal values).</summary>
        private static string Steps(int[] v, string nv = "n")
        {
            var terms = new List<string>();
            for (int k = 0; k < v.Length; k++)
            {
                int e = k; while (e + 1 < v.Length && v[e + 1] == v[k]) e++;
                if (v[k] != 0) terms.Add($"between({nv},{k},{e})*{v[k]}");
                k = e;
            }
            return terms.Count == 0 ? "0" : Balanced(terms, 0, terms.Count);
        }

        /// <summary>Whip pan: A and B side by side, the window sliding from A to B (ease in-out) with a horizontal blur
        /// that peaks halfway. Inputs: the two padded yuva420p pieces (rw x rh, frames from 0). Returns the layer label.</summary>
        private static string WhipPan(Ctx c, string fa, string fb, int rw, int rh, long frames)
        {
            string st = c.L("y"), sh = c.L("s"), bl = c.L("s"), m = c.L("m"), mb = c.L("y"), o = c.L("y");
            string u = $"(n/{frames})";
            string ease = $"if(lt({u},0.5),4*{u}*{u}*{u},1-pow(-2*{u}+2,3)/2)";
            c.Chains.Add($"{fa}{fb}hstack=inputs=2,trim=end_frame={frames},crop={rw}:{rh}:x='floor({rw}*{ease}/2)*2':y=0,setsar=1{st}");
            c.Chains.Add($"{st}setpts=PTS-STARTPTS,split{sh}{bl}");
            double sigma = Math.Max(2, rw * 0.02);
            var pts = new List<(double x, double y)>();
            for (long k = 0; k < frames; k++) pts.Add((k, 255 * Math.Sin(Math.PI * k / frames)));
            string w = Pwl("N", Simplify(pts, 0.5), false);
            c.Chains.Add($"color=c=white:s=16x16:r={c.Rate},trim=end_frame={frames},format=yuva420p,geq=lum='255':cb='128':cr='128':a='clip({w},0,255)',scale={rw}:{rh},setsar=1{m}");
            c.Chains.Add($"{bl}gblur=sigma={F(sigma)}:sigmaV=0:steps=3{mb}");
            string mm = c.L("y");
            c.Chains.Add($"{mb}{m}blend=c0_mode=normal:c1_mode=normal:c2_mode=normal:c3_mode=multiply{mm}");
            c.Chains.Add($"{sh}{mm}overlay=x=0:y=0:format=yuv420:eof_action=pass{o}");
            return o;
        }
    }
}
