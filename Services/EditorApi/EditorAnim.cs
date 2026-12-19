// Animated GIF / WebP pictures: their frames as PNGs (with transparency) and how long each one shows, made once per
// file and cached by path + size + mtime under %LOCALAPPDATA%\SpartaClips\anim. The export plays them as a picture
// sequence (seq) that loops over the item's length (EditorEngineProject). The preview decodes the same file itself
// (web/editor-preview.js, ImageDecoder) with the same timing rule.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static class EditorAnim
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        public const int MaxFrames = 1000;
        /// <summary>Frames shorter than this play for 0.1 s (what browsers do with a 0 / 1 cs GIF delay).</summary>
        public const double MinDelay = 0.011, DefaultDelay = 0.1;

        public sealed class Frames
        {
            public List<string> Paths = new List<string>();
            public List<double> Durs = new List<double>();
            public double Total => Durs.Sum();
        }

        private static string CacheRoot => Path.Combine(EditorHost.LocalDataDir, "anim");
        private static readonly ConcurrentDictionary<string, Lazy<Frames?>> Mem = new ConcurrentDictionary<string, Lazy<Frames?>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Only these can move.</summary>
        public static bool MaybeAnimated(string? path)
        {
            string ext = Path.GetExtension(path ?? "").ToLowerInvariant();
            return ext == ".gif" || ext == ".webp";
        }

        /// <summary>The frames of an animated picture; null for a still one (or a file that cannot be read).</summary>
        public static Frames? Get(string path)
        {
            if (!MaybeAnimated(path)) return null;
            FileInfo fi;
            try { fi = new FileInfo(path); if (!fi.Exists) return null; } catch { return null; }
            string key = fi.FullName + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
            if (!Mem.ContainsKey(key) && !File.Exists(Av1Transcoder.FfmpegPath ?? "")) return null;   // no FFmpeg yet: try again next time
            var lazy = Mem.GetOrAdd(key, k => new Lazy<Frames?>(() => Load(fi, k)));
            try { return lazy.Value; } catch { return null; }
        }

        /// <summary>Makes the frames in the background (when the picture is added), so an export does not wait for them.</summary>
        public static Task PrepareAsync(string path) => MaybeAnimated(path) ? Task.Run(() => Get(path)) : Task.CompletedTask;

        /// <summary>The picture sequence of an item: the frames over and over until dur (item-local times).</summary>
        public static JArray Seq(Frames f, double dur, int maxEntries = 20000)
        {
            var seq = new JArray();
            double total = f.Total;
            if (total <= 0 || f.Paths.Count == 0) return seq;
            double t = 0;
            for (int loop = 0; t < dur - 1e-9 && seq.Count < maxEntries; loop++)
                for (int i = 0; i < f.Paths.Count && t < dur - 1e-9 && seq.Count < maxEntries; i++)
                {
                    seq.Add(new JObject { ["t"] = Math.Round(t, 6), ["src"] = f.Paths[i] });
                    t += f.Durs[i];
                }
            return seq;
        }

        private static Frames? Load(FileInfo fi, string key)
        {
            string hash;
            using (var sha = SHA1.Create()) hash = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(key.ToLowerInvariant()))).Substring(0, 20).ToLowerInvariant();
            string dir = Path.Combine(CacheRoot, hash), index = Path.Combine(dir, "index.json");
            try
            {
                if (File.Exists(index))
                {
                    var jo = JObject.Parse(File.ReadAllText(index));
                    try { File.SetLastWriteTimeUtc(index, DateTime.UtcNow); } catch { }
                    return FromIndex(dir, jo);
                }
            }
            catch { }

            string? ff = Av1Transcoder.FfmpegPath;
            if (string.IsNullOrEmpty(ff) || !File.Exists(ff)) return null;
            string probe = Path.Combine(Path.GetDirectoryName(ff)!, "ffprobe.exe");

            // the frames' times: GIF / WebP keep a delay per frame
            var lines = Run(probe, "-v error -select_streams v:0 -show_entries frame=pts_time,duration_time -of csv=p=0 \"" + fi.FullName + "\"", 60000);
            var pts = new List<double>(); var durs = new List<double>();
            foreach (var ln in (lines ?? "").Split('\n'))
            {
                var p = ln.Trim().Split(',');
                if (p.Length < 1 || p[0].Length == 0) continue;
                double.TryParse(p[0], NumberStyles.Float, Inv, out double a);
                double d = p.Length > 1 && double.TryParse(p[1], NumberStyles.Float, Inv, out double b) ? b : 0;
                pts.Add(a); durs.Add(d);
                if (pts.Count >= MaxFrames) break;
            }
            Prune();
            Directory.CreateDirectory(CacheRoot);
            if (pts.Count < 2)
            {
                WriteIndex(dir, index, new JObject { ["frames"] = 0, ["src"] = fi.FullName });
                return null;
            }
            var delay = new List<double>();
            for (int i = 0; i < pts.Count; i++)
            {
                double d = i + 1 < pts.Count ? pts[i + 1] - pts[i] : durs[i];
                if (!(d > 0) && durs[i] > 0) d = durs[i];
                if (!(d >= MinDelay)) d = DefaultDelay;
                delay.Add(Math.Round(d, 6));
            }

            // the frames themselves, as PNGs with their transparency, into a temp folder first (no half-made cache)
            string tmp = dir + ".tmp" + Guid.NewGuid().ToString("N").Substring(0, 6);
            Directory.CreateDirectory(tmp);
            try
            {
                Run(ff, "-nostdin -hide_banner -loglevel error -i \"" + fi.FullName + "\" -map 0:v:0 -fps_mode passthrough -frames:v " + delay.Count
                        + " -pix_fmt rgba -start_number 0 \"" + Path.Combine(tmp, "f_%05d.png") + "\"", 300000);
                int got = 0; while (got < delay.Count && File.Exists(Path.Combine(tmp, "f_" + got.ToString("00000", Inv) + ".png"))) got++;
                if (got < 2) { TryDelete(tmp); WriteIndex(dir, index, new JObject { ["frames"] = 0, ["src"] = fi.FullName }); return null; }
                delay = delay.Take(got).ToList();
                if (Directory.Exists(dir)) TryDelete(dir);
                Directory.Move(tmp, dir);
            }
            catch { TryDelete(tmp); return null; }
            var idx = new JObject { ["frames"] = delay.Count, ["durs"] = new JArray(delay), ["src"] = fi.FullName };
            WriteIndex(dir, index, idx);
            return FromIndex(dir, idx);
        }

        private static Frames? FromIndex(string dir, JObject jo)
        {
            int n = (int?)jo["frames"] ?? 0;
            if (n < 2 || jo["durs"] is not JArray d || d.Count < n) return null;
            var f = new Frames();
            for (int i = 0; i < n; i++)
            {
                string p = Path.Combine(dir, "f_" + i.ToString("00000", Inv) + ".png");
                if (!File.Exists(p)) return null;
                f.Paths.Add(p); f.Durs.Add(Math.Max(MinDelay, (double?)d[i] ?? DefaultDelay));
            }
            return f;
        }

        private static void WriteIndex(string dir, string index, JObject jo)
        {
            try { Directory.CreateDirectory(dir); File.WriteAllText(index + ".tmp", jo.ToString()); File.Move(index + ".tmp", index, true); } catch { }
        }

        /// <summary>Cached frames nobody used for 30 days go.</summary>
        private static void Prune()
        {
            try
            {
                if (!Directory.Exists(CacheRoot)) return;
                foreach (var d in Directory.GetDirectories(CacheRoot))
                {
                    string ix = Path.Combine(d, "index.json");
                    DateTime t = File.Exists(ix) ? File.GetLastWriteTimeUtc(ix) : Directory.GetLastWriteTimeUtc(d);
                    if (t < DateTime.UtcNow.AddDays(-30)) TryDelete(d);
                }
            }
            catch { }
        }
        private static void TryDelete(string dir) { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }

        private static string? Run(string exe, string args, int timeoutMs)
        {
            var psi = new ProcessStartInfo(exe, args)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
            using var p = Process.Start(psi);
            if (p == null) return null;
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return null; }
            p.WaitForExit();
            return o.Result;
        }
    }
}
