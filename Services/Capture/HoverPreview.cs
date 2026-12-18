// Live hover previews for the gallery and the editor bin: a tiny H.264 copy of every clip (480x270, 30 fps, keyframe
// every 0.5 s, no sound, ~2.5 MB a minute), built in the background so hovering a card plays and scrubs at once.
//
// Cache: %LOCALAPPDATA%\SpartaClips\hoverprev\<key>.mp4, key = path + size + change time (FileCache), 2 GB cap with LRU
// trimming, served read-only to the page as https://cliphover.local/<key>.mp4 (a folder mapping: nothing outside the
// cache folder is reachable). A deleted clip's preview goes with it, a renamed clip's preview is re-keyed.
//
// Warming: ONE ffmpeg at a time at Idle priority (BelowNormal for the card under the mouse), GPU decode (d3d11va) +
// libx264 on two CPU threads. Order: the card being hovered, clips saved this session, the cards on screen, then
// newest to oldest. It never runs over a game: a fullscreen window, the pinned capture program or an auto-record game
// in front pauses it at once (the running ffmpeg is killed and redone later), and so does a recording, a replay save
// or GPU-safe mode's CPU-only rule for the decoder. Background work starts again only after 4 s without a reason to wait.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SpartaClips
{
    internal static class HoverPreview
    {
        public const int Width = 480, Height = 270, Fps = 30, Gop = 15;
        public const string Host = "cliphover.local";
        public static long MaxCacheBytes = 2L << 30;
        public static readonly string CacheDir = Path.Combine(EditorHost.LocalDataDir, "hoverprev");

        /// <summary>(clip name, url, state) to the open window: state "ready" | "building" | "blocked" | "off" | "fail".</summary>
        public static Action<string, string, string>? Sink;

        private static readonly object _gate = new();
        private static readonly SemaphoreSlim _wake = new(0, int.MaxValue);
        private static volatile bool _enabled = true;
        private static int _started;
        private static string? _hoverPath;                                   // the card under the mouse (front of the queue)
        private static readonly List<string> _fresh = new();                 // saved this session, newest first
        private static List<string> _visible = new();                        // cards on screen, in page order
        private static List<(string path, string key)> _all = new();         // every clip, newest first
        private static DateTime _allAt = DateTime.MinValue;
        private static volatile bool _dirty = true;
        private static readonly HashSet<string> _failed = new(StringComparer.Ordinal);   // keys that failed this session
        private static Job? _cur;
        private static DateTime _savingUntil = DateTime.MinValue;
        private static string _lastBlock = "";
        private static int _built, _paused;

        private sealed class Job
        {
            public string Path = "", Key = "", Name = "";
            public bool Hover;
            public readonly CancellationTokenSource Cts = new();
            public string StopWhy = "";
            public Process? Proc;
        }

        // ───────────────────────────── public surface ─────────────────────────────

        /// <summary>Starts the background warmer (idempotent). First work ~20 s after app start.</summary>
        public static void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) == 1) return;
            try { Directory.CreateDirectory(CacheDir); } catch { }
            _enabled = AppConfig.HoverPreviews();
            var t = new Thread(() => { try { LoopAsync().GetAwaiter().GetResult(); } catch (Exception ex) { DiagLog.Line("HOVER", "warmer stopped: " + ex.Message); } })
            { IsBackground = true, Name = "hover-preview warmer", Priority = ThreadPriority.BelowNormal };
            t.Start();
        }

        public static bool Enabled => _enabled;

        public static void SetEnabled(bool on)
        {
            if (_enabled == on) return;
            _enabled = on;
            DiagLog.Line("HOVER", "live previews " + (on ? "on" : "off"));
            if (!on) Stop("turned off");
            Wake();
        }

        /// <summary>The card under the mouse: answers at once when cached, else moves it to the front and builds it.</summary>
        public static void Request(string name)
        {
            if (!_enabled) { Sink?.Invoke(name, "", "off"); return; }
            string? p = ClipLibrary.PathOf(name);
            if (p == null) { Sink?.Invoke(name, "", "fail"); return; }
            string? f = CachedFile(p);
            if (f != null) { FileCache.Touch(f); Sink?.Invoke(name, UrlOf(f), "ready"); return; }
            string key; try { key = FileCache.Key(p); } catch { Sink?.Invoke(name, "", "fail"); return; }
            bool failed; lock (_gate) failed = _failed.Contains(key);
            if (failed) { Sink?.Invoke(name, "", "fail"); return; }
            string? block = BlockReason();
            lock (_gate)
            {
                _hoverPath = p;
                // jump the queue: a background build of another clip gives way (it is redone later)
                if (_cur != null && !_cur.Hover && !string.Equals(_cur.Path, p, StringComparison.OrdinalIgnoreCase)) Cancel(_cur, "a hovered clip goes first");
                // already being warmed in the background: it becomes the hover job (not preempted, a notch more CPU)
                else if (_cur != null && !_cur.Hover)
                {
                    _cur.Hover = true;
                    try { if (_cur.Proc is { HasExited: false } pr) pr.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                }
            }
            Sink?.Invoke(name, "", block == null ? "building" : "blocked");
            Wake();
        }

        /// <summary>The clips whose cards are on screen (gallery and editor bin), in page order.</summary>
        public static void SetVisible(IEnumerable<string> names)
        {
            var list = new List<string>();
            foreach (var n in names.Take(200)) { var p = ClipLibrary.PathOf(n); if (p != null) list.Add(p); }
            lock (_gate) _visible = list;
            Wake();
        }

        /// <summary>Recorder events (TrayCore): a save in progress pauses the warmer, a saved clip goes to the front.</summary>
        public static void OnRecorderEvent(string ev, string? json)
        {
            if (ev == "saving" || ev == "transcoding") { _savingUntil = DateTime.UtcNow.AddMinutes(5); Stop("a clip is being saved"); }
            else if (ev == "saved" || ev == "trimfail" || ev == "av1fail" || ev == "noreplay" || ev == "pinwaiting")
            {
                _savingUntil = DateTime.UtcNow.AddSeconds(5);   // the file settles (thumbnail, probe) before we read it
                if (ev == "saved")
                {
                    string? p = null;
                    try { var o = Newtonsoft.Json.Linq.JObject.Parse(json ?? "{}"); p = (string?)o["path"]; if (string.IsNullOrEmpty(p)) p = ClipLibrary.PathOf((string?)o["name"] ?? ""); } catch { }
                    if (!string.IsNullOrEmpty(p)) lock (_gate) { _fresh.Remove(p!); _fresh.Insert(0, p!); }
                    _dirty = true;
                }
            }
            Wake();
        }

        /// <summary>The clips folder changed outside the app (folder watcher).</summary>
        public static void MarkDirty() { _dirty = true; Wake(); }

        /// <summary>Stops a running build that reads this clip (a delete / rename needs the file).</summary>
        public static void ReleaseFile(string path)
        {
            Job? j; lock (_gate) j = _cur;
            if (j != null && string.Equals(j.Path, path, StringComparison.OrdinalIgnoreCase)) { Cancel(j, "the clip is being changed"); try { j.Proc?.WaitForExit(2000); } catch { } }
        }

        /// <summary>The cache key of a clip as it is now (null when unreadable) — take it before deleting / renaming.</summary>
        public static string? KeyOf(string path) { try { return FileCache.Key(path); } catch { return null; } }

        /// <summary>A clip was deleted: its preview goes too.</summary>
        public static void Forget(string? key)
        {
            if (string.IsNullOrEmpty(key)) return;
            try { string f = Path.Combine(CacheDir, key + ".mp4"); if (File.Exists(f)) { File.Delete(f); DiagLog.Line("HOVER", "removed the preview of a deleted clip"); } } catch { }
            _dirty = true;
        }

        /// <summary>A clip was renamed: its preview is moved to the new key (no rebuild).</summary>
        public static void Renamed(string? oldKey, string newPath)
        {
            _dirty = true;
            if (string.IsNullOrEmpty(oldKey)) return;
            try
            {
                string from = Path.Combine(CacheDir, oldKey + ".mp4");
                if (!File.Exists(from)) return;
                string to = Path.Combine(CacheDir, FileCache.Key(newPath) + ".mp4");
                if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return;
                File.Move(from, to, true);
                DiagLog.Line("HOVER", "preview follows the rename -> " + Path.GetFileName(newPath));
            }
            catch (Exception ex) { DiagLog.Line("HOVER", "rename re-key failed: " + ex.Message); }
        }

        public static (long bytes, int count) CacheSize() => FileCache.Size(CacheDir);

        /// <summary>Settings "Clear preview cache": stops the running build and deletes every preview.</summary>
        public static long Clear()
        {
            Stop("the cache is being cleared");
            long freed = 0;
            try
            {
                if (Directory.Exists(CacheDir))
                    foreach (var f in new DirectoryInfo(CacheDir).GetFiles())
                    {
                        long len = f.Length;
                        try { f.Delete(); freed += len; } catch { }
                    }
            }
            catch { }
            lock (_gate) _failed.Clear();
            _dirty = true;
            DiagLog.Line("HOVER", $"cache cleared ({freed / 1048576.0:0.0} MB)");
            Wake();
            return freed;
        }

        /// <summary>The cached preview of a clip path, or null.</summary>
        public static string? CachedFile(string path)
        {
            try { string f = Path.Combine(CacheDir, FileCache.Key(path) + ".mp4"); return File.Exists(f) ? f : null; }
            catch { return null; }
        }

        public static string UrlOf(string file) => "https://" + Host + "/" + Path.GetFileName(file);

        /// <summary>State for diagnostics and the tests.</summary>
        public static string StatusJson()
        {
            Job? j; string? hover; int fresh, vis, all;
            lock (_gate) { j = _cur; hover = _hoverPath; fresh = _fresh.Count; vis = _visible.Count; all = _all.Count; }
            var (bytes, count) = CacheSize();
            return Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                enabled = _enabled, block = BlockReason(), current = j == null ? null : Path.GetFileName(j.Path), currentHover = j?.Hover ?? false,
                hover = hover == null ? null : Path.GetFileName(hover), fresh, visible = vis, all, bytes, count, built = _built, paused = _paused,
                next = PeekOrder(8),
            });
        }

#if CDP_HOOK
        /// <summary>Test hook: pretend a game is in front / a recording runs (null = the real state).</summary>
        public static bool? TestGame, TestRecording;
#endif

        // ───────────────────────────── gating ─────────────────────────────

        /// <summary>Why the warmer must wait right now, or null when it may run.</summary>
        public static string? BlockReason()
        {
            if (!_enabled) return "off";
#if CDP_HOOK
            if (TestRecording == true) return "recording";
            if (TestGame == true) return "game in front (test)";
#endif
            try
            {
                if (ClipRecorder.IsRecording) return "recording";
                if (ClipRecorder.ReplayBusy) return "replay save";
            }
            catch { }
            if (DateTime.UtcNow < _savingUntil) return "saving a clip";
            string? g = ForegroundGame();
            if (g != null) return "game in front: " + g;
            return null;
        }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }

        private static uint _namePid; private static string _nameOf = "";
        private static List<string> _autoGames = new(); private static DateTime _autoAt = DateTime.MinValue;

        /// <summary>The program in front when it looks like a game: the pinned capture program, a game on the
        /// auto-record list, or any window covering its whole monitor (borderless / exclusive fullscreen). Our own
        /// window, the desktop and the taskbar never count.</summary>
        private static string? ForegroundGame()
        {
#if CDP_HOOK
            if (TestGame == false) return null;
#endif
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero || fg == GetDesktopWindow() || fg == GetShellWindow()) return null;
                GetWindowThreadProcessId(fg, out uint pid);
                if (pid == 0 || pid == (uint)Environment.ProcessId) return null;
                var cls = new System.Text.StringBuilder(64); GetClassName(fg, cls, cls.Capacity);
                string c = cls.ToString();
                if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return null;
                string proc = ProcName(pid);
                string pin = ClipRecorder.PinnedApp;
                if (pin.Length > 0 && string.Equals(proc, pin, StringComparison.OrdinalIgnoreCase)) return proc + " (pinned)";
                if (DateTime.UtcNow - _autoAt > TimeSpan.FromSeconds(10)) { _autoGames = AppConfig.AutoRecordGames().Select(g => g.exe).ToList(); _autoAt = DateTime.UtcNow; }
                if (_autoGames.Any(e => string.Equals(e, proc, StringComparison.OrdinalIgnoreCase))) return proc + " (auto-record)";
                if (!GetWindowRect(fg, out var r)) return null;
                var scr = System.Windows.Forms.Screen.FromHandle(fg).Bounds;
                if (r.L <= scr.Left && r.T <= scr.Top && r.R >= scr.Right && r.B >= scr.Bottom) return proc + " (fullscreen)";
            }
            catch { }
            return null;
        }
        private static string ProcName(uint pid)
        {
            if (pid == _namePid) return _nameOf;
            string n = "";
            try { using var p = Process.GetProcessById((int)pid); n = p.ProcessName; } catch { }
            _namePid = pid; _nameOf = n;
            return n;
        }

        // ───────────────────────────── the warmer ─────────────────────────────

        private static void Wake() { try { _wake.Release(); } catch { } }
        private static async Task WaitAsync(int ms) { try { await _wake.WaitAsync(ms).ConfigureAwait(false); } catch { } while (_wake.CurrentCount > 0) _wake.Wait(0); }

        private static void Cancel(Job j, string why)
        {
            if (j.Cts.IsCancellationRequested) return;
            j.StopWhy = why;
            try { j.Cts.Cancel(); } catch { }
        }
        private static void Stop(string why) { Job? j; lock (_gate) j = _cur; if (j != null) Cancel(j, why); }

        private static async Task LoopAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            DateTime freeSince = DateTime.UtcNow;
            bool wasBlocked = false;
            while (true)
            {
                string? block = BlockReason();
                if ((block ?? "") != _lastBlock)
                {
                    if (block != null && block != "off") DiagLog.Line("HOVER", "warming waits: " + block);
                    else if (block == null && _lastBlock.Length > 0 && _lastBlock != "off") DiagLog.Line("HOVER", "warming may go on");
                    _lastBlock = block ?? "";
                }
                if (block != null) { wasBlocked = true; await WaitAsync(1000).ConfigureAwait(false); continue; }
                if (wasBlocked) { wasBlocked = false; freeSince = DateTime.UtcNow; }
                bool background = DateTime.UtcNow - freeSince >= TimeSpan.FromSeconds(4);
                var job = Next(background);
                if (job == null) { await WaitAsync(background ? 15000 : 500).ConfigureAwait(false); continue; }
                await RunAsync(job).ConfigureAwait(false);
            }
        }

        /// <summary>The next clip to build: hovered, then saved this session, on screen, newest to oldest.</summary>
        private static Job? Next(bool background)
        {
            string? hover;
            lock (_gate) { hover = _hoverPath; _hoverPath = null; }
            if (hover != null) { var j = MakeJob(hover, true); if (j != null) return j; }
            if (!background) return null;
            List<string> order;
            lock (_gate) order = _fresh.Concat(_visible).ToList();
            foreach (var p in order) { var j = MakeJob(p, false); if (j != null) return j; }
            RefreshAll();
            List<(string path, string key)> all; lock (_gate) all = _all;
            foreach (var (p, k) in all)
            {
                if (File.Exists(Path.Combine(CacheDir, k + ".mp4"))) continue;
                lock (_gate) if (_failed.Contains(k)) continue;
                var j = MakeJob(p, false); if (j != null) return j;
            }
            return null;
        }

        private static Job? MakeJob(string path, bool hover)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length == 0) return null;
                if (DateTime.UtcNow - fi.LastWriteTimeUtc < TimeSpan.FromSeconds(10) && !hover) return null;   // still being written / finished
                string key = FileCache.Key(fi.FullName, fi.Length, fi.LastWriteTimeUtc);
                if (File.Exists(Path.Combine(CacheDir, key + ".mp4"))) return null;
                lock (_gate) if (_failed.Contains(key)) return null;
                return new Job { Path = fi.FullName, Key = key, Name = fi.Name, Hover = hover };
            }
            catch { return null; }
        }

        private static string[] PeekOrder(int n)
        {
            var o = new List<string>();
            try
            {
                List<string> pri; List<(string path, string key)> all;
                lock (_gate) { pri = _fresh.Concat(_visible).ToList(); all = _all; }
                foreach (var p in pri.Concat(all.Select(a => a.path)))
                {
                    if (o.Count >= n) break;
                    string nm = Path.GetFileName(p);
                    if (o.Contains(nm) || !File.Exists(p) || CachedFile(p) != null) continue;
                    o.Add(nm);
                }
            }
            catch { }
            return o.ToArray();
        }

        /// <summary>Rescans the clips folders (when something changed, or every 2 minutes) and drops previews of clips
        /// that no longer exist (deleted / renamed in Explorer).</summary>
        private static void RefreshAll()
        {
            if (!_dirty && DateTime.UtcNow - _allAt < TimeSpan.FromMinutes(2)) return;
            _dirty = false; _allAt = DateTime.UtcNow;
            var files = new List<FileInfo>();
            bool ok = false;
            try { files.AddRange(new DirectoryInfo(ClipRecorder.ClipsDir).GetFiles("*.mp4")); ok = true; } catch { }
            try { if (Directory.Exists(ClipRecorder.EditedDir)) files.AddRange(new DirectoryInfo(ClipRecorder.EditedDir).GetFiles("*.mp4")); } catch { }
            var all = files.Where(f => f.Length > 0).OrderByDescending(f => f.LastWriteTimeUtc)
                           .Select(f => (f.FullName, FileCache.Key(f.FullName, f.Length, f.LastWriteTimeUtc))).ToList();
            lock (_gate) { _all = all; _fresh.RemoveAll(p => !File.Exists(p)); }
            if (!ok || all.Count == 0) return;
            try
            {
                var keys = new HashSet<string>(all.Select(a => a.Item2), StringComparer.Ordinal);
                string? busy; lock (_gate) busy = _cur?.Key;
                foreach (var f in new DirectoryInfo(CacheDir).GetFiles("*.mp4"))
                {
                    string k = Path.GetFileNameWithoutExtension(f.Name);
                    if (keys.Contains(k) || k == busy || DateTime.UtcNow - f.LastWriteTimeUtc < TimeSpan.FromMinutes(10)) continue;
                    try { f.Delete(); DiagLog.Line("HOVER", "removed a preview whose clip is gone (" + f.Name + ")"); } catch { }
                }
            }
            catch { }
        }

        private static async Task RunAsync(Job j)
        {
            lock (_gate) _cur = j;
            if (j.Hover) Sink?.Invoke(j.Name, "", "building");   // it may have waited ("blocked"): the card shows the loading sweep now
            using var watch = new Timer(_ =>
            {
                string? b = BlockReason();
                if (b != null) Cancel(j, b);
            }, null, 250, 250);
            try
            {
                string? result = await BuildAsync(j).ConfigureAwait(false);
                if (result != null) { _built++; Sink?.Invoke(j.Name, UrlOf(result), "ready"); }
                else if (j.Cts.IsCancellationRequested)
                {
                    _paused++;
                    DiagLog.Line("HOVER", "stopped " + j.Name + " (" + j.StopWhy + "), redone later");
                    if (j.Hover) lock (_gate) _hoverPath ??= j.Path;   // still wanted: first in line once allowed
                }
                else
                {
                    lock (_gate) _failed.Add(j.Key);
                    Sink?.Invoke(j.Name, "", "fail");
                }
            }
            finally { lock (_gate) if (_cur == j) _cur = null; }
        }

        private static async Task<string?> BuildAsync(Job j)
        {
            var ct = j.Cts.Token;
            try
            {
                if (!ClipFfmpeg.Ready && !await ClipFfmpeg.EnsureAsync().ConfigureAwait(false)) return null;
                string? ff = Av1Transcoder.FfmpegPath; if (ff == null) return null;
                Directory.CreateDirectory(CacheDir);
                string dst = Path.Combine(CacheDir, j.Key + ".mp4");
                var (_, srcFps, _, _) = await ClipFfmpeg.MediaInfoAsync(j.Path).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                bool gpu = !GpuSafeMode.Active;
                var tries = new List<string>();
                if (gpu) { tries.Add("gpu-frames"); tries.Add("gpu"); }
                tries.Add("cpu");
                foreach (var mode in tries)
                {
                    ct.ThrowIfCancellationRequested();
                    string tmp = dst + ".building-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    var sw = Stopwatch.StartNew();
                    var (ok, cpuSec) = await RunFfmpegAsync(ff, Args(j.Path, tmp, mode, srcFps), j, ct).ConfigureAwait(false);
                    if (ok && File.Exists(tmp) && new FileInfo(tmp).Length > 0 && ClipLibrary.Mp4DurationSeconds(tmp) > 0)
                    {
                        File.Move(tmp, dst, true);
                        FileCache.Touch(dst);
                        double mb = new FileInfo(dst).Length / 1048576.0;
                        DiagLog.Line("HOVER", string.Format(CultureInfo.InvariantCulture, "built {0} in {1:0.0} s ({2}, libx264, {3:0.0} s CPU, {4:0.0} MB){5}",
                            j.Name, sw.Elapsed.TotalSeconds, mode == "cpu" ? "CPU decode" : "GPU decode", cpuSec, mb, j.Hover ? " for the card under the mouse" : ""));
                        string? busy = null; lock (_gate) busy = _cur?.Key;
                        FileCache.TrimLru(CacheDir, MaxCacheBytes, busy == null ? null : new[] { busy }, dst, s => DiagLog.Line("HOVER", s));
                        return dst;
                    }
                    try { File.Delete(tmp); } catch { }
                    if (ct.IsCancellationRequested) return null;
                    DiagLog.Line("HOVER", "build with " + mode + " decode failed for " + j.Name + (mode != "cpu" ? ", trying the next way" : ""));
                }
                return null;
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex) { DiagLog.Line("HOVER", "build failed for " + j.Name + ": " + ex.Message); return null; }
        }

        /// <summary>ffmpeg arguments. "gpu-frames": decode on the GPU and keep the frames there until the 30 fps cut
        /// (only the kept frames are copied back); "gpu": GPU decode, every frame copied back (10-bit sources);
        /// "cpu": software decode. Scaled to cover 480x270 and centre-cropped, like the card's thumbnail.</summary>
        internal static string Args(string src, string tmp, string mode, double srcFps)
        {
            string fps = srcFps <= 0 || srcFps > Fps + 0.5 ? "fps=" + Fps + "," : "";
            string scale = $"scale={Width}:{Height}:force_original_aspect_ratio=increase:flags=area,crop={Width}:{Height},format=yuv420p";
            string input, vf;
            if (mode == "gpu-frames") { input = "-hwaccel d3d11va -hwaccel_output_format d3d11"; vf = fps + "hwdownload,format=nv12," + scale; }
            else if (mode == "gpu") { input = "-hwaccel d3d11va"; vf = fps + scale; }
            else { input = "-threads 4"; vf = fps + scale; }
            string enc = $"-c:v libx264 -preset veryfast -crf 29 -maxrate 420k -bufsize 840k -bf 0 -g {Gop} -keyint_min {Gop} -sc_threshold 0 -threads 2";
            return $"-hide_banner -nostdin -y -loglevel error {input} -i \"{src}\" -map 0:v:0 -an -sn -dn -map_metadata -1 -vf {vf} {enc} -movflags +faststart -f mp4 \"{tmp}\"";
        }

        private static async Task<(bool ok, double cpu)> RunFfmpegAsync(string ff, string args, Job j, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(ff, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi);
            if (p == null) return (false, 0);
            j.Proc = p;
            try { p.PriorityClass = j.Hover ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Idle; } catch { }
            using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
            var outT = p.StandardOutput.ReadToEndAsync();
            string err = await p.StandardError.ReadToEndAsync().ConfigureAwait(false);
            await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            try { await outT.ConfigureAwait(false); } catch { }
            double cpu = 0; try { cpu = p.TotalProcessorTime.TotalSeconds; } catch { }
            j.Proc = null;
            if (p.ExitCode != 0 && !ct.IsCancellationRequested)
                DiagLog.Line("HOVER", "ffmpeg exit " + p.ExitCode + ": " + (err.Length > 240 ? err.Substring(err.Length - 240) : err).Trim());
            return (p.ExitCode == 0 && !ct.IsCancellationRequested, cpu);
        }
    }
}
