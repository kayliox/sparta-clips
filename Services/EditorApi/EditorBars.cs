// Black bars detection for the crop pop-up and the control API (detect_bars): samples several frames across a clip,
// decodes each as 8-bit luma and votes, per row and column, whether it is bar: flat at the black level (bars are clean,
// a dark game picture still has texture a few levels above black) over nearly the whole line, so a small overlay in a
// bar (an FPS counter) does not break it. A line counts as bar when most samples agree; the stable result wins over a
// single menu or a fade to black.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static class EditorBars
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private const int MinSamples = 8, MaxSamples = 16;
        private const int Lift = 4;            // a pixel brighter than the black level + this is picture (bars are flat)
        private const double Overlay = 0.06;   // a bar line may have up to 6 % lit pixels (an FPS counter, a logo)
        private const double Quorum = 0.75;    // a line is bar when this share of the samples says so
        private const double MinBar = 0.01;    // bars thinner than 1 % of the side are ignored (encoder edge noise)

        /// <summary>{found, reason?, srcW, srcH, rect:{x,y,w,h} (0..1 of the source), px:{x,y,w,h}, bars:{top,bottom,left,right}, samples,
        /// partial?:{rect, px, bars, samples} (bars that only part of the samples show)}.
        /// t0/t1 limit the sampled part of the source (seconds; default the whole file).</summary>
        public static async Task<JObject> DetectAsync(string path, double t0 = 0, double t1 = 0, CancellationToken ct = default)
        {
            var info = await EditorMedia.ProbeAsync(path);
            int W = (int?)info["width"] ?? 0, H = (int?)info["height"] ?? 0;
            string kind = (string?)info["kind"] ?? "";
            if (W < 16 || H < 16 || kind == "audio") throw new ArgumentException("no picture in that file");
            double dur = (double?)info["duration"] ?? 0;
            if (t1 <= t0 || t1 > dur) { t0 = Math.Max(0, Math.Min(t0, dur)); t1 = dur; }
            var times = new List<double>();
            if (kind == "image" || t1 - t0 < 0.2) times.Add(0);
            else
            {
                int n = Math.Clamp((int)Math.Round((t1 - t0) / 5), MinSamples, MaxSamples);   // about one every 5 s
                for (int i = 0; i < n; i++) times.Add(t0 + (t1 - t0) * (0.04 + 0.92 * (i + 0.5) / n));
            }

            var frames = new List<byte[]>();
            using var gate = new SemaphoreSlim(3);
            var tasks = times.Select(async t =>
            {
                await gate.WaitAsync(ct);
                try { return await FrameAsync(path, t, W, H, kind == "image", ct); }
                finally { gate.Release(); }
            }).ToList();
            foreach (var task in tasks) { var f = await task; if (f != null) frames.Add(f); }
            var res = new JObject { ["srcW"] = W, ["srcH"] = H, ["samples"] = frames.Count };
            if (frames.Count == 0) { res["found"] = false; res["reason"] = "could not read frames from the file"; return res; }
            // the black level: the darkest level that 0.2 % of the pixels reach (stray darker pixels do not count)
            var hist = new long[256]; long total = 0;
            foreach (var f in frames) { for (int i = 0; i < f.Length; i += 7) hist[f[i]]++; total += (f.Length + 6) / 7; }
            int black = 0; long acc = 0;
            for (; black < 255; black++) { acc += hist[black]; if (acc >= total * 0.002) break; }
            int lit = Math.Min(250, black + Lift);
            res["black"] = black;
            // frames that are black all over (a fade, a loading screen) say nothing about bars: leave them out
            frames = frames.Where(f => Analyze(new List<byte[]> { f }, W, H, lit, 1) != null).ToList();
            int got = frames.Count;
            res["samples"] = got;
            if (got == 0) { res["found"] = false; res["reason"] = "the picture is (nearly) black in every sample"; return res; }
            var main = Analyze(frames, W, H, lit, Math.Max(1, (int)Math.Ceiling(got * Quorum)));
            if (main == null) { res["found"] = false; res["reason"] = "the picture is (nearly) black in most samples"; return res; }
            Put(res, main.Value, W, H);
            res["found"] = main.Value.Any;
            if (main.Value.Any) return res;
            res["reason"] = "no black bars";
            // bars in only part of the clip (split-screen parts, a full-frame menu): say so, with the bars of that part
            if (got >= 3)
            {
                var part = Analyze(frames, W, H, lit, 2);
                if (part != null && part.Value.Any)
                {
                    int agree = frames.Count(f => { var one = Analyze(new List<byte[]> { f }, W, H, lit, 1); return one != null && one.Value.Near(part.Value); });
                    if (agree >= 2)
                    {
                        var pj = new JObject { ["samples"] = agree }; Put(pj, part.Value, W, H);
                        res["partial"] = pj;
                        res["reason"] = "black bars in only part of the clip (" + agree + " of " + got + " samples)";
                    }
                }
            }
            return res;
        }

        private readonly struct Bars
        {
            public readonly int T, B, L, Rt;
            public Bars(int t, int b, int l, int r) { T = t; B = b; L = l; Rt = r; }
            public bool Any => T + B + L + Rt > 0;
            public bool Near(Bars o) => Math.Abs(T - o.T) <= 6 && Math.Abs(B - o.B) <= 6 && Math.Abs(L - o.L) <= 6 && Math.Abs(Rt - o.Rt) <= 6;
        }
        private static void Put(JObject res, Bars b, int W, int H)
        {
            int x0 = b.L, y0 = b.T, w = W - b.L - b.Rt, h = H - b.T - b.B;
            res["bars"] = new JObject { ["top"] = b.T, ["bottom"] = b.B, ["left"] = b.L, ["right"] = b.Rt };
            res["px"] = new JObject { ["x"] = x0, ["y"] = y0, ["w"] = w, ["h"] = h };
            res["rect"] = new JObject { ["x"] = R((double)x0 / W), ["y"] = R((double)y0 / H), ["w"] = R((double)w / W), ["h"] = R((double)h / H) };
        }
        /// <summary>The bars that at least quorum of the frames agree on (null: no picture left).</summary>
        private static Bars? Analyze(List<byte[]> frames, int W, int H, int lit, int quorum)
        {
            // rows
            var rowVotes = new int[H];
            foreach (var px in frames)
                for (int y = 0; y < H; y++)
                {
                    int n = 0, o = y * W;
                    for (int x = 0; x < W; x++) if (px[o + x] > lit) n++;
                    if (n < W * Overlay) rowVotes[y]++;
                }
            int top = 0; while (top < H && rowVotes[top] >= quorum) top++;
            int bottom = H - 1; while (bottom > top && rowVotes[bottom] >= quorum) bottom--;
            // columns, over the picture rows only (the bars above / below would make every column look dark)
            var colVotes = new int[W]; int rows = Math.Max(1, bottom - top + 1);
            foreach (var px in frames)
            {
                var cnt = new int[W];
                for (int y = top; y <= bottom; y++) { int o = y * W; for (int x = 0; x < W; x++) if (px[o + x] > lit) cnt[x]++; }
                for (int x = 0; x < W; x++) if (cnt[x] < rows * Overlay) colVotes[x]++;
            }
            int left = 0; while (left < W && colVotes[left] >= quorum) left++;
            int right = W - 1; while (right > left && colVotes[right] >= quorum) right--;
            if (bottom - top < H * 0.2 || right - left < W * 0.2) return null;
            int bt = top, bb = H - 1 - bottom, bl = left, br = W - 1 - right;
            if (bt < H * MinBar) bt = 0; if (bb < H * MinBar) bb = 0;
            if (bl < W * MinBar) bl = 0; if (br < W * MinBar) br = 0;
            // even pixel edges (what encoders and crops like)
            bt += bt & 1; bb += bb & 1; bl += bl & 1; br += br & 1;
            return new Bars(bt, bb, bl, br);
        }
        private static double R(double v) => Math.Round(v, 6);

        /// <summary>One frame at t as W*H luma bytes (null when it could not be read).</summary>
        private static async Task<byte[]?> FrameAsync(string path, double t, int W, int H, bool still, CancellationToken ct)
        {
            if (!await ClipFfmpeg.EnsureAsync()) throw new InvalidOperationException("FFmpeg is not available");
            string ff = Av1Transcoder.FfmpegPath!;
            string seek = still ? "" : "-ss " + t.ToString("0.###", Inv) + " ";
            var psi = new ProcessStartInfo(ff, "-nostdin -hide_banner -loglevel error " + seek + "-i \"" + path + "\" -frames:v 1 -vf scale=" + W + ":" + H + ",format=gray -f rawvideo -pix_fmt gray pipe:1")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            if (p == null) return null;
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            var err = p.StandardError.ReadToEndAsync();
            var buf = new byte[W * H]; int n = 0;
            var s = p.StandardOutput.BaseStream;
            try
            {
                while (n < buf.Length) { int k = await s.ReadAsync(buf, n, buf.Length - n, ct); if (k <= 0) break; n += k; }
                await p.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
            await err;
            return n == buf.Length ? buf : null;
        }
    }
}
