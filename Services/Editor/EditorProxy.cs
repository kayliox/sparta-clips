// Editing proxies: small, quick-to-seek H.264 copies of big clips for the editor preview, cached with a size cap.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SpartaClips
{
    /// <summary>A proxy is ~960 px wide, at most 60 fps, keyframe every 10 frames and no B-frames (any frame decodes
    /// fast, so scrubbing stays smooth), with the clip's own sound. Cached in %LOCALAPPDATA%\SpartaClips\proxies,
    /// keyed by the source's path + size + change time (an edited source gets a new proxy); the oldest-used proxies
    /// are removed when the cache is over <see cref="MaxCacheBytes"/>.</summary>
    internal static class EditorProxy
    {
        public const int Width = 960;
        public static long MaxCacheBytes = 8L << 30;
        /// <summary>Cache folder (settable for tests).</summary>
        public static string CacheDir = Path.Combine(EditorHost.LocalDataDir, "proxies");

        private static readonly Dictionary<string, Task<string?>> _building = new Dictionary<string, Task<string?>>(StringComparer.Ordinal);
        private static readonly object _gate = new object();

        /// <summary>The proxy file for the source, building it first when needed (progress 0..1). The same source asked
        /// twice while building shares one build. Null when the source cannot be read or ffmpeg failed. Cancelling
        /// stops a build only when no other caller still waits for it.</summary>
        public static Task<string?> EnsureProxyAsync(string sourcePath, IProgress<double>? progress, CancellationToken ct)
        {
            string key;
            try { key = Key(sourcePath); }
            catch (Exception ex) { EditorHost.Log("[proxy] source unreadable: " + ex.Message); return Task.FromResult<string?>(null); }
            string dst = Path.Combine(CacheDir, key + ".mp4");
            if (File.Exists(dst))
            {
                Touch(dst);
                progress?.Report(1);
                return Task.FromResult<string?>(dst);
            }
            Task<string?>? build;
            Shared? sh;
            lock (_gate)
            {
                // a build every caller has walked away from is cancelled: start a fresh one
                if (!_building.TryGetValue(key, out build) || !_shared.TryGetValue(key, out sh) || sh.Cts.IsCancellationRequested)
                {
                    var mine = new Shared();
                    sh = mine;
                    _shared[key] = mine;
                    build = Task.Run(() => BuildAsync(sourcePath, dst, key, mine));
                    _building[key] = build;
                    var t = build;
                    _ = t.ContinueWith(_ =>
                    {
                        lock (_gate)
                            if (_building.TryGetValue(key, out var cur) && cur == t) { _building.Remove(key); _shared.Remove(key); }
                    }, TaskScheduler.Default);
                }
                sh.Join(progress);
            }
            return WaitAsync(build, sh, progress, ct);
        }

        /// <summary>The cached proxy for the source, or null (never builds).</summary>
        public static string? CachedProxy(string sourcePath)
        {
            try { string p = Path.Combine(CacheDir, Key(sourcePath) + ".mp4"); return File.Exists(p) ? p : null; }
            catch { return null; }
        }

        /// <summary>Removes the least recently used proxies until the cache fits <see cref="MaxCacheBytes"/>. Proxies
        /// being built are kept.</summary>
        public static void Trim(string? keep = null)
        {
            try
            {
                if (!Directory.Exists(CacheDir)) return;
                HashSet<string> busy;
                lock (_gate) busy = new HashSet<string>(_building.Keys, StringComparer.Ordinal);
                var files = new DirectoryInfo(CacheDir).GetFiles("*.mp4").OrderBy(f => f.LastAccessTimeUtc).ToList();
                long total = files.Sum(f => f.Length);
                foreach (var f in files)
                {
                    if (total <= MaxCacheBytes) break;
                    string k = Path.GetFileNameWithoutExtension(f.Name);
                    if (busy.Contains(k) || string.Equals(f.FullName, keep, StringComparison.OrdinalIgnoreCase)) continue;
                    long len = f.Length;   // read first: a deleted FileInfo has no length
                    try { f.Delete(); total -= len; EditorHost.Log("[proxy] cache full, removed " + f.Name); } catch { }
                }
                // half-written leftovers of a crash
                foreach (var t in Directory.GetFiles(CacheDir, "*.building-*"))
                    if (File.GetLastWriteTimeUtc(t) < DateTime.UtcNow.AddHours(-1)) try { File.Delete(t); } catch { }
            }
            catch { }
        }

        // ───────────────────────────── internals ─────────────────────────────

        /// <summary>Callers waiting on one build: progress fans out to all, the build is cancelled when all left.</summary>
        private sealed class Shared
        {
            public readonly CancellationTokenSource Cts = new CancellationTokenSource();
            public readonly List<IProgress<double>> Listeners = new List<IProgress<double>>();
            public int Waiting;
            public void Join(IProgress<double>? p)
            {
                Waiting++;
                if (p != null) Listeners.Add(p);
            }
            public void Report(double v) { IProgress<double>[] l; lock (_gate) l = Listeners.ToArray(); foreach (var p in l) p.Report(v); }
        }
        private static readonly Dictionary<string, Shared> _shared = new Dictionary<string, Shared>(StringComparer.Ordinal);

        private static async Task<string?> WaitAsync(Task<string?> build, Shared? sh, IProgress<double>? progress, CancellationToken ct)
        {
            if (!ct.CanBeCanceled) return await build.ConfigureAwait(false);
            var left = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(() => left.TrySetResult(true)))
            {
                var done = await Task.WhenAny(build, left.Task).ConfigureAwait(false);
                if (done == build) return await build.ConfigureAwait(false);
            }
            if (sh != null)
                lock (_gate)
                {
                    if (progress != null) sh.Listeners.Remove(progress);
                    if (--sh.Waiting <= 0) sh.Cts.Cancel();
                }
            return null;
        }

        private static string Key(string src)
        {
            var fi = new FileInfo(src);
            if (!fi.Exists) throw new FileNotFoundException("not found", src);
            string id = fi.FullName.ToLowerInvariant() + "|" + fi.Length.ToString(CultureInfo.InvariantCulture) + "|" + fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))).Substring(0, 24).ToLowerInvariant();
        }

        private static void Touch(string path)
        {
            // NTFS does not keep access times by default: the LRU order is our own stamp
            try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch { }
        }

        private static async Task<string?> BuildAsync(string src, string dst, string key, Shared sh)
        {
            var ct = sh.Cts.Token;
            try
            {
                string? ff = await EditorHost.EnsureFfmpeg(null, ct).ConfigureAwait(false);
                if (ff == null) { EditorHost.Log("[proxy] no ffmpeg"); return null; }
                Directory.CreateDirectory(CacheDir);
                var (dur, fps, hasAudio) = Probe(ff, src);
                // first try: decode + encode on the graphics card (when allowed); then all on the CPU
                bool gpuOk = !EditorHost.GpuSafe();
                string? gpuEnc = gpuOk ? new[] { "h264_amf", "h264_nvenc", "h264_qsv" }.FirstOrDefault(e => EditorHost.EncoderWorks(e)) : null;
                var tries = new List<(string enc, bool hw)>();
                if (gpuOk) tries.Add((gpuEnc ?? "libx264", true));
                tries.Add(("libx264", false));
                foreach (var (enc, hw) in tries)
                {
                    ct.ThrowIfCancellationRequested();
                    string tmp = dst + ".building-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    var sw = Stopwatch.StartNew();
                    bool ok = await RunAsync(ff, Args(src, tmp, enc, hw, fps, hasAudio), dur, sh, ct).ConfigureAwait(false);
                    if (ok && File.Exists(tmp) && new FileInfo(tmp).Length > 0)
                    {
                        File.Move(tmp, dst, true);
                        Touch(dst);
                        EditorHost.Log($"[proxy] built {Path.GetFileName(src)} with {enc}{(hw ? " (GPU decode)" : "")} in {sw.Elapsed.TotalSeconds:0.0} s ({new FileInfo(dst).Length / 1048576.0:0.0} MB)");
                        sh.Report(1);
                        Trim(dst);
                        return dst;
                    }
                    try { File.Delete(tmp); } catch { }
                    if (ct.IsCancellationRequested) return null;
                    EditorHost.Log($"[proxy] {enc}{(hw ? " + GPU decode" : "")} failed for {Path.GetFileName(src)}" + (hw ? ", trying the CPU" : ""));
                }
                return null;
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex) { EditorHost.Log("[proxy] failed: " + ex.Message); return null; }
        }

        private static string Args(string src, string tmp, string enc, bool hwDecode, double fps, bool hasAudio)
        {
            var vf = new List<string> { $"scale='min({Width},iw)':-2:flags=bicubic" };
            if (fps > 60.5) vf.Add("fps=60");
            vf.Add("format=yuv420p");
            string v = enc switch
            {
                "h264_amf"   => "-c:v h264_amf -usage transcoding -quality speed -rc cqp -qp_i 24 -qp_p 26 -bf 0",
                "h264_nvenc" => "-c:v h264_nvenc -preset p2 -rc vbr -cq 26 -b:v 0 -bf 0",
                "h264_qsv"   => "-c:v h264_qsv -preset veryfast -global_quality 26 -bf 0",
                _            => "-c:v libx264 -preset veryfast -tune fastdecode -crf 24 -bf 0",
            };
            string a = hasAudio ? "-map 0:a:0? -c:a aac -b:a 128k -ac 2 -ar 48000" : "-an";
            string hw = hwDecode ? EditorRender.HwDecodeArgs + " " : "";
            return $"-hide_banner -nostdin -y {hw}-i \"{src}\" -map 0:v:0 -vf {string.Join(",", vf)} {v} -g 10 -keyint_min 10 {a} -sn -dn -movflags +faststart -f mp4 \"{tmp}\"";
        }

        private static (double dur, double fps, bool audio) Probe(string ff, string src)
        {
            string probe = EditorHost.ProbeNextTo(ff);
            var psi = new ProcessStartInfo(probe, $"-v error -show_entries format=duration:stream=codec_type,avg_frame_rate,r_frame_rate -of compact \"{src}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("ffprobe did not start");
            string so = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            double dur = 0, fps = 0; bool audio = false;
            foreach (var line in so.Split('\n'))
            {
                if (line.Contains("codec_type=audio")) audio = true;
                if (line.Contains("codec_type=video") && fps <= 0)
                    foreach (var key in new[] { "avg_frame_rate=", "r_frame_rate=" })
                    {
                        int i = line.IndexOf(key, StringComparison.Ordinal);
                        if (i < 0) continue;
                        string r = line.Substring(i + key.Length).Split('|')[0].Trim();
                        var parts = r.Split('/');
                        if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) &&
                            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 && n > 0) { fps = n / d; break; }
                    }
                int j = line.IndexOf("duration=", StringComparison.Ordinal);
                if (line.StartsWith("format", StringComparison.Ordinal) && j >= 0)
                    double.TryParse(line.Substring(j + 9).Split('|')[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out dur);
            }
            if (!so.Contains("codec_type=video")) throw new InvalidDataException("no video stream in " + src);
            return (dur, fps, audio);
        }

        private static async Task<bool> RunAsync(string ff, string args, double dur, Shared sh, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(ff, "-progress pipe:1 -nostats -loglevel error " + args)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            if (p == null) return false;
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }   // the user may be playing
            using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
            var err = p.StandardError.ReadToEndAsync();
            string? line;
            while ((line = await p.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if (dur > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) && us >= 0)
                    sh.Report(Math.Clamp(us / 1e6 / dur, 0, 0.99));
            }
            await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            string e = await err.ConfigureAwait(false);
            if (p.ExitCode != 0 && !ct.IsCancellationRequested)
                EditorHost.Log("[proxy] ffmpeg exit " + p.ExitCode + ": " + (e.Length > 300 ? e.Substring(e.Length - 300) : e).Trim());
            return p.ExitCode == 0 && !ct.IsCancellationRequested;
        }
    }
}
