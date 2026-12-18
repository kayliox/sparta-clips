// Editor exports through the render queue (EditorRenderQueue.Shared, Services/Editor): turns the editor's export options
// into ONE queued job per export (the PC version and the phone version render from the same engine project), keeps
// the editor window's queue panel and the shared job pill up to date, and does the quick renders the editor and the
// control API need (a still frame, a short preview clip). The queue survives an app restart.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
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
        private static int _hooked;

        private static EditorRenderQueue Q { get { Hook(); return EditorRenderQueue.Shared; } }

        /// <summary>Loads the saved queue and resumes unfinished jobs (call at app start).</summary>
        public static void Start() => Hook();

        /// <summary>App quitting: stop the worker; a running render goes back to the queue for the next start.</summary>
        public static void Stop() { if (Volatile.Read(ref _hooked) == 1) EditorRenderQueue.Shared.Dispose(); }

        private static void Hook()
        {
            if (Interlocked.Exchange(ref _hooked, 1) == 1) return;
            var q = EditorRenderQueue.Shared;
            q.JobChanged += OnChanged;
            q.JobProgress += j => { PillSink?.Invoke(new { state = "progress", p = Math.Round(j.Progress, 3) }); PublishThrottled(); };
            q.Removed += _ => Publish();
        }

        private static void OnChanged(EditorRenderJob j)
        {
            switch (j.State)
            {
                case EditorJobState.Running:
                    // "Exporting…" also tells the shared pill to word its cancel / fail messages as an export
                    PillSink?.Invoke(new { state = "start", label = j.Kind == "share" ? "Exporting for Discord" : "Exporting project" + (j.Options.Variants.Contains("phone") ? " + phone" : "") });
                    break;
                case EditorJobState.Done:
                    PillSink?.Invoke(new { state = "done", path = j.Outputs.FirstOrDefault() ?? "" });
                    break;
                case EditorJobState.Failed:
                    PillSink?.Invoke(new { state = "fail" });
                    break;
                case EditorJobState.Cancelled:
                    // a cancelled export leaves nothing half-done behind (a finished PC version of a PC + phone job too)
                    foreach (var p in j.Outputs) TryDelete(p);
                    PillSink?.Invoke(new { state = "cancelled" });
                    break;
            }
            Publish();
        }

        // ───────────────────────────── queue API ─────────────────────────────

        public static JObject JobJson(EditorRenderJob j)
        {
            var planned = j.Parts().Select(j.PathFor).ToList();
            return new JObject
            {
                ["id"] = j.Id, ["kind"] = j.Kind, ["label"] = j.Label,
                ["state"] = j.State.ToString().ToLowerInvariant(),
                ["progress"] = Math.Round(j.Progress, 4), ["current"] = j.Current, ["error"] = j.Error,
                ["outputs"] = new JArray(j.Outputs), ["planned"] = new JArray(planned),
                ["created"] = Ms(j.CreatedUtc), ["started"] = Ms(j.StartedUtc), ["finished"] = Ms(j.FinishedUtc),
                ["encoder"] = EditorEncoders.GpuEncoder(j.Options) ?? "CPU",
                ["opts"] = new JObject
                {
                    ["path"] = j.OutputPath, ["phonePath"] = j.Options.Variants.Contains("phone") ? j.PathFor("phone") : null,
                    ["codec"] = j.Options.Codec, ["container"] = EditorEncoders.ContainerOf(j.OutputPath),
                    ["phone"] = j.Options.Variants.Contains("phone"),
                },
            };
        }
        private static long Ms(DateTime utc) => utc == default ? 0 : new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

        public static JArray ListJson() => new JArray(Q.Jobs.Select(JobJson));
        public static EditorRenderJob? Get(string id) => Q.Get(id);

        /// <summary>Queue an export of the CURRENT project. opts: {path?, container, codec, height, fps, phone, phoneHeight?,
        /// toLibrary?}. One job renders the PC version and (phone: true) the 9:16 version next to it as "&lt;name&gt;.phone.&lt;ext&gt;".</summary>
        public static EditorRenderJob Enqueue(JObject opts, string kind = "export")
        {
            var proj = (JObject)EditorProjectStore.Current.DeepClone();
            if (EditorProjectStore.Duration(proj) <= 0) throw new InvalidOperationException("the project is empty");
            string cont = Container((string?)opts["container"]);
            bool phone = (bool?)opts["phone"] == true;
            var eo = new EditorEngineProject.Options
            {
                Height = (int)D(opts["height"], 0), PhoneHeight = (int)D(opts["phoneHeight"], 0), Fps = D(opts["fps"], 0), Phone = phone,
            };
            string json = EditorEngineProject.Build(proj, eo).ToString(Formatting.None);
            var enc = new EditorEncodeOptions
            {
                Codec = EditorEncoders.NormCodec((string?)opts["codec"]),
                Quality = (string?)opts["quality"] ?? "high",
                Main = true,
                Variants = phone ? new List<string> { "phone" } : new List<string>(),
            };
            string main = ResolveOutPath(proj, opts, cont);
            string codecName = enc.Codec == "hevc" ? "HEVC" : enc.Codec == "av1" ? "AV1" : "H.264";
            string label = kind == "share" ? "Share: " + ((string?)proj["name"] ?? "Project")
                         : ((string?)proj["name"] ?? "Project") + " · " + cont.ToUpperInvariant() + " " + codecName + (phone ? " + phone" : "");
            string id = Q.Enqueue(json, main, enc, label, kind);
            Publish();
            return Q.Get(id)!;
        }

        public static bool Cancel(string? id)
        {
            var q = Q;
            if (id == null) id = q.Jobs.FirstOrDefault(x => x.State == EditorJobState.Running)?.Id;
            return id != null && q.Cancel(id);
        }
        /// <summary>The running editor export (for the shared job pill's Cancel).</summary>
        public static bool CancelRunning() => Cancel(null);
        public static bool Remove(string id) => Q.Remove(id);
        public static void ClearFinished() { Q.ClearFinished(); Publish(); }

        private static void Publish()
        {
            var s = Sink; if (s == null) return;
            try { s(ListJson().ToString(Formatting.None)); } catch { }
        }
        private static long _lastPub;
        private static void PublishThrottled()
        {
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastPub) < 250) return;
            Interlocked.Exchange(ref _lastPub, now);
            Publish();
        }

        public static string Container(string? c) { c = (c ?? "").Trim().ToLowerInvariant().TrimStart('.'); return c == "mov" || c == "mkv" ? c : "mp4"; }
        private static string WithExt(string p, string cont) => Path.ChangeExtension(p, "." + cont);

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
            bool lib = (bool?)opts["toLibrary"] == true;
            if (lib || string.IsNullOrWhiteSpace(p))
            {
                string dir = lib ? ClipRecorder.EditedDir : ExportsDir;
                try { Directory.CreateDirectory(dir); } catch { }
                string stem = SafeName((string?)proj["name"] ?? "Project");
                // library clips follow the gallery's naming (<Game>_dd.MM.yyyy.HH.mm_combined) so they group and sort like
                // clips (game = the first library clip's game; "_combined" = the gallery's "Edited" kind)
                if (lib)
                {
                    string game = "Editor";
                    foreach (var it in (proj["items"] as JArray ?? new JArray()).OfType<JObject>())
                    {
                        var m = System.Text.RegularExpressions.Regex.Match((string?)it["clip"] ?? "", @"^(.+?)_\d{2}\.\d{2}\.\d{4}\.\d{2}\.\d{2}");
                        if (m.Success) { game = m.Groups[1].Value; break; }
                    }
                    stem = SafeName(game) + "_" + DateTime.Now.ToString("dd.MM.yyyy.HH.mm", Inv) + "_combined";
                }
                // a name no file and no queued job uses yet
                var taken = new HashSet<string>(Q.Jobs.Where(j => !j.Finished).SelectMany(j => j.Parts().Select(j.PathFor)), StringComparer.OrdinalIgnoreCase);
                string cand = Path.Combine(dir, stem + "." + cont);
                for (int n = 2; File.Exists(cand) || taken.Contains(cand); n++) cand = Path.Combine(dir, stem + (lib ? "_" + n : " (" + n + ")") + "." + cont);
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

        private static async Task<string> Ffmpeg(CancellationToken ct)
            => await EditorHost.EnsureFfmpeg(null, ct) ?? throw new InvalidOperationException("FFmpeg is not available");

        /// <summary>A PNG of the composition at time t, rendered by the engine (exact export look). width = PNG width.</summary>
        public static async Task<byte[]> SnapshotAsync(double t, int width, string variant, CancellationToken ct)
        {
            var proj = EditorProjectStore.Current;
            double dur = EditorProjectStore.Duration(proj);
            if (dur <= 0) throw new InvalidOperationException("the project is empty");
            bool phone = variant == "phone";
            t = Math.Clamp(t, 0, Math.Max(0, dur - 0.001));
            var (cw, ch) = EditorEngineProject.VariantCanvas(proj, phone ? "phone" : "main");
            int w = Math.Clamp(width <= 0 ? 1280 : width, 64, cw);
            int h = (int)Math.Round(w * (double)ch / cw) & ~1;
            double fps = D(proj["canvas"]?["fps"], 60);
            var eo = new EditorEngineProject.Options { Height = phone ? 0 : h, PhoneHeight = phone ? h : 0, Fps = fps, T0 = t, T1 = t + 2.0 / fps, Phone = phone };
            await QuickGate.WaitAsync(ct);
            string mp4 = Path.Combine(TempDir, "snap_" + Guid.NewGuid().ToString("N") + ".mp4");
            string png = Path.ChangeExtension(mp4, ".png");
            try
            {
                string ff = await Ffmpeg(ct);
                string json = EditorEngineProject.Build(proj, eo).ToString(Formatting.None);
                bool ok = await EditorRender.RenderAsync(ff, json, mp4, "-c:v libx264 -preset ultrafast -crf 12", null, ct, phone ? "phone" : null);
                if (!ok) throw new InvalidOperationException("the frame could not be rendered (see the log)");
                ok = await RunFfmpeg(ff, $"-hide_banner -nostdin -y -loglevel error -i \"{mp4}\" -frames:v 1 \"{png}\"", ct);
                if (!ok || !File.Exists(png)) throw new InvalidOperationException("could not read the rendered frame");
                return await File.ReadAllBytesAsync(png, ct);
            }
            finally { QuickGate.Release(); TryDelete(mp4); TryDelete(png); }
        }

        /// <summary>A small H.264 render of [t0,t1] for smooth playback of heavy parts (the editor's "Render preview").
        /// Loudness follows the project (levelled only when it is on).</summary>
        public static async Task<string> RenderPreviewAsync(double t0, double t1, int height, IProgress<double>? progress, CancellationToken ct)
        {
            var proj = EditorProjectStore.Current;
            double dur = EditorProjectStore.Duration(proj);
            if (dur <= 0) throw new InvalidOperationException("the project is empty");
            t0 = Math.Clamp(t0, 0, dur); t1 = t1 <= t0 ? dur : Math.Min(t1, dur);
            if (t1 - t0 < 0.05) throw new ArgumentException("the range is empty");
            var eo = new EditorEngineProject.Options { Height = Math.Clamp(height <= 0 ? 540 : height, 144, 1440), T0 = t0, T1 = t1 };
            await QuickGate.WaitAsync(ct);
            try
            {
                string ff = await Ffmpeg(ct);
                foreach (var old in Directory.EnumerateFiles(TempDir, "preview_*.mp4"))
                    try { if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddHours(-6)) File.Delete(old); } catch { }
                string outp = Path.Combine(TempDir, "preview_" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".mp4");
                string json = EditorEngineProject.Build(proj, eo).ToString(Formatting.None);
                var enc = new EditorEncodeOptions { Codec = "h264", Quality = "normal" };
                string venc = EditorEncoders.VideoArgs(enc, "mp4", out bool gpu);
                bool ok = await EditorRender.RenderAsync(ff, json, outp, venc, progress, ct);
                if (!ok && gpu && !ct.IsCancellationRequested) ok = await EditorRender.RenderAsync(ff, json, outp, "-c:v libx264 -preset veryfast -crf 20", progress, ct);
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
