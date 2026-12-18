// Editor render jobs: a queue of exports (PC video + optional phone version, any container / codec / size / fps) that
// runs one job at a time at BelowNormal priority and keeps going with the editor window closed; plus the quick renders
// the editor and the control API need (a still frame, a short preview clip). Renders go through EditorRender.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static class EditorJobs
    {
        /// <summary>Job list changes (JSON array) → the open window (window.onEditorJobs).</summary>
        public static Action<string>? Sink;
        /// <summary>Progress of the running export for the header job pill ({state: start|progress|done|fail|cancelled}).</summary>
        public static Action<object>? PillSink;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public sealed class Job
        {
            public string Id = "";
            public string Kind = "export";      // export | share
            public string Label = "";
            public string State = "queued";     // queued | running | done | failed | cancelled
            public double Progress;
            public string? Error;
            public List<string> Outputs = new List<string>();
            public JObject Opts = new JObject();
            public JObject Project = new JObject();   // snapshot of the project when queued (later edits don't change it)
            public long Created = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            public long Finished;
            public string Encoder = "";
            public readonly CancellationTokenSource Cts = new CancellationTokenSource();
            public JObject ToJson() => new JObject
            {
                ["id"] = Id, ["kind"] = Kind, ["label"] = Label, ["state"] = State, ["progress"] = Math.Round(Progress, 4),
                ["error"] = Error, ["outputs"] = new JArray(Outputs), ["created"] = Created, ["finished"] = Finished,
                ["encoder"] = Encoder, ["opts"] = Opts.DeepClone(),
            };
        }

        private static readonly object Gate = new object();
        private static readonly List<Job> _jobs = new List<Job>();
        private static bool _running;
        private static int _seq;

        public static JArray ListJson() { lock (Gate) return new JArray(_jobs.Select(j => j.ToJson())); }
        public static Job? Get(string id) { lock (Gate) return _jobs.FirstOrDefault(j => j.Id == id); }

        /// <summary>Queue an export of the CURRENT project. opts: {path?, container, codec, height, fps, phone, phonePath?,
        /// toLibrary?}. Returns the job (its id answers job_status / cancel).</summary>
        public static Job Enqueue(JObject opts, string kind = "export")
        {
            var proj = (JObject)EditorProjectStore.Current.DeepClone();
            if (EditorProjectStore.Duration(proj) <= 0) throw new InvalidOperationException("the project is empty");
            var job = new Job
            {
                Id = "job" + Interlocked.Increment(ref _seq).ToString(Inv),
                Kind = kind,
                Opts = (JObject)opts.DeepClone(),
                Project = proj,
            };
            string cont = Container((string?)opts["container"]);
            string codec = IsHevc((string?)opts["codec"]) ? "HEVC" : "H.264";
            bool phone = (bool?)opts["phone"] == true;
            job.Label = kind == "share" ? "Preparing to share" : "Export " + cont.ToUpperInvariant() + " " + codec + (phone ? " + phone" : "");
            // resolve the output paths now, so job_status can tell the caller where the files will be
            string main = ResolveOutPath(proj, opts, cont);
            job.Opts["path"] = main;
            if (phone) job.Opts["phonePath"] = (string?)opts["phonePath"] is string pp && pp.Length > 0 ? WithExt(pp, cont) : PhonePath(main);
            lock (Gate) { _jobs.Add(job); TrimHistoryLocked(); }
            Publish();
            Pump();
            return job;
        }

        public static bool Cancel(string? id)
        {
            Job? j;
            lock (Gate) j = id == null ? _jobs.FirstOrDefault(x => x.State == "running") : _jobs.FirstOrDefault(x => x.Id == id);
            if (j == null || (j.State != "running" && j.State != "queued")) return false;
            try { j.Cts.Cancel(); } catch { }
            if (j.State == "queued") { j.State = "cancelled"; j.Finished = DateTimeOffset.Now.ToUnixTimeMilliseconds(); Publish(); }
            return true;
        }
        /// <summary>The running editor export (for the shared job pill's Cancel).</summary>
        public static bool CancelRunning() => Cancel(null);
        public static bool AnyRunning { get { lock (Gate) return _jobs.Any(j => j.State == "running"); } }

        public static void ClearFinished()
        {
            lock (Gate) _jobs.RemoveAll(j => j.State is "done" or "failed" or "cancelled");
            Publish();
        }

        private static void TrimHistoryLocked()
        {
            var old = _jobs.Where(j => j.State is "done" or "failed" or "cancelled").OrderBy(j => j.Created).ToList();
            while (old.Count > 30) { _jobs.Remove(old[0]); old.RemoveAt(0); }
        }

        private static void Publish()
        {
            var s = Sink; if (s == null) return;
            try { s(ListJson().ToString(Formatting.None)); } catch { }
        }

        private static void Pump()
        {
            lock (Gate) { if (_running) return; _running = true; }
            Task.Run(async () =>
            {
                while (true)
                {
                    Job? next;
                    lock (Gate)
                    {
                        next = _jobs.FirstOrDefault(j => j.State == "queued");
                        if (next == null) { _running = false; return; }
                        next.State = "running";
                    }
                    Publish();
                    try { await RunExport(next); }
                    catch (Exception ex) { next.State = "failed"; next.Error = ex.Message; DiagLog.Line("EDITOR", "export crashed: " + ex); }
                    next.Finished = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                    Publish();
                }
            });
        }

        // ───────────────────────────── export ─────────────────────────────

        private static async Task RunExport(Job job)
        {
            var o = job.Opts;
            string cont = Container((string?)o["container"]);
            bool hevc = IsHevc((string?)o["codec"]);
            bool phone = (bool?)o["phone"] == true;
            int height = (int)D(o["height"], 0);
            double fps = D(o["fps"], 0);
            var variants = new List<(string name, string path)> { ("main", (string)o["path"]!) };
            if (phone) variants.Add(("phone", (string)o["phonePath"]!));
            if (phone) { var c = new EditorProjectStore.OpCtx(job.Project); EditorOps.EnsurePhoneVariant(c); }

            // "Exporting…" also tells the shared pill to word its cancel / fail messages as an export
            PillSink?.Invoke(new { state = "start", label = job.Kind == "share" ? "Exporting for Discord" : "Exporting project" + (phone ? " + phone" : "") });
            if (!await ClipFfmpeg.EnsureAsync()) { Fail(job, "FFmpeg is not available"); return; }
            string ff = Av1Transcoder.FfmpegPath ?? throw new InvalidOperationException("FFmpeg is not available");
            EditorRender.Log ??= m => DiagLog.Line("EDITOR", m);

            for (int vi = 0; vi < variants.Count; vi++)
            {
                var (variant, outPath) = variants[vi];
                if (job.Cts.IsCancellationRequested) break;
                int h = height;
                if (variant == "phone") h = (int)D(o["phoneHeight"], 0);   // phone: the variant canvas (1080x1920) unless asked
                var eo = new EditorEngineProject.Options { Variant = variant, Height = h, Fps = fps };
                string json = await Task.Run(() => EditorEngineProject.Build(job.Project, eo).ToString(Formatting.None));
                string target = cont == "mp4" ? outPath : Path.Combine(Path.GetDirectoryName(outPath) ?? ".", Path.GetFileNameWithoutExtension(outPath) + ".render-" + job.Id + ".mp4");
                int idx = vi;
                var prog = new Progress<double>(p =>
                {
                    job.Progress = (idx + p * (cont == "mp4" ? 1 : 0.97)) / variants.Count;
                    PillSink?.Invoke(new { state = "progress", p = Math.Round(job.Progress, 3) });
                    PublishThrottled();
                });
                bool ok = false;
                foreach (bool gpu in GpuAttempts())
                {
                    string venc = VideoEncoderArgs(hevc, gpu, out string encName);
                    job.Encoder = encName;
                    DiagLog.Line("EDITOR", $"export {job.Id} {variant} -> {outPath} [{encName}]");
                    ok = await EditorRender.RenderAsync(ff, json, target, venc, prog, job.Cts.Token);
                    if (ok || job.Cts.IsCancellationRequested) break;
                    if (gpu) DiagLog.Line("EDITOR", "GPU encoder failed, retrying on the CPU");
                }
                if (ok && cont != "mp4")
                {
                    ok = await Remux(ff, target, outPath, job.Cts.Token);
                    TryDelete(target);
                }
                if (!ok)
                {
                    if (job.Cts.IsCancellationRequested) break;
                    Fail(job, "the render failed (see the log)");
                    return;
                }
                job.Outputs.Add(outPath);
            }
            if (job.Cts.IsCancellationRequested)
            {
                foreach (var p in job.Outputs) TryDelete(p);   // a cancelled export leaves nothing half-done behind
                job.Outputs.Clear();
                job.State = "cancelled";
                PillSink?.Invoke(new { state = "cancelled" });
                return;
            }
            job.Progress = 1; job.State = "done";
            PillSink?.Invoke(new { state = "done", path = job.Outputs.FirstOrDefault() ?? "" });
        }

        private static void Fail(Job job, string why)
        {
            job.State = "failed"; job.Error = why;
            PillSink?.Invoke(new { state = "fail" });
        }

        private static long _lastPub;
        private static void PublishThrottled()
        {
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastPub) < 250) return;
            Interlocked.Exchange(ref _lastPub, now);
            Publish();
        }

        private static IEnumerable<bool> GpuAttempts()
        {
            if (!GpuSafeMode.Active) yield return true;
            yield return false;
        }

        /// <summary>Encoder snippet for EditorRender: the graphics card's encoder (AMF / NVENC / QSV) when it works and
        /// GPU-safe mode is off, else x264 / x265.</summary>
        public static string VideoEncoderArgs(bool hevc, bool allowGpu, out string name)
        {
            string hw = "";
            if (allowGpu && !GpuSafeMode.Active)
                foreach (var e in hevc ? new[] { "hevc_amf", "hevc_nvenc", "hevc_qsv" } : new[] { "h264_amf", "h264_nvenc", "h264_qsv" })
                    if (Av1Transcoder.EncoderWorks(e)) { hw = e; break; }
            name = hw.Length > 0 ? hw : hevc ? "libx265" : "libx264";
            string args = name switch
            {
                "hevc_amf" => "-c:v hevc_amf -usage transcoding -quality quality -rc cqp -qp_i 20 -qp_p 22",
                "hevc_nvenc" => "-c:v hevc_nvenc -preset p5 -rc vbr -cq 22 -b:v 0",
                "hevc_qsv" => "-c:v hevc_qsv -preset medium -global_quality 22",
                "h264_amf" => "-c:v h264_amf -usage transcoding -quality quality -rc cqp -qp_i 18 -qp_p 20",
                "h264_nvenc" => "-c:v h264_nvenc -preset p5 -rc vbr -cq 19 -b:v 0",
                "h264_qsv" => "-c:v h264_qsv -preset medium -global_quality 20",
                "libx265" => "-c:v libx265 -preset faster -crf 22 -x265-params log-level=error",
                _ => "-c:v libx264 -preset veryfast -crf 18",
            };
            if (hevc) args += " -tag:v hvc1";
            return args;
        }

        private static async Task<bool> Remux(string ff, string src, string dst, CancellationToken ct)
        {
            string tmp = dst + ".remux-" + Guid.NewGuid().ToString("N").Substring(0, 6) + Path.GetExtension(dst);
            string fmt = Path.GetExtension(dst).ToLowerInvariant() == ".mkv" ? "matroska" : "mov";
            bool ok = await RunFfmpeg(ff, $"-hide_banner -nostdin -y -loglevel error -i \"{src}\" -map 0 -c copy {(fmt == "mov" ? "-movflags +faststart " : "")}-f {fmt} \"{tmp}\"", ct);
            if (ok && File.Exists(tmp) && new FileInfo(tmp).Length > 0) { File.Move(tmp, dst, true); return true; }
            TryDelete(tmp);
            return false;
        }

        public static string Container(string? c) { c = (c ?? "").Trim().ToLowerInvariant().TrimStart('.'); return c == "mov" || c == "mkv" ? c : "mp4"; }
        public static bool IsHevc(string? c) { c = (c ?? "").ToLowerInvariant(); return c == "hevc" || c == "h265"; }
        private static string WithExt(string p, string cont) => Path.ChangeExtension(p, "." + cont);
        private static string PhonePath(string main) => Path.Combine(Path.GetDirectoryName(main) ?? ".", Path.GetFileNameWithoutExtension(main) + " (phone)" + Path.GetExtension(main));

        public static string ExportsDir
        {
            get
            {
                string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Sparta Clips", "Exports");
                try { Directory.CreateDirectory(d); } catch { }
                return d;
            }
        }

        private static string ResolveOutPath(JObject proj, JObject opts, string cont)
        {
            string? p = (string?)opts["path"];
            if ((bool?)opts["toLibrary"] == true || string.IsNullOrWhiteSpace(p))
            {
                string dir = (bool?)opts["toLibrary"] == true ? ClipRecorder.EditedDir : ExportsDir;
                try { Directory.CreateDirectory(dir); } catch { }
                string stem = SafeName((string?)proj["name"] ?? "Project");
                // library clips follow the gallery's naming (<Game>_dd.MM.yyyy.HH.mm_edit) so they group and sort like clips
                // (game = the first library clip's game; "_combined" = the gallery's "Edited" kind)
                if ((bool?)opts["toLibrary"] == true)
                {
                    string game = "Editor";
                    foreach (var it in (proj["items"] as JArray ?? new JArray()).OfType<JObject>())
                    {
                        var m = System.Text.RegularExpressions.Regex.Match((string?)it["clip"] ?? "", @"^(.+?)_\d{2}\.\d{2}\.\d{4}\.\d{2}\.\d{2}");
                        if (m.Success) { game = m.Groups[1].Value; break; }
                    }
                    stem = SafeName(game) + "_" + DateTime.Now.ToString("dd.MM.yyyy.HH.mm", Inv) + "_combined";
                }
                string cand = Path.Combine(dir, stem + "." + cont);
                bool lib = (bool?)opts["toLibrary"] == true;
                for (int n = 2; File.Exists(cand); n++) cand = Path.Combine(dir, stem + (lib ? "_" + n : " (" + n + ")") + "." + cont);
                return cand;
            }
            return WithExt(Path.GetFullPath(p!), cont);
        }
        private static string SafeName(string s)
        {
            var bad = Path.GetInvalidFileNameChars();
            var r = new string(s.Select(ch => bad.Contains(ch) ? '_' : ch).ToArray()).Trim();
            return r.Length == 0 ? "Project" : r.Length > 80 ? r.Substring(0, 80) : r;
        }

        // ───────────────────────────── quick renders ─────────────────────────────

        private static readonly SemaphoreSlim QuickGate = new SemaphoreSlim(1, 1);

        public static string TempDir
        {
            get { string d = Path.Combine(Path.GetTempPath(), "SpartaClipsEditor"); try { Directory.CreateDirectory(d); } catch { } return d; }
        }

        /// <summary>A PNG of the composition at time t, rendered by the engine (exact export look). width = PNG width.</summary>
        public static async Task<byte[]> SnapshotAsync(double t, int width, string variant, CancellationToken ct)
        {
            var proj = EditorProjectStore.Current;
            double dur = EditorProjectStore.Duration(proj);
            if (dur <= 0) throw new InvalidOperationException("the project is empty");
            t = Math.Clamp(t, 0, Math.Max(0, dur - 0.001));
            var (cw, ch) = EditorEngineProject.VariantCanvas(proj, variant);
            int w = Math.Clamp(width <= 0 ? 1280 : width, 64, cw);
            int h = (int)Math.Round(w * (double)ch / cw) & ~1;
            double fps = D(proj["canvas"]?["fps"], 60);
            var eo = new EditorEngineProject.Options { Variant = variant, Height = h, Fps = fps, T0 = t, T1 = t + 2.0 / fps };
            await QuickGate.WaitAsync(ct);
            string mp4 = Path.Combine(TempDir, "snap_" + Guid.NewGuid().ToString("N") + ".mp4");
            string png = Path.ChangeExtension(mp4, ".png");
            try
            {
                if (!await ClipFfmpeg.EnsureAsync()) throw new InvalidOperationException("FFmpeg is not available");
                string ff = Av1Transcoder.FfmpegPath!;
                string json = EditorEngineProject.Build(proj, eo).ToString(Formatting.None);
                bool ok = await EditorRender.RenderAsync(ff, json, mp4, "-c:v libx264 -preset ultrafast -crf 12", null, ct);
                if (!ok) throw new InvalidOperationException("the frame could not be rendered (see the log)");
                ok = await RunFfmpeg(ff, $"-hide_banner -nostdin -y -loglevel error -i \"{mp4}\" -frames:v 1 \"{png}\"", ct);
                if (!ok || !File.Exists(png)) throw new InvalidOperationException("could not read the rendered frame");
                return await File.ReadAllBytesAsync(png, ct);
            }
            finally { QuickGate.Release(); TryDelete(mp4); TryDelete(png); }
        }

        /// <summary>A small H.264 render of [t0,t1] for smooth playback of heavy parts (the editor's "Render preview").</summary>
        public static async Task<string> RenderPreviewAsync(double t0, double t1, int height, IProgress<double>? progress, CancellationToken ct)
        {
            var proj = EditorProjectStore.Current;
            double dur = EditorProjectStore.Duration(proj);
            if (dur <= 0) throw new InvalidOperationException("the project is empty");
            t0 = Math.Clamp(t0, 0, dur); t1 = t1 <= t0 ? dur : Math.Min(t1, dur);
            if (t1 - t0 < 0.05) throw new ArgumentException("the range is empty");
            var eo = new EditorEngineProject.Options { Variant = "main", Height = Math.Clamp(height <= 0 ? 540 : height, 144, 1440), T0 = t0, T1 = t1 };
            await QuickGate.WaitAsync(ct);
            try
            {
                if (!await ClipFfmpeg.EnsureAsync()) throw new InvalidOperationException("FFmpeg is not available");
                foreach (var old in Directory.EnumerateFiles(TempDir, "preview_*.mp4"))
                    try { if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddHours(-6)) File.Delete(old); } catch { }
                string outp = Path.Combine(TempDir, "preview_" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".mp4");
                string json = EditorEngineProject.Build(proj, eo).ToString(Formatting.None);
                string venc = VideoEncoderArgs(false, true, out _);
                bool ok = await EditorRender.RenderAsync(Av1Transcoder.FfmpegPath!, json, outp, venc, progress, ct);
                if (!ok && !ct.IsCancellationRequested) ok = await EditorRender.RenderAsync(Av1Transcoder.FfmpegPath!, json, outp, "-c:v libx264 -preset veryfast -crf 20", progress, ct);
                if (!ok) throw new InvalidOperationException(ct.IsCancellationRequested ? "cancelled" : "the preview could not be rendered (see the log)");
                return outp;
            }
            finally { QuickGate.Release(); }
        }

        private static async Task<bool> RunFfmpeg(string ff, string args, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(ff, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi);
            if (p == null) return false;
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
            var err = p.StandardError.ReadToEndAsync();
            var outT = p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync(CancellationToken.None);
            string e = await err; await outT;
            if (p.ExitCode != 0) DiagLog.Line("EDITOR", "ffmpeg " + p.ExitCode + ": " + (e.Length > 300 ? e.Substring(0, 300) : e));
            return p.ExitCode == 0 && !ct.IsCancellationRequested;
        }

        private static void TryDelete(string p) { for (int i = 0; i < 5; i++) { try { if (File.Exists(p)) File.Delete(p); return; } catch { Thread.Sleep(100); } } }
        private static double D(JToken? t, double def)
        {
            if (t == null || t.Type == JTokenType.Null) return def;
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) { double v = t.Value<double>(); return double.IsFinite(v) ? v : def; }
            return double.TryParse(t.ToString(), NumberStyles.Float, Inv, out var d) && double.IsFinite(d) ? d : def;
        }
    }
}
