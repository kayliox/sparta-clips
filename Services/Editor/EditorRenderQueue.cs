// Editor render queue: project renders run one at a time in the background and survive an app restart.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    [JsonConverter(typeof(StringEnumConverter))]
    internal enum EditorJobState { Queued, Running, Done, Failed, Cancelled }

    /// <summary>One queued render. Read-only for callers; the queue updates it and raises its events.</summary>
    internal sealed class EditorRenderJob
    {
        public string Id = "";
        /// <summary>What the job is for: "export" (default) or "share" (the window opens the Discord share when done).</summary>
        public string Kind = "export";
        /// <summary>The name shown in the queue panel.</summary>
        public string Label = "";
        public string ProjectJson = "";
        /// <summary>The main output. Variants go next to it as "&lt;name&gt;.&lt;variant&gt;&lt;ext&gt;".</summary>
        public string OutputPath = "";
        public EditorEncodeOptions Options = new EditorEncodeOptions();
        public EditorJobState State;
        /// <summary>0..1 over the whole job (all its outputs).</summary>
        public double Progress;
        /// <summary>What is rendering now: "main" or a variant name.</summary>
        public string? Current;
        public string? Error;
        /// <summary>Files written so far.</summary>
        public List<string> Outputs = new List<string>();
        public DateTime CreatedUtc, StartedUtc, FinishedUtc;

        [JsonIgnore] public bool Finished => State is EditorJobState.Done or EditorJobState.Failed or EditorJobState.Cancelled;

        /// <summary>The file a part of the job writes ("main" = OutputPath).</summary>
        public string PathFor(string part)
        {
            if (part == "main") return OutputPath;
            string dir = Path.GetDirectoryName(OutputPath) ?? ".";
            return Path.Combine(dir, Path.GetFileNameWithoutExtension(OutputPath) + "." + part + Path.GetExtension(OutputPath));
        }

        /// <summary>The parts in render order: "main" (when wanted), then the variants.</summary>
        public List<string> Parts()
        {
            var l = new List<string>();
            if (Options.Main) l.Add("main");
            foreach (var v in Options.Variants) if (!string.IsNullOrWhiteSpace(v) && v != "main" && !l.Contains(v)) l.Add(v);
            return l;
        }
    }

    /// <summary>Renders queued editor projects one at a time (ffmpeg below normal priority, through EditorRender: a
    /// temp file that is checked with ffprobe and only then moved into place). The queue is saved to
    /// %APPDATA%\SpartaClips\render_queue.json on every change; a job that was running when the app closed starts
    /// over on the next start. A GPU encode that fails is retried once on the CPU.</summary>
    internal sealed class EditorRenderQueue : IDisposable
    {
        private static readonly Lazy<EditorRenderQueue> _shared = new Lazy<EditorRenderQueue>(() => new EditorRenderQueue(null));
        /// <summary>The app's queue (loads the saved queue and resumes it on first use).</summary>
        public static EditorRenderQueue Shared => _shared.Value;

        /// <summary>State changes (queued, running, done, failed, cancelled, removed: State is unchanged then, see
        /// <see cref="Removed"/>). Raised on a worker thread.</summary>
        public event Action<EditorRenderJob>? JobChanged;
        /// <summary>Progress of the running job (throttled to about 10 a second). Raised on a worker thread.</summary>
        public event Action<EditorRenderJob>? JobProgress;
        public event Action<string>? Removed;

        /// <summary>Encoder arguments for a job (options, container) -> (args, gpu). Replaceable for tests.</summary>
        public Func<EditorEncodeOptions, string, (string args, bool gpu)> EncoderArgs =
            (o, container) => { string a = EditorEncoders.VideoArgs(o, container, out bool g); return (a, g); };
        /// <summary>ffmpeg.exe (downloaded when needed). Replaceable for tests.</summary>
        public Func<CancellationToken, Task<string?>> Ffmpeg = ct => EditorHost.EnsureFfmpeg(null, ct);

        private readonly string _path;
        private readonly List<EditorRenderJob> _jobs = new List<EditorRenderJob>();
        private readonly object _lock = new object(), _saveLock = new object();
        private readonly SemaphoreSlim _wake = new SemaphoreSlim(0);
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private CancellationTokenSource? _current;
        private string? _currentId;
        private bool _paused;
        private Task? _worker;

        /// <param name="persistPath">Queue file; null = %APPDATA%\SpartaClips\render_queue.json.</param>
        /// <param name="paused">Start paused (load only; <see cref="Resume"/> starts rendering).</param>
        public EditorRenderQueue(string? persistPath, bool paused = false)
        {
            _path = persistPath ?? Path.Combine(EditorHost.AppDataDir, "render_queue.json");
            _paused = paused;
            Load();
            _worker = Task.Run(WorkerAsync);
            if (!_paused) _wake.Release();
        }

        // ───────────────────────────── API ─────────────────────────────

        /// <summary>Adds a render; returns its job id. Throws ArgumentException for an unreadable project or a
        /// variant the project does not have, so a broken job never enters the queue.</summary>
        public string Enqueue(string projectJson, string outputPath, EditorEncodeOptions? options = null, string? label = null, string kind = "export")
        {
            if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("no output path");
            var o = options?.Clone() ?? new EditorEncodeOptions();
            JObject.Parse(projectJson);   // throws on broken JSON
            var known = EditorRender.Variants(projectJson);
            foreach (var v in o.Variants)
                if (!known.Contains(v)) throw new ArgumentException("the project has no output variant named '" + v + "'");
            var job = new EditorRenderJob
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 12),
                Kind = string.IsNullOrWhiteSpace(kind) ? "export" : kind,
                Label = label ?? Path.GetFileNameWithoutExtension(outputPath),
                ProjectJson = projectJson,
                OutputPath = Path.GetFullPath(outputPath),
                Options = o,
                State = EditorJobState.Queued,
                CreatedUtc = DateTime.UtcNow,
            };
            if (job.Parts().Count == 0) throw new ArgumentException("nothing to render (no main version and no variants)");
            lock (_lock) _jobs.Add(job);
            Save();
            JobChanged?.Invoke(job);
            _wake.Release();
            return job.Id;
        }

        /// <summary>Cancels a queued or running job (a running ffmpeg is stopped, nothing is left behind). False when
        /// the job is unknown or already finished.</summary>
        public bool Cancel(string id)
        {
            EditorRenderJob? job;
            CancellationTokenSource? cur = null;
            lock (_lock)
            {
                job = _jobs.FirstOrDefault(j => j.Id == id);
                if (job == null || job.Finished) return false;
                if (job.State == EditorJobState.Running) { cur = _current; }
                else { job.State = EditorJobState.Cancelled; job.FinishedUtc = DateTime.UtcNow; }
            }
            if (cur != null) { try { cur.Cancel(); } catch (ObjectDisposedException) { } return true; }   // the worker marks it
            Save();
            JobChanged?.Invoke(job);
            return true;
        }

        /// <summary>Removes a finished job from the list (the files stay). False when unknown or not finished.</summary>
        public bool Remove(string id)
        {
            lock (_lock)
            {
                var job = _jobs.FirstOrDefault(j => j.Id == id);
                if (job == null || !job.Finished) return false;
                _jobs.Remove(job);
            }
            Save();
            Removed?.Invoke(id);
            return true;
        }

        /// <summary>Removes every finished job.</summary>
        public void ClearFinished()
        {
            List<string> ids;
            lock (_lock) { ids = _jobs.Where(j => j.Finished).Select(j => j.Id).ToList(); _jobs.RemoveAll(j => j.Finished); }
            if (ids.Count == 0) return;
            Save();
            foreach (var i in ids) Removed?.Invoke(i);
        }

        /// <summary>A snapshot of the jobs, oldest first.</summary>
        public IReadOnlyList<EditorRenderJob> Jobs { get { lock (_lock) return _jobs.ToList(); } }

        public EditorRenderJob? Get(string id) { lock (_lock) return _jobs.FirstOrDefault(j => j.Id == id); }

        /// <summary>Stops starting new jobs (a running one finishes).</summary>
        public void Pause() { lock (_lock) _paused = true; }
        public void Resume() { lock (_lock) _paused = false; _wake.Release(); }
        public bool Paused { get { lock (_lock) return _paused; } }

        /// <summary>Completes when the job has finished (or at once when unknown).</summary>
        public async Task<EditorRenderJob?> WaitAsync(string id, CancellationToken ct = default)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void H(EditorRenderJob j) { if (j.Id == id && j.Finished) tcs.TrySetResult(true); }
            void R(string rid) { if (rid == id) tcs.TrySetResult(true); }
            JobChanged += H; Removed += R;
            try
            {
                var job = Get(id);
                if (job == null || job.Finished) return job;
                using (ct.Register(() => tcs.TrySetCanceled()))
                    await tcs.Task.ConfigureAwait(false);
                return Get(id);
            }
            finally { JobChanged -= H; Removed -= R; }
        }

        /// <summary>Stops the worker (a running render is cancelled and stays queued for the next start).</summary>
        public void Dispose()
        {
            _stop.Cancel();
            try { _current?.Cancel(); } catch (ObjectDisposedException) { }
            _wake.Release();
            try { _worker?.Wait(15000); } catch { }
        }

        // ───────────────────────────── worker ─────────────────────────────

        private async Task WorkerAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try { await _wake.WaitAsync(_stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                while (!_stop.IsCancellationRequested)
                {
                    EditorRenderJob? job;
                    lock (_lock)
                    {
                        if (_paused) break;
                        job = _jobs.FirstOrDefault(j => j.State == EditorJobState.Queued);
                        if (job == null) break;
                        job.State = EditorJobState.Running;
                        job.StartedUtc = DateTime.UtcNow;
                        job.Progress = 0;
                        job.Error = null;
                        job.Outputs.Clear();
                        _current = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                        _currentId = job.Id;
                    }
                    Save();
                    JobChanged?.Invoke(job);
                    try { await RunJobAsync(job, _current.Token).ConfigureAwait(false); }
                    catch (Exception ex) { Finish(job, EditorJobState.Failed, ex.Message); }
                    finally
                    {
                        lock (_lock) { _current.Dispose(); _current = null; _currentId = null; }
                    }
                }
            }
        }

        private async Task RunJobAsync(EditorRenderJob job, CancellationToken ct)
        {
            string? ff = await Ffmpeg(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) { Stopped(job); return; }
            if (ff == null) { Finish(job, EditorJobState.Failed, "ffmpeg is not available"); return; }
            var parts = job.Parts();
            string container = EditorEncoders.ContainerOf(job.OutputPath);
            var (args, gpu) = EncoderArgs(job.Options, container);
            long lastTick = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                string part = parts[i];
                int idx = i;
                lock (_lock) job.Current = part;
                var prog = new SyncProgress(p =>
                {
                    job.Progress = Math.Clamp((idx + p) / parts.Count, 0, 1);
                    long now = Environment.TickCount64;
                    if (now - Interlocked.Read(ref lastTick) >= 100) { Interlocked.Exchange(ref lastTick, now); JobProgress?.Invoke(job); }
                });
                string dst = job.PathFor(part);
                string? variant = part == "main" ? null : part;
                EditorHost.Log($"[queue] {job.Id}: rendering {part} -> {dst}");
                bool ok = await EditorRender.RenderAsync(ff, job.ProjectJson, dst, args, prog, ct, variant).ConfigureAwait(false);
                if (!ok && gpu && !ct.IsCancellationRequested)
                {
                    EditorHost.Log($"[queue] {job.Id}: GPU encode failed, rendering {part} again on the CPU");
                    var cpu = job.Options.Clone(); cpu.Gpu = false;
                    (args, gpu) = EncoderArgs(cpu, container);
                    ok = await EditorRender.RenderAsync(ff, job.ProjectJson, dst, args, prog, ct, variant).ConfigureAwait(false);
                }
                if (ct.IsCancellationRequested) { Stopped(job); return; }
                if (!ok) { Finish(job, EditorJobState.Failed, $"the {(part == "main" ? "main version" : part + " version")} did not render (see the log)"); return; }
                lock (_lock) job.Outputs.Add(dst);
                Save();
            }
            job.Progress = 1;
            Finish(job, EditorJobState.Done, null);
        }

        /// <summary>Cancelled by the user (Cancel) -> Cancelled; by Dispose (app closing) -> back to Queued.</summary>
        private void Stopped(EditorRenderJob job)
        {
            if (_stop.IsCancellationRequested)
            {
                lock (_lock) { job.State = EditorJobState.Queued; job.Progress = 0; job.Current = null; }
                Save();
                return;
            }
            Finish(job, EditorJobState.Cancelled, null);
        }

        private void Finish(EditorRenderJob job, EditorJobState state, string? error)
        {
            lock (_lock) { job.State = state; job.Error = error; job.FinishedUtc = DateTime.UtcNow; job.Current = null; }
            EditorHost.Log($"[queue] {job.Id}: {state}{(error != null ? " (" + error + ")" : "")}");
            Save();
            JobChanged?.Invoke(job);
        }

        /// <summary>Progress&lt;T&gt; posts to the thread pool out of order; this reports in place.</summary>
        private sealed class SyncProgress : IProgress<double>
        {
            private readonly Action<double> _a;
            public SyncProgress(Action<double> a) { _a = a; }
            public void Report(double v) => _a(v);
        }

        // ───────────────────────────── persistence ─────────────────────────────

        private sealed class Saved
        {
            public int Version = 1;
            public List<EditorRenderJob> Jobs = new List<EditorRenderJob>();
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(_path)) return;
                var s = JsonConvert.DeserializeObject<Saved>(File.ReadAllText(_path, Encoding.UTF8));
                if (s?.Jobs == null) return;
                foreach (var j in s.Jobs)
                {
                    if (string.IsNullOrEmpty(j.Id) || string.IsNullOrEmpty(j.OutputPath)) continue;
                    j.Options ??= new EditorEncodeOptions();
                    j.Options.Variants ??= new List<string>();
                    j.Outputs ??= new List<string>();
                    if (j.State == EditorJobState.Running) { j.State = EditorJobState.Queued; j.Progress = 0; j.Current = null; }   // the app closed mid-render
                    _jobs.Add(j);
                }
            }
            catch (Exception ex) { EditorHost.Log("[queue] saved queue unreadable, starting empty: " + ex.Message); }
        }

        private void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                string tmp = _path + ".tmp";
                lock (_saveLock)   // snapshot + write together, so an older snapshot never lands last
                {
                    string json;
                    lock (_lock) json = JsonConvert.SerializeObject(new Saved { Jobs = _jobs.ToList() }, Formatting.Indented);
                    File.WriteAllText(tmp, json, new UTF8Encoding(false));
                    File.Move(tmp, _path, true);
                }
            }
            catch (Exception ex) { EditorHost.Log("[queue] could not save the queue: " + ex.Message); }
        }
    }
}
