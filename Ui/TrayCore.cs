// The always-on heart of Sparta Clips. Runs as the ApplicationContext on the STA/message-pump thread with NO WebView2
// resident: it owns the ClipRecorder engine, the low-level hotkey hook, the instant-replay arming policy and the tray
// icon. The WebView2 window (MainForm) is created lazily on "Open" and disposed on close (releaseUiOnClose), so the
// idle footprint is just this + the (optional) replay ring buffer. There is no game launcher to arm replay for us, so
// the arming policy ("always" while running, or "game" = only when a fullscreen game is foreground) lives here.
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpartaClips
{
    internal sealed class TrayCore : ApplicationContext
    {
        public static TrayCore? Instance { get; private set; }
        // Set by the bridge while the UI is open so recorder events also reach JS (window.onCapture); null otherwise.
        public static Action<string, string>? WebSink;

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
        [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }

        private readonly NotifyIcon _tray;
        private readonly Control _ui = new();   // hidden marshaling sink so background recorder events can hit the UI thread
        private MainForm? _win;
        private string _armPolicy = "always";
        private bool _replayEnabled = true;   // "instant replay" master toggle; the JS settings push it via SetReplayEnabled
        private System.Windows.Forms.Timer? _gameWatch;
        private long _lastRecFire, _lastRepFire;

        public bool Quitting { get; private set; }

        public TrayCore(bool startHidden)
        {
            Instance = this;
            var _ = _ui.Handle;   // force-create the handle on this (message-pump) thread for marshaling

            AppConfig.ApplyEngineSettings();   // push saved capture prefs to the engine so hotkey recording works pre-UI
            try { EditorControlServer.StartIfEnabled(); } catch { }   // "Allow Claude to control the editor" (off by default)
            System.Threading.Tasks.Task.Run(() => { try { EditorJobs.Start(); } catch { } });   // editor render queue: resume unfinished exports

            // Recorder → native toast (ALWAYS, so failures reach the user with no window open — the whole tray-first premise)
            // + JS (when a window is open). Owned here, not the bridge, so it fires tray-only.
            ClipRecorder.BreakerRecovered += () => Toast(ToastKind.Success, "Instant replay is back", "The graphics driver is responding again");
            // A replay save that found the buffer dead → restart now rather than at the next 2-minute check.
            ClipRecorder.ReplayBroken += () => { try { _ui.BeginInvoke(new Action(() => { if (!Quitting && !_recycling) DeadReplayCheck(urgent: true); })); } catch { } };
            ClipRecorder.Notify = (ev, json) =>
            {
                try
                {
                    // "saving" fires the instant the hotkey lands (with the chime) → the toast morphs into "saved" when the
                    // clip is actually on disk. before: nothing visible until the save + AV1 conversion finished.
                    if      (ev == "saving")    Toast(ToastKind.Busy,    "Saving replay…", "Last " + ClipRecorder.ReplayLenSeconds + " seconds");
                    else if (ev == "saved")     Toast(ToastKind.Success, SavedTitle(json), SavedDetail(json));
                    else if (ev == "recfail")   Toast(ToastKind.Error,   "Recording failed", JsonField(json, "reason") ?? "Try again in a moment");
                    else if (ev == "trimfail")  Toast(ToastKind.Error,   "Couldn't save the replay", "Try again in a moment");
                    else if (ev == "noreplay")  Toast(ToastKind.Warning, "Nothing to save yet", "Instant replay isn't running");
                    else if (ev == "replaybroken") Toast(ToastKind.Error, "Instant replay stopped recording", "Restarting it now. It will be ready again in a few seconds");
                    else if (ev == "pinwaiting") Toast(ToastKind.Warning, "Nothing to save yet", "Instant replay is waiting for " + (JsonField(json, "app") ?? "your pinned app") + " to open");
                    else if (ev == "gpusafe") Toast(ToastKind.Warning, "Recording switched to the CPU", "The graphics driver's video encoder failed. Sparta Clips stays off it until Windows restarts");
                    else if (ev == "gpupaused") Toast(ToastKind.Warning, "Instant replay paused", "The graphics driver stopped responding. Retrying in " + (JsonField(json, "minutes") ?? "a few") + " min, or use Retry in the tray menu");
                    else if (ev == "av1fail")   Toast(ToastKind.Warning, "Saved as H.264", "AV1 conversion failed, but your clip is safe");
                    else if (ev == "micfail")   Toast(ToastKind.Error,   "Microphone unavailable", "Check Windows microphone privacy settings");
                    else if (ev == "disklow")   Toast(ToastKind.Warning, "Disk almost full", "Recording stopped and saved");
                    else if (ev == "marked")    Toast(ToastKind.Success, "Moment marked", "Bookmark added at this point");
                    else if (ev == "marknorec") Toast(ToastKind.Warning, "Not recording", "Start a recording to mark moments");
                    else if (ev == "state" && json != null)
                    {   // in-game "● REC m:ss" overlay follows the recording state (gated by the settings toggle)
                        if (json.Contains("\"recording\":true")) { if (AppConfig.OverlayEnabled()) _ui.BeginInvoke(new Action(ClipStatusOverlay.Start)); }
                        else if (json.Contains("\"recording\":false")) _ui.BeginInvoke(new Action(ClipStatusOverlay.Stop));
                    }
                }
                catch { }
                // Re-arm the instant-replay ring after a manual recording that had suspended it (Done posts recording:false).
                try
                {
                    if (_suspendedForRecord && ev == "state" && json != null && json.Contains("\"recording\":false"))
                    {
                        _suspendedForRecord = false;
                        _ui.BeginInvoke(new Action(ApplyArmPolicy));
                    }
                }
                catch { }
                try { HoverPreview.OnRecorderEvent(ev, json); } catch { }   // saves pause the preview warmer; a saved clip is warmed first
                try { WebSink?.Invoke(ev, json ?? "{}"); } catch { }
            };

            InstallHotkeys();

            _armPolicy = AppConfig.ArmPolicy();
            StartAutoRecordWatch();
            _replayEnabled = AppConfig.ReplayEnabled();
            if (AppConfig.AutoHighlight()) HighlightCoordinator.Enabled = true;
            ApplyArmPolicy();

            _tray = BuildTray();

            // Pre-warm the AV1 capability probes off-thread (MFT enumeration + `ffmpeg -encoders`, worst-case seconds).
            // The results are cached, so the UI's synchronous HasHardwareAv1 bridge call later returns instantly instead
            // of blocking the message pump — which also hosts the LL keyboard hook (a stall risks OS hook eviction).
            Task.Run(() => { try { bool warm = HardwareAv1.Available; warm |= Av1Transcoder.HasHardwareAv1(); } catch { } });
            Task.Run(ClipRecorder.RequestBorderlessCaptureAsync);   // hide the Win11 yellow capture border (before the first capture rolls)
            HoverPreview.Start();   // gallery hover previews: warms the cache in the background, never over a game

            if (!startHidden) OpenWindow(null);
            else ShowFirstRunTrayHint();   // silent launch → tell the user (once) it's alive in the tray

            StartUpdateChecks();
            if (Array.Exists(Environment.GetCommandLineArgs(), a => string.Equals(a, "--recovered", StringComparison.OrdinalIgnoreCase)))
            {
                var t = new System.Windows.Forms.Timer { Interval = 2500 };
                t.Tick += (s, e) => { t.Stop(); t.Dispose(); Toast(ToastKind.Warning, "Sparta Clips restarted", "It stopped unexpectedly. Instant replay is running again"); };
                t.Start();
            }
            if (Array.Exists(Environment.GetCommandLineArgs(), a => string.Equals(a, "--recycled-replay", StringComparison.OrdinalIgnoreCase)))
            {
                var t = new System.Windows.Forms.Timer { Interval = 2500 };
                t.Tick += (s, e) => { t.Stop(); t.Dispose(); Toast(ToastKind.Success, "Instant replay is back", "It had stopped recording, so Sparta Clips restarted it"); };
                t.Start();
            }
            if (JustUpdated)
            {
                var t = new System.Windows.Forms.Timer { Interval = 2500 };
                t.Tick += (s, e) => { t.Stop(); t.Dispose(); Toast(ToastKind.Success, "Sparta Clips updated", "Now on version " + AppUpdater.VersionText(AppUpdater.Current)); };
                t.Start();
            }
        }

        // ── Self-update (AppUpdater + UpdatePrompt) ──
        // Launched by the installer after an update ("--updated") → a one-time "updated" notice (native toast + the web UI).
        public static readonly bool JustUpdated = Array.Exists(Environment.GetCommandLineArgs(), a => string.Equals(a, "--updated", StringComparison.OrdinalIgnoreCase));
        private System.Windows.Forms.Timer? _updTimer;
        private ReleaseInfo? _pendingUpdate;          // found, waiting for a moment when no game/recording is up front
        private DateTime _nextUpdCheck = DateTime.UtcNow.AddSeconds(40);
        private bool _updBusy;
        private void StartUpdateChecks()
        {
            System.Threading.Tasks.Task.Run(AppUpdater.CleanupDownloads);
            _updTimer = new System.Windows.Forms.Timer { Interval = 30000 };
            _updTimer.Tick += (s, e) => UpdateTick();
            _updTimer.Start();
        }
        private async void UpdateTick()
        {
            if (_pendingUpdate != null) { TryShowUpdate(); return; }
            if (_updBusy || DateTime.UtcNow < _nextUpdCheck) return;
            _nextUpdCheck = DateTime.UtcNow.AddHours(6);
            if (!AppConfig.AutoUpdate() || !AppUpdater.IsInstalledCopy) return;   // a portable/dev copy never updates itself
            _updBusy = true;
            try
            {
                var r = await AppUpdater.FetchLatestAsync();
                if (r != null && r.Version > AppUpdater.Current && AppUpdater.ShouldOffer(r))
                {
                    try { DiagLog.Line("UPDATE", "available: " + AppUpdater.VersionText(r.Version)); } catch { }
                    _pendingUpdate = r; _ui.BeginInvoke(new Action(TryShowUpdate));   // UI thread, whatever the await resumed on
                }
            }
            catch { }
            finally { _updBusy = false; }
        }
        // Never pop over a game or during a recording — wait (re-tried every 30 s) until the user is back on the desktop.
        private bool _updDeferLogged;
        private void TryShowUpdate()
        {
            if (_pendingUpdate == null || Quitting) return;
            if (UpdatePrompt.IsOpen) { _pendingUpdate = null; return; }
            if (ClipRecorder.IsRecording || ForegroundIsFullscreenGame())
            {
                if (!_updDeferLogged) { _updDeferLogged = true; try { DiagLog.Line("UPDATE", "prompt waits — " + (ClipRecorder.IsRecording ? "recording" : "fullscreen game in front")); } catch { } }
                return;
            }
            var r = _pendingUpdate; _pendingUpdate = null; _updDeferLogged = false;
            // Shown on top but WITHOUT taking focus — whatever the user is typing/playing in keeps the keyboard.
            try { UpdatePrompt.ShowFor(r, WindowIsOpen, activate: false); DiagLog.Line("UPDATE", "prompt shown"); }
            catch (Exception ex) { try { DiagLog.Line("UPDATE", "prompt failed: " + ex); } catch { } }
        }
        // Stricter than ForegroundIsGame for the update prompt: an ordinary MAXIMIZED window (browser, Parsec, an
        // editor) reports a rect covering the whole monitor when that monitor has no taskbar — that's not a game.
        // Borderless-fullscreen / exclusive games have no caption and aren't "zoomed".
        private bool ForegroundIsFullscreenGame()
        {
            if (!ForegroundIsGame()) return false;
            try
            {
                IntPtr fg = GetForegroundWindow();
                bool caption = (GetWindowLong(fg, -16 /*GWL_STYLE*/) & 0x00C00000 /*WS_CAPTION*/) == 0x00C00000;
                return !(IsZoomed(fg) && caption);
            }
            catch { return true; }
        }
        private bool WindowIsOpen() => _win != null && !_win.IsDisposed && _win.Visible;

        /// <summary>"Check now" (settings / tray). Reports {state: checking|uptodate|available|dev|error, latest} to
        /// report (the web UI) — or as a toast when null (tray). An available update opens the prompt right away
        /// (skip/snooze don't apply to a manual check).</summary>
        public void CheckForUpdatesNow(Action<string>? report)
        {
            _ui.BeginInvoke(new Action(async () =>
            {
                void Say(string state, string latest = "") { try { report?.Invoke(Newtonsoft.Json.JsonConvert.SerializeObject(new { state, latest })); } catch { } }
                if (_updBusy) return;
                _updBusy = true; Say("checking");
                try
                {
                    var r = await AppUpdater.FetchLatestAsync();
                    string cur = AppUpdater.VersionText(AppUpdater.Current);
                    if (r == null) { Say("error"); if (report == null) Toast(ToastKind.Warning, "Couldn't check for updates", "Check your connection and try again"); }
                    else if (r.Version <= AppUpdater.Current) { Say("uptodate", AppUpdater.VersionText(r.Version)); if (report == null) Toast(ToastKind.Success, "You're up to date", "Sparta Clips " + cur); }
                    else if (!AppUpdater.IsInstalledCopy) { Say("dev", AppUpdater.VersionText(r.Version)); if (report == null) Toast(ToastKind.Warning, "Version " + AppUpdater.VersionText(r.Version) + " is out", "This copy isn't installed. Get it from GitHub"); }
                    else { Say("available", AppUpdater.VersionText(r.Version)); UpdatePrompt.ShowFor(r, WindowIsOpen, activate: true); }
                }
                catch (Exception ex) { Say("error"); try { DiagLog.Line("UPDATE", "manual check failed: " + ex.Message); } catch { } }
                finally { _updBusy = false; }
            }));
        }

        // One-time balloon on the first tray/autostart launch so a silent start doesn't feel like the app "did nothing".
        private void ShowFirstRunTrayHint()
        {
            try
            {
                string marker = System.IO.Path.Combine(AppConfig.Dir, ".trayhint");
                if (System.IO.File.Exists(marker)) return;
                System.IO.Directory.CreateDirectory(AppConfig.Dir);
                System.IO.File.WriteAllText(marker, "1");
                _tray.BalloonTipTitle = "Sparta Clips is running";
                _tray.BalloonTipText  = "Recording in the background. Right-click the tray icon for options, or double-click to open.";
                _tray.ShowBalloonTip(6000);
            }
            catch { }
        }

        // First time the window's X is used: a balloon from the tray icon itself, so the user sees the app is still there.
        public void ShowClosedToTrayHintOnce()
        {
            _ui.BeginInvoke(new Action(() =>
            {
                try
                {
                    string marker = System.IO.Path.Combine(AppConfig.Dir, ".closehint");
                    if (System.IO.File.Exists(marker)) return;
                    System.IO.Directory.CreateDirectory(AppConfig.Dir);
                    System.IO.File.WriteAllText(marker, "1");
                    _tray.BalloonTipTitle = "Sparta Clips is still running";
                    _tray.BalloonTipText  = "It's in the tray by the clock (under ^ if hidden), still saving instant replays. Right-click the icon to quit.";
                    _tray.ShowBalloonTip(7000);
                }
                catch { }
            }));
        }

        // ── Tray icon + menu ──
        private NotifyIcon BuildTray()
        {
            Icon icon;
            try { icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? Application.ExecutablePath) ?? SystemIcons.Application; }
            catch { icon = SystemIcons.Application; }

            var menu = new ContextMenuStrip();
            var open   = new ToolStripMenuItem("Open Sparta Clips", null, (s, e) => OpenWindow(null)) { Font = new Font(menu.Font, FontStyle.Bold) };
            var settings = new ToolStripMenuItem("Settings…", null, (s, e) => OpenWindow("settings"));
            var record = new ToolStripMenuItem("Start recording", null, (s, e) => FireRecordToggle());
            var replay = new ToolStripMenuItem("Save replay", null, (s, e) => FireSaveReplay());
            var armed  = new ToolStripMenuItem("Instant replay armed", null, (s, e) => ToggleArmManual());
            var update = new ToolStripMenuItem("Check for updates", null, (s, e) => CheckForUpdatesNow(null));
            var quit   = new ToolStripMenuItem("Quit Sparta Clips", null, (s, e) => QuitApp());
            // Shown while the replay buffer is paused after a GPU fault: retry right away (in a fresh process).
            var retry  = new ToolStripMenuItem("Retry instant replay (paused after a GPU fault)", null, (s, e) =>
            {
                ClipRecorder.BreakerRetryNow();
                if (!ClipRecorder.IsRecording) RecycleApp("the user asked to retry instant replay after a GPU fault", "gpuretry");
            }) { Visible = false };
            menu.Items.AddRange(new ToolStripItem[] { open, settings, new ToolStripSeparator(), record, replay, armed, retry, new ToolStripSeparator(), update, quit });
            menu.Opening += (s, e) =>
            {
                try
                {
                    record.Text = ClipRecorder.IsRecording ? "Stop recording" : _waitApp.Length > 0 ? "Stop waiting for " + _waitApp : "Start recording";
                    armed.Checked = ClipRecorder.IsReplayArmed;
                    replay.Enabled = ClipRecorder.IsReplayArmed;
                    retry.Visible = !ClipRecorder.IsReplayArmed && ClipRecorder.Breaker != null;
                }
                catch { }
            };

            var tray = new NotifyIcon { Icon = icon, Text = "Sparta Clips", Visible = true, ContextMenuStrip = menu };
            tray.DoubleClick += (s, e) => OpenWindow(null);
            return tray;
        }

        // ── Lazy WebView2 window ──
        public void OpenWindow(string? view)
        {
            _ui.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (_win == null || _win.IsDisposed) { _win = new MainForm(); _win.Show(); }
                    else if (!_win.Visible) _win.Show();
                    _win.WindowState = FormWindowState.Normal;
                    _win.Activate();
                    _win.NavigateView(view);   // deferred until the page is ready for a freshly-created window
                }
                catch (Exception ex) { try { DiagLog.Line("UI", "open err: " + ex.Message); } catch { } }
            }));
        }
        // Called by MainForm when it closes under releaseUiOnClose so the next open builds fresh.
        public void OnWindowReleased() { _win = null; }

        public void QuitApp()
        {
            Quitting = true;
            Watchdog.MarkCleanExit();   // a deliberate quit — the watchdog must not bring the app back
            try { EditorProjectStore.Flush(); EditorControlServer.Stop(); EditorJobs.Stop(); } catch { }   // pending editor autosave; a running export goes back to the queue
            try { ClipHotkeyHook.Uninstall(); } catch { }
            try { _gameWatch?.Stop(); _gameWatch?.Dispose(); } catch { }
            try { _updTimer?.Stop(); _updTimer?.Dispose(); } catch { }
            // Finalize an in-progress MANUAL recording first — before: only the replay ring was disarmed, so quitting
            // mid-record tore the process down around an unfinalized MP4 (no moov → unplayable) + partial sidecars.
            try { ClipRecorder.StopAndWait(4000); } catch { }
            // Then wait (bounded) for the ring to flush. Run on the pool + Wait so the inner awaits don't resume on
            // this UI thread (which we're blocking).
            try { Task.Run(async () => { try { await ClipRecorder.DisarmAsync(); } catch { } }).Wait(2500); } catch { }
            try { _win?.Close(); } catch { }
            try { _tray.Visible = false; _tray.Dispose(); } catch { }
            ExitThread();
        }

        // ── Hotkeys (LL keyboard hook — fires even over a fullscreen anti-cheat game) ──
        private void InstallHotkeys()
        {
            var (rm, rv, pm, pv, mm, mv, am, av) = AppConfig.Hotkeys();
            ClipHotkeyHook.Configure(rm, rv, pm, pv, mm, mv, am, av, FireRecordToggle, FireSaveReplay, FireMarkMoment, FirePauseToggle);
            if (!ClipHotkeyHook.Install()) Toast(ToastKind.Warning, "Hotkeys unavailable", "Try running Sparta Clips as administrator");
        }
        private void Toast(ToastKind kind, string title, string sub) { try { _ui.BeginInvoke(new Action(() => ClipToast.Show(kind, title, sub))); } catch { } }
        private static string? JsonField(string? json, string key)
        {
            try { return string.IsNullOrEmpty(json) ? null : (string?)Newtonsoft.Json.Linq.JObject.Parse(json)[key]; } catch { return null; }
        }
        // "Game_20.10.2026.17.03_replay.mp4" → "Replay saved" / "Game · 30 s"
        private static string SavedTitle(string? json)
        {
            string n = JsonField(json, "name") ?? "";
            return n.Contains("_replay", StringComparison.OrdinalIgnoreCase) ? "Replay saved" : "Clip saved";
        }
        private static string SavedDetail(string? json)
        {
            string n = System.IO.Path.GetFileNameWithoutExtension(JsonField(json, "name") ?? "");
            var m = System.Text.RegularExpressions.Regex.Match(n, @"^(.*)_\d{2}\.\d{2}\.\d{4}\.\d{2}\.\d{2}");
            string game = (m.Success ? m.Groups[1].Value : n).Replace('_', ' ').Trim();
            bool replay = n.Contains("_replay", StringComparison.OrdinalIgnoreCase);
            // The real clip length (a replay right after switching windows is shorter than the replay setting).
            double secs = 0;
            try { string? full = ClipLibrary.PathOf(JsonField(json, "name") ?? ""); if (full != null) secs = ClipLibrary.Mp4DurationSeconds(full); } catch { }
            string len = secs >= 60 ? $"{(int)secs / 60}:{(int)secs % 60:00}" : secs > 0 ? Math.Max(1, (int)Math.Round(secs)) + " s" : ClipRecorder.ReplayLenSeconds + " s";
            return (game.Length > 0 ? game + "  ·  " : "") + (replay || secs > 0 ? len : "");
        }
        // Rebind from the settings UI; persisted by the web layer into config.json (state). Returns whether the hook is active.
        public bool SetClipHotkeys(uint recMods, uint recVk, uint repMods, uint repVk, uint markMods, uint markVk, uint pauseMods, uint pauseVk)
        {
            try { ClipHotkeyHook.Configure(recMods, recVk, repMods, repVk, markMods, markVk, pauseMods, pauseVk, FireRecordToggle, FireSaveReplay, FireMarkMoment, FirePauseToggle); return ClipHotkeyHook.Install(); }
            catch { return false; }
        }
        // Pause / resume hotkey -> the running manual capture (no-op when nothing is recording).
        private long _lastPauseFire;
        public void FirePauseToggle()
        {
            long now = Environment.TickCount64; if (now - _lastPauseFire < 400) return; _lastPauseFire = now;
            Task.Run(() => { try { if (ClipRecorder.IsRecording) ClipRecorder.TogglePause(); } catch { } });
        }
        // Mark-a-moment hotkey → bookmark the running recording (no-op with a toast if nothing is recording).
        private long _lastMarkFire;
        public void FireMarkMoment()
        {
            long now = Environment.TickCount64; if (now - _lastMarkFire < 400) return; _lastMarkFire = now;
            Task.Run(() => { try { ClipRecorder.MarkMoment(); } catch { } });
        }
        // Manual record must not silently no-op while the instant-replay ring owns the device (the default config).
        // Suspend the ring → record → re-arm on stop (via the Notify recording:false hook above).
        private bool _suspendedForRecord;
        public void FireRecordToggle()
        {
            long now = Environment.TickCount64; if (now - _lastRecFire < 800) return; _lastRecFire = now;
            if (ClipRecorder.IsRecording || _waitApp.Length > 0) StopManualRecord(); else StartManualRecord();
        }

        // ── Wait for the pinned app: Start with a pinned window whose program is closed → wait for it to open, then record
        //    it automatically (before: Start fell back to capturing the whole desktop). Instant replay keeps running while
        //    waiting; Stop / the record hotkey / changing the capture source cancels. UI thread owns the state. ──
        private volatile string _waitApp = "";
        private System.Windows.Forms.Timer? _waitTimer;
        private int _waitSeen;
        public string WaitingForApp => _waitApp;
        private void BeginWaitForApp(string app)
        {
            _ui.BeginInvoke(new Action(() =>
            {
                if (_waitApp.Length > 0 || ClipRecorder.IsRecording) return;
                _waitApp = app; _waitSeen = 0;
                _waitTimer?.Dispose();
                _waitTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                _waitTimer.Tick += (s, e) => WaitTick();
                _waitTimer.Start();
                DiagLog.Line("CLIP", "manual capture: waiting for " + app + " to open");
                ClipRecorder.RaiseNotify("state", Newtonsoft.Json.JsonConvert.SerializeObject(new { recording = false, waiting = app }));
                Toast(ToastKind.Warning, "Waiting for " + app, "Recording starts as soon as it opens");
            }));
        }
        private void WaitTick()
        {
            if (_waitApp.Length == 0) { EndWait(null); return; }
            if (ClipRecorder.IsRecording) { EndWait(null); return; }   // something else started a recording
            if (!string.Equals(ClipRecorder.PinnedApp, _waitApp, StringComparison.OrdinalIgnoreCase))
            { EndWait("Capture source changed"); return; }               // the user picked another source → don't record by surprise
            if (ClipRecorder.MissingPinnedApp().Length > 0) { _waitSeen = 0; return; }
            if (++_waitSeen < 2) return;                                 // window is up — give it ~1 s to finish appearing (splash/first frame)
            string app = _waitApp;
            EndWait(null, notify: false);
            DiagLog.Line("CLIP", "manual capture: " + app + " opened -> recording");
            Toast(ToastKind.Success, "Recording " + app, "Started automatically when it opened");
            StartManualRecord();
        }
        private void EndWait(string? cancelledReason, bool notify = true)
        {
            try { _waitTimer?.Stop(); _waitTimer?.Dispose(); } catch { }
            _waitTimer = null;
            bool was = _waitApp.Length > 0; _waitApp = "";
            if (!was || !notify) return;
            ClipRecorder.RaiseNotify("state", "{\"recording\":false}");
            if (cancelledReason != null) Toast(ToastKind.Warning, "Stopped waiting", cancelledReason);
        }
        // Explicit start / stop (the source picker's manual-capture buttons + the title-bar Record button). Unlike the
        // toggle these can't flip the wrong way on a double click, and START works while the instant-replay ring is
        // armed: the ring is suspended for the recording and re-armed when it ends (Done → recording:false → above).
        private int _startingRecord;
        public void StartManualRecord()
        {
            if (ClipRecorder.IsRecording || _waitApp.Length > 0) return;
            string missing = ClipRecorder.MissingPinnedApp();
            if (missing.Length > 0) { BeginWaitForApp(missing); return; }
            if (System.Threading.Interlocked.Exchange(ref _startingRecord, 1) == 1) return;
            Task.Run(async () =>
            {
                try
                {
                    if (ClipRecorder.IsReplayArmed) { _suspendedForRecord = true; await ClipRecorder.DisarmAsync(); }
                    if (!ClipRecorder.Start(ClipRecorder.LastGameName) && _suspendedForRecord)
                    { _suspendedForRecord = false; _ui.BeginInvoke(new Action(ApplyArmPolicy)); }   // start failed → restore the ring
                }
                catch { }
                finally { System.Threading.Volatile.Write(ref _startingRecord, 0); }
            });
        }
        // ── Auto-record chosen games (settings.autoRecord + autoRecordGames): when a listed game's window has been up
        //    for a few seconds, record THAT window; when the game's process exits, stop + save. Pressing Stop on an
        //    auto recording is respected — that game isn't re-recorded until it's closed and launched again. A manual
        //    recording already running is never interrupted. UI-thread timer. ──
        private System.Windows.Forms.Timer? _autoTimer;
        private volatile string _autoRec = "";       // exe being auto-recorded
        private string _autoSuppressed = "";         // user stopped it / it failed — skip until that game closes
        private string _autoCand = ""; private IntPtr _autoCandHwnd; private int _autoSeen, _autoGone;
        private void StartAutoRecordWatch()
        {
            _autoTimer = new System.Windows.Forms.Timer { Interval = 1500 };
            _autoTimer.Tick += (s, e) => AutoTick();
            _autoTimer.Start();
            _memTimer = new System.Windows.Forms.Timer { Interval = 30_000 };
            _memTimer.Tick += (s, e) => MemoryGuardTick();
            _memTimer.Start();
            // Fast emergency check on a POOL thread (the UI thread may itself be blocked behind the wedged encoder).
            _surgeTimer = new System.Threading.Timer(_ => SurgeTick(), null, 2000, 2000);
        }

        // ── Encoder-stall memory surge ──
        // 2026-11-29: the GPU encoder stopped taking frames and the app went 0.85 → 8 GB in about a minute (inside AMD's
        // encoder, not a queue the recorder library lets us cap — its throttling is already on), on a PC that was already
        // short of RAM; a minute later the whole GPU hung. The 30 s stuck-recorder timeout + the polite "safe moment"
        // recycle were far too slow for that. Now: private memory above SurgeFloor that grew by SurgeJump within the
        // last minute = an encoder runaway → end the process at once (the only thing that returns that memory) and let
        // the watchdog relaunch it. The replay buffer is already lost at that point; this just stops it eating the PC.
        private System.Threading.Timer? _surgeTimer;
        internal static long SurgeFloor = 3L << 30, SurgeJump = 1536L << 20;   // not const: tests lower them
        private readonly System.Collections.Generic.Queue<(DateTime t, long b)> _memHist = new();
        private int _surgeFired;
        // ── GPU-fault retry ──
        // ClipRecorder pauses the replay buffer after a GPU fault (state on disk). When the wait is over, retry ONLY if a
        // test D3D11 device can be created (else wait another minute), and retry in a FRESH process (a recycle) so no
        // D3D/AMF object from the failed one survives. Not while recording / converting / the window is in front.
        private DateTime _nextBreakerCheck;
        private int _breakerBusy;
        private void BreakerTick()
        {
            if (DateTime.UtcNow < _nextBreakerCheck) return;
            _nextBreakerCheck = DateTime.UtcNow.AddSeconds(5);
            if (ClipRecorder.Breaker is not { } b || DateTime.UtcNow < b.until || ClipRecorder.IsReplayArmed) return;
            if (System.Threading.Interlocked.Exchange(ref _breakerBusy, 1) != 0) return;
            try
            {
                if (ClipRecorder.IsRecording || FfmpegRunning()) return;
                if (!ClipRecorder.ProbeGpu())
                {
                    DiagLog.Line("APP", "GPU-fault retry: a test graphics device still can't be created — waiting 60 s more");
                    ClipRecorder.BreakerDefer(TimeSpan.FromSeconds(60));
                    return;
                }
                _ui.BeginInvoke(new Action(() =>
                {
                    if (Quitting || _recycling || WindowIsForeground()) return;
                    RecycleApp("retrying instant replay after a GPU fault (test device OK, level " + b.level + ")", "gpuretry");
                }));
            }
            finally { System.Threading.Volatile.Write(ref _breakerBusy, 0); }
        }

        private void SurgeTick()
        {
#if CDP_HOOK
            try
            {
                string gf = System.IO.Path.Combine(AppConfig.Dir, ".test-gpufault");
                if (System.IO.File.Exists(gf)) { System.IO.File.Delete(gf); ClipRecorder.TestInjectGpuFault(); }
            }
            catch { }
#endif
            try { if (!Quitting && !_recycling) BreakerTick(); } catch (Exception ex) { try { DiagLog.Line("APP", "breaker tick err: " + ex.Message); } catch { } }
            if (Quitting || _recycling || _surgeFired != 0) return;
            try
            {
#if CDP_HOOK
                // Test hook: ".test-surge" makes a real native surge — 1.7 GB allocated + touched over ~6 s, floor lowered.
                string sp = System.IO.Path.Combine(AppConfig.Dir, ".test-surge");
                if (System.IO.File.Exists(sp))
                {
                    System.IO.File.Delete(sp); SurgeFloor = 1L << 30; DiagLog.Line("APP", "test: native memory surge");
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        for (int k = 0; k < 17; k++)
                        {
                            IntPtr blk = System.Runtime.InteropServices.Marshal.AllocHGlobal(100 << 20);
                            for (long o = 0; o < (100 << 20); o += 4096) System.Runtime.InteropServices.Marshal.WriteByte(blk, (int)o, 1);
                            System.Threading.Thread.Sleep(350);
                        }
                    });
                }
#endif
                long priv; using (var me = System.Diagnostics.Process.GetCurrentProcess()) priv = me.PrivateMemorySize64;
                var now = DateTime.UtcNow;
                lock (_memHist)
                {
                    _memHist.Enqueue((now, priv));
                    while (_memHist.Count > 0 && now - _memHist.Peek().t > TimeSpan.FromSeconds(60)) _memHist.Dequeue();
                    long low = long.MaxValue; foreach (var h in _memHist) low = Math.Min(low, h.b);
                    if (priv < SurgeFloor || priv - low < SurgeJump) return;
                    if (System.Threading.Interlocked.Exchange(ref _surgeFired, 1) != 0) return;
                    DiagLog.Line("APP", "memory surge: " + (low >> 20) + " MB -> " + (priv >> 20) + " MB within a minute (the GPU encoder stopped taking frames) — restarting the app now to release it");
                }
                _recycling = true; Quitting = true;
                GpuSafeMode.Enter("the GPU encoder stopped taking frames");   // the relaunched app must not walk straight back into it
                Watchdog.MarkRecycle("replay");
                try { ClipHotkeyHook.Uninstall(); } catch { }
                try { _ui.BeginInvoke(new Action(() => { try { _tray.Visible = false; } catch { } })); } catch { }
                System.Threading.Thread.Sleep(300);   // let the tray icon go (best effort — the UI thread may be stuck)
                try { DiagLog.Line("APP", "recycle: exiting"); } catch { }
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            }
            catch (Exception ex) { try { DiagLog.Line("APP", "surge guard err: " + ex.Message); } catch { } }
        }

        // ── Memory guard ──
        // A recorder whose GPU encoder wedges can't be freed in-process (ClipRecorder.NativeStuckSince): 2026-11-15 one
        // stuck AMD H.264 encoder pinned a 4 GB block and the tray app sat at 5 GB for hours. The cure is a fresh process,
        // so recycle — but only at a moment the user can't lose anything: no manual recording, no replay save/rotation,
        // no ffmpeg job (export/trim/AV1), the window closed, and not while the buffer is capturing a game (that would
        // drop up to a minute of replay history). Past HardLimit the game condition is waived.
        private System.Windows.Forms.Timer? _memTimer;
        internal static long SoftLimit = 2L << 30, HardLimit = 6L << 30;   // not const: the recycle test lowers them
        private bool _recycling;
        private readonly DateTime _started = DateTime.Now;
        private void MemoryGuardTick()
        {
            if (Quitting || _recycling) return;
            try
            {
#if CDP_HOOK
                // Test hook (-TestHooks builds only): a ".test-stuck" file stands in for a wedged encoder.
                string probe = System.IO.Path.Combine(AppConfig.Dir, ".test-stuck");
                if (System.IO.File.Exists(probe)) { System.IO.File.Delete(probe); ClipRecorder.NativeStuckSince ??= DateTime.UtcNow; DiagLog.Line("APP", "test: recorder marked stuck"); }
                // ".test-deadreplay" = the buffer has been failing for 3 min; ".test-deadsave" = failing now + a replay save.
                string dead = System.IO.Path.Combine(AppConfig.Dir, ".test-deadreplay"), deadSave = System.IO.Path.Combine(AppConfig.Dir, ".test-deadsave");
                if (System.IO.File.Exists(dead)) { System.IO.File.Delete(dead); ClipRecorder.ReplayFailingSince = DateTime.UtcNow.AddMinutes(-3); DiagLog.Line("APP", "test: replay marked dead"); }
                if (System.IO.File.Exists(deadSave)) { System.IO.File.Delete(deadSave); ClipRecorder.ReplayFailingSince = DateTime.UtcNow; DiagLog.Line("APP", "test: dead replay + save"); _ = ClipRecorder.SaveReplayAsync(); return; }
#endif
                if (DeadReplayCheck(urgent: false)) return;
                long priv; int handles; using (var me = System.Diagnostics.Process.GetCurrentProcess()) { priv = me.PrivateMemorySize64; handles = me.HandleCount; }
                bool stuck = ClipRecorder.NativeStuckSince != null;
                // Every recorder leaves ~45 handles behind (measured, ScreenRecorderLib 6.6.0 and 7.0.1 alike): at one per
                // 2-minute segment that is ~30,000 a day of recording — recycle long before it matters.
                bool leaky = handles > 60_000;
                if (leaky && !ClipRecorder.IsRecording && !ClipRecorder.ReplayBusy && !WindowIsOpen() && !FfmpegRunning() && !ClipRecorder.CapturingWindow
                    && DateTime.Now - _started > TimeSpan.FromMinutes(10))
                { RecycleApp("handle count grew to " + handles); return; }
                if (!stuck && priv < SoftLimit) return;
                // Memory alone never recycles a young process (no restart loop if a session is legitimately big).
                if (!stuck && DateTime.Now - _started < TimeSpan.FromMinutes(10)) return;
                if (ClipRecorder.IsRecording || ClipRecorder.ReplayBusy || WindowIsOpen() || FfmpegRunning()) return;
                if (ClipRecorder.CapturingWindow && priv < HardLimit) return;
                RecycleApp((stuck ? "a recorder got stuck in the GPU encoder" : "memory grew") + ", using " + (priv >> 20) + " MB");
            }
            catch (Exception ex) { try { DiagLog.Line("APP", "memory guard err: " + ex.Message); } catch { } }
        }
        // ── Dead replay buffer ──
        // 2026-11-15: the pinned game closed and from then on every new buffer recorder in THIS process failed
        // ("Failed to initialize DirectX", ~1,700 times over 14 h) while a fresh process recorded at once — so every
        // replay save failed. A buffer that has not recorded for 2 minutes (or a save that finds it dead) recycles the
        // app. Never during a manual recording / ffmpeg job or while the user is looking at the window (a window open in
        // the background just closes; the tray reopens it). At most once per 20 min, so a truly missing display (all
        // monitors off) can't restart-loop.
        private bool DeadReplayCheck(bool urgent)
        {
            var since = ClipRecorder.ReplayFailingSince;
            if (since == null || !ClipRecorder.IsReplayArmed) return false;
            if (!urgent && DateTime.UtcNow - since.Value < TimeSpan.FromMinutes(2)) return false;
            if (ClipRecorder.IsRecording || FfmpegRunning() || WindowIsForeground()) return false;
            string stamp = System.IO.Path.Combine(AppConfig.Dir, ".replay-recycled");
            try
            {
                if (System.IO.File.Exists(stamp) && DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(stamp) < TimeSpan.FromMinutes(20))
                {
                    if (!_deadReplayHeld) DiagLog.Line("APP", "replay buffer is dead but the app already restarted for that < 20 min ago — leaving it");
                    _deadReplayHeld = true;
                    return false;
                }
                System.IO.File.WriteAllText(stamp, DateTime.UtcNow.ToString("o"));
            }
            catch { }
            RecycleApp("the replay buffer has not recorded since " + since.Value.ToLocalTime().ToString("HH:mm:ss"), "replay");
            return true;
        }
        private bool _deadReplayHeld;
        private bool WindowIsForeground()
        {
            try { return WindowIsOpen() && GetForegroundWindow() == _win!.Handle; } catch { return false; }
        }

        private static bool FfmpegRunning()
        {
            string tools = System.IO.Path.Combine(AppConfig.Dir, "tools");
            foreach (var name in new[] { "ffmpeg", "ffprobe" })
            {
                var ps = System.Diagnostics.Process.GetProcessesByName(name);
                try
                {
                    foreach (var p in ps)
                    {
                        try { if ((p.MainModule?.FileName ?? "").StartsWith(tools, StringComparison.OrdinalIgnoreCase)) return true; } catch { return true; }   // can't tell → assume ours
                    }
                }
                finally { foreach (var p in ps) p.Dispose(); }
            }
            return false;
        }
        /// <summary>Restart the app to the tray in a fresh process (the watchdog relaunches it with --recycled).</summary>
        internal void RecycleApp(string why, string reason = "memory")
        {
            if (_recycling) return;
            _recycling = true; Quitting = true;
            DiagLog.Line("APP", "recycling the app: " + why);
            Watchdog.MarkRecycle(reason);
            try { _win?.Close(); } catch { }
            try { ClipHotkeyHook.Uninstall(); } catch { }
            try { _autoTimer?.Stop(); _memTimer?.Stop(); _gameWatch?.Stop(); _updTimer?.Stop(); } catch { }
            try { Task.Run(async () => { try { await ClipRecorder.DisarmAsync(); } catch { } }).Wait(5000); } catch { }
            try { _tray.Visible = false; _tray.Dispose(); } catch { }
            // Terminate, don't unwind: the wedged encoder threads can hang a normal shutdown in DLL detach forever —
            // which is exactly the state being escaped. Everything worth keeping (config, clips, logs) is on disk.
            try { DiagLog.Line("APP", "recycle: exiting"); } catch { }
            try { System.Diagnostics.Process.GetCurrentProcess().Kill(); } catch { Environment.Exit(0); }
        }
        private static bool ProcRunning(string exe)
        {
            try { var ps = System.Diagnostics.Process.GetProcessesByName(exe); bool any = ps.Length > 0; foreach (var p in ps) p.Dispose(); return any; }
            catch { return false; }
        }
        private void AutoTick()
        {
            try
            {
                if (_autoRec.Length > 0)
                {
                    string g = _autoRec;
                    if (!ClipRecorder.IsRecording)
                    {   // ended without the game closing (Stop pressed / error) → don't start it again this session
                        if (System.Threading.Volatile.Read(ref _startingRecord) == 1) return;
                        _autoRec = ""; if (ProcRunning(g)) { _autoSuppressed = g; DiagLog.Line("CLIP", "auto-record: " + g + " stopped by user - not restarting until it closes"); }
                        return;
                    }
                    if (ProcRunning(g)) { _autoGone = 0; return; }   // minimized / alt-tabbed still counts as running
                    if (++_autoGone < 2) return;
                    _autoRec = ""; _autoGone = 0;
                    DiagLog.Line("CLIP", "auto-record: " + g + " closed -> stopping");
                    Task.Run(() => { try { ClipRecorder.Stop(); } catch { } });
                    return;
                }
                if (_autoSuppressed.Length > 0 && !ProcRunning(_autoSuppressed)) _autoSuppressed = "";
                var games = AppConfig.AutoRecordGames();
                if (games.Count == 0 || ClipRecorder.IsRecording || _waitApp.Length > 0 || System.Threading.Volatile.Read(ref _startingRecord) == 1) { _autoCand = ""; return; }
                foreach (var (exe, name) in games)
                {
                    if (string.Equals(exe, _autoSuppressed, StringComparison.OrdinalIgnoreCase)) continue;
                    IntPtr h = ClipRecorder.FindAppWindowFor(exe);
                    if (h == IntPtr.Zero) continue;
                    // The same window for ~3 s first: launchers flash a splash/loading window before the real one.
                    if (string.Equals(_autoCand, exe, StringComparison.OrdinalIgnoreCase) && _autoCandHwnd == h) { if (++_autoSeen >= 3) BeginAutoRecord(exe, name, h); }
                    else { _autoCand = exe; _autoCandHwnd = h; _autoSeen = 1; }
                    return;
                }
                _autoCand = "";
            }
            catch (Exception ex) { DiagLog.Line("CLIP", "auto-record tick err: " + ex.Message); }
        }
        private void BeginAutoRecord(string exe, string name, IntPtr hwnd)
        {
            _autoCand = "";
            if (System.Threading.Interlocked.Exchange(ref _startingRecord, 1) == 1) return;
            _autoRec = exe; _autoGone = 0;
            DiagLog.Line("CLIP", "auto-record: " + exe + " is open -> recording");
            Toast(ToastKind.Success, "Recording " + name, "Started automatically · stops when the game closes");
            Task.Run(async () =>
            {
                try
                {
                    if (ClipRecorder.IsReplayArmed) { _suspendedForRecord = true; await ClipRecorder.DisarmAsync(); }
                    if (!ClipRecorder.StartWindow(hwnd, name))
                    {
                        _autoRec = ""; _ui.BeginInvoke(new Action(() => _autoSuppressed = exe));   // don't retry-loop a failing start
                        if (_suspendedForRecord) { _suspendedForRecord = false; _ui.BeginInvoke(new Action(ApplyArmPolicy)); }
                    }
                }
                catch { }
                finally { System.Threading.Volatile.Write(ref _startingRecord, 0); }
            });
        }
        public void StopManualRecord()
        {
            if (_waitApp.Length > 0 && !ClipRecorder.IsRecording) { _ui.BeginInvoke(new Action(() => EndWait("Cancelled"))); return; }
            Task.Run(() => { try { ClipRecorder.Stop(); } catch { } });   // Done() → re-arm via Notify
        }
        public void FireSaveReplay()
        {
            long now = Environment.TickCount64; if (now - _lastRepFire < 800) return; _lastRepFire = now;
            Task.Run(async () => { try { await ClipRecorder.SaveReplayAsync(); } catch { } });
        }

        // ── Instant-replay arming policy (C# owns arming; the JS only reports enabled/policy — it never arms directly) ──
        public void SetArmPolicy(string mode)
        {
            _armPolicy = mode == "game" ? "game" : "always";
            ApplyArmPolicy();
        }
        // The "instant replay" master toggle from settings. before: the JS armed/disarmed the ring itself (built for the
        // launcher's per-game arming, which fought this class). after: the JS pushes only the enabled flag; we arm.
        public void SetReplayEnabled(bool on)
        {
            _replayEnabled = on;
            ApplyArmPolicy();
        }
        private void ApplyArmPolicy()
        {
            try { _gameWatch?.Stop(); _gameWatch?.Dispose(); _gameWatch = null; } catch { }
            if (!_replayEnabled) { Disarm(); return; }
            if (_armPolicy == "game")
            {
                _gameWatch = new System.Windows.Forms.Timer { Interval = 3000 };
                _gameWatch.Tick += (s, e) => { if (ForegroundIsGame()) Arm(""); else Disarm(); };
                _gameWatch.Start();
                if (ForegroundIsGame()) Arm("");
            }
            else Arm("");   // always armed while running
        }
        private void ToggleArmManual() { if (ClipRecorder.IsReplayArmed) Disarm(); else Arm(""); }
        private void Arm(string game)
        {
            // NEVER arm over a live manual recording — ArmAsync Stop()s any active recording first, so the 3s game
            // watcher (armPolicy "game") would cut the user's session to a ~3s stub. The suspended flag covers the
            // window between FireRecordToggle's disarm and Start() flipping IsRecording.
            if (ClipRecorder.IsRecording || _suspendedForRecord || System.Threading.Volatile.Read(ref _startingRecord) == 1) return;   // a recording is starting (manual or auto)
            if (ClipRecorder.IsReplayArmed) return;
            Task.Run(async () =>
            {
                try { await ClipRecorder.ArmAsync(game); if (HighlightCoordinator.Enabled) HighlightCoordinator.Start(); } catch { }
            });
        }
        private void Disarm()
        {
            if (!ClipRecorder.IsReplayArmed) return;
            Task.Run(async () => { try { HighlightCoordinator.Stop(); await ClipRecorder.DisarmAsync(); } catch { } });
        }

        // Heuristic "a fullscreen game is up front": the foreground window covers its whole monitor and isn't the
        // desktop/shell or our own window. Good enough for auto-arm; the user can also force "always".
        private bool ForegroundIsGame()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero || fg == GetDesktopWindow() || fg == GetShellWindow()) return false;
                if (_win != null && !_win.IsDisposed && fg == _win.Handle) return false;
                if (!GetWindowRect(fg, out var r)) return false;
                var scr = Screen.FromHandle(fg).Bounds;
                return r.L <= scr.Left && r.T <= scr.Top && r.R >= scr.Right && r.B >= scr.Bottom;
            }
            catch { return false; }
        }
    }
}
